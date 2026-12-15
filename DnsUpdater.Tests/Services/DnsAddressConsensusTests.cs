using System.Net;
using DnsUpdater.Models;
using DnsUpdater.Services;

namespace DnsUpdater.Tests.Services
{
	public class DnsAddressConsensusTests
	{
		private static readonly IPAddress First = IPAddress.Parse("95.86.247.99");
		private static readonly IPAddress Second = IPAddress.Parse("109.161.64.96");

		private static DnsResolverAnswer Answer(string resolver, params IPAddress[] addresses)
		{
			return new DnsResolverAnswer(resolver, addresses, null);
		}

		private static DnsResolverAnswer Failed(string resolver)
		{
			return new DnsResolverAnswer(resolver, null, "timeout");
		}

		[Test]
		public void Select_WhenAllResolversAgree_ReturnsAgreedAddresses()
		{
			// arrange
			var answers = new[]
			{
				Answer("a", First),
				Answer("b", First),
				Answer("system", First)
			};

			// act
			var result = DnsAddressConsensus.Select(answers);

			// assert
			Assert.That(result.Status, Is.EqualTo(DnsResolutionStatus.Agreed));
			Assert.That(result.Addresses, Is.EqualTo(new[] { First }));
		}

		[Test]
		public void Select_WhenSameAddressesInDifferentOrder_ReturnsAgreed()
		{
			// arrange
			var answers = new[]
			{
				Answer("a", First, Second),
				Answer("b", Second, First, First)
			};

			// act
			var result = DnsAddressConsensus.Select(answers);

			// assert
			Assert.That(result.Status, Is.EqualTo(DnsResolutionStatus.Agreed));
			Assert.That(result.Addresses, Is.EquivalentTo(new[] { First, Second }));
		}

		[Test]
		public void Select_WhenResolversDisagree_ReturnsDisagreementAndPreservesAnswers()
		{
			// arrange
			var answers = new[]
			{
				Answer("a", First),
				Answer("b", Second)
			};

			// act
			var result = DnsAddressConsensus.Select(answers);

			// assert
			Assert.That(result.Status, Is.EqualTo(DnsResolutionStatus.Disagreement));
			Assert.That(result.Addresses, Is.Empty);
			Assert.That(result.Answers.Count, Is.EqualTo(2));
			Assert.That(result.Answers[0].Resolver, Is.EqualTo("a"));
			Assert.That(result.Answers[1].Addresses, Is.EqualTo(new[] { Second }));
		}

		[Test]
		public void Select_WhenAllResolversReturnNoRecords_ReturnsNoAddresses()
		{
			// arrange
			var answers = new[]
			{
				Answer("a"),
				Answer("b")
			};

			// act
			var result = DnsAddressConsensus.Select(answers);

			// assert
			Assert.That(result.Status, Is.EqualTo(DnsResolutionStatus.NoAddresses));
			Assert.That(result.Addresses, Is.Empty);
		}

		[Test]
		public void Select_WhenAllResolversFail_ReturnsAllFailed()
		{
			// arrange
			var answers = new[]
			{
				Failed("a"),
				Failed("b")
			};

			// act
			var result = DnsAddressConsensus.Select(answers);

			// assert
			Assert.That(result.Status, Is.EqualTo(DnsResolutionStatus.AllFailed));
			Assert.That(result.Addresses, Is.Empty);
			Assert.That(result.Answers.Count, Is.EqualTo(2));
		}

		[Test]
		public void Select_WhenSomeResolversFail_ReturnsAgreedFromRemaining()
		{
			// arrange
			var answers = new[]
			{
				Failed("a"),
				Answer("b", First),
				Answer("system", First)
			};

			// act
			var result = DnsAddressConsensus.Select(answers);

			// assert
			Assert.That(result.Status, Is.EqualTo(DnsResolutionStatus.Agreed));
			Assert.That(result.Addresses, Is.EqualTo(new[] { First }));
		}

		[Test]
		public void Select_WhenSingleResolverAnswers_ReturnsAgreed()
		{
			// arrange
			var answers = new[]
			{
				Answer("a", First)
			};

			// act
			var result = DnsAddressConsensus.Select(answers);

			// assert
			Assert.That(result.Status, Is.EqualTo(DnsResolutionStatus.Agreed));
			Assert.That(result.Addresses, Is.EqualTo(new[] { First }));
		}

		[Test]
		public void Select_WhenOneResolverReturnsRecordsAndAnotherReturnsNone_ReturnsDisagreement()
		{
			// arrange
			var answers = new[]
			{
				Answer("a", First),
				Answer("b")
			};

			// act
			var result = DnsAddressConsensus.Select(answers);

			// assert
			Assert.That(result.Status, Is.EqualTo(DnsResolutionStatus.Disagreement));
			Assert.That(result.Addresses, Is.Empty);
		}

		[Test]
		public void Select_WhenFailuresMixWithConflictingAnswers_ReturnsDisagreement()
		{
			// arrange
			var answers = new[]
			{
				Failed("a"),
				Answer("b", First),
				Answer("system", Second)
			};

			// act
			var result = DnsAddressConsensus.Select(answers);

			// assert
			Assert.That(result.Status, Is.EqualTo(DnsResolutionStatus.Disagreement));
			Assert.That(result.Addresses, Is.Empty);
		}

		[Test]
		public void Select_WhenFailureMixWithSingleEmptyAnswer_ReturnsNoAddresses()
		{
			// arrange
			var answers = new[]
			{
				Failed("a"),
				Answer("b")
			};

			// act
			var result = DnsAddressConsensus.Select(answers);

			// assert
			Assert.That(result.Status, Is.EqualTo(DnsResolutionStatus.NoAddresses));
			Assert.That(result.Addresses, Is.Empty);
		}
	}
}
