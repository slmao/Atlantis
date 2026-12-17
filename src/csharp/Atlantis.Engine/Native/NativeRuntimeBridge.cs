using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Atlantis.Gameplay;

namespace Atlantis.Engine.Native;

// Quarantined managed wrapper around native AtlantisRuntime handle (ADR 0246 D3).
internal sealed unsafe class NativeRuntimeBridge : IDisposable
{
    private nint _handle;

    private NativeRuntimeBridge(nint handle) => _handle = handle;

    internal static (uint Major, uint Minor, uint Patch) GetAbiVersion(string? sdkRoot)
    {
        NativeMethods.ConfigureSdkRoot(sdkRoot);
        NativeMethods.atlantis_rt_abi_version(out uint major, out uint minor, out uint patch);
        return (major, minor, patch);
    }

    internal static void Log(NativeLogLevel level, string message)
    {
        try
        {
            NativeMethods.atlantis_rt_log((int)level, message);
        }
        catch
        {
            // Never let logging failures mask primary diagnostics or block teardown.
        }
    }

    internal static string LastError()
    {
        nint ptr = NativeMethods.atlantis_rt_last_error();
        return ptr == nint.Zero ? string.Empty : (Marshal.PtrToStringUTF8(ptr) ?? string.Empty);
    }

    internal static (NativeRuntimeBridge? Bridge, string? Error) Create(GameHostOptions options)
    {
        NativeMethods.ConfigureSdkRoot(options.SdkRoot);
        var allocated = new List<nint>(7);
        nint AllocUtf8(string? text)
        {
            if (string.IsNullOrEmpty(text)) return nint.Zero;
            nint ptr = Marshal.StringToCoTaskMemUTF8(text);
            allocated.Add(ptr);
            return ptr;
        }

        try
        {
            var cfg = new NativeRuntimeConfig
            {
                StructSize = (uint)sizeof(NativeRuntimeConfig),
                ApplicationName = AllocUtf8(options.ApplicationName),
                CatalogPath = AllocUtf8(options.CatalogPath),
                SceneGuid = NativeGuid.FromAsset(options.SceneGuid),
                SdkRoot = AllocUtf8(options.SdkRoot),
                ShaderManifestPath = AllocUtf8(options.ShaderManifestPath),
                DefaultEnvironmentPath = AllocUtf8(options.DefaultEnvironmentPath),
                DefaultEnvironmentMetaPath = AllocUtf8(options.DefaultEnvironmentMetaPath),
                ParentWindowHandle = options.ParentWindowHandle,
                RemotePort = options.RemotePort ?? 0,
                EnableRemote = options.RemotePort.HasValue ? (byte)1 : (byte)0,
                EnableValidationLayers = options.EnableValidationLayers ? (byte)1 : (byte)0,
                SessionFilePath = AllocUtf8(options.SessionFilePath),
            };

            int rc = NativeMethods.atlantis_rt_create(in cfg, out nint handle);
            if (rc != (int)NativeResult.Ok || handle == nint.Zero)
                return (null, $"atlantis_rt_create failed ({(NativeResult)rc}): {LastError()}");
            return (new NativeRuntimeBridge(handle), null);
        }
        finally
        {
            foreach (nint ptr in allocated) Marshal.FreeCoTaskMem(ptr);
        }
    }

    internal bool ShouldContinue => _handle != nint.Zero && NativeMethods.atlantis_rt_should_continue(_handle) != 0;

    internal void ApplyWorldCommands()
    {
        int rc = NativeMethods.atlantis_rt_apply_world_commands(_handle);
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"World command application failed ({(NativeResult)rc}): {LastError()}");
    }

    internal void RunFrame()
    {
        int rc = NativeMethods.atlantis_rt_run_frame(_handle);
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"Frame execution failed ({(NativeResult)rc}): {LastError()}");
    }

    internal void RequestClose()
    {
        if (_handle != nint.Zero) _ = NativeMethods.atlantis_rt_request_close(_handle);
    }

    internal bool EntityExists(EntityGuid entity)
    {
        var guid = NativeGuid.FromEntity(entity);
        int rc = NativeMethods.atlantis_rt_find_entity(_handle, in guid, out byte found);
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"Entity lookup failed ({(NativeResult)rc}): {LastError()}");
        return found != 0;
    }

    internal TransformData GetTransform(EntityGuid entity)
    {
        var guid = NativeGuid.FromEntity(entity);
        var tr = new NativeTransform { StructSize = (uint)sizeof(NativeTransform) };
        int rc = NativeMethods.atlantis_rt_get_entity_transform(_handle, in guid, ref tr);
        if (rc != (int)NativeResult.Ok)
            throw new KeyNotFoundException($"GetTransform({entity}) failed ({(NativeResult)rc}): {LastError()}");
        return new TransformData(
            new Vector3(tr.PosX, tr.PosY, tr.PosZ),
            new Vector3(tr.EulerX, tr.EulerY, tr.EulerZ),
            new Vector3(tr.ScaleX, tr.ScaleY, tr.ScaleZ));
    }

    internal void SetTransform(EntityGuid entity, TransformData transform)
    {
        var guid = NativeGuid.FromEntity(entity);
        var tr = new NativeTransform
        {
            StructSize = (uint)sizeof(NativeTransform),
            PosX = transform.Position.X,
            PosY = transform.Position.Y,
            PosZ = transform.Position.Z,
            EulerX = transform.EulerAnglesRadians.X,
            EulerY = transform.EulerAnglesRadians.Y,
            EulerZ = transform.EulerAnglesRadians.Z,
            ScaleX = transform.Scale.X,
            ScaleY = transform.Scale.Y,
            ScaleZ = transform.Scale.Z,
        };
        int rc = NativeMethods.atlantis_rt_set_entity_transform(_handle, in guid, in tr);
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"SetTransform({entity}) failed ({(NativeResult)rc}): {LastError()}");
    }

    internal NativeInputSnapshot PollInput(bool consumeEdges)
    {
        var snap = new NativeInputSnapshot { StructSize = (uint)sizeof(NativeInputSnapshot) };
        int rc = NativeMethods.atlantis_rt_poll_input(_handle, consumeEdges ? (byte)1 : (byte)0, ref snap);
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"PollInput failed ({(NativeResult)rc}): {LastError()}");
        return snap;
    }

    internal void InjectKey(KeyCode key, bool down)
    {
        int rc = NativeMethods.atlantis_rt_inject_key(_handle, (ushort)key, down ? (byte)1 : (byte)0);
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"InjectKey failed ({(NativeResult)rc}): {LastError()}");
    }

    public void Dispose()
    {
        if (_handle == nint.Zero) return;
        nint handle = _handle;
        _handle = nint.Zero;
        _ = NativeMethods.atlantis_rt_shutdown(handle);
        NativeMethods.atlantis_rt_destroy(handle);
    }
}
