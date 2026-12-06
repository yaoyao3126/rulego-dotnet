using System.Reflection;
using System.Runtime.Loader;
using RuleGo.Components;
namespace RuleGo.Engine;

public sealed class RuleComponentRegistry : IComponentRegistry
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, INode> _components = [];
    private readonly Dictionary<string, string> _aliases = [];
    private readonly Dictionary<string, IReadOnlyList<INode>> _plugins = [];

    /// <summary>The process-wide registry, preloaded with every builtin component.</summary>
    public static RuleComponentRegistry Default { get; } = CreateDefault();

    private static RuleComponentRegistry CreateDefault()
    {
        var r = new RuleComponentRegistry();
        foreach (var node in Builtins.All) r.Register(node);
        return r;
    }

    public void Register(INode node)
    {
        lock (_lock)
            if (!_components.TryAdd(node.Type, node)) throw new RuleGoException("the component already exists. componentType=" + node.Type);
    }

    public void RegisterAlias(string primaryType, params string[] aliases)
    {
        lock (_lock)
        {
            if (!_components.TryGetValue(primaryType, out var node)) throw new RuleGoException($"component not found: {primaryType}");
            foreach (var alias in aliases)
            {
                if (alias == primaryType) continue;
                if (!_components.TryAdd(alias, node)) throw new RuleGoException($"alias conflicts with existing component: {alias}");
                _aliases[alias] = primaryType;
            }
        }
    }

    /// <summary>Loads a .NET assembly containing an <see cref="IPluginRegistry"/> with a public parameterless constructor.</summary>
    public void RegisterPlugin(string name, string file)
    {
        IReadOnlyList<INode> nodes;
        try
        {
            var asm = new AssemblyLoadContext("rulego-plugin:" + name, isCollectible: true).LoadFromAssemblyPath(Path.GetFullPath(file));
            var type = asm.GetExportedTypes().FirstOrDefault(t => t is { IsClass: true, IsAbstract: false } && t.IsAssignableTo(typeof(IPluginRegistry)))
                ?? throw new RuleGoException("invalid plugin");
            var plugin = (IPluginRegistry)Activator.CreateInstance(type)!;
            plugin.Init();
            nodes = plugin.Components();
        }
        catch (Exception e) when (e is IOException or BadImageFormatException or ReflectionTypeLoadException or MissingMethodException)
        {
            throw new RuleGoException($"load plugin {file}: {e.Message}", e);
        }
        lock (_lock)
        {
            if (nodes.FirstOrDefault(n => _components.ContainsKey(n.Type)) is { } dup) throw new RuleGoException("the component already exists. componentType=" + dup.Type);
            foreach (var n in nodes) _components[n.Type] = n;
            _plugins[name] = nodes;
        }
    }

    /// <summary>Removes a component, an alias, or every component of a plugin.</summary>
    public void Unregister(string componentType)
    {
        lock (_lock)
        {
            if (_aliases.Remove(componentType)) { _components.Remove(componentType); return; }
            foreach (var a in _aliases.Where(p => p.Value == componentType).Select(p => p.Key).ToList()) { _aliases.Remove(a); _components.Remove(a); }
            var removed = false;
            if (_plugins.Remove(componentType, out var nodes)) { foreach (var n in nodes) _components.Remove(n.Type); removed = true; }
            removed |= _components.Remove(componentType);
            if (!removed) throw new RuleGoException($"component not found. componentType={componentType}");
        }
    }

    public INode NewNode(string componentType)
    {
        INode? node;
        lock (_lock)
            if (!_components.TryGetValue(componentType, out node)) throw new RuleGoException($"component not found. componentType={componentType}");
        return node.New();
    }

    public Dictionary<string, INode> GetComponents() { lock (_lock) return new(_components); }

    public ComponentFormList GetComponentForms()
    {
        var list = new ComponentFormList();
        foreach (var c in GetComponents().Values) list[c.Type] = Forms.GetComponentForm(c.New());
        return list;
    }
}

/// <summary>Layers a custom registry over the default one. The default wins when creating nodes.</summary>
public sealed class CustomComponentRegistry(IComponentRegistry defaults, IComponentRegistry custom) : IComponentRegistry
{
    public IComponentRegistry DefaultComponents => defaults;
    public IComponentRegistry CustomComponents => custom;
    public void Register(INode node) => custom.Register(node);
    public void RegisterPlugin(string name, string file) => custom.RegisterPlugin(name, file);
    public void Unregister(string componentType) => custom.Unregister(componentType);

    public INode NewNode(string type)
    {
        try { return defaults.NewNode(type); }
        catch (RuleGoException) { return custom.NewNode(type); }
    }

    public Dictionary<string, INode> GetComponents()
    {
        var r = defaults.GetComponents();
        foreach (var (k, v) in custom.GetComponents()) r[k] = v;
        return r;
    }

    public ComponentFormList GetComponentForms()
    {
        var r = defaults.GetComponentForms();
        foreach (var (k, v) in custom.GetComponentForms()) r[k] = v;
        return r;
    }
}
