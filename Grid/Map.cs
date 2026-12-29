using System;
using System.Numerics;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using SurfaceKind = monogame.Asset.SurfaceKind;
using TerrainKind = monogame.Asset.TerrainKind;
using Vector3 = Microsoft.Xna.Framework.Vector3;
using Vector4 = Microsoft.Xna.Framework.Vector4;

namespace monogame.Grid;

internal enum MapMode { Raw = 0, Terrain = 1, Surface = 2 }

// Owns tile interaction and display data. Shared assets belong to GameManager.
internal sealed class Map : IDisposable {
    private const int MaxTextureSize = 16384;

    private readonly SphereGrid _grid;
    private readonly Texture2D _tileDisplayColors;
    private readonly Color[] _displayColorBuffer;

    private readonly EffectParameter _tileDisplayColorsParameter;
    private readonly EffectParameter _tileColorsWidthParameter;
    private readonly EffectParameter _gridFrequencyParameter;
    private readonly EffectParameter _tileSelectedParameter;
    private readonly EffectParameter _borderEdgesParameter;
    private readonly EffectParameter _borderCountParameter;
    private readonly EffectParameter _borderWidthParameter;
    private readonly Vector4[] _borderEdges = new Vector4[SphereGrid.MaximumNeighborCount];
    private float _borderWidth;
    private int _borderCount;

    internal MapMode Mode { get; private set; }
    internal int? TileSelected { get; private set; }

    // Selection border width in screen pixels, clamped per edge to a fraction of the tile radius.
    internal float BorderWidth {
        get => _borderWidth;
        set {
            if (!float.IsFinite(value) || value < 0) {
                throw new ArgumentOutOfRangeException(nameof(value), "BorderWidth must be finite and non-negative.");
            }
            if (_borderWidth == value) return;
            _borderWidth = value;
            UpdateBorder();
        }
    }

    internal Map(in MapConfig config) {
        if (!Enum.IsDefined(config.Mode)) {
            throw new ArgumentOutOfRangeException(nameof(config), "Unknown map mode.");
        }

        _grid = new SphereGrid(GameManager.Surface.Frequency);
        if ((long)_grid.TileCount > (long)MaxTextureSize * MaxTextureSize) {
            throw new InvalidOperationException($"TileCount {_grid.TileCount} exceeds maximum 2D texture capacity.");
        }
        _displayColorBuffer = new Color[_grid.TileCount];

        Mode = config.Mode;
        BorderWidth = config.BorderWidth;
        var graphicsDevice = GameManager.GraphicsDevice;
        var effect = GameManager.SurfaceEffect;

        _tileDisplayColorsParameter = GetRequiredParameter(effect, "TileDisplayColors");
        _tileColorsWidthParameter = GetRequiredParameter(effect, "TileColorsWidth");
        _gridFrequencyParameter = GetRequiredParameter(effect, "GridFrequency");
        _tileSelectedParameter = GetRequiredParameter(effect, "TileSelected");
        _borderEdgesParameter = GetRequiredParameter(effect, "BorderEdges");
        _borderCountParameter = GetRequiredParameter(effect, "BorderCount");
        _borderWidthParameter = GetRequiredParameter(effect, "BorderWidth");

        var tables = SphereGrid.GpuFaceTables;
        GetRequiredParameter(effect, "FacePlanes").SetValue(tables.Planes);
        GetRequiredParameter(effect, "FaceVertexA").SetValue(tables.VertexA);
        GetRequiredParameter(effect, "FaceVertexB").SetValue(tables.VertexB);
        GetRequiredParameter(effect, "FaceVertexC").SetValue(tables.VertexC);
        GetRequiredParameter(effect, "FaceProjectionCoeff").SetValue(tables.ProjectionCoeff);
        GetRequiredParameter(effect, "FaceEdges").SetValue(tables.Edges);

        var textureWidth = CalculateTextureWidth(_grid.TileCount);
        var textureHeight = (_grid.TileCount + textureWidth - 1) / textureWidth;
        _tileDisplayColors = new Texture2D(
            graphicsDevice,
            textureWidth,
            textureHeight,
            false,
            SurfaceFormat.Color
        );
        try {
            FillDisplayColors(Mode);
            UpdateDisplayColors(0, _displayColorBuffer);
        }
        catch {
            _tileDisplayColors.Dispose();
            throw;
        }
    }

    internal void Update(in View view) {
        if (!InputManager.IsClick(MouseButton.Left, InputFocus.Scene)) return;

        var position = InputManager.MousePosition;
        if (!view.Viewport.Bounds.Contains(position)) return;

        // Picks the ideal unit sphere; the rendered LOD surface is an approximation.
        var ray = view.CreateRay(position);
        var distance = ray.Intersects(new BoundingSphere(Vector3.Zero, 1.0f));
        TileSelected = distance.HasValue
            ? _grid.Locate(Vector3.Normalize(ray.Position + ray.Direction * distance.Value))
            : null;
        UpdateBorder();
    }

    private void UpdateBorder() {
        _borderCount = 0;
        if (TileSelected is not int tile || _borderWidth == 0) return;

        // Re-normalize in double before differencing nearby centers so float32 radial rounding
        // noise is not amplified by the inverse edge chord length into a tilted bisector plane.
        var (cx, cy, cz) = NormalizeDouble(_grid.GetCenter(tile));
        Span<int> neighbors = stackalloc int[SphereGrid.MaximumNeighborCount];
        var count = _grid.GetNeighbors(tile, neighbors);
        for (var index = 0; index < count; index++) {
            var (nx, ny, nz) = NormalizeDouble(_grid.GetCenter(neighbors[index]));
            var (bx, by, bz) = NormalizeDouble(cx - nx, cy - ny, cz - nz);
            // Store exact unit bisector normal and center-to-edge sine for GPU pixel-space clamping.
            var centerSine = (float)Math.Clamp(cx * bx + cy * by + cz * bz, 0.0, 1.0);
            _borderEdges[_borderCount++] = new Vector4((float)bx, (float)by, (float)bz, centerSine);
        }
    }

    private static (double X, double Y, double Z) NormalizeDouble(in Vector3 vector) =>
        NormalizeDouble(vector.X, vector.Y, vector.Z);

    private static (double X, double Y, double Z) NormalizeDouble(double x, double y, double z) {
        var inverseLength = 1.0 / Math.Sqrt(x * x + y * y + z * z);
        return (x * inverseLength, y * inverseLength, z * inverseLength);
    }

    internal void SetMode(MapMode mode) {
        if (Mode == mode) return;
        FillDisplayColors(mode);
        UpdateDisplayColors(0, _displayColorBuffer);
        Mode = mode;
    }

    // Bind existing resources and selection before drawing; no texture upload here.
    internal void Bind() {
        _tileDisplayColorsParameter.SetValue(_tileDisplayColors);
        _tileColorsWidthParameter.SetValue(_tileDisplayColors.Width);
        _gridFrequencyParameter.SetValue(_grid.Frequency);
        _tileSelectedParameter.SetValue(TileSelected ?? -1);
        _borderEdgesParameter.SetValue(_borderEdges);
        _borderCountParameter.SetValue(_borderCount);
        _borderWidthParameter.SetValue(_borderWidth);
    }

    // Call on the graphics thread before drawing.
    internal void UpdateDisplayColors(int firstTileId, Color[] colors) {
        ArgumentNullException.ThrowIfNull(colors);
        if (firstTileId < 0 || firstTileId > _grid.TileCount
            || colors.Length > _grid.TileCount - firstTileId) {
            throw new ArgumentOutOfRangeException(nameof(firstTileId));
        }

        var width = _tileDisplayColors.Width;
        var offset = 0;
        while (offset < colors.Length) {
            var tile = firstTileId + offset;
            var x = tile % width;
            var remaining = colors.Length - offset;
            var rows = x == 0 ? remaining / width : 0;
            var region = rows > 0
                ? new Rectangle(0, tile / width, width, rows)
                : new Rectangle(x, tile / width, Math.Min(width - x, remaining), 1);
            var count = region.Width * region.Height;
            _tileDisplayColors.SetData(0, region, colors, offset, count);
            offset += count;
        }
    }

    public void Dispose() {
        _tileDisplayColors.Dispose();
    }

    private static int CalculateTextureWidth(int tileCount) {
        var minWidth = (uint)Math.Ceiling(Math.Sqrt(tileCount));
        return (int)Math.Clamp(BitOperations.RoundUpToPowerOf2(minWidth), 256u, (uint)MaxTextureSize);
    }

    private void FillDisplayColors(MapMode mode) {
        for (var tile = 0; tile < _displayColorBuffer.Length; tile++) {
            _displayColorBuffer[tile] = mode switch {
                MapMode.Raw => CreateIndexColor(tile),
                MapMode.Surface => GetSurfaceColor(GameManager.Surface.GetKind(tile)),
                MapMode.Terrain => GetTerrainColor(tile),
                _ => throw new ArgumentOutOfRangeException(nameof(mode)),
            };
        }
    }

    private static Color GetSurfaceColor(SurfaceKind surface) => surface switch {
        SurfaceKind.Land => new Color(83, 117, 76),
        SurfaceKind.Ocean => new Color(30, 82, 120),
        SurfaceKind.Lake => new Color(70, 170, 190),
        _ => throw new InvalidOperationException("Unknown surface category."),
    };

    private static Color GetTerrainColor(int tile) {
        var surface = GameManager.Surface.GetKind(tile);
        // Lake elevation does not describe water depth.
        if (surface == SurfaceKind.Lake) return GetSurfaceColor(surface);

        return GameManager.Terrain.GetKind(tile) switch {
            TerrainKind.Plain => new Color(83, 117, 76),
            TerrainKind.Hill => new Color(176, 161, 109),
            TerrainKind.Mountain => new Color(146, 119, 93),
            TerrainKind.ShallowWater => new Color(120, 185, 199),
            TerrainKind.DeepWater => GetSurfaceColor(SurfaceKind.Ocean),
            _ => throw new InvalidOperationException("Unknown terrain category."),
        };
    }

    private static Color CreateIndexColor(int tileId) {
        var hash = HashTileId((uint)tileId);
        return new Color((byte)hash, (byte)(hash >> 8), (byte)(hash >> 16), byte.MaxValue);
    }

    private static uint HashTileId(uint tileId) {
        var value = tileId + 0x9E3779B9u;
        value = (value ^ (value >> 16)) * 0x85EBCA6Bu;
        value = (value ^ (value >> 13)) * 0xC2B2AE35u;
        return value ^ (value >> 16);
    }

    private static EffectParameter GetRequiredParameter(Effect effect, string name) {
        return effect.Parameters[name]
            ?? throw new InvalidOperationException(
                $"The surface effect is missing its {name} parameter."
            );
    }
}

internal readonly record struct MapConfig(
    MapMode Mode,
    float BorderWidth
);
