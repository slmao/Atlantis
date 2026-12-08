# Windows opaque probe fixture inputs

Use `deferred_opaque_probe.json` with the published Bistro scene and the parent
[02/04 camera registration](../../../../docs/images/0175/captures.json). The
scene copies preserve geometry, lights and camera settings unless the fixture
explicitly replaces the light list. The recorded source and cooked digests
identify the exact prepared copies used for the measurements.

The small `*.scene.txt` fixtures use built-in scene meshes and materials. To
cook them into a disposable copy of the Bistro benchmark catalog, give the
scene the Bistro benchmark GUID `c446c084-75ac-8ccb-90ef-b4c13ec25ac0`. Keep the
original catalog for restoring the published Bistro afterward. The three test
mask materials use GUIDs `77777777-0000-4000-8000-000000000064` through
`77777777-0000-4000-8000-000000000066` in filename order. The AO controls use
material GUID `77777777-0000-4000-8000-00000000006e`. Their AO input uses GUID
`77777777-0000-4000-8000-00000000006f` and a 4×4 RGB UNORM texture filled with
(64,64,64), with logical catalog source `content:texture_probe/occlusion.png`.
Use the AO material variant matching the scene being cooked.

The [verification report](../../../../docs/images/0177/README.md) gives the
capture commands, measured sample pixels and the exact accepted inputs.
