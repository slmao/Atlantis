# Bistro Deferred depth-of-field verification

The Windows candidate extends the 0173 gather to Deferred. The approved design is [Spec 0181](../../specs/0181-windows-deferred-depth-of-field.md), [Plan 0181](../../plans/0181-windows-deferred-depth-of-field.md) and [ADR 0228](../../adr/0228-deferred-depth-of-field-composition-and-budget.md). Manual image review is pending.

## Locked scooter close-up

[Full frames](close-up.jpg) · [Sample crops](sample-regions.png) · [Linear-HDR measurements](picture-metrics.json)

The comparison uses the [original 691 × 343 camera](../0173/settings.json) with a 19.2647° vertical FOV, +2.25 EV, 6.0 m focus, 0.15 m⁻¹ transition and 1.32 px radius. The four Atlantis arms use the same authored Blend fixtures. AO, TAA, Bloom, shadow grade and LUT are Off for this comparison. The Unity visual target is `D:/BistroUnity/Logs/RenderDoc/Bistro-GameView-DX11.rdc`. The HDR witness compares Unity E36441 and E36621 at the same pre-exposure.

| Route | Far door and arch, edge / mean Y | Far wall, edge / mean Y | Paint highlight and in-focus handlebar |
| --- | ---: | ---: | --- |
| Unity recorded DX11 | −23.29% / −0.45% | −19.53% / −0.60% | Reference |
| Atlantis Vulkan Forward | −18.97% / −0.10% | −23.15% / +0.02% | 49 and 1,590 pixels exact |
| Atlantis Vulkan Deferred | −18.95% / −0.10% | −23.13% / +0.02% | 49 and 1,590 pixels exact |

The two Atlantis rows compare HDR immediately before and after opaque DoF. In each route the DoF Off opaque HDR and the DoF On input match exactly, as does D32. Sky RGB is unchanged through the gather. The Unity doorway remains softer and a thin sharp fringe persists at the focus-depth discontinuity. Transparent edges are composited after the gather.

| Vulkan frame | Opaque HDR | Gather | Blend completion | Output |
| --- | ---: | ---: | ---: | ---: |
| Forward Off | E43541 |  | E47359 | E47374 |
| Forward On | E43544 | E43561 | E47391 | E47405 |
| Deferred Off | E35135 |  | E38968 | E38983 |
| Deferred On | E35137 | E35152 | E38985 | E39000 |

The raw `.rdc` files, replay outputs and Vulkan logs are under `C:/atl181-evidence/production`. The four arms are in the `close-forward-d0`, `close-forward-d1`, `close-deferred-d0` and `close-deferred-d1` directories.
