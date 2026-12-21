using Soenneker.Maf.Dtos.Options;
using System.Threading.Tasks;
using Soenneker.Maf.Pool.Abstract;
using Soenneker.Tests.HostedUnit;

namespace Soenneker.Maf.Pool.Tests;

[ClassDataSource<Host>(Shared = SharedType.PerTestSession)]
public sealed class MafPoolTests : HostedUnitTest
{
    private readonly IMafPool _util;

    public MafPoolTests(Host host) : base(host)
    {
        _util = Resolve<IMafPool>(true);
    }

    [Test]
    public async Task Concurrent_additions_remain_visible_after_growth()
    {
        const string pool = "concurrent";
        await Parallel.ForAsync(0, 128, async (index, token) =>
        {
            string key = index.ToString();
            var entry = new MafPoolEntry(key, new MafOptions());
            await _util.Add(pool, key, entry, token);
            if (!_util.TryGet(pool, key, out IMafPoolEntry? found) || !ReferenceEquals(found, entry))
                throw new System.InvalidOperationException("Entry missing after registration.");
        });

        await Assert.That((await _util.GetRemainingQuotas(pool)).Count).IsEqualTo(128);
    }
}
