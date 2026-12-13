using DnsUpdater.Models;

namespace DnsUpdater.Services.RouterWatchdog
{
	/// <summary>
	/// Iskratel RT-GM-3 provider. Monitoring uses only commands verified on the
	/// hardware: <c>ip -4 addr show dev &lt;wan&gt;</c> and the firmware-specific
	/// PPP status file. Reconnection uses the vendor delayed reboot wrapper
	/// <c>/etc/scripts/misc/nreboot.sh 5</c>; no unverified PPP process or service
	/// manipulation is attempted.
	/// </summary>
	public class IskratelRouterProvider(RouterConnectionSettings settings,
		IRouterSshSessionFactory sessionFactory, ILogger<IskratelRouterProvider> logger) : IRouterProvider
	{
		public const string RebootCommand = "/etc/scripts/misc/nreboot.sh 5";

		/// <summary>Resolved settings, including provider defaults. Useful for diagnostics and tests.</summary>
		public RouterConnectionSettings ConnectionSettings => settings;

		public async Task<Result<WanStatus>> GetWanStatusAsync(CancellationToken cancellationToken)
		{
			IRouterSshSession session;

			try
			{
				session = await sessionFactory.OpenAsync(cancellationToken);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				return Result.CreateErrorResult<WanStatus>(Sanitize(ex.Message));
			}

			await using (session)
			{
				var commandResult = await session.ExecuteAsync(BuildStatusCommand(settings.WanInterface),
					cancellationToken);

				if (commandResult.Success == false)
				{
					return Result.CreateErrorResult<WanStatus>(Sanitize(commandResult.Error));
				}

				var status = IskratelWanStatusParser.ParseComposite(commandResult.Output);

				if (status.WanExitCode != 0)
				{
					return Result.CreateErrorResult<WanStatus>(status.WanExitCode is { } exitStatus
						? $"Router WAN status command exited with status {exitStatus}."
						: "Router WAN status response was incomplete.");
				}

				var (address, addressDetail) = IskratelWanStatusParser.ParseLocalAddress(status.WanOutput);

				var statusFilePath = IskratelWanStatusParser.GetPppStatusFilePath(settings.WanInterface);

				var pppStatus = status.PppExitCode == 0
					? IskratelWanStatusParser.ParsePppStatus(status.PppOutput)
					: WanConnectionState.Unknown;

				if (status.PppExitCode is not (null or 0))
				{
					logger.LogDebug("PPP status file {StatusFilePath} could not be read: exit {ExitCode}.",
						statusFilePath, status.PppExitCode);
				}

				var uptime = status.UptimeExitCode == 0
					? IskratelWanStatusParser.ParseUptime(status.UptimeOutput)
					: null;

				if (status.UptimeExitCode is not (null or 0))
				{
					logger.LogDebug("Router uptime could not be read: exit {ExitCode}.", status.UptimeExitCode);
				}

				if (pppStatus == WanConnectionState.Disconnected)
				{
					return Result.CreateSuccessResult(WanStatus.Disconnected(
						"The firmware reports that the PPP connection is not established.", uptime));
				}

				if (address == null)
				{
					return Result.CreateSuccessResult(pppStatus == WanConnectionState.Connected
						? WanStatus.Unknown("The PPP connection is up but no IPv4 address was parsed.", uptime)
						: WanStatus.Disconnected(addressDetail, uptime));
				}

				var detail = pppStatus == WanConnectionState.Unknown
					? "The PPP status file is unavailable; using the interface address."
					: null;

				return Result.CreateSuccessResult(WanStatus.Connected(address, detail, uptime));
			}
		}

		/// <summary>
		/// Builds one SSH command that returns the WAN interface, PPP status and
		/// uptime with delimiters so the watchdog can parse them from one bounded
		/// operation. Optional sections still report their own exit status.
		/// </summary>
		public static string BuildStatusCommand(string wanInterface)
		{
			var statusFilePath = IskratelWanStatusParser.GetPppStatusFilePath(wanInterface);

			var lines = new List<string>
			{
				$"echo {IskratelWanStatusParser.WanMarker}",
				$"ip -4 addr show dev {wanInterface}",
				$"echo {IskratelWanStatusParser.WanExitMarker}$?"
			};

			if (statusFilePath != null)
			{
				lines.Add($"echo {IskratelWanStatusParser.PppMarker}");
				lines.Add($"cat {statusFilePath}");
				lines.Add($"echo {IskratelWanStatusParser.PppExitMarker}$?");
			}

			lines.Add($"echo {IskratelWanStatusParser.UptimeMarker}");
			lines.Add("cat /proc/uptime");
			lines.Add($"echo {IskratelWanStatusParser.UptimeExitMarker}$?");
			lines.Add("exit 0");

			return string.Join('\n', lines);
		}
		public async Task<Result> ReconnectWanAsync(CancellationToken cancellationToken)
		{
			IRouterSshSession session;

			try
			{
				session = await sessionFactory.OpenAsync(cancellationToken);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				return Result.CreateErrorResult(Sanitize(ex.Message));
			}

			await using (session)
			{
				var result = await session.ExecuteAsync(RebootCommand, cancellationToken);

				switch (result.Outcome)
				{
					case RouterCommandOutcome.TimedOut:
					case RouterCommandOutcome.ConnectionClosed:
						// The reboot wrapper can keep the SSH channel open until the
						// command timeout and then close it. The WAN verification is
						// authoritative; do not report this expected outcome as a
						// command failure.
						logger.LogInformation(
							"Router reboot command ended with {Outcome}; verifying WAN state separately: {Error}",
							result.Outcome, Sanitize(result.Error));
						break;

					case RouterCommandOutcome.Failed:
						logger.LogWarning(
							"Router reboot command failed before an ambiguous disconnect: {Error}",
							Sanitize(result.Error));

						return Result.CreateErrorResult(Sanitize(result.Error));
				}

				return Result.CreateSuccessResult();
			}
		}

		private string Sanitize(string? value)
		{
			return ExceptionUtils.Redact(value, settings.Password);
		}
	}
}
