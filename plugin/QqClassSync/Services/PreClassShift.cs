using QqClassSync.Models;

namespace QqClassSync.Services;

/// <summary>
/// 前置课程偏移（Pre-class shift）。
///
/// 有些班级的课表第 1 行是点名/早读这类占位行，真正的第 1 节排在第 2 行。
/// 开关打开后：老师说的「第 N 节」→ 课表第 N+1 行；
/// 指令里点名了这个占位行（如「早读改数学」）→ 直接落到第 1 行。
///
/// 开关默认关闭；关闭时所有换算都是恒等映射，行为和旧版本完全一致。
/// 纯函数、不读写宿主，便于单测。
/// </summary>
public static class PreClassShift
{
    /// <summary>最多跳过 1 行：先解决一种最常见的课表结构，不放开多行以免误伤。</summary>
    public const int MaxOffset = 1;

    /// <summary>给老师看的占位行名称（不含任何学校专有叫法）。</summary>
    public const string DisplayName = "前置课程";

    /// <summary>开关 → 偏移行数（关闭时为 0）。</summary>
    public static int ResolveOffset(bool enabled) => enabled ? MaxOffset : 0;

    /// <summary>老师说的第 N 节 → 课表行下标（0 起）。</summary>
    public static int ToPlanIndex(int lesson, int offset) =>
        lesson - 1 + Math.Clamp(offset, 0, MaxOffset);

    /// <summary>课表行下标（0 起）→ 老师说的第 N 节；落在占位行时返回 0。</summary>
    public static int ToLesson(int planIndex, int offset) =>
        planIndex + 1 - Math.Clamp(offset, 0, MaxOffset);

    /// <summary>第 N 节在今天的课表里是否存在（已扣除占位行）。</summary>
    public static bool IsValidLesson(int lesson, int planRowCount, int offset) =>
        lesson >= 1 && ToPlanIndex(lesson, offset) < planRowCount;

    /// <summary>扣掉占位行后，老师能说的最大节次。</summary>
    public static int LogicalLessonCount(int planRowCount, int offset) =>
        Math.Max(0, planRowCount - Math.Clamp(offset, 0, MaxOffset));

    /// <summary>
    /// 这条指令是否指向前置占位行。
    /// 只认「原科目」位置写了配置名称的情况（如「早读改数学」「第1节早读改数学」），
    /// 不靠整句包含判断，避免批量消息里误伤其它节次。
    /// </summary>
    public static bool TargetsPreClass(TiaokeCommand command, string? label)
    {
        if (command.Kind != TiaokeCommandKind.Apply || string.IsNullOrWhiteSpace(command.ToSubject))
        {
            return false;
        }

        var name = Normalize(label);
        if (name.Length == 0 || string.IsNullOrWhiteSpace(command.FromSubject))
        {
            return false;
        }

        return Normalize(command.FromSubject).Contains(name, StringComparison.Ordinal);
    }

    /// <summary>去掉空白，便于比较老师的手写名称。</summary>
    public static string Normalize(string? value) =>
        (value ?? string.Empty)
            .Replace(" ", string.Empty, StringComparison.Ordinal)
            .Replace("\u3000", string.Empty, StringComparison.Ordinal)
            .Trim();

    /// <summary>占位行是否真的存在（配置了名称，且当天第 1 行确实是它）。</summary>
    public static bool LooksLikePreClassRow(string? firstRowSubject, string? label)
    {
        var name = Normalize(label);
        if (name.Length == 0)
        {
            return false;
        }

        return Normalize(firstRowSubject).Contains(name, StringComparison.Ordinal);
    }
}
