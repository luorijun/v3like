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

internal enum SurfaceKind : byte { Ocean = 0, Land = 1, Lake = 2 }

internal static class SurfaceFormat {
    // Little-endian: ASCII SURF, UInt32 version, Int32 frequency, then Brotli-compressed SurfaceKind bytes per TileId.
    // Version 2 uses the cubic equal-area spherical warp and stores grid Frequency in the header.
    // Geographic axes: +Y north, +X (0°, 0°), -Z (90° east, 0°).
    internal const uint Magic = 0x46525553;
    internal const uint Version = 2;
    internal const int HeaderSize = sizeof(uint) * 2 + sizeof(int);
}

internal static class SurfaceReader {
    internal static SurfaceData Read() {
        var path = Path.Combine(AppContext.BaseDirectory, "Content", "surface.bin");
        if (!File.Exists(path)) {
            throw new FileNotFoundException(
                $"Surface asset '{path}' was not found. Run ./Content/SyncAssets.ps1 to download world assets, or generate them locally per docs/assets.md.",
                path
            );
        }
        using var stream = File.OpenRead(path);
        if (stream.Length < SurfaceFormat.HeaderSize) {
            throw new InvalidDataException($"Surface asset '{path}' has an incomplete header.");
        }

        Span<byte> header = stackalloc byte[SurfaceFormat.HeaderSize];
        stream.ReadExactly(header);
        if (BinaryPrimitives.ReadUInt32LittleEndian(header[0..4]) != SurfaceFormat.Magic) {
            throw new InvalidDataException($"Surface asset '{path}' has an invalid file identifier.");
        }

        var version = BinaryPrimitives.ReadUInt32LittleEndian(header[4..8]);
        if (version != SurfaceFormat.Version) {
            throw new InvalidDataException($"Surface asset '{path}' has unsupported version {version}; expected {SurfaceFormat.Version}.");
        }

        var frequency = BinaryPrimitives.ReadInt32LittleEndian(header[8..12]);
        if (frequency < 2 || 10L * frequency * frequency + 2 > int.MaxValue) {
            throw new InvalidDataException($"Surface asset '{path}' has invalid grid frequency {frequency}.");
        }

        var tileCount = 10 * frequency * frequency + 2;
        var kinds = new SurfaceKind[tileCount];
        using (var brotli = new BrotliStream(stream, CompressionMode.Decompress, leaveOpen: true)) {
            brotli.ReadExactly(MemoryMarshal.AsBytes(kinds.AsSpan()));
            if (brotli.ReadByte() != -1) {
                throw new InvalidDataException($"Surface asset '{path}' has unexpected trailing payload bytes.");
            }
        }

        for (var tile = 0; tile < kinds.Length; tile++) {
            var value = (byte)kinds[tile];
            if (value > (byte)SurfaceKind.Lake) {
                throw new InvalidDataException($"Surface asset '{path}' has invalid category {value} for TileId {tile}.");
            }
        }
        return new SurfaceData(frequency, kinds);
    }
}

#if DEBUG
internal static class SurfaceWriter {
    internal static async Task Write(string source, int frequency) {
        if (!File.Exists("monogame.csproj")) {
            throw new InvalidOperationException("Run --build-surface from the project root.");
        }
        source = Path.GetFullPath(source);
        if (!File.Exists(source)) throw new FileNotFoundException("Surface source was not found.", source);

        var grid = new SphereGrid(frequency);
        var sw = Stopwatch.StartNew();
        Console.WriteLine($"Sampling {source} onto F={frequency} ({grid.TileCount:N0} tiles)...");
        var (kinds, fallbackCount) = await Gmt.SampleSurface(grid, source);

        int oceanCount = 0, landCount = 0, lakeCount = 0;
        for (var tile = 0; tile < kinds.Length; tile++) {
            switch (kinds[tile]) {
                case SurfaceKind.Ocean: oceanCount++; break;
                case SurfaceKind.Land: landCount++; break;
                case SurfaceKind.Lake: lakeCount++; break;
            }
        }

        var path = Path.GetFullPath(Path.Combine("Content", "surface.bin"));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try {
            using (var stream = File.Create(temp)) {
                Span<byte> header = stackalloc byte[SurfaceFormat.HeaderSize];
                BinaryPrimitives.WriteUInt32LittleEndian(header[0..4], SurfaceFormat.Magic);
                BinaryPrimitives.WriteUInt32LittleEndian(header[4..8], SurfaceFormat.Version);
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
            $"Wrote {kinds.Length:N0} surface categories (Ocean={oceanCount:N0}, Land={landCount:N0} [{100.0 * landCount / kinds.Length:F2}%], Lake={lakeCount:N0}, Fallbacks={fallbackCount:N0}) "
            + $"to {path} ({fileBytes:N0} bytes) in {sw.Elapsed.TotalSeconds:F2}s."
        );
    }
}
#endif

internal sealed class SurfaceData {
    private readonly SurfaceKind[] _kinds;

    internal int Frequency { get; }
    internal int Count => _kinds.Length;

    internal SurfaceData(int frequency, SurfaceKind[] kinds) {
        Frequency = frequency;
        _kinds = kinds;
    }

    internal SurfaceKind GetKind(int tileId) => _kinds[tileId];
}
