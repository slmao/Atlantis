using System;
using System.Collections.Generic;
using System.Linq;
using Atlantis.Ui.Core;
using Atlantis.Ui.Core.Bindings;
using Atlantis.Ui.Core.Components;

namespace Atlantis.Ui.Authoring;

public sealed record UiRequiredBindingCandidateInfo(
    string BindingPort,
    UiBindingSemantic Semantic,
    IReadOnlyList<UiCatalogDataPort> CompatiblePorts,
    string? DeclaredDefaultPort,
    string? UniqueDefaultPort)
{
    public bool RequiresExplicitChoice => UniqueDefaultPort is null;
}

// Shared component required-binding candidate resolver used identically by Editor pickers and MCP describe (Spec 0269 R4).
public static class UiBindingCandidateResolver
{
    public static IReadOnlyList<UiRequiredBindingCandidateInfo> ResolveRequiredCandidates(
        UiProjectCatalog? projectCatalog,
        string componentSpecifier)
    {
        if (projectCatalog is null ||
            !projectCatalog.Components.TryGet(componentSpecifier, out UiComponentDefinition? def) ||
            def is null ||
            def.RequiredBindings.Count == 0)
            return Array.Empty<UiRequiredBindingCandidateInfo>();

        var result = new List<UiRequiredBindingCandidateInfo>(def.RequiredBindings.Count);
        foreach (string reqPort in def.RequiredBindings.OrderBy(static k => k, StringComparer.Ordinal))
        {
            UiBindingSemantic semantic = ResolveComponentBindingSemantic(def, reqPort);
            var compatible = projectCatalog.DataPorts.Values
                .Where(p => UiBindableProperties.IsSourceKindCompatible(semantic, p.Kind))
                .OrderBy(static p => p.Name, StringComparer.Ordinal)
                .ToList();
            string? declaredDefault = TryGetDeclaredDefaultPort(def, reqPort, compatible);
            string? uniqueDefault = declaredDefault ?? (compatible.Count == 1 ? compatible[0].Name : null);
            result.Add(new UiRequiredBindingCandidateInfo(reqPort, semantic, compatible, declaredDefault, uniqueDefault));
        }
        return result;
    }

    public static UiBindingSemantic ResolveComponentBindingSemantic(UiComponentDefinition def, string bindingPort)
    {
        int dot = bindingPort.IndexOf('.');
        string widgetType = def.Root.Type ?? "Panel";
        string propName = bindingPort;
        if (dot > 0)
        {
            string partId = bindingPort[..dot];
            propName = bindingPort[(dot + 1)..];
            if (def.Parts.TryGetValue(partId, out UiComponentPartSchema? ps)) widgetType = ps.WidgetType;
        }
        else if (def.Parts.TryGetValue(bindingPort, out UiComponentPartSchema? directPart))
        {
            widgetType = directPart.WidgetType;
            propName = widgetType == "ProgressBar" ? "value" : "text";
        }
        return UiBindableProperties.TryResolve(widgetType, propName, out UiBindingSemantic sem, out _) ? sem : UiBindingSemantic.Text;
    }

    private static string? TryGetDeclaredDefaultPort(UiComponentDefinition def, string reqPort, List<UiCatalogDataPort> compatible)
    {
        if (def.Root.Bindings.TryGetValue(reqPort, out string? rootSrc) &&
            compatible.Any(p => string.Equals(p.Name, rootSrc, StringComparison.Ordinal)))
            return rootSrc;
        int dot = reqPort.IndexOf('.');
        if (dot > 0)
        {
            string partId = reqPort[..dot];
            string propName = reqPort[(dot + 1)..];
            UiNode? partNode = string.Equals(partId, def.Root.Id, StringComparison.Ordinal) ? def.Root : def.Root.FindNode(partId);
            if (partNode is not null && partNode.Bindings.TryGetValue(propName, out string? partSrc) &&
                compatible.Any(p => string.Equals(p.Name, partSrc, StringComparison.Ordinal)))
                return partSrc;
        }
        return null;
    }
}
