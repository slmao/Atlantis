using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Atlantis.Editor.Model;
using Atlantis.Gameplay;
using Atlantis.Gameplay.Authoring;
using Atlantis.Gameplay.Remote;

namespace Atlantis.Editor;

internal sealed record NamedSelectionLibrary(string Revision, IReadOnlyList<NamedSelection> Entries);

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed class NamedSelectionStore(string scope, string? localData = null)
{
    private const int Limit = 64 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly string _directory = Path.Combine(localData ??
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Atlantis", "NamedSelections", "v1");
    private string StoragePath => Path.Combine(_directory, scope + ".json");

    internal static string ValidateName(string name)
    {
        var trimmed = name.Trim();
        try
        {
            if (trimmed.Length > 0 && NodeNames.IsValid(trimmed) && Utf8.GetByteCount(trimmed) <= 64)
                return trimmed;
        }
        catch (EncoderFallbackException) { }
        throw new IOException("Enter a valid selection name of up to 64 UTF-8 bytes.");
    }

    internal NamedSelectionLibrary Read()
    {
        var file = StoragePath;
        try { SavedSceneWorkspace.Ordinary(file, directory: false); }
        catch (FileNotFoundException) { return new("", []); }
        catch (DirectoryNotFoundException) { return new("", []); }

        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length is <= 0 or > Limit) throw Invalid();
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        try
        {
            _ = Utf8.GetCharCount(bytes);
            using var json = JsonDocument.Parse(bytes);
            var root = json.RootElement;
            if (!Shape(root, "version", "scope", "sets") || root.GetProperty("version").GetInt32() != 1 ||
                root.GetProperty("scope").GetString() != scope) throw Invalid();
            var sets = root.GetProperty("sets");
            if (sets.GetArrayLength() > NamedSelection.Capacity) throw Invalid();
            var entries = new List<NamedSelection>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var ids = new HashSet<Guid>();
            foreach (var entry in sets.EnumerateArray())
            {
                if (!Shape(entry, "id", "name", "sourceFingerprint", "members")) throw Invalid();
                var id = entry.GetProperty("id").GetString();
                var name = entry.GetProperty("name").GetString();
                var digest = entry.GetProperty("sourceFingerprint").GetString();
                var members = entry.GetProperty("members");
                if (!Guid.TryParseExact(id, "D", out var key) || key == Guid.Empty || key.ToString("D") != id ||
                    !ids.Add(key) || name is null || ValidateName(name) != name || !names.Add(name) ||
                    digest is null || digest.Length != 64 || !digest.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') ||
                    members.GetArrayLength() is < NamedSelection.MinMembers or > NamedSelection.MaxMembers) throw Invalid();
                var nodes = new List<EntityGuid>();
                string? previous = null;
                foreach (var value in members.EnumerateArray())
                {
                    var spelling = value.GetString();
                    var node = spelling is null ? null : Codec.DecodeEntity(JsonValue.String(spelling));
                    if (node is not EntityGuid guid || guid.ToString() != spelling || guid == default ||
                        string.CompareOrdinal(previous, spelling) >= 0) throw Invalid();
                    nodes.Add(guid);
                    previous = spelling;
                }
                entries.Add(new(key, name, digest, nodes));
            }
            return new(Convert.ToHexString(SHA256.HashData(bytes)), entries);
        }
        catch (Exception e) when (e is JsonException or DecoderFallbackException or InvalidOperationException or FormatException)
        {
            throw new IOException("Named selections contain invalid or unsupported data. The file was retained.", e);
        }
    }

    internal NamedSelectionLibrary Write(string expected, Guid? replace, NamedSelection? entry)
    {
        RenderLookStore.EnsureDirectory(_directory);
        var file = StoragePath;
        var lockPath = file + ".lock";
        try { SavedSceneWorkspace.Ordinary(lockPath, directory: false); }
        catch (FileNotFoundException) { }
        using var lease = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var current = Read();
        if (current.Revision != expected) throw new IOException("Named selections changed. Refresh the list before retrying.");
        var entries = current.Entries.ToList();
        if (replace is Guid id)
        {
            int index = entries.FindIndex(set => set.Id == id);
            if (index < 0) throw new IOException("The named selection no longer exists. Refresh the list.");
            if (entry is null) entries.RemoveAt(index);
            else if (entry.Id != id) throw Invalid();
            else entries[index] = entry;
        }
        else if (entry is not null) entries.Add(entry);
        if (entries.Count > NamedSelection.Capacity) throw new IOException("This scene already has 16 named selections.");
        if (entries.Select(set => set.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != entries.Count)
            throw new IOException("A named selection already uses that name.");

        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1,
            scope,
            sets = entries.Select(set => new
            {
                id = set.Id,
                name = ValidateName(set.Name),
                sourceFingerprint = set.Fingerprint,
                members = set.Nodes.Select(node => node.ToString()),
            }),
        });
        if (bytes.Length > Limit) throw Invalid();
        var stage = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            if (Read().Revision != expected) throw new IOException("Named selections changed before replacement. Refresh the list.");
            if (expected.Length == 0) File.Move(stage, file);
            else SavedSceneCleanupWindows.ReplaceReceipt(stage, file);
        }
        catch (Win32Exception e)
        {
            throw new IOException("Could not replace named selections. The previous library was retained.", e);
        }
        finally
        {
            try { File.Delete(stage); }
            catch (Exception e) when (SavedSceneWorkspace.IsLocalFailure(e)) { }
        }
        return new(Convert.ToHexString(SHA256.HashData(bytes)), entries);
    }

    private static bool Shape(JsonElement value, params string[] keys) =>
        value.ValueKind == JsonValueKind.Object &&
        value.EnumerateObject().Select(field => field.Name).ToHashSet(StringComparer.Ordinal).SetEquals(keys) &&
        value.EnumerateObject().Count() == keys.Length;

    private static IOException Invalid() => new("Named selections contain invalid or unsupported data. The file was retained.");
}
