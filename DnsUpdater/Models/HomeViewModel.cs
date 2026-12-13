using DnsUpdater.Services;

namespace DnsUpdater.Models
{
	/// <summary>
	/// View model for the existing updates history page with the optional router
	/// watchdog status section.
	/// </summary>
	public class HomeViewModel
	{
		public required DbUpdates Updates { get; init; }

		public required RouterWatchdogViewModel RouterWatchdog { get; init; }
	}

	/// <summary>
	/// Read-only router watchdog state shown in the web UI. It intentionally
	/// contains no credentials or editable configuration.
	/// </summary>
	public class RouterWatchdogViewModel
	{
		public required bool Enabled { get; init; }

		public required bool ReconnectEnabled { get; init; }

		public string? RouterType { get; init; }

		public required string WanAddress { get; init; }

		public required string WanClassification { get; init; }

		public required string ReconnectStatus { get; init; }

		public required int FailedReconnectAttempts { get; init; }

		public required int MaxReconnectAttempts { get; init; }

		public DateTimeOffset? LastSuccessfulCheck { get; init; }

		public required string RouterUptime { get; init; }

		public DateTimeOffset? ReconnectStartedAt { get; init; }

		public string? LastReconnectOutcome { get; init; }

		public required bool CanReconnect { get; init; }
	}
}
