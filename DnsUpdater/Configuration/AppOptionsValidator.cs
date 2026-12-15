using DnsUpdater.Models;
using Microsoft.Extensions.Options;

namespace DnsUpdater.Configuration
{
	public sealed class AppOptionsValidator : IValidateOptions<AppOptions>
	{
		public ValidateOptionsResult Validate(string? name, AppOptions options)
		{
			var failures = new List<string>();

			if (options.CheckInterval <= TimeSpan.Zero)
			{
				failures.Add("Settings:CheckInterval must be greater than zero.");
			}

			if (options.BackupInterval <= TimeSpan.Zero)
			{
				failures.Add("Settings:BackupInterval must be greater than zero.");
			}

			if (options.MaxBackoff < options.CheckInterval)
			{
				failures.Add("Settings:MaxBackoff must be greater than or equal to Settings:CheckInterval.");
			}

			if (double.IsFinite(options.BackoffMultiplier) == false || options.BackoffMultiplier <= 1)
			{
				failures.Add("Settings:BackoffMultiplier must be finite and greater than 1.");
			}

			return failures.Count == 0
				? ValidateOptionsResult.Success
				: ValidateOptionsResult.Fail(failures);
		}
	}
}
