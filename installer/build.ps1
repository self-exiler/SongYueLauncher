<#
    松月启动器唯一构建入口：本地与 GitHub Actions 云端共用本脚本。

    .\installer\build.ps1 -Version 1.2.1
      → installer\output\SongYueLauncher-windows-x64-1.2.1.exe   （安装引导：环境检测 + 应用 MSI）
      → installer\output\SongYueLauncher-windows-x64-1.2.1.msi   （应用本体，框架依赖）

    参数：
      -Version      默认使用 GUI 项目版本，可带非数字后缀。文件名用完整串，
                    MSI 的 ProductVersion 只取前面的数字段（Windows Installer 限制）。
      -SkipPublish  复用已有 installer\publish 产物，只重打安装包（加速调试）。
      -NoR2R        关闭 ReadyToRun（默认开启）。R2R 缩短冷启动，代价是包体略大、构建更慢。

    发行形态（唯一）：瘦身 / 框架依赖。
      .NET 桌面运行时与 Windows App Runtime 都不进安装包，由安装引导在安装前检测；
      缺失时弹窗给出官方下载地址并中止安装，由用户自行下载安装后重跑本安装包。
      两种运行时的要求版本从 GUI csproj 自动推导（TargetFramework 与 WindowsAppSDK 包版本），
      升级目标框架或 SDK 时无需同步改本脚本 —— 避免「脚本要求 10.x、应用已是 11.x」这类漂移。

    检测为什么不用 WiX 自带搜索（真机实测结论）：
      1. Windows App Runtime 的 MSIX 框架包把版本嵌在注册表键名里
         （Microsoft.WindowsAppRuntime.1.8_8000.994.2142.0_x64__8wekyb3d8bbwe），
         而 util:RegistrySearch / util:DirectorySearch 都不支持通配符，无法命中「任意 1.8」。
      2. netfx:DotNetCoreSearch 读 sharedfx 注册表键，该键在部分机器上整个不存在
         （运行时目录却真实存在）—— 只信注册表会把已装用户误判为缺失并拦下。
      因此改用 installer\prereq-check（net48，Windows 自带，不依赖 .NET 10）。

    说明：WiX v4/v5 没有内置目录收割（Files 元素是 v5 才有的），Heat 又要额外装扩展，
    所以这里自己扫描发布目录生成 harvest.wxs。组件 GUID 由相对路径派生，
    同一份代码重复打包得到稳定 GUID，升级安装才会正确替换旧文件。
#>
[CmdletBinding()]
param(
    [string]$Version,
    [switch]$SkipPublish,
    [switch]$NoR2R
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$installerDir = $PSScriptRoot
$repoRoot = Split-Path -Parent $installerDir
$project = Join-Path $repoRoot 'src\ComfyUiRocmLauncher.GUI\ComfyUiRocmLauncher.GUI.csproj'
$icon = Join-Path $repoRoot 'src\ComfyUiRocmLauncher.GUI\Assets\AppIcon.ico'
$publishDir = Join-Path $installerDir 'publish'
$outputDir = Join-Path $installerDir 'output'
$harvestWxs = Join-Path $installerDir 'harvest.wxs'
$prereqProject = Join-Path $installerDir 'prereq-check\PrereqCheck.csproj'
$prereqExe = Join-Path $installerDir 'prereq-check\bin\Release\net48\PrereqCheck.exe'

# 包标识：UpgradeCode 一经发布不得更改，否则升级安装识别不到旧版本
$appName = 'SongYueLauncher'
$manufacturer = 'self-exiler'
$upgradeCode = '2EF83F16-F613-4995-80EC-F62AFC7B9A49'
# Bundle 自身升级码：与 MSI UpgradeCode 分离
$bundleUpgradeCode = 'AA65422F-A713-4020-855C-6A502C7F4F73'

# ---------- 0. 版本与依赖要求推导 ----------
[xml]$projectXml = Get-Content -LiteralPath $project -Raw -Encoding UTF8
if (-not $PSBoundParameters.ContainsKey('Version')) {
    $Version = $projectXml.SelectSingleNode('/Project/PropertyGroup/Version').InnerText
}

if (-not ($Version -match '^(\d+(?:\.\d+){0,3})')) {
    throw "版本号 '$Version' 无法解析出数字主版本（形如 1.2.1 或 1.2.1beta；MSI ProductVersion 只允许数字段）"
}
$msiVersion = $Matches[1]

# 运行时要求从 csproj 推导，不写死在本脚本里
$targetFramework = $projectXml.SelectSingleNode('/Project/PropertyGroup/TargetFramework').InnerText
if ($targetFramework -notmatch '^net(\d+)\.0') {
    throw "无法从 TargetFramework '$targetFramework' 推导出 .NET 主版本（预期形如 net10.0-windows10.0.26100.0）"
}
$dotNetMajor = $Matches[1]

$warNode = $projectXml.SelectSingleNode("/Project/ItemGroup/PackageReference[@Include='Microsoft.WindowsAppSDK']")
if (-not $warNode) { throw "csproj 中找不到 Microsoft.WindowsAppSDK 的 PackageReference，无法推导 Windows App Runtime 要求" }
$warPackageVersion = $warNode.GetAttribute('Version')
if ($warPackageVersion -notmatch '^(\d+\.\d+)') {
    throw "无法从 WindowsAppSDK 包版本 '$warPackageVersion' 推导出 minor（预期形如 1.8.260317003）"
}
$warMinor = $Matches[1]

$msiPath = Join-Path $outputDir "$appName-windows-x64-$Version.msi"
$bundlePath = Join-Path $outputDir "$appName-windows-x64-$Version.exe"

Write-Output "== 松月启动器打包 =="
Write-Output "   文件名版本 : $Version"
Write-Output "   MSI 版本   : $msiVersion"
Write-Output "   形态       : 瘦身（框架依赖；运行时由安装引导检测，缺失则引导下载）"
Write-Output "   编译       : $(if ($NoR2R) { 'JIT（已关闭 R2R）' } else { 'ReadyToRun' })"
Write-Output "   运行时要求 : .NET 桌面运行时 $dotNetMajor.x / Windows App Runtime $warMinor (x64)（取自 csproj）"

# ---------- 1. 发布应用本体 ----------
# 所有发布参数显式写死：Properties\PublishProfiles\win-x64.pubxml 被 .gitignore 忽略，
# 本地存在而云端全新检出没有 → 隐式形态会漂移成坏包（该 pubxml 里 SelfContained=true）。
# 命令行属性优先级最高，可同时压住 pubxml 与 csproj 中的同名设置。
if ($SkipPublish) {
    if (-not (Test-Path (Join-Path $publishDir 'ComfyUiRocmLauncher.GUI.exe'))) {
        throw "-SkipPublish 需要已存在的 $publishDir 产物，请先不带该参数运行一次"
    }
    Write-Output "== 跳过发布，复用 $publishDir =="
}
else {
    if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }

    $r2r = if ($NoR2R) { 'false' } else { 'true' }

    dotnet publish $project -c Release -r win-x64 `
        --self-contained false `
        -p:SelfContained=false `
        -p:WindowsAppSDKSelfContained=false `
        -p:PublishReadyToRun=$r2r `
        -p:PublishProfile= `
        -p:Version=$msiVersion `
        -p:FileVersion=$msiVersion `
        -p:AssemblyVersion=$msiVersion.0 `
        -o $publishDir --nologo -v minimal
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败（退出码 $LASTEXITCODE）" }

    if (-not (Test-Path (Join-Path $publishDir 'ComfyUiRocmLauncher.GUI.exe'))) {
        throw "发布产物缺少 ComfyUiRocmLauncher.GUI.exe"
    }
}

# 形态哨兵：缺了本机能跑，但会出现打不开 / 没图标 / 找不到运行时。
# 必须对 -SkipPublish 也无条件校验：复用旧产物重打 = 静默坏包。
#   .pri                 XAML 资源索引（免打包形态不会自动进 publish 清单，csproj 里有补入 Target）
#   AppIcon.ico          窗口与快捷方式图标
#   Bootstrap.Net.dll    证明 Windows App SDK 运行时确实外置（瘦身形态的标志）
$required = @(
    'ComfyUiRocmLauncher.GUI.pri',
    'Assets\AppIcon.ico',
    'Microsoft.WindowsAppRuntime.Bootstrap.Net.dll'
)
foreach ($item in $required) {
    if (-not (Test-Path (Join-Path $publishDir $item))) {
        throw "发布产物缺少 $item —— 产物与瘦身形态不符，或 publish 目录是旧形态残留"
    }
}

# R2R 哨兵：ReadyToRun 交叉编译会在程序集里写入 "RTR\0" 签名。
# 只在本次真正发布时校验（-SkipPublish 复用旧产物时跳过，避免与上次参数不同而误报）。
# 说明：这是启发式校验 —— 扫的是本项目自己的五个程序集（体积小、扫描快）。
# 漏报方向（未开 R2R 却扫到该字节序列）概率约 0.03%，且只会让检查少拦一次，不会产出坏包；
# 漏检方向（开了 R2R 却没扫到）会直接抛错 —— 显式传了 true 却没有 R2R 标记，
# 说明 publish 参数被 pubxml 或其他属性覆盖，必须当场炸。
if (-not $SkipPublish) {
    $r2rAssemblies = @(
        'ComfyUiRocmLauncher.GUI.dll',
        'ComfyUiRocmLauncher.Core.dll',
        'AiAgent.Core.dll',
        'AiLogDiagnostics.dll',
        'AiPromptComposer.dll'
    )
    foreach ($asm in $r2rAssemblies) {
        $asmPath = Join-Path $publishDir $asm
        if (-not (Test-Path $asmPath)) { throw "发布产物缺少 $asm" }

        $bytes = [System.IO.File]::ReadAllBytes($asmPath)
        $hasRtr = $false
        for ($i = 0; $i -lt $bytes.Length - 3; $i++) {
            if ($bytes[$i] -eq 0x52 -and $bytes[$i + 1] -eq 0x54 -and $bytes[$i + 2] -eq 0x52 -and $bytes[$i + 3] -eq 0x00) {
                $hasRtr = $true
                break
            }
        }

        if ($NoR2R -and $hasRtr) {
            throw "$asm 含 ReadyToRun 签名，但本次指定了 -NoR2R —— publish 参数未生效"
        }
        if (-not $NoR2R -and -not $hasRtr) {
            throw "$asm 缺少 ReadyToRun 签名，但本次要求 R2R —— publish 参数被 pubxml 或其他属性覆盖"
        }
    }
    Write-Output "   R2R 校验   : $(if ($NoR2R) { '三个程序集均无 RTR 签名，符合 -NoR2R' } else { '三个程序集均含 RTR 签名' })"
}

# ---------- 2. 构建环境检测器 ----------
# net48：Windows 10 1903+ / Windows 11 预装 .NET Framework 4.8，
# 检测器因此能在「缺少 .NET 10 桌面运行时」的机器上正常启动 —— 没有鸡生蛋问题。
Write-Output "== 构建环境检测器（net48）=="
dotnet build $prereqProject -c Release --nologo -v minimal
if ($LASTEXITCODE -ne 0) { throw "环境检测器构建失败（退出码 $LASTEXITCODE）" }
if (-not (Test-Path $prereqExe)) { throw "环境检测器产物不存在：$prereqExe" }

# 构建期自检：构建机本身若缺运行时，检测器会如实报告 —— 这是正常现象（runner 常只有 SDK），
# 只提示不阻断；但产物必须存在且可执行，否则安装期一定失败。
Write-Output "   检测器自检 :"
& $prereqExe --no-ui --dotnet-major $dotNetMajor --war-minor $warMinor
Write-Output "   （退出码 $LASTEXITCODE；构建机缺运行时属正常，不阻断打包）"

# ---------- 3. 定位 WiX v5 命令行 ----------
$wix = $null
foreach ($candidate in @(
    (Get-Command wix.exe -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source),
    (Join-Path $env:USERPROFILE '.dotnet\tools\wix.exe'),
    (Join-Path $env:ProgramFiles 'dotnet\tools\wix.exe')
)) {
    if ($candidate -and (Test-Path $candidate)) { $wix = $candidate; break }
}
if (-not $wix) {
    throw "未找到 WiX 命令行工具，请先执行：dotnet tool install --global wix --version 5.0.2"
}

$wixVersion = (& $wix --version 2>&1 | Out-String).Trim()
$wixMajor = ($wixVersion -split '\.')[0]
if ($wixMajor -ne '5') {
    throw @"
WiX 版本不符：当前 $wixVersion，需要 5.x。
Bundle.wxs 使用 v5 语法（ExePackagePayload 等），v4 会构建失败。
请执行：dotnet tool update --global wix --version 5.0.2
"@
}
Write-Output "== 使用 WiX：$wix（$wixVersion）=="

if (-not (Test-Path $icon)) { throw "应用图标不存在：$icon（MSI 图标 / 快捷方式图标都依赖它）" }

# ---------- 4. 收割发布目录 → harvest.wxs ----------
$md5 = [System.Security.Cryptography.MD5]::Create()

function Get-Hex([string]$seed) {
    (($md5.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($seed)) | ForEach-Object { $_.ToString('X2') }) -join '').Substring(0, 24)
}

function Get-StableGuid([string]$seed) {
    $bytes = $md5.ComputeHash([System.Text.Encoding]::UTF8.GetBytes("SongYueLauncher|$seed"))
    ([guid][byte[]]$bytes).ToString().ToUpper()
}

$files = @(Get-ChildItem -Path $publishDir -File -Recurse | Sort-Object FullName)
if ($files.Count -eq 0) { throw "发布目录为空：$publishDir" }

# 相对目录 → 该目录下的文件；发布根目录映射到 INSTALLFOLDER
$byDir = [ordered]@{}
foreach ($f in $files) {
    $rel = $f.FullName.Substring($publishDir.Length).TrimStart('\', '/')
    $dirRel = Split-Path -Parent $rel
    if (-not $dirRel) { $dirRel = '.' }
    if (-not $byDir.Contains($dirRel)) { $byDir[$dirRel] = New-Object System.Collections.Generic.List[string] }
    $byDir[$dirRel].Add($rel)
}

# 只装子目录、本身没有文件的中间层（如 publish\Assets）也必须拿到 ID，
# 否则其子目录的 DirectoryRef 会指向空值，故补齐每条路径的全部祖先目录
$allDirs = [System.Collections.Generic.SortedSet[string]]::new([System.StringComparer]::Ordinal)
foreach ($dirRel in $byDir.Keys) {
    $cur = $dirRel
    while ($cur -and $cur -ne '.') {
        [void]$allDirs.Add($cur)
        $cur = Split-Path -Parent $cur
    }
}

$dirIds = @{}
$dirIds['.'] = 'INSTALLFOLDER'
foreach ($dirRel in $allDirs) { $dirIds[$dirRel] = 'dir' + (Get-Hex $dirRel) }

$sb = New-Object System.Text.StringBuilder
[void]$sb.AppendLine('<Wix xmlns="http://wixtoolset.org/schemas/v4/wxs">')
[void]$sb.AppendLine('  <!-- 由 installer/build.ps1 自动生成，请勿手改 -->')
[void]$sb.AppendLine('  <Fragment>')

# 目录声明按层级深度排序，保证父目录先于子目录出现
foreach ($dirRel in ($allDirs | Sort-Object { ($_ -split '[\\/]').Count })) {
    $parent = Split-Path -Parent $dirRel
    if (-not $parent) { $parent = '.' }
    [void]$sb.AppendLine("    <DirectoryRef Id=`"$($dirIds[$parent])`">")
    [void]$sb.AppendLine("      <Directory Id=`"$($dirIds[$dirRel])`" Name=`"$(Split-Path -Leaf $dirRel)`" />")
    [void]$sb.AppendLine('    </DirectoryRef>')
}

[void]$sb.AppendLine('    <ComponentGroup Id="ApplicationFiles">')
foreach ($dirRel in $byDir.Keys) {
    [void]$sb.AppendLine("      <Component Id=`"cmp$(Get-Hex $dirRel)`" Guid=`"$(Get-StableGuid $dirRel)`" Directory=`"$($dirIds[$dirRel])`">")
    foreach ($rel in $byDir[$dirRel]) {
        [void]$sb.AppendLine("        <File Id=`"f$(Get-Hex $rel)`" Source=`"$(Join-Path $publishDir $rel)`" />")
    }
    [void]$sb.AppendLine('      </Component>')
}
[void]$sb.AppendLine('    </ComponentGroup>')
[void]$sb.AppendLine('  </Fragment>')
[void]$sb.AppendLine('</Wix>')

[System.IO.File]::WriteAllText($harvestWxs, $sb.ToString(), (New-Object System.Text.UTF8Encoding($true)))
Write-Output "== 收割完成：$($files.Count) 个文件，$($byDir.Count) 个目录 =="

# ---------- 5. 生成 MSI ----------
New-Item -ItemType Directory -Force -Path $outputDir | Out-Null
if (Test-Path $msiPath) { Remove-Item $msiPath -Force }

& $wix build (Join-Path $installerDir 'Product.wxs') $harvestWxs `
    -arch x64 `
    -o $msiPath `
    -d ProductVersion=$msiVersion `
    -d Manufacturer=$manufacturer `
    -d UpgradeCode=$upgradeCode `
    -d IconPath=$icon
if ($LASTEXITCODE -ne 0) { throw "wix build 失败（退出码 $LASTEXITCODE）" }

$sizeMB = [math]::Round((Get-Item $msiPath).Length / 1MB, 1)
Write-Output "== 完成：$msiPath （$sizeMB MB）=="

# ---------- 6. 构建安装引导（Bundle）----------
# Bundle 需要 bootstrapperApplications 扩展（标准引导界面）。钉住与 wix.exe 相同的大版本，
# 不钉会解析到最新 7.x，与 WiX v5 不兼容。
$extList = & $wix extension list -g 2>&1 | Out-String
foreach ($ext in 'WixToolset.BootstrapperApplications.wixext') {
    if ($extList -notmatch [regex]::Escape($ext)) {
        & $wix extension add -g "$ext/$wixMajor.0.2"
        if ($LASTEXITCODE -ne 0) { throw "wix extension add $ext 失败" }
    }
}

& $wix build (Join-Path $installerDir 'Bundle.wxs') `
    -arch x64 `
    -o $bundlePath `
    -ext WixToolset.BootstrapperApplications.wixext `
    -d ProductVersion=$msiVersion `
    -d Manufacturer=$manufacturer `
    -d BundleUpgradeCode=$bundleUpgradeCode `
    -d IconPath=$icon `
    -d MsiPath=$msiPath `
    -d PrereqCheckPath=$prereqExe `
    -d DotNetMajor=$dotNetMajor `
    -d WarMinor=$warMinor
if ($LASTEXITCODE -ne 0) { throw "wix build Bundle 失败（退出码 $LASTEXITCODE）" }

$bundleMB = [math]::Round((Get-Item $bundlePath).Length / 1MB, 1)
Write-Output "== 完成：$bundlePath （$bundleMB MB）=="
Write-Output "== 安装期行为：先跑环境检测器，缺 .NET $dotNetMajor.x / Windows App Runtime $warMinor 时弹窗给出下载地址并中止 =="
