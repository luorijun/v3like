using System;
using Gum;
using Gum.Forms;
using Gum.Forms.Controls;
using Gum.Wireframe;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;
using monogame.Grid;

namespace monogame.Gui;

// GameApp owns the lifetime; Gum owns its controls, GameManager owns the font.
internal static class GuiManager {
    private static Game s_game;
    private static GumService s_gum;
    private static MapPanel s_mapPanel;

    internal static void Initialize(Game game) {
        s_game = game;
        s_gum = GumService.Default;
        s_gum.Initialize(game, DefaultVisualsVersion.V3);
        game.Deactivated += OnDeactivated;
    }

    internal static void Apply(Map map) {
        s_mapPanel = new MapPanel(map, GameManager.Font);
    }

    internal static void Update(GameTime gameTime) {
        // Preserve the preceding UI's ownership before adding Gum's focus.
        var blocked = InputManager.Focus == InputFocus.UI;
        // Update the canvas before hit testing, including the first frame after a resize.
        var viewport = s_game.GraphicsDevice.Viewport;
        if (s_gum.CanvasWidth != viewport.Width || s_gum.CanvasHeight != viewport.Height) {
            s_gum.CanvasWidth = viewport.Width;
            s_gum.CanvasHeight = viewport.Height;
            s_gum.Root.Width = viewport.Width;
            s_gum.Root.Height = viewport.Height;
            s_gum.Root.UpdateLayout();
        }
        var overPanel = s_game.IsActive && s_mapPanel.Contains(InputManager.MousePosition);
        InputManager.Focus = blocked || overPanel || InteractiveGue.CurrentInputReceiver != null
            ? InputFocus.UI : InputFocus.Scene;

        if (blocked || !s_game.IsActive
            || InputManager.IsClick(Keys.Escape, InputFocus.UI)) {
            if (InteractiveGue.CurrentInputReceiver is FrameworkElement focused) focused.IsFocused = false;
            InteractiveGue.CurrentInputReceiver = null;
        }

        // Gum still samples input while blocked, so re-enabling cannot manufacture a new press.
        s_gum.Root.IsEnabled = s_game.IsActive && !blocked;
        if (!s_gum.Root.IsEnabled) {
            s_gum.Cursor.VisualPushed = null;
        }
        s_gum.Update(gameTime);
        s_mapPanel.Refresh();
    }

    internal static void Draw() => s_gum.Draw();

    private static void OnDeactivated(object sender, EventArgs args) {
        s_gum.Cursor.ClearInputValues();
        s_gum.Cursor.VisualPushed = null;
        InteractiveGue.CurrentInputReceiver = null;
    }

    internal static void Dispose() {
        s_game.Deactivated -= OnDeactivated;
        s_gum.Uninitialize();
        s_mapPanel = null;
        s_gum = null;
        s_game = null;
    }
}
