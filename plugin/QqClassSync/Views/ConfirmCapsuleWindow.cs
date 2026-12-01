using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using QqClassSync.Services;

namespace QqClassSync.Views;

/// <summary>
/// 桌面悬浮胶囊：闲置时是一个半透明小圆点，有调课要确认时展开成小卡片。
///
/// 设计约束：
///   - 无边框、置顶、透明背景、圆角；按住卡片可拖动，坐标由调用方持久化；
///   - **不抢焦点**（ShowActivated=false，且从不调用 Activate），不打断老师正在用的软件；
///   - 全部用代码绘制，不引入图片资源；展开/收起用 16ms 定时器做轻量动画；
///   - 5 分钟无人处理自动收起并作废，由调用方决定是否重新排下一单。
/// </summary>
public sealed class ConfirmCapsuleWindow : Window
{
    private const double CollapsedSize = 46;
    private const double ExpandedWidth = 340;
    private const double CapsuleMinHeight = 104;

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
    private readonly Action<double, double>? _onMoved;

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

    public ConfirmCapsuleWindow(double savedX = -1, double savedY = -1, Action<double, double>? onMoved = null)
    {
        _onMoved = onMoved;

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

        _shell = new Border
        {
            CornerRadius = new CornerRadius(23),
            ClipToBounds = true,
            Background = Brushes.Transparent,
            Child = new Panel { Children = { _idleRoot, _cardRoot } }
        };

        Content = _shell;

        // 拖动：按在非按钮区域即可拖；松开时回写坐标。
        _shell.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                return;
            }

            try
            {
                BeginMoveDrag(e);
            }
            catch
            {
                // 某些窗口管理器不支持拖动，忽略即可。
            }
        };
        _shell.PointerReleased += (_, _) => SavePosition();

        _animTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _animTimer.Tick += (_, _) => OnAnimationTick();

        _tickTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _tickTimer.Tick += (_, _) => OnSecondTick();

        Opened += (_, _) =>
        {
            ApplySavedPosition(savedX, savedY);
            _tickTimer.Start();
        };
    }

    /// <summary>当前是否有待处理请求（展开态）。</summary>
    public bool HasPending => _request is not null && !_resolved;

    /// <summary>展示一条新的确认请求（已展开则直接换内容）。</summary>
    public void Present(ConfirmationRequest request)
    {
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

    private void ApplySavedPosition(double x, double y)
    {
        var screen = Screens.Primary ?? Screens.All.FirstOrDefault();
        if (screen is null)
        {
            return;
        }

        var area = screen.WorkingArea;
        if (x >= 0 && y >= 0
            && x < area.Right - 40
            && y < area.Bottom - 40)
        {
            Position = new PixelPoint((int)x, (int)y);
            return;
        }

        // 默认停在右下角，不挡板书区域。
        Position = new PixelPoint(
            area.Right - (int)CollapsedSize - 24,
            area.Bottom - (int)CollapsedSize - 48);
    }

    private void SavePosition()
    {
        if (_onMoved is null)
        {
            return;
        }

        _onMoved(Position.X, Position.Y);
    }

    protected override void OnClosed(EventArgs e)
    {
        _tickTimer.Stop();
        _animTimer.Stop();
        base.OnClosed(e);
    }
}
