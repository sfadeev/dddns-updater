using System.Net;
using DnsUpdater.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DnsUpdater.Tests.Services
{
	public class AppriseMessageSenderTests
	{
		private sealed class FakeHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
		{
			public string? RequestedName { get; private set; }

			public HttpClient CreateClient(string name)
			{
				RequestedName = name;

				return new HttpClient(handler, false);
			}
		}

		private sealed class StubHandler(HttpStatusCode statusCode) : HttpMessageHandler
		{
			protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
				CancellationToken cancellationToken)
			{
				cancellationToken.ThrowIfCancellationRequested();

				return Task.FromResult(new HttpResponseMessage(statusCode));
			}
		}

		private static AppriseMessageSender CreateSender(FakeHttpClientFactory factory)
		{
			return new AppriseMessageSender(NullLogger<AppriseMessageSender>.Instance,
				Options.Create(new AppriseOptions
				{
					ServiceUrl = "http://apprise.test/notify/",
					NotifyUrls = ["json://localhost"]
				}), factory);
		}

		[Test]
		public async Task Send_UsesDedicatedAppriseHttpClient()
		{
			var factory = new FakeHttpClientFactory(new StubHandler(HttpStatusCode.OK));
			var sender = CreateSender(factory);

			var result = await sender.Send("test", MessageType.Info, CancellationToken.None);

			Assert.That(result, Is.True);
			Assert.That(factory.RequestedName, Is.EqualTo("Apprise"));
		}

		[Test]
		public async Task Send_WhenCancelled_ReturnsFalseWithoutThrowing()
		{
			var factory = new FakeHttpClientFactory(new StubHandler(HttpStatusCode.OK));
			var sender = CreateSender(factory);
			using var cancellationTokenSource = new CancellationTokenSource();

			cancellationTokenSource.Cancel();

			var result = await sender.Send("test", MessageType.Info, cancellationTokenSource.Token);

			Assert.That(result, Is.False);
		}
	}
}
