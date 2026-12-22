namespace QqClassSync.Models;

/// <summary>手动介入窗口里的一个节次选项：今天课表的当前科目与时段标签。</summary>
/// <param name="Lesson">第几节（按老师口径，1 起）。</param>
/// <param name="SubjectName">该节当前科目名。</param>
/// <param name="TimeLabel">时段 + 节次，如「下午第6节」。</param>
public sealed record ManualFixLessonOption(int Lesson, string SubjectName, string TimeLabel);

/// <summary>老师在手动介入窗口里选出的调课：第几节、原科目、新科目。</summary>
public sealed record ManualFixChoice(int Lesson, string FromSubject, string ToSubject);
