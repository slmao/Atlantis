using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace Atlantis.Engine;

// Declarative semantic input action and composite axis map (Spec 0207 R3, schemaVersion 1).
public sealed class InputActionMap
{
    public const int CurrentSchemaVersion = 1;

    private readonly Dictionary<string, ActionBinding> _actions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<Axis1DBinding>> _axes1D = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<Axis2DBinding>> _axes2D = new(StringComparer.Ordinal);

    public InputActionMap BindAction(string name, params KeyCode[] keys)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Action name is required.", nameof(name));
        if (!_actions.TryGetValue(name, out ActionBinding? binding))
        {
            binding = new ActionBinding();
            _actions[name] = binding;
        }
        foreach (KeyCode key in keys)
        {
            if (!binding.Keys.Contains(key)) binding.Keys.Add(key);
        }
        return this;
    }

    public InputActionMap BindPointerAction(string name, PointerButton button)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Action name is required.", nameof(name));
        if (!_actions.TryGetValue(name, out ActionBinding? binding))
        {
            binding = new ActionBinding();
            _actions[name] = binding;
        }
        binding.PointerButtons |= button;
        return this;
    }

    public InputActionMap BindAxis1D(string name, KeyCode negative, KeyCode positive)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Axis name is required.", nameof(name));
        if (!_axes1D.TryGetValue(name, out List<Axis1DBinding>? list))
        {
            list = new List<Axis1DBinding>();
            _axes1D[name] = list;
        }
        list.Add(new Axis1DBinding(negative, positive));
        return this;
    }

    public InputActionMap BindAxis2D(string name, KeyCode left, KeyCode right, KeyCode down, KeyCode up)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Axis name is required.", nameof(name));
        if (!_axes2D.TryGetValue(name, out List<Axis2DBinding>? list))
        {
            list = new List<Axis2DBinding>();
            _axes2D[name] = list;
        }
        list.Add(new Axis2DBinding(left, right, down, up));
        return this;
    }

    public IInputActions CreateEvaluator(IInputState input) => new ActionEvaluator(this, input);

    public string ToJson()
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteNumber("schemaVersion", CurrentSchemaVersion);
            w.WriteStartObject("actions");
            foreach (var (name, binding) in _actions)
            {
                w.WriteStartObject(name);
                w.WriteStartArray("keys");
                foreach (KeyCode k in binding.Keys) w.WriteStringValue(k.ToString());
                w.WriteEndArray();
                w.WriteNumber("pointerButtons", (byte)binding.PointerButtons);
                w.WriteEndObject();
            }
            w.WriteEndObject();
            w.WriteStartObject("axes1D");
            foreach (var (name, list) in _axes1D)
            {
                w.WriteStartArray(name);
                foreach (Axis1DBinding b in list)
                {
                    w.WriteStartObject();
                    w.WriteString("negative", b.Negative.ToString());
                    w.WriteString("positive", b.Positive.ToString());
                    w.WriteEndObject();
                }
                w.WriteEndArray();
            }
            w.WriteEndObject();
            w.WriteStartObject("axes2D");
            foreach (var (name, list) in _axes2D)
            {
                w.WriteStartArray(name);
                foreach (Axis2DBinding b in list)
                {
                    w.WriteStartObject();
                    w.WriteString("left", b.Left.ToString());
                    w.WriteString("right", b.Right.ToString());
                    w.WriteString("down", b.Down.ToString());
                    w.WriteString("up", b.Up.ToString());
                    w.WriteEndObject();
                }
                w.WriteEndArray();
            }
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    public static InputActionMap FromJson(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        if (!root.TryGetProperty("schemaVersion", out JsonElement sv) || sv.GetInt32() != CurrentSchemaVersion)
            throw new FormatException("Unsupported input_actions.json schemaVersion.");

        var map = new InputActionMap();
        if (root.TryGetProperty("actions", out JsonElement actionsEl) && actionsEl.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in actionsEl.EnumerateObject())
            {
                if (prop.Value.TryGetProperty("keys", out JsonElement keysEl) && keysEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement k in keysEl.EnumerateArray())
                        map.BindAction(prop.Name, ParseKey(k.GetString()));
                }
                if (prop.Value.TryGetProperty("pointerButtons", out JsonElement pbEl))
                {
                    PointerButton pb = (PointerButton)pbEl.GetByte();
                    if (pb != PointerButton.None) map.BindPointerAction(prop.Name, pb);
                }
            }
        }
        if (root.TryGetProperty("axes1D", out JsonElement axes1El) && axes1El.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in axes1El.EnumerateObject())
            {
                foreach (JsonElement item in prop.Value.EnumerateArray())
                {
                    map.BindAxis1D(prop.Name,
                        ParseKey(item.GetProperty("negative").GetString()),
                        ParseKey(item.GetProperty("positive").GetString()));
                }
            }
        }
        if (root.TryGetProperty("axes2D", out JsonElement axes2El) && axes2El.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in axes2El.EnumerateObject())
            {
                foreach (JsonElement item in prop.Value.EnumerateArray())
                {
                    map.BindAxis2D(prop.Name,
                        ParseKey(item.GetProperty("left").GetString()),
                        ParseKey(item.GetProperty("right").GetString()),
                        ParseKey(item.GetProperty("down").GetString()),
                        ParseKey(item.GetProperty("up").GetString()));
                }
            }
        }
        return map;
    }

    private static KeyCode ParseKey(string? text)
    {
        if (string.IsNullOrEmpty(text) || !Enum.TryParse(text, ignoreCase: false, out KeyCode key))
            throw new FormatException($"Unknown KeyCode in input_actions.json: '{text}'");
        return key;
    }

    private sealed class ActionBinding
    {
        public List<KeyCode> Keys { get; } = new();
        public PointerButton PointerButtons { get; set; }
    }

    private readonly record struct Axis1DBinding(KeyCode Negative, KeyCode Positive);
    private readonly record struct Axis2DBinding(KeyCode Left, KeyCode Right, KeyCode Down, KeyCode Up);

    private sealed class ActionEvaluator : IInputActions
    {
        private readonly InputActionMap _map;
        private readonly IInputState _input;

        public ActionEvaluator(InputActionMap map, IInputState input)
        {
            _map = map;
            _input = input;
        }

        public bool IsActionPressed(string actionName)
        {
            if (!_map._actions.TryGetValue(actionName, out ActionBinding? binding)) return false;
            if (binding.PointerButtons != PointerButton.None && _input.IsPointerDown(binding.PointerButtons)) return true;
            for (int i = 0; i < binding.Keys.Count; ++i)
            {
                if (_input.IsKeyDown(binding.Keys[i])) return true;
            }
            return false;
        }

        public bool WasActionJustPressed(string actionName)
        {
            if (!_map._actions.TryGetValue(actionName, out ActionBinding? binding)) return false;
            for (int i = 0; i < binding.Keys.Count; ++i)
            {
                if (_input.WasKeyPressed(binding.Keys[i])) return true;
            }
            return false;
        }

        public bool WasActionJustReleased(string actionName)
        {
            if (!_map._actions.TryGetValue(actionName, out ActionBinding? binding)) return false;
            for (int i = 0; i < binding.Keys.Count; ++i)
            {
                if (_input.WasKeyReleased(binding.Keys[i])) return true;
            }
            return false;
        }

        public float ReadAxis1D(string axisName)
        {
            if (!_map._axes1D.TryGetValue(axisName, out List<Axis1DBinding>? list)) return 0.0f;
            float value = 0.0f;
            for (int i = 0; i < list.Count; ++i)
            {
                if (_input.IsKeyDown(list[i].Negative)) value -= 1.0f;
                if (_input.IsKeyDown(list[i].Positive)) value += 1.0f;
            }
            return Math.Clamp(value, -1.0f, 1.0f);
        }

        public Vector2 ReadAxis2D(string axisName)
        {
            if (!_map._axes2D.TryGetValue(axisName, out List<Axis2DBinding>? list)) return Vector2.Zero;
            float x = 0.0f;
            float y = 0.0f;
            for (int i = 0; i < list.Count; ++i)
            {
                if (_input.IsKeyDown(list[i].Left)) x -= 1.0f;
                if (_input.IsKeyDown(list[i].Right)) x += 1.0f;
                if (_input.IsKeyDown(list[i].Down)) y -= 1.0f;
                if (_input.IsKeyDown(list[i].Up)) y += 1.0f;
            }
            Vector2 v = new(Math.Clamp(x, -1.0f, 1.0f), Math.Clamp(y, -1.0f, 1.0f));
            if (v.LengthSquared() > 1.0f) v = Vector2.Normalize(v);
            return v;
        }
    }
}
