using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using QqClassSync.Models;

namespace QqClassSync.Views;

/// <summary>
/// 人工介入窗口：自动识别不了（正则未命中 / AI 失败 / 未命中触发词但像调课）时弹出，
/// 展示原文与今天课表，让老师在大屏上点两下完成调课（先选节次，再选目标科目），
/// 10 分钟无人操作自动关闭。
///
/// 为什么用独立置顶窗口：宿主提醒正文区是否可点取决于主窗口当前模式（全屏/隐藏/鼠标穿透），
/// 独立窗口的点击行为确定；且只在「识别不了」时出现，平时不打扰。
/// </summary>
public sealed class ManualFixWindow : Window
{
    private const double ButtonHeight = 48;
    private const double GridButtonWidth = 246;
    private const double SubjectButtonWidth = 160;

    private readonly DispatcherTimer _timer;
    private readonly TextBlock _countdownText;
    private readonly StackPanel _stepHost;
    private readonly Action<ManualFixChoice?> _onResolved;
    private readonly DateTime _expiresAt;
    private readonly IReadOnlyList<ManualFixLessonOption> _lessons;
    private readonly IReadOnlyList<string> _subjects;
    private bool _resolved;

    public ManualFixWindow(
        string rawText,
        string source,
        DateTime expiresAt,
        IReadOnlyList<ManualFixLessonOption> lessons,
        IReadOnlyList<string> subjects,
        Action<ManualFixChoice?> onResolved)
    {
        _onResolved = onResolved;
        _expiresAt = expiresAt;
        _lessons = lessons;
        _subjects = subjects;

        Title = "调课待人工处理 - 不想换课表";
        Width = 560;
        SizeToContent = SizeToContent.Height;
        MaxHeight = 780;
        CanResize = false;
        ShowInTaskbar = false;
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        RequestedThemeVariant = ThemeVariant.Light;
        Background = new SolidColorBrush(Color.Parse("#FFFFFFFF"));

        var root = new StackPanel
        {
            Margin = new Thickness(24, 20, 24, 20),
            Spacing = 10
        };

        root.Children.Add(new TextBlock
        {
            Text = "没看懂这条通知，请手动处理",
            FontSize = 20,
            FontWeight = FontWeight.SemiBold,
            Foreground = new SolidColorBrush(Color.Parse("#FF1A1A1A")),
            TextWrapping = TextWrapping.Wrap
        });

        // 原文卡片：让老师先确认弹出来的确实是这条通知。
        root.Children.Add(new Border
        {
            Background = new SolidColorBrush(Color.Parse("#FFF6F8FB")),
            BorderBrush = new SolidColorBrush(Color.Parse("#FFDCE3EA")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10, 12, 10),
            Child = new TextBlock
            {
                Text = $"来源：{source}\n原文：{rawText}",
                FontSize = 13,
                Foreground = new SolidColorBrush(Color.Parse("#FF333333")),
                TextWrapping = TextWrapping.Wrap
            }
        });

        root.Children.Add(new TextBlock
        {
            Text = "在下面点两下就能改：先选要改哪一节，再选改成什么科目。",
            FontSize = 13,
            Foreground = new SolidColorBrush(Color.Parse("#FF5F5F5F")),
            TextWrapping = TextWrapping.Wrap
        });

        _stepHost = new StackPanel { Spacing = 8 };
        root.Children.Add(_stepHost);

        _countdownText = new TextBlock
        {
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.Parse("#FF8A8A8A")),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0)
        };
        root.Children.Add(_countdownText);

        Content = new Border
        {
            BorderBrush = new SolidColorBrush(Color.Parse("#FFE0E0E0")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Child = new ScrollViewer
            {
                MaxHeight = 740,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = root
            }
        };

        ShowLessonStep();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => OnTick();
        _timer.Start();
        UpdateCountdown();
    }

    // ── 第 1 步：选要改哪一节 ───────────────────────────────────────────────

    private void ShowLessonStep()
    {
        _stepHost.Children.Clear();
        _stepHost.Children.Add(StepTitle("① 要改哪一节？"));

        var panel = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var lesson in _lessons)
        {
            var option = lesson;
            panel.Children.Add(CreateButton(
                $"{option.TimeLabel} {option.SubjectName}",
                "#FF0F6CBD",
                () => ShowSubjectStep(option),
                width: GridButtonWidth));
        }

        _stepHost.Children.Add(panel);
        _stepHost.Children.Add(CreateButton("忽略这条通知（不改课表）", "#FFF0F0F0", () => Resolve(null), darkText: true));
    }

    // ── 第 2 步：选改成什么科目 ─────────────────────────────────────────────

    private void ShowSubjectStep(ManualFixLessonOption lesson)
    {
        _stepHost.Children.Clear();
        _stepHost.Children.Add(StepTitle($"② 把「{lesson.TimeLabel} {lesson.SubjectName}」改成哪一科？"));

        var targets = _subjects
            .Where(name => !string.Equals(name, lesson.SubjectName, StringComparison.Ordinal))
            .Take(30)
            .ToList();

        if (targets.Count == 0)
        {
            _stepHost.Children.Add(new TextBlock
            {
                Text = "今天课表里没有其它科目可选，请返回或忽略。",
                FontSize = 13,
                Foreground = new SolidColorBrush(Color.Parse("#FF8A8A8A")),
                TextWrapping = TextWrapping.Wrap
            });
        }
        else
        {
            var panel = new WrapPanel { Orientation = Orientation.Horizontal };
            foreach (var target in targets)
            {
                var selected = target;
                panel.Children.Add(CreateButton(
                    selected,
                    "#FF0F6CBD",
                    () => Resolve(new ManualFixChoice(lesson.Lesson, lesson.SubjectName, selected)),
                    width: SubjectButtonWidth));
            }

            _stepHost.Children.Add(panel);
        }

        _stepHost.Children.Add(CreateButton("← 返回重选节次", "#FFF0F0F0", ShowLessonStep, darkText: true));
        _stepHost.Children.Add(CreateButton("忽略这条通知（不改课表）", "#FFF0F0F0", () => Resolve(null), darkText: true));
    }

    private static TextBlock StepTitle(string text) => new()
    {
        Text = text,
        FontSize = 15,
        FontWeight = FontWeight.SemiBold,
        Foreground = new SolidColorBrush(Color.Parse("#FF102A43")),
        TextWrapping = TextWrapping.Wrap
    };

    /// <summary>触摸友好的大按钮：高 48 DIP（≥ 44 触摸目标）。</summary>
    private static Button CreateButton(string text, string background, Action onClick, bool darkText = false, double width = double.NaN)
    {
        var button = new Button
        {
            Content = new TextBlock
            {
                Text = text,
                FontSize = 14,
                FontWeight = FontWeight.SemiBold,
                Foreground = new SolidColorBrush(Color.Parse(darkText ? "#FF444444" : "#FFFFFFFF")),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap
            },
            MinHeight = ButtonHeight,
            Height = ButtonHeight,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(Color.Parse(background)),
            Padding = new Thickness(12, 0, 12, 0),
            Margin = new Thickness(3)
        };

        if (!double.IsNaN(width))
        {
            button.Width = width;
        }

        button.Click += (_, _) => onClick();
        return button;
    }

    // ── 计时与收尾 ───────────────────────────────────────────────────────────

    private void OnTick()
    {
        if (_resolved)
        {
            return;
        }

        if (DateTime.Now >= _expiresAt)
        {
            Resolve(null);
            return;
        }

        UpdateCountdown();
    }

    private void UpdateCountdown()
    {
        var left = _expiresAt - DateTime.Now;
        if (left < TimeSpan.Zero)
        {
            left = TimeSpan.Zero;
        }

        _countdownText.Text = $"剩余 {left.Minutes:00}:{left.Seconds:00}，超时自动关闭；选完科目后立即修改今天课表（临时层）。";
    }

    private void Resolve(ManualFixChoice? choice)
    {
        if (_resolved)
        {
            return;
        }

        _resolved = true;
        _timer.Stop();
        try
        {
            _onResolved(choice);
        }
        catch
        {
            // 回调失败不能把窗口卡住；调用方会写日志。
        }

        try
        {
            Close();
        }
        catch
        {
            // 回调里可能已经关掉了窗口。
        }
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!_resolved)
        {
            _resolved = true;
            _timer.Stop();
            try
            {
                _onResolved(null);
            }
            catch
            {
                // 关闭动作不因回调异常失败。
            }
        }

        base.OnClosing(e);
    }
}
