using System.Net;
using DnsUpdater.Models;
using DnsUpdater.Services;
using DnsUpdater.Services.RouterWatchdog;
using Microsoft.Extensions.Logging.Abstractions;

namespace DnsUpdater.Tests.Services.RouterWatchdog
{
	public class IskratelRouterProviderTests
	{
		private const string InterfaceOutput =
			"35: ppp0.1: <POINTOPOINT,MULTICAST,NOARP,UP,LOWER_UP> mtu 1450 state UNKNOWN\n" +
			"    inet 100.127.131.212 peer 100.127.128.1/32 scope global ppp0.1\n";

		private sealed class FakeSshSessionFactory : IRouterSshSessionFactory
		{
			public List<string> Commands { get; } = [];

			public Dictionary<string, RouterCommandResult> Results { get; } = [];

			public Func<string, CancellationToken, Task<RouterCommandResult>>? Handler { get; set; }

			public Exception? OpenException { get; set; }

			public Task<IRouterSshSession> OpenAsync(CancellationToken cancellationToken)
			{
				if (OpenException != null)
				{
					return Task.FromException<IRouterSshSession>(OpenException);
				}

				return Task.FromResult<IRouterSshSession>(new FakeSshSession(this));
			}

			private sealed class FakeSshSession(FakeSshSessionFactory factory) : IRouterSshSession
			{
				public Task<RouterCommandResult> ExecuteAsync(string command, CancellationToken cancellationToken)
				{
					factory.Commands.Add(command);

					if (factory.Handler != null)
					{
						return factory.Handler(command, cancellationToken);
					}

					return Task.FromResult(factory.Results.TryGetValue(command, out var result)
						? result
						: RouterCommandResult.Failed("unexpected command"));
				}

				public ValueTask DisposeAsync()
				{
					return ValueTask.CompletedTask;
				}
			}
		}

		private static (IskratelRouterProvider Provider, FakeSshSessionFactory Sessions) CreateProvider(
			string wanInterface = "ppp0.1")
		{
			var settings = new RouterConnectionSettings
			{
				Type = RouterProviderTypes.IskratelRtGm3,
				Host = "router.test",
				Port = 22,
				Username = "user",
				Password = "secret",
				WanInterface = wanInterface
			};

			var sessions = new FakeSshSessionFactory();

			var provider = new IskratelRouterProvider(settings, sessions,
				NullLogger<IskratelRouterProvider>.Instance);

			return (provider, sessions);
		}

		private static string CompositeOutput(string? wanOutput, int? wanExitCode, string? pppOutput,
			int? pppExitCode, string? uptimeOutput, int? uptimeExitCode)
		{
			var lines = new List<string>
			{
				IskratelWanStatusParser.WanMarker
			};

			if (wanOutput != null)
			{
				lines.Add(wanOutput.TrimEnd('\n'));
			}

			if (wanExitCode != null)
			{
				lines.Add($"{IskratelWanStatusParser.WanExitMarker}{wanExitCode}");
			}

			if (pppExitCode != null)
			{
				lines.Add(IskratelWanStatusParser.PppMarker);

				if (pppOutput != null)
				{
					lines.Add(pppOutput.TrimEnd('\n'));
				}

				lines.Add($"{IskratelWanStatusParser.PppExitMarker}{pppExitCode}");
			}

			lines.Add(IskratelWanStatusParser.UptimeMarker);

			if (uptimeOutput != null)
			{
				lines.Add(uptimeOutput.TrimEnd('\n'));
			}

			if (uptimeExitCode != null)
			{
				lines.Add($"{IskratelWanStatusParser.UptimeExitMarker}{uptimeExitCode}");
			}

			return string.Join('\n', lines);
		}

		private static string ConnectedComposite(string wanInterface = "ppp0.1")
		{
			return CompositeOutput(InterfaceOutput, 0, "connected\n", 0, "12345.67 99999.00\n", 0);
		}

		[Test]
		public void BuildStatusCommand_ContainsDelimitedSections()
		{
			var command = IskratelRouterProvider.BuildStatusCommand("ppp0.1");

			Assert.That(command, Does.Contain($"echo {IskratelWanStatusParser.WanMarker}"));
			Assert.That(command, Does.Contain("ip -4 addr show dev ppp0.1"));
			Assert.That(command, Does.Contain($"echo {IskratelWanStatusParser.WanExitMarker}$?"));
			Assert.That(command, Does.Contain($"echo {IskratelWanStatusParser.PppMarker}"));
			Assert.That(command, Does.Contain("cat /var/run/ppp-1.status"));
			Assert.That(command, Does.Contain($"echo {IskratelWanStatusParser.PppExitMarker}$?"));
			Assert.That(command, Does.Contain($"echo {IskratelWanStatusParser.UptimeMarker}"));
			Assert.That(command, Does.Contain("cat /proc/uptime"));
			Assert.That(command, Does.Contain($"echo {IskratelWanStatusParser.UptimeExitMarker}$?"));
			Assert.That(command, Does.EndWith("exit 0"));
		}

		[Test]
		public async Task GetWanStatus_ReadsLocalAddressAndFirmwareStatusFile()
		{
			var (provider, sessions) = CreateProvider();
			var command = IskratelRouterProvider.BuildStatusCommand("ppp0.1");

			sessions.Results[command] = RouterCommandResult.Successful(ConnectedComposite());

			var result = await provider.GetWanStatusAsync(CancellationToken.None);

			Assert.That(result.Success, Is.True, result.Error);
			Assert.That(result.Data!.State, Is.EqualTo(WanConnectionState.Connected));
			Assert.That(result.Data.LocalAddress, Is.EqualTo(IPAddress.Parse("100.127.131.212")));
			Assert.That(result.Data.LocalAddress, Is.Not.EqualTo(IPAddress.Parse("100.127.128.1")));
			Assert.That(result.Data.Uptime, Is.EqualTo(TimeSpan.FromSeconds(12345.67)));
			Assert.That(sessions.Commands, Is.EqualTo(new[] { command }));
		}

		[Test]
		public async Task GetWanStatus_FirmwareDisconnectedStatus_OverridesStaleAddress()
		{
			var (provider, sessions) = CreateProvider();
			var command = IskratelRouterProvider.BuildStatusCommand("ppp0.1");

			sessions.Results[command] = RouterCommandResult.Successful(
				CompositeOutput(InterfaceOutput, 0, "disconnected\n", 0, "12345.67 99999.00\n", 0));

			var result = await provider.GetWanStatusAsync(CancellationToken.None);

			Assert.That(result.Success, Is.True, result.Error);
			Assert.That(result.Data!.State, Is.EqualTo(WanConnectionState.Disconnected));
		}

		[Test]
		public async Task GetWanStatus_MissingStatusFile_UsesInterfaceAddress()
		{
			var (provider, sessions) = CreateProvider();
			var command = IskratelRouterProvider.BuildStatusCommand("ppp0.1");

			sessions.Results[command] = RouterCommandResult.Successful(
				CompositeOutput(InterfaceOutput, 0, null, 1, "12345.67 99999.00\n", 0));

			var result = await provider.GetWanStatusAsync(CancellationToken.None);

			Assert.That(result.Success, Is.True, result.Error);
			Assert.That(result.Data!.State, Is.EqualTo(WanConnectionState.Connected));
			Assert.That(result.Data.Detail, Does.Contain("status file is unavailable"));
		}

		[Test]
		public async Task GetWanStatus_UptimeReadFailure_DoesNotInvalidateWanStatus()
		{
			var (provider, sessions) = CreateProvider();
			var command = IskratelRouterProvider.BuildStatusCommand("ppp0.1");

			sessions.Results[command] = RouterCommandResult.Successful(
				CompositeOutput(InterfaceOutput, 0, "connected\n", 0, null, 1));

			var result = await provider.GetWanStatusAsync(CancellationToken.None);

			Assert.That(result.Success, Is.True, result.Error);
			Assert.That(result.Data!.State, Is.EqualTo(WanConnectionState.Connected));
			Assert.That(result.Data.Uptime, Is.Null);
		}

		[Test]
		public async Task GetWanStatus_MalformedUptime_DoesNotInvalidateWanStatus()
		{
			var (provider, sessions) = CreateProvider();
			var command = IskratelRouterProvider.BuildStatusCommand("ppp0.1");

			sessions.Results[command] = RouterCommandResult.Successful(
				CompositeOutput(InterfaceOutput, 0, "connected\n", 0, "not-a-number\n", 0));

			var result = await provider.GetWanStatusAsync(CancellationToken.None);

			Assert.That(result.Success, Is.True, result.Error);
			Assert.That(result.Data!.State, Is.EqualTo(WanConnectionState.Connected));
			Assert.That(result.Data.Uptime, Is.Null);
		}

		[Test]
		public async Task GetWanStatus_DoesNotReadStatusFileForNonPppInterface()
		{
			var (provider, sessions) = CreateProvider("wan0");
			var command = IskratelRouterProvider.BuildStatusCommand("wan0");

			sessions.Results[command] = RouterCommandResult.Successful(
				CompositeOutput(InterfaceOutput, 0, null, null, "12345.67 99999.00\n", 0));

			await provider.GetWanStatusAsync(CancellationToken.None);

			Assert.That(sessions.Commands, Is.EqualTo(new[] { command }));
			Assert.That(command, Does.Not.Contain(IskratelWanStatusParser.PppMarker));
		}

		[Test]
		public async Task GetWanStatus_InterfaceCommandFailure_IsReturnedAsCommunicationFailure()
		{
			var (provider, sessions) = CreateProvider();
			var command = IskratelRouterProvider.BuildStatusCommand("ppp0.1");

			sessions.Results[command] = RouterCommandResult.Successful(
				CompositeOutput(null, 1, "connected\n", 0, "12345.67 99999.00\n", 0));

			var result = await provider.GetWanStatusAsync(CancellationToken.None);

			Assert.That(result.Success, Is.False);
			Assert.That(result.Error, Does.Contain("exited with status 1"));
		}

		[Test]
		public async Task GetWanStatus_ShutdownCancellation_IsPropagated()
		{
			var (provider, sessions) = CreateProvider();
			var commandStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

			sessions.Handler = async (_, cancellationToken) =>
			{
				commandStarted.TrySetResult();

				await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);

				return RouterCommandResult.Successful(string.Empty);
			};

			using var cancellationTokenSource = new CancellationTokenSource();

			var task = provider.GetWanStatusAsync(cancellationTokenSource.Token);

			await commandStarted.Task;

			cancellationTokenSource.Cancel();

			Assert.That(async () => await task, Throws.InstanceOf<OperationCanceledException>());
		}

		[Test]
		public async Task OpenFailure_PreservesInnerDiagnosticCauseAndRedactsPassword()
		{
			var (provider, sessions) = CreateProvider();
			sessions.OpenException = new RouterWatchdogStateException(
				"Failed to read router watchdog state from /app/data/router-watchdog.json.",
				new IOException("permission denied for secret"));

			var status = await provider.GetWanStatusAsync(CancellationToken.None);
			var reconnect = await provider.ReconnectWanAsync(CancellationToken.None);

			foreach (var error in new[] { status.Error, reconnect.Error })
			{
				Assert.That(error, Does.Contain("Failed to read router watchdog state"));
				Assert.That(error, Does.Contain("permission denied for ***"));
				Assert.That(error, Does.Not.Contain("secret"));
			}
		}

		[Test]
		public async Task Reconnect_DefinitiveCommandFailure_IsReturnedAsFailure()
		{
			var (provider, sessions) = CreateProvider();

			sessions.Results[IskratelRouterProvider.RebootCommand] =
				RouterCommandResult.Failed("permission denied");

			var result = await provider.ReconnectWanAsync(CancellationToken.None);

			Assert.That(result.Success, Is.False);
			Assert.That(result.Error, Does.Contain("permission denied"));
		}

		[Test]
		public async Task Reconnect_CommandTimeout_IsVerifiedRatherThanTreatedAsFailure()
		{
			var (provider, sessions) = CreateProvider();

			sessions.Results[IskratelRouterProvider.RebootCommand] =
				RouterCommandResult.TimedOut("The router command timed out after 15 seconds.");

			var result = await provider.ReconnectWanAsync(CancellationToken.None);

			Assert.That(result.Success, Is.True);
			Assert.That(sessions.Commands, Is.EqualTo(new[] { IskratelRouterProvider.RebootCommand }));
		}

		[Test]
		public async Task Reconnect_UsesVendorWrapperAndVerificationRemainsAuthoritative()
		{
			var (provider, sessions) = CreateProvider();

			sessions.Results[IskratelRouterProvider.RebootCommand] =
				RouterCommandResult.ConnectionClosed("The SSH connection was closed while executing the router command.");

			var result = await provider.ReconnectWanAsync(CancellationToken.None);

			Assert.That(result.Success, Is.True);
			Assert.That(sessions.Commands, Is.EqualTo(new[] { IskratelRouterProvider.RebootCommand }));
			Assert.That(IskratelRouterProvider.RebootCommand, Is.EqualTo("/etc/scripts/misc/nreboot.sh 5"));
		}
	}
}
