using System.Net;
using DnsUpdater.Models;
using DnsUpdater.Services;
using DnsUpdater.Services.IpProviders;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DnsUpdater.Tests.Services.IpProviders
{
	public class DefaultIpProviderTests
	{
		private static readonly IPAddress First = IPAddress.Parse("95.86.247.99");
		private static readonly IPAddress Second = IPAddress.Parse("109.161.64.96");

		[Test]
		public async Task GetCurrentIpAddress_WhenAllProvidersAgree_ReturnsAddress()
		{
			// arrange
			var provider = CreateProvider(("first", First), ("second", First), ("third", First));

			// act
			var result = await provider.GetCurrentIpAddress(CancellationToken.None);

			// assert
			Assert.That(result.Success, Is.True);
			Assert.That(result.Data, Is.EqualTo(First));
		}

		[Test]
		public async Task GetCurrentIpAddress_WhenMajorityAgree_ReturnsMajorityAddress()
		{
			// arrange
			var provider = CreateProvider(("first", First), ("second", First), ("third", Second));

			// act
			var result = await provider.GetCurrentIpAddress(CancellationToken.None);

			// assert
			Assert.That(result.Success, Is.True);
			Assert.That(result.Data, Is.EqualTo(First));
		}

		[Test]
		public async Task GetCurrentIpAddress_WhenSameProviderIsRegisteredTwice_DoesNotCountItTwice()
		{
			// arrange
			var provider = CreateProvider(("first", First), ("first", First), ("second", Second));

			// act
			var result = await provider.GetCurrentIpAddress(CancellationToken.None);

			// assert
			Assert.That(result.Success, Is.False);
			Assert.That(result.Error, Does.Contain("no consensus"));
		}

		[Test]
		public async Task GetCurrentIpAddress_WhenProvidersDisagree_ReturnsError()
		{
			// arrange
			var provider = CreateProvider(("first", First), ("second", First), ("third", Second), ("fourth", Second));

			// act
			var result = await provider.GetCurrentIpAddress(CancellationToken.None);

			// assert
			Assert.That(result.Success, Is.False);
			Assert.That(result.Error, Does.Contain("no consensus"));
		}

		[Test]
		public async Task GetCurrentIpAddress_WhenSomeProvidersFail_ReturnsAddressFromRemaining()
		{
			// arrange
			var provider = CreateProvider(("first", First), ("second", First), ("third", null));

			// act
			var result = await provider.GetCurrentIpAddress(CancellationToken.None);

			// assert
			Assert.That(result.Success, Is.True);
			Assert.That(result.Data, Is.EqualTo(First));
			Assert.That(result.Error, Is.Null);
		}

		[Test]
		public async Task GetCurrentIpAddress_WhenAllProvidersFail_ReturnsError()
		{
			// arrange
			var provider = CreateProvider(("first", null), ("second", null));

			// act
			var result = await provider.GetCurrentIpAddress(CancellationToken.None);

			// assert
			Assert.That(result.Success, Is.False);
			Assert.That(result.Error, Does.Contain("Cannot get current ip address"));
		}

		[Test]
		public async Task GetCurrentIpAddress_WithoutProviders_ReturnsError()
		{
			// arrange
			var provider = CreateProvider();

			// act
			var result = await provider.GetCurrentIpAddress(CancellationToken.None);

			// assert
			Assert.That(result.Success, Is.False);
			Assert.That(result.Error, Does.Contain("No IP providers found"));
		}

		private static DefaultIpProvider CreateProvider(params (string Key, IPAddress? Address)[] answers)
		{
			var services = new ServiceCollection();

			foreach (var (key, address) in answers)
			{
				services.AddKeyedSingleton<IIpProvider>(key, new FakeIpProvider(address));
			}

			var serviceProvider = services.BuildServiceProvider();

			return new DefaultIpProvider(
				NullLogger<DefaultIpProvider>.Instance,
				new KeyedServiceProvider<IIpProvider>(serviceProvider),
				new KeyedServiceKeyProvider<string, IIpProvider>(services));
		}

		private sealed class FakeIpProvider(IPAddress? address) : IIpProvider
		{
			public Task<Result<IPAddress>> GetCurrentIpAddress(CancellationToken cancellationToken)
			{
				return Task.FromResult(address != null
					? Result.CreateSuccessResult(address)
					: Result.CreateErrorResult<IPAddress>("Provider is unavailable"));
			}
		}
	}
}
