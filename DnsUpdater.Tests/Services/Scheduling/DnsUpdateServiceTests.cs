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
	public class DnsUpdateServiceTests
	{
		private static readonly IPAddress Public = IPAddress.Parse("8.8.8.8");
		private static readonly IPAddress NewPublic = IPAddress.Parse("1.2.3.4");

		private sealed class Harness : IAsyncDisposable
		{
			private readonly DnsUpdateService _service;

			public ManualTimeProvider Time { get; } = new();

			public FakeIpProvider IpProvider { get; } = new();

			public FakeIpResolver Resolver { get; } = new();

			public FakeUpdateStorage Storage { get; } = new();

			public RecordingLogger<DnsUpdateService> Logger { get; } = new();

			public AppOptions Options { get; }

			public BackoffPolicy BackoffPolicy { get; }

			public double JitterSample { get; }

			public ScriptedDnsProvider this[string provider] => Providers[provider];

			public Dictionary<string, ScriptedDnsProvider> Providers { get; } = [];

			public MutableConfigurationProvider ConfigurationProvider { get; }

			public Harness((string Name, ScriptedDnsProvider Provider, string[]? Domains)[] providers,
				Action<AppOptions>? configure = null, double jitterSample = 0.5,
				IEnumerable<(string Name, ScriptedDnsProvider Provider)>? extraProviders = null)
			{
				Options = new AppOptions();
				configure?.Invoke(Options);
				IpProvider.Address = Public;
				JitterSample = jitterSample;

				var values = BuildValues(providers);

				foreach (var item in providers)
				{
					Providers[item.Name] = item.Provider;
				}

				if (extraProviders != null)
				{
					foreach (var item in extraProviders)
					{
						Providers[item.Name] = item.Provider;
					}
				}

				ConfigurationProvider = new MutableConfigurationProvider(values);
				var configuration = new ConfigurationBuilder()
					.Add(new MutableConfigurationSource(ConfigurationProvider))
					.Build();

				var services = new ServiceCollection();

				foreach (var provider in Providers)
				{
					services.AddKeyedSingleton<IDnsProvider>(provider.Key, provider.Value);
				}

				var serviceProvider = services.BuildServiceProvider();
				var keyedProvider = new KeyedServiceProvider<IDnsProvider>(serviceProvider);
				var monitor = new RouterWanStatusProvider(
					Microsoft.Extensions.Options.Options.Create(new RouterWatchdogOptions { Enabled = false }),
					new TestWatchdogClock());
				var writeCoordinator = new RouterWanWriteCoordinator(monitor);
				var processor = new DnsUpdateProcessor(NullLogger<DnsUpdateProcessor>.Instance, configuration,
					Resolver, IpProvider, keyedProvider, new FakeHealthcheckService(), Storage, monitor,
					writeCoordinator);
				var options = Microsoft.Extensions.Options.Options.Create(Options);

				BackoffPolicy = new BackoffPolicy(options, () => jitterSample);
				_service = new DnsUpdateService(Logger, options, processor,
					BackoffPolicy, Time, configuration);
			}

			private static Dictionary<string, string?> BuildValues(
				(string Name, ScriptedDnsProvider Provider, string[]? Domains)[] providers)
			{
				var values = new Dictionary<string, string?>();

				for (var i = 0; i < providers.Length; i++)
				{
					var item = providers[i];
					var domains = item.Domains ?? ["example.test"];

					values[$"Providers:{i}:Provider"] = item.Name;

					for (var d = 0; d < domains.Length; d++)
					{
						values[$"Providers:{i}:Domains:{d}"] = domains[d];
					}
				}

				return values;
			}

			public void ReloadProviders(params (string Name, string[]? Domains)[] providers)
			{
				ConfigurationProvider.Replace(BuildValues(providers
					.Select(item => (item.Name, Providers[item.Name], item.Domains))
					.ToArray()));
			}

			public Task StartAsync()
			{
				return _service.StartAsync(CancellationToken.None);
			}

			public Task StopAsync()
			{
				return _service.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
			}

			public IDnsUpdateTrigger CreateTrigger()
			{
				return new DnsUpdateTrigger(_service, NullLogger<DnsUpdateTrigger>.Instance);
			}

			public async ValueTask DisposeAsync()
			{
				await StopAsync();
			}
		}

		private static Harness CreateHarness(ScriptedDnsProvider provider, Action<AppOptions>? configure = null)
		{
			return new Harness([("fake", provider, null)], configure);
		}

		[Test]
		public async Task Startup_ChecksImmediately_AndSuccessSchedulesRegularInterval()
		{
			var provider = new ScriptedDnsProvider();
			await using var harness = CreateHarness(provider);

			await harness.StartAsync();
			await provider.WaitForCallsAsync(1);
			await harness.Time.WaitForActiveTimerAsync();

			Assert.That(provider.Calls, Is.EqualTo(1));
			Assert.That(harness.IpProvider.Calls, Is.EqualTo(1));
			Assert.That(harness.Time.NextDelay, Is.EqualTo(TimeSpan.FromMinutes(5)));
		}

		[Test]
		public async Task CurrentIp_IsReevaluatedBeforeEachScheduledAttempt()
		{
			var provider = new ScriptedDnsProvider();
			await using var harness = CreateHarness(provider);

			await harness.StartAsync();
			await provider.WaitForCallsAsync(1);
			await harness.Time.WaitForActiveTimerAsync();

			harness.IpProvider.Address = NewPublic;
			harness.Time.Advance(TimeSpan.FromMinutes(5));

			await provider.WaitForCallsAsync(2);
			await harness.Time.WaitForActiveTimerAsync();

			Assert.That(harness.IpProvider.Calls, Is.EqualTo(2));
			Assert.That(provider.Updates[1].Address, Is.EqualTo(NewPublic));
			Assert.That(harness.Time.NextDelay, Is.EqualTo(TimeSpan.FromMinutes(5)));
		}

		[Test]
		public async Task Failures_FollowExponentialBackoff_AndRecoveryRestoresRegularInterval()
		{
			var nextShouldSucceed = false;
			var provider = new ScriptedDnsProvider
			{
				Handler = (_, _, _, _) => Task.FromResult(nextShouldSucceed
					? Result.CreateSuccessResult()
					: Result.CreateErrorResult("provider failure"))
			};
			await using var harness = CreateHarness(provider);
			var expectedMinutes = new[] { 10, 20, 40, 80, 120, 120 };

			await harness.StartAsync();

			for (var i = 0; i < expectedMinutes.Length; i++)
			{
				await provider.WaitForCallsAsync(i + 1);
				await harness.Time.WaitForActiveTimerAsync();

				Assert.That(harness.Time.NextDelay, Is.EqualTo(TimeSpan.FromMinutes(expectedMinutes[i])),
					$"Unexpected delay after failure {i + 1}.");

				nextShouldSucceed = i == expectedMinutes.Length - 1;

				harness.Time.Advance(TimeSpan.FromMinutes(expectedMinutes[i]));
			}

			await provider.WaitForCallsAsync(expectedMinutes.Length + 1);
			await harness.Time.WaitForActiveTimerAsync();

			Assert.That(provider.Calls, Is.EqualTo(expectedMinutes.Length + 1));
			Assert.That(harness.Time.NextDelay, Is.EqualTo(TimeSpan.FromMinutes(5)));
		}

		[Test]
		public async Task ProviderFailure_DoesNotAffectOtherProvidersSchedule()
		{
			var failing = new ScriptedDnsProvider
			{
				Handler = (_, _, _, _) => Task.FromResult(Result.CreateErrorResult("provider failure"))
			};
			var healthy = new ScriptedDnsProvider();
			await using var harness = new Harness([
				("failing", failing, null),
				("healthy", healthy, null)
			]);

			await harness.StartAsync();
			await failing.WaitForCallsAsync(1);
			await healthy.WaitForCallsAsync(1);
			await harness.Time.WaitForActiveTimerAsync();

			Assert.That(harness.Time.NextDelay, Is.EqualTo(TimeSpan.FromMinutes(5)));

			harness.Time.Advance(TimeSpan.FromMinutes(5));
			await healthy.WaitForCallsAsync(2);
			await harness.Time.WaitForActiveTimerAsync();

			Assert.That(failing.Calls, Is.EqualTo(1));
			Assert.That(healthy.Calls, Is.EqualTo(2));
		}

		[Test]
		public async Task WanTrigger_ResetsBackoffAndRunsImmediately()
		{
			var provider = new ScriptedDnsProvider
			{
				Handler = (_, _, _, _) => Task.FromResult(Result.CreateErrorResult("provider failure"))
			};
			await using var harness = CreateHarness(provider);

			await harness.StartAsync();
			await provider.WaitForCallsAsync(1);
			await harness.Time.WaitForActiveTimerAsync();

			harness.Time.Advance(TimeSpan.FromMinutes(10));
			await provider.WaitForCallsAsync(2);
			await harness.Time.WaitForActiveTimerAsync();

			Assert.That(harness.Time.NextDelay, Is.EqualTo(TimeSpan.FromMinutes(20)));

			var trigger = harness.CreateTrigger();

			Assert.That(await trigger.TriggerAsync(CancellationToken.None), Is.True);

			Assert.That(harness.Logger.Entries.Any(x =>
				x.Level == Microsoft.Extensions.Logging.LogLevel.Information
				&& x.Message.Contains("backoff reset", StringComparison.Ordinal)), Is.True);

			await provider.WaitForCallsAsync(3);
			await harness.Time.WaitForActiveTimerAsync();

			Assert.That(provider.Calls, Is.EqualTo(3));
			Assert.That(harness.Time.NextDelay, Is.EqualTo(TimeSpan.FromMinutes(10)));
		}

		[Test]
		public async Task WanTrigger_WithoutActiveBackoff_LogsResetAtDebug()
		{
			var provider = new ScriptedDnsProvider();
			await using var harness = CreateHarness(provider);

			await harness.StartAsync();
			await provider.WaitForCallsAsync(1);
			await harness.Time.WaitForActiveTimerAsync();

			Assert.That(await harness.CreateTrigger().TriggerAsync(CancellationToken.None), Is.True);

			await provider.WaitForCallsAsync(2);
			await harness.Time.WaitForActiveTimerAsync();

			var resetEntries = harness.Logger.Entries
				.Where(x => x.Message.Contains("backoff reset", StringComparison.Ordinal))
				.ToArray();
			Assert.That(resetEntries, Is.Not.Empty);
			Assert.That(resetEntries.Select(x => x.Level),
				Has.All.EqualTo(Microsoft.Extensions.Logging.LogLevel.Debug));
		}

		[Test]
		public async Task WanTrigger_DuringRunningCheck_DoesNotOverlapAndRunsAgainAfterCompletion()
		{
			var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var calls = 0;
			var provider = new ScriptedDnsProvider
			{
				Handler = async (_, _, _, cancellationToken) =>
				{
					if (Interlocked.Increment(ref calls) == 1)
					{
						await releaseFirst.Task.WaitAsync(cancellationToken);

						return Result.CreateErrorResult("first failure");
					}

					return Result.CreateSuccessResult();
				}
			};
			await using var harness = CreateHarness(provider);

			await harness.StartAsync();
			await provider.WaitForCallsAsync(1);

			Assert.That(await harness.CreateTrigger().TriggerAsync(CancellationToken.None), Is.True);
			Assert.That(provider.Calls, Is.EqualTo(1));

			releaseFirst.TrySetResult();
			await provider.WaitForCallsAsync(2);
			await harness.Time.WaitForActiveTimerAsync();

			Assert.That(provider.Calls, Is.EqualTo(2));
			Assert.That(provider.MaxConcurrent, Is.EqualTo(1));
			Assert.That(harness.Time.NextDelay, Is.EqualTo(TimeSpan.FromMinutes(5)));
		}

		[Test]
		public async Task RetryAfter_ExtendsBeyondMaxBackoff_AndSurvivesWanReset()
		{
			var retryAfter = TimeSpan.FromHours(3);
			var provider = new ScriptedDnsProvider
			{
				Handler = (_, _, _, _) => Task.FromResult(Result.CreateErrorResult("rate limited", retryAfter))
			};
			await using var harness = CreateHarness(provider);

			await harness.StartAsync();
			await provider.WaitForCallsAsync(1);
			await harness.Time.WaitForActiveTimerAsync();

			Assert.That(harness.Time.NextDelay, Is.EqualTo(retryAfter));

			var timerCreates = harness.Time.TimerCreateCount;

			Assert.That(await harness.CreateTrigger().TriggerAsync(CancellationToken.None), Is.True);

			await harness.Time.WaitForTimerCreatesAsync(timerCreates + 1);

			Assert.That(provider.Calls, Is.EqualTo(1));
			Assert.That(harness.Time.NextDelay, Is.EqualTo(retryAfter));

			harness.Time.Advance(retryAfter - TimeSpan.FromMinutes(1));
			await Task.Delay(20);

			Assert.That(provider.Calls, Is.EqualTo(1));

			harness.Time.Advance(TimeSpan.FromMinutes(1));
			await provider.WaitForCallsAsync(2);

			Assert.That(provider.Calls, Is.EqualTo(2));
		}

		[Test]
		public async Task RetryAfter_OnOneProvider_DoesNotBlockWanImmediateCheckOfOtherProvider()
		{
			var restricted = new ScriptedDnsProvider
			{
				Handler = (_, _, _, _) => Task.FromResult(
					Result.CreateErrorResult("rate limited", TimeSpan.FromHours(3)))
			};
			var healthy = new ScriptedDnsProvider();
			await using var harness = new Harness([
				("restricted", restricted, null),
				("healthy", healthy, null)
			]);

			await harness.StartAsync();
			await restricted.WaitForCallsAsync(1);
			await healthy.WaitForCallsAsync(1);

			Assert.That(await harness.CreateTrigger().TriggerAsync(CancellationToken.None), Is.True);

			await healthy.WaitForCallsAsync(2);

			Assert.That(healthy.Calls, Is.EqualTo(2));
			Assert.That(restricted.Calls, Is.EqualTo(1));
		}

		[Test]
		public async Task WanTrigger_DuringFailingInFlight_NextFailureUsesFirstBackoff()
		{
			var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var calls = 0;
			var provider = new ScriptedDnsProvider
			{
				Handler = async (_, _, _, cancellationToken) =>
				{
					if (Interlocked.Increment(ref calls) == 1)
					{
						await releaseFirst.Task.WaitAsync(cancellationToken);
					}

					return Result.CreateErrorResult("provider failure");
				}
			};
			await using var harness = CreateHarness(provider);

			await harness.StartAsync();
			await provider.WaitForCallsAsync(1);

			Assert.That(await harness.CreateTrigger().TriggerAsync(CancellationToken.None), Is.True);

			releaseFirst.TrySetResult();
			await provider.WaitForCallsAsync(2);
			await harness.Time.WaitForActiveTimerAsync();

			Assert.That(provider.Calls, Is.EqualTo(2));
			Assert.That(harness.Time.NextDelay, Is.EqualTo(TimeSpan.FromMinutes(10)));
		}

		[Test]
		public async Task WanTrigger_DuringInFlightRetryAfterFailure_KeepsRestriction()
		{
			var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var retryAfter = TimeSpan.FromHours(3);
			var calls = 0;
			var provider = new ScriptedDnsProvider
			{
				Handler = async (_, _, _, cancellationToken) =>
				{
					if (Interlocked.Increment(ref calls) == 1)
					{
						await releaseFirst.Task.WaitAsync(cancellationToken);
					}

					return Result.CreateErrorResult("rate limited", retryAfter);
				}
			};
			await using var harness = CreateHarness(provider);

			await harness.StartAsync();
			await provider.WaitForCallsAsync(1);

			Assert.That(await harness.CreateTrigger().TriggerAsync(CancellationToken.None), Is.True);

			releaseFirst.TrySetResult();
			await harness.Time.WaitForActiveTimerAsync();

			Assert.That(provider.Calls, Is.EqualTo(1));
			Assert.That(harness.Time.NextDelay, Is.EqualTo(retryAfter));
		}

		[Test]
		public async Task LongRetryAfter_IsScheduledInTimerSafeChunks()
		{
			var retryAfter = TimeSpan.FromDays(60);
			var provider = new ScriptedDnsProvider
			{
				Handler = (_, _, _, _) => Task.FromResult(Result.CreateErrorResult("rate limited", retryAfter))
			};
			await using var harness = CreateHarness(provider);

			await harness.StartAsync();
			await provider.WaitForCallsAsync(1);
			await harness.Time.WaitForActiveTimerAsync();

			var firstChunk = harness.Time.NextDelay!.Value;

			Assert.That(firstChunk, Is.LessThan(retryAfter));
			Assert.That(firstChunk, Is.GreaterThan(TimeSpan.FromDays(49)));

			harness.Time.Advance(firstChunk);
			await harness.Time.WaitForActiveTimerAsync();
			await Task.Delay(20);

			Assert.That(provider.Calls, Is.EqualTo(1));

			var remaining = harness.Time.NextDelay!.Value;

			Assert.That(firstChunk + remaining, Is.EqualTo(retryAfter));

			harness.Time.Advance(remaining);
			await provider.WaitForCallsAsync(2);

			Assert.That(provider.Calls, Is.EqualTo(2));
		}

		[Test]
		public async Task ProviderConfigurationReload_UpdatesAddsAndRemovesProviders()
		{
			var first = new ScriptedDnsProvider();
			var second = new ScriptedDnsProvider();
			await using var harness = new Harness(
				[("first", first, ["one.test"])],
				extraProviders: [("second", second)]);

			await harness.StartAsync();
			await first.WaitForCallsAsync(1);
			await harness.Time.WaitForActiveTimerAsync();

			Assert.That(second.Calls, Is.Zero);
			Assert.That(first.Updates[0].Domain, Is.EqualTo("one.test"));

			harness.ReloadProviders(("first", ["changed.test"]), ("second", ["two.test"]));

			await second.WaitForCallsAsync(1);
			await harness.Time.WaitForActiveTimerAsync();

			Assert.That(second.Updates[0].Domain, Is.EqualTo("two.test"));
			Assert.That(first.Calls, Is.EqualTo(1));

			harness.Time.Advance(TimeSpan.FromMinutes(5));
			await first.WaitForCallsAsync(2);
			await second.WaitForCallsAsync(2);
			await harness.Time.WaitForActiveTimerAsync();

			Assert.That(first.Updates[1].Domain, Is.EqualTo("changed.test"));

			var timerCreates = harness.Time.TimerCreateCount;

			harness.ReloadProviders(("second", ["two.test"]));

			await harness.Time.WaitForTimerCreatesAsync(timerCreates + 1);
			harness.Time.Advance(TimeSpan.FromMinutes(5));
			await second.WaitForCallsAsync(3);
			await Task.Delay(20);

			Assert.That(first.Calls, Is.EqualTo(2));
			Assert.That(second.Calls, Is.EqualTo(3));
		}

		[Test]
		public async Task ProviderConfigurationReload_WhenStartupHadNoProviders_AddsProviderImmediately()
		{
			var provider = new ScriptedDnsProvider();
			await using var harness = new Harness([], extraProviders: [("added", provider)]);

			await harness.StartAsync();
			await Task.Delay(20);

			Assert.That(provider.Calls, Is.Zero);

			harness.ReloadProviders(("added", ["new.test"]));

			await provider.WaitForCallsAsync(1);
			await harness.Time.WaitForActiveTimerAsync();

			Assert.That(provider.Updates[0].Domain, Is.EqualTo("new.test"));
			Assert.That(harness.Time.NextDelay, Is.EqualTo(TimeSpan.FromMinutes(5)));
		}

		[Test]
		public async Task Cancellation_StopsWaitingAndRunningChecksCleanly()
		{
			var provider = new ScriptedDnsProvider();
			await using var waitingHarness = CreateHarness(provider);

			await waitingHarness.StartAsync();
			await provider.WaitForCallsAsync(1);
			await waitingHarness.Time.WaitForActiveTimerAsync();

			await waitingHarness.StopAsync();

			Assert.That(provider.Calls, Is.EqualTo(1));

			var blocked = new ScriptedDnsProvider
			{
				Handler = async (_, _, _, cancellationToken) =>
				{
					await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);

					return Result.CreateSuccessResult();
				}
			};
			await using var runningHarness = CreateHarness(blocked);

			await runningHarness.StartAsync();
			await blocked.WaitForCallsAsync(1);

			await runningHarness.StopAsync();

			Assert.That(blocked.Calls, Is.EqualTo(1));
		}
	}
}
