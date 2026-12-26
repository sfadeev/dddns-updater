using System.Net;
using DnsUpdater.Models;
using DnsUpdater.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DnsUpdater.Tests.Services
{
	[NonParallelizable]
	public class JsonUpdateStorageTests
	{
		private string _originalWorkingDirectory = null!;
		private string _testDirectory = null!;

		[SetUp]
		public void SetUp()
		{
			_originalWorkingDirectory = Directory.GetCurrentDirectory();
			_testDirectory = Path.Combine(Path.GetTempPath(), "dddns-json-update-storage-tests",
				Guid.NewGuid().ToString("N"));

			Directory.CreateDirectory(Path.Combine(_testDirectory, "data"));
			Directory.SetCurrentDirectory(_testDirectory);
		}

		[TearDown]
		public void TearDown()
		{
			Directory.SetCurrentDirectory(_originalWorkingDirectory);

			if (Directory.Exists(_testDirectory))
			{
				Directory.Delete(_testDirectory, true);
			}
		}

		[Test]
		public async Task JsonUpdateStorage_QueryAndUpdate_ShouldBeConsistent()
		{
			// arrange
			const int domainsCount = 3;
			var options = new AppOptions { MaxUpdatesPerDomain = 5 };
			var updatesCount = 64 * options.MaxUpdatesPerDomain;
			
			var cancellationToken = new CancellationTokenSource().Token;
			var appOptions = Options.Create(options);
			var storage = new JsonUpdateStorage(NullLogger<JsonUpdateStorage>.Instance, appOptions);

			// act
			await Task.WhenAll(Enumerable.Range(0, updatesCount).Select(x =>
			{
				return Task.Run(() => StoreQueryAction(x), cancellationToken);
			}));
			
			var result = await storage.Query(cancellationToken);
			
			// assert
			Assert.That(result, Is.Not.Null);
			
			var records = result.Records.Where(x => x.Domain.StartsWith("domain-") && x.Domain.EndsWith(".tld")).ToList();
			Assert.That(records, Has.Count.EqualTo(domainsCount));

			for (var d = 0; d < domainsCount; d++)
			{
				Assert.That(records[d].Updates, Has.Count.EqualTo(options.MaxUpdatesPerDomain));
			}

            return;

			async Task StoreQueryAction(int i)
			{
				if (i % 7 == 0)
				{
					var domain = $"domain-{i % domainsCount}.tld";
					var ip = IPAddress.Parse($"127.0.0.{i % 256}");

					var updates = await storage.Store(domain, ip, "dns_provider", true, null, cancellationToken);
						
					Assert.That(updates, Is.Not.Null);
				}
				else
				{
					var updates = await storage.Query(cancellationToken);
						
					Assert.That(updates, Is.Not.Null);
				}
			}
		}

		[Test]
		public async Task JsonUpdateStorage_Backup_ShouldWork()
		{
			// arrange
			var cancellationToken = new CancellationTokenSource().Token;
			var appOptions = Options.Create(new AppOptions { MaxBackups = 2 });
			var storage = new JsonUpdateStorage(NullLogger<JsonUpdateStorage>.Instance, appOptions);
			
			// act
			var result = await storage.Backup(BackupMode.Force, cancellationToken);
			
			// assert
			Assert.That(result, Is.Not.Null);
			Assert.That(result.Success, Is.True);
			Assert.That(result.Data, Is.Not.Null);
		}

		[Test]
		public async Task JsonUpdateStorage_AutoBackup_WhenOnlySettingsChanged_ShouldCreateBackup()
		{
			// arrange
			var settingsPath = Path.GetFullPath(Program.ConfigFilePath);
			var updatesPath = Path.GetFullPath(new AppOptions().UpdatesFilePath);
			var dataDirectory = Path.GetDirectoryName(settingsPath)!;
			var existingBackupPath = Path.Combine(dataDirectory, "backup-existing.zip");

			var now = DateTime.Now;

			File.WriteAllText(settingsPath, "{}");
			File.WriteAllText(updatesPath, "{}");
			File.WriteAllBytes(existingBackupPath, []);

			File.SetLastWriteTime(updatesPath, now.AddHours(-2));
			File.SetLastWriteTime(settingsPath, now.AddMinutes(-30));
			File.SetLastWriteTime(existingBackupPath, now.AddHours(-1));

			var storage = new JsonUpdateStorage(NullLogger<JsonUpdateStorage>.Instance,
				Options.Create(new AppOptions()));

			// act
			var result = await storage.Backup(BackupMode.Auto, CancellationToken.None);

			// assert
			Assert.That(result.Success, Is.True);
			Assert.That(result.Data, Is.Not.Null);
			Assert.That(result.Data!.Name, Is.Not.EqualTo("backup-existing.zip"));
			Assert.That(Directory.GetFiles(dataDirectory, "backup*.zip"), Has.Length.EqualTo(2));
		}

		[Test]
		public async Task JsonUpdateStorage_AutoBackup_WhenConfigsAreOlderThanLastBackup_ShouldNotCreateBackup()
		{
			// arrange
			var settingsPath = Path.GetFullPath(Program.ConfigFilePath);
			var updatesPath = Path.GetFullPath(new AppOptions().UpdatesFilePath);
			var dataDirectory = Path.GetDirectoryName(settingsPath)!;
			var existingBackupPath = Path.Combine(dataDirectory, "backup-existing.zip");

			var now = DateTime.Now;

			File.WriteAllText(settingsPath, "{}");
			File.WriteAllText(updatesPath, "{}");
			File.WriteAllBytes(existingBackupPath, []);

			File.SetLastWriteTime(settingsPath, now.AddHours(-3));
			File.SetLastWriteTime(updatesPath, now.AddHours(-2));
			File.SetLastWriteTime(existingBackupPath, now.AddHours(-1));

			var storage = new JsonUpdateStorage(NullLogger<JsonUpdateStorage>.Instance,
				Options.Create(new AppOptions()));

			// act
			var result = await storage.Backup(BackupMode.Auto, CancellationToken.None);

			// assert
			Assert.That(result.Success, Is.False);
			Assert.That(Directory.GetFiles(dataDirectory, "backup*.zip"), Has.Length.EqualTo(1));
		}

		[Test]
		public async Task JsonUpdateStorage_AutoBackup_WhenConfigsAreMissing_ShouldNotCreateBackup()
		{
			// arrange
			var storage = new JsonUpdateStorage(NullLogger<JsonUpdateStorage>.Instance,
				Options.Create(new AppOptions()));

			// act
			var result = await storage.Backup(BackupMode.Auto, CancellationToken.None);

			// assert
			Assert.That(result.Success, Is.False);
			Assert.That(Directory.GetFiles(_testDirectory, "backup*.zip", SearchOption.AllDirectories), Is.Empty);
		}
	}
}