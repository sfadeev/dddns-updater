using DnsUpdater.Models;
using DnsUpdater.Services;
using Microsoft.Extensions.Options;

namespace DnsUpdater.Tests.Services.Scheduling
{
	public class BackoffPolicyTests
	{
		private static IOptions<AppOptions> CreateOptions(Action<AppOptions>? configure = null)
		{
			var options = new AppOptions();

			configure?.Invoke(options);

			return Options.Create(options);
		}

		[Test]
		public void DefaultFailureDelays_FollowExpectedExponentialSequence()
		{
			var policy = new BackoffPolicy(CreateOptions(), () => 0.5);

			Assert.That(policy.RegularInterval, Is.EqualTo(TimeSpan.FromMinutes(5)));

			var delays = Enumerable.Range(1, 6)
				.Select(policy.CalculateFailureDelay)
				.ToArray();

			Assert.That(delays, Is.EqualTo(new[]
			{
				TimeSpan.FromMinutes(10),
				TimeSpan.FromMinutes(20),
				TimeSpan.FromMinutes(40),
				TimeSpan.FromMinutes(80),
				TimeSpan.FromMinutes(120),
				TimeSpan.FromMinutes(120)
			}));
		}

		[Test]
		public void FailureDelay_AppliesTenPercentJitterAndNeverExceedsMaximum()
		{
			var lowPolicy = new BackoffPolicy(CreateOptions(), () => 0d);
			var highPolicy = new BackoffPolicy(CreateOptions(), () => 1d);

			Assert.That(lowPolicy.CalculateFailureDelay(1), Is.EqualTo(TimeSpan.FromMinutes(9)));
			Assert.That(highPolicy.CalculateFailureDelay(1), Is.EqualTo(TimeSpan.FromMinutes(11)));
			Assert.That(highPolicy.CalculateFailureDelay(5), Is.EqualTo(TimeSpan.FromMinutes(120)));
			Assert.That(lowPolicy.CalculateFailureDelay(5), Is.EqualTo(TimeSpan.FromMinutes(108)));
		}

		[Test]
		public void CustomConfiguration_IsUsedByCentralPolicy()
		{
			var policy = new BackoffPolicy(CreateOptions(options =>
			{
				options.CheckInterval = TimeSpan.FromMinutes(2);
				options.MaxBackoff = TimeSpan.FromMinutes(15);
				options.BackoffMultiplier = 3;
			}), () => 0.5);

			Assert.That(policy.RegularInterval, Is.EqualTo(TimeSpan.FromMinutes(2)));
			Assert.That(policy.CalculateFailureDelay(1), Is.EqualTo(TimeSpan.FromMinutes(6)));
			Assert.That(policy.CalculateFailureDelay(2), Is.EqualTo(TimeSpan.FromMinutes(15)));
			Assert.That(policy.CalculateFailureDelay(10), Is.EqualTo(TimeSpan.FromMinutes(15)));
		}

		[Test]
		public void NonPositiveFailureCount_Throws()
		{
			var policy = new BackoffPolicy(CreateOptions(), () => 0.5);

			Assert.Throws<ArgumentOutOfRangeException>(() => policy.CalculateFailureDelay(0));
		}
	}
}
