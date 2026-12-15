using System;
using System.Collections.Generic;
using System.Linq;

namespace SeewoInkBoard.Ink;

/// <summary>
/// 移植自 ICC-CE（InkCanvasForClass Community Edition）的单触点手掌擦识别与面积平滑追踪器：
/// 5 样本滑动中位值滤波 + 几何平均面积阈值 + 滞回防抖 + 圆形橡皮面积修正。
/// </summary>
internal sealed class PalmEraserContactTracker
{
    private const int HistoryCapacity = 5;
    private const double MinimumContact = 0.5;
    private const double MinimumDimension = 1.0;
    private const double MaximumDimension = 4096.0;
    private readonly double[] _widths = new double[HistoryCapacity];
    private readonly double[] _heights = new double[HistoryCapacity];
    private readonly double[] _sorted = new double[HistoryCapacity];
    private int _count;
    private int _next;
    private double _width;
    private double _height;

    public bool IsPalm { get; private set; }

    public void Reset()
    {
        _count = 0;
        _next = 0;
        _width = 0;
        _height = 0;
        IsPalm = false;
    }

    public bool Update(
        double contactWidth, double contactHeight,
        double thresholdWidth, double sizeFactor, bool ellipse,
        out double width, out double height)
    {
        width = _width;
        height = _height;
        if (!IsValid(contactWidth, contactHeight, thresholdWidth, sizeFactor))
            return IsPalm;

        _widths[_next] = contactWidth;
        _heights[_next] = contactHeight;
        _next = (_next + 1) % HistoryCapacity;
        _count = Math.Min(_count + 1, HistoryCapacity);

        double medianWidth = Median(_widths);
        double medianHeight = Median(_heights);
        if (!IsPalm)
        {
            // 至少连续 2 帧确认（或单帧远超阈值 1.45 倍），避免手指落屏瞬间单帧面积毛刺误触发手掌擦
            bool exceeds = _count >= 2
                ? ExceedsThreshold(medianWidth, medianHeight, thresholdWidth)
                : ExceedsThreshold(medianWidth, medianHeight, thresholdWidth * 1.45);
            if (!exceeds)
                return false;
        }

        GetSize(medianWidth, medianHeight, sizeFactor, ellipse, out width, out height);
        if (IsPalm)
        {
            // 手掌擦进入后只增不减，并忽略微小正向抖动，防止橡皮大小反复忽大忽小
            if (width <= _width + Math.Max(1.0, _width * 0.03))
                width = _width;
            if (height <= _height + Math.Max(1.0, _height * 0.03))
                height = _height;
        }

        _width = width;
        _height = height;
        IsPalm = true;
        return true;
    }

    private double Median(double[] values)
    {
        Array.Copy(values, _sorted, _count);
        Array.Sort(_sorted, 0, _count);
        int middle = _count / 2;
        return _count % 2 == 0
            ? _sorted[middle - 1] + (_sorted[middle] - _sorted[middle - 1]) / 2.0
            : _sorted[middle];
    }

    private static bool IsValid(double width, double height, double threshold, double factor)
        => double.IsFinite(width) && width >= MinimumContact
        && double.IsFinite(height) && height >= MinimumContact
        && double.IsFinite(threshold) && threshold > 0
        && double.IsFinite(factor) && factor > 0;

    private static bool ExceedsThreshold(double width, double height, double threshold)
        => Math.Sqrt(width) * Math.Sqrt(height) > threshold;

    private static void GetSize(
        double contactWidth, double contactHeight, double sizeFactor, bool ellipse,
        out double width, out double height)
    {
        double largest = Math.Max(contactWidth, contactHeight);
        double ratio = Math.Min(contactWidth, contactHeight) / largest;
        double scaled = largest * sizeFactor;
        if (ellipse)
            scaled *= Math.Sqrt(4.0 / Math.PI);

        double minimumLargest = Math.Min(MaximumDimension, MinimumDimension / ratio);
        double boundedLargest = Math.Clamp(scaled, minimumLargest, MaximumDimension);
        double boundedSmallest = Math.Clamp(boundedLargest * ratio, MinimumDimension, MaximumDimension);
        width = contactWidth >= contactHeight ? boundedLargest : boundedSmallest;
        height = contactWidth >= contactHeight ? boundedSmallest : boundedLargest;
    }
}

/// <summary>
/// 移植自 ICC-CE 的多点聚合手掌擦追踪器：
/// 专门适配部分希沃红外框将手掌/握拳识别为 3~5 个聚集小触点而非单一大矩形时的手掌判定。
/// </summary>
internal sealed class PalmContactGroupTracker
{
    private sealed class Contact
    {
        public long Down;
        public double X;
        public double Y;
        public bool Decided;
        public bool Palm;
        public readonly Queue<(double X, double Y)> History = new();
    }

    private readonly Dictionary<long, Contact> _contacts = new();
    public int MinimumContacts { get; set; } = 3;
    public int WindowMilliseconds { get; set; } = 180;
    public double Width { get; set; } = 155.0;
    public double Height { get; set; } = 155.0;
    public double Tolerance { get; set; } = 1.0;

    public int Count => _contacts.Count;
    public bool IsPalm(long id) => _contacts.TryGetValue(id, out var contact) && contact.Palm;
    public bool HasAnyPalm => _contacts.Values.Any(c => c.Palm);
    public IEnumerable<long> AllIds => _contacts.Keys;

    public void Down(long id, double x, double y, long milliseconds)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y) || _contacts.ContainsKey(id)) return;
        _contacts[id] = new Contact { Down = milliseconds };
        Move(id, x, y);
    }

    public void Move(long id, double x, double y)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y) || !_contacts.TryGetValue(id, out var contact)) return;
        contact.X = x;
        contact.Y = y;
        if (contact.History.Count == 5) contact.History.Dequeue();
        contact.History.Enqueue((x, y));
    }

    public void Up(long id) => _contacts.Remove(id);
    public void Reset() => _contacts.Clear();

    public void Evaluate(long milliseconds)
    {
        if (!double.IsFinite(Width) || !double.IsFinite(Height) || Width <= 0 || Height <= 0
            || !double.IsFinite(Tolerance) || Tolerance <= 0) return;

        int window = Math.Clamp(WindowMilliseconds, 0, 2000);
        int minimum = Math.Clamp(MinimumContacts, 2, 5);
        foreach (var anchor in _contacts.Values.OrderBy(c => c.Down))
        {
            if (anchor.Decided || milliseconds - anchor.Down < window) continue;
            var group = _contacts.Values
                .Where(c => !c.Decided && Math.Abs(c.Down - anchor.Down) <= window)
                .ToArray();
            if (group.Length < minimum) continue;

            double minX = double.MaxValue, minY = double.MaxValue;
            double maxX = double.MinValue, maxY = double.MinValue;
            foreach (var contact in group)
            {
                foreach (var point in contact.History)
                {
                    minX = Math.Min(minX, point.X); maxX = Math.Max(maxX, point.X);
                    minY = Math.Min(minY, point.Y); maxY = Math.Max(maxY, point.Y);
                }
            }

            bool palm = maxX - minX <= Width * Tolerance && maxY - minY <= Height * Tolerance;
            foreach (var contact in group)
            {
                contact.Decided = true;
                contact.Palm = palm;
            }
        }
    }

    public bool TryGetCenter(out double x, out double y)
    {
        x = y = 0;
        int count = 0;
        foreach (var contact in _contacts.Values)
        {
            if (!contact.Palm) continue;
            x += contact.X;
            y += contact.Y;
            count++;
        }
        if (count == 0) return false;
        x /= count;
        y /= count;
        return true;
    }
}
