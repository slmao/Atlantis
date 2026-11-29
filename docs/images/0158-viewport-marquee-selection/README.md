# Spec 0158 Windows evidence

## Native input checkpoint

Windows at 96 DPI and 100% scaling. The original native capture shows the
selection rectangle over the embedded Bistro Runtime. The pointer target at its
edge is the Runtime child. Escape retires the rectangle and keeps the original
selection and edit history. Ordinary pick, Gizmo publication and orbit still
work afterwards. The checkpoint ran before the shared Runtime query was added.

- [Original native preview](s2-native-preview.png)
- [Checkpoint results](s2-native-checks.json)
- [Follow-up native smoke with the shared Runtime read](shared-selection-smoke.json)

The follow-up smoke used the imported Bistro scene for ordinary pick and orbit.
The movement acceptance uses a disposable hand-authored Bistro source.

## Bistro Terrace selection and group movement

Both profiles used the 0131 Storefront Terrace pose, lens and 16:9 aspect.
The 512 × 288 physical drawable fit both Editor windows at 100% scaling.
The fixture was a disposable saved Bistro copy with the original geometry and
GUIDs. Its scene SHA-256 was
`5c197e53ba31cef9e0492b259de72de00d67ccab4bc8a4ccb8515ddde4721738`.
The Runtime fixture build enabled the existing saved-scene slot. It used the
same Runtime implementation as the ordinary Bistro build.

| Window client area | Native preview | Native selection | Results |
| --- | --- | --- | --- |
| 1400 × 860 | [Drag in progress](standard-preview.png) | [Three selected rows and group Gizmo](standard-selection.png) | [Checks](standard-checks.json) · [Expected set](standard-expected.txt) · [Positions](standard-movement.txt) |
| 1060 × 700 | [Drag in progress](compact-preview.png) | [Three selected rows and group Gizmo](compact-selection.png) | [Checks](compact-checks.json) · [Expected set](compact-expected.txt) · [Positions](compact-movement.txt) |

The pre-recorded rectangle was (202, 178) through (224, 201) in both profiles.
The pre-existing bounds query and camera projection established the independent
membership expectation.

| Mesh node | GUID | Projected center (physical px) | Expected |
| --- | --- | --- | --- |
| Chair | `64f94ec6-4ce3-8c07-bcef-49577cc7a2ca` | 214.398, 183.492 | Selected |
| Chair | `64f94ec3-c9e3-8c07-bcef-49577cc60f32` | 208.287, 196.912 | Selected |
| Table | `64f94eca-d2e3-8c07-bcef-49577cca2c7a` | 212.528, 193.558 | Selected |
| Imported prop mesh | `64f9534e-59e3-8c07-bcef-49577ea2b3dc` | 220.481, 184.861 | Excluded by hide |
| Imported prop mesh | `64f9534e-57e3-8c07-bcef-49577ea2b166` | 216.397, 182.083 | Excluded by pick lock |

A separate client received `NotOwner` after the Editor published its policy.
Escape kept the locked preselection and empty Undo state. The native release
matched the exact three-node set in both widths. Hierarchy and the common
Inspector followed the selection. A single native Gizmo drag advanced the
document revision by one and moved all three targets. The excluded meshes kept
their positions. A single Undo restored the before values exactly and left
only Redo available.

The pre-checkout imported Bistro smoke exercised selection without group editing.
That provenance intentionally disables the existing group Gizmo. The accepted
movement results above come from the disposable hand-authored scene.
