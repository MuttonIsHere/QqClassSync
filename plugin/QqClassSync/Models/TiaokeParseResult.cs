namespace QqClassSync.Models;

/// <summary>调课指令类型。</summary>
public enum TiaokeCommandKind
{
    /// <summary>「第X节 A改B」：把第 X 节换成新科目。</summary>
    Apply,

    /// <summary>「#撤销调课」：清除今天的临时层课表，恢复原课表。</summary>
    Undo,

    /// <summary>「第X节和第Y节互换」：两节科目对调。</summary>
    Swap
}

/// <summary>
/// 一条调课指令（批量指令由多条组成）。
/// </summary>
/// <param name="Kind">指令类型。</param>
/// <param name="Lesson">第几节课（1 起）。撤销指令里可能为 0（表示整天撤销）。</param>
/// <param name="FromSubject">原科目名（撤销/互换为空）。</param>
/// <param name="ToSubject">目标科目名（撤销/互换为空）。</param>
/// <param name="SwapWith">互换的对端节次（仅 Swap 有效）。</param>
/// <param name="RawText">原始消息文本，用于提醒和排查。</param>
/// <param name="DayPart">时段限定（上午/下午/中午/晚上，可为空）；执行前会换算成全天节次。</param>
/// <param name="TargetTime">AI 提取的模糊时间（如「下午」「今天」）；没有具体节次时用于本地反查。</param>
/// <param name="OriginalTeacher">AI 提取的原任课老师（如「体育老师」「王老师」）；用于反推科目。</param>
/// <param name="IsPreClass">是否指向前置占位行（课表第 1 行，开启前置偏移时才有意义）。</param>
/// <param name="TargetDate">目标日期的原始说法（今天/明天/下周一…）；空表示今天。</param>
public sealed record TiaokeCommand(
    TiaokeCommandKind Kind,
    int Lesson,
    string FromSubject,
    string ToSubject,
    int SwapWith = 0,
    string RawText = "",
    string DayPart = "",
    string TargetTime = "",
    string OriginalTeacher = "",
    bool IsPreClass = false,
    string TargetDate = "",
    string Quip = "")
{
    public static TiaokeCommand Apply(
        int lesson,
        string from,
        string to,
        string raw,
        string dayPart = "",
        string targetTime = "",
        string originalTeacher = "",
        bool isPreClass = false,
        string targetDate = "",
        string quip = "") =>
        new(TiaokeCommandKind.Apply, lesson, from, to, 0, raw, dayPart, targetTime, originalTeacher, isPreClass, targetDate, quip);

    public static TiaokeCommand Swap(int a, int b, string raw, string targetDate = "") =>
        new(TiaokeCommandKind.Swap, a, string.Empty, string.Empty, b, raw, TargetDate: targetDate);

    public static TiaokeCommand Undo(int lesson, string raw, string targetDate = "") =>
        new(TiaokeCommandKind.Undo, lesson, string.Empty, string.Empty, 0, raw, TargetDate: targetDate);

    /// <summary>日期前缀（今天/空 都返回空串）。</summary>
    private string DateLabel =>
        string.IsNullOrWhiteSpace(TargetDate) || TargetDate.Trim() is "今天" or "今日" or "今儿"
            ? string.Empty
            : TargetDate.Trim();

    /// <summary>给老师看的节次写法：带时段时显示「下午第2节」，前置行显示「前置课程」。</summary>
    public string LessonLabel
    {
        get
        {
            if (IsPreClass)
            {
                return DateLabel + "前置课程";
            }

            if (Lesson > 0)
            {
                var lesson = string.IsNullOrWhiteSpace(DayPart) ? $"第{Lesson}节" : $"{DayPart}第{Lesson}节";
                return DateLabel + lesson;
            }

            return string.IsNullOrWhiteSpace(TargetTime)
                ? DateLabel + "节次待定"
                : $"{DateLabel}{TargetTime}（节次待定）";
        }
    }

    public override string ToString() => Kind switch
    {
        TiaokeCommandKind.Undo => Lesson > 0 ? $"撤销调课（{DateLabel}第{Lesson}节）" : $"撤销{DateLabel}调课",
        TiaokeCommandKind.Swap => $"{DateLabel}第{Lesson}节 ↔ 第{SwapWith}节 互换",
        _ => $"{LessonLabel} {FromSubject}→{ToSubject}"
    };
}

/// <summary>候选节次：用于「今天有两节体育，您指哪一节」的反问。</summary>
public sealed record LessonCandidate(int Lesson, string SubjectName, string TimeLabel);

/// <summary>
/// 需要老师补充节次的请求：原样保留整批指令，老师回复 #确认 N 后替换对应节次再执行。
/// </summary>
public sealed record TiaokeClarification(
    string SubjectName,
    IReadOnlyList<LessonCandidate> Candidates,
    IReadOnlyList<TiaokeCommand> Commands,
    int CommandIndex,
    string DateLabel = "")
{
    /// <summary>生成反问文案；候选最多列 4 个，避免大屏刷屏。</summary>
    public string BuildQuestion()
    {
        var options = string.Join(
            " 或 ",
            Candidates.Take(4).Select(candidate => $"#确认 {candidate.Lesson}（{candidate.TimeLabel}）"));
        var subjectLabel = SubjectName.EndsWith('课') ? SubjectName : SubjectName + "课";
        var when = string.IsNullOrWhiteSpace(DateLabel) ? "今天的" : $"{DateLabel}的";
        return $"检测到调课意图，请问您是指{when}第几节{subjectLabel}？请回复：{options}";
    }
}

/// <summary>
/// 解析结果。支持一条消息里包含多条指令（批量调课）。
/// </summary>
public sealed record TiaokeParseResult(bool Success, IReadOnlyList<TiaokeCommand> Commands, string Reason)
{
    /// <summary>
    /// 是否必须让老师再确认一次（AI 置信度低 / 模型自报歧义时为 true）。
    /// 只是「建议确认」，真正的开关仍由设置页的「发送前确认」和调用方决定。
    /// </summary>
    public bool NeedsConfirmation { get; init; }

    /// <summary>需要确认的原因（可直接显示给老师，不含 QQ 原文）。</summary>
    public string ConfirmationReason { get; init; } = string.Empty;

    public static TiaokeParseResult Ok(IReadOnlyList<TiaokeCommand> commands) =>
        new(true, commands, string.Empty);

    public static TiaokeParseResult Ok(params TiaokeCommand[] commands) =>
        new(true, commands, string.Empty);

    public static TiaokeParseResult Fail(string reason) =>
        new(false, Array.Empty<TiaokeCommand>(), reason);
}

/// <summary>
/// 批量执行结果：成功项与失败项分开，便于「部分成功」提示。
/// </summary>
public sealed record BatchPatchOutcome(
    IReadOnlyList<string> Applied,
    IReadOnlyList<string> Failures,
    TiaokeClarification? Clarification = null)
{
    public bool AnyApplied => Applied.Count > 0;
    public bool AllSucceeded => Failures.Count == 0 && Applied.Count > 0;

    public string Summary()
    {
        if (Clarification is not null)
        {
            return Clarification.BuildQuestion();
        }

        if (Applied.Count == 0 && Failures.Count == 0)
        {
            return "没有需要执行的调课";
        }

        var parts = new List<string>();
        if (Applied.Count > 0)
        {
            parts.Add("已执行：" + string.Join("；", Applied));
        }

        if (Failures.Count > 0)
        {
            parts.Add("失败：" + string.Join("；", Failures));
        }

        return string.Join("。", parts);
    }
}
