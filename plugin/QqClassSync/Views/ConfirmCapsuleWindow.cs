using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using QqClassSync.Models;
using QqClassSync.Services;

namespace QqClassSync.Views;

/// <summary>
/// 悬浮球「调课中枢」：
///   - 平时是一个安静的小球，待确认时右上角亮红色数字角标；
///   - 点球（或触摸）弹出 Popup 面板：待确认指令 + 超大按钮 + 最近调课历史；
///   - 拖动支持鼠标与触摸：鼠标走系统 BeginMoveDrag，触摸走指针捕获 + 屏幕坐标位移；
///   - 松手靠近屏幕边缘时吸附并把球隐藏一半，避免挡着大屏。
///
/// 设计约束：
///   - 无边框、透明背景、置顶；**不抢焦点**（ShowActivated=false，从不调用 Activate）；
///   - 窗口尺寸固定为小球，不做窗口变形——所有内容都在 Popup 里，坐标与钳制逻辑因此稳定；
///   - 全部用代码绘制，不引入图片资源；
///   - 坐标一律按「工作区（排除任务栏）+ DPI 缩放」钳制。
/// </summary>
public sealed class ConfirmCapsuleWindow : Window
{
    /// <summary>窗口边长（DIP）。比球体大一圈，给角标和投影留位置。</summary>
    private const double WindowSize = 60;
    private const double BallSize = 54;
    private const double BadgeSize = 20;
    private const double PanelWidth = 320;
    private const double MinTouchTarget = 44;
    private const double MarginDip = 12;
    private const double SnapThresholdDip = 50;

    /// <summary>触摸/笔判定「这是拖动」的最小位移（DIP）。小于它算点击，避免手指抖动把面板点不开。</summary>
    private const double TouchDragThresholdDip = 8;

    private readonly Border _shell;
    private readonly Grid _ballRoot;
    private readonly Border _badge;
    private readonly TextBlock _badgeText;

    private readonly Popup _panelPopup;
    private readonly Border _panelBorder;
    private readonly StackPanel _panelStack;
    private readonly Border _pendingSection;
    private readonly TextBlock _pendingTitle;
    private readonly TextBlock _pendingBody;
    private readonly TextBlock _pendingHint;
    private readonly StackPanel _pendingButtons;
    private readonly StackPanel _historyList;

    private readonly DispatcherTimer _tickTimer;
    private readonly DispatcherTimer _dragSaveTimer;
    private readonly DispatcherTimer _settleTimer;
    private readonly Action<double, double>? _onMoved;
    private readonly Func<IReadOnlyList<LessonPatchRecord>>? _historyProvider;

    private PixelPoint _pressPosition;
    private DateTime _lastPanelToggleUtc = DateTime.MinValue;
    private DateTime _suppressClickUntilUtc = DateTime.MinValue;
    private double _savedX = -1;
    private double _savedY = -1;
    private bool _userDragged;
    private bool _applyingClamp;

    // 触摸 / 笔的手动拖拽状态
    private bool _manualDragActive;
    private bool _manualDragMoved;
    private double _dragScale = 1.0;
    private ScreenPoint _manualDragStartWindow;
    private ScreenPoint _manualDragStartPointer;

    private ConfirmationRequest? _request;
    private bool _resolved;

    /// <summary>用户做出选择时触发；取消/超时传入 Confirmed=false。</summary>
    public event Action<CapsuleChoice>? Resolved;

    public ConfirmCapsuleWindow(
        double savedX = -1,
        double savedY = -1,
        Action<double, double>? onMoved = null,
        Func<IReadOnlyList<LessonPatchRecord>>? historyProvider = null)
    {
        _onMoved = onMoved;
        _historyProvider = historyProvider;
        _savedX = savedX;
        _savedY = savedY;

        SystemDecorations = SystemDecorations.None;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        CanResize = false;
        Focusable = false;
        Background = Brushes.Transparent;
        TransparencyLevelHint =
        [
            WindowTransparencyLevel.Transparent,
            WindowTransparencyLevel.Blur,
            WindowTransparencyLevel.None,
        ];
        Width = WindowSize;
        Height = WindowSize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Title = "不想换课表";

        // ── 球体：投影 + 渐变球身 + 描边 + 高光 + 图标 ──
        var ballShadow = new Ellipse
        {
            Width = BallSize,
            Height = BallSize,
            Fill = new SolidColorBrush(Color.Parse("#38000000")),
            RenderTransform = new TranslateTransform(0, 3),
            IsHitTestVisible = false,
        };

        var ballBody = new Ellipse
        {
            Width = BallSize,
            Height = BallSize,
            Fill = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0.15, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0.85, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.Parse("#FF3D9BEA"), 0),
                    new GradientStop(Color.Parse("#FF0F6CBD"), 0.55),
                    new GradientStop(Color.Parse("#FF0A4C86"), 1),
                },
            },
            Stroke = new SolidColorBrush(Color.Parse("#66FFFFFF")),
            StrokeThickness = 1.5,
        };

        var ballGloss = new Ellipse
        {
            Width = BallSize * 0.58,
            Height = BallSize * 0.32,
            Fill = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.Parse("#66FFFFFF"), 0),
                    new GradientStop(Color.Parse("#00FFFFFF"), 1),
                },
            },
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 5, 0, 0),
            IsHitTestVisible = false,
        };

        var ballIcon = new TextBlock
        {
            Text = "调",
            FontSize = 20,
            FontWeight = FontWeight.Bold,
            Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };

        _ballRoot = new Grid
        {
            Width = BallSize,
            Height = BallSize,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { ballShadow, ballBody, ballGloss, ballIcon },
        };

        // ── 红色数字角标：贴在球右上角，不拦截点击 ──
        _badgeText = new TextBlock
        {
            Text = "1",
            FontSize = 11,
            FontWeight = FontWeight.Bold,
            Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

        _badge = new Border
        {
            MinWidth = BadgeSize,
            Height = BadgeSize,
            CornerRadius = new CornerRadius(BadgeSize / 2),
            Background = new SolidColorBrush(Color.Parse("#FFE53935")),
            BorderBrush = new SolidColorBrush(Color.Parse("#FFFFFFFF")),
            BorderThickness = new Thickness(1.5),
            Padding = new Thickness(4, 0, 4, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            IsVisible = false,
            IsHitTestVisible = false,
            Child = _badgeText,
        };

        // ── Popup 面板：待确认区 + 历史区 ──
        _pendingTitle = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Foreground = new SolidColorBrush(Color.Parse("#FF0F6CBD")),
        };

        _pendingBody = new TextBlock
        {
            FontSize = 13,
            Foreground = new SolidColorBrush(Color.Parse("#FF1A1A1A")),
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 4,
        };

        _pendingHint = new TextBlock
        {
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.Parse("#FF8A8A8A")),
        };

        _pendingButtons = new StackPanel
        {
            Spacing = 8,
            Margin = new Thickness(0, 4, 0, 0),
        };

        _pendingSection = new Border
        {
            CornerRadius = new CornerRadius(12),
            Background = new SolidColorBrush(Color.Parse("#FFF5FAFF")),
            BorderBrush = new SolidColorBrush(Color.Parse("#FFD3E5F8")),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 10, 12, 12),
            IsVisible = false,
            Child = new StackPanel
            {
                Spacing = 6,
                Children = { _pendingTitle, _pendingBody, _pendingHint, _pendingButtons },
            },
        };

        _historyList = new StackPanel { Spacing = 6 };

        // 面板顶部大字标题：一眼看出这是「不想换课表」
        var panelTitle = new TextBlock
        {
            Text = "不想换课表",
            FontSize = 18,
            FontWeight = FontWeight.Bold,
            Foreground = new SolidColorBrush(Color.Parse("#FF102A43")),
        };

        _panelStack = new StackPanel
        {
            Spacing = 10,
            Margin = new Thickness(14, 12, 14, 12),
            Children = { panelTitle, _pendingSection, _historyList },
        };

        _panelBorder = new Border
        {
            Width = PanelWidth,
            MaxHeight = 468,
            CornerRadius = new CornerRadius(16),
            Background = new SolidColorBrush(Color.Parse("#FBFFFFFF")),
            BorderBrush = new SolidColorBrush(Color.Parse("#FFE4E4E4")),
            BorderThickness = new Thickness(1),
            BoxShadow = BoxShadows.Parse("0 8 28 0 #40000000"),
            Child = new ScrollViewer
            {
                MaxHeight = 444,
                Content = _panelStack,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            },
        };

        _panelPopup = new Popup
        {
            PlacementTarget = _ballRoot,
            Placement = PlacementMode.Right,
            IsLightDismissEnabled = true,
            Child = _panelBorder,
        };

        _shell = new Border
        {
            Background = Brushes.Transparent,
            ClipToBounds = false,
            Child = new Panel { Children = { _ballRoot, _badge, _panelPopup } },
        };

        Content = _shell;

        // 指针事件全部挂在根节点并带 handledEventsToo：子控件（角标/图标/按钮）把 e.Handled
        // 置 true 也照样能收到，否则球会「焊死」在屏幕上。
        _shell.AddHandler(InputElement.PointerPressedEvent, OnRootPointerPressed,
            RoutingStrategies.Bubble, handledEventsToo: true);
        _shell.AddHandler(InputElement.PointerMovedEvent, OnRootPointerMoved,
            RoutingStrategies.Bubble, handledEventsToo: true);
        _shell.AddHandler(InputElement.PointerReleasedEvent, OnRootPointerReleased,
            RoutingStrategies.Bubble, handledEventsToo: true);
        _shell.AddHandler(InputElement.PointerCaptureLostEvent, OnRootPointerCaptureLost,
            RoutingStrategies.Direct, handledEventsToo: true);
        _shell.AddHandler(InputElement.TappedEvent, OnRootTapped,
            RoutingStrategies.Bubble, handledEventsToo: true);

        _tickTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _tickTimer.Tick += (_, _) => OnSecondTick();

        // 鼠标路径由系统移动循环驱动，松开事件可能被吞；位置稳定后再统一钳制/吸附/落盘。
        // 触摸路径在 OnRootPointerReleased 里直接结算，不走这个去抖。
        _dragSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        _dragSaveTimer.Tick += (_, _) =>
        {
            _dragSaveTimer.Stop();
            FinishDrag();
        };

        PositionChanged += (_, _) =>
        {
            // 只对「用户正在拖拽」期间的位置变化去抖；启动/程序改位置/吸附结算后的位置都不再回炉。
            if (_applyingClamp || _manualDragActive || !_userDragged)
            {
                return;
            }

            _dragSaveTimer.Stop();
            _dragSaveTimer.Start();
        };

        // 系统移动循环在松开鼠标后可能还会回写一次迟到位置（WM_MOUSEMOVE 尾巴），
        // 把刚吸附好的半隐藏位置又顶回屏幕外。延迟再校正一次，位置真变了就补存。
        _settleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
        _settleTimer.Tick += (_, _) =>
        {
            _settleTimer.Stop();
            if (_manualDragActive || _userDragged || _applyingClamp)
            {
                return;
            }

            var before = Position;
            ApplyBoundsAndSnap();
            if (Position != before)
            {
                SavePosition();
            }
        };

        Opened += (_, _) =>
        {
            // 打开时才取屏幕：此时 Screens / Scaling 就绪，且能拿到宿主主窗口所在屏。
            ClampToScreen(useSaved: true);
            _tickTimer.Start();
        };
    }

    /// <summary>当前是否有待处理请求。</summary>
    public bool HasPending => _request is not null && !_resolved;

    /// <summary>收到一条确认请求：亮角标，不自动弹面板（保持安静）。</summary>
    public void Present(ConfirmationRequest request)
    {
        _request = request;
        _resolved = false;
        _tickTimer.Start();
        UpdateBadge();
        UpdatePendingSection();
    }

    /// <summary>没有待处理请求时收起面板与角标。</summary>
    public void CollapseIfIdle()
    {
        if (HasPending)
        {
            return;
        }

        if (_panelPopup.IsOpen)
        {
            _panelPopup.Close();
        }

        UpdateBadge();
    }

    /// <summary>随插件停止一起关闭。</summary>
    public void CloseForGood()
    {
        _tickTimer.Stop();
        _dragSaveTimer.Stop();
        Close();
    }

    // ────────────────────────────── 角标 / 面板 ──────────────────────────────

    private void UpdateBadge()
    {
        var show = _request is not null && !_resolved;
        _badge.IsVisible = show;
        if (!show)
        {
            return;
        }

        var count = Math.Max(1, _request!.PendingCount);
        _badgeText.Text = count > 99 ? "99+" : count.ToString();
    }

    private void UpdatePendingSection()
    {
        var request = _request;
        if (request is null || _resolved)
        {
            _pendingSection.IsVisible = false;
            _pendingButtons.Children.Clear();
            return;
        }

        _pendingSection.IsVisible = true;

        var clock = DateTime.Now - request.ReceivedAt < TimeSpan.FromMinutes(1)
            ? "刚刚"
            : request.ReceivedAt.ToString("HH:mm");
        var sender = string.IsNullOrWhiteSpace(request.Sender) ? request.Source : request.Sender;
        _pendingTitle.Text = $"待确认 · {sender} {clock}{(request.IsUrgent ? " · 紧急" : string.Empty)}";
        _pendingBody.Text = request.Body;

        _pendingButtons.Children.Clear();
        if (request.Kind == ConfirmationKind.Clarification)
        {
            foreach (var candidate in request.Candidates.Take(4))
            {
                var lesson = candidate.Lesson;
                _pendingButtons.Children.Add(CreateBigButton(
                    $"{candidate.TimeLabel} {candidate.SubjectName}",
                    "#FF0F6CBD",
                    () => Resolve(new CapsuleChoice(true, lesson))));
            }
        }
        else
        {
            _pendingButtons.Children.Add(CreateBigButton(
                "确认执行", "#FF0F6CBD", () => Resolve(new CapsuleChoice(true, 0))));
        }

        _pendingButtons.Children.Add(CreateBigButton(
            "忽略", "#FFF0F1F3", () => Resolve(new CapsuleChoice(false, 0)), darkText: true));

        UpdatePendingHint();
    }

    private void UpdatePendingHint()
    {
        if (_request is not { } request || _resolved)
        {
            return;
        }

        var left = request.ExpiresAt - DateTime.Now;
        if (left < TimeSpan.Zero)
        {
            left = TimeSpan.Zero;
        }

        var extra = request.PendingCount > 1 ? $"（还有 {request.PendingCount - 1} 条排队）" : string.Empty;
        _pendingHint.Text = $"剩余 {left.Minutes:00}:{left.Seconds:00} 后自动忽略{extra}";
    }

    /// <summary>触摸友好的大按钮：高度 48 DIP（≥ 44），整行铺满。</summary>
    private Button CreateBigButton(string text, string background, Action onClick, bool darkText = false)
    {
        var button = new Button
        {
            Content = new TextBlock
            {
                Text = text,
                FontSize = 15,
                FontWeight = FontWeight.SemiBold,
                Foreground = new SolidColorBrush(Color.Parse(darkText ? "#FF444444" : "#FFFFFFFF")),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
            MinHeight = MinTouchTarget,
            Height = 48,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(10),
            Background = new SolidColorBrush(Color.Parse(background)),
            Padding = new Thickness(12, 0, 12, 0),
        };

        button.Click += (_, _) => onClick();
        return button;
    }

    /// <summary>点球：切换面板（PointerReleased 与 Tapped 可能同时到达，250ms 内只处理一次）。</summary>
    private void TogglePanel()
    {
        if ((DateTime.UtcNow - _lastPanelToggleUtc).TotalMilliseconds < 250)
        {
            return;
        }

        _lastPanelToggleUtc = DateTime.UtcNow;

        if (_panelPopup.IsOpen)
        {
            _panelPopup.Close();
            return;
        }

        RebuildPanel();
        UpdatePanelPlacement();
        _panelPopup.Open();
    }

    private void UpdatePanelPlacement()
    {
        var area = ResolveScreen();
        var scale = area?.Scaling is > 0 ? area.Value.Scaling : 1.0;
        var ballCenterX = Position.X + WindowSize * scale / 2.0;

        // 球的球心过了屏幕 55% 就往左弹，避免面板跑出屏幕右侧。
        _panelPopup.Placement = area is not null
                                && ballCenterX > area.Value.X + area.Value.Width * 0.55
            ? PlacementMode.Left
            : PlacementMode.Right;
    }

    private void RebuildPanel()
    {
        UpdatePendingSection();

        _historyList.Children.Clear();
        _historyList.Children.Add(new TextBlock
        {
            Text = "最近调课",
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Foreground = new SolidColorBrush(Color.Parse("#FF1A1A1A")),
            Margin = new Thickness(0, 0, 0, 2),
        });

        var records = _historyProvider?.Invoke() ?? Array.Empty<LessonPatchRecord>();
        if (records.Count == 0)
        {
            _historyList.Children.Add(new TextBlock
            {
                Text = "还没有调课记录",
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.Parse("#FF777777")),
            });
            return;
        }

        var today = DateTime.Today;
        foreach (var record in records.Take(5))
        {
            _historyList.Children.Add(BuildHistoryItem(record, today));
        }
    }

    private Control BuildHistoryItem(LessonPatchRecord record, DateTime today)
    {
        var panel = new StackPanel { Spacing = 3 };

        panel.Children.Add(new TextBlock
        {
            Text = $"[{DayLabel(record.Date, today)} {record.CreatedAt:HH:mm}] 来源: {PlatformLabel(record.SourcePlatform)}",
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.Parse("#FF777777")),
        });

        var sender = string.IsNullOrWhiteSpace(record.Sender) ? "老师" : record.Sender.Trim();
        var raw = string.IsNullOrWhiteSpace(record.RawMessage) ? "（无原话）" : record.RawMessage.Trim();

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        row.Children.Add(new TextBlock
        {
            Text = $"{sender}原话: {Truncate(raw, 34)}",
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.Parse("#FF2A2A2A")),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        });

        if (!string.IsNullOrWhiteSpace(record.RawMessage))
        {
            var copy = new Button
            {
                Content = "复制",
                FontSize = 11,
                MinHeight = 30,
                Height = 30,
                Padding = new Thickness(10, 0, 10, 0),
                CornerRadius = new CornerRadius(8),
                Background = new SolidColorBrush(Color.Parse("#FFF0F0F0")),
                Margin = new Thickness(6, 0, 0, 0),
            };
            copy.Click += async (_, _) =>
            {
                var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
                if (clipboard is not null)
                {
                    await clipboard.SetTextAsync(record.RawMessage);
                }
            };
            Grid.SetColumn(copy, 1);
            row.Children.Add(copy);
        }

        panel.Children.Add(row);
        panel.Children.Add(new TextBlock
        {
            Text = $"执行结果: 已生效（第{record.Lesson}节{record.OriginalSubjectName}改{record.NewSubjectName}）",
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.Parse("#FF0F6CBD")),
        });
        panel.Children.Add(new Border
        {
            Height = 1,
            Background = new SolidColorBrush(Color.Parse("#FFEDEDED")),
            Margin = new Thickness(0, 5, 0, 3),
        });

        return panel;
    }

    private static string DayLabel(DateTime date, DateTime today) =>
        date.Date == today ? "今天"
        : date.Date == today.AddDays(-1) ? "昨天"
        : date.ToString("M月d日");

    private static string PlatformLabel(string? platform) =>
        string.IsNullOrWhiteSpace(platform) ? "未知"
        : platform.Contains("QQ", StringComparison.OrdinalIgnoreCase) ? "QQ群"
        : platform;

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";

    private void Resolve(CapsuleChoice choice)
    {
        if (_resolved)
        {
            return;
        }

        _resolved = true;
        _request = null;
        _tickTimer.Stop();
        _pendingSection.IsVisible = false;
        _pendingButtons.Children.Clear();

        if (_panelPopup.IsOpen)
        {
            _panelPopup.Close();
        }

        UpdateBadge();

        try
        {
            Resolved?.Invoke(choice);
        }
        catch
        {
            // 回调异常不能卡住悬浮球。
        }
    }

    private void OnSecondTick()
    {
        if (_request is not { } request || _resolved)
        {
            return;
        }

        if (DateTime.Now >= request.ExpiresAt)
        {
            Resolve(new CapsuleChoice(false, 0));
            return;
        }

        if (_pendingSection.IsVisible)
        {
            UpdatePendingHint();
        }
    }

    // ────────────────────────────── 坐标 ──────────────────────────────

    /// <summary>
    /// 取「宿主主窗口所在的屏幕工作区」，而不是 Screens.All.FirstOrDefault() 里某个未知虚拟屏。
    /// 优先级：宿主主窗口 → 小球自身当前位置 → Primary → All 兜底。
    /// </summary>
    private ScreenWorkArea? ResolveScreen()
    {
        var screens = Screens;
        if (screens is null)
        {
            return null;
        }

        try
        {
            var main = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
            if (main is not null)
            {
                var s = screens.ScreenFromPoint(new PixelPoint(main.Position.X + 1, main.Position.Y + 1));
                if (s is not null)
                {
                    var a = s.WorkingArea;
                    return new ScreenWorkArea(a.X, a.Y, a.Width, a.Height, s.Scaling);
                }
            }
        }
        catch
        {
            // 宿主还没准备好主窗口时继续走兜底。
        }

        try
        {
            var s = screens.ScreenFromPoint(Position);
            if (s is not null)
            {
                var a = s.WorkingArea;
                return new ScreenWorkArea(a.X, a.Y, a.Width, a.Height, s.Scaling);
            }
        }
        catch
        {
            // 忽略，继续兜底。
        }

        try
        {
            var s = screens.Primary ?? screens.All.FirstOrDefault();
            if (s is not null)
            {
                var a = s.WorkingArea;
                return new ScreenWorkArea(a.X, a.Y, a.Width, a.Height, s.Scaling);
            }
        }
        catch
        {
            // 兜底也失败时返回 null，窗口保持系统默认位置。
        }

        return null;
    }

    /// <summary>把窗口位置落到当前屏幕工作区内（WorkingArea 已排除任务栏）。</summary>
    private void ClampToScreen(bool useSaved = false)
    {
        var area = ResolveScreen();
        if (area is null || area.Value.Width <= 0 || area.Value.Height <= 0)
        {
            return;
        }

        ScreenPoint point;
        if (useSaved)
        {
            var sx = CapsulePositionCalculator.FromSaved(_savedX);
            var sy = CapsulePositionCalculator.FromSaved(_savedY);

            // 有保存坐标时允许「贴边隐藏一半」的合法位置，避免重启把上次的吸附位置弹回屏内；
            // 从未拖动过（-1 哨兵）则回默认右下角停靠。
            point = sx is not null && sy is not null
                ? CapsulePositionCalculator.SnapToEdgeHalfHidden(
                    area.Value, Width, Height, MarginDip, SnapThresholdDip, sx, sy)
                : CapsulePositionCalculator.Clamp(area.Value, Width, Height, MarginDip, null, null);
        }
        else
        {
            point = CapsulePositionCalculator.Clamp(
                area.Value, Width, Height, MarginDip, Position.X, Position.Y);
        }

        if (point.X != Position.X || point.Y != Position.Y)
        {
            _applyingClamp = true;
            try
            {
                Position = new PixelPoint(point.X, point.Y);
            }
            finally
            {
                _applyingClamp = false;
            }
        }
    }

    // ────────────────────────────── 指针交互 ──────────────────────────────

    /// <summary>
    /// 主键判断同时兼容鼠标与触摸：
    /// 触摸的 IsLeftButtonPressed 在部分平台/驱动下可能为 false，用 PointerUpdateKind 与 PointerType 兜底。
    /// </summary>
    private static bool IsPrimaryPress(PointerPressedEventArgs e, PointerPoint point) =>
        point.Properties.IsLeftButtonPressed
        || point.Properties.PointerUpdateKind == PointerUpdateKind.LeftButtonPressed
        || e.Pointer.Type is PointerType.Touch or PointerType.Pen;

    private void OnRootPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var point = e.GetCurrentPoint(this);
        if (!IsPrimaryPress(e, point))
        {
            return;
        }

        // 面板里的按钮 / 复制按钮优先响应点击，不启动拖动。
        if (IsInsideInteractiveChild(e.Source))
        {
            _suppressClickUntilUtc = DateTime.UtcNow.AddMilliseconds(300);
            return;
        }

        _pressPosition = Position;

        if (e.Pointer.Type == PointerType.Mouse)
        {
            // 鼠标：系统级移动循环最跟手；坐标由 PositionChanged 去抖结算。
            _userDragged = true;
            try
            {
                BeginMoveDrag(e);
            }
            catch
            {
                // 个别平台立即返回或抛错，交给去抖与 PointerReleased 兜底。
            }

            return;
        }

        // 触摸 / 笔：Windows 的 BeginMoveDrag 依赖鼠标消息（WM_NCLBUTTONDOWN 模态循环），
        // 触摸输入不产生鼠标消息，所以必须在 PointerMoved 里手动搬窗口。
        // 先按「点击」算：位移超过 TouchDragThresholdDip 才升级成拖动，避免手指抖动点不开面板。
        var area = ResolveScreen();
        _dragScale = area?.Scaling is > 0 ? area.Value.Scaling : 1.0;
        _manualDragStartWindow = new ScreenPoint(Position.X, Position.Y);
        _manualDragStartPointer = ToScreenPixel(point.Position, _dragScale);
        _manualDragActive = true;
        _manualDragMoved = false;
        _userDragged = false;
        e.Pointer.Capture(_shell);
        e.Handled = true;
    }

    private void OnRootPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_manualDragActive)
        {
            return;
        }

        var point = e.GetCurrentPoint(this);
        var current = ToScreenPixel(point.Position, _dragScale);

        if (!_manualDragMoved)
        {
            var dx = current.X - _manualDragStartPointer.X;
            var dy = current.Y - _manualDragStartPointer.Y;
            var threshold = TouchDragThresholdDip * _dragScale;

            // 手指抖动没超过阈值：不搬窗口，松手时仍按点击处理。
            if (Math.Abs(dx) < threshold && Math.Abs(dy) < threshold)
            {
                e.Handled = true;
                return;
            }

            _manualDragMoved = true;
            _userDragged = true;
        }

        var target = CapsulePositionCalculator.DragTo(
            _manualDragStartWindow, _manualDragStartPointer, current);

        _applyingClamp = true;
        try
        {
            Position = new PixelPoint(target.X, target.Y);
        }
        finally
        {
            _applyingClamp = false;
        }

        e.Handled = true;
    }

    private void OnRootPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_manualDragActive)
        {
            _manualDragActive = false;
            e.Pointer.Capture(null);

            if (!_manualDragMoved)
            {
                // 手指基本没动 → 当作点击：开/收面板，不吸附、不落盘。
                _userDragged = false;
                if (DateTime.UtcNow >= _suppressClickUntilUtc)
                {
                    TogglePanel();
                }

                e.Handled = true;
                return;
            }

            FinishDrag();
            e.Handled = true;
            return;
        }

        if (Position != _pressPosition)
        {
            // 拖拽结算（钳制 + 边缘吸附 + 落盘）已由 _dragSaveTimer → FinishDrag 统一处理。
            // 这里只抑制点击，不能再 ClampToScreen——否则会把刚吸附好的半隐藏位置又拉回屏内。
            _suppressClickUntilUtc = DateTime.UtcNow.AddMilliseconds(300);
            return;
        }

        _userDragged = false;
        if (DateTime.UtcNow < _suppressClickUntilUtc)
        {
            return;
        }

        TogglePanel();
    }

    private void OnRootPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!_manualDragActive)
        {
            return;
        }

        _manualDragActive = false;
        FinishDrag();
    }

    private void OnRootTapped(object? sender, TappedEventArgs e)
    {
        if (IsInsideInteractiveChild(e.Source))
        {
            e.Handled = true;
            return;
        }

        if (DateTime.UtcNow >= _suppressClickUntilUtc)
        {
            _userDragged = false;
            TogglePanel();
        }

        e.Handled = true;
    }

    private ScreenPoint ToScreenPixel(Point inWindowDip, double scale) =>
        new(Position.X + (int)Math.Round(inWindowDip.X * scale),
            Position.Y + (int)Math.Round(inWindowDip.Y * scale));

    /// <summary>钳制回工作区，再按当前屏幕判断是否需要贴边吸附（隐藏一半）。</summary>
    private void ApplyBoundsAndSnap()
    {
        ClampToScreen();

        var area = ResolveScreen();
        if (area is not { } a || a.Width <= 0 || a.Height <= 0)
        {
            return;
        }

        var snapped = CapsulePositionCalculator.SnapToEdgeHalfHidden(
            a, Width, Height, MarginDip, SnapThresholdDip, Position.X, Position.Y);

        if (snapped.X == Position.X && snapped.Y == Position.Y)
        {
            return;
        }

        _applyingClamp = true;
        try
        {
            Position = new PixelPoint(snapped.X, snapped.Y);
        }
        finally
        {
            _applyingClamp = false;
        }
    }

    /// <summary>拖拽结算：钳制 + 贴边吸附 → 写回配置 → 排一次延迟校正。只处理用户真实拖拽。</summary>
    private void FinishDrag()
    {
        if (_applyingClamp || !_userDragged)
        {
            return;
        }

        _userDragged = false;

        // 没实际移动过（例如只是点了一下）就不吸附、不落盘，避免把点击当成贴边。
        if (Position == _pressPosition)
        {
            return;
        }

        ApplyBoundsAndSnap();
        SavePosition();
        _suppressClickUntilUtc = DateTime.UtcNow.AddMilliseconds(300);

        _settleTimer.Stop();
        _settleTimer.Start();
    }

    /// <summary>判断事件源是否落在按钮 / 输入类 / 滚动容器里（这些优先响应点击，不启动拖动）。</summary>
    private bool IsInsideInteractiveChild(object? source)
    {
        if (source is not Visual visual)
        {
            return false;
        }

        for (var current = visual; current is not null; current = current.GetVisualParent())
        {
            if (current is Button or TextBox or ScrollViewer)
            {
                return true;
            }

            if (current is Window)
            {
                break;
            }
        }

        return false;
    }

    private void SavePosition() => _onMoved?.Invoke(Position.X, Position.Y);

    protected override void OnClosed(EventArgs e)
    {
        _tickTimer.Stop();
        _dragSaveTimer.Stop();
        _settleTimer.Stop();
        if (_panelPopup.IsOpen)
        {
            _panelPopup.Close();
        }

        base.OnClosed(e);
    }
}
