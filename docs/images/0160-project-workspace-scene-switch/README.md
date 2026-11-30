# Spec 0160 Windows evidence

The native runs used Windows 10 build 19045, 100% display scaling (96 DPI), an
RX 7900 XT, Vulkan SDK 1.4.357, .NET SDK 10.0.113 and Visual Studio 18 x64
Debug Runtime builds. The test host displays the production Editor window and
embeds real Runtime children. The Editor used the default per-user receipt
directory and a single trusted checkout with disposable saved scenes A and B.
The native source and asset build recipe match the approved main merge
`9850f60c`. The native fixture checkout was frozen at `606f52b0` while the
managed Editor was rebuilt separately.

## Native admission

[Windows staging results](native-staging.json) cover the process and parent
HWND, editable source fingerprint, document occurrence, native input and picked
entity before and after cancellation. The [Vulkan layer log check](native-staging-vulkan.txt)
shows the validation layer loaded for each completed launch. The
[cross-process cleanup result](cleanup-peer.txt) verifies the attempt pin.

## Same-window round trip

Tested on managed Editor revision `83e4f0e6`. Two explicit setup Builds added
two CMake configurations and two CMake build invocations. The run verified the
same top-level Editor HWND at every hop and checked the new Runtime's scene
GUID and editable document. Timings use a monotonic clock from Open Here through
the editable-document readback. The CMake columns count the top-level configure
and build invocations logged by Saved Scenes.

| Hop | To editable | Runtime PID | Configure | Build | Native screenshot |
| --- | ---: | ---: | ---: | ---: | --- |
| Open A | 11,941 ms | 7404 | 0 | 0 | [Scene A](01-open-a.png) |
| A → B | 11,529 ms | 2948 | 0 | 0 | [Scene B](03-scene-b.png) |
| B → A | 11,370 ms | 15512 | 0 | 0 | [Back in A](04-return-a.png) |

Cancel preserved A's Runtime, dirty document, draft, caret and Undo.
[The screenshot](02-cancel-draft.png) shows the restored Position focus.
The controlled B startup failure kept A and Recent intact. A accepted a new
rename and Undo after that failure. [Failure screenshot](05-open-failure.png)
and [Editor events](round-trip-editor-events.txt).

[Round trip assertions](round-trip.json) preserve the first save-branch
failure. The test submitted a second edit before the Hierarchy had observed the
successful Undo. The guard rejected that stale input. The retry waits for
the live name and Hierarchy to agree before editing again.

## Save, explicit rebuild and reopen

The retry used Editor revision `992f54a7` and reused the verified B receipt
from the round trip. A fresh setup Build supplied A's proof. The entire save run
used Editor HWND `36308652`. [Assertions](save-and-reopen.json) and
[monotonic timings](save-and-reopen-timings.json) record the following.

| Operation | Elapsed | Configure | Build |
| --- | ---: | ---: | ---: |
| Save A and switch to B | 11,417 ms | 0 | 0 |
| Explicit Build of saved A | 362.42 s | 1 | 1 |
| Open Here from the rebuilt A | 11,534 ms | 0 | 0 |

The 11,417 ms save hop includes 62 ms to present the leave prompt. The
rebuild duration includes configure, compile and receipt verification. The
prior A receipt was refused with a [specific rebuild reason](06-build-required.png).
The cold Runtime and the [new Inspector](07-saved-a.png) returned
`Workspace A saved after switching`. [CMake process records](cmake-invocations.txt)
show the actual process arguments and exits for each setup Build and rebuild.

## Other verification

- [Editor and Saved Scenes suite](editor-suite.txt) passed 992 checks.
- [Guarded Save](guarded-save.json) covers a refused write, a lost receipt
  after the write and a successful reconciliation without replaying Save
  or starting the destination.
- [Switch settlement](switch-settlement.json) covers an external edit
  during launch, a close request with a live candidate, the original
  pending Apply, process cleanup and the already-open no-op.
- [Receipt verification](receipt-verifier.txt) checks the single durable
  receipt after restart, checkout and managed-root isolation, and rejection
  for changed registration, assets, configuration, Runtime and sidecar
  output. Restoring the exact test inputs makes the proof usable again.
- The [retained proof regression](retained-proofs.txt) covers active A,
  eviction of inactive B, failed Build admission and external supersession.
  The [pre-fix run](retained-proofs-before-fix.txt) preserves the failed assertion.
- [Package policy](editor-packages.txt) passed. The candidate diff
  [did not select the performance gate](performance-applicability.json).
  The renderer, shader sources and golden inputs match main.
- Initial failures remain in this directory. They include
  [CMake version discovery](initial-cmake-receipt-failure.txt),
  [keyboard routing](initial-keyboard-routing-failure.txt),
  [recovery decision settlement](initial-recovery-admission-failure.txt) and a
  [dependency download error](dependency-download-cmake.txt). The
  [original-log archive](original-logs.zip) retains the original bytes.
