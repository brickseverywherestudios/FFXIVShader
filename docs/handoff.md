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

## Architecture as built
- **Hooks:** `PassRecorder` hooks `ImmediateContext.DoSetTargetCommand` and `SwapChain.Present`. Effects run
  in `Plugin.cs`, in order, inside the set-target callback, right before the game switches targets.
- **Bridge:** `Dx12Bridge` runs a DX12 device on the same adapter, with shared textures (RGBA16F/R32F work;
  RGBA32F doesn't open in DX11) and a shared fence.
- **Scene copy:** `WorldCapture`/`WorldAccel` build a BLAS/TLAS of the static world (bg models and terrain,
  about 860k triangles, diffuse textures and a few material constants). `CharacterScene` adds the local
  player only, CPU-skinned every frame, with the racial deform from `human.pbd`. Other players, NPCs, grass,
  VFX and animated objects are NOT in the copy.
- **Camera:** `RenderInfo.GetRenderCamera()` returns a snapshot copied at the start of the game update. The
  live camera is one frame ahead of the depth buffer and caused dark flicker while turning.
- **Effects** (each has a Settings class and a section in `Windows/DebugWindow.cs`):
  - `RtShadowEffect`: ray-traced sun shadows written into the game's sun mask (`Unk48`) before lighting.
  - `GiEffect`: one-bounce GI (DX12) plus the **full relight**. At the first switch to `UnkE0` after
    lighting, it splits the game's `LightDiffuse` into ambient, sun and lamps by a per-frame regression,
    throws away the game's ambient and sun, and relights with our sun (sun:sky ratio), last frame's GI
    (re-projected) and the game's lamps. A GGX sun specular ("shine") is added into `LightSpecular`.
  - `ReflectionEffect`: ray-traced mirror and glossy reflections, water detection, rain wetness.
  - `VolumetricEffect`: physical sky, Nubis-style volumetric clouds, god rays, "real air" aerial
    perspective. It also contains OLD effects that are now auto-disabled while the relight or the cinematic
    camera runs: a sun/shade tint and its own bloom.
  - `AoEffect`: an OLD screen-space AO, auto-disabled while the relight runs.
  - `ToneMapEffect` + `CinematicPost`: grade mode, our own curve, or the "cinematic camera" (Mode 2: the
    game's own tone curve, which looked best side by side, plus DOF focused on the player, grain, lens
    fringing, vignette and grading; an option switches to our own curve, auto exposure and bloom).

## State at handoff
- **Verified in game by eye** (Claude used computer use to look at the game):
  - The relight beats the game's lighting at dusk.
  - Midday looks bright and good **with volumetric clouds off**.
  - Our own film curve looked washed out next to the game's, which is why the cinematic mode now
    defaults to the game's curve.
- **Main known bug:** cloud coverage is a fixed setting (0.42) that ignores the game's weather, so clear
  days become overcast and dim. Planned fix: drive coverage from `EnvManager.ActiveWeather` (offset 39,
  byte; weather sheet ids 1 Clear, 2 Fair, 3 Clouds, 4 Fog, 7 Rain, 8 Showers, 10 Thunderstorms, 15 Snow,
  ...), eased over a few seconds. Not started.
- **Built but not yet seen in game:** the cinematic camera on the game's curve, the cinematic preset,
  player focus for DOF, and the PassRecorder shutdown fix (it is loaded, but no unload has happened since).

## Lessons
1. **Never tune blind.** Use computer use: request access to "FINAL FANTASY XIV Online" **and**
   "ffxiv_dx11.exe" (the window belongs to the second). Open the plugin with `/fxshader` in chat. Use the
   tonemap "Compare: left side = game's original" split and the 0/1 sliders for A/B tests. The owner's
   Weatherman plugin (`/weatherman`) sets time and weather for testing; its Reset weather button undoes it.
2. Effects piled on top of each other (old AO, old warm tint, a second bloom) and made the image grey and
   orange. Before adding an effect, check what else already touches the same thing.
3. Characters, NPCs, grass and VFX exist only in the game's G-buffer, not in our scene copy.

## Suggested next steps (agreed direction)
1. **Fresh review and restructure:** audit the code, delete or retire the legacy effects
   (`AoEffect`, the old relight and bloom in `VolumetricEffect`, test effects), and write
   `docs/architecture.md` (what each effect does, where it hooks, what it replaces).
2. Clouds follow the game's weather (above).
3. **Path-tracing phase:** keep the game's G-buffer for primary visibility (it has all content and
   materials) and replace the game's whole lighting composite with a real multi-bounce path tracer
   (ReSTIR-style) plus a proper denoiser. Do not drop the G-buffer for our own primary rays: NPCs, grass and
   VFX would vanish. A full RTX-Remix-style draw-call capture is the only way to own primary visibility,
   and it is a very large project.
4. Material work the owner asked for: skin subsurface scattering (the G-buffer has a skin flag), hair
   anisotropic highlights (hair physics comes from the game's bones, already read), water surface,
   refraction, raindrops and ripples, lens rain.
