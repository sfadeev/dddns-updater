using System.Net;

namespace DnsUpdater.Models
{
	public static class Messages
	{
		public static string ServiceStarted(string? baseUrl)
		{
			return "Service started 👍\n" + baseUrl;
		}
		
		public static string ServiceStopped()
		{
			return "Service stopped 👎";
		}
		
		public static string PrivateIpWarning(IPAddress ip)
		{
			return $"Current IP {ip} is private, skipping update";
		}
		
		public static string CurrentIpError(string? error)
		{
			return $"Failed to get current ip address\n" +
			       $">{error}";
		}
		
		public static string SuccessUpdated(string provider, string domain, IPAddress ip)
		{
			return $"**{provider}** — domain {domain} DNS record A updated to {ip}";
		}
		
		public static string BackupCreated(string name, long size)
		{
			return $"Backup created  **{name}**, size **{size}** bytes.";
		}
		
		public static string BackupFailed(string error)
		{
			return $"Failed to backup configs\n" +
			       $">{error}";
		}
		
		public static string WarningNotUpdated(string provider, string domain, string? message)
		{
			return $"**{provider}** — domain {domain} DNS record A not updated \n" +
			       $">{message}";
		}
		
		public static string FailedProcess(string provider, string error)
		{
			return $"**{provider}** — failed to process \n" +
			       $">{error}";
		}
		
		public static string FailedUpdateDomain(string provider, string domain, string error)
		{
			return $"**{provider}** — failed to process domain {domain} \n" +
			       $">{error}";
		}

		public static string RouterNonPublicWanDetected(IPAddress ip)
		{
			return $"Router WAN IPv4 {ip} is not globally reachable — DNS updates suspended";
		}

		public static string RouterPublicWanObtained(IPAddress ip)
		{
			return $"Router reports public WAN IPv4 {ip} — DNS updates resumed";
		}

		public static string RouterWanUnavailable(string? detail)
		{
			return "Router WAN IPv4 is unavailable — DNS updates suspended" +
			       (string.IsNullOrWhiteSpace(detail) ? string.Empty : $"\n>{detail}");
		}

		public static string RouterCommunicationFailed(string host, string? error)
		{
			return $"Failed to communicate with router {host} — DNS updates suspended" +
			       (string.IsNullOrWhiteSpace(error) ? string.Empty : $"\n>{error}");
		}

		public static string RouterCommunicationRestored(string host)
		{
			return $"Router {host} is reachable again.";
		}

		public static string RouterHostKeyVerificationFailed(string host, string? detail)
		{
			return $"Router {host} SSH host key verification failed — the trusted key was not replaced." +
			       (string.IsNullOrWhiteSpace(detail) ? string.Empty : $"\n>{detail}");
		}

		public static string RouterReconnectInitiated(string host)
		{
			return $"Router {host} WAN reconnection initiated.";
		}

		public static string RouterReconnectSucceeded(IPAddress ip)
		{
			return $"Router WAN reconnection succeeded — public IPv4 {ip} obtained.";
		}

		public static string RouterReconnectFailed(string? reason)
		{
			return "Router WAN reconnection did not restore a public IPv4 address." +
			       (string.IsNullOrWhiteSpace(reason) ? string.Empty : $"\n>{reason}");
		}

		public static string RouterReconnectLimitReached(int attempts)
		{
			return $"Router WAN reconnection attempt limit reached ({attempts}).";
		}

		public static string RouterReconnectCooldownStarted(DateTimeOffset until)
		{
			return $"Router WAN reconnection cooldown started until {until:u}.";
		}

		public static string RouterReconnectCooldownCompleted()
		{
			return "Router WAN reconnection cooldown completed; monitoring continues.";
		}
	}
}