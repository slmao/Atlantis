#include <atlantis/render_graph/compiled_graph.h>

#include <atlantis/assert.h>

#include <algorithm>
#include <numeric>
#include <utility>

namespace atlantis::render_graph {

CompiledGraph::CompiledGraph(std::vector<PassRecord> passesInOrder, std::vector<EdgeRecord> edges,
                              std::vector<ResourceRecord> resources)
    : passesInOrder_(std::move(passesInOrder)), resources_(std::move(resources)) {
  edges_.reserve(edges.size());
  for (const EdgeRecord& edge : edges) {
    edges_.push_back(CompiledDependencyEdge{CompiledPassId(edge.from), CompiledPassId(edge.to)});
  }
  lifetimes_.resize(resources_.size());
  for (std::size_t pos = 0; pos < passesInOrder_.size(); ++pos) {
    for (const UsageRecord& usage : passesInOrder_[pos].usages) {
      if (usage.resourceIndex >= lifetimes_.size()) continue;
      CompiledResourceLifetime& lt = lifetimes_[usage.resourceIndex];
      if (!lt.used) {
        lt.firstPass = pos;
        lt.lastPass = pos;
        lt.used = true;
      } else {
        lt.lastPass = pos;
      }
    }
  }
}

std::size_t CompiledGraph::passCount() const noexcept { return passesInOrder_.size(); }

CompiledPassId CompiledGraph::passOrder(std::size_t position) const {
  const bool valid = position < passesInOrder_.size();
  ATLANTIS_CHECK(valid);
  if (!valid) return CompiledPassId{};  // invalid sentinel, never a real position
  return CompiledPassId(position);
}

std::string_view CompiledGraph::label(CompiledPassId pass) const {
  const bool valid = pass.index() < passesInOrder_.size();
  ATLANTIS_CHECK(valid);
  if (!valid) return {};  // see this header's callout on why this is an
                          // acceptable, if not perfectly distinguishable,
                          // fallback for a diagnostic-only accessor
  return passesInOrder_[pass.index()].label;
}

std::size_t CompiledGraph::dependencyCount() const noexcept { return edges_.size(); }

CompiledDependencyEdge CompiledGraph::dependency(std::size_t i) const {
  const bool valid = i < edges_.size();
  ATLANTIS_CHECK(valid);
  if (!valid) return CompiledDependencyEdge{};  // both endpoints invalid-sentinel
  return edges_[i];
}

std::size_t CompiledGraph::resourceCount() const noexcept { return resources_.size(); }

CompiledResourceId CompiledGraph::resourceAt(std::size_t index) const {
  const bool valid = index < resources_.size();
  ATLANTIS_CHECK(valid);
  if (!valid) return CompiledResourceId{};
  return CompiledResourceId(index);
}

std::string_view CompiledGraph::label(CompiledResourceId resource) const {
  const bool valid = resource.index() < resources_.size();
  ATLANTIS_CHECK(valid);
  if (!valid) return {};
  return resources_[resource.index()].label;
}

bool CompiledGraph::hasProducer(CompiledResourceId resource) const noexcept {
  const bool valid = resource.index() < resources_.size();
  ATLANTIS_CHECK(valid);
  if (!valid) return false;
  return resources_[resource.index()].hasProducer;
}

bool CompiledGraph::requiresRhiBinding(CompiledResourceId resource) const noexcept {
  const bool valid = resource.index() < resources_.size();
  ATLANTIS_CHECK(valid);
  if (!valid) return false;
  for (const PassRecord& pass : passesInOrder_) {
    for (const UsageRecord& usage : pass.usages) {
      if (usage.resourceIndex == resource.index() && usage.state.has_value()) return true;
    }
  }
  return false;
}

CompiledResourceLifetime CompiledGraph::resourceLifetime(CompiledResourceId resource) const noexcept {
  const bool valid = resource.index() < lifetimes_.size();
  ATLANTIS_CHECK(valid);
  if (!valid) return CompiledResourceLifetime{};
  return lifetimes_[resource.index()];
}

std::size_t CompiledGraph::usageCount(CompiledPassId pass) const noexcept {
  const bool valid = pass.index() < passesInOrder_.size();
  ATLANTIS_CHECK(valid);
  if (!valid) return 0;
  return passesInOrder_[pass.index()].usages.size();
}

CompiledResourceUsage CompiledGraph::usage(CompiledPassId pass, std::size_t index) const {
  const bool validPass = pass.index() < passesInOrder_.size();
  ATLANTIS_CHECK(validPass);
  if (!validPass) return CompiledResourceUsage{};
  const std::vector<UsageRecord>& usages = passesInOrder_[pass.index()].usages;
  const bool validIndex = index < usages.size();
  ATLANTIS_CHECK(validIndex);
  if (!validIndex) return CompiledResourceUsage{};
  const UsageRecord& record = usages[index];
  return CompiledResourceUsage{CompiledResourceId(record.resourceIndex), record.isWrite, record.state};
}

const PassExecuteFn& CompiledGraph::passExecuteFn(CompiledPassId pass) const {
  static const PassExecuteFn kEmpty{};
  const bool valid = pass.index() < passesInOrder_.size();
  ATLANTIS_CHECK(valid);
  if (!valid) return kEmpty;
  return passesInOrder_[pass.index()].executeFn;
}

std::vector<std::size_t> assignTransientSlots(std::span<const CompiledResourceLifetime> lifetimes) {
  std::vector<std::size_t> slots(lifetimes.size(), 0);
  std::vector<std::size_t> order;
  order.reserve(lifetimes.size());
  for (std::size_t i = 0; i < lifetimes.size(); ++i) {
    if (lifetimes[i].used) order.push_back(i);
  }
  std::sort(order.begin(), order.end(), [&](std::size_t a, std::size_t b) {
    if (lifetimes[a].firstPass != lifetimes[b].firstPass) return lifetimes[a].firstPass < lifetimes[b].firstPass;
    if (lifetimes[a].lastPass != lifetimes[b].lastPass) return lifetimes[a].lastPass < lifetimes[b].lastPass;
    return a < b;
  });

  std::vector<std::size_t> slotEndPass;
  for (std::size_t idx : order) {
    const CompiledResourceLifetime& lt = lifetimes[idx];
    std::size_t assigned = slotEndPass.size();
    for (std::size_t s = 0; s < slotEndPass.size(); ++s) {
      if (slotEndPass[s] < lt.firstPass) {
        assigned = s;
        break;
      }
    }
    if (assigned == slotEndPass.size()) {
      slotEndPass.push_back(lt.lastPass);
    } else {
      slotEndPass[assigned] = lt.lastPass;
    }
    slots[idx] = assigned;
  }
  return slots;
}

std::vector<std::size_t> assignTransientSlots(const CompiledGraph& graph,
                                              std::span<const CompiledResourceId> candidates) {
  std::vector<CompiledResourceLifetime> lifetimes;
  lifetimes.reserve(candidates.size());
  for (CompiledResourceId id : candidates) lifetimes.push_back(graph.resourceLifetime(id));
  return assignTransientSlots(lifetimes);
}

}  // namespace atlantis::render_graph
