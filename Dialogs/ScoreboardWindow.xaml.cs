using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SeewoInkBoard.Services;

namespace SeewoInkBoard.Dialogs;

public partial class ScoreboardWindow : Window
{
    public sealed class ScoreGroupItem
    {
        public string Name { get; set; } = "第一组";
        public int Score { get; set; }
    }

    private static readonly Color[] GroupPalette =
    {
        Color.FromRgb(59, 130, 246),  // Blue
        Color.FromRgb(16, 185, 129),  // Emerald
        Color.FromRgb(245, 158, 11),  // Amber
        Color.FromRgb(236, 72, 153),  // Pink
        Color.FromRgb(139, 92, 246),  // Violet
        Color.FromRgb(6, 182, 212),   // Cyan
        Color.FromRgb(249, 115, 22),  // Orange
        Color.FromRgb(20, 184, 166)   // Teal
    };

    private static readonly string StorePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SeewoInkBoard",
        "scoreboard.json");

    private List<ScoreGroupItem> _groups = new();

    public ScoreboardWindow()
    {
        InitializeComponent();
        TouchNumericDrag.AttachToWindow(this);
        TouchScrollHelper.AttachToTree(GroupsScroll);
        WindowMotionHelper.AttachEntranceAnimation(this);
        LoadGroups();
        RebuildGroupRows();
    }

    protected override void OnClosed(EventArgs e)
    {
        SaveGroups();
        base.OnClosed(e);
    }

    private void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        TouchNumericDrag.SafeDragMove(this, e);
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

    private void LoadGroups()
    {
        try
        {
            if (File.Exists(StorePath))
            {
                string json = File.ReadAllText(StorePath);
                var loaded = JsonSerializer.Deserialize<List<ScoreGroupItem>>(json);
                if (loaded is { Count: >= 2 and <= 8 })
                {
                    _groups = loaded;
                    return;
                }
            }
        }
        catch { }

        _groups = CreateDefaultGroups();
    }

    private static List<ScoreGroupItem> CreateDefaultGroups() => new()
    {
        new ScoreGroupItem { Name = "第 1 组", Score = 0 },
        new ScoreGroupItem { Name = "第 2 组", Score = 0 },
        new ScoreGroupItem { Name = "第 3 组", Score = 0 },
        new ScoreGroupItem { Name = "第 4 组", Score = 0 }
    };

    private void SaveGroups()
    {
        try
        {
            string? dir = Path.GetDirectoryName(StorePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            string json = JsonSerializer.Serialize(_groups, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(StorePath, json);
        }
        catch { }
    }

    private void RebuildGroupRows()
    {
        GroupsPanel.Children.Clear();
        int maxScore = _groups.Count > 0 ? _groups.Max(g => g.Score) : 0;
        int scaleCeiling = Math.Max(maxScore, 10);

        for (int i = 0; i < _groups.Count; i++)
        {
            int idx = i;
            var group = _groups[i];
            Color accent = GroupPalette[i % GroupPalette.Length];
            bool isLeader = maxScore > 0 && group.Score == maxScore;

            var card = new Border
            {
                Margin = new Thickness(0, 0, 0, 8),
                Padding = new Thickness(12, 10, 12, 10),
                CornerRadius = new CornerRadius(14),
                BorderThickness = new Thickness(isLeader ? 1.5 : 1),
                Background = (Brush)TryFindResource("CardBgBrush") ?? Brushes.Transparent,
                BorderBrush = isLeader
                    ? new SolidColorBrush(accent)
                    : ((Brush)TryFindResource("CardBorderBrush") ?? Brushes.Gray)
            };

            var outer = new StackPanel();
            var topGrid = new Grid();
            topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var dot = new Border
            {
                Width = 10,
                Height = 10,
                CornerRadius = new CornerRadius(5),
                Background = new SolidColorBrush(accent),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            };
            Grid.SetColumn(dot, 0);
            topGrid.Children.Add(dot);

            var nameBox = new TextBox
            {
                Text = group.Name,
                FontSize = 13.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)TryFindResource("TextPrimaryBrush") ?? Brushes.White,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                VerticalContentAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0),
                MaxLength = 20
            };
            nameBox.TextChanged += (_, _) =>
            {
                group.Name = string.IsNullOrWhiteSpace(nameBox.Text) ? $"第 {idx + 1} 组" : nameBox.Text.Trim();
                UpdateLeaderBanner();
                SaveGroups();
            };
            Grid.SetColumn(nameBox, 1);
            topGrid.Children.Add(nameBox);

            var scoreText = new TextBlock
            {
                Text = group.Score.ToString(),
                FontFamily = new FontFamily("Consolas, Segoe UI"),
                FontSize = 22,
                FontWeight = FontWeights.Bold,
                Foreground = isLeader ? new SolidColorBrush(accent) : ((Brush)TryFindResource("TextPrimaryBrush") ?? Brushes.White),
                VerticalAlignment = VerticalAlignment.Center,
                MinWidth = 42,
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(4, 0, 8, 0)
            };
            Grid.SetColumn(scoreText, 2);
            topGrid.Children.Add(scoreText);

            Button MakeScoreBtn(string text, int delta, Color? fgOverride = null)
            {
                var btn = new Button
                {
                    Content = text,
                    Style = (Style)TryFindResource("PillButtonStyle"),
                    Padding = new Thickness(9, 4, 9, 4),
                    Margin = new Thickness(2, 0, 2, 0),
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold
                };
                if (fgOverride.HasValue)
                    btn.Foreground = new SolidColorBrush(fgOverride.Value);
                btn.Click += (_, _) => AdjustScore(idx, delta);
                return btn;
            }

            var btnMinus = MakeScoreBtn("-1", -1);
            Grid.SetColumn(btnMinus, 3);
            topGrid.Children.Add(btnMinus);

            var btnPlus1 = MakeScoreBtn("+1", 1, accent);
            Grid.SetColumn(btnPlus1, 4);
            topGrid.Children.Add(btnPlus1);

            var btnPlus5 = MakeScoreBtn("+5", 5, accent);
            Grid.SetColumn(btnPlus5, 5);
            topGrid.Children.Add(btnPlus5);

            var btnRemove = new Button
            {
                Content = "✕",
                Style = (Style)TryFindResource("ToolButtonStyle"),
                Width = 24,
                Height = 24,
                Margin = new Thickness(4, 0, 0, 0),
                FontSize = 10,
                Visibility = _groups.Count > 2 ? Visibility.Visible : Visibility.Collapsed,
                ToolTip = "移除此小组"
            };
            btnRemove.Click += (_, _) =>
            {
                if (_groups.Count <= 2) return;
                _groups.RemoveAt(idx);
                SaveGroups();
                RebuildGroupRows();
            };
            Grid.SetColumn(btnRemove, 6);
            topGrid.Children.Add(btnRemove);

            outer.Children.Add(topGrid);

            var progress = new ProgressBar
            {
                Minimum = 0,
                Maximum = scaleCeiling,
                Value = Math.Max(0, group.Score),
                Height = 5,
                BorderThickness = new Thickness(0),
                Margin = new Thickness(18, 7, 4, 0),
                Foreground = new SolidColorBrush(accent),
                Background = (Brush)TryFindResource("PillBgBrush") ?? Brushes.Transparent
            };
            outer.Children.Add(progress);

            card.Child = outer;
            GroupsPanel.Children.Add(card);
        }

        BtnAddGroup.IsEnabled = _groups.Count < 8;
        GroupCountText.Text = $"共 {_groups.Count} / 8 组";
        UpdateLeaderBanner();
    }

    private void AdjustScore(int idx, int delta)
    {
        if (idx < 0 || idx >= _groups.Count)
            return;

        _groups[idx].Score = Math.Max(0, _groups[idx].Score + delta);
        SaveGroups();
        RebuildGroupRows();
    }

    private void UpdateLeaderBanner()
    {
        if (_groups.Count == 0)
        {
            LeaderBannerText.Text = "当前暂无小组";
            return;
        }

        int max = _groups.Max(g => g.Score);
        if (max <= 0)
        {
            LeaderBannerText.Text = "点击 +1 / +5 为积极发言或答对的小组加分";
            return;
        }

        var leaders = _groups.Where(g => g.Score == max).Select(g => g.Name).ToList();
        LeaderBannerText.Text = leaders.Count == 1
            ? $"🥇 领先：{leaders[0]}（{max} 分）"
            : $"🥇 并列第一：{string.Join("、", leaders)}（{max} 分）";
    }

    private void BtnAddGroup_Click(object sender, RoutedEventArgs e)
    {
        if (_groups.Count >= 8)
            return;

        _groups.Add(new ScoreGroupItem { Name = $"第 {_groups.Count + 1} 组", Score = 0 });
        SaveGroups();
        RebuildGroupRows();
    }

    private void BtnResetScores_Click(object sender, RoutedEventArgs e)
    {
        foreach (var g in _groups)
            g.Score = 0;
        SaveGroups();
        RebuildGroupRows();
    }

    private void BtnRestoreDefaults_Click(object sender, RoutedEventArgs e)
    {
        _groups = CreateDefaultGroups();
        SaveGroups();
        RebuildGroupRows();
    }
}
