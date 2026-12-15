# FFXIV Shader

A Dalamud plugin that injects custom shader passes into FFXIV's own DX11 frame: before the
native UI, and ideally before the game's tonemapping. It does not post-process the final image
the way ReShade does.

## Status: Milestone 1 done (hook layer proven in game)

Everything below is diagnostic, plus one opt-in test effect (snow on upward-facing surfaces,
drawn before the UI; off by default, in the **Effects** tab). Findings: [docs/findings.md](docs/findings.md).

The reconnaissance tools:

- **Render targets**: every texture the game's `RenderTargetManager` owns, with size, game format,
  real DXGI format and bind flags (G-buffers, depth, `ToneAdjustSource`, back buffer, ...).
- **Camera**: view and projection matrices, near/far planes, plus a depth probe that answers
  "is depth reversed?".
- **Pass list**: hooks `ImmediateContext.DoSetTargetCommand`, `DoClearCommand` and `SwapChain.Present`
  (addresses come from FFXIVClientStructs, not hand-made signatures) and records one frame's
  ordered list of render-target switches. That list shows where the 3D scene ends, where
  tonemapping happens and where the UI starts, which is where we will inject.
- **Debug IPC**: `FFXIVShader.GetReport` (returns the text report) and `FFXIVShader.CaptureFrame`.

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
  inside a full state save/restore ([StateBlock.cs](FFXIVShader/Render/StateBlock.cs)).

Turn DLSS/FSR off (Graphics Settings > dynamic resolution and upscaling) while doing reconnaissance.
