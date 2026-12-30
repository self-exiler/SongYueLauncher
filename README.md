# 松月启动器 · SongYue Launcher

*A ComfyUI Launcher for ROCm* —— 为 **AMD ROCm** 平台用户打造的 ComfyUI 图形化启动器（Windows / WinUI 3）。把原本散落在批处理脚本里的启动、调参、环境变量、日志查看，以及环境安装与组件更新，集中成一个可视化桌面应用。

## 背景

上游社区里，[patientx-cfz](https://github.com/patientx-cfz/comfyui-rocm) 已经为 Windows + AMD ROCm 做了一个非常优秀的 **comfyui-rocm 整合包**，并配套了 `comfyui-rocm.bat`、`install.bat`、`rocm-pytorch-package-updater.bat`、`comfyui-rocm-updater.bat` 等脚本。

本项目基于该整合包与其上游 ComfyUI，做如下三点优化，目标是让 ROCm 用户**不必手写命令行与改脚本**：

1. **调参可视化** —— 在patient整合包中，会根据用户GPU型号进行一系列参数优化（包括python主程序的附加启动参数和启动环境变量），但这也是一家之言，本启动器支持可视化精细调参，可利用外网AI，广泛搜索各类社区结论。
2. **国内镜像** —— 将 GitHub 访问与 Python (PyPI) 源替换为国内镜像，解决国内下载整合包、专用轮子与依赖慢/失败的问题（采用"三分法"作用域，见下）。
3. **uv 管理 Python 项目** —— 用 [uv](https://github.com/astral-sh/uv) 创建 venv（Python 钉死 3.12）并统一执行所有 `pip` 操作，替代原整合包的内嵌 Python 方案，更快更稳。由于部分包安装不适合使用`uv add`，所谓未全局使用。

## 主要特性

- **启动 / 停止 / 打开浏览器**：子进程托管、就绪检测、CTRL_BREAK 优雅停止 + 进程树强杀兜底。
- **启动参数页**：数据驱动的参数控件（互斥组自动处理）、按参数名搜索、命令实时预览。
- **环境变量页**：固定注入层（只读）+ 自定义层（可增删改）；启动前自动 `rocm-sdk init` / 路径推导 / 缓存目录创建。
- **GPU 架构模板（主页 → 启动控制）**：展开模板可预览环境变量与参数，确认应用后才会替换当前配置；手填的额外参数会保留。选中自定义模板后，点「更新模板」可将当前配置写回原模板；也可另存为新模板或导出 `.ps1` 启动脚本。
- **环境与更新页**：工具链检查（git / uv / winget，含 UAC 安装）、Python 虚拟环境创建、核心仓库克隆/热更新（git pull 或 clone+robocopy 双策略）、torch nightly 更新（快照 + 下载验证门 + 尽力回滚）、作者专用轮子二级页（可编辑依赖列表，支持增删改、按架构安装，内置含 RDNA2 `gfx103*` 的 comfy-kitchen HIP INT8 分支）、项目依赖同步、通用 PyPI 包管理。
- **任务输出抽屉**：任意页面右侧滑出（标题栏按钮 / Ctrl+` / Esc 收起），左缘可拖拽调宽且按比例记忆（窗口缩放与下次启动一致）；环境任务与插件安装输出统一汇入；ANSI 着色实时滚动、落盘、磁盘上限保护；**AI智能分析**——一键抓取日志错误并指纹归并分组，直连**自购的 OpenAI 兼容 API**（在「API 设置」里配置 BaseUrl / API Key / 模型，Key 经 Windows DPAPI 加密后落盘）分析并返回排查建议，可选联网查证；不再依赖本机 opencode CLI、本地网关服务或免费模型渠道。注意：分析材料（含整合包目录、Python 路径等本机信息）会发送给你配置的模型服务，请勿在日志中包含敏感信息。
- **托盘图标常驻 + 最小化收起**：托盘图标自启动起一直存在（窗口显隐无关，退出时注销）；点最小化即隐藏窗口与任务栏按钮并收起到托盘，双击图标恢复，右键菜单可打开任务输出或退出；关闭按钮仍是正常退出（运行中任务照旧弹确认）。
- **QQ 机器人桥接（QqBot）**：进程内托管 QQ 开放平台机器人（WebSocket 网关 + 被动回复），把群聊 @ 或私聊指令转发给本机 ComfyUI 出图并回传图片。支持配置页（AppID/AppSecret 环境切换、指令前缀、排队上限、跟随启动器端口参数或自定义地址、ComfyUI 就绪自动拉起）、工作流与指令页（导入 API 格式 JSON、自动探测提示词/种子注入点、内置 `help` 帮助指令、运行中保存自动热重载）、日志与本地模拟页（不连 QQ 网关直接向 ComfyUI 试跑一条指令）。`AppSecret` 以 Windows DPAPI（当前用户）加密后写入 `config.json`，明文不落盘；机器人连接 `/gateway` 有 8 秒节流避免频率限制，停止/关闭启动器可立即打断节流并断开网关。

### 镜像"三分法"

镜像作用域是硬规则，避免装不上或 404：

- **GitHub 镜像**：仅作用于 `git clone` 与 GitHub release 轮子下载；
- **PyPI 镜像**：仅作用于通用 PyPI 包与项目依赖安装；
- **AMD 官方源**（`nightly.repo.amd.com` / `rocm.nightlies.amd.com`）：**永远直连**，不走任何镜像。

## 界面与运行

![松月启动器主页：标题栏全局启动控制、侧栏导航和四个功能磁贴](docs/images/gallery-home.png)

- 界面以微软 [WinUI Gallery](https://github.com/microsoft/WinUI-Gallery) 为设计基准。标题栏提供全局启动/停止切换与打开浏览器，主页提供功能磁贴；从左侧导航进入其他功能页，标题栏返回按钮可回到上一页。
- 详情页采用 Gallery 的页头、示例卡片和原生展开面板。窗口变窄时收紧边距，主页功能磁贴固定单行宽度、通过横向滚动查看而不换行，工具栏将放不下的命令收入「…」。支持中英文，明暗主题默认跟随系统，也可在设置页指定浅色或深色（立即生效并保存）。[查看 640×480 英文启动参数页](docs/images/gallery-arguments-compact.png)。
- 全局状态机：`Idle / Starting / Running / Stopping / BusyEnv`；环境任务与启动/更新互斥（单任务，不排队）。
- 左侧导航中，「启动器工具」组下方单设「扩展功能」组（当前包含放在菜单最后的「QQ 机器人」），底部是齿轮「设置」。「设置」页集中管理界面主题与界面语言，并显示当前版本号与 GitHub 项目地址。界面语言默认跟随 Windows **显示语言**（中文使用简体中文，其他语言使用英文），切换后重启启动器生效。设置页还提供 AppData 数据清理：可按需勾选清除配置、日志、QQ 机器人数据或插件备份，只删除本启动器自有数据，绝不动整合包与同目录下其他软件的文件。

## 技术栈

- C# / .NET 10 LTS + WinUI 3（Windows App SDK）
- 解决方案：
  - `src/ComfyUiRocmLauncher.Core` —— 服务层类库（零 UI 依赖，可单测；负责应用配置、环境与启动流程等）
  - `src/ComfyUiRocmLauncher.QqBot` —— QQ 机器人业务类库（独立项目，零 UI 依赖；承载 QQ 网关、ComfyUI 客户端、指令流水线与 `QqBotService` 托管）
  - `src/ComfyUiRocmLauncher.GUI` —— WinUI 3 主程序（页面导航、WinRT 互操作）
  - `src/AiAgent.Core` —— 基于 Microsoft Agent Framework 的通用 AI Agent 底座（零 UI 依赖，可独立复用）
  - `src/AiLogDiagnostics` —— AI 日志诊断功能模块（内嵌诊断系统提示词与日志扫描归并，依赖 `AiAgent.Core`）
  - `src/AiPromptComposer` —— AI 提示词编写功能模块（内嵌元系统提示词、外部 Skill 清单导入、文字/图像反推双模式，依赖 `AiAgent.Core`）
  - `test/ComfyUiRocmLauncher.Core.Test`、`test/AiAgent.Core.Test`、`test/AiLogDiagnostics.Test`、`test/AiPromptComposer.Test` —— xUnit 测试
  - `test/ComfyUiRocmLauncher.UiaTest` —— 设置页黑盒 UI Automation 测试（独立控制台程序，不引用 GUI/Core，CI 的 `dotnet test` 不会执行）
- 依赖方向：`GUI → Core → QqBot`，`GUI → Core → {AiLogDiagnostics, AiPromptComposer} → AiAgent.Core`（测试各自只引用被测库）
- 参数清单、GPU 模板、专用轮子清单、显卡架构映射均以 Core 内嵌 JSON 资源维护，便于随上游变更更新。

## 运行环境

- Windows 10 1809+ / Windows 11，x64
- comfyui-rocm 整合包目录（可本地已有，也可由"环境与更新"页从你指定的仓库克隆）
- 外部工具：`git.exe`、`uv.exe`（均可在应用内经 winget 安装）、venv 内的 `rocm-sdk`
- 可选依赖：一个 OpenAI 兼容的 AI API（仅「AI 智能分析」需要；在分析窗口「API 设置」中填 BaseUrl / API Key / 模型，API Key 用 Windows DPAPI 加密后存于 `config.json`；无需安装 opencode CLI 或任何本地网关）

## 构建与运行

开发期（免打包，无需系统开发人员模式；工程只保留 x64 平台）：

```bash
dotnet build ComfyUiRocmLauncher.sln -c Debug
dotnet run --project src/ComfyUiRocmLauncher.GUI/ComfyUiRocmLauncher.GUI.csproj
```

单元测试：

```bash
dotnet test test/ComfyUiRocmLauncher.Core.Test/ComfyUiRocmLauncher.Core.Test.csproj -c Debug
```

UIA 端到端测试（通过 Windows UI Automation 真实驱动设置页窗口，覆盖主页磁贴窄窗口单行横向滚动、齿轮导航、版本/GitHub、深浅色切换与截图亮度断言、英文重启持久化、AppData 白名单清理与外部目录保护、清理后退出不回写、真实用户 `config.json` 未被改动）：

```bash
# 首次运行或代码有改动：加 --build 先构建 GUI 再测（也可加 --configuration Release 测 Release 版）
dotnet run --project test/ComfyUiRocmLauncher.UiaTest -- --build

# GUI 已构建好时的快速重跑
dotnet run --project test/ComfyUiRocmLauncher.UiaTest

# 查看 --exe、--artifacts、--keep-data 等全部参数
dotnet run --project test/ComfyUiRocmLauncher.UiaTest -- --help
```

- 数据隔离：被测 GUI 子进程通过环境变量 `SONGYUE_LAUNCHER_DATA_DIR` 使用 `%TEMP%\SongYueUiaAppData_*` 临时目录，测试结束自动清理，绝不读写真实用户配置；测试器内部还校验了真实 `config.json` 修改时间全程不变。
- 产物位置：关键步骤截图（含窄窗口主页磁贴横向滚动）与 `uia-results.txt` 报告默认写入 `artifacts/uia/`（已被 `.gitignore` 忽略）。全部通过时退出码为 `0`，任一失败为 `1`。
- 注意事项：运行时需要已登录且未锁屏的桌面会话，测试窗口会被短暂移动到前台；项目设了 `IsTestProject=false`，因此解决方案级 `dotnet test` 和 CI 只会运行 xUnit 单元测试，不会拉起桌面窗口。

构建 Windows x64 安装包（本地与云端共用脚本，默认使用 GUI 项目版本）：

```powershell
.\installer\build.ps1
# → installer\output\SongYueLauncher-windows-x64-1.2.1.exe
# → installer\output\SongYueLauncher-windows-x64-1.2.1.msi
```

依赖 [WiX Toolset v5](https://wixtoolset.org/) 命令行：`dotnet tool install --global wix --version 5.0.2`。
文件名版本可带非数字后缀，MSI 的 ProductVersion 只取数字段（Windows Installer 限制）。

## 发布流程

推送 `v*` 标签即触发 GitHub Actions 云端编译，并在 [GitHub Releases](https://github.com/self-exiler/SongYueLauncher/releases/latest) 发布 EXE 安装引导程序和 MSI；
手动运行 `Release` 工作流（填版本号）只出包、不建 Release，用于验证管线。

```bash
git push origin main
git tag v1.2.1
git push origin v1.2.1
```

MSI 未做代码签名，安装前需自行信任（或右键「以管理员身份运行」）；如需企业分发应替换为签名环节。

## 配置文件与日志

- 配置：`%APPDATA%\ComfyUI ROCm Launcher\config.json`（原子写入；损坏自动备份为 `config.broken.*.json` 并重建）。如需便携模式或隔离自动化测试，可设置环境变量 `SONGYUE_LAUNCHER_DATA_DIR` 指定本启动器的独立数据根目录（日志、机器人数据均派生自该目录）。
- 日志：`%APPDATA%\ComfyUI ROCm Launcher\logs\`（`comfyui_*.log` 会话日志、`envtask_*.log` 环境任务日志、`qqbot_yyyyMMdd.log` 机器人日志）
- QQ 机器人数据目录：`%APPDATA%\ComfyUI ROCm Launcher\qqbot\`（`config\workflows.json` 指令注册表、`workflows\*.json` 导入的 API 工作流模板、`output\` 下载的出图结果；删除指令只移除注册项，不删除模板文件）。机器人的 ComfyUI 请求默认绕过系统代理。QQ 侧收发需真实开放平台凭据与已启动的 ComfyUI，机器人不脱离启动器独立驻留。

## 已知限制

- 环境安装/更新流程中的外部副作用（clone、robocopy、pip、winget 提权等）依赖真实网络与本机环境，需在具备 ROCm 的 Windows 机器上实测。
- `wheel-catalog` 中 GitHub release 类专用轮子的 **latest 版本动态解析** 目前为引导提示，自动联网取资产 URL 待补。
- custom_nodes（自定义节点）的安装与更新不在本启动器范围，交由 ComfyUI-Manager 或用户自行处理。

## 致谢

- [patientx](https://github.com/patientx) 的 comfyui-rocm 整合包与配套脚本，是本项目的功能蓝本。
- ComfyUI 上游（`comfy/cli_args.py`）提供启动参数定义。
- AMD ROCm、uv 与各国内镜像社区。
- 受到其他启动器的启发：[晓启动器](https://space.bilibili.com/141452636)、[KK启动器](https://space.bilibili.com/397341218)。
- 主体架构由我和Kimi K3进行评审完成，执行由Qwen 3.8 flash完成。
