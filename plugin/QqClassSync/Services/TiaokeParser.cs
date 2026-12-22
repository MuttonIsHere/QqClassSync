using System.Text.RegularExpressions;
using QqClassSync.Models;

namespace QqClassSync.Services;

/// <summary>
/// 解析调课指令，支持一条消息里包含多条（批量）：
///   #调课 第3节 语文改数学，第5节 英语改物理
///   #调课 第1节和第2节都换成自习
///   #调课 第3节和第5节互换
///   #撤销调课 第3,5节
/// 触发词兼容常见说法（换课 / 改课 / 串课 / 调换 / 对调 / 互换 …），
/// 也支持不带触发词、但结构明确的「第3节数学换体育」。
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
    // 科目：不含空白与标点/数字，长度 1-10
    private const string Subject = @"[^\s，,。；;、:：!！?？0-9]{1,10}";
    // 老师前面的科目：不能吞进「老师/来/上/去/代」等动词字，避免把「体育老师来上」拆成 to=体育老师来
    private const string TeacherSubject = @"[^\s，,。；;、:：!！?？0-9老师来上去代请让由叫]{1,10}";
    // 变换动词：长词在前，避免「改上」只吃到「改」、「调换成」只吃到「调」
    private const string ChangeVerb = @"(?:调换成|调换为|改成|换成|改为|换为|调成|调为|改上|换上|变成|变为|改|换|调)";
    // 互换动词
    private const string SwapVerb = @"(?:互换一下|交换一下|对调一下|调换一下|互换位置|调换位置|换位置|换一换|换一下|互换课|交换课|换课|互换|交换|对调|调换|对换)";

    private static readonly Regex SinglePattern = new(
        $@"(?<date>{Date})?\s*(?<part>{Part})\s*第?\s*(?<lesson>{Num})\s*节[\s:：]*(?:课)?\s*(?:的)?\s*(?<from>{Subject})?\s*{ChangeVerb}\s*(?<to>{Subject})",
        RegexOptions.Compiled);

    // 「第3节上英语」：没有写改/换动词，只在有触发词或来源是正式通知（小橙看班）时启用，避免把随便一句课表描述当指令。
    private static readonly Regex AttendPattern = new(
        $@"(?<date>{Date})?\s*(?<part>{Part})\s*第?\s*(?<lesson>{Num})\s*节\s*(?:课)?\s*(?:的)?\s*(?<from>{Subject})?\s*(?:改上|换上|就上|直接上|(?<![不没])上)\s*(?<to>{Subject})",
        RegexOptions.Compiled);

    // 「第3节由/让/请/叫 数学老师来上」
    private static readonly Regex TeacherByPattern = new(
        $@"(?<date>{Date})?\s*(?<part>{Part})\s*第?\s*(?<lesson>{Num})\s*节\s*(?:课)?\s*(?:的)?\s*(?<from>{Subject})?\s*(?:改|换|调)?(?:由|让|请|叫)\s*(?<to>{TeacherSubject})\s*(?:老师|教师)?\s*(?:来|去|代|代课|代上)?上(?:课)?",
        RegexOptions.Compiled);

    // 「第3节数学课体育老师来上」/「第3节体育老师来上」（没有由/让）
    private static readonly Regex TeacherDirectPattern = new(
        $@"(?<date>{Date})?\s*(?<part>{Part})\s*第?\s*(?<lesson>{Num})\s*节\s*(?:课)?\s*(?:的)?\s*(?:(?<from>{TeacherSubject})\s*课\s*)?(?<to>{TeacherSubject})\s*(?:老师|教师)\s*(?:来|去|代|代课|代上)?上(?:课)?",
        RegexOptions.Compiled);

    private static readonly Regex PairSamePattern = new(
        $@"(?<date>{Date})?\s*(?<part>{Part})\s*第?\s*(?<a>{Num})\s*节\s*(?:和|与|跟|、|及)\s*第?\s*(?<b>{Num})\s*节\s*(?:都|一起|全部|均|全)?\s*{ChangeVerb}\s*(?<to>{Subject})",
        RegexOptions.Compiled);

    private static readonly Regex SwapPattern = new(
        $@"(?<date>{Date})?\s*(?<partA>{Part})\s*第?\s*(?<a>{Num})\s*节\s*(?:的)?(?:[^\s，,。；;、:：!！?？0-9和与跟]{{1,8}}?)?\s*(?:课)?\s*(?:和|与|跟|、)\s*(?<partB>{Part})\s*第?\s*(?<b>{Num})\s*节\s*(?:的)?(?:[^\s，,。；;、:：!！?？0-9和与跟]{{1,8}}?)?\s*(?:课)?\s*{SwapVerb}",
        RegexOptions.Compiled);

    // 「体育课改英语」：没有节次的纯文本兜底，执行前由本地课表反查唯一节次；
    // 只在命中触发词、或整句结构明确时才会走到这里，避免把闲聊里的「作业改成…」当成指令。
    private static readonly Regex SubjectOnlyPattern = new(
        $@"^(?<from>{Subject})\s*(?:课|课程|老师)?\s*(?:上不了|不上了|有事|临时有事|来不了|请假)?\s*{ChangeVerb}\s*(?<to>{Subject})\s*(?:课|课程)?$",
        RegexOptions.Compiled);

    // 「体育课不上了，改上英语 / 上英语 / 让数学老师上」第二段只有动作 + 新科目，原科目从上一段继承。
    private static readonly Regex SubjectVerbOnlyPattern = new(
        $@"^(?:那就|那|就)?\s*(?:{ChangeVerb}|上)\s*(?<to>{Subject})\s*(?:课|课程)?$",
        RegexOptions.Compiled);

    private static readonly Regex PendingTeacherPattern = new(
        $@"^(?:那就|那|就)?\s*(?:改|换|调)?(?:由|让|请|叫)\s*(?<to>{TeacherSubject})\s*(?:老师|教师)?\s*(?:来|去|代|代课|代上)?上(?:课)?$",
        RegexOptions.Compiled);

    private static readonly Regex PendingDirectTeacherPattern = new(
        $@"^(?:那就|那|就)?\s*(?<to>{TeacherSubject})\s*(?:老师|教师)\s*(?:来|去|代|代课|代上)?上(?:课)?$",
        RegexOptions.Compiled);

    // 单独一段「体育老师下午有事 / 第3节数学不上了 / 体育课不上了」：
    // 记住原科目（以及可选的节次/时段），供下一段「改上英语」继承。
    private static readonly Regex OrphanClausePattern = new(
        $@"^(?:第?\s*(?<lesson>{Num})\s*节\s*(?:的)?)?(?<from>{Subject})\s*(?:课|课程|老师)?\s*(?:上午|下午|中午|晚上|早上|今天|明天)?\s*(?:上不了|不上了|有事|临时有事|来不了|请假)\s*(?:了|啦)?$",
        RegexOptions.Compiled);

    // 只写了节次的一段（「第3节」/「明天下午第3节」），与下一段「数学改英语」合并成一条。
    private static readonly Regex LessonOnlyPattern = new(
        $@"^(?<date>{Date})?\s*(?<part>{Part})\s*第?\s*(?<lesson>{Num})\s*节$",
        RegexOptions.Compiled);

    // 是否有明确的节次参照（第3节 / 3节）。
    private static readonly Regex LessonRefPattern = new(
        $@"第?\s*{Num}\s*节",
        RegexOptions.Compiled);

    // 疑问/闲聊口吻：没有触发词时，宁可放过也不要把提问当指令。
    private static readonly Regex QuestionLikePattern = new(
        @"[?？]|什么|啥|哪一?节|怎么|为什么|是否|吗|呢",
        RegexOptions.Compiled);

    // 撤销后的节次列表：第3,5节 / 第3、5节 / 第3节和第5节
    private static readonly Regex UndoLessonsPattern = new(
        $@"第\s*(?<ns>{Num}(?:\s*[,，、和与]\s*{Num})*)\s*节",
        RegexOptions.Compiled);

    private static readonly Regex NumberSplitPattern = new(@"[,，、和与]", RegexOptions.Compiled);

    // 撤销指令的触发词。注意「#撤销调课」里并不包含「#调课」，所以要单独识别。
    private static readonly string[] UndoTokens =
    [
        "#撤销调课", "#取消调课", "#撤销换课", "#取消换课", "#撤销改课", "#取消改课",
        "撤销调课", "取消调课", "撤销换课", "取消换课", "撤销改课", "取消改课"
    ];

    // 待确认 AI 调课的操作词（只有存在待确认结果时才有意义）。
    private static readonly string[] ConfirmTokens = ["#确认", "#应用"];
    private static readonly string[] AcceptDropTokens = ["#放弃"];

    // 内置触发词：老师常用的调课说法，带不带 # 都认。配置里的关键词会额外叠加。
    private static readonly string[] BuiltInCommandTokens =
    [
        "#换一下课", "#调一下课", "#改一下课", "#串一下课",
        "#换课表", "#调课表", "#改课表", "#调换课", "#对调课", "#互换课",
        "#调课", "#换课", "#改课", "#串课", "#代课", "#互换", "#对调", "#调换", "#换课表",
        "换一下课", "调一下课", "改一下课", "串一下课", "换下课", "调下课", "改下课", "串下课",
        "换课表", "调课表", "改课表", "换课程", "调课程", "改课程", "换节课",
        "调换课", "对调课", "互换课", "调换一下", "对调一下", "互换一下",
        "换课", "调课", "改课", "串课", "代课", "对调", "调换", "互换"
    ];

    /// <summary>是否为「确认应用待处理调课」。</summary>
    public static bool IsConfirmText(string text) =>
        !string.IsNullOrWhiteSpace(text)
        && ConfirmTokens.Any(token => text.Contains(token, StringComparison.Ordinal));

    /// <summary>是否为「放弃待处理调课」。</summary>
    public static bool IsDropText(string text) =>
        !string.IsNullOrWhiteSpace(text)
        && AcceptDropTokens.Any(token => text.Contains(token, StringComparison.Ordinal));

    /// <summary>这条文本是否像是给我们插件的指令（决定要不要进解析流程）。</summary>
    /// <param name="allowLooseNaturalLanguage">
    /// 正式通知来源（小橙看班）允许更宽松的纯科目句（「体育改英语」），无需 #调课 或「第X节」；
    /// QQ 群聊保持严格，避免把「作业改成…」一类闲聊当调课。
    /// </param>
    public bool MentionsCommand(string text, string keyword, bool allowLooseNaturalLanguage = false)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var normalized = NormalizeWidth(text);
        if (IsConfirmText(normalized) || IsDropText(normalized))
        {
            return true;
        }

        if (UndoTokens.Any(token => normalized.Contains(token, StringComparison.Ordinal)))
        {
            return true;
        }

        if (FindTrigger(normalized, keyword) is not null)
        {
            return true;
        }

        if (LooksLikeStructuredCommand(normalized))
        {
            return true;
        }

        return allowLooseNaturalLanguage && LooksLikeLooseSubjectCommand(normalized);
    }

    /// <summary>
    /// 配置里的关键词可以是多个（用逗号/分号/斜杠/空格分隔）；始终叠加内置常见触发词。
    /// </summary>
    internal static IReadOnlyList<string> ResolveTriggerTokens(string? keyword)
    {
        var tokens = new List<string>();
        var raw = string.IsNullOrWhiteSpace(keyword) ? "#调课" : keyword;
        foreach (var part in raw.Split(
                     [',', '，', ';', '；', '/', '、', '|', '\n', '\r', ' ', '\u3000'],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            var token = NormalizeWidth(part.Trim());
            if (token.Length > 0 && !tokens.Contains(token, StringComparer.Ordinal))
            {
                tokens.Add(token);
            }
        }

        foreach (var token in BuiltInCommandTokens)
        {
            var normalized = NormalizeWidth(token);
            if (!tokens.Contains(normalized, StringComparer.Ordinal))
            {
                tokens.Add(normalized);
            }
        }

        return tokens;
    }

    /// <summary>解析调课 / 撤销指令，可能返回多条。</summary>
    public TiaokeParseResult Parse(string text, string keyword, bool allowLooseNaturalLanguage = false)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return TiaokeParseResult.Fail("消息内容为空");
        }

        var rawText = text.Trim();
        var normalized = NormalizeWidth(text);

        // 撤销优先：避免「#撤销调课」被当成普通调课处理。
        if (UndoTokens.FirstOrDefault(token => normalized.Contains(token, StringComparison.Ordinal)) is { } undoToken)
        {
            return ParseUndo(normalized, undoToken, rawText);
        }

        string payload;
        var trigger = FindTrigger(normalized, keyword);
        var triggerSpotted = trigger is not null;
        // 「第3节和第5节互换」里「互换」是动作词而不是前缀触发词：触发词若出现在节次之后，不当作前缀。
        if (trigger is { } early
            && LessonRefPattern.Match(normalized) is { Success: true } firstLesson
            && early.Index > firstLesson.Index)
        {
            trigger = null;
        }

        if (trigger is { } hit)
        {
            payload = normalized[(hit.Index + hit.Length)..];
        }
        else if (LooksLikeStructuredCommand(normalized))
        {
            // 没有触发词、但结构明确（如「第3节数学换体育」）：剥掉 QQ Toast 的「群聊 发送人：」前缀再解析。
            payload = StripToastPrefix(normalized);
        }
        else if (allowLooseNaturalLanguage && LooksLikeLooseSubjectCommand(normalized))
        {
            // 小橙看班的正式通知：允许「体育改英语」「下午体育课换成英语」这类没有节次、没有 #调课 的纯口语。
            payload = StripToastPrefix(normalized);
        }
        else
        {
            var shown = string.IsNullOrWhiteSpace(keyword) ? "#调课" : keyword;
            return TiaokeParseResult.Fail($"未找到关键词 {shown}");
        }

        var permitAttend = allowLooseNaturalLanguage || triggerSpotted;

        var segments = SplitSegments(payload);

        var commands = new List<TiaokeCommand>();
        string? unsupportedReason = null;
        PendingSubject pending = default;

        foreach (var segment in segments)
        {
            // 1) 两节互换：第3节和第5节互换。必须先于「两节一起换同一科」判断，
            //    否则「第3节和第5节换一下」会被前者误当成「都换成『一下』」。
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

                commands.Add(TiaokeCommand.Swap(a2, b2, rawText, swap.Groups["date"].Value.Trim()));
                pending = default;
                continue;
            }

            // 2) 两节一起换同一科目：第1节和第2节都换成自习
            var pairSame = PairSamePattern.Match(segment);
            if (pairSame.Success
                && ParseNumber(pairSame.Groups["a"].Value) is { } a1
                && ParseNumber(pairSame.Groups["b"].Value) is { } b1)
            {
                var to = CleanSubject(pairSame.Groups["to"].Value, isFrom: false);
                var part = pairSame.Groups["part"].Value.Trim();
                var date = pairSame.Groups["date"].Value.Trim();
                if (to.Length > 0)
                {
                    commands.Add(TiaokeCommand.Apply(a1, string.Empty, to, rawText, part, targetDate: date));
                    commands.Add(TiaokeCommand.Apply(b1, string.Empty, to, rawText, part, targetDate: date));
                    pending = default;
                    continue;
                }
            }

            // 3) 单节调课：第3节 语文改数学
            var single = SinglePattern.Match(segment);
            if (single.Success && ParseNumber(single.Groups["lesson"].Value) is { } lesson)
            {
                var from = CleanSubject(single.Groups["from"].Value, isFrom: true);
                var to = CleanSubject(single.Groups["to"].Value, isFrom: false);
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
                    rawText,
                    single.Groups["part"].Value.Trim(),
                    targetDate: single.Groups["date"].Value.Trim()));
                pending = default;
                continue;
            }

            // 3.1) 「第3节上英语」：只在有触发词 / 正式通知来源时启用，避免把平常描述当指令。
            if (permitAttend)
            {
                var attend = AttendPattern.Match(segment);
                if (attend.Success && ParseNumber(attend.Groups["lesson"].Value) is { } attendLesson)
                {
                    var from = CleanSubject(attend.Groups["from"].Value, isFrom: true);
                    var to = CleanSubject(attend.Groups["to"].Value, isFrom: false);
                    if (to.Length > 0 && !string.Equals(from, to, StringComparison.Ordinal))
                    {
                        commands.Add(TiaokeCommand.Apply(
                            attendLesson,
                            from,
                            to,
                            rawText,
                            attend.Groups["part"].Value.Trim(),
                            targetDate: attend.Groups["date"].Value.Trim()));
                        pending = default;
                        continue;
                    }
                }
            }

            // 3.2) 「第3节由/让数学老师来上」「第3节数学老师来上」
            var teacherBy = TeacherByPattern.Match(segment);
            if (teacherBy.Success && ParseNumber(teacherBy.Groups["lesson"].Value) is { } teacherLesson1)
            {
                var from = CleanSubject(teacherBy.Groups["from"].Value, isFrom: true);
                var to = StripTeacherSuffix(CleanSubject(teacherBy.Groups["to"].Value, isFrom: false));
                if (to.Length > 0 && !string.Equals(from, to, StringComparison.Ordinal))
                {
                    commands.Add(TiaokeCommand.Apply(
                        teacherLesson1,
                        from,
                        to,
                        rawText,
                        teacherBy.Groups["part"].Value.Trim(),
                        targetDate: teacherBy.Groups["date"].Value.Trim()));
                    pending = default;
                    continue;
                }
            }

            var teacherDirect = TeacherDirectPattern.Match(segment);
            if (teacherDirect.Success && ParseNumber(teacherDirect.Groups["lesson"].Value) is { } teacherLesson2)
            {
                var from = CleanSubject(teacherDirect.Groups["from"].Value, isFrom: true);
                var to = StripTeacherSuffix(CleanSubject(teacherDirect.Groups["to"].Value, isFrom: false));
                if (to.Length > 0 && !string.Equals(from, to, StringComparison.Ordinal))
                {
                    commands.Add(TiaokeCommand.Apply(
                        teacherLesson2,
                        from,
                        to,
                        rawText,
                        teacherDirect.Groups["part"].Value.Trim(),
                        targetDate: teacherDirect.Groups["date"].Value.Trim()));
                    pending = default;
                    continue;
                }
            }

            // 3.5) 「体育老师下午有事」「第3节数学不上了」：先记住上下文，下一段「改上英语」继承。
            var orphanSegment = segment;
            var orphanPart = StripLeadingTime(ref orphanSegment, out var orphanDate);
            if (OrphanClausePattern.Match(orphanSegment) is { Success: true } orphan)
            {
                var candidateFrom = CleanSubject(orphan.Groups["from"].Value, isFrom: true);
                if (candidateFrom.Length > 0)
                {
                    pending = new PendingSubject(
                        candidateFrom,
                        ParseNumber(orphan.Groups["lesson"].Value) ?? 0,
                        orphanPart,
                        orphanDate);
                    continue;
                }
            }

            if (!string.IsNullOrEmpty(pending.From))
            {
                var verbOnly = SubjectVerbOnlyPattern.Match(segment);
                string to = verbOnly.Success
                    ? CleanSubject(verbOnly.Groups["to"].Value, isFrom: false)
                    : string.Empty;
                if (to.Length == 0 && PendingTeacherPattern.Match(segment) is { Success: true } teacherPending)
                {
                    to = StripTeacherSuffix(CleanSubject(teacherPending.Groups["to"].Value, isFrom: false));
                }

                if (to.Length == 0 && PendingDirectTeacherPattern.Match(segment) is { Success: true } directPending)
                {
                    to = StripTeacherSuffix(CleanSubject(directPending.Groups["to"].Value, isFrom: false));
                }

                if (to.Length > 0 && !string.Equals(pending.From, to, StringComparison.Ordinal))
                {
                    var pendingDate = !string.IsNullOrEmpty(pending.Date)
                        ? pending.Date
                        : RelativeDateResolver.Extract(normalized) ?? string.Empty;
                    commands.Add(TiaokeCommand.Apply(
                        pending.Lesson,
                        pending.From,
                        to,
                        rawText,
                        pending.DayPart,
                        targetTime: pending.DayPart,
                        targetDate: pendingDate));
                    pending = default;
                    continue;
                }

                pending = default;
            }

            // 4) 纯文本兜底：只说科目、没说节次（「体育课改英语」）。
            //    节次交给执行层用当天课表反查；唯一命中自动执行，多个候选才反问。
            if (!LessonRefPattern.IsMatch(segment))
            {
                var subjectSegment = segment;
                var targetTime = StripLeadingTime(ref subjectSegment, out var dateToken);
                subjectSegment = StripTrailingChatter(StripLeadingFillers(StripLeadingAnnotations(subjectSegment)));
                var subjectOnly = SubjectOnlyPattern.Match(subjectSegment);
                if (subjectOnly.Success)
                {
                    var from = CleanSubject(subjectOnly.Groups["from"].Value, isFrom: true);
                    var to = CleanSubject(subjectOnly.Groups["to"].Value, isFrom: false);
                    if (from.Length > 0
                        && to.Length > 0
                        && !string.Equals(from, to, StringComparison.Ordinal))
                    {
                        commands.Add(TiaokeCommand.Apply(
                            0,
                            from,
                            to,
                            rawText,
                            targetTime: targetTime,
                            targetDate: dateToken));
                    }
                }
            }

            pending = default;
        }

        if (unsupportedReason is not null)
        {
            return TiaokeParseResult.Fail(unsupportedReason);
        }

        if (commands.Count == 0)
        {
            var shown = string.IsNullOrWhiteSpace(keyword) ? "#调课" : keyword;
            return TiaokeParseResult.Fail($"格式不符，应为「{shown} 第X节 原科目改新科目」，多条可用逗号分隔");
        }

        if (commands.Count > MaxCommandsPerMessage)
        {
            return TiaokeParseResult.Fail($"一条消息最多支持 {MaxCommandsPerMessage} 条调课指令");
        }

        return TiaokeParseResult.Ok(commands);
    }

    /// <summary>把一段 payload 切成多条指令；「第3节，数学改英语」这种被逗号断开的先合并。</summary>
    private static List<string> SplitSegments(string payload)
    {
        var parts = payload
            .Split(['，', ',', '；', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries)
            .Select(CleanSegment)
            .Where(s => s.Length > 0)
            .ToList();

        var merged = new List<string>();
        for (var i = 0; i < parts.Count; i++)
        {
            var current = parts[i];
            if (LessonOnlyPattern.IsMatch(current) && i + 1 < parts.Count && !LessonRefPattern.IsMatch(parts[i + 1]))
            {
                merged.Add(current + " " + parts[i + 1]);
                i++;
                continue;
            }

            if (LessonOnlyPattern.IsMatch(current)
                && merged.Count > 0
                && SubjectVerbOnlyPattern.IsMatch(merged[^1])
                && !LessonRefPattern.IsMatch(merged[^1]))
            {
                merged[^1] = current + " " + merged[^1];
                continue;
            }

            merged.Add(current);
        }

        return merged;
    }

    private static string CleanSegment(string segment)
    {
        var s = StripLeadingAnnotations(segment.Trim());
        s = s.TrimStart('：', ':', '-', '—', '–', '、');
        return StripTrailingChatter(s.Trim());
    }

    /// <summary>去掉开头的【班级通知】/[2班] 这类标注与「小橙看班通知：」前缀。</summary>
    private static string StripLeadingAnnotations(string value)
    {
        var text = value.TrimStart();
        while (text.Length >= 2)
        {
            var close = text[0] switch
            {
                '【' => '】',
                '[' => ']',
                '（' => '）',
                '(' => ')',
                _ => '\0',
            };
            if (close == '\0')
            {
                break;
            }

            var end = text.IndexOf(close, 1);
            if (end <= 0 || end > 24)
            {
                break;
            }

            text = text[(end + 1)..].TrimStart();
        }

        return StripToastPrefix(text);
    }

    /// <summary>去掉句末的客套尾巴（「…请知悉」「…谢谢」），便于纯口语科目句锚定匹配。</summary>
    private static string StripTrailingChatter(string value)
    {
        var punctuation = new[] { '。', '.', '!', '！', '~', '～', ' ', '\u3000', '，', ',', '、', '；', ';', '：', ':' };
        var text = value.Trim().TrimEnd(punctuation);
        string[] suffixes =
        [
            "请大家知悉", "收到请回复", "谢谢配合", "谢谢老师", "请知悉", "望周知", "请查收", "辛苦了", "谢谢"
        ];
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var suffix in suffixes)
            {
                if (text.Length > suffix.Length && text.EndsWith(suffix, StringComparison.Ordinal))
                {
                    text = text[..^suffix.Length].Trim().TrimEnd(punctuation);
                    changed = true;
                    break;
                }
            }
        }

        return text;
    }

    private static string StripTeacherSuffix(string value)
    {
        if (value.EndsWith("老师", StringComparison.Ordinal) && value.Length > 2)
        {
            return value[..^2].Trim();
        }

        if (value.EndsWith("教师", StringComparison.Ordinal) && value.Length > 2)
        {
            return value[..^2].Trim();
        }

        return value;
    }

    /// <summary>没触发词时，QQ Toast 一般带「群聊 李老师：」前缀；剥掉它再给锚定句式匹配。</summary>
    private static string StripToastPrefix(string text)
    {
        var colon = text.IndexOfAny(['：', ':']);
        if (colon > 0 && colon <= 28)
        {
            var prefix = text[..colon];
            if (!prefix.Contains('第') && !prefix.Contains('节'))
            {
                return text[(colon + 1)..].TrimStart();
            }
        }

        return text;
    }

    /// <summary>没有触发词时，只认「第X节 + 明确变换动词」的结构化指令；提问/闲聊一律放过。</summary>
    private static bool LooksLikeStructuredCommand(string normalizedText)
    {
        if (normalizedText.Length > 160 || QuestionLikePattern.IsMatch(normalizedText))
        {
            return false;
        }

        if (!LessonRefPattern.IsMatch(normalizedText))
        {
            return false;
        }

        return SinglePattern.IsMatch(normalizedText)
               || PairSamePattern.IsMatch(normalizedText)
               || SwapPattern.IsMatch(normalizedText)
               || TeacherByPattern.IsMatch(normalizedText)
               || TeacherDirectPattern.IsMatch(normalizedText);
    }

    /// <summary>
    /// 正式通知来源（小橙看班）的宽松口语判定：允许「体育改英语」「下午体育课换成英语」这类
    /// 没有节次、没有触发词的句子；QQ 群聊不启用，避免把「作业改成…」一类闲聊当调课。
    /// </summary>
    private static bool LooksLikeLooseSubjectCommand(string normalizedText)
    {
        if (normalizedText.Length > 160 || QuestionLikePattern.IsMatch(normalizedText))
        {
            return false;
        }

        var text = StripLeadingAnnotations(normalizedText);
        if (QuestionLikePattern.IsMatch(text))
        {
            return false;
        }

        StripLeadingTime(ref text, out _);
        text = StripTrailingChatter(StripLeadingFillers(StripLeadingAnnotations(text)));
        if (text.Length == 0)
        {
            return false;
        }

        return SubjectOnlyPattern.IsMatch(text)
               || AttendPattern.IsMatch(text)
               || TeacherByPattern.IsMatch(text)
               || TeacherDirectPattern.IsMatch(text);
    }

    private readonly record struct TriggerHit(int Index, int Length);

    /// <summary>「第3节数学不上了，改上体育」这类跨段指令里，从上一段继承的原科目与节次线索。</summary>
    private readonly record struct PendingSubject(string From, int Lesson, string DayPart, string Date);

    /// <summary>找触发词：支持用户在设置里配多个关键词、内置常见说法、# 与词之间带空格、全角＃。</summary>
    private static TriggerHit? FindTrigger(string normalizedText, string? keyword)
    {
        TriggerHit? best = null;
        foreach (var token in ResolveTriggerTokens(keyword))
        {
            if (token.Length == 0)
            {
                continue;
            }

            if (token[0] == '#')
            {
                var rest = token[1..];
                if (rest.Length == 0)
                {
                    continue;
                }

                var from = 0;
                while (from < normalizedText.Length)
                {
                    var hash = normalizedText.IndexOf('#', from);
                    if (hash < 0)
                    {
                        break;
                    }

                    var cursor = hash + 1;
                    while (cursor < normalizedText.Length && char.IsWhiteSpace(normalizedText[cursor]))
                    {
                        cursor++;
                    }

                    if (cursor + rest.Length <= normalizedText.Length
                        && string.CompareOrdinal(normalizedText, cursor, rest, 0, rest.Length) == 0)
                    {
                        Consider(hash, cursor + rest.Length - hash);
                        break;
                    }

                    from = hash + 1;
                }
            }
            else
            {
                var index = normalizedText.IndexOf(token, StringComparison.Ordinal);
                if (index >= 0)
                {
                    Consider(index, token.Length);
                }
            }
        }

        return best;

        void Consider(int index, int length)
        {
            if (best is null
                || index < best.Value.Index
                || (index == best.Value.Index && length > best.Value.Length))
            {
                best = new TriggerHit(index, length);
            }
        }
    }

    /// <summary>全角字符归一化（保持字符串长度不变，方便按索引切原文）。</summary>
    private static string NormalizeWidth(string value)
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

    /// <summary>去掉整句开头的客套/把字句（「请帮我把…」→「…」），只剥一层层前缀词。</summary>
    private static string StripLeadingFillers(string value)
    {
        var text = value.TrimStart();
        var fillers = new[] { "麻烦", "帮忙", "帮我", "给我", "请", "把", "将", "给" };
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var filler in fillers)
            {
                if (text.StartsWith(filler, StringComparison.Ordinal))
                {
                    text = text[filler.Length..].TrimStart();
                    changed = true;
                    break;
                }
            }
        }

        return text;
    }

    /// <summary>去掉「今天/明天」前缀，避免被当成科目名的一部分。</summary>
    private static string StripDayPrefix(string value) =>
        value.StartsWith("今天", StringComparison.Ordinal) ? value[2..]
        : value.StartsWith("明天", StringComparison.Ordinal) ? value[2..]
        : value;

    /// <summary>规整科目文本：去标点/语气词、去「课/课程/老师」后缀、去前导「的」。</summary>
    private static string CleanSubject(string? raw, bool isFrom)
    {
        var s = (raw ?? string.Empty).Trim().Trim(
            '：', ':', '，', ',', '。', '.', '；', ';', '、', ' ', '\u3000', '!', '！', '?', '？');
        while (s.Length > 0 && s[0] == '的')
        {
            s = s[1..].TrimStart();
        }

        const string particles = "吧啦了哦呀啊呗嘛呢";
        while (s.Length > 1 && particles.Contains(s[^1]))
        {
            s = s[..^1];
        }

        if (s.EndsWith("课程", StringComparison.Ordinal) && s.Length > 2)
        {
            s = s[..^2];
        }
        else if (s.EndsWith('课') && s.Length > 1)
        {
            s = s[..^1];
        }

        if (isFrom && s.EndsWith("老师", StringComparison.Ordinal) && s.Length > 2)
        {
            s = s[..^2];
        }

        s = s.Trim();
        if (s.Length == 0
            || s is "了" or "啦" or "吧" or "哦" or "呀" or "啊" or "呗" or "嘛" or "呢" or "不"
            || s.Contains("什么", StringComparison.Ordinal)
            || s.Contains("啥", StringComparison.Ordinal)
            || s.Contains("哪", StringComparison.Ordinal)
            || s.Contains("怎么", StringComparison.Ordinal)
            || s.Contains("为什么", StringComparison.Ordinal)
            || s.Contains("谁", StringComparison.Ordinal)
            || s.Contains("吗", StringComparison.Ordinal)
            || s.Contains("呢", StringComparison.Ordinal))
        {
            // 「第3节改成什么」「换成哪个」不是指令，别把疑问词当科目。
            return string.Empty;
        }

        return s;
    }

    /// <summary>
    /// 剥掉纯文本指令开头的日期/时间词：日期通过 <paramref name="dateToken"/> 返回，
    /// 返回值只保留时段（如「下午」），value 改成剩下的科目部分。
    /// </summary>
    private static string StripLeadingTime(ref string value, out string dateToken)
    {
        dateToken = string.Empty;
        var text = StripLeadingFillers(value.TrimStart());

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

    private static TiaokeParseResult ParseUndo(string normalizedText, string undoToken, string rawText)
    {
        var index = normalizedText.IndexOf(undoToken, StringComparison.Ordinal);
        var tail = normalizedText[(index + undoToken.Length)..];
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
            return TiaokeParseResult.Ok(TiaokeCommand.Undo(0, rawText, dateToken));
        }

        return TiaokeParseResult.Ok(distinct.Select(l => TiaokeCommand.Undo(l, rawText, dateToken)).ToList());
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
