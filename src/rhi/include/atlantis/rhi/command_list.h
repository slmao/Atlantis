#pragma once

#include <atlantis/assert.h>
#include <cstddef>
#include <cstdint>
#include <span>
#include <string_view>

#include <atlantis/assert.h>
#include <atlantis/rhi/buffer.h>
#include <atlantis/rhi/compute_pipeline.h>
#include <atlantis/rhi/hdr_color_target.h>
#include <atlantis/rhi/pipeline.h>
#include <atlantis/rhi/render_target.h>
#include <atlantis/rhi/sampled_texture.h>
#include <atlantis/rhi/sampler.h>
#include <atlantis/rhi/shadow_map.h>
#include <atlantis/rhi/texture.h>
#include <atlantis/rhi/types.h>

namespace atlantis::rhi {

// A sequence of recorded GPU commands (ADR-0020). Recording is only ever
// performed from inside a RenderGraph pass execution callback
// (render_graph::execute()) -- not enforced by this type itself (see
// ADR-0020's own note on this), enforced by inspection/review, matching
// this codebase's existing "no direct vkCmd* outside Vulkan Backend's
// CommandList implementation" convention. The two exceptions are
// beginRendering()/endRendering() (Spec 0007/ADR-0026), which are called
// only by render_graph::execute() itself, never by a pass callback.
// Caller-owned only while being recorded into; ownership transfers to
// Device at submit() -- a caller never destroys a CommandList it has
// submitted. Not copyable, not thread-safe.
class CommandList {
 public:
  // An isolated recording with an undeclared or changed binding cannot submit.
  [[nodiscard]] virtual bool recordingValid() const noexcept { return true; }
  virtual ~CommandList() = default;

  virtual void transitionResource(RenderTarget& target, ResourceState before, ResourceState after) = 0;
  virtual void clearColor(RenderTarget& target, ClearColorValue color) = 0;

  // Spec 0007 / ADR-0020's own anticipated low-cost future change: widens
  // transitionResource() to a depth Texture, via an overload rather than a
  // widened RenderTarget parameter -- keeps Spec 0006's RenderTarget
  // overload's own existing surface untouched. Used by
  // render_graph::execute() for the depth attachment's single
  // Undefined -> DepthAttachmentReadWrite transition (Section 7).
  virtual void transitionResource(Texture& target, ResourceState before, ResourceState after) = 0;

  // Spec 0007 / ADR-0024 / ADR-0026: attachment scoping via Vulkan
  // dynamic rendering, called only by render_graph::execute() -- never by
  // a pass execution callback. depth may be nullptr (no depth attachment
  // for this scope) -- this round's own draw pass always supplies one,
  // but the type itself does not forbid omitting it. Precondition,
  // caller-enforced by execute()'s own algorithm, not re-checked here:
  // both attachments must already be in their declared ResourceState
  // (via transitionResource()) before this is called.
  virtual void beginRendering(RenderTarget& color, Texture* depth, ClearColorValue colorClear, float depthClear) = 0;

  // Plan 0066 P3 (ADR-0133 D1): the same scope, with a load choice per
  // attachment; a clear value is ignored for an attachment that loads (and
  // depthLoad when depth is nullptr). Loading requires the attachment's
  // earlier writes to be made visible first -- render_graph::execute()
  // records that barrier (ADR-0133 D3). Not pure, so an implementation
  // that cannot load stays valid: by default both-Clear forwards to the
  // four-parameter call above, and any Load is a programmer error. The
  // Vulkan Backend overrides it.
  virtual void beginRendering(RenderTarget& color, Texture* depth, ClearColorValue colorClear, float depthClear,
                              AttachmentLoad colorLoad, AttachmentLoad depthLoad);
  virtual void endRendering() = 0;

  // Binds the pipeline subsequent draw calls use, until the next
  // bindPipeline() or the end of the current attachment scope.
  virtual void bindPipeline(Pipeline& pipeline) = 0;

  // buffer must have been created with BufferPurpose::Vertex/Index
  // respectively -- a mismatched purpose is a programmer error
  // (ATLANTIS_CHECK), not a silently accepted call.
  virtual void bindVertexBuffer(Buffer& buffer) = 0;
  virtual void bindIndexBuffer(Buffer& buffer) = 0;

  // buffer must have been created with BufferPurpose::Uniform.
  virtual void bindUniformBuffer(Buffer& buffer) = 0;

  // Records the per-draw-item object-to-world transform as a Vulkan push
  // constant (ADR-0025) -- not a second uniform buffer; see that ADR's
  // Decision for the correctness argument (a shared uniform buffer,
  // overwritten once per draw item during recording, would corrupt every
  // earlier draw item's transform by the time the GPU actually executes
  // any of them). sizeBytes must not exceed the bound Pipeline's
  // pushConstantSizeBytes.
  virtual void pushConstant(const void* data, std::size_t sizeBytes) = 0;

  // Records one indexed draw call against whatever pipeline/vertex/index/
  // binding state is currently bound.
  virtual void drawIndexed(std::uint32_t indexCount) = 0;

  // Spec 0010/ADR-0040: copies source's full, tightly-packed color image
  // into destination; destination must have been created with
  // BufferPurpose::Readback and be sized to match -- a mismatch is a
  // caller precondition violation, not checked here. Recording remains
  // legal only from inside a RenderGraph pass execution callback
  // (ADR-0020), the same, unenforced-by-the-type-system convention every
  // other CommandList method above already follows.
  virtual void copyRenderTargetToBuffer(RenderTarget& source, Buffer& destination) = 0;

  // Spec 0016/ADR-0056: a third transitionResource() overload, alongside
  // the RenderTarget/depth-Texture ones above -- same shape, new target
  // type.
  virtual void transitionResource(SampledTexture& target, ResourceState before, ResourceState after) = 0;

  // source must have been created with BufferPurpose::Staging.
  // destination must be in ResourceState::Undefined or
  // ResourceState::TransferDestination when this is recorded -- caller
  // precondition (ATLANTIS_CHECK), not checked here, matching every
  // other CommandList method's existing discipline. Tightly packed,
  // row-major, no padding -- matching copyRenderTargetToBuffer()'s own
  // bufferRowLength = 0 convention (ADR-0040).
  virtual void copyBufferToTexture(Buffer& source, SampledTexture& destination) = 0;
  virtual void copyBufferToTexture(Buffer& source, SampledTexture& destination,
                                   std::span<const SampledTextureUploadRegion> regions) = 0;

  // texture must be in ResourceState::ShaderRead when this is recorded
  // -- caller precondition, matching bindUniformBuffer()'s own
  // BufferPurpose precondition. Binds a combined image sampler at set
  // 0 at the explicit binding, fragment stage. The binding must fall
  // inside the currently bound Pipeline's declared contiguous sampled-
  // texture range (Spec 0025/P2).
  //
  // const&, unlike transitionResource(SampledTexture&, ...)/
  // copyBufferToTexture() above -- this call only reads the bound
  // texture/sampler's already-const-qualified accessors (VkImageView/
  // VkSampler) to populate a descriptor write; it does not transition or
  // otherwise mutate either resource. const is also what Material's own
  // borrowed sampledTexture()/sampler() accessors return (Spec 0016/D3),
  // so this is the only signature Renderer's own
  // cmd.bindTexture(binding, *item.material->sampledTexture(), ...) call can pass
  // without an unsafe const_cast.
  virtual void bindTexture(std::uint32_t binding, const SampledTexture& texture, const Sampler& sampler) = 0;

  // Plan 0024 Milestone 2 (ADR-0068 D-1/D-3): a fourth
  // transitionResource() overload, alongside the RenderTarget/depth-
  // Texture/SampledTexture ones above -- same shape, new target type.
  // Used by render_graph::execute() for the HdrColorTarget's own
  // Undefined -> ColorAttachmentOutput (geometry pass) ->
  // ShaderRead (output-transform pass) sequence.
  virtual void transitionResource(HdrColorTarget& target, ResourceState before, ResourceState after) = 0;

  // A second beginRendering() overload -- true C++ overloading, same
  // name, distinct parameter type, no new method name -- used only for
  // the geometry pass writing into an HdrColorTarget instead of a
  // RenderTarget. endRendering() itself needs no overload; it already
  // takes no parameters. Called only by render_graph::execute(), same
  // convention as the RenderTarget overload above.
  virtual void beginRendering(HdrColorTarget& color, Texture* depth, ClearColorValue colorClear,
                               float depthClear) = 0;
  // Spec 0330 / ADR 0364: optional color-load variant for in-place HDR blending passes.
  virtual void beginRendering(HdrColorTarget& color, Texture* depth, ClearColorValue colorClear,
                               float depthClear, AttachmentLoad colorLoad);

  // A second bindTexture() overload, used only by the output-transform
  // pass to sample the HdrColorTarget -- same precondition as the
  // SampledTexture overload above (texture must be in
  // ResourceState::ShaderRead when this is recorded).
  virtual void bindTexture(std::uint32_t binding, const HdrColorTarget& texture, const Sampler& sampler) = 0;
  // ADR-0213: a sampled depth texture and a later HDR scope with read-only depth.
  virtual void bindDepthTexture(std::uint32_t, const Texture&, const Sampler&) {
    ATLANTIS_CHECK_MSG(false, "sampled depth is unsupported by this command list");
  }
  // Clear and store three distinct, same-extent RGBA16F color images and
  // writable D32. Locations 1 and 2 clear to literal zero (ADR-0220).
  virtual void beginThreeColorRendering(HdrColorTarget&, HdrColorTarget&, HdrColorTarget&,
                                        Texture&, ClearColorValue, float) {
    ATLANTIS_CHECK_MSG(false, "three HDR attachments are unsupported by this command list");
  }
  // Spec 0346 / ADR 0380: depthless 3-MRT RGBA16F scope (clears all three attachments to colorClear).
  virtual void beginThreeColorRendering(HdrColorTarget&, HdrColorTarget&, HdrColorTarget&, ClearColorValue) {
    ATLANTIS_CHECK_MSG(false, "depthless three HDR attachments are unsupported by this command list");
  }

  // Compatibility entry for SSGI callers (ADR-0214).
  virtual void beginDiffuseGiRendering(HdrColorTarget& color, HdrColorTarget& response, HdrColorTarget& fallback,
                                       Texture& depth, ClearColorValue colorClear, float depthClear) {
    beginThreeColorRendering(color, response, fallback, depth, colorClear, depthClear);
  }

  virtual void beginRenderingReadOnlyDepth(HdrColorTarget&, Texture&, ClearColorValue) {
    ATLANTIS_CHECK_MSG(false, "read-only depth is unsupported by this command list");
  }
  virtual void beginRenderingReadOnlyDepth(HdrColorTarget& color, Texture& depth, ClearColorValue colorClear,
                                           AttachmentLoad colorLoad);

  // Plan 0027 Milestone 2 (ADR-0072 D-4): a fifth transitionResource()
  // overload, alongside RenderTarget/depth-Texture/SampledTexture/
  // HdrColorTarget above -- same shape, new target type. Used by
  // render_graph::execute() for the ShadowMap's own Undefined ->
  // DepthAttachmentReadWrite (shadow-casting pass) -> ShaderRead (main
  // draw pass) sequence.
  virtual void transitionResource(ShadowMap& target, ResourceState before, ResourceState after) = 0;

  // A third beginRendering() overload -- a genuinely depth-only scope,
  // unlike the two above (both always attach a color image): no color
  // parameter at all, matching the shadow-casting Pipeline's own
  // hasColorAttachment == false shape (ADR-0072 D-2/D-3). Called only by
  // render_graph::execute(), same convention as the other overloads.
  virtual void beginRendering(ShadowMap& depth, float depthClear) = 0;

  // A third bindTexture() overload, used only by the main draw pass to
  // sample the ShadowMap while shading PbrDirectLit/pbr_ibl surfaces --
  // same precondition as the SampledTexture/HdrColorTarget overloads
  // above (the ShadowMap must be in ResourceState::ShaderRead when this
  // is recorded).
  virtual void bindTexture(std::uint32_t binding, const ShadowMap& texture, const Sampler& sampler) = 0;

  // Plan 0056 P4 (ADR-0108 D3): a fourth bindTexture() overload, sampling a
  // RenderTarget vended by an OffscreenTarget created with
  // OffscreenTargetCreateParams::sampled -- any other RenderTarget is a
  // programmer error (ATLANTIS_CHECK). Same precondition as the overloads
  // above: the target must be in ResourceState::ShaderRead when this is
  // recorded. The descriptor is written on every call (it is bound once per
  // pass, like the HdrColorTarget overload).
  virtual void bindTexture(std::uint32_t binding, const RenderTarget& sampledTarget, const Sampler& sampler) = 0;

  // Plan 0056 P4 (ADR-0108 D3 "scissored triangles", J2): restricts the
  // draws that follow, until the next setScissor() or the end of the current
  // attachment scope, to `rect`, clamped to the scope's render area.
  // beginRendering() resets the scissor to the whole render area, as before.
  virtual void setScissor(Rect2D rect) = 0;

  // Set a nonempty viewport inside the current rendering area. The next
  // beginRendering() resets it to the full attachment extent.
  virtual void setViewport(Rect2D rect) = 0;

  // Plan 0056 P4 (J2): one indexed draw of indexCount indices starting at
  // firstIndex in the bound index buffer, each index added to vertexOffset
  // before it addresses the bound vertex buffer. drawIndexed(indexCount) above
  // is drawIndexed(indexCount, 0, 0).
  virtual void drawIndexed(std::uint32_t indexCount, std::uint32_t firstIndex, std::int32_t vertexOffset) = 0;

  // Spec 0247 / ADR 0288 D2: binds a BufferPurpose::Vertex per-instance stream at binding 1.
  virtual void bindInstanceBuffer(Buffer& buffer) {
    static_cast<void>(buffer);
    ATLANTIS_CHECK_MSG(false, "bindInstanceBuffer() is unsupported by this command list");
  }

  // Spec 0251 / ADR 0291 D1: binds a BufferPurpose::Vertex secondary per-vertex stream at binding 2.
  virtual void bindSecondaryVertexBuffer(Buffer& buffer) {
    static_cast<void>(buffer);
    ATLANTIS_CHECK_MSG(false, "bindSecondaryVertexBuffer() is unsupported by this command list");
  }

  // Spec 0251 / ADR 0291 D2: binds a BufferPurpose::Storage read-only vertex-stage buffer at set 0, binding 9.
  virtual void bindStorageBuffer(Buffer& buffer) {
    static_cast<void>(buffer);
    ATLANTIS_CHECK_MSG(false, "bindStorageBuffer() is unsupported by this command list");
  }

  // Spec 0256 / ADR 0294: buffer barriers, transfers, fragment RO SSBOs, and compute dispatch.
  virtual void transitionResource(Buffer& target, ResourceState before, ResourceState after) {
    static_cast<void>(target);
    static_cast<void>(before);
    static_cast<void>(after);
    ATLANTIS_CHECK_MSG(false, "transitionResource(Buffer&) is unsupported by this command list");
  }
  virtual void copyBuffer(Buffer& source, Buffer& destination, std::size_t sizeBytes, std::size_t sourceOffset = 0,
                          std::size_t destinationOffset = 0) {
    static_cast<void>(source);
    static_cast<void>(destination);
    static_cast<void>(sizeBytes);
    static_cast<void>(sourceOffset);
    static_cast<void>(destinationOffset);
    ATLANTIS_CHECK_MSG(false, "copyBuffer() is unsupported by this command list");
  }
  virtual void fillBuffer(Buffer& destination, std::size_t offsetBytes, std::size_t sizeBytes, std::uint32_t value) {
    static_cast<void>(destination);
    static_cast<void>(offsetBytes);
    static_cast<void>(sizeBytes);
    static_cast<void>(value);
    ATLANTIS_CHECK_MSG(false, "fillBuffer() is unsupported by this command list");
  }
  virtual void bindFragmentStorageBuffer(std::uint32_t binding, Buffer& buffer) {
    static_cast<void>(binding);
    static_cast<void>(buffer);
    ATLANTIS_CHECK_MSG(false, "bindFragmentStorageBuffer() is unsupported by this command list");
  }
  virtual void bindComputePipeline(ComputePipeline& pipeline) {
    static_cast<void>(pipeline);
    ATLANTIS_CHECK_MSG(false, "bindComputePipeline() is unsupported by this command list");
  }
  virtual void bindComputeUniformBuffer(std::uint32_t binding, Buffer& buffer) {
    static_cast<void>(binding);
    static_cast<void>(buffer);
    ATLANTIS_CHECK_MSG(false, "bindComputeUniformBuffer() is unsupported by this command list");
  }
  virtual void bindComputeStorageBuffer(std::uint32_t binding, Buffer& buffer) {
    static_cast<void>(binding);
    static_cast<void>(buffer);
    ATLANTIS_CHECK_MSG(false, "bindComputeStorageBuffer() is unsupported by this command list");
  }
  virtual void bindComputeTexture(std::uint32_t binding, const SampledTexture& texture, const Sampler& sampler) {
    static_cast<void>(binding);
    static_cast<void>(texture);
    static_cast<void>(sampler);
    ATLANTIS_CHECK_MSG(false, "bindComputeTexture(SampledTexture) is unsupported by this command list");
  }
  virtual void bindComputeTexture(std::uint32_t binding, const HdrColorTarget& texture, const Sampler& sampler) {
    static_cast<void>(binding);
    static_cast<void>(texture);
    static_cast<void>(sampler);
    ATLANTIS_CHECK_MSG(false, "bindComputeTexture(HdrColorTarget) is unsupported by this command list");
  }
  virtual void bindComputeTexture(std::uint32_t binding, const ShadowMap& texture, const Sampler& sampler) {
    static_cast<void>(binding);
    static_cast<void>(texture);
    static_cast<void>(sampler);
    ATLANTIS_CHECK_MSG(false, "bindComputeTexture(ShadowMap) is unsupported by this command list");
  }
  virtual void bindComputeDepthTexture(std::uint32_t binding, const Texture& texture, const Sampler& sampler) {
    static_cast<void>(binding);
    static_cast<void>(texture);
    static_cast<void>(sampler);
    ATLANTIS_CHECK_MSG(false, "bindComputeDepthTexture() is unsupported by this command list");
  }
  virtual void pushComputeConstant(const void* data, std::size_t sizeBytes) {
    static_cast<void>(data);
    static_cast<void>(sizeBytes);
    ATLANTIS_CHECK_MSG(false, "pushComputeConstant() is unsupported by this command list");
  }
  virtual void dispatch(std::uint32_t groupCountX, std::uint32_t groupCountY, std::uint32_t groupCountZ) {
    static_cast<void>(groupCountX);
    static_cast<void>(groupCountY);
    static_cast<void>(groupCountZ);
    ATLANTIS_CHECK_MSG(false, "dispatch() is unsupported by this command list");
  }

  // Spec 0247 / ADR 0288 D2: indexed instanced draw starting at firstInstance.
  virtual void drawIndexedInstanced(std::uint32_t indexCount, std::uint32_t instanceCount, std::uint32_t firstIndex,
                                    std::int32_t vertexOffset, std::uint32_t firstInstance) {
    if (instanceCount == 1 && firstInstance == 0) {
      drawIndexed(indexCount, firstIndex, vertexOffset);
      return;
    }
    ATLANTIS_CHECK_MSG(false, "drawIndexedInstanced() is unsupported by this command list");
  }

  // Spec 0292 / ADR 0329 D1: GPU-driven indexed indirect draw reading a 20-byte DrawIndexedIndirect command at offsetBytes.
  virtual void drawIndexedIndirect(Buffer& indirectBuffer, std::size_t offsetBytes) {
    static_cast<void>(indirectBuffer);
    static_cast<void>(offsetBytes);
    ATLANTIS_CHECK_MSG(false, "drawIndexedIndirect() is unsupported by this command list");
  }

  // Spec 0059 / ADR-0115 D1: a named, nestable region of this command list --
  // a debug label for RenderDoc and, in a profiling build, a GPU timestamp pair.
  // Must balance. Legal inside and outside an attachment scope. Non-pure with
  // empty bodies, so an implementation with no debugging support (and the test
  // fakes written before this existed) needs nothing; the set of virtuals does
  // not depend on any build option. `name` need only live for the call.
  virtual void beginRegion(std::string_view name) { static_cast<void>(name); }
  virtual void endRegion() {}

  // Spec 0243 R2 / ADR 0284: opt-in lightweight frame-scope GPU timestamp pair
  // (called strictly outside any rendering scope on the main frame command list).
  virtual void beginFrameTiming() {}
  virtual void endFrameTiming() {}

  // Names this command list for debuggers; diagnostic only.
  virtual void setDebugName(std::string_view name) { static_cast<void>(name); }
};

inline void CommandList::beginRendering(RenderTarget& color, Texture* depth, ClearColorValue colorClear,
                                        float depthClear, AttachmentLoad colorLoad, AttachmentLoad depthLoad) {
  ATLANTIS_CHECK_MSG(colorLoad == AttachmentLoad::Clear && (depth == nullptr || depthLoad == AttachmentLoad::Clear),
                     "beginRendering(): this CommandList cannot load an attachment (ADR-0133)");
  beginRendering(color, depth, colorClear, depthClear);
}

inline void CommandList::beginRendering(HdrColorTarget& color, Texture* depth, ClearColorValue colorClear,
                                        float depthClear, AttachmentLoad colorLoad) {
  ATLANTIS_CHECK_MSG(colorLoad == AttachmentLoad::Clear,
                     "beginRendering(HdrColorTarget): this CommandList cannot load an HDR attachment (ADR 0364)");
  beginRendering(color, depth, colorClear, depthClear);
}

inline void CommandList::beginRenderingReadOnlyDepth(HdrColorTarget& color, Texture& depth, ClearColorValue colorClear,
                                                     AttachmentLoad colorLoad) {
  ATLANTIS_CHECK_MSG(colorLoad == AttachmentLoad::Clear,
                     "beginRenderingReadOnlyDepth(): this CommandList cannot load an HDR attachment (ADR 0364)");
  beginRenderingReadOnlyDepth(color, depth, colorClear);
}

}  // namespace atlantis::rhi
