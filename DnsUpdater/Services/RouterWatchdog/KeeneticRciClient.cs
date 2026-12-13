using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using DnsUpdater.Models;

namespace DnsUpdater.Services.RouterWatchdog
{
	/// <summary>
	/// Outcome of one RCI request. <see cref="OutcomeKnown"/> is false when a
	/// transport failure or timeout leaves it unknown whether the router executed
	/// the command.
	/// </summary>
	public sealed record KeeneticRciResult(bool Success, string? Content, string? Error, bool OutcomeKnown)
	{
		public static KeeneticRciResult Ok(string content)
		{
			return new KeeneticRciResult(true, content, null, true);
		}

		public static KeeneticRciResult Rejected(string error)
		{
			return new KeeneticRciResult(false, null, error, true);
		}

		public static KeeneticRciResult TransportFailure(string error)
		{
			return new KeeneticRciResult(false, null, error, false);
		}
	}

	/// <summary>
	/// Minimal RCI transport. Implementations send one bounded request and return
	/// the response body; they must never expose the access token in errors.
	/// </summary>
	public interface IKeeneticRciClient
	{
		Task<KeeneticRciResult> SendAsync(HttpMethod method, string pathAndQuery, string? jsonContent,
			CancellationToken cancellationToken);
	}

	/// <summary>
	/// HTTPS RCI transport for Keenetic routers. Requests use the certificate
	/// hostname in the URL so SNI and standard certificate validation apply, while
	/// the TCP connection is opened directly to the configured router address. No
	/// DNS lookup is performed for the TLS name, so router management does not
	/// depend on WAN connectivity or external resolution.
	/// </summary>
	public sealed class KeeneticRciClient : IKeeneticRciClient
	{
		public const string TokenHeaderName = "X-NDMA-TKN";

		private const int MaxResponseBytes = 256 * 1024;

		private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);
		private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);

		private readonly HttpClient _httpClient;
		private readonly ILogger<KeeneticRciClient> _logger;
		private readonly RouterConnectionSettings _settings;

		public KeeneticRciClient(RouterConnectionSettings settings, ILogger<KeeneticRciClient> logger)
			: this(settings, logger, CreateHandler(settings))
		{
		}

		/// <summary>
		/// Creates a transport over an explicit handler. Used by tests; production
		/// code uses the handler that connects directly to the router address.
		/// </summary>
		public KeeneticRciClient(RouterConnectionSettings settings, ILogger<KeeneticRciClient> logger,
			HttpMessageHandler handler)
		{
			_settings = settings;
			_logger = logger;
			_httpClient = new HttpClient(handler)
			{
				BaseAddress = BuildBaseAddress(settings), Timeout = System.Threading.Timeout.InfiniteTimeSpan
			};
		}

		/// <summary>
		/// Base address built from the TLS server name and port. It defines the SNI
		/// name and certificate hostname; the connect callback decides where the TCP
		/// connection actually goes.
		/// </summary>
		public static Uri BuildBaseAddress(RouterConnectionSettings settings)
		{
			var tlsServerName = string.IsNullOrWhiteSpace(settings.TlsServerName)
				? settings.Host
				: settings.TlsServerName;

			return new UriBuilder(Uri.UriSchemeHttps, tlsServerName, settings.Port).Uri;
		}

		public async Task<KeeneticRciResult> SendAsync(HttpMethod method, string pathAndQuery, string? jsonContent,
			CancellationToken cancellationToken)
		{
			using var request = new HttpRequestMessage(method, pathAndQuery);

			if (string.IsNullOrEmpty(_settings.ApiToken) == false)
			{
				request.Headers.TryAddWithoutValidation(TokenHeaderName, _settings.ApiToken);
			}

			request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

			if (jsonContent != null)
			{
				request.Content = new StringContent(jsonContent, Encoding.UTF8, "application/json");
			}

			using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

			timeout.CancelAfter(RequestTimeout);

			try
			{
				using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
					timeout.Token);

				_logger.LogDebug("RCI {Method} {Path} returned HTTP {StatusCode}.", method, pathAndQuery,
					(int)response.StatusCode);

				if (response.IsSuccessStatusCode == false)
				{
					var failure = DescribeFailure(response);

					// A server error may have been returned after the command executed,
					// so its outcome is not known to be free of side effects.
					return response.StatusCode >= HttpStatusCode.InternalServerError
						? KeeneticRciResult.TransportFailure(failure)
						: KeeneticRciResult.Rejected(failure);
				}

				var content = await ReadBoundedContentAsync(response, timeout.Token);

				return content == null
					? KeeneticRciResult.TransportFailure(
						$"The router response exceeded {MaxResponseBytes} bytes and was discarded.")
					: KeeneticRciResult.Ok(content);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (OperationCanceledException)
			{
				return KeeneticRciResult.TransportFailure(
					$"The request to router {_settings.Host}:{_settings.Port} timed out after " +
					$"{RequestTimeout.TotalSeconds:0} seconds.");
			}
			catch (Exception ex)
			{
				return KeeneticRciResult.TransportFailure(
					$"Failed to communicate with router {_settings.Host}:{_settings.Port}. " +
					Sanitize(ex.Message));
			}
		}

		private static SocketsHttpHandler CreateHandler(RouterConnectionSettings settings)
		{
			return new SocketsHttpHandler
			{
				// A LAN management connection must not be routed through a proxy.
				UseProxy = false,
				AllowAutoRedirect = false,
				ConnectTimeout = ConnectTimeout,
				ConnectCallback = async (context, cancellationToken) =>
				{
					var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };

					try
					{
						await socket.ConnectAsync(new DnsEndPoint(settings.Host, context.DnsEndPoint.Port),
							cancellationToken);

						return new NetworkStream(socket, ownsSocket: true);
					}
					catch
					{
						socket.Dispose();

						throw;
					}
				}
			};
		}

		private static async Task<string?> ReadBoundedContentAsync(HttpResponseMessage response,
			CancellationToken cancellationToken)
		{
			await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
			using var buffer = new MemoryStream();
			var chunk = new byte[8192];

			while (true)
			{
				var read = await stream.ReadAsync(chunk, cancellationToken);

				if (read == 0)
				{
					return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
				}

				if (buffer.Length + read > MaxResponseBytes)
				{
					return null;
				}

				buffer.Write(chunk, 0, read);
			}
		}

		private static string DescribeFailure(HttpResponseMessage response)
		{
			var statusCode = (int)response.StatusCode;

			return statusCode switch
			{
				401 => "The router rejected the request as unauthenticated (HTTP 401). " +
				       "Check RouterWatchdog:Router:ApiToken.",
				403 => "The router refused the request (HTTP 403). Token authentication requires HTTPS.",
				_ => $"The router returned HTTP {statusCode} {response.ReasonPhrase}.".TrimEnd()
			};
		}

		private string Sanitize(string? value)
		{
			return ExceptionUtils.Redact(value, _settings.ApiToken);
		}
	}
}
