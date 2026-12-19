using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace SeewoInkBoard.Dialogs;

/// <summary>
/// FlipFlow 风格的真实分体翻牌数字单元：
/// 上半页在前景中绕中缝向下翻折露出新数字上半部，翻到中线后翻片背面（新数字下半部）继续向下展开覆盖旧下半部。
/// 静止时上/下两片合成完整数字，翻转过程严格分为折下 + 展开两相。
/// </summary>
public sealed class FlipDigitTile : Grid
{
    public const double TileWidth = 128;
    public const double TileHeight = 184;

    private static readonly Brush DigitBrush = Freeze(new SolidColorBrush(Color.FromRgb(244, 243, 238)));
    private static readonly Brush TopLeafBrush = Freeze(new LinearGradientBrush(
        new GradientStopCollection { new GradientStop(Color.FromRgb(54, 57, 64), 0.0), new GradientStop(Color.FromRgb(32, 34, 39), 1.0) }, 90));
    private static readonly Brush BottomLeafBrush = Freeze(new LinearGradientBrush(
        new GradientStopCollection { new GradientStop(Color.FromRgb(18, 19, 23), 0.0), new GradientStop(Color.FromRgb(10, 11, 14), 1.0) }, 90));

    private readonly TextBlock _topStaticText;
    private readonly TextBlock _bottomStaticText;
    private readonly Border _leaf;
    private readonly TextBlock _leafText;
    private readonly ScaleTransform _leafScale = new(1, 1);
    private readonly RectangleGeometry _topClip = FreezeGeo(new RectangleGeometry(new Rect(0, 0, TileWidth, TileHeight * 0.5)));
    private readonly RectangleGeometry _bottomClip = FreezeGeo(new RectangleGeometry(new Rect(0, TileHeight * 0.5, TileWidth, TileHeight * 0.5)));

    private char _displayed = '?';
    private char _target = '?';
    private int _version;
    private bool _animating;

    public FlipDigitTile()
    {
        Width = TileWidth;
        Height = TileHeight;
        Margin = new Thickness(5, 0, 5, 0);

        var face = new Border
        {
            CornerRadius = new CornerRadius(20),
            BorderBrush = new SolidColorBrush(Color.FromRgb(62, 65, 73)),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Effect = new DropShadowEffect { Color = Colors.Black, BlurRadius = 26, ShadowDepth = 9, Opacity = 0.5, RenderingBias = RenderingBias.Performance }
        };
        face.Background = Freeze(new LinearGradientBrush(
            new GradientStopCollection
            {
                new GradientStop(Color.FromRgb(55, 58, 66), 0.0),
                new GradientStop(Color.FromRgb(33, 35, 41), 0.49),
                new GradientStop(Color.FromRgb(19, 21, 25), 0.51),
                new GradientStop(Color.FromRgb(12, 13, 17), 1.0)
            }, 90));

        // The outer Border carries rounded corners/shadow; this Grid fills it and clips children.
        var content = new Grid { ClipToBounds = true };
        face.Child = content;

        _topStaticText = CreateDigitText();
        _bottomStaticText = CreateDigitText();
        _leafText = CreateDigitText();

        var topLayer = new Grid { ClipToBounds = true };
        topLayer.Children.Add(_topStaticText);
        topLayer.Clip = _topClip;
        var bottomLayer = new Grid { ClipToBounds = true };
        bottomLayer.Children.Add(_bottomStaticText);
        bottomLayer.Clip = _bottomClip;
        content.Children.Add(topLayer);
        content.Children.Add(bottomLayer);

        // Center hinge: dark seam + fine upper bevel highlight.
        content.Children.Add(new Rectangle
        {
            Height = 2.0,
            VerticalAlignment = VerticalAlignment.Center,
            Fill = new SolidColorBrush(Color.FromRgb(4, 5, 7)),
            Opacity = 0.96,
            IsHitTestVisible = false
        });
        content.Children.Add(new Rectangle
        {
            Height = 1.0,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, -3, 0, 0),
            Fill = new SolidColorBrush(Color.FromArgb(46, 255, 255, 255)),
            IsHitTestVisible = false
        });

        _leaf = new Border
        {
            CornerRadius = new CornerRadius(20),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = _leafScale,
            Background = TopLeafBrush,
            BorderBrush = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255)),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = _leafText
        };
        content.Children.Add(_leaf);

        Children.Add(face);
        Loaded += (_, _) => { if (_displayed == '?') SnapTo('0'); };
    }

    private static T Freeze<T>(T f) where T : Freezable
    {
        f.Freeze();
        return f;
    }

    private static RectangleGeometry FreezeGeo(RectangleGeometry g)
    {
        g.Freeze();
        return g;
    }

    private static TextBlock CreateDigitText()
    {
        return new TextBlock
        {
            Text = "0",
            FontFamily = new FontFamily("Bahnschrift, Segoe UI"),
            FontSize = 124,
            FontWeight = FontWeights.Bold,
            Foreground = DigitBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            Margin = new Thickness(0, -8, 0, 0),
            IsHitTestVisible = false
        };
    }

    private void SnapTo(char digit)
    {
        _version++;
        _animating = false;
        _displayed = digit;
        _target = digit;
        _leaf.BeginAnimation(OpacityProperty, null);
        _leafScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        _leafScale.ScaleY = 1.0;
        _leaf.Visibility = Visibility.Collapsed;
        string s = digit.ToString();
        _topStaticText.Text = s;
        _bottomStaticText.Text = s;
        _leafText.Text = s;
    }

    /// <summary>把当前翻牌翻到新数字；同一时间仅运行一次两相折页动画，新目标会先落定上一目标。</summary>
    public async Task SetDigitAsync(char next, CancellationToken token)
    {
        if (_displayed == '?')
            SnapTo(next);
        if (_target == next)
            return;
        if (_animating)
            SnapTo(_target);

        char old = _displayed;
        _target = next;
        int version = ++_version;
        _animating = true;

        // 第一相：新数字上半部已藏在旧上翻片下方；底部仍是旧数字下半部。
        _topStaticText.Text = next.ToString();
        _bottomStaticText.Text = old.ToString();
        _leafText.Text = old.ToString();
        _leaf.Background = TopLeafBrush;
        _leaf.BorderThickness = new Thickness(0, 1, 0, 0);
        _leaf.Clip = _topClip;
        _leaf.Visibility = Visibility.Visible;
        _leaf.BeginAnimation(OpacityProperty, null);
        _leafScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        _leafScale.ScaleY = 1.0;

        try
        {
            var foldDown = new DoubleAnimation(1.0, 0.0, TimeSpan.FromMilliseconds(155))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn },
                FillBehavior = FillBehavior.HoldEnd
            };
            _leafScale.BeginAnimation(ScaleTransform.ScaleYProperty, foldDown);

            await Task.Delay(155, token).ConfigureAwait(false);
            if (token.IsCancellationRequested)
                return;

            await Dispatcher.InvokeAsync(() =>
            {
                if (version != _version || !_animating)
                    return;
                // 第二相：翻片翻到背面，显示新数字下半部并从折缝向下展开。
                _leafText.Text = next.ToString();
                _leaf.Background = BottomLeafBrush;
                _leaf.BorderThickness = new Thickness(0, 0, 0, 1);
                _leaf.Clip = _bottomClip;
                _leafScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                _leafScale.ScaleY = 0.0;
                var unfold = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(215))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                    FillBehavior = FillBehavior.HoldEnd
                };
                _leafScale.BeginAnimation(ScaleTransform.ScaleYProperty, unfold);
            }, DispatcherPriority.Render, token);

            await Task.Delay(225, token).ConfigureAwait(false);
            if (token.IsCancellationRequested)
                return;

            await Dispatcher.InvokeAsync(() =>
            {
                if (version != _version || !_animating)
                    return;
                _animating = false;
                _displayed = next;
                _topStaticText.Text = next.ToString();
                _bottomStaticText.Text = next.ToString();
                _leaf.Visibility = Visibility.Collapsed;
                _leaf.BeginAnimation(OpacityProperty, null);
                _leafScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                _leafScale.ScaleY = 1.0;
            }, DispatcherPriority.Render, token);
        }
        catch (OperationCanceledException)
        {
        }
    }
}
