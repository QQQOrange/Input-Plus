# Input-Plus 架构与性能审查（2026-12-04）

- **审查人**：架构师 高见远（software-architect）
- **版本**：v1.7.96，HEAD `8134a48`，工作区干净
- **审查方式**：只读。未修改任何源文件、未执行 git 写操作、未构建。
- **审查范围**：维度 A（代码结构）+ 维度 B（性能）
- **证据规则**：本报告每一条都带 `文件路径:行号` + 关键代码片段。凡是无法定位到行号的怀疑一律不写进正文，而是列进第 4 节「已核实但判定无问题」或直接放弃。

> ## 修订记录（2026-12-04，QA 复核后）
>
> 本报告初稿经 QA 复核，有 3 处需要更正。**更正已全部落地到正文**，并在对应章节就地标注了「初稿错在哪、为什么错」，以便读者判断该条结论的可信度：
>
> | 条目 | 初稿 | 更正后 | 原因 |
> |---|---|---|---|
> | 2.1 `SnippetDebugOn` | **P0**，「11 处调用点里 2 处在每键热路径」 | **P2**，「每键 1 次，且仅在用户配了别名时」 | `:1111` 那处在 `if (ShouldResetSnippetFocus(...))` 内部（常态 0 次）；`:684` 被 `:655-660` 的「没配别名就 return」挡住。CPU 收益很小，保留 P2 的理由是三处失实注释（认知成本） |
> | 2.8 Core↔Modules | 「真实的**编译期循环依赖**」 | 「**命名空间级双向引用**」 | 两者同属一个程序集，C# 允许，不影响构建。真实代价是「Modules 无法独立编译/测试」这个模块化目标落空 |
> | 2.9 P/Invoke 重复 | 「实测 **18 组**（不是 10 组）」 | 「全量 **107 个函数名 / 283 份声明**」 | 我的 18 是约 30 个常见函数名的**抽样**，非全量。QA 核对确认逐份行号全部正确 |
>
> 未被 QA 质疑、维持原判的条目：2.2、2.3、2.4、2.5、2.6、2.7、2.10、2.11、2.12、2.13、2.14。
>
> **教训（供后续审查参考）**：2.9 的错误是「用抽样冒充全量」—— 我在正文里写了「实测」却没写清抽样范围，读者无法判断这个数字的覆盖率。**凡写「实测 N」时必须同时给出扫描口径**（本报告 2.9 现在附了可复现的 `grep` 命令）。

> **与既有审查的边界**：`docs/audit-2026-12-03/01~04`、`OPTIMIZATION-DONE-2026-12-03.md`（27 项已实施）、`MEMORY-ARCH-REVIEW-2026-12-03.md`（内存实测）、`UI-CONSISTENCY-AUDIT-2026-12-03.md`、`AUDIT-2026-12-03-ROADMAP.md`（P0 清单）已覆盖的结论，本报告**不重写**。凡涉及之处只在「增量」角度补一句（例如：`SendMessageTimeoutW` 缺 `SetLastError` 是既有 P0，本报告新增的事实是「现在有 3 份声明，属性互不一致」）。
>
> **本报告的增量**：① v1.7.88→v1.7.96 这 5 个版本新引入的结构/性能问题；② 上述审查完全没碰过的区域（Rust 三个库的 FFI 边界一致性、HookHost 常驻唤醒、玻璃渲染线程生命周期、Qbar 命令表重建）；③ 对照 6 个参考项目的**具体可借鉴点**（带上游 `文件:行号`）。

---

## 1. 结论摘要（按优先级排序，每条一句话）

| # | 优先级 | 结论 |
|---|---|---|
| 1 | **P2** | `SnippetDebugOn` 在 v1.7.88→96 期间从「一次静态读」退化成「每次访问读环境变量」，而它自己的注释还在说「一次静态读」。**降级说明见 2.1**：实际每键只多 1 次读取，且只在用户配了别名时才走到。 |
| 2 | **P0** | 片段（别名）判定的每键热路径上有 **4 处独立的无谓分配**：前缀列表每次 `new List`、候选列表每次 `Where().ToList()`、`MatchSpan` 每次 2 个 StringBuilder + 每候选 2 个 string、`AllowedIn` 每候选一次 `Split`。 |
| 3 | **P0** | `NoteSnippetFocus()` 每键执行一次，里面是 **4 次 P/Invoke + 1 个 StringBuilder + 1 个 string + 1 次 `Marshal.SizeOf`**，全部只为了判断「有没有换输入框」。 |
| 4 | **P0** | `ipglass` 是三个 Rust 库里**唯一**用 `panic = "abort"` 且**零 `catch_unwind`** 的（iphook/ipidx 各 6 处并明确注释「刻意不写 abort」）—— 玻璃层一次 panic 会直接 `abort()` 掉整个 WPF 进程，`GlassLoop` 那段精心写就的 try/catch 挡不住。 |
| 5 | **P1** | HookHost 进程常驻 **50Hz + 10Hz + 20Hz 三条唤醒**，其中 10Hz 那条每轮做 2 次文件 syscall + 1 次 `Process.GetProcessById().HasExited`。 |
| 6 | **P1** | 玻璃渲染线程 `while(true)` **永不退出**：Qbar 收起后仍以 40Hz（`Thread.Sleep(25)`）空转到进程结束。 |
| 7 | **P1** | `QbarCommandStore.Effective()` 每次查询重建整张命令表（9 个内建对象 + 每条用户命令再重建一次），而它被 `RunQuery` 和 `QueryInternal` 各调一次 —— 单次输入至少重建 3 遍。 |
| 8 | **P1** | Core ↔ Modules 存在**命名空间级双向引用**：`Core/HoldDrag/HoldDragService.cs` 引用 `Modules.HoldDrag.*`，而 `Modules/HoldDrag/Core/AltDragSink.cs:956` 又反向引用 `InputPlus.Core.HoldDrag.OwnWindowRegistry`；Core 的鼠标钩子热路径还直接读 `Modules.HoldDrag.HookProbe`。 |
| 9 | **P1** | Win32 P/Invoke 重复声明**全量扫描 107 个函数名**（涉及 283 份声明），最严重的 `GetWindowThreadProcessId` 7 份；3 份 `SendMessageTimeoutW` 的 `SetLastError` 属性互不一致。 |
| 10 | **P1** | `ipglass_last_error` 返回 UTF-8 字节（Rust `CString`），托管侧却用 `Marshal.PtrToStringAnsi`（中文 Windows = GBK）解码 —— 非 ASCII 诊断信息必然乱码，而同一项目的 `TantivyApi` 明确写了「不能用 ANSI」。 |
| 11 | **P2** | `TantivyApi.Utf8()` 把原生缓冲做了**三次拷贝**（`new byte[]` → `Marshal.Copy` → `GetString` → `Deserialize(string)`），而同文件的出方向已经用了 `ArrayPool`。 |
| 12 | **P2** | 483 处 `[DllImport]`、**0 处 `[LibraryImport]`** —— 全部走运行时封送生成，没有一处走编译期源生成器。 |
| 13 | **P2** | SelfTest 占程序集 **19.2%** 体积（1690KB / 8788KB，53 个文件），91 个生产文件里埋了 `*ForTest`/`*ForRender` 缝。 |
| 14 | **P2** | 7 个巨型文件共 23293 行；`Modules/HoldDrag` 自带一套并行基础设施（`Log`/`Loc`/`AppPaths`），其中 `AppPaths.cs` 是**零引用死代码**。 |

---

## 2. 逐项详述

### 2.1 【P2】`SnippetDebugOn` 从静态读退化为每次访问读环境变量（v1.7.88→96 回归）

> **优先级修订（2026-12-04，QA 复核后）**：本条初稿定为 P0，理由写的是「11 处调用点里有 2 处在每键热路径上」。**这个描述不准确**，实测修正如下，优先级相应降为 **P2**：
> - `Triggers.cs:1111` 那处读取在 `if (ShouldResetSnippetFocus(...))` **内部**（`:1112`），只有焦点真的换了才执行 —— 常态下每键 0 次。
> - `Triggers.cs:684` 那处虽然每键走到，但 `ObserveSnippet` 在 `:655-660` 有一条「① 一条别名都没配：立刻返回」的早退，**用户没配别名时根本到不了这里**。
> - 所以准确口径是：**每键多 1 次环境变量查询，且仅在用户配了别名时**。开销本身很小。
>
> 保留 P2 而不是撤掉的理由是它的**第二重价值**：`Triggers.cs:14` 的注释说「一次静态读」、`:19-20` 说「每次按键都要多拼一行字符串」，而 `QbarWindow.xaml.cs:3384` 的注释声称「和 `CLP_SNIPDBG` 同一套做法」——**三处注释都在描述一个已经不存在的行为**。这类「注释与实现脱节」会让下一个人误判这里已经优化过，代价是认知而非 CPU。

#### 问题描述

`CLP_SNIPDBG` 诊断开关在 v1.7.88 之前是 `static readonly bool`（进程启动读一次）。在 v1.7.88→v1.7.96 这 5 个版本里，它被改成了一个**每次访问都调 `Environment.GetEnvironmentVariable`** 的属性。而它自己的文档注释仍然写着「平时零开销（一次静态读）」——注释与实现已经不一致。同时，项目里另外三个同类开关（`QbarTextDebugOn` / `CLP_SCROLL_TRACE` / `HOLDRAG_PROBE`）都还是正确的 `static readonly` 写法，说明这是一处**孤立退化**而不是有意的设计变更。

#### 证据

`src/InputPlus/Core/Input/HotkeyEngine.Triggers.cs:13-21`：

```csharp
/* DEBUG-SNIP：`CLP_SNIPDBG=1` 时把片段判定的每一步写进日志。
 * 只在排查"别名为什么不展开"时打开，平时零开销（一次静态读）。
 * ...
 * 之后回到环境变量门控 —— 默认开着的诊断在用户机器上是噪声，
 * 而且每次按键都要多拼一行字符串。 */
private static bool SnippetDebugOn =>
    Environment.GetEnvironmentVariable("CLP_SNIPDBG") == "1";
```

注释第 14 行说「一次静态读」，第 19-20 行说「每次按键都要多拼一行字符串」——后者正是当前实现会做的事。

11 处读取点（`grep -n "SnippetDebugOn"`），**按实际触发频率重新标注**：

| 位置 | 实际频率 |
|---|---|
| `Core/Input/HotkeyEngine.Triggers.cs:684` | **每键 1 次** —— 但被 `:655-660` 的「没配别名就 return」挡住，没配别名的用户不走 |
| `Core/Input/HotkeyEngine.Triggers.cs:1111` | **常态 0 次** —— 在 `if (ShouldResetSnippetFocus(...))` 内部（`:1112`），只在焦点真的换了时执行 |
| `Core/Input/HotkeyEngine.Triggers.cs:750, 765, 843, 851, 860, 891` | 空格 / 展开分支，低频 |
| `Core/Input/HotkeyEngine.Bindings.cs:566` | 绑定判定，低频 |
| `Core/Input/HotkeyEngine.KeyEvents.cs:519` | `OnKeyEventCoreInner` 修饰键分支，每个修饰键 1 次 |

`Environment.GetEnvironmentVariable` 在 .NET 上不是缓存的：它要进 `Environment.Variables` → 走 Win32 `GetEnvironmentVariableW`（托管侧有一层 `Dictionary` 缓存但带锁且需要 `String` 分配做键比较）。

**同项目内的正确写法（证明这是退化而非设计）**：

`src/InputPlus/UI/Windows/QbarWindow.xaml.cs:3386-3389`：

```csharp
private static bool QbarTextDebugOn => _qbarTextDebug == 1;      // :3386

private static readonly int _qbarTextDebug =                     // :3388
    ...;                                                          // 一次静态环境变量读
```

而它的注释明确写着「一次静态环境变量读，**和 `CLP_SNIPDBG` 同一套做法**」—— 这句注释现在已经是错的。

`src/InputPlus/Core/Scroll/SmoothScrollService.cs:895-896`：

```csharp
private static readonly bool _traceOn =
    Environment.GetEnvironmentVariable("CLP_SCROLL_TRACE") == "1";
```

`src/InputPlus/Modules/HoldDrag/Platform/HookProbe.cs:26`：

```csharp
private static readonly bool _enabled = Environment.GetEnvironmentVariable("HOLDRAG_PROBE") == "1";
```

#### 对照参考项目

`D:\Local AI\_归档\AutoHotkey-alpha\source\hook.cpp` 的诊断开关全部是**全局静态变量**，在 `WinMain` 里读一次（AHK 没有任何「每次按键读配置」的模式）：`g_KeybdHook`、`g_BlockMouseMove`、`state.ignorekey` 都是 `hook.cpp` 顶部的静态量，钩子回调里只做 `if (g_BlockMouseMove && ...)` 这种纯内存读（`hook.cpp:264`）。

#### 改进方案

```csharp
// HotkeyEngine.Triggers.cs:20-21 —— 改回静态读
private static readonly bool _snippetDebug =
    Environment.GetEnvironmentVariable("CLP_SNIPDBG") == "1";
private static bool SnippetDebugOn => _snippetDebug;
```

11 处调用点**一行都不用改**（属性名不变）。

#### 收益 / 成本 / 风险

- **收益**：每键省 1 次环境变量查询（含 1 次字符串分配 + 1 次字典锁），且**仅在用户配了别名时**。按 5 键/秒打字估算约 5 次/秒 —— CPU 收益很小，**不构成独立理由**。真正的收益是**消除注释与实现的不一致**：`Triggers.cs:14`、`Triggers.cs:19-20`、`QbarWindow.xaml.cs:3384` 三处注释都在描述一个已经不存在的行为，会让下一个人误判这里已经优化过。
- **成本**：3 行。风险接近零。
- **风险**：调试时改环境变量不再即时生效（需重启进程）。项目里另外三个开关都是这个语义，一致反而更好。

---

### 2.2 【P0】片段判定的每键热路径上有 4 处独立的无谓分配

#### 问题描述

`ObserveSnippet` 在**每个可打印键**上跑一次。它做前缀过滤、候选匹配、预装空格重算三件事，而这三件事每件都有「每次都重建本可缓存的不可变数据」的问题。叠加起来，一个用户在记事本里打一行字，就产生几十次短命分配。

#### 证据

**① 前缀列表每次 `new List`** — `src/InputPlus/Core/Settings/AppSettings.cs:270-292`：

```csharp
public IReadOnlyList<string> EffectivePrefixes
{
    get
    {
        var list = new List<string>();
        void Add(string? s)
        {
            string t = (s ?? "").Trim();
            if (t.Length == 0 || t.Length > 4) return;
            if (list.Contains(t, StringComparer.Ordinal)) return;
            list.Add(t);
        }

        foreach (string p in Prefixes ?? new List<string>()) Add(p);

        if (list.Count == 0)
            Add(FullWidth ? ToFullWidthOrSelf(Prefix ?? "") : (Prefix ?? ""));

        return list;
    }
}
```

注意 `Prefixes ?? new List<string>()` —— `Prefixes` 非空时也会走一次 `new List<string>()`？不，`??` 短路，`Prefixes` 非空时不分配。但 `new List<string>()` 本身 + 闭包 `Add`（`Add` 捕获了 `list`，会生成一个 display class + 委托对象）**每次访问都分配**。

同一文件 `:295` 的 `EffectivePrefix` 更糟 —— **调了两次**：

```csharp
public string EffectivePrefix => EffectivePrefixes.Count > 0 ? EffectivePrefixes[0] : "";
```

`.Count` 一次、`[0]` 一次 = 2 个 List + 2 个闭包 + 2 个委托。

**② 候选列表每次 `Where().ToList()`** — `src/InputPlus/Core/Input/HotkeyEngine.Triggers.cs:664-668`：

```csharp
var opt = s.Hotstring ?? new HotstringOptions();
var prefixes = opt.EffectivePrefixes;
var list = prefixes.Count == 0
    ? all
    : all.Where(x => SnippetMatcher.StartsWithAnyPrefix(x.Trigger, prefixes)).ToList();
```

`all` 是全量别名表。假设用户配了 200 条别名、2 个前缀，这行**每键**要遍历 200 条、调 200 次 `StartsWithAnyPrefix`、再分配一个 ~100 元素的 `List<Snippet>`。而 `Prefixes` 和 `all` 在两次按键之间**根本没变**（除非设置重载）。

**③ `MatchSpan` 每次 2 个 StringBuilder + 每候选 2 个 string** — `src/InputPlus/Core/Input/SnippetMatcher.cs:299-309`：

```csharp
string folded = Fold(buffer);
string lower = LowerAscii(folded);
foreach (var s in snippets) {
    if (s == null || !s.Enabled || !IsValidTrigger(s.Trigger)) continue;
    if (!AllowedIn(s, process)) continue;
    string ft = Fold(s.Trigger);
    if (ft.Length == 0) continue;
    if (!lower.EndsWith(LowerAscii(ft), StringComparison.Ordinal)) continue;
```

`Fold`（`SnippetMatcher.cs:66`）返回 `new StringBuilder(...)`，`LowerAscii`（`:179/182`）再 `new StringBuilder` + `ToString()`。所以：缓冲 2 个 SB + 2 个 string；**每个候选**再 2 个 SB + 2 个 string。`s.Trigger` 是不可变的配置数据，却被每次按键重新折叠一遍。

**④ `AllowedIn` 每候选一次 `Split`** — `src/InputPlus/Core/Input/SnippetMatcher.cs:418-428`（`Apps` 配了值时）：

```csharp
// apps.Split(new[] { ',', ';', ' ' }, ...) —— 每个候选每次按键都分配一个 char[] + N 个 substring
```

**⑤ 预装空格重算又跑一遍** — `src/InputPlus/Core/Input/HotkeyEngine.SpaceArm.cs:270-271`：

```csharp
string snapshot = _snippetBuffer.Snapshot();
var match = SnippetMatcher.MatchSpan(list, snapshot, ForegroundProcess);
```

`RefreshSnippetSpaceArming` 由 `ObserveSnippet` 的 `:737 / :902 / :908 / :938` 调用 —— 即**每个可打印字符 / 退格 / 删除 / 回读覆盖**之后都再跑一次 `Snapshot()` + `MatchSpan()`。等于 ③ 的成本在一键之内翻倍。

**⑥ 第二份前缀过滤实现** — `src/InputPlus/Core/Qbar/SnippetInlineExpand.cs:112-120`（v1.7.96 新增）重复了 ② 的逻辑：

```csharp
all.Where(x => SnippetMatcher.StartsWithAnyPrefix(x.Trigger, prefixes)).ToList();
```

#### 对照参考项目

`D:\Local AI\_归档\AutoHotkey-alpha\source\hook.cpp:2082-2097` 的做法是**钩子回调只做分类、不做执行**：

```c
// In case CallNextHookEx() is high overhead or can sometimes take a long time to return,
// call it before posting the messages.  ...
LRESULT result_to_return = CallNextHookEx(aHook, aCode, wParam, lParam);
if (aHotkeyIDToPost != HOTKEY_ID_INVALID)
{
    int input_level = InputLevelFromInfo(aExtraInfo);
    PostMessage(g_hWnd, AHK_HOOK_HOTKEY, aHotkeyIDToPost, MAKELONG(pKeyHistoryCurr->sc, input_level));
}
...
if (hs_wparam_to_post != HOTSTRING_INDEX_INVALID)
    PostMessage(g_hWnd, AHK_HOOK_HOTSTRING, hs_wparam_to_post, hs_lparam_to_post);
```

AHK 的热字符串（`Hotstring`）判定在钩子回调里**只维护一个 `g_HSBuf` 字符缓冲**（`hook.cpp:2075-2077` 的 `*g_HSBuf = '\0'; g_HSBufLength = 0;`），所有「这个缓冲匹配哪条热字符串」的判断都 `PostMessage` 到主线程做。Input-Plus 反过来：把整个匹配放在每键路径上同步做完。

Input-Plus 的 `iphook` 已经把「吞不吞这颗键」下沉到 Rust（`NativeHook.cs:30-34` 的注释：「钩子回调**绝不**进 C#，所有交互都是 C# 主动拉」），这是**比 AHK 更好的设计**；但「这颗键要不要进引擎」下沉了，「进了引擎之后要做什么」却全留在每键路径上，两边不对称。

#### 改进方案

**第一步（低成本、收益最大）—— 前缀与折叠结果缓存：**

```csharp
// AppSettings.cs —— 前缀列表按「配置对象版本」缓存
private List<string>? _prefixCache;
private List<string>? _prefixCacheSrc;   // 记住是按哪份 Prefixes 算的

public IReadOnlyList<string> EffectivePrefixes
{
    get
    {
        var src = Prefixes;
        if (ReferenceEquals(_prefixCacheSrc, src) && _prefixCache != null) return _prefixCache;
        // ……原来的构造逻辑……
        _prefixCacheSrc = src;
        _prefixCache = list;
        return list;
    }
}
```

`Prefixes` 是 `List<string>`，设置重载会换对象（`SettingsStore.Load()` 返回新 `AppSettings`），所以 `ReferenceEquals` 判据是安全的。若设置页会就地改 `Prefixes`（`Add`/`Clear`），则需要在 `NormalizePrefixes()`（`AppSettings.cs:304`）里清掉 `_prefixCache` —— 这是**必须一并做的**，否则会读到陈旧前缀。

**第二步 —— 候选表按「(设置对象, 前缀列表)」缓存：**

```csharp
// HotkeyEngine.Triggers.cs:664-668
private AppSettings? _candSettings;
private IReadOnlyList<string>? _candPrefixes;
private List<Snippet>? _candList;

var prefixes = opt.EffectivePrefixes;
if (!ReferenceEquals(_candSettings, s) || !ReferenceEquals(_candPrefixes, prefixes))
{
    _candSettings = s;
    _candPrefixes = prefixes;
    _candList = prefixes.Count == 0
        ? all
        : all.Where(x => SnippetMatcher.StartsWithAnyPrefix(x.Trigger, prefixes)).ToList();
}
var list = _candList;
```

**第三步 —— `SnippetMatcher` 的触发词折叠结果按 `Snippet` 实例缓存：**

```csharp
// SnippetMatcher.cs —— 每个 Snippet 挂一个已折叠的触发词
// （Snippet 是配置对象，加一个 internal 字段即可；或在 MatchSpan 外层用
//   ConditionalWeakTable<Snippet, string> 缓存，避免动数据模型）
```

最小改法：`MatchSpan` 里把 `Fold(s.Trigger)` / `LowerAscii(ft)` 换成 `s.FoldedTrigger` / `s.LowerTrigger`（`Snippet` 上加两个 `internal` 只读字段，在 `Normalize()`/`Trim()` 时算一次）。

**第四步 —— `AllowedIn` 的 `Apps` 拆分结果同样按 `Snippet` 缓存**（与第三步同一个字段组）。

**第五步 —— `RefreshSnippetSpaceArming` 复用 `ObserveSnippet` 刚算出的 `match`，不要重跑一遍 `MatchSpan`**（`SpaceArm.cs:270-271` 改成接收调用方传入的结果）。

#### 收益 / 成本 / 风险

- **收益**：每键从「4 处分配 + 2 遍全表匹配」降到「0 处分配 + 0~1 遍匹配」。假设 200 条别名、2 前缀：单键从 ~400 次 `StartsWithAnyPrefix` + ~800 次 StringBuilder 分配降到 0（缓存命中时）。这直接缩短钩子回调占用时间，降低 `LowLevelHooksTimeout`（300ms）被触发的概率。
- **成本**：约 60~80 行，分 5 处。**不需要改架构**，全是局部的「把不可变数据的计算结果存起来」。
- **风险**：**缓存失效**是唯一风险。必须保证 ①`Prefixes` 就地修改时清缓存；②`SettingsStore.Load()` 换对象时判据失效（`ReferenceEquals` 已覆盖）；③`Snippet` 的 `Trigger` 若被设置页就地改，`FoldedTrigger` 要跟着重算。建议在 `SelfTest` 里加一条「改 `Prefixes` 后 `EffectivePrefixes` 立刻变」的断言——现有的 `SelfTest.Settings.cs` 已经有 `CopyInto` 的测试位置（`:880`），加进去成本极低。

---

### 2.3 【P0】`NoteSnippetFocus()` 每键 4 次 P/Invoke + 2 次托管分配

#### 问题描述

`ObserveSnippet` 在每个键上调 `NoteSnippetFocus()`，目的是「换了输入框就清空片段缓冲」。这个判断本身很便宜（比较两个句柄），但为了拿到那两个句柄，它每键都要问一遍系统：前台窗口是谁、它的线程是谁、那个线程的焦点控件是谁、那个控件的类名是不是输入法。

#### 证据

调用点 `src/InputPlus/Core/Input/HotkeyEngine.Triggers.cs:679`：

```csharp
/* 换控件就把缓冲清干净：上一个输入框的尾巴不能拼到这一框的触发词前面。
 * 见 _snippetFocusHwnd 的说明 —— 这也是"第一次打不生效"的另一半原因。 */
NoteSnippetFocus();
```

方法体 `src/InputPlus/Core/Input/HotkeyEngine.Triggers.cs:1091-1125`：

```csharp
private void NoteSnippetFocus()
{
    IntPtr focus;
    IntPtr root;

    var probe = FocusProbeForTest;
    if (probe != null) (focus, root) = probe();
    else
    {
        focus = ForegroundFocusHandle();
        root = WindowService.RootOf(focus);
    }

    if (focus == IntPtr.Zero) return;
    if (IsImeWindow(focus)) return;

    if (ShouldResetSnippetFocus(_snippetFocusHwnd, _snippetFocusRoot, focus, root))
    { ... }
    _snippetFocusHwnd = focus;
    _snippetFocusRoot = root;
}
```

`ForegroundFocusHandle()` — `src/InputPlus/Core/Input/HotkeyEngine.Triggers.cs:1186-1207`：

```csharp
private static IntPtr ForegroundFocusHandle()
{
    try
    {
        IntPtr fg = GetForegroundWindow();                          // ← P/Invoke #1
        if (fg == IntPtr.Zero) return IntPtr.Zero;

        uint tid = GetWindowThreadProcessId(fg, out _);            // ← P/Invoke #2
        if (tid == 0) return fg;

        var info = new GUITHREADINFO
        {
            cbSize = System.Runtime.InteropServices.Marshal.SizeOf<GUITHREADINFO>(),  // ← 每次算一遍
        };
        if (GetGUIThreadInfo(tid, ref info) && info.hwndFocus != IntPtr.Zero) return info.hwndFocus;  // ← P/Invoke #3
        return fg;
    }
    catch { return IntPtr.Zero; }
}
```

`IsImeWindow()` — `src/InputPlus/Core/Input/HotkeyEngine.Triggers.cs:1160-1170`：

```csharp
private static bool IsImeWindow(IntPtr hwnd)
{
    if (hwnd == IntPtr.Zero) return false;
    try
    {
        var sb = new System.Text.StringBuilder(32);        // ← 每次 new
        if (GetClassName(hwnd, sb, sb.Capacity) <= 0) return false;   // ← P/Invoke #4
        return IsImeWindowClass(sb.ToString());            // ← 每次 ToString() 分配 string
    }
    catch { return false; }
}
```

合计每键：**4 次 P/Invoke + 1 次 `Marshal.SizeOf<GUITHREADINFO>()` + 1 个 StringBuilder(32)（含 char[32]）+ 1 个 string**。而这一切的产出只是「句柄有没有变」——99.9% 的按键里句柄都没变。

#### 对照参考项目

`D:\Local AI\_归档\AutoHotkey-alpha\source\hook.cpp:242-264` 的 `LowLevelMouseProc` 对高频事件的处理是**能早退就早退**：

```c
LRESULT CALLBACK LowLevelMouseProc(int aCode, WPARAM wParam, LPARAM lParam)
{
    if (aCode != HC_ACTION)
        return CallNextHookEx(g_MouseHook, aCode, wParam, lParam);

    MSLLHOOKSTRUCT &event = *(PMSLLHOOKSTRUCT)lParam;  // 指针解引用，零拷贝
    ...
    if (wParam == WM_MOUSEMOVE) // Only after updating for physical input, above, is this checked.
        return (g_BlockMouseMove && !(event.flags & LLMHF_INJECTED)) ? 1 : CallNextHookEx(g_MouseHook, aCode, wParam, lParam);
```

AHK 在 `WM_MOUSEMOVE` 上**连结构体都不读**就返回了（除了更新两个 tick 计数）。

`D:\Local AI\_归档\AltSnap-main\hooks.c:5476-5478` 同样是「先按最便宜的判据早退」：

```c
if (wParam == WM_MOUSEMOVE) {
    if (SamePt(pt, state.prevpt)) return CallNextHookEx(NULL, nCode, wParam, lParam);
    // Store prevpt so we can check if the hook goes stale
```

Input-Plus 已经有 `ForegroundWatcher`（`Core/Windows/ForegroundWatcher.cs`）在监听 `EVENT_SYSTEM_FOREGROUND`——**焦点变化本该是事件驱动的**，但 `NoteSnippetFocus` 又在每键路径上做了一次轮询式查询。

#### 改进方案

**方案 A（推荐，最小改动）—— 用「按键间隔 + 前台窗口句柄」双重门控：**

```csharp
// HotkeyEngine.Triggers.cs:1091
private void NoteSnippetFocus()
{
    // 两次按键间隔 < 500ms 时，前台窗口几乎不可能换；
    // 换输入框的场景（点击另一个框、Tab 切框）之后的第一键才需要真查。
    long now = Environment.TickCount64;
    if (now - _lastFocusProbeMs < 500) return;
    _lastFocusProbeMs = now;
    // ……原有逻辑……
}
```

风险：`Tab` 键切输入框会立刻在下一次按键时暴露 —— 但 `Tab` 本身**就是**一次按键，会刷新 `_lastFocusProbeMs`；真正漏掉的是「按 Tab 之后 500ms 内不按键就点了另一个框再打字」——这时 `_lastFocusProbeMs` 已经过了 500ms（因为点击到打字通常 >500ms），仍会正常探测。这个门控是安全的。

**方案 B（更彻底）—— 事件驱动：**

`ForegroundWatcher` 已经在跑（`Core/Windows/ForegroundWatcher.cs`，v1.7.96 还专门去掉了 `WINEVENT_SKIPOWNPROCESS` 以便感知自家窗口）。给它加一个 `EVENT_OBJECT_FOCUS` 订阅，在回调里把「焦点句柄变了」写进一个 `volatile IntPtr _pendingFocusHwnd`；`NoteSnippetFocus` 只需要读这个字段，**零 P/Invoke**。

方案 B 更干净但要碰 `ForegroundWatcher`，成本高于 A。建议先上 A，B 列入后续。

**顺手修（与方案无关）—— `Marshal.SizeOf` 与 `StringBuilder` 复用：**

```csharp
private static readonly int GuiThreadInfoSize = Marshal.SizeOf<GUITHREADINFO>();
// …… cbSize = GuiThreadInfoSize

[ThreadStatic] private static StringBuilder? _classBuf;
private static bool IsImeWindow(IntPtr hwnd)
{
    var sb = _classBuf ??= new System.Text.StringBuilder(32);
    sb.Clear();
    ...
}
```

#### 收益 / 成本 / 风险

- **收益**：方案 A 让每键 P/Invoke 从 4 次降到「平均 <1 次」。方案 B 降到 0 次。这条路径在 `iphook` 已经把吞键决策下沉的前提下，是 C# 侧剩下的最大固定开销。
- **成本**：A = 5 行；B = 约 40 行（`ForegroundWatcher` 加一个事件 + 一个 volatile 字段 + 订阅点）。
- **风险**：A 的门控窗口若选错会漏掉「换输入框」判定 → 片段缓冲不重置 → **别名在错误的位置展开**（这正是 v1.7.88~96 期间用户报的那类问题）。建议 ①窗口取 500ms 并在注释里写明为什么；②在 `SelfTest` 里加一条「模拟 Tab 切框后立刻打字，缓冲必须重置」的断言；③上线前用 `CLP_SNIPDBG=1` 跑一遍现成的别名场景对比日志。

---

### 2.4 【P0】`ipglass` 是唯一用 `panic = "abort"` 且零 `catch_unwind` 的 Rust 库

#### 问题描述

三个原生库的 FFI 边界采取了**两种互相矛盾的 panic 策略**。`iphook` 和 `ipidx` 明确选择「unwind + 每个导出函数 `catch_unwind`」，并在 `Cargo.toml` 里写了理由；`ipglass` 恰好相反，用 `panic = "abort"` 且一个 `catch_unwind` 都没有。

后果是：玻璃层里任何一次 panic（数组越界、`unwrap` on `None`、算术溢出）都会直接 `abort()`，**整个 WPF 进程当场消失**——没有 WER 崩溃对话框、没有 `AppDomain.UnhandledException`、没有日志、没有 `CoreLog.Swallow` 兜底。而 `GlassLoop` 里那段长篇注释恰恰是在论证「一帧玻璃画不出来，代价应该是一帧不好看；不该是整个程序陪葬」——它保护的是托管异常，**挡不住原生 abort**。

#### 证据

`src/iphook/Cargo.toml`（尾部）：

```toml
[profile.release]
opt-level = 3
lto = true
codegen-units = 1
strip = "symbols"
# 刻意不写 panic = "abort"：panic 穿过 FFI 边界会把 WPF 进程带走。
# 每个导出函数都 catch_unwind。
```

`src/ipidx/Cargo.toml`（尾部）：

```toml
# 不写 panic = "abort"：panic 穿过 FFI 边界会带崩 WPF 进程。
# 每个导出函数体都 catch_unwind，默认 unwind 才是这里要的行为。
```

`src/ipglass/Cargo.toml`（尾部）——**唯一一个反着来的**：

```toml
[profile.release]
opt-level = 2
lto = false
panic = "abort"
```

`catch_unwind` 统计（`grep -c catch_unwind`）：

| 库 | `catch_unwind` | `#[no_mangle]` 导出数 |
|---|---|---|
| `src/iphook/src/lib.rs` | **6** | 35 |
| `src/ipidx/src/lib.rs` | **6** | 24 |
| `src/ipglass/src/lib.rs` | **0** | 12 |

`src/ipidx/src/lib.rs:306-315` 的边界保护实现（可作为 ipglass 的模板）：

```rust
fn guard_buf<F: FnOnce() -> String>(what: &str, f: F) -> IpIdxBuf {
    match catch_unwind(AssertUnwindSafe(f)) {
        Ok(s) => IpIdxBuf::from_str(&s),
        Err(payload) => {
            let msg = panic_text(payload);
            set_last_error(format!("{what} 内部 panic：{msg}"));
            IpIdxBuf::from_str(&format!("{{\"ok\":false,\"error\":\"{}\"}}", escape_json(&msg)))
        }
    }
}
```

ipglass 现有的 panic 能力点（`grep -n "\.unwrap()\|\.expect(\|panic!\|unreachable!"`）：

| 行 | 代码 | 当前是否被保护 |
|---|---|---|
| `src/ipglass/src/lib.rs:908` | `let dupl = self.dupl.clone().unwrap();` | ✅ 被 `:904-906` 的 `ensure_duplication()` 挡住 |
| `src/ipglass/src/lib.rs:915` | `let code = hr.err().unwrap().code().0 as u32;` | ✅ 被 `:914` 的 `hr.is_err()` 挡住 |
| `src/ipglass/src/lib.rs:1434` | `dev: dev.unwrap(),` | ✅ 被 `:1419-1424` 的 `if ... dev.is_none() ... return` 挡住 |
| `src/ipglass/src/lib.rs:1435` | `ctx: ctx.unwrap(),` | ✅ 同上 |
| `src/ipglass/src/lib.rs:1469` | `Mutex::new(std::ffi::CString::new("").unwrap())` | ✅ 空串不会失败 |

**当前 5 处 `unwrap` 全部有前置守卫**，所以这是**风险而非已发缺陷**——但风险在于：`panic = "abort"` 让「以后任何一次新增的 `unwrap`/越界/溢出」的后果从「一帧玻璃不画」变成「整个输入法消失」，而且没有崩溃报告可查（`strip = "symbols"` 也让栈回溯只剩地址）。

更直接的问题在托管侧：`src/InputPlus/UI/Windows/QbarWindow.xaml.cs:1649-1657`：

```csharp
/* ★★ 这个 try/catch 是**硬要求**，不要为了"干净"把它删掉。
 *
 * 本方法跑在一条裸 Thread 上（IsBackground，没有 SynchronizationContext，
 * 也没有任何 Dispatcher 兜底）。异常一旦逃出这个循环，就是进程级的
 * AppDomain.UnhandledException → 进程直接被 CLR 结束：
 * 事件日志里就是 1026 + Application Error 0xe0434352 + WER CLR20r3。
 * 用户完全看不到错误框，只看到"软件啪一下没了，然后又冒出来"。
 *
 * 一帧玻璃画不出来，代价应该是一帧不好看；不该是整个程序陪葬。 */
try
{
```

这段注释描述的防护**对原生 abort 完全无效**。开发者读到这里会以为「玻璃层崩了有兜底」，实际上没有。

#### 对照参考项目

`D:\Local AI\_归档\liquidDX11-main` 是**同进程单 exe**（`backends/imgui_impl_dx11.cpp` + `imgui.cpp`），根本没有 FFI 边界，所以它的 D3D 失败只会走到 `ImGui_ImplDX11_InvalidateDeviceObjects()` 这类降级路径。Input-Plus 把玻璃拆成 Rust cdylib 之后，**额外引入了「原生 panic → 进程死亡」这条 liquidDX11 不存在的失败模式**，却没有把 iphook/ipidx 已经验证过的防护搬过来。

#### 改进方案

**方案 A（推荐，与另两个库对齐）：**

```toml
# src/ipglass/Cargo.toml
[profile.release]
opt-level = 3        # ← 顺带从 2 提到 3（见下）
lto = true           # ← 顺带从 false 提到 true
codegen-units = 1
# 刻意不写 panic = "abort"：panic 穿过 FFI 边界会把 WPF 进程带走。
# 与 iphook / ipidx 同一套做法。
```

并给 12 个导出函数套上 `guard`：

```rust
// src/ipglass/src/lib.rs
use std::panic::{catch_unwind, AssertUnwindSafe};

fn guard<T>(what: &str, fallback: T, f: impl FnOnce() -> T) -> T {
    match catch_unwind(AssertUnwindSafe(f)) {
        Ok(v) => v,
        Err(p) => {
            let msg = panic_text(p);
            set_last_error(format!("{what} 内部 panic：{msg}"));
            fallback
        }
    }
}

#[no_mangle]
pub extern "C" fn ipglass_render(g: *mut Glass) -> i32 {
    guard("ipglass_render", -1, || { /* 原有实现 */ })
}
```

`ipglass_set_rect` / `ipglass_set_visible` / `ipglass_set_params` / `ipglass_set_material` / `ipglass_destroy` / `ipglass_attach_qbar` 返回 `()`，fallback 用 `()`。`ipglass_last_error` 返回 `*const u8`，fallback 用 `std::ptr::null()`（托管侧 `LiquidGlass.cs:254` 已经处理 `p == IntPtr.Zero`）。

**顺带**：把 `opt-level` 从 2 提到 3、`lto` 从 `false` 提到 `true`。渲染循环每 16~33ms 跑一次（`QbarWindow.xaml.cs:1746` `Thread.Sleep(33)` / `:1668` `Thread.Sleep(25)`），CPU 侧主要是 `ComposeParams` 的矩阵/参数计算（`ipglass/src/lib.rs:246-322` 那一片 `[0]` 索引），`opt-level=2` + 无 LTO 意味着跨 crate（`windows` crate）的调用无法内联。这是**免费的**收益，只是构建时间变长。

**方案 B（如果坚持 `panic = "abort"`）：** 那就必须把 `GlassLoop` 的注释改掉，明确写出「原生层 panic 会 abort 进程，本 try/catch 只挡托管异常」，并在每个导出函数上加 `debug_assert` 级别的静态检查。但这只是把风险写进文档，不如方案 A。

#### 收益 / 成本 / 风险

- **收益**：消除一整类「软件啪一下没了、没有任何崩溃报告」的失败模式。iphook/ipidx 已经证明这套防护有效。
- **成本**：`Cargo.toml` 改 4 行 + 12 个导出函数各包一层（可用宏或 `guard` 泛型函数统一）。约 40 行 Rust。重新构建 ipglass 需要几分钟。
- **风险**：①`panic = "unwind"` 会让二进制略大（unwind 表），对 1803 行的 `lib.rs` 影响可忽略；②`catch_unwind` 只能捕获 unwind panic，`abort` 类（`std::process::abort`、栈溢出、`panic = "abort"` 的依赖）仍然致命——这一点要在注释里写清楚，别给出「现在绝对安全」的错觉；③`opt-level=3 + lto=true` 会改变浮点行为吗？不会（Rust 不做 fast-math），但**建议对比一次玻璃截图**确认渲染结果一致。

---

### 2.5 【P1】HookHost 进程常驻三条唤醒（50Hz + 10Hz + 20Hz）

#### 问题描述

`--hookhost` 模式是一个独立的 .NET 进程。它没有 WPF 消息循环，所以主程序里靠 `DispatcherTimer` 跑的活必须换成 `System.Threading.Timer` / `Thread.Sleep` 循环。问题是这些循环**没有任何一条会在空闲时降频**，三条加起来让一个「什么都不做的钩子宿主」持续每秒唤醒 80 次。

#### 证据

**① 50Hz —— 长按判定计时器** `src/InputPlus/Core/HookHost.cs:304-307`：

```csharp
holdTimer = new Timer(_ => { try { engine.TickHold(); } catch { } }, null, 20, 20);
```

`TickHold()` 的实现 `src/InputPlus/Core/Input/HotkeyEngine.cs:790-794`：

```csharp
public void TickHold()
{
    CheckHoldThreshold();
    FlushPendingSnippet();
}
```

主程序里这条计时器是**自适应**的（`HotkeyEngine.cs:273/292`：`HoldTickActiveMs = 20` / `HoldTickIdleMs = 250`，`RelaxHoldTickIfIdle()` 在 `CheckHoldThreshold` 尾部把周期退回 250ms）。宿主进程里是**固定 20ms**——等于主程序那套自适应在宿主模式下完全失效。

好消息：`CheckHoldThreshold` 空闲时很便宜（`HotkeyEngine.cs:862-869` 的 `CheckSnippetSpaceWatchdog()` 未 armed 时立刻 return，`SpaceArm.cs:296-301`）。所以这 50Hz 的**单次成本**很低，但**唤醒本身**（内核定时器 + 线程上下文切换）省不掉。

**② 10Hz —— 主循环** `src/InputPlus/Core/HookHost.cs:327-386`：

```csharp
while (true) { Thread.Sleep(100); ... }
```

每轮做的事：
- `SafeStamp()`（`:397-405`）—— **2 次文件 syscall**（写/读一个心跳戳）
- `Process.GetProcessById(parentPid).HasExited`（`:382`）—— **打开进程句柄 + 查询**

`Process.GetProcessById` 不是廉价调用：它要 `OpenProcess` + 读 PEB 之外的信息，.NET 内部还会走 `ProcessManager` 缓存但仍需一次系统句柄操作。10Hz × 每秒 10 次 = 稳定的内核开销。

**③ 20Hz —— 出队轮询** `src/InputPlus/Core/HookHost.cs:143`：

```csharp
outQueue.TryTake(out string? shown, 50)
```

`BlockingCollection.TryTake` 带 50ms 超时 = 每 50ms 醒一次。

**④ 重连循环** `src/InputPlus/Core/HookHost.cs:258`：

```csharp
catch { Thread.Sleep(500); }
```

只在管道断开时走，不算常驻成本。

#### 对照参考项目

`D:\Local AI\_归档\AutoHotkey-alpha\source\hook.cpp` 的钩子线程是**纯消息驱动**的：它 `SetWindowsHookEx` 之后进 `GetMessageW` 循环（`hook.cpp` 的 `HookThread`），没有键鼠事件时**内核直接把线程挂起**，零唤醒。Input-Plus 的宿主进程因为要跨进程通信（命名管道）+ 要跑定时逻辑，做不到纯消息驱动，但 50Hz/10Hz/20Hz 三条同时跑明显超出了需要。

`D:\Local AI\_归档\SmoothScroll` 的做法是**有动画才提精度**：`timeBeginPeriod(1)`（`SmoothScroll.pseudo.c:73970`）只在滚动动画期间抬高定时器精度，动画结束就恢复。Input-Plus 的 `ScrollClock`（`src/InputPlus/Core/Scroll/ScrollPulse.cs:149-167`）已经把这个模式做对了——`RaiseResolution`/`DropResolution` 有 `_raised` 门控，`StopTimerLocked()` 里会 `DropResolution()`。**同样的模式应该套到 HookHost 的三条唤醒上。**

#### 改进方案

**① 50Hz → 自适应：**

```csharp
// HookHost.cs:304
holdTimer = new Timer(_ => {
    try {
        engine.TickHold();
        // 与主程序同一套自适应：活跃 20ms / 空闲 250ms
        int next = engine.HoldTickActive ? 20 : 250;
        holdTimer.Change(next, next);
    } catch { }
}, null, 250, 250);
```

需要 `HotkeyEngine` 暴露一个 `internal bool HoldTickActive`（`RelaxHoldTickIfIdle()` / `RequestFastHoldTick()` 已经在维护这个状态，只是没公开）。

**② 10Hz → 5s + 事件驱动退出：**

```csharp
// 主循环：心跳与父进程探活降到 2s 一次（父进程崩溃不需要 100ms 内发现）
while (true) { Thread.Sleep(2000); ... }
```

更彻底的做法是让**父进程主动通知**（它已经在用命名管道；父进程退出时管道断开，宿主从 `actQueue`/`outQueue` 的 `CompleteAdding()` 或管道 EOF 收到信号即刻退出），把 `Process.GetProcessById` 整个删掉。管道 EOF 判据比轮询更准（父进程被强杀时管道也会断）。若保守起见保留轮询，2s 一次足够。

`SafeStamp()` 的两次 syscall 同理降到 2s 或 5s（心跳戳的用途是「宿主还活着」，秒级精度足够）。

**③ 20Hz → 纯阻塞：**

```csharp
// HookHost.cs:143 —— 去掉超时，用 BlockingCollection 的阻塞 Take
foreach (var shown in outQueue.GetConsumingEnumerable()) { ... }
```

`GetConsumingEnumerable()` 在集合为空时**真正阻塞**（零唤醒），比 `TryTake(out, 50)` 的 20Hz 轮询严格更优。唯一的顾虑是失去「每 50ms 顺便检查一次退出标志」的能力——那部分挪到 ① 的计时器里即可。

#### 收益 / 成本 / 风险

- **收益**：宿主进程空闲态唤醒从 ~80 次/秒降到 ~2 次/秒（②③ 消除，① 降到 4 次/秒）。按 `MEMORY-ARCH-REVIEW-2026-12-03.md` 已实测的「hook host +77MB working set」来看，宿主本身不轻；把它的 CPU 唤醒降一个数量级，对「后台常驻输入法」这个品类是直接可感知的（任务管理器的「CPU 0.x%」会真的变成 0.0%）。
- **成本**：约 30 行。①②③ 互相独立，可以单独上。
- **风险**：① 依赖 `HoldTickActive` 状态正确——若该状态在某些路径下不更新，长按进层会退回 250ms 周期（表现为「按住触发键进层慢了 0.25s」）。建议先在主程序里验证 `RelaxHoldTickIfIdle` 的覆盖面，再改宿主。③ 改 `GetConsumingEnumerable` 需要确认 `outQueue.CompleteAdding()` 在所有退出路径上都被调用，否则宿主线程会挂住——这是**必须一并检查**的（`HookHost.cs:102-119` 建了两个队列，要看清谁负责 `CompleteAdding`）。

---

### 2.6 【P1】玻璃渲染线程 `while(true)` 永不退出，收起后仍 40Hz 空转

#### 问题描述

`GlassLoop` 是一条裸 `Thread`，第一次显示 Qbar 时创建，之后**永远不会结束**。Qbar 收起后 `_glassRunning = false`，循环进入「消费隐藏意图 + `Thread.Sleep(25)`」分支——即每秒 40 次唤醒，持续到进程退出。对一个「开机自启的输入法」来说，这意味着用户**从来没用过 Qbar 玻璃**（或只用了 3 秒）之后，这条线程仍然每秒醒 40 次直到关机。

#### 证据

`src/InputPlus/UI/Windows/QbarWindow.xaml.cs:1623-1638`（线程创建，幂等，**无退出路径**）：

```csharp
private void StartGlassLoop()
{
    _glassRunning = true;
    if (_glassThread != null) return;          // ← 第二次起就只是置 flag
    _glassThread = new System.Threading.Thread(GlassLoop)
    {
        IsBackground = true,
        Name = "ipglass-render",
        Priority = System.Threading.ThreadPriority.Normal,
    };
    _glassThread.Start();
}
```

`src/InputPlus/UI/Windows/QbarWindow.xaml.cs:1647-1672`（循环体）：

```csharp
private void GlassLoop()
{
    while (true)                                  // ← 无 break / 无退出条件
    {
        try
        {
            if (!_glassRunning)
            {
                ApplyGlassVisibility();
                System.Threading.Thread.Sleep(25);   // ← 收起后 40Hz
                continue;
            }
            if (_glass == IntPtr.Zero) { System.Threading.Thread.Sleep(25); continue; }
            ...
```

`src/InputPlus/UI/Windows/QbarWindow.xaml.cs:1965-1966`（收起只置 flag，线程继续跑）：

```csharp
private void HideGlass()
{
    _glassRunning = false;
    _glassWantVisible = false;
}
```

整个文件里 `_glassThread` 没有任何 `Join` / 置 `null` / `Interrupt`（`grep -n "_glassThread"` 只有声明、`Start`、`!= null` 三处）。

`ApplyGlassVisibility()`（`:1927-1937`）在「意图已落地」时会立刻 return，所以单次成本极低——但 40Hz 的**唤醒**省不掉。

#### 对照参考项目

`D:\Local AI\_归档\liquidDX11-main` 的主循环是 ImGui 的标准 `while (!done) { PollEvent(); Render(); }`——窗口销毁时 `done` 置真，循环退出、线程结束。Input-Plus 把「窗口显示/隐藏」映射成了「循环分支」而不是「循环终止条件」，这是 Qbar 复用同一个 `Window` 实例（隐藏而非销毁）带来的连带后果。

同项目内已有正确的对照：`GestureService.StartPoll()`（`src/InputPlus/UI/GestureService.cs:2525-2531`）的 8ms 轮询是**按需启停**的——手势开始时 `Start()`（`:1299, 1631`），`ResetActive`/`Finish`/`Dispose` 时 `Stop()`（`:2438, 2887, 2939, 629`）。玻璃循环完全可以照抄这个模式。

#### 改进方案

**方案 A（推荐）—— 引入退出条件 + 延迟回收：**

```csharp
// QbarWindow.xaml.cs
private volatile bool _glassThreadExit;

private void GlassLoop()
{
    while (!_glassThreadExit)          // ← 唯一的改动点
    {
        try { /* 原有逻辑 */ }
        catch (Exception ex) { /* 原有 */ }
    }
    // 线程自然结束
}

// 收起后不再需要这条线程时调用（见下）
private void RetireGlassLoop()
{
    _glassThreadExit = true;
    _glassThread = null;   // 允许下次 StartGlassLoop 重新拉起
}
```

配套：`HideGlass()` 之后挂一个 `IdleReclaimer`（`src/InputPlus/Core/Memory/IdleReclaimer.cs`，项目里已经有这个组件，`MinimumDelay = 1s`）在 N 秒（建议 30s）无 Qbar 活动时调 `RetireGlassLoop()`；`StartGlassLoop()` 里 `if (_glassThread != null) return;` 的幂等判断要改成同时检查线程是否已退出（`_glassThread is { IsAlive: true }`——`SettingsStore.EnsureWriter()` 在 `SettingsStore.cs:490` 已经踩过「非空句柄 + 已死线程」的坑并写了解法，照抄即可）。

**方案 B（最小改动）—— 只降频不退出：**

```csharp
if (!_glassRunning)
{
    ApplyGlassVisibility();
    // 收起后降到 1Hz：隐藏意图最多晚 1s 落地，而 HideGlass 的语义本来就是"下次唤起前看不见"
    System.Threading.Thread.Sleep(1000);
    continue;
}
```

`ApplyGlassVisibility` 的语义是「把 `_glassWantVisible` 落地到原生层」。收起时立刻落地（`:1965` 之后第一拍就做），所以 1s 延迟只影响「收起后原生层仍可见」的时间——但 `HideGlass` 是由 `Hide()` 调用的，WPF 窗口本身已经隐藏了，玻璃层即使晚 1s 隐藏也不可见。**方案 B 只有一行改动，风险极低。**

建议先上 B（1 行），把 A 列入后续（与内存回收一起做）。

#### 收益 / 成本 / 风险

- **收益**：B 把 40Hz 降到 1Hz；A 降到 0Hz。对「装了但很少用 Qbar」的用户，A 是唯一能真正归零的方案。
- **成本**：B = 1 行；A = 约 25 行 + 与 `IdleReclaimer` 的接线。
- **风险**：A 的 `RetireGlassLoop` 若在 `lock (_glassLock)` 期间被调用会死锁（`StopGlass()` 就在锁内做 `Destroy`）——必须保证 retire 只置 flag、锁留给渲染线程自己在下一拍检查。方案 B 无此风险。

---

### 2.7 【P1】`QbarCommandStore.Effective()` 每次查询重建整张命令表，单次输入至少 3 遍

#### 问题描述

Qbar 的命令表（`cmd` / `psh` / `ol` / `hosts` …）是「9 个内建命令 + 用户自定义命令」的合并结果。这个合并结果在一次查询里被算了至少 3 遍，每遍都要 `new` 9 个 `QbarCommand`、2 个 `Dictionary`、3 个 `List`，并且**克隆每一个命令对象**。而这个合并结果在两次按键之间根本不变。

#### 证据

`src/InputPlus/Core/Qbar/Search/QbarCommandStore.cs:41`（`Builtins()` 每次 new）：

```csharp
public static List<QbarCommand> Builtins()
{
    return new List<QbarCommand>
    {
        new QbarCommand { Id = BuiltinCmdId, Keyword = "cmd", ... },
        // ……共 9 个 new QbarCommand……
    };
}
```

`src/InputPlus/Core/Qbar/Search/QbarCommandStore.cs:135-143`（`Default(id)` 又调一次 `Builtins()`）：

```csharp
public static QbarCommand? Default(string? id)
{
    if (!IsBuiltin(id)) return null;
    foreach (QbarCommand builtin in Builtins())     // ← 又 new 9 个
    {
        if (string.Equals(builtin.Id, id, StringComparison.OrdinalIgnoreCase)) return builtin;
    }
    return null;
}
```

`src/InputPlus/Core/Qbar/Search/QbarCommandStore.cs:164-176`（`Effective` 调 `Builtins()` + **每条用户命令调一次 `Default()`**）：

```csharp
public static List<QbarCommand> Effective(IEnumerable<QbarCommand>? user)
{
    List<QbarCommand> builtins = Builtins();                  // 9 个 new
    var replaced = new Dictionary<string, QbarCommand>(StringComparer.OrdinalIgnoreCase);
    var extra = new List<QbarCommand>();

    if (user != null)
    {
        foreach (QbarCommand command in user)
        {
            if (command == null) continue;
            if ((command.Keyword ?? "").Trim().Length == 0) continue;
            if (IsBuiltin(command.Id) && Default(command.Id) != null)   // ← 每条用户命令再 new 9 个
                replaced[command.Id!] = command;
            else extra.Add(command);
        }
    }
    ...
```

调用点（`grep -rn "QbarCommandStore.Effective"`，排除 SelfTest）：

| 位置 | 频率 |
|---|---|
| `src/InputPlus/UI/Windows/QbarWindow.xaml.cs:3709` | **每次 `RunQuery`**（`TryResolveDictionary`，45ms 防抖） |
| `src/InputPlus/Core/Qbar/QbarService.cs:508` | **每次 `QueryInternal`** |
| `src/InputPlus/Core/Qbar/QbarService.cs:194` | `ResolveChip` |
| `src/InputPlus/Core/Qbar/QbarService.cs:419` | chip 模式下的 `QueryInternal` |
| `src/InputPlus/Core/Actions/ActionContext.Selection.cs:376` | 选区动作 |
| `src/InputPlus/UI/Windows/QbarWindow.xaml.cs:4068` | 命令执行 |

`RunQuery`（`src/InputPlus/UI/Windows/QbarWindow.xaml.cs:3636-3652`）的调用链：

```csharp
private void RunQuery()
{
    _queryTimer.Stop();
    string text = EffectiveInput(Input.Text);
    int limit = Math.Max(6, _host.Settings.Qbar.ListCount + 2);
    if (!TryStartDictionary(text))                     // ← Effective() 第 1 次（:3709）
    {
        ...
        List<QbarResult> results = _host.Qbar.QueryPrepared(text, _chip, limit, null, skipFiles: true);  // ← 第 2 次（QbarService.cs:508）
        ApplyResults(results, keep);
        UpdateDebugPanel(null);
        StartFileQuery(text, limit, keep);             // ← 后台线程里再跑一次 QueryPrepared → 第 3 次
    }
}
```

`StartFileQuery`（`:3770-3803`）在 `Task.Run` 里调 `QueryPrepared` → `QueryInternal` → `Effective()`。所以一次输入 = **3 次全表重建**，每次 `new` 9 个内建命令 + 每条用户命令再 `new` 9 个。

假设用户自定义了 20 条命令：`Effective()` 一次 = `1 + 20` 次 `Builtins()` = 189 个 `QbarCommand` 对象 + 21 个 `List` + 2 个 `Dictionary` + 20 次 `Clone()`。一次输入 ×3 = **567 个 QbarCommand 对象**。

#### 对照参考项目

`D:\Local AI\_归档\tantivy-main` 侧的 `ipidx` 已经把「查询期不该重建的东西」处理得很干净：`src/ipidx/src/lib.rs:1091-1130` 打开索引时一次性建好 `IndexWriter` + `IndexReader`（`ReloadPolicy::Manual`），`run_search`（`:1551`）只 `ENGINE.lock()` 拿现成的 reader。**同一个项目里，Rust 侧的索引句柄是复用的，C# 侧的命令表却是每次重建的。**

`D:\Local AI\_归档\AutoHotkey-alpha\source\hook.cpp` 的热键表 `Hotkey` 是启动时构建一次的全局数组，钩子回调里只做二分/线性查找。

#### 改进方案

**最小改动 —— 按「用户命令列表引用」缓存：**

```csharp
// QbarCommandStore.cs
private static IEnumerable<QbarCommand>? _effUserSrc;
private static List<QbarCommand>? _effCache;

public static List<QbarCommand> Effective(IEnumerable<QbarCommand>? user)
{
    if (ReferenceEquals(_effUserSrc, user) && _effCache != null) return _effCache;
    // ……原有实现……
    _effUserSrc = user;
    _effCache = list;
    return list;
}
```

**必须注意的两点**：
1. `QbarService.cs:508` 传的是 `settings.Qbar.Commands`（`List<QbarCommand>` 的引用）。`SettingsStore.Load()` 换对象时引用变，缓存自动失效——安全。
2. **设置页会就地改这个列表**（`QbarSettingsView.xaml.cs:3257, 3523, 3567` 都在读 `Effective`）。如果设置页是 `commands.Add(...)` / `commands[i] = ...` 这种就地修改，`ReferenceEquals` 判据会失效。**必须**在设置页改命令的地方显式调一个 `QbarCommandStore.Invalidate()`。这一点是本方案唯一的真实风险，实现时要在 `QbarSettingsView.xaml.cs` 里找出所有写命令表的入口（`grep -n "Qbar.Commands" src/InputPlus/UI/Views/QbarSettingsView.xaml.cs`）逐个加 invalidate。

**顺带 —— `Builtins()` 本身应该是静态只读：**

```csharp
private static readonly List<QbarCommand> _builtins = new() { /* 9 条 */ };
public static List<QbarCommand> Builtins() => new List<QbarCommand>(_builtins);  // 仍返回副本防外部改
private static QbarCommand? Default(string? id) { foreach (var b in _builtins) ... }  // 内部不再 new
```

这一步把 `Effective()` 的内建部分从「每次 9~189 个对象」降到「1 个 List + 9 次 Clone」。即使不做外层缓存，这一步也值得做。

#### 收益 / 成本 / 风险

- **收益**：单次输入从 ~567 个命令对象降到 ~27 个（只保留 Clone）。在 Qbar 这种「每 45ms 可能触发一次」的交互路径上，这是直接的 GC 压力削减。
- **成本**：外层缓存 ~10 行 + 设置页 invalidate 接线（需要人工找出所有写入口，估计 5~10 处）；`Builtins()` 静态化 ~5 行。
- **风险**：**缓存失效漏一处 = 用户改了命令但 Qbar 不认**。这类 bug 很难在自检里被发现（自检用的是 `QbarSearchCli.cs:512` 那条独立路径）。建议：①实现时把 invalidate 做成 `AppSettings` 的属性 setter（`Qbar.Commands` 的 setter 里调），这样所有写入路径自动覆盖；②上线前手动验一遍「设置页改 `ol` 的参数 → Qbar 里立刻生效」。

---

### 2.8 【P1】Core ↔ Modules 命名空间级双向引用，且 Core 的鼠标钩子热路径直接读 Modules

#### 问题描述

`Modules/HoldDrag` 是从 AltSnap 移植进来的模块，自带一套并行基础设施。移植时为了让它能独立工作，保留了 `Log` / `Loc` / `AppPaths` 三个自有组件。之后主程序为了「让按住拖拽和主程序协同」，在 `Core/HoldDrag/` 下加了一层适配——但这层适配是**双向**的：`Core` 引用 `Modules`（调它的 `HookEngine` / `AltDragSink` / `AppConfig` / `Log`），`Modules` 又反过来引用 `Core`（读 `OwnWindowRegistry`）。

> **措辞修订（2026-12-04，QA 复核后）**：初稿写的是「真实的编译期循环依赖」。**这个说法不准确** —— `Core` 与 `Modules` 同属 `InputPlus` 一个程序集（`src/InputPlus/InputPlus.csproj`），C# 编译器允许同一程序集内的命名空间互相引用，**不存在编译期循环依赖，不会导致构建失败**。准确的说法是**命名空间级双向引用**：它不影响构建，但会让「Modules 可以独立编译 / 独立测试」这个原本的模块化目标无法达成 —— 一旦有人真的把 `Modules/HoldDrag` 拆成独立项目，就会立刻撞上 `AltDragSink.cs:956` 这处反向引用。本条的严重性因此低于初稿表述，但仍然是真实的结构债。

更值得注意的是：`Core/Input/KeyboardHook.cs` 的**鼠标钩子回调**里直接读 `Modules.HoldDrag.HookProbe` —— 这是把一个可选的诊断模块挂在了整机最高频的路径上。

#### 证据

**Core → Modules** `src/InputPlus/Core/HoldDrag/HoldDragService.cs:23-28`：

```csharp
private Modules.HoldDrag.HookEngine? _hooks;
private Modules.HoldDrag.AltDragSink? _sink;
private Modules.HoldDrag.HookWatchdog? _watchdog;
private Modules.HoldDrag.AppConfig _config = new Modules.HoldDrag.AppConfig();
```

同文件 `:44-45`、`:77`、`:84`、`:93`、`:133`、`:156`、`:170`、`:183` 都是 `Modules.HoldDrag.*`（`Log.Init`、`Log.Verbose`、`Log.Path`、`AppConfig.Parse`、`AltDragSink.DeviceResolver`）。

**Modules → Core** `src/InputPlus/Modules/HoldDrag/Core/AltDragSink.cs:956`：

```csharp
private static bool IsDraggableOwnWindow(nint hwnd)
{
    if (hwnd == IntPtr.Zero) return false;
    if (InputPlus.Core.HoldDrag.OwnWindowRegistry.IsAllowed(hwnd)) return true;
    return DraggableOwnWindow(registered: false,
        style: Native.GetWindowLong(hwnd, Native.GWL_STYLE),
        exStyle: Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE));
}
```

这是 `Modules` 里**唯一**一处引用 `InputPlus.Core`（`grep -rn "InputPlus\.Core" src/InputPlus/Modules` 只返回这一处 + 它的文档注释 `:968`）。

**Core 热路径 → Modules** `src/InputPlus/Core/Input/KeyboardHook.cs:1161-1164`：

```csharp
// 探针：确认钩子宿主到底有没有收到这次鼠标事件（排查"按住拖拽收不到鼠标"）。
// 探针关着时连字符串都不拼 —— 这是鼠标钩子回调里，每次点击/滚轮都会走到的位置。
if (wParam.ToInt64() != 512 && Modules.HoldDrag.HookProbe.Enabled)
{
    Modules.HoldDrag.HookProbe.W("HOST-MS nCode=" + nCode + " msg=" + wParam.ToInt64());
}
```

**性能上这不是问题**：`HookProbe.Enabled` 是 `static readonly bool`（`src/InputPlus/Modules/HoldDrag/Platform/HookProbe.cs:26`），一次静态读。**结构上这是问题**：Core 的输入层不该知道 Modules 里有个诊断探针。

**并行基础设施**（`Modules/HoldDrag/Platform/`）：

| 文件 | 大小 | 引用数 | 状态 |
|---|---|---|---|
| `Platform/AppPaths.cs` | 3.5KB | **0** | **死代码** |
| `Platform/Log.cs` | 11.6KB | 42（`AltDragSink.cs` 21×、`HookEngine.cs` 17×、`AltDrag.cs` 4×） | 并行日志 |
| `Loc.cs` | 61.9KB | **2 个文件 4 处**（`Core/Actions.cs:70-77`、`Input/KeysUtil.cs:368,373`） | 61.9KB 只服务 4 个调用点 |
| `Platform/Native.cs` | — | — | 独立 P/Invoke 表（见 2.9） |

`AppPaths.cs` 零引用的验证（`grep -rn "AppPaths" src/InputPlus/Modules/` 只返回该文件自身的第 3 行注释和第 35 行 `internal static class AppPaths` 声明）：

```
Modules/HoldDrag/Platform/AppPaths.cs:3:  // ……注释……
Modules/HoldDrag/Platform/AppPaths.cs:35: internal static class AppPaths
```

三个文件头部都有 `#nullable disable` + 30+ 冗余 `using`。

#### 对照参考项目

`D:\Local AI\_归档\AltSnap-main` 是**单文件 C 程序**（`altsnap.c` + `hooks.c` + `config.c` + `snap.c` + `zones.c`），没有模块边界，所以不存在这个问题。但它的日志/配置/本地化都是**全局单例**（`config.c` 的 `conf` 全局结构体、`languages.c` 的全局表），Input-Plus 移植时保留了这种「模块自带全套基础设施」的形态，却忘了在接入主程序后把重复的那部分收敛掉。

`D:\Local AI\_归档\WGestures 2\src\A\D.cs` 也是单程序 + 全局静态（日志、配置都在 `A` 命名空间的静态类里）。

#### 改进方案

**① 打破循环（成本最低的做法）—— 把 `OwnWindowRegistry` 下沉到 Modules：**

`OwnWindowRegistry` 的语义是「主程序登记过哪些窗口可以拖」，是一个纯 `HashSet<nint>` + 锁的容器。把它从 `Core/HoldDrag/` 移到 `Modules/HoldDrag/`，`Core/HoldDrag/HoldDragService.cs` 在启动时把主窗口句柄登记进去。这样 `Modules` 不再依赖 `Core`，依赖方向变成单向 `Core → Modules`。

**② 把 `HookProbe` 从 Core 热路径摘掉：**

```csharp
// KeyboardHook.cs:1161 —— 改成由 HoldDragService 在 Attach 时注入一个可选回调
private static Action<string>? _mouseEventProbe;   // 默认为 null

// 回调里：
_mouseEventProbe?.Invoke($"HOST-MS nCode={nCode} msg={wParam.ToInt64()}");
```

`HoldDragService` 在 `Attach()` 时把 `HookProbe.W` 挂进去（并先判 `HookProbe.Enabled`），`Detach()` 时置 null。这样 Core 只暴露一个扩展点，不知道 `HookProbe` 的存在。**性能上零变化**（null 检查），结构上解耦。

**③ 删 `AppPaths.cs`（零引用死代码）。**

**④ 收敛 `Loc.cs`（61.9KB / 4 个调用点）：** 要么把它并入主程序的本地化（`Loc.F` / `Loc.T` 已经在 `QbarService.cs:372` 等处使用），要么至少在文件头注明「只服务 HoldDrag 的 4 个动作文案，勿扩展」。61.9KB 换 4 个调用点这个比例本身就是问题信号。

#### 收益 / 成本 / 风险

- **收益**：①让 `Modules` 成为真正可独立编译/测试的单元；②让 Core 的输入层不再感知诊断模块；③删掉 3.5KB 死代码 + 明确 61.9KB 的职责边界。**注意：这些都不带来运行时性能收益**——这是纯结构债。
- **成本**：①移动一个类 + 改 2 处引用（~10 行）；②~15 行；③删文件；④文档。
- **风险**：①`OwnWindowRegistry` 若被 `UI` 层直接引用（`grep -rn "OwnWindowRegistry" src/InputPlus/UI` 需要确认），移动时要一并改。**在只读审查里我没有验证这一点**，实现前必须先查。②`HookProbe` 摘除后，若还有别的地方依赖「Core 自动写探针日志」这个副作用（排查「按住拖拽收不到鼠标」时），要确认 `HoldDragService.Attach` 一定会被调到。

---

### 2.9 【P1】Win32 P/Invoke 重复声明全量 107 个函数名，3 份 `SendMessageTimeoutW` 属性不一致

#### 问题描述

项目里有 12 个独立的 P/Invoke 声明点：`Core/Interop/NativeMethods.cs`（主表）、`Core/FileDialog/DialogNative.cs`、`Core/FileDialog/TemporaryKeyboardRedirect.cs`、`Core/HoldDrag/DragE2E.cs`、`Core/Text/SelectionElevated.cs`、`Core/Text/WindowMessageCopier.cs`、`Core/Text/SelectionWatcher.cs`、`Core/Icons/ShellIcons.cs`、`Core/KeyDiagnostics.cs`、`Core/Windows/ShellOverlay.cs`、`UI/GestureService.cs`、`UI/DragChipAdorner.cs`、`UI/MenuPaintDiag.cs`、`Modules/HoldDrag/Platform/Native.cs`。它们各自声明了同一批 Win32 函数。

#### 证据

> **计数修订（2026-12-04，QA 复核后）**：初稿写的是「实测 18 组（不是 10 组）」。**那个 18 是抽样结果，不是全量** —— 我当时只挑了约 30 个常见 Win32 函数名逐个 `grep`，没有对全部 `static extern` 声明做扫描。QA 的全量扫描结果是 **107**，本节已按全量口径重写。
>
> 复现命令（全量）：
> ```bash
> grep -rh "static extern" src/InputPlus --include=*.cs \
>   | grep -oE "[A-Za-z0-9_]+\(" | tr -d '(' | sort | uniq -c | sort -rn
> ```
> 结果：**108 个名字出现 ≥2 次**，其中 1 个是 `[DllImport("user32.dll")]` 被误匹配的 `DllImport`（41 次），剔除后 = **107 个真实函数名，涉及 283 份声明**（`477` 份 `static extern` 声明中的 59%）。
>
> QA 复核确认：**下表列出的行号全部正确**。所以本节的问题清单（哪些函数在哪几个文件）可以直接用，只是「总量」这个数字要从 18 改成 107。

**全量 Top 25（出现次数 ≥3 的部分）**：

| 函数 | 声明数 | 函数 | 声明数 |
|---|---|---|---|
| `GetWindowThreadProcessId` | **7** | `GetWindow` | 4 |
| `SetWindowPos` | 6 | `GetSystemMetrics` | 4 |
| `GetCurrentThreadId` | 5 | `GetDpiForWindow` | 4 |
| `AttachThreadInput` | 5 | `GetCursorPos` | 4 |
| `ShowWindow` | 4 | `DestroyWindow` | 4 |
| `SetWindowsHookEx` | 4 | `UnregisterHotKey` | 3 |
| `SetForegroundWindow` | 4 | `UnhookWindowsHookEx` | 3 |
| `SetCursorPos` | 4 | `UnhookWinEvent` | 3 |
| `OpenProcess` | 4 | `TranslateMessage` | 3 |
| `IsWindowVisible` | 4 | `SystemParametersInfo` | 3 |
| `GetWindowRect` | 4 | `SetWinEventHook` | 3 |
| — | — | `SendMessageTimeoutW` | 3 |
| — | — | `ReleaseDC` | 3 |

**重点函数的逐份位置**（QA 已核对行号）：

| 函数 | 声明数 | 位置 |
|---|---|---|
| `GetWindowThreadProcessId` | **7** | `Core/FileDialog/DialogNative.cs:109`、`Core/HoldDrag/DragE2E.cs:430`、`Core/Interop/NativeMethods.cs:342`、`Core/Text/SelectionElevated.cs:535`、`Core/Windows/ShellOverlay.cs:204`、`Modules/HoldDrag/Platform/Native.cs:851`、`UI/GestureService.cs:4364` |
| `SetCursorPos` | 4 | `Core/FileDialog/DialogNative.cs:181`、`Core/Interop/NativeMethods.cs:393`、`Modules/HoldDrag/Platform/Native.cs:726`、`UI/MenuPaintDiag.cs:752` |
| `GetWindowRect` | 4 | `Core/FileDialog/DialogNative.cs:169`、`Core/Interop/NativeMethods.cs:372`、`Modules/HoldDrag/Platform/Native.cs:735`、`UI/MenuPaintDiag.cs:758` |
| `GetCursorPos` | 4 | `Core/Interop/NativeMethods.cs:390`、`Modules/HoldDrag/Platform/Native.cs:723`、`UI/DragChipAdorner.cs:107`、`UI/GestureService.cs:4362` |
| `UnhookWindowsHookEx` | 3 | `Core/FileDialog/TemporaryKeyboardRedirect.cs:39`、`Core/Interop/NativeMethods.cs:162`、`Modules/HoldDrag/Platform/Native.cs:714` |
| `SendMessageTimeoutW` | 3 | 见下 |
| `GetDC` / `GetDeviceCaps` | 3 each | `Core/Icons/ShellIcons.cs:1055,1061`、`Core/Interop/NativeMethods.cs:679,686`、`Modules/HoldDrag/Platform/Native.cs:1131,1140` |
| `GetGUIThreadInfo` | 3 | `Core/Interop/NativeMethods.cs:272`、`Core/Text/WindowMessageCopier.cs:22`、`Modules/HoldDrag/Platform/Native.cs:789` |
| `CallNextHookEx` | 3 | `Core/FileDialog/TemporaryKeyboardRedirect.cs:42`、`Core/Interop/NativeMethods.cs:165`、`Modules/HoldDrag/Platform/Native.cs:717` |
| `GetModuleHandleW` | 3 | — |
| `GetGUIThreadInfo` | 3 | `Core/Interop/NativeMethods.cs:272`、`Core/Text/WindowMessageCopier.cs:22`、`Modules/HoldDrag/Platform/Native.cs:789` |
| `GetClassNameW` / `GetClassName` | 3 | — |
| `CallNextHookEx` | 3 | `Core/FileDialog/TemporaryKeyboardRedirect.cs:42`、`Core/Interop/NativeMethods.cs:165`、`Modules/HoldDrag/Platform/Native.cs:717` |
| `mouse_event` / `keybd_event` | 2 each | — |
| `SetWindowLong` / `GetWindowLong` / `GetKeyState` / `GetAsyncKeyState` | 2 each | — |

**`SendMessageTimeoutW` 的三份声明属性互不一致**（这是 `AUDIT-2026-12-03-ROADMAP.md` 里那条「`SendMessageTimeoutW` 缺 `SetLastError`」P0 的**增量事实**：问题不是「缺」，而是「三份里只有一份缺，且缺的正是 FileDialog 那条路径」）：

`src/InputPlus/Core/Interop/NativeMethods.cs:796-797` —— ✅ 有：
```csharp
[DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
public static extern IntPtr SendMessageTimeoutW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);
```

`src/InputPlus/Modules/HoldDrag/Platform/Native.cs:1017-1018` —— ✅ 有：
```csharp
[DllImport("user32.dll", SetLastError = true)]
internal static extern nint SendMessageTimeoutW(nint hWnd, int msg, nint wParam, nint lParam, uint fuFlags, uint uTimeout, out nint lpdwResult);
```

`src/InputPlus/Core/FileDialog/DialogNative.cs:164-166` —— ❌ **没有**：
```csharp
[DllImport("user32.dll", CharSet = CharSet.Unicode)]
public static extern nint SendMessageTimeoutW(nint hwnd, uint msg, nint wParam, nint lParam,
    uint flags, uint timeout, out nint result);
```

顺带注意 `Modules/HoldDrag/Platform/Native.cs:1017` 也没写 `CharSet = CharSet.Unicode`（它用了 `nint` + 显式 `W` 后缀，不依赖 CharSet，但与另两份的写法差异正是「多份声明必然漂移」的例证）。

**全局统计**：`grep -rho "DllImport" src/InputPlus --include=*.cs | wc -l` = **483**；`grep -rc "LibraryImport"` = **0 处**。`SetLastError = true` 只出现在 20 个文件里（`Core/Interop/NativeMethods.cs` 56 处、`Modules/HoldDrag/Platform/Native.cs` 88 处、`Core/FileDialog/DialogNative.cs` 16 处，其余文件 1~4 处）。

#### 对照参考项目

`D:\Local AI\_归档\AltSnap-main` 用 `thunks.c` + `nanolibc.h` 做**集中式 Win32 声明**（`altsnap.c` 里没有散落的 `GetProcAddress`）。`D:\Local AI\_归档\AutoHotkey-alpha\source` 的 Win32 声明集中在 `stdafx.h` / `hook.h`。**两者都是单一声明源**。Input-Plus 的 6 个声明点中，只有 `Core/Interop/NativeMethods.cs` 是「有意的中心表」（它有 56 处 `SetLastError`），其余 5 个是历史遗留。

#### 改进方案

**分三档，按风险从低到高：**

**档 1（零风险，立刻做）—— 补齐 `DialogNative.cs:164` 的 `SetLastError = true`。** 这一条与既有 P0 重叠，但它是**单行修改**，且能立刻让 FileDialog 路径的 `Marshal.GetLastWin32Error()` 可信。

**档 2（低风险）—— 收敛 `UI/` 层的 3 处重复声明：**
- `UI/GestureService.cs:4362`（`GetCursorPos`）、`:4364`（`GetWindowThreadProcessId`）→ 改用 `Core/Interop/NativeMethods`
- `UI/DragChipAdorner.cs:107`（`GetCursorPos`）→ 同上
- `UI/MenuPaintDiag.cs:752`（`SetCursorPos`）、`:758`（`GetWindowRect`）→ 同上

这 3 处都在 UI 层，改成 `NativeMethods` 的 `public` 方法不需要动任何签名。

**档 3（中风险，需要设计）—— `Modules/HoldDrag/Platform/Native.cs` 的收敛。** 这个文件有 88 处 `SetLastError`，是 HoldDrag 从 AltSnap 移植时带过来的完整 Win32 表。收敛方案是让 `Modules/HoldDrag/Platform/Native.cs` 的 `internal static extern` 声明改为 `internal static` 转发方法：

```csharp
// Modules/HoldDrag/Platform/Native.cs
internal static uint GetWindowThreadProcessId(nint hWnd, out uint pid)
    => Core.Interop.NativeMethods.GetWindowThreadProcessId(hWnd, out pid);
```

这样 `Modules` 内部调用点一行不用改，声明只有一份。**但这会让 `Modules` 依赖 `Core`**——与 2.8 的方向冲突。**正确的顺序是先做 2.8 的 ①（把 `OwnWindowRegistry` 下沉），再决定 `Modules` 是否能依赖 `Core`**。如果 `Modules` 必须保持独立，那 `Native.cs` 的重复就是**有意的代价**，应当在文件头写明「本表与 `Core/Interop/NativeMethods.cs` 有意重复，为的是 Modules 可独立编译」，而不是留给人「这是技术债」的印象。

**档 4（长期）—— 483 处 `DllImport` → `LibraryImport`。** `LibraryImport`（.NET 7+）用源生成器在编译期生成封送代码，消除了运行时的 `ILStub` 生成与 JIT。对**高频调用**的入口收益最大。候选清单（按调用频率）：`Core/Interop/NativeMethods.cs` 的 `GetForegroundWindow` / `GetWindowThreadProcessId` / `GetGUIThreadInfo` / `GetClassNameW` / `GetCursorPos` / `GetAsyncKeyState` / `SendInput` / `GetWindowRect` / `GetKeyState` / `SetWindowsHookExW` / `CallNextHookEx` / `UnhookWindowsHookEx`。这些都在钩子回调或每键路径上。

注意：`LibraryImport` **不支持** `CharSet`（要改用 `StringMarshalling.Utf16`）、**不支持** `SetLastError` 与 `PreserveSig` 的某些组合、且 `bool` 返回值要显式 `[return: MarshalAs(UnmanagedType.Bool)]`。所以这是一次**机械但需要逐条验证**的迁移，建议一次迁 10~15 个高频函数、跑一遍自检 + 手动验一遍输入链路。

#### 收益 / 成本 / 风险

- **收益**：档 1 = 修一个既有 P0；档 2 = 减 5 处重复；档 3 = 减 ~20 处重复或明确边界；档 4 = 钩子回调的封送开销从「运行时 JIT stub」变成「编译期内联」，对每键路径是实质收益。
- **成本**：档 1 = 1 行；档 2 = ~10 行；档 3 = 决策 + ~40 行或 1 段文档；档 4 = 每个函数 5~10 行 + 验证，10~15 个函数约半天。
- **风险**：档 4 的 `LibraryImport` 迁移最需要小心 `bool` / `CharSet` / 指针参数；档 3 若选「转发方法」方案会与 2.8 的依赖方向决策耦合，**不要同时做**。

---

### 2.10 【P1】`ipglass_last_error` 返回 UTF-8，托管侧按 ANSI（GBK）解码

#### 问题描述

Rust 侧的 `ipglass_last_error` 返回一个 NUL 结尾的 `CString`。Rust 的 `String` / `&str` 是 UTF-8，所以这个 C 字符串的字节是 **UTF-8**。托管侧 `LiquidGlass.LastError` 用 `Marshal.PtrToStringAnsi` 解码 —— 在中文 Windows 上 ANSI 代码页是 **GBK（CP936）**。任何含非 ASCII 字符的诊断信息（比如含中文路径的 D3D 错误）都会变成乱码。

#### 证据

Rust 侧 `src/ipglass/src/lib.rs:1792-1803`：

```rust
pub extern "C" fn ipglass_last_error(g: *mut Glass) -> *const u8 {
    if g.is_null() {
        return std::ptr::null();
    }
    let gl = unsafe { &*g };
    /* 必须回一个 **NUL 结尾** 的字符串：托管侧是按 ANSI C 字符串读的。
     * 以前这里返回的是 `String::as_ptr()` —— String 不保证结尾有 0，
     * 于是诊断信息读出来是乱码（甚至读越界）。缓存成 CString 才对。 */
    match gl.last_error_c.lock() {
        Ok(s) => s.as_ptr() as *const u8,
```

`last_error_c` 的写入 `src/ipglass/src/lib.rs:552-561`：

```rust
fn note(&self, msg: &str) {
    if let Ok(mut e) = self.last_error.lock() {
        *e = msg.to_string();
    }
    if let Ok(mut c) = self.last_error_c.lock() {
        if let Ok(s) = std::ffi::CString::new(msg.replace('\0', " ")) {
            *c = s;
        }
    }
}
```

`msg: &str` → `CString::new(...)` 的字节是 UTF-8（Rust 不做代码页转换）。

托管侧 `src/InputPlus/Core/Glass/LiquidGlass.cs:248-257`：

```csharp
public static string LastError(IntPtr g)
{
    if (g == IntPtr.Zero) return "";
    try
    {
        IntPtr p = ipglass_last_error(g);
        return p == IntPtr.Zero ? "" : Marshal.PtrToStringAnsi(p) ?? "";   // ← ANSI = GBK
    }
    catch { return ""; }
}
```

**同一项目里已经明确知道这个坑** —— `src/InputPlus/Core/Qbar/Search/TantivyApi.cs:116-119`：

```csharp
///   一、跨边界字符串一律 UTF-8 <c>byte[]</c> + 显式长度。不用 string，不用
///       <c>MarshalAs(LPStr)</c> —— Windows 的 ANSI 代码页会把中文路径变成问号，
///       而这个程序的主要用户就是中文路径。
```

`ipidx` 走的是 UTF-8 `byte[]` + `Encoding.UTF8.GetString`（`TantivyApi.cs:494-508`），`ipglass` 走的却是 `PtrToStringAnsi`。**三个原生库里只有 ipglass 用了 ANSI。**

目前 `LastError` 的调用点只有一处（`QbarWindow.xaml.cs:1600`：`CoreLog.Warn("液态磨砂：原生层创建失败：" + Core.Glass.LiquidGlass.LastError(IntPtr.Zero))`），所以**影响面很小**——但它恰好是「玻璃创建失败」这种用户最需要看懂诊断信息的时刻。

#### 对照参考项目

`D:\Local AI\_归档\liquidDX11-main` 是同进程 C++，诊断信息直接 `printf` / `MessageBox`，不存在编码转换。Input-Plus 引入 FFI 就多这一层，而 `TantivyApi` 已经把正确做法写进注释了。

#### 改进方案

```csharp
// LiquidGlass.cs:254
return p == IntPtr.Zero ? "" : Marshal.PtrToStringUTF8(p) ?? "";
```

`Marshal.PtrToStringUTF8` 从 .NET Core 3.0 起可用，本项目是 `net10.0-windows`，没问题。

**同时修 Rust 侧注释**（`src/ipglass/src/lib.rs:1796-1798`）：「托管侧是按 ANSI C 字符串读的」这句话在改完之后就过时了，会误导下一个人。应改为「托管侧按 UTF-8 读（`Marshal.PtrToStringUTF8`）」。

#### 收益 / 成本 / 风险

- **收益**：玻璃创建失败时的诊断信息可读。当前这类信息是乱码，等于没有。
- **成本**：1 行 C# + 1 段 Rust 注释。
- **风险**：零。`PtrToStringUTF8` 对 ASCII 内容与 `PtrToStringAnsi` 结果相同，只在非 ASCII 时有差异。

---

### 2.11 【P2】`TantivyApi.Utf8()` 对原生缓冲做了三次拷贝

#### 问题描述

ipidx 的每个查询结果都要跨 FFI 回来。`Utf8()` 的路径是：原生缓冲 → `new byte[len]` → `Marshal.Copy` → `Encoding.UTF8.GetString` → `JsonSerializer.Deserialize(string)`。也就是**同一份数据被拷贝/转换了 3 次**才进对象图。而同一个文件的**出方向**（`TantivyApi.cs:369-371`）已经用了 `ArrayPool`——说明作者知道这个优化，只是入方向没做。

#### 证据

`src/InputPlus/Core/Qbar/Search/TantivyApi.cs:494-508`：

```csharp
private static string Utf8(IpIdxBuf buf)
{
    try
    {
        if (buf.Ptr == IntPtr.Zero || buf.Len == 0) return "";
        var bytes = new byte[(int)buf.Len];                          // ← 拷贝 1：分配
        Marshal.Copy(buf.Ptr, bytes, 0, bytes.Length);               // ← 拷贝 2
        return Encoding.UTF8.GetString(bytes);                      // ← 拷贝 3 + UTF8→UTF16
    }
    finally
    {
        if (buf.Ptr != IntPtr.Zero && buf.Len > 0) NativeBufFree(buf);   // ← 释放正确
    }
}
```

调用点 `src/InputPlus/Core/Qbar/Search/TantivyApi.cs:462-487`（`ReadSearch`）：

```csharp
byte[] bytes = Encoding.UTF8.GetBytes(json);
uint n = (uint)Math.Max(1, limit);
IpIdxBuf buf = kind switch
{
    1 => NativePinyinSearch(bytes, (nuint)bytes.Length, n),
    2 => NativeFuzzySearch(bytes, (nuint)bytes.Length, n),
    _ => NativeSearch(bytes, (nuint)bytes.Length, n),
};
string text = Utf8(buf);                                            // ← 又一次 UTF8→UTF16
var parsed = JsonSerializer.Deserialize<IndexSearchResult>(text, JsonOptions);
```

`Utf8` 还有另外两个调用点：`Stats()`（`:444`）、`TakeLastError()`（`:511`）。

**出方向已经做对了** `src/InputPlus/Core/Qbar/Search/TantivyApi.cs:369-371`：

```csharp
int bytes = Encoding.UTF8.GetByteCount(text);
Encoding.UTF8.GetBytes(text, pool.GetSpan(bytes));
```

#### 对照参考项目

`D:\Local AI\_归档\tantivy-main` 本身是 Rust 库，没有 FFI。Input-Plus 的 `ipidx` 是自己写的包装层（`src/ipidx/src/lib.rs`），出参格式是 JSON（`IndexSearchResult`）。这意味着**每一次查询都要 JSON 序列化（Rust）→ 跨 FFI → JSON 反序列化（C#）**。

对于「每次查询 6 条命中 + 若干分面」（`QbarWindow.xaml.cs:3779` `int fileLimit = Math.Min(6, limit);`），这个 JSON 很小，3 次拷贝的绝对开销不大。**真正的问题是这是 45ms 防抖下的重复开销**——用户连续打字时每秒可能触发 20 次。

#### 改进方案

**第一步（零风险）—— 跳过中间的 string，直接从 span 反序列化：**

```csharp
// TantivyApi.cs —— 新增一个 span 版本
private static IndexSearchResult ReadSearch(int kind, string json, int limit, string what)
{
    ...
    IpIdxBuf buf = ...;
    try
    {
        if (buf.Ptr == IntPtr.Zero || buf.Len == 0) return new IndexSearchResult();
        // 直接在原生缓冲上反序列化：省掉 byte[] 分配 + Marshal.Copy + GetString
        var span = new ReadOnlySpan<byte>((void*)buf.Ptr, (int)buf.Len);
        var parsed = JsonSerializer.Deserialize<IndexSearchResult>(span, JsonOptions);
        return parsed ?? new IndexSearchResult { Error = "索引返回了空结果" };
    }
    finally { if (buf.Ptr != IntPtr.Zero && buf.Len > 0) NativeBufFree(buf); }
}
```

`System.Text.Json` 的 `Deserialize<T>(ReadOnlySpan<byte>, JsonSerializerOptions)` 重载从 .NET Core 3.0 起可用，直接吃 UTF-8 字节，不产生中间 string。方法需要标 `unsafe`（项目里加 `<AllowUnsafeBlocks>true</AllowUnsafeBlocks>` 或用 `new ReadOnlySpan<byte>(buf.Ptr.ToPointer(), (int)buf.Len)`）。

**第二步（可选）—— 出方向也用 `stackalloc`/`ArrayPool` 避免 `Encoding.UTF8.GetBytes(json)` 的 `byte[]` 分配**（`:468`）。查询 JSON 很小（几个 term + 过滤条件），`stackalloc byte[512]` 配合 fallback 到 `ArrayPool` 即可。

**第三步（架构级，先别做）—— 换二进制协议。** `ipidx_add_docs_bin`（`TantivyApi.cs:324` `BuildBinaryPayload` + `ipidx/src/lib.rs:1249`）已经证明了二进制 payload 在批量入索引时可行，查询侧也可以照做。但**收益/成本比很差**：查询结果只有 6 条，JSON 的开销在 45ms 防抖下不是瓶颈。**不建议做。**

#### 收益 / 成本 / 风险

- **收益**：每次查询省 1 个 `byte[]` + 1 个 `string`（都是查询结果大小，6 条命中约 1~2KB）。绝对值不大，但这是 45ms 防抖下的重复开销。
- **成本**：约 20 行 + 开启 `unsafe`（或用 `Marshal.UnsafeAddrOfPinnedArrayElement` 之类的替代，需要评估）。
- **风险**：`unsafe` 引入后要确认 csproj 的 `<AllowUnsafeBlocks>`；`buf.Len` 是 `nuint`，`(int)` 转换在 len > 2GB 时会溢出——但查询结果不可能那么大，且现有代码（`:498`）已经这么转了。

---

### 2.12 【P2】483 处 `[DllImport]`、0 处 `[LibraryImport]`

#### 证据

```
grep -rho "DllImport" src/InputPlus --include=*.cs | wc -l   →  483
grep -rc "LibraryImport" src/InputPlus --include=*.cs          →  （空，0 处）
```

`src/InputPlus/Core/Input/NativeHook.cs:56-103` 的 30+ 个 iphook 导出全部是 `[DllImport(Dll)]`：

```csharp
[DllImport(Dll)] private static extern int iphook_start();
[DllImport(Dll)] private static extern int iphook_stop();
[DllImport(Dll)] private static extern int iphook_is_running();
[DllImport(Dll)] private static extern int iphook_hook_installed();
...
```

#### 问题描述

`[DllImport]` 在运行时由 CLR 生成 IL stub 并 JIT。对**每键路径**上的调用（`GetForegroundWindow` / `GetWindowThreadProcessId` / `GetGUIThreadInfo` / `GetClassNameW` / `GetCursorPos` / `GetAsyncKeyState`），每次调用都有 stub 间接跳转 + 可能的封送转换。`[LibraryImport]`（.NET 7+ 源生成器）在编译期生成等价的 C# 代码并参与内联，能显著降低高频 P/Invoke 的固定开销。

`NativeHook.cs` 里有一个具体的例子说明这条路径有多热：`src/InputPlus/Core/Input/NativeHook.cs:126`：

```csharp
internal static bool IsActive => _started && iphook_is_running() != 0 && iphook_hook_installed() != 0;
```

**一次 `IsActive` = 2 次 P/Invoke**。而它在 `Drain`（`:228`）和 `WaitForEvent`（`:258`）里各被调一次 —— 泵循环每一轮至少 4 次 P/Invoke。泵循环在有键鼠事件时是事件驱动（`KeyboardHook.cs:689-699`），但在 `Thread.Sleep(2)` 兜底路径上会持续跑。

#### 对照参考项目

`D:\Local AI\_归档\AutoHotkey-alpha\source` 是 C++，直接链接 Win32，没有封送层。`D:\Local AI\_归档\AltSnap-main` 用 `thunks.c` + `nanolibc.h` 直接链接。所以这不是「参考项目做得更好」，而是「Input-Plus 因为用 C# 而必须付的代价」——**能不能把这个代价降到最低，是 C# 侧自己的事**。

#### 改进方案

**先做 `IsActive` 的合并（不涉及 LibraryImport，收益明确）：**

```csharp
// NativeHook.cs —— 在 Rust 侧加一个 iphook_state() 返回位掩码，
// 或在 C# 侧把 _started / running / installed 三个状态用一个 volatile int 缓存，
// 只在 Drain/WaitForEvent 的慢路径上刷新。
```

最简做法：`IsActive` 缓存上次结果，泵循环每 N 轮（而非每轮）刷新一次。`iphook_is_running` / `iphook_hook_installed` 的语义是「钩子还在不在」，变化频率极低（只在 strip/rearm 时变）。

**`LibraryImport` 迁移的优先级清单**（按调用频率 × 路径热度）：

| 优先级 | 函数 | 声明位置 | 为什么 |
|---|---|---|---|
| 高 | `iphook_*` 全部 30+ 个 | `Core/Input/NativeHook.cs:56-103` | 泵循环每轮多次；签名全是 `int`/`ulong`/`uint`/`void` + 一个 `[Out] HookEvent[]`，**最容易迁** |
| 高 | `GetForegroundWindow` / `GetWindowThreadProcessId` / `GetGUIThreadInfo` / `GetClassNameW` | `Core/Interop/NativeMethods.cs` | 每键路径（见 2.3） |
| 中 | `GetCursorPos` / `GetAsyncKeyState` / `SendInput` | `Core/Interop/NativeMethods.cs` | 鼠标钩子 / 手势 / 注入 |
| 中 | `GetWindowRect` / `SetWindowPos` | `Core/Interop/NativeMethods.cs` | 玻璃渲染每帧（`QbarWindow.xaml.cs:1951`） |
| 低 | 其余 | — | 低频，收益不抵验证成本 |

`iphook_*` 是最佳起点：签名简单、无 `CharSet`、无 `bool` 返回、`HookEvent` 是 blittable struct。

#### 收益 / 成本 / 风险

- **收益**：`IsActive` 合并 = 泵循环每轮省 4 次 P/Invoke；`LibraryImport` 迁移 = 高频 P/Invoke 的固定开销下降（量级取决于 JIT 质量，难以事前精确估计，但方向明确）。
- **成本**：`IsActive` 合并 ~15 行；`LibraryImport` 每个函数 5~10 行 + 逐条验证。
- **风险**：`LibraryImport` 不支持 `CharSet`（改 `StringMarshalling`）、`bool` 需显式 `[return: MarshalAs(UnmanagedType.Bool)]`、`SetLastError` 语义相同但要写在 `[LibraryImport]` 上。**建议一次只迁一组**（先 `iphook_*`），跑自检 + 手动验输入链路，再迁下一组。

---

### 2.13 【P2】SelfTest 占程序集 19.2% 体积，91 个生产文件埋了 `*ForTest`/`*ForRender` 缝

#### 证据

```
find src/InputPlus -name "SelfTest*.cs" | wc -l                        →  53
find src/InputPlus -name "SelfTest*.cs" -printf "%s\n" | awk …         →  1690 KB
find src/InputPlus -name "*.cs" -not -path "*/obj/*" -printf "%s\n"    →  8788 KB
1690 / 8788 = 19.2%
```

```
grep -rl "ForTest|ForRender" src/InputPlus --include=*.cs \
  | grep -v SelfTest | grep -v RenderTools | wc -l                    →  91
```

`InputPlus.csproj` 用 `IncludeDiagnostics` 开关在发布时剔除 `SelfTest.cs` + `UI/RenderTools.cs`（两个文件），但 **53 个 `SelfTest*.cs` 里的其余 51 个仍然进发布产物**。

`*ForTest` 缝的密度举例（`grep -rc` 结果）：

- `src/InputPlus/Core/Input/NativeHook.cs:381`：`internal static Action<int, int>? SwallowMaskWriterForTest { get; set; }` —— 吞键表写入这个**原生热路径**上挂了一个可替换委托。
- `src/InputPlus/Core/Input/HotkeyEngine.Triggers.cs:1096`：`var probe = FocusProbeForTest; if (probe != null) (focus, root) = probe();` —— 每键路径上的分支。
- `src/InputPlus/Core/Caching/LruCache.cs`：`KeysForTest`。
- `src/InputPlus/Core/Input/HotkeyEngine.SpaceArm.cs`：`ClockForTest()`。

#### 问题描述

这是一套「在生产代码里开测试缝」的模式，优点是能对真实链路做进程内自检（项目里 558 个 `*ForTest/*ForRender` 钩子支撑了大量自检）。代价有三点：

1. **体积**：19.2% 的程序集是自检代码（发布时只剔 2 个文件）。
2. **热路径分支**：每键/每帧路径上多了 `if (xxxForTest != null)` 判断。
3. **认知负担**：读生产代码时要在脑内过滤掉这些缝。

**这不是「要删掉自检」的建议**——自检在这个项目里显然有巨大价值（`SELFTEST-NOTES.md`、`SelfTest.Memory.cs` 的注释都显示自检抓到过真实 bug，比如 `ReinjectSnippetSpace` 注释里提到的「上一轮 QA 抓到的假绿」）。问题是**成本没有被打包优化掉**。

#### 对照参考项目

`D:\Local AI\_归档\AutoHotkey-alpha\source` 的测试在 `tests/` 目录，通过 `Ahk2Exe` + 独立的测试脚本运行，**不进主程序二进制**。`D:\Local AI\_归档\tantivy-main` 用标准的 `cargo test` + `#[cfg(test)]`（编译时剔除）。`D:\Local AI\_归档\AltSnap-main` 无自动化测试。

**三个参考项目里没有一个把测试代码打进发布产物。**

#### 改进方案

**方案 A（推荐，成本最低）—— 用编译期常量把自检整体剔除：**

`InputPlus.csproj` 已经有 `IncludeDiagnostics` 开关在剔 `SelfTest.cs` + `UI/RenderTools.cs`。把这个开关扩到**全部 53 个 `SelfTest*.cs`**，并让 `*ForTest` 缝在非诊断构建下**编译期消失**：

```csharp
// 全局定义一个常量
#if INCLUDE_DIAGNOSTICS
public const bool Diagnostics = true;
#else
public const bool Diagnostics = false;
#endif

// 热路径上的缝
if (Diagnostics && FocusProbeForTest != null) { ... }
```

JIT 会在 `Diagnostics == false` 时把整个分支消掉，热路径零成本。

**方案 B（更彻底）—— 把自检拆成独立的测试程序集：**

把 53 个 `SelfTest*.cs` 移到一个 `InputPlus.SelfTest.csproj`，引用主程序。主程序需要 `[InternalsVisibleTo("InputPlus.SelfTest")]` 来访问 `internal` 成员，**`*ForTest` 缝可以全部删除**（因为测试程序集可以直接调 `internal` 方法）。

但这会破坏「进程内自检」的形态——自检目前是在**真实进程**里跑的（`SelfTest.cs:302` `T(nameof(TestLruCache), TestLruCache);`），拆出去之后自检跑在另一个进程里，**失去对真实钩子/真实窗口的验证能力**。这是本方案最大的代价，而项目里的自检明显依赖这个能力（比如 `DragE2E.cs` 用真实的 `GetWindowThreadProcessId`）。

**结论：推荐方案 A，不推荐方案 B。**

#### 收益 / 成本 / 风险

- **收益**：发布产物体积从 8788KB 降到 ~7100KB（-19%）；热路径上的 `*ForTest` 分支在发布构建下零成本；生产代码阅读时的认知负担下降。
- **成本**：方案 A = csproj 改 1 个条件 + 91 个文件里的缝加 `#if`（可以用一个 `Diagnostics` 常量把大部分判断收敛，机械但量大）。
- **风险**：**自检在发布构建下不再运行** —— 如果 CI 跑的是发布构建的自检，会全部静默跳过（返回「未执行」而非「失败」）。必须确认 CI 跑的是诊断构建，或让自检入口在发布构建下**明确报错**而非静默通过。这与 `AUDIT-2026-12-03-ROADMAP.md` 的「CI must-red」是同一片区域，需要与既有 CI 方案对齐。

---

### 2.14 【P2】7 个巨型文件 23293 行；`Modules/HoldDrag` 的 `AppPaths.cs` 是零引用死代码

#### 证据

```
   4378 src/InputPlus/UI/GestureService.cs
   4952 src/InputPlus/UI/Windows/QbarWindow.xaml.cs
   4425 src/InputPlus/UI/Views/QbarSettingsView.xaml.cs
   3012 src/InputPlus/Core/Settings/SettingsStore.cs
   2308 src/InputPlus/Core/Qbar/QbarIndex.cs
   2168 src/InputPlus/UI/RenderTools.cs
   2050 src/InputPlus/Core/Settings/AppSettings.cs
   ----
  23293 total
```

`Modules/HoldDrag/Platform/AppPaths.cs` 零引用（`grep -rn "AppPaths" src/InputPlus/Modules/` 只返回该文件自身）：

```
Modules/HoldDrag/Platform/AppPaths.cs:3:  // ……注释……
Modules/HoldDrag/Platform/AppPaths.cs:35: internal static class AppPaths
```

`Modules/HoldDrag/Loc.cs`（61.9KB）只有 4 个调用点：

```
Modules/HoldDrag/Core/Actions.cs:70-77
Modules/HoldDrag/Input/KeysUtil.cs:368, 373
```

`Modules/HoldDrag/Platform/Log.cs`（11.6KB）有 42 个调用点（`AltDragSink.cs` 21×、`HookEngine.cs` 17×、`AltDrag.cs` 4×），头部有 30+ 冗余 `using` + `#nullable disable`。

#### 问题描述

这是「一个文件承担多个职责」的典型。**注意：巨型文件本身不是 bug**——`QbarWindow.xaml.cs` 4952 行里大部分是详尽的注释（这个项目的注释密度极高，是有意的），且 `RenderTools.cs` 在发布时会被剔除。

真正的问题信号有三个：
1. **`AppPaths.cs` 是死代码**（3.5KB，零引用）——这是明确的浪费。
2. **`Loc.cs` 61.9KB 只服务 4 个调用点**——比例失衡。
3. **职责混杂**：`GestureService.cs` 4378 行里同时有手势识别（`GestureMath`）、覆盖层绘制（`StartOverlayGuard`）、输入健康检查（`WatchInputHealth`）、热角检测（`StartHotWatch`）、自愈（`HealStuckButton`）——这 5 个职责的修改频率和测试方式都不同。

#### 对照参考项目

`D:\Local AI\_归档\WGestures 2\src\A\D.cs` 是**单个 3000+ 行的类**（手势 + 钩子 + 配置全在一起），Input-Plus 的 `GestureService.cs` 明显沿用了这个结构。`D:\Local AI\_归档\AltSnap-main\hooks.c` 也是单文件 6000+ 行。**所以「巨型文件」在这个品类里是常态，不算 Input-Plus 独有的问题。**

但 `WGestures 2` 的 `D.cs` 是**反编译产物**（obfuscated），不是有意的架构选择。Input-Plus 是从源码写的，可以做得更好。

#### 改进方案

**优先级排序（按「收益/成本」）：**

**① 删 `Modules/HoldDrag/Platform/AppPaths.cs`（3.5KB，零引用，零风险）。**

**② `GestureService.cs` 按职责拆 partial class（不改逻辑，只改文件组织）：**

```
UI/Gestures/GestureService.cs            ← 主状态机 + 生命周期
UI/Gestures/GestureService.Sampling.cs   ← OnMouseMoveSample / BackfillAndPush / _moveRing / StartPoll / OnPoll
UI/Gestures/GestureService.Overlay.cs    ← StartOverlayGuard / OnOverlayGuard / 绘制
UI/Gestures/GestureService.Health.cs     ← StartHotWatch / OnHotWatch / WatchInputHealth / HealStuckButton
UI/Gestures/GestureService.Matching.cs   ← 手势匹配 + 动作分发
```

`GestureService` 已经是 `partial`（有 `GestureService.cs` + 相关的分片）——确认一下即可。拆分的价值不是「文件变小」，而是**让「输入健康检查」这类低频逻辑从「手势采样」这类高频逻辑里物理分离**，改一个不会误碰另一个。

**③ `QbarWindow.xaml.cs`（4952 行）同样拆 partial：** 渲染线程（`GlassLoop`/`StartGlassLoop`/`ApplyGlassParams`/`SyncGlassRectLocked`/`HideGlass`/`StopGlass` 约 400 行）、查询（`RunQuery`/`StartFileQuery`/`TryStartDictionary`/`ApplyResults` 约 500 行）、输入法（`OnCompositionStart`/`Update`/`End` + `_imeTimer`/`_imeVerify`）、拖拽（`CreateDragPoll`）、设置同步。

**④ `Loc.cs`（61.9KB / 4 调用点）：** 要么并入主程序 `Loc`，要么在文件头写清「只服务 HoldDrag 的 4 个动作文案，勿扩展」。**不建议现在合并**（涉及大量文案 key 的迁移，风险高于收益）。

#### 收益 / 成本 / 风险

- **收益**：①删死代码；②③让高频/低频逻辑物理分离，降低误改风险（**纯结构收益，无性能收益**）；④明确边界。
- **成本**：①删文件；②③机械移动代码，约 1~2 小时（`partial` 拆分不需要改任何逻辑）；④1 段文档。
- **风险**：②③的 `partial` 拆分若涉及字段可见性调整（`private` → 保持 `private`，partial 内互相可见，无需改）几乎零风险。**唯一的风险是拆分时漏掉一个字段**——建议拆分后立即编译 + 跑自检。

---

## 3. 优先级矩阵

| # | 项目 | 收益 | 成本 | 风险 | 建议顺序 |
|---|---|---|---|---|---|
| 2.1 | `SnippetDebugOn` 改回静态读 | **低**（每键 1 次环境变量查询、仅配了别名时；主要收益是消除三处失实注释） | 极低（3 行） | 极低 | 随手（第一批） |
| 2.10 | `PtrToStringAnsi` → `PtrToStringUTF8` | 中（诊断信息可读） | 极低（1 行 + 注释） | 零 | **1** |
| 2.4 | ipglass `panic = "abort"` → unwind + `catch_unwind` | 高（消除「进程无声消失」整类故障） | 中（40 行 Rust + 重建） | 低（unwind 表略增体积；需对比渲染结果） | **2** |
| 2.2 | 片段热路径 4 处分配缓存 | 高（每键从 ~800 次分配降到 0） | 中（60~80 行，5 处） | 中（缓存失效，需自检覆盖） | **3** |
| 2.3 | `NoteSnippetFocus` 每键 4 次 P/Invoke | 高（每键 P/Invoke 降到 <1 次） | 低（A 方案 5 行） | 中（漏判「换输入框」会导致别名错位展开） | **4** |
| 2.6 | 玻璃线程收起后 40Hz → 1Hz | 中（常驻唤醒 -39Hz） | 极低（1 行） | 极低 | **5** |
| 2.5 | HookHost 三条唤醒降频 | 中（80Hz → 2Hz） | 低（30 行） | 中（③ 需确认 `CompleteAdding` 覆盖） | **6** |
| 2.7 | `QbarCommandStore.Effective` 缓存 | 中（单次输入 567 → 27 个对象） | 低（15 行 + invalidate 接线） | 中（设置页就地改列表会漏 invalidate） | **7** |
| 2.9 档1 | `DialogNative.cs:164` 补 `SetLastError` | 中（修既有 P0） | 极低（1 行） | 零 | **8** |
| 2.12 | `NativeHook.IsActive` 合并 | 中（泵循环每轮 -4 P/Invoke） | 低（15 行） | 低 | **9** |
| 2.11 | `TantivyApi.Utf8` 跳过中间 string | 低（每次查询省 1~2KB ×2） | 低（20 行 + unsafe） | 低 | 10 |
| 2.9 档2 | 收敛 `UI/` 层 5 处重复 P/Invoke | 低（结构清晰） | 低（10 行） | 极低 | 11 |
| 2.8 | 消除 Core↔Modules 双向引用 + 摘 `HookProbe` | 低（**纯结构，无性能收益**） | 中（25 行 + 依赖方向决策） | 中（需先确认 `OwnWindowRegistry` 的 UI 引用） | 12 |
| 2.13 | 自检代码编译期剔除 | 中（-19% 体积 + 热路径零分支） | 高（91 文件加 `#if`） | 中（CI 必须跑诊断构建） | 13 |
| 2.12 | `LibraryImport` 迁移（先 `iphook_*`） | 中（高频 P/Invoke 固定开销） | 高（逐条验证） | 中（`CharSet`/`bool`/`SetLastError` 语义差异） | 14 |
| 2.9 档3 | `Modules/HoldDrag/Platform/Native.cs` 收敛 | 低（结构清晰） | 高（与 2.8 决策耦合） | 高 | **与 2.8 一起排** |
| 2.14 ① | 删 `AppPaths.cs` | 低（-3.5KB 死代码） | 极低（删文件） | 零 | 随手 |
| 2.14 ②③ | `GestureService` / `QbarWindow` 拆 partial | 低（**纯结构**） | 中（1~2 小时机械移动） | 极低（编译 + 自检可验证） | 15 |
| 2.14 ④ | `Loc.cs` 边界说明 | 低 | 极低（1 段文档） | 零 | 随手 |

**分批建议：**

- **第一批（半天，零/极低风险）**：2.1、2.10、2.6、2.9 档1、2.14 ①、2.14 ④。这批可以立刻上，任何一条出问题都能单独回滚。
- **第二批（1~2 天，中风险）**：2.4、2.2、2.3、2.5、2.7、2.12（`IsActive`）。这批要动热路径和原生层，**每条都要配一条自检断言**（自检在这个项目里是现成的能力，加断言的成本很低）。
- **第三批（按需）**：2.11、2.9 档2、2.8、2.13、2.12（`LibraryImport`）、2.14 ②③。

---

## 4. 已核实但判定无问题（避免重复审查）

以下区域我实际读了代码并核对了行号，**判定不构成问题**。列出来是为了让后续审查不要重复投入。

### 4.1 设置系统：写入链路设计良好

`src/InputPlus/Core/Settings/SettingsStore.cs:484-534` 的写入架构：

```csharp
private static void EnsureWriter()
{
    /* 判断"线程还活着"而不是"句柄非空"。
     *
     * 同一个坑在亮度服务里刚踩过（非空句柄 + 已死线程 = 永远不重建，
     * 之后所有写入都石沉大海）。这里用 IsAlive 兜住：万一写线程因为
     * 磁盘满 / 权限变更之类的意外退出，下一次保存还能重新拉起它。 */
    if (_writerThread is { IsAlive: true }) return;

    _writerThread = new Thread(() =>
    {
        while (true)
        {
            WriteSignal.WaitOne(2000);
            try { DrainWrites(); }
            catch (Exception ex) { CoreLog.Error("设置写入线程出错（已继续运行）", ex); }
        }
    })
    {
        IsBackground = true,
        Name = "InputPlus.SettingsWriter",
        Priority = ThreadPriority.BelowNormal,
    };
    _writerThread.Start();
}
```

去抖（`_debounce` / `_pendingSave`，`:38-39`）+ 独立写线程 + `BelowNormal` 优先级 + `IsAlive` 兜底 + `SerializeLocked` 明确「只碰内存，不做 IO —— 所以可以放心在界面线程调用」（`:537-575` 的注释）+ `IsStructurallyEmpty` 保护（防止把默认对象写下去覆盖用户配置，`:558-562`）。**这套设计比多数桌面应用严谨**，没有可改进项。

`SanitizeNulls`（`:119-176`）用反射遍历补 null，只在 `Load` 路径，不在热路径。

### 4.2 ipidx：索引生命周期管理优于参考实现

`src/ipidx/src/lib.rs:1091-1130`：

```rust
writer.set_merge_policy(Box::new(NoMergePolicy));      // 静默期不合并
/* `Manual` 而不是 `OnCommitWithDelay`：两者是"自动 + 手动"双份。
 * `ipidx_commit` 每次提交完都会 `reader.reload()`（为了 commit 返回即可搜到的
 * 确定性），自动那条只会额外养一个后台线程 + 一次重复 reload。
 * 打开索引时那一次 `reader.reload()` 保留 —— 那是初始加载，不是节流。 */
let reader = match index.reader_builder().reload_policy(ReloadPolicy::Manual)...
```

配合 `arm_merge_after(MERGE_ARM_DELAY_SECS)`（`:183-197`）在静默期后装回 `LogMergePolicy`、`num_merge_threads(2)`（`:1068`）限制合并线程数、`ipidx_commit` 里 `commit()` 后立刻 `reader.reload()`（`:1438-1445`）保证「commit 返回即可搜到」。

`src/ipidx/src/lib.rs:306-315` 的 `guard_buf` 用 `catch_unwind` 包住所有导出函数，`panic_text` 把 panic payload 转成可读字符串。

**这套设计比 `D:\Local AI\_归档\tantivy-main` 的默认用法（`ReloadPolicy::OnCommitWithDelay` + 默认 `LogMergePolicy` + 4 条 merge 线程）更贴合桌面场景。** 参考项目是通用库，Input-Plus 是针对「后台常驻 + 不能抢核」调的。**无改进项，反而是可以反过来给参考项目提 PR 的水平。**

### 4.3 ipidx 跨边界字符串约定正确

`src/InputPlus/Core/Qbar/Search/TantivyApi.cs:113-124`：

```csharp
/// 三条约定（见 TANTIVY-MIGRATION.md）：
///   一、跨边界字符串一律 UTF-8 <c>byte[]</c> + 显式长度。不用 string，不用
///       <c>MarshalAs(LPStr)</c> —— Windows 的 ANSI 代码页会把中文路径变成问号，
///       而这个程序的主要用户就是中文路径。
///   二、出参是 <see cref="IpIdxBuf"/>，谁分配谁释放：拿到就 <see cref="FreeBuf"/>。
///   三、dll 不在（没随发布产物走 / 被杀软删了）时**不抛异常**，只是
///       <see cref="IsAvailable"/> 为假、<see cref="StatusText"/> 说明原因 ——
///       搜索功能退化成"索引不可用"，而不是让整个输入法崩掉。
```

三条约定都被遵守（`Utf8()` 的 `finally` 里 `NativeBufFree`；`Probe()` + `IsAvailable` 的降级）。**这正是 2.10 里 ipglass 应该照抄的模板** —— 问题不在 ipidx，在 ipglass。

### 4.4 `MaterialDesc` 双边布局一致（69 个 float 对齐）

`src/InputPlus/Core/Glass/LiquidGlass.cs:144-165` 的 `[StructLayout(LayoutKind.Sequential)]` + `public struct MaterialDesc` 对 `src/ipglass/src/lib.rs:137-...` 的 `#[repr(C)] pub struct MaterialDesc`。

逐字段计数验证：
- C# 侧：展开 `public float A, B, C, D;` 的逗号后 = **69 个 float**
- Rust 侧：67 行 `pub ... f32`，其中 1 行是 `pub tint_rgb: [f32; 3]`（= 3 个），其余 66 行各 1 个 = 66 + 3 = **69 个 float**

**两边一致。** `LiquidGlass.cs:139-145` 的注释已经警告过「加字段只能加在末尾，否则后面的全部错位」——这个约定目前被遵守。

### 4.5 `LruCache` 不是死代码

`grep -rn "LruCache" src/InputPlus --include=*.cs` 最初只找到 `SelfTest` 的引用，但 `src/InputPlus/Core/Icons/IconCache.cs:39` 用了目标类型化的 `new`：

```csharp
private const int FileIconCacheCapacity = 256;
private static readonly LruCache<string, ImageSource?> Cache =
    new(FileIconCacheCapacity, StringComparer.OrdinalIgnoreCase);
```

`new(...)` 而非 `new LruCache<...>(...)`，所以按 `new LruCache` 搜会漏。**`LruCache` 有真实生产用途**（图标缓存，容量 256）。

`IconCache` 的并发结构也合理：`Cache`（`LruCache`，读写都持 `Gate`）、`_resourceCache`（`Dictionary` + `Gate`）、`WebCache`/`WebPending`/`WebWaiters`（`ConcurrentDictionary`）、`WebDownloadGate`（`SemaphoreSlim(4,4)` 限并发）、启动预热熔断（`WarmMaxConsecutiveFailures = 8`，`:52-56` 的注释记录了「20 秒烧掉 0.45 秒 CPU」的现场）。

`IconCache.FromExecutable`（`:126-145`）每次读 `PATH` 环境变量 + `Split` + 逐目录 `File.Exists` —— 这是**潜在的低效**，但它只在「Qbar 启动程序表的值为 `notepad.exe` 这类裸 exe 名」时走，且结果进 `Cache`。不在热路径上。**不列为问题。**

### 4.6 iphook 只管键盘，鼠标钩子是独立 C# 线程 —— 与 WG2 同构

`src/iphook/src/lib.rs:722` 只装了 `WH_KEYBOARD_LL`（`grep -n "WH_MOUSE_LL\|WH_KEYBOARD_LL" src/iphook/src/lib.rs` 只返回 `:42` 的 import 和 `:722` 的 keyboard 安装）。鼠标钩子在 `src/InputPlus/Core/Input/KeyboardHook.cs:796-839` 的独立线程里：

```csharp
try { SetThreadPriority(GetCurrentThread(), ThreadPriorityTimeCritical); }
catch (Exception ex) { CoreLog.Swallow(ex, "提升鼠标钩子线程优先级"); }
```

注释明确引用了 `hook.cpp:3880` 的 AutoHotkey 理由。`D:\Local AI\_归档\WGestures 2\src\A\D.cs:524` 也是 `new f(..., ThreadPriority.Highest, ...)` 的专用钩子线程。**三方一致，无问题。**

`KeyboardHook.MouseCallbackCore`（`:1157-1211`）对 `WM_MOUSEMOVE` 做 `Marshal.PtrToStructure<MSLLHOOKSTRUCT>` —— 这比 AHK（`hook.cpp:262-264` 立即返回）和 AltSnap（`hooks.c:5477` `SamePt` 早退）都重，但**这是功能必需**（手势采样需要坐标），且 `GestureService.OnMouseMoveSample`（`:2044-2051`）在无手势时立刻 return。`ObserveMouseCallbackCost`（`:1117-1130`）有 >30ms 的打点监控。**不列为问题。**

### 4.7 长按计时器的空闲成本可忽略

`src/InputPlus/Core/Input/HotkeyEngine.cs:862-869`：

```csharp
private void CheckHoldThreshold()
{
    CheckSnippetSpaceWatchdog();      // 未 armed 时立刻 return
    CheckContinuousRepeat();
    // ……层卡住看门狗……
    RelaxHoldTickIfIdle();            // 没有任何"按住"迹象时退回空闲周期
}
```

`src/InputPlus/Core/Input/HotkeyEngine.SpaceArm.cs:296-301`：

```csharp
private void CheckSnippetSpaceWatchdog()
{
    if (!_snippetSpaceArmed) return;
    if (!SnippetSpaceArmExpired(true, _snippetSpaceArmedAtMs, ClockForTest())) return;
    DisarmSnippetSpace($"看门狗 {SnippetSpaceArmTtlMs}ms 到期");
}
```

主程序的 250ms `DispatcherTimer`（`HotkeyEngine.cs:806-822`）空闲时每 tick 只做两次早退判断。**无问题**（宿主进程的固定 20ms 是另一回事，见 2.5）。

### 4.8 `ForegroundProcess` 是缓存属性，不是每键 P/Invoke

`src/InputPlus/Core/Input/HotkeyEngine.cs:81`：

```csharp
public string ForegroundProcess { get; set; } = "";
```

由外部（`ForegroundWatcher` 回调）设置，`MatchSpan` / `AllowedIn` 里读它只是内存读。**无问题**。（`NoteSnippetFocus` 里那 4 次 P/Invoke 是另一回事，见 2.3。）

### 4.9 Core → UI 的引用只是文档注释

`grep -rln "InputPlus\.UI\|using InputPlus.UI" src/InputPlus/Core` 返回 8 个文件，逐个核对后全部是 XML doc 的 `<see cref>`：

| 文件:行 | 内容 |
|---|---|
| `Core/Input/HotkeyEngine.cs:108` | `/// 和 <see cref="InputPlus.UI.AppHost"/> 的前台回调……` |
| `Core/Input/HotkeyEngine.cs:131` | `/// 而调用方（<see cref="InputPlus.UI.AppHost"/> 的前台回调）……` |
| `Core/Gestures/GestureModels.cs:511` | `/// <see cref="InputPlus.UI.GestureService"/> 里的常量……` |
| `Core/Windows/OsdPlacement.cs:107` | `/// 全站其它地方的圆角仍然走 <see cref="InputPlus.UI.ThemeMetrics.Radius"/>。` |

**没有真实的代码依赖。** 唯一的副作用是 doc build 需要解析 UI 命名空间（`<see cref>` 指向不存在的类型会产 CS1574 警告），但不影响编译。**不列为问题。**

### 4.10 平滑滚动的帧循环与定时器精度管理优于参考实现

`src/InputPlus/Core/Scroll/SmoothScrollService.cs:713-813`：

- `StartTimerLocked`（`:713-731`）：常驻 `Timer` + `Timeout.Infinite`，只 `Change` 不重建（注释记录了 2026-12-03 的优化：对比「每次动画 new/dispose」）。
- `FrameIntervalNow()`（`:741-767`）：`GetDC(NULL)` + `GetDeviceCaps(hdc, 116)` 缓存 10s。
- `Tick()`（`:769-813`）：自校正 `_nextFrameTick`；队列空时 `StopTimerLocked()`。
- `CLP_SCROLL_TRACE` 是 `static readonly`（`:895-896`）——**正确写法**，与 2.1 的 `SnippetDebugOn` 形成对照。

`src/InputPlus/Core/Scroll/ScrollPulse.cs:149-167` 的 `ScrollClock`：

```csharp
public static void RaiseResolution()
{
    lock (Gate)
    {
        if (_raised) return;
        _raised = true;
        try { TimeBeginPeriod(1); } catch { /* 拿不到 1ms 精度就退回系统默认，不影响正确性 */ }
    }
}

public static void DropResolution()
{
    lock (Gate)
    {
        if (!_raised) return;
        _raised = false;
        try { TimeEndPeriod(1); } catch { }
    }
}
```

对照 `D:\Local AI\_归档\SmoothScroll\source\SmoothScrollEngine\decompiled\SmoothScroll.pseudo.c:73970` 的 `timeBeginPeriod(1)` —— 参考实现是**常驻**提高精度的，Input-Plus 是**按需**（`RaiseResolution` 有 `_raised` 门控，`StopTimerLocked` 里 `DropResolution`）。**Input-Plus 在这一点上优于参考实现。**

`SmoothScroll.pseudo.c:74258` 用 `D3DKMTWaitForVerticalBlankEvent` 做 vsync 同步，Input-Plus 用 `GetDeviceCaps(VREFRESH)` 轮询（10s 缓存）。**这是一个可借鉴点**（vsync 同步比轮询刷新率更准，且能避免在非整数刷新率显示器上的帧抖动），但 `GetDeviceCaps` 缓存 10s 已经把开销压到可忽略，且 `D3DKMTWaitForVerticalBlankEvent` 需要 `d3dkmt.h` + 链接 `gdi32`，引入新的失败模式。**判定：可选项，不列为问题。**

### 4.11 `GetMouseMovePointsEx` 的调用策略是有意的取舍

`D:\Local AI\_归档\WGestures 2\src\A\D.cs:169-186` 在**每次**鼠标移动钩子事件里调 `GetMouseMovePointsEx`（64 点缓冲、32px 过滤）。

Input-Plus `src/InputPlus/UI/GestureService.cs:2136-2180` 只在「跳得远（>80px）且距上次 >50ms」时调，且上限 8 点 + 共线过滤。`:2126-2131` 的注释明确记录了这个取舍理由。

**这是有意的取舍，不是遗漏**：Input-Plus 已经用 `_moveRing`（2048 容量，`GestureService.cs:2099-2118`）+ 8ms 轮询消费来弥补「被驱动合并掉的点」，与 WG2 的「每次回填」是两种解法。Input-Plus 的选择对 1000Hz 鼠标更省。**不列为问题。**

### 4.12 手势采样的无锁 SPSC 环形缓冲实现正确

`src/InputPlus/UI/GestureService.cs:2099-2118`：

```csharp
private const int MoveRingCap = 2048;          // 必须是 2 的幂
private readonly int[] _moveRing = new int[MoveRingCap * 2];
private int _moveWrite;    // 只有钩子线程写，单调递增
private int _moveRead;     // 只有界面线程写

private void PushMoveSample(int x, int y)
{
    int w = _moveWrite;
    int at = (w & (MoveRingCap - 1)) * 2;
    _moveRing[at] = x;
    _moveRing[at + 1] = y;
    /* 发布。Release 写 + 读侧的 Acquire 读，保证对面看到序号时数据已经写好。
     * 用 Volatile 而不是 Interlocked：生产者只有一个（钩子线程），
     * Interlocked 在这条每毫秒都要跑好几次的路径上是白花。 */
    Volatile.Write(ref _moveWrite, w + 1);
}
```

容量是 2 的幂（掩码取模）、单生产者单消费者、`Volatile.Write` 做 Release 发布、注释解释了为什么不用 `Interlocked`。**实现正确，无改进项。**

---

## 附录 A：本次审查的核查方法

- **只读**：全程只用 `Read` / `Grep` / `Glob` / `Bash`（`sed`/`grep`/`awk`/`find`/`wc` 只读命令）。未执行任何 `git` 写操作、未构建、未修改源文件。审查前后 `git status --porcelain` 均为空，HEAD 保持 `8134a48`。
- **行号证据**：每一条结论的 `文件路径:行号` 都来自实际 `Read` 或 `Grep -n` 输出，不是从文件名推断。凡无法定位到行号的怀疑（如「`Core→UI` 是否有真实依赖」「`LruCache` 是否死代码」「`AppPaths` 是否死代码」）都做了 `grep -rn` 全量验证，验证结果无论正负都写进了报告。
- **参考项目**：WGestures 2（`src/A/D.cs`）、SmoothScroll（`source/SmoothScrollEngine/decompiled/SmoothScroll.pseudo.c`）、AutoHotkey-alpha（`source/hook.cpp` + `Cargo` 无关）、AltSnap（`hooks.c`）、tantivy-main（作为 ipidx 的上游）、liquidDX11-main（`backends/`）。**tantivy-main 与 liquidDX11-main 只做了概念性对照**（前者是 Rust 库无 FFI，后者是同进程 C++ 无 FFI），未深入到具体行号 —— 这两个项目的对照价值有限，报告里如实标注了。
- **未覆盖**：本次审查**没有**验证 `OwnWindowRegistry` 在 `UI/` 层的引用情况（2.8 的实现前置条件）、没有验证 `SettingsStore` 的 `CompleteAdding` 覆盖（2.5 ③ 的实现前置条件）、没有验证设置页就地修改 `Qbar.Commands` 的全部入口（2.7 的实现前置条件）。这三项都在对应条目的「风险」里写明了「实现前必须先查」。

## 附录 B：与既有审查的增量对照

| 既有审查的结论 | 本报告的增量 |
|---|---|
| `AUDIT-2026-12-03-ROADMAP.md`：「`SendMessageTimeoutW` 缺 `SetLastError`」 | 增量：**有 3 份声明，只有 `Core/FileDialog/DialogNative.cs:164` 缺**；另两份（`NativeMethods.cs:796`、`Modules/HoldDrag/Platform/Native.cs:1017`）都有。修复范围精确到 1 行。 |
| `AUDIT-2026-12-03-ROADMAP.md`：「手势预测跨线程」 | 本报告未重复。但 2.3 的 `NoteSnippetFocus` 是**同类问题的另一个实例**（每键在钩子/泵线程上做本该事件驱动的查询），值得一并归入「钩子回调里不该做什么」这条主线。 |
| `MEMORY-ARCH-REVIEW-2026-12-03.md`：预热叠加层 82MB、hook host +77MB | 本报告不重复内存数据。增量：2.5 + 2.6 是**唤醒频率**（不是内存），与该报告互补 —— 82MB 是「占了多少」，2.5/2.6 是「每秒醒多少次」。 |
| `OPTIMIZATION-DONE-2026-12-03.md`：27 项已实施（G1-G6 / S1-S4 / H1-H4 / T1-T4 / K1-K4 / Q1-Q5） | 本报告 2.2/2.3 指出的每键分配与 P/Invoke **不在那 27 项里**（那 27 项是手势/滚动/拖拽/搜索/钩子/玻璃的功能性优化）。2.6 的玻璃线程空转与 Q1-Q5 是同一模块但不同问题。 |
| `audit-2026-12-03/01-architecture.md`：巨型文件 | 本报告 2.14 增量：给出**具体拆分边界**（按职责 + partial），并明确「巨型文件在这个品类是常态（WG2 `D.cs` 3000+ 行、AltSnap `hooks.c` 6000+ 行），真正的问题信号是死代码与职责混杂」。 |
| `audit-2026-12-03/02-code-quality.md`：重复 P/Invoke 10 组 | 本报告 2.9 增量：初稿写「实测 18 组」，**QA 复核后修正为全量 107 个函数名 / 283 份声明**（我的 18 是约 30 个常见函数名的抽样，非全量；逐份行号经 QA 核对全部正确）。并给出三档收敛方案 + 「`Modules/HoldDrag/Platform/Native.cs` 的重复可能是有意代价，取决于 2.8 的依赖方向决策」。 |
| `UI-CONSISTENCY-AUDIT-2026-12-03.md`：23 处视觉不一致 | 本报告不涉及 UI 视觉。 |
| `audit-2026-12-03/03-test-release.md`：测试与发布 | 本报告 2.13 增量：给出 SelfTest 的**精确体积占比（19.2% / 1690KB / 53 文件）**、发布时只剔 2 个文件的事实、以及「方案 A（编译期剔除）vs 方案 B（拆程序集）」的取舍——B 会失去进程内自检能力，因此不推荐。 |
