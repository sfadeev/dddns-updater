using DnsUpdater.Models;
using DnsUpdater.Services.RouterWatchdog;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DnsUpdater.Tests.Services.RouterWatchdog
{
	public class RouterWatchdogOptionsTests
	{
		private static RouterWatchdogOptionsValidator CreateValidator()
		{
			var factory = new RouterProviderFactory(new InMemoryRouterWatchdogStateStore(), NullLoggerFactory.Instance);

			return new RouterWatchdogOptionsValidator(factory);
		}

		[Test]
		public void Defaults_MatchDocumentedValues()
		{
			var options = new RouterWatchdogOptions();

			Assert.That(options.Enabled, Is.False);
			Assert.That(options.ReconnectEnabled, Is.False);
			Assert.That(options.CheckIntervalSeconds, Is.EqualTo(60));
			Assert.That(options.ReconnectTimeoutSeconds, Is.Null);
			Assert.That(options.MaxReconnectAttempts, Is.EqualTo(5));
			Assert.That(options.ReconnectCooldownSeconds, Is.EqualTo(3600));
		}

		[Test]
		public void Validation_WhenWatchdogDisabled_DoesNotRequireRouterSettings()
		{
			var result = CreateValidator().Validate(null, new RouterWatchdogOptions());

			Assert.That(result.Succeeded, Is.True);
		}

		[Test]
		public void Validation_WhenEnabledWithMinimalRequiredValues_Succeeds()
		{
			var options = new RouterWatchdogOptions
			{
				Enabled = true,
				Router = new RouterConnectionOptions
				{
					Type = RouterProviderTypes.IskratelRtGm3,
					Host = "router.test",
					Username = "user",
					Password = "password"
				}
			};

			var result = CreateValidator().Validate(null, options);

			Assert.That(result.Succeeded, Is.True, result.FailureMessage);
		}

		[Test]
		public void Validation_WhenEnabledWithoutRouterValues_FailsWithRequiredFields()
		{
			var options = new RouterWatchdogOptions { Enabled = true };

			var result = CreateValidator().Validate(null, options);

			Assert.That(result.Failed, Is.True);
			Assert.That(result.FailureMessage, Does.Contain("Router:Type"));
			Assert.That(result.FailureMessage, Does.Contain("Router:Host"));
			Assert.That(result.FailureMessage, Does.Contain("Router:Username"));
			Assert.That(result.FailureMessage, Does.Contain("Router:Password"));
		}

		[Test]
		public void Validation_WhenRouterTypeUnsupported_Fails()
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x => x.Router.Type = "UnknownRouter");

			var result = CreateValidator().Validate(null, options);

			Assert.That(result.Failed, Is.True);
			Assert.That(result.FailureMessage, Does.Contain("not supported"));
		}

		[Test]
		[TestCase(0)]
		[TestCase(-1)]
		public void Validation_WhenIntervalNotPositive_Fails(int interval)
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x => x.CheckIntervalSeconds = interval);

			var result = CreateValidator().Validate(null, options);

			Assert.That(result.Failed, Is.True);
			Assert.That(result.FailureMessage, Does.Contain("CheckIntervalSeconds"));
		}

		[Test]
		public void Validation_WhenAttemptsAndCooldownNotPositive_Fails()
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x =>
			{
				x.MaxReconnectAttempts = 0;
				x.ReconnectCooldownSeconds = 0;
				x.ReconnectTimeoutSeconds = 0;
			});

			var result = CreateValidator().Validate(null, options);

			Assert.That(result.Failed, Is.True);
			Assert.That(result.FailureMessage, Does.Contain("MaxReconnectAttempts"));
			Assert.That(result.FailureMessage, Does.Contain("ReconnectCooldownSeconds"));
			Assert.That(result.FailureMessage, Does.Contain("ReconnectTimeoutSeconds"));
		}

		[Test]
		[TestCase(0)]
		[TestCase(65536)]
		public void Validation_WhenPortOutOfRange_Fails(int port)
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x => x.Router.Port = port);

			var result = CreateValidator().Validate(null, options);

			Assert.That(result.Failed, Is.True);
			Assert.That(result.FailureMessage, Does.Contain("Router:Port"));
		}

		[Test]
		public void Validation_WhenWanInterfaceContainsShellCharacters_Fails()
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x => x.Router.WanInterface = "ppp0.1; reboot");

			var result = CreateValidator().Validate(null, options);

			Assert.That(result.Failed, Is.True);
			Assert.That(result.FailureMessage, Does.Contain("WanInterface"));
		}

		[Test]
		public void Validation_WhenFingerprintMalformed_Fails()
		{
			var options = RouterWatchdogTestFactory.CreateOptions(x => x.Router.HostKeyFingerprint = "not-a-fingerprint");

			var result = CreateValidator().Validate(null, options);

			Assert.That(result.Failed, Is.True);
			Assert.That(result.FailureMessage, Does.Contain("HostKeyFingerprint"));
		}

		[Test]
		public void Validation_WhenFingerprintValid_Succeeds()
		{
			var fingerprint = RouterHostKeyVerifier.ComputeFingerprint([1, 2, 3, 4]);
			var options = RouterWatchdogTestFactory.CreateOptions(x => x.Router.HostKeyFingerprint = fingerprint);

			var result = CreateValidator().Validate(null, options);

			Assert.That(result.Succeeded, Is.True, result.FailureMessage);
		}

		private static RouterWatchdogOptions CreateKeeneticOptions(Action<RouterWatchdogOptions>? configure = null)
		{
			var options = new RouterWatchdogOptions
			{
				Enabled = true,
				Router = new RouterConnectionOptions
				{
					Type = RouterProviderTypes.Keenetic,
					Host = "192.168.1.1",
					ApiToken = "token-value",
					TlsServerName = "router.example.net"
				}
			};

			configure?.Invoke(options);

			return options;
		}

		[Test]
		public void Validation_WhenKeeneticWithTokenAndTlsName_Succeeds()
		{
			var result = CreateValidator().Validate(null, CreateKeeneticOptions());

			Assert.That(result.Succeeded, Is.True, result.FailureMessage);
		}

		[Test]
		public void Validation_WhenKeeneticWithoutToken_FailsAndDoesNotRequirePassword()
		{
			var options = CreateKeeneticOptions(x => x.Router.ApiToken = null);

			var result = CreateValidator().Validate(null, options);

			Assert.That(result.Failed, Is.True);
			Assert.That(result.FailureMessage, Does.Contain("Router:ApiToken"));
			Assert.That(result.FailureMessage, Does.Not.Contain("Router:Username"));
			Assert.That(result.FailureMessage, Does.Not.Contain("Router:Password"));
		}

		[Test]
		public void Validation_WhenTlsServerNameMalformed_Fails()
		{
			var options = CreateKeeneticOptions(x => x.Router.TlsServerName = "not a host name");

			var result = CreateValidator().Validate(null, options);

			Assert.That(result.Failed, Is.True);
			Assert.That(result.FailureMessage, Does.Contain("TlsServerName"));
		}
	}

	public class RouterProviderDefaultsTests
	{
		private static RouterProviderFactory CreateFactory()
		{
			return new RouterProviderFactory(new InMemoryRouterWatchdogStateStore(), NullLoggerFactory.Instance);
		}

		[Test]
		public void IskratelDefaults_AreOwnedByProvider()
		{
			var defaults = CreateFactory().GetDefaults(RouterProviderTypes.IskratelRtGm3);

			Assert.That(defaults, Is.Not.Null);
			Assert.That(defaults!.DefaultPort, Is.EqualTo(22));
			Assert.That(defaults.DefaultWanInterface, Is.EqualTo("ppp0.1"));
			Assert.That(defaults.ReconnectTimeoutSeconds, Is.EqualTo(300));
			Assert.That(defaults.RequiresPasswordAuthentication, Is.True);
			Assert.That(defaults.RequiresApiToken, Is.False);
		}

		[Test]
		public void KeeneticDefaults_AreOwnedByProvider()
		{
			var defaults = CreateFactory().GetDefaults(RouterProviderTypes.Keenetic);

			Assert.That(defaults, Is.Not.Null);
			Assert.That(defaults!.DefaultPort, Is.EqualTo(443));
			Assert.That(defaults.DefaultWanInterface, Is.EqualTo("PPPoE0"));
			Assert.That(defaults.ReconnectTimeoutSeconds, Is.EqualTo(180));
			Assert.That(defaults.RequiresPasswordAuthentication, Is.False);
			Assert.That(defaults.RequiresApiToken, Is.True);
		}

		[Test]
		public void UnknownType_HasNoDefaults()
		{
			Assert.That(CreateFactory().GetDefaults("OpenWrt"), Is.Null);
		}

		[Test]
		public void Create_AppliesRouterSpecificDefaultsAndOverrides()
		{
			var factory = CreateFactory();

			var defaultsOptions = RouterWatchdogTestFactory.CreateOptions(x =>
			{
				x.Router.Port = null;
				x.Router.WanInterface = null;
			});

			var defaultsProvider = (IskratelRouterProvider)factory.Create(defaultsOptions);

			Assert.That(defaultsProvider.ConnectionSettings.Port, Is.EqualTo(22));
			Assert.That(defaultsProvider.ConnectionSettings.WanInterface, Is.EqualTo("ppp0.1"));

			var overriddenOptions = RouterWatchdogTestFactory.CreateOptions(x =>
			{
				x.Router.Port = 2222;
				x.Router.WanInterface = "ppp0.2";
			});

			var overriddenProvider = (IskratelRouterProvider)factory.Create(overriddenOptions);

			Assert.That(overriddenProvider.ConnectionSettings.Port, Is.EqualTo(2222));
			Assert.That(overriddenProvider.ConnectionSettings.WanInterface, Is.EqualTo("ppp0.2"));
		}

		[Test]
		public void ReconnectTimeout_UsesProviderDefaultUnlessOverridden()
		{
			var factory = CreateFactory();
			var options = RouterWatchdogTestFactory.CreateOptions(x => x.ReconnectTimeoutSeconds = null);

			Assert.That(factory.ResolveReconnectTimeoutSeconds(options), Is.EqualTo(300));

			options.ReconnectTimeoutSeconds = 240;

			Assert.That(factory.ResolveReconnectTimeoutSeconds(options), Is.EqualTo(240));
		}

		[Test]
		public void Create_KeeneticAppliesDefaultsAndToken()
		{
			var factory = CreateFactory();
			var options = new RouterWatchdogOptions
			{
				Enabled = true,
				Router = new RouterConnectionOptions
				{
					Type = RouterProviderTypes.Keenetic,
					Host = "192.168.1.1",
					ApiToken = " token-value ",
					TlsServerName = " router.example.net "
				}
			};

			var provider = (KeeneticRouterProvider)factory.Create(options);

			Assert.That(provider.ConnectionSettings.Port, Is.EqualTo(443));
			Assert.That(provider.ConnectionSettings.WanInterface, Is.EqualTo("PPPoE0"));
			Assert.That(provider.ConnectionSettings.ApiToken, Is.EqualTo("token-value"));
			Assert.That(provider.ConnectionSettings.TlsServerName, Is.EqualTo("router.example.net"));
			Assert.That(provider.ConnectionSettings.Username, Is.Null);
			Assert.That(provider.ConnectionSettings.Password, Is.Null);
			Assert.That(factory.ResolveReconnectTimeoutSeconds(options), Is.EqualTo(180));
		}
	}
}
