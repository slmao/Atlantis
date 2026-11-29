# 0159 — Windows named selection acceptance

Windows reference workstation, AMD Radeon RX 7900 XT, Vulkan SDK 1.4.357.0.
Both Editor client areas were verified at 96 DPI (100%). Captures are native
desktop pixels with non-client chrome. The Runtime viewport within each
profile used the same 0131 Terrace camera and physical 512 × 288 extent.

| Client area | Named set listed after picking the awning | Exact table and chair set restored | Readbacks |
| --- | --- | --- | --- |
| 1400 × 860 | [Native PNG](standard-awning.png) | [Native PNG](standard-restored.png) | [25 checks](standard-checks.json) |
| 1060 × 700 | [Native PNG](compact-awning.png) | [Native PNG](compact-restored.png) | [25 checks](compact-checks.json) |

The native mouse gesture used the 0158 rectangle from (202, 178) to
(224, 201). A separate ordinary raycast identified the awning at viewport
pixel (102, 63) before the native click. The checked group was
`64f94ec6-4ce3-8c07-bcef-49577cc7a2ca`,
`64f94ec3-c9e3-8c07-bcef-49577cc60f32` and
`64f94eca-d2e3-8c07-bcef-49577cca2c7a`. The awning was
`3fe35ed7-7733-8bdf-8475-c9c83397143f`. The Hierarchy selected-item
collection and Inspector count agreed with the group, and the existing
viewport outline was visible. The compact library also shows records
created by earlier fixture runs.

The disposable saved source retained SHA-256
`5c197e53ba31cef9e0492b259de72de00d67ccab4bc8a4ccb8515ddde4721738`.
Restore preserved document revision, projection generation, camera intent
and Undo availability. The same groups were available after guarded Reopen
and restored after an explicit Apply settled the reopened projection.
An external delete without Apply caused a projection refusal. After Apply,
the missing member still caused whole-set refusal, preserving the awning and
the document and Apply state. Both runs also verified filter and draft
protection, case-only rename and confirmed delete. Each run also checked
that an obsolete document, row observation, viewport policy or projection
stamp cannot pass the Worker consumption guard. The independent native
awning click retired the previous selection intent.

The initial compact layout expanded the Hierarchy Actions area enough to
hide visible tree rows. Opening Named Selections now collapses that area.
A separate harness correction recalculated native button coordinates after
the filter status reflowed. The final runs used both corrections. Validation
logs show the Khronos layer on the instance and device with no validation
warnings or errors.

The current native CLI read the exact saved fingerprint. An older CLI read
the current Runtime with the original request. The older Runtime refused
the new option and then served the original request on the same connection.
The current CLI classified the refusal as `Unsupported`. The raw current
host check also exercised false, non-boolean, mixed and surplus options.
