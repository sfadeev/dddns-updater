namespace DnsUpdater.Tests.Services.Scheduling
{
	/// <summary>
	/// Minimal deterministic TimeProvider for timer-based background services.
	/// Timers fire only when the test advances time.
	/// </summary>
	public sealed class ManualTimeProvider : TimeProvider
	{
		private readonly object _sync = new();
		private readonly List<ManualTimer> _timers = [];
		private DateTimeOffset _now;
		private int _timerCreateCount;
		private TaskCompletionSource _timerChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);

		public ManualTimeProvider(DateTimeOffset? now = null)
		{
			_now = now ?? new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
		}

		public override DateTimeOffset GetUtcNow()
		{
			lock (_sync)
			{
				return _now;
			}
		}

		public TimeSpan? NextDelay
		{
			get
			{
				lock (_sync)
				{
					var next = _timers.Where(timer => timer.IsActive).OrderBy(timer => timer.DueAt).FirstOrDefault();

					return next == null ? null : next.DueAt!.Value - _now;
				}
			}
		}

		public async Task WaitForActiveTimerAsync()
		{
			while (true)
			{
				Task wait;

				lock (_sync)
				{
					if (_timers.Any(timer => timer.IsActive))
					{
						return;
					}

					wait = _timerChanged.Task;
				}

				await wait;
			}
		}

		public int TimerCreateCount
		{
			get
			{
				lock (_sync)
				{
					return _timerCreateCount;
				}
			}
		}

		public Task WaitForTimerCreatesAsync(int count)
		{
			lock (_sync)
			{
				if (_timerCreateCount >= count)
				{
					return Task.CompletedTask;
				}

				return WaitForTimerCreatesCoreAsync(count);
			}
		}

		private async Task WaitForTimerCreatesCoreAsync(int count)
		{
			while (true)
			{
				Task wait;

				lock (_sync)
				{
					if (_timerCreateCount >= count)
					{
						return;
					}

					wait = _timerChanged.Task;
				}

				await wait;
			}
		}

		public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
		{
			var timer = new ManualTimer(this, callback, state);

			lock (_sync)
			{
				_timers.Add(timer);
				_timerCreateCount++;
				timer.SetDueTimeLocked(_now, dueTime, period);
				SignalTimerChangedLocked();
			}

			return timer;
		}

		public void Advance(TimeSpan delta)
		{
			if (delta < TimeSpan.Zero)
			{
				throw new ArgumentOutOfRangeException(nameof(delta));
			}

			DateTimeOffset target;

			lock (_sync)
			{
				target = _now + delta;
			}

			while (true)
			{
				List<(TimerCallback Callback, object? State)> callbacks;

				lock (_sync)
				{
					var next = _timers
						.Where(timer => timer.IsActive)
						.OrderBy(timer => timer.DueAt)
						.FirstOrDefault();

					if (next == null || next.DueAt > target)
					{
						_now = target;

						return;
					}

					_now = next.DueAt!.Value;
					callbacks = [];

					foreach (var timer in _timers
						         .Where(timer => timer.IsActive && timer.DueAt <= _now)
						         .OrderBy(timer => timer.DueAt)
						         .ToArray())
					{
						timer.DueAt = null;

						if (timer.Period != Timeout.InfiniteTimeSpan && timer.Period > TimeSpan.Zero)
						{
							timer.DueAt = _now + timer.Period;
						}

						callbacks.Add((timer.Callback, timer.State));
					}

					SignalTimerChangedLocked();
				}

				foreach (var callback in callbacks)
				{
					callback.Callback(callback.State);
				}
			}
		}

		private void SignalTimerChangedLocked()
		{
			var previous = _timerChanged;

			_timerChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			previous.TrySetResult();
		}

		private sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state)
			: ITimer
		{
			public TimerCallback Callback { get; } = callback;

			public object? State { get; } = state;

			public DateTimeOffset? DueAt { get; set; }

			public TimeSpan Period { get; private set; } = Timeout.InfiniteTimeSpan;

			public bool Disposed { get; private set; }

			public bool IsActive => Disposed == false && DueAt != null;

			public void SetDueTimeLocked(DateTimeOffset now, TimeSpan dueTime, TimeSpan period)
			{
				DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : now + dueTime;
				Period = period;
			}

			public bool Change(TimeSpan dueTime, TimeSpan period)
			{
				lock (owner._sync)
				{
					if (Disposed)
					{
						return false;
					}

					SetDueTimeLocked(owner._now, dueTime, period);
					owner.SignalTimerChangedLocked();

					return true;
				}
			}

			public void Dispose()
			{
				lock (owner._sync)
				{
					if (Disposed)
					{
						return;
					}

					Disposed = true;
					DueAt = null;
					owner.SignalTimerChangedLocked();
				}
			}

			public ValueTask DisposeAsync()
			{
				Dispose();

				return ValueTask.CompletedTask;
			}
		}
	}
}
