namespace DnsUpdater.Services.RouterWatchdog
{
	public sealed record RouterHostKeyExpectation(string? ConfiguredFingerprint, string? StoredFingerprint)
	{
		public string? ExpectedFingerprint => ConfiguredFingerprint ?? StoredFingerprint;
	}

	/// <summary>
	/// Applies SSH trust-on-first-use rules. A pinned key is never replaced. New
	/// trust must be persisted before it can be used; explicit configuration is
	/// already durable and is persisted on a best-effort basis.
	/// </summary>
	public sealed class RouterHostKeyTrust(IRouterWatchdogStateStore stateStore)
	{
		public async Task<RouterHostKeyExpectation> PrepareAsync(string? configuredFingerprint,
			CancellationToken cancellationToken)
		{
			var configured = string.IsNullOrWhiteSpace(configuredFingerprint)
				? null
				: RouterHostKeyVerifier.Format(configuredFingerprint);

			var stored = await stateStore.GetKnownHostKeyFingerprintAsync(cancellationToken);

			return new RouterHostKeyExpectation(configured, stored);
		}

		/// <summary>
		/// Persists the first observed key. Returns <see langword="false"/> when an
		/// explicitly configured key could not be persisted; trust still comes from
		/// configuration. Trust-on-first-use failures are rethrown so a new key is
		/// never accepted without durable state.
		/// </summary>
		public async Task<bool> EnsurePersistedAsync(RouterHostKeyExpectation expectation, string observedFingerprint,
			CancellationToken cancellationToken)
		{
			if (expectation.StoredFingerprint != null)
			{
				return true;
			}

			try
			{
				await stateStore.SetKnownHostKeyFingerprintAsync(observedFingerprint, cancellationToken);

				return true;
			}
			catch (RouterWatchdogStateException)
			{
				if (expectation.ConfiguredFingerprint == null)
				{
					throw;
				}

				return false;
			}
		}
	}
}
