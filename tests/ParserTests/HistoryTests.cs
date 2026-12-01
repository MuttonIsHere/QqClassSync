using QqClassSync.Models;
using QqClassSync.Services;

namespace QqSync.Tests;

/// <summary>调课日志：溯源字段、最近记录与 50 条上限。</summary>
internal static class HistoryTests
{
    public static int Run()
    {
        var failed = 0;
        var dir = Path.Combine(Directory.GetCurrentDirectory(), ".tmp-history-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "TempPatches.json");

        try
        {
            var journal = LessonUndoJournal.Load(path);
            var today = DateTime.Today;
            var subjectA = Guid.Parse("bbbbbbbb-1111-1111-1111-111111111111");
            var subjectB = Guid.Parse("bbbbbbbb-2222-2222-2222-222222222222");

            // 1) 溯源字段写入/读回
            journal.Add(new LessonPatchRecord(
                today, 6, subjectA, "体育", subjectB, "英语",
                today.AddHours(14).AddMinutes(30),
                "QQ", "体育老师下午有事上不了了，体育课改成英语", "张老师"));
            journal.Save();

            var reloaded = LessonUndoJournal.Load(path);
            var recent = reloaded.Recent(5);
            failed += Check(recent.Count == 1, "最近记录读得回来");
            failed += Check(recent[0].SourcePlatform == "QQ", "来源平台持久化");
            failed += Check(recent[0].RawMessage.Contains("体育老师"), "原话持久化");
            failed += Check(recent[0].Sender == "张老师", "发送人持久化");

            // 2) 最近 N 条：新的在前
            reloaded.Add(new LessonPatchRecord(
                today, 3, subjectA, "语文", subjectB, "数学",
                today.AddHours(15), "小橙看班", "第三节语文改数学", "李老师"));
            var newest = reloaded.Recent(5);
            failed += Check(newest[0].Lesson == 3 && newest[1].Lesson == 6, "Recent 按时间倒序");
            failed += Check(newest[0].SourcePlatform == "小橙看班", "不同来源都能记录");

            // 3) 上限 50 条：超过后丢最旧的
            for (var i = 0; i < 60; i++)
            {
                reloaded.Add(new LessonPatchRecord(
                    today, 1 + i % 9, subjectA, "语文", subjectB, "数学",
                    today.AddMinutes(i), "QQ", $"第 {i} 条", "测试"));
            }

            var all = reloaded.Recent(100);
            failed += Check(all.Count == 50, "历史最多保留 50 条");
            failed += Check(all[0].RawMessage == "第三节语文改数学", "最新一条排在最前");
            failed += Check(all.All(r => r.RawMessage != "第 0 条"), "最旧的记录已被丢弃");
            failed += Check(all[^1].RawMessage == "第 12 条", "留下的正好是最近 50 条");

            // 4) 旧日志（没有新字段）仍能加载
            var legacyPath = Path.Combine(dir, "Legacy.json");
            File.WriteAllText(legacyPath,
                "{\"Records\":[{\"Date\":\"" + today.ToString("yyyy-MM-dd") +
                "T00:00:00\",\"Lesson\":2,\"OriginalSubjectId\":\"bbbbbbbb-1111-1111-1111-111111111111\"," +
                "\"OriginalSubjectName\":\"语文\",\"NewSubjectId\":\"bbbbbbbb-2222-2222-2222-222222222222\"," +
                "\"NewSubjectName\":\"数学\",\"CreatedAt\":\"" + today.ToString("yyyy-MM-dd") + "T08:00:00\"}]}");
            var legacy = LessonUndoJournal.Load(legacyPath);
            var legacyRecent = legacy.Recent(5);
            failed += Check(
                legacyRecent.Count == 1
                && legacyRecent[0].SourcePlatform.Length == 0
                && legacyRecent[0].RawMessage.Length == 0,
                "旧日志缺字段时按空值加载");
        }
        finally
        {
            try
            {
                Directory.Delete(dir, true);
            }
            catch
            {
                // 临时目录清不掉不影响结论。
            }
        }

        return failed;
    }

    private static int Check(bool ok, string name)
    {
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}");
        return ok ? 0 : 1;
    }
}
