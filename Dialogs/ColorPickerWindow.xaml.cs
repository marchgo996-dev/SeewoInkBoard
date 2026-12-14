using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace SeewoInkBoard.Dialogs;

public partial class ColorPickerWindow : Window
{
    private bool _suppress;
    private bool _draggingSv;
    private bool _draggingHue;

    private double _hue;
    private double _sat = 1.0;
    private double _val = 1.0;

    public Color SelectedColor { get; private set; }

    public ColorPickerWindow(Color initialColor)
    {
        InitializeComponent();
        SelectedColor = initialColor;
        Services.TouchNumericDrag.AttachToWindow(this);
        Services.TouchScrollHelper.Attach(ColorPaletteScroll);
        Services.WindowMotionHelper.AttachEntranceAnimation(this);
        Loaded += (_, _) =>
        {
            ApplyColorToUi(initialColor, updateHex: true);
            RebuildCustomColorsPanel();
        };
    }

    private void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        Services.TouchNumericDrag.SafeDragMove(this, e);
    }

    private void ApplyColorToUi(Color c, bool updateHex)
    {
        _suppress = true;
        try
        {
            SelectedColor = c;
            RgbToHsv(c, out _hue, out _sat, out _val);
            UpdateVisuals(updateHex);
        }
        finally
        {
            _suppress = false;
        }
    }

    private void UpdateVisuals(bool updateHex)
    {
        Color pureHue = HsvToRgb(_hue, 1.0, 1.0);
        SvHueBg.Fill = new SolidColorBrush(pureHue);

        Color current = HsvToRgb(_hue, _sat, _val);
        SelectedColor = current;
        PreviewSwatch.Background = new SolidColorBrush(current);
        RgbReadout.Text = $"RGB({current.R},{current.G},{current.B})";

        double svW = SvGrid.ActualWidth > 0 ? SvGrid.ActualWidth : 260;
        double svH = SvGrid.ActualHeight > 0 ? SvGrid.ActualHeight : 174;
        Canvas.SetLeft(SvThumb, Math.Clamp(_sat * svW - 8, -4, svW - 12));
        Canvas.SetTop(SvThumb, Math.Clamp((1.0 - _val) * svH - 8, -4, svH - 12));

        double hueH = HueGrid.ActualHeight > 0 ? HueGrid.ActualHeight : 174;
        Canvas.SetLeft(HueThumb, 0);
        Canvas.SetTop(HueThumb, Math.Clamp((_hue / 360.0) * hueH - 4, 0, hueH - 8));

        if (updateHex)
        {
            _suppress = true;
            HexInput.Text = $"#{current.R:X2}{current.G:X2}{current.B:X2}";
            _suppress = false;
        }
    }

    #region 2D Saturation-Brightness Drag

    private void SvGrid_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _draggingSv = true;
        SvGrid.CaptureMouse();
        UpdateSvFromPoint(e.GetPosition(SvGrid));
    }

    private void SvGrid_MouseMove(object sender, MouseEventArgs e)
    {
        if (_draggingSv)
            UpdateSvFromPoint(e.GetPosition(SvGrid));
    }

    private void SvGrid_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_draggingSv) return;
        _draggingSv = false;
        SvGrid.ReleaseMouseCapture();
    }

    private void UpdateSvFromPoint(Point p)
    {
        double w = Math.Max(SvGrid.ActualWidth, 1);
        double h = Math.Max(SvGrid.ActualHeight, 1);
        _sat = Math.Clamp(p.X / w, 0.0, 1.0);
        _val = Math.Clamp(1.0 - (p.Y / h), 0.0, 1.0);
        UpdateVisuals(updateHex: true);
    }

    #endregion

    #region Rainbow Hue Bar Drag

    private void HueGrid_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _draggingHue = true;
        HueGrid.CaptureMouse();
        UpdateHueFromPoint(e.GetPosition(HueGrid));
    }

    private void HueGrid_MouseMove(object sender, MouseEventArgs e)
    {
        if (_draggingHue)
            UpdateHueFromPoint(e.GetPosition(HueGrid));
    }

    private void HueGrid_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_draggingHue) return;
        _draggingHue = false;
        HueGrid.ReleaseMouseCapture();
    }

    private void UpdateHueFromPoint(Point p)
    {
        double h = Math.Max(HueGrid.ActualHeight, 1);
        _hue = Math.Clamp((p.Y / h) * 360.0, 0.0, 359.9);
        UpdateVisuals(updateHex: true);
    }

    #endregion

    private void HexInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppress) return;
        string raw = HexInput.Text.Trim();
        if (!raw.StartsWith('#')) raw = "#" + raw;
        if (raw.Length == 7)
        {
            try
            {
                var c = (Color)ColorConverter.ConvertFromString(raw);
                ApplyColorToUi(c, updateHex: false);
            }
            catch
            {
                // Ignore incomplete hex
            }
        }
    }

    private void QuickColor_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string hex)
        {
            var c = (Color)ColorConverter.ConvertFromString(hex);
            ApplyColorToUi(c, updateHex: true);
        }
    }

    private static readonly string CustomColorsFilePath = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SeewoInkBoard",
        "custom_colors.json");

    private static List<string> LoadCustomColors()
    {
        try
        {
            if (System.IO.File.Exists(CustomColorsFilePath))
            {
                string json = System.IO.File.ReadAllText(CustomColorsFilePath);
                var parsed = System.Text.Json.JsonSerializer.Deserialize<List<string>>(json);
                if (parsed != null)
                    return parsed;
            }

            var settings = Services.SettingsPersistence.Load();
            return settings.CustomPaletteColors ?? new List<string>();
        }
        catch
        {
            return new List<string>();
        }
    }

    private static void SaveCustomColors(List<string> list)
    {
        try
        {
            string? dir = System.IO.Path.GetDirectoryName(CustomColorsFilePath);
            if (!string.IsNullOrEmpty(dir))
                System.IO.Directory.CreateDirectory(dir);
            string json = System.Text.Json.JsonSerializer.Serialize(list);
            System.IO.File.WriteAllText(CustomColorsFilePath, json);
        }
        catch { }
    }

    private void BtnAddCustomColor_Click(object sender, RoutedEventArgs e)
    {
        Color c = SelectedColor;
        string hex = $"#FF{c.R:X2}{c.G:X2}{c.B:X2}";
        var list = LoadCustomColors();
        list.RemoveAll(x => string.Equals(x, hex, StringComparison.OrdinalIgnoreCase));
        list.Insert(0, hex);
        if (list.Count > 24)
            list.RemoveRange(24, list.Count - 24);
        SaveCustomColors(list);
        RebuildCustomColorsPanel();
    }

    private void RebuildCustomColorsPanel()
    {
        CustomColorsPanel.Children.Clear();
        var list = LoadCustomColors();
        if (list.Count == 0)
        {
            CustomColorsPanel.Children.Add(new TextBlock
            {
                Text = "暂无收藏，选中颜色后点击右上角「+ 加入色卡」",
                Foreground = TryFindResource("TextMutedBrush") as Brush ?? Brushes.Gray,
                FontSize = 11,
                Margin = new Thickness(4, 4, 4, 4)
            });
            return;
        }

        var swatchStyle = TryFindResource("ColorSwatchStyle") as Style;
        foreach (string hex in list)
        {
            try
            {
                var c = (Color)ColorConverter.ConvertFromString(hex);
                var btn = new Button
                {
                    Style = swatchStyle,
                    Background = new SolidColorBrush(c),
                    Tag = hex,
                    ToolTip = $"{hex}（左键选用 · 右键移除）"
                };
                btn.Click += QuickColor_Click;
                btn.MouseRightButtonUp += (_, _) =>
                {
                    var curList = LoadCustomColors();
                    curList.RemoveAll(x => string.Equals(x, hex, StringComparison.OrdinalIgnoreCase));
                    SaveCustomColors(curList);
                    RebuildCustomColorsPanel();
                };
                CustomColorsPanel.Children.Add(btn);
            }
            catch { }
        }
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void BtnOk_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private static void RgbToHsv(Color c, out double h, out double s, out double v)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        double delta = max - min;

        h = 0;
        if (delta > 1e-6)
        {
            if (max == r) h = 60.0 * (((g - b) / delta) % 6.0);
            else if (max == g) h = 60.0 * (((b - r) / delta) + 2.0);
            else h = 60.0 * (((r - g) / delta) + 4.0);
        }
        if (h < 0) h += 360.0;
        s = max < 1e-6 ? 0 : delta / max;
        v = max;
    }

    private static Color HsvToRgb(double h, double s, double v)
    {
        double c = v * s;
        double x = c * (1 - Math.Abs((h / 60.0) % 2 - 1));
        double m = v - c;
        double r = 0, g = 0, b = 0;

        if (h < 60) { r = c; g = x; }
        else if (h < 120) { r = x; g = c; }
        else if (h < 180) { g = c; b = x; }
        else if (h < 240) { g = x; b = c; }
        else if (h < 300) { r = x; b = c; }
        else { r = c; b = x; }

        return Color.FromRgb(
            (byte)Math.Clamp(Math.Round((r + m) * 255), 0, 255),
            (byte)Math.Clamp(Math.Round((g + m) * 255), 0, 255),
            (byte)Math.Clamp(Math.Round((b + m) * 255), 0, 255));
    }
}
