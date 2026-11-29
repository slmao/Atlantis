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

## Build and verification

The Windows release configuration used Visual Studio 18 x64, profiling with
Tracy off and the pinned Bistro input. Vulkan validation used the explicit
Khronos layer on the AMD Radeon RX 7900 XT. The native capture logs and Vulkan
test logs had zero validation diagnostics. The formal performance run is recorded below.

| Check | Result |
| --- | --- |
| Windows Release Runtime, Editor and shared clients | Build passed |
| CTest Runtime CPU | 446 passed |
| CTest Runtime GPU under Vulkan validation | 83 passed |
| Final focused Runtime marquee geometry and Vulkan cases | 11 and 30 assertions passed |
| CTest image suite | 154 passed, provenance diagnostic skipped |
| Native Remote | 90 cases and 2,301 assertions passed |
| Final-link CLI unit and Windows process tests | 60 cases and 2 cases, both suites passed |
| C# SDK codec and legacy refusal | 1,000 checks passed |
| MCP | 2,799 checks passed |
| Editor tests | 967 checks passed |
| Android arm64 Debug build and packaging | `assembleDebug` passed |

The final hosted smoke additionally confirmed a whole-request refusal on the
65th match and separate refusals for stale camera, drawable extent and policy
revision. It also covers short drag, out-of-bounds release, competing wheel and
right press, native pre-release capture loss and drawable reflow. A queued
Worker reply expired after a newer selection intent. A second queued reply
expired after the Worker observed a node destroyed and recreated with the same
GUID. The unchanged control reply was accepted. The focused Runtime Vulkan
fixture verified isolation, rejection before presentation of a new policy,
liveness of the original baked handle and the 32,768/32,769 scan boundary. See [shared-selection-smoke.json](shared-selection-smoke.json).

The Android build used the installed CMake 3.31.6 and NDK r29. Packaging used
the 107 cooked Windows inputs required by the existing Gradle task. The APK
SHA-256 was
`3feb0fb898c305ef3b983527ef02c97707c136f4345c7ff8ce04c2cdc3d44c74`.
An initial packaging attempt lacked the build directory override. A concurrent
attempt tried to hash a locked Windows test executable. A byte-for-byte copy
of the cooked inputs avoided that unrelated file. Gradle's SDK default CMake
3.22.1 then refused the project minimum. The passing build selected the
installed 3.31.6 with local settings only.

## Formal Bistro performance gate

The unchanged Release protocol returned `pass` on the clean production source
commit `6594441b554934309b2169cefd15c62a8c7cf93f`. The Runtime executable
SHA-256 was
`2d7bb7b4d1b5282364621a2eba71d05f264746590303e3fbbab60b9daa3cd504`.
The follow-up test and evidence changes did not change builds, runtime inputs,
or production source. The tested Runtime binary retained the same SHA-256
after rebuilding the focused test target.

`cpu_active_ms` was 2.1155 ms versus 2.0407 ms, up 3.67% against a 5% limit.
The original document is in [Bistro gate verdict](bistro-gate-verdict.json).
