param(
    [string]$Exe = "D:\software\myself\InputPlus.exe",
    [int]$BootWaitMs = 7000,
    [switch]$NoElevate,
    [switch]$KeepRunning
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;

public static class Q
{
    public const int INPUT_KEYBOARD = 1;
    public const uint KEYEVENTF_KEYUP = 2;

    [StructLayout(LayoutKind.Sequential)]
    public struct KEYBDINPUT { public ushort wVk; public ushort wScan; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    public struct INPUT { public int type; public KEYBDINPUT ki; public int pad1; public int pad2; }

    [DllImport("user32.dll", SetLastError = true)]
    public static extern uint SendInput(uint n, INPUT[] inputs, int cb);

    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowTextW(IntPtr hwnd, StringBuilder sb, int max);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc proc, IntPtr lparam);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hwnd);
    public delegate bool EnumProc(IntPtr hwnd, IntPtr lparam);

    public static void Tap(ushort vk)
    {
        var a = new INPUT[2];
        a[0].type = INPUT_KEYBOARD; a[0].ki.wVk = vk;
        a[1].type = INPUT_KEYBOARD; a[1].ki.wVk = vk; a[1].ki.dwFlags = KEYEVENTF_KEYUP;
        SendInput(2, a, Marshal.SizeOf(typeof(INPUT)));
    }

    public static IntPtr FindByTitle(string title)
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows((h, l) =>
        {
            if (!IsWindowVisible(h)) return true;
            var sb = new StringBuilder(256);
            GetWindowTextW(h, sb, 256);
            if (sb.ToString() == title) { found = h; return false; }
            return true;
        }, IntPtr.Zero);
        return found;
    }
}
'@

$report = New-Object System.Text.StringBuilder
function Say($m) { Write-Host $m; [void]$report.AppendLine($m) }

# 读 Qbar 里那个 WPF 输入框的文本（UIA）。组字期间通常是空串或者只有已上屏的字。
function ReadQbarText($hwnd) {
    try {
        $root = [System.Windows.Automation.AutomationElement]::FromHandle($hwnd)
        if ($root -eq $null) { return "<UIA 拿不到窗口>" }
        $cond = New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
            [System.Windows.Automation.ControlType]::Edit)
        $edit = $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
        if ($edit -eq $null) { return "<找不到输入框>" }
        $vp = $edit.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
        return "[" + $vp.Current.Value + "]"
    } catch {
        return "<UIA 读失败：" + $_.Exception.Message + ">"
    }
}

function TypeChars([string]$s) {
    foreach ($ch in $s.ToCharArray()) { [Q]::Tap([System.UInt16][char]::ToUpperInvariant($ch)); Start-Sleep -Milliseconds 110 }
}

Get-Process InputPlus -ErrorAction SilentlyContinue | ForEach-Object {
    Say "!! 已有 InputPlus 在跑（PID=$($_.Id)），先请它退出，避免两个钩子抢键"
    try { $_.CloseMainWindow() | Out-Null } catch { }
    Start-Sleep -Seconds 2
}

$argList = @("--qbar")
if ($NoElevate) { $argList = @("--noelevate") + $argList }
$proc = Start-Process -FilePath $Exe -ArgumentList $argList -PassThru
Say "已启动 PID=$($proc.Id)（$($argList -join ' ')）"
Start-Sleep -Milliseconds $BootWaitMs

$qbar = [Q]::FindByTitle("Qbar")
if ($qbar -eq [IntPtr]::Zero) {
    Say "× 没找到标题为 Qbar 的窗口，收尾。"
    if (-not $KeepRunning) { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue }
    exit 2
}

$fg = [Q]::GetForegroundWindow()
$fgPid = 0
[void][Q]::GetWindowThreadProcessId($fg, [ref]$fgPid)
Say ("Qbar hwnd=0x{0:X}；前台 hwnd=0x{1:X}（PID={2}，测试实例 PID={3}）" -f $qbar.ToInt64(), $fg.ToInt64(), $fgPid, $proc.Id)

if ($fg -ne $qbar) {
    Say "× 前台不是 Qbar，跳过打字（绝不让字母飞到别的窗口）"
    if (-not $KeepRunning) { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue }
    exit 3
}

# ① 面板刚打开：应该是英文态 → 敲一个 'o' 应该直接落进输入框
$before = ReadQbarText $qbar
TypeChars "o"
Start-Sleep -Milliseconds 350
$afterO = ReadQbarText $qbar
Say ("① 面板打开后敲 'o'：输入框 {0} → {1}   ← 期望 [o]（字母直出 = 英文态）" -f $before, $afterO)

# ② 补齐成 ol 再空格 → 引擎标签
TypeChars "l"
Start-Sleep -Milliseconds 150
$beforeSpace = ReadQbarText $qbar
[Q]::Tap(0x20)
Start-Sleep -Milliseconds 900
$afterSpace = ReadQbarText $qbar
Say ("② 空格前 {0} → 空格后 {1}   ← 变了就说明标签出来了" -f $beforeSpace, $afterSpace)

# ③ 认出引擎之后应该是中文态 → 敲一个字母应该进组字（输入框不变）
TypeChars "n"
Start-Sleep -Milliseconds 400
$afterN = ReadQbarText $qbar
Say ("③ 标签之后敲 'n'：输入框 {0}   ← 期望不变（进了组字串 = 中文态）" -f $afterN)
[Q]::Tap(0x1B)   # Esc 取消组字

Start-Sleep -Milliseconds 400
if (-not $KeepRunning) {
    Say "收尾：等 2 秒让配置落盘，然后结束测试实例"
    Start-Sleep -Seconds 2
    Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
}

$report.ToString() | Set-Content -Path (Join-Path $env:TEMP "qbar-ime-e2e.txt") -Encoding utf8
