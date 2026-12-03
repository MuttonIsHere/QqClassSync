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
/// 桌面悬浮胶囊：闲置时是一个半透明小圆点，有调课要确认时展开成小卡片；
/// 点击小圆点弹出「最近调课」历史面板（Popup），可复制老师原话。
///
/// 设计约束：
///   - 无边框、置顶、透明背景、圆角；按住卡片可拖动，坐标由调用方持久化；
///   - **不抢焦点**（ShowActivated=false，且从不调用 Activate），不打断老师正在用的软件；
///   - 全部用代码绘制，不引入图片资源；展开/收起用 16ms 定时器做轻量动画；
///   - 坐标一律按「工作区（排除任务栏）+ DPI 缩放」钳制，绝不能飞出屏幕；
///   - 5 分钟无人处理自动收起并作废，由调用方决定是否重新排下一单。
/// </summary>
public sealed class ConfirmCapsuleWindow : Window
{
    private const double CollapsedSize = 46;
    private const double ExpandedWidth = 340;
    private const double CapsuleMinHeight = 104;
    private const double HistoryWidth = 300;
    private const double MarginDip = 16;

    private readonly Border _shell;
    private readonly Grid _idleRoot;
    private readonly Border _cardRoot;
    private readonly StackPanel _cardContent;
    private readonly TextBlock _headerText;
    private readonly TextBlock _bodyText;
    private readonly TextBlock _pendingText;
    private readonly TextBlock _hintText;
    private readonly StackPanel _buttons;
    private readonly TextBlock _closeText;

    private readonly DispatcherTimer _animTimer;
    private readonly DispatcherTimer _tickTimer;
    private readonly DispatcherTimer _dragSaveTimer;
    private readonly Action<double, double>? _onMoved;
    private readonly Func<IReadOnlyList<LessonPatchRecord>>? _historyProvider;
    private readonly Popup _historyPopup;
    private readonly StackPanel _historyList;
    private PixelPoint _pressPosition;
    private DateTime _lastHistoryToggleUtc = DateTime.MinValue;
    private DateTime _suppressClickUntilUtc = DateTime.MinValue;
    private double _savedX = -1;
    private double _savedY = -1;
    private bool _userDragged;
    private bool _applyingClamp;

    private ConfirmationRequest? _request;
    private bool _expanded;
    private bool _resolved;
    private bool _closingForGood;
    private double _animFromWidth = CollapsedSize;
    private double _animFromHeight = CollapsedSize;
    private double _animToWidth = CollapsedSize;
    private double _animToHeight = CollapsedSize;
    private double _animElapsed;
    private const double AnimDurationMs = 220;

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
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        Width = CollapsedSize;
        Height = CollapsedSize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Title = "QQ 调课同步";

        // ── 闲置态：半透明圆点 ──
        _idleRoot = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        _idleRoot.Children.Add(new Ellipse
        {
            Width = CollapsedSize,
            Height = CollapsedSize,
            Fill = new SolidColorBrush(Color.Parse("#331E1E1E"))
        });
        _idleRoot.Children.Add(new Ellipse
        {
            Width = 16,
            Height = 16,
            Fill = new SolidColorBrush(Color.Parse("#CC0F6CBD")),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        });

        // ── 卡片态（展开后可见）──
        _headerText = new TextBlock
        {
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            Foreground = new SolidColorBrush(Color.Parse("#FFFFFFFF")),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        _closeText = new TextBlock
        {
            Text = "×",
            FontSize = 18,
            Foreground = new SolidColorBrush(Color.Parse("#B3FFFFFF")),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        _closeText.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            Resolve(new CapsuleChoice(false, 0));
        };

        var header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto")
        };
        header.Children.Add(_headerText);
        Grid.SetColumn(_closeText, 1);
        header.Children.Add(_closeText);

        _bodyText = new TextBlock
        {
            FontSize = 13,
            Foreground = new SolidColorBrush(Color.Parse("#E6FFFFFF")),
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 3,
            Margin = new Thickness(0, 8, 0, 0)
        };

        _pendingText = new TextBlock
        {
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.Parse("#B30F6CBD")),
            Margin = new Thickness(0, 4, 0, 0),
            IsVisible = false
        };

        _buttons = new StackPanel { Spacing = 6, Margin = new Thickness(0, 10, 0, 0) };

        _hintText = new TextBlock
        {
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.Parse("#80FFFFFF")),
            Margin = new Thickness(0, 8, 0, 0)
        };

        _cardContent = new StackPanel
        {
            Margin = new Thickness(14, 12, 14, 12),
            Children = { header, _pendingText, _bodyText, _buttons, _hintText }
        };

        _cardRoot = new Border
        {
            CornerRadius = new CornerRadius(14),
            Background = new SolidColorBrush(Color.Parse("#F01C1C1C")),
            BoxShadow = BoxShadows.Parse("0 6 20 0 #55000000"),
            IsVisible = false,
            Opacity = 0,
            Child = _cardContent
        };

        _historyList = new StackPanel { Spacing = 6 };

        var historyCard = new Border
        {
            Width = HistoryWidth,
            MaxHeight = 360,
            CornerRadius = new CornerRadius(12),
            Background = new SolidColorBrush(Color.Parse("#FAFFFFFF")),
            BorderBrush = new SolidColorBrush(Color.Parse("#FFE2E2E2")),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 10, 12, 10),
            BoxShadow = BoxShadows.Parse("0 4 16 0 #33000000"),
            Child = new ScrollViewer
            {
                MaxHeight = 338,
                Content = _historyList,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            }
        };

        _historyPopup = new Popup
        {
            PlacementTarget = _idleRoot,
            Placement = PlacementMode.Right,
            IsLightDismissEnabled = true,
            Child = historyCard
        };

        _shell = new Border
        {
            CornerRadius = new CornerRadius(23),
            ClipToBounds = true,
            Background = Brushes.Transparent,
            Child = new Panel { Children = { _idleRoot, _cardRoot, _historyPopup } }
        };

        Content = _shell;

        // 拖动：用 AddHandler(handledEventsToo: true) 把被子控件（按钮 / 文本 / 圆点）
        // 吃掉或标记 Handled 的指针事件捞回根节点，否则胶囊会「焊死」在屏幕上。
        // 旧版用普通 += 订阅，子控件一旦把 e.Handled 置 true 就收不到事件，拖不动。
        _shell.AddHandler(InputElement.PointerPressedEvent, OnRootPointerPressed,
            RoutingStrategies.Bubble, handledEventsToo: true);
        _shell.AddHandler(InputElement.PointerReleasedEvent, OnRootPointerReleased,
            RoutingStrategies.Bubble, handledEventsToo: true);
        _shell.AddHandler(InputElement.TappedEvent, OnRootTapped,
            RoutingStrategies.Bubble, handledEventsToo: true);

        _animTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _animTimer.Tick += (_, _) => OnAnimationTick();

        _tickTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _tickTimer.Tick += (_, _) => OnSecondTick();

        // 系统级窗口拖动（BeginMoveDrag → WM_NCLBUTTONDOWN 模态循环）会吃掉鼠标松开事件，
        // 且 BeginMoveDrag 在部分平台是异步返回、返回时 Position 还没变。旧版把 FinishDrag()
        // 紧跟在 BeginMoveDrag 后面，会被 `Position == _pressPosition` 直接短路，导致
        // 拖完既不钳制也不落盘。改为监听 PositionChanged + 去抖，位置稳定后再统一处理。
        _dragSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        _dragSaveTimer.Tick += (_, _) =>
        {
            _dragSaveTimer.Stop();
            if (_animTimer.IsEnabled)
            {
                // 展开/收起动画期间尺寸在变，等动画结束再结算，避免把中间帧存成最终坐标。
                _dragSaveTimer.Start();
                return;
            }

            FinishDrag();
        };
        PositionChanged += (_, _) =>
        {
            if (_applyingClamp || _animTimer.IsEnabled)
            {
                return;
            }

            _dragSaveTimer.Stop();
            _dragSaveTimer.Start();
        };

        Opened += (_, _) =>
        {
            // 打开时才取屏幕：此时 Screens / Scaling 已经就绪，且能拿到宿主主窗口所在屏。
            ClampToScreen(useSaved: true);
            _tickTimer.Start();
        };
    }

    /// <summary>当前是否有待处理请求（展开态）。</summary>
    public bool HasPending => _request is not null && !_resolved;

    /// <summary>展示一条新的确认请求（已展开则直接换内容）。</summary>
    public void Present(ConfirmationRequest request)
    {
        if (_historyPopup.IsOpen)
        {
            _historyPopup.Close();
        }

        _request = request;
        _resolved = false;
        BuildContent(request);

        if (_expanded)
        {
            // 换一单时轻微脉冲，提示内容变了。
            Pulse();
            return;
        }

        Expand();
    }

    /// <summary>无请求时收回到小圆点。</summary>
    public void CollapseIfIdle()
    {
        if (!HasPending && _expanded)
        {
            Collapse();
        }
    }

    /// <summary>随插件停止一起关闭（不做动画）。</summary>
    public void CloseForGood()
    {
        _closingForGood = true;
        _tickTimer.Stop();
        _animTimer.Stop();
        Close();
    }

    /// <summary>点小圆点：在圆点旁边弹出/收起「最近调课」历史面板。</summary>
    private void ToggleHistory()
    {
        // PointerReleased 与 Tapped 可能同时到达，250ms 内只处理一次。
        if ((DateTime.UtcNow - _lastHistoryToggleUtc).TotalMilliseconds < 250)
        {
            return;
        }

        _lastHistoryToggleUtc = DateTime.UtcNow;

        if (_historyPopup.IsOpen)
        {
            _historyPopup.Close();
            return;
        }

        if (_historyProvider is null)
        {
            return;
        }

        BuildHistory();

        // 靠近屏幕右边缘时往左弹，避免卡片跑到屏幕外。取宿主主窗口所在屏，别用 Screens.Primary 猜。
        var area = ResolveScreen();
        var dotX = Position.X + Width * (area?.Scaling ?? 1.0) / 2.0;
        _historyPopup.Placement = area is not null
                                  && dotX > area.Value.X + area.Value.Width * 0.6
            ? PlacementMode.Left
            : PlacementMode.Right;
        _historyPopup.Open();
    }

    private void BuildHistory()
    {
        _historyList.Children.Clear();
        var records = _historyProvider?.Invoke() ?? Array.Empty<LessonPatchRecord>();
        var today = DateTime.Today;

        _historyList.Children.Add(new TextBlock
        {
            Text = "最近调课",
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Foreground = new SolidColorBrush(Color.Parse("#FF1A1A1A")),
            Margin = new Thickness(0, 0, 0, 2)
        });

        if (records.Count == 0)
        {
            _historyList.Children.Add(new TextBlock
            {
                Text = "还没有调课记录",
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.Parse("#FF777777"))
            });
            return;
        }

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
            Foreground = new SolidColorBrush(Color.Parse("#FF777777"))
        });

        var sender = string.IsNullOrWhiteSpace(record.Sender) ? "老师" : record.Sender.Trim();
        var raw = string.IsNullOrWhiteSpace(record.RawMessage) ? "（无原话）" : record.RawMessage.Trim();

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        row.Children.Add(new TextBlock
        {
            Text = $"{sender}: {Truncate(raw, 38)}",
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.Parse("#FF2A2A2A")),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        });

        if (!string.IsNullOrWhiteSpace(record.RawMessage))
        {
            var copy = new Button
            {
                Content = "复制",
                FontSize = 11,
                Height = 22,
                Padding = new Thickness(8, 0, 8, 0),
                CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush(Color.Parse("#FFF0F0F0")),
                Margin = new Thickness(6, 0, 0, 0)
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
            Text = $"执行: 第{record.Lesson}节{record.OriginalSubjectName}改{record.NewSubjectName}（已生效）",
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.Parse("#FF0F6CBD"))
        });
        panel.Children.Add(new Border
        {
            Height = 1,
            Background = new SolidColorBrush(Color.Parse("#FFEDEDED")),
            Margin = new Thickness(0, 5, 0, 3)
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

    private void BuildContent(ConfirmationRequest request)
    {
        var time = request.ReceivedAt;
        var clock = DateTime.Now - time < TimeSpan.FromMinutes(1)
            ? "刚刚"
            : time.ToString("HH:mm");
        var sender = string.IsNullOrWhiteSpace(request.Sender) ? request.Source : request.Sender;
        _headerText.Text = $"{sender} · {clock}{(request.IsUrgent ? " · 紧急" : string.Empty)}";

        _bodyText.Text = request.Body;

        _pendingText.IsVisible = request.PendingCount > 1;
        _pendingText.Text = request.PendingCount > 1
            ? $"还有 {request.PendingCount - 1} 条待确认，处理完这条会自动继续"
            : string.Empty;

        _buttons.Children.Clear();
        if (request.Kind == ConfirmationKind.Clarification)
        {
            foreach (var candidate in request.Candidates.Take(4))
            {
                var lesson = candidate.Lesson;
                _buttons.Children.Add(CreateButton(
                    $"{candidate.TimeLabel} {candidate.SubjectName}",
                    "#FF0F6CBD",
                    () => Resolve(new CapsuleChoice(true, lesson))));
            }
        }
        else
        {
            _buttons.Children.Add(CreateButton("确认执行", "#FF0F6CBD", () => Resolve(new CapsuleChoice(true, 0))));
        }

        _buttons.Children.Add(CreateButton("忽略", "#33FFFFFF", () => Resolve(new CapsuleChoice(false, 0)), light: true));

        var buttonCount = _buttons.Children.Count;
        var targetHeight = Math.Max(CapsuleMinHeight, 92 + buttonCount * 44 + (request.PendingCount > 1 ? 18 : 0));
        AnimateTo(ExpandedWidth, targetHeight, expand: true);
        _cardRoot.IsVisible = true;
        _idleRoot.IsVisible = false;
        _tickTimer.Start();
        UpdateHint();
    }

    private Button CreateButton(string text, string background, Action onClick, bool light = false)
    {
        var button = new Button
        {
            Content = new TextBlock
            {
                Text = text,
                FontSize = 13,
                Foreground = light
                    ? new SolidColorBrush(Color.Parse("#FFFFFFFF"))
                    : new SolidColorBrush(Color.Parse("#FFFFFFFF")),
                HorizontalAlignment = HorizontalAlignment.Center
            },
            Height = 38,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            CornerRadius = new CornerRadius(9),
            Background = new SolidColorBrush(Color.Parse(background)),
            Padding = new Thickness(10, 0, 10, 0)
        };
        button.Click += (_, _) =>
        {
            onClick();
        };
        return button;
    }

    private void Expand()
    {
        _expanded = true;
        _idleRoot.IsVisible = false;
        _cardRoot.IsVisible = true;
        _cardRoot.Opacity = 0;
    }

    private void Collapse()
    {
        _expanded = false;
        AnimateTo(CollapsedSize, CollapsedSize, expand: false);
    }

    private void Pulse()
    {
        _cardRoot.Opacity = 0.35;
        _cardRoot.Opacity = 1;
    }

    private void Resolve(CapsuleChoice choice)
    {
        if (_resolved)
        {
            return;
        }

        _resolved = true;
        _request = null;
        _tickTimer.Stop();
        try
        {
            Resolved?.Invoke(choice);
        }
        catch
        {
            // 回调异常不能卡住胶囊。
        }

        if (!_closingForGood)
        {
            Collapse();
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

        UpdateHint();
    }

    private void UpdateHint()
    {
        if (_request is not { } request)
        {
            return;
        }

        var left = request.ExpiresAt - DateTime.Now;
        if (left < TimeSpan.Zero)
        {
            left = TimeSpan.Zero;
        }

        _hintText.Text = $"剩余 {left.Minutes:00}:{left.Seconds:00} · 超时自动忽略";
    }

    private void AnimateTo(double width, double height, bool expand)
    {
        _animFromWidth = Width;
        _animFromHeight = Height;
        _animToWidth = width;
        _animToHeight = height;
        _animElapsed = 0;
        _animatingExpand = expand;
        _animTimer.Start();
    }

    private bool _animatingExpand;

    private void OnAnimationTick()
    {
        _animElapsed += 16;
        var t = Math.Clamp(_animElapsed / AnimDurationMs, 0, 1);
        // 展开用轻微回弹，收起用平滑缓出。
        var eased = _animatingExpand ? EaseOutBack(t) : EaseOutCubic(t);

        Width = _animFromWidth + (_animToWidth - _animFromWidth) * eased;
        Height = _animFromHeight + (_animToHeight - _animFromHeight) * eased;
        // 胶囊从小圆点展开成 340x200 时尺寸会变大，每一帧都重新钳制，
        // 保证任何时刻窗口右/下边缘都不会越过工作区。
        ClampToScreen();
        _cardRoot.Opacity = _animatingExpand ? Math.Clamp(t * 2, 0, 1) : Math.Clamp(1 - t * 3, 0, 1);

        if (t < 1)
        {
            return;
        }

        _animTimer.Stop();
        if (!_animatingExpand)
        {
            _cardRoot.IsVisible = false;
            _idleRoot.IsVisible = true;
            Width = CollapsedSize;
            Height = CollapsedSize;
        }
    }

    private static double EaseOutCubic(double t) => 1 - Math.Pow(1 - t, 3);

    private static double EaseOutBack(double t)
    {
        const double c1 = 1.70158;
        const double c3 = c1 + 1;
        return 1 + c3 * Math.Pow(t - 1, 3) + c1 * Math.Pow(t - 1, 2);
    }

    /// <summary>
    /// 取「宿主主窗口所在的屏幕工作区」，而不是 Screens.All.FirstOrDefault() 里某个未知虚拟屏。
    /// 优先级：宿主主窗口 → 胶囊自身当前位置 → Primary → All 兜底。
    /// 只返回纯值类型，不显式引用 Avalonia 的 Screen 类型名（各版本命名空间不一致）。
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

    /// <summary>
    /// 把窗口左上角钳制在当前屏幕工作区内（WorkingArea 已排除任务栏）。
    /// 窗口宽高是 DIP，工作区与 Position 是物理像素，缩放由 Screen.Scaling 换算。
    /// useSaved=true 时优先读取配置里上次拖拽的 X/Y，并同样钳制。
    /// </summary>
    private void ClampToScreen(bool useSaved = false)
    {
        var area = ResolveScreen();
        if (area is null || area.Value.Width <= 0 || area.Value.Height <= 0)
        {
            return;
        }

        var desiredX = useSaved ? CapsulePositionCalculator.FromSaved(_savedX) : Position.X;
        var desiredY = useSaved ? CapsulePositionCalculator.FromSaved(_savedY) : Position.Y;

        var point = CapsulePositionCalculator.Clamp(
            area.Value,
            Width,
            Height,
            MarginDip,
            desiredX,
            desiredY);

        if (point.X != Position.X || point.Y != Position.Y)
        {
            // 钳制本身也会改 Position，别让它反过来触发「用户拖动」的去抖结算。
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

    /// <summary>
    /// 根节点用 handledEventsToo 捞回指针事件：子控件把 e.Handled 置 true 也照样能拖。
    /// BeginMoveDrag 在 Windows 上会进入系统模态移动循环，鼠标松开事件被系统消费，
    /// 因此这里不结算坐标，统一交给 PositionChanged 去抖（见 _dragSaveTimer）和
    /// PointerReleased 兜底。
    /// </summary>
    private void OnRootPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        // 按钮 / 关闭叉 / 输入类控件优先响应点击，避免一点按钮就把窗口拖走。
        if (IsInsideInteractiveChild(e.Source))
        {
            _suppressClickUntilUtc = DateTime.UtcNow.AddMilliseconds(300);
            return;
        }

        _pressPosition = Position;
        _userDragged = true;
        if (_historyPopup.IsOpen)
        {
            _historyPopup.Close();
        }

        try
        {
            BeginMoveDrag(e);
        }
        catch
        {
            // 某些平台 BeginMoveDrag 会立即返回或抛错；位置变化由 PositionChanged 兜底，
            // PointerReleased 能收到时也会补一次钳制。
        }
    }

    private void OnRootPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (Position != _pressPosition)
        {
            // 系统拖动循环若把松开事件漏了回来，这里立即拉回工作区；
            // 落盘由 PositionChanged 去抖统一负责，避免重复写配置。
            ClampToScreen();
            _suppressClickUntilUtc = DateTime.UtcNow.AddMilliseconds(300);
            return;
        }

        _userDragged = false;
        if (DateTime.UtcNow < _suppressClickUntilUtc || _expanded)
        {
            return;
        }

        ToggleHistory();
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
            if (!_expanded)
            {
                ToggleHistory();
            }
        }

        e.Handled = true;
    }

    /// <summary>位置稳定后：先拉回工作区，再把新坐标写回配置文件。</summary>
    private void FinishDrag()
    {
        if (_applyingClamp || _animTimer.IsEnabled)
        {
            return;
        }

        ClampToScreen();
        if (!_userDragged)
        {
            return;
        }

        _userDragged = false;
        SavePosition();
        _suppressClickUntilUtc = DateTime.UtcNow.AddMilliseconds(300);
    }

    private bool IsInsideInteractiveChild(object? source)
    {
        if (source is not Visual visual)
        {
            return false;
        }

        for (var current = visual; current is not null; current = current.GetVisualParent())
        {
            if (current is Button or TextBox or ScrollViewer || ReferenceEquals(current, _closeText))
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

    private void SavePosition()
    {
        _onMoved?.Invoke(Position.X, Position.Y);
    }

    protected override void OnClosed(EventArgs e)
    {
        _tickTimer.Stop();
        _animTimer.Stop();
        _dragSaveTimer.Stop();
        base.OnClosed(e);
    }
}
