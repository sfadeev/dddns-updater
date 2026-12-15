using DnsUpdater.Models;
using Microsoft.Extensions.Options;

namespace DnsUpdater.Services
{
	/// <summary>
	/// Runs the initial backup check at startup and then repeats it at the
	/// configured fixed interval. Failures simply wait for the next interval and
	/// each loop iteration runs sequentially, preventing overlap.
	/// </summary>
	public sealed class BackupService(ILogger<BackupService> logger, IMessageSender messageSender,
		IUpdateStorage storage, IOptions<AppOptions> options, TimeProvider timeProvider) : BackgroundService
	{
		public async Task BackupOnceAsync(CancellationToken cancellationToken)
		{
			try
			{
				var result = await storage.Backup(BackupMode.Auto, cancellationToken);

				if (result.Success)
				{
					await messageSender.Send(
						Messages.BackupCreated(result.Data!.Name, result.Data!.Length),
						MessageType.Info, cancellationToken);
				}
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				logger.LogError(ex, "Failed to backup configs.");

				var message = ExceptionUtils.BuildMessage(ex);

				await messageSender.Send(
					Messages.BackupFailed(message),
					MessageType.Failure, cancellationToken);
			}
		}

		protected override async Task ExecuteAsync(CancellationToken stoppingToken)
		{
			logger.LogInformation("Backup service started.");

			try
			{
				while (stoppingToken.IsCancellationRequested == false)
				{
					await BackupOnceAsync(stoppingToken);

					await TimeProviderDelay.DelayAsync(options.Value.BackupInterval, timeProvider, stoppingToken);
				}
			}
			catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
			{
				logger.LogInformation("Backup service stopped.");
			}
		}
	}
}
