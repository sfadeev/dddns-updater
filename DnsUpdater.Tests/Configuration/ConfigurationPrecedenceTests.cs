using DnsUpdater.Configuration;
using DnsUpdater.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;

namespace DnsUpdater.Tests.Configuration
{
	public class ConfigurationPrecedenceTests
	{
		private const string EnvironmentPrefix = "DDDNS_PRECEDENCE_TEST_";
		private const string ValueEnvironmentVariable = EnvironmentPrefix + "Value";
		private const string ReconnectEnvironmentVariable = EnvironmentPrefix + "RouterWatchdog__ReconnectEnabled";
		private const string SettingsEnvironmentVariable = "Settings__BackupInterval";
		private const string SerilogEnvironmentVariable = "Serilog__MinimumLevel__Default";

		private string _directory = null!;

		[SetUp]
		public void SetUp()
		{
			_directory = Path.Combine(Path.GetTempPath(), "dddns-precedence-tests", Guid.NewGuid().ToString("N"));

			Directory.CreateDirectory(Path.Combine(_directory, "data"));
		}

		[TearDown]
		public void TearDown()
		{
			Environment.SetEnvironmentVariable(ValueEnvironmentVariable, null);
			Environment.SetEnvironmentVariable(ReconnectEnvironmentVariable, null);
			Environment.SetEnvironmentVariable(SettingsEnvironmentVariable, null);
			Environment.SetEnvironmentVariable(SerilogEnvironmentVariable, null);

			if (Directory.Exists(_directory))
			{
				Directory.Delete(_directory, true);
			}
		}

		private void WriteSettings(string appSettings, string appSettingsEnvironment, string? dataSettings = null)
		{
			File.WriteAllText(Path.Combine(_directory, "appsettings.json"), appSettings);
			File.WriteAllText(Path.Combine(_directory, "appsettings.Test.json"), appSettingsEnvironment);

			if (dataSettings != null)
			{
				File.WriteAllText(Path.Combine(_directory, "data", "settings.json"), dataSettings);
			}
			else
			{
				File.Delete(Path.Combine(_directory, "data", "settings.json"));
			}
		}

		private IConfiguration Build(string[]? args = null)
		{
			var builder = new ConfigurationBuilder()
				.SetBasePath(_directory)
				.AddJsonFile("appsettings.json")
				.AddJsonFile("appsettings.Test.json")
				.AddEnvironmentVariables(EnvironmentPrefix)
				.AddCommandLine(args ?? []);

			using var fileProvider = new PhysicalFileProvider(_directory);

			ConfigurationSetup.AddDataSettingsFile(builder, fileProvider, "./data/settings.json");

			return builder.Build();
		}

		[Test]
		public void CommandLine_OverridesEnvironmentDataAndAppSettings()
		{
			WriteSettings("""{"Value":"appsettings"}""", """{"Value":"appsettings-test"}""",
				"""{"Value":"data"}""");
			Environment.SetEnvironmentVariable(ValueEnvironmentVariable, "environment");

			var configuration = Build(["--Value", "command-line"]);

			Assert.That(configuration["Value"], Is.EqualTo("command-line"));
		}

		[Test]
		public void Environment_OverridesDataAndAppSettings()
		{
			WriteSettings("""{"Value":"appsettings"}""", """{"Value":"appsettings-test"}""",
				"""{"Value":"data"}""");
			Environment.SetEnvironmentVariable(ValueEnvironmentVariable, "environment");

			var configuration = Build();

			Assert.That(configuration["Value"], Is.EqualTo("environment"));
		}

		[Test]
		public void DataSettings_OverridesAppSettingsFiles()
		{
			WriteSettings("""{"Value":"appsettings"}""", """{"Value":"appsettings-test"}""",
				"""{"Value":"data"}""");

			var configuration = Build();

			Assert.That(configuration["Value"], Is.EqualTo("data"));
		}

		[Test]
		public void AppSettingsEnvironment_OverridesAppSettings()
		{
			WriteSettings("""{"Value":"appsettings"}""", """{"Value":"appsettings-test"}""");

			var configuration = Build();

			Assert.That(configuration["Value"], Is.EqualTo("appsettings-test"));
		}

		[Test]
		public void MissingDataSettingsFile_IsOptional()
		{
			WriteSettings("""{"Value":"appsettings"}""", """{"Value":"appsettings-test"}""");

			var configuration = Build();

			Assert.That(configuration["Value"], Is.EqualTo("appsettings-test"));
		}

		[Test]
		public void LegacyAppriseSection_DoesNotPreventOptionsBindingOrValidation()
		{
			WriteSettings("""{}""", """{}""",
				"""
				{
				  "Apprise": {
				    "ServiceUrl": "http://apprise.test/notify/",
				    "NotifyUrls": [ "tgram://bot-token/chat-id/" ]
				  },
				  "Settings": { "BaseUrl": "http://localhost:8080/" }
				}
				""");

			var configuration = Build();
			var options = configuration.GetSection(AppOptions.SectionName).Get<AppOptions>();
			var result = new AppOptionsValidator().Validate(null, options!);

			Assert.That(options, Is.Not.Null);
			Assert.That(options!.BaseUrl, Is.EqualTo("http://localhost:8080/"));
			Assert.That(result.Succeeded, Is.True);
			Assert.That(configuration["Apprise:ServiceUrl"], Is.EqualTo("http://apprise.test/notify/"));
		}

		[Test]
		public void Environment_OverridesDataSettingsForRouterWatchdog()
		{
			WriteSettings("""{}""", """{}""",
				"""{"RouterWatchdog":{"ReconnectEnabled":true}}""");
			Environment.SetEnvironmentVariable(ReconnectEnvironmentVariable, "false");

			var configuration = Build();

			Assert.That(configuration["RouterWatchdog:ReconnectEnabled"], Is.EqualTo("false"));
		}

		private WebApplicationBuilder CreateRealBuilder(string[]? args = null)
		{
			var builder = WebApplication.CreateBuilder(new WebApplicationOptions
			{
				Args = args ?? [],
				ContentRootPath = _directory,
				EnvironmentName = "Test"
			});

			ConfigurationSetup.AddDataSettingsFile(builder.Configuration,
				builder.Environment.ContentRootFileProvider, "./data/settings.json");

			return builder;
		}

		[Test]
		public void RealWebApplicationBuilder_DataSettingsOverrideBundledSettings()
		{
			WriteSettings(
				"""{"Probe":"appsettings","Settings":{"BackupInterval":"00:10:00"},"Serilog":{"MinimumLevel":{"Default":"bundled"}}}""",
				"""{"Probe":"appsettings-test"}""",
				"""{"Probe":"data","Settings":{"BackupInterval":"00:30:00"},"Serilog":{"MinimumLevel":{"Default":"data"}}}""");

			var builder = CreateRealBuilder();

			Assert.That(builder.Configuration["Probe"], Is.EqualTo("data"));
			Assert.That(builder.Configuration["Settings:BackupInterval"], Is.EqualTo("00:30:00"));
			Assert.That(builder.Configuration["Serilog:MinimumLevel:Default"], Is.EqualTo("data"));
		}

		[Test]
		public void RealWebApplicationBuilder_EnvironmentAndCommandLineOverrideDataSettings()
		{
			WriteSettings(
				"""{"Settings":{"BackupInterval":"00:10:00"},"Serilog":{"MinimumLevel":{"Default":"bundled"}}}""",
				"""{"Settings":{"BackupInterval":"00:20:00"}}""",
				"""{"Settings":{"BackupInterval":"00:30:00"},"Serilog":{"MinimumLevel":{"Default":"data"}}}""");

			Environment.SetEnvironmentVariable(SettingsEnvironmentVariable, "00:45:00");
			Environment.SetEnvironmentVariable(SerilogEnvironmentVariable, "environment");

			var environmentBuilder = CreateRealBuilder();

			Assert.That(environmentBuilder.Configuration["Settings:BackupInterval"], Is.EqualTo("00:45:00"));
			Assert.That(environmentBuilder.Configuration["Serilog:MinimumLevel:Default"], Is.EqualTo("environment"));

			var commandLineBuilder = CreateRealBuilder(
				["--Settings:BackupInterval", "00:50:00", "--Serilog:MinimumLevel:Default", "command-line"]);

			Assert.That(commandLineBuilder.Configuration["Settings:BackupInterval"], Is.EqualTo("00:50:00"));
			Assert.That(commandLineBuilder.Configuration["Serilog:MinimumLevel:Default"], Is.EqualTo("command-line"));
		}
	}
}
