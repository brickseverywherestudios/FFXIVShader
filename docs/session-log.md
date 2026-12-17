# Session log, 2026-12-16

What got done in this session, what is unproven, and where work stopped. Newest first. Details: `findings.md`, `renderer-plan.md`.
Nothing from "While you were away" or "Before that, not committed" is committed or pushed.

## While you were away

| Finished | How it was checked |
|---|---|
| **Stars and the Milky Way**: three sizes of stars in different colours that twinkle, band with dust lanes and red clouds; turns with the moon. Own dusk and night sky behind them | In game at 19:00 and 22:00, clear and fair; ~90 FPS |
| **One wind**: hair, waves and clouds share it, its strength follows the weather (2 m/s in fog, 10 in showers, 17 in gales) | In game, also with a test storm of 15 m/s |
| **Rain on water**: rings nearby, roughness further off, none under roofs | Rings seen clearly on the pier's wood; on water only coded, too small to tell in my screenshots |
| **Wet ground**: surfaces get dark and shiny within half a minute, puddles on flat ground, dry again after about 4 minutes | Pier in rain: lanterns and character mirrored in the planks. Puddles on real ground not seen |
| **Rain clouds**: a closed grey deck instead of sunny gaps | Bench and game |
| **Our own fog**, lit by sky and sun, in drifting banks; a thin veil in rain and snow | Fog in game at noon, 17:00 and 22:00 |
| **Rivers flow** downhill with their waves, white water where steep | Direction checked in the game's files (5 models). The look only with a test that makes the harbour flow; foam reduced afterwards. **No real river seen** |
| **Weather you can see coming**: in the last 5 minutes before a change the next weather's clouds move in from where the wind comes from, rain curtains below | Forecast agreed with the game's real weather once. Clouds arriving seen with a test order; the far front only on the bench. **A real change not seen** |
| **Clouds keep their height** when you fly | Built, **not seen**: needs flying |

## After you came back

- **River at Raincatcher Gully** (you tested it): the calm part seemed to flow sideways, near the fall it was right. Cause: our
  waves also ran with the wind by themselves, faster than the slow current. Now the current carries them, and the light lines
  on the river bed too; slow rivers flow a little faster. Built, 0 errors; **you confirmed it flows right**. 27 ms per frame there with
  water over most of the screen (37 FPS before the change too, from your screen).
- The weather worked out by the clock matched the game's at every change this afternoon (8 in a row).
- **Committed** everything as `c9919d0` (local, not pushed).
- **Leaves, banners and flags in the wind** (after the commit):
  - The game's swaying now uses our wind (direction and strength by weather). Proved with an absurd test wind: the leaves
    flew off the trees. Found on the way: the game hands these numbers over in camera space, so the wind is turned to the
    camera before it goes in.
  - Our 3D copy sways too: the swaying objects within 60 m each get a moving copy, moved with the game's formula and each
    tree's own timer from the game's draws (matched by position), so shadows move with the leaves. 0.03-0.1 ms.
  - Fixed on the way: on 104 models (palms, trees, baskets) the second texture layer always showed fully (Lumina gave us the
    wrong vertex colour).
  - **Not seen yet**: shadows of swaying trees in a forest; only measured in Wineport, where few sway nearby.
  - Test order: `core sway 0|1` (our copy still / swaying).
- **Frame timeline** (`/fxshader timeline`, or the debug window's "Frame timing" tab; `timing window` / `timing frame` in
  run.txt): a micro-profiler-style window. Capture frame, then: history strip of the last 300 frames (captured one green),
  graphics card and processor tracks in levels (game passes and our work; our parts; our DX12 steps and timers inside our
  code), wheel = zoom, drag = move, double-click = zoom to a bar, right-click = fit; biggest-first lists; a text copy in
  captures/frame-timing-*.txt. Seen working in game.
- **One-click NVIDIA files** for testers: first start shows a box (and a chat line) that downloads NVIDIA's Streamline
  2.14.16 package (276 MB) from NVIDIA's GitHub, checks its SHA-256, shows NVIDIA's licences, and only after "I accept"
  unpacks the four files (each checked) and deletes the rest. Tested: unpacking and checking with the same package, offline;
  your existing files are recognised and the renderer runs. **Not tested: the real download** (276 MB); a tester's first click is it.
- **Your name removed** from the repository: one folder path in docs/handoff.md, also from the 18 unpushed commits
  (rewritten; backup branch `backup-before-name-removal`, local only).
- **First readings (Limsa/Wineport, 52-56 fps): the graphics card is the brake** (~18.5-19 ms a frame). Of it: our light
  7-9 ms, NVIDIA clean-up 3.1 ms, our sky/clouds/fog 1.5 ms, the game's own drawing ~5 ms (Unk68 1.7-1.9 ms the largest).
  The "6.6 ms of processor time" in our light step was the processor WAITING for the graphics card (a free frame slot,
  0-4.8 ms) plus ~1.2-1.5 ms handing the game's queued drawing to the driver; our own processor work is small.

## Not done, and why

1. **Dungeons and other dark places**: need you to enter one. The light there has only been seen in a simulation on the pier.
2. **Leaves, banners and flags in the wind**: built, see below; needs your look in a forest.
3. **Grass**: waiting for your decision (our own grass, or the game's).
4. **Also open**: strand hair for other players, hats with the new hair, glowing weapons and spells at night, studio lights, looking from under water, snow that settles.

## Where you can help (a few minutes each)

- A dark dungeon: can you see where you are going, does it still feel dark?
- Any river: does it flow the right way, is there too much foam?
- Fly up high: do the clouds stay where they are?
- Pause Weatherman for a while: does the next weather come in from one side?

## Before that, not committed

- Our own moon with seas and craters, and its path of light on the water.
- Night and places without a sky: darker nights, warm lamps, a soft light of the place in caves and rooms.
- Lens flare and sun glare fade behind our clouds; glowing corals show their pattern instead of blue patches.
- Layered clouds (three heights) and god rays.
- Our own water: waves, reflections, light on the bottom, shores with foam and wet sand.

## Committed (local, not pushed)

- `216bb7a` ground placed by the zone's terrain file; `1d18047` grass in the ray-traced scene (since switched off);
  `36172c3` hair strands, lamps, other characters, real scenery surfaces.

## Test orders added (captures/run.txt)

`core wind N` (m/s, -1 = weather's), `core flow 1|0`, `core front N` (percent of the way, 0 = off).
