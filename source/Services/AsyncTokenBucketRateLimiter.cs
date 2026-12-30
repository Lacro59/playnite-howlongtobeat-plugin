using System;
using System.Threading;
using System.Threading.Tasks;

namespace HowLongToBeat.Services
{
    /// <summary>
    /// Simple async token bucket limiter.
    /// Limits average request rate while allowing short bursts.
    /// </summary>
    public sealed class AsyncTokenBucketRateLimiter
    {
        private readonly object _syncRoot = new object();
        private readonly double _tokensPerSecond;
        private readonly double _capacity;
        private double _tokens;
        private DateTime _lastRefillUtc;
        private DateTime _pausedUntilUtc = DateTime.MinValue;

        /// <summary>
        /// Initializes a new instance of the <see cref="AsyncTokenBucketRateLimiter"/> class.
        /// </summary>
        /// <param name="tokensPerSecond">Average refill rate in tokens per second.</param>
        /// <param name="burstCapacity">Maximum burst size.</param>
        public AsyncTokenBucketRateLimiter(double tokensPerSecond, int burstCapacity)
        {
            if (tokensPerSecond <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(tokensPerSecond));
            }

            if (burstCapacity <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(burstCapacity));
            }

            _tokensPerSecond = tokensPerSecond;
            _capacity = burstCapacity;
            _tokens = burstCapacity;
            _lastRefillUtc = DateTime.UtcNow;
        }

        /// <summary>
        /// Extends the global pause window until at least <paramref name="utcTime"/>.
        /// Never shortens an existing longer pause.
        /// </summary>
        /// <param name="utcTime">UTC timestamp until which requests should wait.</param>
        public void PauseUntil(DateTime utcTime)
        {
            DateTime targetUtc = utcTime.Kind == DateTimeKind.Utc ? utcTime : utcTime.ToUniversalTime();
            lock (_syncRoot)
            {
                if (targetUtc > _pausedUntilUtc)
                {
                    _pausedUntilUtc = targetUtc;
                }
            }
        }

        /// <summary>
        /// Returns the remaining global pause duration, or <see cref="TimeSpan.Zero"/> when not paused.
        /// </summary>
        public TimeSpan GetRemainingPause()
        {
            lock (_syncRoot)
            {
                TimeSpan remaining = _pausedUntilUtc - DateTime.UtcNow;
                return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
            }
        }

        /// <summary>
        /// Waits asynchronously until any global pause has elapsed and one token can be consumed.
        /// </summary>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>Total wait duration in milliseconds.</returns>
        public async Task<int> WaitAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            int totalWaitMs = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                int waitMs = 0;
                lock (_syncRoot)
                {
                    DateTime nowUtc = DateTime.UtcNow;
                    if (nowUtc < _pausedUntilUtc)
                    {
                        double remainingMs = Math.Ceiling((_pausedUntilUtc - nowUtc).TotalMilliseconds);
                        waitMs = remainingMs >= int.MaxValue ? int.MaxValue : (int)remainingMs;
                        if (waitMs < 5)
                        {
                            waitMs = 5;
                        }
                    }
                    else
                    {
                        if (_pausedUntilUtc > DateTime.MinValue)
                        {
                            // Resume gently with at most one token instead of releasing a full burst after a 429 pause.
                            _tokens = Math.Min(_tokens, 1d);
                            _lastRefillUtc = nowUtc;
                            _pausedUntilUtc = DateTime.MinValue;
                        }
                        else
                        {
                            double elapsedSeconds = (nowUtc - _lastRefillUtc).TotalSeconds;
                            if (elapsedSeconds > 0)
                            {
                                _tokens = Math.Min(_capacity, _tokens + (elapsedSeconds * _tokensPerSecond));
                                _lastRefillUtc = nowUtc;
                            }
                        }

                        if (_tokens >= 1d)
                        {
                            _tokens -= 1d;
                            return totalWaitMs;
                        }

                        double missingTokens = 1d - _tokens;
                        double refillWaitMs = Math.Ceiling((missingTokens / _tokensPerSecond) * 1000d);
                        waitMs = refillWaitMs >= int.MaxValue ? int.MaxValue : (int)refillWaitMs;
                        if (waitMs < 5)
                        {
                            waitMs = 5;
                        }
                    }
                }

                totalWaitMs += waitMs;
                await Task.Delay(waitMs, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
