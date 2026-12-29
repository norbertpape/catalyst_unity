# DeepSeek — Living Landscape with Sparse Vegetation

A view-dependent procedural landscape for Unity 6 / URP. Ground inside the camera frustum is frozen. Ground that has been out of sight is re-seeded and reshaped, with the new form blended into the old surface across a continuous transition band. Sparse low-poly conifers and shrubs grow on top — and are reinvented with the terrain when nobody is looking.

## Run it

1. Open `Assets/Scenes/DeepSeek.unity`.
2. Press **Play**. The edit-mode view already contains a transient preview of the initial terrain and plant scatter.
3. Move or turn the camera. The current scene contains the XR `[BuildingBlock] Camera Rig` and the custom relief values set outside this task; those changes are preserved. The landscape and vegetation react to whichever camera is rendering the view.

Where the optional orbit/free-look component is active, its controls are: left-drag orbit, right-drag look around, `A`/`D` orbit, `W`/`S` height, mouse wheel zoom, `Space` toggle auto-orbit, `R` reset, `H` hide HUD.

## How the landscape works

- **Domain** — 11 × 11 chunks, each 24 m square with a 16 × 16 cell mesh, covering 264 m × 264 m. The current relief settings produce low meadows rising into steep foothills and snow-covered ridges.
- **Stable in view** — every frame the camera's frustum planes test each chunk's conservative world-space AABB (with padding). A chunk intersecting the frustum is frozen: its recipe is not changed and its mesh is never rebuilt.
- **Reinvented out of view** — a chunk that is completely outside the frustum for `0.45 s` becomes eligible. Its previous recipe is replaced by a new deterministic xorshift seed, a new style (**Rolling**, **Ridged** or **Dunes**), and new frequency/amplitude scales. Up to six chunks are processed per frame. A chunk is reinvented once per disappearance; staying hidden does not cause repeated churn.
- **Continuous shared surface** — heights live in one global lattice, so adjacent chunks use the *same* samples along their shared edge. The mesh owns vertices/normals/triangles; the height field owns continuity.
- **Smooth hand-off** — all samples belonging to visible chunks plus a one-cell protection rim are frozen. New recipe heights are written only to mutable samples. A screened Laplace equation is relaxed (64 Gauss-Seidel passes) in a halo around the changed chunks:
  - the pull toward the new recipe is **zero at the frozen rim** and ramps smoothly to `shapeFidelity` over the `6 m` transition band;
  - values outside the mutable region stay fixed, so the new shape dissolves into the old terrain rather than ending at a cliff;
  - only hidden chunks whose samples changed are rebuilt. Visible chunks, including their normals, remain byte-for-byte untouched.

## Sparse vegetation

`SparseLandscapeVegetation` sits beside `FrustumRegeneratingLandscape` on **Procedural Landscape**. Every terrain chunk owns a matching vegetation chunk.

- **Species** — stylised flat-shaded low-poly conifers in deep-pine, blue-spruce and golden-larch palettes, plus rounded multi-lobe shrubs in sage-green and muted autumn-gold palettes.
- **Scatter** — each 24 m chunk has a 6 × 6 grid of candidate spots. A world-space density wave opens loose groves and clearings, then height, slope and clearing tests decide what survives. Candidates are rejected if they are too high, too steep, or too close to the open centre. Trees and shrubs use separate height limits and clearing radii.
- **Grounding** — every plant is placed from `GetHeightAtWorld`. Scale, aspect, yaw, a small tilt and brightness vary per plant. Tree foliage and shrub lobes use a vertex-colour gradient with sway weights stored in vertex alpha.
- **One draw call per populated chunk** — each plant prototype is expanded directly into a merged chunk mesh with flat normals and linear vertex colours. Empty chunks keep their renderer disabled.
- **Lifecycle tied to the terrain** — a visible chunk's vegetation is never rebuilt. When its terrain changes while hidden (new recipe revision) the scatter gets a new seed, species mix and arrangement. When only the smoothed terrain geometry changes, the same scatter is re-grounded onto the new surface. A chunk that remains in the frustum stays frozen through both paths.
- **Preview sync** — `FrustumRegeneratingLandscape.TerrainRebuilt` lets the vegetation preview refresh when the terrain is rebuilt in Edit mode.
- **Wind and rendering** — `DeepSeek/Living Vegetation` is a compact URP PBR shader with vertex colour albedo, main/additional light support, soft shadows, fog and a small weighted wind sway. The shadow-caster and depth-only passes use the same sway.

## Key files

| File | Purpose |
| --- | --- |
| `Assets/Scripts/DeepSeek/FrustumRegeneratingLandscape.cs` | Chunk lattice, visibility freezing, recipes, regeneration, seam solver |
| `Assets/Scripts/DeepSeek/SparseLandscapeVegetation.cs` | Species prototypes, deterministic scatter, chunk vegetation rebuilds |
| `Assets/Scripts/DeepSeek/LandscapeCameraRig.cs` | Optional orbit/free-look camera and HUD |
| `Assets/Shaders/DeepSeekLandscape.shader` | Height/slope-coloured URP terrain shader |
| `Assets/Shaders/DeepSeekVegetation.shader` | Vertex-coloured foliage/trunk PBR shader with weighted wind |
| `Assets/Shaders/DeepSeekSky.shader` | Dusk skybox |
| `Assets/Materials/DeepSeekLandscape.mat` | Terrain palette and thresholds |
| `Assets/Materials/DeepSeekVegetation.mat` | Vegetation smoothness and wind settings |
| `Assets/Materials/DeepSeekSky.mat` | Sky colours, sun direction and glow |

In Edit mode the generated `Chunk_*` and `Vegetation_*` objects are transient preview objects (`HideFlags.DontSave | HideInHierarchy`); they are not serialized into the scene. Play mode builds fresh runtime chunks from the same world seed and deterministic scatter timings.

## Tuning

Select **Procedural Landscape** and expand either component:

- **Frustum Regenerating Landscape**
  - *Terrain Domain* — chunks per side, chunk size, cells per chunk, origin.
  - *Landscape Character* — world seed, relief, noise frequency, basin floor, outer rise, valley relief factor, relief ramp, octaves, lacunarity, persistence.
  - *Frustum Regeneration* — enable reinvention, visibility padding, grace time, batch size, transition band, iterations, fidelity.
- **Sparse Landscape Vegetation**
  - *Sparse Scatter* — vegetation seed, candidate grid resolution, tree/shrub chance, golden larch and blue spruce share, autumn shrub share.
  - *Where Plants Grow* — tree line height, shrub line height, maximum slope for each, slope probe distance, clearing radii around the landscape origin.
  - *Instance Size* — minimum/maximum tree and shrub scale, maximum tilt.

Inspector changes rebuild the transient preview automatically. Vegetation is a child-like companion on the same root; no extra prefab or scene reference is needed beyond the vegetation material.

## Verification performed in Play mode

Tested with a temporary camera at `(0, 7.6, -20.5)` looking toward `(0, 2, 0)`, FOV 55°, with the XR rig disabled for the isolated run and restored on exit. Seed and current relief settings were used unchanged. Captures were 1280 × 720.

- **Initial preview** — 270 plants across 121 chunks: 117 trees and 153 shrubs.
- **Visible stability** — 37 chunks were inside the frustum at the test view. After 1.2 s with the camera fixed, all 37 had identical terrain mesh fingerprints and vegetation mesh fingerprints. Terrain revisions, vegetation recipe revisions, plant counts and vegetation refresh counts all changed **0** times. Pending queue: **0**.
- **Runtime scatter after hidden chunks settled** — 595 plants (256 trees, 339 shrubs) across 90 populated chunks, with 84 terrain chunks reinvented while off-screen. Vegetation chunks had refreshed 364 times.
- **Look-away round trip** — the camera stayed at the same position but turned 180° away for 2.2 s, then returned. All 37 originally visible chunks came back into view. 36 had new terrain recipes and new terrain meshes. All 36 also had their vegetation rebuilt under new recipe revisions; 29 produced a different vegetation mesh fingerprint, with some sites remaining empty before and after re-scattering. Chunk `(5, 4)` stayed unchanged because its conservative bounds still intersected both frusta and the system correctly kept it frozen.
- **Post-round-trip state** — 632 plants (263 trees, 369 shrubs), 610 vegetation chunk refreshes, 142 terrain reinventions, pending queue **0**. All 37 visible vegetation chunks matched their terrain's current recipe revision and geometry version.
- **Runtime health** — no errors or exceptions were produced by the landscape or vegetation code during these tests.

The first image below is the settled in-view state before looking away; the second is the same viewpoint after returning. Both show the new scatter on the reinvented hills.

![DeepSeek living landscape with sparse vegetation: first look and after reinvention](Docs/DeepSeek-LivingLandscape-BeforeAfter.png)
