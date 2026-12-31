using System.Net;
using ZapretSmart.Core.Community;
using ZapretSmart.Core.Search;
using ZapretSmart.Core.Share;

namespace ZapretSmart.Core.Tests;

public class MetaQuestTests
{
    [Fact]
    public void QuestIsOptInAndExcludedFromCommunityReports()
    {
        Assert.Equal(4, MetaQuest.Targets.Count);
        Assert.All(MetaQuest.Targets, t => Assert.True(SearchTargets.IsValid(t)));
        Assert.Empty(MetaQuest.Targets.Intersect(SearchTargets.Default));
        Assert.False(CommunityReports.IsStandardTargets(MetaQuest.Targets));
    }

    private sealed class Reply(int status, long bytes) : IProber
    {
        public Task<ProbeResult> ProbeAsync(string domain, CancellationToken ct) =>
            Task.FromResult(new ProbeResult(domain, true, TimeSpan.Zero, bytes, null) { HttpStatus = status });
    }

    [Theory]
    [InlineData(MetaQuest.Store, 200, 4096, true)]
    [InlineData(MetaQuest.Store, 200, 0, false)]
    [InlineData(MetaQuest.Store, 302, 0, false)]
    [InlineData(MetaQuest.Store, 403, 120, false)]
    [InlineData(MetaQuest.SignIn, 403, 200, false)]
    [InlineData(MetaQuest.SignIn, 302, 0, true)]
    [InlineData("graph.oculus.com", 400, 144, true)]
    [InlineData("securecdn.oculus.com", 301, 0, true)]
    [InlineData("securecdn.oculus.com", 429, 0, false)]
    [InlineData("graph.oculus.com", 503, 400, false)]
    public async Task DistinguishesStorePageFromServiceReachability(string target, int status, long bytes, bool accepted)
    {
        var prober = new MetaQuest.QuestProber(new Reply(status, bytes));
        if (accepted)
            Assert.True((await prober.ProbeAsync(target, CancellationToken.None)).Ok);
        else
        {
            var error = await Assert.ThrowsAsync<SearchAbortedException>(() => prober.ProbeAsync(target, CancellationToken.None));
            Assert.False(error.EngineError);
            Assert.Contains(SearchTargets.Host(target), error.Message);
        }
    }

    [Fact]
    public async Task UsesShareProxyForConnectWithoutContactingExternalServers()
    {
        string? resolved = null;
        await using var proxy = new ShareProxy(new ShareProxyOptions
        {
            BindAddress = IPAddress.Loopback, Port = 0,
            Resolve = (host, _) =>
            {
                resolved = host;
                return Task.FromResult(Array.Empty<IPAddress>());
            },
        });
        proxy.Start();
        var prober = MetaQuest.CreateProber(proxy, TimeSpan.FromSeconds(5));
        var result = await prober.ProbeAsync("store.example.invalid", CancellationToken.None);
        Assert.Equal("store.example.invalid", resolved);
        Assert.False(result.Ok);
        Assert.Equal(1, Assert.Single(proxy.TakeTallies()).Tally.NameNotFound);
    }
}
