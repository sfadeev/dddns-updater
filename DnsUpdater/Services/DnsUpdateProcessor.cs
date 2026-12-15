using System.Net;
using DnsUpdater.Models;
using DnsUpdater.Services.RouterWatchdog;

namespace DnsUpdater.Services
{
	public sealed record CurrentIpResult(bool Success, IPAddress? Address);

	public sealed record ProviderUpdateOutcome(bool Success, TimeSpan? RetryAfter = null,
		int FailedDomains = 0, int TotalDomains = 0);

	/// <summary>
	/// Resolves the current public address and updates configured DNS providers.
	/// The scheduler invokes provider updates independently; <see cref="ExecuteAsync"/>
	/// preserves the single-shot behavior used by existing callers and tests.
	/// </summary>
	public class DnsUpdateProcessor(ILogger<DnsUpdateProcessor> logger, IConfiguration configuration,
		IIpResolver ipResolver, IIpProvider ipProvider, KeyedServiceProvider<IDnsProvider> keyedDnsServiceProvider,
		IHealthcheckService healthcheckService, IMessageSender messageSender, IUpdateStorage storage,
		IRouterWanStatusProvider routerWanStatusProvider, RouterWanWriteCoordinator dnsWriteCoordinator)
	{
		public async Task ExecuteAsync(CancellationToken cancellationToken)
		{
			var currentIp = await ResolveCurrentIpAsync(cancellationToken);

			if (currentIp.Success == false)
			{
				return;
			}

			var dnsSettings = ReadDnsSettings()
				// ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
				.Where(x => x.Provider != null && x.Domains?.Length > 0)
				.Select(x => UpdateProviderAsync(currentIp.Address!, x, cancellationToken));

			await Task.WhenAll(dnsSettings);
		}

		public async Task<CurrentIpResult> ResolveCurrentIpAsync(CancellationToken cancellationToken)
		{
			await healthcheckService.Success(cancellationToken);

			if (routerWanStatusProvider.Enabled)
			{
				var snapshot = routerWanStatusProvider.GetSnapshot();

				if (routerWanStatusProvider.IsStale(snapshot))
				{
					logger.LogInformation("DNS update suspended because the router WAN status is stale.");

					return new CurrentIpResult(false, null);
				}

				if (snapshot.IsPublic == false || snapshot.Address == null)
				{
					logger.LogInformation(
						"DNS update suspended because the router WAN IPv4 address is not a confirmed public address " +
						"(state: {State}, detail: {Detail}).",
						snapshot.State, snapshot.Detail);

					return new CurrentIpResult(false, null);
				}

				// The router WAN address is the sole authoritative source while the
				// watchdog is enabled. External IP providers are deliberately not
				// queried, and there is no fallback when router monitoring fails.
				return new CurrentIpResult(true, snapshot.Address);
			}

			var currentIpAddressResult = await ipProvider.GetCurrentIpAddress(cancellationToken);

			if (currentIpAddressResult.Success == false)
			{
				await messageSender.Send(Messages.CurrentIpError(currentIpAddressResult.Error), MessageType.Failure,
					cancellationToken);

				return new CurrentIpResult(false, null);
			}

			var currentIpAddress = currentIpAddressResult.Data!;

			if (currentIpAddress.IsNotGloballyReachableV4())
			{
				await messageSender.Send(Messages.PrivateIpWarning(currentIpAddress), MessageType.Warning,
					cancellationToken);

				return new CurrentIpResult(false, null);
			}

			return new CurrentIpResult(true, currentIpAddress);
		}

		public async Task<ProviderUpdateOutcome> UpdateProviderAsync(IPAddress currentIpAddress,
			DnsProviderSettings settings, CancellationToken cancellationToken)
		{
			logger.LogDebug("Processing provider {provider} for domain(s) {domains}", settings.Provider, settings.Domains);

			var totalDomains = settings.Domains?.Length ?? 0;
			var failedDomains = 0;
			var providerSucceededDomains = 0;
			TimeSpan? retryAfter = null;

			try
			{
				var provider = keyedDnsServiceProvider.GetRequiredKeyedService(settings.Provider);

				foreach (var domain in settings.Domains!)
				{
					var failureReportStarted = false;

					try
					{
						var resolution = await ResolveIpAddress(domain, cancellationToken);

						if (resolution.Status == DnsResolutionStatus.Agreed
							&& resolution.Addresses.Contains(currentIpAddress))
						{
							logger.LogDebug(
								"DNS answers for {Domain} already contain current IP {CurrentIp}; no API call. Status: {Status}. {@Answers}",
								domain, currentIpAddress, resolution.Status, ToLogAnswers(resolution));

							continue;
						}

						switch (resolution.Status)
						{
							case DnsResolutionStatus.Agreed:
								logger.LogInformation(
									"DNS answers for {Domain} do not contain current IP {CurrentIp}; checking {Provider} API. Status: {Status}. Consensus: {@Consensus}. {@Answers}",
									domain, currentIpAddress, settings.Provider, resolution.Status,
									resolution.Addresses.Select(address => address.ToString()).ToArray(),
									ToLogAnswers(resolution));
								break;

							case DnsResolutionStatus.Disagreement:
								logger.LogInformation(
									"DNS resolvers disagree for {Domain}; checking {Provider} API. Status: {Status}. {@Answers}",
									domain, settings.Provider, resolution.Status, ToLogAnswers(resolution));
								break;

							case DnsResolutionStatus.NoAddresses:
								logger.LogInformation(
									"No A records were returned for {Domain}; checking {Provider} API. Status: {Status}. {@Answers}",
									domain, settings.Provider, resolution.Status, ToLogAnswers(resolution));
								break;

							case DnsResolutionStatus.AllFailed:
								logger.LogError(
									"DNS resolution failed for {Domain}: all resolvers returned an error. Status: {Status}. {@Answers}",
									domain, resolution.Status, ToLogAnswers(resolution));

								failureReportStarted = true;
								failedDomains++;

								await ReportDomainFailure(settings, domain, currentIpAddress,
									"DNS resolution failed: all resolvers returned an error.", cancellationToken);

								continue;

							default:
								throw new InvalidOperationException(
									$"Unhandled DNS resolution status {resolution.Status} for {domain}.");
						}

						{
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

							if (result.RetryAfter is { } domainRetryAfter)
							{
								retryAfter = Max(retryAfter, domainRetryAfter);
							}

							switch (result.Status)
							{
								case ResultStatus.Success:
									providerSucceededDomains++;

									logger.LogInformation(
										"DNS record for {Domain} updated to {Ip} via {Provider}.",
										domain, currentIpAddress, settings.Provider);

									await storage.Store(domain, currentIpAddress, settings.Provider, true, null, cancellationToken);
									
									await healthcheckService.Success(cancellationToken);
									
									await messageSender.Send(Messages.SuccessUpdated(settings.Provider, domain, currentIpAddress), MessageType.Success, cancellationToken);
									break;

								case ResultStatus.UpToDate:
									providerSucceededDomains++;

									// Provider API already has the current address while the
									// resolver still returns an older one (DNS propagation or an
									// inconsistent authoritative server). Nothing to change.
									logger.LogInformation(
										"DNS record for {Domain} already contains {Ip}; no change.",
										domain, currentIpAddress);
									break;

								default:
									failedDomains++;
									logger.LogWarning(
										"DNS record for {Domain} was not updated: {Error}",
										domain, result.Error);
									
									var message = Messages.WarningNotUpdated(settings.Provider, domain, result.Error);

									await healthcheckService.Log(message, cancellationToken);

									await messageSender.Send(message, MessageType.Warning, cancellationToken);
									break;
							}
						}

						if (retryAfter != null)
						{
							// A provider Retry-After restriction applies to the whole
							// provider API, so do not issue further domain requests now.
							break;
						}
					}
					catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
					{
						throw;
					}
					catch (Exception ex) when (failureReportStarted == false)
					{
						failedDomains++;
						retryAfter = Max(retryAfter, RetryAfter.FromException(ex));

						logger.LogError(ex, "Failed to process {domain}", domain);

						await ReportDomainFailure(settings, domain, currentIpAddress,
							"Unexpected internal error while processing the domain.", cancellationToken);

						if (retryAfter != null)
						{
							break;
						}
					}
				}
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				retryAfter = Max(retryAfter, RetryAfter.FromException(ex));

				logger.LogError(ex, "Failed to process provider {provider} for domain(s) {domains}\"", settings.Provider, settings.Domains);

				await messageSender.Send(
					Messages.FailedProcess(settings.Provider, "Unexpected internal error while processing the provider."),
					MessageType.Failure, cancellationToken);

				return new ProviderUpdateOutcome(false, retryAfter, Math.Max(failedDomains, totalDomains),
					totalDomains);
			}

			// A successful provider API response keeps the provider healthy even if
			// another domain failed, so one domain failure does not delay the rest.
			// When every attempted domain failed (or no provider call succeeded while
			// domains failed), the provider enters backoff.
			var success = totalDomains == 0 || failedDomains == 0 || providerSucceededDomains > 0;

			return new ProviderUpdateOutcome(success, retryAfter, failedDomains, totalDomains);
		}

		private static TimeSpan? Max(TimeSpan? current, TimeSpan? candidate)
		{
			if (candidate is not { } value || value <= TimeSpan.Zero)
			{
				return current;
			}

			return current == null || value > current ? value : current;
		}

		private async Task ReportDomainFailure(DnsProviderSettings settings, string domain,
			IPAddress currentIpAddress, string error, CancellationToken cancellationToken)
		{
			await storage.Store(domain, currentIpAddress, settings.Provider, false, error, cancellationToken);

			var message = Messages.FailedUpdateDomain(settings.Provider, domain, error);

			await healthcheckService.Log(message, cancellationToken);

			await messageSender.Send(message, MessageType.Failure, cancellationToken);
		}
		
		public DnsProviderSettings[] ReadDnsSettings()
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

		private async Task<DnsResolutionResult> ResolveIpAddress(string hostNameOrAddress, CancellationToken cancellationToken)
		{
			try
			{
				return await ipResolver.ResolveIpAddress(hostNameOrAddress, cancellationToken);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				throw new ApplicationException($"Failed to resolve IP address for {hostNameOrAddress}", ex);
			}
		}

		private static object[] ToLogAnswers(DnsResolutionResult resolution)
		{
			return resolution.Answers
				.Select(answer => new
				{
					Resolver = answer.Resolver,
					Addresses = answer.Addresses?.Select(address => address.ToString()).ToArray(),
					answer.Error
				})
				.ToArray();
		}
	}
}
