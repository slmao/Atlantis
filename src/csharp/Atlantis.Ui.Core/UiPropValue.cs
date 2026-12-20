using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace Atlantis.Ui.Core;

public enum UiPropKind
{
    Bool,
    Int,
    Double,
    String,
    Vec2,
    Vec4,
    StringList,
}

public sealed class UiPropValue : IEquatable<UiPropValue>
{
    private readonly bool _bool;
    private readonly long _int;
    private readonly double _double;
    private readonly string? _string;
    private readonly double[]? _vec;
    private readonly string[]? _stringList;

    private UiPropValue(UiPropKind kind, bool b = false, long i = 0, double d = 0, string? s = null, double[]? vec = null, string[]? list = null)
    {
        Kind = kind;
        _bool = b;
        _int = i;
        _double = d;
        _string = s;
        _vec = vec;
        _stringList = list;
    }

    public UiPropKind Kind { get; }

    public static UiPropValue FromBool(bool value) => new(UiPropKind.Bool, b: value);
    public static UiPropValue FromInt(long value) => new(UiPropKind.Int, i: value);
    public static UiPropValue FromDouble(double value) => new(UiPropKind.Double, d: value);
    public static UiPropValue FromString(string value) => new(UiPropKind.String, s: value ?? string.Empty);
    public static UiPropValue FromVec2(double x, double y) => new(UiPropKind.Vec2, vec: new[] { x, y });
    public static UiPropValue FromVec4(double x, double y, double z, double w) => new(UiPropKind.Vec4, vec: new[] { x, y, z, w });

    public static UiPropValue FromStringList(IReadOnlyList<string> items)
    {
        var copy = new string[items.Count];
        for (int i = 0; i < items.Count; ++i) copy[i] = items[i] ?? string.Empty;
        return new(UiPropKind.StringList, list: copy);
    }

    public bool AsBool() => Kind == UiPropKind.Bool ? _bool : throw new InvalidOperationException($"Expected Bool, got {Kind}.");
    public long AsInt() => Kind == UiPropKind.Int ? _int : throw new InvalidOperationException($"Expected Int, got {Kind}.");

    public double AsDouble() => Kind switch
    {
        UiPropKind.Double => _double,
        UiPropKind.Int => _int,
        _ => throw new InvalidOperationException($"Expected numeric value, got {Kind}."),
    };

    public string AsString() => Kind == UiPropKind.String ? _string! : throw new InvalidOperationException($"Expected String, got {Kind}.");
    public ReadOnlySpan<double> AsVec2() => Kind == UiPropKind.Vec2 ? _vec : throw new InvalidOperationException($"Expected Vec2, got {Kind}.");
    public ReadOnlySpan<double> AsVec4() => Kind == UiPropKind.Vec4 ? _vec : throw new InvalidOperationException($"Expected Vec4, got {Kind}.");
    public IReadOnlyList<string> AsStringList() => Kind == UiPropKind.StringList ? _stringList! : throw new InvalidOperationException($"Expected StringList, got {Kind}.");

    public UiPropValue DeepClone() => Kind switch
    {
        UiPropKind.Vec2 => FromVec2(_vec![0], _vec[1]),
        UiPropKind.Vec4 => FromVec4(_vec![0], _vec[1], _vec[2], _vec[3]),
        UiPropKind.StringList => FromStringList(_stringList!),
        _ => this,
    };

    public bool Equals(UiPropValue? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other is null || Kind != other.Kind) return false;
        return Kind switch
        {
            UiPropKind.Bool => _bool == other._bool,
            UiPropKind.Int => _int == other._int,
            UiPropKind.Double => BitConverter.DoubleToInt64Bits(_double) == BitConverter.DoubleToInt64Bits(other._double),
            UiPropKind.String => string.Equals(_string, other._string, StringComparison.Ordinal),
            UiPropKind.Vec2 => VecEqual(_vec!, other._vec!),
            UiPropKind.Vec4 => VecEqual(_vec!, other._vec!),
            UiPropKind.StringList => ListEqual(_stringList!, other._stringList!),
            _ => false,
        };
    }

    public override bool Equals(object? obj) => obj is UiPropValue other && Equals(other);

    public override int GetHashCode() => Kind switch
    {
        UiPropKind.Bool => HashCode.Combine(Kind, _bool),
        UiPropKind.Int => HashCode.Combine(Kind, _int),
        UiPropKind.Double => HashCode.Combine(Kind, BitConverter.DoubleToInt64Bits(_double)),
        UiPropKind.String => HashCode.Combine(Kind, _string),
        UiPropKind.Vec2 => HashCode.Combine(Kind, BitConverter.DoubleToInt64Bits(_vec![0]), BitConverter.DoubleToInt64Bits(_vec[1])),
        UiPropKind.Vec4 => HashCode.Combine(Kind, _vec![0], _vec[1], _vec[2], _vec[3]),
        UiPropKind.StringList => HashCode.Combine(Kind, _stringList!.Length),
        _ => 0,
    };

    public void WriteJson(Utf8JsonWriter writer)
    {
        switch (Kind)
        {
            case UiPropKind.Bool:
                writer.WriteBooleanValue(_bool);
                break;
            case UiPropKind.Int:
                writer.WriteNumberValue(_int);
                break;
            case UiPropKind.Double:
                WriteCanonicalNumber(writer, _double);
                break;
            case UiPropKind.String:
                writer.WriteStringValue(_string);
                break;
            case UiPropKind.Vec2:
            case UiPropKind.Vec4:
                writer.WriteStartArray();
                foreach (double v in _vec!) WriteCanonicalNumber(writer, v);
                writer.WriteEndArray();
                break;
            case UiPropKind.StringList:
                writer.WriteStartArray();
                foreach (string s in _stringList!) writer.WriteStringValue(s);
                writer.WriteEndArray();
                break;
        }
    }

    public static bool TryFromJson(JsonElement el, out UiPropValue? value, out string? error)
    {
        value = null;
        error = null;
        switch (el.ValueKind)
        {
            case JsonValueKind.True:
                value = FromBool(true);
                return true;
            case JsonValueKind.False:
                value = FromBool(false);
                return true;
            case JsonValueKind.String:
                value = FromString(el.GetString() ?? string.Empty);
                return true;
            case JsonValueKind.Number:
                if (el.TryGetInt64(out long i) && !el.GetRawText().Contains('.') && !el.GetRawText().Contains('e') && !el.GetRawText().Contains('E'))
                {
                    value = FromInt(i);
                    return true;
                }
                double d = el.GetDouble();
                if (!double.IsFinite(d)) { error = "Non-finite number."; return false; }
                value = FromDouble(d);
                return true;
            case JsonValueKind.Array:
                int len = el.GetArrayLength();
                if (len == 0) { value = FromStringList(Array.Empty<string>()); return true; }
                JsonValueKind first = el[0].ValueKind;
                if (first == JsonValueKind.Number && (len == 2 || len == 4))
                {
                    var nums = new double[len];
                    for (int k = 0; k < len; ++k)
                    {
                        if (el[k].ValueKind != JsonValueKind.Number) { error = "Mixed array element types."; return false; }
                        double nv = el[k].GetDouble();
                        if (!double.IsFinite(nv)) { error = "Non-finite vector component."; return false; }
                        nums[k] = nv;
                    }
                    value = len == 2 ? FromVec2(nums[0], nums[1]) : FromVec4(nums[0], nums[1], nums[2], nums[3]);
                    return true;
                }
                if (first == JsonValueKind.String)
                {
                    var strs = new string[len];
                    for (int k = 0; k < len; ++k)
                    {
                        if (el[k].ValueKind != JsonValueKind.String) { error = "Mixed array element types."; return false; }
                        strs[k] = el[k].GetString() ?? string.Empty;
                    }
                    value = FromStringList(strs);
                    return true;
                }
                error = $"Unsupported array shape (length={len}, first={first}).";
                return false;
            default:
                error = $"Unsupported property JSON token: {el.ValueKind}.";
                return false;
        }
    }

    internal static void WriteCanonicalNumber(Utf8JsonWriter writer, double value)
    {
        if (!double.IsFinite(value)) throw new InvalidOperationException("Cannot serialize non-finite double.");
        if (value == 0.0) value = 0.0; // Normalize -0.0 to 0.
        writer.WriteRawValue(value.ToString("G17", CultureInfo.InvariantCulture));
    }

    private static bool VecEqual(double[] a, double[] b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; ++i)
            if (BitConverter.DoubleToInt64Bits(a[i]) != BitConverter.DoubleToInt64Bits(b[i])) return false;
        return true;
    }

    private static bool ListEqual(string[] a, string[] b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; ++i)
            if (!string.Equals(a[i], b[i], StringComparison.Ordinal)) return false;
        return true;
    }
}
