# FFXIV Shader

A Dalamud plugin that lights FFXIV's world with its own path tracer. It runs DirectX 12 ray tracing next to the game's
DirectX 11 renderer and puts its picture in place of the game's before water, effects and menus are drawn. Sun, sky,
bounced light, shadows and reflections are all traced, then cleaned up by NVIDIA DLSS Ray Reconstruction.

**Development version: expect bugs.** Built and tested on an RTX 5070 Ti at 1920x1080, mostly outdoors in La Noscea.

## What's in it

- Path-traced sunlight, sky light, bounced light, shadows and reflections, with the game's lamps lighting the world.
- Its own water: waves from the wind, reflections, light on the bottom, foam on shores, rivers that flow downhill.
- A physical sky with layered clouds that follow the game's weather, god rays, the moon, stars and the Milky Way.
- One wind for clouds, waves, hair, leaves and flags; rain that wets the ground; drifting fog.
- Your own character's hair as real strands that move.
- A film-style camera (exposure, tone, bloom).
- A frame timeline that shows what each part of a frame costs.

## What you need

- An **NVIDIA RTX** graphics card (ray tracing and DLSS).
- In the game's graphics settings: real-time reflections **on**; upscaling on **FSR at 100%** (or off), not DLSS.
- About 50 MB for NVIDIA's files (fetched once, see below).

## Install

1. In game, type `/xlsettings`, open the **Experimental** tab. Under **Custom Plugin Repositories** paste
   `https://raw.githubusercontent.com/brickseverywherestudios/FFXIVShader/master/repo.json`, click **+**, tick
   **Enabled**, then **Save**.
2. Type `/xlplugins`, search for **FFXIV Shader** and install it.
3. **First start:** the plugin opens its window with a green box. NVIDIA's licence doesn't allow an open-source plugin to
   include DLSS, so click **Download from NVIDIA** there. It fetches NVIDIA's own release
   ([Streamline SDK 2.14.16](https://github.com/NVIDIA-RTX/Streamline/releases/tag/v2.14.16), 276 MB) from NVIDIA's
   GitHub and checks it is exactly NVIDIA's file. It then shows you NVIDIA's licences, and only if you accept, keeps the
   four files it needs and deletes the rest. Nothing about you is sent anywhere.

New versions show up as updates in `/xlplugins`.

## Using it

- `/fxshader` opens the window. `/fxshader toggle` switches between our picture and the game's own, to compare.
- `/fxshader timeline` opens the frame timeline: press **Capture frame**; mouse wheel zooms, dragging moves.
- The window's **Quality** slider sets the light paths per pixel (1 is the default; more is cleaner and slower).

## Known limits

- Built for outdoors. Dungeons, rooms and caves work but are less tested.
- Only your own hair is drawn as strands; other players keep the game's hair.
- Glowing weapons and spells don't light the world yet.
- Expect roughly 50-60 fps at 1080p on an RTX 5070 Ti; speeding it up is the next step.

## For developers

- [How it works](docs/architecture.md), [the plan](docs/renderer-plan.md),
  [what we learned about the game's renderer](docs/findings.md), [the latest session's log](docs/session-log.md).
- **Build:** `dotnet build -c Release` in this folder. It also compiles the shaders (DXC from NuGet). The plugin ends up in
  `FFXIVShader\bin\x64\Release\`.
- **Load your build in game:** `/xlsettings` > **Experimental** > **Dev Plugin Locations**: add the full path to
  `FFXIVShader\bin\x64\Release\FFXIVShader.dll`, **+**, **Save**. Then `/xlplugins` > **Dev Tools** > **Installed Dev
  Plugins** and enable it.
- **Publish a version:** on GitHub, **Actions** > **Release** > **Run workflow**, enter a version higher than the last
  (for example `0.1.0`). It builds the plugin, makes a GitHub Release with `latest.zip`, and updates `repo.json`, which
  is what the install link reads.
- Test orders for the running plugin go in `%APPDATA%\XIVLauncher\pluginConfigs\FFXIVShader\captures\run.txt`
  (`Render/Diagnostics/RendererTests.cs`).

## Credits and licence

This plugin is licensed under the AGPL-3.0 ([LICENSE.md](LICENSE.md)).

Uses NVIDIA DLSS Ray Reconstruction through NVIDIA Streamline. Each user downloads it from NVIDIA under NVIDIA's own
licences, which are kept next to the files (`nvngx_dlss.license.txt`, `streamline.license.txt`). NVIDIA, RTX and DLSS
are trademarks of NVIDIA Corporation. This plugin is not made or endorsed by NVIDIA or Square Enix.
