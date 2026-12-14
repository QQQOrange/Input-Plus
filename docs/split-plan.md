# GestureService / QbarIndex 拆分施工单（第一批 8 个文件）

行号以 commit **`a1f710e`** 为准（该提交只动了 `Modules/HoldDrag/` 六个文件，`GestureService.cs` 与 `QbarIndex.cs` 零改动，所以从 `c0babf1` 起核出来的行号在这两个文件上完全一致）。
**行号随时可能漂移 —— 一旦漂了，按成员名定位，不要按行号硬切。**

**这是一份施工清单，不是已完成项。** 执行者一次切完、中途不编译，最后由 team-lead 统一编译。

---

## 前置事实（不要重新验证，也不要重新讨论）

1. **新增 .cs 不需要改工程文件**：`grep -c '<Compile Include=' src/InputPlus/InputPlus.csproj` = **0** → SDK 默认 glob 收全部 `.cs`。
2. **`ImplicitUsings` 是 `disable`**（`InputPlus.csproj:19`），`Nullable` 是 `enable`（`:18`）。
   → **每个新文件必须自带完整的 `using` 头**。这一条决定了「从 X 到 Y 原样切出」只是**成员搬运**，不是**文件搬运**：新文件必须自己补 `using …` + `namespace InputPlus.UI;`（或 `namespace InputPlus.Core.Qbar;`）+ `public sealed partial class GestureService { … }`（或 `internal static partial class QbarIndex { … }`）+ 一个闭合 `}`。
   → `Nullable` 已由工程打开，新文件**不需要**写 `#nullable enable`。
3. **`GestureService` 已是 `public sealed partial class`**（L35），已有 `GestureService.MiddleMenu.cs`（1294 行，L33 同款声明）这个先例。切完第一批后该类型共 **7 个文件**。
4. **`QbarIndex` 现在是 `internal static class`（L31，非 partial）**，全仓库仅此一处声明。**第一批第一步就是把它改成 `internal static partial class`**；切完共 **4 个文件**。
5. **8 份切口里没有任何 `#region`**；唯一的条件编译是 `#if false`（676）– `#endif`（706），完整落在 `TryShareEngineMouseHook`（667–707）体内，**随它整段走，不许跨文件**。整个 `QbarIndex.cs` 的 `#if`/`#region` 计数都是 **0**。
6. **本批不动**：`QbarIndex.Delete.cs` 那一段（3784–4207，含 `TryDeletePrefix`）、`NativeDeletePrefix` P/Invoke 段（6042–6054）、`GestureService` 的 G.F 采样段（3213–4371）、Win32 段（5675–5716）、两个顶层类型 `WatcherBatch`（6058–6075）与 `FileInfoExtensions`（6077–6085）。

---

## 已裁决（照做，不要重开）

| # | 事项 | 裁决 |
|---|---|---|
| 1 | `Settings()`（L5129，1 行 `=> _host.Settings`） | **留主文件**；`Match.cs` 切口止于 **5128**。22 个调用点里 20 个不在 `Match.cs`，留那儿是纯反向噪声。 |
| 2 | `Attach.cs` 起点 | **649**（带上 `Hook` 的 `///` 649–653）；`#if false` 676–706 随 `TryShareEngineMouseHook` 整段带走。 |
| 3 | `TryRecordChord`(1893) / `AwaitChordPlanned`(1919) / `HandleRecordButton`(2104) | **全归 Chord**。 |
| 4 | 文件名 | **`GestureService.Chord.cs`**，不用 `ChordRecord.cs`。名字一变宽，下一步就会有人往里塞第三个主题。`HandleRecordButton` 的录制语义那一半，写在**文件头注释**里讲清楚。 |
| 5 | `Tap.cs` / `Chord.cs` 边界 | **1666–1786 / 1788–2151**，不再动。 |
| 6 | `State.cs` 终点 | **6040**。`6042–6054`（`// ─── P/Invoke ───` + `NativeDeletePrefix`）**第一批留在主文件**，等做 Delete 段时一起搬去 `Delete.cs`；类尾 `}`（6055）留主文件。 |
| 7 | `InjectStampForTest`(5428) | **留 `Stamps.cs`**（它 90% 的体是写快照文件，只有可见性是测试原因）。 |

另：`MarkRebuildDoneForTest` 声明在 **5888**（5887 是空行），不在 5887。

---

## 施工顺序（有依赖，不要打乱）

| 序 | 文件 | 行数 | 风险 | 为什么排在它这个位置 |
|---|---|---|---|---|
| 1 | `QbarIndex.Stamps.cs` | 352 | 低 | 作者自己用 banner 划的整节，字段与私有方法全在节内，是**唯一一份「切出去不会留半截状态」**的。先用它验证「partial 改完还能编译」这条前提。 |
| 2 | `QbarIndex.TestHooks.cs` | 453 | **最低** | 全部成员没有生产调用点（只有 `SelfTest*.cs` 用），切错也只会自检失败，不会影响运行时。 |
| 3 | `QbarIndex.State.cs` | 150 | 低 | 与 1 同族（落盘状态），但要注意终点是 6040，后面的 P/Invoke 段不许跟进来。 |
| 4 | `GestureService.Overlay.cs` | 544 | 低 | 自成一节，只碰 `_overlayHost` + 几个计时字段，与识别逻辑零耦合。 |
| 5 | `GestureService.Attach.cs` | 313 | 中 | 唯一带条件编译的一份；而且它跨了「无 banner 的类头尾段」+「录制 banner 段」两个区域，切口形状最不规则。 |
| 6 | `GestureService.Tap.cs` | 121 | 中 | 5 个成员、4 个纯函数，体积小；但它是 Chord 的**上游**（Chord 有 2 处调它），必须**先于** Chord 落地。 |
| 7 | `GestureService.Chord.cs` | 364 | 中高 | 与 Tap 是一对强耦合成员，必须紧接 Tap 做完；且 `_chordSwallow` 的**写方全在这里、读方在 hook 入口（主文件）**，是跨文件协议。 |
| 8 | `GestureService.Match.cs` | 573 | 高 | 体积最大（573 行 / 31 个成员）+ 段首 `_keysDown` 字段被 hook 入口跨文件读写。放最后，前 7 份的编译信心已经建立。 |

**行数守恒校验（切完之后必须逐条相等，这是最省事的一道闸）**
- `GestureService.cs` 5716 = 3801（主文件剩余）+ 313 + 121 + 364 + 573 + 544
- `QbarIndex.cs` 6085 = 5130（主文件剩余）+ 352 + 453 + 150

---

## 1. `UI/GestureService.Attach.cs` ← 源 `GestureService.cs` **649–961**（313 行）

**成员**

| 行 | 成员 | 说明 |
|---|---|---|
| **649–653** | （`Hook` 的 `///` 文档） | **必须带上**，从 654 切会丢注释 |
| 654 | `Hook` | `internal KeyboardHook? Hook => _gestureHook;` |
| 667–707 | `TryShareEngineMouseHook()` | **内含 `#if false` 676 – `#endif` 706**，整段带走 |
| 713–722 | `EnsureMouseHook()` | |
| 724–782 | `Attach()` | |
| 784–823 | `InitializeDefaults()` | |
| 825–874 | `AutoImportOnce()` | |
| 876–931 | `Dispose()` | |
| 933 | banner `// ── 录制 ──` | 必须带上 |
| 935–949 | `BeginRecord(Action<MouseGesture> done)` | |
| 951–960 | `CancelRecord()` | |

**切出后主文件剩下**：`1–648`, `962–5716`。

**为什么是这几个成员一组**：它们全是「把手势服务装起来 / 拆下去」的那一层 —— 钩子的持有与安装（`Hook`/`TryShareEngineMouseHook`/`EnsureMouseHook`/`Attach`）、默认值初始化与一次性导入、生命周期收尾（`Dispose`），再加上录制开关（`BeginRecord`/`CancelRecord`）这对**由界面直接调用**的 API；它们彼此之间只有单向调用（`Attach` → `EnsureMouseHook` → `Hook`），对外不依赖识别逻辑里的任何私有状态。

**切完之后要检查什么**

- **条件编译完整性**：新文件里 `grep -c '#if false'` = 1、`grep -c '#endif'` = 1，且 `TryShareEngineMouseHook` 的签名行（667）与它的闭合 `}`（707）都在新文件里 —— 这是本批最容易切错的一处。
- `grep -rn '_gestureHook\|_ownsHook' src/InputPlus/UI/` → 只允许出现在 `GestureService.Attach.cs`。若在别处出现，说明有人在别的 partial 文件里读写这两个私有字段，合法但要记录（这是「钩子只有一个主人」这条不变量的可见化）。
- **962 那条 banner（`钩子入口`）不许带走** —— 它标的是 963 起的那一节（`HoldDragHoldsTrigger` 从 968 开始），不在本切口内。
- ⚠️ **本组在原文件里没有自己的 banner**：全文件第一条 banner 就是 933 的「录制」，649–931 属于类头无 banner 段。所以新文件头**要自己写一条 banner**（比如 `// ── 钩子与生命周期（第一批从 GestureService.cs 切出） ──`），否则新文件读起来是一段无头代码。
- 主文件 1–648 的结尾是 `IsTracking`（644–647）+ 空行 648，切完直接接 962 的 banner，**中间要补一个空行**。

---

## 2. `UI/GestureService.Tap.cs` ← 源 **1666–1786**（121 行）

**成员**

| 行 | 成员 | 说明 |
|---|---|---|
| 1666–1679 | （`TryTap` 的 `///`） | 必须带上 |
| 1680 | `private bool TryTap(int vk, AppSettings, GestureOptions, string app, double px, double py, IntPtr targetWindow)` | `Kind="tap"` 贴边/角 + 按键，**按下即结算** |
| 1718–1722 / 1723 | `private static int ZoneAt(double px, double py)` | 「此刻指针贴着哪个边/角」，无状态 |
| 1728–1732 / 1733 | `internal static bool TapMatches(...)` | 匹配矩阵（纯函数） |
| 1751–1761 / 1762 | `internal static bool TapCandidate(...)` | 按下这一下进不进候选（两种情形） |
| 1771–1774 / 1775 | `internal static bool TapChordMatches(...)` | 「零笔画 + 第二颗键」矩阵（纯函数） |

**切出后主文件剩下**：`1–1665`, `1787–5716`（1787 是 `TryTapChord` 前的空行，留主文件当分隔行，不影响编译）。

**为什么是这几个成员一组**：五个成员都在回答同一个问题 —— **这一下按下，要不要在「按下的那一拍」就结算**（`TryTap`），以及它的判据（`ZoneAt` + 三个纯函数）。`TapCandidate` 的第 ② 种情形（「在等第二颗键」）要用 `TapChordMatches`，所以后者必须同在这里，否则 `TapCandidate` 光为一个纯函数就要跨文件跳。

**切完之后要检查什么**

- `grep -n 'TapMatches(\|TapCandidate(\|TapChordMatches(\|ZoneAt(' src/InputPlus/UI/*.cs` → 除本文件外只允许出现**调用**、不允许出现**声明**。
- ⚠️ **Chord.cs 会反向调用本文件的 2 个成员**：`TryTapChord`(1798) 调 `ZoneAt`(1808) 与 `TapChordMatches`(1811)。也就是说「Tap / Chord 零跨侧连线」这句话**不准确**，真实情况是 **2 条单向连线（Chord → Tap）**，不构成环。已在 §3 记录。
- 本段 `#if`/`#region` 计数 = 0。
- 三个纯函数是 `internal static`，`SelfTest.*` 直接调它们 —— 切文件**不改变可见性**（partial 是类型级），不要顺手改签名。

---

## 3. `UI/GestureService.Chord.cs` ← 源 **1788–2151**（364 行）

**成员（13 个 + 1 条 banner，全部归 Chord）**

| 行 | 成员 | 说明 |
|---|---|---|
| 1788–1797 / 1798 | `TryTapChord(AppSettings, int primaryVk, int chordVk, GestureOptions)` | 零笔画组合，按下第二颗键即执行；写 `_chordSwallow` + `_swallowUpVk` |
| 1833 / 1834 | `TryChord(AppSettings, int primaryVk, int chordVk, GestureOptions)` | 起手距离不足（`Extent < ActivationDistance`）时转 `TryTapChord`(1854) |
| 1886–1892 / 1893 | `TryRecordChord(int vk)` | 录制态的第二颗键 = 记 `_recordChordVk` |
| 1912 | banner `// ── 松手后的组合键等待窗（v1.7.22） ──` | 必须带上 |
| 1914–1918 / 1919 | `AwaitChordPlanned(bool, MouseGesture?, double, double)` | 等待窗流水线第 0 步（表达式体纯函数） |
| 1922–1929 / 1930 | `HasChordTwin(...)` | 有没有同形状带 Chord 的候选 |
| 1942–1948 / 1949 | `WaitChordFor(MouseGesture g)` | 只认勾了 `WaitChordAfterRelease` 的 |
| 1952 / 1953 | `ArmChordWindow(MouseGesture plain, List<Pt>, int vk, string app, double px, double py, double score)` | 挂等待窗（`lock(_chordGate)` 写 `_pendingChord*`） |
| 1975 | `StartChordWait()` | 30ms `DispatcherTimer`（走 `Ui`） |
| 1988 | `OnChordWaitTick(object?, EventArgs)` | 到点 → `FirePendingPlain` |
| 1998 / 1999 | `TryPendingChord(int vk)` | 等待窗里的第二颗键 |
| 2070 / 2071 | `FirePendingPlain(string reason)` | 执行挂着的普通那条 |
| 2092 / 2093 | `DropPendingChord()` | 丢弃等待窗 |
| 2104–2151 | `HandleRecordButton(int vk, bool down)` | 录制入口：先 `TryRecordChord` 吞，否则开一笔录制；抬起只吞组合键 |

**切出后主文件剩下**：`1–1787`, `2152–5716`（2152 空行、2153 `OnWheel` 起属 G.D，不动）。

**为什么是这几个成员一组**：全部是**第二颗键**的语义 —— 按下时的组合判定（`TryChord` / `TryTapChord` / 录制态的 `TryRecordChord`）、松手后的等待窗（`AwaitChordPlanned` → `ArmChordWindow` → `TryPendingChord` / `FirePendingPlain` / `DropPendingChord`），以及它们唯一的调度入口 `HandleRecordButton`。它们共用 `_chordGate` + `_chordWait` + `_pendingChord*` 一整套状态；切一半等于把一次加锁拆到两个文件里，跨文件看锁的临界区是这份方案里最不该制造的东西。

**`HandleRecordButton` 的文件头注释必须写清**（裁决 4）：它一半是录制入口，归这里是因为 `TryRecordChord` 的唯一读者就是它；拆开会让「起手距离以内按的不算组合（那是手抖）」这条规则的两个镜像（`TryChord`(1853) 与 `TryRecordChord`(1905)）分居两个文件。

**切完之后要检查什么**

- `grep -n '_chordSwallow' src/InputPlus/UI/*.cs` → **写**只允许在本文件（`TryTapChord`/`TryChord`/`TryPendingChord`），**读**在主文件的鼠标按键入口。这是继 `_swallowUpVk` 之后第二条跨文件「吞键协议」，必须在 `GestureService.cs` 的字段声明处加一行 `/// 写方见 GestureService.Chord.cs` 注释（**这一行注释要算进主文件剩余的 3801 行里，它会让行数守恒校验差 1 行 —— 施工时先补注释再做守恒校验**）。
- `grep -n 'TryAppleChord'`（防手误）为 0；`grep -n 'DropPendingChord(\|FirePendingPlain('` 的调用方在 `GestureService.cs`（挂起/禁用/新手势接手）与 `TryPendingChord` 内 —— 前者是跨文件调用，合法。
- 确认 `HandleRecordButton` 的 `{`/`}` 覆盖 2104–2151，且 **2152 空行、2153 `OnWheel` 不在新文件里**。
- 本段 `#if`/`#region` 计数 = 0。

---

## 4. `UI/GestureService.Match.cs` ← 源 **4556–5128**（573 行）

**成员（31 个，含一条 banner）**

| 行 | 成员 | 行 | 成员 |
|---|---|---|---|
| 4556 | banner `多步 / 贴边 / 双击角落（v1.5.0）` | 4930 | `IsEdgeDoubleTap` |
| 4560 | `_keysDown`（字段） | 4947 | `NearestCorner` |
| 4562 | `IsModifierVk` | 4961 | `CornerCandidateFor` |
| 4565 | `ComboText` | 4964 | `AppMatches` |
| 4598 | `OnKeySeen` | 4998 | `IsTargetDisabled` |
| 4630 | `CloseStepLocked` | 5009 | `SameApp` |
| 4686 | `ScopeRank` | 5019 | `CornerCandidate` |
| 4699 | `MatchWithScope` | 5026 | `CornerAt` |
| 4766 | `PreferHigherScope` | 5032 | `CornerIn` |
| 4780 | `ScopeTieEpsilon` | 5057 | `EdgeAt` |
| 4788 | `TemplateDistance` | 5063 | `EdgeIn` |
| 4804 | `StepDistance` | 5080 | `ShellClasses` |
| 4860 | `PickSteps` | 5085 | `ResolveTarget` |
| 4887 | `PickEdge` | 5108 | `ResolveTargetForTest` |
| 4911 | `HugsEdge` | 5112 | `ExeOfWindow` |
| | | 5127 | `ForegroundExe` |

**`Settings()`(5129) 不在这里**（裁决 1）—— 切口止于 5128。

**切出后主文件剩下**：`1–4555`, `5129–5716`。

**为什么是这几个成员一组**：这一整节是作者自己用 banner 划出来的「多步 / 贴边 / 双击角落」，也就是**打分与候选筛选**那一层 —— 距离（`TemplateDistance`/`StepDistance`）、作用域（`ScopeRank`/`PreferHigherScope`/`MatchWithScope`）、挑步数/贴边（`PickSteps`/`PickEdge`/`HugsEdge`）、落点在哪个角（`Corner*`/`Edge*`）、是不是同一个程序（`AppMatches`/`SameApp`/`ShellClasses`）、以及解析目标窗口（`ResolveTarget*`/`ExeOfWindow`/`ForegroundExe`）。它们之间是密集互调，对外只有少数几个入口，整节搬是唯一不制造碎片的切法。

**切完之后要检查什么**

- `grep -n 'Settings()' src/InputPlus/UI/GestureService.Match.cs` → 必须 **0 命中**（若不为 0，说明切口错了或 `Settings()` 被误搬）。
- **反向调用检查**：`grep -nE '\b(MatchWithScope|PickSteps|PickEdge|AppMatches|ResolveTarget|ShellClasses)\(' src/InputPlus/UI/GestureService.Overlay.cs` → 必须 **0 命中**。`Overlay.cs` 只该调 `HoldOverlay`/`SettleOverlay`/`HideOverlay` 那一族，一旦它开始调打分函数，说明两节本来就该在一起，切法是错的。
- `_keysDown`(4560) 在本段声明、在**主文件**的按键入口读写 → 跨文件字段，合法，但要在字段旁加一行指向 `Match.cs` 的注释。
- `IsTargetDisabled`(4998) 与 `ForegroundExe`(5127) 有自检调用方（`SelfTest.*`），确认它们仍是原可见性。
- 本段 `#if`/`#region` 计数 = 0。

---

## 5. `UI/GestureService.Overlay.cs` ← 源 **5131–5674**（544 行）

**成员（27 个，含一条 banner）**

| 行 | 成员 | 行 | 成员 |
|---|---|---|---|
| 5131 | banner `覆盖层` | 5365 | `ExpireStrokeOnHold` |
| 5133 | `Ui(Action)` | 5393 | `UnrecognizedHoldMs` |
| 5145 | `EnsureOverlayHost` | 5413 | `HoldTimeoutLingerMs` |
| 5199 | `ArmOverlayIdle` | 5425 | `SettleOverlay` |
| 5203 | `CloseIdleOverlay` | 5480 | `ArmTrailWatchdog` |
| 5233 | `ShowLabelOnly` | 5500 | `OnTrailWatchdog` |
| 5242 | `ShowTimeoutDot` | 5508 | `ClearTrailAtUp` |
| 5262 | `ShowToast` | 5532 | `BeginStrokeVisual` |
| 5274 | `ShowLabel` | 5561 | `HideOverlayFading` |
| 5317 | `LabelHoldMs` | 5596 | `OnFadeDone` |
| 5326 | `ShowHoldTimeout` | 5608 | `HideOverlay` |
| 5346 | `ShowGrayFlash` | 5643 | `OnLinger` |
| | | 5657 | `OnRaiseTick` |
| | | 5664–5670 | `HoldOverlay` |
| | | 5673 | `OverlayHoldActive` |

**切出后主文件剩下**：`1–5130`, `5675–5716`。

**为什么是这几个成员一组**：整条 banner 段，回答的全是**画什么、留多久、什么时候淡出**。它们只碰 `_overlayHost` 与几个计时字段（`_overlayIdle`/`_trailWatchdog`/`_raiseTick` 一类），与识别逻辑零耦合；`HoldOverlay`/`OverlayHoldActive` 是这一节对外的两个出口。

**切完之后要检查什么**

- `grep -n 'HoldOverlay(\|OverlayHoldActive(' src/InputPlus/UI/*.cs` → 调用方应只有 `Chord.cs`（`ArmChordWindow` 1970）与主文件采样段；声明只在本文件。
- `grep -n 'HideOverlay(' src/InputPlus/UI/*.cs` → `Attach.cs` 的 `CancelRecord`(959) 会调它 → **Attach.cs → Overlay.cs 单向连线**，预期存在，别当成错误。
- `BeginStrokeVisual`(5532) 的调用方是 `HandleRecordButton`（现在在 `Chord.cs`）与主文件采样段 → **Chord.cs → Overlay.cs 单向连线**，同样预期存在。
- `StartPoll` **不在本段**（它在 G.F 采样段、留主文件），所以 `HandleRecordButton` 切到 Chord.cs 后是「Chord → 主文件」+「Chord → Overlay」两条对外连线 —— 施工后 `Chord.cs` 的 using 头要够用（`System.Windows.Threading` 给 `DispatcherTimer`，`List<>` 给 `_points`）。
- **banner 5675（`Win32`）与 `POINT`(5678) 不属于本文件** —— 切口止于 5674。

---

## 6. `Core/Qbar/QbarIndex.Stamps.cs` ← 源 **5086–5437**（352 行）

**成员**

| 行 | 成员 | 行 | 成员 |
|---|---|---|---|
| 5086 | banner `目录快照（覆盖"程序没运行期间"的增删）` | 5143 | `WriteDirStamps` |
| 5095 | `MaxDirStamps`（`const`） | 5183 | `ReadDirStamps` |
| 5098 | `MaxStampDiffDirs` | 5201 | `CalibrateFromStamps(token)` |
| 5100 | `_stampSink`（字段） | 5215–5391 | `CalibrateFromStamps(token, generation)`（**177 行**） |
| 5102 | `_stampStatus`（字段） | 5393 | `RootOf` |
| 5104 | `StampStatus`（属性） | 5405 | `CountChildren` |
| 5107 | `StampsPathFor` | 5411–5417 | 嵌套 `DirStampFile` |
| 5110 | `DirMtimeTicks` | 5419–5423 | 嵌套 `DirStamp` |
| 5116 | `ProbeDir` | 5425 | `StampJson` |
| 5130 | `NoteStamp` | 5427–5436 | `InjectStampForTest`（裁决 7：留这里） |
| 5138 | `EnsureStampSink` | | |
| 5141 | `DropStampSink` | | |

**切出后主文件剩下**：`1–5085`, `5438–6085`（下两步会继续切）。

**为什么是这几个成员一组**：banner 整节 = 快照文件的读、写、校准，加两个只在这里出现的嵌套类型（`DirStampFile`/`DirStamp`）。`CalibrateFromStamps` 两个重载占本节一半，而它读的每个字段（`_stampSink`/`_stampStatus`/`StampJson`）都只在本节出现 —— 这是三份 QbarIndex 切口里唯一一个**真内聚、切出去不留半截状态**的。

**切完之后要检查什么**

- 切口必须从 **5086** 起：`MaxDirStamps` 的注释在 5088–5094，从 5095 切会丢注释 + 丢 banner。
- `_stampSink`/`_stampStatus` 在别处是否有读写：`grep -n '_stampSink\|_stampStatus' src/InputPlus/Core/Qbar/QbarIndex.cs` → 只应出现在本区间内（若出现 5100 之前的声明行，说明字段声明不在段内，切口要上移）。
- `InjectStampForTest`(5428) **必须留在本文件**：它调 `ReadDirStamps`(5183) 与 `StampsPathFor`(5107)，两个都是本文件成员。
- 两个嵌套类型 `DirStampFile`/`DirStamp` 是 `public`/`private` 混合，切文件后**可见性一个都不许改** —— `DirStampFile` 里 `public Dictionary<string, DirStamp> Dirs` 是 JSON 序列化的目标属性，改成 `internal` 反射序列化照样跑得通（`System.Text.Json` 不看访问修饰符），但**会改变自检里的可访问性**，没必要动。

---

## 7. `Core/Qbar/QbarIndex.TestHooks.cs` ← 源 **5438–5890**（453 行）

**成员（34 个 + 2 条 banner）**

banner 5438「测试钩子」/ banner 5753「自检专用 seam（只包真实字段与真实方法，不复制逻辑）」；
`IsSelfTestProcess`(5441) / `PublishForTest`(5456–5543) / `IsFixtureDir`(5545) / `FixtureDirCountForTest`(5563) / `CleanupFixtureDirsForTest`(5569) / `OnWatcherBatchForTest`(5616) / `UpsertForTest`(5619) / `DeleteForTest`(5622) / `DeletePrefixForTest`(5625) / `PrefixRetriesPendingForTest`(5628) / `SetDeleteFaultForTest`(5634) / `ReplayForTest`(5643) / `ResetForTest`(5680–5751) / `NewScanRoundForTest`(5764) / `RecordScanRootResultForTest`(5766) / `IsRoundCancelledForTest`(5781) / `IsRoundStaleForTest`(5784) / `CurrentGenerationForTest`(5796) / `ResetScanCountersKeepsRoundFlagForTest`(5799) / `ReleaseStartingIfOrphanedForTest`(5813) / `StartingForTest`(5820) / `ClaimWorkerSlotForTest`(5823) / `ReleaseWorkerSlotForTest`(5835) / `ClaimWorkerSlotRealForTest`(5838) / `CurrentTokenForTest`(5846) / `AbandonWorkerSlotForTest`(5850) / `WorkerSlotHeldForTest`(5856) / `WorkerSlotGenerationForTest`(5859) / `RequestRebuildForTest`(5865) / `QuiesceWriterForTest`(5871) / `MarkRebuildDoneForTest`(**5888–5890**)。

**切出后主文件剩下**：`1–5085`（若先做了 §6 则是 1–5085 情形不变）, `5891–6085`。

**为什么是这几个成员一组**：判据只有一条 —— **方法名以 `ForTest` 结尾，或者是 `IsSelfTestProcess` / `PublishForTest` 这类只为自检存在的 seam**。它们没有任何生产调用点（只有 `SelfTest*.cs` 调），所以整块搬出去对运行时行为零影响；作者还专门写了 banner 说明「只包真实字段与真实方法，不复制逻辑」，搬家不破坏这条不变量。

**切完之后要检查什么**

- `grep -rn 'ForTest' src/InputPlus --include=*.cs -l` → 调用方全部应是 `SelfTest*.cs`；若某个生产文件调了某个 `*ForTest`，那是既有的设计问题，**记录，不在本批修**。
- `MarkRebuildDoneForTest` 的声明行是 **5888**（5887 空行），切口 5890 = 它的闭合 `}`。**5891 是 State 段的 banner**，不许带进来。
- 本段是唯一会因 `IncludeDiagnostics=false` 被 `Compile Remove="SelfTest*.cs"` 影响的邻域 —— 但本文件名是 `QbarIndex.TestHooks.cs`，**不匹配 `SelfTest*.cs` 通配**，所以最小发布形态下这些 seam 仍会编译进来（它们只依赖真实字段，能编译）。**不要给它改名成 `SelfTest.*.cs`**，改名会让最小发布形态编译失败（那些 seam 被移除、而 `QbarIndex` 里的调用方还在）。

---

## 8. `Core/Qbar/QbarIndex.State.cs` ← 源 **5891–6040**（150 行）

**成员**

| 行 | 成员 |
|---|---|
| 5891 | banner `落盘状态` |
| 5893–5902 | 嵌套 `IndexState` |
| 5904 | `StateJson` |
| 5906–5918 | `ReadState` |
| 5920–5931 | `WriteState` |
| 5933–5941 | `SameRoots` |
| 5943 | `TryClearIndex()` |
| 5945–5978 | `HasIndexArtifacts` |
| 5980–6028 | `TryClearIndex(string)` |
| 6030–6040 | `DeleteLegacySnapshot`（注释在 6030，声明 6031） |

**切出后主文件剩下**：`1–5085`, `6041–6085`（6041 空行 / 6042–6054 P/Invoke 段 / 6055 类尾 `}` / 6058–6075 `WatcherBatch` / 6077–6085 `FileInfoExtensions`）。

**为什么是这几个成员一组**：`index.json` 的读写、根集合比较、两种 `TryClearIndex`（全清 / 按根清）、旧快照清理 —— 全是**落盘状态这一件事**，共用 `IndexState`/`StateJson`/`LegacyDir` 三样东西。

**切完之后要检查什么**

- **终点必须是 6040**（裁决 6）：`// ─── P/Invoke ───`(6042) + `NativeDeletePrefix`(6052–6054) **留在主文件**，等做 Delete 段时跟 `TryDeletePrefix` 一起进 `Delete.cs`。理由不要让后来人猜 —— 在 `NativeDeletePrefix` 上方补一行注释：`// 第一批拆分时故意留在主文件：唯一调用点 TryDeletePrefix 属下一批的 Delete 段。`
- **类尾 `}`(6055) 留主文件 —— 主文件不需要额外补任何花括号。** 因为主文件保留下来的区间是 `1–5085` + `6041–6085`，这一段里同时含类开头（32）与类闭合（6055），拼起来就是完整的一个类体。**本批没有一处需要「补字符」，全部是整段搬运 + 每个新文件补自己的 `using` / `namespace` / 类声明 / 闭合 `}`**（见「前置事实」第 2 条）。
- `grep -n 'IndexState' src/InputPlus --include=*.cs` → 只应命中本文件成员 + 主文件；`IndexState` 是 `private sealed class`，partial 下跨文件可见，不要改成 `internal`。
- `TryClearIndex` 的两个重载都在本文件，且都 `internal static`（外部 `QbarSettingsView` / 自检会调）→ 可见性不动。

---

## 全案收尾校验（8 份全部切完后跑一遍，不需要编译）

1. **行数守恒**：`GestureService.cs` = 3801 + 313 + 121 + 364 + 573 + 544 = 5716；`QbarIndex.cs` = 5130 + 352 + 453 + 150 = 6085。（若按 §3 的要求在主文件补了 `_chordSwallow` 的注释行、按 §8 补了 `NativeDeletePrefix` 的注释行，则主文件 3801 → 3803、5130 → 5131，等式相应 +2 / +1，`Math` 要对上。）
2. **partial 声明数**：`grep -c 'partial class GestureService' src/InputPlus/UI/*.cs` → **7**；`grep -c 'partial class QbarIndex' src/InputPlus/Core/Qbar/*.cs` → **4**。
3. **工程文件零改动**：`git diff --stat src/InputPlus/InputPlus.csproj` → 空。
4. **命名空间/using 完整性**：每个新文件都以 `using …;` 起、含 `namespace InputPlus.UI;`（或 `namespace InputPlus.Core.Qbar;`）—— 因为 `ImplicitUsings=disable`，漏一个 `using System.Collections.Generic;` 就是 20 个 `List<>` 报错。
5. **条件编译**：`grep -rc '#if false' src/InputPlus/UI/` → 总数仍为 1（在 `GestureService.Attach.cs`）。
6. **`Settings()` 唯一性**：`grep -rn 'private AppSettings Settings()' src/InputPlus/UI/` → **1 命中，在 `GestureService.cs`**。
7. **锁协议未拆分**：`grep -c '_gate' 每个新文件` → `Tap.cs`/`Chord.cs`/`Match.cs` 有，`Overlay.cs`/`Attach.cs` 应极少或为 0；`_chordGate` **只允许出现在 `Chord.cs`**（若在别的文件出现，说明等待窗那一节被切断了）。

---

## 已知代价（给未来的人看，不是给现在的 reviewer 看）

`GestureService.MiddleMenu.cs` 已经让「**吞键配对是否完整**」这件事需要跨两个文件核对（`_middleTap` 在中键菜单文件里，`_swallowUpVk` 在类头/钩子入口）。第一批切完之后：

- `GestureService` 从 **2 个文件 → 7 个文件**，同类型内跨文件核对的组合数从 **1 对 → C(7,2)=21 对**
- `QbarIndex` 从 **1 个文件 → 4 个文件**，从 **0 对 → C(4,2)=6 对**
- 两个类型合计 **27 对**；全案（15 个文件）跑完是 **C(15,2)=105 对**

「吞键协议」这一类不变量在第一批之后会横跨 **4 个文件**（主文件钩子入口 / `Tap.cs` 的 `_swallowUpVk` 写方 / `Chord.cs` 的 `_chordSwallow` 写方 / `MiddleMenu.cs` 的配对读方）。**这不是 bug，是拆分的直接代价**，唯一的缓解办法是把协议写成字段旁的注释 —— 本单里已经逐条要求在字段旁补注释，就是为了把「105 对」里最关键的几条压回「一眼可见」。

---

## `QbarIndex` 的假拆分警告（请不要有人以为拆完就安全了）

`QbarIndex` 是 **「假拆分」的教科书场景**：

- **67 个可变静态字段** + **4 个可变 `static readonly` 集合** + **1 个可变静态属性**（`NotifySink`，L4674）
- 284 个静态成员（157 方法 / 34 属性 / 93 字段），17 个 `const`，13 个 `static readonly`
- **25 个外部文件**直接调 `QbarIndex.*`（`App.xaml.cs`、`QbarIndexWatcher.cs`、`QbarProviders.cs`、`QbarTantivyBackend.cs`、`Core/QbarSearchCli.cs`、`SelfTest.Qbar*` 系列 8 个、`UI/Windows/QbarWindow.xaml.cs`、`UI/Views/QbarSettingsView.xaml.cs`、`UI/ExitGuard.cs` 等）

**`partial` 是类型级、不是文件级 —— 对静态可变状态零隔离。** 切出去的任何一段看到的都是同一块可写内存，同一把锁，同一个 `_generation`。所以：

> **拆 `QbarIndex` 只为阅读（把 6085 行切成能一屏看懂的几节），不为解耦。**
> 它没有降低任何并发风险、没有缩小任何不变量范围、没有减少任何跨文件协议。
> 如果将来有人要做「索引并发正确性」的审查，**必须仍然把 4 个文件当成 1 个文件读**。

真正的解耦只有两条路（都不在本批范围内，写在这里是为了防止「拆完就安全了」的错觉）：
1. 把静态状态收进一个显式的 `IndexStore` 实例（67 个静态字段 → 1 个对象），这要改 25 个外部调用点；
2. 从静态类改成「实例 + 明确生命周期」，由 `QbarIndexWatcher` 持有。

在那之前，这份拆分唯一兑现的收益是：**看「目录快照」的人不用滚过 4000 行「写入」代码**。
