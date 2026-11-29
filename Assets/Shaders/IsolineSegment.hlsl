// The isoline segment buffer's published layout (campaign aetheria-release, cut isoline-extraction): one segment of one
// isoline of a gravity field texture, endpoints in world xz. Written by IsolineExtract.compute, read by whichever renderer
// draws the lines. IsolineExtractor.IsoSegment mirrors this struct; the Editor smoke asserts both are 48 bytes.
//
// Count buffer: uint[2]. [0] = segments written (<= capacity); [1] = segments requested (overflow when > capacity).
// There is no indirect-args layout here: a renderer derives its own args from Count[0].
#ifndef ISOLINE_SEGMENT_INCLUDED
#define ISOLINE_SEGMENT_INCLUDED

struct IsoSegment
{
    float2 a, b;            // endpoints, world xz
    float sA, sB;           // along-line parameter at each endpoint, world units
    float slopeA, slopeB;   // |grad d| at each endpoint, world units of depth per world unit
    float depthA, depthB;   // d at each endpoint (the field value; deeper is larger)
    uint key;               // bits 0-7 level index, 8 family, 9 seam, 10 rho clamped
    uint cell;              // linear index of the cell (y * field width + x): tile-binning locality and a deterministic sort key
};

#define ISO_FAMILY_CONTOUR 0u
#define ISO_FAMILY_RAY 1u

uint IsoLevel(uint key) { return key & 0xFFu; }
uint IsoFamily(uint key) { return (key >> 8) & 1u; }
// The segment sits where the unwrapped angle is cut: s jumps by a full turn between this segment and its neighbour.
bool IsoSeam(uint key) { return (key & (1u << 9)) != 0u; }
// An endpoint's curvature radius hit a clamp (one texel or RhoMax): s is not trustworthy there.
bool IsoRhoClamped(uint key) { return (key & (1u << 10)) != 0u; }
uint IsoKey(uint level, uint family, bool seam, bool clamped)
{
    return (level & 0xFFu) | (family << 8) | (seam ? (1u << 9) : 0u) | (clamped ? (1u << 10) : 0u);
}

#endif
