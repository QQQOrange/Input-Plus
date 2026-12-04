# Input-Plus v1.7.96 只读审查报告 · 02 真实 Bug

- 审查人：工程师 寇豆码（software-engineer）
- 日期：2026-12-04
- 审查对象：`D:\Local AI\git\Input-Plus源代码`，`HEAD = 8134a48`（v1.7.96），工作区干净
- 纪律：**只读**。全程未修改任何源文件、未做任何 git 写操作、未构建。
- 增量基线：`bfbd9f7`（12-03 审计所覆盖的版本）→ `HEAD` 的全量 diff，加 12-03 审计未覆盖的猎区。
- 判定标准：每一条都基于**我实际读过的代码片段**（下方均附原文）；没读过的代码不写进报告。
- 与 12-03 审计的关系：已逐条排除 `docs/audit-2026-12-03/02-code-quality.md` 的 11 个「已判定无问题」猎区、
  `docs/OPTIMIZATION-DONE-2026-12-03.md` 的 27 项、`docs/AUDIT-2026-12-03-ROADMAP.md` 附录 B/C。

## 结论摘要

| 级别 | 条数 | 编号 |
|---|---|---|
| P0 | 0 | — |
| P1 | 3 | BUG-01 / BUG-02 / BUG-03 |
| P2 | 5 | BUG-04 / BUG-05 / BUG-06 / BUG-07 / **BUG-11** |
| P3 | 3 | BUG-08 / BUG-09 / BUG-10 |

**没有找到 P0。** 我把「P0」定义为「会丢用户数据 / 让整机输入失灵 / 无法自愈」。
BUG-01～03 虽然严重，但都需要特定现场（钩子静默、Qbar 唤起、手势表里有同签名条目）才触发，
且都能靠重启或 `.bak` 找回，所以定 P1。若主理人认为「静默删手势并落盘」应当算数据丢失，
BUG-03 可上调为 P0 —— 依据是它与 `docs/DATA-LOSS-POSTMORTEM-2026-11-17.md` 记录的同类事故同构。

**BUG-11 是第二阶段补审新发现的**（原「未覆盖」清单里的 `Triggers.cs` / `Bindings.cs` 改动本体）。
它是 v1.7.96 引入的**语义反转**：`TrailingTriggerLength` 文档写「后缀」、实现改成了「前缀」，
导致自愈补删的两条互补路径塌成一条 —— **最弱的判据接到了「一次删 keep 个」的那条路上**，
绕过了同一次返工刚加的「前缀部一次只删 1 个」保护。方向与 12-03 那两次返工修的
「多删一个字符是数据损坏」同侧，建议 QA 优先复现（报告里留了 `RemoveSnippetLeftoverForTest` 的现成缝）。

---

## ⚠️ 勘误总索引（2026-12-04 · QA 复核后由工程师本人更正）

QA 的完整裁定见 `docs/audit-2026-12-04/04-qa-verification.md`。
**没有被 QA 判为误报、可以直接按原文修的**：BUG-01、BUG-04、BUG-05、BUG-07。
下表只列**被更正**的条目；原报告的结论方向（除标注「撤回」者外）均成立。

| 条目 | 原报告写法 | QA 裁定 | 已更正为 |
|---|---|---|---|
| **BUG-11** 验证方法 #3 | 恒定 `ReadTailForTest` 下断言 `SnippetDeletesForTest` 增量 **≤ 1** | ❌ **测试本身错** —— 恒定 probe 下正确修复 A 也得 3（4 轮 × `peelOne`），修好之后仍红、会误导修复者 | **撤回**。改用 QA §⑤ 的**有状态 probe**（`tail[..^SnippetDeletesForTest]`），已全文照录进 BUG-11 的验证方法 |
| **BUG-11** 影响 | 「一次删 3 个会把 `见` 一起吃掉」/「多删用户正文」 | ❌ **算术错** —— `keep` 恒等于尾巴上匹配到的前缀长度，删 `keep` 个不可能越过匹配边界；新旧实现**删除总量相同** | **撤回**。改为「**粒度与可中断性**的回归」：新实现凭单次判定删 3 个，旧实现每删 1 个重新稳定双读一次、判据错了也只吃 1 个。**「保护被绕过」成立，「多删」不成立** |
| **BUG-11** 修复方案 | 方案 A 只说「恢复后缀语义」 | ⚠️ **漏了两条硬约束** | 补上：① **绝不能改 `ObservedTailLength` 本身**（它在 `Bindings.cs:368` trace 与 `:626` `observedOnScreen` 两处**前缀语义是对的**）；② **必须保留 `LowerAscii`**（旧版只有 `Fold`，而 `SelfTest.Alias.cs:132`/`:104` 依赖大小写不敏感） |
| **BUG-11** 附注 | `SnippetDebugOn`「7 处调用点都在每键路径」 | ❌ **两个数字都错** | 真实 **10 处读取点**；**每键路径只有 `Triggers.cs:684` 一处**，且前有 3 个早退（`:643`/`:655`/`:672`），**没配别名时每键 0 次**。性能影响量级由「每键 1~2 次」修正为「每键 0~1 次」 |
| **BUG-03** | `announce:false` 那条「完全无提示」 | ⚠️ **不准确** | `AppHost.Settings.cs:475-476` 把 `mergedGestures` 数字拼进了「配置已重新加载」提示 → **有计数提示、无明细** |
| **BUG-03** | 导入路径「静默」 | ⚠️ **不准确** | `GestureImport.cs:96-101` 有**逐条明细**输出 → 导入是四条路径里最透明的 |
| **BUG-03** | 「立即落盘」 | ⚠️ **不准确** | `SaveSettings()` 走 `RequestSave` = **400ms 防抖 + 后台写线程**。**不改变**「`.bak` 只保一代、恢复窗口极短」的结论 |
| **BUG-02** | 「215 次 `AttachThreadInput`」 | ⚠️ **略低估（实为 220）** | `:1058` 的 200 次 tick + `:975` 的 20 次后台线程 = **220**。**430 次广播经复核是精确的** |

**BUG-03 的根因经 QA 确认成立**（「判据不看动作/名称/`Enabled`」是真实缺陷，四条路径确实都会执行删除），
仍是 P1；只是「用户完全不知情」这个描述过重，准确的论证是
「**用户知道合并了 N 条，但不知道被删的是哪几条、也不知道留下的那条可能是关闭的**」——
仍足以构成无预警的数据丢失。

**BUG-11 经 QA 逐项确认成立**（语义翻转、判据重叠、`peelOne` 被绕过、后缀残留永久不删 四项全部核实），
并被 QA 定为「本轮唯一一条**正在造成用户可见功能回归 + 纯函数 + 现成测试缝**」的条目。
**手动复现**：记事本 + 中文输入法，触发词 `;ipdv`，别名内容末尾写成触发词后缀（`……见pdv`）→ 屏幕永久留着 `pdv`。

---

# P1

## BUG-01 · Raw Input 兜底与「补喂」通道把自己注入的键当物理键重放（自激）

**严重级别**：P1

### 位置

**(a) 记录静默键时不带 `physical` 标志** — `src/InputPlus/UI/AppHost.cs:275-292`

```csharp
if (!Engine.HookDelegatedToHost)
{
    lock (_rawSilentGate)
    {
        long hookCount = Engine.KeyEventCount;
        if (hookCount != _rawSilentHookCount)
        {
            _rawSilentHookCount = hookCount;
            _rawSilentKeys.Clear();
        }
        if (_rawSilentKeys.Count < 128)
        {
            _rawSilentKeys.Add(new RawReplayPolicy.PendingKey(
                vk, down,
                Interlocked.Increment(ref _rawSilentSeq),
                Environment.TickCount64));
        }
    }
    Engine.FeedFromRaw(vk, down, physical);      // ← physical 只传给了实时通道
}
```

**(b) 补喂时硬编码成物理键** — `src/InputPlus/Core/Input/HotkeyEngine.RawReplay.cs:56-64`

```csharp
foreach (var (vk, down) in keys)
{
    if (vk <= 0) continue;
    try
    {
        /* 与 Raw Input 兜底同一条入口：injectLevel = -1 表示"按物理按键处理"。
         * 这些键确实没有经过钩子，所以不会被重复消费一次。 */
        OnKeyEvent(vk, down, injectLevel: -1);
        fed++;
    }
```

**(c) 实时兜底同样不区分** — `src/InputPlus/Core/Input/HotkeyEngine.cs:1294-1296` 与 `:1407-1410`

```csharp
/* 自家窗口那一路只吃物理键（见 FeedFromRaw(vk,down,physical) 的说明）。
 * 别的路径保持原样：远程桌面里"每个键都是注入的"，那一路不能按物理键过滤。 */
if (OwnWindowInputMode && !physical) return false;
…
Interlocked.Increment(ref _rawFedCount);
OnKeyEvent(vk, down, injectLevel: -1);
```

**(d) `physical` 的真实语义** — `src/InputPlus/Core/Input/KeyboardDeviceTracker.cs:183-191`

```csharp
string devPath;
try { devPath = KeyboardDevices.PathOf(header.Device); }
catch { devPath = ""; }
bool physical = DeviceKeyOf(devPath).Length > 0;

if (KeyObserved != null)
{
    try { KeyObserved(kb.VKey, down, physical); } catch { }
}
```

**(e) 数据结构里根本没有这一位** — `src/InputPlus/Core/Input/RawReplayPolicy.cs:29-33`

```csharp
public readonly record struct PendingKey(int Vk, bool Down, long Seq, long TickMs);

public readonly record struct ReplayPlan(
    IReadOnlyList<(int Vk, bool Down)> Keys, int Dropped, long ThroughSeq);
```

### 根因

`SendInput` 注入的键盘事件**会**产生 `WM_INPUT`，且 `RAWINPUTHEADER.hDevice` 为 `NULL`
（这一点本仓库自己在 `HotkeyEngine.cs:1283-1290` 写明了：「我们展开别名时会注入一长串字符与退格，
那些事件会**回到** Raw Input —— 混进片段缓冲就等于自己吃自己的输出」）。
`hDevice == NULL` 时 `KeyboardDevices.PathOf` 走 `GetRawInputDeviceInfo(NULL, RIDI_DEVICENAME, …)`
拿不到长度、返回空串，`DeviceKeyOf("")` 最终也返回空串（`KeyboardDevices.cs:107-128` +
`DeviceTree.cs:56-59/173-176`），于是 `physical == false`。

也就是说 **`physical` 是全链路唯一能区分「我们/别的程序注入的键」与「用户真按的键」的信号**，
而 v1.7.96 只在 `OwnWindowInputMode`（自家窗口在前台）那一格用它做了过滤：

- `AppHost.cs:286` 往 `_rawSilentKeys` 里记的时候**没带** `physical`；
- `PendingKey` / `ReplayPlan.Keys` 的类型里也没有这一位；
- `FeedMissedRawKeys` 于是只能硬编码 `injectLevel: -1`；
- `FeedFromRaw` 在非自家窗口时（`:1296` 的 `OwnWindowInputMode` 为假）也一律走 `:1409` 的 `-1`。

### 影响

触发条件：钩子被系统/安全软件静默摘掉（`RawFallbackActive == true`），或看护线程判定失联后走补喂。
此时：

1. **别名正文回灌**：引擎展开别名时注入的一长串字符 + N 个退格回到 Raw Input，被当物理键喂进引擎 →
   片段缓冲里出现我们自己的输出；如果正文里正好含触发词，下一颗空格会**再展开一次**（自激）。
2. **快捷键双触发**：宏/改键注入的目标键（例如「侧键 → 中键」发出的中键）被当用户键 →
   绑在中键上的宏再跑一遍。
3. **修饰键状态机被搅乱**：注入的 Ctrl/Shift/Alt 被 `UpdateModifierState` 记成「用户按着」，
   之后每个键都被拼成 `caps_ctrl_xxx`。
4. 补喂通道更糟：它是**重放历史**，一份记录里混着用户键与注入键，按原顺序一起重放，
   且 `RawReplayPolicy` 的序号幂等只保证「不重放第二次」，不保证「不重放注入键」。

### 修复方案

before（`AppHost.cs:286`）

```csharp
_rawSilentKeys.Add(new RawReplayPolicy.PendingKey(
    vk, down,
    Interlocked.Increment(ref _rawSilentSeq),
    Environment.TickCount64));
```

after

```csharp
/* 注入键（hDevice == NULL → physical == false）不进补喂名单：
 * 补喂是"重放历史"，把我们自己注入的键重放一遍等于自己吃自己的输出。 */
if (physical)
{
    _rawSilentKeys.Add(new RawReplayPolicy.PendingKey(
        vk, down,
        Interlocked.Increment(ref _rawSilentSeq),
        Environment.TickCount64));
}
```

before（`HotkeyEngine.cs:1409`）

```csharp
Interlocked.Increment(ref _rawFedCount);
OnKeyEvent(vk, down, injectLevel: -1);
return true;
```

after

```csharp
Interlocked.Increment(ref _rawFedCount);
/* 兜底通道同样要分清注入与物理：钩子静默期间我们自己注入的键也会回到 Raw Input。
 * 注入键一律放行、不参与判定（与 OnKeyEvent 对 injectLevel >= 0 的处理一致）。 */
OnKeyEvent(vk, down, injectLevel: physical ? -1 : 0);
return true;
```

`RawReplayPolicy.PendingKey` 不需要改类型 —— 过滤放在写入端即可，`Plan` 的纯函数语义与自检断言全部不变。

### 验证方法

1. 单元/自检：在 `SelfTest.Input.cs` 加一例，用 `RawReplayPolicy.Plan` 喂一份
   「混合 physical/injected 的 `PendingKey` 序列」，断言写入端过滤后 `Plan.Keys` 里没有注入键。
2. 真机：`CLP_HOOK_STRIP_AFTER=3` 启动（`KeyboardHook.cs:648-657` 的诊断开关会在 3 秒后静默摘钩），
   在记事本里打 `;ipdv` + 空格（`;ipdv` 展开成 424 字）。当前版本应在日志里看到
   `[钩子] 补喂 N 颗静默期间的按键` 且引擎片段缓冲出现自己注入的正文；修好后补喂条数应等于
   **用户真实按键数**，片段缓冲在展开后不再增长。
3. 反向回归：远程桌面会话（每个键都是注入的）里，兜底必须仍然工作 ——
   这正是 `:1294-1295` 注释担心的场景。注意上面 after 的写法**不会**破坏它：
   远程桌面的键 `hDevice` 指向 `ROOT\RDP_*` 虚拟设备，`DeviceKeyOf` 能解析出标识 → `physical == true`。

### 对照上游

- AutoHotkey：`hook.cpp` 的 `SendLevel`/`#InputLevel` 机制 —— 注入事件带 level，
  `KEY_IGNORE` 之外的处理路径对注入事件**一律不参与热键判定**
  （本仓库 `InputSender.cs:20-24` 的注释引用了同一句原文）。本项目在钩子链上做到了
  （`HotkeyEngine.KeyEvents.cs:63-69`），但 Raw Input 这条旁路没有。
- 本仓库自证：`HotkeyEngine.cs:1283-1290` 已经把这条因果写清楚了，只是只修了 `OwnWindowInputMode` 一格。

---

## BUG-02 · Qbar 抢前台风暴：`AttachThreadInput` + 全系统 `WM_SETTINGCHANGE` 广播，单次唤起最多数百次

**严重级别**：P1

### 位置

**(a) 定时器重试：20ms × 200 次，第 6 次起每次都开「解锁前台锁」** — `src/InputPlus/UI/Windows/QbarWindow.xaml.cs:1029-1070`

```csharp
private void OnFocusTick(object? sender, EventArgs e)
{
    …
    if (++_focusTries > 200)
    {
        StopFocusTimer();
        CoreLog.Warn("Qbar 抢前台失败（前台锁定或被权限更高的程序占着），已放弃");
        return;
    }
    bool allowUnlockTimeout = _focusTries >= 6;
    if (_hwnd != IntPtr.Zero)
    {
        WindowService.ForceForeground(_hwnd, allowUnlockTimeout);
    }
    FocusInputNow();
}
```

**(b) 后台复抢线程：20 × 200ms，从第一次就 `allowUnlockTimeout: true`，且无单飞守卫** — `QbarWindow.xaml.cs:963-995`

```csharp
private void ScheduleRefocus(int delayMs)
{
    try
    {
        var th = new System.Threading.Thread(() =>
        {
            try
            {
                for (int i = 0; i < 20; i++)
                {
                    System.Threading.Thread.Sleep(200);
                    if (_closing) return;
                    nint h = _hwnd;
                    if (h == IntPtr.Zero) return;
                    if (WindowService.ForegroundIs(h)) return;
                    WindowService.ForceForeground(h, allowUnlockTimeout: true);
                    …
```

**(c) 每次 `Open()` 都新起一条，且 `Open()` 可重入** — `QbarWindow.xaml.cs:2282-2290` 与 `:2366`

```csharp
public void Open(string? prefill = null)
{
    if (_closing)
    {
        ReopenFromFade();      // 淡出动画期间再唤一次 → 重入
    }
    …
    ScheduleRefocus(0);
```

`AppHost.Windows.cs:176-197` 的 `ShowQbar` 在 `Open` 抛异常时还会**再调一次** `Open`。

**(d) `allowUnlockTimeout: true` 的代价** — `src/InputPlus/Core/Windows/WindowService.cs:285-322` 与 `:368-406`

```csharp
public static bool ForceForeground(IntPtr hwnd, bool allowUnlockTimeout = false)
{
    …
    // ② 挂到前台线程上再抢
    uint fgThread = GetWindowThreadProcessId(GetForegroundWindow(), out _);
    uint curThread = GetCurrentThreadId();
    bool attached = false;
    try
    {
        if (fgThread != 0 && curThread != 0 && fgThread != curThread)
            attached = AttachThreadInput(curThread, fgThread, true);
        BringWindowToTop(hwnd);
        SetForegroundWindow(hwnd);
        …
    }
    finally
    {
        if (attached) AttachThreadInput(curThread, fgThread, false);
    }
    return allowUnlockTimeout && ForceForegroundUnlocking(hwnd);
}
```

```csharp
private static bool ForceForegroundUnlocking(IntPtr hwnd)
{
    lock (ForegroundUnlockGate)
    {
        uint old = 0;
        bool changed = false;
        try
        {
            if (SystemParametersInfo(SPI_GETFOREGROUNDLOCKTIMEOUT, 0, out old, 0))
            {
                SystemParametersInfo(SPI_SETFOREGROUNDLOCKTIMEOUT, 0, IntPtr.Zero, SPIF_SENDCHANGE);   // 全系统广播
                changed = true;
            }
            …
        }
        finally
        {
            if (changed)
            {
                SystemParametersInfo(SPI_SETFOREGROUNDLOCKTIMEOUT, old, IntPtr.Zero, SPIF_SENDCHANGE); // 又一次
            }
        }
    }
}
```

**(e) 本仓库自己写下的结论：这条路会让键盘鼠标停几秒** — `WindowService.cs:325-341`

```csharp
/// "够用就好"的抢前台：**只调一次 SetForegroundWindow，绝不 AttachThreadInput**（v1.7.53）。
///
/// 为什么单独做一条：<see cref="ForceForeground"/> 的第二级会把**我们线程的输入队列**
/// 和前台程序的挂在一起再抢。前台是 Electron/WPS 这类正忙的程序时，
/// `AttachThreadInput` 本身就能卡几秒；而那几秒里两边线程共享输入队列，
/// **键盘和鼠标一起停**——现场就是「在 DeepSeekRuntime 里唤出附加菜单，
/// 接下来几秒所有按键都没反应」。
```

### 根因

`ForceForeground` 的第二级（`AttachThreadInput`）与第三级（两次带 `SPIF_SENDCHANGE` 的
`SystemParametersInfo`，每次都是**全系统 `WM_SETTINGCHANGE` 广播**）被 v1.7.96 的两处重试循环
当成了「每拍都可以试一次」的普通手段：

- `OnFocusTick`：20ms 一拍、最多 200 拍，从第 6 拍起每拍都 `allowUnlockTimeout = true`；
- `ScheduleRefocus`：20 × 200ms，从第 1 次起就 `allowUnlockTimeout: true`。

两者叠加时，单次 Qbar 唤起最坏可以发出
`195（定时器）+ 20（后台线程）= 215` 次 `ForceForeground(allowUnlockTimeout: true)`，
即 **215 次 `AttachThreadInput` 合并/解除输入队列** + **430 次全系统 `WM_SETTINGCHANGE` 广播**，
（**⚠️ 勘误 2026-12-04，QA 复核实为 220 次**：`QbarWindow.xaml.cs:1058` 的 200 次 tick + `:975` 的 20 次后台线程。
`430 次广播` 这个数字经 QA 复核是精确的。结论方向不变，只是 `AttachThreadInput` 次数略低估。）
全部在 4 秒内。而 `ScheduleRefocus` 没有「同一时刻只允许一条」的守卫，`Open()` 又可重入
（淡出动画期间再唤一次走 `ReopenFromFade`，`ShowQbar` 异常时还会重试一次），
多条后台线程会叠加，争同一把 `ForegroundUnlockGate`（锁内含广播）。

这与 `WindowService.cs:325-341` 记录的 v1.7.53 结论**直接冲突**：那条结论就是因为
`AttachThreadInput` 会让两边共享输入队列、键鼠冻结数秒，才另写了 `SetForegroundSimple`。

### 影响

- 前台是 Electron / WPS / 浏览器这类正忙的程序时，唤一次 Qbar 之后**整机键盘鼠标卡住数秒**
  —— 与 v1.7.53 修掉的现场同型，只是换了个触发入口。
- 430 次全系统 `WM_SETTINGCHANGE`：所有顶层窗口都要处理一遍，任务栏/Explorer 会重绘，
  第三方程序（尤其自己监听 `WM_SETTINGCHANGE` 做主题/字体响应的）会被反复唤醒。
- 用户「打开 Qbar → 打字」这条路上，输入延迟与丢键概率显著上升。

### 修复方案

before（`QbarWindow.xaml.cs:1064-1069`）

```csharp
bool allowUnlockTimeout = _focusTries >= 6;
if (_hwnd != IntPtr.Zero)
{
    WindowService.ForceForeground(_hwnd, allowUnlockTimeout);
}
```

after

```csharp
/* 解锁前台锁 = 两次全系统 WM_SETTINGCHANGE 广播；AttachThreadInput = 与前台共享输入队列。
 * 这两样都不是"每 20ms 可以试一次"的东西：整段重试里最多各放一次，
 * 其余拍只走 SetForegroundWindow / SwitchToThisWindow（见 WindowService.SetForegroundSimple）。 */
bool allowUnlockTimeout = _focusTries == 6;
if (_hwnd != IntPtr.Zero)
{
    WindowService.ForceForeground(_hwnd, allowUnlockTimeout);
}
```

before（`QbarWindow.xaml.cs:963-995` 的 `ScheduleRefocus`）

```csharp
private void ScheduleRefocus(int delayMs)
{
    try
    {
        var th = new System.Threading.Thread(() => { … ForceForeground(h, allowUnlockTimeout: true); … });
```

after

```csharp
private static int _refocusRunning;

private void ScheduleRefocus(int delayMs)
{
    /* 单飞：Open() 可重入（淡出中再唤 / ShowQbar 异常重试），多条复抢线程会叠成广播风暴。 */
    if (Interlocked.CompareExchange(ref _refocusRunning, 1, 0) != 0) return;
    try
    {
        var th = new System.Threading.Thread(() =>
        {
            try
            {
                for (int i = 0; i < 20; i++)
                {
                    Thread.Sleep(200);
                    if (_closing) return;
                    nint h = _hwnd;
                    if (h == IntPtr.Zero) return;
                    if (WindowService.ForegroundIs(h)) return;
                    /* 只用不合并输入队列的那条（v1.7.53 的结论）；真要解锁前台锁，整段只给一次。 */
                    if (i == 0) WindowService.ForceForeground(h, allowUnlockTimeout: true);
                    else WindowService.SetForegroundSimple(h);
                    …
                }
            }
            finally { Interlocked.Exchange(ref _refocusRunning, 0); }
        });
```

### 验证方法

1. 计数器：在 `WindowService.ForceForegroundUnlocking` 入口加一个 `Interlocked` 计数（诊断用），
   唤一次 Qbar（前台是记事本 / 一个正在忙的 Electron 窗口），断言该计数 **≤ 2**。
2. 用 Sysinternals `DebugView` 或一个最小 `WM_SETTINGCHANGE` 监听窗口统计 4 秒内收到的条数，
   修前应为数百、修后应 ≤ 4。
3. 回归：`--selftest` 全量（现有 8042 项）必须仍然全绿；人工确认 Qbar 在
   「启动同步占住 UI 线程」时仍能抢回前台（这是 v1.7.96 拉长到 200 次的初衷，不能回退）。

### 对照上游

- AutoHotkey / WGestures 2 都没有「定时器 + 解锁前台锁」的循环抢前台；
  liquidDX11 与 AltSnap 也不碰 `SPI_SETFOREGROUNDLOCKTIMEOUT`。
- 本仓库自己的上游结论：`WindowService.cs:325-341`（v1.7.53）明确写「绝不拿输入队列去换焦点」。
- Win32 侧：`SystemParametersInfo(..., SPIF_SENDCHANGE)` 的语义就是「广播 `WM_SETTINGCHANGE` 给所有窗口」
  —— 注释也写了「这一步会广播 WM_SETTINGCHANGE 给所有窗口，开销明显，所以做成显式开关」
  （`WindowService.cs:317-321`）。v1.7.96 把这个「显式开关」变成了循环里的常驻项。

---

## BUG-03 · 手势去重在四条路径上静默删除用户手势（不看 `Enabled`/动作/名称），并立即落盘

**严重级别**：P1（若按「静默数据丢失」计，可上调 P0）

### 位置

**(a) 判定只看「签名 + 形状 ≤2%」，动作/名称/启用状态都不参与** — `src/InputPlus/Core/Gestures/GestureIdentity.cs:118-155`

```csharp
public static int RemoveDuplicates(List<MouseGesture> gestures)
{
    if (gestures == null || gestures.Count < 2) return 0;

    var kept = new List<MouseGesture>(gestures.Count);
    int removed = 0;
    foreach (var g in gestures)
    {
        if (g == null) continue;

        int twinAt = kept.FindIndex(k => SameTrigger(k, g) && SameShape(k, g));
        if (twinAt < 0) { kept.Add(g); continue; }

        var twin = kept[twinAt];
        if (g.UseCount > twin.UseCount)
        {
            kept[twinAt] = g;
            removed++;
            LogRemoval(twin, g, "它用得更多");
        }
        else
        {
            removed++;
            LogRemoval(g, twin, g.UseCount == twin.UseCount ? "次数相同，它排在前面" : "它用得更多");
        }
    }

    if (removed == 0) return 0;
    gestures.Clear();
    gestures.AddRange(kept);
    return removed;
}
```

`SameTrigger` = `Signature` 逐字相等（`app|kind|button|chord|trigger`，`GestureIdentity.cs:16-53/195-196`），
`SameShape` 对 stroke 比 `GestureMath.Distance(...) <= 0.02`（`:201-219`）。

**(b) 代码自己承认会留下「关闭的那条」** — `GestureIdentity.cs:164-174`

```csharp
private static void LogRemoval(MouseGesture dropped, MouseGesture kept, string why)
{
    CoreLog.Info($"[手势] 去重：删「{dropped.Title()}」（用过 {dropped.UseCount} 次）" +
                 $"，留「{kept.Title()}」（用过 {kept.UseCount} 次）" +
                 $" —— {TriggerText(kept)}，{why}");

    /* 留下的是"关掉的那条"、删的是"开着的那条"：规则照旧执行（次数说了算），
     * 但这大概率不是用户想要的结果，日志里标一句，排查时不用再猜。 */
    if (!kept.Enabled && dropped.Enabled)
        CoreLog.Warn($"[手势] 去重：留下的「{kept.Title()}」当前是关闭状态，被删的「{dropped.Title()}」原本是开启的 —— 这一笔现在不会触发");
}
```

**(c) 立刻落盘，唯一退路是下一次保存就被轮换掉的 `.bak`** — `src/InputPlus/UI/AppHost.Settings.cs:96-112`

```csharp
public int MergeDuplicateGestures(string reason, bool announce = true)
{
    int merged = GestureDedupe.Merge(Settings, reason);
    if (merged <= 0) return 0;

    /* 先保存再提示：保存会顺带把合并前那一代轮换成 .bak，
     * 用户后悔时还有得救（.bak 就是"合并前"）。 */
    SaveSettings();
    …
}
```

`.bak` 的轮换在 `src/InputPlus/Core/Settings/SettingsStore.cs:770-780`：每次写盘都
`File.Copy(AppPaths.SettingsFile, bakTmp, true); File.Move(bakTmp, bak, true);` ——
下一次任意保存就把「合并前」那一代冲掉。

**(d) 四条触发路径（grep 全量确认）**

| 调用点 | 场景 |
|---|---|
| `src/InputPlus/UI/AppHost.cs:505` | 启动 |
| `src/InputPlus/UI/AppHost.Settings.cs:436` | 重新加载配置（`announce:false`；**⚠️ 见下方勘误：并非完全无提示**） |
| `src/InputPlus/UI/Views/GesturesView.xaml.cs:2476` | 手势页保存 |
| `src/InputPlus/Core/Gestures/GestureImport.cs:93` | 导入（`oncePerSnapshot:false`；**⚠️ 见下方勘误：并非静默**） |

> **⚠️ 勘误（2026-12-04，QA 复核后由工程师本人更正）**
>
> 本条 Bug 的**根因成立**（QA 已确认：「判据不看动作 / 名称 / `Enabled`」是真实缺陷，
> 四条路径确实都会执行删除）。但**三处描述不准确**，已按 QA 核实结果更正：
>
> 1. **「`announce:false` 那条路径完全无提示」—— 不准确。**
>    `AppHost.Settings.cs:475-476` 把 `mergedGestures` 的**数字**拼进了「配置已重新加载」那条提示里，
>    用户能看到「合并了 N 条」这个计数（但看不到**被删的是哪几条**）。
>    准确表述：**有计数提示，无明细**。
> 2. **「导入路径静默」—— 不准确。**
>    `GestureImport.cs:96-101` 有**逐条明细**输出。
>    准确表述：导入路径反而是四条里最透明的。
> 3. **「立即落盘」—— 不准确。**
>    `SaveSettings()` 走 `RequestSave` = **400ms 防抖 + 后台写线程**，不是同步落盘。
>    准确表述：延迟约 400ms 落盘 —— 这个延迟**不改变**「`.bak` 只保一代、恢复窗口极短」的结论
>    （任何一次后续保存都会轮换掉 `.bak`），但「立即」这个词是错的。
>
> 结论：**Bug 成立且仍是 P1**（静默数据丢失的方向没变），只是「用户完全不知情」这个描述过重。
> 准确的严重性论证应当是：**用户知道「合并了 N 条」，但不知道被删的是哪几条、也不知道「留下的那条可能是关闭的」** ——
> 这仍然足以构成「无预警的数据丢失」。

**(e) 指纹闸门是进程级静态、非线程安全** — `src/InputPlus/Core/Gestures/GestureDedupe.cs:37-68`

```csharp
private static long _lastFingerprint;

public static int Merge(AppSettings? settings, string reason, bool oncePerSnapshot = true)
{
    if (settings?.Gestures == null) return 0;

    long fingerprint = Fingerprint(settings.Gestures);
    if (oncePerSnapshot && _lastFingerprint != 0 && fingerprint == _lastFingerprint)
        return 0;
    …
    _lastFingerprint = merged > 0 ? Fingerprint(settings.Gestures) : fingerprint;
```

### 根因

「重复」的判据是**触发方式 + 形状**，而这两样恰恰是用户无法区分的（引擎按距离挑一条，
用户画「关闭」和「休眠」在 2% 以内根本分不出来，见 `GestureIdentity.cs:208-217` 的注释）。
真正决定「用户想留哪条」的是**动作、名称、启用状态** —— 而这三样一个都不参与比较。

后果链：

1. 用户手势表里有两条同签名同形状的条目（比如导入进来的「粘贴」和「粘贴并 Enter」，
   或一条开着、一条关着的同名手势）。
2. `UseCount` 在**新导入/新配置**里全是 0（`GestureImport.cs:87` 的注释自己写了
   「导入来的条目次数都是 0，所以实际等于"留排在前面的"」），于是退化成「谁排前面留谁」，
   与用户习惯无关。
3. 被删的那条如果是 `Enabled == true`，留下的如果是 `Enabled == false`，
   这一条手势**当场变成死条目** —— `LogRemoval` 只写一行 Warn，不阻止。
4. `MergeDuplicateGestures` 调 `SaveSettings()`（**⚠️ 勘误：走 `RequestSave` = 400ms 防抖 + 后台写线程，
   不是同步落盘**）；`AppHost.Settings.cs:436` 那条路径虽然 `announce: false`，
   但 `AppHost.Settings.cs:475-476` 把合并条数拼进了「配置已重新加载」提示 —— **有计数、无明细**。
5. 唯一的退路 `settings.json.bak` 会在下一次任意保存（防抖 400ms，界面任何改动都算）被轮换掉。

这与 `docs/DATA-LOSS-POSTMORTEM-2026-11-17.md` 记录的事故同构：静默、不可见、落盘后备份很快被冲掉。
**（勘误后）**「静默」应理解为「**看不到被删的是哪几条**」，而不是「完全没有任何提示」。

### 影响

- 用户手势无预警消失；如果是「留下的那条是关闭的」，表现是「这条手势怎么按都没反应，
  而且列表里找不到了」。
- **（勘误后）** 用户能看到「合并了 N 条」的计数（重新加载路径）或逐条明细（导入路径），
  但**看不到被删的是哪几条、也不知道留下的那条可能是关闭的** —— 不足以让用户做出有效干预。
- 恢复窗口极短（`.bak` 只保一代）。

### 修复方案

before（`GestureIdentity.cs:128-148`）

```csharp
int twinAt = kept.FindIndex(k => SameTrigger(k, g) && SameShape(k, g));
if (twinAt < 0) { kept.Add(g); continue; }

var twin = kept[twinAt];
if (g.UseCount > twin.UseCount)
{
    kept[twinAt] = g;
    removed++;
    LogRemoval(twin, g, "它用得更多");
}
else
{
    removed++;
    LogRemoval(g, twin, g.UseCount == twin.UseCount ? "次数相同，它排在前面" : "它用得更多");
}
```

after

```csharp
int twinAt = kept.FindIndex(k => SameTrigger(k, g) && SameShape(k, g));
if (twinAt < 0) { kept.Add(g); continue; }

var twin = kept[twinAt];

/* ★ 安全阀：绝不因为去重让一条手势"从能用变成不能用"。
 * 两条里一条开着一条关着时，被删的必须是关着的那条 —— 次数不能盖过启用状态。 */
bool keepG = g.UseCount > twin.UseCount;
if (g.Enabled != twin.Enabled) keepG = g.Enabled;
else if (g.UseCount == twin.UseCount) keepG = false;   // 同级并列：保留先遇到的那条

if (keepG)
{
    kept[twinAt] = g;
    removed++;
    LogRemoval(twin, g, g.Enabled != twin.Enabled ? "它是开着的" : "它用得更多");
}
else
{
    removed++;
    LogRemoval(g, twin, g.Enabled != twin.Enabled ? "它是开着的" : (g.UseCount == twin.UseCount ? "次数相同，它排在前面" : "它用得更多"));
}
```

before（`AppHost.Settings.cs:96-112`）

```csharp
public int MergeDuplicateGestures(string reason, bool announce = true)
{
    int merged = GestureDedupe.Merge(Settings, reason);
    if (merged <= 0) return 0;
    SaveSettings();
    …
}
```

after

```csharp
public int MergeDuplicateGestures(string reason, bool announce = true)
{
    int merged = GestureDedupe.Merge(Settings, reason);
    if (merged <= 0) return 0;

    /* 合并前的整份手势表另存一份带时间戳的快照，不参与 .bak 的日常轮换 ——
     * 用户在提示里点"撤销"就能原样恢复，不必去翻可能被下一次保存冲掉的 .bak。 */
    SettingsStore.WriteGestureSnapshot(Settings.Gestures);

    SaveSettings();
    …
}
```

（`WriteGestureSnapshot` 是新方法，写 `settings.gestures-<yyyyMMdd-HHmmss>.json`；
保留最近 10 份。`announce: false` 的那条路径也必须保留撤销入口。）

### 验证方法

1. 自检：构造 `[A(Enabled=true, UseCount=0), B(Enabled=false, UseCount=5)]` 同签名同形状，
   断言 `RemoveDuplicates` 删的是 B、留的是 A（当前实现会删 A）。
2. 自检：构造 `[A(UseCount=0, 动作=粘贴), B(UseCount=0, 动作=粘贴并Enter)]`，
   断言合并后表里只剩一条但**索引顺序稳定**（连跑两次返回 0）。
3. 真机：手势页建两条同形手势 → 保存 → 重启 → 列表里应只剩一条且是开着的那条；
   点提示里的「撤销」应恢复两条。
4. 回归：`--selftest` 全量。

### 对照上游

- WGestures 2：去重只在**用户显式导入**时做，且冲突时是弹对话框让用户选，
  不是启动时静默合并（本仓库 `docs/gestures-vs-wg2.md` 与 `docs/GESTURE-WG2-PARITY.md` 记录了对照）。
- 本仓库自己的事故记录：`docs/DATA-LOSS-POSTMORTEM-2026-11-17.md`
  —— 结论是「任何会删用户数据的路径都必须有独立于 `.bak` 轮换的撤销入口」。
- 本仓库自己的告警：`GestureIdentity.cs:170-173` 已经识别出「留下的关闭、被删的开启」
  这一格，但只写日志、不改行为。

---

# P2

## BUG-04 · 「预装吞空格」的补发判据不可靠：原生已给出 `FLAG_SWALLOWED`，C# 却用自己的 `armed` 去猜

**严重级别**：P2

### 位置

**(a) 判据用 C# 处理时刻的 `_snippetSpaceArmed`** — `src/InputPlus/Core/Input/HotkeyEngine.KeyEvents.cs:100-126`

```csharp
private bool OnKeyEventCore(int vk, bool down, bool injected)
{
    /* 这一颗按键到达**之前**的预装状态。要用"之前"的值，不能用处理完之后的：
     * 判定过程中会发生换焦点（清缓冲 + 撤预装）、按别的键（撤预装）……
     * 拿此刻的 armed 去回答"刚才那一下吞没吞"，正好会在换窗口那一次判反。 */
    bool spaceSwallowedByTable = down && vk == VkSpace && _snippetSpaceArmed;

    CheckSnippetSpaceWatchdog();

    bool swallowed = false;
    try
    {
        swallowed = OnKeyEventCoreInner(vk, down, injected, spaceSwallowedByTable);
    }
    finally
    {
        if (spaceSwallowedByTable && !swallowed)
        {
            ReinjectSnippetSpace("预装的空格被原生表吞掉，但引擎没有认领它");
        }
    }
    return swallowed;
}
```

**(b) 原生已经把「这一条被我们吞了」写进事件，C# 泵把它丢了** — `src/InputPlus/Core/Input/KeyboardHook.cs:715-728`

```csharp
if (_traceKeys)
{
    EnqueueTrace((int)e.Vk, down, e.Level, e.Flags);
}
try
{
    /* 返回值忽略：吞键在原生层按表执行，这里只做判定与状态更新。 */
    KeyEvent?.Invoke((int)e.Vk, down, e.Level);
}
```

`EnqueueTrace` 读得懂这一位（`KeyboardHook.cs:279-283`）：

```csharp
/* bit31 是原生层加的"这条被我们吞了"标记（见 iphook 的 FLAG_SWALLOWED）。
 * 不认这一位的话，trace 里只能看到"收到了这个键"，看不到"它没到前台" —— */
bool swallowedByUs = (flags & 0x8000_0000u) != 0;
```

原生侧（`src/iphook/src/lib.rs:572` 与 `:683`）：

```rust
const FLAG_SWALLOWED: u32 = 0x8000_0000;
…
let flags = kb.flags.0 | if swallow { FLAG_SWALLOWED } else { 0 };
push_event(vk_for_swallow, down, level, flags, t0);
```

**(c) `DisarmSnippetSpace` 会在**其它线程**上清掉 armed** — `src/InputPlus/Core/Input/HotkeyEngine.SpaceArm.cs:190-210` 与 `:296-301`

```csharp
private void DisarmSnippetSpace(string reason)
{
    try
    {
        bool wasArmed = _snippetSpaceArmed;
        int hadExtra = Volatile.Read(ref _swallowExtraVk);
        if (!wasArmed && hadExtra < 0) return;

        string trigger = _snippetSpaceArmedTrigger;
        _snippetSpaceArmed = false;
        …
        SetSwallowExtraVk(-1);
```

```csharp
private void CheckSnippetSpaceWatchdog()
{
    if (!_snippetSpaceArmed) return;
    if (!SnippetSpaceArmExpired(true, _snippetSpaceArmedAtMs, ClockForTest())) return;
    DisarmSnippetSpace($"看门狗 {SnippetSpaceArmTtlMs}ms 到期");
}
```

看门狗的调用点之一在**界面线程**的 `DispatcherTimer` 上（`HotkeyEngine.cs:863-871`）：

```csharp
private void CheckHoldThreshold()
{
    /* 计时器来源：界面线程 20/250ms 的 DispatcherTimer，或宿主进程 20ms 的普通计时器 */
    CheckSnippetSpaceWatchdog();
```

而按键判定跑在**原生泵线程**上（`KeyboardHook.cs:667` 的 `StartNativePump`）。

### 根因

原生层的吞/放决定发生在**钩子回调里**（Rust 线程，`lib.rs:667-684`），C# 的判定发生在**泵线程**上，
两者之间隔着环形队列。`spaceSwallowedByTable` 试图用「C# 侧此刻还 armed 吗」去回答
「原生层刚才有没有吞这一颗」——这两个时刻之间，任何一次 `DisarmSnippetSpace` 都会让判据失效：

- 看门狗 2000ms 到期（`CheckHoldThreshold` 在界面线程 20/250ms 一拍，或每颗键的最前面）；
- 按下非空格键（`KeyEvents.cs:150`）；
- 设置重载（`SpaceArm.cs:251-254` / `:337`）；
- `ResetTriggerState` / 钩子重装（`RestartHook` → `ResetTriggerState("钩子重装")`，
  而 `RestartHook` 同时会被看护后台线程 `AppHost.HookHost.cs:1086` 和界面线程
  `HotkeyEngine.cs:1400` 调起）；
- `YieldSnippetToPopup`（Qbar 打开时）。

窗口有多大取决于泵的滞后量。泵线程在 `KeyEvent?.Invoke` 里跑的是**整套引擎判定**，
其中包含 `Thread.Sleep(30)`（`HotkeyEngine.Bindings.cs:745`）与多次 40ms 超时的
`SendMessageTimeout`（`TextMirror.TryReadTail`），所以一次别名展开期间泵可以滞后数百毫秒。

另外，环形队列满时 `push_event` 直接丢事件并 `DROPPED++`（`lib.rs` 的 `push_event`），
那一颗被原生吞掉的空格连 C# 都看不到 —— 判据同样失效（既不补发也不展开）。

### 影响

用户按了空格，屏幕上**什么都没有**（空格被永久吞掉）：既没有展开，也没有补发。
这正是 `SpaceArm.cs:33-46` 的「安全底线」第 2 条要杜绝的情况。
现场特征：日志里能看见 `[片段] 预装吞空格`，但没有对应的展开记录，也没有 `补发空格`。

### 修复方案

before（`KeyboardHook.cs:723-727`）

```csharp
try
{
    /* 返回值忽略：吞键在原生层按表执行，这里只做判定与状态更新。 */
    KeyEvent?.Invoke((int)e.Vk, down, e.Level);
}
```

after

```csharp
try
{
    /* 返回值忽略：吞键在原生层按表执行，这里只做判定与状态更新。
     * 但"这一条在原生层被吞了"是**事实**，必须原样交给引擎 ——
     * 预装吞空格的补发判据只能靠它（见 HotkeyEngine.OnKeyEventCore）。 */
    KeyEvent?.Invoke((int)e.Vk, down, e.Level, (e.Flags & 0x8000_0000u) != 0);
}
```

（`KeyEvent` 换成 `Func<int, bool, int, bool, bool>`，或新增一个并列事件
`KeySwallowed`；托管钩子那条 `HookCallback` 传 `false`。）

before（`HotkeyEngine.KeyEvents.cs:106`）

```csharp
bool spaceSwallowedByTable = down && vk == VkSpace && _snippetSpaceArmed;
```

after

```csharp
/* ★ 判据换成原生给的事实：FLAG_SWALLOWED。
 * _snippetSpaceArmed 只是"我们希望下一颗空格被吞"，与"这一颗实际被吞了吗"
 * 是两件事 —— 两者之间隔着环形队列与泵滞后，任何一次 disarm 都会让推断失效。 */
bool spaceSwallowedByTable = down && vk == VkSpace && swallowedByNative;
```

`_snippetSpaceArmed` 保留原用途（决定**要不要**预装、`RefreshSnippetSpaceArming`），
不再兼职「刚才那颗吞没吞」的判据。

### 验证方法

1. 自检：给引擎喂一颗 `vk=0x20, down=true, swallowedByNative=true` 的事件，
   同时把 `_snippetSpaceArmed` 置 false，断言 `ReinjectSnippetSpace` 仍被调用一次
   （当前实现不会）。
2. 自检：喂 `swallowedByNative=false` 且 `_snippetSpaceArmed=true`，断言**不**补发
   （否则会多一个空格）。
3. 真机复现：打完 `;ipdv` 后**先切一次窗口再切回来**（触发 disarm），然后按空格，
   修前空格丢失、修后正常。
4. 压力：连续展开 20 次别名并同时快速打字，统计「预装吞空格」条数与「补发空格」+「展开」条数之和，
   修后两者必须相等。

### 对照上游

- AutoHotkey：`hook.cpp` 的低级钩子回调里，`CallNextHookEx` 之前就把
  「这一下要不要吞」算完并把结果记进 `keybd_ignore`/`hsend` 之类的账本；
  抬起侧靠**同一份账本**判断（`hook.cpp` 的 `KEY_UP` 分支），从不用「当前配置是什么」去反推。
- 本仓库原生侧其实已经是这个模型：`SWALLOWED_DOWN` 粘滞位图（`lib.rs:244-292`）就是那份账本，
  而 `FLAG_SWALLOWED` 是它对外的读数 —— C# 却没读。

---

## BUG-05 · `NativeHook` 引用计数与 `_started` 不是原子的一对；`RestartHook()` 在界面线程与看护后台线程并发

**严重级别**：P2

### 位置

**(a) `_started` 是普通 `bool`，无 `volatile`、无锁** — `src/InputPlus/Core/Input/NativeHook.cs:105-126`

```csharp
private static bool _started;
…
private static int _refs;
…
/// <summary>原生钩子当前是否可用（启动成功且句柄在手）。</summary>
public static bool IsActive => _started && iphook_is_running() != 0 && iphook_hook_installed() != 0;
```

**(b) `TryStart` / `Stop` 各自读 `_started`，中间没有临界区** — `NativeHook.cs:148-220`

```csharp
public static bool TryStart()
{
    if (_started)
    {
        /* 已经有别人在用：只加一份引用，绝不重复 iphook_start。 */
        Interlocked.Increment(ref _refs);
        return IsActive;
    }

    try
    {
        int rc = iphook_start();
        if (rc != 0) { … return false; }
        _started = true;
        Interlocked.Exchange(ref _refs, 1);   // 首启：记第一份引用
        …
        return IsActive;
    }
    …
}

public static void Stop()
{
    if (!_started)
    {
        return;
    }

    int left = Interlocked.Decrement(ref _refs);
    if (left > 0) return;
    if (left < 0) Interlocked.Exchange(ref _refs, 0);
    try
    {
        iphook_swallow_clear();
        Array.Clear(LastMask);
        iphook_stop();
    }
    catch (Exception ex) { CoreLog.Swallow(ex, "停止原生钩子"); }
    finally
    {
        _started = false;
        Interlocked.Exchange(ref _refs, 0);   // ← 会抹掉并发 TryStart 刚加的那一份
    }
}
```

**(c) `KeyboardHook.Restart()` 在原生模式下会 `Stop(); Sleep(80); Start()`** — `src/InputPlus/Core/Input/KeyboardHook.cs:1635-1660`

```csharp
public void Restart()
{
    if (_nativeMode)
    {
        bool mouseThreadAlive = _threadId != 0 && _thread is { IsAlive: true };
        …
        if (NativeHook.IsActive)
        {
            NativeHook.Rearm();
            return;
        }

        CoreLog.Warn("[钩子] 原生键盘钩子已不在（IsActive=false）：整体重装");
        Stop();
        Thread.Sleep(80);
        Start(_mouseOnly);
        return;
    }
```

**(d) `RestartHook()` 的两类调用线程**

- **界面线程**（Raw Input 的 `HwndSource` 钩子 → `KeyObserved` → `FeedFromRaw`）
  — `src/InputPlus/Core/Input/HotkeyEngine.cs:1398-1402`：

  ```csharp
  try
  {
      RestartHook();
      CoreLog.Info("已尝试重装键盘钩子（恢复后会自动接管，不用重启程序）");
  }
  ```

- **看护后台线程**（`Task.Run` → `CheckHookTraffic`）
  — `src/InputPlus/UI/AppHost.HookHost.cs:1083-1087`：

  ```csharp
  else if (RawReplayPolicy.ShouldRestartHook(_lastHookRestartMs, now))
  {
      _lastHookRestartMs = now;
      Engine.RestartHook();
  }
  ```

  `PumpHookTraffic` 把 `CheckHookTraffic` 放到 `Task.Run`（`AppHost.HookHost.cs:214-224`）。

**这两条路径的触发条件高度重合**：`CheckHookTraffic` 只在「钩子一个键都没收到、
Raw Input 却收到 ≥6 颗、持续 ≥3 秒」时判定失联；而 `FeedFromRaw` 的 `RestartHook`
恰好在「钩子静默满 10 秒、切到 Raw 兜底」那一刻触发。也就是说**同一个失联现场，
两条线程会在同一时间窗里各调一次 `RestartHook()`**。

### 根因

`TryStart` / `Stop` 的引用计数是原子的，但「先看 `_started`，再决定加不加引用 / 减不减引用」
这个**判断-动作对**不是原子的，`_started` 也不是 `volatile`。可能的交错：

- 线程 A（界面线程）进 `TryStart`：读到 `_started == false`（B 还没停完），
  准备调 `iphook_start()`；
- 线程 B（后台线程）在 `Stop()` 的 `finally` 里执行 `_started = false; Interlocked.Exchange(ref _refs, 0);`
  ——把 A 之后可能加上的引用抹成 0；
- A 接着 `_started = true; Interlocked.Exchange(ref _refs, 1);` ——此时 A 认为自己是唯一持有者。

更糟的一种：A 读到 `_started == true` → `Interlocked.Increment(ref _refs)`（变成 2）→
`return IsActive`；而 B 的 `Stop()` 恰好已经 `Decrement` 到 1 并 `return`（认为还有人用），
A 拿到的 `IsActive` 却是 false → `TryStartNative` 返回 false → **A 退回托管 C# 钩子**
（`KeyboardHook.cs:477-485`），于是同一个进程里同时存在原生钩子与托管钩子，
同一个按键被两条链各判一次；同时 A 的那一份引用永远没人还（`_ownsNative` 只在成功时置真），
原生钩子此后再也停不掉。

这正是 v1.7.90 那次 P0 回归（「手势复用钩子把进程级原生钩子一起停掉」）的**同型隐患**：
引用计数只是把「停错」的概率降低了，没有消除「判断与动作之间有窗口」这件事。

### 影响

- 引擎以为在原生模式、钩子其实已停（或反之）→ 吞键表与层状态不同步，
  表现是「按了没反应」或「按键漏给前台」。
- 原生钩子 + 托管钩子并存 → 同一按键被两条链各判一次 → 动作双触发
  （历史上「按一下打开两个 QQ」的事故同型）。
- 引用泄漏 → 原生钩子无法停止，`iphook_stop()` 永远不执行，钩子线程与看门狗线程常驻。

### 修复方案

before（`NativeHook.cs:105/148-220`）

```csharp
private static bool _started;
…
public static bool TryStart()
{
    if (_started) { Interlocked.Increment(ref _refs); return IsActive; }
    …
}

public static void Stop()
{
    if (!_started) return;
    int left = Interlocked.Decrement(ref _refs);
    …
}
```

after

```csharp
private static volatile bool _started;
/// <summary>_started 与 _refs 的判断-动作必须成对原子：单独一个原子计数不够。</summary>
private static readonly object LifecycleGate = new();

public static bool TryStart()
{
    lock (LifecycleGate)
    {
        if (_started)
        {
            Interlocked.Increment(ref _refs);
            return IsActive;
        }
        try
        {
            int rc = iphook_start();
            if (rc != 0) { CoreLog.Warn($"[原生钩子] 启动失败，rc={rc}，沿用 C# 钩子"); return false; }
            _started = true;
            Interlocked.Exchange(ref _refs, 1);
            Array.Clear(LastMask);
            try { iphook_set_release_after_ms(0); } catch { }
            return IsActive;
        }
        catch (DllNotFoundException) { … }
        catch (EntryPointNotFoundException ex) { … }
        catch (Exception ex) { … }
    }
}

public static void Stop()
{
    lock (LifecycleGate)
    {
        if (!_started) return;
        int left = Interlocked.Decrement(ref _refs);
        if (left > 0) return;
        if (left < 0) Interlocked.Exchange(ref _refs, 0);
        try { iphook_swallow_clear(); Array.Clear(LastMask); iphook_stop(); }
        catch (Exception ex) { CoreLog.Swallow(ex, "停止原生钩子"); }
        finally { _started = false; Interlocked.Exchange(ref _refs, 0); }
    }
}
```

再在 `KeyboardHook.Restart()`（`:1640-1659`）外面加一把实例级重入锁，
让「Stop → Sleep(80) → Start」这一段对同一实例串行（跨实例仍靠上面的 `LifecycleGate`）。

> 另注：`_started == true` 但 `IsActive == false` 时 `TryStart` 仍 `+1` 却返回 false，
> 调用方退回托管钩子、这一份引用无人归还 —— 上面 after 的锁**不能**修掉这一格
> （它不是竞态，是设计）。建议在 `TryStart` 里补一句：
> `if (_started && !IsActive) { /* 钩子已被摘：先停干净再重装，而不是加一份孤儿引用 */ }`。

### 验证方法

1. 自检（并发压测）：起 8 条线程，循环 `NativeHook.TryStart()` / `Stop()` 各 2000 次，
   断言结束时 `_refs == 0 && !_started && iphook_is_running() == 0`；
   再断言整个过程里 `iphook_start` 的成功次数与 `iphook_stop` 的成功次数相等
   （需要给这两个 P/Invoke 加计数探针）。
2. 真机：`CLP_HOOK_STRIP_AFTER=2` + 一边快速打字（触发 `FeedFromRaw` 的 `RestartHook`），
   观察日志里是否出现「已切到原生模式」与「钩子已退出」交错；修后应严格成对。
3. 回归：`--selftest` 全量；`NativeHook.Describe()` 的引用计数在自检结束时应为 0。

### 对照上游

- AutoHotkey：`hook.cpp` 的钩子装卸都在**钩子线程自己**上串行执行
  （`SetWindowsHookEx`/`UnhookWindowsHookEx` 由 `HookThread` 一条消息循环驱动），
  不存在「两条线程同时装卸同一份全局状态」。
- 本仓库自己的事故注释：`NativeHook.cs:107-120`（v1.7.90 P0）与
  `KeyboardHook.cs:49-58`（`_ownsNative`）——两次修复都只处理了「谁有资格停」，
  没有处理「判断与动作之间的窗口」。

---

## BUG-06 · `SWALLOWED_DOWN` 粘滞位图在会话切换 / 锁屏 / 睡眠唤醒后不清 —— v1.7.88 的 K3 复位漏了这一格

**严重级别**：P2

### 位置

**(a) 抬起侧只看这份位图** — `src/iphook/src/lib.rs:244-292`

```rust
static SWALLOWED_DOWN: [AtomicU64; 4] = [const { AtomicU64::new(0) }; 4];

#[inline]
fn mark_swallowed_down(vk: u32) {
    if vk < 256 {
        SWALLOWED_DOWN[(vk / 64) as usize].fetch_or(1u64 << (vk % 64), Ordering::Relaxed);
    }
}

#[inline]
fn take_swallowed_down(vk: u32) -> bool {
    if vk >= 256 { return false; }
    let w = (vk / 64) as usize;
    let bit = 1u64 << (vk % 64);
    SWALLOWED_DOWN[w].fetch_and(!bit, Ordering::Relaxed) & bit != 0
}

#[inline]
fn finalize_swallow(vk: u32, down: bool, level: i32, by_table: bool) -> bool {
    if level >= 0 { return by_table; }
    if down {
        if by_table { mark_swallowed_down(vk); }
        by_table
    } else {
        take_swallowed_down(vk)      // ← 抬起**只看**位图，与 SWALLOW_ENABLED / 当前表无关
    }
}
```

**(b) 只有两处会清它** — `lib.rs:715-722`（重装钩子）与 `:1148-1157`（清空整张表）

```rust
fn install_hook() -> Option<...> {
    unsafe {
        /* 重装（含看门狗修复性重装）时把"按下被吞"的账清掉。 */
        for w in SWALLOWED_DOWN.iter() { w.store(0, Ordering::Relaxed); }
        …
```

```rust
pub extern "C" fn iphook_swallow_clear() {
    for w in SWALLOW_MODS.iter() { w.store(0, Ordering::Relaxed); }
    for w in SWALLOWED_DOWN.iter() { w.store(0, Ordering::Relaxed); }
    SWALLOW_ENABLED.store(false, Ordering::Relaxed);
}
```

**(c) v1.7.88 新加的会话/电源复位只清了 `PHYS_MODS`** — `src/iphook/src/lib.rs:1186-1195`

```rust
pub extern "C" fn iphook_release_mods_now() -> u32 {
    let mods = PHYS_MODS.load(Ordering::Relaxed);
    if mods == 0 { return 0; }
    release_modifiers(mods);
    PHYS_MODS.store(0, Ordering::Relaxed);
    mods.count_ones()
}
```

**(d) 调用方** — `src/InputPlus/Core/Input/InputSafety.cs:163-205`

```csharp
public static void InstallSessionWatch()
{
    if (Interlocked.Exchange(ref _sessionWatchInstalled, 1) != 0) return;
    try
    {
        Microsoft.Win32.SystemEvents.SessionSwitch += (_, e) =>
        {
            try
            {
                CoreLog.Info($"[输入] 会话切换（{e.Reason}）→ 复位修饰键与按下状态");
                ResetAfterSessionChange("会话切换");
            }
            catch (Exception ex) { CoreLog.Swallow(ex, "会话切换复位"); }
        };
        Microsoft.Win32.SystemEvents.PowerModeChanged += (_, e) =>
        {
            if (e.Mode != Microsoft.Win32.PowerModes.Resume) return;
            try
            {
                CoreLog.Info("[输入] 系统从睡眠唤醒 → 复位修饰键与按下状态");
                ResetAfterSessionChange("睡眠唤醒");
            }
            catch (Exception ex) { CoreLog.Swallow(ex, "唤醒复位"); }
        };
    }
    …
}

public static void ResetAfterSessionChange(string reason)
{
    try { ReleaseAll(); } catch (Exception ex) { CoreLog.Swallow(ex, reason + "：补发抬起"); }
    try { NativeHook.ReleaseModifiersNow(); } catch (Exception ex) { CoreLog.Swallow(ex, reason + "：清原生修饰键"); }
}
```

（`InstallSessionWatch` 由 `src/InputPlus/UI/AppHost.cs:601` 调起，是活的。）

### 根因

`InputSafety.cs:145-161` 的注释把这条路径的动机写得很清楚：
「Win+L 锁屏再解锁、或者切换用户回来之后，偶尔"Ctrl 像是一直按着"……根因是钩子在那段时间里
收不到抬起事件」。K3 的复位做了两件事：补发抬起（`ReleaseAll`）+ 清 `PHYS_MODS`
（`iphook_release_mods_now`）。但**同一个原因也会让 `SWALLOWED_DOWN` 留下陈旧位**：

- 进层时按下的键（`by_table == true`）被 `mark_swallowed_down` 记了一位；
- 锁屏 / 会话切换 / 睡眠期间，那颗抬起**永远收不到**；
- 位留在原地；
- 用户回来后**下一次**按同一颗键：按下按当前表判定（可能放行、不 mark），
  抬起走 `take_swallowed_down` → 读到陈旧位 → **抬起被吞**；
- 前台收到一颗「没有按下的抬起」的反面：按下漏出去了、抬起被吃掉 →
  前台认为这颗键**一直按着**（自动重复 / 后续按键全变成它的组合）。

这正是 `lib.rs:264-273` 注释里描述的 1.7.72 现场（「前台从此认为 A 一直按着」），只是换了个触发原因。
而 `install_hook` / `iphook_swallow_clear` 都不在锁屏/唤醒这条路径上。

### 影响

锁屏解锁 / 切换用户 / 睡眠唤醒之后，某一颗键（最可能是层内常用的那一颗）被系统认为一直按着：
自动重复、点击变多选、拖拽变复制 —— 与 K3 想修的症状同型，但 K3 没修到。

### 修复方案

before（`src/iphook/src/lib.rs:1186-1195`）

```rust
pub extern "C" fn iphook_release_mods_now() -> u32 {
    let mods = PHYS_MODS.load(Ordering::Relaxed);
    if mods == 0 { return 0; }
    release_modifiers(mods);
    PHYS_MODS.store(0, Ordering::Relaxed);
    mods.count_ones()
}
```

after

```rust
pub extern "C" fn iphook_release_mods_now() -> u32 {
    let mods = PHYS_MODS.load(Ordering::Relaxed);
    /* ★ 会话切换/锁屏/唤醒期间抬起事件收不到：PHYS_MODS 与 SWALLOWED_DOWN
     * 都会留陈旧值。前者让"我们以为按着"，后者让"下一次抬起被误吞"
     * （前台收到没有按下的抬起 → 认为键一直按着）。两格必须一起清。 */
    for w in SWALLOWED_DOWN.iter() {
        w.store(0, Ordering::Relaxed);
    }
    if mods == 0 { return 0; }
    release_modifiers(mods);
    PHYS_MODS.store(0, Ordering::Relaxed);
    mods.count_ones()
}
```

（清 `SWALLOWED_DOWN` 的最坏后果是「漏一颗没有按下的抬起」，与 `install_hook` 那条既有取舍一致，
比「前台卡键」安全。）

### 验证方法

1. Rust 单测（`lib.rs` 的 `mod tests` 已有 3 例，新增第 4 例）：
   `PHYS_MODS.store(MOD_LCTRL)` + `mark_swallowed_down(0x41)` → 调 `iphook_release_mods_now()`
   → 断言 `take_swallowed_down(0x41) == false`。
2. 真机：进层（按住 Caps）→ 按一颗层内键 → **不松手**直接 Win+L 锁屏 → 解锁 → 松手。
   修前该键在记事本里会持续自动重复；修后正常。
3. 回归：现有 3 个 Rust 测试 + `--selftest` 全量。

### 对照上游

- AutoHotkey：`hook.cpp:1926-1982` 对 Win+L 与 Ctrl+Alt+Del 各做一次 `ResetHook(true)`，
  把**整份钩子状态**（含 `keybd_ignore` / 修饰键账本 / 待回声队列）一起清 ——
  本仓库 `InputSafety.cs:150-156` 的注释正是引用了这一段，但只清了其中一格。
- 本仓库原生侧自己的取舍说明：`lib.rs:715-722`（`install_hook` 清账）与 `:264-273`
  （为什么抬起必须只看账本）——两处都承认「陈旧位 = 卡键」。

---

## BUG-07 · `InputSender.SendCount` 在启动静默期 / `DryRun` 返回「全部成功」，把 `TapAll` 的「实际落地数」契约打破

**严重级别**：P2

### 位置

**(a) 静默期与干跑都返回「装全成功」** — `src/InputPlus/Core/Input/InputSender.cs:225-241`

```csharp
private static int SendCount(INPUT[] inputs)
{
    if (BeforeSendForTest is { } probe) probe();

    if (inputs.Length == 0 || DryRun) return inputs.Length;

    if (DateTime.Now < QuietUntil)
    {
        if (!_quietBlockLogged)
        {
            _quietBlockLogged = true;
            CoreLog.Warn("[注入] 启动静默期内拦下一次注入（可能是这次启动的杂键来源）");
        }
        return inputs.Length;      // ← 一个事件都没发，却报告"全部插入"
    }
```

**(b) `TapAll` 把这个数当成「真的落地了几对」** — `InputSender.cs:938-960`

```csharp
public static int TapAll(int vk, int times)
{
    if (times <= 0) return 0;
    if (TapAllForTest is { } spy) return Math.Clamp(spy(vk, times), 0, times);
    if (IsMouseVk(vk))
    {
        for (int i = 0; i < times; i++) Tap(vk);
        return times;              // ← 鼠标分支同样不看返回值
    }
    var arr = new INPUT[times * 2];
    for (int i = 0; i < times; i++)
    {
        arr[i * 2] = KeyInput(vk, false);
        arr[i * 2 + 1] = KeyInput(vk, true);
    }
    return SendCount(arr) / 2;
}
```

**(c) 兜底安全网依赖这个数** — `src/InputPlus/Core/Input/HotkeyEngine.SpaceArm.cs:315-329`

```csharp
private void ReinjectSnippetSpace(string reason)
{
    try
    {
        int sent = InputSender.TapAll(VkSpace, 1);
        if (sent < 1)
        {
            CoreLog.Warn($"[片段] 补发空格失败（{reason}）：SendInput 没接住 —— 这一颗空格丢了");
            return;
        }
        Interlocked.Increment(ref _snippetSpaceReinjects);
        CoreLog.Info($"[片段] 补发空格（{reason}）：预装的吞键没有对应的展开，把空格还给前台");
    }
```

**(d) 静默期是启动后 2 秒** — `src/InputPlus/UI/AppHost.cs:529-530`

```csharp
/* 启动头两秒不许注入：这是"启动后莫名打出一个字母"的物理保险。 */
Core.Input.InputSender.QuietUntil = DateTime.Now.AddSeconds(2);
```

**(e) 同一份返回值也驱动回删记账** — `src/InputPlus/Core/Input/HotkeyEngine.Bindings.cs:719-745`

```csharp
int inserted = InputSender.TapAll(0x08, deleteCount);   // Backspace
if (inserted < deleteCount)
{
    int missing = deleteCount - inserted;
    int retried = InputSender.TapAll(0x08, missing);
    …
}
SnippetDeletesForTest += inserted;
```

### 根因

`Send`（老 API，返回 `bool`）在静默期返回 `true` 是**故意的**（「拦下一次注入」在语义上不算失败）。
但 v1.7.96 把同一段改成了 `SendCount`（返回「真的插进输入队列的事件条数」），
并让 `TapAll` 直接把这个数除以 2 当作「实际落地了几对」—— 于是静默期与 `DryRun` 下
`TapAll` 会**撒谎**：报告 `times` 对全部落地，实际一个都没发。

`TapAllForTest` 这个自检缝的存在（`InputSender.cs:479-485`）说明作者已经意识到
「`DryRun` 下永远走不到少发分支」是假绿；但**生产路径的静默期**是同一类假绿，
而静默期是活的（`AppHost.cs:530`）。

### 影响

1. **空格丢失**：启动后 2 秒内如果用户恰好打完一条触发词并按空格（预装已吞），
   `ReinjectSnippetSpace` 会报告「补发成功」并计数，而实际一颗空格都没发出去 ——
   用户按的空格彻底消失，且日志显示一切正常。
2. **回删记账失真**：静默期内 `inserted == deleteCount`，于是
   `RemoveSnippetLeftover` / `SnippetDeletesForTest` 都以为删干净了，
   「少删不能静默」那条补救（`Bindings.cs:727-737`）永远不触发，触发词永久残留在屏幕上。
3. 自检里 `TapAllForTest` 掩盖了这一点（它绕过 `SendCount`）。

### 修复方案

before（`InputSender.cs:229-241`）

```csharp
if (inputs.Length == 0 || DryRun) return inputs.Length;

if (DateTime.Now < QuietUntil)
{
    if (!_quietBlockLogged)
    {
        _quietBlockLogged = true;
        CoreLog.Warn("[注入] 启动静默期内拦下一次注入（可能是这次启动的杂键来源）");
    }
    return inputs.Length;
}
```

after

```csharp
if (inputs.Length == 0) return 0;

/* ★ 返回值是"真的插进输入队列的条数"，不是"请求了几条"。
 * 静默期与干跑一个事件都没发 → 必须报 0，否则 TapAll 的调用方
 * （补发空格 / 回删记账）会把"没发"当成"发全了"，兜底形同虚设。 */
if (DryRun) return inputs.Length;      // 干跑只出现在自检/渲染：那里"假装成功"是既定语义

if (DateTime.Now < QuietUntil)
{
    if (!_quietBlockLogged)
    {
        _quietBlockLogged = true;
        CoreLog.Warn("[注入] 启动静默期内拦下一次注入（可能是这次启动的杂键来源）");
    }
    return 0;
}
```

（`Send` 是 `SendCount(inputs) == inputs.Length`，静默期下会变成 `false` ——
需要一并把「静默期不算失败」的语义搬到 `Send`：给它加一个 `out bool muted` 或
让 `Send` 保留老语义 `=> SendCount(inputs) >= 0`。最简单：
`private static bool Send(params INPUT[] inputs) => SendCount(inputs) == inputs.Length || SendingMuted;`。）

`TapAll` 的鼠标分支同理：`for (...) Tap(vk);` 之后应累计 `Send` 的实际结果，而不是 `return times`。

### 验证方法

1. 自检：`SelfTest.Input.cs:447-464` 已经会设 `QuietUntil = Now + 5s`；
   在那个用例里加一条断言：`InputSender.TapAll(0x20, 1) == 0`（当前返回 1）。
2. 自检：静默期内调 `ReinjectSnippetSpace`（经由引擎的预装路径），
   断言 `SnippetSpaceReinjectsForTest` **不增长** 且日志出现「补发空格失败」。
3. 真机：把 `AppHost.cs:530` 的 2 秒临时改成 30 秒，启动后立刻在记事本里打
   `;ipdv` + 空格 → 修前日志写「补发空格」但屏幕无空格；修后日志写「补发空格失败」，
   两者都能一眼区分。
4. 回归：`--selftest` 全量（`TapAllForTest` 那条缝不受影响）。

### 对照上游

- AutoHotkey：`Send` 系列在 `SendInput` 之后会读 `GetLastError` 并在失败时
  写 `ErrorLevel`/`A_LastError`；「被上层拦下」与「发出去了」是两个不同的结果。
- 本仓库自己的设计意图：`InputSender.cs:217-224` 与 `:479-485` 的注释明确写
  「`SendCount` 带回真的插进输入队列的事件条数」「老代码发了不看」——
  静默期那一格与这个意图直接矛盾。

---

# P3

## BUG-08 · `SmoothScrollService` 的 `HWND → 程序路径` 缓存不校验句柄复用

**严重级别**：P3

### 位置

`src/InputPlus/Core/Scroll/SmoothScrollService.cs:152` 与 `:525-566`

```csharp
/// <summary>HWND → 程序完整路径。异步解析写、钩子线程读。</summary>
private static readonly System.Collections.Concurrent.ConcurrentDictionary<IntPtr, string> AppPathByHwnd = new();
```

```csharp
if (AppPathByHwnd.TryGetValue(hwnd, out string? cached))
{
    _targetApp = cached;
    _targetAppReady = true;
    return;
}

QueueAppResolve(hwnd);   // 这一格先用"未知"（放行），下一格就有答案
```

```csharp
System.Threading.ThreadPool.UnsafeQueueUserWorkItem(static state =>
{
    IntPtr w = (IntPtr)state!;
    try
    {
        IntPtr root = NativeMethods.GetAncestor(w, 2 /* GA_ROOT */);
        if (root == IntPtr.Zero) root = w;
        uint pid = NativeMethods.GetWindowThreadProcessId(root, out _);
        string app = WindowService.GetProcessPath(pid) ?? "";
        if (AppPathByHwnd.Count > 512) AppPathByHwnd.Clear();   // 简单上限，够了
        AppPathByHwnd[w] = app;
    }
    catch { }
    finally { AppResolving.TryRemove(w, out _); }
}, hwnd);
```

唯一的清理点是「例外表变了」（`:671-676`）：

```csharp
_targetHwnd = IntPtr.Zero;      // 例外表变了，缓存的解析结果也可能过期
_targetClass = "";
_targetApp = "";
_targetAppReady = false;
AppPathByHwnd.Clear();
```

### 根因

`HWND` 是**可复用**的：窗口销毁后，Windows 会把同一个句柄值分配给后来创建的窗口。
缓存以 `HWND` 为键、值是「那个窗口所属进程的可执行文件路径」，且**不校验进程是否还是同一个**。
用户开着「按程序例外」时，滚动到旧窗口已销毁、句柄被新进程复用的窗口上，
会用**旧程序**的例外规则处理新窗口。

`:561` 的「`Count > 512` 就 `Clear()`」是容量上限，不是失效策略；
线程池工作项还是 `static state =>`，在 `QueueAppResolve` 返回之后才异步执行，
此时 `w` 指向的窗口可能已经销毁 —— 写进缓存的是「那个已死窗口的 pid」。

### 影响

按程序例外规则被套到错误的程序上（平滑滚动对某个程序意外生效或意外失效）。
概率低（需要句柄复用 + 用户配了程序例外），但症状很难归因。

### 修复方案

before（`SmoothScrollService.cs:562`）

```csharp
AppPathByHwnd[w] = app;
```

after

```csharp
/* HWND 会被系统复用：写缓存时连 pid 一起记，读的时候校验。
 * 句柄已销毁（IsWindow == false）或 pid 变了 → 当作未命中。 */
AppPathByHwnd[w] = new WindowAppInfo(app, pid, Environment.TickCount64);
```

读端（`:529`）：

```csharp
if (AppPathByHwnd.TryGetValue(hwnd, out WindowAppInfo cached)
    && cached.Pid == NativeMethods.GetWindowThreadProcessId(hwnd, out _)
    && Environment.TickCount64 - cached.AtMs < 60_000)
{
    _targetApp = cached.App;
    _targetAppReady = true;
    return;
}
AppPathByHwnd.TryRemove(hwnd, out _);   // 失效条目顺手清掉
QueueAppResolve(hwnd);
```

（`GetWindowThreadProcessId` 是一次跨进程但不进内核的调用，代价可忽略；
`IsWindow` 更快，可用它先做一次存活判定。）

### 验证方法

1. 自检：给 `AppPathByHwnd` 写一条 `(hwnd=0x1234, app="A.exe", pid=100)`，
   再用 `pid=200` 读同一 `hwnd`，断言不命中（当前实现会命中）。
2. 真机：开两个不同程序、反复关闭/打开第三个程序让句柄复用，观察 `holddrag.log` / 滚动日志里
   「目标程序」那一行是否与实际窗口一致。

### 对照上游

- 上游 SmoothScroll（反编译 `FUN_140069ba0`）每次换窗口都重新 `OpenProcess` +
  `QueryFullProcessImageNameW`，**不缓存** —— 本仓库为了把 `OpenProcess` 挪出钩子回调
  （`SmoothScrollService.cs:130-147` 的 S1 改造）引入了缓存，但没带上失效判据。
  该改造本身是对的（钩子回调不能进内核），只是缓存键选得不够安全。

---

## BUG-09 · `iphook` 的粘滞位图按 `vk` 记 1 位，主回车与小键盘回车共用同一位

**严重级别**：P3

### 位置

`src/iphook/src/lib.rs:244-261`（按 vk 的 256 位图）与 `:585-602`（`normalize_numpad`）

```rust
static SWALLOWED_DOWN: [AtomicU64; 4] = [const { AtomicU64::new(0) }; 4];

#[inline]
fn mark_swallowed_down(vk: u32) {
    if vk < 256 {
        SWALLOWED_DOWN[(vk / 64) as usize].fetch_or(1u64 << (vk % 64), Ordering::Relaxed);
    }
}
```

```rust
fn normalize_numpad(vk: u32, sc: u32, extended: bool) -> u32 {
    if extended {
        return vk;
    }
    match sc {
        0x47 => 0x67, // Numpad7
        …
        0x53 => 0x6E, // NumpadDel
        _ => vk,
    }
}
```

`finalize_swallow` 的抬起侧（`:275-292`）用 `take_swallowed_down(vk)`，一颗按下只对应一颗抬起。

### 根因

`normalize_numpad` 把小键盘的 0x47–0x53 归一成独立 vk（0x60–0x6E），但**主回车与小键盘回车
都落在 `0x0D`**（主回车 `sc=0x1C, extended=false` 不在匹配表里 → 原样返回 `0x0D`；
小键盘回车 `sc=0x1C, extended=true` → 提前 `return vk` 也是 `0x0D`）。
两颗**不同的物理键**共用位图里的同一位，而 `take_swallowed_down` 的语义是「一颗按下只对应一颗抬起」。

交错示例（层里绑了 `caps_enter`，掩码只在「无修饰键」时吞）：

1. 按住 Shift，按主回车 → `by_table == false`（放行），**不 mark**；
2. 松开 Shift，按小键盘回车 → `by_table == true`（吞），**mark 0x0D**；
3. 松开主回车 → `take_swallowed_down(0x0D)` 返回 **true** → **主回车的抬起被吞**，
   而它的按下是放行了的；
4. 前台认为主回车一直按着（自动重复 / 后续按键全变成它的组合）。

同类还有：两把同型号键盘的同一颗键（`vk` 相同）同时按下。

### 影响

低概率（需要两颗同 `vk` 的物理键 + 两次按下之间吞键表状态变化），
但一旦命中就是「前台卡键」—— 与 `lib.rs:264-273` 记录的 1.7.72 现场同型。

### 修复方案

before（`lib.rs:244-261`）

```rust
static SWALLOWED_DOWN: [AtomicU64; 4] = [const { AtomicU64::new(0) }; 4];

#[inline]
fn mark_swallowed_down(vk: u32) { … }

#[inline]
fn take_swallowed_down(vk: u32) -> bool { … }
```

after

```rust
/* 键身份用 (vk, scanCode) 而不是光 vk：主回车 / 小键盘回车 vk 相同但物理上是两颗键，
 * 共用 1 位会让"没被吞的那颗"的抬起被误吞（前台卡键）。
 * 256 vk × 扫描码高 8 位（0xFF00 段足够区分）→ 用一个小 HashMap 或 256×16 的位图。 */
static SWALLOWED_DOWN: [AtomicU64; 4] = [const { AtomicU64::new(0) }; 4];
static SWALLOWED_DOWN_EXT: [AtomicU64; 4] = [const { AtomicU64::new(0) }; 4];  // extended 位

#[inline]
fn mark_swallowed_down(vk: u32, extended: bool) {
    if vk < 256 {
        let table = if extended { &SWALLOWED_DOWN_EXT } else { &SWALLOWED_DOWN };
        table[(vk / 64) as usize].fetch_or(1u64 << (vk % 64), Ordering::Relaxed);
    }
}

#[inline]
fn take_swallowed_down(vk: u32, extended: bool) -> bool { …同样的表选择… }
```

`finalize_swallow` 与调用点（`lib.rs:670` 附近）一并把 `extended` 传进去。
`install_hook` / `iphook_swallow_clear` / `iphook_release_mods_now`（见 BUG-06）两张表都清。

### 验证方法

1. Rust 单测：模拟 `(0x0D, extended=false)` 放行 + `(0x0D, extended=true)` 吞，
   断言松开第一颗时 `take_swallowed_down(0x0D, false) == false`。
2. 真机：层里绑 `caps_enter`；按住 Shift 按主回车 → 松 Shift → 按小键盘回车 → 先松主回车。
   修前记事本里主回车会持续重复；修后正常。
3. 回归：现有 3 个 Rust 测试。

### 对照上游

- AutoHotkey：`hook.cpp` 的按键账本以「扫描码 + 扩展位」为键（`sc` 与 `extended` 都进结构体），
  不是光看 `vk` —— 这也是它能同时处理主回车/小键盘回车的原因。
- 本仓库 `lib.rs:585-602` 的 `normalize_numpad` 已经承认「同一个键位在 NumLock 关闭时
  报的是另一个 vk」，说明作者知道 `vk` 不是物理键身份；只是这份认识没有传到粘滞位图。

---

## BUG-10 · `ipglass` 的 L3 降频把 `ACCESS_LOST` 之后的桌面复制重建拖慢 8 倍

**严重级别**：P3

### 位置

`src/ipglass/src/lib.rs:1636-1652`（降频）与 `:903-916`（`capture` 里的错误处理）

```rust
let idle = gl.idle_ticks;
let probe = idle < 8 || idle % 8 == 0;
if probe && gl.capture() {
    gl.blur();
    gl.needs_compose = true;
    gl.idle_ticks = 0;
} else {
    if gl.idle_ticks < 1000 {
        gl.idle_ticks += 1;
    }
}
```

```rust
fn capture(&mut self) -> bool {
    if !self.ensure_duplication() {
        return false;
    }
    unsafe {
        let dupl = self.dupl.clone().unwrap();
        let mut info = DXGI_OUTDUPL_FRAME_INFO::default();
        let mut res: Option<IDXGIResource> = None;
        let first = !self.have_frame;
        let timeout = if self.have_frame { 0 } else { 250 };
        let hr = dupl.AcquireNextFrame(timeout, &mut info, &mut res);
        if hr.is_err() {
            let code = hr.err().unwrap().code().0 as u32;
            // WAIT_TIMEOUT(0x887A0027) = 这一拍没有新帧；ACCESS_LOST = 需要重建
            if code == 0x887A0027 {
                return false; // 这一拍没有新帧
            }
            self.dupl = None;
            self.note(&format!("AcquireNextFrame failed: 0x{:08X}", code));
            return false;
        }
```

### 根因

L3 把「抓帧」从每拍降到「连续 8 拍没新画面后每 8 拍一次」。但 `ensure_duplication()`
（重建 `DuplicateOutput`）**只在 `capture()` 里面被调**。桌面复制会话失效的两种典型场景
（分辨率/旋转变化、另一条 `DuplicateOutput` 抢占、全屏程序进出）会让 `AcquireNextFrame`
返回 `ACCESS_LOST`，代码把 `self.dupl = None` 之后返回 `false` —— 而 `idle_ticks` 在
`capture()` 返回 false 时**继续累加**，于是下一次真正去 `ensure_duplication()` 要等 8 拍。

按宿主 60fps 渲染循环算，8 拍 ≈ 133ms；`AcquireNextFrame` 首次超时是 250ms，
再加 `DuplicateOutput` 几十毫秒 —— 桌面切换/改分辨率后玻璃层会黑/灰 150ms 以上，
而 `ipglass_render` 在 `!have_frame` 时返回 `-2`（`:1666-1668`），上层只记一次失败、
下一拍再来，用户看到的是「面板背景变灰一下」。

### 影响

视觉上的短暂灰板，不影响功能。属于「优化引入的恢复延迟」。

### 修复方案

before（`lib.rs:1636-1652`）

```rust
let idle = gl.idle_ticks;
let probe = idle < 8 || idle % 8 == 0;
if probe && gl.capture() {
```

after

```rust
let idle = gl.idle_ticks;
/* 桌面复制会话已失效（dupl == None）时必须每拍都问：
 * 降频只是省掉"桌面静止时白问一次内核"，不是省掉重建。 */
let probe = gl.dupl.is_none() || idle < 8 || idle % 8 == 0;
if probe && gl.capture() {
```

### 验证方法

1. 真机：Qbar 开着时切换显示器分辨率 / 拔插外接屏 / 进全屏游戏再退出，
   记录从 `AcquireNextFrame failed: 0x887A0026` 到下一条 `output rotation = …` /
   成功抓帧的间隔；修前 ≥ 8 拍，修后 ≈ 1 拍。
2. 回归：`--selftest` 里与液态玻璃相关的渲染用例（`docs/screenshots/` 有基线）。

### 对照上游

- liquidDX11：`backdrop.cpp` 每帧无条件 `AcquireNextFrame`，失效就立刻重建 ——
  本仓库的 L3 优化（`lib.rs:1612-1624` 注释）是为了省「静止时每拍一次内核调用」，
  方向正确，但漏了「失效态必须立刻重试」这一格。
- 同文件里 L1/L2 的 `rotation` / `desktop_fmt` 处理（`lib.rs:823-895` / `:955-985`）
  已经把「会话变了要重建」考虑到了，说明作者知道这条路径存在。

---

# 补充审查（第二阶段，覆盖原「未覆盖」清单里的 Triggers.cs / Bindings.cs）

> 以下是报告初稿落盘后追加的一轮。基线、纪律、判定标准与上文完全一致（只读、未构建、未 git 写）。
> 本轮覆盖了初稿列为「未覆盖」的 `HotkeyEngine.Triggers.cs`（263 行改动）与
> `HotkeyEngine.Bindings.cs`（670 行改动）的**改动本体**。
> 结论：这两个文件的改动里**新发现 1 条 Bug（BUG-11）**，其余改动判定无问题（见本节末尾的表格）。
>
> ---
>
> ### ⚠️ 勘误（2026-12-04，QA 复核后由工程师本人更正）
>
> 本条 Bug 的**核心结论成立**（语义翻转 / 两条判据重叠 / `peelOne` 被绕过 / 后缀残留永久不删），
> QA 已逐项独立核实确认。但**下面三处是我的错误，已更正**：
>
> 1. **「多删正文」与屏幕级验收「一次删 3 个会把 `见` 一起吃掉」—— 算术错，撤回。**
>    `ObservedTailLength` 返回的 k 恒等于「尾巴上属于触发词前缀的那几个字符」，删 k 个在数学上**不可能越过匹配边界**：
>    尾巴 `"见;ip"` → `keep=3` → 删掉的正是 `;ip`，`见` 存活。
>    更关键的是：在稳定双读成立的前提下，**新旧实现的删除总量收敛到同一个数**
>    （旧实现走 head 分支：`head=3`→`"见;i"`→`head=2`→`"见;"`→`head=1`→`"见"`，同样删 3 个）。
>    **真正的回归是「粒度与可中断性」，不是「删得更多」**：新实现凭单次判定一次删 3 个，
>    旧实现每删 1 个就重新稳定双读一次、判据错了也只吃 1 个。
>    `Bindings.cs:146-150` 的注释「这条路径的判据是最弱的……一次删多个，判据错一次就吃掉正文」
>    说的正是这个 —— **「保护被绕过」成立，「多删」不成立。**
> 2. **验证方法 #3（`SnippetDeletesForTest` 增量 ≤ 1）—— 测试本身写错，撤回。**
>    恒定 `ReadTailForTest` 下，当前 HEAD 得 3，**正确修复 A 之后也得 3**
>    （第 0 轮 `keep=0`→`head=3`→`peelOne`；第 1/2 轮同理；第 3 轮 `head=3 <= budget(2)`✗ → return）。
>    因为 probe 不随删除变短，`MaxLeftoverRounds=4` 会一直喂同一个尾巴。
>    **这条断言修好之后依然是红的，会被误判成「没修好」。** 正确写法见 `04-qa-verification.md` §⑤：
>    **有状态 probe** —— `ReadTailForTest = () => tail[..^engine.SnippetDeletesForTest]`，
>    让尾巴随删除变短，再断言总量与每轮粒度。
> 3. **「7 处调用点都在每键路径」—— 两个数字都错。** 真实是 10 处读取点；
>    我说的 7 处是 `ObserveSnippet` 内的子集，其中 6 处被空格/回车门控。
>    实际每键路径只有 `Triggers.cs:684` 一处，且它前面有 3 个早退（`:643`/`:655`/`:672`）——
>    **用户没配别名时每键 0 次**。这条交叉印证不成立。
>
> 下文 BUG-11 正文中相应段落已按此更正；被撤回的原文保留在原地并标注，
> 以便核对「为什么最初的判断会错」（这是可复核性的一部分，不删）。
>
> QA 的完整裁定见 `docs/audit-2026-12-04/04-qa-verification.md` §②-BUG-11 专节与 §③ 误报清单（M1/M2/M6）。
> QA 同时指出了本条修复方案里我漏掉的一条关键约束，已并入下方「修复方案」：
> **方案 A 绝不能改 `ObservedTailLength` 本身**（它在 `Bindings.cs:368` trace 诊断与 `:626`
> `observedOnScreen` 两处**前缀语义是对的** —— 触发词从左往右打，留下的必然是前缀），
> **且必须保留 `LowerAscii`**（旧 `bfbd9f7` 版本只有 `Fold`，
> 而 `SelfTest.Alias.cs:132` / `:104` 两条用例依赖大小写不敏感）。

## BUG-11 · `TrailingTriggerLength` 的语义在 v1.7.96 被从「后缀」悄悄换成了「前缀」，与 `TrailingTriggerHeadLength` 完全重叠 —— 自愈补删的两条路径塌成了一条

**严重级别**：P2（QA 复核后维持 P2，且定位为「**本轮唯一一条正在造成用户可见功能回归 + 纯函数 + 现成测试缝**」的条目）

> **本条正文已按勘误更正**（见本节开头的「⚠️ 勘误」）。核心结论不变，措辞按 QA 裁定调整。

### 位置

**(a) 旧实现（`bfbd9f7`）—— 真后缀** — `src/InputPlus/Core/Input/HotkeyEngine.Bindings.cs`（diff 删掉的那段）

```csharp
private static int TrailingTriggerLength(string foldedTail, string foldedTrigger)
{
    int max = Math.Min(foldedTail.Length, foldedTrigger.Length);
    for (int k = max; k >= 2; k--)
    {
        if (foldedTail.EndsWith(foldedTrigger[^k..], StringComparison.Ordinal)) return k;
    }
    return 0;
}
```

`foldedTrigger[^k..]` = 触发词的**最后 k 个字符**（真后缀）。

**(b) 新实现（`HEAD`）—— 前缀** — `src/InputPlus/Core/Input/HotkeyEngine.Bindings.cs`

```csharp
/// <summary>尾巴以触发词的多长后缀结尾（0 = 没残留）。折叠 + ASCII 小写之后比较
/// （大小写不敏感，与匹配层同一套规则）。
///
/// 只认 ≥2 个字：1 个字符的巧合太多（正文以 `;` 结尾不该被当成残留）；
/// 1 个字的残留走 <see cref="TrailingTriggerHeadLength"/> 那条（它是"前缀部"）。
/// </summary>
internal static int TrailingTriggerLength(string foldedTail, string foldedTrigger)
{
    int observed = SnippetMatcher.ObservedTailLength(foldedTail, foldedTrigger);
    return observed >= 2 ? observed : 0;
}
```

文档仍写「**后缀**」，实现却调 `ObservedTailLength`。

**(c) `ObservedTailLength` 是前缀判据** — `src/InputPlus/Core/Input/SnippetMatcher.cs:362-374`

```csharp
public static int ObservedTailLength(string? foldedTail, string? foldedTrigger)
{
    string tail = LowerAscii(foldedTail);
    string trigger = LowerAscii(foldedTrigger);
    if (tail.Length == 0 || trigger.Length == 0) return 0;

    int max = Math.Min(tail.Length, trigger.Length);
    for (int k = max; k >= 1; k--)
    {
        if (tail.EndsWith(trigger[..k], StringComparison.Ordinal)) return k;   // ← trigger[..k] = 前 k 个字符
    }
    return 0;
}
```

`trigger[..k]` = 触发词的**前 k 个字符**（前缀）。其自身的文档（`:350-361`）也写明是「取触发词最长的、又是尾巴后缀的那个**前缀**」。

**(d) `TrailingTriggerHeadLength` 用的是同一个判据** — 同文件

```csharp
internal static int TrailingTriggerHeadLength(string foldedTail, string foldedTrigger)
{
    string trigger = SnippetMatcher.Fold(foldedTrigger);
    if (trigger.Length == 0) return 0;

    int observed = SnippetMatcher.ObservedTailLength(foldedTail, trigger);
    if (observed <= 0) return 0;
    /* 整串都在 → 交给后缀那条（<see cref="TrailingTriggerLength"/>），避免重复计数。 */
    if (observed >= trigger.Length) return 0;
    return observed;
}
```

**(e) 两条路径在 `RemoveSnippetLeftover` 里的优先顺序** — 同文件（`RemoveSnippetLeftover` 循环体）

```csharp
int keep = TrailingTriggerLength(foldedTail, foldedTrigger);
int keepShort = TrailingTriggerLength(SnippetMatcher.Fold(SnippetMatcher.Trim(shorter)), foldedTrigger);
keep = Math.Min(keep, keepShort);

int minKeep = Math.Min(foldedTrigger.Length, 3);
if (keep >= minKeep && keep <= budget)
{
    InputSender.TapAll(0x08, keep);      // ← 一次删 keep 个
    SnippetDeletesForTest += keep;
    budget -= keep;
    SleepMs(LeftoverRoundPauseMs);
    CoreLog.Info($"[片段] 触发词残留 {keep} 字（后缀，稳定双读），补删一轮（{hit.Trigger}）");
    continue;
}

int head = TrailingTriggerHeadLength(foldedTail, foldedTrigger);
if (head >= 1 && head <= budget)
{
    /* ★ 第三次返工：**一次只删 1 个**。这条路径的判据（"尾巴以触发词开头那段结尾"）
     * 是最弱的，而 `head` 可以一次是 3、4；一次删多个，判据错一次就吃掉正文。 */
    const int peelOne = 1;
    InputSender.TapAll(0x08, peelOne);   // ← 一次只删 1 个
    SnippetDeletesForTest += peelOne;
    budget -= peelOne;
    ...
    continue;
}
return;
```

### 根因

`RemoveSnippetLeftover` 原本有两条**互补**的判据：

| | 认什么 | 删法 | 风险等级（原作者自己的评价） |
|---|---|---|---|
| `TrailingTriggerLength`（后缀） | 尾巴以触发词的**后 k 个字符**结尾 | 一次删 `keep` 个 | 判据较强（`ail`/`il` 这种纯字母后缀巧合概率低） |
| `TrailingTriggerHeadLength`（前缀） | 尾巴以触发词的**前 k 个字符**结尾 | **一次只删 1 个** | 注释原文：「这条路径的判据是**最弱的**，而 `head` 可以一次是 3、4；一次删多个，判据错一次就吃掉正文」 |

v1.7.96 把 (a) 换成 (b) 之后，两条路径**塌成了同一条**（都是 `ObservedTailLength` = 前缀），
于是**最弱的那条判据接到了「一次删 keep 个」的那条路上**，而「一次只删 1 个」的保护被绕过了。

第三次的返工（`MaxLeftoverRounds = 4` + `peelOne = 1` + `budget` 上界）正是为了「判据弱 ⇒ 一次只删 1 个 ⇒ 错了也只丢 1 个字符」。
这次改动把那个保护整个架空：**同一个前缀残留，现在会在第一轮一次删掉 `keep` 个（可达 4）**。

具体数值（触发词 `;ipdv`，长 5，`minKeep = min(5, 3) = 3`）：

| 屏幕尾巴 | 旧 `TrailingTriggerLength`（后缀） | 新（前缀） | 旧行为 | 新行为 |
|---|---|---|---|---|
| `…;ipdv`（整串） | 5 | 5 | 删 5 | 删 5（同） |
| `…;ipd` | 0 | **4** | 走 head，一次删 1 | **一次删 4** |
| `…;ip` | 0 | **3** | 走 head，一次删 1 | **一次删 3** |
| `…;i` | 0 | 2 | 走 head，一次删 1 | keep=2 < minKeep=3 → 仍走 head，删 1 |
| `…pdv` | 3 | **0** | 删 3 | **0（不补删，屏幕上永久留 `pdv`）** |
| `…dv` | 2 | **0** | 删 2 | **0（不补删）** |

`budget` 只能兜住「总额不超过触发词长度」，**兜不住「一轮删 4 个」**——`keep <= budget` 在第一轮恒成立（`budget = 5`）。

### 影响

两个方向都有害。**「多删正文」那条已撤回**（算术不成立，见勘误），真正成立的是下面两条：

1. **后缀残留不再被识别（当前 HEAD 上正在发生的可见功能回归）**：`…pdv` / `…dv` 这类「只删掉了头部」的残留，
   现在两条路径都返回 0 → `Bindings.cs:168 return;` → **屏幕上永久留着 `pdv`**。
   旧实现（`[^k..]` 后缀）能救：`k=3 EndsWith("pdv")`✓ → 删 3。
   这不是原作者在 `TrailingTriggerHeadLength` 注释里说的「后缀判据永远对不上」那种情况 ——
   原作者的分析只覆盖「退格被吃掉一部分」（留下前缀部）；
   **「主删那一批退格只落地了前几个 / 目标程序重排了文本」会留下后缀残留**，那种现场下旧代码能救、新代码救不了。
   **手动复现**：记事本 + 中文输入法，触发词 `;ipdv`，别名内容末尾写成触发词后缀（`……见pdv`）→ 屏幕永久留着 `pdv`。

2. **最弱判据接到了「一次删 keep 个」的那条路上（保护被绕过）**：`TrailingTriggerHeadLength` 的注释白纸黑字写着
   「这条路径的判据是最弱的，而 `head` 可以一次是 3、4；一次删多个，判据错一次就吃掉正文」，
   同一次返工为它加了 `peelOne = 1` + `MaxLeftoverRounds = 4` + `budget` 三层保护。
   现在这条最弱判据走 `keep` 分支（`Bindings.cs:120-131`），**一轮一次删 3~4 个**，三层保护里：
   - `peelOne` 只在 head 分支，而 `keep` 分支先执行并 `continue` → **head 分支永远到不了**；
   - `budget`（= 5）第一轮 `keep(3) <= 5` 恒成立 → **拦不住**；
   - `MaxLeftoverRounds = 4` 只限轮数，不限单轮删除量。

   **注意措辞**：这是**粒度与可中断性**的回归，**不是「删得更多」** —— 在稳定双读成立的前提下新旧实现的**删除总量收敛到同一个数**
   （QA 手算已确认：`"见;ip"` 下旧实现走 head 分支 4 轮删 1+1+1=3，新实现一次删 3，总量同为 3）。
   差别在于：新实现凭**单次判定**删 3 个，旧实现**每删 1 个就重新稳定双读一次**、判据错了也只吃 1 个。
   `budget` 的上界是「触发词长度」而非「屏幕上真的属于触发词的长度」，所以它兜不住单轮量。

3. **自检钉不住**：现有用例恰好落在前缀/后缀**重合**的情形上（QA 已逐条核实）：
   - `SelfTest.Alias.cs:135` `TrailingTriggerLength(";ipdv", ";ipdv") == 5` —— 整串既是前缀也是后缀；
   - `SelfTest.Alias.cs:136-137` `TrailingTriggerLength("x;", ";ipdv") == 0` —— 新实现 `observed=1` 被 `>= 2` 挡掉、旧实现循环 `k >= 2` 也返回 0；
   - `SelfTest.SnippetBuffer.cs:191` `TrailingTriggerLength(";mail", ";mail") == 5` —— 同为整串重合。

   而 `SelfTest.Alias.cs:131` 的 `TrailingTriggerHeadLength("x;ip", ";ipdv") == 3` **恰恰证明前缀残留是 3** ——
   也就是说 `TrailingTriggerLength("x;ip", ";ipdv")` 现在返回 3（旧代码返回 0），**却全仓没有任何用例断言它应该是 0**。

### 修复方案

推荐**方案 A**（恢复后缀语义，让两条路径重新互补）。**QA 复核后补上两条硬约束**：

- **绝不能改 `SnippetMatcher.ObservedTailLength` 本身** —— 它在 `Bindings.cs:368`（trace 诊断）与
  `Bindings.cs:626`（`observedOnScreen`，展开前「屏幕上看得见几个触发词字符」）两处**前缀语义是对的**
  （触发词从左往右打，留下的必然是前缀）。只改 `TrailingTriggerLength` 这一个函数。
- **必须保留 `LowerAscii`** —— 旧 `bfbd9f7` 版本只有 `Fold`，没有大小写折叠；
  而 `SelfTest.Alias.cs:132` `TrailingTriggerHeadLength("x;IP", ";ipdv") == 3` 与
  `:104` `ObservedTailLength("abc;IPd", ";ipdv") == 4` 两条用例依赖大小写不敏感。

before（`HotkeyEngine.Bindings.cs`）：

```csharp
internal static int TrailingTriggerLength(string foldedTail, string foldedTrigger)
{
    int observed = SnippetMatcher.ObservedTailLength(foldedTail, foldedTrigger);
    return observed >= 2 ? observed : 0;
}
```

after：

```csharp
/// <summary>
/// 尾巴以触发词的**后 k 个字符**结尾（0 = 没残留）。折叠 + ASCII 小写之后比较。
///
/// ★ 注意：<see cref="SnippetMatcher.ObservedTailLength"/> 是**前缀**判据（`trigger[..k]`），
/// 与本函数的语义相反，**不能**用它实现本函数。前缀残留走
/// <see cref="TrailingTriggerHeadLength"/>（一次只删 1 个，因为它判据最弱）。
/// </summary>
internal static int TrailingTriggerLength(string foldedTail, string foldedTrigger)
{
    string tail = SnippetMatcher.LowerAscii(foldedTail);
    string trigger = SnippetMatcher.LowerAscii(foldedTrigger);
    if (tail.Length == 0 || trigger.Length == 0) return 0;

    int max = Math.Min(tail.Length, trigger.Length);
    for (int k = max; k >= 2; k--)
    {
        if (tail.EndsWith(trigger[^k..], StringComparison.Ordinal)) return k;
    }
    return 0;
}
```

若**方案 B**（保留前缀语义、承认「后缀残留不管」），则**必须**同时把「一次删 keep 个」改掉，否则最弱判据仍然接在最强的删法上：

before：

```csharp
if (keep >= minKeep && keep <= budget)
{
    InputSender.TapAll(0x08, keep);
    SnippetDeletesForTest += keep;
    budget -= keep;
    ...
    continue;
}
```

after：

```csharp
/* ★ 前缀判据（ObservedTailLength）是最弱的一条：尾巴以触发词开头那段结尾，
 * 正文里碰巧出现 `;ip` 就会命中。因此**一次只删 1 个**，由预算与轮数兜底。 */
int keep = TrailingTriggerLength(foldedTail, foldedTrigger);
if (keep >= minKeep && keep <= budget)
{
    const int peelOne = 1;
    InputSender.TapAll(0x08, peelOne);
    SnippetDeletesForTest += peelOne;
    budget -= peelOne;
    SleepMs(LeftoverRoundPauseMs);
    CoreLog.Info($"[片段] 触发词残留 {keep} 字（前缀部，稳定双读），本轮只删 1 字（{hit.Trigger}）");
    continue;
}
```

无论选哪个方案，**必须补上能区分前后缀的自检用例**（这是本 Bug 能溜过自检的直接原因）：

```csharp
// SelfTest.Alias.cs 追加 —— 这两条在当前实现下会红：
CheckEqual("补删：前缀残留不归后缀那条（否则最弱判据会一次删 3 个）",
    HotkeyEngine.TrailingTriggerLength("x;ip", ";ipdv"), 0);
CheckEqual("补删：后缀残留仍认得出（旧实现的行为）",
    HotkeyEngine.TrailingTriggerLength("xpdv", ";ipdv"), 3);
```

### 验证方法

> **⚠️ 下面第 1 条成立；原第 2 条已撤回 —— 测试本身写错。**
> 正确写法（**有状态 probe**）以 `04-qa-verification.md` §⑤ 为准，本节末尾附上 QA 的版本。

1. **纯函数直测**（最快、无副作用）：
   - `HotkeyEngine.TrailingTriggerLength("x;ip", ";ipdv")` 当前返回 **3**，修复后应返回 **0**；
   - `HotkeyEngine.TrailingTriggerLength("xpdv", ";ipdv")` 当前返回 **0**，修复后应返回 **3**；
   - **大小写不能丢**（方案 A 回退时最容易漏）：`TrailingTriggerLength("xPDV", ";ipdv")` 应返回 **3**；
   - 现有三条用例在修复前后都必须保持绿：`(";ipdv",";ipdv")→5`、`("x;",";ipdv")→0`、
     `SelfTest.SnippetBuffer.cs:191` 的 `(";mail",";mail")→5`。

2. **~~走 `RemoveSnippetLeftoverForTest` 的集成验证~~** —— 原写法（**已撤回**）：

   > ~~令 `ReadTailForTest` 恒返回 `"用户正文;ip"`（稳定双读成立），跑
   > `RemoveSnippetLeftoverForTest(new Snippet { Trigger = ";ipdv" })`；断言 `SnippetDeletesForTest` 增量 ≤ 1。~~
   >
   > **为什么错**（QA 手算，我复核确认）：恒定 probe 下当前 HEAD 得 3，**正确修复 A 之后也得 3** ——
   > 第 0 轮 `keep=0`→`head=3`→`peelOne += 1`，budget=4；第 1/2 轮同理；第 3 轮 `head=3 <= budget(2)`✗ → return。
   > 因为 probe 不随删除变短，`MaxLeftoverRounds=4` 会一直喂同一个尾巴。
   > **这条断言修好之后依然是红的，会把正确的修复误判成「没修好」。**

3. **屏幕级验收**：记事本 + 中文输入法，触发词 `;ipdv`，别名内容**末尾写成触发词后缀**（`……见pdv`）。
   展开后屏幕**永久留着 `pdv`** —— 这是当前 HEAD 的可见回归，修复后应被补删干净。
   （原写的「内容末尾写成触发词前缀 → 正文会少字」那条**已撤回**：算术上不成立，见勘误。）

### QA 给出的正确验证方案（`04-qa-verification.md` §⑤，直接可用）

关键点：**probe 必须随删除变短**，否则恒定尾巴会让 `MaxLeftoverRounds=4` 一直喂同一个字符串。

```csharp
// ① 两条纯函数断言 —— 当前 HEAD 上都会红
CheckEqual("后缀那条不认前缀残留",
    HotkeyEngine.TrailingTriggerLength("x;ip", ";ipdv"), 0);      // 当前 3
CheckEqual("后缀那条认后缀残留",
    HotkeyEngine.TrailingTriggerLength("xpdv", ";ipdv"), 3);      // 当前 0

// ② 现有两条必须保持绿（它们落在前后缀重合区，抓不到这个反转）
CheckEqual("整串", HotkeyEngine.TrailingTriggerLength(";ipdv", ";ipdv"), 5);
CheckEqual("单字符", HotkeyEngine.TrailingTriggerLength("x;", ";ipdv"), 0);

// ③ 大小写不敏感不能丢（方案 A 回退时最容易漏这条）
CheckEqual("大写后缀残留", HotkeyEngine.TrailingTriggerLength("xPDV", ";ipdv"), 3);

// ④ 有状态 probe —— probe 必须随删除变短
[Fact]
public void RemoveSnippetLeftover_SuffixResidue_DeletesExactlyResidue()
{
    var engine = NewEngineForTest();
    const string tail = "用户正文;ipdv";        // 5 个字符的后缀残留

    engine.ReadTailForTest = () => tail[..^engine.SnippetDeletesForTest];
    engine.SleepForTest = _ => { };              // 不真等 120+40+25ms

    engine.RemoveSnippetLeftoverForTest(new Snippet { Trigger = ";ipdv" });

    int deleted = engine.SnippetDeletesForTest;
    Assert.Equal(5, deleted);                    // 当前 HEAD：0（永久残留）
    Assert.Equal("用户正文", tail[..^deleted]);  // 正文一个字符都不许少
}

[Fact]
public void RemoveSnippetLeftover_PrefixResidue_DeletesOnePerRound()
{
    var engine = NewEngineForTest();
    const string tail = "用户正文;ip";           // 3 个字符的前缀残留
    var perRound = new List<int>();

    engine.ReadTailForTest = () => tail[..^engine.SnippetDeletesForTest];
    engine.SleepForTest = _ => perRound.Add(engine.SnippetDeletesForTest);

    engine.RemoveSnippetLeftoverForTest(new Snippet { Trigger = ";ipdv" });

    // 粒度断言：每轮只删 1 个（peelOne 保护），总量 3
    Assert.Equal(3, engine.SnippetDeletesForTest);
    Assert.Equal(new[] { 0, 1, 2 }, perRound);   // 当前 HEAD：{ 0 }（一次删 3）
}
```

四个现成的缝（零产品代码改动）：`ReadTailForTest` / `SleepForTest` / `SnippetDeletesForTest` /
`RemoveSnippetLeftoverForTest`（`Bindings.cs:217` / `:220` / `:124` / `:265`）。

### 对照上游

- 本仓库无「上游」可直接对照（自愈补删是为 iphook 的原生吞键表自研的），
  但 `SnippetMatcher.cs:350-361` 对 `ObservedTailLength` 的文档已经明确它是**前缀**判据
  （「取触发词最长的、又是尾巴后缀的那个**前缀**」），而 `TrailingTriggerLength` 的文档写的是**后缀** ——
  **同一份代码里两处文档互相矛盾，实现跟了其中错误的一边**。
  **（补充说明）**：这里的「无上游」指「没有可对照的参考实现」，**不是**「上游源码不可读」——
  上游文件在本机可读，但我本轮未打开它们（见文末「上游对照的可信度分级」）。
- 12-03 的 `docs/fix-layer-ralt-2026-12-03.md` 与 `SelfTest.Alias.cs:156-162` 都把
  「多删一个字符是数据损坏，少删一个只是留下一个空格：两个方向不对称」写成了硬约束
  （`MaxDeletesOverConsumed = 0`、`CapComposingDeletes` 的 `Math.Max(0, …)`）。
  本 Bug 是同一个方向上的第三次开口子（前两次是 `PlannedDeletes` 的 +1 与 `Max(1, …)`），
  且这一次**绕过了已有的保护**而不是新增保护。
  **（更正）**：这里的「同一个方向」指**「对删除量缺乏单轮约束」**，不是「删得更多」——
  删除总量新旧一致，见勘误。

---

## 本轮核实过、判定无问题的改动（Triggers.cs / Bindings.cs 改动本体）

| 改动 | 核实内容 | 判定理由 |
|---|---|---|
| `UpdateModifierState` 开头拦截（`Triggers.cs:137-154`） | `if (_triggerHeld && IsModifierKey(vk) && SameKey(vk, _activeTriggerVk)) { ClearModifierFlag(vk); return; }` | 与初稿核对的右 Alt 层修复是同一处，此处读了实现本体：拦在 switch 之前、`return` 早退，不会再往下写 true。`SameKey` 而非 `==` 处理了专用码/通用码。 |
| `IsModifierKey` / `KeyModifierOfVk`（`Triggers.cs:217-247`） | 两个 switch 的分支集合与 `ClearModifierFlag` / `UpdateModifierState` 的 switch 逐一比对 | 四组（Ctrl/Shift/Alt/Win）各自的左右专用码 + 通用码齐全，三处一致。 |
| `ImeNativeMode` / `NativeModeOn`（`Triggers.cs:1320-1365`） | `ImmGetContext` / `ImmGetConversionStatus` / `ImmReleaseContext` 的配对 | `finally` 里释放 imc，`imc == IntPtr.Zero` 时跳过；两个出口（`-1` / 0 / 1）都经过 finally。**调用点仅 2 处**（`Bindings.cs:377` / `:384`），都在 `TraceSnippetExpand` 的日志串里，不参与任何判定 —— 与其文档「只用于诊断」一致。 |
| `CompositionCarriesTrigger` 的 `LowerAscii` 改造（`Triggers.cs:1374-1380`） | `LowerAscii(Fold(Trim(composition)))` 与 `LowerAscii(Fold(trigger))` | 两边同键比较，修复了 `;IPDV` 大小写不匹配的现场；`Fold`/`LowerAscii` 都严格 1:1（`SnippetMatcher.cs:159-165` / `:182-188`），不改变长度语义。 |
| `ObserveSnippet` 的 `SnippetScope.ExpandedByPopup` 早退（`Triggers.cs:614-635`） | 排在「有没有配别名」之前，每次按键都 `Reset` + `Disarm` | 文档给的两条理由（① 无别名也要撤预装；② 只关片段这一件事）都成立；`DisarmSnippetSpace` 幂等（`SpaceArm.cs:190` 起）。 |
| 五处新增的 `DisarmSnippetSpace`（无别名 / 无候选 / 组字编辑键 / 换输入框 / 命中后） | 逐处核对是否覆盖了「armed 却不该 armed」的状态 | 五处都在 `return false` / `Reset` 之前或之后紧邻，不存在「撤了预装但缓冲还在」或反过来的错位。`RefreshSnippetSpaceArming` 在回读后（`:733-737`）、退格后（`:898-908`）、可打印字符后（`:933-941`）三处重算，与「arm 按新内容」的文档一致。 |
| `RemoveSnippetLeftover` 的稳定双读（`Bindings.cs:243-263`） | `TryReadStableTail`：首读 → `SleepMs(40)` → 二读 → `string.Equals(Ordinal)` 才 `Ok` | 判据正确；`Unstable` 时 `continue` 而非 `return`（残留确实存在时下一轮还能救）；`shorter` 取两次里较短的，即便将来判据被放宽也不会按大的删。**注意**：这层保护只防「读错」，防不住 BUG-11 的「判据本身错了」—— 稳定双读读到的一直是 `…;ip`，它就是稳定的。 |
| `budget` 总预算（`Bindings.cs:81-107`） | `budget = foldedTrigger.Length`，每轮 `keep <= budget` / `head <= budget` 才删 | 总额有上界、方向保守（`head <= budget` 那条注释解释了「不因为预算只剩一点就顺手删一个」）。但**上界是「触发词长度」而非「屏幕上真的属于触发词的长度」**，所以它兜不住 BUG-11（见该条）。 |
| `DecideDeleteCount` / `CapComposingDeletes`（`Bindings.cs:330-355` / `:855-877`） | `Min(observed, planned)`、`Min(planned, Max(0, consumed) + 0)` | 两条上界都按字面成立，不再依赖「`ConsumedLength` 恒 ≥ 1」的外部假设；`Math.Max(0, …)` 与 `MaxDeletesOverConsumed = 0` 一致。 |
| `ExpandSnippet` 排队期间补发空格（`Bindings.cs:549-556` / `:571-580`） | 代际号变了 / 焦点不可编辑时 `if (spaceSwallowedByTable) ReinjectSnippetSpace(...)` | 两处都是「预装吞掉的空格必须还回去」，与 `OnKeyEventCore` 的 `finally`（`KeyEvents.cs:123`）形成三处覆盖。 |
| 批量退格 + 差额补发（`Bindings.cs:706-745`） | `int inserted = InputSender.TapAll(0x08, deleteCount);` 后 `if (inserted < deleteCount)` 补发一次并 Warn | 「少删不能静默」成立；`SnippetDeletesForTest += inserted` 按实际落地数记账。**但**该契约依赖 `TapAll` 的返回值可信 —— 见 BUG-07（静默期/DryRun 返回 `inputs.Length`），这条改动本身没问题。 |
| `NoteSnippetUsed` 统一记账（`Bindings.cs:532-539`） | 引擎钩子链与 Qbar 就地展开共用一份 `UseCount` / `LastUsed` | 修掉了「两条路各写一份」的漂移。 |
| `TraceSnippetExpand` / `SnippetTrace`（`Bindings.cs:358-433`） | 默认不写盘、`INPUTPLUS_TRACE_SNIPPET=1` 才写、只记长度与判定、写文件走 `Task.Run` | 隐私与性能两条都落实了（旧的 `前=[…] 后=[…]` 明文正文已删）。 |
| `Dispose` 的三处新增（`Bindings.cs:1340-1360`） | `DisarmSnippetSpace` 排在 `ReleaseRemappedKeys` 之前（注释：「后面的可能抛，不能让顺序决定这张表的命运」）；`PopupInputGate.Changed -= OnPopupGateChanged` 退订 | 顺序理由成立；静态事件退订避免了「自检造很多短命引擎 → 攒下一串死引擎」。 |
| `SnippetDebugOn` 从 `static readonly` 改为属性（`Triggers.cs:20`） | `private static bool SnippetDebugOn => Environment.GetEnvironmentVariable("CLP_SNIPDBG") == "1";` | 注释解释为「排查期间临时默认打开、定位完回到环境变量门控」。改成属性后**每次读取都会读一次环境变量**，与注释自称的「平时零开销（一次静态读）」不符。这是**性能/注释不一致**，不是正确性 Bug，未列为 Bug，供优化时参考。**⚠️ 勘误（QA 复核）**：我原写的「7 处调用点都在每键路径上」两个数字都错 —— 真实是 **10 处读取点**（那 7 处是 `ObserveSnippet` 内的子集，其中 6 处被空格/回车门控）；**实际每键路径只有 `Triggers.cs:684` 一处**，且它前面有 3 个早退（`:643`/`:655`/`:672`）—— **用户没配别名时每键 0 次**。所以性能影响比我原估的小得多，量级应修正为「每键 0~1 次 `GetEnvironmentVariable`」。 |

---

# 核实过、判定无问题的区域

| 区域 | 核实内容 | 判定理由 |
|---|---|---|
| `SnippetScope`（v1.7.96 新文件，95 行） | `ExpandedByPopup => Volatile.Read(ref _depth) > 0`；`Enter` 用 `Interlocked.Increment != 1` 早退 + `Raise(true)`；`Exit` 用 `Decrement > 0` 早退 + `Exchange(0)` + `Raise(false)`；`Reset` 无条件清零 | 幂等、嵌套计数、防负数三条都成立；`Exchange(0)` 吸收多减。`Enter`/`Exit` 都在 Qbar 界面线程上，跨线程竞态不成立。 |
| Qbar 的片段闸门挂载点 | `Open()` 首段 `HoldSnippetScope()`（`:2296`）、`Activated`、`IsVisibleChanged(false)`、`HideQbar()` 首行、`OnClosed` 五处 | 「淡出动画中点回来」这条路径由 `IsVisibleChanged` + `Open` 双重覆盖；`HideQbar` 里的释放排在 `if (!IsVisible \|\| _closing) return;` 之前（`:2592-2600`），不会因淡出中提前返回而漏放。 |
| `RawReplayPolicy`（v1.7.89 新文件，103 行） | `PendingKey(Vk,Down,Seq,TickMs)`、`Plan` 的序号幂等 / 32 颗上限 / 3 秒窗口 / 一场 2 次、`ShouldRestartHook` 的 30 秒限频与时钟回拨放行 | 纯函数、无 IO、无线程；`ThroughSeq` 单调、`_rawReplayedThroughSeq` 只增不减，重放同一颗键在数学上不可能。（BUG-01 的问题在**写入端**与**补喂端**，不在这份策略里。） |
| `iphook` 的唤醒事件（`WAKE` / `wake_pump` / `iphook_wait`） | `push_event` 里 `SetEvent`；`iphook_wait(timeout)` 返回 0/1/2；`wake_handle()` 用 `compare_exchange` 只留一个句柄、多余的 `CloseHandle` | Release/Acquire 配对正确；`drain` 与 `wait` 之间没有丢唤醒窗口（`WRITE_IDX` 在 `SetEvent` 之前发布，`wait` 先检查再等）；多余句柄已关闭，无泄漏。 |
| `SnippetMatcher` 的大小写不敏感改造 | `LowerAscii(char/string)` 只折 ASCII、`TriggerKey`、`SameTrigger`、`MatchSpan` 的取舍（最长 → 大小写完全一致 → 列表靠前）、`ObservedTailLength`、`HasLongerTrigger` 的 `LowerAscii(fs).StartsWith(fh)` | 折叠是 1:1 的，`ConsumedLength` 与「删几个字符」不受影响；`exact` 用 `string.CompareOrdinal(folded, start, ft, 0, ft.Length)` 与原始大小写比，取舍顺序确定（不依赖哈希/随机）；`SameTrigger` 与匹配层用同一个 `TriggerKey`，不会出现「界面允许建、运行时永远轮不到」的死条目。 |
| 右 Alt 层修复（v1.7.88） | `UpdateModifierState` 开头拦截（`Triggers.cs:132-154`）、`IsModifierKey`/`KeyModifierOfVk` 与 `ClearModifierFlag` 三处 switch 分支逐一对应、`SyncModifierFlag` 三条优先级（吞着的 → 不动；触发键自己 → false；其余 → 物理）、`SwallowMaskForCombo(combo, triggerMods)` 点亮所有超集、`ActiveTriggerMods()` 读实际事件码 | 三处分支确实逐一对应（含左右码与通用码）；①排在②前保住了「ralt 层里的 caps_lalt_xxx」；`trigger == 0` 时逐位回退老路径；`triggerMods` 并入后掩码覆盖 AltGr 的 `Ctrl\|Alt = 5` 态。**残留风险**（文档自己列的 AltGr 字符打不出、超集多吞）属于「把修饰键改成触发键」的固有语义，不是缺陷。 |
| `HoldDrag` `HookEngine` 的收尾归属判据 | `HookThreadMain` 用局部 `myTid` 与 `_hookThreadId` 比对，只清「仍属于自己」的状态 | 判据可靠：线程 id 在旧线程还活着时不会被系统复用；`else if (_hookThreadId != 0)` 分支保留接替者的句柄与旗子。 |
| `AltDragSink` 的 H1 / H2 | `_syncPaintMisses` 连续 3 次超时后本次拖拽不再等 `WM_SYNCPAINT`、成功时归零、起拖时清零；`_dragWrites == 0` 时首帧必写 | 计数在起拖时（`:1233-1236`）统一清零，不跨次拖拽累积；首帧豁免只破一次例，不改变后续抽帧节奏。 |
| `GestureService.TryShareEngineMouseHook()` | 现为 `return false;` + `#if false … #endif`（`GestureService.cs:422-459`） | v1.7.96 已关掉 G5 复用，不再 Dispose 自建钩子；`EnsureMouseHook` 只在 `_ownsHook` 时 `Restart`。`Attach()` 仍无 `-=` 配对（非幂等）——这是 12-03 审计已记录的 P2-42，不重复报。 |
| `ForegroundWatcher` 去掉 `WINEVENT_SKIPOWNPROCESS` | 只保留 `WINEVENT_OUTOFCONTEXT`，常量保留并注明「故意不用它」 | 下游已补：`AppHost.OnForegroundChanged` 在 `Engine.ForegroundProcess = process;` 之后 `if (HotkeyEngine.IsOwnProcess(process)) return;`，自家进程切换不动叠加层。 |
| `ApplyStartupSetting` 的沙箱闸门 | `if (AppPaths.DataDirIsRedirected) { …; return; }` | 自检/便携模式下整段跳过，不会往真实启动项里写东西。 |
| `SettingsStore` 的保存链路 | `RequestSave` 400ms 防抖 + `SaveDeferred` 后台写线程（`IsAlive` 判活，`_queuedJson` 只留最新一份）；`WriteJsonLocked` 的 `.tmp` + `.bak.tmp` + `.good.tmp` 三段原子 `Move`；`IsUsableSettingsFile` 保证不把空壳轮换成 `.bak`；`TryLoadBackup` 按修改时间挑 `.bak`/`.good`/`.tmp` | 写盘链路本身是原子的，异常路径都把 `_skipNextBackupCopy` 复位（`:816-820`），`EnsureWriter` 用 `IsAlive` 而不是句柄非空。（BUG-03 的问题在于「去重后只靠 `.bak` 兜底」，不在保存链路。） |
| `SendMessageTimeoutW` 的 `SetLastError` | `NativeMethods.cs:787-796` 已补 `SetLastError = true`；`IsForegroundHigherIntegrity` 靠 `Marshal.GetLastWin32Error() == 5` 判 UIPI | 已修。抽查 `NativeMethods.cs` 的 140 处 `DllImport`，凡调用点读 `GetLastWin32Error` 的都带 `SetLastError`。 |
| `PopupInputGate`（v1.7.88 新文件，70 行） | 与 `SnippetScope` 同构的嵌套计数闸门；`GestureMenuWindow` 的 `HoldPopupGate`/`ReleasePopupGate` 用实例字段 `_gateHeld` 保证配对，`UnregisterOwnWindow` 在句柄取不到时也归还 | 计数与配对都成立；`_gateHeld` 是实例字段，两份菜单各自持有、各自归还。 |
| `InputSafety.InstallSessionWatch` 的幂等 | `Interlocked.Exchange(ref _sessionWatchInstalled, 1) != 0` 早退 | 重复调用不会挂两份事件处理器。（BUG-06 说的是它清的格子不全，不是这里。） |

---

# 本次未覆盖的区域（时间所限，如实列出）

以下猎区我**没有**读到能下结论的深度，因此不写结论：

- `src/InputPlus/Core/Qbar/QbarIndex.cs`（368 行改动）、`IndexHousekeeping.cs`、`FavoriteUsage.cs`、
  `FavoriteCapture.cs`、`SuggestionProvider.cs`（448 行改动）、`ContentIndex.cs`（208 行改动）、
  `LruCache.cs`
- `src/InputPlus/Core/Settings/StartupManager.cs`（174 行改动）、`StartupTask.cs`
- ~~`src/InputPlus/Core/Input/HotkeyEngine.Triggers.cs` 与 `HotkeyEngine.Bindings.cs` 的
  263 / 670 行改动~~ —— **已在第二阶段补审**，见上文「补充审查」一节（新发现 BUG-11）
- `src/InputPlus/UI/GestureService.cs` 的 G1–G6 其余边界、活集合跨线程遍历
- `src/ipglass/src/shaders.rs` 的 `rotUv` 旋转实现（L1 的 uv 归一化我核对了，
  着色器里的旋转方向没有逐行验证）
- `src/ipidx/src/lib.rs` 剩余 87 行 diff（只核对了 `ngram_options` / `gram_query` 的
  `Basic` 切换 —— 与 `third_party/tantivy/src/tokenizer/ngram_tokenizer.rs:168`
  `self.token.position = 0` 一致，`WithFreqsAndPositions` 确实白写；以及 `deleted`/`live_percent` 统计字段）
- 377 处空 `catch {}` 的逐处高危筛查（只抽查了钩子线程与保存链路上的几处，均为「预期内：探测/重试型」）
- 设置持久化在**多进程**（主进程 + 钩子宿主）下的并发写
- `TextMirror.ForegroundTitle` 的 250ms 标题缓存与 `LooksLikeWindowTitle` 的误判边界
  （已读，逻辑自洽，但没找到能复现的误判场景）

---

# 附：审查方法与可复核性

- 全程只读：未修改任何源文件、未执行任何 git 写操作、未构建。
- 每条 Bug 的「位置」都附了**实际读到的代码原文**（行号取自当前工作树）。
- **上游对照的可信度分级（⚠️ 2026-12-04 主理人更正，工程师二次核实后补全）**：六个参考项目**全部在本机可读**
  （`D:\Local AI\_归档\` 下 `WGestures 2` / `SmoothScroll` / `AltSnap-main` / `AutoHotkey-alpha` /
  `liquidDX11-main` / `tantivy-main` 均存在，含各自 `source/`、`backends/` 等源码目录 —— 已用 `ls` 逐个实测确认）。
  本报告初稿曾写「上游源码不在本机」，该陈述**错误**，此处更正。准确的分级是：
  - **一手核对（我本轮实际打开文件读过）**：仅 `third_party/tantivy`
    —— 本地实际读过 `src/tokenizer/ngram_tokenizer.rs:168` 的 `self.token.position = 0;`。
  - **二手引用（引自本仓库代码注释/文档，本轮未打开上游文件核对）** —— 逐条列全，含出处：
    | 报告中的引用 | 出处（本仓库内） |
    |---|---|
    | AutoHotkey `hook.cpp:1926-1982`（Win+L / Ctrl+Alt+Del 各一次 `ResetHook`） | `Core/Input/InputSafety.cs:153` |
    | AutoHotkey `hook.cpp:2024-2056`（`sDisguiseNextMenu`） | `src/iphook/src/lib.rs:464` |
    | AutoHotkey `hook.cpp:4132`（钩子被摘的确认判据） | `src/iphook/src/lib.rs:391`、`:782` |
    | liquidDX11 `backdrop.cpp:274`（靠 `LastPresentTime` 判断失效） | `src/ipglass/src/lib.rs:928` |
    | AltSnap `hooks.c:3768`（`DRAG_WAIT` 起手不跟手） | `Modules/HoldDrag/Core/AltDragSink.cs:150`、`:1238`、`:1837` |
    | AltSnap `unfuck.h:1620-1635`（`IsWindowSnapped`） | `Modules/HoldDrag/Platform/Native.cs:762` |
    | SmoothScroll 反编译 `FUN_140069ba0`（HWND 不变不重新 `OpenProcess`） | `Core/Scroll/SmoothScrollService.cs:127`、`:487` |
    | WGestures 2「去重只在显式导入时做、冲突弹对话框」 | **仓库内文档** `docs/gestures-vs-wg2.md`、`docs/GESTURE-WG2-PARITY.md`（**不是**上游源码） |

    这些行号/结论**采信前应复核**：它们记录的是「当初对照时的上游状态」，上游可能已变，
    且我未验证这些行号在当前上游文件里是否仍然指向同一段代码。
  - **无上游行号、只有机制性描述的条目**（如 BUG-01 的 `SendLevel`/`#InputLevel`、
    BUG-02 的「都不碰 `SPI_SETFOREGROUNDLOCKTIMEOUT`」、BUG-05 的「钩子装卸在钩子线程串行执行」、
    BUG-07 的「`Send` 系列读 `GetLastError`」、BUG-09 的「账本以扫描码+扩展位为键」）：
    同属**二手**——来自我对这些项目公开机制的既有认知 + 本仓库注释，**本轮未打开上游源码逐行验证**。
    其中 BUG-01 另有一次 WebSearch 佐证（`SendInput` 注入的键盘事件会产生 `WM_INPUT` 且
    `RAWINPUTHEADER.hDevice` 为 NULL），该结论同时被本仓库 `HotkeyEngine.cs:1283-1290` 的注释自证。
  - 对照 `01-architecture-performance.md`：架构师对 AutoHotkey `hook.cpp:2082/2086/2095`、
    AltSnap `hooks.c:5476-5478`、SmoothScroll `SmoothScroll.pseudo.c:73970`、
    WGestures 2 `src/A/D.cs:169-186` 给出的行号属**一手核对**（其附录 A 声明全程只用
    Read/Grep/Glob/Bash 只读命令）。**两份报告的上游对照可信度不同，冲突时以架构师的一手行号为准。**
  - ⚠️ 曾疑似的版本冲突**已排除**（2026-12-04 主理人实测核实）：`hooks.c` 共 6879 行，两处引用
    **指向同一文件的不同内容，均真实存在**——
    - 架构师引的 `hooks.c:5476-5478` = `if (SamePt(pt, state.prevpt)) return CallNextHookEx(...)`
      （实测在 **5477 行**，行号准确）
    - 本报告引的 `hooks.c:3768` = `state.moving = DRAG_WAIT`（起手不跟手，3768 行在
      `else if (conf.DragThreshold >= 2 || ...)` 分支内，行号准确）

    初稿曾据「行号相差近 1700」推断「两份报告指向不同上游版本，或一方行号已失效」——
    **该推断错误**，两者只是同一文件里两处无关代码。此处更正，避免读者误判上游版本不一致。
    顺带确认：架构师的 AltSnap 一手行号经实测准确，可采信。
- 排序：P0 → P1 → P2 → P3；同级内按「影响面 × 触发概率」排。
