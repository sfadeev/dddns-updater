using System.Net;
using DnsClient;
using DnsUpdater.Models;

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
		
		public async Task<DnsResolutionResult> ResolveIpAddress(string hostNameOrAddress, CancellationToken cancellationToken)
		{
			var question = new DnsQuestion(hostNameOrAddress, QueryType.A);

			var queries = PublicResolvers
				.Select(resolver => Query(resolver.ToString(), new DnsQueryAndServerOptions(new NameServer(resolver)), question, cancellationToken))
				.Append(Query("system", new DnsQueryAndServerOptions(), question, cancellationToken));

			var results = await Task.WhenAll(queries);

			return DnsAddressConsensus.Select(results);
		}

		private async Task<DnsResolverAnswer> Query(string source, DnsQueryAndServerOptions options,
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

				logger.LogDebug("Resolver {Resolver} returned {Addresses} for {Host}.",
					source, string.Join(", ", addresses), question.QueryName);

				return new DnsResolverAnswer(source, addresses, null);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				logger.LogDebug(ex, "Failed to resolve {Host} via {Resolver} resolver.", question.QueryName, source);

				return new DnsResolverAnswer(source, null,
					$"{ex.GetType().Name}: {ExceptionUtils.BuildMessage(ex).Trim()}");
			}
		}
	}
}
