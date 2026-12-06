using System.Text;
using System.Text.RegularExpressions;

namespace CadTranslate;

/// <summary>
/// AutoCAD MText / DBText / Dimension 控制码与特殊符号无损保护器。
/// 严格区分带分号参数的控制码（如 \fSimSun;、\H0.7x;、\pi-2,l2;）与无参数单字符转义（如 \P、\L、\l、\~、\\），
/// 彻底避免误吞多行正文；并合并相邻格式码以降低模型占位符丢损率。
/// </summary>
public static class MTextFormatProtector
{
    public const string TokenPrefix = "[[CAD_FMT_";

    private static readonly Regex FieldExpression = new("%<.*?>%", RegexOptions.Compiled | RegexOptions.Singleline);
    private static readonly Regex StackCode = new(@"\\S[^;{}]*;", RegexOptions.Compiled);

    // MText 完整控制码：
    // 1. 转义字面字符：\\ \{ \}
    // 2. Unicode / MIF 编码：\U+XXXX、\M+nXXXX
    // 3. 带分号参数的格式码：\A \a \C \c \F \f \H \h \p \Q \q \T \t \W \w（必须以 ; 结束，不跨花括号）
    // 4. 无参数单字符格式开关与断行：\P \N \L \l \O \o \K \k \~
    // 5. CAD %% 符号控制码：%%c %%d %%p %%u %%o %%k %%130 等
    // 6. MText 格式分组花括号：{ }
    private static readonly Regex MTextTokenRegex = new(
        @"\\\\|\\\{|\\\}|\\[Uu]\+[0-9A-Fa-f]{4}|\\[Mm]\+[1-5][0-9A-Fa-f]{4}|\\(?:[AaCcFfHhQqTtWw]|p)[^;{}]*;|\\[PNLlOoKk~]|%%(?:[cCdDpPoOuUkK]|[0-9]{3})|[{}]",
        RegexOptions.Compiled);

    // DBText / 普通单行属性仅保护 CAD %% 符号和 \U+XXXX 编码，不把普通花括号当 MText 分组。
    private static readonly Regex PlainTextTokenRegex = new(
        @"\\[Uu]\+[0-9A-Fa-f]{4}|\\[Mm]\+[1-5][0-9A-Fa-f]{4}|%%(?:[cCdDpPoOuUkK]|[0-9]{3})",
        RegexOptions.Compiled);

    // Dimension 附注额外保护 <> 自动测量值占位符。
    private static readonly Regex DimensionTokenRegex = new(
        @"<>|\\\\|\\\{|\\\}|\\[Uu]\+[0-9A-Fa-f]{4}|\\[Mm]\+[1-5][0-9A-Fa-f]{4}|\\(?:[AaCcFfHhQqTtWw]|p)[^;{}]*;|\\[PNLlOoKk~]|%%(?:[cCdDpPoOuUkK]|[0-9]{3})|[{}]",
        RegexOptions.Compiled);

    private static readonly Regex UnicodeOrMifRegex = new(
        @"^(\\[Uu]\+[0-9A-Fa-f]{4}|\\[Mm]\+[1-5][0-9A-Fa-f]{4})",
        RegexOptions.Compiled);

    private static readonly Regex RestoreTokenRegex = new(@"\[\[CAD_FMT_\d{4}\]\]", RegexOptions.Compiled);

    public static bool HasUnsupportedSyntax(string content)
    {
        if (string.IsNullOrEmpty(content))
        {
            return false;
        }

        return FieldExpression.IsMatch(content) || StackCode.IsMatch(content);
    }

    /// <summary>
    /// 将单行 DBText 纯文本安全转义为 MText 内容：
    /// 转义字面花括号与孤立反斜杠，但保留 \U+XXXX / \M+nXXXX 与 %%c/%%d/%%p 等 CAD 工程符号。
    /// </summary>
    public static string EscapePlainTextForMText(string plainText)
    {
        if (string.IsNullOrEmpty(plainText))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(plainText.Length + 8);
        for (var i = 0; i < plainText.Length; i++)
        {
            var ch = plainText[i];
            if (ch == '{')
            {
                sb.Append(@"\{");
            }
            else if (ch == '}')
            {
                sb.Append(@"\}");
            }
            else if (ch == '\\')
            {
                var slice = plainText.Substring(i);
                var unicodeMatch = UnicodeOrMifRegex.Match(slice);
                if (unicodeMatch.Success)
                {
                    sb.Append(unicodeMatch.Value);
                    i += unicodeMatch.Length - 1;
                }
                else
                {
                    sb.Append(@"\\");
                }
            }
            else
            {
                sb.Append(ch);
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// 判断 MText 内容中的格式分组花括号是否平衡（忽略已转义的 \{ \} 与 \\）。
    /// 用于在外层再包一层 {\H…x;…} 之前确认不会破坏原有分组结构。
    /// </summary>
    public static bool HasBalancedBraces(string content)
    {
        if (string.IsNullOrEmpty(content))
        {
            return true;
        }

        var depth = 0;
        for (var i = 0; i < content.Length; i++)
        {
            var ch = content[i];
            if (ch == '\\' && i + 1 < content.Length)
            {
                i++; // 跳过转义字符（\{ \} \\ 以及 \P 等控制码的首字母）
                continue;
            }

            if (ch == '{')
            {
                depth++;
            }
            else if (ch == '}')
            {
                depth--;
                if (depth < 0) return false;
            }
        }

        return depth == 0;
    }

    public static (string Text, IReadOnlyDictionary<string, string> Tokens) Protect(
        string content,
        bool isMText = true,
        bool isDimension = false)
    {
        var tokens = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(content))
        {
            return (content ?? string.Empty, tokens);
        }

        var regex = isDimension
            ? DimensionTokenRegex
            : isMText ? MTextTokenRegex : PlainTextTokenRegex;

        var matches = regex.Matches(content);
        if (matches.Count == 0)
        {
            return (content, tokens);
        }

        var builder = new StringBuilder(content.Length + matches.Count * 16);
        var cursor = 0;
        var tokenIndex = 0;
        var i = 0;

        while (i < matches.Count)
        {
            var match = matches[i];
            if (match.Index > cursor)
            {
                builder.Append(content, cursor, match.Index - cursor);
            }

            // 将紧邻的非断行格式码（例如 {\fSimSun|b0|i0;\H0.8x;）合并为一个占位符，
            // 同时保持 \P / \N 断行符与 <> 尺寸测量符独立，便于模型理解断行与测量值位置。
            var runStart = match.Index;
            var runEnd = match.Index + match.Length;
            var isStandalone = IsStandaloneControl(match.Value);

            if (!isStandalone)
            {
                while (i + 1 < matches.Count &&
                       matches[i + 1].Index == runEnd &&
                       !IsStandaloneControl(matches[i + 1].Value))
                {
                    i++;
                    runEnd = matches[i].Index + matches[i].Length;
                }
            }

            var rawSlice = content.Substring(runStart, runEnd - runStart);
            var token = CreateUniqueToken(content, ref tokenIndex);
            tokens[token] = rawSlice;
            builder.Append(token);

            cursor = runEnd;
            i++;
        }

        if (cursor < content.Length)
        {
            builder.Append(content, cursor, content.Length - cursor);
        }

        return (builder.ToString(), tokens);
    }

    public static string StripForAnalysis(string content, bool isMText = true)
    {
        if (string.IsNullOrEmpty(content))
        {
            return string.Empty;
        }

        var text = content;
        if (isMText)
        {
            // 单次正则回调同时处理转义字符 \\、\{、\} 与 \P/\N/\~，避免先把 C:\\Projects 里的 \\P 误当换行符破坏
            text = MTextTokenRegex.Replace(text, match =>
            {
                return match.Value switch
                {
                    @"\\" => "\\",
                    @"\{" => "{",
                    @"\}" => "}",
                    @"\P" => "\n",
                    @"\N" => "\n",
                    @"\~" => " ",
                    _ => string.Empty
                };
            });
        }
        else
        {
            text = PlainTextTokenRegex.Replace(text, string.Empty);
        }

        text = text.Replace("<>", " ");
        return text.Trim();
    }

    public static bool TryRestore(
        string translated,
        IReadOnlyDictionary<string, string> tokens,
        out string restored,
        out string? error)
    {
        restored = translated;
        error = null;

        if (tokens.Count == 0)
        {
            if (RuntimeCompatibility.Contains(restored, TokenPrefix, StringComparison.Ordinal))
            {
                error = "译文中存在模型幻觉生成的无效格式标记。";
                return false;
            }
            return true;
        }

        foreach (var pair in tokens)
        {
            var token = pair.Key;
            var firstIdx = restored.IndexOf(token, StringComparison.Ordinal);
            if (firstIdx < 0)
            {
                error = $"格式标记缺失：{token}";
                return false;
            }

            // 含花括号分组的格式占位符绝不允许被大模型重复输出，否则会破坏 MText 花括号平衡
            if ((pair.Value.IndexOf('{') >= 0 || pair.Value.IndexOf('}') >= 0) &&
                restored.IndexOf(token, firstIdx + token.Length, StringComparison.Ordinal) >= 0)
            {
                error = $"格式分组标记被重复输出：{token}";
                return false;
            }
        }

        // 单次正则替换，避免某占位符恢复后的内容意外匹配其他占位符。
        restored = RestoreTokenRegex.Replace(restored, match =>
            tokens.TryGetValue(match.Value, out var original) ? original : match.Value);

        if (RuntimeCompatibility.Contains(restored, TokenPrefix, StringComparison.Ordinal))
        {
            error = "存在无法恢复的格式标记。";
            return false;
        }

        return true;
    }

    // 保持断行符、尺寸测量符与可见符号（%%c/%%d/%%p/%%13x）独立成令牌，不与花括号 {} 融合，避免诱发模型重复输出 ±/Ø 或打乱括号配对
    private static bool IsStandaloneControl(string value) =>
        value is @"\P" or @"\N" or "<>" or @"\~" ||
        value.Equals("%%c", StringComparison.OrdinalIgnoreCase) ||
        value.Equals("%%d", StringComparison.OrdinalIgnoreCase) ||
        value.Equals("%%p", StringComparison.OrdinalIgnoreCase) ||
        (value.Length == 5 && value.StartsWith("%%13", StringComparison.Ordinal));

    private static string CreateUniqueToken(string content, ref int index)
    {
        while (true)
        {
            var token = $"{TokenPrefix}{index++:D4}]]";
            if (!RuntimeCompatibility.Contains(content, token, StringComparison.Ordinal))
            {
                return token;
            }
        }
    }
}
