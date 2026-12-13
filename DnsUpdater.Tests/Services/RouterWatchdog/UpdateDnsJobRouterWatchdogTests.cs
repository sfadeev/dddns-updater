using System.Net;
using DnsUpdater.Models;
using DnsUpdater.Services;
using DnsUpdater.Services.Jobs;
using DnsUpdater.Services.RouterWatchdog;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DnsUpdater.Tests.Services.RouterWatchdog
{
	public class UpdateDnsJobRouterWatchdogTests
	{
		private static readonly IPAddress Public = IPAddress.Parse("8.8.8.8");
		private static readonly IPAddress NonPublic = IPAddress.Parse("100.127.131.212");

		private sealed class Harness
		{
			public TestWatchdogClock Clock { get; } = new();

			public FakeIpProvider IpProvider { get; } = new();

			public FakeDnsProvider DnsProvider { get; } = new();

			public FakeUpdateStorage Storage { get; } = new();

			public RecordingMessageSender Messages { get; } = new();

			public RouterWanStatusProvider Monitor { get; }

			public RouterWanWriteCoordinator WriteCoordinator { get; }

			public UpdateDnsJob Job { get; }

			public Harness(RouterWatchdogOptions options, bool includeDnsProvider = true,
				IIpResolver? resolver = null)
			{
				Monitor = new RouterWanStatusProvider(Options.Create(options), Clock);
				WriteCoordinator = new RouterWanWriteCoordinator(Monitor);

				var values = new Dictionary<string, string?>();

				if (includeDnsProvider)
				{
					values["Providers:0:Provider"] = "fake";
					values["Providers:0:Domains:0"] = "example.test";
				}

				var configuration = new ConfigurationBuilder()
					.AddInMemoryCollection(values)
					.Build();

				var services = new ServiceCollection();

				services.AddKeyedSingleton<IDnsProvider>("fake", DnsProvider);

				var serviceProvider = services.BuildServiceProvider();

				var keyedProvider = new KeyedServiceProvider<IDnsProvider>(serviceProvider);

				Job = new UpdateDnsJob(NullLogger<UpdateDnsJob>.Instance, configuration, resolver ?? new FakeIpResolver(),
					IpProvider, keyedProvider, new FakeHealthcheckService(), Messages, Storage, Monitor,
					WriteCoordinator);
			}

			public Task RunAsync()
			{
				return Job.ExecuteAsync(CancellationToken.None);
			}

			public void Report(RouterWanState state, IPAddress? address, TimeSpan? age = null)
			{
				Monitor.Report(state, address, Clock.UtcNow - (age ?? TimeSpan.Zero));
			}
		}

		[Test]
		public async Task WatchdogDisabled_PreservesExternalIpProviderBehavior()
		{
			var options = new RouterWatchdogOptions { Enabled = false };
			var harness = new Harness(options);

			harness.Report(RouterWanState.ConnectedNonPublic, NonPublic);

			await harness.RunAsync();

			Assert.That(harness.IpProvider.Calls, Is.EqualTo(1));
			Assert.That(harness.DnsProvider.Updates, Has.Count.EqualTo(1));
			Assert.That(harness.DnsProvider.Updates[0].Address, Is.EqualTo(Public));
		}

		[Test]
		public async Task WatchdogEnabled_UsesRouterAddressAndSkipsExternalProviders()
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x => x.ReconnectEnabled = false);
			var harness = new Harness(options);

			harness.Report(RouterWanState.ConnectedPublic, Public);

			await harness.RunAsync();

			Assert.That(harness.IpProvider.Calls, Is.Zero);
			Assert.That(harness.DnsProvider.Updates, Has.Count.EqualTo(1));
			Assert.That(harness.DnsProvider.Updates[0].Address, Is.EqualTo(Public));
		}

		[Test]
		[TestCase(RouterWanState.ConnectedNonPublic)]
		[TestCase(RouterWanState.Disconnected)]
		[TestCase(RouterWanState.Unknown)]
		[TestCase(RouterWanState.CommunicationFailure)]
		[TestCase(RouterWanState.Reconnecting)]
		public async Task WatchdogEnabled_WithoutConfirmedPublicAddress_SuspendsDnsUpdates(
			RouterWanState state)
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x => x.ReconnectEnabled = false);
			var harness = new Harness(options);

			harness.Report(state, state == RouterWanState.ConnectedNonPublic ? NonPublic : null);

			await harness.RunAsync();

			Assert.That(harness.IpProvider.Calls, Is.Zero);
			Assert.That(harness.DnsProvider.Updates, Is.Empty);
			Assert.That(harness.Storage.Records, Is.Empty);
		}

		[Test]
		public async Task WatchdogEnabled_StalePublicSnapshot_SuspendsDnsUpdates()
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x => x.ReconnectEnabled = false);
			var harness = new Harness(options);

			harness.Report(RouterWanState.ConnectedPublic, Public,
				TimeSpan.FromSeconds(options.CheckIntervalSeconds * 3 + 1));

			await harness.RunAsync();

			Assert.That(harness.DnsProvider.Updates, Is.Empty);
			Assert.That(harness.IpProvider.Calls, Is.Zero);
		}

		[Test]
		public async Task WatchdogEnabled_DnsUpdatesResumeAfterPublicAddressIsConfirmed()
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x => x.ReconnectEnabled = false);
			var harness = new Harness(options);

			harness.Report(RouterWanState.ConnectedNonPublic, NonPublic);

			await harness.RunAsync();

			Assert.That(harness.DnsProvider.Updates, Is.Empty);

			harness.Report(RouterWanState.ConnectedPublic, Public);

			await harness.RunAsync();

			Assert.That(harness.IpProvider.Calls, Is.Zero);
			Assert.That(harness.DnsProvider.Updates, Has.Count.EqualTo(1));
			Assert.That(harness.DnsProvider.Updates[0].Address, Is.EqualTo(Public));
		}

		[Test]
		public async Task WatchdogEnabled_WorksWithoutConfiguredDnsProviders()
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x => x.ReconnectEnabled = false);
			var harness = new Harness(options, includeDnsProvider: false);

			harness.Report(RouterWanState.ConnectedPublic, Public);

			await Assert.DoesNotThrowAsync(harness.RunAsync);

			Assert.That(harness.IpProvider.Calls, Is.Zero);
			Assert.That(harness.DnsProvider.Updates, Is.Empty);
		}

		[Test]
		public async Task WatchdogEnabled_DnsWriteIsSkippedWhenReconnectionStartsDuringResolution()
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x => x.ReconnectEnabled = false);
			var resolver = new BlockingIpResolver();
			var harness = new Harness(options, resolver: resolver);

			harness.Report(RouterWanState.ConnectedPublic, Public);

			var run = harness.RunAsync();

			await resolver.Started.Task;

			// Reconnection invalidation happens after the job has already read a
			// public snapshot, but before the actual provider write.
			harness.Monitor.Report(RouterWanState.Reconnecting, null, harness.Clock.UtcNow);

			resolver.Release.TrySetResult();

			await run;

			Assert.That(harness.DnsProvider.Updates, Is.Empty);
			Assert.That(harness.Storage.Records, Is.Empty);
		}
	}
}
