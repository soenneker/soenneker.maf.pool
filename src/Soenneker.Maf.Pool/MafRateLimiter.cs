using Soenneker.Asyncs.Locks;
using Soenneker.Extensions.ValueTask;
using Soenneker.Maf.Dtos.Options;
using Soenneker.Maf.Pool.Abstract;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Soenneker.Maf.Pool;

/// <inheritdoc cref="IMafRateLimiter" />
public sealed class MafRateLimiter : IMafRateLimiter
{
    private readonly Queue<long>? _seconds;
    private readonly Queue<long>? _minutes;
    private readonly Queue<long>? _days;
    private readonly Queue<(long Timestamp, int Tokens)>? _tokenDays;
    private readonly int _secondLimit;
    private readonly int _minuteLimit;
    private readonly int? _dayLimit;
    private readonly int _tokenLimit;
    private readonly AsyncLock? _lock;
    private long _tokenSum;

    public MafRateLimiter(MafOptions options)
    {
        _secondLimit = options.RequestsPerSecond ?? int.MaxValue;
        _minuteLimit = options.RequestsPerMinute ?? int.MaxValue;
        _dayLimit = options.RequestsPerDay;
        _tokenLimit = options.TokensPerDay ?? int.MaxValue;

        if (options.RequestsPerSecond.HasValue) _seconds = new();
        if (options.RequestsPerMinute.HasValue) _minutes = new();
        // One token record is enqueued per accepted request, with the same daily cutoff.
        if (options.TokensPerDay.HasValue) _tokenDays = new();
        else if (options.RequestsPerDay.HasValue) _days = new();

        if (_seconds != null || _minutes != null || _days != null || _tokenDays != null)
            _lock = new AsyncLock();
    }

    public ValueTask<bool> TryConsume(CancellationToken cancellationToken = default) => TryConsume(1, cancellationToken);

    /// <summary>
    /// Attempts to consume.
    /// </summary>
    /// <param name="tokens">Tokens for the try consume operation.</param>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <returns>true if the requested update was applied; otherwise, false.</returns>
    public ValueTask<bool> TryConsume(int tokens, CancellationToken cancellationToken = default) =>
        _lock is null ? ValueTask.FromResult(true) : TryConsumeLimited(tokens, cancellationToken);

    private ValueTask<bool> TryConsumeLimited(int tokens, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested || !_lock!.TryLock(out Releaser lease))
            return ConsumeSlow(tokens, cancellationToken);

        using (lease)
            return ValueTask.FromResult(ConsumeUnderLock(tokens));
    }

    private async ValueTask<bool> ConsumeSlow(int tokens, CancellationToken cancellationToken)
    {
        using (await _lock!.Lock(cancellationToken).NoSync())
            return ConsumeUnderLock(tokens);
    }

    private bool ConsumeUnderLock(int tokens)
    {
        long now = DateTime.UtcNow.Ticks;
        Cleanup(now);
        if (_seconds?.Count >= _secondLimit || _minutes?.Count >= _minuteLimit ||
            DailyCount >= _dayLimit || (_tokenDays is not null && _tokenSum + tokens > _tokenLimit))
            return false;

        _seconds?.Enqueue(now);
        _minutes?.Enqueue(now);
        _days?.Enqueue(now);
        if (_tokenDays is not null && (tokens != 0 || _dayLimit.HasValue))
        {
            _tokenDays.Enqueue((now, tokens));
            _tokenSum += tokens;
        }

        return true;
    }

    public ValueTask<(int Second, int Minute, int Day)> GetRemaining(CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return RemainingSlow(cancellationToken);

        if (_lock is null)
            return ValueTask.FromResult((int.MaxValue, int.MaxValue, int.MaxValue));

        if (!_lock.TryLock(out Releaser lease))
            return RemainingSlow(cancellationToken);

        using (lease)
            return ValueTask.FromResult(RemainingUnderLock());
    }

    private async ValueTask<(int Second, int Minute, int Day)> RemainingSlow(CancellationToken cancellationToken)
    {
        if (_lock is null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return (int.MaxValue, int.MaxValue, int.MaxValue);
        }

        using (await _lock.Lock(cancellationToken).NoSync())
            return RemainingUnderLock();
    }

    private (int Second, int Minute, int Day) RemainingUnderLock()
    {
        Cleanup(DateTime.UtcNow.Ticks);
        return (Math.Max(0, _secondLimit - (_seconds?.Count ?? 0)),
            Math.Max(0, _minuteLimit - (_minutes?.Count ?? 0)),
            _dayLimit is int limit ? Math.Max(0, limit - DailyCount) : int.MaxValue);
    }

    private int DailyCount => _days?.Count ?? _tokenDays?.Count ?? 0;

    private void Cleanup(long now)
    {
        if (_seconds is not null) CleanupWindow(_seconds, now - TimeSpan.TicksPerSecond);
        if (_minutes is not null) CleanupWindow(_minutes, now - TimeSpan.TicksPerMinute);
        long cutoff = now - TimeSpan.TicksPerDay;
        if (_days is not null) CleanupWindow(_days, cutoff);
        if (_tokenDays is not null)
        {
            while (_tokenDays.TryPeek(out var item) && item.Timestamp < cutoff)
            {
                _tokenDays.Dequeue();
                _tokenSum -= item.Tokens;
            }
        }
    }

    private static void CleanupWindow(Queue<long> window, long cutoff)
    {
        while (window.TryPeek(out long timestamp) && timestamp < cutoff)
            window.Dequeue();
    }
}
