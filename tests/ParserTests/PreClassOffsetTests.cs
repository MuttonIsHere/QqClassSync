using QqClassSync.Models;
using QqClassSync.Services;

namespace QqSync.Tests;

/// <summary>前置课程偏移（Pre-class shift）的纯逻辑用例。</summary>
internal static class PreClassOffsetTests
{
    public static int Run()
    {
        var failed = 0;

        // 1) 默认配置：偏移关闭、名称空、大屏选择开启
        var settings = new TiaokeSettings();
        failed += Check(!settings.PreClassOffsetEnabled, "前置偏移默认关闭");
        failed += Check(settings.PreClassLabel.Length == 0, "前置行名称默认空");
        failed += Check(settings.ScreenPickEnabled, "大屏选择默认开启");

        settings.PreClassLabel = "  早 读 ";
        settings.Normalize();
        failed += Check(settings.PreClassLabel == "早读", "前置行名称去空白");

        // 2) 节次映射
        failed += Check(PreClassShift.ResolveOffset(false) == 0, "关闭 → 偏移 0");
        failed += Check(PreClassShift.ResolveOffset(true) == 1, "开启 → 偏移 1");
        failed += Check(PreClassShift.ToPlanIndex(1, 1) == 1, "开启后「第1节」→ 课表第 2 行");
        failed += Check(PreClassShift.ToPlanIndex(3, 1) == 3, "开启后「第3节」→ 课表第 4 行");
        failed += Check(PreClassShift.ToPlanIndex(1, 0) == 0, "关闭时「第1节」→ 第 1 行");
        failed += Check(PreClassShift.ToLesson(1, 1) == 1, "课表第 2 行 → 「第1节」");
        failed += Check(PreClassShift.ToLesson(0, 1) == 0, "课表第 1 行是前置行（节次 0）");
        failed += Check(!PreClassShift.IsValidLesson(9, 9, 1), "9 行 + 偏移：第 9 节越界");
        failed += Check(PreClassShift.IsValidLesson(8, 9, 1), "9 行 + 偏移：第 8 节有效");
        failed += Check(PreClassShift.LogicalLessonCount(9, 1) == 8, "9 行扣掉前置行 = 8 节");
        failed += Check(PreClassShift.LogicalLessonCount(1, 1) == 0, "只有前置行时没有可调节次");

        // 3) 前置行识别：只认「原科目」位置
        var preClass = TiaokeCommand.Apply(0, "早读", "数学", "早读改数学");
        failed += Check(PreClassShift.TargetsPreClass(preClass, "早读"), "「早读改数学」指向前置行");
        failed += Check(
            !PreClassShift.TargetsPreClass(TiaokeCommand.Apply(3, "语文", "数学", "第3节语文改数学"), "早读"),
            "普通节次不会被误判成前置行");
        failed += Check(!PreClassShift.TargetsPreClass(preClass, ""), "名称为空时不识别前置行");
        failed += Check(
            !PreClassShift.TargetsPreClass(TiaokeCommand.Apply(0, "早读", "", "早读"), "早读"),
            "没有目标科目时不算调课");
        failed += Check(
            PreClassShift.TargetsPreClass(TiaokeCommand.Apply(0, "早读课", "数学", "早读课改数学"), "早读"),
            "「早读课」也能识别");

        // 4) 解析器确实把名称留在原科目里（否则前置行永远不会命中）
        var parser = new TiaokeParser();
        var parsed = parser.Parse("群聊 李老师：#调课 早读改数学", "#调课");
        failed += Check(
            parsed.Success
            && parsed.Commands[0].Lesson == 0
            && parsed.Commands[0].FromSubject == "早读"
            && parsed.Commands[0].ToSubject == "数学",
            "「#调课 早读改数学」保留原科目「早读」");

        var parsedWithLesson = parser.Parse("群聊 李老师：#调课 第1节 早读改数学", "#调课");
        failed += Check(
            parsedWithLesson.Success
            && parsedWithLesson.Commands[0].Lesson == 1
            && parsedWithLesson.Commands[0].FromSubject == "早读",
            "「第1节 早读改数学」仍能识别出原科目");

        // 5) 校验器：前置行不参与「第 N 节」范围校验
        var plan = new PlanSnapshot(
            8,
            Enumerable.Range(1, 8).Select(i => new PlanLessonInfo(i, "语文")).ToList());
        var preClassIssues = CommandValidator.Validate(
            [TiaokeCommand.Apply(0, "早读", "数学", "早读改数学", isPreClass: true)],
            plan);
        failed += Check(
            preClassIssues.All(issue => issue.Level != CommandIssueLevel.Block),
            "前置行不会被判成越界");

        var outOfRange = CommandValidator.Validate(
            [TiaokeCommand.Apply(9, "", "数学", "第9节改数学")],
            plan);
        failed += Check(
            outOfRange.Any(issue => issue.Level == CommandIssueLevel.Block),
            "第 9 节超出 8 节时应阻断");

        var sameTarget = CommandValidator.Validate(
            [
                TiaokeCommand.Apply(0, "早读", "数学", "", isPreClass: true),
                TiaokeCommand.Apply(0, "早读", "数学", "", isPreClass: true)
            ],
            plan);
        failed += Check(
            sameTarget.All(issue => issue.Level != CommandIssueLevel.Block),
            "前置行重复指令不阻断（由去重处理）");

        var conflictTarget = CommandValidator.Validate(
            [
                TiaokeCommand.Apply(0, "早读", "数学", "", isPreClass: true),
                TiaokeCommand.Apply(0, "早读", "英语", "", isPreClass: true)
            ],
            plan);
        failed += Check(
            conflictTarget.Any(issue => issue.Level == CommandIssueLevel.Block),
            "前置行同一条消息改两个科目应阻断");

        // 6) 偏移后的显示文案
        var label = TiaokeCommand.Apply(0, "早读", "数学", "", isPreClass: true).LessonLabel;
        failed += Check(label == "前置课程", "前置行显示为「前置课程」");

        // 7) 真实结构推演：9 行课表，第 1 行是占位行
        var rows = new[] { "早读", "语文", "数学", "英语", "物理", "化学", "体育", "历史", "地理" };
        failed += Check(rows[PreClassShift.ToPlanIndex(1, 1)] == "语文", "「第1节」落在「语文」行");
        failed += Check(rows[PreClassShift.ToPlanIndex(6, 1)] == "体育", "「第6节」落在「体育」行");
        failed += Check(rows[PreClassShift.ToPlanIndex(8, 1)] == "地理", "「第8节」落在最后一行");
        failed += Check(!PreClassShift.IsValidLesson(9, rows.Length, 1), "9 行课表里「第9节」越界");
        failed += Check(
            rows[PreClassShift.ToPlanIndex(1, 1)] == "语文"
            && rows[PreClassShift.ToPlanIndex(2, 1)] == "数学",
            "「第1节和第2节互换」=「语文」↔「数学」行，不会碰到占位行");

        return failed;
    }

    private static int Check(bool ok, string name)
    {
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}");
        return ok ? 0 : 1;
    }
}
