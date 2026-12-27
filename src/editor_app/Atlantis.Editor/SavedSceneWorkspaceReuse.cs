using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Atlantis.Editor.Model;

namespace Atlantis.Editor;

internal sealed partial class SavedSceneWorkspace
{
    internal sealed record HereStart(RuntimeProcess Runtime, SavedSceneBuildReceipt Receipt, SavedSceneIdentity Identity,
        string Source, SavedSceneReceiptStore.SlotState? Slot, IDisposable Pin);

    private sealed record WindowReceipt(SavedSceneBuildReceipt Receipt, SavedSceneIdentity Identity, IDisposable Pin);
    private readonly object _reuseLock = new();
    private readonly List<WindowReceipt> _windowReceipts = [];
    private SavedSceneReceiptStore.SlotState? _windowSlot;
    private SavedSceneIdentity? _activeScene;
    private bool _reuseClosed;

    private SavedSceneReceiptStore.SlotState? ObserveReuseSlot()
    {
        try { return _store.Snapshot(); }
        catch (Exception error) when (IsLocalFailure(error))
        {
            lock (_reuseLock) ClearWindowReceipts();
            return null;
        }
    }

    private void FollowSlot(SavedSceneReceiptStore.SlotState? slot)
    {
        if (_windowSlot != slot) ClearWindowReceipts();
        _windowSlot = slot;
    }

    private void OnWindowBuildAdmitted(SavedSceneReceiptStore.SlotState? before, string name)
    {
        lock (_reuseLock)
        {
            FollowSlot(before);
            RemoveWindowReceipt(_windowReceipts.FindIndex(entry => entry.Receipt.Build.Input.Name == name));
            _windowSlot = _store.Snapshot();
        }
    }

    private void OnWindowBuildRecorded(SavedSceneBuildReceipt receipt)
    {
        lock (_reuseLock) _windowSlot = _store.Snapshot();
        try { Retain(receipt, ReadSceneIdentity(receipt.Build.Input.Name, receipt.Build.Files.Catalog)); }
        catch (Exception error) when (IsLocalFailure(error)) { } // The durable receipt remains available for another guarded open.
    }

    private static SavedSceneCleanupWindows.PinnedDirectories PinAttempt(string directory)
    {
        var pin = new SavedSceneCleanupWindows.PinnedDirectories();
        try { _ = pin.Add(directory); return pin; }
        catch { pin.Dispose(); throw; }
    }

    // Called under the checkout lease. A launch owns a separate pin even while its proof is retained.
    private void Retain(SavedSceneBuildReceipt receipt, SavedSceneIdentity identity)
    {
        lock (_reuseLock)
        {
            if (_reuseClosed) return;
            int previous = _windowReceipts.FindIndex(entry => entry.Receipt.Build.Input.Name == receipt.Build.Input.Name);
            if (previous >= 0 && _windowReceipts[previous].Receipt == receipt) return;
            var pin = PinAttempt(receipt.Build.Directory);
            RemoveWindowReceipt(previous);
            if (_windowReceipts.Count == 2)
                RemoveWindowReceipt(_windowReceipts.FindIndex(entry => entry.Identity != _activeScene));
            _windowReceipts.Add(new(receipt, identity, pin));
        }
    }

    private void RemoveWindowReceipt(int index)
    {
        if (index < 0) return;
        _windowReceipts[index].Pin.Dispose();
        _windowReceipts.RemoveAt(index);
    }

    private void ClearWindowReceipts()
    {
        foreach (var entry in _windowReceipts) entry.Pin.Dispose();
        _windowReceipts.Clear();
    }

    internal void CloseWindowReuse()
    {
        lock (_reuseLock)
        {
            _reuseClosed = true;
            ClearWindowReceipts();
        }
    }

    internal void RecordPromoted(SavedSceneIdentity identity)
    {
        lock (_reuseLock) _activeScene = identity;
        _recent.Record(identity);
    }

    private SavedSceneBuildReceipt? FindHereReceipt(SavedSceneInput input, SavedSceneReceiptStore.SlotState? slot,
        bool observeUnderLease = false)
    {
        lock (_reuseLock)
        {
            if (observeUnderLease) FollowSlot(slot);
            if (slot?.Receipt is { } stored && stored.Build.Input.Name == input.Name) return stored;
            return _windowSlot == slot ? _windowReceipts.Find(entry => entry.Receipt.Build.Input.Name == input.Name)?.Receipt : null;
        }
    }

    private SavedSceneReceiptStore.SlotState? ReadHereSlot()
    {
        var slot = _store.Snapshot();
        lock (_reuseLock)
            if (_windowSlot == slot || _windowReceipts.Count == 0) return slot;
        // A slot can change while this window's own Build holds the lease.
        // Re-read under the lease before releasing retained directory pins.
        using var held = _store.Lease();
        slot = _store.Snapshot();
        lock (_reuseLock) FollowSlot(slot);
        return slot;
    }

    internal SavedSceneEligibility CheckHere(SavedSceneInput input, CancellationToken cancellation)
    {
        try
        {
            input = Normalize(input);
            var slot = ReadHereSlot();
            var receipt = FindHereReceipt(input, slot);
            if (receipt is null) return Unavailable("No verified build for this scene in the current window.");
            var checkedBuild = VerifyReceipt(input, receipt, cancellation);
            if (checkedBuild.Build is null) return checkedBuild;
            var identity = ReadSceneIdentity(input.Name, receipt.Build.Files.Catalog);
            if (ReadHereSlot() != slot) return Unavailable("The recorded build changed while checking.");
            return new(checkedBuild.Build, "Ready to open here.", identity);
        }
        catch (Exception error) when (IsLocalFailure(error))
        {
            _ = ObserveReuseSlot();
            return Unavailable("Cannot verify the build for Open Here. " + error.Message);
        }
    }

    internal bool IsCurrentRecorded(SavedSceneBuild expected)
    {
        try { return _store.Read()?.Build == expected; }
        catch (Exception error) when (IsLocalFailure(error)) { return false; }
    }

    internal HereStart StartHere(SavedSceneBuild expected, SavedSceneIdentity? recent, string runtimePath, ulong parent,
        bool projectAssets, bool allowPrefabRegistration, CancellationToken cancellation, string? renderPath = null,
        bool enableRenderDoc = false, string? diffuseGiMode = null, string? specularGiMode = null,
        string? giQualityTier = null)
    {
        using var held = _store.Lease();
        var slot = _store.Snapshot();
        var receipt = FindHereReceipt(expected.Input, slot, observeUnderLease: true);
        if (receipt?.Build != expected) throw new IOException("The build changed. Refresh Saved Scenes before trying again.");
        var verified = VerifyReceipt(expected.Input, receipt, cancellation);
        if (verified.Build is null) throw new IOException(verified.Detail);
        var identity = ReadSceneIdentity(expected.Input.Name, expected.Files.Catalog);
        if (recent is not null && recent != identity) throw new IOException("This location now contains a different scene.");
        if (!string.Equals(identity.Scene.ToString("D"), expected.SceneGuid, StringComparison.OrdinalIgnoreCase))
            throw new IOException("This location now contains a different scene.");
        var source = Path.Combine(Unit(identity.Name), SourceLeaf);
        var pin = PinAttempt(expected.Directory);
        try
        {
            if (Files(identity.Name) != expected.Files || _store.Snapshot() != slot)
                throw new IOException("The target or its build changed before opening. Build again.");
            cancellation.ThrowIfCancellationRequested();
            Retain(receipt, identity);
            var runtime = RuntimeProcess.Start(new(runtimePath, null, parent, RuntimeProcess.NewWorkDirectory())
            {
                CatalogPath = expected.Catalog,
                SceneGuid = expected.SceneGuid,
                CatalogSourcePath = expected.CatalogSource,
                AssetsRoot = Path.Combine(checkout, "assets"),
                RenderPath = renderPath,
                DiffuseGiMode = diffuseGiMode,
                SpecularGiMode = specularGiMode,
                GiQualityTier = giQualityTier,
                ProjectAssets = projectAssets,
                AllowPrefabRegistration = allowPrefabRegistration,
                EnableRenderDoc = enableRenderDoc,
            });
            return new(runtime, receipt, identity, source, slot, pin);
        }
        catch { pin.Dispose(); throw; }
    }

    internal bool VerifyStarted(HereStart started)
    {
        using var held = _store.Lease();
        var build = started.Receipt.Build;
        return _store.Snapshot() == started.Slot && FindHereReceipt(build.Input, started.Slot) == started.Receipt &&
            ReadSceneIdentity(started.Identity.Name, build.Files.Catalog) == started.Identity &&
            string.Equals(started.Identity.Scene.ToString("D"), build.SceneGuid, StringComparison.OrdinalIgnoreCase) &&
            Files(started.Identity.Name) == build.Files &&
            IsCurrent(build);
    }
}
