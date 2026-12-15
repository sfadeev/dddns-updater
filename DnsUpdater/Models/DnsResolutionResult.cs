using System.Net;

namespace DnsUpdater.Models
{
	public enum DnsResolutionStatus
	{
		/// <summary>All successful resolvers returned the same non-empty address set.</summary>
		Agreed = 0,

		/// <summary>All successful resolvers returned no A records.</summary>
		NoAddresses = 1,

		/// <summary>Successful resolvers returned different address sets.</summary>
		Disagreement = 2,

		/// <summary>Every resolver failed.</summary>
		AllFailed = 3
	}

	public sealed record DnsResolverAnswer(string Resolver, IPAddress[]? Addresses, string? Error)
	{
		public bool Succeeded => Addresses != null;
	}

	public sealed class DnsResolutionResult
	{
		public required DnsResolutionStatus Status { get; init; }

		public IPAddress[] Addresses { get; init; } = [];

		public IReadOnlyList<DnsResolverAnswer> Answers { get; init; } = [];
	}
}
