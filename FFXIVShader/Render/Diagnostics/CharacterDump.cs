using System;
using System.Globalization;
using System.Numerics;
using System.Text;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using TerraFX.Interop.DirectX;
using GameControl = FFXIVClientStructs.FFXIV.Client.Game.Control.Control;
using GameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using RenderModel = FFXIVClientStructs.FFXIV.Client.Graphics.Render.Model;
using RenderSkeleton = FFXIVClientStructs.FFXIV.Client.Graphics.Render.Skeleton;
using RenderTargetManager = FFXIVClientStructs.FFXIV.Client.Graphics.Render.RenderTargetManager;

namespace FFXIVShader.Render;

/// <summary>
/// One-off dump of the local player's character for offline work on GPU skinning: model slots (resolved
/// model / material / texture paths, so mods are included, plus each model's bone list), the skeleton
/// (world transform; every partial skeleton's bone names, parents, rest pose, live local and model pose,
/// and how it connects to the body), the camera, and the game's depth + gBuffers[3] (character mask) of
/// the same frame. Taken at the end of a frame on the render thread. Files: captures/chardump-TIME/.
/// Havok structures are read by their raw layouts (hkaPose, hkaSkeleton, hkQsTransformf).
/// </summary>
public sealed unsafe class CharacterDump
{
    public volatile bool Requested;
    public string Status => dump.Status;

    // Pose timing test: the same character is serialised twice for one dump: (A) on the game thread at
    // the start of its update, (B) on the render thread when the frame reaches the back buffer.
    private volatile string? gameThreadJson;
    private volatile bool renderPending;
    private readonly ShadowDump dump;

    public CharacterDump(string captureDir) => dump = new ShadowDump(captureDir, "chardump");

    /// <summary>Game thread (framework update): pose snapshot A, then ask the render thread for B + depth.</summary>
    public void OnFrameworkUpdate()
    {
        if (!Requested) return;
        Requested = false;
        try
        {
            gameThreadJson = Serialise();
            renderPending = gameThreadJson != null;
        }
        catch (Exception e) { Plugin.Log.Error(e, "Character dump (game thread)"); }
    }

    /// <summary>Render thread, from the DoSetTargetCommand hook: snapshot B + depth when the frame reaches the back buffer.</summary>
    public void OnSetTarget(RenderCommandSetTarget* cmd)
    {
        if (!renderPending || cmd->RenderTargetCount < 1) return;
        var dev = Device.Instance();
        if (dev == null || dev->SwapChain == null || cmd->RenderTargets[0].Value != dev->SwapChain->BackBuffer) return;
        renderPending = false;
        try { Take(); }
        catch (Exception e) { Plugin.Log.Error(e, "Character dump"); }
    }

    /// <summary>Render thread, at Present: write files once the GPU copies are done.</summary>
    public void OnPresent()
    {
        if (!dump.HasPending) return;
        D3DUtil.GetGameDevice(out var ctx, out var device);
        try { dump.ReadbackIfPending(ctx); }
        finally { ctx->Release(); device->Release(); }
    }

    private void Take()
    {
        var json = Serialise();
        if (json == null) return;
        var rtm = RenderTargetManager.Instance();
        D3DUtil.GetGameDevice(out var ctx, out var device);
        try
        {
            // character.json = render-thread snapshot (B); character_gamethread.json = game-thread snapshot (A).
            dump.Queue(ctx, device,
                new[]
                {
                    ("depth.bin", (nint)rtm->DepthStencil->D3D11Texture2D),
                    ("gbuffer3.bin", (nint)rtm->GBuffers[3].Value->D3D11Texture2D),
                },
                Array.Empty<(string, nint)>(), json, "character.json",
                extraFiles: gameThreadJson == null ? null : new[] { ("character_gamethread.json", gameThreadJson) });
        }
        finally { ctx->Release(); device->Release(); }
    }

    private static string? Serialise()
    {
        var player = GameControl.Instance()->LocalPlayer;
        if (player == null) return null;
        var draw = ((GameObject*)player)->DrawObject;
        if (draw == null || ((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object*)draw)->GetObjectType() != ObjectType.CharacterBase) return null;
        var chara = (CharacterBase*)draw;

        var j = new StringBuilder();
        j.Append("{\n");
        AppendCamera(j);
        var obj = (FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object*)chara;
        j.Append($"\"objectPosition\": {V3((Vector3)obj->Position)}, \"objectRotation\": {Q((Quaternion)obj->Rotation)}, \"objectScale\": {V3((Vector3)obj->Scale)},\n");
        AppendSkeleton(j, chara->Skeleton);
        AppendModels(j, chara);
        j.Append("}\n");
        return j.ToString();
    }

    private static void AppendCamera(StringBuilder j)
    {
        var cam = RenderInfo.GetRenderCamera();
        if (cam == null) return;
        var v = (Matrix4x4)cam->ViewMatrix;
        j.Append($"\"camera\": {{ \"p11\": {F(cam->ProjectionMatrix.M11)}, \"p22\": {F(cam->ProjectionMatrix.M22)}, \"near\": {F(cam->NearPlane)}, ");
        j.Append($"\"view\": [{F(v.M11)},{F(v.M12)},{F(v.M13)},{F(v.M21)},{F(v.M22)},{F(v.M23)},{F(v.M31)},{F(v.M32)},{F(v.M33)},{F(v.M41)},{F(v.M42)},{F(v.M43)}] }},\n");
    }

    private static void AppendSkeleton(StringBuilder j, RenderSkeleton* skel)
    {
        if (skel == null) { j.Append("\"skeleton\": null,\n"); return; }
        var t = skel->Transform;
        j.Append($"\"skeleton\": {{ \"position\": {V3((Vector3)t.Position)}, \"rotation\": {Q((Quaternion)t.Rotation)}, \"scale\": {V3((Vector3)t.Scale)},\n");
        j.Append("  \"partials\": [\n");
        for (var i = 0; i < skel->PartialSkeletonCount; i++)
        {
            var ps = &skel->PartialSkeletons[i];
            var pose = (byte*)ps->HavokPoses[0];
            j.Append($"   {{ \"index\": {i}, \"connectedParentBone\": {ps->ConnectedParentBoneIndex}, \"connectedBone\": {ps->ConnectedBoneIndex}");
            if (pose == null) { j.Append(", \"pose\": null }"); }
            else
            {
                var hkSkel = *(byte**)pose;
                j.Append($", \"modelInSync\": {pose[56]}, \"localInSync\": {pose[57]}");
                if (hkSkel != null)
                {
                    j.Append($", \"name\": \"{Str(*(byte**)(hkSkel + 16))}\"");
                    var parents = *(short**)(hkSkel + 24);
                    var boneCount = *(int*)(hkSkel + 32);
                    var bones = *(byte**)(hkSkel + 40);
                    j.Append(",\n     \"bones\": [");
                    for (var b = 0; b < boneCount; b++) j.Append(b > 0 ? "," : "").Append('"').Append(Str(*(byte**)(bones + b * 16))).Append('"');
                    j.Append("],\n     \"parents\": [");
                    for (var b = 0; b < boneCount; b++) j.Append(b > 0 ? "," : "").Append(parents[b]);
                    j.Append("],\n     \"reference\": ");
                    AppendTransforms(j, *(float**)(hkSkel + 56), *(int*)(hkSkel + 64));
                }
                j.Append(",\n     \"local\": ");
                AppendTransforms(j, *(float**)(pose + 8), *(int*)(pose + 16));
                j.Append(",\n     \"model\": ");
                AppendTransforms(j, *(float**)(pose + 24), *(int*)(pose + 32));
                j.Append(" }");
            }
            j.Append(i + 1 < skel->PartialSkeletonCount ? ",\n" : "\n");
        }
        j.Append("  ] },\n");
    }

    /// <summary>hkQsTransformf array: per bone [tx,ty,tz, rx,ry,rz,rw, sx,sy,sz].</summary>
    private static void AppendTransforms(StringBuilder j, float* data, int count)
    {
        j.Append('[');
        for (var i = 0; data != null && i < count; i++)
        {
            var f = data + i * 12; // translation (4), rotation xyzw (4), scale (4)
            j.Append(i > 0 ? "," : "").Append('[')
             .Append(F(f[0])).Append(',').Append(F(f[1])).Append(',').Append(F(f[2])).Append(',')
             .Append(F(f[4])).Append(',').Append(F(f[5])).Append(',').Append(F(f[6])).Append(',').Append(F(f[7])).Append(',')
             .Append(F(f[8])).Append(',').Append(F(f[9])).Append(',').Append(F(f[10])).Append(']');
        }
        j.Append(']');
    }

    private static void AppendModels(StringBuilder j, CharacterBase* chara)
    {
        j.Append("\"models\": [\n");
        var first = true;
        for (var s = 0; s < chara->SlotCount; s++)
        {
            var m = chara->Models[s];
            if (m == null || m->ModelResourceHandle == null) continue;
            j.Append(first ? "" : ",\n");
            first = false;
            j.Append($"  {{ \"slot\": {s}, \"mdl\": \"{Esc(m->ModelResourceHandle->ResourceHandle.FileName.ToString())}\", \"boneCount\": {m->BoneCount}");
            // The bone list's element type isn't documented: dump it both as 16-bit indices and as pointers.
            j.Append(", \"boneListU16\": [");
            var u16 = (ushort*)m->BoneList;
            for (var b = 0; u16 != null && b < m->BoneCount; b++) j.Append(b > 0 ? "," : "").Append(u16[b]);
            j.Append("], \"boneListPtr\": [");
            for (var b = 0; m->BoneList != null && b < Math.Min(m->BoneCount, 8); b++) j.Append(b > 0 ? "," : "").Append($"\"0x{(nint)m->BoneList[b]:X}\"");
            j.Append("],\n    \"materials\": [");
            for (var i = 0; i < m->MaterialCount; i++)
            {
                var mat = m->Materials[i];
                j.Append(i > 0 ? "," : "").Append("{ \"mtrl\": ");
                if (mat == null || mat->MaterialResourceHandle == null) { j.Append("null }"); continue; }
                var h = mat->MaterialResourceHandle;
                j.Append('"').Append(Esc(((FFXIVClientStructs.FFXIV.Client.System.Resource.Handle.ResourceHandle*)h)->FileName.ToString())).Append("\", \"textures\": [");
                for (var t = 0; t < h->TextureCount; t++)
                {
                    var tex = h->Textures[t].TextureResourceHandle;
                    j.Append(t > 0 ? "," : "").Append('"').Append(tex == null ? "" : Esc(tex->ResourceHandle.FileName.ToString())).Append('"');
                }
                j.Append("] }");
            }
            j.Append("] }");
        }
        j.Append("\n]\n");
    }

    private static string Str(byte* p)
    {
        p = (byte*)((nint)p & ~1); // hkStringPtr keeps a flag in the lowest bit
        if (p == null) return "";
        var len = 0;
        while (len < 256 && p[len] != 0) len++;
        return Esc(Encoding.UTF8.GetString(p, len));
    }

    private static string Esc(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");
    private static string F(float v) => float.IsFinite(v) ? v.ToString("R", CultureInfo.InvariantCulture) : "0";
    private static string V3(Vector3 v) => $"[{F(v.X)},{F(v.Y)},{F(v.Z)}]";
    private static string Q(Quaternion q) => $"[{F(q.X)},{F(q.Y)},{F(q.Z)},{F(q.W)}]";
}
