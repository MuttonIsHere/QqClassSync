using System.Text.RegularExpressions;

namespace QqClassSync.Services;

/// <summary>
/// 自动识别失败时，是否弹「手动介入」按钮窗口的判定（纯函数，便于单测）。
///
/// 原则：
///   - 宁可多问一次，也不要把可能是调课的通知静默吞掉（正式通知来源，如小橙看班）；
///   - 但也不能让作业/校务通知全弹窗——只有文本看起来像调课（已命中触发词 / 意图词）或带调课线索时才弹；
///   - QQ 群聊里没命中触发词的闲聊不弹，避免打扰。
/// </summary>
public static class ManualFixPolicy
{
    // 「第3节」「第三节」「第 3 节课」「第３节」（会先做全角→半角归一）
    private static readonly Regex LessonRefPattern = new(
        @"第\s*[0-9一二两三四五六七八九十]{1,3}\s*节",
        RegexOptions.Compiled);

    // 小橙看班通知里常见、但不在意图词表里的调课线索词。
    private static readonly string[] ScheduleCues =
    [
        "换", "改", "调", "代课", "代上", "停课", "停上", "暂停", "补课", "请假",
        "有事", "来不了", "上不了", "不在", "外出", "出差", "教研", "培训", "开会", "自习"
    ];

    /// <summary>
    /// 这条「没识别出来」的消息要不要弹手动介入窗口：
    ///   - 任何来源：已经命中触发词（mentionsCommand）或像调课意图（looksLikeIntent）→ 弹；
    ///   - 仅外部正式通知（小橙看班）：带节次线索或调课线索词 → 弹（即使 AI 未配置 / 识别失败）；
    ///   - QQ 闲聊不命中触发词 → 不弹。
    /// </summary>
    public static bool ShouldOfferManualFix(
        string? text,
        bool isExternal,
        bool mentionsCommand,
        bool looksLikeIntent)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        if (mentionsCommand || looksLikeIntent)
        {
            return true;
        }

        if (!isExternal)
        {
            return false;
        }

        var normalized = NormalizeWidth(text);
        if (LessonRefPattern.IsMatch(normalized))
        {
            return true;
        }

        return ScheduleCues.Any(cue => normalized.Contains(cue, StringComparison.Ordinal));
    }

    /// <summary>全角 ＃／数字／字母 → 半角（与解析器同口径，避免各自一套归一化）。</summary>
    public static string NormalizeWidth(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var chars = value.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            var ch = chars[i];
            if (ch == '＃')
            {
                chars[i] = '#';
            }
            else if (ch is >= '０' and <= '９')
            {
                chars[i] = (char)('0' + (ch - '０'));
            }
            else if (ch is >= 'Ａ' and <= 'Ｚ')
            {
                chars[i] = (char)('A' + (ch - 'Ａ'));
            }
            else if (ch is >= 'ａ' and <= 'ｚ')
            {
                chars[i] = (char)('a' + (ch - 'ａ'));
            }
        }

        return new string(chars);
    }
}
