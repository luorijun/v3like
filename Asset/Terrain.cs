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

internal enum TerrainKind : byte { Plain = 0, Hill = 1, Mountain = 2, ShallowWater = 3, DeepWater = 4 }

internal static class TerrainFormat {
    // Little-endian: ASCII TERR, UInt32 version, Int32 frequency, then Brotli-compressed TerrainKind bytes per TileId.
    // Version 3 stores offline five-class terrain categories derived with the cubic equal-area spherical warp.
    internal const uint Magic = 0x52524554;
    internal const uint Version = 3;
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
        var kinds = new TerrainKind[tileCount];
        using (var brotli = new BrotliStream(stream, CompressionMode.Decompress, leaveOpen: true)) {
            brotli.ReadExactly(MemoryMarshal.AsBytes(kinds.AsSpan()));
            if (brotli.ReadByte() != -1) {
                throw new InvalidDataException($"Terrain asset '{path}' has unexpected trailing payload bytes.");
            }
        }

        for (var tile = 0; tile < kinds.Length; tile++) {
            var value = (byte)kinds[tile];
            if (value > (byte)TerrainKind.DeepWater) {
                throw new InvalidDataException($"Terrain asset '{path}' has invalid category {value} for TileId {tile}.");
            }
        }

        return new TerrainData(frequency, kinds);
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
        if (string.IsNullOrWhiteSpace(maskSource)) {
            throw new ArgumentException("Mask source is required to classify terrain.", nameof(maskSource));
        }
        maskSource = Path.GetFullPath(maskSource);
        if (!File.Exists(maskSource)) throw new FileNotFoundException("Mask source was not found.", maskSource);

        var grid = new SphereGrid(frequency);
        var sw = Stopwatch.StartNew();
        Console.WriteLine($"Sampling {reliefSource} onto F={frequency} ({grid.TileCount:N0} tiles)...");
        var (kinds, fallbackCount) = await Gmt.SampleTerrain(grid, reliefSource, maskSource);

        int plainCount = 0, hillCount = 0, mountainCount = 0, shallowCount = 0, deepCount = 0;
        for (var tile = 0; tile < kinds.Length; tile++) {
            switch (kinds[tile]) {
                case TerrainKind.Plain: plainCount++; break;
                case TerrainKind.Hill: hillCount++; break;
                case TerrainKind.Mountain: mountainCount++; break;
                case TerrainKind.ShallowWater: shallowCount++; break;
                case TerrainKind.DeepWater: deepCount++; break;
            }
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
                brotli.Write(MemoryMarshal.AsBytes(kinds.AsSpan()));
            }
            File.Move(temp, path, overwrite: true);
        }
        finally {
            if (File.Exists(temp)) File.Delete(temp);
        }

        sw.Stop();
        var fileBytes = new FileInfo(path).Length;
        Console.WriteLine(
            $"Wrote {kinds.Length:N0} terrain categories (Plain={plainCount:N0}, Hill={hillCount:N0}, Mountain={mountainCount:N0}, ShallowWater={shallowCount:N0}, DeepWater={deepCount:N0}, Fallbacks={fallbackCount:N0}) "
            + $"to {path} ({fileBytes:N0} bytes) in {sw.Elapsed.TotalSeconds:F2}s."
        );
    }
}
#endif

internal sealed class TerrainData {
    private readonly TerrainKind[] _kinds;

    internal int Frequency { get; }
    internal int Count => _kinds.Length;

    internal TerrainData(int frequency, TerrainKind[] kinds) {
        Frequency = frequency;
        _kinds = kinds;
    }

    internal TerrainKind GetKind(int tileId) => _kinds[tileId];
}
