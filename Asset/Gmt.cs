#if DEBUG
using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using monogame.Grid;

namespace monogame.Asset;

// High-resolution native binary GMT raster reader and lock-free band-parallel spherical sampler.
internal static class Gmt {
    private const int NativeHeaderSize = 892;
    private const double GeographicTolerance = 1e-6;
    private const short ShallowWaterDepthMeters = -200;
    private const double NeighborSlopeFactor = 1.5;
    private const double HighAltitudeThresholdMeters = 2500.0;
    private const double HighAltitudeReliefFactor = 0.06;
    private const double PlainMaxReliefMeters = 85.0;
    private const double HillMaxReliefMeters = 300.0;
    private static readonly string s_gmtExecutable = ResolveGmtExecutable();

    internal readonly record struct RasterInfo(
        double XMin,
        double XMax,
        double YMin,
        double YMax,
        double ZMin,
        double ZMax,
        double XInc,
        double YInc,
        int Columns,
        int Rows,
        int Registration
    ) {
        internal bool WrapsLongitude =>
            Registration == 0 && Math.Abs((XMax - XMin) - 360.0) <= GeographicTolerance;

        internal int UniqueColumns => WrapsLongitude ? Columns - 1 : Columns;

        internal bool MatchesGrid(in RasterInfo other) =>
            Columns == other.Columns && Rows == other.Rows && Registration == other.Registration;

        internal double GetLongitudeRadians(int col) {
            var degrees = Registration == 0
                ? XMin + col * XInc
                : XMin + (col + 0.5) * XInc;
            return degrees * (Math.PI / 180.0);
        }

        internal double GetLatitudeRadians(int row) {
            var degrees = Registration == 0
                ? YMax - row * YInc
                : YMax - (row + 0.5) * YInc;
            return degrees * (Math.PI / 180.0);
        }

        internal int GetNearestIndex(in Vector3 unitDirection) {
            var lon = Math.Atan2(-unitDirection.Z, unitDirection.X) * (180.0 / Math.PI);
            var lat = Math.Asin(Math.Clamp(unitDirection.Y, -1.0, 1.0)) * (180.0 / Math.PI);
            var uniqueCols = UniqueColumns;

            int col;
            int row;
            if (Registration == 0) {
                col = (int)Math.Round((lon - XMin) / XInc) % uniqueCols;
                if (col < 0) col += uniqueCols;
                row = Math.Clamp((int)Math.Round((YMax - lat) / YInc), 0, Rows - 1);
            }
            else {
                col = (int)Math.Floor((lon - XMin) / XInc) % uniqueCols;
                if (col < 0) col += uniqueCols;
                row = Math.Clamp((int)Math.Floor((YMax - lat) / YInc), 0, Rows - 1);
            }

            return row * Columns + col;
        }
    }

    internal static async Task<RasterInfo> ReadInfo(string source) {
        var output = await RunGmt("grdinfo", "-C", source);
        var line = output.Trim();
        var columns = line.Split('\t', StringSplitOptions.RemoveEmptyEntries);
        if (columns.Length < 12) {
            columns = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
        }
        if (columns.Length < 12) {
            throw new InvalidDataException($"Unexpected 'gmt grdinfo -C' output for '{source}': {line}");
        }

        var xMin = ParseDouble(columns[1], source, "x_min");
        var xMax = ParseDouble(columns[2], source, "x_max");
        var yMin = ParseDouble(columns[3], source, "y_min");
        var yMax = ParseDouble(columns[4], source, "y_max");
        var zMin = ParseDouble(columns[5], source, "z_min");
        var zMax = ParseDouble(columns[6], source, "z_max");
        var cols = ParseInt(columns[9], source, "n_columns");
        var rows = ParseInt(columns[10], source, "n_rows");
        var reg = ParseInt(columns[11], source, "registration");

        if (Math.Abs(xMin - (-180.0)) > GeographicTolerance
            || Math.Abs(xMax - 180.0) > GeographicTolerance
            || Math.Abs(yMin - (-90.0)) > GeographicTolerance
            || Math.Abs(yMax - 90.0) > GeographicTolerance) {
            throw new InvalidDataException(
                $"Raster '{source}' must cover global bounds [-180, 180] x [-90, 90]; got [{xMin}, {xMax}] x [{yMin}, {yMax}]."
            );
        }
        if (cols < 2 || rows < 2 || (reg != 0 && reg != 1)) {
            throw new InvalidDataException(
                $"Raster '{source}' has invalid grid dimensions ({cols}x{rows}, registration={reg})."
            );
        }

        var xInc = reg == 0 ? (xMax - xMin) / (cols - 1) : (xMax - xMin) / cols;
        var yInc = reg == 0 ? (yMax - yMin) / (rows - 1) : (yMax - yMin) / rows;
        return new RasterInfo(xMin, xMax, yMin, yMax, zMin, zMax, xInc, yInc, cols, rows, reg);
    }

    internal static async Task<(SurfaceKind[] Kinds, int FallbackCount)> SampleSurface(
        SphereGrid grid,
        string maskSource
    ) {
        var (info, maskData) = await ReadNativeGrid<sbyte>(maskSource, "bb");
        var kinds = AggregateSurfaceKinds(grid, info, maskData, out var fallbackCount);
        return (kinds, fallbackCount);
    }

    internal static async Task<(TerrainKind[] Kinds, int FallbackCount)> SampleTerrain(
        SphereGrid grid,
        string reliefSource,
        string maskSource
    ) {
        if (string.IsNullOrWhiteSpace(maskSource)) {
            throw new ArgumentException("Mask source is required to classify terrain.", nameof(maskSource));
        }

        var tileCount = grid.TileCount;
        var (maskInfo, maskData) = await ReadNativeGrid<sbyte>(maskSource, "bb");
        var surfaceKinds = AggregateSurfaceKinds(grid, maskInfo, maskData, out _);

        var (reliefInfo, reliefData) = await ReadNativeGrid<short>(reliefSource, "bs");
        var sameGrid = maskInfo.MatchesGrid(reliefInfo);

        var weightedSum = new float[tileCount];
        var weightSum = new float[tileCount];
        var minH = new short[tileCount];
        var maxH = new short[tileCount];
        Array.Fill(minH, short.MaxValue);
        Array.Fill(maxH, short.MinValue);

        var (cosLon, sinLon) = CreateLongitudeAxes(reliefInfo);
        var uniqueCols = reliefInfo.UniqueColumns;
        var stride = reliefInfo.Columns;
        var bandRows = ComputeBandRows(grid, reliefInfo.Rows);

        RunTwoPassBands(reliefInfo.Rows, bandRows, (rowStart, rowEnd) => {
            var faceHint = -1;
            int hi = 0, hj = 0, hk = 0;

            for (var row = rowStart; row < rowEnd; row++) {
                var latRad = reliefInfo.GetLatitudeRadians(row);
                var cosLat = (float)Math.Cos(latRad);
                var sinLat = (float)Math.Sin(latRad);
                var areaWeight = MathF.Max(cosLat, 1e-6f);
                var rowOffset = row * stride;

                for (var col = 0; col < uniqueCols; col++) {
                    var offset = rowOffset + col;
                    var h = reliefData[offset];
                    if (h == short.MinValue) {
                        continue;
                    }

                    var unitDirection = new Vector3(
                        cosLat * cosLon[col],
                        sinLat,
                        -cosLat * sinLon[col]
                    );
                    var tile = grid.LocateHinted(unitDirection, ref faceHint, ref hi, ref hj, ref hk);

                    var maskIdx = sameGrid ? offset : maskInfo.GetNearestIndex(unitDirection);
                    if (MapMaskCategory(maskData[maskIdx], maskIdx) != surfaceKinds[tile]) {
                        continue;
                    }

                    weightedSum[tile] += areaWeight * h;
                    weightSum[tile] += areaWeight;
                    if (h < minH[tile]) minH[tile] = h;
                    if (h > maxH[tile]) maxH[tile] = h;
                }
            }
        });

        var heights = new short[tileCount];
        var reliefs = new ushort[tileCount];
        var fallbackCount = 0;

        for (var tile = 0; tile < tileCount; tile++) {
            var w = weightSum[tile];
            if (w <= 0.0f) {
                var idx = reliefInfo.GetNearestIndex(grid.GetCenter(tile));
                var h = reliefData[idx];
                heights[tile] = h == short.MinValue ? (short)0 : h;
                reliefs[tile] = 0;
                fallbackCount++;
                continue;
            }

            var mean = Math.Round(weightedSum[tile] / w, MidpointRounding.AwayFromZero);
            heights[tile] = (short)Math.Clamp(mean, short.MinValue + 1, short.MaxValue);
            var span = maxH[tile] - minH[tile];
            reliefs[tile] = (ushort)Math.Clamp(span, 0, ushort.MaxValue);
        }

        var kinds = ClassifyTerrain(grid, surfaceKinds, heights, reliefs);
        return (kinds, fallbackCount);
    }

    private static TerrainKind[] ClassifyTerrain(
        SphereGrid grid,
        SurfaceKind[] surfaceKinds,
        short[] heights,
        ushort[] reliefs
    ) {
        var kinds = new TerrainKind[grid.TileCount];
        Parallel.For(0, kinds.Length, tile => {
            kinds[tile] = ClassifyTile(grid, surfaceKinds, heights, reliefs, tile);
        });
        return kinds;
    }

    private static TerrainKind ClassifyTile(
        SphereGrid grid,
        SurfaceKind[] surfaceKinds,
        short[] heights,
        ushort[] reliefs,
        int tile
    ) {
        return surfaceKinds[tile] switch {
            SurfaceKind.Ocean => heights[tile] >= ShallowWaterDepthMeters
                ? TerrainKind.ShallowWater
                : TerrainKind.DeepWater,
            // Lakes have no bathymetry source yet and are kept distinct via SurfaceKind at render time.
            SurfaceKind.Lake => TerrainKind.ShallowWater,
            SurfaceKind.Land => ClassifyLandTile(grid, surfaceKinds, heights, reliefs, tile),
            _ => throw new InvalidOperationException($"Unknown surface category {surfaceKinds[tile]} for TileId {tile}."),
        };
    }

    private static TerrainKind ClassifyLandTile(
        SphereGrid grid,
        SurfaceKind[] surfaceKinds,
        short[] heights,
        ushort[] reliefs,
        int tile
    ) {
        Span<int> neighbors = stackalloc int[SphereGrid.MaximumNeighborCount];
        var neighborCount = grid.GetNeighbors(tile, neighbors);
        var centerHeight = heights[tile];
        double sumSq = 0.0;
        var landNeighbors = 0;

        for (var index = 0; index < neighborCount; index++) {
            var neighbor = neighbors[index];
            if (surfaceKinds[neighbor] != SurfaceKind.Land) {
                continue;
            }

            double diff = heights[neighbor] - centerHeight;
            sumSq += diff * diff;
            landNeighbors++;
        }

        var rmsSlope = landNeighbors > 0 ? Math.Sqrt(sumSq / landNeighbors) : 0.0;
        var highAltitudeBoost = Math.Max(0.0, (centerHeight - HighAltitudeThresholdMeters) * HighAltitudeReliefFactor);
        var score = Math.Max((double)reliefs[tile], NeighborSlopeFactor * rmsSlope) + highAltitudeBoost;

        if (score < PlainMaxReliefMeters) return TerrainKind.Plain;
        return score < HillMaxReliefMeters ? TerrainKind.Hill : TerrainKind.Mountain;
    }

    private static SurfaceKind[] AggregateSurfaceKinds(
        SphereGrid grid,
        RasterInfo info,
        sbyte[] maskData,
        out int fallbackCount
    ) {
        var tileCount = grid.TileCount;
        var weights = new float[tileCount * 3];
        var (cosLon, sinLon) = CreateLongitudeAxes(info);
        var uniqueCols = info.UniqueColumns;
        var stride = info.Columns;
        var bandRows = ComputeBandRows(grid, info.Rows);

        RunTwoPassBands(info.Rows, bandRows, (rowStart, rowEnd) => {
            var faceHint = -1;
            int hi = 0, hj = 0, hk = 0;

            for (var row = rowStart; row < rowEnd; row++) {
                var latRad = info.GetLatitudeRadians(row);
                var cosLat = (float)Math.Cos(latRad);
                var sinLat = (float)Math.Sin(latRad);
                var areaWeight = MathF.Max(cosLat, 1e-6f);
                var rowOffset = row * stride;

                for (var col = 0; col < uniqueCols; col++) {
                    var offset = rowOffset + col;
                    var category = MapMaskCategory(maskData[offset], offset);
                    var unitDirection = new Vector3(
                        cosLat * cosLon[col],
                        sinLat,
                        -cosLat * sinLon[col]
                    );
                    var tile = grid.LocateHinted(unitDirection, ref faceHint, ref hi, ref hj, ref hk);
                    weights[tile * 3 + (int)category] += areaWeight;
                }
            }
        });

        var kinds = new SurfaceKind[tileCount];
        fallbackCount = 0;
        for (var tile = 0; tile < tileCount; tile++) {
            var wOcean = weights[tile * 3];
            var wLand = weights[tile * 3 + 1];
            var wLake = weights[tile * 3 + 2];

            if (wOcean == 0.0f && wLand == 0.0f && wLake == 0.0f) {
                var idx = info.GetNearestIndex(grid.GetCenter(tile));
                kinds[tile] = MapMaskCategory(maskData[idx], idx);
                fallbackCount++;
            }
            else if (wLand >= wLake && wLand >= wOcean) {
                kinds[tile] = SurfaceKind.Land;
            }
            else if (wLake >= wOcean) {
                kinds[tile] = SurfaceKind.Lake;
            }
            else {
                kinds[tile] = SurfaceKind.Ocean;
            }
        }

        return kinds;
    }

    private static SurfaceKind MapMaskCategory(sbyte value, int index) => value switch {
        0 => SurfaceKind.Ocean,
        1 or 3 => SurfaceKind.Land,
        2 or 4 => SurfaceKind.Lake,
        _ => throw new InvalidDataException($"Unknown GSHHG mask category {value} at raster index {index}."),
    };

    private static (float[] CosLon, float[] SinLon) CreateLongitudeAxes(in RasterInfo info) {
        var uniqueCols = info.UniqueColumns;
        var cosLon = new float[uniqueCols];
        var sinLon = new float[uniqueCols];
        for (var col = 0; col < uniqueCols; col++) {
            var lonRad = info.GetLongitudeRadians(col);
            cosLon[col] = (float)Math.Cos(lonRad);
            sinLon[col] = (float)Math.Sin(lonRad);
        }
        return (cosLon, sinLon);
    }

    private static int ComputeBandRows(SphereGrid grid, int rows) {
        // Bands spanning >= 2.5 / F of full latitude prevent same-tile writes across alternating bands.
        return Math.Max(64, (int)Math.Ceiling(rows * 2.5 / grid.Frequency));
    }

    private static void RunTwoPassBands(int rows, int bandRows, Action<int, int> processBand) {
        var bandCount = (rows + bandRows - 1) / bandRows;
        for (var parity = 0; parity < 2; parity++) {
            var passCount = (bandCount - parity + 1) / 2;
            if (passCount <= 0) continue;

            var currentParity = parity;
            Parallel.For(0, passCount, index => {
                var band = index * 2 + currentParity;
                var rowStart = band * bandRows;
                var rowEnd = Math.Min(rows, rowStart + bandRows);
                processBand(rowStart, rowEnd);
            });
        }
    }

    private static async Task<(RasterInfo Info, T[] Data)> ReadNativeGrid<T>(string source, string formatCode)
        where T : unmanaged {
        var info = await ReadInfo(source);
        var temp = Path.Combine(Path.GetTempPath(), $"v3like-gmt-{Guid.NewGuid():N}.bin");
        try {
            await RunGmt("grdconvert", source, $"-G{temp}={formatCode}");

            using var stream = File.OpenRead(temp);
            var expectedLength = NativeHeaderSize + (long)info.Columns * info.Rows * Unsafe.SizeOf<T>();
            if (stream.Length != expectedLength) {
                throw new InvalidDataException(
                    $"GMT binary export '{temp}' has length {stream.Length}; expected {expectedLength} bytes."
                );
            }

            Span<byte> header = stackalloc byte[NativeHeaderSize];
            stream.ReadExactly(header);
            var cols = BinaryPrimitives.ReadInt32LittleEndian(header[0..4]);
            var rows = BinaryPrimitives.ReadInt32LittleEndian(header[4..8]);
            var reg = BinaryPrimitives.ReadInt32LittleEndian(header[8..12]);
            if (cols != info.Columns || rows != info.Rows || reg != info.Registration) {
                throw new InvalidDataException(
                    $"GMT native header mismatch for '{source}': got {cols}x{rows} (reg={reg}), expected {info.Columns}x{info.Rows} (reg={info.Registration})."
                );
            }

            var data = new T[(long)info.Columns * info.Rows];
            var bytes = MemoryMarshal.AsBytes(data.AsSpan());
            stream.ReadExactly(bytes);
            return (info, data);
        }
        finally {
            if (File.Exists(temp)) {
                File.Delete(temp);
            }
        }
    }

    private static async Task<string> RunGmt(params string[] arguments) {
        var start = new ProcessStartInfo(s_gmtExecutable) {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments) {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)
            ?? throw new InvalidOperationException($"Could not start GMT executable '{s_gmtExecutable}'.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        if (process.ExitCode != 0) {
            throw new InvalidOperationException($"GMT failed with exit code {process.ExitCode}: {stderr.Trim()}");
        }
        if (!string.IsNullOrWhiteSpace(stderr)) {
            Console.Error.WriteLine(stderr.Trim());
        }
        return stdout;
    }

    private static string ResolveGmtExecutable() {
        var candidate = FindGmtInPath(Environment.GetEnvironmentVariable("PATH"))
            ?? FindGmtInPath(Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User))
            ?? FindGmtInPath(Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine));
        return candidate ?? "gmt";
    }

    private static string FindGmtInPath(string pathVariable) {
        if (string.IsNullOrWhiteSpace(pathVariable)) return null;
        foreach (var entry in pathVariable.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)) {
            var dir = entry.Trim().Trim('"');
            if (dir.Length == 0) continue;
            var exe = Path.Combine(dir, "gmt.exe");
            if (File.Exists(exe)) return exe;
        }
        return null;
    }

    private static double ParseDouble(string text, string source, string field) {
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            || !double.IsFinite(value)) {
            throw new InvalidDataException($"Invalid {field} '{text}' from GMT for '{source}'.");
        }
        return value;
    }

    private static int ParseInt(string text, string source, string field) {
        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)) {
            throw new InvalidDataException($"Invalid {field} '{text}' from GMT for '{source}'.");
        }
        return value;
    }
}
#endif
