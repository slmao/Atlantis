#include <atlantis/render_graph/execution.h>

#include <atlantis/assert.h>
#include <atlantis/profile.h>

#include <algorithm>
#include <array>
#include <cstdio>
#include <optional>
#include <span>
#include <string_view>
#include <unordered_map>
#include <unordered_set>

namespace atlantis::render_graph {

namespace {

using atlantis::rhi::ResourceState;

[[nodiscard]] int bindingObjectCount(const ResourceBinding& binding) {
  return (binding.target != nullptr) + (binding.depthTexture != nullptr) +
         (binding.sampledTexture != nullptr) + (binding.hdrColorTarget != nullptr) +
         (binding.shadowMap != nullptr) + (binding.buffer != nullptr);
}

[[nodiscard]] bool isBufferWriteState(ResourceState state) noexcept {
  return state == ResourceState::ComputeShaderWrite || state == ResourceState::TransferDestination;
}
[[nodiscard]] const ResourceBinding* findBinding(const std::vector<ResourceBinding>& bindings,
                                                   CompiledResourceId resource) {
  for (const ResourceBinding& binding : bindings) {
    if (binding.resource == resource) return &binding;
  }
  return nullptr;
}

[[nodiscard]] bool hasReadUsage(const CompiledGraph& graph, CompiledResourceId resource) {
  for (std::size_t position = 0; position < graph.passCount(); ++position) {
    const CompiledPassId pass = graph.passOrder(position);
    for (std::size_t i = 0; i < graph.usageCount(pass); ++i) {
      const CompiledResourceUsage usage = graph.usage(pass, i);
      if (usage.resource == resource && !usage.isWrite) return true;
    }
  }
  return false;
}

[[nodiscard]] bool hasOnlySubsequentShaderReads(const CompiledGraph& graph, CompiledResourceId resource,
                                                bool preProduced = false) {
  bool produced = preProduced;
  for (std::size_t position = 0; position < graph.passCount(); ++position) {
    const auto pass = graph.passOrder(position);
    bool reads = false;
    bool writes = false;
    bool colorProducer = false;
    for (std::size_t i = 0; i < graph.usageCount(pass); ++i) {
      const auto usage = graph.usage(pass, i);
      if (usage.resource != resource) continue;
      if (usage.isWrite) {
        writes = true;
        colorProducer |= usage.state == ResourceState::ColorAttachmentOutput;
      } else {
        if (usage.state != ResourceState::ShaderRead && usage.state != ResourceState::ComputeShaderSampledRead) {
          return false;
        }
        reads = true;
      }
    }
    if (reads && (!produced || writes)) return false;
    produced |= colorProducer;
  }
  return true;
}

// Spec 0007/ADR-0026: a pass is a "draw pass" iff any of its declared
// usages carries ColorAttachmentOutput or DepthAttachmentReadWrite -- and
// only these two states, never ColorAttachmentWrite (Spec 0006's existing
// clearColor()-only pass stays structurally un-wrapped by this rule).
struct PassDrawShape {
  std::size_t colorCount = 0;
  bool writesDepth = false;

  [[nodiscard]] bool draws() const { return colorCount != 0 || writesDepth; }
};

[[nodiscard]] PassDrawShape drawShape(const CompiledGraph& graph, CompiledPassId pass) {
  PassDrawShape shape;
  for (std::size_t i = 0; i < graph.usageCount(pass); ++i) {
    const auto state = graph.usage(pass, i).state;
    shape.colorCount += state == ResourceState::ColorAttachmentOutput;
    shape.writesDepth |= state == ResourceState::DepthAttachmentReadWrite;
  }
  return shape;
}

struct ThreeColorPass {
  std::array<const ResourceBinding*, 3> colors{};
  const ResourceBinding* depth = nullptr;
};

[[nodiscard]] std::optional<ThreeColorPass> validateThreeColorPass(
    const CompiledGraph& graph, CompiledPassId pass, const std::vector<ResourceBinding>& bindings) {
  using atlantis::rhi::AttachmentLoad;
  using atlantis::rhi::DepthFormat;
  using atlantis::rhi::HdrFormat;
  ThreeColorPass attachments;
  std::size_t colorIndex = 0;
  for (std::size_t i = 0; i < graph.usageCount(pass); ++i) {
    const auto usage = graph.usage(pass, i);
    if (usage.state == ResourceState::ColorAttachmentOutput) {
      const auto* binding = findBinding(bindings, usage.resource);
      if (!usage.isWrite || !binding || bindingObjectCount(*binding) != 1 || !binding->hdrColorTarget ||
          binding->load != AttachmentLoad::Clear ||
          binding->hdrColorTarget->format() != HdrFormat::Rgba16Float) return std::nullopt;
      attachments.colors[colorIndex++] = binding;
    } else if (usage.state == ResourceState::DepthAttachmentReadWrite) {
      const auto* binding = findBinding(bindings, usage.resource);
      if (attachments.depth || !usage.isWrite || !binding || bindingObjectCount(*binding) != 1 ||
          !binding->depthTexture ||
          binding->load != AttachmentLoad::Clear || binding->depthTexture->format() != DepthFormat::D32Sfloat)
        return std::nullopt;
      attachments.depth = binding;
    } else if (usage.state == ResourceState::DepthAttachmentReadOnly) {
      return std::nullopt;
    }
  }
  if (colorIndex != 3) return std::nullopt;
  const auto extent = attachments.colors[0]->hdrColorTarget->extent();
  for (const auto* binding : attachments.colors) {
    if (binding->hdrColorTarget->extent() != extent) return std::nullopt;
  }
  if (attachments.depth && attachments.depth->depthTexture->extent() != extent) return std::nullopt;
  // Logical handles do not establish physical image identity. Check any
  // additional binding used in this pass against its writable attachments.
  for (std::size_t i = 0; i < graph.usageCount(pass); ++i) {
    const auto usage = graph.usage(pass, i);
    const auto* binding = findBinding(bindings, usage.resource);
    if (!binding) continue;
    if (attachments.depth && binding != attachments.depth &&
        binding->depthTexture == attachments.depth->depthTexture) {
      return std::nullopt;
    }
    for (const auto* color : attachments.colors) {
      if (binding != color && binding->hdrColorTarget == color->hdrColorTarget) return std::nullopt;
    }
  }
  return attachments;
}


// Spec 0059 / ADR-0115 D4: a pass's region is named after its declaration label;
// an empty label falls back to "pass_<position>". Both names are built in a
// caller-owned stack buffer, so a frame allocates nothing for them.
#if defined(ATLANTIS_PROFILING) || defined(ATLANTIS_GPU_MARKERS)
[[nodiscard]] std::string_view passRegionName(std::string_view label, std::size_t position, std::span<char> buffer) {
  if (!label.empty()) return label;
  const int written = std::snprintf(buffer.data(), buffer.size(), "pass_%zu", position);
  return std::string_view(buffer.data(), written > 0 ? static_cast<std::size_t>(written) : 0);
}
#endif
#if defined(ATLANTIS_PROFILING)
// "RecordPass:<label>", the CPU zone of a pass's recording.
[[nodiscard]] std::string_view recordPassZoneName(std::string_view region, std::span<char> buffer) {
  const int written = std::snprintf(buffer.data(), buffer.size(), "RecordPass:%.*s", static_cast<int>(region.size()), region.data());
  return std::string_view(buffer.data(), written > 0 ? std::min(static_cast<std::size_t>(written), buffer.size() - 1) : 0);
}
#endif

}  // namespace

std::vector<ResourceState> execute(const CompiledGraph& graph, const std::vector<ResourceBinding>& bindings,
                                   atlantis::rhi::CommandList& commandList) {
  // Guard 0 (Spec 0007; widened to three kinds by Spec 0016, four by
  // Plan 0024 Milestone 2, five by Plan 0027 Milestone 3): every entry
  // binds exactly one of target/depthTexture/sampledTexture/
  // hdrColorTarget/shadowMap, and no two entries bind the same resource.
  // This is the real mechanism that rejects both zero-resource and
  // multi-resource ambiguity uniformly for all five kinds.
  std::unordered_set<std::size_t> seenBindingResources;
  for (const ResourceBinding& binding : bindings) {
    const int boundCount = bindingObjectCount(binding);
    ATLANTIS_CHECK_MSG(
        boundCount == 1,
        "ResourceBinding must bind exactly one of target/depthTexture/sampledTexture/hdrColorTarget/shadowMap/buffer");
    const auto [it, inserted] = seenBindingResources.insert(binding.resource.index());
    (void)it;
    ATLANTIS_CHECK_MSG(inserted, "ResourceBinding must not bind the same resource twice");
  }

  // Guard 1: every ResourceState-tagged usage's resource must have a
  // supplied binding -- generalized to depthTexture entries too (findBinding
  // matches by resource id regardless of which field is set).
  for (std::size_t resourceIndex = 0; resourceIndex < graph.resourceCount(); ++resourceIndex) {
    const CompiledResourceId resource = graph.resourceAt(resourceIndex);
    if (!graph.requiresRhiBinding(resource)) continue;
    const bool bound = findBinding(bindings, resource) != nullptr;
    ATLANTIS_CHECK_MSG(bound, "execute(): a ResourceState-tagged usage has no supplied binding");
  }

  // ADR-0212: sampleable color attachments can be read by a later pass, or
  // sampled from a previous frame when entering in ShaderRead.
  for (const ResourceBinding& binding : bindings) {
    if (binding.target == nullptr || !hasReadUsage(graph, binding.resource)) continue;
    const bool preProduced = binding.incomingState == ResourceState::ShaderRead ||
                             binding.incomingState == ResourceState::ComputeShaderSampledRead;
    ATLANTIS_CHECK_MSG(binding.target->isSampleable() &&
                           hasOnlySubsequentShaderReads(graph, binding.resource, preProduced),
                      "execute(): a color target read must sample a color attachment written by a prior pass");
  }

  // Guard 3 & 4 (Plan 0066 P3, ADR-0133 D3; widened by Spec 0330 / ADR 0364 for
  // HdrColorTarget physical transient aliasing and intra-graph AttachmentLoad::Load).
  std::unordered_map<const atlantis::rhi::HdrColorTarget*, std::vector<const ResourceBinding*>> hdrAliasGroups;
  for (const ResourceBinding& binding : bindings) {
    if (binding.hdrColorTarget != nullptr && binding.resource.index() < graph.resourceCount()) {
      hdrAliasGroups[binding.hdrColorTarget].push_back(&binding);
    }
  }

  auto passHasTaggedUsage = [&](std::size_t passPos, CompiledResourceId res) {
    const CompiledPassId pid = graph.passOrder(passPos);
    for (std::size_t i = 0; i < graph.usageCount(pid); ++i) {
      const auto u = graph.usage(pid, i);
      if (u.resource == res && u.state.has_value()) return true;
    }
    return false;
  };
  auto passWritesColor = [&](std::size_t passPos, CompiledResourceId res) {
    const CompiledPassId pid = graph.passOrder(passPos);
    for (std::size_t i = 0; i < graph.usageCount(pid); ++i) {
      const auto u = graph.usage(pid, i);
      if (u.resource == res && u.isWrite && u.state == ResourceState::ColorAttachmentOutput) return true;
    }
    return false;
  };

  std::unordered_set<std::size_t> hdrIntraGraphLoaded;
  for (auto& [physHdr, group] : hdrAliasGroups) {
    (void)physHdr;
    std::vector<const ResourceBinding*> usedGroup;
    usedGroup.reserve(group.size());
    for (const ResourceBinding* b : group) {
      if (graph.resourceLifetime(b->resource).used) usedGroup.push_back(b);
    }
    if (usedGroup.size() < 2) continue;
    std::sort(usedGroup.begin(), usedGroup.end(), [&](const ResourceBinding* a, const ResourceBinding* b) {
      const auto la = graph.resourceLifetime(a->resource);
      const auto lb = graph.resourceLifetime(b->resource);
      if (la.firstPass != lb.firstPass) return la.firstPass < lb.firstPass;
      if (la.lastPass != lb.lastPass) return la.lastPass < lb.lastPass;
      return a->resource.index() < b->resource.index();
    });
    for (std::size_t i = 1; i < usedGroup.size(); ++i) {
      const ResourceBinding* prev = usedGroup[i - 1];
      const ResourceBinding* curr = usedGroup[i];
      const auto prevLt = graph.resourceLifetime(prev->resource);
      const auto currLt = graph.resourceLifetime(curr->resource);
      const bool disjoint = prevLt.lastPass < currLt.firstPass;
      const bool validInPlaceHandoff =
          prevLt.lastPass == currLt.firstPass && curr->load == atlantis::rhi::AttachmentLoad::Load &&
          passWritesColor(currLt.firstPass, curr->resource) && !passHasTaggedUsage(currLt.firstPass, prev->resource);
      ATLANTIS_CHECK_MSG(disjoint || validInPlaceHandoff,
                         "execute(): overlapping lifetimes on aliased HdrColorTarget (Spec 0330)");
      if ((disjoint || validInPlaceHandoff) && curr->load == atlantis::rhi::AttachmentLoad::Load &&
          graph.hasProducer(prev->resource)) {
        hdrIntraGraphLoaded.insert(curr->resource.index());
      }
    }
  }

  // Reject any single pass binding the same physical HdrColorTarget* to multiple tagged usages.
  for (std::size_t pos = 0; pos < graph.passCount(); ++pos) {
    const CompiledPassId pid = graph.passOrder(pos);
    std::unordered_set<const atlantis::rhi::HdrColorTarget*> passTaggedHdr;
    for (std::size_t i = 0; i < graph.usageCount(pid); ++i) {
      const auto u = graph.usage(pid, i);
      if (!u.state.has_value()) continue;
      const ResourceBinding* b = findBinding(bindings, u.resource);
      if (!b || b->hdrColorTarget == nullptr) continue;
      const bool unique = passTaggedHdr.insert(b->hdrColorTarget).second;
      ATLANTIS_CHECK_MSG(unique, "execute(): same physical HdrColorTarget bound to multiple tagged usages in one pass");
    }
  }

  for (const ResourceBinding& binding : bindings) {
    if (binding.load != atlantis::rhi::AttachmentLoad::Load) continue;
    ATLANTIS_CHECK_MSG(
        binding.target != nullptr || binding.depthTexture != nullptr || binding.hdrColorTarget != nullptr,
        "execute(): only a target, depthTexture, or hdrColorTarget binding can load its attachment");
    const bool hasIntraGraphProducer =
        binding.hdrColorTarget != nullptr && hdrIntraGraphLoaded.count(binding.resource.index()) != 0;
    ATLANTIS_CHECK_MSG(binding.incomingState != ResourceState::Undefined || hasIntraGraphProducer,
                       "execute(): a Load binding enters Undefined -- there is nothing to load");
  }

  // Every bound resource starts each execute() call from its binding's
  // incomingState (Undefined by default) -- this map is entirely local to
  // this call, and holds every resource some pass used.
  std::unordered_map<std::size_t, ResourceState> currentState;
  std::unordered_map<const atlantis::rhi::Buffer*, ResourceState> physicalBufferState;
  std::unordered_map<const atlantis::rhi::HdrColorTarget*, ResourceState> physicalHdrState;
  const auto currentStates = [&] {
    std::vector<ResourceState> endStates;
    endStates.reserve(bindings.size());
    for (const auto& binding : bindings) {
      const auto it = currentState.find(binding.resource.index());
      endStates.push_back(it != currentState.end() ? it->second : binding.incomingState);
    }
    return endStates;
  };

  for (std::size_t position = 0; position < graph.passCount(); ++position) {
    const CompiledPassId pass = graph.passOrder(position);
    const PassDrawShape shape = drawShape(graph, pass);
    const bool drawPass = shape.draws();
    std::optional<ThreeColorPass> threeColors;
    if (shape.colorCount > 1) {
      if (shape.colorCount == 3) threeColors = validateThreeColorPass(graph, pass, bindings);
      if (!threeColors) {
        ATLANTIS_CHECK_MSG(false, "invalid ordered three-color HDR pass");
        return currentStates();
      }
    }
#if defined(ATLANTIS_PROFILING) || defined(ATLANTIS_GPU_MARKERS)
    // The region opens before the pass's transitions and closes with this
    // iteration, after endRendering() or the callback (ADR-0115 D4).
    std::array<char, 64> regionBuffer{};
    const std::string_view regionName = passRegionName(graph.label(pass), position, regionBuffer);
    ATL_PROFILE_GPU_SCOPE(commandList, regionName);
#endif

    const ResourceBinding* colorBinding = nullptr;
    const ResourceBinding* depthBinding = nullptr;
    bool depthUsagePresent = false;
    bool readOnlyDepth = false;

    for (std::size_t i = 0; i < graph.usageCount(pass); ++i) {
      const CompiledResourceUsage usage = graph.usage(pass, i);
      if (!usage.state.has_value()) continue;  // untagged Spec 0005 usage -- no transition bookkeeping

      const ResourceBinding* binding = findBinding(bindings, usage.resource);
      // Guard 1's ATLANTIS_CHECK_MSG above already reported a missing
      // binding for this resource; under a non-terminating handler
      // (test), skip this usage's transition rather than dereferencing a
      // missing binding -- the same UB-safe check-then-continue pattern
      // RenderGraphBuilder already uses.
      if (binding == nullptr) continue;

      if (drawPass && *usage.state == ResourceState::ColorAttachmentOutput) {
        if (!colorBinding) colorBinding = binding;
      }
      if (drawPass && (*usage.state == ResourceState::DepthAttachmentReadWrite ||
                       *usage.state == ResourceState::DepthAttachmentReadOnly)) {
        readOnlyDepth = *usage.state == ResourceState::DepthAttachmentReadOnly;
        ATLANTIS_CHECK_MSG(!readOnlyDepth || (!usage.isWrite && binding->depthTexture &&
                           graph.hasProducer(usage.resource)), "read-only depth must load a produced depth texture");
        depthUsagePresent = true;
        depthBinding = binding;
      }

      atlantis::rhi::RenderTarget* targetPtr = binding->target;
      atlantis::rhi::Texture* depthPtr = binding->depthTexture;
      if (depthPtr && (*usage.state == ResourceState::ShaderRead ||
                       *usage.state == ResourceState::ComputeShaderSampledRead)) {
        ATLANTIS_CHECK_MSG(!usage.isWrite && depthPtr->isSampleable() && graph.hasProducer(usage.resource),
                           "depth shader reads require a produced, sampleable depth texture");
      }
      atlantis::rhi::SampledTexture* sampledTexturePtr = binding->sampledTexture;
      atlantis::rhi::HdrColorTarget* hdrColorTargetPtr = binding->hdrColorTarget;
      atlantis::rhi::ShadowMap* shadowMapPtr = binding->shadowMap;
      atlantis::rhi::Buffer* bufferPtr = binding->buffer;

      const std::size_t key = usage.resource.index();
      if (bufferPtr != nullptr) {
        const auto physIt = physicalBufferState.find(bufferPtr);
        const ResourceState previous =
            physIt != physicalBufferState.end()
                ? physIt->second
                : (currentState.count(key) ? currentState[key] : binding->incomingState);
        const bool sameStateHazard = previous == *usage.state &&
                                     (isBufferWriteState(previous) || isBufferWriteState(*usage.state));
        if (previous != *usage.state || sameStateHazard) {
          commandList.transitionResource(*bufferPtr, previous, *usage.state);
        }
        currentState[key] = *usage.state;
        physicalBufferState[bufferPtr] = *usage.state;
        continue;
      }

      if (hdrColorTargetPtr != nullptr) {
        const auto physIt = physicalHdrState.find(hdrColorTargetPtr);
        const ResourceState previous =
            physIt != physicalHdrState.end()
                ? physIt->second
                : (currentState.count(key) ? currentState[key] : binding->incomingState);
        // Same-state ColorAttachmentOutput write barrier covers both in-place Load and sequential aliased Clear writes.
        const bool sameColorWriteBarrier =
            previous == ResourceState::ColorAttachmentOutput &&
            *usage.state == ResourceState::ColorAttachmentOutput && drawPass && usage.isWrite;
        if (previous != *usage.state || sameColorWriteBarrier) {
          commandList.transitionResource(*hdrColorTargetPtr, previous, *usage.state);
        }
        currentState[key] = *usage.state;
        physicalHdrState[hdrColorTargetPtr] = *usage.state;
        continue;
      }

      const ResourceState previous = currentState.count(key) ? currentState[key] : binding->incomingState;
      // Plan 0066 P3 (ADR-0133 D3): a draw pass loading an attachment it
      // already holds in this state still needs the earlier writes made
      // visible -- the same-state transition, a memory dependency only.
      const bool loadsAttachment = drawPass && binding->load == atlantis::rhi::AttachmentLoad::Load &&
                                   (*usage.state == ResourceState::ColorAttachmentOutput ||
                                    *usage.state == ResourceState::DepthAttachmentReadWrite);
      if (previous == *usage.state && loadsAttachment) {
        if (targetPtr != nullptr) {
          commandList.transitionResource(*targetPtr, previous, *usage.state);
        } else if (depthPtr != nullptr) {
          commandList.transitionResource(*depthPtr, previous, *usage.state);
        }
      }
      if (previous != *usage.state) {
        if (targetPtr != nullptr) {
          commandList.transitionResource(*targetPtr, previous, *usage.state);
        } else if (depthPtr != nullptr) {
          commandList.transitionResource(*depthPtr, previous, *usage.state);
        } else if (sampledTexturePtr != nullptr) {
          commandList.transitionResource(*sampledTexturePtr, previous, *usage.state);
        } else if (hdrColorTargetPtr != nullptr) {
          commandList.transitionResource(*hdrColorTargetPtr, previous, *usage.state);
        } else {
          // Plan 0027 Milestone 3 (ADR-0072 D-4): Guard 0 above already
          // guarantees exactly one of the five kinds is set -- shadowMapPtr
          // is the only remaining possibility once the first four have
          // been ruled out.
          commandList.transitionResource(*shadowMapPtr, previous, *usage.state);
        }
      }
      // Recorded whether or not a transition was: the resource was used.
      currentState[key] = *usage.state;
    }

    // A declared-but-never-.setExecute()'d pass is legal (Spec 0005 pass
    // retention) -- an empty PassExecuteFn is simply not invoked.
    const PassExecuteFn& executeFn = graph.passExecuteFn(pass);
#if defined(ATLANTIS_PROFILING)
    std::array<char, 80> zoneBuffer{};
    ATL_PROFILE_SCOPE_DYNAMIC(recordPassZoneName(regionName, zoneBuffer));
#endif

    if (drawPass) {
      if (threeColors) {
        const auto& colors = threeColors->colors;
        if (threeColors->depth != nullptr) {
          const auto& depth = *threeColors->depth;
          commandList.beginThreeColorRendering(*colors[0]->hdrColorTarget, *colors[1]->hdrColorTarget,
              *colors[2]->hdrColorTarget, *depth.depthTexture, colors[0]->colorClear, depth.depthClear);
        } else {
          commandList.beginThreeColorRendering(*colors[0]->hdrColorTarget, *colors[1]->hdrColorTarget,
              *colors[2]->hdrColorTarget, colors[0]->colorClear);
        }
        if (executeFn) executeFn(commandList);
        commandList.endRendering();
        continue;
      }
      // Plan 0027 Milestone 3 (ADR-0072 D-4): a pass whose only
      // DepthAttachmentReadWrite usage is bound via shadowMap (not
      // depthTexture) is genuinely depth-only -- it has no
      // ColorAttachmentOutput usage at all (the shadow-casting Pipeline's
      // own hasColorAttachment == false shape), so colorBinding is
      // always nullptr for it. This is the real gap the prior
      // canBeginRendering expression could not express: it required
      // colorBinding != nullptr unconditionally, silently skipping any
      // pass with no color attachment whatsoever.
      const bool depthOnly = depthUsagePresent && depthBinding != nullptr && depthBinding->shadowMap != nullptr;
      // UB-safe check-then-skip, mirroring the binding-not-found handling
      // above: Guard 1 already reported a missing binding, but under a
      // non-terminating handler (test) execution continues past that
      // check -- colorBinding/depthBinding must never be dereferenced
      // here without first confirming they were actually found.
      const bool canBeginRendering =
          depthOnly ? true : (colorBinding != nullptr && (!depthUsagePresent || depthBinding != nullptr));
      if (canBeginRendering) {
        if (depthOnly) {
          commandList.beginRendering(*depthBinding->shadowMap, depthBinding->depthClear);
        } else {
          // Plan 0024 Milestone 2: the pass writing ColorAttachmentOutput
          // may be bound via either the target field (existing draw pass,
          // a real RenderTarget) or the hdrColorTarget field (the new
          // geometry pass writing into the HDR intermediate) -- Guard 0
          // already guarantees colorBinding has exactly one of the two
          // set, so exactly one of these two branches ever fires.
          atlantis::rhi::Texture* depthPtr = depthUsagePresent ? depthBinding->depthTexture : nullptr;
          const float depthClearValue = depthUsagePresent ? depthBinding->depthClear : 1.0f;
          // Plan 0066 P3 (ADR-0133 D3): a Load binding begins loaded; a
          // scope with no Load is recorded exactly as before.
          const atlantis::rhi::AttachmentLoad colorLoad = colorBinding->load;
          const atlantis::rhi::AttachmentLoad depthLoad =
              depthUsagePresent ? depthBinding->load : atlantis::rhi::AttachmentLoad::Clear;
          const bool anyLoad =
              colorLoad == atlantis::rhi::AttachmentLoad::Load || depthLoad == atlantis::rhi::AttachmentLoad::Load;
          if (readOnlyDepth) {
            if (!colorBinding->hdrColorTarget || !depthPtr || depthLoad == atlantis::rhi::AttachmentLoad::Load) {
              ATLANTIS_CHECK_MSG(false, "read-only depth requires an HDR color attachment without depth load");
              continue;
            }
            if (colorLoad == atlantis::rhi::AttachmentLoad::Load) {
              commandList.beginRenderingReadOnlyDepth(*colorBinding->hdrColorTarget, *depthPtr,
                                                      colorBinding->colorClear, colorLoad);
            } else {
              commandList.beginRenderingReadOnlyDepth(*colorBinding->hdrColorTarget, *depthPtr,
                                                      colorBinding->colorClear);
            }
          } else if (colorBinding->target != nullptr && anyLoad) {
            commandList.beginRendering(*colorBinding->target, depthPtr, colorBinding->colorClear, depthClearValue,
                                        colorLoad, depthLoad);
          } else if (colorBinding->target != nullptr) {
            commandList.beginRendering(*colorBinding->target, depthPtr, colorBinding->colorClear, depthClearValue);
          } else {
            ATLANTIS_CHECK_MSG(depthLoad == atlantis::rhi::AttachmentLoad::Clear,
                               "execute(): an HdrColorTarget scope cannot load its depth attachment");
            if (colorLoad == atlantis::rhi::AttachmentLoad::Load) {
              commandList.beginRendering(*colorBinding->hdrColorTarget, depthPtr, colorBinding->colorClear,
                                          depthClearValue, colorLoad);
            } else {
              commandList.beginRendering(*colorBinding->hdrColorTarget, depthPtr, colorBinding->colorClear,
                                          depthClearValue);
            }
          }
        }
        if (executeFn) {
          executeFn(commandList);
        }
        commandList.endRendering();
      }
      // else: skip beginRendering/executeFn/endRendering entirely for this
      // pass -- Guard 1's check already reported the missing binding;
      // nothing safe remains to record for it.
    } else {
      if (executeFn) {
        executeFn(commandList);
      }
    }
  }

  // Trailing transition to the bound entry's finalState (Spec
  // 0010/ADR-0039; widened to sampledTexture bindings by Spec 0016/D4 --
  // the same mechanism, not a new one): only for a bound RenderTarget or
  // SampledTexture actually touched by at least one usage (currentState
  // has an entry) and whose finalState is not std::nullopt -- no spurious
  // transition for an unused binding or a binding that declines a
  // trailing transition, and never for a depthTexture entry (never
  // presented, never read back this round). For a sampledTexture upload
  // pass, this is what actually produces the TransferDestination ->
  // ShaderRead barrier *after* the pass's own copyBufferToTexture() call
  // -- execute()'s per-usage loop above records every transition for a
  // pass's declared usages before that pass's executeFn ever runs, so a
  // usage tagged ShaderRead directly on the upload pass itself would
  // wrongly land the barrier before the copy, not after it; the upload
  // pass therefore declares only the TransferDestination usage, and
  // ShaderRead is reached here, once, after every pass has executed.
  for (const ResourceBinding& binding : bindings) {
    if (binding.target == nullptr && binding.sampledTexture == nullptr && binding.hdrColorTarget == nullptr &&
        binding.buffer == nullptr) {
      continue;
    }
    if (!binding.finalState.has_value()) continue;
    const std::size_t key = binding.resource.index();
    const auto it = currentState.find(key);
    if (it == currentState.end()) continue;
    if (binding.buffer != nullptr) {
      const auto physIt = physicalBufferState.find(binding.buffer);
      const ResourceState last = physIt != physicalBufferState.end() ? physIt->second : it->second;
      if (last != *binding.finalState) {
        commandList.transitionResource(*binding.buffer, last, *binding.finalState);
        it->second = *binding.finalState;
        physicalBufferState[binding.buffer] = *binding.finalState;
      }
      continue;
    }
    if (binding.hdrColorTarget != nullptr) {
      const auto physIt = physicalHdrState.find(binding.hdrColorTarget);
      const ResourceState last = physIt != physicalHdrState.end() ? physIt->second : it->second;
      if (last != *binding.finalState) {
        commandList.transitionResource(*binding.hdrColorTarget, last, *binding.finalState);
        it->second = *binding.finalState;
        physicalHdrState[binding.hdrColorTarget] = *binding.finalState;
      }
      continue;
    }
    if (it->second != *binding.finalState) {
      if (binding.target != nullptr) {
        commandList.transitionResource(*binding.target, it->second, *binding.finalState);
      } else {
        commandList.transitionResource(*binding.sampledTexture, it->second, *binding.finalState);
      }
      it->second = *binding.finalState;
    }
  }

  // Plan 0066 P3 (ADR-0133 D3): where each bound resource was left.
  return currentStates();
}

}  // namespace atlantis::render_graph
