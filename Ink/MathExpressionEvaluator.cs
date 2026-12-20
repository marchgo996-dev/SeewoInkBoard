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

    /// <summary>规范化后的函数表达式，可重新 Compile 用于后续智能分析或持久化。</summary>
    public string NormalizedExpression => _expr;

    public static MathExpressionEvaluator Compile(string rawInput)
    {
        if (string.IsNullOrWhiteSpace(rawInput))
            throw new FormatException("请输入函数表达式，例如 sin(x) 或 x^2 - 2x + 1");

        string s = rawInput.Trim().ToLowerInvariant();
        if (s.StartsWith("y=") || s.StartsWith("y ="))
            s = s[(s.IndexOf('=') + 1)..].Trim();
        else if (s.StartsWith("f(x)=") || s.StartsWith("f(x) ="))
            s = s[(s.IndexOf('=') + 1)..].Trim();

        // 预处理 LaTeX 公式语法（\frac{a}{b}、\sqrt{x}、\sqrt[n]{x}、\log_{b}(x)、^{exp} 等），保留 1 参数 frac(x) 小数部分函数
        s = PreprocessLatexFormula(s);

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
             .Replace("φ", "phi")
             .Replace("τ", "tau")
             .Replace("√", "sqrt")
             .Replace("°", "deg")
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
             .Replace("常用对数", "lg")
             .Replace("对数", "lg")
             .Replace("取整", "floor")
             .Replace("向下取整", "floor")
             .Replace("向上取整", "ceil")
             .Replace("四舍五入", "round")
             .Replace("符号函数", "sgn")
             .Replace("阶乘", "gamma(1+)")
             .Replace("根号", "sqrt")
             .Replace("立方根", "cbrt")
             .Replace("绝对值", "abs");

        // 任意底对数简写：log_2(expr) / log_1.5(expr) -> (ln(expr)/ln(2))；保留 log2(...)、log10(...) 自身函数名
        s = System.Text.RegularExpressions.Regex.Replace(
            s,
            @"log_(\d+(?:\.\d+)?)\(([^()]+)\)",
            "(ln($2)/ln($1))");

        // 将 |expr| 转换为 abs(expr)（从最内层开始，支持多层嵌套 |x - |x-1||）
        while (s.Contains('|'))
        {
            string next = System.Text.RegularExpressions.Regex.Replace(s, @"\|([^|]+)\|", "abs($1)");
            if (next == s) break;
            s = next;
        }

        // 将 postfix deg 替换为 *pi/180 形式前，先把数字/表达式后的度记号统一成后缀运算符 '°'
        s = s.Replace("deg(", "__DEG_FN__(");
        s = s.Replace("deg", "°");
        s = s.Replace("__DEG_FN__(", "deg(");

        // 快速语法校验（用非特殊点避免 log(0)/tan(pi/2) 误报）
        var eval = new MathExpressionEvaluator(s);
        eval.Evaluate(0.7);
        return eval;
    }

    private static string PreprocessLatexFormula(string s)
    {
        if (!s.Contains('\\') && !s.Contains('{'))
            return s;

        s = s.Replace("\\left(", "(")
             .Replace("\\right)", ")")
             .Replace("\\left[", "(")
             .Replace("\\right]", ")")
             .Replace("\\left|", "|")
             .Replace("\\right|", "|")
             .Replace("\\cdot", "*")
             .Replace("\\times", "*")
             .Replace("\\div", "/")
             .Replace("\\pi", "pi")
             .Replace("\\phi", "phi")
             .Replace("\\tau", "tau")
             .Replace("\\sin", "sin")
             .Replace("\\cos", "cos")
             .Replace("\\tan", "tan")
             .Replace("\\cot", "cot")
             .Replace("\\sec", "sec")
             .Replace("\\csc", "csc")
             .Replace("\\asin", "asin")
             .Replace("\\acos", "acos")
             .Replace("\\atan", "atan")
             .Replace("\\arcsin", "asin")
             .Replace("\\arccos", "acos")
             .Replace("\\arctan", "atan")
             .Replace("\\sinh", "sinh")
             .Replace("\\cosh", "cosh")
             .Replace("\\tanh", "tanh")
             .Replace("\\ln", "ln")
             .Replace("\\lg", "lg")
             .Replace("\\abs", "abs")
             .Replace("\\dfrac", "\\frac")
             .Replace("\\tfrac", "\\frac");

        // 递归展开 \frac{a}{b} -> ((a)/(b))
        for (int pass = 0; pass < 16; pass++)
        {
            int idx = s.IndexOf("\\frac", StringComparison.Ordinal);
            if (idx < 0) break;
            int p = idx + 5;
            while (p < s.Length && char.IsWhiteSpace(s[p])) p++;
            if (!TryExtractBalancedGroup(s, p, '{', '}', out string num, out int afterNum)) break;
            p = afterNum;
            while (p < s.Length && char.IsWhiteSpace(s[p])) p++;
            if (!TryExtractBalancedGroup(s, p, '{', '}', out string den, out int afterDen)) break;
            s = s[..idx] + $"(({num})/({den}))" + s[afterDen..];
        }

        // 递归展开 \sqrt[n]{x} -> nroot((x),(n)) 以及 \sqrt{x} -> sqrt((x))
        for (int pass = 0; pass < 16; pass++)
        {
            int idx = s.IndexOf("\\sqrt", StringComparison.Ordinal);
            if (idx < 0) break;
            int p = idx + 5;
            while (p < s.Length && char.IsWhiteSpace(s[p])) p++;
            string? rootIdx = null;
            if (p < s.Length && s[p] == '[' && TryExtractBalancedGroup(s, p, '[', ']', out string rIdx, out int afterIdx))
            {
                rootIdx = rIdx;
                p = afterIdx;
                while (p < s.Length && char.IsWhiteSpace(s[p])) p++;
            }
            if (!TryExtractBalancedGroup(s, p, '{', '}', out string rad, out int afterRad)) break;
            string replacement = rootIdx != null ? $"nroot(({rad}),({rootIdx}))" : $"sqrt(({rad}))";
            s = s[..idx] + replacement + s[afterRad..];
        }

        // 递归展开 \log_{b}(x) 或 \log_{b}{x} -> log((b),(x))
        for (int pass = 0; pass < 16; pass++)
        {
            int idx = s.IndexOf("\\log_{", StringComparison.Ordinal);
            if (idx < 0) break;
            if (!TryExtractBalancedGroup(s, idx + 5, '{', '}', out string b, out int afterB)) break;
            int p = afterB;
            while (p < s.Length && char.IsWhiteSpace(s[p])) p++;
            string arg;
            int afterArg;
            if (p < s.Length && s[p] == '(' && TryExtractBalancedGroup(s, p, '(', ')', out arg, out afterArg))
            {
                s = s[..idx] + $"log(({b}),({arg}))" + s[afterArg..];
            }
            else if (p < s.Length && s[p] == '{' && TryExtractBalancedGroup(s, p, '{', '}', out arg, out afterArg))
            {
                s = s[..idx] + $"log(({b}),({arg}))" + s[afterArg..];
            }
            else
            {
                break;
            }
        }

        s = s.Replace("\\log", "log");

        // 展开 ^{exp} -> ^(exp)
        for (int pass = 0; pass < 16; pass++)
        {
            int idx = s.IndexOf("^{", StringComparison.Ordinal);
            if (idx < 0) break;
            if (!TryExtractBalancedGroup(s, idx + 1, '{', '}', out string exp, out int afterExp)) break;
            s = s[..idx] + $"^({exp})" + s[afterExp..];
        }

        // 其余单独花括号分组转化为圆括号
        s = s.Replace('{', '(').Replace('}', ')');
        return s;
    }

    private static bool TryExtractBalancedGroup(string s, int start, char open, char close, out string content, out int endIndex)
    {
        content = string.Empty;
        endIndex = start;
        if (start >= s.Length || s[start] != open)
            return false;

        int depth = 0;
        for (int i = start; i < s.Length; i++)
        {
            char c = s[i];
            if (c == open) depth++;
            else if (c == close)
            {
                depth--;
                if (depth == 0)
                {
                    content = s[(start + 1)..i];
                    endIndex = i + 1;
                    return true;
                }
            }
        }
        return false;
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
            else if (c == '%')
            {
                _pos++;
                double right = ParseUnary();
                left = Math.Abs(right) < 1e-12 ? double.NaN : left - right * Math.Floor(left / right);
            }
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
        double baseVal = ParsePostfix();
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

    private double ParsePostfix()
    {
        double val = ParsePrimary();
        while (_pos < _expr.Length)
        {
            char c = _expr[_pos];
            if (c == '!')
            {
                _pos++;
                val = Gamma(val + 1.0);
            }
            else if (c == '°')
            {
                _pos++;
                val *= Math.PI / 180.0;
            }
            else break;
        }
        return val;
    }

    private static double Gamma(double z)
    {
        if (double.IsNaN(z) || double.IsInfinity(z)) return double.NaN;
        if (z <= 0 && Math.Abs(z - Math.Round(z)) < 1e-9) return double.NaN;
        if (z > 171.5) return double.PositiveInfinity;
        if (z < 0.5)
            return Math.PI / (Math.Sin(Math.PI * z) * Gamma(1.0 - z));

        double[] p =
        [
            676.5203681218851, -1259.1392167224028, 771.32342877765313,
            -176.61502916214059, 12.507343278686905, -0.13857109526572012,
            9.9843695780195716e-6, 1.5056327351493116e-7
        ];
        z -= 1.0;
        double x = 0.99999999999980993;
        for (int i = 0; i < p.Length; i++)
            x += p[i] / (z + i + 1.0);
        double t = z + p.Length - 0.5;
        return Math.Sqrt(2.0 * Math.PI) * Math.Pow(t, z + 0.5) * Math.Exp(-t) * x;
    }

    // 按长度降序排列的函数名表，确保最长前缀优先匹配（全面对齐 GeoGebra 常用数学符号）
    private static readonly string[] KnownFunctions =
    {
        "heaviside",
        "arcsinh", "arccosh", "arctanh", "arccoth", "arcsech", "arccsch",
        "arcsin", "arccos", "arctan", "arccot", "arcsec", "arccsc",
        "asinh", "acosh", "atanh", "acoth", "asech", "acsch",
        "log10", "floor", "round", "gamma", "trunc", "clamp", "nroot", "atan2",
        "asin", "acos", "atan", "acot", "asec", "acsc",
        "sinh", "cosh", "tanh", "coth", "sech", "csch",
        "sqrt", "cbrt", "ceil", "sign", "frac", "log2", "sinc", "step", "root",
        "sin", "cos", "tan", "cot", "sec", "csc", "abs", "log", "exp", "sgn",
        "mod", "min", "max", "ncr", "npr", "gcd", "lcm", "deg", "rad",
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
        "asec" or "arcsec" => Math.Acos(1.0 / arg),
        "acsc" or "arccsc" => Math.Asin(1.0 / arg),
        "sinh" or "sh" => Math.Sinh(arg),
        "cosh" or "ch" => Math.Cosh(arg),
        "tanh" or "th" => Math.Tanh(arg),
        "coth" => 1.0 / Math.Tanh(arg),
        "sech" => 1.0 / Math.Cosh(arg),
        "csch" => 1.0 / Math.Sinh(arg),
        "asinh" or "arcsinh" => Math.Asinh(arg),
        "acosh" or "arccosh" => Math.Acosh(arg),
        "atanh" or "arctanh" => Math.Atanh(arg),
        "acoth" or "arccoth" => 0.5 * Math.Log((arg + 1.0) / (arg - 1.0)),
        "asech" or "arcsech" => Math.Acosh(1.0 / arg),
        "acsch" or "arccsch" => Math.Asinh(1.0 / arg),
        "sqrt" => Math.Sqrt(arg),
        "cbrt" => Math.Cbrt(arg),
        "abs" => Math.Abs(arg),
        "ln" => Math.Log(arg),
        "lg" or "log" or "log10" => Math.Log10(arg),
        "log2" => Math.Log2(arg),
        "exp" => Math.Exp(arg),
        "floor" => Math.Floor(arg),
        "ceil" => Math.Ceiling(arg),
        "round" => Math.Round(arg),
        "trunc" => Math.Truncate(arg),
        "frac" => double.IsNaN(arg) ? double.NaN : arg - Math.Floor(arg),
        "sign" or "sgn" => double.IsNaN(arg) ? double.NaN : Math.Sign(arg),
        "gamma" => Gamma(arg),
        "sinc" => Math.Abs(arg) < 1e-9 ? 1.0 : Math.Sin(arg) / arg,
        "deg" => arg * 180.0 / Math.PI,
        "rad" => arg * Math.PI / 180.0,
        "step" or "heaviside" => double.IsNaN(arg) ? double.NaN : (arg >= 0.0 ? 1.0 : 0.0),
        _ => throw new FormatException($"未知函数: {fn}")
    };

    private static double EvalMultiArgFunction(string fn, List<double> args)
    {
        switch (fn)
        {
            case "log":
                if (args.Count == 2)
                    return Math.Log(args[1]) / Math.Log(args[0]); // GeoGebra: log(b, x)
                throw new FormatException("log 需要 1 个参数 log(x) 或 2 个参数 log(底数, 真数)");
            case "mod":
                if (args.Count != 2) throw new FormatException("mod(a, b) 需要 2 个参数");
                return Math.Abs(args[1]) < 1e-12 ? double.NaN : args[0] - args[1] * Math.Floor(args[0] / args[1]);
            case "min":
                return args.Min();
            case "max":
                return args.Max();
            case "atan2":
                if (args.Count != 2) throw new FormatException("atan2(y, x) 需要 2 个参数");
                return Math.Atan2(args[0], args[1]);
            case "nroot" or "root":
                if (args.Count != 2) throw new FormatException($"{fn}(x, n) 需要 2 个参数");
                if (Math.Abs(args[1]) < 1e-12) return double.NaN;
                if (args[0] < 0)
                {
                    double rn = Math.Round(args[1]);
                    if (Math.Abs(args[1] - rn) < 1e-6 && ((long)rn & 1L) != 0)
                        return -Math.Pow(-args[0], 1.0 / args[1]);
                }
                return Math.Pow(args[0], 1.0 / args[1]);
            case "clamp":
                if (args.Count != 3) throw new FormatException("clamp(x, min, max) 需要 3 个参数");
                return Math.Clamp(args[0], Math.Min(args[1], args[2]), Math.Max(args[1], args[2]));
            case "ncr":
                if (args.Count != 2) throw new FormatException("nCr(n, r) 需要 2 个参数");
                return Gamma(args[0] + 1.0) / (Gamma(args[1] + 1.0) * Gamma(args[0] - args[1] + 1.0));
            case "npr":
                if (args.Count != 2) throw new FormatException("nPr(n, r) 需要 2 个参数");
                return Gamma(args[0] + 1.0) / Gamma(args[0] - args[1] + 1.0);
            case "gcd":
            {
                if (args.Count != 2) throw new FormatException("gcd(a, b) 需要 2 个参数");
                long a = Math.Abs((long)Math.Round(args[0]));
                long b = Math.Abs((long)Math.Round(args[1]));
                while (b != 0) { long t = a % b; a = b; b = t; }
                return a;
            }
            case "lcm":
            {
                if (args.Count != 2) throw new FormatException("lcm(a, b) 需要 2 个参数");
                long a = Math.Abs((long)Math.Round(args[0]));
                long b = Math.Abs((long)Math.Round(args[1]));
                if (a == 0 || b == 0) return 0;
                long x = a, y = b;
                while (y != 0) { long t = x % y; x = y; y = t; }
                return (double)(a / x) * b;
            }
            default:
                throw new FormatException($"函数 {fn} 不支持 {args.Count} 个参数");
        }
    }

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
            // 科学计数法（仅当 e 后面紧跟数字或符号+数字时吸收，避免破坏 2ex 隐式乘法）
            if (_pos < _expr.Length && _expr[_pos] == 'e')
            {
                int expPos = _pos + 1;
                if (expPos < _expr.Length && (_expr[expPos] == '+' || _expr[expPos] == '-'))
                    expPos++;
                if (expPos < _expr.Length && char.IsDigit(_expr[expPos]))
                {
                    _pos = expPos;
                    while (_pos < _expr.Length && char.IsDigit(_expr[_pos]))
                        _pos++;
                }
            }
            string numStr = _expr[start.._pos];
            if (!double.TryParse(numStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double num))
                throw new FormatException($"无效数字: {numStr}");
            return num;
        }

        if (char.IsLetter(c))
        {
            // 1. 优先按最长前缀匹配已知函数（支持 sin^2(x)、log(b,x)、mod(x,2)、min/max 及省略括号简写）
            foreach (string fn in KnownFunctions)
            {
                if (_pos + fn.Length <= _expr.Length &&
                    string.Compare(_expr, _pos, fn, 0, fn.Length, StringComparison.Ordinal) == 0)
                {
                    int afterFn = _pos + fn.Length;
                    if (afterFn < _expr.Length)
                    {
                        _pos = afterFn;
                        double? fnPower = null;
                        if (_pos < _expr.Length && _expr[_pos] == '^')
                        {
                            _pos++;
                            fnPower = ParseUnary();
                        }

                        double res;
                        if (_pos < _expr.Length && _expr[_pos] == '(')
                        {
                            _pos++;
                            var args = new List<double> { ParseAddSub() };
                            while (_pos < _expr.Length && _expr[_pos] == ',')
                            {
                                _pos++;
                                args.Add(ParseAddSub());
                            }
                            if (_pos >= _expr.Length || _expr[_pos] != ')')
                                throw new FormatException($"函数 {fn} 缺少右括号 ')'");
                            _pos++;
                            res = args.Count == 1
                                ? EvalNamedFunction(fn, args[0])
                                : EvalMultiArgFunction(fn, args);
                        }
                        else
                        {
                            double arg = ParseFunctionImplicitArg();
                            res = EvalNamedFunction(fn, arg);
                        }

                        return fnPower.HasValue ? Math.Pow(res, fnPower.Value) : res;
                    }
                }
            }

            // 2. 匹配常量与自变量（按前缀支持 pix、phix、taux、ex 等隐式乘法）
            if (_pos + 3 <= _expr.Length && string.Compare(_expr, _pos, "phi", 0, 3, StringComparison.Ordinal) == 0)
            {
                _pos += 3;
                return (1.0 + Math.Sqrt(5.0)) * 0.5;
            }
            if (_pos + 3 <= _expr.Length && string.Compare(_expr, _pos, "tau", 0, 3, StringComparison.Ordinal) == 0)
            {
                _pos += 3;
                return Math.PI * 2.0;
            }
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
