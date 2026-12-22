using System.Collections.Concurrent;
using Avalonia.Threading;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Core.Abstractions.Services.NotificationProviders;
using ClassIsland.Core.Attributes;
using ClassIsland.Core.Models.Notification;
using ClassIsland.Shared.Enums;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using QqClassSync.Models;
using Windows.UI.Notifications.Management;

namespace QqClassSync.Services;

/// <summary>
/// 提醒提供方 + 后台轮询宿主。
/// 之所以继承 NotificationProviderBase：这样可以用 ShowNotification 把提醒推给 ClassIsland
/// 的提醒渠道（大屏/遮罩/语音都走宿主既有配置），而不是自己造一套弹窗。
///
/// 生命周期说明：宿主按 IHostedService 顺序启动，实测有其它插件在 StartAsync 里抛异常，
/// 会让后续服务直接不启动。所以轮询循环在构造函数里就起，不依赖宿主调用 StartAsync。
/// </summary>
[NotificationProviderInfo(
    "b7f3c1a2-5d4e-4f6a-9b8c-0d1e2f3a4b5c",
    "不想换课表",
    "\uE02B",
    "监听 QQ 群聊中的「#调课」消息，自动修改临时层课表并提醒。")]
public sealed class TiaokeNotificationProvider : NotificationProviderBase, IHostedService
{
    private readonly TiaokeSettings _settings;
    private readonly QqToastScanner _scanner;
    private readonly TiaokeParser _parser;
    private readonly AiTiaokeParser _aiParser;
    private readonly TempClassPlanPatcher _patcher;
    private readonly ILessonsService _lessonsService;
    private readonly ILogger<TiaokeNotificationProvider> _logger;

    private readonly object _lifecycleLock = new();
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private bool _warnedAboutAccess;
    private IReadOnlyList<TiaokeCommand>? _pendingCommands;
    private DateTime _pendingExpiresAt;
    private string _pendingSource = "QQ";
    private PendingClarification? _pendingClarification;
    private Views.ManualPickWindow? _manualPickWindow;
    private Views.ConfirmCapsuleWindow? _capsule;
    private bool _aiUnconfiguredLogged;
    private string _currentSender = string.Empty;

    // 识别不了 → 手动介入窗口（按钮式）。队列与窗口状态用 _manualFixLock 保护。
    private readonly object _manualFixLock = new();
    private readonly Queue<ManualFixTask> _manualFixQueue = new();
    private Views.ManualFixWindow? _manualFixWindow;
    private bool _manualFixShowing;
    private string _manualFixActiveText = string.Empty;

    /// <summary>上课/考试期间攒下的待确认请求，下课后按顺序弹。</summary>
    private readonly List<ConfirmationRequest> _deferred = [];

    /// <summary>胶囊正忙时排队的请求，处理完当前这条再弹。</summary>
    private readonly List<ConfirmationRequest> _waiting = [];

    private sealed record PendingClarification(
        TiaokeClarification Request,
        string Source,
        DateTime ExpiresAt);

    /// <summary>一条没识别出来、等待手动介入的通知。</summary>
    private sealed record ManualFixTask(string Text, string Source, string Sender);

    /// <summary>其它插件（如「小橙看班联动」）转发进来的消息队列。</summary>
    private readonly ConcurrentQueue<(string Text, string Source)> _externalInbox = new();

    public TiaokeNotificationProvider(
        TiaokeSettings settings,
        QqToastScanner scanner,
        TiaokeParser parser,
        AiTiaokeParser aiParser,
        TempClassPlanPatcher patcher,
        ILessonsService lessonsService,
        ILogger<TiaokeNotificationProvider> logger)
    {
        _settings = settings;
        _scanner = scanner;
        _parser = parser;
        _aiParser = aiParser;
        _patcher = patcher;
        _lessonsService = lessonsService;
        _logger = logger;

        // AI 提示词里带上本校科目表（只含名称/简称/老师），把「道法」「电脑」这类说法归一。
        // 每次调用现读档案，老师改完科目表不需要重启。
        _aiParser.SubjectCatalogProvider = _patcher.GetSubjectCatalog;

        // 让其它插件能通过反射找到本插件并投递消息（见 Bridge/TiaokeBridge.cs）。
        Bridge.TiaokeBridge.Provider = this;

        lock (_lifecycleLock)
        {
            _cts = new CancellationTokenSource();
            _loop = Task.Run(() => RunAsync(_cts.Token), CancellationToken.None);
        }

        TiaokeLog.Info(_logger, 
            "不想换课表已启动（间隔 {Interval}s，关键词 {Keyword}，自动应用 {AutoApply}）",
            settings.ScanIntervalSeconds, settings.Keyword, settings.AutoApply);
        TiaokeLog.Info(_logger, "今天生效的课表：{Plan}", patcher.DescribeTodayPlan());
        TiaokeLog.Info(_logger, 
            "AI 解析：{Status}",
            AiParsePolicy.DescribeStatus(settings.AiEnabled, settings.AiApiKey, settings.AiBaseUrl, settings.AiModel));
    }

    Task IHostedService.StartAsync(CancellationToken cancellationToken)
    {
        // 构造函数里已经启动；这里只做幂等确认。
        return Task.CompletedTask;
    }

    async Task IHostedService.StopAsync(CancellationToken cancellationToken)
    {
        Task? loop;
        CancellationTokenSource? cts;
        lock (_lifecycleLock)
        {
            loop = _loop;
            cts = _cts;
        }

        if (loop is null || cts is null)
        {
            return;
        }

        TiaokeLog.Info(_logger, "不想换课表正在停止…");
        CloseCapsule();
        CloseManualFix();
        await cts.CancelAsync();
        try
        {
            await loop.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // 正常停止。
        }

        lock (_lifecycleLock)
        {
            if (ReferenceEquals(_loop, loop))
            {
                _loop = null;
                _cts = null;
                cts.Dispose();
            }
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        var failures = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                // 支持热更新配置：改了 Settings.json 无需重启 ClassIsland。
                _settings.ReloadIfChanged();

                // 上课/考试结束后，把攒下的确认请求放出来。
                FlushDeferredIfReady();

                // 识别失败攒下的手动介入请求：没在静默、且没有窗口在处理时弹下一个。
                TryShowNextManualFix();

                if (!_settings.Enabled)
                {
                    // 监听关闭时丢弃外部消息，避免重新开启后处理一堆过期指令。
                    while (_externalInbox.TryDequeue(out _))
                    {
                    }
                }
                else
                {
                    // 其它插件（如「小橙看班联动」）转发进来的消息：与 QQ 消息走同一套解析管线。
                    while (_externalInbox.TryDequeue(out var external))
                    {
                        try
                        {
                            await HandleTextAsync(external.Text, external.Source, external.Source, cancellationToken);
                        }
                        catch (Exception ex)
                        {
                            TiaokeLog.Warn(_logger, ex, "处理外部消息失败（来源：{Source}）", external.Source);
                        }
                    }
                }

                if (_settings.Enabled)
                {
                    var toasts = await _scanner.ScanAsync(cancellationToken);

                    if (_scanner.AccessStatus != UserNotificationListenerAccessStatus.Allowed
                        && !_warnedAboutAccess)
                    {
                        _warnedAboutAccess = true;
                        Show("不想换课表", "没有通知监听权限，无法读取 QQ 消息。请检查 Windows 通知设置后重启 ClassIsland。");
                    }

                    foreach (var toast in toasts)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        try
                        {
                            await HandleToastAsync(toast, cancellationToken);
                        }
                        catch (Exception ex)
                        {
                            // 单条消息处理失败不影响后续消息。
                            TiaokeLog.Warn(_logger, ex, "处理 QQ Toast #{Id} 失败", toast.Id);
                        }
                    }

                    failures = 0;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                failures++;
                TiaokeLog.Warn(_logger, ex, "调课同步轮询失败（连续 {Failures} 次）", failures);
            }

            // 连续失败时退避，避免刷屏；成功后恢复用户配置的间隔。
            var delay = failures > 0
                ? TimeSpan.FromSeconds(Math.Min(30, 1 << Math.Min(failures, 5)))
                : TimeSpan.FromSeconds(Math.Clamp(_settings.ScanIntervalSeconds, 0.3, 10));

            try
            {
                await Task.Delay(delay, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task HandleToastAsync(ToastSnapshot toast, CancellationToken cancellationToken)
    {
        // QQ 的 Toast 通常把发送者放在第一个文本元素里。
        var sender = toast.Texts.FirstOrDefault() ?? "QQ";
        await HandleTextAsync(toast.FullText, "QQ", sender, cancellationToken);
    }

    /// <summary>
    /// 处理一条文本（QQ Toast，或其它插件经 <see cref="Bridge.TiaokeBridge"/> 转发过来的消息）。
    /// </summary>
    /// <param name="text">消息正文。</param>
    /// <param name="source">来源标签（QQ / 小橙看班 / …），用于提醒里标注来源。</param>
    /// <param name="sender">发送人（显示在胶囊上）。</param>
    private async Task HandleTextAsync(string text, string source, string sender, CancellationToken cancellationToken)
    {
        _currentSender = string.IsNullOrWhiteSpace(sender) ? source : sender;
        var isExternal = !string.Equals(source, "QQ", StringComparison.OrdinalIgnoreCase);
        if (isExternal)
        {
            // 外部来源（小橙看班）没有 QQ Toast 日志，进来先留一条摘要，便于排查「通知没识别」。
            TiaokeLog.Info(_logger, "收到外部消息（来源：{Source}）：{Preview}", source, Preview(text));
        }

        // 反问优先：老师回复「#确认 3」时，把候选节次填回原指令再执行。
        if (_pendingClarification is { } pendingClarification)
        {
            if (DateTime.Now > pendingClarification.ExpiresAt)
            {
                _pendingClarification = null;
                Show("需要确认节次", "这次调课反问已过期（超过 10 分钟），请重新发送");
                return;
            }

            if (ClarificationReply.TryParse(text, out var chosenLesson))
            {
                var candidate = pendingClarification.Request.Candidates
                    .FirstOrDefault(item => item.Lesson == chosenLesson);
                if (candidate is null)
                {
                    Show("需要确认节次",
                        $"没有第{chosenLesson}节这个候选。{pendingClarification.Request.BuildQuestion()}");
                    return;
                }

                _pendingClarification = null;
                CloseManualPick();
                CloseCapsule();
                TiaokeLog.Info(_logger, "老师确认节次：第 {Lesson} 节", chosenLesson);
                await ApplyClarificationAsync(pendingClarification.Request, chosenLesson, pendingClarification.Source);
                return;
            }

            if (TiaokeParser.IsConfirmText(text))
            {
                // 只回「#确认」不够，必须带节次；把问题再抛一次。
                Show("需要确认节次", pendingClarification.Request.BuildQuestion());
                return;
            }
        }

        // 先处理「待确认 AI 调课」的操作词：#确认 应用、#放弃 取消。
        if (TiaokeParser.IsConfirmText(text))
        {
            await ApplyPendingAiCommandAsync(cancellationToken);
            return;
        }

        if (TiaokeParser.IsDropText(text))
        {
            if (_pendingCommands is not null)
            {
                _pendingCommands = null;
                Show("调课待确认", $"{Prefix(source)}已放弃待确认的 AI 调课");
            }

            if (_pendingClarification is not null)
            {
                _pendingClarification = null;
                CloseManualPick();
                CloseCapsule();
                Show("需要确认节次", $"{Prefix(source)}已取消这次调课");
            }

            return;
        }

        // 入口闸门：
        //   - 命中关键词/撤销词 → 走正则（快、免费）；
        //   - AI 已配置且消息像调课意图（如「今天第三节课不上了，让数学老师来上」）→ 允许进入 AI。
        var mentionsCommand = _parser.MentionsCommand(text, _settings.Keyword, allowLooseNaturalLanguage: isExternal);
        var looksLikeIntent = AiParsePolicy.LooksLikeIntent(text);
        var aiReady = _aiParser.IsConfigured;

        if (looksLikeIntent && !aiReady && _settings.AiEnabled && !_aiUnconfiguredLogged)
        {
            // 只记一次，避免同一段未配置期内每条消息都刷屏；配置修好后会自动复位。
            _aiUnconfiguredLogged = true;
            TiaokeLog.Info(_logger, "[AI] 跳过：接口未配置");
        }
        else if (aiReady)
        {
            _aiUnconfiguredLogged = false;
        }

        var aiCandidate = aiReady && looksLikeIntent;
        if (!mentionsCommand && !aiCandidate)
        {
            // 识别不了别吞掉：像调课（或外部正式通知带调课线索）就弹按钮让老师手动介入。
            if (ManualFixPolicy.ShouldOfferManualFix(text, isExternal, mentionsCommand, looksLikeIntent))
            {
                EnqueueManualFix(text, source, _currentSender, "未命中触发词 / 句式");
                return;
            }

            if (isExternal)
            {
                TiaokeLog.Info(_logger, "外部消息未命中调课触发词 / 句式，已忽略（来源：{Source}）", source);
            }

            return;
        }

        // 先用正则：命中就结束（快、免费、离线可靠）。
        // 没命中且 AI 候选时，才尝试 AI 模糊解析；AI 不可用/失败会返回 null，自动回退。
        var parse = _parser.Parse(text, _settings.Keyword, allowLooseNaturalLanguage: isExternal);
        var fromAi = false;
        string? aiFailureReason = null;
        if (!parse.Success && aiCandidate)
        {
            var aiResult = await _aiParser.TryParseAsync(text, cancellationToken);
            if (aiResult is { Success: true })
            {
                parse = aiResult;
                fromAi = true;
            }
            else if (aiResult is { Success: false } && !string.IsNullOrWhiteSpace(aiResult.Reason))
            {
                // AI 识别出了意图但无法安全落地（如「下午第3节和第5节互换」），把原因告诉老师。
                aiFailureReason = aiResult.Reason;
            }
        }

        if (!parse.Success)
        {
            if (mentionsCommand || isExternal)
            {
                TiaokeLog.Warn(_logger, "调课解析失败（来源：{Source}）：{Reason}", source, parse.Reason);
            }

            // 识别不了别只弹一条没有按钮的提示：弹出手动介入窗口，让老师点两下自己改。
            if (ManualFixPolicy.ShouldOfferManualFix(text, isExternal, mentionsCommand, looksLikeIntent))
            {
                EnqueueManualFix(text, source, _currentSender, aiFailureReason ?? parse.Reason);
                return;
            }

            if (aiFailureReason is not null)
            {
                Show("AI 调课未执行", $"{Prefix(source)}{aiFailureReason}");
                return;
            }

            // 只有「明确发了指令词」的消息才提示格式错误；闲聊类消息保持安静。
            if (mentionsCommand && _settings.NotifyOnParseFailure)
            {
                Show("调课解析失败", $"{Prefix(source)}收到一条调课消息，但{parse.Reason}");
            }

            return;
        }

        var commands = parse.Commands;
        TiaokeLog.Info(_logger, 
            "解析到 {Count} 条指令（来源：{Parser} / {Source}）",
            commands.Count,
            fromAi ? "AI" : "正则",
            source);

        if (!_settings.AutoApply)
        {
            Show("调课（预览）", $"{Prefix(source)}解析到：{Describe(commands)}，当前为干跑模式，未执行");
            return;
        }

        // AI 解析的结果：只在用户设置「总是先确认」、模型低置信度或自报歧义时挂起；
        // 高置信度且无歧义的结果直接执行（执行层遇到多候选节次仍会弹澄清，不会瞎猜）。
        if (AiParsePolicy.RequiresManualConfirmation(fromAi, _settings.AiConfirmBeforeSend, parse.NeedsConfirmation))
        {
            _pendingCommands = commands;
            _pendingSource = source;
            _pendingExpiresAt = DateTime.Now.AddMinutes(5);
            var reason = parse.NeedsConfirmation && !string.IsNullOrWhiteSpace(parse.ConfirmationReason)
                ? $"（{parse.ConfirmationReason}）"
                : string.Empty;

            var request = new ConfirmationRequest(
                ConfirmationKind.Approval,
                _currentSender,
                $"检测到批量调课：{Describe(commands)}{reason}",
                source,
                DateTime.Now,
                _pendingExpiresAt,
                Array.Empty<LessonCandidate>(),
                null,
                commands,
                UrgencyDetector.IsUrgent(text));

            await PresentConfirmationAsync(request, cancellationToken);
            return;
        }

        await ApplyCommandsAndNotifyAsync(commands, source, cancellationToken);
    }

    /// <summary>日志摘要：压成单行并限制长度（小橙看班通知可能带换行）。</summary>
    private static string Preview(string? text, int maxChars = 120)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var oneLine = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        while (oneLine.Contains("  ", StringComparison.Ordinal))
        {
            oneLine = oneLine.Replace("  ", " ", StringComparison.Ordinal);
        }

        return oneLine.Length <= maxChars ? oneLine : oneLine[..maxChars] + "…";
    }

    /// <summary>把指令列表渲染成「1. 第3节 语文→数学；2. 第5节 英语→物理」。</summary>
    private static string Describe(IReadOnlyList<TiaokeCommand> commands) =>
        commands.Count == 1
            ? commands[0].ToString()
            : string.Join("；", commands.Select((c, index) => $"{index + 1}. {c}"));

    /// <summary>
    /// 来源前缀：QQ 不显示，其它来源（如小橙看班）在提醒正文里标注，方便分辨消息从哪来。
    /// </summary>
    private static string Prefix(string source) =>
        string.Equals(source, "QQ", StringComparison.OrdinalIgnoreCase) ? string.Empty : $"【来源：{source}】";

    /// <summary>
    /// 供其它插件投递消息（经 <see cref="Bridge.TiaokeBridge"/> 调用）。线程安全。
    /// </summary>
    public bool SubmitExternal(string? text, string? source)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        _externalInbox.Enqueue((text, string.IsNullOrWhiteSpace(source) ? "外部" : source!));
        return true;
    }

    /// <summary>
    /// 执行一批调课/撤销并弹出结果提醒。返回是否有成功项（异常时返回 false，便于保留待确认状态）。
    ///
    /// 注意：必须在 UI 线程执行。CreateTempClassPlan() 会修改 Profile.OverlayClassPlanId，
    /// 触发 ClassIsland 课表网格（Avalonia 控件）的响应式刷新；在后台线程调用会抛
    /// "Call from invalid thread"。
    /// </summary>
    private async Task<bool> ApplyCommandsAndNotifyAsync(
        IReadOnlyList<TiaokeCommand> commands,
        string source,
        CancellationToken cancellationToken,
        string? senderOverride = null)
    {
        BatchPatchOutcome outcome;
        try
        {
            outcome = await Dispatcher.UIThread.InvokeAsync(() => ExecuteOnUiThread(commands, source, senderOverride));
        }
        catch (Exception ex)
        {
            // 不再静默：日志写清楚，提醒也告诉用户去看日志。
            TiaokeLog.Warn(_logger, ex, "执行调课失败（{Count} 条 / {Source}）", commands.Count, source);
            Show("调课失败", $"{Prefix(source)}{Describe(commands)}：执行时出错（{ex.GetType().Name}），详情见 ClassIsland 日志");
            return false;
        }

        if (outcome.Clarification is { } clarification)
        {
            _pendingClarification = new PendingClarification(
                clarification,
                source,
                DateTime.Now.AddMinutes(5));

            var body = $"检测到调课：{Describe(clarification.Commands)}";
            var request = new ConfirmationRequest(
                ConfirmationKind.Clarification,
                _currentSender,
                body,
                source,
                DateTime.Now,
                DateTime.Now.AddMinutes(5),
                clarification.Candidates,
                clarification,
                clarification.Commands,
                UrgencyDetector.IsUrgent(clarification.Commands.FirstOrDefault()?.RawText));

            // 悬浮胶囊优先；关掉胶囊再退回大屏选择框；都不行就文字反问。
            if (_settings.CapsuleEnabled)
            {
                await PresentConfirmationAsync(request, cancellationToken);
                return false;
            }

            if (_settings.ScreenPickEnabled && await TryShowManualPickAsync(clarification, source))
            {
                Show("调课待确认", $"{Prefix(source)}有 {clarification.Candidates.Count} 个候选节次，已弹出选择框（5 分钟内有效）");
                return false;
            }

            Show("需要确认节次", $"{Prefix(source)}{clarification.BuildQuestion()}");
            return false;
        }

        var title = (outcome.AnyApplied, outcome.Failures.Count) switch
        {
            (true, 0) => "调课已执行",
            (true, _) => "调课部分成功",
            _ => "调课失败"
        };

        // 全部成功时用傲娇口吻回话：优先取 AI 给的 Quip，没有就按调课内容拼一句。
        var notifyBody = (outcome.AnyApplied, outcome.Failures.Count) is (true, 0)
            ? $"{Prefix(source)}{FirstQuip(commands) ?? BuildQuip(commands)}"
            : $"{Prefix(source)}{outcome.Summary()}";

        Show(title, notifyBody);
        return outcome.AnyApplied;
    }

    /// <summary>取这批指令里第一条非空傲娇短句（AI 生成的）。</summary>
    private static string? FirstQuip(IReadOnlyList<TiaokeCommand> commands) =>
        commands.Select(c => c.Quip?.Trim())
            .FirstOrDefault(q => !string.IsNullOrWhiteSpace(q));

    /// <summary>
    /// 没有 AI 傲娇短句时的兜底：按调课内容拼一句，语气与「不想换课表」人设一致。
    /// 纯字符串拼接、不走 AI，保证确定性与零额外开销。
    /// </summary>
    private static string BuildQuip(IReadOnlyList<TiaokeCommand> commands)
    {
        var applied = commands.Where(c => c.Kind != TiaokeCommandKind.Undo).ToList();
        if (applied.Count == 0)
        {
            return "行吧，撤销了。下次别这么折腾。";
        }

        var first = applied[0];
        var lessonLabel = first.Lesson > 0 ? $"第{first.Lesson}节" : "这节课";
        var target = string.IsNullOrWhiteSpace(first.FromSubject)
            ? $"{lessonLabel}换成{first.ToSubject}"
            : $"{lessonLabel}{first.FromSubject}换成{first.ToSubject}";

        return applied.Count == 1
            ? $"收到，勉强帮您把{target}了。"
            : $"收到，勉强帮您把{target}等 {applied.Count} 节都改了。";
    }

    /// <summary>在 UI 线程内执行：撤销 + 调课/互换，汇总成「部分成功」结果。</summary>
    private BatchPatchOutcome ExecuteOnUiThread(IReadOnlyList<TiaokeCommand> commands, string source, string? senderOverride = null)
    {
        var applied = new List<string>();
        var failures = new List<string>();

        var undoCommands = commands.Where(c => c.Kind == TiaokeCommandKind.Undo).ToList();
        if (undoCommands.Count > 0)
        {
            // 按日期分组：撤销「明天」的调课绝不能动今天。
            foreach (var group in undoCommands.GroupBy(c => c.TargetDate?.Trim() ?? string.Empty))
            {
                var lessons = group.Where(c => c.Lesson > 0).Select(c => c.Lesson).Distinct().ToList();
                var undoAll = group.Any(c => c.Lesson <= 0);
                var undoOutcome = _patcher.UndoLessons(group.Key, undoAll ? Array.Empty<int>() : lessons);
                applied.AddRange(undoOutcome.Applied);
                failures.AddRange(undoOutcome.Failures);
            }
        }

        var workCommands = commands.Where(c => c.Kind != TiaokeCommandKind.Undo).ToList();
        TiaokeClarification? clarification = null;
        if (workCommands.Count > 0)
        {
            var applyOutcome = _patcher.ApplyBatch(workCommands, source, senderOverride ?? _currentSender);
            applied.AddRange(applyOutcome.Applied);
            failures.AddRange(applyOutcome.Failures);
            clarification = applyOutcome.Clarification;
        }

        return new BatchPatchOutcome(applied, failures, clarification);
    }

    /// <summary>
    /// 处理「#确认」：应用挂起的 AI 批量调课。执行失败时保留待确认状态，允许重试。
    /// </summary>
    private async Task ApplyPendingAiCommandAsync(CancellationToken cancellationToken)
    {
        if (_pendingCommands is not { } commands)
        {
            Show("调课待确认", "当前没有待确认的调课");
            return;
        }

        if (DateTime.Now > _pendingExpiresAt)
        {
            _pendingCommands = null;
            CloseCapsule();
            Show("调课待确认", "待确认的调课已过期（超过 5 分钟），请重新发送");
            return;
        }

        CloseCapsule();
        var applied = await ApplyCommandsAndNotifyAsync(commands, _pendingSource, cancellationToken);
        if (_pendingClarification is not null)
        {
            // 已经转成「请补充节次」，旧的待确认列表不再保留，避免 #确认 重复执行。
            _pendingCommands = null;
            return;
        }

        if (applied || _pendingCommands is null)
        {
            _pendingCommands = null;
        }
    }

    // ── 悬浮胶囊 + 防打扰队列 ─────────────────────────────────────────────

    private ConfirmationRequest? _capsuleRequest;

    /// <summary>
    /// 需要确认时统一入口：上课/考试期间先排队，否则直接弹胶囊。
    /// 紧急指令（马上/急事）无视静默，直接弹。
    /// </summary>
    private async Task PresentConfirmationAsync(ConfirmationRequest request, CancellationToken cancellationToken)
    {
        // 胶囊正忙：先排队，当前这条处理完再弹，避免覆盖掉上一条待确认。
        if (!request.IsUrgent && _capsule is { HasPending: true })
        {
            _waiting.Add(request);
            TiaokeLog.Info(_logger, "胶囊正忙，排队：{Body}（等待 {Count} 条）", request.Body, _waiting.Count);
            return;
        }

        var quiet = request.IsUrgent ? null : GetQuietReason();
        if (quiet is not null)
        {
            _deferred.Add(request);
            TiaokeLog.Info(_logger,
                "静默队列 +1（{Reason}）：{Body}；当前积压 {Count} 条",
                quiet,
                request.Body,
                _deferred.Count);
            return;
        }

        await ShowCapsuleAsync(request);
    }

    /// <summary>当前是否应该静默；返回原因（上课中/考试中），否则 null。</summary>
    private string? GetQuietReason()
    {
        try
        {
            if (_settings.QuietDuringClass && _lessonsService.CurrentState == TimeState.OnClass)
            {
                return "上课中";
            }

            if (_settings.QuietDuringExam && ExamStateProbe.IsActive())
            {
                return "考试中";
            }
        }
        catch (Exception ex)
        {
            // 状态读不到时按「不静默」处理，避免把调课永远压在队列里。
            TiaokeLog.Warn(_logger, ex, "读取上课/考试状态失败");
        }

        return null;
    }

    /// <summary>每轮轮询检查：下课/考试结束后把积压的请求放出来。</summary>
    private void FlushDeferredIfReady()
    {
        if (_deferred.Count == 0 || GetQuietReason() is not null)
        {
            return;
        }

        PopAndShowNext();
    }

    private void PopAndShowNext()
    {
        // 胶囊还在展示时不要抢内容。
        if (_capsule is { HasPending: true })
        {
            return;
        }

        ConfirmationRequest? next = null;
        if (_waiting.Count > 0)
        {
            next = _waiting[0];
            _waiting.RemoveAt(0);
            next = next with { PendingCount = _waiting.Count + _deferred.Count + 1 };
        }
        else if (_deferred.Count > 0 && GetQuietReason() is null)
        {
            next = _deferred[0];
            _deferred.RemoveAt(0);
            next = next with { PendingCount = _deferred.Count + 1 };
        }

        if (next is null)
        {
            return;
        }

        TiaokeLog.Info(_logger, "弹出下一条确认：{Body}（等待 {Waiting} / 静默 {Deferred}）", next.Body, _waiting.Count, _deferred.Count);
        _ = ShowCapsuleAsync(next);
    }

    private async Task ShowCapsuleAsync(ConfirmationRequest request)
    {
        if (!_settings.CapsuleEnabled)
        {
            // 胶囊关掉时退回文字提醒，不打扰但也不静默。
            Show("调课待确认", request.Body);
            return;
        }

        try
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_capsule is null)
                {
                    _capsule = new Views.ConfirmCapsuleWindow(
                        _settings.CapsuleX,
                        _settings.CapsuleY,
                        SaveCapsulePosition,
                        () => _patcher.GetRecentPatches(5));
                    _capsule.Resolved += OnCapsuleResolved;
                    _capsule.Show();
                }

                _capsuleRequest = request;
                _capsule.Present(request);
            });
        }
        catch (Exception ex)
        {
            TiaokeLog.Warn(_logger, ex, "悬浮胶囊显示失败，回退到文字提醒");
            Show("调课待确认", request.Body);
        }
    }

    private void SaveCapsulePosition(double x, double y)
    {
        _settings.CapsuleX = x;
        _settings.CapsuleY = y;
        try
        {
            _settings.Save();
        }
        catch
        {
            // 坐标存不下来不影响本次使用，下次回到默认位置。
        }
    }

    private void OnCapsuleResolved(CapsuleChoice choice)
    {
        var request = _capsuleRequest;
        _capsuleRequest = null;
        if (request is null)
        {
            return;
        }

        if (!choice.Confirmed)
        {
            if (request.Kind == ConfirmationKind.Clarification)
            {
                _pendingClarification = null;
            }
            else
            {
                _pendingCommands = null;
            }

            TiaokeLog.Info(_logger, "胶囊：用户忽略本次调课");
            Show("调课未执行", $"{Prefix(request.Source)}已在胶囊上忽略");
            PopAndShowNext();
            return;
        }

        TiaokeLog.Info(_logger, "胶囊确认执行：{Body}", request.Body);
        if (request.Kind == ConfirmationKind.Clarification && request.Clarification is { } clarification)
        {
            _pendingClarification = null;
            _ = ApplyClarificationAndReportAsync(clarification, choice.Lesson, request.Source);
        }
        else if (request.Commands is { } commands)
        {
            _pendingCommands = null;
            _ = ApplyCommandsAndReportAsync(commands, request.Source);
        }

        PopAndShowNext();
    }

    private async Task ApplyCommandsAndReportAsync(IReadOnlyList<TiaokeCommand> commands, string source, string? sender = null)
    {
        try
        {
            await ApplyCommandsAndNotifyAsync(commands, source, CancellationToken.None, sender);
        }
        catch (Exception ex)
        {
            TiaokeLog.Warn(_logger, ex, "胶囊确认后执行失败");
            Show("调课失败", $"{Prefix(source)}执行调课时出错（{ex.GetType().Name}），详情见 ClassIsland 日志");
        }
    }

    private void CloseCapsule()
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            CloseCapsuleOnUiThread();
            return;
        }

        Dispatcher.UIThread.Post(CloseCapsuleOnUiThread);
    }

    private void CloseCapsuleOnUiThread()
    {
        var capsule = _capsule;
        _capsule = null;
        _capsuleRequest = null;
        if (capsule is null)
        {
            return;
        }

        capsule.Resolved -= OnCapsuleResolved;
        try
        {
            capsule.CloseForGood();
        }
        catch
        {
            // 已经关掉了就忽略。
        }
    }

    /// <summary>
    /// 把选定的节次填回原指令再执行。QQ 回复「#确认 N」和大屏点击共用这一条路径，
    /// 保证两种介入方式的行为完全一致。
    /// </summary>
    private async Task ApplyClarificationAsync(TiaokeClarification request, int lesson, string source)
    {
        var commands = request.Commands.ToList();
        var index = request.CommandIndex;
        if (index >= 0 && index < commands.Count)
        {
            commands[index] = commands[index] with
            {
                Lesson = lesson,
                TargetTime = string.Empty,
                DayPart = string.Empty,
                IsPreClass = false
            };
        }

        await ApplyCommandsAndNotifyAsync(commands, source, CancellationToken.None);
    }

    /// <summary>
    /// 在大屏弹出可点击的节次选择框；成功返回 true，失败返回 false（调用方回退到文字反问）。
    /// </summary>
    private async Task<bool> TryShowManualPickAsync(TiaokeClarification request, string source)
    {
        try
        {
            return await Dispatcher.UIThread.InvokeAsync(() =>
            {
                CloseManualPickOnUiThread();
                try
                {
                    var window = new Views.ManualPickWindow(
                        request,
                        source,
                        DateTime.Now.AddMinutes(10),
                        choice => OnManualPickResolved(request, source, choice));
                    _manualPickWindow = window;
                    window.Show();
                    window.Activate();
                    return true;
                }
                catch (Exception ex)
                {
                    TiaokeLog.Warn(_logger, ex, "大屏选择框无法显示，回退到文字反问");
                    return false;
                }
            });
        }
        catch (Exception ex)
        {
            TiaokeLog.Warn(_logger, ex, "大屏选择框无法显示，回退到文字反问");
            return false;
        }
    }

    /// <summary>大屏窗口的回调：选中节次则执行，取消/超时则作废。</summary>
    private void OnManualPickResolved(TiaokeClarification request, string source, LessonCandidate? choice)
    {
        _manualPickWindow = null;

        if (_pendingClarification is not { } pending || !ReferenceEquals(pending.Request, request))
        {
            // 已经通过 QQ「#确认 N」处理过，忽略这次窗口回调。
            return;
        }

        _pendingClarification = null;

        if (choice is null)
        {
            TiaokeLog.Info(_logger, "大屏选择已取消或超时，本次调课未执行");
            Show("调课待确认", $"{Prefix(source)}大屏选择已取消或超时，本次调课未执行");
            return;
        }

        TiaokeLog.Info(_logger, "大屏选择节次：第 {Lesson} 节", choice.Lesson);
        _ = ApplyClarificationAndReportAsync(request, choice.Lesson, source);
    }

    private async Task ApplyClarificationAndReportAsync(TiaokeClarification request, int lesson, string source)
    {
        try
        {
            await ApplyClarificationAsync(request, lesson, source);
        }
        catch (Exception ex)
        {
            TiaokeLog.Warn(_logger, ex, "大屏选择节次后执行失败");
            Show("调课失败", $"{Prefix(source)}执行调课时出错（{ex.GetType().Name}），详情见 ClassIsland 日志");
        }
    }

    private void CloseManualPick()
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            CloseManualPickOnUiThread();
            return;
        }

        Dispatcher.UIThread.Post(CloseManualPickOnUiThread);
    }

    private void CloseManualPickOnUiThread()
    {
        var window = _manualPickWindow;
        _manualPickWindow = null;
        if (window is null)
        {
            return;
        }

        try
        {
            window.Close();
        }
        catch
        {
            // 窗口已经关掉或还没显示完成，忽略即可。
        }
    }

    // ── 识别失败：手动介入窗口（按钮） ─────────────────────────────────────

    /// <summary>
    /// 把一条「没识别出来」的通知排进手动介入队列；同一文本正在显示 / 已排队时不重复弹。
    /// 上课 / 考试期间只排队，结束后由每轮轮询的 TryShowNextManualFix 弹出。
    /// </summary>
    private void EnqueueManualFix(string text, string source, string sender, string reason)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var trimmed = text.Trim();
        lock (_manualFixLock)
        {
            if (_manualFixShowing && string.Equals(_manualFixActiveText, trimmed, StringComparison.Ordinal))
            {
                TiaokeLog.Info(_logger, "同一通知已进入手动介入，忽略重复提交（来源：{Source}）", source);
                return;
            }

            if (_manualFixQueue.Any(item => string.Equals(item.Text, trimmed, StringComparison.Ordinal)))
            {
                TiaokeLog.Info(_logger, "同一通知已在手动介入队列，忽略重复提交（来源：{Source}）", source);
                return;
            }

            _manualFixQueue.Enqueue(new ManualFixTask(trimmed, source, sender));
        }

        TiaokeLog.Info(_logger, "自动识别失败（{Reason}），已安排手动介入（来源：{Source}）：{Preview}",
            reason, source, Preview(text));
        TryShowNextManualFix();
    }

    /// <summary>队列里有待介入请求、没有窗口在处理、且不在上课 / 考试静默期时，弹下一个。</summary>
    private void TryShowNextManualFix()
    {
        lock (_manualFixLock)
        {
            if (_manualFixShowing || _manualFixQueue.Count == 0)
            {
                return;
            }
        }

        if (GetQuietReason() is not null)
        {
            return;
        }

        ManualFixTask task;
        lock (_manualFixLock)
        {
            if (_manualFixShowing || _manualFixQueue.Count == 0)
            {
                return;
            }

            _manualFixShowing = true;
            task = _manualFixQueue.Dequeue();
            _manualFixActiveText = task.Text;
        }

        var captured = task;
        Dispatcher.UIThread.Post(() => ShowManualFixWindow(captured));
    }

    /// <summary>在 UI 线程构造并显示手动介入窗口（列出原文 + 今天节次 + 科目按钮）。</summary>
    private void ShowManualFixWindow(ManualFixTask task)
    {
        var shown = false;
        try
        {
            var lessons = _patcher.GetTodayLessonOptions();
            if (lessons.Count == 0)
            {
                TiaokeLog.Warn(_logger, "无法手动介入：今天没有可用课表（来源：{Source}）", task.Source);
                Show("调课待人工处理", $"{Prefix(task.Source)}收到一条没看懂的调课通知，但今天没有可用课表，无法手动选择。");
                return;
            }

            var subjects = _patcher.GetSubjectCatalog()
                .Select(candidate => candidate.Name?.Trim() ?? string.Empty)
                .Where(name => name.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            var window = new Views.ManualFixWindow(
                task.Text,
                task.Source,
                DateTime.Now.AddMinutes(10),
                lessons,
                subjects,
                choice => OnManualFixResolved(task, choice));
            window.Closed += (_, _) => OnManualFixWindowClosed(window);
            _manualFixWindow = window;
            window.Show();
            shown = true;
            TiaokeLog.Info(_logger, "手动介入窗口已弹出（来源：{Source}，今天 {Count} 节课）", task.Source, lessons.Count);
        }
        catch (Exception ex)
        {
            TiaokeLog.Warn(_logger, ex, "手动介入窗口显示失败，回退文字提醒");
            Show("调课待人工处理", $"{Prefix(task.Source)}没看懂这条通知，手动选择窗也弹不出来，详情见 ClassIsland 日志。");
        }
        finally
        {
            if (!shown)
            {
                FinishManualFixWindow();
            }
        }
    }

    /// <summary>窗口关闭（选中执行 / 忽略 / 超时）后重置状态，并继续处理队列里的下一条。</summary>
    private void OnManualFixWindowClosed(Views.ManualFixWindow window)
    {
        if (!ReferenceEquals(_manualFixWindow, window))
        {
            return;
        }

        _manualFixWindow = null;
        lock (_manualFixLock)
        {
            _manualFixShowing = false;
            _manualFixActiveText = string.Empty;
        }

        TryShowNextManualFix();
    }

    /// <summary>窗口没能显示出来时的兜底：释放「正在显示」标记，避免队列卡死。</summary>
    private void FinishManualFixWindow()
    {
        _manualFixWindow = null;
        lock (_manualFixLock)
        {
            _manualFixShowing = false;
            _manualFixActiveText = string.Empty;
        }

        Dispatcher.UIThread.Post(TryShowNextManualFix);
    }

    /// <summary>手动介入窗口的回调：选中节次 + 目标科目 → 立即执行；忽略 / 超时 → 不改课表。</summary>
    private void OnManualFixResolved(ManualFixTask task, ManualFixChoice? choice)
    {
        if (choice is null)
        {
            TiaokeLog.Info(_logger, "手动介入已忽略或超时，未改课表（来源：{Source}）：{Preview}", task.Source, Preview(task.Text));
            return;
        }

        TiaokeLog.Info(_logger, "手动介入：第 {Lesson} 节 {From}→{To}（来源：{Source}）",
            choice.Lesson, choice.FromSubject, choice.ToSubject, task.Source);
        var command = TiaokeCommand.Apply(choice.Lesson, choice.FromSubject, choice.ToSubject, task.Text);
        _ = ApplyCommandsAndReportAsync(new[] { command }, task.Source, task.Sender);
    }

    /// <summary>随插件停止一起关闭手动介入窗口，并清空未处理的队列。</summary>
    private void CloseManualFix()
    {
        lock (_manualFixLock)
        {
            _manualFixQueue.Clear();
            _manualFixShowing = false;
            _manualFixActiveText = string.Empty;
        }

        var window = _manualFixWindow;
        _manualFixWindow = null;
        if (window is null)
        {
            return;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            CloseWindow(window);
        }
        else
        {
            Dispatcher.UIThread.Post(() => CloseWindow(window));
        }
    }

    private static void CloseWindow(Views.ManualFixWindow window)
    {
        try
        {
            window.Close();
        }
        catch
        {
            // 窗口已关闭或还没显示完成，忽略。
        }
    }

    private void Show(string title, string body)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            ShowOnUiThread(title, body);
            return;
        }

        // 整个通知请求（包括 NotificationContent）都必须在 UI 线程构建：
        // NotificationContent.CreateTwoIconsMask 内部会 new LucideIconSource（Avalonia 对象），
        // 在后台线程构造会抛 "Call from invalid thread"，导致通知发不出去。
        Dispatcher.UIThread.Post(() => ShowOnUiThread(title, body));
    }

    private void ShowOnUiThread(string title, string body)
    {
        var request = new NotificationRequest
        {
            MaskContent = NotificationContent.CreateTwoIconsMask(title, rightIcon: "\uE02B", factory: content =>
            {
                content.Duration = TimeSpan.FromSeconds(2);
                content.SpeechContent = title;
            }),
            OverlayContent = NotificationContent.CreateSimpleTextContent(body, content =>
            {
                content.Duration = TimeSpan.FromSeconds(8);
                content.SpeechContent = body;
            }),
            RequestNotificationSettings =
            {
                IsSettingsEnabled = true,
                IsSpeechEnabled = true,
                IsNotificationEffectEnabled = true,
                IsNotificationSoundEnabled = true
            }
        };

        ShowNotification(request);
    }
}
