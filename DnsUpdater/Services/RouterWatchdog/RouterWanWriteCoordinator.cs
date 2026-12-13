using System.Net;

namespace DnsUpdater.Services.RouterWatchdog
{
	/// <summary>
	/// Serializes the actual DNS write with reconnect initiation. A reconnect waits
	/// for an in-flight DNS write and invalidates the WAN snapshot before releasing
	/// the gate; DNS writes revalidate the confirmed public address immediately
	/// before calling a provider.
	/// </summary>
	public sealed class RouterWanWriteCoordinator(RouterWanStatusProvider statusProvider)
	{
		private readonly AsyncLock _gate = new();

		public Task<IDisposable> EnterReconnectAsync(CancellationToken cancellationToken)
		{
			return _gate.LockAsync(cancellationToken);
		}

		public async Task<DnsWriteResult<T>> ExecuteDnsWriteAsync<T>(IPAddress expectedAddress,
			Func<Task<T>> write, CancellationToken cancellationToken)
		{
			if (statusProvider.Enabled == false)
			{
				return new DnsWriteResult<T>(true, await write());
			}

			using (await _gate.LockAsync(cancellationToken))
			{
				var snapshot = statusProvider.GetSnapshot();

				if (snapshot.IsPublic == false
				    || snapshot.Address == null
				    || snapshot.Address.Equals(expectedAddress) == false
				    || statusProvider.IsStale(snapshot))
				{
					return DnsWriteResult<T>.Skipped;
				}

				var value = await write();

				return new DnsWriteResult<T>(true, value);
			}
		}
	}

	public readonly record struct DnsWriteResult<T>(bool Executed, T? Value)
	{
		public static DnsWriteResult<T> Skipped => new(false, default);
	}
}
