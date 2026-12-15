# FFXIV Shader

A Dalamud plugin that injects custom shader passes into FFXIV's own DX11 frame: before the
native UI, and ideally before the game's tonemapping. It does not post-process the final image
the way ReShade does.

## Status: Milestone 1, step 1 (reconnaissance)

This build **draws nothing and changes nothing**. It only observes the renderer:

- **Render targets**: every texture the game's `RenderTargetManager` owns, with size, game format,
  real DXGI format and bind flags (G-buffers, depth, `ToneAdjustSource`, back buffer, ...).
- **Camera**: view and projection matrices, near/far planes, plus a depth probe that answers
  "is depth reversed?".
- **Pass list**: hooks `ImmediateContext.DoSetTargetCommand`, `DoClearCommand` and `SwapChain.Present`
  (addresses come from FFXIVClientStructs, not hand-made signatures) and records one frame's
  ordered list of render-target switches. That list shows where the 3D scene ends, where
  tonemapping happens and where the UI starts, which is where we will inject.
- **Debug IPC**: `FFXIVShader.GetReport` (returns the text report) and `FFXIVShader.CaptureFrame`.

## Build and load (one-time setup)

1. Build: in this folder run `dotnet build`. The plugin ends up in `FFXIVShader\bin\x64\Debug\`.
2. In game, type `/xlsettings`, open the **Experimental** tab, and under **Dev Plugin Locations**
   add the full path to `FFXIVShader\bin\x64\Debug\FFXIVShader.dll`. Click **+**, then **Save**.
3. Type `/xlplugins`, open **Dev Tools > Installed Dev Plugins**, and enable **FFXIV Shader**.
4. After each rebuild, reload it from the same list (or turn on auto-reload there).

## Using it

- `/fxshader` toggles the debug window.
- `/fxshader capture` (or the button in the window) records one frame. The file is written to
  `%APPDATA%\XIVLauncher\pluginConfigs\FFXIVShader\captures\`.

Turn DLSS/FSR off (Graphics Settings > dynamic resolution and upscaling) while doing reconnaissance.
