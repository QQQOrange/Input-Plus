# 把 Quick Achieve 的图标资源打成 Assets\qa-icons.zip（嵌入程序集）。
#
# 为什么要打包而不是逐个 EmbeddedResource：
#   · 399 个文件名里带中文和全角括号（"126_邮箱（首页）.webp"），
#     MSBuild 给它们生成 LogicalName 时会各自出岔子，运行时按名字取不到；
#   · 一个 zip 只有一个 ASCII 资源名，取出来再按原名落盘 —— 文件名回到磁盘上，
#     中文和括号都无所谓了（NTFS 本来就支持）。
#
# 用法（在仓库根目录）：
#   pwsh -File tools/pack-qa-icons.ps1
# 参数：
#   -Source  图标源目录，默认读环境变量 IP_QA_ASSETS\ui\data\icons，
#            再退到开发机上的 QA 仓库路径
param(
    [string]$Source = ""
)

$ErrorActionPreference = "Stop"

$root = Split-Path -Parent $PSScriptRoot
$outDir = Join-Path $root "src\InputPlus\Assets"
$outZip = Join-Path $outDir "qa-icons.zip"

if ([string]::IsNullOrWhiteSpace($Source)) {
    $envAssets = $env:IP_QA_ASSETS
    $candidates = @()
    if (-not [string]::IsNullOrWhiteSpace($envAssets)) {
        $candidates += (Join-Path $envAssets "ui\data\icons")
        $candidates += (Join-Path $envAssets "icons")
        $candidates += $envAssets
    }
    $candidates += "D:\Local AI\git\Quick Achieve 源代码\ui\data\icons"
    foreach ($c in $candidates) {
        if (Test-Path -LiteralPath $c -PathType Container) { $Source = $c; break }
    }
}

if ([string]::IsNullOrWhiteSpace($Source) -or -not (Test-Path -LiteralPath $Source -PathType Container)) {
    Write-Error "找不到图标源目录。用 -Source 指定，或设置 IP_QA_ASSETS。"
    exit 1
}

$files = Get-ChildItem -LiteralPath $Source -File | Where-Object {
    $_.Extension -in @(".webp", ".svg", ".png", ".jpg", ".jpeg", ".ico", ".bmp", ".gif")
}
if ($files.Count -eq 0) { Write-Error "源目录里没有图片文件：$Source"; exit 1 }

New-Item -ItemType Directory -Force -Path $outDir | Out-Null
if (Test-Path -LiteralPath $outZip) { Remove-Item -LiteralPath $outZip -Force }

# 用 .NET 的 ZipFile 而不是 Compress-Archive：
#   后者对非 ASCII 文件名的编码处理依赖宿主区域设置，
#   在中文 Windows 与英文 CI 上会给出不同的条目名（解压出来是乱码，
#   而乱码文件名意味着所有图标都匹配不上 —— 表现为"图标全没了"，不报错）。
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $Source, $outZip,
    [System.IO.Compression.CompressionLevel]::Optimal,
    $false)

$zipInfo = Get-Item -LiteralPath $outZip
$srcBytes = ($files | Measure-Object -Property Length -Sum).Sum
Write-Output ("源目录: " + $Source)
Write-Output ("文件: " + $files.Count + " 个 / " + [math]::Round($srcBytes / 1MB, 2) + " MB")
Write-Output ("输出: " + $outZip)
Write-Output ("压缩后: " + [math]::Round($zipInfo.Length / 1MB, 2) + " MB")

# 回读校验：条目数与文件名必须与源目录**逐个相等**。
# 少了就是打包错，多了就是把不该带的带进去了 —— 这一条比"打包成功"本身重要，
# 因为图标缺失在界面上只表现为"变难看了"，不会有任何报错。
Add-Type -AssemblyName System.IO.Compression
$zip = [System.IO.Compression.ZipFile]::OpenRead($outZip)
try {
    $entryNames = $zip.Entries | ForEach-Object { $_.Name }
    $srcNames = $files | ForEach-Object { $_.Name }
    $missing = Compare-Object -ReferenceObject $srcNames -DifferenceObject $entryNames |
        Where-Object { $_.SideIndicator -eq "<=" } | ForEach-Object { $_.InputObject }
    $extra = Compare-Object -ReferenceObject $srcNames -DifferenceObject $entryNames |
        Where-Object { $_.SideIndicator -eq "=>" } | ForEach-Object { $_.InputObject }
    Write-Output ("条目: " + $entryNames.Count + " / 源文件: " + $srcNames.Count)
    if ($missing) { Write-Output ("缺条目 " + @($missing).Count + " 个，例如: " + (@($missing)[0..([Math]::Min(2, @($missing).Count - 1))] -join ", ")) }
    if ($extra) { Write-Output ("多条目 " + @($extra).Count + " 个") }
    if ($missing -or $extra) { Write-Error "打包结果与源目录不一致"; exit 2 }
}
finally { $zip.Dispose() }

Write-Output "OK"
