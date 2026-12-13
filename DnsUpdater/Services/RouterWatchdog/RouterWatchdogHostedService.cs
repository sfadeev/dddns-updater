using DnsUpdater.Models;
using Microsoft.Extensions.Options;

namespace DnsUpdater.Services.RouterWatchdog
{
	/// <summary>
	/// Runs the router watchdog inside the existing application. The service is a
	/// no-op when the watchdog is disabled, preserving the previous behavior.
	/// </summary>
	public sealed class RouterWatchdogHostedService(ILogger<RouterWatchdogHostedService> logger,
		IOptions<RouterWatchdogOptions> options, RouterWatchdog routerWatchdog, IWatchdogClock clock)
		: BackgroundService
	{
		protected override async Task ExecuteAsync(CancellationToken stoppingToken)
		{
			var settings = options.Value;

			if (settings.Enabled == false)
			{
				logger.LogInformation("Router watchdog is disabled.");

				return;
			}

			var interval = TimeSpan.FromSeconds(settings.CheckIntervalSeconds);

			try
			{
				while (stoppingToken.IsCancellationRequested == false)
				{
					try
					{
						await routerWatchdog.CheckOnceAsync(stoppingToken);
					}
					catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
					{
						throw;
					}
					catch (Exception ex)
					{
						// A single failed monitoring cycle must not stop the hosted
						// service or the whole application.
						logger.LogError(ex, "Router watchdog monitoring cycle failed.");
					}

					await clock.DelayAsync(interval, stoppingToken);
				}
			}
			catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
			{
				logger.LogInformation("Router watchdog stopped.");
			}
		}
	}
}
