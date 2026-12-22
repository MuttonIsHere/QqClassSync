using QqClassSync.Services;

namespace QqSync.Tests;

internal static class ManualFixPolicyTests
{
    private static int _failed;

    private static void Check(bool ok, string name)
    {
        Console.WriteLine($"[{(ok ? "PASS" : "FAIL")}] {name}");
        if (!ok)
        {
            _failed++;
        }
    }

    public static int Run()
    {
        // 外部正式通知（小橙看班）：有调课线索但没命中触发词/意图 → 弹手动介入
        Check(ManualFixPolicy.ShouldOfferManualFix("体育老师下午有事，来不了", true, false, false),
            "外部通知含「有事」→ 弹手动介入");
        Check(ManualFixPolicy.ShouldOfferManualFix("下午第3节体育课暂停", true, false, false),
            "外部通知含「第3节/暂停」→ 弹手动介入");
        Check(ManualFixPolicy.ShouldOfferManualFix("周三下午教研活动，语文课改自习", true, false, false),
            "外部通知含「教研/改」→ 弹手动介入");
        Check(ManualFixPolicy.ShouldOfferManualFix("第３节 体育 换 英语", true, false, false),
            "全角数字节次 + 换 → 弹手动介入");
        Check(ManualFixPolicy.ShouldOfferManualFix("今天体育课改自习", true, false, false),
            "纯口语「改」线索 → 弹手动介入");
        Check(ManualFixPolicy.ShouldOfferManualFix("下午第三节上英语", true, false, false),
            "中文数字节次 → 弹手动介入");

        // 非调课通知不弹，避免刷屏
        Check(!ManualFixPolicy.ShouldOfferManualFix("今天作业：完成练习册第3页", true, false, false),
            "作业通知不含线索 → 不弹");
        Check(!ManualFixPolicy.ShouldOfferManualFix("请家长按时接送，注意安全", true, false, false),
            "家长通知不含线索 → 不弹");
        Check(!ManualFixPolicy.ShouldOfferManualFix("期末考试安排已发，请查看", true, false, false),
            "考试安排不含线索 → 不弹");
        Check(!ManualFixPolicy.ShouldOfferManualFix("下午两节课后放学", true, false, false),
            "只有「两节课」不误触 → 不弹");

        // QQ 闲聊不弹；已命中触发词 / 像调课意图但没解析出来 → 弹
        Check(!ManualFixPolicy.ShouldOfferManualFix("体育老师下午有事，来不了", false, false, false),
            "QQ 闲聊（未命中触发词）不弹");
        Check(ManualFixPolicy.ShouldOfferManualFix("换课 第3节 数学改体育", false, true, false),
            "QQ 命中触发词但没解析出来 → 弹");
        Check(ManualFixPolicy.ShouldOfferManualFix("下午第三节课的数学换成体育", false, false, true),
            "QQ 像调课意图但没解析出来 → 弹");

        // 空值与外部已命中意图
        Check(!ManualFixPolicy.ShouldOfferManualFix("", true, false, false), "空文本 → 不弹");
        Check(!ManualFixPolicy.ShouldOfferManualFix("   ", true, false, false), "空白文本 → 不弹");

        return _failed;
    }
}
