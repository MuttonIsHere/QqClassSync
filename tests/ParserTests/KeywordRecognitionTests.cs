using QqClassSync.Models;
using QqClassSync.Services;

namespace QqSync.Tests;

/// <summary>
/// 换课触发词扩展与口语句式覆盖：
///   - 关键词/内置同义触发词（换课/改课/串课/调换/对调/互换/换一下课…）
///   - 不带 # 的结构化指令（第3节数学换体育）
///   - 把字句、冒号、逗号断句、语气词、无「第」字、纯科目句、原科目继承
///   - 防误判（提问、闲聊、无关键词无结构）
/// </summary>
internal static class KeywordRecognitionTests
{
    public static int Run()
    {
        var failed = 0;
        var parser = new TiaokeParser();

        Console.WriteLine("-- 触发词扩展 --");
        failed += CheckSingle(parser, "#换课 第3节 数学改体育", 3, "数学", "体育");
        failed += CheckSingle(parser, "换课 第3节 数学改体育", 3, "数学", "体育");
        failed += CheckSingle(parser, "换课：第3节 数学换成体育", 3, "数学", "体育");
        failed += CheckSingle(parser, "调课 第3节 数学改成体育", 3, "数学", "体育");
        failed += CheckSingle(parser, "改课 第3节 数学换体育", 3, "数学", "体育");
        failed += CheckSingle(parser, "串课 第3节 数学换体育", 3, "数学", "体育");
        failed += CheckSingle(parser, "换一下课 第3节 数学改体育", 3, "数学", "体育");
        failed += CheckSingle(parser, "# 换课 第3节 数学改体育", 3, "数学", "体育");
        failed += CheckSingle(parser, "＃调课 第3节 数学改体育", 3, "数学", "体育");
        failed += CheckSingle(parser, "群聊 李老师：换课 第3节数学换体育", 3, "数学", "体育");

        // 自定义多关键词
        failed += Check(parser.Parse("换课 第3节 数学改体育", "#调课,#换课").Success, "配置里逗号分隔多个关键词可用");
        failed += Check(parser.Parse("改课 第3节 数学改体育", "调课/改课").Success, "配置里斜杠分隔多个关键词可用");
        failed += Check(parser.MentionsCommand("换课 第3节数学改体育", "#调课,#换课"), "多关键词 MentionsCommand 命中");

        Console.WriteLine("-- 无关键词的结构化指令 --");
        failed += CheckSingle(parser, "第3节数学换体育", 3, "数学", "体育");
        failed += CheckSingle(parser, "群聊 李老师：第3节数学换体育", 3, "数学", "体育");
        failed += CheckSingle(parser, "下午第三节的数学换成体育", 3, "数学", "体育", dayPart: "下午");
        failed += Check(parser.MentionsCommand("第3节数学换体育", "#调课"), "无关键词但结构明确 → 进入解析流程");
        failed += Check(!parser.MentionsCommand("今天第3节课换成什么？", "#调课"), "疑问句不进入结构识别");
        failed += Check(!parser.MentionsCommand("今天作业改成这样", "#调课"), "普通闲聊不进入结构识别");
        failed += Check(!parser.Parse("今天换课吗？", "#调课").Success, "只问「今天换课吗？」不应解析成功");

        Console.WriteLine("-- 单节句式变体 --");
        failed += CheckSingle(parser, "#调课 把第3节数学改成体育", 3, "数学", "体育");
        failed += CheckSingle(parser, "#调课 第3节：数学改体育", 3, "数学", "体育");
        failed += CheckSingle(parser, "#调课 第3节，数学改成体育", 3, "数学", "体育");
        failed += CheckSingle(parser, "#调课 第3节数学课改上体育", 3, "数学", "体育");
        failed += Check(!parser.Parse("#调课 第3节改成什么", "#调课").Success, "带关键词的疑问句「改成什么」不当作科目");
        failed += Check(!parser.Parse("#调课 第3节换成哪个", "#调课").Success, "带关键词的疑问句「换成哪个」不当作科目");
        failed += CheckSingle(parser, "#调课 下午第3节 的数学 换成 体育吧", 3, "数学", "体育", dayPart: "下午");
        failed += CheckSingle(parser, "#调课 3节数学改体育", 3, "数学", "体育");
        failed += CheckSingle(parser, "#调课 第3节改成体育", 3, "", "体育");
        failed += CheckSingle(parser, "#调课 第3节换成自习课", 3, "", "自习");

        // 逗号把节次与内容断开：节次和日期必须保留，不能退化成按科目反查
        var splitResult = parser.Parse("换课 明天第3节，数学换成体育", "#调课");
        failed += Check(
            splitResult.Success && splitResult.Commands.Count == 1
            && splitResult.Commands[0].Lesson == 3
            && splitResult.Commands[0].TargetDate == "明天"
            && splitResult.Commands[0].FromSubject == "数学"
            && splitResult.Commands[0].ToSubject == "体育",
            "「明天第3节，数学换成体育」合并后保留节次与日期");

        Console.WriteLine("-- 批量与互换 --");
        var batch = parser.Parse("换课 第3节数学换体育，第5节英语换物理", "#调课");
        failed += Check(
            batch.Success && batch.Commands.Count == 2
            && batch.Commands[0].Lesson == 3 && batch.Commands[0].ToSubject == "体育"
            && batch.Commands[1].Lesson == 5 && batch.Commands[1].ToSubject == "物理",
            "无 # 的批量换课解析出两条");
        failed += CheckSwap(parser, "#调课 第3节和第5节换一下", 3, 5);
        failed += CheckSwap(parser, "换课 第3节和第5节调换一下", 3, 5);
        failed += CheckSwap(parser, "#调课 第3节语文和第5节数学互换", 3, 5);
        failed += CheckSwap(parser, "#调课 第3节和第5节对调", 3, 5);
        failed += CheckSwap(parser, "第3节和第5节互换", 3, 5);

        Console.WriteLine("-- 纯科目句与继承 --");
        failed += CheckSubjectOnly(parser, "换课 体育课换成英语课", "体育", "英语", "");
        failed += CheckSubjectOnly(parser, "#调课 把体育课改成英语", "体育", "英语", "");
        failed += CheckSubjectOnly(parser, "改课 体育老师下午有事，体育课改成英语", "体育", "英语", "");
        failed += CheckSubjectOnly(parser, "#调课 明天体育课不上了，改上英语", "体育", "英语", "明天");
        failed += CheckSubjectOnly(parser, "换课 体育老师上不了，换英语", "体育", "英语", "");
        failed += CheckSingle(parser, "#调课 第3节数学不上了，改上体育", 3, "数学", "体育");

        // 纯科目句解析后交给本地消歧：当天只有一节该科目 → 直接锁定（自动执行）；两节才反问。
        var peId = Guid.Parse("bbbbbbbb-1111-1111-1111-111111111111");
        var enId = Guid.Parse("bbbbbbbb-2222-2222-2222-222222222222");
        var subjects = new List<SubjectCandidate>
        {
            new(peId, "体育", "体", ""),
            new(enId, "英语", "英", "")
        };
        var subjectOnlyCommand = parser.Parse("换课 体育课换成英语", "#调课").Commands[0];
        var unique = LessonDisambiguator.Resolve(
            subjectOnlyCommand,
            [new TimetableLesson(1, enId, "英语", TimeSpan.FromHours(8)), new TimetableLesson(4, peId, "体育", TimeSpan.FromHours(14))],
            subjects);
        failed += Check(unique is { Success: true, Lesson: 4 }, "没有重复课程时，解析结果唯一锁定节次、无需再确认");
        var duplicated = LessonDisambiguator.Resolve(
            subjectOnlyCommand,
            [new TimetableLesson(3, peId, "体育", TimeSpan.FromHours(10)), new TimetableLesson(4, peId, "体育", TimeSpan.FromHours(14))],
            subjects);
        failed += Check(duplicated.IsAmbiguous && duplicated.Candidates.Count == 2, "同科目出现两节时才返回候选反问");

        Console.WriteLine("-- 小橙看班通知 / 宽松口语（仅外部来源） --");
        failed += Check(!parser.MentionsCommand("体育改英语", "#调课"), "QQ 群聊默认不启用无节次宽松识别");
        failed += Check(parser.MentionsCommand("体育改英语", "#调课", allowLooseNaturalLanguage: true),
            "小橙看班来源：无 #调课、无节次的「体育改英语」进入解析");
        failed += CheckLoose(parser, "体育改英语", 0, "体育", "英语", "", "");
        failed += CheckLoose(parser, "数学换成体育", 0, "数学", "体育", "", "");
        failed += CheckLoose(parser, "【班级通知】下午体育课换成英语，请知悉", 0, "体育", "英语", "", "下午");
        failed += CheckLoose(parser, "小橙看班通知：数学换成体育", 0, "数学", "体育", "", "");
        failed += CheckLoose(parser, "下午第3节上体育", 3, "", "体育", "下午", "");
        failed += Check(!parser.MentionsCommand("下午第3节上体育", "#调课"), "QQ 无触发词时「第3节上体育」不当作指令");

        Console.WriteLine("-- 更多口语句式（教师代课 / 节课的 / 上科） --");
        failed += CheckSingle(parser, "换课 下午第三节课的数学换成体育", 3, "数学", "体育", dayPart: "下午");
        failed += CheckSingle(parser, "#调课 第3节上英语", 3, "", "英语");
        failed += CheckSingle(parser, "#调课 第3节让体育老师来上", 3, "", "体育");
        failed += CheckSingle(parser, "#调课 第3节数学课由体育老师上", 3, "数学", "体育");
        failed += CheckSingle(parser, "#调课 第3节体育老师来上", 3, "", "体育");
        failed += CheckSingle(parser, "#调课 第3节数学不上了，上体育", 3, "数学", "体育");
        failed += CheckSingle(parser, "#调课 第3节数学不上了，让体育老师上", 3, "数学", "体育");

        return failed;
    }

    private static int CheckLoose(
        TiaokeParser parser,
        string text,
        int lesson,
        string from,
        string to,
        string dayPart,
        string targetTime)
    {
        var result = parser.Parse(text, "#调课", allowLooseNaturalLanguage: true);
        var cmd = result.Success && result.Commands.Count == 1 ? result.Commands[0] : null;
        var ok = cmd is not null
                 && cmd.Kind == TiaokeCommandKind.Apply
                 && cmd.Lesson == lesson
                 && cmd.FromSubject == from
                 && cmd.ToSubject == to
                 && cmd.DayPart == dayPart
                 && cmd.TargetTime == targetTime;
        return Report(ok, text, cmd is null
            ? Dump(result)
            : $"{cmd.Lesson}|{cmd.DayPart}|{cmd.FromSubject}|{cmd.ToSubject}|{cmd.TargetTime}");
    }

    private static int CheckSingle(
        TiaokeParser parser,
        string text,
        int lesson,
        string from,
        string to,
        string dayPart = "")
    {
        var result = parser.Parse(text, "#调课");
        var cmd = result.Success && result.Commands.Count == 1 ? result.Commands[0] : null;
        var ok = cmd is not null
                 && cmd.Kind == TiaokeCommandKind.Apply
                 && cmd.Lesson == lesson
                 && cmd.FromSubject == from
                 && cmd.ToSubject == to
                 && cmd.DayPart == dayPart;
        return Report(ok, text, cmd is null ? Dump(result) : $"{cmd.Lesson}|{cmd.DayPart}|{cmd.FromSubject}|{cmd.ToSubject}");
    }

    private static int CheckSwap(TiaokeParser parser, string text, int a, int b)
    {
        var result = parser.Parse(text, "#调课");
        var cmd = result.Success && result.Commands.Count == 1 ? result.Commands[0] : null;
        var ok = cmd is not null
                 && cmd.Kind == TiaokeCommandKind.Swap
                 && cmd.Lesson == a
                 && cmd.SwapWith == b;
        return Report(ok, text, cmd is null ? Dump(result) : cmd.ToString());
    }

    private static int CheckSubjectOnly(TiaokeParser parser, string text, string from, string to, string date)
    {
        var result = parser.Parse(text, "#调课");
        var cmd = result.Success && result.Commands.Count == 1 ? result.Commands[0] : null;
        var ok = cmd is not null
                 && cmd.Kind == TiaokeCommandKind.Apply
                 && cmd.Lesson == 0
                 && cmd.FromSubject == from
                 && cmd.ToSubject == to
                 && cmd.TargetDate == date;
        return Report(ok, text, cmd is null ? Dump(result) : $"{cmd.Lesson}|{cmd.FromSubject}|{cmd.ToSubject}|{cmd.TargetDate}");
    }

    private static string Dump(TiaokeParseResult result) =>
        result.Success
            ? string.Join("；", result.Commands.Select(c => c.ToString()))
            : "FAIL: " + result.Reason;

    private static int Check(bool ok, string message) => Report(ok, message, "");

    private static int Report(bool ok, string message, string detail)
    {
        Console.WriteLine($"[{(ok ? "PASS" : "FAIL")}] {message}" + (ok || detail.Length == 0 ? "" : $" → {detail}"));
        return ok ? 0 : 1;
    }
}
