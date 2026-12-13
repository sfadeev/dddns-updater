using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using DnsUpdater.Models;

namespace DnsUpdater.Services.RouterWatchdog
{
	/// <summary>
	/// Keenetic provider using the RCI API over HTTPS with token authentication.
	/// Monitoring reads only the configured WAN interface and the optional router
	/// uptime. Reconnection disables and enables that interface; it never saves the
	/// configuration and never reboots the router.
	/// </summary>
	public class KeeneticRouterProvider(RouterConnectionSettings settings, IKeeneticRciClient rciClient,
		ILogger<KeeneticRouterProvider> logger) : IRouterProvider
	{
		public const string RciPath = "/rci/";

		public const string SystemPath = "/rci/show/system";

		private WanSessionBaseline? _reconnectBaseline;

		/// <summary>Resolved settings, including provider defaults. Useful for diagnostics and tests.</summary>
		public RouterConnectionSettings ConnectionSettings => settings;

		/// <summary>Interface query path for a WAN interface, URL-encoded as a query value.</summary>
		public static string GetInterfacePath(string wanInterface)
		{
			return "/rci/show/interface?name=" + Uri.EscapeDataString(wanInterface);
		}

		/// <summary>Batch that disables and then enables the configured WAN interface.</summary>
		public static string BuildReconnectBatch(string wanInterface)
		{
			return JsonSerializer.Serialize(new[]
			{
				new { @interface = new { up = false, name = wanInterface } },
				new { @interface = new { up = true, name = wanInterface } }
			});
		}

		/// <summary>Bounded recovery command that only enables the WAN interface.</summary>
		public static string BuildEnableOnlyBatch(string wanInterface)
		{
			return JsonSerializer.Serialize(new[]
			{
				new { @interface = new { up = true, name = wanInterface } }
			});
		}

		public WanSessionBaseline? GetReconnectBaseline()
		{
			return _reconnectBaseline;
		}

		public async Task<Result<WanStatus>> GetWanStatusAsync(CancellationToken cancellationToken)
		{
			var interfaceResult = await rciClient.SendAsync(HttpMethod.Get,
				GetInterfacePath(settings.WanInterface), null, cancellationToken);

			if (interfaceResult.Success == false)
			{
				return Result.CreateErrorResult<WanStatus>(Sanitize(interfaceResult.Error));
			}

			var parsed = ParseInterfaceStatus(interfaceResult.Content);

			if (parsed.Success == false)
			{
				return Result.CreateErrorResult<WanStatus>(Sanitize(parsed.Error));
			}

			var status = parsed.Data!;
			var routerUptime = await ReadRouterUptimeAsync(cancellationToken);

			return Result.CreateSuccessResult(new WanStatus
			{
				State = status.State,
				LocalAddress = status.LocalAddress,
				Detail = status.Detail,
				Uptime = routerUptime,
				SessionId = status.SessionId,
				ConnectionUptime = status.ConnectionUptime
			});
		}

		public async Task<Result> ReconnectWanAsync(CancellationToken cancellationToken)
		{
			_reconnectBaseline = null;

			await CaptureReconnectBaselineAsync(cancellationToken);

			KeeneticRciResult batchResult;

			try
			{
				batchResult = await rciClient.SendAsync(HttpMethod.Post, RciPath,
					BuildReconnectBatch(settings.WanInterface), cancellationToken);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				// The caller's recovery budget may expire after the commands reached
				// the router. Cleanup must not depend on that expired budget, so it
				// uses its own bounded request timeout.
				return await RecoverEnableOnlyAsync(
					$"{RouterCommunicationErrors.ReconnectOutcomeUncertain}: " +
					"the reconnection request was cancelled before it could be confirmed.",
					knownDisabled: false);
			}

			if (batchResult.Success == false)
			{
				if (batchResult.OutcomeKnown)
				{
					// The router rejected the request, so nothing was executed.
					return Result.CreateErrorResult(Sanitize(batchResult.Error));
				}

				return await RecoverEnableOnlyAsync(
					$"The WAN reconnection outcome is unresolved: {Sanitize(batchResult.Error)}",
					knownDisabled: false);
			}

			var acknowledgement = ParseReconnectAcknowledgement(batchResult.Content);

			if (acknowledgement.Parsed == false)
			{
				// The command may have executed even though the response cannot be
				// read. Run the bounded enable-only recovery so the interface is not
				// left disabled, then let the watchdog verify the new session.
				return await RecoverEnableOnlyAsync(
					"The router returned an unreadable WAN reconnection acknowledgement.",
					knownDisabled: false);
			}

			if (acknowledgement.Enabled)
			{
				// The interface ends up enabled; the watchdog verifies a new session.
				return Result.CreateSuccessResult();
			}

			return acknowledgement.Disabled
				? await RecoverEnableOnlyAsync(
					"The router acknowledged disabling the WAN interface but did not confirm re-enabling it.",
					knownDisabled: true)
				: await RecoverEnableOnlyAsync(
					"The router did not acknowledge the WAN reconnection commands.",
					knownDisabled: false);
		}

		/// <summary>
		/// Parses a named interface status response. Fields required to establish a
		/// connection are mandatory; missing, malformed or contradictory values are
		/// reported as <see cref="WanConnectionState.Unknown"/> so they can never be
		/// mistaken for a confirmed public WAN connection.
		/// </summary>
		public static Result<WanStatus> ParseInterfaceStatus(string? json)
		{
			if (string.IsNullOrWhiteSpace(json))
			{
				return Result.CreateErrorResult<WanStatus>("The router returned an empty WAN status response.");
			}

			JsonDocument document;

			try
			{
				document = JsonDocument.Parse(json);
			}
			catch (JsonException)
			{
				return Result.CreateErrorResult<WanStatus>("The router returned a malformed WAN status response.");
			}

			using (document)
			{
				var root = document.RootElement;

				if (root.ValueKind != JsonValueKind.Object)
				{
					return Result.CreateErrorResult<WanStatus>(
						"The router returned an unexpected WAN status response.");
				}

				var connected = ReadString(root, "connected");
				var link = ReadString(root, "link");
				var state = ReadString(root, "state");

				if (connected == null || link == null || state == null)
				{
					return Result.CreateSuccessResult(WanStatus.Unknown(
						"The router WAN status response is missing required fields."));
				}

				var isConnected = string.Equals(connected, "yes", StringComparison.OrdinalIgnoreCase);
				var isDisconnected = string.Equals(connected, "no", StringComparison.OrdinalIgnoreCase);
				var linkUp = string.Equals(link, "up", StringComparison.OrdinalIgnoreCase);
				var stateUp = string.Equals(state, "up", StringComparison.OrdinalIgnoreCase);

				if (isConnected == false && isDisconnected == false)
				{
					return Result.CreateSuccessResult(WanStatus.Unknown(
						"The router reported an unrecognized WAN connection state."));
				}

				if (isConnected)
				{
					if (linkUp == false || stateUp == false)
					{
						return Result.CreateSuccessResult(WanStatus.Unknown(
							"The router reported contradictory WAN state."));
					}

					if (TryReadIPv4(root, "address", out var address) == false)
					{
						return Result.CreateSuccessResult(WanStatus.Unknown(
							"The router reports a connected WAN without a valid IPv4 address."));
					}

					return Result.CreateSuccessResult(new WanStatus
					{
						State = WanConnectionState.Connected,
						LocalAddress = address,
						SessionId = ReadScalar(root, "session-id"),
						ConnectionUptime = ReadSeconds(root, "uptime")
					});
				}

				if (linkUp || stateUp)
				{
					return Result.CreateSuccessResult(WanStatus.Unknown(
						"The router reported contradictory WAN state."));
				}

				return Result.CreateSuccessResult(WanStatus.Disconnected(
					"The router reports that the WAN interface is not connected."));
			}
		}

		/// <summary>
		/// Reads which commands the router acknowledged. The batch response mirrors
		/// the request order: disabling first, enabling second. Acknowledgement is
		/// not proof of WAN recovery; the watchdog verifies the resulting session.
		/// </summary>
		public static ReconnectAcknowledgement ParseReconnectAcknowledgement(string? json)
		{
			return TryReadAcknowledgements(json, out var disabled, out var enabled)
				? new ReconnectAcknowledgement(disabled, enabled, true)
				: new ReconnectAcknowledgement(false, false, false);
		}

		/// <summary>
		/// Reads whether a single enable-only recovery command was acknowledged.
		/// </summary>
		public static bool IsEnableAcknowledged(string? json)
		{
			if (string.IsNullOrWhiteSpace(json))
			{
				return false;
			}

			try
			{
				using var document = JsonDocument.Parse(json);

				if (document.RootElement.ValueKind != JsonValueKind.Array)
				{
					return false;
				}

				var entries = document.RootElement.EnumerateArray().ToArray();

				return entries.Length == 1 && IsAcknowledged(entries[0], "interface is up");
			}
			catch (JsonException)
			{
				return false;
			}
		}

		private static bool TryReadAcknowledgements(string? json, out bool disabled, out bool enabled)
		{
			disabled = false;
			enabled = false;

			if (string.IsNullOrWhiteSpace(json))
			{
				return false;
			}

			try
			{
				using var document = JsonDocument.Parse(json);

				if (document.RootElement.ValueKind != JsonValueKind.Array)
				{
					return false;
				}

				var entries = document.RootElement.EnumerateArray().ToArray();

				disabled = entries.Length > 0 && IsAcknowledged(entries[0], "interface is down");
				enabled = entries.Length > 1 && IsAcknowledged(entries[1], "interface is up");

				return true;
			}
			catch (JsonException)
			{
				return false;
			}
		}

		private static bool IsAcknowledged(JsonElement entry, string expectedMessage)
		{
			if (entry.ValueKind != JsonValueKind.Object
			    || entry.TryGetProperty("interface", out var @interface) == false
			    || @interface.ValueKind != JsonValueKind.Object
			    || @interface.TryGetProperty("up", out var up) == false
			    || up.ValueKind != JsonValueKind.Object
			    || up.TryGetProperty("status", out var statuses) == false
			    || statuses.ValueKind != JsonValueKind.Array)
			{
				return false;
			}

			foreach (var status in statuses.EnumerateArray())
			{
				if (status.ValueKind != JsonValueKind.Object)
				{
					continue;
				}

				var statusKind = ReadString(status, "status");

				if (statusKind != null && string.Equals(statusKind, "error", StringComparison.OrdinalIgnoreCase))
				{
					return false;
				}

				var message = ReadString(status, "message");

				if (message != null && message.Contains(expectedMessage, StringComparison.OrdinalIgnoreCase))
				{
					return true;
				}
			}

			return false;
		}

		private async Task CaptureReconnectBaselineAsync(CancellationToken cancellationToken)
		{
			KeeneticRciResult baselineResult;

			try
			{
				baselineResult = await rciClient.SendAsync(HttpMethod.Get,
					GetInterfacePath(settings.WanInterface), null, cancellationToken);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				logger.LogDebug("Failed to capture the WAN session baseline: {Error}", Sanitize(ex.Message));

				return;
			}

			if (baselineResult.Success == false)
			{
				logger.LogDebug("Failed to capture the WAN session baseline: {Error}",
					Sanitize(baselineResult.Error));

				return;
			}

			var parsed = ParseInterfaceStatus(baselineResult.Content);

			if (parsed.Success == false
			    || parsed.Data is not { State: WanConnectionState.Connected } status)
			{
				return;
			}

			_reconnectBaseline = new WanSessionBaseline(status.SessionId, status.ConnectionUptime);
		}

		private async Task<Result> RecoverEnableOnlyAsync(string reason, bool knownDisabled)
		{
			KeeneticRciResult recoveryResult;

			try
			{
				// Cleanup is bounded by the client's per-request timeout and must not
				// inherit the caller's recovery budget, which may already be expiring.
				recoveryResult = await rciClient.SendAsync(HttpMethod.Post, RciPath,
					BuildEnableOnlyBatch(settings.WanInterface), CancellationToken.None);
			}
			catch (Exception ex)
			{
				recoveryResult = KeeneticRciResult.TransportFailure(ex.Message);
			}

			if (recoveryResult.Success)
			{
				var parsed = ParseReconnectAcknowledgement(recoveryResult.Content).Parsed;

				if (parsed == false || IsEnableAcknowledged(recoveryResult.Content))
				{
					logger.LogWarning(
						"The WAN reconnection was only partially confirmed; the interface was re-enabled and " +
						"recovery verification continues. {Reason}", Sanitize(reason));

					return Result.CreateSuccessResult();
				}
			}

			var detail = knownDisabled
				? "The WAN interface was disabled and could not be re-enabled."
				: "The WAN interface may have been left disabled.";

			logger.LogError("The WAN reconnection failed: {Reason} {Detail}", Sanitize(reason), detail);

			return Result.CreateErrorResult(
				$"{RouterCommunicationErrors.ReconnectOutcomeUncertain}. {Sanitize(reason)} {detail} " +
				Sanitize(recoveryResult.Success
					? "The router did not confirm the enable command."
					: recoveryResult.Error));
		}

		private async Task<TimeSpan?> ReadRouterUptimeAsync(CancellationToken cancellationToken)
		{
			KeeneticRciResult result;

			try
			{
				result = await rciClient.SendAsync(HttpMethod.Get, SystemPath, null, cancellationToken);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				logger.LogDebug("Router uptime is unavailable: {Error}", Sanitize(ex.Message));

				return null;
			}

			if (result.Success == false)
			{
				logger.LogDebug("Router uptime is unavailable: {Error}", Sanitize(result.Error));

				return null;
			}

			return ParseUptime(result.Content);
		}

		/// <summary>
		/// Parses router uptime from <c>/rci/show/system</c>. Uptime is optional
		/// diagnostic information; malformed values are ignored.
		/// </summary>
		public static TimeSpan? ParseUptime(string? json)
		{
			if (string.IsNullOrWhiteSpace(json))
			{
				return null;
			}

			try
			{
				using var document = JsonDocument.Parse(json);

				return document.RootElement.ValueKind == JsonValueKind.Object
					? ReadSeconds(document.RootElement, "uptime")
					: null;
			}
			catch (JsonException)
			{
				return null;
			}
		}

		private static string? ReadString(JsonElement element, string name)
		{
			if (element.TryGetProperty(name, out var value) == false || value.ValueKind != JsonValueKind.String)
			{
				return null;
			}

			var text = value.GetString();

			return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
		}

		private static string? ReadScalar(JsonElement element, string name)
		{
			if (element.TryGetProperty(name, out var value) == false)
			{
				return null;
			}

			return value.ValueKind switch
			{
				JsonValueKind.Number => value.GetRawText(),
				JsonValueKind.String => string.IsNullOrWhiteSpace(value.GetString()) ? null : value.GetString()!.Trim(),
				_ => null
			};
		}

		private static TimeSpan? ReadSeconds(JsonElement element, string name)
		{
			if (element.TryGetProperty(name, out var value) == false)
			{
				return null;
			}

			double seconds;

			switch (value.ValueKind)
			{
				case JsonValueKind.Number when value.TryGetDouble(out var number):
					seconds = number;

					break;

				case JsonValueKind.String when double.TryParse(value.GetString(), NumberStyles.Float,
					                                  CultureInfo.InvariantCulture, out var parsed):
					seconds = parsed;

					break;

				default:
					return null;
			}

			if (double.IsFinite(seconds) == false || seconds < 0
			    || seconds > TimeSpan.MaxValue.TotalSeconds)
			{
				return null;
			}

			return TimeSpan.FromSeconds(seconds);
		}

		private static bool TryReadIPv4(JsonElement element, string name, [NotNullWhen(true)] out IPAddress? address)
		{
			address = null;

			if (element.TryGetProperty(name, out var value) == false || value.ValueKind != JsonValueKind.String)
			{
				return false;
			}

			if (IPAddress.TryParse(value.GetString(), out var parsed) == false
			    || parsed.AddressFamily != AddressFamily.InterNetwork)
			{
				return false;
			}

			address = parsed;

			return true;
		}

		private string Sanitize(string? value)
		{
			return ExceptionUtils.Redact(value, settings.ApiToken);
		}

		public sealed record ReconnectAcknowledgement(bool Disabled, bool Enabled, bool Parsed);
	}
}
