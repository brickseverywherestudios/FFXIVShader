using System;
using System.Numerics;

namespace FFXIVShader;

/// <summary>Volumetric light (god rays / sunlit haze) and sun-shadow lookup settings. Saved in the configuration.</summary>
[Serializable]
public class VolumetricSettings
{
    public bool Enabled = false;
    /// <summary>Brightness of the light scattered toward the camera.</summary>
    public float Intensity = 1.0f;
    /// <summary>How thick the air is (per world unit). Higher = more haze, shorter shafts.</summary>
    public float Density = 0.004f;
    /// <summary>Forward scattering: 0 = even in all directions, 0.8 = strongly glowing around the sun.</summary>
    public float Anisotropy = 0.6f;
    /// <summary>How far each ray is traced, in world units.</summary>
    public float MaxDistance = 150f;
    /// <summary>Quality: samples per ray.</summary>
    public int Steps = 24;
    /// <summary>0 = same density everywhere; higher = haze hugs the ground below the camera.</summary>
    public float HeightFalloff = 0.0f;
    public Vector3 Color = new(1.0f, 0.93f, 0.82f);

    // Shadow lookup calibration (see the shadow check view). Not part of the "look".
    public bool FlipSliceV = false;
    public bool CompareGreater = false;
    public float ShadowBias = 0.0005f;
    // FlipSliceV / CompareGreater: obsolete (the mapping is now decoded from the game shader), kept so old configs load.
}
