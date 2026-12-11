# Input-Plus 优化审查（2026-12-11）：故障处理与可维护性

日期：2026-12-11　版本：1.9.1　范围：全仓（`src/InputPlus`，670 个 `.cs`）

## 一句话

**代码本身比这份清单成熟得多。** 全量自检 8702 项全过、设置保存有 400ms 防抖 + 后台写线程、
取词与外部进程调用都带硬超时、查询有 45ms 防抖 —— 这些"通常会出事的点"都已经处理过了。

真正值得动手的只有一类：**某一条失败路径忘了自愈，于是把一次 IO 错误放大成
"索引永久停更 + 状态页说一切正常 + 日志被 6458 条同一句话刷爆"**。
剩下的是日志节流出口、四个巨型文件、反编译残留，属于维护成本，不影响运行。

本文是 `OPTIMIZATION-REVIEW-2026-12-03.md` 的补充，不重复那一份已列的六模块逐项对照。

---

## 一、P0：全量建索引的失败路径不自愈

> **状态：已修（v1.9.1）。** 落地方式见本文末尾「七、已落地」。

### 证据

`src/InputPlus/Core/Qbar/QbarIndex.cs:1390-1409`（全量扫描的唯一写入出口）：

```csharp
int n = TantivyApi.AddDocsBinary(batch);
if (n < 0)
{
    // 写不进去就整批丢掉并记问题：静默丢会让"索引少了一部分"永远查不出来。
    _problem = "写入索引失败：" + TantivyApi.LastError;
    CoreLog.Warn(_problem);          // ← 每批一条，无节流
    batch.Clear();
    return;                          // ← 不清 _ready、不重开 writer、不终止本轮扫描
}
```

对照**增量路径** `QbarIndex.cs:1553-1564`（同一个失败，处理是对的）：

```csharp
if (!ok)
{
    _problem = "增量写入失败：" + TantivyApi.LastError;
    CoreLog.Warn(_problem);
    /* 提交失败、重开也失败时，writer 已经被 Close() 掉了（CurrentDir 变空）。
     * 这时 _ready 仍是 1：Describe()/--index-status 照旧报"N 个文件、建索引于 …"一切正常，
     * 而之后每一批写入都会失败 …… 把 ready 清掉，让状态说实话 */
    if (TantivyApi.CurrentDir.Length == 0)
        Interlocked.Exchange(ref _ready, 0);
    return 0;
}
```

**同一个故障，两条路径两种处理。注释里写清楚的道理，全量路径那份没享受到。**

### 实测（不是推演）

沙箱跑完一轮端到端后，用内置 `--export-log` 解出明文（`INPUTPLUS_DATA` 指向沙箱数据目录）：

```
总行数 6578
 6458  写入索引失败：写入文档失败：An error occurred in a thread:
       'An index writer was killed.. A worker thread encountered an error
        (io::Error most likely) or panicked.'
    3  [文件对话框] 配置的热键 Ctrl+Alt+F 被占用，改用备用热键 Ctrl+Shift+Alt+F
    3  注册建议隐藏热键失败：Ctrl+Alt+H
```

**6458 / 6578 = 98.2% 的日志是同一句话。** 加密后的 `app.log` 1.96 MB，贴着 `CoreLog.MaxBytes = 2MB` 的轮转线。

触发条件（沙箱里是我自己造的）：数据目录在进程运行时被删（e2e 脚本 `shutil.rmtree`），
Rust 侧 Tantivy 的 writer 线程阵亡。**生产等价场景**：杀软瞬时锁住 `.store`、
磁盘写满、索引目录被云盘/清理工具同步删除。

> 补充一个实测确认的前提：索引是**按需模式**（`文件索引：按需模式（启动不打开；空闲 30 分钟释放）`），
> 所以这条噪声只在**用户真的用过搜索、索引已经打开**之后才会出现 ——
> 这也意味着它一旦出现，用户对搜索的依赖已经很深了。

### 三条后果，按严重度

| # | 后果 | 说明 |
|---|---|---|
| 1 | **它把诊断证据冲掉了** | `CoreLog` 超过 2MB 就 `File.Delete` 轮转。6458 条噪声正好在"用户报搜索坏了"的时候把前面的真实历史删干净 |
| 2 | **状态页说谎** | `_ready` 仍是 1，`--index-status` / 设置页继续报"N 个文件、建于 …"。用户看到的是"新文件搜不到，但状态一切正常" |
| 3 | **索引停更且不自愈** | writer 死了以后每批都失败，全量扫描还在继续跑（继续刷日志），直到用户重启 |

### 修法（约 8 行）

```csharp
int n = TantivyApi.AddDocsBinary(batch);
if (n < 0)
{
    _problem = "写入索引失败：" + TantivyApi.LastError;
    CoreLog.WarnOnce("索引写入失败", _problem);        // ① 60s 节流，见 P1-1

    /* ② writer 已经死了就和增量路径一样说实话：
     *    让状态页不撒谎，也让下一次启动走 OpenIndexWithRecovery 的自愈分支。 */
    if (TantivyApi.CurrentDir.Length == 0)
        Interlocked.Exchange(ref _ready, 0);

    batch.Clear();

    /* ③ 这一轮扫描已经不可能成功了，别空转 6000 批：收尾并把问题留在 _problem 上。 */
    Interlocked.Exchange(ref _building, 0);
    return;
}
```

③ 是这份审查里唯一"行为有变化"的一处：**从"跑完一整轮全是失败"改成"第一批失败就收工"**。
对用户的影响是进度条提前停下、状态页立刻显示问题，而不是继续空转几分钟。

同类但较轻：`src/InputPlus/Core/Qbar/Content/ContentIndex.cs:910-929` 的 `FlushBatch`
同样只回 error 字符串、不重开、不节流（调用方在 849/864 处记 `_problem`）。正文索引是
按需打开的（`ContentIndex` 只在查正文时用），影响面比主索引小，可以一起改。

---

## 二、P1：三件影响维护成本的事

### 2.1 `CoreLog` 缺一个"警告节流"出口

`CoreLog.cs:66-92` 已经把范式写好了 —— 同一场景 60 秒只记一次：

```csharp
private static readonly ConcurrentDictionary<string, long> SwallowTicks = new();
private const int SwallowWindowMs = 60_000;

public static void Swallow(Exception? ex, string scene)   // ← 只接受 Exception
```

**问题：它只服务异常。** 一批"失败可预期、但会重复"的普通字符串 Warn 没有出口，
于是每一处各自裸调 `CoreLog.Warn`：

| 位置 | 场景 | 沙箱实测次数 |
|---|---|---|
| `QbarIndex.cs:1401 / 1468 / 1556 / 1595 / 1630` | 索引写入/提交/删除失败 | 6458 |
| `ImeSwitch.cs:96` | 启动静默期里不注入 Shift | 十余条连刷 |
| `InputSender.cs:355` | 静默期内拦下注入 | 同上 |
| `SuggestionsService.cs:153` | 注册 Ctrl+Alt+H 失败 | 每次启动 3 条 |
| `SecureFile.cs:147` | 多进程同时写 `holddrag.log` | 冲突时互刷 |

建议加一个和 `Swallow` 同语义的字符串版本（复用一个字典即可）：

```csharp
/// <summary>同场景 60 秒内只记一条。用于"失败可预期、但会重复发生"的告警。</summary>
public static void WarnOnce(string scene, string message)
{
    long now = Environment.TickCount64;
    if (SwallowTicks.TryGetValue(scene, out long last) && now - last < SwallowWindowMs) return;
    SwallowTicks[scene] = now;
    Warn(message);
}
```

收益可量化：上面那个沙箱场景从 **6458 条 → 1 条/分钟**。

### 2.2 四个巨型文件

| 文件 | 大小 | 里面同时装着 |
|---|---|---|
| `UI/GestureService.cs` | 290.8 KB | 手势识别、模板匹配、轨迹渲染调度 |
| `UI/Windows/QbarWindow.xaml.cs` | 208.0 KB | 键盘事件、片段就地展开、IME 判定、菜单、拖拽、文件条 |
| `UI/Views/QbarSettingsView.xaml.cs` | 200.1 KB | 全部 Qbar 设置项 |
| `Core/Settings/SettingsStore.cs` | 195.0 KB | 序列化、加密、快照、合并、迁移 |

这不只是风格问题：**这一轮的 bug 就是因为片段判据分散在 `QbarWindow` / `HotkeyEngine` / `HookHost`
三处、没人能一眼看完"谁在什么时候决定展开"**。

建议只拆已经踩过坑的那个：`QbarWindow` 拆成 `Snippet` / `Ime` / `Menu` / `Drag` 四个 partial，
逻辑一行不动，纯粹搬方法。`GestureService` **不建议**动 —— 手势是最不能碰的模块，
290KB 虽然大但内聚，为拆而拆的风险大于收益。

### 2.3 394 处完全静默的 `catch { }`

```
15  UI/MenuPaintDiag.cs        13  Core/HoldDrag/DragE2E.cs
12  App.xaml.cs                11  UI/AppHost.Shell.cs
 9  Core/Text/UiaSelectionReader.cs
```

作者其实已经建了出口（`CoreLog.Swallow`，注释里明写"这就是审视报告里 P1-1 的实质问题"），
只是还没全量迁移。建议按"失败会被用户感知"排序分批迁，优先 `UiaSelectionReader`
（取词失败 = 用户按了热键没反应）和 `AppHost.Shell`，其余保持原样也不影响运行。

---

## 三、P2：清理类

### 3.1 反编译残留

```
102 处 //IL_ 注释    QbarWindow 67 / GesturesView 18 / QbarExpandWindow 13 / QbarTitleHighlight 4
 38 处 flag2/num2   bool flag2 = (((int)key == 2 || (int)key == 13 || (int)key == 23) ? true : false);
```

`//IL_0000:` 是 IL 偏移，对读代码零帮助；`switch ((int)key - 2) { case 1: … }`、
`bool flag2 = (cond ? true : false)` 是反编译器产物。

纯文本清理，不动逻辑，一次 selftest 就能回归。**优先清 `QbarWindow`**（正在被高频修改的那个文件）。

### 3.2 18 处 `async void`

WPF 事件处理器用 `async void` 是必需的，但**内部没有 try/catch 的话，异常直接进
Dispatcher 未处理 → 进程消失**。分布：`AboutView`(2)、`BackupView`(5)、`MacrosView`(1) 等。
不需要全改，抽查确认每处都有 catch 即可。

### 3.3 `SecureFile` 多进程并发写

`SecureFile.cs:147`：主进程 + `--hookhost` 宿主 + 可能存在的第二实例会写同一个
`holddrag.log`，冲突时抛 `The process cannot access the file`。改成 `WarnOnce` 即可。

---

## 四、已核实**不是**问题（别再查一遍）

审查过程中怀疑过、验证后确认代码是对的，记在这里省后来人的时间：

| 疑点 | 结论 | 证据 |
|---|---|---|
| 设置每敲一个字就写盘？ | 不会。400ms 防抖 + 界面线程只序列化 + 后台写线程落盘 | `AppHost.Settings.cs:46-50`、`SettingsStore.cs:30-41` |
| Qbar 每次按键都全量搜？ | 不会。查询 45ms 防抖、建议 250ms 防抖 | `QbarWindow.xaml.cs:505`、`:473` |
| 片段展开 `Input.Text = ...` 整段覆写丢 Undo？ | **有意为之**，注释给了理由（避免中间状态漂移） | `QbarWindow.xaml.cs:4385-4393` |
| `SelectionProxy` 的 `.GetAwaiter().GetResult()` 会挂住动作队列？ | 有硬超时（预算剩余 + CTS） | `SelectionProxy.cs:104-112` |
| `UiaSelectionReader` 的 `.Wait()` 会永久阻塞？ | `Wait(Math.Max(50, timeoutMs))` | `UiaSelectionReader.cs:83` |
| `StartupTask` 的 `Task.WhenAll(...).Wait(2000)` 死锁？ | 有 2s 上限，且进程已退出 | `StartupTask.cs:498-501` |
| `ApplyRemoteKey` 在宿主模式下不驱动片段链，是缺陷？ | 设计如此：只做显示与健康度统计 | `HotkeyEngine.Remote.cs` 顶部注释 |
| 搜索结果没有上限？ | 每一处出口都有 `Take(limit)` | `QbarService.cs:451/464/476/543/556/617/628/733` |
| 172 处 `Thread.Sleep`？ | 绝大多数是"等外部 UI/进程的固定节拍"，不是忙等 | `DialogBackfill.cs:80/120/420` 是等对话框响应 |

---

## 五、建议动手顺序

1. ~~**P0-1**（约 8 行 + 新增 `WarnOnce`）~~ —— **已做**，见第七节。
2. **P1-1 `WarnOnce`** 铺到那 ~20 个调用点 —— **已把最主要的 8 处铺完**，余下的按需。
3. **P2-1 文本清理** + **P2-3**（纯清理，一次 selftest 回归）。
4. **P1-2 `QbarWindow` partial 拆分** —— 单独一个改动，不和其他混在一起。
5. **P1-3 空 catch** 分批迁 `Swallow`。

## 六、验证方式

```bash
# 全量自检（本轮实测：通过 8729 项，失败 0 项，按设计跳过 1 项）
INPUTPLUS_DATA=%TEMP%\ip-full dist\InputPlus.exe --selftest
```

故障注入（P0-1 的专项验收）—— **已按下面这套真实跑过，结果在第八节**：

1. `INPUTPLUS_DATA` 指到一个空目录（隔离，绝不用 `D:\software\myself\InputPlus Data` 那份真索引）；
2. `CLP_INDEX_EAGER=1 dist\InputPlus.exe --index-status --rebuild`，让索引真的建起来并落盘；
3. 建索引期间用 `icacls <索引目录> /deny <用户>:(OI)(CI)(WD,AD)` 把写权限拿掉；
4. 观察四条判据：
   - 日志条数（不是"≤1 条/分钟"这种估计，直接数新增记录数）；
   - `--index-status` 是否报出问题、`ready` 是否归零；
   - `state.json` 的 `Done` 是否为 `false`（或文件根本没被改写）；
   - 恢复权限后再跑一次能否自愈。

---

## 七、已落地（v1.9.1）

改在 `src/InputPlus` 的六个文件里，判据尽量收进纯函数，方便自检钉住。

| 文件 | 改动 |
|---|---|
| `Core/CoreLog.cs` | 新增 `WarnOnce(scene, msg)` + 纯函数 `WarnOnceDue(seen,last,now,window)` + `ResetWarnOnceForTest`。单独的节流字典（与 `Swallow` 不共用，避免场景名撞车时互相压制） |
| `Core/Qbar/QbarIndex.cs` | `_writerDead` 标记 + `_writeFailStreak` 连续失败计数；**两个只增不减的量** `_droppedDocs`（整批拒收 + 短收）与 `_writeFault`（整轮第一次失败的原话）；`FlushBatch` 改 `WarnOnce`；收尾处**接住 `Flush(force:true)` 的返回值**并据此拒绝写 `Done=true` 与目录快照；两个纯函数 `WriterDeadOnFailure` / `RoundIncomplete`（**5 参**：`lastFlushOk`、`consecutiveFailures`、`writerClosed`、`writerDead`、`droppedDocs`）；配额判据从"索引现有 + 本轮"改成只看本轮（`_roundDirs/_roundFiles` + `_scanCapped`）；判死后的停扫走 `WriterDeadGraceMs = 10s` 宽限；`ResetForTest` 与每轮开头都归零上述所有量 |
| 　└ 一处**回滚** | 判死时清 `_ready` 是错的：实测把"缺一截"升级成"一条都搜不到"（ip-fix-1 三轮 `rc=1`、`0/0`）。两个失败出口都改成 `RefreshCounters(commit:false)`，按盘上真实条数恢复 `ready` |
| `Core/Qbar/Content/ContentIndex.cs` | 新增 `writeFailed`，失败时状态写「失败」、`ready` 保持 0、不写 `done:true` |
| `Core/Input/ImeSwitch.cs` | 静默期拦注入改 `WarnOnce` |
| `Core/Suggestions/SuggestionsService.cs` | 热键注册失败改 `WarnOnce` |
| `Core/Security/SecureFile.cs` | 加密日志并发写失败改 `WarnOnce` |
| `UI/AppHost.HookHost.cs` | **闸门命令改成"最新值槽 + 重试"**：`_snippetScopePending` + 纯函数 `TryFlushScopeState(ref pending, send)`；3 秒巡检与管道重连各补发一次 |
| `SelfTest.QbarSnippet.cs` | +3 条钉子：没有待发 → 不发 / 推成功 → 清槽 / **推失败 → 槽里的值原样留着** |
| `SelfTest.LogThrottle.cs`（新） | **24 条钉子**（`--only=LogThrottle` 实测 29 通过 = 24 + 5 条固定前置/护栏）：`WarnOnceDue` 五边界、`WarnOnce` 只写一条 / 跨场景不互相压制 / 重置后可写、`WriterDeadOnFailure` 五例（0/1/差一批/到阈值/writerClosed）、`RoundIncomplete` **七例**（四例旧 + 三例新：writer 本轮死过就不算建完 / 本轮丢过一条也不算 / 两者同时仍然算"没建成"，不互相抵消） |

### 顺手挖出的第二个 bug（同一类：状态被当成事件）

`SNIPSCOPE 1/0` 和 `CAPTURE` / `SWALLOW` 共用一条**会拒收**的队列（上限 32）：

```csharp
if (_hookHostCommands.Count >= HookHostCommandLimit) return false;   // 满了直接丢
```

事件丢一条只是少一次动作；状态丢一条就是永久错：

| 丢的是 | 用户看到 |
|---|---|
| `SNIPSCOPE 1` | 两条路同时展开，**正文贴两遍**（就是被报的那个 bug） |
| `SNIPSCOPE 0` | 闸门永远开着，**关掉面板后哪儿都不再展开别名**，只能重启 |

而 `OrphanScopeExpired` 那条兜底判的是"前台不是本程序"，用户收起面板后回到自己的设置窗口时判据不成立 —— 兜底不会救。

修法见 `AppHost.TryFlushScopeState`：状态单独一个槽，最后写入者赢，推不出去就留着重试；
清槽用 `CompareExchange` **只清推出去的那个值**（用户快速开合时新值必须留着）。


**没有做**的一件，以及**先不做后做了**的一件：

* ~~**写入失败后提前终止本轮扫描**~~ —— **已做，但不是原计划的写法**。
  原估计"要把取消信号穿过 worker 的 `IsRoundStale` / `RecordScanRootResult` 记账，风险大于收益"，
  实际不需要穿信号：停扫判据在 `ScanRoot` 里只读两个托管字段（`_writerDead` 与 `_lastWriteOkMs`），
  代价接近零。真正的坑不是"怎么停"，而是"什么时候停"——
  判死即停会把"能搜到十二万条"换成"一条都没有"（首次建 17 s 只落 0 条），
  真实现场是**时好时坏**（1.9.0 同一轮 280 批被拒、仍有 129,853 条落盘）。
  最终判据是 `WriterDeadGraceMs = 10s` 内一条都没写进去才停。
* **`ApplyUpsert` / `Calibrate` 也接 `WarnOnce`** —— 它们本来就有"writer 死了清 ready"的正确处理，
  只是没节流；等真的见到噪声再改，不为整齐而动生产路径。

---

## 八、真机故障注入（2026-12-11，管理员权限，隔离数据目录）

前面几节都是读代码得出的。这一节是**跑出来的**，而且推翻了一条我自己的判据。

隔离方式：`INPUTPLUS_DATA=%TEMP%\ip-fault-run1`，`CLP_INDEX_EAGER=1`。
全程不碰 `D:/software/myself/InputPlus Data` 里那份 587,128 文件的真索引。

### 8.1 基线（先证明这套跑法本身是可信的）

```
C:/.../Temp/ip-fault-run1> InputPlus.exe --index-status
  状态: 索引已就绪：170,506 个文件、136,683 个目录
  等待索引: 65559 ms            （整轮墙钟 66 s）
  文档总数: 307,189   段数: 116   索引体积: 106.0 MB（362 字节/文档）
  建索引分段: 48308 ms（枚举 3019 · 写索引 6836 · 拼音 49） · 6,359 条/秒
  watcher: 6 个根目录正在监视（全部实时）
  目录快照: 120,440 个目录
  查询 p50 6.3 ms / p95 21.6 ms
  日志: 1 条记录
```

### 8.2 注入：索引目录在**打开之后**被拒写

`icacls <dir> /deny 64381:(OI)(CI)(WD,AD)`（等价于杀软把目录捏住、或盘变只读）。

| 观察点 | 结果 | 结论 |
|---|---|---|
| `state.json` | `Done: false`、`Completed: []`、`FinishedAt: 0001-01-01` | **没有写假完成标记** ✅ |
| `--index-status` 退出码 | 1 | 诚实失败 ✅ |
| 状态行 | `索引打开失败` + `问题: 创建写入器失败：Failed to acquire Lockfile … PermissionDenied` | 说清了原因 ✅ |
| 日志增量 | +2 条（不是几千条） | 节流有效 ✅ |
| 进程 | **8 分半仍未退出**，CPU 恒 54.03 s 不增长，报告文件从未更新 | ❌ 见 8.3 |

> 这次它走到的是"重开索引也被同一把锁挡住"的出口，因此 `Done=true` 没写成 —— 但那是运气，
> 不是判据。下面 8.4 说明为什么。

### 8.3 新发现：`--index-status` 会永久挂住

链条（由现象 + 代码定位，托管栈转储工具本机没有装，未做栈级取证）：

1. 索引已 `OpenEx` 成功，若干批 `AddDocsBinary` 也成功了（段文件出现过 12 个）；
2. 目录被拒写 → 下一次 `commit` 在 Rust 侧的文件操作上**卡住不返回**（不是返回错误）；
3. `EnsureIndex()` 的 300 秒上限到点放行 → 主线程接着调 native `TantivyApi.Stats()` → 跟着卡死；
4. 写报告那一行永远到不了；`Environment.Exit` 也永远不会被调用。

修法：`QbarSearchCli.RunIndexStatus` 加 360 秒硬时钟（`IndexStatusBudgetMs`），正文放后台线程，
到点就输出降级报告（`DegradedIndexReport`，只读 `volatile`/`Interlocked` 字段，一次原生调用都不做）
并以退出码 2 结束。**诊断命令必须永远返回。**

### 8.4 新发现：收尾丢掉了 `Flush(force: true)` 的返回值

```csharp
Flush(force: true);        // ← 返回值没人接，失败也不知道
… 写 Done = true
```

`CommitLocked` 失败会把条数原样加回 pending。所以"停在最后一万条上"（更新程序杀进程、
杀软捏住 `.store` 那一秒）→ 索引缺一截 + `Done=true` + 下次启动不补扫。
**和 writer 中途死掉是同一个结局，从另一扇门进去，且不需要罕见竞态。**

修法：`bool flushed = Flush(force: true)`，并入 `RoundIncomplete(flushed, streak, writerClosed)`。
增量重扫那处（`MarkDirtyAndRescan`）同样接了返回值，但**不动 `ready`** ——
旧内容还能搜，把 ready 打掉会把"落后一点"升级成"完全搜不到"。

### 8.5 判据本身曾被写错（记一笔）

第一版判死条件是"`TantivyApi.CurrentDir` 变空 = writer 死了"。查
`TantivyApi.AddDocsBinary`（`TantivyApi.cs:296-300`）才发现它失败时只 `return -1`、**不 `Close()`**，
而 `CurrentDir` 只在 `OpenEx` / `Close()` 里清空 —— 真实现场里那条判据**永远不触发**。
现在主判据是连续失败批数（3 批），`CurrentDir` 只作快路径。

这也是"读代码想出来的修复"和"注入跑出来的修复"的差别：
前者能自洽，后者才会告诉你哪一条根本不会执行。

### 8.6 `_writerDead` 立起来了，**却没有任何人读它**

这是上一轮我自己留下的洞，真机日志把它留得很完整（`%TEMP%\ip-fault-run2`）：

```
15:29:56  [索引] 写入索引失败：... An index writer was killed.
15:30:35  [索引] 写入索引失败：... An index writer was killed.
15:30:47  [索引] 索引写入器已判定不可用（连续 3 批失败），本轮建索引就此作废
```

`_writerDead` 的注释写着"收尾处据此拒绝写 `Done=true`"。**收尾那一处并没有读它** ——
那里传的是 `TantivyApi.CurrentDir.Length == 0`，而 8.5 已经证明这条判据永远不触发。
`_writerDead` 只有 `Interlocked.Exchange`，没有一处 `Volatile.Read`。

结局：盘上 **127,873 条**（应有 307,200 条，占 41.6%），`state.json` 却写着
`Done: true`、`Completed: [C:\, D:\]` —— 缺 58% 的索引被登记成完整的，下次启动不补扫。

这里要分清两种量，混了就会像上一轮那样写出"立了标志没人读"的代码：

| 量 | 语义 | 用途 |
|---|---|---|
| `_writeFailStreak`（连续） | 成功一批就清零 | 回答"**通道现在**还在不在" |
| `_droppedDocs` / `_writerDead`（**单调**） | 只增不减 | 回答"**这一轮**有没有丢过东西" |

丢掉的文档不会因为通道恢复而回来。所以"最后一批成功"不能证明"这一轮建完了"。
修法就是 `RoundIncomplete` 扩到 5 参，把两个单调量并进判据（钉子见 `SelfTest.LogThrottle.cs` 的三条新例）。

### 8.7 同条件 A/B：旧版说"已就绪"，新版说实话

同一台机、同一个 `INPUTPLUS_DATA` 隔离目录、同一条命令，只换二进制：

| 观察点 | 1.9.0 基线 | 1.9.1（本轮） |
|---|---|---|
| 退出码 | **0** | **1** |
| 墙钟 | 111 s | 36 s（丢条后按宽限停扫） |
| 文档 | 129,853（应有 ~307,000） | 75,620 |
| 状态行 | **`索引已就绪：82,850 个文件、47,003 个目录`** | `索引建立中断：… An index writer was killed.` + `写入异常: 本轮丢条 67,287 条 · 首次失败：…` |
| `state.json` | `Done: true` | 未写（下次启动重扫） |
| 日志 | `writer was killed` **280 次** | 同样原因，但单列一行、不埋着 |

左边那一行是关键：**旧版跑到 42% 就收工，还告诉调用方"已就绪"**。
要修的不是"重建慢"，是"残缺的索引被登记成了完整的"。
同样两条告警在**用户正在运行的实例**日志里也有（13:21:18、13:56:24），不是测试环境特有。

### 8.8 顺带修掉一处混算的配额

查 8.6 的时候顺手对了两轮目录快照，发现同一命令两次跑出来的目录数**不一样**：

```csharp
// 旧：拿"索引里现有的目录数"当"本轮已扫的目录数"用
if (Interlocked.Read(ref _dirs) + dirs >= MaxDirs) continue;
```

证据是两次快照的包含关系：146,381 vs 119,841，**后者是前者的真子集**，
少掉的 26,540 个全是非空目录（`Users` 少 16,670、`dev` 少 3,247）。
也就是说第二轮在 119,841 处被"用上一轮的存量"提前截断了 —— 配额越用越少，重建一次缩一次。

改成只看本轮（`_roundDirs` / `_roundFiles`），并新增 `_scanCapped` 让状态行明说
`索引已就绪（已达上限，索引不全）` —— 撞上限本身可以接受，**不说**不行。

### 8.9 没有解决的：writer 为什么会被 kill

到这一步必须把边界说清楚：**上面修的是"后果"，不是"原因"。**

`PermissionDenied` + `An index writer was killed` 的触发链仍然在。现场：

```
13:21:18  commit 失败：PermissionDenied ... .idx/.fast
13:56:24  An index writer was killed.
```

候选原因是段文件被别的句柄捏住（杀软实时扫描、另一个实例、上一轮没释放完）。
下一轮该做的是**段文件占用退避重试**（`commit` 失败 → 退避 200/500/1200 ms 重试 → 仍失败才判死），
本轮刻意不夹带：它要动 `CommitLocked` 这条所有人都在用的路径，混在"诚实性修复"里会把归因搅乱。

### 8.10 自检账（本轮实测）

| 轮次 | 结果 |
|---|---|
| `--only=LogThrottle` | **29 通过 / 0 失败**（24 条钉子 + 5 条固定前置/护栏） |
| `--only=QbarIndexButtons` | **13 通过 / 0 失败**（隔离数据目录） |
| `--only=QbarIndex` | 171/171、170/171（1 项环境假失败）、159/171（AV 正忙着扫我刚删掉的 1 GB 临时文件那一次，级联 12 项） |
| `--only=QbarSnippet` | 103 通过 |
| 全量（ip-st5，加夹具清理前） | 8,724 通过 / **3 失败** / 1 跳过 |
| 全量（ip-st6，最终版） | **8,732 通过 / 1 失败 / 1 跳过** |

全量那 3 项失败是**一次环境失败带出的连锁**，不是三个缺陷：`索引：二进制写入后文档数恰好 +40`
撞上杀软实时扫描临时目录（`PermissionDenied` on `.fieldnorm`），失败后 `Problem` 被留在全局；
随后两条 `RebuildStillRunning` 断言读到非空 `Problem` 直接返回 `false`。
隔离重跑 `--only=QbarIndexButtons` 得 13/0，证实是级联而非回归。
真实路径不受影响：`RequestRebuildCore` 一开始就把 `_problem` 清空，所以用户点重建时判据一定是干净的。

> 记一笔：这两条断言**依赖全局 `Problem` 为空**，属于测试卫生问题。没有为它改产品代码
> （加一个 test-only 的清零接缝不值得），而是把级联关系写在这里，免得下次有人按"2 个新 bug"去查。

### 8.11 清理测试残留时又抓到一个：自检往 `%TEMP%` 漏索引目录

`%TEMP%\inputplus-qbar-idx-*` —— **2,484 个、309 MB**。来源是 `PublishForTest`：
它每次给夹具索引开一个新目录（必须新，复用名字会撞上一轮没放干净的句柄），
但**没有任何一处删除**。一轮自检开好几个，CI 每跑一次留一批，两年下来几百兆垃圾。

修法与判据都不复杂（`_fixtureDirs` 名单 + `SelfTest.Run` 收尾统一删 + 纯函数 `IsFixtureDir`），
麻烦的是这个动作**会删目录树**：判据错一次不是"少删一个"，是"删掉别人的目录"。
所以判据钉在"最后一段目录名以前缀开头、且前缀后面还有内容"，
并且**只删本进程记过账的路径**，不去 `%TEMP%` 按前缀扫 —— 扫前缀会把另一个正在跑的自检进程
的目录一起删掉，那时对方正拿着 writer 在写。

实测：连跑三轮 `--only=QbarIndex`，每轮报 `已清理本轮夹具索引临时目录 2 个`，
`%TEMP%` 里该类目录数量**跑前跑后都是 2,484**（净值 0）。
