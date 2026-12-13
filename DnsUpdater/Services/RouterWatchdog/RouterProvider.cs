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
	}

	/// <summary>
	/// Defaults owned by a router provider. These values must not be applied to a
	/// different router type.
	/// </summary>
	public sealed record RouterProviderDefaults(string Type, int DefaultPort, string DefaultWanInterface,
		int ReconnectTimeoutSeconds);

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
	}

	/// <summary>
	/// Error markers that the watchdog policy can recognize without depending on a
	/// particular router implementation.
	/// </summary>
	public static class RouterCommunicationErrors
	{
		public const string HostKeyVerificationFailed = "SSH host key verification failed";
	}

	public class RouterProviderFactory(IRouterWatchdogStateStore stateStore, ILoggerFactory loggerFactory)
		: IRouterProviderFactory
	{
		private static readonly RouterProviderDefaults IskratelDefaults = new(
			RouterProviderTypes.IskratelRtGm3, 22, "ppp0.1", 300);

		public bool IsSupported(string? type)
		{
			return GetDefaults(type) != null;
		}

		public RouterProviderDefaults? GetDefaults(string? type)
		{
			return string.Equals(type, RouterProviderTypes.IskratelRtGm3, StringComparison.OrdinalIgnoreCase)
				? IskratelDefaults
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
				Username = router.Username!,
				Password = router.Password!,
				WanInterface = string.IsNullOrWhiteSpace(router.WanInterface)
					? defaults.DefaultWanInterface
					: router.WanInterface!,
				HostKeyFingerprint = string.IsNullOrWhiteSpace(router.HostKeyFingerprint)
					? null
					: router.HostKeyFingerprint.Trim()
			};

			if (!string.Equals(defaults.Type, RouterProviderTypes.IskratelRtGm3, StringComparison.OrdinalIgnoreCase))
			{
				throw new InvalidOperationException($"Unsupported router type '{defaults.Type}'.");
			}

			var sessionFactory = new IskratelSshSessionFactory(settings, stateStore,
				loggerFactory.CreateLogger<IskratelSshSessionFactory>());

			return new IskratelRouterProvider(settings, sessionFactory,
				loggerFactory.CreateLogger<IskratelRouterProvider>());
		}
	}

	/// <summary>
	/// Fully resolved router connection settings. Defaults are resolved from the
	/// selected provider before this object is created.
	/// </summary>
	public sealed class RouterConnectionSettings
	{
		public required string Type { get; init; }

		public required string Host { get; init; }

		public required int Port { get; init; }

		public required string Username { get; init; }

		public required string Password { get; init; }

		public required string WanInterface { get; init; }

		public string? HostKeyFingerprint { get; init; }
	}
}
