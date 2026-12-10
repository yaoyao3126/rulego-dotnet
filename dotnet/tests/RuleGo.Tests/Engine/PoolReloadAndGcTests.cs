namespace RuleGo.Tests.Engine;

/// <summary>Whole-pool reload keeps every engine serving; the cache collector starts only when something can expire.</summary>
public class PoolReloadAndGcTests
{
    [Fact]
    public async Task EnginePoolReload_KeepsEnginesServing()
    {
        var pool = new RuleEnginePool();
        var (a, b) = (T.Id(), T.Id());
        var ea = pool.New(a, T.Chain(a, [T.Js("s")], []));
        var eb = pool.New(b, T.Chain(b, [T.Js("s")], []));
        try
        {
            pool.Reload();
            Assert.Equal(RelationTypes.Success, (await T.Run(ea, T.Msg("M", "{}"))).Relation);
            Assert.Equal(RelationTypes.Success, (await T.Run(eb, T.Msg("M", "{}"))).Relation);
        }
        finally { pool.Stop(); }
    }

    [Fact]
    public async Task StartGc_RemovesExpiredItems_OnlyWhenSomethingExpires()
    {
        using var cache = new MemoryCache(TimeSpan.FromMilliseconds(20));
        cache.Set("keep", 1);
        cache.StartGc();
        cache.Set("gone", 2, "30ms");
        cache.StartGc();
        await T.Until(() => cache.Count == 1, 3000, "expired item collected");
        Assert.Equal(1, cache.Get("keep"));
    }
}
