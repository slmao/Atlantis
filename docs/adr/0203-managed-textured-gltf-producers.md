# ADR 0203 — Freeze Textured glTF as One Managed Producer

- **Status:** Accepted
- **Date:** 2026-11-30
- **Deciders:** Atlantis maintainers
- **Acceptance:** Maintainer accepted `56577d88` on 2026-11-30 in [PR #485](https://github.com/slmao/Atlantis/pull/485#issuecomment-7283829573).
- **Related Spec:** [Spec 0161](../specs/0161-textured-static-gltf-import.md)
- **Related decisions:** [ADR-0179](0179-static-gltf-group-projection-and-instantiation.md), [ADR-0187](0187-static-gltf-reimport-identity.md), [ADR-0157](0157-metallic-roughness-texture.md)

## Context

A glTF may describe a scene, several materials and separate file inputs.
Publishing each PNG as a standalone managed registration would split the
failure boundary and require reattaching references. The existing keyed
registration seals one glTF file. Its activation proof cannot account
for companions or for the texture role that the packed material slot
checks today. The importer and cooker already produce ordinary assets
with the required data and formats.

## Decision

### D1 One admitted source closure

Use the folder inbox layout in R1 as the explicit textured mode. Bind it
to the 0139 keyed producer mode and keep the existing Register name and
authority. Accept relative URI spelling in canonical lower ASCII
segments, with letters, digits, underscores, hyphens and ordinary dots
in filenames. Require the single external buffer at the bundle root
and image files under `textures/`. Paths have at most four segments and
160 encoded bytes. Reject empty or dot segments, case aliases, Windows
device names, escapes, percent encoding, URL schemes, backslashes,
drive/UNC paths and reparse points. Check the declared closure before
loading companions. Inbox files outside the closure are ignored.
Preserve the original glTF and its relative URI bytes.

Bound the JSON at 16 MiB, one decoded embedded or external geometry
buffer at 32 MiB, and declared images at 16 unique paths. Use the existing
8-bit RGB/RGBA PNG admission with each axis at most 2,048, at most
24 MiB encoded per PNG and 64 MiB encoded across PNGs. Bound aggregate
decoded images at 16 Mi pixels and the private source copy at 96 MiB,
including JSON and any external buffer. Check budgets before allocation,
including existing geometry limits and normal-map tangent expansion.
Follow ordinary-file checks, workspace exclusion and deadlines.
Refuse an unreferenced declared image or texture in this V1 input.
Deduplicate files by canonical path and role. Refuse use of one URI
across different roles in V1.

Store the whole unit under the existing `registered/managed_<name>`
directory. Introduce `atlantis_managed_gltf_registration_version: 2`
in its `catalog-source.txt` with the fixed identity
`stable_textured_keys_v1`, one canonical ordinary glTF entry, and a
counted list of canonical path, size and SHA-256 records sorted by path.
The inventory covers `source.gltf`, its external buffer when present
and the exact PNG closure. A sealed unit has exactly those ordinary
inputs and its envelope. The effective catalog-source remains v1.

### D2 Typed derived assets and cook authority

Preserve the 0139 root, scene, keyed meshes, keyed materials and
`fallback/white` derivations. Derive Texture GUIDs within the same root
from `texture-role/<role>/<uri>`. The role is the closed set
`base-color`, `normal` or `metallic-roughness`, and the URI is the
validated canonical path. Keep the same subkey in the cooked catalog
source ID. Stable artifact names use the producer and typed subkey.
Distinct producers keep distinct derived assets even for identical inputs.

Extend the shared Asset System catalog source-role check narrowly to
recognize the admitted managed glTF producer key and closed texture subkey
for a packed map. Preserve existing standalone role rules. In cook-manifest
mode, material steps obtain same-producer texture identity and role from
the admitted source inventory and checked preceding texture cook records.
Require a matching derived GUID, slot, source key, decoded format and
dependency-free texture output. A caller-supplied role flag or filename
carries no such authority. The Runtime and preview use the validated
catalog source role and existing RGBA8 and dependency checks. The importer,
cooker and host verify the exact slot-to-GUID edges. Reuse the current
generated material formats and PBR shaders.

### D3 Frozen build, activation and write recovery

Managed configure freezes the verified unit with its relative tree and
uses those copies for import, cook and Saved Scenes GUID checks. Include
all admitted companions and the seal in the producer input dependencies.
A cold build takes its own checked copy and checks the same IDs and
roles. The Runtime's 0139 projection and review use frozen sources.
The importer owns geometry conversion. Extend importer and projection
validation in parity, without a new Runtime dependency.

Use named generation v11 when at least one textured producer is
present. Extend `gltfSources` for each such producer with mode, root,
frozen unit path, exact envelope digest, full input inventory and the
relative path and hash of each produced artifact, sidecar and generated
source in the producer's closure.
Existing v10 producer entries retain their shape. Reconstruct the
textured closure and derived records from frozen evidence at activation.
Check producer inventory headers, the scene → mesh/material → texture
edges, recipes, exact input bytes and produced artifacts/sidecars.
Group query and Add validation consume the same verified snapshot.
Earlier generations remain readable on compatible profiles. Older
Runtime and configure readers refuse v11 and the v2 unit respectively.

Publish a complete private copy with the existing registration and
generation mechanism. Recheck the sealed copies and original inputs
before the first durable write. Resume uses the committed unit when
the inbox has changed. Reimport uses 0139's one-use review and 0116's
verified exchange. Bind the review to the full inventory and refuse a
changed input before Confirm or precommit. Revalidate frozen closures
and unrelated producer evidence in staging and on an uncertain publish
outcome. Roll back with verified old bytes and verified absence of
publication. Uncertainty retains the journal and write hold.

## Consequences

- An imported storefront has one registration and one rollback boundary.
  Scene instances continue to use ordinary material and mesh GUIDs.
- Derived textures keep their producer and role. V1 reimport retains
  existing PNG bytes and material recipes. A future replacement policy
  can account for other materials that reference the maps.
- The bounded folder and stable IDs are an export preparation contract.
  Use a current toolchain for projects containing these units.

## Alternatives considered

- **Independent PNG registrations.** This introduces multiple commits,
  separate GUID recovery and manual material mapping.
- **Put every image in JSON or GLB.** This adds a larger binary decoding
  input and excludes a typical folder export. The existing relative buffer
  and PNG paths need a smaller extension.
- **Derive roles from channel bytes or filenames.** Equal channel layouts
  serve different slots. The binding and frozen producer establish the role.
- **Allow changed recipes or existing map bytes on reimport.** Reusing
  their GUIDs could also change other materials that reference them.
  An additive closure delivers the placement and geometry update workflow
  without those replacement semantics.
