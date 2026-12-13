using Quartz;

namespace DnsUpdater.Services.RouterWatchdog
{
	/// <summary>
	/// Requests an immediate DNS update after the watchdog confirms a public WAN
	/// address. Returns <see langword="false"/> when the request could not be
	/// scheduled, so the watchdog can retry after the scheduler becomes ready.
	/// </summary>
	public interface IDnsUpdateTrigger
	{
		Task<bool> TriggerAsync(CancellationToken cancellationToken);
	}

	public sealed class QuartzDnsUpdateTrigger(ISchedulerFactory schedulerFactory,
		ILogger<QuartzDnsUpdateTrigger> logger) : IDnsUpdateTrigger
	{
		public async Task<bool> TriggerAsync(CancellationToken cancellationToken)
		{
			try
			{
				var scheduler = await schedulerFactory.GetScheduler(cancellationToken);

				if (scheduler.Status != SchedulerStatus.Running)
				{
					logger.LogDebug("DNS update trigger deferred because the scheduler is not running yet.");

					return false;
				}

				var jobKey = new JobKey("UpdateDns");

				if (await scheduler.GetJobDetail(jobKey, cancellationToken) == null)
				{
					logger.LogDebug("DNS update trigger deferred because job {JobKey} is not configured.", jobKey);

					return false;
				}

				await scheduler.TriggerJob(jobKey, cancellationToken);

				logger.LogInformation("Triggered an immediate DNS update after router WAN recovery.");

				return true;
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				logger.LogWarning(ex, "Failed to schedule an immediate DNS update after router WAN recovery.");

				return false;
			}
		}
	}
}
