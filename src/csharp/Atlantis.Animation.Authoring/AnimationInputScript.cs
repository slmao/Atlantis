using System;
using System.Collections.Generic;
using System.Text.Json;

namespace Atlantis.Animation.Authoring;

public enum AnimInputActionKind
{
    SetBool = 0,
    SetInt = 1,
    SetFloat = 2,
    SetTrigger = 3,
    ResetTrigger = 4,
    ForceState = 5,
    SetActive = 6,
    PlaySlot = 7,
    CancelSlot = 8,
}

public sealed class AnimInputEvent
{
    public ulong Tick { get; set; }
    public AnimInputActionKind Action { get; set; }
    public string TargetName { get; set; } = string.Empty;
    public bool BoolValue { get; set; }
    public int IntValue { get; set; }
    public float FloatValue { get; set; }
    public float BlendInSeconds { get; set; } = -1.0f;
    public float BlendOutSeconds { get; set; } = -1.0f;
    public int Priority { get; set; }
    public string? MaskName { get; set; }
}

// Versioned fixed-step input script shared across Headless, Preview, CLI, and MCP replay checks (Spec 0271 R7).
public sealed class AnimationInputScript
{
    public const string CurrentSchemaVersion = "atlantis.anim_input_script/1";

    public string SchemaVersion { get; set; } = CurrentSchemaVersion;
    public string ScriptId { get; set; } = string.Empty;
    public float FixedDeltaSeconds { get; set; } = 1.0f / 60.0f;
    public ulong TickCount { get; set; }
    public Dictionary<string, float> InitialFloats { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, int> InitialInts { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, bool> InitialBools { get; set; } = new(StringComparer.Ordinal);
    public List<AnimInputEvent> Events { get; set; } = new();

    public string Serialize() => JsonSerializer.Serialize(this, AnimationControllerDocument.JsonOptions);

    public static AnimationInputScript Deserialize(string json)
    {
        AnimationInputScript? script = JsonSerializer.Deserialize<AnimationInputScript>(json, AnimationControllerDocument.JsonOptions);
        if (script is null) throw new InvalidOperationException("Failed to deserialize AnimationInputScript.");
        script.InitialFloats ??= new(StringComparer.Ordinal);
        script.InitialInts ??= new(StringComparer.Ordinal);
        script.InitialBools ??= new(StringComparer.Ordinal);
        script.Events ??= new();
        return script;
    }

    public List<AnimDiagnostic> Validate()
    {
        var diags = new List<AnimDiagnostic>();
        if (!string.Equals(SchemaVersion, CurrentSchemaVersion, StringComparison.Ordinal))
            diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, ScriptId, "schemaVersion", Expected: CurrentSchemaVersion, Actual: SchemaVersion, Message: "Unsupported input script schema."));
        if (!float.IsFinite(FixedDeltaSeconds) || FixedDeltaSeconds <= 0.0f)
            diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, ScriptId, "fixedDeltaSeconds", Expected: "> 0 s", Actual: FixedDeltaSeconds.ToString(), Message: "FixedDeltaSeconds must be finite and > 0."));
        if (TickCount == 0UL)
            diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, ScriptId, "tickCount", Expected: ">= 1", Actual: "0", Message: "TickCount must be >= 1."));

        ulong prevTick = 0UL;
        for (int i = 0; i < Events.Count; ++i)
        {
            AnimInputEvent ev = Events[i];
            if (ev.Tick >= TickCount)
                diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, ScriptId, $"events[{i}].tick", Tick: ev.Tick, Expected: $"< {TickCount}", Actual: ev.Tick.ToString(), Message: "Input event tick exceeds TickCount."));
            if (i > 0 && ev.Tick < prevTick)
                diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, ScriptId, $"events[{i}].tick", Tick: ev.Tick, Expected: $">= {prevTick}", Actual: ev.Tick.ToString(), Message: "Input events must be non-decreasing by tick."));
            if (ev.Action != AnimInputActionKind.SetActive && ev.Action != AnimInputActionKind.CancelSlot && string.IsNullOrWhiteSpace(ev.TargetName))
                diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, ScriptId, $"events[{i}].targetName", Tick: ev.Tick, Message: "TargetName is required."));
            if (ev.Action == AnimInputActionKind.SetFloat && !float.IsFinite(ev.FloatValue))
                diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, ScriptId, $"events[{i}].floatValue", Tick: ev.Tick, Expected: "finite float", Actual: ev.FloatValue.ToString(), Message: "FloatValue must be finite."));
            prevTick = ev.Tick;
        }
        return diags;
    }
}
