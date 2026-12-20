using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace SeewoInkBoard.Ink;

public readonly record struct MathFormulaMetrics(double Width, double Height, double Baseline);

/// <summary>
/// 零依赖矢量数学公式引擎：
/// - 支持 LaTeX 与常规数学表达式双语法：\frac{a}{b}、a/b、\sqrt{x}、\sqrt[n]{x}、sqrt(x)、cbrt(x)、nroot(x,n)、
///   上下标（^ / _）、log(b,x) / \log_{b}(x)、绝对值 |x| / abs(x)、自适应高度括号、π/φ/τ/∞/±/≤/≥/≠ 等符号；
/// - 统一输出测量 (Measure)、WPF DrawingContext 绘制 (Draw) 与冻结矢量几何 (BuildGeometry)，
///   使屏幕渲染、矢量橡皮擦除、PDF 矢量导出与函数绘图实时预览 100% 一致。
/// </summary>
public static class MathFormulaEngine
{
    private const int MaxCacheEntries = 256;
    private static readonly object CacheLock = new();
    private static readonly Dictionary<string, FormulaNode> AstCache = new(StringComparer.Ordinal);

    private static readonly Typeface UprightTypeface = new(
        new FontFamily("Times New Roman, Cambria Math, Georgia"),
        FontStyles.Normal,
        FontWeights.SemiBold,
        FontStretches.Normal);

    private static readonly Typeface ItalicTypeface = new(
        new FontFamily("Times New Roman, Cambria Math, Georgia"),
        FontStyles.Italic,
        FontWeights.SemiBold,
        FontStretches.Normal);

    private static readonly HashSet<string> KnownFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "sin", "cos", "tan", "cot", "sec", "csc",
        "asin", "acos", "atan", "acot", "asec", "acsc",
        "arcsin", "arccos", "arctan", "arccot",
        "sinh", "cosh", "tanh", "coth", "sech", "csch",
        "asinh", "acosh", "atanh", "acoth",
        "ln", "lg", "log", "exp", "mod", "floor", "ceil",
        "round", "trunc", "sgn", "sign", "min", "max",
        "gamma", "frac", "clamp", "sinc", "step", "gcd", "lcm"
    };

    private static readonly Dictionary<string, string> LatexSymbols = new(StringComparer.Ordinal)
    {
        ["pi"] = "π",
        ["phi"] = "φ",
        ["tau"] = "τ",
        ["theta"] = "θ",
        ["alpha"] = "α",
        ["beta"] = "β",
        ["gamma"] = "γ",
        ["Gamma"] = "Γ",
        ["delta"] = "δ",
        ["Delta"] = "Δ",
        ["lambda"] = "λ",
        ["omega"] = "ω",
        ["infty"] = "∞",
        ["pm"] = "±",
        ["mp"] = "∓",
        ["cdot"] = "·",
        ["times"] = "×",
        ["div"] = "÷",
        ["le"] = "≤",
        ["leq"] = "≤",
        ["ge"] = "≥",
        ["geq"] = "≥",
        ["ne"] = "≠",
        ["neq"] = "≠",
        ["approx"] = "≈",
        ["to"] = "→",
        ["deg"] = "°"
    };

    // ---------------------------------------------------------------------
    // Public API
    // ---------------------------------------------------------------------

    public static MathFormulaMetrics Measure(string expr, double fontSize)
    {
        double fs = Math.Clamp(fontSize, 6.0, 128.0);
        var ast = GetOrParse(expr);
        var box = MeasureNode(ast, fs);
        return new MathFormulaMetrics(box.Width, box.Height, box.Baseline);
    }

    public static void Draw(DrawingContext dc, string expr, Point topLeft, Brush brush, double fontSize)
    {
        if (string.IsNullOrEmpty(expr))
            return;
        double fs = Math.Clamp(fontSize, 6.0, 128.0);
        var ast = GetOrParse(expr);
        var box = MeasureNode(ast, fs);
        RenderBoxToContext(dc, box, topLeft.X, topLeft.Y, brush);
    }

    public static Geometry BuildGeometry(string expr, Point topLeft, double fontSize)
    {
        if (string.IsNullOrEmpty(expr))
            return Geometry.Empty;
        double fs = Math.Clamp(fontSize, 6.0, 128.0);
        var ast = GetOrParse(expr);
        var box = MeasureNode(ast, fs);
        var group = new GeometryGroup { FillRule = FillRule.Nonzero };
        RenderBoxToGeometry(group, box, topLeft.X, topLeft.Y);
        if (group.Children.Count == 0)
            return Geometry.Empty;
        group.Freeze();
        return group;
    }

    // ---------------------------------------------------------------------
    // AST Nodes
    // ---------------------------------------------------------------------

    private abstract class FormulaNode;

    private sealed class TextNode(string text, bool isItalic) : FormulaNode
    {
        public string Text { get; } = text;
        public bool IsItalic { get; } = isItalic;
    }

    private sealed class PlaceholderNode : FormulaNode
    {
        public static readonly PlaceholderNode Instance = new();
    }

    private sealed class RowNode(List<FormulaNode> items) : FormulaNode
    {
        public List<FormulaNode> Items { get; } = items;
    }

    private sealed class FractionNode(FormulaNode numerator, FormulaNode denominator) : FormulaNode
    {
        public FormulaNode Numerator { get; } = numerator;
        public FormulaNode Denominator { get; } = denominator;
    }

    private sealed class RadicalNode(FormulaNode radicand, FormulaNode? index) : FormulaNode
    {
        public FormulaNode Radicand { get; } = radicand;
        public FormulaNode? Index { get; } = index;
    }

    private sealed class ScriptNode(FormulaNode @base, FormulaNode? sub, FormulaNode? sup) : FormulaNode
    {
        public FormulaNode Base { get; } = @base;
        public FormulaNode? Sub { get; } = sub;
        public FormulaNode? Sup { get; } = sup;
    }

    private sealed class FenceNode(string open, string close, FormulaNode inner) : FormulaNode
    {
        public string Open { get; } = open;
        public string Close { get; } = close;
        public FormulaNode Inner { get; } = inner;
    }

    // ---------------------------------------------------------------------
    // Layout Boxes
    // ---------------------------------------------------------------------

    private abstract class LayoutBox
    {
        public double Width { get; set; }
        public double Height { get; set; }
        public double Baseline { get; set; }
    }

    private sealed class TextBox : LayoutBox
    {
        public required FormattedText Formatted { get; init; }
        public double DrawX { get; init; }
        public double DrawY { get; init; }
    }

    private sealed class PlaceholderBox : LayoutBox
    {
        public double PadX { get; init; }
        public double BoxW { get; init; }
        public double BoxH { get; init; }
        public double StrokeThickness { get; init; }
    }

    private sealed class RowBox : LayoutBox
    {
        public required List<(LayoutBox Box, double X, double Y)> Children { get; init; }
    }

    private sealed class FractionBox : LayoutBox
    {
        public required LayoutBox Numerator { get; init; }
        public required LayoutBox Denominator { get; init; }
        public double NumX { get; init; }
        public double NumY { get; init; }
        public double DenX { get; init; }
        public double DenY { get; init; }
        public double BarX { get; init; }
        public double BarY { get; init; }
        public double BarW { get; init; }
        public double BarH { get; init; }
    }

    private sealed class RadicalBox : LayoutBox
    {
        public required LayoutBox Radicand { get; init; }
        public LayoutBox? Index { get; init; }
        public double IndexX { get; init; }
        public double IndexY { get; init; }
        public double RadX { get; init; }
        public double RadY { get; init; }
        public Point P0 { get; init; }
        public Point P1 { get; init; }
        public Point P2 { get; init; }
        public Point P3 { get; init; }
        public double StrokeThickness { get; init; }
        public double BarY { get; init; }
        public double BarX0 { get; init; }
        public double BarX1 { get; init; }
    }

    private sealed class ScriptBox : LayoutBox
    {
        public required LayoutBox Base { get; init; }
        public LayoutBox? Sub { get; init; }
        public LayoutBox? Sup { get; init; }
        public double BaseX { get; init; }
        public double BaseY { get; init; }
        public double SubX { get; init; }
        public double SubY { get; init; }
        public double SupX { get; init; }
        public double SupY { get; init; }
    }

    private sealed class FenceBox : LayoutBox
    {
        public required string Open { get; init; }
        public required string Close { get; init; }
        public required LayoutBox Inner { get; init; }
        public double InnerX { get; init; }
        public double InnerY { get; init; }
        public double FenceW { get; init; }
        public double StrokeThickness { get; init; }
    }

    // ---------------------------------------------------------------------
    // AST Cache & Parser
    // ---------------------------------------------------------------------

    private static FormulaNode GetOrParse(string input)
    {
        string key = input ?? string.Empty;
        lock (CacheLock)
        {
            if (AstCache.TryGetValue(key, out var cached))
                return cached;
        }

        FormulaNode parsed;
        try
        {
            var parser = new Parser(key);
            parsed = parser.ParseRoot();
        }
        catch
        {
            parsed = new TextNode(key, isItalic: false);
        }

        lock (CacheLock)
        {
            if (AstCache.Count >= MaxCacheEntries)
                AstCache.Clear();
            AstCache[key] = parsed;
        }
        return parsed;
    }

    private sealed class Parser(string raw)
    {
        private readonly string _s = raw.Trim();
        private int _pos;

        public FormulaNode ParseRoot()
        {
            if (string.IsNullOrEmpty(_s))
                return PlaceholderNode.Instance;
            return ParseRow(stopChar: '\0', stopOnComma: false);
        }

        private FormulaNode ParseRow(char stopChar, bool stopOnComma)
        {
            var items = new List<FormulaNode>();
            while (_pos < _s.Length)
            {
                SkipSpaces();
                if (_pos >= _s.Length)
                    break;
                char c = _s[_pos];
                if (stopChar != '\0' && c == stopChar)
                {
                    _pos++;
                    break;
                }
                if (stopOnComma && c == ',')
                    break;

                // 中缀分数 a/b：仅把最近的一个原子项（而非前面的 + - = 符号）作为分子
                if (c == '/')
                {
                    _pos++;
                    FormulaNode num = items.Count > 0 && IsFractionLeftAtom(items[^1])
                        ? PopLast(items)
                        : PlaceholderNode.Instance;
                    FormulaNode den = ParseAtomOrScript(stopOnSlash: true);
                    items.Add(new FractionNode(num, den));
                    continue;
                }

                // 处理 ^ 和 _ 上下标挂载到上一个节点
                if (c == '^' || c == '_')
                {
                    FormulaNode baseNode = items.Count > 0 ? PopLast(items) : PlaceholderNode.Instance;
                    FormulaNode? sub = null;
                    FormulaNode? sup = null;
                    while (_pos < _s.Length && (_s[_pos] == '^' || _s[_pos] == '_'))
                    {
                        char op = _s[_pos++];
                        var arg = ParseScriptArg();
                        if (op == '^') sup = arg;
                        else sub = arg;
                    }
                    items.Add(new ScriptNode(baseNode, sub, sup));
                    continue;
                }

                var node = ParseAtom();
                // 紧随原子后的 ^ / _
                FormulaNode? postSub = null;
                FormulaNode? postSup = null;
                while (_pos < _s.Length && (_s[_pos] == '^' || _s[_pos] == '_'))
                {
                    char op = _s[_pos++];
                    var arg = ParseScriptArg();
                    if (op == '^') postSup = arg;
                    else postSub = arg;
                }
                if (postSub != null || postSup != null)
                {
                    // log_{b}(x) 保持清晰排版：底数为下标
                    node = new ScriptNode(node, postSub, postSup);
                }

                items.Add(node);
            }

            if (items.Count == 0)
                return new TextNode(string.Empty, isItalic: false);
            if (items.Count == 1)
                return items[0];
            return new RowNode(items);
        }

        private FormulaNode ParseAtomOrScript(bool stopOnSlash)
        {
            SkipSpaces();
            if (_pos >= _s.Length)
                return PlaceholderNode.Instance;
            char c = _s[_pos];
            if (c == '+' || c == '-' || c == '=' || c == ',' || c == ')' || c == '}' || c == ']' || (stopOnSlash && c == '/'))
                return PlaceholderNode.Instance;

            var node = ParseAtom();
            FormulaNode? sub = null;
            FormulaNode? sup = null;
            while (_pos < _s.Length && (_s[_pos] == '^' || _s[_pos] == '_'))
            {
                char op = _s[_pos++];
                var arg = ParseScriptArg();
                if (op == '^') sup = arg;
                else sub = arg;
            }
            if (sub != null || sup != null)
                node = new ScriptNode(node, sub, sup);
            return node;
        }

        private FormulaNode ParseScriptArg()
        {
            SkipSpaces();
            if (_pos >= _s.Length)
                return PlaceholderNode.Instance;
            if (_s[_pos] == '{')
            {
                _pos++;
                var inner = ParseRow('}', stopOnComma: false);
                return IsEmptyNode(inner) ? PlaceholderNode.Instance : inner;
            }
            if (_s[_pos] == '(')
            {
                _pos++;
                var inner = ParseRow(')', stopOnComma: false);
                return IsEmptyNode(inner) ? PlaceholderNode.Instance : inner;
            }
            return ParseAtom();
        }

        private FormulaNode ParseAtom()
        {
            SkipSpaces();
            if (_pos >= _s.Length)
                return PlaceholderNode.Instance;

            char c = _s[_pos];

            // LaTeX 命令
            if (c == '\\')
                return ParseLatexCommand();

            // 花括号分组（不显示括号）
            if (c == '{')
            {
                _pos++;
                var inner = ParseRow('}', stopOnComma: false);
                return IsEmptyNode(inner) ? PlaceholderNode.Instance : inner;
            }

            // 圆括号
            if (c == '(')
            {
                _pos++;
                var inner = ParseRow(')', stopOnComma: false);
                return new FenceNode("(", ")", inner);
            }

            // 绝对值竖线 |...|
            if (c == '|')
            {
                _pos++;
                var inner = ParseRow('|', stopOnComma: false);
                return new FenceNode("|", "|", inner);
            }

            // 根号符号 √
            if (c == '√')
            {
                _pos++;
                SkipSpaces();
                if (_pos < _s.Length && _s[_pos] == '(')
                {
                    _pos++;
                    var inner = ParseRow(')', stopOnComma: false);
                    return new RadicalNode(IsEmptyNode(inner) ? PlaceholderNode.Instance : inner, null);
                }
                if (_pos < _s.Length && _s[_pos] == '{')
                {
                    _pos++;
                    var inner = ParseRow('}', stopOnComma: false);
                    return new RadicalNode(IsEmptyNode(inner) ? PlaceholderNode.Instance : inner, null);
                }
                return new RadicalNode(ParseAtom(), null);
            }

            // 立方根符号 ∛
            if (c == '∛')
            {
                _pos++;
                var arg = ParseScriptArg();
                return new RadicalNode(arg, new TextNode("3", isItalic: false));
            }

            // 数字（含小数点）
            if (char.IsDigit(c) || c == '.')
            {
                int start = _pos;
                while (_pos < _s.Length && (char.IsDigit(_s[_pos]) || _s[_pos] == '.'))
                    _pos++;
                return new TextNode(_s[start.._pos], isItalic: false);
            }

            // 字母标识符 / 函数名
            if (char.IsLetter(c))
            {
                int start = _pos;
                while (_pos < _s.Length && char.IsLetter(_s[_pos]))
                    _pos++;
                string ident = _s[start.._pos];
                string lower = ident.ToLowerInvariant();

                // 函数样式结构
                if (lower == "sqrt")
                {
                    SkipSpaces();
                    if (_pos < _s.Length && _s[_pos] == '(')
                    {
                        _pos++;
                        var inner = ParseRow(')', stopOnComma: false);
                        return new RadicalNode(IsEmptyNode(inner) ? PlaceholderNode.Instance : inner, null);
                    }
                    return new TextNode("√", isItalic: false);
                }

                if (lower == "cbrt")
                {
                    SkipSpaces();
                    if (_pos < _s.Length && _s[_pos] == '(')
                    {
                        _pos++;
                        var inner = ParseRow(')', stopOnComma: false);
                        return new RadicalNode(IsEmptyNode(inner) ? PlaceholderNode.Instance : inner, new TextNode("3", isItalic: false));
                    }
                }

                if (lower is "nroot" or "root")
                {
                    SkipSpaces();
                    if (_pos < _s.Length && _s[_pos] == '(')
                    {
                        _pos++;
                        var radicand = ParseRow(')', stopOnComma: true);
                        FormulaNode? index = null;
                        if (_pos < _s.Length && _s[_pos] == ',')
                        {
                            _pos++;
                            index = ParseRow(')', stopOnComma: false);
                        }
                        return new RadicalNode(
                            IsEmptyNode(radicand) ? PlaceholderNode.Instance : radicand,
                            index == null || IsEmptyNode(index) ? PlaceholderNode.Instance : index);
                    }
                }

                if (lower == "abs")
                {
                    SkipSpaces();
                    if (_pos < _s.Length && _s[_pos] == '(')
                    {
                        _pos++;
                        var inner = ParseRow(')', stopOnComma: false);
                        return new FenceNode("|", "|", IsEmptyNode(inner) ? PlaceholderNode.Instance : inner);
                    }
                }

                if (lower == "log")
                {
                    SkipSpaces();
                    if (_pos < _s.Length && _s[_pos] == '(')
                    {
                        int save = _pos;
                        _pos++;
                        var first = ParseRow(')', stopOnComma: true);
                        if (_pos < _s.Length && _s[_pos] == ',')
                        {
                            _pos++;
                            var second = ParseRow(')', stopOnComma: false);
                            var logBase = new ScriptNode(
                                new TextNode("log", isItalic: false),
                                IsEmptyNode(first) ? PlaceholderNode.Instance : first,
                                null);
                            return new RowNode([logBase, new FenceNode("(", ")", IsEmptyNode(second) ? PlaceholderNode.Instance : second)]);
                        }
                        _pos = save;
                    }
                    else if (_pos < _s.Length && _s[_pos] == '_')
                    {
                        _pos++;
                        var b = ParseScriptArg();
                        return new ScriptNode(new TextNode("log", isItalic: false), b, null);
                    }
                }

                if (lower == "pi") return new TextNode("π", isItalic: false);
                if (lower == "phi") return new TextNode("φ", isItalic: false);
                if (lower == "tau") return new TextNode("τ", isItalic: false);
                if (lower == "inf") return new TextNode("∞", isItalic: false);

                if (KnownFunctions.Contains(lower))
                    return new TextNode(ident, isItalic: false);

                // 系数紧邻未知数：如 2sqrt(2) 解析到 sqrt 前已切开；如 ab 逐个斜体渲染
                return new TextNode(ident, isItalic: true);
            }

            // 运算符与符号美化
            _pos++;
            if (c == '-' || c == '−')
                return new TextNode("−", isItalic: false);
            if (c == '*')
                return new TextNode("·", isItalic: false);
            if (c == '<' && _pos < _s.Length && _s[_pos] == '=')
            {
                _pos++;
                return new TextNode("≤", isItalic: false);
            }
            if (c == '>' && _pos < _s.Length && _s[_pos] == '=')
            {
                _pos++;
                return new TextNode("≥", isItalic: false);
            }
            if (c == '!' && _pos < _s.Length && _s[_pos] == '=')
            {
                _pos++;
                return new TextNode("≠", isItalic: false);
            }
            if (c is '+' or '=' or ',' or ';' or ':' or '?' or '!' or '%' or '[' or ']' or '°' or 'π' or 'φ' or 'τ' or '∞' or '±' or '×' or '÷' or '·')
                return new TextNode(c.ToString(), isItalic: false);

            return new TextNode(c.ToString(), isItalic: false);
        }

        private FormulaNode ParseLatexCommand()
        {
            _pos++; // skip '\'
            if (_pos >= _s.Length)
                return new TextNode("\\", isItalic: false);

            // 非字母转义符号（如 \{、\}）
            if (!char.IsLetter(_s[_pos]))
            {
                char ch = _s[_pos++];
                return new TextNode(ch.ToString(), isItalic: false);
            }

            int start = _pos;
            while (_pos < _s.Length && char.IsLetter(_s[_pos]))
                _pos++;
            string cmd = _s[start.._pos];

            if (cmd is "frac" or "dfrac" or "tfrac")
            {
                var num = ParseBraceOrAtom();
                var den = ParseBraceOrAtom();
                return new FractionNode(num, den);
            }

            if (cmd == "sqrt")
            {
                FormulaNode? index = null;
                SkipSpaces();
                if (_pos < _s.Length && _s[_pos] == '[')
                {
                    _pos++;
                    var idx = ParseRow(']', stopOnComma: false);
                    index = IsEmptyNode(idx) ? PlaceholderNode.Instance : idx;
                }
                var rad = ParseBraceOrAtom();
                return new RadicalNode(rad, index);
            }

            if (cmd is "left" or "right")
            {
                SkipSpaces();
                if (_pos < _s.Length)
                {
                    char delim = _s[_pos++];
                    if (delim == '.')
                        return new TextNode(string.Empty, isItalic: false);
                    return new TextNode(delim.ToString(), isItalic: false);
                }
                return new TextNode(string.Empty, isItalic: false);
            }

            if (LatexSymbols.TryGetValue(cmd, out string? sym))
                return new TextNode(sym, isItalic: false);

            if (KnownFunctions.Contains(cmd))
                return new TextNode(cmd, isItalic: false);

            return new TextNode(cmd, isItalic: true);
        }

        private FormulaNode ParseBraceOrAtom()
        {
            SkipSpaces();
            if (_pos >= _s.Length)
                return PlaceholderNode.Instance;
            if (_s[_pos] == '{')
            {
                _pos++;
                var inner = ParseRow('}', stopOnComma: false);
                return IsEmptyNode(inner) ? PlaceholderNode.Instance : inner;
            }
            return ParseAtom();
        }

        private void SkipSpaces()
        {
            while (_pos < _s.Length && char.IsWhiteSpace(_s[_pos]))
                _pos++;
        }

        private static bool IsEmptyNode(FormulaNode node) =>
            node is TextNode t && string.IsNullOrEmpty(t.Text);

        private static bool IsFractionLeftAtom(FormulaNode node)
        {
            if (node is TextNode t)
                return t.Text is not ("+" or "−" or "=" or "·" or "×" or "÷" or "," or ";" or "(" or "[" or "≤" or "≥" or "≠" or "≈" or "±");
            return true;
        }

        private static FormulaNode PopLast(List<FormulaNode> items)
        {
            var last = items[^1];
            items.RemoveAt(items.Count - 1);
            return last;
        }
    }

    // ---------------------------------------------------------------------
    // Layout Measurement
    // ---------------------------------------------------------------------

    private static LayoutBox MeasureNode(FormulaNode node, double fontSize)
    {
        return node switch
        {
            TextNode t => MeasureText(t, fontSize),
            PlaceholderNode => MeasurePlaceholder(fontSize),
            RowNode r => MeasureRow(r, fontSize),
            FractionNode f => MeasureFraction(f, fontSize),
            RadicalNode rad => MeasureRadical(rad, fontSize),
            ScriptNode sc => MeasureScript(sc, fontSize),
            FenceNode fn => MeasureFence(fn, fontSize),
            _ => MeasurePlaceholder(fontSize)
        };
    }

    private static FormattedText MakeFormattedText(string text, double fontSize, bool isItalic, Brush? brush = null)
    {
        return new FormattedText(
            text,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            isItalic ? ItalicTypeface : UprightTypeface,
            fontSize,
            brush ?? Brushes.Black,
            1.0);
    }

    private static TextBox MeasureText(TextNode node, double fontSize)
    {
        if (string.IsNullOrEmpty(node.Text))
        {
            var empty = MakeFormattedText("", fontSize, false);
            return new TextBox { Formatted = empty, Width = 0, Height = fontSize * 1.1, Baseline = fontSize * 0.78 };
        }

        // 运算符两侧保留微弱排版间距
        string display = node.Text;
        double padL = 0, padR = 0;
        if (display is "+" or "−" or "=" or "±" or "≤" or "≥" or "≠" or "≈" or "→")
        {
            padL = fontSize * 0.16;
            padR = fontSize * 0.16;
        }
        else if (display is "·" or "×" or "÷")
        {
            padL = fontSize * 0.11;
            padR = fontSize * 0.11;
        }

        var ft = MakeFormattedText(display, fontSize, node.IsItalic);
        double w = ft.WidthIncludingTrailingWhitespace + padL + padR;
        double h = Math.Max(ft.Height, fontSize * 1.05);
        double baseY = Math.Max(ft.Baseline, fontSize * 0.76);
        return new TextBox
        {
            Formatted = ft,
            DrawX = padL,
            DrawY = 0,
            Width = w,
            Height = h,
            Baseline = baseY
        };
    }

    private static PlaceholderBox MeasurePlaceholder(double fontSize)
    {
        double boxW = Math.Max(5.5, fontSize * 0.44);
        double boxH = Math.Max(6.5, fontSize * 0.56);
        double padX = Math.Max(1.2, fontSize * 0.08);
        double stroke = Math.Clamp(fontSize * 0.065, 0.75, 1.5);
        return new PlaceholderBox
        {
            PadX = padX,
            BoxW = boxW,
            BoxH = boxH,
            StrokeThickness = stroke,
            Width = boxW + padX * 2.0,
            Height = Math.Max(boxH + 2.0, fontSize * 0.96),
            Baseline = fontSize * 0.72
        };
    }

    private static RowBox MeasureRow(RowNode row, double fontSize)
    {
        var measured = new List<LayoutBox>(row.Items.Count);
        double maxAscent = fontSize * 0.72;
        double maxDescent = fontSize * 0.24;

        foreach (var item in row.Items)
        {
            var b = MeasureNode(item, fontSize);
            measured.Add(b);
            maxAscent = Math.Max(maxAscent, b.Baseline);
            maxDescent = Math.Max(maxDescent, b.Height - b.Baseline);
        }

        var children = new List<(LayoutBox Box, double X, double Y)>(measured.Count);
        double x = 0;
        foreach (var b in measured)
        {
            double y = maxAscent - b.Baseline;
            children.Add((b, x, y));
            x += b.Width;
        }

        return new RowBox
        {
            Children = children,
            Width = x,
            Height = maxAscent + maxDescent,
            Baseline = maxAscent
        };
    }

    private static FractionBox MeasureFraction(FractionNode frac, double fontSize)
    {
        double childSize = Math.Max(7.5, fontSize * 0.78);
        var num = MeasureNode(frac.Numerator, childSize);
        var den = MeasureNode(frac.Denominator, childSize);

        double barT = Math.Clamp(fontSize * 0.068, 0.85, 2.2);
        double gap = Math.Clamp(fontSize * 0.14, 1.5, 4.0);
        double sidePad = Math.Clamp(fontSize * 0.16, 1.8, 4.5);
        double innerW = Math.Max(num.Width, den.Width);
        double barW = innerW + sidePad * 2.0;

        double barCenterFromTop = num.Height + gap + barT * 0.5;
        // 分数线对齐数学轴（baseline 上方约 0.28 * fontSize）
        double mathAxisOffset = fontSize * 0.28;
        double baseline = barCenterFromTop + mathAxisOffset;
        double denY = num.Height + gap + barT + gap;
        double totalH = denY + den.Height;

        return new FractionBox
        {
            Numerator = num,
            Denominator = den,
            NumX = (barW - num.Width) * 0.5,
            NumY = 0,
            DenX = (barW - den.Width) * 0.5,
            DenY = denY,
            BarX = 0,
            BarY = num.Height + gap,
            BarW = barW,
            BarH = barT,
            Width = barW,
            Height = totalH,
            Baseline = baseline
        };
    }

    private static RadicalBox MeasureRadical(RadicalNode rad, double fontSize)
    {
        var inner = MeasureNode(rad.Radicand, fontSize);
        double stroke = Math.Clamp(fontSize * 0.068, 0.85, 2.2);
        double topGap = Math.Clamp(fontSize * 0.14, 1.6, 3.8);
        double rightPad = Math.Clamp(fontSize * 0.12, 1.4, 3.5);
        double hookW = Math.Clamp(fontSize * 0.52, 6.0, 14.0);

        LayoutBox? idxBox = null;
        double idxW = 0;
        double idxLift = 0;
        if (rad.Index != null)
        {
            double idxSize = Math.Max(6.5, fontSize * 0.58);
            idxBox = MeasureNode(rad.Index, idxSize);
            idxW = Math.Max(0, idxBox.Width - hookW * 0.32);
            idxLift = Math.Max(0, idxBox.Height - fontSize * 0.56);
        }

        double barY = stroke * 0.5 + idxLift * 0.35;
        double radY = barY + stroke * 0.5 + topGap;
        double totalH = radY + inner.Height;
        double radX = idxW + hookW;
        double barX0 = idxW + hookW * 0.90;
        double barX1 = radX + inner.Width + rightPad;

        double midY = radY + inner.Height * 0.54;
        Point p0 = new(idxW + hookW * 0.04, midY);
        Point p1 = new(idxW + hookW * 0.24, midY - stroke * 0.9);
        Point p2 = new(idxW + hookW * 0.46, totalH - stroke * 0.6);
        Point p3 = new(barX0, barY);

        double idxX = idxBox != null ? Math.Max(0, idxW + hookW * 0.34 - idxBox.Width) : 0;
        double idxY = idxBox != null ? Math.Max(0, midY - idxBox.Height - stroke * 1.4) : 0;

        return new RadicalBox
        {
            Radicand = inner,
            Index = idxBox,
            IndexX = idxX,
            IndexY = idxY,
            RadX = radX,
            RadY = radY,
            P0 = p0,
            P1 = p1,
            P2 = p2,
            P3 = p3,
            StrokeThickness = stroke,
            BarY = barY,
            BarX0 = barX0,
            BarX1 = barX1,
            Width = barX1 + stroke * 0.5,
            Height = totalH,
            Baseline = radY + inner.Baseline
        };
    }

    private static ScriptBox MeasureScript(ScriptNode sc, double fontSize)
    {
        var baseBox = MeasureNode(sc.Base, fontSize);
        double scriptSize = Math.Max(6.8, fontSize * 0.70);
        var sub = sc.Sub != null ? MeasureNode(sc.Sub, scriptSize) : null;
        var sup = sc.Sup != null ? MeasureNode(sc.Sup, scriptSize) : null;

        double supShift = fontSize * 0.42;
        double subShift = fontSize * 0.24;

        double baseTop = 0;
        double supTop = 0;
        if (sup != null)
        {
            double desiredSupBottom = baseBox.Baseline - supShift;
            supTop = desiredSupBottom - sup.Baseline;
            if (supTop < 0)
            {
                baseTop = -supTop;
                supTop = 0;
            }
        }

        double subTop = 0;
        double totalBottom = baseTop + baseBox.Height;
        if (sub != null)
        {
            subTop = baseTop + baseBox.Baseline + subShift - sub.Baseline * 0.65;
            totalBottom = Math.Max(totalBottom, subTop + sub.Height);
        }

        double scriptX = baseBox.Width + Math.Clamp(fontSize * 0.04, 0.5, 1.5);
        double scriptW = Math.Max(sub?.Width ?? 0, sup?.Width ?? 0);

        return new ScriptBox
        {
            Base = baseBox,
            Sub = sub,
            Sup = sup,
            BaseX = 0,
            BaseY = baseTop,
            SubX = scriptX,
            SubY = subTop,
            SupX = scriptX,
            SupY = supTop,
            Width = baseBox.Width + (scriptW > 0 ? scriptX - baseBox.Width + scriptW : 0),
            Height = totalBottom,
            Baseline = baseTop + baseBox.Baseline
        };
    }

    private static FenceBox MeasureFence(FenceNode fn, double fontSize)
    {
        var inner = MeasureNode(fn.Inner, fontSize);
        double stroke = Math.Clamp(fontSize * 0.068, 0.85, 2.1);
        double fenceW = fn.Open == "|"
            ? Math.Clamp(fontSize * 0.24, 3.0, 7.0)
            : Math.Clamp(fontSize * 0.34, 4.0, 9.5);
        return new FenceBox
        {
            Open = fn.Open,
            Close = fn.Close,
            Inner = inner,
            InnerX = fenceW,
            InnerY = 0,
            FenceW = fenceW,
            StrokeThickness = stroke,
            Width = inner.Width + fenceW * 2.0,
            Height = inner.Height,
            Baseline = inner.Baseline
        };
    }

    // ---------------------------------------------------------------------
    // DrawingContext Rendering
    // ---------------------------------------------------------------------

    private static void RenderBoxToContext(DrawingContext dc, LayoutBox box, double x, double y, Brush brush)
    {
        switch (box)
        {
            case TextBox tb:
                if (!string.IsNullOrEmpty(tb.Formatted.Text))
                {
                    var ft = tb.Formatted;
                    ft.SetForegroundBrush(brush);
                    dc.DrawText(ft, new Point(x + tb.DrawX, y + tb.DrawY));
                }
                break;

            case PlaceholderBox pb:
                {
                    var pen = new Pen(brush, pb.StrokeThickness);
                    pen.Freeze();
                    double by = y + (pb.Height - pb.BoxH) * 0.45;
                    dc.DrawRoundedRectangle(null, pen, new Rect(x + pb.PadX, by, pb.BoxW, pb.BoxH), 1.0, 1.0);
                }
                break;

            case RowBox rb:
                foreach (var (child, cx, cy) in rb.Children)
                    RenderBoxToContext(dc, child, x + cx, y + cy, brush);
                break;

            case FractionBox fb:
                RenderBoxToContext(dc, fb.Numerator, x + fb.NumX, y + fb.NumY, brush);
                RenderBoxToContext(dc, fb.Denominator, x + fb.DenX, y + fb.DenY, brush);
                dc.DrawRectangle(brush, null, new Rect(x + fb.BarX, y + fb.BarY, fb.BarW, fb.BarH));
                break;

            case RadicalBox rad:
                {
                    if (rad.Index != null)
                        RenderBoxToContext(dc, rad.Index, x + rad.IndexX, y + rad.IndexY, brush);
                    RenderBoxToContext(dc, rad.Radicand, x + rad.RadX, y + rad.RadY, brush);
                    var pen = new Pen(brush, rad.StrokeThickness)
                    {
                        StartLineCap = PenLineCap.Round,
                        EndLineCap = PenLineCap.Round,
                        LineJoin = PenLineJoin.Round
                    };
                    pen.Freeze();
                    var sg = BuildRadicalPath(rad, x, y);
                    dc.DrawGeometry(null, pen, sg);
                }
                break;

            case ScriptBox sb:
                RenderBoxToContext(dc, sb.Base, x + sb.BaseX, y + sb.BaseY, brush);
                if (sb.Sub != null) RenderBoxToContext(dc, sb.Sub, x + sb.SubX, y + sb.SubY, brush);
                if (sb.Sup != null) RenderBoxToContext(dc, sb.Sup, x + sb.SupX, y + sb.SupY, brush);
                break;

            case FenceBox fn:
                {
                    RenderBoxToContext(dc, fn.Inner, x + fn.InnerX, y + fn.InnerY, brush);
                    var pen = new Pen(brush, fn.StrokeThickness)
                    {
                        StartLineCap = PenLineCap.Round,
                        EndLineCap = PenLineCap.Round
                    };
                    pen.Freeze();
                    var leftGeo = BuildFenceGlyph(fn.Open, x, y, fn.FenceW, fn.Height, isRight: false);
                    var rightGeo = BuildFenceGlyph(fn.Close, x + fn.Width - fn.FenceW, y, fn.FenceW, fn.Height, isRight: true);
                    dc.DrawGeometry(null, pen, leftGeo);
                    dc.DrawGeometry(null, pen, rightGeo);
                }
                break;
        }
    }

    // ---------------------------------------------------------------------
    // Vector Geometry Rendering (for PDF Export & Vector Eraser)
    // ---------------------------------------------------------------------

    private static void RenderBoxToGeometry(GeometryGroup group, LayoutBox box, double x, double y)
    {
        switch (box)
        {
            case TextBox tb:
                if (!string.IsNullOrEmpty(tb.Formatted.Text))
                {
                    var g = tb.Formatted.BuildGeometry(new Point(x + tb.DrawX, y + tb.DrawY));
                    if (g != null && !g.IsEmpty())
                        group.Children.Add(g);
                }
                break;

            case PlaceholderBox pb:
                {
                    var pen = new Pen(Brushes.Black, pb.StrokeThickness);
                    pen.Freeze();
                    double by = y + (pb.Height - pb.BoxH) * 0.45;
                    var rg = new RectangleGeometry(new Rect(x + pb.PadX, by, pb.BoxW, pb.BoxH), 1.0, 1.0);
                    var widened = rg.GetWidenedPathGeometry(pen, 0.12, ToleranceType.Absolute);
                    if (widened != null && !widened.IsEmpty())
                        group.Children.Add(widened);
                }
                break;

            case RowBox rb:
                foreach (var (child, cx, cy) in rb.Children)
                    RenderBoxToGeometry(group, child, x + cx, y + cy);
                break;

            case FractionBox fb:
                RenderBoxToGeometry(group, fb.Numerator, x + fb.NumX, y + fb.NumY);
                RenderBoxToGeometry(group, fb.Denominator, x + fb.DenX, y + fb.DenY);
                group.Children.Add(new RectangleGeometry(new Rect(x + fb.BarX, y + fb.BarY, fb.BarW, fb.BarH)));
                break;

            case RadicalBox rad:
                {
                    if (rad.Index != null)
                        RenderBoxToGeometry(group, rad.Index, x + rad.IndexX, y + rad.IndexY);
                    RenderBoxToGeometry(group, rad.Radicand, x + rad.RadX, y + rad.RadY);
                    var pen = new Pen(Brushes.Black, rad.StrokeThickness)
                    {
                        StartLineCap = PenLineCap.Round,
                        EndLineCap = PenLineCap.Round,
                        LineJoin = PenLineJoin.Round
                    };
                    pen.Freeze();
                    var sg = BuildRadicalPath(rad, x, y);
                    var widened = sg.GetWidenedPathGeometry(pen, 0.12, ToleranceType.Absolute);
                    if (widened != null && !widened.IsEmpty())
                        group.Children.Add(widened);
                }
                break;

            case ScriptBox sb:
                RenderBoxToGeometry(group, sb.Base, x + sb.BaseX, y + sb.BaseY);
                if (sb.Sub != null) RenderBoxToGeometry(group, sb.Sub, x + sb.SubX, y + sb.SubY);
                if (sb.Sup != null) RenderBoxToGeometry(group, sb.Sup, x + sb.SupX, y + sb.SupY);
                break;

            case FenceBox fn:
                {
                    RenderBoxToGeometry(group, fn.Inner, x + fn.InnerX, y + fn.InnerY);
                    var pen = new Pen(Brushes.Black, fn.StrokeThickness)
                    {
                        StartLineCap = PenLineCap.Round,
                        EndLineCap = PenLineCap.Round
                    };
                    pen.Freeze();
                    var l = BuildFenceGlyph(fn.Open, x, y, fn.FenceW, fn.Height, isRight: false).GetWidenedPathGeometry(pen, 0.12, ToleranceType.Absolute);
                    var r = BuildFenceGlyph(fn.Close, x + fn.Width - fn.FenceW, y, fn.FenceW, fn.Height, isRight: true).GetWidenedPathGeometry(pen, 0.12, ToleranceType.Absolute);
                    if (l != null && !l.IsEmpty()) group.Children.Add(l);
                    if (r != null && !r.IsEmpty()) group.Children.Add(r);
                }
                break;
        }
    }

    private static StreamGeometry BuildRadicalPath(RadicalBox rad, double ox, double oy)
    {
        var sg = new StreamGeometry();
        using var ctx = sg.Open();
        ctx.BeginFigure(new Point(ox + rad.P0.X, oy + rad.P0.Y), false, false);
        ctx.LineTo(new Point(ox + rad.P1.X, oy + rad.P1.Y), true, true);
        ctx.LineTo(new Point(ox + rad.P2.X, oy + rad.P2.Y), true, true);
        ctx.LineTo(new Point(ox + rad.P3.X, oy + rad.P3.Y), true, true);
        ctx.LineTo(new Point(ox + rad.BarX1, oy + rad.BarY), true, true);
        sg.Freeze();
        return sg;
    }

    private static StreamGeometry BuildFenceGlyph(string delim, double x, double y, double w, double h, bool isRight)
    {
        var sg = new StreamGeometry();
        using var ctx = sg.Open();
        if (delim == "|")
        {
            double lx = x + w * 0.5;
            ctx.BeginFigure(new Point(lx, y + 1.0), false, false);
            ctx.LineTo(new Point(lx, y + h - 1.0), true, true);
        }
        else
        {
            double pad = w * 0.24;
            double outerX = isRight ? x + pad : x + w - pad;
            double ctrlX = isRight ? x + w - pad * 0.1 : x + pad * 0.1;
            ctx.BeginFigure(new Point(outerX, y + 1.2), false, false);
            ctx.QuadraticBezierTo(new Point(ctrlX, y + h * 0.5), new Point(outerX, y + h - 1.2), true, true);
        }
        sg.Freeze();
        return sg;
    }
}

/// <summary>
/// XAML 实时数学公式预览控件：使用 MathFormulaEngine 绘制矢量分数、根号、上下标等。
/// </summary>
public sealed class MathFormulaView : FrameworkElement
{
    public static readonly DependencyProperty FormulaProperty = DependencyProperty.Register(
        nameof(Formula),
        typeof(string),
        typeof(MathFormulaView),
        new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FontSizeProperty = DependencyProperty.Register(
        nameof(FontSize),
        typeof(double),
        typeof(MathFormulaView),
        new FrameworkPropertyMetadata(18.0, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ForegroundProperty = DependencyProperty.Register(
        nameof(Foreground),
        typeof(Brush),
        typeof(MathFormulaView),
        new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender));

    public string Formula
    {
        get => (string)GetValue(FormulaProperty);
        set => SetValue(FormulaProperty, value);
    }

    public double FontSize
    {
        get => (double)GetValue(FontSizeProperty);
        set => SetValue(FontSizeProperty, value);
    }

    public Brush Foreground
    {
        get => (Brush)GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var m = MathFormulaEngine.Measure(Formula ?? string.Empty, FontSize);
        return new Size(Math.Max(12.0, m.Width + 4.0), Math.Max(18.0, m.Height + 4.0));
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        string text = Formula ?? string.Empty;
        if (string.IsNullOrEmpty(text))
            return;

        var m = MathFormulaEngine.Measure(text, FontSize);
        double x = Math.Max(0.0, (ActualWidth - m.Width) * 0.5);
        double y = Math.Max(0.0, (ActualHeight - m.Height) * 0.5);
        MathFormulaEngine.Draw(dc, text, new Point(x, y), Foreground ?? Brushes.White, FontSize);
    }
}
