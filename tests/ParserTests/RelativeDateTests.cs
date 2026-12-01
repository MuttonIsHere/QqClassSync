using QqClassSync.Models;
using QqClassSync.Services;

namespace QqSync.Tests;

/// <summary>跨天调课：日期解析与指令日期提取。</summary>
internal static class RelativeDateTests
{
    private static readonly DateTime Today = new(2026, 12, 1); // 周二

    public static int Run()
    {
        var failed = 0;
        var parser = new TiaokeParser();

        // 1) 基本日期换算
        failed += Resolve("今天", Today, 0, true);
        failed += Resolve("明天", Today, 1, true);
        failed += Resolve("后天", Today, 2, true);
        failed += Resolve("大后天", Today, 3, true);
        failed += Resolve("周二", Today, 0, true);
        failed += Resolve("周三", Today, 1, true);
        failed += Resolve("周一", Today, 6, true);
        failed += Resolve("下周一", Today, 6, true);
        failed += Resolve("下周五", Today, 10, true);
        failed += Resolve("12月5日", Today, 4, true);
        failed += Resolve("12/6", Today, 5, true);

        // 2) 边界：过去 / 太远 / 看不懂
        failed += Resolve("昨天", Today, 0, false);
        failed += Resolve("这周一", Today, 0, false);
        failed += Resolve("1月5日", Today, 0, false);
        failed += Resolve("下个月的今天", Today, 0, false);

        // 3) 展示文案
        failed += Check(RelativeDateResolver.Describe(Today, Today) == "今天", "Describe 今天");
        failed += Check(RelativeDateResolver.Describe(Today.AddDays(1), Today) == "明天", "Describe 明天");
        failed += Check(RelativeDateResolver.Describe(Today.AddDays(2), Today) == "后天", "Describe 后天");
        failed += Check(RelativeDateResolver.Describe(Today.AddDays(9), Today).Contains("周"), "Describe 远处用周X");
        failed += Check(RelativeDateResolver.Label("今天") == "", "今天不作为前缀显示");
        failed += Check(RelativeDateResolver.Label("明天") == "明天", "明天作为前缀显示");
        failed += Check(RelativeDateResolver.Label("") == "", "空日期不显示");

        // 4) 指令解析：日期进入 TargetDate，展示带前缀
        var tomorrow = parser.Parse("群聊 张老师：#调课 明天第3节 语文改数学", "#调课");
        failed += Check(
            tomorrow.Success
            && tomorrow.Commands[0].TargetDate == "明天"
            && tomorrow.Commands[0].Lesson == 3
            && tomorrow.Commands[0].LessonLabel == "明天第3节",
            "「明天第3节」提取日期与节次");

        var nextWeek = parser.Parse("群聊 张老师：#调课 下周一第2节 数学改英语", "#调课");
        failed += Check(
            nextWeek.Success && nextWeek.Commands[0].TargetDate == "下周一",
            "「下周一第2节」提取日期");

        var subjectOnly = parser.Parse("群聊 张老师：#调课 明天体育课改英语", "#调课");
        failed += Check(
            subjectOnly.Success
            && subjectOnly.Commands[0].TargetDate == "明天"
            && subjectOnly.Commands[0].Lesson == 0
            && subjectOnly.Commands[0].FromSubject == "体育",
            "「明天体育课改英语」保留日期并留给反查");

        var swap = parser.Parse("群聊 张老师：#调课 明天第3节和第5节互换", "#调课");
        failed += Check(
            swap.Success && swap.Commands[0].TargetDate == "明天" && swap.Commands[0].SwapWith == 5,
            "互换指令带日期");

        var plain = parser.Parse("群聊 张老师：#调课 第3节 语文改数学", "#调课");
        failed += Check(plain.Success && plain.Commands[0].TargetDate == "", "没写日期时为空（按今天）");

        // 5) 撤销也带日期
        var undoTomorrow = parser.Parse("群聊 张老师：#撤销调课 明天第3节", "#撤销调课");
        failed += Check(
            undoTomorrow.Success
            && undoTomorrow.Commands[0].TargetDate == "明天"
            && undoTomorrow.Commands[0].Lesson == 3,
            "撤销明天第3节");

        var undoDay = parser.Parse("群聊 张老师：#撤销调课 后天", "#撤销调课");
        failed += Check(
            undoDay.Success
            && undoDay.Commands[0].TargetDate == "后天"
            && undoDay.Commands[0].Lesson == 0,
            "撤销后天整天的调课");

        // 6) AI 返回的 TargetDate 能被读出来
        var ai = AiResponseParser.TryParseList(
            "[{\"Lesson\":3,\"TargetDate\":\"明天\",\"OriginalSubject\":\"语文\",\"NewSubject\":\"数学\"}]",
            out _);
        failed += Check(ai is { Count: 1 } && ai[0].TargetDate == "明天", "AI JSON 里的 TargetDate");

        // 7) 紧急指令识别
        failed += Check(UrgencyDetector.IsUrgent("马上第3节改数学"), "「马上」识别为紧急");
        failed += Check(UrgencyDetector.IsUrgent("急事！体育课改英语"), "「急事」识别为紧急");
        failed += Check(!UrgencyDetector.IsUrgent("明天第3节改数学"), "普通指令不算紧急");
        failed += Check(!UrgencyDetector.IsUrgent(""), "空文本不算紧急");

        return failed;
    }

    private static int Resolve(string token, DateTime today, int expectedDays, bool expectSuccess)
    {
        var ok = RelativeDateResolver.TryResolve(token, today, out var date, out var error);
        if (expectSuccess)
        {
            return Check(
                ok && date == today.AddDays(expectedDays),
                $"「{token}」→ {today.AddDays(expectedDays):MM-dd}");
        }

        return Check(!ok && error.Length > 0, $"「{token}」应被拒绝（{error}）");
    }

    private static int Check(bool ok, string name)
    {
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}");
        return ok ? 0 : 1;
    }
}
