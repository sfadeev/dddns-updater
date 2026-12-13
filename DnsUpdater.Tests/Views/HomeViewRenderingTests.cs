using DnsUpdater.Controllers;
using DnsUpdater.Models;
using DnsUpdater.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace DnsUpdater.Tests.Views
{
	public sealed class ViewTestController : Controller
	{
		public IActionResult Index()
		{
			return View("~/Views/Home/Index.cshtml", new HomeViewModel
			{
				Updates = new DbUpdates(),
				RouterWatchdog = new RouterWatchdogViewModel
				{
					Enabled = false,
					ReconnectEnabled = false,
					WanAddress = "—",
					WanClassification = "Watchdog disabled",
					ReconnectStatus = "Disabled",
					FailedReconnectAttempts = 0,
					MaxReconnectAttempts = 5,
					RouterUptime = "—",
					CanReconnect = false
				}
			});
		}
	}

	public class HomeViewRenderingTests
	{
		[Test]
		public async Task Index_RendersContentVersionedScriptUrl()
		{
			var contentRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
				"..", "..", "..", "..", "DnsUpdater"));

			var builder = WebApplication.CreateBuilder(new WebApplicationOptions
			{
				ContentRootPath = contentRoot
			});

			builder.WebHost.UseUrls("http://127.0.0.1:0");
			builder.WebHost.UseWebRoot(Path.Combine(contentRoot, "wwwroot"));
			builder.Services
				.AddControllersWithViews()
				.AddApplicationPart(typeof(HomeController).Assembly)
				.AddApplicationPart(typeof(ViewTestController).Assembly);

			await using var app = builder.Build();

			app.MapControllerRoute("default", "{controller=ViewTest}/{action=Index}/{id?}");

			await app.StartAsync();

			var address = app.Services.GetRequiredService<IServer>()
				.Features.Get<IServerAddressesFeature>()!
				.Addresses
				.Single();

			using var client = new HttpClient { BaseAddress = new Uri(address) };

			var html = await client.GetStringAsync("/ViewTest");

			Assert.That(html, Does.Match("<script[^>]+src=\"/js/site\\.js\\?v=[^\"]+\""));
		}
	}
}
