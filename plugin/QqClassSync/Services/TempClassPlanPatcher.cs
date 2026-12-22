using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Shared.Models.Profile;
using Microsoft.Extensions.Logging;
using QqClassSync.Models;

namespace QqClassSync.Services;

/// <summary>
/// 把调课指令落到 ClassIsland 的「临时层课表」上。
///
/// 关键实现依据（读 ClassIsland 源码得出）：
///   - 今天该用哪张课表由 ILessonsService.GetClassPlanByDate() 选出
///     （预定课表 → 临时课表 → 课表组/时间规则匹配）。
///   - CreateTempClassPlan 会复制源课表并挂到 OrderedSchedules[今天]，补丁只影响今天。
///   - ClassPlan.Classes 与 TimeType==0 的时间点一一对应，第 X 节 = Classes[X-1]。
///   - 批量调课：全部改完后只 SaveProfile() 一次，避免连续落盘。
///   - 调用方必须保证在 UI 线程执行（否则会触发课表网格的跨线程异常）。
///
/// 单节课撤销依赖 <see cref="LessonUndoJournal"/> 记录「第几节 原科目→新科目」。
/// </summary>
public sealed class TempClassPlanPatcher(
    IProfileService profileService,
    ILessonsService lessonsService,
    IExactTimeService timeService,
    LessonUndoJournal journal,
    TiaokeSettings settings,
    ILogger<TempClassPlanPatcher> logger)
{
    /// <summary>
    /// 并发保护：QQ 与小橙看班两个输入源同时来指令时，保证改课表/撤销串行执行。
    /// 目前所有调用点都在 UI 线程（单轮询循环 + InvokeAsync），这里是廉价保险，
    /// 防止以后新增调用路径（比如别的插件、定时任务）造成档案写冲突。
    /// </summary>
    private readonly object _sync = new();

    // 当前这批补丁的来源信息（来源平台 / 发送人），由 ApplyBatch 设置，供日志记录使用。
    private string _patchSource = string.Empty;
    private string _patchSender = string.Empty;

    /// <summary>批量执行调课（Apply / Swap）。返回成功项与失败项，支持「部分成功」。</summary>
    public BatchPatchOutcome ApplyBatch(
        IReadOnlyList<TiaokeCommand> commands,
        string sourcePlatform = "",
        string sender = "")
    {
        lock (_sync)
        {
            _patchSource = sourcePlatform;
            _patchSender = sender;
            try
            {
                return ApplyBatchCore(commands);
            }
            finally
            {
                _patchSource = string.Empty;
                _patchSender = string.Empty;
            }
        }
    }

    /// <summary>最近 N 条调课记录（胶囊历史面板用）。</summary>
    public IReadOnlyList<LessonPatchRecord> GetRecentPatches(int count = 5) => journal.Recent(count);

    /// <summary>
    /// 手动介入窗口用：今天课表里每个节次的当前科目（按老师口径的节次 + 时段标签）。
    /// 读不到课表 / 今天没排课返回空列表，调用方据此给出明确提示。
    /// </summary>
    public IReadOnlyList<ManualFixLessonOption> GetTodayLessonOptions()
    {
        lock (_sync)
        {
            try
            {
                var today = timeService.GetCurrentLocalDateTime().Date;
                var plan = lessonsService.GetClassPlanByDate(today, out _);
                if (plan is null)
                {
                    return Array.Empty<ManualFixLessonOption>();
                }

                var profile = profileService.Profile;
                var offset = PreClassShift.ResolveOffset(settings.PreClassOffsetEnabled);
                var timetable = BuildTimetable(profile, plan, BuildSlots(plan, offset), offset);
                return timetable
                    .Where(item => !string.IsNullOrWhiteSpace(item.SubjectName))
                    .Select(item => new ManualFixLessonOption(
                        item.Lesson,
                        item.SubjectName,
                        LessonDisambiguator.Describe(item)))
                    .ToList();
            }
            catch (Exception ex)
            {
                TiaokeLog.Warn(logger, ex, "读取今日节次失败（手动介入）");
                return Array.Empty<ManualFixLessonOption>();
            }
        }
    }

    private BatchPatchOutcome ApplyBatchCore(IReadOnlyList<TiaokeCommand> commands)
    {
        var applied = new List<string>();
        var failures = new List<string>();
        var today = timeService.GetCurrentLocalDateTime().Date;

        // 1) 解析目标日期并分组：日期不合法（过去/太远）直接失败，不猜。
        var groups = new List<(DateTime Date, List<int> Indices)>();
        var byDate = new Dictionary<DateTime, List<int>>();
        for (var i = 0; i < commands.Count; i++)
        {
            var command = commands[i];
            if (!RelativeDateResolver.TryResolve(command.TargetDate, today, out var date, out var dateError))
            {
                var message = $"{command.LessonLabel}：{dateError}";
                failures.Add(message);
                TiaokeLog.Warn(logger, "目标日期无效：{Reason}", message);
                continue;
            }

            if (!byDate.TryGetValue(date, out var indices))
            {
                indices = new List<int>();
                byDate[date] = indices;
                groups.Add((date, indices));
            }

            indices.Add(i);
        }

        // 2) 每个日期单独跑一套「反查 → 校验 → 建临时层 → 写入」，互不影响。
        foreach (var (date, indices) in groups)
        {
            var clarification = ApplyForDate(date, indices, commands, today, applied, failures);
            if (clarification is not null)
            {
                return new BatchPatchOutcome(applied, failures, clarification);
            }
        }

        if (applied.Count == 0 && failures.Count == 0)
        {
            failures.Add("没有可执行的调课指令");
        }

        return new BatchPatchOutcome(applied, failures);
    }

    /// <summary>
    /// 在指定日期上执行一组调课。返回非 null 表示需要补充节次，整批暂停。
    /// </summary>
    private TiaokeClarification? ApplyForDate(
        DateTime date,
        IReadOnlyList<int> indices,
        IReadOnlyList<TiaokeCommand> allCommands,
        DateTime today,
        List<string> applied,
        List<string> failures)
    {
        var profile = profileService.Profile;
        var dateLabel = date == today ? string.Empty : RelativeDateResolver.Describe(date, today);
        var datePrefix = dateLabel.Length == 0 ? "今天" : dateLabel;

        var items = indices
            .Select(i => (Index: i, Command: allCommands[i]))
            .Where(x => x.Command.Kind is TiaokeCommandKind.Apply or TiaokeCommandKind.Swap)
            .ToList();
        if (items.Count == 0)
        {
            return null;
        }

        var plan = lessonsService.GetClassPlanByDate(date, out var planId);
        if (plan is null || planId is null)
        {
            failures.Add($"{datePrefix}暂无课表，无法调课");
            TiaokeLog.Warn(logger, "目标日期没有生效课表：{Date}", date);
            return null;
        }

        // 时段换算 + 科目落点：都基于「源课表」做，临时层是它的副本，结果一致。
        // 前置偏移（Pre-class shift）在这里统一生效：内部一律用「老师说的第 N 节」，
        // 只在最终写档案时换算成课表行，撤销/提示/日志都还是老师能看懂的说法。
        var offset = PreClassShift.ResolveOffset(settings.PreClassOffsetEnabled);
        var preClassLabel = settings.PreClassLabel;
        var candidates = BuildCandidates(profile);
        var slots = BuildSlots(plan, offset);
        var timetable = BuildTimetable(profile, plan, slots, offset);

        // 指向前置占位行的指令先归一化：它们不参与「第 N 节」反查，直接落到课表第 1 行。
        var targeted = ApplyPreClassTargeting(items, offset, preClassLabel);

        // 没有具体节次的指令：用 TargetTime / 原科目 / 任课老师去课表反查；多个候选就反问，不猜。
        var resolvedWorkItems = ResolveMissingLessons(
            targeted,
            timetable,
            candidates,
            allCommands,
            date == today ? string.Empty : datePrefix,
            failures,
            out var clarification);
        if (clarification is not null)
        {
            TiaokeLog.Info(logger,
                "调课需要补充节次：{Subject}（{Date}），候选 {Count} 个",
                clarification.SubjectName,
                date.ToString("yyyy-MM-dd"),
                clarification.Candidates.Count);
            return clarification;
        }

        var prepared = PrepareCommands(profile, plan, resolvedWorkItems, candidates, offset, failures);
        if (prepared.Count == 0)
        {
            if (failures.Count == 0)
            {
                failures.Add("没有可执行的调课指令");
            }

            return null;
        }

        // 冲突/越界校验：有任何阻断项就这一批不执行，避免写坏课表。
        var snapshot = BuildSnapshot(profile, plan, offset);
        var issues = CommandValidator.Validate(prepared.Select(p => p.Command).ToList(), snapshot);
        var blocks = issues.Where(i => i.Level == CommandIssueLevel.Block).ToList();
        if (blocks.Count > 0)
        {
            failures.AddRange(blocks.Select(i => i.Message).Distinct(StringComparer.Ordinal));
            TiaokeLog.Warn(logger, "调课指令存在冲突，已取消该日期：{Reasons}", string.Join("；", blocks.Select(i => i.Message)));
            return null;
        }

        foreach (var warning in issues.Where(i => i.Level == CommandIssueLevel.Warning))
        {
            TiaokeLog.Info(logger, "调课提示：{Message}", warning.Message);
        }

        // 建临时层：跨天时把 enableDateTime 传进去，ClassIsland 会把这次预定挂到目标日期。
        if (!plan.IsOverlay)
        {
            var originalOrderedId = profile.OrderedSchedules.TryGetValue(date, out var ordered)
                ? ordered.ClassPlanId
                : (Guid?)null;

            var overlayId = profileService.CreateTempClassPlan(planId.Value, enableDateTime: date);
            if (overlayId is null)
            {
                failures.Add($"{datePrefix}创建临时层失败（该日期可能已有临时层）");
                return null;
            }

            plan = profile.ClassPlans[overlayId.Value];
            journal.AddOverlay(new OverlayRecord(date, overlayId.Value, originalOrderedId, DateTime.Now));
            TiaokeLog.Info(logger, "已为 {Date} 创建临时层课表：{PlanId}", date.ToString("yyyy-MM-dd"), overlayId);
        }

        var appliedBefore = applied.Count;
        foreach (var item in prepared)
        {
            if (item.Command.Kind == TiaokeCommandKind.Swap)
            {
                ApplySwap(profile, plan, item.Command, offset, applied, failures);
            }
            else
            {
                ApplySingle(profile, plan, item, offset, applied, failures);
            }
        }

        if (applied.Count > appliedBefore)
        {
            // 每个日期只落盘一次；多日期批量时各日期互不影响。
            profileService.SaveProfile();
            journal.Save();
        }

        return null;
    }

    /// <summary>执行前的准备结果：指令 + 已确定的科目落点（互换时为空）。</summary>
    private sealed record PreparedCommand(
        TiaokeCommand Command,
        Guid TargetSubjectId,
        string TargetSubjectName,
        string MismatchNote);

    /// <summary>
    /// 开启前置偏移且指令点名了占位行（如「早读改数学」）时，标记为前置行指令：
    /// 节次清零、丢掉时段，直接落到课表第 1 行。
    /// </summary>
    private IReadOnlyList<(int Index, TiaokeCommand Command)> ApplyPreClassTargeting(
        IReadOnlyList<(int Index, TiaokeCommand Command)> workItems,
        int offset,
        string preClassLabel)
    {
        if (offset <= 0)
        {
            return workItems;
        }

        var result = new List<(int Index, TiaokeCommand Command)>(workItems.Count);
        foreach (var item in workItems)
        {
            if (PreClassShift.TargetsPreClass(item.Command, preClassLabel))
            {
                result.Add((item.Index, item.Command with
                {
                    IsPreClass = true,
                    Lesson = 0,
                    DayPart = string.Empty,
                    TargetTime = string.Empty
                }));
                TiaokeLog.Info(logger, "识别到前置行「{Label}」调课：直接改课表第 1 行", preClassLabel);
                continue;
            }

            result.Add(item);
        }

        return result;
    }

    /// <summary>
    /// 执行前的准备：时段换算、科目落点、去重。任何一条无法唯一确定就跳过并记失败，
    /// 不影响同一条消息里其他能确定的条目（部分成功）。
    /// </summary>
    private List<PreparedCommand> PrepareCommands(
        Profile profile,
        ClassPlan plan,
        IReadOnlyList<TiaokeCommand> workItems,
        IReadOnlyList<SubjectCandidate> candidates,
        int offset,
        List<string> failures)
    {
        var slots = BuildSlots(plan, offset);
        var prepared = new List<PreparedCommand>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var original in workItems)
        {
            var command = original;

            if (command.Lesson > 0 && !string.IsNullOrWhiteSpace(command.DayPart))
            {
                var resolved = LessonTimeResolver.Resolve(command.Lesson, command.DayPart, slots);
                if (!resolved.Success)
                {
                    failures.Add($"{command.DayPart}第{command.Lesson}节无法换算：{resolved.Reason}");
                    TiaokeLog.Warn(logger,
                        "时段换算失败：{Part}第{Lesson}节（{Reason}）",
                        command.DayPart,
                        command.Lesson,
                        resolved.Reason);
                    continue;
                }

                if (resolved.Lesson != command.Lesson)
                {
                    TiaokeLog.Info(logger,
                        "时段换算：{Part}第{Lesson}节 → 全天第{Resolved}节",
                        command.DayPart,
                        command.Lesson,
                        resolved.Lesson);
                }

                command = command with { Lesson = resolved.Lesson, DayPart = string.Empty };
            }

            if (command.Kind == TiaokeCommandKind.Swap)
            {
                var swapKey = $"S:{Math.Min(command.Lesson, command.SwapWith)}:{Math.Max(command.Lesson, command.SwapWith)}";
                if (seen.Add(swapKey))
                {
                    prepared.Add(new PreparedCommand(command, Guid.Empty, string.Empty, string.Empty));
                }

                continue;
            }

            var match = SubjectMatcher.Resolve(command.ToSubject, candidates);
            if (match.IsAmbiguous)
            {
                var names = string.Join("、", match.Candidates.Select(c => c.Name).Distinct(StringComparer.Ordinal));
                TiaokeLog.Warn(logger,
                    "第 {Lesson} 节的目标科目「{Subject}」有多个候选：{Candidates}，已跳过",
                    command.Lesson,
                    command.ToSubject,
                    names);
                failures.Add($"{command.LessonLabel}的目标科目「{command.ToSubject}」有多个候选：{names}；请改用完整科目名重发");
                continue;
            }

            if (!match.IsUnique)
            {
                var reason = match.Detail;
                if (!reason.Contains("地点", StringComparison.Ordinal))
                {
                    var available = string.Join("、", candidates
                        .Select(c => c.Name)
                        .Where(n => !string.IsNullOrWhiteSpace(n))
                        .Take(12));
                    reason = $"{reason}；可用科目：{available}";
                }

                TiaokeLog.Warn(logger, "第 {Lesson} 节无法确定目标科目：{Reason}", command.Lesson, reason);
                failures.Add($"{command.LessonLabel}：{reason}");
                continue;
            }

            var target = match.Match!;
            var applyKey = command.IsPreClass
                ? $"P:{target.Id}"
                : $"A:{command.Lesson}:{target.Id}";
            if (!seen.Add(applyKey))
            {
                continue;
            }

            prepared.Add(new PreparedCommand(
                command,
                target.Id,
                target.Name,
                BuildMismatchNote(profile, plan, command, candidates, offset)));
        }

        return prepared;
    }

    /// <summary>
    /// 原科目只用于提示：老师可能记错，但「换成什么」是明确的，不因此拒绝执行。
    /// </summary>
    private string BuildMismatchNote(
        Profile profile,
        ClassPlan plan,
        TiaokeCommand command,
        IReadOnlyList<SubjectCandidate> candidates,
        int offset)
    {
        var planIndex = command.IsPreClass ? 0 : PreClassShift.ToPlanIndex(command.Lesson, offset);
        if (string.IsNullOrWhiteSpace(command.FromSubject)
            || planIndex < 0
            || planIndex >= plan.Classes.Count)
        {
            return string.Empty;
        }

        var classInfo = plan.Classes[planIndex];
        var fromMatch = SubjectMatcher.Resolve(command.FromSubject, candidates);
        if (!fromMatch.IsUnique || fromMatch.Match!.Id == classInfo.SubjectId)
        {
            return string.Empty;
        }

        var actualName = profile.Subjects.TryGetValue(classInfo.SubjectId, out var subject)
            ? subject.Name ?? "(空)"
            : "(空)";
        TiaokeLog.Warn(logger,
            "{Lesson} 原科目不符：指令写的是 {From}，课表实际是 {Actual}（准备改为 {To}）",
            command.LessonLabel,
            fromMatch.Match!.Name,
            actualName,
            command.ToSubject);
        return $"（注意：你说的是{fromMatch.Match!.Name}，课表实际是{actualName}）";
    }

    /// <summary>
    /// 当天课表的时间点，节次按「老师说的第 N 节」编号（开启前置偏移时跳过第 1 行）。
    /// </summary>
    private static IReadOnlyList<LessonSlot> BuildSlots(ClassPlan plan, int offset)
    {
        var slots = new List<LessonSlot>();
        var layout = plan.TimeLayout;
        if (layout is null)
        {
            return slots;
        }

        var points = layout.Layouts
            .Where(item => item.TimeType == 0)
            .OrderBy(item => item.StartTime)
            .ToList();

        for (var i = Math.Clamp(offset, 0, PreClassShift.MaxOffset); i < points.Count; i++)
        {
            slots.Add(new LessonSlot(PreClassShift.ToLesson(i, offset), points[i].StartTime, points[i].EndTime));
        }

        return slots;
    }

    private static IReadOnlyList<TimetableLesson> BuildTimetable(
        Profile profile,
        ClassPlan plan,
        IReadOnlyList<LessonSlot> slots,
        int offset)
    {
        var lessons = new List<TimetableLesson>(plan.Classes.Count);
        for (var i = Math.Clamp(offset, 0, PreClassShift.MaxOffset); i < plan.Classes.Count; i++)
        {
            var subjectId = plan.Classes[i].SubjectId;
            var name = profile.Subjects.TryGetValue(subjectId, out var subject)
                ? subject.Name ?? string.Empty
                : string.Empty;
            var slotIndex = i - Math.Clamp(offset, 0, PreClassShift.MaxOffset);
            var start = slotIndex >= 0 && slotIndex < slots.Count ? slots[slotIndex].Start : (TimeSpan?)null;
            lessons.Add(new TimetableLesson(PreClassShift.ToLesson(i, offset), subjectId, name, start));
        }

        return lessons;
    }

    /// <summary>
    /// 没有 Lesson 的调课指令 → 用模糊时间/原科目/老师线索查目标日期的课表。
    /// 唯一命中就补上节次；多个候选返回反问请求；查不到记失败。
    /// </summary>
    private List<TiaokeCommand> ResolveMissingLessons(
        IReadOnlyList<(int Index, TiaokeCommand Command)> workItems,
        IReadOnlyList<TimetableLesson> timetable,
        IReadOnlyList<SubjectCandidate> candidates,
        IReadOnlyList<TiaokeCommand> allCommands,
        string dateLabel,
        List<string> failures,
        out TiaokeClarification? clarification)
    {
        clarification = null;
        var resolved = new List<TiaokeCommand>(workItems.Count);
        var prefix = dateLabel.Length == 0 ? string.Empty : dateLabel;

        for (var i = 0; i < workItems.Count; i++)
        {
            var (globalIndex, command) = workItems[i];
            if (command.Kind != TiaokeCommandKind.Apply || command.Lesson > 0 || command.IsPreClass)
            {
                resolved.Add(command);
                continue;
            }

            var result = LessonDisambiguator.Resolve(command, timetable, candidates);
            if (result.Success)
            {
                TiaokeLog.Info(logger,
                    "模糊时间反查：{From}→{To}（{Time}）锁定{Date}第 {Lesson} 节",
                    command.FromSubject,
                    command.ToSubject,
                    string.IsNullOrWhiteSpace(command.TargetTime) ? "未提时间" : command.TargetTime,
                    prefix.Length == 0 ? "今天" : prefix,
                    result.Lesson);
                resolved.Add(command with
                {
                    Lesson = result.Lesson,
                    DayPart = string.Empty
                });
                continue;
            }

            if (result.IsAmbiguous)
            {
                clarification = new TiaokeClarification(
                    result.SubjectName,
                    result.Candidates,
                    allCommands,
                    globalIndex,
                    prefix);
                return resolved;
            }

            failures.Add($"{prefix}{command.FromSubject}→{command.ToSubject}：{result.Reason}");
            TiaokeLog.Warn(logger,
                "无法推断节次：{From}→{To}（{Reason}）",
                command.FromSubject,
                command.ToSubject,
                result.Reason);
        }

        return resolved;
    }

    private static PlanSnapshot BuildSnapshot(Profile profile, ClassPlan plan, int offset)
    {
        var lessons = new List<PlanLessonInfo>(plan.Classes.Count);
        for (var i = Math.Clamp(offset, 0, PreClassShift.MaxOffset); i < plan.Classes.Count; i++)
        {
            var name = profile.Subjects.TryGetValue(plan.Classes[i].SubjectId, out var subject)
                ? subject.Name ?? "(空)"
                : "(空)";
            lessons.Add(new PlanLessonInfo(PreClassShift.ToLesson(i, offset), name));
        }

        return new PlanSnapshot(lessons.Count, lessons);
    }

    private static List<SubjectCandidate> BuildCandidates(Profile profile) =>
        profile.Subjects
            .Select(pair => new SubjectCandidate(
                pair.Key,
                pair.Value.Name ?? string.Empty,
                pair.Value.Initial ?? string.Empty,
                pair.Value.TeacherName ?? string.Empty))
            .Where(candidate => !string.IsNullOrWhiteSpace(candidate.Name))
            .ToList();

    /// <summary>
    /// 给 AI 提示词用的科目表（只含名称/简称/老师）。每次调用现读档案，老师改了科目表立即生效。
    /// </summary>
    public IReadOnlyList<SubjectCandidate> GetSubjectCatalog() => BuildCandidates(profileService.Profile);

    private void ApplySingle(
        Profile profile,
        ClassPlan plan,
        PreparedCommand prepared,
        int offset,
        List<string> applied,
        List<string> failures)
    {
        var command = prepared.Command;

        // 前置行固定第 1 行；普通节次按偏移换算成课表行。
        var planIndex = command.IsPreClass ? 0 : PreClassShift.ToPlanIndex(command.Lesson, offset);
        if (planIndex < 0 || planIndex >= plan.Classes.Count)
        {
            failures.Add($"{command.LessonLabel}超出今天课表范围（共 {PreClassShift.LogicalLessonCount(plan.Classes.Count, offset)} 节）");
            return;
        }

        var classInfo = plan.Classes[planIndex];
        var beforeName = profile.Subjects.TryGetValue(classInfo.SubjectId, out var beforeSubject)
            ? beforeSubject.Name
            : "(空)";

        if (classInfo.SubjectId == prepared.TargetSubjectId)
        {
            applied.Add($"{command.LessonLabel}本来就是{prepared.TargetSubjectName}（未变更）");
            return;
        }

        // 日志和撤销都按「课表行」记录（1 起），换开关不会让撤销找错行。
        journal.Add(new LessonPatchRecord(
            timeService.GetCurrentLocalDateTime().Date,
            planIndex + 1,
            classInfo.SubjectId,
            beforeName,
            prepared.TargetSubjectId,
            prepared.TargetSubjectName,
            DateTime.Now,
            _patchSource,
            command.RawText,
            _patchSender));

        classInfo.SubjectId = prepared.TargetSubjectId;
        classInfo.IsChangedClass = true;
        applied.Add($"{command.LessonLabel} {beforeName}→{prepared.TargetSubjectName}{prepared.MismatchNote}");
    }

    private void ApplySwap(
        Profile profile,
        ClassPlan plan,
        TiaokeCommand command,
        int offset,
        List<string> applied,
        List<string> failures)
    {
        var a = command.Lesson;
        var b = command.SwapWith;
        if (a == b)
        {
            failures.Add($"第{a}节不能和自己互换");
            return;
        }

        var indexA = PreClassShift.ToPlanIndex(a, offset);
        var indexB = PreClassShift.ToPlanIndex(b, offset);
        if (indexA < 0 || indexA >= plan.Classes.Count || indexB < 0 || indexB >= plan.Classes.Count)
        {
            failures.Add($"互换节次超出今天课表范围（第{a}节 / 第{b}节，共 {PreClassShift.LogicalLessonCount(plan.Classes.Count, offset)} 节）");
            return;
        }

        var classA = plan.Classes[indexA];
        var classB = plan.Classes[indexB];
        var subjectA = classA.SubjectId;
        var subjectB = classB.SubjectId;
        if (subjectA == subjectB)
        {
            failures.Add($"第{a}节和第{b}节科目相同，无需互换");
            return;
        }

        var nameA = profile.Subjects.TryGetValue(subjectA, out var sa) ? sa.Name : "(空)";
        var nameB = profile.Subjects.TryGetValue(subjectB, out var sb) ? sb.Name : "(空)";
        var today = timeService.GetCurrentLocalDateTime().Date;

        journal.Add(new LessonPatchRecord(today, indexA + 1, subjectA, nameA, subjectB, nameB, DateTime.Now, _patchSource, command.RawText, _patchSender));
        journal.Add(new LessonPatchRecord(today, indexB + 1, subjectB, nameB, subjectA, nameA, DateTime.Now, _patchSource, command.RawText, _patchSender));

        classA.SubjectId = subjectB;
        classB.SubjectId = subjectA;
        classA.IsChangedClass = true;
        classB.IsChangedClass = true;

        applied.Add($"第{a}节↔第{b}节 互换（{nameA}↔{nameB}）");
    }

    /// <summary>单条执行（保留给设置页等旧调用方）。</summary>
    public PatchOutcome Apply(TiaokeCommand command)
    {
        var batch = ApplyBatch([command]);
        if (batch.Applied.Count > 0)
        {
            return PatchOutcome.Ok(batch.Applied[0]);
        }

        return PatchOutcome.Fail(batch.Failures.FirstOrDefault() ?? "调课失败");
    }

    /// <summary>
    /// 批量撤销：默认撤销今天；lessons 为空表示撤销该日期全部。
    /// </summary>
    public BatchPatchOutcome UndoLessons(IReadOnlyList<int> lessons) =>
        UndoLessons(timeService.GetCurrentLocalDateTime().Date, lessons);

    /// <summary>按日期撤销：跨天调课只回滚目标日期，绝不碰今天。</summary>
    public BatchPatchOutcome UndoLessons(DateTime date, IReadOnlyList<int> lessons)
    {
        lock (_sync)
        {
            return UndoLessonsCore(date.Date, lessons);
        }
    }

    /// <summary>按老师的日期说法撤销（今天/明天/下周一…）；日期不合法时直接失败，不猜。</summary>
    public BatchPatchOutcome UndoLessons(string? targetDateToken, IReadOnlyList<int> lessons)
    {
        var today = timeService.GetCurrentLocalDateTime().Date;
        if (!RelativeDateResolver.TryResolve(targetDateToken, today, out var date, out var error))
        {
            return new BatchPatchOutcome(Array.Empty<string>(), [$"撤销失败：{error}"]);
        }

        return UndoLessons(date, lessons);
    }

    private BatchPatchOutcome UndoLessonsCore(DateTime date, IReadOnlyList<int> lessons)
    {
        var applied = new List<string>();
        var failures = new List<string>();
        var profile = profileService.Profile;
        var today = timeService.GetCurrentLocalDateTime().Date;
        var label = date == today ? string.Empty : RelativeDateResolver.Describe(date, today);
        var prefix = label;

        var plan = lessonsService.GetClassPlanByDate(date, out var planId);
        if (plan is null || planId is null)
        {
            failures.Add($"{prefix}暂无课表，无法撤销");
            return new BatchPatchOutcome(applied, failures);
        }

        if (!plan.IsOverlay)
        {
            failures.Add($"{prefix}没有临时层课表，无需撤销");
            return new BatchPatchOutcome(applied, failures);
        }

        if (lessons.Count == 0)
        {
            RemoveOverlayForDate(profile, date, planId.Value);
            journal.Clear(date);
            journal.Save();
            profileService.SaveProfile();
            TiaokeLog.Info(logger, "已清除 {Date} 的临时层课表（撤销全部调课）", date.ToString("yyyy-MM-dd"));
            applied.Add($"已撤销{prefix}全部调课");
            return new BatchPatchOutcome(applied, failures);
        }

        var offset = PreClassShift.ResolveOffset(settings.PreClassOffsetEnabled);
        foreach (var lesson in lessons.Distinct().OrderBy(x => x))
        {
            var planIndex = PreClassShift.ToPlanIndex(lesson, offset);
            if (planIndex < 0 || planIndex >= plan.Classes.Count)
            {
                failures.Add($"第{lesson}节超出{prefix}课表范围（共 {PreClassShift.LogicalLessonCount(plan.Classes.Count, offset)} 节）");
                continue;
            }

            // 日志按「课表行」存，撤销时把老师的节次换算成同一套行号再查。
            var row = planIndex + 1;
            var record = journal.TakeLast(date, row);
            var originalId = Guid.Empty;
            var originalName = string.Empty;
            if (record is not null)
            {
                originalId = record.OriginalSubjectId;
                originalName = record.OriginalSubjectName;
            }
            else if (!TryReadOriginalFromSource(profile, plan, planIndex, out originalId, out originalName))
            {
                failures.Add($"第{lesson}节找不到原课表信息，无法撤销");
                continue;
            }

            var classInfo = plan.Classes[planIndex];
            classInfo.SubjectId = originalId;
            classInfo.IsChangedClass = false;
            applied.Add($"{prefix}第{lesson}节→{originalName}");
        }

        if (applied.Count > 0)
        {
            journal.Save();
            profileService.SaveProfile();
            TiaokeLog.Info(logger, "已撤销 {Count} 节的调课：{Items}", applied.Count, string.Join("；", applied));
        }

        // 所有节次都回到源课表 → 清掉该日期的临时层，避免一直挂着「（临时层）」。
        if (applied.Count > 0 && IsIdenticalToSource(profile, plan))
        {
            RemoveOverlayForDate(profile, date, planId.Value);
            journal.Clear(date);
            journal.Save();
            profileService.SaveProfile();
            applied.Add("（已无调课，临时层已清除）");
        }

        return new BatchPatchOutcome(applied, failures);
    }

    /// <summary>
    /// 删除指定日期的临时层：恢复该日期原有的预定课表（如果有），
    /// 并清掉指向它的 OverlayClassPlanId。
    /// </summary>
    private void RemoveOverlayForDate(Profile profile, DateTime date, Guid overlayId)
    {
        profile.OrderedSchedules.Remove(date);
        profile.ClassPlans.Remove(overlayId);
        if (profile.OverlayClassPlanId == overlayId)
        {
            profile.OverlayClassPlanId = null;
        }

        var record = journal.FindOverlay(date);
        if (record?.OriginalOrderedClassPlanId is { } original
            && profile.ClassPlans.ContainsKey(original))
        {
            profile.OrderedSchedules[date] = new OrderedSchedule { ClassPlanId = original };
        }

        journal.RemoveOverlay(date);
    }

    /// <summary>撤销单节课（保留给设置页）。</summary>
    public PatchOutcome UndoLesson(int lesson)
    {
        var batch = UndoLessons([lesson]);
        if (batch.Applied.Count > 0)
        {
            var extra = batch.Applied.Count > 1 ? "；" + string.Join("；", batch.Applied.Skip(1)) : string.Empty;
            return PatchOutcome.Ok(batch.Applied[0] + extra);
        }

        return PatchOutcome.Fail(batch.Failures.FirstOrDefault() ?? "撤销失败");
    }

    /// <summary>撤销整天（保留给设置页）。</summary>
    public PatchOutcome Undo()
    {
        var batch = UndoLessons([]);
        if (batch.Applied.Count > 0)
        {
            return PatchOutcome.Ok(batch.Applied[0]);
        }

        return PatchOutcome.Fail(batch.Failures.FirstOrDefault() ?? "撤销失败");
    }

    /// <summary>诊断用：描述今天解析出来的课表。</summary>
    public string DescribeTodayPlan()
    {
        var today = timeService.GetCurrentLocalDateTime().Date;
        var plan = lessonsService.GetClassPlanByDate(today, out _);
        if (plan is null)
        {
            return "无（今天没有生效的课表）";
        }

        var patches = journal.ForDate(today).Count;
        var suffix = plan.IsOverlay
            ? $"（临时层{(patches > 0 ? $"，{patches} 处调课" : string.Empty)}）"
            : string.Empty;

        var offset = PreClassShift.ResolveOffset(settings.PreClassOffsetEnabled);
        var shiftNote = offset > 0
            ? $"，已启用前置偏移：第 1 节对应课表第 2 行（占位行：{(string.IsNullOrWhiteSpace(settings.PreClassLabel) ? "未命名" : settings.PreClassLabel)}）"
            : string.Empty;

        return $"「{plan.Name}」共 {plan.Classes.Count} 行{shiftNote}{suffix}";
    }

    private static bool TryReadOriginalFromSource(
        Profile profile,
        ClassPlan overlayPlan,
        int planIndex,
        out Guid subjectId,
        out string subjectName)
    {
        subjectId = Guid.Empty;
        subjectName = string.Empty;

        if (overlayPlan.OverlaySourceId is not { } sourceId
            || !profile.ClassPlans.TryGetValue(sourceId, out var sourcePlan)
            || planIndex < 0
            || planIndex >= sourcePlan.Classes.Count)
        {
            return false;
        }

        subjectId = sourcePlan.Classes[planIndex].SubjectId;
        subjectName = profile.Subjects.TryGetValue(subjectId, out var subject) ? subject.Name : "(空)";
        return true;
    }

    private static bool IsIdenticalToSource(Profile profile, ClassPlan overlayPlan)
    {
        if (overlayPlan.OverlaySourceId is not { } sourceId
            || !profile.ClassPlans.TryGetValue(sourceId, out var sourcePlan)
            || overlayPlan.Classes.Count != sourcePlan.Classes.Count)
        {
            return false;
        }

        for (var i = 0; i < overlayPlan.Classes.Count; i++)
        {
            if (overlayPlan.Classes[i].SubjectId != sourcePlan.Classes[i].SubjectId)
            {
                return false;
            }
        }

        return true;
    }
}
