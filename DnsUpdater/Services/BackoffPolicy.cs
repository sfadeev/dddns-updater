using DnsUpdater.Models;
using Microsoft.Extensions.Options;

namespace DnsUpdater.Services
{
	/// <summary>
	/// Central exponential backoff calculation shared by DNS provider workers.
	/// Regular polling intervals are returned without jitter; failure delays use
	/// +/-10% jitter and never exceed the configured maximum.
	/// </summary>
	public sealed class BackoffPolicy
	{
		internal const double JitterFraction = 0.10;

		private readonly IOptions<AppOptions> _options;
		private readonly Func<double> _nextSample;

		public BackoffPolicy(IOptions<AppOptions> options, Func<double>? nextSample = null)
		{
			_options = options;
			_nextSample = nextSample ?? Random.Shared.NextDouble;
		}

		public TimeSpan RegularInterval => _options.Value.CheckInterval;

		public TimeSpan CalculateFailureDelay(int consecutiveFailures)
		{
			if (consecutiveFailures < 1)
			{
				throw new ArgumentOutOfRangeException(nameof(consecutiveFailures));
			}

			var options = _options.Value;
			var maxMilliseconds = options.MaxBackoff.TotalMilliseconds;
			var baseMilliseconds = options.CheckInterval.TotalMilliseconds
				* Math.Pow(options.BackoffMultiplier, consecutiveFailures);

			if (double.IsFinite(baseMilliseconds) == false || baseMilliseconds > maxMilliseconds)
			{
				baseMilliseconds = maxMilliseconds;
			}

			// Samples are expected in [0, 1). Clamp defensive inputs so tests and
			// callers cannot produce a delay outside the documented jitter range.
			var sample = Math.Clamp(_nextSample(), 0d, 1d);
			var jitteredMilliseconds = baseMilliseconds * (1d + ((sample * 2d - 1d) * JitterFraction));

			if (jitteredMilliseconds > maxMilliseconds)
			{
				jitteredMilliseconds = maxMilliseconds;
			}

			if (jitteredMilliseconds < 0)
			{
				jitteredMilliseconds = 0;
			}

			return TimeSpan.FromMilliseconds(jitteredMilliseconds);
		}
	}
}
