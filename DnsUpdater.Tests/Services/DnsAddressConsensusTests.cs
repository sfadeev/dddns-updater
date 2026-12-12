using System.Net;
using DnsUpdater.Services;

namespace DnsUpdater.Tests.Services
{
	public class DnsAddressConsensusTests
	{
		private static readonly IPAddress First = IPAddress.Parse("95.86.247.99");
		private static readonly IPAddress Second = IPAddress.Parse("109.161.64.96");

		[Test]
		public void Select_WhenAllResolversAgree_ReturnsAddresses()
		{
			// arrange
			var answers = new IPAddress[]?[]
			{
				new[] { First },
				new[] { First },
				new[] { First }
			};

			// act
			var result = DnsAddressConsensus.Select(answers);

			// assert
			Assert.That(result.AnySuccess, Is.True);
			Assert.That(result.Addresses, Is.EqualTo(new[] { First }));
		}

		[Test]
		public void Select_WhenSameAddressesInDifferentOrder_ReturnsConsensus()
		{
			// arrange
			var answers = new IPAddress[]?[]
			{
				new[] { First, Second },
				new[] { Second, First, First }
			};

			// act
			var result = DnsAddressConsensus.Select(answers);

			// assert
			Assert.That(result.AnySuccess, Is.True);
			Assert.That(result.Addresses, Is.EquivalentTo(new[] { First, Second }));
		}

		[Test]
		public void Select_WhenResolversDisagree_ReturnsEmptyAddresses()
		{
			// arrange
			var answers = new IPAddress[]?[]
			{
				new[] { First },
				new[] { Second }
			};

			// act
			var result = DnsAddressConsensus.Select(answers);

			// assert
			Assert.That(result.AnySuccess, Is.True);
			Assert.That(result.Addresses, Is.Empty);
		}

		[Test]
		public void Select_WhenAllResolversReturnNoRecords_ReturnsSuccessWithoutAddresses()
		{
			// arrange
			var answers = new IPAddress[]?[]
			{
				Array.Empty<IPAddress>(),
				Array.Empty<IPAddress>()
			};

			// act
			var result = DnsAddressConsensus.Select(answers);

			// assert
			Assert.That(result.AnySuccess, Is.True);
			Assert.That(result.Addresses, Is.Empty);
		}

		[Test]
		public void Select_WhenOneResolverReturnsRecordsAndAnotherReturnsNone_ReturnsEmptyAddresses()
		{
			// arrange
			var answers = new IPAddress[]?[]
			{
				new[] { First },
				Array.Empty<IPAddress>()
			};

			// act
			var result = DnsAddressConsensus.Select(answers);

			// assert
			Assert.That(result.AnySuccess, Is.True);
			Assert.That(result.Addresses, Is.Empty);
		}

		[Test]
		public void Select_WhenFailuresMixWithConflictingAnswers_ReturnsEmptyAddresses()
		{
			// arrange
			var answers = new IPAddress[]?[]
			{
				null,
				new[] { First },
				new[] { Second }
			};

			// act
			var result = DnsAddressConsensus.Select(answers);

			// assert
			Assert.That(result.AnySuccess, Is.True);
			Assert.That(result.Addresses, Is.Empty);
		}

		[Test]
		public void Select_WhenFailureMixWithSingleEmptyAnswer_ReturnsSuccessWithoutAddresses()
		{
			// arrange
			var answers = new IPAddress[]?[]
			{
				null,
				Array.Empty<IPAddress>()
			};

			// act
			var result = DnsAddressConsensus.Select(answers);

			// assert
			Assert.That(result.AnySuccess, Is.True);
			Assert.That(result.Addresses, Is.Empty);
		}

		[Test]
		public void Select_WhenAllResolversFail_ReturnsNoSuccess()
		{
			// arrange
			var answers = new IPAddress[]?[] { null, null };

			// act
			var result = DnsAddressConsensus.Select(answers);

			// assert
			Assert.That(result.AnySuccess, Is.False);
			Assert.That(result.Addresses, Is.Empty);
		}

		[Test]
		public void Select_WhenSomeResolversFail_IgnoresFailures()
		{
			// arrange
			var answers = new IPAddress[]?[]
			{
				null,
				new[] { First },
				new[] { First }
			};

			// act
			var result = DnsAddressConsensus.Select(answers);

			// assert
			Assert.That(result.AnySuccess, Is.True);
			Assert.That(result.Addresses, Is.EqualTo(new[] { First }));
		}

		[Test]
		public void Select_WhenSingleResolverAnswers_ReturnsItsAddresses()
		{
			// arrange
			var answers = new IPAddress[]?[] { new[] { First } };

			// act
			var result = DnsAddressConsensus.Select(answers);

			// assert
			Assert.That(result.AnySuccess, Is.True);
			Assert.That(result.Addresses, Is.EqualTo(new[] { First }));
		}
	}
}
