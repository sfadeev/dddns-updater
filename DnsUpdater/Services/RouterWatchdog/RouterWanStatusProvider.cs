using System.Net;
using DnsUpdater.Models;
using Microsoft.Extensions.Options;

namespace DnsUpdater.Services.RouterWatchdog
{
	/// <summary>
	/// High-level WAN state used by the watchdog and by DNS update scheduling.
	/// </summary>
	public enum RouterWanState
	{
		/// <summary>No reliable WAN observation is available.</summary>
		Unknown = 0,

		/// <summary>The router reports a connected WAN with a globally reachable IPv4 address.</summary>
		ConnectedPublic = 1,

		/// <summary>The router reports a connected WAN with a nonpublic IPv4 address.</summary>
		ConnectedNonPublic = 2,

		/// <summary>The WAN connection is down or has no IPv4 address.</summary>
		Disconnected = 3,

		/// <summary>The router could not be reached or authentication failed.</summary>
		CommunicationFailure = 4,

		/// <summary>A reconnection operation is in progress.</summary>
		Reconnecting = 5
	}

	public sealed record RouterWanSnapshot(RouterWanState State, IPAddress? Address, DateTimeOffset ObservedAt,
		string? Detail, TimeSpan? RouterUptime = null, string? SessionId = null,
		TimeSpan? ConnectionUptime = null)
	{
		public bool IsPublic => State == RouterWanState.ConnectedPublic && Address != null;
	}

	/// <summary>
	/// Read-only view of the latest watchdog observation. The DNS job uses this
	/// instead of querying external IP providers when the watchdog is enabled.
	/// </summary>
	public interface IRouterWanStatusProvider
	{
		bool Enabled { get; }

		RouterWanSnapshot GetSnapshot();

		bool IsStale(RouterWanSnapshot snapshot);

		bool TryGetPublicAddress(out IPAddress? address);

		DateTimeOffset? LastSuccessfulCheck { get; }

		int FailedReconnectAttempts { get; }

		DateTimeOffset? CooldownUntil { get; }

		string? LastReconnectOutcome { get; }
	}

	/// <summary>
	/// Holds the latest WAN snapshot. DNS updates are suspended when the snapshot
	/// is nonpublic, unavailable, stale or a reconnection is in progress.
	/// </summary>
	public sealed class RouterWanStatusProvider(IOptions<RouterWatchdogOptions> options, IWatchdogClock clock)
		: IRouterWanStatusProvider
	{
		private readonly object _sync = new();

		private RouterWanSnapshot _snapshot = new(RouterWanState.Unknown, null, DateTimeOffset.MinValue,
			"The router watchdog has not completed a check yet.");

		private DateTimeOffset? _lastSuccessfulCheck;
		private int _failedReconnectAttempts;
		private DateTimeOffset? _cooldownUntil;
		private string? _lastReconnectOutcome;

		public bool Enabled => options.Value.Enabled;

		public DateTimeOffset? LastSuccessfulCheck
		{
			get
			{
				lock (_sync)
				{
					return _lastSuccessfulCheck;
				}
			}
		}

		public int FailedReconnectAttempts
		{
			get
			{
				lock (_sync)
				{
					return _failedReconnectAttempts;
				}
			}
		}

		public DateTimeOffset? CooldownUntil
		{
			get
			{
				lock (_sync)
				{
					return _cooldownUntil;
				}
			}
		}

		public string? LastReconnectOutcome
		{
			get
			{
				lock (_sync)
				{
					return _lastReconnectOutcome;
				}
			}
		}

		/// <summary>
		/// A snapshot is considered stale after three check intervals, with a
		/// one-minute floor. The value is derived from existing configuration and
		/// does not require another setting.
		/// </summary>
		public TimeSpan StaleAfter => TimeSpan.FromSeconds(Math.Max(options.Value.CheckIntervalSeconds * 3, 60));

		public RouterWanSnapshot GetSnapshot()
		{
			lock (_sync)
			{
				return _snapshot;
			}
		}

		public bool IsStale(RouterWanSnapshot snapshot)
		{
			return snapshot.ObservedAt == DateTimeOffset.MinValue
			       || clock.UtcNow - snapshot.ObservedAt > StaleAfter;
		}

		public bool TryGetPublicAddress(out IPAddress? address)
		{
			var snapshot = GetSnapshot();

			if (snapshot.IsPublic && IsStale(snapshot) == false)
			{
				address = snapshot.Address;

				return true;
			}

			address = null;

			return false;
		}

		public void Report(RouterWanState state, IPAddress? address, DateTimeOffset observedAt, string? detail = null,
			TimeSpan? routerUptime = null, string? sessionId = null, TimeSpan? connectionUptime = null)
		{
			lock (_sync)
			{
				_snapshot = new RouterWanSnapshot(state, address, observedAt, detail, routerUptime, sessionId,
					connectionUptime);
			}
		}

		public void ReportReconnectOutcome(string? outcome)
		{
			lock (_sync)
			{
				_lastReconnectOutcome = outcome;
			}
		}

		/// <summary>
		/// Records the time of the last successful router communication. Synthetic
		/// states such as <see cref="RouterWanState.Reconnecting"/> and
		/// <see cref="RouterWanState.CommunicationFailure"/> do not update this value.
		/// </summary>
		public void ReportSuccessfulCheck(DateTimeOffset observedAt)
		{
			lock (_sync)
			{
				_lastSuccessfulCheck = observedAt;
			}
		}

		/// <summary>
		/// Publishes the persisted policy counters for the web status section. This
		/// does not change DNS behavior; it only makes the current attempt and
		/// cooldown values visible without exposing the state file.
		/// </summary>
		public void ReportPolicy(int failedReconnectAttempts, DateTimeOffset? cooldownUntil)
		{
			lock (_sync)
			{
				_failedReconnectAttempts = failedReconnectAttempts;
				_cooldownUntil = cooldownUntil;
			}
		}
	}
}
