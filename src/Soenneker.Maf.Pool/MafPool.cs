using Microsoft.Agents.AI;
using Soenneker.Extensions.ValueTask;
using Soenneker.Maf.Cache.Abstract;
using Soenneker.Maf.Dtos.Options;
using Soenneker.Maf.Pool.Abstract;
using Soenneker.Utils.Delay;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Soenneker.Maf.Pool;

public sealed class MafPool : IMafPool
{
    private readonly ConcurrentDictionary<string, SubPool> _subPools = new();
    private readonly IMafCache _cache;

    public MafPool(IMafCache cache)
    {
        _cache = cache;
    }

    public async ValueTask<(AIAgent? agent, IMafPoolEntry? entry)> GetAvailable(string poolId, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_subPools.TryGetValue(poolId, out SubPool? pool))
            {
                await DelayUtil.Delay(TimeSpan.FromMilliseconds(500), null, cancellationToken).NoSync();
                continue;
            }

            var candidates = pool.Candidates;
            if (candidates is null)
            {
                using (await pool.QueueLock.Lock(cancellationToken).NoSync())
                {
                    candidates = pool.Candidates;
                    if (candidates is null)
                    {
                        candidates = new (string Key, IMafPoolEntry Entry, string CacheKey)[pool.OrderedKeys.Count];
                        int index = 0;
                        foreach (string key in pool.OrderedKeys)
                            candidates[index++] = (key, pool.Entries[key], GetCacheKey(poolId, key));

                        pool.Candidates = candidates;
                    }
                }
            }

            foreach ((string key, IMafPoolEntry entry, string cacheKey) in candidates)
            {
                if (!await entry.IsAvailable(cancellationToken).NoSync())
                    continue;

                if (!_subPools.TryGetValue(poolId, out SubPool? active) || !ReferenceEquals(active, pool) ||
                    !pool.Entries.TryGetValue(key, out IMafPoolEntry? stillLive) || !ReferenceEquals(stillLive, entry))
                    continue;

                AIAgent agent = await _cache.Get(cacheKey, entry.Options, cancellationToken).NoSync();
                return (agent, entry);
            }

            await DelayUtil.Delay(TimeSpan.FromMilliseconds(500), null, cancellationToken).NoSync();
        }
    }

    public async ValueTask<(AIAgent? agent, IMafPoolEntry? entry)> GetAvailable(string poolId, TimeSpan waitTimeout,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (waitTimeout == Timeout.InfiniteTimeSpan)
            return await GetAvailable(poolId, cancellationToken).NoSync();

        using var timeout = cancellationToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : new CancellationTokenSource();
        timeout.CancelAfter(waitTimeout);

        try
        {
            return await GetAvailable(poolId, timeout.Token).NoSync();
        }
        catch (OperationCanceledException exception) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            Dictionary<string, (int Second, int Minute, int Day)> quotas = await GetRemainingQuotas(poolId, cancellationToken).NoSync();
            string remaining = quotas.Count == 0 ? "no registered entries" : string.Join("; ", quotas.Select(x =>
                $"{x.Key}: second={x.Value.Second}, minute={x.Value.Minute}, day={x.Value.Day}"));
            throw new TimeoutException(
                $"Timed out after {waitTimeout.TotalSeconds} seconds waiting for an agent in MAF pool '{poolId}'. Remaining request quotas: {remaining}.",
                exception);
        }
    }

    public async ValueTask<Dictionary<string, (int Second, int Minute, int Day)>> GetRemainingQuotas(string poolId, CancellationToken cancellationToken = default)
    {
        if (!_subPools.TryGetValue(poolId, out SubPool? pool))
            return [];

        var result = new Dictionary<string, (int, int, int)>(pool.Candidates?.Length ?? 0);

        foreach (KeyValuePair<string, IMafPoolEntry> kvp in pool.Entries)
        {
            (int Second, int Minute, int Day) quota = await kvp.Value.RemainingQuota(cancellationToken).NoSync();
            result[kvp.Key] = quota;
        }

        return result;
    }

    public async ValueTask Add(string poolId, string entryKey, MafOptions options, CancellationToken cancellationToken = default)
    {
        if (options.AgentFactory == null)
            throw new ArgumentException("AgentFactory must be set on MafOptions", nameof(options));

        var entry = new MafPoolEntry(entryKey, options);
        await Add(poolId, entryKey, entry, cancellationToken);
    }

    public async ValueTask Add(string poolId, string entryKey, IMafPoolEntry entry, CancellationToken cancellationToken = default)
    {
        SubPool pool = _subPools.GetOrAdd(poolId, static _ => new SubPool());

        using (await pool.QueueLock.Lock(cancellationToken).NoSync())
        {
            if (pool.Entries.TryAdd(entryKey, entry))
            {
                LinkedListNode<string> node = pool.OrderedKeys.AddLast(entryKey);
                pool.NodeMap[entryKey] = node;
                pool.Candidates = null;
            }
        }
    }

    public async ValueTask<bool> Remove(string poolId, string entryKey, CancellationToken cancellationToken = default)
    {
        if (!_subPools.TryGetValue(poolId, out SubPool? pool))
            return false;

        using (await pool.QueueLock.Lock(cancellationToken).NoSync())
        {
            if (!pool.Entries.TryRemove(entryKey, out _))
                return false;

            pool.Candidates = null;
            if (pool.NodeMap.Remove(entryKey, out LinkedListNode<string>? node))
                pool.OrderedKeys.Remove(node);
        }

        await _cache.Remove(GetCacheKey(poolId, entryKey), cancellationToken).NoSync();
        return true;
    }

    public async ValueTask Clear(string poolId, CancellationToken cancellationToken = default)
    {
        if (!_subPools.TryRemove(poolId, out SubPool? pool))
            return;

        LinkedList<string> keys;
        using (await pool.QueueLock.Lock(cancellationToken).NoSync())
        {
            keys = pool.OrderedKeys;
            pool.Candidates = null;
            pool.Entries.Clear();
            pool.OrderedKeys = [];
            pool.NodeMap.Clear();
        }

        foreach (string entryKey in keys)
            await _cache.Remove(GetCacheKey(poolId, entryKey), cancellationToken).NoSync();
    }

    public async ValueTask ClearAll(CancellationToken cancellationToken = default)
    {
        _subPools.Clear();
        await _cache.Clear(cancellationToken).NoSync();
    }

    public bool TryGet(string poolId, string entryKey, out IMafPoolEntry? entry)
    {
        entry = null;

        if (!_subPools.TryGetValue(poolId, out SubPool? pool))
            return false;

        return pool.Entries.TryGetValue(entryKey, out entry);
    }

    private static string GetCacheKey(string poolId, string entryKey)
    {
        return $"{poolId.Length}:{poolId}{entryKey}";
    }
}
