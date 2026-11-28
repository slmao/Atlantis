# Plan 0153 — Metallic and Environment Reflection Diagnostics V1

- **Status:** Approved
- **Author:** Codex
- **Spec:** [Spec 0153](../specs/0153-metal-environment-diagnostics.md)
- **Related ADR:** [ADR-0199](../adr/0199-isolated-environment-specular-diagnostic.md) (Accepted)
- **Joint Human Review:** [Maintainer joint approval of a38a3a26](https://github.com/slmao/Atlantis/pull/469#issuecomment-7240001806) on 2026-11-28 approves J1–J4, ADR-0199 and authorizes S2–S4 after maintainer merge `098623cf`.

## Objective

Prove the metallic input of one opaque draw and compare normal shading
with precisely its environment specular removed at one saved observation.

## Milestones and dependencies

1. **S1 — Joint review.** Resolve J1–J4 and ADR-0199. Start implementation
   from current `main` after joint approval and maintainer merge.
2. **S2 — Shared service and isolated capture.** Reuse the 0138 binding,
   0147/0148/0151 capture services, 0150 effective environment and 0152
   handle-owned output publication. Add the exact request and client
   codecs. Freeze the capture basis, build the target-only IBL variant and
   metallic draw, and add targeted shader/capture checks.
3. **S3 — Editor.** Add the comparison action and three labeled views.
   Reuse the located material, bookmark and read-only stale-reply checks.
   Display the active environment, realized metallic inputs and scope.
4. **S4 — Verification and PR.** Complete the Windows, compatibility,
   Vulkan and applicable gates below. Record the candidate, raw outputs
   and evidence links in the reviewable implementation PR.

## Expected files and module scope

| Files and modules | Work |
| --- | --- |
| `src/connection/include/atlantis/connection/runtime_control.h`, `src/remote/`, `src/cli/`, `src/csharp/`, `src/mcp/`, `docs/architecture/remote_protocol.md` | Additive closed operation and capability across shared clients. |
| `src/runtime/main.cpp`, `src/runtime/src/{frame_capture,material_realization,runtime_control_host,scene_extraction}.cpp` and matching Runtime headers | Correlate authoring and environment, keep one draw identity, assemble the substituted offscreen draw and retire resources. |
| `shaders/pbr_ibl/`, `shaders/pbr_ibl_normal_map/`, diagnostic Slang, root, shader and Runtime CMake wiring and `src/tools/shader_compiler/compile_and_validate.cpp` if needed | Build the Windows capture-only variants and narrow reflection checks. Reuse the production expressions and preserve normal pipeline contracts. The existing Renderer and RHI capture APIs are sufficient. |
| `src/editor_app/Atlantis.Editor/{MainWindow,EditorSession,MaterialDiagnosticWindow,ViewBookmarkWindow}.cs` and existing Editor tests | Bind the comparison to the current reviewed slot and bookmark. Show output meanings, environment state and stale/failure guidance. |
| Existing Runtime/Renderer, shader/image, Remote, CLI, SDK and MCP tests and existing registration | Exercise pinning, compatibility, numeric output, isolation and failure. Use disposable fixture scenes and cooked environment inputs. |

## Joint review decisions

| Item | Recommendation |
| --- | --- |
| **J1 — Target and admission** | One uniquely located opaque base PBR slot. Include existing DirectLit/IBL variants and report the settled no-environment case explicitly. |
| **J2 — Display** | Three views with a linear B-times-factor metallic image and a shaded pair that suppresses only the located draw's environment specular. Keep sky, direct highlights and diffuse in the control. |
| **J3 — Contract and isolation** | Accept the additive capture, capture-local draw substitution and existing ownership bounds in ADR-0199. Preserve other outputs, clients and scene state. |
| **J4 — Acceptance and authorization** | Approve the Windows 100% numeric, component-isolation and Bistro checks plus applicable gates. One joint sign-off may authorize S2–S4, in-scope fixes, verification and a reviewable PR after maintainer merge. |

## Verification checklist

- [ ] **R1/R2 — Windows 100% numeric control.** Use a small editable scene
  and fixed 960 × 540 bookmark. Start with known inputs and at least 32
  interior covered pixels per sample. A constant linear B byte of 128 at
  factor 0.5 yields gray 64. With B fixed, change only factor to 1 and
  expect 128. With factor fixed at 0.5, independently change B to 0 and
  255 and expect 0 and 128. Allow one byte of quantization error. Keep
  other channels fixed and test G-only variation independently. Verify the
  unbound factor-only and default 1.0 paths, that Alpha 255 distinguishes
  covered zero, and that absent or invalid asset evidence is refused when
  the recipe requires a map. Exercise the realized normal-map, packed and
  AO variant combinations in focused tests.
- [ ] **R2 — Isolated contribution.** In the Windows controlled fixture
  keep geometry, material, bookmark, direct lights and camera appearance
  fixed for an environment A/B change. Start with IBL enabled so the change
  can use the existing 0150 Apply path. Set fog and Bloom off for strict
  pixel controls and use fixed exposure. The metallic PNG stays
  byte-identical. In each pair the sky, unrelated regions and a second
  draw sharing the same material remain pixel-identical. Choose a target
  patch with measurable specular IBL whose ordinary image changes in the
  expected direction and retains a measurable direct highlight and
  diffuse illumination in the control. Use a focused RenderGraph fixture
  with known SH, DFG and cubemap inputs to verify the sum before output
  mapping. With identical SH/DFG and changing only the specular sample,
  the ordinary target changes and the control does not. With specular
  samples zero, both frames agree and still respond to direct light
  and diffuse SH in separate trials. Verify AO affects the retained
  diffuse term and a no-environment starting profile returns equal
  shaded PNGs with the explicit state. Exercise Bloom on separately and
  compare unchanged effect settings rather than off-target pixels.
- [ ] **R1/R2 — Windows 100% Bistro.** Use a disposable editable copy
  with an explicitly selected 0150 environment, such as Studio. The
  stock Bistro entry starts without IBL. Save the environment choice in
  the disposable copy and use Saved Scenes Build/Open so its new Runtime
  starts with IBL, then settle its authoring projection. The existing
  live Apply path does not switch from off to on. Start with the verified import
  candidate `paris_bistroexteriorspotlight_9 / Merged / subset_3`
  (entity `64f921ab-53e3-8c07-bcef-49576a5804ea`,
  material `ebeb7a2b-392c-8f95-a3c6-183cbd491f44`, source material 132).
  Its existing cooked recipe is opaque, normal-mapped, factor
  `0.5770918` and unbound packed map, predicting gray about 147. Verify
  actual pick, binding and effective IBL state at an unobstructed saved
  angle before collecting images. If the candidate cannot be uniquely
  located, retain the refusal and use another confirmed opaque metallic
  binding from the fixture. Record the three raw PNGs, native screenshot,
  actual slot, material and environment identifiers, factor, map,
  sampled region, projection, matrices and camera appearance. Verify
  equivalent extent, matrices and metallic pixels after ordinary
  navigation and return. Describe visible contribution without assigning
  all reflected appearance to IBL.
- [ ] **R1/R3 — Staleness, isolation and client compatibility.** Exercise
  the new exact contract in native and C# SDKs, CLI and MCP, absent and
  invalid capability on old hosts, and existing capture methods on the
  new host. Cover unsupported/ambiguous targets, changed documents,
  bindings/bookmarks, failed or pending Apply, new environments and
  stale or late replies against Worker state. Prove document, assets,
  active camera, drafts and history stay unchanged. Compare ordinary
  PNGs from an independent second client before and after the operation
  in the same state. Verify preflight, overlapping requests, failed
  descriptor allocation, failed GPU wait and conflicting output path.
  Check no partial success or overwrite, safe resource retirement and
  explicit check-before-retry guidance after a lost receipt.
- [ ] **R3 — Gates.** Run affected builds and tests, Vulkan validation,
  affected headless/image checks and existing PBR/Bistro goldens. Run
  Android build/packaging when shared shader or native inputs affect it.
  Check performance applicability and run the selected original protocol
  if applicable. Preserve verdicts and document input equivalence for
  any evidence reuse.

## Rollback and completion

Revert the new capability, capture-only artifacts, shared surface and
Editor action together. Existing clients and scene formats remain usable.
A reviewable implementation PR requires the applicable checks and retained
artifacts above. Final merge is by a maintainer.
