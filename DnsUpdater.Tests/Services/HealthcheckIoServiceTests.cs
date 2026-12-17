using System.Net;
using DnsUpdater.Services;
using DnsUpdater.Tests.Services.RouterWatchdog;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DnsUpdater.Tests.Services
{
	public class HealthcheckIoServiceTests
	{
		private sealed class FakeHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
		{
			public HttpClient CreateClient(string name)
			{
				return new HttpClient(handler, false);
			}
		}

		private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
			: HttpMessageHandler
		{
			public StubHandler(HttpStatusCode statusCode)
				: this((_, _) => Task.FromResult(new HttpResponseMessage(statusCode)))
			{
			}

			protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
				CancellationToken cancellationToken)
			{
				return handler(request, cancellationToken);
			}
		}

		private static (HealthcheckIoService Service,
			RecordingLogger<HealthcheckIoService> Logger) CreateService(HttpMessageHandler handler)
		{
			var logger = new RecordingLogger<HealthcheckIoService>();
			var service = new HealthcheckIoService(logger,
				Options.Create(new HealthcheckIoOptions { Url = "https://hc-ping.com/test" }),
				new FakeHttpClientFactory(handler));

			return (service, logger);
		}

		[Test]
		public async Task SuccessfulHeartbeat_LogsAtDebug()
		{
			var (service, logger) = CreateService(new StubHandler(HttpStatusCode.OK));

			var result = await service.Success(CancellationToken.None);

			Assert.That(result, Is.True);
			var entry = logger.Entries.Single();
			Assert.That(entry.Level, Is.EqualTo(LogLevel.Debug));
			Assert.That(entry.Message, Does.Contain("ping succeeded"));
			Assert.That(entry.Message, Does.Contain("success"));
		}

		[Test]
		public async Task FailedHeartbeat_LogsAtWarningAndReturnsFalse()
		{
			var (service, logger) = CreateService(new StubHandler(HttpStatusCode.Forbidden));

			var result = await service.Success(CancellationToken.None);

			Assert.That(result, Is.False);
			var entry = logger.Entries.Single();
			Assert.That(entry.Level, Is.EqualTo(LogLevel.Warning));
			Assert.That(entry.Message, Does.Contain("Failed to ping Healthchecks.io"));
			Assert.That(entry.Exception, Is.InstanceOf<HttpRequestException>());
		}

		[Test]
		public async Task TransportFailure_LogsAtWarningAndReturnsFalse()
		{
			var (service, logger) = CreateService(new StubHandler((_, _) =>
				Task.FromException<HttpResponseMessage>(new HttpRequestException("connection refused"))));

			var result = await service.Success(CancellationToken.None);

			Assert.That(result, Is.False);
			var entry = logger.Entries.Single();
			Assert.That(entry.Level, Is.EqualTo(LogLevel.Warning));
			Assert.That(entry.Exception, Is.InstanceOf<HttpRequestException>());
		}

		[Test]
		public void CancelledHeartbeat_PropagatesCancellationWithoutWarning()
		{
			var (service, logger) = CreateService(new StubHandler((_, _) =>
				Task.FromCanceled<HttpResponseMessage>(new CancellationToken(true))));
			using var cancellationTokenSource = new CancellationTokenSource();

			cancellationTokenSource.Cancel();

			Assert.That(async () => await service.Success(cancellationTokenSource.Token),
				Throws.InstanceOf<OperationCanceledException>());
			Assert.That(logger.Entries, Is.Empty);
		}
	}
}
