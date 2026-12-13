using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using DnsUpdater.Models;

namespace DnsUpdater.Services.RouterWatchdog
{
	/// <summary>
	/// Parses the verified Iskratel RT-GM-3 WAN monitoring commands. The parser
	/// deliberately extracts the local address after <c>inet</c>, not the PPP peer
	/// address, and never treats <c>scope global</c> as proof of public
	/// reachability.
	/// </summary>
	public sealed record IskratelCompositeStatus(
		string? WanOutput,
		int? WanExitCode,
		string? PppOutput,
		int? PppExitCode,
		string? UptimeOutput,
		int? UptimeExitCode);

	public static class IskratelWanStatusParser
	{
		public const string WanMarker = "__DDDNS_WAN__";
		public const string WanExitMarker = "__DDDNS_WAN_EXIT__";
		public const string PppMarker = "__DDDNS_PPP__";
		public const string PppExitMarker = "__DDDNS_PPP_EXIT__";
		public const string UptimeMarker = "__DDDNS_UPTIME__";
		public const string UptimeExitMarker = "__DDDNS_UPTIME_EXIT__";

		private static readonly Regex InetRegex = new(
			@"(?:^|\s)inet\s+(?<address>\d{1,3}(?:\.\d{1,3}){3})(?:/\d+)?(?:\s+peer\s+(?<peer>\d{1,3}(?:\.\d{1,3}){3})(?:/\d+)?)?",
			RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

		private static readonly Regex WanInterfaceRegex = new(
			@"^ppp\d+\.(?<unit>\d+)$",
			RegexOptions.Compiled | RegexOptions.CultureInvariant);

		/// <summary>
		/// Splits the single composite SSH command output into the WAN, PPP status
		/// and uptime sections, including each command's exit code.
		/// </summary>
		public static IskratelCompositeStatus ParseComposite(string? output)
		{
			var sections = new Dictionary<string, StringBuilder>(StringComparer.Ordinal);
			string? currentSection = null;
			int? wanExitCode = null;
			int? pppExitCode = null;
			int? uptimeExitCode = null;

			foreach (var rawLine in (output ?? string.Empty).Split('\n'))
			{
				var line = rawLine.TrimEnd('\r');

				if (TryReadExitCode(line, WanExitMarker, out var wanExit))
				{
					wanExitCode = wanExit;
					currentSection = null;
					continue;
				}

				if (TryReadExitCode(line, PppExitMarker, out var pppExit))
				{
					pppExitCode = pppExit;
					currentSection = null;
					continue;
				}

				if (TryReadExitCode(line, UptimeExitMarker, out var uptimeExit))
				{
					uptimeExitCode = uptimeExit;
					currentSection = null;
					continue;
				}

				if (line == WanMarker || line == PppMarker || line == UptimeMarker)
				{
					currentSection = line;
					sections.TryAdd(line, new StringBuilder());
					continue;
				}

				if (currentSection != null)
				{
					sections[currentSection].AppendLine(line);
				}
			}

			return new IskratelCompositeStatus(
				ReadSection(sections, WanMarker),
				wanExitCode,
				ReadSection(sections, PppMarker),
				pppExitCode,
				ReadSection(sections, UptimeMarker),
				uptimeExitCode);
		}

		private static bool TryReadExitCode(string line, string marker, out int? exitCode)
		{
			exitCode = null;

			if (line.StartsWith(marker, StringComparison.Ordinal) == false)
			{
				return false;
			}

			if (int.TryParse(line.AsSpan(marker.Length), NumberStyles.Integer, CultureInfo.InvariantCulture,
				    out var value))
			{
				exitCode = value;
			}

			return true;
		}

		private static string? ReadSection(IReadOnlyDictionary<string, StringBuilder> sections, string marker)
		{
			return sections.TryGetValue(marker, out var section) ? section.ToString() : null;
		}

		/// <summary>
		/// Extracts the local IPv4 address from <c>ip -4 addr show dev &lt;if&gt;</c>
		/// output. The peer address is ignored.
		/// </summary>
		public static (IPAddress? Address, string? Detail) ParseLocalAddress(string? output)
		{
			if (string.IsNullOrWhiteSpace(output))
			{
				return (null, "The interface command returned no output.");
			}

			var match = InetRegex.Match(output);

			if (match.Success == false)
			{
				return (null, "No IPv4 address line was found.");
			}

			if (IPAddress.TryParse(match.Groups["address"].Value, out var address) == false
			    || address.AddressFamily != AddressFamily.InterNetwork)
			{
				return (null, "The interface command returned a malformed IPv4 address.");
			}

			return (address, null);
		}

		/// <summary>
		/// Interprets the first line of <c>/var/run/ppp-&lt;unit&gt;.status</c>.
		/// Unknown values are reported as <see cref="WanConnectionState.Unknown"/>.
		/// </summary>
		public static WanConnectionState ParsePppStatus(string? output)
		{
			if (string.IsNullOrWhiteSpace(output))
			{
				return WanConnectionState.Unknown;
			}

			var firstLine = output
				.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
				.FirstOrDefault();

			var status = firstLine?.Trim().ToLowerInvariant();

			return status switch
			{
				"connected" => WanConnectionState.Connected,
				"disconnected" or "not connected" or "down" or "stopped" => WanConnectionState.Disconnected,
				_ => WanConnectionState.Unknown
			};
		}

		/// <summary>
		/// Parses the first value of <c>/proc/uptime</c> (seconds since boot).
		/// Missing or malformed output yields <see langword="null"/>.
		/// </summary>
		public static TimeSpan? ParseUptime(string? output)
		{
			if (string.IsNullOrWhiteSpace(output))
			{
				return null;
			}

			var firstValue = output
				.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
				.FirstOrDefault();

			if (double.TryParse(firstValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
			    && double.IsFinite(seconds)
			    && seconds >= 0
			    && seconds <= TimeSpan.MaxValue.TotalSeconds)
			{
				return TimeSpan.FromSeconds(seconds);
			}

			return null;
		}

		/// <summary>
		/// Maps the configured WAN interface to the firmware-specific PPP status
		/// file. The unit is taken from the same interface name, so the provider
		/// never silently reads the status of an unrelated PPP connection.
		/// Returns <see langword="null"/> when the interface name does not follow the
		/// verified <c>pppX.Y</c> convention.
		/// </summary>
		public static string? GetPppStatusFilePath(string wanInterface)
		{
			var match = WanInterfaceRegex.Match(wanInterface);

			return match.Success
				? $"/var/run/ppp-{match.Groups["unit"].Value}.status"
				: null;
		}
	}
}
