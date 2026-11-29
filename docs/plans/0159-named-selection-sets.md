# Plan 0159 — Named Selection Sets V1

- **Spec:** [Spec 0159](../specs/0159-named-selection-sets.md)
- **Status:** Approved
- **Author:** Codex
- **Joint Human Review:** J1–J4, Spec 0159, this Plan and ADR-0201 approved for `9d22f3c0` in [PR #481](https://github.com/slmao/Atlantis/pull/481#issuecomment-7259528866). Maintainer merge `6c4a5701` satisfied the implementation prerequisite.

## Objective

Deliver per-scene named groups with atomic local mutations and complete-set
restore through the existing selection path. Use the approved source
identity fence to reopen one saved Bistro terrace group safely.

## Milestones and dependencies

1. **S1 — Joint review.** Decide J1–J4 and record human approval. The design
   PR must be merged by a maintainer before implementation begins.
2. **S2 — Shared source witness and local library.** Expose and test the
   opt-in document witness. Add the bounded local store and same-source
   validation. Preserve the original clients and document replies.
3. **S3 — Editor lifecycle.** Add the Hierarchy Actions entry, bind current
   members and wire save, rename, delete and whole-set restore. Reuse the
   Worker observation, projection and selection paths. Exercise expiry and
   UI-state protections before Windows acceptance.
4. **S4 — Verify and deliver.** Verify both Windows profiles and relevant
   client, UI and release checks. Include native PNGs, GUID and state
   readbacks, limitations and the performance applicability result in the
   implementation PR. Maintainer final review and merge follow.

## Files and modules expected

| Area | Scope |
| --- | --- |
| `src/connection/include/atlantis/connection/authoring_connection.h`, `src/authoring/src/authoring_session.cpp`, `src/remote/src/{codec.h,codec.cpp,remote_server.cpp,remote_client.cpp}` | Expose the existing retained fingerprint via additive document-state opt-in. Keep the Authoring/Runtime and recovery ownership boundaries. |
| `src/cli/src/{invocation.cpp,command_layer.cpp}`, `src/csharp/Atlantis.Gameplay/{Authoring.cs,Remote/AuthoringSession.cs,Remote/AuthoringCodec.cs}`, `src/mcp/Atlantis.Mcp/{ToolRegistry.cs,ToolSchemas.cs}`, `docs/architecture/remote_protocol.md` | Equivalent opt-in in the shared clients, strict legacy compatibility and protocol reference. |
| `src/editor_app/Atlantis.Editor/{MainWindow.cs,MainWindow.Menus.cs,MainWindow.NamedSelections.cs,EditorSession.cs,NamedSelectionStore.cs,RenderLookStore.cs}`, `src/editor_app/Atlantis.Editor.Model/NamedSelection.cs` | Local scope, store, shared witness validation, UI and selection settlement. A narrow reusable scope helper may expose the existing verified file handle for the digest sample. |
| Existing contract tests in `tests/{authoring,remote,cli,csharp}`, `src/mcp/tests/Atlantis.Mcp.Tests` and `src/editor_app/tests/Atlantis.Editor.Tests` | Shared wire, local storage, Worker races and Windows native verification. Use a disposable saved fixture and existing evidence capture path. |
| Spec/Plan 0159, ADR-0201, Spec registry and `docs/images/0159-named-selection-sets/` | Approval, navigation and native evidence. |

## Joint decisions

| Decision | Recommendation |
| --- | --- |
| J1 — Local scope and operations | Approve the per-user, per-source hand-authored library, 16 sets and 2–64 members, names, explicit restore, and local rename/delete. |
| J2 — Member proof | Accept ADR-0201 and the opt-in shared source witness. Approve clean saved creation, live row continuity and exact saved-snapshot rebinding after reopen. A changed snapshot may require explicitly saving the group again. |
| J3 — Whole-set publication | Approve all-or-none restore, the existing filter and viewport protections, no implicit Apply, and draft and stale-result guards. |
| J4 — Verification and authorization | Approve the Windows 100% standard and compact workflow and applicable final gates. One joint approval and maintainer merge authorize S2–S4, in-scope fixes, applicable verification and a review-ready implementation PR. |

## Verification checklist

- [ ] **Shared witness and compatibility (R1–R2).** Prove original replies,
  legacy hosts and clients, exact opt-in parsing, canonical digest
  validation, null or unopened outcomes, imported refusal in Editor, dirty
  document distinction, failed Save, and scope/digest changes on Save or
  Reopen. Check native Remote, CLI, SDK and MCP. Confirm the witness is
  available when its input is valid and no recovery copy exists.
- [ ] **Local store (R1).** Exercise save, case-insensitive duplicate refusal,
  rename, confirmed delete, standard Unicode and invalid encoding, member and
  file bounds, corrupted or unsupported files, concurrent writers and
  replacement failure. Verify unchanged prior bytes on failure and scope
  isolation across Save As and another checkout. Use a disposable store.
- [ ] **Restore settlement (R2).** Test successful exact membership, known
  missing or same-GUID replacement, unverified source or changed snapshot,
  attached or stale observation, and a late reply after a newer selection,
  document, projection, filter, visibility or library revision. Test active
  draft protection, filtered/hidden members and failed or pending Apply.
  Check that refusal preserves the full selection and produces no authored
  change or edit history. Keep the existing pick-lock behavior.
- [ ] **Windows 100% Bistro (R1–R2).** Start a disposable hand-authored Bistro
  terrace with the existing 0131 viewpoint and 0158 furniture rectangle. In
  `1400 × 860` and `1060 × 700` client areas, box select the table and
  chairs, save a named set, pick the awning and explicitly restore. Compare
  exact member GUIDs, selected rows, common Inspector count and viewport
  outline. Preserve native PNGs of the named set/awning state and the
  restored group in each profile. Reopen the unchanged saved scene, verify
  the set is still listed, and restore it explicitly. Delete one saved member
  and settle the projection, select the awning, then try the same set.
  Verify a missing-member diagnosis, the original awning selection and zero
  additional authoring/Apply/history changes. Verify rename and delete using
  a separate set or after the failure check.
- [ ] **Release gates.** Build and run affected managed and native clients,
  focused authoring and Editor suites, and applicable Vulkan, image,
  Android-build and performance checks. Evaluate the final diff with the
  repository's performance applicability command. Reuse earlier evidence
  only with matching relevant inputs. Keep actual counts, build revisions
  and reasoned N/A results in the implementation PR.

## Implementation evidence

[Windows 100% native captures and readbacks](../images/0159-named-selection-sets/README.md)
record both window profiles, the whole-set and refusal paths, and the live
compatibility check. The implementation PR records the applicable build
and release gates.

## Rollback and completion

Revert the UI, local store and optional shared read together. The personal
library remains dormant and the scene source has no migration. Apply the
[Definition of Done](../process/definition-of-done.md) in the implementation
PR. Maintainer review and merge remain explicit.
