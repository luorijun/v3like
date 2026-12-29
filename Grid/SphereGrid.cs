using System;
using Microsoft.Xna.Framework;

namespace monogame.Grid;

// Analytical icosahedral spherical grid with symmetric cubic equal-area barycentric warp.
internal sealed class SphereGrid {
    internal const int BaseVertexCount = 12;
    internal const int BaseEdgeCount = 30;
    internal const int BaseFaceCount = 20;
    internal const int MaximumNeighborCount = 6;
    private const int LocateIterationLimit = 8;
    private const int HintedLocateIterationLimit = 4;
    private const float HintedEdgeMargin = 1e-5f;

    private static readonly int[,] s_faces = {
        { 0, 11, 5 }, { 0, 5, 1 }, { 0, 1, 7 }, { 0, 7, 10 }, { 0, 10, 11 },
        { 1, 5, 9 }, { 5, 11, 4 }, { 11, 10, 2 }, { 10, 7, 6 }, { 7, 1, 8 },
        { 3, 9, 4 }, { 3, 4, 2 }, { 3, 2, 6 }, { 3, 6, 8 }, { 3, 8, 9 },
        { 4, 9, 5 }, { 2, 4, 11 }, { 6, 2, 10 }, { 8, 6, 7 }, { 9, 8, 1 },
    };

    private static readonly (int I, int J, int K)[] s_neighborOffsets = [
        (1, -1, 0), (1, 0, -1), (0, 1, -1),
        (-1, 1, 0), (-1, 0, 1), (0, -1, 1),
    ];

    private static readonly Vector3[] s_baseVertices = CreateBaseVertices();
    private static readonly int[] s_edgeIds = CreateEdgeIds();
    private static readonly (int First, int Second)[] s_edgeVertices = CreateEdgeVertices();
    private static readonly (int Face0, int Face1)[] s_edgeFaces = CreateEdgeFaces();
    private static readonly int[,] s_vertexNeighbors = CreateVertexNeighbors();
    private static readonly FaceData[] s_facesData = CreateFaceData();

    private readonly float _invFrequency;

    internal static FaceGpuTables GpuFaceTables { get; } = CreateGpuFaceTables();

    internal int Frequency { get; }
    internal int TileCount { get; }
    internal int EdgeInteriorCount { get; }
    internal int FaceInteriorCount { get; }
    internal int FaceInteriorStart { get; }

    internal SphereGrid(int frequency) {
        if (frequency < 2 || 10L * frequency * frequency + 2 > int.MaxValue) {
            throw new ArgumentOutOfRangeException(
                nameof(frequency),
                "Frequency must be at least 2 and fit within Int32 tile counts."
            );
        }

        Frequency = frequency;
        _invFrequency = 1.0f / frequency;
        TileCount = 10 * frequency * frequency + 2;
        EdgeInteriorCount = frequency - 1;
        FaceInteriorCount = (int)((long)(frequency - 1) * (frequency - 2) / 2);
        FaceInteriorStart = BaseVertexCount + BaseEdgeCount * EdgeInteriorCount;
    }

    internal Vector3 GetCenter(int tileId) {
        ValidateTileId(tileId);
        if (tileId < BaseVertexCount) {
            return s_baseVertices[tileId];
        }

        if (tileId < FaceInteriorStart) {
            var local = tileId - BaseVertexCount;
            var edgeId = local / EdgeInteriorCount;
            var t = local % EdgeInteriorCount + 1;
            var (first, second) = s_edgeVertices[edgeId];
            var u = (Frequency - t) * _invFrequency;
            var v = t * _invFrequency;
            var du = 1.0f - u;
            var dv = 1.0f - v;
            var wu = u * (1.0f + du * (0.70f - 0.40f * du));
            var wv = v * (1.0f + dv * (0.70f - 0.40f * dv));
            return Vector3.Normalize(
                s_baseVertices[first] * wu
                + s_baseVertices[second] * wv
            );
        }

        DecodeFaceInterior(tileId, out var faceIndex, out var i, out var j, out var k);
        return EvaluateCenter(faceIndex, i, j, k);
    }

    internal int GetNeighbors(int tileId, Span<int> destination) {
        ValidateTileId(tileId);
        if (destination.Length < MaximumNeighborCount) {
            throw new ArgumentException("Destination span must hold at least six neighbor IDs.", nameof(destination));
        }

        if (tileId < BaseVertexCount) {
            for (var n = 0; n < 5; n++) {
                var other = s_vertexNeighbors[tileId, n];
                var edgeId = GetEdgeId(tileId, other);
                destination[n] = GetEdgeTileId(tileId, other, edgeId, Frequency - 1, 1);
            }
            return 5;
        }

        if (tileId < FaceInteriorStart) {
            var local = tileId - BaseVertexCount;
            var edgeId = local / EdgeInteriorCount;
            var t = local % EdgeInteriorCount + 1;
            var (first, second) = s_edgeVertices[edgeId];
            var (face0, face1) = s_edgeFaces[edgeId];
            var count = 0;

            destination[count++] = t == 1 ? first : tileId - 1;
            destination[count++] = t == EdgeInteriorCount ? second : tileId + 1;
            AddEdgeFaceNeighbors(face0, first, second, Frequency - t, t, destination, ref count);
            AddEdgeFaceNeighbors(face1, first, second, Frequency - t, t, destination, ref count);
            return count;
        }

        DecodeFaceInterior(tileId, out var faceIndex, out var i, out var j, out var k);
        for (var n = 0; n < MaximumNeighborCount; n++) {
            var offset = s_neighborOffsets[n];
            destination[n] = GetTileId(faceIndex, i + offset.I, j + offset.J, k + offset.K);
        }
        return MaximumNeighborCount;
    }

    internal int Locate(in Vector3 direction) {
        var unitDirection = Vector3.Normalize(direction);
        return LocateCore(unitDirection, out _, out _, out _, out _);
    }

    // Fast path for coherent scanline sampling: keeps face/coord hint inside the triangle interior
    // and falls back to full analytical LocateCore whenever crossing faces or exceeding 4 steps.
    internal int LocateHinted(in Vector3 unitDirection, ref int faceHint, ref int hi, ref int hj, ref int hk) {
        if ((uint)faceHint < BaseFaceCount) {
            ref readonly var face = ref s_facesData[faceHint];
            if (Vector3.Dot(unitDirection, face.EdgeNormalAB) >= HintedEdgeMargin
                && Vector3.Dot(unitDirection, face.EdgeNormalBC) >= HintedEdgeMargin
                && Vector3.Dot(unitDirection, face.EdgeNormalCA) >= HintedEdgeMargin) {
                var ci = hi;
                var cj = hj;
                var ck = hk;
                if (HillClimb(faceHint, unitDirection, ref ci, ref cj, ref ck, HintedLocateIterationLimit)) {
                    hi = ci;
                    hj = cj;
                    hk = ck;
                    return GetTileId(faceHint, ci, cj, ck);
                }
            }
        }

        return LocateCore(unitDirection, out faceHint, out hi, out hj, out hk);
    }

    internal int GetTileId(int faceIndex, int i, int j, int k) {
        ref readonly var face = ref s_facesData[faceIndex];
        if (i == Frequency) {
            return face.VertexA;
        }
        if (j == Frequency) {
            return face.VertexB;
        }
        if (k == Frequency) {
            return face.VertexC;
        }
        if (k == 0) {
            return GetEdgeTileId(face.VertexA, face.VertexB, face.EdgeAB, i, j);
        }
        if (j == 0) {
            return GetEdgeTileId(face.VertexA, face.VertexC, face.EdgeAC, i, k);
        }
        if (i == 0) {
            return GetEdgeTileId(face.VertexB, face.VertexC, face.EdgeBC, j, k);
        }

        return GetFaceInteriorTileId(faceIndex, i, j);
    }

    private int LocateCore(in Vector3 unitDirection, out int faceIndex, out int ci, out int cj, out int ck) {
        faceIndex = 0;
        var maximumDot = float.NegativeInfinity;
        for (var index = 0; index < s_facesData.Length; index++) {
            var dot = Vector3.Dot(unitDirection, s_facesData[index].Normal);
            if (dot > maximumDot) {
                maximumDot = dot;
                faceIndex = index;
            }
        }

        ref readonly var face = ref s_facesData[faceIndex];
        var intersection = unitDirection * (
            face.PlaneDistance / Vector3.Dot(face.Normal, unitDirection)
        );
        var offset = intersection - face.A;
        var dot20 = Vector3.Dot(offset, face.AB);
        var dot21 = Vector3.Dot(offset, face.AC);
        var b = (face.Dot11 * dot20 - face.Dot01 * dot21) * face.InverseDenominator;
        var c = (face.Dot00 * dot21 - face.Dot01 * dot20) * face.InverseDenominator;
        var a = 1.0f - b - c;

        a = MathF.Max(0.0f, a);
        b = MathF.Max(0.0f, b);
        c = MathF.Max(0.0f, c);
        var inverseSum = 1.0f / (a + b + c);
        var px = a * inverseSum;
        var py = b * inverseSum;
        var pz = c * inverseSum;

        // Three damped fixed-point iterations invert the cubic barycentric warp without sqrt.
        float eu = px, ev = py, ew = pz;
        for (var step = 0; step < 3; step++) {
            WarpBarycentric(eu, ev, ew, out var qu, out var qv, out var qw);
            var qInv = 1.0f / (qu + qv + qw);
            eu = MathF.Max(0.0f, eu + 0.95f * (px - qu * qInv));
            ev = MathF.Max(0.0f, ev + 0.95f * (py - qv * qInv));
            ew = MathF.Max(0.0f, ew + 0.95f * (pz - qw * qInv));
            var norm = 1.0f / (eu + ev + ew);
            eu *= norm;
            ev *= norm;
            ew *= norm;
        }

        ci = (int)MathF.Round(eu * Frequency);
        cj = (int)MathF.Round(ev * Frequency);
        ck = (int)MathF.Round(ew * Frequency);
        var differenceI = MathF.Abs(ci - eu * Frequency);
        var differenceJ = MathF.Abs(cj - ev * Frequency);
        var differenceK = MathF.Abs(ck - ew * Frequency);
        if (differenceI >= differenceJ && differenceI >= differenceK) {
            ci = Frequency - cj - ck;
        }
        else if (differenceJ >= differenceK) {
            cj = Frequency - ci - ck;
        }
        else {
            ck = Frequency - ci - cj;
        }

        HillClimb(faceIndex, unitDirection, ref ci, ref cj, ref ck, LocateIterationLimit);
        return GetTileId(faceIndex, ci, cj, ck);
    }

    private bool HillClimb(int faceIndex, in Vector3 unitDirection, ref int ci, ref int cj, ref int ck, int maxIterations) {
        // Compare squared chord distance on the unit sphere so radial normalization rounding
        // error stays orthogonal to the comparison and cannot flip narrow tile boundaries.
        var bestDistSq = Vector3.DistanceSquared(unitDirection, EvaluateCenter(faceIndex, ci, cj, ck));
        for (var iteration = 0; iteration < maxIterations; iteration++) {
            var bi = ci;
            var bj = cj;
            var bk = ck;
            var improved = false;

            for (var n = 0; n < s_neighborOffsets.Length; n++) {
                var delta = s_neighborOffsets[n];
                var ni = ci + delta.I;
                var nj = cj + delta.J;
                var nk = ck + delta.K;
                if (ni < 0 || nj < 0 || nk < 0) {
                    continue;
                }

                var candDistSq = Vector3.DistanceSquared(unitDirection, EvaluateCenter(faceIndex, ni, nj, nk));
                if (candDistSq < bestDistSq
                    || (candDistSq == bestDistSq && GetTileId(faceIndex, ni, nj, nk) < GetTileId(faceIndex, bi, bj, bk))) {
                    bi = ni;
                    bj = nj;
                    bk = nk;
                    bestDistSq = candDistSq;
                    improved = true;
                }
            }

            if (!improved) {
                return true;
            }

            ci = bi;
            cj = bj;
            ck = bk;
        }

        return false;
    }

    private static void WarpBarycentric(float u, float v, float w, out float wu, out float wv, out float ww) {
        var du = 1.0f - u;
        var dv = 1.0f - v;
        var dw = 1.0f - w;
        var t = 0.60f * u * v * w;
        wu = u * (1.0f + du * (0.70f - 0.40f * du)) + t;
        wv = v * (1.0f + dv * (0.70f - 0.40f * dv)) + t;
        ww = w * (1.0f + dw * (0.70f - 0.40f * dw)) + t;
    }

    private void ValidateTileId(int tileId) {
        if ((uint)tileId >= (uint)TileCount) {
            throw new ArgumentOutOfRangeException(nameof(tileId), $"TileId {tileId} is outside [0, {TileCount}).");
        }
    }

    private void DecodeFaceInterior(int tileId, out int faceIndex, out int i, out int j, out int k) {
        var offset = tileId - FaceInteriorStart;
        faceIndex = offset / FaceInteriorCount;
        var rank = offset % FaceInteriorCount;
        var m = Frequency - 2;
        var reverse = FaceInteriorCount - 1 - rank;
        var u = (int)((Math.Sqrt(8.0 * reverse + 1.0) - 1.0) * 0.5);
        while ((long)(u + 1) * (u + 2) / 2 <= reverse) {
            u++;
        }
        while ((long)u * (u + 1) / 2 > reverse) {
            u--;
        }

        i = m - u;
        var rowStart = (i - 1) * EdgeInteriorCount - (i - 1) * i / 2;
        j = rank - rowStart + 1;
        k = Frequency - i - j;
    }

    private void AddEdgeFaceNeighbors(
        int faceIndex,
        int first,
        int second,
        int firstWeight,
        int secondWeight,
        Span<int> destination,
        ref int count
    ) {
        ref readonly var face = ref s_facesData[faceIndex];

        var i1 = face.VertexA == first ? firstWeight - 1 : face.VertexA == second ? secondWeight : 1;
        var j1 = face.VertexB == first ? firstWeight - 1 : face.VertexB == second ? secondWeight : 1;
        destination[count++] = GetTileId(faceIndex, i1, j1, Frequency - i1 - j1);

        var i2 = face.VertexA == first ? firstWeight : face.VertexA == second ? secondWeight - 1 : 1;
        var j2 = face.VertexB == first ? firstWeight : face.VertexB == second ? secondWeight - 1 : 1;
        destination[count++] = GetTileId(faceIndex, i2, j2, Frequency - i2 - j2);
    }

    private Vector3 EvaluateCenter(int faceIndex, int i, int j, int k) {
        ref readonly var face = ref s_facesData[faceIndex];
        WarpBarycentric(i * _invFrequency, j * _invFrequency, k * _invFrequency, out var wu, out var wv, out var ww);
        return Vector3.Normalize(face.A * wu + face.B * wv + face.C * ww);
    }

    private int GetEdgeTileId(int first, int second, int edgeId, int firstWeight, int secondWeight) {
        var t = first < second ? secondWeight : firstWeight;
        return BaseVertexCount + edgeId * EdgeInteriorCount + t - 1;
    }

    private int GetFaceInteriorTileId(int faceIndex, int i, int j) {
        var rank = (i - 1) * EdgeInteriorCount - (i - 1) * i / 2 + j - 1;
        return FaceInteriorStart + faceIndex * FaceInteriorCount + rank;
    }

    private static int GetEdgeId(int first, int second) {
        return s_edgeIds[first * BaseVertexCount + second];
    }

    private static Vector3[] CreateBaseVertices() {
        var phi = (1.0f + MathF.Sqrt(5.0f)) * 0.5f;
        var vertices = new[] {
            new Vector3(-1.0f, phi, 0.0f), new Vector3(1.0f, phi, 0.0f),
            new Vector3(-1.0f, -phi, 0.0f), new Vector3(1.0f, -phi, 0.0f),
            new Vector3(0.0f, -1.0f, phi), new Vector3(0.0f, 1.0f, phi),
            new Vector3(0.0f, -1.0f, -phi), new Vector3(0.0f, 1.0f, -phi),
            new Vector3(phi, 0.0f, -1.0f), new Vector3(phi, 0.0f, 1.0f),
            new Vector3(-phi, 0.0f, -1.0f), new Vector3(-phi, 0.0f, 1.0f),
        };
        for (var index = 0; index < vertices.Length; index++) {
            vertices[index] = Vector3.Normalize(vertices[index]);
        }

        return vertices;
    }

    private static int[] CreateEdgeIds() {
        var connected = new bool[BaseVertexCount * BaseVertexCount];
        for (var faceIndex = 0; faceIndex < BaseFaceCount; faceIndex++) {
            MarkConnected(s_faces[faceIndex, 0], s_faces[faceIndex, 1]);
            MarkConnected(s_faces[faceIndex, 1], s_faces[faceIndex, 2]);
            MarkConnected(s_faces[faceIndex, 2], s_faces[faceIndex, 0]);
        }

        var edgeIds = new int[BaseVertexCount * BaseVertexCount];
        Array.Fill(edgeIds, -1);
        var edgeId = 0;
        for (var first = 0; first < BaseVertexCount; first++) {
            for (var second = first + 1; second < BaseVertexCount; second++) {
                if (!connected[first * BaseVertexCount + second]) {
                    continue;
                }

                edgeIds[first * BaseVertexCount + second] = edgeId;
                edgeIds[second * BaseVertexCount + first] = edgeId;
                edgeId++;
            }
        }

        if (edgeId != BaseEdgeCount) {
            throw new InvalidOperationException(
                $"The logical-grid base has {edgeId} edges instead of {BaseEdgeCount}."
            );
        }

        return edgeIds;

        void MarkConnected(int first, int second) {
            connected[first * BaseVertexCount + second] = true;
            connected[second * BaseVertexCount + first] = true;
        }
    }

    private static (int First, int Second)[] CreateEdgeVertices() {
        var vertices = new (int First, int Second)[BaseEdgeCount];
        for (var first = 0; first < BaseVertexCount; first++) {
            for (var second = first + 1; second < BaseVertexCount; second++) {
                var edgeId = GetEdgeId(first, second);
                if (edgeId >= 0) {
                    vertices[edgeId] = (first, second);
                }
            }
        }
        return vertices;
    }

    private static (int Face0, int Face1)[] CreateEdgeFaces() {
        var face0 = new int[BaseEdgeCount];
        var face1 = new int[BaseEdgeCount];
        Array.Fill(face0, -1);
        Array.Fill(face1, -1);

        for (var faceIndex = 0; faceIndex < BaseFaceCount; faceIndex++) {
            var a = s_faces[faceIndex, 0];
            var b = s_faces[faceIndex, 1];
            var c = s_faces[faceIndex, 2];
            Attach(GetEdgeId(a, b), faceIndex);
            Attach(GetEdgeId(a, c), faceIndex);
            Attach(GetEdgeId(b, c), faceIndex);
        }

        var result = new (int Face0, int Face1)[BaseEdgeCount];
        for (var edgeId = 0; edgeId < BaseEdgeCount; edgeId++) {
            if (face0[edgeId] < 0 || face1[edgeId] < 0) {
                throw new InvalidOperationException($"Base edge {edgeId} does not belong to two faces.");
            }
            result[edgeId] = (face0[edgeId], face1[edgeId]);
        }
        return result;

        void Attach(int edgeId, int faceIndex) {
            if (face0[edgeId] < 0) {
                face0[edgeId] = faceIndex;
            }
            else if (face1[edgeId] < 0) {
                face1[edgeId] = faceIndex;
            }
            else {
                throw new InvalidOperationException($"Base edge {edgeId} belongs to more than two faces.");
            }
        }
    }

    private static int[,] CreateVertexNeighbors() {
        var neighbors = new int[BaseVertexCount, 5];
        for (var vertex = 0; vertex < BaseVertexCount; vertex++) {
            var count = 0;
            for (var other = 0; other < BaseVertexCount; other++) {
                if (GetEdgeId(vertex, other) < 0) {
                    continue;
                }
                if (count >= 5) {
                    throw new InvalidOperationException($"Base vertex {vertex} has more than five neighbors.");
                }
                neighbors[vertex, count++] = other;
            }
            if (count != 5) {
                throw new InvalidOperationException($"Base vertex {vertex} has {count} neighbors instead of 5.");
            }
        }
        return neighbors;
    }

    private static FaceData[] CreateFaceData() {
        var faces = new FaceData[BaseFaceCount];
        for (var faceIndex = 0; faceIndex < BaseFaceCount; faceIndex++) {
            var vertexA = s_faces[faceIndex, 0];
            var vertexB = s_faces[faceIndex, 1];
            var vertexC = s_faces[faceIndex, 2];
            var a = s_baseVertices[vertexA];
            var b = s_baseVertices[vertexB];
            var c = s_baseVertices[vertexC];
            var ab = b - a;
            var ac = c - a;
            var normal = Vector3.Normalize(Vector3.Cross(ab, ac));
            var edgeNormalAB = Vector3.Normalize(Vector3.Cross(a, b));
            var edgeNormalBC = Vector3.Normalize(Vector3.Cross(b, c));
            var edgeNormalCA = Vector3.Normalize(Vector3.Cross(c, a));
            if (Vector3.Dot(normal, a) <= 0.0f
                || Vector3.Dot(edgeNormalAB, c) <= 0.0f
                || Vector3.Dot(edgeNormalBC, a) <= 0.0f
                || Vector3.Dot(edgeNormalCA, b) <= 0.0f) {
                throw new InvalidOperationException(
                    $"Logical-grid base face {faceIndex} is not counter-clockwise."
                );
            }

            var dot00 = Vector3.Dot(ab, ab);
            var dot01 = Vector3.Dot(ab, ac);
            var dot11 = Vector3.Dot(ac, ac);
            faces[faceIndex] = new FaceData(
                a, b, c, ab, ac, normal,
                edgeNormalAB, edgeNormalBC, edgeNormalCA,
                Vector3.Dot(normal, a),
                dot00, dot01, dot11,
                1.0f / (dot00 * dot11 - dot01 * dot01),
                vertexA, vertexB, vertexC,
                GetEdgeId(vertexA, vertexB),
                GetEdgeId(vertexA, vertexC),
                GetEdgeId(vertexB, vertexC)
            );
        }

        return faces;
    }

    private static FaceGpuTables CreateGpuFaceTables() {
        var planes = new Vector4[BaseFaceCount];
        var vertexA = new Vector4[BaseFaceCount];
        var vertexB = new Vector4[BaseFaceCount];
        var vertexC = new Vector4[BaseFaceCount];
        var projectionCoeff = new Vector4[BaseFaceCount];
        var edges = new Vector4[BaseFaceCount];

        for (var faceIndex = 0; faceIndex < BaseFaceCount; faceIndex++) {
            ref readonly var face = ref s_facesData[faceIndex];
            planes[faceIndex] = new Vector4(face.Normal, face.PlaneDistance);
            vertexA[faceIndex] = new Vector4(face.A, face.VertexA);
            vertexB[faceIndex] = new Vector4(face.B, face.VertexB);
            vertexC[faceIndex] = new Vector4(face.C, face.VertexC);
            projectionCoeff[faceIndex] = new Vector4(
                face.Dot00, face.Dot01, face.Dot11, face.InverseDenominator
            );
            edges[faceIndex] = new Vector4(face.EdgeAB, face.EdgeAC, face.EdgeBC, 0.0f);
        }

        return new FaceGpuTables(planes, vertexA, vertexB, vertexC, projectionCoeff, edges);
    }

    private readonly record struct FaceData(
        Vector3 A,
        Vector3 B,
        Vector3 C,
        Vector3 AB,
        Vector3 AC,
        Vector3 Normal,
        Vector3 EdgeNormalAB,
        Vector3 EdgeNormalBC,
        Vector3 EdgeNormalCA,
        float PlaneDistance,
        float Dot00,
        float Dot01,
        float Dot11,
        float InverseDenominator,
        int VertexA,
        int VertexB,
        int VertexC,
        int EdgeAB,
        int EdgeAC,
        int EdgeBC
    );

    internal readonly record struct FaceGpuTables(
        Vector4[] Planes,
        Vector4[] VertexA,
        Vector4[] VertexB,
        Vector4[] VertexC,
        Vector4[] ProjectionCoeff,
        Vector4[] Edges
    );
}
