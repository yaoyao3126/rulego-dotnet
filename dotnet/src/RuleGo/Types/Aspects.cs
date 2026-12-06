namespace RuleGo.Types;

/// <summary>An interception point. Lower <see cref="Order"/> runs first; <see cref="New"/> gives each engine its own copy.</summary>
public interface IAspect
{
    int Order { get; }
    IAspect New();
}

public interface INodeAspect : IAspect { bool PointCut(IRuleContext ctx, RuleMsg msg, string relationType); }
public interface IBeforeAspect : INodeAspect { RuleMsg Before(IRuleContext ctx, RuleMsg msg, string relationType); }
public interface IAfterAspect : INodeAspect { RuleMsg After(IRuleContext ctx, RuleMsg msg, Exception? err, string relationType); }
/// <summary>Returning false skips the node's OnMsg; the aspect is then responsible for continuing the flow.</summary>
public interface IAroundAspect : INodeAspect { ValueTask<(RuleMsg Msg, bool Proceed)> AroundAsync(IRuleContext ctx, RuleMsg msg, string relationType); }
/// <summary>Throwing from Start rejects the message.</summary>
public interface IStartAspect : INodeAspect { RuleMsg Start(IRuleContext ctx, RuleMsg msg); }
public interface IEndAspect : INodeAspect { RuleMsg End(IRuleContext ctx, RuleMsg msg, Exception? err, string relationType); }
public interface ICompletedAspect : INodeAspect { RuleMsg Completed(IRuleContext ctx, RuleMsg msg); }
public interface IOnChainBeforeInitAspect : IAspect { void OnChainBeforeInit(Config config, RuleChain def); }
public interface IOnNodeBeforeInitAspect : IAspect { void OnNodeBeforeInit(Config config, RuleNode def); }
public interface IOnCreatedAspect : IAspect { void OnCreated(INodeCtx chainCtx); }
public interface IOnReloadAspect : IAspect { void OnReload(INodeCtx parentCtx, INodeCtx ctx); }
public interface IOnDestroyAspect : IAspect { void OnDestroy(INodeCtx chainCtx); }

public sealed class AspectList(IEnumerable<IAspect> aspects)
{
    public static readonly AspectList Empty = new([]);
    private readonly IAspect[] _items = [.. aspects.OrderBy(a => a.Order)];

    public IReadOnlyList<IAspect> Items => _items;
    public int Count => _items.Length;
    public T[] Of<T>() where T : IAspect => [.. _items.OfType<T>()];
}
