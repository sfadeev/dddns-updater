using System.Net;

namespace DnsUpdater.Services
{
	internal static class DnsAddressConsensus
	{
		/// <summary>
		/// Returns addresses only when every successful resolver returned the same
		/// set. A disagreement (including one resolver returning no records) yields
		/// an empty set so the caller can ask the provider API instead of trusting
		/// a single stale cache.
		/// </summary>
		public static (bool AnySuccess, IPAddress[] Addresses) Select(IEnumerable<IPAddress[]?> answers)
		{
			var successful = answers
				.Where(x => x != null)
				.Select(x => x!
					.Distinct()
					.OrderBy(address => address.ToString(), StringComparer.Ordinal)
					.ToArray())
				.ToArray();

			if (successful.Length == 0)
			{
				return (false, []);
			}

			var first = successful[0];

			var allEqual = successful.All(x => x.SequenceEqual(first));

			return (true, allEqual ? first : []);
		}
	}
}
