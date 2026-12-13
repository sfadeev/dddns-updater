using System.Net;
using System.Text.Json;
using DnsUpdater.Models;
using DnsUpdater.Services.RouterWatchdog;
using Microsoft.Extensions.Logging.Abstractions;

namespace DnsUpdater.Tests.Services.RouterWatchdog
{
	public class KeeneticRouterProviderTests
	{
		private const string ConnectedInterfaceJson =
			"{\"id\":\"PPPoE0\",\"type\":\"PPPoE\",\"link\":\"up\",\"connected\":\"yes\",\"state\":\"up\"," +
			"\"address\":\"100.64.0.10\",\"global\":true,\"uptime\":3600,\"session-id\":1234," +
			"\"last-change\":\"3600.123456\"}";

		private const string DisconnectedInterfaceJson =
			"{\"id\":\"PPPoE0\",\"type\":\"PPPoE\",\"link\":\"down\",\"connected\":\"no\",\"state\":\"down\"}";

		private const string RouterSystemJson = "{\"uptime\":\"7200\"}";

		private const string DisableAcknowledgement =
			"{\"interface\":{\"up\":{\"status\":[{\"status\":\"message\",\"code\":\"72155286\"," +
			"\"ident\":\"Network::Interface::Base\",\"message\":\"\\\"PPPoE0\\\": interface is down.\"}]}}}";

		private const string EnableAcknowledgement =
			"{\"interface\":{\"up\":{\"status\":[{\"status\":\"message\",\"code\":\"72155286\"," +
			"\"ident\":\"Network::Interface::Base\",\"message\":\"\\\"PPPoE0\\\": interface is up.\"}]}}}";

		private sealed class FakeRciClient : IKeeneticRciClient
		{
			public List<(HttpMethod Method, string Path, string? Content)> Requests { get; } = [];

			public Func<HttpMethod, string, string?, CancellationToken, Task<KeeneticRciResult>> Handler { get; set; } =
				(_, _, _, _) => Task.FromResult(KeeneticRciResult.Ok("{}"));

			public Task<KeeneticRciResult> SendAsync(HttpMethod method, string pathAndQuery, string? jsonContent,
				CancellationToken cancellationToken)
			{
				Requests.Add((method, pathAndQuery, jsonContent));

				return Handler(method, pathAndQuery, jsonContent, cancellationToken);
			}
		}

		private static RouterConnectionSettings CreateSettings(string wanInterface = "PPPoE0")
		{
			return new RouterConnectionSettings
			{
				Type = RouterProviderTypes.Keenetic,
				Host = "192.0.2.1",
				Port = 443,
				ApiToken = "test-token",
				TlsServerName = "router.example.invalid",
				WanInterface = wanInterface
			};
		}

		private static (KeeneticRouterProvider Provider, FakeRciClient Client) CreateProvider(
			string wanInterface = "PPPoE0")
		{
			var client = new FakeRciClient();

			return (new KeeneticRouterProvider(CreateSettings(wanInterface), client,
				NullLogger<KeeneticRouterProvider>.Instance), client);
		}

		private static void RespondWithStatus(FakeRciClient client, string interfaceJson,
			string? systemJson = RouterSystemJson)
		{
			client.Handler = (method, path, _, _) =>
			{
				if (method == HttpMethod.Get && path == KeeneticRouterProvider.SystemPath)
				{
					return Task.FromResult(systemJson == null
						? KeeneticRciResult.Rejected("HTTP 500")
						: KeeneticRciResult.Ok(systemJson));
				}

				return Task.FromResult(KeeneticRciResult.Ok(interfaceJson));
			};
		}

		private static string BatchResponse(params string[] entries)
		{
			return "[" + string.Join(",", entries) + "]";
		}

		[Test]
		public async Task GetWanStatus_ReadsAddressUptimeAndSessionFromNamedInterface()
		{
			var (provider, client) = CreateProvider();

			RespondWithStatus(client, ConnectedInterfaceJson);

			var result = await provider.GetWanStatusAsync(CancellationToken.None);

			Assert.That(result.Success, Is.True, result.Error);
			Assert.That(result.Data!.State, Is.EqualTo(WanConnectionState.Connected));
			Assert.That(result.Data.LocalAddress, Is.EqualTo(IPAddress.Parse("100.64.0.10")));
			Assert.That(result.Data.Uptime, Is.EqualTo(TimeSpan.FromSeconds(7200)));
			Assert.That(result.Data.ConnectionUptime, Is.EqualTo(TimeSpan.FromSeconds(3600)));
			Assert.That(result.Data.SessionId, Is.EqualTo("1234"));
			Assert.That(client.Requests.Select(x => x.Method), Is.EqualTo(new[] { HttpMethod.Get, HttpMethod.Get }));
			Assert.That(client.Requests.Select(x => x.Path), Is.EqualTo(new[]
			{
				"/rci/show/interface?name=PPPoE0", KeeneticRouterProvider.SystemPath
			}));
		}

		[Test]
		public void GetInterfacePath_EncodesTheConfiguredInterfaceName()
		{
			Assert.That(KeeneticRouterProvider.GetInterfacePath("PPPoE 0"),
				Is.EqualTo("/rci/show/interface?name=PPPoE%200"));
		}

		[Test]
		public async Task GetWanStatus_DisconnectedInterfaceIsReportedAsDisconnected()
		{
			var (provider, client) = CreateProvider();

			RespondWithStatus(client, DisconnectedInterfaceJson);

			var result = await provider.GetWanStatusAsync(CancellationToken.None);

			Assert.That(result.Success, Is.True, result.Error);
			Assert.That(result.Data!.State, Is.EqualTo(WanConnectionState.Disconnected));
			Assert.That(result.Data.LocalAddress, Is.Null);
		}

		[Test]
		public async Task GetWanStatus_ContradictoryStateIsUnknown()
		{
			var (provider, client) = CreateProvider();

			RespondWithStatus(client,
				"{\"link\":\"down\",\"connected\":\"yes\",\"state\":\"up\",\"address\":\"100.64.0.10\"}");

			var result = await provider.GetWanStatusAsync(CancellationToken.None);

			Assert.That(result.Success, Is.True, result.Error);
			Assert.That(result.Data!.State, Is.EqualTo(WanConnectionState.Unknown));
			Assert.That(result.Data.Detail, Does.Contain("contradictory"));
		}

		[Test]
		public async Task GetWanStatus_MissingRequiredFieldsIsUnknown()
		{
			var (provider, client) = CreateProvider();

			RespondWithStatus(client, "{\"link\":\"up\"}");

			var result = await provider.GetWanStatusAsync(CancellationToken.None);

			Assert.That(result.Success, Is.True, result.Error);
			Assert.That(result.Data!.State, Is.EqualTo(WanConnectionState.Unknown));
			Assert.That(result.Data.Detail, Does.Contain("missing required fields"));
		}

		[Test]
		public async Task GetWanStatus_ConnectedWithoutValidAddressIsUnknown()
		{
			var (provider, client) = CreateProvider();

			RespondWithStatus(client,
				"{\"link\":\"up\",\"connected\":\"yes\",\"state\":\"up\",\"address\":\"not-an-address\"}");

			var result = await provider.GetWanStatusAsync(CancellationToken.None);

			Assert.That(result.Success, Is.True, result.Error);
			Assert.That(result.Data!.State, Is.EqualTo(WanConnectionState.Unknown));
			Assert.That(result.Data.Detail, Does.Contain("without a valid IPv4 address"));
		}

		[Test]
		public async Task GetWanStatus_UnparsableResponseIsACommunicationFailure()
		{
			var (provider, client) = CreateProvider();

			RespondWithStatus(client, "not-json");

			var result = await provider.GetWanStatusAsync(CancellationToken.None);

			Assert.That(result.Success, Is.False);
			Assert.That(result.Error, Does.Contain("malformed"));
		}

		[Test]
		public async Task GetWanStatus_UptimeReadFailureDoesNotInvalidateWanStatus()
		{
			var (provider, client) = CreateProvider();

			RespondWithStatus(client, ConnectedInterfaceJson, systemJson: null);

			var result = await provider.GetWanStatusAsync(CancellationToken.None);

			Assert.That(result.Success, Is.True, result.Error);
			Assert.That(result.Data!.State, Is.EqualTo(WanConnectionState.Connected));
			Assert.That(result.Data.Uptime, Is.Null);
		}

		[Test]
		public async Task GetWanStatus_InterfaceRequestRejectionIsACommunicationFailureWithoutToken()
		{
			var (provider, client) = CreateProvider();

			client.Handler = (_, _, _, _) => Task.FromResult(
				KeeneticRciResult.Rejected("The router rejected the request for test-token."));

			var result = await provider.GetWanStatusAsync(CancellationToken.None);

			Assert.That(result.Success, Is.False);
			Assert.That(result.Error, Does.Contain("***"));
			Assert.That(result.Error, Does.Not.Contain("test-token"));
		}

		[Test]
		public async Task Reconnect_SendsDisableThenEnableWithoutSavingConfiguration()
		{
			var (provider, client) = CreateProvider();

			client.Handler = (method, _, content, _) =>
				Task.FromResult(method == HttpMethod.Post && content != null
					? KeeneticRciResult.Ok(BatchResponse(DisableAcknowledgement, EnableAcknowledgement))
					: KeeneticRciResult.Ok(ConnectedInterfaceJson));

			var result = await provider.ReconnectWanAsync(CancellationToken.None);
			var posts = client.Requests.Where(x => x.Method == HttpMethod.Post).ToArray();

			Assert.That(result.Success, Is.True, result.Error);
			Assert.That(posts, Has.Length.EqualTo(1));
			Assert.That(posts[0].Path, Is.EqualTo(KeeneticRouterProvider.RciPath));

			using var document = JsonDocument.Parse(posts[0].Content!);
			var entries = document.RootElement.EnumerateArray().ToArray();

			Assert.That(entries, Has.Length.EqualTo(2));
			Assert.That(entries[0].GetProperty("interface").GetProperty("up").GetBoolean(), Is.False);
			Assert.That(entries[1].GetProperty("interface").GetProperty("up").GetBoolean(), Is.True);
			Assert.That(entries[0].GetProperty("interface").GetProperty("name").GetString(), Is.EqualTo("PPPoE0"));
			Assert.That(posts[0].Content, Does.Not.Contain("configuration"));
		}

		[Test]
		public async Task Reconnect_UnconfirmedEnableAttemptsBoundedEnableOnlyRecovery()
		{
			var (provider, client) = CreateProvider();

			client.Handler = (method, _, content, _) =>
			{
				if (method == HttpMethod.Get)
				{
					return Task.FromResult(KeeneticRciResult.Ok(ConnectedInterfaceJson));
				}

				var entries = JsonDocument.Parse(content!).RootElement.GetArrayLength();

				return Task.FromResult(KeeneticRciResult.Ok(entries == 2
					? BatchResponse(DisableAcknowledgement, "{}")
					: BatchResponse(EnableAcknowledgement)));
			};

			var result = await provider.ReconnectWanAsync(CancellationToken.None);
			var posts = client.Requests.Where(x => x.Method == HttpMethod.Post).ToArray();

			Assert.That(result.Success, Is.True, result.Error);
			Assert.That(posts, Has.Length.EqualTo(2));

			using var recovery = JsonDocument.Parse(posts[1].Content!);
			var recoveryEntry = recovery.RootElement.EnumerateArray().Single();

			Assert.That(recoveryEntry.GetProperty("interface").GetProperty("up").GetBoolean(), Is.True);
		}

		[Test]
		public async Task Reconnect_UnresolvedPartialExecutionIsReportedAsFailure()
		{
			var (provider, client) = CreateProvider();

			client.Handler = (method, _, content, _) =>
			{
				if (method == HttpMethod.Get)
				{
					return Task.FromResult(KeeneticRciResult.Ok(ConnectedInterfaceJson));
				}

				return Task.FromResult(JsonDocument.Parse(content!).RootElement.GetArrayLength() == 2
					? KeeneticRciResult.Ok(BatchResponse(DisableAcknowledgement, "{}"))
					: KeeneticRciResult.Rejected("The router returned HTTP 500."));
			};

			var result = await provider.ReconnectWanAsync(CancellationToken.None);

			Assert.That(result.Success, Is.False);
			Assert.That(result.Error, Does.Contain(RouterCommunicationErrors.ReconnectOutcomeUncertain));
			Assert.That(result.Error, Does.Contain("disabled"));
			Assert.That(result.Error, Does.Contain("could not be re-enabled"));
		}

		[Test]
		public async Task Reconnect_CancelledBudgetStillAttemptsBoundedEnableOnlyRecovery()
		{
			var (provider, client) = CreateProvider();
			var postCalls = 0;
			var cleanupCalls = 0;

			using var budget = new CancellationTokenSource();

			client.Handler = (method, _, _, cancellationToken) =>
			{
				if (method == HttpMethod.Get)
				{
					return Task.FromResult(KeeneticRciResult.Ok(ConnectedInterfaceJson));
				}

				if (Interlocked.Increment(ref postCalls) == 1)
				{
					// The budget expires while the batch is in flight.
					budget.Cancel();

					return Task.FromException<KeeneticRciResult>(
						new OperationCanceledException(cancellationToken));
				}

				if (cancellationToken.IsCancellationRequested)
				{
					return Task.FromException<KeeneticRciResult>(
						new OperationCanceledException(cancellationToken));
				}

				Interlocked.Increment(ref cleanupCalls);

				return Task.FromResult(KeeneticRciResult.Ok(BatchResponse(EnableAcknowledgement)));
			};

			var result = await provider.ReconnectWanAsync(budget.Token);

			Assert.That(result.Success, Is.True, result.Error);
			Assert.That(cleanupCalls, Is.EqualTo(1));
			Assert.That(postCalls, Is.EqualTo(2));
		}

		[Test]
		public async Task Reconnect_ExpiringBudgetAfterBatchStillRunsCleanup()
		{
			var (provider, client) = CreateProvider();
			var postCalls = 0;
			var cleanupCalls = 0;

			using var budget = new CancellationTokenSource();

			client.Handler = (method, _, _, cancellationToken) =>
			{
				if (method == HttpMethod.Get)
				{
					return Task.FromResult(KeeneticRciResult.Ok(ConnectedInterfaceJson));
				}

				if (Interlocked.Increment(ref postCalls) == 1)
				{
					// Disabling was acknowledged, re-enabling was not, and the budget
					// expires immediately after the batch response.
					budget.Cancel();

					return Task.FromResult(KeeneticRciResult.Ok(
						BatchResponse(DisableAcknowledgement, "{}")));
				}

				if (cancellationToken.IsCancellationRequested)
				{
					return Task.FromException<KeeneticRciResult>(
						new OperationCanceledException(cancellationToken));
				}

				Interlocked.Increment(ref cleanupCalls);

				return Task.FromResult(KeeneticRciResult.Ok(BatchResponse(EnableAcknowledgement)));
			};

			var result = await provider.ReconnectWanAsync(budget.Token);

			Assert.That(result.Success, Is.True, result.Error);
			Assert.That(cleanupCalls, Is.EqualTo(1));
			Assert.That(postCalls, Is.EqualTo(2));
		}

		[Test]
		public async Task Reconnect_TransportFailureTriggersEnableOnlyRecovery()
		{
			var (provider, client) = CreateProvider();
			var postCalls = 0;

			client.Handler = (method, _, _, _) =>
			{
				if (method == HttpMethod.Get)
				{
					return Task.FromResult(KeeneticRciResult.Ok(ConnectedInterfaceJson));
				}

				return Task.FromResult(Interlocked.Increment(ref postCalls) == 1
					? KeeneticRciResult.TransportFailure("The request timed out.")
					: KeeneticRciResult.Ok(BatchResponse(EnableAcknowledgement)));
			};

			var result = await provider.ReconnectWanAsync(CancellationToken.None);

			Assert.That(result.Success, Is.True, result.Error);
			Assert.That(postCalls, Is.EqualTo(2));
		}

		[Test]
		public async Task Reconnect_RejectedBatchIsNotRetried()
		{
			var (provider, client) = CreateProvider();
			var postCalls = 0;

			client.Handler = (method, _, _, _) =>
			{
				if (method == HttpMethod.Get)
				{
					return Task.FromResult(KeeneticRciResult.Ok(ConnectedInterfaceJson));
				}

				Interlocked.Increment(ref postCalls);

				return Task.FromResult(KeeneticRciResult.Rejected(
					"The router rejected the request as unauthenticated (HTTP 401)."));
			};

			var result = await provider.ReconnectWanAsync(CancellationToken.None);

			Assert.That(result.Success, Is.False);
			Assert.That(result.Error, Does.Contain("401"));
			Assert.That(postCalls, Is.EqualTo(1));
		}

		[Test]
		public async Task Reconnect_UnreadableAcknowledgementIsVerifiedByTheWatchdog()
		{
			var (provider, client) = CreateProvider();

			client.Handler = (method, _, _, _) => Task.FromResult(method == HttpMethod.Post
				? KeeneticRciResult.Ok("not-json")
				: KeeneticRciResult.Ok(ConnectedInterfaceJson));

			var result = await provider.ReconnectWanAsync(CancellationToken.None);

			Assert.That(result.Success, Is.True, result.Error);
		}

		[Test]
		public async Task Reconnect_CapturesSessionBaselineBeforeIssuingCommands()
		{
			var (provider, client) = CreateProvider();

			client.Handler = (method, path, _, _) => Task.FromResult(
				method == HttpMethod.Get && path.StartsWith("/rci/show/interface")
					? KeeneticRciResult.Ok(ConnectedInterfaceJson)
					: KeeneticRciResult.Ok(BatchResponse(DisableAcknowledgement, EnableAcknowledgement)));

			await provider.ReconnectWanAsync(CancellationToken.None);

			var baseline = provider.GetReconnectBaseline();

			Assert.That(baseline, Is.Not.Null);
			Assert.That(baseline!.SessionId, Is.EqualTo("1234"));
			Assert.That(baseline.ConnectionUptime, Is.EqualTo(TimeSpan.FromSeconds(3600)));
			Assert.That(client.Requests[0].Path, Does.StartWith("/rci/show/interface"));
		}

		[Test]
		public void ParseUptime_AcceptsStringAndNumericSeconds()
		{
			Assert.That(KeeneticRouterProvider.ParseUptime("{\"uptime\":\"7200\"}"),
				Is.EqualTo(TimeSpan.FromSeconds(7200)));
			Assert.That(KeeneticRouterProvider.ParseUptime("{\"uptime\":7200}"),
				Is.EqualTo(TimeSpan.FromSeconds(7200)));
			Assert.That(KeeneticRouterProvider.ParseUptime("{\"uptime\":\"not-a-number\"}"), Is.Null);
			Assert.That(KeeneticRouterProvider.ParseUptime("not-json"), Is.Null);
		}
	}
}
