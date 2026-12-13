using DnsUpdater.Controllers;
using DnsUpdater.Models;
using DnsUpdater.Services;
using DnsUpdater.Services.RouterWatchdog;
using DnsUpdater.Tests.Services.RouterWatchdog;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DnsUpdater.Tests.Controllers
{
	public class HomeControllerRouterWatchdogTests
	{
		private sealed class FakeHostApplicationLifetime : IHostApplicationLifetime
		{
			public CancellationToken ApplicationStarted => CancellationToken.None;

			public CancellationToken ApplicationStopping => CancellationToken.None;

			public CancellationToken ApplicationStopped => CancellationToken.None;

			public void StopApplication()
			{
			}
		}

		[Test]
		public void RouterWatchdogStatus_ReturnsUptimeOutcomeAndReconnectStart()
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x => x.ReconnectEnabled = false);
			var clock = new TestWatchdogClock();
			var monitor = new RouterWanStatusProvider(Options.Create(options), clock);
			var reconnectingAt = clock.UtcNow.AddSeconds(-42);

			monitor.Report(RouterWanState.Reconnecting, null, reconnectingAt, "WAN reconnection in progress.",
				TimeSpan.FromSeconds(12345));
			monitor.ReportReconnectOutcome("In progress");

			var watchdog = RouterWatchdogTestFactory.Create(options, new FakeRouterProvider(), clock,
				monitor: monitor);
			var controller = new HomeController(NullLogger<HomeController>.Instance, new FakeUpdateStorage(),
				Options.Create(options), monitor, watchdog, clock, new FakeHostApplicationLifetime());

			var action = controller.RouterWatchdogStatus();
			var json = action as JsonResult;
			var status = json?.Value as RouterWatchdogViewModel;

			Assert.That(status, Is.Not.Null);
			Assert.That(status!.RouterUptime, Is.EqualTo("03:25:45"));
			Assert.That(status.LastReconnectOutcome, Is.EqualTo("In progress"));
			Assert.That(status.ReconnectStartedAt, Is.EqualTo(reconnectingAt));
			Assert.That(status.CanReconnect, Is.False);
		}
	}
}
