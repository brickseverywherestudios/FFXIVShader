# FFXIV Shader

A Dalamud plugin that replaces parts of FFXIV's own rendering while the frame is being drawn: ray-traced sun
shadows, bounce light and reflections (DX12, next to the game's DX11), a physical sky with volumetric clouds that
follow the game's weather, and a cinematic camera. Everything runs before the game's UI, so menus stay untouched.
Built for screenshots; needs a graphics card with ray tracing. Experimental.

- [How it works](docs/architecture.md)
- [What's next: the path tracer](docs/path-tracing-plan.md)
- [What we learned about the game's renderer](docs/findings.md)

## Install from the plugin repository link (no build needed)

1. In game, type `/xlsettings`, open the **Experimental** tab, and under **Custom Plugin Repositories**
   paste `https://raw.githubusercontent.com/brickseverywherestudios/FFXIVShader/master/repo.json`.
   Click **+**, tick **Enabled**, then **Save**.
2. Type `/xlplugins`, search for **FFXIV Shader**, and install it.
3. New versions show up as updates in `/xlplugins`.

### Publishing a new version

On GitHub, open **Actions > Release > Run workflow**, type a version number higher than the last
one (for example `0.0.2`) and run it. It builds the plugin, creates a GitHub Release with
`latest.zip`, and updates `repo.json`. After a few minutes the update appears in game.

## Build and load locally (Dev Plugin, for faster iteration)

1. Build: in this folder run `dotnet build`. The plugin ends up in `FFXIVShader\bin\x64\Debug\`.
2. In game, type `/xlsettings`, open the **Experimental** tab, and under **Dev Plugin Locations**
   add the full path to `FFXIVShader\bin\x64\Debug\FFXIVShader.dll`. Click **+**, then **Save**.
3. Type `/xlplugins`, open **Dev Tools > Installed Dev Plugins**, and enable **FFXIV Shader**.
4. After each rebuild, reload it from the same list (or turn on auto-reload there).

## Using it

- `/fxshader` toggles the debug window.
- `/fxshader capture` (or the button in the window) records one frame. The file is written to
  `%APPDATA%\XIVLauncher\pluginConfigs\FFXIVShader\captures\`.

- The **Texture viewer** tab shows any of the game's render targets live (end-of-frame contents),
  converted through a small shader: single channels, brightness scaling for HDR, depth as distance
  (reversed-Z), or signed values (for normals). It is also our first D3D11 pass in the game, run
  inside a full state save/restore ([StateBlock.cs](FFXIVShader/Render/Core/StateBlock.cs)).

Turn DLSS/FSR off (Graphics Settings > dynamic resolution and upscaling) while doing reconnaissance.
