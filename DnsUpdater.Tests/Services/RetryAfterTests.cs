using System.Net;
using DnsUpdater.Services;

namespace DnsUpdater.Tests.Services
{
	public class RetryAfterTests
	{
		[Test]
		public void DeltaHeader_IsReturnedAsRetryDelay()
		{
			using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
			response.Headers.TryAddWithoutValidation("Retry-After", "120");

			Assert.That(RetryAfter.FromResponse(response), Is.EqualTo(TimeSpan.FromSeconds(120)));
		}

		[Test]
		public void InvalidOrZeroHeader_IsIgnored()
		{
			using var invalid = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
			invalid.Headers.TryAddWithoutValidation("Retry-After", "not-a-delay");

			using var zero = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
			zero.Headers.TryAddWithoutValidation("Retry-After", "0");

			Assert.That(RetryAfter.FromResponse(invalid), Is.Null);
			Assert.That(RetryAfter.FromResponse(zero), Is.Null);
		}

		[Test]
		public void HttpDateHeader_IsConvertedToFutureDelayAndPastDatesAreIgnored()
		{
			using var future = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
			future.Headers.TryAddWithoutValidation("Retry-After",
				DateTimeOffset.UtcNow.AddSeconds(60).ToString("R"));

			using var past = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
			past.Headers.TryAddWithoutValidation("Retry-After",
				DateTimeOffset.UtcNow.AddSeconds(-60).ToString("R"));

			var futureDelay = RetryAfter.FromResponse(future);

			Assert.That(futureDelay, Is.Not.Null);
			Assert.That(futureDelay!.Value, Is.GreaterThan(TimeSpan.FromSeconds(30)));
			Assert.That(futureDelay.Value, Is.LessThanOrEqualTo(TimeSpan.FromSeconds(60)));
			Assert.That(RetryAfter.FromResponse(past), Is.Null);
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
