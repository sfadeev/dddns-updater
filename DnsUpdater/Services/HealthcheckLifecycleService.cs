namespace DnsUpdater.Services
{
	public class HealthcheckLifecycleService(ILogger<HealthcheckLifecycleService> logger,
		IHealthcheckService healthcheckService) : BackgroundService
	{
		protected override async Task ExecuteAsync(CancellationToken cancellationToken)
		{
			logger.LogInformation("Service started.");

			await healthcheckService.Start(cancellationToken);
		}

		public override async Task StopAsync(CancellationToken cancellationToken)
		{
			logger.LogInformation("Service stopping.");

			await base.StopAsync(cancellationToken);
		}
	}
}
