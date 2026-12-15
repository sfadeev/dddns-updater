using System.Net;
using DnsUpdater.Services;
using DnsUpdater.Tests.Services.Scheduling;

namespace DnsUpdater.Tests.Services
{
	public class RetryAfterTests
	{
		[Test]
		public void DeltaHeader_IsReturnedAsRetryDelay()
		{
			using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
			response.Headers.TryAddWithoutValidation("Retry-After", "120");

			Assert.That(RetryAfter.FromResponse(response, TimeProvider.System),
				Is.EqualTo(TimeSpan.FromSeconds(120)));
		}

		[Test]
		public void InvalidOrZeroHeader_IsIgnored()
		{
			using var invalid = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
			invalid.Headers.TryAddWithoutValidation("Retry-After", "not-a-delay");

			using var zero = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
			zero.Headers.TryAddWithoutValidation("Retry-After", "0");

			Assert.That(RetryAfter.FromResponse(invalid, TimeProvider.System), Is.Null);
			Assert.That(RetryAfter.FromResponse(zero, TimeProvider.System), Is.Null);
		}

		[Test]
		public void HttpDateHeader_IsConvertedUsingProvidedClock()
		{
			var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
			var time = new ManualTimeProvider(now);

			using var future = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
			future.Headers.TryAddWithoutValidation("Retry-After", now.AddSeconds(60).ToString("R"));

			using var past = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
			past.Headers.TryAddWithoutValidation("Retry-After", now.AddSeconds(-60).ToString("R"));

			Assert.That(RetryAfter.FromResponse(future, time), Is.EqualTo(TimeSpan.FromSeconds(60)));
			Assert.That(RetryAfter.FromResponse(past, time), Is.Null);
		}

		[Test]
		public void ProviderExceptionChain_ExposesRetryAfter()
		{
			var exception = new InvalidOperationException("outer",
				new DnsProviderRequestException("rate limited", TimeSpan.FromMinutes(5)));

			Assert.That(RetryAfter.FromException(exception), Is.EqualTo(TimeSpan.FromMinutes(5)));
		}
	}
}
