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
			var trust = new RouterHostKeyTrust(new ThrowingRouterHostKeyStore { FailWrite = true });

			var expectation = await trust.PrepareAsync(null, CancellationToken.None);

			await Assert.ThrowsAsync<RouterHostKeyStoreException>(() =>
				trust.EnsurePersistedAsync(expectation, Fingerprint, CancellationToken.None));
		}

		[Test]
		public async Task ExplicitFingerprint_PersistenceFailure_DoesNotBlockConfiguredTrust()
		{
			var trust = new RouterHostKeyTrust(new ThrowingRouterHostKeyStore { FailWrite = true });

			var expectation = await trust.PrepareAsync(Fingerprint, CancellationToken.None);
			var persisted = await trust.EnsurePersistedAsync(expectation, Fingerprint, CancellationToken.None);

			Assert.That(persisted, Is.False);
			Assert.That(expectation.ExpectedFingerprint, Is.EqualTo(Fingerprint));
		}

		[Test]
		public async Task ExplicitFingerprint_PersistenceFailure_LogsSingleWarningWithCause()
		{
			var logger = new RecordingLogger<RouterHostKeyTrust>();
			var trust = new RouterHostKeyTrust(new ThrowingRouterHostKeyStore { FailWrite = true }, logger);

			var expectation = await trust.PrepareAsync(Fingerprint, CancellationToken.None);
			var persisted = await trust.EnsurePersistedAsync(expectation, Fingerprint, CancellationToken.None);

			Assert.That(persisted, Is.False);
			var warning = logger.Entries.Single();
			Assert.That(warning.Level, Is.EqualTo(Microsoft.Extensions.Logging.LogLevel.Warning));
			Assert.That(warning.Message, Does.Contain("could not be persisted"));
			Assert.That(warning.Exception, Is.InstanceOf<RouterHostKeyStoreException>());
			Assert.That(warning.Exception!.InnerException, Is.InstanceOf<IOException>());
			Assert.That(warning.Exception.InnerException!.Message, Is.EqualTo("disk full"));
		}

		[Test]
		public async Task ExistingPinnedKey_IsNeverReplaced()
		{
			var trust = new RouterHostKeyTrust(new ThrowingRouterHostKeyStore { FailWrite = true });
			var expectation = new RouterHostKeyExpectation(null, Fingerprint);

			var persisted = await trust.EnsurePersistedAsync(expectation, "SHA256:different",
				CancellationToken.None);

			Assert.That(persisted, Is.True);
			Assert.That(expectation.StoredFingerprint, Is.EqualTo(Fingerprint));
		}

		[Test]
		public async Task CorruptState_FailsTrustPreparation()
		{
			var trust = new RouterHostKeyTrust(new ThrowingRouterHostKeyStore { FailRead = true });

			await Assert.ThrowsAsync<RouterHostKeyStoreException>(() =>
				trust.PrepareAsync(null, CancellationToken.None));
		}
	}

	public class RouterHostKeyStoreTests
	{
		private const string Fingerprint = "SHA256:ohD8VZEXGWo6Ez8GSEJQ9WpafgLFsOfLOtGGQCQo6Og";

		private string _directory = null!;

		[SetUp]
		public void SetUp()
		{
			_directory = Path.Combine(Path.GetTempPath(), "dddns-router-host-key-tests", Guid.NewGuid().ToString("N"));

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

		private JsonRouterHostKeyStore CreateStore()
		{
			return new JsonRouterHostKeyStore(
				Path.Combine(_directory, JsonRouterHostKeyStore.FileName));
		}

		[Test]
		public void StateFile_IsStoredInExistingDataDirectory()
		{
			var store = new JsonRouterHostKeyStore();

			Assert.That(store.StateFilePath, Does.EndWith(Path.Combine("data", "router-watchdog.json")));
		}

		[Test]
		public async Task Fingerprint_IsPersistedAcrossStoreInstances()
		{
			await CreateStore().SetKnownHostKeyFingerprintAsync(Fingerprint, CancellationToken.None);

			var stored = await CreateStore().GetKnownHostKeyFingerprintAsync(CancellationToken.None);

			Assert.That(stored, Is.EqualTo(Fingerprint));
		}

		[Test]
		public async Task LegacyFile_LoadsFingerprintAndIgnoresPolicyFields()
		{
			var store = CreateStore();

			File.WriteAllText(store.StateFilePath,
				$$"""
				{
				  "failed_reconnect_attempts": 4,
				  "cooldown_until": "2026-01-01T01:00:00+00:00",
				  "known_host_key_fingerprint": "{{Fingerprint}}"
				}
				""");

			var stored = await store.GetKnownHostKeyFingerprintAsync(CancellationToken.None);

			Assert.That(stored, Is.EqualTo(Fingerprint));
		}

		[Test]
		public async Task CorruptStateFile_ThrowsInsteadOfResettingProtection()
		{
			var store = CreateStore();

			File.WriteAllText(store.StateFilePath, "{ not json");

			await Assert.ThrowsAsync<RouterHostKeyStoreException>(() =>
				store.GetKnownHostKeyFingerprintAsync(CancellationToken.None));
		}

		[Test]
		public async Task WriteFailure_ThrowsInsteadOfSilentlyLosingState()
		{
			var store = CreateStore();

			// A directory at the final path makes the atomic file replacement fail.
			Directory.CreateDirectory(store.StateFilePath);

			var exception = await Assert.ThrowsAsync<RouterHostKeyStoreException>(() =>
				store.SetKnownHostKeyFingerprintAsync(Fingerprint, CancellationToken.None));

			Assert.That(exception, Is.Not.Null);
			Assert.That(exception!.Message, Does.Contain(store.StateFilePath));
			Assert.That(exception.InnerException, Is.Not.Null);
		}

		[Test]
		public async Task MissingStateFile_ReturnsNullFingerprint()
		{
			var fingerprint = await CreateStore().GetKnownHostKeyFingerprintAsync(CancellationToken.None);

			Assert.That(fingerprint, Is.Null);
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

			await store.SetKnownHostKeyFingerprintAsync(Fingerprint, CancellationToken.None);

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

				await Assert.ThrowsAsync<RouterHostKeyStoreException>(() =>
					store.GetKnownHostKeyFingerprintAsync(CancellationToken.None));

				var trust = new RouterHostKeyTrust(store);

				await Assert.ThrowsAsync<RouterHostKeyStoreException>(() =>
					trust.PrepareAsync(null, CancellationToken.None));
			}
			finally
			{
				File.SetUnixFileMode(store.StateFilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
			}
		}

		[Test]
		[UnsupportedOSPlatform("windows")]
		public async Task InaccessibleParentDirectory_ThrowsAndPreservesFingerprint()
		{
			if (OperatingSystem.IsWindows())
			{
				Assert.Ignore("Unix directory permissions are required for this test.");
			}

			var parentDirectory = Path.Combine(_directory, "protected");
			Directory.CreateDirectory(parentDirectory);

			var stateFilePath = Path.Combine(parentDirectory, JsonRouterHostKeyStore.FileName);
			var store = new JsonRouterHostKeyStore(stateFilePath);

			await store.SetKnownHostKeyFingerprintAsync(Fingerprint, CancellationToken.None);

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

				await Assert.ThrowsAsync<RouterHostKeyStoreException>(() =>
					store.GetKnownHostKeyFingerprintAsync(CancellationToken.None));

				var trust = new RouterHostKeyTrust(store);

				await Assert.ThrowsAsync<RouterHostKeyStoreException>(() =>
					trust.PrepareAsync(null, CancellationToken.None));
			}
			finally
			{
				File.SetUnixFileMode(parentDirectory,
					UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
			}

			var restored = await store.GetKnownHostKeyFingerprintAsync(CancellationToken.None);

			Assert.That(restored, Is.EqualTo(Fingerprint));
		}
	}
}
