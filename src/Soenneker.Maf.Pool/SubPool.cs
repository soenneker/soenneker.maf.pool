using Soenneker.Maf.Pool.Abstract;
using Soenneker.Asyncs.Locks;
using System.Collections.Concurrent;
using System.Collections.Generic;

namespace Soenneker.Maf.Pool;

internal sealed class SubPool
{
    // QueueLock serializes writes. Concurrent readers do not need separate lock stripes.
    public readonly ConcurrentDictionary<string, IMafPoolEntry> Entries = new(concurrencyLevel: 1, capacity: 31);
    public LinkedList<string> OrderedKeys = [];
    public readonly Dictionary<string, LinkedListNode<string>> NodeMap = new();
    public readonly AsyncLock QueueLock = new();

    // Published arrays never change. Writers invalidate the snapshot under QueueLock.
    internal volatile (string Key, IMafPoolEntry Entry, string CacheKey)[]? Candidates;
}
