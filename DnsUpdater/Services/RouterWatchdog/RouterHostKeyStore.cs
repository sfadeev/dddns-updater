using System.Text.Json;
using System.Text.Json.Serialization;

namespace DnsUpdater.Services.RouterWatchdog
{
	/// <summary>
	/// Host key state could not be read or written. New SSH trust must not proceed
	/// without durable state.
	/// </summary>
	public sealed class RouterHostKeyStoreException(string message, Exception? innerException = null)
		: Exception(message, innerException);

	public interface IRouterHostKeyStore
	{
		Task<string?> GetKnownHostKeyFingerprintAsync(CancellationToken cancellationToken);

		Task SetKnownHostKeyFingerprintAsync(string fingerprint, CancellationToken cancellationToken);
	}

	/// <summary>
	/// Stores the pinned SSH host key fingerprint in the existing persistent data
	/// directory next to <c>data/settings.json</c>. No additional configuration or
	/// volume is needed. Missing state is treated as a new installation; corrupt or
	/// unreadable state fails closed.
	/// </summary>
	public class JsonRouterHostKeyStore : IRouterHostKeyStore
	{
		public const string FileName = "router-watchdog.json";

		private readonly AsyncLock _lock = new();
		private readonly string _stateFilePath;

		private readonly JsonSerializerOptions _jsonOptions = new()
		{
			WriteIndented = true,
			PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
			DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault
		};

		public JsonRouterHostKeyStore()
			: this(GetDefaultStateFilePath())
		{
		}

		public JsonRouterHostKeyStore(string stateFilePath)
		{
			_stateFilePath = Path.GetFullPath(stateFilePath);
		}

		public string StateFilePath => _stateFilePath;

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

		private async Task<PersistedHostKeyState> ReadUnsafeAsync(CancellationToken cancellationToken)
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
				return new PersistedHostKeyState();
			}
			catch (DirectoryNotFoundException)
			{
				return new PersistedHostKeyState();
			}
			catch (Exception ex)
			{
				throw new RouterHostKeyStoreException(
					$"Failed to read router host key state from {StateFilePath}.", ex);
			}

			try
			{
				return JsonSerializer.Deserialize<PersistedHostKeyState>(content, _jsonOptions)
					?? throw new JsonException("The state document is empty.");
			}
			catch (JsonException ex)
			{
				throw new RouterHostKeyStoreException(
					$"Router host key state at {StateFilePath} is corrupt and cannot be trusted.", ex);
			}
		}

		private async Task WriteUnsafeAsync(PersistedHostKeyState state, CancellationToken cancellationToken)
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
				throw new RouterHostKeyStoreException(
					$"Failed to persist router host key state to {StateFilePath}.", ex);
			}
		}

		private sealed class PersistedHostKeyState
		{
			public string? KnownHostKeyFingerprint { get; set; }
		}
	}
}
