using QqClassSync.Models;

namespace QqClassSync.Services;

/// <summary>需要老师确认的请求类型。</summary>
public enum ConfirmationKind
{
    /// <summary>多候选节次：让老师选第几节。</summary>
    Clarification,

    /// <summary>AI 批量调课：让老师确认或忽略。</summary>
    Approval
}

/// <summary>胶囊上的一次确认请求（含发送人、内容、时间与候选）。</summary>
/// <param name="Kind">确认类型。</param>
/// <param name="Sender">发送人（QQ 通知的第一行；取不到时用来源标签）。</param>
/// <param name="Body">调课内容摘要。</param>
/// <param name="Source">来源（QQ / 小橙看班）。</param>
/// <param name="ReceivedAt">收到时间（本地）。</param>
/// <param name="ExpiresAt">过期时间。</param>
/// <param name="Candidates">候选节次（Clarification 类型使用）。</param>
/// <param name="Clarification">原反问请求（Clarification 类型使用）。</param>
/// <param name="Commands">待确认指令（Approval 类型使用）。</param>
/// <param name="IsUrgent">是否识别为紧急指令（无视上课/考试静默）。</param>
/// <param name="PendingCount">队列里还有多少条同类请求（用于「您有 X 条」提示）。</param>
public sealed record ConfirmationRequest(
    ConfirmationKind Kind,
    string Sender,
    string Body,
    string Source,
    DateTime ReceivedAt,
    DateTime ExpiresAt,
    IReadOnlyList<LessonCandidate> Candidates,
    TiaokeClarification? Clarification,
    IReadOnlyList<TiaokeCommand>? Commands,
    bool IsUrgent = false,
    int PendingCount = 1);

/// <summary>胶囊的最终选择：确认执行 / 取消。Lesson 为 0 表示不需要选节次。</summary>
public sealed record CapsuleChoice(bool Confirmed, int Lesson);

/// <summary>
/// 紧急指令识别：老师明确说「马上/立刻/急事」时，不受上课/考试静默限制。
/// 纯函数，便于单测。
/// </summary>
public static class UrgencyDetector
{
    private static readonly string[] Hints =
    [
        "马上", "立刻", "立即", "紧急", "急事", "十万火急", "火速",
        "赶紧", "快点", "现在就", "现在立刻", "尽快", "急！", "急!"
    ];

    public static bool IsUrgent(string? text) =>
        !string.IsNullOrWhiteSpace(text)
        && Hints.Any(hint => text.Contains(hint, StringComparison.Ordinal));
}
