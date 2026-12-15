using System.Net;
using DnsUpdater.Models;
using DnsUpdater.Services.RouterWatchdog;

namespace DnsUpdater.Tests.Services.RouterWatchdog
{
	public class RouterWatchdogAddressChangeTests
	{
		private static readonly IPAddress FirstAddress = IPAddress.Parse("8.8.8.8");
		private static readonly IPAddress SecondAddress = IPAddress.Parse("1.2.3.4");
		private static readonly IPAddress NonPublicAddress = IPAddress.Parse("100.64.0.10");

		private static Result<WanStatus> Connected(IPAddress address, TimeSpan? uptime = null)
		{
			return Result.CreateSuccessResult(WanStatus.Connected(address, null,
				uptime ?? TimeSpan.FromSeconds(30)));
		}

		[Test]
		public async Task PublicAddressChange_TriggersOncePerNewAddress()
		{
			var addresses = new[] { FirstAddress, FirstAddress, SecondAddress, SecondAddress, FirstAddress };
			var calls = 0;
			var provider = new FakeRouterProvider
			{
				GetWanStatus = _ => Task.FromResult(Connected(addresses[Math.Min(calls++, addresses.Length - 1)]))
			};
			var options = RouterWatchdogTestFactory.CreateOptions(x => x.ReconnectEnabled = false);
			var trigger = new RecordingDnsUpdateTrigger();
			var watchdog = RouterWatchdogTestFactory.Create(options, provider, trigger: trigger);

			await watchdog.CheckOnceAsync(CancellationToken.None);
			await watchdog.CheckOnceAsync(CancellationToken.None);
			await watchdog.CheckOnceAsync(CancellationToken.None);
			await watchdog.CheckOnceAsync(CancellationToken.None);
			await watchdog.CheckOnceAsync(CancellationToken.None);

			Assert.That(trigger.Calls, Is.EqualTo(3));
		}

		[Test]
		public async Task SamePublicAddressAfterInterruption_DoesNotTriggerAgain()
		{
			var statuses = new[]
			{
				Connected(FirstAddress),
				Result.CreateSuccessResult(WanStatus.Disconnected("down")),
				Connected(FirstAddress)
			};
			var calls = 0;
			var provider = new FakeRouterProvider
			{
				GetWanStatus = _ => Task.FromResult(statuses[Math.Min(calls++, statuses.Length - 1)])
			};
			var options = RouterWatchdogTestFactory.CreateOptions(x => x.ReconnectEnabled = false);
			var trigger = new RecordingDnsUpdateTrigger();
			var watchdog = RouterWatchdogTestFactory.Create(options, provider, trigger: trigger);

			await watchdog.CheckOnceAsync(CancellationToken.None);
			await watchdog.CheckOnceAsync(CancellationToken.None);
			await watchdog.CheckOnceAsync(CancellationToken.None);

			Assert.That(trigger.Calls, Is.EqualTo(1));
		}
	}
}
