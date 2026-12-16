# Plan: a real path tracer for FFXIV

> **Paused 2026-12-15.** A replacement is proposed in [renderer-plan.md](renderer-plan.md). Kept for its history.

## The idea

Keep what the game is good at: deciding what is on screen and what it is made of (the G-buffer: colour,
surface direction, roughness, distance). Replace what it fakes: all of the light. For each pixel we follow
light through our 3D copy of the world, bouncing several times, the way film renderers do.

The raw result is grainy, because only a few light paths per pixel fit in a frame. A *denoiser* turns the
grain into a clean picture using neighbouring pixels and previous frames. Most of the quality of a real-time
path tracer comes from that and from choosing the right paths to follow.

We do NOT draw the first hit ourselves: NPCs, grass and effects exist only in the game's own picture.

## Rules for every phase

- It ends with something you can switch on and off in `/fxshader` and judge by eye.
- The old way stays available until the new one wins side by side. Then the old one is deleted.
- Same test spots each time: Costa del Sol pier at 13:00, 17:00 and 23:00 (Weatherman), one interior with
  lamps, and a close-up of your character's face. Clear, Clouds and Rain for anything touching light.

---

## Phase 0: Solid ground (done, 2026-12-15)
Clear the problems that would poison everything after.

**Result:** the G-buffer is decoded from the game's own shaders (findings.md), and skin (33), hair (35) and gear
have their own material types. The sun comes from `SunState` and the 18:00 gap is bridged. The per-pixel copy is
shared, and our lighting uses the bumpy normals. Phase 2 should know two things: on skin and hair the "metal"
channel means something else, and the see-through layer has its own shadow mask (`UnkC0`) and light textures.

- One source for the sun (direction, colour, day or night) used by every effect, not dependent on the game's
  shadow data. This also fixes the gap at twilight.
- One shared copy of the per-pixel data for DX12 instead of three.
- Work out, with the texture viewer and data dumps, what every G-buffer channel means: roughness, metal, the
  skin flag, hair. Today roughness is an educated guess ("green looked like it") with a manual scale.
- Understand the see-through layer the game uses for hair and leaf edges. It is lit separately, so it must be
  relit separately, or hair will keep the old light while faces get the new.

**You test:** step through sunset with Weatherman from 17:00 to 19:00. No moment where the sky or the light
jumps. A new "material" view shows skin, hair, metal and stone in clearly different colours.

## Phase 1: The reference picture (photo mode) (done, 2026-12-15)
The path tracer in its simplest, most correct form: many bounces, sun, our sky and clouds as light, the game's
lamps, glowing surfaces. No denoiser. It simply keeps adding paths while the camera is still.

This comes first on purpose. It is the fastest route to the screenshots you want, and it becomes the "right
answer" that every faster version is compared against.

**You test:** photo mode on, camera still. The picture starts grainy and cleans up over some seconds. Compare
with the current relight: light reaching under roofs, colour bleeding from walls, lamps lighting rooms.

**Result:** "Path-traced lighting" in the Shader pack tab. About 500 paths per pixel in 10 seconds; 58 FPS while
tracing at 1080p (70 without). Checked at the Costa del Sol pier at 12:00 (real sunlight and shadows, sky-lit shade)
and 17:00. Open for later phases: the real sun versus the game's raised shadow light at low sun (architecture.md
"Known gaps"); lamps on visible surfaces (Phase 2); indoors (needs a sky map that isn't the sky).

## Phase 2: Take over the lighting

Split into four parts, each tested in game by the owner:
1. **One sun** (built 2026-12-15): the real sun position for every effect; the moving-camera relight takes the same
   sunlight (`PhysicalSun`) and its bounce light sees the same sky map, so stopping the camera no longer jumps (checked
   at noon); clouds shadow the SUN through a cloud shadow map (`VolumetricEffect`), not the finished picture; the path
   tracer lets your character shadow itself; moving characters no longer ghost in the averaged picture.
2. **Lamps and glow** (built 2026-12-15, owner testing): the game's own lamp light on the visible surfaces, times our
   ray-traced lamp visibility (one resampled lamp per pixel per frame, shadow-tested in the GI pass and averaged over
   frames); glowing pixels (`gBuffers[4].a > 0` on scenery) keep it unchanged. The path tracer adds the lamps'
   highlights. Our own lamp formula was far too bright indoors (findings.md). Switch: "Lamp shadows".
3. **Hair edges and leaves** (built 2026-12-15, owner testing): the see-through layer (`SemitransparentLightDiffuse`)
   is relit right before the switch to `Unk68` (#57) with the same relight shader and constants as the solid layer, its
   own G-buffers and depth (`UnkE8`), the game's see-through shadow mask (`UnkC0`), and the GI / lamp visibility of
   the solid surface behind it. Not yet: our ray-traced shadow for this layer, its highlights (the game's), and in
   the path-traced still it uses the moving-camera light. Switch: "Hair edges and leaves too".
   Also open from part 2: lamp light bounced inside rooms (our lamp formula has the wrong shape); indoors the game's
   room light is kept under roofs ("Indoor fill"). Owner: rooms look good from outside, a bit off from inside.
4. **Detail in reflections, then retire** the old pieces. Done so far (2026-12-15): the 3D copy has the models'
   smooth vertex normals (`PoolUvs` is float4: uv + octahedral normal; `ShadingNormal` in RtCommon.hlsli), so curved
   surfaces aren't faceted in reflections and bounce light. Deferred: normal maps and roughness for the 3D copy
   (needs tangents and more texture memory), and retiring `RtShadowEffect` / the relight fit / most of
   `ReflectionEffect`: they are still the fallback where the path tracer has no history, and give the lamp
   visibility and the calibration. Retire them once Phase 3 covers everything.
The path tracer writes the game's light textures (`LightDiffuse`, `LightSpecular`) completely. No more fitting
and subtracting the game's own sun, ambient and lamps. Cloud shadows dim the sun itself, and bounce light comes
from our real sky. Shadows, bounce light and reflections become one system.

**You test:** a slider from "game light" to "ours". At 1, nothing of the game's light is left: switching all
our lights off in the debug view must give black.

**Also in this phase:** give our 3D copy the game's normal maps and roughness, not only colour, so reflected and
bounced-off surfaces look as detailed as directly seen ones; and light from spell effects (fire, spells) in the bounce
light.

**Retires:** `RtShadowEffect`, the relight fit and bounce pass in `GiEffect`, and most of `ReflectionEffect`.

## Phase 3: Clean while moving

Started 2026-12-15:
1. **Path tracing while moving** (done): the history is ping-ponged (`AccDiffuseA/B`, `AccSpecularA/B`); each pixel
   follows its surface to last frame's position (re-projection with the previous view, same-surface check by
   distance) and keeps at most "Frames of history while moving" (24) frames; shine keeps ~6 while moving. The relight
   re-projects last frame's result (`PtMoving`) like the GI, falling back to the old lighting where there is none.
2. **Denoiser** (done, first version): `Shaders/PtFilter.hlsl`, 4 a-trous passes on the picture handed to the relight
   (not the history), strength from each pixel's history length. Checked in game: moving looks almost like still;
   66 FPS at 1080p.
   Owner test in Limsa (2026-12-15) found: a bright halo around moving characters, no shadows from other
   characters, flat character lighting, 45-50 FPS. Fixed the same evening: the relight borrows history from a nearby
   spot of the same surface when its own spot was just uncovered (no halo); other players and NPCs (not in our 3D
   copy) get the game's own shadow within 2 m of their feet (`NearbyCharacters`, nearest 48, debug view 7); the
   denoiser follows the normal-mapped normals and blurs characters half as much; while the path tracer lights the
   picture, GI uses 1 ray, the separate ray-traced sun shadows are skipped and the path tracer uses 2 bounces while
   moving. Limsa: 46 -> 50-52 FPS. (A test along the game's shadow-light direction didn't line up with the game's
   character shadows; see findings.md.)
3. **Speed while moving** (done): the shine isn't traced while moving (the moving picture doesn't use it; it starts
   over when the camera stops, `StillFrames`), and only half the pixels are traced each moving frame (checkerboard,
   the rest keep their history). Limsa plaza: 50 -> 64 FPS moving, 58 still; 87 with everything off.
4. Next: ReSTIR-style lamp sampling (less lamp noise; note it does NOT fix our lamp falloff formula, which needs
   the game's attenuation curve), path-traced shine while moving (needs its own denoiser), then retire the old pieces.

Also: a master switch (top of the window, `/fxshader toggle`, `on`, `off`) skips every effect for comparing with the
game's own picture.
Bug found on the way: the lamp brightness match ran away to x4 in daylight (fit error read as lamps); now measured
only when the sun is weak (daylight < 0.3) and capped at 0.5.
- *Choosing better paths* (ReSTIR): pixels share good light paths with neighbours and the previous frame. This
  is what makes hundreds of lamps possible; Costa del Sol alone has about 500.
- *Denoiser*: first our own, improved from what we have. Then try NVIDIA's NRD library, which is made for
  this. It means shipping an extra DLL, so its licence and size need a check before we commit to it.
- *Motion data*: where each pixel was last frame, including moving characters. The game has a texture for
  this but leaves it unused in your current FSR setup, so we may have to compute it.

**You test:** walk and turn the camera. No crawling grain, no ghost trails behind your character, no lag when
a light changes. Stop moving: it should settle to nearly the Phase 1 picture.

## Phase 4: Everyone else in the scene
Other players, NPCs, mounts, then grass and moving objects, in the 3D copy. Character loading already works
for you; this extends it, with a limit on how many and how far.

**You test:** stand next to an NPC at noon. They cast a proper traced shadow and show up in a puddle. Then a
crowded city, for speed.

## Phase 5: Skin and hair
- **Skin:** light goes in, scatters, and comes out nearby (subsurface scattering). Softer shadow edges with a
  hint of red, and ears glowing when lit from behind.
- **Hair:** highlights stretched along the strands instead of round spots, with a second, hair-coloured one.
  Needs the strand direction: from the model if it is there, otherwise estimated from the picture.

**You test:** face close-up at 17:00, side-lit and back-lit, effect on and off. If it looks like wax, it is
too strong.

## Phase 6: Water and rain
- **Water:** see the bottom bent by the surface (refraction), the colour deepening with depth, waves from our
  own ripple pattern, and bright light patterns on the sea floor.
- **Rain:** rings on puddles and water, drops and streaks on surfaces, and drops on the camera lens as an
  option.

**You test:** the pier in Clear and Rain. Stones under shallow water shift as the camera moves; rings appear
only where rain can reach, not under roofs.

## Phase 6b: Lit air and motion
- **Lit fog:** air that the path tracer lights, so shafts come through real gaps in trees, windows and dust in
  interiors (today's god rays only know the clouds and the game's shadow map).
- **Motion blur:** from the game's own motion data (`gBuffers[3]`), as a camera option.

**You test:** a forest at 17:00 with light fog; a quick camera turn with motion blur on and off.

## Later, separate from the renderer
Hair and cloth movement beyond what the game animates (physics on the game's bones).

## Phase 7: Polish
Speed presets (explore / screenshot), removing what has been replaced, one-click looks tuned to the new light.

---

## Why this order

- Phase 0 before anything, because wrong material or sun data looks like a path-tracer bug and wastes days.
- Phase 1 before 3, because a denoiser can't be judged without knowing the right answer.
- Skin, hair and water after Phase 2, because they plug into the new light. Built now, they would be rebuilt.

## Biggest risks

| Risk | What we do about it |
|---|---|
| The hair / leaf-edge layer can't be relit cleanly | Investigated in Phase 0, before anything depends on it |
| The scenery copy has only simplified materials (colour, glow), so reflections of detailed things look plain | Add normal and roughness textures to the copy in Phase 2 if it shows |
| A game patch moves the memory we read | Every read is checked for sanity and falls back to the game's own look |
| Too slow at your resolution | Trace at half resolution and scale up; photo mode always runs at full quality |
