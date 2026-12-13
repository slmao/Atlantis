using System;
using System.Collections.Generic;
using System.Linq;
using Atlantis.Gameplay;
using Atlantis.Gameplay.Authoring;

namespace Atlantis.Editor.Model;

public sealed record PostProcessingField(string Group, InspectorField Field, BatchPropertyTarget Target);

public sealed record PlanarReflectionSummary(EntityGuid Node, string Label, BatchPropertyTarget Target);

public sealed record PostProcessingView(long Epoch, long Lifetime, DocumentToken? Document, EntityGuid Camera,
    string Name, bool Writable, IReadOnlyList<PostProcessingField> Fields,
    PlanarReflectionSummary? PlanarReflection = null)
{
    public string Label => string.IsNullOrEmpty(Name) ? "Unnamed camera" : Name;
}

public sealed record PostProcessingDraft(PostProcessingView View, PostProcessingField Input, string Text)
{
    public DocumentDraft LeaveDraft => new(Input.Field.Path, Text, [View.Camera], Input.Field.Component, Input.Field.Field.Id);

    public bool CanSubmit(PostProcessingView? current) => ReferenceEquals(View, current) && View.Writable &&
        View.Document is not null && Input.Field.Editable && (Input.Field.Present || Input.Field.Optional) &&
        View.Fields.Contains(Input);
}

public static class PostProcessingPanel
{
    public static readonly IReadOnlyList<string> GroupOrder =
    [
        "Rendering Effects",
        "Depth of Field",
        "Exposure",
        "Shadow Grading",
        "Fog",
        "Bloom",
        "Color Grading (3D LUT)",
    ];

    public static string? GroupOf(string path) => path switch
    {
        "Camera.ambientOcclusion" or "Camera.screenSpaceDiffuseGi" or "Camera.temporalAntialiasing" => "Rendering Effects",
        "Camera.depthOfField.mode" or "Camera.depthOfField.focusDistance" or "Camera.depthOfField.farTransition" or
            "Camera.depthOfField.farBlurRadius" => "Depth of Field",
        "Camera.exposureCompensationEv" => "Exposure",
        "Camera.shadowGrade.mode" or "Camera.shadowGrade.strength" or "Camera.shadowGrade.lower" or
            "Camera.shadowGrade.upper" => "Shadow Grading",
        "Camera.fog.color" or "Camera.fog.density" or "Camera.fog.height" or "Camera.fog.heightFalloff" or
            "Camera.fog.maxOpacity" => "Fog",
        "Camera.bloom.strength" or "Camera.bloom.threshold" => "Bloom",
        "Camera.lookLutAsset" or "Camera.lookLutStrength" => "Color Grading (3D LUT)",
        _ => null
    };

    public static bool IsSwitchField(InspectorField field) =>
        field.Control == FieldControl.Enum && field.Choices.Count == 2 &&
        field.Choices.Any(choice => choice.Name == "Off") &&
        field.Choices.Any(choice => choice.Name == "On");

    public static string DisplayLabel(InspectorField field) => field.Path switch
    {
        "Camera.ambientOcclusion" => "Ambient Occlusion (SSAO)",
        "Camera.screenSpaceDiffuseGi" => "Indirect Light (SSGI)",
        "Camera.temporalAntialiasing" => "Temporal AA (TAA)",
        "Camera.depthOfField.mode" => "Depth of Field",
        "Camera.depthOfField.focusDistance" => "Focus Distance (m)",
        "Camera.depthOfField.farTransition" => "Far Transition (1/m)",
        "Camera.depthOfField.farBlurRadius" => "Far Blur Radius",
        "Camera.exposureCompensationEv" => "Compensation (EV)",
        "Camera.shadowGrade.mode" => "Shadow Grade",
        "Camera.shadowGrade.strength" => "Grade Strength",
        "Camera.shadowGrade.lower" => "Grade Lower Y",
        "Camera.shadowGrade.upper" => "Grade Upper Y",
        "Camera.fog.color" => "Color",
        "Camera.fog.density" => "Density",
        "Camera.fog.height" => "Height",
        "Camera.fog.heightFalloff" => "Height Falloff",
        "Camera.fog.maxOpacity" => "Max Opacity",
        "Camera.bloom.strength" => "Strength",
        "Camera.bloom.threshold" => "Threshold",
        "Camera.lookLutAsset" => "3D Look LUT",
        "Camera.lookLutStrength" => "LUT Strength",
        _ => field.Label[(field.Label.LastIndexOf('.') + 1)..]
    };

    private static int FieldOrderOf(string path) => path switch
    {
        "Camera.ambientOcclusion" => 0,
        "Camera.screenSpaceDiffuseGi" => 1,
        "Camera.temporalAntialiasing" => 2,
        "Camera.depthOfField.mode" => 10,
        "Camera.depthOfField.focusDistance" => 11,
        "Camera.depthOfField.farTransition" => 12,
        "Camera.depthOfField.farBlurRadius" => 13,
        "Camera.exposureCompensationEv" => 20,
        "Camera.shadowGrade.mode" => 30,
        "Camera.shadowGrade.strength" => 31,
        "Camera.shadowGrade.lower" => 32,
        "Camera.shadowGrade.upper" => 33,
        "Camera.fog.color" => 40,
        "Camera.fog.density" => 41,
        "Camera.fog.height" => 42,
        "Camera.fog.heightFalloff" => 43,
        "Camera.fog.maxOpacity" => 44,
        "Camera.bloom.strength" => 50,
        "Camera.bloom.threshold" => 51,
        "Camera.lookLutAsset" => 60,
        "Camera.lookLutStrength" => 61,
        _ => 100
    };

    public static IReadOnlyList<PostProcessingField> Read(IAuthoringDocument document, DocumentTree tree, EntityGuid camera)
    {
        if (SceneSchema.TypeOf(document.Schema, "Camera") is not TypeId component || !tree.ComponentsOf(camera).Contains(component))
            return Array.Empty<PostProcessingField>();
        return InspectorModel.ReadFields(document, camera, component, path => GroupOf(path) is not null)
            .OrderBy(field => FieldOrderOf(field.Path))
            .Select(field =>
            {
                var address = new SceneAddress(camera, component, field.Field.Id);
                return new PostProcessingField(GroupOf(field.Path)!, field,
                    new BatchPropertyTarget(address, field.Value, tree.IncarnationOf(camera),
                        tree.ComponentIncarnationOf(address), tree.PropertyStamp(address)));
            }).ToArray();
    }

    public static bool TryFindPlanarReflectionSchema(IReadOnlyList<SchemaType> schema,
        out TypeId component, out FieldId field, out long offValue, out long onValue)
    {
        component = default;
        field = default;
        offValue = 0;
        onValue = 1;
        SchemaType? renderable = schema.FirstOrDefault(t => t.Kind == TypeKind.Struct && t.ShortName == "Renderable");
        SchemaField? prop = renderable?.Fields.FirstOrDefault(f => f.Name == "planarReflection");
        if (renderable is null || prop is null || prop.Kind != TypeKind.Enum) return false;
        SchemaType? enumType = SchemaText.FindType(schema, prop.Type);
        SchemaConstant? off = enumType?.Constants.FirstOrDefault(c => c.Name == "Off");
        SchemaConstant? on = enumType?.Constants.FirstOrDefault(c => c.Name == "On");
        if (off is null || on is null) return false;
        component = renderable.Id;
        field = prop.Id;
        offValue = off.Value;
        onValue = on.Value;
        return true;
    }

    public static PlanarReflectionSummary? FindActivePlanarReflection(IAuthoringDocument document, DocumentTree tree)
    {
        if (!TryFindPlanarReflectionSchema(document.Schema, out TypeId component, out FieldId field, out _, out long onValue))
            return null;
        var nodes = new List<EntityGuid>();
        foreach (EntityGuid node in tree.Order)
        {
            if (tree.ComponentsOf(node).Contains(component)) nodes.Add(node);
        }
        if (nodes.Count == 0) return null;
        var addresses = nodes.Select(node => new SceneAddress(node, component, field)).ToArray();
        IReadOnlyList<PropertyValue?> values = document.GetProperties(addresses);
        int count = Math.Min(addresses.Length, values.Count);
        for (int i = 0; i < count; ++i)
        {
            if (values[i] is PropertyValue value && value.TryGetEnum(out long current) && current == onValue)
            {
                EntityGuid node = nodes[i];
                SceneAddress address = addresses[i];
                string name = tree.NameOf(node);
                string label = string.IsNullOrEmpty(name) ? node.Value.ToString("N")[..8] : name;
                var target = new BatchPropertyTarget(address, value, tree.IncarnationOf(node),
                    tree.ComponentIncarnationOf(address), tree.PropertyStamp(address));
                return new PlanarReflectionSummary(node, label, target);
            }
        }
        return null;
    }
}
