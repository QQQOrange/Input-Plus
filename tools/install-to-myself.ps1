# 把刚发布的 dist\InputPlus.exe 装到 D:\software\myself（用户自己的安装位）。
#
# 为什么需要它而不是直接 Copy-Item：
#   · 装的时候 InputPlus **必须已经退出**（进程占着 exe，覆盖会失败）；
#   · 用户那份是**提权**运行的，普通权限的 shell 连 Stop-Process 都做不到。
# 所以这个脚本只做三件事：等进程退出 → 备份旧 exe → 覆盖 → 启动新的。
#
# 用法（管理员 PowerShell）：
#   powershell -ExecutionPolicy Bypass -File tools\install-to-myself.ps1
#
# 加 -Kill 会先尝试结束进程（只有在管理员上下文里才可能成功）。

param(
    [string]$InstallDir = "D:\software\myself",
    [string]$SourceExe = "",
    [switch]$Kill
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
if ([string]::IsNullOrEmpty($SourceExe)) { $SourceExe = Join-Path $root "dist\InputPlus.exe" }

if (-not (Test-Path $SourceExe)) { throw "找不到发布产物：$SourceExe（先 dotnet publish -o dist）" }
$target = Join-Path $InstallDir "InputPlus.exe"
if (-not (Test-Path $target)) { throw "找不到安装位置：$target" }

$srcSize = (Get-Item $SourceExe).Length
$srcTime = (Get-Item $SourceExe).LastWriteTime
Write-Host "源：$SourceExe  $srcSize 字节  $srcTime"

if ($Kill) {
    Get-Process InputPlus -ErrorAction SilentlyContinue | ForEach-Object {
        try { Stop-Process -Id $_.Id -Force; Write-Host "已结束 $($_.Id)" } catch { Write-Host "结束 $($_.Id) 失败：$($_.Exception.Message)" }
    }
}

# 等进程真的退出（最多 60 秒）
for ($i = 0; $i -lt 120; $i++) {
    $alive = Get-Process InputPlus -ErrorAction SilentlyContinue
    if (-not $alive) { break }
    if ($i -eq 0) { Write-Host "等 InputPlus 退出（托盘 → 退出，或 Ctrl+Q 手势）…" }
    Start-Sleep -Milliseconds 500
}
if (Get-Process InputPlus -ErrorAction SilentlyContinue) { throw "InputPlus 还在跑，没能覆盖。先在托盘里退出它，或管理员身份加 -Kill。" }

$backup = Join-Path $InstallDir ("InputPlus.exe.bak-" + (Get-Date -Format "yyyyMMdd-HHmmss"))
Copy-Item $target $backup
Write-Host "旧 exe 已备份：$backup"

Copy-Item $SourceExe $target -Force
$now = Get-Item $target
Write-Host "已覆盖：$target  $($now.Length) 字节  $($now.LastWriteTime)  版本 $($now.VersionInfo.FileVersion)"

Start-Process -FilePath $target -WorkingDirectory $InstallDir
Write-Host "已启动。首次进菜单看一眼：悬停是否展开二级、点目录是否直接开资源管理器。"
