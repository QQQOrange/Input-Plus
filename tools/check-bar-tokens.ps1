<#
.SYNOPSIS
    「四块表面共用一层令牌」的守卫（v1.8.16 / 设计 N12 / PRD P0-6）。

.DESCRIPTION
    横条、更多引擎面板、网格页、右键菜单与浮层这四块表面，颜色 / 字号 / 圆角
    只允许有一个来源：

        · 随主题变的颜色        → Theme/Light.xaml、Theme/Dark.xaml
        · 与主题无关的尺寸字号  → Theme/Controls.xaml
        · XAML 表达不了的       → Core/Bar/BarTokens.cs（时长、缓动、布局算式）

    四档口径（默认档是"本次新增"，`-Surfaces` 才是 P0-6 的验收口径）：

      （默认）    本次整体重写的两个 XAML 整文件 + 其余 XAML 的 git diff `+` 行
      -Surfaces   四块表面涉及的 6 个 XAML 整文件 —— 存量的字面值也必须为 0
      -All        整仓盘点（含历史遗留，会红，只用来出清单）
      -Keys       资源键完整性：凡是 `{StaticResource}` / `{DynamicResource}` 引用到的键，
                  必须在某个 XAML 的 `x:Key` 里定义过

    三个模式：
        FontSize="数字"         → Size.Caption / Size.BodySmall …
        #RRGGBB / #AARRGGBB     → Brush.*（Light/Dark 各一份）
        CornerRadius="数字"      → Radius.Cell / Radius.Panel / Radius.Pill

    注释里的示例不算命中：脚本先把 <!-- ... --> 整段替换成空格（保留行号）再匹配。

    ## 为什么 git 的输出要落文件、还要数一遍（v1.8.16 第二轮）

    PowerShell 5.1 用**控制台代码页**（本机是 936/GBK）解码子进程的 stdout，
    而 git 吐的是 UTF-8。中文注释行的字节被 GBK 解成别的字符后，**换行可能被吃掉**，
    于是两行合成一行 —— 结果是"新增行"被少数，本来该报的违规**没被扫到**。

    QA 实测过这个假绿：`Theme/Light.xaml` 的 14 条新增行只认出 12 条，
    `Light.xaml:113` 的 `Brush.KindHotkeyBg` 从来没进过扫描器。

    所以这里做两件事，缺一不可：

      ① `git diff --output=<临时文件>`：git 的字节**直接落盘**，完全不经过控制台编码；
         读的时候显式按 UTF-8 解。
      ② **自校验**：解析出的 `+` 行数必须等于 `git diff --numstat` 报的新增行数
         （numstat 是"数字 + 制表符 + 路径"，数字部分 ASCII，解码无风险）。
         对不上就 exit 3 —— 让"漏行"变成响亮的失败，而不是安静地打印 0 处。

.PARAMETER Surfaces
    四块表面 6 个 XAML 整文件扫描：要求 0 处。这是 P0-6 的验收口径。

.PARAMETER All
    整仓全量扫描（含既有行）。盘点用，不是验收口径 —— 改造前它就该是红的。

.PARAMETER NoExempt
    连令牌定义文件（Theme/*.xaml）也一起查。默认豁免：那三个文件就是字面值唯一的家。

.PARAMETER Keys
    资源键完整性检查（可与其它档同时给）。

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File tools/check-bar-tokens.ps1

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File tools/check-bar-tokens.ps1 -Surfaces

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File tools/check-bar-tokens.ps1 -NoExempt
#>
[CmdletBinding()]
param(
    [switch]$Surfaces,
    [switch]$All,
    [switch]$NoExempt,
    [switch]$Keys
)

<#
    'Continue' 而不是 'Stop'：这个脚本要调 git，而 git 往 stderr 写一句
    "LF will be replaced by CRLF" 之类的 warning 时，在 'Stop' 下会被包成
    NativeCommandError 直接终止脚本 —— 守卫脚本不该被一句换行提示打断。
    真正的失败路径下面都显式判了 $LASTEXITCODE。
#>
$ErrorActionPreference = 'Continue'

# ── 0. 控制台编码 ──
# PS 5.1 默认用 ANSI 代码页解子进程输出，而 git 是 UTF-8。这一行是兜底：
# 即使某次 git 调用没走 --output（比如老版本 git），中文也不会被解成乱码。
try { [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false) } catch { }
try { $OutputEncoding = New-Object System.Text.UTF8Encoding($false) } catch { }

# ── 定位仓库根 ──
$here = $PSScriptRoot
if ([string]::IsNullOrEmpty($here)) { $here = Split-Path -Parent $MyInvocation.MyCommand.Path }
$root = Split-Path -Parent $here

# ── 规则表 ──
# 一行最多报一条：同一个属性上写 3 个数字也只该修一次。
$patterns = @(
    [pscustomobject]@{
        Name  = '字号硬编码'
        Regex = 'FontSize\s*=\s*"[0-9]'
        Hint  = 'Size.Caption / Size.BodySmall'
    },
    [pscustomobject]@{
        Name  = '颜色硬编码'
        Regex = '#[0-9A-Fa-f]{6,8}'
        Hint  = 'Brush.*（Light/Dark 各一份）'
    },
    [pscustomobject]@{
        Name  = '圆角硬编码'
        Regex = 'CornerRadius\s*=\s*"[0-9]'
        Hint  = 'Radius.Cell / Radius.Panel / Radius.Pill'
    }
)

# ── 本次完全拥有（整文件必须 0 命中）──
$ownedFiles = @(
    'src/InputPlus/UI/Windows/BarGridWindow.xaml',
    'src/InputPlus/UI/Controls/BarCellTile.xaml'
)

# ── 四块表面的存量文件（-Surfaces 档整文件必须 0 命中）──
# 前两个是"本次拥有"的，后四个是"存量但属于这四块表面"的。
$surfaceFiles = @(
    'src/InputPlus/UI/Windows/BarGridWindow.xaml',
    'src/InputPlus/UI/Controls/BarCellTile.xaml',
    'src/InputPlus/UI/Windows/SelectionBarWindow.xaml',
    'src/InputPlus/UI/Windows/GridPagesWindow.xaml',
    'src/InputPlus/UI/Windows/GestureMenuWindow.xaml',
    'src/InputPlus/UI/Windows/GestureMenusWindow.xaml'
)

# ── 字面值唯一合法的家 ──
$tokenFiles = @(
    'src/InputPlus/Theme/Light.xaml',
    'src/InputPlus/Theme/Dark.xaml',
    'src/InputPlus/Theme/Controls.xaml'
)

$hits = New-Object System.Collections.Generic.List[object]
$marginHits = New-Object System.Collections.Generic.List[object]
$scannedFiles = 0
$scannedLines = 0

<#
    读文件，并把 XML 注释整段替换成等长空格。

    为什么不留着注释：这两个文件的注释里就写着 `FontSize="数字"` 这样的反例
    （告诉后来人"别这么写"），照原样扫会把说明书本身当成违规。
    替换成空格而不是删行，是为了让报出来的行号仍然对得上编辑器。
#>
function Read-CleanLines {
    param([string]$Path)

    $text = [System.IO.File]::ReadAllText($Path)
    $lines = $text -split "`r?`n"
    $clean = New-Object System.Collections.Generic.List[string]
    $inComment = $false

    foreach ($line in $lines) {
        $chars = $line.ToCharArray()
        for ($i = 0; $i -lt $chars.Length; $i++) {
            if ($inComment) {
                if ($i + 2 -lt $chars.Length -and
                    $chars[$i] -eq '-' -and $chars[$i + 1] -eq '-' -and $chars[$i + 2] -eq '>') {
                    $chars[$i] = ' '; $chars[$i + 1] = ' '; $chars[$i + 2] = ' '
                    $inComment = $false
                    $i += 2
                } else {
                    $chars[$i] = ' '
                }
            } elseif ($i + 3 -lt $chars.Length -and
                      $chars[$i] -eq '<' -and $chars[$i + 1] -eq '!' -and
                      $chars[$i + 2] -eq '-' -and $chars[$i + 3] -eq '-') {
                $chars[$i] = ' '; $chars[$i + 1] = ' '; $chars[$i + 2] = ' '; $chars[$i + 3] = ' '
                $inComment = $true
                $i += 3
            }
        }
        $clean.Add(($chars -join ''))
    }

    <#
        返回类型写死 [string[]] —— **不要**改回 `return ,$clean`。

        `,` 会把 List 包成"单元素数组"，调用方拿到的是 System.Object[]（里面装着
        一个 List）。症状极其隐蔽：
          · `$clean.Length` 变成 1（不是行数）；
          · `$clean[0]` 是一个 List，不是一行文本；
          · `[regex]::Matches($clean[0], ...)` 把 List 转成它的类型名去匹配 → 0 命中；
          · `$clean[$i].Trim()` / 字符串比较会抛「0 与 System.Object[] 比较」，
            而 $ErrorActionPreference='Continue' 会把它打成一句红字然后**继续往下跑**。
        结果就是 -Keys 档永远报「引用 0 处 / ok 没有悬空键」——不是没检出，是压根没扫。
        v1.8.16 第三轮 QA 抓到的就是这个（它还顺带证明：一个吞异常的检查等于没有检查）。
    #>
    return [string[]]$clean.ToArray()
}

<# 单行匹配：命中就记一条（一行只记一条）。 #>
function Test-OneLine {
    param(
        [string]$RelPath,
        [string]$Text,
        [int]$LineNumber,
        $Sink
    )

    foreach ($p in $patterns) {
        if ($Text -match $p.Regex) {
            $Sink.Add([pscustomobject]@{
                    File = $RelPath
                    Line = $LineNumber
                    Rule = $p.Name
                    Hint = $p.Hint
                    Text = $Text.Trim()
                })
            return
        }
    }
}

<#
    Margin 单独一档，**只报不判**。

    理由：Margin 是相对布局（`0,14,0,0` 说的是"和上一个兄弟差 14"），不是可枚举的
    设计量。把它抽成命名资源会造出几十个一次性的 Space.N —— 那不是"一处来源"，
    只是把数字换了个地方堆放。真正该收敛的三类是颜色 / 字号 / 圆角：
    它们有明确的语义档位（主文/次文/标题、强调/危险/描边），Margin 没有。

    例外：`BarCellTile` 的角标内边距对应 C# 的 BarTokens.Badge.Top/Right，那是真令牌，
    已经换成 `Bar.Badge.Margin` / `Bar.Badge.TextMargin` 两个 Thickness 资源。
#>
function Test-MarginLine {
    param([string]$RelPath, [string]$Text, [int]$LineNumber)

    if ($Text -match 'Margin\s*=\s*"\s*[0-9]') {
        $marginHits.Add([pscustomobject]@{
                File = $RelPath
                Line = $LineNumber
                Text = $Text.Trim()
            })
    }
}

<#
    扫一片行。

    $Only 为 $null → 整文件；否则只扫给的这些行号（1 基）。
    顺带把 Margin 的字面值收进"提示"清单（不计入 exit code）。
#>
function Test-Slice {
    param(
        [string]$RelPath,
        [string[]]$Clean,
        [int[]]$Only,
        $Sink
    )

    if ($null -eq $Only) {
        for ($i = 0; $i -lt $Clean.Length; $i++) {
            Test-OneLine -RelPath $RelPath -Text $Clean[$i] -LineNumber ($i + 1) -Sink $Sink
            Test-MarginLine -RelPath $RelPath -Text $Clean[$i] -LineNumber ($i + 1)
        }
    } else {
        foreach ($n in $Only) {
            if ($n -lt 1 -or $n -gt $Clean.Length) { continue }
            Test-OneLine -RelPath $RelPath -Text $Clean[$n - 1] -LineNumber $n -Sink $Sink
            Test-MarginLine -RelPath $RelPath -Text $Clean[$n - 1] -LineNumber $n
        }
    }
}

<# 把仓库里的相对路径统一成 Windows 绝对路径。 #>
function Resolve-RepoPath {
    param([string]$RelPath)
    return (Join-Path $root ($RelPath -replace '/', '\'))
}

<#
    读 git 的文本输出 —— **不经过管道解码**。

    做法是让 git 自己把字节写到临时文件（`--output=<file>`，git 2.30+），
    再用 UTF-8 显式读回来。这样中文注释行不会被控制台代码页折断。

    老版本 git 没有 --output 时退回管道捕获（此时靠入口那行 OutputEncoding 兜底）。

    ## `--output` 必须插在 `--` **之前**（v1.8.16 第二轮，已踩过的坑）

    `git diff -U0 -- *.xaml --output=C:\tmp\x` 里，`--output=...` 落在 `--` 之后，
    git 会把它当成 **pathspec**（"请 diff 这个叫 --output=... 的文件"）：
    结果是**空输出 + exit 0**。空输出意味着 0 行新增、0 处命中，
    而 numstat 那一侧也会同样被加成 pathspec，于是"0 == 0 ✓"自校验也跟着失效
    —— 这跟编码 bug 是同一类假绿，只是换了个地方。

    所以这里显式找 `--` 的位置，把选项插到它前面；没有 `--` 时直接追加。
#>
function Invoke-GitText {
    param([string[]]$GitArgs)

    $tmp = [System.IO.Path]::GetTempFileName()
    try {
        # 找第一个 '--' 分隔符的位置；选项必须插在它前面，否则会被当成 pathspec。
        $sep = -1
        for ($i = 0; $i -lt $GitArgs.Length; $i++) {
            if ($GitArgs[$i] -eq '--') { $sep = $i; break }
        }

        $withOutput = New-Object System.Collections.Generic.List[string]
        for ($i = 0; $i -lt $GitArgs.Length; $i++) {
            if ($i -eq $sep) { $withOutput.Add('--output=' + $tmp) }
            $withOutput.Add($GitArgs[$i])
        }
        if ($sep -lt 0) { $withOutput.Add('--output=' + $tmp) }

        & git -C $root -c core.quotepath=false @withOutput 2>$null | Out-Null
        if ($LASTEXITCODE -ne 0) {
            $text = & git -C $root -c core.quotepath=false @GitArgs 2>$null | Out-String
            if ($LASTEXITCODE -ne 0) { return $null }
            return $text
        }
        return [System.IO.File]::ReadAllText($tmp, (New-Object System.Text.UTF8Encoding($false)))
    } catch {
        return $null
    } finally {
        if (Test-Path -LiteralPath $tmp) { Remove-Item -LiteralPath $tmp -Force -ErrorAction SilentlyContinue }
    }
}

Write-Host '== check-bar-tokens.ps1 · 四块表面共用一层令牌（v1.8.16 / N12 / P0-6）=='
Write-Host "根目录: $root"

$git = Get-Command git -ErrorAction SilentlyContinue
$gitOk = $null -ne $git
if ($gitOk) {
    & git -C $root rev-parse --is-inside-work-tree 2>$null | Out-Null
    if ($LASTEXITCODE -ne 0) { $gitOk = $false }
}

$mode = 'diff'
if ($Surfaces) { $mode = 'surfaces' }
elseif ($All) { $mode = 'all' }

if ($mode -eq 'surfaces') { Write-Host '[模式] -Surfaces（四块表面 6 个 XAML 整文件）' }
elseif ($mode -eq 'all') { Write-Host '[模式] -All（整仓盘点，含历史遗留）' }
else { Write-Host '[模式] 默认（本次重写的整文件 + git diff 新增行）' }
Write-Host ''

# ══════════════ 第一档：整文件 ══════════════

$wholeFiles = @()
if ($mode -eq 'surfaces') { $wholeFiles = $surfaceFiles }
elseif ($mode -eq 'all') {
    $wholeFiles = @(Get-ChildItem -LiteralPath (Join-Path $root 'src\InputPlus') -Recurse -Filter '*.xaml' -File |
        Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' } |
        ForEach-Object { $_.FullName.Substring($root.Length + 1) -replace '\\', '/' })
} else {
    $wholeFiles = $ownedFiles
}

if ($wholeFiles.Count -gt 0) {
    if ($mode -eq 'all') { Write-Host ('[整文件] 全部 XAML {0} 个（含既有行，仅盘点）' -f $wholeFiles.Count) }
    else { Write-Host ('[整文件] {0} 个' -f $wholeFiles.Count) }

    foreach ($rel in $wholeFiles) {
        if ($mode -eq 'all' -and -not $NoExempt -and ($tokenFiles -contains $rel)) { continue }

        $full = Resolve-RepoPath $rel
        if (-not (Test-Path -LiteralPath $full)) {
            Write-Host "  ! 缺文件: $rel" -ForegroundColor Red
            exit 2
        }
        [string[]]$clean = Read-CleanLines -Path $full
        $before = $hits.Count
        Test-Slice -RelPath $rel -Clean $clean -Only $null -Sink $hits
        $scannedFiles++
        $scannedLines += $clean.Count
        $n = $hits.Count - $before
        if ($n -eq 0) {
            Write-Host ("  ok  {0}（{1} 行）" -f $rel, $clean.Count)
        } else {
            Write-Host ("  --  {0}：{1} 处" -f $rel, $n) -ForegroundColor Yellow
        }
    }
    Write-Host ''
}

# ══════════════ 第二档：git diff 新增行 ══════════════

if ($mode -eq 'diff') {
    if (-not $gitOk) {
        Write-Host '  ! 不是 git 仓库或 git 不可用 —— 退回整仓扫描（没有 diff 就没有"既有行豁免"）' -ForegroundColor Yellow
        Write-Host ''
        $allXaml = @(Get-ChildItem -LiteralPath (Join-Path $root 'src\InputPlus') -Recurse -Filter '*.xaml' -File |
            Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' } |
            ForEach-Object { $_.FullName.Substring($root.Length + 1) -replace '\\', '/' })
        foreach ($rel in $allXaml) {
            if ($ownedFiles -contains $rel) { continue }
            if (-not $NoExempt -and ($tokenFiles -contains $rel)) { continue }
            [string[]]$clean = Read-CleanLines -Path (Resolve-RepoPath $rel)
            $before = $hits.Count
            Test-Slice -RelPath $rel -Clean $clean -Only $null -Sink $hits
            $scannedFiles++
            $scannedLines += $clean.Count
            $n = $hits.Count - $before
            if ($n -gt 0) { Write-Host ("  --  {0}：{1} 处" -f $rel, $n) -ForegroundColor Yellow }
        }
        Write-Host ''
    } else {
        $diff = Invoke-GitText -GitArgs @('diff', '-U0', '--', '*.xaml')
        if ($null -eq $diff) {
            Write-Host '  ! git diff 执行失败' -ForegroundColor Red
            exit 2
        }

        $newLines = @{}
        $current = $null
        $lineNo = 0
        $countedAdded = 0

        foreach ($raw in ($diff -split "`r?`n")) {
            if ($raw -like '+++ /dev/null*') { $current = $null; continue }
            if ($raw -like '+++ b/*') { $current = $raw.Substring(6); continue }
            if ($raw -match '^@@ -[0-9]+(?:,[0-9]+)? \+([0-9]+)(?:,[0-9]+)? @@') {
                $lineNo = [int]$Matches[1]
                continue
            }
            if ($null -eq $current) { continue }
            if ($raw.StartsWith('+')) {
                if (-not $newLines.ContainsKey($current)) {
                    $newLines[$current] = New-Object System.Collections.Generic.List[int]
                }
                $newLines[$current].Add($lineNo)
                $lineNo++
                $countedAdded++
            }
        }

        # ── 自校验：解析出的新增行数必须等于 numstat 报的 ──
        # numstat 每一行形如 "12<TAB>0<TAB>path"。用 [regex] 而**不是** -match：
        # 嵌套 -match 会覆盖 $Matches（`$Matches[1] -match '^[0-9]+$'` 一执行，
        # $Matches 就变成内层的结果，外层捕获的 "12" 没了）—— 这会让每个文件的
        # 新增数静默变成 0，正是要防的那类假绿。
        $numstat = Invoke-GitText -GitArgs @('diff', '--numstat', '--', '*.xaml')
        if ($null -eq $numstat) {
            Write-Host '  ! git diff --numstat 执行失败，无法自校验新增行数' -ForegroundColor Red
            exit 3
        }
        $expectedAdded = 0
        $numstatFiles = 0
        foreach ($m in [regex]::Matches($numstat, '(?m)^(\d+)\t(\d+)\t')) {
            $expectedAdded += [int]$m.Groups[1].Value
            $numstatFiles++
        }

        if ($countedAdded -ne $expectedAdded) {
            Write-Host ''
            Write-Host ('  !! 漏行：解析出 {0} 行新增，git --numstat 说是 {1} 行 —— 结果不可信' -f `
                    $countedAdded, $expectedAdded) -ForegroundColor Red
            Write-Host '     多半是 PS 5.1 拿 ANSI 代码页解了 UTF-8（中文行被合并成一行）。' -ForegroundColor Red
            exit 3
        }

        <#
            "0 == 0" 也可能是假绿：如果 `--output` 被放到 `--` 之后（或 git 不认识它），
            diff 和 numstat 会同时变成空输出，自校验就退化成恒真。
            兜底：numstat 一个文件都没解析出来、但工作区确实有 XAML 改动 → 报错。
        #>
        if ($numstatFiles -eq 0) {
            $porcelain = @()
            & git -C $root status --porcelain -- '*.xaml' 2>$null |
                ForEach-Object { if ($_ -match '\S') { $porcelain += $_ } }
            if ($porcelain.Count -gt 0) {
                Write-Host ''
                Write-Host ('  !! git 说没有 XAML 新增行，但工作区有 {0} 个 XAML 改动：' -f $porcelain.Count) -ForegroundColor Red
                Write-Host '     diff/numstat 都是空的 —— 八成是选项位置不对被当成了 pathspec。' -ForegroundColor Red
                foreach ($p in $porcelain) { Write-Host ("       {0}" -f $p.Trim()) -ForegroundColor Red }
                exit 3
            }
        }

        Write-Host ('[新增行] {0} 个文件 / {1} 行新增（numstat 自校验 {1} == {2} ✓）' -f $numstatFiles, $countedAdded, $expectedAdded)
        if (-not $NoExempt) {
            Write-Host ('         豁免令牌定义文件 {0} 个（字面值唯一的家）' -f $tokenFiles.Count)
        }

        # 未跟踪的新文件也是"新增行"——git diff 看不见它们，单独补一轮整文件扫描。
        $untracked = @()
        & git -C $root ls-files --others --exclude-standard -- '*.xaml' 2>$null | ForEach-Object { $untracked += $_ }

        $incremental = New-Object System.Collections.Generic.List[string]
        foreach ($k in $newLines.Keys) { $incremental.Add($k) }
        foreach ($u in $untracked) { if (-not $incremental.Contains($u)) { $incremental.Add($u) } }

        foreach ($rel in ($incremental | Sort-Object)) {
            if ($ownedFiles -contains $rel) { continue }
            if (-not $NoExempt -and ($tokenFiles -contains $rel)) { continue }

            $full = Resolve-RepoPath $rel
            if (-not (Test-Path -LiteralPath $full)) { continue }   # 删掉的文件没有"新增行"可查

            [string[]]$clean = Read-CleanLines -Path $full
            $only = $null
            if ($newLines.ContainsKey($rel)) { $only = @($newLines[$rel]) }

            $before = $hits.Count
            Test-Slice -RelPath $rel -Clean $clean -Only $only -Sink $hits
            $scannedFiles++
            if ($null -ne $only) { $scannedLines += $only.Count } else { $scannedLines += $clean.Count }
            $n = $hits.Count - $before
            if ($n -gt 0) { Write-Host ("  --  {0}：{1} 处" -f $rel, $n) -ForegroundColor Yellow }
        }
        Write-Host ''
    }
}

# ══════════════ 第三档（可选）：资源键完整性 ══════════════

$keyProblems = New-Object System.Collections.Generic.List[object]
$keyDefinedCount = 0
$keyStaticCount = 0
$keyDynamicCount = 0
if ($Keys) {
    Write-Host '[资源键] 所有 {StaticResource}/{DynamicResource} 引用点都必须有 x:Key 定义'

    $allXaml = @(Get-ChildItem -LiteralPath (Join-Path $root 'src\InputPlus') -Recurse -Filter '*.xaml' -File |
        Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' } |
        ForEach-Object { $_.FullName.Substring($root.Length + 1) -replace '\\', '/' })

    $defined = @{}
    foreach ($rel in $allXaml) {
        $text = [System.IO.File]::ReadAllText((Resolve-RepoPath $rel))
        foreach ($m in [regex]::Matches($text, 'x:Key\s*=\s*"([^"]+)"')) {
            if (-not $defined.ContainsKey($m.Groups[1].Value)) { $defined[$m.Groups[1].Value] = $rel }
        }
    }
    $keyDefinedCount = $defined.Count

    $scannedXaml = 0
    $usedCount = 0
    foreach ($rel in $allXaml) {
        [string[]]$clean = Read-CleanLines -Path (Resolve-RepoPath $rel)
        $scannedXaml++
        for ($i = 0; $i -lt $clean.Length; $i++) {
            foreach ($m in [regex]::Matches($clean[$i], '\{(Static|Dynamic)Resource\s+([A-Za-z0-9._]+)\s*\}')) {
                if ($m.Groups[1].Value -eq 'Static') { $keyStaticCount++ } else { $keyDynamicCount++ }
                $key = $m.Groups[2].Value
                $usedCount++
                if (-not $defined.ContainsKey($key)) {
                    $keyProblems.Add([pscustomobject]@{
                            File = $rel
                            Line = $i + 1
                            Key  = $key
                            Text = $clean[$i].Trim()
                        })
                }
            }
        }
    }

    <#
        自证"这一档真的扫了东西"。

        上一版的 -Keys 是假绿：Read-CleanLines 返回的是 `,$List`（单元素 Object[]），
        于是每行都拿一个 List 当字符串去匹配，命中数恒为 0，然后**无条件**打印
        "ok 没有悬空键"。QA 在沙箱里种一个不存在的键，它照样报绿 ——
        一个吞掉异常的检查，比没有检查更危险。

        现在除了修返回类型，还加这一道：如果这个仓库里"扫到 0 处引用"，
        那不是干净，那是没扫 —— 直接 exit 4，别让人把假绿当通过。
        （真仓库有 190+ 个键 / 3000+ 处引用，0 是不可能的。）
    #>
    Write-Host ('  定义 {0} 个键 / 扫了 {1} 个 XAML / 引用 {2} 处（Static {3} + Dynamic {4}）' -f
        $keyDefinedCount, $scannedXaml, $usedCount, $keyStaticCount, $keyDynamicCount)

    if ($usedCount -eq 0) {
        Write-Host ''
        Write-Host '  !! 扫到 0 处资源引用 —— 这不可能，是扫描本身坏了（不是"干净"）' -ForegroundColor Red
        Write-Host '     检查 Read-CleanLines 的返回类型：必须是 [string[]]，不能是 `,$List`。' -ForegroundColor Red
        exit 4
    }

    if ($keyProblems.Count -eq 0) {
        Write-Host '  ok  没有悬空键' -ForegroundColor Green
    } else {
        foreach ($k in $keyProblems) {
            Write-Host ("  --  {0}:{1}: 引用了未定义的资源 {2}" -f $k.File, $k.Line, $k.Key) -ForegroundColor Yellow
            Write-Host ("      {0}" -f $k.Text) -ForegroundColor DarkGray
        }
    }
    Write-Host ''
}

# ══════════════ Margin 提示 ══════════════

if ($marginHits.Count -gt 0) {
    Write-Host ('[Margin 提示] {0} 处字面 Margin —— 只报不判，原因见脚本注释' -f $marginHits.Count)
    foreach ($m in ($marginHits | Sort-Object File, Line)) {
        Write-Host ("    {0}:{1}: {2}" -f $m.File, $m.Line, $m.Text)
    }
    Write-Host ''
}

# ══════════════ 报告 ══════════════

$fail = ($hits.Count -gt 0) -or ($keyProblems.Count -gt 0)

if (-not $fail) {
    Write-Host ('结果: 0 处硬编码（扫了 {0} 个文件 / {1} 行）' -f $scannedFiles, $scannedLines) -ForegroundColor Green
    if ($Keys) {
        Write-Host ('资源键也全都落地：定义 {0} 个 / 引用 {1} 处（Static {2} + Dynamic {3}），悬空 0。' -f
            $keyDefinedCount, ($keyStaticCount + $keyDynamicCount), $keyStaticCount, $keyDynamicCount) -ForegroundColor Green
    }
    Write-Host '四块表面的颜色 / 字号 / 圆角都只有一处来源。'
    exit 0
}

if ($hits.Count -gt 0) {
    Write-Host ('结果: {0} 处硬编码（扫了 {1} 个文件 / {2} 行）' -f $hits.Count, $scannedFiles, $scannedLines) -ForegroundColor Red
    Write-Host '把它们换成令牌：'
    Write-Host ''
    foreach ($h in ($hits | Sort-Object File, Line)) {
        Write-Host ("  {0}:{1}: {2}" -f $h.File, $h.Line, $h.Text)
        Write-Host ("      -> {0}：{1}" -f $h.Rule, $h.Hint) -ForegroundColor DarkGray
    }
}
if ($keyProblems.Count -gt 0) {
    Write-Host ('结果: {0} 个悬空资源键（定义 {1} 个 / 引用 {2} 处：Static {3} + Dynamic {4}）' -f
        $keyProblems.Count, $keyDefinedCount, ($keyStaticCount + $keyDynamicCount),
        $keyStaticCount, $keyDynamicCount) -ForegroundColor Red
}
Write-Host ''
Write-Host '令牌清单见 docs/design/2026-12-11-bar-align-quickachieve-design.md §3.2。'
exit 1
