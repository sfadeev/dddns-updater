using DnsUpdater.Models;

namespace DnsUpdater.Tests.Models
{
	public class ResultTests
	{
		[Test]
		public void NewResult_DefaultsToFailure()
		{
			// act
			var result = new Result();

			// assert
			Assert.That(result.Status, Is.EqualTo(ResultStatus.Failure));
			Assert.That(result.Success, Is.False);
		}

		[Test]
		public void CreateSuccessResult_SetsSuccessStatus()
		{
			// act
			var result = Result.CreateSuccessResult();

			// assert
			Assert.That(result.Status, Is.EqualTo(ResultStatus.Success));
			Assert.That(result.Success, Is.True);
		}

		[Test]
		public void CreateUpToDateResult_SetsUpToDateStatus()
		{
			// act
			var result = Result.CreateUpToDateResult("already");

			// assert
			Assert.That(result.Status, Is.EqualTo(ResultStatus.UpToDate));
			Assert.That(result.Success, Is.False);
			Assert.That(result.Error, Is.EqualTo("already"));
		}

		[Test]
		public void AsResult_PreservesUpToDateStatus()
		{
			// arrange
			var result = Result.CreateUpToDateResult("already");

			// act
			var converted = result.AsResult();

			// assert
			Assert.That(converted.Status, Is.EqualTo(ResultStatus.UpToDate));
			Assert.That(converted.Success, Is.False);
			Assert.That(converted.Error, Is.EqualTo("already"));
		}
	}
}
