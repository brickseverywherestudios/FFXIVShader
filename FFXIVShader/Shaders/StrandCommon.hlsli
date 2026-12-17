// Shared by StrandSim.hlsl (guide hairs) and StrandPose.hlsl (all strands). Layout: Render/Scene/StrandHair.cs.
// The same steps and numbers in C#, to try changes outside the game: tools/hairlab (Sim.cs), "dotnet run -- sim".

static const int Last = 16;                 // StrandGrowth.Segments: a strand's points 0..Last
static const uint MaxBody = 8;

cbuffer Params : register(b0)
{
    uint GuideCount; uint StrandCount; uint Restart; uint Steps;
    float H; float Time; uint BodyCount; float WindX;
    float4 Head;                            // middle of the skull now; body size
    float3 HeadWas; float WindZ;             // ... in the last frame
    float4 Turned;                          // how far the hair's world turns along with the head (quaternion)
    float3 Moved; float Blown;              // ... and moves along; how far the wind (WindX, WindZ) has blown so far
    float4 BodyA[MaxBody];                  // capsules the hair stays out of: one end, radius
    float4 BodyB[MaxBody];                  // the other end
};

struct StrandPoint { uint FirstIndex; float B1; float B2; float OffN; float OffB; float Radius; float Fuzz; float Pad; };

StructuredBuffer<uint> CharIndices : register(t0);
StructuredBuffer<float3> CharPositions : register(t1);
StructuredBuffer<StrandPoint> Points : register(t2);

float3 OnCopy(StrandPoint p, out float3 n)
{
    float3 c0 = CharPositions[CharIndices[p.FirstIndex]], c1 = CharPositions[CharIndices[p.FirstIndex + 1]], c2 = CharPositions[CharIndices[p.FirstIndex + 2]];
    n = normalize(cross(c1 - c0, c2 - c0) + 1e-12);
    return c0 * (1 - p.B1 - p.B2) + c1 * p.B1 + c2 * p.B2;
}

// The hairstyle: where the points of a strand sit on our posed copy of the character. The game's sheets bend in sharp
// folds; averaging each point a little with its neighbours softens them (more would iron out the waves).
void Style(uint first, out float3 style[Last + 1])
{
    float3 raw[Last + 1], facing[Last + 1];
    int k;
    [loop] for (k = 0; k <= Last; k++) raw[k] = OnCopy(Points[first + k], facing[k]);
    [loop] for (k = 0; k <= Last; k++)
    {
        int b = max(k - 1, 0), c = min(k + 1, Last);
        float3 n = normalize(facing[b] + 2 * facing[k] + facing[c] + 1e-9), t = raw[c] - raw[b];
        t = dot(t, t) > 1e-14 ? normalize(t) : float3(0, -1, 0);
        StrandPoint p = Points[first + k];
        style[k] = (raw[b] + 6 * raw[k] + raw[c]) / 8 + n * p.OffN + normalize(cross(t, n) + 1e-9) * p.OffB;
    }
}

float3 AwayFrom(float3 p, float3 a, float3 b, out float l)
{
    float3 ab = b - a;
    float3 d = p - (a + ab * saturate(dot(p - a, ab) / max(dot(ab, ab), 1e-8)));
    l = length(d);
    return l > 1e-5 ? d / l : float3(0, 1, 0);
}

// Out of the body, but never further out than the hairstyle itself lies (it rests on head and shoulders).
float3 OutOfBody(float3 p, float3 style)
{
    [loop] for (uint b = 0; b < BodyCount; b++)
    {
        float l, styleL;
        AwayFrom(style, BodyA[b].xyz, BodyB[b].xyz, styleL);
        float3 away = AwayFrom(p, BodyA[b].xyz, BodyB[b].xyz, l);
        float keep = min(BodyA[b].w, styleL);
        if (l < keep) p += away * (keep - l);
    }
    return p;
}

float3 Unit(float3 v) { return normalize(v + 1e-9); }
