# 代码走查报告（2026-11-22）

## 结论与范围

本轮已完成静态走查、针对性修复和回归验证。重点是防止用户数据丢失、修正任务取消与进程生命周期、限制不可信网络响应，并减少重复实现；没有引入新的框架或大规模重写分层。

- 范围：`src/ComfyUiRocmLauncher.Core/`、`src/AiDiagnostics/`、主要 WinUI 页面及 GUI 服务、对应测试项目。
- 最终 Debug 解决方案构建成功，**0 警告、0 错误**。
- 最终完整测试：Core **358** 项、AiDiagnostics **122** 项，合计 **480** 项，**0 失败、0 跳过**。
- 原有本地化、性能分析及工具相关工作区内容保留；本轮没有提交、推送或回退用户改动。

这些结果证明已覆盖的回归场景通过，不代表真实 GPU、桌面交互及外部网络的所有场景都已验证。

## 主要修复

### 1. 数据与文件安全（高优先级）

- **配置读取失败后不能覆盖旧配置**：`src/ComfyUiRocmLauncher.Core/Services/ConfigService.cs` 区分文件缺失、JSON 损坏和 IO/权限失败。损坏文件使用不覆盖的唯一备份；读取或备份失败时阻止默认配置保存，重新成功加载后才恢复保存。写入使用专属临时文件并在 `finally` 清理。
- **仓库与插件克隆不再污染或预删用户目录**：`src/ComfyUiRocmLauncher.Core/Services/RepoService.cs`、`src/ComfyUiRocmLauncher.Core/Services/PluginInstallService.cs` 先克隆到专属 staging，验证后再移入目标；失败或取消只清理本次暂存内容。覆盖更新保留已有 `_update_temp`，robocopy 排除用户数据、Git 元数据和轮子回滚快照，并拒绝负退出码作为成功。
- **插件复制移动不误删目标**：`src/ComfyUiRocmLauncher.Core/Services/PluginService.cs` 的跨卷后备路径先复制到目标卷的专属暂存目录，再通过不覆盖的目录移动提交。复制失败只清理暂存目录；删源失败保留完整目标副本并报告需人工检查。目标已被占用时保留源与目标，不合并、不覆盖。
- **链接与备份恢复保护**：`src/ComfyUiRocmLauncher.Core/Services/PathHelpers.cs` 删除链接本身，不递归进入链接目标、不修改文件链接目标的只读位。跨卷目录复制拒绝文件/目录链接；恢复拒绝链接容器和多载荷备份，不删除额外文件。单文件插件恢复保留 `.py` 与 `.disabled` 后缀，同名启用/禁用项均视为冲突。
- **轮子更新保留可回滚状态**：`src/ComfyUiRocmLauncher.Core/Services/WheelService.cs` 检查 freeze、快照写入、卸载及安装结果；freeze 或快照失败时不开始卸载，卸载失败时不继续安装。捕获只解析有容量上限的 stdout，stderr 警告不作为包数据。
- **Manager 与依赖临时文件只清理自身**：`src/ComfyUiRocmLauncher.Core/Services/ComfyManagerChannelService.cs` 不覆盖或删除已有 `.tmp`；`src/ComfyUiRocmLauncher.Core/Services/RequirementsFilter.cs` 使用唯一过滤文件，由调用方清理。过滤件位于原清单目录，保留相对 `-r` / `-c` 引用位置。

### 2. 启动、取消与进程生命周期（高优先级）

- **启动输入保持一致**：`src/ComfyUiRocmLauncher.Core/Services/LaunchService.cs` 在调用线程复制本次实际所需配置，包括路径、结构化参数深拷贝、额外参数、环境变量、镜像和日志保留设置。后台准备、spawn 与就绪探测不再读取界面正在编辑的集合。
- **取消不能伪装成就绪超时**：准备阶段和就绪等待共用取消令牌；停止等待启动任务收尾，防止用户看到停止完成后又 spawn。重复停止共享清理任务；状态与在途任务共同阻止重复启动，环境任务忙碌时不能启动。
- **退出后先收完输出再释放**：`src/ComfyUiRocmLauncher.Core/Services/ProcessService.cs` 等待进程退出及 stdout/stderr 收尾，随后触发上层退出通知。后台输出回调异常不逃逸到宿主线程；停止失败保留管理句柄/任务以供重试，界面允许在 Stopping 状态重试。
- **一次性命令有界且可取消**：`src/AiDiagnostics/Runtime/ProcessRunner.cs` 支持有界捕获与零捕获流式模式，预取消不 spawn，超时/取消强杀进程树，stdin 写入和管道初始化失败也回收已启动进程。返回结果在输出冲刷后构造，超限不返回伪成功。
- **关闭窗口等待真正清理**：`src/ComfyUiRocmLauncher.Core/Services/TaskRunner.cs` 提供 `CancelAndWaitAsync()`，等待组合任务的 `finally` 释放任务槽。`src/ComfyUiRocmLauncher.GUI/MainWindow.xaml.cs` 防止重复关闭，在确认后等待环境任务、启动流程和 Python 进程清理；失败时保持窗口打开。
- **短时请求和 UI 收尾**：`src/ComfyUiRocmLauncher.GUI/Services/AppServices.cs` 提供窗口生命周期令牌并释放 AI/日志资源；页面异步结果校验请求身份、当前路径或加载状态。`src/ComfyUiRocmLauncher.GUI/Views/OutputDrawer.xaml.cs` 的重复关闭共用完成源，销毁时停止动画并完成等待。

### 3. AI 与网络边界（高优先级）

- `src/AiDiagnostics/Tools/WebFetchTool.cs` 对模型生成的 URL 逐跳检查，拒绝内网、回环、链路本地等地址；DNS 返回任一非公网地址即拒绝。连接固定到已验证 IP，禁用代理与自动重定向，防止重定向绕过及 DNS 重绑定。响应字节数、重定向次数和文本长度有上限，UTF-8 分片/截断不破坏正常字符。
- `src/AiDiagnostics/AiDiagnosticsClient.cs` 的回答总超时涵盖全部工具轮次；关闭 API 自动重定向；限制模型列表、错误体和非流式响应缓冲。未允许联网工具、工具信息不完整或轮次耗尽时拒绝工具调用，不执行模型越权请求。
- `src/AiDiagnostics/Parsing/SseParser.cs` 对 JSON 形状、索引和类型作边界检查，限制帧、正文、工具数量、ID/名称及参数累计长度。`src/AiDiagnostics/Parsing/ModelListParser.cs` 与搜索结果解析跳过异常成员，避免合法 JSON 的错误类型导致崩溃。
- `src/ComfyUiRocmLauncher.GUI/Views/AiAnalysisDialog.xaml.cs` 隔离分析、模型列表及设置请求身份；先在回调线程累计正文，再合并 UI 渲染。取消、超时或失败保留已获得的正文，旧请求不覆盖新请求。设置窗口关闭时取消连接测试，客户端和临时连接测试资源可释放。
- AI BaseUrl 校验拒绝凭据、查询参数与片段；API 和搜索端点是用户明确配置的服务，公网限制针对模型生成的 webfetch URL，不把它当作所有用户配置服务的通用限制。

### 4. 配置、参数与界面边界（中优先级）

- `src/ComfyUiRocmLauncher.Core/Models/AppConfig.cs`、`src/ComfyUiRocmLauncher.Core/Models/StructuredArgs.cs`、`src/ComfyUiRocmLauncher.Core/Models/GpuTemplate.cs` 清理反序列化后的 null 集合/成员，恢复 Windows 环境变量键的大小写比较器；`CopyFrom(this)` 不再清空自身。保留原有 `Language` 字段。抽屉比例中的 NaN、Infinity、零和负数恢复默认值。
- `src/ComfyUiRocmLauncher.Core/Services/ArgsBuilder.cs` 修正 Windows 参数转义及空参数，预览/浏览器/就绪探测/目录解析考虑末尾额外参数的有效覆盖；支持 IPv6 浏览器地址，TLS 路径为空时不错误推导 HTTPS。
- `src/ComfyUiRocmLauncher.Core/Services/Ps1ScriptBuilder.cs` 将特殊环境变量名作为字符串传给 PowerShell 环境变量 API，避免 `}`、反引号或单引号改变脚本语法。环境变量界面拒绝包含 `=`、空字符和换行的名字。
- `src/ComfyUiRocmLauncher.Core/Services/ToolLocator.cs`、`src/ComfyUiRocmLauncher.Core/Services/ToolchainService.cs` 优先采用显式配置路径；无效手动路径不静默切换另一工具。版本查询限时，Git 查询只接受有效 hash，并集中禁用凭据交互。
- `src/ComfyUiRocmLauncher.Core/Services/LogService.cs` 修正容量和保留边界，不删除活动会话文件；磁盘不可写时退回内存日志，并发开启/关闭 writer 在同一锁下完成。`src/AiDiagnostics/Logs/LogErrorScanner.cs` 按 UTF-8 字节预算截断，优先保留异常末尾。
- 主页路径初始化与默认解释器联动不误触发保存；参数页同步开关和取值控件禁用态，互斥联动只提交一次，过滤分隔线正确，长路径使用受约束 Grid 布局。
- 插件页选择键保留完整路径和文件类型，仅去掉 `.disabled`；异步写操作在确认后重新校验状态，占用任务槽。跨卷移动在后台完成，取消只在安全步骤间生效，不在移动中途提前释放任务槽。
- 环境页检查命令退出码、更新包表与回滚按钮守卫；虚拟环境创建成功立即回填解释器，后续安装取消时仍保存该路径。外部终端进程句柄、WMI 集合及对象均释放。

## 精简与消除重复设计

1. 删除只有一个实现、没有实际替换需求的 `IToolExecutor`，以及执行器中重复构建的工具定义。
2. 文件/目录选择、错误提示和危险操作确认复用 `src/ComfyUiRocmLauncher.GUI/Helpers/UiHelpers.cs`，减少页面各自的异常处理和关闭守卫。
3. Git 非交互环境集中到 `ToolchainService.NonInteractiveGitEnvironment()`；参数引用、有效值解析、配置深拷贝和目录清理复用已有实现，不另建同类工具层。
4. TaskRunner 将信号量加独立状态改为单锁保护任务槽、取消源和完成通知；继续以现有 AppStateMachine 为状态来源，不增加另一套调度器。
5. 日志分组使用字典索引，避免重复线性查找；依赖指纹流式哈希；版本查询只保留有效 hash，流式命令不再无条件累计全部输出。移除失效的小包装函数和重复 XML 注释。

必要的取消、文件保全和安全预算增加了防护代码与回归测试，因此不以总代码行数下降作为精简是否成功的判断标准。

## 自动化验证

最终验证在 Windows 工作区、.NET 10、Debug 配置下执行：

| 检查 | 结果 |
| --- | --- |
| 完整解决方案构建（含 WinUI GUI） | 成功，0 警告、0 错误 |
| Core 完整测试 | 358 通过，0 失败、0 跳过 |
| AiDiagnostics 完整测试 | 122 通过，0 失败、0 跳过 |
| 合计 | 480 通过，0 失败、0 跳过 |
| `git diff --check` | 通过 |

复现命令（在仓库根目录逐条执行）：

```powershell
dotnet build ComfyUiRocmLauncher.sln -c Debug --no-restore --verbosity minimal
dotnet test test/ComfyUiRocmLauncher.Core.Test/ComfyUiRocmLauncher.Core.Test.csproj -c Debug --no-build --no-restore --verbosity minimal
dotnet test test/AiDiagnostics.Test/AiDiagnostics.Test.csproj -c Debug --no-build --no-restore --verbosity minimal
git -c core.safecrlf=false diff --check
```

重点回归文件：

- `test/ComfyUiRocmLauncher.Core.Test/ConfigBoundaryTests.cs`：null 配置、大小写键、备份/读取失败禁止覆盖、比例边界和自拷贝。
- `test/ComfyUiRocmLauncher.Core.Test/LaunchServiceTests.cs`：准备/就绪取消、重复停止、BusyEnv 守卫、实际生效端口，以及 Starting 回调修改原配置后的启动输入隔离。
- `test/ComfyUiRocmLauncher.Core.Test/UpdateBoundaryTests.cs`：快照和命令失败、stdout/stderr 分离、捕获预算、取消清理、显式工具路径和相对依赖引用。
- `test/ComfyUiRocmLauncher.Core.Test/PluginServiceTests.cs`：禁用单文件、恢复冲突、多载荷备份、复制移动目标冲突、成功提交及删源失败保留副本。
- `test/ComfyUiRocmLauncher.Core.Test/ComfyManagerChannelTests.cs`、`test/ComfyUiRocmLauncher.Core.Test/Ps1ScriptBuilderTests.cs`：已有临时文件保全和特殊环境变量名。
- `test/ComfyUiRocmLauncher.Core.Test/ProcessServiceTests.cs`、`test/ComfyUiRocmLauncher.Core.Test/LogServiceTests.cs`、`test/AiDiagnostics.Test/ProcessRunnerTests.cs`：进程输出/取消/回调异常，以及日志边界与并发资源管理。
- `test/AiDiagnostics.Test/ParsingBoundaryTests.cs`、`test/AiDiagnostics.Test/WebToolBoundaryTests.cs`、`test/AiDiagnostics.Test/AiDiagnosticsClientTests.cs`：异常 JSON、工具权限/预算、总超时、重定向、DNS 检查与固定连接 IP。

成功的安装/Git 回归使用 `test/ComfyUiRocmLauncher.Core.Test/TestCommand.cs` 无副作用命令桩，失败场景使用无安装副作用的命令。启动回归使用命令桩或本机系统命令及 loopback socket；HTTP/DNS 测试使用内存传输桩，不执行真实安装、联网克隆或公网抓取。跨卷后备路径通过直接调用复制移动逻辑在临时目录验证，没有挂载额外磁盘。

## 明确的行为变化与未验证范围

### 有意收紧的行为

- 插件克隆由浅克隆/完整克隆/跳过 SSL 的三级降级，精简为始终验证 TLS 的两级尝试；证书错误要求修正网络或证书，不自动降低安全性。
- 显式工具路径优先；无效配置直接报告错误，不静默使用 PATH 中另一个版本。
- 不安全的 fetch URL、异常大响应及越权工具调用明确拒绝；启动取消不再落入“超时但仍运行”的分支。
- 失败清理只处理专属暂存内容；已完成的环境修改不会因取消自动回退，仍以保留快照和可重试为恢复策略。

原有 `docs/SRS.md` 保留用户修改；其中旧的三级克隆描述需在后续需求文档整理时与上述 TLS 策略对齐。

### 发布前建议人工验证

1. **WinUI 真机交互**：快速重复启动/停止/关闭、对话框重叠、页面切换、抽屉拖拽和动画销毁、托盘与剪贴板；本轮只构建 GUI，没有桌面自动化或完整交互验收。
2. **真实 ROCm 环境**：GPU 识别、rocm-sdk、torch 安装/失败/回滚和真实 ComfyUI 就绪。命令桩通过不等于轮子兼容性或 GPU 可用性通过。
3. **外部网络**：真实 GitHub 镜像、证书、HTTP/TLS、公网 DNS、IPv6 与 API/SearXNG 兼容性。企业代理环境尤其需要确认 fetch 禁用代理后的可达性。
4. **真实文件系统边界**：不同卷、网络共享/映射盘、链接权限、大型插件、磁盘满和复制期间外部文件变动；现有安全检查不等于对任意并发文件系统变动的事务或插件沙箱。
5. **依赖引用**：过滤只处理当前清单，保留相对 `-r` / `-c`，不递归改写引用清单。引用清单若含 torch/ROCm 项，仍需确认包管理器的实际安装结果。
6. **外部终端与导出脚本**：Windows Terminal 激活、cmd 激活脚本，以及 Windows PowerShell 5.1 / PowerShell 7 中实际运行导出脚本；本轮只验证生成文本与编译。
7. **发行与性能**：Release 构建、发布打包、升级兼容，以及长时间运行的 CPU/内存/句柄与 UI 性能测量未执行。字典索引和流式处理是代码层改进，未宣称实际基准收益。

## 工作区说明

原有 `docs/SRS.md`、`docs/perf-analysis-plan.md`、Core 本地化目录、GUI `Helpers/UiLocalizer.cs`、`test/ComfyUiRocmLauncher.Core.Test/LocalizerTests.cs`、`tools/` 及相关既有本地化/性能修改均保留，不归为本轮新增成果。所有修复和本报告仍留在工作区，供用户自行审阅与提交。
