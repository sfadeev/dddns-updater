using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.FileProviders;

namespace DnsUpdater.Configuration
{
	/// <summary>
	/// Builds the application configuration source order explicitly:
	/// appsettings.json, appsettings.{Environment}.json, data/settings.json,
	/// environment variables, then command-line arguments. Existing host sources
	/// (for example user secrets in Development) stay in place; only the data file
	/// is inserted below environment variables and command-line arguments.
	/// </summary>
	public static class ConfigurationSetup
	{
		public static void AddDataSettingsFile(IConfigurationBuilder configuration,
			IFileProvider contentRootFileProvider, string path)
		{
			var source = new JsonConfigurationSource
			{
				FileProvider = contentRootFileProvider,
				Path = path,
				Optional = true,
				ReloadOnChange = true
			};

			var sources = configuration.Sources;

			// WebApplication.CreateBuilder places host-level environment and
			// command-line sources before its appsettings JSON sources. Insert the
			// data file after the last appsettings JSON source, so bundled settings
			// cannot override it, while application environment variables and
			// command-line arguments still win.
			var insertAt = sources.Count;

			for (var i = sources.Count - 1; i >= 0; i--)
			{
				if (sources[i] is JsonConfigurationSource)
				{
					insertAt = i + 1;

					break;
				}
			}

			sources.Insert(insertAt, source);
		}
	}
}
