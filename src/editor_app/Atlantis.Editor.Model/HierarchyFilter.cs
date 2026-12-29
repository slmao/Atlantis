using System;
using System.Collections.Generic;
using System.Linq;
using Atlantis.Gameplay;

namespace Atlantis.Editor.Model;

public sealed record HierarchyComponent(TypeId? Id, string Label);

public enum HierarchyLightKind { All, Directional, Point, Area }

public sealed record HierarchySnapshot(long Lifetime, ulong Generation, IReadOnlyList<HierarchyRow> Rows,
    IReadOnlyList<HierarchyComponent> Components, IReadOnlyList<Marker> Markers)
{
    public bool HasLightMetadata { get; init; }
    public ulong LightRevision { get; init; }
}

public sealed record HierarchyFilter
{
    public static HierarchyFilter Empty { get; } = new("", null);

    public HierarchyFilter(string? name, TypeId? component, HierarchyLightKind? light = null)
    {
        Name = name?.Trim() ?? "";
        Component = component;
        Light = light;
    }

    public string Name { get; }
    public TypeId? Component { get; }
    public HierarchyLightKind? Light { get; }
    public bool Active => Name.Length != 0 || Component is not null || Light is not null;

    public bool EquivalentTo(HierarchyFilter other) =>
        Component == other.Component && Light == other.Light && string.Equals(Name, other.Name, StringComparison.OrdinalIgnoreCase);

    public bool Matches(string name, IReadOnlyList<TypeId> components) =>
        (Name.Length == 0 || name.Contains(Name, StringComparison.OrdinalIgnoreCase)) &&
        (Component is not TypeId type || components.Contains(type));

    private static HashSet<EntityGuid> IncludeAncestors(IEnumerable<EntityGuid> matches, Func<EntityGuid, EntityGuid?> parent)
    {
        var visible = new HashSet<EntityGuid>();
        foreach (EntityGuid match in matches)
            for (EntityGuid? node = match; node is EntityGuid id && visible.Add(id); node = parent(id)) { }
        return visible;
    }

    public HierarchyProjection Project(IReadOnlyList<HierarchyRow> rows)
    {
        if (!Active)
            return new(rows, rows.Select(row => row.Node).ToHashSet(), new());

        var parents = rows.ToDictionary(row => row.Node, row => row.Parent);
        var candidates = rows.Where(row => Matches(row.Name, row.ComponentTypes));
        var direct = candidates.Where(row => MatchesLight(row.LightKind)).ToArray();
        var matches = direct.Select(row => row.Node).ToHashSet();
        var visible = IncludeAncestors(matches, node => parents.GetValueOrDefault(node));
        return new(rows.Where(row => visible.Contains(row.Node)).ToArray(), visible, matches)
        {
            DuplicateNames = Name.Length == 0 ? new() : direct.GroupBy(row => row.Name, StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Skip(1).Any()).SelectMany(group => group.Select(row => row.Node)).ToHashSet(),
            MatchingLights = Light is null ? Array.Empty<HierarchyRow>() : direct,
            LightKindsComplete = Light is null || !candidates.Any(row => row.LightKindUnknown)
        };
    }

    private bool MatchesLight(HierarchyLightKind? kind) => Light is null ||
        kind is not null && (Light == HierarchyLightKind.All || Light == kind);

    public bool IncludesSelection(DocumentTree tree, IReadOnlyList<EntityGuid> selection,
        IReadOnlyDictionary<EntityGuid, HierarchyLightKind?>? lightKinds = null)
    {
        if (!Active) return true;
        if (Light is not null && lightKinds is null) return false;
        var matches = tree.Order.Where(node => Matches(tree.NameOf(node), tree.ComponentsOf(node)) &&
            MatchesLight(lightKinds?.GetValueOrDefault(node)));
        var visible = IncludeAncestors(matches, tree.ParentOf);
        return selection.All(visible.Contains);
    }

    public static IReadOnlyList<HierarchyComponent> ComponentChoices(IReadOnlyList<SchemaType> schema)
    {
        // The authoring schema includes child structs as well as top-level components.
        var nested = schema.SelectMany(type => type.Fields).Where(field => field.Kind == TypeKind.Struct)
            .Select(field => field.Type).ToHashSet();
        return schema.Where(type => type.Kind == TypeKind.Struct && !nested.Contains(type.Id))
            .OrderBy(type => type.ShortName, StringComparer.Ordinal)
            .Select(type => new HierarchyComponent(type.Id, type.ShortName)).ToArray();
    }
}

public sealed class HierarchyProjection
{
    private readonly HashSet<EntityGuid> _visible;
    private readonly HashSet<EntityGuid> _matches;

    internal HierarchyProjection(IReadOnlyList<HierarchyRow> rows, HashSet<EntityGuid> visible, HashSet<EntityGuid> matches)
    {
        Rows = rows;
        _visible = visible;
        _matches = matches;
    }

    public IReadOnlyList<HierarchyRow> Rows { get; }
    public IReadOnlyList<HierarchyRow> MatchingLights { get; init; } = Array.Empty<HierarchyRow>();
    public bool LightKindsComplete { get; init; } = true;
    internal HashSet<EntityGuid> DuplicateNames { get; init; } = new();
    public bool HasDuplicateName(EntityGuid node) => DuplicateNames.Contains(node);
    public int MatchCount => _matches.Count;
    public bool Matches(EntityGuid node) => _matches.Contains(node);
    public bool Visible(EntityGuid node) => _visible.Contains(node);

    public bool SameMatchingLights(IReadOnlyList<HierarchyRow> expected) =>
        LightKindsComplete && MatchingLights.Count > 0 && MatchingLights.Count == expected.Count &&
        MatchingLights.Zip(expected).All(pair => pair.First.Node == pair.Second.Node &&
            pair.First.LightKind == pair.Second.LightKind && ReferenceEquals(pair.First.Incarnation, pair.Second.Incarnation));

    public HierarchyRow? Locate(IReadOnlyList<HierarchyRow> full, IReadOnlyList<EntityGuid> selected) =>
        full.FirstOrDefault(row => selected.Contains(row.Node) && !Visible(row.Node)) ??
        full.FirstOrDefault(row => selected.Contains(row.Node));
}

public sealed class HierarchyScrollAnchor
{
    private readonly IReadOnlyList<HierarchyRow> _rows;
    private readonly int _position;

    public HierarchyScrollAnchor(IReadOnlyList<HierarchyRow> rows, HierarchyRow anchor)
    {
        _rows = rows;
        _position = -1;
        for (int i = 0; i < rows.Count; ++i)
        {
            if (!ReferenceEquals(rows[i], anchor)) continue;
            _position = i;
            break;
        }
    }

    public HierarchyRow? Restore(IReadOnlyList<HierarchyRow> rows)
    {
        var current = rows.ToDictionary(row => row.Incarnation);
        for (int i = _position; i >= 0; --i)
            if (current.TryGetValue(_rows[i].Incarnation, out HierarchyRow? row)) return row;
        return rows.FirstOrDefault();
    }
}

/// <summary>Identity and display context of a row and every ancestor, captured from one Hierarchy snapshot.</summary>
public sealed class HierarchyLocation
{
    private readonly IReadOnlyList<HierarchyRow> _chain;

    private HierarchyLocation(IReadOnlyList<HierarchyRow> chain) => _chain = chain;

    public HierarchyRow Target => _chain[0];
    public string NearestParent => _chain.Count == 1 ? "Scene root" : DisplayName(_chain[1]);
    public string ParentPath => _chain.Count == 1 ? NearestParent :
        string.Join(" / ", _chain.Skip(1).Reverse().Select(DisplayName));

    private static string DisplayName(HierarchyRow row) =>
        string.IsNullOrEmpty(row.Name) ? "Unnamed node" : row.Name;

    public static HierarchyLocation? Capture(HierarchyRow row, IReadOnlyDictionary<EntityGuid, HierarchyRow> rows)
    {
        var chain = new List<HierarchyRow> { row };
        while (row.Parent is EntityGuid parent)
        {
            if (!rows.TryGetValue(parent, out var ancestor) || ancestor.Depth != row.Depth - 1) return null;
            chain.Add(ancestor);
            row = ancestor;
        }
        return row.Depth == 0 ? new(chain) : null;
    }

    public bool Matches(DocumentTree tree) => _chain.All(row =>
        ReferenceEquals(tree.IncarnationOf(row.Node), row.Incarnation) &&
        tree.ParentOf(row.Node) == row.Parent && tree.NameOf(row.Node) == row.Name);

    public bool Matches(IReadOnlyDictionary<EntityGuid, HierarchyRow> rows) => _chain.All(expected =>
        rows.TryGetValue(expected.Node, out var row) && ReferenceEquals(row.Incarnation, expected.Incarnation) &&
        row.Parent == expected.Parent && row.Name == expected.Name);
}
