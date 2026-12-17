using DnsUpdater.Services;
using DnsUpdater.Tests.Services.RouterWatchdog;
using Microsoft.Extensions.Logging;

namespace DnsUpdater.Tests.Services
{
	public class HealthcheckLifecycleServiceTests
	{
		private sealed class BlockingHealthcheckService : IHealthcheckService
		{
			private readonly TaskCompletionSource<bool> _completion =
				new(TaskCreationOptions.RunContinuationsAsynchronously);

			public int StartCalls { get; private set; }

			public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

			public TaskCompletionSource StartCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

			public Task<bool> Success(CancellationToken cancellationToken = default)
			{
				return Task.FromResult(true);
			}

			public Task<bool> Start(CancellationToken cancellationToken = default)
			{
				StartCalls++;
				Started.TrySetResult();
				cancellationToken.Register(() =>
				{
					StartCancelled.TrySetResult();
					_completion.TrySetCanceled(cancellationToken);
				});

				return _completion.Task;
			}

			public Task<bool> Failure(string message, CancellationToken cancellationToken = default)
			{
				return Task.FromResult(true);
			}

			public Task<bool> Log(string message, CancellationToken cancellationToken = default)
			{
				return Task.FromResult(true);
			}
		}

		[Test]
		public async Task StartAndStop_InvokeHealthcheckWithoutBlockingAndLogLifecycle()
		{
			var healthcheck = new BlockingHealthcheckService();
			var logger = new RecordingLogger<HealthcheckLifecycleService>();
			var service = new HealthcheckLifecycleService(logger, healthcheck);

			await service.StartAsync(CancellationToken.None);
			await healthcheck.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

			Assert.That(healthcheck.StartCalls, Is.EqualTo(1));
			Assert.That(service.ExecuteTask!.IsCompleted, Is.False);

			await service.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

			Assert.That(healthcheck.StartCancelled.Task.IsCompleted, Is.True);
			Assert.That(logger.Entries.Any(x => x.Level == LogLevel.Information
				&& x.Message.Contains("Service started", StringComparison.Ordinal)), Is.True);
			Assert.That(logger.Entries.Any(x => x.Level == LogLevel.Information
				&& x.Message.Contains("Service stopping", StringComparison.Ordinal)), Is.True);
		}
	}
}
