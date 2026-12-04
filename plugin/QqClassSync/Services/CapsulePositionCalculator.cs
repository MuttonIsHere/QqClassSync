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

    /// <summary>默认边缘吸附阈值（DIP）：松手时离工作区边缘小于该值就吸附。</summary>
    public const double DefaultSnapThresholdDip = 50;

    /// <summary>
    /// 松手吸附：靠近工作区某条边时把球**贴到该边并隐藏一半**（球心正好落在边界线上），
    /// 既贴边又不完全占位置。只在距离小于 <paramref name="snapThresholdDip"/> 时吸附；
    /// 未吸附时按常规钳制，保证仍在工作区内。阈值与边距按 DIP 给，内部乘缩放换算成物理像素。
    /// 注意：吸附后的坐标是**故意越出工作区**的（隐藏一半），不要再回钳。
    /// </summary>
    public static ScreenPoint SnapToEdgeHalfHidden(
        ScreenWorkArea area,
        double windowWidthDip,
        double windowHeightDip,
        double marginDip = DefaultMarginDip,
        double snapThresholdDip = DefaultSnapThresholdDip,
        double? x = null,
        double? y = null)
    {
        var scale = NormalizeScale(area.Scaling);
        var winW = Math.Max(0, windowWidthDip) * scale;
        var winH = Math.Max(0, windowHeightDip) * scale;
        var margin = Math.Max(0, marginDip) * scale;
        var threshold = Math.Max(0, snapThresholdDip) * scale;

        var left = area.X + margin;
        var top = area.Y + margin;
        var right = area.X + Math.Max(0, area.Width) - winW - margin;
        var bottom = area.Y + Math.Max(0, area.Height) - winH - margin;

        if (right < left) right = left;
        if (bottom < top) bottom = top;

        // 先常规钳制，保证起点本身是合法位置。
        var nx = Math.Clamp(x ?? left, left, right);
        var ny = Math.Clamp(y ?? top, top, bottom);

        var halfW = winW / 2;
        var halfH = winH / 2;

        // 贴边隐藏一半：窗口左上角 = 屏幕边界 - 半个窗口尺寸，球心压在边界线上。
        if (nx - left <= threshold)
        {
            nx = area.X - halfW;
        }
        else if (right - nx <= threshold)
        {
            nx = area.X + area.Width - halfW;
        }

        if (ny - top <= threshold)
        {
            ny = area.Y - halfH;
        }
        else if (bottom - ny <= threshold)
        {
            ny = area.Y + area.Height - halfH;
        }

        return new ScreenPoint((int)Math.Round(nx), (int)Math.Round(ny));
    }

    /// <summary>
    /// 手动拖拽（触摸 / 笔）的位移换算：窗口新位置 = 起始窗口位置 + 指针位移。
    /// 起点与当前点都是屏幕物理像素，避免窗口移动后相对坐标自我抵消。
    /// </summary>
    public static ScreenPoint DragTo(ScreenPoint startWindow, ScreenPoint startPointer, ScreenPoint currentPointer) =>
        new(startWindow.X + currentPointer.X - startPointer.X,
            startWindow.Y + currentPointer.Y - startPointer.Y);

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
