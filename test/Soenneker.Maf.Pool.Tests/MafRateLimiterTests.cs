using System.Threading.Tasks;
using Soenneker.Maf.Dtos.Options;

namespace Soenneker.Maf.Pool.Tests;

public sealed class MafRateLimiterTests
{
    [Test]
    public async Task Zero_token_requests_still_use_the_daily_request_budget()
    {
        var limiter = new MafRateLimiter(new MafOptions { RequestsPerDay = 2, TokensPerDay = 3 });
        await Assert.That(await limiter.TryConsume(0)).IsTrue();
        await Assert.That(await limiter.TryConsume(4)).IsFalse();
        await Assert.That((await limiter.GetRemaining()).Day).IsEqualTo(1);
        await Assert.That(await limiter.TryConsume(2)).IsTrue();
        await Assert.That(await limiter.TryConsume(0)).IsFalse();
        await Assert.That((await limiter.GetRemaining()).Day).IsEqualTo(0);
    }

    [Test]
    public async Task Daily_windows_count_accepted_requests_once()
    {
        var limiter = new MafRateLimiter(new MafOptions { RequestsPerDay = 2, TokensPerDay = 5 });
        await Assert.That(await limiter.TryConsume(3)).IsTrue();
        await Assert.That(await limiter.TryConsume(3)).IsFalse();
        await Assert.That((await limiter.GetRemaining()).Day).IsEqualTo(1);
        await Assert.That(await limiter.TryConsume(1)).IsTrue();
        await Assert.That(await limiter.TryConsume(1)).IsFalse();
        await Assert.That((await limiter.GetRemaining()).Day).IsEqualTo(0);
    }

    [Test]
    public async Task Token_only_limit_does_not_reduce_request_quotas()
    {
        var limiter = new MafRateLimiter(new MafOptions { TokensPerDay = 2 });
        await Assert.That(await limiter.TryConsume(2)).IsTrue();
        await Assert.That(await limiter.TryConsume()).IsFalse();
        var quotas = await limiter.GetRemaining();
        await Assert.That(quotas.Second).IsEqualTo(int.MaxValue);
        await Assert.That(quotas.Minute).IsEqualTo(int.MaxValue);
        await Assert.That(quotas.Day).IsEqualTo(int.MaxValue);
    }

    [Test]
    public async Task Independent_request_windows_stop_at_the_first_limit()
    {
        var limiter = new MafRateLimiter(new MafOptions { RequestsPerMinute = 1, RequestsPerDay = 3 });
        await Assert.That(await limiter.TryConsume()).IsTrue();
        await Assert.That(await limiter.TryConsume()).IsFalse();
        var quotas = await limiter.GetRemaining();
        await Assert.That(quotas.Minute).IsEqualTo(0);
        await Assert.That(quotas.Day).IsEqualTo(2);
    }
}
