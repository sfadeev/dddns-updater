using DnsUpdater.Models;

namespace DnsUpdater.Services.RouterWatchdog
{
	/// <summary>
	/// Router-specific communication and WAN control. Implementations must not
	/// implement watchdog policy such as attempt counters, cooldown or
	/// <c>ReconnectEnabled</c> checks.
	/// </summary>
	public interface IRouterProvider
	{
		/// <summary>
		/// Reads the current WAN status from the router. Communication and
		/// authentication failures are returned as a failed <see cref="Result{TData}"/>.
		/// </summary>
		Task<Result<WanStatus>> GetWanStatusAsync(CancellationToken cancellationToken);

		/// <summary>
		/// Starts the router-specific WAN reconnection operation. A successful result
		/// only means that the command was issued; the watchdog verifies the resulting
		/// WAN state separately.
		/// </summary>
		Task<Result> ReconnectWanAsync(CancellationToken cancellationToken);

		/// <summary>
		/// Session identity observed immediately before the last reconnection command,
		/// when the provider can capture it. The watchdog uses it as additional proof
		/// that a new WAN session exists after reconnection. Providers that cannot
		/// observe sessions return <see langword="null"/>.
		/// </summary>
		WanSessionBaseline? GetReconnectBaseline()
		{
			return null;
		}
	}

	/// <summary>
	/// Defaults and authentication requirements owned by a router provider. These
	/// values must not be applied to a different router type.
	/// </summary>
	public sealed record RouterProviderDefaults(string Type, int DefaultPort, string DefaultWanInterface,
		int ReconnectTimeoutSeconds, bool RequiresPasswordAuthentication = true, bool RequiresApiToken = false);

	/// <summary>
	/// Creates the configured router provider and exposes its defaults for
	/// validation and documentation.
	/// </summary>
	public interface IRouterProviderFactory
	{
		bool IsSupported(string? type);

		RouterProviderDefaults? GetDefaults(string? type);

		IRouterProvider Create(RouterWatchdogOptions options);

		int ResolveReconnectTimeoutSeconds(RouterWatchdogOptions options);
	}

	public static class RouterProviderTypes
	{
		public const string IskratelRtGm3 = "IskratelRtGm3";

		public const string Keenetic = "Keenetic";
	}

	/// <summary>
	/// Error markers that the watchdog policy can recognize without depending on a
	/// particular router implementation.
	/// </summary>
	public static class RouterCommunicationErrors
	{
		public const string HostKeyVerificationFailed = "SSH host key verification failed";

		/// <summary>
		/// The reconnection command may have executed partially, so the previous WAN
		/// observation can no longer be trusted. The watchdog suspends DNS updates
		/// instead of restoring the previous address.
		/// </summary>
		public const string ReconnectOutcomeUncertain = "Router WAN reconnection outcome is uncertain";
	}

	public class RouterProviderFactory(IRouterWatchdogStateStore stateStore, ILoggerFactory loggerFactory)
		: IRouterProviderFactory
	{
		private static readonly RouterProviderDefaults IskratelDefaults = new(
			RouterProviderTypes.IskratelRtGm3, 22, "ppp0.1", 300);

		private static readonly RouterProviderDefaults KeeneticDefaults = new(
			RouterProviderTypes.Keenetic, 443, "PPPoE0", 180, RequiresPasswordAuthentication: false,
			RequiresApiToken: true);

		public bool IsSupported(string? type)
		{
			return GetDefaults(type) != null;
		}

		public RouterProviderDefaults? GetDefaults(string? type)
		{
			if (string.Equals(type, RouterProviderTypes.IskratelRtGm3, StringComparison.OrdinalIgnoreCase))
			{
				return IskratelDefaults;
			}

			return string.Equals(type, RouterProviderTypes.Keenetic, StringComparison.OrdinalIgnoreCase)
				? KeeneticDefaults
				: null;
		}

		public int ResolveReconnectTimeoutSeconds(RouterWatchdogOptions options)
		{
			var defaults = GetDefaults(options.Router.Type)
				?? throw new InvalidOperationException($"Unsupported router type '{options.Router.Type}'.");

			return options.ReconnectTimeoutSeconds ?? defaults.ReconnectTimeoutSeconds;
		}

		public IRouterProvider Create(RouterWatchdogOptions options)
		{
			var defaults = GetDefaults(options.Router.Type)
				?? throw new InvalidOperationException($"Unsupported router type '{options.Router.Type}'.");

			var router = options.Router;

			var settings = new RouterConnectionSettings
			{
				Type = defaults.Type,
				Host = router.Host!,
				Port = router.Port ?? defaults.DefaultPort,
				Username = router.Username,
				Password = router.Password,
				ApiToken = string.IsNullOrWhiteSpace(router.ApiToken) ? null : router.ApiToken.Trim(),
				TlsServerName = string.IsNullOrWhiteSpace(router.TlsServerName) ? null : router.TlsServerName.Trim(),
				WanInterface = string.IsNullOrWhiteSpace(router.WanInterface)
					? defaults.DefaultWanInterface
					: router.WanInterface!,
				HostKeyFingerprint = string.IsNullOrWhiteSpace(router.HostKeyFingerprint)
					? null
					: router.HostKeyFingerprint.Trim()
			};

			if (string.Equals(defaults.Type, RouterProviderTypes.IskratelRtGm3, StringComparison.OrdinalIgnoreCase))
			{
				var sessionFactory = new IskratelSshSessionFactory(settings, stateStore,
					loggerFactory.CreateLogger<IskratelSshSessionFactory>());

				return new IskratelRouterProvider(settings, sessionFactory,
					loggerFactory.CreateLogger<IskratelRouterProvider>());
			}

			if (string.Equals(defaults.Type, RouterProviderTypes.Keenetic, StringComparison.OrdinalIgnoreCase))
			{
				var rciClient = new KeeneticRciClient(settings,
					loggerFactory.CreateLogger<KeeneticRciClient>());

				return new KeeneticRouterProvider(settings, rciClient,
					loggerFactory.CreateLogger<KeeneticRouterProvider>());
			}

			throw new InvalidOperationException($"Unsupported router type '{defaults.Type}'.");
		}
	}

	/// <summary>
	/// Fully resolved router connection settings. Defaults are resolved from the
	/// selected provider before this object is created. Authentication fields that
	/// the selected provider does not use remain <see langword="null"/>.
	/// </summary>
	public sealed class RouterConnectionSettings
	{
		public required string Type { get; init; }

		public required string Host { get; init; }

		public required int Port { get; init; }

		/// <summary>SSH username used by the Iskratel provider.</summary>
		public string? Username { get; init; }

		/// <summary>SSH password used by the Iskratel provider.</summary>
		public string? Password { get; init; }

		/// <summary>RCI API token used by the Keenetic provider.</summary>
		public string? ApiToken { get; init; }

		/// <summary>
		/// TLS server name used by the Keenetic provider for SNI and certificate
		/// validation while the TCP connection goes directly to <see cref="Host"/>.
		/// </summary>
		public string? TlsServerName { get; init; }

		public required string WanInterface { get; init; }

		public string? HostKeyFingerprint { get; init; }
	}
}
