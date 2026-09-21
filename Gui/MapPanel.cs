using System;
using Gum.DataTypes;
using Gum.Forms.Controls;
using Gum.Forms.DefaultVisuals.V3;
using Gum.Wireframe;
using Microsoft.Xna.Framework;
using monogame.Grid;
using RenderingLibrary.Graphics;

namespace monogame.Gui;

internal sealed class MapPanel {
    private const int Columns = 10;
    private const int ButtonSize = 40;
    private const int Gap = 8;
    private const int Margin = 20;

    // Presentation order and labels are independent of enum values.
    private static readonly (MapMode Mode, string Name)[] s_modes = [
        (MapMode.Raw, "编号"),
        (MapMode.Surface, "轮廓"),
        (MapMode.Terrain, "地形"),
    ];

    private readonly Map _map;
    private readonly Panel _root;
    private readonly ButtonVisual[] _buttons = new ButtonVisual[s_modes.Length];
    private MapMode? _displayedMode;

    internal MapPanel(Map map, BitmapFont font) {
        _map = map;
        var columns = Math.Min(Columns, s_modes.Length);
        var rows = (s_modes.Length + Columns - 1) / Columns;
        _root = new Panel {
            WidthUnits = DimensionUnitType.Absolute,
            HeightUnits = DimensionUnitType.Absolute,
            Width = columns * ButtonSize + (columns - 1) * Gap,
            Height = rows * ButtonSize + (rows - 1) * Gap,
        };
        _root.Anchor(Anchor.BottomLeft);
        _root.X = Margin;
        _root.Y = -Margin;
        _root.Visual.HasEvents = true;
        _root.AddToRoot();

        for (var i = 0; i < s_modes.Length; i++) {
            var mode = s_modes[i].Mode;
            var visual = new ButtonVisual();
            visual.TextInstance.Typeface = font;
            visual.TextInstance.FontScale = 1;
            visual.TextInstance.WidthUnits = DimensionUnitType.RelativeToParent;
            visual.TextInstance.Width = 0;
            visual.TextInstance.HeightUnits = DimensionUnitType.RelativeToParent;
            visual.TextInstance.Height = 0;
            visual.TextInstance.HorizontalAlignment = HorizontalAlignment.Center;
            visual.TextInstance.VerticalAlignment = VerticalAlignment.Center;
            var button = visual.FormsControl;
            button.Text = s_modes[i].Name;
            button.WidthUnits = DimensionUnitType.Absolute;
            button.HeightUnits = DimensionUnitType.Absolute;
            button.Width = ButtonSize;
            button.Height = ButtonSize;
            button.X = i % Columns * (ButtonSize + Gap);
            button.Y = i / Columns * (ButtonSize + Gap);
            button.Click += (_, _) => _map.SetMode(mode);
            _root.AddChild(button);
            _buttons[i] = visual;
        }
        Refresh();
    }

    internal bool Contains(Point point) => point.X >= _root.AbsoluteLeft
        && point.X < _root.AbsoluteLeft + _root.ActualWidth
        && point.Y >= _root.AbsoluteTop
        && point.Y < _root.AbsoluteTop + _root.ActualHeight;

    internal void Refresh() {
        if (_displayedMode == _map.Mode) return;
        _displayedMode = _map.Mode;
        for (var i = 0; i < _buttons.Length; i++) {
            _buttons[i].BackgroundColor = s_modes[i].Mode == _map.Mode
                ? new Color(35, 105, 150) : new Color(32, 40, 52);
        }
    }
}
