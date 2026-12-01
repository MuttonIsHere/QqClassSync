using System.Text.RegularExpressions;
using QqClassSync.Models;

namespace QqClassSync.Services;

/// <summary>
/// 解析调课指令，支持一条消息里包含多条（批量）：
///   #调课 第3节 语文改数学，第5节 英语改物理
///   #调课 第1节和第2节都换成自习
///   #调课 第3节和第5节互换
///   #撤销调课 第3,5节
/// </summary>
public sealed class TiaokeParser
{
    private const int MaxCommandsPerMessage = 10;

    // 节次：阿拉伯/中文数字
    private const string Num = @"[0-9零〇一二两三四五六七八九十百]{1,3}";
    // 时段限定：上午/下午/中午/晚上（可省略）
    private const string Part = @"(?:上午|下午|中午|晚上|早上)?";
    // 日期：今天/明天/后天/下周一/12月5日（可省略）
    private const string Date = @"(?:" + RelativeDateResolver.TokenPattern + @")";
    // 科目：不含空白与标点/数字，长度 1-8
    private const string Subject = @"[^\s，,。；;、:：!！?？0-9]{1,8}";

    private static readonly Regex SinglePattern = new(
        $@"(?<date>{Date})?\s*(?<part>{Part})\s*第\s*(?<lesson>{Num})\s*节\s*(?<from>{Subject})?\s*(?:改成|换成|改为|换为|调成|改|换)\s*(?<to>{Subject})",
        RegexOptions.Compiled);

    private static readonly Regex PairSamePattern = new(
        $@"(?<date>{Date})?\s*(?<part>{Part})\s*第\s*(?<a>{Num})\s*节\s*(?:和|与|跟|、)\s*第\s*(?<b>{Num})\s*节\s*(?:都|一起|全部|均)?\s*(?:改成|换成|改为|换为|调成|改|换)\s*(?<to>{Subject})",
        RegexOptions.Compiled);

    private static readonly Regex SwapPattern = new(
        $@"(?<date>{Date})?\s*(?<partA>{Part})\s*第\s*(?<a>{Num})\s*节\s*(?:和|与|跟)\s*(?<partB>{Part})\s*第\s*(?<b>{Num})\s*节\s*(?:互换|交换|对调)",
        RegexOptions.Compiled);

    // 「体育课改英语」：没有节次的纯文本兜底，执行前由本地课表反查唯一节次；
    // 只有明确带 #调课 的消息才会走到这里，避免把闲聊里的「作业改成…」当成指令。
    private static readonly Regex SubjectOnlyPattern = new(
        $@"^(?:今天|明天|后天|下周[一二三四五六日天])?\s*(?<from>{Subject})\s*(?:课|老师)?\s*(?:上不了|不上了|有事|临时有事)?\s*(?:改成|换成|改为|换为|调成|改|换)\s*(?<to>{Subject})\s*(?:课)?$",
        RegexOptions.Compiled);

    // 撤销后的节次列表：第3,5节 / 第3、5节 / 第3节和第5节
    private static readonly Regex UndoLessonsPattern = new(
        $@"第\s*(?<ns>{Num}(?:\s*[,，、和与]\s*{Num})*)\s*节",
        RegexOptions.Compiled);

    private static readonly Regex NumberSplitPattern = new(@"[,，、和与]", RegexOptions.Compiled);

    // 撤销指令的触发词。注意「#撤销调课」里并不包含「#调课」，所以要单独识别。
    private static readonly string[] UndoTokens = ["#撤销调课", "#取消调课", "撤销调课", "取消调课", "撤销换课"];

    // 待确认 AI 调课的操作词（只有存在待确认结果时才有意义）。
    private static readonly string[] ConfirmTokens = ["#确认", "#应用"];
    private static readonly string[] AcceptDropTokens = ["#放弃"];

    /// <summary>是否为「确认应用待处理调课」。</summary>
    public static bool IsConfirmText(string text) =>
        !string.IsNullOrWhiteSpace(text)
        && ConfirmTokens.Any(token => text.Contains(token, StringComparison.Ordinal));

    /// <summary>是否为「放弃待处理调课」。</summary>
    public static bool IsDropText(string text) =>
        !string.IsNullOrWhiteSpace(text)
        && AcceptDropTokens.Any(token => text.Contains(token, StringComparison.Ordinal));

    /// <summary>这条文本是否像是给我们插件的指令（决定要不要进解析流程）。</summary>
    public bool MentionsCommand(string text, string keyword)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(keyword) && text.Contains(keyword, StringComparison.Ordinal))
        {
            return true;
        }

        if (IsConfirmText(text) || IsDropText(text))
        {
            return true;
        }

        return UndoTokens.Any(token => text.Contains(token, StringComparison.Ordinal));
    }

    /// <summary>解析调课 / 撤销指令，可能返回多条。</summary>
    public TiaokeParseResult Parse(string text, string keyword)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return TiaokeParseResult.Fail("消息内容为空");
        }

        // 撤销优先：避免「#撤销调课」被当成普通调课处理。
        if (UndoTokens.FirstOrDefault(token => text.Contains(token, StringComparison.Ordinal)) is { } undoToken)
        {
            return ParseUndo(text, undoToken);
        }

        var index = text.IndexOf(keyword, StringComparison.Ordinal);
        if (index < 0)
        {
            return TiaokeParseResult.Fail($"未找到关键词 {keyword}");
        }

        var payload = text[(index + keyword.Length)..];
        var segments = payload.Split(['，', ',', '；', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries);

        var commands = new List<TiaokeCommand>();
        string? unsupportedReason = null;
        foreach (var rawSegment in segments)
        {
            var segment = rawSegment.Trim();
            if (segment.Length == 0)
            {
                continue;
            }

            // 1) 两节一起换同一科目：第1节和第2节都换成自习
            var pairSame = PairSamePattern.Match(segment);
            if (pairSame.Success
                && ParseNumber(pairSame.Groups["a"].Value) is { } a1
                && ParseNumber(pairSame.Groups["b"].Value) is { } b1)
            {
                var to = pairSame.Groups["to"].Value.Trim();
                var part = pairSame.Groups["part"].Value.Trim();
                var date = pairSame.Groups["date"].Value.Trim();
                commands.Add(TiaokeCommand.Apply(a1, string.Empty, to, text.Trim(), part, targetDate: date));
                commands.Add(TiaokeCommand.Apply(b1, string.Empty, to, text.Trim(), part, targetDate: date));
                continue;
            }

            // 2) 两节互换：第3节和第5节互换
            var swap = SwapPattern.Match(segment);
            if (swap.Success
                && ParseNumber(swap.Groups["a"].Value) is { } a2
                && ParseNumber(swap.Groups["b"].Value) is { } b2)
            {
                // 「上午第3节和下午第5节互换」需要把两个时段分别换算，单独一次 Swap 表达不了；
                // 宁可拒绝，也不要把全天第 3/5 节改错。
                var partA = swap.Groups["partA"].Value.Trim();
                var partB = swap.Groups["partB"].Value.Trim();
                if (partA.Length > 0 || partB.Length > 0)
                {
                    unsupportedReason = "互换暂不支持「上午/下午」限定，请直接写全天第几节（如：#调课 第3节和第5节互换）";
                    continue;
                }

                commands.Add(TiaokeCommand.Swap(a2, b2, text.Trim(), swap.Groups["date"].Value.Trim()));
                continue;
            }

            // 3) 单节调课：第3节 语文改数学
            var single = SinglePattern.Match(segment);
            if (single.Success && ParseNumber(single.Groups["lesson"].Value) is { } lesson)
            {
                var from = single.Groups["from"].Value.Trim();
                var to = single.Groups["to"].Value.Trim();
                if (to.Length == 0)
                {
                    continue;
                }

                if (string.Equals(from, to, StringComparison.Ordinal))
                {
                    continue;
                }

                commands.Add(TiaokeCommand.Apply(
                    lesson,
                    from,
                    to,
                    text.Trim(),
                    single.Groups["part"].Value.Trim(),
                    targetDate: single.Groups["date"].Value.Trim()));
                continue;
            }

            // 4) 纯文本兜底：只说科目、没说节次（「体育课改英语」）。
            //    只有明确带关键词的消息才走这里，节次交给执行层用当天课表反查。
            if (!segment.Contains('节') && text.Contains(keyword, StringComparison.Ordinal))
            {
                var subjectSegment = segment;
                var targetTime = StripLeadingTime(ref subjectSegment, out var dateToken);
                var subjectOnly = SubjectOnlyPattern.Match(subjectSegment);
                if (subjectOnly.Success)
                {
                    var from = StripSubjectSuffix(StripDayPrefix(subjectOnly.Groups["from"].Value.Trim()));
                    var to = StripSubjectSuffix(StripDayPrefix(subjectOnly.Groups["to"].Value.Trim()));
                    if (from.Length > 0
                        && to.Length > 0
                        && !string.Equals(from, to, StringComparison.Ordinal))
                    {
                        commands.Add(TiaokeCommand.Apply(
                            0,
                            from,
                            to,
                            text.Trim(),
                            targetTime: targetTime,
                            targetDate: dateToken));
                    }
                }
            }
        }

        if (unsupportedReason is not null)
        {
            return TiaokeParseResult.Fail(unsupportedReason);
        }

        if (commands.Count == 0)
        {
            return TiaokeParseResult.Fail("格式不符，应为「#调课 第X节 原科目改新科目」，多条可用逗号分隔");
        }

        if (commands.Count > MaxCommandsPerMessage)
        {
            return TiaokeParseResult.Fail($"一条消息最多支持 {MaxCommandsPerMessage} 条调课指令");
        }

        return TiaokeParseResult.Ok(commands);
    }

    /// <summary>去掉「今天/明天」前缀，避免被当成科目名的一部分。</summary>
    private static string StripDayPrefix(string value) =>
        value.StartsWith("今天", StringComparison.Ordinal) ? value[2..]
        : value.StartsWith("明天", StringComparison.Ordinal) ? value[2..]
        : value;

    /// <summary>去掉纯文本里的「课/老师」后缀（「体育课」→「体育」），避免进匹配时多一个字。</summary>
    private static string StripSubjectSuffix(string value)
    {
        if (value.EndsWith("老师", StringComparison.Ordinal) && value.Length > 2)
        {
            return value[..^2];
        }

        return value.EndsWith('课') && value.Length > 1 ? value[..^1] : value;
    }

    /// <summary>
    /// 剥掉纯文本指令开头的日期/时间词：日期通过 <paramref name="dateToken"/> 返回，
    /// 返回值只保留时段（如「下午」），value 改成剩下的科目部分。
    /// </summary>
    private static string StripLeadingTime(ref string value, out string dateToken)
    {
        dateToken = string.Empty;
        var text = value.TrimStart();

        // 日期词只在开头才算数，避免把科目名里的字当成日期。
        if (RelativeDateResolver.Extract(text) is { } matchedDate
            && text.StartsWith(matchedDate, StringComparison.Ordinal))
        {
            dateToken = matchedDate;
            text = text[matchedDate.Length..].TrimStart();
        }

        if (text.StartsWith("今天", StringComparison.Ordinal))
        {
            text = text[2..].TrimStart();
        }

        foreach (var (token, canonical) in new[]
                 {
                     ("上午", "上午"), ("早上", "上午"), ("中午", "中午"),
                     ("下午", "下午"), ("晚上", "晚上")
                 })
        {
            if (text.StartsWith(token, StringComparison.Ordinal))
            {
                value = text[token.Length..].TrimStart();
                return canonical;
            }
        }

        value = text;
        return string.Empty;
    }

    private static TiaokeParseResult ParseUndo(string text, string undoToken)
    {
        var tail = text[(text.IndexOf(undoToken, StringComparison.Ordinal) + undoToken.Length)..];
        var dateToken = RelativeDateResolver.Extract(tail) ?? string.Empty;

        var lessons = new List<int>();
        foreach (Match match in UndoLessonsPattern.Matches(tail))
        {
            foreach (var part in NumberSplitPattern.Split(match.Groups["ns"].Value))
            {
                if (ParseNumber(part) is { } lesson && lesson > 0)
                {
                    lessons.Add(lesson);
                }
            }
        }

        var distinct = lessons.Distinct().OrderBy(x => x).ToList();
        if (distinct.Count == 0)
        {
            return TiaokeParseResult.Ok(TiaokeCommand.Undo(0, text.Trim(), dateToken));
        }

        return TiaokeParseResult.Ok(distinct.Select(l => TiaokeCommand.Undo(l, text.Trim(), dateToken)).ToList());
    }

    /// <summary>支持阿拉伯数字与中文数字（一、二、两、十、十二、二十等）。</summary>
    internal static int? ParseNumber(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        if (int.TryParse(raw, out var arabic))
        {
            return arabic;
        }

        var result = 0;
        var current = 0;
        foreach (var ch in raw)
        {
            switch (ch)
            {
                case '十':
                    result += (current == 0 ? 1 : current) * 10;
                    current = 0;
                    break;
                case '百':
                    result += (current == 0 ? 1 : current) * 100;
                    current = 0;
                    break;
                case '零' or '〇':
                    break;
                default:
                    var digit = ch switch
                    {
                        '一' => 1,
                        '二' or '两' => 2,
                        '三' => 3,
                        '四' => 4,
                        '五' => 5,
                        '六' => 6,
                        '七' => 7,
                        '八' => 8,
                        '九' => 9,
                        _ => -1
                    };
                    if (digit < 0)
                    {
                        return null;
                    }

                    current = digit;
                    break;
            }
        }

        return result + current;
    }
}
