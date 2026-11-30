# Spec 0161 Windows evidence

The fixture is a synthetic storefront with a wall, nested window frame and
awning. Copy the initial or updated glTF and geometry buffer to
inbox/storefront/source.gltf and inbox/storefront/mesh.bin and copy the
textures directory beside them. The updated fixture reorders source tables,
retains the original stable keys and changes the visible awning geometry.
It also adds a part available to future placements.

The material readback records the frozen masonry recipe, the derived map
GUIDs, the catalog edges and the cooked texels. All 13 original records
retained their GUIDs. The updated producer has 14 records. The packed map
sample is RGBA (0, 68, 186, 255), with roughness 0.66 × 68/255 and metalness
0.37 × 186/255. The source +Y normal channel and sRGB base samples are
copied without a channel remap.

| Original geometry | Compatible update |
| --- | --- |
| ![Original Runtime frame](before.png) | ![Updated Runtime frame](after.png) |
| [Original Editor window](before-editor.png) | [Updated Editor window](after-editor.png) |

Both windows were captured at native 96 DPI. Both Runtime PNGs are 960 ×
540, with identical view and projection matrices, exposure and light
reports. There are 2,011 changed pixels in the awning region, bounded by
(409, 122) to (498, 187) with an exclusive right and bottom. The Windows
test exercised one Undo and one Redo after adding the storefront, then
saved a moved placement and a deliberate awning material override. The
saved node GUIDs, hierarchy, local and world transforms, mesh bindings and
material references all matched after reopening.

- [Frame comparison](capture-comparison.json)
- [Placement and binding readback](placement-readback.txt)
- [Frozen typed output readback](typed-output-readback.json)
- [Runtime import and reimport receipts](runtime-workflow.json)

## Independent launch and recovery

Saved Scenes built the saved copy of the placed document, then launched a
separate Editor. The same node GUIDs, hierarchy, transforms and bindings
were read back. Its fixed image is pixel-identical to the reopened updated
generation. The first stale configuration refusal is retained.

The Editor displayed the missing masonry normalTexture diagnostic and
the relative PNG URI. The corrected retry published with no change to the
running catalog snapshot. A separate Windows probe locked a private
generation before final publication. Resume succeeded with the original
registered GUID and PNG after the inbox PNG was made invalid. Activation
refused a copied v11 generation with a same-timestamp PNG modification and
accepted the intact generation. The older Runtime opened v10 and refused
v11 in the same profile. Older configure refused the v2 producer envelope.

- [Editor missing-PNG and retry checks](import-editor-checks.json)
- [Independent Build/Open](saved-scenes-build-open.json)
- [Cold Editor window](cold-editor.png)
- [Cold Runtime frame](cold.png)
- [Cold scene and Vulkan checks](cold-open-checks.json)
- [Publication, Resume and corrupt activation](recovery.json)
- [Older Runtime comparison](older-runtime.json)

## Performance

The formal Bistro result on the clean Release production candidate
22e8f4ead805 is pass. CPU active time is 2.0205 ms against 2.0407 ms,
a reduction of 0.99 percent. The committed baseline and policy were used.

- [Applicability](performance-applicability.json)
- [Original verdict](performance-verdict.json)
- [Measured executable SHA-256](performance-binary-hash.json)
