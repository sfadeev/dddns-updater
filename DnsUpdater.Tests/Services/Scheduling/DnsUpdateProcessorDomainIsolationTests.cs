using System.Net;
using DnsUpdater.Models;
using DnsUpdater.Services;
using DnsUpdater.Services.RouterWatchdog;
using DnsUpdater.Tests.Services.RouterWatchdog;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DnsUpdater.Tests.Services.Scheduling
{
	public class DnsUpdateProcessorDomainIsolationTests
	{
		private static readonly IPAddress Current = IPAddress.Parse("8.8.8.8");

		private sealed class DomainAwareIpResolver(Func<string, Task<DnsResolutionResult>> handler) : IIpResolver
		{
			public Task<DnsResolutionResult> ResolveIpAddress(string hostNameOrAddress,
				CancellationToken cancellationToken)
			{
				return handler(hostNameOrAddress);
			}
		}

		private static DnsUpdateProcessor CreateProcessor(ScriptedDnsProvider provider, FakeUpdateStorage storage,
			RecordingMessageSender messages)
		{
			var services = new ServiceCollection();

			services.AddKeyedSingleton<IDnsProvider>("fake", provider);

			var serviceProvider = services.BuildServiceProvider();
			var keyedProvider = new KeyedServiceProvider<IDnsProvider>(serviceProvider);
			var monitor = new RouterWanStatusProvider(
				Options.Create(new RouterWatchdogOptions { Enabled = false }), new TestWatchdogClock());

			return new DnsUpdateProcessor(NullLogger<DnsUpdateProcessor>.Instance,
				new ConfigurationBuilder().Build(), new FakeIpResolver(), new FakeIpProvider(), keyedProvider,
				new FakeHealthcheckService(), messages, storage, monitor, new RouterWanWriteCoordinator(monitor));
		}

		[Test]
		public async Task IndividualDomainFailure_DoesNotBlockOtherDomains()
		{
			var provider = new ScriptedDnsProvider
			{
				Handler = (_, domain, _, _) => domain == "bad.test"
					? Task.FromException<Result>(new InvalidOperationException("domain failure"))
					: Task.FromResult(Result.CreateSuccessResult())
			};
			var storage = new FakeUpdateStorage();
			var messages = new RecordingMessageSender();
			var processor = CreateProcessor(provider, storage, messages);
			var settings = new DnsProviderSettings
			{
				Provider = "fake",
				Domains = ["bad.test", "good.test"]
			};

			var outcome = await processor.UpdateProviderAsync(Current, settings, CancellationToken.None);

			Assert.That(provider.Updates.Select(update => update.Domain),
				Is.EqualTo(new[] { "bad.test", "good.test" }));
			Assert.That(storage.Records, Has.Count.EqualTo(2));
			Assert.That(storage.Records[0].Success, Is.False);
			Assert.That(storage.Records[1].Success, Is.True);
			Assert.That(outcome.Success, Is.True);
			Assert.That(outcome.FailedDomains, Is.EqualTo(1));
			Assert.That(outcome.TotalDomains, Is.EqualTo(2));
		}

		[Test]
		public async Task ProviderApiFailure_IsNotMaskedByAnAlreadyCurrentDomain()
		{
			var provider = new ScriptedDnsProvider
			{
				Handler = (_, _, _, _) => Task.FromResult(
					Result.CreateErrorResult("provider unavailable", TimeSpan.FromMinutes(5)))
			};
			var resolver = new DomainAwareIpResolver(domain => Task.FromResult(domain == "agreed.test"
				? DnsAddressConsensus.Select([new DnsResolverAnswer("fake", [Current], null)])
				: DnsAddressConsensus.Select([new DnsResolverAnswer("fake", [], null)])));
			var storage = new FakeUpdateStorage();
			var messages = new RecordingMessageSender();
			var services = new ServiceCollection();

			services.AddKeyedSingleton<IDnsProvider>("fake", provider);

			var serviceProvider = services.BuildServiceProvider();
			var keyedProvider = new KeyedServiceProvider<IDnsProvider>(serviceProvider);
			var monitor = new RouterWanStatusProvider(
				Microsoft.Extensions.Options.Options.Create(new RouterWatchdogOptions { Enabled = false }),
				new TestWatchdogClock());
			var processor = new DnsUpdateProcessor(NullLogger<DnsUpdateProcessor>.Instance,
				new ConfigurationBuilder().Build(), resolver, new FakeIpProvider(), keyedProvider,
				new FakeHealthcheckService(), messages, storage, monitor, new RouterWanWriteCoordinator(monitor));
			var settings = new DnsProviderSettings
			{
				Provider = "fake",
				Domains = ["agreed.test", "failing.test"]
			};

			var outcome = await processor.UpdateProviderAsync(Current, settings, CancellationToken.None);

			Assert.That(provider.Updates.Select(update => update.Domain),
				Is.EqualTo(new[] { "failing.test" }));
			Assert.That(outcome.Success, Is.False);
			Assert.That(outcome.FailedDomains, Is.EqualTo(1));
			Assert.That(outcome.RetryAfter, Is.EqualTo(TimeSpan.FromMinutes(5)));
		}

		[Test]
		public async Task RetryAfterResult_StopsRemainingDomainRequests()
		{
			var retryAfter = TimeSpan.FromMinutes(15);
			var provider = new ScriptedDnsProvider
			{
				Handler = (_, _, _, _) => Task.FromResult(
					Result.CreateErrorResult("provider unavailable", retryAfter))
			};
			var storage = new FakeUpdateStorage();
			var messages = new RecordingMessageSender();
			var processor = CreateProcessor(provider, storage, messages);
			var settings = new DnsProviderSettings
			{
				Provider = "fake",
				Domains = ["one.test", "two.test"]
			};

			var outcome = await processor.UpdateProviderAsync(Current, settings, CancellationToken.None);

			Assert.That(provider.Updates.Select(update => update.Domain),
				Is.EqualTo(new[] { "one.test" }));
			Assert.That(outcome.Success, Is.False);
			Assert.That(outcome.FailedDomains, Is.EqualTo(1));
			Assert.That(outcome.TotalDomains, Is.EqualTo(2));
			Assert.That(outcome.RetryAfter, Is.EqualTo(retryAfter));
		}

		[Test]
		public async Task RetryAfterException_StopsRemainingDomainRequests()
		{
			var retryAfter = TimeSpan.FromMinutes(20);
			var provider = new ScriptedDnsProvider
			{
				Handler = (_, _, _, _) => Task.FromException<Result>(
					new DnsProviderRequestException("rate limited", retryAfter))
			};
			var storage = new FakeUpdateStorage();
			var messages = new RecordingMessageSender();
			var processor = CreateProcessor(provider, storage, messages);
			var settings = new DnsProviderSettings
			{
				Provider = "fake",
				Domains = ["one.test", "two.test"]
			};

			var outcome = await processor.UpdateProviderAsync(Current, settings, CancellationToken.None);

			Assert.That(provider.Updates.Select(update => update.Domain),
				Is.EqualTo(new[] { "one.test" }));
			Assert.That(outcome.Success, Is.False);
			Assert.That(outcome.FailedDomains, Is.EqualTo(1));
			Assert.That(outcome.TotalDomains, Is.EqualTo(2));
			Assert.That(outcome.RetryAfter, Is.EqualTo(retryAfter));
		}
	}
}
