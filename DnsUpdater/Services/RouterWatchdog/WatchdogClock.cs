namespace DnsUpdater.Services.RouterWatchdog
{
	/// <summary>
	/// Small abstraction over time and delays so watchdog policy can be tested with
	/// controllable time without sleeping.
	/// </summary>
	public interface IWatchdogClock
	{
		DateTimeOffset UtcNow { get; }

		Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken);
	}

	public sealed class SystemWatchdogClock(TimeProvider timeProvider) : IWatchdogClock
	{
		public DateTimeOffset UtcNow => timeProvider.GetUtcNow();

		public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
		{
			return Task.Delay(delay, timeProvider, cancellationToken);
		}
	}
}
