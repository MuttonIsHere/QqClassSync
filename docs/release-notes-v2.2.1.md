# v2.2.1 — 悬浮胶囊坐标系与拖拽修复

紧急修复：胶囊初始位置飞到屏幕右下角外面、悬浮球拖不动。

## 1. 屏幕边界（坐标系 + DPI 缩放）

- 新增纯函数模块 `Services/CapsulePositionCalculator.cs`：统一按 **WorkingArea（已排除任务栏）+ Screen.Scaling** 换算。
- 根因：`WorkingArea` / `Window.Position` 是物理像素，`Window.Width/Height` 是 DIP。旧版直接拿 DIP 尺寸去减物理像素的工作区，高 DPI 下窗口右/下边缘被裁掉；保存的坐标又完全不校验，换分辨率或换显示器后就落到屏幕外。
- 初始坐标死死钳制在 `工作区 - 窗口物理尺寸 - Margin(16 DIP)` 以内；配置里保存的旧坐标同样钳制。
- 胶囊从小圆点展开成 340×200 卡片时，动画每一帧都重新钳制，任何时刻都不会越界。
- 多屏防呆：`ResolveScreen()` 优先按**宿主主窗口所在屏**取屏（`ScreenFromPoint`），再依次退到胶囊自身位置 / `Primary` / `All` 兜底，不再用 `Screens.All.FirstOrDefault()` 猜一个未知虚拟屏。

## 2. 拖拽

- `PointerPressed` / `PointerReleased` / `Tapped` 全部改到根节点用 `AddHandler(..., handledEventsToo: true)`：按钮、文本、圆点即使把 `e.Handled` 置为 true，事件也能被捞回来。
- 保留 `BeginMoveDrag(e)`。但 Windows 上它进入系统 `WM_NCLBUTTONDOWN` 模态移动循环，鼠标松开事件被系统消费，且函数返回时 `Position` 可能尚未变化 —— 旧版把 `FinishDrag()` 紧跟其后会被 `Position == _pressPosition` 直接短路，导致拖完既不钳制也不落盘（真机验证抓到：跟手成功但 `saves=0`）。
- 改为监听 `PositionChanged` + 220ms 去抖：位置稳定后统一 `ClampToScreen()` → 写回 `CapsuleX/Y`。展开/收起动画期间延后结算；钳制自身改动 `Position` 时用 `_applyingClamp` 抑制递归；`PointerReleased` 能收到时补一次即时钳制作兜底。
- 按钮 / 关闭叉 / 输入类子控件不启动拖动，避免一点按钮就把窗口拖走。
- 拖动结束后 300ms 内抑制点击，避免拖完误弹历史面板。
- 不抢焦点红线不变：`ShowActivated=false`，全程不调用 `Activate()`；上课/考试期间确认请求仍只入队。

## 3. 拖拽后位置记忆

- 拖拽结束先钳制回工作区，再把 X/Y 写回 `Settings.json` 的 `CapsuleX` / `CapsuleY`；下次启动在 `Opened` 里读取并再次钳制。
- 设置页「预览悬浮胶囊」的拖动同样落盘（旧版预览只改内存，不写文件）。
- `-1` 仍表示「从未拖动过」；多屏左侧副屏的负坐标 X 作为合法值保留，不被当成无效值丢掉。

## 验证

- 单元测试：新增 14 项坐标用例（1x / 1.5x 缩放、展开态、旧配置越界、多屏负坐标、窗口大于工作区、异常缩放、哨兵转换），全套 **307 条断言通过**（上版 293 + 14）。
- 真机拖拽验证：独立 Avalonia harness 直接链接本次发版源码，用 Win32 真实鼠标消息做 4 次不同方向拖拽 + 1 次越界拖拽 + 展开态 + 重启读坐标，共 **19 项断言全绿**（1.5x 缩放 / 1920×1128 工作区）。四次位移精确落在 (-220,-140)、(180,110)、(-130,190)、(95,-165)，每次都触发坐标回调并落盘；越界拖拽被钳制回 (1827,1035)；重启后读取到 (1827,1035) 与保存值完全一致。
- 构建：0 warning / 0 error。
- `.cipx` 164,368 B，SHA256 `758860be…`；DLL SHA256 `7825885b…`（构建产物 / 包内 / 已部署三处一致）。
- 宿主重启日志确认加载 `qq.classsync,2.2.1.0`，无 XAML / 绑定异常。

## 升级

下载 `QqClassSync.cipx` 覆盖安装，重启 ClassIsland 一次。配置与调课日志（`TempPatches.json`）保持不变；已有 `CapsuleX/Y` 会在首次打开时按当前屏幕自动钳制。
