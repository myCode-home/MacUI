#Requires -Version 5.1
<#
.SYNOPSIS
    把 MacUI 安装到任意目录（默认弹窗让你自己选），并同步开机自启与开始菜单快捷方式。

.DESCRIPTION
    - 不传 -InstallDir 时会弹出文件夹选择框，选中的目录里会建一个 MacUI 子目录
    - 自动：停止正在运行的实例 -> 发布最新代码 -> 写入开机自启 -> 建开始菜单快捷方式 -> 启动
    - 如果检测到旧的安装位置，会提示；加 -RemoveOld 才会删除旧目录

.EXAMPLE
    .\install.ps1
    .\install.ps1 -InstallDir 'D:\app\MacUI'
    .\install.ps1 -InstallDir 'D:\app\MacUI' -RemoveOld
    .\install.ps1 -InstallDir 'E:\Tools\MacUI' -NoLaunch
#>
[CmdletBinding()]
param(
    [string]$InstallDir,
    [switch]$NoLaunch,
    [switch]$RemoveOld
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$proj = Join-Path $repoRoot 'src\MacUI\MacUI.csproj'
$prebuilt = Join-Path $repoRoot 'src\MacUI\bin\Release\net8.0-windows\win-x64'
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'

function Write-Step([string]$text) { Write-Host "==> $text" }

# ---------- 1. 决定安装目录 ----------
if (-not $InstallDir) {
    Add-Type -AssemblyName System.Windows.Forms | Out-Null
    $dlg = New-Object System.Windows.Forms.FolderBrowserDialog
    $dlg.Description = '选择安装位置（会在选中目录下创建 MacUI 文件夹）'
    $dlg.ShowNewFolderButton = $true
    if (Test-Path -LiteralPath 'D:\app') {
        $dlg.SelectedPath = 'D:\app'
    } else {
        $dlg.SelectedPath = Join-Path $env:LOCALAPPDATA 'Programs'
    }
    if ($dlg.ShowDialog() -ne [System.Windows.Forms.DialogResult]::OK) { throw '已取消安装' }
    $InstallDir = Join-Path $dlg.SelectedPath 'MacUI'
}

$InstallDir = [IO.Path]::GetFullPath($InstallDir).TrimEnd('\')

# ---------- 2. 目录可写检查 ----------
if (-not (Test-Path -LiteralPath $InstallDir)) {
    New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null
}
$probe = Join-Path $InstallDir '.write-test'
try {
    [IO.File]::WriteAllText($probe, 'ok')
    Remove-Item -LiteralPath $probe -Force
} catch {
    throw "目录不可写：$InstallDir。请换一个目录，或用管理员身份运行本脚本。"
}

Write-Step "安装目录：$InstallDir"

# ---------- 3. 记下旧安装位置，并停掉正在跑的实例 ----------
$oldExe = $null
$existing = (Get-ItemProperty -Path $runKey -Name 'MacUI' -ErrorAction SilentlyContinue).MacUI
if ($existing) { $oldExe = $existing.Trim('"') }

$running = Get-Process -Name 'MacUI' -ErrorAction SilentlyContinue
if ($running) {
    Write-Step "停止正在运行的 MacUI（PID $($running.Id -join ',')）"
    $running | Stop-Process -Force
    Start-Sleep -Milliseconds 800
}

# ---------- 4. 发布最新代码 ----------
$dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
if ($dotnet) {
    Write-Step '编译并发布（dotnet publish）'
    & dotnet publish $proj -c Release -r win-x64 --self-contained false -o $InstallDir -v q --nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败（退出码 $LASTEXITCODE）" }
} elseif (Test-Path -LiteralPath (Join-Path $prebuilt 'MacUI.exe')) {
    Write-Step "未找到 dotnet SDK，改为复制已有构建产物：$prebuilt"
    Copy-Item -Path (Join-Path $prebuilt '*') -Destination $InstallDir -Recurse -Force
} else {
    throw '既没有 dotnet SDK，也没有可用的构建产物。请先执行 dotnet publish 再安装。'
}

$newExe = Join-Path $InstallDir 'MacUI.exe'
if (-not (Test-Path -LiteralPath $newExe)) { throw "发布后仍未找到 $newExe" }

# ---------- 5. 开机自启 ----------
if (-not (Test-Path $runKey)) { New-Item -Path $runKey -Force | Out-Null }
Set-ItemProperty -Path $runKey -Name 'MacUI' -Value ('"' + $newExe + '"')
Write-Step "开机自启 → $newExe"

# ---------- 6. 开始菜单快捷方式 ----------
$startMenu = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs'
$lnkPath = Join-Path $startMenu 'MacUI.lnk'
$sh = New-Object -ComObject WScript.Shell
$lnk = $sh.CreateShortcut($lnkPath)
$lnk.TargetPath = $newExe
$lnk.WorkingDirectory = $InstallDir
$lnk.IconLocation = "$newExe,0"
$lnk.Description = 'MacUI - Spotlight 搜索 / 前台调度 / 触顶状态栏'
$lnk.Save()
Write-Step "开始菜单快捷方式 → $lnkPath"

# ---------- 7. 启动 ----------
$launched = $false
if (-not $NoLaunch) {
    Start-Process -FilePath $newExe
    Start-Sleep -Seconds 3
    $p = Get-Process -Name 'MacUI' -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($p) {
        $launched = $true
        Write-Step "已启动：PID $($p.Id)  $($p.Path)"
    } else {
        Write-Warning '启动后没有检测到 MacUI 进程，请手动双击安装目录里的 MacUI.exe 看看。'
    }
}

# ---------- 8. 处理旧安装目录 ----------
if ($oldExe -and (Test-Path -LiteralPath $oldExe)) {
    $oldDir = (Split-Path -Parent $oldExe).TrimEnd('\')
    if ($oldDir -ne $InstallDir) {
        $safeToDelete = ($RemoveOld -and $launched -and ((Split-Path -Leaf $oldDir) -like '*MacUI*'))
        if ($safeToDelete) {
            Write-Step "删除旧安装目录：$oldDir"
            Remove-Item -LiteralPath $oldDir -Recurse -Force
        } else {
            Write-Host "旧安装目录仍保留：$oldDir"
            Write-Host "（确认新版运行正常后，可加 -RemoveOld 重新执行一次来清理）"
        }
    }
}

Write-Host ''
Write-Host "安装完成：$InstallDir"
Write-Host '卸载：删掉该目录，再删掉注册表 HKCU\Software\Microsoft\Windows\CurrentVersion\Run 下的 MacUI 与开始菜单的 MacUI.lnk 即可。'
