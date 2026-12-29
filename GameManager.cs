using System;
using System.IO;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Content;
using Microsoft.Xna.Framework.Graphics;
using monogame.Asset;
using RenderingLibrary.Graphics;

namespace monogame;

// Owns shared assets. MonoGame owns the content manager and graphics device.
internal static class GameManager {
    private static ContentManager s_content;

    internal static GraphicsDevice GraphicsDevice { get; private set; }
    internal static Effect SurfaceEffect { get; private set; }
    internal static BitmapFont Font { get; private set; }
    internal static SurfaceData Surface { get; private set; }
    internal static TerrainData Terrain { get; private set; }

    internal static void Initialize(Game game) {
        if (s_content != null) {
            throw new InvalidOperationException("GameManager is already initialized.");
        }

        game.Content.RootDirectory = "Content";
        var surface = SurfaceReader.Read();
        var terrain = TerrainReader.Read();
        if (surface.Frequency != terrain.Frequency) {
            throw new InvalidDataException(
                $"Surface grid frequency ({surface.Frequency}) does not match terrain grid frequency ({terrain.Frequency})."
            );
        }
        SurfaceEffect = game.Content.Load<Effect>("Effects/TileSurface");
        var fontPath = Path.Combine(AppContext.BaseDirectory, "Content", "Gui", "font");
        var fontData = File.ReadAllText(fontPath + ".fnt");
        var fontTexture = Texture2D.FromFile(game.GraphicsDevice, fontPath + ".png");
        // The texture-array constructor gives the font ownership of its atlas.
        Font = new BitmapFont([fontTexture], fontData);
        Surface = surface;
        Terrain = terrain;
        GraphicsDevice = game.GraphicsDevice;
        s_content = game.Content;
    }

    // Called after all consumers have released their own resources.
    internal static void Dispose() {
        Font?.Dispose();
        Font = null;
        s_content?.Unload();
        s_content = null;
        SurfaceEffect = null;
        Surface = null;
        Terrain = null;
        GraphicsDevice = null;
    }
}
