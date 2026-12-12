using System.Net;
using DnsClient;

namespace DnsUpdater.Services
{
	public class DnsClientIpResolver(ILogger<DnsClientIpResolver> logger) : IIpResolver
	{
		private static readonly TimeSpan ResolverTimeout = TimeSpan.FromSeconds(5);

		/// <summary>
		/// Recursive resolvers cache answers independently. All resolvers that
		/// responded are compared and their answers are used only when they agree;
		/// a single successful answer is accepted as-is when the others failed.
		/// </summary>
		private static readonly IPAddress[] PublicResolvers =
		[
			IPAddress.Parse("1.1.1.1"),  // Cloudflare
			IPAddress.Parse("8.8.8.8"),  // Google
			IPAddress.Parse("77.88.8.8") // Yandex
		];

		private readonly LookupClient _client = new(new LookupClientOptions
		{
			UseCache = false,
			Timeout = ResolverTimeout,
			Retries = 1
		});
		
		public async Task<IPAddress[]> ResolveIpAddress(string hostNameOrAddress, CancellationToken cancellationToken)
		{
			var question = new DnsQuestion(hostNameOrAddress, QueryType.A);

			var queries = PublicResolvers
				.Select(resolver => Query(resolver.ToString(), new DnsQueryAndServerOptions(new NameServer(resolver)), question, cancellationToken))
				.Append(Query("system", new DnsQueryAndServerOptions(), question, cancellationToken));

			var results = await Task.WhenAll(queries);

			var consensus = DnsAddressConsensus.Select(results);

			if (consensus.AnySuccess == false)
			{
				throw new InvalidOperationException($"No resolver returned an answer for {hostNameOrAddress}.");
			}

			if (consensus.Addresses.Length == 0)
			{
				logger.LogDebug("Resolvers did not agree on A records for {Host}; the provider API will be consulted.", hostNameOrAddress);
			}
			else
			{
				logger.LogDebug("Resolvers agreed on A records for {Host}: {Addresses}.", hostNameOrAddress, consensus.Addresses);
			}

			return consensus.Addresses;
		}

		private async Task<IPAddress[]?> Query(string source, DnsQueryAndServerOptions options,
			DnsQuestion question, CancellationToken cancellationToken)
		{
			options.UseCache = false;
			options.ThrowDnsErrors = true;
			options.Timeout = ResolverTimeout;
			options.Retries = 1;

			try
			{
				var response = await _client.QueryAsync(question, options, cancellationToken);

				var addresses = response.Answers.ARecords()
					.Select(aRecord => aRecord.Address)
					.ToArray();

				logger.LogDebug("Resolver {Resolver} returned {Addresses} for {Host}.", source, addresses, question.QueryName);

				return addresses;
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				logger.LogDebug(ex, "Failed to resolve {Host} via {Resolver} resolver.", question.QueryName, source);

				return null;
			}
		}
	}
}
