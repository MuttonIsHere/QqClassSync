namespace QqClassSync.Services;

/// <summary>
/// 屏幕工作区（物理像素坐标）+ 该屏的 DPI 缩放系数。
/// X/Y 允许为负：多屏虚拟桌面里，左侧副屏的工作区 X 就是负数。
/// </summary>
public readonly record struct ScreenWorkArea(int X, int Y, int Width, int Height, double Scaling);

/// <summary>窗口左上角在屏幕上的物理像素坐标。</summary>
public readonly record struct ScreenPoint(int X, int Y);

/// <summary>
/// 悬浮胶囊坐标的纯计算：把 DIP 尺寸的窗口换算成物理像素，再死死钳制在
/// 「工作区 - 窗口 - 边距」范围内。
///
/// 单位约定（这是旧版飞出屏幕的根因）：
///   - Screen.WorkingArea / Window.Position 都是物理像素（PixelRect / PixelPoint）；
///   - Window.Width / Height 是 DIP，必须乘 Scaling 才是物理像素。
/// 旧版直接拿 DIP 尺寸去减物理像素的工作区，高 DPI 下窗口右侧/下侧会被裁掉；
/// 而保存的坐标完全不校验，换分辨率或换显示器后就落到屏幕外。
/// </summary>
public static class CapsulePositionCalculator
{
    /// <summary>默认边距（DIP），会随缩放一起换算。</summary>
    public const double DefaultMarginDip = 16;

    /// <summary>配置里 -1 表示「从未拖动过」。</summary>
    public const double UnsetSentinel = -1;

    /// <summary>
    /// 计算并钳制窗口左上角坐标。
    /// </summary>
    /// <param name="area">当前屏幕工作区（物理像素）与缩放。</param>
    /// <param name="windowWidthDip">窗口宽（DIP）。</param>
    /// <param name="windowHeightDip">窗口高（DIP）。</param>
    /// <param name="marginDip">边距（DIP）。</param>
    /// <param name="savedX">配置里保存的 X（物理像素）；null 表示用默认右下角停靠。</param>
    /// <param name="savedY">配置里保存的 Y（物理像素）；null 表示用默认右下角停靠。</param>
    public static ScreenPoint Clamp(
        ScreenWorkArea area,
        double windowWidthDip,
        double windowHeightDip,
        double marginDip = DefaultMarginDip,
        double? savedX = null,
        double? savedY = null)
    {
        var scale = NormalizeScale(area.Scaling);
        var winW = Math.Max(0, windowWidthDip) * scale;
        var winH = Math.Max(0, windowHeightDip) * scale;
        var margin = Math.Max(0, marginDip) * scale;

        var minX = area.X + margin;
        var minY = area.Y + margin;
        var maxX = area.X + Math.Max(0, area.Width) - winW - margin;
        var maxY = area.Y + Math.Max(0, area.Height) - winH - margin;

        // 窗口比工作区还大（极小屏 / 异常缩放）时，至少保证左上角在屏内。
        if (maxX < minX)
        {
            maxX = minX;
        }

        if (maxY < minY)
        {
            maxY = minY;
        }

        var x = Choose(savedX, maxX, minX, maxX);
        var y = Choose(savedY, maxY, minY, maxY);

        return new ScreenPoint((int)Math.Round(x), (int)Math.Round(y));
    }

    /// <summary>把配置哨兵值转成 null；其余值（含多屏负坐标）一律保留。</summary>
    public static double? FromSaved(double value) =>
        value == UnsetSentinel || double.IsNaN(value) || double.IsInfinity(value) ? null : value;

    private static double Choose(double? saved, double fallback, double min, double max)
    {
        // 双保险：即使调用方忘了先过 FromSaved，-1 也一律按「未设置」处理。
        if (saved is null || saved.Value == UnsetSentinel)
        {
            return fallback;
        }

        var value = saved.Value;
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            return fallback;
        }

        return Math.Clamp(value, min, max);
    }

    private static double NormalizeScale(double scale) =>
        double.IsFinite(scale) && scale > 0 ? scale : 1.0;
}
