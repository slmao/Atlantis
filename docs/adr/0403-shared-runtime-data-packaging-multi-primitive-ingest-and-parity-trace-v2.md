# ADR 0403: Shared Runtime Data Packaging, Multi-Primitive Ingest & Parity Trace v2

- **Status:** Accepted
- **Date:** 2027-01-01
- **Deciders:** slmao
- **Acceptance:** Accepted by slmao alongside Spec 0373 and Plan 0373
- **Related Spec:** [Spec 0373](../specs/0373-prototype-bridge-live-host-delivery-and-parity-v2.md)
- **Amends:** [ADR 0402](0402-prototype-bridge-host-execution-rolling-parity-and-contract-hardening.md) (D2, D3)
- **Extends:** [ADR 0276](0276-android-managed-csharp-host-touch-lifecycle-and-apk-packaging.md)

## Context

Android publish bypassed `Launcher.csproj` `<Content>` items (dropping `behavior_ir.json`/rules) and `AtlantisGameActivity` skipped overwriting same-length binaries on upgrade; Path A `--overwrite` clobbered custom C#; multi-primitive glTF meshes failed closed; and `parity_trace/1` lacked independent per-tick divergence counts, `executionSource`, and `import_record.json` binding.

## Decision

- **D1 — Shared `runtimeData` & Content-Stamped Android Extraction (extends ADR 0276):** `atlantis.project.json` adds optional `runtimeData: string[]` staged identically by Windows and Android publish into `package_manifest.json` (`runtimeDataFiles`, SHA-256 `contentSha256`). `AtlantisGameActivity` invalidates and refreshes managed dirs (preserving `saves/`) whenever `.atlantis_package_stamp` != `contentSha256`.
- **D2 — Relocated Live `GameHost` Delivery:** Generated Path B `Module` + `Launcher` expose `CreateDefaultInputActions()`, interactive/deterministic modes, safe `World`/`Hud` feedback, `--headless`/`--capture-frame`/`--exit-on-complete`, and standalone `AppContext.BaseDirectory` resolution.
- **D3 — Path A Code Preservation & Lossless Multi-Primitive Splitting (amends ADR 0402 D3):** Path A writes generated code to `src/GameLogic/Generated/` and preserves custom `src/GameLogic/*.cs` across `--overwrite` unless `--reset-custom-code`. Multi-primitive glTF meshes split into deterministic `mesh/{m}/{p}` assets and identity child nodes (`node/{i}/{name}/prim/{p}`), failing closed (`PB_INVALID_GLTF_PRIMITIVE`) if `POSITION` is absent.
- **D4 — Backward-Compatible `atlantis.parity_trace/2` (amends ADR 0402 D2):** Adds `executionSource`, optional `importRecordSha256`, and independent per-tick 16-hex SHA-256 `tickDigests` alongside checkpoint `rollingDigest`; `ParityGateVerifier` stays v1-compatible unless `--strict`/`--import-record`/`--require-source` is requested.

## Consequences

- **Positive:** One explicit packaging contract for Win/Android; upgrade-safe Android extraction; relocated live `GameHost` parity; lossless multi-material glTF imports; safe Path A re-imports; zero C ABI/shader changes.
- **Trade-offs:** ~36 KB/trace for 1800 `tickDigests`; `k - 1` identity child nodes per multi-primitive mesh instance.

## Alternatives Considered

- *Implicit `gameplay/**` copy in `project_cli`:* rejected (breaks explicit manifest boundary, risks leaking authoring scratch files).
- *Vertex-merging multi-primitive meshes:* rejected (loses per-primitive materials and deterministic mesh GUIDs).
- *Breaking v1 trace schema:* rejected (breaks existing Path A fixtures/tools).
