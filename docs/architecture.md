# Architecture

What each part of the plugin does, where it hooks into the game, and what it replaces. Why things are the
way they are (offsets, formats, experiments) is in [findings.md](findings.md); what comes next is in
[path-tracing-plan.md](path-tracing-plan.md).

## The short version, in plain words

The game draws every frame in steps: first a set of "notes" about each pixel (its colour, which way the
surface faces, how far away it is), then the light on it, then the sky, then the camera look, then the menus.
The plugin waits for certain steps to finish and steps in before the next one starts: it swaps the light, the
sky or the camera look for ours, and the game carries on with our version. The menus are drawn last, so they
stay untouched.

Two graphics systems work side by side on the same card. The game uses DirectX 11, which can't trace rays. We
run a small DirectX 12 one next to it, which can. It keeps its own 3D copy of the scenery to shoot rays into.

## One frame, in order

Everything runs on the game's render thread, from one hook: `ImmediateContext.DoSetTargetCommand`, which the
game calls each time it starts drawing into a different texture. We act just *before* the switch, when the
previous step is finished. A second hook, `SwapChain.Present`, marks the end of the frame.

| When (game is about to switch to) | Who acts | What happens | Replaces |
|---|---|---|---|
| While the sun-shadow mask is built | `SunShadow` | copies the game's shadow cascades (only the light shafts use them) | nothing |
| `LightDiffuse`, first time (lighting starts) | `RtScene` | copies distance, normals, colour and material once for every DX12 effect | nothing |
| same | `RtShadowEffect` | writes our traced sun shadows into the game's mask `Unk48` | the game's sun shadows |
| same | `VolumetricEffect` | keeps a copy of that mask | nothing |
| `UnkE0`, first time (lighting done) | `GiEffect` (relight) | rewrites `LightDiffuse`, adds sun highlights to `LightSpecular`; with the path tracer ready, uses its result for both | the game's sun and ambient light (and, path traced, its specular); its lamps are kept |
| `Unk260` (3D scene done, bloom about to start) | `GiEffect` | traces bounce light; used by the *next* frame's relight | nothing directly |
| same | `ReflectionEffect` | traced reflections, water, wet ground, blended into `Unk68` | adds to the game's |
| same | `VolumetricEffect` | sky, clouds, god rays, distance haze into `Unk68`; also the sky map and sun light the path tracer lights with | the game's daytime sky |
| same, after it | `PathTracerEffect` | while the camera is still: path traces sun, sky and bounces, averaged over frames; the next frame's relight uses it | nothing directly |
| right after the game's tonemap (`Unk258` written) | `ToneMapEffect` | camera look: grading, depth of field, grain | the game's tonemap result |
| the back buffer (menus about to be drawn) | `WorldCheckView`, `MaterialView`, shadow check | diagnostic overlays, off by default | nothing |
| `Present` (frame ends) | `SunState` | reads the sun and moon for the next frame | nothing |

The order inside one moment is fixed in `Plugin.cs` and matters: reflections see the scene before the haze,
so the haze covers them too.

## Folders

### `Render/Core`: plumbing
- `PassRecorder`: the two hooks. Also records one frame's list of passes for research. On unload it waits for
  calls in progress before anything is freed.
- `Dx12Bridge`: the DX12 device, textures shared with DX11, and the fence that makes each side wait for the
  other on the GPU.
- `FullscreenPass`, `OwnTexture`, `StateBlock`, `D3DUtil`: run a DX11 shader over the screen and put the
  game's settings back afterwards.
- `RenderInfo`: finds the game's textures by name, and the camera. `GetRenderCamera()` is a snapshot from the
  start of the game update; the live camera is one frame ahead of the picture.
- `PhotoMode`: counts how long the camera has been still, so effects can pile up hundreds of frames.

### `Render/Scene`: what is in the world
- `RtScene`: owner of the DX12 bridge and the traced 3D copy. `PrepareFrame` joins scenery and character once
  per frame. `GetFrameInputs` copies the game's per-pixel data for DX12 once per frame (distance, with characters
  marked negative by their material type; smooth normals; colour; roughness and metal). Every traced effect uses
  this one, so it is disposed last.
- `SunState`: the sun, moon and shadow light, read from the game's memory each frame, plus whether we are outdoors
  (the zone has had sun shadows since we entered). Every effect lights from `ToVisibleBody` (the sun where it is drawn,
  the moon at night), not the game's raised shadow light (owner's decision, 2026-12-15).
- `WorldCapture` / `WorldAccel`: copy the loaded scenery (buildings, props, terrain) into ray-tracing form.
  Happens on load and on zone change.
- `CharacterScene`, `CharacterModel`, `RaceDeformer`: your own character, posed live every frame.
- `LightCapture`: the game's lamps and torches (the nearest 256).
- `SunShadow`: the game's sun-shadow data.
- `WeatherClouds`: the current weather as a cloud look, and how hard it rains.

### `Render/Effects`: what changes the picture
- `RtShadowEffect`: sun shadows.
- `GiEffect`: bounce light, and the relight that replaces the game's sun and ambient.
- `ReflectionEffect`: reflections, water, rain wetness.
- `VolumetricEffect` (+ `CloudNoise`): sky, clouds, god rays, haze. Remembers its sky calibration in the settings.
  Also makes the light every other effect shares: the sky map (128x64), the sun light (1x1) and the cloud shadow map
  (256x256 over 8 km around the camera, seen from above).
- `PathTracerEffect` (+ `Shaders/PathTrace.hlsl`): Phase 1 path tracer (see below).
- `ToneMapEffect` (+ `CinematicPost`): the camera look.

### `Render/Diagnostics`: looking, not changing
`WorldCheckView` (does our 3D copy match the game?), `MaterialView` (material type, roughness, metal, normals,
motion, the see-through layer, with a crosshair at the mouse that reads the values), `TextureViewer`, and the
"save data" tools. They live in
the Diagnostics and Texture viewer tabs.

### `Settings`, `Windows`, `Shaders`
Saved settings, one class per effect (keep the `FFXIVShader` namespace: saved files name the classes by it);
the `/fxshader` window; and the DX12 shaders. DX11 shaders are text inside the effect's `.cs` file and are
compiled in the game, so a mistake in one shows up only there, as "Init failed" in the status line.

## What does the light come from?

What the G-buffer holds is in [findings.md](findings.md) ("The G-buffer, decoded"). With the relight on (the normal
setup), a surface gets:
- **Sun**: our shadow mask x our sun, sized relative to the sky's brightness.
- **Sky and bounce**: last frame's traced bounce light.
- **Lamps**: the game's lamp light, separated from its sun and ambient by a fit over ~770 pixels each frame, times our
  lamp visibility ("Lamp shadows", default): the GI pass shadow-tests one resampled lamp (of the nearest 256) per
  pixel per frame and GiTemporal averages it (InfoA/B.z, shared out as `LampVis`). Glowing pixels are left alone.
- **Path tracer while moving** (Phase 3): `PathTracerEffect` traces every frame ("Also while moving"), with
  re-projected ping-pong history and a denoiser (`PtFilter.hlsl`); the relight uses last frame's result re-projected
  (`PtMoving`), the still result when the camera has held still for 8 frames (`UsePt`), else the GI-based lighting.
- **Master switch** (`Configuration.MasterEnabled`, `/fxshader toggle`): when off, `Plugin` doesn't call any effect's
  `OnSetTarget` (Present still runs, so per-frame state resets and histories restart cleanly).
- **Indoors**: under roofs (little open sky in the GI) the game's ambient stays as a floor under ours ("Indoor fill").
- **See-through layer** (hair edges, fur, leaf cards): relit with the same shader right before the switch to `Unk68`
  (`GiEffect.RelightSeeThrough`), with the game's shadow mask for that layer (`UnkC0`).

That fit is an estimate, and it is the weakest part of the design. The path tracer removes the need for it.

**Path traced (Phase 1, "Path-traced lighting" switch).** Once the camera has been still for 8 frames, the relight
takes sun, sky and bounce light from `PathTracerEffect` instead, and its shine replaces the game's specular light.
Per pixel and frame: the visible surface from the G-buffer; the sun (or moon) aimed at directly with a shadow ray;
one diffuse path (up to 4 bounces, surfaces lit by the sun, one random lamp and their glow; on-screen hits take the
game's own colour) and one shine path chosen by roughness (GGX); escaping paths see the sky map (our sky through our
clouds). All of it averages over up to 2048 frames. Light units: the sky map is our sky calibrated to the game's
sky pixels, and the sun uses the same model and calibration, so sun versus sky is physically consistent.

## Retired in December 2026, and why

| Removed | Why |
|---|---|
| `AoEffect` (screen-space corner shadows) | the traced light has real ones; two on top of each other went grey |
| Sun/shade tint in `VolumetricEffect` | the relight does this properly |
| Bloom in `VolumetricEffect` | still ran on top of the game's bloom whenever the cinematic camera used the game's curve |
| Sun finder (searching the screen for the sun) | unreliable; the real direction is known |
| `TestEffect` (snow), the test cube | milestone tests, long passed |
| `DoClearCommand` hook | never fired, and wasn't protected during unload |

## Known gaps

- **Path tracer limits:** still camera only (moving shows the relight, now lit by the same sun and sky); outdoors
  only; lamps lighting the visible surface are still the game's (and the game's lamp highlights are lost while path
  traced). Your character shadows itself only in the path-traced picture.
- **With the relight off,** the game's own lighting uses our shadows (cast from the real sun) with its own raised
  light direction, so shadows and shading disagree a little at low sun.

- **Loading in at 18:00:** a zone only counts as outdoors once the game has drawn sun shadows in it, so arriving
  (or reloading the plugin) during the 18:00 hour shows the game's own sky and light until 19:00.
- **DX12 effects still use the smooth normals** (`gBuffers[4]`) for reflections and bounce light; the relight uses
  the bumpy ones. Switching them is part of Phase 2.- **Missing from the 3D copy:** other players, NPCs, grass, effects, moving objects. They don't cast traced
  shadows or appear in off-screen reflections.
- **Cloud shadows** darken the finished picture instead of dimming only the sun.
- **Bounce light doesn't know about our sky and clouds:** it uses the average colour of the game's sky.
- **The world is captured twice on load.**
- **The see-through layer** (the game lights hair and leaf edges separately, in the `Semitransparent*`
  textures) isn't touched by the relight.
