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

> **后续（v1.9.2）：这一条已经解决 —— 见第九章。** 但要说清解决的是哪一半：
> 触发链（`PermissionDenied` → writer killed）**仍然在**，`ipidx` 那边没动过一行；
> 解决的是"它一死整轮就废"这件事。第九章的修法是**换 writer + 幂等重放**，
> 让"写入器死了"从"这一轮白扫"降级成"慢了几百毫秒、账目如实"。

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

---

## 九、writer 死了不再作废整轮（v1.9.2）

第八章 8.9 把边界写死在那里：**触发链没修，只修了后果**。第九章是把后果修到底 ——
writer 一旦被 kill，这一轮不再整份放弃，而是 **换 writer + 幂等重放**，把「死了」降级成
「慢了、账目不丢」。

### 9.1 为什么「判死即废整轮」必须换掉

不是设计得不好，是**方向错了**。下面的对照是同一台机器、同一个夹具、同一天：

| 轮次 | 二进制 | 结果 |
|---|---|---|
| 干净基线 #1 | `dist/1.9.1/InputPlus.exe` | 索引只有 **349,866** 条（计划 413,850），丢条 4–6 万，`Done=false` |
| 干净基线 #2 | 同上 | 索引只有 **102,495** 条 |
| 干净基线 #3–#5 | 本轮新二进制 | **413,845 条 ×3，丢条 0，`Done=true`** |

**注意这三轮是"零注入"** —— 没有 `icacls`、没有人为捏文件，只是这台机器上杀软会自己上来扫。
也就是说旧版的失败率在这台机器上接近 100%，而它每次失败的方式都是同一句：
`commit 失败：PermissionDenied …` → `An index writer was killed.` → 整轮作废。

再看重放要对付的是什么。`ipidx` 的 `close()`（`src/ipidx/src/lib.rs:1144`）自己会 commit 一次：

```rust
pub unsafe extern "C" fn ipidx_close() -> i32 {
    if let Some(engine) = g.take() {
        let mut engine = engine;
        let _ = engine.writer.commit();          // ← 关索引时又提交一次
```

于是「关掉重开」有两种结果：待提交的文档**已经落盘了**，或者**没落**。两种情况用同一套代码处理，
就必须让重放**幂等** —— 见 9.2。

### 9.2 修法：先删后加的重放

```
commit 失败
  → Close()（它可能顺手把待提交的落盘）
  → OpenEx()（换一个干净的 writer）
  → 从第 k 条开始重放留底清单（k 由「盘上比基线多出来多少」算）
  → Commit()
```

**每个 add 之前先按路径 `DeletePaths` 一遍** —— 这一步让重放幂等，也让它同时解决两个方向的错：

- 真落过盘的：被删掉再补一次，搜索里不会出现两条一样的（append-only，写重是可见的）；
- 没落盘的：删不到东西，照常加进去。

`skipAdds` 由 `ReplayTailStart(totalAdds, DurableAddsLocked(committedDocs))` 给出：重开之后数一遍盘上
比「上次成功提交」多出来多少条，那就是 `close()` 顺手落盘的部分，跳过它们纯属省 I/O。
`DurableAddsLocked` 在没有可信基线（`committedDocs <= 0`）时**返回 0 而不是猜** ——
跳过多 = 静默丢文档，不跳只是多重放一遍（幂等），方向永远选安全的那边。

### 9.3 第一版实现错在哪（记一笔，因为它差点变成"救回来了"的新假象）

第一版按「只留尾巴」实现：`AddDocsBinary` 短收时只把没收的那几条留在清单里。自检立刻红两条：

```
索引：二进制写入的 isdir 位读回为真 → 0 条
索引：校准前 19 → 第一次 0 → 第二次 19
```

根因就是 9.1 那个发现：`close()` 自己会 commit，所以"哪些进了盘"在重开之前是**不可知**的。
最后改成「整批留底 + 重开后数一遍 + 幂等重放」，两个断言同时回绿。
代价是留底上限 `PendingDocsMax = BuildBatchDocs + 4_000 = 24_000` 条（最坏 ~36 MB），
超预算的那一批不再留底、**如实记账**（挂 `_provisionalAdds`，由提交成功 / 重放实测两个结算点收口）。

### 9.4 顺带引爆的一次风暴：`OpenEx` 1,377 次 / 2.6 秒

Phase 2 上线后 QA 注入「永久拒写」，2.6 秒里打出 **1,377 行 `打开文件索引失败`**、521.8 KB 日志、
CPU 单核均值 **135.6%**。

根因不是自愈本身，是**熔断装错了地方**：`_commitFailStreak >= 3` 才置位，而永久拒写只会产生
**1 次** commit 失败 —— 之后 writer 已死，批次直接卡在 `AddDocsBinary`，`Commit` 再也不会被调用，
streak 永远停在 1。于是 `EnsureOpenLocked` **每一批**都发一次 `OpenEx`。

Phase 3 补三道短路（都在补开之前）：

```csharp
_openFailStreak >= OpenFailStreakForBlock (3)   → 暂停 _openBlockedUntil = now + 3_000
ShouldTryReopen(writerDead, lastWriteOkMs, now, WriterDeadGraceMs, openFailStreak)
```

| 指标 | Phase 2 | Phase 3（两次独立跑） | 变化 |
|---|---|---|---|
| `打开文件索引失败` | 1,377 行 / 2.6 s（≈530 行/秒） | **4 行 / 10.0 s**、**4 行 / 10.1 s** | −99.7 % |
| 明文日志总行 | 1,385 行（521.8 KB） | **18 行** | −98.7 % |
| CPU 单核均值 | 135.6 %（峰值 182.8 %） | **82.1 % / 64.2 %**（峰值 103.1 % / 82.8 %） | −53.5 / −71.4 pp |
| 永久拒写一轮耗时 | 19.03 s（被强杀） | **11.1 s 自行退出，rc 1** | −41.7 % |

> CPU 那一栏别误读：同夹具**干净基线**就是 `WALL 96.59 s / CPU 85.36 s ⇒ 88.4 %`（全盘枚举 + 413,850 条写入）。
> 拒写轮测到的 64–82 % **低于**正常建索引，说明剩下的 CPU 是"枚举 + 写批次"本身在烧，不是重开风暴。
> 所以"CPU < 45 %"这个门槛对任何一轮都不可达，它要度量的东西已经被"日志 4 行"量死了。

### 9.5 为什么暂停是 3 秒，不是 30 秒

工程师最初给的是 30 秒，被否掉的理由是**它会挡掉真正能救回来的场景**：
6 秒拒写结束后如果能立刻补开，剩下 386,775 条可以接着写进去；而 30 秒暂停会让扫描线程
在这之前就自停（10 秒后不再等等）。

改成 3 秒 + 按**次数**预算（先连发 3 次，之后每 3 秒探测 1 次）后：
永久拒写一轮 `OpenEx ≤ 8` 次，实测 **4 次**；而 2 秒窗口那一轮自愈 1 次、重放 221 条、
`另有 221 条已重放补回`、丢条 68,348、`rc 1` —— **自愈确实发生在拒写窗口内**，暂停没把它卡死。

同一道闸必须给两个入口共用，但**自愈入口不能看 `_writerDead`**：自检抓到过
`并发写入后条目数正确 → 20 → 221`（同用例前一条断言已立 `_writerDead` 且过了 10 秒宽限，
导致普通瞬时失败不再被重放）。现在自愈入口吃 `_openBlockedUntil`、不看 `_writerDead`。

### 9.6 失败路径的记账：`atRisk - landed`，以及 5,015 条那笔学费

第一版按「整份清单」记丢条（宁可多记），QA 立刻算出不自洽：

```
文档总数 386,775 + 丢条 32,087 = 418,862  >  计划 413,847
```

多出来的 5,015 条**既在盘上又在丢条里** —— 它们是被 `close()` 那句 commit 落了盘的。
现在改成实测差值：

```
baseDocs = _docs > 0 ? _docs : _docsAtRoundStart      ← 本轮还没成功提交过时退回开扫前的盘上条数
landed   = 重开之后盘上条数 - baseDocs
atRisk   = totalAdds + _provisionalAdds
lostAdds = atRisk - landed                            ← 只有这部分记丢条
```

恒等式由此成立：`文档总数 + 丢条 <= 计划条数`。四轮实测：`144,702 / 141,336 / 413,849`，
全部 `≤ 413,850`（改之前是 `418,862 > 413,847`）。

"救回来多少"单列一本账（`_replayedBack`，展示为「另有 M 条已重放补回」），**不参与**
`RoundIncomplete` / `Done=true` 的判定 —— 拿它去抵丢条等于给"少了一截"开后门。

### 9.7 最后一格：重放短收被当成功（QA 第三轮，中危）

`ReplayOps` 原来只判 `AddBatch(...) < 0`。但 `AddDocsBinary` 返回的是**接收条数**：
磁盘被持续捏住时它短收，`0 <= got < docs.Count`，代码照样 commit 并 `return true`，
于是 `_replayedBack += totalAdds` 把「提交 400 条」记成「救回 400 条」，而 400−got 条的损失
**没有任何一本账记得**。QA 现场：两次「重放 400 条成功」，盘上只多 201 条 / 2 条。

这正是 Phase 1 那句承诺「自愈成功 ⇒ 一条都不丢」剩下的唯一口子。修法（`f914422`）：

```csharp
plannedAdds  += docs.Count;
acceptedAdds += Math.Min(got, docs.Count);
// got < docs.Count 不中断：顺序没坏，中断只会让后面 op 里的文档也无谓地丢
```

调用点只在**成功分支**记账：

```csharp
int shortfall = ReplayShortfall(plannedAdds, acceptedAdds);
if (shortfall > 0) { CountDroppedLocked(shortfall); NoteWriteFault("索引重放短收：…"); }
Interlocked.Add(ref _replayedBack, totalAdds - shortfall);   // 不再是 totalAdds
```

**不能记在 `ReplayOps` 里面**：它返回 false 时会落到失败分支，那里已经用 `atRisk - landed`
算过一遍，两处都记就是双计、恒等式当场撑破。**也不能不记**：成功自愈之后
`ForgetPendingReplayLocked()` 把留底清了，这几条从此没人再重放。

自愈日志同时补上「实际接收」——短收时那句「重放 400 条」是**误导读者的**，QA 就是被它骗的：

```
第 2 次重开+重放成功（重放 400 条，实际接收 221 条，179 条记丢条）
```

无短收时文案与旧版**逐字一致**（`重放 5,000 条`），所以既有的日志断言与 1:1 计数不受影响。
`ReplayShortfall` 是纯函数，六个边界都钉在 `SelfTest.LogThrottle.cs` 第 ⑬ 组：
`(400,400)=0`、`(400,221)=179`、`(400,0)=400`、`(0,0)=0`、
`(400,-1)=400`（ABI 异常不许变成负缺口去抵别的账）、`(400,999)=0`、`(-5,-5)=0`。

### 9.7.1 但短收记账接不住真正的那一半：**缺口在落盘，不在接收**

QA 复测三遍，三遍都没触发短收记账 —— 而现场依然缺 199 条：

```
18:26:35.107 索引已自愈：第 1 次重开+重放成功（重放 400 条）
18:26:35.226 索引已自愈：第 2 次重开+重放成功（重放 14 条）
[FAIL] 索引：并发写入后条目数正确 → 20 → 221（期望 +400）
```

`plannedAdds == acceptedAdds == 400` ⇒ 短收算出 0 ⇒ `CountDroppedLocked` 一次没调。
根因在 Rust 侧：`add_docs_common`（`src/ipidx/src/lib.rs:1348-1376`）只对**空路径** `continue`，
其它写失败一律 `return -5` —— 所以"盘被捏住"**从不产生短收**，它产生的是「全接收了、只落了一部分」。

**199 条是怎么溜走的**：`skip = CurrentDocCount() − committedDocs`（旧 `DurableAddsLocked`）
把**一个总数**当成了**留底清单的前缀长度**去跳过。这个映射没有任何证据，而它骗人的方式不对称：
跳过错了是把"其实没进盘"的文档当成"已经落盘"（此后不会再被重放，**三本账一本都不进**）；
跳过少了只是多烧一点 I/O（重放是先删后加、幂等的）。所以判据只能有两档：

```csharp
grew >= totalAdds              → 整份跳过（唯一的省 I/O 格）
0 < grew < totalAdds           → 一律 0（宁可多放一遍）
```

然后 `Commit()` 返回 0 **不算成功**，数一遍盘：`landed = CurrentDocCount() − landedBase`。
不够就 `skip = 0` 整份重放一次，仍不够才 `break` 到失败分支按 `atRisk − landed` 记账 ——
**能救回来却记丢，和救不回来如实记账，是两种性质。**

最后一段是让 `Done` 变成"有内容的承诺"：成功分支的丢条按落盘算，`booked > 0` ⇒
`droppedDocs > 0` ⇒ `RoundIncomplete` 自动为真 ⇒ 不写 `Done=true`。`RoundIncomplete` 一行未改。

前后对照（同一份自检，只换二进制）：

| 二进制 | `--only=QbarIndex` |
|---|---|
| 修前 | 8 轮栽 **3** 轮：`20 → 221`（与 QA 现场逐字一致）、**`20 → 22`**（skip 吃掉 398，同一根因更狠）、`20 → 220` |
| 终版 | **19 轮 19/19 `20 → 420`**，9 轮导出明文 1,800 行里 `记丢条` / `重放落盘不足` / `重放短收` 全 **0 行** |

#### 两个"反方向"的错误，值得单独记一笔

统一分母之前，`expected` 扣了 `deleteOps` 而 `landedAfterNet` 没扣，于是**什么都没丢却记了一整批**：

```
索引已自愈：第 4 次重开+重放成功（重放 400 条，实际接收 400 条，400 条记丢条）
```

方向是**多记**：不会藏文档，但 `RoundIncomplete` 拿到假信号 ⇒ `Done=false` + 下次启动整盘重扫
（80–100 s）+ 状态页写"本轮丢条 400 条"。**9.1 那个毛病是"什么都没丢却说 Done=true"，
这个是"什么都没丢却说没建成" —— 同一个病、反着犯。** 改法是分母统一到接收数、
`expectedGrow` 当**下界**用（delete 没真删掉东西时不报缺口），宁可少记一笔也不假丢。

还有一个更小的：`measurable == false`（`Stats()` 读盘失败）时 `landedOnHeal` 恒 0，
文案判 `landedShort > shortfall` 就会打出"盘上只多 0 条"——**那一格根本没读到盘**。
现在 `measurable` 是文案的**前置条件**（`landedBranch = measurable && landedShort > shortfall`），
测不出时打 `实测净增 未测` 而不是 `0`。**日志说"不知道"，比说一个假的 0 强。**

> 副作用要写下来：分母统一之后，落盘不足会先 `break` 到失败分支，所以成功路径的
> `landedShort` **恒为 0**，那句"索引重放落盘不足"和那五个数（提交/接收/删除/期望净增/实测净增）
> **打不出来**。代码留着是防御性的（防止将来有人再把验证与记账拆成两个分母），
> 但别指望在日志里看到它。真正的缺口在失败分支的「索引写入器换了 N 次都没救回来」那行。
> 下一轮若要让仪器活，把它搬到失败分支 —— 这一轮刻意不动，因为它在发版路径上。

### 9.8 实测总表（v1.9.2 验收）

| 场景 | 结果 |
|---|---|
| 干净基线 ×3 | **413,845 条 / 丢条 0 / `Done=true`**（旧版同条件 2/2 失败） |
| 58 ms 瞬时拒写 | 自愈 3 次、重放 5,000 条、**413,849**、丢条 0、`Done=true`、`--qbar-query` 40/40 与 2/2 全唯一 |
| 12 次自愈（压力轮） | `413,845 = 250,000 + 163,845`、零丢条 |
| 2 s 拒写 | 自愈 1 次、重放 221 条、`另有 221 条已重放补回`、丢条 68,348、rc 1 |
| 6 s 拒写 | 可搜 **72,738** 条、丢条 71,964、rc 1、`Done=false`（旧版同条件是静默丢 79.8% 且写 `Done=true`） |
| 永久拒写 ×2 | `OpenEx` 4 次、日志 18 行、11.1 s 自行退出、rc 1、`Completed: []` |
| 主路径 3 轮 / 25 次自愈（终版） | **`盘上 == 计划` 413,861 ×3**、丢条 0、`Done=true`；`另有 8,733 / 11,013 / 6,140` 与逐条重放之和**逐项相等** |
| 主路径 9 s 全程拒写（终版） | `193,523 = 162,055 + 31,468`、丢条 72,875（另有 6,824）、`Done=false`、`FinishedAt=0001-01-01`、rc 1 |
| 失败分支口径（终版，**上界**） | `索引写入器换了 3 次都没救回来…5,035 条记入丢条`。这一格要读准：那轮收尾那次重开被 3 秒暂停**闸掉了**（`tryFinalReopen=false`，`NoteOpenFailure` / `RememberOpen` 都在闸内 ⇒ 一行日志都不打），所以 `Stats()` 读到 0 是**读不到**、不是量出来 0，`5,035 = atRisk − 0` 是**按整批计的上界**；`72,875` 里走同一支的部分同理，其余约 67,840 来自 `FlushBatch` 整批记账（`batch.Count` 精确） |
| 夹具 `20 → 221` 现场 | 改前 8 轮栽 3 轮（`20 → 221` / `20 → 22` / `20 → 220`）；**终版 19 轮 19/19 `20 → 420`**，明文 1,800 行里 `记丢条` 0 行 |

恒等式三处逐字相等：`413,849 = 249,999 + 163,850`、`72,738 = 68,020 + 4,718`、
`413,850 = 250,000 + 163,850`。

> **这一张表里有两组数，别跨组拼账**（QA 第六轮勘误）：`413,845` / `413,849` / `413,861` /
> `8,733` / `11,013` / `6,140` 是**工程师自跑**的三轮；`413,877` / `3,571` / `193,523` /
> `72,875` / `6,824` / `5,035` 是**QA 复测**的另一组。两组各自内部自洽
> （每一组里「另有 M 条」都逐项等于该组逐条重放之和），但把它们当"同一批三轮"引用就对不上。

### 9.9 仍然没解决的（别把它们当成已修）

1. **3–8 秒中长故障窗口没有实测**。只测了 58 ms / 191 ms / 712 ms / 2 s / 6 s / 9 s 全程。
   按现有推算，这个区间会"补开成功但这一批已记丢条"——可接受，但没验过。
2. **`EnsureQueryable` 不共享那 3 秒暂停**：只吃 1 秒节流。大盘拒写 + 并发查询时，
   查询侧仍可能每秒发 1 次 `OpenEx`。本轮 2 次永久拒写里没有并发查询，未覆盖。
3. **自愈轮比干净基线少 1 条**（413,849 vs 413,850，丢条 0）。方向是"漏"不是"重"
   （重复检查全唯一）。两个候选：枚举→读取之间文件消失被静默跳过；或重放"先删后加"
   把同路径文档折叠。要定死只需在读取失败那条 `continue` 上记一笔。
4. **失败轮 `state.json` 的 `StartedAt == FinishedAt`**（差 0.3 µs）。失败轮已不复现
   （`FinishedAt` 是 `0001-01-01`，很诚实），只剩"复用已就绪索引、重写 state.json"这条路。
5. **全量自检在这台机器上拿不到 0 失败**。三次全量 8,732/30、8,763/1、8,762/2，失败集合每次不同、
   全是夹具 store 的 `.idx/.pos/.term/.fast` `PermissionDenied`；**未改动的 `dist/1.9.1` 跑同组也偶发**
   （3 轮 1 挂 vs 新二进制 8 轮 2 挂，同量级）。要拿到干净的全量 0 失败，得把
   `inputplus-qbar-idx-<guid>` 加进杀软排除，或给夹具 store 加文件锁重试。**这是环境债，不是索引逻辑。**
6. **成功分支的"落盘不足"文案与那五个数是死代码**（见 9.7.1 末尾的引述）。分母统一之后那一支
   在运行时不可达：`measurable && landedOnHeal < expectedGrow` 会先 `break` 到失败分支，
   所以走到记账行必然 `landedShort ≡ 0`。它不影响任何数字，留着是防御性的；
   **下一轮若要让仪器活，把它搬到失败分支**（那里才是 `5,035 = atRisk − landed` 出现的地方）。
7. **失败分支的丢条在 `Stats()` 读不到时是"上界"，不是实测值**：`CurrentDocCount()` 读不到回 0，
   于是 `lostAdds = atRisk`（整批计）。方向保守（`Done=false` 已写死，不会放过缺口），
   但状态页会把上界读成实测。要改得动记账数（加第三态 + 报文标"按整批计"），
   属于发版后评估的活。**这一条是 9.8 那行 `5,035` 的口径来源，别再把它当"实测差值"引用。**

---

# 第十章 v1.9.3：把 `skip` 删掉（1.9.2 自己的静默丢口）

> 1.9.2 发版后立刻做的回归压测抓到了它。**这一章只讲一件事：一个判据在什么情况下
> 方向就错了**，以及为什么"删掉它"比"把它改严"更正确。

## 10.1 现场：`丢条 0`、`Done=true`，索引少了 200 条

夹具是"两个线程各 upsert 200 条不重叠路径，期望 `20 → 420`"，跑 30 轮，第 12 轮：

```text
[观测] 并发写入：20 → 220（期望 +400，写回 200/200 条 · 丢条 0 · 问题 无
       · 本轮自愈: 1 次 · 最后一次 第 1 次重开+重放成功（重放 400 条，跳过 200 条，
         实际接收 200 条〔跳过分母：清单 add 200 · 删除 200 · 基线 220 · 实测增量 200〕））
```

每一个被记账的量都对：200 条落盘是真的（220 → 420），0 条丢条是真的（skip 认为一条没丢），
`Done=true` 也是按当时那本账算出来的。**错的是那本账。**

## 10.2 为什么 `skip` 的判据在 upsert 批次里永远不成立

1.9.2 的判据（`ReplaySkipAdds`）：

```text
盘上增量 >= 清单里的 add 条数  ⇒  整份都已落盘  ⇒  这 200 条 add 可以整份跳过
```

三个事实叠在一起就毁了它：

1. `ApplyUpsert` 是**先删后加**：`stale`（全部待写路径）先 `DeletePaths` 再加。
2. `RetainForReplayLocked(docs, stale, added)` 把 **delete 与 add 都留了底**，
   所以清单形状是 `[delete 200][add 200]`，`deleteOps = total − totalAdds = 200`。
3. `ReplayOps` 对 delete **无条件执行**（删除失败只记日志，不改变流程），
   而 add 才是被 `skip` 吃掉的那一半。

于是同一次重放里：delete 把 `Close()` 刚落盘的 200 条删掉 → add 整份跳过 → **净 −200**。
让这批文档 durable 的动作，和撤销它的动作，在同一次重放里先后发生。
`skip` 数的是"盘上多了几条"，而重放的动作**既有加也有删** —— 判据的方向从一开始就错了。

## 10.3 为什么是"删掉"而不是"改严"

把判据改严只有两条路，都不成立：

* **要求"盘上增量 == 清单 add 条数"**：同样中招 —— 现场正好是 200 == 200。
* **扣掉 deleteOps 再比**（`增量 + deleteOps >= add 条数`）：等价于承认"这 200 条会被自己删掉"，
  那就不该跳；一旦不跳，`skip` 在任何带 delete 的批次上都恒为 0 —— **函数已经没有定义域了**。

纯 add 批次（全量扫描）里 `skip` 是成立的，但它省下的只是"重放一批已经落盘的文档"的 I/O，
而自愈是稀有事件。**用几百次 I/O 换一次"判据可能骗人"的机会，不划算。**

所以 1.9.3：`ReplayOps` 去掉 `skipAdds` 参数、恒为整份重放；
`ReplaySkipAdds` / `ReplayTailStart` / `DurableAddsLocked` 三个纯函数连同 11 个钉子一起删除
（`--only=LogThrottle` 93 → 82）。留着"没定义域的函数 + 还绿着的钉子"，
就是留一台会撒谎的仪器 —— 下一轮改代码的人会以为它还在保护什么。

## 10.4 顺手把落盘基线也换成"现场数"

同一处代码里，落盘验证的基线原来是 `_docs`（"上一次成功提交时盘上有多少条"）。它有两个毛病：

* 只在 `Stats()` 成功时刷新 —— 并发轮里可能停在**别的线程那一批提交之前**；
* 它答的是"上次提交时多少条"，我们要问的是"**这次 `Close()` 之前**多少条"。

改成每次尝试**在 `Close()` 之前**现场数一遍（`landedBase = DocsIfKnown()`）；
读不到（`-1`）则 `measurable = false`，那一格只记客观已知的接收缺口 ——
不许把"不知道"写成"盘上只多 0 条"（这是 1.9.2 第六轮就立下的规矩，这条基线是它唯一还没覆盖的地方）。
失败分支的 `baseDocs`（`atRisk − landed` 那个分母）同步改用它。

## 10.5 证据

| 二进制 | 轮次 | `20 → 420` | 其它 |
|---|---|---|---|
| `dist/1.9.2/InputPlus.exe` | 44 | 42 | **2 轮 `20 → 220`**（丢条 0、`Done=true`、日志里 `跳过 200 条`） |
| 1.9.3 | 40 | **38** | 2 轮 `0 → 0` + `PermissionDenied`（`.term` / `.fieldnorm`，杀软捏住夹具 store，写时就没进去） |

40 轮里 28 次自愈（1 次 / 2 次 / 3 次都有）、**0 行 `记丢条`、0 行 `跳过 N 条`**。
`--only=LogThrottle` 82/0、`--only=QbarIndex` 171/0。

> 注意 `skip` 消失后，"重放 400 条"这个数字不再需要 `实际接收 N 条` 那一半来解释 ——
> `重放 400 条` 现在就是**真的提交了 400 条**。日志里少一个数，但那个数原本是用来
> 描述一个不该存在的动作的。

## 10.6 这一章留下的教训（给下一次改这段代码的人）

1. **"盘上多了 N 条"永远不能证明"清单里的某 N 条在盘上"。** 数是标量，清单是序列；
   只要重放动作里同时存在加和删，标量就不可逆。
2. **判据的代价要同向比较**：跳过省 I/O、跳错丢文档。两者差一个数量级时，
   永远选"多烧 I/O"那一边 —— 1.9.2 写下了这句话，却在同一段代码里反着做了一次。
3. **删代码时把钉子一起删。** 留着绿的钉子比留着红的更危险：它证明的是一个不再被调用的函数。

## 10.7 独立复核（110 轮）与它抓到的一处反方向回归

复核由另一个 QA 独立做（不看我的结论，只看代码与日志）：**PASS**。

| 项 | 结果 |
|---|---|
| 构建 `-c Release -t:Rebuild` | 0 错误 / 108 警告；无一条来自 `QbarIndex.cs` / `SelfTest.LogThrottle.cs`，悬空 `<see cref>` 0 条 |
| `--only=LogThrottle` / `--only=QbarIndex` | **82/0** / **171/0** |
| 压测 110 轮（串行 18 + 6×6 并发 36 + 人为注入 56） | **全部 `20 → 420`**，无 220 / 221 / 任意 <420 |
| 110 轮里"跳过 N 条" / "记丢条" | **0 次 / 0 次** |
| 自愈真实触发 | 3 次（用 `FileShare.None` 占住夹具 `meta.json` / `.store` 人为制造拒写）→ `20 → 420` |

复核同时指出两件我该改的事，其中一件是**我这一轮新引入的**：

1. **失败分支的基线配错了分母（反方向：记多）。** 我把 `baseDocs` 换成了 `landedBase`，
   而它是"**最后一次**尝试 Close 前"的数，已经把前几次 Close 落盘的条数算进去了；
   失败分支的 `atRisk` 却仍是整份 `totalAdds`。于是"第 1 次 Close 已落 200、后面几次
   `ReplayOps` 失败而 `OpenEx` 仍成功"这一格会算出 `grew = 0` ⇒ 把已在盘上的 200 条
   **记成丢条** ⇒ `盘上 + 丢条 > 计划`，且误写 `Done=false`（整盘重扫）。
   不会丢文档，但那是 1.9.1 那个"假丢"的病反着犯。
   修法：失败分支改用**第一次尝试之前**的基线（`firstBase`，只在 `attempt == 1` 取，
   即使那次读不到也不在后几次补），每次尝试的落盘验证仍用各自的 `landedBase`。
2. **死参数与死文案**：`NoteHeal` 的 `skipped` 恒为 0，已连同"跳过 N 条"那一段一起删除；
   3 处注释里的 `skipAdds` 标成历史。

### 这一轮仍然承认的残留风险（复核提出，没有改代码）

* **`DeletePaths` 失败 + 该路径已落盘** ⇒ 重放会把它再 add 一次，tantivy 是 append-only，
  搜索里可能出现同路径两条。现在只记一行 `WarnOnce`，没有并进问题字段
  （并进去就会让整轮 `Done=false`，代价是每次瞬时删除失败都触发整盘重扫）。
  这条是**多**不是**少**，与本章修掉的静默丢条方向相反；`--only=QbarIndex` 的
  "恰好 +400" 断言能抓到它。
  **★ 1.9.4 已修**：删不掉就不 add + 纯删除进重试队列 + 单开一本"可能残留"的账，
  见本章 **10.8**。这条留在原处是为了记住"当时为什么判它先不改"。
* 自愈一次最多 4 遍清单（3 次尝试 + 1 次强制全放），上限 `PendingDocsMax`；I/O 可接受，未实测极端值。

## 10.8 v1.9.4：上面那条"残留风险"已经修掉（1.9.3 交付时它还只是文档里的一行）

1.9.3 交付说明里写的是"已记入文档、未改行为"。用户回了一句：
**「那这个问题为什么不修呢？一起修啊！」** —— 下面就是那次修。

### 10.8.1 先把当时的取舍判据拆开：它把两件事绑死了

当时不改的理由是"并进问题字段会让每次瞬时删除失败都写 `Done=false` + 整盘重扫"。
这个担心本身成立，但它默认了**记账**与**写重**是同一件事：

| 问题 | 需要的动作 | 需要 `Done=false` 吗 |
|---|---|---|
| 索引里多了一条同路径条目 | **不要写**（撤掉 add） | 不需要 |
| 用户要知道"这一轮可能不干净" | 记进一本**方向相反**的账 | 不需要 |

拆开之后结论就翻了：写重这一半可以**直接消掉**（不写），根本不用碰 `Done`；
记账那一半单开一本账（`StaleLeftDocs`）就行。当时那笔"代价"其实不存在。

### 10.8.2 修法：`delete` 失败 ⇒ 不许 `add`

```csharp
// 1.9.3（两处同形）
if (TantivyApi.DeletePaths(stale) < 0)
    CoreLog.WarnOnce("删除旧索引条目失败", "…");   // 然后照加 → 永久两条

// 1.9.4
if (!TryDeletePaths(stale))                        // 连试两次
{
    NoteWriteFault(…);
    if (docs.Count == 0) QueueRetryDelete(stale);  // 纯删除：排队，下次写入前补删
    return false;                                  // upsert：这一批不写
}
```

三个决定，每个都有替代方案被否掉：

1. **选"少"不选"多"**：这一批没写进去有账（失败分支按 `atRisk - landed` 实测记）、有修
   （`Done=false` → 重扫）；写重了的那份永久、无声、无账。宁可落到有账有修的一侧。
2. **纯删除不排队 `add`，只排队 `delete`**：upsert 批次里 delete 与 add 是同一批路径，
   排队等于"过一会儿把它们删掉、但没人再加回来" —— 那个文件会从索引里**彻底消失**，
   比留着旧版本糟得多。所以 `ReplayOps` 会先算出清单里所有 add 的路径，命中的不进队列。
3. **清账在"删除被 writer 接收"那一刻**，不等提交成功：留在队列里等下一次，那条迟到的
   `delete_term` 会把它之后 add 的同一路径一起删掉（文档消失）。两害相权取轻。

### 10.8.3 新的不变式（可以直接拿它审这段代码）

> 索引里**不可能**出现同一路径两条 —— 除非有人绕过 `TryDeletePaths`。
> 因为每一条 `add` 前面都有一句"先删干净，删不干净就不写"。

这条不变式比 9.x 那两条（`盘上 + 丢条 <= 计划`、`Done` 唯一信号源）更硬：
它不依赖任何计量，只依赖**控制流**。计量会撒谎，控制流不会。

### 10.8.4 自检：注入才测得到

"删除失败"在健康机器上一次都不发生（30 轮压测碰到 0 次），不注入就等于没修也会全绿。
新增 `SetDeleteFaultForTest(n)`（只有自检进程写它，生产路径一个字都不多）：
`TryDeletePaths` 里最前面那句读它，命中就返回 `false` 并消耗一次。

九条钉子把两个方向都钉住：

* v1.9.4 的**九条**里最关键的两条：
  `索引：删除失败时这一批不写（宁可少一条，不写重）`、
  `重放：add 前删除失败就不写（同一路径两条的唯一入口被堵上）`；
* 另外七条守"能补上"与两本账（见 CHANGELOG v1.9.4 一节）。

注入的**次数**要算准：`TryDeletePaths` 每个位置连试 2 次，所以重放路径要注入 4 次
（清单里 delete op 2 次 + add 前 2 次）。第一版只注 2 次，delete op 把额度吃光，
add 前的删除就"成功"了 —— 断言红得对，原因是我给少了。这种红是好事：
它证明注入真的生效了，而不是"测了个空"。

### 10.8.5 实测

| 项 | 结果 |
|---|---|
| `--only=QbarIndex` | **180 / 0**（1.9.3 是 171 项，新增 9 条） |
| 连跑 10 轮 | **180 / 0 全绿**，每轮 `20 → 420`（期望 +400，写回 200/200） |
| `--only=LogThrottle` | **82 / 0**（本轮没删纯函数，也没加） |

### 10.8.6 还留着的两件事（写在实现里，不是"待办清单"）

* 清单里还要 `add` 回来的路径不进重试队列 —— 见 10.8.2 第 2 条，这是**故意**的；
* 清账早于提交的那条窗口 —— 见 10.8.2 第 3 条，最坏结果是幽灵再活一轮。

两条都在 `QueueRetryDelete` / `DrainRetryDeletes` 的注释里写了"为什么不那样做"，
读那段代码的人不需要回来翻这里。
