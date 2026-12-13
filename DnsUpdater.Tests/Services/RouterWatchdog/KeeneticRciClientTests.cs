using System.Net;
using System.Net.Sockets;
using DnsUpdater.Services.RouterWatchdog;
using Microsoft.Extensions.Logging.Abstractions;

namespace DnsUpdater.Tests.Services.RouterWatchdog
{
	public class KeeneticRciClientTests
	{
		private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> handler)
			: HttpMessageHandler
		{
			public List<(Uri? Uri, string? Token)> Requests { get; } = [];

			protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
				CancellationToken cancellationToken)
			{
				var token = request.Headers.TryGetValues(KeeneticRciClient.TokenHeaderName, out var values)
					? string.Join(",", values)
					: null;

				Requests.Add((request.RequestUri, token));

				return Task.FromResult(handler(request, cancellationToken));
			}
		}

		private static RouterConnectionSettings CreateSettings(string? tlsServerName = "router.example.invalid",
			string apiToken = "test-token")
		{
			return new RouterConnectionSettings
			{
				Type = RouterProviderTypes.Keenetic,
				Host = "192.0.2.1",
				Port = 443,
				ApiToken = apiToken,
				TlsServerName = tlsServerName,
				WanInterface = "PPPoE0"
			};
		}

		[Test]
		public async Task SendAsync_UsesTlsServerNameAndTokenHeader()
		{
			var settings = CreateSettings();
			var handler = new StubHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
			{
				Content = new StringContent("{}")
			});
			var client = new KeeneticRciClient(settings, NullLogger<KeeneticRciClient>.Instance, handler);

			var result = await client.SendAsync(HttpMethod.Get, "/rci/show/version", null, CancellationToken.None);

			Assert.That(result.Success, Is.True, result.Error);
			Assert.That(handler.Requests, Has.Count.EqualTo(1));
			Assert.That(handler.Requests[0].Uri,
				Is.EqualTo(new Uri("https://router.example.invalid/rci/show/version")));
			Assert.That(handler.Requests[0].Token, Is.EqualTo("test-token"));
		}

		[Test]
		public void BuildBaseAddress_FallsBackToTheRouterHost()
		{
			var address = KeeneticRciClient.BuildBaseAddress(CreateSettings(tlsServerName: null));

			Assert.That(address, Is.EqualTo(new Uri("https://192.0.2.1:443/")));
		}

		[Test]
		public async Task SendAsync_RejectionDoesNotExposeTheTokenOrResponseBody()
		{
			var settings = CreateSettings();
			var handler = new StubHandler((_, _) => new HttpResponseMessage(HttpStatusCode.Unauthorized)
			{
				ReasonPhrase = "Unauthorized",
				Content = new StringContent("token test-token is invalid")
			});
			var client = new KeeneticRciClient(settings, NullLogger<KeeneticRciClient>.Instance, handler);

			var result = await client.SendAsync(HttpMethod.Get, "/rci/show/version", null, CancellationToken.None);

			Assert.That(result.Success, Is.False);
			Assert.That(result.OutcomeKnown, Is.True);
			Assert.That(result.Error, Does.Contain("401"));
			Assert.That(result.Error, Does.Not.Contain("test-token"));
			Assert.That(result.Error, Does.Not.Contain("is invalid"));
		}

		[Test]
		public async Task SendAsync_ServerErrorIsReportedWithAnUnknownOutcome()
		{
			var settings = CreateSettings();
			var handler = new StubHandler((_, _) =>
				new HttpResponseMessage(HttpStatusCode.BadGateway) { ReasonPhrase = "Bad Gateway" });
			var client = new KeeneticRciClient(settings, NullLogger<KeeneticRciClient>.Instance, handler);

			var result = await client.SendAsync(HttpMethod.Post, "/rci/", "[]", CancellationToken.None);

			Assert.That(result.Success, Is.False);
			Assert.That(result.OutcomeKnown, Is.False);
			Assert.That(result.Error, Does.Contain("502"));
			Assert.That(result.Error, Does.Not.Contain("test-token"));
		}

		[Test]
		public async Task SendAsync_ConnectsToTheConfiguredAddressWithoutResolvingTheTlsName()
		{
			using var listener = new TcpListener(IPAddress.Loopback, 0);

			listener.Start();

			var port = ((IPEndPoint)listener.LocalEndpoint).Port;
			var settings = new RouterConnectionSettings
			{
				Type = RouterProviderTypes.Keenetic,
				Host = "127.0.0.1",
				Port = port,
				ApiToken = "test-token",
				TlsServerName = "unresolvable.invalid",
				WanInterface = "PPPoE0"
			};
			var client = new KeeneticRciClient(settings, NullLogger<KeeneticRciClient>.Instance);

			var accepted = Task.Run(async () =>
			{
				using var tcpClient = await listener.AcceptTcpClientAsync();

				tcpClient.Client.Close();

				return true;
			});

			var result = await client.SendAsync(HttpMethod.Get, "/rci/show/version", null, CancellationToken.None);
			var connectionAccepted = await accepted.WaitAsync(TimeSpan.FromSeconds(5));

			Assert.That(connectionAccepted, Is.True);
			Assert.That(result.Success, Is.False);
			Assert.That(result.OutcomeKnown, Is.False);
		}
	}
}
