# 把刚发布的 InputPlus.exe 装到 D:\software\myself（用户自己的安装位）。
#
# 为什么需要它而不是直接 Copy-Item：
#   · 装的时候 InputPlus **必须已经退出**（进程占着 exe，覆盖会失败）；
#   · 用户那份是**提权**运行的，普通权限的 shell 连 Stop-Process 都做不到。
# 所以这个脚本只做三件事：等进程退出 → 备份旧 exe → 覆盖 → 启动新的。
#
# 用法（管理员 PowerShell）：
#   powershell -ExecutionPolicy Bypass -File tools\install-to-myself.ps1 -SourceExe "dist\release-<版本>\InputPlus.exe"
#   不给 -SourceExe 也可以：会去 dist\ / dist-native\ / artifacts\ 下找版本号最高的那个
#   （**不含** src\InputPlus\bin\Release —— 那里是 apphost + 同名 DLL，不是单文件产物）。
#
# ★ 版本守卫（2026-12-10，B-01）：**每一份 exe 都必须和 src\InputPlus\InputPlus.csproj 的
#   <Version> 完全一致**，落位前查源、落位后再查目标，任何一次不等都直接 throw。
#   为什么加这条：以前默认源写死 dist\InputPlus.exe，实测那一份是 v1.7.96，而部署位是
#   v1.7.128 —— 直接跑一次就会把用户环境**静默倒回 32 个版本**（没有报错，程序照跑）。
#   现在宁可什么都不做，也不许降级落位。
#
# 加 -Kill 会先尝试结束进程（只有在管理员上下文里才可能成功）。

param(
    [string]$InstallDir = "D:\software\myself",
    [string]$SourceExe = "",
    [switch]$Kill,
    # 允许"有意装旧版"（例如回滚验证）。默认不允许 —— 见下面的版本守卫。
    [switch]$AllowVersionMismatch
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)

# ───────────────────────── 版本工具 ─────────────────────────

# "1.7.128" / "1.7.128.0" / "1.7.128.0 (abc)" → [Version]（缺的段补 0，非数字返回 $null）
function Convert-ToVersion([string]$s) {
    if ([string]::IsNullOrWhiteSpace($s)) { return $null }
    if ($s.Trim() -match '^(\d+)\.(\d+)(?:\.(\d+))?(?:\.(\d+))?') {
        $a = [int]$Matches[1]
        $b = [int]$Matches[2]
        $c = if ($Matches[3]) { [int]$Matches[3] } else { 0 }
        $d = if ($Matches[4]) { [int]$Matches[4] } else { 0 }
        return [System.Version]::new($a, $b, $c, $d)
    }
    return $null
}

function Get-FileVersion([string]$path) {
    if (-not (Test-Path -LiteralPath $path)) { return $null }
    return Convert-ToVersion (Get-Item -LiteralPath $path).VersionInfo.FileVersion
}

# csproj 的 <Version> 是这条链上唯一的真值来源
$csprojPath = Join-Path $root "src\InputPlus\InputPlus.csproj"
if (-not (Test-Path -LiteralPath $csprojPath)) { throw "找不到 csproj：$csprojPath" }
$csprojXml = [xml](Get-Content -Raw -LiteralPath $csprojPath)
$expectedText = $null
foreach ($pg in $csprojXml.Project.PropertyGroup) {
    if ($pg.Version) { $expectedText = [string]$pg.Version }
}
$expected = Convert-ToVersion $expectedText
if ($null -eq $expected) { throw "csproj 里没有可解析的 <Version>：'$expectedText'（$csprojPath）" }
Write-Host "csproj 期望版本：$expected"

# ───────────────────────── 选源 ─────────────────────────

if ([string]::IsNullOrEmpty($SourceExe)) {
    # 默认不再指向 dist\InputPlus.exe（那是个 32 个版本前的残留）。
    # 只扫**真正的发布产物目录**，取"版本号最高者"；版本相同则先出现的优先
    # （dist-native > dist > artifacts）。
    #
    # ★ 绝不能扫 src\InputPlus\bin\Release：2026-12-10 实测那里的 InputPlus.exe 只有
    # 215,040 字节 —— `dotnet build -c Release` 产出的是 apphost（真正的代码在同目录的
    # InputPlus.dll 里），`PublishSingleFile` 只在 `dotnet publish` 时才生效。它**有**
    # FileVersion 而且通常是最新的（刚构建完），于是"取最高版本"会选中它，版本守卫也
    # 查得过去 —— 落位后部署位就变成一个没有 DLL 的 210 KB 壳子，双击无反应，
    # 而日志显示"已落位 1.7.128"。比选中旧版 exe 严重得多（旧版至少能跑）。
    # 下面还有两道源守卫（结构性：同目录有 InputPlus.dll → 拒；兜底：< 8 MiB → 拒），
    # 防止同类东西从别的目录混进来。
    $searchRoots = @("dist-native", "dist", "artifacts")
    $candidates = @()
    foreach ($d in $searchRoots) {
        $full = Join-Path $root $d
        if (-not (Test-Path -LiteralPath $full)) { continue }
        Write-Host "扫描 $d …"
        $candidates += Get-ChildItem -LiteralPath $full -Filter "InputPlus.exe" -File -Recurse -ErrorAction SilentlyContinue
    }
    if ($candidates.Count -eq 0) {
        throw "没有指定 -SourceExe，也没在 dist-native/dist/artifacts 下找到 InputPlus.exe。请显式传 -SourceExe。"
    }
    $best = $null
    $bestVer = $null
    foreach ($c in $candidates) {
        $v = Convert-ToVersion $c.VersionInfo.FileVersion
        if ($null -eq $v) { continue }
        if ($null -eq $bestVer -or $v -gt $bestVer) { $bestVer = $v; $best = $c }
    }
    if ($null -eq $best) { throw "候选里没有一份能读出 FileVersion，请显式传 -SourceExe。" }
    $SourceExe = $best.FullName
    Write-Host "未指定 -SourceExe → 自动选了候选里版本最高的：$SourceExe（$bestVer）"
}
elseif (-not [System.IO.Path]::IsPathRooted($SourceExe)) {
    # 相对路径按仓库根解释，别依赖当前工作目录
    $SourceExe = Join-Path $root $SourceExe
}

if (-not (Test-Path -LiteralPath $SourceExe)) { throw "找不到发布产物：$SourceExe" }

# ─────────────── 结构性守卫：同目录有没有同名 InputPlus.dll ───────────────
# 这是**不变量**，不是概率判断：`InputPlus.csproj` 里 PublishSingleFile=true +
# IncludeNativeLibrariesForSelfExtract=true，单文件发布结构上就不会在 exe 旁边留下
# InputPlus.dll。反过来，只要同目录还有 InputPlus.dll，就说明**代码没打进 exe**
# （`dotnet build -c Release` 产出的就是 apphost + 同名 dll 这种形态，exe 只有 215,040 字节）。
# 把它单独拷进部署位 = 双击没有任何反应，而版本守卫会放行（FileVersion 完全正常）。
#
# 为什么这条比体积强硬：体积是经验值（N-13：将来裁剪/压缩让单文件变小就会误杀），
# 而"旁边有没有同名 dll"是发布形态的结构事实，exe 多大都改不了它。
#
# 另外：不需要给 exe 加 "+publish" 之类的出处后缀（csproj 已刻意关掉源码后缀），
# 因为**发布目录自带声明** —— `dist\1.7.x\` 里有 manifest.json / SHA256SUMS.txt，
# dotnet build 的输出目录里没有这两样。真要机器可读的出处，读它们即可。
$sibling = Join-Path (Split-Path -Parent $SourceExe) "InputPlus.dll"
if (Test-Path -LiteralPath $sibling) {
    throw @"
源 exe 旁边还有同名的 InputPlus.dll，**这不是单文件发布产物**：
  exe：    $SourceExe
  同目录： $sibling
有它 = 程序代码没打进 exe（`dotnet build` 的输出就是这种形态），单独拷进部署位
双击不会有任何反应。单文件发布（PublishSingleFile）结构上不会留下这个 dll。
"@
}

# ───────────────────────── 体积守卫（兜底） ─────────────────────────
# 上面那条挡的是"apphost + 同名 dll"这一整类；这一条只做兜底：挡住**截断的、空壳的、
# 测试桩**这类既没有同名 dll、又明显不是单文件产物的东西（实测单文件产物 12.7–19.6 MB）。
# 它是经验值，将来若因裁剪/压缩让单文件变小，只需调这里，主判据（结构性）不受影响。
# 对**自动扫描的候选**和**显式 -SourceExe** 一律生效，且**不留绕过开关** ——
# 自助安装工具里不存在"确实想装一个 210 KB 单文件 exe"这种场景。
$MinExeBytes = 8MB
$srcBytes = (Get-Item -LiteralPath $SourceExe).Length
if ($srcBytes -lt $MinExeBytes) {
    throw @"
源 exe 只有 $srcBytes 字节（下限 $MinExeBytes），**这不是单文件发布产物**：
  $SourceExe
单文件产物只出现在 dotnet publish / PublishSingleFile 的输出里（dist\1.x.y\ 等）。
自检桩、测试桩、截断的拷贝同样不该装进部署位。
"@
}

$target = Join-Path $InstallDir "InputPlus.exe"
if (-not (Test-Path -LiteralPath $target)) { throw "找不到安装位置：$target" }

# ───────────────────────── 版本守卫（落位前） ─────────────────────────

$srcVer = Get-FileVersion $SourceExe
$dstVer = Get-FileVersion $target
Write-Host "源：$SourceExe  $((Get-Item -LiteralPath $SourceExe).Length) 字节  版本 $srcVer"
Write-Host "部署位：$target  版本 $dstVer"

if ($null -eq $srcVer) {
    throw "读不出源 exe 的 FileVersion：$SourceExe —— 拒绝落位（可能不是完整的发布产物）。"
}
if ($srcVer -ne $expected) {
    $msg = @"
源 exe 的版本与 csproj 不一致，**拒绝落位**（宁可不动，也不许把部署位改成别的版本）。
  源：    $SourceExe  → $srcVer
  csproj：$csprojPath → $expected
如果你确认这是有意的（例如回滚验证），加 -AllowVersionMismatch 再跑一次。
"@
    if ($AllowVersionMismatch) {
        Write-Warning $msg
    } else {
        throw $msg
    }
}
if ($AllowVersionMismatch -and ($dstVer -ne $srcVer)) {
    Write-Warning "注意：这是一次版本变更的落位（$dstVer → $srcVer）。"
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
Copy-Item $target $backup -ErrorAction Stop   # 备份失败必须中止：没有备份就没有回滚
Write-Host "旧 exe 已备份：$backup"

# 落位本身也要防"半截 exe"：直接 Copy-Item 覆盖 $target 时，若写到一半失败
# （磁盘满 / 杀软锁 / 目标被占用后才释放），部署位会留下一个**不完整的主程序**，
# 而下面的版本守卫防的是"版本不对"，防不了"文件不完整"。
# 与产品自己的更新链同一手法（UpdateService.cs：先写 .new → File.Copy → File.Move），
# 把失败模式从"可能是半截"降级为"要么旧、要么新"。
$staged = "$target.new"
try {
    Copy-Item $SourceExe $staged -Force -ErrorAction Stop
    Move-Item $staged $target -Force -ErrorAction Stop   # 同卷 → 改名，不重写数据
} catch {
    Remove-Item $staged -Force -ErrorAction SilentlyContinue
    throw
}

# ───────────────────────── 版本守卫（落位后） ─────────────────────────

$now = Get-Item -LiteralPath $target
$newVer = Convert-ToVersion $now.VersionInfo.FileVersion
Write-Host "已覆盖：$target  $($now.Length) 字节  $($now.LastWriteTime)  版本 $newVer"

if ($newVer -ne $expected) {
    # 落位后才发现不对 —— 文件已经换过了，必须报错而不是继续启动。
    # 失败即复原：这条守卫的目的就是"不许停在错版本"，不能把回滚留给用户手工做
    # （大多数人只会看第一行报错，然后拿一个错版本继续用）。
    # 复原本身失败（目标被占用/权限）只警告 —— 不能用"文件被占用"的二次异常
    # 盖住"版本不一致"这个真正原因。
    try {
        # 顶部已设 `$ErrorActionPreference = 'Stop'`（:28），所以这里的 `-ErrorAction Stop`
        # 是**防御性标注**、不是当前行为的必需品：Copy-Item 的错误本身是非终止类型，
        # 现在是靠全局偏好升成终止才进得了 catch。
        # 留着它的理由：若有人删掉 :28，或把这段搬进别的脚本/函数作用域（局部偏好可能
        # 被覆盖成 Continue），它就会退化成"打一行红字、随即照常打印『已自动复原』"——
        # 那是比不做复原更糟的假话。
        Copy-Item $backup $target -Force -ErrorAction Stop
        Write-Warning "已自动复原：$target ← $backup（版本 $dstVer）"
    } catch {
        Write-Warning "自动复原失败（$($_.Exception.Message)）：请手工把 $backup 复制回 $target"
    }
    throw @"
落位后校验失败：$target 的版本是 $newVer，与 csproj 的 $expected 不一致。
旧 exe 备份在：$backup
请用 -SourceExe 重新指定一份正确的产物，或手工把备份复制回去。
"@
}

Start-Process -FilePath $target -WorkingDirectory $InstallDir
Write-Host "已启动。首次进菜单看一眼：悬停是否展开二级、点目录是否直接开资源管理器。"
