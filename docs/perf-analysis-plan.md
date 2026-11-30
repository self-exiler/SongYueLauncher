# ComfyUiRocmLauncher 性能采集方案（Visual Studio 性能探查器）

> 目的：不改代码，用 VS 内置工具在真实使用场景下采集数据；采集完成后把数据交回，由我结合源码做归因分析。
> 适用项目：`ComfyUiRocmLauncher.sln`（GUI / Core / AiDiagnostics），WinUI 3 unpackaged，net10.0-windows10.0.26100.0。

---

## 1. 目标与边界

**要回答的问题**

1. 冷启动到底慢在哪一段（配置加载 / XAML 构造 / 可视化树遍历 / 托盘注册 / HomePage 硬件检测）。
2. ComfyUI 高频输出日志时，UI 线程是否被逐行渲染拖住，分配压力有多大。
3. 长时间运行是否有内存持续增长（泄漏）或周期性 CPU 尖峰（定时器轮询）。
4. AI 诊断的等待时间里，多少是网络、多少是本地 JSON/SSE 解析与界面重建。

**不在范围内**：ComfyUI 本体（Python/PyTorch/ROCm）的推理性能——那需要 rocprofv3 / PyTorch Profiler，本方案只观测启动器 GUI 进程。

**关键前提**：语言模式必须分开采集。`Localizer.T()` 在中文模式直接返回原文（`Core/Localization/Localizer.cs:107`），`UiLocalizer.Attach` 也立即返回（`GUI/Helpers/UiLocalizer.cs:51`）；英文模式才会做全树反射遍历、正则模板匹配和短语替换。只采中文会完全看不到 i18n 的开销。

---

## 2. 前置准备

### 2.1 构建配置

用 **Release | x64** 构建，不要用 Debug 做性能数据——Debug 下 JIT 不优化，会放大启动耗时、掩盖真实热点。确认输出目录里有 `.pdb` 符号文件（默认会生成，符号缺失会导致调用栈只有地址没有方法名）。

```bash
dotnet build "C:/Users/dioha/OneDrive/project/ComfyuiLauncher/src/ComfyUiRocmLauncher.GUI/ComfyUiRocmLauncher.GUI.csproj" -c Release
```

### 2.2 采集目录

在仓库下建立（已有则清空重来）：

```
perf-capture\2026-11-22\
  A-cold-start\
  B-idle-long\
  C-log-storm\
  D-ai-stream\
  E-english-mode\
  notes.md
```

### 2.3 VS 版本与工具可用性

VS 2022 17.x / VS 2026 均可，菜单： **分析 → 性能探查器**（快捷键 `Alt+F2`）。

对 unpackaged WinUI 3 的已知限制，先说明避免白费功夫：

| 工具 | 对本项目 | 说明 |
|---|---|---|
| CPU 使用率 (CPU Usage) | 可用，主力 | 采样调用栈，无侵入，适合长时间 |
| .NET 对象分配跟踪 (.NET Object Allocation Tracking) | 可用，主力 | 看分配速率和类型，开销偏高，只做短时采样 |
| .NET 计数器 (.NET Counters) | 可用，长时首选 | GC / 分配速率 / 线程池 / 异常计数，开销极低 |
| 应用程序时间线 (Application Timeline) | 部分可用 | 能看 UI 线程阻塞与用户输入响应；WinUI 3 的 XAML 专属事件可能缺失 |
| XAML UI 响应能力 (XAML UI Responsiveness) | **大概率不可用** | 传统上只支持 UWP，unpackaged WinUI 3 不要依赖它；改用时间线 + 分配跟踪间接判断 |

如果某个工具在目标选择页里灰掉或附加失败，跳过它，用同场景的其他工具组合即可，不影响整体结论。

---

## 3. 采样点速查（对应真实代码）

采集时对照这张表看调用栈和方法名，报告里的热点才有意义。

| 关注环节 | 文件与位置 | 已知风险点 |
|---|---|---|
| 启动总入口 | `GUI/App.xaml.cs:21` `OnLaunched` | 全部同步：`new AppServices()` → `Localizer.Initialize` → `new MainWindow()` → `Activate()` |
| 配置加载 | `GUI/Services/AppServices.cs:17` 构造函数 | `ConfigService.Load()` 同步读磁盘；400ms 防抖保存定时器 |
| 主窗口构造 | `GUI/MainWindow.xaml.cs:21` 构造函数 | `RestoreWindowState`、`NavigateToTag`、`InitTray` 全部同步；第 73 行 `UiLocalizer.Attach` |
| 首页加载 | `GUI/Views/HomePage.xaml.cs:26` `OnLoaded` | 同步跑 `ToolLocator.FindUv()` 扫 PATH、`GpuInfoService.GetAmdGpuName()`、`DetectArch()`、多次 `Directory.Exists` |
| i18n 翻译 | `Core/Localization/Localizer.cs:105` `T()` | 英文模式逐条正则模板 `Regex.Match`（113–124） |
| i18n 树遍历 | `GUI/Helpers/UiLocalizer.cs:49/86/109` | 启动时同步全树遍历；`LayoutUpdated` 80ms 防抖 + 1s 定时复查；反射读写 15 类属性 |
| 日志入口 | `Core/Services/ProcessService.cs:30` | stdout/stderr 逐行回调，线程池线程 |
| 日志落地 | `Core/Services/LogService.cs:72` `Append()` | 5000 行环形缓冲 + `StreamWriter` 同步写盘（AutoFlush=false） |
| 日志上屏 | `GUI/Views/OutputDrawer.xaml.cs:190` `OnLineAppended` | **每行一次** `DispatcherQueue.TryEnqueue` + `ScrollToEnd()`，无批量合并 |
| ANSI 渲染 | `GUI/Helpers/BoundedAnsiConsole.cs:27` `AppendLine` | 每行 `AnsiParser.Parse`（List/StringBuilder）+ 每片段 `new Run` + `new LineBreak`；3000 行后 `Inlines.RemoveAt(0)` 搬移 |
| AI 门面 | `Core/Ai/ComfyUiAiService.cs:59` `AskAsync` | 组装 prompt + `UseTools=true` |
| AI HTTP/SSE | `AiDiagnostics/AiDiagnosticsClient.cs:241` `PostChatAsync` | `SendAsync(ResponseHeadersRead)` 在 258；SSE 逐行 `ReadLineAsync` 在 279 |
| AI 工具循环 | `AiDiagnostics/AiDiagnosticsClient.cs:130` | `while (round < maxRounds)`，每轮 `messages.DeepClone()`（206） |
| AI 流式上屏 | `GUI/Views/AiAnalysisDialog.xaml.cs:218` `OnDelta` | **每 chunk 一次** Enqueue + `_answerChunks.ToString()` 全量重建（225） |

> 现状：生产代码里没有任何 Stopwatch / EventSource / ActivitySource / ILogger 打点，只有 `LogService` 一条文本日志管线。所以首字节时间这类指标只能靠时间线对照或临时打点（见附录）。

---

## 4. 采集计划矩阵

| 场景 | 工具组合 | 时长 | 你要做的操作 | 主要看什么 |
|---|---|---|---|---|
| A 冷启动 | CPU 使用率 + 应用程序时间线 | 每次 20–30 秒，**重复 3 次** | 启动采集 → 启动应用 → 等主窗口和首页完全加载 → 再等 5 秒 → 停止 | `OnLaunched`、`MainWindow()`、`HomePage.OnLoaded` 各段耗时；启动期间 CPU 热点 |
| B 稳态空闲 | .NET 计数器 + CPU 使用率 | **20–30 分钟**（这是"运行一段时间"的主力） | 启动应用后正常开着，期间正常切页面、看日志；中途不要关 VS | 内存/工作集是否单调上涨、GC 频率、分配速率、是否有周期性 CPU 尖峰（1s 本地化轮询） |
| C 高日志压力 | CPU 使用率 + .NET 对象分配跟踪 | 2–3 分钟 | 启动 ComfyUI 让它输出大量日志 → 打开右侧输出抽屉 → 滚动查看 → 停止 | `BoundedAnsiConsole.AppendLine`、`AnsiParser.Parse`、`Run` 分配量、UI 线程阻塞 |
| D AI 诊断流式 | CPU 使用率 + .NET 计数器 + 应用程序时间线 | 每轮 1–2 分钟，做 2 轮 | 触发 AI 分析 → 发送一个需要联网查证的问题 → 等回答完整输出 → 停止 | 请求发出到首个 delta 的间隔、每 chunk 的 `ToString()` 重建成本、SSE 解析分配 |
| E 英文模式对照 | CPU 使用率 + .NET 对象分配跟踪 | 20–30 秒启动 + 2 分钟日志 | 把 `AppConfig.Language` 设为 `en-US` → 重做场景 A 和 C | `UiLocalizer.Walk/Apply` 反射开销、`Localizer.T` 正则循环、同样的日志下比中文模式多多少 |

**建议执行顺序**：A → B → C → D → E。B 最耗时，可以放在你正常用电脑的时候挂着；A/C/D/E 需要你盯着操作，分开做避免互相干扰。

> 注意：场景 C/D 时 ComfyUI 本体也在跑，分析器开销（尤其对象分配跟踪）会叠加到整机。如果那段时间你在出图，把 Allocation 工具换成只开 .NET 计数器，避免影响推理。

---

## 5. 详细操作步骤

### 5.1 通用流程

1. VS 打开 `ComfyUiRocmLauncher.sln`，确认配置为 **Release | x64**。
2. `Alt+F2` 打开性能探查器。
3. 左侧"目标"选 **启动项目**（默认就是 `ComfyUiRocmLauncher.GUI`）。冷启动必须用"启动"，不能用"附加到进程"。
4. 右侧"可用工具"勾选该场景的工具组合。点工具旁的齿轮可看采样设置，**保持默认即可**。
5. 点"开始" → 应用启动 → 按场景操作 → 点"停止收集"。
6. 等 VS 生成报告（几十秒到几分钟，长时间采集更久）。
7. 报告页点 **"保存"**（软盘图标或 文件 → 另存为），存到对应子目录，文件名按 `A-cold-start-1.diagsession` 这样编号。

### 5.2 各场景的操作要点

**A 冷启动**
- 每次采集前先结束残留的 GUI 进程，确保是全新启动。
- 启动后不要点任何东西，等首页 GPU 名称、版本信息都显示出来，再等 5 秒停止。
- 做 3 次，分别存成 `A-cold-start-1/2/3.diagsession`。第一次通常受文件缓存影响偏慢，三次对比才有意义。

**B 稳态空闲**
- 只勾 .NET 计数器（+ 可选 CPU 使用率）。这两个开销最低，适合长时。
- 启动后按你的习惯正常使用：切页面、启动/停止 ComfyUI、看日志都行。
- **在 notes.md 里记下关键时间点**：例如"第 8 分钟启动了一次 ComfyUI"、"第 15 分钟打开输出抽屉"。没有这些标记，我拿到 30 分钟数据也无法把尖峰对应到操作。
- 中途 VC/VS 崩溃或应用重启就停止本轮，记录中断原因，不要硬凑时长。

**C 高日志压力**
- 先让 ComfyUI 处于输出大量日志的状态（模型加载、生成过程），再开始采集。
- 打开输出抽屉，让日志持续滚动约 1 分钟；再关掉抽屉继续 1 分钟。这两个状态对比能区分"渲染成本"和"后台收集成本"。
- 如果 UI 明显卡顿，记下大概什么时候卡的。

**D AI 诊断流式**
- 开始前确认 API Key 有效、模型下拉有值，避免采集到的是报错重试。
- 问一个会触发联网查证的问题（工具调用循环会产生多轮请求，最能暴露问题）。
- 回答完整输出后再停。记录"点发送"和"第一个字出现"的墙钟时间——这是首字节时间的粗略但可靠的参考。
- 做 2 轮，避免单次网络抖动误导结论。

**E 英文模式对照**
- 改 `%APPDATA%\ComfyUI ROCm Launcher\config.json` 里的 `Language` 为 `en-US`，重启应用生效。采完记得改回来。
- 重做 A 和 C 的操作。重点不是绝对数值，而是同一台机器、同一场景下的**相对差值**。

---

## 6. 数据整理与交付

采完后，把整个 `perf-capture\2026-11-22\` 目录打包发我（zip 即可）。里面应包含：

- 各场景的 `.diagsession` 文件（VS 报告，我这边用 VS 打开分析）
- `notes.md`（时间点标记 + 环境信息 + 异常说明）
- 应用自身的日志副本：`%APPDATA%\ComfyUI ROCm Launcher\logs\comfyui_*.log` 里对应采集时段的那些文件，拷进目录即可

`notes.md` 用这个模板：

```markdown
# 采集记录 2026-11-22

## 环境
- VS 版本：
- OS 版本：
- 构建配置：Release x64
- 语言模式：中文（A-D）/ 英文（E）
- 机器 CPU / GPU：

## 时间点
| 场景 | 开始时间 | 结束时间 | 期间做的操作 | 备注 |
|---|---|---|---|---|
| A-1 | 09:05:10 | 09:05:40 | 冷启动，未操作 | |
| B | 09:10 | 09:40 | 第 8 分钟启动 ComfyUI；第 15 分钟开抽屉 | 第 20 分钟-mini dump |
| ... | | | | |

## 异常与主观感受
- （例如：第 X 分钟界面明显卡了一下 / 某次分析器附加失败 / 应用重启过）
```

**时间用 24 小时制，尽量精确到秒**——`.diagsession` 内部时间轴和 notes 对齐后，我才能把 CPU 尖峰定位到具体代码路径。

### 隐私与脱敏

- **不要导出或分享 API Key**（`config.json` 里的 `aiApi.apiKeyCipher`，虽然已用 DPAPI 加密仍是敏感信息）。`.diagsession` 可能包含命令行和环境变量，如发现里面有密钥字符串请先删掉那一轮数据。
- AI 回答正文和日志里可能含你的本地路径，不是敏感信息但会在报告里出现，可接受；若含私人内容可跳过该轮。
- 不需要拷贝整个 `%APPDATA%` 目录，只要 `logs\` 下对应时段的日志。

---

## 7. 拿到数据后我会做什么

1. 打开 `.diagsession`，按 notes 的时间点对齐，导出各热点路径的采样占比和调用栈。
2. 对 A/C/E 做同场景横向对比，列出可量化的差值（启动耗时、分配字节数、UI 线程阻塞时长）。
3. 结合源码给出分级结论：哪些是真实瓶颈、哪些是仪器噪声、哪些不值得优化。
4. 只对确认有收益的点提出改动方案，再走评审 → 实现流程；不会拿"看起来可疑"就动代码。

## 8. 附录：可选轻量打点（需你确认后才做）

VS 工具能覆盖大部分问题，但有两个指标它给不准：AI 首字节时间、SSE 每个 chunk 的到达间隔。如果你确实要量化这两个，我可以在 `AiDiagnosticsClient.PostChatAsync` 和 `AiAnalysisDialog.OnDelta` 加一组 `Stopwatch` 打点，输出到独立的性能日志（Debug 构建生效，Release 零开销）。这属于代码改动，需要你明确同意后我再动手——本方案主路径是零代码改动的纯工具采集。
