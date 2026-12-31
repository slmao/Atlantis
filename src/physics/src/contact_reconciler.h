#pragma once

#include <atlantis/physics/physics_types.h>

#include <algorithm>
#include <array>
#include <cstdint>
#include <cstring>
#include <map>
#include <set>
#include <tuple>
#include <unordered_map>
#include <utility>
#include <vector>

namespace atlantis::physics::detail {

struct CachedBodyIdentity {
  BodyHandle handle{};
  EntityRef entity{};
  std::uint32_t tagId = 0u;
  std::uint32_t colliderId = 0u;
  bool isTrigger = false;
};

struct RawContactSnapshot {
  std::uint32_t bodyId1 = 0u;
  std::uint32_t bodyId2 = 0u;
  std::uint32_t subShapeId1 = 0u;
  std::uint32_t subShapeId2 = 0u;
  std::array<float, 3> point{0.0f, 0.0f, 0.0f};
  // Points from bodyId1 toward bodyId2.
  std::array<float, 3> normal{0.0f, 0.0f, 0.0f};
  float penetrationDepth = 0.0f;
  float normalImpulse = 0.0f;
};

struct RawContactRemoval {
  std::uint32_t bodyId1 = 0u;
  std::uint32_t bodyId2 = 0u;
  std::uint32_t subShapeId1 = 0u;
  std::uint32_t subShapeId2 = 0u;
};

struct BodyPairKey {
  BodyHandle a{};
  BodyHandle b{};

  bool operator==(const BodyPairKey& rhs) const noexcept { return a == rhs.a && b == rhs.b; }
  bool operator<(const BodyPairKey& rhs) const noexcept {
    return std::tie(a.worldId, a.slot, a.generation, b.worldId, b.slot, b.generation) <
           std::tie(rhs.a.worldId, rhs.a.slot, rhs.a.generation, rhs.b.worldId, rhs.b.slot, rhs.b.generation);
  }
};

struct SubShapeContactKey {
  BodyHandle a{};
  BodyHandle b{};
  std::uint32_t subA = 0u;
  std::uint32_t subB = 0u;

  bool operator==(const SubShapeContactKey& rhs) const noexcept {
    return a == rhs.a && b == rhs.b && subA == rhs.subA && subB == rhs.subB;
  }
  bool operator<(const SubShapeContactKey& rhs) const noexcept {
    return std::tie(a.worldId, a.slot, a.generation, b.worldId, b.slot, b.generation, subA, subB) <
           std::tie(rhs.a.worldId, rhs.a.slot, rhs.a.generation, rhs.b.worldId, rhs.b.slot, rhs.b.generation, rhs.subA,
                    rhs.subB);
  }
};

struct ContactGeometry {
  std::array<float, 3> point{0.0f, 0.0f, 0.0f};
  std::array<float, 3> normal{0.0f, 0.0f, 0.0f};
  float penetrationDepth = 0.0f;
  float normalImpulse = 0.0f;
};

struct ReconcilerSnapshotState {
  std::vector<std::pair<SubShapeContactKey, ContactGeometry>> activeSubContacts;
  std::vector<BodyPairKey> prevActiveContactPairs;
  std::vector<BodyPairKey> prevTriggerPairs;
  std::vector<std::pair<BodyPairKey, std::pair<CachedBodyIdentity, CachedBodyIdentity>>> pairIdentities;
  std::vector<std::pair<BodyPairKey, std::pair<CachedBodyIdentity, CachedBodyIdentity>>> triggerPairIdentities;
};

[[nodiscard]] inline float canonicalizeFloat(float v) noexcept {
  return (v == 0.0f) ? 0.0f : v;
}

[[nodiscard]] inline std::uint32_t floatBitsCanonical(float v) noexcept {
  const float c = canonicalizeFloat(v);
  std::uint32_t bits = 0u;
  std::memcpy(&bits, &c, sizeof(bits));
  return bits;
}

[[nodiscard]] inline bool rawContactSnapshotLess(const RawContactSnapshot& lhs,
                                                 const RawContactSnapshot& rhs) noexcept {
  return std::tie(lhs.bodyId1, lhs.bodyId2, lhs.subShapeId1, lhs.subShapeId2) !=
                 std::tie(rhs.bodyId1, rhs.bodyId2, rhs.subShapeId1, rhs.subShapeId2)
             ? std::tie(lhs.bodyId1, lhs.bodyId2, lhs.subShapeId1, lhs.subShapeId2) <
                   std::tie(rhs.bodyId1, rhs.bodyId2, rhs.subShapeId1, rhs.subShapeId2)
             : std::make_tuple(floatBitsCanonical(lhs.penetrationDepth), floatBitsCanonical(lhs.normalImpulse),
                               floatBitsCanonical(lhs.point[0]), floatBitsCanonical(lhs.point[1]),
                               floatBitsCanonical(lhs.point[2]), floatBitsCanonical(lhs.normal[0]),
                               floatBitsCanonical(lhs.normal[1]), floatBitsCanonical(lhs.normal[2])) <
                   std::make_tuple(floatBitsCanonical(rhs.penetrationDepth), floatBitsCanonical(rhs.normalImpulse),
                                   floatBitsCanonical(rhs.point[0]), floatBitsCanonical(rhs.point[1]),
                                   floatBitsCanonical(rhs.point[2]), floatBitsCanonical(rhs.normal[0]),
                                   floatBitsCanonical(rhs.normal[1]), floatBitsCanonical(rhs.normal[2]));
}

[[nodiscard]] inline bool contactGeomBetter(const ContactGeometry& candidate,
                                            const ContactGeometry& existing) noexcept {
  if (candidate.penetrationDepth != existing.penetrationDepth) {
    return candidate.penetrationDepth > existing.penetrationDepth;
  }
  return std::make_tuple(floatBitsCanonical(candidate.normalImpulse), floatBitsCanonical(candidate.point[0]),
                         floatBitsCanonical(candidate.point[1]), floatBitsCanonical(candidate.point[2]),
                         floatBitsCanonical(candidate.normal[0]), floatBitsCanonical(candidate.normal[1]),
                         floatBitsCanonical(candidate.normal[2])) >
         std::make_tuple(floatBitsCanonical(existing.normalImpulse), floatBitsCanonical(existing.point[0]),
                         floatBitsCanonical(existing.point[1]), floatBitsCanonical(existing.point[2]),
                         floatBitsCanonical(existing.normal[0]), floatBitsCanonical(existing.normal[1]),
                         floatBitsCanonical(existing.normal[2]));
}

[[nodiscard]] inline int compareEntityRef(const EntityRef& lhs, const EntityRef& rhs) noexcept {
  const int g = std::memcmp(lhs.guid.bytes.data(), rhs.guid.bytes.data(), 16u);
  if (g != 0) return g;
  if (lhs.generation < rhs.generation) return -1;
  if (lhs.generation > rhs.generation) return 1;
  return 0;
}

[[nodiscard]] inline bool identityLess(const CachedBodyIdentity& lhs, const CachedBodyIdentity& rhs) noexcept {
  const int e = compareEntityRef(lhs.entity, rhs.entity);
  if (e != 0) return e < 0;
  return std::tie(lhs.handle.slot, lhs.handle.generation, lhs.colliderId) <
         std::tie(rhs.handle.slot, rhs.handle.generation, rhs.colliderId);
}

[[nodiscard]] inline std::uint32_t eventPhaseRank(PhysicsEventKind kind) noexcept {
  // Exit strictly before Enter strictly before Stay (Spec 0348 R4 / ADR 0382 D3).
  switch (kind) {
    case PhysicsEventKind::ContactExit:
      return 0u;
    case PhysicsEventKind::TriggerExit:
      return 1u;
    case PhysicsEventKind::ContactEnter:
      return 2u;
    case PhysicsEventKind::TriggerEnter:
      return 3u;
    case PhysicsEventKind::ContactStay:
      return 4u;
    case PhysicsEventKind::TriggerStay:
      return 5u;
  }
  return 6u;
}

[[nodiscard]] inline bool physicsEventLess(const PhysicsEvent& lhs, const PhysicsEvent& rhs) noexcept {
  const std::uint32_t rL = eventPhaseRank(lhs.kind);
  const std::uint32_t rR = eventPhaseRank(rhs.kind);
  if (rL != rR) return rL < rR;

  const int eA = compareEntityRef(lhs.entityA, rhs.entityA);
  if (eA != 0) return eA < 0;
  if (lhs.bodyA.slot != rhs.bodyA.slot) return lhs.bodyA.slot < rhs.bodyA.slot;
  if (lhs.bodyA.generation != rhs.bodyA.generation) return lhs.bodyA.generation < rhs.bodyA.generation;
  if (lhs.colliderIdA != rhs.colliderIdA) return lhs.colliderIdA < rhs.colliderIdA;

  const int eB = compareEntityRef(lhs.entityB, rhs.entityB);
  if (eB != 0) return eB < 0;
  if (lhs.bodyB.slot != rhs.bodyB.slot) return lhs.bodyB.slot < rhs.bodyB.slot;
  if (lhs.bodyB.generation != rhs.bodyB.generation) return lhs.bodyB.generation < rhs.bodyB.generation;
  return lhs.colliderIdB < rhs.colliderIdB;
}

// Pure deterministic contact & trigger event reconciler (Spec 0348 R4 / ADR 0382 D3).
// Maintains canonical multi-subshape solid contacts and authoritative end-of-step trigger overlap diffs.
class ContactTriggerReconciler {
 public:
  void clearAll() {
    activeSubContacts_.clear();
    prevActiveContactPairs_.clear();
    prevTriggerPairs_.clear();
    pairIdentities_.clear();
    triggerPairIdentities_.clear();
  }

  void exportState(ReconcilerSnapshotState& out) const {
    out.activeSubContacts.assign(activeSubContacts_.begin(), activeSubContacts_.end());
    out.prevActiveContactPairs.assign(prevActiveContactPairs_.begin(), prevActiveContactPairs_.end());
    out.prevTriggerPairs.assign(prevTriggerPairs_.begin(), prevTriggerPairs_.end());
    out.pairIdentities.assign(pairIdentities_.begin(), pairIdentities_.end());
    out.triggerPairIdentities.assign(triggerPairIdentities_.begin(), triggerPairIdentities_.end());
  }

  void restoreState(const ReconcilerSnapshotState& in, std::uint32_t targetWorldId) {
    clearAll();
    const auto remapHandle = [targetWorldId](BodyHandle h) noexcept {
      if (h.isValid()) h.worldId = targetWorldId;
      return h;
    };
    const auto remapIdentity = [&](CachedBodyIdentity id) noexcept {
      id.handle = remapHandle(id.handle);
      return id;
    };
    for (const auto& [skIn, geom] : in.activeSubContacts) {
      SubShapeContactKey sk = skIn;
      sk.a = remapHandle(sk.a);
      sk.b = remapHandle(sk.b);
      activeSubContacts_[sk] = geom;
    }
    for (BodyPairKey pk : in.prevActiveContactPairs) {
      pk.a = remapHandle(pk.a);
      pk.b = remapHandle(pk.b);
      prevActiveContactPairs_.insert(pk);
    }
    for (BodyPairKey tk : in.prevTriggerPairs) {
      tk.a = remapHandle(tk.a);
      tk.b = remapHandle(tk.b);
      prevTriggerPairs_.insert(tk);
    }
    for (const auto& [pkIn, ids] : in.pairIdentities) {
      BodyPairKey pk{remapHandle(pkIn.a), remapHandle(pkIn.b)};
      pairIdentities_[pk] = {remapIdentity(ids.first), remapIdentity(ids.second)};
    }
    for (const auto& [tkIn, ids] : in.triggerPairIdentities) {
      BodyPairKey tk{remapHandle(tkIn.a), remapHandle(tkIn.b)};
      triggerPairIdentities_[tk] = {remapIdentity(ids.first), remapIdentity(ids.second)};
    }
  }

  void reconcileStep(
      const std::unordered_map<std::uint32_t, CachedBodyIdentity>& bodyIdMap,
      const std::vector<std::uint32_t>& retiredBodyIds,
      const std::vector<RawContactSnapshot>& addedAndPersisted,
      const std::vector<RawContactRemoval>& removed,
      const std::vector<std::pair<std::uint32_t, std::uint32_t>>& currentTriggerBodyIdPairs,
      std::vector<PhysicsEvent>& outEvents) {
    outEvents.clear();

    // Canonicalize raw callback arrival order before deduplication (Spec 0361 R1 / ADR 0395 D1).
    scratchSortedContacts_.assign(addedAndPersisted.begin(), addedAndPersisted.end());
    std::sort(scratchSortedContacts_.begin(), scratchSortedContacts_.end(), rawContactSnapshotLess);

    // 1. Apply raw sub-shape removals from Jolt ContactListener.
    for (const RawContactRemoval& rem : removed) {
      const auto it1 = bodyIdMap.find(rem.bodyId1);
      const auto it2 = bodyIdMap.find(rem.bodyId2);
      if (it1 == bodyIdMap.end() || it2 == bodyIdMap.end()) continue;
      if (it1->second.isTrigger || it2->second.isTrigger) continue;
      const SubShapeContactKey sk = makeCanonicalSubKey(it1->second, rem.subShapeId1, it2->second, rem.subShapeId2);
      activeSubContacts_.erase(sk);
    }

    // 2. Merge same-step callbacks per SubShapeContactKey (deduping LinearCast/MT duplicates),
    //    then overwrite activeSubContacts_ with this step's geometry so sliding contacts never retain stale older poses.
    std::map<SubShapeContactKey, ContactGeometry> stepSubContacts;
    for (const RawContactSnapshot& snap : scratchSortedContacts_) {
      const auto it1 = bodyIdMap.find(snap.bodyId1);
      const auto it2 = bodyIdMap.find(snap.bodyId2);
      if (it1 == bodyIdMap.end() || it2 == bodyIdMap.end()) continue;
      if (it1->second.isTrigger || it2->second.isTrigger) continue;

      const bool swapAB = identityLess(it2->second, it1->second);
      const CachedBodyIdentity& idA = swapAB ? it2->second : it1->second;
      const CachedBodyIdentity& idB = swapAB ? it1->second : it2->second;
      const std::uint32_t subA = swapAB ? snap.subShapeId2 : snap.subShapeId1;
      const std::uint32_t subB = swapAB ? snap.subShapeId1 : snap.subShapeId2;
      const SubShapeContactKey sk{idA.handle, idB.handle, subA, subB};

      ContactGeometry geom{};
      geom.point = snap.point;
      geom.normal = swapAB ? std::array<float, 3>{-snap.normal[0], -snap.normal[1], -snap.normal[2]} : snap.normal;
      geom.penetrationDepth = snap.penetrationDepth;
      geom.normalImpulse = snap.normalImpulse;

      auto existing = stepSubContacts.find(sk);
      if (existing == stepSubContacts.end() || contactGeomBetter(geom, existing->second)) {
        stepSubContacts[sk] = geom;
      }
      pairIdentities_[BodyPairKey{idA.handle, idB.handle}] = {idA, idB};
    }
    for (const auto& [sk, geom] : stepSubContacts) {
      activeSubContacts_[sk] = geom;
    }

    // 3. Force-clear any active solid sub-contacts touching bodies destroyed or disabled before this step.
    if (!retiredBodyIds.empty()) {
      std::vector<BodyHandle> retiredHandles;
      retiredHandles.reserve(retiredBodyIds.size());
      for (std::uint32_t bid : retiredBodyIds) {
        if (const auto it = bodyIdMap.find(bid); it != bodyIdMap.end()) {
          retiredHandles.push_back(it->second.handle);
        }
      }
      for (auto it = activeSubContacts_.begin(); it != activeSubContacts_.end();) {
        const bool hit = std::any_of(retiredHandles.begin(), retiredHandles.end(), [&](const BodyHandle& rh) {
          return it->first.a == rh || it->first.b == rh;
        });
        if (hit) {
          it = activeSubContacts_.erase(it);
        } else {
          ++it;
        }
      }
    }

    // 4. Aggregate remaining active sub-shapes per canonical body pair, picking deepest representative contact.
    struct AggPair {
      ContactGeometry best{};
      std::uint32_t bestSubA = 0u;
      std::uint32_t bestSubB = 0u;
      bool hasBest = false;
    };
    std::map<BodyPairKey, AggPair> currActivePairs;
    for (const auto& [sk, geom] : activeSubContacts_) {
      const BodyPairKey pk{sk.a, sk.b};
      AggPair& agg = currActivePairs[pk];
      if (!agg.hasBest || geom.penetrationDepth > agg.best.penetrationDepth ||
          (geom.penetrationDepth == agg.best.penetrationDepth &&
           std::tie(sk.subA, sk.subB) < std::tie(agg.bestSubA, agg.bestSubB))) {
        agg.best = geom;
        agg.bestSubA = sk.subA;
        agg.bestSubB = sk.subB;
        agg.hasBest = true;
      }
    }

    // Emit ContactExit for pairs that dropped from >=1 sub-shapes to 0.
    for (const BodyPairKey& prevPk : prevActiveContactPairs_) {
      if (currActivePairs.find(prevPk) == currActivePairs.end()) {
        if (const auto idIt = pairIdentities_.find(prevPk); idIt != pairIdentities_.end()) {
          outEvents.push_back(makeEvent(PhysicsEventKind::ContactExit, idIt->second.first, idIt->second.second, {}));
          pairIdentities_.erase(idIt);
        }
      }
    }
    // Emit ContactEnter or ContactStay for currently active pairs.
    std::set<BodyPairKey> nextActiveContactPairs;
    for (const auto& [pk, agg] : currActivePairs) {
      nextActiveContactPairs.insert(pk);
      const auto idIt = pairIdentities_.find(pk);
      if (idIt == pairIdentities_.end()) continue;
      const bool wasActive = prevActiveContactPairs_.find(pk) != prevActiveContactPairs_.end();
      const PhysicsEventKind kind = wasActive ? PhysicsEventKind::ContactStay : PhysicsEventKind::ContactEnter;
      outEvents.push_back(makeEvent(kind, idIt->second.first, idIt->second.second, agg.best));
    }
    prevActiveContactPairs_ = std::move(nextActiveContactPairs);

    // 5. Authoritative end-of-step Trigger overlap set diff (bodyA = Trigger, bodyB = Visitor).
    std::set<BodyPairKey> currTriggerPairs;
    for (const auto& [triggerBid, visitorBid] : currentTriggerBodyIdPairs) {
      const auto itT = bodyIdMap.find(triggerBid);
      const auto itV = bodyIdMap.find(visitorBid);
      if (itT == bodyIdMap.end() || itV == bodyIdMap.end()) continue;
      const BodyPairKey tk{itT->second.handle, itV->second.handle};
      if (currTriggerPairs.insert(tk).second) {
        triggerPairIdentities_[tk] = {itT->second, itV->second};
      }
    }

    for (const BodyPairKey& prevTk : prevTriggerPairs_) {
      if (currTriggerPairs.find(prevTk) == currTriggerPairs.end()) {
        if (const auto idIt = triggerPairIdentities_.find(prevTk); idIt != triggerPairIdentities_.end()) {
          outEvents.push_back(makeEvent(PhysicsEventKind::TriggerExit, idIt->second.first, idIt->second.second, {}));
          triggerPairIdentities_.erase(idIt);
        }
      }
    }
    for (const BodyPairKey& tk : currTriggerPairs) {
      const auto idIt = triggerPairIdentities_.find(tk);
      if (idIt == triggerPairIdentities_.end()) continue;
      const bool wasIn = prevTriggerPairs_.find(tk) != prevTriggerPairs_.end();
      const PhysicsEventKind kind = wasIn ? PhysicsEventKind::TriggerStay : PhysicsEventKind::TriggerEnter;
      outEvents.push_back(makeEvent(kind, idIt->second.first, idIt->second.second, {}));
    }
    prevTriggerPairs_ = std::move(currTriggerPairs);

    // 6. Deterministic total sort: Exit -> Enter -> Stay, then entity/handle/collider keys.
    std::sort(outEvents.begin(), outEvents.end(), physicsEventLess);
  }

 private:
  [[nodiscard]] static SubShapeContactKey makeCanonicalSubKey(
      const CachedBodyIdentity& id1, std::uint32_t sub1,
      const CachedBodyIdentity& id2, std::uint32_t sub2) noexcept {
    if (identityLess(id2, id1)) {
      return SubShapeContactKey{id2.handle, id1.handle, sub2, sub1};
    }
    return SubShapeContactKey{id1.handle, id2.handle, sub1, sub2};
  }

  [[nodiscard]] static PhysicsEvent makeEvent(
      PhysicsEventKind kind,
      const CachedBodyIdentity& idA,
      const CachedBodyIdentity& idB,
      const ContactGeometry& geom) noexcept {
    PhysicsEvent ev{};
    ev.kind = kind;
    ev.bodyA = idA.handle;
    ev.bodyB = idB.handle;
    ev.entityA = idA.entity;
    ev.entityB = idB.entity;
    ev.tagIdA = idA.tagId;
    ev.tagIdB = idB.tagId;
    ev.colliderIdA = idA.colliderId;
    ev.colliderIdB = idB.colliderId;
    ev.contactPoint = geom.point;
    ev.contactNormal = geom.normal;
    ev.penetrationDepth = geom.penetrationDepth;
    ev.normalImpulse = geom.normalImpulse;
    return ev;
  }

  std::map<SubShapeContactKey, ContactGeometry> activeSubContacts_;
  std::set<BodyPairKey> prevActiveContactPairs_;
  std::set<BodyPairKey> prevTriggerPairs_;
  std::map<BodyPairKey, std::pair<CachedBodyIdentity, CachedBodyIdentity>> pairIdentities_;
  std::map<BodyPairKey, std::pair<CachedBodyIdentity, CachedBodyIdentity>> triggerPairIdentities_;
  std::vector<RawContactSnapshot> scratchSortedContacts_;
};

}  // namespace atlantis::physics::detail
