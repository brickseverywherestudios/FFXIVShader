# Plan: our own renderer (approved by the owner, 2026-12-15)

Replaces an earlier path-tracing plan (in the git history, before 2026-12-16).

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
    `sl.common.dll`, `sl.dlss_d.dll`, `nvngx_dlssd.dll`. The DLSS licence forbids shipping them in an open-source
    project, so each user fetches them from NVIDIA's GitHub release (`Render/Core/NvidiaFiles.cs`: pinned SHA-256 of the
    package and of each file, NVIDIA's licence shown and accepted before anything is unpacked).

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

*State, 2026-12-16:*
- **Lamps: done, seen outdoors by day and night.** `LightCapture` collects every lamp twice a second and sorts them into a
  grid of 4 m cells around the camera (the 24 strongest per cell); colours are read again every frame (flicker). Core.hlsl
  picks one lamp per light path by its strength at that spot (`PickLamp`), with one shadow ray, also at every bounce, on
  skin and hair. No measurable cost in a camp (39 lamps, light 8 ms). The first 35 cm around a lamp cast no shadow (its
  housing). Not ReSTIR yet: to judge in a city at night. Fading follows each lamp's falloff type since the overexposed hall
  in Limsa (owner: "Good now"); the night camp was not looked at again after that.
- **Halls inside a city (Limsa): done, seen by day.** They belong to the outdoor zone, so sky and sun stay on; tubes and
  windows as the game's. 1 light path is the default (owner: no visible difference from 8).
- **Zones of their own (inn, house, dungeon): fine, says the owner.** No sky and no sun (`SunState.Indoors`). What is left of
  this milestone (studio lights, glowing weapons at night) has low priority.
- **Effects at night:** spells and glowing weapons burn out: the game draws them at its own brightness and our night exposure
  lifts them.
- Studio lights: not started.

**5. The world.** Bumps and roughness for scenery in reflections and bounces; other players, NPCs, mounts; then grass.

*State, 2026-12-16:*
- **Other characters: done, seen in a Limsa crowd** (`CrowdScene`, `CrowdPose.hlsl`). The nearest 64 bodies within 45 m: players,
  NPCs, monsters, mounts, minions, and everyone's weapons (the player's too). Posed for the moment being drawn, like the
  player. 35 of them cost 0.2 ms; 5-6 mm off the drawn ones on average, 7-9% of their pixels too far off to use (not looked
  into). Small textures (128 px), no strands.
- **Scenery surfaces: done.** Both layers, real tint, roughness and bumps for what rays meet; bumps and highlights only on
  what a reflection shows (bounced light doesn't need them). Not yet seen: people and bumps in a real mirror-like surface.
- **Grass: off; the game's grass is lit as before** (owner, 2026-12-16). Our copy (`GrassCapture`, switch "Grass in our
  copy" in the debug window) put dark streaks on the field. View 10 ("Our copy alone") showed why: low, wide, blobby sheets
  where the game has tall thin tufts. Causes: the plant sizes are guessed from the files (about 1.5 times too wide), the
  pictures are loaded at a quarter of their size (blades melt into blobs), only a third of the plants are kept, and they
  stand still. Cost about 2 ms (67 -> 58 FPS). The owner may replace the game's grass with our own instead: see 11.
- Scenery that moves (banners, doors, ships, leaves in the wind) still stands still in the copy.

**6. Our own water, lit fog, rain.** Replace the game's water completely (owner's wish, 2026-12-15): moving waves,
traced reflections, the bottom seen bent through the surface, colour deepening with depth, light patterns on the sea
floor. "Stunning" is the bar (owner, 2026-12-16). Until then the game's water stays on top of our picture, which works.

*Steps (2026-12-16), each ends with the owner's look:*
- **W1 Find the water: done.** The game's visible water draws are recognised and can be skipped (order "core nowater 1");
  the riverbed shows under it, lit by us. Our copy has water surfaces from objects (rivers, ponds); the sea (the
  terrain's water plates) is not in it yet.
- **W2 First water: built, the owner judges** (switch "Our own water (test)", order "core water 0|1"). By a waterfall in
  Middle La Noscea: ours on 550,000 pixels, light 4.5 -> 5.8 ms. Clear turquoise where the game's is grey-blue and
  milky: ours lets the bottom show through much further. Colours are ours (no number from the game's light), not yet
  the water material's. That zone's sea is made of objects; water plates were not met yet (log line "Sea:").
  Done as planned: In Core: find the water surface along each view ray, reflect
  (traced: sky, sun, land, people), let the bottom show through, darkened and coloured by the depth of water in between,
  mixed by angle (Fresnel). The denoiser sees the water surface, not the bottom. The game's water off while ours is on.
- **W3 Waves: built, the owner likes it.** 44 waves from wind and open width, with gusts (ruffled and smooth patches) and
  sharp crests; no repeats. The wind is fixed (6.4 m/s) until 8. Seen at a lake; the open sea not yet. Owner on W2: "better,
  but still quite artificial", wants it "as good and realistic as possible".
- **W4 Light under water: first version built with W3.** The view bends into the water (traced), sunlight dims on the way
  down and is gathered into moving lines on the bottom. Not seen clearly yet: needs clear shallow water in the sun.
  Light 13 ms with water over more than half the screen at the lake (42 FPS).
- **W5 Shores: second version seen working at Costa del Sol** (first one: "Shores dont work"). One wave after the other
  (every 7.5 s at sea, 3 s on ponds) breaks in shallow water, runs up in ragged tongues (up to 10 cm of height), slides back
  and leaves foam lace and wet ground. Foam around posts, rocks and people by five short rays under the surface. 57 FPS.
  Not seen yet: foam at posts and cliffs, lake shores. Left: rivers flowing downhill; waterfalls stay (owner: "fine").
  Owner on W3 in the harbour: "AMAZING. Look at those reflections"; the bright green on stone under water "looks great":
  keep those colours.
- **Rivers: built**, seen only with a test order. **Rain rings, wet ground, fog: built.**
- **W6 Later:** looking from under water (diving zones).

**7. Real hair strands.** Came early and works for the player: see "Strand hair" below. Left: hats and other characters'
hair edges unseen in game, H7 (other players).

Owner's wishes of 2026-12-16 (details are first thoughts, nothing researched or built):

**8. One wind for everything.** A single wind (direction, strength, gusts travelling over the land) that follows the
weather and is read by everything that moves: hair, clouds, water waves, rain, then foliage, banners and flags. Today hair
and clouds each have their own. Hair must feel it according to its strength. Foliage and flags are the hard part: the game
moves them itself on the graphics card, and our 3D copy of them stands still. Find out how the game moves them first.
The wind itself is small and comes before 6, because waves need it; foliage and flags come with or after 5.

*State, 2026-12-16:* hair, waves and clouds share one wind (`Render/Scene/Wind.cs`). Foliage, banners, flags: not started.

**9. Better clouds: first version built, the owner judges** (2026-12-16; asked for "realistic, layered clouds" with three
photos of a real sky: torn veils, soft sheets with gaps, dark bellies with blazing edges against the sun).
- `Render/Effects/CloudShader.cs`: three layers with their own heights, winds and shapes: low (800 m, sheets to heaps,
  marched in 3D), middle (2.6 km, thin and torn), high (7.5 km, ice threads, flat). Same code for picture, sky map (so
  reflections and the light on the ground) and cloud shadows. Looks per weather in `WeatherClouds`.
- Seen in game at noon (clear, fair, dramatic, overcast; 72 FPS, clear sky 74). Low sun, sunset and night only on the test bench.
- God rays rebuilt on the owner's wish ("maybe a bit better god rays?"): shadows from the cloud shadow map, and the
  difference between lit and shaded lines of sight brought out on purpose, else the beams average out to an even glow.
- Left: rain and storm seen in game, clouds keep their height when the camera flies up, one wind with 8.

**10. Weather you can see coming (much later).** FFXIV's weather follows from the time alone, so the next one is known
ahead. A rain or storm front stands on the horizon and moves in with the wind, arriving when the game changes the weather;
dark base, curtains of rain below it, then wind, rain and wet ground; afterwards it clears from one side. Needs 8, 9 and the
rain of 6, and clouds that differ from place to place. Not possible where Weatherman or a story scene sets the weather.

*State, 2026-12-16:* first version built (`WeatherClouds.Front`): the next weather's clouds move in over the last 5 minutes, with rain
curtains. A real change not yet seen.

**11. Our own grass (owner's idea, 2026-12-16; nothing decided).** Replace the game's grass completely, like the water in 6:
grass we grow, light and move with the wind of 8, so what is drawn and what casts shadows are the same blades. The other
way, copying the grass the game draws each frame (as for characters), would match today's look exactly but stays the
game's grass. Decide before touching grass again.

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

**Milestone 3, state on 2026-12-16 (not committed):**
- Night: the camera makes up only half the brightness difference, so night stays dark and lamp glows don't burn out.
- Skin: light spreads under the surface (`SkinEntry`) and comes through thin parts (`ThroughSkin`; thickness is measured
  straight through the body, towards the sun it drew red rims). Ears glow orange against the sun.
- Eyes: the game stores no smooth normal for them (we read garbage before); wet layer on top.
- Hair: strand direction = the hair texture's U axis (`CharCorners`, view 6), `HairShine`, real gaps from its texture.
- Real colours in the 3D copy (`CharacterTextures`, view 7): skin, hair, gear with live dyes. Eyes and face overlays keep
  their learned average colour. No bumps or roughness there yet (only matters in mirrors).
- Character rays start on the matching surface of our copy (hair on hair, skin on skin), 1 cm out. 3 mm was tried: dark
  blotches where our copy's skin lies just under cloth.
- Hair edges: see findings.md, "The see-through layer". The game's second drawing of them is undone (`UndoGameHair`).
- To do: hair edges in front of the sky are still the game's. Judge eyes close up, sunset, night, motion.

## Strand hair (owner's wish; reviewed and re-planned 2026-12-16)

**Goal:** the game's hair is gone completely; long hair is real strands that behave like hair; ears and tail have fuzz
that moves when you walk. Grown automatically for every hairstyle, no hand grooming.

### What the review found
- **Direction was wrong.** The code assumed hair runs along the texture's U axis. Locks are painted curved and diagonal,
  so strands crossed the hair (dark stripes), and step 3's shine was off too. Now read from the painting (`HairPicture`,
  structure tensor of the mask's alpha). Checked outside the game first.
- **Ears are part of the hair model** (bones `j_mimi_*`; the tail `n_sippo_*`). They got long hair; now short fuzz.
- **The game's hair was still there** and decided which pixels are hair (solved in H2, with its pale outlines).
- **Highlights come in blocks.** Strands bend only where the ribbon's few triangles bend, so whole patches light up at
  once. They need smooth curves and a smoothly turning direction.
- **Too dark.** Light stopped by a strand is lost; in real hair it bounces on from strand to strand.
- Cost now: 4.2 ms close up (13.7 -> 17.9 ms), 54,000 strands, 648,000 segments.

### Steps (each ends with the owner's look)
- **H1 Growing: done.** Direction from the painting, clumps, fuzz on ears and tail.
- **H2 Take the game's hair out: done** (`HairDraws`). The player's hair and tail draws are skipped, only while our picture
  and strands are up; nothing in the game's memory changes. Other players keep theirs, also with the same hairstyle.
  Chosen over the empty hair picture: that would have meant changing the game's materials.
- **H3 Draw hair everywhere it is: first version done** (came with H2, needed without the game's hair). Rays look for hair in
  every pixel around head and tail; between strands a dull underlayer (our copy of the ribbons); hair over the sky is
  mixed by coverage (`HairOverSky`); depth for water, effects, haze and focus; movement from last frame's strands.
  To judge: walking and running, effects in front of the hair, water behind it.
- **H4 Light like hair: done**, seen standing still in daylight fog: smooth highlights, depth, no blocks. Strands are smoothed into curves and their direction turns
  gradually; every strand leans slightly its own way. Light is dimmed and warmed by each strand it passes
  (`ThroughHair`), also on its way to the face and clothes. Cost: 4 ms in a swamp (26.6 with, 22.8 without), after two savings: the strands' tree is
  adjusted instead of rebuilt (fresh every 120 frames), and rays that miss a ball around the hair skip the search. Underlayer sheets no longer block light for strands.
- **H5 Movement: second version in the game, the owner judges.** The first one simulated all 54,000 strands one by one: they
  drifted apart into a cloud of frizz and rippled while running ("horrible"). Now 800 guide hairs are simulated
  (`StrandSim.hlsl`), one per group of strands that lie together from root to tip (`StrandGrowth.Group`), and every strand
  follows its nearest three (`StrandPose.hlsl`). Hair on the skull lies still. The hair feels 60% of the head's movement and
  55% of its turns. Time between poses is the game's, not ours (the difference jolted the hair every frame).
  Judge changes in `tools/hairlab` first (`dotnet run -- sim`): stand, run, turn round, stop, jump, uneven frames, as pictures
  and numbers. Free ends while running 2-3 cm off their place on average, turning 6-7, back at rest within a second.
  Strands run on from sheet to sheet (`NextSheet`), one hair from scalp to tip. The sheets are underlayer only where hair
  doesn't move (skull, ears, tail). To do: hair against clothes (a hood pokes through, as it does in the game).
- **Clothes: done, seen in game.** Guide hairs look outwards from neck, chest and shoulders with short rays (`OnClothes`); upper
  body clothes within 8 cm push the hairstyle out to 1.2 cm above them. A vest's hood that pokes through the game's own hair
  is now fully covered. 0.1 ms.
- **Hats: built, not tested.** The parts of the hair the game really draws are watched (`WatchHairParts`); when a hat hides
  some, the hair regrows without them. Strands less than a centimetre above something worn on the head stay hidden.
- **Game-drawn hair edges (other players, NPCs, leaves): built, not seen close up.** Once our picture is in the scene, the
  game's draws lit by `SemitransparentLightDiffuse` are skipped (`HairDraws.SkipLayer`); we draw that layer ourselves, also in
  front of the sky. Leaves in it are lit as scenery now, not as hair.
- **H6 Speed: done** (2026-12-16, night storm in the Black Shroud camp, 1920x1080, 2 paths): 32.8 -> 18.8 ms per frame. Hair
  9-12 -> 1.7 ms. One ribbon per strand turned its own way (was two crossed); half the strands twice as wide beyond 0.9 m, a
  quarter beyond 2.5 m, an eighth beyond 6 m (strands are in random order; photo mode shows all); one light path for hair;
  fewer strands counted for light from around. Scenery: surfaces rougher than 0.45-0.65 take their shine from the light
  already gathered instead of tracing a second path (characters keep theirs).
  `GpuTimes` shows every step: character 0.3, hair movement 0.3, hair tree 0.2, scene tree 0.2, light 8.8, clean-up 3.1 ms.
  The RTX 50 hair shapes are not needed for now: movement and tree together are 0.5 ms.
- **H7 Other players,** nearest ones only.

`tools/hairlab` draws ribbons and strands of a hair model outside the game (needs only the game's files).
