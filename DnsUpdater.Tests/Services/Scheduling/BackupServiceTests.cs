using DnsUpdater.Models;
using DnsUpdater.Services;
using DnsUpdater.Tests.Services.RouterWatchdog;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DnsUpdater.Tests.Services.Scheduling
{
	public class BackupServiceTests
	{
		private string? _temporaryFile;

		[TearDown]
		public void TearDown()
		{
			if (_temporaryFile != null && File.Exists(_temporaryFile))
			{
				File.Delete(_temporaryFile);
			}
		}

		private static BackupService CreateService(ScriptedUpdateStorage storage, RecordingMessageSender messages,
			ManualTimeProvider time, AppOptions? options = null)
		{
			return new BackupService(NullLogger<BackupService>.Instance, messages, storage,
				Options.Create(options ?? new AppOptions()), time);
		}

		[Test]
		public async Task Startup_RunsBackupImmediatelyAndThenAtFixedInterval()
		{
			_temporaryFile = Path.Combine(Path.GetTempPath(), $"dddns-backup-{Guid.NewGuid():N}.zip");
			await File.WriteAllTextAsync(_temporaryFile, string.Empty);

			var time = new ManualTimeProvider();
			var storage = new ScriptedUpdateStorage
			{
				BackupHandler = _ => Task.FromResult(Result.CreateSuccessResult(new FileInfo(_temporaryFile)))
			};
			var messages = new RecordingMessageSender();
			var service = CreateService(storage, messages, time);

			await service.StartAsync(CancellationToken.None);

			await storage.WaitForBackupCallsAsync(1);
			await time.WaitForActiveTimerAsync();

			Assert.That(storage.BackupCalls, Is.EqualTo(1));
			Assert.That(time.NextDelay, Is.EqualTo(TimeSpan.FromMinutes(30)));
			Assert.That(messages.Messages, Has.Count.EqualTo(1));
			Assert.That(messages.Messages[0].Type, Is.EqualTo(MessageType.Info));

			time.Advance(TimeSpan.FromMinutes(30));
			await storage.WaitForBackupCallsAsync(2);
			await time.WaitForActiveTimerAsync();

			Assert.That(time.NextDelay, Is.EqualTo(TimeSpan.FromMinutes(30)));
			Assert.That(messages.Messages, Has.Count.EqualTo(2));

			await service.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
		}

		[Test]
		public async Task NoChanges_DoesNotNotify_AndFailureRetriesAtNextRegularInterval()
		{
			var time = new ManualTimeProvider();
			var call = 0;
			var storage = new ScriptedUpdateStorage
			{
				BackupHandler = _ =>
				{
					call++;

					if (call == 1)
					{
						throw new InvalidOperationException("disk full");
					}

					return Task.FromResult(Result.CreateErrorResult<FileInfo>());
				}
			};
			var messages = new RecordingMessageSender();
			var service = CreateService(storage, messages, time);

			await service.StartAsync(CancellationToken.None);
			await storage.WaitForBackupCallsAsync(1);
			await time.WaitForActiveTimerAsync();

			Assert.That(messages.Messages, Has.Count.EqualTo(1));
			Assert.That(messages.Messages[0].Type, Is.EqualTo(MessageType.Failure));
			Assert.That(messages.Messages[0].Message, Does.Contain("disk full"));
			Assert.That(time.NextDelay, Is.EqualTo(TimeSpan.FromMinutes(30)));

			time.Advance(TimeSpan.FromMinutes(30));
			await storage.WaitForBackupCallsAsync(2);
			await time.WaitForActiveTimerAsync();

			Assert.That(storage.BackupCalls, Is.EqualTo(2));
			Assert.That(messages.Messages, Has.Count.EqualTo(1));
			Assert.That(time.NextDelay, Is.EqualTo(TimeSpan.FromMinutes(30)));

			await service.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
		}

		[Test]
		public async Task SlowBackup_PreventsOverlapAndNextRunWaitsFullInterval()
		{
			var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var calls = 0;
			var time = new ManualTimeProvider();
			var storage = new ScriptedUpdateStorage
			{
				BackupHandler = async cancellationToken =>
				{
					if (Interlocked.Increment(ref calls) == 1)
					{
						await releaseFirst.Task.WaitAsync(cancellationToken);
					}

					return Result.CreateErrorResult<FileInfo>();
				}
			};
			var messages = new RecordingMessageSender();
			var service = CreateService(storage, messages, time);

			await service.StartAsync(CancellationToken.None);
			await storage.WaitForBackupCallsAsync(1);

			time.Advance(TimeSpan.FromMinutes(30));
			await Task.Delay(20);

			Assert.That(storage.BackupCalls, Is.EqualTo(1));

			releaseFirst.TrySetResult();
			await time.WaitForActiveTimerAsync();

			Assert.That(storage.BackupCalls, Is.EqualTo(1));
			Assert.That(storage.MaxConcurrentBackups, Is.EqualTo(1));
			Assert.That(time.NextDelay, Is.EqualTo(TimeSpan.FromMinutes(30)));

			time.Advance(TimeSpan.FromMinutes(30));
			await storage.WaitForBackupCallsAsync(2);

			Assert.That(storage.BackupCalls, Is.EqualTo(2));
			Assert.That(storage.MaxConcurrentBackups, Is.EqualTo(1));

			await service.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
		}

		[Test]
		public async Task CancellationDuringWaitOrRunningBackup_StopsCleanly()
		{
			var time = new ManualTimeProvider();
			var storage = new ScriptedUpdateStorage();
			var messages = new RecordingMessageSender();
			var service = CreateService(storage, messages, time);

			await service.StartAsync(CancellationToken.None);
			await storage.WaitForBackupCallsAsync(1);
			await time.WaitForActiveTimerAsync();

			await service.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

			var runningStorage = new ScriptedUpdateStorage
			{
				BackupHandler = async cancellationToken =>
				{
					await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);

					return Result.CreateErrorResult<FileInfo>();
				}
			};
			var runningService = CreateService(runningStorage, new RecordingMessageSender(), new ManualTimeProvider());

			await runningService.StartAsync(CancellationToken.None);
			await runningStorage.WaitForBackupCallsAsync(1);

			await runningService.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

			Assert.That(runningService.ExecuteTask?.IsCompleted, Is.True);
		}
	}
}
