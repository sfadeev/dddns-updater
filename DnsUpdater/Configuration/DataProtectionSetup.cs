using Microsoft.AspNetCore.DataProtection;

namespace DnsUpdater.Configuration
{
	/// <summary>
	/// Configures ASP.NET Core Data Protection to persist its key ring in the
	/// existing persistent data directory. Without this, keys are kept inside the
	/// container file system and every redeployment generates a new key ring,
	/// invalidating antiforgery tokens.
	/// </summary>
	public static class DataProtectionSetup
	{
		public const string ApplicationName = "dddns-updater";

		public const string KeysDirectoryName = "data-protection-keys";

		/// <summary>
		/// Persists Data Protection keys under
		/// <c>{dataDirectoryPath}/data-protection-keys</c>. The application name is
		/// fixed so the key ring stays valid when the content root path changes,
		/// for example between local runs and container images.
		/// </summary>
		public static IServiceCollection AddPersistentDataProtection(this IServiceCollection services,
			string dataDirectoryPath)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectoryPath);

			services
				.AddDataProtection()
				.SetApplicationName(ApplicationName)
				.PersistKeysToFileSystem(new DirectoryInfo(GetKeysDirectoryPath(dataDirectoryPath)));

			return services;
		}

		public static string GetKeysDirectoryPath(string dataDirectoryPath)
		{
			return Path.GetFullPath(Path.Combine(dataDirectoryPath, KeysDirectoryName));
		}
	}
}
