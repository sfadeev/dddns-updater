using System.Text;

namespace DnsUpdater.Services
{
	public static class ExceptionUtils
	{
		/// <summary>
		/// Removes known secret values from text that is about to be logged,
		/// persisted or sent in a notification.
		/// </summary>
		public static string Redact(string? value, params string?[] secrets)
		{
			var result = value ?? string.Empty;

			foreach (var secret in secrets)
			{
				if (string.IsNullOrEmpty(secret) == false)
				{
					result = result.Replace(secret, "***", StringComparison.Ordinal);
				}
			}

			return result;
		}

		public static string BuildMessage(Exception? ex)
		{
			var result = new StringBuilder();

			while (ex != null)
			{
				if (result.Length > 0) result.Append(" — ");
				
				result.AppendLine(ex.Message);	
				
				ex = ex.InnerException;
			}
			
			return result.ToString();
		}
	}
}