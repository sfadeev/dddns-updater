using System.Net;
using DnsUpdater.Models;

namespace DnsUpdater.Services
{
	public interface IIpResolver
	{
		Task<DnsResolutionResult> ResolveIpAddress(string hostNameOrAddress, CancellationToken cancellationToken);
	}

	public class DefaultIpResolver : IIpResolver
	{
		public async Task<DnsResolutionResult> ResolveIpAddress(string hostNameOrAddress, CancellationToken cancellationToken)
		{
			try
			{
				var result = await Dns.GetHostAddressesAsync(hostNameOrAddress, cancellationToken);

				return DnsAddressConsensus.Select([new DnsResolverAnswer("system", result, null)]);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				return DnsAddressConsensus.Select([
					new DnsResolverAnswer("system", null,
						$"{ex.GetType().Name}: {ExceptionUtils.BuildMessage(ex).Trim()}")
				]);
			}
		}
	}
}
