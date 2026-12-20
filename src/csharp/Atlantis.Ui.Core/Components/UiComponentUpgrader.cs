using System;
using System.Collections.Generic;
using System.Linq;

namespace Atlantis.Ui.Core.Components;

public sealed record UiUpgradeReport(
    bool CanUpgrade,
    string InstanceNodeId,
    string FromSpecifier,
    string ToSpecifier,
    IReadOnlyList<string> PreservedOverrides,
    IReadOnlyList<UiDiagnostic> Conflicts,
    string? FromDigest = null,
    string? ToDigest = null,
    IReadOnlyList<string>? PreservedParameters = null,
    IReadOnlyList<string>? PreservedSlots = null,
    IReadOnlyList<string>? AddedParameters = null,
    IReadOnlyList<string>? AddedParts = null,
    IReadOnlyList<string>? AddedSlots = null);

// Validates upgrading a component instance to a newer template version without mutating the document (Spec 0259 R3).
public static class UiComponentUpgrader
{
    public static UiUpgradeReport CheckUpgrade(
        UiDocument document,
        string instanceNodeId,
        UiComponentDefinition targetDefinition,
        UiWidgetCatalog? widgetCatalog = null,
        UiComponentDefinition? currentDefinition = null,
        string? expectedDigest = null)
    {
        UiWidgetCatalog catalog = widgetCatalog ?? UiWidgetCatalog.Default;
        var preservedParams = new List<string>();
        var preservedOverrides = new List<string>();
        var preservedSlots = new List<string>();
        var conflicts = new List<UiDiagnostic>();

        UiNode? instance = document.Root.FindNode(instanceNodeId);
        if (instance is null || !instance.IsComponentInstance || instance.Component is null)
        {
            conflicts.Add(UiDiagnostic.Error(UiErrorCode.NodeNotFound, $"Component instance '{instanceNodeId}' not found.", nodeId: instanceNodeId));
            return new(false, instanceNodeId, "", targetDefinition.Specifier, preservedOverrides, conflicts, null, targetDefinition.Digest);
        }

        string fromSpec = instance.Component.Specifier;
        string? fromDigest = instance.Component.Digest ?? currentDefinition?.Digest;

        if (!string.IsNullOrWhiteSpace(expectedDigest) && !string.Equals(expectedDigest, targetDefinition.Digest, StringComparison.Ordinal))
        {
            conflicts.Add(UiDiagnostic.Error(
                UiErrorCode.ComponentDigestMismatch,
                $"Upgrade target '{targetDefinition.Specifier}' digest mismatch: expected '{expectedDigest}', actual '{targetDefinition.Digest}'.",
                nodeId: instanceNodeId, property: "digest"));
        }

        // 1. Check instance parameters against target template parameters (removed or type-changed params block upgrade).
        foreach (var prop in instance.Props.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            if (!targetDefinition.Parameters.TryGetValue(prop.Key, out UiPropSchema? paramSchema))
            {
                conflicts.Add(UiDiagnostic.Error(
                    UiErrorCode.UpgradePartRemoved,
                    $"Parameter '{prop.Key}' was removed in '{targetDefinition.Specifier}'.",
                    nodeId: instanceNodeId, property: prop.Key,
                    suggestion: "Clear or migrate the removed parameter before upgrading."));
                continue;
            }
            var paramDiags = new List<UiDiagnostic>();
            catalog.ValidatePropertyValue(paramSchema, prop.Value, instanceNodeId, null, paramDiags);
            if (paramDiags.Count > 0)
            {
                conflicts.Add(UiDiagnostic.Error(
                    UiErrorCode.UpgradePropTypeChanged,
                    $"Parameter '{prop.Key}' is incompatible with '{targetDefinition.Specifier}': {paramDiags[0].Message}",
                    nodeId: instanceNodeId, property: prop.Key));
                continue;
            }
            preservedParams.Add(prop.Key);
        }

        // 2. Check every instance part override and property type against target template.
        foreach (var partOv in instance.Overrides.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            if (!targetDefinition.Parts.TryGetValue(partOv.Key, out UiComponentPartSchema? partSchema))
            {
                conflicts.Add(UiDiagnostic.Error(
                    UiErrorCode.UpgradePartRemoved,
                    $"Part '{partOv.Key}' was removed in '{targetDefinition.Specifier}'.",
                    nodeId: instanceNodeId, partId: partOv.Key,
                    suggestion: "Migrate or clear local overrides on the removed part before upgrading."));
                continue;
            }
            catalog.TryGetWidget(partSchema.WidgetType, out UiWidgetSchema? widgetSchema);
            foreach (var prop in partOv.Value.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
            {
                if (!partSchema.ExposedProps.Contains(prop.Key))
                {
                    conflicts.Add(UiDiagnostic.Error(
                        UiErrorCode.UpgradePartRemoved,
                        $"Exposed prop '{partOv.Key}.{prop.Key}' is no longer exposed in '{targetDefinition.Specifier}'.",
                        nodeId: instanceNodeId, partId: partOv.Key, property: prop.Key));
                    continue;
                }
                if (widgetSchema is not null && widgetSchema.Properties.TryGetValue(prop.Key, out UiPropSchema? ps))
                {
                    var propDiags = new List<UiDiagnostic>();
                    catalog.ValidatePropertyValue(ps, prop.Value, instanceNodeId, partOv.Key, propDiags);
                    if (propDiags.Count > 0)
                    {
                        conflicts.Add(UiDiagnostic.Error(
                            UiErrorCode.UpgradePropTypeChanged,
                            $"Override '{partOv.Key}.{prop.Key}' is incompatible with '{targetDefinition.Specifier}': {propDiags[0].Message}",
                            nodeId: instanceNodeId, partId: partOv.Key, property: prop.Key));
                        continue;
                    }
                }
                preservedOverrides.Add($"{partOv.Key}.{prop.Key}");
            }
        }

        // 3. Check every occupied slot against target template slots.
        foreach (var slot in instance.Slots.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            if (slot.Value.Count == 0) continue;
            if (!targetDefinition.Slots.TryGetValue(slot.Key, out UiSlotSchema? slotSchema))
            {
                conflicts.Add(UiDiagnostic.Error(
                    UiErrorCode.UpgradeSlotRemoved,
                    $"Slot '{slot.Key}' containing {slot.Value.Count} child(ren) was removed in '{targetDefinition.Specifier}'.",
                    nodeId: instanceNodeId, slot: slot.Key,
                    suggestion: "Relocate slot children or keep the previous component version."));
                continue;
            }
            if (slot.Value.Count > slotSchema.MaxCount)
            {
                conflicts.Add(UiDiagnostic.Error(
                    UiErrorCode.SlotOccupied,
                    $"Slot '{slot.Key}' capacity shrunk to {slotSchema.MaxCount} in '{targetDefinition.Specifier}'.",
                    nodeId: instanceNodeId, slot: slot.Key));
                continue;
            }
            bool slotOk = true;
            if (slotSchema.AllowedTypes is not null)
            {
                foreach (UiNode child in slot.Value)
                {
                    string kind = child.Type ?? child.Component?.Specifier ?? "";
                    if (!slotSchema.AllowedTypes.Contains(kind, StringComparer.Ordinal))
                    {
                        slotOk = false;
                        conflicts.Add(UiDiagnostic.Error(
                            UiErrorCode.SlotTypeMismatch,
                            $"Slot child '{child.Id}' ({kind}) is disallowed by slot '{slot.Key}' in '{targetDefinition.Specifier}'.",
                            nodeId: child.Id, slot: slot.Key));
                    }
                }
            }
            if (slotOk) preservedSlots.Add(slot.Key);
        }

        // 4. Check part/controller bindings, events, and newly required bindings against target template.
        foreach (var b in instance.Bindings.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            if (b.Key.StartsWith("controller.", StringComparison.Ordinal))
            {
                string cName = b.Key.Substring("controller.".Length);
                bool ok = document.Controllers.Any(c => string.Equals(c.Name, cName, StringComparison.Ordinal)) ||
                          targetDefinition.Controllers.Any(c => string.Equals(c.Name, cName, StringComparison.Ordinal));
                if (!ok)
                    conflicts.Add(UiDiagnostic.Error(UiErrorCode.UpgradePartRemoved, $"Controller '{cName}' was removed in '{targetDefinition.Specifier}'.", nodeId: instanceNodeId, property: b.Key));
                continue;
            }
            int dot = b.Key.IndexOf('.');
            if (dot > 0)
            {
                string partId = b.Key.Substring(0, dot);
                if (!targetDefinition.Parts.ContainsKey(partId))
                    conflicts.Add(UiDiagnostic.Error(UiErrorCode.UpgradePartRemoved, $"Bound part '{partId}' was removed in '{targetDefinition.Specifier}'.", nodeId: instanceNodeId, partId: partId, property: b.Key));
            }
        }
        foreach (var ev in instance.Events.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            int dot = ev.Key.IndexOf('.');
            if (dot > 0)
            {
                string partId = ev.Key.Substring(0, dot);
                if (!targetDefinition.Parts.ContainsKey(partId))
                    conflicts.Add(UiDiagnostic.Error(UiErrorCode.UpgradePartRemoved, $"Event part '{partId}' was removed in '{targetDefinition.Specifier}'.", nodeId: instanceNodeId, partId: partId, property: ev.Key));
            }
        }
        foreach (string req in targetDefinition.RequiredBindings.OrderBy(static k => k, StringComparer.Ordinal))
        {
            if (!instance.Bindings.ContainsKey(req))
                conflicts.Add(UiDiagnostic.Error(UiErrorCode.MissingBinding, $"Target '{targetDefinition.Specifier}' adds required binding '{req}'.", nodeId: instanceNodeId, property: req));
        }

        var addedParams = currentDefinition is null
            ? targetDefinition.Parameters.Keys.OrderBy(static k => k, StringComparer.Ordinal).ToList()
            : targetDefinition.Parameters.Keys.Where(k => !currentDefinition.Parameters.ContainsKey(k)).OrderBy(static k => k, StringComparer.Ordinal).ToList();
        var addedParts = currentDefinition is null
            ? targetDefinition.Parts.Keys.OrderBy(static k => k, StringComparer.Ordinal).ToList()
            : targetDefinition.Parts.Keys.Where(k => !currentDefinition.Parts.ContainsKey(k)).OrderBy(static k => k, StringComparer.Ordinal).ToList();
        var addedSlots = currentDefinition is null
            ? targetDefinition.Slots.Keys.OrderBy(static k => k, StringComparer.Ordinal).ToList()
            : targetDefinition.Slots.Keys.Where(k => !currentDefinition.Slots.ContainsKey(k)).OrderBy(static k => k, StringComparer.Ordinal).ToList();

        return new(
            conflicts.Count == 0, instanceNodeId, fromSpec, targetDefinition.Specifier,
            preservedOverrides, conflicts, fromDigest, targetDefinition.Digest,
            preservedParams, preservedSlots, addedParams, addedParts, addedSlots);
    }
}
