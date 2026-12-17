// How hair moves, every frame (cs_6_5, entry "main"): the guide hairs. One thread = one guide; StrandPose.hlsl lets every
// other strand follow its nearest guides (simulated one by one, strands drifted apart into a cloud of frizz).
//
// A guide is a chain of points. Its root is fixed to the character; every other point has its own speed and feels
// gravity, air and a light wind. Then, several times per frame, the chain is put right again:
//   place      - on the skull hair lies still; the further it hangs off, the more weakly it is drawn back to the hairstyle
//   shape      - each piece wants the bend it has in the hairstyle (keeps waves)
//   collisions - out of head, neck, shoulders, chest, upper arms
//   length     - pieces don't stretch
// A point also feels what it did to the next one; without that the chain cracks like a whip and never rests
// (Mueller 2012, "Fast simulation of inextensible hair and fur").
// The hair's world moves along with most of the head's movement, so only part of it is felt as a pull.

#define RS "CBV(b0), SRV(t0), SRV(t1), SRV(t2), SRV(t3), UAV(u0), UAV(u1), UAV(u2), SRV(t4), SRV(t5)"
#include "StrandCommon.hlsli"

StructuredBuffer<uint> Guides : register(t3);      // which strands are guides
RWStructuredBuffer<float4> Place : register(u0);   // per guide point: where it is (world)
RWStructuredBuffer<float4> Speed : register(u1);   // ... metres per second
RWStructuredBuffer<float4> Off : register(u2);     // ... how far from its place in the hairstyle; w = metres from the root

float3 Along(float4 q, float3 v) { float3 t = 2 * cross(q.xyz, v); return v + q.w * t + cross(q.xyz, t); }

// Turn v the way that takes direction a to direction b.
float3 Turn(float3 v, float3 a, float3 b)
{
    float3 axis = cross(a, b);
    float c = dot(a, b);
    return c < -0.9 ? v : v * c + cross(axis, v) + axis * (dot(axis, v) / (1 + c));
}

RaytracingAccelerationStructure Wearer : register(t4);       // the posed character alone
StructuredBuffer<uint> MeshStart : register(t5);            // per mesh; 0x20000000 = clothes on the upper body

// The game lets hair sink into collars and hoods. How far a point has to go outwards (away from neck and chest) to lie on
// top of the clothes there, if they are within a few centimetres.
float3 OnClothes(float3 p)
{
    float near = 1e6, l;
    float3 dir = 0;
    [loop] for (uint b = 1; b < min(BodyCount, 4u); b++)                  // neck, chest, shoulders; not the head, not the arms
    {
        float3 away = AwayFrom(p, BodyA[b].xyz, BodyB[b].xyz, l);
        if (l - BodyA[b].w < near) { near = l - BodyA[b].w; dir = away; }
    }
    if (near > 0.12 * Head.w) return 0;
    RayDesc r;
    r.Origin = p; r.Direction = dir; r.TMin = 0; r.TMax = 0.08 * Head.w;
    RayQuery<RAY_FLAG_FORCE_NON_OPAQUE> q;
    q.TraceRayInline(Wearer, RAY_FLAG_NONE, 1, r);
    float far = 0;
    while (q.Proceed())
        if ((MeshStart[q.CandidateGeometryIndex()] & 0x20000000) != 0) far = max(far, q.CandidateTriangleRayT());
    if (far == 0) return 0;
    // Nothing for clothes at the very edge of the reach: no jump where they come into it.
    return dir * ((far + 0.012) * smoothstep(0.08, 0.055, far / Head.w));
}

float Rate(float perSecond) { return 1 - exp(-perSecond * H); }

[RootSignature(RS)]
[numthreads(8, 1, 1)]
void main(uint id : SV_DispatchThreadID)
{
    if (id >= GuideCount) return;
    uint first = Guides[id] * (Last + 1), mine = id * (Last + 1);
    float3 style[Last + 1];
    Style(first, style);
    bool fuzz = Points[first].Fuzz > 0.5;
    float3 plain[Last + 1];
    int c;
    [loop] for (c = 0; c <= Last; c++) plain[c] = style[c];
    if (!fuzz && Head.w > 0.2)
    {
        float3 push[Last + 1];
        [loop] for (c = 0; c <= Last; c++) push[c] = c < 2 ? 0 : OnClothes(style[c]);
        // Spread along the hair: it lies over an edge in a curve.
        [loop] for (c = 2; c <= Last; c++)
        {
            float3 even = (push[max(c - 2, 2)] + 2 * push[c - 1] + 3 * push[c] + 2 * push[min(c + 1, Last)] + push[min(c + 2, Last)]) / 9;
            // ... but never lower than the cloth, nor than half of what a neighbour needs (points are 2-3 cm apart).
            float3 most = push[c];
            if (length(push[c - 1]) * 0.5 > length(most)) most = push[c - 1] * 0.5;
            if (length(push[min(c + 1, Last)]) * 0.5 > length(most)) most = push[min(c + 1, Last)] * 0.5;
            style[c] += length(most) > length(even) ? most : even;
        }
    }
    float size[Last + 1];
    float total = 0;
    int k;
    size[0] = 0;
    [loop] for (k = 1; k <= Last; k++) size[k] = length(style[k] - style[k - 1]);

    float3 x[Last + 1], v[Last + 1];
    [loop] for (k = 0; k <= Last; k++)
    {
        x[k] = Along(Turned, Place[mine + k].xyz - HeadWas) + HeadWas + Moved;
        v[k] = Along(Turned, Speed[mine + k].xyz);
    }
    float3 jump = style[0] - x[0];
    if (Restart != 0 || dot(jump, jump) > 0.25 || any(isnan(x[Last])) || any(isnan(v[Last])))       // new hair, or teleported
    {
        [loop] for (k = 0; k <= Last; k++) { x[k] = style[k]; v[k] = 0; }
        jump = 0;
    }

    [loop] for (uint s = 1; s <= Steps; s++)
    {
        float3 behind = -jump * (1 - s / (float)Steps);                   // the body moves evenly through the frame too
        float3 was[Last + 1], pulled[Last + 2];
        was[0] = x[0];
        x[0] = style[0] + behind;
        // The wind around the head, with gusts and a flutter that gets faster with the wind. Strands far apart feel it a
        // little differently. Never quite still air.
        float3 air = float3(WindX, 0, WindZ);
        float blow = length(air), place = dot(style[Last], float3(2, 1, 2));
        air *= 0.55 + 0.35 * sin(Time * 0.7 + 1.3 * sin(Time * 0.31)) + 0.25 * sin(Time * 1.1 + Blown + place);
        air += float3(-WindZ, 0.5 * blow, WindX) * 0.3 * sin(Time * 1.7 + 1.4 * Blown + place * 1.7) + float3(0.12, 0, 0.05) * sin(Time * 1.1 + place);
        [loop] for (k = 1; k <= Last; k++)
        {
            was[k] = x[k];
            // The hairstyle hangs already, so only a little of gravity is left to add.
            v[k] += (float3(0, fuzz ? 0 : -1.5, 0) + (air - v[k]) * (fuzz ? 8 : 3)) * H;
            x[k] += v[k] * H;
        }
        float along = 0;
        [loop] for (k = 1; k <= Last; k++)
        {
            along += size[k];
            float free = smoothstep(0.10, 0.17, length(style[k] - Head.xyz) / Head.w) * smoothstep(0, 0.12, along / Head.w);
            float home = fuzz ? 60 : lerp(60, 1.5, free);
            x[k] = lerp(x[k], style[k] + behind, k == 1 ? 1 : Rate(home));
            float3 start = x[k];
            if (k > 1)
            {
                float3 wants = x[k - 1] + Turn(style[k] - style[k - 1], Unit(style[k - 1] - style[k - 2]), Unit(x[k - 1] - x[k - 2]));
                x[k] = lerp(x[k], wants, Rate(fuzz ? 60 : 20));
            }
            pulled[k] = x[k] - start;
            if (!fuzz) x[k] = OutOfBody(x[k] - behind, style[k]) + behind;
            float3 put = x[k - 1] + Unit(x[k] - x[k - 1]) * size[k];
            pulled[k] += put - x[k];
            x[k] = put;
            // Never further from its place than 60% of the hair up to here.
            float3 d = x[k] - style[k] - behind;
            float dl = length(d), most = along * 0.6;
            if (dl > most) x[k] -= d * (1 - most / dl);
        }
        pulled[Last + 1] = 0;
        [loop] for (k = 1; k <= Last; k++) v[k] = (x[k] - was[k] - pulled[k + 1] * 0.9) / H;
    }
    [loop] for (k = 0; k <= Last; k++)
    {
        total += size[k];
        Place[mine + k] = float4(x[k], 0);
        Speed[mine + k] = float4(v[k], 0);
        Off[mine + k] = float4(x[k] - plain[k], total);
    }
}
