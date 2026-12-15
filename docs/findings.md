# Renderer findings

Source: pass capture `frame-20261214-225139.txt` (1920x1080, AMD FSR at 100% 3D resolution,
dynamic resolution off, outdoors, normal UI). Names are FFXIVClientStructs `RenderTargetManager`
field names. Status: **confirmed** = read directly from the capture; **inferred** = our reading
of the pass order, still to verify by looking at the texture contents.

## Frame order (one frame, 363 render-target switches)

| Passes | What happens | Status |
|---|---|---|
| #0-28 | Shadow maps (see below), then three 256x256 targets | confirmed targets, inferred purpose |
| #29-33 | G-buffer fill: `gBuffers[0..4]` + `DepthStencil` | confirmed |
| #35-36 | `ViewPosition` (RGBA16F, full res) written: view-space position | inferred |
| #37-42 | `Unk48` (R8): likely SSAO / occlusion | inferred |
| #43-153 | Deferred lighting into `LightDiffuse` / `LightSpecular` (R11G11B10F), `Shadow` (R8) mask | confirmed targets |
| #156-160 | Half-res (960x540) passes | unknown |
| #161-283 | Semi-transparent geometry: same layout with the `Semitransparent*` targets, depth `UnkE8` | confirmed targets |
| #284-351 | HDR scene colour `Unk68` (RGBA16F, UAV): composite, bloom chain (960, 480, 240 px), auto-exposure reduction down to 1x1 R32F (#332-336) | inferred |
| #352 | `Unk690` (RGBA16F) written: last HDR target | confirmed |
| #353 | `ToneAdjustSource` (**B8G8R8A8_UNORM, 8-bit**) written: **this is the tonemap pass** | inferred, strong |
| #354-361 | More drawing into `ToneAdjustSource`, some with `DepthStencil` (in-world overlays?) | inferred |
| #362 | `SwapChain.BackBuffer` bound: copy of the scene, then the **game UI** | confirmed target |

## Milestone 1 verified in game (2026-12-14)

The snow test effect (`TestEffect.cs`) ran in two locations (outdoor plaza at night, indoor
market hall). Floors, roof and pillar tops turned white, walls stayed untouched, the sky was
skipped, and nameplates/chat/windows drew cleanly on top. This confirms:

- normals: `gBuffers[4]`, world-space, `n * 0.5 + 0.5`, +Y up
- depth: reversed-Z, sky = 0
- injection before the back-buffer switch, blending into `ToneAdjustSource`, lands under the UI
- the D3D11 state save/restore leaves the game's rendering intact

## Answers to the Milestone 1 questions

- **Scene colour, HDR (pre-tonemap):** `Unk68`, R16G16B16A16_FLOAT, holds the HDR scene up to
  pass #351. `Unk690` (same format) is the last HDR image before tonemapping. Note:
  `ToneAdjustSource` is **8-bit and already tonemapped**, despite its name.
- **Scene colour, LDR (pre-UI):** `ToneAdjustSource` just before pass #362.
- **Injection points:**
  - pre-tonemap: when the game switches target to `Unk690` (#352) or `ToneAdjustSource` (#353)
  - pre-UI: when the game first switches target to `SwapChain.BackBuffer` (#362)
- **Depth:** `DepthStencil`, D24_UNORM_S8_UINT (DXGI `R24G8_TYPELESS`, readable as a texture).
  The camera projection is **reversed-Z with an infinite far plane**: NDC z = near / distance,
  near plane 0.1. So `linear distance = 0.1 / depth`. (From the projection matrix; still to
  confirm against the depth buffer's contents.)
- **Normals:** `gBuffers[4]` (B8G8R8A8_UNORM). From the texture viewer (Limsa-style plaza,
  2026-12-14): floors read a uniform light green regardless of distance, camera-facing walls and
  characters read salmon/orange, and nothing camera-facing reads blue. So the normals are
  **world-space**, very likely `rgb = n * 0.5 + 0.5` (up = (0.5, 1, 0.5)). Inferred from
  colours; confirm numerically with the first normal-based test effect.
- **Albedo:** `gBuffers[2]` (plain surface colour, no lighting).
- **Semi-transparent layer** (hair, foliage cards, etc.): normals in `semitransparentGBuffers[0]`,
  grey (0.5) where nothing is drawn.
- `gBuffers[3]` (RGBA16F): magenta for the environment, black for characters. Purpose unknown
  (material data?). `gBuffers[1]`: green/yellow/pink per material, flat per surface: material
  parameters (specular/roughness-like). `gBuffers[0]`: not yet viewed.
- **View-space position:** `ViewPosition` (RGBA16F, full res) may let AO/GI skip depth reconstruction.
- **Camera:** `Scene.CameraManager.CurrentCamera->RenderCamera`. `ProjectionMatrix` ==
  `ProjectionMatrix2` (no jitter visible with FSR). `ViewMatrix`'s 4th column reads as all zeros,
  so ClientStructs probably stores it as a 4x3. Treat it as [R|t] with M44 = 1.
- **Shadows (for milestones 3-4):** `ShadowMap` reported as 2048x10240 (`Unk120`/`Unk128`, 5 slices),
  near 4096x4096 (`Unk158`/`unk160[0]`), 8192x2048 (`Unk228`/`unk230[0]`, likely 4 cascades
  side by side), 20 x 2048x2048 (`unk188[*]`, likely local light shadows). All D16.
- **Velocity / depth history** targets exist (for DLSS/temporal AA), unused while FSR is selected.

## Notes

- `DoClearCommand` never fired during the capture: the game clears some other way. Harmless.
- The pass count and some targets will differ indoors, in cutscenes, in gpose and with DLSS on.
