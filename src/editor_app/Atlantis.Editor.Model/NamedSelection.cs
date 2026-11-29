using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Atlantis.Gameplay;

[assembly: InternalsVisibleTo("Atlantis.Editor")]
[assembly: InternalsVisibleTo("Atlantis.Editor.Tests")]

namespace Atlantis.Editor.Model;

/// <summary>A personal selection set; live row identities never enter the local file.</summary>
internal sealed record NamedSelection(Guid Id, string Name, string Fingerprint, IReadOnlyList<EntityGuid> Nodes)
{
    internal const int Capacity = 16;
    internal const int MinMembers = 2;
    internal const int MaxMembers = 64;
}

internal sealed record NamedSelectionBinding(long Lifetime, string Fingerprint, IReadOnlyDictionary<EntityGuid, object> Rows)
{
    internal bool Matches(DocumentTree tree, EntityGuid node) =>
        Rows.TryGetValue(node, out var row) && ReferenceEquals(row, tree.IncarnationOf(node));
}
