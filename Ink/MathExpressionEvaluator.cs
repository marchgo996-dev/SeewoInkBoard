using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace SeewoInkBoard.Ink;

/// <summary>
/// 零依赖递归下降数学表达式解析与求值器，用于教学白板函数绘图：
/// 支持 + - * / ^、隐式乘法（如 2x、3sin(x)、(x+1)(x-1)）、常数 pi / e、
/// 以及 sin/cos/tan/asin/acos/atan/sqrt/abs/ln/log/exp/floor/ceil/sign
/// </summary>
public sealed class MathExpressionEvaluator
{
    private readonly string _expr;
    private int _pos;
    private double _x;

    private MathExpressionEvaluator(string normalizedExpr)
    {
        _expr = normalizedExpr;
    }

    public static MathExpressionEvaluator Compile(string rawInput)
    {
        if (string.IsNullOrWhiteSpace(rawInput))
            throw new FormatException("请输入函数表达式，例如 sin(x) 或 x^2 - 2x + 1");

        string s = rawInput.Trim().ToLowerInvariant();
        if (s.StartsWith("y=") || s.StartsWith("y ="))
            s = s[(s.IndexOf('=') + 1)..].Trim();
        else if (s.StartsWith("f(x)=") || s.StartsWith("f(x) ="))
            s = s[(s.IndexOf('=') + 1)..].Trim();

        // 替换常见全角符号、Unicode 上标与中文函数名别名
        s = s.Replace(" ", "")
             .Replace("　", "")
             .Replace("（", "(")
             .Replace("）", ")")
             .Replace("＋", "+")
             .Replace("－", "-")
             .Replace("−", "-")
             .Replace("—", "-")
             .Replace("×", "*")
             .Replace("＊", "*")
             .Replace("·", "*")
             .Replace("÷", "/")
             .Replace("／", "/")
             .Replace("＾", "^")
             .Replace("｜", "|")
             .Replace("。", ".")
             .Replace("π", "pi")
             .Replace("√", "sqrt")
             .Replace("⁻¹", "^(-1)")
             .Replace("²", "^2")
             .Replace("³", "^3")
             .Replace("⁴", "^4")
             .Replace("反正弦", "asin")
             .Replace("反余弦", "acos")
             .Replace("反正切", "atan")
             .Replace("反余切", "acot")
             .Replace("双曲正弦", "sinh")
             .Replace("双曲余弦", "cosh")
             .Replace("双曲正切", "tanh")
             .Replace("正弦", "sin")
             .Replace("余弦", "cos")
             .Replace("正切", "tan")
             .Replace("余切", "cot")
             .Replace("正割", "sec")
             .Replace("余割", "csc")
             .Replace("自然对数", "ln")
             .Replace("对数", "lg")
             .Replace("根号", "sqrt")
             .Replace("立方根", "cbrt")
             .Replace("绝对值", "abs");

        // 任意底对数：log_2(expr) / log2(expr) -> (ln(expr)/ln(2))
        s = System.Text.RegularExpressions.Regex.Replace(
            s,
            @"log_?(\d+(?:\.\d+)?)\(([^()]+)\)",
            "(ln($2)/ln($1))");

        // 将 |expr| 转换为 abs(expr)（支持单层绝对值）
        while (s.Contains('|'))
        {
            int first = s.IndexOf('|');
            int second = s.IndexOf('|', first + 1);
            if (second < 0) break;
            s = s[..first] + "abs(" + s[(first + 1)..second] + ")" + s[(second + 1)..];
        }

        // 快速语法校验（用非特殊点避免 log(0)/tan(pi/2) 误报）
        var eval = new MathExpressionEvaluator(s);
        eval.Evaluate(0.7);
        return eval;
    }

    public double Evaluate(double x)
    {
        _x = x;
        _pos = 0;
        double val = ParseAddSub();
        if (_pos < _expr.Length)
            throw new FormatException($"表达式包含无法识别的字符: '{_expr[_pos..]}'");
        return val;
    }

    private double ParseAddSub()
    {
        double left = ParseMulDiv();
        while (_pos < _expr.Length)
        {
            char c = _expr[_pos];
            if (c == '+') { _pos++; left += ParseMulDiv(); }
            else if (c == '-') { _pos++; left -= ParseMulDiv(); }
            else break;
        }
        return left;
    }

    private double ParseMulDiv()
    {
        double left = ParseUnary();
        while (_pos < _expr.Length)
        {
            char c = _expr[_pos];
            if (c == '*') { _pos++; left *= ParseUnary(); }
            else if (c == '/') { _pos++; left /= ParseUnary(); }
            else if (c == '(' || char.IsLetter(c))
            {
                // 隐式乘法：2x, 3sin(x), (x+1)(x-1)
                left *= ParseUnary();
            }
            else break;
        }
        return left;
    }

    private double ParseUnary()
    {
        if (_pos < _expr.Length && _expr[_pos] == '+')
        {
            _pos++;
            return ParseUnary();
        }
        if (_pos < _expr.Length && _expr[_pos] == '-')
        {
            _pos++;
            return -ParseUnary();
        }
        return ParsePower();
    }

    private double ParsePower()
    {
        double baseVal = ParsePrimary();
        if (_pos < _expr.Length && _expr[_pos] == '^')
        {
            _pos++;
            double exponent = ParseUnary();
            if (baseVal < 0 && !double.IsNaN(exponent) && !double.IsInfinity(exponent))
            {
                // 支持负数奇次实数开方（如 x^(1/3)、x^(2/3)）
                double inv = 1.0 / exponent;
                double roundedInv = Math.Round(inv);
                if (Math.Abs(inv - roundedInv) < 1e-6 && ((long)roundedInv & 1L) != 0)
                    return -Math.Pow(-baseVal, exponent);
            }
            return Math.Pow(baseVal, exponent);
        }
        return baseVal;
    }

    // 按长度降序排列的函数名表，确保最长前缀优先匹配（支持 tanx、cosx、sin2x、sin^2(x) 等简写）
    private static readonly string[] KnownFunctions =
    {
        "arcsin", "arccos", "arctan", "arccot",
        "log10", "floor", "round",
        "asin", "acos", "atan", "acot",
        "sinh", "cosh", "tanh", "sqrt", "cbrt", "ceil", "sign",
        "sin", "cos", "tan", "cot", "sec", "csc", "abs", "log", "exp",
        "tg", "ctg", "ln", "lg", "sh", "ch", "th"
    };

    private static double EvalNamedFunction(string fn, double arg) => fn switch
    {
        "sin" => Math.Sin(arg),
        "cos" => Math.Cos(arg),
        "tan" or "tg" => Math.Tan(arg),
        "cot" or "ctg" => 1.0 / Math.Tan(arg),
        "sec" => 1.0 / Math.Cos(arg),
        "csc" => 1.0 / Math.Sin(arg),
        "asin" or "arcsin" => Math.Asin(arg),
        "acos" or "arccos" => Math.Acos(arg),
        "atan" or "arctan" => Math.Atan(arg),
        "acot" or "arccot" => Math.PI * 0.5 - Math.Atan(arg),
        "sinh" or "sh" => Math.Sinh(arg),
        "cosh" or "ch" => Math.Cosh(arg),
        "tanh" or "th" => Math.Tanh(arg),
        "sqrt" => Math.Sqrt(arg),
        "cbrt" => Math.Cbrt(arg),
        "abs" => Math.Abs(arg),
        "ln" => Math.Log(arg),
        "lg" or "log" or "log10" => Math.Log10(arg),
        "exp" => Math.Exp(arg),
        "floor" => Math.Floor(arg),
        "ceil" => Math.Ceiling(arg),
        "round" => Math.Round(arg),
        // Preserve undefined regions during sampling instead of turning them into a parse error.
        "sign" => double.IsNaN(arg) ? double.NaN : Math.Sign(arg),
        _ => throw new FormatException($"未知函数: {fn}")
    };

    private double ParsePrimary()
    {
        if (_pos >= _expr.Length)
            throw new FormatException("表达式不完整");

        char c = _expr[_pos];

        if (c == '(')
        {
            _pos++;
            double inner = ParseAddSub();
            if (_pos >= _expr.Length || _expr[_pos] != ')')
                throw new FormatException("缺少右括号 ')'");
            _pos++;
            return inner;
        }

        if (char.IsDigit(c) || c == '.')
        {
            int start = _pos;
            while (_pos < _expr.Length && (char.IsDigit(_expr[_pos]) || _expr[_pos] == '.'))
                _pos++;
            string numStr = _expr[start.._pos];
            if (!double.TryParse(numStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double num))
                throw new FormatException($"无效数字: {numStr}");
            return num;
        }

        if (char.IsLetter(c))
        {
            // 1. 优先按最长前缀匹配已知函数（支持 tanx、cosx、sin2x、sin^2(x)、tan^2x、lnx 等教学常见简写）
            foreach (string fn in KnownFunctions)
            {
                if (_pos + fn.Length <= _expr.Length &&
                    string.Compare(_expr, _pos, fn, 0, fn.Length, StringComparison.Ordinal) == 0)
                {
                    int afterFn = _pos + fn.Length;
                    // 避免把 "pi" 或普通变量误匹配；函数后可以是 '('、'^'、数字、字母(如 x)、'+'/'-'
                    if (afterFn < _expr.Length)
                    {
                        _pos = afterFn;
                        double? fnPower = null;
                        // 支持 sin^2(x) / cos^2x / tan^3(2x) 写法
                        if (_pos < _expr.Length && _expr[_pos] == '^')
                        {
                            _pos++;
                            fnPower = ParseUnary();
                        }

                        double arg;
                        if (_pos < _expr.Length && _expr[_pos] == '(')
                        {
                            _pos++;
                            arg = ParseAddSub();
                            if (_pos >= _expr.Length || _expr[_pos] != ')')
                                throw new FormatException($"函数 {fn} 缺少右括号 ')'");
                            _pos++;
                        }
                        else
                        {
                            // 省略括号简写：如 tanx、cos2x、sin(x) 外的 sin2x / ln2x
                            arg = ParseFunctionImplicitArg();
                        }

                        double res = EvalNamedFunction(fn, arg);
                        return fnPower.HasValue ? Math.Pow(res, fnPower.Value) : res;
                    }
                }
            }

            // 2. 匹配常量与自变量（按前缀支持 pix、ex 等隐式乘法）
            if (_pos + 2 <= _expr.Length && string.Compare(_expr, _pos, "pi", 0, 2, StringComparison.Ordinal) == 0)
            {
                _pos += 2;
                return Math.PI;
            }
            if (c == 'x')
            {
                _pos++;
                return _x;
            }
            if (c == 'e')
            {
                _pos++;
                return Math.E;
            }

            int start = _pos;
            while (_pos < _expr.Length && (char.IsLetter(_expr[_pos]) || char.IsDigit(_expr[_pos])))
                _pos++;
            string ident = _expr[start.._pos];
            throw new FormatException($"未知变量或函数: {ident}");
        }

        throw new FormatException($"意外字符: '{c}'");
    }

    /// <summary>
    /// 解析省略括号时的函数参数（如 sin2x -> sin(2*x)、tanx -> tan(x)、cosx^2 -> cos(x^2)）
    /// </summary>
    private double ParseFunctionImplicitArg()
    {
        double val = ParseUnary();
        while (_pos < _expr.Length)
        {
            char next = _expr[_pos];
            if (next == 'x' || next == 'e' || (_pos + 2 <= _expr.Length && string.Compare(_expr, _pos, "pi", 0, 2, StringComparison.Ordinal) == 0))
                val *= ParsePower();
            else
                break;
        }
        return val;
    }

    /// <summary>
    /// 在指定画布矩形内采样生成函数曲线 StreamGeometry：
    /// 采用精确上下边界交点裁剪（彻底修复限高拍扁/提前截断问题），并自动断开渐近线间断点（如 1/x、tan(x)）
    /// </summary>
    /// <summary>
    /// 按固定单位像素比例 (pxPerUnit) 锚定原点绘制函数：修改 X/Y 取值范围仅裁剪定义域/值域，绝不拉伸变形函数图像！
    /// </summary>
    public static StreamGeometry BuildFunctionGeometryFixedScale(
        MathExpressionEvaluator evaluator,
        Point origin,
        double pxPerUnit,
        double xMin,
        double xMax,
        double yMin,
        double yMax,
        Rect? clipRect = null,
        int samples = 720)
    {
        var sg = new StreamGeometry();
        if (pxPerUnit <= 0.1 || xMax <= xMin || yMax <= yMin)
        {
            sg.Freeze();
            return sg;
        }

        // 按用户指定的 X/Y 取值范围计算实际绘制边界（画布模式不设人工上限；仅预览框传入 clipRect 防止溢出边框）
        double minSx = origin.X + xMin * pxPerUnit;
        double maxSx = origin.X + xMax * pxPerUnit;
        double topSy = origin.Y - yMax * pxPerUnit;
        double botSy = origin.Y - yMin * pxPerUnit;

        if (clipRect is { } clip)
        {
            minSx = Math.Max(clip.Left, minSx);
            maxSx = Math.Min(clip.Right, maxSx);
            topSy = Math.Max(clip.Top, topSy);
            botSy = Math.Min(clip.Bottom, botSy);
        }

        if (maxSx <= minSx || botSy <= topSy)
        {
            sg.Freeze();
            return sg;
        }

        // 仅采样位于 [xMin, xMax] 且落在允许边界内的 x 区间
        double sampleXMin = Math.Max(xMin, (minSx - origin.X) / pxPerUnit);
        double sampleXMax = Math.Min(xMax, (maxSx - origin.X) / pxPerUnit);
        double xSpan = Math.Max(sampleXMax - sampleXMin, 1e-4);

        using (var ctx = sg.Open())
        {
            bool hasPrev = false;
            bool inFigure = false;
            double prevX = 0, prevY = 0;
            bool prevInside = false;

            for (int i = 0; i <= samples; i++)
            {
                double t = (double)i / samples;
                double x = sampleXMin + xSpan * t;
                double y;
                try
                {
                    y = evaluator.Evaluate(x);
                }
                catch
                {
                    hasPrev = false; inFigure = false;
                    continue;
                }

                if (double.IsNaN(y) || double.IsInfinity(y))
                {
                    hasPrev = false; inFigure = false;
                    continue;
                }

                double sx = origin.X + x * pxPerUnit;
                double sy = origin.Y - y * pxPerUnit;
                bool inside = sy >= topSy && sy <= botSy;

                if (hasPrev)
                {
                    bool jump = Math.Abs(sy - prevY) > (botSy - topSy) * 0.95 &&
                                ((prevY < topSy && sy > botSy) || (prevY > botSy && sy < topSy) || (prevInside && inside));
                    if (jump)
                    {
                        inFigure = false;
                        prevX = sx; prevY = sy; prevInside = inside;
                        continue;
                    }

                    if (prevInside && inside)
                    {
                        if (!inFigure)
                        {
                            ctx.BeginFigure(new Point(prevX, prevY), false, false);
                            inFigure = true;
                        }
                        ctx.LineTo(new Point(sx, sy), true, true);
                    }
                    else if (prevInside && !inside)
                    {
                        double edgeY = sy < topSy ? topSy : botSy;
                        double ratio = (edgeY - prevY) / (sy - prevY);
                        double crossX = prevX + (sx - prevX) * ratio;
                        if (!inFigure)
                            ctx.BeginFigure(new Point(prevX, prevY), false, false);
                        ctx.LineTo(new Point(crossX, edgeY), true, true);
                        inFigure = false;
                    }
                    else if (!prevInside && inside)
                    {
                        double edgeY = prevY < topSy ? topSy : botSy;
                        double ratio = (edgeY - prevY) / (sy - prevY);
                        double crossX = prevX + (sx - prevX) * ratio;
                        ctx.BeginFigure(new Point(crossX, edgeY), false, false);
                        ctx.LineTo(new Point(sx, sy), true, true);
                        inFigure = true;
                    }
                    else
                    {
                        inFigure = false;
                    }
                }
                else if (inside)
                {
                    ctx.BeginFigure(new Point(sx, sy), false, false);
                    inFigure = true;
                }

                prevX = sx;
                prevY = sy;
                prevInside = inside;
                hasPrev = true;
            }
        }

        sg.Freeze();
        return sg;
    }

    public static StreamGeometry BuildFunctionGeometry(
        MathExpressionEvaluator evaluator,
        Rect targetRect,
        double xMin,
        double xMax,
        double yMin,
        double yMax,
        int samples = 720)
    {
        var sg = new StreamGeometry();
        using (var ctx = sg.Open())
        {
            double xSpan = Math.Max(xMax - xMin, 1e-4);
            double ySpan = Math.Max(yMax - yMin, 1e-4);

            bool hasPrev = false;
            bool inFigure = false;
            double prevX = 0, prevY = 0;
            bool prevInside = false;

            for (int i = 0; i <= samples; i++)
            {
                double t = (double)i / samples;
                double x = xMin + xSpan * t;
                double y;
                try
                {
                    y = evaluator.Evaluate(x);
                }
                catch
                {
                    hasPrev = false; inFigure = false;
                    continue;
                }

                if (double.IsNaN(y) || double.IsInfinity(y))
                {
                    hasPrev = false; inFigure = false;
                    continue;
                }

                double sx = targetRect.Left + t * targetRect.Width;
                double sy = targetRect.Bottom - ((y - yMin) / ySpan) * targetRect.Height;
                bool inside = sy >= targetRect.Top && sy <= targetRect.Bottom;

                if (hasPrev)
                {
                    // 剧烈跳变（如 1/x、tan(x) 跨越渐近线）断开
                    bool jump = Math.Abs(sy - prevY) > targetRect.Height * 0.95 &&
                                ((prevY < targetRect.Top && sy > targetRect.Bottom) || (prevY > targetRect.Bottom && sy < targetRect.Top) || (prevInside && inside));
                    if (jump)
                    {
                        inFigure = false;
                        prevX = sx; prevY = sy; prevInside = inside;
                        continue;
                    }

                    if (prevInside && inside)
                    {
                        if (!inFigure)
                        {
                            ctx.BeginFigure(new Point(prevX, prevY), false, false);
                            inFigure = true;
                        }
                        ctx.LineTo(new Point(sx, sy), true, true);
                    }
                    else if (prevInside && !inside)
                    {
                        // 从边界内穿出：精确计算与上/下边界的交点
                        double edgeY = sy < targetRect.Top ? targetRect.Top : targetRect.Bottom;
                        double ratio = (edgeY - prevY) / (sy - prevY);
                        double crossX = prevX + (sx - prevX) * ratio;
                        if (!inFigure)
                        {
                            ctx.BeginFigure(new Point(prevX, prevY), false, false);
                        }
                        ctx.LineTo(new Point(crossX, edgeY), true, true);
                        inFigure = false;
                    }
                    else if (!prevInside && inside)
                    {
                        // 从边界外穿入：精确计算与上/下边界的交点
                        double edgeY = prevY < targetRect.Top ? targetRect.Top : targetRect.Bottom;
                        double ratio = (edgeY - prevY) / (sy - prevY);
                        double crossX = prevX + (sx - prevX) * ratio;
                        ctx.BeginFigure(new Point(crossX, edgeY), false, false);
                        ctx.LineTo(new Point(sx, sy), true, true);
                        inFigure = true;
                    }
                    else
                    {
                        inFigure = false;
                    }
                }
                else if (inside)
                {
                    ctx.BeginFigure(new Point(sx, sy), false, false);
                    inFigure = true;
                }

                prevX = sx;
                prevY = sy;
                prevInside = inside;
                hasPrev = true;
            }
        }

        sg.Freeze();
        return sg;
    }
}
