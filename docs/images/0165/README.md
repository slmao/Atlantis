# Bistro terrace rightmost glass pane

Windows Release runtime and CLI built from main at `f187d98ca929a069f5fe0a9b13729a9f0bb248b6`. Captures use a disposable editable copy of the delivered day scene. The reference is NVIDIA's [ORCA Exterior 2](https://d29g4g2dyqv443.cloudfront.net/sites/default/files/akamai/Bistro_Exterior_2.png). Amazon Lumberyard Bistro, Open Research Content Archive, Amazon Lumberyard, July 2017, [CC BY 4.0](https://developer.nvidia.com/orca/amazon-lumberyard-bistro). The comparisons use crops, resizing and annotations.

## Frames and crops

[Reference, latest main and reopened comparison](terrace-frame-comparison.jpg) · [Window crop comparison](terrace-pane-comparison.jpg) · [Locked and shifted controls](terrace-pane-controls.jpg)

The marked opening is the rightmost storefront pane below the foreground globe, beyond the nearest vertical mullion. Reference crop (1535, 196)–(1918, 690). Locked Atlantis crop (1726, 190)–(1918, 681). Different crop bounds follow the same architectural opening in the two views. The final image is the restored scene following the controls. It has the same missing scene reflection as the baseline.

The baseline and independent reopened captures each match the delivered PNGs byte-for-byte:

| Camera | SHA-256 |
| --- | --- |
| Terrace | `df72ee56be1467e005c7f90d5e1d6a385935cd82aaf0b17e247649629c1995a2` |
| Street corner | `e47d10507f755f1ffe8cd41cd1d36699c729ea4ea59d24dbb65a3cfa82c0b64d` |

## Geometric and material attribution

- **Official FBX.** The storefront strip is present. Twelve front-facing glTF vertices across the three openings are within 0.188 cm of the FBX `Paris_Building_01_paris_building_01_bottom_4667` vertex set after unit conversion. Opposed layer `_4873` is about 1.70 cm from those vertices. Both connect to `MASTER_Glass_Exterior`, with diffuse, normal and specular texture connections. The supplied Falcor scene loads `BistroExterior.fbx` and `san_giuseppe_bridge_4k.hdr` at intensity 10. Those inputs alone do not establish the renderer or reflection technique used for the published PNG.
- **Atlantis import.** Node `64f946a1-99e3-8c07-bcef-495779a1cf03` comes from `Paris_Building_01_Bottom / Merged / subset_7`, glTF mesh 160 primitive 0. Its 52 triangles include several normal groups. glTF material 54, `LMBR_000006e_Glass_Exterior`, is a dielectric with transmission factor 0.9. The importer converts this input to Blend. The saved scene overrides the material with `cc85959b-5265-5dca-9128-e9eec8d3022b`, blue-gray tint, metallic 0, roughness 0.20 and factor Alpha 0.80. The GPU glass pick and isolated Alpha read 204/255 at (1890, 525) locked and (1766, 524) shifted. [Glass diagnostic contract](../../specs/0152-glass-material-diagnostics.md)
- **Through the glass.** With the environment unchanged, removing the one storefront glass Renderable makes the curtains, interior window and furniture clearer at both cameras. Straight rays from just past the target hit the neighboring `subset_6` backing geometry first. The control leaves that geometry and all interior scene content in place.
- **Environment.** A separately opened no-environment control retains the same camera, exposure, lights and geometry. It changes both diffuse and specular IBL. It confirms the scene's contribution from IBL, while the bound material family and [PBR IBL shader](../../../shaders/pbr_ibl/pbr_ibl.slang) identify the prefiltered global cube as the reflection source. At (1870, 395) the 9 × 9 displayed RGB median is (35, 33, 40) normal, (0, 0, 0) with IBL off and (55, 38, 39) with the pane removed. The IBL-off comparison cannot quantify specular in isolation.
- **Reflected scene.** At (1870, 395) and (1890, 525), reflected rays reach `Paris_Building_003` about 12.4–12.6 m beyond the pane. The corresponding rays after the side shift also reach that building and hit a different mesh subset. The hit points project to x −1261 to −1024 in the ordinary 1920-pixel views. Higher samples, including (1855, 340), hit the nearer canopy. The flipped mirrored-camera images show the barred arch and its motion relative to the opening. Their 8 m diagnostic near plane exposes the facade by omitting nearer parts of the scene. The per-pixel ray hits, rather than this diagnostic near plane, establish which blockers belong in the proposed production reflection.

The previous trial warped one horizontally reflected capture into a textured, alpha-blended emissive overlay on two quads, 8 mm forward of the fitted plane. It did not improve the delivered shot and was removed. Its imagery was tied to the locked view. The same pair of cameras in the present investigation demonstrates why an authored decal cannot supply moving architecture and blockers.

## Repeat the capture

Use the delivered source from `save_bistro_daytime_corner` and its locked `views.json`. The terrace camera position is (6.9179976, 1.362, 4.3198054) m, its vertical FOV is 0.676 rad, and near/far are 0.045/200 m. Shift +0.25 m along camera-right to (7.0851988, 1.3605007, 4.1339520) m without changing orientation or lens. Both views are 1920 × 1061. Keep EV +2.10, fog and Bloom off, directional direction (−0.44962326, −0.76432896, 0.4622123) and intensity 7.7. Environment `0b587353-1557-553b-9fab-fe8551f2ef97` is active except for the no-environment control. Use the existing directional capture at the settled Apply receipt for the normal frames, the glass diagnostic for Blend Alpha, and raycast for front/straight/reflected picks. Ordinary, no-environment, pane-removal and reopened runs preserve the original scene files. Successful controlled runs emitted no stderr.
