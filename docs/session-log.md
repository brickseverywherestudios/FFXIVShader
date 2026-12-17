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

## Not done, and why

1. **Dungeons and other dark places**: need you to enter one. The light there has only been seen in a simulation on the pier.
2. **Leaves, banners and flags in the wind**: researched, not built. The game moves them on the graphics card, our 3D copy stands still, so their shadows would not match. First
   step done: the game's formula is found (`findings.md`, "How the game sways leaves and flags"). Two jobs remain: give the game's wind our
   direction and strength, and move our copy the same way. I stopped before that on purpose: it changes how the whole 3D scene is
   updated every frame, and everything above should be looked at and committed first.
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
