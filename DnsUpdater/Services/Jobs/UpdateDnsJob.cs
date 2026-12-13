using System.Net;
using DnsUpdater.Models;
using DnsUpdater.Services.RouterWatchdog;
using Quartz;

namespace DnsUpdater.Services.Jobs
{
	public class DnsProviderSettings
	{
		public required string Provider { get; init; }
	
		public string? Username { get; init; }
	
		public string? Password { get; init; }
	
		public string? ClientId { get; init; }
	
		public string? ClientSecret { get; init; }
	
		public string[]? Domains { get; init; }

		public IConfigurationSection? ConfigurationSection { get; set; }
	}

	[DisallowConcurrentExecution]
	public class UpdateDnsJob(ILogger<UpdateDnsJob> logger, IConfiguration configuration,
		IIpResolver ipResolver, IIpProvider ipProvider, KeyedServiceProvider<IDnsProvider> keyedDnsServiceProvider,
		IHealthcheckService healthcheckService, IMessageSender messageSender, IUpdateStorage storage,
		IRouterWanStatusProvider routerWanStatusProvider, RouterWanWriteCoordinator dnsWriteCoordinator) : IJob
	{
		public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken = default)
		{
			await ExecuteAsync(cancellationToken);
		}

		public async Task ExecuteAsync(CancellationToken cancellationToken)
		{
			await healthcheckService.Success(cancellationToken);

			var dnsSettings = ReadDnsSettings();

			IPAddress currentIpAddress;

			if (routerWanStatusProvider.Enabled)
			{
				var snapshot = routerWanStatusProvider.GetSnapshot();

				if (routerWanStatusProvider.IsStale(snapshot))
				{
					logger.LogInformation("DNS update suspended because the router WAN status is stale.");

					return;
				}

				if (snapshot.IsPublic == false || snapshot.Address == null)
				{
					logger.LogInformation(
						"DNS update suspended because the router WAN IPv4 address is not a confirmed public address " +
						"(state: {State}, detail: {Detail}).",
						snapshot.State, snapshot.Detail);

					return;
				}

				// The router WAN address is the sole authoritative source while the
				// watchdog is enabled. External IP providers are deliberately not
				// queried, and there is no fallback when router monitoring fails.
				currentIpAddress = snapshot.Address;
			}
			else
			{
				var currentIpAddressResult = await ipProvider.GetCurrentIpAddress(cancellationToken);

				if (currentIpAddressResult.Success == false)
				{
					await messageSender.Send(Messages.CurrentIpError(currentIpAddressResult.Error), MessageType.Failure, cancellationToken);

					return;
				}

				currentIpAddress = currentIpAddressResult.Data!;

				if (currentIpAddress.IsNotGloballyReachableV4())
				{
					await messageSender.Send(Messages.PrivateIpWarning(currentIpAddress), MessageType.Warning, cancellationToken);

					return;
				}
			}

			var tasks = dnsSettings
				// ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
				.Where(x => x.Provider != null && x.Domains?.Length > 0)
				.Select(x => Process(currentIpAddress, x, cancellationToken));
				
			await Task.WhenAll(tasks);
		}

		private async Task Process(IPAddress currentIpAddress, DnsProviderSettings settings, CancellationToken cancellationToken)
		{
			logger.LogDebug("Processing provider {provider} for domain(s) {domains}", settings.Provider, settings.Domains);

			try
			{
				var provider = keyedDnsServiceProvider.GetRequiredKeyedService(settings.Provider);
				
				foreach (var domain in settings.Domains!)
				{
					try
					{
						var ips = await ResolveIpAddress(domain, cancellationToken);
							
						if (ips.Contains(currentIpAddress))
						{
							logger.LogInformation("Resolved IPs {ips} for {domain} contains current IP address.", ips, domain);
						}
						else
						{
							logger.LogInformation("Resolved IPs {ips} for {domain} does not contains current IP address, updating DNS records.", ips, domain);

							var write = await dnsWriteCoordinator.ExecuteDnsWriteAsync(currentIpAddress,
								() => provider.UpdateAsync(settings, domain, currentIpAddress, cancellationToken),
								cancellationToken);

							if (write.Executed == false)
							{
								logger.LogInformation(
									"DNS write for {domain} was skipped because the router WAN state changed or became stale.",
									domain);

								continue;
							}

							var result = write.Value!;

							switch (result.Status)
							{
								case ResultStatus.Success:
									logger.LogInformation("Address for {domain} updated to {ip}", domain, currentIpAddress);

									await storage.Store(domain, currentIpAddress, settings.Provider, true, null, cancellationToken);
									
									await healthcheckService.Success(cancellationToken);
									
									await messageSender.Send(Messages.SuccessUpdated(settings.Provider, domain, currentIpAddress), MessageType.Success, cancellationToken);
									break;

								case ResultStatus.UpToDate:
									// Provider API already has the current address while the
									// resolver still returns an older one (DNS propagation or an
									// inconsistent authoritative server). Nothing to change.
									logger.LogInformation("Address for {domain} is already up to date — {message}", domain, result.Error);
									break;

								default:
									logger.LogInformation("Address for {domain} not updated — {message}", domain, result.Error);
									
									var message = Messages.WarningNotUpdated(settings.Provider, domain, result.Error);

									await healthcheckService.Log(message, cancellationToken);

									await messageSender.Send(message, MessageType.Warning, cancellationToken);
									break;
							}
						}
					}
					catch (Exception ex)
					{
						logger.LogError(ex, "Failed to process {domain}", domain);
						
						var error = ExceptionUtils.BuildMessage(ex);
						
						await storage.Store(domain, currentIpAddress, settings.Provider, false, error, cancellationToken);
						
						var message = Messages.FailedUpdateDomain(settings.Provider, domain, error);

						await healthcheckService.Log(message, cancellationToken);

						await messageSender.Send(message, MessageType.Failure, cancellationToken);
					}
				}
			}
			catch (Exception ex)
			{
				logger.LogError(ex, "Failed to process provider {provider} for domain(s) {domains}\"", settings.Provider, settings.Domains);

				var error = ExceptionUtils.BuildMessage(ex);
				
				await messageSender.Send(Messages.FailedProcess(settings.Provider, error), MessageType.Failure, cancellationToken);
			}
		}
		
		private DnsProviderSettings[] ReadDnsSettings()
		{
			var result = new List<DnsProviderSettings>();
		
			var settings = configuration.GetSection("Providers");

			foreach (var item in settings.GetChildren())
			{
				var settingsItem = item.Get<DnsProviderSettings>();

				if (settingsItem != null)
				{
					settingsItem.ConfigurationSection = item;

					result.Add(settingsItem);
				}
			}
		
			return result.ToArray();
		}

		private async Task<IPAddress[]> ResolveIpAddress(string hostNameOrAddress, CancellationToken cancellationToken)
		{
			try
			{
				return await ipResolver.ResolveIpAddress(hostNameOrAddress, cancellationToken);
			}
			catch (Exception ex)
			{
				throw new ApplicationException($"Failed to resolve IP address for {hostNameOrAddress}", ex);
			}
		}
	}
}
