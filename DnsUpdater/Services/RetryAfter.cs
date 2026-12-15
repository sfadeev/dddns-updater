namespace DnsUpdater.Services
{
	/// <summary>
	/// Reads a provider-supplied Retry-After response header as a minimum retry
	/// delay. Invalid or non-positive values are ignored.
	/// </summary>
	public static class RetryAfter
	{
		public static TimeSpan? FromResponse(HttpResponseMessage response, TimeProvider timeProvider)
		{
			var header = response.Headers.RetryAfter;

			if (header == null)
			{
				return null;
			}

			if (header.Delta is { } delta)
			{
				return delta > TimeSpan.Zero ? delta : null;
			}

			if (header.Date is { } date)
			{
				var delay = date - timeProvider.GetUtcNow();

				return delay > TimeSpan.Zero ? delay : null;
			}

			return null;
		}

		public static TimeSpan? FromException(Exception? exception)
		{
			for (var current = exception; current != null; current = current.InnerException)
			{
				if (current is DnsProviderRequestException { RetryAfter: { } retryAfter })
				{
					return retryAfter;
				}
			}

			return null;
		}
	}

	/// <summary>
	/// Raised when a DNS provider API request fails in a way that may also carry
	/// a provider-supplied Retry-After restriction.
	/// </summary>
	public sealed class DnsProviderRequestException(string message, TimeSpan? retryAfter)
		: InvalidOperationException(message)
	{
		public TimeSpan? RetryAfter { get; } = retryAfter;
	}
}
