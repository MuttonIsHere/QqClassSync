namespace QqClassSync.Models;

/// <summary>
/// 一条调课改动记录：记录「某天的第几节课，从哪个科目改成了哪个科目」。
/// 用于单节课精准撤销——只看临时层的话分不清「本来就是这个科目」和「被我改过的」。
/// </summary>
/// <param name="Date">日期（只保留日期部分）。</param>
/// <param name="Lesson">第几节课（1 起）。</param>
/// <param name="OriginalSubjectId">改动前的科目 GUID。</param>
/// <param name="OriginalSubjectName">改动前的科目名（仅用于提示，不用来恢复）。</param>
/// <param name="NewSubjectId">改动后的科目 GUID。</param>
/// <param name="NewSubjectName">改动后的科目名（仅用于提示）。</param>
/// <param name="CreatedAt">记录时间。</param>
/// <param name="SourcePlatform">来源平台（QQ / 小橙看班）；旧日志没有该字段时为空。</param>
/// <param name="RawMessage">老师原话，用于胶囊历史里溯源与一键复制。</param>
/// <param name="Sender">发送人（QQ 通知的第一行）；取不到时为空。</param>
public sealed record LessonPatchRecord(
    DateTime Date,
    int Lesson,
    Guid OriginalSubjectId,
    string OriginalSubjectName,
    Guid NewSubjectId,
    string NewSubjectName,
    DateTime CreatedAt,
    string SourcePlatform = "",
    string RawMessage = "",
    string Sender = "")
{
    public override string ToString() =>
        $"{Date:yyyy-MM-dd} 第{Lesson}节 {OriginalSubjectName}→{NewSubjectName}";
}

/// <summary>
/// 某一天创建过的临时层记录：跨天撤销时要知道「这层是我建的」以及「原来这一天预定了哪张课表」。
/// 恢复时把预定课表放回去，避免把学校临时排的特殊课表弄丢。
/// </summary>
/// <param name="Date">临时层绑定的日期。</param>
/// <param name="OverlayId">临时层课表 GUID。</param>
/// <param name="OriginalOrderedClassPlanId">创建前这一天原有的预定课表；没有则为 null。</param>
/// <param name="CreatedAt">创建时间。</param>
public sealed record OverlayRecord(
    DateTime Date,
    Guid OverlayId,
    Guid? OriginalOrderedClassPlanId,
    DateTime CreatedAt);
