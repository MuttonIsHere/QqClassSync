using QqClassSync.Services;

namespace QqSync.Tests;

/// <summary>
/// 悬浮胶囊坐标钳制：把物理像素 / DIP / 缩放 / 多屏负坐标 / 旧配置越界全部钉死。
/// </summary>
internal static class CapsulePositionTests
{
    private static int _failed;

    internal static int Run()
    {
        _failed = 0;

        // 100% 缩放：工作区 1920x1040（任务栏已排除），圆点 46x46 DIP，边距 16。
        var full = new ScreenWorkArea(0, 0, 1920, 1040, 1.0);
        Check("1x 默认停靠右下角", CapsulePositionCalculator.Clamp(full, 46, 46),
            new ScreenPoint(1920 - 46 - 16, 1040 - 46 - 16));

        // 150% 缩放：物理 2880x1560，窗口物理宽 = 46*1.5 = 69，边距 = 16*1.5 = 24。
        var hidpi = new ScreenWorkArea(0, 0, 2880, 1560, 1.5);
        Check("1.5x 默认停靠右下角", CapsulePositionCalculator.Clamp(hidpi, 46, 46),
            new ScreenPoint(2880 - 69 - 24, 1560 - 69 - 24));

        // 展开态 340x200 DIP @1.5 = 510x300 物理，必须整体留在工作区内。
        Check("1.5x 展开卡片不越界", CapsulePositionCalculator.Clamp(hidpi, 340, 200),
            new ScreenPoint(2880 - 510 - 24, 1560 - 300 - 24));

        // 旧配置越界（换过分辨率 / 显示器）→ 拉回右下角内侧。
        Check("保存值越界被钳制", CapsulePositionCalculator.Clamp(full, 46, 46, 16, 5000, 3000),
            new ScreenPoint(1920 - 46 - 16, 1040 - 46 - 16));

        // 合法保存值原样保留，不再自己瞎算位置。
        Check("保存值合法原样保留", CapsulePositionCalculator.Clamp(full, 46, 46, 16, 320, 260),
            new ScreenPoint(320, 260));

        // -1 哨兵 = 从未拖动过，回默认。
        Check("-1 哨兵回默认", CapsulePositionCalculator.Clamp(full, 46, 46, 16, -1, -1),
            new ScreenPoint(1920 - 46 - 16, 1040 - 46 - 16));

        // 多屏：左侧副屏 X 为负，默认停靠仍在该屏工作区内。
        var left = new ScreenWorkArea(-1920, 0, 1920, 1040, 1.0);
        Check("负坐标屏默认停靠", CapsulePositionCalculator.Clamp(left, 46, 46),
            new ScreenPoint(-1920 + 1920 - 46 - 16, 1040 - 46 - 16));
        Check("负坐标保存值保留", CapsulePositionCalculator.Clamp(left, 46, 46, 16, -1500, 200),
            new ScreenPoint(-1500, 200));
        Check("负坐标越界被拉回", CapsulePositionCalculator.Clamp(left, 46, 46, 16, 9999, 200),
            new ScreenPoint(-1920 + 1920 - 46 - 16, 200));

        // 窗口比工作区还大：至少左上角可见，绝不飞出去。
        var tiny = new ScreenWorkArea(0, 0, 100, 80, 1.0);
        Check("窗口大于工作区", CapsulePositionCalculator.Clamp(tiny, 340, 200),
            new ScreenPoint(16, 16));

        // 异常缩放回退到 1.0。
        var badScale = new ScreenWorkArea(0, 0, 1920, 1040, double.NaN);
        Check("异常缩放回退 1.0", CapsulePositionCalculator.Clamp(badScale, 46, 46),
            new ScreenPoint(1920 - 46 - 16, 1040 - 46 - 16));

        // 配置哨兵转换。
        Check("FromSaved(-1) = null", CapsulePositionCalculator.FromSaved(-1) is null, true);
        Check("FromSaved(-1500) 保留", CapsulePositionCalculator.FromSaved(-1500), -1500d);
        Check("FromSaved(NaN) = null", CapsulePositionCalculator.FromSaved(double.NaN) is null, true);

        // ── 边缘吸附（贴边并隐藏一半）──
        // 工作区 1920x1040 @1.0，球 60x60 DIP，边距 12，阈值 50：
        // left=12 top=12 right=1848 bottom=968，halfW=halfH=30。
        // 左边缘：x=40 → 40-12=28 ≤ 50，贴边隐藏一半 → 0-30 = -30。
        Check("左边缘吸附隐藏一半",
            CapsulePositionCalculator.SnapToEdgeHalfHidden(full, 60, 60, 12, 50, 40, 500),
            new ScreenPoint(-30, 500));

        // 右边缘：x=1840 → 1848-1840=8 ≤ 50 → 1920-30 = 1890。
        Check("右边缘吸附隐藏一半",
            CapsulePositionCalculator.SnapToEdgeHalfHidden(full, 60, 60, 12, 50, 1840, 500),
            new ScreenPoint(1890, 500));

        // 上边缘：y=40 → 28 ≤ 50 → 0-30 = -30。
        Check("上边缘吸附隐藏一半",
            CapsulePositionCalculator.SnapToEdgeHalfHidden(full, 60, 60, 12, 50, 500, 40),
            new ScreenPoint(500, -30));

        // 下边缘：y=960 → 968-960=8 ≤ 50 → 1040-30 = 1010。
        Check("下边缘吸附隐藏一半",
            CapsulePositionCalculator.SnapToEdgeHalfHidden(full, 60, 60, 12, 50, 500, 960),
            new ScreenPoint(500, 1010));

        // 屏幕中部：不吸附，原样返回。
        Check("中部不吸附",
            CapsulePositionCalculator.SnapToEdgeHalfHidden(full, 60, 60, 12, 50, 500, 500),
            new ScreenPoint(500, 500));

        // 阈值边界：距离正好 50 → 吸附；51 → 不吸附。
        Check("阈值内(50)吸附",
            CapsulePositionCalculator.SnapToEdgeHalfHidden(full, 60, 60, 12, 50, 62, 500),
            new ScreenPoint(-30, 500));
        Check("阈值外(51)不吸附",
            CapsulePositionCalculator.SnapToEdgeHalfHidden(full, 60, 60, 12, 50, 63, 500),
            new ScreenPoint(63, 500));

        // 1.5x：球 60 DIP = 90 物理，边距 18，阈值 75，halfW 45；x=90 → 90-18=72 ≤ 75 → 0-45 = -45。
        Check("1.5x 左边缘吸附",
            CapsulePositionCalculator.SnapToEdgeHalfHidden(hidpi, 60, 60, 12, 50, 90, 800),
            new ScreenPoint(-45, 800));

        // 越界输入先钳制到 1848（右边缘内），再判定为靠近右边缘 → 1890。
        Check("越界输入先钳制再吸附",
            CapsulePositionCalculator.SnapToEdgeHalfHidden(full, 60, 60, 12, 50, 5000, 500),
            new ScreenPoint(1890, 500));

        // 多屏负坐标：左侧副屏左边 -1920，贴左边缘隐藏一半 → -1920-30 = -1950。
        Check("负坐标屏左边缘吸附",
            CapsulePositionCalculator.SnapToEdgeHalfHidden(left, 60, 60, 12, 50, -1890, 500),
            new ScreenPoint(-1950, 500));

        // 手动拖拽位移换算：起点窗口(100,100)、起点指针(500,400)、当前指针(560,430) → 窗口(160,130)。
        Check("手动拖拽位移换算",
            CapsulePositionCalculator.DragTo(
                new ScreenPoint(100, 100), new ScreenPoint(500, 400), new ScreenPoint(560, 430)),
            new ScreenPoint(160, 130));

        return _failed;
    }

    private static void Check(string name, object actual, object expected)
    {
        var ok = Equals(actual, expected);
        Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {name} => {actual}（期望 {expected}）");
        if (!ok)
        {
            _failed++;
        }
    }
}
