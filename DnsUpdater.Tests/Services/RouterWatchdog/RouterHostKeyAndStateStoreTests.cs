using System.Runtime.Versioning;
using DnsUpdater.Models;
using DnsUpdater.Services.RouterWatchdog;
using Microsoft.Extensions.Options;

namespace DnsUpdater.Tests.Services.RouterWatchdog
{
	public class RouterHostKeyVerifierTests
	{
		[Test]
		public void ComputeFingerprint_UsesOpenSshSha256Format()
		{
			var fingerprint = RouterHostKeyVerifier.ComputeFingerprint([0, 1, 2, 3, 4, 5]);

			Assert.That(fingerprint, Does.StartWith("SHA256:"));
			Assert.That(fingerprint[7..], Has.Length.EqualTo(43));
			Assert.That(fingerprint[7..], Does.Not.Contain("="));
			Assert.That(RouterHostKeyVerifier.IsValidFingerprint(fingerprint), Is.True);
		}

		[Test]
		public void Matches_NormalizesPrefixAndPadding()
		{
			const string fingerprint = "SHA256:ohD8VZEXGWo6Ez8GSEJQ9WpafgLFsOfLOtGGQCQo6Og";

			Assert.That(RouterHostKeyVerifier.Matches(fingerprint, "ohD8VZEXGWo6Ez8GSEJQ9WpafgLFsOfLOtGGQCQo6Og"), Is.True);
			Assert.That(RouterHostKeyVerifier.Matches(fingerprint, "SHA256:ohD8VZEXGWo6Ez8GSEJQ9WpafgLFsOfLOtGGQCQo6Og="), Is.True);
			Assert.That(RouterHostKeyVerifier.Matches(fingerprint, "sha256:ohD8VZEXGWo6Ez8GSEJQ9WpafgLFsOfLOtGGQCQo6Og"), Is.True);
		}

		[Test]
		public void Matches_ReturnsFalseForChangedKey()
		{
			Assert.That(RouterHostKeyVerifier.Matches(
				"SHA256:ohD8VZEXGWo6Ez8GSEJQ9WpafgLFsOfLOtGGQCQo6Og",
				"SHA256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"), Is.False);
		}

		[Test]
		public void IsValidFingerprint_RejectsMalformedValues()
		{
			Assert.That(RouterHostKeyVerifier.IsValidFingerprint(null), Is.False);
			Assert.That(RouterHostKeyVerifier.IsValidFingerprint(""), Is.False);
			Assert.That(RouterHostKeyVerifier.IsValidFingerprint("SHA256:"), Is.False);
			Assert.That(RouterHostKeyVerifier.IsValidFingerprint("not base64"), Is.False);
			Assert.That(RouterHostKeyVerifier.IsValidFingerprint("SHA256:AAAA"), Is.False);
		}
	}

	public class RouterHostKeyTrustTests
	{
		private const string Fingerprint = "SHA256:ohD8VZEXGWo6Ez8GSEJQ9WpafgLFsOfLOtGGQCQo6Og";

		[Test]
		public async Task TrustOnFirstUse_PersistenceFailure_BlocksNewTrust()
		{
			var trust = new RouterHostKeyTrust(new ThrowingRouterWatchdogStateStore { FailKnownWrite = true });

			var expectation = await trust.PrepareAsync(null, CancellationToken.None);

			await Assert.ThrowsAsync<RouterWatchdogStateException>(() =>
				trust.EnsurePersistedAsync(expectation, Fingerprint, CancellationToken.None));
		}

		[Test]
		public async Task ExplicitFingerprint_PersistenceFailure_DoesNotBlockConfiguredTrust()
		{
			var trust = new RouterHostKeyTrust(new ThrowingRouterWatchdogStateStore { FailKnownWrite = true });

			var expectation = await trust.PrepareAsync(Fingerprint, CancellationToken.None);
			var persisted = await trust.EnsurePersistedAsync(expectation, Fingerprint, CancellationToken.None);

			Assert.That(persisted, Is.False);
			Assert.That(expectation.ExpectedFingerprint, Is.EqualTo(Fingerprint));
		}

		[Test]
		public async Task ExplicitFingerprint_PersistenceFailure_LogsSingleWarningWithCause()
		{
			var logger = new RecordingLogger<RouterHostKeyTrust>();
			var trust = new RouterHostKeyTrust(new ThrowingRouterWatchdogStateStore { FailKnownWrite = true }, logger);

			var expectation = await trust.PrepareAsync(Fingerprint, CancellationToken.None);
			var persisted = await trust.EnsurePersistedAsync(expectation, Fingerprint, CancellationToken.None);

			Assert.That(persisted, Is.False);
			var warning = logger.Entries.Single();
			Assert.That(warning.Level, Is.EqualTo(Microsoft.Extensions.Logging.LogLevel.Warning));
			Assert.That(warning.Message, Does.Contain("could not be persisted"));
			Assert.That(warning.Exception, Is.InstanceOf<RouterWatchdogStateException>());
			Assert.That(warning.Exception!.InnerException, Is.InstanceOf<IOException>());
			Assert.That(warning.Exception.InnerException!.Message, Is.EqualTo("disk full"));
		}

		[Test]
		public async Task ExistingPinnedKey_IsNeverReplaced()
		{
			var trust = new RouterHostKeyTrust(new ThrowingRouterWatchdogStateStore { FailKnownWrite = true });
			var expectation = new RouterHostKeyExpectation(null, Fingerprint);

			var persisted = await trust.EnsurePersistedAsync(expectation, "SHA256:different",
				CancellationToken.None);

			Assert.That(persisted, Is.True);
			Assert.That(expectation.StoredFingerprint, Is.EqualTo(Fingerprint));
		}

		[Test]
		public async Task CorruptState_FailsTrustPreparation()
		{
			var trust = new RouterHostKeyTrust(new ThrowingRouterWatchdogStateStore { FailKnownRead = true });

			await Assert.ThrowsAsync<RouterWatchdogStateException>(() =>
				trust.PrepareAsync(null, CancellationToken.None));
		}
	}

	public class RouterWatchdogStateStoreTests
	{		private string _directory = null!;

		[SetUp]
		public void SetUp()
		{
			_directory = Path.Combine(Path.GetTempPath(), "dddns-router-watchdog-tests", Guid.NewGuid().ToString("N"));

			Directory.CreateDirectory(_directory);
		}

		[TearDown]
		public void TearDown()
		{
			if (Directory.Exists(_directory))
			{
				Directory.Delete(_directory, true);
			}
		}

		private JsonRouterWatchdogStateStore CreateStore()
		{
			return new JsonRouterWatchdogStateStore(
				Path.Combine(_directory, JsonRouterWatchdogStateStore.FileName));
		}

		[Test]
		public void StateFile_IsStoredInExistingDataDirectory()
		{
			var store = new JsonRouterWatchdogStateStore();

			Assert.That(store.StateFilePath, Does.EndWith(Path.Combine("data", "router-watchdog.json")));
		}

		[Test]
		public async Task SavePolicy_IsPersistedAcrossStoreInstances()
		{
			var cooldownUntil = DateTimeOffset.Parse("2026-01-01T01:00:00+00:00");

			await CreateStore().SavePolicyAsync(3, cooldownUntil, CancellationToken.None);

			var state = await CreateStore().LoadAsync(CancellationToken.None);

			Assert.That(state.FailedReconnectAttempts, Is.EqualTo(3));
			Assert.That(state.CooldownUntil, Is.EqualTo(cooldownUntil));
		}

		[Test]
		public async Task PolicySave_PreservesPinnedHostKey()
		{
			const string fingerprint = "SHA256:ohD8VZEXGWo6Ez8GSEJQ9WpafgLFsOfLOtGGQCQo6Og";

			await CreateStore().SetKnownHostKeyFingerprintAsync(fingerprint, CancellationToken.None);
			await CreateStore().SavePolicyAsync(2, null, CancellationToken.None);

			var state = await CreateStore().LoadAsync(CancellationToken.None);

			Assert.That(state.KnownHostKeyFingerprint, Is.EqualTo(fingerprint));
			Assert.That(state.FailedReconnectAttempts, Is.EqualTo(2));
		}

		[Test]
		public async Task CorruptStateFile_ThrowsInsteadOfResettingProtection()
		{
			var store = CreateStore();

			File.WriteAllText(store.StateFilePath, "{ not json");

			await Assert.ThrowsAsync<RouterWatchdogStateException>(() => store.LoadAsync(CancellationToken.None));
		}

		[Test]
		public async Task WriteFailure_ThrowsInsteadOfSilentlyLosingState()
		{
			var store = CreateStore();

			// A directory at the final path makes the atomic file replacement fail.
			Directory.CreateDirectory(store.StateFilePath);

			var exception = await Assert.ThrowsAsync<RouterWatchdogStateException>(() =>
				store.SavePolicyAsync(1, null, CancellationToken.None));

			Assert.That(exception, Is.Not.Null);
			Assert.That(exception!.Message, Does.Contain(store.StateFilePath));
			Assert.That(exception.InnerException, Is.Not.Null);
		}

		[Test]
		public async Task MissingStateFile_LoadsEmptyState()
		{
			var state = await CreateStore().LoadAsync(CancellationToken.None);

			Assert.That(state.FailedReconnectAttempts, Is.Zero);
			Assert.That(state.CooldownUntil, Is.Null);
			Assert.That(state.KnownHostKeyFingerprint, Is.Null);
		}

		[Test]
		[UnsupportedOSPlatform("windows")]
		public async Task UnreadableStateFile_ThrowsAndBlocksTrustPreparation()
		{
			if (OperatingSystem.IsWindows())
			{
				Assert.Ignore("Unix file permissions are required for this test.");
			}

			var store = CreateStore();
			var cooldownUntil = DateTimeOffset.Parse("2026-01-01T01:00:00+00:00");

			await store.SavePolicyAsync(3, cooldownUntil, CancellationToken.None);
			await store.SetKnownHostKeyFingerprintAsync(
				"SHA256:ohD8VZEXGWo6Ez8GSEJQ9WpafgLFsOfLOtGGQCQo6Og", CancellationToken.None);

			File.SetUnixFileMode(store.StateFilePath, UnixFileMode.None);

			try
			{
				try
				{
					await File.ReadAllTextAsync(store.StateFilePath, CancellationToken.None);

					Assert.Ignore("This test user can read a mode-000 file, so permissions are not enforced.");
				}
				catch (UnauthorizedAccessException)
				{
				}

				await Assert.ThrowsAsync<RouterWatchdogStateException>(() =>
					store.LoadAsync(CancellationToken.None));

				var trust = new RouterHostKeyTrust(store);

				await Assert.ThrowsAsync<RouterWatchdogStateException>(() =>
					trust.PrepareAsync(null, CancellationToken.None));
			}
			finally
			{
				File.SetUnixFileMode(store.StateFilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
			}
		}

		[Test]
		[UnsupportedOSPlatform("windows")]
		public async Task InaccessibleParentDirectory_ThrowsAndPreservesOriginalState()
		{
			if (OperatingSystem.IsWindows())
			{
				Assert.Ignore("Unix directory permissions are required for this test.");
			}

			const string fingerprint = "SHA256:ohD8VZEXGWo6Ez8GSEJQ9WpafgLFsOfLOtGGQCQo6Og";
			var parentDirectory = Path.Combine(_directory, "protected");
			Directory.CreateDirectory(parentDirectory);

			var stateFilePath = Path.Combine(parentDirectory, JsonRouterWatchdogStateStore.FileName);
			var store = new JsonRouterWatchdogStateStore(stateFilePath);
			var cooldownUntil = DateTimeOffset.Parse("2026-01-01T01:00:00+00:00");

			await store.SavePolicyAsync(4, cooldownUntil, CancellationToken.None);
			await store.SetKnownHostKeyFingerprintAsync(fingerprint, CancellationToken.None);

			File.SetUnixFileMode(parentDirectory, UnixFileMode.None);

			try
			{
				try
				{
					await File.ReadAllTextAsync(stateFilePath, CancellationToken.None);

					Assert.Ignore("This test user can traverse a mode-000 directory, so permissions are not enforced.");
				}
				catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
				{
				}

				await Assert.ThrowsAsync<RouterWatchdogStateException>(() =>
					store.LoadAsync(CancellationToken.None));

				var trust = new RouterHostKeyTrust(store);

				await Assert.ThrowsAsync<RouterWatchdogStateException>(() =>
					trust.PrepareAsync(null, CancellationToken.None));
			}
			finally
			{
				File.SetUnixFileMode(parentDirectory,
					UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
			}

			var restored = await store.LoadAsync(CancellationToken.None);

			Assert.That(restored.FailedReconnectAttempts, Is.EqualTo(4));
			Assert.That(restored.CooldownUntil, Is.EqualTo(cooldownUntil));
			Assert.That(restored.KnownHostKeyFingerprint, Is.EqualTo(fingerprint));
		}
	}
}
