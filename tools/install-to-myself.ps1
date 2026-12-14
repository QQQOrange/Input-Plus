# 把刚发布的 dist\<版本>\InputPlus.exe 装到 D:\software\myself（用户自己的安装位）。
#
# 为什么需要它而不是直接 Copy-Item：
#   · 装的时候 InputPlus **必须已经退出**（进程占着 exe，覆盖会失败）；
#   · 用户那份是**提权**运行的，普通权限的 shell 连 Stop-Process 都做不到。
# 所以这个脚本只做三件事：等进程退出 → 备份旧 exe → 覆盖 → 启动新的。
#
# 用法（管理员 PowerShell）：
#   powershell -ExecutionPolicy Bypass -File tools\install-to-myself.ps1
#   powershell -ExecutionPolicy Bypass -File tools\install-to-myself.ps1 -SourceExe "dist\1.9.6\InputPlus.exe"
#
# 不给 -SourceExe 时，按 src\InputPlus\InputPlus.csproj 的 <Version> 推 dist\<版本>\InputPlus.exe；
# 推断不出来、或那份文件不存在，就抛错让人显式指定 —— **绝不**回落到 dist\InputPlus.exe
# （那是 1.7.96 的早期遗留：手滑不带参数跑一次就把安装位降级，而脚本照样打印"已启动"）。
#
# 加 -Kill 会先尝试结束进程（只有在管理员上下文里才可能成功）。
# 源版本低于目标版本（降级）时必须显式加 -AllowDowngrade。

param(
    [string]$InstallDir = "D:\software\myself",
    [string]$SourceExe = "",
    [switch]$Kill,
    [switch]$AllowDowngrade,
    # 安装目录里保留几份旧 exe 备份（默认 2）。见下面备份段：以前只拷贝不清理。
    [int]$KeepBackups = 2
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
if ([string]::IsNullOrEmpty($SourceExe)) {
    # 默认值必须跟着 csproj 的版本走。这里曾经写死 dist\InputPlus.exe，而那份是 1.7.96
    # 的早期遗留 —— 谁手滑不带参数跑一次，安装位就静默降级，脚本还照样打印"已启动"。
    $csproj = Join-Path $root "src\InputPlus\InputPlus.csproj"
    if (-not (Test-Path $csproj)) {
        throw "没给 -SourceExe，且找不到工程文件 $csproj，无法推断要部署哪个版本。请显式指定：-SourceExe ""dist\<版本>\InputPlus.exe"""
    }
    $version = ""
    foreach ($m in [regex]::Matches([System.IO.File]::ReadAllText($csproj), '<Version>([^<]+)</Version>')) {
        $version = $m.Groups[1].Value.Trim()
        break
    }
    if ([string]::IsNullOrEmpty($version)) {
        throw "没给 -SourceExe，且 csproj 里抓不到 <Version>，无法推断要部署哪个版本。请显式指定：-SourceExe ""dist\<版本>\InputPlus.exe"""
    }
    $SourceExe = Join-Path $root ("dist\{0}\InputPlus.exe" -f $version)
    if (-not (Test-Path $SourceExe)) {
        throw ("没给 -SourceExe，按 csproj 版本 {0} 推出 {1}，但该文件不存在（先跑 tools\release.ps1）。或用 -SourceExe 显式指定。" -f $version, $SourceExe)
    }
}

if (-not (Test-Path $SourceExe)) { throw "找不到发布产物：$SourceExe（先 dotnet publish -o dist）" }
$target = Join-Path $InstallDir "InputPlus.exe"
if (-not (Test-Path $target)) { throw "找不到安装位置：$target" }

$srcSize = (Get-Item $SourceExe).Length
$srcTime = (Get-Item $SourceExe).LastWriteTime
$srcVersion = (Get-Item $SourceExe).VersionInfo.FileVersion
Write-Host "源：$SourceExe  $srcSize 字节  $srcTime"

# 版本并排打出来：这是在升级还是在降级，一眼能看出来 —— 别指望"已启动"那一行。
$dstVersion = (Get-Item $target).VersionInfo.FileVersion
Write-Host "版本核对：源 $srcVersion → 目标 $dstVersion"

$srcVer = [version]"0.0"
$dstVer = [version]"0.0"
if ([version]::TryParse($srcVersion, [ref]$srcVer) -and [version]::TryParse($dstVersion, [ref]$dstVer)) {
    if ($srcVer -lt $dstVer -and -not $AllowDowngrade) {
        throw ("源版本 {0} 低于目标版本 {1}：这会把安装位降级。确认要降级就加 -AllowDowngrade。" -f $srcVersion, $dstVersion)
    }
}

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

# 只留最近 $KeepBackups 份备份（默认 2）：
# 以前这里只拷贝、不清理，安装目录里累积了 14 份、共 280 MB 的旧 exe
# （2026-12-14 实测：InputPlus.exe.1.9.17.bak … 1.9.27.bak + 3 份 .bak-时间戳）。
# 每份 ~20 MB，且**永远用不到**——真正要回滚只会用最近那一份。
# 保留 2 份的理由：一份给"刚覆盖失败"回滚，一份给"上一版也不好用"。
$stale = @(Get-ChildItem -LiteralPath $InstallDir -Filter 'InputPlus.exe*.bak*' -File -ErrorAction SilentlyContinue |
    Sort-Object CreationTime -Descending |
    Select-Object -Skip $KeepBackups)
foreach ($f in $stale) {
    try {
        Remove-Item -LiteralPath $f.FullName -Force -ErrorAction Stop
        Write-Host ("清理旧备份：{0}（{1:N1} MB）" -f $f.Name, ($f.Length / 1MB))
    } catch {
        Write-Host ("旧备份删不掉（可能在用）：{0}" -f $f.Name)
    }
}

Copy-Item $SourceExe $target -Force
$now = Get-Item $target
Write-Host "已覆盖：$target  $($now.Length) 字节  $($now.LastWriteTime)  版本 $($now.VersionInfo.FileVersion)"

Start-Process -FilePath $target -WorkingDirectory $InstallDir
Write-Host "已启动。首次进菜单看一眼：悬停是否展开二级、点目录是否直接开资源管理器。"
