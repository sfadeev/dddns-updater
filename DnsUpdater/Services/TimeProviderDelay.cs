namespace DnsUpdater.Services
{
	/// <summary>
	/// Waits through <see cref="TimeProvider"/> in chunks no longer than the
	/// platform timer limit, so long Retry-After or configured intervals do not
	/// fail with <see cref="ArgumentOutOfRangeException"/>.
	/// </summary>
	public static class TimeProviderDelay
	{
		internal static readonly TimeSpan MaxDelay =
			TimeSpan.FromTicks((uint.MaxValue - 1L) * TimeSpan.TicksPerMillisecond);

		public static async Task DelayAsync(TimeSpan delay, TimeProvider timeProvider,
			CancellationToken cancellationToken)
		{
			while (delay > TimeSpan.Zero)
			{
				var chunk = delay > MaxDelay ? MaxDelay : delay;

				await Task.Delay(chunk, timeProvider, cancellationToken);

				delay -= chunk;
			}
		}
	}
}
