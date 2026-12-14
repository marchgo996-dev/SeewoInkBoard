using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace SeewoInkBoard.Dialogs;

public partial class ToolbarEditorWindow : Window
{
    public static readonly (string Key, string Label)[] EditableTools =
    [
        ("Shape", "图形（几何与函数绘图）"),
        ("Lasso", "套索 / 方形套索"),
        ("Eraser", "橡皮擦"),
        ("Clear", "清屏"),
        ("UndoRedo", "撤销 / 重做"),
        ("Whiteboard", "白板 / 屏幕批注切换"),
        ("Visualizer", "电脑实物展台"),
        ("PhoneCast", "手机扫码无线传屏"),
        ("Stickers", "贴纸库"),
        ("Background", "背景与媒体设置"),
        ("Tools", "课堂工具箱（贴纸/闪卡/板中板等）")
    ];

    private readonly Dictionary<string, CheckBox> _boxes = new();
    public List<string> HiddenToolKeys { get; private set; }

    public ToolbarEditorWindow(IEnumerable<string> currentHidden)
    {
        InitializeComponent();
        Services.TouchNumericDrag.AttachToWindow(this);
        Services.WindowMotionHelper.AttachEntranceAnimation(this);
        var hiddenSet = new HashSet<string>(currentHidden, StringComparer.OrdinalIgnoreCase);
        HiddenToolKeys = hiddenSet.ToList();

        foreach (var (key, label) in EditableTools)
        {
            var cb = new CheckBox
            {
                Content = label,
                IsChecked = !hiddenSet.Contains(key),
                Margin = new Thickness(4, 6, 4, 6),
                FontSize = 13,
                Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush")
            };
            _boxes[key] = cb;
            ToolCheckList.Children.Add(cb);
        }
    }

    private void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        Services.TouchNumericDrag.SafeDragMove(this, e);
    }

    private void BtnReset_Click(object sender, RoutedEventArgs e)
    {
        foreach (var cb in _boxes.Values)
            cb.IsChecked = true;
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void BtnApply_Click(object sender, RoutedEventArgs e)
    {
        HiddenToolKeys = _boxes
            .Where(kv => kv.Value.IsChecked != true)
            .Select(kv => kv.Key)
            .ToList();
        DialogResult = true;
        Close();
    }
}
