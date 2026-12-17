using System.Net;
using DnsUpdater.Models;
using DnsUpdater.Services;
using DnsUpdater.Services.RouterWatchdog;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DnsUpdater.Tests.Services.RouterWatchdog
{
	public sealed class TestWatchdogClock : IWatchdogClock
	{
		public DateTimeOffset UtcNow { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

		public bool AdvanceOnDelay { get; set; } = true;

		public List<TimeSpan> Delays { get; } = [];

		public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested();

			Delays.Add(delay);

			if (AdvanceOnDelay)
			{
				UtcNow = UtcNow.Add(delay);
			}

			return Task.CompletedTask;
		}
	}

	public sealed class FakeRouterProvider : IRouterProvider
	{
		private int _reconnectCalls;
		private int _concurrentReconnects;
		private int _maxConcurrentReconnects;

		public Func<CancellationToken, Task<Result<WanStatus>>> GetWanStatus { get; set; } =
			_ => Task.FromResult(Result.CreateSuccessResult(WanStatus.Disconnected("not configured")));

		public Func<CancellationToken, Task<Result>> Reconnect { get; set; } =
			_ => Task.FromResult(Result.CreateSuccessResult());

		/// <summary>Optional session baseline returned after a reconnection command.</summary>
		public WanSessionBaseline? ReconnectBaseline { get; set; }

		public int ReconnectCalls => _reconnectCalls;

		public int MaxConcurrentReconnects => _maxConcurrentReconnects;

		public WanSessionBaseline? GetReconnectBaseline()
		{
			return ReconnectBaseline;
		}

		public Task<Result<WanStatus>> GetWanStatusAsync(CancellationToken cancellationToken)
		{
			return GetWanStatus(cancellationToken);
		}

		public async Task<Result> ReconnectWanAsync(CancellationToken cancellationToken)
		{
			Interlocked.Increment(ref _reconnectCalls);

			var concurrent = Interlocked.Increment(ref _concurrentReconnects);

			InterlockedExtensions.Max(ref _maxConcurrentReconnects, concurrent);

			try
			{
				return await Reconnect(cancellationToken);
			}
			finally
			{
				Interlocked.Decrement(ref _concurrentReconnects);
			}
		}

		private static class InterlockedExtensions
		{
			public static void Max(ref int target, int value)
			{
				int current;

				do
				{
					current = Volatile.Read(ref target);

					if (current >= value)
					{
						return;
					}
				}
				while (Interlocked.CompareExchange(ref target, value, current) != current);
			}
		}
	}

	public sealed class FakeRouterProviderFactory(IRouterProvider provider, int reconnectTimeoutSeconds = 180)
		: IRouterProviderFactory
	{
		public bool IsSupported(string? type)
		{
			return GetDefaults(type) != null;
		}

		public RouterProviderDefaults? GetDefaults(string? type)
		{
			return string.Equals(type, RouterProviderTypes.IskratelRtGm3, StringComparison.OrdinalIgnoreCase)
				? new RouterProviderDefaults(RouterProviderTypes.IskratelRtGm3, 22, "ppp0.1",
					reconnectTimeoutSeconds)
				: null;
		}

		public IRouterProvider Create(RouterWatchdogOptions options)
		{
			return provider;
		}

		public int ResolveReconnectTimeoutSeconds(RouterWatchdogOptions options)
		{
			return options.ReconnectTimeoutSeconds ?? reconnectTimeoutSeconds;
		}
	}

	public sealed class InMemoryRouterWatchdogStateStore : IRouterWatchdogStateStore
	{
		private RouterWatchdogState _state = new();

		public int SaveCount { get; private set; }

		public Task<RouterWatchdogState> LoadAsync(CancellationToken cancellationToken)
		{
			return Task.FromResult(Clone(_state));
		}

		public Task SavePolicyAsync(int failedReconnectAttempts, DateTimeOffset? cooldownUntil,
			CancellationToken cancellationToken)
		{
			SaveCount++;

			_state = new RouterWatchdogState
			{
				FailedReconnectAttempts = failedReconnectAttempts,
				CooldownUntil = cooldownUntil,
				KnownHostKeyFingerprint = _state.KnownHostKeyFingerprint
			};

			return Task.CompletedTask;
		}

		public Task<string?> GetKnownHostKeyFingerprintAsync(CancellationToken cancellationToken)
		{
			return Task.FromResult(_state.KnownHostKeyFingerprint);
		}

		public Task SetKnownHostKeyFingerprintAsync(string fingerprint, CancellationToken cancellationToken)
		{
			_state.KnownHostKeyFingerprint = fingerprint;

			return Task.CompletedTask;
		}

		private static RouterWatchdogState Clone(RouterWatchdogState state)
		{
			return new RouterWatchdogState
			{
				FailedReconnectAttempts = state.FailedReconnectAttempts,
				CooldownUntil = state.CooldownUntil,
				KnownHostKeyFingerprint = state.KnownHostKeyFingerprint
			};
		}
	}

	public sealed class ThrowingRouterWatchdogStateStore : IRouterWatchdogStateStore
	{
		public bool FailLoad { get; set; }

		public bool FailSave { get; set; }

		public bool FailKnownRead { get; set; }

		public bool FailKnownWrite { get; set; }

		public Task<RouterWatchdogState> LoadAsync(CancellationToken cancellationToken)
		{
			return FailLoad
				? Task.FromException<RouterWatchdogState>(
					new RouterWatchdogStateException("state load failed"))
				: Task.FromResult(new RouterWatchdogState());
		}

		public Task SavePolicyAsync(int failedReconnectAttempts, DateTimeOffset? cooldownUntil,
			CancellationToken cancellationToken)
		{
			return FailSave
				? Task.FromException(new RouterWatchdogStateException("state save failed"))
				: Task.CompletedTask;
		}

		public Task<string?> GetKnownHostKeyFingerprintAsync(CancellationToken cancellationToken)
		{
			return FailKnownRead
				? Task.FromException<string?>(new RouterWatchdogStateException("host key read failed"))
				: Task.FromResult<string?>(null);
		}

		public Task SetKnownHostKeyFingerprintAsync(string fingerprint, CancellationToken cancellationToken)
		{
			return FailKnownWrite
				? Task.FromException(new RouterWatchdogStateException("host key write failed",
					new IOException("disk full")))
				: Task.CompletedTask;
		}
	}

	public sealed class RecordingLogger<T> : ILogger<T>
	{
		public List<(LogLevel Level, string Message, Exception? Exception,
			IReadOnlyList<KeyValuePair<string, object?>> State)> Entries { get; } = [];

		public IDisposable? BeginScope<TState>(TState state) where TState : notnull
		{
			return null;
		}

		public bool IsEnabled(LogLevel logLevel)
		{
			return true;
		}

		public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
			Func<TState, Exception?, string> formatter)
		{
			var properties = state as IEnumerable<KeyValuePair<string, object?>>
				?? [];

			Entries.Add((logLevel, formatter(state, exception), exception, properties.ToArray()));
		}
	}

	public sealed class RecordingDnsUpdateTrigger : IDnsUpdateTrigger
	{
		public Queue<bool> Results { get; } = new();

		public bool DefaultResult { get; set; } = true;

		public int Calls { get; private set; }

		public Task<bool> TriggerAsync(CancellationToken cancellationToken)
		{
			Calls++;

			return Task.FromResult(Results.Count > 0 ? Results.Dequeue() : DefaultResult);
		}
	}

	public static class RouterWatchdogTestFactory
	{
		public static RouterWatchdogOptions CreateOptions(Action<RouterWatchdogOptions>? configure = null)
		{
			var options = new RouterWatchdogOptions
			{
				Enabled = true,
				ReconnectEnabled = true,
				CheckIntervalSeconds = 60,
				ReconnectTimeoutSeconds = 30,
				MaxReconnectAttempts = 5,
				ReconnectCooldownSeconds = 3600,
				Router = new RouterConnectionOptions
				{
					Type = RouterProviderTypes.IskratelRtGm3,
					Host = "router.test",
					Port = 22,
					Username = "user",
					Password = "secret",
					WanInterface = "ppp0.1"
				}
			};

			configure?.Invoke(options);

			return options;
		}

		public static DnsUpdater.Services.RouterWatchdog.RouterWatchdog Create(RouterWatchdogOptions options,
			IRouterProvider provider, TestWatchdogClock? clock = null,
			IRouterWatchdogStateStore? stateStore = null, RecordingLogger<DnsUpdater.Services.RouterWatchdog.RouterWatchdog>? logger = null,
			RecordingDnsUpdateTrigger? trigger = null, RouterWanStatusProvider? monitor = null,
			RouterWanWriteCoordinator? writeCoordinator = null)
		{
			clock ??= new TestWatchdogClock();
			stateStore ??= new InMemoryRouterWatchdogStateStore();
			logger ??= new RecordingLogger<DnsUpdater.Services.RouterWatchdog.RouterWatchdog>();
			trigger ??= new RecordingDnsUpdateTrigger();
			monitor ??= new RouterWanStatusProvider(Options.Create(options), clock);
			writeCoordinator ??= new RouterWanWriteCoordinator(monitor);

			var factory = new FakeRouterProviderFactory(provider);

			return new DnsUpdater.Services.RouterWatchdog.RouterWatchdog(logger,
				Options.Create(options), factory, stateStore, monitor, trigger, writeCoordinator, clock);
		}
	}

	public sealed class FakeIpProvider(int calls = 0) : IIpProvider
	{
		public IPAddress Address { get; set; } = IPAddress.Parse("8.8.8.8");

		public Result<IPAddress>? Response { get; set; }

		public int Calls { get; private set; } = calls;

		public Task<Result<IPAddress>> GetCurrentIpAddress(CancellationToken cancellationToken)
		{
			Calls++;

			return Task.FromResult(Response ?? Result.CreateSuccessResult(Address));
		}
	}

	public sealed class FakeIpResolver : IIpResolver
	{
		public IPAddress[] Addresses { get; set; } = [];

		public DnsResolutionResult? Result { get; set; }

		public Func<CancellationToken, Task<DnsResolutionResult>>? Handler { get; set; }

		public int Calls { get; private set; }

		public Task<DnsResolutionResult> ResolveIpAddress(string hostNameOrAddress, CancellationToken cancellationToken)
		{
			Calls++;

			if (Handler != null)
			{
				return Handler(cancellationToken);
			}

			if (Result != null)
			{
				return Task.FromResult(Result);
			}

			return Task.FromResult(DnsAddressConsensus.Select([new DnsResolverAnswer("fake", Addresses, null)]));
		}
	}

	public sealed class BlockingIpResolver : IIpResolver
	{
		public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

		public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

		public async Task<DnsResolutionResult> ResolveIpAddress(string hostNameOrAddress,
			CancellationToken cancellationToken)
		{
			Started.TrySetResult();

			await Release.Task.WaitAsync(cancellationToken);

			return DnsAddressConsensus.Select([new DnsResolverAnswer("fake", [], null)]);
		}
	}

	public sealed class FakeDnsProvider : IDnsProvider
	{
		public List<(string Domain, IPAddress Address)> Updates { get; } = [];

		public Result Result { get; set; } = Result.CreateSuccessResult();

		public Task<Result> UpdateAsync(DnsProviderSettings settings, string domain, IPAddress ipAddress,
			CancellationToken cancellationToken)
		{
			Updates.Add((domain, ipAddress));

			return Task.FromResult(Result);
		}
	}

	public sealed class FakeUpdateStorage : IUpdateStorage
	{
		public List<(string Domain, IPAddress Address, string Provider, bool Success)> Records { get; } = [];

		public List<(string Domain, IPAddress Address, string Provider, bool Success, string? Message)> Details { get; } = [];

		public Exception? StoreException { get; set; }

		public int StoreCalls { get; private set; }

		public Task<DbUpdates> Store(string domain, IPAddress ip, string provider, bool success, string? message,
			CancellationToken cancellationToken)
		{
			StoreCalls++;

			if (StoreException != null)
			{
				throw StoreException;
			}

			Records.Add((domain, ip, provider, success));
			Details.Add((domain, ip, provider, success, message));

			return Task.FromResult(new DbUpdates());
		}

		public Task<DbUpdates> Query(CancellationToken cancellationToken)
		{
			return Task.FromResult(new DbUpdates());
		}

		public Task<Result<FileInfo>> Backup(BackupMode mode, CancellationToken cancellationToken)
		{
			throw new NotSupportedException();
		}
	}

	public sealed class FakeHealthcheckService : IHealthcheckService
	{
		public int SuccessCalls { get; private set; }

		public List<string> Logs { get; } = [];

		public List<string> Failures { get; } = [];

		public bool ThrowOnCancellation { get; set; }

		public Task<bool> Success(CancellationToken cancellationToken = default)
		{
			if (ThrowOnCancellation)
			{
				cancellationToken.ThrowIfCancellationRequested();
			}

			SuccessCalls++;

			return Task.FromResult(true);
		}

		public Task<bool> Start(CancellationToken cancellationToken = default)
		{
			return Task.FromResult(true);
		}

		public Task<bool> Failure(string message, CancellationToken cancellationToken = default)
		{
			Failures.Add(message);

			return Task.FromResult(true);
		}

		public Task<bool> Log(string message, CancellationToken cancellationToken = default)
		{
			Logs.Add(message);

			return Task.FromResult(true);
		}
	}
}
