# Plan: our own renderer (approved by the owner, 2026-12-15)

Replaces [path-tracing-plan.md](path-tracing-plan.md), which is kept for its history.

**Target:** the character close-ups and city views of the FFXIV trailers, with Cyberpunk-style path tracing, at 30+ FPS
while playing and better when the camera holds still.

## What went wrong

The old plan said "the path tracer writes the light completely, no more fitting the game's light". We never got there.
Each time ours disagreed with the game, a correction was added that pulled ours back towards the game.

- **Four lighting paths:** the game's, the GI relight, path traced moving, path traced still. Owner and Claude could not
  tell which one a screenshot showed. The "flat stairs" screenshots were the old relight: the path tracer was off.
- **Corrections that read the game's light to steer ours:** the ambient/sun fit, `LampScale`, `IndoorFill`,
  `MatchGameContrast`, `SkyToGame`, the reflections' `AutoMatch`, the game's mask near other characters' feet.
- **About 130 saved settings.**
- **Characters are one flat average colour per mesh** in our 3D copy. Scenery there has colour only: no bumps, no
  roughness.
- **Quality was cut for speed we did not need.** Limsa: 11.5 ms per frame with everything off, 15.6 ms path traced and
  moving. 30 FPS allows 33 ms, so about 21 ms is ours to spend and we used about 4.

Two diagnoses to correct:
- **Flat stairs.** `MatchGameContrast` was added without measuring. The likelier cause: all light in shade comes from
  the GI pass, which uses the smooth normals (`gBuffers[4]`), so carved detail that exists only in the normal map gets
  no shading there. Untested.
- **Lamp falloff "can't be read".** It can: `m_Attenuation` is in the constant buffer `g_LightParam` and the curve is a
  bound texture (`g_SamplerAttenuation`). We have not dumped them.

## The decision: same repo, new renderer, old one deleted

Not a new repo. What we would carry over is most of the value: the DX12 bridge, the world and character capture, the
decoded G-buffer, sky and clouds, the camera look, and findings.md. What has to go is one block in the middle:
`GiEffect`, `RtShadowEffect`, `ReflectionEffect` and their shaders (about 3,100 of 13,600 lines). `PathTracerEffect` is
rewritten. A new repo would not remove any problem that deleting this block doesn't.

### The contract with the game

| The game does | We do |
|---|---|
| Decides what is on screen, animates it | All light on every solid surface |
| Writes the G-buffer (colour, bumps, roughness, distance, motion) | Shadows, bounces, reflections, skin, hair |
| Draws spell effects, names and menus on top | Sky, clouds, fog, later water |
| | The camera: exposure, focus, bloom, colours |

### Rules

1. **No number measured from the game's lighting may feed ours.** Material and lamp data are fine; its light is not.
2. **One lighting path.** Moving and still are the same code; still only adds more samples.
3. **The black test.** With our lights off, every solid surface is exactly black. Run it at each milestone.
4. **If it looks wrong, find the cause.** No correction factor to hide it.
5. **A milestone ends with the owner's test and a commit.** Next one starts after that.
6. **Few settings:** quality, exposure, time and weather look. Everything else is a debug tool.

## Milestone 1 results (2026-12-15): all three tests passed

- **The cut: passed.** `RendererTests` (`/fxshader cut`) paints all solid surfaces magenta at one moment. Magenta:
  ground, buildings, all players and NPCs, hair edges. Still drawn correctly on top by the game: water, ability effects
  (both checked by the owner), lamp and crystal glow, names, menus. The water picks up a faint magenta tint, so it
  reflects whatever picture we hand over.
- **Finding the moment:** only the ORDER of render targets is reliable. The first version looked at what the see-through
  pass had left bound and missed whole camera angles (380 frames) when a crowd was in view: that pass then ends with
  another material (first input `Unk80`). Now, after `SemitransparentLightDiffuse` was a target: cut 1 = first switch to
  `Unk598` (the game's screen-space reflections start), cut 2 = the switch from `Unk5A0` to `Unk68` (those are blended
  in, water comes next). Full turns in Limsa: 0 missed of 3,193 and 0 of 3,063. Cut 2 is the better place: otherwise
  the game adds its own reflections on top of ours. 
- **With the game's real-time reflections off** those passes don't exist (found by the owner: nothing turned magenta).
  `SceneCut` (Render/Core) therefore falls back to counting: water is the 6th-last switch to `Unk68` before the first
  `Unk270`, taken from the previous frame's count. Seen in recordings with reflections on, off, and one from 2026-12-14.
  Reflections off, turning in Limsa: 0 missed of 3,066, water and glow still on top. Compared with
  the exact marker in a busy plaza (owner, running, jumping, abilities): the counting rule was wrong in 50 of 3,898
  frames (1.3%), the exact marker missed 1 of 3,900. So: recommend leaving the game's reflections on; improve the
  fallback before relying on it.
- **Motion: solved.** RenderTargetManager `Velocity` (+0x650, R16G16F, full size) = (last - this position) in screen
  fractions. Against the camera matrices, three samples while turning: scenery right to 0.01 px for 90% of pixels,
  and character pixels carry their own movement. `gBuffers[3].xy` holds the same for characters only (scenery is 65504).
  Measured with the owner's current anti-aliasing setting; check again if that changes.
- **Ray Reconstruction: passed.** Runs inside the game from C# (`Render/Core/Streamline.cs`, Streamline 2.14.16), no C++
  helper needed. Test: `/fxshader rr` ruins the game's solid picture with grain (3 of 4 pixels black, the rest x4) and
  repairs it with the game's live depth, `Velocity` and G-buffer. At night in Limsa the repaired picture had paving
  joints, contact shadows and clothing detail back, also right after a camera turn. Not judged yet: daylight, crowds,
  fights, fine hair.
  - Standalone test with a known answer: error 0.45 -> 0.03 after one frame; 3.8 ms on the GPU at 1920x1080 (same size in
    and out); about 400 MB of video memory; no growth over 4,000 frames.
  - Cost in game: not visible in the frame time (10.6-11.3 ms with it on and off), because the game was waiting for the
    processor there. Count on the 3.8 ms once the graphics card is the limit.
  - It can only be started once per game session: after `slShutdown` a second `slInit` crashes inside the library. We leave
    it running across plugin reloads, keep one reference to its DX12 device, and reconnect (tested in game).
  - `EndFrame` (its `slHookPresent`) must run once per frame; we call it ourselves and never touch the game's swap chain.
  - Grain must differ every frame. With a frozen pattern it takes the grain for real detail.
  - NVIDIA's four files live in `pluginConfigs/FFXIVShader/nvidia`, not in this repository: `sl.interposer.dll`,
    `sl.common.dll`, `sl.dlss_d.dll`, `nvngx_dlssd.dll`.

## Milestone 2 so far (2026-12-15): first version running, owner testing

`Render/Core/CoreRenderer.cs` + `Shaders/Core.hlsl`, with `VolumetricEffect` (sky, clouds, haze) and `ToneMapEffect`
(camera). The main switch turns it on and off. **The old lighting system is deleted** (owner's go, same evening): 25 files,
about 4,900 lines, and its settings. Last commit with it: `97dac77`.
- **Black test passed:** lights off, the brightest solid pixel read back from the graphics card is exactly 0.
- Seen in Limsa: rain at 10:00-11:20, clear sky at 13:00-14:00. **Not judged yet:** sunset, night, and the picture in
  motion (screenshots right after a camera turn came out blank).
- Frame time at 1920x1080 (whole game, rainy Limsa): 16.2 ms with 1 light path per pixel, 19 with 2 (default), 27 with 4.
- **Our own light scale:** `VolumetricEffect` uses constants (`SkyScale` 0.4, `NightSky`); the measurement of the game's sky
  is gone. 0.4 is near what the measurements gave by day; the 0.057 in the saved settings was from dusk.
- **Overcast light:** our drawn clouds scatter light once and come out far too dark, so shade was black in the rain. A
  third of the sunlight the clouds take now arrives as even, neutral sky light (`CloudsTake` in Core.hlsl).
- **Hair-edge layer:** all its alpha channels hold transparency, not a material type. On the owner's hair it is mostly 0
  or 1, with soft values only at the rims. Each frame a pixel is hair or background at random by that value.
- **Sunshine (owner: "overexposed", "already better than everything we had").** Cause: the picture still went through the
  GAME's exposure and tone curve, made for its flatter light. Now `ToneMapEffect.OurPicture`: our own metering and the
  AgX film curve while our renderer shows the picture (+0.6 stops, contrast x1.3, saturation x1.25, chosen by eye at
  13:00 in Limsa). The owner's focus, vignette and colour settings still apply on top.
- Sun against blue sky, integrated from our own sky formula: sky light on the ground is 25% of the sun's at 25 degrees
  sun height, 14% at 45, 11% at 70. Plausible for a clear sky, so it was left alone.
- **Black lines on the character:** our posed copy does not line up exactly with the drawn body, so rays near its rims
  started inside the copy. They now start from the copy's surface when that lies up to 0.3 in front. Thin slivers are
  left in places (behind the shoulder, between hair strands); the real cure is a better matching pose.
- **Surfaces seen from behind** (cloth lining) were black: the game stores the direction of their front, now flipped.
- Known gaps: no lamps (milestone 4), so nights are only moonlight and glow; other players cast no shadows (5); rain
  does not make the ground wet (6); hair edges in front of the sky are still the game's; outdoors only.
- Found while deleting: clouds and haze took their sky light from that measurement, so with constants they were lit by the
  night colour at noon (now `AverageSky()`); and the character's colours for off-screen rays were learned in the old code
  (now in Core.hlsl).
- Still to do here: judge sunset, night and motion.

## Milestones

**0. Checkpoint.** Commit today's work as it is. It is all uncommitted since `2dd0264`.

**1. Prove it can work (three small experiments, nothing pretty).**
- *The cut:* replace the finished solid picture with flat grey after the see-through composite (#67) and before the
  forward passes (around #92). Pass: spells, water, names and menus still draw correctly on top.
- *NVIDIA Ray Reconstruction* (the AI denoiser and upscaler Cyberpunk uses) running in our DX12 device next to the game.
  Needs a small C++ helper. If it fails: NVIDIA NRD; if that fails: our own denoiser, with a lower ceiling while moving.
- *Motion:* `gBuffers[3]` was decoded as a velocity buffer for characters, but the old plan says it is unused with FSR.
  Measure it. If unusable, we compute motion from our own skinned characters.

**2. New core.** Sun and sky only, full bounces, shine included, outdoors. One shader, one denoiser, our own exposure.
The old block is deleted here.

**3. Your character.** Real textures, bumps, roughness and dye colours in the 3D copy. Skin with light scattering
under the surface, hair with stretched highlights along the strands, eyes with proper reflections.

**4. Lamps, rooms and studio lights.** The game's lamps with their real falloff, sampled with ReSTIR. Rooms without any
help from the game's ambient. Plus soft lights the owner can place by hand: the trailer close-ups get much of their look
from placed key and rim lights, which no amount of natural light reproduces.

**5. The world.** Bumps and roughness for scenery in reflections and bounces; other players, NPCs, mounts; then grass.

**6. Our own water, lit fog, rain.** Replace the game's water completely (owner's wish, 2026-12-15): moving waves,
traced reflections, the bottom seen bent through the surface, colour deepening with depth, light patterns on the sea
floor. Until then the game's water stays on top of our picture, which works.

**7. Real hair strands (experiment).** Grow strands from the game's flat hair strips. RTX 50 cards trace strands in
hardware. May not work well enough; nothing else depends on it.

## How close can it get?

| | Expectation |
|---|---|
| Light, shadows, bounces, reflections | Cyberpunk class. Known techniques, strong enough card |
| Skin, cloth, metal, eyes | A large step up. Limited by the game's texture detail |
| City views | Same kind of light, simpler buildings and trees: the trailer uses models the game doesn't contain |
| Hair and fur | Much better light on the game's flat strips. The trailer's separate strands only if milestone 7 works |
| Still shots | Closest of all: many seconds of light per picture |

## Risks

| Risk | Answer |
|---|---|
| The cut breaks water or effects | Found in milestone 1, before anything is built on it |
| Spell effects and water are drawn by the game in its own brightness | One fixed scale between our picture and the game's, chosen by us, not measured from its light |
| Ray Reconstruction won't run inside the game | Two fallbacks above |
| NVIDIA licence | Allows shipping the library inside an application under conditions. It forbids use that would put the SDK under an open-source licence, so check before any public release |
| A game patch moves memory we read | Sanity checks; fall back to the game's own picture |
| Crowds: copying many characters costs time | Nearest ones in full detail, the rest simplified |
