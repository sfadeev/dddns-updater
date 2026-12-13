using System.Text.Json;
using System.Text.Json.Serialization;

namespace DnsUpdater.Services.RouterWatchdog
{
	/// <summary>
	/// Persisted watchdog policy state. Keeping the failed attempt counter and the
	/// cooldown deadline on disk prevents an application restart from trivially
	/// resetting the reconnection limit.
	/// </summary>
	public sealed class RouterWatchdogState
	{
		public int FailedReconnectAttempts { get; set; }

		public DateTimeOffset? CooldownUntil { get; set; }

		public string? KnownHostKeyFingerprint { get; set; }
	}

	/// <summary>
	/// State could not be read or written. Reconnection and new SSH trust must not
	/// proceed without durable state.
	/// </summary>
	public sealed class RouterWatchdogStateException(string message, Exception? innerException = null)
		: Exception(message, innerException);

	public interface IRouterWatchdogStateStore
	{
		Task<RouterWatchdogState> LoadAsync(CancellationToken cancellationToken);

		Task SavePolicyAsync(int failedReconnectAttempts, DateTimeOffset? cooldownUntil,
			CancellationToken cancellationToken);

		Task<string?> GetKnownHostKeyFingerprintAsync(CancellationToken cancellationToken);

		Task SetKnownHostKeyFingerprintAsync(string fingerprint, CancellationToken cancellationToken);
	}

	/// <summary>
	/// Stores watchdog state in the existing persistent data directory next to
	/// <c>data/settings.json</c>. No additional configuration or volume is needed.
	/// Missing state is treated as a new installation; corrupt or unreadable state
	/// fails closed.
	/// </summary>
	public class JsonRouterWatchdogStateStore : IRouterWatchdogStateStore
	{
		public const string FileName = "router-watchdog.json";

		private readonly AsyncLock _lock = new();
		private readonly ILogger<JsonRouterWatchdogStateStore> _logger;
		private readonly string _stateFilePath;

		private readonly JsonSerializerOptions _jsonOptions = new()
		{
			WriteIndented = true,
			PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
			DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault
		};

		public JsonRouterWatchdogStateStore(ILogger<JsonRouterWatchdogStateStore> logger)
			: this(logger, GetDefaultStateFilePath())
		{
		}

		public JsonRouterWatchdogStateStore(ILogger<JsonRouterWatchdogStateStore> logger, string stateFilePath)
		{
			_logger = logger;
			_stateFilePath = Path.GetFullPath(stateFilePath);
		}

		public string StateFilePath => _stateFilePath;

		public async Task<RouterWatchdogState> LoadAsync(CancellationToken cancellationToken)
		{
			using (await _lock.LockAsync(cancellationToken))
			{
				return await ReadUnsafeAsync(cancellationToken);
			}
		}

		public async Task SavePolicyAsync(int failedReconnectAttempts, DateTimeOffset? cooldownUntil,
			CancellationToken cancellationToken)
		{
			using (await _lock.LockAsync(cancellationToken))
			{
				var state = await ReadUnsafeAsync(cancellationToken);

				state.FailedReconnectAttempts = failedReconnectAttempts;
				state.CooldownUntil = cooldownUntil;

				await WriteUnsafeAsync(state, cancellationToken);
			}
		}

		public async Task<string?> GetKnownHostKeyFingerprintAsync(CancellationToken cancellationToken)
		{
			using (await _lock.LockAsync(cancellationToken))
			{
				var state = await ReadUnsafeAsync(cancellationToken);

				return state.KnownHostKeyFingerprint;
			}
		}

		public async Task SetKnownHostKeyFingerprintAsync(string fingerprint, CancellationToken cancellationToken)
		{
			using (await _lock.LockAsync(cancellationToken))
			{
				var state = await ReadUnsafeAsync(cancellationToken);

				state.KnownHostKeyFingerprint = fingerprint;

				await WriteUnsafeAsync(state, cancellationToken);
			}
		}

		private static string GetDefaultStateFilePath()
		{
			var settingsPath = Path.GetFullPath(DnsUpdater.Program.ConfigFilePath);
			var directory = Path.GetDirectoryName(settingsPath) ?? Directory.GetCurrentDirectory();

			return Path.Combine(directory, FileName);
		}

		private async Task<RouterWatchdogState> ReadUnsafeAsync(CancellationToken cancellationToken)
		{
			string content;

			try
			{
				// Do not use File.Exists: it returns false for inaccessible paths,
				// which must not be mistaken for a fresh installation.
				content = await File.ReadAllTextAsync(StateFilePath, cancellationToken);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (FileNotFoundException)
			{
				return new RouterWatchdogState();
			}
			catch (DirectoryNotFoundException)
			{
				return new RouterWatchdogState();
			}
			catch (Exception ex)
			{
				throw new RouterWatchdogStateException(
					$"Failed to read router watchdog state from {StateFilePath}.", ex);
			}

			try
			{
				return JsonSerializer.Deserialize<RouterWatchdogState>(content, _jsonOptions)
					?? throw new JsonException("The state document is empty.");
			}
			catch (JsonException ex)
			{
				throw new RouterWatchdogStateException(
					$"Router watchdog state at {StateFilePath} is corrupt and cannot be trusted.", ex);
			}
		}

		private async Task WriteUnsafeAsync(RouterWatchdogState state, CancellationToken cancellationToken)
		{
			try
			{
				var directory = Path.GetDirectoryName(StateFilePath);

				if (string.IsNullOrEmpty(directory) == false)
				{
					Directory.CreateDirectory(directory);
				}

				var json = JsonSerializer.Serialize(state, _jsonOptions);
				var temporaryPath = StateFilePath + ".tmp";

				await File.WriteAllTextAsync(temporaryPath, json, cancellationToken);
				File.Move(temporaryPath, StateFilePath, true);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "Failed to write router watchdog state to {Path}.", StateFilePath);

				throw new RouterWatchdogStateException(
					$"Failed to persist router watchdog state to {StateFilePath}.", ex);
			}
		}
	}
}
