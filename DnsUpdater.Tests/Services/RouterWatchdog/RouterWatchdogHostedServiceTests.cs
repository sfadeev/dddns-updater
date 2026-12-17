using System.Net;
using DnsUpdater.Models;
using DnsUpdater.Services.RouterWatchdog;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DnsUpdater.Tests.Services.RouterWatchdog
{
	public class RouterWatchdogHostedServiceTests
	{
		private sealed class SignalDelayClock : IWatchdogClock
		{
			public DateTimeOffset UtcNow { get; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

			public TaskCompletionSource DelayStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

			public async Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
			{
				DelayStarted.TrySetResult();

				await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
			}
		}

		[Test]
		public async Task StateSaveFailure_IsLoggedOnceByHostedService()
		{
			var options = RouterWatchdogTestFactory.CreateOptions();
			var nonPublic = IPAddress.Parse("100.127.131.212");
			var provider = new FakeRouterProvider
			{
				GetWanStatus = _ => Task.FromResult(Result.CreateSuccessResult(
					WanStatus.Connected(nonPublic, null, TimeSpan.FromHours(2))))
			};
			var clock = new SignalDelayClock();
			var store = new ThrowingRouterWatchdogStateStore { FailSave = true };
			var monitor = new RouterWanStatusProvider(Options.Create(options), clock);
			var watchdog = new DnsUpdater.Services.RouterWatchdog.RouterWatchdog(
				new RecordingLogger<DnsUpdater.Services.RouterWatchdog.RouterWatchdog>(),
				Options.Create(options), new FakeRouterProviderFactory(provider), store, monitor,
				new RecordingDnsUpdateTrigger(), new RouterWanWriteCoordinator(monitor), clock);
			var logger = new RecordingLogger<RouterWatchdogHostedService>();
			var service = new RouterWatchdogHostedService(logger, Options.Create(options), watchdog, clock);

			await service.StartAsync(CancellationToken.None);
			await clock.DelayStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
			await service.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

			var error = logger.Entries.Single(x => x.Level == LogLevel.Error);
			Assert.That(error.Message, Does.Contain("Router watchdog monitoring cycle failed"));
			Assert.That(error.Exception, Is.InstanceOf<RouterWatchdogStateException>());
		}
	}
}
