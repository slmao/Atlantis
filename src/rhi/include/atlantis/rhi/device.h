#pragma once

#include <memory>
#include <optional>
#include <span>

#include <atlantis/result.h>
#include <atlantis/rhi/buffer.h>
#include <atlantis/rhi/command_list.h>
#include <atlantis/rhi/compute_pipeline.h>
#include <atlantis/rhi/hdr_color_target.h>
#include <atlantis/rhi/offscreen_target.h>
#include <atlantis/rhi/pipeline.h>
#include <atlantis/rhi/render_target.h>
#include <atlantis/rhi/sampled_texture.h>
#include <atlantis/rhi/sampler.h>
#include <atlantis/rhi/shadow_map.h>
#include <atlantis/rhi/submission_signal.h>
#include <atlantis/rhi/texture.h>
#include <atlantis/rhi/types.h>

namespace atlantis::rhi {

// Represents a logical GPU device and its queues. Has no window/surface
// knowledge. Owned by whoever constructs it (a verification demo today;
// Runtime, once that module exists). Not internally thread-safe;
// construction, use, and destruction all happen on the single Phase 1
// frame thread (ADR-0004).
class Device {
 public:
  virtual ~Device() = default;

  // Vends a CommandList already in the recording state (its underlying
  // command buffer has begun). Not pooled beyond ordinary RAII -- a
  // caller creates one, records into it, and submits it exactly once
  // (ADR-0020).
  [[nodiscard]] virtual atlantis::Result<std::unique_ptr<CommandList>, CommandListCreateError>
  createCommandList() = 0;

  // ADR-0192: check the declared immutable pipelines before offscreen capture.
  // They must remain alive through submission settlement.
  [[nodiscard]] virtual atlantis::Result<std::monostate, CommandListCreateError>
  checkIsolatedBindings(std::span<Pipeline* const> pipelines) const = 0;
  [[nodiscard]] virtual atlantis::Result<std::unique_ptr<CommandList>, CommandListCreateError>
  createIsolatedCommandList(std::span<Pipeline* const> pipelines) = 0;

  // Takes ownership of commandList (moved in, per ADR-0020). target is
  // read only for its acquire-complete wait signal -- Device does not
  // take ownership of target. Internally waits on, then releases, any
  // previously-retained submission before accepting this one -- a caller
  // never manages a fence directly (single-frame-in-flight baseline).
  // On success, the returned SubmissionSignal is what present() must be
  // given. Precondition, not enforced by the type system, confirmed by
  // Human Review as an accepted design constraint: a *windowed* caller --
  // one that constructs and drives a Presentation -- must call present()
  // for a successful submit() before calling submit() again; submit()
  // followed directly by application exit remains legal (waitIdle()
  // drains it). See
  // docs/plans/0006-rhi-render-graph-frame-execution-foundation.md. A
  // *headless* caller (Spec 0010/ADR-0038) never constructs a
  // Presentation and therefore never calls present() at all -- its own
  // repeated-submit() safety comes entirely from this method's existing
  // internal single-frame-in-flight fence-wait, not from present() or the
  // returned SubmissionSignal.
  [[nodiscard]] virtual atlantis::Result<std::unique_ptr<SubmissionSignal>, SubmitError> submit(
      std::unique_ptr<CommandList> commandList, const RenderTarget& target) = 0;

  // Blocks until every submission this Device has made has finished
  // executing on the GPU. Required before destroying a Presentation/
  // Device with an outstanding acquired RenderTarget or unwaited
  // submission (ADR-0019) -- including a mid-frame exit (acquired, never
  // submitted) or a submit-then-exit (submitted, never presented).
  [[nodiscard]] virtual atlantis::Result<std::monostate, SubmitError> waitIdle() = 0;

  // Spec 0007 / ADR-0023: stateless factory calls -- Device does not
  // retain a reference to any Buffer/Texture/Pipeline it creates
  // (ADR-0003). Each of Buffer/Texture/Pipeline is move-only,
  // single-owner; the caller owns the returned object exclusively.
  [[nodiscard]] virtual atlantis::Result<std::unique_ptr<Buffer>, BufferCreateError> createBuffer(
      const BufferCreateParams& params) = 0;

  [[nodiscard]] virtual atlantis::Result<std::unique_ptr<Texture>, TextureCreateError> createTexture(
      const TextureCreateParams& params) = 0;

  [[nodiscard]] virtual atlantis::Result<std::unique_ptr<Pipeline>, PipelineCreateError> createPipeline(
      const PipelineCreateParams& params) = 0;

  // Spec 0010/ADR-0038: stateless factory call; Device does not retain a
  // reference to any OffscreenTarget it creates (ADR-0003).
  [[nodiscard]] virtual atlantis::Result<std::unique_ptr<OffscreenTarget>, OffscreenTargetCreateError>
  createOffscreenTarget(const OffscreenTargetCreateParams& params) = 0;

  // Spec 0016/ADR-0055 and Spec 0025/P2: stateless factory calls, matching
  // createBuffer()/createTexture() exactly -- Device does not retain a
  // reference (ADR-0003). SampledTexture/Sampler are each move-only,
  // single-owner; the caller owns the returned object exclusively.
  // Unsupported physical-device format/image capabilities are explicit
  // SampledTextureCreateError results.
  [[nodiscard]] virtual atlantis::Result<std::unique_ptr<SampledTexture>, SampledTextureCreateError>
  createSampledTexture(const SampledTextureCreateParams& params) = 0;

  [[nodiscard]] virtual atlantis::Result<std::unique_ptr<Sampler>, SamplerCreateError> createSampler(
      const SamplerCreateParams& params) = 0;

  // Plan 0024 Milestone 1 (ADR-0068 D-1/D-2): stateless factory call,
  // matching createOffscreenTarget()/createSampledTexture() exactly --
  // Device does not retain a reference (ADR-0003). A missing device
  // capability is a real Result::Err (HdrColorTargetCreateError::
  // FormatFeaturesUnsupported), never an ATLANTIS_CHECK -- see that
  // enumerator's own comment.
  [[nodiscard]] virtual atlantis::Result<std::unique_ptr<HdrColorTarget>, HdrColorTargetCreateError>
  createHdrColorTarget(const HdrColorTargetCreateParams& params) = 0;

  // Plan 0027 Milestone 1 (ADR-0072 D-1): stateless factory call,
  // matching createHdrColorTarget() exactly -- Device does not retain a
  // reference (ADR-0003). A missing device capability is a real
  // Result::Err (ShadowMapCreateError::FormatFeaturesUnsupported), never
  // an ATLANTIS_CHECK.
  [[nodiscard]] virtual atlantis::Result<std::unique_ptr<ShadowMap>, ShadowMapCreateError> createShadowMap(
      const ShadowMapCreateParams& params) = 0;
  // Spec 0243 R2 / ADR 0284: opt-in lightweight 2-timestamp frame GPU timer
  // decoupled from compile-time profiling macros. Defaults to disabled (zero GPU work).
  [[nodiscard]] virtual bool supportsFrameGpuTiming() const noexcept { return false; }
  virtual void setFrameGpuTimingEnabled(bool enabled) noexcept { static_cast<void>(enabled); }
  [[nodiscard]] virtual std::optional<double> lastCompletedGpuFrameMs() const noexcept { return std::nullopt; }

  // Spec 0374 / ADR 0404: read-only physical device & driver provenance.
  [[nodiscard]] virtual DeviceInfo deviceInfo() const;

  // Spec 0256 / ADR 0294: single-queue compute capabilities, pipeline factory, and target-free submit.
  [[nodiscard]] virtual ComputeCapabilities computeCapabilities() const noexcept { return {}; }
  [[nodiscard]] virtual atlantis::Result<std::unique_ptr<ComputePipeline>, ComputePipelineCreateError>
  createComputePipeline(const ComputePipelineCreateParams& params) {
    static_cast<void>(params);
    return atlantis::Result<std::unique_ptr<ComputePipeline>, ComputePipelineCreateError>::Err(
        ComputePipelineCreateError::Unsupported);
  }
  [[nodiscard]] virtual atlantis::Result<std::monostate, SubmitError> submitCompute(
      std::unique_ptr<CommandList> commandList) {
    static_cast<void>(commandList);
    return atlantis::Result<std::monostate, SubmitError>::Err(SubmitError::QueueSubmitFailed);
  }
};

}  // namespace atlantis::rhi
