using System.Net;
using DnsUpdater.Models;
using DnsUpdater.Services.RouterWatchdog;

namespace DnsUpdater.Tests.Services.RouterWatchdog
{
	/// <summary>
	/// Session-based recovery evidence. Keenetic reconnection does not reboot the
	/// router, so a new WAN session is the only proof that the command worked when
	/// no disconnect was observed.
	/// </summary>
	public class RouterWatchdogSessionEvidenceTests
	{
		private static readonly IPAddress PublicAddress = IPAddress.Parse("8.8.8.8");

		private static readonly IPAddress NonPublicAddress = IPAddress.Parse("100.64.0.10");

		[Test]
		public async Task AutomaticReconnect_AcceptsNewSessionWithoutObservedDisconnect()
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x => x.ReconnectTimeoutSeconds = 30);
			var clock = new TestWatchdogClock();
			var monitor = new RouterWanStatusProvider(Microsoft.Extensions.Options.Options.Create(options), clock);
			var calls = 0;

			var provider = new FakeRouterProvider
			{
				GetWanStatus = _ =>
				{
					var call = Interlocked.Increment(ref calls);

					return Task.FromResult(call == 1
						? Result.CreateSuccessResult(WanStatus.Connected(NonPublicAddress, null,
							TimeSpan.FromHours(1), "session-1", TimeSpan.FromHours(1)))
						: Result.CreateSuccessResult(WanStatus.Connected(PublicAddress, null,
							TimeSpan.FromHours(1), "session-2", TimeSpan.FromSeconds(5))));
				}
			};
			var trigger = new RecordingDnsUpdateTrigger();
			var watchdog = RouterWatchdogTestFactory.Create(options, provider, clock, trigger: trigger,
				monitor: monitor);

			await watchdog.CheckOnceAsync(CancellationToken.None);

			Assert.That(provider.ReconnectCalls, Is.EqualTo(1));
			Assert.That(monitor.TryGetPublicAddress(out var address), Is.True);
			Assert.That(address, Is.EqualTo(PublicAddress));
			Assert.That(monitor.LastReconnectOutcome, Does.Contain("Succeeded"));
			Assert.That(monitor.GetSnapshot().SessionId, Is.EqualTo("session-2"));
			Assert.That(trigger.Calls, Is.EqualTo(1));
		}

		[Test]
		public async Task AutomaticReconnect_UnchangedSessionIsNotAcceptedAsRecovery()
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x => x.ReconnectTimeoutSeconds = 30);
			var clock = new TestWatchdogClock();
			var monitor = new RouterWanStatusProvider(Microsoft.Extensions.Options.Options.Create(options), clock);
			var calls = 0;

			var provider = new FakeRouterProvider
			{
				GetWanStatus = _ =>
				{
					var call = Interlocked.Increment(ref calls);

					return Task.FromResult(call == 1
						? Result.CreateSuccessResult(WanStatus.Connected(NonPublicAddress, null,
							TimeSpan.FromHours(1), "session-1", TimeSpan.FromHours(1)))
						: Result.CreateSuccessResult(WanStatus.Connected(PublicAddress, null,
							TimeSpan.FromHours(1), "session-1", TimeSpan.FromHours(1).Add(TimeSpan.FromSeconds(10)))));
				}
			};
			var trigger = new RecordingDnsUpdateTrigger();
			var watchdog = RouterWatchdogTestFactory.Create(options, provider, clock, trigger: trigger,
				monitor: monitor);

			await watchdog.CheckOnceAsync(CancellationToken.None);

			Assert.That(provider.ReconnectCalls, Is.EqualTo(1));
			Assert.That(monitor.TryGetPublicAddress(out _), Is.False);
			Assert.That(monitor.LastReconnectOutcome, Does.Contain("Failed"));
			Assert.That(trigger.Calls, Is.Zero);
		}

		[Test]
		public async Task ManualReconnect_UsesProviderBaselineWhenNoPreviousObservationExists()
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x =>
			{
				x.ReconnectEnabled = false;
				x.ReconnectTimeoutSeconds = 30;
			});
			var clock = new TestWatchdogClock();
			var monitor = new RouterWanStatusProvider(Microsoft.Extensions.Options.Options.Create(options), clock);

			var provider = new FakeRouterProvider
			{
				ReconnectBaseline = new WanSessionBaseline("session-before", TimeSpan.FromSeconds(30)),
				GetWanStatus = _ => Task.FromResult(Result.CreateSuccessResult(
					WanStatus.Connected(PublicAddress, null, TimeSpan.FromHours(1), "session-after",
						TimeSpan.FromSeconds(2))))
			};
			var trigger = new RecordingDnsUpdateTrigger();
			var watchdog = RouterWatchdogTestFactory.Create(options, provider, clock, trigger: trigger,
				monitor: monitor);

			var result = await watchdog.ReconnectManuallyAsync(CancellationToken.None);

			Assert.That(result, Is.EqualTo(ManualReconnectStartResult.Started));
			Assert.That(monitor.TryGetPublicAddress(out _), Is.True);
			Assert.That(monitor.LastReconnectOutcome, Does.Contain("Succeeded"));
			Assert.That(trigger.Calls, Is.EqualTo(1));
		}

		[Test]
		public async Task FailedReconnect_WithUncertainOutcomeSuspendsDnsUpdates()
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x =>
			{
				x.ReconnectEnabled = false;
				x.ReconnectTimeoutSeconds = 30;
			});
			var clock = new TestWatchdogClock();
			var monitor = new RouterWanStatusProvider(Microsoft.Extensions.Options.Options.Create(options), clock);

			monitor.Report(RouterWanState.ConnectedPublic, PublicAddress, clock.UtcNow, null,
				TimeSpan.FromHours(1), "session-1", TimeSpan.FromHours(1));

			var provider = new FakeRouterProvider
			{
				Reconnect = _ => Task.FromResult(Result.CreateErrorResult(
					$"{RouterCommunicationErrors.ReconnectOutcomeUncertain}. " +
					"The WAN interface may have been left disabled."))
			};
			var trigger = new RecordingDnsUpdateTrigger();
			var watchdog = RouterWatchdogTestFactory.Create(options, provider, clock, trigger: trigger,
				monitor: monitor);

			await watchdog.ReconnectManuallyAsync(CancellationToken.None);

			var snapshot = monitor.GetSnapshot();

			Assert.That(snapshot.State, Is.EqualTo(RouterWanState.Unknown));
			Assert.That(snapshot.Address, Is.Null);
			Assert.That(monitor.TryGetPublicAddress(out _), Is.False);
			Assert.That(trigger.Calls, Is.Zero);
			Assert.That(monitor.LastReconnectOutcome, Does.Contain("Failed"));
		}

		[Test]
		public async Task UnexpectedReconnectFailureSuspendsDnsUntilFreshCheck()
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x =>
			{
				x.ReconnectEnabled = false;
				x.ReconnectTimeoutSeconds = 30;
			});
			var clock = new TestWatchdogClock();
			var monitor = new RouterWanStatusProvider(Microsoft.Extensions.Options.Options.Create(options), clock);

			monitor.Report(RouterWanState.ConnectedPublic, PublicAddress, clock.UtcNow, null,
				TimeSpan.FromHours(1), "session-1", TimeSpan.FromHours(1));

			var provider = new FakeRouterProvider
			{
				Reconnect = _ => throw new InvalidOperationException("transport failure")
			};
			var trigger = new RecordingDnsUpdateTrigger();
			var watchdog = RouterWatchdogTestFactory.Create(options, provider, clock, trigger: trigger,
				monitor: monitor);

			await watchdog.ReconnectManuallyAsync(CancellationToken.None);

			Assert.That(monitor.GetSnapshot().State, Is.EqualTo(RouterWanState.Unknown));
			Assert.That(monitor.GetSnapshot().Address, Is.Null);
			Assert.That(monitor.TryGetPublicAddress(out _), Is.False);
			Assert.That(trigger.Calls, Is.Zero);
		}

		[Test]
		public async Task Recovery_CommunicationFailureIsNotEvidenceOfANewSession()
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x =>
			{
				x.ReconnectEnabled = false;
				x.ReconnectTimeoutSeconds = 30;
			});
			var clock = new TestWatchdogClock();
			var monitor = new RouterWanStatusProvider(Microsoft.Extensions.Options.Options.Create(options), clock);
			var calls = 0;

			monitor.Report(RouterWanState.ConnectedPublic, PublicAddress, clock.UtcNow, null,
				TimeSpan.FromHours(1), "session-1", TimeSpan.FromHours(1));

			var provider = new FakeRouterProvider
			{
				GetWanStatus = _ => Task.FromResult(Interlocked.Increment(ref calls) == 1
					? Result.CreateErrorResult<WanStatus>("network unreachable")
					: Result.CreateSuccessResult(WanStatus.Connected(PublicAddress, null,
						TimeSpan.FromHours(1).Add(TimeSpan.FromSeconds(10)), "session-1",
						TimeSpan.FromHours(1).Add(TimeSpan.FromSeconds(10)))))
			};
			var trigger = new RecordingDnsUpdateTrigger();
			var watchdog = RouterWatchdogTestFactory.Create(options, provider, clock, trigger: trigger,
				monitor: monitor);

			await watchdog.ReconnectManuallyAsync(CancellationToken.None);

			Assert.That(monitor.TryGetPublicAddress(out _), Is.False);
			Assert.That(monitor.LastReconnectOutcome, Does.Contain("Failed"));
			Assert.That(trigger.Calls, Is.Zero);
		}

		[Test]
		public async Task Recovery_PrefersFreshProviderBaselineOverOlderSnapshot()
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x =>
			{
				x.ReconnectEnabled = false;
				x.ReconnectTimeoutSeconds = 30;
			});
			var clock = new TestWatchdogClock();
			var monitor = new RouterWanStatusProvider(Microsoft.Extensions.Options.Options.Create(options), clock);

			monitor.Report(RouterWanState.ConnectedPublic, PublicAddress, clock.UtcNow, null,
				TimeSpan.FromHours(1), "session-before-snapshot", TimeSpan.FromHours(1));

			var provider = new FakeRouterProvider
			{
				// The router had already started a new session before the command.
				ReconnectBaseline = new WanSessionBaseline("session-at-command", TimeSpan.FromHours(1)),
				GetWanStatus = _ => Task.FromResult(Result.CreateSuccessResult(
					WanStatus.Connected(PublicAddress, null,
						TimeSpan.FromHours(1).Add(TimeSpan.FromSeconds(10)), "session-at-command",
						TimeSpan.FromHours(1).Add(TimeSpan.FromSeconds(10)))))
			};
			var trigger = new RecordingDnsUpdateTrigger();
			var watchdog = RouterWatchdogTestFactory.Create(options, provider, clock, trigger: trigger,
				monitor: monitor);

			await watchdog.ReconnectManuallyAsync(CancellationToken.None);

			Assert.That(monitor.TryGetPublicAddress(out _), Is.False);
			Assert.That(monitor.LastReconnectOutcome, Does.Contain("Failed"));
			Assert.That(trigger.Calls, Is.Zero);
		}

		[Test]
		public async Task Recovery_FreshBaselineOverridesStaleRouterUptime()
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x =>
			{
				x.ReconnectEnabled = false;
				x.ReconnectTimeoutSeconds = 30;
			});
			var clock = new TestWatchdogClock();
			var monitor = new RouterWanStatusProvider(Microsoft.Extensions.Options.Options.Create(options), clock);

			// The monitoring snapshot predates an unrelated reboot, so its router
			// uptime is much larger than the current value.
			monitor.Report(RouterWanState.ConnectedPublic, PublicAddress, clock.UtcNow, null,
				TimeSpan.FromHours(1), "session-in-snapshot", TimeSpan.FromHours(1));

			var provider = new FakeRouterProvider
			{
				ReconnectBaseline = new WanSessionBaseline("session-at-command", TimeSpan.FromHours(1)),
				GetWanStatus = _ => Task.FromResult(Result.CreateSuccessResult(
					WanStatus.Connected(PublicAddress, null, TimeSpan.FromMinutes(2), "session-at-command",
						TimeSpan.FromHours(1).Add(TimeSpan.FromSeconds(10)))))
			};
			var trigger = new RecordingDnsUpdateTrigger();
			var watchdog = RouterWatchdogTestFactory.Create(options, provider, clock, trigger: trigger,
				monitor: monitor);

			await watchdog.ReconnectManuallyAsync(CancellationToken.None);

			Assert.That(monitor.TryGetPublicAddress(out _), Is.False);
			Assert.That(monitor.LastReconnectOutcome, Does.Contain("Failed"));
			Assert.That(trigger.Calls, Is.Zero);
		}

		[Test]
		public async Task ManualReconnect_UnchangedSessionIsNotAcceptedAsRecovery()
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x =>
			{
				x.ReconnectEnabled = false;
				x.ReconnectTimeoutSeconds = 30;
			});
			var clock = new TestWatchdogClock();
			var monitor = new RouterWanStatusProvider(Microsoft.Extensions.Options.Options.Create(options), clock);

			var provider = new FakeRouterProvider
			{
				GetWanStatus = _ => Task.FromResult(Result.CreateSuccessResult(
					WanStatus.Connected(PublicAddress, null, TimeSpan.FromHours(1), "session-1",
						TimeSpan.FromHours(1))))
			};
			var watchdog = RouterWatchdogTestFactory.Create(options, provider, clock, monitor: monitor);

			monitor.Report(RouterWanState.ConnectedPublic, PublicAddress, clock.UtcNow, null,
				TimeSpan.FromHours(1), "session-1", TimeSpan.FromHours(1));

			await watchdog.ReconnectManuallyAsync(CancellationToken.None);

			// Identical provider baseline and observed status must not count as a new
			// session; the reconnect is reported as unverified.
			Assert.That(monitor.LastReconnectOutcome, Does.Contain("Failed"));
		}
	}
}
