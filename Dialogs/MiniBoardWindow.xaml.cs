using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SeewoInkBoard.Ink;

namespace SeewoInkBoard.Dialogs;

public partial class MiniBoardWindow : Window
{
    private readonly Color[] _boardColors =
    [
        Color.FromRgb(29, 60, 52),   // 黑板绿
        Color.FromRgb(24, 27, 34),   // 深空黑
        Color.FromRgb(248, 250, 252),// 纯净白
        Color.FromRgb(253, 246, 227) // 护眼米黄
    ];
    private int _bgIndex;

    public MiniBoardWindow(AppSettings settings)
    {
        InitializeComponent();
        MiniInkCanvas.Settings = settings;
        MiniInkCanvas.IsWhiteboardMode = true;
        MiniInkCanvas.PenStyle = PenStyle.SeewoCalligraphy;
        MiniInkCanvas.PenColor = Colors.White;
        MiniInkCanvas.PenThickness = 5.5;
        MiniInkCanvas.SetPage(new WhiteboardPage());
    }

    private void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
            DragMove();
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Hide();

    private void BtnToggleBg_Click(object sender, RoutedEventArgs e)
    {
        _bgIndex = (_bgIndex + 1) % _boardColors.Length;
        Color bg = _boardColors[_bgIndex];
        BoardSurface.Background = new SolidColorBrush(bg);

        double luma = 0.299 * bg.R + 0.587 * bg.G + 0.114 * bg.B;
        if (luma > 165 && MiniInkCanvas.PenColor == Colors.White)
            MiniInkCanvas.PenColor = Color.FromRgb(17, 24, 39);
        else if (luma < 90 && MiniInkCanvas.PenColor == Color.FromRgb(17, 24, 39))
            MiniInkCanvas.PenColor = Colors.White;
    }

    private void BtnPen_Click(object sender, RoutedEventArgs e)
    {
        MiniInkCanvas.ToolMode = ToolMode.Pen;
        BtnMiniPen.IsChecked = true;
        BtnMiniEraser.IsChecked = false;
    }

    private void BtnEraser_Click(object sender, RoutedEventArgs e)
    {
        MiniInkCanvas.ToolMode = ToolMode.Eraser;
        BtnMiniPen.IsChecked = false;
        BtnMiniEraser.IsChecked = true;
    }

    private void Color_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string hex)
        {
            MiniInkCanvas.PenColor = (Color)ColorConverter.ConvertFromString(hex);
            BtnPen_Click(sender, e);
        }
    }

    private void BtnUndo_Click(object sender, RoutedEventArgs e) => MiniInkCanvas.Undo();
    private void BtnRedo_Click(object sender, RoutedEventArgs e) => MiniInkCanvas.Redo();
    private void BtnClear_Click(object sender, RoutedEventArgs e) => MiniInkCanvas.ClearCurrentPage();
}
