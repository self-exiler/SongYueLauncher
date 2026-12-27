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
- **环境与更新页**：工具链检查（git / uv / winget，含 UAC 安装）、Python 虚拟环境创建、核心仓库克隆/热更新（git pull 或 clone+robocopy 双策略）、torch nightly 更新（快照 + 下载验证门 + 尽力回滚）、专用轮子清单、项目依赖同步、通用 PyPI 包管理。
- **任务输出抽屉**：任意页面右侧滑出（标题栏按钮 / Ctrl+` / Esc 收起），左缘可拖拽调宽且按比例记忆（窗口缩放与下次启动一致）；环境任务与插件安装输出统一汇入；ANSI 着色实时滚动、落盘、磁盘上限保护；**AI智能分析**——一键抓取日志错误并指纹归并分组，直连**自购的 OpenAI 兼容 API**（在「API 设置」里配置 BaseUrl / API Key / 模型，Key 经 Windows DPAPI 加密后落盘）分析并返回排查建议，可选联网查证；不再依赖本机 opencode CLI、本地网关服务或免费模型渠道。注意：分析材料（含整合包目录、Python 路径等本机信息）会发送给你配置的模型服务，请勿在日志中包含敏感信息。
- **托盘图标常驻 + 最小化收起**：托盘图标自启动起一直存在（窗口显隐无关，退出时注销）；点最小化即隐藏窗口与任务栏按钮并收起到托盘，双击图标恢复，右键菜单可打开任务输出或退出；关闭按钮仍是正常退出（运行中任务照旧弹确认）。

### 镜像"三分法"

镜像作用域是硬规则，避免装不上或 404：

- **GitHub 镜像**：仅作用于 `git clone` 与 GitHub release 轮子下载；
- **PyPI 镜像**：仅作用于通用 PyPI 包与项目依赖安装；
- **AMD 官方源**（`nightly.repo.amd.com` / `rocm.nightlies.amd.com`）：**永远直连**，不走任何镜像。

## 界面与运行

![松月启动器主页：标题栏搜索、侧栏导航和四个功能磁贴](docs/images/gallery-home.png)

- 界面以微软 [WinUI Gallery](https://github.com/microsoft/WinUI-Gallery) 为设计基准。主页提供启动操作和功能磁贴；可从左侧导航或标题栏搜索（`Ctrl+F`）进入功能页。窄窗口下点击放大镜即可搜索，标题栏的返回按钮可回到上一页。
- 详情页采用 Gallery 的页头、示例卡片和原生展开面板。窗口变窄时收紧边距、磁贴换行，工具栏将放不下的命令收入「…」。支持中英文，明暗主题跟随系统。[查看 640×480 英文启动参数页](docs/images/gallery-arguments-compact.png)。
- 全局状态机：`Idle / Starting / Running / Stopping / BusyEnv`；环境任务与启动/更新互斥（单任务，不排队）。
- 界面语言默认跟随 Windows **显示语言**：中文使用简体中文，其他语言使用英文。若中文系统上显示英文，点击标题栏的地球图标，选「跟随 Windows 显示语言」并重启启动器。

## 技术栈

- C# / .NET 10 LTS + WinUI 3（Windows App SDK）
- 解决方案：
  - `src/ComfyUiRocmLauncher.Core` —— 服务层类库（零 UI 依赖，可单测）
  - `src/ComfyUiRocmLauncher.GUI` —— WinUI 3 主程序（页面导航、WinRT 互操作）
  - `src/AiAgent.Core` —— 基于 Microsoft Agent Framework 的通用 AI Agent 底座（零 UI 依赖，可独立复用）
  - `src/AiLogDiagnostics` —— AI 日志诊断功能模块（内嵌诊断系统提示词与日志扫描归并，依赖 `AiAgent.Core`）
  - `test/ComfyUiRocmLauncher.Core.Test`、`test/AiAgent.Core.Test`、`test/AiLogDiagnostics.Test` —— xUnit 测试
- 依赖方向：`GUI → Core → {AiLogDiagnostics, AiPromptComposer} → AiAgent.Core`（测试各自只引用被测库）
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

- 配置：`%APPDATA%\ComfyUI ROCm Launcher\config.json`（原子写入；损坏自动备份为 `config.broken.*.json` 并重建）
- 日志：`%APPDATA%\ComfyUI ROCm Launcher\logs\`（`comfyui_*.log` 会话日志、`envtask_*.log` 环境任务日志）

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
