using System.Net;
using DnsUpdater.Models;
using DnsUpdater.Services;
using DnsUpdater.Services.RouterWatchdog;
using Microsoft.Extensions.Logging;

namespace DnsUpdater.Tests.Services.RouterWatchdog
{
	public class RouterWatchdogTests
	{
		private static readonly IPAddress NonPublic = IPAddress.Parse("100.127.131.212");
		private static readonly IPAddress Public = IPAddress.Parse("8.8.8.8");

		private static Result<WanStatus> Connected(IPAddress address, TimeSpan? uptime = null)
		{
			var defaultUptime = address.Equals(NonPublic)
				? TimeSpan.FromHours(2)
				: TimeSpan.FromSeconds(30);

			return Result.CreateSuccessResult(WanStatus.Connected(address, null, uptime ?? defaultUptime));
		}

		[Test]
		public async Task MonitoringOnly_NonPublicAddress_DoesNotReconnect()
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x => x.ReconnectEnabled = false);
			var provider = new FakeRouterProvider
			{
				GetWanStatus = _ => Task.FromResult(Connected(NonPublic))
			};
			var monitor = new RouterWanStatusProvider(Microsoft.Extensions.Options.Options.Create(options),
				new TestWatchdogClock());
			var logger = new RecordingLogger<DnsUpdater.Services.RouterWatchdog.RouterWatchdog>();
			var trigger = new RecordingDnsUpdateTrigger();
			var watchdog = RouterWatchdogTestFactory.Create(options, provider, logger: logger, trigger: trigger,
				monitor: monitor);

			await watchdog.CheckOnceAsync(CancellationToken.None);

			Assert.That(provider.ReconnectCalls, Is.Zero);
			Assert.That(monitor.GetSnapshot().State, Is.EqualTo(RouterWanState.ConnectedNonPublic));
			Assert.That(trigger.Calls, Is.Zero);
			Assert.That(logger.Entries.Any(x =>
				x.Level == LogLevel.Warning && x.Message.Contains("not globally reachable")), Is.True);
		}

		[Test]
		public async Task NonPublicAddress_SingleObservation_InitiatesReconnect()
		{
			var options = RouterWatchdogTestFactory.CreateOptions();
			var provider = new FakeRouterProvider
			{
				GetWanStatus = _ => Task.FromResult(Connected(NonPublic))
			};
			var watchdog = RouterWatchdogTestFactory.Create(options, provider);

			await watchdog.CheckOnceAsync(CancellationToken.None);

			Assert.That(provider.ReconnectCalls, Is.EqualTo(1));
		}

		[Test]
		public async Task CommunicationFailure_DoesNotReconnect()
		{
			var options = RouterWatchdogTestFactory.CreateOptions();
			var provider = new FakeRouterProvider
			{
				GetWanStatus = _ => Task.FromResult(
					Result.CreateErrorResult<WanStatus>("SSH authentication failed"))
			};
			var monitor = new RouterWanStatusProvider(Microsoft.Extensions.Options.Options.Create(options),
				new TestWatchdogClock());
			var logger = new RecordingLogger<DnsUpdater.Services.RouterWatchdog.RouterWatchdog>();
			var watchdog = RouterWatchdogTestFactory.Create(options, provider, logger: logger,
				monitor: monitor);

			await watchdog.CheckOnceAsync(CancellationToken.None);

			Assert.That(provider.ReconnectCalls, Is.Zero);
			Assert.That(monitor.GetSnapshot().State, Is.EqualTo(RouterWanState.CommunicationFailure));
			Assert.That(logger.Entries.Any(x =>
				x.Level == LogLevel.Warning && x.Message.Contains("Failed to get WAN status from router")), Is.True);
		}

		[Test]
		public async Task UnknownWanState_DoesNotReconnect()
		{
			var options = RouterWatchdogTestFactory.CreateOptions();
			var provider = new FakeRouterProvider
			{
				GetWanStatus = _ => Task.FromResult(
					Result.CreateSuccessResult(WanStatus.Unknown("malformed output")))
			};
			var monitor = new RouterWanStatusProvider(Microsoft.Extensions.Options.Options.Create(options),
				new TestWatchdogClock());
			var watchdog = RouterWatchdogTestFactory.Create(options, provider, monitor: monitor);

			await watchdog.CheckOnceAsync(CancellationToken.None);

			Assert.That(provider.ReconnectCalls, Is.Zero);
			Assert.That(monitor.GetSnapshot().State, Is.EqualTo(RouterWanState.Unknown));
		}

		[Test]
		public async Task DisconnectedWan_DoesNotReconnect()
		{
			var options = RouterWatchdogTestFactory.CreateOptions();
			var provider = new FakeRouterProvider
			{
				GetWanStatus = _ => Task.FromResult(
					Result.CreateSuccessResult(WanStatus.Disconnected("down")))
			};
			var monitor = new RouterWanStatusProvider(Microsoft.Extensions.Options.Options.Create(options),
				new TestWatchdogClock());
			var watchdog = RouterWatchdogTestFactory.Create(options, provider, monitor: monitor);

			await watchdog.CheckOnceAsync(CancellationToken.None);

			Assert.That(provider.ReconnectCalls, Is.Zero);
			Assert.That(monitor.GetSnapshot().State, Is.EqualTo(RouterWanState.Disconnected));
		}

		[Test]
		public async Task SuccessfulReconnect_ResumesDnsAndResetsAttempts()
		{
			var options = RouterWatchdogTestFactory.CreateOptions();
			var calls = 0;
			var provider = new FakeRouterProvider
			{
				GetWanStatus = _ =>
				{
					calls++;

					return Task.FromResult(calls == 1 ? Connected(NonPublic) : Connected(Public));
				}
			};
			var clock = new TestWatchdogClock();
			var monitor = new RouterWanStatusProvider(Microsoft.Extensions.Options.Options.Create(options), clock);
			var stateStore = new InMemoryRouterWatchdogStateStore();
			var logger = new RecordingLogger<DnsUpdater.Services.RouterWatchdog.RouterWatchdog>();
			var trigger = new RecordingDnsUpdateTrigger();
			var watchdog = RouterWatchdogTestFactory.Create(options, provider, clock, stateStore,
				logger: logger, trigger: trigger, monitor: monitor);

			await watchdog.CheckOnceAsync(CancellationToken.None);

			Assert.That(provider.ReconnectCalls, Is.EqualTo(1));
			Assert.That(monitor.GetSnapshot().State, Is.EqualTo(RouterWanState.ConnectedPublic));
			Assert.That(monitor.TryGetPublicAddress(out var address), Is.True);
			Assert.That(address, Is.EqualTo(Public));
			Assert.That(trigger.Calls, Is.EqualTo(1));
			Assert.That((await stateStore.LoadAsync(CancellationToken.None)).FailedReconnectAttempts, Is.Zero);
			Assert.That(logger.Entries.Any(x =>
				x.Level == LogLevel.Information && x.Message.Contains("reconnection succeeded")), Is.True);
		}

		[Test]
		public async Task Reconnect_NonPublicAfterReboot_CompletesAtFirstPoll()
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x => x.ReconnectTimeoutSeconds = 300);
			var calls = 0;
			var provider = new FakeRouterProvider
			{
				GetWanStatus = _ =>
				{
					var call = Interlocked.Increment(ref calls);

					return Task.FromResult(call == 1
						? Connected(NonPublic)
						: Connected(NonPublic, TimeSpan.FromSeconds(20)));
				}
			};
			var clock = new TestWatchdogClock();
			var monitor = new RouterWanStatusProvider(Microsoft.Extensions.Options.Options.Create(options), clock);
			var watchdog = RouterWatchdogTestFactory.Create(options, provider, clock, monitor: monitor);
			var startedAt = clock.UtcNow;

			await watchdog.CheckOnceAsync(CancellationToken.None);

			Assert.That(provider.ReconnectCalls, Is.EqualTo(1));
			Assert.That(monitor.GetSnapshot().State, Is.EqualTo(RouterWanState.ConnectedNonPublic));
			Assert.That(monitor.LastReconnectOutcome, Does.Contain("nonpublic"));
			Assert.That(monitor.LastReconnectOutcome, Does.Not.Contain("No WAN status"));
			Assert.That(clock.UtcNow, Is.EqualTo(startedAt.AddSeconds(10)));
		}

		[Test]
		public async Task Reconnect_DisconnectedAfterReboot_ContinuesPollingUntilPublic()
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x => x.ReconnectTimeoutSeconds = 300);
			var calls = 0;
			var provider = new FakeRouterProvider
			{
				GetWanStatus = _ =>
				{
					var call = Interlocked.Increment(ref calls);

					return Task.FromResult(call switch
					{
						1 => Connected(NonPublic),
						2 => Result.CreateSuccessResult(WanStatus.Disconnected("router rebooting")),
						_ => Connected(Public)
					});
				}
			};
			var clock = new TestWatchdogClock();
			var monitor = new RouterWanStatusProvider(Microsoft.Extensions.Options.Options.Create(options), clock);
			var trigger = new RecordingDnsUpdateTrigger();
			var watchdog = RouterWatchdogTestFactory.Create(options, provider, clock, trigger: trigger,
				monitor: monitor);
			var startedAt = clock.UtcNow;

			await watchdog.CheckOnceAsync(CancellationToken.None);

			Assert.That(provider.ReconnectCalls, Is.EqualTo(1));
			Assert.That(monitor.GetSnapshot().State, Is.EqualTo(RouterWanState.ConnectedPublic));
			Assert.That(monitor.LastReconnectOutcome, Does.Contain("Succeeded"));
			Assert.That(trigger.Calls, Is.EqualTo(1));
			Assert.That(clock.UtcNow, Is.EqualTo(startedAt.AddSeconds(20)));
		}

		[Test]
		public async Task UnsuccessfulReconnect_CountsAttemptsAndEntersCooldownAtLimit()
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x => x.MaxReconnectAttempts = 2);
			var provider = new FakeRouterProvider
			{
				GetWanStatus = _ => Task.FromResult(Connected(NonPublic))
			};
			var stateStore = new InMemoryRouterWatchdogStateStore();
			var logger = new RecordingLogger<DnsUpdater.Services.RouterWatchdog.RouterWatchdog>();
			var watchdog = RouterWatchdogTestFactory.Create(options, provider,
				stateStore: stateStore, logger: logger);

			await watchdog.CheckOnceAsync(CancellationToken.None);
			await watchdog.CheckOnceAsync(CancellationToken.None);

			var state = await stateStore.LoadAsync(CancellationToken.None);

			Assert.That(provider.ReconnectCalls, Is.EqualTo(2));
			Assert.That(state.FailedReconnectAttempts, Is.EqualTo(2));
			Assert.That(state.CooldownUntil, Is.Not.Null);
			var cooldownWarning = logger.Entries.Single(x =>
				x.Level == LogLevel.Warning && x.Message.Contains("limit reached"));
			Assert.That(cooldownWarning.Message, Does.Contain("cooldown until"));
		}

		[Test]
		public async Task Cooldown_BlocksReconnectButKeepsMonitoring()
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x => x.MaxReconnectAttempts = 1);
			var provider = new FakeRouterProvider
			{
				GetWanStatus = _ => Task.FromResult(Connected(NonPublic))
			};
			var clock = new TestWatchdogClock();
			var stateStore = new InMemoryRouterWatchdogStateStore();
			var monitor = new RouterWanStatusProvider(Microsoft.Extensions.Options.Options.Create(options), clock);
			var watchdog = RouterWatchdogTestFactory.Create(options, provider, clock, stateStore,
				monitor: monitor);

			await watchdog.CheckOnceAsync(CancellationToken.None);

			Assert.That(provider.ReconnectCalls, Is.EqualTo(1));

			await watchdog.CheckOnceAsync(CancellationToken.None);

			Assert.That(provider.ReconnectCalls, Is.EqualTo(1));
			Assert.That(monitor.GetSnapshot().State, Is.EqualTo(RouterWanState.ConnectedNonPublic));
		}

		[Test]
		public async Task CooldownExpiry_AllowsAnotherBoundedSequence()
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x =>
			{
				x.MaxReconnectAttempts = 1;
				x.ReconnectCooldownSeconds = 3600;
			});
			var provider = new FakeRouterProvider
			{
				GetWanStatus = _ => Task.FromResult(Connected(NonPublic))
			};
			var clock = new TestWatchdogClock();
			var stateStore = new InMemoryRouterWatchdogStateStore();
			var logger = new RecordingLogger<DnsUpdater.Services.RouterWatchdog.RouterWatchdog>();
			var watchdog = RouterWatchdogTestFactory.Create(options, provider, clock, stateStore, logger: logger);

			await watchdog.CheckOnceAsync(CancellationToken.None);

			var firstCooldown = (await stateStore.LoadAsync(CancellationToken.None)).CooldownUntil;

			Assert.That(provider.ReconnectCalls, Is.EqualTo(1));
			Assert.That(firstCooldown, Is.Not.Null);

			clock.UtcNow = clock.UtcNow.AddSeconds(options.ReconnectCooldownSeconds + 1);

			await watchdog.CheckOnceAsync(CancellationToken.None);

			var state = await stateStore.LoadAsync(CancellationToken.None);

			Assert.That(provider.ReconnectCalls, Is.EqualTo(2));
			Assert.That(state.FailedReconnectAttempts, Is.EqualTo(1));
			Assert.That(state.CooldownUntil, Is.GreaterThan(firstCooldown!.Value));
			Assert.That(logger.Entries.Any(x =>
				x.Level == LogLevel.Information && x.Message.Contains("cooldown completed")), Is.True);
		}

		[Test]
		public async Task PublicObservation_ResetsPersistedAttempts()
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x => x.MaxReconnectAttempts = 5);
			var stateStore = new InMemoryRouterWatchdogStateStore();

			await stateStore.SavePolicyAsync(2, null, CancellationToken.None);

			var provider = new FakeRouterProvider
			{
				GetWanStatus = _ => Task.FromResult(Connected(Public))
			};
			var watchdog = RouterWatchdogTestFactory.Create(options, provider, stateStore: stateStore);

			await watchdog.CheckOnceAsync(CancellationToken.None);

			var state = await stateStore.LoadAsync(CancellationToken.None);

			Assert.That(state.FailedReconnectAttempts, Is.Zero);
			Assert.That(state.CooldownUntil, Is.Null);
		}

		[Test]
		public async Task Restart_RespectsPersistedCooldown()
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x => x.MaxReconnectAttempts = 1);
			var stateStore = new InMemoryRouterWatchdogStateStore();

			var firstProvider = new FakeRouterProvider
			{
				GetWanStatus = _ => Task.FromResult(Connected(NonPublic))
			};
			var firstWatchdog = RouterWatchdogTestFactory.Create(options, firstProvider, stateStore: stateStore);

			await firstWatchdog.CheckOnceAsync(CancellationToken.None);

			Assert.That(firstProvider.ReconnectCalls, Is.EqualTo(1));

			// Simulate an application restart: a new watchdog instance loads the
			// same persisted state and must not start another reboot sequence.
			var secondProvider = new FakeRouterProvider
			{
				GetWanStatus = _ => Task.FromResult(Connected(NonPublic))
			};
			var secondWatchdog = RouterWatchdogTestFactory.Create(options, secondProvider, stateStore: stateStore);

			await secondWatchdog.CheckOnceAsync(CancellationToken.None);

			Assert.That(secondProvider.ReconnectCalls, Is.Zero);
		}

		[Test]
		public async Task OverlappingChecks_DoNotRunConcurrentReconnects()
		{
			var options = RouterWatchdogTestFactory.CreateOptions();
			var reconnectStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var releaseReconnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var calls = 0;

			var provider = new FakeRouterProvider
			{
				GetWanStatus = _ =>
				{
					var call = Interlocked.Increment(ref calls);

					return Task.FromResult(call == 1 ? Connected(NonPublic) : Connected(Public));
				},
				Reconnect = async _ =>
				{
					reconnectStarted.TrySetResult();

					await releaseReconnect.Task;

					return Result.CreateSuccessResult();
				}
			};

			var watchdog = RouterWatchdogTestFactory.Create(options, provider);

			var firstCheck = watchdog.CheckOnceAsync(CancellationToken.None);

			await reconnectStarted.Task;

			var secondCheck = watchdog.CheckOnceAsync(CancellationToken.None);

			Assert.That(provider.ReconnectCalls, Is.EqualTo(1));

			releaseReconnect.TrySetResult();

			await Task.WhenAll(firstCheck, secondCheck);

			Assert.That(provider.MaxConcurrentReconnects, Is.EqualTo(1));
		}

		[Test]
		public async Task ReconnectInProgress_IsVisibleAndSuspendsPublicAddress()
		{
			var options = RouterWatchdogTestFactory.CreateOptions();
			var reconnectStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var releaseReconnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var calls = 0;

			var provider = new FakeRouterProvider
			{
				GetWanStatus = _ =>
				{
					var call = Interlocked.Increment(ref calls);

					return Task.FromResult(call == 1 ? Connected(NonPublic) : Connected(Public));
				},
				Reconnect = async _ =>
				{
					reconnectStarted.TrySetResult();

					await releaseReconnect.Task;

					return Result.CreateSuccessResult();
				}
			};

			var clock = new TestWatchdogClock();
			var monitor = new RouterWanStatusProvider(Microsoft.Extensions.Options.Options.Create(options), clock);
			var stateStore = new InMemoryRouterWatchdogStateStore();
			var watchdog = RouterWatchdogTestFactory.Create(options, provider, clock, stateStore,
				monitor: monitor);

			var check = watchdog.CheckOnceAsync(CancellationToken.None);

			await reconnectStarted.Task;

			Assert.That(monitor.GetSnapshot().State, Is.EqualTo(RouterWanState.Reconnecting));
			Assert.That(monitor.TryGetPublicAddress(out _), Is.False);

			// The attempt is persisted before the router command is sent, so a
			// restart during a reboot cannot bypass the attempt limit.
			Assert.That((await stateStore.LoadAsync(CancellationToken.None)).FailedReconnectAttempts,
				Is.EqualTo(1));

			releaseReconnect.TrySetResult();

			await check;
		}

		[Test]
		public void Cancellation_IsPropagatedFromRouterOperation()
		{
			var options = RouterWatchdogTestFactory.CreateOptions();
			var provider = new FakeRouterProvider
			{
				GetWanStatus = async cancellationToken =>
				{
					await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);

					return Connected(Public);
				}
			};
			var watchdog = RouterWatchdogTestFactory.Create(options, provider);
			using var cancellationTokenSource = new CancellationTokenSource();

			var check = watchdog.CheckOnceAsync(cancellationTokenSource.Token);

			cancellationTokenSource.Cancel();

			Assert.That(async () => await check, Throws.InstanceOf<OperationCanceledException>());
		}

		[Test]
		public async Task NonPublicWarning_IsNotRepeatedEveryCycle()
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x => x.ReconnectEnabled = false);
			var provider = new FakeRouterProvider
			{
				GetWanStatus = _ => Task.FromResult(Connected(NonPublic))
			};
			var logger = new RecordingLogger<DnsUpdater.Services.RouterWatchdog.RouterWatchdog>();
			var watchdog = RouterWatchdogTestFactory.Create(options, provider, logger: logger);

			await watchdog.CheckOnceAsync(CancellationToken.None);
			await watchdog.CheckOnceAsync(CancellationToken.None);

			Assert.That(logger.Entries.Count(x => x.Level == LogLevel.Warning
				&& x.Message.Contains("not globally reachable")), Is.EqualTo(1));
		}

		[Test]
		public async Task CommunicationRestored_IsReportedWhenRouterBecomesReachable()
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x => x.ReconnectEnabled = false);
			var calls = 0;
			var provider = new FakeRouterProvider
			{
				GetWanStatus = _ =>
				{
					calls++;

					return Task.FromResult(calls == 1
						? Result.CreateErrorResult<WanStatus>("network unreachable")
						: Connected(Public));
				}
			};
			var logger = new RecordingLogger<DnsUpdater.Services.RouterWatchdog.RouterWatchdog>();
			var watchdog = RouterWatchdogTestFactory.Create(options, provider, logger: logger);

			await watchdog.CheckOnceAsync(CancellationToken.None);
			await watchdog.CheckOnceAsync(CancellationToken.None);

			Assert.That(logger.Entries.Any(x =>
				x.Level == LogLevel.Information && x.Message.Contains("reachable again")), Is.True);
			Assert.That(logger.Entries.Any(x =>
				x.Level == LogLevel.Information && x.Message.Contains("public WAN IPv4")), Is.True);
		}

		[Test]
		public async Task HostKeyFailure_IsNotifiedOnceAndNeverTriggersReconnect()
		{
			var options = RouterWatchdogTestFactory.CreateOptions();
			var provider = new FakeRouterProvider
			{
				GetWanStatus = _ => Task.FromResult(Result.CreateErrorResult<WanStatus>(
					$"{RouterCommunicationErrors.HostKeyVerificationFailed} for router.test:22. " +
					"Expected SHA256:expected, received SHA256:actual."))
			};
			var logger = new RecordingLogger<DnsUpdater.Services.RouterWatchdog.RouterWatchdog>();
			var watchdog = RouterWatchdogTestFactory.Create(options, provider, logger: logger);

			await watchdog.CheckOnceAsync(CancellationToken.None);
			await watchdog.CheckOnceAsync(CancellationToken.None);

			Assert.That(provider.ReconnectCalls, Is.Zero);
			Assert.That(logger.Entries.Count(x => x.Level == LogLevel.Error
				&& x.Message.Contains("untrusted SSH host key")), Is.EqualTo(1));
		}

		[Test]
		public async Task Credentials_AreRedactedFromLogs()
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x => x.Router.Password = "super-secret-password");
			var provider = new FakeRouterProvider
			{
				GetWanStatus = _ => Task.FromResult(Result.CreateErrorResult<WanStatus>(
					"Authentication failed for password super-secret-password"))
			};
			var logger = new RecordingLogger<DnsUpdater.Services.RouterWatchdog.RouterWatchdog>();
			var watchdog = RouterWatchdogTestFactory.Create(options, provider, logger: logger);

			await watchdog.CheckOnceAsync(CancellationToken.None);

			Assert.That(logger.Entries, Is.Not.Empty);
			Assert.That(logger.Entries.Select(x => x.Message), Has.None.Contains("super-secret-password"));
			Assert.That(logger.Entries.Select(x => x.Message), Has.Some.Contains("***"));
		}

		[Test]
		public async Task FailedReconnect_IsLoggedOnceAtErrorByWatchdog()
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x => x.ReconnectEnabled = false);
			var provider = new FakeRouterProvider
			{
				Reconnect = _ => Task.FromResult(Result.CreateErrorResult("reconnect rejected"))
			};
			var logger = new RecordingLogger<DnsUpdater.Services.RouterWatchdog.RouterWatchdog>();
			var watchdog = RouterWatchdogTestFactory.Create(options, provider, logger: logger);

			await watchdog.ReconnectManuallyAsync(CancellationToken.None);

			var errors = logger.Entries.Where(x => x.Level == LogLevel.Error).ToArray();
			Assert.That(errors, Has.Length.EqualTo(1));
			Assert.That(errors[0].Message, Does.Contain("Router WAN reconnection failed"));
			Assert.That(errors[0].Message, Does.Contain("reconnect rejected"));
		}

		[Test]
		public async Task ManualReconnect_WorksWhenAutomaticReconnectIsDisabled()
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x => x.ReconnectEnabled = false);
			var provider = new FakeRouterProvider
			{
				GetWanStatus = _ => Task.FromResult(Connected(Public, TimeSpan.FromSeconds(20)))
			};
			var clock = new TestWatchdogClock();
			var monitor = new RouterWanStatusProvider(Microsoft.Extensions.Options.Options.Create(options), clock);
			var trigger = new RecordingDnsUpdateTrigger();
			monitor.Report(RouterWanState.ConnectedPublic, Public, clock.UtcNow, null, TimeSpan.FromHours(2));
			var watchdog = RouterWatchdogTestFactory.Create(options, provider, clock, trigger: trigger,
				monitor: monitor);

			var result = await watchdog.ReconnectManuallyAsync(CancellationToken.None);

			Assert.That(result, Is.EqualTo(ManualReconnectStartResult.Started));
			Assert.That(provider.ReconnectCalls, Is.EqualTo(1));
			Assert.That(monitor.GetSnapshot().State, Is.EqualTo(RouterWanState.ConnectedPublic));
			Assert.That(monitor.FailedReconnectAttempts, Is.Zero);
			Assert.That(trigger.Calls, Is.EqualTo(1));
		}

		[Test]
		public async Task ManualReconnect_FailureDoesNotConsumeAutomaticBudgetOrCooldown()
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x => x.ReconnectEnabled = false);
			var provider = new FakeRouterProvider
			{
				GetWanStatus = _ => Task.FromResult(Connected(NonPublic))
			};
			var clock = new TestWatchdogClock();
			var monitor = new RouterWanStatusProvider(Microsoft.Extensions.Options.Options.Create(options), clock);
			var stateStore = new InMemoryRouterWatchdogStateStore();
			var existingCooldown = clock.UtcNow.AddHours(1);

			await stateStore.SavePolicyAsync(2, existingCooldown, CancellationToken.None);

			var watchdog = RouterWatchdogTestFactory.Create(options, provider, clock, stateStore,
				monitor: monitor);

			var result = await watchdog.ReconnectManuallyAsync(CancellationToken.None);

			Assert.That(result, Is.EqualTo(ManualReconnectStartResult.Started));
			Assert.That(provider.ReconnectCalls, Is.EqualTo(1));
			Assert.That(monitor.FailedReconnectAttempts, Is.EqualTo(2));
			Assert.That(monitor.CooldownUntil, Is.EqualTo(existingCooldown));
		}

		[Test]
		public async Task ManualReconnect_PreventsOverlappingRequests()
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x => x.ReconnectEnabled = false);
			var reconnectStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var releaseReconnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

			var provider = new FakeRouterProvider
			{
				GetWanStatus = _ => Task.FromResult(Connected(Public, TimeSpan.FromSeconds(20))),
				Reconnect = async _ =>
				{
					reconnectStarted.TrySetResult();

					await releaseReconnect.Task;

					return Result.CreateSuccessResult();
				}
			};
			var clock = new TestWatchdogClock();
			var monitor = new RouterWanStatusProvider(Microsoft.Extensions.Options.Options.Create(options), clock);
			monitor.Report(RouterWanState.ConnectedPublic, Public, clock.UtcNow, null, TimeSpan.FromHours(2));
			var watchdog = RouterWatchdogTestFactory.Create(options, provider, clock, monitor: monitor);

			var first = watchdog.TryStartManualReconnect(CancellationToken.None);

			Assert.That(first.Result, Is.EqualTo(ManualReconnectStartResult.Started));

			await reconnectStarted.Task;

			var second = watchdog.TryStartManualReconnect(CancellationToken.None);

			Assert.That(second.Result, Is.EqualTo(ManualReconnectStartResult.AlreadyInProgress));
			Assert.That(provider.ReconnectCalls, Is.EqualTo(1));

			releaseReconnect.TrySetResult();

			await first.Completion;

			Assert.That(provider.MaxConcurrentReconnects, Is.EqualTo(1));
		}

		[Test]
		public void ManualReconnect_WhenWatchdogDisabled_ReturnsDisabled()
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x => x.Enabled = false);
			var provider = new FakeRouterProvider();
			var watchdog = RouterWatchdogTestFactory.Create(options, provider);

			var result = watchdog.TryStartManualReconnect(CancellationToken.None);

			Assert.That(result.Result, Is.EqualTo(ManualReconnectStartResult.Disabled));
			Assert.That(result.Completion.IsCompleted, Is.True);
		}

		[Test]
		public async Task PendingDnsTrigger_IsRetriedUntilSchedulingSucceeds()
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x => x.ReconnectEnabled = false);
			var provider = new FakeRouterProvider
			{
				GetWanStatus = _ => Task.FromResult(Connected(Public))
			};
			var trigger = new RecordingDnsUpdateTrigger();
			trigger.Results.Enqueue(false);
			trigger.Results.Enqueue(true);

			var watchdog = RouterWatchdogTestFactory.Create(options, provider, trigger: trigger);

			await watchdog.CheckOnceAsync(CancellationToken.None);
			await watchdog.CheckOnceAsync(CancellationToken.None);
			await watchdog.CheckOnceAsync(CancellationToken.None);

			Assert.That(trigger.Calls, Is.EqualTo(2));
		}

		[Test]
		public async Task RecoveryOperationThatExceedsBudget_IsNotAcceptedAsSuccess()
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x =>
			{
				x.ReconnectEnabled = false;
				x.ReconnectTimeoutSeconds = 30;
			});
			var clock = new TestWatchdogClock();
			var provider = new FakeRouterProvider
			{
				GetWanStatus = _ =>
				{
					clock.UtcNow = clock.UtcNow.AddSeconds(60);

					return Task.FromResult(Result.CreateSuccessResult(
						WanStatus.Disconnected("router still unavailable")));
				}
			};
			var monitor = new RouterWanStatusProvider(Microsoft.Extensions.Options.Options.Create(options), clock);
			var trigger = new RecordingDnsUpdateTrigger();
			var watchdog = RouterWatchdogTestFactory.Create(options, provider, clock, trigger: trigger,
				monitor: monitor);

			var result = await watchdog.ReconnectManuallyAsync(CancellationToken.None);

			Assert.That(result, Is.EqualTo(ManualReconnectStartResult.Started));
			Assert.That(provider.ReconnectCalls, Is.EqualTo(1));
			Assert.That(monitor.TryGetPublicAddress(out _), Is.False);
			Assert.That(trigger.Calls, Is.Zero);
		}

		[Test]
		public async Task RecoveryVerification_CancellationIsPropagated()
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x => x.ReconnectEnabled = false);
			var statusStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var provider = new FakeRouterProvider
			{
				GetWanStatus = async cancellationToken =>
				{
					statusStarted.TrySetResult();

					await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);

					return Connected(Public);
				}
			};
			var watchdog = RouterWatchdogTestFactory.Create(options, provider);
			using var cancellationTokenSource = new CancellationTokenSource();

			var manual = watchdog.ReconnectManuallyAsync(cancellationTokenSource.Token);

			await statusStarted.Task;

			cancellationTokenSource.Cancel();

			Assert.That(async () => await manual, Throws.InstanceOf<OperationCanceledException>());
		}

		[Test]
		public async Task FailedManualReconnect_DoesNotRefreshOldPublicObservation()
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x => x.ReconnectEnabled = false);
			var clock = new TestWatchdogClock();
			var monitor = new RouterWanStatusProvider(Microsoft.Extensions.Options.Options.Create(options), clock);
			var oldObservation = clock.UtcNow.AddHours(-1);

			monitor.Report(RouterWanState.ConnectedPublic, Public, oldObservation);

			var provider = new FakeRouterProvider
			{
				Reconnect = _ => Task.FromResult(Result.CreateErrorResult("SSH host key verification failed"))
			};
			var watchdog = RouterWatchdogTestFactory.Create(options, provider, clock, monitor: monitor);

			var result = await watchdog.ReconnectManuallyAsync(CancellationToken.None);

			var snapshot = monitor.GetSnapshot();

			Assert.That(result, Is.EqualTo(ManualReconnectStartResult.Started));
			Assert.That(snapshot.State, Is.EqualTo(RouterWanState.ConnectedPublic));
			Assert.That(snapshot.ObservedAt, Is.EqualTo(oldObservation));
			Assert.That(monitor.IsStale(snapshot), Is.True);
			Assert.That(monitor.TryGetPublicAddress(out _), Is.False);
		}

		[Test]
		public async Task ManualRequestDuringMonitoringCheck_DoesNotCauseTwoReconnects()
		{
			var options = RouterWatchdogTestFactory.CreateOptions();
			var statusStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var releaseStatus = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var calls = 0;

			var provider = new FakeRouterProvider
			{
				GetWanStatus = async _ =>
				{
					var call = Interlocked.Increment(ref calls);

					if (call == 1)
					{
						statusStarted.TrySetResult();

						await releaseStatus.Task;
					}

					return call switch
					{
						1 => Connected(NonPublic),
						2 => Result.CreateSuccessResult(WanStatus.Disconnected("router rebooting")),
						_ => Connected(Public)
					};
				}
			};
			var clock = new TestWatchdogClock();
			var monitor = new RouterWanStatusProvider(Microsoft.Extensions.Options.Options.Create(options), clock);
			var watchdog = RouterWatchdogTestFactory.Create(options, provider, clock, monitor: monitor);

			var check = watchdog.CheckOnceAsync(CancellationToken.None);

			await statusStarted.Task;

			var manual = watchdog.TryStartManualReconnect(CancellationToken.None);

			Assert.That(manual.Result, Is.EqualTo(ManualReconnectStartResult.Started));

			releaseStatus.TrySetResult();

			await check;
			await manual.Completion;

			Assert.That(provider.ReconnectCalls, Is.EqualTo(1));
			Assert.That(monitor.GetSnapshot().State, Is.EqualTo(RouterWanState.ConnectedPublic));
		}

		[Test]
		public async Task ManualReconnect_DoesNotAcceptUnchangedPreRebootPublicState()
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x =>
			{
				x.ReconnectEnabled = false;
				x.ReconnectTimeoutSeconds = 30;
			});
			var clock = new TestWatchdogClock();
			var monitor = new RouterWanStatusProvider(Microsoft.Extensions.Options.Options.Create(options), clock);
			var oldUptime = TimeSpan.FromHours(2);

			monitor.Report(RouterWanState.ConnectedPublic, Public, clock.UtcNow, null, oldUptime);

			var provider = new FakeRouterProvider
			{
				GetWanStatus = _ => Task.FromResult(Connected(Public, oldUptime))
			};
			var trigger = new RecordingDnsUpdateTrigger();
			var watchdog = RouterWatchdogTestFactory.Create(options, provider, clock, trigger: trigger,
				monitor: monitor);

			var result = await watchdog.ReconnectManuallyAsync(CancellationToken.None);

			Assert.That(result, Is.EqualTo(ManualReconnectStartResult.Started));
			Assert.That(monitor.TryGetPublicAddress(out _), Is.False);
			Assert.That(monitor.GetSnapshot().State, Is.EqualTo(RouterWanState.Unknown));
			Assert.That(monitor.LastReconnectOutcome, Does.Contain("Failed"));
			Assert.That(monitor.LastReconnectOutcome, Does.Not.Contain("Succeeded"));
			Assert.That(trigger.Calls, Is.Zero);
		}

		[Test]
		public async Task Recovery_AcceptsConfirmedPublicResultAfterOptionalWorkExceedsDeadline()
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x =>
			{
				x.ReconnectEnabled = false;
				x.ReconnectTimeoutSeconds = 30;
			});
			var clock = new TestWatchdogClock();
			var monitor = new RouterWanStatusProvider(Microsoft.Extensions.Options.Options.Create(options), clock);
			var oldUptime = TimeSpan.FromHours(2);

			monitor.Report(RouterWanState.ConnectedPublic, Public, clock.UtcNow, null, oldUptime);

			var provider = new FakeRouterProvider
			{
				GetWanStatus = _ =>
				{
					clock.UtcNow = clock.UtcNow.AddSeconds(20);

					return Task.FromResult(Connected(Public, TimeSpan.FromSeconds(20)));
				}
			};
			var trigger = new RecordingDnsUpdateTrigger();
			var watchdog = RouterWatchdogTestFactory.Create(options, provider, clock, trigger: trigger,
				monitor: monitor);

			var result = await watchdog.ReconnectManuallyAsync(CancellationToken.None);

			Assert.That(result, Is.EqualTo(ManualReconnectStartResult.Started));
			Assert.That(monitor.TryGetPublicAddress(out var address), Is.True);
			Assert.That(address, Is.EqualTo(Public));
			Assert.That(monitor.LastReconnectOutcome, Does.Contain("Succeeded"));
			Assert.That(trigger.Calls, Is.EqualTo(1));
		}

		[Test]
		public async Task ManualReconnect_IsAllowedDuringCooldownWithoutClearingIt()
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x => x.MaxReconnectAttempts = 1);
			var manualAttempt = false;
			var manualCalls = 0;
			var provider = new FakeRouterProvider
			{
				GetWanStatus = _ =>
				{
					if (manualAttempt == false)
					{
						return Task.FromResult(Connected(NonPublic));
					}

					var call = Interlocked.Increment(ref manualCalls);

					return Task.FromResult(call == 1
						? Result.CreateSuccessResult(WanStatus.Disconnected("router rebooting"))
						: Connected(Public));
				}
			};
			var clock = new TestWatchdogClock();
			var monitor = new RouterWanStatusProvider(Microsoft.Extensions.Options.Options.Create(options), clock);
			var watchdog = RouterWatchdogTestFactory.Create(options, provider, clock, monitor: monitor);

			// First check enters cooldown after one unsuccessful automatic attempt.
			await watchdog.CheckOnceAsync(CancellationToken.None);

			var cooldownUntil = monitor.CooldownUntil;

			Assert.That(cooldownUntil, Is.Not.Null);

			manualAttempt = true;

			var result = await watchdog.ReconnectManuallyAsync(CancellationToken.None);

			Assert.That(result, Is.EqualTo(ManualReconnectStartResult.Started));
			Assert.That(provider.ReconnectCalls, Is.EqualTo(2));
			Assert.That(monitor.CooldownUntil, Is.EqualTo(cooldownUntil));
			Assert.That(monitor.FailedReconnectAttempts, Is.EqualTo(1));
			Assert.That(monitor.GetSnapshot().State, Is.EqualTo(RouterWanState.ConnectedPublic));
		}

		[Test]
		public async Task StateLoadFailure_BlocksMonitoringAndReconnect()
		{
			var options = RouterWatchdogTestFactory.CreateOptions();
			var statusCalled = false;
			var provider = new FakeRouterProvider
			{
				GetWanStatus = _ =>
				{
					statusCalled = true;

					return Task.FromResult(Connected(Public));
				}
			};
			var monitor = new RouterWanStatusProvider(Microsoft.Extensions.Options.Options.Create(options),
				new TestWatchdogClock());
			var logger = new RecordingLogger<DnsUpdater.Services.RouterWatchdog.RouterWatchdog>();
			var watchdog = RouterWatchdogTestFactory.Create(options, provider,
				stateStore: new ThrowingRouterWatchdogStateStore { FailLoad = true }, logger: logger,
				monitor: monitor);

			await watchdog.CheckOnceAsync(CancellationToken.None);

			Assert.That(statusCalled, Is.False);
			Assert.That(provider.ReconnectCalls, Is.Zero);
			Assert.That(monitor.GetSnapshot().State, Is.EqualTo(RouterWanState.Unknown));
			Assert.That(monitor.TryGetPublicAddress(out _), Is.False);
			var error = logger.Entries.Single(x => x.Level == LogLevel.Error);
			Assert.That(error.Exception, Is.InstanceOf<RouterWatchdogStateException>());
		}

		[Test]
		public async Task StateSaveFailure_BlocksReconnectBeforeCommand()
		{
			var options = RouterWatchdogTestFactory.CreateOptions();
			var provider = new FakeRouterProvider
			{
				GetWanStatus = _ => Task.FromResult(Connected(NonPublic))
			};
			var monitor = new RouterWanStatusProvider(Microsoft.Extensions.Options.Options.Create(options),
				new TestWatchdogClock());
			var watchdog = RouterWatchdogTestFactory.Create(options, provider,
				stateStore: new ThrowingRouterWatchdogStateStore { FailSave = true }, monitor: monitor);

			await Assert.ThrowsAsync<RouterWatchdogStateException>(() =>
				watchdog.CheckOnceAsync(CancellationToken.None));

			Assert.That(provider.ReconnectCalls, Is.Zero);
			Assert.That(monitor.FailedReconnectAttempts, Is.Zero);
		}

		[Test]
		public async Task ManualReconnect_StateLoadFailure_DoesNotCallReconnect()
		{
			var options = RouterWatchdogTestFactory.CreateOptions();
			var provider = new FakeRouterProvider
			{
				GetWanStatus = _ => Task.FromResult(Connected(Public))
			};
			var logger = new RecordingLogger<DnsUpdater.Services.RouterWatchdog.RouterWatchdog>();
			var watchdog = RouterWatchdogTestFactory.Create(options, provider,
				stateStore: new ThrowingRouterWatchdogStateStore { FailLoad = true }, logger: logger);

			var result = await watchdog.ReconnectManuallyAsync(CancellationToken.None);

			Assert.That(result, Is.EqualTo(ManualReconnectStartResult.Started));
			Assert.That(provider.ReconnectCalls, Is.Zero);
			var error = logger.Entries.Single(x => x.Level == LogLevel.Error);
			Assert.That(error.Exception, Is.InstanceOf<RouterWatchdogStateException>());
			Assert.That(error.Message, Does.Contain("unavailable watchdog state"));
		}
	}

	public class RouterWanStatusProviderTests
	{
		[Test]
		public void TryGetPublicAddress_ReturnsOnlyFreshPublicSnapshot()
		{
			var options = RouterWatchdogTestFactory.CreateOptions();
			var clock = new TestWatchdogClock();
			var monitor = new RouterWanStatusProvider(Microsoft.Extensions.Options.Options.Create(options), clock);
			var address = IPAddress.Parse("8.8.8.8");

			monitor.Report(RouterWanState.ConnectedPublic, address, clock.UtcNow);

			Assert.That(monitor.TryGetPublicAddress(out var result), Is.True);
			Assert.That(result, Is.EqualTo(address));

			clock.UtcNow = clock.UtcNow.AddSeconds(options.CheckIntervalSeconds * 3 + 1);

			Assert.That(monitor.IsStale(monitor.GetSnapshot()), Is.True);
			Assert.That(monitor.TryGetPublicAddress(out _), Is.False);
		}

		[Test]
		public void TryGetPublicAddress_ReturnsFalseForNonPublicOrReconnectingState()
		{
			var options = RouterWatchdogTestFactory.CreateOptions();
			var clock = new TestWatchdogClock();
			var monitor = new RouterWanStatusProvider(Microsoft.Extensions.Options.Options.Create(options), clock);

			monitor.Report(RouterWanState.ConnectedNonPublic, IPAddress.Parse("100.64.0.1"), clock.UtcNow);

			Assert.That(monitor.TryGetPublicAddress(out _), Is.False);

			monitor.Report(RouterWanState.Reconnecting, null, clock.UtcNow);

			Assert.That(monitor.TryGetPublicAddress(out _), Is.False);
		}

		[Test]
		public void StatusMetadata_TracksRouterUptimeAndReconnectOutcome()
		{
			var options = RouterWatchdogTestFactory.CreateOptions();
			var clock = new TestWatchdogClock();
			var monitor = new RouterWanStatusProvider(Microsoft.Extensions.Options.Options.Create(options), clock);
			var uptime = TimeSpan.FromSeconds(12345.67);

			monitor.Report(RouterWanState.ConnectedPublic, IPAddress.Parse("8.8.8.8"), clock.UtcNow,
				null, uptime);
			monitor.ReportReconnectOutcome("Succeeded — public IPv4 8.8.8.8.");

			Assert.That(monitor.GetSnapshot().RouterUptime, Is.EqualTo(uptime));
			Assert.That(monitor.LastReconnectOutcome, Does.Contain("Succeeded"));
		}

		[Test]
		public void StatusMetadata_TracksLastSuccessfulCheckAndPolicy()
		{
			var options = RouterWatchdogTestFactory.CreateOptions();
			var clock = new TestWatchdogClock();
			var monitor = new RouterWanStatusProvider(Microsoft.Extensions.Options.Options.Create(options), clock);
			var cooldownUntil = clock.UtcNow.AddHours(1);

			monitor.Report(RouterWanState.ConnectedPublic, IPAddress.Parse("8.8.8.8"), clock.UtcNow);
			monitor.ReportSuccessfulCheck(clock.UtcNow);

			Assert.That(monitor.LastSuccessfulCheck, Is.EqualTo(clock.UtcNow));

			clock.UtcNow = clock.UtcNow.AddSeconds(10);

			monitor.Report(RouterWanState.CommunicationFailure, null, clock.UtcNow, "unreachable");

			Assert.That(monitor.LastSuccessfulCheck, Is.EqualTo(clock.UtcNow.AddSeconds(-10)));

			monitor.ReportPolicy(3, cooldownUntil);

			Assert.That(monitor.FailedReconnectAttempts, Is.EqualTo(3));
			Assert.That(monitor.CooldownUntil, Is.EqualTo(cooldownUntil));
		}
	}
}
