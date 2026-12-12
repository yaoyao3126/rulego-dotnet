namespace RuleGo.AI.Utils;

/// <summary>A typed key for values carried in a <see cref="Context"/> (Go: utils/contextx.Key).</summary>
public sealed class ContextKey<T>(string name) where T : class
{
    public string Name { get; } = name;
    public T? Get(Context ctx) => ctx.Value(this) as T;
    public Context With(Context ctx, T value) => ctx.WithValue(this, value);
    public override string ToString() => Name;
}
