using System.Net;
using DnsUpdater.Models;
using DnsUpdater.Services.RouterWatchdog;
using Microsoft.Extensions.Options;

namespace DnsUpdater.Tests.Services.RouterWatchdog
{
	public class RouterWanWriteCoordinatorTests
	{
		private static readonly IPAddress Public = IPAddress.Parse("8.8.8.8");

		[Test]
		public async Task ReconnectWaitsForInFlightWriteAndBlocksNewWrites()
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x => x.ReconnectEnabled = false);
			var clock = new TestWatchdogClock();
			var monitor = new RouterWanStatusProvider(Options.Create(options), clock);
			var coordinator = new RouterWanWriteCoordinator(monitor);

			monitor.Report(RouterWanState.ConnectedPublic, Public, clock.UtcNow);

			var writeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var releaseWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

			var write = coordinator.ExecuteDnsWriteAsync(Public, async () =>
			{
				writeStarted.TrySetResult();

				await releaseWrite.Task;

				return Result.CreateSuccessResult();
			}, CancellationToken.None);

			await writeStarted.Task;

			var reconnectGate = coordinator.EnterReconnectAsync(CancellationToken.None);

			Assert.That(reconnectGate.IsCompleted, Is.False);

			releaseWrite.TrySetResult();

			Assert.That((await write).Executed, Is.True);

			using (await reconnectGate)
			{
				monitor.Report(RouterWanState.Reconnecting, null, clock.UtcNow);
			}

			var secondWriteCalled = false;

			var second = await coordinator.ExecuteDnsWriteAsync(Public, () =>
			{
				secondWriteCalled = true;

				return Task.FromResult(Result.CreateSuccessResult());
			}, CancellationToken.None);

			Assert.That(second.Executed, Is.False);
			Assert.That(secondWriteCalled, Is.False);
		}
	}
}
