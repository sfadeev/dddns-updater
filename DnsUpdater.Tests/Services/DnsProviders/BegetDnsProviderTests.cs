using System.Net;
using System.Text.Json.Nodes;
using System.Web;
using DnsUpdater.Models;
using DnsUpdater.Services;
using DnsUpdater.Services.DnsProviders;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace DnsUpdater.Tests.Services.DnsProviders
{
	public class BegetDnsProviderTests
	{
		private const string GetDataSuccess =
			"""
			{"status":"success","answer":{"status":"success","result":{"is_under_control":true,"is_beget_dns":true,"is_subdomain":false,"fqdn":"example.com","records":{"A":[{"ttl":600,"address":"10.0.0.1"}],"MX":[{"ttl":300,"exchange":"mx1.beget.com.","preference":10}],"TXT":[],"DNS":[],"DNS_IP":[]},"set_type":1}}}
			""";

		private const string ChangeRecordsSuccess =
			"""{"status":"success","answer":{"status":"success","result":true}}""";

		[Test]
		public async Task UpdateAsync_WithoutAnswerInResponse_ShouldThrowInformativeException()
		{
			// arrange
			var handler = new StubHttpMessageHandler(
				"""{"status":"error","error_code":"3","error_text":"Incorrect login or password"}""");
			var provider = CreateProvider(handler);
			var settings = CreateSettings();

			// act
			var exception = await Assert.ThrowsAsync<InvalidOperationException>(
				() => provider.UpdateAsync(settings, "example.com", IPAddress.Parse("10.0.0.5"), CancellationToken.None));

			// assert
			Assert.That(exception, Is.Not.InstanceOf<NullReferenceException>());
			Assert.That(exception.Message, Does.Contain("response status: error"));
			Assert.That(exception.Message, Does.Contain("error code: 3"));
			Assert.That(exception.Message, Does.Contain("Incorrect login or password"));
		}

		[Test]
		public async Task UpdateAsync_WithoutRecordsInResponse_ShouldReturnErrorResult()
		{
			// arrange
			var handler = new StubHttpMessageHandler(
				"""{"status":"success","answer":{"status":"success","result":{"fqdn":"example.com","set_type":1}}}""");
			var provider = CreateProvider(handler);
			var settings = CreateSettings();

			// act
			var result = await provider.UpdateAsync(
				settings, "example.com", IPAddress.Parse("10.0.0.5"), CancellationToken.None);

			// assert
			Assert.That(result.Success, Is.False);
			Assert.That(result.Error, Does.Contain("no DNS records"));
			Assert.That(handler.Requests, Has.Count.EqualTo(1));
		}

		[Test]
		public async Task UpdateAsync_WithDifferentARecord_ShouldChangeRecordAndPreserveOtherRecords()
		{
			// arrange
			var handler = new StubHttpMessageHandler(GetDataSuccess, ChangeRecordsSuccess);
			var provider = CreateProvider(handler);
			var settings = CreateSettings();

			// act
			var result = await provider.UpdateAsync(
				settings, "example.com", IPAddress.Parse("10.0.0.5"), CancellationToken.None);

			// assert
			Assert.That(result.Success, Is.True);
			Assert.That(handler.Requests, Has.Count.EqualTo(2));

			var changeData = ReadInputData(handler.Requests[1]);
			var records = changeData["records"]!;

			Assert.Multiple(() =>
			{
				Assert.That(changeData["fqdn"]!.GetValue<string>(), Is.EqualTo("example.com"));
				Assert.That((records["A"] as JsonArray)?.Count, Is.EqualTo(1));
				Assert.That(records["A"]![0]!["value"]!.GetValue<string>(), Is.EqualTo("10.0.0.5"));
				Assert.That(records["A"]![0]!["priority"]!.GetValue<int>(), Is.EqualTo(10));
				Assert.That(records["A"]![0]!["ttl"]!.GetValue<int>(), Is.EqualTo(300));
				Assert.That(records["MX"]![0]!["exchange"]!.GetValue<string>(), Is.EqualTo("mx1.beget.com."));
			});
		}

		[Test]
		public async Task UpdateAsync_WithConfiguredTtl_ShouldUseIt()
		{
			// arrange
			var handler = new StubHttpMessageHandler(GetDataSuccess, ChangeRecordsSuccess);
			var provider = CreateProvider(handler);
			var settings = CreateSettings(ttl: 120);

			// act
			var result = await provider.UpdateAsync(
				settings, "example.com", IPAddress.Parse("10.0.0.5"), CancellationToken.None);

			// assert
			Assert.That(result.Success, Is.True);

			var records = ReadInputData(handler.Requests[1])["records"]!;

			Assert.That(records["A"]![0]!["ttl"]!.GetValue<int>(), Is.EqualTo(120));
		}

		[Test]
		public async Task UpdateAsync_WithoutARecord_ShouldAddRecord()
		{
			// arrange
			var handler = new StubHttpMessageHandler(
				"""
				{"status":"success","answer":{"status":"success","result":{"fqdn":"example.com","records":{"MX":[{"ttl":300,"exchange":"mx1.beget.com.","preference":10}]},"set_type":1}}}
				""",
				ChangeRecordsSuccess);
			var provider = CreateProvider(handler);
			var settings = CreateSettings();

			// act
			var result = await provider.UpdateAsync(
				settings, "example.com", IPAddress.Parse("10.0.0.5"), CancellationToken.None);

			// assert
			Assert.That(result.Success, Is.True);

			var records = ReadInputData(handler.Requests[1])["records"]!;

			Assert.That(records["A"]![0]!["value"]!.GetValue<string>(), Is.EqualTo("10.0.0.5"));
		}

		[Test]
		public async Task UpdateAsync_WhenARecordAlreadyContainsAddress_ShouldNotChangeRecords()
		{
			// arrange
			var handler = new StubHttpMessageHandler(GetDataSuccess);
			var provider = CreateProvider(handler);
			var settings = CreateSettings();

			// act
			var result = await provider.UpdateAsync(
				settings, "example.com", IPAddress.Parse("10.0.0.1"), CancellationToken.None);

			// assert
			Assert.That(result.Status, Is.EqualTo(ResultStatus.UpToDate));
			Assert.That(result.Success, Is.False);
			Assert.That(result.Error, Does.Contain("DNS propagation in progress"));
			Assert.That(handler.Requests, Has.Count.EqualTo(1));
		}

		[Test]
		public async Task UpdateAsync_WhenRateLimited_ExposesRetryAfter()
		{
			var handler = new DelegateHttpMessageHandler(_ =>
			{
				var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);

				response.Headers.TryAddWithoutValidation("Retry-After", "90");

				return response;
			});
			var provider = CreateProvider(handler);
			var settings = CreateSettings();

			var exception = await Assert.ThrowsAsync<DnsProviderRequestException>(
				() => provider.UpdateAsync(settings, "example.com", IPAddress.Parse("10.0.0.5"),
					CancellationToken.None));

			Assert.That(exception.RetryAfter, Is.EqualTo(TimeSpan.FromSeconds(90)));
		}

		private static BegetDnsProvider CreateProvider(HttpMessageHandler handler)
		{
			return new BegetDnsProvider(
				NullLogger<BegetDnsProvider>.Instance, new StubHttpClientFactory(handler));
		}

		private static BegetDnsProvider CreateProvider(StubHttpMessageHandler handler)
		{
			return new BegetDnsProvider(
				NullLogger<BegetDnsProvider>.Instance, new StubHttpClientFactory(handler));
		}

		private static DnsProviderSettings CreateSettings(int? ttl = null)
		{
			var settings = new DnsProviderSettings
			{
				Provider = "beget",
				Username = "user",
				Password = "password"
			};

			if (ttl != null)
			{
				var configuration = new ConfigurationBuilder()
					.AddInMemoryCollection(new Dictionary<string, string?>
					{
						["provider:ttl"] = ttl.Value.ToString()
					})
					.Build();

				settings.ConfigurationSection = configuration.GetSection("provider");
			}

			return settings;
		}

		private static JsonNode ReadInputData(Uri uri)
		{
			var query = HttpUtility.ParseQueryString(uri.Query);

			return JsonNode.Parse(query["input_data"]!)!;
		}

		private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
		{
			public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
		}

		private sealed class DelegateHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> respond)
			: HttpMessageHandler
		{
			protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
				CancellationToken cancellationToken)
			{
				return Task.FromResult(respond(request));
			}
		}

		private sealed class StubHttpMessageHandler(params string[] responses) : HttpMessageHandler
		{
			private int _responseIndex;

			public List<Uri> Requests { get; } = [];

			protected override Task<HttpResponseMessage> SendAsync(
				HttpRequestMessage request, CancellationToken cancellationToken)
			{
				Requests.Add(request.RequestUri!);

				var content = _responseIndex < responses.Length
					? responses[_responseIndex++]
					: throw new InvalidOperationException("Unexpected API request");

				return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
				{
					Content = new StringContent(content)
				});
			}
		}
	}
}
