using System.Text.RegularExpressions;
using DnsUpdater.Models;
using Microsoft.Extensions.Options;

namespace DnsUpdater.Services.RouterWatchdog
{
	/// <summary>
	/// Validates router watchdog settings only when the watchdog is enabled. An
	/// existing deployment that does not use the watchdog therefore remains valid.
	/// </summary>
	public sealed partial class RouterWatchdogOptionsValidator(IRouterProviderFactory providerFactory)
		: IValidateOptions<RouterWatchdogOptions>
	{
		[GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_.:-]*$", RegexOptions.CultureInvariant)]
		private static partial Regex WanInterfaceRegex();

		public ValidateOptionsResult Validate(string? name, RouterWatchdogOptions options)
		{
			if (options.Enabled == false)
			{
				return ValidateOptionsResult.Success;
			}

			var failures = new List<string>();

			if (options.CheckIntervalSeconds <= 0)
			{
				failures.Add("RouterWatchdog:CheckIntervalSeconds must be greater than zero.");
			}

			if (options.ReconnectTimeoutSeconds is <= 0)
			{
				failures.Add("RouterWatchdog:ReconnectTimeoutSeconds must be greater than zero when set.");
			}

			if (options.MaxReconnectAttempts <= 0)
			{
				failures.Add("RouterWatchdog:MaxReconnectAttempts must be greater than zero.");
			}

			if (options.ReconnectCooldownSeconds <= 0)
			{
				failures.Add("RouterWatchdog:ReconnectCooldownSeconds must be greater than zero.");
			}

			var router = options.Router;

			if (string.IsNullOrWhiteSpace(router.Type))
			{
				failures.Add("RouterWatchdog:Router:Type is required.");
			}
			else if (providerFactory.IsSupported(router.Type) == false)
			{
				failures.Add($"RouterWatchdog:Router:Type '{router.Type}' is not supported.");
			}

			if (string.IsNullOrWhiteSpace(router.Host))
			{
				failures.Add("RouterWatchdog:Router:Host is required.");
			}

			var defaults = providerFactory.GetDefaults(router.Type);

			if (defaults?.RequiresPasswordAuthentication != false)
			{
				if (string.IsNullOrWhiteSpace(router.Username))
				{
					failures.Add("RouterWatchdog:Router:Username is required.");
				}

				if (string.IsNullOrEmpty(router.Password))
				{
					failures.Add("RouterWatchdog:Router:Password is required.");
				}
			}

			if (defaults?.RequiresApiToken == true && string.IsNullOrWhiteSpace(router.ApiToken))
			{
				failures.Add(
					$"RouterWatchdog:Router:ApiToken is required for router type '{defaults.Type}'.");
			}

			if (string.IsNullOrWhiteSpace(router.TlsServerName) == false
			    && Uri.CheckHostName(router.TlsServerName.Trim()) == UriHostNameType.Unknown)
			{
				failures.Add(
					"RouterWatchdog:Router:TlsServerName must be a valid hostname, for example router.example.net.");
			}

			if (router.Port is <= 0 or > 65535)
			{
				failures.Add("RouterWatchdog:Router:Port must be between 1 and 65535 when set.");
			}

			if (string.IsNullOrWhiteSpace(router.WanInterface) == false
			    && WanInterfaceRegex().IsMatch(router.WanInterface) == false)
			{
				failures.Add("RouterWatchdog:Router:WanInterface contains unsupported characters.");
			}

			if (string.IsNullOrWhiteSpace(router.HostKeyFingerprint) == false
			    && RouterHostKeyVerifier.IsValidFingerprint(router.HostKeyFingerprint) == false)
			{
				failures.Add(
					"RouterWatchdog:Router:HostKeyFingerprint must be an SSH SHA256 fingerprint, " +
					"for example SHA256:ohD8VZEXGWo6Ez8GSEJQ9WpafgLFsOfLOtGGQCQo6Og.");
			}

			return failures.Count == 0
				? ValidateOptionsResult.Success
				: ValidateOptionsResult.Fail(failures);
		}
	}
}
