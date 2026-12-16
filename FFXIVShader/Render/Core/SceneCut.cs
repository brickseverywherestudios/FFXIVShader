using RenderTargetManager = FFXIVClientStructs.FFXIV.Client.Graphics.Render.RenderTargetManager;

namespace FFXIVShader.Render;

/// <summary>
/// Finds the one moment in the game's frame where everything solid is drawn and water, effects and menus are not yet:
/// where our own picture replaces the game's (docs/renderer-plan.md). Only the ORDER of render targets is used; what a
/// pass left bound depends on what happened to be drawn last in it.
///  - Game reflections on: the switch from Unk5A0 (end of the reflection passes) to the scene. Exact.
///  - Game reflections off: those passes don't exist. The water is then the 6th-last switch to the scene before bloom
///    preparation (first Unk270), which is only known afterwards, so the count of the previous frame is used.
/// <see cref="Wrong"/> compares the second rule with the first one on every frame where both are known.
/// </summary>
public sealed unsafe class SceneCut
{
    private const int SwitchesFromWaterToBloom = 6;
    private static readonly int SceneOffset = RenderInfo.OffsetOf("Unk68");
    private static readonly int SemiLightOffset = RenderInfo.OffsetOf("SemitransparentLightDiffuse");
    private static readonly int ReflectionsEndOffset = RenderInfo.OffsetOf("Unk5A0");
    private static readonly int BloomStartOffset = RenderInfo.OffsetOf("Unk270");

    private nint previous;
    private bool lit, bloom, found, reflections, reflectionsLast;
    private int count, exactAt, expectedAt;

    /// <summary>Frames with a lit scene; of those, where the moment was not found.</summary>
    public int Frames { get; private set; }
    public int Missed { get; private set; }
    /// <summary>Frames where the counting rule could be compared with the exact marker, and where it disagreed.</summary>
    public int Compared { get; private set; }
    public int Wrong { get; private set; }
    /// <summary>The game's reflection passes ran in the last frame.</summary>
    public bool GameReflections => reflectionsLast;

    public void ResetCounters() => Frames = Missed = Compared = Wrong = 0;

    /// <summary>Render thread, every switch, before the game performs it. True exactly once per frame: at the moment.</summary>
    public bool OnSetTarget(RenderTargetManager* rtm, nint target)
    {
        var before = previous;
        previous = target;
        if (target == (nint)RenderInfo.TextureAt(rtm, SemiLightOffset)) { lit = true; count = 0; return false; }
        if (!lit || bloom) return false;
        if (target == (nint)RenderInfo.TextureAt(rtm, BloomStartOffset)) { bloom = true; return false; }
        if (target != (nint)RenderInfo.TextureAt(rtm, SceneOffset)) return false;
        count++;
        var exact = before != 0 && before == (nint)RenderInfo.TextureAt(rtm, ReflectionsEndOffset);
        if (exact) { reflections = true; exactAt = count; }
        if (found) return false;
        return found = exact || (!reflectionsLast && expectedAt > 0 && count == expectedAt);
    }

    public void OnPresent()
    {
        if (lit)
        {
            Frames++;
            if (!found) Missed++;
            if (reflections && reflectionsLast && expectedAt > 0)
            {
                Compared++;
                if (expectedAt != exactAt) Wrong++;
            }
            expectedAt = bloom ? count - SwitchesFromWaterToBloom + 1 : 0;
            reflectionsLast = reflections;
        }
        previous = 0;
        lit = bloom = found = reflections = false;
        count = exactAt = 0;
    }
}
