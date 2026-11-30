# Spec 0161 — Import and Place a Textured Static glTF

- **Status:** Approved
- **Author:** Codex
- **Created:** 2026-11-30
- **Design baseline:** `4bc32672` on `main`, maintainer merge of [PR #484](https://github.com/slmao/Atlantis/pull/484)
- **Related Plan:** [Plan 0161](../plans/0161-textured-static-gltf-import.md)
- **Approval:** Maintainer jointly approved `56577d88` on 2026-11-30 in [PR #485](https://github.com/slmao/Atlantis/pull/485#issuecomment-7283829573)
- **Related ADR:** [ADR-0203](../adr/0203-managed-textured-gltf-producers.md) (Accepted)

## Summary

Register one opaque PBR storefront, including its image inputs, from the
trusted project inbox. After explicit activation, find the group and its
derived assets in Assets and add the whole storefront to a hand-authored
scene with its original hierarchy, local transforms and per-primitive
material bindings. A compatible geometry update can replace the published
group while keeping existing scene placements and material overrides.

## Motivation and scope

[0130](0130-static-gltf-group-instantiation.md) can already cook, publish
and add a group in one guarded authoring transaction. The managed importer
limits that path to untextured materials. Its general-purpose importer
already handles base color and normal textures for offline content.
`material_import.cpp` still reports metallic–roughness textures as dropped.
[0095](0095-texture-import-and-base-color-binding.md),
[0097](0097-linear-normal-map-import.md) and
[0098](0098-metallic-roughness-texture.md) provide the required PNG
encoding and material fields. The packed-map slot also checks authoritative
catalog provenance, so copying the old offline import behavior would leave
the packed slot without a supported producer.
[0139](0139-static-gltf-reimport.md) matches stable keys and preserves
placed references, with frozen evidence for a single glTF file.

The first slice covers static glTF 2.0, core opaque single-sided
metallic–roughness PBR and ordinary hand-authored destination scenes.
GLB, remote or embedded images, JPEG, DDS/KTX, extra UV sets in use,
texture transforms, nondefault normal strength, AO, emissive inputs and
material extensions are deferred. Animation, skins, morphs, cameras,
lights, exporter integration, batch import, in-place upgrade of legacy
registrations and automatic instance synchronization are future work.

## Requirements

### R1 — Import a bounded storefront

Use the existing opt-in profile and Assets glTF Register entry. A textured
group lives at `inbox/<name>/source.gltf`, with one embedded geometry buffer
or one ordinary relative `.bin` file in that directory, and the referenced
PNG files under its `textures/` directory. The project view can locate this
entry and hand it to the current Register or Resume action. A companion is
part of that group. Register refuses two glTF layouts for the same name.
The existing `inbox/<name>.gltf` branch continues to handle its established
inputs. A registered producer determines the layout used for Resume and
reimport.

Apply the 0130 static hierarchy, TRS, indexed triangle and geometry rules,
including at least two renderables and at most 63 emitted nodes. Require
the 0139 stable IDs on meshes, primitive slots and explicit materials from
the first registration. An export that lacks these IDs needs producer-side
preparation with stable IDs before entering this workflow. Admit at least
one supported texture binding. Apply the file and aggregate limits in
[ADR-0203](../adr/0203-managed-textured-gltf-producers.md#d1-one-admitted-source-closure).
Cook the exact private copy of the referenced inputs.

### R2 — Preserve each material binding

Map supported material factors and the following slots to the existing
opaque `PbrDirectLit` recipes. Use UV0 and one representable material
sampler per recipe. Accept default or repeat addressing on both axes,
default or linear magnification, and default, linear or trilinear
minification. Linear and trilinear minification use the same single
available mip. An unsupported used sampler is a refusal. Alpha mode is
Opaque, with base factor alpha 1 and the default cutoff. Accept omitted
or zero emissive factors. Refuse nonzero emissive factors, emissive or AO
maps, and double-sided materials.

| glTF input | Atlantis interpretation |
| --- | --- |
| Base color | Single-mip RGBA8 sRGB. Preserve RGB samples and multiply the existing linear material factor after sampling. An absent slot uses the existing white fallback for an explicit material. |
| Normal | Single-mip RGBA8 UNORM, tangent-space +Y and scale 1. Keep the green channel as authored. Use supplied tangents or the existing tangent generation and split. An absent slot leaves the ordinary surface normal path. |
| Metallic–roughness | Single-mip RGBA8 UNORM. Linear G multiplies roughness, linear B multiplies metallic, and R/A are unused. An absent slot keeps the scalar factors. |

Retain an unassigned primitive as unassigned. A declared slot with a
missing image, unsupported source, incompatible UV/sampler, or invalid
PNG refuses the entire import. Report material ID and label when present,
the glTF slot, available bundle-relative URI, and the actionable reason.
Structural problems without a material get their actual field or object
index. Surface this through the existing bounded job or review diagnostic
in Assets and Tasks. Escape and bound untrusted labels. An input that
cannot be compared gets a refusal instead of invented matches.
The glTF channel definitions follow the
[Khronos glTF 2.0 material specification](https://registry.khronos.org/glTF/specs/2.0/glTF-2.0.html#materials).

### R3 — Publish and place the complete group

Register the source, companions and their seal as one producer. Validate
the complete scene → mesh/material → texture closure. Named publication
becomes visible in Assets after explicit activation. Keep import and scene
editing as separate actions. The existing `assets.staticGroup` query and
**Add Group to Scene** retain their guards, root placement, per-primitive
bindings, one-step Undo/Redo and explicit Apply recovery. A refused Add
leaves zero nodes; a lost settlement does not repeat an add. Saving writes
ordinary references under the same scene format. A compatible named
generation and a fresh trusted Saved Scenes Build/Open both resolve them.

### R4 — Reimport compatible geometry and preserve placements

Start the 0139 review on the active group's Scene GUID. Match exact stable
mesh, primitive and material IDs, including the unassigned state. Allow
geometry changes, array reorder and additive parts, materials and images.
Preserve every existing key, primitive assignment, material recipe and
existing PNG identity and bytes. Show material/slot/URI for any blocking
map, recipe or image change. New parts become available for future
placement. Existing scene copies keep their node GUIDs, hierarchy, local
transforms and assigned material GUIDs, including scene-side overrides.
Reimport makes no authoring edits and sends no Apply.

Reuse the existing review, Cancel and one-use Confirm. Confirm compares the
entire reviewed closure with the current inbox and repeats the checks at the
durable boundary. Same-timestamp changes in the glTF, buffer or PNG are
stale. Before commit, a refusal or Cancel leaves the registered/published
version intact. Initial Register may have to Resume from a committed
bundle if publish alone fails. Reimport uses verified rollback only after
publication is ruled out. If an operation may have published, verify the
intended final directory before reporting success or preserve the repair
hold and last complete version. A corrected input takes an explicit
Register, Resume or fresh review according to the known settlement.

## Proposed design and architectural impact

[ADR-0203](../adr/0203-managed-textured-gltf-producers.md) records the new
producer envelope, role evidence and generation v11. Reuse the shared
import, group and reimport request shapes and status enums for Editor, CLI,
both SDKs and MCP. An existing client with those operations can use the
expanded host behavior and read its results. A host predating 0161 cannot
register the folder upload through the new layout or activate its
generation. Asset System and the existing cooker validate source
roles, the managed host owns freeze/publication, and the importer owns
glTF conversion. Renderer, RenderGraph, scene serialization and cooked
material/texture formats use their existing paths.

## Testing and verification

[Plan 0161](../plans/0161-textured-static-gltf-import.md#verification-checklist)
maps these requirements to source, output, shared client and recovery
checks. Windows 100% acceptance uses a multi-material storefront in a
disposable project, a saved scene and the same fixed view before and after
an explicitly activated geometry update. The acceptance includes a
missing-map refusal, source correction, and verified bindings after cold
Build/Open.
