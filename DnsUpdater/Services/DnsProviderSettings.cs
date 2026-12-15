namespace DnsUpdater.Services
{
	public class DnsProviderSettings
	{
		public required string Provider { get; init; }
	
		public string? Username { get; init; }
	
		public string? Password { get; init; }
	
		public string? ClientId { get; init; }
	
		public string? ClientSecret { get; init; }
	
		public string[]? Domains { get; init; }

		public IConfigurationSection? ConfigurationSection { get; set; }
	}
}
