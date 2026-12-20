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
    IReadOnlyList<UiDiagnostic> Conflicts);

// Validates upgrading a component instance to a newer template version without mutating the document.
public static class UiComponentUpgrader
{
    public static UiUpgradeReport CheckUpgrade(
        UiDocument document,
        string instanceNodeId,
        UiComponentDefinition targetDefinition,
        UiWidgetCatalog? widgetCatalog = null)
    {
        UiWidgetCatalog catalog = widgetCatalog ?? UiWidgetCatalog.Default;
        var preserved = new List<string>();
        var conflicts = new List<UiDiagnostic>();

        UiNode? instance = document.Root.FindNode(instanceNodeId);
        if (instance is null || !instance.IsComponentInstance || instance.Component is null)
        {
            conflicts.Add(UiDiagnostic.Error(UiErrorCode.NodeNotFound, $"Component instance '{instanceNodeId}' not found.", nodeId: instanceNodeId));
            return new(false, instanceNodeId, "", targetDefinition.Specifier, preserved, conflicts);
        }

        string fromSpec = instance.Component.Specifier;

        // Check every instance override part and property type against target template.
        foreach (var partOv in instance.Overrides)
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
            foreach (var prop in partOv.Value)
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
                preserved.Add($"{partOv.Key}.{prop.Key}");
            }
        }

        // Check every occupied slot against target template slots.
        foreach (var slot in instance.Slots)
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
            }
            if (slotSchema.AllowedTypes is not null)
            {
                foreach (UiNode child in slot.Value)
                {
                    string kind = child.Type ?? child.Component?.Specifier ?? "";
                    if (!slotSchema.AllowedTypes.Contains(kind, StringComparer.Ordinal))
                    {
                        conflicts.Add(UiDiagnostic.Error(
                            UiErrorCode.SlotTypeMismatch,
                            $"Slot child '{child.Id}' ({kind}) is disallowed by slot '{slot.Key}' in '{targetDefinition.Specifier}'.",
                            nodeId: child.Id, slot: slot.Key));
                    }
                }
            }
        }

        return new(conflicts.Count == 0, instanceNodeId, fromSpec, targetDefinition.Specifier, preserved, conflicts);
    }
}
