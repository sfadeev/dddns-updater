using DnsUpdater.Configuration;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace DnsUpdater.Tests.Configuration
{
	public class DataProtectionPersistenceTests
	{
		private string _dataDirectory = null!;

		[SetUp]
		public void SetUp()
		{
			_dataDirectory = Path.Combine(Path.GetTempPath(), "dddns-data-protection-tests",
				Guid.NewGuid().ToString("N"));

			Directory.CreateDirectory(_dataDirectory);
		}

		[TearDown]
		public void TearDown()
		{
			if (Directory.Exists(_dataDirectory))
			{
				Directory.Delete(_dataDirectory, true);
			}
		}

		private ServiceProvider CreateApplicationServices()
		{
			var services = new ServiceCollection();

			services.AddLogging();
			services.AddPersistentDataProtection(_dataDirectory);
			services.AddAntiforgery();

			return services.BuildServiceProvider();
		}

		private (string Cookie, string RequestToken, string FormFieldName) IssueAntiforgeryTokens()
		{
			using var services = CreateApplicationServices();

			var antiforgery = services.GetRequiredService<IAntiforgery>();
			var httpContext = new DefaultHttpContext { RequestServices = services };

			var tokens = antiforgery.GetAndStoreTokens(httpContext);

			var setCookie = httpContext.Response.Headers.SetCookie.ToString();
			Assert.That(setCookie, Is.Not.Empty, "Antiforgery cookie was not issued.");

			var cookie = setCookie.Split(';', 2)[0];

			return (cookie, tokens.RequestToken!, tokens.FormFieldName);
		}

		private static DefaultHttpContext CreateValidationContext(IServiceProvider services, string cookie,
			string formFieldName, string? requestToken)
		{
			var httpContext = new DefaultHttpContext { RequestServices = services };

			httpContext.Request.Method = HttpMethods.Post;
			httpContext.Request.Headers.Cookie = cookie;

			if (requestToken != null)
			{
				httpContext.Request.Form = new FormCollection(new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>
				{
					[formFieldName] = requestToken
				});
			}

			return httpContext;
		}

		[Test]
		public void Keys_ArePersistedUnderDataDirectory()
		{
			using var services = CreateApplicationServices();

			var protector = services.GetRequiredService<IDataProtectionProvider>().CreateProtector("test");

			protector.Protect("payload");

			var keysDirectory = Path.Combine(_dataDirectory, DataProtectionSetup.KeysDirectoryName);

			Assert.That(Directory.Exists(keysDirectory), Is.True);
			Assert.That(Directory.EnumerateFiles(keysDirectory, "key-*.xml"), Is.Not.Empty);
		}

		[Test]
		public void ProtectedPayload_SurvivesApplicationRestart()
		{
			string protectedPayload;

			using (var services = CreateApplicationServices())
			{
				protectedPayload = services.GetRequiredService<IDataProtectionProvider>()
					.CreateProtector("test")
					.Protect("payload");
			}

			using (var services = CreateApplicationServices())
			{
				var payload = services.GetRequiredService<IDataProtectionProvider>()
					.CreateProtector("test")
					.Unprotect(protectedPayload);

				Assert.That(payload, Is.EqualTo("payload"));
			}
		}

		[Test]
		public async Task AntiforgeryToken_RemainsValidAfterRestart()
		{
			var (cookie, requestToken, formFieldName) = IssueAntiforgeryTokens();

			// A new provider simulates a container redeployment: the process-local
			// key ring is gone, only the persisted keys remain.
			using var services = CreateApplicationServices();

			var antiforgery = services.GetRequiredService<IAntiforgery>();
			var httpContext = CreateValidationContext(services, cookie, formFieldName, requestToken);

			await Assert.DoesNotThrowAsync(() => antiforgery.ValidateRequestAsync(httpContext));
		}

		[Test]
		public async Task AntiforgeryValidation_RejectsMissingRequestToken()
		{
			var (cookie, _, formFieldName) = IssueAntiforgeryTokens();

			using var services = CreateApplicationServices();

			var antiforgery = services.GetRequiredService<IAntiforgery>();
			var httpContext = CreateValidationContext(services, cookie, formFieldName, requestToken: null);

			await Assert.ThrowsAsync<AntiforgeryValidationException>(
				() => antiforgery.ValidateRequestAsync(httpContext));
		}
	}
}
