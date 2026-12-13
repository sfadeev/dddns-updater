using System.Net;
using DnsUpdater.Services;

namespace DnsUpdater.Models
{
	/// <summary>
	/// Optional router watchdog configuration. The watchdog monitors the WAN IPv4
	/// address reported by a router and can reconnect the WAN connection when the
	/// address is not globally reachable. The section is optional and disabled by
	/// default so existing deployments keep using external IP providers.
	/// </summary>
	public class RouterWatchdogOptions : IConfigOptions
	{
		public static string SectionName => "RouterWatchdog";

		/// <summary>
		/// Enables router monitoring and makes the router WAN address the only IP
		/// source for DNS updates. External IP discovery providers are not queried
		/// while the watchdog is enabled. Default: <see langword="false"/>.
		/// </summary>
		public bool Enabled { get; set; }

		/// <summary>
		/// Allows automatic WAN reconnection when a nonpublic IPv4 address is
		/// detected. Reconnection also requires <see cref="Enabled"/>. Default:
		/// <see langword="false"/> (monitoring-only mode).
		/// </summary>
		public bool ReconnectEnabled { get; set; }

		/// <summary>
		/// Interval between regular WAN status checks, in seconds. Must be positive.
		/// Default: 60.
		/// </summary>
		public int CheckIntervalSeconds { get; set; } = 60;

		/// <summary>
		/// Maximum time to wait for WAN connectivity to be restored after a
		/// reconnection command, in seconds. When not set, the value is taken from
		/// the selected router provider (Iskratel RT-GM-3: 300 seconds).
		/// </summary>
		public int? ReconnectTimeoutSeconds { get; set; }

		/// <summary>
		/// Maximum number of unsuccessful reconnection attempts in one sequence
		/// before the watchdog enters cooldown. A completed reconnection that still
		/// results in a nonpublic WAN address counts as unsuccessful. Default: 5.
		/// </summary>
		public int MaxReconnectAttempts { get; set; } = 5;

		/// <summary>
		/// Waiting period after <see cref="MaxReconnectAttempts"/> is reached, in
		/// seconds. Monitoring continues during cooldown, but no reconnection is
		/// initiated. The counter and cooldown are persisted across application
		/// restarts. Default: 3600.
		/// </summary>
		public int ReconnectCooldownSeconds { get; set; } = 3600;

		/// <summary>
		/// Connection settings for the single router monitored by this application
		/// instance.
		/// </summary>
		public RouterConnectionOptions Router { get; set; } = new();
	}

	/// <summary>
	/// Router connection settings. Required values are validated only when the
	/// watchdog is enabled, so an existing configuration without a router section
	/// remains valid.
	/// </summary>
	public class RouterConnectionOptions
	{
		/// <summary>
		/// Router provider identifier, for example <c>IskratelRtGm3</c>. Required
		/// when the watchdog is enabled.
		/// </summary>
		public string? Type { get; set; }

		/// <summary>
		/// Router hostname or IP address reachable from the application. Required
		/// when the watchdog is enabled.
		/// </summary>
		public string? Host { get; set; }

		/// <summary>
		/// Management connection port. When not set, the router provider default is
		/// used (Iskratel RT-GM-3: 22). Port 22 is the standard SSH port, not
		/// necessarily the factory-configured port of the router.
		/// </summary>
		public int? Port { get; set; }

		/// <summary>
		/// Authentication username. Required when the watchdog is enabled. Can be
		/// supplied through an environment variable, for example
		/// <c>RouterWatchdog__Router__Username</c>.
		/// </summary>
		public string? Username { get; set; }

		/// <summary>
		/// Authentication password. Required when the watchdog is enabled. Can be
		/// supplied through an environment variable, for example
		/// <c>RouterWatchdog__Router__Password</c>. The value is never logged or
		/// included in notifications.
		/// </summary>
		public string? Password { get; set; }

		/// <summary>
		/// WAN interface to monitor. When not set, the router provider default is
		/// used (Iskratel RT-GM-3: <c>ppp0.1</c>).
		/// </summary>
		public string? WanInterface { get; set; }

		/// <summary>
		/// Expected SSH host key fingerprint in OpenSSH SHA256 format, for example
		/// <c>SHA256:ohD8VZEXGWo6Ez8GSEJQ9WpafgLFsOfLOtGGQCQo6Og</c>. When set, the
		/// router must present exactly this key. When not set, the first successful
		/// connection pins the fingerprint in the watchdog state file (trust on
		/// first use) and later changes are rejected until the stored value is
		/// removed or this property is set explicitly.
		/// </summary>
		public string? HostKeyFingerprint { get; set; }
	}

	/// <summary>
	/// Connection state reported by a router provider.
	/// </summary>
	public enum WanConnectionState
	{
		/// <summary>The provider could not determine the WAN state.</summary>
		Unknown = 0,

		/// <summary>The WAN connection is established.</summary>
		Connected = 1,

		/// <summary>The WAN connection is down or has no IPv4 address.</summary>
		Disconnected = 2
	}

	/// <summary>
	/// WAN status returned by a router provider.
	/// </summary>
	public sealed class WanStatus
	{
		/// <summary>Connection state.</summary>
		public WanConnectionState State { get; init; }

		/// <summary>
		/// Local WAN IPv4 address assigned to the configured interface. This is
		/// never the PPP peer address. <see langword="null"/> when unavailable.
		/// </summary>
		public IPAddress? LocalAddress { get; init; }

		/// <summary>Non-sensitive diagnostic detail.</summary>
		public string? Detail { get; init; }

		/// <summary>Router uptime reported by the provider, when available.</summary>
		public TimeSpan? Uptime { get; init; }

		public static WanStatus Connected(IPAddress address, string? detail = null, TimeSpan? uptime = null)
		{
			return new WanStatus
			{
				State = WanConnectionState.Connected, LocalAddress = address, Detail = detail, Uptime = uptime
			};
		}

		public static WanStatus Disconnected(string? detail = null, TimeSpan? uptime = null)
		{
			return new WanStatus { State = WanConnectionState.Disconnected, Detail = detail, Uptime = uptime };
		}

		public static WanStatus Unknown(string? detail = null, TimeSpan? uptime = null)
		{
			return new WanStatus { State = WanConnectionState.Unknown, Detail = detail, Uptime = uptime };
		}
	}
}
