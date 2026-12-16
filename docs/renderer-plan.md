# Plan: our own renderer (proposed 2026-12-15, waiting for the owner's go)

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

**6. Water, lit fog, rain.**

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
