using System.Reflection;
namespace RuleGo.Utils;

/// <summary>Builds visual-editor forms from component configuration classes.</summary>
public static class Forms
{
    public static ComponentForm GetComponentForm(INode component)
    {
        var t = component.GetType();
        var (relations, kind) = Outputs(component);
        var form = new ComponentForm
        {
            Label = t.Name,
            Type = component.Type,
            Category = Category(t.Namespace ?? ""),
            Fields = GetConfig(component) is { } cfg ? GetFields(cfg) : null,
            RelationTypes = relations,
            ComponentKind = kind,
        };
        if (component is IComponentDef d) Cover(form, d.Def());
        if (component is ICategory c) form.Category = c.Category;
        if (component is IDesc desc) form.Desc = desc.Desc;
        return form;
    }

    /// <summary>The relations a component can route to, guessed from its kind and class name, as Go does.</summary>
    private static (List<string> Relations, string Kind) Outputs(INode component)
    {
        var name = component.GetType().Name.ToLowerInvariant();
        if (component.Type == "iterator") return ([RelationTypes.True, RelationTypes.False, RelationTypes.Success, RelationTypes.Failure], ComponentKinds.Native);
        if (name.Contains("filter", StringComparison.Ordinal)) return ([RelationTypes.True, RelationTypes.False, RelationTypes.Failure], ComponentKinds.Native);
        if (name.Contains("switch", StringComparison.Ordinal)) return ([], ComponentKinds.Native);
        return component is Endpoints.IEndpoint ? ([], ComponentKinds.Endpoint) : ([RelationTypes.Success, RelationTypes.Failure], ComponentKinds.Native);
    }

    /// <summary>"RuleGo.Components.Action" is category "action"; any other namespace is its own category.</summary>
    private static string Category(string ns)
    {
        const string prefix = "RuleGo.Components.";
        return ns.StartsWith(prefix, StringComparison.Ordinal) ? ns[prefix.Length..].ToLowerInvariant() : ns;
    }

    private static void Cover(ComponentForm to, ComponentForm def)
    {
        static string Or(string a, string b) => a.Length > 0 ? a : b;
        to.Type = Or(def.Type, to.Type);
        to.Category = Or(def.Category, to.Category);
        if (def.Order != 0) to.Order = def.Order;
        if (def.Fields is { Count: > 0 }) to.Fields = def.Fields;
        to.Label = Or(def.Label, to.Label);
        to.Desc = Or(def.Desc, to.Desc);
        to.RelationTypes = def.RelationTypes ?? to.RelationTypes;
        to.Version = Or(def.Version, to.Version);
        to.ComponentKind = Or(def.ComponentKind, to.ComponentKind);
        to.Icon = Or(def.Icon, to.Icon);
        to.RouterForm = def.RouterForm ?? to.RouterForm;
        to.Disabled = def.Disabled;
    }

    public static object? GetConfig(object component)
    {
        const BindingFlags f = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var p = component.GetType().GetProperty("Config", f);
        // INodeCtx.Config is the engine configuration, not a component's own settings.
        return p is null || p.PropertyType == typeof(Config) ? null : p.GetValue(component);
    }

    public static List<ComponentFormField> GetFields(object config)
    {
        var fields = new List<ComponentFormField>();
        foreach (var p in JsonProps.Of(config.GetType()))
        {
            var value = p.Info.GetValue(config);
            // A squashed struct's fields appear in place of the struct.
            if (p.Info.GetCustomAttribute<SquashAttribute>() is null) fields.Add(Field(p, value));
            else if (value is not null) fields.AddRange(GetFields(value));
        }
        return fields;
    }

    /// <summary>One property's form field; a nested struct carries its own fields.</summary>
    private static ComponentFormField Field(JsonProp p, object? value)
    {
        var a = p.Info.GetCustomAttribute<FieldAttribute>() ?? new FieldAttribute();
        var type = GoTypes.Name(p.Info.PropertyType);
        return new()
        {
            Name = p.Name, Type = type, DefaultValue = value, Label = a.Label, Desc = a.Desc, Rules = Rules(a), Validate = a.Validate,
            Fields = type == "struct" && value is not null ? GetFields(value) : null,
            Component = ParseObject(a.Component),
            Ref = a.Ref, Group = a.Group,
        };
    }

    /// <summary>"Required" as a rule, followed by the attribute's own JSON rules; null when neither is given (an empty JSON list stays empty, as in Go).</summary>
    private static List<Dict>? Rules(FieldAttribute a)
    {
        List<Dict>? rules = a.Required ? [new() { ["required"] = true, ["message"] = "This field is required" }] : null;
        if (a.Rules.Length > 0 && GoJson.TryParse(a.Rules, out var parsed) && parsed is List<object?> l) (rules ??= []).AddRange(l.OfType<Dict>());
        return rules;
    }

    private static Dict? ParseObject(string json) => json.Length > 0 && GoJson.TryParse(json, out var v) ? v as Dict : null;
}
