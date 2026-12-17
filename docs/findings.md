# Renderer findings

Source: pass capture `frame-20261214-225139.txt` (1920x1080, AMD FSR at 100% 3D resolution,
dynamic resolution off, outdoors, normal UI). Names are FFXIVClientStructs `RenderTargetManager`
field names. Status: **confirmed** = read directly from the capture; **inferred** = our reading
of the pass order, still to verify by looking at the texture contents.

## Frame order (one frame, 363 render-target switches)

| Passes | What happens | Status |
|---|---|---|
| #0-28 | Shadow maps (see below), then three 256x256 targets | confirmed targets, inferred purpose |
| #29-33 | G-buffer fill: `gBuffers[0..4]` + `DepthStencil` | confirmed |
| #35-36 | `ViewPosition` (RGBA16F, full res) written: view-space position | inferred |
| #37-42 | `Unk48` (R8): likely SSAO / occlusion | inferred |
| #43-153 | Deferred lighting into `LightDiffuse` / `LightSpecular` (R11G11B10F), `Shadow` (R8) mask | confirmed targets |
| #156-160 | Half-res (960x540) passes | unknown |
| #161-283 | Semi-transparent geometry: same layout with the `Semitransparent*` targets, depth `UnkE8` | confirmed targets |
| #284-351 | HDR scene colour `Unk68` (RGBA16F, UAV): composite, bloom chain (960, 480, 240 px), auto-exposure reduction down to 1x1 R32F (#332-336) | inferred |
| #352 | `Unk690` (RGBA16F) written: last HDR target | confirmed |
| #353 | `ToneAdjustSource` (**B8G8R8A8_UNORM, 8-bit**) written: **this is the tonemap pass** | inferred, strong |
| #354-361 | More drawing into `ToneAdjustSource`, some with `DepthStencil` (in-world overlays?) | inferred |
| #362 | `SwapChain.BackBuffer` bound: copy of the scene, then the **game UI** | confirmed target |

## DX12 ray tracing next to the game (verified in game, 2026-12-15)

`Dx12Bridge` creates a DX12 device on the game's own adapter (matched by DXGI adapter LUID); the
RTX 5070 Ti reports ray tracing tier 1.2. Textures are created in DX12 (shared,
simultaneous-access) and opened in DX11; one shared fence and one increasing counter order the
work, with all waits on the GPU. Shaders for DX12 are DXIL (SM 6.5, inline `RayQuery`), compiled at
build time by DXC from NuGet and embedded in the plugin.

`RayTestEffect` traced a cube placed in world space, with rays stopped at the game's per-pixel
distance. In game: it stayed fixed in the world from all angles, sat correctly on the scenery,
and was hidden by the player character and props. This verifies the bridge, the fence ordering,
the camera ray maths (view -> world via the inverted view matrix) and depth occlusion.

## Characters: models and skinning (in progress, 2026-12-15)

- Local player: `Control.Instance()->LocalPlayer` -> `GameObject.DrawObject` -> `CharacterBase`. Each slot
  `Models[i]` (`Render.Model`) has the resolved `.mdl` (`ModelResourceHandle`), materials with resolved
  `.mtrl` and textures. `Render.Model.BoneList/BoneCount` is not usable (garbage); match bones by name.
- Skeleton: `CharacterBase.Skeleton` -> `PartialSkeletons[i].HavokPoses[0]` (`hkaPose`: LocalPose, ModelPose,
  ModelInSync) -> `hkaSkeleton` (bone names, ParentIndices, ReferencePose = rest pose, local space).
  Body = partial 0 (106 bones); face (80) and hair physics (2) attach at body bone 46 (`j_kao`).
- **Dawntrail character models are .mdl version 6, which the Lumina bundled with Dalamud can't parse**
  (v6 model header adds NeckMorphCount/BoneTableArrayCountTotal; bone tables become offset+count).
  `Render/CharacterModel.cs` is our own minimal reader (layout cross-checked with Penumbra.GameData).
- Verified offline against the game's silhouette: skin matrix = inverse(rest model pose) * live model pose
  (rest model pose = ReferencePose chained through parents; live = ModelPose or LocalPose chained, same
  result); no extra re-basing of partial skeletons needed; world = Skeleton.Transform (scale*rotation*
  translation).
- **Racial deformation is required for gear.** Equipment is usually authored for another race (path code
  c0101 / c0201, ...) and reshaped at runtime with `chara/xls/boneDeformer/human.pbd`: a tree of races,
  each node holding per-bone 3x4 matrices (row-major, `out = M * (x,y,z,1)`) that convert from its parent
  race. To go from the model's race to the character's, walk from the target up the parent links to the
  source and apply those deformers in source->target order; per vertex, blend each deformer's bone matrices
  by the skin weights; a bone missing from a deformer uses its nearest skeleton ancestor's matrix.
  Format and walk as in Meddle's PbdFile (open source). Without it gloves were 22% on the silhouette;
  with it 93%. Whole character on an idle dump: 89% -> 96% of vertices on the silhouette.
- Pose timing: the game-thread snapshot (start of framework update) and the render-thread snapshot (back
  buffer switch) differ slightly but score the same against the drawn frame, so the live version reads
  the pose on the render thread. Remaining few-% error is fast-moving limbs.
- `gBuffers[3]` black is NOT a reliable character mask everywhere: in a different area the dump showed a
  few hundred black pixels for a character 4.5 m away. Depth agreement is the robust check.

- Live version (built, not yet verified in game): `Render/CharacterScene.cs` loads the worn models when
  the model handles change (worker thread), skins on the CPU every frame into an upload ring (world space)
  and rebuilds the character BLAS; `RayTestEffect.PrepareFrame` rebuilds a TLAS of world + character once
  per frame for reflections, GI and the depth check. Character hits are shaded with a per-mesh colour
  learned from gBuffers[2] where a camera ray hits our character where the game drew it
  (`Shaders/CharResolve.hlsl`); the same ray replaces the gBuffers[3] mask for "this pixel is the character".

## Ray-traced global illumination (verified in game, 2026-12-15)

`GiEffect` + `Shaders/Gi*.hlsl`: one cosine-weighted bounce ray per pixel against the world copy
(on-screen hits: game colour + last frame's GI x surface colour = multi-bounce over frames; hidden hits:
the shared `RtShading.hlsli` shading; misses: skylight), ray-traced AO from the same ray, temporal
accumulation re-projected with last frame's camera (rejected when the remembered distance doesn't
match), then a 4-pass edge-aware a-trous filter. ~100 FPS on an RTX 5070 Ti at 1080p with everything on.

Lesson: FFXIV's image already contains its own ambient/fill light, so ADDING physical bounce light
doubles it (interiors blew out to yellow-white). The default composite is exposure-neutral instead:
GI relative to the scene's average GI brightens/darkens and tints (colour bleeding) without changing
overall exposure. The physically additive mode stays available at low strength.

## Ray-traced reflections (verified in game, 2026-12-15)

Hybrid reflections (`ReflectionEffect`, `Shaders/Reflect.hlsl`): mirror rays from the G-buffer
(position from depth, normal from `gBuffers[4]`) traced against the world copy. Hits the game rendered
on screen use its HDR colour; hidden/off-screen hits are shaded by us. Verified in a housing ward at night:
off-screen objects (a glowing flower hedge) correctly reflected, 183 FPS on an RTX 5070 Ti at 1080p.

- Materials (bg.shpk, read with Lumina): diffuse texture = `SamplerColorMap0`; constants
  `0x29AC0223` = g_AlphaThreshold (cut-outs; 142 of 709 materials in the ward),
  `0x2C2A34DD` = g_DiffuseColor, `0x38A64362` = g_EmissiveColor (97 glowing materials).
- Characters: `gBuffers[3]` is black exactly on characters; those pixels are excluded (no world copy).
- Local lights: `Scene.Light` objects -> `Render.Light`: `LightShape` (WorldLight=1 sun/moon, Point=2,
  Spot=3, Flat=4), `Range`, `FalloffType` (linear/quadratic/cubic), colour*intensity in the private
  field `ColorIntensity` (read by reflected offset).
- The sun direction is only on the GPU (shadow constants); a DX11 pass writes it to a shared 1x1 texture.
- DX12-created RGBA32F textures fail to open in DX11 (`0x80070057`), although DX11 reports the format
  as shareable; RGBA16F works (tested on this GPU).
- Our shading's brightness is matched to the game's automatically from pixels where both exist.

## World capture for ray tracing (verified in game, 2026-12-15)

`WorldCapture` walks the live scene graph from `Scene.World.Instance()` (children form a circular
sibling list): `BgObject` = model (`ModelResourceHandle->ResourceHandle.FileName`) + Position /
Rotation (quaternion) / Scale; `Terrain` = `TerrainPlates[*]` with `ModelResourceHandle` and a
world-space `BoundsCenter`. Terrain plate vertices are local to a 64x64 grid cell; placing each plate
by moving its geometry's bounding-box centre onto `BoundsCenter` is right in towns only: in Middle La Noscea the game's box
middle is up to 2.4 m higher than the ground's (probably the grass on it), which buried the drawn ground (pitch black).
Exact: `bgplate/terrain.tera`: plate count (int at 4), size (int at 8), from 52 two shorts per plate; origin = size x (short + 0.5),
height 0. Plate number = the model's file name. Models are
parsed with Lumina (`new Model(gameData, path, ModelLod.High)`); `WorldAccel` builds one BLAS per
unique model and a TLAS of instances (DXR wants the transposed 3x4 of a System.Numerics matrix).

Depth check in a Limsa-area scene: 8,971 instances (8,527 objects + 444 terrain plates), 1,099 unique
models, 860,769 triangles; capture 0.7 s, GPU build 1.3 s. Buildings, terrain, props and railings
match the game's depth. Known gaps: characters (not captured yet), alpha-tested foliage (cards traced
as solid quads; needs texture alpha testing), plus thin edge outlines.

## Sun direction and shadow cascades (2026-12-14)

Source: two daytime captures from the same spot with the camera turned ~90°
(`frame-20261214-233234.txt`, `frame-20261214-233248.txt`), which now include shader constants.

- `EnvManager.Instance()->ShadowCamera` is an **unused placeholder** (identity view at the origin,
  same in both captures). Don't use it.
- `Unk48` (R8, full res) is the **screen-space sun-shadow mask**, not AO. It is built by passes
  that read the main shadow atlas `Unk128` (2048x10240 = 5 slices of 2048), a depth copy `Unk88`
  and `gBuffers[0]`/`[1]`/`[4]`. In these captures: #18 (setup) then **#19-23 = one pass per cascade**.
- Pixel-shader constants of those passes:
  - **cb1** (1024 B): camera data (view, inverse view, projection, view-projection, ...).
  - **cb4 row 1**: **sun direction in VIEW space** (unit vector). Converted with each capture's
    camera view matrix, both give world (0.14, 0.89, 0.43) at ET ~11:10.
  - **cb3 rows 0-2** (per pass = per cascade): an affine **view-space → shadow (u, v, depth)** transform.
    Rows 0 and 1 are exactly perpendicular to the sun and row 2 exactly parallel to it, in every
    cascade of both captures. u = 0.5 along the view axis. The cascades are a near-to-far stack;
    cascade 0 covers about the first ~12 m ahead, and each next one covers ~2-3x further.
    cb3 rows 4-7 hold parameters (e.g. row 5 = (1/2048, 1/10240, 1/30, 1) = atlas texel size).
  - **Decoded from the game's own shader** (2026-12-15): the shadow-mask pixel shader is in the
    shader category of the game data (Lumina hash prefix `E3466A82F4DB3AB6`, found by disassembling
    all ~34k game shaders and matching its constant-buffer layout: CB3[8], CB4[2], one output, a
    comparison sampler). It shows:
    - `(u, v, z) = cb3 rows 0-3 · viewPos`, and **(u, v) indexes the whole 2048x10240 atlas directly**:
      each cascade's matrix already lands in its own fifth (cascade k in v = k/5 .. (k+1)/5).
      Adding a slice offset (my first guess) was wrong.
    - **Cascade chosen by view distance**: cb3 row 6 = (from, to, 1/fade width). Measured ranges:
      -2.9..9.7, 6.7..29, 26..68, 65..145, 142..300 m, with a 1.5 m crossfade.
    - Compare: **lit when z <= stored depth** (standard). Shadows fade out by 300 m (cb3 rows 4-5).
    - Soft edges: a 14-tap rotated disc from a 160-entry table, plus PCSS-style blocker search
      (cb3 row 7). A small normal offset is applied to the position first.
  - **Verified offline** against raw dumps (`shadowdump-*`: depth, mask, atlas, constants) with this
    mapping: **98.0% and 97.3%** pixel agreement with the game's mask (game lit fractions 92% and 57%).
    The rest is along soft shadow edges.
- Runtime plan (no CPU readback): at the end of each cascade pass, GPU-copy the game's cb3 and cb4
  into our own constant buffers, then bind those in our shaders.

## Correction: where tonemapping really happens (2026-12-14, second session)

Measured, not inferred: a calibration (`TonemapCalibrator`) recorded 576 pixels of `Unk68` and the
game's output in `ToneAdjustSource` from the same frame, in a night and a day scene. They are
**identical** (within one 8-bit step, capped at 1.0), and `Unk690` is an exact copy of `Unk68`.
So by pass #352-353 everything is already tonemapped; those passes are plain copies. The table
below is wrong on that point.

The pass captures now log which textures each pass reads, and they show the real chain
(pass numbers from `frame-20261214-231620.txt`):

| Pass | What happens |
|---|---|
| #248-256 | `Unk68` downsampled (960 → 480 → 240 → 64 → 16 → 4 → 1x1): **scene-brightness measurement** for auto-exposure; then a temporally adapted 1x1, then a **1024x1 RGBA16F tone-curve texture** built from it |
| #258-273 | Bloom/glare chain (`Unk280`, `Unk298`, `unk2A0[*]`, `Unk260/268/278`), added back into `Unk68` (#273), still HDR |
| **#274** | **The real tonemap:** reads `Unk68` (t0) + the 1024x1 curve (t1), writes `Unk258` (RGBA16F, display-encoded 0..1) |
| #275-277 | `Unk68` ← `Unk258`, then a pass reading both (likely anti-aliasing), back to `Unk68` |
| #278-279 | Copies into `Unk690` and `ToneAdjustSource` |

How the plugin finds #274 each frame: at the next target switch, the previous target was `Unk258`
and the pixel shader still has `Unk68` in t0 and a 1-pixel-tall texture in t1. At that moment
`Unk68` is still HDR and `Unk258` holds the game's result. `ToneMapEffect` hooks in there.

## Milestone 1 verified in game (2026-12-14)

The snow test effect (`TestEffect.cs`) ran in two locations (outdoor plaza at night, indoor
market hall). Floors, roof and pillar tops turned white, walls stayed untouched, the sky was
skipped, and nameplates/chat/windows drew cleanly on top. This confirms:

- normals: `gBuffers[4]`, world-space, `n * 0.5 + 0.5`, +Y up
- depth: reversed-Z, sky = 0
- injection before the back-buffer switch, blending into `ToneAdjustSource`, lands under the UI
- the D3D11 state save/restore leaves the game's rendering intact

## Answers to the Milestone 1 questions

- **Scene colour, HDR (pre-tonemap):** `Unk68`, R16G16B16A16_FLOAT, holds the HDR scene up to
  pass #351. `Unk690` (same format) is the last HDR image before tonemapping. Note:
  `ToneAdjustSource` is **8-bit and already tonemapped**, despite its name.
- **Scene colour, LDR (pre-UI):** `ToneAdjustSource` just before pass #362.
- **Injection points:**
  - pre-tonemap: when the game switches target to `Unk690` (#352) or `ToneAdjustSource` (#353)
  - pre-UI: when the game first switches target to `SwapChain.BackBuffer` (#362)
- **Depth:** `DepthStencil`, D24_UNORM_S8_UINT (DXGI `R24G8_TYPELESS`, readable as a texture).
  The camera projection is **reversed-Z with an infinite far plane**: NDC z = near / distance,
  near plane 0.1. So `linear distance = 0.1 / depth`. (From the projection matrix; still to
  confirm against the depth buffer's contents.)
- **Normals:** `gBuffers[4]` (B8G8R8A8_UNORM). From the texture viewer (Limsa-style plaza,
  2026-12-14): floors read a uniform light green regardless of distance, camera-facing walls and
  characters read salmon/orange, and nothing camera-facing reads blue. So the normals are
  **world-space**, very likely `rgb = n * 0.5 + 0.5` (up = (0.5, 1, 0.5)). Inferred from
  colours; confirm numerically with the first normal-based test effect.
- **Albedo:** `gBuffers[2]` (plain surface colour, no lighting).
- **Semi-transparent layer** (hair, foliage cards, etc.): normals in `semitransparentGBuffers[0]`,
  grey (0.5) where nothing is drawn.
- `gBuffers[3]` (RGBA16F): magenta for the environment, black for characters. Purpose unknown
  (material data?). `gBuffers[1]`: green/yellow/pink per material, flat per surface: material
  parameters (specular/roughness-like). `gBuffers[0]`: not yet viewed.
- **View-space position:** `ViewPosition` (RGBA16F, full res) may let AO/GI skip depth reconstruction.
- **Camera:** `Scene.CameraManager.CurrentCamera->RenderCamera`. `ProjectionMatrix` ==
  `ProjectionMatrix2` (no jitter visible with FSR). `ViewMatrix`'s 4th column reads as all zeros,
  so ClientStructs probably stores it as a 4x3. Treat it as [R|t] with M44 = 1.
- **Shadows (for milestones 3-4):** `ShadowMap` reported as 2048x10240 (`Unk120`/`Unk128`, 5 slices),
  near 4096x4096 (`Unk158`/`unk160[0]`), 8192x2048 (`Unk228`/`unk230[0]`, likely 4 cascades
  side by side), 20 x 2048x2048 (`unk188[*]`, likely local light shadows). All D16.
- **Velocity / depth history** targets exist (for DLSS/temporal AA), unused while FSR is selected.

## Notes

- `DoClearCommand` never fired during the capture: the game clears some other way. Harmless.
- The pass count and some targets will differ indoors, in cutscenes, in gpose and with DLSS on.

## The visible sun / moon direction (found 2026-12-15)

- The shadow light (cascade constants, row 1 of the sun data) is NOT where the sun/moon is drawn: the
  game keeps it far off (about 30 degrees higher at sunset). Sky effects centred on it showed a glowing
  ball beside the real sun.
- Finding the sun disk on screen (brightest sky pixel) was unreliable: at night it latched onto spots
  beside the moon and onto our own glow (feedback). Kept in code, off.
- First attempt was wrong: the "moon" in the first dumps was OUR sun disk (drawn at the shadow light), so
  the search found **EnvManager + 0x4F0 = the shadow light** (direction light travels; matches our disk
  to 8 px). Lesson: get the ground truth from a screenshot where the real moon is clearly visible.
- **EnvManager + 0x690 = the direction light travels from the VISIBLE moon/sun** (negate for "towards
  it"). Verified with a dump + screenshot showing both: our disk (0x4F0) fitted the camera's field of view
  (P22 = 2.27, disk within 8 px), then 0x690 projected to (917, 564) with the game's crescent moon at
  about (890, 580). Followed at 0x6A0 by a bright colour (4.7, 3.0, 3.1), probably the disk/light colour.
- **Correction (2026-12-15, evening):** 0x690 is the unit vector **towards the SUN**, also at night, when it points
  below the horizon. The moon is drawn exactly opposite, which is why "negate it" was right for the moon dumps. At
  13:00 the un-negated vector matched the sun on screen (dot 1.000). Negating it by day had put the sun under the
  ground: our sky, sunlit clouds and god rays never worked in daylight. 0x4F0 by day: 6 degrees from the sun.

## Full relight: where the game's lighting can be replaced (2026-12-15)

From `frame-20261214-233248.txt`: `LightDiffuse` is written by the lighting passes #26-30 (#27 reads
the sun-shadow mask `Unk48` and `gBuffers[0,1,2,4]`), then #31-32 (via `Unk258`) and #33-37 (half-res
chain into `Unk260`, added back at #37). The first switch to `UnkE0` after lighting (#38) is the point
where it is complete; the composite into `Unk68` reads it at #57. `Unk48` is still the sun mask at #38
(it is reused for something else at #42).

`GiEffect.Relight` works there (built, not yet verified in game): it assumes `LightDiffuse` = surface
colour (`gBuffers[2]`, sRGB) x diffuse light (a debug checkbox switches that off), fits the game's light per
frame as ambient `A0 + Ay * n.y` plus sun `S * mask * N.L` over ~770 probes, keeps everything above the
fitted ambient (sun with our RT shadows, lamps), and replaces the ambient with last frame's ray-traced GI,
re-projected, applied relative to the scene average GI on top of the game's ambient (v2: the first
version used absolute GI colour and turned a blue night orange and flat).

v3 (full replacement, built, not yet verified): the game's fitted ambient and sun are discarded; only what
lies above them (its lamps) is kept. Surfaces are lit by our sun (RT shadow mask x N.L x SunToSky x the open
sky's GI brightness, coloured like the game's fitted sun, dimmed when the game's sun/ambient ratio is low),
absolute ray-traced sky + bounce light, and the game's lamps. GI's sky misses now use a remembered sky colour
(averaged from sky pixels when visible) instead of the whole-scene average when no sky is on screen, which
is what turned the v1 night scene orange; GI's feedback term is off with the relight (the relit scene
already carries the bounce).

## Cinematic pipeline (built, not yet verified in game, 2026-12-15)

- Sun shine: `GiEffect` ShineHlsl adds a GGX + Schlick Fresnel sun highlight (roughness from `gBuffers[1]`,
  the reflections' channel/scale) into `LightSpecular` at the same point as the relight, scaled to our sun.
- Cinematic tone mode (`ToneSettings.Mode = 2`, `Render/CinematicPost.cs`), at the game's tonemap pass on
  `Unk68`: auto-focus (centre, harmonic mean) + single-pass golden-spiral bokeh DOF, centre-weighted log
  auto-exposure adapted in log space, 6-level 13-tap bloom (Karis-weighted first step), then lens fringing,
  AgX "Punchy" curve, grading, grain.
- Atmosphere: `RealAir` haze uses the physical sky's horizon radiance in the view direction (day) and a
  ~10x thinner default density; the volumetric effect's old sun/shade tint is forced off while the full
  relight runs (it was stacking a warm tint on top), and its bloom is off while the cinematic camera blooms.

## Weather (2026-12-15)

- `EnvManager.ActiveWeather` (+0x27; +0x25 and +0x26 held the same value in every dump) is a row of the Weather
  sheet. 210 rows, and names repeat ("Fair Skies" has over a dozen ids), so match by English name.
- **Weatherman doesn't change it.** It patches the game's drawing code: `movzx edx, byte [rax+26h]` (0F B6 50 26)
  becomes `mov dl, WEATHER; nop; nop` (B2 xx 90 90), at +0x55 in the function found by
  `48 89 5C 24 ?? 57 48 83 EC 30 80 B9 ?? ?? ?? ?? ?? 49 8B F8 0F 29 74 24 ?? 48 8B D9 0F 28 F1`. We read that spot
  (never write it). Its IPC `GetDisplayedWeather` exists in its source but not in release 2.5.0.6.
- `EnvManager.EnvState` (+0x58) is what the game really draws with, and follows Weatherman. **Rain starts at
  EnvState + 0x170** (0.6 in Rain, 0 in Clear, Clouds and Fog). ClientStructs' `EnvState.Rain` (+0x12C) is out of
  date: 0 in heavy rain, so "ground gets wet when it rains" never worked before this.
- EnvState + 0x08 looks like the sky texture id: 273 in Clear, 3 in Rain, Clouds and Fog (inferred).
- Rain and snow are already in the HDR scene when our sky is drawn; replacing the sky erases them. The composite
  lifts them out (brighter than their neighbours on the row) and adds them back.
- Around 18:00 the game draws no sun cascades (0 of 5 seen in the status line).

## Sky model (2026-12-15)

Evenly spaced samples along the view ray gave a yellow-green horizon at noon: the first sample was ~40 km out, past
where blue light is scattered. Samples spaced with the square of the distance (24 of them) match a 200-sample
reference in an offline simulation.

## The G-buffer, decoded from the game's own shaders (2026-12-15, Phase 0)

Method: the shader packages (`shader/sm5/shpk/*.shpk`, read with Lumina) hold plain DXBC. Every blob was cut out
at its `DXBC` header and disassembled with `D3DDisassemble`; the reflection data even keeps the names. The writers
are `skin`, `hair`, `character`, `bg` (5 outputs = the 5 targets of passes #10-14); the reader is
`directionallighting`. Checked in game with the material view (Diagnostics tab).

| Target | Channels | Notes |
|---|---|---|
| `gBuffers[0]` B8G8R8A8 | rgb = world normal WITH the normal map, `n * 0.5 + 0.5`; a = material type / 255 | the game's lighting uses this normal |
| `gBuffers[1]` B8G8R8A8 | r = occlusion-like (specular mask x vertex colour); g = **roughness**; b = **metal**; a = varies (vertex data) | on skin and hair, b is NOT metal (0.6 on skin, 0.2 on hair): the lighting ignores it for any type with subsurface, back-scatter or fur |
| `gBuffers[2]` B8G8R8A8 | rgb = **sqrt(surface colour)** (gamma 2.0, not sRGB); a = instance alpha | decode with `c * c` |
| `gBuffers[3]` RGBA16F | characters: xy = screen motion, zw = 0; scenery: x = 65504 ("static"), z, w = other | it is a velocity buffer. "Black = character" was a coincidence of a still character |
| `gBuffers[4]` B8G8R8A8 | rgb = world normal WITHOUT the normal map (smooth); a = a per-instance value | |

**Material type** (`gBuffers[0].a * 255`) indexes `g_ShaderTypeParameter`, a table of shading models (LightingType,
SubSurfaceProfileID, SubSurfaceWidth, BackScatterPower, Sheen*, HairSpecularShift, FurLength, ...). Characters write
32 + a material constant, scenery 128 + a constant. Measured in game:

| Type | What |
|---|---|
| 32 | metallic accessory (flower ornament) |
| 33 | skin (face, arms, legs) |
| 35 | hair |
| 44 | cloth gear (this outfit) |
| 128 | ground, wood, rock, buildings, water (most scenery) |
| 224 | grass |
| 255 | sky |

So "is this a character" = type 32..127. The plugin uses that now (`RtScene.DistanceHlsl`).

## The see-through layer (2026-12-15)

From `frame-20261214-233248.txt` (the "reads" line under a pass = what that pass read):
- #39-40: `semitransparentGBuffers[0,1,2,4]` filled, with their own depth `UnkE8`.
- #43-49: `UnkC0` = the sun-shadow mask for this layer (reads the cascade atlas `Unk128`, like `Unk48` for the opaque one).
- #52-56: lit into `SemitransparentLightDiffuse` / `SemitransparentLightSpecular` (reads `UnkC0`, `Unk250`).
- #57: the opaque composite into `Unk68`; #67: this layer composited over it (reads the two light textures and
  `semitransparentGBuffers[0]`).

In game it holds the soft edges of hair and the tail fur (and leaf cards). To relight it: write our shadows into
`UnkC0` before #52, relight `SemitransparentLightDiffuse` before #57 (the switch to `Unk68`).

Measured 2026-12-16:
- `semitransparentGBuffers[0]` and `[2]` are blended over grey 127 with alpha 1: solidity = (alpha - 1) / 254, value =
  (stored - 127 * (1 - solidity)) / solidity. `[1]` is NOT blended (r = type, g = roughness).
- Pass #67 does not paste this layer: it draws the hair model again with hair.shpk's 1-output shaders (Marschner, like
  ours), reading the two light textures. Emptying the layer, the light textures, `Unk80` or `UnkE8` does not stop it.
  Recognise the pass by t0 = `SemitransparentLightDiffuse` when it ends.

## Character colours (2026-12-16)

From the 5-output shaders, checked in game against `gBuffers[2]`. Everything linear; textures are squared, not sRGB.
- Sampler numbers in `Render.Material.Textures[].Id` are running numbers; `ShaderPackage.Samplers/Textures` maps them to
  the CRC of the name (g_SamplerNormal 0C5EC1F1, Mask 8A4E82B6, Diffuse 115306BE, Index 565F8FD8).
- skin.shpk: diffuse^2 * lerp(1, SkinColor, normal.b).
- hair.shpk: lerp(MainColor, MeshColor, normal.b) * mask.a^2; normal.a = how solid.
- character / characterlegacy: pair = int((index.r * 255 + 8) / 17), colour = lerp(row 2*pair, row 2*pair+1, 1 - index.g)
  of the colour table, column 0; then * diffuse^2, or without a diffuse texture * mask.b^2.
- The live, dyed table: `CharacterBase.ColorTableTextures[slot * 10 + material]`, 8 x 32 RGBA16F.
- Body colours: `Human.CustomizeParameterCBuffer`.

## Hair models (2026-12-16)

- A hairstyle is one mesh of separate ribbons (c0801h0118: 110 pieces, 1,216 triangles, 1024x512 texture). Miqo'te ears are
  in it, weighted to `j_mimi_l/r`. Triangles face outwards (96% by area).
- The painted strands are in the MASK texture's alpha; which way they run differs per lock. `normal.a` = how solid.
- hair.shpk reads solidity and highlights with the SECOND uv set (position `zw`); it differs from the first on some
  vertices (up to 0.35). We use the first everywhere so far.

## How the game draws hair (2026-12-16)

- One `DrawIndexed` per hair mesh and pass (c0801h0118: 3,648 indices from 0): surface data (`gBuffers[0]`), see-through
  layer (`semitransparentGBuffers[0]`), final pass into `Unk68`, and the near shadow maps (`Unk130`).
- The DirectX runtime keeps two versions of DrawIndexed and swaps them in the context's function table while drawing: a hook on
  one misses most draws. Hook every address that shows up in slot 12.
- Constant buffers are shared and refilled before each draw, so a bound buffer doesn't say whose it is. The blocks passed
  to `ImmediateContext.SetPixelShader` do: they include the wearer's `CustomizeParameterCBuffer->UnsafeSourcePointer`.

## Which moment is being drawn (2026-12-16)

- The render thread is one or two game updates behind, not a fixed number: "the latest snapshot" is now and then a frame
  off (hair jumping ahead of the head while running, black patches on chest and face).
- `SetPixelShader`'s third argument is a list of pairs (address, size in 16-byte rows), as many as
  `PixelShader.ConstantBufferCount`. The pair with 59 rows is CameraParameter: its view matrix names the moment
  (`RenderInfo.MatchDrawnCamera`).
- **Past the list's end there is garbage that can look like a pair. Following it crashed the game twice** (01:13 and 01:14).
  Rule: in a hook, never go past a count the game gives, and copy from addresses we found ourselves with
  ReadProcessMemory, which fails instead of crashing.

## Water (2026-12-16)

- The game draws its water after our cut, in two kinds of passes. First small ones (wave maps, depth; about 40 single
  draws), then the visible water: one draw per water surface (32 in Middle La Noscea by a river), with water.shpk or
  river.shpk. Those shaders read "g_WaterParameter" (19 rows, 304 bytes: waves, sizes, reflection settings) and
  "g_AmbientParam" (10 rows); no other shader reads both. Skipping just those draws takes the water out cleanly: the
  riverbed shows, lit by us (`HairDraws.HideWater`, order "core nowater 1").
- The kernel's shader entries (`PVShader.ResourceEntry`) carry the game's own block numbers (0x32 = g_WaterParameter that
  day), not name hashes; block sizes are what is stable.
- Water shader pictures: wave maps (2), whitecaps, wavelets (2), caustics (3D), distortion, noise, fresnel, refraction
  and reflection maps; material block of 11 or 30 rows (river / sea).
- The game uses river.shpk for lakes too (one was a "river" 1744 m long). Open width = 2 x area / length.
- Ours: 44 waves summed in the shader, sized by wind and fetch (JONSWAP peak, Cox-Munk steepness). Waves smaller than a pixel
  become scatter in the reflection, not detail: that is what removes rows and shimmer far away. The clean-up smears waves
  unless the motion vectors run with the main waves.
- What floats (lily pads) lies a hair UNDER the game's water surface: less than 4 cm counts as above ours.
- Our water must write its own depth into the game's before our picture goes in: else haze is computed for the bottom, and open
  sea in front of the sky gets none (a black strip at the horizon).
- The game bends flat waters upwards along beaches so that they lie on the sand (Costa del Sol: level 9.04, edge up to 10.02), and
  cuts one sea into several materials. We flatten those edges when loading (`FlattenWater`) and measure fetch per height, over
  all materials.
- In water a few millimetres deep a ray started under the surface starts under our copy of the sand and sees only deep water
  (a dark blue band): start it above the surface where it is shallow.
- A function put between `[RootSignature]` and `main` takes the attribute: "root signature failed 0x80004005".
- Order "shaders": one frame's pixel shaders with their blocks and draws, to captures/shaders.txt.

## Grass (2026-12-16)

Files per zone, in `<zone>/grass/` next to `bgplate`. Read offline; feet are within 0.05-0.1 m of the terrain (s1f1).
- `grass_zone_data.gzd`: picture names (32 bytes each, from 0x10; `<name>.tex` in the same folder), then from 0x7C the bush
  models (.mdl path, 256 bytes each).
- `XXX_YYY_ZZZ_h|m|l.ggd`: a 32 m cell. The three add up (density steps, no plant is in two). Origin = 3 floats at 0x44.
  From 0x60 patches: "dgs", box (6 floats, from +4), 36 counts (u16, from +28), then at +100 the plants, 26 bytes each, sorted by slot.
- Plant: position (3 halves, from the origin, the foot), quaternion (4 halves), two sizes (halves), ..., byte 22 = kind.
- Slots 0-2 = cards: slot = picture, kind = column of 8. First size = height, second = width (inferred from the pictures'
  proportions; looks right in Middle La Noscea). Slots 3 and up = bushes: kind = model, first size = scale.
- Bytes 23-25 look like the place in `-grass_color.tex` for a tint; not understood, not used.
- Up to 3 million cards per zone. The Dawntrail zones tried had none of these files.

## Scenery surfaces (2026-12-16)

From `bg.shpk`'s G-buffer shaders; checked with "core view 8" / "view 9" (our copy seen from the camera, with numbers).
- Two layers (colour, normal, "specular" map each). Second layer's share = the vertex colour's alpha, for our purposes (some
  variants sharpen it with `g_AlphaMultiParam` and the normal maps' alpha). Second layer uses uv.zw.
- uv x `g_NormalUVScale` for bumps; that x `g_ColorUVScale` for colour, x `g_SpecularUVScale` for shine (we ignore the last).
- Surface colour as stored in the G-buffer (square root) = texture x `g_DiffuseColor` (`g_MultiDiffuseColor`), lerped. So the
  colour is the SQUARE of that product, not texture^2.2 x tint.
- Specular map: g = roughness, b = tint of the shine (both straight into gBuffers[1]). Normal map: r right, g UP the picture.
- Names are CRC32 with start value 0 and no final inversion.
- Limsa: colour 3.5% off the game's (before: 5%), roughness 6%, direction 11.5 degrees with bumps (12.4 without; the rest is
  fine grain our 128 px pictures don't have).

## Lamps (2026-12-16) - replaces what older sections say about lamp brightness

From `pointlighting` / `spotlighting` / `planelighting` / `linelighting` and one recorded frame ("lamps" in run.txt ->
`captures/lamps.txt`); drawn lamps and lamp objects agree to the centimetre.
- light = saturate(curve(d^2 / range^2) / d^n) x colour x N.L, n = the lamp's FalloffType: Linear 1, Quadratic 2, Cubic 3 (a
  shader version each, for every lamp shape; most lamps are Cubic). Never brighter than at 1 m. No pi: the result times the surface colour is
  the brightness. `m_Attenuation` = (inner cosine, outer cosine, 1 / range^2, 1).
- colour = `Render.Light.ColorIntensity` rgb x intensity, nothing else; far away the game fades lamps out to save time.
- curve: a 256x1 texture, the same for every falloff type: 1 until 0.5 (70% of the range), then smoothly to 0.
- Spot: shines along the object's local +Z; inner half angle = SpotLightAngle / 2, outer = inner + AngularFalloff / 2.
- Window (FlatLight): light leaves a pane straight along the object's +Z, edges soft over 0.354 m. The one recorded (scale
  0.9) reached 0.75 m from its middle: we take half the scale + 0.3 m, which one sample can't prove. Skew is ignored.
- Tube (shape 5, `linelighting`): along the object's X, as long as its X scale, position = its middle. Light comes from the
  nearest point. Limsa's hall is lit by two of 20 m.
- A tail's root hangs on a hip bone: "all vertices on tail bones" is false for it. Go by the material name.
- The game's sun is 1.96 in the same numbers; ours is 2.42 (light / pi), hence `LampScale` 1.2.
- LightParam positions are seen from the camera (view space).

## Twilight (2026-12-15)

At 18:00 (Weatherman, which steps in whole hours) the game draws no sun cascades at all, for as long as the time is
held. EnvManager + 0x4F0 and + 0x690 stay valid (sun at 0 degrees, shadow light at 35 degrees). The plugin now takes
the sun from those (`SunState`) and only the light shafts need the cascades.

## Sky calibration needs sky on screen (2026-12-15, Phase 1)

Our sky's brightness is matched to the game's from sky pixels at fixed screen spots (`VolumetricEffect` CalibHlsl).
With no sky in view since the calibration texture was created (e.g. reloading the plugin while looking at a pier
under trees) it stays at zero, and everything scaled by it goes black: the path tracer's sky map and sun light. The
calibration is now read back and remembered in the settings (`LastSkyColour`, `LastSkyToGame`) and seeds a new one.

Debugging note: a DX11 readback of our own textures that returned zeros looked like "copies from our textures don't
work" but they do; the textures really were zero. Reading values on the DX12 side (a small UAV buffer copied to a
READBACK heap, `PathTracerEffect` pixel probe) settled it.

## What `gBuffers[1].b` is NOT (2026-12-15, Phase 1)

Treating it as metalness and removing diffuse light by `(1 - b)` made sunlit wood lose all its sunlight. The game's
lighting only uses it in `F0 = lerp(0.04, colour, b)`, i.e. to tint the shine; no diffuse reduction is visible.

## Cloud shadows in the light (2026-12-15, Phase 2 part 1)

Owner's desert test (Heat Waves, ~17:00): hard, stair-stepped dark patches on the dunes. World check grey (our copy
matched) and they stayed with ray-traced shadows off: they were the new cloud shadow map, applied at full strength
(dense clouds block the sun completely) and sampled from a coarse 256x256 / 8 km grid. Now 512x512, four soft taps,
and the weather look's cloud-shadow strength (0.15-0.45) as before.

## Lens flare and sun glare (2026-12-16)

Both are the game's, drawn after our sky, and know nothing of our clouds. `LensFlare.cs` fades both by how much sun our
clouds let through at the camera (`CloudShade`, probe byte 148, `CoreRenderer.SunThroughClouds`).

- **Flare (rainbow dots):** `LensFlareVS/PS.shcd`, 200 quads. One function draws it (pattern in `LensFlare.cs`); it
  multiplies the colour (+0x58) by the strength (+0x50) of its object.
- **Glare (pink disc at the sun):** measured by reading the sun's pixel after every pass. A pass that reads `Unk270` paints
  a reddish sun into `Unk260`, it is smeared through `Unk268` and back, then added to `Unk68` (+5.6 on a sky of 0.5).
  It only respects solid things. Not the game's sky (no sun in it) and not its bloom (zero there).

## Light of a place, and the dark (2026-12-16)

- **EnvState + 0x20** (EnvManager + 0x78): three colours set by the area's designers: daylight, night light, an even extra
  (0 outdoors). Seen in dumps: day 1.4 / 1.37 / 1.33, night 0.28 / 0.34 / 0.40. Places without a sky (no sun shadows ever)
  used to get lamps only, so black between lamps. Now `SunState.PlaceLight()` (colours from there, brightness clamped by us)
  comes back from everything a path meets first, so corners stay dark. The log names the colours of each such place.
- **Night was flat** because our night sky was about as strong as the moon and the lamps. `NightSky` is 2.5x darker,
  moonlit clouds darker and bluer (`CloudLight`), haze follows the night sky, the camera lifts very dark scenes less, and the
  eye loses some colour in the dark (`ToneMapEffect`).
- **Lantern halos:** the game's glow goes G-buffer glow + `Unk270` -> `Unk280` -> blur -> `Unk298` -> `Unk260` -> scene. It added
  2.7x the lantern's own light. `LensFlare.Glow` dims `Unk280` in the dark (0.15 at night, 0.3 without a sky, 1 by day).
- Test: `core nosky 1` lights any place as if it had no sky.

## Solution Nine: haze over neon, hair on faces (2026-12-16)

- **Haze over signs and around neon strips:** identical in `core view 1` (before NVIDIA's clean-up) and with our own bloom at 0,
  so it is the game's glow, which ran at full strength by day. `LensFlare.Glow` is now 0.1 everywhere; our lens adds 4% (`LensGlow`).
  Seen in game: haze gone.
- **Neon looked like paint by day:** glow in `gBuffers[4]` is cut off at 1. `Shining` gives bright glow up to 3.5 times that where
  things around are well lit, nothing extra in the dark (`CoreRenderer.neon`, measured from the light on things). What it sends out
  to others is raised the same way.
- **Solution Nine almost black:** the zone has about 2,000 lamps, some spots with a range of 180 km, aimed at far-off towers. They
  were entered in every cell of the lamp grid, the list (65,536) was full after a few rows, and the rest of the grid had no lamps
  at all. Now a spot is only entered where its beam goes, faint lamps are left out, and the list is 8 times as long (warning in the log
  if it ever fills up). `core view 11` logs the strongest lamp for two spots on the ground and what stands in between ("Lamp test").
- **Shade by day:** the camera now makes up most of the darkness by day (85%), still half at night.
- **Glow colour per object:** where a reflected or bounced spot is on screen, its glow now comes from `gBuffers[4]`. Off screen
  our copy still knows only the material's own glow, not the object's.
- **Hard dark shapes on faces:** sheets of hair blocked light whole. Now light gets through by hair colour (`HairStops`). Not yet seen on a sunlit face.
- **White lines at the rim of hair:** suspected cause: single strands against the sun flashing far above white. `HairShine` has a ceiling. Not yet seen in sunlight.

## Our moon (2026-12-16)

- Drawn in the sky shader (`MoonSurface` in `VolumetricEffect.cs`) where the game's moon is (opposite the sun). The game's moon
  and its glow reach about 7 degrees; `BesideMoon` covers them with the sky left and right of them at the same height.
- Phase: 32 game days of 70 minutes, a new one every 4 (`SunState.MoonPhase`); default is always full (checkbox). The
  strength of the moonlight does not follow the phase.
- The path on the water is the same formula as the sun's glitter; the moon's size makes it wider (`SunCosAngle`).
- A fan of lines in the glitter near the horizon: waves running across the view stay sharp there while all others blur. They
  now blur too (`Waves`, `pixel.y`). It was not waves smaller than a pixel (tried).

## Night sky, wind, rain, fog, rivers, fronts (2026-12-16)

- `NightDome` (VolumetricEffect.cs) replaces the game's night sky where `SkyMix` allows; special skies keep the game's.
- `Wind.cs`: never multiply a changing wind by time (clouds, gusts and flutter would jump): add up the way travelled. The set of
  waves is fixed for a 12 m/s wind and only heights follow the wind, else all waves slide while it rises.
- **How the game sways leaves and flags** (a vertex shader of bg.shpk that reads `g_WavingParam`, read offline): for each corner
  `world += m_WindVector * sin(colour.g * 2 pi + m_WavingAnimTime) * colour.r * strength.x * m_WavingParam.x
  + m_UpVector * noise * 0.05 * colour.b * strength.x * m_WavingParam.y`. colour = the model's SECOND vertex colour (COLOR1);
  strength.x, time and noise = row 3 (x, y, z) of the object's 6 rows in `g_InstancingData`. `g_WavingParam` is 48 bytes:
  wind (0), up (16), m_WavingParam (32).
- **The game's sway while running** (GameWind.cs, hook on ImmediateContext.SetVertexShader, whose third argument lists
  (address, rows) of every block the shader reads, as plain memory):
  - Scenery is drawn in VIEW space: the camera block (59 rows, first 3 = world to view, v = row . (w, 1)) of the same draw
    turns everything. The waving block's wind and up are view-space too (up = world up turned: it tilts with the camera's pitch).
  - Waving block: 3 rows, found by its shape (row 1 a unit vector). Wind arrow 1.47 long in fair weather; strengths (1, 1, 0.2).
    The game writes these blocks only when they change (the camera turns), so writing ours into them in the hook works.
  - Instance block (198 rows = 33 objects x 6): rows 0-2 the object's model-to-view matrix, row 3 = (strength ~1, timer,
    random, 1). Timers differ per object and run ~1.5 per second. A second block (132 rows, 4 per object) is last frame's.
  - Not in EnvManager (searched its 0xBF0 bytes for the wind).
- **Lumina keeps only the last vertex colour.** Scenery that sways has two (COLOR0 = layer blend in alpha, COLOR1 = sway), so
  Lumina's Color was the sway colour and the second texture layer of those models (104 of 704 in Eastern La Noscea) showed
  fully. WorldCapture.Colours reads both from the file now (usage 7, type 8 = 4 bytes).
- The game's shaders also have a `g_WetnessParameter` (not looked into). In rain set by Weatherman the pier stayed dry: ours wet it (`AirInfo.w`, Core.hlsl), by one ray up.
- **Rivers:** on models with river.shpk the uv's v axis runs downstream (v against the slope: 0.74 to 0.98 on 5 models from La
  Noscea and Norvrandt). water.shpk has no uv. `FindFlow` writes metres per second into the second uv of water.
  Flat stretches (slope 0) were not in that check; at Raincatcher Gully v runs along the river bed there too (~120 degrees).
  The owner saw a slow stretch flow "slightly to the side": not the direction but our waves running with the wind by
  themselves (a 1 m wave runs 1.2 m/s, the current there ~0.2). On flowing water they now barely run on their own
  (`WaveOwn`), and the light lines on the bed ride the current too (`WaterCarry`). Calm rivers a little faster (~0.4 m/s). Owner confirmed in game.
- **Weather forecast:** roll = the known clock formula, then the zone's WeatherRate table. Log line "Weather by the clock".
  Agreed with the game once (Clouds). Periods are 1400 s from 1970.
- Fog: the game's "Fog" had no entry, so the sun shone on the pier through it. Now `Look.Fog`, per metre.

## Where glow lives (2026-12-15, Phase 2 part 2)

- **Glow pattern:** glow = `g_EmissiveColor` x colour picture squared x alpha of the first specular picture. Our copy used the
  flat colour only, so the blue corals off Costa del Sol looked like light-blue patches on the water (`LoadGlow`, `GlowAt`).


From `bg.shpk`: a scenery material with an emissive colour (material constant, times the per-instance
`m_EmissiveColor` / `m_EmissivePower` of `g_InstancingData`) writes **its glow colour into `gBuffers[4]` instead of
the smooth normal**: rgb = sqrt(glow), a = max(material constant, 1/128) > 0. Scenery without glow writes a = 0
there. So on scenery (type 128..254), `gBuffers[4].a > 0` marks glowing pixels; their "smooth normal" is not a normal.
The game's lamp shaders (`pointlighting`, `spotlighting`, `planelighting`, `linelighting`) have shadow maps of their
own (`g_SamplerOmniShadowStatic/Dynamic`) and a falloff lookup texture (`g_SamplerAttenuation`). Decoded from `pointlighting`: light = `saturate(AttTex(d^2 * att.z) * att.w / d)` (discarded
beyond `d^2 * att.z > 1`, so att.z = 1/range^2) x shadow x N.L x `m_DiffuseColor` x a light cube texture squared
(`g_SamplerLight`, a "cookie"). We don't know att.w or the curve, and our `(1 - d / range) ^ power` came out far too
bright indoors (owner, 2026-12-15). So we no longer compute lamp brightness for the visible surface: the relight
keeps the game's measured lamp light and multiplies it by our ray-traced lamp visibility. Our formula is still used for
lamp light in bounces and for lamp highlights, scaled by a measured match: the relight calibration's 6th texel is
(the game's lamp light) / (our formula's, shadowed) over the screen, read back every ~20 frames (`GiEffect.LampScale`).
Measured at a torch-lit camp at night: about x0.12, i.e. our formula was ~8x too bright. Indoors it measured x0.02-0.06:
the game's lamp light falls off so differently from our formula that a 4-term fit (ambient, up, sun, our lamps) put
it all into the ambient. Indoors the game's ambient is its stand-in for lamp light bounced around the room, so the
relight keeps it under roofs (`gameAmbient x (1 - smoothstep(0.05, 0.5, open sky))`, "Indoor fill") as a floor
under our sky + bounce. With it the room matched the game's look (owner preferred the warm look; 2026-12-15).
Open problem: our lamp formula (shape, not just scale) for bounced lamp light. The game's sun pass also reads
`g_CloudShadowSampler` (the game has cloud shadows of its own) and `g_SamplerCaustics`.

## Other characters' shadows (2026-12-15)

Only your own character is in our 3D copy. The game's own sun-shadow mask (copied by `RtShadowEffect` before ours
replaces it: `GameMask`) contains every character's shadow. Testing sun rays against upright cylinders around other
characters, along `SunState.ToLight` (from EnvManager + 0x4F0), put the test on the OPPOSITE side of each character from
the game's shadow (Limsa, ~11:00), so either that vector's sideways part has the other sign or the game casts character
shadows differently; not resolved. What works: within 2 m of another character's feet the path tracer multiplies its
sun by the game's mask.

## Clouds (2026-12-16)

- Test bench outside the game: a small D3D11 program that links CloudNoise.cs and CloudShader.cs, takes the other shader text
  out of VolumetricEffect.cs and writes pictures for chosen sun angles and looks, with GPU times (about 2-4 ms at 960x540).
  Much faster than judging in game. It lived in the session's scratch folder; rebuild it if needed.
- Bending thin clouds with a crinkly noise gives marbled contour lines: bend with smooth swirls (sums of sines).
- Flat sheets under a low sun take in little light (by the sine of its height); without that they come out tan and glowing.
- Order `core clouds N` (1-4 = clear, fair, dramatic, overcast; 0 = the weather's) shows a sky without touching the weather.
- Fine diagonal hatching over sky and clouds came from the film grain's ordered noise, not from the clouds: now truly random.
