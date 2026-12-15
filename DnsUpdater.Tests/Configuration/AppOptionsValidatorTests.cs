using DnsUpdater.Configuration;
using DnsUpdater.Models;

namespace DnsUpdater.Tests.Configuration
{
	public class AppOptionsValidatorTests
	{
		private readonly AppOptionsValidator _validator = new();

		[Test]
		public void Defaults_MatchDocumentedValuesAndAreValid()
		{
			var options = new AppOptions();
			var result = _validator.Validate(null, options);

			Assert.That(result.Succeeded, Is.True);
			Assert.That(options.CheckInterval, Is.EqualTo(TimeSpan.FromMinutes(5)));
			Assert.That(options.MaxBackoff, Is.EqualTo(TimeSpan.FromHours(2)));
			Assert.That(options.BackoffMultiplier, Is.EqualTo(2));
			Assert.That(options.BackupInterval, Is.EqualTo(TimeSpan.FromMinutes(30)));
		}

		[Test]
		public void CheckInterval_MustBePositive()
		{
			var result = _validator.Validate(null, new AppOptions { CheckInterval = TimeSpan.Zero });

			Assert.That(result.Failed, Is.True);
			Assert.That(result.FailureMessage, Does.Contain("Settings:CheckInterval"));
		}

		[Test]
		public void BackupInterval_MustBePositive()
		{
			var result = _validator.Validate(null, new AppOptions { BackupInterval = TimeSpan.FromMinutes(-1) });

			Assert.That(result.Failed, Is.True);
			Assert.That(result.FailureMessage, Does.Contain("Settings:BackupInterval"));
		}

		[Test]
		public void MaxBackoff_MustNotBeLessThanCheckInterval()
		{
			var result = _validator.Validate(null, new AppOptions
			{
				CheckInterval = TimeSpan.FromMinutes(5),
				MaxBackoff = TimeSpan.FromMinutes(4)
			});

			Assert.That(result.Failed, Is.True);
			Assert.That(result.FailureMessage, Does.Contain("Settings:MaxBackoff"));
		}

		[Test]
		public void BackoffMultiplier_MustBeFiniteAndGreaterThanOne()
		{
			foreach (var multiplier in new[] { 1d, 0d, -2d, double.NaN, double.PositiveInfinity })
			{
				var result = _validator.Validate(null, new AppOptions { BackoffMultiplier = multiplier });

				Assert.That(result.Failed, Is.True, $"Expected multiplier {multiplier} to fail.");
				Assert.That(result.FailureMessage, Does.Contain("Settings:BackoffMultiplier"));
			}
		}
	}
}
