# ADR 0207 — A Depth Atlas for One Point Light

- **Status:** Accepted
- **Date:** 2026-12-03
- **Deciders:** Atlantis maintainers
- **Acceptance:** Design merged in [PR #492](https://github.com/slmao/Atlantis/pull/492). The maintainer authorized implementation on 2026-12-03.
- **Related Spec:** [Spec 0164](../specs/0164-single-point-light-shadows.md)

## Context

[ADR-0072](0072-directional-shadow-map-resource-pass-and-pbr-integration.md) established a sampled D32 2D depth image and a RenderGraph depth producer. Its scope covers directional shadows. The current backend can open the image as a depth attachment and sample it as a 2D texture. Its depth rendering begins with a full-size viewport and scissor. The RHI exposes a scoped scissor command, but no viewport rectangle setter. The renderer records through one RenderGraph; Runtime owns resources and submits. Point extraction and clustered indexing already have a deterministic 64-light bound. Only the selected term needs a visibility sample.

## Decision

### Depth producer and culling

Use the existing `ShadowMap` image, format validation, depth attachment and sampled binding for one fixed 1536×1024 atlas. Add a render-scope viewport rectangle setter to RHI with Vulkan implementation and validation analogous to the existing scissor operation. A begin-rendering call continues to reset both states. Runtime supplies the atlas and sampler as an optional per-frame view. One additional RenderGraph pass clears the full atlas to depth 1, renders the six perspective faces into disjoint rectangles with matching scissors, and declares a sampled dependency into the existing scene draw. The current directional pass and descriptor are independent.

Use a dedicated position-only depth shader with an object-to-face-clip matrix in a 64-byte push constant. This avoids changing the directional depth pipeline and avoids rebinding or updating one in-flight descriptor set per face. Use a fixed documented face order, consistent Y orientation and the engine's existing Vulkan [0, 1] depth convention. The projection covers the current light range. A positive near plane is bounded relative to the range. A nonrepresentable range disables the optional pass for that frame.

Gather opaque casters from scene geometry independent of camera frustum, using the same chosen settled scene and visibility interpretation for the normal viewport and captures. Compute local bounds once alongside the mesh's existing bounds centre and transform them conservatively. Reject geometry outside the light range or a face frustum where proved safe. Unknown bounds stay eligible. No cache stores a shadow across frames. A moving light or caster updates the same frame snapshot. Masked and blended casters are excluded locally. A caster crossing a tile boundary can be submitted to both faces.

### Receiver and lifetime

Use the existing light-uniform padding at byte 136 for a zero-or-slot-plus-one index, retaining all current offsets, block size and the 64 light slots. Choose the same dominant-axis face and depth convention in the receiver, including deterministic tie breaking. The 512×512 tiles include two guard texels per edge with an expanded face frustum. Use up to four nearest taps confined to the selected tile and an initial fixed world-space receiver bias bounded to 2–10 mm, increasing with obliquity. Verify depth math, offsets, guard and seams in unit and GPU tests. Fragments outside the selected range use existing point lighting behavior.

Use an additional fixed atlas sampler binding in enabled variants of the existing point-lit receiver shader families. Share the visibility calculation and apply it only to the selected direct-light term, including lit material diagnostic variants that preserve point lighting. Shader reflection and the renderer's actual binds must agree. Use original shaders, layouts and draw path when the mark is absent or ineffective. Realize optional enabled variants within the existing material/scene lifetime, avoiding extra asset loads. Retire atlas and variants with existing GPU completion and generation handling when the scene mark is removed. A temporarily ineffective live light can retain the marked scene's resources while doing no local rendering.

Only receivers whose conservative world bounds intersect the light sphere need a shadow-aware pipeline. Each affected material has its own viewport descriptor set, even when two materials use the same shader. This keeps descriptor updates valid during command recording and confines demand to the existing pool budget.

The optional atlas and pipelines obey Runtime ownership and current command-list settlement. An isolated capture uses its own scratch atlas, reuses it sequentially for the pair, and never mutates viewport resources or descriptor state. Spec 0149 varies only the directional producer. Feature fallback keeps the point contribution and authored choice. Check actual target format, image and framebuffer capabilities through the existing Vulkan backend boundary. Vulkan dimension minima alone do not establish format or performance support. [Khronos Vulkan limits](https://docs.vulkan.org/spec/latest/chapters/limits.html).

## Consequences

### Positive

One image, pass and sampler binding suffice. The producer shares existing graph transitions and resource classes, and its lifetime is bounded by the existing Runtime and capture completion rules. Legacy and off paths avoid local pass, descriptor and shader work.

### Negative / Trade-offs

The RHI viewport command and shader-binding variants need review across backends and test doubles. Raster work can multiply near a point light. Conservative culling limits that effect, so measured caster counts and cost matter. The fixed resolution and filtering can show edge aliasing or visible bias, especially on thin furniture at long range. The atlas does not simulate the penumbra of an area emitter or transmitted light through wine glasses and windows.

## Alternatives considered

Six independent 2D depth images would avoid a viewport setter but expand pass, allocation and sampler binding counts and make receiver indexing more expensive to support consistently. A cube-compatible image or array would require face views and layered resource and binding changes unavailable on this RHI path. Hardware ray tracing would add a device capability, acceleration structure and workload beyond the Phase 1 slice. A mesh-space contact decal cannot reproduce motion or the point-to-receiver visibility term.
