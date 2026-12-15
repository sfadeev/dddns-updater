namespace DnsUpdater.Services.RouterWatchdog
{
	/// <summary>
	/// Requests an immediate DNS update after the watchdog confirms a new public
	/// WAN address. Returns <see langword="false"/> when the request could not be
	/// scheduled so the watchdog can retry later.
	/// </summary>
	public interface IDnsUpdateTrigger
	{
		Task<bool> TriggerAsync(CancellationToken cancellationToken);
	}

	public sealed class DnsUpdateTrigger(DnsUpdateService dnsUpdateService,
		ILogger<DnsUpdateTrigger> logger) : IDnsUpdateTrigger
	{
		public Task<bool> TriggerAsync(CancellationToken cancellationToken)
		{
			try
			{
				cancellationToken.ThrowIfCancellationRequested();

				dnsUpdateService.TriggerImmediateCheck("router WAN IP change");

				logger.LogInformation("Triggered an immediate DNS update after router WAN IP change.");

				return Task.FromResult(true);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				logger.LogWarning(ex, "Failed to schedule an immediate DNS update after router WAN IP change.");

				return Task.FromResult(false);
			}
		}
	}
}
