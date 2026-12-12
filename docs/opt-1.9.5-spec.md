# v1.9.5 优化施工规格（架构审查第 3 轮产物）

> 本文是**施工单**，不是决策记录。决策依据见 `DECISIONS.md`。
> 审查日期：2026-12-12。审查对象：v1.9.4 之后的 HEAD（含 qbar 别名修复未提交改动）。
> 排序原则：收益 ÷ 风险，从高到低。

## 记号

- **〔纯收益〕** = 行为不变或可证等价，可直接做
- **〔改运行期〕** = 需单独验证
- **〔不做〕** = 已核实不成立或不成比例，本文只留证据

## 范围结论（一页）

| 项 | 结论 | 理由摘要 |
|---|---|---|
| A1 钩子宿主 READY 等待早退 | 〔纯收益〕本版做 | 失败路径白等 2.4 秒 |
| A2 钩子探针短路 + 钩子计数日志 | 〔纯收益〕本版做 | 关着的探针仍在拼串；双钩子现场不可见 |
| A3 FontManager 实例缓存 | 〔纯收益〕本版做 | 当前成本 0，防的是将来接进 Resources 后重建回退链 |
| A4 `.gitignore` 宽规则 | 〔纯收益〕本版做 | 六条规则一条都没在用，却在静默吞目录 |
| A5 文档漂移（net7.0） | 〔纯收益〕本版做 | 能力声明表里写着一跑就报错的命令 |
| A6 CHANGELOG 1.24MB 切分 | 〔纯收益〕**发布后单独提交** | 15k 行删除混进代码 diff 会让 review 变难 |
| B1 `async void` 计时器重入 | 〔不做·误报撤回〕 | 无重入路径，加闸反而会坏 |
| B2 双钩子合并 | 〔下一版〕 | 等于重写 AltSnap 输入层 |
| B3 PdfPig 体积 | 〔不做·产品决策〕 | 延迟加载省 0 字节；拆文件要推翻"单 exe"取舍 |
| 三个巨型文件拆分 | 〔不做〕 | 收益是整洁，风险是全体回归 |

---

## A1 〔纯收益〕P1-2 钩子宿主 READY 等待：失败路径早退

### 目标

`src/InputPlus/UI/AppHost.HookHost.cs`

- 现状等待：**725–726**
- 下游两个日志分支：**770–773**
- 纯判据函数插入点：**151–152 之后**（紧跟 `HostOwnsHookFor`）
- 第 728 行 `signaled == 0 && ready.IsSet` 的分支条件要跟着改（见下）

### 现状

```csharp
            int signaled = WaitHandle.WaitAny(
                new WaitHandle[] { ready.WaitHandle, hookFailed.WaitHandle }, 2500);
…
            if (signaled == 1 || hookFailed.IsSet)
                CoreLog.Warn("钩子宿主未能安装钩子，改由本进程自己装钩子");
            else
                CoreLog.Warn("钩子宿主 2.5 秒内没有就绪，改由本进程自己装钩子");
```

### 改后

替换 725–726：

```csharp
            /* v1.9.5：等 READY 从"盲等 2.5 秒"改成"可早退"。
             *
             * 成功路径本来就不等满 —— READY 一到 WaitAny 立刻返回，耗时 = 宿主启动到装完钩子。
             * 真正白等的是**失败路径**：宿主被拦/启动即崩/缺 iphook.dll，进程早就没了，
             * 而 WaitAny 只认 ready 和 hookFailed 两个信号，于是固定坐满 2500ms 才回退。
             * 那一段里既没有窗口也没有热键（窗口在 AppHost.Start 的 CreateTray/ShowMainWindow
             * 之后才建），用户看到的就是"双击后两三秒没反应，然后才出托盘"。
             *
             * 为什么不改成异步：下面 `Engine.Start(installHook: !hookHostReady)` 必须在这一句
             * 之后立刻知道钩子归谁。异步化就得改成"先装自己的钩子、READY 到了再交接"，
             * 而那套交接（DetachHookForHost + dispatcher 往返 + 回滚）正是
             * ScheduleHookHostRecovery 在做的事 —— 为省几百毫秒把它搬进启动路径，
             * 换来的是"钩子归属判错"的风险，而 _hookHostReady 同时是 SNIPSCOPE 闸门和
             * 注入下沉的前提（v1.9.1 刚因为这个出过事）。所以：不动控制流，只让它能早退。
             */
            HostWaitOutcome outcome = WaitHostReady(ready, hookFailed, HostWaitBudgetMs);
```

替换 770–773：

```csharp
            if (outcome == HostWaitOutcome.HookFailed)
                CoreLog.Warn("钩子宿主未能安装钩子，改由本进程自己装钩子");
            else if (outcome == HostWaitOutcome.HostExited)
                CoreLog.Warn("钩子宿主进程已退出，改由本进程自己装钩子");
            else
                CoreLog.Warn($"钩子宿主 {HostWaitBudgetMs} 毫秒内没有就绪，改由本进程自己装钩子");
```

在 152 行之后插入：

```csharp
    /// <summary>等宿主 READY 的预算。成功路径不会用完它，只有"宿主慢但还活着"才用到。</summary>
    private const int HostWaitBudgetMs = 2500;

    /// <summary>等宿主 READY 的结局。逐格钉在 SelfTest.HookHostGate.cs 的 TestHookHostWait。</summary>
    internal enum HostWaitOutcome
    {
        /// <summary>READY 到了：交接开始。</summary>
        Ready,
        /// <summary>宿主自报"钩子装不上"（HOOKFAIL）：立刻回退本进程。</summary>
        HookFailed,
        /// <summary>宿主进程已经没了：不必再等满预算。</summary>
        HostExited,
        /// <summary>预算用完且宿主还活着：按老规矩回退本进程。</summary>
        Timeout,
    }

    /// <summary>
    /// 纯判据：这一格该按什么结局收场。
    ///
    /// READY 优先级**最高**：READY 已到、进程紧接着退出时，钩子其实已经装上了，
    /// 按"宿主没了"处理会让本进程再装一次 —— 那正是历史上"按一下打开两个程序"的形状。
    /// </summary>
    internal static HostWaitOutcome DecideHostWait(bool ready, bool hookFailed, bool hostExited)
    {
        if (ready) return HostWaitOutcome.Ready;
        if (hookFailed) return HostWaitOutcome.HookFailed;
        if (hostExited) return HostWaitOutcome.HostExited;
        return HostWaitOutcome.Timeout;
    }

    /// <summary>
    /// 等宿主 READY。分片只是为了"看清还有没有等下去的意义"：
    /// 每片最多 100ms，两个信号谁先置位都立刻返回，成功路径与原来的 WaitAny 等价。
    /// </summary>
    private HostWaitOutcome WaitHostReady(
        ManualResetEventSlim ready, ManualResetEventSlim hookFailed, int budgetMs)
    {
        const int SliceMs = 100;
        long begin = Environment.TickCount64;
        var handles = new WaitHandle[] { ready.WaitHandle, hookFailed.WaitHandle };
        HostWaitOutcome outcome;
        while (true)
        {
            WaitHandle.WaitAny(handles, SliceMs);
            outcome = DecideHostWait(ready.IsSet, hookFailed.IsSet, HostProcessGone());
            if (outcome != HostWaitOutcome.Timeout) break;
            if (Environment.TickCount64 - begin >= budgetMs) break;
        }
        CoreLog.Info($"钩子宿主等待结束：{outcome}，耗时 {(int)(Environment.TickCount64 - begin)}ms");
        return outcome;
    }

    /// <summary>
    /// 宿主进程是不是已经不在了。拿不到句柄（explorer 借权拉起时 `_hookHost` 是 null、
    /// `_hookHostPid` 还没从 HELLO 里补上）一律按"还在"处理 —— 宁可等满预算，
    /// 也不能把一个活着的宿主误判成死了。
    /// </summary>
    private bool HostProcessGone()
    {
        try
        {
            if (_hookHost != null) return _hookHost.HasExited;
            if (_hookHostPid > 0)
            {
                using var p = System.Diagnostics.Process.GetProcessById(_hookHostPid);
                return p.HasExited;
            }
        }
        catch (ArgumentException) { return true; }   // GetProcessById 抛这个 = 进程已经没了
        catch { }
        return false;
    }
```

### 为什么

- 成功路径：READY 一到 `WaitAny` 就返回（与改前完全一样，只多一次 `IsSet` 读）。不引入任何延迟。
- 失败路径：从"固定 2500ms"变成"≤100ms 一跳就能发现进程没了"。省下 **2.4 秒**白等，而这 2.4 秒里用户既没有窗口也没有热键。
- 附带产出一条日志：`钩子宿主等待结束：Ready，耗时 137ms`。这是这条改动真正的长期价值 —— 现在没人知道这段到底多少毫秒，有了它下一轮可以直接决定要不要把 `HostWaitBudgetMs` 降到 1500（改一个常量，不用改结构）。
- 为什么不上异步：见注释。`ScheduleHookHostRecovery` 已经是"后台线程等 READY + dispatcher 往返 detach/attach + 失败回滚"，那套复杂度是为"运行中宿主崩了、热键不能有空窗"付的。启动时还没有钩子要交接，把它搬进启动路径纯亏。

### 验证

自检加在 `src/InputPlus/SelfTest.HookHostGate.cs` 末尾：

```csharp
    /// <summary>
    /// 等宿主 READY 的三格判据（2026-12-12）：READY 最优先、宿主死了立刻放手、预算到才认输。
    /// 钉的是"启动不再白等 2.5 秒"这件事本身 —— 三格错任何一格，现场形状分别是
    /// "交接不生效"、"白等 2 秒"、"两个引擎同时装钩子（按键执行两次）"。
    /// </summary>
    private static void TestHookHostWait()
    {
        Check("宿主等待：READY 到了 → 交接",
            AppHost.DecideHostWait(true, false, false) == AppHost.HostWaitOutcome.Ready);

        /* 两格同时为真：READY 已到、进程紧接着退出。必须按 READY 交接 ——
         * 按"宿主没了"处理就是"本进程又装一次钩子"，即"按一下打开两个程序"。 */
        Check("宿主等待：READY 与进程退出同时 → 仍按 READY 交接",
            AppHost.DecideHostWait(true, false, true) == AppHost.HostWaitOutcome.Ready,
            "这一格判反 = 两套钩子同时装");

        Check("宿主等待：宿主自报装不上 → 立刻回退",
            AppHost.DecideHostWait(false, true, false) == AppHost.HostWaitOutcome.HookFailed);

        /* 本次改动唯一的行为变化就在这一格：改前要坐满 2500ms。 */
        Check("宿主等待：宿主进程已退出 → 不再等满预算",
            AppHost.DecideHostWait(false, false, true) == AppHost.HostWaitOutcome.HostExited,
            "改前这一格白等 2500ms");

        Check("宿主等待：三格都没动静 → 预算用完才回退",
            AppHost.DecideHostWait(false, false, false) == AppHost.HostWaitOutcome.Timeout);
    }
```

注册：`src/InputPlus/SelfTest.cs` 里 `T(nameof(TestHookHostGate), TestHookHostGate);` 之后加一行
`T(nameof(TestHookHostWait), TestHookHostWait);`

真机验证那 2.4 秒：

```
ren src/iphook/target/release/iphook.dll iphook.dll.bak   # 让宿主起不来
src\InputPlus\bin\Debug\net10.0-windows\win-x64\InputPlus.exe --tray
# 期望日志：钩子宿主等待结束：HostExited，耗时 <200ms   （改前是 2500ms 左右）
ren src/iphook/target/release/iphook.dll.bak iphook.dll
```

### 风险 / 回滚

- 风险只在 `HostProcessGone` 误判这一个点。三种降级都写了：`_hookHost==null` + `_hookHostPid==0` → 当"还在"；`GetProcessById` 抛非 `ArgumentException` → 当"还在"；只在 `HasExited` 明确为 true 或进程查不到时才放手。
- 回滚：一个 `git revert`，改动集中 1 个文件 3 处 + 1 个自检方法 + 1 行注册，不碰 `Engine`、不碰交接逻辑。
- 已发布行为影响：成功路径耗时不变、日志多一行；失败路径提前回退到**本来就会走的**本进程钩子（同一个分支，只是早了 2.4 秒）。

---

## A2 〔纯收益〕P1-3 补齐：钩子探针短路 + "装了几套钩子"日志

### 目标

`src/InputPlus/Modules/HoldDrag/Input/HookEngine.cs`

- 键盘回调探针：**490**（每颗键都执行）
- 鼠标回调探针：**523**、**533**（已被 `!= 512` 排除了移动，只对按键/滚轮执行）
- 新日志插入点：`Install()` 成功返回之前（**300 / 362 之后的收尾处**）

### 现状

```csharp
                Native.KBDLLHOOKSTRUCT kb = Marshal.PtrToStructure<Native.KBDLLHOOKSTRUCT>(lParam);
                HookProbe.W("KB-in nCode=" + nCode + " msg=" + ((IntPtr)wParam).ToInt64() + " vk=" + kb.vkCode
                    + " scan=" + kb.scanCode + " flags=0x" + kb.flags.ToString("X")
                    + " extra=0x" + kb.dwExtraInfo.ToInt64().ToString("X"));
```

### 改后（三处同形，逐个加 `if`）

```csharp
                /* 探针默认关（HOLDRAG_PROBE!=1），但**实参字符串在调用前就拼好了** ——
                 * HookProbe.W 内部才判 _enabled，那时候 8 次 int→string 和 2 次 ToString("X")
                 * 已经白花了。这里是低级钩子回调，系统只给 300ms 预算（超时就把钩子静默摘掉），
                 * 不该为关着的探针付任何代价。
                 * 加一个短路：探针开着时输出**逐字节相同**，关着时一次分配都不做。 */
                if (HookProbe.Enabled)
                {
                    HookProbe.W("KB-in nCode=" + nCode + " msg=" + ((IntPtr)wParam).ToInt64() + " vk=" + kb.vkCode
                        + " scan=" + kb.scanCode + " flags=0x" + kb.flags.ToString("X")
                        + " extra=0x" + kb.dwExtraInfo.ToInt64().ToString("X"));
                }
```

`HookProbe` 若没暴露 `Enabled`，加一个只读属性转发 `_enabled`（不改 `_enabled` 的初始化方式）。

`Install()` 收尾加：

```csharp
        /* 现场日志里能一眼看出"这一刻全机装了几套低级钩子"。
         *
         * 以前这件事完全不可见：拖拽这套自带 WH_KEYBOARD_LL(13) + WH_MOUSE_LL(14)，
         * 而主程序的钩子（原生 iphook，或 Core/Input/KeyboardHook.cs 的回退路径）也在装。
         * 低级钩子是**链式**的：同一个按键/鼠标事件要依次过每一个回调，全部返回后才交付
         * 目标窗口。排"打字发飘""拖动卡一下"时，第一个要排除的就是这个。 */
        CoreLog.Info(Engine.HookDelegatedToHost
            ? "按住拖拽钩子已安装：全机 1 套（主钩子在宿主进程里）"
            : "按住拖拽钩子已安装：全机 2 套（本进程主钩子 + 拖拽钩子，同一事件过两次回调）");
```

### 为什么

- 键盘那条：7 次 int→string + 2 次十六进制格式化，约 120–160 B 字符串。每颗键按下、抬起各一次；打字约 20–30 次/秒 → 约 4KB/s 垃圾 + 每次 1–3µs 纯格式化。**量不大**（不夸大），但它在低级钩子回调里、且收益为零。
- **不要误伤**：523 / 533 都被 `if (… != 512)` 包着（512 = WM_MOUSEMOVE），鼠标移动**不会**拼串。别按"1kHz 分配"去理解。
- 日志那条收益不是性能，是**可观测性**：双钩子这件事目前只有读源码才知道。

### 验证

```
src\InputPlus\bin\Debug\net10.0-windows\win-x64\InputPlus.exe --selftest --only=HoldDrag
# 期望：[子集 TestHoldDrag] 全绿（短路不该改变任何行为）

set HOLDRAG_PROBE=1 && …InputPlus.exe --selftest --only=HoldDrag
# 期望：%TEMP%\holddrag-probe-<pid>.log 与改前逐行一致（格式化串没动）
```

### 风险 / 回滚

- 零行为风险：`Enabled` 读的是一次性环境变量判定，短路后探针开着的输出完全相同。
- 回滚：`git revert`；三处 `if` + 一条 `CoreLog.Info`。

---

## A3 〔纯收益〕FontManager 每次 get 都 new FontFamily

### 目标

`src/InputPlus/UI/Theme/FontManager.cs`，**52、55 行**（`Apply` 在 **65–90**）

### 现状

```csharp
    /// <summary>界面正文字体。选中的字体排在前面，后面挂上出厂链做**缺字兜底**。</summary>
    public static FontFamily UiFamily => Build(Family, BuiltInUi);

    /// <summary>等宽区域字体。跟随开关打开时与界面字体一致，否则回到出厂等宽链。</summary>
    public static FontFamily MonoFamily => FollowMono ? Build(Family, BuiltInUi) : Build("", BuiltInMono);
```

### 改后

```csharp
    /// <summary>界面正文字体。选中的字体排在前面，后面挂上出厂链做**缺字兜底**。</summary>
    public static FontFamily UiFamily => _uiFamily ??= Build(Family, BuiltInUi);

    /// <summary>等宽区域字体。跟随开关打开时与界面字体一致，否则回到出厂等宽链。</summary>
    public static FontFamily MonoFamily => _monoFamily ??= FollowMono ? Build(Family, BuiltInUi) : Build("", BuiltInMono);

    /* 缓存住这两个实例：Build 每次都要拼一个逗号串再 new 一个 FontFamily（会重新解析族名链）。
     * 今天只有 Apply 调它，所以**目前的实测成本是 0** —— 这条改动的价值不在省 CPU，
     * 而在把"同一个字体串永远拿到同一个实例"变成结构保证：Application.Resources 里存的是
     * **实例**，一旦有人图省事把 `{Binding UiFamily}` 之类挂到界面上，
     * 没有缓存就会变成"每次取资源都换一个新对象"，WPF 侧所有字体回退链跟着重建。 */
    private static FontFamily? _uiFamily;
    private static FontFamily? _monoFamily;
```

`Apply` 里紧跟 `FollowMono = followMono;` 之后加两行：

```csharp
        /* 两个缓存必须跟 Family/FollowMono 一起失效，而且要在下面写 Resources **之前** ——
         * 顺序反了就是"改了字体不生效"（写进去的还是旧实例）。 */
        _uiFamily = null;
        _monoFamily = null;
```

### 为什么

诚实版：今天的实测成本 = 0。这是防回归的结构性改动，不是性能优化。

### 验证

```csharp
        /* 同一串字体 → 同一个实例：Resources 里存的是引用，换一次就重建一次回退链。 */
        InputPlus.UI.Theme.FontManager.Apply(null, followMono: true);
        Check("字体：UiFamily 取两次是同一个实例",
            ReferenceEquals(InputPlus.UI.Theme.FontManager.UiFamily, InputPlus.UI.Theme.FontManager.UiFamily));

        /* 换字体必须换实例 —— 缓存最危险的错法就是忘了在 Apply 里失效。 */
        var before = InputPlus.UI.Theme.FontManager.UiFamily;
        InputPlus.UI.Theme.FontManager.Apply("Consolas", followMono: true);
        Check("字体：Apply 之后换成新实例（缓存有失效）",
            !ReferenceEquals(before, InputPlus.UI.Theme.FontManager.UiFamily));
        InputPlus.UI.Theme.FontManager.Apply(null, followMono: true);   // 复位，别把用户设置带跑
```

> 这条自检会改全局状态，必须两头复位（本项目公约：自检不许污染真实配置，见 DECISIONS D26/D27）。

### 风险 / 回滚

`??=` 只在 null 时赋值，`Build` 永不返回 null → 不会把 null 交给 WPF。回滚 = 删两行缓存 + 两行字段。

---

## A4 〔纯收益〕`.gitignore` 宽规则

### 目标

`.gitignore` 第 **4–9** 行

### 现状

```
2	bin/
3	obj/
4	[Dd]ebug/
5	[Rr]elease/
6	x64/
7	x86/
8	[Aa][Rr][Mm]/
9	[Aa][Rr][Mm]64/
```

### 改后（删 6 行，留注释）

```gitignore
# ---- .NET / 构建产物 ----
# 只留 bin/ 与 obj/：忽略一个目录就等于忽略它下面的一切，
# `src/InputPlus/bin/Release/net10.0-windows/win-x64/` 由第 2 行就够了。
# 下面这六条（[Dd]ebug/ [Rr]elease/ x64/ x86/ [Aa][Rr][Mm]/ [Aa][Rr][Mm]64/）
# 是 VS C++ 时代的产物目录，本工程从不生成；它们**匹配任意层级**，
# 一旦仓库里出现同名源码目录（比如按版本归档的 src/Release/）就会被静默吞掉。
# 这不是假想：本文件下面 icons/ 那条注释写着「2026-10-25 误删过一次，靠反编译才找回来」。
bin/
obj/
publish/
dist/
```

### 为什么

- 这六条当前**一条都没在用**：`git ls-files | grep -E '(^|/)(obj|bin|target)/'` = 0。
- 它们**正在掩盖一个事实**：`src/InputPlus/bin2/Release/…` 之所以没显示成 `??`，靠的是第 5 行 `[Rr]elease/`，而**不是** `bin/`（`bin2` ≠ `bin`）。`bin2/` 已由主理人删除，这个依赖随之消失；留着第 5 行只会让下一个 `bin2/Debug` 继续隐身。
- 误伤面：任何层级的 `Release/`、`Debug/`、`x64/`、`ARM/` 目录。

### 验证（能真的红）

```bash
git check-ignore -v src/InputPlus/bin/Release/net10.0-windows/win-x64/InputPlus.dll
# 改后期望：.gitignore:2:bin/     （改前是 .gitignore:5:[Rr]elease/）

mkdir -p src/Release && touch src/Release/keep.md
git status --porcelain          # 改后期望出现 "?? src/Release/"（改前什么都没有 = 被静默吞掉）
rm -rf src/Release
git status --porcelain          # 期望空
```

### 风险 / 回滚

风险：若真有人把产物写进 `obj/x64/` 之类，`obj/` 仍覆盖。回滚 = 把 6 行加回去。

---

## A5 〔纯收益〕文档漂移（net7.0 已不存在）

| # | 文件:行 | 现状 | 改成 |
|---|---|---|---|
| 1 | `DECISIONS.md:11` | 多目标 `net10.0-windows;net7.0-windows` | **不改这一行**（该文件规定"不回头改写已落地的决定"），改在文件末尾追加 D28 |
| 2 | `docs/qbar/DECISIONS.md:61` | `net7.0-windows 线同样可用，省一层 P/Invoke 维护。` | 追加注解：`（原话里的"net7.0-windows 线同样可用"已失效：2026-11 起单目标 net10.0-windows。该决定本身不依赖它 —— ShellExecuteEx 路线与 TFM 无关。）` |
| 3 | `ACCEPTANCE.md:246` | `\| dotnet build -f net7.0-windows（Win7 线） \| **通过**，0 警告 0 错误 \|` | 改成 `\| ~~dotnet build -f net7.0-windows（Win7 线）~~ \| **已失效（D28）** \| 2026-11 起单目标 net10.0-windows，这条命令现在报 NETSDK1005 \|` |
| 4 | `ACCEPTANCE.md:202` | `…；-f net7.0-windows → 0 警告 0 错误（…）` | 句末追加 `（当时确为双 TFM；2026-11 起收敛为单目标，见 DECISIONS.md D28）`，**历史验收结论不改** |
| 5 | `src/InputPlus/SelfTest.cs:469` | 注释里的 `（net7/win-x86）` | 删掉该括号 |

`DECISIONS.md` 末尾追加：

```markdown
## D28 单目标 TFM：撤掉 net7.0-windows（推翻第一节的多目标写法，2026-12-12）

- **决定**：`src/InputPlus/InputPlus.csproj` 只保留 `net10.0-windows`，不再多目标。
- **理由**：Rust 侧 tantivy 要求 1.91+ 工具链，Win7 线无法链接索引内核
  （BUILD.md 已写「Win7/Win10 与 x86 的形态已经删除」）。留一条编不过的目标
  只会让 `-f net7.0-windows` 这类命令、文档、注释一起漂移。
- **影响**：`dotnet build -f net7.0-windows` 现在报 NETSDK1005（assets 里没有该目标）。
  第一节的技术栈描述保留作历史记录，不再作为现状依据。
```

### 验证

```
grep -rn "net7\.0" --include=*.md . | grep -v CHANGELOG.md
# 期望：只剩 docs/qbar/DECISIONS.md 那条带"已失效"注解的
dotnet build src/InputPlus/InputPlus.csproj -c Debug -f net7.0-windows
# 期望：NETSDK1005 —— 这条命令本身就是漂移的证据
```

CHANGELOG.md 里的 net7 属历史记录，**一律不改**。

---

## A6 〔纯收益·发布后单独提交〕CHANGELOG 1.24MB 切分

### 目标

`CHANGELOG.md`：1,300,576 B / 18,446 行 / 446 个 `## v` 小节。

### 切分

- `CHANGELOG.md` = 现 **1–3249 行**（v1.9.4 … v1.7.100，188KB）+ 现 **18421–18446 行**（`---` + `## 与上游 Capslock+ 的差异`，1KB）；文件开头插入：

```markdown
> **更早的版本（v1.7.99 及以前）见 [CHANGELOG-archive.md](CHANGELOG-archive.md)。**
> 本文件只保留最近约 30 个版本 —— 不是历史被删了，是它太长了（1.24MB）：
> 每次发版的 diff、GitHub 的渲染、编辑器的打开都要付这份钱。

```

- 新文件 `CHANGELOG-archive.md` = 现 **3250–18420 行**（v1.7.99 … v1.0.0，15,174 行 / 1,081KB），开头插入：

```markdown
> 本文件是 v1.7.99 及更早的历史，由 CHANGELOG.md 于 2026-12-12 切出。
> 当前版本的说明见 [CHANGELOG.md](CHANGELOG.md)。

```

结果：`CHANGELOG.md` 1,270KB → **189KB（−85%）**。

### 工具兼容性（已逐个核过，都不需要改）

- `tools/release.ps1:224-247`：从第 0 行往下搜 `^## v<本版>`，命中即截到下一个 `^## v\d` —— 永远找的是最新版，切分后仍在新文件里。
- `.github/workflows/release.yml:88-92`：只在 `release-notes.md` 缺失时兜一句"请见仓库 CHANGELOG.md"。
- `src/InputPlus/UI/Views/AboutView.xaml.cs:384`：打开 `…/blob/main/CHANGELOG.md`，指向当前文件。
- README / BUILD / ACCEPTANCE / PROGRESS 对 CHANGELOG 的提及都是文字指向。

代价要如实写在提交信息里：仓库体积**略微变大**（多存一份约 1MB blob），这条路换来的是人和工具的可读性，不是性能。

### 验证

```bash
wc -c CHANGELOG.md CHANGELOG-archive.md    # 期望 ~189KB / ~1081KB
grep -c '^## ' CHANGELOG.md                # 期望 118 个版本小节 + 1 个"与上游"
grep -n '^## v1.9.4' CHANGELOG.md           # 期望在第 2 行之后（指针之后）
```

### 风险 / 回滚

`git log --follow CHANGELOG.md` 会断在切分点（内容仍在 archive 里）。回滚 = revert，两文件合回去，内容无损（纯剪切粘贴）。

---

## B1 〔不做·撤回〕`async void` 计时器重入：**上一轮误报**

**结论：不存在重入路径，不改任何代码。**

证据（`QbarWindow.xaml.cs`）：

- `_suggestTimer` 间隔 250ms，**只在** `ScheduleSuggestions()` 里 `Start()`，`OnSuggestTimerTick` 第一句就是 `Stop()` 且永不重启 → 一次性计时器。
- `ScheduleSuggestions()` 第一句是 `CancelSuggestionRequest()`，它 `Cancel()` + `Dispose()` 旧 CTS 并 `_suggestSeq++`。
- 落地前有 `if (seq == _suggestSeq)` 守卫 → 被打断那一路的结果不会上屏。
- 异常有外层 `catch`；就算漏出去，`App.OnUnhandled` 是 `e.Handled = true` → 记日志 + 一条 toast，不崩。

**为什么加 `_tickBusy` 反而有害**：现在"新输入 → 立刻取消旧请求"是靠 `CancelSuggestionRequest` 完成的；加一个 busy 闸，第二次 Tick 会被直接吞掉，旧请求取消后没人重新发起，用户看到的是"联想结果停在上一轮"。**不要改。**

---

## B2 〔下一版〕双钩子合并

| 谁 | 位置 | 装什么 |
|---|---|---|
| 主程序（托管） | `Core/Input/KeyboardHook.cs:527`、`:534` | `WH_KEYBOARD_LL`(13) + `WH_MOUSE_LL`(14) |
| 主程序（原生） | `iphook.dll`（宿主进程，或本进程回退） | 键盘钩子 |
| 按住拖拽 | `Modules/HoldDrag/Input/HookEngine.cs:217`、`:300`、`:362` | `SetWindowsHookExW(13,…)` + `SetWindowsHookExW(14,…)` |

**不是双倍事件**：低级钩子是链式的，同一事件依次过一次回调，全部返回后才交付目标窗口。是"多一次回调"：多一次 `Marshal.PtrToStructure` + `AltDragSink` 里完整的几何计算（在**回调线程内同步算**），键鼠各多一个 300ms `LowLevelHooksTimeout` 窗口。

**触发条件**：`AppSettings.HoldDragEnabled == true`（**默认 false**）且未被 `_suspended`。opt-in，不是默认路径。

**为什么本版不做**：唯一正确改法是让 HoldDrag 消费主钩子事件、删掉自己的 `HookEngine`，等于重写 AltSnap 输入层（17 文件 9,572 行，一半是围绕"钩子线程 + 重装 + 看门狗"）。收益"少一次回调"，风险"整个功能坏掉"。

**下一版开工前必须先有这张表**：`HoldDragEnabled` 开/关各测一轮「鼠标移动 → 光标响应」端到端延迟（同机、同段拖动、各 30 次取中位数）。没有这张表不要动结构。

---

## B3 〔不做·产品决策〕PdfPig 体积

`PdfPig/0.1.16` 一个包带 7 个 dll，合计 **5,721,600 B**；`dist/1.9.4/InputPlus.exe` = 19,694,627 B → **29.1%**。全仓库只有一个调用点：`Core/Qbar/Content/TextExtractor.cs:257` 的 `PdfDocument.Open(path)`。

| 路线 | 数字 | 代价 |
|---|---|---|
| A 延迟加载 | 单文件发布下**省 0 字节**（捆绑程序集本来就按需加载，延迟改的是时机不是体积）。要真拿掉 5.72MB 只能把这 7 个 dll 拆成旁边文件：19.69MB → **13.97MB（−29%）** | 推翻 csproj 明写的取舍"只有一个 exe，用户不知道该点哪个"：发布形态 1 个文件变 8 个；dll 被杀软删掉时 PDF 抽取静默失效 |
| B 换更轻的实现 | **没有更轻的纯托管替代**。pdfium 原生绑定自带约 8MB 原生库，更重；iText 体积更大且 AGPL 与本项目许可证不合 | 换不动 |

**本版不动。** 真要减 29%，唯一干净的路是砍掉"搜 PDF 正文"（文件名仍可搜）—— 那是产品决策。

**顺带一条不建议做**：`DocumentLayoutAnalysis.dll`（248KB）在唯一调用点里用不到，但它在同一个 nupkg 里，只能发布时单独剔除 —— 换来"升级 PdfPig 后一旦用上就在运行期 FileNotFound"的隐患，1.2% 不值得。
