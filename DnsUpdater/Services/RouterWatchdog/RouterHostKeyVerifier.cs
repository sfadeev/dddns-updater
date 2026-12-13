using System.Security.Cryptography;

namespace DnsUpdater.Services.RouterWatchdog
{
	/// <summary>
	/// Host key fingerprint helpers. Fingerprints use the OpenSSH SHA256 format
	/// (<c>SHA256:base64</c>). Comparisons are done on the normalized value so a
	/// fingerprint copied from <c>ssh-keygen -lf</c> can be used directly.
	/// </summary>
	public static class RouterHostKeyVerifier
	{
		public const string Prefix = "SHA256:";

		public static string ComputeFingerprint(byte[] hostKey)
		{
			ArgumentNullException.ThrowIfNull(hostKey);

			return Prefix + Convert.ToBase64String(SHA256.HashData(hostKey)).TrimEnd('=');
		}

		public static string Format(string fingerprint)
		{
			return Prefix + Normalize(fingerprint);
		}

		public static string Normalize(string? fingerprint)
		{
			var value = (fingerprint ?? string.Empty).Trim();

			if (value.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
			{
				value = value[Prefix.Length..];
			}

			return value.TrimEnd('=');
		}

		public static bool Matches(string? expected, string? actual)
		{
			var normalizedExpected = Normalize(expected);
			var normalizedActual = Normalize(actual);

			return normalizedExpected.Length > 0
			       && string.Equals(normalizedExpected, normalizedActual, StringComparison.Ordinal);
		}

		public static bool IsValidFingerprint(string? fingerprint)
		{
			var normalized = Normalize(fingerprint);

			if (normalized.Length == 0)
			{
				return false;
			}

			try
			{
				var padding = (4 - normalized.Length % 4) % 4;
				var bytes = Convert.FromBase64String(normalized + new string('=', padding));

				return bytes.Length == SHA256.HashSizeInBytes;
			}
			catch (FormatException)
			{
				return false;
			}
		}
	}
}
