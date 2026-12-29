float4x4 WorldViewProjection;
float4x4 FaceOrientation;
float2 ChunkPosition;
float ChunkSize;
float3 SurfaceColor;
int GridFrequency;
int TileColorsWidth;
int TileSelected;
float4 BorderEdges[6];
int BorderCount;
float4 FacePlanes[20];
float4 FaceVertexA[20];
float4 FaceVertexB[20];
float4 FaceVertexC[20];
float4 FaceProjectionCoeff[20];
float4 FaceEdges[20];
Texture2D TileDisplayColors;

static const int3 NeighborOffsets[6] = {
    int3(1, -1, 0),
    int3(1, 0, -1),
    int3(0, 1, -1),
    int3(-1, 1, 0),
    int3(-1, 0, 1),
    int3(0, -1, 1)
};

struct VertexShaderInput
{
    float4 Position : POSITION0;
};

struct VertexShaderOutput
{
    float4 Position : SV_POSITION;
    float2 FacePoint : TEXCOORD0;
};

VertexShaderOutput VertexShaderFunction(VertexShaderInput input)
{
    VertexShaderOutput output;
    float2 facePoint = ChunkPosition + input.Position.xy * ChunkSize;
    float3 faceDirection = normalize(float3(
        tan(facePoint.x * 0.78539816339),
        1.0,
        -tan(facePoint.y * 0.78539816339)
    ));
    float3 spherePosition = mul(float4(faceDirection, 0.0), FaceOrientation).xyz;
    output.Position = mul(float4(spherePosition, 1.0), WorldViewProjection);
    output.FacePoint = facePoint;
    return output;
}

float4 SolidPixelShaderFunction(VertexShaderOutput input) : COLOR0
{
    return float4(SurfaceColor, 1.0);
}

float3 WarpBarycentric(float3 u)
{
    float3 d = 1.0 - u;
    return u * (1.0 + d * (0.70 - 0.40 * d)) + 0.60 * u.x * u.y * u.z;
}

float3 EvalTileCenter(float3 a, float3 b, float3 c, int3 coord, float invFreq)
{
    float3 w = WarpBarycentric((float3)coord * invFreq);
    return normalize(a * w.x + b * w.y + c * w.z);
}

int ResolveEdgeTileId(int first, int second, int edgeId, int firstWeight, int secondWeight)
{
    int t = first < second ? secondWeight : firstWeight;
    return 12 + edgeId * (GridFrequency - 1) + t - 1;
}

int GetTileId(int face, int3 coord)
{
    int a = (int)FaceVertexA[face].w;
    int b = (int)FaceVertexB[face].w;
    int c = (int)FaceVertexC[face].w;
    if (coord.x == GridFrequency) return a;
    if (coord.y == GridFrequency) return b;
    if (coord.z == GridFrequency) return c;

    int3 edges = (int3)FaceEdges[face].xyz;
    if (coord.z == 0) return ResolveEdgeTileId(a, b, edges.x, coord.x, coord.y);
    if (coord.y == 0) return ResolveEdgeTileId(a, c, edges.y, coord.x, coord.z);
    if (coord.x == 0) return ResolveEdgeTileId(b, c, edges.z, coord.y, coord.z);

    int edgeInterior = GridFrequency - 1;
    int faceInterior = (edgeInterior * (GridFrequency - 2)) >> 1;
    int faceInteriorStart = 12 + 30 * edgeInterior;
    int rank = (coord.x - 1) * edgeInterior - (((coord.x - 1) * coord.x) >> 1) + coord.y - 1;
    return faceInteriorStart + face * faceInterior + rank;
}

int LocateGpuTile(float3 unitDirection)
{
    int face = 0;
    float maximumDot = dot(unitDirection, FacePlanes[0].xyz);
    [unroll] for (int index = 1; index < 20; index++)
    {
        float score = dot(unitDirection, FacePlanes[index].xyz);
        if (score > maximumDot) { maximumDot = score; face = index; }
    }

    float4 plane = FacePlanes[face];
    float3 a = FaceVertexA[face].xyz;
    float3 b = FaceVertexB[face].xyz;
    float3 c = FaceVertexC[face].xyz;
    float3 ab = b - a;
    float3 ac = c - a;
    float3 offset = unitDirection * (plane.w / dot(plane.xyz, unitDirection)) - a;
    float dot20 = dot(offset, ab);
    float dot21 = dot(offset, ac);
    float4 coefficients = FaceProjectionCoeff[face];
    float bWeight = (coefficients.z * dot20 - coefficients.y * dot21) * coefficients.w;
    float cWeight = (coefficients.x * dot21 - coefficients.y * dot20) * coefficients.w;
    float3 p = max(float3(1 - bWeight - cWeight, bWeight, cWeight), 0);
    p /= (p.x + p.y + p.z);

    float3 u = p;
    [unroll] for (int step = 0; step < 3; step++)
    {
        float3 q = WarpBarycentric(u);
        u = max(u + 0.95 * (p - q / (q.x + q.y + q.z)), 0.0);
        u /= (u.x + u.y + u.z);
    }

    float3 weights = u * GridFrequency;
    int3 current = (int3)round(weights);
    float3 differences = abs(current - weights);
    if (differences.x >= differences.y && differences.x >= differences.z)
        current.x = GridFrequency - current.y - current.z;
    else if (differences.y >= differences.z)
        current.y = GridFrequency - current.x - current.z;
    else
        current.z = GridFrequency - current.x - current.y;

    float invFreq = 1.0 / GridFrequency;
    float3 center = EvalTileCenter(a, b, c, current, invFreq);
    float3 delta = unitDirection - center;
    float bestDistSq = dot(delta, delta);
    [loop] for (int iteration = 0; iteration < 8; iteration++)
    {
        int3 best = current;
        [unroll] for (int neighbor = 0; neighbor < 6; neighbor++)
        {
            int3 candidate = current + NeighborOffsets[neighbor];
            if (all(candidate >= 0))
            {
                float3 candCenter = EvalTileCenter(a, b, c, candidate, invFreq);
                float3 candDelta = unitDirection - candCenter;
                float candDistSq = dot(candDelta, candDelta);
                if (candDistSq < bestDistSq)
                {
                    best = candidate;
                    bestDistSq = candDistSq;
                }
            }
        }
        if (all(best == current)) return GetTileId(face, current);
        current = best;
    }
    return -1;
}

float4 TilePixelShaderFunction(VertexShaderOutput input) : COLOR0
{
    float2 facePoint = input.FacePoint;
    float2 tangents = tan(facePoint * 0.78539816339);
    tangents.x = abs(facePoint.x) == 1 ? facePoint.x : tangents.x;
    tangents.y = abs(facePoint.y) == 1 ? facePoint.y : tangents.y;
    float3 unitDirection = normalize(mul(float4(tangents.x, 1, -tangents.y, 0), FaceOrientation).xyz);
    int tile = LocateGpuTile(unitDirection);
    if (tile < 0) return float4(1, 0, 1, 1);
    float4 color = TileDisplayColors.Load(int3((uint)tile % (uint)TileColorsWidth, (uint)tile / (uint)TileColorsWidth, 0));
    if (tile == TileSelected)
    {
        color.rgb = lerp(color.rgb, float3(1, 1, 1), 0.16);
        float border = 0;
        [loop] for (int edge = 0; edge < BorderCount; edge++)
        {
            // Sine-distance ratio approximates the angular ratio for these small tiles.
            float ratio = dot(unitDirection, BorderEdges[edge].xyz) / BorderEdges[edge].w;
            border = max(border, 1 - smoothstep(0, 1, ratio));
        }
        color.rgb = lerp(color.rgb, float3(1, 1, 1), border);
    }
    return color;
}

technique TileSurface
{
    pass Pass0
    {
        VertexShader = compile vs_4_0 VertexShaderFunction();
        PixelShader = compile ps_4_0 TilePixelShaderFunction();
    }
}

technique SolidColor
{
    pass Pass0
    {
        VertexShader = compile vs_4_0_level_9_1 VertexShaderFunction();
        PixelShader = compile ps_4_0_level_9_1 SolidPixelShaderFunction();
    }
}
