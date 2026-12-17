using System.Net;
using DnsUpdater.Models;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace DnsUpdater.Services
{
	/// <summary>
	/// Owns the DNS update lifecycle. Each configured provider has independent
	/// in-memory scheduling and backoff state, and provider checks run without
	/// overlapping themselves. WAN IP change events reset provider backoff and
	/// request an immediate check without losing events that arrive during a check.
	/// </summary>
	public sealed class DnsUpdateService(ILogger<DnsUpdateService> logger, IOptions<AppOptions> options,
		DnsUpdateProcessor processor, BackoffPolicy backoffPolicy, TimeProvider timeProvider,
		IConfiguration configuration) : BackgroundService
	{
		private sealed class ProviderState(DnsProviderSettings settings)
		{
			public DnsProviderSettings Settings { get; set; } = settings;

			public DateTimeOffset NextAttemptAt { get; set; }

			public int ConsecutiveFailures { get; set; }

			public DateTimeOffset? RetryAfterUntil { get; set; }

			public bool WasFailing { get; set; }

			public bool ImmediateRequested { get; set; }

			public long ResetVersion { get; set; }

			public long CheckStartedVersion { get; set; }

			public bool Removed { get; set; }

			public CancellationTokenSource? ActiveCheckCancellation { get; set; }
		}

		private readonly object _stateLock = new();
		private List<ProviderState>? _states;
		private TaskCompletionSource _signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
		private long _configurationReloadVersion;

		public bool TriggerImmediateCheck(string reason)
		{
			var now = timeProvider.GetUtcNow();
			TaskCompletionSource? previousSignal;
			List<(string Provider, int PreviousFailures, DateTimeOffset NextAttemptAt,
				DateTimeOffset? RetryAfterUntil)> resets = [];

			lock (_stateLock)
			{
				if (_states == null)
				{
					logger.LogDebug("DNS update trigger for {Reason} arrived before the scheduler started.",
						reason);
				}
				else
				{
					foreach (var state in _states)
					{
						var previousFailures = state.ConsecutiveFailures;

						state.ConsecutiveFailures = 0;
						state.ImmediateRequested = true;
						state.ResetVersion++;

						resets.Add((state.Settings.Provider, previousFailures, GetEffectiveNext(state, now),
							state.RetryAfterUntil));
					}
				}

				previousSignal = SwapSignal();
			}

			previousSignal.TrySetResult();

			foreach (var reset in resets)
			{
				var level = reset.PreviousFailures > 0 || reset.RetryAfterUntil != null
					? LogLevel.Information
					: LogLevel.Debug;

				logger.Log(level,
					"DNS provider {Provider} backoff reset because {Reason}; previous consecutive failures {PreviousConsecutiveFailures}, next scheduled attempt {NextScheduledAttempt}, RetryAfterUntil {RetryAfterUntil}.",
					reset.Provider, reason, reset.PreviousFailures, reset.NextAttemptAt, reset.RetryAfterUntil);
			}

			return true;
		}

		protected override async Task ExecuteAsync(CancellationToken stoppingToken)
		{
			using var reloadRegistration = ChangeToken.OnChange(configuration.GetReloadToken,
				OnConfigurationReloaded);

			long handledReloadVersion;
			long initialReloadVersion;

			lock (_stateLock)
			{
				initialReloadVersion = _configurationReloadVersion;
			}

			handledReloadVersion = initialReloadVersion;

			var states = CreateStates(processor.ReadDnsSettings());
			var startedAt = timeProvider.GetUtcNow();

			foreach (var state in states)
			{
				state.NextAttemptAt = startedAt;
			}

			lock (_stateLock)
			{
				_states = states;
			}

			if (states.Count == 0)
			{
				logger.LogInformation("No DNS providers are configured; DNS update scheduler is idle.");
			}

			var inFlight = new Dictionary<ProviderState, Task<ProviderUpdateOutcome>>();

			try
			{
				while (stoppingToken.IsCancellationRequested == false)
				{
					long reloadVersion;

					lock (_stateLock)
					{
						reloadVersion = _configurationReloadVersion;
					}

					if (reloadVersion != handledReloadVersion)
					{
						states = ReconcileProviders(states);
						handledReloadVersion = reloadVersion;

						continue;
					}

					ApplyCompletedChecks(inFlight, stoppingToken);

					if (stoppingToken.IsCancellationRequested)
					{
						break;
					}

					TimeSpan? waitDelay;
					Task waitSignal;
					List<ProviderState> due;
					bool completedInFlight;
					bool reloadPending;

					lock (_stateLock)
					{
						reloadPending = _configurationReloadVersion != handledReloadVersion;
						waitSignal = _signal.Task;
						due = [];
						waitDelay = null;
						completedInFlight = false;

						if (reloadPending == false)
						{
							var now = timeProvider.GetUtcNow();

							due = states
								.Where(state => inFlight.ContainsKey(state) == false
								                && GetEffectiveNext(state, now) <= now)
								.ToList();

							completedInFlight = inFlight.Values.Any(task => task.IsCompleted);

							if (due.Count > 0)
							{
								foreach (var state in due)
								{
									state.CheckStartedVersion = state.ResetVersion;
									state.ImmediateRequested = false;
								}
							}
							else
							{
								var candidates = states
									.Where(state => inFlight.ContainsKey(state) == false)
									.Select(state => GetEffectiveNext(state, now))
									.ToArray();

								waitDelay = candidates.Length > 0 ? candidates.Min() - now : null;
							}
						}
					}

					if (reloadPending)
					{
						continue;
					}

					if (due.Count > 0)
					{
						await StartDueChecksAsync(due, inFlight, stoppingToken);
						continue;
					}

					if (completedInFlight)
					{
						continue;
					}

					if (waitDelay is not { } delay)
					{
						await WaitForSignalAsync(waitSignal, stoppingToken);
						continue;
					}

					if (delay <= TimeSpan.Zero)
					{
						continue;
					}

					await WaitAsync(delay, waitSignal, stoppingToken);
				}
			}
			catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
			{
				logger.LogInformation("DNS update scheduler stopped.");
			}
			finally
			{
				if (inFlight.Count > 0)
				{
					try
					{
						await Task.WhenAll(inFlight.Values);
					}
					catch (OperationCanceledException)
					{
						// Shutdown cancellation is expected for in-flight checks.
					}
					catch (Exception ex)
					{
						logger.LogWarning(ex, "In-flight DNS provider check failed during shutdown.");
					}

					foreach (var state in inFlight.Keys)
					{
						state.ActiveCheckCancellation?.Cancel();
						DisposeCheckCancellation(state);
					}
				}
			}
		}

		private void OnConfigurationReloaded()
		{
			TaskCompletionSource previousSignal;

			lock (_stateLock)
			{
				_configurationReloadVersion++;
				previousSignal = SwapSignal();
			}

			previousSignal.TrySetResult();
		}

		private static List<ProviderState> CreateStates(IEnumerable<DnsProviderSettings> settings)
		{
			return settings
				// ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
				.Where(x => x.Provider != null && x.Domains?.Length > 0)
				.Select(item => new ProviderState(item))
				.ToList();
		}

		private List<ProviderState> ReconcileProviders(List<ProviderState> current)
		{
			var freshSettings = CreateStates(processor.ReadDnsSettings());
			var now = timeProvider.GetUtcNow();
			var added = new List<string>();
			var updated = new List<string>();
			var removed = new List<ProviderState>();
			List<ProviderState> next;

			lock (_stateLock)
			{
				var matched = new HashSet<ProviderState>();

				next = new List<ProviderState>();

				foreach (var fresh in freshSettings)
				{
					var existing = current.FirstOrDefault(state => matched.Contains(state) == false
						&& string.Equals(state.Settings.Provider, fresh.Settings.Provider,
							StringComparison.Ordinal));

					if (existing != null)
					{
						matched.Add(existing);
						existing.Settings = fresh.Settings;
						updated.Add(fresh.Settings.Provider);
						next.Add(existing);
					}
					else
					{
						fresh.NextAttemptAt = now;
						added.Add(fresh.Settings.Provider);
						next.Add(fresh);
					}
				}

				foreach (var state in current.Where(state => matched.Contains(state) == false))
				{
					state.Removed = true;
					removed.Add(state);
				}

				_states = next;
			}

			foreach (var state in removed)
			{
				try
				{
					state.ActiveCheckCancellation?.Cancel();
				}
				catch (ObjectDisposedException)
				{
					// The check completed concurrently; there is nothing to cancel.
				}
			}

			if (added.Count > 0 || updated.Count > 0 || removed.Count > 0)
			{
				logger.LogInformation(
					"DNS provider configuration reloaded. Added {AddedProviders}, Updated {UpdatedProviders}, Removed {RemovedProviders}.",
					added.ToArray(), updated.ToArray(), removed.Select(state => state.Settings.Provider).ToArray());
			}

			return next;
		}

		private void ApplyCompletedChecks(Dictionary<ProviderState, Task<ProviderUpdateOutcome>> inFlight,
			CancellationToken stoppingToken)
		{
			foreach (var pair in inFlight.Where(x => x.Value.IsCompleted).ToArray())
			{
				inFlight.Remove(pair.Key);

				var state = pair.Key;
				ProviderUpdateOutcome? outcome = null;

				try
				{
					outcome = pair.Value.GetAwaiter().GetResult();
				}
				catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
				{
					DisposeCheckCancellation(state);
					throw;
				}
				catch (OperationCanceledException) when (state.Removed)
				{
					// Removed provider checks are cancelled deliberately.
				}
				catch (Exception ex)
				{
					if (state.Removed == false)
					{
						logger.LogError(ex, "DNS provider {Provider} check failed unexpectedly.",
							state.Settings.Provider);

						outcome = new ProviderUpdateOutcome(false);
					}
				}

				DisposeCheckCancellation(state);

				if (state.Removed)
				{
					logger.LogDebug("Discarded DNS check result for removed provider {Provider}.",
						state.Settings.Provider);

					continue;
				}

				ApplyOutcome(state, outcome!, timeProvider.GetUtcNow());
			}
		}

		private static void DisposeCheckCancellation(ProviderState state)
		{
			var cancellation = state.ActiveCheckCancellation;

			state.ActiveCheckCancellation = null;
			cancellation?.Dispose();
		}

		private async Task StartDueChecksAsync(List<ProviderState> due,
			Dictionary<ProviderState, Task<ProviderUpdateOutcome>> inFlight, CancellationToken stoppingToken)
		{
			var currentIp = await processor.ResolveCurrentIpAsync(stoppingToken);

			if (currentIp.Success == false)
			{
				var now = timeProvider.GetUtcNow();
				var nextAttemptAt = now + options.Value.CheckInterval;

				lock (_stateLock)
				{
					foreach (var state in due)
					{
						state.NextAttemptAt = nextAttemptAt;
					}
				}

				logger.LogDebug(
					"DNS update checks skipped because the current IP address is unavailable; next scheduled attempt {NextScheduledAttempt}.",
					nextAttemptAt);

				return;
			}

			foreach (var state in due)
			{
				var checkCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);

				state.ActiveCheckCancellation = checkCancellation;

				var task = RunProviderCheckAsync(state, currentIp.Address!, checkCancellation.Token);

				inFlight[state] = task;
			}
		}

		private Task<ProviderUpdateOutcome> RunProviderCheckAsync(ProviderState state, IPAddress currentIpAddress,
			CancellationToken cancellationToken)
		{
			var task = processor.UpdateProviderAsync(currentIpAddress, state.Settings, cancellationToken);

			_ = task.ContinueWith(_ => Signal(), CancellationToken.None,
				TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

			return task;
		}

		private void ApplyOutcome(ProviderState state, ProviderUpdateOutcome outcome, DateTimeOffset now)
		{
			int previousFailures;
			int consecutiveFailures;
			DateTimeOffset nextScheduledAttempt;
			DateTimeOffset? retryAfterUntil;
			bool immediateRequested;
			bool wasRestricted;
			bool wasFailing;
			bool resetDuringCheck;

			lock (_stateLock)
			{
				previousFailures = state.ConsecutiveFailures;
				wasRestricted = state.RetryAfterUntil != null;
				wasFailing = state.WasFailing;
				resetDuringCheck = state.ResetVersion != state.CheckStartedVersion;

				if (outcome.Success)
				{
					state.ConsecutiveFailures = 0;
					state.WasFailing = false;
					state.NextAttemptAt = now + backoffPolicy.RegularInterval;
					state.RetryAfterUntil = NormalizeRetryAfter(outcome.RetryAfter, now);
				}
				else if (resetDuringCheck)
				{
					// A WAN IP change reset backoff while this check was running.
					// Its failure belongs to the superseded sequence and must not
					// turn the next failure into a second consecutive failure.
					state.ConsecutiveFailures = 0;
					state.WasFailing = true;
					state.NextAttemptAt = now + backoffPolicy.RegularInterval;
					state.RetryAfterUntil = NormalizeRetryAfter(outcome.RetryAfter, now);
				}
				else
				{
					state.ConsecutiveFailures++;
					state.WasFailing = true;
					var delay = backoffPolicy.CalculateFailureDelay(state.ConsecutiveFailures);

					state.NextAttemptAt = now + delay;
					state.RetryAfterUntil = NormalizeRetryAfter(outcome.RetryAfter, now);
				}

				consecutiveFailures = state.ConsecutiveFailures;
				retryAfterUntil = state.RetryAfterUntil;
				immediateRequested = state.ImmediateRequested;
				nextScheduledAttempt = GetEffectiveNext(state, now);
			}

			var retryDelay = nextScheduledAttempt - now;

			if (outcome.Success)
			{
				if (wasFailing || wasRestricted)
				{
					logger.LogInformation(
						"DNS provider {Provider} check recovered. PreviousConsecutiveFailures {PreviousConsecutiveFailures}, ConsecutiveFailures {ConsecutiveFailures}, RetryDelay {RetryDelay}, NextScheduledAttempt {NextScheduledAttempt}, RetryAfterUntil {RetryAfterUntil}.",
						state.Settings.Provider, previousFailures, consecutiveFailures, retryDelay,
						nextScheduledAttempt, retryAfterUntil);
				}
				else
				{
					logger.LogDebug(
						"DNS provider {Provider} check succeeded. ConsecutiveFailures {ConsecutiveFailures}, RetryDelay {RetryDelay}, NextScheduledAttempt {NextScheduledAttempt}.",
						state.Settings.Provider, consecutiveFailures, retryDelay, nextScheduledAttempt);
				}

				return;
			}

			logger.LogWarning(
				"DNS provider {Provider} check failed for {FailedDomains}/{TotalDomains} domain(s). ConsecutiveFailures {ConsecutiveFailures}, RetryDelay {RetryDelay}, NextScheduledAttempt {NextScheduledAttempt}, RetryAfterUntil {RetryAfterUntil}, ImmediateRequested {ImmediateRequested}, ResetDuringCheck {ResetDuringCheck}.",
				state.Settings.Provider, outcome.FailedDomains, outcome.TotalDomains, consecutiveFailures,
				retryDelay, nextScheduledAttempt, retryAfterUntil, immediateRequested, resetDuringCheck);
		}

		private static DateTimeOffset? NormalizeRetryAfter(TimeSpan? retryAfter, DateTimeOffset now)
		{
			return retryAfter is { } value && value > TimeSpan.Zero ? now + value : null;
		}

		private static DateTimeOffset GetEffectiveNext(ProviderState state, DateTimeOffset now)
		{
			var scheduled = state.ImmediateRequested ? now : state.NextAttemptAt;

			if (state.RetryAfterUntil is { } restriction && restriction > scheduled)
			{
				scheduled = restriction;
			}

			return scheduled;
		}

		private TaskCompletionSource SwapSignal()
		{
			// Callers hold _stateLock for this short swap. The returned signal is
			// completed after releasing the lock to keep continuations safe.
			var previous = _signal;
			_signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

			return previous;
		}

		private void Signal()
		{
			TaskCompletionSource previous;

			lock (_stateLock)
			{
				previous = SwapSignal();
			}

			previous.TrySetResult();
		}

		private async Task WaitAsync(TimeSpan delay, Task signalTask, CancellationToken cancellationToken)
		{
			while (delay > TimeSpan.Zero)
			{
				if (signalTask.IsCompleted)
				{
					cancellationToken.ThrowIfCancellationRequested();

					return;
				}

				var chunk = delay > TimeProviderDelay.MaxDelay ? TimeProviderDelay.MaxDelay : delay;

				using var delayCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
				var delayTask = Task.Delay(chunk, timeProvider, delayCancellation.Token);

				var completed = await Task.WhenAny(signalTask, delayTask);

				if (completed == delayTask)
				{
					await delayTask;
				}
				else
				{
					delayCancellation.Cancel();

					return;
				}

				cancellationToken.ThrowIfCancellationRequested();
				delay -= chunk;
			}
		}

		private static async Task WaitForSignalAsync(Task signalTask, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested();

			if (signalTask.IsCompleted)
			{
				return;
			}

			var cancellationSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

			using (cancellationToken.Register(static state =>
			       {
				       ((TaskCompletionSource)state!).TrySetResult();
			       }, cancellationSignal))
			{
				await Task.WhenAny(signalTask, cancellationSignal.Task);
			}

			cancellationToken.ThrowIfCancellationRequested();
		}
	}
}
