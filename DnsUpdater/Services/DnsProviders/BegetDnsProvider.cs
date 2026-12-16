using System.Net;
using System.Text.Json.Nodes;
using DnsUpdater.Models;

namespace DnsUpdater.Services.DnsProviders
{
	// https://beget.com/en/kb/api/dns-administration-functions
	public class BegetDnsProvider(ILogger<BegetDnsProvider> logger, IHttpClientFactory httpClientFactory,
		TimeProvider? timeProvider = null) : IDnsProvider
	{
		private static readonly HashSet<string> PreservedRecordTypes = new(StringComparer.OrdinalIgnoreCase)
		{
			"A", "AAAA", "MX", "TXT", "NS", "CNAME"
		};

		private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

		public async Task<Result> UpdateAsync(DnsProviderSettings settings, string domain, IPAddress ipAddress, CancellationToken cancellationToken)
		{
			var dataResult = await RequestApi(settings, "api/dns/getData", $@"{{""fqdn"":""{domain}""}}", cancellationToken);

			if (dataResult is not JsonObject dataObject || dataObject["records"] is not JsonObject records)
			{
				return Result.CreateErrorResult($"API returned no DNS records for {domain}: {dataResult.ToJsonString()}");
			}

			var ips = (records["A"] as JsonArray ?? [])
				.Select(x => (x as JsonObject)?["address"]?.GetValue<string>())
				.Where(x => string.IsNullOrWhiteSpace(x) == false)
				.Select(x => IPAddress.Parse(x!))
				.ToList();

			if (ips.Contains(ipAddress))
			{
				var ipsString = string.Join(", ", ips.Select(x => x.ToString()));

				logger.LogDebug("Record A from API {ips} already contains current address {ipAddress}", ipsString, ipAddress);
			
				return Result.CreateUpToDateResult(
					$"Record A from API {ipsString} already contains current address {ipAddress} - DNS propagation in progress.");
			}

			if (ips.Count == 0)
			{
				logger.LogDebug("Creating A record for {Domain} with {NewIp}.", domain, ipAddress);
			}
			else
			{
				logger.LogDebug("Updating A record for {Domain} from {CurrentIps} to {NewIp}.",
					domain, string.Join(", ", ips), ipAddress);
			}

			var priority = settings.ConfigurationSection?.GetValue<int?>("priority") ?? 10;
			var ttl = settings.ConfigurationSection?.GetValue<int?>("ttl") ?? 300;

			// getData returns Beget's nameserver configuration in DNS/DNS_IP.
			// Passing it back to changeRecords fails with "Child ns hostname not valid".
			records.Remove("DNS");
			records.Remove("DNS_IP");

			// changeRecords cannot safely round-trip some record types (notably CAA and SRV).
			// Refuse the update instead of silently losing them.
			var unsupportedRecordTypes = records
				.Where(x => !PreservedRecordTypes.Contains(x.Key) && HasRecords(x.Value))
				.Select(x => x.Key)
				.ToList();

			if (unsupportedRecordTypes.Count > 0)
			{
				return Result.CreateErrorResult(
					$"Beget DNS records for {domain} contain unsupported record types: {string.Join(", ", unsupportedRecordTypes)}. Refusing to update A record to avoid losing them.");
			}

			foreach (var key in records
				.Where(x => !PreservedRecordTypes.Contains(x.Key))
				.Select(x => x.Key)
				.ToList())
			{
				records.Remove(key);
			}

			records["A"] = new JsonArray(new JsonObject
			{
				["priority"] = priority,
				["ttl"] = ttl,
				["value"] = ipAddress.ToString()
			});

			var data = new JsonObject
			{
				["fqdn"] = domain,
				["records"] = records.DeepClone()
			}.ToJsonString();

			var result = await RequestApi(settings, "api/dns/changeRecords", data, cancellationToken);

			return new Result
			{
				Status = result.GetValue<bool>() ? ResultStatus.Success : ResultStatus.Failure
			};
		}
	
		private async Task<JsonNode> RequestApi(DnsProviderSettings settings, string method, string data, CancellationToken cancellationToken)
		{
			var client = httpClientFactory.CreateClient();
			
			var uriBuilder = new UriBuilder(Uri.UriSchemeHttps, "api.beget.com")
			{
				Path = method,
				Query = new QueryString()
					.Add("input_format", "json")
					.Add("output_format", "json")
					.Add("login", settings.Username!)
					.Add("passwd", settings.Password!)
					.Add("input_data", data)
					.ToString()
			};
		
			var response = await client.GetAsync(uriBuilder.Uri, cancellationToken);

			if (response.IsSuccessStatusCode == false)
			{
				throw new DnsProviderRequestException(
					$"Failed to request API method {method}: HTTP {(int)response.StatusCode} ({response.StatusCode}).",
					RetryAfter.FromResponse(response, _timeProvider));
			}

			var content = await response.Content.ReadAsStringAsync(cancellationToken);

			// example result of api/dns/changeRecords
			// {"status":"success","answer":{"status":"success","result":true}}
		
			// example result of api/dns/getData
			// {"status":"success","answer":{"status":"success",
			//      "result":{"is_under_control":false,"is_beget_dns":false,"is_subdomain":true,"fqdn":"sub.domain.net",
			//          "records":{
			//              "A":[{"ttl":600,"address":"xxx.xxx.xxx.xxx"}],
			//              "MX":[{"ttl":300,"exchange":"mx1.beget.com.","preference":10},{"ttl":300,"exchange":"mx2.beget.com.","preference":20}],
			//              "TXT":[{"ttl":300,"txtdata":"v=spf1 include:beget.com ~all"}],"DNS":[],"DNS_IP":[]},"set_type":1}}}

			// example result on error
			// {"status":"error","error_code":"3","error_text":"..."}

			var node = JsonNode.Parse(content);

			if (node is not JsonObject nodeObject)
			{
				throw new InvalidOperationException(
					$"Failed to request API method {method}, unexpected response\n{content}");
			}

			var responseStatus = ReadString(nodeObject["status"]);
			var answer = nodeObject["answer"] as JsonObject;
			var answerStatus = ReadString(answer?["status"]);

			if (responseStatus == "success" && answerStatus == "success")
			{
				return answer!["result"]
					?? throw new InvalidOperationException(
						$"Failed to request API method {method}, answer has no result\n{content}");
			}

			var errorCode = ReadString(nodeObject["error_code"]) ?? ReadString(answer?["error_code"]);
			var errorText = ReadString(nodeObject["error_text"]) ?? ReadString(answer?["error_text"]);

			throw new InvalidOperationException(
				$"Failed to request API method {method}, response status: {responseStatus ?? "unknown"}, answer status: {answerStatus ?? "unknown"}"
				+ (errorCode != null ? $", error code: {errorCode}" : string.Empty)
				+ (errorText != null ? $", error: {errorText}" : string.Empty)
				+ $"\n{content}");
		}

		private static string? ReadString(JsonNode? node)
		{
			if (node is not JsonValue value) return null;

			return value.TryGetValue<string>(out var text) ? text : value.ToJsonString();
		}

		private static bool HasRecords(JsonNode? node) => node switch
		{
			JsonArray array => array.Count > 0,
			null => false,
			_ => true
		};
	}
}
