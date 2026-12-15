using System.Net;
using DnsUpdater.Models;

namespace DnsUpdater.Services
{
	public static class DnsAddressConsensus
	{
		/// <summary>
		/// Classifies resolver answers without changing the consensus rule:
		/// successful answers must match exactly, failures are ignored, and a
		/// single successful answer is accepted. The raw per-resolver answers are
		/// preserved so callers can report why a decision was made.
		/// </summary>
		public static DnsResolutionResult Select(IEnumerable<DnsResolverAnswer> answers)
		{
			var allAnswers = answers.ToArray();

			var successful = allAnswers
				.Where(answer => answer.Succeeded)
				.ToArray();

			if (successful.Length == 0)
			{
				return new DnsResolutionResult
				{
					Status = DnsResolutionStatus.AllFailed,
					Answers = allAnswers
				};
			}

			var sets = successful
				.Select(answer => answer.Addresses!
					.Distinct()
					.OrderBy(address => address.ToString(), StringComparer.Ordinal)
					.ToArray())
				.ToArray();

			if (sets.All(set => set.Length == 0))
			{
				return new DnsResolutionResult
				{
					Status = DnsResolutionStatus.NoAddresses,
					Answers = allAnswers
				};
			}

			var first = sets[0];

			var allEqual = sets.All(set => set.SequenceEqual(first));

			return new DnsResolutionResult
			{
				Status = allEqual ? DnsResolutionStatus.Agreed : DnsResolutionStatus.Disagreement,
				Addresses = allEqual ? first : [],
				Answers = allAnswers
			};
		}
	}
}
