# ADR 0201 — Named Selection Source Identity

- **Status:** Accepted
- **Date:** 2026-11-30
- **Deciders:** Atlantis maintainer
- **Acceptance:** [Joint decision on `9d22f3c0`](https://github.com/slmao/Atlantis/pull/481#issuecomment-7259528866), merged as `6c4a5701`
- **Related Spec:** [Spec 0159](../specs/0159-named-selection-sets.md)
- **Related decisions:** [ADR-0097](0097-guid-keyed-asset-and-entity-identity.md), [ADR-0106](0106-attachable-runtime-transport-and-control.md), [ADR-0129](0129-authoring-document-ownership.md), [ADR-0171](0171-authoring-recovery-copy.md)

## Context

Node GUIDs identify nodes in serialized scenes. The Editor's document tree
assigns a new in-memory row incarnation on creation and recreates the tree
on reopen. Authoring document IDs and revisions identify live observations
and cannot be persisted as cross-open identity. The host already computes a
bounded SHA-256 from the exact bytes of a successful hand-authored Open or Save
for recovery conflict handling. The existing document state wire shape does
not expose that witness.

## Decision

1. **Expose the retained source witness on request.** Extend the existing
   `authoring.documentState` read with the exact parameter object
   `{"withSourceFingerprint":true}`. The successful non-null document reply
   adds required `sourceFingerprint`, a canonical lowercase 64-character
   hexadecimal SHA-256 or null when the retained witness is unavailable.
   It describes the exact bytes accepted by the last successful Open or
   written by the last successful Save of that document occurrence. It can
   be present on a dirty document and is not a hash of current in-memory
   edits or a fresh disk read. Take it from the existing 0122 recovery
   baseline, with its 16 MiB source bound. Digest availability is independent
   of the presence of a recovery copy and of recovery file publication or
   lock ownership. Imports report null. A failed Save does not advance the
   witness. Ordinary document state, the existing `withEnvironment` option
   and mutation replies retain their exact forms. Both opt-ins together,
   extra keys and ill-typed flags are invalid. No open document still returns
   null. Expose the opt-in through native and C# clients, the existing MCP
   document-state tool, and `scene document-state --with-source-fingerprint`.
   Older hosts can refuse the
   opt-in and still serve the original request on the same connection. Treat
   the recognized legacy parameter refusal as unsupported and keep other
   transport and protocol errors distinct.

2. **Keep occurrence and durable proofs separate.** The per-user record
   stores only scene scope, member GUIDs, the source fingerprint and local
   metadata. At creation the Worker binds all members to current live
   incarnations using a clean, saved document and a stable source witness.
   Check that the current ordinary source file's bounded bytes match the
   host witness for creation and for cross-open binding. Use the verified
   file handle to resolve scope and sample bytes, with boundary checks and
   reobservation before relying on the sample. A sample failure prevents a
   durable bind. This read conveys no write or launch authority and happens
   on explicit store/restore work.

   Within that document occurrence, identity comes from uninterrupted live
   incarnations. Edits to names, transforms, properties or order do not
   replace a row. Destroy/recreate, event continuity loss or an unverified
   rebuild cannot recover eligibility by comparing GUIDs alone. For an
   existing durable record in a later occurrence, require a clean document
   whose opening observation the Worker verified before any authoring
   revision advance in that occurrence. Match the original source witness,
   scope and every member under the new stable view, then bind its live
   incarnations. An attached document without this opening evidence can
   obtain it through the normal guarded Reopen. A known member replacement
   invalidates that record for the rest of the Editor process. Local rename
   retains that invalidation. No old record is automatically rebased after
   Save or a source change.

3. **Use the existing publication boundary.** Reuse the Worker authoring
   observations, 0158 projection checks and UI intent checks. Publish a
   complete set once via ordinary selection and overlay. This is read
   validation against an observed snapshot. An external process may still
   write after the final observation. Existing batch edit revision guards
   continue to protect later writes.

## Consequences

V1 can reopen an unchanged saved scene while refusing ambiguous rebinding
after a source change. Saving unrelated edits may invalidate a set for a
later reopen. Live restores can still work before closing when each member's
incarnation remains verified. A byte-identical source accepted on a later
process start denotes the same persisted snapshot. The contract supplies no
historical detection of a byte-identical offline replacement. Older hosts
retain their editing behavior and lack the durable selection capability.

The SDK/CLI/MCP change is a bounded optional read. Named sets remain per-user
Editor data. Recovery bookkeeping and the file format of a scene stay as
they are.

## Alternatives considered

Persisting GUIDs alone would accept an observed live replacement if the
Editor rebound them. Persisting matching names, paths or component shapes
could still accept a look-alike. Hashing only the live path in the Editor
could associate the current file with an older document already loaded by
the Runtime. Adding persistent incarnation IDs would change the scene
format and authoring identity rules. The retained source witness uses
existing authority and gives V1 an explicit fail-closed cross-open limit.
