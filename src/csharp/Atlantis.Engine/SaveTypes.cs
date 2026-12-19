using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Atlantis.Gameplay;

namespace Atlantis.Engine;

public enum SaveStatus : byte
{
    Ok = 0,
    RestoredFromBackup = 1,
    NotFound = 2,
    Corrupted = 3,
    UnsupportedVersion = 4,
    IoError = 5,
}

public readonly record struct SaveLoadResult(SaveStatus Status, SaveData? Data, string? ErrorMessage = null)
{
    public bool Succeeded => Status is SaveStatus.Ok or SaveStatus.RestoredFromBackup;
}

// Pure-managed, AOT-safe versioned runtime save payload (schema atlantis.save/1, SHA-256 verified, Spec 0215 R2).
public sealed class SaveData
{
    public const string SchemaId = "atlantis.save/1";
    public const int CurrentFormatVersion = 1;

    private readonly HashSet<EntityGuid> _collectedSet = new();
    private readonly Dictionary<string, bool> _flags = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _ints = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> _floats = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Vector3> _vectors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _strings = new(StringComparer.Ordinal);

    public SaveData(AssetGuid sceneGuid, int gameVersion = 1)
    {
        if (sceneGuid.IsNil) throw new ArgumentException("sceneGuid must be non-nil.", nameof(sceneGuid));
        if (gameVersion < 1) throw new ArgumentOutOfRangeException(nameof(gameVersion), "gameVersion must be >= 1.");
        SceneGuid = sceneGuid;
        GameVersion = gameVersion;
    }

    public int FormatVersion => CurrentFormatVersion;
    public int GameVersion { get; set; }
    public AssetGuid SceneGuid { get; }
    public string CheckpointId { get; set; } = string.Empty;
    public double PlayTimeSeconds { get; set; }

    public IReadOnlyList<EntityGuid> CollectedEntities
    {
        get
        {
            if (_collectedSet.Count == 0) return Array.Empty<EntityGuid>();
            var list = new List<EntityGuid>(_collectedSet);
            list.Sort((a, b) => string.CompareOrdinal(a.ToString(), b.ToString()));
            return list;
        }
    }

    public IReadOnlyDictionary<string, bool> Flags => _flags;
    public IReadOnlyDictionary<string, long> Ints => _ints;
    public IReadOnlyDictionary<string, double> Floats => _floats;
    public IReadOnlyDictionary<string, Vector3> Vectors => _vectors;
    public IReadOnlyDictionary<string, string> Strings => _strings;

    public bool AddCollectedEntity(EntityGuid entity)
    {
        if (entity.IsNil) throw new ArgumentException("entity must be non-nil.", nameof(entity));
        return _collectedSet.Add(entity);
    }

    public bool RemoveCollectedEntity(EntityGuid entity) => _collectedSet.Remove(entity);
    public bool HasCollectedEntity(EntityGuid entity) => _collectedSet.Contains(entity);

    public void SetFlag(string key, bool value) => _flags[ValidateKey(key)] = value;
    public bool TryGetFlag(string key, out bool value) => _flags.TryGetValue(key, out value);

    public void SetInt(string key, long value) => _ints[ValidateKey(key)] = value;
    public bool TryGetInt(string key, out long value) => _ints.TryGetValue(key, out value);

    public void SetFloat(string key, double value)
    {
        if (!double.IsFinite(value)) throw new ArgumentOutOfRangeException(nameof(value), "Float value must be finite.");
        _floats[ValidateKey(key)] = value;
    }

    public bool TryGetFloat(string key, out double value) => _floats.TryGetValue(key, out value);

    public void SetVector(string key, Vector3 value)
    {
        if (!float.IsFinite(value.X) || !float.IsFinite(value.Y) || !float.IsFinite(value.Z))
            throw new ArgumentOutOfRangeException(nameof(value), "Vector3 components must be finite.");
        _vectors[ValidateKey(key)] = value;
    }

    public bool TryGetVector(string key, out Vector3 value) => _vectors.TryGetValue(key, out value);

    public void SetString(string key, string value) => _strings[ValidateKey(key)] = value ?? string.Empty;
    public bool TryGetString(string key, out string value) => _strings.TryGetValue(key, out value!);

    public string ToJson()
    {
        if (GameVersion < 1) throw new InvalidOperationException("GameVersion must be >= 1.");
        if (!double.IsFinite(PlayTimeSeconds) || PlayTimeSeconds < 0.0)
            throw new InvalidOperationException("PlayTimeSeconds must be finite and >= 0.");

        byte[] payloadBytes = WriteCanonicalPayloadBytes();
        string hashHex = Convert.ToHexString(SHA256.HashData(payloadBytes)).ToLowerInvariant();

        using var outer = new MemoryStream();
        using (var w = new Utf8JsonWriter(outer, new JsonWriterOptions { Indented = false }))
        {
            w.WriteStartObject();
            w.WriteString("schema", SchemaId);
            w.WriteNumber("formatVersion", CurrentFormatVersion);
            w.WriteString("sha256", hashHex);
            w.WritePropertyName("payload");
            w.WriteRawValue(payloadBytes, skipInputValidation: true);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(outer.ToArray());
    }

    public static bool TryParse(string json, out SaveData? data, out SaveStatus status, out string? error)
    {
        data = null;
        error = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            status = SaveStatus.Corrupted;
            error = "Save file is empty.";
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                status = SaveStatus.Corrupted;
                error = "Save root must be a JSON object.";
                return false;
            }
            if (!root.TryGetProperty("schema", out JsonElement schemaEl) || schemaEl.GetString() != SchemaId)
            {
                status = SaveStatus.Corrupted;
                error = $"Expected save schema '{SchemaId}'.";
                return false;
            }
            if (!root.TryGetProperty("formatVersion", out JsonElement verEl) || !verEl.TryGetInt32(out int formatVersion))
            {
                status = SaveStatus.Corrupted;
                error = "Missing or invalid formatVersion.";
                return false;
            }
            if (formatVersion < 1 || formatVersion > CurrentFormatVersion)
            {
                status = SaveStatus.UnsupportedVersion;
                error = $"Unsupported save formatVersion {formatVersion} (supported: {CurrentFormatVersion}).";
                return false;
            }
            if (!root.TryGetProperty("sha256", out JsonElement shaEl) || shaEl.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("payload", out JsonElement payloadEl) || payloadEl.ValueKind != JsonValueKind.Object)
            {
                status = SaveStatus.Corrupted;
                error = "Missing sha256 or payload object.";
                return false;
            }

            string expectedHash = shaEl.GetString() ?? string.Empty;
            string actualHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payloadEl.GetRawText()))).ToLowerInvariant();
            if (!string.Equals(expectedHash, actualHash, StringComparison.Ordinal))
            {
                status = SaveStatus.Corrupted;
                error = "Save SHA-256 checksum mismatch.";
                return false;
            }

            if (!payloadEl.TryGetProperty("gameVersion", out JsonElement gvEl) || !gvEl.TryGetInt32(out int gameVersion) || gameVersion < 1)
            {
                status = SaveStatus.Corrupted;
                error = "Invalid payload.gameVersion.";
                return false;
            }
            if (!payloadEl.TryGetProperty("sceneGuid", out JsonElement sgEl) ||
                !AssetGuid.TryParse(sgEl.GetString(), out AssetGuid sceneGuid) || sceneGuid.IsNil)
            {
                status = SaveStatus.Corrupted;
                error = "Invalid payload.sceneGuid.";
                return false;
            }

            var parsed = new SaveData(sceneGuid, gameVersion);
            if (payloadEl.TryGetProperty("checkpointId", out JsonElement cpEl))
            {
                if (cpEl.ValueKind != JsonValueKind.String) { status = SaveStatus.Corrupted; error = "Invalid checkpointId."; return false; }
                parsed.CheckpointId = cpEl.GetString() ?? string.Empty;
            }
            if (payloadEl.TryGetProperty("playTimeSeconds", out JsonElement ptEl))
            {
                if (!ptEl.TryGetDouble(out double pt) || !double.IsFinite(pt) || pt < 0.0)
                {
                    status = SaveStatus.Corrupted;
                    error = "Invalid playTimeSeconds.";
                    return false;
                }
                parsed.PlayTimeSeconds = pt;
            }
            if (payloadEl.TryGetProperty("collectedEntities", out JsonElement ceEl))
            {
                if (ceEl.ValueKind != JsonValueKind.Array) { status = SaveStatus.Corrupted; error = "Invalid collectedEntities."; return false; }
                foreach (JsonElement item in ceEl.EnumerateArray())
                {
                    if (!EntityGuid.TryParse(item.GetString(), out EntityGuid eg) || eg.IsNil)
                    {
                        status = SaveStatus.Corrupted;
                        error = "Invalid EntityGuid in collectedEntities.";
                        return false;
                    }
                    parsed._collectedSet.Add(eg);
                }
            }
            if (payloadEl.TryGetProperty("flags", out JsonElement flagsEl))
            {
                if (flagsEl.ValueKind != JsonValueKind.Object) { status = SaveStatus.Corrupted; error = "Invalid flags."; return false; }
                foreach (JsonProperty p in flagsEl.EnumerateObject())
                {
                    if (p.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    {
                        status = SaveStatus.Corrupted;
                        error = $"Invalid bool flag '{p.Name}'.";
                        return false;
                    }
                    parsed.SetFlag(p.Name, p.Value.GetBoolean());
                }
            }
            if (payloadEl.TryGetProperty("ints", out JsonElement intsEl))
            {
                if (intsEl.ValueKind != JsonValueKind.Object) { status = SaveStatus.Corrupted; error = "Invalid ints."; return false; }
                foreach (JsonProperty p in intsEl.EnumerateObject())
                {
                    if (!p.Value.TryGetInt64(out long v)) { status = SaveStatus.Corrupted; error = $"Invalid int '{p.Name}'."; return false; }
                    parsed.SetInt(p.Name, v);
                }
            }
            if (payloadEl.TryGetProperty("floats", out JsonElement floatsEl))
            {
                if (floatsEl.ValueKind != JsonValueKind.Object) { status = SaveStatus.Corrupted; error = "Invalid floats."; return false; }
                foreach (JsonProperty p in floatsEl.EnumerateObject())
                {
                    if (!p.Value.TryGetDouble(out double v) || !double.IsFinite(v))
                    {
                        status = SaveStatus.Corrupted;
                        error = $"Invalid float '{p.Name}'.";
                        return false;
                    }
                    parsed.SetFloat(p.Name, v);
                }
            }
            if (payloadEl.TryGetProperty("vectors", out JsonElement vecsEl))
            {
                if (vecsEl.ValueKind != JsonValueKind.Object) { status = SaveStatus.Corrupted; error = "Invalid vectors."; return false; }
                foreach (JsonProperty p in vecsEl.EnumerateObject())
                {
                    if (p.Value.ValueKind != JsonValueKind.Array || p.Value.GetArrayLength() != 3 ||
                        !p.Value[0].TryGetSingle(out float x) || !p.Value[1].TryGetSingle(out float y) || !p.Value[2].TryGetSingle(out float z) ||
                        !float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
                    {
                        status = SaveStatus.Corrupted;
                        error = $"Invalid vector '{p.Name}'.";
                        return false;
                    }
                    parsed.SetVector(p.Name, new Vector3(x, y, z));
                }
            }
            if (payloadEl.TryGetProperty("strings", out JsonElement strsEl))
            {
                if (strsEl.ValueKind != JsonValueKind.Object) { status = SaveStatus.Corrupted; error = "Invalid strings."; return false; }
                foreach (JsonProperty p in strsEl.EnumerateObject())
                {
                    if (p.Value.ValueKind != JsonValueKind.String) { status = SaveStatus.Corrupted; error = $"Invalid string '{p.Name}'."; return false; }
                    parsed.SetString(p.Name, p.Value.GetString() ?? string.Empty);
                }
            }

            data = parsed;
            status = SaveStatus.Ok;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or ArgumentException)
        {
            status = SaveStatus.Corrupted;
            error = ex.Message;
            return false;
        }
    }

    private byte[] WriteCanonicalPayloadBytes()
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false }))
        {
            w.WriteStartObject();
            w.WriteNumber("gameVersion", GameVersion);
            w.WriteString("sceneGuid", SceneGuid.ToString());
            w.WriteString("checkpointId", CheckpointId ?? string.Empty);
            w.WriteNumber("playTimeSeconds", PlayTimeSeconds);

            w.WriteStartArray("collectedEntities");
            foreach (EntityGuid eg in CollectedEntities) w.WriteStringValue(eg.ToString());
            w.WriteEndArray();

            WriteSortedMap(w, "flags", _flags, (writer, v) => writer.WriteBooleanValue(v));
            WriteSortedMap(w, "ints", _ints, (writer, v) => writer.WriteNumberValue(v));
            WriteSortedMap(w, "floats", _floats, (writer, v) => writer.WriteNumberValue(v));
            WriteSortedMap(w, "vectors", _vectors, (writer, v) =>
            {
                writer.WriteStartArray();
                writer.WriteNumberValue(v.X);
                writer.WriteNumberValue(v.Y);
                writer.WriteNumberValue(v.Z);
                writer.WriteEndArray();
            });
            WriteSortedMap(w, "strings", _strings, (writer, v) => writer.WriteStringValue(v));

            w.WriteEndObject();
        }
        return stream.ToArray();
    }

    private static void WriteSortedMap<T>(Utf8JsonWriter writer, string name, Dictionary<string, T> map, Action<Utf8JsonWriter, T> writeValue)
    {
        writer.WriteStartObject(name);
        if (map.Count > 0)
        {
            var keys = new List<string>(map.Keys);
            keys.Sort(StringComparer.Ordinal);
            for (int i = 0; i < keys.Count; ++i)
            {
                writer.WritePropertyName(keys[i]);
                writeValue(writer, map[keys[i]]);
            }
        }
        writer.WriteEndObject();
    }

    private static string ValidateKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException("Save key must not be empty.", nameof(key));
        return key;
    }
}

public interface ISaveStore
{
    SaveStatus Save(string slotName, SaveData data);
    SaveLoadResult Load(string slotName, bool allowBackupFallback = false);
    bool Exists(string slotName);
    bool Delete(string slotName);
    IReadOnlyList<string> ListSlots();
}

internal static class SaveSlotValidator
{
    private static readonly HashSet<string> s_reservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    public static bool IsValid(string? slotName)
    {
        if (string.IsNullOrEmpty(slotName) || slotName.Length > 64) return false;
        if (s_reservedNames.Contains(slotName)) return false;
        for (int i = 0; i < slotName.Length; ++i)
        {
            char c = slotName[i];
            bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '-';
            if (!ok) return false;
        }
        return true;
    }

    public static string RequireValid(string slotName)
    {
        if (!IsValid(slotName))
            throw new ArgumentException($"Invalid save slot name '{slotName}': expected [A-Za-z0-9_-]{{1,64}}.", nameof(slotName));
        return slotName;
    }
}

// Atomic disk save store using .tmp + Flush(true) + .bak backup replacement (Spec 0215 R2).
public sealed class FileSaveStore : ISaveStore
{
    private static readonly UTF8Encoding s_utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly string _rootDirectory;

    public FileSaveStore(string rootDirectory)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory))
            throw new ArgumentException("rootDirectory is required.", nameof(rootDirectory));
        _rootDirectory = Path.GetFullPath(rootDirectory);
    }

    public string RootDirectory => _rootDirectory;

    public static string ResolveDefaultDirectory(string? applicationName)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(applicationName))
        {
            foreach (char c in applicationName)
            {
                if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '-')
                    sb.Append(c);
            }
        }
        string appFolder = sb.Length > 0 ? sb.ToString() : "AtlantisGame";
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData)) localAppData = AppContext.BaseDirectory;
        return Path.Combine(localAppData, "Atlantis", "Saves", appFolder);
    }

    public SaveStatus Save(string slotName, SaveData data)
    {
        SaveSlotValidator.RequireValid(slotName);
        if (data is null) throw new ArgumentNullException(nameof(data));

        string primaryPath = GetPrimaryPath(slotName);
        string backupPath = GetBackupPath(slotName);
        string tmpPath = $"{primaryPath}.tmp.{Environment.ProcessId}";
        try
        {
            Directory.CreateDirectory(_rootDirectory);
            byte[] bytes = s_utf8NoBom.GetBytes(data.ToJson());
            using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }

            if (File.Exists(primaryPath))
            {
                File.Replace(tmpPath, primaryPath, backupPath, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(tmpPath, primaryPath, overwrite: true);
            }
            return SaveStatus.Ok;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDeleteQuietly(tmpPath);
            return SaveStatus.IoError;
        }
    }

    public SaveLoadResult Load(string slotName, bool allowBackupFallback = false)
    {
        SaveSlotValidator.RequireValid(slotName);
        string primaryPath = GetPrimaryPath(slotName);
        string backupPath = GetBackupPath(slotName);

        if (File.Exists(primaryPath))
        {
            SaveLoadResult primary = LoadFile(primaryPath);
            if (primary.Status == SaveStatus.Ok || primary.Status == SaveStatus.UnsupportedVersion) return primary;
            if (allowBackupFallback && File.Exists(backupPath))
            {
                SaveLoadResult backup = LoadFile(backupPath);
                if (backup.Status == SaveStatus.Ok)
                    return new SaveLoadResult(SaveStatus.RestoredFromBackup, backup.Data, null);
            }
            return primary;
        }

        if (allowBackupFallback && File.Exists(backupPath))
        {
            SaveLoadResult backup = LoadFile(backupPath);
            if (backup.Status == SaveStatus.Ok)
                return new SaveLoadResult(SaveStatus.RestoredFromBackup, backup.Data, null);
            return backup;
        }

        return new SaveLoadResult(SaveStatus.NotFound, null, $"Save slot '{slotName}' not found.");
    }

    public bool Exists(string slotName)
    {
        SaveSlotValidator.RequireValid(slotName);
        return File.Exists(GetPrimaryPath(slotName));
    }

    public bool Delete(string slotName)
    {
        SaveSlotValidator.RequireValid(slotName);
        bool removed = false;
        string primaryPath = GetPrimaryPath(slotName);
        string backupPath = GetBackupPath(slotName);
        if (File.Exists(primaryPath)) { File.Delete(primaryPath); removed = true; }
        if (File.Exists(backupPath)) { File.Delete(backupPath); removed = true; }
        return removed;
    }

    public IReadOnlyList<string> ListSlots()
    {
        if (!Directory.Exists(_rootDirectory)) return Array.Empty<string>();
        var slots = new List<string>();
        foreach (string file in Directory.EnumerateFiles(_rootDirectory, "*.json"))
        {
            string stem = Path.GetFileNameWithoutExtension(file);
            if (SaveSlotValidator.IsValid(stem)) slots.Add(stem);
        }
        slots.Sort(StringComparer.Ordinal);
        return slots;
    }

    public string GetPrimaryPath(string slotName) => Path.Combine(_rootDirectory, SaveSlotValidator.RequireValid(slotName) + ".json");
    public string GetBackupPath(string slotName) => Path.Combine(_rootDirectory, SaveSlotValidator.RequireValid(slotName) + ".json.bak");

    private static SaveLoadResult LoadFile(string path)
    {
        try
        {
            string json = File.ReadAllText(path, s_utf8NoBom);
            if (SaveData.TryParse(json, out SaveData? parsed, out SaveStatus status, out string? error))
                return new SaveLoadResult(SaveStatus.Ok, parsed, null);
            return new SaveLoadResult(status, null, error);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new SaveLoadResult(SaveStatus.IoError, null, ex.Message);
        }
    }

    private static void TryDeleteQuietly(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}

// Deterministic in-memory save store for zero-GPU ReplayRunner and unit tests (Spec 0215 R2).
public sealed class MemorySaveStore : ISaveStore
{
    private readonly Dictionary<string, string> _primary = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _backup = new(StringComparer.Ordinal);

    public SaveStatus Save(string slotName, SaveData data)
    {
        SaveSlotValidator.RequireValid(slotName);
        if (data is null) throw new ArgumentNullException(nameof(data));
        string json = data.ToJson();
        if (_primary.TryGetValue(slotName, out string? existing)) _backup[slotName] = existing;
        _primary[slotName] = json;
        return SaveStatus.Ok;
    }

    public SaveLoadResult Load(string slotName, bool allowBackupFallback = false)
    {
        SaveSlotValidator.RequireValid(slotName);
        if (_primary.TryGetValue(slotName, out string? raw))
        {
            if (SaveData.TryParse(raw, out SaveData? parsed, out SaveStatus status, out string? error))
                return new SaveLoadResult(SaveStatus.Ok, parsed, null);
            if (status == SaveStatus.UnsupportedVersion)
                return new SaveLoadResult(status, null, error);
            if (allowBackupFallback && _backup.TryGetValue(slotName, out string? bakRaw) &&
                SaveData.TryParse(bakRaw, out SaveData? bakParsed, out _, out _))
            {
                return new SaveLoadResult(SaveStatus.RestoredFromBackup, bakParsed, null);
            }
            return new SaveLoadResult(status, null, error);
        }

        if (allowBackupFallback && _backup.TryGetValue(slotName, out string? backupRaw))
        {
            if (SaveData.TryParse(backupRaw, out SaveData? bakParsed, out SaveStatus bakStatus, out string? bakError))
                return new SaveLoadResult(SaveStatus.RestoredFromBackup, bakParsed, null);
            return new SaveLoadResult(bakStatus, null, bakError);
        }

        return new SaveLoadResult(SaveStatus.NotFound, null, $"Save slot '{slotName}' not found.");
    }

    public bool Exists(string slotName) => _primary.ContainsKey(SaveSlotValidator.RequireValid(slotName));

    public bool Delete(string slotName)
    {
        SaveSlotValidator.RequireValid(slotName);
        bool a = _primary.Remove(slotName);
        bool b = _backup.Remove(slotName);
        return a || b;
    }

    public IReadOnlyList<string> ListSlots()
    {
        if (_primary.Count == 0) return Array.Empty<string>();
        var list = new List<string>(_primary.Keys);
        list.Sort(StringComparer.Ordinal);
        return list;
    }
}
