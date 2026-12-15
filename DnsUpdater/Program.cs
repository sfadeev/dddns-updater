using DnsUpdater.Configuration;
using DnsUpdater.Models;
using DnsUpdater.Services;
using DnsUpdater.Services.DnsProviders;
using DnsUpdater.Services.IpProviders;
using DnsUpdater.Services.RouterWatchdog;
using Microsoft.Extensions.Options;
using Serilog;
using Serilog.Events;
using Serilog.Extensions.Logging;

namespace DnsUpdater
{
	public abstract class Program
	{
		public const string DataDirectoryPath = "./data";

		public const string ConfigFilePath = DataDirectoryPath + "/settings.json";
		
		public static void Main(string[] args)
		{
			Log.Logger = new LoggerConfiguration()
				.Enrich.FromLogContext()
				.WriteTo.Console()
				.CreateBootstrapLogger();

			var logger = new SerilogLoggerFactory(Log.Logger).CreateLogger<Program>();

			try
			{
				var builder = WebApplication.CreateBuilder(args);

				ConfigurationSetup.AddDataSettingsFile(builder.Configuration,
					builder.Environment.ContentRootFileProvider, ConfigFilePath);

				builder
					.Configure<AppOptions>()
					.Configure<AppriseOptions>()
					.Configure<HealthcheckIoOptions>()
					.Configure<RouterWatchdogOptions>();

				builder.Services
					.AddPersistentDataProtection(Path.Combine(builder.Environment.ContentRootPath, DataDirectoryPath));

				builder.Services
					.AddOptions<AppOptions>()
					.ValidateOnStart();

				builder.Services
					.AddSingleton<IValidateOptions<AppOptions>, AppOptionsValidator>();

				builder.Services
					.AddOptions<RouterWatchdogOptions>()
					.ValidateOnStart();

				builder.Services
					.AddSingleton<IValidateOptions<RouterWatchdogOptions>, RouterWatchdogOptionsValidator>();
				
				builder.Services
					.AddSerilog((services, lc) => lc
						.ReadFrom.Configuration(builder.Configuration)
						.ReadFrom.Services(services));

				builder.Services
					.AddHttpClient("Apprise", client => client.Timeout = TimeSpan.FromSeconds(5));

				builder.Services
					.AddHttpClient()
					.AddServiceKeyProvider()
					.AddHostedService<BackgroundMessenger>()
					.AddSingleton(TimeProvider.System)
					.AddSingleton<IWatchdogClock, SystemWatchdogClock>()
					.AddSingleton<IRouterWatchdogStateStore, JsonRouterWatchdogStateStore>()
					.AddSingleton<IRouterProviderFactory, RouterProviderFactory>()
					.AddSingleton<RouterWanStatusProvider>()
					.AddSingleton<IRouterWanStatusProvider>(services =>
						services.GetRequiredService<RouterWanStatusProvider>())
					.AddSingleton<RouterWanWriteCoordinator>()
					.AddSingleton<BackoffPolicy>()
					.AddSingleton<DnsUpdateProcessor>()
					.AddSingleton<DnsUpdateService>()
					.AddSingleton<IDnsUpdateTrigger, DnsUpdateTrigger>()
					.AddHostedService(services => services.GetRequiredService<DnsUpdateService>())
					.AddSingleton<RouterWatchdog>()
					.AddHostedService<RouterWatchdogHostedService>()
					.AddSingleton<IIpResolver, DnsClientIpResolver>()
					.AddSingleton<IIpProvider, DefaultIpProvider>()
					.AddSingleton<IUpdateStorage, JsonUpdateStorage>()
					.AddSingleton<IMessageSender, AppriseMessageSender>()
					.AddSingleton<IHealthcheckService, HealthcheckIoService>()
					.AddSingleton<BackupService>()
					.AddHostedService(services => services.GetRequiredService<BackupService>())

					// temp excluded - returns wrong ips
					// .AddKeyedTransient<IIpProvider, IfconfigIpProvider>("ifconfig")
					// temp excluded as it conflicts by ip address with chatgpt.com - uses the same ips 188.114.98.224, 188.114.99.224
					// todo: remove round robin for ip providers and use consensus
					// .AddKeyedTransient<IIpProvider, IpifiIpProvider>("ipify")
					.AddKeyedTransient<IIpProvider, IdentIpProvider>("ident")
					.AddKeyedTransient<IIpProvider, NnevIpProvider>("nnev")
					.AddKeyedTransient<IIpProvider, WtfismyipIpProvider>("wtfismyip")
					.AddKeyedTransient<IIpProvider, SeeipIpProvider>("seeip")

					.AddKeyedTransient<IDnsProvider, BegetDnsProvider>("beget")
					// .AddKeyedTransient<IDnsProvider, RegRuDnsProvider>("regru").AddTransient<RegRuHttpClient>()
					.AddKeyedTransient<IDnsProvider, TimewebDnsProvider>("timeweb").AddTransient<TimewebHttpClient>()
					// .AddKeyedTransient<IDnsProvider, NicRuDnsProvider>("nicru")
					;
				
				builder.Services.AddControllersWithViews();

				var app = builder.Build();

				app.UseSerilogRequestLogging(options =>
				{
					options.GetLevel = (httpContext, _, exception) =>
					{
						if (exception != null || httpContext.Response.StatusCode > 499)
						{
							return LogEventLevel.Error;
						}

						if (httpContext.Response.StatusCode > 399)
						{
							return LogEventLevel.Warning;
						}

						return LogEventLevel.Debug;
					};
				});
				
				if (app.Environment.IsDevelopment() == false)
				{
					app.UseExceptionHandler("/Home/Error");
					// The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
					app.UseHsts();
				}

				app.UseHttpsRedirection();
				app.UseStaticFiles();

				app.UseRouting();

				app.UseAuthorization();

				app.MapControllerRoute(
					"default",
					"{controller=Home}/{action=Index}/{id?}");

				app.Run();
			}
			catch (Exception ex)
			{
				Log.Fatal(ex, "Application terminated unexpectedly");
			}
			finally
			{
				Log.CloseAndFlush();
			}
		}
	}
}
