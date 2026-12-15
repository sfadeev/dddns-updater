using DnsUpdater.Services;

namespace DnsUpdater.Tests.Services.Scheduling
{
	public class TimeProviderDelayTests
	{
		[Test]
		public async Task LongDelay_IsSplitIntoSupportedTimerChunks()
		{
			var time = new ManualTimeProvider();
			var delay = TimeSpan.FromDays(60);
			var wait = TimeProviderDelay.DelayAsync(delay, time, CancellationToken.None);

			await time.WaitForActiveTimerAsync();

			var firstDelay = time.NextDelay!.Value;

			Assert.That(firstDelay, Is.LessThan(delay));
			Assert.That(firstDelay, Is.GreaterThan(TimeSpan.FromDays(49)));

			time.Advance(firstDelay);
			await time.WaitForActiveTimerAsync();

			Assert.That(wait.IsCompleted, Is.False);

			var remaining = time.NextDelay!.Value;

			Assert.That(firstDelay + remaining, Is.EqualTo(delay));

			time.Advance(remaining);
			await wait.WaitAsync(TimeSpan.FromSeconds(5));
		}

		[Test]
		public async Task LongDelay_IsCancelled()
		{
			var time = new ManualTimeProvider();
			using var cancellation = new CancellationTokenSource();
			var wait = TimeProviderDelay.DelayAsync(TimeSpan.FromDays(60), time, cancellation.Token);

			await time.WaitForActiveTimerAsync();
			cancellation.Cancel();

			Assert.That(async () => await wait, Throws.InstanceOf<OperationCanceledException>());
		}
	}
}
