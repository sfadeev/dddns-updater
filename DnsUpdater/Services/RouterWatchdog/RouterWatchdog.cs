using System.Net;
using DnsUpdater.Models;
using Microsoft.Extensions.Options;

namespace DnsUpdater.Services.RouterWatchdog
{
	public enum ManualReconnectStartResult
	{
		Started = 0,
		Disabled = 1,
		AlreadyInProgress = 2
	}

	/// <summary>
	/// Result of accepting a manual reconnection request. <see cref="Completion"/>
	/// finishes when the background attempt has been verified.
	/// </summary>
	public sealed record ManualReconnectStart(ManualReconnectStartResult Result, Task Completion);

	/// <summary>
	/// Router watchdog policy. All scheduling, IP classification, reconnection
	/// decisions, attempt limits, cooldown and DNS coordination live here; router
	/// providers only report status and execute their router-specific reconnect
	/// operation.
	/// </summary>
	public sealed class RouterWatchdog(ILogger<RouterWatchdog> logger, IOptions<RouterWatchdogOptions> options,
		IRouterProviderFactory providerFactory, RouterWanStatusProvider wanStatusProvider,
		IDnsUpdateTrigger dnsUpdateTrigger, RouterWanWriteCoordinator dnsWriteCoordinator, IWatchdogClock clock)
	{
		private readonly AsyncLock _lock = new();

		private IRouterProvider? _provider;
		private bool _initialized;

		private int _failedReconnectAttempts;
		private DateTimeOffset? _cooldownUntil;
		private RouterWanState _lastState = RouterWanState.Unknown;
		private IPAddress? _lastPublicAddress;
		private bool _hostKeyFailureNotified;
		private int _reconnectReservation;
		private int _dnsUpdatePending;

		private RouterWatchdogOptions Options => options.Value;

		/// <summary>
		/// Performs one monitoring cycle. Calls are serialized, so overlapping
		/// reconnection operations are impossible. A cancellation requested during a
		/// router operation is propagated. Reconnection policy counters are kept in
		/// memory only and start fresh for each application run.
		/// </summary>
		public async Task CheckOnceAsync(CancellationToken cancellationToken)
		{
			if (Options.Enabled == false)
			{
				logger.LogDebug("Router watchdog check skipped because the watchdog is disabled.");

				return;
			}

			using (await _lock.LockAsync(cancellationToken))
			{
				EnsureInitialized();

				await CheckCoreAsync(cancellationToken);
				await FlushPendingDnsUpdateAsync(cancellationToken);
			}
		}

		/// <summary>
		/// Starts a manual WAN reconnection in the background. Manual reconnection
		/// does not require <c>ReconnectEnabled</c>, does not consume the automatic
		/// attempt budget or extend its cooldown, and shares the reconnect
		/// reservation with automatic recovery.
		/// </summary>
		public ManualReconnectStart TryStartManualReconnect(CancellationToken cancellationToken)
		{
			var beginResult = TryBeginManualReconnect(out var previousSnapshot);

			if (beginResult != ManualReconnectStartResult.Started)
			{
				return new ManualReconnectStart(beginResult, Task.CompletedTask);
			}

			var completion = Task.Run(async () =>
			{
				try
				{
					await RunManualReconnectAsync(previousSnapshot, cancellationToken);
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
				{
					logger.LogInformation("Manual router WAN reconnection was cancelled during shutdown.");
				}
				catch (Exception ex)
				{
					var error = Sanitize(ex.Message);

					logger.LogError(ex, "Manual router WAN reconnection failed: {Error}", error);

					wanStatusProvider.Report(previousSnapshot.State, previousSnapshot.Address,
						previousSnapshot.ObservedAt, "Manual WAN reconnection failed: " + error,
						previousSnapshot.RouterUptime, previousSnapshot.SessionId,
						previousSnapshot.ConnectionUptime);
					wanStatusProvider.ReportReconnectOutcome("Failed — " + error);
				}
				finally
				{
					ReleaseReconnectReservation();
				}
			}, CancellationToken.None);

			return new ManualReconnectStart(ManualReconnectStartResult.Started, completion);
		}

		/// <summary>
		/// Runs a manual reconnection and waits for verification. Used by tests and
		/// by callers that prefer to await the operation.
		/// </summary>
		public async Task<ManualReconnectStartResult> ReconnectManuallyAsync(CancellationToken cancellationToken)
		{
			var beginResult = TryBeginManualReconnect(out var previousSnapshot);

			if (beginResult != ManualReconnectStartResult.Started)
			{
				return beginResult;
			}

			try
			{
				await RunManualReconnectAsync(previousSnapshot, cancellationToken);

				return ManualReconnectStartResult.Started;
			}
			finally
			{
				ReleaseReconnectReservation();
			}
		}

		private ManualReconnectStartResult TryBeginManualReconnect(out RouterWanSnapshot previousSnapshot)
		{
			previousSnapshot = wanStatusProvider.GetSnapshot();

			if (Options.Enabled == false)
			{
				return ManualReconnectStartResult.Disabled;
			}

			if (previousSnapshot.State == RouterWanState.Reconnecting || TryReserveReconnect() == false)
			{
				return ManualReconnectStartResult.AlreadyInProgress;
			}

			wanStatusProvider.Report(RouterWanState.Reconnecting, null, clock.UtcNow,
				"Manual WAN reconnection requested.");
			wanStatusProvider.ReportReconnectOutcome("In progress");

			return ManualReconnectStartResult.Started;
		}

		private async Task RunManualReconnectAsync(RouterWanSnapshot previousSnapshot,
			CancellationToken cancellationToken)
		{
			using (await _lock.LockAsync(cancellationToken))
			{
				EnsureInitialized();
				await AttemptReconnectAsync(previousSnapshot, false, cancellationToken);
				await FlushPendingDnsUpdateAsync(cancellationToken);
			}
		}

		private void EnsureInitialized()
		{
			if (_initialized)
			{
				return;
			}

			_provider = providerFactory.Create(Options);
			_failedReconnectAttempts = 0;
			_cooldownUntil = null;

			wanStatusProvider.ReportPolicy(_failedReconnectAttempts, _cooldownUntil);

			_initialized = true;

			logger.LogInformation(
				"Router watchdog initialized for {RouterType} at {Host}:{Port}, WAN interface {WanInterface}, " +
				"interval {IntervalSeconds}s, reconnect {ReconnectEnabled}.",
				Options.Router.Type, Options.Router.Host, Options.Router.Port, Options.Router.WanInterface,
				Options.CheckIntervalSeconds, Options.ReconnectEnabled);
		}

		private async Task CheckCoreAsync(CancellationToken cancellationToken)
		{
			var previousState = _lastState;
			var now = clock.UtcNow;

			ExpireCooldown(now);

			Result<WanStatus> result;

			try
			{
				result = await _provider!.GetWanStatusAsync(cancellationToken);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				result = Result.CreateErrorResult<WanStatus>(Sanitize(ex.Message));
			}

			if (result.Success == false || result.Data == null)
			{
				HandleCommunicationFailure(previousState, now, Sanitize(result.Error));

				return;
			}

			wanStatusProvider.ReportSuccessfulCheck(clock.UtcNow);
			_hostKeyFailureNotified = false;

			var status = result.Data;

			if (status.State == WanConnectionState.Connected && status.LocalAddress != null)
			{
				if (status.LocalAddress.IsNotGloballyReachableV4())
				{
					await HandleNonPublicAsync(previousState, now, status, cancellationToken);
				}
				else
				{
					HandlePublic(previousState, now, status);
				}

				return;
			}

			HandleUnavailable(previousState, now,
				status.State == WanConnectionState.Disconnected
					? RouterWanState.Disconnected
					: RouterWanState.Unknown, status);
		}

		private void HandleCommunicationFailure(RouterWanState previousState, DateTimeOffset now,
			string? error)
		{
			wanStatusProvider.Report(RouterWanState.CommunicationFailure, null, now, error);

			var hostKeyFailure = error?.Contains(RouterCommunicationErrors.HostKeyVerificationFailed,
				StringComparison.OrdinalIgnoreCase) == true;

			if (hostKeyFailure)
			{
				if (_hostKeyFailureNotified == false)
				{
					logger.LogError("Router {Host} presented an untrusted SSH host key: {Error}",
						Options.Router.Host, error);

					_hostKeyFailureNotified = true;
				}
			}
			else
			{
				_hostKeyFailureNotified = false;

				if (previousState != RouterWanState.CommunicationFailure)
				{
					logger.LogWarning("Failed to get WAN status from router {Host}: {Error}", Options.Router.Host,
						error);
				}
			}

			_lastState = RouterWanState.CommunicationFailure;
		}

		private void HandleUnavailable(RouterWanState previousState, DateTimeOffset now,
			RouterWanState state, WanStatus status)
		{
			wanStatusProvider.Report(state, null, now, status.Detail, status.Uptime, status.SessionId,
				status.ConnectionUptime);

			ReportCommunicationRestored(previousState);

			if (previousState is not (RouterWanState.Disconnected or RouterWanState.Unknown))
			{
				logger.LogWarning("Router WAN is unavailable: {Detail}", status.Detail);
			}

			_lastState = state;
		}

		private void HandlePublic(RouterWanState previousState, DateTimeOffset now, WanStatus status)
		{
			var address = status.LocalAddress!;

			wanStatusProvider.Report(RouterWanState.ConnectedPublic, address, now, status.Detail, status.Uptime,
				status.SessionId, status.ConnectionUptime);

			ReportCommunicationRestored(previousState);
			ResetReconnectState();

			var previousPublicAddress = _lastPublicAddress;
			var publicAddressChanged = previousPublicAddress == null || previousPublicAddress.Equals(address) == false;

			_lastPublicAddress = address;

			if (previousState != RouterWanState.ConnectedPublic)
			{
				logger.LogInformation("Router reports public WAN IPv4 {Address}.", address);

				if (publicAddressChanged)
				{
					Interlocked.Exchange(ref _dnsUpdatePending, 1);
				}
			}
			else if (publicAddressChanged)
			{
				logger.LogInformation("Router public WAN IPv4 changed from {PreviousAddress} to {Address}.",
					previousPublicAddress, address);

				Interlocked.Exchange(ref _dnsUpdatePending, 1);
			}

			_lastState = RouterWanState.ConnectedPublic;
		}

		private async Task HandleNonPublicAsync(RouterWanState previousState, DateTimeOffset now, WanStatus status,
			CancellationToken cancellationToken)
		{
			var address = status.LocalAddress!;

			wanStatusProvider.Report(RouterWanState.ConnectedNonPublic, address, now, status.Detail, status.Uptime,
				status.SessionId, status.ConnectionUptime);

			ReportCommunicationRestored(previousState);

			if (previousState != RouterWanState.ConnectedNonPublic)
			{
				logger.LogWarning("Router WAN IPv4 {Address} is not globally reachable.", address);
			}

			_lastState = RouterWanState.ConnectedNonPublic;

			if (Options.ReconnectEnabled == false)
			{
				logger.LogDebug("Reconnection is disabled; monitoring the nonpublic WAN address only.");

				return;
			}

			if (IsInCooldown(now))
			{
				logger.LogDebug("Reconnection skipped because cooldown is active until {CooldownUntil}.",
					_cooldownUntil);

				return;
			}

			if (_failedReconnectAttempts >= Options.MaxReconnectAttempts)
			{
				EnterCooldown(now);

				return;
			}

			if (TryReserveReconnect() == false)
			{
				logger.LogDebug("Automatic reconnection skipped because a reconnect operation is already reserved.");

				return;
			}

			try
			{
				await AttemptReconnectAsync(wanStatusProvider.GetSnapshot(), true, cancellationToken);
			}
			finally
			{
				ReleaseReconnectReservation();
			}
		}

		private async Task AttemptReconnectAsync(RouterWanSnapshot previousSnapshot, bool countAutomaticAttempt,
			CancellationToken cancellationToken)
		{
			if (countAutomaticAttempt)
			{
				// Count the attempt before sending the command. The counter is
				// intentionally in-memory only and resets when the application restarts.
				IncrementFailedAttempt();
			}

			var timeout = TimeSpan.FromSeconds(providerFactory.ResolveReconnectTimeoutSeconds(Options));
			var deadline = clock.UtcNow + timeout;

			using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			var remainingBudget = deadline - clock.UtcNow;

			budget.CancelAfter(remainingBudget > TimeSpan.Zero ? remainingBudget : TimeSpan.FromMilliseconds(1));

			using (await dnsWriteCoordinator.EnterReconnectAsync(cancellationToken))
			{
				wanStatusProvider.Report(RouterWanState.Reconnecting, null, clock.UtcNow,
					"WAN reconnection in progress.");
				wanStatusProvider.ReportReconnectOutcome("In progress");
			}

			if (countAutomaticAttempt)
			{
				logger.LogWarning("Initiating router WAN reconnection (attempt {Attempt}/{MaxAttempts}).",
					_failedReconnectAttempts, Options.MaxReconnectAttempts);
			}
			else
			{
				logger.LogWarning("Initiating manual router WAN reconnection.");
			}

			Result reconnectResult;

			try
			{
				reconnectResult = await _provider!.ReconnectWanAsync(budget.Token);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (OperationCanceledException)
			{
				// The command may have reached the router before the budget expired,
				// so the previous WAN observation can no longer be trusted.
				reconnectResult = Result.CreateErrorResult(
					$"{RouterCommunicationErrors.ReconnectOutcomeUncertain}: " +
					"the reconnection recovery budget was exhausted.");
			}
			catch (Exception ex)
			{
				reconnectResult = Result.CreateErrorResult(
					$"{RouterCommunicationErrors.ReconnectOutcomeUncertain}: {Sanitize(ex.Message)}");
			}

			if (reconnectResult.Success == false)
			{
				HandleFailedReconnect(previousSnapshot, reconnectResult.Error, countAutomaticAttempt);

				return;
			}

			var recovery = await VerifyRecoveryAsync(deadline, previousSnapshot, budget.Token, cancellationToken);
			var verifiedAt = clock.UtcNow;

			if (recovery.IsPublic)
			{
				var address = recovery.Status!.LocalAddress!;

				wanStatusProvider.Report(RouterWanState.ConnectedPublic, address, verifiedAt,
					$"Reconnection succeeded; public IPv4 {address}.", recovery.Status?.Uptime,
					recovery.Status?.SessionId, recovery.Status?.ConnectionUptime);
				wanStatusProvider.ReportReconnectOutcome($"Succeeded — public IPv4 {address}.");

				if (countAutomaticAttempt)
				{
					ResetReconnectState();
				}

				logger.LogInformation("Router WAN reconnection succeeded; public IPv4 {Address}.", address);

				var publicAddressChanged = _lastPublicAddress == null || _lastPublicAddress.Equals(address) == false;

				_lastPublicAddress = address;

				if (publicAddressChanged)
				{
					Interlocked.Exchange(ref _dnsUpdatePending, 1);
				}

				_lastState = RouterWanState.ConnectedPublic;

				return;
			}

			var finalState = recovery.Status switch
			{
				{ State: WanConnectionState.Connected, LocalAddress: not null } => RouterWanState.ConnectedNonPublic,
				{ State: WanConnectionState.Disconnected } => RouterWanState.Disconnected,
				_ => RouterWanState.Unknown
			};

			wanStatusProvider.Report(finalState, recovery.Status?.LocalAddress, verifiedAt,
				recovery.Status?.Detail ?? "WAN state could not be verified after reconnection.",
				recovery.Status?.Uptime, recovery.Status?.SessionId, recovery.Status?.ConnectionUptime);

			var reason = recovery.Status switch
			{
				{ State: WanConnectionState.Connected, LocalAddress: not null } =>
					string.IsNullOrWhiteSpace(recovery.Status.Detail)
						? $"Router WAN IPv4 {recovery.Status.LocalAddress} is nonpublic."
						: $"Router WAN IPv4 {recovery.Status.LocalAddress} is nonpublic. {recovery.Status.Detail}",
				{ State: WanConnectionState.Disconnected } =>
					recovery.Status.Detail ?? "Router WAN is disconnected.",
				_ => recovery.Status?.Detail ?? "No WAN status was received after reconnection."
			};

			wanStatusProvider.ReportReconnectOutcome($"Failed — {reason}");

			logger.LogWarning("Router WAN reconnection did not restore a public IPv4 address: {Reason}", reason);

			if (countAutomaticAttempt)
			{
				HandleUnsuccessfulAttempt(verifiedAt);
			}

			_lastState = finalState;
		}

		private void HandleFailedReconnect(RouterWanSnapshot previousSnapshot, string? error,
			bool countAutomaticAttempt)
		{
			var outcomeUncertain = error?.Contains(RouterCommunicationErrors.ReconnectOutcomeUncertain,
				StringComparison.OrdinalIgnoreCase) == true;

			// A command whose outcome is unknown may have left the WAN unusable.
			// Publishing the previous public address again would let DNS writes use it
			// until the snapshot expires, so suspend updates until a fresh check.
			var restoreState = outcomeUncertain || previousSnapshot.State == RouterWanState.Reconnecting
				? RouterWanState.Unknown
				: previousSnapshot.State;

			// Restore the original observation timestamp. A failed command is not a
			// fresh WAN observation and must not make an old public address look new.
			wanStatusProvider.Report(restoreState,
				outcomeUncertain ? null : previousSnapshot.Address,
				previousSnapshot.ObservedAt, error,
				outcomeUncertain ? null : previousSnapshot.RouterUptime,
				outcomeUncertain ? null : previousSnapshot.SessionId,
				outcomeUncertain ? null : previousSnapshot.ConnectionUptime);
			wanStatusProvider.ReportReconnectOutcome($"Failed — {error}");

			logger.LogError("Router WAN reconnection failed: {Error}", Sanitize(error));

			if (countAutomaticAttempt)
			{
				HandleUnsuccessfulAttempt(clock.UtcNow);
			}

			_lastState = restoreState;
		}

		private async Task<RecoveryResult> VerifyRecoveryAsync(DateTimeOffset deadline,
			RouterWanSnapshot previousSnapshot, CancellationToken budgetToken,
			CancellationToken applicationToken)
		{
			var pollInterval = TimeSpan.FromSeconds(10);

			// A provider may have captured the pre-command session itself, which is
			// the only baseline available for a manual reconnect before the first
			// monitoring check.
			var baseline = _provider!.GetReconnectBaseline();

			WanStatus? lastStatus = null;
			var sawDisconnect = false;

			// Waiting one full poll interval before the first observation avoids
			// accepting the pre-reconnect WAN state as recovery, including while a
			// router is still executing its reconnect or reboot command.
			var nextPollAt = clock.UtcNow + pollInterval;

			while (true)
			{
				var remaining = deadline - clock.UtcNow;

				if (remaining <= TimeSpan.Zero || budgetToken.IsCancellationRequested)
				{
					break;
				}

				var wait = nextPollAt - clock.UtcNow;

				if (wait > TimeSpan.Zero)
				{
					try
					{
						await clock.DelayAsync(wait < remaining ? wait : remaining, budgetToken);
					}
					catch (OperationCanceledException) when (applicationToken.IsCancellationRequested)
					{
						throw;
					}
					catch (OperationCanceledException)
					{
						break;
					}
				}

				if (budgetToken.IsCancellationRequested || clock.UtcNow >= deadline)
				{
					break;
				}

				nextPollAt = clock.UtcNow + pollInterval;

				try
				{
					var result = await _provider!.GetWanStatusAsync(budgetToken);

					if (result.Success && result.Data != null)
					{
						var status = result.Data;

						wanStatusProvider.ReportSuccessfulCheck(clock.UtcNow);

						if (status.State == WanConnectionState.Disconnected)
						{
							lastStatus = status;
							sawDisconnect = true;
						}
						else if (status.State == WanConnectionState.Connected && status.LocalAddress != null)
						{
							if (HasRecoveryEvidence(previousSnapshot, baseline, status, sawDisconnect))
							{
								return new RecoveryResult(status);
							}

							// A connected pre-reconnect state is not a completed recovery.
							// Keep polling for a disconnect or new session evidence.
						}
						else
						{
							lastStatus = status;
						}
					}

					// A failed read is not evidence of a disconnect. Only new session or
					// router uptime evidence can confirm recovery in that case.
				}
				catch (OperationCanceledException) when (applicationToken.IsCancellationRequested)
				{
					throw;
				}
				catch (OperationCanceledException)
				{
					break;
				}
				catch (Exception ex)
				{
					logger.LogDebug("WAN status check failed while waiting for recovery: {Error}",
						Sanitize(ex.Message));
				}
			}

			return new RecoveryResult(lastStatus);
		}

		/// <summary>
		/// Recovery must be supported by evidence observed after the reconnection
		/// command: a confirmed disconnect or a new WAN session. A connected status or
		/// a failed read alone can be the unchanged pre-command state. When the
		/// provider captured a fresh pre-command baseline, only that baseline is
		/// authoritative; the older monitoring snapshot may predate an unrelated
		/// session change.
		/// </summary>
		private static bool HasRecoveryEvidence(RouterWanSnapshot previousSnapshot,
			WanSessionBaseline? baseline, WanStatus status, bool sawDisconnect)
		{
			if (sawDisconnect)
			{
				return true;
			}

			if (baseline is { } fresh && (fresh.SessionId != null || fresh.ConnectionUptime != null))
			{
				return HasNewSession(fresh.SessionId, fresh.ConnectionUptime, status);
			}

			// Providers that cannot capture a session baseline (Iskratel) rely on a
			// lower router uptime, which proves a reboot.
			if (previousSnapshot.RouterUptime is { } previousUptime
			    && status.Uptime is { } currentUptime
			    && currentUptime < previousUptime)
			{
				return true;
			}

			return HasNewSession(previousSnapshot.SessionId, previousSnapshot.ConnectionUptime, status);
		}

		private static bool HasNewSession(string? previousSessionId, TimeSpan? previousConnectionUptime,
			WanStatus status)
		{
			if (string.IsNullOrEmpty(previousSessionId) == false
			    && string.IsNullOrEmpty(status.SessionId) == false
			    && string.Equals(previousSessionId, status.SessionId, StringComparison.Ordinal) == false)
			{
				return true;
			}

			return previousConnectionUptime is { } connectionUptime
			       && status.ConnectionUptime is { } currentConnectionUptime
			       && currentConnectionUptime < connectionUptime;
		}

		private void HandleUnsuccessfulAttempt(DateTimeOffset now)
		{
			if (_failedReconnectAttempts >= Options.MaxReconnectAttempts)
			{
				EnterCooldown(now);
			}
		}

		private void EnterCooldown(DateTimeOffset now)
		{
			_cooldownUntil = now.AddSeconds(Options.ReconnectCooldownSeconds);

			wanStatusProvider.ReportPolicy(_failedReconnectAttempts, _cooldownUntil);

			logger.LogWarning(
				"Router WAN reconnection limit reached after {Attempts} attempt(s); cooldown until {CooldownUntil}.",
				_failedReconnectAttempts, _cooldownUntil);
		}

		private void ExpireCooldown(DateTimeOffset now)
		{
			if (_cooldownUntil is not { } cooldownUntil || now < cooldownUntil)
			{
				return;
			}

			_cooldownUntil = null;
			_failedReconnectAttempts = 0;

			wanStatusProvider.ReportPolicy(_failedReconnectAttempts, _cooldownUntil);

			logger.LogInformation("Router WAN reconnection cooldown completed; another bounded attempt sequence is allowed.");
		}

		private void ResetReconnectState()
		{
			if (_failedReconnectAttempts == 0 && _cooldownUntil == null)
			{
				return;
			}

			_failedReconnectAttempts = 0;
			_cooldownUntil = null;

			wanStatusProvider.ReportPolicy(_failedReconnectAttempts, _cooldownUntil);

			logger.LogInformation("Router WAN reconnection counters reset after a public WAN IPv4 address was confirmed.");
		}

		private bool IsInCooldown(DateTimeOffset now)
		{
			return _cooldownUntil is { } cooldownUntil && now < cooldownUntil;
		}

		private void IncrementFailedAttempt()
		{
			_failedReconnectAttempts++;

			wanStatusProvider.ReportPolicy(_failedReconnectAttempts, _cooldownUntil);
		}

		private bool TryReserveReconnect()
		{
			return Interlocked.CompareExchange(ref _reconnectReservation, 1, 0) == 0;
		}

		private void ReleaseReconnectReservation()
		{
			Interlocked.Exchange(ref _reconnectReservation, 0);
		}

		private async Task FlushPendingDnsUpdateAsync(CancellationToken cancellationToken)
		{
			if (Volatile.Read(ref _dnsUpdatePending) == 0)
			{
				return;
			}

			if (wanStatusProvider.TryGetPublicAddress(out _) == false)
			{
				return;
			}

			try
			{
				if (await dnsUpdateTrigger.TriggerAsync(cancellationToken))
				{
					Interlocked.Exchange(ref _dnsUpdatePending, 0);
				}
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				logger.LogWarning(ex, "Failed to schedule the pending immediate DNS update.");
			}
		}

		private void ReportCommunicationRestored(RouterWanState previousState)
		{
			if (previousState == RouterWanState.CommunicationFailure)
			{
				logger.LogInformation("Router {Host} is reachable again.", Options.Router.Host);
			}
		}

		private bool IsPublic(WanStatus status)
		{
			return status.State == WanConnectionState.Connected
			       && status.LocalAddress != null
			       && status.LocalAddress.IsNotGloballyReachableV4() == false;
		}

		private string Sanitize(string? value)
		{
			return ExceptionUtils.Redact(value, Options.Router.Password, Options.Router.ApiToken);
		}

		private sealed record RecoveryResult(WanStatus? Status)
		{
			public bool IsPublic => Status is { State: WanConnectionState.Connected, LocalAddress: not null }
			                        && Status.LocalAddress.IsNotGloballyReachableV4() == false;
		}
	}
}
