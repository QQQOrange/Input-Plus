# GestureService / QbarIndex 拆分施工单（第二批 10 个文件）

行号以 **HEAD `68c300f`**（第一批 `3cd82c1` 之后）的磁盘文件为准。**行号随时可能漂移 —— 一旦漂了，按成员名定位，不要按行号硬切。**

**这是一份施工清单，不是已完成项。** 执行者按「施工顺序」切完，中途只在两个检查点编译（见「施工顺序」表后那段），最后由 team-lead 统一编译。

两个类型现在的形状（实测 `wc -l`）：

| 类型 | 文件 | 行数 |
|---|---|---|
| `GestureService`（`public sealed partial class`） | `UI/GestureService.cs`（主）| 3801 |
| | `GestureService.MiddleMenu.cs` | 1294 |
| | `GestureService.Match.cs` | 608 |
| | `GestureService.Overlay.cs` | 577 |
| | `GestureService.Chord.cs` | 412 |
| | `GestureService.Attach.cs` | 350 |
| | `GestureService.Tap.cs` | 158 |
| `QbarIndex`（`internal static partial class`） | `Core/Qbar/QbarIndex.cs`（主）| 5130 |
| | `QbarIndex.TestHooks.cs` | 478 |
| | `QbarIndex.Stamps.cs` | 377 |
| | `QbarIndex.State.cs` | 175 |

---

## 前置事实（不要重新验证，也不要重新讨论）

1. **新增 .cs 不需要改工程文件**：`grep -c '<Compile Include=' src/InputPlus/InputPlus.csproj` = **0**。
2. **`ImplicitUsings` 是 `disable`**（`src/InputPlus/InputPlus.csproj:19`），`Nullable` 是 `enable`（`:18`）。→ 每个新文件必须自带完整 `using` 头 + `namespace` + 部分类声明 + 闭合 `}`。「原样切出」只对**成员**成立，不对**文件**成立。做法固定：把主文件从第 1 行到 `namespace` 那一行整块复制（**`GestureService.cs:1–21`**：19 条 using + namespace；**`QbarIndex.cs:1–10`**：8 条 using + namespace），再写一段文件级 `<summary>`，再写 `public sealed partial class GestureService` / `internal static partial class QbarIndex`，最后补一个 `}`。
3. **`partial` 对静态可变状态零隔离**。本批 6 份 QbarIndex 切口里，每一份读写的字段**同时也在别的份里读写**（实测：Lifecycle 21 个跨 / Build 42 个跨 / Write 30 个跨 / Heal 16 个跨 / Delete 9 个跨 / Api 8 个跨 —— **跨文件比例 100%，没有一份有自己的私有状态**）。拆它**只为阅读，不为解耦**。
4. **最硬的边界是锁，不是函数。** 本批全部 10 份切口都已逐条核对「没有任何一个 `lock { }` 块跨切口」：见每份的「锁」一行。凡是 `lock` 会跨文件的切法，本单里已经否掉了（见「已裁决」）。
5. **行号必须自下而上切**（同文件内先切行号最高的那段）。「风险顺序」与「实际动刀顺序」是两张表，**后者才是动手顺序**，两者不一致的地方已用 ⚠ 标出。
6. **行数守恒**分两个口径，别混：**区间行数**（加起来必须精确等于原文件行数）与**文件总行数**（还要加每个新文件的头，第一批实测头开销 25–48 行）。
7. **`<Compile Remove="SelfTest*.cs" />`**（`InputPlus.csproj:167`）→ **新文件名一律不许以 `SelfTest` 开头**。本批 10 个名字都不匹配这个通配。
8. **`#if` / `#region`**：全仓 `#if` 只剩 1 处（`GestureService.Attach.cs` 的 `#if false`），`#region` 是 **0** 处（两个类型 11 个文件全部实测）。**本批 10 份切口里 `#if`/`#region` 计数全是 0**，不会引入新的条件编译跨界。
9. **`QbarIndex.cs` 的类尾 `}` 在 5100**，`5101–5130` 是两个顶层类型 `WatcherBatch`(5102–5120) 与 `FileInfoExtensions`(5122–5130)。主文件切完之后**同时保留类开头（31）与类闭合（5100）**，不需要补任何花括号。
10. **本批实测的行号锚点**（和第一批施工单里的旧行号差一个常数：`GestureService` 上方被切走 313+121+364=798 行，`QbarIndex` 上方被切走 955 行）：
    - `GestureService` 的 banner：`649 钩子入口`、`2222 沿边再走一步`、`2415 采样与收尾`、`3574 查询`、`3760 Win32`（**只剩 5 条**，第一批切走了「录制」与「覆盖层」两条）
    - `QbarIndex` 的 banner：`1360 生命周期`、`1899 后台建索引`、`2749 写入`、`3861 按目录前缀删除`、`4588 查询`、`4628 统计/状态`、`4802 校准/watcher`、`5087 P/Invoke`（**8 条**）
11. **「6 段」这个名字和实际代码不对应**（重要，见下节 §0）：`Heal` 与 `Api` **没有自己的 banner**。`ReopenAndReplayLocked` 在「写入」banner 的末尾，`Flush/Delete/Upsert/Apply*` 全在「按目录前缀删除」这条 banner 底下。本单按**实际代码**定切口，不按名字硬套。

---

## §0 与第一批施工单记载不一致的地方（先看这一节）

下面是我按当前磁盘文件重新数出来的，凡是和第一批施工单/任务书写的不同，以本单为准：

| # | 第一批/任务书写的 | 实测 | 影响 |
|---|---|---|---|
| 1 | `GestureService._gate`「被 7 段引用 **55** 次」 | `_gate` 全仓 **69** 处 / 7 个文件：主 43、`MiddleMenu` 11、`Chord` 10、`Attach` 2、`Match` 2、`Tap` 1、`Overlay` 0；`lock (_gate)` 语句在**主文件 37 处** | 只是口径差（第一批量的大概是"段"而不是"文件"）。**结论不变：它是最硬的边界** |
| 2 | `QbarIndex.WriteGate`「被 7 段引用 **43** 次」 | `WriteGate` 全仓 **48** 处 / 4 个文件：主 34、`TestHooks` 9、`State` 4、`SelfTest.Qbar.RebuildOpen.cs` 1；`lock (WriteGate)` 语句 **15 处** | 同上。**15 个临界区已逐个核过：没有一个跨切口** |
| 3 | 「全仓库 **25** 个外部文件直接调 `QbarIndex.*`」 | 非 partial 文件 **24** 个；把 `QbarIndexWatcher.cs`（4 处）算进来才是 25 | 不影响结论 |
| 4 | 「**67** 个可变静态字段」 | 头部 `1–1359` 里 **70 条字段声明行**（含 6 条 `static readonly`、8 处 `volatile`、若干条多名字声明行如 `_pendingChordX, _pendingChordY, …`） | 不影响结论，**切完仍然"4 份变 10 份、状态还是那一坨"** |
| 5 | 「`QbarIndex` 剩 6 段：Lifecycle / Build / Write / Heal / Delete / Api」 | 实际 banner 只有 8 条，`Heal`/`Api` **不是** banner（见前置事实 11）。真正的段落是：生命周期 1360–1898、后台建索引 1899–2748、写入 2749–3319 + 自愈 3320–3770、删除 3771–4201 + P/Invoke 5087–5099、对外 API 4203–4586、查询/统计/校准 4587–5086 | 本单切成 6 份，但**边界由代码决定**，其中 Delete 是"两段并一份" |
| 6 | 「P/Invoke 段 6042–6054、类尾 `}` 6055」 | 现在 **P/Invoke 段 5087–5099、类尾 `}` 5100** | 已经按当前行号重算 |
| 7 | 「G.F 采样段 原 3213–4371」 | 现在 **2415–3573**（上方被切走 798 行） | 已重算；本批把它按作者 banner 拆成 3 份（见裁决 3） |

---

## 已裁决（照做，不要重开）

| # | 事项 | 裁决 |
|---|---|---|
| 1 | `QbarIndex` 的 Write 与 Heal 是否合并 | **不合并。** 两者确有**双向**函数调用（Write→Heal：`FlushBatch`(3100)/`CommitLocked`(3283) 调 `ReopenAndReplayLocked`；Heal→Write：`NoteHeal`(3030)/`CountDroppedLocked`(2980)），但**每个方向只有 2 个调用点、且没有任何 `lock` 块跨界**（Heal 段 `lock (WriteGate)` 计数 = **0**，全部由调用方持锁）。合并会得到 1022 行一份，正是这条拆分要消灭的那种文件。 |
| 2 | Delete 是否包含 `NativeDeletePrefix` P/Invoke（5087–5099） | **包含。** 第一批明确交接（`QbarIndex.State.cs:19` 的注释就写着"切口止于 6040，紧跟其后的 P/Invoke 与 `NativeDeletePrefix` 留给下一批"），且作者在 5089–5096 自己写明"它只有 `TryDeletePrefix` 一个调用点，放这里读到前缀删除的人在同一屏能看到 ABI 边界"。→ Delete.cs 是**两段并一份**：`3771–4201` + `5087–5099`。 |
| 3 | `GestureService` 的「采样与收尾」1159 行是否照 banner 一份切走 | **切成 3 份**（`Sample` 2415–2823 / `Preview` 2824–3088 / `Finish` 3090–3573）。理由：1159 行是第一批最大份（573）的 2 倍，且 **2824 是作者自己划的第二条 banner**（`/* ── G1/G2：后台预判 ──`），不是我们造的边界。 |
| 4 | `GestureService` 的「查询」段（3574–3755，182 行）切不切 | **切。** 它是本批**唯一零状态**的份（`_` 字段使用数 = **0**，只通过参数与 `Settings()` 拿数据），和第一批 `Match.cs` 同性质。切完主文件里**不再有任何一行识别/打分代码**。 |
| 5 | `GestureService` 的「钩子入口」（649–2414，1766 行）是否再切 | **不切。** 见下面「为什么不再切钩子入口」（这是任务书第 1 条第 2 问的答案）。 |
| 6 | 「沿边再走一步」段（2222–2414，193 行）是否单独成文件 | **不切。** 它 11 个成员里有 22 个字段，**全部跨文件**；更硬的是它被 `SampleEdgeZone`(2059) 与 `TryFireCornerOnLeave`(2148) 从上面那节直接调，`OnButtonCore`(1165) 又调 `BorrowCorner` —— 单独成文件只会多出 3 条反向连线，换来 193 行的"看起来小一点"。 |
| 7 | 热键段（1509–1634，126 行）是否本批切 | **本批不切，记为第三批第一优先候选。** 实测它只用 4 个字段（`_host` 2/12、`_hotWatch` 4/1、`_hotkeySource` 4/1、`_suspended` 1/4）—— **两个近独占**，是本文件里除 Query 外耦合最低的一段。本批不切只为控制批量（本批已 10 份、两个编译检查点）。 |
| 8 | `QbarIndex` 的类头（1–1359，1359 行）是否切 | **不切。** 70 个字段与读它们的纯判据（`ShouldHealOnAddFailure`/`ReplayBooked`/`HealLogDue`… 399–937）**交错声明**；切开后"字段在一份、判据在另一份"，并发审查要开两个文件对照，比现在更难。 |
| 9 | `QbarIndex` 的「查询/统计·状态/校准·watcher」（4587–5086，500 行）是否切 | **不切，全部留主文件。** ① 「查询」40 行独不成文件；② 「统计/状态」9 个成员是"读字段拼字符串"（`Describe`/`DescribeSummary`/`LoadStats`），和类头那 1359 行的属性表是同一件事，切走等于把"状态怎么读"分两处；③ 「校准/watcher」里 `StartWatchers` 持有 `FileSystemWatcher`、`OnWatcherBatch` 是 `QbarIndexWatcher` 的回调目标，它和 `QbarIndexWatcher.cs`（753 行）是一对，留在主文件才看得到这条外部契约。 |
| 10 | `Settings()`（`GestureService.cs:3758`，1 行） | **留主文件**（承第一批裁决 1）。`Query` 切口止于 **3755**，3756–3757 两个空行留主文件当分隔。 |
| 11 | Delete 是否跨 banner（3771 起于 `TryDeletePaths`，在「写入」banner 内） | **跨，故意跨。** `TryDeletePaths`(3784)/`QueueRetryDelete`(3817)/`DrainRetryDeletes`(3852) 与后面的前缀三兄弟是同一件事的两半（`_retryDeletes` 与 `_retryPrefixes` 成对）。把"删不掉的那条路径怎么排队重试"留在写入文件里，才是真正的不内聚。 |
| 12 | 新文件名 | 见「施工顺序」表的 `文件名` 列。命名规则：**一个文件只放一个动词/一个主题**，括号里不许出现"以及"。 |
| 13 | `GestureService.cs:2417` 那行孤立的 `<summary>丢掉当前这一笔…</summary>` | **随切口搬走，本批不删不改。** 它是 `ResetActive` 的旧文档残留，现在叠在 `MaybeDismissShell` 的两段 summary 上面（**已登记为缺陷 D1**，下一批删）。本批动它会破坏"纯搬运"这条纪律和行数守恒。 |

### 为什么不再切「钩子入口」（任务书第 1 条第 2 问的答案）

`GestureService.cs` 的 649–2414 是 1766 行，内部有三块：`OnButton/OnButtonCore/OnWheel`（890–1494）、热键与目标窗口（1501–1634）、采样环与边角采样（1674–2214）。

**结论：不再切。** 三条理由，都是实测的：

1. **它不是一个"大文件"，是一个协议。** `OnButton`(890) 用 `Monitor.TryEnter(_gate, 20)` 抢锁（901），抢不到就放行原事件 —— 这个 20ms 和"钩子线程不许等界面线程"绑在一起，而 `OnButtonCore`(917–1354) 里 9 处 `lock (_gate)` 全是同线程重入。把 `OnButton` 与 `OnButtonCore` 分到两个文件，等于把"抢锁 → 重入 → 记账"这条链断开，而它正是这个文件最需要一眼看全的东西。
2. **吞键/补发账本有 5 个写方，其中 3 个在这段里。** 实测 `_swallowUpVk` 全仓 5 个文件 26 处（主 17、`MiddleMenu` 4、`Chord` 3、`Overlay` 1、`Tap` 1），`_replayClickOnUpVk` 主 7 处。这一段是这些账的**唯一生产方**，切走 `OnWheel` 就会让"一次滚轮手势吞了什么、补发什么"横跨两个文件，而它换来的只是 140 行的减少。
3. **收益已经拿完了。** 第一批 + 本批之后，主文件里**不再有任何打分、候选、预处理、收尾、执行、查询代码**；剩下的 2460 行是"状态声明 + 钩子入口 + 边角采样 + Settings/Win32"。剩下的体积是**协议本身的复杂度**，再切就是造碎片。

---

## 施工顺序（风险顺序：先建立信心）

| 序 | 文件名 | 源 | 区间行数 | 风险 | 为什么排在这 |
|---|---|---|---|---|---|
| 1 | `Core/Qbar/QbarIndex.Delete.cs`（**只放 P/Invoke 那 13 行**） | `QbarIndex.cs` 5087–5099 | 13 | **最低** | 先用最小的一段演练本批唯一的"两段并一份"操作。切完全仓 `NativeDeletePrefix` 只应剩 1 处声明，肉眼可验。 |
| 2 | `UI/GestureService.Query.cs` | `GestureService.cs` 3574–3755 | 182 | 低 | 唯一零状态份（0 个字段），切错只可能"切多/切少"，不会有协议问题。先验证"新文件补 using 头 + partial 能编译"。 |
| 3 | `Core/Qbar/QbarIndex.Api.cs` | `QbarIndex.cs` 4203–4586 | 384 | 低 | 12 个成员全是"入口 + 拿锁 + 调 Locked 版"，5 个 `lock` 都是单行/三行块，边界肉眼可分。 |
| 4 | `Core/Qbar/QbarIndex.Build.cs` | `QbarIndex.cs` 1899–2748 | 850 | 中低 | 最大的一份，但**最机械**：单段连续、只有 1 个 `lock (WriteGate)`、7 个成员边界全在空行上。体积大不等于风险大，放在信心建立之后一次做完。 |
| 5 | `Core/Qbar/QbarIndex.Heal.cs` | `QbarIndex.cs` 3320–3770 | 451 | 中低 | `lock` 计数 = 0（全由调用方持锁），切错不会破坏临界区；但它是全文件注释密度最高的一段，容易切丢 `///`。 |
| 6 | `UI/GestureService.Preview.cs` | `GestureService.cs` 2824–3089 | 266 | 中 | 唯一带后台线程 + `Ui()` 回调的份；`_previewBusy` 是它唯一的私有字段。验证"线程池闭包跨文件仍能编译"。 |
| 7 | `Core/Qbar/QbarIndex.Write.cs` | `QbarIndex.cs` 2749–3319 | 571 | 中高 | 30 个跨文件字段、2 个 `lock (WriteGate)`；`FlushBatch`(3055)/`CommitLocked`(3226) 是全部写路径的咽喉。 |
| 8 | `Core/Qbar/QbarIndex.Lifecycle.cs` | `QbarIndex.cs` 1360–1898 | 539 | 高 | **7 个锁（`Gate` 5 + `WriteGate` 2）**，是全仓锁密度最高的一段；`_started/_starting/_startedGeneration` 三兄弟的释放顺序错了只会在关机时炸。 |
| 9 | `UI/GestureService.Sample.cs` | `GestureService.cs` 2415–2823 | 409 | 高 | 7 个 `lock (_gate)`、35 个跨文件字段、8ms 定时器主体。 |
| 10 | `UI/GestureService.Finish.cs` | `GestureService.cs` 3090–3573 | 484 | 高 | 6 个 `lock (_gate)` + 223 行的 `Finish`（命中/未命中/录制/组合/补发五分支）。 |
| 11 | `Core/Qbar/QbarIndex.Delete.cs`（**主体 431 行**） | `QbarIndex.cs` 3771–4201 | 431 | **最高** | 与第 1 刀拼合成一个文件，中间隔着 8 个切口；错只能是"拼错位置/多一行空行"。放最后，前面 10 份的编译信心已经建立。 |

**编译检查点（本批建议两个，不是每刀一个）**

- **检查点 A**：第 1–7 刀做完 → `dotnet build src/InputPlus/InputPlus.csproj`。这一步覆盖了 QbarIndex 的 Api/Heal/Write 与 Delete 的 P/Invoke 半段，以及 GestureService 的 Query/Preview。
- **检查点 B**：第 8–11 刀做完 → 全案收尾校验（见最后一节）+ 再 build 一次。

理由：两个类型之间**零依赖**（`QbarIndex` 不认识 `GestureService`），所以不需要每刀一编；但 10 份一次不编，一旦错就要在 10 个方向里二分 —— 两个检查点是最省的折中。

## 实际动刀顺序（自下而上，⚠ 和上表不同）

**同一文件内必须先切行号最高的那段**，否则下面所有行号往前挪，得自己推算偏移，而"少切一行/多切一行"编译能过、自检也全绿。两张表冲突的两处已标 ⚠。

**`QbarIndex.cs`**（7 刀，行号严格递减）：5087–5099 → 4203–4586 → 3771–4201 → 3320–3770 → 2749–3319 → 1899–2748 → 1360–1898
（对应上表序号 1 → 3 → 11 → 5 → 7 → 4 → 8。**序号 11 必须提前到第 3 刀**）

**`GestureService.cs`**（4 刀，行号严格递减）：3574–3755 → 3090–3573 → 2824–3089 → 2415–2823
（对应上表序号 2 → 10 → 6 → 9。⚠ **第 10 刀要提前到第 2 刀**，否则切完 Sample 之后 Finish 的行号全部前移 409 行）

**建议的执行序列（把两个文件交错，风险从低到高）**：

```
1  Qbar 5087–5099 → Delete.cs          (仅 P/Invoke)
2  Gs    3574–3755 → Query.cs
3  Qbar 4203–4586 → Api.cs
4  Gs    3090–3573 → Finish.cs          ⚠ 实际第 4 刀，风险表里排第 10
5  Gs    2824–3089 → Preview.cs
6  Qbar 1899–2748 → Build.cs
7  Qbar 3320–3770 → Heal.cs
--- 检查点 A：build ---
8  Gs    2415–2823 → Sample.cs
9  Qbar 2749–3319 → Write.cs
10 Qbar 1360–1898 → Lifecycle.cs
11 Qbar 3771–4201 → Delete.cs (追加到第 1 刀建好的文件里，插在 P/Invoke 段之前)
--- 检查点 B：收尾校验 + build ---
```

---

## 行数守恒（切完逐条相等）

### 口径一：区间行数（必须精确相等，这是最省事的一道闸）

```
GestureService.cs   3801 = 2460（主文件剩余）+ 409 + 266 + 484 + 182
QbarIndex.cs        5130 = 1891（主文件剩余）+ 539 + 850 + 571 + 451 + 444 + 384
```

- `GestureService` 的 2460 = `1–2414`（2414）+ `3756–3801`（46）。
- `QbarIndex` 的 1891 = `1–1359`（1359）+ `4202`（1 行空行）+ `4587–5086`（500）+ `5100–5130`（31）。
- `QbarIndex.Delete` 的 **444 = 431（3771–4201）+ 13（5087–5099）**，这是本批唯一一个非连续切口。
- `QbarIndex` 剩两处**单行空行**没有归属：`4202`（`ForgetPendingReplayLocked` 与 `Flush` 的文档之间）和 `5086`（`ScanRootForCalibration` 与 P/Invoke banner 之间）。**两行都留主文件**，否则 Delete.cs 与 Api.cs 会在两段之间多出空行、守恒对不上。

### 口径二：文件总行数（`wc -l` 会大于区间，别拿它去对上面那串数）

新文件要自带 using 头 + namespace + 文件级 `<summary>` + partial 声明 + `{}`。第一批实测头开销：`GestureService` 侧 **33–48 行**（`Tap` 121→158 是 +37、`Chord` 364→412 是 +48、`Overlay` 544→577 是 +33），`QbarIndex` 侧 **25 行**（三份都是 +25）。

预期 `wc -l` 落点（**只做范围校验，不要求精确**）：

| 文件 | 区间 | 预期 `wc -l` |
|---|---|---|
| `GestureService.Query.cs` | 182 | 215–230 |
| `GestureService.Preview.cs` | 266 | 299–314 |
| `GestureService.Finish.cs` | 484 | 517–532 |
| `GestureService.Sample.cs` | 409 | 442–457 |
| `QbarIndex.Api.cs` | 384 | 409 |
| `QbarIndex.Build.cs` | 850 | 875 |
| `QbarIndex.Heal.cs` | 451 | 476 |
| `QbarIndex.Write.cs` | 571 | 596 |
| `QbarIndex.Lifecycle.cs` | 539 | 564 |
| `QbarIndex.Delete.cs` | 444 | 469（+1，见 §1 的拼合缝） |

全仓总行数：`GestureService` 侧 3801 → **3945±15**（11 个文件）；`QbarIndex` 侧 5130 → **5280±5**（10 个文件）。

> **★ 2026-12-15 实测更正（v1.9.38 那轮对账时发现）**：上面这一行的**基数与范围都写错了**。
> 3801 / 5130 只是**被拆的那一个文件**的行数，不是"侧"的总行数 —— 两侧早就各有 `partial`
> 文件在外面（`Attach/Chord/Match/MiddleMenu/Overlay/Tap` 和 `Stamps/State/TestHooks`）。
> 按 `b3aeef3`（批 2 拆分提交）与 `2c53f4d`（拆分前）逐文件 `git show | wc -l` 实测：
>
> | 侧 | 拆分前 | 拆分后 | 差 |
> |---|---|---|---|
> | `GestureService`（7 → 11 个文件） | **7200**（3801 + 3399） | **7336** | +136 = 4 份新文件各自的头 |
> | `QbarIndex`（4 → 10 个文件） | **6160**（5130 + 1030） | **6309** | +149 = 6 份新文件各自的头 |
>
> 表里那十个"预期 `wc -l`"单个值是准的（六份 `QbarIndex` 新文件实测合计 3388，加主文件 1891 = 5279，
> 与表里的 3389 + 1891 = 5280 只差 1 行），**错的只是把它们当成了"全仓总行数"**。
> 结论不变：行数守恒已经用独立 worktree 的断言名字集合（lost 0 / added 0）验收过，比 wc 更强。

---

## 1. `Core/Qbar/QbarIndex.Delete.cs` ← 源 `QbarIndex.cs` **3771–4201 + 5087–5099**（431 + 13 = 444 行）

**成员（13 个，全部 `private` 除了三个 `internal` 前缀工具）**

| 行 | 成员 | 可见性 | 职责 |
|---|---|---|---|
| 3784 | `TryDeletePaths(List<string>, int attempts = 2)` | `private static bool` | **唯一的路径删除出口**：删干净 true，删不掉 false，原话进 `_deleteError` |
| 3817 | `QueueRetryDelete(List<string>)` | `private static void` | 删不掉的路径排队（上界 `RetryDeleteMax`），下次 add 之前再删 |
| 3852 | `DrainRetryDeletes()` | `private static void` | 队列再删一遍，成功清账 |
| 3885 | `NormalizePrefix(string?)` | **`internal static string?`** | 目录 → `d:\a\` 形态（盘根回 null）。**外部 `QbarIndexWatcher.cs:619` 直接用** |
| 3906 | `PrefixUpperBound(string)` | **`internal static string`** | 前缀的紧上界（`\`→`]`）。**不参与生产写入**，只给自检钉格 |
| 3923 | `IsUnderPrefix(string, string)` | **`internal static bool`** | 路径是否在这棵子树里（不含目录自己那条）。**外部 `QbarIndexWatcher.cs:675` 直接用** |
| 3934 | `TryDeletePrefix(string, int attempts = 2)` | `private static bool` | **唯一的前缀删除出口**；`NativeDeletePrefix` 的唯一调用点（3953） |
| 3978 | `QueueRetryPrefix(string)` | `private static void` | 前缀重试队列（调用方持 `WriteGate`） |
| 3993 | `DrainRetryPrefixes()` | `private static void` | 前缀队列再删一遍 |
| 4053 | `ReplayOps(List<PendingWrite>, bool, out int, out int, out string)` | `private static bool` | **按原顺序重放留底清单**（每个 add 前先删 → 幂等）。**唯一调用方在 Heal.cs**（3469、3519） |
| 4154 | `RetainForReplayLocked(List<IndexDoc>?, List<string>?, int acceptedAdds = -1)` | `private static void` | 把"没确认落盘的那批"记进 `_pendingOps` |
| 4201 | `ForgetPendingReplayLocked()` | `private static void` | 一行：`_pendingOps.Clear()` |
| 5097–5099 | `NativeDeletePrefix(byte[], nuint)` | `private static extern` | `ipidx_delete_prefix` 的 P/Invoke（`// ─── P/Invoke ───` banner 在 5087） |

**切口边界为什么在这**
- **起点 3771**：`3770` 是 `DocsIfKnown` 的闭合 `}`，`3771` 起是 `TryDeletePaths` 的 `///`。往前一步会带走 Heal 的 `DocsIfKnown`，往后一步会漏掉 `TryDeletePaths` 的 13 行文档。
- **中点 4201**：`ForgetPendingReplayLocked` 是 Delete 语义里的收尾（"放掉留底清单"），`4203` 起是 `Flush` 的文档 —— 「命令入口」与「重试/重放实现」在这里分开。**这一行被 Lifecycle(1894)、Build(2196)、Write(3265)、Heal(3548, 3704) 四处调用，是本文件唯一的"被四个文件各调一次"的成员，必须登记。**
- **第二段 5087–5099**：`5087` 是 banner、`5100` 是**类尾 `}`（必须留主文件）**。这一段只有一个 extern 声明，逻辑上属于 `TryDeletePrefix`（作者自己在 5089–5096 写了这段理由）。
- **`lock (WriteGate)` 计数 = 0**。Delete 段的每个函数都要求"调用方已经持锁"（文档里逐条写了 `<b>调用方必须持有 WriteGate</b>`），所以切它**不可能把一个临界区劈开**。这是它虽然"两段并一份"却仍然安全的原因。

**切出后主文件剩下**：`1–3770`、`4202–5130`（再做后续切口时继续缩）。
**拼合细节（本批唯一一次）**：第 1 刀建成 Delete.cs 时只有 P/Invoke 那 13 行；第 11 刀把 3771–4201 插到它**上面**，中间补**一个空行**。最终文件形状：header → banner `目录删除（路径 / 前缀 / 重试 / 重放）` → 3784–4201 → 空行 → `// ─────────────────────────── P/Invoke ───────────────────────────` → 5097–5099 → `}`。

**切完之后要检查什么**

```bash
grep -c 'NativeDeletePrefix' src/InputPlus/Core/Qbar/QbarIndex.cs      # 必须 0
grep -c 'NativeDeletePrefix' src/InputPlus/Core/Qbar/QbarIndex.Delete.cs # 必须 2（声明 + 3953 的调用）
grep -c 'lock (WriteGate)' src/InputPlus/Core/Qbar/QbarIndex.Delete.cs   # 必须 0
grep -rn 'TryDeletePaths(\|QueueRetryDelete(\|DrainRetryDeletes(' src/InputPlus --include=*.cs | grep -v 'QbarIndex.Delete.cs'
#   → 只允许出现在 QbarIndex.cs / Api.cs / Heal.cs 的**调用**处，不允许出现声明
grep -n 'ForgetPendingReplayLocked' src/InputPlus/Core/Qbar/*.cs
#   → 声明只在 Delete.cs；调用方 1894(Lifecycle) / 2196(Build) / 3265(Write) / 3548+3704(Heal) 共 5 处
grep -c '^}' src/InputPlus/Core/Qbar/QbarIndex.cs    # 必须 3（类尾 + WatcherBatch + FileInfoExtensions）
```

---

## 2. `UI/GestureService.Query.cs` ← 源 `GestureService.cs` **3574–3755**（182 行）

**成员（1 条 banner + 7 个成员）**

| 行 | 成员 | 可见性 | 职责 |
|---|---|---|---|
| 3574 | banner `查询` | — | 必须带上 |
| 3582 | `CanStart(MouseGesture, GestureOptions, int cornerAt)` | `internal static bool` | 这一次按下值不值得开一笔（表达式体 `switch`） |
| 3601 | `Candidates(AppSettings, int vk, string app, bool includeWheel, bool desktop, bool taskbar)` | `private static List<MouseGesture>` | 候选集（应用专属 → 全局 → 通配） |
| 3656 | `PickStroke(AppSettings, int vk, string app, List<Pt>, GestureOptions, int startMask, bool …)` | `internal static (MouseGesture?, double)` | 起手掩码版本 |
| 3669 | `StartZoneMask(IReadOnlyList<Pt>)` | `private static int` | 用第一个点判起手边/角掩码 |
| 3682 | `PickStroke(…, int zone, …)` | `internal static (MouseGesture?, double)` | 已解好的 zone 版本（`--gesture-probe` 走这条） |
| 3716 | `MatchLayered(…, int startMask, …)` | `internal static (MouseGesture?, double)` | 四轮分层挑最像的一条 |
| 3725 | `MatchLayered(…, int zone, …)` | `internal static (MouseGesture?, double)` | 同上，zone 版本 |

**切口边界为什么在这**
- **起点 3574**：`3573` 是 `ActionCatalogTitle` 之后的空行；**3553 的 `RootWindowAtCursor` / 3571 的 `ActionCatalogTitle` 不属于这里**（它们归 Finish，见 §10）。
- **终点 3755**：`MatchLayered` 的闭合 `}`。**3756–3757 两个空行留主文件**，3758 是 `Settings()`（裁决 10）。从 3758 切会把 `Settings()` 带走，而它有 22 个调用点、多数在别的文件里 —— 那是纯反向噪声。
- **零字段**：本段对成员字段的使用数是 **0**（实测），全部数据从参数进来。这是本批 10 份里唯一不碰任何 `_字段` 的文件，因此**不需要登记任何跨文件字段**。

**切出后主文件剩下**：`1–3573`、`3756–3801`。

**切完之后要检查什么**

```bash
grep -cE '\b_(gate|points|active|vk|appPath)\b' src/InputPlus/UI/GestureService.Query.cs   # 必须 0
grep -n 'private AppSettings Settings()' src/InputPlus/UI/*.cs   # 必须 1 命中，在 GestureService.cs
grep -n 'Settings()' src/InputPlus/UI/GestureService.Query.cs    # 必须 0（Query 拿 settings 参数，不读字段）
grep -c 'partial class GestureService' src/InputPlus/UI/GestureService.Query.cs  # 必须 1
grep -rln 'PickStroke\|MatchLayered' src/InputPlus --include=*.cs | wc -l        # 只应多出 Query.cs 一份
```

**跨文件调用账本**：本文件**不写任何字段**；对外暴露 `CanStart`/`PickStroke`×2/`MatchLayered`×2 给 `SelfTest*.cs` 与 `--gesture-probe`。**方向是单向的：主文件 → Query**（`OnButtonCore` 调 `CanStart`，`Finish`/`Preview` 调 `PickStroke`）。

---

## 3. `Core/Qbar/QbarIndex.Api.cs` ← 源 `QbarIndex.cs` **4203–4586**（384 行）

**成员（12 个，全部是"命令入口 + 持锁 + 转 Locked 版"形状）**

| 行 | 成员 | 可见性 | 职责 |
|---|---|---|---|
| 4208 | `Flush(bool force)` | `internal static bool` | 提交。`lock (WriteGate)` 里判 `_pendingSinceCommit` 再 `CommitLocked()` |
| 4218 | `Delete(IReadOnlyList<string>)` | `internal static void` | 精确删一条（watcher 用） |
| 4237 | `DeletePrefix(string dir)` | `internal static void` | 删整棵子树（TD-10） |
| 4244 | `Upsert(IReadOnlyList<string>)` | `internal static void` | 增量写（watcher 用） |
| 4267 | `ApplyUpsert(IReadOnlyList<string>)` | `private static int` | 增量的实现（`EnsureOpenLocked` → `ApplyAndCommitLocked`） |
| 4318 | `ApplyDelete(IReadOnlyList<string>)` | `private static int` | 精确删的实现（含 `DrainRetryDeletes`） |
| 4352 | `ApplyDeletePrefix(string dir)` | `private static int` | 前缀删的实现（`NormalizePrefix` → `ApplyDeletePrefixLocked`） |
| 4384 | `ApplyDeletePrefixLocked(string prefix)` | `private static bool` | 持锁版：`TryDeletePrefix` 失败就排队重试 |
| 4420 | `RetainPrefixForReplayLocked(string prefix)` | `private static void` | 前缀删法进留底清单 |
| 4444 | `ApplyUpsertDocs(List<IndexDoc>, bool jsonLegacy)` | `private static int` | 一批文档 upsert（先删后加） |
| 4494 | `ApplyAndCommitLocked(List<IndexDoc>, List<string> stale, bool jsonLegacy)` | `private static bool` | **写路径的尽头**：删 stale → add → commit → 失败转 `ReopenAndReplayLocked` |
| 4585 | `AddBatch(List<IndexDoc>, bool jsonLegacy)` | `private static int` | 一行：`AddDocs` / `AddDocsBinary` |

**切口边界为什么在这**
- **起点 4203**：`4202` 是空行、`4203` 是 `Flush` 的 `///`。**`ForgetPendingReplayLocked`(4201) 必须留在 Delete.cs**（它是重放清单的操作），不要顺手带过来。
- **终点 4586**：`AddBatch` 的表达式体结束。**4587 是空行、4588 是「查询」banner —— 不带走**（裁决 9）。
- **5 个 `lock (WriteGate)`**（4210、4294、4333、4358、4451）全部在本段内、且都是"三行以内"的块 → 不存在跨文件的临界区。

**切出后主文件剩下**：`1–4202`、`4587–5130`。

**切完之后要检查什么**

```bash
grep -c 'lock (WriteGate)' src/InputPlus/Core/Qbar/QbarIndex.Api.cs   # 必须 5
grep -n 'internal static bool Flush\|internal static void Upsert\|internal static void Delete' src/InputPlus/Core/Qbar/*.cs
#   → 每个只允许 1 条声明，全在 Api.cs
grep -rn '\bUpsert(\|\bDelete(\|\bDeletePrefix(' src/InputPlus/Core/Qbar/*.cs | grep -v Api.cs
#   → 只允许**调用**（OnWatcherBatch 4902–4904 在 QbarIndex.cs，ScanRootForCalibration 5082 在 QbarIndex.cs）
grep -c 'partial class QbarIndex' src/InputPlus/Core/Qbar/QbarIndex.Api.cs   # 必须 1
```

**跨文件字段（本文件写、别处读）**：`_pendingSinceCommit`(6/5)、`_pendingOps`(9/7)、`_lazy`(5/4)、`_ready`(17/14)、`_started`(29/13)、`_problem`(31/38)、`_commitBlockedUntil`(8/9)、`_deleteError`(22/6)。**这 8 个字段全部同时在别的份里读写 —— 切出本文件不改变任何一处的可见性，也不缩小任何一把锁的范围。**

---

## 4. `Core/Qbar/QbarIndex.Build.cs` ← 源 `QbarIndex.cs` **1899–2748**（850 行）

**成员（1 个嵌套类型 + 1 个嵌套类 + 14 个方法）**

| 行 | 成员 | 可见性 | 职责 |
|---|---|---|---|
| 1916 | `ScanCancelFlag` | `private sealed class` | 一轮扫描的"被取消"标志（★ NEW-01：必须每轮一个对象） |
| 1931 | `NewScanRound()` | `private static` | 造一个 `ScanCancelFlag` |
| 1940 | `RecordScanRootResult(bool cancelled, ScanCancelFlag round, …)` | `private static void` | 记一个根的结果 |
| 1955 | `IsRoundCancelled(bool cancelled, ScanCancelFlag round)` | `private static bool` | 本轮被取消（纯函数） |
| 1970 | `IsRoundStale(CancellationToken, int generation)` | `private static bool` | token 取消或代已过期（纯函数） |
| 1982 | `ResetScanCounters()` | `private static void` | 计数归零 |
| 1991 | **`Worker(string[] roots, int generation)`** | `private static void` | **456 行**：一轮重建的全部流程（拿槽 → 扫根 → 收尾判 Done） |
| 2447 | `OpenIndexWithRecovery(string dir, out bool healed)` | `internal static int` | 打开索引并自愈（重试 `ReopenAttempts` 次） |
| 2488 | `OpenFailText(int rc)` | `private static string` | 打开失败的原话 |
| 2500 | `CurrentDocCount()` | `private static long` | 当前文档数（读不到回 0） |
| 2514 | `ScanPacer` | `private sealed class` | 扫描节奏（按已扫条数自适应 sleep） |
| 2536 | `ScanRoot(string root, ref long files, ref long dirs, CancellationToken, …)` | `private static bool` | 扫一个根（**Flush 之前一刀防跨代**） |
| 2693 | `FlushBatchTimed(List<IndexDoc>, bool idempotent)` | `private static void` | 按时间节流地提交一批 |
| 2701 | `AddMs(ref long, long)` | `private static void` | 一行 `Interlocked.Add` |
| 2703 | `TicksToMs(long)` | `private static long` | Stopwatch tick → ms |
| 2706 | `EnumerateInfos(string dir)` | `private static List<FileSystemInfo>?` | 枚举一层目录 |
| 2727 | `MakeDoc(string path, bool isDir, long size, int day, int depth, string? …)` | `private static IndexDoc` | 造一条文档（含拼音） |

**切口边界为什么在这**
- 起点 **1899**：作者 banner；1889 是 `Stop()` 的 `}`、1898 是空行。
- 终点 **2748**：`MakeDoc` 之后的空行；`2749` 是「写入」banner。
- **不在这里再切**：`Worker`(1991–2446) 调 `ScanRoot`(2536) 调 `MakeDoc`(2727)，三段是"一轮重建怎么跑"的完整链路；从中间切开会把"谁在哪个代上跑"和"枚举出来什么"分家。850 行是体积，不是耦合。
- **`lock (WriteGate)` 只有 1 处**（2196，一行块）→ 无跨文件临界区。

**切出后主文件剩下**：`1–1898`、`2749–5130`。

**切完之后要检查什么**

```bash
grep -c 'lock (WriteGate)' src/InputPlus/Core/Qbar/QbarIndex.Build.cs   # 必须 1
grep -n 'private static void Worker\b' src/InputPlus/Core/Qbar/*.cs      # 必须 1 命中，在 Build.cs
grep -n 'ScanCancelFlag' src/InputPlus/Core/Qbar/*.cs                   # 声明只在 Build.cs；TestHooks.cs 只 use 它的类型名
grep -n 'internal static int OpenIndexWithRecovery' src/InputPlus/Core/Qbar/*.cs  # 1 命中
awk 'NR>=1 && NR<=1898' src/InputPlus/Core/Qbar/QbarIndex.cs | grep -c 'Worker('  # 0（Worker 只被 ReleaseWorkerSlot 一侧引用？→ 必须人工确认只被 StartCore 的 Thread 启动）
grep -n 'new Thread\|ThreadPool\|Task.Factory' src/InputPlus/Core/Qbar/QbarIndex.Build.cs
```

⚠ **`Worker` 的线程起点在 Lifecycle.cs**（`StartCore`/`RequestRebuildCore` 拿 `new Thread(...)` 起它）。切完这一刀后，**"谁起的 Worker"与"Worker 做什么"分居两份** —— 这是本批最需要写在文件头注释里的一条外部契约，务必在新文件 `<summary>` 里写明 `Worker` 的启动方在 `QbarIndex.Lifecycle.cs`。

---

## 5. `Core/Qbar/QbarIndex.Heal.cs` ← 源 `QbarIndex.cs` **3320–3770**（451 行）

**成员（1 个 enum + 4 个方法）**

| 行 | 成员 | 可见性 | 职责 |
|---|---|---|---|
| 3329 | `HealResult` | `private enum` | `Replayed` / `NotAttempted` / `FailedAndCounted`，三个值有**不同的记账义务** |
| 3351 | `ReopenAndReplayLocked(List<IndexDoc>? extra, bool jsonLegacy)` | `private static HealResult` | **362 行**：换新 writer → 按原顺序重放 → 用"盘上实测差值"记丢条。**调用方必须已持 `WriteGate`** |
| 3713 | `atRiskIsOverflow(int, long)` | `private static long` | 不溢出的加法（纯函数） |
| 3746 | `ExpectedGrow(int plannedAdds, int shortfall, long deleteOps)` | **`internal static long`** | 重放"本该净增多少"（自检直接钉它，见 `SelfTest.LogThrottle.cs`） |
| 3765 | `DocsIfKnown()` | `private static long` | 盘上条数，**测不出回 -1**（0 与"空索引"必须分开） |

**切口边界为什么在这**
- 起点 **3320**：`3319` 是空行、`3320` 是 `HealResult` 的 `///`。**`HealResult` 必须跟着走** —— 它的三个值就是 `ReopenAndReplayLocked` 的返回契约，留在 Write.cs 会让"返回类型在哪"成为第二个跳转点。
- 终点 **3770**：`DocsIfKnown` 的 `}`。`3771` 起是 `TryDeletePaths`（归 Delete，裁决 11）。
- **`lock (WriteGate)` 计数 = 0**：整段都是 `…Locked` 方法，全部由调用方持锁。这是它切出去之后**唯一**能保证的东西，必须写进文件头注释。
- **双向依赖已登记**：Heal→Write 调 `NoteHeal`(3030)、`CountDroppedLocked`(2980)；Write→Heal 调本段的 `ReopenAndReplayLocked`(3100, 3283)。裁决 1 说明为什么不合并。

**切出后主文件剩下**：`1–3319`、`3771–5130`。

**切完之后要检查什么**

```bash
grep -c 'lock (' src/InputPlus/Core/Qbar/QbarIndex.Heal.cs      # 必须 0
grep -n 'ReopenAndReplayLocked' src/InputPlus/Core/Qbar/*.cs    # 声明 1 处（Heal.cs）+ 调用 2 处（Write.cs 3100/3283）
grep -n 'HealResult' src/InputPlus/Core/Qbar/*.cs               # 类型只用在这一份 + Write.cs 的调用点
grep -n 'private static void NoteHeal' src/InputPlus/Core/Qbar/*.cs
#   → 声明在 Write.cs(3030)，**唯一调用方在本文件 3631** —— 这一条写进两边的注释
grep -n 'internal static long ExpectedGrow' src/InputPlus/Core/Qbar/*.cs   # 1 命中，Heal.cs
```

---

## 6. `UI/GestureService.Preview.cs` ← 源 `GestureService.cs` **2824–3089**（266 行）

**成员（2 个字段 + 1 个 banner + 6 个方法 + 1 个 enum）**

| 行 | 成员 | 可见性 | 职责 |
|---|---|---|---|
| 2824–2844 | banner `/* ── G1/G2：后台预判（2026-12-03） ──` | — | **整块块注释**，必须完整带上（它解释"为什么预判要搬到后台线程"） |
| 2845 | `_previewBusy` | `private int` | 上一轮还在算就不再投（`Interlocked.CompareExchange`）。**本批唯一的"本文件私有字段"** |
| 2846 | `_previewGen` | `private int` | 代号；过期结论直接丢 |
| 2848 | `QueuePreview(int vk, string app, List<Pt> points, double px, double py)` | `private void` | 投递后台任务：`PickStroke` + `MatchImmediate`，结论用 `Ui()` 回投 |
| 2922 | `ApplyPreviewTitle(string? title, bool showName, double px, double py)` | `private void` | 界面线程：按四格决定换色/摆名字/撤名字 |
| 2944 | `PreviewTitleStep` | `internal enum` | `Ignore` / `Show` / `RevertToPending` |
| 2954 | `ClassifyPreviewTitle(string?, string)` | `internal static` | 纯函数（自检钉四格） |
| 2978 | `ApplyPreviewStep(GestureOverlayHost, PreviewTitleStep, string?, bool, double, double)` | `internal static void` | 落到覆盖层（换色 + 摆名字两件事分开做） |
| 3007 | `MatchImmediate(AppSettings, int vk, string app, List<Pt>, GestureOptions, bool desktop, bool taskbar)` | `private static (MouseGesture?, double)` | 「立即执行」那一档的匹配（纯计算，可后台） |
| 3056 | `ApplyImmediate(int vk, MouseGesture hit, double score, double px, double py)` | `private bool` | 界面线程：复核状态 → 置 `_swallowUpVk` → 结算 → `ImmediateHit` |

**切口边界为什么在这**
- 起点 **2824**：作者 banner。`2823` 是 `OnPoll` 的 `}`。
- 终点 **3088**：`ApplyImmediate` 的 `}`；**3089 空行留主文件**，`3090` 是 `Finish` 的 `///`（`Finish` 归 §10）。
- **2 个 `lock (_gate)`**（3060、3067）都在 `ApplyImmediate` 内，且都是"复核一下状态就退出"的三行块。
- **为什么单独一份**：`_previewBusy`/`_previewGen` + 后台线程 + `Ui()` 回投构成一个自足的小协议；它唯一的对外依赖是 `Query.cs` 的 `PickStroke`/`StartZoneMask` 与 `Finish.cs` 的 `ActionCatalogTitle`/`ImmediateHit` —— 都是**单向调用**。

**切出后主文件剩下**：`1–2823`、`3089–3801`。

**切完之后要检查什么**

```bash
grep -c 'lock (_gate)' src/InputPlus/UI/GestureService.Preview.cs   # 必须 2
grep -n '_previewBusy\|_previewGen' src/InputPlus/UI/GestureService.cs   # _previewBusy 必须 0；_previewGen 仍应出现（ResetActive 里 Interlocked.Increment）
grep -n 'QueuePreview(' src/InputPlus/UI/*.cs                       # 声明 1（Preview.cs）+ 调用 1（主文件 OnPoll 末尾）
grep -c '#if\|#region' src/InputPlus/UI/GestureService.Preview.cs   # 必须 0
```

**跨文件字段（16 个，其中 15 个跨）**：`_previewGen`(3/3)、`_previewTitle`(3/5)、`_swallowUpVk`(3/14)、`_startZoneOverride`(3/5)、`_specialDesktop`(1/9)、`_specialTaskbar`(1/9)、`_active`(3/31)、`_vk`(2/17)、`_points`(1/19)、`_tracker`(1/11)、`_cornerCandidate`(1/9)、`_activeInjected`(1/6)、`_poll`(1/9)、`_overlayHost`(2/6)、`_gate`(2/41)。**`_previewBusy` 是唯一私有的（4 次全在本文件）。**

---

## 7. `Core/Qbar/QbarIndex.Write.cs` ← 源 `QbarIndex.cs` **2749–3319**（571 行）

**成员（1 条 banner + 1 个属性 + 11 个方法）**

| 行 | 成员 | 可见性 | 职责 |
|---|---|---|---|
| 2749 | banner `写入` | — | 必须带上 |
| 2752 | `RememberOpen(string dir)` | `private static void` | 记下"现在打开的是哪个目录" |
| 2807 | `LastKnownIndexDir` | `private static string` | 补开时用的目录（属性） |
| 2854 | `EnsureOpenLocked(string reason)` | `private static bool` | **持锁版**：没打开就打开（含熔断/暂停两本账） |
| 2910 | `EnsureQueryable(string reason)` | `internal static bool` | 查询前的"唤醒 + 最多等 1.2s" |
| 2980 | `CountDroppedLocked(long addDocs)` | `private static void` | 记丢条（含"可能残留"那本账） |
| 2991 | `CountRetainedGapsLocked()` | `private static void` | 收尾对账：盘上 + 丢条 vs 计划 |
| 3030 | `NoteHeal(int attempt, int replayed, int accepted, int shortfall, …)` | `private static void` | 记一次自愈（**唯一调用方在 Heal.cs 3631**） |
| 3055 | `FlushBatch(List<IndexDoc> batch)` | `private static void` | 一批文档：按条数/时间决定是否 commit，失败转自愈 |
| 3174 | `MaybeCommit()` | `private static void` | 到点就提交（内部再判 `ShouldCommit`） |
| 3195 | `ShouldCommit(int pending, bool incremental)` | `private static bool` | 纯函数：批闸 + 时间闸 |
| 3226 | `CommitLocked(bool jsonLegacy = false)` | `private static bool` | **提交的尽头**：成功清账，失败 `NoteCommitFailure` + 自愈 |
| 3300 | `NoteCommitFailure()` | `private static void` | 连续失败 3 次 → 5 分钟熔断 |

**切口边界为什么在这**
- 起点 **2749**：作者 banner。`2748` 是 `MakeDoc` 之后的空行。
- 终点 **3319**：`NoteCommitFailure` 的 `}`。`3320` 是 `HealResult` 的 `///`（归 Heal，裁决 1）。
- **2 个 `lock (WriteGate)`**（2923、3058）都在本段内。
- **为什么和 Heal 分开**：见裁决 1。一句话：**审查"怎么攒批、什么时候 commit"和审查"commit 失败之后怎么救"是两个不同的问题**，各自 500 行左右刚好一屏半。

**切出后主文件剩下**：`1–2748`、`3320–5130`。

**切完之后要检查什么**

```bash
grep -c 'lock (WriteGate)' src/InputPlus/Core/Qbar/QbarIndex.Write.cs   # 必须 2
grep -n 'private static void NoteHeal\|private static bool CommitLocked\|private static void FlushBatch' src/InputPlus/Core/Qbar/*.cs
#   → 每个 1 条声明，全在 Write.cs
grep -n 'FlushBatch(' src/InputPlus/Core/Qbar/*.cs      # 声明 1（Write.cs）+ 调用 1（Build.cs 2697 的 FlushBatchTimed）
grep -n 'EnsureQueryable(' src/InputPlus/Core/Qbar/*.cs  # 声明 1（Write.cs）+ 调用 2（Query 4611 在主文件 / Lifecycle 1506）
grep -c 'internal static bool EnsureQueryable' src/InputPlus/Core/Qbar/QbarIndex.cs   # 必须 0
```

**跨文件字段（30 个，全部跨）**：`_pendingOps`、`_pendingSinceCommit`、`_provisionalAdds`、`_droppedDocs`、`_openFailStreak`、`_openBlockedUntil`、`_commitFailStreak`、`_commitBlockedUntil`、`_writeFailStreak`、`_writerDead`、`_lastWriteOkMs`、`_lastOpenedDir`、`_lastCommitMs`、`_flushMs`、`_builtAtTicks`、`_healCount`、`_healLoggedCount`、`_healLogAtMs`、`_lastHealText`、`_writeFault`、`_problem`、`_ready`、`_started`、`_starting`、`_building`、`_lazy`、`_awake`、`_reopenNoticed`、`_openBlockedNoticed`、`_queryOpenRetryAt`。**一个私有的都没有。**

---

## 8. `Core/Qbar/QbarIndex.Lifecycle.cs` ← 源 `QbarIndex.cs` **1360–1898**（539 行）

**成员（1 条 banner + 23 个方法/属性）**

| 行 | 成员 | 可见性 | 职责 |
|---|---|---|---|
| 1360 | banner `生命周期` | — | 必须带上 |
| 1366 | `Start()` | `internal static void` | 启动（幂等、非阻塞） |
| 1394 | `Arm()` | `internal static bool` | 按需模式"上膛" |
| 1430 | `ArmLazy()` | `private static void` | 延迟上膛 |
| 1450 | `StartIdleTimer()` | `private static void` | 空闲计时器（到点 `Sleep`） |
| 1458 | `IdleTick()` | `private static void` | 空闲一拍 |
| 1477 | `Sleep()` | `private static void` | 关掉 writer + 放锁（按需模式） |
| 1495 | `EnsureAwake(string reason)` | `internal static void` | 有人要用了 → 唤醒 |
| 1523 | `Touch()` | `internal static void` | 记一次使用时刻（一行） |
| 1526 | `WaitReady(int timeoutMs)` | `private static void` | 等就绪 |
| 1545 | `ClaimWorkerSlot()` | `private static int` | 抢 worker 槽（返回代） |
| 1594 | `ReleaseWorkerSlot(int generation)` | `private static void` | 放槽 |
| 1626 | `ReleaseStartingIfOrphaned(int generation)` | `private static void` | 孤儿 `_starting` 释放 |
| 1638 | `StartCore()` | `private static int` | 起线程跑 `Worker` |
| 1685 | `RequestRebuild()` | `internal static int` | 重建入口 |
| 1692 | `RequestRebuildCore(bool dryRun)` | `private static int` | 重建实现（换代、清状态文件） |
| 1776 | `CancelAndAbandonWorkerSlot()` | `private static void` | 取消 + 放弃槽 |
| 1811 | `WaitLiveWorkersExit(int maxMs)` | `private static bool` | 等活着的 worker 退出 |
| 1838 | `IsRebuildDone(int generation)` | `internal static bool` | 重建是否完成 |
| 1842 | `DoneGeneration` | `internal static int` | 完成代 |
| 1845 | `ScannedFiles` | `internal static long` | 已扫文件数 |
| 1848 | `ScannedDirs` | `internal static long` | 已扫目录数 |
| 1861 | `RebuildStillRunning(int, long, long)` | `internal static bool` | 纯函数：重建还在跑吗（卡死判据） |
| 1869 | `Stop()` | `internal static void` | 停止：停 watcher → 关 writer → 放槽 |

**切口边界为什么在这**
- 起点 **1360**：作者 banner。`1359` 是空行、`1358` 是 `WatcherStatus` 属性（留主文件，它属于"状态观察"那一族）。
- 终点 **1898**：`Stop()` 之后的空行；`1899` 是「后台建索引」banner。
- **7 个锁**：`lock (Gate)` 5 处（1547、1596、1628、1778、1873）+ `lock (WriteGate)` 2 处（1737、1894）—— **全部在本段内**。这是全仓锁密度最高的一段，也是它排在高风险的原因：`_started` / `_starting` / `_startedGeneration` 三个字段的释放顺序（见 1882–1888 那段注释）是"关机时不会锁死索引"的唯一保证。
- **与 Build 的契约**：`StartCore`(1638) 起线程跑 `Worker`（现在在 Build.cs）→ 这一条必须写进新文件头注释。

**切出后主文件剩下**：`1–1359`、`1899–5130`。

**切完之后要检查什么**

```bash
grep -c 'lock (Gate)' src/InputPlus/Core/Qbar/QbarIndex.Lifecycle.cs       # 必须 5
grep -c 'lock (WriteGate)' src/InputPlus/Core/Qbar/QbarIndex.Lifecycle.cs  # 必须 2
grep -n 'internal static void Start()\|internal static void Stop()\|internal static int RequestRebuild()' src/InputPlus/Core/Qbar/*.cs
#   → 各 1 条声明，全在 Lifecycle.cs
grep -c 'Worker(' src/InputPlus/Core/Qbar/QbarIndex.Lifecycle.cs   # 必须 1（StartCore 里 new Thread 的目标）
grep -n 'ForgetPendingReplayLocked' src/InputPlus/Core/Qbar/QbarIndex.Lifecycle.cs  # 1 处（1894，Stop 里），声明在 Delete.cs
```

---

## 9. `UI/GestureService.Sample.cs` ← 源 `GestureService.cs` **2415–2823**（409 行）

**成员（1 条 banner + 7 个方法，含那个孤儿 `<summary>`）**

| 行 | 成员 | 可见性 | 职责 |
|---|---|---|---|
| 2415 | banner `采样与收尾` | — | 必须带上 |
| **2417** | （孤立的 `<summary>丢掉当前这一笔…</summary>`） | — | **必须原样带走**（裁决 13 / 缺陷 D1） |
| 2426 | `MaybeDismissShell(double extent)` | `private void` | 在开始菜单/搜索上起笔 → 收浮层 + 排一次重认目标 |
| 2455 | `RetargetAfterShellDismiss()` | `private async Task` | 120ms 后在**线程池**重认目标（见缺陷 D4） |
| 2493 | `ResetActive(bool hideOverlay = true)` | `private void` | **状态复位的唯一入口**（见下面「登记」） |
| 2545 | `OnOverlayGuard(object?, EventArgs)` | `private void` | 100ms 看门狗：不在跟踪却有可见内容 → 收掉；跟踪中但 8 秒没动 → 当抬手丢了 |
| 2592 | `StartOverlayGuard()` | `private void` | 起看门狗 |
| 2603 | `StartPoll(GestureOptions opts)` | `private void` | 起 8ms 采样定时器（`opts` 未使用，缺陷 D3） |
| 2611 | `OnPoll(object?, EventArgs)` | `private void` | **8ms 采样主体**：吃采样环 → 判起手门限/拖拽 → 分段过多 → 起始超时 → 投预判 |

**切口边界为什么在这**
- 起点 **2415**：作者 banner。`2414` 是 `AnyMouseButtonDown` 的 `}`（**它归主文件**，因为 `SampleEdgeZone`/`TryFireCornerOnLeave` 在钩子入口段用它）。
- 终点 **2823**：`OnPoll` 的 `}`。`2824` 是 G1/G2 banner（归 Preview）。
- **7 个 `lock (_gate)`**：2462、2468（`RetargetAfterShellDismiss`）、2500（`ResetActive`）、2558（`OnOverlayGuard`）、2614、2640、2662（`OnPoll`）—— 全部在本段内，且每个块都是"取几个字段就退出"的形状。
- **`ResetActive` 必须留在这里**，不能跟 `Finish` 走：`OnPoll` 里的两条收尾路径（2710、2768、2786）就在它下面 200 行内，分家之后"8 秒超时到底清了哪些字段"要开两个文件。

**切出后主文件剩下**：`1–2414`、`2824–3801`（再做 §6/§10 后继续缩）。

**切完之后要检查什么**

```bash
grep -c 'lock (_gate)' src/InputPlus/UI/GestureService.Sample.cs       # 必须 7
grep -c 'lock (_gate)' src/InputPlus/UI/GestureService.cs              # 从 37 → 22（若不等，说明切多/切少了一个 lock 块）
grep -n 'private void OnPoll\|private void ResetActive' src/InputPlus/UI/*.cs   # 各 1 条声明，全在 Sample.cs
grep -rn 'ResetActive(' src/InputPlus/UI/*.cs
#   → 声明 1（Sample.cs）+ 本文件 3 处（2710/2768/2786）+ 主文件 11 处 + Overlay.cs 1 处
grep -n 'AnyMouseButtonDown' src/InputPlus/UI/GestureService*.cs
#   → 声明必须仍在主文件（2408）；Sample.cs 里只应有 0 处
```

**跨文件字段（35 个，全部跨 —— 一个私有的都没有）**：`_gate`(8/35)、`_active`(5/29)、`_vk`(6/13)、`_points`(9/11)、`_last`(7/2)、`_lastMoveAt`(9/3)、`_swallowUpVk`(5/12)、`_replayClickOnUpVk`(4/3)、`_previewGen`(1/5)、`_previewCount`(3/4)、`_lastPreviewAt`(2/4)、`_startGateCrossed`(2/2)、`_multiExpected`(2/5)、`_stepsDrawn`(1/8)、`_segStart`(1/4)、`_cornerCandidate`(1/9)、`_cornerFired`(1/8)、`_edgeSlideRef`(1/7)、`_startZoneOverride`(1/7)、`_tracker`(3/9)、`_appPath`(2/5)、`_targetWindow`(2/5)、`_activeInjected`(1/6)、`_activeSince`(4/3)、`_chordSwallow`(1/3)、`_shellOverlayUp`(4/2)、`_shellOverlayDismissed`(3/3)、`_shellOverlayAt`(2/2)、`_poll`(5/5)、`_overlayGuard`(4/1)、`_overlayHost`(4/4)、`_overlayHoldUntil`(2/1)、`_lastRaiseAt`(2/1)、`_moveRing`(2/9)、`_previewTitle`(1/7)`。

**登记（本批最重要的一条协议，写进 `ResetActive` 的注释）**

`ResetActive`(2493) 是**唯一**把一笔手势复位的地方，它清的字段里有 4 个**声明在别的 partial 文件**：

| 字段 | 声明在 | 语义 |
|---|---|---|
| `_keysDown` | `GestureService.Match.cs:4560` | 多步手势的按下集合 |
| `_middleTap` | `GestureService.MiddleMenu.cs` | 中键那半截"可弹"记录 |
| `_chordSwallow` | 主文件 549（`Chord.cs` 是唯一写方） | 组合手势第二键的抬起要吞 |
| `_chordCandidate`/`_cornerFired` | 主文件 125/132 | 角落候选 |

**新增任何一个"每笔要复位"的字段时，没有任何机制强制它加进 `ResetActive`** —— 这是缺陷 D5。请在新文件里 `ResetActive` 上方把那张表原样写成注释。

---

## 10. `UI/GestureService.Finish.cs` ← 源 `GestureService.cs` **3090–3573**（484 行）

**成员（9 个方法，无 banner —— 属于「采样与收尾」banner 的尾段）**

| 行 | 成员 | 可见性 | 职责 |
|---|---|---|---|
| 3096 | `Finish(bool execute, string? keepOverlayFor = null)` | `private void` | **223 行**：结算。五条分支 = 滚轮中途结算 / 录制 / 命中（可能挂等待窗）/ 未命中 / 未成笔补发 |
| 3323 | `FinishHit(MouseGesture, double, double, double)` | `private void` | 松手命中：`Execute` + `SettleOverlay` |
| 3342 | `ImmediateHit(MouseGesture, double, double, double)` | `private void` | 立即执行那一档：动作当场下去、画面当场收 |
| 3351 | `Execute(MouseGesture, double, double)` | `private void` | **115 行**：所有执行路径的唯一出口（练习模式闸、`UseCount`、切目标窗口、`InvokeAction`） |
| 3471 | `IsShellTaskbarAtCursor()` | `private static bool` | 指针在任务栏/托盘上（不接管） |
| 3510 | `SpecialTargetsAt()` | `private static (bool, bool)` | 指针压在桌面/任务栏上（WG2 目标树那两项） |
| 3545 | `TriggerKeyOf(int vk, int cornerAt)` | **`internal static string`** | `mouse:C` / `edge:V:mouse:C`（与 WG2 的 TriggerDef 同形） |
| 3553 | `RootWindowAtCursor()` | `private static IntPtr` | 指针下的顶层窗口（属于本进程回 0） |
| 3571 | `ActionCatalogTitle(MouseGesture)` | `private static string` | 一行：动作目录里的标题（`Overlay.cs` 也调它） |

**切口边界为什么在这**
- 起点 **3090**（`Finish` 的 `///`）：`3089` 空行留主文件（归 Preview 之后的缝）。
- 终点 **3573**（`ActionCatalogTitle` 之后的空行）：`3574` 是「查询」banner（归 Query）。
- **6 个 `lock (_gate)`**：3102、3111、3137、3182、3236（`Finish` 内）、3387（`Execute` 内）—— 全部在本段内。`Finish` 的两次取锁（3102 取 `IsRecording`、3111 一次性搬走全部状态）是"抬起与轮询抢同一笔"的关键，**两个块都在同一个方法里**，切它不会劈开任何临界区。
- **为什么 `Execute` 和 `Finish` 同一份**：`Finish` 的每条分支最后都落到 `FinishHit`/`ImmediateHit` → `Execute`；`Execute` 又回调 `ActionCatalogTitle`（3571）与 `ForegroundExe`（`Match.cs`）。把 `Execute` 单独切走会让"结算 → 执行"变成一次跨文件跳，而 `Execute` 只有 115 行。

**切出后主文件剩下**：`1–3089`、`3574–3801`（做完 §2 后 `1–2414`、`3089`、`3756–3801`）。

**切完之后要检查什么**

```bash
grep -c 'lock (_gate)' src/InputPlus/UI/GestureService.Finish.cs   # 必须 6
grep -n 'private void Finish\b\|private void Execute\b' src/InputPlus/UI/*.cs   # 各 1 条声明，全在 Finish.cs
grep -rn '\bExecute(' src/InputPlus/UI/*.cs | grep -v 'Finish.cs'
#   → 调用方：Chord.cs 3 处（86/140/323）、Tap.cs 1 处（81）、主文件 6 处（1422/1447/1468/1487/2112/2178）
grep -n 'Finish(execute' src/InputPlus/UI/GestureService.cs    # 2 处（1349 命中路径、1423 滚轮路径）
grep -n '_recordChordVk\|_recordDone' src/InputPlus/UI/GestureService.cs
#   → 切完之后主文件里**只剩声明**（`_recordDone` 416 / `_recordChordVk` 418）
grep -c '#if\|#region' src/InputPlus/UI/GestureService.Finish.cs   # 必须 0
```

**跨文件字段（26 个，全部跨）**：`_gate`(6/37)、`_active`(1/33)、`_vk`(1/18)、`_points`(2/18)、`_tracker`(2/10)、`_appPath`(1/6)、`_specialDesktop`(2/8)、`_specialTaskbar`(2/8)、`_cornerCandidate`(1/9)、`_startZoneOverride`(2/6)、`_multiExpected`(2/5)、`_stepsDrawn`(2/7)、`_previewCount`(1/6)、`_previewGen`(1/5)、`_previewTitle`(1/7)、`_swallowUpVk`(1/16)、`_activeInjected`(2/5)、`_gestureBurst`(1/6)、`_gestureSuppressUntil`(1/2)、`_targetWindow`(2/5)、`_poll`(1/9)、`_overlayHost`(1/7)、`_practiceMode`(1/4)、`_host`(3/11)、**`_recordChordVk`(3/1)**、**`_recordDone`(2/1)**。

后两个是**跨三份的账**：`_recordDone` 由 `Attach.cs` 的 `BeginRecord` 写、本文件清；`_recordChordVk` 由 `Chord.cs` 的 `TryRecordChord` 写、本文件读+清。**切完之后这两个字段在主文件里只剩声明** —— 必须在声明旁加注释指向这两份文件（`grep -c` 校验见上）。

---

## 全案收尾校验（10 份全部切完后跑一遍，不需要编译）

```bash
# 1 区间行数守恒（口径一）
wc -l src/InputPlus/UI/GestureService.cs          # 2460
wc -l src/InputPlus/Core/Qbar/QbarIndex.cs        # 1891
# 2 新文件总行数落在范围里（口径二，见「行数守恒」表）
wc -l src/InputPlus/UI/GestureService.{Query,Preview,Finish,Sample}.cs
wc -l src/InputPlus/Core/Qbar/QbarIndex.{Api,Build,Heal,Write,Lifecycle,Delete}.cs
# 3 partial 声明数
grep -c 'partial class GestureService' src/InputPlus/UI/*.cs | awk -F: '{s+=$2} END {print s}'   # 11
grep -c 'partial class QbarIndex' src/InputPlus/Core/Qbar/*.cs | awk -F: '{s+=$2} END {print s}' # 10
# 4 工程文件零改动
git diff --stat src/InputPlus/InputPlus.csproj    # 空
# 5 每个新文件都有 namespace（-L 列出缺失的，必须为空）
grep -L 'namespace InputPlus.UI;' src/InputPlus/UI/GestureService.{Query,Preview,Finish,Sample}.cs
grep -L 'namespace InputPlus.Core.Qbar;' src/InputPlus/Core/Qbar/QbarIndex.{Api,Build,Heal,Write,Lifecycle,Delete}.cs
# 6 条件编译 / region 没有新增
grep -rc '#if' src/InputPlus/UI/ | awk -F: '{s+=$2} END {print s}'   # 仍为 1（Attach.cs）
grep -rn '#region' src/InputPlus/UI/ src/InputPlus/Core/Qbar/         # 0 行
# 7 Settings() 唯一
grep -rn 'private AppSettings Settings()' src/InputPlus/UI/           # 1 命中，GestureService.cs
# 8 锁没有跨文件：每个新文件的 lock 数与预期一致
grep -c 'lock (_gate)'   src/InputPlus/UI/GestureService.{Sample,Preview,Finish,Query}.cs  # 7 / 2 / 6 / 0
grep -c 'lock (WriteGate)' src/InputPlus/Core/Qbar/QbarIndex.{Api,Build,Heal,Write,Lifecycle,Delete}.cs # 5 / 1 / 0 / 2 / 2 / 0
grep -c 'lock (Gate)'    src/InputPlus/Core/Qbar/QbarIndex.Lifecycle.cs  # 5
# 9 P/Invoke 只剩一处声明，且与唯一调用点同文件
grep -rn 'NativeDeletePrefix' src/InputPlus/Core/Qbar/*.cs   # 2 行，全在 QbarIndex.Delete.cs
# 10 类尾结构没被破坏
grep -c '^}' src/InputPlus/Core/Qbar/QbarIndex.cs            # 3（类 + WatcherBatch + FileInfoExtensions）
tail -3 src/InputPlus/Core/Qbar/QbarIndex.cs                 # FileInfoExtensions 的收尾
# 11 文件名不撞 Compile Remove 通配
ls src/InputPlus/UI/GestureService.*.cs src/InputPlus/Core/Qbar/QbarIndex.*.cs | grep -c 'SelfTest'   # 0
# 12 工作区只有本批产物
git status --porcelain | wc -l    # 10 个新 .cs + 1 个 docs/split-plan-2.md（+ 若已改那两行注释则 2 个 M）
```

---

## 已知代价

第一批把 `GestureService` 从 2 份变 7 份、`QbarIndex` 从 1 份变 4 份，合计 **27 对**。本批之后：

- `GestureService`：**7 → 11 份**，`C(11,2) = 55` 对
- `QbarIndex`：**4 → 10 份**，`C(10,2) = 45` 对
- 两个类型合计 **100 对**；全案 21 个文件 **C(21,2) = 210 对**

`partial` 不减少任何一对，只是把"必须同时看两个文件"的选择权从文件系统交给了读代码的人。本批新增的、将来一定会被人踩到的三条跨文件协议：

1. **`_recordDone` / `_recordChordVk` 三份共写**（`Attach.cs` 写 → `Finish.cs` 读+清；`Chord.cs` 写 → `Finish.cs` 读+清）。录制功能以后要改"录到组合键"时，改一处不会够。
2. **`ResetActive`（`Sample.cs`）是 11 个跨文件字段的唯一复位点**，其中 4 个字段声明在 `Match.cs` / `MiddleMenu.cs` / 主文件。**新增字段忘加进这里 = 状态泄漏到下一条手势**，而且只会在"上一笔没正常结束"时才现形。
3. **`ReopenAndReplayLocked`（`Heal.cs`）与 `FlushBatch`/`CommitLocked`（`Write.cs`）双向调用**，两边的"丢条记账义务"写在三个不同方法的注释里（`Heal`→`Write` 调 `NoteHeal`/`CountDroppedLocked`）。**任何一次"这里记一条丢条"的改动，都必须同时读这两份文件**，否则就是 `盘上 + 丢条 <= 计划` 这条恒等式被破（QA 2026-12-12 已经踩过三次）。

缓解手段只有一条，本单里已经逐条要求：**把协议写在字段声明旁的注释里，写清"另一个文件叫什么"**。第一批做对了两处（`_swallowUpVk`、`NativeDeletePrefix`），本批新增 5 处（`_recordDone`、`_recordChordVk`、`_keysDown`、`ResetActive` 上面那张表、`NoteHeal`）。

---

## `QbarIndex` 的假拆分警告（第二批版，请不要有人以为拆完就安全了）

`QbarIndex` 仍然是**「假拆分」的教科书场景**，而且本批之后证据更硬：

| 切口 | 读写的字段数 | 其中**同时被别处读写**的 | 私有状态 |
|---|---|---|---|
| `Lifecycle.cs` | 21 | **21（100%）** | 0 |
| `Build.cs` | 42 | **42（100%）** | 0 |
| `Write.cs` | 30 | **30（100%）** | 0 |
| `Heal.cs` | 16 | **16（100%）** | 0 |
| `Delete.cs` | 9 | **9（100%）** | 0 |
| `Api.cs` | 8 | **8（100%）** | 0 |

也就是说：**6 份切口里没有任何一份拥有自己的状态。** 每一份读的都是同一块可写静态内存、同一把 `WriteGate`、同一个 `_generation`、同一个 `_pendingOps`。`partial` 是类型级、不是文件级 —— 它**不隔离任何东西**。

> **拆 `QbarIndex` 只为阅读（把 5130 行切成"建 / 写 / 救 / 删 / 交"五件事各一屏半），不为解耦。**
> 它没有降低任何并发风险、没有缩小任何不变量范围、没有减少任何跨文件协议。
> 如果将来有人要做「索引并发正确性」的审查，**必须仍然把 10 个文件当成 1 个文件读**。

仍然成立的额外事实：

- 24 个外部文件直接调 `QbarIndex.*`（`App.xaml.cs`、`QbarIndexWatcher.cs`、`QbarProviders.cs`、`QbarTantivyBackend.cs`、`Core/QbarSearchCli.cs`、`SelfTest.Qbar*` 系列 8 个、`UI/Windows/QbarWindow.xaml.cs`、`UI/Views/QbarSettingsView.xaml.cs`、`UI/ExitGuard.cs` 等）；
- `NotifySink`（`QbarIndex.cs:4674`）仍是**可变静态属性**，写方全在别的文件；
- `WriteGate` 15 个临界区分散在本批 4 份新文件里（Api 5 / Write 2 / Lifecycle 2 / Delete 0）—— **"谁在锁里"这件事比拆分前更难回答，这是本批付出的最实在的代价**。

真正的解耦只有两条路（都不在本批范围内）：把静态状态收进一个显式的 `IndexStore` 实例（70 个字段 → 1 个对象，要改 24 个调用点）；或从静态类改成"实例 + 明确生命周期"，由 `QbarIndexWatcher` 持有。在那之前，这份拆分唯一兑现的收益是：**看"自愈"的人不用滚过 571 行"写入"代码，看"删除"的人不用滚过 850 行"建索引"代码。**

---

## 附：本批读代码时看到的可疑点（只登记，不修）

| # | 位置 | 一句话 |
|---|---|---|
| D1 | `GestureService.cs:2417` | 孤立的 `/// <summary>丢掉当前这一笔（抬起丢了、选项被关掉、进入录制模式）。</summary>` —— 它是 `ResetActive` 的旧文档残留，现在**叠在 `MaybeDismissShell` 的两段 summary 上面**（2418 又是一段 `<summary>`）。本批随 §9 原样搬走，**下一批删**。 |
| D2 | `GestureService.cs:3139–3144` | 注释详细描述"笔画平滑（可在手势设置里关掉）…关掉时这里整段跳过"，**但下面没有任何平滑代码**——注释后面直接是两个空行 + `if (!execute && !recording)`。平滑显然是删了、注释没跟着删。 |
| D3 | `GestureService.cs:2603` | `private void StartPoll(GestureOptions opts)` 的 `opts` **从未使用**（两个调用方 `Chord.cs:398`、`GestureService.cs:1321` 还在传）。签名暗示"采样间隔由设置决定"，实际是硬编码 8ms（2605）。C# 不对未用参数报警，所以它会一直留着。 |
| D4 | `GestureService.cs:2455–2478` | `RetargetAfterShellDismiss()` 在 `ConfigureAwait(false)` 之后（**线程池线程**）调 `ResolveTarget(Settings().GestureOptions)`，而 `_host.Settings` 是界面线程也会改的可变对象；同一方法里另外两处读 `_active` 都规规矩矩加了 `lock (_gate)`，唯独读设置没加（也没必要加锁，但**读的是一份可能正在被换掉的设置**）。 |
| D5 | `GestureService.cs:2493` | `ResetActive` 是**唯一**的状态复位点，但它清的字段有 4 个声明在别的 partial 文件（`_keysDown`→`Match.cs`、`_middleTap`→`MiddleMenu.cs`、`_chordSwallow`、`_cornerFired`）。**新增字段时没有任何机制强制它出现在这里** —— 这正是"上一笔没正常结束 → 下一笔读到脏状态"这类 bug 的温床，而它只在异常路径上现形。 |
| D6 | `GestureService.cs:2655–2658` | 8ms 采样的热路径上连续调 4 次 `Settings()`（`MinMove` / `EffectiveMinMove` / `StartDragTimeoutMs` / `StartTimeoutMs`），四次读到的是同一个属性，但**没有一次把它们绑成一个快照** —— 设置对象在界面线程被替换/改字段时，这一拍里四个值可能来自两个版本。 |
| D7 | `QbarIndex.cs:258` 与 `:376` | `_deleteError` 与 `_writeFault` 是**普通 `static string`**（非 `volatile`），而同一文件里 `_status`(1078)/`_problem`(1079)/`_recoveryNote`(1080)/`_lastHealText`(1185) 都是 `volatile string`。这两条被 watcher 线程写、被 `--index-status` / `Describe` 线程读，可见性没有任何保证 —— 至少是不一致的。 |
| D8 | `QbarIndex.cs:4201` | `ForgetPendingReplayLocked()` 是一行 `_pendingOps.Clear()`，却**被 5 个地方、4 个文件调用**（Lifecycle 1894、Build 2196、Write 3265、Heal 3548+3704）。它是"留底清单"这个协议的最小操作，却住在本批要切走的 Delete.cs 里 —— 切完之后"谁在什么时候作废留底清单"要开 5 个文件才能答全。 |
| D9 | `QbarIndex.cs:3934–3968` | `TryDeletePrefix` 每次调用都重新 `JsonSerializer.Serialize` + `Encoding.UTF8.GetBytes`，而它在 `DrainRetryPrefixes` 里会被逐个前缀各调一次（重试路径上）。数据量小，但这是"删除失败 → 每秒重试一次"时唯一会反复分配的地方。 |
| D10 | `QbarIndex.cs:5087–5099` | P/Invoke 的 `byte[] json` 用 `(nuint)json.Length` 传长度 —— 这里 `json.Length` 是**字节数**（`GetBytes` 的结果），口径正确；但签名里 `byte[]` + 显式长度这两个信息是冗余的，将来有人"顺手"改成 `byte[]` 单参数就会读到 `\0`。**这条不是 bug，是搬进 Delete.cs 时最容易被人"优化"掉的一行。** |
