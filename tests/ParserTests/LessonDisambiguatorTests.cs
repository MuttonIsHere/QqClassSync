using QqClassSync.Models;
using QqClassSync.Services;

namespace QqSync.Tests;

/// <summary>
/// 「模糊时间 + 本地课表」联查消歧的纯逻辑测试。
/// </summary>
internal static class LessonDisambiguatorTests
{
    private static readonly Guid ChineseId = Guid.Parse("aaaaaaaa-1111-1111-1111-111111111111");
    private static readonly Guid MathId = Guid.Parse("aaaaaaaa-2222-2222-2222-222222222222");
    private static readonly Guid EnglishId = Guid.Parse("aaaaaaaa-3333-3333-3333-333333333333");
    private static readonly Guid PeId = Guid.Parse("aaaaaaaa-4444-4444-4444-444444444444");

    private static readonly IReadOnlyList<SubjectCandidate> Subjects =
    [
        new(ChineseId, "语文", "语", "王小明"),
        new(MathId, "数学", "数", "李华"),
        new(EnglishId, "英语", "英", "蒋晓娟"),
        new(PeId, "体育", "体", "")
    ];

    private static readonly IReadOnlyList<TimetableLesson> Timetable =
    [
        new(1, ChineseId, "语文", TimeSpan.FromHours(8)),
        new(2, MathId, "数学", TimeSpan.FromHours(9)),
        new(3, PeId, "体育", TimeSpan.FromHours(10)),
        new(4, EnglishId, "英语", TimeSpan.FromHours(11)),
        new(5, ChineseId, "语文", TimeSpan.FromHours(13.5)),
        new(6, PeId, "体育", TimeSpan.FromHours(14.5)),
        new(7, MathId, "数学", TimeSpan.FromHours(15.5))
    ];

    public static int Run()
    {
        var failed = 0;
        Console.WriteLine("-- 模糊时间反查 --");

        var afternoon = LessonDisambiguator.Resolve(
            Apply("体育", "英语", targetTime: "下午"), Timetable, Subjects);
        failed += Check(afternoon is { Success: true, Lesson: 6 }, "下午 + 体育 → 锁定第 6 节");

        var inferredFromRaw = LessonDisambiguator.Resolve(
            Apply("体育", "英语", raw: "体育老师下午有事上不了了，体育课改成英语"),
            Timetable,
            Subjects);
        failed += Check(inferredFromRaw is { Success: true, Lesson: 6 }, "AI 漏填时段时，从原句「下午」补出第 6 节");

        var multipleParts = LessonDisambiguator.Resolve(
            Apply("体育", "英语", raw: "上午体育课不上了，下午体育课改英语"),
            Timetable,
            Subjects);
        failed += Check(multipleParts.IsAmbiguous, "原句同时出现上午/下午 → 不猜，反问");

        var noTime = LessonDisambiguator.Resolve(Apply("体育", "英语"), Timetable, Subjects);
        failed += Check(
            noTime.IsAmbiguous
            && noTime.Candidates.Count == 2
            && noTime.Candidates[0].TimeLabel == "上午第3节"
            && noTime.Candidates[1].TimeLabel == "下午第6节",
            "没说时间 + 两节体育 → 返回候选，不猜");

        var onlyEnglish = LessonDisambiguator.Resolve(Apply("英语", "体育"), Timetable, Subjects);
        failed += Check(onlyEnglish is { Success: true, Lesson: 4 }, "没说时间但当天只有一节英语 → 直接锁定");

        var morning = LessonDisambiguator.Resolve(
            Apply("体育", "英语", targetTime: "上午"), Timetable, Subjects);
        failed += Check(morning is { Success: true, Lesson: 3 }, "上午 + 体育 → 锁定第 3 节");

        var teacher = LessonDisambiguator.Resolve(
            Apply("", "英语", targetTime: "下午", teacher: "体育老师"), Timetable, Subjects);
        failed += Check(teacher is { Success: true, Lesson: 6 }, "「体育老师」反推体育课 + 下午 → 第 6 节");

        var teacherOnly = LessonDisambiguator.Resolve(
            Apply("", "数学", teacher: "王老师"), Timetable, Subjects);
        failed += Check(teacherOnly.IsAmbiguous, "「王老师」对应语文，两节语文 → 反问");

        var afternoonChinese = LessonDisambiguator.Resolve(
            Apply("语文", "数学", targetTime: "下午"), Timetable, Subjects);
        failed += Check(afternoonChinese is { Success: true, Lesson: 5 }, "下午 + 语文 → 第 5 节");

        var noEnglish = LessonDisambiguator.Resolve(
            Apply("英语", "语文", targetTime: "下午"), Timetable, Subjects);
        failed += Check(!noEnglish.Success && noEnglish.Reason.Contains("没有英语"), "下午没有英语课 → 明确失败");

        var explicitLesson = LessonDisambiguator.Resolve(
            Apply("体育", "英语", targetTime: "第3节"), Timetable, Subjects);
        failed += Check(explicitLesson is { Success: true, Lesson: 3 }, "TargetTime 写「第3节」也能锁定");

        var explicitChinese = LessonDisambiguator.Resolve(
            Apply("体育", "英语", targetTime: "第三节"), Timetable, Subjects);
        failed += Check(explicitChinese is { Success: true, Lesson: 3 }, "TargetTime 写「第三节」也能锁定");

        var wrongExplicit = LessonDisambiguator.Resolve(
            Apply("体育", "英语", targetTime: "第2节"), Timetable, Subjects);
        failed += Check(!wrongExplicit.Success, "「第2节」不是体育 → 失败，不硬改");

        var unknown = LessonDisambiguator.Resolve(Apply("化学", "英语"), Timetable, Subjects);
        failed += Check(!unknown.Success && unknown.Reason.Contains("找不到"), "未知原科目 → 失败");

        var explicitNoSubject = LessonDisambiguator.Resolve(
            Apply("", "自习", raw: "下午第1节换成自习"), Timetable, Subjects);
        failed += Check(explicitNoSubject is { Success: true, Lesson: 5 }, "没原科目但原句有「下午第1节」→ 第 5 节");

        var globalNoSubject = LessonDisambiguator.Resolve(
            Apply("", "自习", raw: "第3节换成自习"), Timetable, Subjects);
        failed += Check(globalNoSubject is { Success: true, Lesson: 3 }, "没原科目但原句有「第3节」→ 第 3 节");

        var noTimeTable = LessonDisambiguator.Resolve(
            Apply("体育", "英语", targetTime: "下午"),
            [new(3, PeId, "体育", null)],
            Subjects);
        failed += Check(!noTimeTable.Success && noTimeTable.Reason.Contains("时间表"), "没有时间表 → 不猜");

        // 日期由执行层按 TargetDate 处理，反查层只认时段：把「明天」去掉后仍能锁定下午两节之一。
        var tomorrow = LessonDisambiguator.Resolve(
            Apply("体育", "英语", targetTime: "明天下午"),
            Timetable,
            Subjects);
        failed += Check(
            tomorrow is { Success: true, Lesson: 6 },
            "「明天下午」的日期不参与反查，仍按下午锁定第 6 节");

        // 反问文案
        var question = new TiaokeClarification("体育", noTime.Candidates, [], 0).BuildQuestion();
        failed += Check(
            question.Contains("#确认 3（上午第3节）")
            && question.Contains("#确认 6（下午第6节）")
            && question.Contains("第几节体育课"),
            "反问文案包含两个候选与 #确认 写法");

        Console.WriteLine("-- 反问回复解析 --");
        failed += Check(ClarificationReply.TryParse("#确认 6", out var l1) && l1 == 6, "解析 #确认 6");
        failed += Check(ClarificationReply.TryParse("群聊 李老师：#确认 6", out var lt) && lt == 6, "QQ Toast 带群名前缀也能解析");
        failed += Check(ClarificationReply.TryParse("#确认第3节", out var l2) && l2 == 3, "解析 #确认第3节");
        failed += Check(ClarificationReply.TryParse("#确认 6（下午第6节）", out var l3) && l3 == 6, "允许复制带括号的回复");
        failed += Check(ClarificationReply.TryParse("#确认 六", out var l4) && l4 == 6, "支持中文数字");
        failed += Check(!ClarificationReply.TryParse("#确认", out _), "只写 #确认 不带节次 → 不解析");
        failed += Check(!ClarificationReply.TryParse("#确认 99", out _), "越界节次 → 不解析");

        return failed;
    }

    private static TiaokeCommand Apply(
        string from,
        string to,
        string targetTime = "",
        string teacher = "",
        string raw = "") =>
        TiaokeCommand.Apply(0, from, to, raw, targetTime: targetTime, originalTeacher: teacher);

    private static int Check(bool ok, string message)
    {
        Console.WriteLine($"[{(ok ? "PASS" : "FAIL")}] {message}");
        return ok ? 0 : 1;
    }
}
