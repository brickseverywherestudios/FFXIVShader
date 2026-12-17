# Architecture

What each part does and where it steps into the game's frame. Why things are the way they are (offsets, formats,
experiments) is in [findings.md](findings.md); the plan and its rules are in [renderer-plan.md](renderer-plan.md).

## The short version, in plain words

The game decides what is on screen and writes "notes" about every pixel: its colour, which way it faces, how rough and
how far away it is, how it moved. From those notes we make the picture ourselves: we follow light through our own 3D
copy of the world, NVIDIA's AI cleans up the grain, and the result replaces the game's picture. Then the game draws
water, spell effects and menus on top of ours.

The game runs on DirectX 11, which can't trace rays, so we run a small DirectX 12 next to it on the same card.

## One frame, in order

Everything runs on the game's render thread, from one hook: `ImmediateContext.DoSetTargetCommand`, called each time the
game starts drawing into another texture. We act just *before* the switch. A second hook, `SwapChain.Present`, marks the
end of the frame.

| When | Who | What |
|---|---|---|
| Sun shadow maps drawn | `SunShadow` | copies them; only the light shafts use them |
| Everything solid is drawn, water is next (`SceneCut`) | `CoreRenderer` | traces all light, cleans it, replaces the solid picture in `Unk68` |
| 3D scene finished (`Unk260`, bloom is next) | `VolumetricEffect` | sky, clouds, god rays, distance haze; also the sky map, sun light and cloud shadows that `CoreRenderer` uses in the next frame |
| Right after the game's tonemap (`Unk258` written) | `ToneMapEffect` | our camera: exposure, film curve, focus, grading, grain |
| Back buffer (menus are next) | `WorldCheckView`, `MaterialView` | diagnostic overlays, off by default |
| `Present` | `SunState`, all | sun and moon for the next frame; per-frame clean-up |

The main switch (`Configuration.MasterEnabled`, `/fxshader toggle`) stops all of it: the game's own picture.

## The renderer (`CoreRenderer` + `Shaders/Core.hlsl`)

Per pixel and light path: the surface from the game's G-buffer; the sun or moon aimed at directly with a shadow ray; one
path for sky and bounced light; one for reflections, picked by roughness. Paths visit up to 4 surfaces. Hair edges and
fur come from the game's see-through layer: each frame the pixel is strand or background at random, by how solid it is.

It also writes guides (surface colour, shine colour, direction + roughness, depth, reflection distance) for NVIDIA Ray
Reconstruction (`Streamline`), which uses the game's `Velocity` texture for motion. Moving and still are the same code.

**The rule that keeps it honest:** nothing measured from the game's light may feed ours. The check is the black test:
"Lights off" must give exactly 0 for the brightest solid pixel (shown in the window).

Where our renderer can't run (indoors for now, or while loading) the game's picture stays.

## Folders

- `Render/Core`: `CoreRenderer`, `SceneCut` (finds the moment), `Streamline` (NVIDIA), and the plumbing: `PassRecorder`
  (the hooks), `Dx12Bridge` (DX12 device, shared textures, fence), `FullscreenPass`, `OwnTexture`, `StateBlock`,
  `D3DUtil`, `RenderInfo` (the game's textures by name, the camera), `PhotoMode` (is the camera still).
- `Render/Scene`: `RtScene` (owns the DX12 bridge and the 3D copy, copies the world again after a zone change, the
  G-buffer copies), `WorldCapture` / `WorldAccel` (scenery), `GrassCapture`, `CharacterScene`, `CharacterModel`, `RaceDeformer` (your
  character, posed every frame), `CrowdScene` (everyone else), `StrandGrowth` / `StrandHair` (your hair strands), `LightCapture` (the game's lamps), `SunState`, `SunShadow`,
  `WeatherClouds`, `Wind` (one wind for clouds, waves and hair), `GameWind` (puts it into the game's swaying leaves, reads each tree's timer), `SwayScene` (sways our copy of the nearest trees), `LensFlare`.
- `Render/Effects`: `VolumetricEffect` (+ `CloudShader`, `CloudNoise`), `ToneMapEffect` (+ `CinematicPost`).
- `Render/Diagnostics`: views, dumps, `FrameProfiler` (one frame timed piece by piece; shown by `Windows/TimelineWindow`), and `RendererTests` (`/fxshader cut`, and orders from `captures/run.txt`:
  `core master 0|1`, `core view 0-10` (10 = our copy alone), `lamps`, `core paths N`, `core lightsoff 0|1`, `cut 0-2`, `motion`).
- `Settings`: one class per part. Keep the `FFXIVShader` namespace: saved files name the classes by it.
- `Shaders`: DX12 shaders, compiled at build time. DX11 shaders are text inside the effect's `.cs` file and compile in the
  game, so a mistake in one shows up only there ("Init failed").

NVIDIA's four files are not in this repository: they belong in `pluginConfigs/FFXIVShader/nvidia` (renderer-plan.md).

## Retired

On 2026-12-15 the whole first lighting system was removed: the relight and bounce light (`GiEffect`), traced sun shadows
(`RtShadowEffect`), reflections (`ReflectionEffect`), the first path tracer (`PathTracerEffect`) and the measurement of
the game's sky. Last commit with them: `97dac77`. Why: renderer-plan.md, "What went wrong". What went with them and is not
replaced yet: light in rooms, lamp light, wet ground and puddles in the rain.

Earlier: screen-space corner shadows, the volumetric effect's own tint and bloom, the sun finder.

## Known gaps

- Outdoors only. No lamps yet, so nights have moonlight and glow only (milestone 4).
- Your character is one average colour per piece in the 3D copy, scenery has colour only: both matter for reflections
  and bounces (milestones 3 and 5). The copy of your character doesn't line up exactly with the drawn one, which leaves a
  few thin dark slivers at its edges.
- Other players, NPCs, grass and moving objects are not in the 3D copy: no shadows, no off-screen reflections (5).
- Water is the game's (6). Hair edges in front of the sky are too.
- With the game's real-time reflections off, `SceneCut` is wrong in about 1 frame in 80.
- Arriving in a zone during the 18:00 hour counts as indoors until 19:00 (the game draws no sun shadows then).
- The world is captured twice on load.
