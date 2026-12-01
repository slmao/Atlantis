# Spec 0164 — Bistro visual fidelity in the Windows Editor

- **Status:** Draft
- **Author:** Codex
- **Created:** 2026-12-02
- **Related Plan:** [Plan 0164](../plans/0164-bistro-editor-fidelity.md)
- **Approval:** Pending joint review
- **Related ADRs:** None for this proposal. See Architectural Impact.

## Objective

Deliver an editable Bistro project whose daytime exterior, nighttime exterior and dining room a reviewer can open, navigate, compare with the supplied references, edit, save and revisit in the Windows product Editor. The proposed target is at least 80 points out of 100 **on each of four views**. The first deliverable is a single daytime street-corner scene that another person can open and judge.

## Starting evidence

The official distribution offers FBX/Falcor exterior, interior and interior-with-wine content. Atlantis already builds a pinned RTXDI glTF conversion with DDS textures, a separate camera/light overlay and a content-gated image regression fixture. A read of the locally pinned glTF found 5,908 nodes, 551 meshes, 254 materials and no cameras. Its node names include interior chairs, wine glasses, bottles, awnings and the front banner. Presence of these nodes establishes candidates for inspection. The rendered coverage of the dining room still needs verification. [ORCA gallery and dataset](https://developer.nvidia.com/orca/amazon-lumberyard-bistro) · [Asset provenance and attribution](../../tools/content/bistro_source.provenance.txt) · [Bistro assembly](0046-bistro-finale.md)

The two historical 0131 captures already show the corner, scooter, awnings, tables and shopfront. Against Exterior 1, the street capture includes more upper facade, less sunlit paving and weaker cast-shadow separation. Against Exterior 2, the terrace shows more of the interior through the right pane and less bright street beyond the tables. Those captures used a saved copy with Studio environment, 0 EV, one directional light and 59 point lights. The built-in Bistro starts with a night overlay and no environment. A new capture must identify which scene and environment was actually drawn. There is no current four-view score. [Calibrated reference views and Windows evidence](https://github.com/slmao/Atlantis/pull/426) · [Bistro overlay](../../assets/bistro/bistro_overlay.scene.txt) · [Environment activation](0150-scene-environment.md)

## R1 — Reference views

| View and primary ORCA still | Landmarks and appearances to match |
| --- | --- |
| Day street corner · [Exterior 1](https://d29g4g2dyqv443.cloudfront.net/sites/default/files/akamai/Bistro_Exterior_1.png) | Place the scooter between the curb and green corner frontage, match the red awning span and the foreground lamp. Read the sunlit cobbles, curb shadow and shaded shop as distinct surfaces. |
| Day terrace · [Exterior 2](https://d29g4g2dyqv443.cloudfront.net/sites/default/files/akamai/Bistro_Exterior_2.png) | Seat-height view along the tables. Match the foreground tabletop edge, awning diagonal and opening onto the bright street. Preserve the spacing of the chairs under the canopy. |
| Night corner · [Bistro Night](https://d29g4g2dyqv443.cloudfront.net/sites/default/files/Bistro_Night.png) | Match the corner, scooter and street lamps. Read warm pools of light against cooler ambient light, colored bulbs along the strings and broken highlights on the paving. |
| Dining room · [Interior 1](https://d29g4g2dyqv443.cloudfront.net/sites/default/files/akamai/Bistro_Interior_1.png) | Match the curved bar on the left, pendant line and foreground table against the red wall. Preserve the distinction between wood, metal fittings, wine glasses and the bottle shelves. |

Use Antonio Pons Herrero's GDC 2017 artwork to resolve material detail. In **Bistro 01** the blue scooter, painted green sign and red fabric read separately in sunlight. **Bistro 06/07** show cool glints broken up by cobblestone joints, paint highlights on the scooter and warm lights under the canopy. **Bistro 04** shows the awning seam and shadow across the red fabric beneath the sign. Compare like lighting conditions and keep the named ORCA frame as each shot's composition reference. Keep external art linked and credit the two asset sources when sharing Atlantis renders. [Artist's gallery](https://aqathe.artstation.com/projects/DVNXe) · [Asset credits](../../tools/content/bistro_source.provenance.txt)

## R2 — Proposed visual acceptance

Use a human art review of ordinary, overlay-free viewport captures. At first capture record the primary still, three landmarks, pose, lens, physical extent (proposed 960 × 540), scene revision, effective environment, lights and exposure. Show the full reference and full Atlantis image side by side at the same display scale with aspect preserved. Document visible discrepancies in framing. External stills have unknown exact camera, exposure and color transform. Keep the accepted framing fixed across subsequent lighting and material comparisons.

| Dimension | Weight | Inspect across each whole view |
| --- | ---: | --- |
| Composition, scale and prop placement | 25 | Relative size, position, silhouette and occlusion of the three named landmarks |
| Light, shadow and depth | 30 | Direction, contrast, contact and separation of foreground, canopy or room, and background |
| Materials and texture response | 25 | Color, surface relief, roughness, reflections and transparency on the named surfaces |
| Exposure, color and atmosphere | 15 | Bright and dark detail, warm/cool balance, fog and light bloom |
| Fine detail | 5 | Readability of signage, thin geometry, leaves, bulbs or glassware at the agreed extent |

For each dimension the reviewer selects 0–5. Zero means missing, one means barely identifiable, two means recognizable with major errors, three means the overall read matches with conspicuous errors, four means a close match with localized discrepancies, and five means no material discrepancy at review size. Sum each weight times its rating divided by five. Keep each scorecard and the specific deductions beside its image pair. A missing required view remains incomplete. Pixel-difference tests continue to compare Atlantis with its approved Atlantis goldens.

## R3 — Deliver and retain the scene

The two daylight shots share the same saved appearance. Preserve a distinct night appearance and record how to restore it. Supply the editable scene sources or a reproducible assembly from the pinned assets, identifiers of the dependencies, and the camera values needed to recreate the four views in a fresh workspace. A local bookmark or a capture alone cannot supply the project. Verify that a normal Editor edit survives Apply, Save and reopen, and that a short move away and back shows the surrounding 3D scene.

## R4 — Develop missing capabilities against a shot

For a lost scoring item, identify the view and surface, show one controlled before/after using available controls, and identify the smallest missing behavior and its owner. Prioritize work by points at stake, shared use across shots and dependency order. Recheck both daylight shots after a common scene change. A new asset input, Editor capability or rendering behavior gets its own scoped review wherever the existing contracts run out.

## Architectural Impact and scope

None for the proposed content and review workflow. It uses the existing Vulkan renderer, hosted viewport, authoring and capture surfaces. RenderGraph work, new importers, rendering algorithms, public APIs, data formats or dependencies require a follow-up Spec/Plan and applicable ADR. The original gallery's AA and transparency techniques are context for evaluating visible defects. This milestone makes no algorithm selection. Windows Editor owns the visual acceptance exercise. Shared-engine changes retain their applicable Android and regression obligations.

## Verification and review decisions

[Plan 0164](../plans/0164-bistro-editor-fidelity.md) maps R1–R4 to reproducible project and image checks. Joint review should settle the four primary views, per-view threshold and weights, and the proposed use of distinct day and night appearances. Exact reference lighting, full interior asset coverage and which deficiencies survive content tuning are open empirical questions.
