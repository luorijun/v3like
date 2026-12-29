using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using monogame.Grid;
#if DEBUG
using System.Threading.Tasks;
#endif

namespace monogame.Asset;

internal static class TerrainFormat {
    // Little-endian: ASCII TERR, UInt32 version, Int32 frequency, followed by Brotli-compressed:
    // 1) delta-encoded Int16 elevations (meters), 2) UInt16 intra-tile relief (max - min meters).
    // Version 2 uses the cubic equal-area spherical warp and stores grid Frequency in the header.
    internal const uint Magic = 0x52524554;
    internal const uint Version = 2;
    internal const int HeaderSize = sizeof(uint) * 2 + sizeof(int);
}

internal static class TerrainReader {
    internal static TerrainData Read() {
        var path = Path.Combine(AppContext.BaseDirectory, "Content", "terrain.bin");
        if (!File.Exists(path)) {
            throw new FileNotFoundException(
                $"Terrain asset '{path}' was not found. Run ./Content/SyncAssets.ps1 to download world assets, or generate them locally per docs/assets.md.",
                path
            );
        }
        using var stream = File.OpenRead(path);
        if (stream.Length < TerrainFormat.HeaderSize) {
            throw new InvalidDataException($"Terrain asset '{path}' has an incomplete header.");
        }

        Span<byte> header = stackalloc byte[TerrainFormat.HeaderSize];
        stream.ReadExactly(header);
        if (BinaryPrimitives.ReadUInt32LittleEndian(header[0..4]) != TerrainFormat.Magic) {
            throw new InvalidDataException($"Terrain asset '{path}' has an invalid file identifier.");
        }

        var version = BinaryPrimitives.ReadUInt32LittleEndian(header[4..8]);
        if (version != TerrainFormat.Version) {
            throw new InvalidDataException($"Terrain asset '{path}' has unsupported version {version}; expected {TerrainFormat.Version}.");
        }

        var frequency = BinaryPrimitives.ReadInt32LittleEndian(header[8..12]);
        if (frequency < 2 || 10L * frequency * frequency + 2 > int.MaxValue) {
            throw new InvalidDataException($"Terrain asset '{path}' has invalid grid frequency {frequency}.");
        }

        var tileCount = 10 * frequency * frequency + 2;
        var heights = new short[tileCount];
        var reliefs = new ushort[tileCount];

        using (var brotli = new BrotliStream(stream, CompressionMode.Decompress, leaveOpen: true)) {
            brotli.ReadExactly(MemoryMarshal.AsBytes(heights.AsSpan()));
            brotli.ReadExactly(MemoryMarshal.AsBytes(reliefs.AsSpan()));
            if (brotli.ReadByte() != -1) {
                throw new InvalidDataException($"Terrain asset '{path}' has unexpected trailing payload bytes.");
            }
        }

        if (!BitConverter.IsLittleEndian) {
            BinaryPrimitives.ReverseEndianness(heights, heights);
            BinaryPrimitives.ReverseEndianness(reliefs, reliefs);
        }

        for (var tile = 1; tile < heights.Length; tile++) {
            heights[tile] = unchecked((short)(heights[tile] + heights[tile - 1]));
        }

        return new TerrainData(frequency, heights, reliefs);
    }
}

#if DEBUG
internal static class TerrainWriter {
    internal static async Task Write(string reliefSource, string maskSource, int frequency) {
        if (!File.Exists("monogame.csproj")) {
            throw new InvalidOperationException("Run --build-terrain from the project root.");
        }
        reliefSource = Path.GetFullPath(reliefSource);
        if (!File.Exists(reliefSource)) throw new FileNotFoundException("Terrain source was not found.", reliefSource);
        if (!string.IsNullOrWhiteSpace(maskSource)) {
            maskSource = Path.GetFullPath(maskSource);
            if (!File.Exists(maskSource)) throw new FileNotFoundException("Mask source was not found.", maskSource);
        }

        var grid = new SphereGrid(frequency);
        var sw = Stopwatch.StartNew();
        Console.WriteLine($"Sampling {reliefSource} onto F={frequency} ({grid.TileCount:N0} tiles)...");
        var (heights, reliefs, fallbackCount) = await Gmt.SampleTerrain(grid, reliefSource, maskSource);

        short minHeight = short.MaxValue, maxHeight = short.MinValue;
        ushort maxRelief = 0;
        for (var tile = 0; tile < heights.Length; tile++) {
            var h = heights[tile];
            var r = reliefs[tile];
            if (h < minHeight) minHeight = h;
            if (h > maxHeight) maxHeight = h;
            if (r > maxRelief) maxRelief = r;
        }

        var deltas = new short[heights.Length];
        deltas[0] = heights[0];
        for (var tile = 1; tile < heights.Length; tile++) {
            deltas[tile] = unchecked((short)(heights[tile] - heights[tile - 1]));
        }
        if (!BitConverter.IsLittleEndian) {
            BinaryPrimitives.ReverseEndianness(deltas, deltas);
            BinaryPrimitives.ReverseEndianness(reliefs, reliefs);
        }

        var path = Path.GetFullPath(Path.Combine("Content", "terrain.bin"));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try {
            using (var stream = File.Create(temp)) {
                Span<byte> header = stackalloc byte[TerrainFormat.HeaderSize];
                BinaryPrimitives.WriteUInt32LittleEndian(header[0..4], TerrainFormat.Magic);
                BinaryPrimitives.WriteUInt32LittleEndian(header[4..8], TerrainFormat.Version);
                BinaryPrimitives.WriteInt32LittleEndian(header[8..12], frequency);
                stream.Write(header);

                using var brotli = new BrotliStream(stream, new BrotliCompressionOptions { Quality = 5 }, leaveOpen: true);
                brotli.Write(MemoryMarshal.AsBytes(deltas.AsSpan()));
                brotli.Write(MemoryMarshal.AsBytes(reliefs.AsSpan()));
            }
            File.Move(temp, path, overwrite: true);
        }
        finally {
            if (File.Exists(temp)) File.Delete(temp);
        }

        sw.Stop();
        var fileBytes = new FileInfo(path).Length;
        Console.WriteLine(
            $"Wrote {heights.Length:N0} elevations/reliefs (Height={minHeight}..{maxHeight}m, MaxRelief={maxRelief}m, Fallbacks={fallbackCount:N0}) "
            + $"to {path} ({fileBytes:N0} bytes) in {sw.Elapsed.TotalSeconds:F2}s."
        );
    }
}
#endif

internal sealed class TerrainData {
    private readonly short[] _heights;
    private readonly ushort[] _reliefs;

    internal int Frequency { get; }
    internal int Count => _heights.Length;

    internal TerrainData(int frequency, short[] heights, ushort[] reliefs) {
        Frequency = frequency;
        _heights = heights;
        _reliefs = reliefs;
    }

    internal short GetHeight(int tileId) => _heights[tileId];
    internal ushort GetRelief(int tileId) => _reliefs[tileId];
}
