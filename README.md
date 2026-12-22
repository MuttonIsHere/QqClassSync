# QQ 调课同步（QqClassSync）

[![Release](https://img.shields.io/github/v/release/MuttonIsHere/QqClassSync?label=release)](https://github.com/MuttonIsHere/QqClassSync/releases)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11-0078D4)](https://github.com/MuttonIsHere/QqClassSync)
[![ClassIsland](https://img.shields.io/badge/ClassIsland-2.1.0.1-4B8BBE)](https://github.com/ClassIsland/ClassIsland)

监听 QQ 群聊 / 私聊里的「#调课」消息，自动给 ClassIsland 的**临时层课表**打补丁，并在大屏弹出提醒。

> 与「小橙看班」项目完全独立。本目录是独立新项目。

## 截图

设置页（监听 / 触发关键词 / 轮询间隔 / 行为开关）：

![设置页](docs/images/settings-page.png)

调课操作区（今日生效课表 + 一键撤销）：

![调课操作](docs/images/settings-page-actions.png)


## 目录结构

```
qq-sync/
├── ref/                     参考仓库（浅克隆）
│   ├── ClassIsland/         ClassIsland 主仓库（IPublicProfileService 源码依据）
│   ├── QQListener/          BSOD-MEMZ/QQListener（Python 版参考）
│   └── QQListener-alright/  alright-qwq/QQListener（本机已装插件的 C# 源码）
├── spike/
│   ├── QqNotifyProbe/       任务1：控制台通知探针（.NET 8）
│   └── legacy-csc/          早期无 SDK 时的 csc 探针（已归档，仅留作记录）
├── plugin/QqClassSync/      任务3：ClassIsland 插件
└── tools/FakeQqToast/       测试用假通知发送器
```

## 任务1：UserNotificationListener 探针

`spike/QqNotifyProbe` 是极简控制台程序：

```powershell
dotnet run --project qq-sync/spike/QqNotifyProbe -- 40
```

**结论（本机实测）**

| 问题 | 结论 |
|---|---|
| 能否拿到权限 | ✅ `AccessStatus = Allowed`（ClassIsland 宿主进程里也是 Allowed） |
| 能否读到 QQ Toast | ✅ 能，AppInfo 也可用（App 名 = `QQ`，AUMID = `QQ`） |
| 事件 `NotificationChanged` | ❌ 订阅抛 `COMException 0x80070490`，无包身份时事件不可用 |
| 可行方案 | **必须轮询** `GetNotificationsAsync(NotificationKinds.Toast)` |

**坑与规律**

1. `RequestAccessAsync` 必须在 UI 线程调用（STA + 消息泵；插件里走 Avalonia `Dispatcher.UIThread`）。
2. 权限按「可执行文件所在目录」记忆：在某个开发工作目录下运行曾被判 `Denied`，
   同一 exe 复制到 `%TEMP%`、桌面、ClassIsland 应用目录均 `Allowed`。插件部署在 ClassIsland 应用目录，不受影响。
3. QQ Toast 的文本结构：`text[0]` = 群名，`text[1]` = 「发送者：内容」。

## 任务2：IPublicProfileService 临时层课表

接口定义：`ClassIsland.Shared.IPC/Abstractions/Services/IPublicProfileService.cs`
插件里注入的是 `ClassIsland.Core.Abstractions.Services.IProfileService : IPublicProfileService`。

实现在 `ClassIsland/Services/ProfileService.cs`，关键语义：

- `CreateTempClassPlan(id, ...)`：**复制**源课表 → 标记 `IsOverlay = true`、`OverlaySourceId = id`、
  名字加「（临时层）」，挂到 `Profile.OrderedSchedules[今天]`，并把 `Profile.OverlayClassPlanId` 指向它。
  今天已有临时层时返回 `null`（不会重复创建）。
- `ClassPlan.Classes` 与时间表里 `TimeType == 0`（上课）的时间点一一对应 ⇒ **第 X 节 = `Classes[X-1]`**。
- 改课就是把 `Classes[i].SubjectId` 换成目标科目 GUID，并 `IsChangedClass = true`。
- `ClearTempClassPlan()` 清掉当天临时层；`SetupTempClassPlanGroup(key)` / `ClearTempClassPlanGroup()` 用于整组临时课表。
- 改完必须 `SaveProfile()`。

## 任务3：插件

```
plugin/QqClassSync/
├── Plugin.cs                          [PluginEntrance] 注册服务
├── Services/TiaokeParser.cs           解析「#调课 第X节 A改B」与「#撤销调课 [第X节]」
├── Services/QqToastScanner.cs         轮询通知中心 → 筛 QQ → 去重
├── Services/TempClassPlanPatcher.cs   打临时层课表补丁 / 整天撤销 / 单节撤销
├── Services/LessonUndoJournal.cs      调课改动日志（单节撤销的数据基础）
├── Services/TiaokeNotificationProvider.cs  提醒提供方 + 后台循环
├── Services/TiaokeSettings.cs         设置（Settings.json）
├── Views/TiaokeSettingsPage.axaml     设置页
└── manifest.yml
```

构建（含 `.cipx` 打包）：

```powershell
cd qq-sync/plugin/QqClassSync
dotnet build -c Release -p:CreateCipx=true -p:PowershellBinaryName=powershell
# 产物：bin/Release/net8.0-windows10.0.19041.0/QqClassSync.dll
#       cipx/QqClassSync.cipx（= 输出目录 zip + checksums.md MD5 清单）
```

> `.cipx` 由 `ClassIsland.PluginSdk` 的 `CreateCipx` target 生成，默认用 `pwsh`；本机只有 Windows PowerShell 5.1，
> 所以要传 `-p:PowershellBinaryName=powershell`。

部署（文件夹版）：

```powershell
Copy-Item .\bin\Release\net8.0-windows10.0.19041.0\* `
  "<ClassIsland 安装目录>\data\Plugins\QqClassSync\" -Force
```

设置文件：`<ClassIsland>\data\Config\Plugins\qq.classsync\Settings.json`

```json
{
  "Enabled": true,
  "Keyword": "#调课",
  "ScanIntervalSeconds": 1,
  "AutoApply": true,
  "NotifyOnParseFailure": true,
  "AllowedAppNames": ["QQ", "腾讯QQ", "TIM"],
  "AllowedAppIds": ["Tencent.QQNT", "com.tencent.qq", "com.tencent.tim", "QQ"]
}
```

- `AutoApply = false`：干跑模式，只提醒不改课表（方便先验证解析）。
- `AllowedAppNames` / `AllowedAppIds`：通知来源白名单，联调时可加入测试应用。
- **群聊 / 私聊 / 系统消息都能收**：插件只判断「是不是 QQ 的 Toast」和「文本里有没有关键词」，不区分聊天类型。

## 🔐 AI 解析配置与密钥安全（v1.2.0 起；v1.7.0 内置服务商预设）

设置页新增「AI 模糊解析（实验性）」区块：

![AI 配置](docs/images/settings-page-ai.png)

| 配置项 | 默认 | 说明 |
|---|---|---|
| 启用 AI 解析 | **关** | 关着就完全走正则，不碰网络 |
| AI 结果总是先确认 | **关**（v2.2.3 起） | 关：高置信度且无歧义直接执行；开：AI 结果一律先确认 |
| API Key | **空** | 只存本机 `Settings.json`；留空自动回退正则 |
| API Base URL | **空** | 服务商根路径；**留空就保持为空，不会自动填 DeepSeek** |
| 模型名称 (Model) | **空** | 服务商文档里的模型 ID，如 `glm-4`、`deepseek-chat`；留空则停用 AI |

**兼容任意 OpenAI 接口格式的厂商**（填根路径，不要带 `/chat/completions`）：

| 厂商 | API Base URL | 模型示例 |
|---|---|---|
| DeepSeek | `https://api.deepseek.com/v1` | `deepseek-chat` |
| 智谱 GLM | `https://open.bigmodel.cn/api/paas/v4` | `glm-4` |
| 豆包（火山方舟） | `https://ark.cn-beijing.volces.com/api/v3` | 控制台的接入点 ID（`ep-…`） |
| Kimi | `https://api.moonshot.cn/v1` | `moonshot-v1-8k` |
| 通义千问 | `https://dashscope.aliyuncs.com/compatible-mode/v1` | `qwen-plus` |

**内置服务商预设**

设置页 AI 区域顶部有「服务商预设」下拉，包含：

DeepSeek / 智谱 GLM / Kimi (Moonshot) / 通义千问 / 豆包（火山方舟）/ OpenAI / 硅基流动 SiliconFlow / OpenRouter / **自定义 (Custom)**

- 选中预设 → 自动填入 Base URL 与推荐模型
- 当前输入和预设不一致（且已填过内容）→ 弹窗确认「覆盖 / 保留当前」
- 选「自定义」→ 清空 Base URL 与模型名称，由用户自己填，不会自动补默认地址
- 模型名称输入框在任何预设下都可编辑，方便填特定版本 ID
- 豆包没有通用模型名：预设只填 Base URL，模型保留当前值，需填控制台的接入点 ID（`ep-…`）

**「留空不崩」是怎么保证的**

- AI 是否可用由 `AiParsePolicy.IsConfigured(开关, Key, BaseUrl, Model)` 四重判定，任一不满足即 `false`
- 解析路由：**先正则**（命中就结束，快、免费、离线）→ 未命中且 AI 可用才尝试 AI → AI 不可用/异常一律返回 `null` 并静默回退
- 接口地址或模型为空时，日志会写：`[AI] 跳过：接口未配置`（同一段未配置期只记一次，修好后自动复位）
- 启动日志可核对：`AI 解析：未启用 / 未填写 API Key / API Base URL 为空 / 模型名称为空 …`

**调用细节（v1.2.0 起真正联网）**

- `POST {BaseUrl}/chat/completions`，`model` 取设置页填写的模型名称，`temperature: 0`，强制 JSON 输出
- v1.6.0 起接口地址与模型名称不再写死：可接 DeepSeek / 智谱 GLM / 豆包 / Kimi / 通义千问等任意 OpenAI 兼容服务
- 如果 Base URL 直接粘了完整 `/chat/completions` 地址，也会识别，不会重复拼接
- **8 秒超时**；超时 / 网络错误 / HTTP 非 2xx / 返回格式不对 → 一律返回 `null`，静默回退正则
- **意图预筛**：只有像调课的消息（含「调课/换课/代课/不上/来上/换成…」）才会送进大模型，闲聊不消耗 token
- **AI 结果总是先确认**（默认关，v2.2.3 起）：关闭时，高置信度且无歧义的结果直接执行；低置信度（< 0.75）、模型自报歧义或节次出现多个候选时才弹确认/反问。打开后，AI 解析出结果一律先确认，在 QQ 里回 `#确认` 应用、`#放弃` 取消（10 分钟有效）
- **低置信度强制确认**（v1.5.0）：模型自评置信度 < 0.75 或自报歧义时，即使关掉「AI 结果总是先确认」也必须回 `#确认`
- **提示词带科目表**（v1.5.0）：只发送本校**科目名称/简称**（不含老师姓名），用于把「道法」「电脑」归一成本校真实科目名；这是随消息发往接口的唯一额外数据
- 日志红线：**不打印 QQ 消息原文、不打印模型返回原文、不打印 Key**，只允许
  「尝试调用 AI 解析 / AI 解析成功 / AI 调用失败（超时/网络错误/HTTP 错误/返回格式无法解析）」

**密钥安全**

- 真实配置在 `<ClassIsland>\data\Config\Plugins\qq.classsync\Settings.json`，**在 ClassIsland 的 data 目录里，本来就不在仓库内**
- `.gitignore` 额外兜底：`Settings.json`、`TempPatches.json`、`*.local.json` 一律不入库
- 仓库只放样例：[Settings.sample.json](Settings.sample.json)，Key 为占位符 `sk-xxxxxxxx`
- Key 不做环境变量（对老师门槛太高），只存本地文件
- 日志与设置页状态只显示脱敏值（`sk-12…abcd`）
- 开源项目「敢发代码」的原因：代码里没有 Key，Key 是使用者运行时自己填的数据；泄露只发生在误提交配置文件或硬编码时

## 🔗 与「小橙看班联动」打通（v1.3.0）

有的老师不在 QQ 群发指令，而是在**小橙看班**里发「全屏播报 / 班级通知」，内容写「下午第三节语文改数学」。

**架构：单一解析大脑 + 消息源适配器（双源输入）**

```
                    ┌──────────────────────────── QqClassSync（唯一大脑）────────────────────────────┐
                    │                                                                              │
QQ 群聊/私聊 ───────┤ UserNotificationListener（1s 轮询）──┐                                          │
  (Windows Toast)   │                                     ├─→ 解析管线：正则 →(未命中)→ AI → 临时层课表 │
                    │                                     │        ↓                              │
小橙看班通知 ───────┤ XiaoChengLink 读 Data.idb ──转发─────┘   大屏提醒（标注来源）                 │
  (全屏播报/班级通知)│   ↑ 即时触发 + 30s 兜底轮询              ↓                              │
                    │   └────────── QqClassSync.Bridge.TiaokeBridge.Submit(text, source) ──────────┘
                    └──────────────────────────────────────────────────────────────────────────────┘
```

- **两个来源、一套逻辑**：不管消息从 QQ 还是小橙看班来，最终都进同一个解析器 + 同一个临时层补丁，
  行为完全一致（含 `#撤销调课`、AI 模糊解析、发送前确认）。
- **桥接契约**：`QqClassSync.Bridge.TiaokeBridge.Submit(string text, string source)`，
  对方通过反射按类型名调用，**不编译期引用**，任一方升级都不会让另一方加载失败。
- **来源可追溯**：非 QQ 来源在提醒正文里带 `【来源：小橙看班】`。
- **兜底轮询**：小橙看班每 30 秒读一次 `Data.idb`（`tiaokeLinkPollSeconds`，0 = 关闭），
  避免「不弹窗的通知」被漏掉。
- **确认指令通用**：AI 待确认时，`#确认` / `#放弃` 发在 QQ、或发在小橙看班里都能生效。

对应版本：`qq.classsync 1.3.0.0` + `xiaocheng.link 2.0.2.0`。

## 🛡️ 稳定性与并发（v1.4.1）

| 风险 | 措施 |
|---|---|
| 两个输入源同时改课表 | `TempClassPlanPatcher` 内部 `lock` 串行；调用链本身也在「单轮询循环 + UI 线程」内串行 |
| AI 请求打爆 / 429 | 单实例 `SemaphoreSlim` 串行 + 最小间隔 **1.5 秒** + 429 后 **60 秒冷却**（冷却期直接回退正则） |
| 排查「消息在哪丢了」 | 所有调课日志统一前缀 **`[调课中枢]`**，两个插件共用该标签 |
| 跨插件契约漂移 | `TiaokeBridge.ContractVersion = "2"`，小橙看班连接时读取并打印，缺版本只警告仍转发 |

## 🕳️ 避坑指南（本项目踩过的坑都在这）

### 1. 通知对象必须在 UI 线程构建

`NotificationContent.CreateTwoIconsMask` 内部会 `new LucideIconSource`（Avalonia 对象），
在轮询线程构造会抛 `Call from invalid thread`，提醒直接发不出去。
**修法**：整个 `NotificationRequest` 都投递到 `Dispatcher.UIThread` 构建。

### 2. 「今天该用哪张课表」不能查 OrderedSchedules

`Profile.OrderedSchedules` 只存「某天临时指定用哪张课表」，正常日子是空的。
**修法**：`ILessonsService.GetClassPlanByDate(today, out var id)`，它按
「预定课表 → 临时课表 → 课表组/时间规则匹配」选出当天课表。

### 3. ⚠️ 修改课表也必须在 UI 线程（v1.2.0 排掉的雷）

`CreateTempClassPlan()` 会写 `Profile.OverlayClassPlanId`，而 ClassIsland 的课表网格
（`ScheduleDataGrid`）订阅了 `Profile` 的变化；在后台线程改课表会触发 UI 控件属性读取，
抛 `Call from invalid thread`，异常还会被上层 catch 吞掉 —— 表现为「大屏毫无反应」。

**修法**：把 `CreateTempClassPlan` / `Classes[i].SubjectId = ...` / `SaveProfile()` 整段放进
`Dispatcher.UIThread.InvokeAsync(...)` 执行；并且**执行失败必须弹提醒 + 写日志**，不能静默吞掉。

### 4. 关键词闸门会挡掉自然语言

老师发「今天第三节课不上了，让数学老师来上」时不包含 `#调课`，如果入口先按关键词过滤，
AI 永远看不到这条消息。
**修法**：AI 开启时用「意图预筛」（调课/换课/代课/串课/对调/不上/来上/换成…）作为第二入口；
同时 v2.2.3 起正则层内置兼容 换课/改课/串课/调换/对调/互换 等常见触发词，并识别不带关键词的
「第3节数学换体育」；不属于指令也像闲聊的消息保持静默，不刷屏提示格式错误。

## 已验证 / 待验证

已验证（真机 + 日志证据）：

- 插件被 ClassIsland 2.1.0.1 加载：`QQ 调课同步(qq.classsync,1.2.0.0)`
- 提醒提供方注册：`注册提醒提供方：b7f3c1a2-...（QQ 调课同步）`
- 后台启动 + 权限：`QQ 调课同步已启动（间隔 1s…）`、`通知监听权限：Allowed`
- 探针在真实 QQ 群消息上抓到 Toast（群名 + 发送者：内容）
- **真实私聊 `#调课 第3节 语文改数学` → 大屏弹「调课已同步」+ 课表即时变更**
- 设置页打开无绑定错误；「撤销今天的调课」按钮恢复原课表
- **v1.2.0 真机实测（老师自然语言）**：发「今天第三节课不上了，让数学老师来上」→
  秒弹「AI 调课（待确认）」→ 回 `#确认` → 课表第 3 节变为数学、课表名出现「（临时层）」

## 单节课精准撤销（v1.1.0）

`ClearTempClassPlan()` 只能整天清空，所以插件自己维护了一份**调课改动日志**
（`TempPatches.json`，与 `Settings.json` 同目录）：

```json
{
  "Records": [
    {
      "Date": "2026-11-12",
      "Lesson": 3,
      "OriginalSubjectId": "…",
      "OriginalSubjectName": "语文",
      "NewSubjectId": "…",
      "NewSubjectName": "数学",
      "CreatedAt": "2026-11-12T19:50:00"
    }
  ]
}
```

撤销逻辑：

1. 收到 `#撤销调课 第3节`（或设置页「撤销这一节」）
2. 从日志里取出该节**最近一条**记录（栈式：同一节改过两次就先撤最近一次）
3. 把该节 `SubjectId` 写回原科目，`IsChangedClass = false`，`SaveProfile()`
4. 其他节次的调课**保持不变**
5. 如果所有节次都已和源课表一致 → 顺手调用 `ClearTempClassPlan()`，避免课表名一直挂着「（临时层）」

> 日志里没有记录时（日志被清空/插件重装），会退回到「临时层的源课表」读取原科目，保证仍能撤销。

单元测试见 [tests/ParserTests/JournalTests.cs](tests/ParserTests/JournalTests.cs)（栈式撤销、持久化、过期清理等 8 条用例）。

## 🗣️ 老师操作卡（可以直接照着念）

### 三句话记住三个操作

| 想做什么 | 在 QQ 里发 | 例子 |
|---|---|---|
| 换一节课 | `#调课 第X节 原科目改新科目` | `#调课 第3节 语文改数学` |
| 换一节课（口语） | 触发词可用 换课/改课/串课/调课，也可省略 | `换课 第3节 数学换成体育`、`第3节数学换体育` |
| 一次换多节 | `#调课 第X节 …，第Y节 …` | `#调课 第3节 语文改数学，第5节 英语改物理` |
| 两节一起换 | `#调课 第X节和第Y节都换成科目` | `#调课 第1节和第2节都换成自习` |
| 两节对调 | `#调课 第X节和第Y节互换` | `#调课 第3节和第5节互换` |
| 只撤销某几节 | `#撤销调课 第X,Y节` | `#撤销调课 第3,5节` |
| 撤销今天全部调课 | `#撤销调课` | `#撤销调课` |

### 批量调课（v1.4.0）

- **一条消息最多 10 条**调课指令，用逗号 / 分号 / 顿号分隔都行
- **AI 自然语言也支持批量**：「今天下午第1节和第2节都换成自习，另外第4节音乐改美术」
- **只落盘一次**：多条指令在 UI 线程里一次性改完临时层，只调用一次 `SaveProfile()`，不会连续写文件
- **部分成功**：3 条里 1 条科目写错时，正确的先改，错误的在大屏提示
  （例：`已执行：第3节 语文→数学；失败：第5节找不到科目「物理」，已跳过`）
- **确认列表**：AI 解析出多条时会列成 `1. 第3节…；2. 第5节…`，回 `#确认` 应用全部

### 发出去之后会发生什么

- **1 秒内大屏弹提示**：
  - 换课成功 → 「调课已同步：第 3 节：语文 → 数学」
  - 单节撤销 → 「调课已撤销：第 3 节已恢复为 语文，其余调课保留」
  - 撤到没有调课了 → 「……今天已无调课，临时层已清除」
- **大屏课表立刻改变**；原课表不会被改动，第二天自动恢复

### 写法小贴士（这些都认得）

- 节次：阿拉伯数字 `3`、中文数字 `三` / `十二` 都行
- 「改」字：`改` / `改成` / `换成` / `改为` / `换为` 都行
- 群聊、私聊、给自己发都行（只要在 QQ 里）
- 关键词默认 `#调课`，可在设置页修改；`#撤销调课` 始终有效

### 常见问题（老师版）

- **发了没反应？** 检查三件事：① QQ 窗口别挡在大屏前面（前台时 QQ 不弹通知）；② 消息里要有 `#调课`；③ 科目名要能和课表对上（写全名最稳，「语」「道法」这类简称也认，但同时匹配到多科时会让你补充）
- **改错了？** 发 `#撤销调课 第X节` 恢复那一节
- **只记得改过课、不记得第几节？** 发 `#撤销调课` 撤销今天全部
- **撤销后还想再改？** 直接再发一次 `#调课 ...`，会重新建临时层

### 设置页对照（给管理员）

- **自动应用调课** 关掉 = 干跑模式：只弹提示、不改课表，适合先培训老师
- **撤销单节课**：填节次点按钮，等同发 `#撤销调课 第X节`
- **撤销今天的调课**：等同发 `#撤销调课`
- **今天生效的课表**：实时显示当前课表名与调课处数，方便核对

## 🧠 模糊识别与兜底（v1.5.0）

老师不会照着说明书发消息。这一版把「说得不标准」的情况拆成两层处理：**AI 负责理解人话，程序负责落到真实科目和节次**，任何一层不确定都不猜。

### 能认的说法

| 类型 | 例子 | 处理方式 |
|---|---|---|
| 简称 | `语`、`数`、`道法`、`电脑` | 先比科目名，再比「科目简称」，再查内置同义表 |
| 同义/口语 | `英文`、`思政`、`劳技`、`自修` | 同义表映射到课表里的正式名称 |
| 老师姓名 | `王老师`、`李华` | 按科目的「任课老师」字段反查；多个老师同姓时判歧义 |
| 错别字/形近字 | `语交`、`数雪` | 编辑距离 ≤1 归一到最接近的科目（仅唯一命中才用） |
| 时段 | `下午第2节`、`上午第一节` | 按当天时间表把「下午第2节」换算成全天节次（如第 6 节） |
| 模糊句 | 「今天第三节不上了，让数学老师来上」 | 交给 AI 解析成结构化指令，再走上面的确定性匹配 |

### 匹配优先级（从高到低，命中即停）

1. 科目名完全相同（忽略全半角、空格、「课」后缀）
2. 科目简称完全相同
3. 内置同义说法（道法/电脑/英文…）
4. 任课老师姓名（全名、姓氏+老师、单姓）
5. 包含关系（「语文阅读」→「语文」）
6. 编辑距离（错别字容忍）

### 不确定时的兜底（重点）

| 情况 | 行为 |
|---|---|
| 一个说法匹配到多个科目（如「语」同时是「语文」「语文阅读」的简称） | **不执行、不猜**，大屏提示候选科目，请老师写全名重发 |
| 找不到科目 | 不执行，提示可用科目列表 |
| 同一节被改成多个科目 | **整条消息都不执行**，提示冲突节次，避免只改一半 |
| 同一节既调课又互换 / 互换交叉 | 整条消息不执行，提示原因 |
| 节次越界 | 该条失败，其余条目继续（部分成功） |
| 原文写的原科目和课表实际不符 | 照常执行（换课意图明确），但结果里注明「你说的是语文，实际是英语」 |
| 只有时段、换算不出来 | 该条失败，提示「下午只有 N 节」或「当天没有时间表」 |
| AI 置信度 < 0.75 或模型自报歧义 | 即使关了「发送前确认」，也必须回 `#确认` 才执行 |
| 只要求换地点（操场/实验室/机房） | 明确拒绝：课表模型没有地点字段，只能改科目 |

> 设计原则：**宁可让老师补一句，也不要把课改错**。所有「多候选」「冲突」「换算失败」都不会默默取第一个。

## 🧭 模糊时间 + 本地课表联查（v1.8.0）

老师经常不说第几节：「体育老师下午有事上不了了，体育课改成英语」。这一版让 AI 只负责提取线索，节次由本地课表反查。

### AI 提取什么

- `TargetTime`：下午 / 上午 / 中午 / 晚上（没有具体节次也保留）
- `OriginalSubject` / `OriginalTeacher`：体育 / 体育老师
- `Lesson` 允许为 0：不猜节次

### 本地怎么定位

1. 用 `OriginalSubject` 找当天该科目的所有课；没有就用 `OriginalTeacher` 反推科目（「王老师」→ 他教的语文）
2. 有 `TargetTime` 就按时段过滤（下午 = 13:00–18:00；中午 = 12:00–13:00）
3. 唯一命中 → 直接执行
4. 多个候选 → 反问，不猜
5. 没提时间、但当天该科目只有一节 → 直接执行

### 反问示例

```text
检测到调课意图，请问您是指今天的第几节体育课？
请回复：#确认 3（上午第3节）或 #确认 6（下午第6节）
```

老师回 `#确认 6` 即锁定下午第 6 节；只回 `#确认` 会把候选再列一次，回 `#放弃` 取消。

### 纯文本兜底

`#调课 体育课改英语`、`#调课 下午体育改英语` 不需要 AI 也能先提取科目/时段，再走同一套课表反查。

> 日期由下面的「跨天调课」统一处理；没写日期就按今天。

## 🧱 课表前置行偏移（Pre-class shift，v1.8.0）

有些班级的课表第 1 行不是第一节，而是点名/早读这类占位行，真正的第 1 节排在第 2 行。

- **默认关闭**。关闭时所有换算都是恒等映射，行为和旧版本完全一致。
- 打开后：老师说「第 1 节」→ 改课表第 2 行；「第 1 节和第 2 节互换」→ 第 2、3 行互换；撤销也按同一套映射。
- **前置行名称**由管理员自己填（各校叫法不同）。填了以后，指令里点名这一行（如「早读改数学」）会直接改第 1 行，不参与节次换算。
- 名称只存在本机 `Settings.json`，不上传、不进仓库；填空白就只做节次偏移。

| 配置 | 默认 | 说明 |
|---|---|---|
| 启用前置课程偏移 | **关** | 打开后第 1 行视为占位行 |
| 前置行名称 | **空** | 填课表里这一行的叫法；留空仅做节次偏移 |

> 只支持跳过 1 行：足以覆盖最常见的「占位行 + 正课」结构，不放开多行以免误伤。

## 🖱️ 多候选时的大屏人工介入（v1.8.0）

同一科目一天有多节、又没有时间线索时，光靠文字反问老师可能懒得回。这时可以交给大屏：

1. 插件不再只在群里反问，而是在 ClassIsland 大屏弹出一个置顶选择框；
2. 每个候选是一个大按钮，例如 `[上午第1节 英语]`、`[上午第2节 英语]`；
3. 屏幕前的同学/管理员点一下，立刻改课表；
4. 10 分钟无人点击自动作废，窗口上带倒计时；
5. 群里的 `#确认 N` 仍然有效，两条路谁先响应谁生效。

开关在设置页「多候选时大屏选择」，默认开启；关闭后回退到原来的 QQ 文字反问。

> 为什么用独立置顶窗口：宿主提醒的正文区域属于主窗口，鼠标能否命中取决于主窗口当前模式（全屏/隐藏/鼠标穿透）。独立窗口只做这一件事，点击行为确定。

## 🛟 识别不了 → 弹按钮让老师手动介入（v2.2.5）

正则没命中、AI 失败/未配置、或命中触发词却解析不出来时，**不再静默吞掉、也不再只弹一条没按钮的提示**：

1. 弹出一个置顶的「没看懂这条通知，请手动处理」窗口，显示来源与通知原文。
2. **第 1 步**：列出今天课表的每个节次（`下午第3节 数学`）——点一下要改哪一节。
3. **第 2 步**：列出今天科目表——点一下改成什么科目，立即写入今天临时层课表（走与自动调课相同的校验与撤销日志）。
4. 支持 `← 返回重选节次` 与 `忽略这条通知（不改课表）`；10 分钟无人操作自动关闭，窗口带倒计时。

**什么时候弹（`ManualFixPolicy`）**：

| 来源 | 条件 | 弹不弹 |
|---|---|---|
| 小橙看班等外部正式通知 | 带调课线索（`第3节` 这类节次写法，或 换 / 改 / 调 / 请假 / 有事 / 停课 / 暂停 / 教研 / 开会 … 线索词）但识别不了 | 弹 |
| QQ | 已命中触发词 / 像调课意图（`#调课`、`换课`、`改成`…）但解析失败 | 弹 |
| QQ | 普通闲聊（没命中触发词） | 不弹 |
| 小橙看班 | 作业、家长通知、考试安排等不含调课线索 | 不弹 |

- **防打扰**：上课 / 考试期间先排队，结束后再弹；同一文本被重复转发只处理一次（不重复弹窗）。
- **排障**：日志写 `自动识别失败（原因），已安排手动介入` / `手动介入窗口已弹出` / `手动介入：第 N 节 A→B`；被忽略或超时写 `手动介入已忽略或超时，未改课表`。

## 📅 跨天调课（v2.1.0）

老师可以直接说「明天第 3 节语文改数学」「下周一体育课改英语」「12 月 5 日第 2 节换英语」。

- **识别**：今天 / 明天 / 后天 / 大后天 / 周X / 下周X / 这周X / 12月5日；AI 只负责摘日期说法，换算由本地完成。
- **范围**：今天起 **14 天内**。过去的日期、超过 14 天的日期都会被明确拒绝，不猜。
- **落点**：给目标日期单独建临时层（`CreateTempClassPlan(..., enableDateTime: 日期)`），只影响那一天；今天的课表不动。
- **撤销隔离**：`#撤销调课 明天第3节` 只回滚明天的补丁；`#撤销调课 后天` 撤销后天整天。改动日志按日期存，不会让今天背锅。
- **没有课表**：目标日期没有生效课表时提示「目标日期暂无课表，无法调课」，不建空临时层。
- **恢复原状**：撤销某天的调课后，如果那天原本有预定课表，会把它放回去。

> 跨天依赖 ClassIsland 的「预定课表」机制（`OrderedSchedules[日期]`）。实测该机制不会清理未来日期，只有过期（< 今天）才会清理。

## 🫧 悬浮胶囊与防打扰（v2.1.0）

需要确认的调课不再用全屏弹窗，而是一个桌面小胶囊：

- **闲置态**：半透明小圆点，置顶、无边框、不抢焦点（`ShowActivated=false`，从不 `Activate()`）。
- **待确认态**：平滑展开成小卡片（带轻微回弹），显示 `发送人 · 时间`、调课内容、候选按钮或「确认 / 忽略」。
- **拖动**：按住卡片任意空白处拖动，松手记住坐标（存在 `Settings.json` 的 `CapsuleX/CapsuleY`）。
- **自动作废**：5 分钟无人处理自动收起并取消。
- **上课/考试静默**：上课中或小橙看班考试中，先存入队列不弹；下课后自动按顺序弹出，多条时提示「还有 N 条待确认」。
- **紧急插队**：消息含「马上 / 立刻 / 立即 / 紧急 / 急事 / 赶紧」等词时无视静默，立即弹出。
- **考试状态**：按类型名反射读取小橙看班的 `ExamModeState.IsActive`，两插件仍不互相引用 DLL；读不到就按「未考试」处理。

> 不想用胶囊：设置页关掉「确认方式」，回退到原来的大屏选择框（`ScreenPickEnabled`）或 QQ 文字反问。

### 调课日记本（v2.2.0）

点一下闲置的小圆点，会在旁边弹出一张 300px 宽的历史卡片，列出最近 5 条调课：

```text
[今天 14:30] 来源: QQ群
张老师: 体育老师下午有事上不了了...   [复制]
执行: 第6节体育改英语（已生效）
```

- 每条记录都带 `SourcePlatform`（来源平台）、`RawMessage`（老师原话）、`Sender`（发送人）。
- 「复制」按钮通过 Avalonia 剪贴板复制原话，方便核对或转发。
- 历史存在 `TempPatches.json`，**最多 50 条**、保留 7 天，超出丢最旧的。
- 上课/考试期间点开胶囊只显示历史，不会因此触发确认或改课表。
- 胶囊关闭时没有入口，历史仍可在 `TempPatches.json` 里查看。

## 已知限制

- `NotificationChanged` 事件需要包身份，插件采用 1 秒轮询；轮询有 512 条去重窗口。
- 权限绑定宿主进程：若 ClassIsland 侧被拒，`Allowed` 会失败并弹一次提示。
- 单节课撤销依赖改动日志：日志文件被删后只能退回到「源课表」整体还原该节。
- 地点无法修改：ClassIsland 的课表模型只有「科目」，没有教室/场地字段。
- 「上午/下午」按 12:00 / 13:00 / 18:00 划分；如果学校在这个边界上也排了课，建议老师直接写全天节次。

