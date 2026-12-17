using System.Net;
using System.Text.Json;
using DnsUpdater.Models;
using DnsUpdater.Services;
using DnsUpdater.Services.RouterWatchdog;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DnsUpdater.Tests.Services.RouterWatchdog
{
	public class DnsUpdateProcessorDnsResolutionTests
	{
		private static readonly IPAddress Current = IPAddress.Parse("8.8.8.8");
		private static readonly IPAddress Other = IPAddress.Parse("1.2.3.4");

		private sealed class Harness
		{
			public TestWatchdogClock Clock { get; } = new();

			public FakeIpProvider IpProvider { get; } = new();

			public FakeIpResolver Resolver { get; } = new();

			public FakeDnsProvider DnsProvider { get; } = new();

			public FakeUpdateStorage Storage { get; } = new();

			public FakeHealthcheckService Healthcheck { get; } = new();

			public RecordingLogger<DnsUpdateProcessor> Logger { get; } = new();

			public DnsUpdateProcessor Job { get; }

			public Harness()
			{
				IpProvider.Address = Current;

				var monitor = new RouterWanStatusProvider(
					Options.Create(new RouterWatchdogOptions { Enabled = false }), Clock);
				var writeCoordinator = new RouterWanWriteCoordinator(monitor);

				var values = new Dictionary<string, string?>
				{
					["Providers:0:Provider"] = "fake",
					["Providers:0:Domains:0"] = "example.test"
				};

				var configuration = new ConfigurationBuilder()
					.AddInMemoryCollection(values)
					.Build();

				var services = new ServiceCollection();

				services.AddKeyedSingleton<IDnsProvider>("fake", DnsProvider);

				var serviceProvider = services.BuildServiceProvider();
				var keyedProvider = new KeyedServiceProvider<IDnsProvider>(serviceProvider);

				Job = new DnsUpdateProcessor(Logger, configuration, Resolver, IpProvider, keyedProvider,
					Healthcheck, Storage, monitor, writeCoordinator);
			}
		}

		private static DnsResolutionResult Agreed(params IPAddress[] addresses)
		{
			return DnsAddressConsensus.Select(
			[
				new DnsResolverAnswer("a", addresses, null),
				new DnsResolverAnswer("system", addresses, null)
			]);
		}

		[Test]
		public async Task AgreedWithCurrentAddress_DoesNotCallProvider()
		{
			var harness = new Harness();
			harness.Resolver.Result = Agreed(Current);

			await harness.Job.ExecuteAsync(CancellationToken.None);

			Assert.That(harness.DnsProvider.Updates, Is.Empty);
			Assert.That(harness.Storage.Records, Is.Empty);

			var entry = harness.Logger.Entries.Single(x =>
				x.Message.Contains("already contain current IP", StringComparison.Ordinal));
			Assert.That(entry.Level, Is.EqualTo(LogLevel.Debug));
		}

		[Test]
		public async Task AgreedWithoutCurrentAddress_CallsProvider()
		{
			var harness = new Harness();
			harness.Resolver.Result = Agreed(Other);

			await harness.Job.ExecuteAsync(CancellationToken.None);

			Assert.That(harness.DnsProvider.Updates, Has.Count.EqualTo(1));
			Assert.That(harness.DnsProvider.Updates[0].Domain, Is.EqualTo("example.test"));
			Assert.That(harness.DnsProvider.Updates[0].Address, Is.EqualTo(Current));
			Assert.That(harness.Storage.Records, Has.Count.EqualTo(1));
			Assert.That(harness.Storage.Records[0].Success, Is.True);

			var checkingEntry = harness.Logger.Entries.Single(x =>
				x.Message.Contains("do not contain current IP", StringComparison.Ordinal));
			Assert.That(checkingEntry.Level, Is.EqualTo(LogLevel.Debug));

			var updatedEntry = harness.Logger.Entries.Single(x =>
				x.Message.Contains("DNS record for example.test updated", StringComparison.Ordinal));
			Assert.That(updatedEntry.Level, Is.EqualTo(LogLevel.Information));
		}

		[Test]
		public async Task Disagreement_CallsProvider()
		{
			var harness = new Harness();
			harness.Resolver.Result = DnsAddressConsensus.Select(
			[
				new DnsResolverAnswer("a", new[] { Other }, null),
				new DnsResolverAnswer("system", new[] { Current }, null)
			]);

			Assert.That(harness.Resolver.Result.Status, Is.EqualTo(DnsResolutionStatus.Disagreement));

			await harness.Job.ExecuteAsync(CancellationToken.None);

			Assert.That(harness.DnsProvider.Updates, Has.Count.EqualTo(1));
			Assert.That(harness.DnsProvider.Updates[0].Address, Is.EqualTo(Current));

			var entry = harness.Logger.Entries.Single(x =>
				x.Message.Contains("resolvers disagree", StringComparison.Ordinal));
			Assert.That(entry.Level, Is.EqualTo(LogLevel.Debug));
		}

		[Test]
		public async Task NoAddresses_CallsProvider()
		{
			var harness = new Harness();
			harness.Resolver.Result = DnsAddressConsensus.Select(
			[
				new DnsResolverAnswer("a", [], null),
				new DnsResolverAnswer("system", [], null)
			]);

			Assert.That(harness.Resolver.Result.Status, Is.EqualTo(DnsResolutionStatus.NoAddresses));

			await harness.Job.ExecuteAsync(CancellationToken.None);

			Assert.That(harness.DnsProvider.Updates, Has.Count.EqualTo(1));
			Assert.That(harness.DnsProvider.Updates[0].Address, Is.EqualTo(Current));

			var entry = harness.Logger.Entries.Single(x =>
				x.Message.Contains("No A records were returned", StringComparison.Ordinal));
			Assert.That(entry.Level, Is.EqualTo(LogLevel.Debug));
		}

		[Test]
		public async Task UpToDateProviderResult_LogsAtDebug()
		{
			var harness = new Harness();
			harness.Resolver.Result = Agreed(Other);
			harness.DnsProvider.Result = Result.CreateUpToDateResult("already up to date");

			await harness.Job.ExecuteAsync(CancellationToken.None);

			var entry = harness.Logger.Entries.Single(x =>
				x.Message.Contains("already contains", StringComparison.Ordinal)
				&& x.Message.Contains("no change", StringComparison.Ordinal));
			Assert.That(entry.Level, Is.EqualTo(LogLevel.Debug));
			Assert.That(harness.Logger.Entries.Any(x =>
				x.Level == LogLevel.Information
				&& x.Message.Contains("updated", StringComparison.Ordinal)), Is.False);
		}

		[Test]
		public async Task CurrentIpProviderFailure_LogsAtError()
		{
			var harness = new Harness();
			harness.IpProvider.Response = Result.CreateErrorResult<IPAddress>("providers unavailable");

			await harness.Job.ExecuteAsync(CancellationToken.None);

			var entry = harness.Logger.Entries.Single(x => x.Level == LogLevel.Error);
			Assert.That(entry.Message, Does.Contain("Failed to get current IP address"));
		}

		[Test]
		public async Task NonPublicCurrentIp_LogsWarning()
		{
			var harness = new Harness();
			harness.IpProvider.Address = IPAddress.Parse("192.168.1.10");

			await harness.Job.ExecuteAsync(CancellationToken.None);

			var entry = harness.Logger.Entries.Single(x => x.Level == LogLevel.Warning);
			Assert.That(entry.Message, Does.Contain("not globally reachable"));
		}

		[Test]
		public async Task AllFailed_DoesNotCallProvider_LogsDiagnosticsAndReportsSanitizedFailure()
		{
			const string firstSecret = "resolver-a-internal-error";
			const string secondSecret = "resolver-b-internal-error";

			var harness = new Harness();
			harness.Resolver.Result = DnsAddressConsensus.Select(
			[
				new DnsResolverAnswer("1.1.1.1", null, $"System.Net.Sockets.SocketException: {firstSecret}"),
				new DnsResolverAnswer("system", null, $"DnsClient.DnsResponseException: {secondSecret}")
			]);

			Assert.That(harness.Resolver.Result.Status, Is.EqualTo(DnsResolutionStatus.AllFailed));

			await harness.Job.ExecuteAsync(CancellationToken.None);

			Assert.That(harness.DnsProvider.Updates, Is.Empty);
			Assert.That(harness.Storage.Details, Has.Count.EqualTo(1));
			Assert.That(harness.Storage.Details[0].Success, Is.False);
			Assert.That(harness.Storage.Details[0].Message, Does.Not.Contain(firstSecret));
			Assert.That(harness.Storage.Details[0].Message, Does.Not.Contain(secondSecret));

			Assert.That(harness.Healthcheck.Logs, Has.Count.EqualTo(1));
			Assert.That(harness.Healthcheck.Logs[0], Does.Not.Contain(firstSecret));
			Assert.That(harness.Healthcheck.Logs[0], Does.Not.Contain(secondSecret));

			var errorEntry = harness.Logger.Entries.Single(x => x.Level == LogLevel.Error);
			var answersProperty = errorEntry.State
				.Single(x => x.Key.TrimStart('@') == "Answers");

			var answersJson = JsonSerializer.Serialize(answersProperty.Value);

			Assert.That(errorEntry.Message, Does.Contain("all resolvers returned an error"));
			Assert.That(answersJson, Does.Contain("1.1.1.1"));
			Assert.That(answersJson, Does.Contain(firstSecret));
			Assert.That(answersJson, Does.Contain("system"));
			Assert.That(answersJson, Does.Contain(secondSecret));
		}

		[Test]
		public async Task AllFailed_WhenStorageFails_RegistersFailureOnceAndHandlesExceptionAtProviderLevel()
		{
			const string storageSecret = "storage-internal-error";

			var harness = new Harness();
			var storageException = new IOException(storageSecret);
			harness.Storage.StoreException = storageException;
			harness.Resolver.Result = DnsAddressConsensus.Select(
			[
				new DnsResolverAnswer("1.1.1.1", null, "System.Net.Sockets.SocketException: timeout"),
				new DnsResolverAnswer("system", null, "DnsClient.DnsResponseException: timeout")
			]);

			await harness.Job.ExecuteAsync(CancellationToken.None);

			Assert.That(harness.DnsProvider.Updates, Is.Empty);
			Assert.That(harness.Storage.StoreCalls, Is.EqualTo(1));
			Assert.That(harness.Healthcheck.Logs, Is.Empty);

			var errorEntries = harness.Logger.Entries.Where(x => x.Level == LogLevel.Error).ToArray();

			Assert.That(errorEntries, Has.Length.EqualTo(2));
			Assert.That(errorEntries[0].Message, Does.Contain("all resolvers returned an error"));
			Assert.That(errorEntries[1].Message, Does.Contain("Failed to process provider"));
			Assert.That(errorEntries[1].Message, Does.Not.Contain(storageSecret));
			Assert.That(errorEntries[1].Exception, Is.SameAs(storageException));
		}

		[Test]
		public async Task Exception_ReportsSanitizedFailureAndLogsException()
		{
			const string secret = "internal-provider-error";

			var harness = new Harness();
			harness.Resolver.Handler = _ => Task.FromException<DnsResolutionResult>(
				new InvalidOperationException(secret));

			await harness.Job.ExecuteAsync(CancellationToken.None);

			Assert.That(harness.DnsProvider.Updates, Is.Empty);
			Assert.That(harness.Storage.Details, Has.Count.EqualTo(1));
			Assert.That(harness.Storage.Details[0].Message, Does.Not.Contain(secret));
			Assert.That(harness.Healthcheck.Logs, Has.Count.EqualTo(1));
			Assert.That(harness.Healthcheck.Logs[0], Does.Not.Contain(secret));

			var errorEntry = harness.Logger.Entries.Single(x => x.Level == LogLevel.Error);
			Assert.That(errorEntry.Exception, Is.InstanceOf<ApplicationException>());
			Assert.That(errorEntry.Exception!.ToString(), Does.Contain(secret));
		}

		[Test]
		public void ExecuteAsync_WhenCancelled_PropagatesCancellationAndDoesNotCallProvider()
		{
			var harness = new Harness();
			harness.Healthcheck.ThrowOnCancellation = true;

			using var cancellationTokenSource = new CancellationTokenSource();
			cancellationTokenSource.Cancel();

			Assert.That(async () => await harness.Job.ExecuteAsync(cancellationTokenSource.Token),
				Throws.InstanceOf<OperationCanceledException>());
			Assert.That(harness.Resolver.Calls, Is.Zero);
			Assert.That(harness.DnsProvider.Updates, Is.Empty);
			Assert.That(harness.Storage.Records, Is.Empty);
		}

		[Test]
		public void DefaultIpResolver_WhenCancelled_PropagatesCancellation()
		{
			using var cancellationTokenSource = new CancellationTokenSource();
			cancellationTokenSource.Cancel();

			Assert.That(async () => await new DefaultIpResolver()
					.ResolveIpAddress("example.test", cancellationTokenSource.Token),
				Throws.InstanceOf<OperationCanceledException>());
		}
	}
}
