using System.Net;
using DnsUpdater.Models;
using DnsUpdater.Services;
using Microsoft.Extensions.Configuration;

namespace DnsUpdater.Tests.Services.Scheduling
{
	public sealed class MutableConfigurationProvider(Dictionary<string, string?> values) : ConfigurationProvider
	{
		private Dictionary<string, string?> _values = new(values, StringComparer.OrdinalIgnoreCase);

		public override void Load()
		{
			Data = new Dictionary<string, string?>(_values, StringComparer.OrdinalIgnoreCase);
		}

		public void Replace(Dictionary<string, string?> values)
		{
			_values = new Dictionary<string, string?>(values, StringComparer.OrdinalIgnoreCase);
			Load();
			OnReload();
		}
	}

	public sealed class MutableConfigurationSource(MutableConfigurationProvider provider) : IConfigurationSource
	{
		public IConfigurationProvider Build(IConfigurationBuilder builder)
		{
			return provider;
		}
	}

	public sealed class ScriptedDnsProvider : IDnsProvider
	{
		private readonly object _sync = new();
		private readonly List<(int Count, TaskCompletionSource Signal)> _waiters = [];
		private int _calls;
		private int _active;
		private int _maxConcurrent;

		public Func<DnsProviderSettings, string, IPAddress, CancellationToken, Task<Result>> Handler { get; set; } =
			(_, _, _, _) => Task.FromResult(Result.CreateSuccessResult());

		public int Calls
		{
			get
			{
				lock (_sync)
				{
					return _calls;
				}
			}
		}

		public int MaxConcurrent
		{
			get
			{
				lock (_sync)
				{
					return _maxConcurrent;
				}
			}
		}

		public List<(string Domain, IPAddress Address)> Updates { get; } = [];

		public Task WaitForCallsAsync(int count)
		{
			lock (_sync)
			{
				if (_calls >= count)
				{
					return Task.CompletedTask;
				}

				var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

				_waiters.Add((count, signal));

				return signal.Task;
			}
		}

		public async Task<Result> UpdateAsync(DnsProviderSettings settings, string domain, IPAddress ipAddress,
			CancellationToken cancellationToken)
		{
			lock (_sync)
			{
				_calls++;
				_active++;
				_maxConcurrent = Math.Max(_maxConcurrent, _active);
				Updates.Add((domain, ipAddress));

				foreach (var waiter in _waiters.Where(waiter => waiter.Count <= _calls).ToArray())
				{
					waiter.Signal.TrySetResult();
					_waiters.Remove(waiter);
				}
			}

			try
			{
				return await Handler(settings, domain, ipAddress, cancellationToken);
			}
			finally
			{
				lock (_sync)
				{
					_active--;
				}
			}
		}
	}

	public sealed class ScriptedUpdateStorage : IUpdateStorage
	{
		private readonly object _sync = new();
		private readonly List<(int Count, TaskCompletionSource Signal)> _waiters = [];
		private int _backupCalls;
		private int _activeBackups;
		private int _maxConcurrentBackups;

		public Func<CancellationToken, Task<Result<FileInfo>>> BackupHandler { get; set; } =
			_ => Task.FromResult(Result.CreateErrorResult<FileInfo>());

		public int BackupCalls
		{
			get
			{
				lock (_sync)
				{
					return _backupCalls;
				}
			}
		}

		public int MaxConcurrentBackups
		{
			get
			{
				lock (_sync)
				{
					return _maxConcurrentBackups;
				}
			}
		}

		public Task WaitForBackupCallsAsync(int count)
		{
			lock (_sync)
			{
				if (_backupCalls >= count)
				{
					return Task.CompletedTask;
				}

				var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

				_waiters.Add((count, signal));

				return signal.Task;
			}
		}

		public Task<DbUpdates> Store(string domain, IPAddress ip, string provider, bool success, string? message,
			CancellationToken cancellationToken)
		{
			throw new NotSupportedException();
		}

		public Task<DbUpdates> Query(CancellationToken cancellationToken)
		{
			throw new NotSupportedException();
		}

		public async Task<Result<FileInfo>> Backup(BackupMode mode, CancellationToken cancellationToken)
		{
			lock (_sync)
			{
				_backupCalls++;
				_activeBackups++;
				_maxConcurrentBackups = Math.Max(_maxConcurrentBackups, _activeBackups);

				foreach (var waiter in _waiters.Where(waiter => waiter.Count <= _backupCalls).ToArray())
				{
					waiter.Signal.TrySetResult();
					_waiters.Remove(waiter);
				}
			}

			try
			{
				return await BackupHandler(cancellationToken);
			}
			finally
			{
				lock (_sync)
				{
					_activeBackups--;
				}
			}
		}
	}
}
