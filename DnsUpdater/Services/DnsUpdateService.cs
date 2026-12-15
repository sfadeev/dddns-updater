using System.Net;
using DnsUpdater.Models;
using Microsoft.Extensions.Options;

namespace DnsUpdater.Services
{
	/// <summary>
	/// Owns the DNS update lifecycle. Each configured provider has independent
	/// in-memory scheduling and backoff state, and provider checks run without
	/// overlapping themselves. WAN IP change events reset provider backoff and
	/// request an immediate check without losing events that arrive during a check.
	/// </summary>
	public sealed class DnsUpdateService(ILogger<DnsUpdateService> logger, IOptions<AppOptions> options,
		DnsUpdateProcessor processor, BackoffPolicy backoffPolicy, TimeProvider timeProvider) : BackgroundService
	{
		private sealed class ProviderState(DnsProviderSettings settings)
		{
			public DnsProviderSettings Settings { get; } = settings;

			public DateTimeOffset NextAttemptAt { get; set; }

			public int ConsecutiveFailures { get; set; }

			public DateTimeOffset? RetryAfterUntil { get; set; }

			public bool WasFailing { get; set; }

			public bool ImmediateRequested { get; set; }
		}

		private readonly object _stateLock = new();
		private List<ProviderState>? _states;
		private TaskCompletionSource _signal = new(TaskCreationOptions.RunContinuationsAsynchronously);

		public bool TriggerImmediateCheck(string reason)
		{
			var now = timeProvider.GetUtcNow();
			TaskCompletionSource? previousSignal = null;
			List<(string Provider, int PreviousFailures, DateTimeOffset NextAttemptAt,
				DateTimeOffset? RetryAfterUntil)> resets = [];

			lock (_stateLock)
			{
				if (_states == null)
				{
					logger.LogDebug("DNS update trigger for {Reason} arrived before the scheduler started.",
						reason);

					previousSignal = SwapSignal();
				}
				else
				{

					foreach (var state in _states)
					{
						var previousFailures = state.ConsecutiveFailures;

						state.ConsecutiveFailures = 0;
						state.ImmediateRequested = true;

						resets.Add((state.Settings.Provider, previousFailures, GetEffectiveNext(state, now),
							state.RetryAfterUntil));
					}

					previousSignal = SwapSignal();
				}
			}

			previousSignal?.TrySetResult();

			foreach (var reset in resets)
			{
				logger.LogInformation(
					"DNS provider {Provider} backoff reset because {Reason}; previous consecutive failures {PreviousConsecutiveFailures}, next scheduled attempt {NextScheduledAttempt}, RetryAfterUntil {RetryAfterUntil}.",
					reset.Provider, reason, reset.PreviousFailures, reset.NextAttemptAt, reset.RetryAfterUntil);
			}

			return true;
		}

		protected override async Task ExecuteAsync(CancellationToken stoppingToken)
		{
			var states = processor.ReadDnsSettings()
				// ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
				.Where(x => x.Provider != null && x.Domains?.Length > 0)
				.Select(settings => new ProviderState(settings))
				.ToList();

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

				return;
			}

			var inFlight = new Dictionary<ProviderState, Task<ProviderUpdateOutcome>>();

			try
			{
				while (stoppingToken.IsCancellationRequested == false)
				{
					ApplyCompletedChecks(inFlight, stoppingToken);

					if (stoppingToken.IsCancellationRequested)
					{
						break;
					}

					TimeSpan? waitDelay;
					Task waitSignal;
					List<ProviderState> due;

					lock (_stateLock)
					{
						var now = timeProvider.GetUtcNow();

						due = states
							.Where(state => inFlight.ContainsKey(state) == false
							                && GetEffectiveNext(state, now) <= now)
							.ToList();

						waitSignal = _signal.Task;

						if (due.Count > 0)
						{
							foreach (var state in due)
							{
								state.ImmediateRequested = false;
							}

							waitDelay = null;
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

					if (due.Count > 0)
					{
						await StartDueChecksAsync(due, inFlight, stoppingToken);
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
						logger.LogDebug(ex, "In-flight DNS provider check failed during shutdown.");
					}
				}
			}
		}

		private void ApplyCompletedChecks(Dictionary<ProviderState, Task<ProviderUpdateOutcome>> inFlight,
			CancellationToken stoppingToken)
		{
			foreach (var pair in inFlight.Where(x => x.Value.IsCompleted).ToArray())
			{
				inFlight.Remove(pair.Key);

				ProviderUpdateOutcome outcome;

				try
				{
					outcome = pair.Value.GetAwaiter().GetResult();
				}
				catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
				{
					throw;
				}
				catch (Exception ex)
				{
					logger.LogError(ex, "DNS provider {Provider} check failed unexpectedly.",
						pair.Key.Settings.Provider);

					outcome = new ProviderUpdateOutcome(false);
				}

				ApplyOutcome(pair.Key, outcome, timeProvider.GetUtcNow());
			}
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
				var task = RunProviderCheckAsync(state, currentIp.Address!, stoppingToken);

				inFlight[state] = task;
			}
		}

		private Task<ProviderUpdateOutcome> RunProviderCheckAsync(ProviderState state, IPAddress currentIpAddress,
			CancellationToken stoppingToken)
		{
			var task = processor.UpdateProviderAsync(currentIpAddress, state.Settings, stoppingToken);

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

			lock (_stateLock)
			{
				previousFailures = state.ConsecutiveFailures;
				wasRestricted = state.RetryAfterUntil != null;
				wasFailing = state.WasFailing;

				if (outcome.Success)
				{
					state.ConsecutiveFailures = 0;
					state.WasFailing = false;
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
				"DNS provider {Provider} check failed for {FailedDomains}/{TotalDomains} domain(s). ConsecutiveFailures {ConsecutiveFailures}, RetryDelay {RetryDelay}, NextScheduledAttempt {NextScheduledAttempt}, RetryAfterUntil {RetryAfterUntil}, ImmediateRequested {ImmediateRequested}.",
				state.Settings.Provider, outcome.FailedDomains, outcome.TotalDomains, consecutiveFailures,
				retryDelay, nextScheduledAttempt, retryAfterUntil, immediateRequested);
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
			// Callers hold or acquire _stateLock for this short swap. The returned
			// signal is completed after releasing the lock to keep continuations safe.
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
			if (signalTask.IsCompleted)
			{
				cancellationToken.ThrowIfCancellationRequested();

				return;
			}

			using var delayCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			var delayTask = Task.Delay(delay, timeProvider, delayCancellation.Token);

			var completed = await Task.WhenAny(signalTask, delayTask);

			if (completed == delayTask)
			{
				await delayTask;
			}
			else
			{
				delayCancellation.Cancel();
			}

			cancellationToken.ThrowIfCancellationRequested();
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
