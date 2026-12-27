<#
.SYNOPSIS
    版本号的唯一入口：改源码版本字段 + 提交 + 打 tag；或校验 / 打印当前版本。

.DESCRIPTION
    放置位置：installer/bump.ps1

    三个模式：
      默认（-Version）   改字段 → commit → tag。本地跑，不要在 CI 里做版本变更。
      -Verify <tag>      校验 tag 与源码版本一致，不一致抛错。CI 的 prepare 阶段调用。
      -PrintVersion      打印当前源码的数字版本段。CI 算版本基数用。

    本项目的版本字段只有一处：src/ComfyUiRocmLauncher.GUI/ComfyUiRocmLauncher.GUI.csproj 的 <Version>。
    FileVersion / AssemblyVersion 不在源码里，由 build.ps1 从同一版本串显式派生
    （-p:FileVersion / -p:AssemblyVersion），因此不存在「改了 Version 忘了改 FileVersion」的漂移。

    注意：installer/prereq-check/PrereqCheck.csproj 里的 <Version>1.0.0</Version> 属于独立工具，
    有自己的版本节奏，**不在**本脚本的目标表内，也不会被改动。

.EXAMPLE
    ./installer/bump.ps1 -Version 1.3.0
    ./installer/bump.ps1 -Version 1.3.0 -Push
    ./installer/bump.ps1 -Verify v1.3.0
    ./installer/bump.ps1 -PrintVersion
#>
[CmdletBinding(DefaultParameterSetName = 'Bump', SupportsShouldProcess)]
param(
    [Parameter(ParameterSetName = 'Bump', Mandatory, Position = 0)]
    [string]$Version,

    [Parameter(ParameterSetName = 'Verify', Mandatory)]
    [string]$Verify,

    [Parameter(ParameterSetName = 'Print', Mandatory)]
    [switch]$PrintVersion,

    [switch]$NoCommit,
    [switch]$NoTag,
    [switch]$Push
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot    # installer/ 的上级即仓库根

# ═══════════════════════════════════════════════════════════════════
# 文件 I/O：必须绕开 Get-Content / Set-Content
#   - PowerShell 5.1 的 Get-Content -Raw 把无 BOM 的 UTF-8 当 ANSI 读，
#     项目文件里的中文注释会被读成乱码，再写回就永久损坏。
#   - Set-Content 在 5.1 默认写 ANSI，在 7 默认写 utf8NoBOM，两者行为不一致。
# 这里统一：检出 BOM → 明确按 UTF-8 解码 → 原样写回（保留原文件的 BOM 状态）。
# ═══════════════════════════════════════════════════════════════════
function Read-TextFile {
    param([string]$Path)
    $bytes = [System.IO.File]::ReadAllBytes($Path)
    $hasBom = ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF)
    $utf8 = New-Object System.Text.UTF8Encoding($false)

    if ($hasBom) {
        return @{ Text = $utf8.GetString($bytes, 3, $bytes.Length - 3); Bom = $true }
    }
    return @{ Text = $utf8.GetString($bytes); Bom = $false }
}

function Write-TextFile {
    param([string]$Path, [string]$Text, [bool]$HasBom)
    [System.IO.File]::WriteAllText($Path, $Text, (New-Object System.Text.UTF8Encoding($HasBom)))
}

# ═══════════════════════════════════════════════════════════════════
# 版本字段位置（相对仓库根）。只认这一处，改布局时同步改这里。
# ═══════════════════════════════════════════════════════════════════
$versionFile = 'src/ComfyUiRocmLauncher.GUI/ComfyUiRocmLauncher.GUI.csproj'
$versionPattern = '<Version>([^<]+)</Version>'

function Read-CurrentVersion {
    $full = Join-Path $repoRoot $versionFile
    if (-not (Test-Path -LiteralPath $full)) {
        throw "找不到版本文件：$versionFile（bump.ps1 顶部的 `$versionFile 与项目实际布局不符）"
    }
    $m = [regex]::Match((Read-TextFile -Path $full).Text, $versionPattern)
    if (-not $m.Success) { throw "在 $versionFile 里找不到 <Version> 字段" }
    return $m.Groups[1].Value
}

# ═══════════════════════════════════════════════════════════════════
# 模式：-PrintVersion
# ═══════════════════════════════════════════════════════════════════
if ($PrintVersion) {
    # 只输出数字段（去掉 -beta 之类），供 CI 拼 nightly 的基数
    Write-Output ([regex]::Match((Read-CurrentVersion), '^\d+(?:\.\d+){0,3}').Value)
    return
}

# ═══════════════════════════════════════════════════════════════════
# 模式：-Verify
# ═══════════════════════════════════════════════════════════════════
if ($Verify) {
    $tagVersion = $Verify -replace '^v', ''
    $current = Read-CurrentVersion
    if ($current -ne $tagVersion) {
        throw @"
tag $Verify 与源码版本 $current 不一致（来源：$versionFile）。

不要手打 tag。正确做法：
    ./installer/bump.ps1 -Version $tagVersion -Push

手打 tag 的后果：文件名是 $tagVersion，安装包自称 $current，MSI ProductVersion 也还是旧的
→ 用户装了新版但系统认为没升级，下次永远升不上去。
"@
    }
    Write-Output "版本校验通过：$tagVersion（来源：$versionFile）"
    return
}

# ═══════════════════════════════════════════════════════════════════
# 模式：Bump（默认）
# ═══════════════════════════════════════════════════════════════════
$m = [regex]::Match($Version, '^(?<num>\d+(?:\.\d+){1,3})(?:-(?<pre>[0-9A-Za-z.]+))?$')
if (-not $m.Success) {
    throw "版本号格式非法：'$Version'。应为 1.2 / 1.2.0 / 1.2.0-beta.1 / 1.2.0.37"
}

$full = Join-Path $repoRoot $versionFile
$file = Read-TextFile -Path $full
$rx = [regex]::new($versionPattern)
$updated = $rx.Replace($file.Text, "<Version>$Version</Version>", 1)

if ($updated -eq $file.Text) {
    # 静默无操作是最坏结果：tag 打了、版本没改。必须炸。
    throw @"
版本字段没有变化（可能已经是 $Version）。
若确实要重发同一版本，请手动删除旧 tag 后再打；否则检查 bump.ps1 顶部的 `$versionFile / `$versionPattern。
"@
}

if ($PSCmdlet.ShouldProcess($versionFile, "写入版本 $Version")) {
    Write-TextFile -Path $full -Text $updated -HasBom $file.Bom
}

# ── 自证：改完再读一次，确认读到的就是目标版本 ──
$after = Read-CurrentVersion
if ($after -ne $Version) {
    throw "改完读回的版本是 '$after'，与期望的 '$Version' 不符"
}
Write-Output "版本已更新：$after（$versionFile）"

if ($NoCommit) {
    Write-Output '已跳过提交与打 tag（-NoCommit）'
    return
}

if ($PSCmdlet.ShouldProcess('git', "commit + tag v$Version")) {
    # 只 add 版本文件本身：工作区可能存在未跟踪的无关目录（如 .zcode/、docs/demo/），
    # 用 `git add -A` 会把它们一起塞进发布提交里。
    git -C $repoRoot add -- $versionFile
    if ($LASTEXITCODE -ne 0) { throw 'git add 失败' }

    git -C $repoRoot commit -m "chore(release): v$Version"
    if ($LASTEXITCODE -ne 0) { throw 'git commit 失败（工作区没有变更，或 hook 拦下了）' }

    if (-not $NoTag) {
        git -C $repoRoot tag "v$Version"
        if ($LASTEXITCODE -ne 0) { throw "git tag v$Version 失败（tag 可能已存在）" }
        Write-Output "已创建 tag v$Version"
    }
}

if ($Push) {
    if ($PSCmdlet.ShouldProcess('origin', "push 分支与 tag v$Version")) {
        git -C $repoRoot push
        if ($LASTEXITCODE -ne 0) { throw 'git push 分支失败' }
        if (-not $NoTag) {
            git -C $repoRoot push origin "v$Version"
            if ($LASTEXITCODE -ne 0) { throw 'git push tag 失败' }
        }
        Write-Output '已推送，发布流水线应被触发'
    }
}
else {
    Write-Output "未推送。确认无误后执行：git push && git push origin v$Version"
}
