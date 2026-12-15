using System.Net;
using DnsUpdater.Services;
using DnsUpdater.Services.DnsProviders;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace DnsUpdater.Tests.Services.DnsProviders
{
	public class TimewebHttpClientTests
	{
		private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
		{
			public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
		}

		private sealed class StubHttpMessageHandler(Func<HttpResponseMessage> respond) : HttpMessageHandler
		{
			protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
				CancellationToken cancellationToken)
			{
				return Task.FromResult(respond());
			}
		}

		[Test]
		public async Task AuthorizationFailure_PreservesRetryAfterRestriction()
		{
			var handler = new StubHttpMessageHandler(() =>
			{
				var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);

				response.Headers.TryAddWithoutValidation("Retry-After", "180");

				return response;
			});
			var client = new TimewebHttpClient(NullLogger<TimewebHttpClient>.Instance,
				new StubHttpClientFactory(handler));
			var configuration = new ConfigurationBuilder()
				.AddInMemoryCollection(new Dictionary<string, string?> { ["provider:appkey"] = "key" })
				.Build();
			var settings = new DnsProviderSettings
			{
				Provider = "timeweb",
				Username = "user",
				Password = "password",
				ConfigurationSection = configuration.GetSection("provider")
			};

			var exception = await Assert.ThrowsAsync<DnsProviderRequestException>(
				() => client.GetUserRecords(settings, "example.test", CancellationToken.None));

			Assert.That(exception.RetryAfter, Is.EqualTo(TimeSpan.FromSeconds(180)));
		}
	}
}
