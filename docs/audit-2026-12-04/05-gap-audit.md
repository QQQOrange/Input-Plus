# 05 · 补审未覆盖代码 + 上游一致性对照（2026-12-04）

> 审查人：架构师（高见远）
> 范围：**只读**。未改任何源文件、未执行 git 写操作、未构建、未运行 exe。
> 基线：v1.7.96 / HEAD `8134a48` / 工作区干净。
> 与前四份报告的关系：**只写增量**。01/02/03/04 的 36 条结论不重复；本报告只覆盖那四份明确声明"未覆盖"的区域，以及用户要求的六个上游一致性对照。

---

## 0. 本轮实际覆盖了什么（诚实边界）

| 区域 | 本轮状态 |
|---|---|
| `Core/Qbar/QbarIndex.cs`（2308 行） | **全文逐段读完**（1–2308），5 条新发现 |
| `Core/Qbar/Search/TantivyApi.cs`（558 行） | **全文读完** |
| `Core/Settings/StartupManager.cs`（458 行） | **全文读完**，4 条新发现 |
| `Core/Settings/StartupTask.cs`（432 行） | **全文读完** |
| `Core/Qbar/Content/ContentIndex.cs` | 读关键路径（打开/重建/清理），1 条新发现 |
| `Modules/HoldDrag/Core/AltDragSink.cs` | 读 `WriteWindow` 等待策略段 |
| `src/ipglass/src/shaders.rs` | 读 `rotUv` / `sdRoundRect` / `DirLight` / `main` 着色主体 |
| `src/ipidx/src/lib.rs` | 读 schema / tokenizer / merge policy / `gram_query` / `run_fuzzy` / `ipidx_open` / `ipidx_close` / `run_search` |
| `src/iphook/src/lib.rs` | 读 `SWALLOWED_DOWN` 全部读写点 + `iphook_release_mods_now` |
| 383/409 处空 `catch {}` | **全量列举 + 分级**，只列需要改的 |
| 上游：tantivy / liquidDX11 / AutoHotkey / AltSnap | **本轮新做**，双侧行号 |
| 上游：WGestures 2 / SmoothScroll | **本轮未重做**（见 §3.7 诚实声明） |
| `SuggestionProvider.cs`(1114) / `FavoriteCapture.cs`(635) / `GestureService.cs`(4378) / `QbarIndexWatcher.cs`(364) | **本轮未深审** —— 见 §7 未覆盖声明 |

---

## 1. 结论摘要（按优先级）

| # | 结论 | 级别 | 一句话 |
|---|---|---|---|
| **G-01** | `QbarIndex._scanCancelled` **只写 1 从不复位**，任何一次被取消的扫描会让本进程此后**每一轮重建都静默空转**（不写 state、不挂 watcher、不置就绪） | **P1** | 一次取消 = 索引永久不可用 |
| **G-02** | Worker 的 **5 个失败/取消出口全部不复位 `_started`**，索引一旦失败就永久失能，且此后**每个按键**在后台查询线程上白等 4.5 秒 | **P1** | 失败不可恢复 + 每键 4.5s |
| **G-03** | 「重建索引」的 generation **差一**（`RequestRebuild` 返回 G+1，Worker 跑的是 G+2），`IsRebuildDone` 恒假 → 按钮永远报告"还在建/没建起来"，而索引其实建完了 | **P2** | v1.7.13 修的那条换了个形态 |
| **G-04** | 重建**不等上一轮 Worker 退出**就 `TryClearIndex()` 删段文件，且该删除**不持 `WriteGate`**；`MarkDirtyAndRescan` 的重扫线程会拿到**换过的**新 token 继续提交 → 提交与删除并发 | **P2** | 索引目录半删 |
| **G-05** | `ContentIndex.cs:400-402` 的"清目录三连"全是空 catch，删不掉也当删掉了，然后在**残缺目录**上重开 | **P2** | 与 `QbarIndex` 的严格自愈不对称 |
| **G-06** | `StartupTask.Exists()` 把**任何** COM 异常当成"任务不存在"，且**不回退 schtasks** → 可导致 Run 键与计划任务并存（每次登录两个实例），或「关闭自启」静默成功而任务仍在 | **P2** | 正是 `StartupManager.cs:39-44` 记的现场 |
| **G-07** | `StartupTask.Run()` 的 8 秒超时**对 `ReadToEnd()` 死锁无效**（`WaitForExit` 在两个 `ReadToEnd` 之后），而 `Exists()` 在**UI 线程**上被调用 | **P2** | 死锁时无超时，UI 冻结 |
| **G-08** | `WriteTaskExe` 空 catch + `ReadTaskExe` 把"读失败"与"没写过"混同 → 记号一丢，**每次启动都重建计划任务** | **P2** | 静默废掉 `:385-386` 的设计意图 |
| **G-09** | `PreferredLaunchPath()` 的 `try` 块是空的、`catch {}` 不可达；XML 注释仍在描述已删除的"启动器" | **P3** | 注释漂移 |
| **G-10** | `QbarIndex.ScanRootParallel`（`:977-984`）**零引用死代码** | **P3** | Worker 在 `:727` 直接调 `ScanRoot` |
| **G-11** | `Modules/HoldDrag/Platform/Native.cs:1262 GetRefreshRate()` **零调用点**；AltSnap 用 `ASleep(conf.RefreshRate)` 做帧节流，本项目只等 `WM_SYNCPAINT` | **P3** | 上游有、本项目没接上 |

**上游一致性总评**：六个功能里 **4 个判定为「一致或本项目更优」**（tantivy / liquidDX11 着色器 / AutoHotkey SendLevel / AltSnap 等待策略），**2 条明确差距**：
- liquidDX11 的 **双形 metaball 混合（`blob_k` / `sdScene`）本项目完全没有实现**；
- AltSnap 的 **刷新率节流（`ASleep(RefreshRate)`）本项目有 helper 但零调用**。

---

## 2. 补审发现（逐条）

### G-01 【P1】`_scanCancelled` 一次性毒化 —— 一次取消让本进程此后所有重建静默空转

**位置**：`src/InputPlus/Core/Qbar/QbarIndex.cs:170`（声明）、`:731`（**唯一**写点）、`:741`（读点）

**证据**（全仓 `grep -n "_scanCancelled"` 只有 3 处命中）：

```
170:    private static int _scanCancelled;
731:                        else Volatile.Write(ref _scanCancelled, 1);
741:            if (cancelled || Volatile.Read(ref _scanCancelled) == 1)
```

**没有任何地方把它写回 0** —— 包括 `ResetForTest`（`:2190-2207`，清了 `_doneGeneration`/`_forceRebuild` 但没清它）。

**根因**：`ScanRoot` 返回 `false` 有两条路径 —— `:890`（`token.IsCancellationRequested || generation != Volatile.Read(ref _generation)`）和 `:911`（条目循环里的 token 检查）。而 `:731` 把"这一轮有一个根没扫完"记成**进程级、一次性、不可逆**的标志。

**可复现的触发路径（任选其一）**：
1. **用户连点两次「重建索引」**。第二次 `RequestRebuild` 在 `:459` `_cts?.Cancel()` + `:460` `++_generation`；第一次的 `ScanRoot` 立刻返回 false → `:731` 置 1。
2. **空闲释放撞上建索引**。`IdleTick`（`:345`）判据是 `_started == 1 || _ready == 1` —— 建索引期间 `_started` 恒为 1。`RequestRebuild` **不调 `Touch()`**，所以若上次 `Touch()` 距今已接近 30 分钟，点下重建后几分钟内 `IdleTick` 就会 `Sleep()` → `Stop()`（`:537` 取消 token）→ `ScanRoot` 返回 false → 置 1。
3. 退出时 `App.xaml.cs:1291 QbarIndex.Stop()`（进程本来就要结束，可忽略）。

**影响**：下一轮 Worker 走的是"全量重建"这条路（`state.json` 停在 `:672` 写的 `Done=false`，所以 `reusable` 必为假），扫完整盘后到 `:741`：

```csharp
741→            if (cancelled || Volatile.Read(ref _scanCancelled) == 1)
742→            {
743→                Volatile.Write(ref _building, 0);
744→                return;          // ← 直接返回
745→            }
```

于是：**不写 `state.json`（`Done` 永远停在 false）、不 `StartWatchers`（`:776`）、不置 `_doneGeneration`（`:779`）、不置 `_ready`**。用户看到的是"重建按钮转了几分钟，然后说没建起来"，而 CPU 白烧了一整轮全盘扫描。**每次点重建都一样，直到重启进程。**

**修复方案**（3 行）：
```csharp
// Worker 进入全量重建路径后、Parallel.ForEach 之前
Volatile.Write(ref _scanCancelled, 0);
```
并在 `ResetForTest` 里一并清掉。更稳的写法是把 `_scanCancelled` 从 `static int` 改成 `Worker` 的局部变量（它本来就只在一次 Worker 内部有意义）。

**验证方法**：纯数据层，可自动化。连续调两次 `QbarIndex.RequestRebuild()`（第二次会取消第一次），然后等第一轮结束，再调第三次并等 `RebuildStillRunning` 落定 —— 修之前第三轮不会写 `state.json`（`Done` 仍为 false）、`QbarIndex.Ready` 为 false；修之后应写 `Done=true` 且 `Ready` 为 true。

---

### G-02 【P1】Worker 的失败/取消出口全部不复位 `_started` → 索引永久失能 + 每键 4.5 秒空等

**位置**：`QbarIndex.cs` —— `_started` 的**全部**写点：`:370`（`Sleep`）、`:444`（`StartCore` catch）、`:475`（`RequestRebuild`）、`:2199`（`ResetForTest`）。

**Worker 的 5 个退出路径，没有一个复位它**：

| 出口 | 行号 | 场景 |
|---|---|---|
| `OpenEx` 失败 | `:594-601` | 索引目录被占 / 权限不足（-6 不触发自愈） |
| 清空重建后 `OpenEx` 仍失败 | `:619-626` | 同上 |
| 扫描被取消 | `:741-745` | 见 G-01 |
| `OperationCanceledException` | `:783-788` | token 取消 |
| 任意异常 | `:789-796` | 建索引抛异常 |

**影响链**（三级放大）：

1. **再也不会被唤醒**。`EnsureAwake` `:392`：
   ```csharp
   392→            if (Volatile.Read(ref _started) == 1) return;        // 已经有一个 worker 在跑
   ```
   `_started` 停在 1 → 每次"按需唤醒"都直接 return。

2. **每个按键白等 4.5 秒**。`Query` `:1429-1441`：
   ```csharp
   1432→        if (!Ready)
   1433→        {
   1434→            EnsureAwake("search");       // ← 上面那条让它变成空操作
   1438→            WaitReady(4_500);            // ← 15ms 一轮死等到超时
   1439→        }
   ```
   `_ready` 没人置 1，`WaitReady`（`:405-409`）必然跑满 4.5 秒。Qbar 每敲一个字符就在后台查询线程上烧 4.5 秒并返回空结果 —— 用户看到的是"搜索彻底没反应"，而且 CPU 上有 15ms 粒度的空转唤醒。

3. **写入闸门也失效**。`Delete`/`Upsert` `:1152` / `:1159`：
   ```csharp
   1152→        if (Volatile.Read(ref _lazy) == 1 && Volatile.Read(ref _started) == 0) return;
   ```
   本意是"休眠时不写，交给下次唤醒的快照 diff"。`_started` 卡在 1 → 这道闸永远不生效，watcher 已停但写入路径以为索引开着。

**根因**：`StartCore` 用 `CompareExchange(ref _started, 1, 0)`（`:416`）当"单例 worker"标志，但**只有 `StartCore` 自己的 catch 负责归还**。Worker 是另一个线程，它的失败出口不知道要还这个标志。

**修复方案**：在 Worker 的 `finally` 里统一归还（`Worker` 只有一个入口、一个 `try`）：

```csharp
private static void Worker(string[] roots, int generation)
{
    Volatile.Write(ref _starting, 1);
    try { /* 现有全部逻辑 */ }
    catch (OperationCanceledException) { ... }
    catch (Exception ex) { ... }
    finally
    {
        // 只有"这一代"还归我们时才归还，避免踩掉 StartCore 刚拉起的新一轮
        if (generation == Volatile.Read(ref _generation))
            Interlocked.Exchange(ref _started, 0);
    }
}
```
`generation` 判据是必须的：`RequestRebuild` 会先 `:475` 清 `_started` 再 `StartCore` 拉新线程，旧 Worker 收尾时不能把新一轮的标志清掉。

**验证方法**：可自动化（并发压力）。用 `CLP_NO_INDEX` 之外的方式让 `OpenEx` 返回 -6（把索引目录设成只读），起进程 → `QbarIndex.Status` 应为"索引打开失败"；随后解除只读并调 `RequestRebuild()` —— 修之前 `_started` 仍为 1、`Ready` 永远 false；修之后应能正常建起来。另加一条断言：`QbarIndex.Search` 在索引未就绪时的耗时不应超过 `4500ms + ε`。

---

### G-03 【P2】「重建索引」的 generation 差一 —— 按钮永远等不到"建完了"

**位置**：`QbarIndex.cs:452-489`（`RequestRebuild`）、`:412-448`（`StartCore`）、`:500-501`（`IsRebuildDone`）、`:779`（Worker 写 `_doneGeneration`）

**证据 —— 逐步追踪 generation**：

| 步骤 | 行号 | 代码 | `_generation` |
|---|---|---|---|
| `RequestRebuild` 进锁 | `:460` | `generation = ++_generation;` | G → **G+1**（返回 G+1） |
| `RequestRebuild` 末尾 | `:482` | `StartCore();` | |
| `StartCore` 进锁 | `:424` | `_generation++;` | G+1 → **G+2** |
| `StartCore` 起线程 | `:427` | `Worker(roots, Volatile.Read(ref _generation))` | Worker 拿到 **G+2** |
| Worker 建完 | `:779` | `Volatile.Write(ref _doneGeneration, generation);` | 写入 **G+2** |

调用方 `QbarSettingsView.xaml.cs:2311` 拿到的 `generation` 是 **G+1**，而 `IsRebuildDone`（`:501`）比的是 `_doneGeneration (G+2) == G+1` —— **恒假**。

**影响**：`QbarSettingsView.xaml.cs:2317-2331` 的等待循环在 `Building`/`Starting` 落定后立刻退出，`done` 恒为 false，用户看到：

```
索引还在建，这一页会自动更新；建完之前搜索只覆盖已经入库的部分。
```

而索引 40 秒后**确实建完了**，只是永远没人通知。这正是 v1.7.13 想修的那条（`:492-499` 的注释："用户看到的就是『点了一下就提示已就绪，但什么都没重建』"）—— 这次是真重建了，但**完成回报永远是失败**。

**为什么自检测不出来**：`SelfTest.QbarIndexButtons.cs:21-23` 只验证纯函数的三个假值（`0` / `-3` / `987654`），没有任何一条走真实的 `RequestRebuild → StartCore → Worker` 链路。

**修复方案**（二选一，A 更小）：
- **A**：`RequestRebuild` 在 `StartCore()` **之后**再读一次：
  ```csharp
  StartCore();
  generation = Volatile.Read(ref _generation);
  ```
- **B**：让 `StartCore` 接受一个 `bool bumpGeneration` 参数，`RequestRebuild` 传 false（它已经在 `:460` 自增过了）。

**验证方法**：可自动化。在自检里造一棵夹具树（`PublishForTest`），调 `RequestRebuild()` 拿到 generation，`WaitRescansForTest` / 轮询 `Building==false` 后断言 `IsRebuildDone(generation) == true`。修之前必红。

---

### G-04 【P2】重建不等上一轮 Worker 退出就清空索引目录，且删除不持 `WriteGate`

**位置**：`QbarIndex.cs:452-489`（`RequestRebuild`）、`:2263-2278`（`TryClearIndex`）、`:615-627`（Worker 里的清空重建）、`:1651-1675`（`MarkDirtyAndRescan`）

**证据**：

`RequestRebuild` 只取消、不等待：
```csharp
457→            lock (Gate)
458→            {
459→                _cts?.Cancel();
460→                generation = ++_generation;
467→                Volatile.Write(ref _forceRebuild, 1);
468→            }
...
482→            StartCore();      // ← 立刻起新 Worker，旧 Worker 还在收尾
```

`TryClearIndex` 在 Worker 里裸调，**不在 `WriteGate` 里**：
```csharp
2263→    private static void TryClearIndex(string dir)
2264→    {
2265→        try
2266→        {
2267→            if (!Directory.Exists(dir)) { Directory.CreateDirectory(dir); return; }
2268→            foreach (string file in Directory.EnumerateFiles(dir))
2269→            {
2270→                try { File.Delete(file); } catch { }      // ← 逐个删，失败静默
2271→            }
```
（`:617-618` 与 `:828-829` 两处调用点都不持锁。）

**并发写者**（全部持 `WriteGate` 走 `ApplyAndCommitLocked` / `CommitLocked`）：
- `MarkDirtyAndRescan` `:1656` `ThreadPool.QueueUserWorkItem` —— watcher 溢出/句柄失效时整根重扫，结尾 `:1666 Flush(force: true)`
- `CalibrateFromStamps` 的后台 Task `:645-663`
- `OnWatcherBatch`（watcher 线程）`:1623-1634`

**具体交错**（可复现）：

1. watcher 溢出 → `MarkDirtyAndRescan("D:\\")` 入队 ThreadPool。
2. 用户点「重建索引」→ `RequestRebuild` 取消**旧** token → `StartCore` 在 `:423` **换上一个新 CTS**。
3. 重扫 work item 在 `:1662` 读 `Volatile.Read(ref _cts)?.Token` → 拿到**新 token（未取消）** → 继续 `ScanRoot` + `Flush(force: true)`，正常提交。
4. 同一时刻新 Worker 走到 `:617-618`：`TantivyApi.Close()` + `TryClearIndex()` → 正在 `File.Delete` 段文件。

结果是**一次 commit 与一次目录删除并发**。

**影响**：`TryClearIndex` 的逐个 `File.Delete` 失败被空 catch 吞掉（`:2270`、`:2274`），会留下"删了一半"的目录；紧接着 `:619 OpenIndexWithRecovery` 可能返回 -4/-7（走自愈再清一次，能救回来），也可能**刚好**读到一个 commit 写出的新 `meta.json` + 被删的旧段 → 下次启动 `FileDoesNotExist("*.term")`。这正是 `OpenIndexWithRecovery` 注释（`:801-805`）描述的故障形态，只是这次是自己造成的。

**修复方案**：
1. `TryClearIndex` 移进 `lock (WriteGate)`（与 `ApplyAndCommitLocked` 同锁），保证"没有任何线程正在提交"。
2. `MarkDirtyAndRescan` 的 work item 在 `Flush(force: true)` 之前再核一次 `generation`（与 `ScanRoot` `:890` 的判据一致），让重建能真正取消它。
3. `RequestRebuild` 可选：`Task.Run(() => { 旧 worker.Join(timeout) })` 再 `StartCore`（成本更高，建议先做 1+2）。

**验证方法**：半自动。用 `InjectStampForTest` 造一个不存在的目录触发 `MarkDirtyAndRescan`，同时调 `RequestRebuild()`，跑 20 轮，断言每轮结束后 `OpenIndexWithRecovery` 的首次 `OpenEx` 返回 0（不触发自愈）。

---

### G-05 【P2】`ContentIndex` 的"清目录三连"全是空 catch —— 在残缺目录上重开

**位置**：`src/InputPlus/Core/Qbar/Content/ContentIndex.cs:398-402`

```csharp
398→                CoreLog.Warn($"打开正文索引失败（{rc}）：{_problem}；清掉索引目录重建一次");
399→                ContentNative.Close();
400→                try { if (File.Exists(StatePath)) File.Delete(StatePath); } catch { }
401→                try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch { }
402→                try { Directory.CreateDirectory(_dir); } catch { }
```

**问题**：`Directory.Delete(recursive: true)` 失败（目录被另一进程占着、杀软捏住、只读属性）时**静默过去**，然后 `:402` 也不校验结果，`:403` 之后直接重开。目录里留着半删的 `meta.json` + 残缺段。

**与文件名索引的不对称**：`QbarIndex.OpenIndexWithRecovery`（`:814-839`）对这件事有严格判据 —— 只有 -4/-7 才清空，且清空后**再 `OpenEx` 一次并检查返回码**（`:836-838`），`healed` 为真时调用方必须当"没有可沿用的索引"。`ContentIndex` 这条路没有任何等价校验。

**影响**：正文索引可能长期处于"打开成功但内容残缺"（搜索漏结果，用户以为文件里没有那个词），或反复在同一个坏目录上失败。

**修复方案**：
```csharp
try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); }
catch (Exception ex)
{
    _problem = "正文索引目录删不掉（可能被占用）：" + ex.Message;
    CoreLog.Warn(_problem);
    return;                 // 删不掉就不重开，保留旧状态等下次
}
Directory.CreateDirectory(_dir);   // 失败要抛/要记，不能吞
```

**验证方法**：把正文索引目录设成只读（或用一个仍打开的文件句柄占住它），触发一次 `ContentIndex` 重建 —— 修之前会"成功"但内容残缺；修之后应留下明确的 `_problem` 且不破坏目录。

---

### G-06 【P2】`StartupTask.Exists()` 把"读不到任务"当成"任务不存在"，且不回退 schtasks

**位置**：`src/InputPlus/Core/Settings/StartupTask.cs:49-71`

```csharp
49→    public static bool Exists()
50→    {
51→        /* COM 优先：不起外部进程、不受命令行黑名单影响。
52→         * 只有在 COM 不可用时才退回 schtasks。 */
53→        if (!SkipCom)
54→        {
55→            var svc = TryConnect();
56→            if (svc != null)
57→            {
58→                try
59→                {
60→                    dynamic root = svc.GetFolder("\\");
61→                    root.GetTask(TaskName);
62→                    return true;
63→                }
64→                catch { return false; }        // 不存在时 GetTask 抛 COM 异常
65→                finally { Release(svc); }
66→            }
67→        }
68→
69→        var r = Run(new[] { "schtasks.exe", "/Query", "/TN", TaskName });
70→        return r.Code == 0;
71→    }
```

**问题**：`:64` 把**任何** COM 异常都判成"任务不存在"，而 `GetTask` 抛的异常至少有四类：任务确实不存在、**访问被拒**（`E_ACCESSDENIED`）、任务文件损坏、Task Scheduler 服务状态异常。而且这里**直接 return，不回退 `:69` 的 `schtasks /Query`** —— 与 `:51-52` 的注释自相矛盾：注释说"只有在 COM 不可用时才退回 schtasks"，但 COM **可用**而 `GetTask` 失败时并不退回。

**后果 ① —— 每次登录起两个实例**（`StartupManager.cs:323-344`）：

```csharp
336→            /* 注册失败：没提权（用户拒绝了 UAC）或被组策略禁止。
337→             * 退回 Run 键，保证"至少还能自启"；下次以管理员启动时会自动转回任务。 */
338→            if (!StartupTask.Exists())
339→            {
340→                SetRunValue(true, exe);
```

`Exists()` 误报 false → 补写一条 Run 键，而计划任务**其实还在** → 每次登录两个实例。这正是 `StartupManager.cs:39-44` 记录的 2026-12-03 现场（"每次登录两个实例一起起来，第二个走单实例分支调 `ActivateExisting()`，于是主窗口被叫出来"），而且 `:26-27` 的设计约束就是"两种载体互斥"。

**后果 ② —— 「关闭开机自启」静默成功**（`StartupManager.cs:408-427`）：

```csharp
412→            if (!StartupTask.Exists()) { ClearTaskExe(); return true; }
```

任务存在但读不到 → 清掉 `TaskExe` 记号并**报告成功** → 用户关了自启，计划任务照样每次登录拉起 InputPlus，而设置页显示"已关闭"。这是最隐蔽的一种失败：用户以为关掉了。

**修复方案**：按 HRESULT 区分，并保留 schtasks 兜底。

```csharp
catch (COMException ex) when (ex.HResult == unchecked((int)0x80070002)   // 文件不存在
                           || ex.HResult == unchecked((int)0x80041301))  // SCHED_E_TASK_NOT_FOUND
{
    return false;                       // 真的是"没有"
}
catch (Exception ex)
{
    CoreLog.Warn("COM 查询计划任务失败，回退 schtasks：" + ex.Message);
    // 落到下面继续走 schtasks /Query
}
```

**验证方法**：可自动化（半自动）。用 `RunnerForTest` 注入一个 `schtasks /Query` 返回 0 的假实现，同时让 COM 路径抛一个非"未找到"的异常（在自检里给 `Exists()` 加一个注入点模拟 COM 异常）—— 修之前 `Exists()` 返回 false 而 `schtasks` 明明说存在；修之后应返回 true。

---

### G-07 【P2】`StartupTask.Run()` 的 8 秒超时对 `ReadToEnd()` 死锁无效，而 `Exists()` 跑在 UI 线程

**位置**：`StartupTask.cs:398-431`

```csharp
415→            using var p = Process.Start(psi);
416→            if (p == null) return (-1, "");
417→
418→            string output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
419→            if (!p.WaitForExit(8000))
420→            {
421→                try { p.Kill(entireProcessTree: true); } catch { }
422→                return (-1, "timeout");
423→            }
424→            return (p.ExitCode, output);
```

**问题**：`WaitForExit(8000)` 排在**两个 `ReadToEnd()` 之后**。经典死锁：子进程先写满 stderr 管道（默认 4KB）而阻塞，我们正阻塞在 stdout 的 `ReadToEnd()` 上等它关闭 → 互相等待，`WaitForExit` **永远走不到**，超时形同虚设。这条路径**没有任何超时**。

**调用线程是 UI 线程**（全部核实过）：

| 调用点 | 上下文 |
|---|---|
| `UI/Views/SettingsView.xaml.cs:48` `StartupBox.IsChecked = StartupManager.IsEnabled();` | 设置页加载，UI 线程 |
| `UI/Views/SettingsView.xaml.cs:765` `StartupManager.Sync(...)` | 勾选变更，UI 线程 |
| `UI/Views/SettingsView.xaml.cs:896` | 管理员模式切换，UI 线程 |
| `UI/Windows/OnboardingWindow.xaml.cs:79` | 引导页，UI 线程 |
| `UI/AppHost.cs:864-865` | 启动同步 |

**当前触发概率**：`Exists()` 优先走 COM（`:53-67`），不 spawn 进程；只有 COM 不可用（被组策略禁用 / 精简系统）时才落到 `Run()`。而 `schtasks /Query` 的输出很小，撑不满 4KB。所以**现在不会复现**。但一旦 COM 被禁用，每次打开设置页都会在 UI 线程上同步 `Process.Start("schtasks.exe")` —— 每次至少一次进程创建 + 管道等待，UI 明显卡顿；死锁则是彻底冻结。

**顺带**：`:421` 的 `try { p.Kill(...) } catch { }` —— Kill 失败（进程已退出 / 权限）被吞掉，`schtasks.exe` 继续跑而调用方已经返回 `(-1, "timeout")`。属于同一族的"清理失败无痕"。

**修复方案**：
```csharp
var stdout = new StringBuilder();
var stderr = new StringBuilder();
p.OutputDataReceived += (_, e) => { if (e.Data != null) stdout.AppendLine(e.Data); };
p.ErrorDataReceived  += (_, e) => { if (e.Data != null) stderr.AppendLine(e.Data); };
p.BeginOutputReadLine();
p.BeginErrorReadLine();
if (!p.WaitForExit(8000))
{
    try { p.Kill(entireProcessTree: true); } catch (Exception ex) { CoreLog.Warn("终止 schtasks 失败：" + ex.Message); }
    return (-1, "timeout");
}
p.WaitForExit();          // 让异步读收尾（.NET 5+ 不阻塞）
return (p.ExitCode, stdout.ToString() + stderr.ToString());
```
并把 `SettingsView.xaml.cs:48` 的 `IsEnabled()` 挪到 `Task.Run` + `Dispatcher.BeginInvoke` 回填。

**验证方法**：`RunnerForTest` 注入一个"写 1MB 到 stderr 后 sleep 30s"的假进程（可用一个 `cmd /c` 脚本），断言 `Run()` 在 8~10 秒内返回 `(-1, "timeout")`。修之前会挂死。

---

### G-08 【P2】`WriteTaskExe` 的空 catch 让"避免每次启动重建任务"的机制静默失效

**位置**：`StartupManager.cs:429-457`

```csharp
429→    private static string ReadTaskExe()
430→    {
431→        try
432→        {
433→            using var k = Registry.CurrentUser.OpenSubKey(StateKey);
434→            return (k?.GetValue(TaskExeValue) as string) ?? "";
435→        }
436→        catch { return ""; }        // ← "读失败" 与 "没写过" 混为一谈
437→    }
438→
439→    private static void WriteTaskExe(string exe)
440→    {
441→        try
442→        {
443→            using var k = Registry.CurrentUser.CreateSubKey(StateKey);
444→            k?.SetValue(TaskExeValue, exe);
445→        }
446→        catch { }                   // ← 失败无痕，但调用方仍返回 true
447→    }
```

`EnsureTask` 在写完记号后无条件返回成功：

```csharp
403→        if (!StartupTask.Create(exe)) return false;
404→        WriteTaskExe(exe);
405→        return true;
```

**影响**：`HKCU\Software\InputPlus` 不可写（组策略锁了 HKCU\Software、或便携版跑在受限账户）时，记号永远写不进去。下次启动：

```
392→        bool samePath = string.Equals(ReadTaskExe(), exe, ...);   // "" != exe → false
396→        if (!TaskNeedsCreate(samePath, exists, workDirKnown, workDir)) return true;
```
`TaskNeedsCreate`（`:373-379`）第二行 `if (!samePath) return true;` → **恒真** → 每次启动都 `StartupTask.Create(exe)`。

而 `:385-386` 的注释明说了这正是要避免的：

> 用注册表记号避免每次都重建（重建本身只要几十毫秒，但会让**任务计划程序里的"上次运行结果"一直重置**）。

**修复方案**：`WriteTaskExe` 返回 bool 并让 `EnsureTask` 感知；失败至少要 `CoreLog.Warn`：

```csharp
private static bool WriteTaskExe(string exe)
{
    try
    {
        using var k = Registry.CurrentUser.CreateSubKey(StateKey);
        if (k == null) { CoreLog.Warn("开机自启：写不了 HKCU\\Software\\InputPlus\\TaskExe"); return false; }
        k.SetValue(TaskExeValue, exe);
        return true;
    }
    catch (Exception ex) { CoreLog.Warn("开机自启：写 TaskExe 失败：" + ex.Message); return false; }
}
```
`ReadTaskExe` 同样应把"读失败"与"空"分开（返回 `(bool ok, string value)`）。

**验证方法**：可自动化。用 `Registry.CurrentUser` 的重定向（自检进程跑在 `INPUTPLUS_DATA` 沙箱里时 `ApplyStartupSetting` 整段跳过，见 `AppHost.cs:846-852`）—— 所以更简单的做法是把 `ReadTaskExe`/`WriteTaskExe` 抽成可注入的接口，自检里注入"写失败"实现，断言 `EnsureTask` 不会在连续两次启动里都重建。

---

### G-09 【P3】`PreferredLaunchPath()` 的 try 块是空的，`catch {}` 不可达；注释仍在描述已删除的"启动器"

**位置**：`StartupManager.cs:199-216`

```csharp
199→    /// <summary>
200→    /// 开机自启该指向哪个 exe。
201→    ///
202→    /// 优先**启动器**（InputPlus.exe）：它先检查 .NET 运行时，
203→    /// 缺了会弹中文提示 —— 否则开机后什么都没发生，用户根本不知道原因。
204→    /// 没有启动器（老版本 / 手工只拷了主程序）时退回当前进程。
205→    /// </summary>
206→    private static string PreferredLaunchPath()
207→    {
208→        try
209→        {
210→            // 只有一个 exe，自启就写它自己。
211→            // 早期版本这里会去找"启动器"，现在没有那东西了。
212→        }
213→        catch { }   /* 预期内：探测/重试型，失败即视为无结果 */
214→
215→        return Environment.ProcessPath ?? "";
216→    }
```

**问题**：`try` 块里只有注释，**没有任何可抛异常的语句**，`catch {}` 永远不可达。同时 `:202-204` 的 XML 注释仍在描述一个已经不存在的"启动器"。

**影响**：无功能影响（`Environment.ProcessPath ?? ""` 是对的）。属于注释漂移 + 死 catch，会误导后续维护者以为这里有探测逻辑。

**修复方案**：删掉 try/catch，把注释改成"自启指向当前进程（已无独立启动器）"。

---

### G-10 【P3】`QbarIndex.ScanRootParallel` 是零引用死代码

**位置**：`QbarIndex.cs:976-984`

```csharp
976→    /// <summary>扫一个根并把统计合到全局计数上（供并行扫多个根用）。</summary>
977→    private static bool ScanRootParallel(string root, CancellationToken token, int generation)
978→    {
979→        long files = 0, dirs = 0;
980→        bool ok = ScanRoot(root, ref files, ref dirs, token, generation);
981→        Interlocked.Add(ref _scanFiles, files);
982→        Interlocked.Add(ref _scanDirs, dirs);
983→        return ok;
984→    }
```

**证据**：`grep -rn "ScanRootParallel" --include=*.cs .` 只有这一处（定义）。Worker 在 `:727` 直接调 `ScanRoot(root, ref f, ref d, token, generation)` 并在 `:728-729` 自己做 `Interlocked.Add`。

**修复方案**：删掉。

---

### G-11 【P3】`GetRefreshRate()` 零调用点 —— AltSnap 的帧节流没接上

**位置**：`src/InputPlus/Modules/HoldDrag/Platform/Native.cs:1262`（定义）

**证据**：`grep -rn "GetRefreshRate\|RefreshRate" --include=*.cs .`（排除 obj/bin）**只有这一行**，没有任何调用点。

**上游对照**（AltSnap `hooks.c`）：

| 上游 | 行号 | 内容 |
|---|---|---|
| 配置项 | `hooks.c:251`、`:363` | `UCHAR RefreshRate;` / `{ "RefreshRate", 0 }` |
| 抽帧后节流 | `hooks.c:879` | `if (conf.RefreshRate) ASleep(conf.RefreshRate);` |
| 写窗口后节流 | `hooks.c:1496` | `if (conf.RefreshRate) ASleep(conf.RefreshRate); // Accurate!!!` |

本项目 `AltDragSink.WriteWindow`（`:1516-1545`）只做 `SetWindowPos(SWP_ASYNCWINDOWPOS)` + `SendMessageTimeoutW(WM_SYNCPAINT)`，**没有任何刷新率节流**。

**影响**：本项目靠 `WM_SYNCPAINT` 隐式同步。目标窗口**不处理** `WM_SYNCPAINT` 时（很多自绘窗口、WPF 窗口、DirectComposition 窗口都不处理），`:1526` 的 `SendMessageTimeout` 会白等满 120ms，`_syncPaintMisses` 涨到 3 之后放弃等待 —— 之后每一帧都是"投递出去就不管"，窗口可能明显落后光标。AltSnap 在这种情况下还有 `ASleep(RefreshRate)` 兜底，本项目没有。

**修复方案**：在 `:1537`（"又同步上了"分支之外，即 `_syncPaintMisses >= SyncPaintMaxMisses` 的降级路径）里加一次 `Thread.Sleep(GetRefreshRate())` 的等价物（按 `1000/Hz` ms），把"等不到 WM_SYNCPAINT"从"完全不等"降级成"按刷新率等"。

**验证方法**：拖一个不响应 `WM_SYNCPAINT` 的窗口（大部分 WPF 窗口），对比降级路径加节流前后的窗口跟手程度（手动）。

---

## 3. 上游一致性对照表

**四档判定**：✅ 一致 ｜ ⚠️ 不一致（语义不同）｜ ⬆️ 上游更优 ｜ ⬇️ 本项目更优

### 3.1 本地搜索（tantivy-main ↔ `src/ipidx/src/lib.rs` + `TantivyApi.cs`）

| 维度 | 判定 | 本项目 | 上游（tantivy-main） | 说明 |
|---|---|---|---|---|
| 段合并策略 | ⬇️ **本项目更优** | `lib.rs:1091` 打开时 `set_merge_policy(NoMergePolicy)`；`:183-208 arm_merge_after` 静默 180s 后装回 `LogMergePolicy::default()`；`:136-158 compact_smallest_batch` 每次只合**最小的 8 段**，每批间隔 45s、每会话最多 6 批（`:131-133`） | `LogMergePolicy` 默认 `min_num_segments = 8`，无静默期、无分批（`src/indexer/merge_policy.rs`） | 本项目是**在上游策略之上加了一层"开机静默期 + 分批可累积"**。注释 `:101-130` 记录了两次真机事故（2.1 GB / 7.8 核；段数 200+ 时一次全量合并跑十几分钟且跨会话不收敛）。上游没有这个概念。 |
| 合并内存约束 | ⬇️ **本项目更优** | `lib.rs:1078-1088` 显式**不**开 `set_del_docs_ratio_before_merge(0.3)`，注释记录开启后工作集 22.6 GB / CPU 417% 的事故 | `LogMergePolicy` 默认 `del_docs_ratio_before_merge = 1.0`（等于不按删除比例触发），但上游**不提供**"显式关掉它并说明原因"这种用法 | 语义等价（都等于不按删除比例合并），本项目把结论写进了代码注释。代价是索引目录不会因删除而变小 —— 已由 `QbarIndex.MaybeSuggestCompact`（`:1520-1530`）在 UI 侧补偿。 |
| schema：ngram 字段 | ✅ **一致** | `lib.rs:377-393`：`path`/`name`/`dir`/`pinyin`/`pinyin_initials` 用自建 `cjk_ngram`；`pathid`/`name_raw`/`ext` 用 `raw` | tantivy 提供 `NgramTokenizer`、`RawTokenizer`、`LowerCaser`、`RemoveLongFilter` 全部为上游组件 | 用法与上游一致。自建注册（`:1037-1040 register_tokenizers`）是上游标准 API。 |
| `IndexRecordOption::Basic` + `set_fieldnorms(false)` | ⬇️ **本项目更优** | `lib.rs:392-405 ngram_options()`：`Basic` + `set_fieldnorms(false)`；`gram_query` `:1691-1716` 读也用 `Basic` | 上游 `TextFieldIndexing::default()` 是 `WithFreqsAndPositions` + fieldnorms | 本项目刻意降级：注释 `:1694-1700` 说明"真正的相关性排序在 C# 的 `QbarNameScore` 里，ngram 上的词频跟『这个文件名更像用户要找的』没关系，纯属白算"。语义上等价（`Basic` 的 BooleanQuery 仍是正确的超集过滤），且省掉 BM25 的算力与索引体积。**读侧与写侧的 `Basic` 严格配对**（`:1694` 的注释明说"继续按 WithFreqs 读会拿错布局"）—— 已逐行核实配对正确。 |
| `name_raw` 大小写 | ✅ **一致（已核实）** | 索引侧 `lib.rs:1193` `doc.add_text(f.name_raw, &name.to_lowercase())`；查询侧 `:1843-1845` `spec.terms.join("").to_lowercase()` | `raw` tokenizer **不做**大小写归一 | **我一开始怀疑这是个 bug**（`raw_options()` 没挂 `LowerCaser`，而 `run_fuzzy` 用小写词条去查），逐行核实后确认：项目在 Rust 侧**手工小写化**了写入值，查询侧同样小写化，两边配对。`pathid` 同理（`:1191` 写、`:1413` `delete_term` 也小写化）。**判定无问题**，但这是"约定而非机制"—— 若将来有人给 `raw_options()` 加上 `LowerCaser` 或去掉 `:1193` 的 `to_lowercase()`，会静默错配。建议加一条自检断言。 |
| `FuzzyTermQuery` | ✅ **一致** | `lib.rs:1846` `FuzzyTermQuery::new(term, 1, true)`（编辑距离 1、换位算 1），只对 `name_raw` 用，且只在子序列候选为空时兜底（`:1842`） | 上游 `FuzzyTermQuery::new(term, distance, transposition_cost_one)` | 用法一致。`name_raw` 是 `raw_options()`（**保留 fieldnorms**），满足 `FuzzyTermQuery` 的评分前提。 |
| `IndexWriter::merge` 语义 | ✅ **一致（已核实）** | `lib.rs:156` `let _ = engine.writer.merge(&batch);` —— 拿完 `FutureResult` 就丢 | `src/indexer/index_writer.rs:536-541`：`pub fn merge(&mut self, segment_ids) -> FutureResult<Option<SegmentMeta>>` —— `segment_updater.start_merge(merge_operation)`，**立即返回** | **我一开始怀疑 `compact_smallest_batch` 会在持 `ENGINE` 锁的情况下阻塞整个合并时长**（那样 `run_search` `:1551` 也要 `ENGINE` 锁 → 合并期间搜索全卡）。核实上游 `merge()` 返回 `FutureResult`（非阻塞）后**判定无问题**。`ipidx_close`（`:1136-1150`）确实在持锁时做 `commit()` + `wait_merging_threads()`，但 close 本来就该是破坏性操作。 |
| FFI 并发安全 | ✅ **一致（已核实）** | `lib.rs:98` `static ENGINE: Mutex<Option<Engine>>`；`run_search` `:1551-1562` **全程持锁**；`ipidx_close` `:1138-1147` 持锁 `take()` | — | 托管侧 `TantivyApi`（558 行）**一把锁都没有**，但所有并发都收敛在 Rust 的 `ENGINE` 互斥上：`ipidx_close` 与 `ipidx_search` 天然串行，**不存在 use-after-free**。唯一影响是 `ipidx_close` 持锁期间搜索会等（`Sleep()` 空闲释放时可见），属可接受。 |
| 查询下推完整性 | ✅ **一致** | `run_search` `:1564-1621`：拼音检索也下推 `ext`（`:1586-1602`）、`size`（`:1603-1607`）、`files/dirs`（`:1608-1616`），注释明说"否则 ext:/date: 会被绕过" | — | 已逐行核实：拼音路径的 `filters` 用 `Occur::Should` 包一层再 `Must`（`:1600-1602`），语义正确。 |

**tantivy 侧差距结论**：**没有发现功能差距**。本项目在合并策略与索引选项上做了两处有事故记录支撑的偏离，方向都是"更省资源"，且已核实读/写两侧配对正确。

### 3.2 液态磨砂（liquidDX11-main ↔ `src/ipglass/src/shaders.rs` + `lib.rs`）

| 维度 | 判定 | 本项目 | 上游（liquidDX11） | 说明 |
|---|---|---|---|---|
| `rotUv` 旋转方向 | ✅ **一致（逐行验证）** | `shaders.rs:201-206`：`ROT<1.5 → (d.y, 1-d.x)`；`<2.5 → (1-d.x, 1-d.y)`；`else → (1-d.y, d.x)`；`lib.rs:1113-1114` `mat15[0] = rotation.saturating_sub(1).min(3)` | 上游**完全没有旋转处理**（grep 全仓无 `rotat` 相关着色器代码，它是 ImGui 应用，不做 Desktop Duplication） | **本轮按要求逐行推导了方向**：y-down 归一化空间里"源图顺时针转 90°"的正向映射是 `(sx,sy) → (1-sy, sx)`（左上角 (0,0) → 右上角 (1,0)，符合顺时针），求逆得源坐标 `(dy, 1-dx)` —— 与 `ROT=1` 的返回值**完全一致**。180° 与 270° 同样验证通过。DXGI 枚举 `ROTATE90=2` → `mat15[0]=1` 的映射（`lib.rs:1114`）也正确。**判定无问题。** |
| `rotUv` 调用点（方向向量） | ✅ **一致** | `shaders.rs:377-382`：`d1 = rotUv(baseUv + cdir); baseUv = rotUv(baseUv); cdir = d1 - baseUv;` | — | 旋转是仿射的，转一次 `baseUv+cdir` 再做差即得转过的方向向量，`baseUv ± cdir` 等价于 `rot(d0 ± cdir)`。注释 `:374-376` 推导正确。 |
| **`blob_k` 双形 metaball 混合** | ⬆️ **上游更优（本项目完全缺失）** | **`grep -rn "blob" src/ipglass/ src/InputPlus/Core/Glass/` 在着色器/托管侧零命中**（只有 `ID3DBlob` 编译产物与一句无关注释）；`shaders.rs:282` 只有 `sdRoundRect(p, hs, r)` | `shaders.h:181-192 sdScene()`：`if (blob_k > 0.001) { dA = sdRoundedRect(p - (blob1_center - widget_center), ...); dB = ...; h = saturate(0.5 + 0.5*(dB-dA)/blob_k); return lerp(dB, dA, h) - blob_k*h*(1-h); }`；参数由 `glass.cpp:342-346` 定义、`:522-526` 逐帧写入 | **这是本轮找到的唯一一条"上游有而本项目完全没实现"的着色器能力。** 它让两个圆角矩形像水滴一样融合/分离。Qbar 若要做"chip 展开成面板"或"两个面板吸在一起"的液态过渡，必须先补这个。**注意**：`sdScene` 在上游同时被 `d`、阴影 `dS`（`:242`）、法线 `dx/dy`（`:247-249`）三处调用，所以补的时候要三处一起换，不能只换 `d`。 |
| 透镜压缩（lens） | ✅ **一致** | `shaders.rs:333-338`：`lensProf = 1 - LENS_B * pow(LENS_C*e, -LENS_D*distN - LENS_A); lensScale = pow(max(lensProf, 0.001), max(LENS_POWER, 0.1)); effClient = lerp(client, center+(client-center)*lensScale, saturate(LENS))` | `shaders.h:263-267`：`lensProf = 1 - edge_p9.x * pow(edge_p9.y*2.71828183, -edge_p9.z*distN - edge_p8.w); lensScale = pow(max(lensProf, 0.001), edge_p8.z); effClient = lerp(i.client, lensClient, saturate(edge_p8.y))` | 公式逐项对应（`LENS_A↔edge_p8.w`、`LENS_B↔edge_p9.x`、`LENS_C↔edge_p9.y`、`LENS_D↔edge_p9.z`、`LENS_POWER↔edge_p8.z`、`LENS↔edge_p8.y`）。**本项目多两处 clamp**：`max(LENS_POWER, 0.1)`（上游 `pow(x, 0)` = 1 会让透镜失效；`pow(x, 负数)` 会 NaN）。 |
| 始终存在的透镜偏移 | ✅ **一致** | `shaders.rs:349-353`：`lensBase = (client - center) * (0.05 * (1 - edge*edge)) * refScale; uvOff -= lensBase * pxToUv;` | `shaders.h:260`：`lens = (i.client - widget_center) * (0.05 * (1.0 - edge*edge)) * refScale;`；`:271` `base_uv = (effClient + window_origin + refr_px - lens) / desktop_size` | 系数与符号完全一致。 |
| `refScale` | ✅ **一致** | `shaders.rs:313` `clamp(44.0 / max(sizeMin, 6.0), 0.35, 1.7)` | `shaders.h:228` `clamp(44.0 / max(sizeMin, 6.0), 0.35, 1.7)` | 逐字一致。 |
| 磨砂四邻域采样 | ✅ **一致** | `shaders.rs:238-252 sampleGlass`：`tpx = 1 + frost*6 + rblur*5`；`tuv = float2(tpx,tpx) * pxToUv`；四邻域 `±tuv.x, ±tuv.y`；`lerp(c, ft*0.25, saturate(frost*0.7 + rblur*0.3))` | `shaders.h:280-297`：`tpx = 1 + frost*6 + smR*edge*5`；`tuv = float2(tpx/desktop_size.x, tpx/desktop_size.y)`；四邻域；`lerp(B, ft*0.25, saturate(frost*0.7 + smR*edge*0.3))` | 权重逐项一致。`tuv` 的各向异性也一致：本项目 `pxToUv = uv_scale / winPx`（`shaders.rs:342`），而 `uv_scale` 是"窗口尺寸/桌面纹理尺寸"（`:93`），所以 `pxToUv = 1/desktop_size` 逐轴 —— 与上游 `tpx/desktop_size.x` / `tpx/desktop_size.y` **等价**。 |
| `DirLight` | ⬇️ **本项目更优** | `shaders.rs:256-272`，7 个参数（多一个 `hl`）；`Lp = normalize(float3(L*0.9, max(LIGHT_H, 0.01)))`；`fr = pow(max(0,l), max(1.2, 2.0/max(F_SPREAD, 0.2)))`；`pow(saturate(dot(N3,Hh)), max(SPEC_EXP, 2.0))` | `shaders.h:194-212`，6 个参数；`Lp = normalize(float3(L*0.9, lightH))`；`pow(max(0,l), max(1.2, 2.0/fSpread))`；`pow(saturate(dot(N3,Hh)), specExp)` | 主体公式一致（`sheen * sheenAmt` 也已对齐，见 `:271`）。本项目多三处**防御性 clamp**：`LIGHT_H ≥ 0.01`（上游 `lightH=0` 时 `normalize` 出 NaN）、`F_SPREAD/B_SPREAD ≥ 0.2`（上游除零）、`SPEC_EXP ≥ 2.0`（上游 `pow(x,0)`=1 让高光变成常数）。`hl` 参数在两个调用点（`:427-428`）都传 `HIGHLIGHT`，**行为与上游的全局 `highlight` 完全等价** —— 参数化只是重构，未启用逐灯高光。 |
| 圆角半径 | ⬇️ **本项目更优** | `shaders.rs:276` `float r = min(radius_px, min(hs.x, hs.y));` | `shaders.h:220` `float r = corner_radius;` | 上游半径超过半边长时 SDF 退化（本应显示为胶囊/椭圆，实际形状错乱）；本项目 clamp 掉了。 |
| `refr_band` | ⬇️ **本项目更优** | `shaders.rs:323` `float band = max(REFR_BAND, 1.0);` | `shaders.h:254` `smoothstep(0.0, refr_band, -d)`（`refr_band` 直接用） | `smoothstep(0,0,x)` 是除零 → NaN。上游靠 `glass.cpp:290` 在 CPU 侧兜（`p.refr_band = refr > 8.0f ? refr : 8.0f`），本项目在着色器侧兜，两处都有。 |
| 投影 | ✅ **一致** | `shaders.rs:288-296`：`pS = p - float2(SHADOW_OX, SHADOW_OY); dS = sdRoundRect(pS,hs,r); saf = 1 - smoothstep(0, max(SHADOW_R,1.0), dS); shadowA = saf*saf*SHADOW_S;` + `:294-296` 早退 | `shaders.h:241-244`：`dS = sdScene(i.local - shadow_offset); saf = 1 - smoothstep(0, shadow_radius, dS); shadow_a = saf*saf*shadow_strength; if (d > shadow_radius + 2.0 && shadow_a <= 0.003) discard;` | 公式一致。两处差异：① 上游用 `discard`（跳过像素写），本项目 `:296` `return float4(0,0,0,saturate(shadowA))`（仍写一个全透明像素）—— 性能差异可忽略；② 本项目 `max(SHADOW_R, 1.0)` 又一个防御 clamp。 |
| 色彩处理 | ✅ **一致** | `shaders.rs:389-393`：`lum = dot(B, float3(0.2126, 0.7152, 0.0722)); B = lerp(lum, B, SATURATION + fresR*SAT_POP); B = (B-0.5)*CONTRAST + 0.5 + BRIGHTNESS; B = max(B, 0.0);` | `shaders.h:293-298`：逐字相同 | Rec.709 系数、`max(B,0)` 都在。 |
| `squircle` | ✅ **一致** | `shaders.rs:208-216`：`n = max(SQUIRCLE, 2.0); corner = (n <= 2.001) ? length(qm) : pow(pow(qm.x,n)+pow(qm.y,n), 1/n);` | `shaders.h:150-158`：逐字相同 | 注释 `:211-212` 还标了"参考实现把它放在 edge_p8.x，默认也是 2.0"。 |

**liquidDX11 侧差距结论**：**一条能力差距（`blob_k` 双形混合）+ 零条语义不一致**。其余 12 个维度里 6 条一致、6 条本项目更优（全部是防御性 clamp，防止 NaN/退化）。用户要求的"最终实现效果与上游相当或更优"在**静态观感**上已达成；**动态形变**（液态融合）上有缺口。

### 3.3 键盘钩子（AutoHotkey-alpha ↔ `src/iphook/src/lib.rs` + `NativeHook.cs`）

| 维度 | 判定 | 本项目 | 上游（AutoHotkey） | 说明 |
|---|---|---|---|---|
| SendLevel / 注入标记 | ⬇️ **本项目更优** | `InputSender.cs:20-31`（`TagOf(int level)`：高 32 位放 level、低 32 位放魔数）、`:40-45`（`SendLevel` 属性）、`:51`（"设成 N（≥1）之后，`SendLevel ≥ N` 的注入事件会被当成物理按键参与热键判定"）、`:447/:910/:1474/:1501/:1515/:1523/:1570/:1614/:1682` 全部写入点都带标记；`iphook/src/lib.rs:450, 488` `dwExtraInfo: INJECTION_TAG`、`:616` 读回 `kb.dwExtraInfo` | `hook.cpp:164`（"UPDATE: The foregoing can now be accomplished using SendLevel"）、`:1354/:1393`（"May affect the result due to #InputLevel"）、`:2857` `HotInputLevelAllowsFiring(MinSendLevel - 1, aEvent.dwExtraInfo, NULL)` | 机制同构（都是 `dwExtraInfo` 承载 level + 阈值判定）。`InputSender.cs:23` 的注释直接引用了 AHK 的 `KEY_IGNORE`/`SendLevel` 语义。**本项目更优的一点**：鼠标注入也带标记（`:1515/:1523/:1682`），AHK 的 SendLevel 主要覆盖键盘。另外 `:790/:800` 有专用的 `LevelSelfTest` 探针层（"认得出来，但不当用户输入"）—— 上游没有等价物。 |
| 钩子线程优先级 | ✅ **一致** | `iphook/src/lib.rs:735-737`：`TIME_CRITICAL`，注释"照 AutoHotkey hook.cpp:3880，连理由都抄它" | `hook.cpp:3880` | 已核实注释里的行号引用。 |
| 会话切换 / 锁屏 / 唤醒复位 | ⬇️ **本项目更优（覆盖面）** | `InputSafety.cs:163-192 InstallSessionWatch`：`SystemEvents.SessionSwitch`（锁屏/解锁/切换用户/远程连接）+ `PowerModeChanged(Resume)`；`:200-204 ResetAfterSessionChange` → `ReleaseAll()` + `NativeHook.ReleaseModifiersNow()` | `hook.cpp:1926-1982` 只对 **Win+L 与 Ctrl+Alt+Del 各做一次 `ResetHook(true)`**（见 `InputSafety.cs:153` 的引用） | 本项目用 `SystemEvents` 覆盖了上游没覆盖的"切换用户 / 远程桌面连接 / 睡眠唤醒"三类。**覆盖面本项目更优。** |
| **但 `SWALLOWED_DOWN` 没被清** | ⚠️ **不一致（= 已报 BUG-06，本轮独立复核确认）** | `iphook/src/lib.rs:1186-1194 iphook_release_mods_now()` 只清 `PHYS_MODS`，**没碰 `SWALLOWED_DOWN`**；`InputSafety.cs:203` → `NativeHook.cs:524-527 ReleaseModifiersNow()` → `iphook_release_mods_now`。`SWALLOWED_DOWN` 只在两处被清：`lib.rs:718-720`（`install_hook` 重装时）与 `:1152-1154`（`iphook_swallow_clear`，是另一个入口） | AHK 的 `ResetHook(true)` 是**整体复位**（`hook.cpp:1926-1982`），不区分哪张表 | **本轮按要求独立复核了 BUG-06，结论成立。** 会话切换走 `iphook_release_mods_now`，那张粘滞位图原封不动 → 锁屏前按下的被吞键，解锁后它的抬起会被误吞一次。工程师的 BUG-06 结论与修复方向正确，**建议在 `iphook_release_mods_now` 里一并清 `SWALLOWED_DOWN`**（而不是只在 C# 侧多调一次 `iphook_swallow_clear`，那会连带关掉吞键总开关）。 |

### 3.4 按住拖拽（AltSnap-main ↔ `Modules/HoldDrag/Core/AltDragSink.cs`）

| 维度 | 判定 | 本项目 | 上游（AltSnap `hooks.c`） | 说明 |
|---|---|---|---|---|
| `MOVEASYNC` 标志组合 | ✅ **一致** | `AltDragSink.cs:1521` `uint flags = moveOnly ? Native.MOVEASYNC : (Native.RESIZEFLAGS \| Native.SWP_ASYNCWINDOWPOS);` | `hooks.c:1511` `#define MOVEASYNC SWP_NOZORDER\|SWP_NOOWNERZORDER\|SWP_NOACTIVATE\|SWP_NOSIZE\|SWP_ASYNCWINDOWPOS` | 注释 `:1520` 直接标注了 `hooks.c:1508-1567` 的出处。 |
| `WM_SYNCPAINT` 等待 | ⬇️ **本项目更优（不会无限等）** | `AltDragSink.cs:1526` `SendMessageTimeoutW(_hwnd, WM_SYNCPAINT, 0, 0, 0u, 120u, out var _)` + `:1527-1537` 连续 3 次超时后本轮拖拽不再等（`_syncPaintMisses` / `SyncPaintMaxMisses=3`，`:143/:147`） | `hooks.c:1492` `if (flag&SWP_ASYNCWINDOWPOS) { //SendMessage(hwnd, WM_SYNCPAINT, 0, 0); ... }` —— 用的是**同步 `SendMessage`（无超时）** | 本项目的 `SendMessageTimeout(120ms)` + 3 次熔断**严格优于**上游的无限等待（一个不响应 `WM_SYNCPAINT` 的窗口会把 AltSnap 的钩子回调永久卡住）。**已核实 `_syncPaintMisses` 在 `:1236` 新拖拽开始时正确复位** —— 不存在"熔断跨拖拽残留"。 |
| `SendMessageTimeout` flags = `0u` | ⚠️ **不一致（= QA 冲突 6 / 12-03 P0-3，本轮复核后判定"部分成立"）** | `AltDragSink.cs:1526` 第 5 个参数 `0u`（既无 `SMTO_BLOCK=0x0001` 也无 `SMTO_ABORTIFHUNG=0x0002`），第 7 个参数 `out var _` 丢弃 | 上游用 `SendMessage`，无 flags 概念 | **我的裁定与 QA 略有出入**：QA 说"`painted == IntPtr.Zero` 是二义判定"—— 实际 `SendMessageTimeout` 的返回值**在超时时就是 0**，所以 `:1528` 的判据本身是**正确**的，不是二义。**真正的问题只有一个**：缺 `SMTO_ABORTIFHUNG`（0x0002）。目标窗口**挂起**时，带该标志会立刻返回，不带则白等满 120ms。修复只需把 `0u` 改成 `0x0002u`（**不要**加 `SMTO_BLOCK`，那会让钩子线程去泵目标窗口的消息队列，正是要避免的）。全仓 `grep "1460\|ERROR_TIMEOUT"` 零命中属实，但**不需要**——`painted == 0` 已经覆盖了超时与失败两种情况。 |
| 刷新率节流 | ⬆️ **上游更优** | `Platform/Native.cs:1262 GetRefreshRate()` **零调用点**（`grep -rn "GetRefreshRate\|RefreshRate"` 排除 obj/bin 只有定义那一行） | `hooks.c:251/:363` `UCHAR RefreshRate` 配置项；`:879` 与 `:1496` 两处 `if (conf.RefreshRate) ASleep(conf.RefreshRate);`（`:1496` 注释 `// Accurate!!!`） | 见 **G-11**。上游在"等不到同步信号"时有刷新率节流兜底，本项目的降级路径是"完全不等"，窗口可能落后光标。 |
| 抽帧（MoveRate/ResizeRate） | ✅ **一致** | `AltDragSink.cs:1476` 注释："重窗口的负担原版是用 MoveRate/ResizeRate 抽帧解决的，这里保持一致" | `hooks.c` 的 `conf.MoveRate` / `ResizeRate` | 注释声明保持一致，本轮未逐行核对抽帧实现（未覆盖，见 §7）。 |
| 光标锚点修正 | ⬇️ **本项目更优** | `AltDragSink.cs:1480-1482`："唯一保留的增量：写完把光标读回来当锚点。窗口的边从光标身上挪过去时系统会重新定位光标，那不是用户动的；不修锚点，补帧定时器会把它当成新输入 —— 10Hz 自激，窗口越推越大" | 上游无此修正 | 上游 `hooks.c` 未处理"窗口移动导致系统重定位光标"这个反馈回路，本项目识别并修掉了（记录了 10Hz 自激现象）。 |

### 3.5 平滑滚动（SmoothScroll ↔ `Core/Scroll/SmoothScrollService.cs`）

**本轮未重做**。01 报告 §4.10（`01-architecture-performance.md:1810-1855`）已有结论：「平滑滚动的帧循环与定时器精度管理**优于**参考实现」，依据是 `SmoothScroll.pseudo.c:73970` 的对照。该结论本轮未推翻，也未新增行号。

### 3.6 鼠标手势（WGestures 2 ↔ `UI/GestureService.cs` + `Core/Gestures/*`）

**本轮未重做**。上次对照覆盖 `src/A/D.cs:169-186`（01 报告附录 A 已声明）。**本轮我发现一个影响对照可行性的事实**：WG2 的源码是**反编译 + 混淆**的（`src/A/D.cs:21` `internal class D : k<float>`、`:36` `internal class d`、`:65` `internal sealed class a_f7`），类名/方法名全被替换成单字母。**逐行对照在这种代码上的信噪比极低** —— 这解释了为什么上次只做了 `D.cs:169-186` 一处。建议：手势侧的上游对照改为**行为对照**（用 WG2 的可执行文件录一段手势轨迹，再用本项目跑同一段轨迹比对识别结果），而不是行号对照。

### 3.7 上游对照的诚实声明

| 上游 | 本轮状态 |
|---|---|
| tantivy-main | ✅ **新做**，10 个维度，双侧行号 |
| liquidDX11-main | ✅ **新做**，14 个维度，双侧行号（找到 `blob_k` 缺口） |
| AutoHotkey-alpha | ✅ **新做**（SendLevel / 优先级 / 会话复位），双侧行号 |
| AltSnap-main | ✅ **新做**（等待策略全貌），双侧行号 |
| SmoothScroll | ⏭️ **沿用 01 报告 §4.10**，本轮未新增行号 |
| WGestures 2 | ⏭️ **沿用上次**（`src/A/D.cs:169-186`）；本轮发现上游为混淆反编译代码，行号对照价值有限 |

---

## 4. 383 处空 `catch {}` 筛查结果（按风险分级）

**统计口径**：`grep -rn --include=*.cs -E "catch\s*(\([^)]*\))?\s*\{\s*\}"`，排除 `obj/`、`bin/`、`bin2/` —— **409 处**（精确 `catch {}` 383 处 + 变体）。其中 **绝大多数带 `/* 预期内：探测/重试型，失败即视为无结果 */` 或 `/* 预期内：清理动作，失败无副作用 */` 注释，属于合理设计**。

### 4.1 必须改（掩盖真实故障）—— 3 处

| 位置 | 为什么危险 | 归入 |
|---|---|---|
| `Core/Settings/StartupTask.cs:64` `catch { return false; }` | 把"COM 读不到任务"（访问被拒/任务损坏/服务异常）当成"任务不存在"，且**不回退 schtasks**。后果：Run 键与计划任务并存 → 每次登录两个实例；或「关闭自启」报告成功而任务仍在 | **G-06** |
| `Core/Settings/StartupManager.cs:446` `catch { }`（`WriteTaskExe`） | 写 `TaskExe` 记号失败无痕，但 `EnsureTask:405` 仍 `return true`。记号缺失 → `TaskNeedsCreate:376` 恒真 → **每次启动都重建计划任务**，废掉 `:385-386` 的设计意图。配合 `:436` `catch { return ""; }`（把"读失败"与"没写过"混同） | **G-08** |
| `Core/Qbar/Content/ContentIndex.cs:400-402` 三连空 catch | `Directory.Delete(recursive)` 删不掉也当删掉了，然后在**半删目录**上重开。与 `QbarIndex.OpenIndexWithRecovery:814-839` 的严格判据（只 -4/-7 才清、清完再 `OpenEx` 校验）不对称 | **G-05** |

### 4.2 建议改（当前不会复现，但机制脆弱）—— 3 处

| 位置 | 为什么值得动 | 归入 |
|---|---|---|
| `Core/Settings/StartupTask.cs:421` `try { p.Kill(entireProcessTree: true); } catch { }` | Kill 失败后 `schtasks.exe` 继续跑，调用方已返回 `(-1,"timeout")`。与 G-07 同族：同一函数里的超时机制整体不可靠 | **G-07** |
| `Core/Settings/StartupManager.cs:58` / `:81` `catch { }`（包 `StartupTask.Exists()`） | 依赖 G-06 修好；G-06 修好后这两处自然变成"COM 异常已回退 schtasks"，空 catch 可以删 | **G-06** |
| `Core/Qbar/QbarIndex.cs:2270` / `:2274` `try { File.Delete(file); } catch { }` / `try { Directory.Delete(sub, true); } catch { }`（`TryClearIndex` 内） | 逐个删除失败被吞 → 留下半删目录，紧接着 `:619 OpenIndexWithRecovery` 在残缺目录上打开。修 G-04（把 `TryClearIndex` 移进 `WriteGate`）时应同时把"删失败"记进 `_problem` | **G-04** |

### 4.3 已核实**不需要改**（抽样 + 理由）

| 文件 | 处数 | 判定理由 |
|---|---|---|
| `UI/MenuPaintDiag.cs` | 15 | 诊断绘制，失败即"不画诊断"，无副作用 |
| `SelfTest.*.cs`（Settings/MiddleMenu/HoldDrag/Input/Qbar/Gestures） | 31 | 自检进程，断言失败会通过 `CheckEqual` 暴露，不依赖 catch 语义 |
| `Core/HoldDrag/DragE2E.cs` | 13 | E2E 驱动，失败即跳过该用例 |
| `Core/Update/UpdateService.cs` | 9 | 全部带 `/* 预期内：清理动作，失败无副作用 */`（`:674` 删 Zone.Identifier、`:702` 删暂存、`:709` 释放互斥体、`:737/:741` 删残留、`:758-762` 删 6 小时前的旧包、`:795-796` 句柄未释放重试、`:803 TryDelete`）。**唯一要留意的** `:795-796` 是 `catch (IOException)` / `catch (UnauthorizedAccessException)` 的重试环，语义正确 |
| `Core/Icons/ShellIcons.cs` | 10 | 图标提取，失败即"用默认图标" |
| `Core/Text/UiaSelectionReader.cs` | 9 | UIA 探测，失败即"读不到选区" |
| `Core/Sync/SyncService.cs` | 5 | `:249` 备份搬迁、`:303/:314` HttpClient 释放、`:939` 删 tmp、`:977` 探测是否加密 —— 全部有注释且语义正确 |
| `Core/Windows/WindowService.cs` | 6 | `:312`/`:347`/`:399`/`:853`/`:898`/`:899` 都是"探测型"或"COM 清理"，无副作用 |
| `Core/HoldDrag/HoldDragService.cs` | 5 | `:256/:265/:271/:279` 都是 Dispose 链，`:279` 是日志自身的兜底 |
| `Core/Scroll/SmoothScrollService.cs` | 4 | `:228` 解绑事件、`:564` 取进程路径失败跳过缓存、`:760` 取刷新率失败、`:892` 诊断写盘失败 |
| `Core/SingleInstance.cs` | 4 | `:152` `_wakeEvent?.Set()`、`:189/:197` `probe.ReleaseMutex()`（探测后立即归还，失败无副作用）、`:219` 退出清理 |
| `Core/ActionQueue.cs` | 4 | `:134/:137` 清理自检临时目录、`:195` 建回落目录、`:290` 写迁移标记、`:324` 拷文件 —— 全部是"尽力而为" |
| `Core/CoreLog.cs` | 7 | 日志自身兜底 |
| `Core/Settings/StartupManager.cs:129/187/213/436/456` | 5 | `:129` `Path.GetFileName`、`:187` 查重、`:213` **不可达死 catch**（G-09）、`:436`/`:456` 见 G-08 |
| `Core/Qbar/QbarIndex.cs:925/1566/1787/1801/2052/2096/2137/2270/2274` | 9 | `:925` 属性读取失败跳过该条目、`:1566` 路径比较、`:1787/:1801/:2052/:2096/:2137` 探测/自检、`:2270/:2274` 见 4.2 |
| `Core/QbarSearchCli.cs` / `App.xaml.cs` / `UI/AppHost.*.cs` / `UI/TrayIcon.cs` / `Core/HookHost.cs` / `Core/Icons/IconCache.cs` / `Core/App/ElevationState.cs` | 约 45 | 逐处看过，均为 UI 清理 / 托盘 / 进程间 / 探测类，语义正确 |
| `UI/GestureService.cs` | 6 | 均为 UI 侧清理与探测 |
| `UI/Windows/FileDialogBarWindow.xaml.cs` / `GestureMenuWindow` / `GestureOverlayWindow` / `UI/Views/QbarSettingsView.xaml.cs` | 约 24 | 窗口生命周期清理，失败无副作用 |

**结论**：409 处里 **3 处必须改 + 3 处建议改**，其余 **~403 处判定为合理**（要么有注释说明、要么失败语义确实是"无结果"）。这个比例与"空 catch 在探测/清理路径上是合理设计"的判断一致 —— **不需要全仓改造**。

---

## 5. 优先级矩阵（收益 / 成本 / 风险）

| # | 收益 | 成本 | 风险 | 建议批次 |
|---|---|---|---|---|
| **G-01** `_scanCancelled` 复位 | **高**（索引永久不可用 → 恢复可用） | **极低**（1 行 + 自检） | 低（纯标志位） | **批次 1** |
| **G-02** Worker `finally` 归还 `_started` | **高**（失败可恢复 + 消除每键 4.5s 空等） | 低（1 个 finally + generation 判据） | 中（`finally` 里的 generation 判据写错会踩掉新一轮） | **批次 1** |
| **G-03** generation 差一 | 中（按钮回报正确） | **极低**（1 行） | 极低 | **批次 1** |
| **G-06** `StartupTask.Exists()` 按 HRESULT 区分 | **高**（消除"每次登录两个实例"与"关不掉自启"） | 低（`when` 过滤器 + 回退） | 低 | 批次 1 |
| **G-05** `ContentIndex` 清目录校验 | 中（正文索引不再残缺） | 低 | 低 | 批次 2 |
| **G-07** `Run()` 异步读流 | 中（当前不触发，COM 被禁时是 UI 冻结） | 低（改 10 行） | 低 | 批次 2 |
| **G-08** `WriteTaskExe` 返回值 | 中（消除每次启动重建任务） | 极低 | 极低 | 批次 2 |
| **G-04** `TryClearIndex` 进 `WriteGate` | 中（消除索引目录半删） | 中（要动锁边界 + 重扫线程的 generation 复核） | **中**（锁范围扩大，`TryClearIndex` 会阻塞写入） | 批次 3 |
| **G-11** 接上 `GetRefreshRate` 节流 | 低-中（重窗口拖拽跟手度） | 低 | 低 | 批次 3 |
| **G-09** / **G-10** 死代码与死 catch | 低（可维护性） | 极低 | 极低 | 批次 3（顺手） |
| **上游 `blob_k` 双形混合** | 中（"液态"动态形变能力） | **高**（着色器 + `MaterialDesc` 扩容 + C# 侧参数 + 三处 `sdScene` 替换） | 中（着色器改动需回归全部液态预设） | **不在本轮** —— 需先确认产品是否要"chip 展开成面板"这类形变需求 |

---

## 6. 已核实但判定无问题（避免重复审查）

| 区域 | 核实内容 | 判定理由 |
|---|---|---|
| `ipglass/shaders.rs:201-206` `rotUv` 四个分支 | **逐行推导了方向** | y-down 归一化空间里"源图顺时针转 90°"的正向映射是 `(sx,sy)→(1-sy,sx)`，求逆得 `(dy, 1-dx)`，与 `ROT=1` 返回值一致；180°/270° 同样通过。`lib.rs:1114` 的 `saturating_sub(1).min(3)` 把 DXGI 枚举（IDENTITY=1…ROTATE270=4）正确映射到 0..3。**上轮"旋转方向未逐行验证"的缺口已补齐，无问题。** |
| `ipglass/shaders.rs:377-382` `rotUv` 调用点 | 方向向量是否需要单独转 | 旋转是仿射的，转一次 `baseUv+cdir` 再做差即得转过的方向，`baseUv ± cdir` 等价于 `rot(d0 ± cdir)`。注释推导正确。 |
| `ipidx/src/lib.rs:1193` + `:1843-1845` `name_raw` 大小写 | **曾怀疑是 bug** | `raw_options()` 没挂 `LowerCaser`，但写入侧 `:1193` 手工 `to_lowercase()`、查询侧 `:1843` 也 `to_lowercase()`，两边配对。`pathid` 同理（`:1191` 写 / `:1413` `delete_term`）。**无问题**，但属"约定而非机制"，建议加自检断言防回归。 |
| `ipidx/src/lib.rs:156` `engine.writer.merge(&batch)` 是否持锁阻塞 | **曾怀疑合并期间搜索全卡** | 上游 `src/indexer/index_writer.rs:536-541` 的 `merge()` 返回 `FutureResult`（`segment_updater.start_merge()` 立即返回），**非阻塞**。`compact_smallest_batch` 只在 `ENGINE` 锁内做一次轻量的段元数据排序 + 提交合并请求。**无问题。** |
| `TantivyApi`（558 行）零锁 vs `ipidx_close` | **曾怀疑 use-after-free** | 所有并发收敛在 Rust 的 `static ENGINE: Mutex<Option<Engine>>`（`lib.rs:98`）；`run_search`（`:1551`）与 `ipidx_close`（`:1138`）都持锁 → 天然串行。**无 use-after-free**。唯一可见影响是 `ipidx_close` 持锁期间（`commit` + `wait_merging_threads`）搜索会等，空闲释放（`Sleep()`）时可见，可接受。 |
| `ipidx/src/lib.rs:1564-1621` 拼音检索的谓词下推 | `ext`/`size`/`files-dirs` 是否被绕过 | `:1586-1602` `filters` 用 `Occur::Should` 包一层再 `Must`；`:1603-1607` size 区间；`:1608-1616` isdir。语义正确，注释 `:1585` "否则 ext:/date: 会被绕过" 与实现一致。 |
| `ipidx/src/lib.rs:1691-1716` `gram_query` 的 `Basic` 读侧 | 与 `ngram_options` 的写侧是否配对 | 写侧 `ngram_options()` 用 `IndexRecordOption::Basic` + `set_fieldnorms(false)`，读侧 `gram_query` 也用 `Basic`（`:1703`、`:1712`）。**配对正确**（注释 `:1697-1700` 明确指出按 `WithFreqs` 读会拿错布局）。 |
| `iphook/src/lib.rs` `SWALLOWED_DOWN` 全部读写点 | BUG-06 复核 | **确认 BUG-06 成立**（见 §3.3 末行）：`iphook_release_mods_now`（`:1186-1194`）只清 `PHYS_MODS`；`SWALLOWED_DOWN` 只在 `install_hook`（`:718-720`）与 `iphook_swallow_clear`（`:1152-1154`）被清。工程师结论正确。 |
| `ipglass` 12 个着色器维度 vs liquidDX11 | 逐参数对照 | 6 条一致、6 条本项目更优（全部是防 NaN/防退化的 clamp）。唯一缺口是 `blob_k`。 |
| `InputSender` 注入标记的完整性 | 是否所有注入点都带 `TagOf(SendLevel)` | 键盘 `:447/:910/:1474/:1501/:1570/:1614`、鼠标 `:1515/:1523/:1682`、探针 `:790/:800` —— **全部带标记**，无遗漏注入点。 |
| `AltDragSink._syncPaintMisses` 复位 | 熔断是否跨拖拽残留 | `:1236` `_syncPaintMisses = 0;   // H1：新的一次拖拽重新给三次机会` —— **正确复位**，无问题。 |
| `AltDragSink.cs:1526` `SendMessageTimeoutW(..., 0u, 120u, out var _)` | QA 冲突 6 的"二义判定" | **我的裁定与 QA 略有出入**：`SendMessageTimeout` 超时时返回值就是 0，`:1528` 的 `painted == IntPtr.Zero` 判据**本身正确，不是二义**。真问题只有一个 —— 缺 `SMTO_ABORTIFHUNG`(0x0002)，挂起窗口会白等 120ms。修复是 `0u` → `0x0002u`（**不要**加 `SMTO_BLOCK`）。全仓无 `1460`/`ERROR_TIMEOUT` 属实但**不需要**。 |
| `GestureService.Candidates`（`:3373-3398`）跨线程快照 | 活集合跨线程遍历 | `settings.Gestures.ToArray()` 快照 + `g == null` 容忍（`:3389-3398`），注释记录了自检 `TestGestureCandidatesSnapshot` 的复现数据（修前 4000 次预判 1400+ 次抛异常）。**已核实**：`List<T>.ToArray()` 的非原子性被 null 容忍覆盖；`List<T>` 在 `Clear()`/`Add()` 交错下不会让 `_items.Length < _size`（`Clear` 不缩容，`TrimExcess` 在本项目无调用点）。**无新增问题。** 8 个调用点（`:1198/:1349/:1425/:1525` 等）全部走同一个快照函数，全受益。 |
| `HookHost` 是否会写 `settings.json` | 多进程设置并发写 | `HookHost.cs:66` 与 `:341` 都是 `SettingsStore.Load()`，`:397-405 SafeStamp()` 只读 mtime。**确认当前只读不写**，QA 的"暂无并发写"结论成立。风险仍在将来：若宿主要写，会撞 `SettingsStore.cs:767` 的 `FileShare.None`。 |
| `TextMirror` 的 250ms 标题缓存 | 缓存边界 | `Core/Input/TextMirror.cs:136-195`：`_titleAtMs` + `TitleCacheMs = 250`；`:169-172` 明确说明"空串缓存 250ms 没有副作用：`LooksLikeWindowTitle` 对长度 <3 的标题…"；`:189` 失败路径也刷新时间戳。**本轮未找到可复现的误判场景**（与工程师结论一致）。 |

---

## 7. 未覆盖声明（诚实边界）

本轮**没有**深审以下文件（任务书列了，但预算不够）：

- `Core/Qbar/SuggestionProvider.cs`（1114 行）—— **建议下一轮优先**。它是建议生成的核心，与 `QbarIndex` 共享同一个索引，且 01 报告 §2.7 已指出 `QbarCommandStore.Effective()` 每次查询重建整张命令表，两者可能叠加。
- `Core/Qbar/FavoriteCapture.cs`（635 行）
- `Core/Qbar/QbarIndexWatcher.cs`（364 行）—— 与 G-04 直接相关（`MarkDirtyAndRescan` 的触发源），应与 G-04 一起审。
- `UI/GestureService.cs`（4378 行）—— 只审了 `Candidates` 的跨线程快照（`:3373-3398`），其余边界未穷举。
- `Core/Qbar/IndexHousekeeping.cs` / `FavoriteUsage.cs` / `Core/Caching/LruCache.cs` —— QA 已判定无问题，本轮未复核。
- `GestureDedupe._lastFingerprint`（`:38`）—— QA 判定风险低，本轮未复核。
- `Modules/HoldDrag` 的抽帧（MoveRate/ResizeRate）实现 —— 只核对了 `AltDragSink.cs:1476` 的注释声明。
- 上游 SmoothScroll / WGestures 2 的行号对照（见 §3.7）。

---

## 附录：核查方法

- **只读**：全程只用 `Read` / `Grep` / `Glob` / `Bash`（`sed`/`grep`/`awk`/`find`/`wc` 只读命令）。未执行任何 `git` 写操作、未构建、未修改源文件、未运行任何 exe。
- **行号证据**：所有 `文件:行号` 均来自实际 `Read` 输出或 `Grep -n` 输出。凡"这个函数有没有调用点"这类判断都做了全量 `grep -rn` 并把**零命中也写进报告**（如 `GetRefreshRate`、`ScanRootParallel`、`blob`、`SWALLOWED_DOWN` 的清理点）。
- **上游路径**：`D:\Local AI\_归档\{tantivy-main, liquidDX11-main, AutoHotkey-alpha, AltSnap-main, WGestures 2, SmoothScroll}`。
- **反证优先**：本轮有 4 条初判为 bug、逐行核实后**判定无问题**并写进了 §6（`name_raw` 大小写、`merge()` 持锁、`TantivyApi` 零锁、`SendMessageTimeout` 判据）。这 4 条都是"看起来像 bug 但实际是对的"，若不核实会变成误报。
