using DnsUpdater.Models;
using Quartz;

namespace DnsUpdater.Services.Jobs
{
	[DisallowConcurrentExecution]
	public class BackupConfigJob(ILogger<UpdateDnsJob> logger, IMessageSender messageSender, IUpdateStorage storage) : IJob
	{
		public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken = default)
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
			catch (Exception ex)
			{
				logger.LogError(ex, "Failed to backup configs.");
				
				var message = ExceptionUtils.BuildMessage(ex);
				
				await messageSender.Send(
					Messages.BackupFailed(message),
					MessageType.Failure, cancellationToken);
			}
		}
	}
}