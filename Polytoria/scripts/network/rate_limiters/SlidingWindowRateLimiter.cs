// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace Polytoria.Networking.RateLimiters;

public class SlidingWindowRateLimiter(int maxMessages, TimeSpan timeWindow)
{
	private readonly Queue<long> _timestamps = new();
	private readonly int _maxMessages = ValidateMaxMessages(maxMessages);
	private readonly TimeSpan _timeWindow = ValidateTimeWindow(timeWindow);
	private readonly Func<long> _getTimestamp = Stopwatch.GetTimestamp;
	private readonly Lock _lock = new();

	internal SlidingWindowRateLimiter(int maxMessages, TimeSpan timeWindow, Func<long> getTimestamp)
		: this(ValidateMaxMessages(maxMessages), ValidateTimeWindow(timeWindow))
	{
		_getTimestamp = getTimestamp ?? throw new ArgumentNullException(nameof(getTimestamp));
	}

	public bool TryAccept()
	{
		lock (_lock) return TryAcceptAt(_getTimestamp());
	}

	// Server-generated transport timestamps preserve arrival cadence when the
	// main thread drains several seconds of queued packets in one frame.
	internal bool TryAcceptAt(long timestamp)
	{
		lock (_lock)
		{
			long now = timestamp;

			// Remove old timestamps
			while (_timestamps.Count > 0 && Stopwatch.GetElapsedTime(_timestamps.Peek(), now) > _timeWindow)
			{
				_timestamps.Dequeue();
			}

			// Check if under limit
			if (_timestamps.Count >= _maxMessages)
			{
				return false;
			}

			_timestamps.Enqueue(now);
			return true;
		}
	}

	public int GetCurrentCount()
	{
		lock (_lock)
		{
			long now = _getTimestamp();
			int count = 0;
			// Receipt-timestamped packets may still be waiting for main-thread
			// dispatch with timestamps older than this inspection clock. Keep this
			// query read-only so it cannot erase receipts before those packets drain.
			foreach (long timestamp in _timestamps)
				if (Stopwatch.GetElapsedTime(timestamp, now) <= _timeWindow) count++;
			return count;
		}
	}

	private static int ValidateMaxMessages(int maxMessages) => maxMessages > 0
		? maxMessages
		: throw new ArgumentOutOfRangeException(nameof(maxMessages), "Message limit must be positive.");

	private static TimeSpan ValidateTimeWindow(TimeSpan timeWindow) => timeWindow > TimeSpan.Zero
		? timeWindow
		: throw new ArgumentOutOfRangeException(nameof(timeWindow), "Time window must be positive.");
}
