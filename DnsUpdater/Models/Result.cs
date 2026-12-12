namespace DnsUpdater.Models
{
	public enum ResultStatus
	{
		/// <summary>The operation failed.</summary>
		Failure = 0,

		/// <summary>The operation completed and changed the target state.</summary>
		Success = 1,

		/// <summary>
		/// The target state was already in place, so nothing had to be changed.
		/// This is not an error.
		/// </summary>
		UpToDate = 2
	}

	public class Result<TData>
	{
		public ResultStatus Status { get; init; } = ResultStatus.Failure;

		public bool Success => Status == ResultStatus.Success;
		
		public string? Error { get; init; }
		
		public TData? Data { get; init; }

		public Result AsResult()
		{
			return Result.Create(Status, Error);
		}
	}

	public class Result : Result<Result>
	{
		public static Result Create(ResultStatus status, string? message = null)
		{
			return new Result { Status = status, Error = message };
		}

		public static Result CreateSuccessResult()
		{
			return Create(ResultStatus.Success);
		}
		
		public static Result CreateErrorResult(string? message = null)
		{
			return Create(ResultStatus.Failure, message);
		}

		public static Result CreateUpToDateResult(string? message = null)
		{
			return Create(ResultStatus.UpToDate, message);
		}
		
		public static Result<TData> CreateSuccessResult<TData>(TData? data = default)
		{
			return new Result<TData> { Status = ResultStatus.Success, Data = data };
		}
		
		public static Result<TData> CreateErrorResult<TData>(string? message = null)
		{
			return new Result<TData> { Status = ResultStatus.Failure, Error = message };
		}
	}
}
