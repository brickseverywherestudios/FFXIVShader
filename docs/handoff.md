# Handoff: FFXIV World-Space Shader Plugin (2026-12-15)

## The project and the person
- Dalamud plugin for FFXIV (DX11 game) that adds a DX12 ray-traced renderer next to it on the same GPU
  (RTX 5070 Ti). Repo: the project folder, branch `master`.
- Goal: screenshots that make people say "there's no way that's FFXIV", in the spirit of Minecraft shader
  packs, FF7 Remake and FFXV. Looks matter more than frame rate.
- The owner has no graphics or programming background: Claude writes all the code. Explain things in plain
  words, without jargon.
- Rules: commit only when asked, push only when explicitly asked, work on `master`. The git identity is
  repo-local. End commit messages with the `Co-Authored-By` line the owner's tooling provides.
- Build with `dotnet build -c Release` from the repo root. It also compiles the DX12 shaders (DXC, `.cso`
  embedded). The game runs the dev plugin from `FFXIVShader/bin/x64/Release`, and **Dalamud auto-reloads it
  when the DLL changes**. Unloading used to crash the game (a hook race, now fixed in `PassRecorder`), but
  avoid rebuilding while the owner is mid-session without telling them.
- `docs/findings.md` is the reverse-engineering log: render targets, the pass order, the sun and shadow
  data, character models, the relight. Read it first.

## Architecture
See [architecture.md](architecture.md): the frame in order, every part, what it replaces, and known gaps.

## State (2026-12-15, evening; restructure and weather clouds not yet committed)
- **Done and seen in game:** files sorted into `Render/Core`, `Scene`, `Effects`, `Diagnostics`; old effects removed;
  clouds follow the weather (Clear, Fair, Clouds, Fog, Rain, Showers and Snow checked by eye around midday); sun direction
  fixed, which switched on our sky, sunlit clouds and god rays by day for the first time; rain wetness works;
  noon horizon colour fixed; plugin reloads without crashing (nine in a row).
- **Built, not seen in game:** Thunderstorms, dust storms, the manual cloud sliders, god rays judged on their own.
- **Phase 0 of the path-tracing plan: done and checked in game** (same evening, also not committed): G-buffer
  decoded, material view, one sun source (18:00 held for 2.5 minutes without falling back), shared DX12 inputs,
  character test by material type, the relight uses the bumpy normals.
- **Phase 1: done and checked in game** (not committed): path-traced lighting while the camera is still, at noon
  and 17:00 on the pier. Debug views in its section; the pixel probe shows the numbers.
- **Phase 2 part 1 (one sun): built, owner testing** (not committed). See path-tracing-plan.md, Phase 2.
- **Known gaps:** listed at the end of architecture.md.

## Lessons
1. **Never tune blind.** Use computer use: request access to "FINAL FANTASY XIV Online" **and**
   "ffxiv_dx11.exe" (the window belongs to the second). Open the plugin with `/fxshader` in chat. Use the
   tonemap "Compare: left side = game's original" split and the 0/1 sliders for A/B tests. The owner's
   Weatherman plugin (`/weatherman`) sets time and weather for testing; its Reset weather button undoes it.
2. Effects piled on top of each other (old AO, old warm tint, a second bloom) and made the image grey and
   orange. Before adding an effect, check what else already touches the same thing.
3. Characters, NPCs, grass and VFX exist only in the game's G-buffer, not in our scene copy.

4. **A value checked in one situation is not checked.** The sun direction was verified only against the moon, and was
   backwards all day. Check at noon, sunset and night, and in more than one weather.
5. **A slider that does nothing is a clue.** "Our sky" and "Sunlight on clouds" had no effect; both traced back to the
   sun being underground.
6. Camera by computer use: hold the arrow keys (0.2 to 0.5 s). Mouse drags jump to the limit. Click the chat box before
   typing `/fxshader`. A solid dark grey screenshot is a capture glitch: take another.
7. Check DX11 shaders offline before reloading the game: compile the `*Hlsl` constants of the built DLL with
   `D3DCompile` (target ps_5_0, `D3DUtil`'s vertex shader text in front). They otherwise fail only in game.

8. To learn what the game does with a texture, read its shaders: extract `shader/sm5/shpk/*.shpk` with Lumina, cut
   out the `DXBC` blobs and run `D3DDisassemble`. The names of constants and textures are kept.
10. **Read numbers on the GPU side before theorising.** Phase 1 lost an hour to a wrong theory; a pixel probe on the
    DX12 side found the real cause (an unmeasured sky calibration) in one go.
9. Weatherman's time slider moves in whole hours, at about 4.7 px per hour (00:00 at x = 111 of 1456). Click it; never
   type: keys go to the game (hotbar).

## Next steps
[path-tracing-plan.md](path-tracing-plan.md): Phase 2 part 2 (lamps and glow), after the owner's test of part 1. The
owner tests in game from a checklist after each build (memory: owner-tests-in-game).
