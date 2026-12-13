using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace DnsUpdater.Services
{
	public interface IMessageSender
	{
		Task<bool> Send(string message, MessageType messageType, CancellationToken cancellationToken);
	}
	
	public class Message
	{
		public string[]? Urls { get; set; }
		
		public string? Title { get; set; }
		
		public string? Body { get; set; }
		
		public string? Type { get; set; }
		
		public string? Format { get; set; }
	}
	
	public enum MessageType
	{
		Info,
		Success,
		Warning,
		Failure
	}

	public class AppriseOptions : IConfigOptions
	{
		public static string SectionName => "Apprise";

		public string? ServiceUrl { get; set; }
		
		public string[]? NotifyUrls { get; set; }
	}
	
	public class AppriseMessageSender(ILogger<AppriseMessageSender> logger,
		IOptions<AppriseOptions> options, IHttpClientFactory httpClientFactory) : IMessageSender
	{
		private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
		
		public async Task<bool> Send(string message, MessageType messageType, CancellationToken cancellationToken)
		{
			try
			{
				var settings = options.Value;
				
				if (settings?.ServiceUrl == null)
				{
					logger.LogDebug("Apprise notifications is not configured, message not sent.\n{Message}", message);
					
					return false;
				}
				
				var icon = messageType switch
				{
					MessageType.Success => "🟢",
					MessageType.Warning => "🟡",
					MessageType.Failure => "🔴",
					_ => string.Empty
				};

				var title = icon + " " + Assembly.GetEntryAssembly()?.GetName().Name + " @ " + Environment.MachineName;
				
				var bodyJson = JsonSerializer.Serialize(new Message
				{
					Urls = settings.NotifyUrls,
					Title = title,
					Body = message,
					Type = messageType.ToString().ToLower(),
					Format = "markdown"
				}, JsonOptions);
				
				var content = new StringContent(bodyJson, System.Text.Encoding.UTF8,  "application/json");
			
				var httpClient = httpClientFactory.CreateClient("Apprise");

				var result = await httpClient.PostAsync(settings.ServiceUrl, content, cancellationToken);

				result.EnsureSuccessStatusCode();
			
				return true;
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				logger.LogInformation("Apprise notification was cancelled during shutdown.\n{Message}", message);

				return false;
			}
			catch (TaskCanceledException)
			{
				logger.LogWarning("Apprise notification timed out.\n{Message}", message);

				return false;
			}
			catch (Exception ex)
			{
				logger.LogError(ex, "Failed to send message:\n{Message}", message);
				
				return false;
			}
		}
	}
}