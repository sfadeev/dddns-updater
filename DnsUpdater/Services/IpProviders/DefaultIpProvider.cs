using System.Net;
using DnsUpdater.Models;

namespace DnsUpdater.Services.IpProviders
{
	public class DefaultIpProvider(
		ILogger<DefaultIpProvider> logger,
		KeyedServiceProvider<IIpProvider> keyedIpServiceProvider,
		KeyedServiceKeyProvider<string, IIpProvider> ipProviderKeyProvider) : IIpProvider
	{
		private static readonly TimeSpan ProviderTimeout = TimeSpan.FromSeconds(15);

		public async Task<Result<IPAddress>> GetCurrentIpAddress(CancellationToken cancellationToken)
		{
			var keys = ipProviderKeyProvider.Keys.Distinct().ToArray();

			if (keys.Length == 0)
			{
				return Result.CreateErrorResult<IPAddress>("No IP providers found. Please check service registration.");
			}

			var results = await Task.WhenAll(keys.Select(key => GetIpAddress(key, cancellationToken)));

			var successful = results
				.Where(x => x.Address != null)
				.ToArray();

			var errors = results
				.Where(x => x.Address == null)
				.Select(x => $"{x.Key} - {x.Error}")
				.ToList();

			if (successful.Length == 0)
			{
				errors.Add($"Cannot get current ip address from {keys.Length} providers.");

				return Result.CreateErrorResult<IPAddress>(string.Join('\n', errors));
			}

			var votes = successful
				.GroupBy(x => x.Address!)
				.Select(group => new
				{
					Address = group.Key,
					Count = group.Count(),
					Providers = group.Select(x => x.Key).ToArray()
				})
				.OrderByDescending(x => x.Count)
				.ToArray();

			var winner = votes[0];

			// Require a strict majority of the successful answers. Otherwise a
			// single provider with a wrong address could make us publish it.
			if (winner.Count * 2 <= successful.Length)
			{
				var details = string.Join(", ",
					votes.Select(x => $"{x.Address} ({string.Join(", ", x.Providers)})"));

				errors.Add($"IP providers disagree, no consensus: {details}.");

				return Result.CreateErrorResult<IPAddress>(string.Join('\n', errors));
			}

			if (successful.Length == 1)
			{
				logger.LogWarning("Only one IP provider returned an address, consensus is not possible.");
			}

			logger.LogInformation(
				"Current IP address {Ip} from provider(s) {Providers} ({Votes}/{Total} providers agreed).",
				winner.Address, string.Join(", ", winner.Providers), winner.Count, successful.Length);

			return Result.CreateSuccessResult(winner.Address);
		}

		private async Task<(string Key, IPAddress? Address, string? Error)> GetIpAddress(
			string key, CancellationToken cancellationToken)
		{
			using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			timeout.CancelAfter(ProviderTimeout);

			try
			{
				var ipProvider = keyedIpServiceProvider.GetRequiredKeyedService(key);

				var currentIpAddress = await ipProvider.GetCurrentIpAddress(timeout.Token);

				return currentIpAddress.Success && currentIpAddress.Data != null
					? (key, currentIpAddress.Data, null)
					: (key, null, currentIpAddress.Error ?? "Unknown error");
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (OperationCanceledException)
			{
				logger.LogWarning("Provider {Provider} did not respond within {Timeout} and was skipped.",
					key, ProviderTimeout);

				return (key, null, $"Timed out after {ProviderTimeout.TotalSeconds:0} seconds");
			}
			catch (Exception ex)
			{
				logger.LogError(ex, "Failed to get current ip address from {Provider} provider.", key);

				return (key, null, ex.Message);
			}
		}
	}
}
