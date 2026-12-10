# Deferred AO R3 precision correction

The measured reference candidate is `bdb44a018beb3e62116be1d646a52cb7a77d1714`. The precision correction is `fe02209677676a5e5fc606f9eddfefd32a61bb62`. [Spec 0179 R3/R4](../../specs/0179-windows-deferred-ambient-occlusion.md#requirements) · [Implementation PR #524](https://github.com/slmao/Atlantis/pull/524).

## Reproduction and the first divergent operation

The unchanged build reproduces the 17 protected mirror HDR differences, two black-base emissive-witness differences, 315 sky differences and the 04 natural highlight from the original report. The mirror fixture has metallic 1 and no scene direct lights. Its indirect diffuse and emission are zero, so its visible radiance is IBL specular. The black-base emitter has zero indirect diffuse and no direct lights. It still has environment specular through the dielectric F0 and DFG lookup, so the original two differences do not isolate the emitted term. An additional fixture keeps material and camera placement and uses a black IBL with no direct lights to isolate emission while keeping Deferred AO admitted.

RenderDoc's AMD native disassembly shows the first divergent operation before depth position reconstruction, sky, direct lights or IBL. The Off pipeline doubles the inverse extent and evaluates `fma(pixelCenter, 2 × inverseExtent, −1)`. The old On pipeline needs `pixelCenter × inverseExtent` to sample AO and reuses that rounded vector in `fma(uv, 2, −1)`. The common SPIR-V lighting arithmetic is unchanged through this point. RenderDoc's software shader trace does not emulate this native contraction, so the values below are IEEE float32 reconstructions of the disassembled operations using the same fragment coordinates and inverse extent.

| Pixel in the opaque resolve | Off NDC X bits | Old On NDC X bits |
| --- | ---: | ---: |
| 720p mirror `(370,328)` | `bed79999` | `bed7999a` |
| 720p black-base witness `(493,278)` | `be6a6666` | `be6a6664` |
| 1080p bar `(1573,189)` | `3f23999b` | `3f23999c` |

At the 04 witness, metallic is 1, the indirect diffuse correction is zero and the emissive payload is zero. The GBuffer, main D32, shadow map, environment, LUT, camera uniform and resolve push constants match in both 04 captures. The environment's red maximum over all faces and mips is 464.25. With this pixel's `F0.r = 0.17578125` and the captured LUT's maximum components `1.0` and `0.86425781`, indirect specular red is at most 483. The old resolve differs by 3480 red, so most of that divergence is in direct specular. The smaller mirror and black-base witness divergences occur with no scene direct lights. Their remaining varying term is environment specular. Moving AO correction after HDR accumulation preserves the reproducer. Explicitly fusing NDC or fetching AO at the integer GBuffer address each restores the protected outputs. [Original input hashes](resolve-inputs.json) · [Correction receipts](r3-results.json).

The correction fetches the full-resolution visibility texel at the existing integer GBuffer address. The prior nearest sample selected that same texel. This keeps the AO response, material eligibility, shader layout and pass order and lets the AMD compiler emit the same NDC fused multiply-add as Off. The original Off shader artifacts remain byte-identical.

## Corrected candidate verification

| Protected witness | Original Off/On HDR pixels different | Corrected Off/On HDR pixels different |
| --- | ---: | ---: |
| Synthetic IBL mirror | 17 / 35,214 | 0 / 35,214 |
| Original black-base emissive witness | 2 / 33,650 | 0 / 33,650 |
| Pure emission with black IBL | Separate control | 0 / 33,650 |
| Synthetic Mask | 0 / 35,094 | 0 / 35,094 |
| Synthetic sky | 315 / 416,187 | 0 / 416,187 |
| 04 natural metallic-1 surface | 41 / 10,607 | 0 / 10,607 |

At 04 `(1573,189)`, the original Off / On HDR RGB values were `[19168, 3240, 164.25]` and `[15688, 2652, 134.375]`. Both corrected arms give `[19168, 3240, 164.25]`. The pure emission control has black RGB in the sampled prefiltered cube and no direct lights. Its resolved HDR exactly matches the material's recorded emission payload on every emissive pixel.

| Locked region | Forward HDR Y drop | Corrected Deferred HDR Y drop |
| --- | ---: | ---: |
| 03 planter base | 25.1796% | 25.1769% |
| 03 sunlit paving | 0% | 0% |
| 04 center stool foot | 4.2401% | 4.2378% |
| 04 open floor | 0% | 0% |

The 03 and 04 Off frames match the original candidate's opaque half values and final RGB8 exactly. Both preserve the original main D32 and AO visibility hashes. Forward controls are reused from the original candidate because its shader artifacts and path are outside the changed resolve; independent Windows default-Forward day recaptures were also compared. A fresh 720p screenshot ran Deferred with AO. The point-shadow control confirms all nine bindings with the new variant. Candidate captures are under `C:/atl179-r3/candidate/<view>-deferred-<state>/frame.rdc`. The ordinary and black-IBL synthetic captures are under the `terms` and `emission` view names. [R3 verification receipts](r3-results.json).

Both delivered default-Forward daytime views match the earlier baseline exactly. The no-receiver direct-only test's first pair of independent screenshots differed by one RGB8 pixel at `(1157,227)`. Both runs reported Deferred without AO allocations and used the same unchanged resolve module. The recorded rerun matched exactly for live opaque HDR, output input HDR, main D32 and independent screenshot RGB8. Retain the first pixel receipt and both rerun captures. The focused Vulkan headless Deferred test passed 110 assertions and the three-attachment and allocation cases passed 128. GPU image regression passed 159 cases with one skip. The active AO, isolated capture, point-shadow and regression logs contain no Vulkan validation errors or warnings. [Test and rerun receipts](r3-results.json).

## Performance and review disposition

The maintainer approved 30 paired timing runs for `fe022096` on December 10, 2026. The RX 7900 XT ran on logical processor 7 at 1920×1080, FIFO 60 Hz. The session discarded one 60-second 03 Forward Off preheat. Each timed run discarded 120 frames and measured 300. The five pairs for each fixture retained the original relative Deferred order. All 30 timed runs exited 0 and the session stopped at the approved count. Forward timings remain historical context. [Run receipts, individual pairs and pass scopes](r3-retiming.json).

| Fixture | Deferred Off GPU P95 median | Deferred On GPU P95 median | Paired whole-frame increment | Budget |
| --- | ---: | ---: | ---: | ---: |
| 03 Terrace and arcade | 12.372 ms | 14.674 ms | +2.294 ms | 3.10 ms |
| 04 Interior bar | 3.305 ms | 4.143 ms | +0.824 ms | 1.75 ms |
| 03 reduced main-depth control | 10.689 ms | 10.774 ms | +0.078 ms | 0.90 ms |

The increment is the median of the five paired differences in whole-frame `gpu_span_ms` P95. All three fixtures passed their R5 budgets. The raw series and process logs are under `C:/atl179-r3/retimed-pairs`. The original 50 timing runs remain attributed to `bdb44a01` in the [original verification archive](README.md#gpu-performance-and-formal-gate).

The maintainer approved reusing the formal default-Forward Windows gate **PASS, exit 0** from `bdb44a018beb3e62116be1d646a52cb7a77d1714`. The shader manifest comparison found exactly two changed binaries, the AO-enabled Deferred fragment modules `deferred_resolve_5` and `deferred_resolve_7`. The default Forward route, the default asset catalog, the formal policy and baseline hashes match the tested inputs. The corrected default-Forward daytime recaptures also match exactly. `--gate --applies` still selects the branch. The recorded PASS is the original receipt and the correction did not invoke another formal gate. [Original formal receipt](windows-gate-receipt.json) · [Original formal JSON](windows-gate.json) · [Reuse and shader provenance](r3-retiming.json).

The maintainer confirmed the file-list adjustment for `src/tools/shader_compiler/compile_and_validate.cpp` and accepted the corrected visual comparison. The confirmation and current performance disposition are recorded in [PR #524](https://github.com/slmao/Atlantis/pull/524).
