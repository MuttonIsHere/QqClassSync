using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using QqClassSync.Models;

namespace QqClassSync.Views;

/// <summary>
/// 大屏人工介入窗口：同一科目有多节、无法自动判定时，把候选节次列成大按钮，
/// 由屏幕前的同学/管理员点一下直接执行，10 分钟无人点击自动作废。
///
/// 为什么不用宿主提醒的正文区域：提醒正文是宿主主窗口的一部分，是否命中鼠标
/// 取决于主窗口当前模式（全屏/隐藏/鼠标穿透），不能保证按钮一定点得到。
/// 这里用独立置顶窗口，只做这一件事，点击行为确定。
/// </summary>
public sealed class ManualPickWindow : Window
{
    private readonly DispatcherTimer _timer;
    private readonly TextBlock _countdownText;
    private readonly Action<LessonCandidate?> _onResolved;
    private readonly DateTime _expiresAt;
    private bool _resolved;

    public ManualPickWindow(
        TiaokeClarification request,
        string source,
        DateTime expiresAt,
        Action<LessonCandidate?> onResolved)
    {
        _onResolved = onResolved;
        _expiresAt = expiresAt;

        Title = "调课待确认 - QQ 调课同步";
        Width = 520;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        RequestedThemeVariant = ThemeVariant.Light;
        Background = new SolidColorBrush(Color.Parse("#FFFFFFFF"));

        var subjectLabel = request.SubjectName.EndsWith('课') ? request.SubjectName : request.SubjectName + "课";
        var target = request.CommandIndex >= 0 && request.CommandIndex < request.Commands.Count
            ? request.Commands[request.CommandIndex].ToSubject
            : string.Empty;
        var targetText = string.IsNullOrWhiteSpace(target) ? string.Empty : $"（改为{target}）";

        var root = new StackPanel
        {
            Margin = new Thickness(24, 20, 24, 20),
            Spacing = 10
        };

        root.Children.Add(new TextBlock
        {
            Text = "检测到调课，请选择要修改的节次",
            FontSize = 20,
            FontWeight = FontWeight.SemiBold,
            Foreground = new SolidColorBrush(Color.Parse("#FF1A1A1A")),
            TextWrapping = TextWrapping.Wrap
        });

        root.Children.Add(new TextBlock
        {
            Text = $"今天有 {request.Candidates.Count} 节{subjectLabel}{targetText}，无法自动判断是哪一节。"
                   + $"来源：{source}",
            FontSize = 13,
            Foreground = new SolidColorBrush(Color.Parse("#FF5F5F5F")),
            TextWrapping = TextWrapping.Wrap
        });

        foreach (var candidate in request.Candidates.Take(6))
        {
            var button = new Button
            {
                Content = $"[{candidate.TimeLabel} {candidate.SubjectName}]",
                FontSize = 16,
                Padding = new Thickness(18, 12, 18, 12),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                CornerRadius = new CornerRadius(8),
                Background = new SolidColorBrush(Color.Parse("#FF0F6CBD")),
                Foreground = Brushes.White
            };
            button.Click += (_, _) => Resolve(candidate);
            root.Children.Add(button);
        }

        var cancel = new Button
        {
            Content = "取消这次调课",
            FontSize = 14,
            Padding = new Thickness(18, 10, 18, 10),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(Color.Parse("#FFF0F0F0")),
            Foreground = new SolidColorBrush(Color.Parse("#FF333333"))
        };
        cancel.Click += (_, _) => Resolve(null);
        root.Children.Add(cancel);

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
            Child = root
        };

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => OnTick();
        _timer.Start();
        UpdateCountdown();
    }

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

        _countdownText.Text = $"剩余 {left.Minutes:00}:{left.Seconds:00}，超时自动作废；点击后立即修改课表。";
    }

    private void Resolve(LessonCandidate? candidate)
    {
        if (_resolved)
        {
            return;
        }

        _resolved = true;
        _timer.Stop();
        try
        {
            _onResolved(candidate);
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
            // 回调里可能已经关掉了这个窗口（例如又弹了新的选择框）。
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
                // 同上：关闭动作不因回调异常失败。
            }
        }

        base.OnClosing(e);
    }
}
