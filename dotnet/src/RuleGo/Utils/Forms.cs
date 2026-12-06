using System.Collections;
using System.Reflection;
namespace RuleGo.Utils;

/// <summary>Builds visual-editor forms from component configuration classes.</summary>
public static class Forms
{
    public static ComponentForm GetComponentForm(INode component)
    {
        var t = component.GetType();
        var label = t.Name;
        List<string> relations = [RelationTypes.Success, RelationTypes.Failure];
        var kind = ComponentKinds.Native;
        var lower = label.ToLowerInvariant();
        if (component.Type == "iterator") relations = [RelationTypes.True, RelationTypes.False, RelationTypes.Success, RelationTypes.Failure];
        else if (lower.Contains("filter")) relations = [RelationTypes.True, RelationTypes.False, RelationTypes.Failure];
        else if (lower.Contains("switch")) relations = [];
        else if (component is Endpoints.IEndpoint) (relations, kind) = ([], ComponentKinds.Endpoint);

        var ns = t.Namespace ?? "";
        const string prefix = "RuleGo.Components.";
        var form = new ComponentForm
        {
            Label = label,
            Type = component.Type,
            Category = ns.StartsWith(prefix, StringComparison.Ordinal) ? ns[prefix.Length..].ToLowerInvariant() : ns,
            Fields = GetConfig(component) is { } cfg ? GetFields(cfg) : null,
            RelationTypes = relations,
            ComponentKind = kind,
        };
        if (component is IComponentDef d) Cover(form, d.Def());
        if (component is ICategory c) form.Category = c.Category;
        if (component is IDesc desc) form.Desc = desc.Desc;
        return form;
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
            if (p.Info.GetCustomAttribute<SquashAttribute>() is not null) { if (value is not null) fields.AddRange(GetFields(value)); continue; }
            var a = p.Info.GetCustomAttribute<FieldAttribute>() ?? new FieldAttribute();
            var type = GoTypes.Name(p.Info.PropertyType);
            List<Dict>? rules = null;
            if (a.Required) rules = [new() { ["required"] = true, ["message"] = "This field is required" }];
            if (a.Rules.Length > 0 && GoJson.TryParse(a.Rules, out var parsed) && parsed is List<object?> l)
                (rules ??= []).AddRange(l.OfType<Dict>());
            fields.Add(new()
            {
                Name = p.Name, Type = type, DefaultValue = value, Label = a.Label, Desc = a.Desc, Rules = rules, Validate = a.Validate,
                Fields = type == "struct" && value is not null ? GetFields(value) : null,
                Component = a.Component.Length > 0 ? GoJson.TryParse(a.Component, out var c) ? c as Dict : null : null,
                Ref = a.Ref, Group = a.Group,
            });
        }
        return fields;
    }
}
