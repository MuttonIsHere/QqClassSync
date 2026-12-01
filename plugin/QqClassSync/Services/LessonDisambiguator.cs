using System.Text.RegularExpressions;
using QqClassSync.Models;

namespace QqClassSync.Services;

/// <summary>当天课表的一节课（带开始时间，供模糊时段筛选）。</summary>
public sealed record TimetableLesson(int Lesson, Guid SubjectId, string SubjectName, TimeSpan? Start);

/// <summary>节次反查结果：成功锁定 / 多候选需要反问 / 失败原因。</summary>
public sealed record LessonDisambiguation(
    bool Success,
    int Lesson,
    string SubjectName,
    IReadOnlyList<LessonCandidate> Candidates,
    string Reason)
{
    public bool IsAmbiguous => Candidates.Count > 1;

    public static LessonDisambiguation Ok(int lesson, string subjectName) =>
        new(true, lesson, subjectName, Array.Empty<LessonCandidate>(), string.Empty);

    public static LessonDisambiguation Ask(string subjectName, IReadOnlyList<LessonCandidate> candidates) =>
        new(false, 0, subjectName, candidates, string.Empty);

    public static LessonDisambiguation Fail(string reason) =>
        new(false, 0, string.Empty, Array.Empty<LessonCandidate>(), reason);
}

/// <summary>
/// 「模糊语义 + 本地课表」联查消歧：
///   - 老师只说「下午」「体育老师」没说第几节时，用当天课表反查；
///   - 唯一命中才返回，多个候选返回候选列表交给上层反问；
///   - 纯函数，不依赖宿主，便于单测。
///
/// 时段口径（与老师的口语一致）：
///   上午 &lt; 12:00；中午 12:00–13:00；下午 13:00–18:00；晚上 ≥ 18:00。
/// </summary>
public static class LessonDisambiguator
{
    private static readonly Regex ExplicitLessonPattern = new(
        @"^(?:第\s*)?(?<lesson>[0-9零〇一二两三四五六七八九十百]{1,3})\s*节?$",
        RegexOptions.Compiled);

    // 从原句里找「下午第1节」这种明确节次，用于「只换科目、没说原科目」的兜底。
    private static readonly Regex RawExplicitPattern = new(
        @"(?<part>上午|下午|中午|晚上)?\s*第\s*(?<lesson>[0-9零〇一二两三四五六七八九十百]{1,3})\s*节",
        RegexOptions.Compiled);

    public static LessonDisambiguation Resolve(
        TiaokeCommand command,
        IReadOnlyList<TimetableLesson> timetable,
        IReadOnlyList<SubjectCandidate> subjects)
    {
        if (command.Kind != TiaokeCommandKind.Apply)
        {
            return LessonDisambiguation.Fail("只有调课指令可以反查节次");
        }

        if (command.Lesson > 0)
        {
            return LessonDisambiguation.Ok(command.Lesson, command.FromSubject);
        }

        var subject = ResolveOriginalSubject(command, subjects, out var subjectReason);
        if (subject is null)
        {
            // 没有原科目线索，但原句写了「下午第1节 / 第3节」：按时间表直接定位。
            if (TryResolveExplicitFromRaw(command.RawText, timetable, out var explicitFromRaw))
            {
                return LessonDisambiguation.Ok(explicitFromRaw, string.Empty);
            }

            return LessonDisambiguation.Fail(subjectReason);
        }

        var lessons = timetable
            .Where(item => item.SubjectId == subject.Id)
            .OrderBy(item => item.Lesson)
            .ToList();

        var targetTime = FirstNonEmpty(command.TargetTime, command.DayPart);

        if (targetTime.Contains("明天", StringComparison.Ordinal)
            || targetTime.Contains("后天", StringComparison.Ordinal)
            || targetTime.Contains("昨天", StringComparison.Ordinal)
            || targetTime.Contains("下周", StringComparison.Ordinal))
        {
            return LessonDisambiguation.Fail("只支持今天的调课，明天/后天/昨天的课表无法在这里修改");
        }

        // AI 没把「下午」填进 TargetTime 时，从原句里补一次；但一句话里出现多个时段就不猜。
        if (string.IsNullOrWhiteSpace(targetTime))
        {
            targetTime = InferSinglePart(command.RawText);
        }
        if (!string.IsNullOrWhiteSpace(targetTime))
        {
            if (LessonTimeResolver.TryParseDayPart(targetTime, out var part))
            {
                if (lessons.Any(item => item.Start is null))
                {
                    return LessonDisambiguation.Fail($"当天没有完整时间表，无法按「{targetTime}」推断");
                }

                lessons = lessons.Where(item => InPart(item.Start!.Value, part)).ToList();
                if (lessons.Count == 0)
                {
                    return LessonDisambiguation.Fail($"今天{LessonTimeResolver.ToText(part)}没有{subject.Name}课");
                }
            }
            else if (ExplicitLessonPattern.Match(targetTime.Trim()) is { Success: true } explicitMatch
                     && TiaokeParser.ParseNumber(explicitMatch.Groups["lesson"].Value) is { } explicitLesson)
            {
                lessons = lessons.Where(item => item.Lesson == explicitLesson).ToList();
                if (lessons.Count == 0)
                {
                    return LessonDisambiguation.Fail(
                        $"第{explicitLesson}节不是{subject.Name}课，无法按这条线索定位");
                }
            }
        }

        if (lessons.Count == 0)
        {
            return LessonDisambiguation.Fail($"今天没有{subject.Name}课");
        }

        if (lessons.Count == 1)
        {
            return LessonDisambiguation.Ok(lessons[0].Lesson, subject.Name);
        }

        var candidates = lessons
            .Select(item => new LessonCandidate(item.Lesson, subject.Name, Describe(item)))
            .ToList();
        return LessonDisambiguation.Ask(subject.Name, candidates);
    }

    private static SubjectCandidate? ResolveOriginalSubject(
        TiaokeCommand command,
        IReadOnlyList<SubjectCandidate> subjects,
        out string reason)
    {
        reason = string.Empty;
        SubjectMatchResult? fromMatch = null;
        if (!string.IsNullOrWhiteSpace(command.FromSubject))
        {
            fromMatch = SubjectMatcher.Resolve(command.FromSubject, subjects);
            if (fromMatch.IsUnique)
            {
                return fromMatch.Match;
            }
        }

        if (!string.IsNullOrWhiteSpace(command.OriginalTeacher))
        {
            var teacherMatch = SubjectMatcher.Resolve(command.OriginalTeacher, subjects);
            if (teacherMatch.IsUnique)
            {
                return teacherMatch.Match;
            }

            if (teacherMatch.IsAmbiguous)
            {
                var names = string.Join("、", teacherMatch.Candidates.Select(c => c.Name).Distinct(StringComparer.Ordinal));
                reason = $"「{command.OriginalTeacher}」对应多个科目（{names}），无法反推";
                return null;
            }
        }

        if (fromMatch is { IsAmbiguous: true })
        {
            var names = string.Join("、", fromMatch.Candidates.Select(c => c.Name).Distinct(StringComparer.Ordinal));
            reason = $"原科目「{command.FromSubject}」有多个候选（{names}），无法反推节次";
            return null;
        }

        reason = string.IsNullOrWhiteSpace(command.FromSubject)
            ? "缺少原科目或任课老师，无法推断节次"
            : $"课表里找不到原科目「{command.FromSubject}」";
        return null;
    }

    private static bool TryResolveExplicitFromRaw(
        string? text,
        IReadOnlyList<TimetableLesson> timetable,
        out int lesson)
    {
        lesson = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var match = RawExplicitPattern.Match(text);
        if (!match.Success)
        {
            return false;
        }

        var number = TiaokeParser.ParseNumber(match.Groups["lesson"].Value);
        if (number is not (>= 1 and <= 20))
        {
            return false;
        }

        var partText = match.Groups["part"].Value;
        if (string.IsNullOrWhiteSpace(partText))
        {
            if (timetable.Any(item => item.Lesson == number.Value))
            {
                lesson = number.Value;
                return true;
            }

            return false;
        }

        if (!LessonTimeResolver.TryParseDayPart(partText, out var part)
            || timetable.Any(item => item.Start is null))
        {
            return false;
        }

        var inPart = timetable
            .Where(item => InPart(item.Start!.Value, part))
            .OrderBy(item => item.Lesson)
            .ToList();
        if (number.Value > inPart.Count)
        {
            return false;
        }

        lesson = inPart[number.Value - 1].Lesson;
        return true;
    }

    private static bool InPart(TimeSpan start, DayPart part) => part switch
    {
        DayPart.Morning => start < TimeSpan.FromHours(12),
        DayPart.Noon => start >= TimeSpan.FromHours(12) && start < TimeSpan.FromHours(13),
        DayPart.Afternoon => start >= TimeSpan.FromHours(13) && start < TimeSpan.FromHours(18),
        DayPart.Evening => start >= TimeSpan.FromHours(18),
        _ => true
    };

    /// <summary>「第6节」在下午就写成「下午第6节」，和老师的口语一致。</summary>
    public static string Describe(TimetableLesson lesson)
    {
        if (lesson.Start is not { } start)
        {
            return $"第{lesson.Lesson}节";
        }

        var part = start < TimeSpan.FromHours(12) ? "上午"
            : start < TimeSpan.FromHours(13) ? "中午"
            : start < TimeSpan.FromHours(18) ? "下午"
            : "晚上";
        return $"{part}第{lesson.Lesson}节";
    }

    /// <summary>原句里恰好只出现一个时段词时返回它；出现多个（如「上午…下午…」）返回空，避免猜错。</summary>
    private static string InferSinglePart(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var hits = new List<string>(4);
        if (text.Contains("上午", StringComparison.Ordinal) || text.Contains("早上", StringComparison.Ordinal))
        {
            hits.Add("上午");
        }

        if (text.Contains("中午", StringComparison.Ordinal))
        {
            hits.Add("中午");
        }

        if (text.Contains("下午", StringComparison.Ordinal))
        {
            hits.Add("下午");
        }

        if (text.Contains("晚上", StringComparison.Ordinal) || text.Contains("晚自习", StringComparison.Ordinal))
        {
            hits.Add("晚上");
        }

        return hits.Count == 1 ? hits[0] : string.Empty;
    }

    private static string FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim() ?? string.Empty;
}

/// <summary>
/// 解析老师对反问的回复：「#确认 3」「#确认第3节」「#确认 6（下午第6节）」。
/// 只认开头，后面的括号说明允许保留，方便老师直接复制反问文案。
/// </summary>
public static class ClarificationReply
{
    private static readonly Regex Pattern = new(
        @"#\s*确\s*认\s*第?\s*(?<lesson>[0-9０-９零〇一二两三四五六七八九十]{1,3})",
        RegexOptions.Compiled);

    public static bool TryParse(string? text, out int lesson)
    {
        lesson = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var match = Pattern.Match(text.Trim());
        if (!match.Success)
        {
            return false;
        }

        var raw = new string(match.Groups["lesson"].Value
            .Select(ch => ch is >= '０' and <= '９' ? (char)('0' + (ch - '０')) : ch)
            .ToArray());
        var parsed = TiaokeParser.ParseNumber(raw);
        if (parsed is >= 1 and <= 20)
        {
            lesson = parsed.Value;
            return true;
        }

        return false;
    }
}
