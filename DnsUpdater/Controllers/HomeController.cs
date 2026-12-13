using DnsUpdater.Models;
using DnsUpdater.Services;
using DnsUpdater.Services.RouterWatchdog;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace DnsUpdater.Controllers
{
	public class HomeController : Controller
	{
		private readonly ILogger<HomeController> _logger;
		private readonly IUpdateStorage _storage;
		private readonly IOptions<RouterWatchdogOptions> _routerWatchdogOptions;
		private readonly IRouterWanStatusProvider _routerWanStatus;
		private readonly RouterWatchdog _routerWatchdog;
		private readonly IWatchdogClock _clock;
		private readonly IHostApplicationLifetime _applicationLifetime;

		public HomeController(ILogger<HomeController> logger, IUpdateStorage storage,
			IOptions<RouterWatchdogOptions> routerWatchdogOptions, IRouterWanStatusProvider routerWanStatus,
			RouterWatchdog routerWatchdog, IWatchdogClock clock, IHostApplicationLifetime applicationLifetime)
		{
			_logger = logger;
			_storage = storage;
			_routerWatchdogOptions = routerWatchdogOptions;
			_routerWanStatus = routerWanStatus;
			_routerWatchdog = routerWatchdog;
			_clock = clock;
			_applicationLifetime = applicationLifetime;
		}

		public async Task<IActionResult> Index(CancellationToken cancellationToken)
		{
			var updates = await _storage.Query(cancellationToken);

			var model = new HomeViewModel
			{
				Updates = updates,
				RouterWatchdog = BuildRouterWatchdogStatus()
			};

			return View(model);
		}

		[HttpGet]
		public IActionResult RouterWatchdogStatus()
		{
			return Json(BuildRouterWatchdogStatus());
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public IActionResult Reconnect()
		{
			var start = _routerWatchdog.TryStartManualReconnect(_applicationLifetime.ApplicationStopping);

			_logger.LogInformation("Manual router WAN reconnection requested from the web UI: {Result}.",
				start.Result);

			return RedirectToAction(nameof(Index));
		}

		private RouterWatchdogViewModel BuildRouterWatchdogStatus()
		{
			var options = _routerWatchdogOptions.Value;
			var snapshot = _routerWanStatus.GetSnapshot();
			var now = _clock.UtcNow;
			var isReconnecting = snapshot.State == RouterWanState.Reconnecting;
			var cooldownUntil = _routerWanStatus.CooldownUntil;
			var cooldownActive = cooldownUntil is { } until && until > now;

			return new RouterWatchdogViewModel
			{
				Enabled = options.Enabled,
				ReconnectEnabled = options.ReconnectEnabled,
				RouterType = options.Router.Type,
				WanAddress = snapshot.Address?.ToString() ?? "—",
				WanClassification = GetWanClassification(options.Enabled, snapshot),
				ReconnectStatus = GetReconnectStatus(options.Enabled, isReconnecting, cooldownActive, cooldownUntil),
				FailedReconnectAttempts = _routerWanStatus.FailedReconnectAttempts,
				MaxReconnectAttempts = options.MaxReconnectAttempts,
				LastSuccessfulCheck = _routerWanStatus.LastSuccessfulCheck,
				RouterUptime = FormatUptime(snapshot.RouterUptime),
				ReconnectStartedAt = isReconnecting ? snapshot.ObservedAt : null,
				LastReconnectOutcome = _routerWanStatus.LastReconnectOutcome,
				CanReconnect = options.Enabled && isReconnecting == false
			};
		}

		private string GetWanClassification(bool enabled, RouterWanSnapshot snapshot)
		{
			if (enabled == false)
			{
				return "Watchdog disabled";
			}

			var classification = snapshot.State switch
			{
				RouterWanState.ConnectedPublic => "Public IPv4",
				RouterWanState.ConnectedNonPublic => "Nonpublic (CGNAT or special-purpose)",
				RouterWanState.Disconnected => "WAN IPv4 unavailable",
				RouterWanState.CommunicationFailure => "Router communication failure",
				RouterWanState.Reconnecting => "Reconnection in progress",
				_ => "Unknown"
			};

			if (snapshot.State != RouterWanState.Unknown
			    && snapshot.State != RouterWanState.Reconnecting
			    && _routerWanStatus.IsStale(snapshot))
			{
				classification += " (stale — DNS suspended)";
			}

			return classification;
		}

		private static string GetReconnectStatus(bool enabled, bool isReconnecting, bool cooldownActive,
			DateTimeOffset? cooldownUntil)
		{
			if (enabled == false)
			{
				return "Disabled";
			}

			if (isReconnecting)
			{
				return "In progress";
			}

			if (cooldownActive && cooldownUntil != null)
			{
				return $"Cooldown until {cooldownUntil:u}";
			}

			return "Idle";
		}

		private static string FormatUptime(TimeSpan? uptime)
		{
			if (uptime == null)
			{
				return "—";
			}

			return uptime.Value.TotalDays >= 1
				? $"{(int)uptime.Value.TotalDays}d {uptime.Value:hh\\:mm\\:ss}"
				: uptime.Value.ToString(@"hh\:mm\:ss");
		}
	}
}
