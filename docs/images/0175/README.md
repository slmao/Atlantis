# Bistro stages for the optional Deferred design

The reference captures are Unity HDRP DX11 NoDOF 02 (scooter) and 04 (bar).
Atlantis baselines were refreshed on `cbd57e05531f8e0ef4b4f8a539024bd3b572b1c7`
after PR #514 using the same published fixture and camera transforms. The
saved Forward RGB8 images match the corresponding #514 locked captures
exactly. Newly captured Vulkan backbuffers, converted from BGRA to RGB, also
match the fresh Runtime PNGs at every pixel. Both original Unity final
textures match their corresponding reference PNGs. These comparisons are
within each engine.

[Paired full frames](forward-baselines.jpg) · [Camera, assets, event bindings, exposure, image hashes and sample values](captures.json)

## Reproduction

| View | Atlantis probe conditions | Unity reference conditions |
| --- | --- | --- |
| 02 Scooter | 1920×1080, 26° vertical FOV, near/far 0.045/200 m, +2.1 EV compensation. Day environment and directional sun. The 59 authored point slots have intensity zero. Bloom, AO, TAA, SSGI, DoF, planar and optional looks disabled. | CSV 02 pose and lens, 1920×1080, DX11 NoDOF. Fixed exposure texture multiplier `0.000385802734` and EV100 `11.07681465`; stage evidence shows GTAO, SSGI and temporal AA. |
| 04 Bar | 1920×1080, 46° vertical FOV, near/far 0.05/100 m, +0.2 EV compensation. Directional fill and four existing positive capture fills retained. Bloom `0.065 / 1.86`, no day environment or selected local point shadow. Other optional effects disabled. | CSV 04 pose and lens, 1920×1080, DX11 NoDOF. Same captured fixed exposure multiplier and EV100 as 02. The frame has tiled deferred local lighting and clustered forward transparent consumers. |

The Atlantis Runtime PNGs are diagnostic captures at the registered matrices.
The Vulkan captures use the same cooked fixtures and effective pose at
1920×1080. The [receipt](captures.json) gives actual frame inputs in native units,
including light ranges, matrices, binary and catalog hashes. Camera alignment
starts from Unity's `Camera-Positions.csv` with the established Atlantis world
registration. Unity's pre-exposed HDR and Atlantis's scene-linear values use
separate scales and lighting/asset inputs. The Unity column identifies visual
reference features and stages; implementation parity is measured within Atlantis.

## Three-stage comparison

| Stage | Unity HDRP, observed | Atlantis Forward, observed | Future Atlantis Deferred, proposed |
| --- | --- | --- | --- |
| **Material and coverage** | GBuffer draws E2075 (02) and E3647 (04) bind `#22731` sRGB8 base/SSS record, `#22699` UNORM8 normal record, `#22738` UNORM8 material record, `#22744` R11G11B10 auxiliary lighting record and `#22750` UNORM8 shadow mask. HDRP packs material features in its own schema. | The typed material recipe and mesh binds supply base color, normal map, packed metallic/roughness, occlusion and emission in the same PBR mesh shader that lights the fragment. Opaque/Mask write main D32 with the existing alpha rule. The Forward point-light loops share the CPU light-cluster layout. The Forward main path produces HDR and D32, without a generic G-buffer. The optional SSGI records describe diffuse response and fallback. | Keep mesh derivative sampling, alpha and draw order. Write three half-float records with an exact class tag and actual main depth. Core materials store base/occlusion, shading normal/metal/roughness and emissive. An unrepresented built-in lobe keeps its Forward color in a passthrough record. Validate overlapping Mask and passthrough coverage, including depth ties. |
| **Linear HDR lighting and composition** | 02 deferred lighting includes E9227 and 04 includes E40928. Material and light lists feed opaque shading; 04 ForwardTransparent E43005 reads clustered lists. Observed GTAO and SSGI are separate stage inputs. The exact pre-grade HDR consumed by UberPost is `R11G11B10_FLOAT` at E11654 / E46315, already pre-exposed and downstream of temporal processing. | Same shadow producer(s), CPU mask and per-fragment range test feed forward direct light; the lit material adds environment diffuse SH, prefiltered/DFG specular when available, emissive and fog. Opaque E43562 / E24544 and post-Blend E47380 / E27082 write RGBA16F (02 `#3573`, 04 `#1342`). Main D32 is 02 `#3569` / 04 `#1338`. 04 Bloom is visible afterwards in the pre-output source `#1390`. | Resolve position from D32, shade supported winning surfaces with shared light equations, and keep sky and original passthrough radiance by class. Copy to the existing read-only-depth transparency continuation only if present. Compare material and scene-linear opaque/post-Blend results before grade with the same lighting. Support screen AO/SSGI and other gated features in separately validated slices. |
| **Final output** | UberPost E11654 / E46315 uses the existing LogC/ACES grading-and-tonemapping LUT. Final camera blits E11700 / E46361 resolve to sRGB8 views (`#23938` / `#23993`). | `output_transform` at E47395 / E27271 consumes RGBA16F before applying exposure, Reinhard and optional camera grading/LUT and presentation encoding. Its captured attachment is BGRA8 UNORM in both probes. | Rejoin before existing Bloom and `output_transform`, with the same camera state, SDR transfer and overlays. Compare exact Forward fallback, Deferred sampled parity, and separate differences from output grading. |

The three-stage Unity audit uses the actual capture bindings. The recorded
pre-exposure and compute UberPost SRV are also available in the existing
`D:/bistro-lut-study/*-original-replay.json` receipts. Resource names do not
establish active SSS or atmospheric contribution. The stage table uses their
proven formats and consumers without attributing image differences to mere
marker presence. The installed HDRP `Runtime/Material/Lit/Lit.hlsl` documents
its own GBuffer field packing.

## Forward pass ownership and sharing

| Existing Forward responsibility | Shared or path-specific in the design |
| --- | --- |
| Runtime camera/World extraction, visibility culling, material/texture realization, `DrawItem` list and existing CPU clustered point masks | Shared. A particular view's mode and G-buffer resources belong to Runtime. No material serialization or light-count conversion. |
| Main D32, depth-tested surface ownership, alpha cutoff, optional AO caster subset | Shared camera/depth conventions and alpha rules. Deferred requires authoritative sampleable main D32 and writes its material records alongside it. Existing AO's subset is not used to infer coverage. |
| Directional shadow and selected-point atlas generation; bias/filtering and slot association | Shared producer passes, geometry and policies. Shadow sampling happens in the deferred resolve for supported records and remains in the unchanged Forward shader for passthrough and Blend. |
| Surface decode, normal mapping, material occlusion, direct BRDF and finite range attenuation | Shared shader math and sampler limits; separated evaluation scheduling. Forward computes them in one mesh shader. Deferred material texture reads stay in mesh code and the light math moves to fullscreen resolve. |
| Indirect diffuse/specular, emission, fog, sky; AO/SSGI | Share SH/DFG/environment bindings and existing response terms, keep emissive separate in deferred records, share fog/sky semantics. v1 falls back for active screen AO/SSGI. Their authoritative depth, diffuse-only weighting and donor confidence need later stage validation. |
| Transparency, planar reflection, TAA/DoF, Bloom and output | Share the sorted depth-read-only Blend continuation, Bloom and output. v1 falls back with active planar, TAA or DoF. Their reflected-view donor or temporal/blur depth semantics are later admission decisions. |

[Renderer pass order](../../../src/renderer/src/renderer.cpp) · [Point association](../../../src/runtime/src/scene_extraction.cpp) · [PBR inputs and lighting](../../../shaders/pbr_ibl_normal_map/pbr_ibl_normal_map.slang) · [Current bounded MRT graph contract](../../adr/0214-forward-diffuse-indirect-composition.md)

## Material footprint and linear samples

Scene catalog metadata classifies 2,574 of 2,916 authored 02 mesh/material
bindings and 1,729 of 2,009 authored 04 bindings as standard `PbrDirectLit`
Opaque/Mask. The remaining 342/280 are `PbrDirectLit` Blend. They stay Forward.
These are bound scene nodes, without claims about visible pixels or eligible
overdraw. Other built-in material models need synthetic passthrough coverage to
exercise the architectural edge cases.

Examples from the saved Forward HDR at the registered sample coordinates:

| View and sample | Opaque mean linear Y | After Blend | At output transform input |
| --- | ---: | ---: | ---: |
| 02 · Scooter paint | 0.031982 | 0.031982 | 0.031982 |
| 02 · Shadowed paving | 0.009553 | 0.009553 | 0.009553 |
| 02 · Sunlit stone | 0.301486 | 0.301486 | 0.301486 |
| 02 · Menu face | 0.005036 | 0.005036 | 0.005036 |
| 04 · Red wall | 0.098759 | 0.098759 | 0.099832 |
| 04 · Wooden bar | 0.058168 | 0.058168 | 0.058168 |
| 04 · White plate | 1.405977 | 1.361907 | 1.361907 |
| 04 · Tile floor | 0.177206 | 0.177206 | 0.177206 |

04's wall changes only after the scene/Blend stage in these samples; the plate
already changes during Blend. Preserve the stage separation in the eventual
comparison. RGB/coordinate receipts, main D32 exports and named HDR
exports are available for the follow-up. Stage names and numbers for future
Deferred are acceptance targets only.

The fresh PNGs, exact scene text, raw HDR/D32 and uncompressed RGB exports are
under `D:/bistro-deferred-design/02` and `04`. Forward RDC paths are
`D:/bistro-deferred-design/02/rdc-retry/forward_frame2.rdc` and
`D:/bistro-deferred-design/04/rdc/forward_frame738.rdc`. The original 02 trigger
attempt did not write a capture. The retry produced the verified frame. The
Unity originals are the matching `.rdc` files under
`D:/BistroUnity/Logs/RenderDoc/Bistro-DX11-NoDOF`. This design stage makes no
runtime changes, runs no new formal performance gate, and draws no architecture
performance conclusion from cross-engine single frames.
