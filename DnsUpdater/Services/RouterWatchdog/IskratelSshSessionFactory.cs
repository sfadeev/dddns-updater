using DnsUpdater.Models;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace DnsUpdater.Services.RouterWatchdog
{
	/// <summary>
	/// A bounded SSH command session. Each watchdog operation opens a short-lived
	/// connection so a hung channel cannot block later checks indefinitely.
	/// </summary>
	public enum RouterCommandOutcome
	{
		Success = 0,
		TimedOut = 1,
		ConnectionClosed = 2,
		Failed = 3
	}

	public sealed record RouterCommandResult(RouterCommandOutcome Outcome, string? Output, string? Error)
	{
		public bool Success => Outcome == RouterCommandOutcome.Success;

		public static RouterCommandResult Successful(string output)
		{
			return new RouterCommandResult(RouterCommandOutcome.Success, output, null);
		}

		public static RouterCommandResult TimedOut(string error)
		{
			return new RouterCommandResult(RouterCommandOutcome.TimedOut, null, error);
		}

		public static RouterCommandResult ConnectionClosed(string error)
		{
			return new RouterCommandResult(RouterCommandOutcome.ConnectionClosed, null, error);
		}

		public static RouterCommandResult Failed(string error)
		{
			return new RouterCommandResult(RouterCommandOutcome.Failed, null, error);
		}
	}

	public interface IRouterSshSession : IAsyncDisposable
	{
		Task<RouterCommandResult> ExecuteAsync(string command, CancellationToken cancellationToken);
	}

	public interface IRouterSshSessionFactory
	{
		Task<IRouterSshSession> OpenAsync(CancellationToken cancellationToken);
	}

	/// <summary>
	/// Creates SSH connections for the Iskratel RT-GM-3. The legacy key exchange
	/// and host key algorithms required by the firmware are added only to this
	/// connection, never globally. Host key verification is mandatory: the
	/// configured fingerprint is required, or the first successful connection pins
	/// the key in the watchdog state file (trust on first use).
	/// </summary>
	public sealed class IskratelSshSessionFactory(RouterConnectionSettings settings,
		IRouterWatchdogStateStore stateStore, ILogger<IskratelSshSessionFactory> logger)
		: IRouterSshSessionFactory
	{
		private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);
		private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(15);
		private static readonly TimeSpan ChannelCloseTimeout = TimeSpan.FromSeconds(5);

		private readonly RouterHostKeyTrust _hostKeyTrust = new(stateStore);

		public async Task<IRouterSshSession> OpenAsync(CancellationToken cancellationToken)
		{
			var username = settings.Username;
			var password = settings.Password;

			if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(password))
			{
				throw new InvalidOperationException(
					"The Iskratel router provider requires RouterWatchdog:Router:Username and Router:Password.");
			}

			var expectation = await _hostKeyTrust.PrepareAsync(settings.HostKeyFingerprint, cancellationToken);

			var observedFingerprint = (string?)null;
			var hostKeyRejected = false;

			var connectionInfo = new Renci.SshNet.ConnectionInfo(settings.Host, settings.Port, username,
				new PasswordAuthenticationMethod(username, password))
			{
				Timeout = ConnectTimeout,
				ChannelCloseTimeout = ChannelCloseTimeout
			};

			// The RT-GM-3 firmware only offers diffie-hellman-group14-sha1 and
			// ssh-rsa. SSH.NET 2025.1.0 ships these legacy algorithms as opt-in
			// entries in the per-connection defaults; verify they are present and
			// drop the weaker SHA-1 alternatives we do not need. Nothing here
			// changes process-wide SSH settings.
			connectionInfo.KeyExchangeAlgorithms.Remove("diffie-hellman-group1-sha1");
			connectionInfo.KeyExchangeAlgorithms.Remove("diffie-hellman-group-exchange-sha1");

			if (connectionInfo.KeyExchangeAlgorithms.ContainsKey("diffie-hellman-group14-sha1") == false
			    || connectionInfo.HostKeyAlgorithms.ContainsKey("ssh-rsa") == false)
			{
				throw new InvalidOperationException(
					"The installed SSH library does not provide the legacy algorithms required by the Iskratel RT-GM-3.");
			}

			var client = new SshClient(connectionInfo);

			client.HostKeyReceived += (_, args) =>
			{
				observedFingerprint = RouterHostKeyVerifier.Format(args.FingerPrintSHA256);

				if (expectation.ExpectedFingerprint == null)
				{
					// Trust on first use. The fingerprint is persisted after a
					// successful connection and enforced on every later connection.
					args.CanTrust = true;
					return;
				}

				args.CanTrust = RouterHostKeyVerifier.Matches(expectation.ExpectedFingerprint, observedFingerprint);
				hostKeyRejected = args.CanTrust == false;
			};

			try
			{
				using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

				connectTimeout.CancelAfter(ConnectTimeout);

				await client.ConnectAsync(connectTimeout.Token);

				if (expectation.StoredFingerprint == null)
				{
					if (observedFingerprint == null)
					{
						throw new InvalidOperationException("The router did not present an SSH host key.");
					}

					var persisted = await _hostKeyTrust.EnsurePersistedAsync(expectation, observedFingerprint,
						cancellationToken);

					if (persisted && expectation.ConfiguredFingerprint == null)
					{
						logger.LogWarning(
							"Router SSH host key was not configured and has been pinned on first use: {Fingerprint}. " +
							"Verify this fingerprint against the router and configure Router.HostKeyFingerprint to make trust explicit.",
							observedFingerprint);
					}
					else if (persisted)
					{
						logger.LogInformation("Persisted configured router SSH host key {Fingerprint}.",
							observedFingerprint);
					}
					else
					{
						logger.LogWarning(
							"Configured router SSH host key could not be persisted to the watchdog state file; " +
							"trust is still taken from Router.HostKeyFingerprint.");
					}
				}

				return new IskratelSshSession(client);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				client.Dispose();

				throw;
			}
			catch (OperationCanceledException ex)
			{
				client.Dispose();

				throw new InvalidOperationException(
					$"Timed out after {ConnectTimeout.TotalSeconds:0} seconds while connecting to router " +
					$"{settings.Host}:{settings.Port}.", ex);
			}
			catch (Exception ex)
			{
				client.Dispose();

				var reason = hostKeyRejected
					? $"{RouterCommunicationErrors.HostKeyVerificationFailed} for {settings.Host}:{settings.Port}. " +
					  $"Expected {expectation.ExpectedFingerprint ?? "(none)"}, received {observedFingerprint ?? "(none)"}. " +
					  "The trusted key is never replaced automatically. If the router was legitimately replaced or reset, " +
					  "remove the pinned key from the watchdog state file or update RouterWatchdog:Router:HostKeyFingerprint."
					: $"Failed to connect to router {settings.Host}:{settings.Port}.";

				throw new InvalidOperationException(
					reason + " " + ExceptionUtils.Redact(ex.Message, settings.Password), ex);
			}
		}

		private sealed class IskratelSshSession(SshClient client) : IRouterSshSession
		{
			public async Task<RouterCommandResult> ExecuteAsync(string command, CancellationToken cancellationToken)
			{
				using var commandTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

				commandTimeout.CancelAfter(CommandTimeout);

				try
				{
					using var sshCommand = client.CreateCommand(command);

					sshCommand.CommandTimeout = CommandTimeout;

					await sshCommand.ExecuteAsync(commandTimeout.Token);

					var output = sshCommand.Result ?? string.Empty;

					if (sshCommand.ExitStatus is { } exitStatus && exitStatus != 0)
					{
						return RouterCommandResult.Failed(
							$"Router command exited with status {exitStatus}.");
					}

					return RouterCommandResult.Successful(output);
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
				{
					throw;
				}
				catch (OperationCanceledException)
				{
					return RouterCommandResult.TimedOut(
						$"The router command timed out after {CommandTimeout.TotalSeconds:0} seconds.");
				}
				catch (SshConnectionException)
				{
					// Expected during a router reboot. The watchdog verifies the
					// WAN state separately and never treats this as success proof.
					return RouterCommandResult.ConnectionClosed(
						"The SSH connection was closed while executing the router command.");
				}
				catch (SshOperationTimeoutException)
				{
					return RouterCommandResult.TimedOut("The router command timed out.");
				}
				catch (Exception ex)
				{
					return RouterCommandResult.Failed(
						"Failed to execute the router command: " + ExceptionUtils.Redact(ex.Message));
				}
			}

			public ValueTask DisposeAsync()
			{
				try
				{
					if (client.IsConnected)
					{
						client.Disconnect();
					}
				}
				catch
				{
					// The connection may already be gone, for example after reboot.
				}
				finally
				{
					client.Dispose();
				}

				return ValueTask.CompletedTask;
			}
		}
	}
}
