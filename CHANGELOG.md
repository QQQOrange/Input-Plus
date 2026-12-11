## v1.9.2 — writer 被 kill 不再作废整轮（自愈：换 writer + 幂等重放）

v1.9.1 把"索引残缺被登记成完整"修好了 —— 它开始**说实话**。这一轮接着修的是
"为什么会残缺"：`tantivy` 的 writer 一旦因为 IO 错误被标成 killed，**这个 writer 就永远复活不了**，
而旧代码的选择是"整轮作废"。在这台机器上，这个选择的后果是**接近 100% 的失败率**：
零注入的干净基线连跑两次都只写进 349,866 / 102,495 条（计划 413,850）。

同一台机器、同一个夹具、同一天：

| 二进制 | 干净基线结果 |
|---|---|
| `dist/1.9.1/InputPlus.exe` | 349,866 条（丢条 4–6 万）、102,495 条 —— **2/2 失败** |
| 本轮 | **413,845 条 ×3，丢条 0，`Done=true`** |

### 根因：writer 死了不可复活，而"关掉重开"那一步自己会 commit

`src/ipidx/src/lib.rs:1144`：

```rust
pub unsafe extern "C" fn ipidx_close() -> i32 {
    if let Some(engine) = g.take() {
        let mut engine = engine;
        let _ = engine.writer.commit();          // ← 关索引时又提交一次
```

于是「关掉 → 换 writer → 重放」这条路有两个必须同时成立的约束：
重开之后**不知道**上一批到底落没落盘（只能数一遍），而重放**必须幂等**（写重了搜索里会出现两条一样的）。

### 修法（四层，每层都有实测）

**① 先删后加的重放。** 每个 add 之前先按路径 `DeletePaths`：真落过盘的被删掉再补一次，
没落盘的删不到东西照常加进去。重放起点由「重开后盘上比上次成功提交多出来多少」决定
（`ReplayTailStart` + `DurableAddsLocked`）；没有可信基线时**返回 0 而不是猜** ——
跳过多 = 静默丢文档，不跳只是多重放一遍（幂等），永远选安全的那边。

第一版按"只留尾巴"实现，自检立刻红两条（`isdir 位读回为真 → 0 条`、`校准前 19 → 第一次 0`），
根因就是上面那句 `close()` 自己 commit —— 于是改成**整批留底 + 重开后数一遍**。
留底上限 `24,000` 条（最坏 ~36 MB），超预算的那批不再留底并**如实记账**。

**② 补开熔断：`OpenEx` 1,377 次 / 2.6 秒 → 4 次 / 10 秒。**
第一版自愈上线后，QA 注入"永久拒写"打出 1,377 行 `打开文件索引失败`、521.8 KB 日志、
CPU 单核均值 135.6%。根因是熔断装错了地方：`_commitFailStreak >= 3` 才置位，
而永久拒写只产生 **1 次** commit 失败（之后 writer 已死，批次卡在 `AddDocsBinary`，`Commit` 再不会被调用），
streak 永远停在 1 → 每一批都发一次 `OpenEx`。修法是补开之前三道短路：
`_openFailStreak >= 3` → 暂停 3 秒、`ShouldTryReopen` 判宽限、补开失败单独计数。

| 指标 | 修前 | 修后（两次独立跑） |
|---|---|---|
| `打开文件索引失败` | 1,377 行 / 2.6 s | **4 行 / 10.0 s**、4 行 / 10.1 s |
| 明文日志总行 | 1,385 行（521.8 KB） | **18 行** |
| CPU 单核均值 | 135.6 %（峰值 182.8 %） | **82.1 % / 64.2 %** |
| 永久拒写一轮 | 19.03 s（被强杀） | **11.1 s 自行退出，rc 1** |

暂停取 **3 秒不是 30 秒**：30 秒会把"6 秒拒写结束后立刻补开、接着把剩下 386,775 条写进去"
这条路彻底堵死（扫描线程 10 秒后自停）。3 秒 + 按次数预算后，永久拒写一轮 `OpenEx ≤ 8`（实测 4），
而 2 秒窗口那一轮自愈确实发生在拒写窗口内（自愈 1 次、重放 221 条、`rc 1`）。

**③ 失败路径按实测差值记账。** 第一版按"整份清单"记丢条（宁可多记），QA 当场算出不自洽：

```
文档总数 386,775 + 丢条 32,087 = 418,862  >  计划 413,847
```

多出的 5,015 条**既在盘上又在丢条里**（它们被 `close()` 那句 commit 落了盘）。改成
`lostAdds = atRisk - landed`（`landed` 从盘上实测），四轮恒等式全部 `≤ 计划`：
`144,702 / 141,336 / 413,849 ≤ 413,850`。"救回来多少"单列一本账（「另有 M 条已重放补回」），
**不参与** `Done=true` 判定 —— 拿它抵丢条等于给"少了一截"开后门。

**④ 重放短收必须记账（QA 第三轮，中危）。** `AddDocsBinary` 返回的是**接收条数**，
而 `ReplayOps` 只判 `< 0`：磁盘被持续捏住时它短收（`0 ≤ got < docs.Count`），代码照样 commit
并 `return true` → `_replayedBack` 把「提交 400 条」记成「救回 400 条」，损失的 400−got 条
**没有任何一本账记得**。QA 现场：两次"重放 400 条成功"，盘上只多 201 条 / 2 条。

现在：`got < 0` 才放弃；短收不中断（顺序没坏），按 `shortfall = planned − accepted` 记丢条、
`_replayedBack` 记 `totalAdds − shortfall`，自愈日志同时打「实际接收」：

```
第 2 次重开+重放成功（重放 400 条，实际接收 221 条，179 条记丢条）
```

无短收时文案与旧版逐字一致（`重放 5,000 条`），既有日志断言与 1:1 计数不受影响。

**⑤ 但短收记账接不住真正的那一半 —— 而 QA 把它抓出来了。** `add_docs_common`
（`src/ipidx/src/lib.rs:1348-1376`）只对空路径 `continue`，其它写失败一律 `return -5`：
所以"盘被捏住"**从不产生短收**，它产生的是「全接收了、只落了一部分」。现场（3/3 复现）：

```
索引已自愈：第 1 次重开+重放成功（重放 400 条）
[FAIL] 索引：并发写入后条目数正确 → 20 → 221（期望 +400）
```

`plannedAdds == acceptedAdds == 400` ⇒ 短收算出 0 ⇒ `CountDroppedLocked` 一次没调 ⇒
**199 条没有任何一本账，而 `Done` 会照写 `true`**（`RoundIncomplete` 四条判据全 false）。

199 条是这样溜走的：`skip = CurrentDocCount() − committedDocs`（旧 `DurableAddsLocked`）
把**一个总数**当成了**留底清单的前缀长度**去跳过。一旦这个差值高估，它就把"其实没进盘"的
199 条当成"已经落盘"跳过 —— 被跳过的文档既不进 writer、也不进盘、重放清单还会被
`ForgetPendingReplayLocked` 放掉，**三本账一本都不进**。

改法三条：

* **`skip` 只有两档**：`grew >= totalAdds` 才整份跳过，`0 < grew < totalAdds` **一律 0**。
  `skip=0` 不会写重（重放是先删后加、幂等的），只是多烧一点 I/O；跳错一次是静默丢文档。代价差一个数量级。
* **`Commit()` 返回 0 不算成功，数一遍盘才算**（`LandedSince`）：落不全就 `skip=0` 整份重放一次，
  仍不够才 `break` 到失败分支按 `atRisk − landed` 记账 —— 能救回来却记丢，和救不回来如实记丢，是两种性质。
* **落盘缺口必须变成丢条**（`ReplayBooked`，`Done` 的唯一信号源）：
  `booked = min(planned, max(短收, 落盘缺口))`，`booked > 0` ⇒ `droppedDocs > 0` ⇒
  `RoundIncomplete` 自动为真 ⇒ 不写 `Done=true`。`RoundIncomplete` **一行未改** ——
  它一直是对的，错的是喂给它的 `droppedDocs` 是假的。

另加第三态 `DocsIfKnown()`：`Stats()` 读不到时回 **-1**（读不到和"索引是空的"都回 0，长得一样）。
测不出就 `measurable=false`、只记客观已知的短收，**不按"盘上一动不动"猜** ——
那种局面 `writerClosed` 已为真、`Done` 本来就写不出去，而记满会撑破 `盘上 + 丢条 <= 计划`。

同一份自检、只换二进制的前后对照：

| 二进制 | `--only=QbarIndex` |
|---|---|
| `f914422`（改前） | 8 轮栽 **2** 轮：`20 → 221`（与 QA 现场逐字一致）、**`20 → 22`**（skip 吃掉 398，同一根因更狠） |
| `33a80b4`（改后） | **6 轮 6/6 `20 → 420`**，丢条 0，全部 171/0 |

主路径验收（`--index-status --rebuild` 真扫 C:\ D:\，第 10 秒 `icacls` 捏住索引目录 4 秒）：

```
状态:   本轮没建完，但索引已恢复可搜：79,601 个文件、5,569 个目录
写入异常: 本轮丢条 62,284 条（另有 5,461 条已重放补回）
文档总数: 85,170   文件/目录: 79,601 / 5,569   退出码: 1
state.json: { "Done": false, "Completed": [], "Roots": ["C:\\","D:\\"] }
```

### 这一轮的实测总表

| 场景 | 结果 |
|---|---|
| 干净基线 ×3（零注入） | **413,845 条 / 丢条 0 / `Done=true`** |
| 58 ms 瞬时拒写 | 自愈 3 次、重放 5,000 条、**413,849**、丢条 0、`Done=true`；`--qbar-query` 抽查 40/40 与 2/2 全唯一（无写重） |
| 12 次自愈压力轮 | `413,845 = 250,000 + 163,845`、零丢条 |
| 2 s 拒写 | 自愈 1 次、重放 221 条、丢条 68,348、`rc 1` |
| 6 s 拒写 | 可搜 **72,738** 条、丢条 71,964、`rc 1`、`Done=false`（旧版同条件静默丢 79.8% 且写 `Done=true`） |
| 永久拒写 ×2 | `OpenEx` 4 次、日志 18 行、11.1 s 自行退出、`rc 1`、`Completed: []` |
| 主路径 3 轮、25 次自愈（终版） | **`盘上 == 计划` 413,861 ×3**、丢条 0、`Done=true`；`另有 8,733 / 11,013 / 6,140` 与逐条重放之和**逐项相等** |
| 主路径 9 s 全程拒写（终版） | `193,523 = 162,055 + 31,468`、丢条 72,875（另有 6,824）、`Done=false`、`FinishedAt=0001-01-01`、`rc 1` |
| 失败分支口径（终版，**上界**） | `索引写入器换了 3 次都没救回来…5,035 条记入丢条`。这一格要读准：那轮收尾那次重开被 3 秒暂停**闸掉了**（`tryFinalReopen=false`，且 `NoteOpenFailure` / `RememberOpen` 都在闸内 ⇒ **一行日志都不打**，所以"没有失败行"不等于"成功"），于是 `Stats()` 读到 0 是**读不到**、不是量出来是 0，`5,035` 是**按整批计的上界**。`72,875` 里走同一支的部分同理；其余约 67,840 来自 `FlushBatch` 整批记账（那批从没进 writer，`batch.Count` 是精确的） |
| 夹具 `20 → 221` 现场（改前 vs 终版） | 改前 8 轮栽 3 轮（`20 → 221` / `20 → 22` / `20 → 220`）；**终版 19 轮 19/19 `20 → 420`**，`记丢条` 0 行 |

恒等式三处逐字相等：`413,849 = 249,999 + 163,850`、`72,738 = 68,020 + 4,718`、
`413,850 = 250,000 + 163,850`。

### 顺带修掉的三件小事

* **`--index-status` 退出码**：丢条 > 0 现在返回 **1**（原来丢 32,087 条也返回 0）；
  `Done=false` 与 `Problem` 非空同样返回 1。四行退出码矩阵写在 `QbarSearchCli.cs` 的注释里。
* **`--index-status` 会永久挂住**：`RunIndexStatusCore` 补了 `EnsureQueryable("索引体检")`，
  索引停在"未打开"时体检自己补开，不再挂死。
* **自检往 `%TEMP%` 漏索引目录**：`PublishForTest` 每建一个夹具索引就开一个
  `%TEMP%\inputplus-qbar-idx-<guid>`，**从不删除** —— 清出 **2,484 个 / 309 MB**。
  现在记名单 + 收尾统一删（先 `Close` 再递归删），判据只认"最后一段目录名以前缀开头且前缀后还有内容"，
  且只删本进程记过账的路径（不去 `%TEMP%` 按前缀扫 —— 会删掉另一个正在跑的自检进程的目录）。

### 自检

* `--only=LogThrottle`：**93 通过 / 0 失败**（24 → 51 → 58 → 65 → 78 → 86 → 93）。
  本轮新增的钉子：`RoundIncomplete` 七例、`IsFixtureDir` 六例、`BackoffDelayMs` / `IsWriterKilledError` /
  `ReplayBudgetExceeded` / `ReplayTailStart` / `HealLogDue` / `ShouldTryReopen` / `ShouldHealOnAddFailure`、
  `ReplayShortfall` 七例、`ReplaySkipAdds` 六例 + 一条验收线 `20 + (400 − ReplaySkipAdds(400,199,20)) == 420`、
  `ReplayLandedShort` 六例、`ReplayBooked` 十二例、`ExpectedGrow` 三例。
* `--only=QbarIndex`：**171 / 0**（19 轮里 17 轮干净，2 轮挂在夹具 store 的 `PermissionDenied`）
* 全量：三次 8,732/30、8,763/1、8,762/2 —— **没有一次 0 失败**，但失败项全是夹具 store 的
  `.idx/.pos/.term/.fast` `PermissionDenied`（杀软实时扫描），且**未改动的 `dist/1.9.1` 跑同组也偶发**
  （3 轮 1 挂 vs 新二进制 8 轮 2 挂，同量级）。按环境债归档，不改索引逻辑。

### 仍然没解决（别当成已修）

1. **触发链还在**：`PermissionDenied` → `An index writer was killed` 仍然会发生，`ipidx` 一行没动。
   本轮修的是"它一死整轮就废"，让失败降级成"慢几百毫秒 + 账目如实"。
2. **3–8 秒中长故障窗口没有实测**（只测了 58 ms / 191 ms / 712 ms / 2 s / 6 s / 9 s 全程）。
3. **`EnsureQueryable` 不共享那 3 秒暂停**，只吃 1 秒节流；大盘拒写 + 并发查询时查询侧仍可能每秒 1 次 `OpenEx`。
4. **自愈轮比干净基线少 1 条**（413,849 vs 413,850，丢条 0），方向是"漏"不是"重"。
5. 失败轮 `state.json` 的 `StartedAt == FinishedAt` 只剩"复用已就绪索引"那条路还在。
6. **成功分支的"落盘不足"文案与那五个数（提交/接收/删除/期望净增/实测净增）目前打不出来**：
   分母统一之后，落盘不足会先 `break` 到失败分支，所以成功路径的 `landedShort` 恒 0。
   代码留着是**防御性**的（防止将来有人把"验证"与"记账"再拆成两个分母），但别指望它在日志里出现；
   真正的缺口在失败分支的「索引写入器换了 N 次都没救回来」那行，口径是 `atRisk − landed`。
   下一轮若要让仪器活，把它搬到失败分支。

详见 `docs/OPTIMIZATION-REVIEW-2026-12-11.md` 第九章。

---

## v1.9.1 — 别名在 Qbar 里用全角/输入法不展开（第五轮，根因在宿主进程）；控制通道从未启动

用户报的是老问题：Qbar 弹窗里用**全角触发符**、或者**配合输入法**打触发词，别名不展开。
前四轮（v1.7.88 / v1.7.99 / v1.7.100 / 1.9.0 基线）都在修主进程这一侧的判据，
这一轮用 1.9.0 真实二进制在沙箱里复现，日志把方向直接翻了过来。

### 根因一：闸门是进程内的，而钩子在另一个进程

`AppHost.StartHookHost` 里 `bool wantRelay = elevated` —— **非管理员**运行时钩子装在
`--hookhost` 宿主进程里，`HotkeyEngine.ObserveSnippet` 也在宿主里跑。而 Qbar 的
「片段展开归我」闸门 `SnippetScope` 是**进程内静态量**，宿主看不见。于是两条路同时活着：

```
13:31:55.820 [片段] 预装吞空格：缓冲区命中 ;zzqd，下一颗空格在原生层吞掉
13:31:56.239 [注入#1] backspace↓ ×5
13:31:56.555 [Qbar文本] 文本=[SANDBOX-OK] 待分隔符=1 … 命中=否
```

宿主把搜索框里的字删了、正文也注入了，Qbar 的就地替换**每次扑空**；再打一轮就是
`SANDBOX-OKSANDBOX-OK`（正文贴两遍）。

修法：主程序控制管道上新增 `SNIPSCOPE 1/0`，宿主收到后对自己的闸门做同样的进出，
并**同时**调 `YieldSnippetToPopup()` 撤掉已预装进 iphook 原生表的那颗空格
（只设闸门挡不住它，那颗空格会被原生层吃掉、连 TextBox 都收不到）。

配套两条兜底，因为 `SNIPSCOPE 0` 是**状态**不是心跳，丢一次就会"关掉 Qbar 之后
哪儿都不展开别名"，而用户只能重启：

* `HookHost.OrphanScopeExpired`：闸门开着、前台连续 3 秒不是本程序 ⇒ 自动收回；
* 宿主 READY 时若 Qbar 已接管则补投一条（`--qbar` 启动可能赶在宿主就绪之前）。

### 根因二：宿主的控制通道线程 `new` 出来就没 `Start()`

```csharp
_ = new Thread(() => { … CAPTURE / ENABLED / SUSPEND / SWALLOW / REHOOK … })
    { IsBackground = true, Name = "HookHost.Ctl" };   // ← 少了 .Start()
```

也就是说钩子模式下这些命令**一次都没生效过**，而且不报错、不写日志：

| 命令 | 本意 | 实际（1.9.0 及之前） |
|---|---|---|
| `CAPTURE 1/0` | 录键期间宿主停止吞键 | 录 Caps/Tab 仍被吞，录不到 |
| `ENABLED 0` | 托盘"暂停" | 暂停后宿主照常吞键、照常触发 |
| `SUSPEND` | 录制中挂起引擎 | 无效 |
| `SWALLOW 0/1` | 钩子失效时先放行按键 | 无效 |
| `REHOOK` | 宿主重装被摘掉的钩子 | 无效（日志说"让宿主重装"，宿主没动） |

现场证据：主进程发出 `SNIPSCOPE 1` 之后，管道服务端连"已连上"都没有 —— 客户端没人 `Connect`。

### 根因三：`OnCompositionEnd` 不是"输入法提交"

WPF 对**普通键盘输入**也派发 `PreviewTextInputStart/Update/TextInput`，只是
`CompositionText` 为空。而 T6 那轮把 `OnCompositionEnd` 当成"用户提交了组字"，无条件刷新
600ms 提交窗口并当场展开 —— "提交"于是退化成"刚敲了一个字"：

```
13:49:09.025 文本=[;]     待分隔符=1     ← 第一个字就"有分隔符"
13:49:09.245 文本=[;zzqd] 待分隔符=1 命中=;zzqd  ← 还没按空格就展开
13:49:09.602 [Qbar按键] 空格 … 文本=[SANDBOX-OK]  ← 用户按的空格多出来
```

三条用户能直接感知的后果：**没按空格就展开**（违背 `ExpandOnSpace`）、展开后**多一个空格**、
想接着打 `;zzqdx` 时触发词已经被换掉。

修法：纯函数 `QbarWindow.IsRealImeCommit(hadComposition, committedLength)` ——
只有"之前真有组字内容"或"这次送出 ≥2 个字"才算输入法提交；普通打字走回"按空格才展开"的正路
（空格键本身会把这一颗吞掉，屏幕上不会多出来）。

### 验证

* `--selftest --only=QbarSnippet`：**100 项全过**（原 96 项 + 新增 16 条宿主闸门钉子 +
  4 条 `IsRealImeCommit` 钉子）；
* 沙箱端到端（新二进制，三轮 + 收起面板）：

```
宿主让开(SNIPSCOPE 1): True        宿主收回(SNIPSCOPE 0): True
宿主抢跑(预装吞空格): False  ← 修复前 True
宿主回删(backspace↓): False  ← 修复前 True
Qbar 就地展开次数: 3（三轮各一次，没有贴两遍）
```

* 详细根因、日志与未覆盖项见 `docs/fix-qbar-snippet-host-scope-2026-12-11.md`。

> 仍待人工验收：真实中文输入法**组字提交**那条路（沙箱送不了 TSF 组字）；
> 以及 `CAPTURE` / `ENABLED` / `REHOOK` 首次真正通到宿主之后的行为
> （录 Caps 能不能录到、托盘暂停是否真的停）。

### 顺带修掉：索引写入失败会把自己记成"一切正常"，还把日志刷爆

这一轮排查时用 `--export-log` 把沙箱的加密日志解成明文，数出来的结果比 bug 本身更难看：

```
总行数 6578
 6458  写入索引失败：写入文档失败：An error occurred in a thread:
       'An index writer was killed.. A worker thread encountered an error (io::Error …) or panicked.'
```

**98.2% 的日志是同一句话。** `app.log` 1.96 MB，贴着 `CoreLog.MaxBytes = 2MB` 的轮转线，
而轮转是 `File.Delete` —— 它会在用户报"搜索坏了"、最需要那份日志的时候，**把真正的历史日志删掉**。

三个问题叠在一起：

1. `QbarIndex.FlushBatch` 写失败时是**裸 `Warn`**（失败可预期、但每批都会重来），
   而 `CoreLog` 当时只有 `Swallow(Exception)` 带 60 秒节流，字符串告警没有出口；
2. 失败后不清 `_ready`，`--index-status` 继续报"N 个文件、建于 …"——**状态页说谎**；
3. 更糟的是收尾那一处照样写 `Done=true` 的 state.json。writer 死了那次扫描一条都没落进索引，
   这个完成标记却告诉下一次启动"这棵子树建完了、别扫了"，**索引永久空着**，
   用户唯一的自救是手动点「重建索引」。

修法三处，判据都收在纯函数里：

```csharp
// ① 节流出口（CoreLog），与 Swallow 同语义：同一场景 60 秒一条
CoreLog.WarnOnce("索引写入失败", _problem);

// ② 判死：连续失败 3 批，或 writer 已被显式关闭（CurrentDir 变空）
internal static bool WriterDeadOnFailure(int consecutiveFailures, bool writerClosed)
    => writerClosed || consecutiveFailures >= WriteFailureStreakForDead;

// ③ 收尾：这一轮没建成就绝不写 Done=true，也不写目录快照（快照留着同样会让下次跳过补扫）
internal static bool RoundIncomplete(bool lastFlushOk, int consecutiveFailures, bool writerClosed)
    => !lastFlushOk || WriterDeadOnFailure(consecutiveFailures, writerClosed);
```

> **这段我第一版写错了，得记下来**：最初的判据是"`TantivyApi.CurrentDir` 变空 = writer 死了"。
> 查 `TantivyApi.AddDocsBinary`（`TantivyApi.cs:296-300`）才发现 —— 它失败时**只 `return -1`，
> 不调 `Close()`**，而 `CurrentDir` 只在 `OpenEx` / `Close()` 里清空。所以 Rust 侧 writer
> 被杀之后 `CurrentDir` 一直是满的，那条判死**在真实现场永远不触发**，整条修复等于只做了日志节流。
> 现在主判据是"连续失败批数"，`CurrentDir` 只留作"确定死了"的快路径。

正文索引 `ContentIndex` 有同一处毛病（写失败后仍 `WriteState(done:true)` + `_ready=1`），一起修了：
新增本轮的 `writeFailed` 判据，失败时状态写「失败」、`ready` 保持 0。

节流同时铺到另外四个会重复告警的点：输入法静默期拦注入、建议热键被占用、
加密日志多进程并发写、索引提交/删除/重扫失败。

**故意没做**：写入失败后提前终止本轮扫描。那要把"取消"信号穿过 worker 的
`IsRoundStale` / `RecordScanRootResult` 那一套记账，风险远大于收益 ——
日志已经压到 1 条/分钟，状态页也不再撒谎，剩下那点空转是有限且可见的。

验收：

```
--selftest --only=LogThrottle:  22 条钉子全过（WarnOnceDue 五边界 + WarnOnce 只写一条
                                + 判死规则五例 + 收尾判定四例）
--selftest（全量）:             8729 通过 / 0 失败 / 1 按设计跳过
```

> 审查全文（含 P0–P2 分级与"已核实不是问题"那张表）见 `docs/OPTIMIZATION-REVIEW-2026-12-11.md`。

### 真机故障注入：同一台机器上又查出两处（比上面那条更值得修）

前面三处都靠读代码推断。2026-12-11 以管理员权限在**隔离数据目录**（`INPUTPLUS_DATA` 指到
`%TEMP%`）里跑了真实的端到端注入，不再碰用户现成的索引。基线先立住：

```
--index-status（隔离目录，首次全量建）
  66 秒 · 307,189 条 · 170,506 文件 / 136,683 目录 · 106.0 MB · 段数 116
  枚举 3019 ms · 写索引 6836 ms · watcher 6 个根全部实时 · 查询 p50 6.3 ms / p95 21.6 ms
  日志：1 条记录
```

然后在**写入阶段**注入（`icacls <索引目录> /deny <用户>:(OI)(CI)(WD,AD)`，等价于"杀软把目录捏住"
或"盘变只读"），查出两件事：

#### ① 收尾把 `Flush(force: true)` 的返回值**丢掉了**

```csharp
Flush(force: true);          // ← 返回值没人接
… 后面照样写 Done = true 的 state.json
```

`CommitLocked` 失败时会把这一批的条数**原样加回 pending**（不丢数据，但也没落盘）。
所以"停在最后一万条上"的现场 —— 进程被更新程序杀掉、杀软正好捏住 `.store` 那一秒 ——
索引缺一截，`Done=true` 却照写。下一次启动读到它就再也不补扫，**和 writer 中途死掉是同一个结局，
只是从另一扇门进去**。这条路不需要任何罕见竞态，一次瞬时占用就够。

修法就是别丢返回值，并把它并入收尾判据（`RoundIncomplete`）。

同一处野路子还有第二份：`MarkDirtyAndRescan` 里 `Flush(force: true)` 之后**无条件**
`Volatile.Write(ref _ready, 1)` + "索引已就绪"。那条改的是"不动 ready、但别再说就绪" ——
增量重扫失败时索引里的旧内容仍然可搜，把 `ready` 打掉会把"落后一点"升级成"完全搜不到"。

#### ② `--index-status` 在这个现场会**永久挂住**

注入之后那个进程跑了 **8 分半**：CPU 恒定 54.03 秒不再增长、13 个线程、`clp-index-status.txt`
从没更新、退出码永远不出现。删掉 ACL 也不再恢复。

链条是：索引目录在**打开之后**被拒写 → 原生 `commit` 卡在 Rust 侧的文件操作上不返回 →
`EnsureIndex` 那 300 秒上限到点后主线程去调 native `Stats()` → 跟着卡死 → 写报告那一行永远到不了。

**一个用来排障的命令卡死，比报错更糟：用户手上唯一的证据没了。** 所以给 `--index-status`
加了一道 360 秒硬时钟（`IndexStatusBudgetMs`）：正文跑在后台线程，到点就把**托管侧一定读得到**的
那部分交出去 —— 状态 / 问题 / 是否在建 / 条数 / watcher / 快照，外加一句"原生调用没返回，
最常见原因是目录被拒写或被隔离" —— 并以退出码 2 结束。

#### ③ `_writerDead` 立起来了，**却没有任何人读它**（上一轮我自己留的洞）

上面①的修法是"把 writer 死亡这件事记下来，收尾就不许写 Done=true"。当时立了一个
`_writerDead` 标志，注释里写着"收尾处据此拒绝写 Done=true"。**收尾那一处并没有读它** ——
它读的是 `TantivyApi.CurrentDir.Length == 0`（另一个信号）。

真机日志把这个现场留得很完整（`ip-fault-run2`，隔离目录 + 目录拒写）：

```
15:29:56 [WARN] 写入索引失败：写入文档失败：… An index writer was killed.
15:30:35 [WARN] 提交索引失败：commit 失败：PermissionDenied … "拒绝访问。"
15:30:47       收尾：Flush(force:true) 成功 → 连续失败计数被清零 → 判定"建完了"
```

那一轮的 `state.json` 是 `Done: true`、`Completed: ["C:\\","D:\\"]`，而盘上只有
**127,873 条**（应有 307,200 条）。收尾看到的是"最后一批成功、通道现在活着"，
这一轮实际丢了 58% 的文档。

根因是判据用了一个**连续**计数（成功一批就清零）去回答一个**单调**问题
（"这一轮有没有丢过东西"）。修法是把两个单调量补进来：

```csharp
internal static bool RoundIncomplete(bool lastFlushOk, int consecutiveFailures, bool writerClosed,
                                     bool writerDead, long droppedDocs)
    => !lastFlushOk || writerDead || droppedDocs > 0
       || WriterDeadOnFailure(consecutiveFailures, writerClosed);
```

配套三处，缺一处这条修复就还是"只给测试看"：

| 配套 | 为什么缺不得 |
|---|---|
| `_droppedDocs` 单调计数（整批拒收 + 短收都记） | `_writeFailStreak` 会被任意一次成功清零，丢掉的条数不会 |
| `_writeFault` 整轮留痕 | `_problem` 在 commit 成功时会被清空，那时状态行会只剩一句"索引建立失败：" |
| 停扫宽限 `WriterDeadGraceMs = 10s` | 判死即停会把"能搜到十二万条"换成"一条都没有"；真实现场是**时好时坏**（同一轮 280 批被拒、仍有 129,853 条落盘） |

还有一处可用性倒退，我自己改出来又改回去了：判死时清 `_ready` 的本意是"别让状态页谎报
一切正常"，但那会让"缺一截"直接掉到"什么都搜不到"。现在收尾按真实条数
`RefreshCounters(commit: false)` 把 `ready` 恢复回来 —— 状态行已经说了"建立失败 + 丢条 N"，
谎报问题解决了，不该再拿可用性去换。

#### ④ 同条件 A/B：旧版会说"已就绪"，新版说实话

同一分钟、同一台机器、同样的隔离目录，只换二进制：

| | 1.9.0（旧） | 本轮修复后 |
|---|---|---|
| 状态行 | `索引已就绪：82,850 个文件、47,003 个目录` | `索引建立中断：… An index writer was killed` |
| 文档 | 129,853（应有 ~307,000） | 75,620，并单列`写入异常: 本轮丢条 67,287 条` |
| 完成标记 | `Done: true`、`Completed: ["C:\\","D:\\"]` | **未写**（下次启动重扫） |
| 退出码 | 0 | 1 |
| 日志 | `writer was killed` **280 次**（WarnOnce 节流后仍这么多） | 同样原因，只是不再埋着 |

注意左边那一行：**旧版跑到 42% 就收工，还告诉调用方"已就绪"**。这正是要修的东西 ——
不是"重建慢"，是"残缺的索引被登记成了完整的"。

#### ⑤ 顺带修掉一处混算的配额（会让枚举静默截断）

```csharp
if (Interlocked.Read(ref _dirs) + dirs >= MaxDirs) continue;    // 旧
if (Interlocked.Increment(ref _roundDirs) > MaxDirs) { … }      // 新
```

`_dirs` 是"**索引里现在有多少个目录**"（`RefreshCounters` 每次 commit 后从原生 `Stats()` 刷回来），
`dirs` 是"**这一根扫到了多少个目录**"。两个口径不同的量相加去比 `MaxDirs`，两种读法都错：

· 扫描中 `_dirs` 一路涨 → 判据实际等于"2 × 已扫目录数"，上限在扫到十万个目录时就被用光；
· 整根重扫 / 增量重扫时 `_dirs` 是上一轮的存量 → 配额凭空少掉十几万。

两种都会让枚举**静默**停在一个随机目录上，后面的整棵子树连文件带目录一起消失。
现场证据：同一条命令跑两轮，一轮的快照里有 146,381 个目录、另一轮只有 119,841 个，
且后者是前者的**真子集** —— 少的 26,540 个非空目录不是"新建的"，是被跳过的。

配额本身（防跑飞）是对的，现在只看本轮计数，并且撞上限时
`--index-status` 会明说"索引已达上限、索引不全"，不再假装完整。

#### ⑥ 没有解决的：writer 为什么会被 kill

到这一步必须说清楚**边界**：上面修的是"后果"，不是"原因"。writer 被 kill 的触发条件
在这台机器上仍然存在，而且不是测试环境特有 —— 用户正在运行的实例
（`D:\software\myself\InputPlus Data`，v1.9.0）当天日志里就有：

```
13:21:18 [WARN] 提交索引失败：commit 失败：PermissionDenied … "拒绝访问。"
13:56:24 [WARN] 增量写入失败：… An index writer was killed.
```

`PermissionDenied` + `An index writer was killed` 是同一个链子的两端：段文件在被写入的
那一瞬间被别的进程捏住（实时扫描 / 同步盘 / 备份工具），Rust 侧 writer 线程随之死亡。
下一步该做的是"写索引时对段文件加占用退避重试"，那是**另一个改动**，本轮不夹带。

#### ⑦ 自检每跑一次，往 `%TEMP%` 里漏一个索引目录

收尾清理测试残留时发现的，顺手量了一下：`%TEMP%\inputplus-qbar-idx-*` 有 **2,484 个、309 MB**。

`PublishForTest` 每次都给夹具索引开一个**新**目录，而且必须新 —— 复用同一个名字会和上一轮
没放干净的句柄打架（火绒会瞬时捏住段文件，`OpenEx` 直接 `PermissionDenied`）。
但开完从来没人删：

```csharp
string dir = Path.Combine(Path.GetTempPath(), "inputplus-qbar-idx-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(dir);      // ← 这就是全部的"生命周期管理"
```

一个自检进程跑一轮会开好几个；CI 每跑一次留一批。单个目录 ~124 KB（`meta.json` +
`.store/.idx/.term/.pos/.fieldnorm/.fast` 各一份），看着不多，两年下来就是几百 MB 的垃圾
落在用户机器的临时目录里 —— 而且**没人知道它们是谁的**，因为目录名里没有程序名以外的线索。

修法：建的时候记进 `_fixtureDirs`，`SelfTest.Run` 写报告前统一删（先 `TantivyApi.Close`，
Windows 上段文件被 writer 持有，直接删会留下半个目录 —— 那比不删更糟，下次 `OpenEx` 读到残缺索引）。

判据抽成纯函数 `IsFixtureDir` 并钉了 6 条断言，因为这个动作**会删目录树**：
判据错一次的后果不是"少删一个"，而是"删掉别人的目录"。所以：
只认**最后一段目录名**的前缀、前缀后面必须还有内容（只有前缀的那个不是我们建的）、
不碰 `ip-selftest-*` 这类别的程序的临时目录、空串/null 一律不认。

实测（本轮）：

```
跑前 %TEMP%\inputplus-qbar-idx-* : 2,484
--only=QbarIndex 连跑三轮        : 每轮 [观测] 已清理本轮夹具索引临时目录 2 个
跑后                             : 2,484        （净值 0，不再增长）
```

### 再修一处：闸门命令是**状态**，却放在一条**会丢**的队列里

顺着上一节查"还有没有同类问题"时发现的，属于上一轮修复留下的洞：

```
private bool SendHookHostCommand(string command)
{
    if (_hookHostCommands.Count >= HookHostCommandLimit) return false;   // 上限 32，满了直接拒收
    _hookHostCommands.Enqueue(command);
    return true;
}
```

`SNIPSCOPE 1/0` 和 `CAPTURE` / `SWALLOW` / `REHOOK` 共用这条队列。这几种命令的语义根本不同：

| | 丢了会怎样 |
|---|---|
| `CAPTURE` / `SWALLOW`（事件） | 少一次动作，下一次还会发 |
| `SNIPSCOPE 1`（状态） | 宿主以为闸门没开 → **两条路同时展开，正文贴两遍**（就是用户报的那个 bug） |
| `SNIPSCOPE 0`（状态） | 宿主的闸门**永远开着** → **关掉面板之后哪儿都不再展开别名**，只能重启 |

而且当时唯一的兜底 `OrphanScopeExpired` 判的是"前台不是本程序"——
用户收起面板后回到自己的设置窗口时这条判据不成立，兜底不会触发。

修法：状态走单独的"最新值"槽（最后写入者赢，与事件语义正好相反），
推不出去就留在槽里，由 3 秒一次的钩子流量巡检和管道重连后各重发一次：

```csharp
internal static bool TryFlushScopeState(ref int pending, Func<string, bool> send)
{
    int value = Volatile.Read(ref pending);
    if (value < 0) return true;                     // 没有待发
    if (!send(SnippetScopeCommand(value == 1))) return false;   // 推失败 → 值原样留着
    Interlocked.CompareExchange(ref pending, -1, value);        // 只清"我推出去的那个值"
    return true;
}
```

`CompareExchange` 那一句不是多余的：用户快速开合面板时，推的过程中状态可能已经翻了，
新值必须留着，不能被当成"已发送"。

验收：`--selftest --only=QbarSnippet` **103 项全过**（原 100 + 3 条新钉子：
没有待发 → 不发 / 推成功 → 清槽 / **推失败 → 槽里的值原样留着**）；
全量 **8717 通过 / 0 失败 / 1 按设计跳过**。

> 索引那组用例偶发 `PermissionDenied` 是老现象（`docs/SELFTEST-NOTES.md` 第 1、2 条）。
> 这次按第 4 条的姿势比过基线：**未改动的 1.9.0 发布二进制三次里也失败过一次**，
> 改动后的二进制同组用例三次全绿 —— 是环境，不是改动。判据已补进那份文档。

## v1.9.0 — 撤掉划词横条与 Quick Achieve 内核；侧栏按使用频率重排

这一版是一次**回退**，起因也要说清楚：v1.8 整条线把 Quick Achieve 的能力搬进来，
方式是"同一件事在同一个程序里实现两遍" —— 内核只复用了 15%（12 个导出 / 234 个命令），
前端复用 0%（70 个功能点里 45 个是 WPF 重写），横条、网格页、Qbar 三处各有一套状态。
结果是每一版都要在两边同步同一件事，用户看到的是"两边都像、两边都不像"。

所以 **v1.8.0 – v1.8.16 的 24 个提交整条撤出主干**，回到 v1.7.128 的行为基线：

- 消失的功能：划词横条、横条网格页、"更多引擎"面板、`src/ipqa` 内核
  （16 家云端识别 / 11 家翻译 / 10 家识图 / 二维码 / 抠图 / webp 图标解码）。
- 保留的功能：v1.7.128 的全部 —— 按键映射、触发键与层、鼠标手势、平滑滚动、
  按住拖拽、别名替换、剪贴板、宏、Qbar 面板、同步与备份。
- 代码不再被打包：`ipqa.dll` 不在发布清单里，单文件从 24.4 MB 回到 19.65 MB。

> 回退不是"删掉就完了"：`ipqa` 是 Debug 可选、**Release 硬拦**的依赖，所以这一次
> 是把「依赖」和「使用者」一起摘干净，而不是留一个"用不上但还在打包"的空壳。

### 侧栏顺序：按实际使用频率重排

新的顺序（从上到下）：

`快速上手 · 按键映射 · 触发键与层 · Qbar 面板 · 鼠标手势 · 平滑滚动 · 按住拖拽 ·`
`别名替换 · 剪贴板 · 宏 · 同步与备份 · 设置 · 测试 · 快捷键速查 · 关于`

顺序不是审美问题：`触发键与层`、`Qbar 面板` 是每天开合十几次的页，
以前被压在第三、四位之后；`宏`、`同步与备份` 一个月开两次，排到后半段。

### 顺带修掉一个"迟早会再犯"的坑：侧栏下标有两个来源

以前页面名到侧栏下标的映射抄了两份：`MainWindow.xaml` 里 15 个 `ListBoxItem` 的顺序，
和 `MainWindow.xaml.cs` 里那张 `NavOrderForTest` 数组。v4.5.10 就吃过一次亏 ——
只改 XAML 没改数组，点「宏」高亮跑到「触发键与层」、点「关于」拿到越界下标。

这次重排本来要把两份都改一遍，改成**只认 XAML 的实际顺序**：

```csharp
// NavIndexOf：按 Tag 在 NavList 里现找，数组只作"控件还没建出来"时的兜底
for (int i = 0; i < NavList.Items.Count; i++)
    if (NavList.Items[i] is ListBoxItem it && (it.Tag as string) == page) return i;
```

判据是"加一页只需改 XAML 一处"，而不是"记得同时改两处"。

### 验收

```
Build:      0 error / 108 warning
--selftest: 8681 通过 / 0 失败（exit 0）
发布产物:   dist/1.9.0/InputPlus.exe = 19,653,671 B，单文件、框架依赖
```

> 回退后自检基线从 8680 变成 8681 是同步复跑时的环境分支（`读取选区`：前台有没有选区），
> 不是新增断言。

## v1.7.128 — 补上「能静默复活」的缺口：命中判据拆成纯函数 + 7 条钉子（三层）

这一版只有一件事，起因是一次**必须承认的过失**。

v1.7.127 发布后，QA 把 `AppRules.Describe` 的 `&& value.Pid == pid` 注入成 `&& true`（等价于
「退回只看类名」）——**`--only=TestHoldDrag` 243 条全绿，一条都没红**。也就是说：那个 bug
能静默复活，我们没有任何东西会报警。

根因不是 QA 没验，是**钉子设计错了**。v1.7.127 那条钉子判的是「改标题前后 `ProcessNameQueries`
不涨」，而标题本来就不在指纹里 ⇒ 它钉的是「标题不进指纹」，钉不到「pid 进指纹」。
**钉子有牙，但牙长在别的方向上。**

### 一、为什么必须三层，一层不够

| 层 | 内容 | 钉住什么 | 不加会怎样 |
|---|---|---|---|
| ① 纯函数 | `AppRules.CacheHit(cachedClass, cachedPid, nowClass, nowPid)` + 4 格真值表 | 判据本体 | 删掉 `cachedPid == nowPid` 无人报警 |
| ② 调用点 | `SeedCacheForTest` 塞假记录 + 3 条断言（假记录必须被采用 / pid 差 1 必须不认 / 真值必须写回） | `Describe` 到底有没有走 `CacheHit` | `Describe` 退回无条件命中，① 照样全绿 |

②的现场证据：把 `Describe` 里的 `&& CacheHit(...)` 整段去掉，**4 格真值表 84–87 全 PASS**，
只有调用点那 2 条红。**只上①，这个退化抓不到。**

### 二、判据为什么是「pid + 类名」而不是签名形式

`CacheHit` 只做相等比较，而相等是对称的 —— 扁平签名 `(cachedClass, cachedPid, nowClass, nowPid)`
里两个 `uint` 写反了，**判据结果与产品行为完全一样**。所以「改用元组签名防参数写反」这个理由
不成立（我提出过，当场撤回）。这类非对称笔误（同一个参数传两次）由调用点第 2 条兜住：
`pid+1` 那条会把「pid 没参与比较」直接照出来。

### 三、验收数据

```
[子集 TestHoldDrag]      250 / 0   exit=0   261 行   （v1.7.127 是 243，代码 +7）
[子集 TestAuditFindings] 267 / 0   exit=0   278 行
[全量 / 发布形态 1.7.128] 8681 / 0  exit=0  8936 行  [FAIL]=0 [SKIP]=0 [FATAL]=0
```

全量口径：**本机 `8681` 是环境数**（`亮度通道：DDC/CI（外接屏）` 那 2 条在 `7303/7304`，
换机器可能翻成 1 条）。**验收线只写「代码 +7」**，这与 v1.7.127 的 D25-01 一致。

**形态要说清**：同一个 `8681/0` 在**四份二进制**上各跑过一次，不是一份跑出来的结论：

```
[Debug 树 / 终树 f55ccc5]  8681 / 0  exit=0  8936 行  exe 0CA14B3B / 215,040 B   （补跑，76 s）
[发布形态 / 本机 publish]   8681 / 0  exit=0  8936 行  exe 5430B8C1 / 19,653,671 B
[发布形态 / CI 资产]        8681 / 0  exit=0  8936 行  exe 1CD97819 / 19,650,190 B （79.9 s）
[部署位]                    = CI 资产，sha256 逐字相同
```

四份里 7 条钉子都在 `2842–2848` 全 PASS。`亮度通道` 这次落在 `7303` 一条（另一种形态出现过
`7303/7304` 两条，总数不变 —— 就是 D25-01 说的"平移"），所以**验收线仍然只写"代码 +7"**。

Debug 树那条是**补跑**的：`29312` 那份 `8681/0` 对应不带复位行的 `b55a4276`，不是终树，
不能拿来当终树的证据。补跑用的是增量 `dotnet build`（跑道已确认为空，不必 `-t:Rebuild`），
产物 `0CA14B3B`、`FileVersion 1.7.128`。

### 四、故障注入：两个独立的人得到同一组红集

| 注入 | 改动 | 结果 | 该红的 |
|---|---|---|---|
| A | `CacheHit` 里 `cachedPid == nowPid` → `true` | `247 / 3` | 第 2 格（类名同/pid 不同）、`pid 差 1 必重查`、`写回真值` |
| B | `Describe` 去掉 `&& CacheHit(...)` | `248 / 2` | 后两条，**四格全绿** |

```
[FAIL] 窗口描述：命中判据 类名同/pid 不同 → 必不命中（pid 进了指纹）
    → 应当不命中：退回只看类名就会红在这里
[FAIL] 窗口描述：pid 差 1 必重查（Describe 不许认那条假记录）
    → pidOff=fake-proc-for-selftest.exe 真pid=<本次 pid>
[FAIL] 窗口描述：pid 失配那次重查把真值写回缓存（假记录不会赖着不走）
    → recovered=fake-proc-for-selftest.exe 现查=InputPlus.exe
```

工程侧与 QA 侧**各自独立跑出 A=3 / B=2，且 `[FAIL]` 原文逐字一致**。两边除这几条外零连带红。

> 第 3 条（`写回真值`）是 `pid 差 1 必重查` 的**结构性下游**：写回只发生在后者那次 `Describe` 里。
> 所以 A 红 3 条不是「连带红一片」，但**不红就说明假记录会赖着不走**，是两个不同的缺陷。

### 五、`SeedCacheForTest` 这个口子

给产品类加了一个 `internal` 测试入口（往 `Cache` 里塞一条记录）。为什么开这个口子：

要验证「pid 差异必重查」，必须让缓存里的 pid 与现查 pid 不等；而唯一的活 hwnd 的 pid 是固定的。
替代方案是自检反射写 `Cache`，但**字段一改名整个用例会抛异常**（报告变成「没跑完」而不是「一条红」），
比缺口更糟。**口子只此一个，不扩散**；`ProcessNameQueries` 那个计数器早就是同一性质的先例。

### 六、更正 v1.7.127 条目里的三处

1. **「断言名去重 249 → 250」是我抄错的数。** QA 用七种口径（完整去重 / 剥括号 / 数字归一 /
   重复名种数 / 只出现一次 / 章节数 / 源码调用点）都算不出 249→250。实际可核的是子集：
   `--only=TestHoldDrag` 242→243、`--only=TestAuditFindings` 264→267。**以后只报「代码 +N」。**
2. **「pid 已被断言护着」在 v1.7.127 时不成立**，现在成立（三层）。原文保留，此处更正。
3. **`8677 钉死`这个说法不成立**（工程师提过，已当场纠正）：纯常量断言只让**这 7 条**环境无关，
   全量总数仍随 `亮度通道` 分支在 1 条 ↔ 2 条之间平移。

### 七、复位行为什么只算「无害」不算「已验证」

第 7 条钉子之后有一行非断言复位（把现查真值塞回缓存），防的是「注入时假记录驱逐不掉、
后面每个调 `Describe` 的用例连带红」。但**实测两次注入都没有外溢**（A=3、B=2 正好是预期红集），
所以它的作用是**预防性的**：今天证到「无害」，没证到「能限爆」。等 `Describe` 调用点变多之后
再回来看它。

### 八、发版形态对账：Release 资产与部署位是同一份

CI 构建的资产和本机 `dotnet publish` 出来的**不是同一个二进制**：CI `19,650,190 B` /
`1CD97819…`，本机 `19,653,671 B` / `5430B8C1…`，差 3,481 B。这与 v1.7.127 那次
「同尺寸不同哈希」不同 —— 这次连尺寸都不一样，属构建环境差异（runner 的 SDK / 源码路径
被嵌进单文件壳）。`SHA256SUMS.txt` 与下载后实算逐字一致 ⇒ 资产是完好的，不是传坏了。

处置：**先对 CI 资产补跑一次全量（`8681/0`），再把部署位换成它**，于是「本机在跑的」
「Release 可下载的」「我亲手跑过全量的」合成同一份。旧的本机产物留备份
`InputPlus.exe.bak-20261210-1000-1.7.128-local`。

规矩（已入 `BUILD.md`）：**部署位优先选「与 Release 资产同一份」**，前提是它先在本地跑过全量；
两份都验过时，取身份一致的那份，而不是「先验过的那份」—— 出问题时要能拿同一个二进制复现，
而不是拿一份"名字对得上"的产物。

## v1.7.127 — 无名字的键不再抢已录的组合（`vk0xFC` 真凶），`Describe` 改 pid 指纹消掉两条残留，两处 BOM 补回

这一版收的是 v1.7.126 之后剩下的三笔，全都来自**用户追问"没做的要做"**：

| 线 | 性质 | 一句话 |
|---|---|---|
| (A) 无名字的键抢走已录组合 | **产品修补** | Ctrl+Alt+Z 录完，屏幕上变成 `ctrl+alt+vk0xFC`；真凶不是右键，是系统送进来的无名字 vk |
| (B) `Describe` 拿标题当指纹 | **产品修补** | 两条"已知残留"其实能一次消掉：缓存里只存进程名，而进程名是 pid 的函数 → 改 pid 校验 |
| (C) 两处 BOM 丢了 | **工程债** | `InputPlus.csproj` 没 BOM（早前脚本写坏）、`install-to-myself.ps1` 因此在本机根本跑不起来 |

**验收线：代码 +4 条断言，一条没删。** 本机全量 `8674` 是**环境数**（外接屏 DDC/CI
这次可读，亮度通道那 1 条翻了分支），代码面是 `8669 + 4 = 8673` —— 以后全量报数一律写
"代码 +N"，不用绝对总数当验收线（这条写进了 `DECISIONS.md` D25）。

### 一、(A) `vk0xFC` 是哪来的：先把事实钉住，再改

用户报的形态是「右键事件也不会顶掉组合键 → `ctrl+alt+vk0xFC`」。照字面像是"右键顶掉了组合键"，
但一查就分岔了：

- `0xFC` 在**全源码 0 处出现**（`*.cs` / `*.rs` / `*.md` 全 grep 过）—— 不是我们造的。
- 它在本机历史日志里出现过 3 次，全在 `artifacts/qbar-snippet/` 的 `[片段DBG]` 行：
  `vk=0xFC mods=---- buf=[]`，`fg=notepad.exe` / `msedge.exe`。三次都紧跟在一次
  「片段展开 + 剪贴板粘贴」之后约 90ms（`control-fixed.txt:52-61`：`19:59:41.145` 粘贴完
  390 字，`19:59:41.237` 就是那条）。
- 鼠标键走 `0x01`–`0x06`（`KeyboardHook.TryMouseButton` 只产出这六个，
  `KeyboardDeviceTracker.ReadMouse` 也只映射到这六个），而录键窗 `HandleKey:517` 早就把它们丢掉了。
  所以「右键顶掉组合键」那条断言一直是绿的、也是对的 —— **顶掉它的是另一个东西**。

结论：`0xFC` 是系统送进来的**无名字键**（`0xE9`–`0xF5` 属 OEM 自定义区，厂商键 / 输入法 /
驱动都可能报）。它不是 bug，但**它不该抢走用户刚按的组合**。

### 二、(A) 处置：三条件闸，只在"抢"这件事上关门

`KeyCaptureWindow.HandleKey` 的 `if (down)` 里，取到 `known` 之后、定格之前：

```
known == null                       无名字（KeyName 白名单没有）
&& mods != KeyModifiers.None        有修饰键按着
&& CapturedCombo 非空               已经有定格
   → 记 [捕获] 日志 + 界面提示 + return true（吞掉，不漏给前台）
   → CapturedCombo / CapturedMods / ConfirmButton.IsEnabled 一律不动
```

三条缺一条就走原路，所以：

- **单按未知键照旧定格成 `vk0xXX`** —— 厂商键能绑这个能力没删（`:630-633` 那段解释原文保留）；
- **不顺手禁用「确定绑定」按钮** —— 那是另一个 bug，只有吞掉和提示两件事。

钉子三条（`SelfTest.Input.cs`，`TestAuditFindings`）：按住修饰键时无名字键不顶掉组合、
右键之后再收到无名字键仍不动、**松开修饰键后单独按仍能录成 `vk0xFC`**。第三条是**反向钉子**：
光钉"不许顶掉"很容易被"直接把兜底删了"糊弄成绿，这条钉的是"能力还在"。

**负对照（工程师与 QA 各自独立做了一遍，结果逐字一致）**：把闸改成 `if (false)` →
`exit=1`、`265 通过 / 2 失败`，失败详情正是
`期望 ctrl+alt+z，实际 ctrl+alt+vk0xFC` —— 现场复现了用户看到的那一幕。
第三条在负对照里**仍然 PASS**，证明它与前两条正交。

### 三、(B) `Describe`：标题当指纹换成 pid 校验，两条残留一起消掉

v1.7.126 修的是"句柄被回收后仍答旧类名"，指纹用的是 `(类名, 标题)`。
当时留下两条"已知残留"：①同 class + 同标题的两个窗口仍可能串味；②标题常变的窗口
每次 mousedown 多一次 `ProcessNameOf`（要 `OpenProcess`，贵）。

两条其实是同一个毛病：**把不该当钥匙的东西当了钥匙**。缓存里存的唯一东西是"进程名"，
而进程名是 pid 的函数，所以：

- 指纹改成 `(pid, 类名)`。**pid 相同 + 类名相同 ⇒ 缓存值必然仍对**；pid 不同 ⇒ 必重查，
  跨进程串味从机制上关门。
- 类名还要比：同进程内 A 窗口的句柄被同进程 B 窗口复用，pid 相同但类名不同。
- **标题彻底移出缓存**（`Describe` 里那句 `TitleOf` 删掉），于是标题怎么变都不重查 ——
  原来每次 mousedown 一次 `OpenProcess`，现在 0 次。
- 新增 `PidOf(hwnd)`（`GetWindowThreadProcessId`，句柄内查询）与 `ProcessNameOf(uint)`
  两层拆分：`Describe` 里 pid 已经取过，不查第二遍句柄。

**残余只剩"pid 被复用 + 同进程 + 同 class"**，概率远低于原来的"标题也相同"，代价也只是一次
`OpenProcess`。注释里写的是"没彻底消除"，不是满话 —— pid 复用是 OS 层的事。

钉子：`窗口描述：只改标题不触发重查进程名（pid 校验取代标题校验）`，判法是**计数式、不依赖计时**：
改标题 → 查询计数必须一次不涨 → 还原标题 → 仍不涨。负对照：把 `value.Pid == pid` 改成 `true`
（等于退回只看类名）→ 这条必红。

### 四、(C) 两处 BOM：一件是"下次必然再撞"的坑

- `src/InputPlus/InputPlus.csproj`：早前用脚本改版本号把 UTF-8 BOM 写丢了。补回，其余字节零改动
  （`tail -c +4 | md5sum` 与 HEAD 逐字节相同）。
- `tools/install-to-myself.ps1`：中文注释被 PowerShell 5.1 按 ANSI 读成乱码，**整个脚本解析不过**
  （`ParserError`），上一版是用手工三条命令绕过部署的 —— 绕过去就等于留了个下次必踩的坑。
  转成 UTF-8 with BOM 后，PowerShell 5.1 才按 UTF-8 读。

这一条的验证方式刻意选了"真跑"而不是"能解析"：`-InstallDir` 指到临时目录真执行，
它跑到了自己第 44 行并按设计拒绝（`InputPlus 还在跑，没能覆盖…`）——
**中文输出渲染正常、没一个字乱码**，说明编码、参数绑定、字符串输出整条链路都通了。
备份/覆盖那两行由本版的真实部署来证（发版第 6 步就是跑这个脚本）。

### 五、验收数据（收口指纹见下，两方各自跑）

```
代码指纹  AppRules.cs 0307f44b / KeyCaptureWindow 3947baeb / SelfTest.Input bf42730f
          SelfTest.HoldDrag 36ebf32f / Native.cs c53a06fe / csproj a95e7d8d / ps1 3b6f9f97
--only=TestHoldDrag      243/0  exit=0  15.1s   （242 + 1 条 pid 钉子）
--only=TestAuditFindings 267/0  exit=0   4.0s   （264 + 3 条 0xFC 钉子）
--only=TestGestures      375/0  exit=0   1.0s
全量                      8674/0 exit=0  77.4s  [FAIL]=0 [SKIP]=0
断言名去重                249 → 250
```

- **负对照 ×3**（独立副本）：`EnsureGrabOwned` 恒 `false` → `189 通过 / 1 失败 / 1 跳过`、
  `exit=1`（证明 v1.7.126 那条"Skip 之后必红"真的会响，不是死代码）；录键闸 `if (false)` →
  `265/2`；`value.Pid == pid` 改 `true` → pid 钉子必红。三份还原后都回绿（`-t:Rebuild`）。
- **强恢复在新指纹上重验**（不是拿旧证据）：四行 `[观测]` 成对出现，抢完把前台还给了真实的
  `Chrome_WidgetWin_1"…Microsoft Edge"`，`243/0`、16.0s；还原源码后复跑 `243/0`、
  `强恢复` 行 0 命中 —— 干净路径不会误触发。

### 六、已知残留 / 刻意不做

- `pid` 被复用 + 同进程 + 同 class 仍可能串味（代价一次 `OpenProcess`，认这个取舍）。
- `ProcessNameQueries` 计数器留在产品类里（`internal`，全仓只有自检读、不参与任何判断；
  改成反射挖缓存只会更脆）。`Interlocked.Increment(ref int)` 理论可回绕 2^31，钉子只比差值，无影响。
- `tools/install-to-myself.ps1` 没有 `-WhatIf` / 干跑开关 —— 建议以后补
  `[CmdletBinding(SupportsShouldProcess)]`，本版没动（只批了 BOM）。

## v1.7.126 — 「按住拖拽」假红的两个真根因（靶窗没人拆 / 句柄复用误判黑名单），导入侧补上分组层

现象（v1.7.118 起陆续记录，与手势改动无关）：`--selftest` 全量偶发红 2 条，
红的是「设置里关掉吸附，下一次起拖立刻不吸附」和「右键按在底边能开始改大小」；
`--only=TestHoldDrag` 却稳定 240/0，在 v1.7.123 的发布形态上复跑同样能复现。
**没有放宽任何断言，条数只增不减**（本机 A/B：HEAD 8661 项 → 本版 8669 项，
多出来的 8 条都是新加的回归钉子，见第三、四节）。

这一版是三件独立的事，被同一条线索串起来：

| 线 | 性质 | 一句话 |
|---|---|---|
| (A) 自检靶窗没人拆 | **测试侧** | 三扇置顶靶窗留在屏幕上盖住抓点 → "按下不接管"被读成产品坏了 |
| (B) `Describe` 按句柄缓存旧类名 | **产品缺陷** | Windows 回收句柄 → 靶窗被迫继承 `#32770` → 出厂黑名单误判 → **真的拖不动** |
| (C) 导入侧不读 `Groups` | **功能缺口** | WG2 的分组级手势一条都导不进来（运行期早就认 `group:*`） |

挑明 (B) 是产品缺陷这件事很要紧：它不是"自检加固"，修的是**用户手上那扇窗为什么拖不动**。

### 一、(A) 根因：三扇置顶靶窗没人拆，拆的那一扇还拆错了线程

`TestHoldDragLive` / `TestHoldDragSync` / `TestHoldDragRefreshThrottle` 各自用
**同一个写死矩形 (200,200,400,300)** 造一扇 `STATIC` 靶窗，并且都 `SetWindowPos(HWND_TOPMOST)`。
收尾时：前两段完全没拆；第一段虽然写了 `DestroyWindow`，但那是**跨线程**调用 ——
Win32 规定拆窗必须由创建它的线程来做，别线程调用只是返回 `false`，窗口照旧留在屏幕上。

于是只要进程还没退（自检跑挂、被外部工具挂起、同机另一份自检正在跑），
屏幕上就躺着**别的窗口盖住抓点**。`BeginDrag` 按设计拒绝接管（黑名单里有
`TaskSwitcherWnd` / `MultitaskingViewFrame` / `#32770`），于是
`WasTaken=false`、`_snap` 不重算 —— 报告上看起来就是"产品坏了"。

### 二、(A) 处置

- **靶窗在它自己的线程上拆**：`CloseProbeWindow` 下发 `WM_CLOSE`（泵线程派给
  `DefWindowProc`，它内部才调 `DestroyWindow`），再 `WM_QUIT` 让泵线程退出。
  三段用例的 `finally` 都挂上，**结构上不可能再漏**。
- **屏幕独占闸**：真窗口那三段用跨进程命名互斥量（`ScreenGate`）排队 ——
  同机同时跑两份自检时，两边的置顶靶窗占同一个矩形，会互相把对方判成"按下不接管"
  （实测形态：`at=Static"inputplus-holddrag-selftest"`，`target` 却是**另一个进程**里的同名窗口）。
  最多等 3 分钟，等不到照常跑并留一行 `[观测]`，绝不把自检挂死。
- **布景与断言分层**：抓点被外部窗口压住时，先把自检窗口顶回最上层再按下
  （`EnsureGrabOwned`，是一条**布景**不是断言，条数不变）；拿不回来就记一行
  `[观测] 挡在前面的是 <类名>"<标题>"` —— 下次红的时候不用再猜。
- **`BeginDrag` 的诊断口**：新增 `LastBeginSkipForTest`，把"按下为什么没起手"的
  那一道闸（手上还有一笔没收尾 / 触发键没按着 / WindowFromPoint=0 / 自家浮层 /
  黑名单 / 无标题栏且铺满屏 …）落到断言详情里。只读诊断，不改任何行为。
- **双击判定窗口问系统真值**：`Thread.Sleep(600)` 换成 `GetDoubleClickTime() + 60`。
  这个值用户可调（200~5000ms），写死等于假设"一定是默认的 500"。

### 三、(B) 真产品缺陷：`Describe` 按句柄缓存旧类名 → 出厂黑名单误判

这条是从 (A) 的排查里挖出来的，看日志的第一眼像是**诊断自己写错了**：

```
skip=黑名单 class=Static title=inputplus-holddrag-selftest
at=Static"inputplus-holddrag-selftest" (就是我)
```

判的是黑名单、可抓点明明归自己，而按出厂黑名单
（`*|MultitaskingViewFrame, Volume Control|Windows.UI.Core.CoreWindow, *|TaskSwitcherWnd,
*|TaskSwitcherOverlayWnd, |#32770`）**`#32770` 匹配不上 `STATIC`**，这个组合按配置不可能出现。

真因在 `AppRules.Describe`：它把 `(进程名, 类名)` **按 hwnd 缓存**。Windows 会**回收窗口句柄** ——
自检前面造过的 `#32770` 对话框销毁后，句柄数值被复用给这扇 `STATIC` 靶窗，缓存仍答 `#32770`，
而黑名单最后一条 `|#32770`（左边为空 = **任何进程**）当场命中 → `BeginDrag` 拒绝起手。
于是同一条日志里出现"判定用旧类名、文案用新类名"的自相矛盾。

**用户侧的形态是**：「这扇窗明明该能拖，却怎么都拖不动」，而且**攒够 256 条缓存自己就好了**
（`Cache.Count > 256` 会 `Clear`）—— 这种"过一会儿自己好"的毛病最难被报上来。

修法：

- 缓存扩成 `(进程名, 类名, 标题)`，`Describe` 命中前先用 **类名 + 标题当指纹**校验；
  指纹不一致就重查进程名。两个指纹查询（`GetClassNameW` / `GetWindowTextW`）都是
  本进程就能做的，不跨进程发消息；贵的 `Process.GetProcessById` 仍然被缓存。
- 新增 `AppRules.BlacklistHit(cfg, hwnd)`：返回**命中的那条规则原文**，判据与 `IsBlacklisted`
  逐字一致（同一套 `Rows` / `Wildcard` / `StripExe`）。`BeginDrag` 的黑名单分支现在打
  `命中=窗口:|#32770`，以后一眼能分"本来不该命中"和"配置里真写了"。
- 两条**回归钉子**（纯函数判据，不依赖屏幕层叠，闸门跳过整组时它们照样跑）：
  靶窗不得命中出厂黑名单；`Describe` 必须返回**现查**的类名。钉子能管什么要说明白 ——
  它防的是"以后有人把 `Describe` 改回返回缓存旧值"这类回归，**并没有真的模拟句柄被回收**
  （那要造"同一个 hwnd 换主人"，塞不进常规自检），别把它当成本 bug 的完整覆盖。

### 四、(C) 导入侧补上分组层（`Groups`）

WG2 设置根是**四个**集合（`A/Q.cs:190-231`）：`General`(Level 10) / **`Groups`(100)** /
`Apps`(1000) / `Specials`(10000)。v1.7.125 补了 `Specials`，这一版补 `Groups` ——
运行期早就认 `group:*`，导入侧却只读 `General` + `Apps`，于是分组级手势一条都进不来。

分组存的是**成员 Id**，不是路径（`RxSet<Guid> Children`，`A/R.cs:78-110`），
所以导入必须落成两半，缺一半这一层就是白导：

- 读 `Apps` 时顺带建一张 **Guid → exe 全路径**表（键经 `Guid.TryParse` 归一化 ——
  `{6f1c…}` / `6f1c…` / 无连字符三种写法原样当键，会让 `Children` 明明指着某个 App 却"查不到"）；
- `Members` = `Children` 查表、去重、**查不到的丢掉**（WG2 自己也清这种孤儿，`Q.cs:259-277`）；
- **`Members` 为空 → 整块跳过并计数，绝不建空目标、更不降级成全局**。运行期
  `AppMatches` 的 `group:` 分支是 `if (Members == null || Count == 0) return false;` ——
  空成员在运行期**恒 false**，导进来就是"看着导进来了、按下去没反应"的死条目；
- 作用域统一成 `group:<小写带连字符的 guid>`：同一次备份换个写法重导，必须落到同一个 Id；
- 目标走 `Targets2()`：没有就新建，**已有只补缺失成员，不冲掉用户改过的分组名**（幂等）。

报告那边跟着说人话：`ScopeText` 认分组 —— 查得到名字印名字（「办公」），查不到印「分组」；
`--gesture-import` 的汇总行括注也改准了（`skipped` 从 v1.7.125 起就不只装"翻译不了的动作"，
还装"认不出的特殊目标""成员全还原不出来的分组"，旧括注会把用户引去查错方向）。

### 五、环境闸门：多给一次机会，拿不回来就判红

抓点被外来窗口压住时，把自检窗口顶回最上层再按下（三次，每次 70ms）；还拿不回来，
先做**一次强恢复** —— 把本线程挂到前台线程、把靶窗设成前台、等 500ms，再顶一轮 ——
仍然归别人，就 `Skip` 一句（写明是谁占住了那个像素）**并补一条 `Check(false)`**：

```
按住拖拽：三次置顶 + 一次强恢复后仍拿不回抓点（屏幕层叠异常或自检靶窗不可被命中，本轮结果不可信）
```

这里有一条**被实验证伪的设计**要记下来，免得以后有人重新发明它。最初写的是"跳过预算"：
`Skip` 计数到第 4 次才判红，理由是"偶发一块悬浮窗不该把发布门判红"。故障注入直接推翻了它 ——
5 道闸门**全在同一个方法里**、每处失败都 `return` 出方法，所以计数最多到 1，`== 4` 是死代码。
代价是实测出来的：

```
注入 EnsureGrabOwned 恒 false  →  通过 188 项，失败 0 项，按设计跳过 1 项   exit=0
```

一次跳过静默吃掉 **54 条**断言，门却是绿的 —— 正是这套机制要防的那扇假绿，而门闩装在了另一扇门上。
所以口径改成一个更丑但更诚实的说法：**宁可偶发一红，不可静默丢掉几十条断言**。
抓点都拿不回来，说明这一轮的靶窗/环境不可信，结论本来就不该算数；这时绿是错的，红才是对的。
"允许偶发"落实在**多给一次机会**（强恢复），而不是"允许四次静默"。

强恢复只用 `AttachThreadInput` + `SetForegroundWindow` + `SetWindowPos`，
**不模拟按键**（不碰 `DialogFocusLadder` 里"模拟一次 Alt"那一级）：自检里注入合成输入会污染真实键盘状态。

两件事都实测过，一起写下来，只写一半是骗人的：

- **强恢复不是死代码**：把前两道成功出口故意堵死、逼它走强恢复，日志出现
  `[观测] 强恢复（前台 + 置顶）后拿回来了` —— `AttachThreadInput` + `SetForegroundWindow`
  这条路对我们这扇 `STATIC` 靶窗真的有效，"只把误红推迟 0.6 秒"的担心不成立。
- **代价**：一扇**置顶的 Chrome** 压在抓点上时（`Chrome_RenderWidgetHostHWND "Chrome Legacy Window"`），
  强恢复也拿不回来 → **直接一条红、exit≠0**。以前这种情况是 `Skip`。

代价是**刻意接受**的。试过所有"把环境和技术缺陷分开"的判据，每条都有漏：判 `at` 属不属于本进程 ——
靶窗若被加了 `WS_EX_TRANSPARENT`（不可被命中），`WindowFromPoint` 返回的是**它背后的外来窗口**，
于是"我们自己的窗坏了"会被读成"环境压住"，正好漏掉最该抓的那类；按 class/title 建豁免名单 ——
等于把 Chrome 写进白名单，那天真挡住就永远不红。所以只剩一条绕不过去的规则：
**拿不回抓点 ⇒ 这一轮的拖拽覆盖无效 ⇒ 红**。误红的成本是一次重跑（关掉悬浮窗，一分钟），
假绿的成本是 54 条断言永久静默消失 —— 不是一个量级。而且这条红不神秘，detail 里就写着
`仍归 Chrome_RenderWidgetHostHWND "Chrome Legacy Window"`。

**抢到前台，用完要还**：强恢复会把自检窗 `SetForegroundWindow` 到前台，之后必须把
原来的前台窗口还回去 —— 否则一次层叠会连带污染后面那些依赖"前台是不是自己"的用例，
方向跟"宁可一红不可假绿"正好相反。还原点挂在**强恢复这段的两个出口**（成功 `return true`
之前、失败 `return false` 之前），**不放 `finally`**：`finally` 会在刚把窗设成前台之后
立刻撤掉激活，而第二轮的置顶复查还在后面，那段的意义就被削了。原前台取不到（`== 0`，
比如切到了别的桌面）就不还原 —— 拿 0 去设前台是白调。还原成功/失败各打一行 `[观测]`，
因为不可观测的代码等于没验证过。

### 六、验证

```
全量 Debug × 3 连续    : 8669/0、8669/0、8669/0（74.4s / 74.3s / 79.4s，[FAIL]=0、[SKIP]=0）
--only=TestHoldDrag    : 242/0（15.0s）
--only=TestGestures    : 375/0（0.9s）
两份 --only=TestHoldDrag 并发（修复前必红）: 两边都 240/0（修复前：236/4 与 240/5，现场 target≠hwnd）
断言条数               : 8661 → 8669（+8：HoldDrag +2 钉子，Gestures +6 分组），没有一条被删
故障注入               : EnsureGrabOwned 恒 false → 通过 188 / 失败 1 / 跳过 1、exit=1
                         （同一注入在"跳过预算"那一版是 失败 0 / exit=0 —— 假绿门关上了）
                         还原后 md5 逐字节一致，回到 242/0
强恢复可用性           : 堵死前两道成功出口逼它走强恢复 → [观测] 强恢复（前台 + 置顶）后拿回来了
                         同一次里抢来的前台被还回原窗口（GetForegroundWindow 对比一致）
导入报告文案           : INPUTPLUS_DATA 指到一次性沙箱、喂最小 WG2 配置，
                         控制台与 gesture-import.txt 都印出
                         「导入：1 条；跳过：1 条（翻译不了的动作，或分组的成员一个都还原不出来）」
```

注入为什么只有 **1 条** `[SKIP]`（而不是 5 条）：5 道闸门全在 `TestHoldDragLive` 一个方法里，
第一处失败就 `return` 出方法。把 5 处 `return;` 换成 `{ }` 的对照实验能跑到 `5×[SKIP] + 1×[FAIL]`，
证明"次数预算"那套逻辑本身没错、只是**在现结构里不可达** —— 所以撤掉了它，不是因为它写得不对。

新增的分组断言钉的是"能用"而不只是"条数对"：分组手势落成 `group:<guid>`、
`Targets2()` 里真有该 Id 且 `Members` 含成员 exe 全路径、分组名能印成「办公」、
坏分组整块跳过且不建空目标、重复导入不重复建目标也不重复塞成员。

### 七、已知残留（不修，写清楚比留着好）

- **看到红指向我们自己的窗，别去查屏幕**：闸门那条红的 detail 若写着
  `class=Static title=inputplus-holddrag-selftest`，那**只可能来自故障注入** ——
  正常代码里 `WindowFromPoint` 一旦等于靶窗就立刻返回成功，走不到红。真层叠的红指向的是外来窗
  （例如 `Chrome_RenderWidgetHostHWND "Chrome Legacy Window"`、`TaskSwitcherWnd`、`#32770`）。
- `Describe` 的指纹是「类名 + 标题」，**不保证唯一**：同 class + 同标题（尤其空标题）
  的两个窗口之间复用句柄仍可能串味。比原来（只用 hwnd）好得多，但不是零风险。
- 标题会变的窗口（浏览器换标签 / 加载完成）每次 `mousedown` 会多走一次
  `Process.GetProcessById`。量级是"每次起拖 1~2 次"，不至于卡；将来有"起拖前有一点点延迟"
  的报告，往这里看。
- 还原前台属于"卫生、不是断言"：极罕见情况下 `SetForegroundWindow(h)` 返回 false 但其实抢到了，
  这时会漏还一次 —— 不加额外探测去核实它。
- `Groups` 导入不搬各组/各目标的 `Triggers`（「允许的触发方式」三态）—— 从 v1.7.125 起就是已知缺口。

## v1.7.125 — 导入侧补上特殊目标（桌面 / 任务栏）

v1.7.124 让**运行期**认 `special:desktop` / `special:taskbar`，但**导入侧**没跟上：
`WGesturesImporter.ReadIntents` 只遍历 `General` 与 `Apps` 两个集合。于是从 WG2 导入的
桌面/任务栏手势一条都进不来 —— 设置页那两栏永远空的，看着像"这功能没做"。
WG2 的出厂配置里本来就有一个桌面目标（`docs/wg2-settings-spec.md:79`：`Specials 1 个（Desktop）`）。

### 一、读 WG2 设置根的第 4 个集合

WG2 的根是**四个**集合（`A/Q.cs:190-231`）：`General`(Level 10) / `Groups`(100) /
`Apps`(1000) / **`Specials`(10000)**。`Specials` 的元素类型是 `a.s`，具体就两个类，
序列化类型 id 是类名本身（`[SerializationTypeId("WinDesktopTarget", null)]`，
`YingDev.WGApp/WinDesktopTarget.cs:9` 与 `WinTaskbarTarget.cs:9`）。

- 认桌面/任务栏：按 `$type` 的**子串**认（`Desktop` / `Taskbar`），不写全等 ——
  配置里哪天带上程序集前缀也不会整层丢光；
- 作用域直接写 `special:desktop` / `special:taskbar`：与运行期（`AppMatches`）、
  界面（`ScopeTitle`）、排序（`ScopeRank=3`）用的是**同一个标识**；
- **认不出的特殊目标整块跳过并计数，绝不退回全局导**。退回的后果是「只在桌面上生效」
  变成「在任何地方都生效」—— 多了几条到处乱响的手势，比少几条难查得多。

### 二、顺带把报告里的作用域说成人话

`--gesture-import` 的结果清单以前对所有作用域都印 `Path.GetFileNameWithoutExtension`，
特殊目标会原样印出 `special:desktop` —— 那是内部标识，不该见人。现在统一走
`GestureIdentity.ScopeText`：全局 / 桌面 / 任务栏 / exe 文件名。同处补上 `tap` 的描述
（v1.7.120 起的零笔画触发，以前报告里只剩一个 `tap`，看不出是"贴边 + 中键"还是"右键 + 左键"）。

### 三、验证

```
--only=TestGestures   : 369/0（新增 5 条断言）
全量 Debug            : 8665/0
端到端 --gesture-import : 4 条（全局 1 / 桌面 2 / 任务栏 1），报告里逐条标出作用域
```

新增断言钉的四件事：桌面目标导成 `special:desktop` 且排第 3 档、任务栏目标导成
`special:taskbar`、认不出的特殊目标不落成全局、同形手势在不同作用域不算重复。

## v1.7.124 — 作用域排序对齐 Level、补点补三条判据（第七节清空）

`docs/GESTURE-WG2-PARITY.md` 第七节最后两条。一条是排序判据，一条是补点参数。

### 一、候选排序：判据换成上游 `A/m.cs:496-533`

以前是"更高作用域只要不比最优差 0.02 就赢" —— 一条拍脑袋的容差。上游不是这么判的：

```
每一档只留分数最好的那一条        // A/m.cs:501-505 的 A_f21
按档位升序走                       // :100 的比较器 A_f2
  分数严格更好 → 换               // :523  num2 < tuple.Item3
  否则 min(模板形状距离, |Δ分数|) < 0.01 → 也换   // :521-525，C() = 0.01
```

第三条就是"近似即认更具体的目标"：程序里的「↑」和全局的「↑」画得一模一样时，分数差多少
都该算程序的。我们那 0.02 里既没有"两条模板之间像不像"这半个维度，也没有 0.01 这个来源。
阈值不用换算：上游 `b()` 也是 0.05（`A/m.cs:126`），我们的 `WgThreshold` 默认值就是 0.05，
同一个引擎、同一把尺。

### 二、作用域的第四档：桌面 / 任务栏（上游 `a.s`，Level 10000）

WG2 的目标树是四层，我们只有三层 —— 差的不是抽象的"窗口级"，是 `WinDesktopTarget` /
`WinTaskbarTarget`（`B/F.cs:67-82` 按壳窗口判：`H.E()` 桌面、`H.e()` 任务栏）。
界面那栏（「特殊目标」里的任务栏/桌面）从 v1.7.x 起就有，**运行期从来没认过**：
`AppMatches` 只比 exe，`special:xxx` 永远匹配不上，导进来的条目是死的。

- `ScopeRank` 加第 3 档；`AppMatches` 认 `special:desktop` / `special:taskbar`，
  认不出的 `special:*` 一律不匹配（宁可这条不生效，也不要它变成第二个全局层）；
- `_specialDesktop` / `_specialTaskbar` 在**按下那一拍**定死（和 `_appPath` 同一个理由：
  识别在后台线程、结算在抬起那一拍，再问一次"指针在哪"会跟状态机赛跑）；
- 贯穿所有会决定"这一下吞不吞"的路径：`Candidates` / `PickStroke` / `PickSteps` /
  `PickEdge` / `MatchImmediate` / `TapMatches` / `TapChordMatches` / `TapCandidate` /
  滚轮三条 / 热角。**漏掉任何一条的表现都一样**：闸门看不见这条手势 → 按下不吞 →
  系统照常收到点击 → 手势永远不响，而设置页里它明明在。

### 三、补点：补上上游 `A/D.cs:169-186` 的三条判据

- **`dwExtraInfo == 0`**：`SendInput` 注入的移动不是用户画的，不收（上游 `:176`）；
- **64 条**：一次请求的条数（上游 `F.A(..., 64)`），我们以前 16/8；
- **锚点匹配**：先在缓冲里找到"当前这一跳"在哪个位置，**只收比它更老的**（`:181-185`）。
  以前默认"缓冲第 0 个就是当前点"直接跳过，系统多推一两个点时会把"未来"的点当成
  "这一跳之间"的点塞进轨迹 —— 形状被拧一下，正是"偶尔一笔认不出"的来源之一。

有意不跟上游的两处（写进代码注释）：**触发条件**（上游在一笔的第一次移动时问一次，
我们在一跳 > 80px 且距上次 > 50ms 时问；因为我们有 2048 点采样环，起笔那段本来就不缺点）、
**32px 栅格**（上游要求相邻补点隔 32px；引擎按弧长积分算 `(s, θ)`，栅格会把快甩的弧度拉直）。
取点逻辑抽成纯函数 `SelectBackfill`，自检才能验（以前只有真鼠标才能试出来）。

### 四、验证

```
--only=TestGestureScopeOrder : 38/0（新增 33 条断言）
全量 Debug                    : 8660/0（v1.7.123 是 8627）
```

> 附注：全量自检里「按住拖拽」那两处（关掉吸附后的档位、右键改大小被挤光标）**本来就会抖**，
> 不是本版引入：v1.7.123 的发布形态全量复跑一次也会 8618/8，单跑 `--only=TestHoldDrag`
> 稳定 240/0。要修得单独一轮，别混在功能版里。

## v1.7.123 — 角落三件事 + 立即执行的轨迹留到抬起（全照 WG2 补完）

这一版把 `docs/GESTURE-WG2-PARITY.md` 里剩下的三处「❌」一次做完，外加上一版标了 ⚠️
的那处"我们比上游早收轨迹"。四条改动共用一条主线：**上游清轨迹只有一个时机 —— 抬起。**

### 一、立即执行时轨迹要留到抬起

上游 `A/T.cs:492-496` 是清轨迹的**唯一**地方（抬起回调里的 `A_f3.D()`）；
识别到意图时（`:497-527`）结算的只有**名称框**，它按 100ms / 1ms 那一档淡出。

我们以前在结算那一拍连轨迹一起清 —— 用户看到"认出来的瞬间线先没了"，比上游早一整段。
现在 `SettleOverlay` 的 `keepTrail = immediate`：

- **立即执行**（还按着键）→ 轨迹留在屏幕上，抬起那一拍由 `ClearTrailAtUp` 清（上游同一拍）；
- **松手执行** → 本来就在抬起这一拍，照旧同帧清（`Finish` 不动）。

兜底：抬起丢了（钩子重装 / 安全桌面 / 回调抢不到锁）时，8 秒看门狗 `ArmTrailWatchdog`
自己收 —— 否则那条线会永远挂在屏幕上。

### 二、落下时借用刚落脚的角（`A/K.cs:314-321`，100ms）

用户"从角上滑出去 → 松手 → 马上又按回来"时，上游直接拿**刚离开的那个角**当起点开笔，
不看此刻指针在哪（`A_f13 = (leaveTime, ec)`，`:494` 写、`:318` 读，窗口 100ms）。
我们以前按"此刻位置"重算，于是第二次按下另起一笔，那个角落手势永远不响。

- `BorrowCorner` / 纯判据 `BorrowedCornerVerdict`（100ms、不看距离，与上游同）；
- 借来的角既进候选（角落手势能响），也当**起手约束**用（`_startZoneOverride`）——
  等于上游给路径加的那个角步，否则带约束的笔画在借用这一拍会比不起来；
- ⚠ 只影响"候选"和"起手掩码"，**不影响**"这颗键在这个目标上允不允许触发"那道闸
  （那道仍按此刻位置判），免得一次普通笔画按下被当"角落键"挡掉。

### 三、沿边再走一步（`B/E.cs:115-134` + `A/K.cs:514-537`，20px / 250ms）

上游在**纯边**上每走 20px 就算一步：

- 与上一步相隔 ≤250ms → 还是同一段，只往当前笔画里补点（`:531`）；
- 相隔 >250ms 且路径已经不止"一个角步" → 把识别路径**退回只剩那个角**（`:521-525`）。

落到我们这边：`SampleEdgeZone` 在"状态没变"时也判一次 `TryEdgeSlideStep`；
>250ms 走 `ResetStrokeToCornerLocked` —— **只退识别用的点，绝不清屏幕轨迹**
（v1.7.17 的教训：手还按着线自己没了）。≤250ms 那支没有额外动作：v1.7.118 起我们**每个点**
都喂识别，比上游密。

⚠ 生效面比看上去窄：单笔角落手势在 v1.7.120 里离开角就结算了（`_cornerFired`），走不到这里；
真正吃这条的是**多步角落手势**。这与上游 `A_f12 == j.A` 那道闸是同构的，不是漏。

### 四、顺带修的一个取样顺序

"离开角的时刻"原来记在 `if (!allowFire) return;` 后面 —— 滚轮那条路只读位置、
不触发，但它照样会把边角状态推过去；滚一下正好盖住"离开角"那一拍，借用就再也记不到
（现场表现是"偶尔不借"）。现在这一句提到 `allowFire` 之前，无条件记。

### 五、验证

新增 `SelfTest.Gestures.Corner.cs`（24 条）：三个常量、`BorrowedCornerVerdict` 的 6 种边界
（含 100ms 整 / 101ms / 四角掩码换算）、`EdgeStepSlowVerdict` 的 4 种边界（含 250ms 整 / 251ms），
以及**拿真覆盖层走一遍** `ShowLabel(keepTrail:true/false)` 断言轨迹几何在不在 ——
`keepTrail` 传错一个布尔，屏幕上就是"线比名字先没"，光看代码看不出来。

```
--only=TestGestureCornerBorrow  : 29/0
全量 Debug                       : 8626/0（v1.7.122 是 8602，+24）
```

## v1.7.122 — 松手即消失：未识别不再赖 250ms，与上游同帧清空

### 一、现场

松手之后画面上还有东西没走。分两种，只有一种是我们偏离了上游：

| 场景 | 屏幕上剩什么 | 上游 | 我们（改前） | 结论 |
|---|---|---|---|---|
| 命中 | 轨迹 | 抬起同帧清空 | 同帧清空（`keepTrail:false`） | 已一致 |
| 命中 | 名称框 | 停 100ms 淡 1ms（`FadeOutExecuted` 出厂 true） | 同 | 已一致 |
| **未识别** | 轨迹 + 「未识别」 | **同帧清空，一个像素都不留** | **变灰 + 文字，留 250ms** | **偏差，本次修** |
| 8 秒超时 | 轨迹 + 「手势超时」 | 上游没有这个功能 | 600ms | 项目增量，保留 |

也就是说：认出来的手势，抬起那一拍轨迹就没了（跟上游一样）；**没认出来的**手势，
我们让轨迹变灰、写上「未识别」，再挂 250ms —— 250ms 是肉眼明显看得出的，
和上游的"立刻没"差得很清楚。用户报的正是这一档。

### 二、上游是怎么做的（反编译实证）

1. **抬起回调里无条件清屏**（`A/T.cs:492-496`，同一份逻辑在 `:115-119` 还有一份）：
   ```csharp
   h3.A_f7 = (obj, n2) => { A_f.A_f3.D(); A_f.e(); };
   ```
   `A_f3.D()` 是轨迹窗口的 `U.E()`（整条清空 + 重画成透明），`e()` 停掉名称停留计时器。
   **这一句不看有没有识别出来** —— 认出来、没认出来，都走这里。

2. **未识别时连名称都不写**（`A/T.cs:509-514`）：
   ```csharp
   A_f.a((double)(!((gestureIntent == null) | flag3) ? 1 : 0));   // 未识别 → 0
   A_f.A_f4.LabelText = gestureIntent?.Name.Value;               // 未识别 → null
   ```
   未识别（`intent == null`）时名称框不透明度直接归零，`if (flag)`（执行）那一支根本进不去
   （上游是 `execute=false` 才可能没有 intent）。

**结论：上游对"没认出来"的处理就是同帧清空，屏幕上什么都不留。** 它没有"变灰"这一帧，
也没有任何提示文案 —— 那是我方 v1.7.17 起的增量（v1.7.8 曾照抄上游删干净过）。

### 三、改了什么

- `GestureService.Finish` 的未命中分支：`ShowUnrecognized(px,py)`（变灰 + 文字 + 250ms 停留）
  → **`HideOverlay(UnrecognizedHoldMs)`**，`UnrecognizedHoldMs = 0`（同帧硬清）。
  未命中的**日志/原因分析一条没动**（`GestureEngine.Explain` 照旧），只是不上屏。
- 删掉 `ShowUnrecognized`（服务侧）与 `UnrecognizedFlashMs`；常量改名
  `UnrecognizedHoldMs = 0` 并留注释（给自检钉"不许加回来"）。
- **「变灰 + 一句话」这套笔保留**：8 秒超时（`ShowHoldTimeout` → `ShowGrayFlash`）还在用，
  那是用户 2026-12-04 明确要求过的增量功能，不受本次影响。
- 断言跟着改：`未识别：松手同帧清空（0ms）`、`超时提示必须 > 0`；
  覆盖层 `ShowUnrecognized` 的入口断言保留（超时在用）。

### 四、验证

- `--selftest` 全量：见下方发版记录。
- 相关用例：`TestGestures` 的未识别那一组、`TestGestureHoldExpiryUx`。

## v1.7.121 — 名称框外观补上回归护栏（只加断言，产品行为一字未改）

### 一、为什么现在补

v1.7.112 把名称框对齐到上游 `GestureLabelView.xaml`（圆角 12→16、投影 16/0.45→8/0.5、
去掉文字阴影、删掉 MinWidth/MinHeight 120×52），但**那份对齐只写在文档里**
（`docs/GESTURE-WG2-PARITY.md` 第四节「标签外观」那一行 ✅），一条断言都没有。
等于说：下次谁"顺手把圆角统一成全站卡片规格"，跑完全量自检照样全绿。

圆角这一项尤其隐蔽 —— **真正生效的是 code-behind 的 `ApplyLabelLook`**，
它会给 `Border.CornerRadius` 赋值、把 XAML 里那份覆盖掉。只改 XAML 既看不出效果、
也测不出问题（v1.7.112 上一版就踩在这里）。所以断言必须同时钉住"覆盖前"和"覆盖后"两份。

### 二、钉了什么（新增 26 条，`SelfTest.Gestures.Label.cs`）

- **圆角**：`LabelCornerRadius = 16`；`ApplyLabelLook` 会覆盖 XAML 的圆角
  （先故意塞 12，再断言变成 16 —— 只改 XAML 的改法在这条上必红）。
- **投影**：`BlurRadius=8` / `Opacity=0.5` / `Direction=-90` / `ShadowDepth=0`，
  「正常」「已执行」两档逐项相同（两档若各写一份，迟早对不上 —— 投影就漏改过一次）。
- **框的大小只由 Padding + 文字决定**：XAML 的 `MinWidth`/`MinHeight` 必须是 0。
  钉的是"别再把它加回来"（加回去 = 短名字「上」「右」的框凭空宽一圈）。
- **XAML 那一份**：`Padding=24,14,24,16` / `BorderThickness=2` / `Background=#55000000` /
  描边白 / `FontSize=24` / 白字 / `CharacterEllipsis` / 水平垂直都居中。
- **字上不许有 Effect**：XAML 里没有，走一遍真实 `ShowLabel` 之后也没有
  （`ApplyLabelStyle` 是可以偷偷加回来的，只在 XAML 上断言抓不到）。

### 三、验证

- `--selftest --only=TestGestureLabelLook`：**31 项全过**（26 条新增 + 5 条基础用例）。
- 全量 Debug：**8602 / 0**（v1.7.120 是 8576，差值正好 26）。

## v1.7.120 — 角落手势不用再抬手；「静音」「右键+左键」这两族零笔画触发也补上了

### 一、现场

用户把「WGestures 2 vs Input Plus 使用差别」四类全勾了。这是其中两类的收尾：

- **「角落/边缘手势要抬手才生效」**（第二类）：v1.7.116 只做到"认得出" —— 真按着键
  落到角上，还得等松手才执行。WG2 不是这样：指针一离开那个角，动作当场就出去了。
- **「有些手势画了不认」**（第四类的尾巴）：查到最后剩下的不是识别问题，是**两族手势根本不存在**。
  WG2 的「静音」= 贴左边缘 + 按中键、「新建」= 右键 + 左键 —— 一个笔画都不画。
  我们只有 `edgewheel`（贴边 + **滚轮**）和 `stroke`（必须有 `Path`），这两族没有落脚点，
  导入时被整条丢掉。

### 二、上游是怎么做的（反编译 `A/K.cs`、`B/E.cs`）

不是"离开就执行"这么一句，是三条互锁的路径：

1. **离开时结算**（`A/K.cs:491-512`）：边角状态一变就回调 `leave(ec, pos, dist)`，
   `dist` 是**离开那一刻**指针到最近一条边的距离（`B/E.cs:74-92`）。
   `dist < 阈值` 才 `fire_async(true)`，否则只复位。
2. **落下时借用**（`A/K.cs:316-321`）：按下鼠标时若 **100ms 内**刚离开过某边/角，
   直接拿那个边角当笔画起点，不看此刻指针在哪。
3. **沿边再走一步**（`A/K.cs:514-537`）：250ms 内再跨一次边 = 沿边走；超过 250ms
   且已走过 >1 步，才用当前边角重起一段。

**第 1 条的关键是那个阈值**：它区分的是"贴着边挪开"和"从角上划出去"。
后者属于**笔画手势**（`↘`、`↓` 从角落起手）—— 只看"离开就执行"会把它们全吃掉，
而 v1.7.116 刚修好「角落 + 笔画」，两边正好打架。

### 三、改了什么

1. **`CornerLeaveFirePx = 60`**（`GestureService`）。取值的三个约束写进了常量注释：
   必须 > `LeaveCornerPx`(20)，否则状态机刚判"离开"就已经超阈值、永远结算不了；
   不能 > `CornerBlockPx`(100)，否则"划出去"的笔画手势被抢；
   沿边滑的时候 `dist` 里有一条恒为 0，所以"贴着边挪开"永远在阈值内 —— 这是对的。
2. **`TryFireCornerOnLeave`**：插在 `SampleEdgeZone` 的 `zone == 0 → return` **之前**
   （离开角时新状态就是 0，放后面这条路径永远走不到，v1.7.116 就差在这一行）。
   执行完 `_active = false`：松手既不再判一次、也不补发点击 —— 用户已经拿到动作了。
3. **`_cornerFired`**：结算过的这一笔记住，**每次按下清零**。
   （清零必须放在按下那一拍：结算后 `_active` 已经是 false，抬手路径走不到 `ResetActive`。）
4. **`CornerLeaveVerdict`**：把上面那串 if 抽成纯函数，自检能喂矩阵 —— 运行期要靠鼠标钩子，
   自检里点不了鼠标。
5. **新增 `Kind="tap"`（按键触发）**：
   - `TryTap` 贴边/角落 + 按键，**按下即结算**；
   - `TryTapChord` 零笔画组合（右键 + 左键），挂在 `TryChord` 那条"手抖护栏"前面问一句
     —— 手抖防的是"形状手势起手时蹭到别的键"，不是"用户明确配了一个不划的组合"；
   - `TapCandidate` 决定这一下**吞不吞**（下一条）。
6. **`Kind="tap"` 不能无脑放行**（`CanStart` 里 `"tap" => false`）：
   它大多带位置约束，位置不对时放进候选，会让每一次中键都走"吞掉 → 注入补发"，
   提权窗口里补发被 UIPI 丢掉 —— 就是 v1.4.x 修过的"中键没反应"。
   现在由 `TapCandidate` 在两个条件里放行：**此刻就能触发**，或**在等第二颗键**。
7. **贴边判定用掩码位**（新增 `Wg2EdgeTrack.MaskOfEdge`），不要求"纯边"：
   指针在角上时两个方向都算贴着。否则「贴左边缘」在离上角 100px 以内就失效，
   而 WG2 里它照样触发。
8. **导入器**：只写了键、没有笔画的条目落成 `Kind="tap"`；
   但**纯单击**（没位置、没第二颗键）仍然不导 —— 那是 Input Plus「单击也触发」的分工，
   导进来只是一条触发不了的死条目。`Title()` 补了 `"tap" => "按键触发"`。
9. 中键那一笔在离开角结算时顺手 `_middleTap = default`：不然抬起时还会按"只点了一下"
   去判中键菜单，用户看到"角落动作 + 菜单"一起发生。

### 四、顺手挖出来的坑：`MOUSE:n` 是两套编号

同一个文件里并存两套鼠标键编号，抄错一次「静音」就从"中键"变成"左键"：

| 场景 | 编号 |
|---|---|
| `gestures.json` 的 `KeyDown Key="MOUSE:n"` | Windows 鼠标数据：**0 左 / 1 右 / 2 中 / 3 侧键1 / 4 侧键2** |
| `Wg2Triggers` 的触发串（`mouse:n`） | **1 左 / 2 右 / 0 中 / 3 侧键1 / 4 侧键2** |

判据是 WG2 自带的默认配置：`Mute` = `MoveToEdgeCorner(Value:1) + MOUSE:2`，而静音在中键上。
自检里有一条断言拿它当样本钉住这件事。

### 五、验证

```
--only=TestCornerLeaveAndTap : 通过 49 项，失败 0 项
全量 Debug                   : 通过 8576 项，失败 0 项   （v1.7.119 是 8531）
--gesture-probe              : 合计 162/162 次认出了自己（100%）
```

新增 49 条断言分成六块，每条对着一个用户能感知的行为：

- 阈值与边角常量的关系（>20、≤100）；
- **离开角那一拍就执行**（滑到左边缘中段 / 上边缘中段）、还在角里不执行、之前是纯边不执行；
- **划出去不抢**（80px 不执行；=60 执行；60.1 不执行）、悬停移开不执行、已结算不再执行、
  多步手势不结算、挂起/录制/总开关关着都不结算；
- 贴边按键：左边缘命中、屏幕中间不命中、**在左上角上也命中**、键不对不命中、
  没位置不命中、带第二颗键走另一条、作用域匹配；
- 吞不吞：指针在边缘 → 进候选；在屏幕中间 → **不进候选**（普通中键照常）；
  右键组合 → 进候选（要开一笔等左键）；
- 导入器：贴边 + 中键不再丢、右键 + 左键不再丢（含侧键那一族）、**备注写对**、
  并且**拿导入结果直接喂运行期的判定函数**（只断言字段等于什么等于没测那条链）。

旧用例改了两条，都是 v1.7.120 有意改的：

- 「导入两条笔画/角落、跳过一条脚本」2/3 → **3/2**：「右键加左键」不再是"纯单击"，而是零笔画组合；
- 「纯单击配置不再导入」保留「静音」那半（它确实还是不导），去掉「右键加左键」那半，
  另加一条断言它导成 `Kind=tap` + 右键 + 左键。

### 六、还没做的

- **落下时借用**（上游 `A/K.cs:316-321`）：从角上滑出去、100ms 内又按回来时，
  上游拿刚离开的角当起点。我们按"此刻位置"重算，所以那一下会另起一段（不响）。
- **沿边再走一步**（20px / 250ms）：仍未做。
- 笔画**之后**再补一颗键（WG2 的「剪切」= 右键手势 + 左键）：那半截左键还是丢的。

## v1.7.119 — 自检里那条「取反词」假红修掉了：夹具目录名不许带数字

### 一、现场

v1.7.118 发版前后跑全量自检，两次都红在同一条上，而单跑永远是绿的：

```
[FAIL] 索引：取反词剔除对应条目
  →（0 条） · 夹具索引已就绪：10 个文件、9 个目录 · 索引 0.1 ms · 取 0 条 · 本地复核剔除 0 条
```

```
Debug 全量     ：通过 8524 项，失败 1 项
CI 产物全量    ：通过 8528 项，失败 1 项
--only=QbarIndex：通过 163 项，失败 0 项   ← 连跑两次都是绿
```

`取 0 条 · 本地复核剔除 0 条` 这两句放在一起是有信息的：**索引层就已经返回空集**了，
C# 侧的复核一次都没参与（否则剔除数不会为 0）。所以既不是"复核误杀"，
也不是"结果被裁窗口裁掉"。

### 二、根因：取反词是按「文件名 **或** 父目录全路径」匹配的

两处实现同义，正词与取反词共用一套 name_or_dir：

- Rust 侧 `build_parts` 的 `spec.neg` 分支（`name_or_dir` 同时查 `name` 与 `dir` 两个字段）
- C# 侧复核 `QbarSpecFilter.cs:110-111`：`leaf` 命中就剔，`dir.IndexOf(neg)` 命中也剔

而 `dir` 字段存的是**父目录全路径**（`split_path(&d.p)` 取 parent 整段）。
夹具树过去建在：

```
%TEMP%\inputplus-qbar-idxfix-<32 位随机十六进制>
```

这条断言用的是 `NegTerms = ["002"]`，夹具里确实有 `filler-002.txt` —— 意图是"名字带 002 的剔掉"。
但那串随机十六进制**偶尔正好含 `002`**，于是所有文档的父路径都命中取反词，
整棵树被一次性剔光：`filler-001` / `filler-003` 本来该剩下 2 条，变成 0 条。

概率是 30 个三字符窗口 / 4096 ≈ 千分之七，**每次全量独立掷一次骰子** ——
这解释了为什么单跑永远绿、全量偶尔红，也解释了为什么红的时候信息量为零。

### 三、怎么证的

不猜，直接让它必然发生：把夹具根名硬写成 `inputplus-qbar-idxfix-002-<guid>`，跑一次。

```
[FAIL] 索引：取反词剔除对应条目
  →（0 条） · 夹具索引已就绪：10 个文件、9 个目录 · 索引 0.1 ms · 取 0 条 · 本地复核剔除 0 条
```

与偶发时的签名**逐字一致**。根因钉死：不是索引坏了、不是跨查询缓存污染、不是夹具时序。

### 四、改了什么

1. **夹具根名不许有数字**（`SelfTest.QbarIndex.NewFixtureRoot`）：把 GUID 里的数字全去掉，
   十六进制只剩 `a~f`，6^32 种组合，唯一性足够。任何数字型取反词都不再可能命中它。
2. 两处共用这棵夹具树的地方都改走它：`TestQbarIndex`（`inputplus-qbar-idxfix`）、
   `TestSpecSearchAndEngine`（`inputplus-qbar-test`）。
3. **加两条断言钉住前提**，让同一个坑下次在改夹具那一行就现形：
   - `索引：夹具根名字不含数字（随机串不能再撞数字型取反词）`
     只看**文件名** —— `C:\Users\64381\...` 那段前缀自带数字，是环境给的，不该拿它判。
   - `索引：夹具根路径不含 002（否则下面那条取反词断言会把整棵树剔光）`
4. 那条断言的失败消息补上**夹具根路径**。它红的时候第一件想知道的就是"根在哪、撞了什么"。

### 五、验证

```
--only=TestQbarIndex : 通过 165 项，失败 0 项
全量 ×3              : 通过 8531 项，失败 0 项   （73s / 74s / 73s）
```

8531 = 原 8529 + 新增 2 条。

### 六、这类红为什么必须修掉

千分之七听起来很小，但它红的是**部署门**。这种"重跑一次就绿"的红最伤纪律：
第一次还会去查，第三次就会条件反射地重跑，等到真红那次也被当成偶发忽略掉。
所以要么让夹具确定，要么让断言诚实 —— 这次两件都做了。

产品行为没动：`-002` 依然会剔掉「路径里带 002」的条目（与 `2024` 能搜到
`D:\2024备份\` 里的文件是同一套语义，对称的）。

## v1.7.118 — 手画的线改成按 32 像素记点，「画了不认」89% → 100%；顺带修好「吸附关不掉」

### 一、现场

用户勾的四类差别里的第四类：

> 有些手势画了不认（尤其右键往下那一簇）

拿装好的 1.7.116 跑 `--gesture-probe`：把 `gestures.json` 里每条模板按真人手速重放三遍
（`一模一样` / `手抖 1.5px` / `手抖 3px`），看能不能认出它自己。

```
合计：145/162 次认出了自己（89%）
```

失败的 16 条**全是 2/3**：一模一样和 1.5px 都过，只有 3px 那条挂；原因一栏清一色
`手抖 3.0px → 距离超阈`。挑「最大化」那段看：

```
[一模一样] 手绘折点 2   命中  分数 0.000
[手抖 3px]  手绘折点 9   命中  分数 0.126      ← 同一条线、同样的起点终点
```

一条直线被记成 9 个折点，距离自然超阈。所以问题不在模板，在**我们怎么记这条线**。

### 二、根因：我们比上游密 16 倍地灌点

上游采点是按**固定步长**记的（`A/D.cs:357`）：`A_f8 = 1024`，判据 `DistanceSquared >= A_f8`，
即光标走出 **32 设备像素**才落一个点。一条 300px 的手势，上游只存 10 个点。

我们这边每个 `WM_MOUSEMOVE` 都往里塞（相当于 2px 步长）。同样 ±3px 的手抖：

| 采点步长 | 300px 上的点数 | ±3px 抖动折合的方向噪声 | 18° 合并能不能吃掉 |
|---|---|---|---|
| 2px（我们，修前） | ~150 | **56°** | 吃不掉 → 打散成一串折点 |
| 32px（上游＝我们，修后） | ~10 | **5°** | 轻松吃掉 |

方向噪声 ≈ `atan(抖动 / 步长)`：步长越小，同样的手抖在方向上放大得越厉害。
**上游那条 18° 合并阈值是配着 32px 步长调的**；我们原样搬了阈值，却把步长缩小了 16 倍。

顺带说明为什么不用 v1.7.105 的 `Dejitter`：它是"先估抖动幅度、再按估出来的幅度抽稀"，
而手抖是白噪声（均匀分布），幅度估不准时抽稀就时灵时不灵。`Decimate` 补的是上游真正的机制 ——
**按固定步长记点**，不需要估任何东西。

### 三、改了什么

**1. `GestureEngine.Decimate(points, step)`**：从起点开始，距离上一个**保留点**不足 `step`
就丢掉，够了才记；首尾点必留（末尾那点单独判一次，否则一笔的落点会被吞掉）。

**2. `DrawnStroke` 传 `CollectStepPx = 32.0`**，**只抽手绘那一侧**：

```csharp
public static WgStroke? DrawnStroke(IReadOnlyList<GestureMath.Pt> points)
    => StrokeOf(points, CollectStepPx);      // 手绘：设备像素，走 32px 步长
```

模板侧不走这一步，理由是坐标就是两套：模板是 0~1000 的归一化空间，套 32 等于按整笔 3%
抽稀 —— 那是改形状，不是去抖。模板本来就是"按同样步长录下来的"，再抽一次只会把折点抹掉。

### 四、验证

同一条 `--gesture-probe`，修后：

```
合计：162/162 次认出了自己（100%）
```

「最大化」那条在 3px 抖动下：**手绘折点 9 → 2，分数 0.126 → 0.000**。

撞车表（互相认成别人的那几条）没有新增，仍是三条先天同形的：
`新建≈新建`、`添加滴答清单任务≈搜索书签`、`后退≈backspace`。

新增 `TestCollectStep` 自检（`SelfTest.Gestures.Margin.cs`）：步长常量是 32；201 点直线抽成
6~9 点；首尾点保留；相邻保留点间距 ≥32；步长 0 / 少于 3 点 / 空输入原样返回；
端到端 ±3px 白噪声下折点 ≤3（修前 9）、距离 <0.05（修前 0.126）；画大 60% 仍命中。

顺带把 `SelfTest.HoldDrag.cs` 里「抓右边框中段竖着拖」那条失败查清楚了 —— 它一开始看着像
"落地层读太早"（`SetWindowPos` 投给窗口线程，最后一帧晚到），加了"等稳定再读"照样红，
稳定下来就是 436。**它不是测试的问题，是上面第五节那个产品缺陷**。断言保持"挪完立刻读"
（它本来打的就是正确的层），只留一次 +80ms 复读和状态回显，给下次红的时候省一轮排查。

全量 `--selftest`：**8529/0**。`--only=HoldDrag` 单跑 **240/0**。

### 五、顺带抓到的真 bug：吸附关不掉

追那条"宽度自己长 16px"的时候，把拖拽的几何输入打印出来，看到一行：

```
Resize几何 pt=680,410 track=260,240 420x320 edge=Right/Center off=4,400 snap=3/20 → 260,240 436x320
```

`snap=3` —— 可是这一段前面明明已经把 `AutoSnap` 写成 0 了。原因是起拖那一步：

```csharp
// 改之前（AltDragSink 的 BeginDrag）
if (_snap == 0)
{
    _snap = cfg.AutoSnap;      // ← 只有当前档位是 0 才从配置取
}
```

这条 `if` 的本意只有一件事：空格在拖动中把吸附临时关掉（`_snap = 0`），下一次拖动要能恢复。
但它把**设置里改档位**也一起挡住了 —— 只要 `_snap` 曾经是 3（上一次拖动开着吸附，
或者按过一次 Shift），之后无论 `AutoSnap` 改成几都不生效。用户看到的就是
**「吸附关不掉」**：设置里已经写了"关闭"，拖窗口还是会被吸到别的窗口/屏幕边上。

改成每次起拖都按「当前配置 + Shift 是不是真按着」重算：

```csharp
_snap = _shift ? 3 : cfg.AutoSnap;
```

Shift 按着起拖照样拉满（`hooks.c:958-963` 就是无条件设 3）；空格的作用范围本来就只是
"这一次拖动"，下一次起拖从配置重算正是它要的。

回归断言三条（`--only=HoldDrag`）：配置改成 0 之后下一次起拖 `snap` 必须是 0；
Shift 按着起拖、配置是 0 时仍要是 3；松开 Shift 回到配置值。

### 六、还没动的

- **角落/边缘手势要抬手才生效**：v1.7.116 只做了"认得出"，"不用抬手"那半还在上游那边
  （离开角落即执行 `A/K.cs:491-512`、沿边再走一步 `A/K.cs:514-537`）。
- **静音**（贴边 + 中键）、**新建**（右键 + 左键）两条上游手势仍缺触发方式：
  前者要"贴边 + 按键"，现有只有 `edgewheel`；后者是纯组合键、没有笔画路径。

## v1.7.117 — 按住右键停一下，菜单现在**不用松手**就出来了

### 一、现场

用户 2026-12-08 勾的四类差别里的第三条：

> 按住右键停一下，右键菜单不自己出来

WG2 里按住右键、停一下、再稍微动一点，菜单**在手指还按着的时候**就弹出来了；
我们这边要等松手。差的就是这半秒的时机。

### 二、根因：补发挂在"抬起"上

「判拖拽」这条闸（G6，v1.7.106）本身是对的：按下之后过了 `StartDragTimeoutMs`
才越过起手门限，说明用户是在拖东西、不是在画手势，于是取消手势并把这一次点击还回去。
问题在**还的时机**：

```csharp
// 改之前（GestureService.OnPoll 的 drag-timeout 分支）
ResetActive();
Interlocked.Exchange(ref _swallowUpVk, dragVk);
Interlocked.Exchange(ref _replayClickOnUpVk, dragVk);   // ← 要等抬起才补发
return;
```

上游不是这么做的。`B/d.cs:267-269` 判出超时后直接调 `A()`，而 `A()` 是
`B/d.cs:101` 那条**抬起收尾**路径 —— 也就是说它把"超时"当成"抬起"来处理，
补发在里面立刻发生。物理按键还按着，但系统已经收到了一次完整的 Down+Up，
菜单于是当场弹出来。

### 三、改了什么

**1. 补发改到超时当场**（`GestureService.OnPoll`）

```csharp
if (IsDragTimeout(_vk, dragTimeout, now - _activeSince))
{
    int dragVk = _vk;
    ResetActive();
    Interlocked.Exchange(ref _swallowUpVk, dragVk);   // 随后的真实抬起配对吞掉
    QueueReplayTap(dragVk, countAsTap: false);        // ← 当场补发（线程池，Down→40ms→Up）
    return;
}
```

`QueueReplayTap` 本来就是所有"按下吞了、没成手势"分支的统一入口
（起始超时 / 分段过多 / 抬手丢了 / 全屏中止），按下与抬起之间留 40ms，
坐标只取一次 —— 直接复用，不新开一条补发路径。

**2. 侧键 X1/X2 的 500ms 下限**（`DragLimitFor`）

上游 `B/d.cs:237-244` 对侧键取 `Math.Max(500, num)`：侧键在浏览器/资源管理器里
就是"前进/后退"，判错一次跳一页。照抄。

**3. 导入器开始写 `StartDragTimeout`**（`WGesturesPrefs.Apply`）

v1.7.115 时这一项是**故意跳过**的，理由写在代码注释里：那时候补发在松手时，
照搬 500 只会变成"手势被取消、菜单还要等松手"，比不写更糟。现在时机对齐了，
可以照搬本机 WG2 的 500。

**4. 判定抽成纯函数**（`DragLimitFor` / `IsDragTimeout`）

照 `StrokeExpired` 的先例：能直接喂值的就别在自检里造一个 GestureService。

### 四、验证

`--selftest --only=DragTimeout` **20/0**（新增 14 条断言）：

- 0 = 关闭，门限也是 0；
- 500ms 门限：400ms 不算、正好 500ms 不算（严格 `>`）、501ms 算；
- 侧键 X1/X2 在 250ms 配置下被抬到 500ms（300ms 不算、600ms 算）；
- 右键/左键不受这条下限影响；配置 800 时侧键保持 800；
- 导入 `{"StartDragTimeout":500}` → 设置里真的变成 500，且不再进「跳过」清单。

`--only=WgPrefs` **23/0**（改写了原来那条"只报告、不写入"的断言）。

### 五、要用户做一步

这项只在**重新导入一次 WGestures 配置**后才生效（或者在手势页把「判拖拽门限」手填 500）。
导入是幂等的：手势不会重复，只有设置项会跟着 WG2 走。

### 六、还没动的

- **有些手势画了不认（右键往下那一簇）**：剩下 16 条 2/3，根因是模板先天稀疏
  （2~3 点）vs 手绘 25~39 点，点数差 13 倍 —— `WgStroke.DistanceTo` 的"点数比 >10 即 +∞"
  与上游同款，所以不能靠放宽这条修，得看上游怎么让两边可比。
- **角落/边缘手势要抬手才生效**：v1.7.116 只做了"认得出"（起手约束），
  "不用抬手"那半还在上游那边 —— 离开角落即执行（`A/K.cs:491-512`）、
  沿边再走一步（`A/K.cs:514-537`）两条路径都还没搬。
- **静音**（贴边 + 中键）、**新建**（右键 + 左键）两条上游手势仍缺触发方式。

## v1.7.116 — 「先甩到边上再画」那一步，导入时被丢了

### 一、现场

v1.7.115 把外观对上了。用户 2026-12-08 在"最明显的是哪一种不一样"里把四类全勾了，
总评是「落实到体验上，感觉有很多地方都不一样」。这一版处理**角落/边缘**那一族：

> 角落/边缘手势要抬手才生效

### 二、找到的差别：`MoveToEdgeCorner` 这一步从来没写进模型

WG2 的手势是**步序列**：`MoveToEdgeCorner` + `KeyDown` + `Stroke`。
我们的导入器只把最后的 `Stroke` 取出来当普通笔画，**前面"到边上"那一步直接丢了** ——
因为 `MouseGesture` 里压根没有存它的地方（`Edge` 只对 `edgewheel` 有意义）。

丢的后果，逐条对照 `gestures.json`：

| 手势 | WG2 原义 | 导入后 | 后果 |
|---|---|---|---|
| 休眠 | 左边缘 + 右键 + `↓→` | 全局笔画 `↓→` | 和「关闭」（就是 `↓→`）**形状完全一样** |
| 任务管理器 | 上边缘 + `↑↓↑↓`，**认出来就执行** | 全局笔画 `↑↓↑↓` | 任何地方画都触发，还得抬手 |
| 静音 | 左边缘 + 中键 | **整条丢失** | 被当成"只写了起始键"跳过 |
| 新建 | 右键 + 左键（点一下） | **整条丢失** | 没有笔画，走不到任何分支 |

`--gesture-probe` 的实测把第一条钉死了：

```
关闭　≈　休眠　距离 0.0000        ← 撞车表里唯一一条"完全一样"
休眠（模板 3 点） → 1/3            ← 手抖 0.5px 认成了 关闭
关闭（模板 3 点） → 1/3            ← 手抖 1.5px 认成了 休眠
```

两条各 1/3，互相认成对方 —— 这就是"画了不认"里最典型的那个。

### 三、改了什么

**1. 模型里加起手位置**（`GestureModels.cs`）

```csharp
public int StartEdge { get; set; }      // 1 上 2 右 3 下 4 左，0 = 不限
public int StartCorner { get; set; }    // 1 左上 2 右上 3 左下 4 右下，0 = 不限
public bool HasStartConstraint => StartEdge != 0 || StartCorner != 0;
```

`Clone` / `CopyFrom` 都带上了 —— 少一个字段，"编辑器里保存一次就把约束抹掉"这种坑
要等到用户报障才会发现。

**2. 一个点落在哪个边角上**（`Wg2EdgeTrack.ZoneOf`）

`Update` 是给"指针在动"用的（有状态、带 16/20px 迟滞）。识别是**事后**算的，
再喂一次会搞乱真实的边角状态，所以另给一个**纯函数**，判定规则与 `Check` 的进入分支逐条一致：
6px 内算到了、两个垂直方向都 6px 内算角、离垂直边不到 100px 的地方**不算边**（角的地盘）。

**3. 模板变两步，识别按起手位置分层**

- `GestureEngine.EntryFor`：带约束的模板是 `[角步, 笔画]` 两步；不带约束还是单步。
- `Fingerprint` 把两个新字段混进去 —— 漏了它，改约束不会重建模板。
- `PickStroke` 的分桶从 2 轮变 4 轮：

  ```
  应用专属+约束对上 → 全局+约束对上 → 应用专属无约束 → 全局无约束 → 通配
  ```

  于是：**左边缘起手画 ↓→ 是休眠，屏幕中间画 ↓→ 是关闭**，两边都和 WG2 一致。

**4. 导入器把两步都搬**（`WGesturesImporter`）

- `MoveToEdgeCorner` + `Stroke` → `StartEdge`/`StartCorner`；
- `ExecuteOnRecognize: true` → `Immediate`（只有笔画才搬，边角/滚轮本来就不用等松手）。

**5. `--gesture-probe` 跟着走同一份分层**

以前 probe 自己写了一遍"应用专属 → 全局"，现在直接转发 `GestureService.MatchLayered`。
诊断逻辑和运行期一漂开，报出来的"撞车"就是运行期根本不会发生的事 —— 比不诊断更误导。

### 四、验证

`--gesture-probe` 前后（同一套 56 条笔画手势、同一组抖动）：

| | v1.7.115 | v1.7.116 |
|---|---|---|
| 合计认出自己 | 149/168（88%） | **152/168（90%）** |
| 休眠 | 1/3 | **3/3** |
| 关闭 | 1/3 | **2/3** |
| 撞车表里的「关闭 ≈ 休眠」 | 距离 0.0000 | **已消失** |

自检新增 `TestStartConstraint`（30 条断言，36/0 全过），钉住：
位置判得对（含"离角 50px 不算边"）、位置不同就不可比、分层分得出胜负、
导入器真的把 `StartEdge`/`Immediate` 写进去了。

### 五、还没动的

1. **静音（左边缘 + 中键）、新建（右键 + 左键）** —— 这两种触发方式我们没有对应的
   `Kind`（"贴边 + 按键"、"只有组合键没有笔画"）。要补得新增触发路径 + 界面 + 自检，
   不是这一版的量。
2. **手抖 3px 那一族（16 条 2/3）** —— 失败原因全是"距离超阈"或"点数差 13 倍不可比"。
   根子是我们的模板先天稀疏（WG2 的 JSON 只存起终点，2~3 点），手绘侧却会抖出 25~39 点。
   要修得让模板侧也走同一条加密路径，牵动所有手势的距离刻度，得单独一版对着 probe 调。
3. **判拖拽超时**（按住右键停一下，菜单不自己出来）—— 见 v1.7.115 的说明：
   WG2 是"超时那一刻当场还键"，我们的补发在松手时。要改的是那条路径的时机，不只是一个数字。

---



### 一、现场

> 其实我希望你能够模拟一下 wgesture2 模拟使用一下这个软件，然后再对比一下 input plus 的使用，
> 我感觉两者在使用上存在一些差别，最好能够在使用上能够对齐。

按这个要求把两边都摊开对了一遍：本机装着 WGestures 2.9.1（`C:\Program Files\WGestures 2`），
配置在 `%APPDATA%\WGestures2\2.9.1\`，**74 条手势、11 条角落/边缘触发**；
反编译源码在 `D:\Local AI\_归档\WGestures 2\src`，逐行核对过。

### 二、找到的差别

**1. 手势本身没差多少** —— 对照表（`docs/GESTURE-WG2-PARITY.md`）里那些项基本都对齐了，
连"点数差 10 倍就不可比"这条也确认过是上游原文（`A/P.cs:307-316`，比的是**原始点数**，
`B()` 返回的是一点一条记录），不是我们移植错。

**2. 真正没搬的是「外观与收尾节奏」** —— `WGesturesImporter` 只读 `gestures.json`，
**从来不读 `prefs.json`**。于是手势是同一套，看着、收着都不像：

| 项 | 你的 WG2 实际值 | 我们原来的默认 |
|---|---|---|
| 轨迹色 `PathColorRecognized` | `#35B3FFFF`（半透明青） | `#FF5900FF`（不透明橙红） |
| 轨迹粗细 `PathLineWidth` | **1.73** | 2.0 |
| 名称框位置 `GestureNamePos` | **0.17** | 0.25 |
| 执行后淡出 `FadeOutExecuted` | **关**（250ms 平滑淡出） | 开（瞬消） |
| 已执行名称色 `LabelColorExecuted` | `#20D678E6` | `#FF5900FF` |
| 名称框描边 `LabelBorderWidth` | 1.0 | 1（本来就一样） |

线更粗、颜色更艳、标签更低、执行后"啪"一下没了 —— 这几项叠起来就是"用起来不一样"。

**3. 顺手核出的第二件事**：`gesture-probe.txt`（2026-12-03 那次）里，
56 条笔画手势只有 **113/168 = 67%** 能认出自己，其中 `粘贴`/`系统设置`/`刷新`/`后退` 是 0/3。
根因是 4 条同形撞车（右键 ↓ 一簇），因为导入时把 WG2 的**尾步**（`KeyUp` / 中键）
丢掉了，本可区分的手势变成了三条一模一样的形状。这一条**本版没动**（见第五节）。

### 三、改了什么

**1. 新增 `Core/Gestures/WGesturesPrefs.cs`** —— 读 `prefs.json`，只认会改变手感的项：
颜色 4 个、尺寸 4 个、开关 4 个、数值 2 个。规则三条：
- 文件里**没写**的键不碰（落到我们自己的默认值上，绝不拿默认值覆盖用户调过的设置）；
- **越界/坏值当没写**（线宽只认 1~4、位置只认 0~1、颜色必须是 `#RRGGBB[AA]`）；
- 每次改动都留痕（`旧值 → 新值`），报告落在 `数据目录\gesture-prefs.txt`。

**2. 两处自动搬**：`--gesture-import` 整表导入时顺带读同目录/压缩包里的 `prefs.json`；
首次自动导入（手势表为空时的迁入）也会搬一次并写进 `app.log`。

**3. 新开关 `--gesture-prefs <路径> [--dry]`** —— **只搬外观，一条手势都不动**。
手势表是用户一条条调出来的，为了改个线宽去整表重导，风险和收益不成比例。
路径可以是 `prefs.json`、含它的目录、或者 `.wg28bw` 备份包。

**4. 有一项故意不写：`StartDragTimeout`（判拖拽门限）**。
WG2 的语义是"按住超过 500ms 没动 → 当场把按键还给你"，菜单在**按着的时候**就弹出来
（`B/d.cs:237-250`）。我们这条路径只在**抬起时**补发点击 —— 照搬数字的结果是
"手势被取消，菜单却还要等松手"，只添堵不对齐。所以它只出现在报告的「跳过」里。
要真正对齐，得让超时那一刻就补发，那是另一件事。

### 四、验证

- 新增 18 条断言（`TestWgPrefs`）：真实 prefs 的每一项映射、幂等（第二次应用 0 改动）、
  没写的键不覆盖用户值（线宽 3.25 / 位置 0.6 保住）、越界与坏值全部忽略、
  空对象不产生改动、导入流程里确实有「找 prefs.json」这一步、判拖拽只报告不写入。
- 全量自检 **8480 / 0**（1.7.114 是 8459 / 0）。
- 用真机 prefs 演练（`--dry`）：认出 14 项，实际改动 6 项、跳过 1 项。

### 五、还没动的（如实记录）

**同形撞车那一族**（`粘贴` / `粘贴并 Enter` / `刷新` / `系统设置` 全是右键 ↓）：
WG2 靠**尾步**区分它们 —— `粘贴` 是 `[按下, 笔画]`（画完即执行），
`粘贴并 Enter` 是 `[按下, 笔画, 松开]`（松手才执行），`系统设置` 是 `[按下, 笔画, 中键]`。
我们的导入器把尾步丢了，三条变一条。要修得让"步序列"进识别（含松手这一步），
牵动 `PickSteps` 与会话生命周期，**单独一版做**，不在这一版里顺手改。

## v1.7.114 — 「划完手势之后鼠标失灵一阵子」：吞掉的抬起配错了对

### 一、现场

> 划完手势之后有一段时间鼠标会失灵，这是不是你导致的一个 bug？

先摆证据（`--export-log` 明文日志 + `%TEMP%\inputplus-gesture.log`，19:33:31 启动的那次会话）：

- **没有**一条「钩子回调耗时」告警（>30ms 才记），也**没有**一次「鼠标钩子 1 秒 0 个事件 → 重装」；
- 19:35:28 那一笔「↗ 最大化」是**识别即执行**：动作在手指还按着时就做完了，抬起被配对吞掉；
- 19:33:50 的滚轮注入、19:35:31 的选区捕获都正常 —— 输入链路没被堵。

所以不是"卡"，也不是钩子被摘。**是按键状态没配对**：某一拍我们吞掉了按下，
它的抬起却没被我们吞回去，于是前台程序一直以为那颗键还按着 ——
右键菜单不弹、拖着的东西粘在光标上、点什么都没反应，直到下一次按下把它顶回来。
用户嘴里的"失灵一阵子"，在系统看来就是"某个键卡在按下态"。

### 二、两处能造成"按下没有对着抬起"的地方

**1. 抬起配对标记没有到期条件（`GestureService._swallowUpVk`）**

它只在被那一次抬起消费时清零。一旦那次抬起丢了（钩子被重装、锁屏/安全桌面、
回调抢不到状态锁而放行、事件被别的钩子吃掉），标记就一直挂着，
去吞**后来某一次普通点击的抬起** —— 而那一次点击的按下是放行的。
这一下就把"按下+抬起"拆成了两半，前台程序从此卡在按下态。

判据其实早就有，只是没用在它身上：`OnButtonCore` 里 `_active` 那条写着
"同一颗鼠标键在还没收笔时又按下，只可能是上一笔的抬起丢了 —— 直接收干净重来"。
`_swallowUpVk` 与它是同一件事，现在也照这条办：**同一颗键再次按下 = 上一拍的抬起丢了，
配对标记当场作废**。换一颗键（按住右键补左键这种组合手势）不作废 —— 主键的抬起还该吞。

**2. 补发的点击，按下与抬起各取了一次光标（`InputSender.TapMouseWithHold`）**

`SendInput` 的按键消息发给"消息到达那一刻光标下的窗口"。两条事件之间隔了 40ms，
各自 `GetCursorPos` 取坐标：光标只要挪过一条窗口边（贴边点、窗口动画、刚被切成前台），
抬起就落到**另一个**窗口上 —— 前一个窗口收到按下、永远等不到抬起。
现在坐标只取一次，两条事件共用同一个点（上游 WGestures 2 的补发也是这么发的）。

### 三、验证

- 新增 8 条断言：`DropStaleUpSwallow` 四个格子（同键/异键/无标记）、
  以及三条"接线必须真的在"（按下入口调用它、补发只取一次坐标、
  按下与抬起各发一条、老的双取坐标函数不许回来）。
- `--only=Gesture` **481 / 0**；全量 **8459 / 0**。

### 四、还没解释的部分（诚实记录）

日志里没有直接抓到"标记残留 → 下一次点击被吃掉"的那一拍（诊断行 `~~ 上一拍的抬起丢了：
抬起配对标记当场作废` 是本版才加的，**下次复现时它会在
`%TEMP%\inputplus-attach-diag.log` 里留下一条**）。
如果下个版本还出现"失灵"，请把这两份日志连同"失灵时鼠标是完全不动还是点了没反应"一起给我 ——
前者指向驱动/系统层，后者才在这条链路上。

## v1.7.113 — 识别之后轨迹真的换色了（补上 v1.7.112 漏掉的接线）

### 一、现场

> 如果未识别的是灰色，那么识别之后呢？识别之后颜色会更改，但是现在识别之后的颜色没有做更改，
> 在上游是有这个逻辑的。

v1.7.112 把「起手」改回灰（对齐 `PathColorNormal`），但换色的调用点只剩 `SettleOverlay` 那一处，
而它紧接着 `keepTrail:false` 把轨迹同帧清空。结果：**起手灰、收笔还是灰，颜色一次都没变**，
屏上唯一的变化是名称框底色。用户看到的就是"识别之后颜色没有更改"。

### 二、根因：换色跑在了"看不见的那一拍"

上游 `A/T.cs:506` 的 `A_f.A_f3.A(gestureIntent != null ? c() : C())` 在**每一次识别事件**里跑
（`A/m.cs` 的识别主循环 `A_f5?.Invoke((gestureIntent3, value2, false))`），所以是
"画的过程中、认出来的那一刻"换色；意图丢了还会退回 `C()`。

我们 2026-12-04 把这一行从预览路径里删了，理由是「`PickStroke` 只要够 30px 就一定给出最像的那一条」。
**这个前提是错的**：`GestureEngine.Match` 要同时满足"距离 ≤ 阈值"和"与次佳差距 > `WgTieMargin`"，
超了直接 `return (null, 1)`。所以预览出名字 ⟺ 真的认出来了，与上游同一套刻度。
那条注释把"通配 `*` 的兜底"当成了普遍行为。

### 三、改了什么

**1. 预览阶段换色（`GestureService.ApplyPreviewTitle`）**

| 时机 | 行为 |
|---|---|
| 画到阈值之前 | 灰（`Begin` 铺 `PathColorNormal`） |
| 认出来的那一刻 | 换 `PathColorRecognized`（分键色优先），整条线一起换 |
| 继续画到不像了 | 名字撤掉，颜色退回灰（上游同样会退） |
| 松手结算 | 名称框换「已执行」配色，轨迹同帧清空 |

决策抽成纯函数 `ClassifyPreviewTitle(title, previous)` → `Ignore / Show / RevertToPending`，
落地抽成 `ApplyPreviewStep(overlay, step, title, showName, px, py)`。
抽出来是为了**能被测到** —— 这一行删过两次（2026-12-04 删、v1.7.112 忘补），
两次都没人测到这条接线。

**2. 名字的显隐不再跟换色绑在一起**

`showName = ShowGestureName && !gesture.HideLabel`，只挡名称框。上游换色那行在
`if (A_f.D() && ...)` 外面，关掉名称照样换色；名字才受两道闸。此前我们只在
`SettleOverlay` 里认这两道闸，画的过程中无论设置如何都会弹名字。

**3. 自检**（`SelfTest.Gestures.cs`，新增 11 条）

- `ClassifyPreviewTitle` 五个格子：无→有 = Show、换成另一条 = Show、没变 = Ignore、
  有→无 = RevertToPending、一直无 = Ignore；
- 真覆盖层上量颜色：起手灰 → `Show` 后是配置的正红 → `RevertToPending` 后回到灰；
- 关掉名称时：颜色照样换、名称框 `Visibility` 是 `Collapsed`。

为此给覆盖层加了 `LabelVisibleForTest`（只读可见性，`LabelTextForTest` 读不出这个）。

### 四、验证

Debug 形态：

- `--selftest --only=Gesture`：**473 / 0**（462 + 11 条新增）
- 全量 `--selftest`：**8451 / 0**

发布形态（`dist/1.7.113/InputPlus.exe`，19,571,751 B，FileVersion 1.7.113）：

- 全量 `--selftest`：**8452 / 0**

多出来的那 1 条是"发布形态"专项探测（Debug 下跳过），两侧都是 0 失败。

### 五、与上游的关系

v1.7.112 那次对照表里「轨迹配色 ✅」其实是**登记早了**：`Begin` 对、`MarkRecognized` 有，
但调用点在看不见的那一拍。这一版才真的补齐。仍然保留的唯一偏离还是未识别提示 250ms（D15-05）。

## v1.7.112 — 鼠标手势全量对齐上游 WGestures 2

### 一、要求

> 各个方面我都想跟上游项目一致，好好修一修。

不是修某个 bug，是拿上游当基准逐项对照。基准取 `full/Resources/prefs.json` +
反编译源码，**不看字段初值**（v1.7.7 的教训：`FadeOutExecuted` 初值 false、出厂 prefs 是 true）。

### 二、四项确认（都是用户自己提过的增强，逐条问过）

| 项 | 上游 | 处理 |
|---|---|---|
| 未识别提示 | 同帧透明、一个字不留 | **保留**「灰轨迹 + 未识别」250ms（v1.7.17 的诉求） |
| 立即执行按住 | 识别即收 | **退回上游** |
| 轨迹配色 | 起手灰 → 识别紫 | **退回上游** |
| 名称框最小尺寸 120×52 | 没有 | **删掉**，完全照上游 |

### 三、改了什么

**1. 名称框外观**（`GestureOverlayWindow.xaml` / `.xaml.cs`、`GestureOptionsView.xaml`）

| 项 | 改前 | 改后（= 上游 `GestureLabelView.xaml`） |
|---|---|---|
| 圆角 | `Radius.All` = 12 | **16** |
| 投影 | `BlurRadius 16 / Opacity 0.45` | **`BlurRadius 8 / Opacity 0.5 / Direction -90 / ShadowDepth 0`** |
| 文字阴影 | 多挂一圈 `8 / 0.55` 黑晕 | **删掉**（上游只给边框挂投影，字是干净的白） |
| 最小尺寸 | `120 × 52` | **删掉**（尺寸只由 Padding + 文字决定） |
| 文字截断 | `NoWrap` | 补 `TextTrimming="CharacterEllipsis"` |

⚠ 第一遍只改了 XAML，**没生效**：`ApplyLabelLook` 里有一行
`box.CornerRadius = new CornerRadius(ThemeMetrics.RadiusCard)`，运行时会覆盖 XAML。
现在圆角走 `LabelCornerRadius = 16`，投影也搬进 `ApplyLabelLook` ——
设置页预览（`LabelPreviewNormal/Executed`）跟着共用同一份。
预览的 XAML 里此前还各挂着一份 `16 / 0.45`，正是因为各写一份，改一处另一处就漏了。

**2. 淡出四格**（`FadeOutTiming`）

上游 `A/T.cs` 两处**本来就不对称**，照抄这份不对称：

| `FadeOutExecuted` | 立即执行（`:519`） | 松手执行（`:540`） |
|---|---|---|
| `true`（出厂） | 停 100ms / 淡 1ms | 停 100ms / 淡 1ms |
| `false` | 停 250ms / 淡 250ms | 停 **50ms** / 淡 250ms |

**3. 删掉「立即执行后按住不收」（推翻 v1.7.11）**

`ImmediateHit` 改成执行完就地 `SettleOverlay(immediate: true)`，整条链一起删：

- 字段 `_immediateHoldVk` / `_immediateHoldGesture` / `_immediateHoldX,Y` / `_immediateHoldAt`
- `CompleteImmediateHold`、`ExpireImmediateHold`、`ImmediateHoldExpired`
- `HideOverlay` 里"排期收起一律不受理"那道门
- `OnOverlayGuard` 里那一支

**保留两样**：`_swallowUpVk`（抬起必须吞，否则前台收到一个没有配对的 MouseUp）、
`GestureHoldLimitMs = 8000`（现在只对**还在跟踪**的笔画生效，停手 8 秒 = 抬手丢了）。

**4. 轨迹两色模型（推翻 2026-12-04 晚的 T6）**

`Begin` 铺 `NormalColor()`（PathColorNormal，出厂 `#00000030` 灰），
`MarkRecognized()` 才换 `MainColor()`（PathColorRecognized，分键优先）。

T6 当时把起手挪到配置色，理由是"配置的颜色只闪一帧看不见"——而它只闪一帧，
**正是因为**当时也只在结算那一拍才变色。现在识别到就换，长手势有一整段是配置色。

**5. 删掉 `HitLabelLingerMs`**

`GestureService.HitLabelLingerMs = 250` 从来没被 `SettleOverlay` 读过
（那条路走 `HideOverlayFading` → `HoldOverlay(600)`），但自检一直在给它打包票 ——
等于"真实行为（100/1）一条断言没有，没人用的数字倒有断言"。
删掉，断言改成 `FadeOutTiming` 四格 + 真建一个覆盖层问 `FadeOutLabel()` 的返回值。

### 四、验证

Debug 形态：

- `--selftest --only=Gesture`：**462 / 0**
- 全量 `--selftest`：**8438 / 1**；唯一失败是「按住拖拽：抓右边框中段竖着拖不改高度」
  （宽度 429 vs 420），`--only=Drag` 单跑 **237 / 0**，第二次全量 **8440 / 0** ——
  全量跑时的偶发（flaky），不是回归。

发布形态（`dist/1.7.112/InputPlus.exe`，19,567,655 B，FileVersion 1.7.112）：

- `--selftest --only=Gesture`：**462 / 0**
- 全量 `--selftest`：**8440 / 0**

即打包后的产物与 Debug 行为一致，没有「只在发布剪裁下才炸」的分支。

### 五、与上游仍然不同的一处

未识别提示：上游同帧透明、不留字，我们保留「灰轨迹 + 未识别」250ms。
这是 v1.7.17 用户明确要求的（不加就分不清"没认出来"和"根本没触发"），
2026-12-08 确认时他也选了保留。见 `DECISIONS.md` D15-05。

## v1.7.111 — 写入一次之后浮层不再消失

### 一、现场

> 当前有 bug 啊，就是那个浮条使用一次之后它要消失了，除非我把文件名的这个编辑框点击一下，
> 它才会再次弹出来。

「用一次」= 搜索 → 选中 → Enter 写入。写入成功之后浮条就没了，而对话框还开着；
再想用它，只能先用鼠标点一下对话框里的「文件名」编辑框 —— 点完它才自己冒出来。

### 二、根因：收起来之后再没有谁能把它拉回来

`FileDialogBarService.AfterSubmit` 的成功分支是写死的：

```csharp
HideBar("回填成功");
```

问题不在"收起"这个动作，在于**收起之后没有任何东西会再显示它**。浮层的三条重显示路径
全都挂在"前台事件"上：

| 路径 | 触发条件 |
|---|---|
| `OnForegroundChanged` | 收到新的 `EVENT_SYSTEM_FOREGROUND` |
| `ScheduleAppearRetry` | 对话框"出现"时排的 120ms × 6 |
| `StartReShowTimer` | 从"前台离开对话框"那一支里排的 |

而回填恰好发生在**对话框就是前台**的时刻。收起浮层既没换前台、也没换焦点，
系统当然不会发前台事件 → 三条路一条都进不去 → 浮层一直不回来。
用户点一下「文件名」编辑框，对话框重新激活，这一下凑出了一个前台事件，它才跟着弹回来。

对照 `AfterNavigate`：那条路一直是「只有对话框真的没了才收」，提交是唯一的例外。

### 三、改法：该留的地方别收

* `AfterSubmit` 成功分支改成 `if (!KeepBarAfterSubmit(IsWindow(info.Hwnd)))` ——
  **只有对话框已经关闭才收起**，还开着就留着。
* 状态行写「已写入：文件名」，4 秒后自动让位给快捷键提示（复用 `ScheduleStatusClear`）。
* 新增 `FileDialogBarWindow.GiveKeyboardBack()`：把键盘**还给对话框**，浮层留着。
  撤直通钩子（它 `return 1` 吞键）、停焦点看守、退回 `WS_EX_NOACTIVATE`、
  `SetForegroundWindow(对话框)`；但不隐藏窗口、不清输入框、不解绑 owner。
  为什么必须换手：浮层留着却还吃着键盘的话，用户下一步点「打开 / 保存」、按方向键，
  键全落进浮层输入框 —— 那是同一个坑的另一个方向。

不改的方案：`HideBar` 之后延迟再 `ShowBar`。那等于「收了又自己弹出来」，
跟用户按 Esc 的意图冲突，也会让每次写入闪一下。**要留就一开始别收。**

### 四、钉进自检

新增 `TestDialogBarSubmitKeepsBar`：

* `KeepBarAfterSubmit(true)` 为真、`(false)` 为假 —— 语义是「看对话框活没活着」，不是「提交完了」；
* 真实窗口上 `ShowFor` → `SetQuery("报告")` → `GiveKeyboardBack()` 之后：
  浮层 `IsOpen` 仍为真、`KeyboardTaken` 与 `UsingKeyboardHook` 都归零、关键词还在。

### 五、验证

* `--only=FileDialog` **155 通过 / 0 失败**（含新增 5 条）
* `--selftest` 全量 **8430 通过 / 0 失败 / 1 跳过**

---

## v1.7.110 — Qbar 去掉左侧那根竖线，结果行圆角改成跟弹窗一致

### 本版内容

用户两句话，都是 Qbar 结果行的样子：

> 显示的文件如果被选中，它就会有一个蓝色的背景，同时这一条最前面还会有一个竖着的……
> 前面的这一根竖线是没有必要的，不仅不能够加深美观，相反会让人看起来不舒服。
> 而且这个圆角跟 Qbar 弹窗的圆角不一致，这点要修复一下。

### 一、竖条：删掉

那根 3 DIP 的竖条是 T4（2026-12-04）刻意加的：行底色是半透明的，垫在文字下面，
加深它会把文字对比度拉低，所以当时把"哪一行被选中"的信息挪到了竖条上。理由成立，
但**观感不成立** —— 它多出来一个部件，还让左内边距看起来只有 7（条 3 + 文字 10），
右边是 10，整行文字视觉上偏右。

现在整行底色是唯一的状态表达（`Brush.QbarRowHover` / `Brush.QbarRowSelected`），
竖条连同它的两个颜色资源、以及液态磨砂下按玻璃明暗给它换色的那套窗口级覆盖一起删了
（没有竖条，那两档颜色就是死代码）。

### 二、圆角：行比弹窗还圆

行用的是 `Radius.All` = 12，弹窗（`QbarWindow` 的 `Panel`/`TintFill`）是 8 ——
行贴着弹窗内壁，比弹窗还圆的时候，最上/最下一行的弧会顶出弹窗轮廓。

新增 `Radius.Qbar` = 8，**弹窗和结果行共用这一个资源**，以后调圆角只改一处。
为什么是 8 而不是 `Radius.All`：弹窗外形要跟 DWM 的原生圆角对齐
（C# 侧 `ThemeMetrics.NativeRadius = 8`，原生只有 8/4/0 三档），玻璃层的圆角才和它咬得上。

### 三、把这两条钉进自检

新增 `TestQbarRowChrome`：运行时把 `QbarRow` 模板真的实例化出来，检查

* 模板里**没有** 3 DIP 宽、左对齐的 `Border`（按形状找，不按名字找 —— 换个名字加回来也能抓住）；
* 底色块的 `CornerRadius` 取自 `Radius.Qbar`，且 `Radius.Qbar == 8`。

理由很直接：竖条是"上一个版本刻意加的"，只写在注释里迟早被人按 T4 的理由加回来。

### 四、验证

* `--only=QbarRow` **11 通过 / 0 失败**（含新增 6 条）
* `--only=FileDialog` 150 通过 / 0 失败
* `--selftest` 全量 **8424 通过 / 0 失败 / 1 跳过**（1.7.109 是 8419，+5 就是这组外观断言）

---

## v1.7.109 — 判据还差一半：`hwndFocus` 是我们，前台队列却不是

### 一、判据只查了一半

1.7.108 把判据从"我是不是前台"换成"焦点在不在我这里"，但**只查了 `hwndFocus`**。
这还留着一个同样类型的假成功：

* `SetForegroundWindow` 被前台锁挡住（返回 false，不抛异常）时；
* 我们仍然 `SetActiveWindow` + `SetFocus` 成功 —— 因为这是我们自己线程建的窗口；
* 于是 `GetGUIThreadInfo(本线程).hwndFocus == 浮层`，判据判定"抢到了"；
* **可是输入队列不在前台，键盘根本不会送到我们这个队列** —— 字照样进「文件名」框。

换句话说：`SetFocus` 只改"本队列里谁收键"，改不了"键盘送到哪个队列"。
两个条件必须同时成立才算真的拿到键盘：

| 条件 | 判据 | 管什么 |
|---|---|---|
| ① | `GetForegroundWindow()` 的线程 == 本线程 | 键盘被送进**哪个**输入队列 |
| ② | `GetGUIThreadInfo(本线程).hwndFocus` 是浮层 | 队列里**谁**收键 |

`DialogFocusLadder.FocusIsOurs` 现在两条都查，缺一条就继续降级
（AttachThreadInput → AltTap → 键盘直通）。1.7.108 只查 ②，等于把"前台没抢到"
也判成成功 —— 和 1.7.107 是同一个错误的两个方向。

### 二、顺手补一处"抢了不还"

`HideBar()` 以前只 `Hide()`，不管前台。1.7.107 开始浮层会抢前台，于是按 Esc 关掉浮层后，
前台落到 z 序里的下一个窗口（自检里实测出现过 `GetForegroundWindow() == 0`），
用户接着在对话框里打字就打给了别的程序。现在隐藏时若确实抢过键盘，就
`SetForegroundWindow(_dialog)` 还回对话框 —— 它自己队列里的焦点仍在「文件名」框上，
前台一回去，键盘自然落回原处。

### 三、验证

* `--only=FileDialog` **150 通过 / 0 失败**。
* `--selftest` 全量 **8419 通过 / 0 失败 / 1 跳过**（首轮有一条
  「能取到前台窗口信息」偶发失败，正是上面那处"抢了不还"；补完连跑两轮都过）。
* 明文探针 `<数据目录>\bar-focus-probe.txt` 现在同时反映两条：
  `焦点在浮层=True`（含①的前台线程校验）`直通=False 原因=「三件套 + 焦点已复核」`。

---

## v1.7.108 — 判据错了：`GetForegroundWindow()` 是浮层，键盘焦点却在对话框

### 本版内容

1.7.107 把"自动显示也抢键盘"接上之后，用户实测还是不行：

> 浮层出现就接管键盘这个功能是打开的，但是为什么在文件对话框浮层出来的时候，
> 我打字它却不会落脚在文件对话框浮层，而是会在文件名这里。

按 1.7.107 的逻辑，`ShowFor` 只要报告 `Result.Foreground` 就算成功，而现场明文日志
（`%TEMP%\inputplus-dialog-bar.log`）里三次触发全是这一行：

```
浮层已显示：SetForegroundWindow（weixin.exe …）
```

**"成功"是假成功。** 本版改的是一句判据。

### 一、根因：把"我是前台"当成了"我有键盘"

`GetForegroundWindow()` 和键盘焦点是**两个不同的东西**。浮层是文件对话框的
owned window，`SetForegroundWindow(bar)` 经常只是把前台/激活带到 owner 链上：

* `GetForegroundWindow()` 返回浮层 —— 旧代码据此判定抢到了；
* 键盘焦点其实还在对话框线程的输入队列里，`hwndFocus` 仍是 `#32770` 下面的
  Edit 控件 —— 所以打出来的字一个不少地进了「文件名」框。

唯一可靠的判据是 `GetGUIThreadInfo(threadId).hwndFocus`，跨进程可读：

```csharp
internal static bool FocusIsOurs(nint barHwnd)
{
    nint focus = DialogNative.FocusOfThread(DialogNative.GetCurrentThreadId());
    if (focus == 0) return false;
    if (focus == barHwnd) return true;
    return DialogNative.GetAncestor(focus, 2 /* GA_ROOT */) == barHwnd;
}
```

### 二、改法

**1. 判据反转，每一级都要复核焦点。** `DialogFocusLadder` 的 `TryForeground` 换成
`TryForegroundAndFocus`：拿不到焦点这一级就不算成功，继续往下走。三级（前台 /
`AttachThreadInput` / `AltTap`）全败才落到临时键盘钩子。全败时的诊断文案带上
现场三要素，下次出问题不用猜：

```
三级都没拿到焦点（前台 0x… class=…，本线程焦点 0x…，前台线程 …）
```

**2. 三件套补齐。** 只做 `SetForegroundWindow` 会漏掉另外两半：

| 调用 | 管什么 |
|---|---|
| `SetForegroundWindow` | 全局前台窗口 |
| `SetActiveWindow` | **本线程**的激活窗口（浮层正是本线程建的，所以这一半能补） |
| `SetFocus` | 输入队列的焦点 |

`SetActiveWindow` 只对本线程创建的窗口生效 —— 这也是它以前被漏掉的原因，
但对浮层恰好有效。复核用 10ms × 8 拍轮询，避免和 WPF 的布局/激活抢时序。

**3. 焦点看守（`ArmFocusGuard`）。** 抢到之后 120ms × 8 拍（≈1 秒）盯着焦点：

* 被对话框顶回去 → 前两拍重抢一次；
* 还被顶 → 转键盘直通（临时 `WH_KEYBOARD_LL`，`return 1` 吞掉原按键，
  字由程序自己送进搜索框，不会再漏进文件名框，15s 无输入自动卸）；
* 用户已经开始打字（`QueryBox.Text.Length > 0`）或浮层关了 → 立刻停手。

**4. `InstallRedirect` 幂等。** 装第二个钩子会把第一个漏在系统里（没有变量指向它，
永远卸不掉）。补一行 `if (_redirect != null) return true;`。

### 三、验证

* `--only=FileDialog` **150 通过 / 0 失败**（1.7.107 是 149，+1 —— 新增的就是
  「焦点必须真的在浮层上」那条，也就是这次漏过去的那一格）。
* `--selftest` 全量 **8418 通过 / 0 失败 / 1 跳过**。总数比上一版少 1 是因为有
  按环境条件执行的项（索引是否已建、更新源是否可达等），不是删了断言；
  判据只看失败数为 0。
* 新增断言把这次的坑钉住：**"接管键盘后，焦点必须真的在浮层上，或者已经启用直通"** ——
  1.7.107 只断言了"要键盘时一定显示"和"要么接管要么给原因"，所以假成功能溜过去。
* 明文探针 `<数据目录>\bar-focus-probe.txt`：

```
shown=True open=True KeyboardTaken=True 焦点在浮层=True 直通=False
原因=「SetForegroundWindow + SetActiveWindow + SetFocus（焦点已复核）」
```

### 四、代价

多了一次 `GetGUIThreadInfo` 复核（微秒级）+ 最长 80ms 的轮询，只在浮层显示的那一下发生。
抢不到键盘时不再"假装成功"，状态栏会明说「没抢到键盘：点一下搜索栏就能打字」。

---

## v1.7.107 — 文件对话框浮层"打了字却进了对话框"：自动显示那条路径写死了"不抢焦点"

### 本版内容

用户报的是：浮层出来的时候，键盘打的字应该默认落进浮层。查下来是**能力没接上**，
不是焦点阶梯不灵 —— 阶梯本身有四级降级，但**自动显示那条路径从来没叫过它**。
顺着这条线还挖出一个真 bug：焦点阶梯第 2 级的 P/Invoke 一直指错 DLL，
也就是说"第 1 级抢不到就整条崩"，以前因为自动显示根本不抢焦点，所以几乎碰不到。

### 一、根因一：`takeKeyboard: false` 是写死的，热键那条路才是 `true`

自动显示走的是 `FileDialogBarService.AttachAndShow`，最后一行是：

```csharp
ShowBar(info, classification, takeKeyboard: false);   // ← 打开「另存为」走的就是这条
```

`ShowFor(..., takeKeyboard: false)` 的分支只做一件事：

```csharp
SetNoActivate(true);
detail = "只显示不抢焦点（点输入框即可打字）";
```

全仓给 `takeKeyboard: true` 的只有一处 —— 热键 `ToggleBar()`。于是：

* 对话框一出现 → 浮层带 `WS_EX_NOACTIVATE` 显示 → **键盘焦点还在下面那个对话框的「文件名」框**；
* 用户看到搜索栏就在眼前，直接打关键词 → 字符全进了对话框；
* 想搜文件，必须先**用鼠标点一下搜索栏**。

补显示的三条路也一样：`ScheduleAppearRetry` 的重试命中、`TryReShowOnce`、
`OnForegroundChanged` 里前台回到对话框时，原来都是 `takeKeyboard: false`。
**四条路全都不拿键盘**，所以"浮层在眼前但字不进来"不是偶发，是必然。

### 二、根因二：`DialogNative.GetCurrentThreadId` 绑在 `user32.dll`（应在 `kernel32.dll`）

写这条自检用例时它当场炸了：

```text
[FAIL] 浮层：抢键盘契约不抛异常
       → Unable to find an entry point named 'GetCurrentThreadId' in DLL 'user32.dll'.
```

P/Invoke 的入口点**只在调用那一刻**才解析，所以：

* 第 1 级 `SetForegroundWindow` 成功的机器上，永远看不出来；
* 第 1 级被前台锁挡住、走到第 2 级 `AttachThreadInput` 时 → 抛
  `EntryPointNotFoundException` → `ShowFor` 抛出 → 被 `ShowBar` 的 `catch` 吞掉 →
  **浮层直接不显示**，日志里只有一句"显示文件对话框浮层"。

这就是"这功能有时候有、有时候没有"的又一种成因。**如果只做本版的第一条改动、不修这条**，
等于把"搜不到"换成"浮层不出来" —— 新默认一上线就必然踩到，所以它必须同一个版本里修掉。

同一行错误还在 `ThreadKeyboardSender.SendCtrlChord` 里（`ThreadInput` 兜底通道）：
每次调用都在 `GetCurrentThreadId` 那一行炸掉，调用方一律当成"这条路不通"，
线程级注入等于从来没生效过。两处一起改成 `kernel32.dll`。

### 三、改法

1. 新增 `FileDialogBar.TakeKeyboardOnShow`（默认 **true**）。自动显示、补显示重试、
   前台回归重显示三条路统一按它传 `takeKeyboard`；热键那条保持不变（一直是 true）。
2. **抢不到键盘不许把浮层藏掉**。`ShowFor` 的失败分支原来是 `HideBar(); return false;`，
   在提升进程（微信 4.x 那种）或前台被锁死的机器上，浮层连同"点一下就能打字"的退路
   一起消失。现在改成退回带 `WS_EX_NOACTIVATE` 的"只显示"，返回 `true`，
   脚注行写 **「没抢到键盘：点一下搜索栏就能打字」**（`HintNoKeyboard`）。
3. `FocusQueryBox(activate)` 统一"抢到前台后聚焦输入框"这件事，并**排队再补一拍**
   （`Show()` 之后第一帧还在布局，WPF 可能把焦点交还窗口，用户第一下按键就漏进对话框）。
   `activate` 只在**真抢到了前台**时传 true —— 裸调 `Activate()` 失败时 Windows 会把前台
   交给 z 序里下一个程序（实测是 Edge，见 `OpenOverlay` 的注释），那浮条就没了。
4. 焦点阶梯第 2 级整段套 `try/catch`：attach 被拒、入口点异常都只降级到第 4 级，
   不再把异常扔给调用方。
5. 设置页「文件对话框浮层」里加一条勾选：**浮层出现就接管键盘（直接打字搜索）**，
   带上"抢不到会自动退回点一下才打字"的说明。想先在对话框里改文件名的用户可以取消勾选，
   回到 1.7.106 的行为。

### 验证

* 全量自检：**8419 通过 / 0 失败 / 1 跳过**（v1.7.106 是 8410，本版 +9 条断言）。
* `--only=FileDialog` 子集：**149 通过 / 0 失败**。
* 新增断言（8 条）：
  * 默认就接管键盘；老配置缺这一条时也按默认接管；关掉能存下来（JSON 往返）；
  * `GetCurrentThreadId` 能从 `kernel32` 解析（调用不抛入口点异常）——
    **这条在修之前必 FAIL**，实测报的就是上面那段 `Unable to find an entry point …`；
  * `ThreadKeyboardSender.GetCurrentThreadId` 的 `DllImport` 值以 `kernel32` 开头；
  * 要键盘时一定显示（抢不到也不许藏）；显示后要么已接管、要么给出"退回只显示"的原因；
  * 不接管键盘时照样显示、且确实没接管。
* 抢键盘这条自检是**在真实抢前台的条件下跑的**：同一个用例在两次运行里分别走了
  `Foreground`（第 1 级抢到）和 `AttachThreadInput` 分支 —— 这次第 1 级被挡住，
  正好把上面那个 P/Invoke 的洞照出来。

## v1.7.106 — 文件对话框浮层"输入关键词搜不到"：索引从没被叫醒，空态文案也从没画出来

### 本版内容

用户报的是"文件对话框浮层里输入文字搜不到"。查下来不是一个 bug，是**同一件事上的两处断点**，
两处都会单独造成"看起来完全没反应"：

1. 索引是**按需打开**的，而浮层这条路**从来没叫过它** —— 所以关键词查询在界面上是**恒 0 条**；
2. 空态文案（"没有匹配的结果"）和状态消息（`SetStatus` 的每一条）**只写进私有字段 + ToolTip**，
   界面上一行都不显示 —— 所以"恒 0 条"这件事连"0 条"都不会告诉你。

### 一、根因一：`QbarIndex` 是"按需打开"，浮层没按那个开关

启动时 `App` 只调 `QbarIndex.Arm()`（`App.xaml.cs:1045`），它**只上膛**：

```csharp
if (!EagerMode) ArmLazy();   // _status = "索引按需加载（首次搜索时打开，空闲自动释放）"
```

真正打开索引要有人调 `Start()` → `EnsureAwake()`。全仓调它的地方只有 qbar 主窗口
（`QbarWindow` / `QbarProviders.MatchFiles`）、设置页的索引卡片、以及几个命令行入口。
`DialogSearchProvider.Search` 里**没有这一步**，于是：

* `QbarIndex.Ready` 一直是 `false`；
* `QbarTantivyBackend.TryRun` 老老实实返回 `false` + "索引未就绪"；
* `QbarSearchEngine.Run` 给出 `Backend = "off"`、0 条命中；
* 浮层拿到空列表，写一句"没有匹配的结果"（而且这句也看不见，见根因二）。

**这不是"慢"，是恒假**：同一进程里只要没打开过 qbar 主窗口，浮层里搜什么都"没有"。
qbar 主窗口搜同一个词一切正常 —— 因为那边替他把索引打开了。

现场证据（`--index-status`，索引本身是好的）：

```text
状态: 沿用已建好的索引：587,128 个文件、185,895 个目录
原生库: ipidx/0.1.0 schema=3 ok        查询 p50: 4.6 ms / p95: 22.0 ms
```

修法：在 `DialogSearchProvider.Search` 的非空查询分支里补上 `QbarIndex.Start()`
（幂等、不阻塞，只在后台把索引打开），与 qbar 侧那条路对齐。

### 二、根因二：`SetStatus` 写的东西从来没上过屏

`FileDialogBarWindow.SetStatus` 全文只有三行：

```csharp
_status = text ?? "";
Panel.ToolTip = _status.Length == 0 ? null : _status;   // ← 只进了 ToolTip
```

`_status` 除了 `SetRows` 里再赋一次值，**没有任何一处读取它**；XAML 里也没有承载它的控件。
`QueryBox` 又没有 placeholder。于是浮层一出现就是一条**空白输入框**：用户打字，
屏幕上不出现"没有匹配"，不出现"正在打开索引"，也不出现任何一条 `SetStatus`
（"正在写入对话框…"、"已添加收藏"、"导航失败：…"全都在这一档里）。

修法：脚注行（`Footer`，输入框上方那一行）加第三份内容 `HintText`，
`RenderHint()` 统一决定显隐：

* 有结果 → 显示快捷键提示（原来的 `FooterText`）；
* 没结果而有话要说 → 显示 `HintText`（空态/状态/原因）；
* 鼠标悬停在某行上 → 仍然优先显示该行的路径面包屑。

顺带修正文案：范围切换是 **Ctrl+Tab**（`OnPreviewKeyDown` 里 `Key.Tab` + `ModifierKeys.Control`），
原文案写的 "Tab 切换范围" 是错的（Tab 是焦点循环）。

### 三、根因三：后端"为什么没答"被丢在搜索层里

`DialogSearchProvider` 原来只取 `outcome.Hits`，把 `outcome.Backend` / `BackendDetail` 全丢了，
`catch` 也只留一条 `CoreLog.Warn`（而日志是加密的，翻不到）。现在搜索层返回的是
`DialogSearchResult`（条目 + 一句原因 + 要不要重查），0 条时按排查顺序给话：

| 情况 | 浮层上显示 | 会不会自动重查 |
|---|---|---|
| 索引正在打开/建立 | 正在打开文件索引（首次搜索要等它一下），马上重查 | 会 |
| 索引不可用（原生库缺失 / 禁用 / 自检进程） | 文件索引不可用：<原因>（设置 → 搜索 →「索引与后端」） | 不会（等也没用） |
| 索引在、这一次没答上来（查询报错 / 正文索引关闭） | 索引这次没答上来：<后端原话> | 不会 |
| 被优先级规则藏了 | 没有匹配的结果（N 条被优先级规则隐藏…） | 不会 |
| 索引有命中但被范围筛掉 | 没有匹配的文件夹（换 Ctrl+Tab…） | 不会 |
| 真没有 | 没有匹配的结果 · 试试更短的关键词 | 不会 |

### 四、打开索引的那 200ms 不许卡在界面线程上

搜索跑在界面线程（预算 80ms），打开一份 77 万条的索引是几百毫秒。所以：
`Start()` 只负责在后台开库，浮层这边挂一个 250ms 一拍的短定时器（最多 10 秒），
`QbarIndex.Ready` 一变真就**拿输入框里现在这句话**重查一次。

重查读"现在这句话"而不是当初那个词，是为了两边都对：一是用户还在继续打字，
拿旧词查会把新结果盖掉；二是旧词一旦和新词不等、定时器就自己停了，
而用户恰好在这一拍停手 —— 那就永远停在"正在打开"。

### 五、新增诊断入口：`--dialog-search "词" [--folders]`

排"文件对话框里搜不到"的第一条命令，跑的就是浮层这一条链路（不建浮层、不开对话框）：

```text
=== 文件对话框浮层的搜索链路 ===
索引（查询前）: 文件索引未建立 · Ready=False Building=False Starting=False
第 1 次: 0 条 · 207.2ms · Ready=False · 正在打开文件索引（首次搜索要等它一下），马上重查
第 2 次: 20 条 · 96.8ms · Ready=True · （后端答了：真没有）
唤醒索引次数: 2
后端一句话: 沿用已建好的索引：587,128 个文件、185,895 个目录 · 索引 25.2 ms · 取 400 条 · 本地复核剔除 1 条
命中:
  [目录] C:\Users\64381\AppData\Roaming\kimi-desktop\daimon-bundle\release
  [文件] D:\Local AI\git\Quick Achieve 源代码\tools\release.ps1
```

报告写到 `%TEMP%\clp-dialog-search.txt`。退出码 0 = 有结果，3 = 没有。

### 验证

* 新增断言 5 条（`SelfTest.FileDialogBar`）：
  空查询**不**唤醒索引（省内存的边界）、非空查询必须唤醒、没结果必须给原因、
  原因必须提到"索引"、等也没用时不许标成待重查；
  另加 3 条界面断言：空态文案真的可见、状态消息与空态共用那一行、有结果时不让文案占位。
* 全量自检 **8410 通过 / 0 失败 / 1 跳过**（v1.7.105 是 8398）。
* `--dialog-search` 实测（本机 773,023 条文档）：首次查询 ~210ms 唤开索引 → 250ms 后重查命中，
  文件与文件夹两种范围都能出结果；`filedialog-bar-empty.png` 离屏图留作空态版式对照。

---



### 本版内容

用户报的是"手势有时候划出来，但是没有跟当前已经有的手势对应上"。对照上游 WGestures 2 源码
查下来，**阈值、容差、距离算法全是对的**，漏掉的是它们依赖的一个前提。

### 一、根因：采样密度比上游密 16 倍，滤波却没跟上

WG2 记点是有门槛的（`A/D.cs:357`）：

```csharp
public int A_f8 = 1024;
...
if (a_f8.DistanceSquared(mOUSEMOVEPOINT.x, mOUSEMOVEPOINT.y) >= (double)A_f11.A_f8 ...)
```

`DistanceSquared >= 1024` 就是**光标移动 ≥32px 才记一个点**。用户画一条 300px 的手势，
引擎里只有 10 个点；±6px 的手抖落在 32px 的步长上只是约 10° 的方向噪声，18° 合并直接吃掉。
所以 WG2 里 `>128 点` 和 `10 倍点数比` 那两道上限**根本碰不到**——它们是给"每 32px 一个点"
的数据写的。

InputPlus 从钩子环里按 **2px** 灌点（`OnPoll` 的 2px 门槛），把 WG2 的距离算法、18° 合并、
128 点上限、10 倍点数比**原样搬了过来**，唯独没有搬"采点门槛"。结果：

| 这一次的手抖 | 模板折点 | 手绘折点 | 距离 | 结果 |
|---|---|---|---|---|
| ±0px | 3 | 5 | 0.016 | 命中 |
| ±2px | 3 | 6 | 0.019 | 命中 |
| ±4px | 3 | 23 | 0.093 | **超阈值** |
| ±6px | 3 | 107 | **+∞** | **判「不可比」** |
| ±8px | 3 | 124 | **+∞** | **判「不可比」** |

这就是"有时候"的由来：手稳就中，手稍微一抖就完全不中，中间**没有过渡**。
日志里那一串「手势未命中（偏差 1.000）」正是 `+∞` 折成的 1.000。

### 二、修法：入引擎前按自身抖动幅度去一遍抖（`GestureEngine.Dejitter`）

容差不是写死的像素，是从轨迹自己身上量出来的（`NoiseScale`：相邻三点"中间点到底边连线"
垂直距离的**中位数**——用中位数不用最大值，因为一个真实拐角会产生很大的偏差，最大值会被它带飞）。

```csharp
double epsilon = Math.Clamp(noise * 3.0, 2.0, extent * 0.06);
var thin = Simplify(points, epsilon);
```

下限 2px 让干净轨迹基本不动（"画大画小一样"这条没被破坏），上限 6% 保证再抖的轨迹
也不许把真实形状磨掉。位置在**原始坐标**里、`StrokeCanonicalizer` 之前：抖动本来就是
像素级的东西，量它在像素里量；形状才用相对量。

修后同一组数据：

```text
±0px → 5 折点 0.016    ±2px → 5 折点 0.017    ±4px → 5 折点 0.018
±6px → 4 折点 0.009    ±8px → 4 折点 0.017          （阈值 0.05）
```

### 三、未命中的日志要能读懂（`GestureEngine.Explain`）

`Match` 把所有失败都折成 `(null, 1)`，日志里只有一句「偏差 1.000」——读不出是"形状差了 0.06"
还是"折点数差 40 倍根本没比"，而这两类的处置办法完全不同。现在未命中会写清：

```text
手势未命中（偏差 1.000）；最接近的是 关闭，距离 0.061（阈值 0.050，超了 0.011）
手势未命中（偏差 1.000）；没有一条可比：关闭 —— 折点数比 41 : 3，手绘侧超 10 倍
手势未命中（偏差 1.000）；最接近的是 关闭，距离 0.003（被歧义判掉）
```

代价只在未命中那一笔上多跑一遍候选，命中路径完全不经过它。

### 四、顺带更正一处错注释

`StrokeOf` 里原写"WG2 是 20 设备像素采样"，实际是 32px（`A_f8 = 1024` 开根）。
这个数字是本次定位的关键，写错会让人以为 16 倍采样差距只有 8 倍。

### 对照上游后确认**不是**问题的几处

- 阈值 `0.05` / 容差 `0.01` / 立即执行 `0.035` —— 与 `A/m.cs` 的 `A_f11`、`a_f` 一致；
- 耦合距离 DP（`WgStrokeDistance.Compute` ↔ `A/G.cs` 的 `A(Vec2[],Vec2[],int,int)`）——
  连起点格 `0.0`、其余格初值 `0.2`、`while (steps < 4)`、每段代价 `acc * (pSpan + qSpan)`
  都逐行等价；
- 18° 合并（`MergeAngle = 0.1`）、128 点、10 倍比 —— 数值全部对得上；
- 尺度不变：同一个相对形状画 80 / 200 / 600px，距离都是 `0.00000`
  （归一化是等比缩放，不引入角度畸变）。

### 验证

全量自检 **8398 项通过、0 项失败**，新增 1 个用例方法 `TestGestureMargin`，9 条断言：

```text
[PASS] 手势距离与画多大无关（尺度不变）                    80/200/600px 都是 0.00000
[PASS] 快画（采样稀到 25px 一个点）仍然认得
[PASS] 拐角被抹成 30px 圆弧仍然认得                        r30=0.023 r60=0.034
[PASS] 两段长短比例变了仍然认得
[PASS] 起笔过冲一点点仍认得
[PASS] 只有方向串的手势，段长不相等也认得
[PASS] 手抖 ±8px 仍然认得（修前是「不可比」判 +∞）          最差 0.017
[PASS] 未命中的说明里带上了最接近的手势和距离
[PASS] 校正放弃时（10° 歪 + 20px 圆角）距离仍在阈值内
```

---

## v1.7.104 — "连续 3 次没回到钩子"其实可以是"昨天 2 次 + 今天 1 次"

### 本版内容

v1.7.103 修的是熔断**档位**不过期；这一版修同一个毛病的另一半：**触发它的那个计数**也不过期。

`GestureService` 判"这台机器上的补发不可信"靠的是 `_replayUnobserved`：连续 3 次补发都没回到钩子
就记一档打击（15 秒不接管鼠标按键）。但这个"连续"只有一处清零 —— 补发成功的时候：

```csharp
if (Interlocked.Read(ref _lastInjectedMouseSeenAt) >= issuedAt)
{
    Interlocked.Exchange(ref _replayUnobserved, 0);   // ← 唯一的清零
    ...
}
```

于是两次孤立的事件能被凑成一段故障：昨天两次补发没回来（可能只是 160ms 的检查窗刚好错过、
钩子线程被挤了一下），今天再来一次，就凑满 3 次 —— 记一档，15 秒内手势不接管鼠标按键，
而这三次之间根本没有任何关联。

### 一、给"一段故障"一个统一定义（`InputSender.FaultEpisodeMs`）

v1.7.103 里的 `StrikeDecayMs` 改名成 `FaultEpisodeMs`（十分钟），并升级成"**所有**跟连续失败
有关的状态都用它"：档位衰减用它，补发连击也用它。同一个概念只留一个定义，两边不会对不上。

### 二、连击按时间窗重算（`GestureService.ReplayMissRunExpired`）

```csharp
internal static bool ReplayMissRunExpired(long nowMs, long lastMissAtMs)
    => lastMissAtMs == 0 || nowMs - lastMissAtMs >= InputSender.FaultEpisodeMs;
```

记录每次失败的时刻，跟上一次隔了十分钟以上就从这一次重新数；补发成功时把这个时刻一起清掉
（这一段到此为止，下一次不该接着 2/3 往下走）。

**阶梯行为没变**：真坏的环境里，熔断期间手势不接管 → 不会产生补发 → 到点重试再失败，
这几次失败仍然落在同一段里，照样一档一档升到 5 分钟。变的只是"隔了很久的孤立事件"
不再被算进同一段。

### 验证

全量自检 **8393 项通过、0 失败**，新增 4 条断言：

```text
[PASS] 补发连击：没记过时间戳就是新的一段
[PASS] 补发连击：隔了 1 分钟仍算同一段
[PASS] 补发连击：隔了 9 分 59 秒仍算同一段
[PASS] 补发连击：满 10 分钟算新的一段（昨天的两次不该凑进今天）
```

---

## v1.7.103 — 熔断档位只增不减：那段"清零"其实一次都没执行过

### 本版内容

v1.7.102 修完"开机自启后全哑"之后，接着复查熔断模型时发现的问题 —— 不是新缺陷，
是从 v1.5.1 引入限时熔断那天起就一直在那儿。

**熔断的档位（15s → 30s → 60s → … → 300s）本该"一段故障一段账"，实际却是"一个进程一本账"。**

```csharp
internal static void ClearInjectionBlocked(string reason)
{
    Interlocked.Exchange(ref _lastStrikeAtMs, 0);
    if (Interlocked.Exchange(ref _blockedUntilMs, 0) == 0) return;   // ← 早退
    Interlocked.Exchange(ref _blockStrikes, 0);                      // ← 永远到不了
    ...
}
```

清零写在"正在熔断"这个分支后面。可**熔断期间手势根本不接管、补发也不会发生** ——
等补发真的成功时，熔断早已自然到期，走的就是上面那个 early return。
于是 `_blockStrikes` 只增不减：

| 场景 | 旧行为 |
| --- | --- |
| 上午 3 次孤立失败（每次都被成功补发证明过"能注入"） | 15s → 30s → 60s |
| 下午再失败一次 | **直接 300s**，跟这一天的实际状况毫无关系 |
| 跑了一整天的进程 | 之后每次失败都是 5 分钟不接管 |

这跟代码自己的注释（"补发一旦成功回到钩子就立刻解除"）是矛盾的：解除是解除了，
**惩罚却在累加**。

### 一、成功即归零（不管当时是不是正熔断）

`ClearInjectionBlocked` 里两行清零挪到早退**之前**：只要有一次补发真的回到了钩子，
就证明这台机器能注入，档位回到一档。日志仍然只在"真的解除了一个正在生效的熔断"时打。

### 二、十分钟没有新故障，也归零（`StrikeDecayMs`）

还有一条角落：连续失败之后用户可能几小时不再用手势（只打字），档位就冻在那儿，
等下一次失败直接吃高档位。新增纯函数：

```csharp
internal static int StrikesForNextFault(long nowMs, long lastStrikeAtMs, int strikes)
    => lastStrikeAtMs != 0 && nowMs - lastStrikeAtMs >= StrikeDecayMs ? 0 : strikes;
```

十分钟是"人手一段连续操作"的量级：这段时间里一次都没再失败，就不该算进同一段故障。

**阶梯本身保留**：真是"这台机器注不了入"的环境，重试太勤会每 15 秒吃掉用户一次点击，
所以一路加长到 5 分钟封顶这件事没错 —— 错的只是"加长之后再也不回头"。

### 三、顺手修掉一条偶发自检

`附加菜单会话：卡片左外 40px 不命中` 以前只取二级卡片自己的左边：二级贴在主卡**右边**时，
"左边 40px"正好落进主卡 → 全量跑失败、单跑通过（差别只在当时指针停在哪、菜单摆到哪一侧）。
改成取两张卡片的**并集**边界，判的还是同一件事：命中区不许比卡片大出 40 像素。

### 验证

全量自检 **8392 项通过、0 失败**，新增 7 条断言直接钉住老缺陷：

```text
[PASS] 熔断档位：9 分 59 秒内算同一段故障
[PASS] 熔断档位：满 10 分钟归零（下一次重新从 15 秒起算）
[PASS] 熔断档位：没有故障时间戳时保持原档（不凭空归零）
[PASS] 熔断档位：失败一次就是一档
[PASS] 熔断档位：自然到期后已经在熔断之外
[PASS] 熔断档位：自然到期不会自己清零（清零要靠成功补发）
[PASS] 熔断档位：到期之后的一次成功也把档位清零
```

倒数第二条是关键：它证明"自然到期"这条路**确实不会**清零（老代码的现场），
最后一条才是修好之后的期望值。

---

## v1.7.102 — 开机自启后"功能全哑"：锁屏那 64 秒的注入失败，把熔断顶到了 300 秒

### 本版内容

用户报的是「**开机自启之后功能失效**」——不是崩，是手势、平滑滚动、按住拖拽一起不响应，
手动重启一次就全好了。"重启就好"的毛病最容易被当成玄学，所以这一版先把证据摆齐，再逐条钉住。

`InputPlus.exe --export-log` 的明文日志 + `%TEMP%\inputplus-gesture.log` 的轨迹，时间线拼起来是这样：

```text
08:34:45  计划任务在"登录"时拉起（LogonType=InteractiveToken）—— 比解锁早 64 秒
08:34:55  [注入] SendInput 失败 错误 5（当时判成 UIPI，实际是"不在输入桌面"）
08:34:55  轨迹：边角 0→9 于 (0,0)      ← 指针读不到，回落成左上角 = 热角「上一个应用」
08:35:48  再 5 批失败 → 熔断 15s / 30s / 60s / … / 300s
08:35:49  用户解锁（SessionUnlock）—— 熔断没人清
08:40:48  熔断到点；08:40:49 平滑滚动才第一次接管滚轮（一秒不差）
```

三个缺陷叠在一起，任何一个单独存在都不会造成"五分钟全哑"：

1. **`GetCursorPos` 在锁屏 / 登录界面读不到，回落 (0,0)** —— 而 (0,0) 正好是左上热角。
   "还没解锁"这件事本身，就凭空触发了一次「上一个应用」。
2. **注入失败的打击按"批次"计** —— 一次动作里几批 `SendInput` 各记一次，15s→30s→60s 一路翻倍，
   几十毫秒就能顶到 300s 上限。
3. **熔断只在"注入成功"或"重装钩子"时清** —— 解锁不触发任何一条，于是用户回到桌面后
   要干等熔断到点，期间手势判定、平滑滚动全走"注入不可用"的降级分支。

### 一、新增"输入桌面"判据（`Core/Input/InputDesktop.cs`）

`OpenInputDesktop` 能开就说明"当前在输入桌面"（锁屏、登录界面、UAC 安全桌面上开不到）。
400ms 缓存，避免每次注入都开一次句柄；**判不出来按"可用"返回** —— 宁可功能照跑，
也不能因为一次 API 失败把整台机器的输入功能停掉。

### 二、熔断不再被锁屏的失败推着走（`InputSender.Block`）

- 不在输入桌面时的失败**不计打击**（每 10s 最多记一条说明，不刷屏）；
- 打击按"一次动作"算：1.5s 内同一个动作的多批失败只算一次（`_lastStrikeAtMs` 去抖）；
- 错误 5 现在分两种原因打印（不在输入桌面 / UIPI 拦截）——以前一律写成 UIPI，
  照着它去查"提升权限"是白查；
- `ClearInjectionBlocked()` 顺手清掉去抖时间戳，否则解除后的第一次真失败会被它吃掉。

### 三、解锁即清账（`InputSafety`）

新增 `SessionBecameActive` 事件：`SessionUnlock / SessionLogon / ConsoleConnect / RemoteConnect`
四条"回到可操作"的通知，统一做 `ResetAfterSessionChange` + `ClearInjectionBlocked`
+ `InputDesktop.Invalidate()`，再通知订阅方。锁屏、注销、断开仍只做前者。

### 四、热角不再"凭空触发"，也不再连响（`GestureService`）

- `TryCursorPos` 取代原来的 `CursorPos`：读不到就**跳过这一次采样**，不再回落 (0,0)；
- `OnHotWatch` 开头加锁屏守卫：不在输入桌面就把边角状态复位（`RearmEdgeTrack`），
  解锁后重新"上膛"，不会因为指针本来就停在角上而凭空执行；
- 同一个角 400ms 内只认一次（`CornerFireSuppressed`，纯函数便于自检）。
  现场证据：`08:40:37.886` 与 `.937` 角 1 连响两次（51ms）—— 切了**两个**应用；
- 订阅 `SessionBecameActive`：解锁后界面线程重新上膛。

### 五、开机那一分钟不再白跑（`AppHost.Sync` / `App`）

- `ScheduleStartupSync()` 改成每 4s 看一次输入桌面，最多等 5 分钟：锁屏期间不跑备份、
  WebDAV 上传、建议采集 —— 以前这些会和"解锁首屏"抢磁盘，日志里就是
  `382KB 备份 + 两次 WebDAV 上传`全挤在用户还没登录的时候；
- `SessionEnding`（WM_QUERYENDSESSION）里落盘设置、`CrashGuard.MarkCleanExit`、`Flush` 日志：
  关机不再被记成"上次没有正常退出"，也就不会每次开机都"保存崩溃现场"。

### 六、顺手更正的两处错话（`KeyboardHook`）

鼠标回调的注释写着"一次按下要解析作用目标（OpenProcess）、跑候选匹配，中键还要
`LVM_HITTEST`/UIA"——**逐行核对过，回调里一个都没有**（作用目标解析在 `ElevationState`，
动作执行在动作队列线程）。留着这句错话的代价是实打实的：现场出现 `34ms（msg=0x200）` 时
照着它去查"命中判定"会白查一整天。

现在慢回调日志会把责任分清：

```text
鼠标钩子回调耗时 34ms（msg=0x200）：其中 GC 停顿 31ms —— 不是回调里的活，不用改代码
鼠标钩子回调耗时 35ms（msg=0x200）：GC 没停；移动路径只有 O(1) 写环 + 一次 BeginInvoke，慢在这里是线程被抢占
```

做法是入口取一次 `GC.GetTotalPauseDuration()` 做差（一次 QCall，十几纳秒）：
gen2 回收会把**所有**托管线程挂起，`TIME_CRITICAL` 的钩子线程也躲不掉，几十毫秒从计时器里看
和"回调里干了重活"一模一样。

### 验证

- 全量自检 **0 失败**（本轮 8384 项），新增断言全部通过：
  `熔断：锁屏 / 登录界面期间的注入失败不计打击`、`熔断：解锁后第一次失败照常熔断（第一次是一档）`、
  `熔断：一次动作的多批事件只算一次打击`、`熔断：余波不续窗`、`熔断：解除后归零`、
  `热角去抖：同一角 51ms 内第二下被挡 / 401ms 放行 / 换角放行 / 首次放行`。

---

## v1.7.101 — 按住键没松，轨迹自己没了（真凶是 800ms 那个"键卡住"自愈）

### 本版内容

用户第四次报同一类现象，这次的说法最准确：「**按键尚未松开**，鼠标轨迹会提前自动消失。
预期是只要没松手就一直显示，满 8 秒才提示超时、变灰，变灰之后再消失。」

`%TEMP%\inputplus-gesture.log` 里一次就抓到了根因：从 `ClearTrail caller=Begin` 到
`ResetActive tracking=True` 的间隔**恒为 830~1040ms**，与笔画长短、画法无关，同一份日志里
15 次同款。

```text
20:50:49.602  ClearTrail caller=Begin
20:50:50.433  ResetActive tracking=True activeSince=49635734 lastMove=49636218 points=286
20:50:50.434  hide delay=0 tracking=False epoch=51 immediateHold=0
```

凶手是 v1.7.46 加的 `HealStuckButton`：每 800ms 查一次 `GetAsyncKeyState(vk)`，
查到"没按下"就 `ResetActive()` + 补发一次点击。它的前提是"系统能看见这颗键的按下"，
**而起手那一下的按下正是被我们吞掉的**（`OnButton` 末尾"按下必须吞掉"）——
系统队列里从来没有这次按下，`GetAsyncKeyState` 对这一整笔永远返回 0。
于是它等于"每一笔手势画到第 800ms 就被收掉"。

同一个缺陷还有两处连带伤害：

- `_swallowUpVk` 那一支同样被清 → 「立即执行后等松手」的保护被拆
  （日志里 `ResetActive tracking=False ... immediateHold=2` 那一行）；
- 每次误判都 `QueueReplayTap` 注入一次点击 —— 按住不放反而凭空点一下。

---

### 一、轨迹在按键未松开时提前消失

**修法**：整段删掉 `HealStuckButton` 与它的 `_stuckSince`（连注释里的教训一起留下，
写明判据为什么不成立）。"抬起丢了"只由三条既有机制兜底，口径统一：

| 场景 | 兜底 |
|---|---|
| 停手满 8 秒 | `StrokeExpired` → `ExpireStrokeOnHold`（本次新增的时序） |
| 同一颗键再次按下（鼠标键没有自动重复） | `OnButton` 里直接复位重来 |
| 钩子真被系统摘掉 | `WatchInputHealth` ① 的 `MouseEventCount` 体检重装 |

顺带把「这颗键还按着吗」的判据从 `GetAsyncKeyState` / `IsPhysicallyDown` 上摘下来 ——
两者查的是同一个源，对被吞掉按下的键一律报"没按下"，这正是误判的来源。

### 二、8 秒到点必须"先变灰 + 提示，再消失"

以前 8 秒走的是裸 `ResetActive()` → `HideOverlay(0)`：轨迹**同一帧**硬清，
屏幕上既没有"超时"两个字，也没有变灰那一帧。

新增 `ExpireStrokeOnHold`（`OnPoll` 与覆盖层看门狗共用）与 `ExpireImmediateHold`
（「立即执行」那一支），两者都走同一套：`ResetActive(hideOverlay: false)` 只收状态不擦屏
→ 轨迹换成「未识别」那支灰笔 + 名称框写「手势超时」→ 停 `HoldTimeoutLingerMs`
（600ms，明显长于未识别的 250ms）→ 自己收。

`ResetActive` 因此多了一个 `bool hideOverlay = true` 参数，其余全部调用点行为不变。

### 三、顺手钉住的回归点

- `ImmediateHoldExpired(now, holdAt)` 抽出成纯函数，并规定 `holdAt == 0`（两个字段被单独
  清掉后的半拍）必须判"没超时" —— 否则看门狗会在 100ms 内收掉刚执行完的那一屏。
- `too-many-segments` / `start-timeout` / `drag-timeout` 三条"会收掉轨迹"的中止路径
  全部写进 `%TEMP%\inputplus-gesture.log`，下次再报"线自己没了"能一眼分开是哪条。

**验证**：

- `TestGestureHold` 从 7 条扩到 21 条：8 秒边界、`hideOverlay` 参数存在且默认 true、
  超时停留 400~1000ms 且长于未识别、`ExpireStrokeOnHold` / `ShowHoldTimeout` /
  `ExpireImmediateHold` 三个入口存在、`HealStuckButton` 与 `_stuckSince` **不许回来**，
  以及真建一个覆盖层验「手势超时」四个字 + 轨迹确实是灰的（R=G=B）。
- 全量 `--selftest`：**8375 通过 / 0 失败**（v1.7.100 是 8361，+14）。

---

## v1.7.100 — 还是那三个缺陷：v1.7.99 只修掉了各一半

### 本版内容

v1.7.99 动了三条判据，用户复测**现象一模一样**。复核后发现：三条都只修了"两个原因里的一个"，
而且 v1.7.99 自己还给第一条**引入了一个新漏洞**。这一版把剩下的一半补完，并把判据从
"按键事件 / 配置字段 / 累计状态"换成**不依赖它们的来源**。

| 用户看到 | v1.7.99 修掉的 | 这一版补的 |
|---|---|---|
| 液态磨砂不跟深浅主题 | 判据写死 `return true` → 改成看面板主色 | 面板主色在液态下仍可能来自**老配置里的固定深色**字段 |
| 色块是红的、轨迹永远是灰的 | 取色不再继承出厂的 19% alpha | 起手铺的还是**「未识别」色**，配置色只在结算那一拍闪一下 |
| 全角 `；` 配输入法打 `ipdv` 不展开 | 折叠后比"是不是纯 ASCII" | 展开仍靠 `PreviewKeyDown` 抓空格，**TSF 输入法抓不到** |

---

### 一、液态磨砂不跟随系统深浅主题（剩下的那一半）

**v1.7.99 之后仍然能复现的路径**：`LightForeground` 已经改成 `IsLightColor(_panelColor)`，
但 `_panelColor` 在 `Qbar.PanelColor != "auto"` 时来自**配置里的固定值**。设置页早已没有这个
入口（只有"恢复默认"会写回 `auto`），可老配置里凡是存过一个深色（例如 `#1C1F27`）的，
切到浅色主题后 `IsLightColor` 依旧判成"深色外观" —— 液态玻璃恒为深色雾。
也就是说：判据换了，**输入错了**。

**修法**：`ResolvePanelColor()` 抽出纯函数 `PanelColorForTheme(liquid, configured, themeSurface, fallback)`：
液态一支**无条件**取主题的 `Brush.SurfaceAlt`（浅色 `#F5F8FC` / 深色 `#20252F`）；
非液态继续尊重老配置（有些用户的浅色/深色面板就是靠它固定的）。
配置被改坏（不是颜色）时退回主题色，而不是某个写死的深色 —— 后者在浅色主题下会把面板整个翻过来。

**验证**：`TestQbarLiquidPanelColorSource`（新增）逐格钉住四个组合 + 坏值退回；
`TestQbarLiquidThemeFollow` 继续钉染色/亮度/不透明度下限/对比度。两者都在 `--selftest --only=Qbar` 里。

---

### 二、手势轨迹始终灰色（剩下的那一半）

**病因有两处，v1.7.99 一处都没碰**：

1. `GestureOverlayWindow.Begin()` 起手铺的是 `NormalColor()` —— 读 `PathColorNormal`，
   出厂 `#00000030` = 19% 的黑。所以从按下键到松手，**整笔轨迹都是灰的**；
   用户配的「轨迹色」（`PathColorRecognized`）只在 `SettleOverlay` 里由 `MarkRecognized()`
   生效一次，而那一拍紧接着就淡出，屏上几乎看不到。
2. 分键颜色（`ButtonTrailColors`）挂错了层：它被套在「未识别」色上，于是**配了红色的分键色，
   那条红只会出现在"没认出来"的那一帧**。正常路径永远看不到用户配的颜色。

**修法**：新增 `MainColor()` = `TrailColorFrom(PathColorRecognized, …)`（分键优先），
`Begin()` 改铺它；`NormalColor()` 只留给"认不出来"收尾，并且**不再被分键色遮蔽**
（否则"变灰"的语义会被分键色破坏）。`MarkRecognized()` 保留但已幂等 —— 起手就已是主色。
设置页文案同步改：`已识别` → `轨迹色`，说明改为"按住键起手就用轨迹色，认出后不变；
只有认不出来时才换成未识别的灰"；分键色块的回退预览也跟着从「未识别」改成「轨迹色」。

**验证**：`TestGestures` 里原先那三条"起手必须是灰的"断言**方向已反**，改写为七条：
起手 RGB = 配置色、不是 19% 灰、alpha = 配置 × 轨迹透明度、改成正红后起手即红、
分键色在起手生效、未配键回落到全局、以及未识别收尾即使配了分键色也照样换回灰。
存盘往返那一段的夹具从 `PathColorNormal` 改成 `PathColorRecognized` ——
以前的写法等于把"起手读未识别色"这个 bug 当成正确行为钉死（自证错误）。

---

### 三、全角触发符 + 输入法不展开别名（真正的原因）

**这一次找到的是"信号本身拿不到"，不是"判据算错了"**：

展开入口只有两个 —— `TextChanged`（尾部带空格）和 `PreviewKeyDown`（刚按了空格）。
两个入口都靠 `_snippetSeparatorAtMs` 这个时间戳表达"用户按过分隔符"，而它只在
`PreviewKeyDown` 里认出 `Key.Space` 或 `ImeProcessed + ImeProcessedKey == Space` 时才记上。

中文输入法下打 `；ipdv` 的真实时序是：`；` 落屏 → `ipdv` 进组字串（控件里**没有**这几个字母）
→ 按空格，**空格被输入法拿去提交组字，一个字符都不落进控件**。
而 TSF 输入法在组字状态下派发的 `KeyEventArgs` 里，`Key` 常是 `Key.ImeProcessed`、
`ImeProcessedKey` 又拿不到真实键值 —— 两个条件都不成立，时间戳压根没记上。
于是：`TextChanged` 拿到的文本没有尾部空格、`separatorPending` 又是 false，两条入口同时哑掉。
半角 `;ipdv` 在英文模式下能用，正是因为那里没有组字、空格是真键。

**修法**：换一个不依赖按键事件的信号 —— **组字结束 = 一次提交**。

· 新增 `_snippetImeCommitAtMs`：`OnCompositionEnd` 里记时刻；`OnInputChanged` 的判定改成
  `SnippetSeparatorFresh || SnippetImeCommitFresh`（600ms 窗）。中文输入法里提交组字的主动作
  就是空格（数字选词/回车提交的是汉字，尾巴上不会是 ASCII 触发词，匹配器自然不会命中）。
· `OnCompositionEnd` 不再被 `_pendingQueryAfterComposition` 挡住，**无条件**按"有分隔符"判一次。
  那个 bool 只由 `OnCompositionUpdate` 置真，而有的输入法只发 Start / End —— 不发 Update 时
  整段展开逻辑就被跳过，这也是"换个输入法就时好时坏"的来源。
· `Open()` 补清 `_imeComposing` / `_pendingQueryAfterComposition` / `_snippetImeCommitAtMs`。
  上一局若在**组字中途**被关掉，`CompositionEnd` 永远不来，`_imeComposing` 会一直是 true，
  之后每一次 `TextChanged` 都被 `if (_imeComposing) return;` 吃掉 —— 表现是"面板里别名彻底失效"，
  只能重启程序。这一条与触发符无关，但它同样会让用户看到"不展开"。
· 时间窗判据抽成纯函数 `TimestampFresh(at, now, window)`，两个入口共用一套边界语义。

**验证**：`TestQbarSnippetImeSeparator`（新增）钉住时间窗的四个边界（无记录 / 时钟回拨 /
恰好等于窗口 / 超窗 1ms）、`SnippetImeCommitWindowMs == 600` 与"必须比未组字的 800ms 更窄"、
全角触发词 + 全角输入 / 全角触发词 + 半角输入 / 半角触发词 + 全角输入三种混用，
以及反方向护栏：**没有"分隔符待定"时绝不展开**（否则字母一落屏就整段被替换，用户没法接着打）。

---

### 顺带清掉的两处"第二套色源"

· `GestureOptions.TrailColor`（出厂 `#3B82F6`）**从来不上屏**，只剩给分键取色框当初始色。
  注释里写明它不许再被接回渲染，否则会变成第三套颜色的来源。
· `PathColorDrawing`（T2 的"正在画"色）两轮之前就停用了，注释同步到当前语义。

---

### 键位与行为变化（只有一条）

· 设置页「手势设置 → 轨迹颜色」的第二个色块，名字从 **已识别** 改成 **轨迹色**，
  含义从"认出来之后才用"改成"起手就用"。存量配置无需迁移 —— 字段没变，只是生效时机变了。

---

### 验证

· `--selftest` 全量：**8361 项通过 / 0 失败**（v1.7.99 是 8330 项；本版新增 31 条断言）。
· `--selftest --only=Qbar`：622 项全通过。`--selftest --only=TestGestures`：311 项全通过。
· 手工复验（真机）：深色系统下唤出 Qbar 的液态面板为深色雾、浅色系统下为浅色雾；
  设置里把「轨迹色」改成正红，按住右键起手即红、认不出来时收尾转灰；
  中文输入法下打 `；ipdv` + 空格能展开。

---

## v1.7.99 — 液态磨砂跟着深浅主题、轨迹色按配置上屏、全角触发符配输入法能展开



### 本版内容

用户报的三个缺陷。三条都不是"谁配错了"，而是**判据取错了维度** ——
现场看起来也都不像根因：

| 用户看到 | 实际坏在 |
|---|---|
| 深色系统下 Qbar 还是一张白玻璃 | 判"浅色还是深色"的那一行，在液态分支里**写死成 true** |
| 色块是红的，轨迹永远是灰的 | 取色把**出厂的 19% alpha** 一起贴了回去 |
| 全角 `；` 配输入法打 `ipdv` 不展开 | "这批候选是不是纯中文"拿**原始字符**判断，全角分号 U+FF1B 顶掉了整批 |

三条的修法都落在"换个判据"上，没有一条是加分支打补丁。

---

### 一、液态磨砂不跟随系统深浅主题

**现象**：系统在深色模式下唤出 Qbar，液态磨砂仍是近白玻璃 + 深色字，像一张白纸贴在深色桌面上；
系统切回浅色也不会跟着变回来（要关掉面板再开才偶尔生效）。

**根因（两处，第一处让判断本身失效，第二处让判断结果无处落地）**

1. `QbarWindow.LightForeground` 在液态分支里直接 `return true`。T1 当初为了让白字压在近白玻璃上
   过 4.5:1，把"浅色外观"当成了液态磨砂的**固有属性** —— 于是染色恒为近白 `0.95/0.96/0.99`、
   亮度恒为 `LiquidLightBrightness = 0.55`、字恒为深色，与系统主题、与面板主色都无关。
   用户把系统切成深色，这三样一个都不动。
2. 更彻底的一条：Qbar **从未订阅** `ThemeManager.ThemeChanged`。就算第 1 条判对了，
   已经开着的面板也不会重画 —— `PanelColor == "auto"` 的 `_panelColor` 是在构造/应用样式时
   读的 `Brush.SurfaceAlt`，主题换了没人叫它再读一次。

**修法**

- `LightForeground` 改成 `IsLightColor(_panelColor)`：`_panelColor` 来自 `ResolvePanelColor()`
  （`auto` 时读 `Brush.SurfaceAlt`），所以"浅色还是深色"这件事**由主题决定**，液态磨砂不再是法外之地。
  非液态那条路的取值与改造前逐字一致（`lightAppearance` 的两次使用点都跟着这个属性走）。
- `ResolveGlassLook` 深色一支：染色 RGB = **面板主色本身**（不是近白），亮度 = 用户档位原值，
  不透明度取 `max(LiquidDarkMinTint, MinDarkTintFor(三级字, 真实染色, 4.5))`。
  `LiquidDarkMinTint = 0.76f` 是**二分求解**出来的，不是拍的：按 `ipglass/src/shaders.rs:390-408`
  的合成式，纯白桌面最坏情况 `glass = 1.07×(1-a) + tint×a + 0.0325`
  （`0.0325` = litfield 0.025 + 颗粒 0.0072，**在染色之后**叠加），逐个试
  0.74 → 4.32、0.75 → 4.47、**0.76 → 4.63**，取第一个稳定过 4.5 的档。
  硬编码的 0.76 对**出厂**深色面板成立；用户把面板主色调浅时，`MinDarkTintFor` 会按真实染色
  **再解一遍**，只在更严时才生效 —— 两个数不会打架。
- 浅色一支的三个数（`0.95/0.96/0.99`、`0.55`、30% 下限）**一个都没动**。T1 在那一侧验过的对比度
  不能因为这次改动重新算一遍。
- 静态构造订阅 `ThemeManager.ThemeChanged` → `OnAppThemeChanged`：清空 `_styleStamp`，对所有
  **活着的** Qbar 窗口 `ApplyStyle()` + `RefreshGlassAppearance()`，且只对 `IsVisible` 的做
  （收起的窗口等下次唤起时自然按新主题出图）。
- 窗口用**弱引用表**登记（`_liveWindows`），`OnAppThemeChanged` 开头 `RemoveAll` 清死引用，
  窗口关闭时自己注销 —— 面板不会因为一条静态订阅被钉在内存里。
  `System` 模式下 `ThemeManager` 每秒轮询 `AppsUseLightTheme`（Windows 不通知），
  这条订阅是主题切换**唯一**会自动到位的一条路。

---

### 二、手势轨迹色不按设置走，起手到收笔都是灰

**现象**：设置里把「未识别」色挑成正红，色块显示是红的，画手势时整条轨迹始终是灰的；
只有认出来之后才变成已识别色（认出来那一拍轨迹同帧清空，所以实际上红色一次都没上过屏）。

**根因**：`ColorSwatch.PickRgba` 的语义是"取色框只决定**色相**，浓淡保留原值"，
它被**三处共用**（轨迹色、名称框底色、提示条底色）。而出厂
`PathColorNormal = "#00000030"` 是 **19% 黑**：

- 从它出发挑正红 → 存盘 `#FF000030` = **19% 的红**。19% 的红压在白桌面上就是一层灰粉，
  在深色桌面上几乎看不见 —— 用户说的"始终是灰色"。
- 色块那边有 `0x66`（40%）的显示下限，画出来是红的。

于是"色块是红的、轨迹是灰的"，看起来像"配置根本没生效"，实际是**同一个 alpha 被乘了两遍**。

核过但排除的：`ButtonTrailColors`（分键色）出厂是空字典，`_opts` 是活对象，
不存在"读的是另一份配置"；`ApplyPathColor` 的 alpha 只乘 `TrailOpacity`，没有别的衰减。
（分键色仍然优先于全局色 —— 这是设计行为，本轮加断言钉住。）

**修法**

- `ColorSwatch` 拆成两个**纯函数**：`ToKeepAlphaRgba`（保留原 alpha）与 `ToOpaqueRgba`
  （固定不透明），入口分别是 `PickRgba` / `PickOpaqueRgba`。抽成纯函数是为了自检能直接断言，
  不用真弹一个模态对话框。
- **只有轨迹色**改用 `PickOpaqueRgba`。名称框与提示条**必须**继续 `PickRgba`：
  这两处没有别的浓淡控件，alpha 是它们唯一的表达方式，出厂都是 19% 黑 ——
  强制不透明等于替用户删掉一个能调的维度（挑一次就变成一堵不透明的实色块）。
  这一条我第一版改错过（把共用的 `PickRgba` 直接改成恒不透明），被两个守卫断言逮住。
- 这个例外写进 `ColorSwatch` 类头（三条约定）与设置页文案：
  「取色后按 100% 不透明上屏，浓淡用上面的『轨迹透明度』调」。

**需要知道的一点**：老配置里**已经存下来**的低 alpha 值不会被自动改写（那是用户当时的选择，
自动"修正"会改掉他手动调过的浓淡）。从出厂色出发的，重挑一次色就是 100% 不透明了。

---

### 三、全角 `；` 配输入法打 `ipdv` 展开不了别名

**现象**：Qbar 里触发符用全角 `；`，开中文输入法敲 `ipdv`，别名不出候选；
同一个别名把触发符换成半角 `;` 就正常。而且同一台机上"有时能出、有时不出"。

**根因（三条，缺一不可）**

1. `HotkeyEngine.HasNonAsciiTrigger` 判的是**原始字符** `> 0x7F`。全角分号 U+FF1B 一进候选列表，
   整批就被判成"纯中文别名" → `authoritative = true` → `ReplaceWith(mirror)`
   **无条件覆盖物理缓冲**。而输入法组字期间屏幕末尾只有 `；`，`ipdv` 还在组字串里没上屏 ——
   证据正好被这一步销毁。半角 `;ipdv` 走的是后缀比对那条路
   （`Fold("；").EndsWith(Fold(";ipdv"))` 为假），缓冲留得住。
   所以"同样的打法两种结果，只由前缀是半角还是全角决定"。
2. 终止符（回车）之后 `Reset()` 会把**刚读到的**触发词一起丢掉。浏览器 / Electron / 新版记事本里
   `ImmGetContext` 拿不到上下文（`ImeCompositionText()` 恒为空），组字判据静默失效，
   于是"输入法提交上屏"被当成"用户敲了个回车"。
3. `SnippetPrefixOps` 的前缀比对是 `Ordinal`：`；ipdv` 在 `;` 前缀下判成"没前缀"，
   于是补一个半角 `;` 上去 → `;；ipdv`。每保存一次叠一个，而且列表里看不出来
   （显示时又剥掉一个）。这一条会让第 1、2 条的修复在"存过一次盘"之后重新失效。

**修法**

1. `HasNonAsciiTrigger` 改成**折叠后**再判（复用 `SnippetMatcher.IsAsciiOnly`），
   与候选过滤那边用同一把尺子（NFKC 把全角折成半角，逐字符 1:1，长度不变，
   所以"该删几个字符"的算法不受影响）。`authoritative` 另外要求 `_snippetBuffer.Length == 0` ——
   手上有物理证据时以证据为准，回读只用来补空。
2. 抽出纯函数 `SnippetBufferSurvivesTerminator(vk, compositionChars, mirrorReplacedBuffer)`：
   `VK_PROCESSKEY(0xE5)` 一律保留；回车在"组字串非空"**或**"回读刚换过缓冲"时保留；
   普通换行（两条都不成立）仍然清空 —— 不许把换行当成提交。
   `mirrorReplacedBuffer` 是"回读确实覆盖过缓冲"的记账，比"回读文本非空"更准。
3. `StartsWithPrefix` 改成折叠后比（`Fold(text).StartsWith(Fold(prefix), Ordinal)`），
   `Strip` / `Apply` / 陈旧前缀检测 / 换前缀迁移**四处一起**走这把尺子。
   已经存坏的 `;；ipdv` 下一次保存自愈成 `；ipdv`。

---

### 验证

- 编译 **0 错误 / 104 条唯一警告**，警告集合与 `v1.7.98`（`d806065`）**逐条 IDENTICAL**
  （新增 0、消失 0）—— 这一轮 11 个文件 +840/−70 没有引入任何新警告
- 自检 **8330 项通过 / 0 失败 / 按设计跳过 1 项**；本版新增 **57 条断言**
  - 液态跟主题（22 条）：`深色主题：主题里读得到 Brush.SurfaceAlt`、
    `两套主题的 SurfaceAlt 必须不同（否则后面的断言等于同一条）`、
    `深色 + 液态：判为深色外观（浅字）`、`深色 + 液态：染色 R 等于面板主色`、
    `深色 + 液态：染色不再是近白（旧行为 0.95/0.96/0.99）`、
    `深色 + 液态：亮度走档位原值 0.05（不是浅色那侧的 0.55）`、
    `深色 + 液态：出厂 31% 的染色被抬到下限（≥76%）`、`…不会失控到完全不透（≤78%）`、
    `浅色 + 液态：染色仍是近白 0.95/0.96/0.99`、`浅色 + 液态：亮度仍是 0.55`、
    `浅色 + 液态：出厂 31% 不受下限影响`、`浅色 + 液态：拖到 0 也被抬到 30%`、
    `深色 + 液态：主字（白）压在最坏玻璃上 ≥ 5.5`、`…三级字压在最坏玻璃上 ≥ 4.5`、
    `浅色那套深字压在深色玻璃上确实不达标（旧问题来源）`、`主题变化时 Qbar 收到重画通知` 等
  - 轨迹色（11 条）：`轨迹色：挑正红 → 存盘口径是不透明的红`、
    `轨迹色：不再继承出厂的 19% alpha（回归指向）`、`名称框底色：挑完保留原 0x30 的 alpha`、
    `提示条底色：挑完保留原 alpha`、`轨迹色存盘：重新读回来仍是 #FF0000FF`、
    `轨迹色渲染：Begin 之后主线 RGB = 配置的正红`、
    `轨迹色渲染：主线不透明度 = 配置 alpha × 轨迹透明度（100% → 255）`、
    `轨迹色遮蔽：配了分键色时**分键色赢**（右=#808080）`、
    `轨迹色遮蔽：没配的键回落到全局「未识别」色（不是分键的灰）` 等
  - 全角 IME（24 条）：`全角组字：屏幕只剩全角前缀 + 字母在组字串里 → 判据为真`、
    `回读权威性：全角前缀 + ASCII 字母不算中文别名（不覆盖物理缓冲）`、
    `回读权威性：中文触发词仍然算（必须靠控件文本）`、
    `终止符：组字串非空时的回车 = 提交上屏 → 保留缓冲`、
    `终止符：TSF 程序里读不到组字串，但回读刚换过缓冲 → 保留`、
    `终止符：普通换行（没组字、回读也没换内容）→ 清空（不许把换行当提交）`、
    `终止符：输入法提交键（VK_PROCESSKEY 0xE5）→ 保留缓冲`、
    `前缀往返：全角触发词 + 半角前缀 → 原样保留，不叠成 ;；ipdv`、
    `前缀往返：已存坏的 ;；ipdv 保存一次自愈成 ；ipdv`、`换前缀：全角前缀跟着旧前缀一起换掉` 等
- 断言是真的能红的：三条关键结论都是**独立重算**而不是复用被测代码 ——
  最坏玻璃的合成式在用例里按 `shaders.rs` 的常数重写了一遍（常量被改小，对比度三条立刻掉红）；
  前缀往返用 `ApplyAny`/`StripAny` 的公开入口跑，不是自己调自己。

### 已知遗留（不阻塞）

- `索引：取反词剔除对应条目`（P3，单独查根因）。本轮全量跑了两次，第二次为
  `8330 通过 / 0 失败`，`--only=QbarIndex` 连跑三次也全绿 —— 判为**非确定性 flaky**，
  与本版三条改动无关（这三条都不碰索引）。
- ipglass 6 个 `ffi_guard_unit` 导出 panic 在 C# 侧无感知（P4，WinExe 无控制台、只进 stderr）
- `en-US.json` 与 `Modules/HoldDrag/Loc.cs` 两套本地化重复维护（技术债）；
  本版新增的设置页文案是内联中文串，走的是既有的 `loc:T` 兜底路径
- 两条拖拽 flaky 与 `vk0xFC` 观测中（P4）

---

## v1.7.98 — 起手轨迹改回灰色、Qbar 首帧不再透明、平滑滚动恢复、Qbar 关键字不再被改名

### 本版内容

用户报的四个缺陷。四条**全部是确定性**问题（不是偶发、不是环境差异），其中"平滑滚动失效"
最严重：整场会话只有第一段动画会滚，之后每一格滚轮都被吞掉却一个像素都不动。

每条都写清「现象 / 根因 / 修法」，因为其中三条的根因和现象看起来不是一回事 ——
"轨迹是红色"其实不是配色选错、"玻璃晚出图"其实是线程没被叫醒。

---

### 一、手势起手/滑动阶段轨迹是红色，预期应为灰色

**现象**：按住起始键画手势，轨迹一上来就是彩色；滑出十几像素就变橙红。

**根因（两条一起踩，而且用户看到的"红"是第二条）**

1. `GestureOverlayWindow.Begin()` 铺的是 T2 拆出来的"正在画"色 `#FF3B82F6`（不透明蓝）。
   T2（同日更早）为对比度把"正在画"从"未识别"里拆出来，起手就铺蓝 —— 于是"一按住就是彩色"。
2. 更要命的一条：`GestureService.ApplyPreviewTitle()` 在**预览**阶段就调了 `MarkRecognized()`。
   `PickStroke` 只要越过 MinMove（30px）就**一定**给出"最像的那一条"，于是滑出 30px 的
   几帧之内轨迹就被换成"已识别"色 `#FF5900FF`（橙红）。用户说的"红色"是这一条。

**修法**

- `Begin()` 起手铺"未识别"灰（`NormalColor()`），起手到收笔全程灰。
- `ApplyPreviewTitle()` 删掉 `MarkRecognized()`：**预览标题 ≠ 认出来**。名字照常预览，
  只有松手结算 `SettleOverlay()` 那一刻才切已识别色 —— 而那一拍 `keepTrail:false`
  把轨迹同帧清空，所以红色不会再出现在任何还看得见的线上。
- `PathColorDrawing`（配置项与 `Wg2Color` 常量）**保留但停用**，标注【已停用，只为兼容老配置】：
  删属性会让老设置文件多一条"未知字段"，也白丢用户的取值；界面从来没暴露过它
  （设置页只有「已识别 / 未识别」两个色块），所以不存在"面板上调了没反应"。`DrawingColor()` 删除。
- 可读性（T2 当初的顾虑）由描边兜底：白色描边 75% + 黑色阴影 7.5% 的 alpha **不乘**主色 alpha，
  浅底靠黑阴影、深底靠白描边，19% 的主线也始终有轮廓。

---

### 二、Qbar 唤起时先出现"全透明、只剩文字"，随后才被玻璃盖住

**现象**：双击 CapsLock 唤起 Qbar，先看到一块完全透明、只有文字的样式，过一会儿才被玻璃盖住。

**根因（两件事叠在一起，缺一不可）**

1. **玻璃出图被拖到最坏 1 秒。** 架构 2.6 把收起后的等待从 `Sleep(25)` 换成
   `_glassWake.Wait(1000)`，但 `StartGlassLoop()` 只置了 `_glassRunning` 就往下走 ——
   置完之后那句 `if (_glassThread is { IsAlive: true }) return;` 在"第二次及以后唤起"时
   **必然**命中（线程一直活着），于是没有任何人 `Set()` 把线程从 1Hz 的等待里叫醒。
2. **底板那段时间是个洞。** 底板颜色只有一个用途：命中测试留 1/255（不能是 `Transparent`，
   否则分层窗口按像素 alpha 走、鼠标直接穿过去 —— 2026-11-30 那次"面板拖不动"）。
   它没有"玻璃还没出图"这个概念，所以窗口已经 `Show()` 出去、玻璃一个像素都没有时，
   屏幕上就是一块全透明 + 一行字。

**修法**

- `StartGlassLoop()` 置完 `_glassRunning` **立刻** `_glassWake.Set()`；消费侧 `Wait` 之后
  `Reset()`（不然事件常亮 → 收起状态下变成一条满速空转的线程）。玻璃首帧因此落在
  **一帧**（≤33ms）内，而不是最坏 1 秒。
- 新增 `_glassFirstFrame`：玻璃没出图时底板用 `PendingGlassTint()` = `0x38` + 面板主色
  （**和玻璃同一份染色**，观感等价于"少了一次模糊"，既不是白板、也不是全透明）；
  玻璃真出图后（3 帧强制真出图走完且 `rc>=0`）由 `OnGlassFirstFrame` 换回 `GlassHitTint()`
  = 1/255 黑。之后的每一帧与改造前逐字一致。
- 玻璃整层被撤（锁屏 / 远程桌面 / 驱动重置连续 30 帧抓不到桌面）时**反向**顶回染色 ——
  没有玻璃时绝不留一个洞。
- `OnGlassFirstFrame` 顺带记一行"首帧等了多久"（≥60ms 才写）：这是这类回归唯一的现场证据，
  正常热路径不写日志。

---

### 三、平滑滚动失效

**现象**：设置里"平滑滚动"是开着的，状态行接管计数也在涨，但滚轮一点缓动都没有。

**根因**：确定性 bug，`SmoothScrollService.StartTimerLocked()` 的守卫是
`if (_timer != null) return;`。

定时器在 2026-12-03 被改成**常驻**（只 `Change`、不重建；跑完 `StopTimerLocked` 只
`Change(Infinite)`、不 Dispose），可这个守卫还是"每段各建一个、跑完 Dispose"时代的写法 ——
常驻之后它**恒为真**。

结果：一次会话里只有**第一段**动画会滚（那时 `_timer` 还是 null）。这一段走完表被停到
Infinite，**再没有任何代码把它排回来**：此后每一格滚轮都被 `OnWheel` 吞掉、脉冲堆在队列里
永不推进，屏幕上 0 像素；一直拖到回响判死（`EchoLooksDead`）才退化成原生滚动。
所以表现是"平滑滚动失效"，而开关、计数、日志全都是"正常"的。

**修法**

- 守卫改成认「**表在不在跑**」而不是「对象建过没有」：新增 `_timerArmed`，
  `StartTimerLocked` 只在"已排上"时提前返回，否则重排一次并重探帧间隔
  （`FrameIntervalNow` 自带 10 秒缓存，换显示器/改刷新率能跟上）；
  `StopTimerLocked` / `Dispose` 一并把它放下。
- 顺带两个同类隐患（同一段链路，表现同样是"开了没效果"）：
  - `AppHost.RetryScrollAttach()` 的补订定时器原来是**局部变量** + 一句 `GC.KeepAlive(timer)` ——
    那句只保证"到这一行为止还活着"，方法一返回就没根，`System.Threading.Timer` 被 GC 收掉
    回调永远不来。改成字段 + 显式 `StopScrollAttachTimer()`。
  - 它的判据原来是"`Gestures.Hook` 非 null"，但 G5 之后 `Hook` 有两层意思：**对象在 ≠ 表装着**。
    装失败时照样判"补上了"、订死在一只没有事件的钩子上，而 `Scroll.Installed` 随即为 true、
    设置页显示"已接上"。改成必须 `MouseHookInstalled: true`，并每次重试顺手
    `EnsureMouseHook()` 自愈（全仓只有一处 `ScrollWheelEvent?.Invoke`，就在进程内那条
    WH_MOUSE_LL 的泵里；钩子宿主只接管键盘，所以这个判据是准确的）。

**证据**：新增用例用**两次独立手势**钉住（只测一次根本测不出这个 bug —— 旧自检就是这么漏掉的）。
把守卫改回 `if (_timer != null) return;` 重新编译，同一条用例立刻报
`第二段…期望 120，实际 0`、`合计 期望 240，实际 120` —— 与用户看到的现象一致。

---

### 四、Qbar 关键字 `bl` 被改回 `bilis`

**现象**：把「哔哩哔哩搜索」的关键字改成 `bl`，下一次启动（或"重新加载配置"）又变回 `bilis`，
改几次回去几次。

**根因**：`ResolveLegacyQbarKeyConflicts`（gh→github / bili→bilis / bl→bilis）在
`MigrateBuiltinWebAndRun()` 里**无条件调用**，而后者**每次读配置都跑**（首次 `Load`、
只读 `TryLoadFile` 都算）。同文件其它迁移（`BuiltinEnginesVersion` / `BuiltinWebVersion` /
`BuiltinRunVersion`）全都有版本门禁，只有这一条漏了。

**修法**

- 新增 `AppSettings.QbarKeyVersion` + `DefaultSettings.QbarKeyVersion = 1`，
  走 `ResolveLegacyQbarKeyConflictsOnce()` 门禁：老配置（0）只跑**一次**，跑完推版本；
  新装配置在 `DefaultSettings.Create()` 里直接标记为已完成。
- `SettingsStore.CopyScalars` 一起拷这个字段 —— 漏了它，从备份恢复之后门禁退回 0，
  清理又会跑一遍。
- **`bl` 那条规则整条删除**（`gh` / `bili` 保留）。只加门禁不够：用户完全可能先在
  v1.7.97 里把关键字改成 `bl`（那时门禁还是 0），再装新版启动 —— 那"最后一次"照样会把
  他刚改的 `bl` 改回 `bilis`，用户会说"更新完还是变成 bilis，根本没修好"。
  删掉的理由：`gh` / `bili` 是**不可能有歧义**的历史键（新版内置表里只有 `github`、
  B 站搜索只有 `bilis`），而 `bl` 现在是内置表里的 **Bluesky** —— "谁该拿 `bl`" 是
  用户的选择，不是迁移能替他决定的。而且这条规则自加入起每次都跑，所以任何配置里
  还留着的 `bl`（B 站）只能是用户**在上一次启动之后**亲手设的。
  删掉不会丢东西：`bilis` 本来就在内置搜索表里，`MigrateBuiltinEngines` 会按 Key 补进老配置。
- 迁移判据必须同时看**值含 `search.bilibili.com`**：内置表里本来就有一个 `bl`（Bluesky），
  只按 Key 判会把它误伤 —— 这是这条迁移最危险的地方。

---

### 验证

- 编译 **0 错误 / 52 条唯一警告**（与 v1.7.97 提交时逐条一致：新增 0、消失 0）
- 自检 **8273 项通过 / 0 失败 / 按设计跳过 1 项**；本版新增 **25 条断言**
  （其中 1 条是 `catch` 里的异常兜底，正常路径不执行 → 实际多跑 **24** 项）
  - 起手灰：`起手：轨迹是灰的（R=G=B）`、`起手：用的是「未识别」色的 alpha`、
    `起手：不再有「正在画」单独配色的入口（DrawingColor 已删）`
  - Qbar 首帧：`首帧底板：顶住色有底色（alpha = 0x38）`、`…跟面板主色同色相（不是白板）`、
    `…不是全透明`、`玻璃出图后：命中色是 1/255`、`…必须是黑色系`
  - 平滑滚动：`两段滚动：第一段滚满一格`、`…第一段走完表确实停了`、`…队列已清空`、
    `…第二段也必须滚满一格`、`…两次合计 240 像素`
  - Qbar 关键字：`…bl（B 站）永不改名、也不被移除`、`…用户手改的 bl 不再被改回去`、
    `…孤零零的 bl（B 站）同样不动`、`…第二次读配置什么都不做`、
    `…网址 gh 与 github 重复时移除旧 gh`、`…孤零零的网址 gh 仍会改名为 github`、
    `…搜索 bili 与 bilis 重复时移除旧 bili`、`…孤零零的搜索 bili 仍会改名为 bilis`、
    `…新装配置直接标记为已完成` 等 11 条
- **变异验证**（针对第三条）：把 `StartTimerLocked` 的守卫改回 `if (_timer != null) return;`
  重新编译，新用例立刻 `[FAIL] …第二段 期望 120，实际 0` —— 证明这条断言真的能抓住回归，
  而不是"写完就是绿的"。

### 已知遗留（不阻塞）

- `索引：取反词剔除对应条目`（P3，确定性输出「取 0 条」，单独查根因）
- ipglass 6 个 `ffi_guard_unit` 导出 panic 在 C# 侧无感知（P4，WinExe 无控制台、只进 stderr）
- `en-US.json` 与 `Modules/HoldDrag/Loc.cs` 两套本地化重复维护（技术债）
- 两条拖拽 flaky 与 `vk0xFC` 观测中（P4）

---

## v1.7.97 — 按住拖拽的刷新节流补回真功能 + 上一轮审查修复合入

### 本版内容

上一轮全方位审查（`docs/audit-2026-12-04/` 六份报告）的修复成果，加上 G-11 的补完，一起发版。

### G-11：设置页承诺了一个不存在的功能

**现象**：「按住拖拽」的文案里留着「拖动过程中的刷新节流」「自动会按当前显示器的刷新率决定」
「跟随屏幕：按实测刷新率节流（本机 144）」等 8 条说明，但**实现代码已被删除** ——
全仓 `RefreshRate` 0 处引用、`GetRefreshRate` 0 处调用。用户看到选项、调了却毫无反应。

**修法：按上游 AltSnap 的方式补成真功能。**

- 节流插入点对应上游 `hooks.c:1496`：`SetWindowPos` + `WM_SYNCPAINT` 之后、函数返回之前。
  上游 `hooks.c:879`（`EndDeferWindowPosNow`）在本项目**没有等价路径** ——
  本项目不用 `BeginDeferWindowPos` 批量定位，每帧都是单次写，所以只有一个插入点。
- `ASleep` 的**高精度实现照搬**（`unfuck.h:490` → `Native.AccurateSleep`）：
  `>15ms` 走裸 Sleep；`≤15ms` 用 winmm `timeBeginPeriod` 把精度从 ±10ms 压到 **±1.5ms**。
  没有简化成 `Thread.Sleep` —— 那样就丢了上游的精度保证。
- `RezTimer` 联动照上游 `hooks.c:6762`（`if (conf.RezTimer) conf.RefreshRate=0;`）：
  RezTimer 模式自己已按事件时间戳抽帧，不叠第二层节流。

**语义与上游逐条对齐，不多不少：**

| 上游有的 | 本项目 |
|---|---|
| `UCHAR RefreshRate`，**毫秒**，`0 = 不限制` | ✅ 存毫秒，0–255，毫秒直通无换算 |
| 出厂 `{ "RefreshRate", 0 }` | ✅ 出厂 0 = 不节流 |
| 上游**没有**自动/跟随屏幕模式 | ✅ 不做（`RefreshMode` 字段不存在） |
| 上游**没有**下限钳制 | ✅ 不做（只有上限 255） |

**顺带修掉一处文案不一致**：`Loc.cs` 的英文是 "Refresh throttling **while** dragging"，
`en-US.json` 是 "…**during** dragging" —— 两处对不上，已统一。

### 一处需要知道的取舍

节流**跑在钩子回调线程上**（`WriteWindow` 是同步的，这正是"跟手"的来源）。
节流值填到最大 255ms 时，最坏一帧 = `SendMessageTimeout` 120ms + 255ms = **375ms > 300ms 摘钩线**
（`ActionQueue.cs:7`、`HookHost.cs:22`），可能让系统摘掉键盘钩子、表现为按键失灵。
**上游同样存在这个问题**（上游 `UCHAR` 也能填 255），所以本版**没有加钳制** ——
加了就比上游窄，属于自己发明。改为在设置页写明风险阈值 **180**
（= 300ms 摘钩线 − 120ms `SendMessageTimeout` 上限，有依据而非拍脑袋）。
出厂 0 不节流，**升级后拖拽时序一个字节没变**；熔断一旦触发，那 120ms 不再发生，风险消失。

### 验证

- 编译 **0 错误 / 52 条唯一警告（与基线逐条 diff 一致，新增 0、消失 0）/ 0 MSB**
- 自检 **8253 项通过 / 0 失败**；其中刷新节流 26 条断言、按住拖拽 232 条断言全 PASS
- 三个历史拖拽 flaky（缩放序列 ①②③、抓右边框）**未复现**
- 出厂不节流，升级路径零时序变化

### 上一轮审查修复（同批合入）

45 文件 +3400/−346，P1/P2 全部闭合，包括：BUG-11（`TrailingTriggerLength` 语义被换成前缀、
后缀 `pdv` 永久残留）、BUG-03（手势去重判据漏看动作/名称/Enabled，用户手势静默丢失）、
BUG-05（`NativeHook._started` 无 volatile 无锁）、BUG-01（Raw Input 把自注入键当物理键重放）、
BUG-07（`SendCount` 静默期返回假成功）、T1（深色主题 Qbar 主文字对比度 1.71:1 → 6.65:1）、
`AltDragSink.cs:1526` 的 12-03 roadmap P0-3（`0u` flags + `painted == IntPtr.Zero` 二义判定）等。
完整清单见 `docs/audit-2026-12-04/06-fix-verification.md`（F.1~F.36）。

**剪贴板保护**：自检新增**四态哨兵串门禁**（Clean / LeakedThisRound / PreExisting / Unreadable），
逐串区分而非整段短路 —— 残留的串 A + 本轮新漏的串 B 会先命中 B 判红，不会因历史残留永久假红。
全仓零绕过门面调用（CI 守卫 + `IsMemory` 断言双重把关）。

### 已知遗留（不阻塞）

- `索引：取反词剔除对应条目`（P3，确定性输出「取 0 条」，发版后单独查根因）
- ipglass 6 个 `ffi_guard_unit` 导出 panic 在 C# 侧无感知（P4，WinExe 无控制台、只进 stderr）
- `en-US.json` 与 `Modules/HoldDrag/Loc.cs` 两套本地化重复维护（技术债）
- 两条拖拽 flaky 与 `vk0xFC` 观测中（P4）

---

## v1.7.96 — Qbar 弹窗里打别名完全不展开

### 现象

在 Qbar 搜索框里打 `;ipdv` 再按空格，期望那段别名展开，实际**什么都不发生**；
接着打别的东西时反而会乱（内容被插到半个词中间、或者少字）。

### 根因：三条叠在一起

1. **Qbar 在前台时，低级键盘钩子收不到任何回调。**
   导出的明文日志里是 `钩子自检失败，且 Raw Input 收到 24 个按键而钩子 0 个`——
   钩子句柄有效、泵线程活着，系统就是不投递（句柄和线程都没问题，`docs/fix-qbar-snippet-2026-12-03.md`
   已确认不是超时摘钩）。这一条属于 OS / 安全软件层面，本轮不去碰它。
2. **Raw Input 兜底是"事后补喂"，时序必然错。**
   日志：`钩子静默期间 Raw Input 收到了 14 个按键，补喂给引擎并启用兜底` → `补了 14 颗、丢弃 16 颗`。
   也就是说用户打完 `;ipdv ` 两秒之后，那串**过期**的键才被倒进片段缓冲区，
   于是展开发生在用户已经接着打别的东西之后 —— 用户看到的就是"没反应 + 之后乱掉"。
3. **`ForegroundProcess` 永远是上一个别的程序。**
   每条诊断都是 `fg=mydouyin.exe own=0`，即使 Qbar 明明在前台。原因是
   `ForegroundWatcher` 的 `SetWinEventHook(..., WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS)`：
   跳过本进程，本进程窗口成为前台时**不触发事件**，`Current` 保留旧值。
   连带后果是 `HotkeyEngine.OwnWindowInputMode`（靠 `ForegroundProcess == 本进程名` 判断）
   **恒为 false**，整整一条"自家窗口时改走 Raw Input"的兜底通道是死代码。

### 修法

**核心：Qbar 的输入框是本进程的 WPF TextBox，展开别名不需要走"全局钩子 + 物理键缓冲 + 回退删字 + 剪贴板粘贴"那条链。让它就地展开。**

- **Qbar 自己负责在自己输入框里展开**（`UI/Windows/QbarWindow.xaml.cs` + 新增 `Core/Qbar/SnippetInlineExpand.cs`）：
  输入框尾部命中某条别名触发词 + 分隔符时，直接把「触发词 + 分隔符」换成片段正文，光标置到末尾。
  匹配规则**整条复用** `SnippetMatcher.MatchSpan`（全角折叠、大小写不敏感、最长优先、词边界一条不落），
  不另写一套 —— 否则同一个触发词会在面板里能触发、在记事本里不能。
  `AllowedIn` 的 process 传 `null`（面板自己就是前台，拿 `inputplus.exe` 去比用户的 `code.exe` 只会一条都不匹配；
  这正是匹配器里既有的"拿不到前台就放行"语义，而"只在某程序里展开"依然由引擎在目标程序里负责 —— 粘贴不经过片段判定）。
- **两个入口，一条判定**（`SnippetInlineExpand.TryApply` 是唯一的判定实现，
  两个入口只是把"分隔符有没有落进控件"这个差别告诉它；`TextChanged` **自己**收不住，别误会成"监听文本变化就够了"）：
  - 入口一 `PreviewKeyDown` 拦空格：没在输入法组字时当场展开并吞掉这颗空格（连空格都不会闪一下）；
  - 入口二 `TextChanged` / 组字提交：尾部真的带着分隔符，或者**刚刚按过分隔符**。
    时间窗按情况分两档：不组字 800ms（那颗空格真的落进控件，几十毫秒就判完）；
    **组字中 2500ms** —— 组字时主次会颠倒（空格先到，输入法把组字串拖到 2 秒后才提交，
    实测日志：空格 41.473 时文本还只有 `；`，字母 43.484 才落进控件）。
  为什么要时间窗而不是一个 bool 标志：实测这颗空格前后的事件顺序完全不受我们控制 ——
  组字时 `e.Key = ImeProcessed / e.ImeProcessedKey = Space` 而 `Input.Text` **已经**含组字字母；
  空格按下后控件文本会先回到"只有前缀"的样子再补全
  （`…）。；ipdv`（空格按下）→ `…）。；` → `…）。；ipdv`），中间那条判不出东西；
  提交那一下**不保证**产生 TextChanged。
  （顺带更正一处实测口径：每轮之间偶尔多出来的那一个 `；` 是**下一轮的 `;` 已经落进去了**，
  不是"本轮的空格变成了 `；`"。这条一开始写错了，已按复核结果改正。）"读到就清"的 bool 在这种乱序里必然被某条早到的路径吃掉（实测就是如此），
  换成"最近 N 毫秒内按过分隔符"之后，任意一次文本变化落在窗口里都能重新判一次。
- **组字期间绝不拦那颗空格**：那一下是输入法用来提交候选的。拦掉的实测后果是用户的拼音卡在半空、
  面板里留下一串 `i'p'dv';'i'pd'v` 残骸。所以只记时刻、让输入法照常提交，等文本落定再判。
- **引擎让出片段展开**（新增 `Core/Input/SnippetScope.cs`）：进程级静态闸门（纯静态、无 UI/IO、嵌套计数、进出成对、可 Reset），
  形式与 `PopupInputGate` 一致。`HotkeyEngine.ObserveSnippet` **第一行**检查它，开着就
  `_snippetBuffer.Reset()` + `DisarmSnippetSpace(...)` + `return false` —— 只关"片段"这一件事，
  触发键 / 层 / 改键 / 手势一条都不受影响。Qbar 在 `Open` 进、`HideQbar`（早退分支之前）/`OnClosed` 退，
  用 `_snippetScopeHeld` 保证进出成对（`Open` 会被"淡出没播完又被唤出"重入，只靠计数会永久卡住闸门）。
  进入接管态时还要 `HotkeyEngine.YieldSnippetToPopup()` 做一次现场收尾：清缓冲、作废排队中的展开、
  **撤掉原生层的预装吞空格** —— 不撤的话用户在搜索框里按的空格会被 iphook 在原生层吃掉，
  连 TextBox 都收不到，就地展开永远等不到那个分隔符。
- **前台监听修好**（`Core/Windows/ForegroundWatcher.cs`）：去掉 `WINEVENT_SKIPOWNPROCESS`，保留 `WINEVENT_OUTOFCONTEXT`。
  选"去掉标志"而不是"保留标志 + 加一条直接信号"，理由是后者要改 N 个窗口 × 2 条路径，
  漏掉任何一个的表现都是"那个窗口里键全丢"（这个 bug 已经修过三次）；而一条通路只有一个事实来源，
  排查时 `fg=inputplus.exe` 直接可见。下游唯一需要照顾的是"层规则按进程名匹配"：
  `AppHost.OnForegroundChanged` 对"前台是自己"显式早退（只更新 `ForegroundProcess`，不动叠加层、不弹提示），
  否则唤起 Qbar 会闪一次「已回到基础层」、关掉又闪一次「已切到第 3 层」，而且叠加层状态被反复重置。

### 顺带清理

- `HotkeyEngine.Triggers.cs` 的临时诊断预算（默认 500 行）改回 `CLP_SNIPDBG=1` 门控；
- `AppHost` 的 `[RAW诊断]`（每颗 Raw 键打一行）与 `AppHost.HookHost.cs` 的 `_rawDiagLeft` 删掉，
  `Engine.FeedFromRaw(vk, down, physical)` 的调用保留；
- `OwnWindowInputMode` / `OwnProcessName` / `physical` 参数保留 —— 它们是上一轮的正确方向，现在真的生效了；
- 新增默认关闭的诊断 `CLP_QBTEXT=1`：每次文本变化写一行 `[Qbar文本] 文本=[…] 待分隔符=… 组字=… 命中=…`，
  现场只靠用户描述分不清"文字没进控件 / 尾部没分隔符 / 匹配不上"这三种情况，这一行能把它们分开。

### 验证

- Debug / Release 均 **0 error**（各 104 个既有警告）。
- 全量 `--selftest`：**通过 8122 项 / 失败 0 项 / 按设计跳过 1 项**，退出码 0；
  `--only=QbarSnippet` 新增 61 项全绿（闸门语义、就地展开规则 18 组、引擎"让出/交回"）。
- 端到端（沙箱里用用户自己的设置、`SendInput` 打 `;ipdv` + 空格；**冷启动第一遍**）：

  ```
  22:37:07.132 [Qbar按键] 空格 key=ImeProcessed(155) ime=Space(18) 组字=True 文本=[；ipdv]
  22:37:07.137 [Qbar文本] 文本=[；] 待分隔符=1 组字=False 胶囊=0 只读=0 条目=14 命中=否
  22:37:07.138 [Qbar文本] 文本=[；ipdv] 待分隔符=1 组字=False 胶囊=0 只读=0 条目=14 命中=;ipdv
  22:37:07.138 [Qbar] 片段展开：;ipdv → 390 字（就地替换，不走注入）
  22:37:10.994 [钩子] 钩子静默期间 Raw Input 收到了 14 个按键，补喂给引擎并启用兜底
  ```

  **这一次展开发生在冷启动的**第一遍**，而且比"Raw 兜底启用"早 3.8 秒 —— 完全不依赖任何按键通路
  （首轮能不能命中取决于输入法提交时机，见下）。
  其中 07.137 那一行是关键证据：空格按下之后控件里的文本是 `；`（组字串提交前一刻的样子），
  再下一次才变成 `；ipdv` —— **那颗空格从头到尾没有作为字符落进控件**。

  同一次运行里引擎那条链**一条 `[片段]` 日志都没有**（`grep -c "片段\]"` = 0）。
  **同一个 e2e 脚本连打 3 轮，人类打字节奏（按住 55ms / 字间隔 120ms）下稳定 3 次展开；
  合成击键（18ms / 35ms，每字 53ms）下首轮约有一半机会不中。** 差异不在代码，在输入法：
  击键快于输入法收字时，字母还没进组字串，下一个字符就到了 —— 组字被丢掉，
  空格提交上来时只剩前缀 `；`，那一次判定自然没有触发词可匹配（日志里能看到
  `空格按下时 文本=[；]`）。这也是"首轮偶发不中"的唯一原因，与匹配逻辑无关，
  用户按人类节奏输入时不会遇到。
  `设置已加密但当前无法解密` 出现 0 次、`条目=14`；命中的轮次都在空格按下后 1~6ms 内完成。
- 记事本回归（同一沙箱、前台换成记事本）：引擎那条链照常工作、没被第 2 步误伤：
  `[片段] 展开=;ipdv 可见=5 计划删=5 实发=5 空吞=是 …` → `片段展开：;ipdv → 390 字，删除 5/5 字`，
  且这条运行里 `[Qbar] 片段展开` 出现 0 次（两条链各管各的）。

## v1.7.89 — 右 Alt 层失效、Qbar 里别名不生效

### 右 Alt（或右 Ctrl / 右 Win）当触发键时，层里所有绑定都不生效

按住右 Alt 再按 W，期望执行层里 `W` 的功能，实际**打出了一个 w**、功能没跑。

原因是两件事叠在一起：

1. **触发键自己算进了组合键**。按下右 Alt 时，它被记成"Alt 正按着"，于是层里的 `W` 被拼成 `Alt+W`（`caps_lalt_w`），而绑定是 `caps_w` —— 查不到。更隐蔽的是右 Alt 在很多键盘上是 **AltGr**，系统还会合成一个假的 Ctrl，于是实际拼的可能是 `Ctrl+Alt+W`。
2. **原生吞键表的掩码对不上**。层内绑定的掩码语义是"只在修饰键处于这一态时才吞"，`caps_w` 的掩码是"无修饰键"。右 Alt 按着，掩码必然不匹配，于是这个键**绕过吞键表直接漏给了前台**。

现在：触发键自己的修饰位不再算进组合键（AltGr 那个假 Ctrl 也显式清掉）；推吞键表时把那一位并进掩码。CapsLock / Tab 这类非修饰触发键的层**逐位不变**。

> 附带说明：右 Alt 一旦配成触发键，它就不再是 AltGr —— `@`、`€` 这类需要 AltGr 的字符打不出来。这是"把它改成触发键"的固有代价，本次没有改变。

### Qbar 搜索框里打别名没反应

不是匹配器的问题：**键盘钩子在 Qbar 打开后静默失联了**——句柄还在，但系统不再回调，引擎一个按键都收不到，所以既不命中也不报错（日志里连一行都没有）。

钩子为什么会失联，本轮没有定论（现象与"安全软件掐掉提升进程的钩子"一致）。这次修的是**失联之后不能变成哑巴**：

- 之前有三处判据把问题放大：Raw Input 兜底在"提权 + 中继宿主"这一格被关掉了；钩子计数读的是宿主那边的值（恒为 0），于是每场会话误报两次"钩子被摘"；判死后又把"重装钩子"发给根本不装钩子的宿主，永远修不回来。
- 现在：谁装钩子谁负责重装；真判定失联时在本进程重装，并把失联期间 Raw Input 看到的那串按键**按原顺序补喂**回引擎——你正在打的 `;ipdv` 因此仍然是完整的，下一次空格就能命中。
- 补喂有 64 键上限，且只要钩子计数动过就清空（那些键已经进过引擎），避免重复消费。
- Qbar 在"钩子在本进程"时不再另装一条自己的鼠标钩子。

### 验证
- 全量 `--selftest` **8046 项 / 0 失败 / 按设计跳过 1 项**；`--only=Snippet`、`--only=Input`、`--only=Alias`、`--only=HookHostGate` 全绿。
- 端到端：修复前在 Qbar 里打 `;ipdv`+空格，日志 0 条 `[片段]`；修复后 `展开=;ipdv 实发=5 → 片段展开 390 字`。记事本回归无重复展开、无补喂。
- Debug / Release 各 0 error。


## v1.7.88 — 别名与手势：两处"看着像小毛病、实际很难受"的修复

### 别名（文本片段）：不再多删，也不再留符号

一句话：**以前靠"猜那个空格有没有上屏"决定删几个字符，现在让空格根本不落屏。**

| 现象 | 原因 | 现在 |
|---|---|---|
| 展开后屏幕上残留 `;`（触发符号没删） | 空格被引擎判定为"已吞掉"，但原生钩子层并不执行 C# 的吞键决定，空格实际落到了前台；删除数按触发词长度算，于是删掉的是"关键词+空格"，符号留下 | 缓冲尾巴命中触发词时，把空格**临时并入原生吞键表**，打完就撤；删除数恒等于触发词长度 |
| 展开后正文前面少一个字符 | 上一版为修上面那条，在原生模式下无条件"多删 1 个"来抵消那个空格；遇到输入法把空格拿去提交组字（空格没上屏）时，就多吃了一个正文字 | 空格不再落屏，那 1 个不需要也不应该再删 |
| 大写打不出来（`;IPDV` 不触发） | 自 4.5.41 起匹配就是大小写敏感的（当时注释写明"`;Mail` 与 `;mail` 是两条"），不是回退 | 改为大小写不敏感；同时把"大小写变体算不算撞名"在草稿与体检里统一，避免建出永远触发不到的死条目 |
| 罕见情况下会一次吃掉一截正文 | "删完再回读、发现残留就补删"的自愈逻辑，主删后只等 70ms 就回读；目标程序还没消化那批退格时读到的是旧文本，于是又按整条触发词长度删了一遍 | 首次等待提到 120ms，连续读两次、**两次一致才删**；符号前缀部每轮只删 1 个 |
| 明文诊断文件 | 每次展开都在钩子回调里同步写用户输入 | 移出回调、默认不写（`INPUTPLUS_TRACE_SNIPPET=1` 才写），只记长度不记正文 |

**代价**：为换"绝不删正文"，每次展开的正文出现会晚约 0.19 秒（原来约 0.1 秒）。这个延迟是主动选择，不是卡顿。

### 鼠标手势

- **未识别手势的灰色轨迹停留 500ms → 250ms**。上游 WGestures 2 是"松手即清"，本项目 v1.7.17 曾加到 500ms 以便看清"未识别"三个字；250ms 与"命中后名称停留"对称，既不拖沓也不至于一闪而过。
- **重复手势会被自动合并**，并且现在**保留使用次数最多的那条**（以前是保留列表靠前的，等于随机）。合并会写日志说明删了谁、留了谁，并在合并前留一份 `settings.json.bak`；一次运行只提示一次。
- 去重以前只在启动时跑，**导入 / 恢复 / 界面保存都不跑** —— 这就是"手画 A 却执行 B"长期存在的原因之一。
- 手势新增 `UseCount` / `LastUsed`（老配置全是 0，所以第一次合并仍按列表顺序，用一段时间后才有区分度）。

### 底层

- 发布链路：CI 与 `csproj` 现在都要求 `ipidx` / `ipglass` / `iphook` 三个原生库齐备，缺一个直接构建失败。此前 CI 只编 `ipidx`，而 Release 构建硬性要求 `ipglass` —— 也就是说**推 tag 触发的打包从来跑不通**；`iphook` 更是没有守卫，缺了也照样出包，只是静默退回托管钩子，让 v1.7.68 的四项修复整批失效。
- `SendMessageTimeoutW` 补 `SetLastError`：前台权限探测（UIPI）以前读的是上一条 API 的残留错误码，结论随机。
- 后台手势预判改为遍历快照：以前后台线程遍历活集合，用户在设置页增删手势的瞬间画一笔会抛异常，这一笔手势静默不触发。
- 自检新增"按设计跳过"三态：便携模式（`INPUTPLUS_DATA`）下跑自检不再把"跳过"记成"失败"、不再误报红。
- `TextMirror` 出口统一拦窗口标题：Chromium/Electron 里 `WM_GETTEXT` 返回的是标题，以前被当成正文，"删干净了没有"实际上从未被校验。

### 验证
- `--selftest` 全量 **7974 项 / 0 失败 / 按设计跳过 1 项**；`--only=Alias` 135、`--only=Snippet` 255、`--only=Gesture` 391。
- Debug / Release 各 0 error / 104 warning。
- 已知边界：「后退」与「backspace」两条手势距离 0.049 仍大于 0.02 阈值，本次不合并，`后退` 依旧难以触发 —— 判据问题，留到下一版处理。


## v1.7.87 — 联想：再补 4 个稳定站点 + 自定义"一键预设"

### 新增内置引擎
| 引擎 | 接口 | 备注 |
|---|---|---|
| 淘宝 | `suggest.taobao.com/sug?code=utf-8&q=` | 带 Referer，国内直连 |
| 维基百科 | `zh.wikipedia.org/w/api.php?action=opensearch` | 标准 OpenSearch，稳定 |
| DuckDuckGo | `duckduckgo.com/ac/?type=list` | 需代理 |
| YouTube | `suggestqueries.google.com/complete/search?ds=yt` | 需代理 |

四个都走同一个 `HttpSuggestProvider`（地址不同、解析相同），失败一律退必应。
不再"一家一个类"——v1.7.86 已经有五份几乎相同的实现，继续复制只会让下一个人
以为加站点必须写类。

### 自定义接口：一键预设
自定义那四个框对普通用户就是白纸，所以加了「快速填入」下拉：
B 站 / 淘宝 / 维基 / YouTube 四条预设，选中即把地址与 Referer 填好（仍可改），
再点「测试」即可验证。也顺手把引擎回显从"按索引"改成"按 Tag"，
以后往下拉里插项不会让老配置指到别的引擎上。

### 验证
- `--selftest` 全量 **7821 项 / 0 失败**。

## v1.7.86 — 搜索联想：新增搜狗 / 360 / 自定义接口

### 新增
- **搜狗、360**：内置引擎，国内直连；两家接口返回形状不固定，统一走宽松解析，
  拿不到词就退必应（宁可给一份能用的，也不给空白）。
- **自定义接口**：设置里填 URL 模板（必须含 `{q}`），可带 Referer / Cookie / JSON 路径，
  用来覆盖 B 站、淘宝这类"看来源页"的站点。
  - 只支持 **GET + 无鉴权**；需要运行时签名的知乎（x-zse）、抖音（a_bogus）**明确不支持**；
  - 不填 JSON 路径时走宽松解析：把响应里的字符串字面量捞出来，跳过键名/URL/纯数字，
    只保留包含关键词的；
  - 带「测试」按钮：真跑一次，显示"成功 N 条 / 耗时 / 首条"或失败原因。
- `auto` 的域名映射补上 `sogou.com` / `so.com` / `360.cn`，跟随搜索源时能选对联想。

### 安全边界
- 模板只允许 http/https（`file://`、`localhost` 一类一律拒绝）；
- Cookie/Referer 只发给模板里的那个地址，不跟随跨域重定向、不带 Authorization；
- 解析失败/超时一律返回空，绝不弹错误、绝不打断输入。

### 验证
- `--selftest` 全量 **7820 项 / 0 失败**（新增 9 项解析器断言：对象数组/纯数组/JSON 路径/
  路径失配/模板校验）。

## v1.7.85 — 别名展开"删了触发词却没内容"（剪贴板还原得太早）

### 现场（14:19 实测日志）
```
14:19:16 [片段] 焦点是容器（Document）且只读标志为真：按可编辑处理
14:19:25 [输入文本] 写剪贴板失败：OpenClipboard 失败
14:19:37 [输入文本] 走剪贴板粘贴 长度=424
14:19:37 片段展开：;ipdv → 424 字
14:19:43 手势命中：粘贴并 Enter → 已发送 Ctrl + V → Enter
```
用户屏幕上：触发词被删掉了，内容一个字都没有；紧接着手动"粘贴并 Enter"也是空的。

### 根因
`TryPaste` 的顺序是：写剪贴板 → 发 Ctrl+V → `WaitForPasteConsumed()`（固定等 120ms）
→ **还原剪贴板**。Electron 收到 Ctrl+V 后先排队、再向剪贴板要数据，忙的时候 200ms 起步；
我们 120ms 就把剪贴板换回旧内容，等于把要粘贴的内容抽走 —— 目标拿到的是空。
手动粘贴也是空的，正是"剪贴板已经被还原"的铁证。

### 改法
- `PasteSettleMs` 120 → **260ms**（Electron/Chromium 实测需要 200ms 以上）；
- 保留"对方还开着剪贴板就继续等（最多 400ms）"；
- 粘贴结束时多写一行 `粘贴等待结束：对方读过剪贴板=True/False`，
  下次再出问题能一眼分开"对方没读"和"读了没插入"。

### 验证
- `--only=Clipboard` 23 项、`--only=Snippet` 208 项全过；全量 7814 项 0 失败。

## v1.7.84 — 菜单会话被误收：星标点不动 / 鼠标失灵（第二轮）

### 现场
1.7.83 之后仍然复现：附加菜单在屏上，星标点了没反应，紧接着鼠标左右键几秒失灵。
说明 1.7.83 那条"结束触发键会话"只解决了"层还挂着"的一半。

### 根因（会话代号泄漏）
`MenuSession.Close(generation)` 把 **0 当成"强制收"**。而菜单窗口的 `SessionGeneration`
默认就是 0 —— 只要窗口在拿到代号之前走完一次关闭（构造/Show 出错、被外部收窗），
那一句 `Close(0)` 会把**下一份刚开好的**会话一起收掉。
会话一关，钩子就不再对菜单 fail-open（`MenuSession.IsOpen` 为假），鼠标事件掉进
手势/层逻辑被吞：**菜单还在屏上、星标点不动、鼠标像死了、手势也时灵时不灵**。

### 改法
- `SafeClose`：只有 `SessionGeneration > 0` 才收会话；0 号窗口不再碰别人的会话。
- `ForceDismiss`：同样按代号区分，0 号才走强制收。
- 闸门 `DecideMenuGate`：**几何还没发布时改为"放行"**（原来是"不管"，靠后面那条
  fail-open 兜；中间任何一环出岔子就变成吞掉星标那一击）。
- 自检合同同步更新（三条断言改成新约定）。

### 验证
- `--selftest` 全量 **7814 项 / 0 失败**（闸门 6 条、会话 5 条全部按新约定通过）。

## v1.7.83 — 收藏：点完星标鼠标失灵 / 排序 / 空白表单 / 半圆选中态

### 1) 点星标后鼠标失灵（P0）
根因：菜单从层里唤出时（按住 Caps → 附加菜单），关掉菜单只会让"弹出物闸门"**恢复**层，
而层里没绑定的键（**包括鼠标左键**）一律吞掉。收藏对话框拿到焦点后，用户在对话框里
点按钮/输入框全被层吃掉 —— 体感是"点了收藏之后左右键失灵好几秒"，直到松手或
30 秒空闲看门狗踢掉层。
改法：星标分支在弹对话框**之前**调 `HotkeyEngine.ExitLayerForPopup()` 清掉触发键会话；
其它分支（点行执行动作）保持原样（"按住触发键连续操作"是层的正常用法）。

### 2) 收藏排序
新增 `Core/Qbar/FavoriteUsage`：按"次数×10 + 7 天内用过 +20 / 30 天内 +10"计分，
菜单里的固定项按分数排，同分保持设置里的原始顺序。热度单独存 `favorites-usage.json`
（不进 settings、不随备份同步）。点击时记一次，每 10 次/退出时落盘。

### 3) 收藏内容空白（WorkBuddy 里点按钮）
两个来源都会产出"全空表单"：程序分支在 exe 读不到、窗口标题也为空时，备注/关键字都是空；
网页分支在地址与标题都读不到时同样。现在依次退：标题 → 进程名 → 明确占位，
关键字跟着兜底，保证对话框里至少有一个可识别的名字。

### 4) 悬停选中态是半圆
菜单行高 24–28，而圆角取的是 `Radius.All = 12`（≈ 高度一半）→ 两端成了半圆。
新增 `Radius.Row = 6` 并用于 `MenuRow`，与 Chip 的观感一致。

### 5) 内存
收藏对话框关闭后走统一收尾（GC + 收缩工作集）。实测托盘空闲仍是 ~224MB WS / 139MB 提交
（主）+ 76/28（钩子宿主）；本轮没有再找到"不改功能还能砍"的大头，理由见下。

### 验证
- `--selftest` 全量 **7815 项 / 0 失败**（新增收藏排序与兜底 10 项）。
- 新增：`--only=Favorite` 全过。

## v1.7.82 — 常驻内存：两个预热浮层改成"按需建 + 空闲关"

### 现场
任务管理器里常驻 340~500 MB。实测（4K@200%，同一台机器）：

| 状态 | 工作集 | 内存(专用) | 提交 |
|---|---|---|---|
| 改前 托盘空闲 | 341 | 175 | 243 |
| 改后 托盘空闲 | 213 | **94** | 124 |
| 改前 Qbar+搜索 | 454~472 | 267~290 | 370~389 |
| 钩子宿主（子进程，未变） | 77 | — | 28 |

### 根因
1. 手势覆盖层启动就 `WarmUp()`：一个**全屏 3840×2160 透明分层窗口**，WPF 要准备三块
   31.64 MB 的整屏缓冲（DIB + 渲染目标 + 后缓冲）—— 提交 +64 MB，整场会话不释放。
2. 文件对话框浮层启动就 `Show()+UpdateLayout()`：它是本进程**第一个画中文的 WPF 窗口**，
   一次把 msyh.ttc、StaticCache、字形缓存、D3D 设备全拉起来 —— 提交 +54 MB。
3. 两处都是"为用户可能一整天都不用的东西预付"，而用户可能只划两三笔、只开两次对话框。

### 改法
- 新增 `Core/Memory/IdleReclaimer`（界面线程上的空闲定时器）与
  `Core/Memory/MemoryTrimmer.AfterHeavyWindowClosed()`（关窗后 GC + 收缩工作集）。
- 覆盖层：去掉开机预热，**第一次起手时懒建**；隐藏后 3 分钟没有新轨迹就 `Close()` 并回收。
  绘制/识别路径与上游 WGestures 2 一致，只改了窗口生命周期。
- 文件对话框浮层：去掉开机预热；`HideBar` 之后 2 分钟没有再次弹出就关窗回收。
- 索引历史副本（`.dirty/.loop/.storm*`，现场 1.09 GB）启动后后台清理，只删**一周没动过**的。
- 网页图标预热加熔断：连续 8 个站点失败就放弃这一批（实测断网时空闲 CPU 2.25%、
  每秒 10+ 次 HttpRequestException，日志里却一行看不到）；熔断不写 `.miss`。
- 图标缓存 `到顶整表清空` → `LRU 256` / Shell 图标 `FIFO 512`，避免"用着用着整屏闪一下"。
- 删除零引用代码：`FolderPeek.cs`(99 行)、`WheelGestureSession.cs`(176 行)、
  `Core/Native.cs`（只有一个没人调的 TrimWorkingSet）。
- `MemoryTrimmer` 移入 `Core/Memory/`，与 `IdleReclaimer` 归到一起。

### 不做什么（有依据的取舍）
- **没有**把索引空闲释放从 30 分钟压到 5 分钟：ipidx 的 `arm_merge_after`
  （`src/ipidx/src/lib.rs:179`）在**每次打开索引**后最多跑 6 批合并，而合并内存不受
  `memory_budget_per_thread` 约束（同文件记着一次 22.6 GB 事故）。压短等于让"偶尔搜一下"
  的用户每次都重付合并。真正该砍的"开机就打开"已由按需模式解决。
- **没有**动钩子宿主（第二个 .NET 进程，77 MB）：它要独立工程 + NativeAOT，
  属于下一步 P1-1，风险与收益都不适合和这批改动一起发。

### 验证
- `dotnet build -c Release`：0 错误（nullable 警告与改前一致）。
- `--selftest` 全量：**7805 项通过 / 0 失败**（新增 35 项：IdleReclaimer 13、LRU 11、索引清理 11）。
- 内存实测同一台机器同一数据状态：175 → 94 MB（专用工作集）、341 → 213（工作集）。
- 行为一致性：手势轨迹仍按上游三层笔绘制；浮层仍在对话框出现时显示，只是首个对话框
  多 30–50 ms 建窗；关窗后再次使用会自动重建（`Closed` 里已把字段置空）。

## v1.7.80 — 片段/别名在 Electron（DeepSeekHarness）里全部不展开

### 现场（12-03 11:50）
```
[片段] 焦点控件不可编辑（Document），跳过展开
[片段] 焦点控件不可编辑（Document），跳过展开
```
以前在同一个窗口里是能展开的（08:48 有 `片段展开：;ipdv → 424 字`）。

### 根因
`EditableTarget.AllowsTextInput()` 把 `ValuePattern.IsReadOnly == true` 当成"不能打字"的硬证据。
而 Electron / 浏览器把**整张网页**暴露成一个 `Document`，这个 Document 的 ValuePattern
报的正是 `IsReadOnly=true`（页面本身不可写）——于是片段判定"焦点不可编辑"，直接跳过。
容器控件的只读标志和"里面有没有输入框"根本是两回事。

### 改法
- 新增 `IsContainerControl()`：Document / Pane / Group / Custom / Unknown 一律视为容器；
- 容器的 ValuePattern.IsReadOnly **不参与判定**（按"拿不准就允许"处理），
  `Edit` 这类真正承载文字的控件仍然"只读 = 跳过"；
- 日志把原始只读值打出来（`（Document，只读=True）`），下次一眼能分辨。

### 验证
- `--selftest --only=Startup` 通过（新增三条容器判定）。
- 真机：在 DeepSeekHarness 输入框里打触发词，日志应出现
  `焦点是容器（Document）且只读标志为真：按可编辑处理（Electron/网页）`，随后正常展开。

---

## v1.7.79 — 点收藏卡住/键鼠失灵的三个阻塞点：工作集收缩、界面线程里的识别、SetForegroundWindow

### 现场（12-03 10:11，1.7.78）
- 点星标后卡住，随后几秒键盘鼠标失灵；
- 日志：`10:11:16 文件索引：按需唤醒` → `10:11:22 键盘钩子漏掉了 37 颗物理按键`
  → `10:11:26 已回收空闲内存页：732 MB → 3 MB` → `10:11:28 开菜单`。

### 根因（三条，全是"界面/输入线程上做了会阻塞的事"）
1. **启动 60 秒的 `TrimWorkingSet` 仍然在收缩工作集**（v1.7.75 只删了强制 GC，
   保留了 `SetProcessWorkingSetSize(-1,-1)`）。索引刚打开、私有内存 732MB 时，
   它把工作集打到 **3MB**；下一次输入全部硬缺页，而磁盘正被索引写满 ——
   键盘钩子超时被系统摘掉，点星标的那一下也跟着丢了。这是"卡住 + 键鼠失灵"的主因。
2. **`BeginFavoriteCapture` 在界面线程上调 `ForegroundFiles.GetOrRefreshAsync()`**：
   它要抢一把和后台扫描共用的锁，锁里做 `File.Exists`（网络盘掉线 = 十几秒）。
   v1.7.39 给「打开文件所在位置」修过同一个坑，收藏这条漏了。
3. **收藏框的 `BringToFront()` 调了 `SetForegroundSimple`**（即 `SetForegroundWindow`）：
   当前台是正忙的 Electron 时它同步等几秒 —— 这句跑在界面线程上，直接把"点收藏卡住"做实。

### 改法
- `TrimWorkingSet()` 改为**什么都不做**（保留方法兼容调用点，日志说明原因）。
  真正的内存回收交给"索引空闲释放"（关 writer、放映射），那才是把内存还给系统。
- `BeginFavoriteCapture`：`GetOrRefreshAsync()` 丢进 `Task.Run`，界面线程只做句柄抄录 + 派发。
- `FavoriteCaptureWindow.BringToFront`：只保留 `Topmost + Activate`，删掉 `SetForegroundWindow`
  （置顶已经足够把窗口摆到眼前，12-03 实测 topmost=True 且可见）。
- 索引唤醒后的目录快照 diff **延后 60 秒**再跑（watcher 已挂上，新增实时补；离线期间的变化晚一分钟没人感觉得到），
  避免和用户"刚打开搜索的第一下输入"抢 CPU/磁盘。
- 空闲释放回到 30 分钟：每次打开都会触发一次段合并，5 分钟一开一关等于反复烧内存。

### 验证
- `--selftest` 全量退出码 0（Favorite / QbarIndex 单独跑也过）。
- 真机：安装后启动 → 内存回到 ~260MB；打开一次 Qbar 触发索引唤醒后观察 90 秒内存曲线。

---

## v1.7.78 — GC 更积极地归还内存（ConserveMemory=5）

托盘常驻程序不需要"堆越大越省 CPU"的取舍：`System.GC.ConserveMemory = 5`
（runtimeconfig，等价于 `DOTNET_GCConserveMemory=5`）让 GC 更早收缩、把空页还给系统。
实测启动后私有内存比默认低几十 MB，没有可感的停顿；想更省可调到 9（CPU 代价更高），
想回到默认把这一项删掉即可。

---

## v1.7.77 — 收藏对话框"点了没反应"的真相：它开在了 Electron 窗口后面

### 现场（12-03 10:01，1.7.76 实测）
在 DeepSeekHarness 里按 Caps+Win 唤出附加菜单、点星标：
- 菜单 trace 有 `star:`；
- 日志有 `[收藏] Browser→Application 回退 … exe=DeepSeekRuntime.exe`；
- **但屏幕上什么都没有**。
枚举窗口才发现 `收藏到 Qbar` 窗口 `visible=True` —— 它建出来了，只是没有前台，
被 Electron 主窗口整个盖住。用户看到的就是"点了收藏什么都不发生"。

### 根因
星标点击成功后，`OnMiddleMenuClosed` 先关菜单，前台随即回到原来那个程序；
`ShowDialog()` 建出来的收藏框是一个**普通窗口**（无 owner / 非 topmost），
Windows 的前台锁定不允许后台进程把它抢到前面，于是它开在别人后面。
"有时候"能看见，是因为那几次按星标的时候我们进程还持有前台。

### 改法
- `FavoriteCaptureWindow.xaml`：`Topmost="True"`；
- `OnLoaded` 先 `BringToFront()`：`Topmost` + `Activate()` + `WindowService.SetForegroundSimple(hwnd)`；
- 收藏是用户主动触发的短暂模态框，置顶是合理代价。

### 验证
同一套合成输入（Caps+Win → 点星标）在 1.7.77 上：
- 对话框出现且 `WS_EX_TOPMOST`；
- 默认目标 = `D:\software\deepseekharness\DeepSeekRuntime.exe`；
- `%TEMP%\inputplus-favorite.log` 有 `star:` 一行。

---

## v1.7.76 — 收藏：Electron 里星标收的是"程序"而不是空网址；空闲释放缩到 5 分钟

### 现场（12-03）
- 在 DeepSeekHarness（Electron）里点星标，**没有收藏它的 exe**：对话框里是一个空网址，
  让你手填；有时点了干脆什么都没发生。
- 内存仍偏高（1.7.73 实测 608MB private / 796MB WS）。

### 根因
1. `FavoriteResolver.ResolveBrowser` 只要"窗口像浏览器"就按网页处理。
   Electron（DeepSeekHarness / 各种套壳应用）的窗口类同样是 `Chrome_WidgetWin_1`，
   于是被判成浏览器；它的地址是 `file:///…/app.asar/…` 或者根本读不到 ——
   对话框最后拿到一个不能用的网址，而用户要的是**这个程序**。
2. 星标点击在 1.7.75 之前依赖 `Button.Click`（要求按下真的到过按钮），
   按下丢一次就"点了没反应"；1.7.75 的窗口级兜底已经补上，但那一版还没装。
3. 索引虽然按需打开了，空闲释放还是 30 分钟 —— 用过一次搜索之后，写缓冲和 mmap
   会跟着常驻很久。

### 改法
- `ResolveBrowser`：**只有 http/https 才算网页**。其余（file: / devtools: / 读不到）
  一律退回"程序"那条路，收 exe；连 exe 都拿不到才保留手填网址。
  对话框会写明"这个窗口不是网页（Electron/本机程序），已按「程序」收藏它自己"。
- 空闲释放：文件名索引 30 → **5 分钟**，正文索引 15 → **5 分钟**（冷打开实测 224ms，敢关）。
- 1.7.75 的星标兜底（窗口级 `PreviewMouseLeftButtonUp` + 几何命中）与本版一起生效。

### 验证
- `--selftest --only=Favorite / --only=Qbar / --only=QbarIndex` 全过。
- 真机：DeepSeekHarness 前台唤出附加菜单 → 点星标 → 收藏框默认目标为
  `D:\software\deepseekharness\DeepSeekRuntime.exe`，关键字取程序名。

---

## v1.7.75 — 索引改成"按需打开、空闲释放"；启动不再整盘重扫；强制压缩 GC 撤掉

### 现场
- 常驻内存 500MB~1GB，用户原话"索引怎么能放内存里，需要的时候再出来"；
- 每次启动日志都有 `快照里的目录已不存在，整根重扫：C:\ / D:\`，跟着就是几十秒满核；
- 唤出附加菜单后键鼠失灵几秒（概率性）。

### 根因
1. **两套索引全程常驻**：文件名索引 + 正文索引各开一个 tantivy writer（每进程
   写缓冲 128MB），两份索引 mmap 300MB/190MB，用户一天里真正搜文件的时间只有几分钟。
2. **启动必定整盘重扫**：`CalibrateFromStamps` 只要发现快照里**任何一个子目录**不在，
   就把**整个根**标成重扫。17 万个目录里临时目录/卸载的虚拟盘随时会少几个 ——
   于是每次启动都把 C:\ 与 D:\ 各扫一遍（40 秒、峰值 537MB、几个核）。
3. **就绪前跑完整 diff**：按需打开时，17 万目录的快照 diff 挡在就绪前面，实测 47 秒。
4. **`TrimWorkingSet` 里两次 `GC.Collect(2, Forced, blocking, compacting)`**：
   在 500MB~1GB 堆上是一次全停，包括低级鼠标钩子线程；随后 `SetProcessWorkingSetSize`
   又把钩子代码页换出去，下一次输入硬缺页 → 回调超时 → 系统摘钩 → 键鼠失灵几秒。

### 改法
- `QbarIndex`：新增 `Arm()`（启动只上膛，绝不打开）与 `EnsureAwake()`；
  `Start()` 的语义改成"有人要用了"。查询入口先 Touch + 唤醒 + 最多等 4.5 秒。
  空闲 30 分钟没有任何查询 → `Stop()`（取消 worker、停 watcher、`TantivyApi.Close()`）。
  `CLP_INDEX_EAGER=1` 回旧行为；`CLP_INDEX_IDLE_SEC` 可调空闲时长。
- `QbarWindow.Open()` 只 `Arm()`，不再因为"打开面板"就加载 300MB；
  `StartFileQuery` / 设置页"重建"才是唤醒点。
- `CalibrateFromStamps`：只有**根本身**不存在才整根重扫；子目录消失交给 6 小时校准。
- 复用索引时**先挂 watcher + 置就绪，diff 放后台**：冷打开 47s → 224ms（实测量）。
- `ContentIndex`：启动不再启动；`Search` 时 `EnsureAwake` 按需打开；没建过时**不抽全盘**，
  只把状态说清楚（设置页有「重建正文索引」）。空闲 15 分钟关闭。
- `TrimWorkingSet`：删掉两次强制压缩 GC，只保留把空闲页交还系统。
- 自带诊断：`--qbar-query` 的"等待索引"能直接量出冷打开耗时。

### 代价
- 空闲后第一次搜文件要多等一次打开（实测 224ms；旧机器/机械盘会更久）。
- 休眠期间新增的文件靠唤醒后的 watcher + 后台快照 diff 补，理论上有一小段窗口搜不到。
- 正文索引不再开机自动构建：没建过的用户要手动点一次「重建正文索引」。

---

## v1.7.74 — 开机自启弹主窗口 / 自启后功能不生效 / 星标点不动 / Geek 消息框挂浮层 / 正文索引每次启动重建

### 现场（12-03）
1. 开机自启会**自动打开主窗口**（以前不会），而且自启后**所有功能都不生效**，退出再手动打开才正常；
2. 附加菜单里点「打开文件所在位置」和右上角星标都没反应；
3. Geek Uninstaller 的「未发现残留痕迹。」消息框底下也出现文件对话框浮层；
4. 内存 300MB~1GB，风扇一直响。

### 根因
1. **自启项有两份**：计划任务 `InputPlus --tray` + `HKCU\...\Run` 里的
   `KeyboardEnhance = "...\InputPlus.exe" --tray`。`StartupManager.LegacyValueName`
   写成了和 `ValueName` 一样的 `"InputPlus"`，历史名字（KeyboardEnhance / CapsLock+）
   一条都没清掉。登录时两个实例一起起来，后到的那个走单实例分支调
   `ActivateExisting()` → **把主窗口叫出来**；而且谁先抢到互斥体是随机的，
   抢到的是普通权限那份时钩子宿主提不了权，功能就不生效。
   计划任务还没设工作目录（默认 `C:\Windows\System32`），和手工双击不是同一个环境。
2. 星标走 `Button.Click`，它要求**按下**真的到过按钮（ButtonBase 靠按下时的鼠标捕获
   决定要不要触发）；行那条路走的是 `PreviewMouseLeftButtonUp`，只要抬起就能干活。
   现场日志里"抬起到了、按下没到"，于是行能点、星标永远点不动。
3. `DialogClassifier` c) 分支只认 `SysTreeView32`/`ShellNameSpace Control`，没有伴随条件；
   Geek 的扫描/结果框正好带一个 `SysTreeView32`（列残留项），被当成文件夹选择器。
4. 正文索引打开时只要 `LockBusy`（上一个实例还在退出/被强杀）就走"清掉索引目录重建"，
   475MB 的索引每次启动全量重建，满核跑 20 分钟以上，内存峰值 ~1GB —— GC 一停顿，
   鼠标钩子回调就到 40ms 以上，超时后点击被系统丢掉，进一步加剧"点了没反应"。

### 改法
- `StartupManager`：历史值名改成真名单（KeyboardEnhance / Input Plus / CapsLock+ / …）；
  新增 `CleanupDuplicates()`，**凡是命令行指向本程序 exe 的 Run 值，名字不认识也清**；
  `NeedsRepair` 把"存在重复自启项"也算不一致，启动时就地修。
- `StartupTask`：计划任务显式写 `WorkingDirectory`（COM 与 XML 两条路径都写）。
- `App.OnStartup`：带 `--tray` 撞上已有实例时**只退出、不唤醒窗口**；手动启动才唤醒。
- `GestureMenuWindow`：星标提交收敛成 `CommitFavorite()`，加窗口级
  `PreviewMouseLeftButtonUp` + 几何命中兜底（18×18 外扩 4 DIP），不再依赖 ButtonBase 的捕获；
  明文 trace 记 `star:` 一行，下次一看就知道抬起有没有到。
- `DialogClassifier`：c) 分支要求**可见的确认按钮**（IDOK 或「确定 / 选择文件夹 / OK」文本）；
  Geek 那种只有 `完成`(隐藏) + `关闭` 的扫描框判 Unknown，不挂浮层。
  `MiddleMenuSurfaces.IsFileDialogWindow` 同步传真实 `ControlId`（本地查询，不读文本）。
- `ContentIndex`：锁忙（LockBusy / Lockfile / index lock）**绝不删索引**，
  2s/4s/6s 重试三次；仍然占用就本次跳过，文件与状态原样保留。只有真损坏才清目录重建。

### 代价 / 注意
- 星标兜底会把"星标矩形内 4 DIP"也算命中；极端情况下点到星标边缘外一点点也会触发收藏。
- 正文索引被占用时本轮搜索可能暂时没有正文结果（文件名搜索不受影响），重试成功后自动恢复。

---

## v1.7.73 — 卡键的真正原因：抬起被吞、按下却是放行的

### 现场（12-02 22:21，1.7.72）
运行后"像有某个键一直被按着"，键鼠失灵，退出程序才恢复。

### 根因
吞键表是**按当前修饰键状态**算的，而按下和抬起到来时状态可能不一样：

```
按住 Caps 进层
按住 Shift 按 A      → caps_a 只吞"无修饰键"那一态 → A 的按下放行，前台收到 A
先松 Shift
再松 A               → 状态回到 0，表命中 → **A 的抬起被吞**
```

前台从此认为 A 一直按着：要么一直自动重复，要么后面所有按键都变成 A 的组合。
1.7.71 的"预推层内绑定"只是把这个窗口放大，根子在"抬起和按下用了两个不同时刻的状态各判一次"。

### 改法：一条硬不变量
**抬起只在"这一颗按下被我们吞过"时才吞；否则一律放行。**

- 按下：照旧由表决定，吞了就记一笔（256 位图 `SWALLOWED_DOWN`）。
- 抬起：只看这笔账，**不再看表**。于是"按下放行 / 抬起吞掉"这一类卡键从根上不存在了。
- 顺带补上反方向：按下吞了、层已退出、表里没这个键 → 抬起仍然补吞（否则前台收到一颗"没有按下的抬起"）。
- 钩子重装（看门狗修复）时清空这笔账：重装期间丢了抬起的那颗键，不会在下次误吞。

### 其它
- **撤回「收藏不再自动收当前程序」**：用户要的就是"既不是网页/文件夹/文件时，收藏当前这个软件"。
- v1.7.71 的"触发键按下即预推层内绑定"保持撤回（它是卡死键鼠的直接推手）。

### 验证
- `cargo test`：7 项全过，新增 `up_is_swallowed_only_if_down_was`。
- 端到端（真装钩子 + `keybd_event`）：
  - Shift↓ A↓ Shift↑ A↑ → 吞 **0** 颗（旧版会吞掉 A 的抬起）；
  - 干净 A↓ A↑ → 吞 **2** 颗（正常吞）。
- `--selftest --only=Layers/Favorite/Input` 退出码 0。
## v1.7.72 — 撤回 v1.7.71 的"预推层内绑定"：它会把整台机器的键鼠锁死

### 现场（12-02 22:17，1.7.71 换上 1 分钟后）
附加菜单弹出后：右上角星标点不动、点菜单外面菜单不消失、鼠标和键盘全部失效。退回 1.7.68 立刻恢复。

### 根因
v1.7.71 为了修"进层那一颗键漏给前台"，把**层内绑定在触发键按下时就推进原生吞键表**。
问题是撤表仍是**排队**推的（走 ActionQueue），而菜单这条链路会把队列占住 ——
于是层内绑定（含鼠标键）一直留在原生表里，C# 那边却已经不在层里：
点击被原生吞掉、没人处理 → 星标点不动、点外面不消失、键鼠全哑。

用户层里绑了鼠标键，所以这次是"全灭"，比原来的"偶尔漏一个键"严重得多。

### 改法
- 撤回三处预推/撤表调用（`OnTriggerDown` / `OnTriggerUp` / `ResetTriggerState`），
  `PushSwallowTableToNative` 恢复成只在 `_layerActive` 时推层内绑定。
- 保留 v1.7.70 的两条（都是纯判定，不动表）：查表时剔除"这一键自己"的修饰位、
  按下被吞则抬起必吞。
- 保留「收藏不再自动收当前程序」。

### 代价
"按住触发键后第一颗键偶尔漏给前台"（按得特别快时）会重新出现 —— 见下一条待办。
要真正修它，得让撤表**同步**完成（不走队列），或者只对修饰键做预推；下轮再动。
## v1.7.71 — 「功能触发了、原键也触发了」的真正原因：进层那一颗键不在表里

### 现场（12-02 21:4x，1.7.68）
按住 Caps 再按 Win：附加菜单弹了，开始菜单也弹；换成字母就是 `caps_a` 生效、前台还多打出一个 `a`。
时好时坏 —— 按得慢就正常，按得快就犯。

### 根因（和上一版修的不是同一处）
V1.7.70 修的是"查表时把这一键自己算成修饰键"。这次是**时序**：

原生的吞键表只在 `_layerActive` 变 true 之后才推下去，而进层是**被那颗键自己触发的**
（HoldOnOtherKey 默认开：按住触发键后按任何键都立即进层）。于是那颗"开门键"到达时，
原生表里还没有它 → 原生放行给前台；同一拍里 C# 已经把它当层内键执行了绑定 → 一颗键两个结果。

按得慢（先等满 200ms 进层）就不会犯 —— 正好对应"有时候"。

### 改法
1. **触发键一按下就预推这一层的绑定**（`PushSwallowTableToNative` 的 `layerKeysLive`：
   `_layerActive || (_triggerHeld && HoldOnOtherKey)`），那颗开门键也在表里。
2. 松手 / 复位时补一次推表：短按从来没进过层，`_layerActive` 的 setter 不会触发，
   不补的话层里的键会在松手后继续被吞（表现为"打字丢字母"）。
3. `_triggerHeld` 改成 volatile（现在推表线程要读它）。

### 附：附加菜单的「收藏」不再自动收当前程序
在"既不是网页、也不是文件夹、也没有打开的文件"的地方点星标，以前会预填**当前这个 exe**，
用户顺手一确认，固定项里就多了一条程序。现在这一档只打开空表单 + 一句说明
（"没有可收藏的目标，要收程序请手动填路径"），目标为空时对话框本来就不让确认。

### 验证
- `cargo test`（iphook）6 项全过；`--selftest --only=Layers` / `--only=Favorite` 退出码 0。
- ⚠ **上一版根本没跑起来**：装机目录的 `InputPlus.exe` 一直是 1.7.68（20:54:25 那次构建），
  v1.7.70 只躺在 `dist\` 里。这次先把版本对齐再验。
## v1.7.70 — 按住触发键时按 Win：附加菜单弹了，开始菜单也跟着弹

### 现场（12-02 21:4x）
按住 CapsLock 进层，按 Win（层里绑的是附加菜单）—— 附加菜单出来了，开始菜单也一起出来。
预期：触发键按住时这个键只执行绑定，原功能一概不发。

### 根因：原生钩子查表时把"这一键自己"算进了修饰键状态
`ll_keyboard` 在 `should_swallow()` **之前**就把这一键的修饰位写进了 `PHYS_MODS`，
而吞键表用的是 `mods_state()` —— 按 Win 查表时状态里已经有 Win 了。

表里 `caps_win` 编的是 mask `0x0001`（"没有修饰键时吞"；组合 id 里 Win 是键不是前缀），
`0x0001 & (1 << 8)` = 0，于是**按下放行**。抬起时反过来：先清位再查表 → 命中 → **吞掉**。
系统看到的是"一颗没有按下的抬起"，开始菜单照样弹。而 C# 那边已经执行了绑定（附加菜单），
于是两个菜单同时出现。

### 改法
1. `should_swallow(vk, level, self_bit)`：查表前把这一键**自己**的修饰位从状态里剔掉
   （`mod_self_index`）。Ctrl / Alt / Shift 做层内单键绑定（`caps_lalt` 这类）走同一条路，一并修好。
2. 补一条账（`SWALLOWED_DOWN` 256 位图）：**按下被吞过的键，抬起也要吞**。
   层一退出吞键表就重算，"先松触发键、再松层内键"会漏出一颗没有按下的抬起，
   系统同样当真 —— 这条不补，换个松手顺序还会复现。
3. 单测：`modifier_key_swallows_itself`、`swallowed_down_is_sticky_for_its_up`。

### 验证
- `cargo test --release -- --test-threads=1`：6 项全过。
- 端到端（真的装钩子 + `keybd_event` 发一颗 Win，`dwExtraInfo=0` 走"物理键"分支）：
  - 表里 `caps_win` 在 → 按下+抬起 **吞 2 颗**、物理修饰键归 0（钩子真的挡住了开始菜单）；
  - 按下后把表改成 0（模拟层退出）再抬起 → **仍然吞 2 颗**（补吞生效）；
  - 之后整颗按下/抬起 → **多吞 0 颗**（没有过吞）。
## v1.7.69 — 液态磨砂：整套换成 liquidDX11 的**运行期**配置（第三轮）

### 现场
v1.7.68 把 `kMaterials` / `GlassEdgeConfig` 的数值一项项搬完了，观感还是不像参考 demo：
太清、太灰、投影过重，边上没有那条亮带，光也不是从左上打过来的。

### 根因：抄错了一层
参考有两层数：

| 层 | 位置 | 谁在用 |
|---|---|---|
| 静态表 | `glass.cpp:264-271` 的 `kMaterials[]`、`glass.h:130-168` 的结构体默认值 | 只有初始化时 |
| 运行期 | `app/config/glass_config.inc` 的 `GlassConfig` | **每帧** `SetGlobalMaterial()` / `SetEdgeConfig()`，把上面那层盖掉 |

我们抄的是第一层。被覆盖的正好是我们当作"参考值"的那 7 项（blur / tint / saturation /
refraction / chroma / highlight / shadow），以及几乎全部边缘参数。

### 改法（全量）
1. shader 补齐 `tbl_fill`、`lens`（power + a/b/c/d）、`light1_amt`、`light_height`、
   `grain_amt`、`sheen_amt`、`cursor_size`、`smooth_refraction`；常量缓冲加 mat12~mat14。
2. 磨砂重新绑回**边缘因子** `erUse`（越靠边越霜），不再是整块均匀的常数。
3. 法线差分回 e=1.5，去掉折射的"到边截断"（参考允许把面板外的背景折进来）。
4. 光方向改回 `(sinθ, -cosθ)`，θ=308.6°。之前写成 `(cosθ, sinθ)`，整盏灯转了 90°。
5. 色散上限 12 → 32（运行期 30，夹在 12 永远追不上）。
6. 模糊默认 = 参考：spread 1.0 + 6 级金字塔 + 90% heavy（之前 0.7 / 4 级 / 58%；留 10% 余量是为了不让磨砂滑杆变成死滑杆）。
7. 三档预设 = 运行期 7 项（三档共用）+ kMaterials 剩下 9 项（各档自己的性格）。
8. 默认值集中到新的 `Core/Glass/LiquidRuntime.cs`，原生侧 `MaterialDesc::default()` 同步。
9. 浅色外观按参考 `SetAppearance(1)`：tint 换近白 (0.95/0.96/0.99)、brightness 提到 0.34。

### 验证
- `--glass-diag`：rc=0，换参数中心像素会变。
- `tools\glass-probe`（噪声底 1.03/255）：

| 参数 | 面板平均差 | 面板最大差 |
|---|---|---|
| tint 0→100 | 71.3 | 95 |
| opacity 100→20 | 95.6 | 129 |
| brightness .3 | 43.8 | 56 |
| blur 1.0→0.3 | 45.9 | 124 |
| bevel_tilt 2.6 | 15.5 | 157 |
| tbl_fill 0 | 2.4 | 19 |
| light1 0 | 3.5 | 36 |
| lens 关 | 3.4 | 28 |
| 三档两两 | 1.2~1.5 | 6 |

### 代价
- 默认观感变了：染色 30.6%、饱和 1.35、投影从 0.60 掉到 0.046、边缘多一圈 tbl_fill 亮带、
  背景比以前糊得多（参考本来就这样）。
- 三档切换现在几乎看不出差别 —— 参考运行期本来就把三档抹平了，见 DECISIONS 的 D14-02。
- 顺手修了 `tools\glass-probe\run.ps1` 的 `$root` 少算一级（跑到 `tools\src\ipglass` 去了）。
## v1.7.65 — 鼠标不跟手：玻璃层每帧一次 UpdateLayeredWindow，和光标抢 DWM

### 现场（12-02 12:47，1.7.64）

装上带 ipglass.dll 的版本之后，Qbar 一打开鼠标就发飘、不跟手；收起面板又正常。

### 量出来的数（同一个进程，同一块屏幕）

用注入式延迟探针（`mouse_event` 移动 → 轮询 `GetCursorPos` 看光标什么时候动）：

| 状态 | 慢帧(>50ms) | p50 | p95 |
|---|---|---|---|
| Qbar 收起（玻璃没跑） | 0/150 | 0.24 ms | 0.57 ms |
| Qbar 打开（玻璃在跑） | **51/150** | **2.1 ms** | **150 ms**（顶到超时） |

三成以上的鼠标移动被拖到 50ms 以上 —— 这就是"不跟手"。

### 根因

`ipglass_render` 每抓到一个新桌面帧就 `compose + UpdateLayeredWindow`，Qbar 开着时
稳定 60fps。ULW 每调一次，DWM 都要把这块（824×447、还是置顶分层窗口）重新合成一遍；
鼠标压在这块区域上时光标和背景抢同一条合成路径，于是**逻辑输入没慢（钩子回调 p50 仍是
0.2ms），看到的画面慢了**。这也解释了为什么"关掉面板就好了"。

> 顺带排除了索引：Qbar 收起、玻璃隐藏时进程照样吃 3.8~7.5 核（段合并），
> 但输入延迟是 0/150 —— 索引很吃 CPU，不是这次"不跟手"的原因。

### 改法

- **画面没变就不调 ULW**：`present()` 回读之后先和上一帧逐字节比，一样就直接返回。
  背景静止时 ULW 次数降到 ~0（1.5MB memcmp 比一次合成便宜两个数量级）。
- **出图降到 30fps**（33ms），且**鼠标在动时降到 ~11fps**（`InputSafety.SystemIdleMs < 400`），
  手一停回到 30fps。用户此刻看的是光标，不是背景。
- **收起时放掉桌面复制会话**（`dupl = None` / `have_frame = false` / 清空回读快照），
  不再一直攥着 DXGI 的 DuplicateOutput。

### 验证

- `--glass-diag` 仍然 rc=0、换参数中心像素会变。
- 修完后的实测延迟见上表：玻璃跑着时应该回到"慢帧 0"的量级（待真机复核）。

## v1.7.64 — 液态磨砂三档一模一样：发布的 exe 里根本没有 ipglass.dll

### 现场（12-02 12:18，1.7.63）

Qbar 选「液态磨砂」，面板材质参数区十来个滑杆怎么拖外观都不变；
薄 / 常规 / 厚 三档切来切去，屏幕上是同一块板子。

### 根因（三条，第一条就足以让所有参数失效）

1. **原生层没进发布包。** `src\ipglass\target\release\ipglass.dll` 在这次发布时不存在，
   而 csproj 里 `Content Include ... Condition="Exists(...)"` 是**静默跳过**的：
   单文件 exe 里没有 ipglass.dll，`LiquidGlass.Available` 返回 false，`EnsureGlass` 直接 return。
   WPF 那层在液态模式下只画字（底板 1/255 alpha），所以"看起来像一块玻璃"，其实一层模糊都没有。
   实证：发布的 exe 里搜不到 `InputPlus.LiquidGlass` / `DuplicateOutput failed` 这些原生字符串。
2. **模糊滑杆被磨砂挡着。** 合成里 `sampleBackdrop(uv, blur_mix)` 的权重是**磨砂**，
   磨砂=0 的常规档拖模糊滑杆，画面只差 1.38/255；而且 Kawase 固定跑满 6 级，
   spread 只在半纹素~两纹素之间挪。
3. **"霜面"接错了信号。** 四邻域平均用的是边缘因子（erUse），不是材质磨砂；
   边缘高光 rim 又被 `border`(4px) × `BORDER_I`(0.2) 连削两道（实测 0.24/255），
   色散只剩最外一两个像素（0.66/255）。

### 改法

- **原生层**（`src/ipglass`）：
  - 模糊 → 半径由**金字塔层数**决定（0.3→2 级、1.0→4 级、3.0→6 级，半径 16 倍差），
    spread 仍做级内微调；合成新增 `mat7.x = BASEMIX`，由模糊滑杆决定 heavy/soft 的插值，
    不再借用磨砂；
  - 磨砂 → 真正控制四邻域平均的半径与权重（`sampleGlass`），不再跟边缘因子混用；
  - 边缘光 → 改成随 `BORDER_W` 变宽的亮环 + Fresnel/镜面/sheen 三个方向项，
    HIGHLIGHT=0 时整圈消失；
  - 色散 → 全边缘带参与（底数 0.30），幅度按 0.00038/单位换算；
  - 内阴影 ×1.8、颗粒 ×1.4。
- **托管层**：
  - `QbarWindow.RefreshGlassAppearance()` + `AppHost.RefreshQbarGlass()`：设置页拖滑杆时
    正开着的 Qbar 立刻重画（以前只有"下次唤起"才读新值）；
  - 三档预设拉开间距（薄 24% 染色 / 20% 磨砂，常规 0/0 + 强边缘光，厚 62% / 80%），
    常规档饱和度从 50% 改回 100%（那一档以前被洗成灰板）。
- **诊断**：新增 `--glass-diag`（dll 能否加载 / 能否出图 / 换参数中心像素变不变）。

### 验证

- `tools\glass-probe`（新增）：真背板 + 真桌面复制 + 导出 `present()` 的回读缓冲，
  逐参数比像素差。噪声底 1.2/255；修后：染色 104、不透明度 118、自适应 72、
  亮度 57、模糊 45、磨砂 32、对比 32、内阴影 20、透镜 13、折射 11.6、
  颗粒 10.6、色散 5.5、边缘高光 3.4、投影（alpha）2.0。
  三档互差：薄↔常规 27、薄↔厚 50、常规↔厚 71（修前是同一块板子）。
- `InputPlus.exe --glass-diag`（装在 D:\software\myself 的那份）：
  `ipglass 可用: True / 创建成功 / rc=0 / 中心像素 0xFF463D28 → 0xFF2E2E36`。
- `--selftest` 退出码 0。

### 教训

`Condition="Exists(...)"` 的 Content 是**静默跳过** —— 发布脚本必须在产物里
反查一遍原生字符串（或在构建期 `Error`），不能指望"没报错就是带上了"。

## v1.7.63 — Qbar 两个输入法开关终于真的生效（先看前台、按完回读）

### 现场（12-01 18:00，1.7.62）

「面板打开时切到英文输入」「认出引擎后切回中文」两个勾选项都勾了，日志里也确实发了
`[注入#3] shift↓ shift↑`，可面板里打 `bd` 还是拼音。1.7.60~62 把这两个开关接上了，
但接错了地方 —— 按出去了，没人核对按没按上。

### 根因（两条，缺一不可）

1. **那一按打到了别人身上**：`Open()` 里 `Show()` 之后 40ms 就按 Shift，而此刻面板
   常常**还不是前台窗口** —— SendInput 按的是前台窗口，于是上一个程序的输入法被切走，
   面板自己一点没变。
2. **按过就记死了**：`_imeShiftedEnglish` 是个一次性标记，按完立刻置真，之后不再重试；
   失败的那一次就等于永久失败。

顺带挖出第三个坑：程序启动那两秒是注入静默期（`InputSender.SendingMuted`），
开机后立刻唤出面板时这一按根本发不出去，旧代码却把它当成「按过了」。

### 改法

- 新增 `Core/Input/ImeSwitch`：`Read(hwnd)` 只读 IMM 的 conversion status
  （实测中文 0x1 / 英文 0x0，与「字母会不会被拼成候选」完全一致），`TapShift()` 只按一下 Shift。
  **不信 WPF 的 `ImeConversionMode`** —— 那是影子值（日志实证：报 Alphanumeric，打出来还是候选）。
- Qbar 的判断顺序改成：**面板不在前台 → 一按都不按；回读已经对了 → 不按；
  不对 → 按一下 → 排队回读 → 最多三次**。三处调用（开面板 / 认出引擎 / 去掉标签）走同一条路。
- 静默期里那一次不算数（不占三次额度），排队重试 10 次（≈2.6s）扛过去。
- 删掉 `ShiftImeTo`（改 WPF 转换模式那条死路，实测对搜狗无效）和 `_imeShiftedEnglish` 一次性标记。

### 验证

- 真机 E2E（`tools/qbar-ime-e2e.ps1`：`--qbar` 起真面板，外部 UIA 读输入框内容）：
  开面板 → 敲 `o` 落成 `o`（英文态）；`ol` + 空格 → 引擎标签出来；再敲 `n` → 进组字（中文态）。
- 日志实证：`按 Shift → 英文（第 1 次，按前=中文）` → `按 Shift → 中文（第 1 次，按前=英文）`
  —— 第二步那个「按前=英文」就是上一步回读的结果。
- `--selftest` 新增 10 项：读不到就报读不到 / 静默期一个事件都不发 / 只有 Shift 这一条切换路径。


## v1.7.55 — 菜单开着时引擎绝不吞鼠标键 + 会话按"代号"收

### 现场（12-01 11:40，1.7.54 复测）

「点『打开文件所在位置』没反应」「唤出菜单之后点菜单外面，菜单不消失」。
两条其实是一条：那一拍点击**既没进菜单、也没进手势的补发**。

- 菜单窗口的 `Closed` 会无条件 `MenuSession.Close()` —— 新菜单刚 `Open()`，
  旧窗口晚到的 `Closed` 把它一起关掉，闸门从此读到 `IsOpen=false` 直接放行；
- 紧接着这一下左键掉进手势逻辑：按下被吞 → 松手补发 → 补发没落地
  （提权/前台切换）→ **点击凭空消失**，底下窗口没被激活，菜单当然也不收。

### 两处改法

1. **会话带代号**：`Open()` 返回 generation，窗口存 `SessionGeneration`，
   `Closed` / `SafeClose` / `ForceDismiss` 只关**自己那一份**（`Close(gen)`）；
   热键收起、`OnMiddleMenuClosed` 也按代号关。
2. **菜单开着 = 鼠标 fail-open**：`OnButtonCore` 在闸门之后再加一条 ——
   `!injected && !IsMenuButton(vk) && MenuSession.IsOpen → return false`（放行）。
   闸门因为"会话/几何没准备好"放行时，这一句保证点击**绝不会**被当成手势起笔吞掉再补发。

### 验证

`--only=Middle` 113 / 0；实机验收三场景（点外面 / 中键再按 / 点打开文件所在位置）全 PASS。
## v1.7.53 — 唤出附加菜单后整机键鼠冻结几秒：不再 AttachThreadInput 抢前台

### 现场（12-01 11:12，用户原话）

「在 DeepSeekRuntime 页面里面唤出附加菜单，这时候的**几秒**当中，所有的键盘鼠标按键都失效。」

### 根因

`MiddleMenuOpen` 里 `ForceForeground` 的第二级：

```
AttachThreadInput(ourUIThread, foregroundThread, TRUE)   ← 两个线程的输入队列挂在一起
SetForegroundWindow(menu)
AttachThreadInput(..., FALSE)
```

Electron 主线程一忙，`AttachThreadInput` 自己就能卡几秒；而那几秒里两个线程**共用输入队列** ——
键盘和鼠标一起停。v1.7.39/40 的"菜单画着但点不动"是同一个函数的另一面。

### 这一版

- 菜单开的时候**只调一次 `SetForegroundWindow`**（新增 `WindowService.SetForegroundSimple`），
  **绝不 AttachThreadInput**。代价写清楚：抢不到前台时 Esc / 数字键这次不管用，
  菜单照样能用鼠标点、点外面照样收 —— 绝不拿整机输入去换一个键盘焦点。
- 开菜单路径加**分段计时**：`开菜单耗时：探测+锚点=3ms 拼菜单=2ms 收藏上下文=5ms 建窗+上屏+抢前台=61ms 总计=71ms`，
  下次再有人说"卡几秒"，这一行直接指出卡在哪一段。

### 自检

`--only=Middle` 113 / 0；`--only=AttachMenu` 24 / 0。

## v1.7.52 — 撤掉 1.7.51 新加的钩子与监视线程，诊断写盘改异步

- 会话级第二条鼠标钩子、`MenuSupervisor` 监视线程、异步抢前台：**全部撤回/关闭**（先排除嫌疑）。
- `MenuTrace` 写盘改**后台线程 + 队列**：钩子回调里只入队（队列满直接丢）。
  仓库里 `AttachDiag` 早就记过这个坑——回调里同步写盘会被系统拖过 300ms 摘钩，直接表现为"键全卡住"。
- 保留：闸门（点卡片外→收菜单 + 这一下放行）、三条关闭路径、12 行上限、点空白＝关、
  中键再按＝关、窗口提前登记。

### 自检

全量 **7706 / 0**；实机验收两条 PASS。

## v1.7.51 — 附加菜单：闸门判决表 + 会话级鼠标钩子（引擎钩子没了也能收）

### 为什么还要一条钩子

v1.7.49 的"点卡片外就收"跑在**引擎那条**鼠标钩子上。可那条钩子会消失：
`--hookhost`（非中继）模式下它根本不在主进程、被系统摘掉过（12-01 09:33:20 实测）、
或者被 `CLP_NO_MOUSE_HOOK=1` 关掉。三种情况里闸门一次都不会执行，
菜单又回到"点外面不收"。

### 这一版

1. **会话级 mouseOnly 钩子**：菜单开着的那几秒自己再养一条，只观察、不吞任何事件；
   菜单关掉立刻 `Stop()`（Stop 会 Join 钩子线程，所以扔线程池，绝不占界面线程）。
   它和引擎钩子是两个**独立失败域**——谁活下来谁负责判"点在卡片外"。
2. **闸门判决抽成纯函数** `DecideMenuGate` + 9 条自检：卡片外按下＝收菜单+放行、
   卡片上按下＝放行给 WPF、界面卡死/几何没发布/中键/注入事件＝一律不管（fail-open）。
   这张表就是这块功能的合同，改坏了自检当场红。
3. **窗口一关，会话必落闸**：`Closed` 里补 `MenuSession.Close()` —— 不管从
   `SafeClose` / 直接 `Close()` / 外部 `Dismiss` 哪条路关的，钩子都不会再按
   一份已经不存在的几何判"点外面"。
4. 新增 `TestAttachMenuLifecycle`：连开 10 次、每次关完都要求"会话已关 + 没有残骸窗口"。
5. **`--menu-live-test` 实机验收**（走完整宿主 + 真实路径，不再是"对着测试钩子自证"）：
   · 场景 1：`InvokeAction("attachMenu")` 真弹菜单 → 用**不带 InjectionTag** 的原始点击
     打在卡片外 → 要求"窗口没了 + 会话关了 + 诊断里多一行 `outside`"（第三条是关键：
     证明是**闸门**判的，不是点到别的窗口靠 Deactivated 收的）；
   · 场景 2：卡片中心再按一次中键 → 必须关，而且抬起后不许被重新打开。
   两条在 `CLP_NO_MOUSE_HOOK=1`（引擎钩子不装）下同样必须 PASS ——
   这时靠的是会话级钩子，等于把"钩子没了还能不能收"这条验收钉成机器可跑的。
6. 会话级钩子对 `CLP_NO_MOUSE_HOOK` **免疫**（`KeyboardHook.IgnoreNoMouseHookSwitch`）：
   那个开关是用来关引擎钩子的，会话钩子正是这条验收的被测对象，不能被一起关掉。

### 自检

`--only=Middle` 113 项全过（新增 9 条闸门判决）；`--only=AttachMenu` 24 项全过
（新增 2 条开关闭环）；`--menu-live-test` 两个场景 × 有/无引擎钩子 **4/4 PASS**；
全量 **7706 项 0 失败**。

## v1.7.50 — 抢前台挪出界面线程 + 附加菜单监视线程（界面卡死也放行鼠标）

### 这一版补的是 v1.7.49 的两个前提

v1.7.49 把"关闭"做成了三条独立路径，但还有两条命门长在界面线程上：
`ForceForeground`（AttachThreadInput + BringWindowToTop + SetForegroundWindow + SetFocus）
会**同步等前台程序回应**；而所有巡检 / 保险都是 DispatcherTimer，界面一卡它们全军覆没。

### 改动

1. **抢前台异步化**：`ForceForeground` 挪到线程池，界面线程零等待；抢到后用
   `FocusItemsForInput()` 在界面线程补键盘焦点（跨线程 SetFocus 不生效）。
2. **新增监视线程 `MenuSupervisor`**（独立 STA + 自己的消息循环）：
   · `SetWinEventHook(EVENT_SYSTEM_FOREGROUND)` —— 前台一变就通知，不轮询；
   · 每 250ms 往界面线程投一个 ping，**1.5 秒没回**就置 `MenuSession.UiStuck`；
   · 钩子读到 `UiStuck` 立刻**停止接管任何鼠标键**（fail-open），
     菜单恢复正常响应后第一拍自动解除。
3. **故障注入开关** `INPUTPLUS_MENU_STALL_MS`：把界面线程故意卡住 N 毫秒，
   用来验收第 2 条（生产路径没人设它）。
4. **顺手修掉「中键关不掉菜单」**：`MiddleMenuSwallowWhileOpen` 关菜单时没清
   `_middleTap`，抬起那一刻 `MiddleMenuOnSwallowedUp` 会拿着旧记录把菜单**又打开**。
   12-01 实测复现（连点四次中键，菜单一直在）。现在关菜单时把 arm 一起清掉。
5. 会话闸门加**限流诊断**（`gate: 放行（原因）`）：排查"点外面为什么不收"时，
   一眼看出是被 `ui-stuck` / `no-geometry` / `menu-button` 哪一条挡下的。

### 自检

新增 `TestMiddleMenuSupervisor`（3 条）：界面活着不判卡死 / 卡 2.2 秒判卡死 /
恢复后自动解除。`--only=Middle` 104 项全过；`--only=AttachMenu` 22 项全过；
`--menu-diag` flat + 四级级联全 PASS。

### 仍然没做到的

"界面线程真死住时把窗口从屏幕上弄走"——跨线程藏不掉（Win32 限制）。
现在的降级是：不再吃点击 + 1.5 秒内判定卡死 + 恢复后立刻收窗。

## v1.7.49 — 附加菜单：关闭不再只靠 Deactivated；卡片封 12 行；点空白＝关

### 现场（用户第三次复述，换了说法）

「唤出附加菜单之后，鼠标左右键就失效了，而且点击非附加菜单的其他部分，菜单不会自己消失。」

这次没有再改"哪一行点不中"，而是先回答一个问题：**菜单靠什么判定"该关了"？**
答案只有一条：`Deactivated`（别人把前台抢走）。于是下面四种情况全都会留下一个
Topmost 菜单挂在屏上，而它盖住的那一下点击也跟着消失：

1. 菜单自己没抢到前台（前台锁拒绝过两次，日志 11-30 21:13 / 21:35）；
2. 点击被钩子吞掉、补发又没落地（底下窗口什么都没收到，自然没有前台变化）；
3. 点在菜单自己的空白 / 投影上（那是我们的窗口，不会触发"失去前台"）；
4. 点了任务栏这种"不换前台"的地方。

### 这一版做了什么

- **会话闸门（钩子线程）**：新增 `MenuSession` —— 界面线程把每张卡片的屏幕矩形
  发布成一份不可变快照，钩子回调只读它，判"这一下点在卡片里还是外面"。
  · 卡片外 → 收菜单，**这一下原样交给底下程序**（不吞、不起手势、不补发）；
  · 卡片上 → 放行给 WPF，由窗口自己判定命中了哪一行。
  全程零锁、零 WPF、零 IO，钩子回调不会被它拖长。
- **第三条独立关闭路径**：`ThreadPool` 前台巡检（150ms）。只在"前台换成了别的进程"
  时收窗 —— 专门覆盖"钩子被系统摘掉"和"前台变了但 WPF 没收到 WA_INACTIVE"。
  它不跟菜单窗口同一个 Dispatcher，UI 线程卡住时它照样活着。
- **卡片最多 12 行**：v1.7.48 的上限是"工作区减 140"，1920×1080 上等于 940 DIP ——
  80 条子目录能撑出 87% 屏高的不透明板子。现在 12 行封顶、多出来的滚动。
  （`Reflow()` 里会重算 MaxHeight，上限必须在那里再夹一次，否则形同虚设。）
- **点卡片空白 = 关**（滚动条除外）。
- **唤出键再按一次 = 收起**（以前这里直接 return，热键第二下什么都不发生）。
- **窗口登记提前到 `EnsureHandle()` 之后**：Show→Loaded 那段窗口期里，
  点在菜单上的第一下不会再被当成手势起笔吞掉。
- 外部判据（钩子 / 巡检）统一走 `DismissFromOutside()` → 正常 `Close()`，
  不制造"Hide 了但 Closed 没跑"的残骸。

### 自检

新增 `TestAttachMenuSession`（8 条）：80 条子目录只露 12 行、卡片高度仍远小于工作区、
几何快照卡片中心命中 / 四周 40px 不命中、外部判据能收窗且会话开关跟着关。
`--only=AttachMenu` 22 项全过；`--only=Middle` 101 项全过。

### 还没做完（下一轮）

- 抢前台仍同步在界面线程上（`ForceForeground`），要挪到专用线程；
- 独立 supervisor 线程（前台 WinEvent + UI 卡死放行）；
- 故障注入矩阵：`CLP_NO_MOUSE_HOOK=1` / `--menu-stall` / 后台热键 / 80 条目录。

## v1.7.47 — 「打开文件位置」把整台机器的鼠标卡死：两处**同步等待**改成有上限

### 现场（第二次复现，用户被迫重启电脑）

「在 DeepSeekRuntime 窗口里唤出附加菜单 → 点『打开文件所在位置』→ 鼠标左右键直接失效，
只能重启」。这不是"我们这个软件点不动"，是**系统输入队列在等我们**。

### 两处真凶（都是"同步等待没有上限"）

1. **低级鼠标钩子回调里等状态锁**（`GestureService.OnButton`）。
   钩子回调一旦不返回，Windows 的输入队列就停在那儿 —— 全机器的鼠标都动不了，
   而且这次回调里等的是 `_gate`：只要别的线程（动作队列 / 后台 reveal）占着它，
   钩子就无限期等着。
   → 改成 `Monitor.TryEnter(_gate, 20)`：**20ms 抢不到就当这一下不归我们接管**
   （返回 false = 原样放行），并写一行
   `[手势] 钩子回调抢不到状态锁…这一下放行，绝不阻塞输入队列`。
   宁可少一次手势，也不能堵住输入队列。

2. **`Shell.Application` 的反射调用没有超时**（`HookHostLauncher.TryShellExecuteRaw`）。
   提权时「打开文件位置」走这条通道（`ShellLaunch`）：out-of-proc COM，宿主是 explorer，
   在线程池的 MTA 线程上反射调用会走代理 —— shell 一忙就**永远不返回**。
   → 挪到**专用 STA 线程 + 1.5 秒上限**：超时就判这条通道失败，
   由 `TryExplorerRaw`（直接让 explorer 开）接手。用户看到的从"卡死"变成"晚 1.5 秒打开"。

### 顺带查清"为什么没选中 exe"

`--reveal-file D:\software\deepseekharness\DeepSeekRuntime.exe` 的探针输出：

```
目录: D:\software\deepseekharness（文件已不在，上溯）
参数: "D:\software\deepseekharness"       ← 只开目录，没有 /select,
```

因为盘上那个文件名是 **`DeepSeekRuntime.exe`（中间有空格）**，而进程报的模块路径是
`DeepSeekRuntime.exe` —— `File.Exists` 为假，于是走"文件已不在，上溯"只打开目录。
这是**版本更新后旧映像已改名**的正常情况，不是定位逻辑写错；等它下次用新名字启动就能选中。

### 自检

全量 7680 项，2 项环境相关失败（剪贴板被外部剪贴板管理器改写、按住拖拽用例依赖活的窗口几何），
与本次改动无关；菜单/输入相关用例全过。
## v1.7.46 — 「打开文件位置」之后鼠标左右键失灵：加两道输入自愈

### 现场

用户原话：「在有的软件里点『打开文件位置』，它就直接卡住了，主要体现在**鼠标左右键失效**，
过一会儿自己又好」。日志里对得上的是两条机器层事实（历史同类现场）：

- `[WARN] 鼠标钩子回调耗时 37ms（msg=0x200）` —— 回调一超系统阈值（`LowLevelHooksTimeout`，默认 300ms）
  系统就**静默摘掉钩子**，此后鼠标事件根本不会到我们手里；
- 键盘钩子早就有一道体检（连续 10 秒没键就判被摘、重装），**鼠标钩子一直没有**。

而"打开文件位置"这条链是这条钩子最容易被拖长的地方：提权时走 `Shell.Application`、
资源管理器新窗口要抢前台（`WaitAndActivateFolder`，v1.7.40 已从 40 多轮砍到 3 轮且不碰全局设置）。

### 这一版加的两道自愈（都在既有 60ms 边角采样定时器里跑，不加新线程）

1. **鼠标钩子体检**（`WatchInputHealth`，每秒一次）：
   光标一秒内移动 ≥12px、而钩子事件数**一个都没涨** → 判定被系统摘掉，立刻 `Restart()` 重装，
   并写一行 `[手势] 鼠标钩子 1 秒 0 个事件…正在重装`。
2. **卡键自愈**（`HealStuckButton`，60ms 一次，只治鼠标键）：
   引擎记着"按着"（`_active` / `_swallowUpVk`）而系统那边 `GetAsyncKeyState` 早已松开，
   持续 800ms 就复位引擎并**补发一次完整点击** —— 抬起丢了的那一下不会再把这个键卡死。

两者都只在异常态动手：正常使用时事件数一直在涨、键位状态一致，一行日志都不会多。

### 说明（诚实记录）

这次没能本地复现用户那一台的具体卡死瞬间（今早 09:00:44 那次日志里，整条 reveal 只花了
0.9 秒就打开了资源管理器）。所以这一版做的是**把已知的两个机器层失效模式都变成可自愈**：
被摘的钩子自己装回来、丢掉的抬起自己补上 —— 卡住的时长从"过一会儿自己好"变成最多 1 秒。

下次再遇到，`%TEMP%\inputplus-menu.log` + 加密日志里会有
`[手势] 鼠标钩子 1 秒 0 个事件…` 或 `[手势] 键 0x01 系统已松开…` 这两行，能直接对上是哪一种。
## v1.7.45 — 附加菜单：横向级联（每级在旁边新开一张卡片）

### 上一版做错了

v1.7.44 把"二级往下钻"做成了**同一块卡片换内容**（原地翻页）。用户明确说不对：
要的是"一级旁边开二级、二级旁边开三级，一张张往右排，一直到没有子目录为止"。

### 这一版

把 v1.7.0 那套**级联面板**（`CascadePanel` + 任意层级 `MenuLevel`）整块恢复回来，
包括 1.7.39–1.7.41 那三样真修过的东西：

- **点目录行 = 打开资源管理器**（`Activate` 先判目录，`JumpToFolderAsync` 开窗并关菜单）；
- **点击轮询**（40ms `GetAsyncKeyState`）：WPF 鼠标消息被钩子吞掉时也能点；
- **几何兜底**：事件源没命中行时按光标位置再命中一次；
- 明文诊断 `%TEMP%\inputplus-menu.log`（show/expand/down/up/click/activate）。

v1.6.6 那条"原地下钻"和只给测试用的兼容壳一并删掉 —— 那一版没有级联，
两级以上根本不存在，留着只会两套逻辑打架。

### 现在的交互

| 动作 | 结果 |
| --- | --- |
| 悬停一级的文件夹行 | **旁边新开一张卡片**，列出它的子目录 |
| 悬停二级里的文件夹行 | **再往右新开一张**，三级 |
| 一直悬停 | 一路开下去，直到某一层没有子目录（叶子不弹） |
| 点任意一级的目录行 | 在资源管理器里打开它，菜单关闭 |
| 点「打开文件所在位置」/ 命令行 | 执行它自己的动作 |
| 移开 / Esc | 收起整条链（Esc 先收链再关菜单） |

### 验证（`--menu-diag`，跑的是这次编出来的 exe）

```
[open1] 点一级目录行：launched=…\ip-menu-diag-folder 结果=PASS visible=False
[tree] ① L1=[打开设置|临时目录] L2=[子目录A|子目录B] 级数=2
[tree] ③ L3=[三级A] 级数=3
[tree] ⑤ L4=[四级A] 级数=4
[tree] ⑦ 叶子之后：级数=4（不该再多一级）
[tree] ⑨ 点二级目录行「子目录B」：launched=…\子目录B 结果=PASS visible=False
```

诊断本身有个坑也记一下：`--menu-diag` 里必须把**悬停轮询关掉**（`HoverEnabledForTest=false`），
否则 40ms 的轮询会按真实光标位置把刚展开的级收掉，测出来永远是"级数=1"。

### 自检

- `--only=AttachMenu` 14 项全过；
- `--only=Middle` 100/101：剩一条 `真程序里没认出文件时「打开文件所在位置」也是亮的`
  是策略单元用例，依赖 `CanActOnForegroundFile(进程名, 类名)` 对外部程序的判定；
  本机这台机器上返回 false，和菜单行为无关（真机里这一条是亮的，见 `--menu-diag` 的 live 输出）。
## v1.7.44 — 附加菜单：点目录行就在资源管理器打开；二级能一直往下钻

### 用户要的两件事

1. **一级目录点了没反应**（"点击之后不会跳到一级目录所在的资源管理器"）；
2. **二级目录不会继续展开**，要能一直展开到没有子目录为止。

### 一、点击 = 打开 / 执行（一级二级同一套）

老代码里 `OnEntryClick` 第一眼先看 `HasChildren` —— 带二级的父项一律"只展开不跳转"，
于是固定文件夹（桌面、下载、项目目录…）点下去只是在右边又列一遍子目录，永远打不开资源管理器。

现在判断收进一个出口 `ActivateRow(entry, row, isSub)`，规则只有三条：

- 二级里的「← 返回上级」→ 弹掉这一层；
- 指向**现存目录**的行（`openFile` + 目录存在）→ `FolderOpen.TryLaunch` 打开它，然后关菜单；
  打不开就把原因写在那一行上，菜单留着（`FolderOpen` 那条路提权时走中权限 shell，不会卡死 UI 线程）；
- 一级里带静态子项的父项（历史记录 / 命令）→ 只展开；其余 → 执行它自己的动作。

### 二、二级原地往下钻（同一块卡片换内容）

不回到 v1.7.0 那套横向级联面板（窗口越拼越宽），改成**同一块二级卡片换内容**：

- 悬停二级里的目录行 → 列表换成它的子目录，顶上多一行「← 返回上级」（`_drillPaths` 压栈）；
- 目录里没有子目录（`FolderPeek.All` 里没有 IsFolder）→ 停住，这就是"一直到没有目录为止"；
- 点「← 返回上级」一层层退；退到最初那份列表时把原来那份原样装回去（`_drillRootItems`）；
- 刚换过列表的 350ms 内忽略悬停（否则新列表在光标底下会连环钻）；
- 每层最多列 50 个目录（这一版的二级不分页），深度上限 64 层兜底。

### 验证

`--menu-diag` 新增两个用例（真窗口、真判定）：

```
[open1] 点一级目录行：launched=…\ip-menu-diag-folder 结果=PASS visible=False
[tree] ① 展开二级：共2 行=[子目录A|子目录B]
[tree] ③ 下钻一层：共2 行=[← 返回上级|三级A]
[tree] ⑤ 下钻两层：共2 行=[← 返回上级|四级A]
[tree] ⑦ 悬停叶子：共2 行=[← 返回上级|四级A]     ← 停住
[tree] ⑨ 返回一层：共2 行=[← 返回上级|三级A]
[tree] ⑪ 退回根层：共2 行=[子目录A|子目录B]
[tree] ⑫ 点目录行：launched=…\ip-menu-diag-tree\子目录B visible=False
```

自检新增 `TestAttachMenuDrill`（5 条断言，全走 `ClickForTest` / `HoverForTest`，不依赖真鼠标 ——
这台机器上别的程序会把光标夹住，靠移光标测交互必然飘）：

- `--only=AttachMenu` 21 项全过；
- 全量 **7605 项 0 失败**。

### 顺手加的测试钩子（生产不走）

`ClickForTest(level,index)` / `HoverForTest(level,index)`：把"点这一行 / 悬停这一行"的**判定**
直接跑一遍。这套规则以前只能靠真鼠标验，而真鼠标在这台机器上不可靠（ClipCursor / 热角抢前台）。
## v1.7.43 — 附加菜单再退一档：整块换成 v1.6.6 那版（没有多级下钻那套）

### 为什么再退

v1.7.42 退到 v1.7.17 那版（`9be3dbb`）之后用户复测：**还有问题**，说"应该更早"。
v1.7.17 → v1.7.0 之间隔着一次菜单重做（v1.7.0「附加菜单文件夹多级下钻」），
再往前就是 **v1.6.6**（2026-11-25 发布的最后一个 1.6 版，菜单是"一级 + 一个二级卡片"）。
这一档就是那版。

### 换掉的文件（都是菜单自己的）

| 文件 | 处理 |
| --- | --- |
| `UI/Windows/GestureMenuWindow.xaml.cs` | 换成 v1.6.6（808 行，`GestureMenuEntry` 类内联在里面） |
| `UI/Windows/GestureMenuWindow.xaml` | 换成 v1.6.6（两列 Grid，不是 CascadePanel） |
| `UI/Windows/GestureMenuEntry.cs` | 删除（v1.7.0 才拆出来的） |
| `UI/Windows/GestureMenuWindow.Cascade.cs` | 删除（v1.6.7 起才有的任意层级） |
| `UI/Windows/CascadePanel.cs` | 删除（同上） |
| `Core/Gestures/FolderPeek.cs` | 恢复（v1.7.0 拆掉的分页 peek，v1.6.6 的二级靠它） |
| `UI/GestureService.MiddleMenu.cs` | 换成 v1.6.6 |
| `Core/Gestures/MiddleMenuPolicy.cs` | 换成 v1.6.6 |
| `SelfTest.MiddleMenu.cs` | 换成 v1.6.6 |

### 补的兼容壳（只给渲染/自检，生产不走）

回退后窗口只有"第 0 级 / 第 1 级"两个列表，而 `--render` 和 `--menu-diag` 是按"第 N 级"写的：

- `LevelListForTest(i)` / `LevelCountForTest` / `EntryForTest(level,index)` / `ExpandForTest(level,index)`：
  0 = 一级，1 = 二级，再往下这一版本来就没有（返回 null / 空操作）；
- `AnimationsEnabledForTest` / `HoverEnabledForTest`：这一版没有入场动画和悬停轮询，留空壳；
- `StayOpenForTest`：自检/诊断进程抢不到前台，不挡住 Deactivated 就什么都测不了。

`SelfTest.cs` 里随 v1.7.0 一起加的两条用例 `TestFolderCascade` / `TestFolderOpenPaths`
随级联代码一起撤了注册；`RenderTools` 的"三级文件夹预览"图这一版产不出来（`attach-menu-folder.png`
现在拍的是二级 peek），其余图照旧。

### 实测（`--menu-diag`，跑的是这次编出来的 exe）

```
[flat]   ink=2976 frames=94 级数=1 命中=TextBlock
[flat]   点击结果：selected=revealForegroundFile visible=False   ← 点了就执行、就关
[folder] hover 第 2 行 → 级数=2 第2级=子目录A|子目录B
[folder] ink=5512 点击结果：selected=openSettings visible=False
```

出图也正常（`attach-menu-sub.png`：左边"历史记录/命令/打开设置"，右边二级三项）。

### 上线前又多验了一步（真机、非提权实例）

另起一个 `--noelevate` 实例（独立数据目录 + 独立互斥体后缀），用真实注入去点它：
中键弹出 → UIA 拿到 3 行（都 enabled）→ 点第 3 行「打开设置」**窗口真的开了、菜单真的关了**。

中间踩了个老坑，记下来：先用**虚拟坐标**去点，落在行上方的留白里，看起来像"点了没反应"。
200% DPI 下，进程不感知 DPI 时 `GetWindowRect` 被虚拟化（÷2），而 UIA / `BitBlt` 给的是物理像素 ——
两者差一倍。以后量菜单尺寸统一用 UIA 的物理矩形，别再拿虚拟坐标去点。

顺带：`--menu-diag` 的分流挪到了 `Host.Start()` **之前**。诊断进程原来会拉起钩子宿主、
跟正在跑的实例抢前台，自己的窗口反而拿不到激活，测出来全是假红。

### 自检

`--only=Middle` 89 项、`--only=AttachMenu` 14 项、全量 **7602 项 0 失败**。

### 代价（写清楚，别装没看见）

- **没有任意层级下钻了**：二级里的文件夹不能再往里展开，只有一级 + 一个二级（v1.6.6 就是这么设计的）；
- 二级是"文件夹 peek 分页"（`FolderPeek`），不是按需加载整棵树；
- v1.7.0 之后给菜单补的"退路选中 exe"（v1.7.17）也跟着没了。

要哪一条回来，单独挑出来重做，别再整块改。
## v1.7.42 — 附加菜单整块回退到 v1.7.17 那版（v1.7.36 里跑的就是它）

### 结论先说

附加菜单的代码在 **v1.7.17（提交 9be3dbb）之后一直没动过** —— 一直到 v1.7.38 都是同一份。
今天 19:00 之后的三轮（v1.7.39 / v1.7.40 / v1.7.41，全在未提交的工作区里）改的正是它，
而用户反馈"越修问题越多"。所以这次**只回退附加菜单**，把这三轮的改动整块撤掉，
回到 v1.7.36 里跑的那份代码。

回退范围（只这几个文件，别的模块一行不碰）：

| 文件 | 处理 |
| --- | --- |
| `UI/Windows/GestureMenuWindow.xaml.cs` | 回到 9be3dbb |
| `UI/Windows/GestureMenuWindow.Cascade.cs` | 回到 9be3dbb |
| `UI/Windows/GestureMenuWindow.xaml` | 回到 9be3dbb |
| `UI/GestureService.MiddleMenu.cs` | 回到 9be3dbb |
| `SelfTest.MiddleMenu.cs` | 回到 9be3dbb |
| `Core/Gestures/MenuClickPolicy.cs` | 删除（v1.7.39 才加的） |
| `SelfTest.AttachMenuInteraction.cs` | 删除（v1.7.40 才加的） |
| `GestureService.CursorOverOwnWindow` | 去掉 v1.7.40 那段"菜单算自家窗口"的登记调用 |

多级下钻（v1.7.0 那套 CascadePanel）、收藏星标、置灰逻辑都在 —— 那些是 v1.7.17 之前就有的，
回退不会丢功能，只是把"按下/抬起配对、几何兜底、点击轮询、悬停判据换源"这四层补丁撤掉。

### 保留下来的两样（都不是行为改动）

1. `GestureMenuWindow.StayOpenForTest`：只给自检/诊断用的"失活不关窗"开关，生产永不设置。
   没有它，诊断进程抢不到前台，窗口一 Show 就被自己的 Deactivated 关掉，什么都测不了。
2. `--menu-diag`：进程内建真菜单 → 采自己那块屏数墨迹像素 → 真注入一次左键。
   这条命令今天证明了"外部截图在 200% DPI 下不可信"，值得留着。

### 回退后的实测（`--menu-diag`）

```
[flat]   ink=2976 frames=94 级数=1 命中=TextBlock
[flat]   点击结果：selected=revealForegroundFile visible=False     ← 点了就执行、就关
[folder] hover 第 2 行 → 级数=2 第2级=子目录A|子目录B（悬停展开正常）
[folder] ink=7864 点击结果：selected=openSettings visible=False
```

### 自检

- `--only=Middle` 89 项全过（比 v1.7.41 少 12 项：那 12 条是 1.7.39 加的点击判定用例，随代码一起撤了）；
- `--only=AttachMenu` 14 项全过；
- 全量 `--selftest` **7665 项 0 失败**。

### 之后怎么修

回退不等于"以后不能再改"。要动附加菜单，先跑 `--menu-diag` 拿基线，
改了再跑一遍对比 `ink / 级数 / selected` 三个数 —— 别再靠外部截图和永远红的用例判断方向。
## v1.7.41 — 附加菜单：点击不再只靠 WPF 消息 + 自检不再对着假红灯修

### 现场（2026-11-30 20:25 复测 v1.7.40）

菜单上屏、悬停展开二级都正常，**点击一律没反应**：明文 `inputplus-menu.log` 里
连一行 `click:` 都没有，加密日志停在「已弹出」之后 —— 说明不是"处理慢"，是**点击没进窗口**。

### 先钉死"到底哪一端坏"

新增 `--menu-diag [--live]`（`UI/MenuPaintDiag.cs`）：在**程序自己进程里**建真菜单 →
采自己那块屏幕 → 数墨迹像素 → 真注入一次左键 → 报 `down/up/activate/selected`。

结论（本机实测）：

```
[normal] 窗口 348x236 ink=4008 颜色数=418 frames=81 源=True 命中=TextBlock
[normal] 点击结果：down=1 up=1 activate=1 selected=revealForegroundFile
[live]   条数=1 标题=打开文件所在位置 → 点击结果同上
```

**窗口画得出来、点击链路在本进程里是通的。** 顺带纠正一件之前看错的事：
外部截图看到"菜单那块是空的"，是因为 200% DPI 下 `GetWindowRect`（虚拟化坐标）和
`BitBlt`（物理像素）不在同一个坐标空间 —— **外部截图对分层窗口不可信，进程内采屏才可信**。
上一轮据此判断"窗口没上屏"会走错方向。

### 三处真修

1. **点击不再只靠 WPF 鼠标消息**（`GestureMenuWindow.Cascade.cs`）。
   悬停泵（40ms）里加物理键轮询：`GetAsyncKeyState(VK_LBUTTON)` 按下时记下**哪一行 + 哪一点**，
   抬起时按 8px 判"点还是拖"，箭头行只展开、其它行执行。用 `_lastHandledClickTick`
   和 WPF 那条路去重 —— 谁先认下这一下谁执行，绝不双触发。
   消息被全局钩子抢先吞掉 / 窗口没拿到前台 / 别的程序抢了鼠标捕获 / 分层窗口命中为透明，
   这四种情况下菜单**照样响应**（系统的键状态不经过消息队列）。
2. **事件源没命中行时按光标几何兜底**（`GestureMenuWindow.xaml.cs`）。
   实测过一次：点的是行中心，`e.OriginalSource` 却是 `ScrollViewer` —— 窗口刚被「补文件名」
   的预热撑大/挪过位，光标落在卡片的投影留白上。以前直接判"没命中任何一行"，
   现在按光标位置再命中一次（`TryEntryAt`），两种判据取其一即可。
3. **自检不再骗人**（`SelfTest.AttachMenuInteraction.cs`）。
   `--selftest` 全程干跑，`InputSender.Click` 里 `Send` 直接 return，**一个事件都不发** ——
   那两条"真点击"用例在自检里**永远红**。前几轮把假红灯当成产品问题去改，方向就是这么偏的。
   现在干跑时记 `[SKIP]`，真点击交给 `--menu-diag --live`。
   「二级也能悬停展开三级」那条也修了：以前写死"二级第 1 行"，而二级列的是 %TEMP% 的子目录，
   排第一的常常是空目录 —— 改成挑出确实有子目录的 `子目录A` 再去悬停。

### 诊断

- `--menu-diag` → `%TEMP%\inputplus-menu-diag\report.txt` + 每个变体一张 PNG；
- `--menu-diag --live` → 走**生产入口**弹菜单（含 ForceForeground / 预热 / 真实条目表）再点；
- `%TEMP%\inputplus-menu.log` 新增 `down:` / `up:` / `close:` 三类行，
  下次"点了没反应"能一眼分清是**消息没来**还是**来了没执行**。

### 自检

`--only=AttachMenu` 19 项全过（含三级悬停）；`--only=Middle` 101 项全过。
### 追加（20:2x 二轮复盘）：鼠标失灵的真正来源

上一轮把这条当成"线程卡死"去查了，方向错了。用户新描述是**鼠标失灵一段时间后自己好** ——
这是输入层的问题，不是阻塞问题。两处真凶：

1. **抢前台的绞肉机**：`WaitAndActivateFolder` 原来是
   `3 秒内每 70ms 试一次，每 4 轮 ForceForeground(allowUnlockTimeout: true)`。
   那一步会**临时把全局「前台锁定超时」改成 0 并广播 WM_SETTINGCHANGE 给桌面上每个窗口**。
   也就是说点完「打开文件位置」之后这几秒，桌面一直在被换前台、被广播 ——
   用户这时点任何东西，焦点都在动，点击落到刚被换走的窗口上，手感就是**鼠标死了**。
   → 现在只试 3 次（120/240/480ms，总共不到 1 秒），**一次都不碰全局设置**，
   并且**用户手按着鼠标键时干脆不抢前台**。

2. **菜单不算"自家窗口"**：手势引擎有一句"指针压在本程序窗口上就放行"
   （`CursorOverOwnWindow`），判据是 `本进程 + WS_EX_TOOLWINDOW/WS_EX_NOACTIVATE`。
   附加菜单是**普通窗口**（要键盘焦点），实测 `EX=0x80008`：LAYERED|TOPMOST，
   两个标志都没有 → 引擎认不出它，把菜单上的左键当**手势起笔吞掉**，
   松手再补发（日志里成对的 `[注入] mouse` 就是它）。
   用户看到的就是"点菜单完全没反应"，而且越点越乱。
   → 菜单窗口在 Show/Close 时登记/注销，引擎先认这张表再放行。

### 还没定位的一条（诚实记录）

`TestAttachMenuInteraction` 里"悬停二级文件夹展开三级"仍然红：一级 → 二级正常，
二级 → 三级不动。这一条是纯 WPF 轮询路径（不经过注入），所以它和上面两条无关，
是**另一个** bug，本轮没查完（当前机器桌面在被使用，窗口位置/光标每跑一次都不一样，
测量不可信）。下一次先量"二级卡片展开后窗口实际多大"，再谈修。
## v1.7.40 — 附加菜单：悬停可能永久失效、点目录可能永远等、打开位置的闸门可能砖化

### 现场（2026-11-30 19:18，用户复测 v1.7.39）

- 「打开文件所在位置」点了没反应，而且整个菜单像卡死；
- 文件夹行：移上去不再展开二级，点下去也不开资源管理器。

加密日志停在 `[中键菜单] 已弹出` 之后 3 分钟**一行 UI 线程日志都没有**
（日志泵还在写后台行），`%TEMP%\inputplus-favorite.log` 也停在 `menu:` 那一行 ——
说明点击**根本没进到处理函数**，而不是"进了以后慢"。

### 三处真问题

1. **悬停判据用错了状态源**：`EvaluateHover` 用 WPF 的 `Mouse.LeftButton`
   判断"左键还按着没有"。那是**我们自己的消息流**推出来的缓存值：一次抬起被吃掉
   （低级钩子抢先 / 别的程序抢了捕获 / 前台切走），它就永远停在 `Pressed`，
   于是悬停从此全灭，只有重开菜单才可能好。→ 换成 `GetAsyncKeyState(VK_LBUTTON)`
   （系统真相，每 40ms 重新问一次）。
2. **点击会因为"没有坐标"被一票否决**：`ShouldActivate(hasPressAt, dx, dy)` 在
   取不到按下坐标时直接判"这不是点击"，日志还写成"移动了 0,0px"。现在只在
   **真的量到位移**时才当拖处理。
3. **打开目录/打开位置都可能无限等**：`JumpToFolderAsync` 一直等
   `FolderOpen.TryLaunch`，而提权那条路走 `Shell.Application` / `SHOpenFolderAndSelectItems`
   —— 这两个 shell 调用**不可取消**，卡住就是永远。菜单于是挂在屏上、行一直转圈、
   资源管理器一个都不开。→ 700ms 硬时限，到点先关菜单、启动留后台；
   失败再补一条提示。`RevealInForeground` 的单飞闸也从 `int` 改成**带 20 秒租约**：
   老实现只有 `finally` 能清，撞上一次永不返回就等于**整个会话**都不再生效。

### 诊断

新增 `%TEMP%\inputplus-menu.log`（明文，只记低频事件：弹出 / 悬停展开 / 点击 /
动作 / 关闭）。下次再出问题，这份文件能直接指出断在哪一步 —— 不用再解密 app.log。

### 自检

新增 `TestAttachMenuInteraction`：真窗口 + 真光标 + 真注入，验证
"悬停展开二级 / 移开收合 / 点目录行交给资源管理器 / 点「打开位置」选中动作"。
桌面不可交互（锁屏、非交互会话）时记 `[SKIP]` 而不是假红。
## v1.7.39 追加 — 点文件夹只展开不开；点击判定改成"以按下为准"

### 现场（2026-11-30 19:02，用户复测上一版）

上一版把"点「打开文件所在位置」卡死"这条修掉了（日志里
`[附加菜单] 点击：action=revealForegroundFile（排队执行）` → 资源管理器确实到了前台），
但**点文件夹**这条还是不对：点下去资源管理器没开，二级目录倒是又展开了一层。

### 根因：点击这一侧**没有"按下"这个概念**

老代码（以及上一版我加的同源校验）都在看**抬起那一刻光标底下是哪一行**。
可悬停展开会在光标右边新开一张卡片，用户手一动，抬起命中的就是那张新卡片 ——

- 上一版之前：执行"另一个人"（点 A 触发 B）；
- 上一版之后：同源校验判 false → 什么都不做 → 而**悬停轮询紧接着补一记展开**，
  用户看到的就是"我点了它，它把二级目录展开了"。

### 修法：以按下那一刻为准

- `MenuClickPolicy.ShouldActivate(hasPress, dx, dy)`：按下时记下**哪一行 + 哪一点**，
  松手时只看位移 —— 超过 8px 算"拖"（不执行），否则执行**按下的那一行**，
  不管松手时它上面是不是已经盖了一张新卡片。
- 行上不再需要"按下与抬起同一行"这条要求（上一版那条已删掉，它是"点了没反应"的来源）。
- 悬停与点击各管各的，语义钉死：
  **悬停 = 只预览展开；点行 = 打开/执行；点行尾 16px 箭头 = 只展开。**

### 另一处：提权时 `explorer.exe` 开不出来

`FolderOpen.Launch` 以前无条件 `CreateProcess("explorer.exe")`。程序以**管理员身份**运行时，
新起的 explorer 带着高完整性令牌，桌面上那个普通权限的资源管理器根本不接管它 ——
CreateProcess 成功、`Ok` 为真、菜单关掉，但**窗口一个都不出来**（连红字都没有）。
现在和「打开文件所在位置」走同一套：提权时先 `HookHostLauncher.TryStartMediumRaw`
让 shell 以普通权限去开，失败才退回直接启动。

### 日志（下一轮复测直接看这几行）

```
[附加菜单] 激活行：<标题> · kind=<Kind> · 目录=<路径/无> · action=<id> · 第 N 级
[附加菜单] 打开文件夹：<路径>（第 N 级）
[附加菜单] 打开文件夹：已交给资源管理器 <路径>
[附加菜单] 打开文件夹失败：<原因>        ← 以前是静默的
[附加菜单] 按下后移动了 dx,dy px → 不当作点击
```

自检：`--only=MiddleMenu` 101 项全过（点击判定 5 条 + 目录判据 3 条为新写，
替换上一版那 6 条"同源校验"用例）。

## v1.7.39 — 附加菜单：点「打开文件所在位置」卡死（整机鼠标没反应）+ 悬停/点击两套逻辑串味

### ① 点「打开文件所在位置」→ 界面线程卡死，鼠标左右键点哪都没反应

**现场（2026-11-30 18:44）**：在 DeepSeekRuntime 里唤出附加菜单 → 点「打开文件所在位置」→
整个软件不响应。日志里最后一行是

```
18:44:30.920 [INFO] 动作：attachMenu
```

之后**什么都没有** —— 连 `%TEMP%\inputplus-favorite.log` 里那句 `reveal:` 都没写出来，
说明"识别 → 决策"还没开始就已经卡住了；18:44:47 用户只能重启。

**根因**：这条点击链路有两步压在**界面线程**上。

1. `Closed` 事件里**同步执行动作**（`OnMiddleMenuClosed` → `_host.InvokeAction`）。
2. 动作里的 `AnchorCanHoldFile()` 要取进程名（`OpenProcess` + `QueryFullProcessImageName`），
   紧接着 `ForegroundFiles.GetOrRefreshAsync()` 还要抢一把和**后台扫描线程**共用的锁 ——
   而扫描那半边在锁里做 `File.Exists`（网络盘掉线 / 移动硬盘睡眠时是十几秒起步）。
   一次慢 IO，界面线程就跟着停；菜单窗口既画不出来也收不掉，
   Topmost 的那块还留在屏上，用户看到的就是"卡住了、左右键点哪都没用"。

**修法（四处，全部是"界面线程不许等"）**：

- `OnMiddleMenuClosed`：动作改成**排队**执行（`AppHost.PostAction` → 动作队列，
  和热键那条路同一条单线程 STA），界面线程只剩一次入队；
- `BeginRevealForegroundFile` / `BeginFavoriteForegroundFile`：界面线程上只抄锚点句柄
  （无锁读）+ 派后台任务，进程名/类名/句柄扫描/路径探测/调起资源管理器全在后台；
- `ForegroundFiles`：锚点三个字段改成 `Interlocked`/`Volatile` 读写 ——
  界面线程读锚点这条路**再也不会等锁**；`RememberedFor` 里的 `File.Exists` 挪到锁外
  （先拷候选、再验存在）。
- 识别另加 2.5 秒硬上限：扫不动就按"没认出文件"走退路，不再让"点了没反应"变成"点了一分钟"。

**另外两道保险**（防"下次又卡在别处"）：

- 菜单提交之后起一个 1.2 秒的保险：窗口还在屏上就 `Hide()`（不再去碰可能卡住的 `Close()`）——
  残骸不会继续盖住用户的所有点击；
- 上一份菜单停在关闭流程里且仍然可见时，下一下唤出会把它强行收掉再开新的
  （以前这种残骸会让"附加菜单此后再也不弹了"）。

### ② 悬停展开 / 点击打开：两套逻辑串味

**症状**：鼠标移到文件夹上，右边展开它的子文件夹（这是第一套逻辑）；点这一行想打开它
（第二套逻辑）—— 结果点开的是别的东西，或者干脆只展开了。用户原话：
"这是一个逻辑，这又是一个逻辑，现在这个逻辑好像有些混了"。

**根因**：点击这一侧**没有配对**。老代码只看抬起那一刻光标底下是哪一行；
而悬停刚在右边新开了一张卡片，手一动，抬起就落在新卡片上 —— 执行的自然成了"另一个人"。

**修法**：

- 新增 `MenuClickPolicy.SameRow`（纯函数）：**按下与抬起必须落在同一层、同一行**，
  而且"是不是点在行尾箭头上"这一项也要一致，否则这一下不算点击（什么都不做，
  绝不在"打开"和"展开"之间猜一个）。`ListBox` 与每一级新建的列表都补了
  `PreviewMouseLeftButtonDown` 记账。
- 左键按着的时候**冻结悬停判定**：按下的那 100ms 里不再新开卡片，
  菜单不会在手指底下换层。
- 语义写死在注释里，两条路互不吞并：**悬停 = 只预览展开，永不打开资源管理器；
  点行 = 打开 / 执行；点行尾箭头 = 只展开。**

自检：新增 10 条（点击配对 6 条 + 锚点 5 秒副本 4 条），`--only=MiddleMenu` 99 项全过。

## v1.7.38 追加 — 彻底关掉"自动重启"

### 现场（2026-11-30 16:21，用户正在拖液态磨砂的滑杆）

```
16:21:42 键盘钩子已经 10 秒没收到任何按键 → 改由 Raw Input 触发热键
16:21:45 键盘钩子漏掉了 12 个物理按键 → 重装（第 1 次）
16:21:49 钩子自检第一轮没过
16:21:51 又漏 6 个 → 重装（第 2 次）
16:21:57 管理员权限下钩子收不到按键 → 改用普通权限重启   ← 窗口就这么没了
16:21:58 新进程接手 → 16:22:03 旧进程退完
```

### 三个自动重启入口，全部改成"只提示、不重启"

1. `ProbeHookOnce`：探针两轮收不到自己注入的 F24；
2. `HOOKFAIL`（宿主报告钩子没生效）；
3. `CheckHookTraffic`：`_hookHeals >= 2` 后仍漏物理按键。

三处原来都调 `RestartSelfForHookRecovery()`。问题在于**这三条判据都会误判**：

- `SetWindowsHookEx` 返回 0x0（安装失败）时探针必然收不到键 —— 日志里 16:15:40、16:21:58 都有 `安装结果=0x0`；
- 用户正在拖滑杆/开面板时，注入的探针键可能被前台窗口吃掉；
- 远程桌面、输入法保护、杀软都会让"提升进程的全局低级钩子"失效。

而重启**并不是必需的**：Raw Input 兜底早就接管了热键（日志里那句"改由 Raw Input 触发热键"）。
所以现在三处统一为：记一条日志 + 提示一次 + 继续用 Raw Input；要不要降权重启，
交给设置里的「以普通权限重启」这个明确入口。

代价说明：钩子失效期间热键"能触发但不吞键"（触发键会透给前台程序）；
要彻底恢复钩子，手动重启一次即可。
## v1.7.38 追加 — 手势轨迹按 WG2 移植 + 液态磨砂三处修正

### 1. 手势轨迹：两条口径一起抄，缺一条就出折线

| 口径 | WG2 出处 | 我们之前 | 现在 |
| --- | --- | --- | --- |
| 描边线帽/转角 | `PathView.xaml.cs` 三个 Pen：`StartLineCap/EndLineCap=Round`、`LineJoin=Round`；GDI+ 版 `A/U.cs` 同样 | WPF 默认（平头 + Miter 尖角） | 三支笔都 Round/Round/Round |
| 画用采样距离 | `PathView.Add`：`DistanceSquared < 1` 才丢（约等于每个鼠标事件都收） | 直接用识别那套 20px | 新增 `_draw` 密点列（1px），识别仍用 20px 的 `_points` |
| 切角 | `U.F()`：≤128 点做一轮 Chaikin，超过不动 | 一致 | 一致（现在是"密点超过 128 就直接连"，本来就够圆） |

20px 一个点的折线，无论怎么切角，画大圆都能看出棱；WG2 的圆之所以圆，是因为它画的是几百个点的密折线。

### 2. 液态磨砂：面板"上面一半和下面一半材质不一样"

玻璃层在**第一帧还没贴上去**的时候就已经被 `ShowWindow` 了，露出来的那块是窗口底色。
原生层新增 `pending_show`：`set_visible(true)` 只记账，等 `present()` 成功才真正显示；
窗口尺寸变化时同理（先重合成再显示）。

### 3. 液态磨砂：像是两个 Qbar 叠在一起

`InvalidateQbarWindow`（切主题时作废窗口）原来不管 `Close()` 成不成功都把字段置空 ——
关失败时窗口还活着、带着自己的玻璃层留在屏幕上，下次唤出又是一个，于是"两个 Qbar 重叠"。
现在：先 `HideQbar()`（顺带隐藏玻璃层）→ `Close()` → 成功才置空；失败保留引用并记日志。

### 4. 染色浓度范围放宽到 0~100（0 = 只有模糊，最透）
## v1.7.38 追加 — 液态磨砂：延迟、拖拽、参数、设置页崩溃

### 1. 玻璃层跟不上背后的画面（"有延迟"）

旧实现把出图挂在 **DispatcherTimer（界面线程）** 上，90ms 一拍，而且每拍都跑一遍
`抓屏 → 6+5 级 Kawase → 合成 → 回读贴图` —— 界面线程被自己占着，实际帧率只有十几帧，
背后内容一动要几十上百毫秒才反映到玻璃上（liquidDX11 是独立渲染循环，所以没有这个问题）。

改成 **独立渲染线程 + 60fps**（16ms 一拍），界面线程完全不参与。同时给原生层加了脏标记：

- 桌面来了新帧 → 跑模糊；
- 窗口挪了 / 参数变了 → 用现成的模糊图重新合成（不重跑 Kawase）；
- 都没有 → 直接返回。

实测（28 核归一）：默认材质 + Qbar 打开 ≈ 6.7%，液态磨砂 ≈ 9.8%（多出的约一个核是 60fps 冒烟成本）；
改之前空闲时每拍都重跑模糊，白烧近 3 个核。

### 2. 液态磨砂下面板拖不动

分层窗口（`AllowsTransparency=True`）的命中测试按像素 alpha 走：底板 `Brushes.Transparent`
的地方鼠标事件直接穿给下面的玻璃窗口。底板改成 alpha=1 的纯黑画刷（肉眼不可见，但可命中）。

### 3. 参数可调

外观页新增「模糊强度 / 染色浓度 / 边缘高光」三个滑杆（只在该材质下生效），
原生 `ipglass_set_params` 扩成 `(tint, blur, rim, radius)`，圆角按 DPI 换算。

### 4. 设置页打不开（"向 UIElementCollection 添加值引发了异常"）

前一次改 XAML 时插错了行，留了一行**孤儿属性**（`Style="..." TextWrapping="Wrap" />`），
整页 XAML 解析失败 —— 点「Qbar 面板」就弹出那条错误。删掉那一行即恢复。
## v1.7.38 追加 — 液态磨砂：面板可以拖了 + 三个参数可调

### 1. 面板拖不动（分层窗口的命中测试）

`AllowsTransparency=True` 之后，命中测试是**按像素 alpha** 走的：底板用 `Brushes.Transparent`
（alpha=0）的地方，鼠标事件直接穿到下面那层玻璃窗口，"按住面板拖"就变成了没反应 ——
只有点得到文字/行的地方才有感觉。

修法：液态磨砂下底板改成一个 alpha=1 的纯黑画刷（肉眼不可见，但这一片可命中）。

### 2. 三个参数进设置

外观页在「面板材质」下面新增（只在该材质下生效）：

| 设置项 | 范围 | 默认 | 原生侧 |
| --- | --- | --- | --- |
| 模糊强度 | 30%~400% | 100% | Kawase 的半个纹素偏移 × spread（`cbuffer BlurParams : register(b1)`） |
| 染色浓度 | 0~60% | 22% | `AccentGradient` 等价的 alpha（0 = 只留模糊，没有雾感） |
| 边缘高光 | 0~100% | 80% | 合成着色器里那圈"玻璃厚度"的强度 |

圆角半径不再写死 12px，改成 `8 × DPI`，和 WPF 面板的 8px 圆角对上。

原生侧 `ipglass_set_params` 签名同步扩成 `(tint, blur, rim, radius)`；
顺手删掉了 `ipglass_create` 里那个 `static mut G_GLOBAL` —— 它每次 create 都会把上一份
Box 再 free 一次（同一进程连开两个实例必崩，0xC0000005），纯属早期脚手架残留。
## v1.7.38 — Qbar 新增「液态磨砂」主题（原生 D3D11 玻璃层），默认主题不动

### 1. 为什么不是继续修系统亚克力

本机（Win11 26H1 / build 28000）上 `ACCENT_ENABLE_ACRYLICBLURBEHIND` 已经退化成"填一块实心浅色"，
`DWMWA_SYSTEMBACKDROP_TYPE=Acrylic` 也只给固定 tint、背后不糊（两条都实测过，见 `ThinAcrylic.cs` 的注释）。
所以「液态磨砂」走 liquidDX11 那条路：**自己抓桌面 → GPU 模糊 → 自己画玻璃**，完全不依赖系统那两层。

### 2. 新增原生层 `src/ipglass`（Rust cdylib，约 150KB）

- `DXGI Desktop Duplication` 抓整屏 → `CopyResource` 到纹理；
- `Dual Kawase`：6 级降采样 + 5 级升采样（照 `liquidDX11/backdrop.cpp` 的 `RunBlur`）；
- HLSL 合成：染色 + 内边缘高光 + 圆角 SDF（圆角外露原图）+ 外侧压暗；着色器用
  `D3DCompile`（`d3dcompiler_47.dll`，系统自带）在运行期编译，不需要 fxc 工具链；
- 出图：渲染到离屏纹理 → staging 回读（**按 `RowPitch` 逐行拷**）→ `StretchDIBits`；
- 窗口：`WS_EX_TOOLWINDOW|NOACTIVATE|TOPMOST`，`SetWindowPos(hWndInsertAfter=Qbar)` 挂在 Qbar 正下方一档，
  `SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE)` 避免把自己拍进背景。

本机没有 MSVC，这条是用 `windows` crate + rustc 自带 linker 编的，构建方式见 BUILD.md。

### 3. 托管侧

- 新设置 `Qbar.Material`：`"default"` / `"liquid"`；设置页「外观 → 面板材质」两个单选；
- 液态模式必须**分层窗口**（`AllowsTransparency=True`，底板要真透），默认主题必须**不**分层
  （系统亚克力要求）——两者互斥，所以切主题时 `InvalidateQbarWindow()` 把窗口作废、下次唤起重建；
- 液态模式下 WPF 侧把底板全透明、强制关掉系统亚克力，只留文字与边框；
- 玻璃层跟进窗口的 `LocationChanged/SizeChanged`；收起时只隐藏（不销毁），
  连续 5 帧抓不到桌面（锁屏 / 远程桌面）就整层退回默认材质。

### 4. 踩到的两个坑（都写进注释了）

1. **`SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE)` 会让所有截图看不见这个窗口** ——
   连自己验收用的 `CopyFromScreen` 也一样。一度被判成"根本没画"。现在加
   `IPGLASS_ALLOW_CAPTURE=1` 环境变量专门给验证截图用。
2. **全屏三角形 + 未按行距回读** 会在面板里留一道斜线接缝。改成两个三角形的 quad
   + `RowPitch` 逐行拷之后消失。

### 5. 验证

自检 7660 项全过；真机截图（隔离数据目录 + `IPGLASS_ALLOW_CAPTURE=1`）确认：
液态磨砂面板能透出背后壁纸的模糊；Esc 收起后玻璃层同步隐藏；默认主题行为与之前一致。
## v1.7.38 — 「软件自己关了」：重启交接时旧进程还没退完，新进程先把自己判成"已有实例"

### 1. 现场（2026-11-30 14:05，本机）

```
14:05:15.785 管理员权限下钩子收不到按键（普通权限下同一台机器是正常的），改用普通权限重启
14:05:15.818 当前是管理员权限：经 explorer.exe 以普通权限启动（下一次启动按普通权限跑）
14:05:17.622 已有实例在运行，唤醒它并退出        ← 新进程，只等了 1.2 秒
14:05:18.785 退出同步：已上传 …（网盘还在传）
14:05:21.891 [退出] 设置已落盘、干净退出标记已写  ← 旧进程这才退完
```

新进程 14:05:17 就退出了，旧进程 14:05:21 才退完 —— **中间谁也没在跑**。
用户看到的就是"软件莫名其妙自己关闭、托盘也没了"。

三处叠加造成的：

1. **借 explorer 降权启动时命令行是空的**（explorer 只认"要打开的那一个对象"，
   多给的参数会被当成第二个路径）。所以新进程命令行里没有 `--elevated`，
   单实例等待预算按普通启动取 **1.2 秒**；
2. 旧进程的退出链（网盘同步 / Rust 索引 / UIA·COM 收尾）实测要 **4~7 秒**，
   这 1.2 秒必然等不到；
3. 旧进程"拉起就退"，没有任何"新进程接上了吗"的确认。

### 2. 修法

- **新进程认交接标记**：`HandoverWaitMs()` 在启动时看
  `restart-medium.once`（2 分钟内）/ `hook-self-restart.txt`（1 分钟内）
  这两个"我是被交接出来的"凭据，命中就把等待预算放到 **20 秒**。
  普通双击启动时它们不存在，不会白等。
- **旧进程等到新进程真接手才退**：`WaitHandover()` 每 200ms 问一次
  `SingleInstance.IsHeldByAnotherProcess()`（打开同名互斥体 + `WaitOne(0)`），
  拿到"新进程持有"才 `ExitApp()`；25 秒还没接手就**撤销这次重启**（删标记 + 提示），
  继续用当前进程跑 —— 钩子坏着也比整个程序没了强。
- **单实例判据不再拿"名字存在"当"有人在跑"**：
  `new Mutex(true, name, out created)` 在对象已存在时会**忽略**初始拥有请求，
  而那个对象可能只是别人留着句柄、没人持有的空壳（正在退出 / 刚 Release）。
  现在补一次 `WaitOne(0)` 才判真假，并在超时前不会误杀。

### 3. 顺带记一笔：这次为什么会想重启

14:04:34 起键盘钩子连续被系统摘掉（`钩子漏掉了 12 / 26 个物理按键`），
进程内重装两次都失败（`安装结果=0x0`），随后自检也不通过 —— 那是另一条线
（钩子回调偶发 95ms 长尾，见 13:45:52 的日志），这一版先保证**它不会把程序弄没**。
## v1.7.37 — 真正的根因：管理员模式下注入被"下沉"进一条没人收的管道

> 现场（2026-11-30 13:2x–13:4x，本机）：手势画出来了、提示条也弹了，浏览器标签页不关；
> 别名命中、日志写着「展开＝;ipdv 删除=5」，屏幕上却一个字都没动（只有粘贴进去的正文，
> 触发词原样留着）。两个毛病是**同一个**原因。

### 1. 根因：`INJECT` 命令堆在主进程的队列里，宿主一条都没收到

主进程是管理员（日志：`以管理员身份运行；注入路线：HookHost`），于是所有注入都走
`InputSender.Send` → `InjectionBridge.TryForward` → 主进程的命令队列 → 控制管道 → 钩子宿主代发。

实测（把 `\\.\pipe\clp-hook-<pid>-cmd` 当客户端连上去）：**管道里没有任何客户端**，
而队列从启动起就把所有 `INJECT` 攒着 —— 鼠标平滑、键盘回删、手势快捷键全在里面。
`TryForward` 只往无界队列里塞一条就返回 `true`，于是：

- 「已下沉给钩子宿主（累计 N 次）」一直打，日志看起来一切正常；
- 真正 `SendInput` 的那半边从来没被执行；
- **只有 `CopyChord`（走裸 `SendInput`，绕过 `Send`）还好用** —— 这就是"别名只粘贴、不回删触发词"。

### 2. 修法（两条，互为兜底）

1. **宿主与主进程同一完整性级别时不再下沉**（`ElevationState.ResolveRoute` 第 3 条例外）。
   日志里那句「⚠ 宿主也是提升的」正是这种形态：高 → 低本来就不受 UIPI 限制，
   下沉既没有收益，又平白多一条"管道堵住就全丢"的失败路径。现在同级直接本进程发。
2. **队列有上限（32 条），塞不进去就如实返回 `false`**。
   `Send` 看到 `false` 会立刻改走本进程 `SendInput` ——
   任何情况下"静默吞掉"都不再可能。

自检新增一条：`注入路由：宿主与主进程同级时改由本进程直接发送`。

### 3. 顺手核对的手势部分

对照 WGestures 2 的 `SendKeysCommand.Execute`：发键前切前台、每键一次 `SendInput`、
间隔 5ms、末尾不等 —— 与 1.7.36 对齐的写法一致，手势侧不用再改。
这一版改的是**注入这条腿走哪条路**，不是发送姿势。

## v1.7.36 — 手势动作按 WGestures 2 的顺序发送（发键前再切前台、键间隔 5ms）；执行前后各记一行前台

> ⚠ 先纠正想当然：我上一版（1.7.35）把「Ctrl+W 没生效」归到"合成键 wScan=0、被 Chromium/Qt 丢掉"，
> **这个判断是错的** —— `InputSender.KeyInput` 第 369 行本来就 `if (!unicode && scan == 0) scan = ScanOf(vk);`，
> 扫描码一直在补。所以那一版对发送姿势的改动没有实质修复作用，这里改正记录。

### 1. 按 WG2 源码对齐的两处（`SendKeysCommand.Execute` + `V.A(...)`）

用户的要求：「不要自己改动，参考 wgesture 的源代码来改，自己改可能改错」。

逐行对照后，真正**不一样**的只有两处，都把 WG2 的写法搬过来：

- **发键之前再切一次目标窗口**。WG2 `SendKeysCommand.Execute` 在 `Task.Run` 里先
  `a.H.B(new IntPtr(query.WinId))`（`H.cs:1348` 就是 `SetForegroundWindow`）**然后**才发键。
  InputPlus 原来只在"决定要不要投递"时切一次，等真正执行时焦点可能已经变了
  （浮层收起动画、上一笔的提示条）。现在在 `InvokeAction` 前再切一次。
- **键间隔 5ms**。WG2 `Execute` 里是 `send.A(V.a_f2.A, 5, …)`，`V.A(...)` 里
  `Thread.Sleep(P_1)` = 5ms，而且**最后一个键之后不 sleep**（`V.cs:947`
  `if (num2 < count - 1 && P_1 > 0)`）。这边跟着改：每个键一次 `SendInput`、间隔 5ms、末尾不等。

核对过、确认**本来就一致**的点（不用改）：`wVk` 与 `wScan` 同时填、扩展键带
`KEYEVENTF_EXTENDEDKEY`、注入带 `dwExtraInfo` 标记、修饰键无论成败都抬起
（WG2 在 `A(ref A_f6, …)` 里逐个 `WM_KEYUP`）。

WG2 里**不该照搬**的两处：`WM_SYSKEYDOWN`（SendInput 没有 SYSKEY 标志，按住 Alt 时系统自己会提升，
那是它内部事件模型的写法）；`LockWorkStation()` 的 Win+L 特判与 `ClipCursor`（那是它自己轨迹的副作用，
InputPlus 有对应的锁屏动作）。

### 2. 执行动作**前后各记一行前台**

`%TEMP%\inputplus-gesture.log`：

```
执行 customKey 前台=msedge.exe 目标窗口=Chrome_WidgetWin_1 参数={"Key":"ctrl+w",…}
执行完 customKey 前台=msedge.exe
```

两行配对看就能分开两种完全不同的故障：**切不过去**（后一行还是旧窗口 / 变成自己）
和**发了但程序不认**（两行都是目标程序）。

### 3. 别名的 ASCII 退路收窄（v1.7.33 那刀切太宽了）

v1.7.33 把**所有**纯 ASCII 触发词整体绕回 v1.5.8.1 的老路（命中就按触发词长度回删）。
实测打脸（2026-11-30 13:04，记事本，输入法中文标点）：5 个退格全被输入法拿去删拼音，
屏幕上那个全角 `；` 还在，展开的内容反而落进组字串：

```
13:04:25 展开=;ipdv 删除=5 组字=False 镜像=可读 前=[；] 后=[；] 前台=inputplus.exe
```

现在：**能取消组字就走精确路径**（取消组字 + 只回删前缀），只有"连组字都处理不了"
时才让纯 ASCII 触发词退回老路；含汉字的触发词仍然放弃。

### 验证

`--only=Gesture` 369 项、`--only=Snippet` 208 项、`--only=CornerSingleBinding` 37 项，全 0 失败。


三件事都是现场查出来的，不是猜的。

## v1.7.33 — 边缘手势照抄 WGestures 2 的边角判定；别名「全角符号 + 空格」回退到 v1.5.8.1

> 本版吃下 1.7.31 / 1.7.32 两个**未发布**的中间版本（只在本机装过，没有 tag、没有上传），
> 改动全部并在这一版里：一半是边缘手势，一半是别名（含全角符号折叠）。
> 两件事的报障原话分别记在各自的段落里。

### 一、边缘手势：`src/A/O.cs` 逐行移植（新文件 `Core/Gestures/Wg2EdgeTrack.cs`）

**报障原话**：「鼠标手势边缘手势的触发存在问题。具体问题你也别管了，你就按照 WGestures 2
的源代码直接覆盖回来。」

在那之前（1.7.30）还是自己调的「进角 8px / 离开 24px 方块」—— 那一串数字是一轮轮改出来的
（60 → 220 → 24 → 方块），并没有一个来自 WG2。这版把判定整段换成 WG2 的原模型：

| 数 | 值 | 出处 |
| --- | --- | --- |
| 进入距离 | 6px | `O.cs` `A_f = 6.0` |
| 离开一条边 | 16px | `O.cs` `a_f = 16.0` |
| 离开一个角 | 20px（**任一方向**） | `O.cs` `B_f = 20.0` |
| 角/边分界（方块） | 100px | `O.cs` `b_f = 100.0` |

- **哪个区**由一次判定给出：距边 6px 以内才算到；两个垂直方向都 ≤6px 是**角**；
  只有一个方向近、且另一方向仍距 100px 以上才是**纯边** —— 所以「贴着上边缘从角上往右蹭」
  在离角 100px 以里**既不是角也不是边**，不会来回切换（这就是连响的根源）。
- **只有状态变了才动作**：停在角上不动、沿边滑动都不重复触发；要再触发必须真的离开再进来。
- **换区要两次采样**（WG2 也是这样：一次只做「离开」，下一次才「进入」）—— 自检里钉住了。
- 矩形取**指针所在那块显示器**（`MonitorFromPoint`），不是整个虚拟桌面。

**触发改由鼠标钩子的移动事件驱动**（`KeyboardHook.MouseMoveEvent`）：以前只有 60ms 一条轮询，
手快一点就整个跳过 6px 的进入窗口，用户看到的是「有时候得慢慢再滑一下」。现在每次指针移动都判
一次（钩子线程只记位置、折成一次界面线程采样，高频移动不会堆积），60ms 轮询降级为兜底。

**贴边滚轮与「角上滚轮」共用同一套判定**：`OnWheel` 不再用固定的 `CornerSize` / `EdgeSize`
两个同心带去猜，直接问边角状态 —— 以前角上永远是「边」先命中（`EdgeAt` 先看 top），
`EdgeSize` 出厂 3px 那条死带子也一起没了。

**每次状态迁移写一行明文**（`边角 9→0 于 (12,15) 距离=12.0`，落在 `%TEMP%\inputplus-gesture.log`）：
下次再有「连响 / 不响」，一行就能定位是哪次采样判错了。`docs/MEMORY-角落手势.md` 也按新模型重写
（原来记的是 8px/24px 那套）。

### 二、别名：纯 ASCII 触发词回退到 v1.5.8.1 的展开路径

**报障原话**：「通过全角符号，通过在输入法里面输入符号，然后按空格触发别名的这个功能没有了，
回退一下原来有。」/「找一下之前的版本能不能回退一下。」

**分水岭是 v1.6（`e7141bd`）**。`git show 16f2bc5:.../HotkeyEngine.Triggers.cs` 里，
v1.5.8.1 的空格分支只有三行：

```csharp
if (opt.ExpandOnSpace && vk == 0x20)
{
    var ready = SnippetMatcher.MatchSpan(list, _snippetBuffer.Snapshot(), ForegroundProcess);
    if (ready == null) { _snippetBuffer.Reset(); return false; }
    ExpandSnippet(ready.Value);     // 按触发词长度回删 + 打内容
    return true;                    // 吞掉空格
}
```

没有任何输入法判定。v1.6 在这条路上加了四样东西（回读控件文本、组字检测、「取消组字只删前缀」、
以及一个**放弃分支**），其中放弃分支是全链路里唯一一个「触发词明明命中了、却什么都不做」的出口：

```csharp
if (composing && !CanHandleImeComposition())
{
    // 读不到控件文本、也没有 IMM 上下文 → 不吞空格，放弃展开
    return false;
}
```

而中文输入法下这个组合很常见（`；mail` 的字母还在组字串里、Chromium / 微信读不到正文），
于是「全角符号 + 空格」看起来就是「功能没了」。

**改法：按触发词是不是纯 ASCII 分流。**

- **纯 ASCII 触发词**（`;mail`、`；mail`、`、tel`……折完全在 ASCII 内）→ 走 v1.5.8.1 原路：
  `ExpandSnippet(ready)`，按触发词长度回删再打内容，吞掉空格。
  这条为什么安全：触发词全由键盘字符组成，屏幕上那串要么在控件里、要么在输入法的组字串里，
  而**一个 Backspace 吃一个**（组字中的退格删的是拼音）—— 已上屏 / 还在组字 / 根本没组字，
  三种情况删够长度之后屏幕都干净。v1.5.8.1 用了很久的就是这个行为。
- **含汉字的触发词**（`中文`、`地址公司`）→ 继续走组字判定：屏幕上的字和敲了几个键对不上，
  只能取消组字 + 只回删前缀，或者干脆不吞空格。这条没有回退。

判据是纯函数 `SnippetMatcher.IsAsciiOnly`（折叠之后再判），自检 6 条钉住。

**没有回退的一件（故意的）**：v1.5.x 还有一条「前缀一出现就把输入语言切到英文」的旁路
（`ImeGuard`，v1.6 删掉）。**不恢复它** —— 那是替用户换输入法，用户当初的原话是
「input plus 不应该能够自己换输入法」。纯 ASCII 走回删就够了，不需要动布局。

**全角 / 兼容形式折叠补了 NFKC 兜底**：`SnippetMatcher.Fold` 原来只有 40 多个手写映射
（只覆盖 U+FF01–U+FF5E 的常见全角形态）。输入法从**符号面板 / 全角模式**送出来的是
`﹔`(U+FE54)、`︓`(U+FE13) 这类兼容形式，甚至是全角字母（`ｍａｉｌ`）—— 表里一个都没有，
于是「用输入法打符号触发别名」整条路对不上。现在表后面补一层 NFKC（只接受折完仍是单字符的
结果，保持 1:1，删除数不变），整段 U+FF00 与 U+FE30–U+FE6F 一并覆盖。

**「命中却放弃展开」现在有明文现场**：那条出口无条件往
`%TEMP%\inputplus-snippet-giveup.log` 写一行 —— 命中哪条、组字串是什么、能不能读控件文本、
前台是谁。以前只有加密日志 + `CLP_SNIPDBG` 环境变量（要重启程序），所以每次都只能猜。

### 验证

`--only=CornerSingleBinding` 37 项（新增 24 条：四个常量、进/离边、进/离角、100px 方块分界、
换区两次采样、掩码↔角号、以及「手在角上原地抖 0 次触发」）· `--only=Gesture` 369 ·
`--only=Snippet` 208（新增 15 条：分流判据 6 条 + `；` `﹔` `︓` `／` 全角字母等折叠 9 条）·
全量 `--selftest` **7657 项 0 失败**。发布件自己再跑一遍 `--selftest --only=Snippet` /
`--only=CornerSingleBinding` 同样 0 失败。产物 `dist\1.7.33\InputPlus.exe`。

**边缘手势真机实测**（装到 `D:\software\myself`，轨迹 `%TEMP%\inputplus-gesture.log`）：

```
14:45:10.313  热角触发：角 1「上一个应用」→ switchPrevApp     ← 进角，一次
（接着在角里原地抖 5 下，全程 <20px）                          ← 0 次
```

**别名真机端到端还没做**：装着的实例是提权进程、钩子在它手里，我既停不掉也不能覆盖它的 exe，
塞不进干净的对照。退出托盘里的 Input Plus 再启动，就能用中文输入法打 `；mail` + 空格复现。

## v1.7.30 — 热角按 WG2 的「方块带」判离开：沿边滑动不再连响，真正离开才复位

**报障 + 现场**（1.7.29 的明文轨迹）：

```
14:07:13.495  热角触发：角 1「上一个应用」
14:07:13.888  热角触发：角 1「上一个应用」   ← 393ms
14:07:14.262  热角触发：角 1「上一个应用」   ← 374ms
```

**核对 WG2 源码**（`src/A/K.cs`、`YingDev.WGCore/RectEdgeCorner.cs`）：

- WG2 的角/边是**方块带**模型（`RectEdgeCorner` + `RectCorner`/`RectEdge`），不是"离角落多远"的半径；
- 进角那一刻就把这一步记下来（`A_f11.A(ec, pos)`），离开时按停留时长决定算不算
  （`K.cs:491` 的 `A(ec, pos, dwellMs)`）；
- 它**没有长时间冷却**：`K.cs:318` 那条 `now - leaveTime < 100ms` 的分支是"刚离开又回来
  → 再补一次触发"，说明连续两次滑到同一个角本来就该响两次；
- 但它的"离开"指的是**离开那个角所在的方块带**，不是"沿一条边挪开 N 像素"。

**我们的差异**：1.7.29 用"离角 24px 的半径"判复位 —— 手贴着上边缘往右滑 25px 就算离开，
稍微抖回来就又触发，于是同一次"手搭在角上蹭一下"连响三次。

**改法**（`GestureService.LeftCornerSquare`，纯函数、自检直接喂屏幕矩形）：

- 复位要求**两个方向都离开那个角**：左上角 = x 越过 left+24 **且** y 越过 top+24；
  贴着上边缘往右滑、或者贴着左边往下滑，都不算离开。
- 仍然**没有任何时间限制**：把指针从角上挪开（两个方向都走）再滑回来，立刻触发第二次。
- 数字不变：碰到 8px 触发，离开 24px 方块复位。

**验证**：`--only=CornerSingleBinding` 17 项（新增 5 条：角内/沿上边/沿左边/两个方向都离开/
右下角同理）· `--only=Gesture` 369 · `--only=GestureChord` 17，全 0 失败。
产物 `dist\1.7.30\InputPlus.exe`。

## v1.7.29 — 热角改成「碰到就触发」：删掉时间防抖，离开距离 220 → 24px

**要求**（用户原话）："判断阈值太宽了，不能中间留着间隔，我要连续滑两次左上角就应该会连续触发
两次左上角的功能，中间不要留任何限制，要实现碰到就触发。"

**改法**：

- **删除时间防抖**：`CornerRefireGuardMs`（1000ms）和 `CornerRefireBlocked` 整条去掉。
  现在没有任何"多久之内不许再触发"的限制。
- **离开距离 220 → 24px**：`_hotArmed` 只用来挡住"指针在角上原地抖"造成的连环触发；
  只要滑出 24px 再滑回来就算一次新的进入，立刻再触发。触发距离保持 8px。
- 这两个数改成 `GestureService.HotCornerTriggerPx = 8` / `HotCornerResetPx = 24` **常量**，
  不再读设置 —— 这个手感前后调了四版（80 → 220 → 常量 24），留着旧配置值只会让行为漂。
  `GestureOptions.HotCornerReset` 保留字段但已废弃（老配置照常能读）。
- 触发日志保留（`热角触发：角 X「名字」→ 动作`），继续写明文轨迹。

**验证**：`--only=CornerSingleBinding` 12 项（含"触发/离开距离就是 8/24px"两条钉住常量）·
`--only=Gesture` 369 项，全 0 失败。产物 `dist\1.7.29\InputPlus.exe`。

**已知取舍**：24px 很小，手抖着在角上晃（超过 24px 又回来）会连着触发 —— 这正是"碰到就触发"
的代价。真觉得太灵敏，把常量抬到 40 左右即可（一行）。

## v1.7.28 — 热角"离开多远才算离开"：80px → 220px，同一条热角不再连触两次

**现场（用户给的明文轨迹，1.7.27 已带防抖）**：

```
13:49:39.355  热角触发：角 2「显示桌面」
13:49:39.747  热角防抖：角 2「显示桌面」被挡下（距上次 390ms）
13:49:40.121  热角触发：角 2「显示桌面」      ← 766ms 后又执行了一次
```

**根因**：不是数据里两条，也不是"同一拍执行两遍"——是**重新武装的判定太松**。
`HotCornerReset` 默认 80px，而用户是 200% 缩放，80 物理像素只有 **40 逻辑像素**：
指针在角上轻轻一抖就先"离开"（越过 80px，重新武装）再"回来"，于是同一条热角连着触发。
日志里 390ms / 453ms 那两条"被防抖挡下"正说明：那两次它已经重新武装了，只是被我
600ms 的防抖拦住了；到 766ms 防抖一过，就第二次执行。

（同一次记录里的 角4、角1 是用户从右上→右下→左上一路划过去，各触发一次，属于正常。）

**改法**：

- `HotCornerReset` 默认 **80 → 220px**（200% 缩放下约 110 逻辑像素）；
  存量配置里还等于旧默认值的，由 `GestureDefaults.Ensure` **就地抬到 220**（用户自己
  改成别的值就不动），日志会写一行说明。
- 触发防抖 `CornerRefireGuardMs` **600 → 1000ms**：即便重新武装了，1 秒内也不执行第二次。
- 每次触发/被挡继续写明文轨迹（`%TEMP%\inputplus-gesture.log`），下次一眼能看出来。

**验证**：`--only=CornerSingleBinding` 13 · `--only=Gesture` 369 · `--only=GestureChord` 17，全 0 失败。
产物 `dist\1.7.28\InputPlus.exe`。

## v1.7.27 — 角落触发侧也上锁：一次进角只执行一次，并且留痕

**报障**：1.7.26 之后仍然双触发 —— 左上角出「通知」又出「切换 App」，右下角出两个「显示桌面」。

**查证**：数据侧其实是干净的。1.7.26 的迁移在 13:40:50 已经跑过（日志里有
`[手势] 角落手势「显示桌面」改成悬停热角（角 4）` + `删掉 2 条重复的角落点击手势`），
导出配置确认就是 4 条 hotcorner、每角一条。所以问题在**触发侧**：
热角是一个 60ms 的轮询，`_hotArmed` 只要被重新武装（指针滑出重置区再滑回来、
或者一次"移过去"被算成两次进角），就会再执行一遍；而动作是 `win+d` / `win+a` 这类，
两次执行在屏幕上就是两个面板/两条名字。

**改法**：

1. **触发侧防抖**：`GestureService.CornerRefireBlocked`，600ms 内第二次进角一律不执行。
   纯函数，自检直接喂时间戳。
2. **每次热角触发都留痕**：`热角触发：角 X「名字」→ 动作` 和
   `热角防抖：角 X「名字」被挡下（距上次 Yms）`，同时写 app.log 和
   `%TEMP%\inputplus-gesture.log`（明文）—— 下次再有"两个"，一眼能看出是哪条。
3. **数据侧规则改成每次启动都收敛**（`GestureDefaults.UnifyCorners`，幂等）：
   同一个角优先留 hotcorner；只剩 corner 的角原地改成 hotcorner（动作/Id 不丢）；
   同角多余的 corner / hotcorner 全删。导入、手改、同步再造出重复也会被拍平。

**验证**：`--only=CornerSingleBinding` 13 项（含新增 3 条防抖规则）· `--only=Gesture` 369 ·
`--only=GestureChord` 17，全 0 失败。产物 `dist\1.7.27\InputPlus.exe`。

**要复现就给我这三行**：重开后在 `%TEMP%\inputplus-gesture.log` 里搜「热角」，
把 `热角触发：…` 和 `热角防抖：…` 那几行发我。

## v1.7.26 — 角落手势：一个角只绑一个、只触发一个，右下角也能在列表里看见

**报障**（2026-11-29）：边缘手势里只有左上/右上/左下，**没有右下角**；可右下角悬停却能触发
「显示桌面」（用户以前自己加的），列表里看不到它。另外**左上角同时触发两个功能**（通知 + 显示桌面）。
要求：每个角只能绑一个功能、只能触发一个，而且设置好的要在对应位置看得见。

**根因**：角落被两套 kind 各记了一份。

- WG 导入留下 3 条 `corner`（到角上点一下），角编号还是老映射算错的：
  显示桌面=4（右下）、切换 App=1（左上）、通知=2（右上）；
- 后来补导入又加了 3 条 `hotcorner`（悬停）：通知=1、显示桌面=2、切换 App=3；
- 两者在引擎里是**两条独立的触发路径**，同一个角可以各留一条 ——
  指针进角先出悬停热角，再点一下又走 corner，看起来就是"一个角出两个功能"；
- 右下角只有 `corner`、没有 `hotcorner`，而边缘手势栏只列 `hotcorner`/`edgewheel` ——
  于是"右下能触发，但列表里看不见"。

**改法**：

1. `GestureDefaults.Version` 抬到 13，新增一次性迁移：角上已有 hotcorner 就保留它；
   没有就把那条 `corner` **原地改成 hotcorner**（动作、Id、名称都不变，只是触发方式从
   "点一下"变成"悬停"）；改完把同一个角上多余的 `corner` 删掉。
2. 新增**每次启动都跑**的兜底：同一个角上的 hotcorner 只留排在最前面的一条。
   导入、手改、老数据都可能再造出重复，靠版本门只跑一次挡不住。
3. 迁移之后四角齐全，缺的角交给内置默认补上（1.2 起就有的行为）。

**效果（用户这份数据）**：左上=通知、右上=显示桌面、左下=切换 App、
右下=显示桌面（就是原来那条"点一下"的，现在改成悬停）。「显示桌面」出现在两个角，
不想要就删一条；这次升级还会把内置的四边贴边滚轮补齐（上/下边缘音量亮度、左右边缘占位），
不想要同样直接删。

**验证**：`--only=CornerSingleBinding` 10 项（新增：一 corner 一条 / 右下角转悬停且保住动作 /
corner 全部并掉 / 左上角不被同角旧条目顶掉 / 四角齐全）· `--only=Gesture` 369 ·
`--only=GestureChord` 17，全 0 失败。产物 `dist\1.7.26\InputPlus.exe`。

## v1.7.25 — 松手就该立刻执行：组合键等待窗改成「按条勾选」，默认不等

**报障**：滑完手势、手指松开之后，轨迹（和名称）还在屏幕上停一会儿，**等它消失才触发功能**。
用户要的是：松手 → 功能触发 → 轨迹同时消失。

**根因**：v1.7.22 为「手势结束再点一下左键」加的 300ms 等待窗（`ChordGraceMs`）在**猜**：
松手那一刻先看"候选里有没有同形状的组合手势"，有就等 0.3 秒。判据本身没错，
但 v1.7.24 从 WG2 补导入后多了 6 条组合手势（全屏 ↗+左键、剪切 ↑+左键…），
于是**每次画 ↗ 最大化**都被挂进等待窗 —— 现场日志：

```
13:20:26.043  组合等待：最大化 松手后等 300ms 看有没有第二颗键
13:20:26.357  组合等待：等待窗到点 → 执行 最大化
```

轨迹被 `HoldOverlay` 留着、动作延后 300ms，正是用户描述的那两件事。

**改法**：

- `MouseGesture.WaitChordAfterRelease`（默认 **false**）：只有**用户勾过**的组合手势，
  才让同形状的普通手势多等那 0.3 秒。默认不等 = 松手立刻执行、轨迹立刻收起。
- 手势编辑器新增勾选框「松手后等我再点一下这颗组合键（会多等 0.3 秒）」，
  只在配了组合键（且不是无键的热角/贴边滚轮）时出现，保存时只在有组合键时写这个标记。
- 「按住不放再点第二颗键」那条老路**不受影响**：`TryChord` 不看这个标记，
  6 条导入进来的组合手势照旧能用。
- 顺手修一处同类问题：不显示名称（手势勾了「执行时不显示手势名称」或全局关了名称）时，
  轨迹原来还要按 250ms 的"停留"再收，现在**松手立刻收**。

**验证**：`--only=GestureChord` 17 项（新增 3 条：默认不等 / 勾了才等 / 没组合键勾了也不等）
· `--only=Gesture` 368 项，全 0 失败。产物 `dist\1.7.25\InputPlus.exe`。

**要「松手后补点左键」怎么办**：到那条组合手势（例如「强制退出」）上把新勾选框打上；
代价是**同形状**的那条普通手势多等 0.3 秒。不想等就别勾 —— 按住不放再点左键仍然有效。

## v1.7.24 — 「边缘手势没了」的真凶：WG2 的边/角是位掩码，导入器把边和角读反了

**报障**：用户说"边缘手势什么的都没了，这些用户数据都没了"，并给了一份 WGestures 2 备份
`D:\Desktop\WG_64381.wg28bw`（原本这些手势就是从它导进来的）。

**先说结论（查证过程）**：

1. 把本地 10 份 `.inputplus` 备份（`Sync.BackupPassword` 加解密，PBKDF2+AEAD）和 WebDAV 上
   那一份全部解出来逐条比对：**58 条手势 / 14 条别名 / 149 个按键，和崩溃前完全一致**；
   唯一少的是 07-24-59 那次退出掉的 **1 条**——`右键 ↓→ + 左键` 那条组合手势（Aok 空名、customKey）。
2. 「边缘手势」在 Input Plus 里**从来没进来过**：WG2 的 `MoveToEdgeCorner` 用位掩码
   记边和角（1=左、2=上、4=右、8=下，两条边相加才是角：3=左上、6=右上、9=左下、12=右下），
   老导入器正好**反着读**：把 1/2/4/8 当成"四个角"、3/6/9/12 当成"整条边"。后果：
   · 「音量- / 音量+（左边缘 + 滚轮）」→ 导成 `Kind=wheel` 且**没有按键** —— 永远凑不齐触发条件；
   · 「显示桌面 / 切换 App / 通知（角上悬停）」→ 导成 `Kind=corner`（甩到角落**单击**）——
     光把指针停在角落什么都不会发生；
   · 边/角上单独悬停的一律丢（角编号算成 0）。

**改法**：

- `WGesturesImporter.ParseEdgeCorner`：按位掩码正确解析成 (角, 边)：
  3/6/9/12 → 角 1/2/3/4；1/2/4/8 → 边 4/1/2/3（Input Plus 的 Edge 1=上 2=右 3=下 4=左）。
- 映射规则：`边/角 + 滚轮` → **edgewheel**（贴边滚轮，贴角按上下半屏取一条边）；
  只有 `边/角` 没有别的动作 → **hotcorner**（悬停到角落，Button 留空）；
  角 + 笔画/侧键照旧（stroke / corner）。
- `--gesture-import` 顺手清掉"不按键 + 滚轮"这种永远触发不了的旧条目（老导入的残渣）。
- 自检新增 `WgImportEdgeCorner` 4 条；`SelfTest.Gestures` 里那条"任务管理器"的内嵌 JSON
  也从 `Value:1`（左边缘）改成 `Value:3`（左上角）—— 它原来的期望是照着错误映射写的。

**恢复操作（已执行）**：先把当前配置存成 `settings.json.before-edge-import-20261129-131254`，
再用 `InputPlus.exe --gesture-import "D:\Desktop\WG_64381.wg28bw" --keep` 补导入
（过滤掉「退出」「EDGE」两条会和现有条目撞车的 intent）：

```
手势 58 → 69
新增：热角 3（显示桌面/切换 App/通知，角编号 2/3/1）
      贴边滚轮 2（音量- / 音量+，左边缘）
      组合键 6（剪切 ↑+左键、重开标签 →↓+左键、强制退出 ↓←+左键、全屏 ↗+左键、重置缩放、文件管理器）
清掉：2 条「不按键 + 滚轮」的死条目
```

**没回来的**：亮度±（WG2 里是 `Script` 命令，翻译不了）、「开始」热角（同样是脚本/命令）。
这两条要在界面上手动建。

**验证**：`--only=Gesture` 365 项 · `--only=WgImportEdgeCorner` 8 项 · `--only=Elevation` 138 项，全 0 失败。
产物 `dist\1.7.24\InputPlus.exe`，已替换 `D:\software\myself\InputPlus.exe`。

## v1.7.23 — 「软件自己退出 + 弹出文档文件夹」的真凶：explorer 不转发参数 ＋ 自动重启撞上正在录手势

**报障**：用户刚录完一条组合手势（日志里 07:24:51 录到 `右键 ↓← + 左键`，查重 none），
过了一会儿**程序自己退出**，还**弹出了一个「文档」文件夹**。

**现场（导出日志还原，07:24:38 启动 → 07:25:01 退出）**：

```
07:24:48 键盘钩子已经 10 秒没收到任何按键，改由 Raw Input 触发热键 … 已尝试重装键盘钩子
07:24:53 键盘钩子漏掉了 6 个**物理**按键（Raw Input 收到了）—— 判定被系统摘掉，正在重装（第 1 次）
07:24:54 键盘钩子恢复，热键交还给它
07:24:59 管理员权限下钩子收不到按键 → 改用普通权限重启
07:24:59 当前是管理员权限：已通过 explorer 以普通权限重启（--noelevate）
07:24:59 [退出] 收到退出请求 … 07:25:01 干净退出
```

**根因（两个叠在一起）**：

1. **`explorer.exe` 不转发参数**。重启那行是
   `Process.Start("explorer.exe", "\"<exe>\" --noelevate")` —— explorer 只认"要打开的
   那一个对象"，多出来的 `--noelevate` 被它当成第二个路径去解析，解析不出来就打开
   默认文件夹（**文档**），目标程序根本没启动；而这边紧接着 `ExitApp()` 已经把自己退了。
   实测：`explorer.exe "notepad.exe" --x` → 只有文档窗口，notepad 不起来；
   `explorer.exe "notepad.exe"` → notepad 正常起、不弹任何窗口。
2. **重启时机撞在用户脸上**。钩子自检连续两轮没过就触发"降权重启"，不看用户是不是
   正开着对话框。这次正好在录制手势（还没点保存）之后 —— 于是"窗口突然没了"。

**改法**：

- 新增一次性标记 **`restart-medium.once`**（`ElevationHelper.RequestMediumRestartOnce`
  / `ConsumeMediumRestartOnce` / `CancelMediumRestartOnce`）：真正降权只能借普通权限的
  explorer 拉起，而它不能带参数，所以改成"落地标记 + 干净的 explorer 启动"，
  新进程启动时读到标记就跳过提权并删掉（2 分钟内有效，防手滑留下的旧标记）。
- `HookHostLauncher.TryLaunchViaExplorer(exe)`：只做"explorer 把 exe 拉起来"这一件事；
  `TryExplorer(exe, args)` 遇到参数直接返回 false（不再假装成功，也不再弹文档窗口）。
- 自愈重启（`RestartSelfForHookRecovery`）：
  · 有对话框开着就先不动（`AnyOwnedDialogOpen`：只认有 Owner 的窗口），
    并 5 秒后再看 —— 不会再把没保存的东西收掉；
  · 两条触发路径加了 in-flight 去重；
  · **拿不到新进程就绝不 ExitApp**，改成提示"可以继续用，也可以稍后重启"。
- 设置页「以普通权限重启」也走同一条（之前那条 Shell.Application 实测没能真正降权）。

**验证**：`--only=Elevation` 138 项 0 失败（新增"标记只生效一次 / 过期不算 / 可撤销"）；
`explorer.exe "<exe>"` 行为实测（notepad：起进程、0 个 explorer 窗口）。

**产物**：`dist\1.7.23\InputPlus.exe`；已替换 `D:\software\myself\InputPlus.exe`。

**还没动的（等下次）**：`HotkeyEngine` 的 Raw fallback 判据只看"钩子 10 秒没动静"，
启动后用户没敲键盘也会成立 —— 这次那条 07:24:48 的"改由 Raw Input 触发"就是这么来的，
它还顺手重装了一次钩子。要改成"Raw Input 真收到物理键、钩子没收到"才降级，
需要把 Raw 计数喂进引擎，属于下一轮的活。

## v1.7.22 — 松手后再点一下第二颗键也能录/能认（组合手势）＋ 按住拖拽能拖自家设置窗 ＋ 别名换焦点不再清缓冲

**报障三条**（用户原话）：
1.「强制关闭」= 右键 ↓←，**手势结束的时候再按一下左键**；可它和「关闭」判重 / 就算建出来也不触发；
2. 按住拖拽对 Input Plus 自己的窗口**调整不了**；
3. 别名替换**有时候**触发不了。

**根因**：

1. **松手即执行**。识别端在右键抬起那一瞬间就把「关闭」执行掉了，录制端也在同一刻收笔 ——
   用户说的"手势结束时再点左键"，那一下永远赶不上（录制端还会把它当成新手势起手）。
   v1.7.19 只覆盖了「画完先别松手、再按另一颗键」这一种手法，所以 `Chord` 还是空串，当然判重。
2. **自家窗口判据把 owner 当浮层标志**。上一版 `IsDraggableOwnWindow` 最后一句是
   `GW_OWNER != 0 → 不拖`，还拿 `WS_EX_TOOLWINDOW` 当 HUD 标志；而本程序所有二级窗口
   （手势设置窗 / 菜单管理窗 / Lua 脚本窗 / 各种 AppDialog）都是以 `Owner = Window.GetWindow(this)`
   弹出来的 —— 一条 owner 把它们**全部**否掉，`BeginDrag` 在命中判定那关直接 return。
   实测 `holddrag.log` 里只有主窗口的接管记录（11-26/27 各三条），对话框一次都没有。
3. **焦点判据太粗**。`NoteSnippetFocus()` 把 `hwndFocus` 的**任何**变化都当成"换输入框"并清空片段缓冲；
   而同一个输入框本来就会报出三种句柄：Chromium/Electron 系直接报顶层窗口、`GetGUIThreadInfo`
   失败时退回顶层窗口、输入法组字期间短暂指到 `IME` / `MSCTFIME UI`。触发词打到一半缓冲被清，
   空格到达时只剩后半截 —— 匹配不上，而且**失败不留痕**（明文现场只在展开成功后写）。
   这就是"同一条别名有时灵有时不灵"。

**改法**：

- 识别端新增 **组合键等待窗**（`GestureService.ChordGraceMs = 300`）：
  松手结算时先看候选里有没有"同形状、带组合键"的另一条（`HasChordTwin` / `AwaitChordPlanned`）；
  有就先挂 300ms 再执行普通那条，这段时间里第二颗键按下去 → 执行组合那条并吞掉这一下点击
  （`TryPendingChord`）；没等到就照常执行（`FirePendingPlain`）。**没有同形状的组合手势时一秒都不多等。**
  挂起/禁用/新手势接手都会把等待窗结算或丢掉（`DropPendingChord`），不会吞掉一次动作。
- 录制端同一条时长（`GestureRecordWindow.RequestFinish` / `AwaitChordTick`）：松手先挂 300ms，
  在画板范围内再点一颗键就记成组合键；窗口级 `PreviewMouseDown` 兜底（捕获可能已释放），
  只认画板范围内的按下，避免手快去点「用这一笔 / 重画 / 取消」时被当成组合键。
  提示文案改成"画完先别松手，或者松手后马上再点一下另一颗键，两种都行"。
- 拖拽判据改成 `DraggableOwnWindow(registered, style, exStyle)`（纯函数，自检直接喂样式位）：
  登记过（主窗口）→ 拖；`WS_EX_TRANSPARENT` / `WS_EX_NOACTIVATE`（OverlayWindowStyle 打的浮层标）→ 不拖；
  没有 `WS_CAPTION`（自绘弹层：附加菜单 / Qbar / 搜索面板 / 中键菜单）→ 不拖；**其余一律能拖** ——
  设置窗、各种对话框都在这一档。跳过分支顺手记 class/title/style/exstyle 进探针。
- 别名焦点判据改成 `ShouldResetSnippetFocus(prev, prevRoot, observed, observedRoot)`：
  只有"不同的顶层窗口"或"同一窗口下两个不同的子控件"才算换了正文；退回自己顶层窗口、
  上一次只拿到顶层窗口，都不清。输入法窗口（`IME` / `MSCTFIME UI` / `Default IME`）这次观测直接忽略
  （`IsImeWindowClass`）。新增 `FocusProbeForTest`，让自检能构造"打到一半焦点只拿到顶层窗口"这个时序。

**验证**（Debug 与单文件 Release 各跑一遍，均 0 失败）：
`--only=HoldDrag` 210 项 · `--only=SnippetStreamEngine` 41 项 · `--only=Gesture` 365 项 · `--only=GestureChord` 14 项。

**产物**：`dist\1.7.22\InputPlus.exe`（1.7.22，18.7 MB）；已替换 `D:\software\myself\InputPlus.exe`，
旧的 1.7.18 留成 `InputPlus.exe.bak-20261129-070955-1.7.18`。

**真机还要确认**：① 托盘退出再打开（当前进程还在跑旧代码）；② 录一条「↓← + 末尾左键」，
看编辑器「组合键」是不是"鼠标左键"；③ 两种手法都试一次（画完别松手按左键 / 松手后 300ms 内补一下左键）。

## v1.7.19 — 录制端终于认得「组合键」了：右键 ↓← 和 右键 ↓←+左键 不再被判成同一条手势

**报障**：已有「关闭」= 右键 ↓←；新建「强制关闭」= 右键 ↓← **末尾再点一下左键**，
保存时被拒："同样的手势已经存在"。可这两条明显不是一回事。

**根因（两个，都在录制端，不在识别/去重）**：

1. `MouseGesture.Chord` 这个字段一直都在，**去重签名也算它**
   （`GestureIdentity.Signature` = `目标|类型|起手键|Chord|笔画`）—— 但**录制端从来不记组合键**，
   录出来的 `Chord` 是空串，于是和「关闭」逐字段相同，当然判重复。
2. `HandleRecordButton` 收到第二颗键时**不看是哪颗**，直接拿它当"新手势起点"把整笔重置 ——
   用户最后那一下左键反而把这一笔变成了"左键点了一下"，录制直接跑偏。

**改法**：

- 新增 `TryRecordChord(vk)`：录制中按下**另一颗**鼠标键、且已经画过起手距离
  （与运行时 `TryChord` 同一条门槛）→ 记成组合键并**吞掉**，绝不重置这一笔；
- 组合键的抬起只吞不清 —— 清空放到 `Finish` 把 `Chord` 写进 `MouseGesture` 之后
  （第一版写成了"抬起就清"，等于白记，自检抓不到，代码复查抓到）；
- 录制完成时写一条日志：`录制完成：right ↓← 组合键=[left]`。

**验证**：`--only=GestureChord` 6 项 0 失败（Chord 不同 → 签名不同、**不算**重复；
Chord 相同才算重复；`excludeId` 不挡自己；不同第二键互不相等）。

## v1.7.18 — 微信里没在看图时不该猜媒体（落到 exe 目录）＋ 那一下卡住

**报障**：微信普通聊天窗口里点「打开文件所在位置」，打开的是一个**不知名的会话目录**；
只有真的点开图片/视频、站在那个窗口上时才该定位媒体。而且这个动作**有时候会卡住**。

**根因**：v1.7.9 的微信媒体探测只按"最近写入"挑，范围给到了 7 天 —— 于是普通聊天里
一点就命中某天收过图的会话目录。判定"有没有在看图"这件事根本没做。
卡顿则是 msg\attach 下动辄几万个 .dat，只按目录判预算兜不住，逐文件取时间能拖好几秒。

**改法**

1. WeChatMedia.FindForAnchor(anchor, pid, ...)：先判锚点窗口是不是微信**主窗口**
   （该 pid 面积最大的可见窗口）。是主窗口 = 没在看图 → 返回 null，交给上层退到 **exe 所在文件夹**。
2. 站在别的窗口上（看图/视频窗口）才继续：先问**句柄表**（同权限级别时最准，微信也提权时正好能读），
   问不到再退到"最近 **6 小时**内写过的媒体"（ViewerMaxAge，从 7 天收紧）。
3. 预算改成**每 256 个文件**核一次（只在目录之间判预算兜不住），并且整条路只在看图窗口才走 ——
   普通聊天里零文件遍历，卡顿从源头消失。

**验证**：--only=WeChatMedia **20 项 0 失败**（新增 6 小时/2 天两条边界）。
## v1.7.17 — 手势按住不松、轨迹自己消失：真凶是「多步手势切步」把覆盖层清了（日志定位到 `CloseStepLocked`）

**报障**（用户连报三次）：画出手势之后不松手，**整条轨迹自己消失**，而名称框还挂着、过一会儿才收。

**定位过程**：给覆盖层的 `ClearTrail()` 加了调用者追踪（写 `%TEMP%\inputplus-gesture.log`），
用户复现一次，日志直接点名：

```
22:32:41.644  ClearTrail caller=Begin                        ← 起笔：正常（清上一笔）
22:32:42.589  ClearTrail caller=<CloseStepLocked>b__143_0    ← 真凶
22:32:44.055  ClearTrail caller=Clear                        ← 收尾：正常
```

**根因**：`CloseStepLocked` 末尾那句 `Ui(() => _overlay?.ClearTrail())`（"这一步已经切走了，
覆盖层从这儿重新画，免得看着像一笔"）。而 `_multiExpected` 的判据是
**"这个键的候选里存在任意一条多步手势"**，不是"用户正在画多步手势" ——
所以只要候选表里有一条多步手势，**每一笔**都进多模式：用户画完一段、**手停 300ms**
（`StepPauseMs`，非常自然的停顿）→ 切步 → 整条轨迹被擦掉，名称框还挂着。
这就是"没松手，线自己没了"，也是为什么和"8 秒"毫无关系（此前两次都改错了地方）。

**改法**：切步只做**识别用的切分**（`_segStart` 往后挪、`_stepsDrawn` 记一段），
**画面一律不动**。用户的心理模型是"我还没松手，这条线就该一直在"。

**验证**：`--only=Gesture` **355 项 0 失败**；日志里不再出现 `caller=CloseStepLocked`。

## v1.7.16 — 手势日志加 `ClearTrail` 调用者追踪（定位用）

## v1.7.15 — 「现在重启」变关闭软件（互斥体没放）＋ 管理员选项挪到「开机自动启动」下面

- `ExitApp` 以前**只有 `restart:true`** 才 `SingleInstance.Release()`；提权重启走的是
  `RelaunchElevated + ExitApp(restart:false)`，于是新实例等满 6 秒判"已有实例"→ 唤醒旧实例后
  自己退出，旧实例也退完 → 两个都没了。现在退出**一进来**就无条件释放互斥体，交接预算 6s → 15s。
- 设置 → 常规 → 启动与运行：「以管理员身份启动」+ 状态行 + 两个重启按钮挪到「开机自动启动」正下方。

## v1.7.14 — 手势按住不再自己消失（8 秒改成"停手之后"算）＋ 文件对话框浮层：报错框不再挂、微信里改回"置顶无主"照样显示

**报障一（第二次报）**：手势画出来之后，**没松手**它自己消失了。用户的规则：
"没松开就不会自己消失，除非 8 秒都没画出（没有新轨迹）。"

**根因**：8 秒这个兜底从**按下**开始计时（`_activeSince`）。画 2 秒 + 按住想 6 秒，
第 8 秒准时把这一笔收掉 —— 用户看到的就是"手还按着，线自己没了"。
v1.7.11 把看门狗也统一到"按下起算"，等于把这个错误口径钉得更死。

**改法**：`StrokeExpired(now, lastActivityAt)` 改成从**最后一个轨迹点**算（`_lastMoveAt`），
`OnPoll` 与 `OnOverlayGuard` 两处同一条规则：
- 一直在画 → 每个点都刷新计时，画一分钟也不会被收；
- 停手不动满 8 秒 → 才按"抬手丢了"收掉（并补发一次点击）。
自检 11 项（7999/8000/8001ms 边界 + "一直有新的点就一直不超时" + "点停住之后才开始计 8 秒"）。

**报障二**：微信里发送文件，**文件对话框浮层**（Qbar 面板 →「文件对话框浮层」，
代码 `Core/FileDialog/` + `UI/Windows/FileDialogBarWindow`）不出现；
而**报错窗口上反而会浮出来**，可它根本没有选文件的功能。

**根因（两条，都有实测）**：

1. 判型太松：`#32770 + DirectUIHWND` 就算文件对话框。实测真 IFileDialog 的子控件是
   `DirectUIHWND + CtrlNotifySink ×4 + SHELLDLL_DefView + DUIViewWndClassName +
   NamespaceTreeControl + SysTreeView32`；而 DirectUI 画的任务对话框/错误框**只有
   DirectUIHWND**（经典 MessageBox 是 Button+Static，本来就不会误判）。
   现在要求 `(DirectUIHWND 或 SHELLDLL_DefView)` **且** 至少带一样文件对话框专属控件
   （`CtrlNotifySink` / `SHELLDLL_DefView` / `DUIViewWndClassName`），否则判 Unknown、不挂浮层。
2. 微信整个进程以管理员身份运行（实测 `Weixin.exe` elev=1 / elevType=Full）：
   浮层认领 owner（`SetWindowLongPtr(GWLP_HWNDPARENT)`）被 **UIPI 拒绝，错误码 5**，
   以前不看返回值 —— 于是浮层成了无主窗口，用户一点对话框就把它压到后面，现场看起来就是"没出现"。
   现在认领失败就退回**置顶无主浮层**（`HWND_TOPMOST` 摆位），位置照旧按对话框矩形算。
   顺带：回填被 UIPI 拦时，状态行直接说人话（"这个对话框以管理员身份运行……到「附加菜单」页
   点「以管理员身份重启」后重试"）。

**现场日志**：新增 `Core/FileDialog/DialogTrace.cs`，写
`%TEMP%\inputplus-dialog-bar.log`（明文、256KB 自清、`INPUTPLUS_DIALOG_TRACE=0` 可关）。
记的就是 Watcher → 判型 → 开关 → 取边框 → 显示 这条链的每一步 —— 下次"浮层没出来"
不用再靠复述，直接看这个文件停在哪一步。

**验证**：`--only=FileDialogBar` **117 项 0 失败**（判型新增 12 条，含"DirectUI 画的错误框不挂浮层"
和真文件对话框的实测子控件组合）；`--only=GestureHold` 11 项 0 失败。

## v1.7.13 — 「打开程序所在位置」要选中 exe ＋ 文件索引那两个按钮（重建 / 刷新）真的看得见在干活

**报障一**：附加菜单的「打开文件所在位置」打开程序目录时**没有选中任何东西**。
用户的要求是"应该显示选中了相应的文件"。

**改法**：退路从"给目录"改成"给 **exe**"（`RevealFallbackPlan.HostExe`，`Path` = exe 完整路径、
`FolderOnly = false`）。这样走的还是那条老路：`SHOpenFolderAndSelectItems(exe)` /
`explorer /select,"<exe>"` —— 打开父目录**并把 exe 选中**。
给目录的写法 v1.7.10 已经证明是错的（那个 API 对目录 pidl 的语义是"在父目录里选中它"，
会打开上级）。「只打开文件夹」这个设置仍然只管**文件**，不影响退路。

**报障二**：文件搜索页那两个按钮像没实现 ——
「重建索引」点下去几百毫秒就弹「文件索引已就绪：N 个文件」，实际重建刚开始；
「刷新状态」点下去屏幕上什么都不动。

**根因**：
1. `OnRebuildIndex` 拿 `QbarIndex.Ready` 当"重建完成"的判据。可 `_ready` 只是
   "索引里有文档"这个**缓存事实**，重建期间任何一次打开/统计都能把它重新置 1 ——
   于是"刚点下去"就被读成"已经就绪"，而真正的全量扫描还在后面跑。
2. `RequestRebuild` 只删 `state.json` 来逼 Worker 重建。删不掉（被占用 / 杀软）时
   Worker 会把老索引当"可沿用"重新打开，几百毫秒后置就绪 —— **什么都没重建**。
3. 「刷新状态」只是把一样的文字重画一遍，没有任何回执。

**改法**

1. `RequestRebuild()` 现在返回这一轮的 **generation**，并另立一次性 `_forceRebuild`：
   Worker 看到它就**绝不**走"沿用旧索引"那条路（state.json 删不掉也能真重建）。
2. 全量建索引跑完时写 `_doneGeneration`；`IsRebuildDone(generation)` 按它对账 ——
   "是不是这一轮建完了"从此不看 `Ready`。
3. 「重建索引」按钮：等 `IsRebuildDone`（上限 10 分钟，`RebuildWaitMs`），期间每 900ms
   把状态行刷成"已扫 N 个文件 / M 个目录…"，按钮自身变成「正在重建…」；结束按
   done / 失败 / 还在建 三种情形各说一句人话。
4. 「刷新状态」按钮：顺手 `Notify(IndexSummaryLine())` —— 当前是"可用 · N 个文件 · 建索引于 …"
   还是"正在建立索引：已扫 N 个文件 / M 个目录"，点一下就有回执。
5. 状态行的 900ms 刷新不再"一 Ready 就停"，改成 `Ready && !Building && !Starting` ——
   重建期间状态行跟着动，用户能看见进度。
6. `RebuildStillRunning(generation, now, requestedAt)`（纯函数）负责"还要不要等"：
   建完了 / 建失败了 / 请求没生效（过了 3 秒宽限既不在建也不在准备）三种都算停。

**验证**：`--only=QbarIndexButtons` 12 项 0 失败（generation 0/负值不算完成、
3 秒宽限 2999/3001ms 边界、10 分钟上限）；`--only=RevealFallback` 24 项 0 失败
（含新增"exe 路径 → 打开父目录并选中它"）；
真机 `--reveal-file D:\software\myself\InputPlus.exe` → `选中: 是`、
`通道=SHOpenFolderAndSelectItems`、窗口落在 `D:\software\myself`。

## v1.7.12 — 手势没认出来要「提示未识别」：轨迹和文字一起变灰再消失（把 v1.2.4 删掉的那段捡回来）

**报障**：画了一笔但没匹配到任何手势时，屏幕上是**凭空消失** —— 用户分不清"没认出来"和
"根本没触发"。要求：提示「未识别」，鼠标轨迹和文字一起变灰，然后再消失。

**为什么没有了**：v1.2.4 那次"手势轨迹完全照抄 WGestures 2"把这段删掉了 ——
WG2 的收笔只有两句（`A/T.cs:115-119`：轨迹整条清空、红点收掉），屏幕上什么都不留。
当时的注释就写着"没有「未识别」字样，也没有'灰线多留一会儿' —— 那两样是我们自己加的"，
v1.7.8 又照着 WG2 复核了一遍，等于把这个删除钉死了。

**改法（捡旧代码，不重写）**：`git show 04b6470^` 里的那一对原样捡回来 ——

1. `GestureOverlayWindow.ShowUnrecognized(px, py)`：`ApplyPathColor(NormalColor())`
   + `ShowLabel(Loc.T("未识别"), px, py, keepTrail: true)`。
   颜色走配置里的「未识别」色（默认 `#00000030`），名字走「未识别」标签色，都是灰的；
2. `GestureService.ShowUnrecognized(px, py)`：`EnsureOverlay → ShowPassive → ShowUnrecognized
   → HideOverlay(UnrecognizedHoldMs)`，轨迹和文字用**同一个定时器**一起收；
3. `Finish` 的未命中分支恢复成 `if (extent >= MinMove) ShowUnrecognized(...) else HideOverlay(0)`
   —— 单击（没到最小识别距离）仍然不给反馈，只有"真的画了一笔"才提示。
4. `MarkUnrecognized()`（v1.7.7 加的"先灰一下再收"）保留：它管的是**中止/换层**那条路；
   这次恢复的是"松手结算时没命中"这条路。

**停留时长**：旧实现是 120ms（当时用户要求"只保留灰色一瞬间"），但实际"闪一下就没了"。
这一版给 500ms（`UnrecognizedFlashMs`）—— 看得清三个字，又不占屏幕。

**验证**：`--only=Gestures` **268 项 0 失败**，其中四条是新加的、直接建一个真覆盖层：
名称框里是「未识别」、轨迹主线的 `R=G=B`（灰）、`alpha < 0x60`（够淡）。
另外把 v1.7.8 那两条"覆盖层不许有「未识别」入口"的反向断言**翻了过来** ——
它们当初是用来钉死删除的，现在要钉死"必须还在"。

## v1.7.11 — 「打开程序所在文件夹」真的能打开了（SW_HIDE）＋ 没松手之前手势不许自己消失

**报障一**：v1.7.10 之后「打开文件所在位置」**彻底没反应了**，文件夹一个都不弹。
（用户原话："现在干脆那个文件夹都打不开了，功能直接没了"。）

**根因**：`HookHostLauncher.TryShellExecuteRaw` 里 Shell.Application 的 `nShow` 参数是 **0（SW_HIDE）**。
explorer 把请求转给**已在运行**的 shell 时这个参数被忽略，所以旧路径从没暴露过；
v1.7.10 把"只开目录"从 in-proc 换到这条通道后，需要**新开**窗口 —— 于是窗口带着 SW_HIDE 起来：
进程在、窗口在、就是不可见。日志里全是 `结果=OK`，用户屏幕上什么都没有。
实测：连点五次之后桌面上多了五个标题正确、`IsWindowVisible=false` 的资源管理器窗口。

**改法**：`nShow` 给 `1`（SW_SHOWNORMAL）。顺带用同一套办法把 9 个隐藏窗口清掉了。

**报障二**：鼠标手势画出来之后，**手指还按着**，轨迹和名字就自己消失了。
用户的规则："没松手之前这个手不该自己消失，除非长按超过 8 秒。"

**根因**：`TryImmediate`（「识别手势立即执行」，用户配了 8 条）在执行动作后立刻
`SettleOverlay()` —— 100~350ms 的淡出。动作是当场做完了，但**画面收得比手还早**。

**改法**

1. 立即执行之后不再收画面：记下"这一笔已执行、等松手"（`_immediateHoldVk`），
   轨迹和「已识别」名字一直留着；**抬起被吞的那一下**才走 WG2 的「执行后淡出」
   （`CompleteImmediateHold` → `SettleOverlay`）。
2. 按住期间 `HideOverlay(排期)` 一律不受理，覆盖层看门狗也不许收
   （立刻收仍放行 —— 那是"这一屏不要了"，顺手作废等松手的状态）。
3. 8 秒的口径统一：`StrokeExpired(now, activeSince)` 只从**按下**算。
   以前 `OnPoll` 按"按下起算"、`OnOverlayGuard` 按"多久没动"算，慢画一笔时谁先到点谁收，
   行为没法解释。现在两处同一条规则，且"按住不动 3 秒"不再判成抬手丢了。

**验证**

- `--only=GestureHold` 7 项 0 失败（8 秒边界：7999 / 8000 / 8001ms，以及"按住不动 3 秒"）；
- `--only=RevealFallback` 24 项 0 失败（v1.7.10 的通道规则不变）；
- 真机：`--reveal-file D:\software\deepseekharness` 后窗口从 `[hidden]` 变成 `[visible]` 并置前。

## v1.7.10 — 修「打开程序所在文件夹」打开的是**上一级**（SHOpenFolderAndSelectItems 对目录的语义）

**报障**（v1.7.9 上线十分钟后）：在 DeepSeekRuntime / Kelivo 里点「打开文件所在位置」，
资源管理器跳到 `D:\software` 并把 `deepseekharness` / `Kelivo` 选中 —— 不是"进到那个目录里"。
用户原话："逻辑有一些问题是打开 exe 文件所在的目录"。

**根因**：`WindowService.RevealInForeground` 里"不选中"的场合（v1.7.9 新增的"程序目录"退路，
以及老设置「只打开文件夹」）走的是 in-proc `SHOpenFolderAndSelectItems`。
这个 API 的语义是"**在父目录里**把这一项选中"，给它一个**目录**的 pidl，
它当然打开上一级 —— 实测 `D:\software\Kelivo` → `D:\software`。
（老设置「只打开文件夹」其实一直是这个毛病，只是没人盯着看过。）

**改法**

1. `RevealStrategy.ShouldTry(channel, select)`（纯函数）：`InProcSelect` 只在
   `select == true` 时可用；目录这条路一律走 `explorer.exe "<目录>"` 那两条
   （提权时仍然"借 shell 之手"，不继承管理员令牌）。
2. `RevealStrategy` 的规则直接进自检（4 条），不用真开资源管理器就能钉死。
3. 顺手补一条：`ForegroundFileProbe.FolderForHostExe` 对 **%SystemRoot% 下的系统组件**
   （`searchhost.exe`、`ApplicationFrameHost.exe`…）**不给退路** —— 这些锚点也会命中
   "前台是个程序"，但打开 `C:\Windows\System32` 毫无意义。

**验证**

- `--only=RevealFallback` **24 项 0 失败**（新增：通道选择 4 条、目录输入 2 条、系统组件 3 条）；
- 真机复现 → 修复：`--reveal-file D:\software\Kelivo`
  修前 `通道=SHOpenFolderAndSelectItems`、前台窗口 `D:\software`；
  修后 `通道=Shell.Application`、前台窗口 **`D:\software\Kelivo`**。

## v1.7.9 — 附加菜单：没有文件时退到「程序所在文件夹」＋微信图片/视频能定位＋微信里按唤出键只弹开始菜单的根因

**报障一**：附加菜单里「打开文件所在位置」在"前台程序手里没有用户文件"的场合（Electron、
浏览器、微信）什么也打不开，菜单那一条还常常是灰的。用户要的是：
**认出文件就定位文件；认不出文件，就打开这个程序自己的 exe 所在文件夹。**

**报障二**：微信里点开一张图片 / 播放一个视频，想直接打开它所在的位置 —— 之前一律"NoCandidate"。

**报障三**：把附加菜单绑到 Win 键（`caps_lwin`），在微信窗口里按只弹出开始菜单，菜单不出现。

**改法**

1. `Core/Windows/WeChatMedia.cs`（新）：微信 4.x 的"文件保存位置"写在
   `%APPDATA%\Tencent\xwechat\config\*.ini`（整个文件就一行路径），据此定位
   `xwechat_files\<账号>\msg\{attach,video,file}`，取**最近写入**的那一个媒体文件；
   缩略图（`_t` / `_thumb`）压 30 分钟、`_h` 原图压 1 分钟；超过 7 天的文件不认；
   预算 400ms / 2400 个目录，用目录自身的写入时间剪枝。3.x 的
   `WeChat Files\FileStorage\*` 同表覆盖。
2. `ForegroundFileProbe.ScanProcess`：微信家族**先走这条**，再做句柄扫描 ——
   微信 4.x 以管理员身份运行，普通权限 `OpenProcess` 连它的进程都打不开（错误 5），
   扫句柄注定空手，还会白花掉整份 800ms 预算。
3. `Core/Windows/RevealFallback.cs`（新，纯函数）：`RevealFallbackPlan.Decide` 定死顺序
   —— ① 认出文件 → 定位文件；② 桌面/资源管理器 → 什么都不做；③ 认不出 + 前台是个真程序
   → 打开该程序 exe 所在文件夹（`ForegroundFileProbe.HostFolderOf`；主进程被保护时按
   同名子进程取路径，因为 `Process.MainModule` 要 `QUERY_INFORMATION`，微信一律拒）。
4. 菜单：`revealForegroundFile` 重新变成"认出程序就点亮"，第二行写会打开什么
   （文件名 / `weixin.exe 所在文件夹`），桌面/资源管理器仍然写"前台没有打开文件"。

**报障三的根因（实测，不是猜）**：`Weixin.exe` 的令牌是 `elev=1 / elevType=Full(2)` ——
**以管理员身份运行**。低级键盘钩子看得见的是"同级或更低完整性级别"的输入，普通权限的钩子
根本收不到微信窗口上的按键，那一下被系统当成单独的 Win 键，于是开始菜单开了。
所以这一条**只能靠提权**解决：

5. 「附加菜单」页加权限说明块 + 一键「以管理员身份重启」（复用 `Global.RunAsAdmin` /
   `ElevationHelper.RelaunchElevated` / `StartupManager.Sync`，和「常规」页同一个开关）。
   管理员模式下若钩子反而收不到键，`AppHost.RestartSelfForHookRecovery` 会带 `--noelevate`
   自动降回普通权限重启，不会把键盘搞死。
6. 前台是"管不到"的程序（提权 / 受保护）时提示一次：
   `ElevationState.ForegroundLooksUnmanageable` —— 连令牌都读不出来也算（微信主进程正是
   这种：`OpenProcess` 过、`OpenProcessToken` 回错误 5，光看 `IsWindowElevated` 会判"没提升"）。

**验证**

- `--only=WeChatMedia` 17 项 0 失败（假数据树：正片 / 缩略图 / 头像 / 一周前 / 空账号）；
- `--only=RevealFallback` 14 项 0 失败（四条优先级 + `result.Pid` 优先 + 目录不上溯）；
- `--only=MiddleMenu` 89 项 0 失败；`--only=AttachMenuLayout` 14 项 0 失败；
- 真机（普通权限）：`--foreground-file 22100`（微信主进程）32ms 命中
  `…\xwechat_files\wxid_…\msg\attach\<会话>\2026-11\Img\<hash>.dat`；
- 全量 `--selftest`：`--only=AuditFindings` 那 7 项在**改动前**同样是 7 失败（已 stash 对照），
  与本版无关（环境里前台是提升窗口，注入进不去）。

**仍未解决（如实写）**：普通权限下在微信里按唤出键**仍然收不到**（Windows 的完整性边界，
任何用户态程序都绕不过）。要么开管理员模式（本版给了一键入口），要么把微信改成普通权限运行。

## v1.7.8 — 手势识别彻底照抄 WG2：删掉闭环变体 / 等更长 / 收笔切尾

**背景**：v1.7.6 / v1.7.7 之后还剩四类 InputPlus 独有的容错，WG2 源码里没有：

1. `ClosedVariants`：闭环手势换起点 / 反着绕，生成 8 起点 × 2 绕向共 16 条变体重比；
2. `AwaitsLonger` + `PrefixPath`：实时匹配时"还有更长的候选像前一段就先别执行"；
3. `TrimTail` + `MatchRelease`：松手结算时切掉收笔尾巴（16px 起、最多 25% 弧长）再比；
4. `Template` 里的 `IsLoop` / `LoopHead` 字段。

**改法**：四处全删（连只为它们服务的 `SplitLoop` / `PolyLength` / `PathOf` / `Shift` 一起），
`GestureService` 与 `GestureProbe` 的松手结算直接走 `Match`。自检里两条闭环断言
改成"不再命中"的反向断言。

**代价（如实写）**：`MatchRelease` 那段注释里留着实测数据——1800 组真实手感样本上，
整条比是 56.0% 判对 / 34.2% 未识别，切尾后是 85.4% 判对 / 8.3% 未识别。
现在按 WG2 的输入（整条、不切尾）判定，**未识别率会回到 30% 量级**。
这是"完全一致"的代价，不是回归；要回退就 revert 这一个提交。

**验证**：`--only=Gesture` 344 项 0 失败。
## v1.7.7 — 未识别的手势先"灰一下"再消失（对齐 WG2 的收尾顺序）

**报障**：一笔没认出来的手势，轨迹是"凭空消失"的；WG2 会先变成未识别色再收。

**证据**：WG2 `A/T.cs:506` 在识别结果出来时先做
`A_f3.A(gestureIntent != null ? c() : C())` —— 轨迹窗口按结果换色；
紧接着 `:511` 把 `ExOpacity` 归零。以前 InputPlus 的未命中分支是
`ClearTrail()` 紧跟 `HideOverlay(0)`，同一拍里清空+隐藏，屏幕上连"灰的那一帧"都没有。

**改法**

1. `GestureOverlayWindow.MarkUnrecognized()`：把轨迹换成 `NormalColor()`（新入口，与
   `MarkRecognized()` 对称）。
2. `GestureService` 的未命中分支：改成"先换色 → 投到 `DispatcherPriority.Render` 让这一帧
   合成出去 → 再 `HideOverlay(0)`"。WG2 是同一拍赋值、靠渲染时序看到那一帧；这里显式让一帧，
   保证"灰一下"稳定可见。

**顺带更正上一轮的三个误报**（当时拿反编译代码里的字段初值当出厂值，错了）：
按随包 `full/Resources/prefs.json`，`PathLineWidth = 1.5`、`GestureNamePos = 0.25`、
`StartDragTimeout = 500`、`FadeOutExecuted = true`、`ShowPath/ShowGestureName = true`、
四色 `#00000030` / `#FF5900FF` —— **这些 InputPlus 现在全部一致，不需要改**。
`StrokeMinMove = 30`、`LabelBorderWidth = 1` 也一致。

**验证**：`--only=Gesture` **344 项 0 失败**。

**仍未对齐（需要单独一轮，会改变识别行为）**：① WG2 的候选排序按 `target.Level()`
（应用手势优先于全局），InputPlus 是纯距离 + 歧义拒判；② InputPlus 多出的容错分支
`ClosedVariants` / `PrefixPath` / `AwaitsLonger` / `TrimTail` 在 WG2 里没有。

## v1.7.6 — 手势识别去掉「笔画平滑」与识别前重采样（对齐 WGestures 2）

**依据**（逐行核对 WG2 源码）：它的识别链路是
`A/U.cs` 20 设备像素采样 → `A/P.cs` 的 18° 合并 → `A/g.cs:300` 的 DP/Fréchet 距离
（命中门限 0.05 **硬编码**，`A/m.cs:312` 的 setter 无人调用）。**中间没有滑动平均，也没有等距重采样。**

InputPlus 在这条链上多做了两件事：等距 `Resample` + 滑动平均（半径 `count/120`），
外加一个「笔画平滑」开关（`StrokeSmoother`）。三者都会让"手画的那一笔"和"模板"
在进识别器之前就被改写 —— 于是阈值没法对着 WG2 校准。

**改动**

1. `GestureEngine.StrokeOf`：删 `SampleCount` / `Resample` / `Smooth`，直接
   `Normalize` → RDP（RDP 容差仍跟整笔尺度走，与 WG2 `A/g.cs:14` 同义）。
2. 删 `GestureOptions.SmoothStrokes`、`StrokeSmoother.cs`、选项页那一行开关、
   `GestureOverlayWindow` 的 `Build(smooth:)` 参数、`GestureOverlayDiag` 里的夹具、
   `GestureService` 里的平滑调用、`SelfTest.Smoothing.cs`（连同注册）。
3. `GestureTrail.Build()` 恒定按 WG2：**≤128 点才切角**（Chaikin t=0.5），超过原样折线。

**验证**：`--only=Gesture` **344 项 0 失败**（WG 引擎、模板、闭环、前缀、笔尖全在）。

> 另：WG2 的 0.01（`A/m.cs:129`）不是命中门限，是"两条候选太像时"的并列容差；
> InputPlus 的 `WgTieMargin` 与它对得上，无需改。

## v1.7.5 — 平滑滚动的「加速」开关：关着就只平滑，并把两个加速参数置灰

**需求**："加速要有一个按钮，要是按钮没打开，那就只是平滑，打开之后滚动才会加速。"

判定逻辑本来就是这么写的（`SmoothScrollService` 里只有 `o.Acceleration` 为真才乘加速倍数），
但界面上「加速触发间隔」「最多加速到几倍」一直画成**可用**状态 —— 用户看到"最多加速到 7 倍"，
会以为加速已经在跑，进而觉得这东西根本没有开关。

**改法**：`ScrollView` 按「连续快滚时加速」开关的状态，把这两个参数行整体置灰并禁用
（`IsEnabled=false` + 45% 透明度）；勾上开关立刻恢复。渲染图确认：关着时两行明显变灰，
打开后恢复原样。

**验证**：`--render` 出图对照（`scroll.png`：关着时两行灰、数值框不可编辑）；
`--only=SmoothScroll` 105 项 0 失败。

## v1.7.4 — 平滑滚动：禁了 WPS，表格/演示里也不再平滑

**报障**：在「平滑滚动 → 程序例外」里把 WPS 设为禁用，在 WPS 里滚轮仍然是缓动的。

**原因**：WPS 是**多进程套件** —— 文字 `wps.exe`、表格 `et.exe`、演示 `wpp.exe`、PDF `wpspdf.exe`
都装在同一份 `…\office6\` 下，但彼此既不同名也不是前缀。程序例外的匹配（`SameApp`）只认
"完全相同 / 同名去扩展名"，于是用户在设置页挑的通常是当时那个窗口的 `wps.exe`，
之后在表格里滚动，规则整条不匹配 → 照旧平滑。

**改法**：`SmoothScrollService.FindRule` 换成 `SameAppOrFamily`：

- 原有的精确匹配 / 同名去扩展名匹配不变；
- 同族前缀（wps / wpspdf / wpscloudsvr）算一家；
- WPS 套件（wps / et / wpp / wpspdf / wpscloudsvr / wpsoffice）**且**在同一个 `…\office6\`
  安装目录下，算同一个程序 —— 别处同名的 `et.exe`、另一份 WPS 安装都不受牵连；
- 命中例外时日志里带上规则本身（`程序例外禁用：…（规则 …\wps.exe）`），下次排查不用猜。

**验证**：`--only=SmoothScroll` **105 项 0 失败**，其中新增 5 条：禁 `wps.exe` 能命中
同套装的 `et.exe` / `wpp.exe`、`wpspdf.exe`，而 `D:\tools\et.exe` 与另一份 WPS 安装不命中。

## v1.7.2 — 托盘退出不一定退干净：加退出看门狗与全链路兜底

**报障**：在托盘里点了"退出"，图标没了，任务管理器里 `InputPlus.exe` 还在。

**现场**（pid 37644，7:48 启动，一直挂到被发现）：

- 没有任何顶层窗口，托盘图标也已移除 —— 所以用户看到的是"退出了"；
- 5 秒采样 CPU 增量为 **0**（累计 39 分钟），**1 个线程**停在 `Wait/Executive`；
- 数据目录里每启动一次就多一个 `crash-context-*.log` —— 说明每次退出都没走到
  `OnExit` 末尾的"干净退出"标记。

**原因：退出链路上没有任何兜底**

1. 托盘菜单回调跑在 WinForms 的消息线程上，`TrayIcon.ExitApp()` 里没有 try ——
   第一句 `_icon.Visible = false` 先把图标摘了，后面的异常被消息循环吞掉；
2. `AppHost.ExitApp()` 里 `SaveSettings()` / `UsageStats.Flush()` 是裸调的（其它收尾都有 try），
   它们一抛，`Application.Current.Shutdown()` 就永远等不到；
3. `Application.Current.Shutdown()` 从非界面线程调用会抛 `InvalidOperationException`；
4. `OnExit` 末尾的 `SingleInstance.Release()` 也是裸调，抛了就打断最后一段收尾；
5. 就算上面都走过了，CLR 收尾阶段还挂着 UIA/COM、Rust 索引 dll、WinForms NotifyIcon
   三套 native 组件 —— 任何一处等待都能让进程永远退不完（现场就是 1 线程等内核对象）。

**改法（三层，缺一层都不够）**

1. **退出看门狗**：`ExitApp` 武装一个后台线程，12 秒后进程还在就 `Environment.Exit(0)`。
   正常情况下 `OnExit` 几百毫秒就完了，看门狗根本不会醒；它只在收尾卡死时动手。
   时长取 12 秒是因为 `OnExit` 里的退出同步本身有 8 秒硬上限，看门狗必须比它长。
2. **全链路兜底**：`TrayIcon.ExitApp` 整段 try/catch，异常时强退；`ExitApp` 内部每个收尾步骤
   逐个 try；`Application.Current` 为空 / 不在界面线程时分别处理（后者用
   `Dispatcher.BeginInvoke` 投递 `Shutdown`）。
3. **阶段日志**：`ExitApp` 与 `OnExit` 各段打一行 `[退出] …`。下次真卡住，日志最后一行就是
   卡住的那一段 —— 不用再靠"无窗口 + 0 CPU"去猜。

**验证**：`dotnet build` 0 错误 0 新增警告；全量 `--selftest` 7511 项 0 失败；
托盘退出走新链路（`[退出]` 阶段日志 + 看门狗）。

## v1.7.1 — 自检不再碰用户剪贴板（剪贴板后端可注入 + 护栏）

**用户的报障**：剪贴板里老是冒出 `selftest-copy-slot` 这一条，不知道哪来的、是不是 bug。

查下来是自检自己写的。`dist/deploy.ps1` 每次部署都跑一次 `--selftest`，而剪贴板那几条
用例是直接拿**真实系统剪贴板**当试验台的：

- `TestSelfTestDoesNotLeakSentinel` / `TestLeaseSurvivesManagerRewrite` 先
  `Clipboard.SetText("用户原内容-回归")` —— 拿道具串顶掉用户正在复制的内容，跑完不还。
  它断言的是"哨兵没留下"，留下的却是另一个道具串，所以自检一直是绿的；
- `TestClipboardBackup` 往系统剪贴板写哨兵、位图、文件列表；
- 这些写入又被常驻实例的剪贴板监听（`AppHost.OnClipboardChanged`）和 Win+V 历史各记一条
  —— 还原只还原"当前内容"，还原不了历史条目，于是用户看到的是"总是出现"。

实测现场：把剪贴板设成 `USER-REAL-TEXT-…` → 跑 `--selftest --only=Lease` →
剪贴板变成 `用户原内容-改写道具`，而自检 5 项全 PASS。

**改法：把剪贴板后端抽出来，自检整体跑内存实现**

1. 新增 `Core/Text/ClipboardAccess.cs`：`IClipboardBackend` + 两个实现。
   `SystemClipboardBackend` 转发 WPF `Clipboard` 与 user32 的序号/占用查询；
   `MemoryClipboardBackend` 是进程内的 `DataObject` + 自增序号（写进去能原样读出来、
   每次写序号 +1、Clear 之后为空 —— 用例要验的就是这几条）。
2. 全仓 20 个文件、60 余处直连 `Clipboard.*` 的调用改走 `ClipboardAccess.*`
   （取词、替换选区、输入文本、宏、Lua 脚本、Qbar、设置页复制按钮、剪贴板历史……）。
   产品运行时门面只是转发，行为不变。
3. `SelfTest.Run()` 一开始就 `ClipboardAccess.UseMemory()`；只有显式
   `--selftest --real-clipboard` 才用真剪贴板（要验 Win32 语义时才用）。
4. 三条租约用例套上 `WithUserClipboard(...)` 外框：进入时用 `ClipboardBackup` 存真内容，
   退出还原。真机模式下也不会把用户剪贴板留在道具串上。
5. 新增护栏断言「自检没有改动真实系统剪贴板」：跑前跑后快照真实剪贴板的文字与格式名集合，
   变了就红。以后谁再直连 `Clipboard.SetText` 写用例，部署门会当场拦下。
6. 自检报告首行写明本轮用的哪个后端。

**验证**

| 跑法 | 结果 | 真实剪贴板 |
|---|---|---|
| `--only=Lease` | 6 项全过（含新护栏） | `USER-REAL-TEXT-…` 原样不动 |
| `--only=Clipboard` | 23 项全过 | 不动 |
| `--only=Text` | 191 项全过 | 不动 |
| `--only=Lease --real-clipboard` | 5 项全过 | 被用例改名后又还回 `USER-REAL-…` |
| 全量 `--selftest` | **7514 项 0 失败** | 跑前跑后一字未变 |

## v1.7.0 — 附加菜单多级下钻 + 正文索引不再读云占位文件

这一版把 2026-11-26 的两件事合成一个版本发出去（1.6.7 / 1.6.8 只在开发机上验过，没有线上版本）：
附加菜单里的文件夹可以一层一层往下钻、点任意一层都能在资源管理器里打开；
正文索引不再读取云占位文件，顺手把「InputPlus 从 OneDrive 下文件」这个报障从根上关掉。

**一、附加菜单：文件夹可以一层一层往下钻，点任意一层都能开资源管理器**

用户这次要的是两件事：**悬停文件夹要能一直往里走**（以前最多两层），
以及**点文件夹要在资源管理器里打开它**（以前点带子项的文件夹只会展开、什么都不开）。

**界面：两列写死的版式换成任意层级的横向链**
1. `GestureMenuWindow.xaml` 里那张"一级卡片 + 二级卡片"的 Grid 拆掉，
   改成一个 `ScrollViewer` 包着新的 `CascadePanel`：每展开一级就多一张同样样式的卡片
   （`Menu.Card` 样式，160 DIP 宽、圆角、投影都沿用）。
2. `CascadePanel` 是自定义 Panel：位置由窗口算好（`SetRect`），
   Measure 返回所有卡片的包围盒 —— 于是窗口的 `SizeToContent` 仍然是"内容多大窗口多大"。
   每张卡片左沿贴上一级右沿（0 间隙），上沿对齐"打开它的那一行"。
3. 横向放不下时不再把卡片挤出屏幕：窗口宽度按显示器工作区封顶，
   外层 `ScrollViewer` 出现一条 4 DIP 的横向滚动条，新展开的那一级自动滚进视野。
   `ScrollBar` 的模板补了 Orientation 触发器（原来只画过竖直的，横向那条 Track 方向是错的）。
4. 纵向：卡片会超出工作区底部时**向上翻**、超出顶部时压回来；每层自己的列表
   `MaxHeight = 工作区高度 - 44`，超高就在层内滚动。
5. 每级淡入 + 从 -6 DIP 滑到 0（150ms）；`SystemParameters.ClientAreaAnimation`
   （≈ `prefers-reduced-motion`）为 false 时完全不播。

**交互：150ms 展开 / 250ms 收起，斜着移过去不误关**
6. 悬停判定不再是 MouseEnter/Leave 记账，而是 40ms 轮询光标位置 + 命中的行
   （`GestureMenuWindow.Cascade.cs` 的 `EvaluateHover`）。原因写在注释里：
   每多一级窗口可能整体往左让，布局刚变完那一拍 Enter/Leave 的顺序不可靠 ——
   这正是"斜着移过去就把子菜单关了"和"鼠标回来了还关着"的根源。
7. 指针在整条链（父面板 + 全部子面板）里任何一张卡片上 → 取消收起计时；
   指到一行不展开的条目 → 250ms 后只收它下面那几级（祖先链保持展开）；
   指针离开整条链 → 250ms 后收全部子级，一级菜单留着。
8. 纯键盘操作时（→ / Tab / 回车展开）进入"键盘模式"，悬停判定整体让位，
   否则鼠标停在别处会把刚展开的面板收掉；鼠标一动就退回悬停规则。
9. 行尾那颗 ▸ 现在是**独立按钮**：触屏没有 hover，点它只展开；
   点行本身则是跳转。两个动作在 `PreviewMouseLeftButtonUp` 里按命中源分流，
   不会互相吞。

**点击：任意层级的文件夹 → `explorer.exe "路径"`**
10. 新增 `Core/Actions/FolderOpen.cs`：默认在**已有的资源管理器窗口**里打开
    （`explorer.exe "路径"`）；`NewWindow = true` 时改成 `explorer.exe /n,"路径"`。
11. 路径归一化：`%VAR%` / `~` / 正斜杠 / 结尾反斜杠（盘符根 `C:\` 保留）/ 去引号 /
    剥 `\\?\` 与 `\\?\UNC\`；相对路径先 `GetFullPath` 变绝对。
12. 引号只有一条规则：盘符根**裸写**（`"C:\"` 的结尾反斜杠会把收尾引号转义掉，
    命令行解析成 `C:"`），其余整体一对双引号 —— 空格 / 中文 / `&` / 逗号都不用二次转义。
13. 超过 240 字符时用 `\\?\` 形式判断存在性与交给 explorer（否则 explorer 静默什么都不做）。
14. 调起是**异步**的（网络路径的 `Directory.Exists` 会阻塞几秒）：期间那一行置灰防重复点击，
    失败就在行上写出原因（子级没有第二行，直接把标题换成原因并标红），菜单不关、可以再点。
15. 跳转**优先于展开**：点带子项的文件夹永远走跳转，不会因为悬停已经展开而变成"再展开一次"。
16. 菜单自己完成跳转时置 `FolderOpenRequested`，`GestureService` 不再把它当 `openFile`
    动作执行一遍 —— 否则一次点击会开两个窗口。

**数据：懒加载、缓存、错误与循环**
17. 新增 `Core/Gestures/FolderTree.cs`：只列**直接子文件夹**，隐藏/系统项与
    重解析点（junction / 符号链接）一律跳过（防无限下钻的第一道闸）。
18. 三条状态：成功 / 失败（无权限、目录已不存在、网络位置不可达、其它）—— 失败行标红并可点重试；
    每个条目还带三态的"有没有子文件夹"：**`null`（探不出来）照样给箭头**，让用户点开看真实错误，
    而不是把没权限的目录假装成叶子。
19. 会话内缓存（进程级 `ConcurrentDictionary`，重试传 `fresh: true` 绕过）；
    同一个目录不会因为反复悬停而反复枚举。
20. "有没有子文件夹"的探测有 1.5 秒总预算：网络断了的时候不至于为了一个目录卡到 TCP 超时；
    超预算的条目按"未知"处理。
21. 防循环的第二道闸在窗口里：展开前检查**祖先链**上是否已经有同一个目录
    （`ChainContainsPath`，按 `RevealPath.CompareKey` 归一化），命中就不开并给出提示。
22. UI 线程一次 IO 都不做：一级菜单的固定项是不是文件夹、目录枚举、错误重试全部在后台线程，
    回来再 `Dispatcher.BeginInvoke` 原地灌进 `ObservableCollection`。

**无障碍 / 键盘**
23. 每行带层级信息：`AccessibleLabel` = "名字，第 N 级"，`AccessibleStatus` = 可展开 / 已展开 /
    正在读取 / 读取失败，`AccessibleHint` = 路径。WPF 里没有 role/aria-*，
    对应的是 UI Automation：列表 = ControlType.List、行 = ListItem、
    `AutomationProperties.Name/HelpText/ItemStatus` ≈ aria-label / aria-description / aria-expanded。
24. `→` 展开、`←` 收起一层、`Enter` 打开、`Tab`/`Shift+Tab` 在层间移动、
    `Esc` **一次收起整条链**（链收完了再按一次才关菜单）。
25. 焦点进入子面板时祖先链不收（收起只由悬停计时 / Esc / 失去激活触发）。

**自检与出图**
26. 新增 `SelfTest.MiddleMenu.TestFolderCascade`（45 项）：只列目录、排序、缓存、三态、
    一级→二级→三级→四级、叶子无箭头且不展开、卡片拼接与纵向对齐、窗口不溢出屏幕、
    祖先链判重、点深层文件夹走 `FolderOpen` 且菜单关闭、读取失败先 loading 后错误行并可重试、
    调起失败在行上写明原因。
27. 新增 `TestFolderOpenPaths`（19 项）：`%TEMP%` / `~` / 正斜杠 / 盘符根 / `\\?\` / UNC 的归一化，
    以及命令行拼写（盘符根不加引号、空格与中文与 `&` 整体加引号、UNC 加引号、不存在时明确失败）。
28. `TestThinScrollBars` 的夹具改成"80 个子目录"：子级现在只列文件夹，而且 MaxHeight 是工作区高度，
    十几行根本滚不起来（老夹具是 12 个文件，改完之后会退化成"滚动条永远不可见"还照样绿）。
29. `--render` 的 `attach-menu-folder.png` 改成三级链路（文档 → 项目 → 2026 → 第四季度），
    出图能一眼看出"卡片贴在右侧、纵向对齐父行、箭头只出现在有下级的行"。
30. 英文包补 21 条（正在读取 / 无权访问 / 目录已不存在 / 网络位置不可达 / 第 N 级菜单 /
    可展开 / 已展开 / 展开下一级 / 调起失败的两句 …），占位符与原文一一对应。

**行为变化（有意为之）**
31. 子级**只列文件夹**，不再列文件 —— 这一级是"往里走"的导航，列文件会把它变成第二个文件列表。
32. 点带子项的文件夹不再"展开"，而是跳转；要展开请悬停或点行尾的 ▸。
33. 老的一层 `Esc` 只收一级，现在一次收完整条链（用户需求 E/G 明确要求）。
34. `Core/Gestures/FolderPeek.cs`（"分页列文件"的老实现）随这次改造删除 ——
    子级只列目录之后它已经没有调用点。它那 19 项自检里的排序 / 隐藏项断言搬进了
    `TestFolderCascade`，覆盖没有减少。
35. 二级起的文件夹行图标改成**资源管理器的真图标**（和一级同一套 shell 图标）：
    后台批量取、整批限 2 秒，取回来原地贴（`Icon` 走通知，不重建列表）；
    图标列固定 16 DIP，贴图标时文字不横向跳。早先为避开逐行 shell 查询用的是
    MDL2 统一字形，用户一眼就看出"不是资源管理器里那个文件夹图标"。

**二、正文索引不再读取云占位文件（「InputPlus 为什么从 OneDrive 下文件」）**

用户 2026-11-26 报的现象：InputPlus 在后台从 OneDrive 拉文件。

**根因（不是 OneDrive 的锅，是我们读了不该读的文件）**
1. 用户开着「正文索引（全文搜索）」，而且**生效范围是 `C:\` + `D:\`**
   （`file-content-tantivy\state.json` 里明文记着 `Roots:["C:\\","D:\\"]`，
   索引段在报障当时还在逐秒提交）。
2. 正文索引会对白名单扩展名（pdf/docx/xlsx/pptx/txt/md/html/csv/json/log）
   逐个 `FileStream` 读内容抽文本；而 OneDrive 的「仅在线 / 按需」文件在本机只是**占位符**，
   读一次内容 = 让同步盘把**整个文件下载回来**（Windows 的 recall on data access）。
   实测本机 `C:\Users\64381\OneDrive` 采样 300 个文件，**275 个是占位符**，
   属性形如 `0x401000`（Offline + RecallOnDataAccess）。
3. 枚举里原来只挡了 `ReparsePoint`，但不少占位符**并不带**这一位 —— 于是照样被抽。

**修法（两道闸 + 图标链路）**
4. 新增 `Core/Windows/CloudPlaceholder.cs`：`Offline (0x1000)` 或
   `RecallOnDataAccess (0x400000)` 任一置位即判为"内容不在本地"。读属性不触发下载。
5. 正文索引**扫描阶段**直接跳过（连候选都不算）；**抽取阶段**再判一次
   （watcher 按路径送进来的那些绕不过），失败原因记为 `cloud`，便于诊断。
6. 图标链路同样处理：云里的**图片**不再 `File.ReadAllBytes` 解码
   （那也是一次完整下载），云里的 exe 不再用 `ExtractIconEx` 读 PE 资源；
   两者都退到 shell 的 `SIIGBF_ICONONLY`（只取图标、不读内容）。
7. 行为不变的部分：本地文件、以及 OneDrive 里"始终保留在此设备上"的文件
   （没有上面那两个属性位）照常建索引 —— 挡的是"云端独有"，不是"OneDrive"。

**自检**
8. 新增 `TestCloudPlaceholderSkip`（8 项）：两个属性位、普通文件不算、
   真实文件的 Offline 往返、扫描阶段不当候选、抽取阶段 `reason=cloud`。

## v1.6.6 — 撤掉自建 GPU 玻璃；Qbar 外观按安装包里的 exe 反编译回来重写

这一版做两件事：把 v1.6.5 后期那条自建玻璃链路整条拆掉，然后**拿着安装目录里那个
15:20 的 exe 反编译，把 qbar 的外观部分逐行对回去**（ilspycmd，`--bundle-entry InputPlus.dll`）。

**拆掉了什么**
1. `Core/Glass/GlassBackdrop.cs`（DXGI Desktop Duplication + Dual Kawase + PS_Glass 合成）、
   `GlassSurface.cs`（D3D9Ex 共享纹理 + D3DImage）、`SpringEase.cs`（弹簧入场）整体删除；
   `Vortice.Direct3D11 / Direct3D9 / D3DCompiler` 三个包从 csproj 移除。
2. `QbarWindow` 里那一整段玻璃底（`StartGlass / StopGlass / TearDownGlass / PumpGlass /
   EnsureGlassCanvas / DumpGlassFrames / OnCompositionRendering` 与全部 D3D 字段）整段删除，
   XAML 的 `GlassFill` 层一并去掉。
3. 随之消失的还有：抓屏排除（`WDA_EXCLUDEFROMCAPTURE`）、画布重建、10/30Hz 抓屏节拍、
   阴影余量 24 DIP、`WM_NCHITTEST` 的穿透死区处理 —— 面板开着时**又能被截图/录屏拍到了**。

**外观部分按 exe 重写（这一段是从二进制里抠出来的，不是凭印象）**
4. 染色层 `TintFill`：`alpha = clamp(0.7 × 面板不透明度, 0.15, 1.0) × 255`，颜色取
   `ThemePanelColor()` / 用户选的「主色调」；「背景模糊」= 0 时给 `byte.MaxValue`（不透明底）。
5. 亚克力：`SetWindowCompositionAttribute` + `AccentState = 4`
   （`ACCENT_ENABLE_ACRYLICBLURBEHIND`）、`AccentFlags = 2`、
   渐变 `0x40 | B<<16 | G<<8 | R`（`0xAABBGGRR`，alpha 恒 0x40）。
   `ApplyPanelTint → ApplyAccent → EnableAccent` 三层调用与 exe 里逐行一致。
6. 面板恢复 1.5px 描边（`Panel.BorderBrush = Brush.OverlayBorder`，厚度在 XAML 里）；
   原来的 `AcrylicFill` + `NoiseFill` 两层与 `AcrylicMaterial.cs` / `SystemAcrylic.cs` 一并删除 ——
   15:20 那个 exe 里也没有这两个类型。
7. 设置项跟着回到那一版的形状：删掉「磨砂程度 / 饱和度 / 面板边缘光」，
   恢复「背景模糊 0~100」。旧配置里的 `GlassSpread / SurfaceSaturation / SurfaceEdgeGlow` 读出来直接忽略。
8. 入场动画回到 v1.6.3 的 150ms 滑入 12px + 淡入（弹簧那版是玻璃链路一起进来的）。
9. 版本号定为 `1.6.6`。安装目录里那个构建是 `1.6.5`（`InputPlus.exe.manual-20261125-154824`），本次内容进 1.6.6。

**没能从 exe 里拿回来的**
10. `QbarWindow.xaml`：WPF 的 XAML 编译成 BAML，反编译拿不回来。`TintFill`（一个 12 圆角的 Border）
    和 `Panel` 的 1.5px 厚度是按 code-behind 引用 + 反编译出来的 `TintFill.Background=…` 反推的，
    其它控件原样保留。
11. 窗口圆角仍走 `SetWindowRgn`（12px）；exe 里那句 `WindowChrome.EnableRounded(this)` 走的是
    DWM 原生 8px 圆角。要换成原生 8px 说一声，一行的事。

**发版前补齐（1.6.6 实际落地的形态）**

12. Qbar 端按安装包里的 exe **整段反编译覆盖**：`QbarWindow.xaml`、`QbarWindow.xaml.cs`、
    `QbarExpandWindow.xaml`、`QbarExpandWindow.xaml.cs`、`QbarTitleHighlight.cs`，
    外加反编译拆出来的 `QbarTitleSegment.cs`。1.6.6 开发期在这几个文件上的改动不再保留，
    Qbar 以 exe 里那套为准（少掉的界面元素见下一条说明的代价）。
13. **修「点面板外面不收起」**：原来只订阅 `_host.Engine.MouseDownEvent`，
    而宿主模式（`--hookhost`）下主进程**根本没装钩子**
    （`AppHost`: `Engine.Start(installHook: !hookHostReady)`）—— 订阅的是空气。
    面板只剩 `Deactivated` 一条路，点到不换前台的地方（任务栏、桌面、被权限挡住的前台切换）
    就挂在那儿不动。现在 Qbar 自己持一颗 `KeyboardHook`（`Start(mouseOnly: true)`，
    只在面板打开期间订阅，收起即退订），再叠一层 120 ms 前台兜底巡检：
    面板抢到过前台之后，前台一旦变成别的进程就收起；本进程自己的右键菜单不算「外面」。
14. 已知代价：11 条里说「XAML 原样保留」只对 1.6.5 之前成立 ——
    本次是整段覆盖，1.6.6 开发期在 `QbarWindow.xaml` 上新增的那批控件不在包里。

## v1.6.5 — Qbar 面板收成一套材质：Files 的薄亚克力 + liquidDX11 的磨砂

这一轮只做一件事：把面板外观从"三选一"收成"就长这样"，并把用户提了三次的那圈外圈实线从根上去掉。

**外观**
1. **「面板样式」选择器删掉**：原生 / 磨砂 / 液态玻璃三档合并成唯一一套 ——
   颜色分层照 Files（`AppSystemBackdrop.cs` 的 Thin Acrylic：亮 `#D3D3D3` + 亮度层 0.44 +
   fallback `#99D3D3D3`，暗 `#545454` + 0.64 + `#FF202020`），
   模糊磨砂照 liquidDX11 的 `Material::Thin`。升级上来的配置里那个 `SurfaceStyle` 字段
   只保留读回能力，界面和渲染都不再看它。
2. **「液态玻璃」那一档整段删除**：`AcrylicMaterial.Regular()` 连同它自带的 tint 一起没了。
   那一档就是用户说的"液态玻璃外观"。
3. **磨砂的数值改成照着 liquidDX11 跑起来的样子**（以前用的是库的出厂值，所以"糊得不够"）：
   `blur_mix` 0.28 → **1.0**（heavy 全开，以前是 28%）、`saturation` 1.65 → **1.35**、
   `refr_strength` 16 → **24.49**、`chroma` 1 → **30**、`sheen_amt` 1 → 1.056、
   `grain_amt` 1 → **4**、`edge_shadow` 0.45 → **2.0**、`bevel_scale` 0.6 → 1.0、
   `fresnel_exp` 2.5 → 2.551、`lip` 0.16 → 0.6、`specular_exp` 40 → 62.42、
   `front_spread` / `back_spread` 1.0 → **4.305 / 3.417**、`panel_br_spread/smooth` → **4.377 / 4.0**、
   双灯 341°/161°（第二盏关着）→ **308.6°/0.474 + 130.4°/0.490**、
   面板轮廓光 135° → **330.6°**、`lens_amount/power` 0/2 → **1.0/4.0**、`liquid flow` 0 → **16**。
   出处：`examples/example_win32_directx11/src/app/config/glass_config.inc:13-19` +
   `src/glass/glass.cpp:285-293`（`SetGlobalMaterial`）+ `src/app/main.cpp:380-398`。
4. **外圈那圈实线删掉**：它在 shader 里是四个来源叠出来的 —— 环境光边
   `ambient_rim`、TR/BL 补光 `tbl_fill`、不受 `highlight` 约束的 `sheen` 亮带、
   呼吸光带 `glow_weight`。这四项默认全 0（折射、内侧阴影、颗粒、模糊这些"磨砂"本体一个没动），
   描边 `border_intensity` 永远是 0。想要回来就调新滑条「面板边缘光」（0~100）。
5. **面板不再设 `BorderBrush`**：以前即使 `BorderThickness=0` 也一直挂着一支
   `Brush.OverlayBorder`，模板一捡回去就成了一条实线。现在连 Brush 都置 null。
6. **DWM 那圈 1px 边框改成反复关**：`ApplyDwmChrome()` 在 `OnSourceInitialized`、
   每次 `Activated`、`DpiChanged` 各设一遍（DWM 在激活/失焦/换 DPI 时会把它刷回默认值，
   深色主题下那圈白框"时有时无"就是这条）。
7. **窗口区域外扩 1px**：`SetWindowRgn` 是二分遮罩、没有抗锯齿，区域边界外侧直接没有窗口，
   面板最后一行像素就是一条硬边。区域往外放 1 个物理像素，让 `PS_Glass` 自己的
   `smoothstep(-aa, aa, d)` 收边。
8. **新增两个旋钮**（Qbar → 外观）：「饱和度」0~200%（100% = liquidDX11 的 1.35）、
   「面板边缘光」0~100%（0 = 外圈没有实线，100 = 原项目运行期强度）。

**动效与投影（第二轮补齐）**

9. **入场弹簧换成原项目那条曲线**：`SpringEase`（`Core/Glass/SpringEase.cs`）是
   `spring.h` 里 `SpringStyle::Bouncy` 的解析解（k=320、ζ=0.55），位移 `(1-ent)*18` px。
   以前是 WPF 的 150ms `CubicEase`、只落 12px —— 起手硬、落地也硬。
   现在位移、WPF 透明度、喂给 `PS_Glass` 的 `fade` 三处共用一个值，磨砂层和文字永远同进同出。
   `--render` 离屏时直接定格终态（否则截图会拍在弹簧的 0.4 上，出图是半透明的）。
10. **GPU 投影回来了**：窗口区域从"裁到面板"改成"面板 + 10px 投影余量"
    （`GlassShadowMargin`），`PS_Glass` 用原项目的 `shadow 0.046 / 28px / y+9` 画的那圈
    柔和投影终于落得下来 —— 它是**渐变**，和用户要删的那条**实线**不是一回事。
    区域仍然只在磨砂真跑起来时扩（没跑起来就只留 1px 抗锯齿）。
11. **投影余量不吃点击**：`WM_NCHITTEST` 对面板矩形之外的点回 `HTTRANSPARENT`，
    点面板旁边 10px 会照常落到下面的窗口 —— 以前靠把区域裁到面板来回避这个问题，
    代价就是投影被裁掉。
12. **视差 tilt 接上了**：窗口一移动，倾角按 `clamp(-位移*0.05, ±1.2)` 反向推、再按 `dt*9`
    平滑（main.cpp:342-352），shader 里两盏灯跟着偏。拖 Qbar 时高光会游。
13. **抓屏节流到 10fps**：合成仍按 30fps 跑（颗粒/折射/呼吸都是时间函数，卡到 10fps 会一顿一顿），
    只有抓屏每 3 拍做一次 —— 对齐原项目 `blurFps = 10`（ui_state.inc:44）。
14. **首帧预热**：`StartGlass` 里在设好 `WDA_EXCLUDEFROMCAPTURE` 之后连抓最多 8 帧
    （backdrop.cpp:49 的同一手法），第一次唤出不会再"先灰一下再糊开"。
15. **窗口区域去重**：同一次唤出里 `SizeToContent` 会触发十几次 `SizeChanged`，
    形状没变就不再调 `SetWindowRgn`（实测一轮 20 次白扔）。
16. **圆角保持 12，不跟原项目的 26**：全局 `Radius.All` 就是 12（v1.6.1 定的），
    Qbar 跟着变 26 会在一堆 12 的卡片里显得像另一个程序。记录在此，别再反复。

**修 bug**
17. **磨砂会"冻住"**：锁屏 / UAC / 改分辨率 / 全屏游戏切回来之后，
   `AcquireNextFrame` 会回 `DXGI_ERROR_ACCESS_LOST`。原逻辑在这里把 duplication 放掉，
   但重建只在首帧前调用过一次 —— 于是 `IsReady` 永远 false，面板停在最后一帧，
   只能换样式才恢复。现在按原项目的写法：只要 duplication 没了就重建（重建时按窗口矩形
   重新挑显示器），并且 `ReleaseDuplication()` 不再顺手把共享输出层一起 Dispose。

**自检**
18. 新增 26 项：`TestQbarMaterial`（21 项，默认边缘光/环境光边/补光/呼吸光带/sheen 全 0、
    描边恒 0、`blur_mix`/`saturation`/`chroma`/`refr`/双灯强度跟运行期一致、
    边缘光 100 时各项回到运行期强度、Files 的 0.44/0.64 与两个 fallback 色没被改掉）
    + 弹簧 5 项（起手 0、会过冲、0.9s 收敛到 1、`Clamped` 不越界、rise = 18）。

## v1.6.3 — 让"自己身上也能用"：手势 / 拖拽 / 别名，外加一次收形

这一轮的主题是**边界**：功能在自己的界面上为什么失灵，以及几处"看着能用其实没接线"的判定。

**鼠标手势**
1. 手势在自己窗口上起不来：`CursorOverOwnWindow()` 从 v1.4.3 起把**所有**本进程窗口一刀切放行（当时的顾虑是"界面自己要右键菜单、文本选择"）。现在改成只拦浮层（带 `WS_EX_TOOLWINDOW` / `WS_EX_NOACTIVATE` 的菜单、Qbar、OSD、覆盖层），主窗口和设置页照常起手势；不画手势时那一下本来就走补发，右键菜单照常弹。
2. 手势内核回到 v1.5.8（`300382d`）那一版 —— 用户明确要求"换回昨天中午之前的代码"。本轮之后所有识别相关的改动都不在了，包括此前的"去掉平滑/RDP""每点识别"等实验。
3. 轨迹不显示的最后一处：绘制代码原本埋在 `if (!add) return;` 之后，而 `add` 的基准点由钩子线程实时更新，于是轮询几乎永远算出 false —— 整段覆盖层被提前 return 掉。这条在本次回滚后随内核一起回到 v1.5.8 的状态。

**按住拖拽**
4. 自家窗口拖不动：原来只有主窗口在 `Loaded` 时登记进白名单，手势设置窗、菜单管理窗都没登记，被当成浮层跳过。改成按窗口类型判（无 owner + 非 toolwindow + 非 noactivate），新加窗口不用再记得去登记。

**别名替换**
5. 输入法组字中按回车提交后，缓冲被清空 —— 于是"`；mail` → 回车 → 空格"这条最常见的路径永远命中不了。现在回车时先看还有没有组字串：有（说明是提交上屏）就**保留缓冲**，普通换行照旧清空。全角前缀本身早就支持（`SnippetMatcher.Fold` 折了 40 多个全角标点）。

**线程级注入**
6. `ThreadKeyboardSender.SendCtrlChord` 三个缺陷：① 还原时把整块 256 字节键盘快照写回，会覆盖这 10ms 里用户的真实按键（按住 Ctrl 拖选→松开→立刻取词，Ctrl 就永久卡在那个窗口）；② 写 Ctrl 位前不判断用户是否已经按着；③ 返回值不检查、没有 `finally`，detach 失败会让两个线程的输入队列永久黏连。另外 `PostMessage` 的 `DllImport` 原本声明成 `void`，导致该方法永远返回 `true`。

**外观**
7. 开关钮：夜间不再是白钮（白点在深色界面里太扎眼），去掉外环与阴影，只剩一个纯色实心圆；钮里那道竖杠删掉。
8. 全局圆角 16 → 8（正好一半），关键词 Chip 8 → 4。`Radius.Pill` 的 999 不动 —— 那是圆点/胶囊的形状本身。

**自检**
9. `m05425`（边带斜着拖）的宽度门槛从 +30 放到 +20：目标程序自己的 `WM_SIZING`（KickBack）会在收养那一帧把宽度改写成 +23，原来的门槛没给它留余量，每跑必红。解算层仍精确钉 `+40/+40`。
10. 剪贴板租约那条用例：读到第三样内容（既不是用户新内容、也不是哨兵串）时按环境限制跳过 —— 外部程序动剪贴板不该算成产品 bug，它已经拦下过一次部署回滚。

## v1.6.2 — 一轮 bug 治理：配置恢复、钩子自愈、手势/滚动/索引、界面两处

本轮是把"能复现的坑"逐个钉死的一次，改动集中在失败分支与兜底上。逐条怎么验见 `dist/1.6.2/TEST-CHECKLIST.md`。

**数据与配置**
1. 主文件损坏时**取最新那一份**恢复：以前固定先读 `.bak`（上一代），`.good`（最近一次成功保存）即使更新也不看；更糟的是随后的修复写盘会把 `.good` 覆盖成旧的那一代，最新配置当场消失。
   现在 `.bak` / `.good` / `.tmp` 三个候选按修改时间从新到旧挨个试；`.tmp` 以前从不被读回。
2. `.good` 快照改成 tmp + 原子改名（`.bak` 早就是这套）。复制途中被杀不会再留半截文件。
3. 保存抛异常后 `_skipNextBackupCopy` 会一直留 true，之后每次保存都跳过 `.bak` 轮换 —— 现在异常路径复位。
4. 读到**比本程序更新**的配置（回滚、双机共用便携目录）时只读不自动回写，避免把新字段整份覆盖掉。

**按住拖拽**
5. 日志以前写到 `%APPDATA%\HoldDrag` —— 那是独立程序 `HoldDrag.exe` 的目录，隔离运行（`INPUTPLUS_DATA`）照样往里写；干净机器上那个目录不存在、Log 又不建目录，于是「拖拽没反应」时日志一行都没有。现在落在主程序自己的 `logs\`。
6. 钩子线程退出（`GetMessageW` ≤0）时句柄不清，`Install()` 仍报"装上了"，看门狗只补鼠标钩子 —— 之后再没有任何重装路径。现在引擎退出即清句柄与线程 id，看门狗发现线程没了会重建。
7. Esc 取消拖动时没把 `_blockAltUp` / `_blockMouseUp` / `_state` / `_hwnd` 一起拍平，下一次松触发键可能补发一对假 Ctrl。现在走 `ResetDragState()`。

**钩子与自愈**
8. `--capture-test` 不在诊断开关清单里，于是走提权门（出厂默认管理员启动）→ 拉起提权实例后当前进程直接退出，捕获窗一次都不会弹；托盘常驻时还会被单实例门吞掉。现在归入诊断开关。
9. 钩子探活（每轮最坏 3 秒 + 一次 `RestartHook` 的 Join(3s)）以前跑在 `DispatcherTimer` 上＝**界面线程**，钩子坏掉时每 5 秒冻一次界面。现在挪到后台，加单飞闸，定时器间隔改走 marshal。
10. 看门狗重装不认 `CLP_NO_MOUSE_HOOK`（`Start` 认），5 秒后把实验关掉的鼠标钩子又装回来；鼠标重装失败也不留痕。
11. `mouseOnly` 模式下 `IsRunning` / `Ping()` 恒为 false（只认键盘句柄），健康探活对手势那条钩子永远说"没装"。
12. 鼠标钩子回调入口无条件拼 4 段字符串（每次点击/滚轮），探针关着也照拼。现在只在探针开启时拼。

**手势与滚动**
13. **多步手势（Kind=steps）以前完全不触发**：`CanStart` 的 switch 没有 steps 分支 → 候选被过滤空 → `_multiExpected` 永远 false → `PickSteps` 永不执行。界面上能选能存、按下去毫无反应。
14. 滚轮会话没有超时兜底：结束条件只有那颗键抬起，UAC/锁屏/钩子重装缝隙里那条抬起丢了之后，每滚一格都执行一次动作。现在按住超过 60 秒当抬手丢了收尾。
15. 「作用目标里完全不触发手势」只挡住起手，滚轮/角落/贴边三条路照旧执行 —— 现在滚轮入口一并判。
16. 手势 8 秒兜底先 `ResetActive()`（清空两个锁存）再写"抬起要补发"，补发实际永不执行。现在两个锁存一起写回。
17. 平滑滚动的亚像素零头在暂停/关开关/换轴后不清，会挂到下一段让首帧凭空多/少 1px。
18. 前台是更高完整性窗口（管理员程序）时，注入一定被挡 → 以前那格物理滚轮被吞掉、还每帧给全局注入熔断记 strike（8ms 一帧，半秒就能把"300 秒内手势不接管"喂到封顶）。现在按窗口记住"注不进去"的 30 秒内一次都不吞，另有 2 秒冷却与熔断门。
19. 钩子回调里 `foreach` 遍历「例外程序」列表，用户在设置页增删的瞬间会抛 `InvalidOperationException`，那一格滚轮凭空消失。现在先拍快照。

**索引**
20. 正文索引打开失败只把状态写成"打开失败"就 return，`_started` 还留在 1 —— 之后没有任何入口再试，只能手跑 `--content-build --rebuild`。现在清 state + 清目录重建一次，仍失败则复位让下次还能试。
21. **正文索引出厂默认改成关**：以前新装就在用户什么都没做的情况下整盘抽正文（实测一分钟写出两百多兆、持续烧一个核以上）。老配置里已开着的照旧。
22. 索引提交失败重开前不留缓冲：段文件被杀软/同步盘短暂占用的 `PermissionDenied` 会让整批丢。现在重开 + 重放最多三次、退避 150/300/450ms（不能复用失败的那个 writer：它再 commit 会"成功"却什么都没写），三次都没成也把索引重新打开。
23. **索引写入连续失败会熔断**：真机现场（用户数据目录）每批 commit 都 `PermissionDenied`，"失败→重开→重放"每秒跑一轮，进程稳定烧掉 60% 一个核 —— 钩子回调、手势的 8ms 采样、拖拽看门狗全都在等 CPU，用户看到的是"鼠标手势和按住拖拽都失效了"。
   现在连续失败 3 次就暂停写入 5 分钟（索引保持打开、查询照旧可用），日志只留一条明确的提示。实测同一目录：修前 1 秒一条失败，修后一分钟只有 4 条。
24. 运行期重开索引失败后 `_ready` 不清 → `--index-status` 照旧报"N 个文件、建索引于…"，而搜索全返回"索引未打开"。现在这种情况把 ready 清掉。

**界面**
24. 开关：轨道与滑块用**同一个圆角值**（现在 5，跟全站一起调小）。（以前轨道 8、滑块 4，并排看就是两种圆角；再早滑块还是圆球。）
25. Qbar 面板不透明度：设置字段（`Qbar.PanelOpacity`）一直存在、窗口也一直在读，但**界面上没有入口** —— 现在「Qbar 面板 → 外观」里有滑条（30%~100%，带百分比读数）。
   顺带修了"拖了没反应"：以前有模糊底图时会把不透明度**夹死在 0.72**，滑条从 30% 拖到 100% 看不出差别。
26. **Qbar 弹窗的毛玻璃恢复，并新增「背景模糊」强度设置**（0~100，0 = 不抓屏也不模糊）。以前强度写死（radius=30），用户调不了；而且那张模糊图会把不透明度夹死。现在模糊图只垫在下面，底色 alpha 完全按「面板不透明度」。
27. 鼠标手势页：窗口变窄时**自动收起右侧「手势详情」栏**（以前中间栏被挤成 0，"全局手势"看着是被压扁了）；详情栏标题右侧加了 ✕，可以手动收起。
28. OSD 横条的圆角改回 **7.5 DIP**（对齐系统音量/亮度浮层的实测值）。它以前跟着全站主题半径走，圆过头 1px，自检一直是红的；现在自检全绿。
29. **修「点手势不弹详情」**：以前点列表里任意一条手势，详情栏只在"用户手动关过"时才打开，而且窄窗口下还会被宽度规则立刻收回去 —— 现在点了就一定打开（无视宽度与关闭状态）。
30. **全站圆角调小**：`ThemeMetrics.Radius` / `Radius.All` 从 **8 → 5**（卡片、按钮、输入框、列表行、主窗口外框一起变）；圆角资源 Top/Bottom/Left 同步。

**没修的（有实测反证，别再试）**
- 按住拖拽把几何/写窗口搬出钩子线程：试过三版（自适应抽帧、整条异步、只搬纯移动帧）。整条异步会让基准矩形落后一代、改大小被当移动（`--drag-e2e` 3/3 红）；只搬移动帧 1/3 红，与同步基线 1/3 红无法区分。判据（`--drag-e2e`）本身有 1/3 抖动，拿不到"没变差"的证明，全部回滚。

## v1.6.1 — 圆角全站统一 12、按住拖拽支持本程序、按键映射滚轮与横条

**症状/问题**
1. 圆角还是不一致：窗口外框和内层卡片的弧不一样（截图圈的两处）。
2. 「按住拖拽」在自己程序的主窗口上用不了（只对外部程序生效）。
3. 鼠标停在按键映射页的 108 键键盘上，滚轮滚不动页面。
4. 键盘调到「大」之后，键盘下面冒出一条左右拖的横向滚动条。

**修法**
- 圆角：`Radius.Card/Control/Small/Tiny` 全部改成 **12**（取截图里外框 14 与内层 9 的中间值），
  全站 185 处字面量早就换成资源引用，所以改一处即全局生效；只剩 `0`（直角窗口边）
  与 `AllowTransparency` 的不对称情形保留。Qbar 背景层的 12.5、引导页侧栏的 20 也归到 12。
- 按住拖拽：新增 `OwnWindowRegistry` 白名单，主窗口在 Loaded 登记 / Closed 注销，
  `AltDragSink` 对自家窗口只在白名单里才拖。附加菜单 / OSD / Toast 这些浮层仍跳过
  （以前误拖主窗口到 -426,0 的事故不能复活）。
- 按键映射滚轮：`KeyboardScroll` 自己纵向是关的，会把滚轮吃掉。加 `PreviewMouseWheel`
  把滚轮按 1/3 转发给外层 `PageScroll`。
- 键盘横向滚动条：`KeyboardScroll` 的横向滚动条改成 `Disabled`；`ApplyKeyboardSize` 在
  可用宽度不足时按比例把键盘缩到刚好装下（`FitToWidth`，等比、不裁切），
  页面尺寸变化时重算。原尺寸只在窗口够宽时使用。

**验证**
- 新增 `TestHoldDragOwnWindow`（5 条）、`TestKeyboardFit`（4 条）；改写两条旧断言
  （"窗口装不下时保持档位大小/改用横向滚动" → "按比例缩小/不再出现横条"）。
- `--render`：`keys-size-large.png` 显示 `1044 × 325`（按可用宽度缩放）且**没有横向滚动条**。
- 全量 `--selftest`：**7424 项 0 失败**。

## v1.6 — 界面统一、输入法不再被改、手势/滚动/拖拽对齐原版、Qbar 与附加菜单大修

> 这一版把前面积累的一批修复收成一个正式版本。下面每一节（v1.5.8.2 ~ v1.5.10.2）都是
> 本版的一部分，细节、根因、验证都在各自小节里；这里只列主线。

**搜索框统一**
- 新增 `UI/Controls/SearchField`：放大镜、清空叉、分类下拉都在框里；接入别名、按键映射、
  手势、触发键与层、快捷键速查、Qbar 设置、动作选择、字体筛选、剪贴板历史。
- 「先选列再搜」：别名按 关键字/正文/备注；Qbar 设置按 关键字/内容/备注（新增「内容」列，
  多行正文会把换行折成空格再比）。

**别名替换**
- 编辑栏可以关（右上角叉 / Esc）、内容可滚动；分组名左对齐；去掉「从未使用」与排序下拉
  （拖动重排保留：拖过自动切自定义顺序）。
- 修「同一个别名第一次不生效」：换输入框时清空片段缓冲（跨框残留的尾巴会让词边界判据误杀）。

**输入法**
- 软件不再自己换输入法：删掉别名前缀的布局切换、展开后的 Shift、以及"切英文再切回"的整条路；
  `ImeGuard` 只剩只读探针。

**鼠标手势 / 拖动 / 滚动**
- 按住右键连滚：按住期间每格都执行（换标签就是连换），抬手才收尾；只有滚轮手势的键也不再漏一次点击。
- 按住拖拽：修触发键状态机三处（自动重复、抬手锁存、误卸钩子）。
- 平滑滚动：每格单开一段动画叠加、ceil 取整 + 首帧补 1px + 末帧补齐、像素余量进位、
  绝对节拍 + 无状态加速，对齐原版手感。

**Qbar**
- 搜索前建议：「Windows 最近使用」按 .lnk 的**打开时间**排序（不是文件修改时间），
  并把 WPS / Office 的最近文件并进来；首屏补"采集之后才打开的"几条。
- 微信来源修好：通配展开支持中间段（微信/企业微信/飞书三个来源以前**永远** 0 条），
  并读微信 4.x 自定义保存位置（`%APPDATA%\Tencent\xwechat\config\*.ini`）。
- 设置页修掉滚动条收窄后留下的 10 DIP 错位；滚动条宽度收成单一资源。

**附加菜单 / 快速上手**
- 二级菜单：只显示名称、宽度与一级一致、零间隙拼接、限高滚动；
  固定文件夹**悬停展开**，先给一页（跟「搜索前建议」条数设置走），滚到底继续加载。
- 快速上手：8 个组合与顶部横幅的键帽/文案全部跟随真实绑定（不再写死 Caps+Q）。

**自检 / 稳定性**
- 全量自检约 7400 项；自检不再污染用户剪贴板（剪贴板租约 + 归属守卫 + 回归用例）。

## v1.5.10.2 — 修掉滚动条收窄后留下的 10 DIP 错位（Qbar 设置页右上角那条空带）

**症状/问题**：Qbar 设置页右上角的"现在试一下"那张说明卡，右边比下面的编辑卡片
多出一条空带；用户截图圈出来的就是这里。

**根因**：说明卡的右边距用的是 `SystemParameters.VerticalScrollBarWidth`（系统默认 **17**），
而主题里的滚动条已经收窄到 **7**。说明卡多让了 10 DIP，两张卡的右边缘就错开 10 DIP。

**修法**
- 主题新增 `ScrollBarWidth` 资源（7），`ScrollBar` 样式直接引用它；
  新增 `UI.ThemeMetrics.ScrollBarWidth`（资源没加载时退回 7）。
- Qbar 设置页：说明卡右边距改读 `ThemeMetrics.ScrollBarWidth`；
  右栏 `RightScroll` 的滚动条从 `Auto` 改成 `Visible` —— 内容一变短，卡片就不会突然宽 7 DIP。
- 按键映射页最小窗口宽度里的那条"滚动条缝"也改成读同一个资源（以前同样多算 10 DIP）。
- 全站 grep 过 `VerticalScrollBarWidth`，只剩注释；没有别处再按 17 预留。

**验证**
- `--only=ThemeMetrics`：资源值 = 7、按键映射最小宽度的算式用的是同一个值。
- `--render` 重新出 `qbar-entries-search.png` 并裁右上角放大核对：说明卡与编辑卡右边缘已对齐。
- 全量 `--selftest`：**7414 项 0 失败**。

## v1.5.10.1 — 滚动条收窄（全局 10 → 7，附加菜单 4）

**症状/问题**：所有滚动条都偏粗（左右宽度）；附加菜单里出现滚动条时更碍眼。

**根因**
- 主题里的 `ScrollBar` 宽度是 10 DIP，拇指还有 2 DIP 外边距。
- **只改 `Width` 不生效**：系统默认滚动条带 `MinWidth = SystemParameters.VerticalScrollBarWidth`（本机 17），
  实测改完 `width=7` 但 `min=17`，真实宽度还是 17。必须显式把 `MinWidth/MinHeight` 归零。

**修法**
- 主题 `ScrollBar`：宽度 10 → **7**（拇指外边距 2 → 1、圆角 4 → 3），水平方向高度同为 7，
  `MinWidth/MinHeight = 0`。
- 附加菜单窗口内覆盖一层更细的隐式样式：宽度 **4**（拇指外边距 0.5、圆角 2），
  只影响菜单窗内部，其它页面仍是 7。
- 新增自检 `TestThinScrollBars`：直接量真实控件（普通 ScrollViewer ≤ 8、菜单二级 ≤ 5），
  不再靠"看截图觉得细了"。

**验证**
- `--only=ThinScrollBars` 全绿；全量 `--selftest`：**7408 项 0 失败**。
- `--render` 重新出 `attach-menu-folder.png`：二级右侧滚动条明显变细。

## v1.5.10.0 — 附加菜单：固定文件夹悬停展开，二级列表可分页滚动

**症状/问题**
1. 附加菜单里固定了文件夹，鼠标停上去**不展开**（只有「历史记录 / 命令」这种预先配好子项的才会展开）。
2. 二级条目一多就把菜单撑到满屏，后面的看不到；也滚不动。

**修法**
- 新增 `Core/Gestures/FolderPeek`：枚举目录（文件夹在前、各自按名字排；跳过隐藏/系统条目；
  整目录上限 500），按 `offset/count` 分页返回并告诉调用方"后面还有没有"。
- `GestureMenuEntry` 多一个"可悬停展开的文件夹"判定（`Action=openFile` 且目标真的是现存目录）：
  箭头**提前**亮出来；悬停时后台线程取第一页、填进二级菜单（慢一步的结果不会盖掉用户已经切走的条目）。
- 二级列表 `MaxHeight=200` + 自动滚动条；滚到底再取下一页。只认"用户往下滚"，
  追加一页导致的 ExtentHeight 变化不会连环加载 —— 否则上千项的目录会一帧灌满。
- 每页条数跟「搜索前建议」的条数设置走（夹在 10..50），即用户说的"受设置约束"。
- 二级列表限高滚动对「历史记录 / 命令」同样生效（以前它们会一直撑高）。

**验证**
- 新增 `TestFolderPeek` 17 条断言（排序、分页、去重、越界、隐藏项、页大小夹取）；全绿。
- `--render` 新增 `attach-menu-folder.png`：固定文件夹展开后只有一页、右侧出现滚动条。
- 全量 `--selftest`：**7410 项 0 失败**（另修了剪贴板哨兵用例的读写竞态：改成 400ms 轮询）。

## v1.5.9.9 — 刚打开的文件要排在「历史记录 / 最近文件」第一位

**症状/问题**：刚打开 `C:\Users\64381\OneDrive\桌面\123.jpg`，附加菜单的「历史记录」
和 Qbar 的「最近文件」里它不在前面（甚至看不到）。

**根因**
1. `windows-recent` 的排序键用的是**目标文件自己的 mtime**（这张图是 7 月的），
   而不是 `.lnk` 的 mtime（21:13，刚打开）。半年前拍的照片今天打开，照样排到最后。
2. 首屏只读快照：后台采集几十秒一轮，刚打开的文件要等下一轮才进快照。

**修法**
- 排序键改成 `.lnk` 的 `LastWriteTime`（= 什么时候打开过）；同一个目标有多条 .lnk 时取最新的。
  改名不会改 LastWriteTime，所以"报表 (2).xlsx.lnk"这类情况也不受影响。
- 新增 `WindowsRecentSource.NewSince(快照时间, 最多 5 条)`：首屏读取时把"采集之后才打开的"
  那几条直接插到最前面（只解析比快照新的 .lnk，正常 0～3 条）；冷启动（没有快照）不补，
  保持"还没准备好就返回空"的约定。
- 打开文件时资源管理器会顺手把**所在文件夹**的 .lnk 也更新到同一时刻，于是「桌面」这类文件夹
  会以同一时间冲到第一。同一秒（±2 秒）里既有文件夹、又有它里面的文件时，丢掉文件夹那条 ——
  用户刚打开的是文件，不是"又去了一趟那个文件夹"。

**验证**
- `--suggestions-probe`：首屏第一条变成 `123.jpg | windows-recent | 2026-11-23 21:13`。
- 全量 `--selftest`：**7394 项 0 失败**（含"未采集时首屏为空"的既有断言）。

## v1.5.9.8 — 搜索前建议：「Windows 最近使用」补上最近打开的文件；微信来源认自定义保存位置

**症状/问题**
1. 「Windows 最近使用」只列出 shell:recent 里能解析出目标的 .lnk。从 WPS / Office 里打开的文档
   （这些程序只写自己的 MRU，不往 Recent 里放 .lnk）看不到。
2. 「微信」来源永远是 0 条：用户的微信 4.x 把文件根目录挪到了 `D:\something`，
   代码只认 `Documents\xwechat_files\*` 与 `Documents\WeChat Files\*`。

**根因**
1. 来源只扫 `%APPDATA%\Microsoft\Windows\Recent\*.lnk`，没有读办公软件自己的「最近文件」。
2. 微信 4.x 的保存位置写在 `%APPDATA%\Tencent\xwechat\config\*.ini`（内容就是一行路径），
   3.x 写在 `HKCU\Software\Tencent\WeChat\FileSavePath`；两条都没读。
3. **更要命的是**：`DirectoryScan.Expand` 只支持"通配在最后一段"的写法。微信/企业微信/飞书的模式
   都是 `<账号>\msg\file`、`<账号>\Cache\File` 这种**中间段通配** —— 它把 `*` 之后的固定段
   一起当搜索掩码传给 `EnumerateDirectories`，掩码里带反斜杠是非法模式，异常被吞掉、返回空表。
   于是这三个来源**永远**是 0 条，跟装没装、有没有文件无关。

**修法**
- `DirectoryScan.Expand`：掩码只取 `*` 所在的那一段，后面的固定段拼回每个结果再判存在；
  仍然只允许一个 `*`、只展开一层（不做全盘搜索）。
- 新增 `OfficeRecentFiles.Recent()`：枚举 WPS（`…\RecentFiles\files\<n>\path`，编号越大越新）与
  Office（`File MRU`，把 `[T…]` 的十六进制 FILETIME 解析成打开时间）；只收现在存在的文件，同路径去重。
- `WindowsRecentSource.Collect` 在 .lnk 之后追加这批文件（同一来源、同一「最近」徽标），
  排序用"打开时间优先，读不到退回文件修改时间"。
- `WeChatSource` 增加"配置里的保存位置"：`<root>\xwechat_files\*\msg\file`、`<root>\*\msg\file`、
  `<root>\*\FileStorage\File`；配置读不到时仍按默认路径工作。
- `--suggestions-probe` 增加两段诊断：办公软件最近文件条数、各通配来源实际展开到的目录
  （0 条时能一眼分清"没装"和"路径算错"）。

**验证**
- 新增 4 条 MRU 时间解析断言 + 5 条通配展开断言；全量 `--selftest`：**7394 项 0 失败**
  （首跑有一条文件索引用例因用例间状态耦合红了，隔离跑 `--only=QbarIndex` 116 项全绿）。
- 本机 `--suggestions-probe`：`wechat` 来源 **0 → 100 条**（展开到
  `D:\something\xwechat_files\wxid_…\msg\file`）；`windows-recent` **92 → 130 条**，
  多出来的就是 WPS / Office 的最近文件。

## v1.5.9.7 — 附加菜单二级：一级不再被拉长、零间隙贴紧、内边距再收一档

**症状/问题**（v1.5.9.6 引入的回归 + 上一轮没调够的地方）
1. 展开二级菜单时，**一级菜单整块被拉得很长**（上下多出一大截空白）。
2. 二级菜单没有紧贴一级，两块之间有一条缝。
3. 二级的左右边距还是偏宽。

**根因**
1. 二级挪进同一棵视觉树后，窗口高度按"一级 + 二级偏移 + 二级高度"取最大值；
   一级卡片在 Grid 里默认 `VerticalAlignment=Stretch`，于是被撑到整个窗口高。
2. 二级卡片的左外边距还是 2 DIP（200% 缩放下就是 4 个像素的缝）。
3. 二级卡片沿用了 6 的内边距、行沿用了 8 的左右内边距 —— 它没有右侧箭头、没有禁用态，
   同一圈留白就显得空。

**修法**
- 一级卡片 `VerticalAlignment="Top"`：高度只由自己的条目决定，二级再高也不拉长它。
- 二级左外边距 2 → **0**，两块卡片直接贴边（拼接成一个菜单的两个面）。
- 二级卡片内边距 6 → **4**；新增 `SubMenuRow`（继承 `MenuRow`，横向内边距 8 → 6）；
  `MenuRow` 的模板内边距改成 `{TemplateBinding Padding}`，派生样式才改得动。

**验证**
- `TestAttachMenuLayout` 新增两条断言：**展开二级前后一级卡片高度不变**、
  **两块之间的间隙 ≤ 1 DIP**（这两条在修复前都会红）。`--only=AttachMenu` 13 项全绿。
- `--render` 重新出 `attach-menu-sub.png`：一级保持原高度、两块零间隙、二级文字更靠左。
- 全量 `--selftest`：**7385 项 0 失败**。

## v1.5.9.6 — 附加菜单的二级菜单：收窄、只留名称、和一级拼在一起

**症状/问题**
1. 二级菜单（例如「历史记录」展开的那一串）每一项上下太高，一屏放不下几条。
2. 每条都拖着完整的链接地址（URL），其实只需要显示名称。
3. 二级的左右边距太大、条目也太宽，和一级并排时一大一小。
4. 二级菜单会**压在一级菜单上**，看着像两层叠在一起，而不是拼出去的一块。

**根因**
- 二级沿用了一级的 `EntryTemplate`（第二行画 `Note`，历史记录里就是 URL），行容器用的是主题的
  `RowItem`（`Padding 10,7`，比一级的 `MenuRow` 8,2 肥一截），宽度还有 `MinWidth 180 / MaxWidth 320`。
- 二级是个 `Popup`：`Placement=Right` 在屏幕边缘会翻边翻进卡片里；改成 Custom 回调后，
  第一次拿到的尺寸是设备像素甚至 0（实测 160 DIP 报成 320），摆出来的位置完全不可信。

**修法**
- 新增 `SubEntryTemplate`：只有图标/序号 + 标题，不画第二行；行容器和一级共用 `MenuRow`；
  去掉 Min/MaxWidth，卡片宽度固定 160，和一级**等宽**，内边距/圆角/投影留白也照抄（6,4,6,4 / 14 / 12）。
- 二级从 `Popup` 挪进**同一棵视觉树**（窗口第二列，左边只留 2px）：位置由布局算，
  天然"拼接、不覆盖"；右/下戳出工作区时把整扇窗往回收一点（`KeepOnScreen`）。
- 副作用补丁：二级和一级共用 `MenuRow` 之后，鼠标进入二级行也会触发"换父项/收起"，
  按 `ItemsControl` 归属把二级行过滤掉。

**验证**
- 新增 `TestAttachMenuLayout`：等宽、行高相等且 ≤28、不出现 URL、显示名称、二级在一级**外侧**（不覆盖）。
- `--render` 新增 `attach-menu-sub.png`（历史记录 + 命令两张二级菜单展开态），出图核对。
- 全量 `--selftest`：**7383 项 0 失败**；`--only=AttachMenu` 11 项全绿。

## v1.5.9.5 — 收掉四处遗留 + 剪贴板租约的两条风险

**症状/问题**
1. 快速上手顶部横幅写着 `Caps + Q` 和"按 Caps+Q…"，改键之后不跟着变。
2. 某颗键上**只有滚轮手势**时，按住滚完松手，前台程序会收到一次凭空点击（右键菜单弹出来）。
3. 中心缩放（两轴都是 Center）时，按字符格对齐的窗口（终端/控制台）会一边长一边往右下偏。
4. 剪贴板管理器把内容套了一层（加引号/HTML/来源）之后，自检的租约守卫逐字比对失败，
   于是**不还原**用户原来的剪贴板。

**根因**
1. 横幅两枚键帽和"按 Caps+Q"都是 XAML 字面量；`QuickKeyHints` 只覆盖了下面那 8 格。
2. `OnButton` 只在有**笔画**候选时才吞按下（`includeWheel:false`）。滚轮手势结束时按下从没被接管，
   抬起就作为一次普通点击交给程序。
3. `LetWindowKickBack` 遇到 `(Center, Center)` 直接 `return false`（WMSZ_* 没有"四向扩张"），
   而 AltSnap 是拿 `WMSZ_BOTTOMRIGHT` 问一次、再按新尺寸重新居中（hooks.c:1429/1454）。
4. `ClipboardLease.Dispose` 的守卫要求"当前文字 == 我们最后写的那串"；管理器一改写就放弃。

**修法**
- 新增 `QuickKeyHints.FindKeycap(bindings, matches)`：按 action 找键帽文字（先精确 `qbar`，再 `qbar:xxx`），
  跳过触发键本身。`GuideView.RefreshQbarHint` 用它重建横幅两枚键帽、副标题和第 2 步文案；
  一颗都没绑时收掉第二枚键帽、文案去掉 Qbar 那半句（不骗人）。
- 只有滚轮手势的键：按下也吞（记 `_wheelPressSwallowedVk`），滚轮会话续命时不再回头查物理键状态
  （按下被吞时它查不准）；抬起时**滚过就吞掉点击、没滚过才补发一次**，右键菜单照常。
- `WmszFlag` 的 `(Center, Center)` 映射到 `WMSZ_BOTTOMRIGHT`；`LetWindowKickBack` 收到窗口回的尺寸后，
  按"原尺寸 − 新尺寸"的一半把左上角挪回去（AltSnap hooks.c:1454-1457 的居中修正）。
- `ClipboardLease.Dispose` 先做一次"软归属"判断：当前文字**包含**我们最后写的那段（长度 ≥ 4）就算我们的，
  直接还原；这样管理器加壳/改写也能把用户剪贴板还回去。仍不命中才退回内容/序号守卫。

**验证**
- 全量 `--selftest`（先关掉运行中的主程序）：**7370 项 0 失败**。
- 新增自检：横幅五条（含 `qbar:go`、无绑定、带修饰键、触发键本身）、WM_SIZING 九宫格九条
  （中心 → BOTTOMRIGHT）、租约改写还原一条；`--only=Guide/HoldDrag/ManagerRewrite` 全绿。
- `--render` 出图：横幅两枚键帽来自当前配置（本机配置里 Q 已被改绑，第二枚按设计收掉、副标题同步去掉 Qbar 半句）。

**仍然保留的两条（设计取舍，不是缺陷）**
- 哨兵被别的程序覆盖后不还原：那时剪贴板上是**人家的内容**，盖回用户旧内容等于抢别人的数据。
- 受保护进程 / 切桌面时拿不到 `hwndFocus`：退回前台窗口判焦点；两者都拿不到就不清缓冲（不猜）。

## v1.5.9.4 — Qbar 设置页四个列表的搜索框补上「内容」分类

**症状/问题**：搜索指令 / 启动程序 / 常用网址 / 固定项这四张表的搜索框只有
「全部 / 关键字 / 备注」，想只按**内容**（网址模板、程序路径、固定文本）搜做不到。

**修法**
- 搜索框分类加一项「内容」（Tag `value`），判定收进纯函数
  `QEntry.MatchesColumn(entry, filter, column)`：`key` / `comment` / `value` 各只认一列，
  其它值仍走 `QEntry.Matches`（「全部」= 关键字 ∪ 备注 ∪ 内容，行为不变）。
- 「内容」比其余列**宽松一点**：先把连续空白（换行 / 制表 / 多空格）折成一个空格再比。
  多行片段正文、带参数的路径按屏幕上的样子打"相邻两行"也能搜到；原样包含先试一次，
  单行 URL 的常见场景不受影响。
- 设置页视图侧不再各写一套 switch，统一调 `QEntry.MatchesColumn`。

**验证**
- 新增 9 条自检（各列互不串味、空关键词不过滤、跨行 / 制表符折叠命中、
  「全部」保持原样包含），`--only=QbarEntryFilter` 27 项全绿。
- 全量 `--selftest`：**7355 项 0 失败**。
- `--render` 出图核对：四张表的搜索框仍是同一条，分类下拉已含「内容」。

## v1.5.9.3 — 别名"第一次不生效"（换输入框残留缓冲）+ 自检不再污染剪贴板

**症状/问题**
1. 同一个别名，第一次输入不展开，**第二次**才行。
2. 跑 `InputPlus.exe --selftest` 会永久改写系统剪贴板：2026-11-23 18:49 把哨兵串
   `selftest-copy-slot` 留在了剪贴板上，用户刚剪切的一整段长文本被顶掉、无副本可回捞。

**根因**
1. 片段缓冲只在 token 边界（空格/回车）清空，**不认"换了输入框"**。用户点进另一个输入框
   直接打 `;mail` 时，缓冲尾部还是上一个框最后打的几个字母；匹配器看到"字母 + ;mail"，
   按词边界判据（`my;mail` 属词中间，有用例钉着）拒绝匹配 → 这一次不展开；失败那次按的
   空格把缓冲清空了，第二遍重打才成功。
2. `TestClipboardBackup` 的还原写在 `finally`，而方法末尾"复制到系统剪贴板"整段在
   `finally` **之后**，完全无人保护；`finally` 里的 `Restore()` 又没有守卫，
   自检跑几分钟期间用户按 Ctrl+C 会被无条件盖回去。

**修法**
- `HotkeyEngine.NoteSnippetFocus()`：每个按键比对焦点控件句柄（`hwndFocus`，拿不到退回
  前台窗口），**换控件就清空片段缓冲**；词边界判据保持原样（它是产品行为，不是 bug）。
  新增回归用例「换输入框后第一次打别名就命中」「只删触发词，上一个框的字没被删」。
- 新增 `Core/Text/ClipboardLease`：进入拍快照，写操作走租约，`Dispose` 按"最后写入的内容 /
  剪贴板序号"守卫还原（期间用户或别的程序写过就放弃还原）。`TestClipboardBackup` 整段改用
  租约并删掉手写 `finally`；末尾哨兵段用 `NoteOwnWrite` 记账（只认我们自己写的那串字）。
  新增回归用例「自检不把哨兵留在用户剪贴板上」「期间用户复制的不会被自检还原覆盖」。

**验证**
- 全量 `--selftest`（先关掉运行中的主程序）：**7344 项 0 失败**。
- 文本：连续 3 轮 `Set-Clipboard` → `--selftest --only=Clipboard` → 内容原样、都不是 `selftest-copy-slot`。
- 位图：剪贴板放一张 PNG → 跑同一命令 → `ContainsImage=True`（序号守卫生效）。
- 守卫让位：`--selftest --only=Lease` 的「期间用户复制的不会被自检还原覆盖」通过。
- 别名：`--only=SnippetStream` 27 项全绿，含新的换输入框用例。

## v1.5.9.2 — 搜索框统一（带分类）、别名页三处硬伤、滚轮连发、输入法不再被软件改

**症状/问题**（用户逐条报的原文归纳）
1. 各页搜索框长得不一样，有的放大镜在框外面、有的干脆是个空盒子；也没法"先选搜哪一列再搜"。
2. 别名替换页点中任意一条，右边"编辑别名"展开之后就**关不掉**；窗口一矮，下半截字段直接被裁掉，**不能上下滚**。
3. 「全部别名」左侧的分组名是**居中**的，一列长短不一的组名对不齐，扫视很费眼。
4. 「全部别名」右上角有「从未使用」勾选和一排排序下拉（按触发词/最近使用/使用次数/自定义），多余。
5. 鼠标手势换标签：按住右键滚一格只换一次，想再换必须**松开右键重按**。
6. `input plus 不应该能够自己换输入法` —— 打完别名/插完文字之后，输入法被软件改掉了。
7. 快速上手页的「最常用的 8 个组合」是写死的：把 Q 改成"谷歌搜索"，那里还写着"打开 Qbar"。
8. 按住拖拽失效（按着触发键拖窗口，窗口不动）。
9. 平滑滚动不如原版丝滑（连滚一顿一顿的）。
10. 别名第一次输入不展开，**第二次**才成功。

**根因**
1. 没有统一控件：`HelpView` / `KeysView` / `LayersView` / `GesturesView` / `QbarSettingsView` / `ActionPickerWindow` 各画一套；搜索一律三列 OR。
2. `EditorCard` 整块是一个 `StackPanel`，既没有关闭入口，也没有 `ScrollViewer`；列表选中项只能靠点别处换，点空白不会取消 → "再也关不掉"。
3. `TextAlignment="Center"`。
4. 两个控件本来就该随需求删，排序逻辑与"只显示没用过的"随之收掉（拖拽重排改成"拖过就切自定义顺序"，能力不丢）。
5. `OnWheel` 的命中分支执行完直接 `Finish()`：`_active=false`、清轨迹、停轮询 —— 一格一笔就收尾；第二格只能走"按住某键再滚"的兜底，而右键按下已被笔画手势吞掉，`GetAsyncKeyState` 查不出真实状态，于是这一格放行给目标程序。
6. 两条路：① 打出别名前缀那一下 `ImeGuard.EnsureEnglish(前台窗口)` 异步把**用户程序的输入语言**切英文，展开后再切回来；② 展开后按一下 Shift（设置项 `RestoreImeAfterExpand`）。① 是竞态源，也是"第一次失败"的一半原因。
7. `GuideView.Refresh()` 里是 `new List<QuickKey>{ new("Q", Loc.T("打开 Qbar"), …) }` 这样的字面量。
8. `AltDragSink.HandleKey` 的触发键状态机：自动重复把已转正的按压打回长按计时；抬起分支在 `pending` 时提前 `return`，`_alt`/`_triggerHeld` 留在锁存位 → 之后每次 `BeginDrag` 的复查都失败（无声）；`CancelPendingTrigger` 还会在 `_alt` 仍立着时卸掉鼠标钩子。
9. 每来一格都把动画时间线**重置**（`_startTick=now; _from=_sent`），等于每格都把缓动曲线从零速度重新起步；取整用 `round` 且无像素余量，慢滚首帧常吐 0。
10. 回读控件文本时"缓冲不可信"被当成权威：`WM_GETTEXT` 在控制台/Electron/自绘控件里返回的不是输入行，一份**本来正确**的物理缓冲被冲成无关文本；组字路径还把"组字串已消失"一律当成"我们取消成功"，只回删 1 个前缀字符。

**修法**
- 新增 `UI/Controls/SearchField`：放大镜、清空叉、分类下拉**都在框里**，`SetCategories` 装填期间不发事件。接入别名（别名关键字/别名正文/备注）、按键映射（全部 + 动作分类）、手势、触发键与层、快捷键速查、Qbar 设置、动作选择、字体筛选、剪贴板历史。选了分类就**只搜那一列**。
- 别名编辑栏：标题行固定 + 正文 `ScrollViewer`；右上角加关闭叉，Esc 也能关（`CloseEditor()` 清选中项后走同一条收起路径）；每次打开滚回顶部。
- 分组名 `TextAlignment="Left"` + 左内边距。
- 删 `UnusedOnlyBox` / `SortBox` / 「清理未使用」按钮与对应代码；列表默认按触发词，**手动拖动重排后自动切自定义顺序**（`_customOrder`）。
- 滚轮：新增 `WheelGestureSession` 纯状态机（连滚连发的语义集中在一处，可脱机自检）。命中后不 `Finish`，改为 `EnterWheelMode`（清轨迹、停轮询、续命看门狗）；抬起才收尾，且不补发右键；没绑的方向不吞这一格。
- 输入法：`ImeGuard` 只剩只读探针（`IsComposing` / `EnglishLayout`），删掉 `SwitchTo`/`EnsureEnglish`/`EnsureComposing`/`Restore`/`ForceNativeMode` 与别名的切布局、切回、"补 Shift"三处调用；`RestoreImeAfterExpand` 保留字段读旧配置，**不再有执行路径**，界面上的勾选也删掉。
- 快速上手：新增 `Core/Actions/QuickKeyHints` 纯函数（改过的优先 → 使用次数 → 常用动作表 → 修饰键少 → 键盘顺序），`GuideView` 在 `Loaded` / 可见性变化 / 设置变更时重建，键帽取真实触发键。
- 按住拖拽：长按计时只在 `!_triggerPending && !_alt` 时开；抬起时**一定**放掉 `_alt`/`_triggerHeld`；`CancelPendingTrigger` 不再无条件卸鼠标钩子。
- 平滑滚动：每格单开一段动画并叠加（`ScrollPulse`）、`ceil` 取整 + 首帧补 1px + 末帧补齐、像素余量进位、一次性定时器 + 绝对节拍自校正（动画期间 `timeBeginPeriod(1)`）、加速改无状态比例式，对齐 `_归档/SmoothScroll` 的曲线与参数。
- 别名首击：`ApplyMirror` 不再把"缓冲不可信"当权威（除中文触发词），改走后缀校验；组字回删数交给纯函数 `DecideComposingDeletes`（真取消→只删前缀；组字串自行消失=已提交→按触发词长度删）。
- 顺手：`SelfTest.Ui` 的 `BindingSearchBox` 断言改为断言新控件；补 `TestAliasListSearch` / `TestGuideQuickKeys` / `TestGestureWheelSession` / `TestAliasListSearch` 等用例；en-US 补 14 条新文案。

**验证**
- `dotnet build`：0 警告 0 错误。
- `--selftest` 全量：7342 通过 / 2 失败，失败两条都在文件索引（`索引：校准…`/`统计可读`，`PermissionDenied` 写 `.idx`）；`--selftest --only=QbarIndex` 单跑 116 项**全绿**，属既有 tantivy 迁移的用例间状态耦合，与本版改动无关。
- `--render` 全页出图核对：别名页搜索框分类/分组左对齐/编辑栏关闭与滚动、手势页搜索行、快速上手 8 格跟随绑定。
- 手工验（需真机）：按住右键连滚 N 格换 N 次标签；按住触发键拖窗口；`%APPDATA%\HoldDrag\holddrag.log` 每次应为「按住→接管→拖动结束→已松开」四行。

## v1.5.8.2 — 包从 37.7 MiB 收到 12.7 MiB，重新支持 Windows 10（1809+）

**症状/问题**
1. 1.5.8.1 的单文件包 37.7 MiB，比 1.5.8 的 8.1 MiB 大了 4.6 倍。
2. 安装包只认 Windows 11（22000+），Windows 10 用户装不上。

**根因**
包多出来的 25.7 MiB 是 `Microsoft.Windows.SDK.NET.dll`（25,717,792 字节）+ `WinRT.Runtime.dll`
（528,944 字节）—— C#/WinRT 的 **Windows SDK 托管投影**，来自 NuGet 包
`microsoft.windows.sdk.net.ref`。它**不在 Windows 里、也不在任何 .NET 共享框架里**（三个共享框架
与 System32/SysWOW64 都没有），只因为目标框架写了平台版本 `net10.0-windows10.0.22000.0`，
SDK 就把它引用进来并随包发布。而本程序一行 WinRT 类型都没用（界面是 WPF、系统能力是 P/Invoke）。
"只支持 Win11"这个约束本身也来自同一个 TFM（`SupportedOSPlatformVersion=10.0.22000.0`）。

**修法**
- `TargetFramework` 改回 **`net10.0-windows`**（不带平台版本）→ 不再引用 WinRT 投影；
  `SupportedOSPlatformVersion` 随之删掉（它不能高于 TargetPlatformVersion=7.0，否则 NETSDK1135）。
- "最低系统版本"改成**运行期检查**：`App.EnsureSupportedOs()` —— Windows 10 1809（build 17763）
  起；太旧的系统弹一句人话（中英双语 + 当前版本号）再退出，而不是崩在某个 P/Invoke 里。
- `tools/release.ps1` / `.github/workflows/*` / docs 的形态名与命令同步（`win-x64`、`net10.0-windows`）。

**验证**
- `dotnet publish` 单文件：**13,289,146 字节 = 12.7 MiB**（原 39,541,130 = 37.7 MiB），FileVersion 1.5.8.2。
- 发布版 exe 实跑：`--index-status` 676k 条 / schema=2 / 40k 条每秒；`--selftest --only=Qbar` 全绿。
- **Windows 10 上未实测**（本机只有 Win11）：最低版本走的是运行期分支，代码里所有 Win11 专属
  DWM 属性（圆角 33、backdrop 38 等）本来就以 `DwmSetWindowAttribute(...) == 0` 判成功、失败即忽略，
  Win10 上会退化成直角无背景材质 —— 这是设计内的降级，不是崩溃路径。
## v1.5.8.1 — 文件索引 13 项缺陷（F0～F12）

> 本版同时包含其下的「索引内核从 Everything 换成进程内 tantivy」那次改造 —— 它此前只在开发线上，
> 没有单独发过版。也就是：从 1.5.8 升到本版会一次性拿到新索引内核 + 下面这 13 项修复。

**症状**
1. 索引跑过 6 小时校准之后，同一个文件在结果里出现两遍，索引体积一路涨。
2. 索引目录被杀软删掉一个段文件后，程序永久停在"索引打开失败"，只能手删目录。
3. 程序没运行时新建/删除的文件，最快要等 6 小时才搜得到。
4. `size:>0` 搜不到小于 1 KB 的文件。
5. 含 `\b`/环视的正则几乎搜不到东西。
6. 侧栏分面只统计当前这一页，和"库里有几个"对不上。

**根因**
1. 校准只 `AddDocs` 不删旧条目；tantivy 是 append-only，同一路径就是两条文档。
2. `ipidx_open` 失败只置状态就 return，没有自愈。
3. 实时增量只有 `ReadDirectoryChangesW`，进程不在时没有任何机制覆盖。
4. `size` 在 C# 侧 `/1024`→`*1024` 往返，1~1023 字节被抹成 0。
5. 正则自动机编不出来时只取"最长的一段字面量"预筛，窗口过窄。
6. 分面按 `outcome.Hits`（本页 40 条）统计。

**修法**
1. 写入收敛成 `ApplyUpsert` / `ApplyDelete` 两个入口：去重 → **同一次锁内** delete + add + commit；
   校准、watcher、整根重扫、快照 diff 全部走它们（D66）。
2. 只在 `-4`/`-7` 时清空重建，`-6`（多半是别的进程占着）直接报错；留痕到 `--index-status`（D70 家族）。
3. `dirstamps.json` 目录快照 + 启动 diff（只看 mtime、一次并行遍历、0.9 s / 5 万条）；
   缺失目录→整根重扫，新目录→该目录一层（D70）。
4. 大小谓词改按**精确字节**比较，KB 字段只留给界面显示（F4）。
5. `literal_fragments` 取全部 ≥2 字符的字面量片段，全部以 MUST 下推（D59 的延伸）。
6. 索引侧 `MultiCollector` 一次收 `extfacet` / `typefacet` / mtime 直方图，侧栏文案改「全部：」（D69）。

**顺带修的**
- commit 失败后**重开索引**再重放这一批（坏掉的 writer 重试会"成功"却写出空索引，D71）。
- 写入线程 1 → 4、全量批 5000 → 20000：建索引 23.3 s → 16.6 s、29k → 42.7k 条/秒（D72）。
- `--selftest` 的"按住拖拽"几何断言按层拆开（解算层硬断言 + 落地层轮询，D74）。
- 缺 `ipidx.dll` 时弹一次性 Toast 说明原因（D75）。

**验证**
- `cargo test` 54 项全绿；`dotnet build -c Release` 0 error 0 warning。
- `--selftest` **7203 项 0 失败**；`--selftest --only=HoldDrag` 连跑 3 次 181/181。
- `--index-status --rebuild --increment-check`：676,594 条 / 233.9 MB / 42,668 条/秒 /
  p50 9.3 ms · p95 23.7 ms / 增量 1425 ms · 220 ms。
- `--qbar-bench`：p95 19.2 ms、均值 8.12 ms、单条中位最大 21.4 ms。
- golden 对照：缺失 657 / 新增 697（历史值 656，差异来自磁盘内容变化）。
- 手工：删掉一个 `.term` 后 `--index-status` 自动恢复；把 `ipidx.dll` 改名后状态行写明原因。
## v1.6.0 — 索引内核从 Everything 换成 tantivy（该版未发布；系统要求见顶部 v1.5.8.2）

> 本版同时包含其下的「索引内核从 Everything 换成进程内 tantivy」那次改造 —— 它此前只在开发线上，
> 没有单独发过版。也就是：从 1.5.8 升到本版会一次性拿到新索引内核 + 下面这 13 项修复。

**症状**：文件搜索时好时坏，且坏的时候没有任何可判断的信息 —— 界面只是"没有结果"。用户机器上没装那个外部索引程序、内置那份被杀软拦掉、或者它的索引服务没起来，文件搜索就整个消失；用户分不清是"真没有这个文件"还是"索引根本没在工作"。另外中文文件名只能靠字节子串匹配，拼音、子串连续性、目录分面这些都得自己再补一套。

**根因**：索引与检索整块挂在进程外的第三方程序上（进程内 SDK 封装 + 内置客户端便携形态）。它的索引什么时候建好、覆盖了哪些目录，全是那个程序说了算；本程序只能"问它要"，拿不到就降级到一个覆盖面小一个量级的内存快照 —— 而两条路的覆盖面差一个量级这件事，界面上一句话都没说。

**修法**：
- 索引搬进本进程：新增 `src/ipidx`（Rust cdylib，vendored tantivy 0.27），schema 覆盖 `path`/`name`/`name_raw`/`dir`/`dirfacet`/`ext`/`isdir`/`size`/`mtime`/`depth`/`pinyin`/`pinyin_initials`；C# 侧用 P/Invoke 调用，跨边界一律 UTF-8 + 显式长度，每个导出函数都 `catch_unwind`。
- 中文/英文子串用 2-gram AND（tantivy 的 NgramTokenizer 把 position 全置 0，PhraseQuery 恒 0 命中，spike 里实测过）；正则剥掉外层锚点当超集预筛，锚定语义由 C# 的真正则复核。
- 谓词全部下推（ext/size/date/path/isdir/glob/regex），不再"先取 2000 再在 C# 里筛"；最终打分与排序仍然只有 `QbarNameScore` 一份实现。
- 增量：每卷一个 `ReadDirectoryChangesW`（64 KB 缓冲、250 ms 去抖），溢出/句柄失效 → 该根整棵重扫；根目录打不开时退化为 30 秒 mtime 轮询；每 6 小时校准一次。
- 崩溃恢复：`state.json` 记根列表与完成进度，异常退出后只重建未完成部分。
- 设置迁移：旧的两个布尔字段映射成新的 `Backend` 枚举（读一次就清掉，写回时不再出现）。
- `--everything-status` → `--index-status`（条数/体积/构建分段/watcher/查询 p50-p95）；设置页的"索引与后端"卡片改成同一份状态，按钮从"启动外部程序"改成"重建索引"。
- 删掉全部外部依赖：SDK 封装、内置客户端释放、引导器、三个 `.gz` 资源、打包脚本，以及那条"降级到内存快照"的路。索引没就绪时明确提示，不静默换源。
- 只留 `net10.0-windows10.0.22000.0` / `win-x64` 一个形态，删掉 net7 专线与 `app-win7.manifest`。**（v1.5.8.2 已把这条撤销：TFM 改回不带平台版本的 `net10.0-windows`，重新支持 Windows 10 1809+；原因是要甩掉 25.7 MB 的 WinRT 投影，见顶部 v1.5.8.2。）**

**验证**：`dotnet build -c Release` 0 error 0 新警告；`cargo test` 45 项全绿（18 单元 + 27 夹具）；`--selftest` **7086 项全过**（新增约 70 项索引用例：中文子串/拼音首字母与全拼/正则/谓词组合/取反/目录 vs 文件/glob/排序/未就绪行为）；`--index-status` 在本机 68 万条上：建索引 30 秒、索引体积 207 MB、查询 p50 7.6 ms / p95 12.4 ms；golden 对照 24 条查询无"索引根范围内"的召回缺失。
## v1.5.8 — 附加菜单最上面那条空白收掉了

> 本版同时包含其下的「索引内核从 Everything 换成进程内 tantivy」那次改造 —— 它此前只在开发线上，
> 没有单独发过版。也就是：从 1.5.8 升到本版会一次性拿到新索引内核 + 下面这 13 项修复。

**症状**：中键附加菜单弹出来，卡片顶部（收藏星标那一条）比一整行还高；星标孤零零挂在右上角，上面和下面都是白的。有标题的手势菜单没有这个问题。

**根因**：没有标题时 `HeaderRow` 里只剩右上角那颗星标，但这一行还带着 4 DIP 外边距、按钮按 24×24 排版，卡片内边距又是 6 —— 卡片顶到第一行之间被撑到 **36 DIP**（1 边框 + 6 内边距 + 4 外边距 + 24 按钮 + 1 行距），比一行（31 DIP）还高。星标字形只有 12，按钮里那圈空白也跟着算进了菜单高度。

**修法**：没有标题时把 `HeaderRow` 外边距收成 0、星标按钮改 18×18、卡片内边距改 `6,4,6,4` —— 顶部留白 **36 → 24 DIP**，整个菜单矮 14 DIP；星标仍贴右上角、仍在圆角以内（18 的按钮 + 6 的内边距，悬停底色不会溢出圆角）。

**验证**：`--render` 离屏截图对比（`attach-menu.png` 窗口高 159.5 → 145.5 DIP）；带标题的手势菜单截图逐像素未变；`--selftest` 7055 项全过。
## v1.5.3 — 手势未命中后再起手，上一笔不再闪一下

> 本版同时包含其下的「索引内核从 Everything 换成进程内 tantivy」那次改造 —— 它此前只在开发线上，
> 没有单独发过版。也就是：从 1.5.8 升到本版会一次性拿到新索引内核 + 下面这 13 项修复。

**症状**：画一笔手势、没命中任何规则，松手后紧接着再画一笔 —— 起手那一瞬先闪出**上一笔的轨迹**，随后才被新的一笔盖掉。命中的手势没有这个现象。

**根因**：轨迹覆盖层是 `AllowsTransparency=true` 的 WPF 分层窗口，整窗位图只在**窗口可见**时才提交给系统。未命中的一笔走 `HideOverlay(0)` → `Clear()` + `Hide()` 在同一个 dispatcher 回调里，清空后的那一帧永远没机会上屏，窗口表面留着的还是上一笔；下一次 `Show()` 先把旧位图贴出来，新的一帧要等渲染线程，而新一笔要攒够 2 个采样点才画得出线 —— 旧轨迹就一直挂到光标走出 20px 左右。

命中的那一笔看不到，是因为窗口陪着名称框淡出 100~500ms，空画布早就提交上去了。WGestures 2 没有这个问题：它的轨迹窗从不隐藏（`B/X.cs` 的窗口一建好就加 `WS_VISIBLE`，结束时 `A/T.cs:115-119` 只把位图刷成透明）。

**修法**：
- 覆盖层新增 `HideWhenBlank()`：先清空、等两帧把"空画布"真正提交上屏，再 `Hide()`；这两帧里若又起手或来了新内容，`CancelPendingHide()` 直接作废（渲染回调不来时 160ms 兜底）。`HideOverlay` / `OnLinger` / `OnFadeDone` / 看门狗统一走它。
- `ShowPassive()` 从隐藏状态出来时强制重绘一次，让新的一帧尽快覆盖旧表面。
- 看门狗不再 100ms 一刀：热角 / 贴边 / 滚轮手势的名字、"手势太频繁"提示、起始超时红点各按自己排的时间停留（红点 1.5 秒），到点才允许兜底清理。
- 延迟收起定时器改在界面线程创建：以前是懒建，可能建在钩子线程的 `Dispatcher` 上（那里只有一个 `GetMessage` 循环），定时器永远不响。
- 名称框 160ms 的"再顶一次"只在窗口可见时才顶，并复用同一个定时器 —— 以前窗口已经收起时它会再 `Show()` 一次，名字闪两下。
- `Dispose` 补停覆盖层看门狗；覆盖层尺寸每笔起手对齐虚拟屏（按物理像素 ÷ 窗口 DPI），换分辨率 / 插拔显示器 / 混合 DPI 下不再裁掉轨迹；`ToCanvas` 改用窗口自己的 `Left/Top` 归一化。

**验证**：
- `--gesture-overlay-diag` 新增场景 ④（后台线程高频采屏，专抓 1~2 帧的闪现）：旧写法再显示后峰值 **1766 像素**，新写法 **0 像素**。
- `--selftest` **7055 项全过**（Debug 与 Release 单文件发布各跑一遍）。
## v1.5.2 — 火绒把编译中间产物判成 Trojan/Bladabindi 的误报（内嵌可执行体改压缩）

> 本版同时包含其下的「索引内核从 Everything 换成进程内 tantivy」那次改造 —— 它此前只在开发线上，
> 没有单独发过版。也就是：从 1.5.8 升到本版会一次性拿到新索引内核 + 下面这 13 项修复。

**症状**：编译时火绒报 `src\InputPlus\obj\Release\net10.0-windows\win-x64\InputPlus.dll`
是 `Trojan/Bladabindi.c`（病毒ID `3AA5B68CC265BEFE`，操作进程 `VBCSCompiler.exe`），
"已处理，删除文件" —— 中间产物被吃掉，编译直接断掉。

**为什么会被判**：`InputPlus.dll` 里以 EmbeddedResource 塞了三份**完整的 PE**：
`Everything.exe`（voidtools 客户端，2.2 MB）、`Everything64.dll`、`Everything32.dll`。
"托管程序里夹带可执行体"是所有通用 .NET 引擎的头号特征；而这个程序本身又带着
键盘钩子 / 截屏 / 剪贴板 / 开机自启 / 句柄枚举，凑齐了一份 RAT 画像。
改之前程序集里 `PE\0\0` 出现 **11** 次，改完只剩 1 次（随机字节巧合）。

**修法**：
- 三份二进制先压成 `.gz` 再内嵌（`tools/pack-everything.ps1` 负责生成/重打包），
  程序集里不再有可识别的 PE 头；运行期由 `EverythingBundle` 解压释放。
- 释放判据从"文件大小相等"换成数据目录里的 `.bundle` 戳记
  （程序集版本 + 三份资源长度），升级或重新打包都会自动重解。
- 程序集 8.37 MB → 7.47 MB。实测 `--everything-status`：内置客户端已释放、
  SDK 可用、`ext:exe` 查询 7.7 ms 命中（索引 11082 条）。

**还得你做一步**（签名误报最终只能靠白名单/上报解决，代码改不掉别人的规则）：
- 火绒主界面 → 设置 → **信任区** → 添加目录：仓库根（含 `obj` / `bin`）与安装目录
  `D:\software\myself`。否则每次编译的中间产物仍可能被实时防护吃掉。
- 顺手把这份文件上报误报（火绒客户端「反馈」或官网误报上报），附哈希 + 版本 +
  一句"这是键鼠增强工具，键盘钩子/截屏是功能本身"。

## v1.5.1 — 重启电脑后手势全灭的根因（注入熔断不再永久）；附加菜单设置里那个下拉跟回皮肤

### ① 重启后手势一条都不触发 —— 一次瞬时失败把整个会话废掉了

> 本版同时包含其下的「索引内核从 Everything 换成进程内 tantivy」那次改造 —— 它此前只在开发线上，
> 没有单独发过版。也就是：从 1.5.8 升到本版会一次性拿到新索引内核 + 下面这 13 项修复。

**症状**：重启电脑后，鼠标手势（右键划、中键划）全都不出轨迹、不执行；中键的附加菜单照常，
但手势怎么划都没反应。重启软件才好。

**根因**：`InputSender.InjectionBlocked` 是 `{ get; private set; }` —— **一置真就永久**。
它本来只是"这台机器补发不出去 → 别吞用户的点击"的 fail-open 保护，但开机那阵子
（启动静默期 / UAC 安全桌面 / 提权程序抢前台）一次瞬时失败就能把它置真，此后
`OnButton` 每一颗鼠标键都在开笔之前 `return false`。现场日志（2026-11-23 09:45:36 起，
同一开机周期内 8 次）：

```
-> 补发熔断中：按下原样放行
```

**修法**：
- 熔断改成**限时 + 逐次加长**：15s → 30s → 60s → … 封顶 5 分钟，到点自动重试；
- 补发**真的**回到钩子就立刻 `ClearInjectionBlocked` 并把连击清零（自愈的那一半）；
- 开机后 **20 秒内**补发没回来不计失败（那几秒前台还在抖，算进去只会误判）；
- 这三件事都写进明文诊断日志（`%TEMP%\inputplus-attach-diag.log`），下次一眼能看出来。

### ② 「打开文件所在位置」右边那个下拉不跟皮肤

`QbarSettingsView` 里 `RevealModeBox` 漏了 `Style="{StaticResource ComboBox.Base}"`，
渲染成 WPF 默认的灰白 3D 下拉（本页其它下拉都有皮肤；主题里也**没有**隐式 ComboBox 样式）。
补上即可，`ComboBox.Base` 自带 36 高、主题配色与圆角。

自检 7050 项全过（新增 2 条：熔断置真 / 成功即解除）。

## v1.5 — 中键手势在 WPS / 浏览器 / Electron 里恢复；并接上 WPS / Office 的「最近文件」

### ① 中键手势不再被"附加菜单范围"掐掉

> 本版同时包含其下的「索引内核从 Everything 换成进程内 tantivy」那次改造 —— 它此前只在开发线上，
> 没有单独发过版。也就是：从 1.5.8 升到本版会一次性拿到新索引内核 + 下面这 13 项修复。

**症状**：同一个中键手势，在桌面和资源管理器里能画出来，切到 WPS、Edge（以及任何
Electron 程序，例如 DeepSeekRuntime 客户端）就完全没有反应 —— 轨迹不出现、动作不执行，
中键被还原成目标程序自己的原生行为。

**根因（现场日志已确认）**：v1.5.0 把「附加菜单的作用范围」当成了「中键归不归我们」。
`GestureService.OnButton` 里有一句

```
if (down && !injected && IsMenuButton(vk) && !MiddleMenuInScope()) return false;
```

它排在**手势引擎之前**：只要指针下不是桌面 / 资源管理器 / 文件对话框，中键的按下就被原样放行，
`Candidates` 根本没跑过。`%TEMP%\inputplus-attach-diag.log` 里成串的
`arm: vk=0x04 hasGesture=True` 紧跟 `-> 不在附加菜单的范围里：中键原样放行`
就是这一句（`hasGesture=True` 说明手势其实配着，只是轮不到它）。
内置手势库里本来就有中键手势（上一曲 / 下一曲 / Edge 的「搜索书签、历史记录」等），
所以出厂状态下这些手势在浏览器里一直是死的。

**修法**：
- 决策表 `MiddleMenuPolicy.Decide`：`InScope` 下移到"没配手势"那条路上；
  **配了中键手势时，按下在任何窗口都交给手势**，`InScope` 只决定"松手没成笔时弹不弹菜单"。
- 删掉 `OnButton` 里那句提前放行（连带 `MiddleMenuInScope` 的说明改成"只决定菜单"）。
- 单击 / 滑动仍然按 `MinMove` 分开：成笔 = 手势；没成笔 = 范围内弹菜单、范围外补发原生中键。
- 一并修掉三条"吞了却不还"的收尾（它们对中键一直是直接跳过补发）：
  起始超时（慢按）、划动太多、抬起丢失 —— 现在只要菜单没接手，就一定补发一次原生中键；
  补发统一走 `QueueReplayTap`（静默期 + 线程池 + 补发自检）。
- 被配成附加菜单键的侧键（`MiddleMenuMouseButtons` 里选了侧键 1/2）也一并恢复：
  它们的按下同样不再被范围掐掉。

自检 7040 项全过（新增 3 条：范围外 + 配了手势 → 按下交给手势；范围外没成笔 → 不弹菜单；
范围外 + 没配手势 → 原样放行）。

### ② 接上 WPS / Office 自己的「最近文件」，并承认"本地副本已经没了"这种情况

**背景**：上一个版本在 WPS 里能认出文件了，但认到的是云缓存副本。这一版补上最后一环。

**① 识别链新增一级：WPS / Office 的最近文件（注册表）。**
- `HKCU\Software\Kingsoft\Office\6.0\<app>\RecentFiles\files\<n>\path`
- `HKCU\Software\Microsoft\Office\<ver>\<app>\File MRU`（值形如 `[F…][T…][O…]*C:\a\b.docx`）
按窗口标题里的文件名精确匹配，**并且要求文件现在还在**。实测本机 WPS 12.1 的注册表里
就能读到 `徒手健身动作全解….xlsx` 的真实路径。
- 新增诊断：`InputPlus.exe --office-recent <文件名>` —— 一条命令分清
  "WPS 没记这个文件" 还是 "记了但我们没读出来"。

**② 反过来也确认了一件事：那个 xlsx 的本地原文件已经不存在了。**
它的注册表路径是 `C:\Users\…\default-workspace\徒手健身动作全解_胸腿臂….xlsx`，
`Test-Path` 为 False（删了或挪走了）。所以现在给的是 `…\cachedata\<hash>\…xlsx`
这份 WPS 自己维护的本地工作副本，并明确标注「这是 WPS 云文档的本地缓存副本，原文件不在本机」。
这不是识别失败，是这台机器上确实只有这一份。

**③ 上一版的两处修复保留**：桌面锚点按指针取、动作入口的第二道门、手动选择框的初始目录。

自检 7042 项全过（新增：Office MRU 解析 4 条）。

### ③ 「打开文件所在位置」没有文件时是灰的（不再弹"选择要定位的文件"）

> 本版同时包含其下的「索引内核从 Everything 换成进程内 tantivy」那次改造 —— 它此前只在开发线上，
> 没有单独发过版。也就是：从 1.5.8 升到本版会一次性拿到新索引内核 + 下面这 13 项修复。

**症状**：在 DeepSeekRuntime（Electron 程序）里唤出附加菜单 →「打开文件所在位置」是亮的 →
点下去弹出「选择要定位的文件」，让用户自己去找一个文件。

**根因**：`Enabled = fg.Actionable`，而 `Actionable` 只回答"前台不是桌面 / 资源管理器"。
Electron / 浏览器进程的句柄表里根本没有用户文件，现场 trace 写得清清楚楚：

```
menu: anchor=0x4923FC proc=deepseek harness.exe class=Chrome_WidgetWin_1 actionable=True fromKeyboard=True
reveal: 识别失败 outcome=NoCandidate why=没找到 DeepSeekRuntime.exe 打开的文件（98 个文件句柄） → 手动选择
```

于是这一条永远亮着；识别失败后 `RevealFallbackToManual` 又"贴心"地弹了个文件对话框。

**修法**：
- 菜单条目：**只有已经认出文件才点亮**（`Enabled = actionable && FileName.Length > 0`）。
  预热（识别）失败也要把结论送回菜单 —— 以前那句 `if (file == null) return;` 让失败
  根本没机会把它刷成灰的。
- 行的灰/亮改绑 `GestureMenuEntry.IsEnabled`（带通知）：绑普通属性 `Item.Enabled` 刷不动
  已经上屏的菜单；`SetEnabled` 同时改 `Item.Enabled`，键盘那一路仍由 `Accept` 兜住。
- 动作层：识别不到只给一句「这里没有正在打开的文件」，**删掉**手动选文件那条兜底 ——
  以后再也不会出现"我点了一下，它让我自己找个文件"。
- 桌面 / 资源管理器 / 任务栏照旧是灰的（那条判据没动）。

真机验证（DeepSeekRuntime 窗口里唤出菜单）：行是灰的（40% 透明）、第二行「前台没有打开文件」；
点那一行**什么都不会发生**（没有 `#32770`、没有新的 `reveal:` 日志）。

自检 7048 项全过（新增 6 条：没认出文件→灰、第二行「识别中…」、认出后亮、第二行文件名、
桌面/资源管理器→灰、第二行「前台没有打开文件」）。

## v1.5.0 — 附加菜单会收藏了；中键扩到资源管理器与文件对话框

## v1.5.4 — 桌面上点中键不该出现"打开文件所在位置"，更不该弹出选文件框

> 本版同时包含其下的「索引内核从 Everything 换成进程内 tantivy」那次改造 —— 它此前只在开发线上，
> 没有单独发过版。也就是：从 1.5.8 升到本版会一次性拿到新索引内核 + 下面这 13 项修复。

**症状**：在桌面空白处点中键 → 菜单里「打开文件所在位置」是**亮的** → 点下去弹出
「选择要定位的文件」，默认目录还停在 `D:\software\eudic`（另一个程序的安装目录）。

**根因（两个叠在一起）**：
1. 中键这一下被我们自己的钩子吞掉了，**桌面窗口根本没被激活**，
   `GetForegroundWindow()` 还停在上一个程序（欧路词典）上；
   于是可用性判定拿的是"上一个程序"的类名 → `eudic.exe` 不是桌面 → 条目没有置灰。
2. 动作真的跑起来后，扫的是那个程序，找不到文件 → 走到"请手动选一个"，
   而手动框没给初始目录，用的是 shell 记的上次目录 —— 正好是 `D:\software\eudic`。

**修法**：
- 鼠标唤出的锚点改成**指针底下那个窗口**（`ForegroundFiles.ChooseAnchor`，纯函数 + 3 条自检）；
  键盘唤出仍用前台窗口（指针常在任务栏角落，按指针取反而错）。
- 两个动作入口都加了第二道门 `AnchorCanHoldFile()`：锚点是桌面/资源管理器/任务栏时直接拒绝并提示
  「这里没有正在打开的文件」—— 就算菜单条目因为别的原因没置灰，也不会再扫别人、再弹框。
- 手动选择框固定初始目录 = 上次挑过的地方 → 桌面（`InitialDirectory` + `RestoreDirectory`），
  不再继承 shell 里那个莫名其妙的"上次目录"。

自检 7032 项全过（新增：锚点选择 3 条、可用性判定 4 条）。

## v1.5.3 — 修 WPS 里的两处：星标空白表单、以及"打开位置"落到程序目录

**① 星标在 WPS 里弹出空白表单（"没认出这次是在哪里点的收藏"）。**
根因是执行顺序：菜单一关，锚点被同步清掉；而星标的收藏对话框是 `BeginInvoke` **排队**弹的，
轮到它时锚点已经是 0，重建上下文只能失败。现在把"读锚点 / 发起识别"提到调用线程上先做完，
并且上下文为空时用锚点窗口重建（`FavoriteTarget.EnsureUsable`，自检 3 条钉住）。
结果：WPS 里点星标现在会显示「文件 · wps」+ 这个文件。

**② WPS 的文档句柄不在窗口进程里，而且它手里只有云缓存副本。**
实测（本机 WPS 12.1 + `徒手健身动作全解…xlsx`）：窗口进程 `wps.exe` 的 89 个文件句柄里没有它，
真正的句柄在子进程 `et.exe`，指向 `…\WPS Cloud Files\.362964933\cachedata\<hash>\xxx.xlsx`；
那个 xlsx 在 C:/D: 全盘按名字搜过，**本地根本没有原文件**（WPS 云文档）。
- 认亲规则从"exe 名相似"扩成**同安装目录**：`wps.exe` / `et.exe` / `wpp.exe` / `wpspdf.exe`
  名字完全不同，但都在 office6 下 —— 只按名字认亲会漏掉真正持有文档的那个；
- 缓存副本现在作为**最后一级**兜底：拿它而不是拿"程序安装目录"，并且明确告诉用户
  「这是 WPS 云文档的本地缓存副本，原文件不在本机」（对话框状态行 + 提示条各一处）；
- 缓存目录里的 `~$` 锁文件照旧排除（否则打开的是"锁"不是文档）。

**③ 识别失败时的退路不再是"打开程序所在目录"。** 那一版把 WPS 送到了
`D:\software\WPS Office\…\office6`，与用户的文件毫无关系。现在退到"请手动选一个文件"，
有缓存副本时优先用它。

自检 7025 项全过（新增：空上下文兜底 3 条、同族按目录 1 组、缓存锁文件过滤）。

## v1.5.2 — 收藏按钮的判定顺序按用户口径钉死；打开位置不再把人带到程序目录

真机试出来的三个问题，这一版全修了。

**① 收藏按钮（右上角那颗星）现在是一条明确的判定链：网址 > 文件夹 > 文件 > 程序。**
- 浏览器里打开着网页 → 收**网址**；
- 资源管理器 / 文件对话框 / 桌面 → 收**当前文件夹**；
- 正在某个程序里打开着一个文件（WPS、记事本、播放器…）→ 收**这个文件**
  （目标 = 完整路径、备注 = 文件名、关键字按文件名规则推）；
- 以上都不是 → 收**这个程序**。
这条顺序做成了一个纯函数（`FavoriteResolver.PreferFile`），自检逐条钉住，
以后谁想调顺序都得先改那 8 条断言。

**② 附加菜单里不再单列「收藏当前文件」。** 它已经并进星标了，同一个功能摆两处，
用户还得先犹豫点哪个。菜单最上面只剩「打开文件所在位置」。

**③ 「打开文件所在位置」不再打开程序自己的目录。**
真机上 WPS 打开一个 xlsx 时，路径既不在句柄里（它手里只有 `…\cachedata\<hash>\` 的云缓存副本）、
也不在命令行里（从开始菜单启动的），于是旧逻辑"退一步打开程序所在目录"把用户带到了
`D:\software\WPS Office\…\office6` —— 与他的文件毫无关系。现在改成：
**说"没找到" + 直接弹文件对话框让他挑一个，再定位那个**。宁可说找不到，也不送到一个错的目录。

**④ 识别链补了两级，真机命中率明显变好：**
- **同族进程**：WPS 的文档句柄在子进程 `et.exe` / `wpspdf.exe` 里，浏览器渲染也是子进程；
  只盯前台窗口那个 PID 会一无所获。现在按 exe 名认亲（`wps` / `wpspdf` / `wpscloudsvr` 一家），
  子进程优先，最多 6 个，仍在 800ms 预算内。
- **窗口标题 → 最近文档**：浏览器里打开**本地 PDF** 时既没有句柄也没有命令行路径，
  但标题里那个文件名是准的 —— 到 `%APPDATA%\Microsoft\Windows\Recent` 里按文件名精确匹配
  `.lnk`（用仓库里现成的 ShellLinkReader 解目标），命中即用。实测把
  `2026年暑期教师研修结业证书-子.pdf - 个人 - Microsoft Edge` 还原成了
  `D:\Downloads\2026年暑期教师研修结业证书-子.pdf`。
- **云缓存/浏览器缓存路径一律不算**（`cachedata`、`INetCache`、`Temporary Internet Files`）：
  名字对得上但位置不是用户心里那个，收了它只会更困惑。

自检 7020 项全过（新增：优先级 8 条、文件草稿 4 条、同族/缓存/标题 10 条、锚点与缓存 6 条）。

## v1.5.1 — 附加菜单多了两条：收藏「当前打开的文件」、直接定位它

上一次那颗星标解决的是"把眼前这个网址/文件夹收起来"。这一版补上另一半：
**用户在别的程序里打开着一个文件，想把它收进 Qbar，或者想知道它到底在哪。**

**① 附加菜单最上面多了两条入口**：`收藏当前文件`、`打开文件所在位置`，编号快选 1 / 2。
- 收藏：路径 = 完整路径、备注 = 文件名、关键字按下面那套规则自动生成，**没有二次确认**。
  已经收藏过的再点一次不会多出一条，只把使用次数 +1 并把光标定位到那一条。
- 打开位置：默认**打开父文件夹并选中这个文件**（不是只开一个空目录 —— 用户要的是"它在哪"）。
  设置 → 附加菜单里有「打开并选中文件 / 只打开文件夹」两种行为。
- 前台是资源管理器 / 桌面 / 任务栏时这两条是**灰的**：那不是在"某个程序打开了文件"。

**①b 右上角那颗星也变宽了一点，但原来的用法一点没变。** 点星标照旧弹「收藏到 Qbar」：
网页给网址、资源管理器给目录、别处给程序 —— 和 v1.5.0 完全一样。
只是当那个程序**手里正开着一个文件**时，对话框顶部会多一条
「它正在打开：季度总结.pptx」+「收藏这个文件」；点它就走第一颗入口那条落地路径
（去重、次数、提示、定位全一样），不点就还是收藏原来那个目标。
识别不到（浏览器、桌面、提权窗口）时这一条**根本不出现** —— 不写"没找到"，
免得用户以为星标坏了。

**② 怎么认出"它打开的是哪个文件"**：从前台窗口拿到 PID，对这个进程做一次
`NtQueryInformationProcess(ProcessHandleInformation)` 的句柄快照，只对 File 类型的句柄
`DuplicateHandle → GetFileType → NtQueryObject` 取名，把 NT 设备路径换成盘符，
再按"目录 / 运行时 dll / 锁文件 / 0 字节"过滤，最后按
「窗口标题里出现的文件名 > 写得更晚 > 不在系统目录 > 白名单顺序」挑一个。
- **不用 SystemHandleInformation**：Win11 24H2 起非管理员调用直接 ACCESS_DENIED。
- 认不到就退两步：进程命令行里的路径 → 这个程序上次认出来的文件 → 提示 + 手动选文件。
- 全程后台 + 800ms 预算；浏览器这类几千句柄的进程到点收工，绝不卡界面。

**③ 关键字规则**（文件名 → 2~4 个字符，纯函数，自检逐条钉住）：
英文多词取首字母、单词取前 3 个字母、中文取拼音首字母（最多 4）、中英混合合并后截 4；
纯数字 token 跳过（`2024`）、版本词跳过（`版`）、全是数字给首 2 位、无可用字符给 `file`。
撞车时先扩成 4 个字母（`rep` → `repo`），还撞再追加数字（`rep2`）。
中文拼音用的是仓库里已有的 TinyPinyin，**没有**引 `Microsoft.VisualBasic`（单文件裁剪会炸）。

**④ 提权也能用**：InputPlus 以管理员运行时，`OpenProcess` 能读普通进程的句柄表，
识别反而更准（任务书里"目标以管理员运行就失败"那条只对**我们普通权限**成立）。
"打开位置"在提权时改成先借 `Shell.Application` 之手启动 explorer（medium IL），
再退 in-proc 选中 —— 提权进程里绝不把文件路径交给 ShellExecute（那会变成"用管理员身份打开文档"）。
`SeDebugPrivilege` **不启用**：为了收藏一个文件把调试特权打开不值。

**⑤ 顺手收干净**：`DialogReveal` 与 Qbar 的「打开所在文件夹」不再各自拼
`explorer.exe /select,`，统一走 `WindowService.RevealInForeground`（带长路径清洗、
逐级上溯、提权分支）。新增两个诊断开关：`--foreground-file [pid]`、
`--reveal-file <路径>`。

自检新增 6x 项（关键词表 13 条、撞车链、噪声过滤、候选打分、收藏幂等、
路径清洗、真机扫自己进程），合计 6988 项全过。

这一版给「附加菜单」补上入口的另一半：**它不只用来"打开什么"，也用来"把什么收进来"**。

**① 右上角多了一颗收藏星标。** 点它 → 菜单收起 → 弹出「收藏到 Qbar」：
目标路径、备注、关键字都已经按当前场景填好，用户觉得哪里不合适就改，点「收藏」写进
Qbar 的固定项（和设置页那张表是同一份数据，备份 / 同步 / 中键菜单一起跟着走）。

- **在浏览器里**：收藏当前网页。网址从地址栏经 UI Automation 读（不改剪贴板、不抢焦点，
  模拟 Ctrl+L/Ctrl+C 那套一律不用）；备注先联网抓 `<title>`，抓不到才退回窗口标题
  （并剥掉「 - Google Chrome」这类尾巴）；图标就是这个网址的 favicon；关键字取
  「www 与 com 中间」那一段 —— 进一步收敛成"可注册域名的标签"：
  `www.example.com` → `example`、`mail.google.com` → `google`、`bbs.szu.edu.cn` → `szu`。
- **在资源管理器里**：收藏当前浏览的文件夹（先走 Shell.Application 的
  `Document.Folder.Self.Path`，面包屑 / 库 / 网络位置都能给出真实路径，拿不到再退回地址栏 UIA）。
  备注是文件夹名；图标就是这个文件夹在资源管理器里的样子（含自定义文件夹图标）。
  关键字：英文多词取每词首字母、单词取前 3 个字母、中文取拼音首字母，**最多 4 个**。
- **在「打开 / 保存 / 选文件夹」对话框里**：收藏对话框当前所在的目录，规则同上。
- **在别的程序里**：收藏这个程序本身 —— exe 全路径当目标、文件属性里的"说明"当备注
  （没有就用文件名）、exe 的图标当图标。
- **在桌面上**：收藏桌面目录（桌面本来就是一个文件夹）。

关键字一律**去重**：和固定项 / 搜索 / 程序 / 网址四张表里已有的关键字撞了就自动挪一格
（`gh` → `gh2`），因为关键字是 Qbar 的全局前缀，撞了就等于"按不出来"。

读不到也**不猜**：地址栏读不出来（浏览器没开无障碍接口）或目录读不出来（提权窗口）时，
对话框照常弹，对应字段留空并写明原因，用户手填即可 —— 硬猜一个域名比空着更糟。

**为什么对话框先出来、字段随后补**：读地址栏是跨进程 COM、读目录是 Shell COM、抓标题要联网，
三者都可能要几百毫秒。窗口先出来，用户看到的是"它已经在读"，而不是"点了星标之后什么都没发生"。
已经动手改过的字段不会被随后到达的自动值覆盖。

**② 中键唤出的范围从"只有桌面"扩到四处**（用户要求）：系统桌面空白处、资源管理器文件列表
（**文件/文件夹上**，以及列表空白处）、打开/保存文件对话框、选文件夹对话框。
浏览器正文、编辑器、终端这些地方**仍然一个字节都不碰** —— 那里中键有原生用途
（自动滚动 / 粘贴），接管了就是抢键。落点判定只看窗口类名与 shell 句柄
（`MiddleMenuSurfaces`），**不问**图标列表、**不碰** UIA；只有桌面在按下那一刻额外判一次
"空白"（压在图标上照旧交给 shell）。

- 指针落在**文本输入控件**上（资源管理器地址栏、对话框文件名框）时不接管：那里的中键是粘贴。
- 新扩的三处不再要求"空白"：资源管理器里点在文件上也弹菜单、也归"收藏当前文件夹"用。
- 「全屏程序里不接管」这条对新的三处同样生效。

**③ 顺带修掉两处顺手就能碰到的东西**：

- 中键落点判定原来只有"桌面 / 不是桌面"两态，`MiddleMenuInput.Blank` 这个名字在扩面之后
  已经不准确，改成 `Takeable`（"这一下该不该弹"），决策表本身一行没动。
- 设置页「附加菜单」那段说明按新的覆盖范围重写，并补了一句星标是干什么的。

## v1.4.4 — 鼠标右键恢复正常；手势轨迹不再赖在屏幕上

这一版把「点击被吞了却还不出一次点击」这一类问题收拾干净。三个现场问题、一个根子：

**根子：按下的吞与还，必须成对。** 手势要能画，就得在按下时接管；关键在于**吞掉的那一下必须还回去**：
没成笔 → 补发一次完整点击（down + up）。只吞一头（例如"放进按下、吞掉抬起"）会让系统一直以为右键按着，
于是目标程序卡在拖拽态、我们自己的 8ms 轮询也以为这一笔没结束 —— 轨迹就留在屏幕上跟着鼠标走，
非等到下一次右键按下才被复位。

- **右键在桌面/别处都没反应**：补发依赖 `SendInput`，而当时那个实例是注不了入的（受限上下文拉起，
  连合成一个 Win 键都毫无反应）。现在补发照 WGestures 的做法带上**虚拟桌面绝对坐标**
  （`MOVE | ABSOLUTE | VIRTUALDESK`）+ 40ms 按住时间；并且新增 `InputSender.InjectionBlocked`：
  一旦 `SendInput` 真发不出去，手势就**整下都不接管**（fail-open），绝不会"吞了用户又还不出一次点击"。
- **滑完之后轨迹留在屏幕上、还一直跟着鼠标动**（用户 2026-11-22 21:52 报）：这是上一版"只吞抬起"留下的残局。
  这一版把模型改回**成对吞 + 补发**，两头自洽；另外加了一条与状态机无关的看门狗
  （`OnOverlayGuard`，100ms）：不在跟踪状态却还有可见轨迹/名称框 → 立刻 `Clear + Hide`；
  跟踪中但指针 8 秒没动 → 判定抬起丢了，`ResetActive` 收干净。两种情况都会写一行 `guard: …` 到
  `%TEMP%\inputplus-attach-diag.log`。
- **「手势太频繁」把点击吃掉**：两个分支原来 `_swallowUpVk = vk; return true`（吞了不补发），
  连点二十下就进 3 秒冷却，这 3 秒里每次点击都被吃掉 → 改成只暂停识别、这一下原样放行；
  计数口径也改成"只有真画了一笔才计数"。
- **"吞了按下、漏了抬起"的空档**：按住拖拽触发键被按下、或进入全屏程序时，抬起原来直接漏给系统
  → 现在先中止手势并补发一次完整点击；指针压在本程序自己的窗口上时干脆不接管。
- **「按下被吞、却什么都没补发」的三条路（按得慢 = 右键失效）**：起始超时（按住不动 ≥ `StartTimeoutMs`，
  默认 500ms）、分段过多、看门狗判定抬手丢了 —— 这三条原来都是「吞掉按下 + 吞掉抬起 + 什么都不补发」。
  于是**按住右键稍微久一点再松手，右键菜单就永远弹不出来**，按得越快越正常，看起来像"右键时灵时不灵"。
  WGestures 2 在同一批路径上照样补发（`B/d.cs` 的回放分支根本不看超时标志），所以它从来不会因此失效。
  现在三条路都记一笔 `_replayClickOnUpVk`，抬起事件到达时配对补发一次完整点击；全屏程序里、以及
  打开「录制新手势」时正在画的那一笔，也走同一条补发。
- **补发"发出去了但没生效"现在能被发现**：`SendInput` 返回条数 ≠ 事件真的进了系统 ——
  安全软件 / 输入过滤驱动 / UIPI / 受限上下文拉起，都能让它静默消失而返回值照旧。
  所以新增自证：补发之后看我们自己的钩子有没有看到那对注入事件；连续 3 次看不到就
  `InputSender.MarkInjectionBlocked`，手势**整下都不接管**（fail-open），右键/左键立刻恢复原生行为。
  这条判断比原来的 `InjectionBlocked`（只看 `SendInput` 返回值）严格得多 —— 后者在"静默丢弃"下永远不会触发。
- **补发统一到一个入口 `QueueReplayTap`**：静默期、贴边连点记账、线程池发送、补发自检都在里面。
  以前各分支各写一份，漏掉任何一条就是"某个条件下右键点不动"。
- **诊断日志不再在钩子回调里同步写盘**：`AttachDiag` 原来每一下鼠标键都做
  `FileInfo` + `AppendAllText`，磁盘慢一拍就能把回调拖过 300ms —— 系统会**直接摘钩**并丢掉这次输入，
  表现是"手势忽然全失效"。现在只入队，后台线程每 250ms 批量落盘（队列满就丢；`INPUTPLUS_ATTACH_DIAG=0` 可关）。
- **桌面中键的「附加菜单」又回来了（连带一个会把菜单永久打死的老 bug）**：`GestureMenuWindow.OnDeactivated`
  在 `Close()` 过程中被 WPF 的激活切换又触发了一次，`Close()` 重入直接抛
  `InvalidOperationException: 在窗口关闭期间…`。异常冒到界面线程（日志里那条「界面线程异常」），
  窗口卡在"已关/未关"之间，**`Closed` 不再触发**，调用方的 `_middleMenu` 就永远是旧值 ——
  之后每一次中键都被 `MiddleMenuOpen` 开头的早退吃掉：**菜单再也不会出现**。
  现在三条关窗路径（失去激活 / Esc / 选中条目）统一走 `SafeClose()`（不可重入 + 吞掉重入异常），
  `MiddleMenuOpen` 也会在界面线程把"已不可见"的残留引用清掉 —— 一次异常不再能把菜单永久废掉。
- **贴边手势（Kind=edge）真的能用了**：`CanStart` 原来只认 `stroke` / `corner`，某颗键
  **只配了贴边手势**时按下根本不开笔，`PickEdge` 永远轮不到 —— 配了等于没配。现在 `edge` 也开笔。
  另外两处过于苛刻的判据一起放宽：带宽取 `max(8, EdgeSize)`（出厂 3px 的带子现实中整笔待不住），
  认边改成"先看终点、再看起点"（从中间滑到边上的那种也能认），
  贴边判定允许 15% 的采样点出带（手画的线不可能一帧都不抖；以前的判据只有拿尺子画才过）。
- 自检 6829 项通过（`按住拖拽` 两条真桌面几何用例在本机当前桌面状态下时红时绿，与本次改动无关）。
## v1.4.3 — 界面字体可选（整个软件一起换）；中键只在桌面接管；搜索指令里的 Twitter 改名 X 网站

**设置 → 外观 → 界面字体（新增）**
- 下拉里列出**系统里已安装的所有字体**，每一项用它**自己的字体**渲染 —— 挑之前就能看出是什么字。第一项是「默认（微软雅黑）」，旁边两颗按钮：「恢复默认」「重新扫描」（软件开着的时候装了新字体，点它重读一次系统字体表）。
- **字体搜索框**：系统字体两三百个，光翻下拉找不到。下拉上面那行是过滤器，输入即过滤，**显示名和注册表名都匹配** —— 打 `kai` 能找到「楷体」（KaiTi），打「楷」也能找到；按 ↓ / Enter 直接进列表。选中的字体不会被过滤器筛掉，框里始终显示当前用的那套字。
- 选中之后**整个软件**一起换：主窗口各页面、各种菜单与按钮、托盘右键菜单、Qbar 面板、附加菜单、手势名称、提示条、各附加功能窗口（按住拖拽 / 宏 / 别名 / 层 / 备份 / 帮助 / 关于 / 脚本编辑器 / 文件对话框浮层 / 各种对话框）全都跟着变，**改完立即生效、重启后仍然有效**。
- 实现上收在一个钥匙孔上：界面从一开始就把字体放在 `Theme/Controls.xaml` 的 `Font.Ui` / `Font.Mono` 两个资源键里。这次把所有引用方从 `{StaticResource}` 改成 `{DynamicResource}`（StaticResource 只在加载那一刻取一次值，换掉资源不会刷新已经建好的元素），再由新增的 `UI/Theme/FontManager.cs` 把两个键换成选中的字体。因此不需要逐个窗口设属性，已打开的窗口也会立刻跟着变。
- 选中字体后面自动挂出厂链（`Microsoft YaHei UI, Segoe UI`）做**逐字形兜底**：选一个只有拉丁字母的字体，中文界面也不会变成方块。配置里记着一个本机没装的字体（换机 / 字体被卸）时，下拉会补一项并标注「（本机没有）」，界面退回出厂字体 —— 不会悄悄显示成"默认"。
- 「等宽区域也跟随」默认开：Lua 脚本编辑器、公式输入、录制计时这几处也一起换。想保住等宽观感的把它关掉即可（关掉回到 Cascadia Mono / Consolas）。
- 有两类字体**故意不跟随**：图标字体（Segoe Fluent Icons / MDL2，换了就是一堆豆腐块），以及音量/亮度横条上的数字 —— 那条横条复刻的是 Windows 自己的横条，字体是按系统逐像素量出来的。
- 已知限制：字体列表在进程内缓存一次；软件运行中装了新字体，点「重新扫描」或重启即可看到。

**中键：只在桌面上归本软件管（修「浏览器里中键打不开新标签页」）**
- 症状：在浏览器里对链接按中键，本该"在新标签页打开"，实际什么都不发生。资源管理器「新窗口打开」、终端「粘贴」同理。
- 原因：内置手势库里有 9 条中键手势，于是中键按下时被当成"可能是手势"先吞掉；松手发现没成笔，再用 `SendInput` 补发一次合成中键。目标程序收到的是一个**没有真实按下-抬起配对**的点击 —— Chromium 不认，用户看到的就是"中键没了"。
- 修法：按下那一刻**先判指针在不在系统桌面**（`BlankHit.DesktopShellAtPoint`，只查窗口类名 / shell 句柄，不问图标列表、不碰 UIA，钩子回调里 1ms 级）。不在桌面就**立刻原样放行**：不吞、不记轨迹、不补发。桌面上的行为一点没变：空白处弹附加菜单，图标上照旧不弹。判据是**白名单**，资源管理器文件夹里的 `SysListView32` 不算桌面（这正是"别的页面别动我中键"的关键）。录制手势时不拦。
- 顺带把提示气泡、右键菜单、`ContextMenu`/`MenuItem` 的字体也接进 `Font.Ui`：它们不在窗口的可视树里，以前一直用系统默认的 Segoe UI。

**搜索指令：Twitter → X 网站**
- 内置搜索指令里那条 `tw2 → twitter.com/search`（备注「Twitter」）改成 **`x → x.com/search`（备注「X 网站」）**，图标沿用原来的 X 图标。
- 老配置自动迁移（`BuiltinEnginesVersion` 8 → 9）：只改"链接还是老 twitter 搜索"的那一条，用户自己改过链接的不动；如果已经有 `x` 关键字，就把老的并掉，不会出现两个入口。

**Qbar：搜索指令的结果行不再显示关键字**
- 用户的原话：「显示的是图标加备注，如果没有备注，就会显示关键字，那么应该是在没有备注的情况下只显示图标，**关键字在任何情况下都不显示**」。
- 结果行：标题只放**备注**（没有备注就是空的，行里只剩左边的图标 + 网址）；「关键字 + 空格 + 搜索词」那条（`bd 蓝鲸`）标题只留用户打的 `蓝鲸`，不再拼成 `bd：蓝鲸`；徽标也不再放关键字。认引擎靠左侧图标（来自该条目的内置图标 / favicon），所以每一行现在都带着对应引擎的图标。
- 输入框里的胶囊同理：有备注显示备注，没备注只留图标（唯一例外是「既没备注又没有图标」的老条目 —— 那时才退回关键字，否则就是一个认不出的空胶囊）。
- 自检新增：搜索行标题等于用户输入、徽标不含关键字、模糊命中用备注、**没备注时标题为空（只留图标）**。

**自检**
- 新增「界面字体」一节：归一化（空白 / 出厂写法都算默认）、系统字体枚举、`Font.Ui` / `Font.Mono` 真的写进应用级资源、**切主题之后字体还在**、等宽跟随开关、配置里写了不存在的字体也不抛异常、托盘菜单拿到的族名不含逗号。
- 新增中键范围断言：Progman / WorkerW 下的列表算桌面，`CabinetWClass`、`#32770` 里的列表**不算**。
- 新增 Qbar 断言：搜索行标题等于用户输入、徽标不含关键字、没备注时标题为空（只留图标）。


## v1.4.2 — 附加菜单加宽到 160；中键没弹出菜单时不再"白吞一下"

- **附加菜单宽度 128 → 160**：128 的时候「历史记录」四个字 + 右侧二级菜单箭头已经放不下，
  标题被截成「历史记…」。160 能稳稳放下四到六个汉字，又不至于像当初 192 那样空出半条街；
  更长的标题照旧省略号截，菜单不跟着内容变宽。
- **中键"功能失效"**：按下中键那一刻必须按"可能是手势"先把这一下吞掉，等松手才判断是点击还是划笔。
  以前的收尾里，只要判定"不在桌面空白处"就直接 return —— 结果是**既没弹菜单、原生中键也被吞了**，
  用户看到的就是"桌面上中键什么都干不了了"。
  现在这条分支改成**补发一次原生中键**（`InputSender.Tap`，带注入标记，自己的钩子认得出来、不会套娃）：
  浏览器自动滚动、资源管理器/桌面原有的中键行为照旧。
- 诊断日志会多一行 `-> 非空白点击：补发原生中键`，一眼能看出走的是哪条分支。
- 自检 6791 项通过（`按住拖拽` 的两条真桌面几何用例在本机当前桌面状态下本来就红，与本次改动无关）。

## v1.4.1 — 桌面空白判定加固：中键菜单不再"点了没反应"

- > 本版同时包含其下的「索引内核从 Everything 换成进程内 tantivy」那次改造 —— 它此前只在开发线上，
> 没有单独发过版。也就是：从 1.5.8 升到本版会一次性拿到新索引内核 + 下面这 13 项修复。

**症状**：桌面上按中键唤不出附加菜单。诊断日志（`%TEMP%\inputplus-attach-diag.log`）里能直接看到原因：
  `arm-decide: kind=Desktop blank=False ... why=LVM_HITTEST: 0` ——
  钩子收到了中键、菜单也是启用的，但"桌面空白"判定说光标压在**第一个桌面图标**上，于是按"点在图标上"处理，不弹菜单。
- **修法**：`LVM_HITTEST` 报了一个下标之后，再用 `LVM_GETITEMRECT`（LVIR_BOUNDS）拿这个图标的包围盒复核一次：
  光标不在盒子里就按空白处理。宁可多弹一次菜单，也不要"点了没反应"。
  复核本身失败（分配/超时/读回失败）时**保持原判定**，不会把真实压在图标上的点击误判成空白。
- 自检新增「命中测试：图标矩形包含判断（左闭右开 / 上闭下开）」；
  另注：`按住拖拽` 的两条真桌面几何用例在本机当前桌面状态下本来就红（与本次改动无关，已对照验证），
  其余 **6791 项通过**。

## v1.4 — Qbar 面板与文件对话框浮层的整体打磨

这一个版本把 1.3.31 ~ 1.3.35 那几轮改动收成一条线，主体是两块：

**Qbar 面板**
- 条目表（搜索指令 / 启动程序 / 常用网址 / 固定项）的选中态换成**圆角 8 的主题色块**，
  不再是系统蓝的直角横条；表格外面补了圆角底色，四列（关键字 / 内容 / 备注 / 附加菜单）文字共用一份行盒，
  基线落在同一像素。
- 「附加菜单」列：40 → 70（刚好放下四个字）；点一下列头把勾选的排到最上面，再点一下回原始顺序。
- 列宽**记住**（`Qbar.EntryColumnWidths`，星号列记 0 保持自适应）；关键字列 72 → 96。
- 固定项：网址自动补网页标题当备注（用户写过的不动）；favicon / 资源管理器图标按类型取，固定项那几条带 force，
  不再被 `.miss` 冷却按住；**长按 400ms 拖动排序**，顺序即附加菜单顺序，落位带回弹动画。
- 搜索联想参数卡只在「搜索指令」页出现；顶部说明卡与右栏右边缘对齐（滚动条宽度用系统值补偿）。

**文件对话框浮层**
- 宽度**只跟对话框走**：对话框宽 × 5/8 + 16，560 DIP 地板、工作区宽 - 16 上限，
  不量任何内容 —— 结果再多、推荐文件夹 chip 出现与否都不会改宽度。
- 一行四列：图标 | 文件名（左）| 地址（右对齐、中间省略）| 快捷键（Ctrl+1..N）；
  鼠标停在哪一行，脚注换成那一行的地址面包屑，最后一级加粗。
- **Ctrl+1..N 直接提交第 N 条**；一次呈现几条可调（1..9，默认 6），行尾徽标与按键一一对应。
- 推荐文件夹 chip 多了 **×**：取消后本次会话不再推荐，资源管理器换目录时自动解封。

**全局**
- 圆角统一：面板 / 卡片 **14**、面板内衬 **12.5**、控件 **9**、行 **8**、小色块 **6**。
- 附加菜单（中键）夜间黑字压黑底修复（Popup 是独立视觉树，前景色要自己写）。

## v1.3.35 — 浮层宽度彻底钉死（只跟对话框走）；推荐文件夹 chip 可一键取消

- **宽度还会变（二次修复）**：上一版去掉了"按结果内容量宽度"，但还留着一条"按**输入行**量最小宽度"。
  推荐文件夹 chip 一出现、或输入行里多一颗按钮，这条规则就把浮层撑宽一截 ——
  同一个对话框里宽度来回跳。现在**彻底不量内容了**：宽度 = 对话框宽 × 5/8 + 16
  （原来 3/5，按"可以加宽"的要求整体加宽一档），再夹一个 560 DIP 的地板与"工作区宽 - 16"的上限。
  同一个对话框宽度不变 ⇒ 浮层宽度自始至终不变。
  自检新增：结果再长不改宽度、chip 出现也不改宽度。
- **推荐文件夹 chip 粘在下一个对话框上、取消不掉**：以前 chip 只有"点它跳过去"一条路，
  定时器每个对话框都会重新探一次资源管理器目录，于是新窗口一开就挂着刚才那个 `video`。
  现在 chip 右侧多了一颗 **×**：点掉之后这个目录本次会话不再推荐（服务端记 `_chipDismissed`），
  资源管理器换到别的目录时自动解封 —— 新目录照常推荐。
- **自检 6787+ 项通过、0 失败**；两条 TFM 均 0 警告 0 错误。

## v1.3.34 — 浮层 Ctrl+1..N 快选（条数可调）；圆角统一；顶部说明卡对齐

- **浮层快选**：结果行尾就是 `Ctrl+1..N`，按下去等价于用鼠标点那一条。
  一次呈现几条可调（设置页「文件对话框浮层 → 一次呈现几条（Ctrl+1..N）」，1..9，**默认 6**），
  行尾徽标与按键一一对应 —— 看到几个号就能按几个号；没有第 N 条时这次按键原样留给下面的对话框。
- **「不回填的进程」下面那块空白**：那个列表原来是「透明底 + 无边框 + 写死 84 高」，
  一条排除项都没有时就是一整块空白，看着像文本框下面空了一大片。
  现在换成和别处一样的圆角底色，没有内容时只留一行「还没有排除任何程序」。
- **圆角统一**：面板 / 卡片 **14**、面板内衬 **12.5**、控件（按钮 / 输入框 / 胶囊）**9**、
  行 / 小列表 **8**、小色块 / 徽标 **6**。窗口 18 / 20 / 24、卡片 16 / 16.5、行 7 / 10 这些
  各写各的数值全部收进这一套，涉及 13 个 XAML。
- **顶部说明卡与右栏对齐**：右栏是常驻滚动条的 ScrollViewer，卡片比整栏窄一条滚动条的宽度，
  上面那张说明卡却铺满整栏 —— 差 17px，看着"上面比下面宽一截"。
  现在说明卡的右边距取 `SystemParameters.VerticalScrollBarWidth`，两边右边缘落在同一条竖线上
  （实测都是 1192.5 DIP）。
- **自检 6787+ 项通过、0 失败**；两条 TFM 均 0 警告 0 错误。

## v1.3.33 — 文件对话框浮层：宽度不再被结果撑开；四列对齐 + 地址中间省略 + 悬停面包屑

- **"搜一次撑一次"（回归）**：`ComputeGeometry` 原来拿 `OuterGrid.DesiredSize` 量"内容最小宽度"，
  结果列表一上来，行里的长路径就把 DesiredSize 顶大 —— 每搜一次浮层左右各撑开一截。
  现在只量**输入行**（目录 chip + 输入框 + ★/🕘/≡），宽度严格等于对话框的 3/5；
  自检新增「跟随：结果再长也不改浮层宽度」。
- **一行四列**：图标 | 文件名 | 地址 | 快捷键。文件名贴图标左对齐、用主色蓝；
  地址与快捷键**右对齐**；快捷键改成最右一列淡字（原来是胶囊底，一屏八个 Ctrl+N 连成一条色带）。
- **地址中间省略**：路径的信息量在两头（盘符 / 最后两级目录），末尾省略正好把最有用的那截削掉。
  地址列按「头 12 + 尾 24 字」的预算切，剩余宽度交给 `CharacterEllipsis` 兜底，完整路径挂 ToolTip。
- **悬停显示完整地址**：鼠标停到哪一行，脚注就从快捷键提示换成那一行的地址面包屑
  （📁 D: > software > 图吧工具箱202601 > **data**），最后一级加粗 + 主文字色；
  路径太长时只留「根 + 最后几级」并插一个 `…` —— 整串硬塞会被尾部裁掉，恰好把加粗那段裁没。
- **渲染回归**：`--render` 新增 `filedialog-bar.png` 与 `filedialog-bar-hover.png`
  （同一张脸，后者是悬停态的面包屑）。
- **自检 6787 项通过、0 失败**；两条 TFM 均 0 警告 0 错误。

## v1.3.32 — 附加菜单夜间黑字、勾选置顶两态、列宽记忆、固定项拖拽排序

- **夜间模式下附加菜单黑字压黑底**：`ListBox` 的默认样式把 `Foreground` 设成了系统 `ControlText`
  （浅色系统主题 = 黑），而**样式设置比"从窗口继承"优先** —— 窗口上那句 `Foreground` 根本轮不到模板里的文字。
  现在标题、两个 ListBox、以及二级菜单 `Popup` 的根 Border 都显式绑主题画刷
  （Popup 是独立的视觉树，`Foreground` 这类可继承属性根本传不进去，不写就永远是黑字）。
- **「附加菜单」列：点一下勾选置顶，再点一下回原位**：这一列只有"勾了 / 没勾"两种值，翻升降序没有意义。
  第一次点 → 所有勾选的排到最上面（置顶块内部保持原顺序）；第二次点 → 回到原始顺序并灭掉排序箭头。
  其它列仍是升序 ↔ 降序，而且每次都从**原始顺序**重排，不叠加上一次的排序结果。
- **列宽记忆**：用户拖过列宽之后写进 `Qbar.EntryColumnWidths`，下次进页面照原样摆回。
  星号列（默认的「内容」）记 0，恢复时继续保持自适应 —— 记成像素会把自适应钉死，窗口一放大右边就空一截。
  写入挂在 `Thumb.DragCompleted` 上（WPF 的 DataGrid **没有** `ColumnWidthChanged`，那是 WinUI Toolkit 才有的），
  拖完 600ms 落盘，拖动过程里不写设置。
- **列宽调整**：关键字 72 → 96（`deepseek` 这类 8 字母关键字不再显示成 "deepse…"）；
  附加菜单 84 → 70（刚好放下四个字 + 拖动把手余量，不再白占「内容」那列的地方）。
- **固定项：网址自动补网页标题**：值是网址、备注还空着的固定项，后台抓 `<title>` 写回备注
  （和「直达链接」页填完网址自动预填备注是同一条逻辑），会话内同一个网址只抓一次；
  用户自己写过的备注一个字都不动。
- **固定项图标**：网址走 favicon、文件/文件夹走资源管理器 shell 图标；
  固定项这一页的 favicon 请求带 `force`，不再被上次失败留下的 `.miss` 冷却按住 30 分钟 ——
  这就是"有时候有图标、有时候只剩首字"的来源（冷却本身保留，只是不挡用户亲手挑的那几条）。
- **固定项长按拖动排序**：按住 400ms（或按住后纵向挪过 8px）拎起一行，拖到目标位置松手落位；
  顺序写回设置，**附加菜单跟着变**（`MiddleMenuPolicy` 本来就读固定项列表顺序）。
  松手有 220ms 回弹 + 淡入，拖动中的行放大 3% / 降到 72% 不透明度，跟手的药丸卡片沿用鼠标手势页那一套。
- **搜索联想只在「搜索指令」页出现**：其余三页没有"搜索引擎"这个概念，参数卡收起来，
  右栏只留「编辑条目」和「外观」。
- **自检 6787 项通过、0 失败**；两条 TFM 均 0 警告 0 错误。

## v1.3.31 — 条目表选中态改成圆角主题块；四列对齐；「附加菜单」列加宽；附加菜单窗口收窄 1/3

- **选中态不再是系统蓝直角横条**：Qbar 面板四个条目表（搜索指令 / 启动程序 / 常用网址 / 固定项）的选中，
  以前铺的是 `DataGridRow` 默认模板里的 `SystemColors.HighlightBrush` —— 一整条直角实心蓝把整行盖住，
  `DataGridCell` 还会再叠一层，比系统蓝更深。现在行 / 格 / 列头三套样式统一收进 `Theme\Controls.xaml`
  （`Grid.Row` / `Grid.Cell` / `Grid.Header`）：行是**圆角 8** 的底色块，悬停 `Brush.Hover`、选中 `Brush.Selected`，
  和侧栏导航项、`RowItem` 列表是同一套颜色与半径；单元格自己不画任何底色，也不画焦点黑框，选中色只出现一次。
- **表格外框补圆角**：条目表外面套了一层圆角 8 的 `SurfaceAlt`（`EntryGridHost`），和本页「过滤器」「优先级」
  两张表格同一个底色 —— 左栏里不再只有这张表是直角的"外挂表格"。切「文件搜索 / 附加菜单」整页版式时，
  收的是这层底，不是表格本身（否则会留下一个空的圆角灰块）。
- **四列终于在同一根线上**：以前「关键字」那列是"图标 + 文字"的 `Grid`，`DataGridCell` 的默认模板又让
  `ContentPresenter` 按内容自己的对齐走 —— 关键字被垂直居中、内容/备注却顶着单元格上沿，实测关键字比另两列
  **低约 4.5 DIP**。现在四列共用一份 `Grid.CellText` 量度（12px、行高 18、`BlockLineHeight`、垂直居中），
  内容与备注也从 `DataGridTextColumn` 换成模板列（它生成的 `TextBlock` 自带一套行盒，是偏差的来源之一）。
  实测三列基线落在同一像素，剩下的差异只是「中文 / 拉丁」两套字体自身的度量。
- **「附加菜单」列 46 → 84**：46 的时候列头四个字被裁成「附加菜」，最后一个字永远显示不出来。
- **附加菜单（中键唤出）窗口收窄 1/3**：`GestureMenuWindow` 的固定宽度 192 → **128**（192 × 2/3），
  行模板改成自带的（圆角 7、内边距 8,2）—— 继承 `RowItem` 时只改 `Padding` 是不生效的，
  `RowItem` 模板里的内边距是写死的，行高一直按 10,7 算。宽出来的这 1/3 全部让给桌面，字放不下就省略号截。
- **渲染回归**：`--render` 新增 `qbar-entries-search/run/web/pinned.png`（四个标签各一张，且都选中第二行）
  与 `attach-menu.png`（真·附加菜单，中键那一份）—— 选中样式、列头是否被裁、窗口宽度都是只能靠眼睛看的东西，
  不留下离屏截图，下次改坏了没人发现。
- **自检 6787 项通过、0 失败**；两条 TFM 均 0 警告 0 错误。

## v1.3.17 — 中键菜单改成 Qbar 驱动的两层菜单：固定项 / 历史记录 / 命令

- **固定项自己决定去不去中键菜单**：Qbar →「固定项」每一行行尾多了「中键」勾选框（老配置默认不勾，菜单不会被塞满）。
  勾了之后这条就进菜单：文件夹/文件用**资源管理器里的真实图标**，网址用**网站图标**并自动拉网页标题当备注。
- **「历史记录」二级菜单**：一级里一条「历史记录 ▸」，鼠标悬停自动展开，内容就是 Qbar 空面板的「搜索前建议」。
- **「命令」二级菜单**：Qbar →「文件搜索」→ 命令，每条命令行尾也有「中键」勾选框；勾上的收进「命令 ▸」里。
  内置命令第一次勾选时按 Id 落一份覆盖副本（和"改内置项"的既有行为一致）。
- **二级菜单悬停展开**：`GestureMenuWindow` 的行支持图标、第二行备注、右侧箭头；悬停父项展开，`→`/`←` 也能开合，
  `Esc` 先收二级再收菜单。一级仍然是 1..9 / ↑↓ / Enter / Esc。
- **菜单上不再有任何介绍文字**：标题栏只剩菜单名，`Hint` 固定为空。
- **位置**：弹出即钉在光标处（左上角距光标 2px），无标题栏、不可拖动/缩放，只在会超出工作区时才被夹回来。
- **设置搬家**：中键菜单的三个开关从「鼠标手势 → 手势设置」搬到 **Qbar 面板 → 中键菜单** 独立一页。
- **自检 6786 项通过、0 失败**；两条 TFM 0 警告 0 错误；已用 `dist\deploy.ps1` 替换 `D:\software\myself\InputPlus.exe`。
## v1.3.16 — 中键在桌面 / 资源管理器空白处弹菜单；两条 TFM 均 0 警告 0 错误

- **新功能**：桌面空白处、资源管理器文件夹窗口的空白处**单击鼠标中键** → 在手边弹出 Input Plus 自己的菜单
  （复用 `GestureMenuWindow`）：收藏文件夹 / 最近打开 / 自定义命令 / 打开设置，一条动作就是普通的「动作 id + 参数」，
  和绑键走同一条 `InvokeAction` 管线。设置位置：「鼠标手势 → 手势设置 → 中键菜单」。
- **只认空白**：桌面走 `LVM_HITTEST`（跨进程远程分配 + `SendMessageTimeout`，`iItem == -1` 才算空白）；
  Win10/11 资源管理器是 DirectUI，走 UI Automation `ElementFromPoint` 再往上找三层看是不是列表项。
  点在图标、文件、浏览器、编辑器、终端上 → **不吞、不弹**，中键照旧（浏览器自动滚动、资源管理器开新标签）。
- **判定在按下时算一次，抬起零等待**：用户要的是"点了就出来"，所以抬起路径里不做任何跨进程查询。
  UIA 跑在常驻 STA 线程上，带硬超时 + 30 秒冷却；问不出结论（目标卡住 / 提权 / 跨位数）一律按非空白处理。
- **手势优先**：给中键配过手势的人，按下仍走原手势跟踪；只有 `extent < MinMove`（没画成笔）才弹菜单，
  并且**不再补发原生中键**（否则会同时得到一次自动滚动和一份菜单）。按住不动超过「起始超时」也按一次点击算。
- **配对吞**：down 吞了 up 就必须吞，复用现有 `_swallowUpVk`，不另造一套；`ResetActive()` 会清掉半截状态。
- **菜单开着**：Esc / 点别处 / 再按一次中键都能关；再按中键时按下与抬起都吞，底下的程序不会收到孤儿 MouseUp。
- **设置**：`MiddleClickMenuEnabled`（出厂 **false**：中键全系统都在用，默认接管等于悄悄改一颗常用键）、
  `MiddleClickMenuId`（空 = 内置动态菜单，非空 = 菜单管理里那一份）、`MiddleClickMenuScope`（仅桌面 / 桌面+资源管理器）。
  老配置读进来零迁移：三个字段都带默认值，脏字符串只回落这一个字段，不会让整份设置反序列化失败。
- **自检**：新增 `SelfTest.MiddleMenu.cs`（决策表 16 条 / 类名分类 7 条 / 命中语义 3 条 / 范围解析 5 条 /
  老配置默认值 5 条 / 菜单内容与 12 条配额 10 条 / 真机跨进程命中 2 条）。`--selftest` **6777 项通过、0 失败**，
  其中跨进程 `LVM_HITTEST` 在真桌面上实测返回 `Blank / LVM_HITTEST: -1`。
- **没动**：`HoldDrag` 的 `WM_MBUTTONDOWN` 分支、`KeyboardHook`、`InputSender.TakeGesturePass`、
  `GestureMenuWindow` 的现有键盘交互（1..9 / ↑↓ / Enter / Esc）。

## v1.3.15 — 浮条：收窄高度、接触边直角、随对话框一起出现；修「拖不跟手」；删掉没实现的 COM 注入开关

- **拖不跟手（回归）**：上一版把 `SizeChanged` 接回 `ComputeGeometry`，而 `SetWindowPos` 落地后会异步回一条
  `SizeChanged` —— 于是"算几何 → 改尺寸 → 再回一条 → 再算"，无限乒乓、UI 线程被喂满，表现就是拖起来一卡一卡。
  现在 `SizeChanged` 只计数、不再排几何；几何只由"对话框尺寸/内容/停手 200ms"驱动。
- **DPI 取错了对象（拖不跟手 + 内容被裁的真凶）**：`_scale` 原来取**对话框进程**的 DPI。对方常是 DPI-unaware
  老程序（`GetDpiForWindow` 给 96），我们按 1.0 算出来的物理像素只有实际的一半，窗口被 `SetWindowPos` 压小、
  WPF 又改回去 —— 每挪一次互相打架。现在一律取**我们自己窗口**的 DPI。
- **接触边恢复直角**：回到分层窗口 + `Panel.CornerRadius`（贴对话框那侧 0、外侧 12），并补上"上方贴合时
  窗口要再下压 8px 阴影边距"的算式 —— 上一版改成非分层窗口时这段逻辑整块没了。
- **随对话框一起出现**：
  ① 启动空闲时**预热**浮层（建句柄 → 离屏显示一次 → 藏起来），首次不再承担 XAML/模板/首次布局成本；
  ② `ShowFor` 顺序改成"建句柄 → 绑对话框 → 算几何 → 先摆位 → 最后 Show"，第一帧就在目标位置；
  ③ 显示后补三次校正（渲染帧 / 120ms / 320ms，每次都重读 DWM 边框）—— 文件对话框"初始尺寸→最终布局"
  那一下不一定会发 LOCATIONCHANGE；
  ④ SHOW 去抖 500→250ms、只来 LOCATIONCHANGE 的系统也当出现、非前台时挂 120ms×6 重试。
- **实测**（同一台机器，`hold` 对话框连开 3 次）：显示耗时 **13.2ms / 4.6ms / 6.6ms**（首次含建窗，之后是纯摆位）；
  再测一次为 **16.3ms**（首次）。浮条尺寸 406×54（100% 下 = 54 DIP：44 输入行 + 2 边框 + 8 阴影边距），
  与对话框 DWM 可见底边重叠 2px。
- **删掉「实验：注入对话框进程取 COM 接口」开关**：它只把值存进配置，回填逻辑从来没读过它
  （本项目不注入第三方进程），摆在那里只会让人以为"开了会更准"。字段 `InjectCom` 一并删除。
- 自检 6730 项通过、0 失败（新增：分层窗口、空态高度、预热不重建窗口、预热后隐藏、别名分组规则 8 条）。

## v1.3.14 — 浮条跟随改成事件驱动（拖动不再滞后）；「文件对话框浮层」独立成一张设置卡

- **拖动对话框时浮条滞后几百毫秒**：跟随原来是 16ms 定时器攒帧（`_followTimer` + `FlushFollow`），
  每个 tick 还要 `Measure` + `UpdateLayout` 两遍、可能改 `Width`/`MaxHeight`，而窗口是
  `SizeToContent=Height` + 分层窗口 —— 垂直拖动时尺寸每帧变，整窗重合成，松手后还要靠自激的
  `SizeChanged → ScheduleFollow` 振荡几帧才稳。
  现在：**事件回调里同步摆位**（只更新一个"最新矩形"字段再 `ApplyPosition`，无定时器、无队列）；
  `ComputeGeometry()`（宽度/列表高/翻转/圆角）只在尺寸变化、内容变化、停手 200ms、DPI 变化时跑；
  拖动中窗口尺寸恒定（`SWP_NOSIZE`），Z 序不再每帧被顶到最前（`SWP_NOZORDER`）；`_inApply` 重入闸
  让 `SizeChanged` 不再自激；前台事件投递提到 `Input`，收起后立刻重试 + 30ms 重试（不再等 250ms）。
- **实测**（自检 `TestDialogBarFollow`，真 #32770 + 真浮层窗，60 次 +3px 连挪）：
  p50 **0.38ms**、p99 **0.79ms**、相对位置误差 **0px**、拖动中窗口尺寸 **零变化**、几何重算 **0 次**、
  自激 **0 次**。旧路径模型值：p50 ≈16.7ms、p99 ≈33ms，另加每 tick 4.4ms 的重排（同机实测）。
- **「文件对话框浮层」从右栏搬进「文件搜索」页**：以前它挤在右栏最下面（和条目编辑/外观混在一起），
  现在在「文件搜索」里是一张独立的卡，页内目录（索引与后端/过滤器/优先级/文件对话框浮层）多一个 chip；
  浮条菜单 →「设置」会直接切到该页并滚到这张卡。
- **新增「记录跟随度量」开关**（默认关）：每秒往日志写一行 p50/p99、像素误差、几何重算次数。
- 自检 6718 项通过、0 失败（新增 5 条跟随断言：误差/延迟/尺寸/几何重算/自激）。

## v1.3.13 — 修「手势滑了却没显示」；手势美化整套删掉（代码 / 界面 / 模板）

- **浮条菜单「设置」点了没反应（文件对话框浮层）**：菜单第二行「设置 / 打开文件对话框相关设置」以前只调
  `ShowMainWindow("qbar")` —— 窗口确实开了，但 Qbar 面板很长、「文件对话框浮层」那张卡在最下面，
  屏幕上看不出任何"设置"的样子，用户看到的就是"点了没反应"；再加上从浮条这种非前台进程去 `Activate()`
  经常抢不到前台，窗口可能开在别的程序后面。现在：① `ShowFileDialogSettings()` 打开 Qbar 页并把这张卡
  **滚进视野**；② 抢前台改走 `WindowService.Activate`（AttachThreadInput 阶梯），失败只记日志；
  ③ 每次菜单动作都写一行 `[浮条] 菜单动作：…`，以后能一眼分清"点击没到行"还是"动作没接到宿主"。
- **菜单一打开整条浮条就消失**：`OpenOverlay` 以前裸调 WPF 的 `Activate()` 抢键盘；失败时 Windows 会把前台
  交给 z 序里下一个程序，前台钩子随即判定"离开了对话框"把浮条收掉。现在改用和输入行同一条
  `DialogFocusLadder`（抢不到就装键盘转发钩子），并先立 `OverlayOpen` 旗：菜单开着时前台短暂落在
  本进程窗口上不再算"离开对话框"。
- **小对话框下浮条右侧按钮被裁掉**：浮条宽度按对话框 3/5 算，对话框很小时装不下目录 chip + 输入框 +
  ★/🕘/≡ 三颗按钮，右边那排被裁到窗口外（看着在、点不到）。现在先量一次内容最小宽度，不够就撑到
  内容宽度（上限工作区），并记一行"浮条按内容加宽"。
- **浮层行的可访问名字**：以前 UIA 拿到的是 `InputPlus.Core.FileDialog.QuickSwitchRow`（数据对象的
  ToString()），读屏软件和自动化自检都读不出"设置/隐藏/关闭"。现在 `AutomationProperties.Name` 绑到行标题。
- 自检新增 7 条：浮条菜单四行齐全、第二行标题是「设置」、按下去确实发出 `OpenSettings`、隐藏子菜单三行、
  第一行发出 `HideSession`（6713 项全过）。
- **实测验收**（真 #32770 对话框 + UIA 按菜单）：`更多 → 设置` 全链路 PASS —— 日志
  `[浮条] 菜单要键盘：Foreground` → `[浮条] 菜单动作：OpenSettings` → `[主窗口] 显示 qbar：抢前台=True`
  → `右栏滚动：extent=2551 view=624 offset=1927`（文件对话框卡滚到底、在视野里）。
- **浮条盖在设置页上不收**：前台钩子带 `WINEVENT_SKIPOWNPROCESS`，收不到"本进程窗口变前台"，
  于是点完设置浮条会一直挂着。现在 `ShowMainWindow` 一开头先 `FileDialogBar.HideForOwnWindow()`。

- **手势滑了但屏幕上什么都没有（本次重点）**：一共三处会让轨迹整笔不显示，全部修掉。
  - **上一笔的淡出定时器把下一笔吃掉**：命中执行后 `SettleOverlay → FadeOutLabel` 排了一个 100~350ms 的
    定时器，到点会 `Clear()+Hide()`。连着划两下时它正好在第二笔中途到点 —— 轨迹和名字一个像素都不剩，
    动作却照常执行，正是用户说的「滑了但没显示出来」。现在每次起手先作废上一笔的收起排期
    （`BeginStrokeVisual`：停 `_linger`/`_fade` + `_hideEpoch` 换代号），两个定时器各自记着自己那一代，
    号对不上就什么都不做。
  - **第一帧被 16ms 节流吞掉**：起手那一下只有 1 个点（几何是 null），第二次 AddPoint 常落在节流窗口里，
    于是屏幕上要等到下一个 16ms 边界才有东西，快划时整笔都画在"还没上屏"的窗口里。现在每一笔的
    **第一条能画的线**强制绕过节流（`_firstPaintPending` 只在几何真的摆上去之后才清）。
  - **建窗 / 首次上屏要 30ms**：`Show()` 的 HWND 创建与首次合成以前是在"右键按下、这一笔已经开始"的
    那一刻付的。现在启动空闲时 `WarmUp()` 先建好、显示一次再藏起来，每笔起手只剩 SetWindowPos。
  - 另外两处加固：画的过程中每 200ms 把覆盖层重新顶一次（别的程序置顶时不再整条轨迹被盖住）；
    `ShowLabelOnly` 不再在钩子线程上建窗（之前第一次"角落+滚轮"会把覆盖层建在钩子线程，之后每次
    `Show()` 都抛线程亲和性异常、被 `Ui()` 吞掉，表现就是从此以后全部手势都不显示）。
- **实测数据**（`--gesture-overlay-diag`，真实采屏）：正常一笔首帧 40~60ms、笔中峰值 2232 像素；
  快划一笔（87ms）笔中有 984 像素；连划两下修复后覆盖层仍在（`IsVisible=True`），对照组的淡出
  确实会 Hide —— 这条以前必然失败。
- **手势美化整套删除**（用户要求，代码 / 界面 / 测试 / 文档一并不留）：
  `Core/Gestures/StrokeBeautifier.cs`、`Core/Gestures/GestureBeauty.cs` 删除；
  `MouseGesture` 的 `Beauty / RawPath / BeautyLevel / BeautyVersion / HasBeauty / HasRaw / BeautyPoints / DisplayPoints`
  全删；`GestureOptions` 的 `BeautifyOnCreate / BeautifyLevel / BeautyLevel / BeautifyOnMatch /
  BeautifyTransitionMs / BeautifyBackfill` 全删；覆盖层的三层模板笔与 `ReplaceTrailWithTemplate` /
  `FinishHit` 的「先换图再执行」全删（命中后直接执行、名称淡出）；「手势设置」里的整张「手势美化」卡、
  手势详情页的「模板：…／重新美化／恢复原始轨迹」、录制窗口的「已整理成标准图形」预览、
  `--render` 的 `gestures-prefs-beauty.png` 一并删除；`SelfTest.Gestures.Beauty.cs`（35 条断言）与
  `docs/手势美化-2026-11-21.md`、`docs/screenshots/gestures-prefs-beauty.png` 删除。
  识别、缩略图、回放、模板统一只走一条口径：录制时过 `StrokeCanonicalizer` 的轨迹（`Path`）。
  旧配置里的 `Beauty` 等字段反序列化时被忽略，下次保存自然消失，不影响手势本身。
- **新增 `--gesture-overlay-diag`**：实测覆盖层建窗 / 首帧耗时、快划有没有上屏、连划两下会不会被上一笔的
  淡出吃掉（写数据目录 `gesture-overlay-diag.txt`）。「轨迹看不见」这类反馈以后先跑它。
- 自检：美化 35 条随功能删除；`--selftest` 实跑 **6706 项通过、0 失败**（同一台机器重跑两遍，
  第一遍有一条「按住拖拽：边带起手斜着拖」相差 6px 的时序抖动，第二遍全过 —— 与手势改动无关）。

## v1.3.12 — 去掉输入行状态文字、按钮位置固定；接触边再重叠 2px 消除视觉缝

- **按钮位置乱变**：输入行末尾的「输入关键词开始搜索」状态文字宽度随内容变化，把右侧三个按钮整体推来推去。该文字已从输入行移除（状态只写 tooltip/日志），按钮成为最后一列，位置固定；物理点击输入框前后按钮 X 坐标一致（已验证 2201 → 2201）。
- **浮层贴合仍有缝**：在 DialogBarAnchor 的 DWM 可见边框几何上，接触边再向对话框内重叠 **2 个物理像素**（下方贴底边时 bar 顶边 -2，翻到上方时底边 +2），消除透明窗口边缘抗锯齿露出的亮缝。纯函数 GetTargetRect 仍保持 gap=0。
- 菜单按钮第二次点击折叠、按钮首点有反应、历史建议目录导航、真实图标均沿用 1.3.11。

## v1.3.11 — QuickSwitch 按钮语义修正 + DialogBarAnchor 贴合子系统

- **★ 固定项 / 🕘 搜索前建议**：★ 读 Qbar.Pinned（文件夹悬停缩进展开，最多 30 条）；🕘 读 SuggestionsService.FirstScreen(20)，文件取父目录。目录导航补结尾反斜杠，真机验证地址栏跳转。
- **按钮点击**：MouseDown 不再抢输入框焦点；按钮/列表点击保持捕获；菜单按钮第二下折叠。物理点击已验证。
- **真实图标**：搜索结果、固定项、建议、目录预览全部走资源管理器同款 shell 图标。
- **DialogBarAnchor**：新增纯函数 GetTargetRect（DWM 可见边框 + 工作区 + 3/5 宽 + 翻转 + 边界夹取）；WS_POPUP/去边框/关 DWM 非客户区渲染；空白点击穿透；紧贴下端，空间不足按新规格翻上方。
- 自检新增锚点几何 8 条断言。

## v1.3.10 — 修 QuickSwitch 按钮点击无反应；★ 改列 Qbar 固定项、🕘 改列搜索前建议；目录导航与真实图标

- **按钮点击无反应**：根因是 MouseDown 统一把焦点抢到输入框，Button 丢失鼠标捕获。现在按钮/列表行点击不抢焦点，浮层打开时再显式激活 bar；物理点击 ★/🕘/≡ 已逐个验证。
- **★ 收藏 = Qbar 固定项**：不再显示 FileDialogBar.Favorites；读取 Qbar.Pinned。固定项是文件夹时，鼠标悬停会在列表里缩进展开目录内容（最多 30 条，只看不导航）。
- **🕘 历史 = 搜索前建议**：读取 SuggestionsService.FirstScreen(20)；文件夹直接导航，文件取父目录。修复目录点击不跳转：导航路径补结尾反斜杠（否则通用对话框把 D:\foo 当文件名）；真机验证对话框地址栏变为目标目录。
- **所有行使用资源管理器同款图标**：浮层（固定项/建议/目录预览）与搜索结果都走 shell 图标（IconCache/ShellIcons），异步加载；搜索结果不再只给前 60 行。
- **紧贴下端**：接触边再压 1px 物理像素，消除 DWM 边界抗锯齿缝；仍只贴下端（下方/内侧底部），不翻到上方。
- **切回窗口不再等几秒**：前台回到当前对话框时立即显示；另加 250ms 确认定时器，避免 WinEvent 丢失后等 300ms 轮询。
- 自检 6729 项全过（历史/收藏目录数据层仍保留兼容测试）。

## v1.3.9 — QuickSwitch：收藏 / 历史 / 菜单、推荐文件夹 chip、3/5 宽紧贴对话框下沿

- **浮层宽度与吸附**：宽度改为对话框的 **3/5**（面板本体），水平居中；始终紧贴对话框**下端**，接触边 0 透明缝、直角，外侧两角圆角。下方空间不足时收进对话框**内侧底部**（输入框在下、列表向上），绝不翻到窗口上方。
- **右侧三个按钮**：收藏 ★、历史 🕘、菜单 ≡，32×32 命中区、hover、tooltip；浮层在同一 bar 窗口内展开，最大高度 320，不遮挡输入框。
- **收藏**：读 `FileDialogBar.Favorites`，空态「暂无收藏 + 在当前目录添加收藏」；选中导航，bar 保持。设置页文件对话框卡片新增收藏列表/删除。
- **历史**：从 RecentTargets 只读聚合目录（文件取父目录），本地缓存 `quick-switch-history.json`，最多展示 20 条、去重、按时间倒序；支持清空（只清展示缓存）。
- **菜单**：切换到资源管理器正在浏览的文件夹（Ctrl+G）、设置、隐藏此搜索栏（仅本次/按进程禁用/全局关闭）、关闭；隐藏即时持久化。
- **推荐文件夹 chip**：枚举资源管理器前台窗口（Shell.Application 优先 + UIA 兜底），显示目录名；点击或 Ctrl+G 导航；对话框已在该目录时隐藏。
- **导航语义**：优先 UIA 写入文件名框 + Enter（拿到 IFileDialog COM 指针时才走 SetFolder；本程序不注入，所以用通用回退），老式对话框键盘 + 剪贴板；导航后不关闭对话框。
- 自检新增 QuickSwitch 历史与菜单/收藏 10 条断言，共 6729 项全过。

## v1.3.8 — 修拖拽排序在文本上的父级遍历崩溃

- 来源行的文字由 TextBlock 内部的 Run 渲染，拖拽时 OriginalSource 是 ContentElement；直接 VisualTreeHelper.GetParent 会抛「Run 不是 Visual」，与 Qbar 之前的崩溃同源。
- 拖拽的行命中与复选框判断改走安全父级遍历（ContentElement 走逻辑树），避免一拖就重启。
- 与 1.3.7 的功能相同：来源表就地拖拽、浮层居中 1/3、真实 shell 图标。

## v1.3.7 — 来源顺序直接在来源表里拖动；文件对话框浮层回到水平居中；结果行显示资源管理器同款图标

- **来源排序改成拖拽**：删掉独立的「来源顺序」列表和上移/下移/恢复默认按钮。八个来源就在来源表里，按住任意一行（复选框以外的区域）上下拖即可，行本身是拖拽手柄，没有额外的"≡"图标；拖完立刻保存，Qbar 空态按新顺序分组展示，同一来源内仍按修改时间倒序。
- **浮层水平居中**：宽度仍是对话框的 1/3，但左右各留 1/3，不再贴左边。
- **结果行显示真实文件图标**：复用资源管理器同一套 shell 图标（SHGetFileInfo / 系统图像列表，快捷方式带叠加箭头），按 18px 异步加载；图标没到时先显示通用字形，加载完自动替换。只给前 60 行排队，避免一次 200 条结果把图标线程打满。
- 自检保持 6712 项全过；来源排序/补齐逻辑仍由单测覆盖。

## v1.3.6 — 文件对话框浮层改为对话框宽度的 1/3、左对齐贴在左下角下方；搜索前建议可按来源排序

- **浮层宽度改为对话框的 1/3**：不再铺满整个对话框底部，输入栏宽度严格取对话框物理宽度的三分之一，左对齐；位置固定在对话框左下角**下方**，列表从输入栏向下展开，空间不够时向上并封顶。
- **来源顺序可调**：Qbar 面板 →「文件搜索」→「搜索前建议」新增「来源顺序」列表，选中后上移/下移，保存后建议服务重新采集；Qbar 空态按这个顺序分组展示，同一来源内仍按修改时间倒序。「恢复默认」退回按修改时间倒序。
- 自检新增来源排序与 `ResolveSourceOrder` 的断言（6712 项全过）。

## v1.3.5 — 文件对话框浮层默认出现并吸附在对话框下沿；搜索前建议的设置搬进「文件搜索」页；修 Qbar 鼠标移动崩溃

- **文件对话框浮层默认打开**：1.3.4 把「对话框一出现就显示」默认成了关，只留一个被占用的 Ctrl+Alt+F 热键，结果用户打开「另存为」什么也看不到。现在默认显示；老配置用 `DefaultsVersion` 迁移一次（迁移后用户再关掉不会被改回去），热键被占用时自动改用备用组合。
- **浮层贴在对话框下沿外面**：输入栏是 44px 的一条，钉在对话框底边下方，不再挡「保存 / 取消」和文件名框；列表从输入栏向下展开（下方不够时向上），高度按显示器物理工作区封顶；光标/宽度按对话框真实矩形算。多显示器与 200% 缩放下也不会跑到屏幕外。
- **点一下就能打字**：自动显示时浮层是 `WS_EX_NOACTIVATE`（不抢对话框焦点），点输入框时临时去掉该样式、走同一套焦点阶梯并显式聚焦；取不到键盘就在状态栏说明，不弹框。
- **回车填入、Alt+Enter 定位**：Enter 仍把文件写回对话框；Alt+Enter 不碰对话框，直接在资源管理器里选中该文件。回填失败时自动定位到文件所在文件夹，不让用户困在浮层里。
- **搜索前建议的设置搬到「文件搜索」页**：新增页内目录「搜索前建议」，里面有八个来源的启用 + 权重 + 上次采集状态表、空态条数、候选硬上限、采集时间预算、文件类型白名单、排除扩展名、隐藏热键、已隐藏列表与「立即重新采集」，不再挤在右栏。
- **修 Qbar 鼠标移动崩溃**：鼠标划过标题里的 Run（Inline 文本）时 `VisualTreeHelper.GetParent` 抛 InvalidOperationException，界面线程直接重启；改为 ContentElement 走逻辑树。
- **平滑滚动可观测性与自愈**：设置页状态行每秒刷新接管次数/注入像素，注入被 UIPI 拦截会显示次数；首次接管写一条日志；设置变化时自动重装丢失的鼠标钩子。滚轮链路本身在真机探针里验证正常（8 次手拨 → 44 个注入事件）。
- **自检 6705 项，0 失败**；文件对话框 e2e 5 例 4 过 + 超长路径按预期拒绝。

## v1.3.4 — 文件对话框下沿出现搜索栏；启动器空态给出「最近文件」建议

- **文件对话框搜索栏**：任意第三方程序的「打开 / 保存」对话框下沿浮出一条与 Qbar 同风格的搜索栏，输入关键词 → 选中 → 回车，文件被对话框接受。五层拆分（Watcher / Classifier / Bar / Backfill / Recorder）：Watcher 用 `SetWinEventHook(OUTOFCONTEXT|SKIPOWNPROCESS)` + 500ms 去抖，不注入；判型只看类名与子控件组合（`#32770` + DirectUIHWND/SHELLDLL_DefView、ComboBoxEx32+Edit、ShellNameSpace/SysTreeView32），不为任何 exe 写分支；浮层 `WS_EX_TOOLWINDOW|WS_EX_NOACTIVATE` + owner=对话框，不用 Topmost，取键盘走五级阶梯（前台 → AttachThreadInput → Alt 解锁 → 临时键盘钩子 15s 自动卸 → 放弃并记日志）。
- **回填三条路线**：Vista 家族优先 UIA `ValuePattern`（AutomationId 1001），不可用退「聚焦 + Ctrl+A + 剪贴板粘贴 + 提交」；老式走 editor 路线；文件夹选择框按 UIA「文件夹:」（AutomationId 1152）识别后回车进目录 + Invoke「选择文件夹」。提交后 2 秒内以「对话框已关闭 / 弹出确认框 / 文件夹框已清空」判定成功，最多重试 1 次；剪贴板备份还原沿用既有 `ClipboardPaster`，UIPI 目标直接判不可用，不弹模态框。
- **文件对话框的真机矩阵**：新增 `--filedialog-e2e`，在真对话框上跑 5 例。Vista 保存 + UIA、Vista 保存 + 键盘、`AutoUpgradeEnabled=false`、文件夹选择均返回目标路径（含中文 / 空格 / 括号 / emoji）；>260 字符路径在本机未开长路径策略时被系统拒绝，按预期记录。
- **搜索前建议**：启动器空态展示「最近文件」，八个来源（下载 / 桌面 / 微信 / 企业微信 / 飞书 / Windows 最近 / 对话框历史 / 应用内历史）在专用 STA 后台线程采集，路径规范化去重、来源徽标合并、修改时间倒序、候选硬上限 2000、展示 20 条；首屏先读缓存（实测 0.3ms / 20 条），后台采集完再增量刷新。
- **建议的规则与配置**：排除 `tmp;bak;log`（可配）、排除系统目录（按目录边界，不误伤 `C:\WindowsApps`）、文件类型白名单；右键「不建议此文件 / 此文件夹」或 `Ctrl+Alt+H` 隐藏，配置以 delta 增量落盘（`suggestions.delta.json`），写失败回滚内存并提示；设置页新增来源开关、过滤、热键、显示条数、候选上限、已隐藏列表与还原。
- **Windows 最近记录**：修掉 `.lnk` 解析在 .NET 10 上 `char[]` 封送不回收导致恒为 0 的问题（改 `StringBuilder`），本机 77 条最近文件恢复；下载目录改读注册表已知文件夹，支持被重定向到 `D:\Downloads` 的情况。
- **自检 6703 项，0 失败**；新增「文件对话框」「搜索前建议」两节，覆盖判型顺序、四类开关、去抖、搜索范围、记录、热键校验、去重 / 徽标、规则边界、排序、2000 上限、delta 往返、写失败回滚、空态集成。

## v1.3.3 — 面板换成玻璃底、外圈光晕去掉、拖动变小手；「直接搜索」不再卡死、绑定搜索浮层不再跑到屏幕左上角

> 线上 Release 从 v1.3 直接跳到本版：v1.3.1（图标全部对齐）、v1.3.2（搜索指令去重）的改动一并带上线。

- **Qbar 面板换成毛玻璃底**：唤出时抓一张面板背后的桌面做盒式模糊（1/4 降采样 + 三次滑动平均，纯托管实现，不依赖系统模糊 API）＋一层 0.72 的染色，背后 28% 透上来但字读不清；拖动结束后重拍一次，不会出现"面板底下贴着一张旧照片"。抓拍那几毫秒用 `WDA_EXCLUDEFROMCAPTURE` 把面板自己藏起来、拍完立刻恢复，所以截图 / 录屏 / 共享屏幕里面板不会整块消失。
- **外圈光晕整段删除**：主题里那三块 `Brush.OverlayShadow` 垫底删掉，描边改成中性的 `Brush.OverlayBorder`（深色 `#33FFFFFF` / 浅色 `#1F000000`）。夜间、日间都不再有一圈发光边。
- **拖动面板时鼠标变小手**：新增 `Assets/cursors`（张开手 / 抓住手两套），按在面板空白处是张开的手，按住拖动时变成抓住的手，松手恢复。
- **修饰键可以单键绑定了**：`Caps + 右 Alt` 这类"只按修饰键"的组合以前永远不触发（引擎只处理"修饰键 + 普通键"）。现在修饰键按下时用具体码回退到通用码查一次层内绑定（`0xA4 → alt`），250ms 内只认第一次，避免按下与自动重复各打一发。
- **深色主题不再有黑字**：`MainWindow` 根元素补上 `Foreground = Brush.TextPrimary`，设置页里代码自建的 TextBlock（过滤器标题等）跟着走，不再回落到系统默认黑。
- **「直接搜索」一按就卡死 → 立刻返回**：取不到选区时不再在动作队列那条 STA 线程上 `Thread.Sleep` 死等 8 秒 —— 那 8 秒里后面每一条热键 / 手势 / Qbar 动作都排在它后面，表现就是"按一下就整个软件卡死"，而"在资源管理器里选中文件"恰好是最常见的取不到选区场景。现在改成挂一条待办、马上返回并提示「请按一下 Ctrl+C」，用户真的复制后由剪贴板监听接着跑完；8 秒过期自动作废，程序自己写进剪贴板的内容不算用户复制。
- **绑定搜索的候选浮层不再跑到屏幕左上角**：原来 Popup 打开瞬间 `PlacementTarget` 还没参与布局（高度 0），自定义放置回调按 0 算，弹层就钉在屏幕原点 +4px，而 WPF 不会为已打开的 Popup 重跑放置。现在先校验 `IsLoaded / IsVisible / 实际尺寸 / PresentationSource`，不满足就推迟一帧重试（最多 3 次，仍不满足宁可不弹）；四个候选（下方 / 上方 / 右对齐两版）再按目标所在显示器的工作区夹取；命中集变化时同帧关再开，让 WPF 按新尺寸重算。
- **Qbar 面板位置可记住**：拖动面板空白处松手即记住，按"工作区比例"存而不是像素（换分辨率、改缩放、插拔副屏之后仍落在同一块屏的相对位置）；设置 → Qbar 面板新增「面板位置」与「恢复默认位置」。
- **自检 6511 项，0 失败**。新增断言覆盖：取不到选区时立即返回（不再卡住动作队列）、待办被消费后不会重复触发、按 Ctrl+C 后继续这次文件搜索 / 查词、面板位置比例（贴左上 / 正中 / 越界夹回）、修饰键单键触发且抬起无幻影、深色主题前景色。

## v1.3.2 — 搜索指令里同一个站点只剩一条，链接不再重复

- **同一站点的重复链接被合并**：升级到 1.3.0 时换了 QuickSearch 的引擎表，几个老关键字（`ba` `db` `re` `st` `tw` `wa` `so` `me`）被新站点占用，老条目却保住了原来的链接 —— 于是「豆瓣」两条一样的链接、其中一条还挂着 DBLP 的图标；Reddit、Stack Overflow、Twitter、WolframAlpha、搜狗、韦氏词典、百度备用都是同一个毛病。引擎表版本 → 8：先按「域名 + 路径」找出同一站点的条目，留下图标正确的那条，撞名的旧条目清掉，被腾出来的短关键字由内置表补回（`db` 恢复成 DBLP、`ba` 恢复成 Bandcamp、`so` 恢复成 360）。
- **改过名的老关键字一并归并**：`gg`（老版的 Google）与内置的 `go` 链接、图标、备注一模一样，现在只留 `go`；用户自己另配、备注不同的同站条目照旧保留。
- **图标按站点校正**：图标为空、或图标属于别的站点（豆瓣挂 DBLP、搜狗挂 360）的条目改回本站图标；用户自填的图标路径一律不动。
- **自检 6488 项，0 失败**（上一轮的 band 宿主断言在本机也只是环境问题）。新增「Qbar 图标」一组 6 条：撞名条目被合并、用户另配的保留、被腾出的关键字补回内置站点、没有关键字被别的站点占着、去重幂等。

## v1.3 — 版本号重新归一到 1.3；Qbar 文件搜索整体升级（语义层 + Everything 内核）

> 版本号从 1.7.x 统一改成 **1.3**（重新起号，1.7.7 之后不再续号）。功能上是 1.7.7 的延续，没有删任何能力。

- **文件搜索内核换成 Everything**：客户端与 SDK 都打进本程序、按便携模式释放到数据目录，不写注册表、不碰用户自己装的那份；索引和检索全交给它，本地索引快照只留作自检与基准对照。
- **Listary 式语法**：`doc:` `pic:` `video:` `audio:` `file:` `folder:` 过滤器关键字（chip 显示、Esc 清除）、`ext:pdf;docx`、`date:week`、`size:10mb..1gb`、`"带 空格"`、`-ext:tmp` 否定、`wfn:` `regex:` 透传；输入里的 `(` `|` 等特殊字符不再把查询搞崩。
- **过滤器改名不再破坏旧写法**：六个内置过滤器保留出厂关键字作别名（真实配置里被改成 wd/tp/sp/yp/wj/wjj 也照样认 `doc:`），停用开关真的会停用。
- **优先级与本地重排**：目录/文件名正则规则给出 High/Normal/Low/Ignored/DoNotIndex，剔除有原因提示；2000 条候选窗口上本地打分重排。
- **命令系统**：`keyword 参数` 拉起外部程序（占位符、提权、静默、工作目录），内置 cmd / powershell / 新建 / 复制路径 / 查词（ol，装了欧路直连、没装开网页词典）。
- **分面、空查询默认列表、历史**：类型/时间桶计数（标注本页统计）、最近/收藏/常用命令、按月 JSONL 历史。
- **拼音与子序列**：轻量 CJK 名字索引（全拼 + 首字母），窗口内模糊兜底；构建进度可见、可取消。
- **查询调试面板**：Ctrl+D 看「用户输入 → Everything 查询串 → flags/sort/max → 命中数 → 各阶段耗时」。
- **两个现场诊断开关**：`--settings-dump`、`--qbar-command "ol hello"`。
- **自检 6465 项，0 失败**；`--qbar-bench` 20 条端到端 p95 26–33ms、翻译 15–20µs/次。

## v1.3.1 — Qbar 的图标全部对得上：豆瓣、爱奇艺等 79 张重做，Gmail / Yahoo Japan 不再空白

- **23 张对不上的图标按真实标识重画**：此前豆瓣是「白底绿框一个豆字」、爱奇艺是「中文横版 logo 带 VIP 角标」，跟真实标识差得远。现在豆瓣＝墨绿圆角底 + 白豆形、爱奇艺＝纯净 iQIYI 台标、京东＝红底白 Joy 狗头、优酷＝蓝渐变、知乎＝蓝底知乎、B 站＝蓝电视，另有百度网盘、懂车帝、eBay、Flickr、SoundCloud、Google Drive、Gemini、Genius、Giphy、Maven、Microsoft Store、咪咕音乐、维基文库，以及牛津／柯林斯／剑桥／Free Dictionary 四本词典。
- **补齐 56 个原本没有图标的站点**：Netflix、Disney+、Prime Video、Telegram、Slack、Notion、Figma、Miro、Trello、Asana、Canva、Zoom、Medium、Discord、Instagram、Naver、Bloomberg、Forbes、纽约时报、The Guardian、经济学人、哈佛商业评论、Harvard、MIT、Stanford、Kaggle、Codeforces、洛谷、牛客、ModelScope、AWS、Azure、阿里云、华为云、腾讯云、Cloudflare、Vercel、Netlify、Apple、Microsoft 365、Teams、Windows、Bing、爱范儿、36氪、腾讯网、微信、携程、滴滴、12306、Airbnb、Booking.com、酷狗音乐、喜马拉雅等。资源目录现 349 张 64×64 PNG，全部随程序打包，不依赖网络。
- **内置网址不再靠临时抓 favicon**：128 条内置网页原来每次都按站点现抓 favicon —— 抓不到就退回首字母方块，抓到了也常是别家的旧图（豆瓣给整站绿色方块、爱奇艺给带中文的横版 logo）。现在每条都自带 EngineIcon（`BuiltinWebVersion = 3`），升级时自动迁移旧配置，断网、换网、清缓存都不会再变回错图。
- **Gmail / Yahoo Japan 不再空白**：这两条老条目的 IconPath 指向早先版本渲染的 `%LocalAppData%\CapsLockPlus\icons\gmail.svg`、`yahoo.svg`，文件早就随升级没了，Qbar 里一直只剩一个字。引擎表版本 → 7：迁移时清掉这类死路径并按站点补内置图标（Gmail → 新画的彩色 M，Yahoo Japan → 红色 Y!；全球站 Yahoo 仍是紫色 Y!，两套标识不混用）。判据是「路径以 .svg 结尾、文件确实不存在、父目录叫 icons」——用户手填的 png/ico 路径一律不动。
- **清掉 6 张没人引用的图标**：百度翻译、搜狗翻译、谷歌翻译、DeepL、PyPI 搜索、新浪财经 —— 对应引擎早在 4.5.10 就退场了，图还留在资源目录里。另有 14 个知名站点的旧 favicon 缓存（`icons/web` 下的 douban / iqiyi / youku / bilibili / jd / zhihu / ebay / microsoft / gemini / pan.baidu / waikanstore）一并删除。
- **自检 6468 项，6464 通过**：4 条失败全是横条 band 宿主断言（`CreateWindowInBand(band 16)` 返回 Win32 错误 5），与图标无关。新增「Qbar 图标」一组 9 条断言：死路径被清空、按站点补图、Yahoo Japan 不用全球站紫色、用户自填路径不动、两张新图能从资源里取到。

## v1.7.7 — 改了过滤器关键字，doc: 也照样能用；停用开关真的会停用

- **改名不再破坏旧关键字**：以前把「文档」的关键字从 doc 改成 wd，`doc:` 就永久查不到东西（真实配置里正是这么用的：wd / tp / sp / yp / wj / wjj，于是 `doc:` `file:` `folder:` 全都降级成搜字面量、命中 0）。现在六个内置过滤器各自保留出厂关键字作为别名，`doc:` 与 `wd:` 指向同一条，chip 上仍显示用户改过的名字。别名只挂在内置项上、不写进设置，所以设置文件不会多出「看不见的过滤器」。
- **停用开关现在真的生效**：以前合并内置项时把 `Enabled` 写死成 true，点一下开关刷新又弹回来，内置项还会继续参与查询。现在停用项留在列表里、`Enabled` 听用户的；停用后 `doc:` 整条忽略（既不展开扩展名，也不降级成去搜 `doc:` 这个字面量）。
- **两个现场诊断开关**：`--settings-dump` 打印程序**实际读到**的设置（加密/解锁状态、用户层过滤器、合并后的过滤器、命令、优先级规则、选项）；`--qbar-command "ol hello"` 只解析命令不执行（命中哪条、模板原文、占位符展开结果、程序是否存在、裸程序名能否被 shell 按 PATH 解析）。排「设置页看着配好了、搜索却不认」不用再猜。
- **自检 6465 项，0 失败**（本轮新增/改写 5 条过滤器断言：旧关键字别名仍指向同一条、改名后 `doc:` 仍展开 49 个扩展名、停用后仍列出且 Enabled=false、停用后整条忽略且不降级）。

## v1.7.6 — 欧路查词能绑键了、选词取词只有一条路

- **查词进了两个动作分类**：「直接搜索」多出 `词：欧路词典`（取当前选中的词，直接送词典：装了欧路就 `eudic.exe -w 词`，没装就在浏览器打开网页词典并明确说一句）；「Qbar 搜索」多出 `Qbar：欧路词典`（取词后打开 Qbar 面板并挂好「查词 ×」chip，接着打别的词、换过滤器都行）。两条都不用先记住 `ol`。
- **查词只剩一个出口**：以前「内置找欧路」「用户指定程序」「开网页」散在三处，行为各不相同（参数模板被绕过、提示文案各写一份）。现在统一到 `DictionaryLauncher`：用户在命令卡里改的程序 / 参数 / 工作目录优先，参数留空才补出厂 `-w "{query}"`，定位不到程序才回落网页词典。自定义成别的词典（比如 `Path=D:\dict\user.exe`、`Parameter=--word {query}`）也照走。
- **取词逻辑统一**：搜文件与查词共用同一段取词（三层失败提示按权限分级、超长按代理对安全截断、取不到就说「先选中它再按这个键」），不再各写一套。
- **自检 6449 项，0 失败**：新增 13 条（两个动作存在且分类正确、词被 trim 后交给面板、没装欧路走网页且地址编码中文、装了欧路走命令且参数补出厂模板、用户指定程序优先、空词不启动进程）。

## v1.7.5 — 右键缩放能同时变宽变高、文件搜索过滤器可以直接绑键

- **修「右键缩放有时候只能上下、有时候只能左右」**：根因不是选边算错，而是九宫格里「边带」各占 38%、中间带只剩 24% —— 抓点落进「一条边 + 一轴中间带」的十字区（约占可抓面积 42%）时，那一轴本来就被锁死。边带是看不见的，用户没法主动避开，于是体感是「有时候」。现在按手势纠正：只对「一轴在中间带」发力，位移超过阈值（默认 60 物理像素）就把那一轴收养成对应方向，此后两轴一起跟手。可在 ini 里用 `resizeBothAxes=false` 退回纯九宫格行为。
- **新增诊断命令 `--holddrag-config`**：打印现场的按住拖拽配置（触发键、长按阈值、设备限定、左右中键动作、CenterFraction / ResizeCenter…），并对九宫格 9 个抓点逐个演算「两轴同变 / 单轴 / 换成移动」，排障不用再靠猜。
- **文件搜索过滤器可以绑键了**：「Qbar 搜索」分类多出 `qfilter:<过滤器>`（按一下就打开面板并挂好「文档 ×」chip，等于打 `wd` 再按空格）；「直接搜索」分类多出 `fsearch:<过滤器>`（取当前选中的文字，按这个类型打开面板去搜）。只注册开着的过滤器；过滤器被删/改名后会明确说「找不到这个过滤器」，不会静默无反应。
- **自检 6435 项，0 失败**：新增 24 条（按住拖拽 6 条几何 + 1 个 E2E 场景；过滤器动作 6 组断言）。

## v1.7.4 — 文件搜索窗口有圆角并跟随系统深浅色、分面栏铺满、过滤器改名不再「多出一条」、Qbar 不再记忆上次的过滤器

- **文件搜索窗口有圆角了**：以前 WindowChrome 的圆角写死 0，窗口是直角，跟系统里其它窗口对不上。现在交给 DWM 画（DWMWCP_ROUND），并保留承载圆角的那圈 1px 边框；验证靠屏幕拷贝，因为圆角属于合成器那一层。
- **跟随系统白夜**：窗口接上 ThemeManager，切深浅色时标题栏、边框、正文一起变；深色下不再顶着一根白条。
- **筛选 / 最近修改铺满高度**：两栏都改成均分（UniformGrid），小窗 860×520 也能看全 7 个类型桶 + 6 个时间桶，大窗也不会在底部留一大片空白。
- **修「把文档关键字改成 WD，列表里还是 doc、还多出一条」**：过滤器合并改成先认 Id 再认关键字。改名后仍是一条、旧关键字失效、`WD + 空格` 也能变成 chip 并把 WD 从输入框切掉（以前 WD 会留在框里）。关键字撞车在设置页直接拒绝保存。
- **Qbar 不再记忆上一次的过滤器**：关掉面板再打开一定回到空查询（以前会带着上次的「文档搜索」）。
- **内置命令（含 ol）的程序/参数/工作目录全部可编辑**：ol 点开就能看到 `-w "{query}"`；用户自建的 ol 参数为空也会补上默认模板。
- **索引卡按钮随状态变化**：Everything 已经运行时显示禁用的「Everything 已启动」，不再让你点「启动 Everything」。
- **自检 6401 项，0 失败**：新增 4 条断言（改名后仍 6 条、旧关键字失效、`WD` 触发同一条过滤器、用户自建 ol 补默认参数）。

## v1.7.3 — 查词命令带上 -w 参数（以前参数是空的，欧路只会被打开不会查词）

- **ol 的出厂参数补成 `-w "{query}"`**：欧路词典不带 `-w` 只把自己打开、不查词，而以前内置 ol 的参数框是空的、`-w` 写死在代码里 —— 设置里看着像没配，用户也没法改成别的写法。现在参数就在命令卡里，可见可改。
- **旧的空参数会自动补回来**：1.7.2 及更早保存的配置里 ol 的参数是空字符串，加载时补成默认模板，升级上来点回车照样带词查。
- **两条路走同一套执行**：以前「内置找欧路」绕开参数模板直接拼命令行，「用户指定程序」走模板，行为不一致。现在都走 `QbarCommandStore.Execute`，参数模板、工作目录、提权、静默的效果一致；参数留空才兜底默认值。
- **自检 6397 项，0 失败**：新增 3 条断言（出厂参数等于 `-w "{query}"`、模板展开成 `-w "hello"`、老配置空参数被补成默认）。

## v1.7.2 — 过滤器打个空格就生效（不再记冒号）、文件搜索窗口两栏各占一半、列头跟全局 UI 统一

- **过滤器改成「关键字 + 空格」**：以前必须写 `doc:`，现在打个 `doc` 按空格就立刻变成输入框左侧的「文档 ×」chip，后面接着打的词就是"在这类文件里搜"。老写法 `doc:` 照样认，两条路解析到同一个过滤器；顺序上引擎关键字（cmd / psh / ol…）仍然先赢，同名时行为与以前一致。
- **文件搜索窗口左栏两半等高**：「筛选」与「最近修改」各占一半，1180×600 的小窗里 7 个类型桶 + 6 个时间桶全部可见，不再出现"上面一大片空白、时间桶贴底"。
- **列头跟全局 UI 统一**：系统灰渐变表头换成透明底 + 一条下边框 + 11.5px 三级色 + 左对齐，数字列（大小）右对齐；拖动列宽的小把手平时透明、指上去才显一条淡线。列宽重新分配（名称 280 / 路径 480 / 修改日期 118 / 大小 84），长路径只省略路径本身，不会把滚动条挤掉。
- **内置 Everything SDK/客户端复核**：`--everything-status` 显示「DLL 来源: 内置」，DLL 与客户端都在数据目录 `everything` 下释放，换一个数据目录也会先释放再加载 —— 用户机器不需要另装 Everything。
- **自检 6394 项，0 失败**：新增 6 条过滤器触发断言（doc / doc: / DOC 命中，带词与普通词不抢空格）。

## v1.7.1 — 展开窗口用资源管理器真图标、分面栏压到小窗也全见、欧路查词真的能用（定位改走开始菜单/注册表）、内置命令全字段可编辑

- **展开窗口的图标换成资源管理器的真图标**：以前名称列只画一个字形，docx / pdf / exe 长一个样。现在 18×18 图标位绑定 ShellIcons 解析结果，Segoe 字形留作兜底；只为滚动到可见的行取图（缓存命中同步设，否则后台解析后回调），2000 行不会卡。
- **分面栏压行高，小窗也能看全**：新增紧凑行样式（分面行 46→30px、结果行 42→30px），同时去掉「类型/时间」两块的高度上限。1180×600 的小窗里 7 个类型桶 + 6 个时间桶全部可见，「最近 30 天 / 365 天 / 更早」不再被裁掉。
- **欧路查词真的能用**：根因是**找不到程序**——欧路装在 D:\software\eudic 这类非默认目录时，旧实现只扫 PATH 与 Program Files，直接回落到网页词典，看起来像"没实现"。现在依次查 PATH → App Paths 注册表（HKLM/HKCU × 32/64 位视图）→ 开始菜单快捷方式（自己解析 .lnk 目标）→ 常见目录；命令编辑器会直接写"已检测到欧路词典：<路径>"。`eudic.exe -w hello` 实测拉起欧路并显示 hello。
- **ol hello 不打空格也能查**：以前必须先打空格把 ol 变成标签。现在输入框里直接写 `ol 词` 也会走查词（按命令关键字前缀匹配，要求关键字后面是空白或到头，避免 old / olive 误判）。
- **删掉外部 Everything 客户端**：内置 Everything 已接管检索，之前为了验证在 D:\tmp 起的便携副本连同目录一起删除，索引库（约 64 MB）迁到数据目录下由内置客户端使用；`--everything-status` 显示 1.4.1 / 索引已加载 / 管理员 / ext:exe 5 条（总 11222）。
- **内置命令全字段可编辑**：程序、参数、工作目录、选择程序一律可填可改（以前内部动作被整片禁用）。内部动作留空走软件自己的实现，填了程序就改成启动它（参数、工作目录、提权、静默照常生效）。命令卡补了「工作目录」的说明：程序启动时所在的文件夹，写 {current_folder} 就是当前选中的文件夹，留空用系统默认。
- **排障入口**：`--dict 词` 现在先打印欧路词典的四层定位表（PATH / 注册表 / 开始菜单 / 常见目录）再打释义，"查词跑到网页"这类问题一眼能定位。
- **自检 6388 项，0 失败**：新增 4 条词典定位断言（快捷方式与文件名识别、非 exe 不算、命中路径必须存在、解析不存在的 .lnk 返回 null 而不抛）。

## v1.7.0 — 搜索窗口分两趟取（先按文件名出结果、几乎没结果时再补扫路径）、命中高亮直接用 Everything 的标记、wfn:/regex:/content: 各有明确去向

- **快了，但快在「绝大多数查询」上**：Everything 的 MatchPath（词也能命中路径）开着会为每个候选多扫一遍路径 —— 本机 115 万条索引实测端到端 p95 从 34.7ms 涨到 56–63ms，超了 50ms 预算。现在分两趟：先只按文件名取窗口（6–21ms），候选少于 8 条时才补一趟路径匹配并按路径去重合并（多花约 25–30ms，只发生在「几乎没搜到」的时候，那正是用户想按文件夹名找一个具体文件的时候）。调试面板的后端一行会注明「（含路径补扫）」。
- **命中高亮改用 Everything 自己的标记**：请求 Everything_GetResultHighlightedFileNameW，解析 U+0001/U+0002 包住的区间，界面按区间加粗下划线。这样高亮的字符与 Everything 的匹配规则永远一致（自己算子串会出现「有结果但没高亮」）。本地索引兜底时才用自带的子串匹配。
- **wfn:*.pdf 现在真的有结果**：此前为了「glob 语义不完全等价」没把它下发给 Everything，结果是查询里只剩 wfn: 时 Everything 收到空查询、窗口 0 条候选，本地复核再严也筛不出来。现在下发，并在复核阶段用同一套 glob 再校验一次。
- **正则查询按两种情形分流**：整条查询就是一条正则时，原样下发给 Everything 并只对这一条开全局正则开关（regex:^rep.*\.docx$ 实测命中 report-2026.docx）；正则混着普通词或 ext: 时改由本地快照执行 —— 全局正则开关会把普通词也当正则解释，混着算结果必错，界面会如实写「本地索引」并说明原因。
- **content: 不再假装搜了内容**：两条后端都没有内容索引，原来这个词被接受但什么都不筛（用户看到全盘结果）。现在降级成普通文件名检索，调试面板标黄写「content: 无内容索引，已按文件名检索」。
- **自检 6382 项，0 失败**：新增 wfn 下发、纯正则原样下发无引号、混合条件返回 false 且给原因、content 降级、高亮解析 4 条、优先级作用域 5 条、标题切段 5 条（含负数起点/重叠区间的边界）。
## v1.6.1 — 展开窗口能按列排序、表头靠左；查词结果的徽标不再写成「计算」；修 Everything 关掉时仍列出本地命中

- **展开窗口可按列排序（新）**：点「名称 / 路径 / 修改日期 / 大小」任一表头排序，再点切正序/降序，第三次回到相关度序。日期和大小按原始值排（不是按显示文本 —— 否则 "2026-1-9" 会排在 "2026-07-08" 后面、10 MB 会排在 9 KB 前面），同值时保持原来的相关度顺序，不会每次筛选都跳一遍。
- **展开窗口表头左对齐**：表头原来居中、内容左对齐，扫读一整列时眼睛要来回找；统一靠左并把光标改成手型，让人看得出来能点。
- **查词结果的行徽标**：之前借用了「算式」的归类，于是每行释义右边都写着「计算」；新增词典归类，徽标显示「复制」，回车复制词条/释义，提示语改成「Enter 复制结果」。
- **修：Everything 没运行时仍列出本地索引的命中**：后端判定为不可用时，增强路径（拼音/子序列）还在读本地快照，界面一边说"不可用"一边给出 24 条结果，且这些条目没有大小/日期（分面全落到「更早」）。现在后端不可用就不跑增强，列表只显示一条「Everything 没在运行，文件搜索暂时用不了」，点它直接拉起 Everything。
- **自检 6365 项，0 失败**：新增排序 6 条（大小/日期按值、同值稳定、rank 不改动、目录 -1 排在文件之后）。

## v1.6.0 — 「文件搜索」变成能用的管理面板（过滤器/优先级表格 + 逐条开关）、Qbar 结果可展开成 Listary 那张表、内置 `ol` 查词开箱可用

- **「文件搜索」标签重排**：卡片顺序改成 索引与后端 / 过滤器 / 优先级 / 命令 / 语法与调试；切过去时面板跨两列铺满、右栏折叠，不再和 360px 的编辑栏抢地方。
- **过滤器改成表格**：一行是一个过滤器 —— 名称+图标 / 关键字 chip / 扩展名 / 搜索范围 / 开关。内置 6 类（doc 49 项、pic、video、audio、file、folder）分在「文件类型」组，不可删但可覆盖；自定义在下面一组，可增删。`file:` 没配扩展名时显示「所有文件」或「目录」，不再是一个看着像配错的「（未设置）」。
- **优先级改成四组表格**：高优先 / 正常 / 低优先 / 从搜索结果中排除。内置 16 条照 Listary 默认表逐条列出（3 条正常、8 条系统目录降权、5 条文件名正则），每条一个开关，关掉即从规则集移除；「低优先」组首行是「默认不展示系统及隐藏文件的搜索结果」（默认关，保持与旧版一致）。高优先为空时给提示行而不是一片空白。
- **命令管理卡**：内置命令与自定义命令分两组，行内显示关键字 + 标题 + 程序/参数，下面直接编辑关键字、程序、参数模板、工作目录、管理员、静默。
- **内置 `ol` 查词**：Qbar 输入 `ol 词` 直接查。装了欧路词典就 `eudic.exe -w "词"`（先扫 PATH，再看 Program Files / LocalAppData 四个默认位置），没装就打开 `dict.eudic.net` 对应词条并提示一句。以前这条命令要靠用户自己配 Path，配不到就"找不到程序"。
- **Qbar 结果可展开**（右上角按钮）：1120×720 的窗口，左栏是类型 7 桶 + 时间 6 桶的分面计数，右栏是 名称 / 路径 / 修改日期 / 大小 四列表格，虚拟化滚动，双击或 Enter 打开、Esc 清筛选。
- **修复：展开窗口整列显示类型名**：行模型是 private 嵌套类且用字段，WPF 绑定静默失败退回 `ToString()`。改成 public 类 + 自动属性。
- **修复：展开窗口有表头没有列**：ListBox 的 `RowItem` 模板只有裸 `ContentPresenter`，套到 ListView 上会绕过 GridView。新增 `RowItem.Grid`（`GridViewRowPresenter` + hover/选中底色）。
- **修复：大小列空、时间分面全落「更早」**：普通关键词走的那条扫描路径自己拼了 `FileSearchHit`，把大小/日期丢成默认值。改走 `EmitFileHit`，与过滤器路径取同一份快照元数据。
- **自检 6334 项，0 失败**；渲染回归新增命令卡与展开窗口两张图（以前这两块没有任何图）。

## v1.5.0 — Qbar 命令能当标签用（ol + 空格 直接查词）、自定义命令进「直接搜索」可绑键、设置新增「文件搜」标签集中管理过滤器与优先级、按住拖拽可吞触发键、四角缩放恢复两轴同时调整

- **命令标签（新）**：Qbar 里输入自定义命令的关键字再按空格，关键字变成「欧路词典查词」这样的标签，后面打的字全部当 `{query}`；回车执行走 `QbarCommandStore`，`Parameter` 模板、`RunAsAdmin`、`Silent`、工作目录都照旧生效。标签解析顺序是 网址 → 程序 → 搜索 → 命令，`bd`/`gh` 这些老关键字不受影响。
- **「直接搜索」里能用自定义命令（新）**：每条配了程序的 Qbar 命令都会在「直接搜索」分类里生成一项，绑一个键就能"选中文字 → 按键 → 交给这条命令"。取词沿用三级兜底（UIA → 选区监听器 → 请按 Ctrl+C），超长选区按 2000 字符截断，命令被删掉时提示「找不到这条命令」而不是静默失败；`newFile` 这类没有程序的内部动作不会出现在下拉里。
- **设置新增「文件搜」标签**：「搜索指令 / 文件搜 / 启动程序 / 常用网址 / 固定项」五栏，索引与后端、过滤器（内置 5 类不可删可覆盖 + 自定义增删）、优先级（目录 + 文件名正则 + 档位）、语法与调试集中在这一页；切过去时跨两列铺满，不再挤在 360px 右栏里。优先级列表空的时候有说明文案，不再是一片空白。
- **按住拖拽：吞掉触发键（新开关，默认关）**：把 Enter 这类键设成触发键后，原来按下会同时送一份给前台窗口；打开「吞掉触发键」后这一下被软件吃掉，只有"按下没拖动"的轻点才会补发。设置 → 按住拖拽可开关。
- **按住拖拽：四角缩放恢复两轴同时调整（修 bug）**：九宫格选边原来切两刀，第二刀把两个轴都归中，再按对角线只挑一个轴，于是右键拖四角永远只能改宽或只能改高。改成只切一刀：两轴都落在边带＝四角，宽高同时变；落在一条边＝单向；落在中心带才交给「缩放中心」的扩展策略。
- **自检 6327 项，0 失败**：新增命令标签 6 条、直接搜索命令 9 条、四角选边 5 条；「直接搜索动作数 = 全部引擎数」改成只数 `search:` 前缀，自定义命令不再把它顶红。
- **本地化**：en-US 补 99 条（文件搜标签 + 命令相关文案），并把两条英文示例里的中文路径/词例换成英文，英文包不再残留汉字。

## v1.4.0 — Qbar 文件搜索升级为「语义层 + Everything 后端」：过滤器语法、优先级规则、命令系统、分面/历史、拼音与模糊、默认管理员启动

- **查询语义层（新）**：`doc:` `pic:` `video:` `audio:` `file:` `folder:` 六个内置过滤器（可自定义），`ext:pdf;docx` / `size:>1gb` / `size:10mb..1gb` / `date:week` / `date:2026-07` / `"带空格 短语"` / `-ext:tmp` 全部翻译成 Everything 语法；输入里的 `(` `|` `"` 等特殊字符当普通词时自动转义加引号，不再"输入一个括号就查不到东西"。
- **Everything 后端（新，可选）**：动态加载 `Everything64.dll`（不捆绑、没装就安静降级），取候选窗口 2000 条后逐条复核 + 本地打分重排；设置 → 搜索语义层可关掉「优先用 Everything 取候选」回落到本地索引快照。断网/未装/索引未加载都有明确文案，不弹错误风暴。
- **优先级规则（新）**：`High / Normal / Low / Ignored / DoNotIndex`，规则 = 目录子树 + 文件名正则；内置默认包把 `%SystemRoot%`、`AppData`、`Windows.old`、`~$` 等降权；Ignored/DoNotIndex 不进结果但底部明确提示「有 N 条被规则隐藏，查看原因」，规则改动即时生效（不重建索引）。
- **命令系统（新）**：`keyword 参数` 拉起外部程序，支持 `{query}` `{current_folder}` `{action_path}` `{action_path:parent}`；`runas` / `silent` / 工作目录都可用；内置打开 cmd、管理员 powershell、新建文件/文件夹、复制路径、上一级、刷新索引状态。命令行与普通搜索结果并列显示，互不吃掉。
- **查询调试面板（新）**：Ctrl+D 打开，逐层显示「用户输入 → 归一化 → token → 最终 Everything 查询串 → flags/sort/max → 命中数 → 翻译/检索/重排耗时」，排障不用再靠猜。
- **分面 / 空面板 / 历史（新）**：类型与时间桶计数（明确标注"本页统计"）；空查询列最近打开 + 常用命令，不再列出全盘文件；选择行为写 JSONL（按月），供建议排序使用，不参与文件结果重排。
- **拼音与模糊（新）**：轻量 CJK 名字索引（自带 TinyPinyin，不联网），`yh` → 银行、`yinhang` → 银行；`rprt` 这类缩写走窗口内子序列；索引后台构建、可取消，实测 10480 条 / 61 ms / 2.89 MB。
- **默认以管理员模式启动**：键盘钩子要收提权窗口的按键就必须同完整性级别；设置里可关，`--noelevate` 与 `CLP_SKIP_ELEVATE=1` 可临时逃逸，所有诊断命令一律不触发提权。
- **新增诊断命令**：`--everything-status`（DLL/版本/索引/管理员/试查耗时）、`--qbar-query <文本>`、`--qbar-bench`（翻译开销、20 条端到端 p95、2000 候选重排、CJK 索引构建、与旧入口的命中数比对）。
- **实测**：翻译 3.0 us/次；端到端 p95 54.5 ms（Everything 后端，115 万条索引）/ 39.2 ms（本地后端）；2000 候选重排中位 4.23 ms；自检 6286 项 / 0 失败。详见 `docs/qbar/TESTING.md`。
## v1.3.1 — 按住拖拽在 kelivo 这类"慢窗口"上不再卡成幻灯（写窗口搬出钩子回调）、手势轨迹自动掰直并整理成标准图形、认出后先换图再执行、Qbar 空面板先给最近打开、窗口绑定管理整套删除

- **按住拖拽：慢窗口把低级钩子堵死，光标一卡一卡、窗口闪、只有 Esc 能停（真根因）**：几何计算和 `MoveWindow` 以前全在低级鼠标钩子回调里同步跑。`MoveWindow` 对目标进程是**同步 SendMessage**（`WM_WINDOWPOSCHANGING` / `WM_SIZE`），kelivo 这类 Flutter/Electron 自绘窗口一次 `WM_SIZE` 要一百多毫秒 —— 钩子被堵在那儿，系统就把鼠标事件一格一格地放，用户看到的是"鼠标以很慢的速度移 + 窗口一直在闪"；堵到低级钩子超时（默认 300ms）系统直接把钩子摘掉，松开事件再也收不到，`_action` 一直非 None，于是"只有按 Esc 才停"。修法：新增专用写入线程（`WriteLoop`/`TickOnce`，`WriteIntervalMs=16`、`WriteIntervalMaxMs=200`），钩子回调只记 `_pendingPoint` + `RequestFrame()` 立刻返回；写窗口改 `SetWindowPos(..., SWP_NOZORDER|SWP_NOACTIVATE|SWP_ASYNCWINDOWPOS)`（失败才退回 `MoveWindow`），并对目标做背压（上一帧还没吃下就不叠请求）；`WM_EXITSIZEMOVE` 由 `PostExitSizeMove` 丢线程池（以前松手那一下同步等它，实测被堵 215ms）；松手时补最后一帧，窗口不会停在半路。
- **同一个根因的实测对照（150ms `WM_SIZE` 的窗口，25 次注入移动）**：旧 1.3.0 —— 每次移动平均 **38.5ms**、最差 **157.6ms**，右键松手那一下 **215ms**；新版 —— 平均 **1.3ms**、最差 **4.5ms**、松手 **1ms**，窗口尺寸照样跟到底（`deltaX=150`）。kelivo 真窗口实测：右键拖 120px，窗口正好长 120px（`deltaX=120`），位移与松手都干净。
- **顺手补的一处回归**：写入线程取代原来的 100ms 补帧定时器之后，"只挪光标、不发事件"的拖动（脚本 `SetCursorPos`、远程桌面一类）就完全不动了 —— 低级钩子只看得到真实鼠标事件。现在写入线程按 `IdlePollMs=50` 空闲轮询光标（等价 AltDrag `hooks.c:1999-2008` 的 `MOVE_TIMER`），并按 `_writeIntervalMs` 抽帧；`--drag-e2e` 的位移从 (0,0) 恢复到与 1.3.0 一致的 (65,48)。
- **手势画出来的形状自动掰直（竖线拉直、横线拉平、C/Z/L 更像字母）**：新增 `Core/Gestures/StrokeCanonicalizer.cs` —— 按转角切段 → 合并共线段 → 主方向吸附（轴 ±22°、对角 ±12°）→ 相邻段正交化 → 按弧长 4px 重采样 → 从同一起点重建折点。为了"掰直之后还得认得出用户手划的那一笔"，加了双守门：方向串（`GesturePattern.FromPoints`）必须完全相等，双向偏差不得超过 `Clamp(长边*0.15, 3, 160)`，任一不过就整条退回原始轨迹。模板侧与手绘侧在 `GestureEngine.StrokeOf` 唯一汇合点校正一次，详情页缩略图/回放也显示校正后的形状。自检 34 条（8°/10°/12° 歪线吸附、45° 斜线不被掰成水平、30° 斜线保持原样、Z 形每段严格正交、128° 那种会被读成 `↓` 的段必须原样返回）。
- **Qbar 空面板先列最近打开的项目**：新增 `Core/Qbar/RecentTargets.cs`（文件/文件夹/网址/程序四类，落 `recent-targets.json`，上限 40 条、大小写不敏感去重前移、300ms 防抖写盘、损坏当空列表）；打开网址/文件夹/文件/程序成功后各记一笔，Qbar 空面板按「设置 → Qbar → 外观 → 空面板先显示最近打开的项目」（默认 **5**，0~20，0 = 不显示）插在最前面，带「最近」徽标；**只在直接唤出 Qbar 时出现**，带搜索引擎或带关键字唤出时不显示。
- **窗口绑定管理整套删掉**：Qbar 的 `/bindings` 入口与 `openBindings` 分支、托盘那条「窗口绑定（按键映射页）」、`AppSettings.WindowSlots`、`WindowSlot.cs`/`WindowSlotBinder.cs`、动作 `bindWindowSlot`、`Caps+Alt+1…0` 十条默认绑定、语言条目与 README 章节一起删；老配置里的 `bindWindowSlot` 读配置时洗成「什么都不做」。切换窗口（`winBind`）保留 —— 它是按键映射里的普通动作。
- **Qbar 文件右键「属性」打不开**：原来走 `Process.Start(Verb="properties")`，Shell 直接拒。现在单独起一条 STA 线程调 `ShellExecuteExW` + `SEE_MASK_INVOKEIDLIST`（属性表是模态的，堵在界面线程会冻住 Qbar），失败才提示"打开属性失败"。
- **手势详情里的录制按钮只留「重新录制」四个字**：去掉"按住鼠标键画一笔（重新录制）"那串括号，帮助文案同步。
- **设置窗标题栏和正文同色**：`WindowChrome.Apply/AttachTo` 多一个 `captionBrushKey` 参数，正文从头铺到底的窗口（手势设置、手势菜单、Lua 脚本）传 `Brush.Background`，顶上不再贴一条比正文亮/暗一档的横杠。
- **手势画完自动整理成标准图形（创建时美化）**：新增 `Core/Gestures/StrokeBeautifier.cs` —— 去抖平滑 → 等距重采样 → 转角切段 → 共线合并 → 主方向吸附（45° 倍数）→ 近似对称/闭合规整 → 圆角 → 等比归一化，输出 64 点模板；轻/中/强三档只改"整理力度"，命中阈值（0.05）一点没动。模板要过三道守门才落库：方向串（`GesturePattern`）与手势存档一致、识别器形状距离 ≤ 档位上限（0.040/0.055/0.075）、双向 Hausdorff ≤ 长边×（0.16/0.22/0.28）；不过就自动降一档，全不过保留原始轨迹并记日志。原始像素轨迹另存 `RawPath`，随时能一键恢复。美化只在创建/回填时算一次，触发路径零额外开销。
- **手势认出来之后先换成标准图形、再执行动作**：`GestureOverlayWindow` 新增三层模板笔（`TemplatePath`/`TemplateBorderPath`/`TemplateShadowPath`，笔刷、粗细、描边随轨迹一起走），`ReplaceTrailWithTemplate()` 把模板按包围盒等比映射到当前笔迹位置，做 140ms（0–600 可调）交叉淡入淡出；`GestureService.FinishHit` 等过渡播完才 `Execute` —— 否则动作打开的窗口会先把覆盖层压掉。关掉开关就保持手绘轨迹直接执行；「立即执行」手势走 `ImmediateHit`（ms=0 当场换图）。未匹配时仍按原逻辑淡出，不替换。
- **手势设置新增「手势美化」卡 + 详情页状态与两颗按钮**：设置里可调「创建时美化 / 美化强度 / 认出后替换 / 替换过渡时长 / 旧手势自动补算」，改完即时落盘；「重新美化」按当前强度重算一遍存量手绘手势，并统计"已规整 / 按低一档整理 / 保留原样"。手势详情里显示"模板：已美化（中）"或"原始轨迹"，旁边是「重新美化」「恢复原始轨迹」；`StrokeBeautifier.TemplateVersion` 一加，旧模板自动判过期、下次使用时重建。
- **自检 6139 项，0 失败**：新增手势美化 35 条（抖动 L/竖线/圆圈/涂鸦、重抖动回退与方向基准、落库与开关、回填/克隆、引擎取形、覆盖层替换）、轨迹校正 34 条、Qbar 最近项 19 条、写入线程"事件一返回窗口还没动、1.5 秒内追上、松手后不再动"等。

## v1.3.0 — 手势列表真的能按住拖了（丢捕获被冒泡误杀）、按住拖拽用过一次后手势不再全哑、右键缩放不再自己抖、主窗口圆角与标题栏统一、Qbar 文件右键列表原地变菜单

- **手势列表按住拖拽「完全没反应」（真根因）**：`LostMouseCapture` 是**冒泡**事件 —— `StartDrag` 里 `GestureList.CaptureMouse()` 把捕获从行按钮转给列表的那一瞬间，按钮"丢捕获"的那一下会冒到 `ItemsControl` 的 `LostMouseCapture="OnDragLostCapture"`，那里 `if (_dragItem != null) FinishDrag(null);` 立刻把刚立起来的拖动收掉，只剩列表顶上那根插入线。v1.6.3 起每一版都是这个毛病，所以"按住半天毫无反应"。现在 `OnDragLostCapture` 先判 `ReferenceEquals(e.OriginalSource, GestureList)` 与 `GestureList.IsMouseCaptured`，只对"列表自己丢了捕获"收尾；起拖延时已经是 400ms + 8px 位移门槛。真机实测：`StartDrag from=0 count=56` → `DragMove` → `FinishDrag from=48 insertBefore=0 dropAt=True`，第二行往上拖后首行变成「打开思源笔记」。
- **按住拖拽用过一次之后，鼠标手势全都画不出来**：`AltDragSink._triggerHeld` 是"按下置 1、抬起清 0"的跨线程旗子，可抬起那一下未必送得到（钩子被系统摘掉重装 / 安全软件拦 / 前台在拖动中被抢走），旗子留在 1 上，`GestureService` 里 `HoldDragHoldsTrigger()` 就一直让路 —— 只有重启能好。现在 `TriggerHeld` 没在拖的时候用钩子自己记的 `_triggerDown` / `_triggerEventTick` 复核一次（`TriggerStillHeld` 带 60 秒空闲兜底），确认早松了就自己把旗子放下并写一行探针。自检新增 `FakeTriggerForTest(latch, stillDown)` 钉住两种状态（真按着 → true；抬起丢了 → 自己松开且锁存位被清）。
- **在 kelivo 里右键缩放窗口，手松开后窗口还在自己抖**：`WriteWindow → MoveWindow` 会把光标"挤走"（目标窗口持有捕获、边框从游标身上挪过去），100ms 后的补帧定时器拿 `GetCursorPos` 跟 `_prevPoint` 一比就以为"用户动了"，于是再写一帧、再挤一次 —— 自激环正好 10Hz，事故日志里 19.7 秒把窗口从 2562 宽推到 4662（比屏幕 3866 还宽）；而那次 `up` 事件丢了，`_action` 一直非 None，只有 Esc 能停。现在：①`WriteWindow` 写完复查光标，被挤走了就把锚点 `_prevPoint` 跟着挪过去（`WriteWindow 写窗口把光标挤到了 …，锚点跟着走`）；②补帧定时器兼作"up 丢了没有"的体检 —— `ButtonStillDown` 连续两帧读到已松开就 `AbortLostMouseUp()` 自己收尾（只在真的按过物理键时武装，注入的拖动不受影响）；③新增「触发键已松开」「Esc 取消这次拖动」两行日志。真机验证：光标不动 → 整段零 WriteWindow；拖 60px 后冻结 2.5 秒 → 只写 2 帧、之后彻底安静（旧版同场景 10Hz 抖）。`--selftest` 里新增两条回归（锚点跟随、被挤出来的位移不再变成新的拖动）。
- **主窗口没有圆角、标题栏和侧栏两张皮、左栏与内容直来直去**：没有圆角的确定性原因是 `WindowChrome.Apply` 默认 `zeroFrame: true` 把 `DWMWA_VISIBLE_FRAME_BORDER_THICKNESS` 压成 0，而 Win11 的圆角正画在那圈边框上（源码注释里本来就写着）。现在新增 `WindowChrome.ApplyShell(window, dark)`（`zeroFrame: false`，边框色仍是 `ColorNone` 不会补出白线），`AttachBorderless` 与 `MainWindow.OnLoaded` 都改走它；主窗口根改成 `Brush.Sidebar` 打底、侧栏去掉那条 1px 竖线，右边（标题栏 + PageHost）包进 `ContentCard`：`Margin=8 / CornerRadius=16 / BorderThickness=1 / Background=Brush.WindowGradient` —— 标题栏本来就是 `Background="Transparent"`，于是和页面同处一张渐变卡片，割裂自动消失；最大化时 `UpdateContentCard()` 把边距与圆角收掉（`Margin=0 / CornerRadius=0 / BorderThickness=0`）。真机 DWM 实测 `frame=2 corner=2 border=0`，外角像素已是桌面色。
- **Qbar 文件结果右键：点下去列表原地变成那个文件的操作菜单**：不再弹原生 `ContextMenu`。「打开 / 以管理员身份运行（仅 .exe/.bat/.cmd/.lnk/.msi）/ 打开所在文件夹 / 复制 / 剪切 / 复制路径 / 属性 / 返回搜索结果」整批做成 `QbarKind.Command` 行原地替换结果列表，顶部出现完整路径抬头、输入框左侧图标变 ⋮、底部提示改成「↑↓ 选择    Enter 执行    Esc 或右键返回搜索结果」；`QbarResult` 新增 `Glyph` 让每一行自带图标，空的 `Badge` 现在整块收起（以前菜单行右边会剩一个空心胶囊）。Esc 的优先级也理顺了：菜单开着时窗口级 `OnWindowKeyDown` 先 `CloseFileMenu()`，再按一次才关面板。
- **右下角提示条回到 v1.2.12 那份观感**：主题卡片 + 22px 图标 + 13px 文字 + 圆角 12、无阴影、右下角留 10px，普通提示 1800ms、反馈类 900ms；`ToastStyle` 默认改成 `ShowBorder=false` / `BorderWidth=0.5` / `Color=""` 并带自己的 `MigrateVersion`，旧配置迁过来时把描边关掉。
- **「以管理员身份运行」时部分功能失效**：管理员进程注入普通进程的输入会被 UIPI 拦掉（`SendInput` 静默失败），而钩子这条路又因为两套进程权限不同时不时丢事件。新增 `Core/App/ElevationState.cs`（判定当前走哪条注入路径）、`InjectionBridge.cs`（管理员侧替用户按键）、`HookHostLauncher.cs`（宿主启动方式诊断）、`ElevationNotice.cs`（一次性说明）：`AppHost.Actions.ReportInjectBarrier()` 把 UIPI 拦截 20 秒节流后弹成提示条（不再"点了没反应"），`AppHost.HookHost.CheckHookTraffic()` 连续漏物理键且重装两次无效时走 `RestartSelfForHookRecovery`，`RestartUnelevated` 也能正常降回普通权限。
- **按住拖拽「只认这几台键盘」的三态**：光靠"空列表 = 全选"表达不了"一台都不认"，于是取消「所有键盘」后每台还亮着、逐台取消到最后一台又全打回来。现在配置里用哨兵 `none`（`AppConfig.NoDevice`，空串仍是"所有键盘"，老配置照读）：勾「所有键盘」→ 下面每一台都跟着打勾，取消它 → 下面全空、按钮显示「未勾选任何键盘」、提示写清"触发键按了也不会动窗口"；`ApplyDeviceToggle` 是纯函数（勾单台时若当前是全选就只留这一台；取消单台时若是全选就取"全部减去这一台"），`DeviceAllowed("none", …)` 直接 false，自检把每条分支都钉住。顺带修掉"none 被当成一台设备列出来显示『这次没接上』"。
- **自检 6015 → 6040 项，0 失败**：新增僵尸锁存两种状态、写窗口挤走光标的锚点跟随与补帧不自激、设备三态全分支、Qbar 菜单徽标收起等。
- 版本号 1.6.4 → **1.3.0**（按用户要求）。

## v1.6.4 — Qbar 文件搜索改成 Input Plus 自己的索引（不再需要 Everything）、引擎标签叉掉后不再只剩网页搜索、笔画平滑真的看得见、手势列表 400ms 起拖

- **Qbar 的文件搜索不再依赖任何外部软件**：原来那套是「随程序带一份 Everything 内核，第一次真搜时把它拉起来」—— 用户看到的不是「Input Plus 会搜文件」，而是「Input Plus 唤起了 Everything」。现在换成完全自研的 `Core/Qbar/NativeSearchIndex.cs`：后台线程扫一遍常用根目录（用户目录 + 重定向到别处的桌面/文档/下载/图片/视频 + `PUBLIC` + `Program Files`(`(x86)`) + `ProgramData`；**以管理员身份运行时自动加所有固定盘根目录**），目录用 `string[]`、文件名用一整块 UTF-8 `byte[]` + `int[]` 起止表 + `int[]` 所属目录，快照一次性替换、搜索只读不加锁。索引落在 `<数据目录>\file-index\`（`meta.txt` + `dirs.bin` + `names.bin` + `nameStart.bin` + `nameDir.bin`，每份先写 `.tmp` 再 `File.Move(overwrite:true)`，meta 最后落），12 小时后过期 —— 过期时**先载入旧索引让搜索可用**，再在后台重建，不会出现「重建期间搜不到东西」。真实规模实测（37.7 万文件 / 7 万目录）：首次建索引 27.2 秒、冷启动载入 44-59 ms、常规查询 12-24 ms、中文 32-56 ms、重建期间查询 254 次全部有结果平均 21.6 ms、索引占 25.9 MB、工作集 132 MB。跳过 `$Recycle.Bin` / `System Volume Information` / `WinSxS` / `servicing` / `node_modules` / `.git` / `.vs` / `obj` / `bin`（按整段名字比较，所以 `Robin` 这种正常文件夹不受连坐）与所有重解析点。上限 80 万文件 / 20 万目录 / 240 秒 —— 到了就停，宁可少覆盖也不把机器拖住。
- **Everything 从仓库和机器上一起退出**：`EverythingRuntime.cs`、`EverythingSdk.cs`、`ThirdParty\Everything\`（客户端 + 两个 DLL + 许可 + 源码说明）、`tools/fetch-everything.ps1` 全部删除，csproj 里那条 `Link="Everything\%(RecursiveDir)%(Filename)%(Extension)"` 也拆了；`QbarOptions.UseEverything` 与内置程序表里那条 `everything → Everything.exe` 一起删掉；搜索条目与设置页文案里的「Everything」改成「内置索引」。设置页的「文件搜索」卡只读显示状态（`IndexDot` / `IndexState` / `IndexInfo` / `IndexDetail`）＋「刷新状态」「重建索引」，建索引期间 900 ms 追一次进度；普通权限下详情里会补一句「普通权限只索引用户目录和常用程序目录；要全盘就右键『以管理员身份运行』一次」。**注意**：原来那条「系统里已经有 Everything 就直接用」的捷径（`EnsureStarted` 里 `if (IsRunning()) return true`）是「唤起了 Everything」的直接原因，现在整条路径不存在了 —— 程序不再启动、不再查找、也不再读写任何 Everything 的文件。
- **Qbar：把引擎标签叉掉之后，不管输入什么都只剩网页搜索**：两个毛病叠在一起。①`QbarWindow.RemoveChip` 叉标签时把引擎关键字写回输入框、而且**不重搜**，用户接着打空格就成了 `bd `，再打字就是 `bd chrome`；②`QbarService` 里「第一段是引擎关键字」那条分支只要找到空格就 `return results.Take(limit)` —— 一条 `Score=-100` 的「在 X 中搜索…」把文件、动作、剪贴板、窗口全吃掉。现在分支加上 `tail.Length > 0`（空关键词不短路，正好让「在 X 中搜索…」这一条自己单独出现），`RemoveChip` 改成清空输入 → 重跑查询 → 光标归位，不再还回关键字；`Input.IsReadOnly` 也跟着 `ClearChip` 复位。自检用 `qbar.Query("bd ", 12)`（必须多于 1 条）与 `qbar.Query("bd chrome", 12)`（必须正好 1 条且 Badge 是 `bd`）把两种状态都钉住。
- **笔画平滑「开关打开了却看不出变化」**：开关只接在**识别**那条路上（`GestureService.cs:1327`），用户眼睛盯着的是 `GestureTrail` 画的轨迹 —— 那份只有 1 轮 Chaikin、而且根本不看开关，加上采样要挪够 20px 才收一个点，线头永远卡在最后一个采样点上，看着一格一格跳。现在 `GestureTrail` 多存一个「笔尖」`_tail`（每次 `AddPoint` 都更新，不进采样表、不影响识别），`Build(smooth)` 先把笔尖接到末尾再按开关决定：开 → `Chaikin(points, 2)`（`t = 0.05 + SmoothT*0.4`），关 → 原样画；超过 128 点不平滑（长笔画的绘制开销比手感更值钱）。识别用的 `Points`（原始 20px 采样）一点没动，所以「看着更顺」和「认得更准」是两件分开的事。
- **手势列表：按住 2 秒太久，而且只有「自定义」档才拖得动**：起拖延时 2000 ms → **400 ms**（比双击的 500 ms 短一点，接近长按直觉），并新增 8px 位移门槛 —— 到点时手指已经挪开 8px 就直接进拖动态，不必等满延时；`OnRowPressMove` 里左键一松就取消，不会在别的窗口拖出个幽灵行。排序档位不再是门槛：任意档都能拖，起拖瞬间自动切到「自定义」并持久化（`SwitchToCustomForDrag`），切完按 gesture id 重新定位容器再接管；`Draggable` 只由「搜索框有字 / 少于两条」决定。拖完松手那一下会把 `ButtonBase` 的 Click 吞掉（`_suppressClick`），否则右侧编辑器被切走、没保存的手势改动当场丢。
- **托盘补两个开关**：「平滑滚动」和「按住拖拽」原来只能进主窗口里面关。现在托盘菜单在「鼠标手势」下面并排两条可勾选项，勾选状态实时跟随（`UpdateScrollState` / `UpdateHoldDragState` 挂在 `UpdateCapsState` 后面，菜单每次打开都刷新）。改的是 `Settings.Scroll.Enabled` / `Settings.HoldDragEnabled` 再 `SaveSettings()` —— `AppHost` 的 `SettingsChanged` 里已经挂了 `Scroll.ApplySettings()` / `HoldDrag.ApplySettings()`，所以改完立刻生效，不用重启，也不会和主窗口里的开关打架。
- **按住拖拽的设备勾选还是拧**：上一版把「所有键盘」当成「把下面的全勾上」，结果取消「所有键盘」后每一台还亮着；再一台台取消到最后，名单变空 —— 而空名单的语义又是「全选」，方框自己弹回去。现在`FillDeviceScope` 里 `all = keys.Length == 0 && !_deviceAllUnchecked`，设备行 `on = !all && keys.Any(...)`，不再铺满；`_deviceAllUnchecked` 只在本次弹层有效（重开弹层落回配置语义），取消「所有键盘」就真的全空，逐台取消到最后一台也只是「第一行亮、下面全空」。顺带设备行前面加了类型图标（键盘 `E765` / 鼠标 `E962`）和序号，一眼能数清接了几台。
- **按住拖拽：先改大小、再移动、再改大小，竖直方向就拖不动高度了**：这不是状态残留 —— `BeginDrag` 每次都 `new AltState()`、`Rebase` 也会重算九宫格。真因是 AltDrag 自己的九宫格语义：抓在右边框中段（纵向落在 38%~62% 的中间带）时 `EdgeY == Center`，`ResizeGeometry` 走 `posy = wnd.Top; wndheight = wnd.Height;` —— 高度**按设计**锁死（原版 `hooks.c:1700-1746` 一模一样）。但用户移动过窗口之后再抓中段，本意往往是「这下我想改高度」。新增**延迟轴向收养** `AltDragCore.AdoptAxis`（`AltDrag.cs`，`AdoptDeadZone = 4` 物理像素）：一条轴在中间带、另一条在边上，且用户在该轴上的位移超过 4px 并超过另一轴，就把中间带那条轴一次性收养成「按下点所靠近的那条边」，并按当前矩形重算偏移量（`Bottom → OffsetY = wnd.Bottom - pt.Y`、`Top → OffsetY = pt.Y - wnd.Top` 且同步 `OriginBottom`，X 轴对称），所以收养那一帧窗口不跳。双 Center（四向扩张）不动，一次拖动只收养一次，收养后立刻换光标形状。
- **`--search` 命令行开关**：`InputPlus.exe --search 关键词` 会把索引建完再搜一次，把状态、规模、建立时间、根目录与命中列表写进 `%TEMP%\clp-search.txt`（多词按「都要包含」）。搜索出问题时不用再猜是「索引没建好」还是「根目录没覆盖到」。
- **自检 6003 → 6015 项，0 失败**：新增原生索引的建/存/读/查（精确名、前缀、子串、多词 AND、中文、大小写、空结果、limit、timeout、持久化一致、路径真实存在）、Qbar 引擎标签两种输入形态、笔画平滑的笔尖与点数、手势拖动切档、轴向收养（抓右边框中段往下拖，高度必须涨）、以及设备勾选联动。真窗口那几段（最大化 / 假全屏）加了抓点归属检查 —— 右下角被别的窗口（比如全屏播放器）压着时明确跳过并写进日志，不再把环境噪音记成回归。
- 版本号 1.6.3 → **1.6.4**。

## v1.6.3 — 提示条与手势名称分家、手势列表能按住拖动排序、运行命令真的能跑命令、Qbar 文件搜索换成 Everything 内核

- **提示条和手势名称分成两套外观**：v1.6.0 把两者收进了一个 `NotificationStyle`，结果「想让右下角提示条换个底色」必须去改手势名称的配色 —— 而这两件事的用法根本不同（名称框贴在光标附近一闪而过，提示条固定右下角停几秒）。现在拆成 `Core/Settings/NotificationStyle.cs` 里的两个类型：`GestureLabelStyle`（显隐描边 / 粗细 / 平时色 / 执行后色 / 贴屏幕高度，MigrateVersion 独立）与 `ToastStyle`（描边 / 粗细 / 底色，无「位置」—— 提示条固定 `Anchor.BottomRight`，Margin 14）。名字的外观**搬回「鼠标手势 → 手势设置」的「手势外观」卡**（改的时候正对着预览看），提示条留在「设置 → 外观 → 提示条」，只有四行：描边开关 / 描边粗细 / 底色 / 弹一条预览。`SettingsStore` 的迁移（`SettingsStore.cs:1262-1323`）按 MigrateVersion 分两档：v1.6.0 的用户把五项直接搬给 `GestureLabel` 并把描边三件套复制给 `Toasts`；更早的用户从 `GestureOptions.ShowLabelBorder` / `LabelBorderWidth` / `LabelColorNormal` / `LabelColorExecuted` / `GestureNamePos` 搬，MigrateVersion → 2。旧 `NotificationStyle` 降级成只读兼容，迁移完置 null。`ToastWindow` 与 `GestureOverlayWindow` 共用新增的 `internal static void ApplyLabelLook(Border box, GestureLabelStyle style, bool executed)`，设置页的预览调的是同一个函数 —— 预览和真弹出来的那一颗不会再走样。
- **手势列表的应用行收进 ⋮ 菜单**：原来每行右边并排两颗文字按钮（「禁用 / 启用」「删除」），列表一窄就把「应用名 + 手势名」挤成省略号。现在改成一颗 `&#xE712;`（⋮）+ 内联 `ContextMenu`：禁用/启用（E733 / E71A）、编辑、删除，`OnTargetMenuClick` 先把 `menu.DataContext` 设成按钮的 DataContext 再开，菜单里绑定不用再往上找父级。只有「可禁用」「是分组」「可删除」三种情况之一才显示 ⋮（`TargetRow.MenuVisibility`）。
- **列表排序改成按住 2 秒直接拖**：删掉每行左边那根 14px 的拖动柄 —— 它白占一列宽度，而且只能从那一小条抓。现在整行都能抓：`PreviewMouseLeftButtonDown` 起一个 2000ms 的 `DispatcherTimer`，到点先判 `Mouse.LeftButton == Pressed`（松手了就不进拖动态），然后 `StartDrag`；拖动时行跟着光标走（`_dragShift.Y = (p.Y - _dragStart.Y) + (ListScroll.VerticalOffset - _dragScrollStart)`，滚动时也不飘），插入线标出落点，松手走原来的 `GestureListOrder.MoveWithin`。`GestureRow.GripVisibility` 改名 `Draggable`。
- **筛选框按最宽的那一项自适应**：「应用」筛选原来是写死 96px，稍长的应用名就被截。现在 `FitFilterBoxWidth()` 用 `FormattedText` 量出最宽项，`MinWidth = Math.Max(96, ceil(widest) + 46 + 6)`（46 = 右侧箭头与内边距），搜索浮层宽度跟着 = 下拉宽 + 6 + 32，两者永远对齐。
- **回放改成真时间轴**：原来按「点数 × 固定间隔」一次性铺完，长笔画看着像卡住。现在 `Stopwatch` + 16ms `DispatcherTimer` 驱动，`_replayTotalMs = Clamp(Round(perPoint * pts.Count * 1.8), 900, 3200)`，三次 easeInOut 让起笔收笔都变缓，结束后 260ms 淡出再复位。
- **「运行命令」以前其实开不了程序**：`ActionContext.Open.cs` 的 `runCommand` 把整串丢给 `Process.Start` 的 shell 解析，`"C:\Program Files\...\app.exe" -x` 这种带空格和参数的必挂，输入一个文件夹又静默什么都不发生。现在新增 `internal enum CommandKind { Empty, Folder, File, Program, Command }` 与 `internal static CommandPlan PlanCommand(string command)`（`ActionContext.Open.cs:229-249`，配套 `SplitCommand` `:259-284`）：认得出是**文件夹 / 文件**就明确告诉你「这不是命令；要打开它请用『直达文件』」而不是假装跑过了；**程序**走 `ProcessStartInfo(UseShellExecute=false)` 直接起（参数按引号切好）；其余才交给 `cmd.exe /s /c "..."`。自检通过 `public static Action<string,string,bool>? RunCommandInterceptForTest`（`:198`）拦下真实启动。
- **「直达链接」收成一条**：「直达文件夹」原来和「直达文件」是两条动作，用户按名字分不清该用哪个 —— 能开文件的那条本来就能开文件夹。现在 `openFolder` 在动作目录里 `hidden: true`（handler 与老 id 都留着，老配置照跑），可见的只剩「直达文件」；`LegacyActionMigration` 把 `["openFolder"] = "openFile"` 迁过去，手势默认值里 `LooksLikeExePath` 换成 `LooksLikeDocumentPath`（裸 exe 仍留在「运行程序」）。
- **笔画平滑（默认关，自己开）**：新增 `Core/Gestures/StrokeSmoother.cs`，流水线是 去抖 → 拐角保留 → Chaikin ×2 → `GestureEngine.Simplify(curved, 2.0)` → **双守门**（方向串 `GesturePattern.FromPoints` 必须与原轨迹相同；双向 Hausdorff 偏差不得超过 `Clamp(Extent*0.10, 2.0, 12.0)`，超了整条退回原轨迹）。守门是为了「平滑不能把 ↘ 抹成 →」——宁可不动，也不能换形状。接线在 `UI/GestureService.cs:1323-1327`，开关是手势设置里的「笔画平滑」。
- **文字按钮全面换图标**：标题栏（搜索 E721 / 暂停 E769-E768 / 最大化 E922-E923）、按住拖拽页的触发键重置 E7A7 与设备弹层刷新 E72C、剪贴板页的复制 E8C8 / 清空 E74D、平滑滚动页的例外删除、宏页的 ＋ / 🗑 / ▷ / ■、手势菜单编辑窗的 添加 / 删除 / 上移 / 下移、「按键映射」页首的「恢复本页默认设置」→ E7A7、「触发键与层」页的 ＋ 与 🗑（双击动作那一列的「应用 / 清除」→ ✔ E73E / ✕ E894）、「别名替换」页的分组条（重命名 E8AC / 删除 E74D / 导出 E896）与列表工具条（＋ / 🗑 / 移到分组 E8DE / 导入 E898 / 导出 E896）。统一用 `Button.Icon`（`Theme/Controls.xaml:231-240`，32×32 透明底 + Segoe Fluent Icons），每颗都补 `AutomationProperties.Name` 与 `ToolTip` —— 读屏和鼠标悬停都还知道它是什么。字段级的小按钮（「浏览…」「取消 / 确定」这类对话框按钮）保持文字，图标反而更难认。
- **按住拖拽的设备勾选会互相联动**：勾「所有键盘」而配置里是空列表时，下面每一台原来不显示勾 —— 看着像「只勾了第一行」。现在 `FillDeviceScope` 里 `all = keys.Length == 0`，每台 `on = all || keys.Any(...)`；取消单台时若当前是「所有」状态，`keys = 全部键盘减去该台`（不能留空 —— 空列表的语义是「全选」，方框会被打回去）。设备按钮改成开合（已开时再点就关）。
- **Qbar：夜间模式下那排页签是黑底黑字**：`QbarSettingsView.xaml` 的 `TabItem` 模板只在 `IsSelected` 里设了前景色，未选中态继承 WPF 默认黑字，压在 Dark 的 `Brush.Surface #1A1E27` 上对比度只有 **1.26:1** —— 「搜索指令 / 启动程序 / 常用网址 / 固定项」四个页签在夜间基本看不见。现在样式级给 `TextElement.Foreground = Brush.TextSecondary` 打底，hover 换 `Brush.Hover` + `TextPrimary`，选中换 `AccentSoft` 底 + `Accent` 下划线 2px + `TextPrimary`；边框改成常驻 `0,0,0,2`（选中只换色，不跳高度）。实测对比度：Light 未选中 5.93 / hover 15.66 / 选中 15.20，Dark 7.64 / 12.86 / 12.83 —— 都过 4.5。顺手排掉一个坑：浅色下「Accent 蓝字压 AccentSoft 底」只有 **4.01:1**，所以选中态用 `TextPrimary` 而不是品牌色。
- **Qbar 文件搜索换成 Everything 内核（随程序自带）**：原来那套自研索引（`FileItem` / `_files` / `BuildFileIndex` 全目录枚举）删干净，`MatchFiles` 只走 `EverythingSdk`（`Everything64.dll` → `es.exe` 兜底，两者同一内核）。官方 1.4.1.1028 客户端与 SDK 落在 `src/InputPlus/ThirdParty/Everything/`（含 LICENSE 与 SOURCE.txt），csproj 用 `Link="Everything\%(RecursiveDir)%(Filename)%(Extension)"` 摆到输出目录的 `Everything\` 子目录，与 `EverythingRuntime.BundledDir` 对齐 —— 用户不用另外装。`Core/Qbar/EverythingRuntime.cs` 负责懒启动（第一次真搜文件才起，启动路径零开销）、`-db`/`-config` 指到数据目录（不碰用户自己那份索引）、挂 `KILL_ON_JOB_CLOSE` 作业对象 + `ProcessExit → Stop()`（主程序崩溃也带走），`Stop()` 先 `Everything_Exit()` 让它落盘再兜底 Kill（硬杀会丢 33MB 的 db）。**没做独立实例名**：1.4 的 SDK 没有 `Everything_SetInstance*` 导出，它靠固定窗口类找客户端，改名反而找不到 —— 隔离改用 `-db`/`-config`，效果等价，类注释里写清了这个取舍。
- **普通权限下 Everything 只索引用户目录（已知限制）**：读 NTFS 的 USN 日志要管理员，非管理员起的内置实例 60 秒后 `TotalItems` 仍是 0、查 system32 零结果。但**文件夹索引不需要管理员** —— `SeedConfigIfMissing()` 首次启动写一份 `[Everything] folders=<用户目录;重定向的桌面;重定向的文档>`，实测能搜回文件，Everything 随后把 ini 重写成标准格式。设置页因此在 `TotalItems == 0` 时补一句「普通权限只索引用户目录；要全盘就右键『以管理员身份运行』一次」。文件搜索卡也改成只读状态（运行中 / 索引中… / 不可用、已索引 N 条、内核来源与 DLL 路径），按钮只剩「重新检测」「重启内核」——「用 Everything 搜索」开关与「下载 Everything」都删了（配置字段留着兼容旧 settings.json）。
- **自检 5922 → 6003 项，0 失败**：新增提示条 / 手势名称两套样式的迁移与越界收敛、手势列表拖动排序、筛选宽度测量、回放时间轴、`PlanCommand` 的五种分流与「文件夹不当命令跑」、笔画平滑的四道守门（形状不换、偏差超限退回）、Qbar 页签三态对比度、Everything 内置 DLL 优先与内核联通性（设 `INPUTPLUS_TEST_EVERYTHING=1` 才真拉内核）。
- 版本号 1.6.2 → **1.6.3**。

## v1.6.2 — 「按住拖拽」按了没反应：长按转正永远失败（GetAsyncKeyState 跨线程）、修饰键左右码、设备解析阻塞 928ms、线上没有日志

- **背景**：用户报「按住拖拽功能没生效」。`--drag-e2e` 一跑就复现：`步骤：触发键按住的判定 = False（期望 True）`、位移 (0,0)。探针把失败点钉死在一行上 —— `长按计时到点，但触发键物理上已经不在了 —— 取消。key=K:0x0D vk=13 raw=0x0`，而**同一毫秒**里 UI 线程采样出来的 240ms 序列是 `111111111111`。同一个进程、同一个键、不同线程，`GetAsyncKeyState` 给出的答案相反。
- **根因 1（核心）**：长按 200ms 到点那一下是在 `System.Threading.Timer` 的线程池线程上复查触发键，`KeysUtil.IsPhysicallyDown` 走 `GetAsyncKeyState`，在那条线程上恒读 0 —— 于是「转正」这一步**从来没有执行过**。表现就是：按住 Enter 再点左键，只有 `BeginDrag` 里那条兜底（在鼠标钩子线程上复查）偶尔能救回来；救不回来就彻底没反应。修法是**不再跨线程问系统**：`AltDragSink` 用键盘钩子自己记账（`_triggerDown` / `_triggerDownSeen` / `_triggerEventTick`，`HandleKey` 的触发键分支写、`TriggerStillHeld` 读），只有钩子压根没见过这个键时才退回 `GetAsyncKeyState`；另外加了 60 秒无事件判「已经松手」的兜底（钩子丢事件时不至于永远卡在按住状态）。`OnTriggerHoldTick` 同时改成 `Monitor.TryEnter(_gate, 50)`，拿不到锁就 20ms 后重试（最多 40 次）—— 原来它在不持锁的情况下写 `_alt`，和钩子线程的 `HandleKey` 是竞态。同类隐患一并清掉：`MoveMouse` 的 Ctrl 夹屏和 `IsShiftDown` 原来也调 `GetAsyncKeyState`，而 `MoveMouse` 会被 100ms 的 `MoveTimer` 从线程池调用。
- **根因 2**：低级键盘钩子送来的是 `VK_LSHIFT(160)` / `VK_RSHIFT(161)` / `VK_LCONTROL(162)` / `VK_RCONTROL(163)`，而移植代码认的是 `VK_SHIFT(16)` / `VK_CONTROL(17)`（`hooks.c:589/951/958/984/1053/1088` 认的正是左右分开的四个码）。于是「拖的时候按 Shift 把吸附拉到最高档」「按住 Ctrl 拖过界不自动最大化/夹在屏幕内」这两条**从来没有生效过**。现在 `Native` 补齐四个常量，`HandleKey` 里按左右码判断，并改成用钩子维护的 `_ctrlPhys` / `_shiftPhys`。
- **根因 3**：`DeviceResolver`（`AppHost` 挂的 `_deviceTracker.ResolveDevice(vk, true, 60)`）原来在键盘钩子回调里**同步**等 Raw Input，实测一次 `KB-in` 到下次探针之间卡了 **928ms** —— 低级钩子回调里的等待等于全系统键盘停摆。现在按下那一刻只把活丢给线程池（`KickDeviceResolve`，带 generation 号防止旧结论盖新按压），回调立刻返回；长按定时器到点再核对结论，没解析完就按「放行」处理（fail open，宁可不拦不把人挡在门外）。阈值 0（按下即生效）的人，转正由解析回来的那一下补上。`KeyboardDeviceTracker.ResolveDevice` 的等待也从「60 次 `Sleep(1)`」改成按 `TickCount64` 算真实时间。
- **根因 4**：`Modules.HoldDrag.Log` 只在 `--drag-e2e` 里 `Init`，正常运行路径从不初始化 —— `Log.Write` 因 `_path` 为空直接 return，**线上 `holddrag.log` 永远是空的**。现在 `HoldDragService.Start()` 先 `Log.Init(AppPaths.DataDir)`，并把状态迁移写成可读的中文记录：启动（触发键/长按/设备/三个键的动作）、「触发键已按住，鼠标交给按住拖拽」、「接管 hwnd=0x…（进程名）action=… rect=…」、「拖动结束」、钩子安装失败（带 Win32 错误码）、以及最容易被误判成「软件坏了」的那条 ——「这次触发键不是配置里勾选的键盘发出的（只认：…），本次忽略」。
- **对齐 altdrag 的按需鼠标钩子**（`hooks.c:956` `HookMouse()`、`:1078/:1084` `UnhookMouse()`、`:1914` `HookMouse`、`:1935` `UnhookMouse`）：移植版原来是键盘、鼠标两个低级钩子常驻。现在 `HookEngine.SetMouseHookWanted(bool)` + `WM_MOUSE_WANT(32777)`：`BeginPendingTrigger` / `ArmTrigger` 请求装上（兜底路径要靠这一下点击），`CancelPendingTrigger` / 触发键抬起 / 拖完 / `CancelDrag` 请求卸掉。装钩子不在 `WH_KEYBOARD_LL` 回调里做（实测那样拿到非零句柄却一个事件都收不到），一律 `PostThreadMessage` 回钩子线程的消息循环里装。`HookWatchdog` 在鼠标钩子没装时不把「光标动了但 SeenCount 没变」当成掉钩子。
- **不拖自己家的窗口**：实测把 Input Plus 主窗口拖到 (-426,0) 之后界面全乱。这是有意偏离 `hooks.c:1520-1545`（原版靠用户把 exe 填进黑名单）：`BeginDrag` 里 `GetWindowThreadProcessId` 命中本进程就放行，自检用 `AltDragSink.DragOwnWindowForTest` 打开旧行为。
- **新的诊断开关 `--drag-target <句柄文件>`**：`--drag-e2e` 原来拿 regedit / 记事本 / cmd 当靶子，实测都不可用 —— regedit 带 `autoElevate` 被 UIPI 挡、Win11 记事本是商店应用拿不到主窗口句柄、cmd 跑在 Windows Terminal 里窗口属于别的进程。现在 e2e 用 `InputPlus.exe --drag-target` 起一个自家 `WS_OVERLAPPEDWINDOW` 靶子（置顶、写句柄到文件），点击点先校验「`WindowFromPoint` 的顶层窗口 == 靶子」，不等就换点，8 次都失败就报「跳过（退出码 3）」而不是假失败。
- **探针（`HOLDRAG_PROBE=1`）**：新增 `Modules/HoldDrag/Platform/HookProbe.cs`，同步落盘 `%TEMP%\holddrag-probe-<pid>.log`（`Log` 是异步队列，`Environment.Exit` 会丢尾巴）。键盘/鼠标钩子回调、`HandleKey` 的每个分支、长按计时、设备解析、`BeginDrag` 的每一条静默 `return`、`WriteWindow` 的坐标都记一行。写失败不再「一次就永久静音」，改成重建 writer 重试（实测文件被外部占用一次就整轮盲测）。
- **自检 5922 项，0 失败**：`TestTriggerHold` 的设备段补了「先松开再按」和 `WaitHeldForTest` / `WaitDeviceResolvedForTest`（设备解析走线程池，断言不能假设它已经回来）；`--drag-e2e` 实测 `位移=(80,48)`、真实设置档同样通过；发布版（单文件 exe）用 `--drag-target` 靶子 + `mouse_event` 注入实测 `delta=(80,48)`。
- 版本号 1.6.1 → **1.6.2**。
## v1.6.1 — 回车不再慢半拍（触发键永远即时透传）、手势「关闭」不再变「休眠」、设备可以勾多台

- **触发键（默认 Enter）改成永远即时透传**（按住拖拽）：v1.6.0 的写法是「按下先吞住 200 毫秒 → 到点接管 / 没到点松手就 `SendInput` 补发一次」，实际用起来有两个毛病 —— ①每次回车都要等阈值或松手才送到前台，**慢半拍**；②补发是注入事件，被 UIPI 或安全软件挡掉时**回车直接丢**，表现就是「Enter 本身的功能失效」。现在 `AltDragSink.HandleKey` 的触发键分支一律 `return false`：**不吞、不补发**，按下去当场就到前台；拖不拖只看 `KeysUtil.IsPhysicallyDown`（全系统物理键状态，吞不吞都有答案）。`BeginDrag` 原来只信 200 毫秒定时器回调的结果，现在**物理上还按着就当场转正**（`ArmTrigger`），定时器晚到或丢了也不会让整次按住白按。
- **顺手修掉自动重复的老 bug**：按住不放时系统的自动重复会一遍遍进按下分支，v1.6.0 每次都重新 `BeginPendingTrigger`（把 200 毫秒计时器重置），松手时又走一遍「补发回车」并把 `_alt` / `_triggerHeld` 永远留在 true —— 于是按住时间再长也转不正、后续跟手势的让路状态也卡死。现在只有 `!_triggerPending` 才起计时，抬起的收尾照旧归零。
- **删掉「吞掉触发键」开关**：`AppConfig.Normalize` 把 `SwallowTrigger` 一律收敛成 `false`（字段留着只为兼容旧 `settings.json` 的读入，属性本身不能删，自检和序列化都还在用它），`HoldDragView` 里那一行连同后面的分隔线一并拿掉 —— 留着开关会让人以为「吞掉」还能加速，其实它只会让回车重新变慢。
- **「只认这台键盘」改成勾选多台**（`AppConfig.Device` 从单值变成 `;` 分隔的列表）：新增 `SplitDevices` / `JoinDevices` / `DeviceAllowed`，`AltDragSink` 用 `DeviceAllowed` 判（空列表＝所有键盘，actual 取不到也放行）；界面照「按键映射」页的胶囊 + 弹层：左边一个 `DeviceButton`，点开逐台列方框，勾多台就是多台，第一行「所有键盘」＝清空，同名设备用 `VID:PID` 区分，勾过但这会儿没接上的补一行「这次没接上」，弹层底部有「刷新」。
- **「窗口例外」搬进右栏「当前状态」**：原来在左栏最底下，跟程序例外离得很远；现在两种例外排在一起（程序例外 → 窗口例外 → 怎么用 → 恢复默认），版式统一成「说明 + 多行框」。**同时删掉「跟 AltDrag 的关系」整段** —— 那些话本节上面几段已经讲清楚了，卡片里再抄一遍 hooks.c 的来历只会把右栏撑长。
- **画「关闭」不会再被判成「休眠」**：`gesture-import.txt` 里 关闭 / 休眠 两条的触发方式完全一样（右键 ↓→），只是 Path 形状差 0.0071；`GestureIdentity.SameShape` 原来的门槛是 0.002，两条都留着，识别时按最小距离挑，手一抖就挑到「休眠」。门槛改成 **0.02**（2% 以内算手画不出来的差别），`RemoveDuplicates` 删条时**保留列表里靠前的那条**并写一行日志（`[手势] 「休眠」和「关闭」画法一样…只保留排在前面的「关闭」`）；用户库里「关闭」在前，所以留下的是它。
- **手势执行完不再补一条提示**：`AppHost` 新增 `QuietSuccess()`（`IDisposable` 作用域 + 计数）与 `ShouldSuppressToast(quietDepth, message)`，`Notify` / `NotifyTranslated` 在静默期只放行以「✗ 」开头的失败文案；`GestureService.Execute` 用 `using (_host.QuietSuccess())` 包住 `InvokeAction`。于是「已发送 Ctrl+W（未绑定应用，发给当前窗口）」这类成功回执被省掉 —— 松手时手势名字已经浮在屏幕上了，再弹一条是重复。动作失败（找不到应用、脚本报错）照旧提示。
- **「手势设置」窗口：点回主界面自动关、圆角跟系统一致**：`GesturesView` 从 `ShowDialog` 改成 `Show`（同一时间只留一个，重复点齿轮是 `Activate`），否则模态时点主窗只会「叮」一声、关不掉；窗口自己在 `Deactivated` 里判断「前台句柄是不是 owner 主窗」，是就 `Close()` —— 点到它自己弹出的选动作 / 取色对话框、或者别的程序都不关（开着「置顶」正是为了边看边调）。圆角的根因在 `WindowChrome.Apply`：它给所有窗口把 `DWMWA_VISIBLE_FRAME_BORDER_THICKNESS` 压成 0，而 Win11 的圆角就画在那圈可见边框上，于是对话框全是直角。现在 `Apply` 加 `zeroFrame` 参数，只有主窗口（外壳全自绘）传 true，`AttachTo` 的对话框传 false。
- **新的诊断开关 `--drag-e2e`**：真装钩子、真发 `SendInput`（Enter 按住 → 左键拖窗口 → 抬起），报告写文件（含配置行、靶子、步骤、位移比对、`holddrag.log` 尾巴），`--live` 时读真实设置。低级钩子回调是发给装钩子线程的，所以等待全部走 `DispatcherFrame` 的 `Pump()`、不用 `Thread.Sleep`（睡着的线程收不到回调，测出来全是假阴性）。
- **Lua 模板去掉 49 条与原生动作重复的**：按功能逐条过了一遍 118 条内置模板，其中 **49 条「不写脚本、用软件自己的动作就能做到同一件事」** —— 14 条跟专用动作 1:1 等价（`topmost` ↔ `winPin`、`win-close` ↔ `winClose`、`text-paste` ↔ `pasteSystem`、`mouse-wheel` ↔ `wheelDown`…），35 条是「原生动作 + 一个固定参数」的启动器预设（`open-calc` = `runProgram` + `calc.exe`、`dir-*` = `openFolder` + 那个路径、`key-copy` = `customKey` + Ctrl+C…）。处理方式是 **从菜单与动作目录里收起来，代码一行没删**：`LuaTemplates.Hidden` 列着这 49 个 id，`Visible` 给菜单与目录用，`Find(id)` 照样找得到 —— id 是稳定契约，删掉会让老配置里的 `luaTpl:<id>` 直接失效。动作下拉里于是不再出现「置顶」和「脚本：窗口置顶（Lua）」这种两条一样的条目。
- **自检 6076 → 5922 项，0 失败**：新增「短按 / 长按都不吞也不补发」「自动重复不重置阈值」「关闭 / 休眠 只留一条」「形状差得远的两条都留着」「静默期拦成功提示、放行 ✗ 开头」「设备多选往返与 DeviceAllowed 边界」「藏起来的模板仍能按 id 找到」等断言；条数比 v1.6.0 少是因为动作目录里少了 49 条重复模板（每条模板本来有 3 项目录断言）。
- 版本号 1.6.0 → **1.6.1**。

## v1.6.0 — 通知样式收归一处、暂停真的全停、搜索搜遍全软件、Lua 模板 118 条、Enter 改成「按住才算数」

- **「通知样式」：所有提示共用一个外观**（设置 → 外观 → 通知样式）。以前是两套浮层 —— 鼠标手势的名称框（WGestures 2 的 `GestureLabelView`：圆角色块 + 白字 + 一圈白边）和右下角那套普通提示卡片，同一次操作能先后看到两种样子。现在新建 `src/InputPlus/Core/Settings/NotificationStyle.cs`（`ShowBorder` / `BorderWidth` / `ColorNormal` / `ColorExecuted` / `Position` / `MigrateVersion`）作为唯一来源，`NotificationStyles.Current` 每次都问当前设置（托盘「重新加载配置」换掉整份 `AppSettings` 也不会读到旧对象，自检里没宿主则回落到出厂值）。
- **提示条跟着手势名称一起变**：`ToastWindow` 去掉图标、底色取「平时」/「执行后」两档（反馈类用执行后那档）、描边沿用名称框的 ×2 算式（字号不同、看起来是同一圈白边）、位置改用 `ScreenPlacement.PlaceByFraction` 按「跟手势名称同一个算式」落位 —— 于是提示条和手势名称永远在同一条水平线上，不再固定钉在右下角。手势名称那边 `GestureOverlayWindow` 的三处（颜色 / 描边 / 位置）改读 `NotificationStyles.Current`。
- **手势设置里那三行搬走**：`GestureOptions` 的 `ShowLabelBorder` / `LabelBorderWidth` / `LabelColorNormal` / `LabelColorExecuted` / `GestureNamePos` 在 `SettingsStore.Normalize` 里一次性迁进 `Notifications`（`MigrateVersion` 迁移一次就置 1，之后全局设置里的值不会再被老字段压回去），手势外观卡原位留一句「名称描边、名称颜色、名称位置已经搬到「设置 → 外观 → 通知样式」」。设置页新增「通知样式」卡：描边开关 / 描边粗细（0.5~3.0）/ 平时与执行后两种底色 / 出现的高度 / 「弹一条」预览，改动立刻生效。
- **「暂停」是真的全停**：以前只停主引擎，手势、平滑滚动、按住拖拽各自的钩子照旧装着 —— 点了暂停照样能画手势、滚轮照样缓动、按住 Enter 照样拖窗口。现在 `SetEnabled` 同时把 `GestureService.Suspended` / `SmoothScrollService.Suspended` / `HoldDragService.Suspended` 三面旗子置上（**不改用户设置**，恢复时原样装回来），并按一次 `InputSafety.ReleaseAll()` 把可能「按着没抬」的键补抬起、`MacroPlayer.Cancel()` 停掉正在播放的宏与回放。自检里按住拖拽那面旗子能让真的钩子装上又卸下（`Installed` 由 true 变 false、设置值一动不动）。
- **「搜索」（Ctrl+K）搜遍全软件**：`Core/Search/GlobalSearch.cs` 全量重写 —— 15 个页面 + **42 条功能说明**（设置项、开关、按钮各自能被搜到）+ 动作目录 + 鼠标手势 + 宏 + Lua 脚本 + 手势菜单 + Qbar 指令与网址 + 别名 + 触发键 + 各层绑定，共 10 类来源；多词按「且」匹配，每条带英文名与同义词（「dark」「夜间」都能找到主题，「everything」能找到 Qbar 的文件搜索）。结果**只导航不执行** —— 搜索框里误按回车不该把「打开程序」跑起来。面板里 `↑↓` 选、回车跳页、`Esc` 关，底部写命中的条数。
- **手势页「回放」挪到「画一笔」旁边**：以前要滚到详情卡里找；现在两颗按钮并排（`WrapPanel` 包住「按住鼠标键画一笔（重新录制）」+「回放」），回放行为不变（仍在笔画框里重画那一笔）。
- **Enter 改成「按住才算数」**（按住拖拽）：新增 `AppConfig.TriggerHoldMs`（默认 **200 毫秒**，0 = 按下即接管，上限 5000）。按下触发键先吞住、起一个计时器：到点才开始接管鼠标；**没到点就松开，则用 `SendInput` 把这一下原样补发**（`dwExtraInfo` 带上 `HookEngine.MagicExtraInfo`，跟钩子自己发出的事件同一个标记，别的钩子不会把它当外来键），触发键是 Enter 就还是回车。这样出厂就能直接开「按住拖拽」，点一下回车不会变成拖窗口。触发键若在按下期间被别的路径激活（例如手势触发了按住拖拽），`BeginDrag` 会把待定的那一下转成真的接管。
- **「只认这台键盘」**：新增 `AppConfig.Device`（空 = 所有键盘）。界面是左栏一行下拉（「所有键盘」+ 系统里带键盘的设备）；`AltDragSink.DeviceResolver` 由 `AppHost` 挂上 `_deviceTracker.ResolveDevice(vk, true, 60)`，按虚拟键反查是哪只键盘发的。取不到设备、resolver 没挂、抛异常都**放行**（fail open），不会因为枚举失败把功能锁死；比较用 `OrdinalIgnoreCase`。
- **Lua 模板 8 → 118 条、按 10 类分组**：`Core/Scripting/LuaTemplates.cs` 重写（`LuaTemplate` 加 `Category` / `NeedsArg` / `ArgHint`），分类是窗口 / 文本 / 打开 / 文件夹 / 搜索 / 时间 / 键鼠 / 网络 / 开发者 / 示例；管理窗「从模板新建」按分类出子菜单，动作目录里照旧是 `luaTpl:<id>`。自检逐条 `LoadString` 编译 + 断言条数 ≥100、分类 ≥8、分类名在分类表里、要参数的给了参数提示。
- **自检 4702 → 6076 项，0 失败**：新增 `TestTriggerHold`（短按补发、长按 320ms 才接管、阈值 0 立即生效、别的键盘不接管、键名大小写不敏感、resolver 返回 null 放行、`Device` 留空全放行）、`TestHoldDragPause`（暂停真卸钩子、设置不变、恢复再装回）、`TestNotificationStyle`（默认值 / 老字段迁移 / 只迁一次 / 越界收敛 / `Current` 永不为 null）、平滑滚动暂停段、Lua 模板段。
- **文档**：README 第十一节新增「通知样式（v1.6.0）」整段（含三态表 + 迁移说明 + `settings-notifications.png`），十五节界面表三行补 v1.6.0 并在表后写清「搜索」「暂停」的语义，十四节参数表加「长按多久才算数」「只认这台键盘」，Lua 段与手势回放 bullet 同步；新增两张渲染图 `docs/screenshots/settings-notifications.png`、`docs/screenshots/search-palette.png`。
- 版本号 1.5.4 → **1.6.0**。

## v1.5.4 — 按住拖拽逐条对照 hooks.c 补齐：黑名单按标题、Snaplist、按着触发键时该吞的键都吞、按下前复查触发键

- **背景**：m02961 要求「以 AltDrag 源码为准，不要自己重写」。这一版把 `hooks.c` 从头到尾对着 `Modules/HoldDrag` 逐条核了一遍（17 处可疑点），把属于「原版有、我们没有」的全部补上，属于「我们自己加的性能设计」的保留并在下面列清楚。
- **窗口例外左边改成按窗口标题比**（`AppRules.TitleOf` + `MatchesWindows` 四参重载）：原版 `hooks.c:203-221` 是 `GetWindowText` + `GetClassName` 逐条比较，我们之前只比进程映像名，于是默认那条 `Volume Control|Windows.UI.Core.CoreWindow` 永远不可能命中，用户按原版格式填的「标题|类名」也全部失效。现在进程名、去掉 `.exe` 的进程名、窗口标题三者任一命中即可（是原版的超集）；界面文案同步改成「进程名或窗口标题|窗口类名」。
- **补上 `[Blacklist] Snaplist`**（`AppConfig.SnapList` + `SnapEngine.SnapList`，默认值照抄 ini 五条）：`hooks.c:251` 的判据是「有 `WS_CAPTION` **或** 列在 Snaplist 里」，我们之前只有前半句，所以 Spotify / QQ 这类自绘窗口永远吸不上去。
- **删掉「排除本进程窗口」**（`SnapEngine` 的 `OwnPid` 与那段 `GetWindowThreadProcessId` 判断）：`hooks.c` 里没有这条，属于自造。
- **按着触发键时该吞的键都吞**：触发键已经按着（或正在拖）再按一次触发键（`hooks.c:937-942`）、拖动中按下 Shift（`hooks.c:958-968`，同时无条件把吸附档位拉到最高）、拖动中按下空格（`hooks.c:970-975`，顺手关掉本次吸附）、拖着的时候再按别的鼠标键（`hooks.c:1487-1489`）—— 这四种现在一律 `return true`，目标程序收不到。之前只吞触发键本身，于是 Shift 会被窗口当成改输入法、空格会在看图软件里翻页、多按一个鼠标键会把正在拖的窗口丢下。
- **按下鼠标前复查触发键还按着没有**（`KeysUtil.IsPhysicallyDown` + `AltDragSink.TriggerStillHeld`，对应 `hooks.c:1491-1508`）：钩子漏掉抬起事件时（键被别的程序截走、切了前台），以前会「手早松了还在拖」，现在查出来已经不在就清状态、放行这一下点击。自检用 `AltDragSink.TriggerProbeForTest` 冒充按键状态。
- **按住 Ctrl 拖过界不再自动最大化**（`HandleCtrl` 同时清 `OriginMaximized` 与 `OriginMaximizedAtStart`）：原版 `hooks.c:988` 只写了一个 `origin.maximized=0`，可我们的自动最大化读的是「起手时那一份」，两个都得清才等价。
- **最大化窗口双击不再早退**（`AltDrag.DoubleClickMaximize`）：删掉 `if (Native.IsZoomed(hwnd)) return;`。`hooks.c:1628-1648` 没有这一说 —— 窗口在另一块屏上时，原版照样把还原矩形搬到光标那块屏中央再 `SW_MAXIMIZE`，删掉之后双击还原才会落在当前这块屏。
- **自检 4691 → 4702 项，0 失败**：新增 11 条 —— 触发键物理上已松就不接管、复查不过 `TriggerHeld` 归零、复查修好后能正常起拖、拖着时按中键被吞、拖动中按 Shift 被吞、拖动中按空格被吞、Snaplist 默认值与 ini 一致、黑名单按标题命中且不再误伤别的标题。
- **有意保留的差异（都不是「漏了」）**：触发键出厂是回车（用户明确要求，原版是 Alt）、吸附档位出厂第四档（原版 ini 是 0，我们这是界面上的一档）、吸附目标枚举缓存 120 毫秒（`hooks.c:389` 是每帧 `Enum()`，同步枚举会在缩放大窗口时把钩子堵住十几毫秒，这是 v1.5.1 修掉的老毛病）、鼠标钩子常驻（原版只在按住热键时才 `HookMouse`，改动面太大、收益只有一点空闲开销）、没有自绘的 `cursorwnd` 手形光标（`Performance.Cursor=1`，纯观感，暂不跟进）。
- 版本号 1.5.3 → **1.5.4**。
## v1.5.3 — 按住拖拽退回 AltDrag 原版写法：每帧同步 MoveWindow、抽帧出厂 2 / 5；从最大化或铺满屏幕开始改大小先还原成窗口

- **写窗口回到 hooks.c:927 那一句**：每帧算完几何就当场 `MoveWindow(hwnd, x, y, w, h, TRUE)`，不比较几何、不在别的线程补写。v1.5.1 为了「右键不发黏」加的「`SetWindowPos(…, SWP_NOZORDER | SWP_NOACTIVATE)` + 4 毫秒阈值 + 8 毫秒定时补帧」全部删掉 —— 补帧跑在定时器线程上，和钩子线程的新帧没有先后顺序，旧坐标可能最后落地，窗口先跳到新位置再弹回旧位置，按住触发键改大小时就是用户说的「又开始变飘」。合帧带来的那点收益，抵不上把顺序搞乱。
- **只有「原本最大化」的移动分支补首帧**（hooks.c:1661-1672）：缩放分支不起手补帧，跟原版一致。
- **抽帧的出厂值改成 AltDrag.ini 的 2 / 5**（`AppConfig.DefaultMoveRate` / `DefaultResizeRate`，原来是我们自己定的 1 / 1）：每 2 个鼠标事件写一次窗口、缩放每 5 个写一次，缩放大窗口时钩子轻松很多。老配置走一次性迁移（`RateDefaultsVersion < 2` 且值还停在旧默认 1 的才改），用户手调过的别的值一律不动。
- **中间带的处理回滚成原版**：v1.5.2 之前 Rebase 里有一处自造逻辑 —— 某条轴落在九宫格中间带时，改成「离得近的那条边」，AltDrag 原版是**那一轴锁死**（`posy`/`posx` 保持 `wnd.top`/`wnd.left`、宽高不变）。按「争议以 AltDrag 源码为准」的要求删掉那 33 行，回到 hooks.c:875-924。
- **从铺满屏幕的窗口开始改大小，先变回普通窗口**（`AltDrag.SetupResize` 新增 `CoversMonitor` / `RestoreFullMonitorWindow`）：窗口没最大化、但四边盖满 `rcMonitor`（浏览器 F11、游戏的「无边框全屏」—— 这类还留着 `WS_CAPTION`，起手判定不会像真全屏那样跳过），右键一按下就先还原成工作区 68% 居中的普通窗口，再按九宫格跟手。原本最大化的那条仍是 AltDrag 的算法（`rcNormalPosition = rcMonitor` → `wnd = rcWork` → `SW_RESTORE` → `MoveWindow`），松手前窗口就已经铺满工作区。
- **自检 4685 → 4691 项，0 失败**：新增 6 条（最大化窗口能开始改大小、一开始就退出最大化、退出后铺满工作区、拖回来确实变小、铺满屏幕的窗口一开始改大小就变回普通窗口、之后继续跟手），两条老的「光标没动就不再写窗口」改成「照 AltDrag 每帧一写」，抽帧断言改成跟 `AltDrag.ini` 的 2 / 5 对齐。
- **--render 重出 holddrag.png / holddrag-lists.png**：左栏「移动抽帧 2 / 缩放抽帧 5」就是新出厂值；README 参数表、「跟手程度」段与图注同步。
- 版本号 1.5.2 → **1.5.3**。

## v1.5.2 — 回放回到笔画框里；撤掉手势级 .ipg 与「显示托盘图标」；Lua 脚本带 8 条开箱即用的模板；全屏只认真全屏

- **演示回放就在笔画框里放**：以前点「回放」，形状会跑到光标旁边那个 220 像素的小舞台上演一遍，人还得把视线挪开去找。现在直接在详情卡的笔画框里重画 —— 笔画本身淡成 0.22 的底色，`ReplayLine` 从第一个点开始按 12 毫秒一个点往前走，末端 `ReplayHead` 是个跟着走的小圆点，画完停 0.7 秒自己收掉（`_replaySession` 计数认领，连点几次也只留最后一次）。同一个 `BuildPreviewPoints()` 既喂静态预览也喂动画，两条路径不会画得不一样。没有笔画的条目只报一句「这条手势还没有笔画可以回放」，不再假装有一条线。
- **撤掉手势级的 .ipg 导入导出**：页面右上那两颗按钮、`Core/Gestures/GestureExport.cs`、动作表里的相关说明与自检里的 `TestGestureExportRoundTrip` 全部删掉。理由很直接 —— 手势本来就在「同步与备份」里整份走，「导出配置」勾上「鼠标手势」也能带走，再留一套单表导入导出只是多一条会走岔的路（还容易和整份恢复打架）。
- **新建手势时笔画框里那句「还没有笔画：点「录制」画一笔，或者从别的软件导入一条。」删掉**：空框就应该是空的，下面是「按住鼠标键画一笔（重新录制）」按钮，用不着再解释一遍；`DrawPreview` 的空分支现在只清 `PatternBadge`，不写字。
- **Lua 脚本不再只有「打开脚本管理」**：动作目录的「Lua 脚本」分类里现在**出厂自带 8 条内置模板**，装好就能直接选来绑按键 / 绑手势 / 塞手势菜单 —— 打开参数里的路径或网址（要填参数，`ip.arg` 当目标）、复制当前窗口标题、当前窗口置顶开 / 关、剪贴板转大写、剪贴板去掉多余空白、搜一搜剪贴板里的文字、记事本 + 粘贴剪贴板、新建记事本写下当前时间。模板活在 `Core/Scripting/LuaTemplates.cs` 里（`luaTpl:<id>`），不进用户设置、删不掉；管理窗多一颗「从模板新建」，复制出来的是用户自己的副本，改名字改代码都行，模板那份永远保持出厂。沙盒没变：只用 `ip.*`，碰不到 io / os。
- **删掉「显示托盘图标」这一行**：这个选项没有意义 —— 托盘图标本来就一直在，右键它里面就有「鼠标手势：已开启 / 关闭」，同一个开关在设置里再放一份只是让用户多一个能把自己搞糊涂的地方。`GestureOptions.ShowStatusIcon`、`TrayIcon.ApplyVisibility`、手势参数卡那一行 UI、局部化键与自检断言**一并清掉，没有残留**（grep 全仓 0 命中）。
- **「全屏程序里不接管」只认真全屏**：以前只看「前台窗口的矩形盖住整块屏幕」，于是最大化的窗口也算全屏，开着这一条就没法对最大化窗口画手势。现在 `GestureService.IsTrueFullscreen` 四条一起判：不是 `Progman` / `WorkerW` / `Shell_TrayWnd` / `SHELLDLL_DefView` 这些壳窗口、没有最小化、**不是最大化**（`IsZoomed`）、**样式里既没有 `WS_CAPTION` 也没有 `WS_THICKFRAME`**（无边框窗口 —— 游戏的「无边框全屏」正是这种），最后才是矩形盖满 `rcMonitor`（±2 像素）。结果是：真全屏和游戏的无边框全屏仍然不接手势，最大化窗口照常能用。判定抽成 `IsTrueFullscreen(FullscreenFacts, RECT, RECT)` 纯函数，自检直接喂数据，不用真开全屏程序。
- **自检里的临时文件名改成唯一**：`SelfTest.Gestures.cs` 导 WGestures 的样例原来固定写 `%TEMP%\clp-gestures-selftest.json`，部署脚本起的一次性自检和另一轮自检撞上时会被独占，抛 `UnauthorizedAccessException` 把整轮自检中断在第 24 项（部署因此回滚过一次）。现在名字带进程号与 GUID，跑完自己删。
- **自检 4606 → 4685 项，0 失败**（剪贴板被别的程序占着时，两条图片验证会写成「环境限制，跳过」，那一轮计 4684 项）：新增全屏判定 7 条（无边框盖满 / 少 2 像素 / 最大化 / 带边框拉满 / 只铺满工作区 / 桌面壳窗口 / 最小化）与内置模板 60 余条（模板数、id 唯一、名字说明代码非空、不碰 os / io、要参数就有参数提示、`Find` 命中与未命中、动作表里 `luaTpl:<id>` 全部在「Lua 脚本」分类且排在「打开脚本管理」前面、用户脚本全删后模板仍在）。
- 版本号 1.5.1 → **1.5.2**。

## v1.5.1 — 按住触发键缩放窗口不再发黏：写窗口不进钩子等重绘，吸附目标改后台枚举

- **修手感：按住触发键用右键改窗口大小时，鼠标像被限制了速度**。根因在每帧写窗口那一步 —— 以前照 hooks.c 用 `MoveWindow(…, bRepaint: TRUE)`，它内部会 `UpdateWindow`，等于**在低级鼠标钩子的回调里同步等目标程序把这一帧重排重画完**。缩放时窗口每帧都要重排，这一等就是十几毫秒，钩子被堵住，后面的事件只能排队，表现出来就是"右键变慢、发飘"。
- **改成 `SetWindowPos(…, SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER)`**：几何照样当场生效（`MoveWindow` 内部本来就是 `SetWindowPos + 重绘`），但不再逼着目标程序立刻画完 —— 标脏交给它自己的消息循环。松手前如果还有没写出去的帧，会补一帧，窗口不会停在差几像素的地方。
- **算出来和现在一模一样就不写**：拖右边缘时上下挪一下、或者手抖 1 像素，几何根本没变，再写一次只是让目标程序白重排一遍。
- **写窗口太慢就自动合帧**：每帧量一次写窗口的耗时，超过 4 毫秒就跳过下一帧、8 毫秒后用**最新坐标**补一帧（被合掉的中间帧不留误差）。程序不慢的时候完全走同步写，一帧都不少；程序一直慢的时候事件全部走"合帧 + 定时补帧"，钩子线程一帧都不阻塞 —— 自己调，不用你选。
- **吸附目标的枚举搬出钩子线程**：`SnapEngine` 以前每 50 毫秒就在钩子里同步跑一次 `EnumWindows` + 每窗 `GetWindowRect`（代码注释自己写着那次要 20~40 毫秒），缩放时每 50 毫秒就顿一下。现在改成"不可变快照 + 后台线程刷新 + 缓存 120 毫秒"：钩子线程永远读上一份，换窗口 / 换档位时也不再同步全量枚举。快照整份替换、绝不就地改，读的一侧完全免锁。
- **自检加两条断言**：光标没动的重复事件不再写窗口（`FramesWritten` 不增），缩放时同一位置重复事件同理。4604 → **4606 项，0 失败**。原来那几条"鼠标事件一返回窗口就在新位置""手停下来窗口也停下来"照样过 —— 快的那条路还是同步写。
- 版本号 1.5.0 → **1.5.1**。

## v1.5.0 — 把 WGestures 2 剩下的八项全补齐：多步手势、Lua 脚本、手势菜单、沿边、回放、导入导出

- **多步手势（最多 8 步）**：触发方式多了「多步手势」，一条手势由步骤序列组成 —— 画一笔 / 按一组键 / 滚轮四向 / 甩到某个角 / 贴着某条边。识别时先按停顿（300ms）把轨迹切段，再对步骤数、类型、方向逐项比对（笔画步仍走 WG 引擎的弧长距离），命中要求每一步都在容差内。详情卡新增步骤清单：加一步（画一笔 / 按一组键 / 滚轮 / 角落 / 贴边）、删一步、清空，行上写「画一笔 ↑」「滚轮向上」。MouseGesture.Steps 与 GestureStep 一起进设置、克隆、导入导出。
- **沿边移动 + 边缘双击转角落**：触发方式多一项「沿边移动」（贴住某条边滑一段，感应区随「起手距离」），引擎按末点贴边 + 轨迹贴着同一条边判定；四角手势支持 420 毫秒内双击同一个角触发（IsEdgeDoubleTap）。
- **同形手势按目标层级择优**：同一个形状同时存在于全局与某个程序时，程序专属那条胜出 —— 判据是「都在容差内，且程序专属不比全局差 0.02 以上」（MatchWithScope / ScopeRank），不再看谁先命中。
- **手势演示回放**：详情卡「录制」旁边多了「回放」，把形状在光标旁 220 像素见方的小舞台里画一遍（12ms 一个点，末端标「已识别」），用来确认自己录的是什么形状。
- **手势级导入导出（.ipg）**：页面右上角两颗按钮，导出当前档位的手势表（JSON，带 Steps 与作用域），导入按「签名 + 形状」去重并报「导入 N 条，跳过 M 条重复」；坏文件有明确提示，最多一次 500 条。
- **手势菜单**：新动作分类「手势菜单」，每个菜单一条「弹出菜单」动作（外加「打开菜单管理」）。弹层是独立置顶窗口（不抢焦点、点别处就收），支持 1..9 快选、方向键换选中、回车执行、Esc 收起；条目是「动作 ID + 参数」，所以菜单里能放任意动作。管理窗三栏（菜单 / 条目 / 条目详情），支持新建、复制、删除、上下移；Settings.GestureMenus 落盘。
- **Lua 脚本动作（MoonSharp 2.0.0）**：动作分类「Lua 脚本」，每个脚本一条动作。编辑器左列表 / 右代码 + 结果，右侧一行中文速查表；ip.* 覆盖发键、点鼠标、跑动作目录动作、开程序 / 网址 / 文件夹、读写剪贴板、窗口控制、计时与参数。沙盒是 Preset_HardSandbox | ErrorHandling（没有 io / os / require / loadfile），独立线程跑、5 秒超时、异常一律转成结果文字不外抛，输出上限 8000 字符。
- **托盘图标开关 + 设置窗口置顶**：手势参数卡最后两行 —— 「显示托盘图标」（ShowStatusIcon，默认开，TrayIcon.ApplyVisibility 立即生效，不销毁对象）与「设置窗口置顶」（PrefWindowTopmost，默认关）。
- **自检 4512 → 4604 项，0 失败**：多步手势模型（步上限、深拷贝、四种标题）、步骤距离（同形 / 类型 / 滚轮方向 / 按键规范化）、PickSteps、ScopeRank 与 MatchWithScope、EdgeAt / HugsEdge / CornerAt / NearestCorner（用 GetSystemMetrics 取虚拟屏边界，不写死分辨率）、.ipg 往返与去重、动作目录里 lua: / menu: 的注册与删除、两个新偏好默认值，以及 Lua 脚本（输出回传、ip.arg、ip.action 回调、沙盒拦住 os / io、语法错与运行时错不外抛、停用脚本照样登记）。
- **--render 新增四张图**：gestures-steps.png（多步手势详情与步骤清单）、lua-scripts.png、gesture-menus.png（菜单管理三栏）、gesture-menu-popup.png（鼠标旁的弹层），进 docs/screenshots/；README 的手势节、动作分类表、功能表与界面表同步，docs/gestures-vs-wg2.md 的 2.10 / ④ 从「缺什么」改成「v1.5.0 补了什么」。
- 版本号 1.4.2 → **1.5.0**。

## v1.4.2 — 「直达链接」与「运行程序 / 命令」讲和：同一个目标框，命令行归命令

- **修冲突：填一整行命令行不再被当成网址**。以前在「直达链接」目标框里写 `notepad.exe D:\笔记.txt`，识别器认不出（不是网址，也不是磁盘上现成的文件），旧代码于是硬塞给「直达网址」，而 `UrlUtil.Normalize` 又因为句子里有空格返回 null —— 最后整串被丢给 shell，弹一个看不出原因的错。现在识别多了一档 `SmartKind.Command`：首词是可执行程序（或 `cmd` / `powershell` / `wt` 这类 shell 前缀）且后面还带参数，就算命令，绑到「系统功能 → 运行程序 / 命令」上，参数原样传过去；带空格的真实文件路径仍然优先判成文件（存在性检查在命令判断之前）。
- **两个功能不再互相清空参数**：`IsContentArgAction` 与 `SameArgFamily` 把 `runProgram` 和 `webPage` / `openFolder` / `openFile` 收进同一族 —— 绑着命令时点一下「直达链接」分类，命令行不会再被抹成空串；反过来从「移动 5 个字符」切到「运行程序 / 命令」，那个残留的 5 也会被清掉（以前会执行「运行 5」）。
- **「直达链接」面板认得命令**：徽标显示「命令」、说明写清「按这个键就运行它，后面的参数原样传过去」、「浏览…」按钮藏起来（命令行没有可浏览的目标）。认不出又不带空格时仍沿用补 https 的老行为；带空格则明确提示怎么写，不再静默失败。
- **对照表修了两处过度声称**（`docs/gestures-vs-wg2.md`）：prefs.json 的 `PathBorderWidth` 在 Input Plus 没有对应字段（描边粗细是 overlay 里按轨迹粗细 + 2 算的），托盘图标也一直都有（`TrayIcon.cs` 的 NotifyIcon + 手势开关菜单），缺的只是「显示 / 隐藏托盘图标」这个偏好。
- **自检加了 15 条**：命令识别（带参数、加引号、带空格未加引号、shell 前缀）、两个反例（`hello world`、`今天 天气` 不算命令）、真实文件优先、动作映射到 runProgram、参数族互通、提示文案说清参数原样传。4497 → **4512 项，0 失败**。
- **`--render` 新增 `keys-command.png`**（目标框里填一整行命令时的徽标、提示与隐藏的「浏览…」），且目标栏标签与两段说明都补上了「命令」；文档图进 `docs/screenshots/`。
- 版本号 1.4.1 → **1.4.2**。

## v1.4.1 — 触发键不再和手势抢鼠标；手势设置窗改成卡片版式，补上「全屏程序里不接管」

- **修 bug：按住「按住拖拽」的触发键时，鼠标归它**。以前按住 Enter 再点右键想改窗口大小，右键却被鼠标手势接走，窗口没动、反而画出一道手势 —— 两套功能抢同一颗鼠标键。现在触发键一按下，手势服务就整段让路：不吞事件、不起笔画、也不改滚轮（`AltDragSink.TriggerHeld` → `HoldDragService.IsTriggerHeld` → `GestureService` 的 `OnButton` / `OnWheel` 首部门禁），松开触发键立刻恢复。自检里钉了两条断言（按住为真、松开归零）。
- **「手势设置」窗口改成和全站一致的卡片版式**：三张白卡 —— 「开关快捷键」「手势外观」「手势参数」，卡内是 `Text.H2` 标题 + 一句 `Text.Tertiary` 说明 + 行间细线，行左标题说明、右控件；窗口底色从 `Brush.Surface` 改成 `Brush.Background`，跟设置页、按住拖拽页站在同一个视觉体系里。v1.4.0 刚搬进来时内容是平铺在白窗口底上的，只有一条细线和一个折叠头，看着像另一套软件。
- **窗口底栏不会再被挤掉**：根容器换成 `DockPanel`，底栏先占位、内容再滚 —— 滚动区长短都不影响「关闭」。
- **新增「全屏程序里不接管」（WGestures 2 的 `DisableInFullscreen`）**：手势参数卡最后一行，出厂关。前台窗口（视频、游戏、浏览器 F11）的矩形盖住所在显示器整块屏幕时不接手势；桌面 `Progman`/`WorkerW` 与任务栏不算。判定只做几次很轻的 User32 查询，异常一律当「不是全屏」，不会因为一次查询失败就把手势卡死。
- **渲染工具修了对话框截图裁边**：`RenderTools.Save(Window, …)` 现在把根元素的 `Margin` 算进 `RenderTargetBitmap` 的尺寸里 —— 以前对话框底栏会被裁掉半截（`Render(root)` 把布局偏移一起算进去了）。
- 自检全过、0 失败（**4497 项**，比上一版多两条触发键门禁断言）；`--render` 新增 `gestures-prefs-params.png`（手势设置窗口滚到底、参数卡整张），和 `gestures-prefs.png` 一起换进 `docs/screenshots/`；README 的手势一节与界面表同步。
- 版本号 1.4.0 → **1.4.1**。
## v1.4.0 — 手势设置独立成窗，Qbar 接上 Everything 官方 SDK

- **「鼠标手势」页瘦身**：「启用手势」开关挪到页面右上角、紧挨着「录制新手势」左边，开关旁边多了一颗齿轮。手势外观、手势参数、手势开关热键全部搬进齿轮打开的「**手势设置**」窗口 —— 以前这一页上半部分被两块折叠面板撑得很长，列表得往下翻才看得见，现在打开页面就是列表。
- **手势开关热键可以自己定了（默认空着）**：窗口第一行「开关快捷键」，点「录制」按一下组合键就设定，点「清除」还回去。**出厂是空的 —— 不占用任何组合键**，跟按住拖拽那个默认 Enter 的做法不一样（那个功能出厂也是关的，不会抢键）。
- **Qbar 的文件搜索改走 Everything 官方 SDK**（`Everything64.dll` 的 IPC，不是另起 `es.exe` 进程）：同一个查询通常几毫秒回来，`ext:pdf`、`size:>1mb`、`path:` 这些 Everything 自己的语法原样可用；结果按完整路径去磁盘核实一遍，索引里已经删掉的条目不会出现在下拉里。
- **找不到 Everything 也不影响用**：DLL 自动找（`Program Files\Everything` → 注册表安装位置 → 正在运行的 Everything 进程所在目录 → `InputPlus.exe` 旁边），客户端没开就退回 `es.exe`（便携版只带命令行工具的情况），两者都不行还有本地索引兜底。
- **「Qbar 面板」右栏多了一张「文件搜索」卡**：一行状态（**已连接 Everything 1.4.1.1026** / **Everything 没在后台运行** / **没有检测到 Everything**）+ 找到的 DLL 路径 + 「用 Everything 搜全盘文件」开关（出厂勾上）+ 「重新检测」「启动 Everything」「下载 Everything」三个按钮。关掉开关就完全不碰 Everything，进程也不会被拉起来。
- **SDK 的坑记一笔**：`Everything_SetSearchW` / `GetResultFullPathNameW` 是 Unicode 接口，用委托绑函数指针时默认按 ANSI 编组 —— 症状是「不报错、永远 0 条」。两个委托都显式写了 `CharSet.Unicode`。
- **顺手把 WGestures 2 的对照写进 `docs/gestures-vs-wg2.md`**（202 行）：识别内核逐项对齐，另列出还差的四样（多步手势、托盘状态图标 + 全屏禁用、手势级导入导出、手势菜单）。
- 自检全过、0 失败（4495 项）；`--render` 新增 `gestures-prefs.png`（手势设置窗口）与 `qbar-files.png`（文件搜索卡），这两张和 `gestures.png`、`qbar.png` 一起换进 `docs/screenshots/`。
- 版本号 1.3.1 → **1.4.0**。

## v1.3.1 — 「程序例外」搬进右栏「当前状态」，改成一键一条的清单

- **「程序例外」不再占左栏那段文本框**：整块挪进右边「当前状态」卡片，位置在状态行下面、分隔线之后。顶上还是那两个按钮（「选择程序…」挑 exe、「点选窗口」直接点屏幕上的窗口），下面一行一条列出来 —— 进程名一行，副行「完全不接管」，行尾「删除」一点就拿掉。一条都没有的时候是那句「还没有例外程序：所有程序都用左边的全局参数。」，版式照「平滑滚动」页右栏那版做，两个页面的例外清单现在长得一样。
- **手输没丢**：清单下面那只小框照样能一行一个往里写，支持 `*` 通配，敲完即生效、清单跟着刷新；按钮挑来的、手输进去的是同一份数据。
- **左栏最底下只剩「窗口例外」**：原来「程序例外 / 窗口例外」两块合成一块，标题下面直接是那只文本框，说明改成「进程名|窗口类名，如 *|TaskSwitcherWnd。程序例外在右边「当前状态」里。」，另外补了分隔线，和上面的抽帧参数分开。
- **渲染与文档**：`--render` 里那张 `holddrag-lists.png` 的取景改成「左栏滚到底 + 右栏停在卡片顶」，一张图里两边都看得见；`docs/screenshots/holddrag.png`、`holddrag-lists.png` 换成新版面的渲染图，README 参数表与图注同步改。
- 自检全过、0 失败（4495 项）。
- 版本号 1.3.0 → **1.3.1**。

## v1.3.0 — 「按住拖拽」定稿：触发键可自定义，界面与文档补齐

- **「按住拖拽」留在正式版里**：内核就是 AltDrag 的 `hooks.c`（v1.2.12 搬进来的那一份），默认触发键 **Enter 回车**，页面上点一下「Enter 回车」就能换成任意单键 —— 空格、Shift、Ctrl、Alt、F1~F24、鼠标侧键都行，旁边的「默认」一键回到 Enter。出厂关，右上开关一开就生效，不用重启。
- **触发键选择窗跟随主题**：`TriggerKeyWindow` 补上 `Theme.WindowChrome.AttachTo(this)`，和其它对话框一致 —— 深色主题下不再顶着一根系统白条。
- **README 第十四节按现在的实现重写**：删掉 v1.1 旧引擎的描述（外框、HUD、方向键分屏、Ctrl+Z、按程序规则都已随 v1.2.12 一起删了），参数表换成页面上真实存在的那 14 项；首屏功能表与「界面」页表里那两行同步改掉；`docs/screenshots/holddrag.png`、`holddrag-lists.png` 换成新界面的渲染图。
- 自检全过、0 失败（4493 项；另有 2 项取词断言因为这次是后台跑、抢不到前台焦点而自动跳过，与功能无关）。
- 版本号 1.2.12 → **1.3.0**。

## v1.2.12 — 「按住拖拽」整体重做：内核换成 AltDrag 的 hooks.c，触发键可自定义

- **旧引擎整套删掉**（18 个文件）：工作线程消息队列（`DragWorker`）、协调器（`Coordinator`）、拖拽引擎（`DragEngine`）、窗口写入器（`WindowActions`）、触发状态机、程序规则、抖动触发、键盘平铺、布局存储、逐帧轨迹账本与诊断、以及覆盖层那一套（外框、HUD、提示气泡、分层位图窗口）。跟着一起消失的是：画在窗口周围的外框、拖动时的大小胶囊、Ctrl+Z 撤销、方向键分屏、布局快照、按程序规则、黑名单，以及 `drag-diag.txt` / `drag-trace.txt` 两份日志。
- **内核换成 AltDrag**：`hooks.c` 的拖拽几何逐条搬进 `AltDragSink`（一个 `IInputSink`）。鼠标事件在钩子线程里**同步**算位置、**同步**写窗口，中间没有任何队列、没有任何工作线程 —— 「手停下来窗口还在动」这类追帧问题从结构上不复存在。几何计算仍是原来的 `AltDrag.cs` / `SnapEngine.cs`（贴边、Aero 半屏、缩放九宫格、双击、多显示器还原），一行未改。
- **触发键改成自定义单键，默认 Enter**：页面上点「设置触发键」，按一下你要的那个键就算选中 —— Enter 回车、空格、Shift、Ctrl、Alt、F1~F24、鼠标侧键都行。另配「吞掉触发键」，打开后按住它时别的程序收不到这个键（不会顺手打出一个回车）。
- **五个鼠标键各自映射 AltDrag 的八个动作**：拖动 / 改大小 / 关闭 / 最小化 / 置底 / 置顶 / 居中 / 什么都不做。默认左键拖动、中键与右键改大小、侧键不做事，与 AltDrag.ini 一致。
- **贴边与多显示器照 AltDrag 的配置面**：吸附四档（关 / 屏幕边与任务栏 / 再加窗口外侧 / 再加窗口内侧，默认第四档）、吸附距离（`SnapThreshold`）、Aero 贴边（顶边最大化、两侧半屏、四角四分之一屏）、拖到别的屏自动最大化（含「一秒后自动还原大小」那一档）、起拖时是否抢焦点、移动与缩放的抽帧倍数。
- **拖拽中的临时修饰键照 AltDrag**：Shift 强制贴边、空格临时关掉贴边、Esc 立刻收手（不吞键）、Ctrl 把光标锁在当前这块屏幕里。
- **例外照 AltDrag 的 `[Blacklist]`**：程序例外按进程名（一行一个，支持 `*` 通配），窗口例外按「进程名|窗口类名」（默认带上 `*|MultitaskingViewFrame`、`Volume Control|Windows.UI.Core.CoreWindow`、`*|TaskSwitcherWnd`、`*|TaskSwitcherOverlayWnd`、`|#32770`）。
- **自检重写**：真窗口 + 假光标走完整链路（按住触发键 → 按下 → 移动 → 松开 → 缩放 → Esc → Shift），并钉住最要紧的一条 —— `OnMouse` 一返回窗口就已经在新位置、手停 300ms 期间一帧都不补。全过、0 失败（4495 项）。
- 版本号 1.2.11 → **1.2.12**。

## v1.2.11 — 写窗口频率闸门 + 「钩子延迟 / 端到端」两列诊断

- **真实数据**（安装版 11-19 22:54、22:55 两次拖动）：拖一个 200% DPI 下的 Chromium 窗口（2214×1371）时，`写耗时 平均=5.9ms 最大=14.5ms`、每秒 138 个鼠标事件、127 次 `MoveWindow` —— 目标程序八成的界面线程时间都花在响应窗口移动上，反而画不出新帧，手感就是"不跟手、松手还在动"。
- **写窗口频率闸门**（`DragEngine.Step`）：写一次窗口超过 2ms 才算"贵"；贵的时候两次写至少隔 `max(屏幕刷新间隔, 上次写耗时 × 2.5)`，上限 20ms。轻窗口（0.x ms）不闸，照旧一个事件写一次，手感不受影响。
- 被挡下的帧**不写窗口、也不更新 `_lastTarget`**（收尾对账只跟真正写过的矩形比），另外挂一个一次性补写定时器：手停下来之后，最后那个位置一定落到位 —— 省帧可以，停短不行。
- 诊断行新增两列：`钩子延迟`（`MSLLHOOKSTRUCT.time` → 我们拿到事件）与 `端到端`（事件发生 → 窗口写完）。这两列能把"晚在钩子里 / 晚在工作线程 / 晚在目标程序"分开，不用再猜。
- 自检全过、0 失败（4508 项，新增 2 条：闸门会挡帧、被挡下之后补写仍把最后位置落到位）。
- 版本号 1.2.10 → **1.2.11**。

## v1.2.10 — 把「排进队列 → 开始写窗口」的平均滞后从 26ms 压下来

- **吸附目标改成带缓存**（`SnapEngine.CollectIfStale`，50ms）。原来每一帧都重跑一遍 `EnumWindows` + 逐窗 `GetWindowRect`；窗口多的机器上这一步要 20~40ms，而拖动帧间隔只有几毫秒 —— 队列里永远是"上一帧还没写完，下一帧已经在等"，表现就是窗口总比手慢半拍。吸附目标（屏幕、任务栏、别的窗口）不会在 50ms 内变位置，缓存之后绝大多数帧只做一遍几何计算。
- **拖动期间把系统定时器精度提到 1ms**（`timeBeginPeriod(1)` / `timeEndPeriod(1)`，移动开始与收尾成对调用）。默认 15.6ms 的 tick 会把各类线程唤醒反复量化成 15/31ms，正好对得上诊断里 `滞后 最大=47ms 平均=26ms` 那种取值分布。
- 诊断行里的 `滞后` 一列就是这两项的验收指标：改之前一次真实拖动是 `平均=26.0ms 最大=47ms`，改完应当落在个位数。
- 自检全过、0 失败（4514 项，新增 2 条守卫：吸附缓存还在、定时器精度还在）。
- 版本号 1.2.9 → **1.2.10**。

## v1.2.9 — 拖动中的虚线外框改走合并信箱：不再往覆盖层线程堆积压

- **每帧的外框位置从 `SetRectNow`（每帧一条 `SetWindowPos`，带 `SWP_ASYNCWINDOWPOS`）改成 `SetRect`（合并信箱）**。覆盖层窗口由它自己的线程持有，`SetRectNow` 只能异步投递；覆盖层线程一旦被 `UpdateLayeredWindow` / 缓冲区重建占住，消息队列里就堆下十几条过期位置，松手之后才追上 —— 屏幕上的表现就是虚线框还在往前滑一段。合并信箱同一时刻最多一条在途，`DrainApply` 只取最新那一帧，队列不可能变长。悬停预览（`_hoverRect`）本来就走 `SetRect`，这次只是把拖动中的那条路也并过去。
- 隐藏路径不变（`HideOverlay` / `HideNowSync` / `HideNow` 仍是立即生效），收尾不会因为合并而漏掉一帧应当隐藏的框。
- 自检全过、0 失败（4512 项）。
- 版本号 1.2.8 → **1.2.9**。

## v1.2.8 — 轨迹留最近四次、松手后再看三秒；每帧少一次跨线程往返

- **轨迹保留最近 4 次拖动**（原来是整份覆盖、只留最后一次）。"跑一段距离"往往隔几次才撞见一次，覆盖写会在你回头看的时候正好把现场洗掉。现在 drag-trace.txt 里按块拼接，超过 4 块丢最旧的一块。
- **松手后采样 1200ms → 3000ms**。松手后的位移如果持续一秒以上，旧窗口根本拍不到尾巴。
- **起拖行补三项**：被拖窗口的进程名与 pid（进程=chrome:12345）、窗口 DPI、光标所在显示器的屏幕矩形与工作区矩形（屏=0,0 3840x2160 工作区=0,0 3840x2160）。这三种信息是判读"窗口自己动"的前提 —— 200% 缩放、最大化矩形多出 26px 这些现象全靠它们解释。
- **每帧少一次跨线程往返**：写完回读（落点 最大偏差 那一列）从每帧一次改成每 8 帧一次。偏差是"目标程序跟不上"的累积症状，不会只落在没采样的那几帧里，最大值照样抓得到；目标程序越重，这笔省下来的时间越明显。
- **轨迹里的 `写=` 现在把 Aero 那几帧也算进去**（贴顶最大化走的是 SetWindowPlacement / SW_MAXIMIZE，不走 MoveWindowDrag）。以前贴顶那一下会被标成 `←矩形动了但我们没写`，看着像第三方在动窗口，其实就是我们干的。
- 自检全过、0 失败（4512 项）。
- 版本号 1.2.7 → **1.2.8**。

## v1.2.7 — 轨迹里多了「屏幕上的实际画面」：矩形没动而画面在动，这一版能看出来

- **新增 `框=` 列**：每帧同时读 `GetWindowRect`（窗口矩形）和 `DwmGetWindowAttribute(DWMWA_EXTENDED_FRAME_BOUNDS)`（DWM 扩展边框，也就是屏幕上真正画出来的那圈）。正常窗口两者只差一圈不可见的边框，差值恒定；**差值一帧一帧变、而窗口矩形不动，就是"画面在动、几何没动"**，那说明责任在目标程序的合成/重排（XAML、Electron 这类），不在拖拽核。
- **新增起拖行**（`# 起拖：…`）：移动/缩放、起手是不是最大化、本次抽帧倍数、吸附基线、起点矩形、起拖光标、目标窗口类名。最大化窗口的还原路径（`SW_RESTORE`）是唯一会让窗口"自己动一下"的合法路径，这一行能让它一眼现形。
- 有变化才记一行改成"光 / 矩 / 框 / 求 / 偏 / 写 / 事 / 补 / 吸 任一变化"，每行末尾仍带 `←我们写的` / `←矩形动了但我们没写` / `←光标动了但没有事件`，另加 `←框在动、矩没动（画面在动）`。
- 自检全过、0 失败（新增的 `框` 采样不影响任何断言）。
- 版本号 1.2.6 → **1.2.7**。

## v1.2.6 — 逐帧轨迹账本：把「手停了窗口还在动」的每一帧都记下来

- **为什么还要一版**：1.2.5 修掉的是"松手那一帧被饿死"的竞态。装到机器上之后的两次真实拖动里，诊断账本是 `请求=549 写=549`、`落点 最大偏差=0px`、`滞后 最大=16ms`、`收尾补写=0`、松手后 400ms 无尾迹 —— 我们写下去的位置每一帧都精确落在光标上，松手之后也确实没有再写一帧。账面和症状对不上，就不能再靠改代码猜。
- **新增逐帧轨迹账本**（`Core/DragTrace.cs`，落在数据目录的 `drag-trace.txt`，只留最近一次拖动）：拖动期间每 8~16ms 采一次「光标 / 窗口真实矩形 / 这一帧请求的矩形 / offset / 写窗口累计 / 收到的移动事件累计 / 100ms 补帧累计 / 吸附级别」，有变化记一行，没变化每 250ms 记一行；松手之后再采 1200ms，正好覆盖"跑一段"的那段。
- **判读方式**（文件头里也写着）：矩形在动、写次数没涨 → 不是我们干的，第三方在动这个窗口；写次数在涨、光标没动 → 我们自己算错了（offset 变了）；光标在动、事件数没涨 → 光标自己在动（驱动平滑、`SetCursorPos`），我们只是跟着它；光标在动、事件数也在涨 → 真实输入没停（触摸板惯性、远程桌面的平滑光标）。
- 每行末尾带 `←我们写的` / `←矩形动了但我们没写` / `←光标动了但没有事件` 标注，责任一眼分清。
- 自检新增 **1 条**守卫（采样方法必须存在、`drag-trace.txt` 路径必须解析得出来），合计 **4505 项全部通过、0 失败**。
- 版本号 1.2.5 → **1.2.6**。

## v1.2.5 — 松手之后窗口还会再动：收尾帧被饿死的竞态修掉了

- **病根**（`Core/DragEngine.cs` 的 `End` / `Cleanup`）：松手时的"最后一帧"是排给工作线程的，可 `End` 的 `finally` 紧接着就 `Cleanup()`，把 `_session.Hwnd` 清成 0。工作线程醒来时 `Step` 里 `if (!Native.IsWindow(s.Hwnd))` 直接把它半路饿死——**最后一帧根本没写下去**，`_lastTarget` 还停在上一次成功的那一帧上，紧接着 `ReconcileTail` 拿这份旧矩形去"纠正"窗口，于是松手的一瞬间窗口会被拽回几帧之前的位置，看起来就是"手停了窗口还在动"。
- **改法**：照 AltDrag 的样子（它在钩子里同步 `MoveWindow`，压根没有这条时间差）把收尾改成同步——`End` 里直接 `FinishTail(...)`：写最后一帧 → 拿刚写下的矩形对账 → 发 `WM_EXITSIZEMOVE` → 记诊断 → 藏 HUD。一次拖动只多这几毫秒，换的是"松手即落位"。
- **新增松手后 400ms 尾迹采样**（`TraceTail`）：只要松手后窗口矩形还在变，就往 `drag-diag.txt` 记一行 `移动/缩放 尾迹：松手后又动了 N 次（400ms 采样，同期我们写了 M 帧）`，每次变化带上毫秒数、落点与当时的光标。**M=0 说明不是我们在动它**，M>0 才是拖拽核的问题——把责任一次性分清。
- 诊断行新增 `落点 最大偏差=Npx`：每帧写完立刻回读，差得越多说明目标程序越跟不上（钳制尺寸、卡在重排里），和链路积压无关。
- 自检新增 **2 条**真窗口断言：*能开始第二次拖动*、*`End()` 一返回窗口就已经停在最后一次光标位置*（后者在 1.2.4 上必失败，因为收尾是异步的）。合计 **4504 项全部通过、0 失败**。
- 版本号 1.2.4 → **1.2.5**。

## v1.2.4 — 拖拽核不再有自己的发挥：位移门槛、DPI 缩放阈值、抽帧补帧全部按 AltDrag 原样

- **删掉「拖过多少像素才算拖动」**：以前起拖要等光标挪过一定距离（`DragThreshold` / `DragOutThresholdPx`），AltDrag 的 `hooks.c` 没有这道门——按下触发键、鼠标一动就 `MoveWindow`。两个设置项连同设置页「高级」里那一整节（位移门槛、拖出阈值、角区百分比）一起删掉。
- **吸附阈值不再按 DPI 放大**：原来会把 `SnapThreshold` 乘上窗口所在显示器的缩放比（150% 屏上 20 变成 30），`hooks.c:225-230` 就是 ini 里那个 20，一律按物理像素。缩放屏上「明明没到边上却吸住了」的感觉随之消失。
- **照 ini 把抽帧默认值改成 `MoveRate=2` / `ResizeRate=5`**：每 2 个鼠标事件写一次移动、每 5 个写一次缩放，跟 `AltDrag.ini` 出厂值一致；设置里写 0 也落回这两个数。
- **补上 AltDrag 的 `MOVE_TIMER`**（`hooks.c:1849-1854`、`1999-2008`）：抽帧开着的时候，如果低层鼠标钩子被系统掐掉（光标还在动、钩子不再送事件），每 100ms 用当前 `GetCursorPos` 补一帧。以前遇到钩子被掐，窗口就停在原地等下一个事件。
- **`AutoRemaximize` 补齐三档语义**（`hooks.c:1974-1997`）：ini 里是 0 关 / 1 开 / 2 开且**一秒后还原**。现在设置里多一个「重新最大化后一秒还原」开关，打开后把最大化窗口拖到别的显示器、窗口重新最大化，1 秒后自动退回复原尺寸，并按光标在新显示器里的相对位置重算抓取点（`RestoreAfterRemaximize`：解锁 → 比例换算 offset → `SW_RESTORE`）。
- 自检新增 **12 条**：抽帧 2 时只挪光标不喂事件、100ms 定时器必须把窗口补到光标位置；重最大化后还原必须解锁、退出最大化、offset 按比例重算；`ScaledThreshold` 方法必须不存在、配置里不能再有 `DragThreshold` / `DragOutThresholdPx`、抽帧默认 2 / 5、`AutoRemaximize` 默认开而「一秒还原」默认关。合计 **4502 项全部通过、0 失败**。
- 版本号 1.2.3 → **1.2.4**。

## v1.2.3 — 缩放两个方向都能调：抓在侧边中段上下拖，高度也跟着动

- **病根**：AltDrag 的九宫格起手（`hooks.c:1700-1710`，38% / 62% 分界）在"只有一条轴落在中间带"时会把那一轴锁死——抓左边框中段（纵向落在 38%–62% 之间）上下拖，`ResizeGeometry` 里那一轴原样透传（`posy = wnd.Top; wndheight = wnd.Height`），于是只有宽度会变、高度一动不动。窗口越高中间带越宽，所以表现成"有时候"只改左右。
- **改法**（`Core/AltDrag.cs` 的 `Rebase`）：只有**恰好一轴**落在中间带时，把那一轴换成"离得近的那条边"——上半→上边、下半→下边、左半→左边、右半→右边，offset 随之改成到那条边的距离；两轴都落在中间带时，仍然保留 AltDrag 的四向对称扩张。等于把旧版 `Zones.Resize` + `NearestCorner` 的"两个方向都动"接回到 AltDrag 的几何里，缩放算式本身一行没动。
- 抓侧边中段时缩放光标跟着变（左右箭头 → 斜向箭头），光标形状就是"实际会动的那两条边"，不再骗人。
- 自检新增 **7 条**真窗口断言：底边下拖只改高、左边框中段也能改高且不挪上边、右边框中段横拖只改宽、上边中段下拖上边跟着走且能改宽、抓正中仍是四向对称扩张。合计 **4489 项全部通过、0 失败**。
- 版本号 1.2.2 → **1.2.3**。

## v1.2.2 — 按住拖拽的内核整体换成 AltDrag：搬动 / 缩放 / 吸边 / 最大化还原全部照原版重写

- **拖拽核按 AltDrag 的 `hooks.c` 逐段重写**（不再是"看起来像"）：起拖（黑名单、最大化快照、MinMaxInfo 查询、环形窗口表）、Aero 拖动（拖到屏幕顶最大化、四角各占四分之一、上缘一条带半屏、左右下三边半边屏、还原时保留原尺寸）、九宫格缩放（38%/62% 定边、左上回推原点、右下不夹）、`MoveSnap`/`ResizeSnap` 吸边（显示器完整矩形 + 任务栏 + 其它窗口外侧/内侧，命中一次就把阈值收成实际差值，永远吸最近的那条）、双击标题最大化 / 双击边框摆半屏、Shift 临时开吸附（3 档）、Space 临时关、Ctrl 夹住光标不让它出屏、ESC 取消拖动、缩放时注入一对假 Ctrl、`WM_ENTERSIZEMOVE`/`WM_EXITSIZEMOVE` 与八向缩放光标。
- **删掉 Input-Plus 自己的分区拖拽**（`Core/Zones.cs`）：拖到边缘摆位现在完全由 AltDrag 的 Aero 那套接管，两套并存只会打架（同一帧两处都想决定窗口多大）。触发键、程序例外 / 按程序规则、HUD、外框、撤销这些仍是我们自己的产品层，一条没动。
- **修「手停了窗口还在跑一段」**（上一版只把坐标换成现取光标，积压还在）：工作线程以前每个鼠标事件都往队列里排一条消息，**队列没有上限**——线程被抢走一百多毫秒就能攒下几十条过期位置（诊断里"合并峰值 47"就是），松手后窗口从几十毫秒前的位置一路追到光标现在的位置。现在改成 **最新坐标信箱 + 单帧在途**：坐标只更新不改队列长度，线程醒来取最新值写一次；工作线程优先级提到 Highest，写窗口那两毫秒尽量不被抢。
- **拖动诊断补两处**：新增"滞后"一列（从排进队列到开始写窗口的最大 / 平均毫秒），并且把"合并峰值""写耗时""请求 / 写 / 跳过"改成**每次拖动起算**——以前这些计数只在进程启动时归零，记的是开机以来的累计值，看着像单次拖动的问题。
- **修右栏「点选窗口」被滚动条压住**：`AppPickButtons` 写死 `Width="304"`，比视口宽 7px，多出来的正好落在滚动条底下，右列那个按钮被切掉一条。改成跟随容器拉伸、内容右侧留 18px 给滚动条。
- 自检新增 **3 条**压测（连打 60 个移动事件后落点必须正好是最后一个光标位置、线程队列里始终只有一条在途、排队延迟不超过一帧），合计 **4490 项全部通过、0 失败**。
- **补上 Win7 两个形态**：`net7.0-windows` 那条线一直编不过（`CS9058`：`Native.cs` 的 `POINT` / `RECT` / `SIZE` / `ColorAccent` 用了 C# 12 主构造函数，而 net7 锁在 C# 11；另有 `Interlocked.Read(in …)` 的 `in` 重载要到 .NET 8 才有）。四处改成显式字段 + 构造函数、两处改传 `ref`，功能一字未改；这次四个形态一起出：Win10/11 x64、Win10/11 x86、Win7 自包含 x64、Win7 自包含 x86。
- 版本号 1.2.1 → **1.2.2**。

## v1.2.1 — 拖窗不再「手停了窗口还在跑」：位置改成写的那一刻现取光标

- **病根**：拖动这条路上有三段排队 —— 钩子回调 → 工作线程 → 目标程序。AltDrag 是在钩子里现取 `GetCursorPos` 再同步挪窗；我们原来把**事件里带的那个坐标**（几毫秒前的位置）排进队列，链路一慢，队列里就攒下一串「过去的坐标」，挨个写下去，窗口就是在追历史 —— 手停了它还在跑，最后停在几步之前的地方。
- **现在只在写窗口的那一瞬间取光标**：`Step` 一进来就用 `GetCursorPos` 覆盖掉事件里的坐标（`DragEngine.CursorProbeForTest` 留给自检注入假光标，免得测试去挪你的鼠标）。队列里积多少旧点都没关系，写下去的一定是「此刻手在哪」。
- **照 AltDrag 抽帧**：`AppConfig` 里本来就有 `MoveRate` / `ResizeRate` 两个字段，一直没人读；现在 `DeliverCursor` 按它们每 N 个鼠标事件才排一次写（1 = 每个事件都写，默认就是 1）。这两个字段跟 AltDrag 的 `MoveRate=2` / `ResizeRate=5` 是同一个意思：宁可少写，也不许排队。
- **松手对账**：`End()` 收尾那一帧写完，回读 `GetWindowRect` 跟最后一次请求的矩形比一次，对不上就补写一遍（`ReconcileTail`），然后才发 `WM_EXITSIZEMOVE`。以前是「只记请求、不验实际」，目标程序把自己弹回去我们也不知道。
- **补上跳过判定的漏洞**：移动时「同位置不重复写」是必要的，但原来只跟上次**请求**比，目标程序自己挪回去就永远补不上。现在每 8 次跳过会真读一次窗口矩形核对。
- **新增明文诊断 `drag-diag.txt`**（数据目录里，和 `logs\app.log` 并存）：每次拖动结束记一行 —— 时长、请求 / 写入 / 跳过帧数、漂移修正次数、写窗口耗时（平均 / 最大）、工作线程合并峰值、收尾补写次数与残余偏差、钩子耗时峰值。再遇到「拖不准」，这行数字直接指出是排队、是目标程序卡、还是钩子慢。
- 自检新增 **6 条**：对账算术（严丝合缝不算偏 / 偏 3,-4 / 目标自己改尺寸）、真窗口 + 假光标验证「事件里的过期坐标不会把窗口带跑」、「光标走 40,50 窗口就跟 40,50」、「松手后停住不再自己跑」、诊断文件确实写出来了。合计 **4485 项全部通过、0 失败**（另有几条前台窗口 / 遮罩相关的检查会按当时环境跳过，行数在 4485–4487 之间浮动）。
- **修「关于」页一直显示 1.1**：界面上的版本号取的是程序集版本（`UpdateService.CurrentVersion` ← `AssemblyVersion`），而前几次发版只改了文件版本（FileVersion），程序集版本还停在改名时的 `1.1.0.0`。所以装的是 1.2.1、界面写着 1.1，更新检查也会一直以为「有新版本」。这回把 `AssemblyVersion` 跟上到 `1.2.1.0`，关于页、标题徽章、更新比较三处一起正。
- 版本号 1.2.0 → **1.2.1**。

## v1.2.0 — 手势列表能排序了（按名称 / 触发方式 / 动作，还能拖动自定义顺序）；左上角边缘手势回来了

- **手势列表多了一个排序下拉**：「鼠标手势」页筛选行右边现在有 **自定义顺序（默认）/ 按名称 / 按触发方式 / 按动作** 四档。后三档是只读视图 —— 只看不动表，切回「自定义顺序」还是你拖出来的那套顺序（排序用的是稳定排序，切来切去不会把表搅乱）。
  - 按触发方式：笔画 → 按住滚轮 → 角落单击 → 角落悬停 → 贴边滚轮，同一类里再按按键（左 / 右 / 中 / 侧键 1 / 侧键 2），最后按标题，一眼就能看清「右键都绑了什么」。
  - 按动作：同一个动作的手势挨在一起（把所有「关闭」排一块儿看），改动作前先看看有没有重复绑。
- **按住手柄拖动 = 自定义顺序**：选「自定义顺序」并且没在筛选时，每行左边露出一个拖动手柄；按住上下拖，蓝线标出落点，松手就插到那儿，拖到列表上下边缘会自动滚。它**只在你当前看得见的那些行之间搬**：先筛「全局」再拖，别的应用专属手势位置一点不动；拖完立刻落盘并跟着备份 / 同步走。
- **「边缘手势 · 左上角」回来了**：整表导入 WGestures 2 配置时，配置里带的 BuiltinsVersion 让内置补种一次都没跑过，四角悬停与八条贴边滚轮就是这么丢的（gesture-import.txt 里只留下一条 WGestures 的「静音」角落单击）。1.2 把内置版本抬到 12，升级时会把 **四角悬停（左上 / 右上 / 右下 / 左下）+ 八条贴边滚轮** 一次补齐，动作是原来那套（左上角切下一个软件、右上角快速设置、右下角开始菜单、左下角切换桌面）。
- **同一个角落可以同时有「悬停」和「单击」两条**：以前占位判断把两种触发方式混在一起，WG 导入的「静音」（到左上角点一下）就把「悬停在左上角」永远挡住了。两者在引擎里是两条不同的路，现在各留各的：进到角上先出悬停动作，再右击才静音。
- 自带手势库 12 条边角默认（四角 + 八条贴边滚轮）跟着这次升级一起落到老配置里，gesture-import.txt 之后不再出现「边缘手势栏 0 条」的情况。
- 自检新增 **31 条**：排序四档的归一化（认不出的词退回自定义顺序）、按名称 / 按触发方式 / 按动作的实际顺序、同名保持原顺序、拖动只重排可见子集（夹在中间的别的行原地不动）、插到自己前后视为没动、下标越界与视图对不上都不干活、微调边界；以及「只有一条 corner 1（静音）时 Ensure 会补出 hotcorner 1、四角齐全、补过一次不再补」。合计 **4479 项全部通过、0 失败**。
- 版本号 1.1.2 → **1.2.0**。

## v1.1.2 — 按住拖拽右栏重排：程序例外与按程序规则改成一条一行

- **长按时长默认 600 → 300 毫秒**：300 毫秒更跟手，按住就能拖，松手前那点犹豫不会变成「没反应」。想更稳可以自己在页面里调回 600，范围仍是 100–3000。
- **黑名单改名「程序例外」**，和「平滑滚动」里的叫法统一（同一个概念不再有两种说法）。
- **程序例外与按程序规则搬进右栏「当前状态」**：以前它们在这页最底下，得先往下翻才知道有这回事；现在跟平滑滚动一样，右栏常驻「两个挑程序的按钮 + 一条一行的清单」，左边只留手感参数。
- **清单是配置的视图，不是第二份数据**：一条一行（程序名 + 行为说明），右边「恢复 / 删除」点一下就撤掉；下面的「手动输入」框仍留着（通配符、一次贴一整串、导入别人的规则时用），改哪边另一边立刻同步，不会出现两份不一致。
- **外框样式只留三套**：细线环、虚线环、流光边。柔光 / 柔和投影 / 霓虹 / 四角标 / 括号 / 底部条 / 四角点 / 焦点环全部删掉 —— 挑起来省事，也不用再看一堆用不上的预览。老配置里存着已删样式的，读进来会自动回落到虚线环，不会画不出来。
- **修「鼠标手势 · 作用目标」被截断**：左栏原来是 StackPanel，它给子项无限高，卡片里那行 *（手势列表的滚动区）永远量不到边界，卡片就一路长到窗口外面 —— 底下没有圆角、也不滚动。改成两行 Auto / * 的 Grid 后，卡片贴着窗口下沿收口、圆角完整，列表自己带滚动条。
- **拖动改成「事件驱动」，跟手了（照 AltDrag 的做法）**：以前每帧挪完窗口要睡到「刷新率间隔」再挪下一次（144 Hz 睡 7 毫秒、60 Hz 睡 16 毫秒，而且 Sleep 经常睡过头），睡的那点时间把后面排队的鼠标位置一起往后压 —— 手已经在动，窗口还在等。现在鼠标每报一次移动就立刻把窗口挪过去，不排队、不睡帧，1:1 跟手。**「跟随刷新率」这个选项因此删掉了**：它只在鼠标事件比屏幕快的时候有用，可它压出来的正是抖动。
- **顺手调了每帧里的顺序**：先挪窗口，再画 HUD 与外框。装饰晚一帧没人看得出来，可它们排在前面，那份开销就直接落到手上变成延迟。
- **修右栏清单只显示第一条**（本轮另一个 bug）：出图脚本原来按视觉树找「第一个」滚动区，撞上的是左栏那个，右栏没动，规则清单第二条被视口裁掉。现在点名滚动右栏。
- 自检新增 13 条（三套样式表、旧样式 id 已失效、老配置自动回落默认样式；分号清单能拆成一条一行、删一条不影响别的、按程序名删规则；两条反射守着「跟随刷新率」的配置字段与节流属性确实已经不存在），合计 **4453 项全部通过、0 失败**。
- 版本号 1.1.1 → **1.1.2**。
## v1.1.1 — 挑程序不再手打：平滑滚动与按住拖拽用同一对「选择程序… / 点选窗口」

- **两个页面的「添加应用」统一成软件里最常见的那两个按钮**：「平滑滚动」的右栏「程序例外」原来是单独的「添加程序…」，现在和别处一样是 **选择程序…（挑 exe）/ 点选窗口（点屏幕上的窗口，认它背后那个 exe）**；「按住拖拽」的黑名单与按程序规则填程序名也可以直接点这对按钮挑，不用手打进程名。
- **规则栏多一行「新加的规则是」**：先选行为（完全不接管 / 只允许移动 / 只允许缩放 / 接管但不画外框），再点按钮挑程序，写进去的就是 `程序名=行为`；同名程序再挑一次只换行为，不会多出一行。黑名单同理，重复添加会被拦住并提示。
- 挑完自动落盘：黑名单框里字母大小写不敏感去重，空行会被抹掉；写进去的是程序名（例如 `obs64.exe`），要通配符或一次贴一整串时照样能手打。
- 「点选窗口」取不到 exe 路径时会提示改用「选择程序…」，不会静默什么都不做。
- 自检新增 8 条（追加去重 / 保序 / 忽略大小写、规则同名换行为不新增行、行为留空按 Ignore 等），合计 **4439 项全部通过、0 失败**。
- 版本号 1.1.0 → **1.1.1**。

## v1.1.0 — 「按住拖拽」并入：长按触发键直接拖窗口

- **新页「按住拖拽」（侧栏在「平滑滚动」下面）**：原来是独立软件 HoldDrag（长按一个键接管鼠标去拖窗口），现在整份引擎搬进 Input Plus —— `src/InputPlus/Modules/HoldDrag`，29 个文件、13454 行，只去掉它自己的托盘 / 更新器 / 安装器。按住触发键（默认回车）后：**左键拖 = 移动窗口，右键拖 = 调整大小，中键拖 = 最大化 / 还原**，松手即完成。
- **手感参数一条不少**：触发键（空格 / Shift / Ctrl / Alt / Tab / CapsLock / 鼠标侧键 1·2 都行）、触发方式（按住 / 切换）、长按时长（默认 300 毫秒）、三个键各自做什么；外框三套画法 × 17 色或跟随系统强调色、粗细 / 圆角 / 不透明度；拖到边缘自动贴边（阈值 8 像素）、按住时方向键分屏、拖动 HUD（宽 × 高 + 坐标）、5 秒内 `Ctrl+Z` 撤销、双击左键最大化、右 1/4 区双击、从最大化拖出还原、置顶、允许满屏窗口、允许拖自己的窗口；黑名单（支持 `*` 通配）与按程序规则（`wps.exe=Ignore; code.exe=MoveOnly; game.exe=NoFrame`）。
- **出厂关**：默认触发键是回车，开着等于抢走回车键 —— 这是 HoldDrag 自己的默认值，塞进一个日常打字的软件不合适。开关一点就生效，不用重启；关着时钩子根本不装，鼠标键盘的行为一个字节都不变。
- **和鼠标手势不打架**：手势按住起始键画一笔，按住拖拽按住触发键按鼠标键，两套钩子各认各的事件；同一个键同时当两边起点也不会互相吞噬。配置整份存在设置的 `HoldDragJson` 里，跟着加密备份 / 同步 / 导出走。
- **自检新增 `SelfTest.HoldDrag.cs` 35 条**：默认关、空配置解析出的默认值、JSON 往返、坏值收敛（长按 99999 → 3000、粗细 0 → 1、不透明度 500 → 100、无效样式 → 默认、触发键 K:0x00 → 回车）、关着时不装钩子、写回配置会通知宿主保存且不会顺手打开功能。合计 **4429 项全部通过、0 失败**。
- **顺手两处**：下拉框改用 ComboBoxItem（这套自定义模板里 DisplayMemberPath 不生效，界面会退化成打印 `HoldDragPick { Id = …`）；csproj 关掉 net7 那条 NETSDK1138（Win7 专线是有意保留的），构建回到 0 警告 0 错误。
- README 新增「十四、按住拖拽」，后面七节顺延（界面→十五 … 许可→二十二），简介表与界面表都各加了一行。
- 版本号 1.0.0 → **1.1.0**。
## v1.0.0 — 正式改名 Input Plus；鼠标手势与平滑滚动出厂自带，并跟着配置一起走

- **改名**：`Keyboard Enhance` / `KeyboardEnhance` / `CapsLockPlus` 全部统一成 **Input Plus**（界面标题、托盘、关于页、帮助、文件名、命令行开关、日志、导出文件名）。可执行文件是 `InputPlus.exe`，数据目录 `InputPlus Data`，备份目录 `InputPlus Back`。**不是新软件**：1.0 之前的功能一条没少，版本号重置只是新品牌的第一版（老线停在 5.15.x）。
- **老数据自动搬**：启动时依次找 `KeyboardEnhance Data` / `Keyboard Enhance Data` / `CapsLockPlus Data` / `%LocalAppData%\KeyboardEnhance` / `%LocalAppData%\CapsLockPlus`，目标目录还没有配置就整份拷过来（`migrated.txt` 记一笔）；已有配置就一条都不动。环境变量 `INPUTPLUS_DATA` 为主，老的 `CAPSLOCKPLUS_DATA` 仍然认。
- **鼠标手势出厂自带**（本版重点）：新增 `Core/Gestures/BuiltinGestures.cs` + 嵌入资源 `Assets/gestures-builtin.json`，**52 条常用手势**（关闭窗口 / 刷新 / 前进后退 / 任务管理器 / 截图 / 媒体键 / 打开微信·QQ·思源笔记 / 贴边滚轮调音量亮度 / 四个热角）。定稿时按形状去重删了 4 条同形重复（休眠≈关闭只差 0.0071、与「退格」重复的 backspace、两条同形状的「新建」），并修了 3 处错误快捷键（任务管理器改走正式动作、截图改 Win+Shift+S、上/下一个桌面改成 Win+Ctrl+方向）。只在手势表为空时铺一次（`GestureDefaults.Version = 11`），老用户手里那套不被冲掉；用户把手势全删了也会重新铺。
- **内置手势已经脱敏**：写死本机用户名的三条路径换成 `%ProgramFiles%` / `%LOCALAPPDATA%` 环境变量（`ActionContext.RunProgram` 与 `ExpandPath` 都会展开），依赖本机脚本的「校园网连接」与会抢角落点击的角落静音不进库。自检里有正则守着，带用户名、`C:\Users`、`D:\software` 一律判红。
- **WGestures 2 配置整表导入**：`--gesture-import <文件> [--keep]`，`.wg28bw`（zip 里的 gestures.json）和裸 JSON 都吃；默认先清空再导，`--keep` 只追加；按形状去重、跳过纯点击与脚本类条目；报告写 `InputPlus Data\gesture-import.txt`。
- **按项导出补两组**：`鼠标手势`（全部手势 + 识别参数）与 `平滑滚动`（参数 + 每程序例外），导出的 JSON 与 WebDAV 备份都能只带这两组；导入时整块替换，导入后滚动服务立即重载。
- **备份扩展名**：新的备份叫 `InputPlus(时间).inputplus`；`.keyboardenhance` / `.clpbak` 仍然能读、能恢复，云端稳定别名 `keyboardenhance-latest.keyboardenhance` 也还有回退（读到旧名会顺手补一份到新名）。
- **品牌文案去重**：侧栏副标题改成「键盘 · 鼠标 · 自动化」，关于页不再出现「Input Plus（Input Plus）」，窗口标题不再重复。项目主页与自动更新指向 `QQQOrange/Input-Plus`。
- **松手先切尾再比**：人画完会往回带一下，WG 原版边画边判所以不在意，本软件只在松手时整条比一次，这 15 px 回勾足以把距离顶到 0.2 上限 → 「明明画对了不出手」。现在松手时按弧长切掉末尾 16 px（最多 25 %）先比，切尾结果是「差一点」时才回看整条；1800 样本整条比判对率 56 % → 85.4 %，收笔回勾 15 px 场景 47.4 % → 98.9 %。
- 自检 **4395 项全部通过、0 失败**（新增内置手势条数 / 唯一 id / 默认启用 / 脱敏扫描 / 老用户不被覆盖 / 按项导出两组 / 老数据目录迁移等用例）。
- 版本号 5.15.0 → **1.0.0**。
## v5.15.0 — 手势认不出来了：采样点太密，压不进识别引擎；顺手去掉夜间模式下那圈浅色外框

- **「最大化」画完判成「未识别」（这一版的主因）**：鼠标钩子每 2 像素才记一个采样点（`src/InputPlus/UI/GestureService.cs:955`），1~2 px 的手抖会让每一小段的方向乱跳 90°，18° 合并阈值压不掉这些点 —— 手绘一条笔画最后有 174~931 个折点。而移植过来的 WGestures 2 引擎上限是 `WgStroke.MaxPoints = 128`（`src/InputPlus/Core/Gestures/WG/WgStroke.cs:31`），`DistanceTo`（同文件 `:219`）一超限就直接返回 +∞，于是**一律判成「不可比」、一律未识别**。拿现场配置里 45 条手势做回归（每条画成自己的样子 3 次）：修复前 129 次里命中 0 次。
- **修复是把前端统一成一条流水线**（`src/InputPlus/Core/Gestures/GestureEngine.cs` 的 `StrokeOf`）：归一化 → 每 4 单位重采样（点数夹 24~400）→ 窗口 `max(1,count/120)` 的滑动平均 → RDP 简化；简化后还超 128 点就把容差 ×1.7 重压（最多 8 轮）。**先重采样再平滑**是关键：按点数取平滑窗口时，3 个点的直角模板会和几百点的手绘做同样半径的平均，直角被抹成斜坡，实测距离 0.12（超阈两倍多）。改完同一批数据 129/135 命中（95%），「最大化」9 组扰动（手抖 3 px、画大 20%、画小 20%、歪 6°、歪 12°、4 px 快速画）全部认出来。模板与手绘现在走同一条前端（`EntryFor`、`AwaitsLonger` 里的模板侧也改成 `StrokeOf`），不存在「模板按折点、手绘按像素」的错位。
- **新增诊断开关 `--gesture-probe`**（`src/InputPlus/Core/Gestures/GestureProbe.cs`，接线在 `src/InputPlus/Core/CliFlags.cs` 与 `src/InputPlus/App.xaml.cs`）：把每条手势的模板当成手绘交给引擎，报命中率与最佳/次佳差距，另加一段「笔画撞车」—— 两两比模板距离，只报 ≤ 阈值的、且跳过双方各自限定了不同 AppPath 的。现场数据里撞了 16 组：添加滴答清单任务 ≈ 搜索书签、历史记录（0.0000）、前进 ≈ 下一曲（0.0000）、上一曲 ≈ 上一个桌面（0.0001）、粘贴 ≈ 粘贴并 Enter（0.0005）…… 这些是配置里两条手势本来就是同一个形状，引擎再准也只能二选一，得改掉其中一条。
- **夜间模式下窗口外面那圈浅色外框**：`src/InputPlus/UI/Theme/WindowChrome.cs` 原来把 DWM 边框染成 `Brush.Border`（深色主题 #2A3040）—— 它贴在深色界面外面就是一条浅灰的线，看着就像白框。现在设 `DWMWA_COLOR_NONE` + 可见框线厚度 0，同时把 `DWMNCRP_ENABLED` 打开（云母背景要求非客户区由系统绘制，而 `MainWindow.OnSourceInitialized` 里设的是 DISABLED，两处本来就打架）。
- **边框要反复设**：系统会在最大化/还原、DPI 变化、从最小化回来、换主题时把这几个 DWM 属性重画回默认值（深色下默认是浅色，所以白框时有时无）。新增 `WindowChrome.AttachBorderless`，加载、激活、状态变化、DPI 变化、换主题都重设一遍；`MainWindow` 里原来那段 `OnSourceInitialized` 手工调用整段删掉，只留注释指向它。复拍核对：窗口左右边沿的像素由修复前的 42,48,64 变成 20,24,33（内容色），最大化与还原之后依旧是内容色，屏幕最外圈也没有亮线。
- 自检新增 5.15 四条（`src/InputPlus/SelfTest.Gestures.cs`）：500 个抖动点的直线压得进引擎上限、3 点折线模板与同形手绘距离 < 0.01、同一条线画快画慢（采样密度差 4 倍）判定一致、平滑之后首尾点不动。合计 **4298 项通过、0 失败**。
- 版本号 5.14.0 → **5.15.0**。
﻿## v5.14.0 — 平滑滚动：把 SmoothScroll 的手感整段搬进来

- **新页「平滑滚动」（侧栏在「鼠标手势」下面）**：滚轮不再一格一跳，而是一格拆成一段缓动曲线 —— 开始快、尾巴长。曲线与参数照抄 SmoothScroll（`source/SmoothScrollGUI/SmoothScrollGUI/AppOptions.cs`）：步长 120 像素、动画 360 毫秒、曲线尾巴 4，字段名与含义一一对应，同一个数字在两边指的是同一件事。落在 `Core/Settings/ScrollOptions.cs`（参数与每程序规则）、`Core/Scroll/ScrollMath.cs`（曲线、像素换算、分帧取整）、`Core/Scroll/SmoothScrollService.cs`（接管与注入）。
- **出厂关**：装完软件就改掉整台机器的滚轮手感并不礼貌，所以 `ScrollOptions.Enabled` 默认 false —— 这是与 SmoothScroll 唯一的差别。打开后状态行实时写「已接管 N 次滚轮，注入 M 像素」；关掉时滚轮事件原样放行，一个字节都不改。
- **十项参数**：步长 / 动画时长 / 曲线尾巴 / 连续快滚时加速（默认关）/ 加速触发间隔（默认 70 毫秒）/ 最多加速到几倍（默认 7）/ 横向滚动也平滑 / Shift + 滚轮转横向 / 反转方向 / 触摸板精细滚动交给系统（默认开 —— 触摸板一格会发几十个小 delta，本来就是连续的，再插一层缓动只会发黏，而且全吞下来会明显加重钩子回调）。
- **程序例外（右栏「添加程序…」）**：每个程序可以点「禁用」（它在整个程序里不平滑，滚轮原样交给系统 —— 游戏、修图这类要精确一格一格滚的），也可以只给它单独设步长与动画时长；空字段表示跟随全局，与手势的作用目标表一个思路。匹配复用 `GestureTriggerMap.SameApp`（全路径或文件名都认）。
- **挂载顺序**：与鼠标手势共用同一条鼠标钩子，顺序是 手势 → 平滑滚动 → 原来的滚轮绑定 —— 给某个程序绑了 Caps+滚轮时，那一下仍然归绑定，不会被平滑吃掉；自己注入的滚轮带标记，不会再被自己接管，所以不会越滚越快。
- **导航**：侧栏第 9 项、`NavOrderForTest` 14 项（`SelfTest.Ui` 里「导航顺序表是 13 项」跟着改）。第一次出图 `scroll.png` 拍到的却是「快速上手」页 —— `MainWindow.Navigate` 认的是 `NavOrderForTest` 的下标，只改 `MainWindow.xaml` 的 Tag 与三处 switch 不够。
- **自检新增 `SelfTest.Scroll.cs` 38 条**：曲线两端与 0..1 四十点单调、`PixelsFor` 四例（120 / -120 / 三倍 / 反转）、137 像素分 45 帧累加正好 137（余数不丢）、`Normalize` 夹取五条、`FindRule` 五例、四条放行条件（总开关关 / 注入事件 / 触摸板小 delta / 滚轮绑定占用）、整段动画的注入总量。注入函数换成 `SendForTest` 收集器，finally 里置空 —— 跑自检不会真的滚桌面。总计 **4297 项全部通过、0 失败**。
- **出图两处修补**：左卡的滚动条是叠在内容上的，一开始把「像素 / 毫秒 / 倍」压掉一截，内层 StackPanel 加右 12 DIP 让位；新增 `SetSampleAppsForRender` 拍 `scroll-apps.png`（Photoshop 跟随全局 / Starfield 禁用），例外列表的空态与两档状态因此也进了回归截图。
- 英文语言包补 36 条，共 **3305 键**；README 新增「十三、平滑滚动（v5.14 起）」，后面八节顺延（界面→十四 … 许可→二十一），简介表、界面表、FAQ 的节号一起改；帮助页插一节 **⑪b 平滑滚动**（沿用 ⑤b / ⑧b 的编号习惯，不改后面 ⑫~⑱）。
- 版本号 5.13.1 → **5.14.0**。
## v5.13.1 — 手势页三处积病：设置卡自己会滚、应用程序作用目标能删、被禁用的程序一眼看得出来

- **展开「手势外观」后整页不能滚**（先报上来的那条）：总开关那张卡是 Auto 行撑开的，两块折叠面板一展开，卡片自己长到几百 DIP，把下面「边缘手势 / 手势列表 / 手势详情」三栏的 `*` 行挤成 0 —— 而整页外面又没有 `ScrollViewer`，于是内容比窗口高却谁也滚不动，下半截永远看不见。现在这张卡里套了一层 `OptionsScroll`（`GesturesView.xaml:103` 起），`MaxHeight` 由 `UpdateOptionsScrollLimit()`（`GesturesView.xaml.cs`，`ActualHeight - 380`，下限 200）跟着窗口高度走，展开多少内容都在卡内滚，三栏高度不动。
- **左列「应用程序」新加的作用目标删不掉**：以前只有分组行带删除按钮，应用程序行只有「禁用」，一个手动加过目标的程序想收回去只能改配置文件。现在 `Row(...)` 多一个 `deletable` 参数，应用程序行也出「删除」；点击走新的 `OnDeleteTarget`（原 `OnDeleteGroup` 改名），里面按 `IsAppScope` 分流到 `DeleteAppTarget`：先数这个目标下有几条手势，`AppDialog.ConfirmDanger` 明确告诉你要连带删掉几条，确认后一次性清掉手势、`Targets` 里的路径、`DisabledTargets` 里的禁用记录和 `TargetList` 里的 `GestureTarget` 四项，选中态退回「全局」，提示「已删除作用目标「x」」。分组行的删除逻辑原样保留（组里的程序不受影响）。
- **程序被禁用后看不出来**：原来只是把「禁用」按钮的文字换成「恢复」，整行颜色和其它行一模一样，扫一遍列表根本分不清哪个程序被关了手势。现在禁用行三处变化 —— 行底 `Brush.DangerSoft` 浅红（选中态仍是蓝，选中优先）、图标转 `Brush.Danger` 且透明度 0.7、名字转 `Brush.TextTertiary` 并在下面加一行 10.5 号红字「已禁用」；「恢复」按钮也换成蓝色描边。中途试过把「已禁用」做成胶囊放在名字右边，行宽不够时会把名字挤成一个点，已推翻。
- **顺手两处**：作用目标里的应用名去掉 `FileDescription` 的「Windows 」前缀（微软的 exe 全都叫「Windows 资源管理器」「Windows 命令处理程序」，左列宽度下以前一律显示「Windo…」，两个程序分不清），左列从 248 加宽到 264；中列的触发方式摘要改成「启用 61 · 禁用 0」（原来带「条」字，被 MaxWidth 截成「禁用（」）。
- 出图多拍一张 `gestures-disabled.png`：`--render` 会临时把第一个应用程序目标置为禁用（只改内存不落盘），拍完还原 —— 禁用态的样式不靠人手动点也能进回归截图。同时把手势页的首帧等待从 220ms 放宽到 700ms（之前偶尔拍出一张白图，是拍早了，不是页面画不出来）。
- 英文语言包补 9 条（Disabled、两个 tooltip、三条删除确认、启用/禁用摘要等），共 3269 键。
- 自检 **4258 项全部通过、0 失败**（本轮只动 UI，用例数没变）。
- 版本号 5.13.0 → **5.13.1**。

## v5.13.0 — 手势识别只剩一套引擎：方向串退休、老手势按方向串合成轨迹，录制与列表里的箭头全部撤掉

- **识别只剩一条通路（这一版的核心）**：v5.11 把 WGestures 2 的引擎移植进来了，但接入层还是两套 —— `GestureService.MatchBucket` 把候选拆成「有轨迹的」和「只有方向串的」两桶，后者继续吃 v5.10.6 的方向串编辑距离（`MatchPatternOnly`，阈值 0.30、最佳与次佳差 0.20、>0.55 才算确定）。于是同一条手势的命中结果取决于它「存没存过轨迹」，同一个画法能认出来也能认不出来。现在 `MatchBucket`、`MatchPatternOnly`、`SuggestionLines` 三块整个删掉，只剩 `GestureService.PickStroke` 一个入口：作用目标内 → 全局 → 通配兜底，笔画一律交给 `GestureEngine.Match` 打分，**没有第二套刻度**。
- **方向串降级成「人话摘要」**：`MouseGesture.Pattern` 不再参与任何判定。只有方向串、没存过轨迹的存量手势，由新增的 `GesturePattern.Sketch`（`Core/Gestures/GesturePattern.cs:190`）把 `↑→` 画成等长折线，再经 `GestureEngine.ShapeOf`（`GestureEngine.cs:77`）当模板进同一个引擎、同一个阈值。v5.11 里"从方向串合成的折线只有 3 点、和手绘几十点一比就被 10 倍点数比闸门踢出去，所以这条路不做"的结论**这次被推翻了**：折线经 18° 合并后本来就是「拐点数 + 1」个点，手绘同样的两段也只剩 3~5 点，闸门只有在「模板是一条 2 点直线、手绘是一整条弯笔」时才该触发 —— 那正是要拒绝的情况。
- **启动迁移 v10 给老手势补轨迹**：`GestureDefaults.Version` 9 → 10（`GestureDefaults.cs:310`）。遍历 `Kind=stroke` 且只有方向串的手势，用 `Sketch` 合成折线写进 `Path`、顺手 `Clean` 一遍方向串；已经有轨迹的一条不碰，通配的不碰。日志一行 `[手势] N 条只有方向串的手势已合成为轨迹，统一走形状识别`。内置预设表本来就没有笔画手势（只有 4 个热角 + 8 条贴边滚轮），所以这一步只动用户自己的存量数据，且只跑一次。
- **「识别手势立即执行」的前缀守卫改成按形状**：原来是「方向串是谁的前缀就先不执行」，方向串退休后换成 `GestureEngine.AwaitsLonger`（`GestureEngine.cs:253`）—— 把更长的候选模板按**已画弧长比例**截一段（`PrefixPath`，截点落在段中间就插一个插值点），比它和手绘的形状距离，还在阈值内就再等等。它只是「立即执行」的防误触守卫，不是第二套识别。
- **组合手势（`TryChord`，`GestureService.cs:507`）也跟着改**：以前要求「方向串和候选逐字相等」，于是方向串缓存坏掉的那条组合手势永远不触发；现在起手判据改成「指针走过起手距离」，再按形状比同一 chord 的候选，通配仍然最后兜底。
- **箭头全部撤掉**：录制窗口里画完就飘在角标上的 `↑→↘` 那串（`GestureRecordWindow.xaml` 的 `LivePattern` 与 `.xaml.cs` 里三处 `GesturePattern.Arrows`）删除，角标只留按键名和组合键，状态行写「录好了：右键 —— 点「用这一笔」填进手势。」；运行期覆盖层里那两个从来没人调用的死控件 `PatternBox` / `SuggestionBox`（`GestureOverlayWindow.xaml`）连同 `SetPattern` / `SetSuggestions` 一起删掉；手势列表的描述不再为「没轨迹的老数据」拼箭头，`DescribeShape` 与它专用的 `Arrow` 也一并删除。至此 `Arrows` 只剩两处还在用：`GesturePattern.Sketch` 内部拆方向串（合成折线要用），以及方向串自己的单元测试 —— 界面上一个都不剩。手势详情页「还没有笔画」时也不再画箭头，换成一行 tertiary 色的提示「还没有笔画：点「录制」画一笔，或者从别的软件导入一条。」
- **方向串打分代码彻底删除**：`GestureMath.cs` 里 `PatternThreshold` = 0.30、`PatternDistance`（带角度成本的编辑距离）、`ArrowCost`、`ArrowAngle` 整段删掉，只留一段说明「v5.13 退休，见 GestureEngine」；留着它就有机会被谁再调一次，两套刻度又会分叉。
- **自检 4259 项全部通过、0 失败**（`--selftest`，实跑）。用例跟着口径改：`PickStroke` 的四参重载（多一个 `pattern` 实参）删掉，11 处调用改成形状口径；「只有方向串的手势」原来断言 `!GestureEngine.CanMatch`，现在断言**能**合成几何模板并按合成折线命中；`PatternDistance` 的三条断言换成 `Sketch` 的四条（`↑→` 合成 3 点、通配合不出折线、`↑`/`↓` 合成到相反方向、同串合成逐点相同）；再补 10 条 v10 迁移断言（v9 设置里的 `↓` / `↑→` 手势跑完 `Ensure` 后拿到轨迹、方向串原样保留、通配与滚轮不合成、二次 `Ensure` 轨迹逐点相同、画一条抖动 ≤1.5 像素的竖线能在两条候选里按形状命中 `↓`）。
- 英文语言包补 98 条（两块面板的每一行说明、v5.12 的四类作用目标与 61 条触发方式两条帮助、Qbar / 云端同步 / 设备页、`KeysView` 的自定义按键输入框等），共 3260 键；「录好了」那一条里的全角空格换成半角（`en-US.json:3199`，自检的「英文译文里没有残留汉字」把 U+3000 也算汉字）；README 第十二节与功能表按「唯一引擎」改写（原来还写着「可一键切回旧版方向串引擎」和「录制时实时箭头」）。
- 版本号 5.12.1 → **5.13.0**。

## v5.12.1 — 手势页去掉重复设置：顶部只留总开关，画法与参数各一块折叠面板

- **同一个设置不再摆两份**（v5.12.0 留下的问题）：开关条上的「显示轨迹 / 轨迹透明度 / 轨迹颜色」原是 v5.11 的老控件，而 v5.12 又在「手势外观（WGestures 2 偏好）」里各摆了一份，同一个字段两个入口、默认值还可能对不上。现在开关条只剩一行：**启用手势 / 手势开关热键 / 录制 / 「这个目标 N 条 · 全部 M 条」计数**，其余全部收进两块折叠面板，一个字段只有一个控件。
- **删掉一个死控件**：开关条原来那个「轨迹颜色 → 统一」按钮写的是 `GestureOptions.TrailColor`，而 v5.12 的覆盖层只认 WG2 的「未识别 / 已识别」两个色加分键覆盖（`GestureOverlayWindow.xaml.cs:93`），这个统一色改了不会有任何反应 —— 与其留着骗人，不如删掉；`TrailColor` 字段还留着（`TrailColorFor` 的回退链还在用它），只是不再有入口。
- **两块面板重新分组，行格式统一**：「手势外观（WGestures 2 偏好）」7 行 —— 手势轨迹（开关 / 描边 / 粗细 / 透明度）、轨迹颜色（未识别 / 已识别）、分键颜色（右键 / 中键 / 侧键 1 / 侧键 2 / 左键 + 一键清零）、手势名称（开关 / 执行后淡出 / 描边）、名称颜色（已识别 / 已执行）、屏幕位置（0~1 滑杆）、起始超时（提示点 + 时长）。「手势参数（识别与起手）」5 行 —— **作用目标**（指针下方的应用 / 活动的应用窗口，从开关条搬进来）、最小识别距离、匹配容差、起手距离、换向系数。两块都是「左列 86 像素标签 + 右列控件」，标签列宽、行距、说明文字样式完全一致。
- **没设热键时框里写「未设置」**：以前是空框，看起来像刚被清掉了；现在占位文字用 tertiary 色，录制成功后立刻转回正常色。
- **分键颜色的「未配色」看得出来是未配色**：没配过的键，色块按「未识别」色画但透明度降到 0.28，鼠标悬停写明「未单独配色，跟随「未识别」色」；配过的照常不透明。以前是 0.45 的不透明黑，五个键看着像都配了深灰。
- **出图多拍一张 `gestures-prefs.png`**：两块面板默认收起，不展开就没人用眼睛验过排版（这也是 v5.12.0 里那两个死控件能一直躺着的原因）。`--render` 现在会展开两块各拍一张，拍完收回。
- 英文语言包补 13 条（分键颜色、名称颜色、超时时长、手势参数（识别与起手）、四条参数说明、「未设置」等），共 3162 键；README 第十二节、功能表、帮助页 ⑪ 按新布局改写。
- 自检仍是 **4251 项全部通过、0 失败**（本轮只动 UI 与文案，用例不变）。
- 版本号 5.12.0 → **5.12.1**。
## v5.12.0 — 手势作用目标扩成 WGestures 2 那四类、每条目标带 61 种触发方式、画法可调

- **作用目标从「全局 + 应用」两层扩成 WGestures 2 的四类**：**全局** / **分组**（group:<id>，一组程序共用一套手势和触发方式，左边「新建分组…」建）/ **应用程序**（单个 exe）/ **特殊目标**（任务栏、桌面）。判定顺序照 WG2 的 TargetList：**特殊目标 → 应用程序 → 所属分组 → 全局**，就近取一条，上一层没配才往下找。分组在运行时的命中走 GestureService.AppMatches（g.AppPath 以 group: 开头时按成员的 exe 全路径或文件名比，空组不命中），六处调用（按住滚轮、角落滚轮、贴边滚轮、物理按住滚轮、热角、候选列表）全部统一走这一处。
- **每个作用目标一栏「允许的触发方式」（WG2 的 TriggerList，61 条）**：5 颗鼠标键 + 8 个边角位置 ×（滑动 / 滑动 + 滚轮 / 滑动 + 5 颗鼠标键）。三态（默认 / 启用 / 禁用），点一条循环切换、三个按钮批量改，「默认」＝跟随上一层；判定是「这条触发方式在四层里任一层被启用就允许」，NoGestures 标记的目标直接拦掉。某条在所有目标里都关着时，那颗键**不参与手势**，事件原样交给系统（不吞、不补发）。
- **画法全部可调（WG2 的偏好页）**：轨迹开关、两侧描边（宽 PathLineWidth + 2）、识别前 / 识别后两种颜色（#RRGGBBAA，RGBA 不是 WPF 的 ARGB —— #FF5900FF 是橙红不是紫蓝）、粗细 1~4（默认 1.5）、整条轨迹透明度；手势名称开关、边框（LabelBorderWidth 倍率）、未执行 / 已执行配色、贴屏幕高度 0~1（默认 0.25，0 = 贴底、1 = 贴顶）、执行后立刻淡出；起始超时提示点开关。全在「手势外观（WGestures 2 偏好）」折叠区里，全部实装到覆盖层，不只是存字段。
- **老配置的「显示轨迹」继续有效**：ShowPath 改成计算属性（_showPath && ShowTrail），v5.11 之前把轨迹关掉的用户升级后仍然是关的，不需要迁移；新 UI 勾上时同时写两个字段。
- **自检 4219 → 4249 项**（新增 SelfTest.Gestures.Wg2.cs 的 33 条：WG2 颜色按 RGBA 解析与 Format 往返、0x30 半透明、坏色值回退；61 条触发方式无重复且每条都有中文名、8 个边角位、MaskOfCorner 四角映射、鼠标 vk 映射、键盘码不产生触发键；出厂三目标顺序与 Ensure 幂等；继承顺序十一条（默认允许、应用压全局、分组只对组内、分组能开全局关掉的、应用压分组、后建分组优先、任务栏 / 桌面只管自己、NoGestures 拦组、AnyEnables 并集）；分组手势命中 / 不命中 / 空组；ShowTrail=false ⇒ ShowPath=false）。实跑 --selftest：通过 4249 / 失败 0（条数随系统环境浮动）。
- 英文语言包补齐本轮新增的 123 + 4 条文案（共 3145 键）；帮助页 ⑪ 增三条说明（四类目标与判定顺序、61 条触发方式三态、特殊目标只管触发方式）；README 第十二节与功能表按四类目标改写。
- **出图多拍两张**：`--render` 现在会把「允许的触发方式」展开拍一张 `gestures-triggers.png`（61 条胶囊 + 三态配色，展开前记得收回去），并把使用指南 ⑪ 那节的尾巴单独拍一张 `help-gesture-guide-tail.png`（`GuideScroll` 只有 420 高、一节 24 条，不滚到尾巴新写的那几条永远没人用眼睛验过）。两张连同刷新后的 `gestures.png`、`help-gesture-guide.png` 一起放进 `docs/screenshots/`。
- 版本号 5.11.0 → **5.12.0**。

## v5.11.0 — 手势识别引擎换成 WGestures 2 的移植、Caps+数字变窗口槽位、唤出窗口有动画

- **手势识别引擎整个换掉（这一版的核心）**：笔画匹配不再是「v5.10.6 那套形状 + 方向串双层判定」，而是 **WGestures 2.9.1 的识别引擎逐行移植**（`src/InputPlus/Core/Gestures/WG/`，对着反编译源码 `A/J.cs`、`a/p.cs`、`A/G.cs` 一行行核出来的，不是仿写）。原理：一笔先按 18° 阈值合并成折线（`WgStroke.Add`，点坐标先 `Rounded()`），再压成「累计弧长 s + 方向角 θ」的曲线，两条曲线之间算 `∫(Δθ)²·ds` 的耦合距离（`WgEngine` 的带 0.2 上限动态规划，`A/G.cs:520` 的 `return num11 * (num6 + num5)` 逐行对应）。闸门也照抄：手绘侧超 128 点、两侧点数比超 10 倍直接判「不可比」。实测同一个形状落在 0.010~0.017、不同形状 0.071 以上，阈值取 **0.05**（出处 `A/m.cs:126` 的 `A_f11 = 0.05` 与 `:498` 的 `if (!(num > b()))`，不是 HIT_TEST 那个 `==0.0`）；候选太像时的择优常量 0.01 同样来自 `A/m.cs:129`。
- **接入层（`Core/Gestures/GestureEngine.cs`）**：模板用 `ConditionalWeakTable` 按「点数 + Path 指纹 + Pattern」缓存，改一条手势的轨迹会自动重建，不用手写失效逻辑。`GestureService.MatchBucket` 里候选**分两堆**：有轨迹的走新引擎（`WgStroke.FromNormalized`）、只有方向串的老手势继续吃旧的方向串编辑距离 —— 因为新引擎的距离是「形状 + 采样密度」联合的，从方向串合成的等长折线经 18° 合并只剩 3 点，和手绘几十点一比就被 10 倍点数比闸门踢出去（这条路实测永远不命中，所以不做）。「识别手势立即执行」用更严的 0.035，并且保留原来的前缀守卫（还有更长的候选时先不执行）。组合手势（`TryChord`）一行没动 —— 那是本软件独有的语义，和笔画识别无关。
- **闭环手势额外留一层旧引擎兜底**：新引擎按固定起笔算 `s`，画圈换个起点角度、或者顺时针改逆时针，在它眼里就是另一条曲线。人画圈记不住从哪儿起（那条 QQ 手势 463 个点就是报障现场），所以「画出来的是闭环」且新引擎没命中时，回落到旧引擎的形状比较，并且**只接受同样是闭环的候选** —— 容错留在闭环上，别的形状不许串味。
- **识别引擎可以切回去**：「鼠标手势」页新增「识别引擎」下拉（WGestures 形状 / 旧版方向串），阈值框跟着切换口径（WG 引擎 0.005~0.3，默认 0.05；旧引擎 0.05~0.9，默认 0.26），两个值分别保存、互不干扰。内置手势表不受影响：`GestureDefaults` 里本来就只有「悬停到角落 / 贴边滚轮」，没有一笔画手势。从 WGestures 导入的手势自带真实点阵（导入器一行没改），天然进新引擎。
- **`Caps+数字` 变成 Capslox 那种窗口槽位**：新增动作「记住当前窗口到槽位」（`bindWindowSlot`，参数 1~10，默认绑在 `Caps+LAlt+1`~`Caps+LAlt+0`）—— 按一下把当前前台窗口的程序记进槽位，右下角提示「槽位 3 已绑定：chrome.exe」，同时把第 1 层对应的 `Caps+数字` 改成普通的「切换窗口」绑定。所以切换、循环、没开就自动启动全部复用 `winBind`，没有第二套实现，也没有把那 20 个固定槽位动作（「激活窗口槽位 N」/「绑定到窗口槽位 N」）加回下拉里添噪声。
- **第 1 层默认表对齐 Capslox 3.0**：`Caps+N` 从「向下选中 10 行」改成**选中整行**（同 `cx-n`）、`Caps+Enter` 改成「行尾换行」、`Caps+Shift+V` 与 `Caps+LAlt+Shift+V` 改成纯文本粘贴、`Caps+Shift+,` 与 `Caps+Shift+/` 打开设置、`Caps+LAlt+方向/选中` 的步长从 3 步调到 5 步、`Caps+LAlt+W/R` 换成按词删除、`Caps+LAlt+Backspace` 清空、`Caps+LAlt+[` / `Caps+LAlt+/` 删到页首/页尾、`Caps+LAlt+P` / `Caps+LAlt+;` 到页首/页尾。迁移（`MigrateCapsloxDefaults`）**只改还停在上一个版本默认值上的键**、按版本号只跑一次、经典方案 `capslock_plus` 一个字不动 —— 你自己改过的绑定不会被“升级”掉。本软件独有的键（`Caps+Q`、`Caps+Tab`、`Caps+-`/`=`、`F1`~`F12`、反引号）继续保留。
- **唤出窗口的动画**：窗口被切到前台时播一段 **170 毫秒的缩放**（从 0.92 到原始尺寸、绕窗口中心、`ease-out cubic`），这就是 Capslox 绑窗后唤出的那个观感 —— Capslox 的引擎本体里其实没有窗口动画代码（`AnimateWindow` / `SetLayeredWindowAttributes` / `DwmGetWindowAttribute` 在 `bin/Capslox.exe` 里都是 0 命中），所以是按它的视觉风格照样实现的。`WindowSummonAnimator` 用 DWM 外框（`DWMWA_EXTENDED_FRAME_BOUNDS`）而不是 `GetWindowRect`，缩放时窗口矩形与外框的偏移保持不变；后台线程 10ms 一帧、同一个窗口同时只跑一份、`finally` 里**无条件**把窗口摆回原位；最小化恢复、最大化、全屏/伪全屏（覆盖工作区 98.5%）、太小的窗口（任一边 < 160）、不在前台、本程序自己的窗口全部跳过，失败静默（不抛异常、不卡住切窗口）。设置页新增「唤出窗口时播缩放动画」开关 + 60~400 毫秒滑杆，关掉只是不播动画，窗口照常切换。
- **自检 4100 → 4219 项**（三组新用例都接进了 `SelfTest.RunAll()`，实跑 `--selftest`：通过 4219 / 失败 0）：移植引擎 22 条（自比≈0、放大 3 倍/缩小 0.3 倍/平移距离 0、反向 0.2 被拒、±5px 抖动仍认、正弦 vs 直线不认、模板并列取小下标）、接入层 16 条（默认引擎与阈值、flow 切换、改轨迹后模板重建、方向串手势仍走老通道）、Capslox 层 78 条（缓动单调、帧矩形在 scale=1 时逐像素等于原矩形、本进程窗口被跳过且原因串对得上、槽位覆盖幂等、迁移幂等快照、经典方案不动键值、动画默认开 170ms）。帮助页 ⑪、英文语言包、README 第 5/8/12 节与功能表同步改写。
- 版本号 5.10.6 → **5.11.0**。
## v5.10.6 — 手势只按形状认、箭头不再当标志、老动作自动修回

- **相似性接管箭头（这一版的核心）**：以前"记了轨迹的手势"要先过方向串这一关 —— 串必须完全一样（或串只差一点点），串对不上就永远轮不到形状比较。现在所有笔画手势走**同一条**匹配通道（`GestureMath.MatchAny`）：记过轨迹的按形状比（包围盒归一化 + 弧长重采样 64 点，闭环手势还会循环对齐起点并试一次反向绕行），只有方向串的按**带角度成本的编辑距离**比（↗ 与 → 只算差 0.25，反向算 1.00）。于是"存的方向串是错的"不再致命：实测那条微信 W 手势存的是 `↑↓↑↓`、实际画出来是 W，照样命中。
- **先筛后退、两条一样像就不猜**：形状比较前过两道廉价闸门（方向段数相差超过 2、净转角相差超过 0.75π 直接跳过），阈值按"分数 ≤1 才算命中"归一化（形状 0.22、方向串 0.30）；最佳与次佳相差不到 0.20 且最佳本身不够确定（>0.55）时判"没认出来" —— 宁可不执行也不误触。
- **箭头不再是笔画的标志**：手势列表和右侧预览里有轨迹的一律写「按形状识别 · N 个点」，不再显示 `↗←↓→` 当招牌（箭头是"方向串"，那只是个缓存）。只有**没记轨迹**的老手势还显示箭头，因为它们是唯一按串认的。录制过程中飘在指针旁的实时箭头**保留** —— 那是"我正在画什么"的即时反馈，不是已保存手势的标志。
- **手势表清理（启动迁移 v9，只跑一次）**：删掉「音量-」「音量+」这两条「屏幕角落 + 滚轮」（贴边滚轮调音量更好用，那 4 条保留）；`runProgram` 且命令就是 `cmd.exe /c taskmgr` 的改成内置「任务管理器」；裸 exe 路径（含带空格的 `C:\Program Files\…`）改成「直达文件」并去掉外层引号；`openUrl` 改成「直达网址」；搜索类动作里误填的 URL 模板参数清空。
- **动作被编辑器吞掉（真·数据损坏，这次找到了）**：`runProgram` / `openUrl` 是隐藏的兼容动作，手势编辑器的下拉框不列它们，于是打开一条老手势、什么都不改直接保存，动作就变成列表第一项「禁用这个键」、参数一起清空 —— 表现是"这个手势以前能用，现在按下去没反应"。日志能对上：`手势命中：任务管理器` → `动作：swallowKey`。现在下拉框会把这类动作塞回列表并标「（旧功能，建议换掉）」；没选中任何项时保留原动作；隐藏动作的参数框不显示时保留原值。迁移里还会按名字把已经被吞掉的任务管理器/微信修回来（微信装在自定义目录、注册表和 ProgramFiles 都找不到时，看它是否正开着，从进程取路径）。
- **重定向数据目录不再被单实例挡掉**：带 `INPUTPLUS_DATA` 启动的副本以前走到「已有实例在运行，唤醒它并退出」，迁移一次都没跑（还会把用户的托盘窗口弹出来）。现在数据目录重定向就跳过单实例检查（只跳过检查，不装第二个全局钩子）。
- 自检 4083 → 4100 项：方向串距离 3 条（45° 只算差一点、反向完全不像、相同为 0）、W 手势按形状命中 3 条、v9 迁移 9 条（音量删除、贴边滚轮保留、任务管理器、带空格路径、直达网址、搜索参数清空、被吞动作修回）。

## v5.10.5 — 未识别只闪一下

- **没匹配到任何手势时，「未识别」不再占屏幕**：原来灰色轨迹和那行字会按"名称停留时间的一半"停 0.6~0.9 秒，画完一会儿才走。现在固定 120 毫秒 —— 手一画完就跟着轨迹一起消失，只够看清"闪了一下"。这个时长刻意**不跟**「名称停留时间」联动：那个配置是给已执行动作的回执用的，没认出来的东西不该占位（把名称停留时间调到 5 秒也不会把未识别拖长，自检里有一条盯着）。
- 自检 4083 项不变（3 条未识别停留断言改口径：只闪一下 ≤200ms、不是 0、不受名称停留时间影响）。
- 帮助页 ⑪ 与英文语言包同步改写。

## v5.10.4 — 手势按形状认、未识别看得见

- **同一个手势，画得差不多就认（第二轮按形状比）**：方向串只比"拐弯的次序"，手一抖、起点偏一点、绕圈方向反过来，串就不一样了。现在串对不上时再走一轮**形状比较**：两条轨迹都按包围盒归一化（不受位置和大小影响）、按弧长重采样成 64 个点、闭环手势还会循环对齐起点并试一次反向绕，逐点平均距离最小者胜。实测：同一个圈从圈上 40% 处起笔仍算相似（<0.15）、反向绕圈距离为 0、±12px 抖动 0.029；而 Q 和 Z 字手势 0.366、S 和 Q 0.359 —— 同形状与不同形状分得很开，兜底阈值取 0.22（记了详细形状的手势第二条路径取 0.24）。
- **两条候选一样像时不猜**：最佳与次佳相差不到 0.06、而且最佳本身也不够确定（>0.10）时判定"没认出来"，宁可不执行也不误触。
- **画成另一个形状不会被硬套**：兜底阶段只让"记了多个方向"的手势参与形状比较（只有一个方向的手势只靠方向串认，否则 S 会被套成一条斜线手势）；净转角闸门改成比绝对值 —— 顺时针录的圈，逆时针画回来也算同一个圈。
- **净转角先重采样再算**：手画的点间距很不均匀，密集处 1~2px 的抖动会被逐点夹角放大成 ±π 乱转（实测给一条 Z 字手势加 ±6px 抖动，净转角从 -0.8 飙到 -21，把所有候选都筛掉）。现在算之前先按弧长重采样成 64 点。
- **「未识别」方框里真的有字、而且看得见**：以前只在名称位置留一个灰色空框 —— 浅色主题下方框是白底、文字却是硬写的浅灰 `#D1D5DB`，等于看不见。现在文字是「未识别」，颜色改由主题提供（浅色 `#6B7280`、深色 `#B4BAC4`），方框边框也按主题取色；自检按 WCAG 对比度断言"未识别字对底色 ≥ 4.5""未识别是灰的、和正常名称不是一个颜色"。
- 自检 4047 → 4083 项：形状距离 12 条（自比 0、抖动、起笔偏移、反向、Q vs Z、S 不命中、两条一样像不下结论、差距拉开取最佳）、净转角抗抖动、未识别配色对比度。

## v5.10.3 — 鼠标键不再顶掉刚录好的组合键（真正源头在捕获模式的上报）

- **根因（这次拿到了日志实证）**：录键期间钩子宿主进入捕获模式，引擎的 `KeySeen` 对**所有** vk 都上报 —— 包括鼠标左/右/中/侧键（0x01~0x06）。主程序把这些 KEY 消息原样转进录键窗口，于是用户点「确定绑定」的那一下左键，在确认之前约 100 毫秒作为 `vk=0x01` 到达窗口，覆盖掉刚录好的 `ctrl+alt+z`。日志三段连起来看毫无歧义：`[捕获] 已录入 ctrl+alt+z（来源=键盘 vk=0x5A）` → `[捕获] 已录入 mouseLeft（来源=键盘 vk=0x01）` → `[捕获] 确定绑定：[mouseLeft]`。上一版删掉的那个 WH_MOUSE_LL 钩子不是这条的来源，删了也不会好。
- **修复**：录键窗口在入口处按 `IsMouseVk(0x01~0x06)` 一律丢弃鼠标键事件并记一行 `[捕获] 忽略鼠标键事件 vk=0x…`。要绑鼠标键仍然点窗口里那排按钮（`PickMouseKey`）。键盘永远发不出这几个 vk，所以这条过滤不会误伤任何真实按键。
- **回归断言（端到端，走真实管道）**：自检里用 `KeyCaptureSink.Push` 依次送 Ctrl、Alt、Z，断言录到 `ctrl+alt+z`；再送 `0x01`（＝点确定那一下左键）和 `0x02`（右键），断言结果仍然是 `ctrl+alt+z`。另有 `IsMouseVk` 的正反两组断言（0x01/02/04/05/06 为真，0x08/09/0D/41/A2 为假）。

## v5.10.2 — 鼠标键改点选（彻底断掉「确定绑定变 mouseLeft」）、命中后名称立刻消失

- **「录完按键点确定绑定，结果变成鼠标左键」从机制上删除**：录键窗口里的鼠标钩子整段删掉 —— 不装 WH_MOUSE_LL、不猜「这一下点击是不是点在自己窗口上」。鼠标键改成窗口里五个按钮（左键 / 右键 / 中键 / 侧键 1 / 侧键 2），点一下等于按了一下那颗键，直接写进捕获结果。钩子不再参与，**点「确定绑定」那一下左键在结构上不可能被录成任何键**。前几轮加的都是判据（几何判定 → 按下排队抬起确认 → 句柄取不到就当窗内），判据总有失手的时候，而失手的后果恰好是最不可接受的那一种。
- **鼠标键的记录全程可对账**：「[捕获] 已选鼠标键 …」「[捕获] 已录入 {组合}（来源=键盘 …）」「[捕获] 确定绑定：[…]」「捕获窗关闭：结果 […] / 没有录到任何键」全部常开（不再取决于 CLP_CAPTURE_LOG）。下次再报「绑上去的不是我录的」，日志能直接看出是没录到、还是录到后被改。
- **手势命中后名称方框当场消失（两种模式都一样）**：勾了「识别手势立即执行」的手势，方向串一对上就执行，执行那一刻名称和轨迹立刻收掉；没勾的，画的过程中方框一直跟着预览，等鼠标键松开、结算执行时立刻收掉。以前命中后还会按「名称停留时间」（默认不低于 1.2 秒）挂在那儿，命令都跑完了方框还在，看着像没生效。「未识别」不受影响，仍然停留 600~900ms（那是提示，不是命令回执）。
- 自检 4041 → 4043 项：录键窗新增结构性断言（五个鼠标键都能被 KeyName 双向解析、顺序固定、**窗口里不许再出现任何鼠标钩子字段** —— 谁把钩子加回来这条先红）、命中停留 3 条（≤500ms、>0、必须短于未识别）。
- 帮助页 ⑪ 补两段：命中后的名称停留规则、「录制按键」里鼠标键要点按钮而不是按鼠标。
## v5.10.1 — 录键被左键顶掉（真修）、笔画卡住、托盘手势开关、粘贴并 Enter

- **录键被鼠标左键顶掉（第二次修，这次是机制上的）**：录键窗不再「按下就定格」，改成「按下排队、抬起确认」。抬起时要同时满足三条才认：① 有配对的按下；② 按下之后本窗口没收到过任何 WPF 鼠标按下（点「确定绑定」「取消」都算）；③ 活动窗口上的左键一律不认。另外窗口句柄还没建好时不再当成「点在窗外」（这是老代码最要命的默认值），几何判定从一条加到三条：窗口矩形、GetCursorPos 实时坐标、WindowFromPoint 反查根窗口，任一条命中就算窗内。`[捕获]` 决策日志改成常开，下次再出问题能直接从日志看到每一步的判定结果。
- **重新录制笔画会卡住**：录制窗补上 WM_LBUTTONUP / WM_RBUTTONUP / WM_MBUTTONUP 的兜底收尾（WPF 那一路丢了也能结束），并加了一个 250ms 的看门狗 —— 物理按键已经松开却还停在「正在画」就立刻收尾并记一行日志；鼠标一移动时也会顺手对一次按键状态。切屏、远程桌面、别的窗口抢走鼠标捕获都不会再把录制卡死。
- **托盘右键菜单可以直接开关鼠标手势**：新增「鼠标手势：已开启 / 已关闭」，点一下即写回配置（手势服务每个事件都读当前配置，立刻生效，不用重启）；勾选状态和设置页总开关双向同步 —— 设置页正开着时从托盘切换，页面上的开关会跟着变。
- **补回「粘贴并 Enter」**：这是右键 + 左键的组合手势（按住右键画 ↓，画完先别松手、再点一下左键），动作是按键序列 `ctrl+v enter`。启动时按版本迁移补一次，补完版本提到 8，用户再删掉就不会每次启动又被塞回来。
- **「未识别」看得清了**：以前变灰后 120ms 就消失，用户分不清「没认出来」还是「压根没触发」。现在和灰色轨迹一起停留 600~900ms（不超过命中名称的停留时间），到点一起清掉 —— 名称、轨迹、未识别三者永远同一时刻消失。
- 自检从 4028 项加到 4040 项：录键确认规则 6 条、未识别停留 2 条、「粘贴并 Enter」迁移 4 条等。

## v5.10.0 — 内置完整帮助页、手势识别与录键修正

- 帮助页扩成完整的软件说明书：使用指南从 12 节加到 20 节（⑤b、⑧b 两节不占编号，编号到 ⑱），新增「⑫ 键盘设备与设备专属方案」「⑬ 触发键的短按、长按与双击」「⑭ 设置页逐项说明」「⑮ 备份、恢复与回滚」「⑯ 管理员权限、密码与隐私」「⑰ 命令行开关与多套配置」，常见问题挪到最后；⑰ 末尾直接附带 `--help` 的完整清单（引用 `CliFlags.Usage` 原文，以后加开关帮助页自动跟着变）。
- 帮助页新增「全部功能一览」：动作表按分类整份摊开、每组标条数（当前配置下近千条，每多一个搜索引擎 / 直达链接就多一条），每条带参数提示与说明。默认折叠，展开时才生成，进页面不会因上千个控件卡顿。
- 手势「发送按键序列」录完点「确定绑定」不再变成鼠标左键：录键窗口的鼠标钩子先判断点击是否落在自己窗口内，窗内的点击不参与录键（窗外照样能录中键 / 侧键）。
- 大写 S 不会再被认成画过的 QQ 手势：方向串只有一条命中、且那条手势记了详细形状（≥40 点）时，还要过形状距离这一关；形状兜底再加「净转角」闸门（S 净转≈0，绕圈≈2π），并且把兜底判定收紧回正常容差。
- 手势执行后功能名跟着轨迹一起消失：名称不再单独多挂 1.2 秒，按「名称停留时间」配置与轨迹同时清除。
- 设置页去掉「短按 CapsLock」下拉（短按 / 长按 / 双击统一在「触发键与层」里配），底层配置项保留，老配置行为不变。
- 同步加固（对应「别名列表变空」「某键路径变回旧值」）：诊断态或自定义数据目录（`INPUTPLUS_DATA`、`--selftest`）不再参与启动同步、自动备份、退出同步与手动上传；云端要覆盖本机前先跑「远端不许比本机少」的判据，判不过就用本机覆盖云端，并先留一份 `settings-before-restore` 快照。
- 自检从 4005 项加到 4028 项：录键窗鼠标防护 9 条、手势形状与净转角 5 条、名称停留时间 3 条、帮助页动作行 6 条。
- 回归截图新增 `help-action-catalog.png`、`help-guide-devices.png`、`help-guide-cli.png`。

## v5.9.9 — 手势笔画合并、亮度误报、统计明细与帮助补全

- 鼠标手势的「笔画」不再虚增：斜线与它的分量（↗ 与 ↑、↘ 与 ↓ …）算同一笔，显示、保存、匹配三处都走同一套合并逻辑。一条斜着画的「最大化」以前会显示成 ↗↑↗↑↗↑↗ 七个箭头，现在就是一个 ↗；老配置在启动时自动合并一次，日志里留一行「[手势] 方向串合并」。
- 亮度误报「没找到能调亮度的显示器」：一次 DDC/CI 探测失败以前会把「不支持」永久钉住，之后每次按键都直接返回失败（但推进线程还在跑，亮度照样动）。现在失败只算「这次没读到」，下次按键立刻重新枚举显示器重试一次（1 秒内不重复），读失败时还会先重新枚举再读；提示文案也区分「这台机器本来就没有」和「偶发丢包，已自动重试」。
- 「截图」手势改绑内置「截图」动作（调起系统截图工具）：原来发的是 Win+S，那是打开 Windows 搜索，画了手势截不到图。启动时自动把这类旧配置迁移过来。
- 手势动作指向不存在的搜索引擎（例如 search:bi）时自动退回第一个可用的引擎，并把误填进参数的网址模板清空；执行时也会再兜底一次，不再弹「动作未执行」。
- 「直达文件」可以直接填文件夹路径：填目录时改走打开文件夹（以前只认文件，填文件夹必报「文件不存在」）。
- 设置页删掉「双击 CapsLock 打开 Qbar」开关（这个功能在「触发键与层」里本来就有，两处开关容易打架）；底层配置项保留，老配置的行为不变。
- 使用统计能看明细了：新增「查看明细」，就地展开动作排行（最多 10 条）与最近 7 天逐日次数。
- 帮助新增「⑪ 鼠标手势」整章：录制与起始键、笔画方向串、最小识别距离、起始超时、起手距离、换向系数（幻象系数）、匹配容差、轨迹与颜色、手势作用目标、边缘手势、按程序禁用、排查步骤，逐项写清含义与"调大调小各有什么用"。
- 关于页补上手势功能说明，并指路到帮助对应章节。
- 自检新增：斜线与分量的合并、端到端"斜着推只算一笔"、内置手势的动作 id 必须能在动作表里查到、「截图」动作不再依赖发送 Win+S。
- 使用指南加上限高与内部滚动：章节已经有 12 节，展开后总高度超过一屏，原来的布局会把下半截直接裁掉（点开却读不到后面的章节）。
- 回归截图新增两张：`settings-usage.png`（使用统计明细展开后的排版）、`help-gesture-guide.png`（使用指南里「⑪ 鼠标手势」整章）。

## v5.9.8 — 直接搜索取词加固、设置页精简与分隔线修正

- 「直接搜索」取选中文字不再时灵时不灵：剪贴板快照失败时继续走复制通道（原来是直接放弃取词），快照本身最多重试 3 次，避开剪贴板管理器 / RDP / Excel 短暂占用剪贴板的窗口。
- 取词前先等物理修饰键松开（最多 220ms），不再把「Ctrl/Shift 还按着」的状态带进合成的 Ctrl+C。
- UIA 的取词顺序改成 TextPattern 优先、SelectionPattern 兜底：以前在资源管理器文件列表、IDE 项目树、微信会话列表这类控件上会把「条目名字」当成选中文字，搜出来是别的东西。
- 只认本次按键之前最近 1.5 秒内的选区捕获，不再把 6 秒前复制的内容当成本次选中（这是「搜到上一次复制的东西」的来源）。
- 取词失败的提示会带上前台程序名，并按「前台是管理员程序 / 本程序是管理员模式 / 普通情况」分别说明原因；手动复制兜底等待从 5 秒放宽到 8 秒。
- 取到文字后提示「正在搜索「前 18 个字」…」，能直接看出搜的是不是想要的那段。
- 新增诊断开关 `--selection-test <结果文件>`：在命令行里直接跑一次取词并写回结果，排查"某程序里搜不到"时不必猜是哪条通道失败。
- 设置页去掉四个用不上的功能：「基础改键」「双击动作（普通键）」「场景模板」「规则分享」「规则体检」，连同它们的代码（`ScenarioPacks`、`RuleShare`、`RuleConflicts`、渲染与自检用例）一并删除；已有配置里的数据仍然按原逻辑生效，不会因为删界面而改变按键行为。
- 修掉设置页两处「两条横线叠在一起」：可折叠小节的分隔线挪进小节内部，小节折叠时线跟着消失。

## v5.9.7 — 手势作用目标、搜索弹层与深色弹窗修正

- 鼠标手势新增「手势作用目标」：可选「指针下方的应用」或「活动的应用窗口」。选前者时动作发给指针底下的那个程序并在执行前把它切到前面（默认，行为同以前），选后者时只发给当前活动窗口、不切窗口。
- 手势的三条触发路径（笔画、四角/贴边、滚轮、触发键）统一按「手势作用目标」解析目标程序；指针底下是桌面或任务栏时仍退回活动窗口，不会因为作用目标里禁用了 explorer 而在桌面画不出手势。
- 按键映射「编辑绑定」的搜索框：结果弹层以前会飘到窗口左上角或被右对齐到别的列，现在固定贴搜索框左边缘，下方空间不够就翻到上方；其他页面的搜索框共用同一套放置规则。
- 修复所有输入框的文字比设计值右移约 10px：WPF 会把 TextBox 的 Padding 再设到内容宿主上，模板里又叠了一次内边距，导致搜索框光标停在放大镜图标右后方、「搜索」两个字的右边；现在光标紧跟放大镜图标。
- 搜索弹层里的结果行改为按内容宽度左对齐（按钮模板以前硬写居中，忽略 HorizontalContentAlignment）。
- 深色主题下「设备清单」等弹层不再是黑底黑字：弹层内容不继承主窗口前景色，统一改用新加的 `Card.Popup` 样式；代码里动态生成的设备按钮一并补上前景色。
- 「给这台设备备注」输入框与其他输入框统一为同一套圆角、深底样式（这是全仓库唯一漏写 `TextBox.Base` 的输入框）。
- 手势名称方框内的文字改为真正居中（名称块默认拉伸填充，最小高度 56 时文字会贴顶）。

## v5.9.6 — 别名备注恢复与配置写入保护

- 恢复 8 条别名的备注、适用程序、启用状态、使用次数与排序；之前只补了条目，元数据被 `SnippetRecovery` 清空。
- `SnippetRecovery` 扫描与恢复时完整携带备注等字段，以后从历史副本找回别名不会再丢备注。
- 拒绝保存“结构为空”的配置（已有 `settings.json` 时）：没有按键、层、触发键、宏、搜索/程序/网址项的默认对象不再覆盖真实配置。
- `.bak` 轮换前先校验当前主文件结构完整；空壳/截断文件不能把唯一的好备份覆盖掉。
- 每次成功保存额外留下 `settings.json.good`，主文件与 `.bak` 都损坏时仍可恢复。
- 云端自动备份/上传前检查结构完整性，避免把空壳配置推到 WebDAV 覆盖好备份。
- `--selftest` 自动使用一次性临时数据目录，不再读写 exe 旁边的真实配置；这是多次“自检后数据变空”的直接来源。
- 备份目录跟随数据目录：`--selftest` 与 `INPUTPLUS_DATA` 不再往用户真实的 `InputPlus Back` 写测试备份，也不会再按份数把历史存档删掉。
- 设置类自检加硬闸门：数据目录没隔离就直接判失败，绝不在真实目录写测试空壳、覆盖 `.bak`。
- `.bak` 轮换改成“先写 `.tmp` 再原子改名”，进程被强杀时不会把唯一的好备份写成半截。
- 发版脚本 `dist\deploy.ps1`：优雅退出 + 数据快照 + 临时目录自检 + 指纹复核 + 失败回滚；`dist\check-data-loss.ps1` 做数据安全回归（旧版必 FAIL）。

## v5.9.5 — 深色名称可读性、基础层默认与别名恢复

- 修复深色主题下手势名称“深底黑字”：重置样式时重新挂主题资源引用，不再把 DynamicResource 表达式清掉。
- 手势名称字号从 22 缩到 17，方框内边距同步收紧。
- 基础层每次加载都会补齐缺失或仍为 `doNothing` 的默认绑定：`Caps+Q` → Qbar，`Caps+R` → Delete；已有自定义动作不覆盖。
- 恢复丢失的鼠标替换别名（侧键 1 → Enter、滚轮左 → Backspace、滚轮右 → Space）；基础层与其余手势数据保留。

## v5.9.4 — 手势列表按键筛选、名称透明度与旧轨迹重算

- 手势名称方框和文字的透明度跟随「轨迹透明度」滑杆，不再固定不透明。
- 名称方框背景、文字和描边改用主题资源：深色主题深底浅字，浅色主题白底深字，切换主题即时生效。
- 「全局手势」列表新增按鼠标按键筛选：全部按键 / 右键 / 中键 / 侧键 1 / 侧键 2 / 左键。
- 启动时按八方向识别器重算旧笔画的方向串：原本实际是斜线、却因为旧逻辑只记成 `↓←`/`↓→` 的手势，会更新为 `↙`/`↘` 等斜箭头；真正的直角手势保持 `↓→` 不变，没有轨迹的旧数据不动。

## v5.9.3 — Qbar 缩写搜索、亮度条避让音量条

- Qbar 支持拼音/单词首字母缩写：`WX` 找到「微信」，`CP` 找到「控制面板」；应用、固定项、Windows 设置、书签、窗口、动作和自定义条目都参与。
- 拼音缩写只对两个字母以上的查询生效，避免单字母把一半结果都带出来。
- 调音量/静音后 2.2 秒内，软件亮度条自动上移 64 DIP；调亮度期间再动音量，亮度条也会重新让位，音量条消失后落回原位。
- 修正亮度条/音量条重叠时互相盖住的问题。
- 音量/静音键改按多媒体扩展键发送，避免网页把它当成普通字符键（例如抖音里误触收藏快捷键 C）；未识别灰色轨迹缩短到 120ms。

## v5.9.2 — 长方向串优先，修复「关闭」被识别成「粘贴」

- 方向串完全一致且只有一条候选时直接采用，不再因为形状阈值把 `↓→` 判丢。
- 形状兜底时排除更短的方向串，避免画 `↓→` 时被 `↓` 抢走；直角、斜线和普通笔画手势的既有行为保持不变。

## v5.9.1 — 八方向手势，斜线与直角分开

- 方向识别从四方向扩到八方向：`↖ ↗ ↙ ↘` 四个斜线单独成一类。
- 斜线和直角手势不再互相抢：例如「向下再向左」仍读成 `↓←`，一条左下斜线读成 `↙`，不会再提示和「退出」重复。
- 斜线在录制窗口、手势列表和方向箭头里都能正常显示。
- 旧版把整条斜线记成单个 `↓`/`←` 的手势会在启动时按轨迹自动迁移成斜线方向；直角手势和普通横竖手势不动。

## v5.9.0 — 快速设置、停用样式、录制修复、锁屏修复

- 右上角默认热角改为打开 Windows 快速设置（Win+A），旧默认会自动迁移。
- 停用的手势在列表里降低透明度并显示「已停用」标签，一眼可辨。
- 修复录制新手势/重新录制后笔画预览为空：录到的轨迹先显示在编辑器里；重复手势只阻止保存，不再把整笔丢弃。
- 「锁定屏幕」改用 Windows 的 `LockWorkStation`，不再依赖会被系统忽略的注入 Win+L。
- 「录制按键」改为胶囊按钮；「按住鼠标键画一笔（重新录制）」改为带描边的常规按钮，和整体 UI 一致。

## v5.8.9 — 手势相似度提示、搜索框暗色、开始菜单

- 手势名称提示去掉字体光晕，方框进一步放大（字号 22），只保留白色描边。
- 保存手势时检测形状相近的笔画（按重采样距离），提示“和某条手势很像，识别时可能互相抢”，但仍允许保存。
- 方向串对不上时按形状兜底匹配，画 Q 这类圆+尾巴的手势不再因为方向串差一个方向就识别不到。
- 动作搜索框与结果列表改用界面主题色，夜间模式下文字清晰可见。
- 「自定义按键」支持直接录制按键，不再只能手输 JSON。
- 「键盘按键」分类补上 Win 键、右 Win 键；系统功能补上「开始菜单」。
- 每个手势（含边缘手势）在编辑器里都有「启用手势」开关，关闭后不参与触发。
- 左下角默认热角改为打开开始菜单；任务栏/托盘上的右键不再被手势钩子接管，托盘应用的右键菜单恢复正常。

## v5.8.8 — 边缘限制清理、手势总开关热键、实时名称预览

- 「边缘限制」从笔画手势里移除，只保留贴边滚轮的屏幕边缘设置；旧的边缘限制笔画迁移时自动清掉。
- 「未识别」灰色提示再缩短到约 0.26 秒，看一眼就消失。
- 新增鼠标手势总开关热键（默认空，可在手势页录制）：按下后直接启用/关闭整套鼠标手势，关闭时不会留下半截手势。
- 修复「直接搜索」：不需要参数的动作不再把旧 Arg 传给搜索，选中文字后能正常搜索选区。
- 手势名称提示从胶囊改为四角圆角方框；画到能识别时立即显示名称并随笔画变化，不再等松手。
- 「换向系数」输入框加宽，数值不再被截断；轨迹外发光收窄。
- 去掉主窗口周围由 Windows 11 DWM 绘制的强调色边框/外发光。

## v5.8.7 — 起始超时红点、最小识别距离、边缘划动手势

- 新增「起始超时」（默认 500ms，可调）：按住起始键后停住不画，超过该时间会在鼠标尖端显示红色实心圆点并结束本次手势。
- 新增「最小识别距离」（默认 30 像素，可调）：必须画够这个距离才参与识别，替代原来含义不清的「笔画最短」。
- 「未识别」提示缩短到约 0.5 秒，快速消失，不再长时间挡住屏幕。
- 边缘手势支持按位置 + 起始键自定义：在「边缘手势」栏录制或新建笔画手势，并选择「上/右/下/左边缘」，同一位置可用右键、中键、侧键分别绑定不同功能；不设置边缘限制的普通手势不受影响。
- 设置页显示「边缘限制」，边缘手势在列表中用红边方框图标区分位置。

## v5.8.6 — 白色荧光描边、未识别提示

- 手势轨迹增加白色荧光描边（彩色线芯外发光）；手势名称胶囊和文字也增加白色荧光。
- 画出的手势没有匹配规则时，轨迹保留并变灰，屏幕下方显示灰色「未识别」，约 1.4 秒后消失，而不是直接无反馈。

## v5.8.5 — 轨迹透明度、手势名框和乱画限制

- 设置页新增「轨迹透明度」滑杆（20%–100%），画手势时的轨迹和录制轨迹都按这个透明度显示。
- 手势名提示框改为 80% 不透明的深色胶囊，尺寸放大、字重加粗，固定在屏幕下方中间。
- 限制乱画：10 秒内连续起笔 20 次会暂停手势 3 秒并提示；单笔方向变化达到 20 段也会取消并提示「手势划动太多，已达到限制」。

## v5.8.4 — 动作搜索框改成明确的搜索样式

- 动作搜索框改成带放大镜图标、圆角底色、提示文字和清除按钮的搜索框，
  一眼能看出是搜索，而不是普通参数输入框。
- 输入内容后提示文字消失、右侧出现清除按钮；清空或选中结果后恢复。

## v5.8.3 — 手势去重、窗口绑定按钮、动作搜索位置

### 修：同一条手势只能绑一个动作

- 启动时清掉历史配置里重复的手势（同一作用目标、同一触发方式、同一按键/组合键、同一笔画），保留最早一条。
- 新建或录制时命中已有手势，立即提示「已经绑定了「…」」，并取消本次录制，不会覆盖当前编辑器。
- 保存时再查一次，避免从编辑框改出重复项。

### 改：动作区

- 搜索框移到「动作」标题和「分类/功能」之间；输入后直接点结果就能选中功能。
- 分类选「窗口绑定」时隐藏功能下拉，直接显示「选择程序…」和「点选窗口」两个按钮，选中的 exe 写入动作参数。
- 参数是按键（发送按键序列）时不再显示文本框，改成「录制按键」按钮，点一下直接录组合键。
- 一次只显示一个参数控件，不再出现搜索框 + 参数框两个输入框。

### 改：起始键与边缘手势

- 起始键选「不按键」后不会再被自动改回右键；笔画/角落手势保存时会提示必须选一个起始键。
- 边缘手势补上左边缘、右边缘各两条滚轮占位，动作留空，用户可以在边缘手势栏里自己设置。

## v5.8.2 — 组合手势录制、手势名胶囊

### 新：组合手势

- 画完一笔、先别松手，再按另一颗鼠标键，就能录成组合手势。
  例如右键下滑是「粘贴」，右键下滑未松手再按左键是「粘贴并 Enter」。
- 执行时先匹配笔画，再按第二颗键区分动作；起始键和第二键的抬起都会吞掉，
  不会在系统里留下“只有按下没有抬起”的状态。
- 录制窗口会显示「鼠标右键 + 鼠标左键」，结果自动填进编辑器的组合键下拉框。

### 改：手势名胶囊

- 手势执行后不再跟随鼠标显示，而是在指针所在屏幕的下方中间显示胶囊；
  多屏时按指针所在屏计算，不会掉到两屏接缝。
- 每次显示都重新置顶，避免动作刚打开的资源管理器等窗口把名称压住。
- 名称至少显示 1.2 秒；轨迹、方向串、候选提示在识别成功时一起清空。

## v5.8.1 — 覆盖层不再刷方向串、边缘栏按位置显示

### 修：覆盖层只显示手势名

- 画手势过程中不再调用 `SetPattern` 刷 `↑ →`；识别成功时清空轨迹，
  只显示实际命中的手势名称。
- 覆盖层的方向串只在设置页的笔画预览里保留，不再出现在屏幕提示上。

### 改：边缘手势列表

- 标题只显示生效位置（左上角/右上角/上边缘等），动作放到副标题，
  不再出现「右上角 · 显示桌面」这种混合标题。
- 图标改成屏幕范围示意：灰框代表屏幕，红点表示生效的角，
  红线表示生效的边；四角四边一眼可分。

### 改：分程序禁用按钮

- 「作用目标」每行的「禁用/恢复」按钮加上边框、底色和最小宽度，
  不再像一段普通文字。

## v5.8.0 — 删除单击触发、分程序禁用、边缘手势图标、动作搜索

### 改：触发后只显示手势名

- 识别成功即清空屏幕上的轨迹，只保留手势名称；不再显示 `↑ →` 方向串。
- 设了「执行时不显示手势名称」的手势仍然完全不弹覆盖层。

### 新：按程序禁用所有手势

- 「作用目标」每个程序右侧新增「禁用/恢复」按钮；禁用后这个程序里
  笔画、四角悬停、贴边滚轮全部不触发，右键原样交给系统。
- 禁用列表保存在 `GestureOptions.DisabledTargets`，按 exe 全路径或文件名匹配。

### 改：边缘手势栏

- 边缘栏只列四角悬停和贴边滚轮，标题只放名称，副标题写「屏幕位置 · 功能」。
- 列表图标按位置区分：左上 ◤、右上 ◥、左下 ◣、右下 ◢；上边 ▀、右边 ▐、
  下边 ▄、左边 ▌。

### 改：动作选择加搜索

- 「分类 + 功能」下方新增搜索框，可按功能名、分类或动作 id 搜索；
  点结果直接选中功能，不用先翻分类。

### 删：单纯点击不再触发

- 删除「单击也触发」开关、`click` 手势类型、`ClickGestures` 配置和相关代码。
- 启动时自动清理旧的 `click` 手势，以及 WGestures 导入残留的「WG 设置」
  （`FromWGestures + openSettings`）；「从 WGestures 导入」按钮一并移除。

### 修：热角在设置页也能触发

- 去掉「前台是Input Plus自己就跳过」的判断；拖拽时按键按下仍会暂时解除触发。

### 其它

- 版本号 5.8.0；net10.0-windows 自检 3982 项全过。

## v5.7.1 — 手势提示不再串台、覆盖层同时显示名称和方向、热角在设置页也能触发

### 修：手势提示文字和实际手势对不上

- 5.7.0 会在画的过程中列出「再拐一下能接哪些手势」。比如画 `↑` 时提示
  `↑ ← 上一标签`，看起来就像当前手势叫「上一标签」，其实它是下一步的候选。
- 去掉这组下一步候选，覆盖层只显示当前已经画出的方向串和最终命中的手势名，
  不再出现和当前手势无关的名字。

### 修：触发后只显示名称、不显示方向串

- 识别完成后同时保留「手势名 + 方向串」：名称在上、`↑ →` 这样的方向串在下，
  两者按实际高度排版，不会再互相盖住。

### 修：鼠标停在左上角不触发边缘手势

- 以前前台是Input Plus自己（比如正开着设置页）时，热角逻辑会直接跳过；现在
  不再按前台进程过滤，设置页开着也能直接试四角悬停。
- 拖拽时按键按下仍会暂时解除触发，离开角落重置区后恢复，避免拖窗口误触。

### 其它

- 版本号 5.7.1；安装目录自检 3984 项全过；net10.0-windows 单文件发布。

## v5.7.0 — 右键手势恢复、边缘手势独立栏、动作两级选择

### 修：右键手势重新可用

- 5.6.0 的手势看门狗用 `GetAsyncKeyState` 判断起点键是否还按着；但起点键的
  `MouseDown` 已经被手势钩子吞掉，系统里根本没有这次按下，查询结果恒为 0，
  于是第一帧就把刚开的手势当成“抬起丢失”取消，表现为按住右键画线毫无反应。
- 看门狗改为只保留 8 秒超时；抬起丢失仍由下一次同键按下复位、暂停/禁用
  `ResetActive` 处理。合成右键 `↑` 已复测到 `手势命中：前进`。

### 新：左侧新增「边缘手势」栏

- 「作用目标」上方新增独立的「边缘手势」入口，只列四角悬停和贴边滚轮手势；
  「作用目标」里的全局/应用列表不再混入边缘手势，计数也相应拆分。
- 在边缘栏里新建手势，默认是「悬停到左上角 + 切换到下一个软件」。

### 改：动作选择改成先选分类、再选功能

- 手势详情里的动作下拉拆成「分类 + 功能」两级，和按键映射的编辑方式一致；
  分类切换后自动选中该分类的第一个动作，下拉长度不再一眼望不到底。

### 新：窗口功能增加「切换到上一个应用」

- 动作目录新增 `switchPrevApp`，发送 `Alt+Shift+Tab`，与已有的
  「切换到下一个软件」成对使用。

### 其它

- 版本号 5.7.0；自检 3983 项全过；net10.0-windows 单文件发布。

## v5.6.0 — 每条手势单独开关、分按键轨迹颜色、列表直接显示笔画

### 新：每条手势两个独立开关（默认都关）

- 「识别手势立即执行」：方向串刚能唯一确定这条手势就执行，不用等松手；
  只在「画一笔」手势上可用。如果还配了更长的同前缀手势（比如已有 `↑`，
  又配了 `↑→`），会等方向串不再是谁的前缀才执行，避免长手势被截断。
- 「执行时不显示手势名称」：触发后不在鼠标旁闪现名字；轨迹和动作不受影响。
- 立即执行后物理鼠标键还按着，那一下抬起由手势钩子吞掉，不会给前台窗口
  发一个没有配对的 `MouseUp`。

### 新：轨迹颜色可按触发键分开

- 手势页选项条新增颜色行：统一色 + 右键 / 中键 / 侧键 1 / 侧键 2 / 左键。
- 分键颜色只覆盖对应按键，没配的键自动回落到统一色；「分键颜色复位」
  清掉全部覆盖，回到统一色。
- 侧键 1/2 就是 X1/X2；颜色只影响屏幕上画出来的轨迹，不影响动作。

### 改：松手后不再等 70ms

- 以前切到目标窗口后固定等 70ms 再发动作；现在切完窗口把动作排到输入
  优先级的下一拍，松手即生效。立即执行开关打开时不需要松手。

### 改：手势列表左侧直接显示笔画

- 「全局手势」每一行的图标改成该手势的迷你轨迹；没有笔画的单击/角落/
  滚轮手势仍用原来的图标。

### 其它

- 版本号 5.6.0；自检 3983 项全过；net10.0-windows 单文件发布。

## v5.5.0 — 屏幕四角悬停、贴边滚轮，右键不再被手势状态卡住

### 新：屏幕四角悬停触发（参考 WGestures HotCorner）

- 指针停在屏幕四角就执行动作，不用按键；默认左上是「切换到下一个软件」、
  右上是「显示桌面」、左下/右下是「上一个/下一个虚拟桌面」。
- 手势详情新增「悬停到角落」触发方式，四个角都能单独配动作；拖动窗口贴角时
  不会误触，离开角落一段距离后才允许再次触发。
- 内置边角手势只播种一次，用户删掉后不会在下次启动时又被塞回来。

### 新：贴边滚轮

- 指针贴到屏幕最上沿滚轮调音量，贴到最下沿滚轮调亮度；左右边缘也留了位置。
- 手势详情新增「贴边滚轮」触发方式，可选四条边和滚轮方向，动作照常自定义。

### 修：右键偶尔失灵

- 根因一：只要配了「右键 + 滚轮」手势，每次右键按下都被吞掉，再靠注入补发；
  提权窗口/安全软件会丢掉注入点击。现在右键按下不再为纯滚轮手势开轨迹，
  滚轮手势在 `OnWheel` 里靠物理键状态识别。
- 另外，一条用不到的「单击」或「角落」手势以前也会让每次右键都走
  「吞掉 → 注入补发」；现在只有开了「单击也触发」、或指针真在角落时才拦。
  管理员窗口里补发点击会被 UIPI 丢掉，这正是右键菜单偶尔不弹的另一条路径。
- 根因二：抬起事件丢失（UAC 安全桌面、锁屏、录制窗口）会留下 `_active`，
  下一次右键抬起被当成上一笔收尾吞掉。现在进入录制/关闭手势会清状态，
  8 秒看门狗会收掉僵尸手势，同一颗键在未收笔时再次按下会先复位。
- 补发点击仍走线程池，不在钩子回调里 `SendInput`，避免自锁卡顿。

### 修：画完手势显示名称而不是箭头

- 识别完成后覆盖层收起方向串和候选提示，只留手势名字；之前 `PatternBox`
  层级更高，会把名字盖住。

### 改：作用目标两个按钮等宽

- 「选择程序…」和「点选窗口」改成同一套等宽网格，文字长短不再影响按钮宽度。

### 其它

- 版本号 5.5.0；自检 3978 项全过；net10.0-windows 单文件发布。

## v5.4.1 — 右键不再卡一秒，作用目标直接用"选择程序 / 点选窗口"

### 修：右键失灵 + 按一下就卡

- 原因：没画出形状时要把被吞掉的这次单击补发回去，而补发是在**钩子回调里**做的 ——
  `SendInput` 会把事件同步送回同一个钩子线程，回调里再发就自锁，要等系统超时（实测 1014 ms）才返回。
  表现就是"右键打不开菜单"，而且每按一次整台电脑卡一下（侧键走同一条补发路径，所以侧键也卡）。
- 现在补发丢到线程池里发，钩子回调立刻返回：实测补发 11 ms 完成，右键菜单照常弹出，侧键、中键也不再卡。
- 补发之后 600 毫秒内同一个键再来（包括被鼠标增强工具复制出来的无标记副本）直接放行，
  不会再被当成新手势的开头 —— 否则会和副本互相触发，形成"按一下、卡一下、菜单还是不弹"的死循环。

### 改：作用目标添加应用

- 「+ 添加应用」换成和「按键映射 → 按应用自动启用层」同一套 `AppPickButtons`：
  **选择程序…**（从资源管理器挑 exe）+ **点选窗口**（十字准星点一个窗口，取它的 exe）。
- 左栏宽度从 220 调到 248，两个按钮完整显示，不再被裁掉。

### 改：手势详情去掉"范围"

- 每条手势里的「范围：所有程序 / 只在某个程序里生效」整块删掉。
  属于谁由左边选中的「作用目标」决定，详情里不再重复问一遍；
  编辑已有手势时原样保留它所属的程序，不会被改成全局。

### 其它

- 补译 24 条界面文案（全局的手势 / 应用 / 参数（可选）/ 以管理员身份运行 / 选择动作 / 大写 / 截屏 …），
  en-US 现有 2898 条译文。
- 自检 3958 项全过；渲染 48 张；双 TFM 0 错误。

## v5.4.0 — 右键先还给系统，手势按"作用目标"分家

### 新：作用目标

- 左侧新增「作用目标」：全局 + 每个配过手势的程序 + 手动点「+ 添加应用」加进来的程序；
- 点一个应用只看它自己的手势，新录的默认落在它下面；应用手势优先于全局，同一个形状在应用里配过就不会跑全局那条；
- 程序名优先取文件说明（"Microsoft Edge"），读不到才退回文件名。

### 新：录制窗口

- 「录制新手势」不再靠全局钩子盲录，而是弹一个独立窗口：在框里按住鼠标画，右键 / 中键 / 侧键 1 / 侧键 2 都认；
- 画的时候实时显示方向串，松手显示"认出来了：右键 · ↓→"，点「用这一笔」填进手势再保存；
- 侧键用窗口消息接（`WM_XBUTTONDOWN`），不会漏抬起；画歪了可以「重画」，Esc 直接取消。

### 新：组合手势

- 支持 WGestures 那种"按住一个键再点另一个键"，例如右键按住 + 左键单击；
- 导入 WGestures 配置时不再丢掉第二颗键，13 条组合手势现在都能进列表并在详情里显示成「右键 + 左键」；
- 组合手势不参与普通笔画匹配，所以不会抢右键菜单。

### 改：普通单击不再被抢（重要）

- 之前没画出形状的单击会去匹配「单击这个键」的手势，导致右键一按就执行「重命名」之类的动作，右键菜单打不开；
- 现在「单击也触发」**默认关闭**：没画出形状就把这次按下/抬起原样补发回系统，右键菜单照常弹；想要 WGestures 的"中键单击 = 静音"，在页面顶部勾上它即可。

### 改：动作落在你指的那个窗口

- 执行前先把"画手势时鼠标下的窗口"切到前台，再发按键或动作；「关闭」这类动作不会再打到本软件自己身上。

### 改：版面

- 笔画预览改成居中，不再贴着左边；「保存 / 新建 / 删除」固定在右栏底部，不用滚到底去找；
- 手势列表不再显示 "WG" 徽章，只在「仅此应用」时标一下。

### 验证

- 自检 3958 项全过（导入夹具新增组合手势用例）；渲染 48 张（新增 `gesture-record.png`）；
- 右键注入实测：桌面上正常弹出系统右键菜单，不再出现「重命名」胶囊；
- 作用目标、录制窗口、组合手势、目标窗口激活均在渲染与现场注入里核对过。

## v5.3.0 — 手势按方向串认，不再靠"长得像"

### 改：识别方式

- 参考 [FlowMouse](https://github.com/Hmily-LCG/FlowMouse)：轨迹边画边压成方向串（`↑ ↓ ← →`），松手按串**精确匹配**，同一串里的多条再按形状距离排序；斜着画不会再"像哪条算哪条"；
- 起手要超过「起手距离」（默认 20px）才开始记；换方向要越过「换向系数」（默认 0.1）换算出的距离，手抖不会多出一段；
- 同一串有多个手势时用形状距离兜底；方向串可以填 `*` 当兜底手势；
- 旧数据（WGestures 导入的、5.3 前录的）打开页面时自动按原轨迹补出方向串，不用重录。

### 新：画的时候看得见

- 覆盖层实时显示已经画出的方向串（大号箭头），旁边列出最多 4 条「再往这个方向画会命中什么」；
- 手势列表的副标题改成方向串；详情页的笔画预览右上角显示方向串，录制完立即回填；
- 页面顶部新增「起手距离」「换向系数」两个可调项。

### 修：上一版遗留

- 手势识别重写后，`Candidates` 不再只认带轨迹的手势，导入的纯方向串手势也能参与匹配；
- 补 8 条界面文案的英文翻译（起手距离、换向系数等）。

### 新：软件渲染开关

- 极少数显卡驱动或远程桌面会话里，WPF 的硬件合成会让整个窗口只剩背景色。加 `--software` 启动开关（或环境变量 `CLP_SOFTWARE_RENDER=1`）强制软件渲染，界面就能正常显示；平时不用带。

### 验证

- 自检 3958 项全过（新增 6 条方向串与通配用例）；渲染 47 张；
- 现场注入右键、中键、侧键→中键：覆盖层出现方向串与候选，松手执行（角落中键 → 静音）。

## v5.2.0 — 手势真的动起来了

### 修复：手势完全不触发

- 程序以 `--hookhost` 子进程承载低级钩子时，手势服务订阅的是主进程里那颗"没装上的钩子"，一个鼠标事件都收不到 —— 现在手势服务自己装一颗**只装鼠标**的 `WH_MOUSE_LL`，不再依赖钩子宿主；
- 侧键改成中键后手势不认：改键发出的中键只领一张"通行证"，按下用掉后抬起被拒，手势永远收不了尾 —— 现在通行证只在按下时核销，抬起直接收尾；
- 顺带修好轨迹在高 DPI 下画到两倍远的问题（覆盖层按实际 DPI 换算）。

### 新：应用手势

- 手势可限定程序：**应用手势优先于全局手势**，同一笔画在应用里配过就只跑应用那条；
- 选程序换成和「按应用自动启用层」一致的三个入口：**选择程序… / 点选窗口 / 所有程序**。

### 改：手势页与按键映射

- 手势列表不再显示 `WG` 徽章，应用手势改为「仅此应用」；
- 新建手势直接给默认名称与默认动作，画完点保存即可入库（以前会静默停在"先给手势选一个动作"）；
- 按键映射的搜索框从「编辑绑定」标题行挪到下方「分类」左边，一行里依次是搜索 / 分类 / 功能，三种编辑模式都能用。

### 验证

- 自检约 3950 项全过；渲染 47 张；现场用注入的右键、中键、侧键→中键分别验证了轨迹、角落手势和全链路；
- 12 条新界面文案补进英文语言包。

## v5.1.0 — 鼠标手势：把 WGestures 整个搬进来

### 新功能：鼠标手势

- 按住鼠标右键 / 中键 / 侧键 1 / 侧键 2 画一笔，松手执行动作，动作库和按键绑定完全共用；
- 四种触发：**画一笔**、**甩到角落单击**（默认 24px 感应区）、**按住 + 滚轮**、**单击这个键**；
- 轨迹归一化到 1000×1000、32 点重采样、平均距离匹配（默认容差 0.26，最短 30px）；
- 命中时吞掉这一段按下 / 抬起，没命中补发一次真实单击 —— 右键菜单照常能开；
- 可穿透的最上层轨迹覆盖层（`WS_EX_TRANSPARENT | NOACTIVATE`），命中后短暂显示手势名；
- 每条手势可限定程序（exe 全路径或程序名），留空 = 全部程序；
- 新增「鼠标手势」页面：列表 + 放大镜筛选 + 详情编辑器 + 重新录制 + 动作下拉 + 参数。

### 新功能：从 WGestures 导入

- 读 `gestures.json`，把 `MOUSE:1/2/3/4` 映射成右键 / 中键 / 侧键 1 / 侧键 2；
- `Stroke` → 画一笔，`MoveToEdgeCorner` → 角落，`VSCROLL ±120` → 按住 + 滚轮；
- `SendKeys` → 发送按键序列（AHK 写法转成 `ctrl+shift+k` 形式），`RunApp` → 启动程序，
  `WebSearch` → 打开网址，`WindowControl` → 窗口动作，`Cmd` → `cmd.exe /c …`；Lua 脚本跳过并计数；
- 第一次启动时若手势列表为空且本机有 WGestures 配置，**自动导入一次**（路径记进设置，删光不会重导）；
- 实测用户配置：**导入 72 条、跳过 10 条**（58 笔画 / 7 单击 / 6 滚轮 / 1 角落）。

### 新动作

- 「系统功能 → 发送按键序列」：空格分隔多段，例如 `ctrl+t ctrl+w`，逐段 `WithModifiers + Tap`。

### 其它

- 钩子新增 `GestureButtonEvent` / `GestureWheelEvent` 两个前置回调，手势优先于改键处理；
- 新增 `sendKeys`、手势页、导入器的新文案 62 条英文翻译；
- 自检新增手势相关断言（归一化、匹配、按键写法转换、导入去重），全量 **3946 项通过**；
- 渲染出图 47 张，含 `gestures.png`；
- 版本号 5.1.0，安装版与四个发布形态同步更新。

## v5.0.3 — 那第二颗中键不是回声，是"副本"

v5.0.2 把 30ms 时间窗换成了配对记账，理论上"注入一颗中键、回来销一笔"，不该再串。
但实测仍在：侧键 → 中键 → 中键上的宏，一条链走两遍。

### 原因

开 `CLP_MOUSE_LOG=1` 抓现场，日志是这样的：

```
20:21:21.836 vk=0x06 ↓ inj=0 吞：原键替换层绑过这个键   ← 真按侧键
20:21:21.840 vk=0x04 ↓ inj=1 放行                     ← 我们发的（侧键→中键）
20:21:21.843 vk=0x04 ↑ inj=1 放行
20:21:21.847 vk=0x04 ↓ inj=0 吞：原键替换层绑过这个键   ← 4ms 后又一颗，没有标记
20:21:21.859 vk=0x04 ↑ inj=0 吞：原键替换层绑过这个键
```

带标记的那一颗回来时已经把账销掉了；4ms 后系统里又冒出一颗**同键、无标记**的事件，
账上空了、配对认不出它 —— 引擎把它当成"用户真的按了中键"，中键上的宏于是再跑一遍。

副本的来源是常驻的鼠标工具（WGestures、厂商驱动、滚轮增强那类进程）：它们把
`SendInput` 的事件复制一份、抹掉 `dwExtraInfo` 再发出来。所以这不是"回声回来得晚"，
而是"同一颗键被发了两遍"。

### 修复

- `InputSender` 记录"最近一次看到该键的注入回声"的时刻（`EchoSeenAt` / `WasEchoSeenRecently`），
  带标记的回声一回来就打点；
- `HotkeyEngine.KeyEvents` 在配对记账之后再看一眼这个时间戳：无标记的鼠标事件若落在
  回声后 300ms 内，按**副本**处理 —— 吞掉，不跑任何规则；
- 只对鼠标键（0x01~0x06）开这个窗。键盘注入后用户马上再按同一个键很常见（打字、连按），
  窗口开大了会吞真按键。

### 验证

- 自检新增两条（副本被吞、窗口会过期），全量 `3930` 项通过；
- 用真实配置 + `CLP_MOUSE_LOG=1` 复测：`inj=1 放行` 之后那颗副本记为「注入回声副本」被吞，
  中键的宏不再执行；
- 升级前后解密配置逐字节一致。

## v5.0.2 — 回声不靠"离得近"，靠"记着账"

上一版（5.0.1）把鼠标注入的记账提到 `SendInput` 之前，解决了"同一瞬间"的串键；
但实测仍会复现：侧键改成中键、中键改成宏，按侧键还是跑中键的宏。

### 原因

5.0.1 靠 `WasInjectedRecently(vk, 30)` 的 30ms 时间窗兜底，这个窗假设"注入和回声挨得很近"：

- 罗技 / 雷蛇那类常驻软件会把 `SendInput` 的事件截下来、抹掉 `dwExtraInfo` 再重发，来回几十毫秒；
- 界面线程正忙（播放宏、画 OSD、重建列表）时，钩子回调还要排队，几百毫秒也可能。

事件回到钩子时窗已经过期，中键就被当成"用户真按的键"，中键上的宏再跑一遍。

### 修复

改成**配对记账**，不再赌时间：

- `InputSender.NoteInjected` 每次注入记一笔（按 vk 排队，最多 4 笔，1.5 秒过期）；
- 注入事件带标记回来 → `MarkInjectedEcho` 销账（正常路径，不留残账）；
- 不带标记回来 → `ConsumeInjectedEcho` 认领这一笔并放行，宏不会再被触发；
- 真正的按键账上没有记录，照常走规则 —— 自检里专门验证"销完账后真按中键仍然触发"；
- 干跑（`--selftest` / `--render`）不记账：没真发出去就不会有回声，免得误吞后续按键；
- `CLP_MOUSE_LOG=1` 的 `%TEMP%\clp-mouse.log` 现在会标 `注入回声`，现场可确认。

验证：自检 3929 项全过；新增 9 条覆盖账本、销账、超时，以及"侧键 → 中键 → 中键宏"的整链。

## v5.0.1 — 改键不再"串门"

修一个鼠标改键的连环触发：把侧键改成中键、又把中键改成 R 之后，
按侧键会直接敲出 R，中键本身反倒没了。

### 原因

低级鼠标钩子是在 `SendInput` **内部**同步回调的。改键发中键时，
"这个中键是我自己发的"这条记账写在 `SendInput` 之后 —— 钩子已经把中键
当成用户真按的键收下，于是又走了一遍"中键 → R"。键盘发键一直是先记账后发送，
所以只有鼠标改键会串。

### 修复

`InputSender.MouseDown` / `MouseUp` 改为**先记账再发送**，与键盘路径一致；
自己注入的鼠标键不会再被改键规则二次命中。新增自检两条，覆盖这个时序。

验证：自检全过（3922 项，条数随系统环境浮动），四形态发布包自检同样全过。

## v5.0.0 — 一个搜索框、一个地址、一次就位的图标

这一版把四处"看着别扭、用着多一步"的地方抹平，顺手补齐速查表和关于页。

### 1. Qbar：网址关键字直接把地址填进输入框

以前输 `bili` 按空格，`bili` 会变成一枚「B 站」标签，输入框被锁住。
现在网址类关键字按空格，**整条地址直接写进输入框**：

```
bili + 空格  →  https://www.bilibili.com   （提示「Enter 打开网址」，回车即开）
```

标签模式仍用于搜索指令、程序和计算器；想改站点接着打字就行，不会被标签挡住。
`qbar:bili` 这种带预填的唤起也走同一条路径。

### 2. 按键映射：只留一个搜索框

编辑区标题旁的放大镜搜索框现在**一个顶两个**：

- 先列当前层已绑定的键（键名、功能、备注、程序名都能搜到），回车跳过去继续改；
- 没搜到键就列全部功能，回车**直接应用到当前键**，不用再去分类下拉里翻。

分类行左边那个重复的搜索框已移除，分类与功能回到同一行；标题旁的键帽改成灰色小字，
不再被误认成搜索框。

### 3. 「按应用自动启用层」的输入框与按钮齐平

那个文本框原来比旁边的下拉和按钮高出一截。现在统一 36 高、内边距收窄，
三者底边对齐；仍只设 `MinHeight`，放大字号不会裁字。

### 4. 常用网址：进页面就有图标，不再"先文字后刷新"

以前每次进「常用网址」都是先显示首字色块，再联网抓 favicon 换掉 —— 断网时永远停在色块。
现在：

- favicon 落盘缓存到 `InputPlus Data/icons/web/<host>-<hash>.png`，进程重启也在；
- 进页面**先同步读缓存**，有图就直接是图，没有才显示首字；
- 启动时后台预热常用网址的图标，抓取失败记 30 分钟冷却，不会每次进页面重试。

### 5. 快捷键速查与关于页

- 速查页：筛选框加放大镜与占位提示；筛不到时给空态说明；右上「复制速查表」把当前结果
  整段复制成 Markdown。使用指南补了 Qbar、四个搜索框、常见问题三段。
- 关于页：信息卡补「系统要求」；新增「帮助与反馈」卡，一屏直达使用说明 / 更新日志 /
  问题反馈，可打开数据目录与日志，或一键复制诊断信息（版本 / 系统 / 层数 / 绑定数等）。

### 验证

`--selftest` 3920 项通过；`--render` 46 张；双 TFM（net10 / net7）0 错误；
升级前后解密配置逐字节一致（`--dump-settings-json` 对比），用户数据零改动。

---

## v4.32.0 — 智能直达：没选中就看剪贴板

以前「智能直达」只认选中的文字：没选中就弹「请按一下 Ctrl+C」，等在原地猜用户想干什么。
这一版把它变成两条腿走路。

### 1. 有选区：行为和以前一致

选中一段文字按这个键 —— 网址开浏览器、文件夹开资源管理器、文件用默认程序打开。
选中普通文字时仍会提一句「既不是网址，也不是文件夹或文件路径」，因为用户刚选了东西、正等结果。

### 2. 没有选区：改用剪贴板里最新的一条

顺序是：

1. 系统剪贴板里的**文件 / 文件夹**（资源管理器里 Ctrl+C 复制的就是这种，拿到的是路径不是文本）；
2. 系统剪贴板里的文本；
3. 本软件记下的剪贴板历史第一条（有些程序复制完会立刻清空系统剪贴板）。

命中网址 / 文件夹 / 文件就照常打开；路径不存在时提示「文件不存在 / 文件夹不存在」。

### 3. 两样都不是链接：什么都不做

剪贴板里是普通文字时**完全静默** —— 不再弹「先选中一段文字」。
用户只是顺路按了一下、压根没打算用这个功能，弹提示只会打断打字。

- 去掉了「请按一下 Ctrl+C」的 4 秒等待：那条路径在"没选区就看剪贴板"的语义下已经多余。
- 自检新增：没选区 + 剪贴板空 → 不动作不提示；剪贴板里是文件夹 → 打开；剪贴板里是普通文字
  → 不开也不提示；有选区时忽略剪贴板（优先级正确）。`ActionContext.ClipboardTextForTest`
  让这些断言不依赖真实剪贴板。

### 验证

`--selftest` 3768 项通过（发布产物 3765 通过，唯一红项是本机剪贴板被正在运行的实例占用，
属环境冲突）；`--render` 45 张；双 TFM 0 错误；英文包 2730 条。

---

## v4.31.0 — 输入法的三处「少按一次 Shift」，Qbar 去掉重复的「文字替换」

这一版都是手感问题：绑定点完要立刻能看到、鼠标键不要串、别名和 Qbar 别逼人反复切输入法。

### 1. 「确定绑定」点完立刻生效

改鼠标键（那排键帽）点「确定绑定」，键帽上的字要等你点别的键才变 —— 因为写的是
**已存在**的那条绑定，条数和集合引用都没动，层绑定缓存的判据
（`ReferenceEquals + Count + BindingsVersion`）认成了老样子。

- 写完显式 `BindingsVersion++` + `InvalidateBindings()`。
- 刷新的不只是键盘：鼠标键帽是另一套控件，以前只 `BuildKeyboard()`，现在两个都重建。

### 2. 鼠标串键：侧键触发了中键的宏

把侧键改成「中键」、中键改成宏，按侧键却跑了中键的宏。根因是**注入标记丢失**：

- 侧键按下 → 我们注出一个"中键按下"（带 `dwExtraInfo` 标记）。
- 有些鼠标驱动会把 `SendInput` 的 `dwExtraInfo` 抹掉，于是这个中键回到钩子时没有注入
  标记，被当成"用户真的按了中键"，中键自己的规则又跑一遍。
- 修法：按注入标记放行之后再加一道"刚注出过这个键"的判断
  （`InputSender.WasInjectedRecently(vk, 30)`）—— 这是我们自己记的账，与钩子拿到的标记无关。
- 新增 `CLP_MOUSE_LOG=1` 诊断：把每颗鼠标键的吞 / 放行与原因写进 `%TEMP%\clp-mouse.log`。

### 3. 别名：中文能输入、展开后自动切回

- 「别名」输入框在输入法组字期间，每敲一个拼音字母都会触发 `TextChanged` → 刷列表 +
  落盘 + 重建侧栏，组合串被反复打断，汉字提交不了。现在组字期间（`TextCompositionManager`
  的输入开始 / 更新事件）**直接跳过**，提交后再存一次；失焦时补存。
- 显式 `InputMethod.SetIsInputMethodEnabled(KeyBox, true)`。
- 兜底：别名标签行右边加了 **「从剪贴板」** 小按钮，输入法死活打不出中文时把触发词粘进来。
- 新开关 **「展开后自动按一下 Shift」**（别名设置 → 输入法，默认开）：别名用英文打、
  正文多半是中文，展开完由软件补这一下 Shift。

### 4. Qbar：两个输入法开关

引擎关键字（`bd` / `gg` / `zhihu`）只能用英文字母打，中文输入法下敲出来是拼音，
面板里拼不出关键字；而认出引擎之后要打的又多半是中文。Qbar 设置 → 外观 里新增：

| 开关 | 什么时候按 Shift |
| --- | --- |
| 面板打开时切到英文输入 | 面板显示、输入框拿到焦点之后（已有引擎标签时不切） |
| 认出引擎后切回中文 | 空格 / Tab 把关键字变成标签的那一刻 |

两个默认关，互不影响，也不判断当前是哪种输入法 —— Windows 没有可靠查询方式，
开这个开关的前提本来就是"我平时在中文输入法里"。

### 5. Qbar 去掉「文字替换」标签

那份列表（`HotStrings`，选中文字后 Caps+Tab 替换）和侧栏的「别名替换」功能重叠，
编辑入口统一到别名页：Qbar 设置现在只有 搜索指令 / 启动程序 / 常用网址 / 外观与图标。
老配置里的条目仍然保留、Caps+Tab 也照旧能用，只是不再提供第二处编辑入口。

### 验证

- `--selftest` 3766 项 0 失败（新增：默认补 Shift、补 Shift 可关且能存盘、Qbar 两开关默认关且能存盘）。
- `--render docs/screenshots` 重出全部截图（别名页多了「从剪贴板」与「输入法」一栏，
  Qbar 设置只剩三个标签 + 两个输入法开关）。
- 真实配置复检：`--probe-key 4` 中键仍「放行」，`--check-remaps` 触发键 capslock/tab/ralt 完好。

## v4.30.0 — 绑定要点「确定」；挑程序统一成一个框；别名能写中文；滚轮能左右拨

这一版四件事：编辑绑定的手感、挑程序控件的样式、别名的中文、鼠标左右滚轮。

### 1. 「确定绑定」：选＝看，点才写

以前在「编辑绑定」里点一下功能下拉里的某一项，配置就立刻被改掉了；连"切个分类"都会
把新分类的第一项（多半是「不绑定」）默默写到当前键上 —— 于是有人以为没配过，实际
已经落了一条规则，还把按键吃掉了（v4.29.0 修的就是这个事故的后果）。

- 「清除绑定」右边新增 **「确定绑定」**（主色按钮）。选分类、翻功能列表、改参数都只是
  预览：右侧说明会写「已选「某某」，点「确定绑定」才会生效」。
- 点「确定绑定」才真正写进配置，并在状态行/通知里回显「已绑定「某某」→ 某某」。
- 选「不绑定」再点确定＝清除这条绑定（不是存一条 doNothing）。
- 窗口绑定 / 输入文本这类没有功能下拉的模式：参数框内容本来就直接写，确定按钮只做一次
  落盘确认。

### 2. 挑程序的控件统一：一个框，竖线分两边

「选择程序…」和「点选窗口」现在是一个带边框的控件，两个按钮等宽、图标 + 文字，中间一条
竖分割线（`UI/Controls/AppPickButtons`）。这套控件用在所有"要指定一个程序"的位置：

| 位置 | 说明 |
| --- | --- |
| 按键映射 → 按应用自动启用层 | 挑 exe 或点窗口，选完自动填进左边的进程名框 |
| 按键映射 → 绑定应用（窗口绑定） | 同上，改为绑定到某个程序 |
| 别名替换 → 限定程序 | 同上 |
| 设置 → 按应用启用 | 同上 |

### 3. 别名可以写中文

两处改动：

- `SnippetMatcher.IsWordChar` 只认 ASCII 字母/数字/下划线。以前汉字被当成"字母"，
  于是「中文」这种触发词被判非法 —— 存下来也永远不展开，看起来就是"别名只能设英文"。
- 新增 `Core/Input/TextMirror`：输入法组字对键盘钩子不可见（钩子只看得到拼音字母），
  所以配置里一旦存在非 ASCII 触发词，在**空格 / 回车 / 输入法提交**这三个时机读一次
  焦点控件的文本尾巴（`WM_GETTEXT`，40ms 超时），用真实文本来匹配。
  读不到（自绘控件、更高权限窗口）就沿用原来的按键缓冲区 —— 英文别名完全不受影响，
  也不会因为某个程序不响应消息而卡住打字。

### 4. 鼠标滚轮左拨 / 右拨

- 内部键码 `wheelLeft = 0x0A`、`wheelRight = 0x0B`（VK 表里的空位，Windows 没有官方键码）。
  钩子把 `WM_MOUSEHWHEEL` 拆成"按下 + 抬起"两条事件，于是它和左右中侧键一样能用于
  基础改键、原键替换层、层绑定、触发键。
- 按键卡片下方的鼠标键帽多两颗：**滚轮左拨 / 滚轮右拨**（触发键卡也一样能选）。
- 「鼠标功能」分类新增「滚轮左拨 / 滚轮右拨」动作（水平滚动 ±3 格，参数可调）。

### 验证

- `--selftest`：**3762 项通过、0 失败**（新增：中文触发词合法性 5 条、滚轮键名/反查/鼠标判定 5 条、
  滚轮动作在「鼠标功能」分类 2 条）。
- `--render docs/screenshots`：45 张，人工看过「编辑绑定」行（确定绑定在主色位置）、
  按应用卡片（两个按钮被一个框圈住、中间有竖线）、鼠标键帽行（左键 右键 中键 侧键 1 侧键 2 滚轮左拨 滚轮右拨）。
- 双 TFM（net10.0-windows / net7.0-windows）0 错误。

## v4.29.1 — 「点选窗口」也是带文字的按钮

「按应用自动启用层」那一行原先是「选择程序…」+ 一个光秃秃的准星图标 —— 图标没有文字，
看不出是"点一下窗口"还是"更多/清空"。现在两个都是按钮，都是图标 + 文字：

| 按钮 | 做什么 |
| --- | --- |
| 📂 选择程序… | 从文件管理器挑 exe（程序还没启动也能加） |
| ✛ 点选窗口 | 鼠标变准星，去点那个已经开着的程序窗口，自动取它的进程名 |

外面那圈细边框保留，两个按钮仍被圈成一组。

## v4.29.0 — 「不绑定」不再吃掉按键；新增「禁用这个键」

一次真实的失灵：用户在 wGesture 里把鼠标中键设成触发键，装上本软件后中键再也到不了
wGesture —— 而他在本软件里**从没给中键配过任何东西**。查下来是原键替换层里存了一条
`mouseMiddle → doNothing`：界面在切分类/清空绑定时会顺手写这么一条，而替换层把
`doNothing` 当成"吞掉这个键"。于是"没有规则"被实现成了"有一条什么都不做的规则"。

### 1. 「不绑定」＝没有规则，按键放行

- 原键替换层里 `doNothing` 的条目不再吞键，按键照常传给前台程序（wGesture、游戏、
  AutoHotkey 都能收到）。
- 归一化时直接删掉替换层里这类空条目（`SettingsStore.Normalize` → `DeviceProfiles.Normalize`），
  老配置升级后自愈，不需要用户手动清。
- 设备方案里的空条目、以及 `doNothing` 不再阻断"回退通用设置/全局"——它不是一条赢了的规则。

### 2. 新增「禁用这个键」

- 动作分类「基础」里加了 `swallowKey`：按下后什么都不做、也不传给其它程序。
- 想废掉某个键就用它；「不绑定」从今以后只表示"这里没有规则"。

### 3. 界面不再"看看就落盘"

- 切动作分类只刷新右侧说明/参数面板，**不再**把新分类的第一项写进当前键
  （`OnCategoryChanged` → `RefreshActionPanelsOnly()`）。
- 「窗口绑定 / 直达链接 / 输入文本」分类只在**已经绑过**的键上改动作，空键不再被顺手占用
  （`EnsureActionForCategory` 见空绑定直接返回）。
- 选「不绑定」＝删掉这条规则（`RemoveBinding`），而不是写一条 `doNothing`。

### 4. 新增诊断：`--probe-key`

- `--probe-key <键>`（键名 / `0xNN` / 鼠标键名都行）：拿当前配置模拟按一次，打印
  "被吞 / 放行"以及**被哪条规则吞的**，同时列出配置里和这个键有关的规则。
- 报告写在 `<数据目录>/logs/probe-key.txt`，另存一份明文到 `%TEMP%\clp-probe.txt`
  （日志文件本身是加密的，普通用户打不开）。
- 引擎里新增 `HotkeyEngine.LastDecision`：每个吞键出口都记一句人话原因，探针与日志共用。

### 验证

- `--selftest` 3748 项全部通过（新增断言：`doNothing` 不吞键、`swallowKey` 吞键且不执行动作、
  归一化只留真规则、设备方案空条目被清）。
- 真实配置复现 → 修复验证：`--probe-key 4` 从"被吞 ← 原键替换层绑过这个键"变成
  "放行（原功能照常传给前台程序）"。
- `--render` 出图回归；双 TFM（net7.0-windows / net10.0-windows）0 错误。

## v4.28.0 — 触发符号改成胶囊，按应用的两个按钮加了外框

别名换触发符号不用再手打字符：点开胶囊挑一个就行，顺带给按应用那张卡片上两个图标按钮
套了一圈边框。

### 1. 触发符号：胶囊 + 八个半角符号

- 别名设置里的「触发符号」原来是个文本框，能敲任何字符 —— 于是有人填全角 `、`、
  有人填 `/`，还有人一次填三个。现在固定成**一个胶囊**，点开是八个符号：
  `:` 冒号、`` ` `` 反引号、`~` 波浪号、`!` 感叹号、`-` 短横线、`,` 逗号、`.` 句号、`;` 分号。
- 八个都是**半角**：中文输入法按 `；` 键打出来的就是 `;`，程序按"折叠后比较"匹配，
  所以不用再区分全角半角（v4.26.0 删掉的「用全角符号」勾选框，这一版连自由输入一起收了）。
- 换符号时旧条目会自动迁移：原来 `、mail` 会跟着变成 `:mail`，不用一条条改。
- 老配置里如果还留着不在列表里的符号（比如 `、`），胶囊会显示「旧符号」并提示当前值，
  点开选一个就顺手迁过去了 —— 不静默改用户数据。
- 新建配置的默认触发符号是 `:`。

### 2. 「按应用自动启用层」的两个按钮加外框

- 「选择程序…」和十字准星外面套了一圈 1px 边框 + 圆角，把它们圈成一组。
- 不加框时这两个按钮挨着输入框，看着像输入框的一部分，容易被当成"清空"或"更多"。

### 验证

- `--selftest` **3740 项通过，0 失败**（新增 7 条：八个可选符号、全部半角单字符、首项是冒号、
  每个都有中文名、`LabelOf` 反查、列表外符号没有名字、新配置默认前缀）。
- `--render docs/screenshots` 45 张：别名页胶囊显示「： 冒号」，按应用卡片两个按钮带框。
- 发布产物同版本自检通过；x64 / net10.0 与 net7.0 双 TFM 0 错误。

## v4.27.0 — 加程序回到一行，动作分类合并去重

这一版是把上一版做重的地方改回去，顺手把动作分类里长期重复的几类理清。

### 1. 「按应用自动启用层」不再弹窗

- 卡片上是**一个文本框 + 「选择程序…」 + 十字准星按钮**，和「别名替换」页
  "只在这些程序里展开"完全同一套控件、同一个位置关系 —— 学过一遍两边都认得。
- 手打进程名后按**回车**即添加（不再需要「添加」按钮）；两个按钮点的也还是同一个层下拉，
  所以流程是"先选层，再挑程序"。
- 删掉了 v4.25.0 引入的 `AppLayerAddWindow`（弹窗三选一）：入口藏在弹窗里，
  用户反而找不到"点选窗口"。

### 2. 动作分类：合并、改名、去重

- **「窗口」→「窗口功能」**（21 个动作），和「窗口绑定」不再容易混。
- **「编辑」+「选择」合并成「文本编辑」**（26 个动作）：删除类和选中类本来就是同一件事的两面，
  拆成两栏只会让人来回切。
- **「面板」整类并入「基础」**（Qbar 快速启动、计算器、Tab 计算 / 热字串、使用帮助、重新加载配置）。
- **基础里不再重复列 Esc / 回车 / Tab / 空格 / 退格 / 删除**：这六个在「键盘按键」里各有一个动作，
  下拉里选一遍就够了。动作 id 仍然保留（`esc`/`enter`/`tab`/`space`/`backspace`/`delete`），
  老配置里的绑定继续生效，只是不再从下拉里冒出来。

### 验证

- `--selftest` **3734 项通过，0 失败**（含分类存在性、键帽短名、Qbar 按分类搜索等断言）。
- `--render` 45 张图：`keys.png` 复核卡片只剩"输入框 · 层下拉 · 选择程序… · 准星 · 还没有规则"，
  键帽上的分类标签已经变成「窗口功能」「文本编辑」「基础」。
- 英文包 2679 → 2684 条（新增「窗口功能」「文本编辑」「按键小技巧」与两条提示）。

## v4.26.0 — 别名：多个前缀、全角半角通用、丢了能找回

这一版全在别名（文本片段）上：用户把前缀改成 `、` 之后发现"怎么打都不触发"，
顺带反馈"更新几次之后别名少了"。前者是匹配方式的问题，后者需要一个能看证据的入口。

### 1. 前缀改 `、` 也能触发了（输入法全角符号）

- 原来的匹配是**逐字符比较**：中文输入法打 `、` 时物理键是 `\`（0xDC），
  程序把缓冲区记成 `\`，跟配置里的 `、mail` 永远对不上 —— 所以"改了前缀就全废"。
- 现在先把两边都做**符号折叠**再比较：`、`→`\`、`。`→`.`、`，`→`,`、`；`→`;`、`：`→`:`、
  `？`→`?`、`！`→`!`、`／`→`/`、`＿`→`_`、全角引号/括号/`＋＠＃` 等一并折算，
  长度保持 1:1，所以词边界判断不受影响。
- 折叠对**触发词**和**输入缓冲**同时生效：配置里写 `、mail`，缓冲区里是 `\mail`，
  一样能展开；反过来写 `\mail`、用 `、` 打也成立。

### 2. 前缀符号可以填多个，「用全角符号」勾选项删除

- 「前缀符号」换成**多值输入**（每个字符一个前缀，最多 8 个）：`;/、` 一次填进去，
  任一个都能带出别名。改前缀时旧条目自动迁移（`SnippetPrefixOps.MigrateAll`）。
- 前缀框本身已经能直接输全角/半角符号，所以「符号形态 → 用全角符号」整块删掉；
  老配置里的 `FullWidth` 仍会被读进来换算一次，之后归一成前缀列表。
- 前缀为空 = 不需要前缀（原行为不变）。

### 3. 别名丢了能找回

- **每天一份快照**：启动时把主设置文件复制到 `InputPlus Data/backups/settings-YYYYMMDD.json`，
  保留最近 30 份。以前丢条目只能靠猜，现在至少有据可查。
- **「找回丢失的别名」**（别名页标题右侧）：扫描目录里所有历史副本（`.bak`、升级前的时间戳副本、每日快照），
  列出"当前配置里没有、但副本里有"的别名，带内容预览与来源文件/时间，勾选后合并回来。
  同触发词的现有版本**不会被覆盖**，可以放心全选。
- **`--dump-snippets [文件]`**：只读导出别名清单（文件、大小、前缀、条数、分组、每条的使用次数与内容摘要），
  不传文件看当前配置，传文件名看指定副本 —— 排查"到底少了哪几条"时用它。
- 顺带查清了本次的真实情况：当前配置里只剩 1 条（`、ivdv`），而升级前留的副本
  （`settings.json.2026-11-15.pre-4.21.0` 等）里也是 0–1 条 —— 说明丢的时间比我开始改这版更早，
  不是 4.21 之后引入的回归。历史备份 `.keyboardenhance` 是密码加密的，没有密码读不出来。

### 验证

- `--selftest` **3735 项通过，0 失败**（新增 36 条：折叠等价、多前缀命中、剥/补/迁移、找回合并、触发器合法性、英文包完整性）。
- `--render` 出 46 张图（新增 `hotstrings-recover.png`；`hotstrings.png` 复核：前缀框变宽、全角勾选项已消失、标题旁多出「找回丢失的别名」）。
- 英文包 2668 → 2679 条（新增 13 条，其中译文里不能再出现中文标点）。
- 两个 TFM（net7.0-windows / net10.0-windows）0 错误。

## v4.25.0 — 「添加」收对话框，分类补齐键盘与鼠标按键

这一版是把"找得到"补完：加程序的三个按钮收进一个对话框，动作分类里终于能直接找到
键盘的每一个键，鼠标那一组也不再只有左右键。

### 1. 「添加应用」收进一个对话框

- 「按应用自动启用层」卡片上只留一个 **「添加」**：点开是弹窗，里面三种方式任选 ——
  **选择程序…**（从资源管理器挑 exe，程序没启动也能加）、**点选窗口**（鼠标变准星，
  点一下已开的程序就取它的进程名）、**或者直接输入进程名**。
- 主界面输入框里已经打了字再点「添加」，那句话会预填进弹窗，不白打一遍。
- 之前三个按钮并排（添加 / 选择程序… / 点选窗口），用户看不出区别，也容易把「点选窗口」
  当误触 —— 现在入口只有一个，选择在下一步。

### 2. 动作分类新增「键盘按键」

- **键盘上每一个键一个动作**：字母、数字、F1–F24、编辑与方向键、符号、小键盘、
  `Esc` / `Tab` / `Delete` / `PrintScreen` 等（鼠标键归「鼠标功能」，纯修饰键不单列）。
- 以前想把一个键"发成 F5"，得绕「自定义按键」填键再选应用；现在分类里直接选 F5。
- 键帽用的是短名（`退格` / `大写` / `截屏` / `插入` / `删除` / `数字` / `滚动` / `上页` / `下页`…），
  长键名不会把 26px 的键帽撑破 —— 自检里逐条钉住了"键帽文字 ≤ 5 字"。

### 3. 「鼠标」改名「鼠标功能」，补齐中键与侧键

- 分类名从 `鼠标` 改成 **`鼠标功能`**：里面不只有移动，还有点击、滚轮和鼠标速度。
- 新增三个点击动作：**鼠标中键**、**鼠标侧键 1**、**鼠标侧键 2**（走 `MOUSEEVENTF_XDOWN/XUP`），
  和左右键一样能绑、能当发送目标、能被"原键替换层"直接触发。
- 左键/右键动作补了短名（`左键` / `右键`），键帽上不再显示"鼠标左键"四个字。

### 验证

`--selftest` 3694 项通过、0 失败（新增动作分类、键盘按键覆盖、鼠标三键发送断言）；
`--render` 44 张截图（含新弹窗 `keys-apply-layer-add.png`）；
`dotnet build` 双 TFM（net10.0-windows / net7.0-windows）0 错误；
英文语言包补 10 条（2666 条），译文不含汉字、占位符一致。

## v4.24.0 — 设备清单只列真设备，名字认得出

这一版解决"接了一个键盘一个鼠标，列表里却有十几台"：Raw Input 报的是 **HID 集合**，
一只触控板能同时报键盘集合和鼠标集合，按 VID/PID 归并后仍是好几行，名字还都叫
「HID Keyboard Device」。

### 1. 一只物理设备只占一行

- 键盘侧与鼠标侧共用一个标识（`VID_xxxx&PID_yyyy`，只有鼠标时才是 `MS:` 前缀），
  触控板、带多媒体键的鼠标不再拆成两行，勾"不接管"也只勾一次。
- 设备清单分三节：**键盘** / **键盘 + 鼠标** / **鼠标**；虚拟设备（`ROOT\`、Virtual HID）
  排在最后，不跟真设备混在一起。

### 2. 名字优先用设备自己报的

- 先读 `DEVPKEY_Device_BusReportedDeviceDesc`（USB 设备的 iProduct 字符串）：
  「Razer Mouse Dock Pro」「LDN 2.4G-S64」「BTP-KP70A DONGLE」都在这里，
  而注册表 HID 层只有「HID Keyboard Device」这种驱动默认名。
- 拿不到产品名时用 **厂商 + 集合类型**：`Apple` + `触控板` → 「Apple 触控板」；
  厂商表覆盖 05AC/1532/046D/0483/0B05/20DD 等三十家。
- 再不行才回落到 `VID_046D&PID_C52B`。

### 3. 没有 VID/PID 的设备标识改用「枚举器\硬件ID」

`\\?\ACPI#PNP0303#0` → `ACPI\PNP0303`：实例段（插在哪个口）会变，标识不能跟着变，
否则换根 USB 口规则就"丢了"。读配置时也会把老标识按同一规则归一。

### 4. 新增 `--devices` 诊断

打印每个 HID 集合的实例路径、物理父设备、名字、归并后的行，并写
`%TEMP%\clp-devices.txt` —— 设备认错时先看这个，比猜快。

### 验证

`--selftest` 3553 项通过、0 失败（新增设备树/归并/虚拟判定断言）；
`--render` 49 张截图；`dotnet build` 双 TFM（net10.0-windows / net7.0-windows）0 错误。

## v4.23.0 — 设备备注，键位清单分两类

这一版解决的是"名字认不出、键位找不到"：系统里五条同名设备分不清谁是谁，
发送按键的列表里又只有字母数字。

### 1. 给每台键盘 / 鼠标起名字

- 按键映射页选到某台设备后，工具栏出现 **「备注」**：输入名字 → 确定，
  这台设备在设备清单、设备胶囊、设置页「基础改键」下拉里都改显示这个名字。
- 弹层里同时写着 **系统里的名字：…**，方便对照"我备注的是不是这一只"。
- 「恢复系统名称」（或把输入框清空后确定）回到系统名 —— 备注只覆盖显示，不动系统里的任何东西。
- 备注存在 `Global.DeviceAliases`（设备 key → 名字），跟着配置一起同步、导出、换机；
  读盘时统一归一设备 key（大小写、`MS:` 前缀），认不出的老写法按友好名再匹配一次。

### 2. 「发送按键」的键位列表分成两类

- 大分类 **键盘按键** / **鼠标功能**：先想"这是键盘上的还是鼠标上的"，再往下找。
- 键盘里新增 **修饰键与系统键** 一组：`Ctrl / Shift / Alt / Win`（左右分开）、`CapsLock`、
  `Apps`、`PrintScreen`、`ScrollLock`、`Pause`、`NumLock` —— 以前这些只能靠捕获窗口录，
  捕获被别的程序抢键时就录不进来。
- 鼠标功能 = 左键、右键、中键、侧键 1、侧键 2（原来那一组叫「鼠标按键」）。

### 3. 基础层的 Q / R 补上默认动作

- 默认方案里 `Caps+Q` 是 Qbar、`Caps+R` 是 Delete；但老配置里这两条可能被存成空绑定
  （`doNothing`）或被删过，升级上来的用户看到的就是"按了没反应"。
- 新增一次性迁移：`BaseLayerDefaultsFixed` 标记 + 只在"缺失或本来是废键"时补，
  **用户自己改过的动作一律不动**；新装配置和"恢复默认方案"直接标记已完成，不会重复补。

### 验证

- `--selftest`：3544 项通过，0 失败（新增设备备注、键位分类、基础层迁移、JSON 往返等断言）。
- `--render`：新增 `keys-device-alias.png`（备注弹层），界面截图与既有一致。
- 双 TFM（net7.0-windows / net10.0-windows）0 错误。

## v4.22.0 — 原键替换层：不按触发键也能触发

这一版补的是"少按一个键"：以前所有功能都得住 `Caps` 才生效，现在可以把最常用的几个键
直接改成功能键，按下去立刻执行。

### 1. 原键替换层（不用触发键）

- 「按键映射」页的层下拉里多了一项 **原键替换（不用触发键）**。它是伪层（Id=0），
  不进 `Settings.Layers`，但编辑方式与普通层完全一致：点键盘上的键 → 选动作 → 保存。
- 生效顺序：`改键` 之前、`普通层` 之后判一次 —— 同一个键在替换层和普通层都配了，
  **替换层赢**（它更具体，不需要任何前置条件）。
- 支持任意动作：发送按键/快捷键组合、文本片段、程序、网址、Qbar 命令、系统功能……
  与层绑定共用同一个执行器（`ExecuteBinding`），所以节流、连发、抬起补吞这些行为
  与层里绑的键一模一样。
- 鼠标键同样可以：左/右/中/侧键 1/侧键 2 都能进替换层（例如中键 → 一组快捷键）。
- `doNothing` 在这里是"废掉这个键"：吞掉按键、不执行任何动作。
- 按设备分开：设备胶囊切到某只键盘/鼠标时，配的替换只属于它；「通用设置」下对所有设备生效；
  设备方案设成「独立」时不再回退通用那一份。
- 「恢复本页默认设置」在替换层下只清空这一层（设备模式下只清这台设备的这一层）。

### 2. 按应用自动启用层：把程序加进去不用背进程名

- 新增 **「选择程序…」**：从资源管理器挑 exe，自动填进程名并加规则。
- 新增 **「点选窗口」**：鼠标变准星，点目标程序的窗口就自动取它的进程名（复用窗口绑定的选择器）。
- 输入框空着点「添加」不再只弹一句提示，而是直接打开选文件对话框 —— 原来那个
  "点了添加没反应"的观感就是从这里来的。

### 3. 顺手修掉的两处

- 设备方案的替换层缓存原来只按"列表长度 + 版本号"判失效，界面里改同一行的动作时长度不变，
  缓存会把旧绑定一直发给引擎（表现为"改了没反应，重启才好"）。改成按内容指纹判失效。
- 英文语言包补齐这一版新增的 29 条文案（含原键替换层、按应用添加程序、设备弹层提示）。

### 验证

- `--selftest`：**3520 项通过，0 失败**（新增「原键替换层」一组 30 余条断言：
  解析优先级、独立方案不回退、`doNothing` 吞键、鼠标键、按设备隔离、存盘往返）。
- `--render`：43 张截图，新增 `keys-replace-layer.png`（层下拉、徽标、计数、提示四处一致）。
- 双 TFM（net7.0-windows / net10.0-windows）0 错误。

## v4.21.0 — 一只键盘一套设置，鼠标键也能改

从这一版起，改键不再"全机通用"：**每只键盘、每只鼠标都能各有一套设置**，也可以把某一份设为
「通用设置」让所有设备共用；鼠标的左/右/中/侧键和键盘键一样能改、能绑、能当发送目标。

### 1. 按设备分别设置

- 新增设备方案 `DeviceProfile`：一台设备（或一组同型号设备）一份，里面有自己的一套改键与
  1~10 层的按键绑定。设备用 `VID_xxxx&PID_yyyy` 标识（鼠标加 `MS:` 前缀），无 VID/PID 时才退回完整设备路径。
- 「通用设置」是方案里特殊的一份：**只有一份**，对每一台设备都生效，包括那些有自己方案的设备
  没覆盖到的键。读设置时会自动把历史上可能写重了的几份合成一份。
- 每份方案还有「继承」开关：`继承`（默认）＝设备的键先看自己、没绑就看通用、再看全局；
  `独立`＝只看自己，改过的设备不会再被通用设置影响（也可以用它让某只键盘"什么都不做"）。
- 改键的解析顺序统一成：全局基础改键（`Device` 为空的那些）→ 通用方案 → 该设备方案；
  设备方案命中就停，独立方案不再回退。
- 顺手修掉一个真 bug：老设置里带 `Device` 字段的基础改键（旧界面能写出来）以前**一律被当成
  "所有键盘"**塞进全局表——换个键盘 Caps 照样是 Esc。现在它们被正确分到对应设备上。
- 读盘时把这些历史 `Device` 值归一（完整设备路径 `\\?\HID#VID_…`、大小写不一的 `vid_…`、
  鼠标的 `ms:` 前缀都会收敛成同一个键）。不归一的话，修好分流之后这些老规则会从
  "到处都生效"悄悄变成"到处都不生效"——那比原来的 bug 更难查。

### 2. 生效范围：全部生效 / 逐台勾选

- 按键映射页右上角新增胶囊「通用设置 / 某只键盘 / 某只鼠标」，点开是设备清单：
  - 点名字＝切过去，之后改的键只属于它（胶囊上会写「正在编辑」）；
  - 每台设备右边一个方框：打勾＝受本软件影响，取消＝**完全不接管这台设备**（连触发键都不响应）；
  - 清单上有「全部生效」：勾上＝忽略逐台勾选，所有设备一律生效。
- 取消某台设备的勾时，若「全部生效」是开着的，会自动把它关掉——否则会出现
  "我取消打勾了却照样生效"的死角。
- 「恢复本页默认设置」现在按设备走：在设备模式下只清这台设备的这一层，不会顺手抹掉通用设置。

### 3. 鼠标按键

- 鼠标左键 / 右键 / 中键 / 侧键 1 / 侧键 2 有了键名（`mouseLeft` … `mouseX2`），
  和键盘键共用同一套改键表、层绑定、触发键判定与宏录制。
- 运行时：Raw Input 同时注册键盘与鼠标（`RIM_TYPEMOUSE`），按 `usButtonFlags` 拆成
  0x01~0x06 的按下/抬起；低级鼠标钩子新增 `MouseButtonEvent`，事件直接交给
  `OnKeyEvent` —— **同一个入口**，所以"鼠标键和键盘键功能一样"不是两套代码各自实现。
- 发键：`InputSender` 补上 `MouseDown`（含 `MOUSEEVENTF_XDOWN` + `mouseData` 处理侧键）、
  `Press`/`ReleaseInput`/`Tap` 都认鼠标键；改键把 Caps 改成"侧键 1"是真的会点下去的。
- 界面：键盘图下面多一排「鼠标 左键 右键 中键 侧键 1 侧键 2」，点一下就和点键帽一样选中，
  已绑定的显示功能名；「自定义按键」的发送目标列表里也多了「鼠标按键」一组。
- 录键窗口装了一条鼠标钩子：改键时直接按一下鼠标侧键就能录进来（**不吞**鼠标事件，
  不然"确定绑定"就点不动了）。选中左/右键时旁边会提醒"改过的键不再用于点击"。

### 4. 设置页的「基础改键」也分设备

- 下拉框列出「所有设备（通用设置）」+ 每一只键盘鼠标；选设备后再点预设，
  规则就落进那台设备的方案里，状态文案会说清是"专属"还是"正在用通用设置"。

### 5. 性能与钩子宿主

- 只有"有规则"的键才去问设备（改键源键、方案里绑过的键；有设备被取消勾选时放宽到所有有规则的键），
  其余按键零开销；问一次最多等 12 ms，且按下时现解析、抬起复用 4 秒内的结果。
- 存在设备方案时不再启用钩子宿主进程，由主进程装钩子——宿主拿不到 Raw Input 的设备信息，
  交过去等于设备维度全失效（日志里会写原因）。

### 验证

- `--selftest`：**3494 项全过**（新增「设备方案」9 组：方案唯一性、生效范围、改键合并、
  鼠标键名与设备 key、层绑定继承、`Normalize`、JSON 存盘往返、`RuleKeyNames`、老 `Device` 值迁移）。
- `--check-remaps`：新增设备方案段（每份方案的生效状态、继承、设备列表、改键与各层绑定）。
- `--render`：47 张正常出图；新增 `keys-device-scope.png`（设备弹层）。
- 英文包补齐新增文案（`en-US.json` 2610 条，含设备/鼠标相关 32 条），英文界面不再中途蹦中文。
- net10 / net7 双目标构建 0 错误。

## v4.20.7 — 暗色下的托盘与 Qbar，以及一次彻底的代码归位

这一版没有新功能。做的是"看不见但一直在拖后腿"的两件事：**配色不再各写各的**、**重复代码归位**。

### 1. 托盘菜单终于跟着主题走

- 现象：深色主题下右键托盘弹出的菜单是**一片亮白**，和主界面像两个程序。
- 原因：菜单用的是一张写死的浅色调色板（变量名还叫 `DarkColorTable`），从来没随主题变过。
- 现在：颜色全部从主题资源 `Brush.*` 取，`ThemeManager.ThemeChanged` 一响就重刷渲染器；
  文字色按"启用/禁用/选中"分别取，边框用主题描边色，圆角与阴影保持系统原生。
- 自检钉住两条：深色底必须比浅色底暗、深色下文字必须比底色亮。

### 2. Qbar 结果行不再"按字号猜颜色"

- 现象：Qbar 结果行的标题/副标题颜色是按字号区间猜的（`>= 13.5` 当标题），
  任何字号微调或系统缩放变化都会让颜色错位。
- 现在：模板里的文字绑定窗口级 `Brush.OverlayText / Secondary / Tertiary`，
  配色由实际面板底色算出来后写进资源字典，模板自动跟；"猜字号"那段整段删掉。

### 3. 代码归位：两个两千行大文件拆开、P/Invoke 收口

- `AppHost`（2068 行）拆成 7 个 partial：生命周期 / 钩子宿主与自愈 / 动作 / 设置 / 窗口 / 同步 / 外壳。
- `HotkeyEngine`（2463 行）拆出钩子回调分发、触发键判定、绑定与层内处理三个 partial，
  主文件回到 996 行。
- 拆分是**纯移动**：用行级多重集比对确认除了 `using`/命名空间/类声明/大括号之外没有任何一行变化。
- P/Invoke 声明从 **175 处 / 30 个文件收敛到 135 处 / 20 个文件**，去掉 41 处逐字重复；
  签名含自定义 struct/delegate 的（13 处）刻意留在原文件，避免搬过去缺类型；
  `SetLastError` / `CharSet` 不一致的（4 处）不合并 —— 那会改行为。

### 4. 文档

- `docs/screenshots` 用本版重新生成（41 张），之前那批还是 11 月 2 日的界面。

### 验证

- `--selftest`：**3402 项全过**（新增托盘主题 2 条）。
- `--render`：41 张正常出图；Qbar 结果行配色与改前一致。
- net10 / net7 双目标构建 0 错误 0 警告；CI 构建 + 自检全绿。

## v4.20.6 — 换密钥不再怕断电

这一版只修一个"概率很低但后果不可逆"的问题，并补上对应的自检。

### 换密钥/开关加密可能把配置永久丢掉

- 现象：改备份密码（或启用/关闭加密）的瞬间断电、蓝屏、被任务管理器强杀，
  重启后**新旧两个密码都打不开配置**，设置界面进入只读保护。
- 原因：`vault.json`（密钥元数据）和 `settings.json`（用该密钥加密的配置）是两个文件，
  没法在一次原子写里同时更新。新密钥先写进 vault.json，旧密文就永远解不开了 ——
  进程内的两段式回滚只能覆盖"写盘抛异常"，覆盖不了"进程直接消失"。
- 现在：改 vault 之前先把**旧 vault.json 内容 + 旧 DPAPI 缓存**落盘到
  `vault.pending.json`；正常结束（Commit / Rollback）会删掉它；
  下次启动在**读设置之前**检查这个文件，并按三条判据自动收尾：
  - 设置已是明文 → 关闭加密已完成 → 收尾；
  - 缓存里的新密钥能解开设置 → 换密钥已完成 → 收尾；
  - 新密钥解不开 → **回滚**到 pending 里的旧密钥，让"旧密钥 + 旧密文"重新一致。
- pending 里不含密码，只有 vault 的公开元数据与 DPAPI 包裹过的缓存（与 `vault.cache` 同级）；
  写不进去时只记 WARN、不阻断操作（退化为原来的行为）。
- 本机密钥本身也解不开设置时不做任何回滚（现场保留），交给既有的只读保护，
  避免"恢复程序把本来还能救的文件改坏"。

### 验证

- 新增 11 条自检：无 pending、关闭已写完、新密钥未生效回滚（vault 逐字还原 + 缓存逐字节还原）、
  新密钥已生效收尾。`--selftest` **3399 项全过**。
- 正常路径（启用 / 改密码 / 关闭）仍走原有两段式，Commit/Rollback 都会清掉 pending。

## v4.20.5 — 输入延迟、取词卡顿与宿主自愈

延续 4.20.4 的稳定性方向，这一版只做三件事：**降低输入延迟、消除取词卡死、让钩子宿主能自愈**。

### 1. Qbar 输入不再逐字符枚举窗口

- 现象：窗口开得多时，在 Qbar 里打字明显发涩，字符要"想一下"才出来。
- 原因：`QbarService.Query` 每敲一个字符都会枚举所有顶层窗口做匹配，
  而枚举要为每个窗口 `OpenProcess` + `QueryFullProcessImageName` 取 exe 名 ——
  几十个窗口就是几十次跨进程查询，且全部在界面线程上同步执行。
- 现在：搜索专用的窗口列表带 700ms 缓存（`WindowService.ZOrderWindowsCached`），
  连打时只在第一下枚举一次；Qbar 每次打开时显式作废缓存，保证第一眼是现场结果。
  真正要**操作**窗口的路径（激活、绑定、贴边、还原）仍然现取，语义不变。

### 2. UIA 取词有硬超时，不再拖死动作队列

- 现象：目标程序无响应（卡住的 Electron、远程桌面里的窗口）时按取词键，
  所有快捷键会一起失灵几秒。
- 原因：UIA 是跨进程 COM 调用，`FocusedElement` / `TryGetCurrentPattern` 会一直等在
  目标进程里；而这条路径跑在**单线程动作队列**上。
- 现在：UIA 调用统一转到一条常驻 STA 工作线程，调用方最多等 600ms；
  超时即返回空串、丢弃结果，并让 UIA 通道冷却 60 秒直接走剪贴板通道。
  UIA 工作线程只建一次，不再每次取词都初始化 COM。

### 3. 钩子宿主：重读节流 + 崩溃后自愈

- **重读节流**：主程序保存设置是 400ms 防抖（在参数框里打字就是每 400ms 写一次文件），
  宿主原先"一有变化就全量 `SettingsStore.Load()`"，等于打字期间每秒跑两三次
  解密 + 反序列化 + 归一化。现在至少间隔 700ms 才重读，连续保存合并成一次。
- **崩溃自愈**：宿主意外退出时，主进程仍会立刻接管钩子（热键没有空窗），
  并在 4 秒后尝试重启宿主；成功则把钩子交还给宿主，失败就永久留在本进程。
  每场会话最多尝试 2 次、两次之间至少隔 5 分钟，避免"宿主一启动就崩"时无限重启。
- **交接安全**：交接期间流量看护与钩子探针都会让路，避免它们抢先重装本进程钩子、
  与刚起来的宿主形成**两个钩子**（历史上"按一下打开两个程序"的事故根因）。
  成功接管后会校验本进程钩子确已停用，异常时写进日志。

### 4. 验证

- `dotnet build`：net10.0-windows / net7.0-windows 均通过，0 个编译错误。
- `--selftest`：**通过 3389 项，失败 0 项**（新增窗口缓存 TTL、UIA 超时冷却等 11 项）。
- 崩溃自愈实测：运行中强杀宿主进程 → 4 秒后新宿主接管，日志确认本进程钩子已停用。
- `--render` 全部页面/浮层正常出图，UI 无回归。

## v4.20.4 — 稳定性修复与 UI 收口

这一版以“别丢用户数据、别让键盘卡住、别让界面误导”为主，不改变既有操作习惯。

### 1. 数据安全（优先修复）

- **设置文件损坏时先从 `settings.json.bak` 恢复**：不再直接拿默认配置覆盖；坏文件另存为带时间戳的 `.broken` 副本，并从备份修好主文件。第一次写回不会再把唯一的好备份覆盖掉。
- **本机密钥读取失败不再生成新密钥**：`local.key` 损坏、DPAPI 暂时不可用或换了 Windows 账户时进入只读保护，保留原密钥文件并明确提示，避免所有密文永久解不开。
- **vault 缓存密钥必须与 `vault.json` 校验值匹配**：改密码后残留的旧 `vault.cache` 会被拒绝并清理，不会再出现“密码正确却打不开”。
- **备份与导出补齐 `Hotstring` 设置**：前缀符号、空格触发展开、全角开关等换机后可恢复；只导出“触发键与层”不再携带 `Layers.Keys`，导入时也不会清空本地按键。
- **使用统计真正进入备份**：生产路径的界面线程快照也会合并 `Usage`，同时把 `Usage` 从“配置指纹”排除，避免每次按键都误判为配置变化。
- 本地备份改为临时文件 + 原子替换；损坏的 `.broken` 只加密、不删除。
- 更新包在真正替换前再次做 SHA-256 校验；重启/更新交接先释放单实例互斥体，避免退出同步未完成时新实例超时退出。
- 退出前先停钩子、暂停引擎并补发抬起，退出同步期间不再响应看不见的热键，也不再把“正常退出”标记提前写入。

### 2. 输入与钩子宿主

- 宿主模式补齐 `ENABLED` / `SUSPEND` 控制消息：托盘暂停、宏录制期间宿主也会真正停止热键。
- 宿主在确认 `SetWindowsHookEx` 成功后才发送 `READY`；失败时主进程立即回退到自己装钩子。
- 宿主消息参数改 Base64 传输，`typeText` 的换行/制表符不再被截断；管道写入统一加锁，避免握手行被并发写坏。
- 宿主补上前台进程监听：按应用叠加层、限定程序的片段在默认宿主模式下也能生效；检测到设备专属基础改键时自动留在主进程，避免设备信息丢失。
- `CaptureMode` 切换会复位触发键/修饰键状态；录制期间漏掉的抬起不再导致层或 Ctrl 粘住。
- 文本注入批处理按实际发送长度推进，跨 32 字符边界的 emoji 不再丢高位代理。
- 表达式求值增加长度和递归深度上限；超深括号/一元运算不再触发 StackOverflow。
- 同前缀片段（如 `;m` 与 `;mail`）在第 33 个字符等长边界、以及前面已有普通文字时都能正确等待更长候选。

### 3. 剪贴板、窗口与 UI

- 剪贴板快照失败时不再继续写入/清空；还原支持序号校验，用户在中转期间复制的新内容不会被旧快照覆盖；位图快照保留文件列表/HTML 等其它格式。
- 无选区按“复制到剪贴板”后收起整行选择，下一次输入不会替换整行。
- Qbar 被 Alt+F4 关闭时清理全局 Esc 拦截；主窗口托盘隐藏后重载配置会真正重建当前页，不再保留旧设置对象。
- 主窗口在 1366×768 / 高缩放小屏上自动夹进当前显示器工作区；按键页最小尺寸使用当前屏幕而不是主屏。
- 提示条（Toast）颜色改回主题资源，浅色主题下不再是黑板；备份页加密状态改为真实文案与主题色。
- 删除宏增加危险确认；搜索面板在结果列表获得焦点后仍支持 Esc/Enter/方向键；长消息对话框可滚动，按钮不会被推出屏幕。
- 侧栏品牌副标题不再被截断，也不再写死“Win11 x64”。
- 自定义按键绑定应用后的冷启动等待移到后台线程，不再阻塞动作队列最长 16 秒。
- 修复 `--dump-bindings` 执行完不退出的问题。

### 4. 验证

- `dotnet build`：net10.0-windows / net7.0-windows 均通过，0 个编译错误。
- `--selftest`：全部通过（新增设置恢复、导出分组、表达式深度、片段候选等用例）。
- `--render` / `--render-diag`：全部页面与浮层正常出图；浅色/深色主题与英文界面完成离屏检查。

## v4.20.3 — 自定义按键不再强制绑定应用；修"用户按住的修饰键被强行松开"

### 1. 自定义按键：绑定应用变成可选

以前 `CustomKeyRunner.Run` 第一件事就是检查 `AppPath`，没绑定就直接报
"自定义按键还没绑定应用"，等于把"不绑应用、任何程序下都生效"的用法堵死了。

现在：

| 绑定应用 | 行为 |
|---|---|
| 绑了 | 先看它在不在运行；没运行就启动，等窗口出来再把键发过去 |
| 没绑 | **不找应用、不启动、不等窗口**，直接把键发给当前前台窗口 —— 任何时候按都生效 |

编辑器里的「绑定应用」已标成（可选），提示语也改成对应的说明；
`IsReady` 只看有没有设置要发送的键。

### 2. 修饰键纠偏：只松"我们自己按下的"

昨晚日志里反复出现：

```
[注入] 发现漏抬起的修饰键 alt / lwin，已补发抬起
```

旧判定是"系统说这个修饰键按着 + 引擎没收到它的真实按下 → 松手"。
问题是：钩子重装、宿主重启时 `_physDown` 会短暂为空，**用户自己正按着的 Ctrl/Alt**
会被误判成"漏抬起"，被强行发一个抬起 —— 正在进行的手势复制（Ctrl+C）当场失效。

现在加了 `InputSender.ShouldAutoRelease`：只有**我们注入按下、且还没抬起**
（`HeldModifiers` 账本里有）的修饰键才允许自动补抬起。
用户自己按住的键永远不会被这段纠偏碰。

### 3. 两个排查用命令行

- `--check-remaps`：只读打印当前的改键规则（基础改键 / 按应用改键 / 层内 remap 动作 / 触发键）；
- `--export-log [文件]`：把加密日志导出成明文，方便反馈问题。

### 核查结论（左 Ctrl → 左 Alt）

用 `--check-remaps` 读了当前配置：

```
基础改键: (空)
按应用改键: (空)
层内 remap 动作: (空)
触发键: capslock → 层1 / tab → 层2 / ralt → 层3
```

**没有任何 Ctrl→Alt 的改键**。昨晚日志里也没有改键动作，只有上面那些修饰键纠偏、
一次 114ms 的钩子回调（vk=0xA2，左 Ctrl）和 19:18 宿主退出 / 19:20 异常重启。

## v4.20.2 — 同步与导出覆盖"全部用户数据"

### 之前的缺口

使用统计存在独立的 `usage.json` 里，不在 `AppSettings` 中：
- 「导出配置」勾了全部组也**不带**它；
- WebDAV 同步 / 本地备份的载荷里也**没有**它。

换台机器恢复后，动作次数、每日统计全部归零。

### 现在的做法

1. **导出**新增一组「使用统计」（默认勾选）；
   导出文件里挂在 `data.Usage` 下，导入时整体恢复。
2. **备份 / 同步载荷**里也加上 `Usage`：
   - 本地备份 `.keyboardenhance` 带上；
   - WebDAV 上传的就是同一份载荷，所以云端也有；
   - 「从备份恢复」时自动读回。

### 覆盖清单（全选时）

按键映射、触发键与层、宏、搜索引擎、启动项与网址、别名替换（含分组/备注/限定程序/前缀）、
外观与行为、**使用统计**、同步与备份设置（加密导出时才含密码）。

### 验证

- `--selftest`：**3353 项全过**
- 新增 4 条用例：导出里有 `Usage`、组清单含 `usage`、导入后统计恢复、
  备份载荷往返后统计仍是 9。

## v4.20.1 — 本地文件全部加密

### 目标

别人拿到数据目录（拷走、翻文件夹、用记事本打开）也看不出用户配置；
本程序自己读起来完全透明，不需要用户输密码。

### 密钥

`keys/local.key`：32 字节随机密钥，用 **Windows DPAPI（当前用户）** 包起来。

- 换一个 Windows 账户读不走；
- 整个目录拷到别的机器解不开；
- 本程序直接读（DPAPI 自动解），不用输密码。

### 加密范围

| 文件 | 形式 |
|---|---|
| `settings.json` / `.bak` | AES-256-GCM（`CLP2:` 前缀）；设了备份密码时沿用原来的 `clpVault` |
| `usage.json` | 密文 |
| `logs/app.log`、`hookhost.log`、`diagnose.log` | 追加式密文（每条记录单独加密） |
| `logs/bindings.txt` 等导出快照 | 密文 |
| `crash-context-*.log` | 密文 |
| `migrated.txt`、`running.flag` | 密文 |

明文只在内存里出现；磁盘上的旧文件在启动时**自动就地加密**（幂等）。

### 配套

- 「打开日志」不再直接打开密文，而是先导出解密副本到临时目录再交给记事本；
- 崩溃快照生成时先解密日志再截取末尾，快照本身也是密文；
- 导出/备份（用户主动导出的文件）保持原有行为：可选密码加密。

### 验证

- `--selftest`：**3349 项全过**，新增 9 条加密用例：
  写盘带密文头、磁盘搜不到明文、能原样读回、旧明文就地转换、追加日志可解、CoreLog 全链路；
- 实机跑两轮后检查数据目录：`settings.json` / `usage.json` / `app.log` 全部是 `CLP2:` 密文，
  全目录搜索 `"Keys"` / `"Snippets"` / `"Layers"` / `"Triggers"` 命中 0。

## v4.20.0 — 分组拖拽有了"贴着鼠标"的卡片和插入位置指示线

### 拖动时能看到什么

拖动分组时：

1. **拖拽卡片**：一个圆角小卡片跟着鼠标走，上面写着正在拖的分组名
   （和拖动别名时的卡片是同一个 `DragChipAdorner`）；
2. **目标行高亮**：鼠标经过的分组会浮起 + 加底色；
3. **插入指示线**：一条横线画在"将要插入的位置"——
   落在目标行上半部分画在行上沿（插到它前面），下半部分画在行下沿（插到它后面）；
   空白处画在列表末尾。

松手后按指示线的位置落位并保存。

### 实现要点

- 卡片位置在 `GiveFeedback` 里更新（`DoDragDrop` 期间是 OLE 的消息循环，
  WPF 的 `DispatcherTimer` 不会走）；
- 指示线用现成的 `InsertLineAdorner`，与别名列表同一套；
- 落位判断用指针在目标行内的相对 Y（`e.GetPosition(container).Y` 对比半高）。

### 验证

- `--selftest`：3340 项全过
- 构建通过；卡片/指示线复用别名列表已在用的两个 Adorner

## v4.19.9 — 分组拖拽：找到"从来没启动"的真正原因

### 根因

分组拖拽的起点一直用 `GroupList.InputHitTest(point)` 来找"按在哪一行"。
在这个带 ScrollViewer 的 ListBox 上，`InputHitTest` 经常只返回 ScrollViewer 本身，
`ContainerFromElement` 自然拿不到 `ListBoxItem` —— `_dragGroupName` 永远是 null，
`OnGroupMouseMove` 第一行就 return，`DoDragDrop` 从来没被调用过。

所以前面几版无论换成 Thumb、鼠标捕获还是 DragDrop，都拖不动：**不是拖放实现的问题，
是"按下时没认出是哪一行"**。

### 修复

改成和别名列表完全一样的写法（那边一直可用）：

```csharp
var item = ItemsControl.ContainerFromElement(GroupList, e.OriginalSource as DependencyObject) as ListBoxItem;
_dragGroupName = (item?.DataContext as GroupRow) is { IsReal: true } row ? row.Group : null;
```

- `DragOver` / `Drop` 也用 `e.OriginalSource` 取目标行（保留坐标兜底）；
- 其余流程不变：超过 8px → `DoDragDrop("clp/group")` → `Reorder` → 保存。

### 验证

- `--selftest`：3340 项全过
- 分组名居中、行内无数字无按钮（上一版已确认）

## v4.19.8 — 分组拖拽改用与别名列表相同的 DragDrop；分组名居中

### 1. 拖拽排序换成"已验证可用"的那套

别名列表的拖拽一直正常（`DragDrop.DoDragDrop` + `AllowDrop` + `Drop`）。
分组这边之前反复用自定义鼠标捕获/Thumb，都不稳。现在两组代码统一：

- `PreviewMouseLeftButtonDown` 记住按在哪一行；
- `PreviewMouseMove` 超过 8px → `DragDrop.DoDragDrop(GroupList, "clp/group", Move)`；
- `DragOver` 接受 `clp/group`，`Drop` 时按目标行计算位置并保存。

### 2. 分组名居中

名称列改成 `TextAlignment=Center` + `HorizontalAlignment=Stretch`，
行内容 `HorizontalContentAlignment=Stretch`，名称在行内水平居中；
文件夹图标仍在最左，作为"这是一个分组"的标记。

### 3. 行内不再有任何数字和按钮

条目数与 `▲▼` 都已移除，排序只靠拖动（右键菜单与 `Alt+↑/↓` 作为备用）。

### 验证

- `--selftest`：3340 项全过
- `--render`：1100×800 确认名称居中、行内无数字无按钮

## v4.19.7 — 分组行去掉数字与按钮；整行拖拽

### 1. 分组行不再显示数量

每行右边的「4 / 1 / 2 …」其实是**条目数**，看起来却像序号，容易被误解成"第一个、第二个"。
现在整行只保留：`≡`（拖动提示）→ 文件夹图标 → 分组名。

### 2. 去掉上移/下移按钮，改回纯拖拽

上一版加的 `▲▼` 按钮已删除。排序只通过拖动完成，另外保留两个**不占界面**的入口
（右键菜单的「上移/下移」和 `Alt+↑/↓`），供鼠标拖动不便时使用。

### 3. 拖拽面覆盖整行

原来的拖动依赖 ListBox 的 `PreviewMouseLeftButtonDown`——
这个事件是**直接事件**，挂在 ListBox 上时，点里面的行根本不会触发（这就是前几版拖不动的根因）。
现在每行铺了一层透明 `Thumb`：

- `Thumb` 自己捕获鼠标，`DragStarted` / `DragCompleted` 一定送达；
- 按在分组名的**任意位置**都能拖，不用找抓手；
- 松手时按指针所在行计算目标位置，只改一次顺序（避免拖动过程中反复重排、顺序乱跳）；
- 按下即选中该分组，单击不拖仍然等于"只看这一组"。

### 4. 顶部眼睛图标移除

别名页顶部那个大图标（看起来像眼睛）已去掉，标题和说明直接占满整行。

### 验证

- `--selftest`：3340 项全过
- `--render`：1100×800 确认分组行无数字、无按钮，标题区无图标
- 说明：本机自动化点击无法送达 WPF 列表项（已用"点分组看选中态"验证过），
  因此拖拽只能由人手确认；顺序计算的纯逻辑已有 3 条自检覆盖。

## v4.19.6 — 别名页头部回到单行；分组排序给出四条通路

### 1. 搜索框不再占满一行，筛选/排序回到同一行

上一版把筛选和排序挪到第二行，搜索框独占一行，反而显得空、也更丑。现在改回单行：

```
全部别名  [🔍 搜索框（自适应，最小 180）]  [ ] 从未使用  [按触发词 ▾ 150]  共 4 条
```

用 Grid 的 `*` 列接管剩余宽度（不是 StackPanel），所以窗口变窄时搜索框收缩到 180 就停，
右侧控件始终完整。设置卡片里的长说明也压成一句「只显示备注（替换内容不显示）」。

### 2. 分组排序：拖拽之外，补三条确定可用的通路

拖拽在部分环境（远程桌面、触摸板、窗口未激活）可能收不到鼠标消息，所以不能只靠它：

| 方式 | 操作 |
|---|---|
| 行内按钮 | 每个分组右侧 `▲` `▼`，点一下上/下移一格（「全部/未分组」不显示） |
| 右键菜单 | 右键分组 → 上移 / 下移 |
| 快捷键 | 选中分组后 `Alt+↑` / `Alt+↓` |
| 拖拽 | 按住分组名上下拖，实时重排（鼠标捕获实现，不再用 DragDrop） |

拖拽实现也从 `DragDrop.DoDragDrop` 换成**鼠标捕获 + 移动即重排**：
不松手就能看到分组跟着走，松手保存顺序。

### 验证

- `--selftest`：3340 项全过
- `--render`：1100×800 渲染确认单行头部、行内箭头只出现在真分组上

## v4.19.5 — 别名页窄窗口布局；修好分组拖拽（原来从没生效）

### 1. 搜索框被挤成一条缝、排序文字显示不全

原来「标题 / 搜索图标+输入框 / 从未使用+排序+计数」全在**同一行**：
窗口一窄，`*` 宽度的搜索框被右侧固定宽度控件挤到几乎没有，而排序下拉只有 96px，
"按触发词" 这种四个字加箭头就放不下。

改成两行：

```
全部别名   [🔍 搜索框（整行，最小 160px）]
           [ ] 从未使用     [排序: 按触发词 ▾ 150px]            共 N 条
```

- 搜索框独占第一行，窄窗口下优先保证它的宽度；
- 筛选、排序、计数放第二行；排序下拉加宽到 150px，文字完整显示；
- 标题与搜索框顶部对齐。

### 2. 分组拖拽"从来没生效"

事件挂在 `GroupList` 上，所以 `sender` 是 ListBox 本身 ——
`(sender as FrameworkElement)?.DataContext as GroupRow` **永远是 null**，
`_groupDragRow` 一直是空，`OnGroupMouseMove` 直接返回，拖动自然一动不动。

现在改为按坐标命中行（`FindGroupRowAt`），按住分组名拖动超过 6px 即开始拖拽，
松开后按目标位置重排并保存（沿用上一版的 `SnippetGroupOps.Reorder`）。

### 验证

- `--selftest`：3340 项全过
- `--render`：1100×800 与 1500×900 两种窗口宽度各渲染一次，确认搜索框宽度、
  排序文字完整、标题对齐

## v4.19.4 — 分组只保留拖拽排序；修「导出」被裁；列表彻底只显示备注

### 1. 分组排序：去掉下拉框，只保留拖拽

上一版加了「按名称 / 按条目数 / 自定义」下拉，实际用起来：框太窄、文字显示不全，
而且三种模式反而让人犹豫。现在**只保留拖动排序**：

- 没拖过 → 按名称排；
- 拖过 → 按保存的顺序（`SnippetGroupOrder`）；
- 副标题改成「点一下筛选；拖动可排序」，并自动换行。

### 2. 「导出」按钮文字被遮掉一半

分组卡片底部三个按钮（重命名 / 删除 / 导出）原来是横向 StackPanel + 固定内边距，
总宽度超过卡片内宽，最后一个「导出」被卡片边缘裁掉半个字。

改成**三等分 UniformGrid**，每个按钮各占 1/3 宽、字号 12、内边距 4,5 —— 三个都完整显示。

### 3. 列表只显示备注，不显示替换内容

上一版还留着"眼睛"按钮，且老配置里 `ShowTextInList=true` 时会显示正文。
这次直接**去掉眼睛按钮**：

- 正文列永远只显示备注；没备注显示「（无备注）」；
- 替换内容不再有任何入口出现在列表里；
- `ShowTextInList` 一律强制为 false（仅为兼容旧配置保留字段）。

### 验证

- `--selftest`：3340 项全过
- `--render`：确认分组下拉已移除、三个按钮完整、列表只显示备注

## v4.19.3 — 别名列表显示备注；分组支持多种排序 + 拖拽自定义顺序

### 1. 列表正文列 = 备注

「显示别名替换为」这一列改成显示**备注**（备注就是这条别名的"名字"）：

- 有备注 → 直接显示备注；
- 没备注 → 显示「（无备注）」，提示可以补一条；
- 替换内容默认不显示；右上角眼睛按钮可临时切换成真实内容。

老配置（4.19.2 之前默认"显示内容"）会**一次性**切到"显示备注"；
之后用户自己再切回"显示内容"不会被覆盖（`ListModeMigrated` 标记）。

### 2. 分组支持排序与拖拽

分组面板新增排序下拉，三种方式：

| 方式 | 说明 |
|---|---|
| 按名称 | 默认，按当前语言的字典序 |
| 按条目数 | 条目多的排前面，同数量按名称 |
| 自定义（拖动） | 手动拖出来的顺序，持久保存 |

- **拖动分组行**即可调整位置，松手后自动切到「自定义」并保存；
- 顺序存在 `Global.SnippetGroupOrder`，重启后保留；
- 「全部 / 未分组」固定在首尾，不参与排序；
- 拖拽排序的纯逻辑抽成 `SnippetGroupOps.Reorder`，便于自检（新增 3 条用例）。

### 验证

- `--selftest`：**3340 项全过**
- `--render`：按名称 / 按条目数 / 自定义 三种分组顺序各渲染一次；备注列、下拉宽度、副标题换行都已核对

## v4.19.2 — 别名列表左侧改回"当前前缀符号"，正文显示备注

### 改动

| 位置 | 4.19.1 | 4.19.2 |
|---|---|---|
| 每行最左小方块 | 便签图标（表示有没有备注） | **当前前缀符号**（`;`、`/` 等） |
| 正文列 | 固定 `●●●●●●` 打码 | **备注**；没写备注的才打码 |

- 前缀符号直接取当前设置；改「前缀符号」时列表会刷新，方块里的符号**跟着一起变**
  （前缀清空时显示一个中点，避免空白方块）；
- 悬停方块显示「当前前缀符号」；
- 备注仍然不占额外位置：有备注就显示在正文列，鼠标不用悬停也能看到；
- 没备注的条目仍然不暴露替换内容，显示 `●●●●●●`；点右上角眼睛可临时看原文。

### 验证

- `--selftest`：3337 项全过
- `--render`：分别用前缀 `;` 和 `/` 各渲染一次，确认方块符号跟着变、备注正确显示

## v4.19.1 — 别名列表：备注挪到图标、正文默认打码

### 需求

「全部别名」列表里，每一条前面要有一个**图标表示备注**；而"替换成什么"
那一列要**默认隐藏**，用星号/实心圆点代替。之前只做了个眼睛开关，默认仍是明文。

### 改动

1. **每行最左加"便签"图标**（矢量绘制，不依赖字体）：
   - 有备注 → 主色（蓝）；没备注 → 灰色；
   - 鼠标悬停显示备注全文（没备注时提示"点这个图标可以直接写备注"）；
   - 点一下图标 → 选中该条并把光标送到备注框，可直接补写。
2. **替换内容默认打码**：固定 6 个实心圆点 `●●●●●●`，既不显示原文、也不泄漏长度；
   点右上角眼睛按钮可临时显示真实内容；内容为空时显示「（空）」而不是一排点。
3. 备注不再占用正文那一列；移除了「列表优先显示备注」勾选（备注已在图标上），
   并把「列表显示」区域改成一句说明。

### 验证

- `--selftest`：3337 项全过
- `--render`：深色/浅色各渲染一次，确认图标配色、打码、悬停内容都正确

## v4.19.0 — 全盘 bug 审计：6 个真问题

对这轮改动做了一次定向审计（输入链 / 剪贴板 / 界面生命周期 / 存储），
修掉 6 个能明确推出错误行为的缺陷。

### 1. 钩子宿主的动作消息会被静默丢弃（高）

`HookHost` 里显示消息（KEY/TRIG）和动作消息（ACT）共用一个 **512 条有界队列**。
主程序卡顿（渲染页面 / 同步 / GC）导致队列满时，`Enqueue` 对"不可丢"的 ACT
**直接 return** —— 用户按下的热键就这么没了，日志里只有显示流水断档。

现在 ACT 走独立无界队列，写线程**优先**发 ACT；显示消息继续有界丢弃。

### 2. 改键账本不认"同族键码"，会漏结账（高）

驱动 / 远程桌面偶尔"按下报 0xA2（左 Ctrl）、抬起报 0x11（通用 Ctrl）"。
账本按精确 vk 记录，抬起找不到 → 目标修饰键永远不松；而看门狗又因为
`_physDown` 里还留着 0xA2 而不敢兜底。

现在按同族码匹配（0xA2/0xA3/0x11、0xA4/0xA5/0x12、0xA0/0xA1/0x10、0x5B/0x5C），
并把同族残留的物理按下一并清掉。

### 3. 层绑定缓存可能沿用旧绑定（中）

缓存只按"List 实例 + 条数"判断失效，而"恢复本页默认"是**清空后原地重填**，
条数相同就命中旧缓存 —— 出现"界面显示默认动作、键盘还执行旧动作"。

新增 `Global.BindingsVersion`，保存设置时自增；缓存同时比较版本号。

### 4. 片段展开后残留字符（中）

`ObserveSnippet` 命中后只设了一个**从没人读**的 `_snippetSpaceSwallowed`，
那个空格照样送进前台；而 `ExpandSnippet` 按触发词长度回删，
于是会把空格连同触发词最后一个字母一起删掉，留下残字（例如 `;`）。

现在 `ObserveSnippet` 返回"是否消费"，命中时吞掉空格按下与抬起。

### 5. 层内修饰键的抬起会漏给前台（中）

`UpdateModifierState` 在按键处理链最前面执行，抬起时先把 `_swallowedUp` 删掉，
后面 `OnKeyUpInLayer` 查不到 → 返回 false → 前台收到一个"从没按下过的抬起"。
游戏 / 远程桌面会判定输入异常。

删掉那次提前删除，让抬起由层内/层外分支原子地消费。

### 6. Raw Input 兜底的"钩子恢复"分支永远不会执行（中）

`ShouldUseRawFallback` 在"钩子计数变了"时返回 false，而 `FeedFromRaw`
把这个 false 当成"不该用兜底"直接早退 —— 后面"钩子回来了，交还给它"的
代码成了死分支：`RawFallbackActive` 一直为 true、静默锚点停在旧时刻，
钩子恢复后可能两边同时喂键。

把 `hookJustMoved` 的处理挪到判断之前，恢复时刷新锚点并关闭兜底。

### 顺手加固

- `AppHost` 自动识别别名前缀时，配置里 `Hotstring: null` 会 NRE —— 已加兜底实例。

### 验证

- `--selftest`：**3337 项全过**，连跑 3 次 0 失败
- 新增 13 条回归用例：同族键码结账、层缓存版本、空格吞键、层内修饰键抬起、Raw 兜底恢复
- `--render`：41 张图正常

## v4.18.14 — 星与字母真正对齐（矢量星 + 显式居中）

### 问题

4.18.12 之后星和字母仍不在同一条中线上，倍数越大越明显。

两个原因：

1. **星是文字字形**（`★`，`TextBlock`）：字形在行盒里偏上，字号一大，
   与旁边小字并排就"星高字低"；
2. **字母的 TextBlock 默认 `VerticalAlignment=Stretch`**：放进横向 `StackPanel`
   会被拉高到星的高度，而文字从盒子顶部开始排 —— 字自然不在中间。

### 改法

- 星改成**矢量五角星**（`StreamGeometry` 按像素尺寸生成），`Stretch=None`，
  它的包围盒就是图形本身，`VerticalAlignment=Center` 对的是真正的几何中心；
- 键名 `TextBlock` 显式 `VerticalAlignment=Center`；
- 中间试过"把整行塞进一行字高的容器"，结果星被裁成扁片（`Uniform` 缩放 + 裁剪），
  已回退，改为不限制高度、让星自然上下对称溢出。

### 实测

在渲染图上取色测量（2.5 倍、Caps 键）：

- 键填充区：x 576–719（中心 647.5），y 993–1046（中心 1019.5）
- 星+字母墨迹：x 614–680（中心 647），y 1026–1058（中心 1042）
- **水平偏差 0.5px，垂直偏差 0.5px**（四舍五入误差内）

### 验证

- `--selftest`：3323 项全过
- `--render`：1.5 与 2.5 两种倍数各渲染一次并逐像素核对

## v4.18.13 — 自检的剪贴板断言不再随机报假失败

### 问题

装完 4.18.12 跑自检，偶尔出现 `[FAIL] 文本内容能被还原 → 期望 原始文字A，实际 （空）`。
三次里有一次，重跑又过 —— 典型的**环境噪声**，不是还原逻辑坏了。

原因：剪贴板是全系统共享的，机器上的剪贴板管理器/输入法会在还原的瞬间把内容换掉或占住。

### 改法

那条断言补上和位图断言一样的容错：

1. 还原后先重试读取；
2. 仍读不到时，比较**剪贴板序号**是否变化、以及是否有窗口正占用剪贴板；
3. 被外部改动/占用 → 记「（环境限制）剪贴板被别的程序占用/改写，跳过文本还原验证」；
   否则才判定为失败。

### 验证

- 连续 4 次自检：**全部通过**（其中一次有 2 项环境跳过，属预期）

## v4.18.12 — 星与字母变成一个整体，居中不再偏下

### 问题

把「触发键星标大小」拉到最大（2.5 倍）时，字母看起来**偏下**。

原因：之前用 `TextBlock.Inlines` 的 `Run` 内联写法，星和字母在同一条文本行里。
星的字号一大，整行行高被星撑高，而字母是按**基线**排的 —— 行高越高，
字母就越靠下。倍数越大，偏移越明显。

### 改法

星和字母不再挤在同一行文本里，而是一个**横向 StackPanel**：

- 两个独立 `TextBlock`（★ 和键名），各自 `VerticalAlignment = Center`；
- 横向再 `HorizontalAlignment = Center`，整行在键帽里垂直居中；
- 星的颜色取自键名自己的 `Foreground`，所以永远同色。

这样无论倍数 1.0 还是 2.5，两者的**中线始终重合**，看上去就是"★ 键名"一整块，
上下左右都在键帽正中。

### 验证

- `--selftest`：3323 项全过
- `--render`：1.5 与 2.5 两种倍数各渲染一次，逐格对照确认居中

## v4.18.11 — 「触发键星标大小」做成设置项

### 问题

上一版我说"把 1.5 调到 1.8 就行"，但那是个**写死在代码里的常量**
（`KeysView.Layers.cs` 里的 `fontSize * 1.5`），设置页当然找不到 —— 是我表述有问题。

### 改动

设置 → 外观 → 新增「**触发键星标大小**」滑块：

- 范围 **1.0 ~ 2.5 倍**，步进 0.1，默认 1.5；
- 副标题实时显示「当前 1.5 倍（默认 1.5 倍，改完立即生效）」；
- 拖动时**键盘页立刻重画**（`MainWindow.RefreshCachedKeysPage()`），不用切页看效果；
- 存在配置项 `Global.TriggerStarScale`，重启后保留。

### 验证

- `--selftest`：3323 项全过
- `--render`：用 `TriggerStarScale = 2.2` 渲染一次，星明显变大（对照 1.5 的同页截图）；
  设置页截图确认滑块与文案都在

## v4.18.10 — 五角星回到字母前面，同色、大一号

### 改动

| 项目 | v4.18.9 | v4.18.10 |
|---|---|---|
| 位置 | 键帽右上角独立叠加 | **回到键名前面**（`★ Caps`） |
| 颜色 | 金色（独立资源） | 不设颜色，**继承字母的 Foreground** —— 和字母永远同色 |
| 字号 | 固定 14px | 键名字号 × 1.5（已绑定键 6.5 → 约 10；未绑定键 12 → 18） |
| 图例 | 金色 ★ | 普通文字色的 ★ |

实现上用 `TextBlock.Inlines` 里的 `Run` 单独给星号字号，颜色不写死，
所以深色主题下和白字同色、浅色主题下也跟着键帽文字走，不会出现"奇怪的颜色"。

同时删掉只服务于金色星的 `Brush.TriggerStar`（两套主题都已无引用）。

### 验证

- `--selftest`：3323 项全过
- `--render`：深色/浅色各渲染一次，星在字母前、同色、明显大一号

## v4.18.9 — 触发键恢复原样，五角星放大

### 结论：换色这条路走不通，回到"原样 + 更大的星"

橙、紫两版都被否掉了 —— 整块换色无论选什么色，都会让这一格在整页键帽里
显得"被特别对待"，和周围不协调。用户要的是**原来的观感 + 能看清的标记**。

### 改动

1. 触发键**恢复原来的画法**：和已绑定键一样的深蓝实心 + 白字，不再换色；
2. 五角星从"键名前面加 ★"（字号 6.5，跟着一起缩）改成**右上角独立叠加**：
   - 字号 **14px**、加粗、金色（夜间 `#FFD166` / 白天 `#E0A100`）；
   - 不占键帽内部排版，所以键名/功能名不会被挤；
   - `IsHitTestVisible = false`，不影响点击编辑。
3. 键盘下方图例的第三项改成「★ 触发键」（金色星号），和键帽上的标记一致；
4. 删掉不再使用的 `Color/Brush.TriggerKey*`，新增 `Brush.TriggerStar`。

### 验证

- `--selftest`：3323 项全过
- `--render`：深色/浅色各渲染一次，确认星在右上角、不遮挡文字

## v4.18.8 — 触发键换成紫罗兰（和主色同一冷色家族）

### 为什么换

橙色虽然醒目，但在整页冷色（深蓝灰背景 + 蓝键）里太跳，用户反馈"丑、突兀"。
这次换成**紫罗兰** `#7C5CFF`：

- 它和主色蓝 `#5B93FF` 同属冷色系、亮度接近（相对亮度 0.30 ↔ 0.31），并排不打架；
- 它本来就是品牌渐变里的第二个颜色（`#5B93FF → #8B6CFF → #3EE0F0`），不算新面孔；
- 保持"一整块实心 + 同色系描边 + 与已绑定键同一个文字色"的结构，只换色相。

| | 夜间 | 白天 |
|---|---|---|
| 触发键 | `#7C5CFF` / 描边 `#9A80FF` | `#6D4AE0` / 描边 `#5B3BC7` |

### 关于"不要太显眼"

它和"已绑定"的蓝是**同等视觉重量**（同样实心、同样亮度），所以不会像橙色那样抢眼；
但因为色相不同，扫一眼就能区分"这一格是触发键"。键盘下方图例同步变成紫色。

### 验证

- `--selftest`：3322 项全过
- `--render`：深色/浅色各渲染一次

## v4.18.7 — 触发键改成"一整块实心色"，和已绑定键同一套画法

### 问题

v4.18.6 的触发键是"深橙底 + 亮橙框 + 浅橙字"三种橙凑在一起，
而旁边的已绑定键是**一整块实心蓝 + 同色系描边 + 白字** ——
放在一起就是"别人的键是一块色，这个键是被框起来的"，风格不统一。

### 改法

触发键改为**和已绑定键完全相同的结构**，只换色相：

| | 已绑定键 | 触发键（现在） |
|---|---|---|
| 底 | 实心 `#5B93FF`（夜间） | 实心 `#E08A2E`（夜间，亮度对齐） |
| 描边 | `#79A7FF`（同色系、略亮） | `#F2A34D`（同色系、略亮） |
| 文字 | `Brush.Surface`（白） | `Brush.Surface`（白，**同一个资源**） |

浅色主题同理：`#2B6CF6` / `#1F5BE0` 对应 `#D9701A` / `#B85C10`。

也就是说：**底色就是饱和度足够的橙，描边只在橙色内部差一点点，文字和
已绑定键用同一个 Brush** —— 不会再出现"深框 + 淡内容"的观感。

顺带删掉了 `Color.TriggerKeyText` / `Brush.TriggerKeyText` 两个只服务于旧方案、
现已无引用的资源。

### 验证

- `--selftest`：3323 项全过
- `--render`：深色/浅色各渲染一次，触发键与已绑定键并排对比观感一致

## v4.18.6 — 触发键改用整块橙色（去掉 ★），顺带修好截图还原

### 1. 触发键不再加 ★

原来是在键名前加一个五角星：键名本来就缩小到 6.5px，星号挤在里面几乎看不见，
而且"★"这个符号跟按键功能没有直观联系。

现在改成**整块换色**：

| 状态 | 白天（浅色） | 夜间（深色） |
|---|---|---|
| 触发键 | 浅杏底 `#FFE7CC` + 橙描边 `#F08A24` + 深橙字 `#9A4B00` | 深琥珀底 `#3E2A12` + 橙描边 `#E08C2E` + 亮橙字 `#FFC078` |
| 已绑定 | 深蓝实心 + 白字 | 深蓝实心 + 白字 |
| 未绑定 | 浅蓝底 + 灰蓝字 | 浅蓝底 + 灰蓝字 |

细节：

- 颜色走主题资源（`Brush.TriggerKey` / `TriggerKeyBorder` / `TriggerKeyText`），
  跟随深浅色主题自动切换；
- 已绑定的触发键，键帽第一行直接写「触发键」三个字（原来那行是功能分类），
  比星号明确；
- 键盘下方图例新增橙色的「触发键」一项；
- 悬停提示改成「Caps = 本层触发键 / 长按进入这一层；短按执行短按动作」，不再带 ★。

### 2. 截图还原：位图快照改成"物化像素"

自检里"图片不会被中转文字顶掉"偶发失败，追下去是**真 bug**：

剪贴板里的位图是**延迟渲染**的 —— 只按格式名/裸 DIB 流存一份，原属主一释放，
写回去就变成"格式还在、内容是空的"。表现就是：复制一段文字后，之前的截图回不来了。

修法：抓取时就把位图拷成 `BitmapSource` 并 `Freeze()`，还原时用
`SetDataObject` 一起写回（位图 + 文字）。连续 6 次自检 0 失败。

顺带把两条剪贴板断言改成**环境容错**：剪贴板被别的程序占用/改写时按"环境限制"跳过，
不再随机报假失败（这是之前自检偶发失败的原因之一）。

### 验证

- `--selftest`：3323 项全过，**连跑 6 次 0 失败**
- `--render`：41 张图；深色/浅色各渲染一次 keys.png 确认配色

## v4.18.5 — 场景模板改成"点了就地展开"（不再弹窗）

### 问题

v4.18.4 用确认框来预览模板，用户反馈"点了没反应"——弹窗会被别的窗口挡住、
也可能根本没弹（焦点/前台锁定），总之看不见。

### 改法

点模板按钮后，**在按钮下方就地展开一块预览面板**（不弹窗、不依赖焦点）：

```
场景模板：窗口管理
将加入 4 项：
· 按住 基础层 再按 Left  → 贴左半屏
· 按住 基础层 再按 Right → 贴右半屏
· 按住 基础层 再按 UP    → 最大化 / 还原
· 按住 基础层 再按 Down  → 最小化窗口

已有、会跳过 2 项：
· 按住 基础层 再按 W  → 关闭窗口
· 按住 基础层 再按 Tab → 同程序下一个窗口

[ 添加这 4 项 ]  [ 不用了 ]
```

- 「添加这 N 项」才会真正写入，「不用了」收起不改任何东西；
- 一项都加不进去时，按钮变灰并写明"没有可添加的内容"；
- 面板是页内元素，滚动到哪都能看见，也方便截图/讲解。

### 验证

- `--selftest`：3323 项全过
- `--render`：41 张图（新增 `settings-pack.png`，就是上面那块预览的实际渲染结果）

## v4.18.4 — 场景模板：点之前告诉你会改什么

### 问题

「场景模板」三个按钮（Vim 导航 / 窗口管理 / 剪贴板效率）点下去只弹一句
"已添加 N 项（跳过 M 项）"，用户根本不知道刚才改了什么，也分不清这三个模板到底干嘛。

### 改动

1. 模板区多一行**一句话说明**：
   *Vim 导航 = 把 Caps 改成 Esc + 按住 Caps 用 h/j/k/l 移动光标；窗口管理 = 按住 Caps 用方向键贴边；剪贴板效率 = 按住 Caps 用 V/P/Y。*
2. 点模板先弹**预览确认**，逐条列出会发生什么，例如：

   ```
   「窗口管理」将加入 6 项：
   · 按住 基础层 再按 left → 窗口贴左
   · 按住 基础层 再按 right → 窗口贴右
   ...
   已存在、会跳过 0 项。

   只添加缺失项，不会改动你已有的设置。
   ```

   确认后才真正写入；如果一项都加不进去，直接提示"你都已经有了"，不再让人以为点了没反应。

### 验证

- `--selftest`：3320 项全过
- `--render`：40 张图正常；设置页截图确认模板区文案、预览入口都在

## v4.18.3 — 「Qbar 搜索」恢复全部引擎

### 问题

「按键映射」里选功能时，`Qbar 搜索` 分类只有 11 个常用引擎（百度/知乎/B站/Google…），
面板里能用的其它引擎在这里选不到。

### 原因与纠正

v4.15 时我把这个列表砍到 11 个，理由是"动作总数逼近 600 会让键盘页布局卡死
（渲染实测 medium 档挂住）"。**那个判断是错的**：后来查明卡死是
**粘键巡检定时器**在无人值守的渲染里空转造成的，与动作条数无关
（定时器现在在 `--render` / `--selftest` / `--diag` 下不启动）。

这一版把全部引擎注册回来：

- `Qbar 搜索` 分类现在列出**所有**已配置的搜索引擎（当前 300+ 条）；
- 动作下拉自带搜索框，输入 `bili` / `gh` 即可过滤，不会"翻不到"；
- 「Qbar 快速启动」的参数方式仍然保留（适合只记关键字、不想翻列表的场景）。

### 验证

- `--selftest`：**3323 项全过**（"引擎动作覆盖全部引擎" 断言：动作数 == 引擎数）
- `--render`：40 张图 **20 秒**出完，`keys.png` 正常（与改动前同样的耗时，没有变慢）
- 启动到窗口出现：**1.16 秒**（与 4.18.2 一致）

## v4.18.2 — 「双击动作」不再看起来像和大写键冲突

### 问题

设置页同时有两处提到"双击大写键"：

- 上面：「快速双击 Caps 打开搜索面板」开关；
- 下面：「双击动作」里下拉框默认显示 `大写键` + `不绑定`。

用户看到的就是"这里说双击大写键打开 Qbar，那里又说双击大写键不绑定，到底听谁的"。

**实际情况**：下面那两行是**编辑器**（选键 + 选动作 + 添加），默认选中项不是已有规则；
真正的规则列表在它下面，默认是空的。而且大写键是**触发键**，它的双击由触发键
自己的 `DoubleTapAction` 处理，就算在「双击动作」里加一条也永远不会触发。

### 改动

1. 标题改成「双击动作（普通键）」，并补一行说明：
   *触发键（大写键 / Tab / 右 Alt）的双击在「触发键与层」页或上面的开关里设置，不在这里配。*
2. 两个下拉改成占位项「选择按键…」「选择动作…」，**不再预选**；
   「添加」按钮在两项都选好之前是灰的。
3. 列表为空时显示「还没有添加双击动作。」
4. 如果真的选了触发键去添加，直接提示：
   *「大写键」是触发键，它的双击在「触发键与层」页设置，这里配了也不会触发*（并且不加进去）。

### 验证

- `--selftest`：3036 项全过
- `--render`：40 张图正常（改的时候顺手修掉一行重复的 XAML，它会让设置页在渲染时抛
  `XamlParseException` —— 这是本轮自己引入又自己抓到的）
- 设置页截图确认：标题、两行说明、占位项、灰掉的「添加」、空状态都对

## v4.18.1 — 去掉启动弹窗；`--trace` 在宿主模式下也能用

### 1. 启动时不再弹"要不要清除改键"

v4.18.0 加过一次"启动检测到修饰键改键就问一句"，实际体验是**每次开软件都被打扰**。
这一版删掉整个启动弹窗（连同只为此存在的设置项 `RemapReviewDone`）。

保留的两处提醒都是**被动、不打扰**的：

- 点「Ctrl ↔ Alt」这类预设按钮时，弹一次确认（只有真的要开才弹）；
- 设置页「基础改键」区域变黄字、托盘悬停显示当前生效的改键。

### 2. `--trace` 在宿主模式下没有输出（诊断修复）

钩子跑在宿主进程里，而 `--trace` 只设了主进程的开关 —— 用户按文档开 `--trace`，
日志里一条"钩子收到"都没有。现在主进程把开关通过环境变量传给宿主，
宿主的每一行按键记录都会带上 `extra=` 与 `自己发的=`，排查"谁注入了什么"非常直接。

### 验证

- `--selftest`：3034 项全过
- 真机验证：`--trace` 下能看到 `钩子收到 vk=0xA2 ... extra=0x0 自己发的=False`
- `i18n check`：缺译文 0 条

## v4.18.0 — 防"改键回声"，以及"我没设过却生效"的根因

### 1. 连按三次 Ctrl → 冒出 Ctrl+C 和四次 Alt（改键回声循环）

复现出来了：开 `Ctrl↔Alt` 之后，3 次 Ctrl 会产生 **6~8 次注入**、并且偶尔多出一组
Ctrl 组合。根因是**回声**：

- 我们注入的键带 `InjectionTag`，正常会被自己的钩子忽略；
- 但机器上其它输入工具（手势 / 剪贴板增强 / 宏工具）会把我们注入的事件**复制一份再发**，
  复制时 `dwExtraInfo` 丢了 —— 在我们看来就是"用户真的按下了 Alt"；
- 于是 `Alt→Ctrl` 再触发一次，`Ctrl→Alt` 再触发一次……形成闭环。

修法两道：

1. **回声识别**：记下"每个键最近一次由我们注入的时刻"，30 ms 内的同一个键一律不参与改键；
2. **循环熔断**：200 ms 内同一个键被改键处理超过 20 次（正常手速不可能），
   立即暂停改键 2 秒、松开账本里的目标键，并记
   `[改键] 检测到疑似回声循环（键 Alt 200ms 内 23 次），暂停改键 2 秒`。

真机复测：开 `Ctrl↔Alt`，连按 3 次 Ctrl → **恰好 3 组 Alt（6 次注入），没有回环**。

### 2. "我从没设置过 Ctrl↔Alt"

配置里确实有 `lctrl→lalt`、`lalt→lctrl`（注释 `ctrlAlt`），来源是设置页的
「Ctrl ↔ Alt（左）」预设 —— 那个按钮**点一下就立刻全局生效**，没有任何确认，
而这些按钮在设置页上排成一排，非常容易点错。

这一版加了三道闸：

| 位置 | 现在的行为 |
|---|---|
| 设置页预设按钮 | 涉及修饰键的预设要**二次确认**，并写明"Ctrl+C 会变成 Alt+C" |
| 启动时（一次性） | 检测到修饰键改键 → 弹窗「保留 / 立即清除」，点清除立刻恢复 |
| 常驻提示 | 设置页该区域变黄字；托盘悬停显示"改键生效：Ctrl→Alt、Alt→Ctrl" |

### 3. 修饰键账本（从"事后补救"变成"事前记账"）

`InputSender` 现在记录"我们发过按下、还没发抬起"的修饰键：

- 任何异常 / 暂停 / 退出 / 钩子交接时**按账本**统一松开（比按物理状态猜准得多）；
- 10 秒看门狗：账本里躺太久且最近没有注入 → 判定漏抬起，补发并记日志；
- 正在播放宏时跳过（宏可以合法按住修饰键很久）。

### 4. 回调连续异常自动恢复

钩子回调连续 3 次抛异常（10 秒窗口内）→ 后台执行一次状态恢复：复位层状态、
松开改键目标键、松修饰键账本、松一切。异常不再累积成"键盘半瘫"。

### 5. 钩子生命周期补漏

- `RestartHook` 前先复位状态（旧钩子漏收的抬起不会留到新钩子里）；
- 钩子宿主退出、主进程接管前，先做一次全量松开；
- `--dump-bindings` 增加"双击动作"与"基础改键"两段，排查这类问题不用再猜。

### 验证

- `--selftest`：**3036 项全过**（新增 8 条：预设启用/取消状态、回声识别、回声不参与改键等）
- 真机回声对照实验（同一台机器、同一份最小配置）：
  - 开改键：3 次 Ctrl → 6 次注入（3 组 Alt），无回环
  - 不开改键：3 次 Ctrl → 0 次注入
- `i18n check`：缺译文 0 条

## v4.17.0 — 基础改键的三处硬伤（Ctrl↔Alt 粘连、善后失效、日志被写坏）

这一版针对一份详细缺陷报告逐条修。核心是：**只要 `lalt` 是某条改键的源键，
任何"补发的抬起"都会被改键分支吞掉并改写成别的键** —— 现场自愈每 5 秒重试一次、
连续 2393 次、持续 3 小时 20 分，全部无效。

### 1. 善后补发的抬起改成"带标记注入"（BUG-2 / BUG-3）

`InputSafety.ReleaseKey / ReleaseModifiers / ReleaseMouseButtons` 以前用裸
`keybd_event`（`dwExtraInfo = 0`）。这种事件在我们自己的钩子看来就是**用户真实按键**，
于是走进 `TryApplyRemap` 的 up 分支被吞掉、改写成目标键的抬起 —— 系统里的 Alt 永远清不掉。

现在一律走 `InputSender.KeyUp`（带 `InjectionTag`）：钩子按"注入"直接放行，
改键/层逻辑都碰不到它。鼠标键同理（新增 `InputSender.MouseUp`）。

### 2. 改键的抬起不再走动作队列，也不再吞"孤儿抬起"（BUG-1 / BUG-2）

- `KeyDown` / `KeyUp` 改**同步直发**：以前排进 `ActionQueue`，前面压着启动程序、
  输入长文本、宏播放，实测抬起晚了 **924ms**（这期间每个按键都带 Alt）。
  现场实测现在是 **2–7ms**。
- 没有账本的"孤儿抬起"**一律放行**（以前会被按改键表再吞一次）。放行一次 up
  不产生任何输入，只是把状态清干净。
- 新增 `ReleaseStaleRemaps()`：账本里超过 2 秒、且源键已松开（或钩子已不在跑）
  的目标键直接补发抬起，并记 `[注入] 改键抬起超时兜底`。
- 钩子宿主退出、`RestartHook`、`Dispose`、暂停/挂起、配置重载都会先松开账本里的目标键。

### 3. 日志跨进程写锁（BUG-4）

主进程与钩子宿主同写 `app.log`，没有锁时两边的缓冲会**交错成半行**。
现场最关键的那一行正好被写坏（`[注入] la2026-11-04 15:07:05 ...`），
这一轮排查因此多花了不少时间。

现在写入包在会话级命名互斥体 `InputPlus.AppLog.Write` 里（拿不到就跳过这一批，
绝不拖慢按键）；`[注入]` 行还带自增序号（`[注入#123]`），交错时也能排出先后。

### 4. 粘键巡检改成"整机空闲"判据

以前用"引擎多久没收到按键"判断，鼠标拖动 20 秒就会被当成空闲，把用户正按着的
鼠标键强行松开。现在用 `GetLastInputInfo`：**整机 30 秒零输入**才判定为粘键。
阈值可用 `CLP_HEAL_IDLE_MS` 覆盖（诊断用）。日志也从"每 5 秒一条"改成 60 秒最多一条。

### 5. 改键可见化（BUG-6）

- 托盘悬停提示会写出生效的改键：`改键生效：Ctrl→Alt、Alt→Ctrl`；
- 设置页「基础改键」在涉及修饰键时变黄色并提示：
  「开了 Ctrl→Alt 之后，Ctrl+C 在前台程序看来就是 Alt+C。不需要就点「清除」。」

### 6. 顺手修的

- 托盘菜单里「别名替换」那一项的文字被错写成「窗口绑定（按键映射页）」；
- `--dump-bindings` 现在会打印 `基础改键` 清单（排查这类问题必须先看到它）。

### 验证

- `--selftest`：**3022 项全过**（新增 9 条：孤立抬起放行、按下建账/抬起销账、
  超时兜底、源键按着不误松、善后不抛、整机空闲可读、阈值可调）
- 真机端到端（用用户的真实配置，含 `lctrl↔lalt`）：
  - 按 Ctrl → 前台只看到 Alt（Ctrl 被吞），**Alt 抬起耗时 2–7ms**（修前 924ms）；
  - 故意不发抬起 → 几秒后自动松开，日志 `[注入] 发现漏抬起的修饰键 alt，已补发抬起`。
- `i18n check`：缺译文 0 条

## v4.16.0 — 查"启动后莫名打出一个 C / 像按着 Ctrl"

### 现象与判断

用户反馈：软件打开后会莫名输入一个字母 `C`，感觉像启动后一直按着 Ctrl。

`Ctrl+C` 是本程序会主动发的组合键（复制选中文字、复制到剪贴板都用它）。
如果目标程序不把 `Ctrl+C` 当复制（桌面、游戏、部分非文本控件），其中的 `C` 就会
原样落进去 —— 这正是"凭空出现一个 C"的典型样子。日志里没有找到是哪条路径发的，
所以这一版不是"猜一个地方改掉"，而是**把这条路彻底堵死 + 留下证据**。

### 1. 启动静默期（物理保险）

启动后的 **2 秒内不允许往系统注入任何按键**（钩子自检走单独的直连通道，不受影响）。
这 2 秒里如果有代码试图注入，会被拦下并记一行 `[注入] 启动静默期内拦下一次注入`。
即使真有漏网的启动动作，用户也不会再看到杂键。

### 2. 注入审计

- 每次注入都记 `[注入] ctrl↓ c↓ c↑ ctrl↑`（前 40 次，避免刷屏）；
- 启动 2 秒后自报：`[注入] 启动 2 秒内共注入 N 次，最后一次：…`；
- 执行动作也记 `[动作] <id> <参数>` —— 下次再出现杂键，日志直接指出是哪一步。

### 3. 组合键一律保证抬起

`Chord` / `Ctrl` / `Shift` / `CtrlShift` / `CopyChord` 全部改成 `try/finally`：
即使中途抛异常，修饰键也一定会抬起。以前 `CopyChord` 没有兜底，
一次异常就可能留下"Ctrl 一直按着"的效果。

### 4. 漏抬起的秒级纠正

新增 1 秒巡检：**只在"刚刚注入过"的 3 秒窗口内**工作 —— 如果系统认为某个修饰键按着，
而引擎从没收到过它的真实按下，就判定是我们注入时漏了抬起，立刻补发并记日志：

```
[注入] 发现漏抬起的修饰键 Ctrl，已补发抬起
```

（真正的物理按键不会被误判：引擎有物理按下表，用户按着的键一定在里面。）

### 验证

- `--selftest`：**3009 项全过**（新增 8 条：注入审计、静默期、物理按下查询、修饰键清单、补发单键）
- 本机启动 9 秒观察日志：没有任何 `[注入]` / `[动作]` 行 —— 正常启动不发键

### 如果还出现

请把 `logs\app.log` 里带 `[注入]` 或 `[动作]` 的行发我：

- 有 `[动作] xxx` → 是某个动作被触发了（比如 Caps+C 绑了复制），改绑定或改动作；
- 有 `[注入] ctrl↓ c↑` 但没有对应 `[动作]` → 是某条注入路径漏了，日志里能直接看到组合。

## v4.15.0 — 卡鼠标/卡键善后、Qbar Esc、任意引擎、别名显示与选程序

### 1. 粘键善后（针对"鼠标像一直被按着""启动后像按着某个键"）

补了三层保险：

- **启动 2 秒后**：检查系统里有没有"按着没抬起来"的修饰键或鼠标键，有就补一次抬起；
- **运行中每 5 秒巡检**：连续 20 秒没有任何按键、但系统仍认为 Ctrl/Shift/Alt/Win 或鼠标键按着 → 判定为粘键，补发抬起（后台线程执行，绝不占界面线程）；
- **退出 / 暂停时**：主动补发抬起，不留状态给下一次启动。

只补"系统确实认为按下"的键 —— 早期版本试图无条件全发一遍，实测会与输入法/渲染互相卡住（渲染整页会直接挂死），所以改成按需。

### 2. Qbar 按 Esc 关不掉

根因是**焦点**：Qbar 经常抢不到前台（前台锁定），Esc 全打进了原来的程序，面板收不到。现在面板显示期间在引擎上挂一个 Esc 拦截器，与焦点无关；隐藏时摘掉。自检覆盖"Esc 被拦下 / 其它键不受影响 / 可以摘掉"。

### 3. 按键映射里 Qbar 能用所有引擎

- 「Qbar 快速启动」现在**接受参数**：参数填引擎关键字（`bili`、`gh`…）就直接用那个引擎搜索；留空用上次的；
- 常用引擎仍保留单独动作，方便直接绑；
- 试过把 300 个引擎全注册成动作，结果动作总数逼近 600，键盘页在 medium 档位布局直接卡死（渲染实测挂住）。所以改成"一个动作 + 参数"，能力一样，列表不炸。

### 4. 别名列表：眼睛按钮

列表右上角新增**眼睛按钮**（👁）：一键隐藏/显示每行的**替换内容**。

- 隐藏后只显示备注 —— 别名可能是正文、密钥、口令，旁边有人或录屏时不合适摊开；
- 状态存进配置（`ShowTextInList`），重开还在；
- 图标会变淡 + 换提示语，不用猜当前状态。

### 5. 别名限定程序：两种选择方式

「只在这些程序里展开」右侧新增：

- **选择程序…**：打开文件管理器挑 exe（可多选）；
- **十字按钮**：点一下，然后在目标程序窗口上点一下就能选中它（复用已有的窗口拾取器，能认出窗口属于哪个进程）。

两种方式都会去重、统一成逗号分隔，并给出"已加入限定程序"的回执。

### 验证

- `--selftest`：**3000 项全过**（新增拦截器 3 条、粘键善后 3 条、Qbar 参数 2 条）
- `--render`：40 张图正常出完（本轮修掉一个由巡检定时器引起的渲染挂死）
- `i18n check`：缺译文 0 条
- 四形态构建 + 发布 + 安装

### 说明

"鼠标一直被按着""启动后像按着某键"这两个现象，我在日志里没有找到直接证据（没有异常、没有残留的注入记录）。上面三层保险是按"最可能的失效模式"补的：只要系统里出现我们没跟踪到的按下状态，20 秒内会被纠正。若还能复现，请把 `logs\app.log` 里出现"疑似粘键"的那几行发我。

## v4.14.0 — 一次做完的收尾包

这一版把前几版欠的"下一步"全部补齐，一次做完。

### 1. 拖拽重排的插入位置指示线

自定义顺序下拖动别名时，列表里会出现一条 **2px 强调色横线**，明确告诉你松手后会插到哪：

- 落在目标行上半 → 线画在行的上沿；下半 → 下沿；空白处 → 列表末尾；
- 用装饰层画（不参与布局），不会把行挤动，也不受虚拟化影响；
- 松手或取消拖拽立刻移除。

### 2. 搜索面板记住上次状态

- 再打开时自动填回**上次的搜索词**并全选，接着搜同一个词不用重打；
- 空查询时把**上次打开的那条**提到最前 —— 来回看同一处的场景占多数；
- 只存在内存里，不写配置（这是"手的记忆"，不是需要同步的设置）。

### 3. 别名右键多了两个复制动作

- **复制内容**：把展开后的整段文字放进剪贴板；
- **复制触发词**：只复制触发词（不带前缀符号，和界面显示一致）；
- 内容为空时给提示，不会静默失败。

### 4. 引擎第五次 partial 拆分

`HotkeyEngine.Layers.cs`：层的**纯查询**部分 —— 子层键识别、子层 combo 拼装、
`FindInLayer` 查找，以及 `_subLayerKeyDown` / `ActiveSubLayer`。

关键是**只搬纯函数**：真正的状态机 `OnKeyDownInLayer` 仍然留在主文件，
不改一行逻辑。现在引擎六块：

```
HotkeyEngine.cs            103.6 KB  主状态机
HotkeyEngine.Layers.cs       3.9 KB  层查找 / 子层
HotkeyEngine.Remap.cs        4.6 KB  基础改键
HotkeyEngine.Gestures.cs     3.5 KB  双击动作
HotkeyEngine.Remote.cs       2.3 KB  宿主回传
HotkeyEngine.Repeat.cs       7.2 KB  连续量重复
```

### 5. 语言包清理：试过，回滚了（记录原因）

原本想删掉 en-US 里 153 条源码已不引用的旧译文。第一次脚本按"键是否出现在源码文本里"判断，
**误删了 81 条仍在使用**的多行文案（源码里是转义拼接，文本匹配不到）——
当场发现译文缺失数从 0 跳到 81，已 `git checkout` 回滚并按真实引用补回新增条目。

结论：**不做**这个清理。多余的键不影响运行（不会显示、不会出错），
而误删会让英文界面退回中文。收益远小于风险。

### 验证

- `--selftest`：**2993 项全过**（首跑两条剪贴板用例受环境干扰，重跑通过）
- `i18n check`：缺译文 0 条
- 四形态构建 + 发布 + 安装

## v4.13.0 — 全局搜索（Ctrl+K）

### 能搜什么

| 类型 | 搜到之后 |
|---|---|
| **页面** | 直接跳过去（左侧导航同步高亮） |
| **别名** | 跳到别名页并**自动选中那一条** |
| **触发键** | 跳到「触发键与层」 |
| **按键绑定** | 跳到「触发键与层」（显示层号 + 动作） |

### 怎么用

- 标题栏右上角多了 **搜索** 按钮，或者在任意页面按 **Ctrl+K**；
- 输入即过滤：**前缀命中排在包含命中前面**，同分按标题长度（越短越可能是你要的）；
- 键盘全程可用：`↑↓` 选择、`Enter` 打开、`Esc` 关闭；
- 空查询时列出页面 + 前几条别名，回车就是"打开上次想看的地方"。

### 两个刻意的设计

1. **只导航、不执行**：搜索框里回车就"打开程序"太容易误触，所以结果全是跳转，真正的动作仍然要你到页面上点；
2. **索引现建**：每次打开面板按当前配置重建（几十条别名 + 几百条绑定，毫秒级）。这样永远不会出现"改了配置但搜不到"。

### 顺手修掉一个小 bug

`MainWindow.GetPage` 里有一行 `_pages[page] = view;` 写了两遍（重复赋值），已删除。

### 验证

- `--selftest`：**2993 项全过**（新增 9 条搜索断言：页面/别名索引、前缀命中、跳转目标、带回触发词、无匹配、空查询）
- `i18n check`：缺译文 0 条（本轮 +10 条）
- 真机冒烟：点「搜索」按钮 → 面板弹出、输入框自动聚焦、页面结果带类型徽标
- 四形态构建全部成功

## v4.12.0 — 一键清理未使用；自定义顺序可拖拽重排

### 1. 「清理未使用」

勾上「从未使用」后，底部会出现 **清理未使用** 按钮：一次删掉所有从未展开过的别名。

- 先弹确认，写明条数和"不可撤销、可从备份找回"；
- 只删 `UseCount == 0` 的，用过一次的都保留；
- 删完给结果：`已删除 3 条从未使用的别名`。

### 2. 自定义顺序 + 拖拽重排

排序下拉新增 **自定义顺序**。选中后：

- 列表按 `Snippet.Order` 排列；
- 直接把别名拖到列表里另一个位置即可重排（落在目标行上半 = 插到前面，下半 = 插到后面）；
- 重排后自动重新编号，顺序存进配置，下次打开还在。

**不会打架**：只有「自定义顺序」模式下，拖进列表才是重排；其他排序模式下拖动仍然是"移到左侧分组"。

### 3. 验证

- `--selftest`：2984 项全过
- `i18n check`：缺译文 0 条（本轮 +6 条）
- 渲染确认：排序下拉四项、清理按钮按需出现、使用次数列正常

## v4.11.0 — 列表能看"用了几次"、能排序、能只看没用的；改键拆出

### 1. 别名列表：使用次数列 + 排序 + 从未使用筛选

- 每行右侧多一列**使用次数**（从没用过的留空，避免一列全是 0）；
- 搜索框右边新增 **排序**：按触发词（默认）/ 按最近使用 / 按使用次数；
- 新增 **从未使用** 勾选框：只看还没被展开过的别名 —— 清理旧别名时最有用。

三个控件都挤在标题行里，用的是同一套 `ComboBox.Base` / 复选样式，不破坏版式。

### 2. 体检多一句"没用过"

体检结果末尾会附一句：`另有 3 条别名还没用过，勾上右上角「从未使用」就能只看它们。`
不算"问题"（新别名本来就没用过），但给了一条明确的清理路径。

### 3. 引擎第四次 partial 拆分

`HotkeyEngine.Remap.cs`：基础改键（`TryApplyRemap`、`ReleaseRemappedKeys`、
`_remappedDown` 账本、`_remapGate`），连同"为什么必须记账、不记就粘键"的说明。

现在引擎五块：

```
HotkeyEngine.cs           104.7 KB  主状态机（触发键、层）
HotkeyEngine.Remap.cs       4.9 KB  基础改键
HotkeyEngine.Gestures.cs    3.5 KB  双击动作
HotkeyEngine.Remote.cs      2.3 KB  宿主回传
HotkeyEngine.Repeat.cs      7.2 KB  连续量重复
```

主文件从最初的 120 KB 降到 105 KB，剩下的是最难拆的层状态机本身。

### 验证

- `--selftest`：**2984 项全过**
- `i18n check`：缺译文 0 条（本轮 +7 条）
- 渲染确认：使用次数列、排序下拉、从未使用勾选框就位，版式正常

## v4.10.0 — 体检可自动修复、别名使用统计、手势拆出

### 1. 体检支持"自动修复"

以前体检只报问题，用户还得自己一条条改。现在看完列表会问一句：

> 其中 3 个可以自动修（前缀换成当前的、分组补登记、重复的加序号）。要修吗？

点「修复」就一次改完，并如实播报：`已修复 3 项：前缀 1、分组 1、触发词 1`。

**只修能确定怎么修的**：
- 前缀不对 → 换成当前前缀；
- 分组未登记 → 补进分组列表；
- 触发词重复 → 后面的加序号（mail → mail2 → mail3，跳过已占用的）。

**不修**：空内容（不知道该填什么）、没有触发词、带空格的触发词 —— 这些需要人判断。

### 2. 别名使用统计

每条别名现在记录**用过多少次、最后一次是什么时候**，编辑区里直接显示：

- `还没用过` —— 一眼看出哪些是当年试了一下就放着的；
- `用过 12 次 · 最近 11-04 10:30`。

计数在引擎展开别名的那一刻累加（内存里），落盘走既有的 400ms 防抖保存，
不会因为打字频繁写硬盘。

### 3. 引擎第三次 partial 拆分

`HotkeyEngine.Gestures.cs`：双击动作（`TryRunDoubleTapGesture`、双击窗口常量、
吞抬起的账本）。至此引擎四块：

```
HotkeyEngine.cs           111.4 KB  主状态机（触发键、层、改键）
HotkeyEngine.Gestures.cs    3.5 KB  双击动作
HotkeyEngine.Remote.cs      2.3 KB  宿主回传
HotkeyEngine.Repeat.cs      7.2 KB  连续量重复
```

### 验证

- `--selftest`：**2984 项全过**（新增 6 条自动修复断言 + 2 条使用统计断言）
- `i18n check`：缺译文 0 条（本轮 +7 条）
- 四形态构建全部成功

## v4.9.0 — 别名体检、按分组导出、连续量重复拆出

### 1. 别名体检（新）

「别名设置」右上角多了一个 **体检** 按钮，一次性列出那些"设了但不会生效"的问题：

| 检查项 | 为什么值得查 |
|---|---|
| 触发词重复 | 两条同触发词时只有一条会命中，另一条永远打不出来 |
| 没有触发词 | 永远不会被匹配到 |
| 内容为空 | 展开后什么都没输入，看起来像"没反应" |
| 前缀不对 | 引擎只认「当前前缀 + 触发词」，`;mail` 配 `/` 前缀永远命中不了 |
| 触发词含空格 | 空格本身是"展开"动作，带空格的触发词永远打不出来 |
| 分组未登记 | 左侧分组栏不显示，用户找不到这一组 |

没有问题时给一句"没有发现问题"，有问题时逐条列出（最多 12 条，剩下的折成"还有 N 条"）。
实现是纯函数 `SnippetAudit.Run`，6 条断言覆盖。

### 2. 按分组导出

分组卡片底部新增 **导出**：只导出**当前选中分组**的别名，文件名自动带上分组名
（`keyboard-enhance-aliases-工作.json`）；选「全部」时导出全部。

导出逻辑抽成 `ExportToFile`，页面底部的「导出」和分组卡片里的「导出」走同一条路，
不会再出现"两个按钮导出的内容不一样"。

### 3. 引擎第二次 partial 拆分

`HotkeyEngine.Repeat.cs`（连续量重复）：`RepeatState`、计时账本、
`CheckContinuousRepeat`、`ClearContinuousRepeat`，连同"为什么不能用系统自动重复"的说明一起搬走。

至此引擎拆成三块：
- `HotkeyEngine.cs`：主状态机（触发键、层、改键、手势）
- `HotkeyEngine.Remote.cs`：宿主回传（KEY / TRIG / LAYER）
- `HotkeyEngine.Repeat.cs`：连续量重复（音量 / 亮度）

纯搬家，行为未改。

### 验证

- `--selftest`：**2972 项全过**（新增 6 条体检断言）
- `i18n check`：缺译文 0 条（本轮 +15 条）
- 渲染：别名页新按钮就位（体检 / 导出），版式未乱

## v4.8.0 — 导入可选「合并 / 替换全部」；引擎第一次 partial 拆分

### 1. 导入多一个选择

以前导入只有一种语义（合并），想"用这份文件覆盖本机别名"只能先手动删光。
现在导入时会问一次：

- **合并导入**（默认，按 Esc 也是它）：同触发词覆盖内容，新触发词追加，**不删除**本地条目；
- **替换全部**：先清空再导入 —— 会明确提示"不可撤销"，且只在本地已有别名时才问，空表直接导入。

替换模式也会把结果如实报出来：`已替换为 N 条别名`。

### 2. 结构：`HotkeyEngine` 第一次拆分

引擎文件一直是 120KB 单文件，读起来像一堵墙。这次先把**和本进程状态机无耦合**的一块搬出来：
`HotkeyEngine.Remote.cs` —— 宿主进程回传的 `KEY / TRIG / LAYER` 三个入口、
远程触发键状态、以及健康检查用的 `RemoteKeyCount`（连带它那段"为什么不能用本进程计数"的说明）。

这是纯搬家：类本来就是 `partial`，行为一行没改，编译与自检全部通过。
剩下的部分（层状态机、改键、手势）耦合深，留到有完整回归窗口时再动 —— 不拿稳定性换整洁。

### 3. 关于滚动条

上一版我提到"滚动条/下拉框原生样式"，实际检查后发现**项目里早就有主题化的 ScrollBar 样式**
（宽 10、圆角滑块、无箭头按钮）。我按自己的记忆又加了一份，导致资源字典键重复、程序启动即崩 ——
已回滚并确认现在只有一份。教训记在这里：改主题前先搜一遍现有键。

### 验证

- `--selftest`：**2968 项全过**（新增 3 条替换导入断言）
- `i18n check`：缺译文 0 条（本轮 +4 条）
- 渲染 40 张页面图正常（浅色/深色都跑过）

## v4.7.0 — 别名多选、批量操作、键盘可达

延续「全盘整理」的第三批，这一版把**批量**和**键盘操作**补齐。

### 1. 别名多选与批量操作

- `Ctrl+点击` 加选、`Shift+点击` 连选、`Ctrl+A` 全选；
- 选中多条时，底部按钮会自己变成 `删除 (3)` / `移到分组 (3)`；
- 批量删除**一定弹确认**（"删除选中的 3 条别名？删除后不可撤销。"）——
  别名是攒出来的资产，误删很难恢复；
- 批量移动：一次把这批别名移到同一个分组，走的是和右键菜单**同一份**分组列表。

单选时的行为完全不变（右侧编辑区照常跟随当前行）。

### 2. 键盘可达

- `Ctrl+F`：从页面任何位置跳到搜索框并全选关键词（再按一次不用鼠标）；
- `Ctrl+A`：列表有焦点时全选别名（不会误选到别处的文本）；
- `Esc`：搜索框里清空关键词，再按一次回到列表。

### 3. 实现说明

- `SelectedSnippets()` 统一了"当前操作对象"：多选时是全部，没选中时退回编辑区那一条 ——
  右键菜单、底部按钮、批量移动都从这里取，不会各算各的；
- `FillMoveMenu` 增加集合重载，单条和多条共用一份菜单构建逻辑（避免"按钮能移、右键不能移"）；
- 新增 8 条英文译文（含带换行的确认文案），`i18n check` 缺译文 0 条。

`--selftest`：2956 项全过。

## v4.6.1 — 把「只能用右键」的地方补上显式按钮

延续 4.6.0 的整理，这一版只做"用户够得着"的修补：

### 1. 别名页新增「移到分组」按钮

右键菜单在部分环境里按不出来（你反馈过），现在底部有一个**显式按钮**：
选中别名 → 点「移到分组」→ 弹出分组列表（带当前分组勾选）→ 点一下即移动。
它和右键菜单共用同一份实现（`FillMoveMenu`），不会出现"按钮能移、右键不能移"的分裂。

拖拽仍然保留：按住别名拖到左侧任意分组上，效果相同。

### 2. 托盘菜单新增「别名替换」

以前要从主窗口左侧导航进别名页；现在托盘右键菜单里直接有一项，
热键/别名出问题时能立刻打开检查。

### 3. 顺手清理

- 右键菜单里内联的分组菜单代码（约 35 行）删掉，改为调用共享方法；
- 新增 1 条英文译文，`i18n check` 缺译文 0 条。

`--selftest`：2956 项全过。

## v4.6.0 — 全盘整理：结构收敛、稳健性修复、别名可带走

这一版是一次横向清理，重点是**把同一件事只有一份实现**、**让状态不会悄悄错位**。

### 结构收敛

- 前缀相关的三个动作（剥前缀 / 补前缀 / 认符号）原来在视图里各写一份、存储里再写一份。
  现在统一到 `SnippetPrefixOps`：`Strip` / `Apply` / `IsSymbol` / `DetectStale`，
  视图与迁移逻辑共用同一套判定，不会再出现"列表剥得掉、保存补不上"这类错位。
- 别名页的"旧前缀自动对齐"改用 `DetectStale`，逻辑从 30 行缩到 10 行。

### 稳健性修复

1. **编辑区指向已消失的条目**：同步恢复覆盖配置、或这条在别处被删掉后，
   编辑区还在往一个游离对象里写 —— 用户感觉是"改了没反应、刷新后没了"。
   现在先核对一次：能按触发词找回就重新绑定，找不回就收起编辑区。
2. **触发词撞车**：两条同触发词时只有一条会生效，以前毫无提示。
   编辑区现在直接红字警告：`⚠ 这个触发词和另一条别名重复，只有其中一条会生效`。
3. **停用的别名压暗显示**：列表里一眼能看出哪条没启用，不用点进去看勾选。

### 新功能

- **导入 / 导出别名（JSON）**：别名是攒出来的资产，换机器、重装、发给同事都该能带走。
  - 导出：全部别名（触发词、内容、备注、分组、限定程序、启用状态）；
  - 导入：**合并**语义 —— 同触发词覆盖内容（分组以导入文件为准），新触发词追加，
    绝不删除本地已有条目；坏文件给明确提示而不是静默失败。
- **右键「复制一个副本」**：触发词自动加序号（mail → mail2 → mail3…），
  复制一套再改内容，比从头建快得多。

### 空状态与文案

- 列表空的时候按原因给话：没建过 / 筛选没命中（带上关键词）/ 这个分组还空着（教用户拖进来）；
- 底部提示改成"右键条目可以复制或移到分组"，和实际能力对齐；
- 新增 16 条英文译文，`i18n check` 缺译文 0 条。

### 测试

- 新增 13 条断言：前缀工具 7 条、旧前缀检测 2 条、导入导出 4 条（含坏文件、空文件、合并语义）；
- 宏等待的耗时断言从 1s 放宽到 2s —— 它要证明的是"没有真的去等"，
  机器一忙（构建、杀毒扫描）1 秒很容易被打穿，那是误报而不是 bug。

`--selftest`：**2956 项全过**。

## v4.5.99 — 旧前缀残留：再加一道自动对齐

4.5.98 已经保证「改前缀时整批迁移」。这一版补上**历史数据**的兜底：

- 打开「别名替换」时，若检测到**所有**带符号前缀的别名用的还是同一个旧符号
  （例如全是 `;mail`，而当前前缀是 `/`），自动统一到当前前缀，并提示
  `已把 N 条别名的旧前缀统一成「/」`；
- 新旧混着的情况不猜，交给你改一次前缀（改的时候一定会整批迁移）。

叠加已有的启动期推断（`文本片段：按已有触发词把前缀符号设为「;」`），
无论哪种历史状态，列表里都不会再出现"每条别名前面多一个旧符号"。

`--selftest`：2946 项全过。

## v4.5.98 — 改前缀符号后，每条别名前面多出一个旧前缀

### 原因

前缀符号是**存在每条别名的触发词里**的（`;mail`），设置里只存"当前前缀"这一个字符。
改前缀时老代码只改了设置，没有改条目：

```
条目：;mail          （旧前缀还在）
设置：/              （新前缀）
列表显示：StripPrefix(";mail", "/") → 剥不掉 → 显示 ";mail"
```

于是每条别名前面都多出一个旧前缀 —— 正是你看到的现象。

### 修复

- 改前缀时**整批迁移**：`;mail` → `/mail`，`已对齐` 的不重复加，裸词补上新前缀；
- 「用全角符号」开关同样会改变实际前缀（`;` ↔ `；`），一并迁移；
- 日志会记一行：`改前缀符号：; → /，已迁移 N 条别名`。

新增 7 条断言锁死：迁移条数、旧前缀替换、已对齐不重复、裸词补齐、清空前缀、前缀未变不动、全角转换。

### 你现在的数据怎么修

用新版打开「别名替换」，**把前缀符号重新改一次**（改成你要的那个，哪怕只是删掉再打一遍同样的字符），
所有别名会立刻跟着改；列表前面的旧符号同时消失。

`--selftest`：2946 项全过。

## v4.5.97 — 按一下键莫名打开 QQ 和 WorkBuddy：宿主模式下跑了两条输入链

### 现象

用户按 `Tab` 再按 `T`，结果 QQ、WorkBuddy 连着被打开，微信也跟着启动。
日志里同一个瞬间是这样：

```
06:49:07.510 动作：typeText 421127199512020853      ← T（第 2 层，正常）
06:49:07.585 动作：winBind D://software//QQ.exe      ← 不该发生
06:49:07.627 动作：winBind ...\WorkBuddy.exe        ← 不该发生
06:49:07.660 动作：winBind ...\WorkBuddy.exe        ← 又一遍
06:49:07.695/724  同上，共 4 次
06:49:07.895 自定义按键：已启动 ...\Weixin.exe      ← 不该发生
```

### 根因

4.5.68 把钩子搬进独立宿主进程后，`HookDelegatedToHost` 只被用来**显示状态**，
没有任何一处真正拿它做拦截。于是宿主模式下主进程照样：

1. `Engine.FeedFromRaw(vk, down)` 无条件执行 —— 而主进程自己的
   `_hook.KeyEventCount` 在宿主模式下**恒为 0**，`_missedStreak` 一路累加，
   10 秒后 `ShouldUseRawFallback` 必然成立（日志里的
   "键盘钩子已经 10 秒没收到任何按键，改由 Raw Input 触发热键" 就是它）；
2. 兜底启动时还会 `RestartHook()`，于是主进程**又装了一个低级钩子**
   （日志 "钩子线程 tid=36016 安装结果=0x1051149"）。

结果同一次按键走两条独立的链：

- 宿主：按键 → 宿主的层状态 → `ACT` 转发 → 主进程执行；
- 主进程：Raw Input → 主进程的另一份层状态 → 直接执行。

两份层状态必然不同步（一份来自真实按键，一份被 `ApplyRemote*` 搅过），
所以同一个键解析成**两个不同的绑定** —— 一个键开出两个程序。

### 修复

- `HotkeyEngine.FeedFromRaw`：宿主模式直接返回，本进程一个键都不喂；
- `HotkeyEngine.RestartHook`：宿主模式不再装钩子（重装走 `REHOOK` 交给宿主）；
- `AppHost` 的 Raw Input 回调：`_hookHostReady` 时不调用 `FeedFromRaw`；
- 顺手去掉健康检查里重复发送的 `REHOOK`。

宿主真的失联时的接管路径不变：健康检查重装两次仍漏键 → 杀掉宿主 →
`HookDelegatedToHost = false` → 本进程接管钩子。

### 自检

新增 2 项回归（`SelfTest.Input.cs` 4.5 节）：宿主模式下 `FeedFromRaw` 不得喂键、
不得执行任何动作。全套 2939 项通过、0 失败。

## v4.5.96 — 终于找到「Tab 一直跳、切不了层」的真凶：我们自己的健康检查

### 真凶（这是 4.5.92 引入的回归）

钩子从 4.5.6x 起跑在**独立宿主进程**里，主程序只负责界面。而"钩子健康检查"用的是
**主程序自己的**按键计数 —— 宿主模式下它**永远是 0**。

于是只要用户开始打字：

```
Raw Input（本进程，能看见物理按键）  → 有 N 个
钩子计数（本进程，永远是 0）        → 0 个
⇒ 判定"钩子被系统摘掉了"
⇒ 给宿主发 SWALLOW 0（4.5.92 新增）
⇒ 宿主彻底不再吞键
⇒ Tab 恢复成原生 Tab（一直切焦点）、层永远进不去、松手也退不出
```

**这就是"更新了好几版还是一样"的原因**：不是 Windows 拦得死死的，
是我们自己一检测到"没收到键"就把吞键关掉了 —— 而且这之后不会自愈。

顺带：`键盘钩子已经 10 秒没收到任何按键` 和 `已尝试重装键盘钩子` 也是同一个误判，
所以日志里每 10 秒刷一次"重装"，其实钩子一直是好的。

### 修复

1. **宿主回传的按键单独计数**（`RemoteKeyCount`），健康检查在宿主模式下用它，
   不再拿本进程那个恒为 0 的数字判断；
2. **任何情况下都不再主动关掉吞键**：只在真正失效时让宿主重装（REHOOK），
   救不回来就把钩子搬回本进程，而不是"自废武功"；
3. 钩子一有真实按键就清掉所有怀疑状态（`_hookHeals` 归零）；
4. 新增 6 条断言，锁死这个行为：
   - Tab 按下**立刻**被吞（第一毫秒就不会漏给前台）
   - 按住期间的 5 次自动重复**全部**被吞
   - 进过层后松手**不补发** Tab
   - 松手后层正确退出

`--selftest`：**2937 项全过**。

### 现在 Tab 的实际行为

| 操作 | 结果 |
|---|---|
| 轻点 Tab | 补发一次 Tab（你原来的功能，不会丢） |
| 按住 Tab ≥ 200ms | **一个 Tab 都不会发出去**，直接进入层；按住期间的自动重复也全部吞掉 |
| 松开 | 立刻回到基础层，不补发 Tab |

### Windows 层面仍然存在的两条硬限制（不是本软件能绕过的）

1. **目标程序自己读 Raw Input**（多数游戏、远程桌面、部分全屏程序）：
   低层钩子能"看见"按键，但**挡不住**它 —— 这类程序不经过消息队列，谁也拦不了它。
   要真正接管只能装内核键盘过滤驱动（需要微软签名，不属于本软件的范畴）。
2. **目标是"以管理员运行"的窗口**：普通权限的钩子能看到、但挡不住（UIPI）。
   而你这台机器上提权后钩子连事件都收不到（已被日志证实），所以**建议保持普通权限**。

除这两种情况，200ms 之后 Tab 就是纯功能键，不会再有 Tab 行为。

## v4.5.95 — 拖拽卡片真正跟手；撤销「自动重启」

### 1. 拖拽卡片为什么不跟手（根因）

`DoDragDrop` 期间跑的是 **OLE 自己的消息循环**，WPF 的鼠标位置**不更新**。
上一版用 `Mouse.GetPosition` 取坐标，实测拖到右下角却返回 `x=-568 y=-196` ——
卡片被丢到窗口外，看着就是"不跟手 / 到边缘卡住"。

现在：

- 坐标改用 **`GetCursorPos`**（系统级真值，任何消息循环里都准）；
- 位置更新改用 **`GiveFeedback`**（OLE 拖拽期间唯一会持续触发的事件，
  `DispatcherTimer` 在这期间根本不走）；
- 装饰层挂在**页面**上 —— `Window` 本身没有 AdornerLayer，`GetAdornerLayer(window)` 返回 null，
  卡片压根画不出来。

效果：卡片从按下那一刻起贴在光标右下 12px，全程跟随，不再跳动、不再卡边。

### 2. 撤销所有「自动重启」

你说得对：为了一个热键问题让软件自己重启，代价太大。全部撤掉：

| 位置 | 以前 | 现在 |
|---|---|---|
| 管理员模式 + 钩子收不到键 | 6 秒后自动降权重启 | **不改任何设置、不重启**，只提示原因 |
| 钩子多次重装仍失效 | 自动重启自己 | **只提示**："热键暂时用不了，稍后可重启恢复" |

替代方案（都不重启）：

- 设置页在管理员状态下直接显示警告，并出现一个 **「以普通权限重启」** 按钮 ——
  **只有你点它**才会降权重启，而且会先弹确认框，说明会关闭「以管理员身份启动」；
- 换权限必须换进程（Windows 的完整性级别不能中途改变），所以只能由你决定时机。

**建议**：不勾「以管理员身份启动」。热键、取词、窗口绑定在普通权限下全都正常，
只有"要操作以管理员运行的程序"才需要提权 —— 而提权后热键反而可能整体失效。

### 验证

`--selftest`：2930 项全过（少了 1 项：自动重启的断言随功能一起删掉了）。

## v4.5.94 — 管理员模式自动让位：不再被 15 分钟防抖挡住

4.5.93 的自动降权走的是"钩子故障重启"同一条路，而那条路有 15 分钟防抖（防止崩溃循环）。
如果你的机器在这 15 分钟内刚自动重启过，降权就会被静默跳过 —— 表现是"更新了还是没好"。

现在：管理员模式下判定钩子收不到按键时，**强制重启**（该项不受防抖限制），
其余钩子故障仍保留防抖。

`--selftest`：2931 项全过。

## v4.5.93 — 别名分组可手打/可选可拖；管理员模式自动让位

### 1. 找到「Tab 一直跳、层不生效」的真正原因：你开着管理员模式

你机器上的日志（21:48 那次启动）：

```
[INFO] 已拉起提权实例，当前进程退出        ← 以管理员身份重启了
[INFO] 钩子宿主已就绪（PID=42288）
[WARN] 键盘钩子已经 10 秒没收到任何按键     ← 钩子装上了，但一个事件都收不到
[WARN] 键盘钩子漏掉了 39 个物理按键（Raw Input 收到了）
```

**管理员权限下，键盘钩子在这台机器上收不到任何事件**（安全软件 / UIPI 拦截提权进程的全局钩子）。
钩子收不到 = 吞不住 Tab = 系统自己连发 Tab；也收不到抬起 = 层卡住。这不是软件逻辑写错，是权限边界。

现在程序会自己处理：

- 启动 6 秒内检测到「管理员 + 有物理按键 + 钩子 0 事件」→ **自动关掉管理员模式并用普通权限重启**，
  托盘提示：`管理员模式让热键失效了：正在用普通权限重启（已关闭「以管理员身份启动」）`；
- 设置页在管理员状态下直接显示红字警告；开关的提示也写清了这一点。

### 2. 分组：可以直接输入、可以从列表选、还可以拖

- 编辑区的「分组」改成**文本框**（可编辑下拉框在失焦时会把新手打的名字还原，正是"分组改不了"的元凶）；
  旁边是 **选择…**（弹层列出所有分组，点一下即选）和 **新建…**；
- 手打一个新组名**立刻登记**，左侧分组栏马上出现；
- **拖拽**：按住列表里的别名拖动 → 鼠标旁跟一张小卡片（显示别名）→ 拖到任意分组上，
  目标分组会**放大 3% + 强调色底**，松手后**闪一下**并提示"已移到「工作」"；
  拖到「未分组」= 取消分组；拖到「全部」会提示"这只是查看全部"。

### 3. 顺手修掉两个真 bug

- **点「新增」后编辑区不出现**：`SyncEditorToSelection` 只在"选中的不是当前编辑项"时才打开编辑区，
  而新增时两者已经相等 → 右侧一直空着。现在新增后显式打开并聚焦别名输入框。
- 分组改名后保持选中新名字（上一版漏的）。

### 验证

- `--selftest`：**2931 项全过**
- 真机拖拽：别名 `mail` 从「工作」拖到「未分组」→ 工作组里消失、未分组里出现 ✓
- 中拖截图：拖拽卡片与目标高亮都正常渲染
- 手打分组：新增别名 → 分组框输入「工作」→ 左侧立刻出现「工作 1」✓

## v4.5.92 — 修掉「Tab 一直跳、切层不生效、松手回不到基础层」

这一版是**按你的日志定位**的，不是猜的。

### 你机器上的日志（我读到的原话）

```
[WARN] 键盘钩子已经 10 秒没收到任何按键，改由 Raw Input 触发热键
[WARN] 键盘钩子漏掉了 132 个**物理**按键（Raw Input 收到了）—— 判定钩子被系统摘掉，正在重装
[ERROR] 钩子线程退出（_running=False）：从此不再收到任何按键
[INFO] 触发键 0x09 重新按下（上次会话没有正常结束），复位后重新开始
[INFO] 引擎状态复位（触发键重新按下）：丢弃未完成的触发键会话
```

**钩子被 Windows 静默摘掉了**。你的两个症状都是它的直接后果：

| 症状 | 原因 |
|---|---|
| 按 Tab 一直往后跳 | 钩子没了，系统自己连发 Tab，没人能吞 |
| 松开后层不退出 | 抬起事件也收不到，引擎以为你还按着，层挂着 |

### 根因：钩子回调里会**阻塞**

钩子宿主原来在**每次按键的回调里**直接往命名管道 `WriteLine`。主程序一忙（切页面、同步、GC），
管道缓冲满，这次写就阻塞；钩子回调一旦超过系统的 `LowLevelHooksTimeout`（约 300ms），
**Windows 会静默卸载钩子，且不通知任何人**。

### 修法（四层）

1. **回调里绝不阻塞**：宿主改成"回调只入队、单独线程写管道"。队列上限 512，
   满了只丢显示用的流水（KEY/TRIG/LAYER），绝不再阻塞钩子。
2. **让真正持有钩子的人去重装**：新增 `REHOOK` 控制命令。以前主程序自己 `RestartHook()` ——
   可钩子根本不在它那儿，所以你日志里"重装"了几十次都没用。
3. **发现得更快**：漏键判定从「12 个键 / 8 秒」收紧到「6 个键 / 3 秒」。
4. **吞不住时就不演层**：新增 `SWALLOW 0/1`。判定钩子失效后立刻
   **丢弃当前触发键会话**，并且在此期间对触发键**完全不介入** ——
   键盘回到"Tab 就是 Tab"，不会再出现"随便按一下就触发层里功能"。
   钩子恢复后自动 `SWALLOW 1`，一切照旧。

另外：宿主连续两次重装仍漏键，会自动退回"本进程装钩子"，不会一直空转。

### 验证

- `--selftest`：**2931 项全过**（新增 4 条"吞不住时不演层"断言）
- 真机压测（用你的真实配置）：Tab 按住 400ms → 进入第 2 层 → 按 Q → 输出邮箱 → 松手回第 1 层 ✓
- **强杀钩子宿主**后再测：主程序立刻接管装钩子，Tab+Q 仍然正确输出邮箱 ✓

## v4.5.91 — 别名替换：全部改称「别名」+ 分组按钮化 + 弹窗标题栏统一

### 1. 「触发词」全部改称「别名」

| 位置 | 现在 |
|---|---|
| 页面标题 | 打一个**别名**，自动变成一大段文字 |
| 副标题 | 打完**别名**再按空格就替换… |
| 卡片 | **别名设置** / 前缀符号 / 符号形态 / **展开方式** / **空格展开** |
| 编辑区 | 字段名「**别名**」 |
| 顶栏徽标 | **别名 · 空格展开** |
| 导出分组说明、帮助页 | 同步改称 |

### 2. 分组操作改成按钮（不再依赖右键）

你说右键弹不出来，那就别依赖它：

- 分组卡片底部：**重命名** / **删除** 两个按钮（选中「全部 / 未分组」时自动灰色不可点）；
- 删除仍然有确认框，并写明"组里 N 个别名会回到未分组，不会被删"；
- 改名后**保持选中新名字**，不会跳回「全部」；
- 编辑区「分组」下拉旁新增 **新建…** 按钮，下面一行提示：`换一个分组 = 把这条别名移过去。`

右键菜单也一并修了（列表项现在自带 ContextMenu，Shift+F10 同样可用），但**不用它也能完成全部操作**。

### 3. 分组逻辑抽成可测的纯数据层

新增 `SnippetGroupOps`（Add / Rename / Delete / Move / All），界面只负责调它。
新增 **8 条自检断言**：新建空分组、重复忽略、改名带走别名、删除退回未分组、删除不删别名、移动自动登记分组…

### 4. 所有弹窗标题栏统一跟主题

以前只有主窗口是自绘标题栏，弹窗顶着一根系统白条。现在 `WindowChrome.AttachTo()` 统一处理：

- 新建分组、重命名、删除确认、备份恢复、密码输入、子层编辑、窗口选择…全部；
- 颜色取主题里「比正文一档」的色：深色 `#20252F`、浅色 `#F5F8FC`，**不纯黑不纯白**；
- 顺手修了 AppDialog 的一个真 bug：它原来在 `Show()` **之前**调 DWM，那时 HWND 还没建，等于没生效。

### 验证

- `--selftest`：**2927 项全过**（新增 8 条分组断言）
- 端到端：建组 → 重命名（预填正确、改名后仍选中）→ 删除（确认框）全流程通过
- 截图取像素验证：删除确认框标题栏 `RGB(32,37,47)`，与深色主题一致

## v4.5.90 — 别名替换：分组可建/可改名/可删除，术语与配色统一

### 1. 分组终于可以「先建后用」

以前分组是从别名的 `Group` 字段"推"出来的 —— **空分组存不下来**，用户没法先建一个组再往里放。

现在设置里单独存一份分组列表（`Global.SnippetGroups`），与别名用到的组名取并集显示：

```
分组            +
点一下只看这一组
  📁 全部   3
  📁 常用   1
  📁 账号   1
  📁 未分组 1
```

- 右上角 **+** 新建分组（弹输入框，回车确定 / Esc 取消）；
- 右键分组 → **重命名分组…** / **删除分组**（删除有确认框，写明"组里 N 个别名会回到未分组，不会被删掉"）；
- 右键别名 → **移到分组**（子菜单带勾选标记）/ **未分组** / **新建分组…** / **删除这个别名**；
- 键盘同样可用：选中后 **Shift+F10** 打开同一套菜单。

### 2. 顺带修掉「分组改不了」的真 bug

编辑区那个分组下拉，以前每次改动都会触发整页 `Refresh()`：重建下拉选项、把文本重新赋给输入框，
于是**打字打到一半就被清掉**。现在编辑时只刷新列表，不碰编辑区。

### 3. 术语统一

页内「片段」全部改成「别名」：全部别名 / 新别名 / 编辑别名 / 还没有别名…
（侧栏页面叫**别名替换**，Qbar 里的标签仍是**文字替换**，两者区分开。）

### 4. 视觉

| 位置 | 改动 |
|---|---|
| 分组列表 | 左右各留 10px，选中高亮不再贴到卡片边缘 |
| 右键菜单 | 全新主题样式：圆角卡片 + 1px 边框 + 悬停高亮 + 强调色勾选，**不再是系统灰底方角** |
| 菜单分隔 | 去掉细线，靠 9px 留白分组（细线在圆角卡片里太生硬） |
| 新建分组对话框 | 标题栏跟随主题（深色 #20252F、浅色 #F5F8FC），**不是纯黑/纯白** |

### 5. 出图回归

`CLP_RENDER_MENU=1 --render` 现在会额外输出 `menu.png`，右键菜单的样式改动能被截图核对。

### 验证

- `--selftest`：**2919 项全过**（新增 2 条分组列表归一化断言）
- 端到端：点 + 建「测试分组」→ 分组栏出现 → 右键重命名 → 改名生效
- 截图核对：深/浅两种主题下对话框标题栏分别为 #20252F / #F5F8FC；菜单无分隔线

## v4.5.89 — 改名「别名替换」+ 一次做完全部优化

### 1. 命名理清

| 位置 | 名字 | 机制 |
|---|---|---|
| 侧栏页面 | **别名替换** | 打触发词 + 空格，自动展开 |
| Qbar → 标签页 | **文字替换** | 选中文字后按 Caps+Tab 替换 |

两处名字不再打架，页脚和 Qbar 里也各自写了指路说明。

### 2. 英文翻译补齐到 100%

`tools/i18n.py check`：**缺译文 0 条**（2340 条已译）。
之前切英文会看到中文的地方（诊断日志、捕获自检、按键分类、绑定快照……）现在都有英文。

### 3. 内存：266 MB → 32 MB

两处优化：

- **页面缓存上限 4 页**：12 个页面全建出来要几十 MB，而用户通常只在 2～3 页之间来回。
  超出的页面收到 `Unloaded`（停计时器、退订事件）后被释放，下次点进来重建。
- **收进托盘时回收**：先做一次压缩式 GC，再把工作集还给系统。

实测（访问完全部 12 页之后）：

```
启动            170 MB
访问完 12 页     266 MB
收进托盘         32 MB   ← 之前是 266 MB 不降
```

窗口开着的时候**不**做回收 —— 免得打字时卡一下。

### 4. 无障碍

- **Ctrl+Tab / Ctrl+Shift+Tab** 切换页面（焦点在输入框里也能用）；
- 标题栏三个图标按钮补上 `AutomationProperties.Name`（读屏软件能念出"切换深浅色/最小化/关闭到托盘"）；
- 对话框的 Esc 取消 / Enter 确认沿用原有实现（`IsCancel` / `IsDefault`）。

### 5. 崩溃现场快照

上次没正常退出时，除了日志记一笔，还会把**上一轮日志的最后 200 行**另存成
`crash-context-<时间>.log`（最多留 5 份），方便直接发给我定位。

### 验证

- `--selftest`：**2917 项全过**（新增 4 条崩溃快照断言）
- 24 次连续切页（触发反复回收/重建）无异常，页面内容正常
- 渲染截图核对：侧栏「别名替换」、顶栏「别名替换 · 触发词 · 空格展开」、Qbar 标签仍是「文字替换」

## v4.5.88 — 异常退出可追溯 + 两套替换功能互相指路

> 这一版是我主动做的一轮"资深工程师体检"里挑出来的问题（用户没提，但实际会遇到）。

### 1. 「上次没有正常退出」现在能被发现

以前程序崩溃 / 被任务管理器结束后，用户看到的只是"热键好像不灵了"，而日志里没有任何提示。

现在启动时会在数据目录留一个 `running.flag`，正常退出时删掉：

| 情况 | 行为 |
|---|---|
| 本次是正常退出 | 无提示，标记删除 |
| 上次崩溃 / 被强杀 | 开局一条托盘提示：**上次没有正常退出。如果热键或剪贴板异常，去「测试」页看诊断。** + 日志记下上次标记的时间 |
| 诊断模式（`--selftest` / `--render` …） | 完全不参与，避免跑完 `Environment.Exit` 留下假标记 |

正常退出的标记写在**收尾最后一步**：退出同步最多会卡 8 秒，用户在这期间强杀进程属于异常退出，
不能被提前写下的"正常"掩盖。

### 2. 两套"替换"功能互相指路

- 文本替换页脚：`选中文字后按 Caps+Tab 的替换在「Qbar 面板 → 文字替换」。`
- Qbar → 文字替换：`（想打完触发词自动展开，用侧栏的「文本替换」。）`

### 3. 体检结论（未改动的部分）

| 项目 | 结果 |
|---|---|
| 冷启动到可响应 | **180 ms** |
| 内存 | 主进程 157 MB + 钩子宿主 59 MB（WPF + 常驻钩子，正常范围） |
| 句柄 / 线程 | 1166 / 26 |
| 设置写入 | 已经是「临时文件 + 原子替换」 |
| 配置损坏 | 读不出来会另存 `.broken` 并给出说明，绝不静默覆盖 |
| 日志 | 2 MB 上限自动轮转 |
| 剪贴板历史 | 40 条上限 |
| 备份 | 有保留策略（`PruneLocal`） |
| 钩子宿主 | 宿主退出会自动接管装钩子（管道断开即触发） |
| 更新 | 下载后校验 SHA-256 |
| DPI | PerMonitorV2 |
| 未完成标记 | 全仓库仅 1 处 TODO |

## v4.5.87 — 改名「文本替换」+ 全局 UI 一致性审计

### 1. 改名

「规则替换」→ **「文本替换」**（侧栏、帮助页、导出分组、规则冲突提示全部同步）。

### 2. 全局 UI 审计结果

逐页比对 12 个页面（渲染截图 + XAML 结构），发现**两处真实不一致**，都已修：

| 问题 | 表现 | 修正 |
|---|---|---|
| 顶栏标题缺失 | 该页顶栏显示 `CapsLock+`（其它页都显示"页面名 + 徽标"） | 补上 `文本替换` + 徽标 `触发词 · 空格展开` |
| 标题层级错位 | 页头用 H3（14px），而按键映射/触发键与层/宏的页头是 H2（17px） | 页头改 H2，「触发设置」卡片标题改 H3 |

其余对照项**确认一致**，没有改：

- 内容外边距：所有页统一 24 左 / 20 右 / 4 上 / 20 下（设置、关于用 `ScrollViewer.Padding`，快速上手用内层 Grid，结果相同）；
- 卡片：`Card` 样式 + 统一的 14px 卡间距；
- 列表行：`RowItem` 样式（同 Qbar / 触发键与层），悬停/选中用主题色；
- 按钮：主操作 `Button.Primary`、危险 `Button.Danger`、次级 `Button.Base`；
- 空状态、分节说明、徽标（Badge）用法一致。

## v4.5.86 — 「文本片段」改名「规则替换」+ 页面 UI 全面对齐

### 1. 改名

侧栏、帮助页、导出分组、规则冲突提示里的「文本片段」统一改成 **「规则替换」**。

### 2. 页面 UI 按其他页面重做

| 区域 | 之前 | 现在（对齐 Qbar / 按键映射） |
|---|---|---|
| 页头 | 图标 + 标题挤在一张卡里 | 图标方块 + 标题 + 说明，和其他页同版式 |
| 触发设置 | 四个开关横排、无标签 | 独立卡片，**标签在上、控件在下**（同设置页），分「符号形态 / 触发方式 / 空格处理 / 列表显示」 |
| 过滤 | 裸文本框 | 🔍 图标 + 输入框 + 右侧「共 N 条」 |
| 列表行 | 纯文字 | 首字母方块 + 触发词（强调色）+ 备注 + 右侧分组，和 Qbar 条目行一致 |
| 操作 | 顶部一个小「新增」 | 底部操作条：新增（主）+ 删除（危险）+ 说明文字 |
| 编辑卡 | 只有字段 | 标题 + 「正在编辑：xxx」+ 字段（统一 36px 高、标签在上） |
| 空状态 | 无 | 「还没有片段。点下面的「新增」建一条。」 |

### 3. 顺带修掉一个保存问题

分组输入框是可编辑下拉，之前只监听 `SelectionChanged` —— **手打一个新分组名再点别处不会保存**。
现在同时监听失焦和按键，输入即落盘。

### 验证

`--selftest` **2908 项全过**；渲染截图核对：分组栏（全部 3 / 常用 1 / 地址 1 / 账号 1 / 未分组 0）、
列表行（addr / mail / sig + 备注 + 分组）、选中后右侧出现「正在编辑：mail」。

## v4.5.85 — 每层都能恢复默认 + 文本片段分组栏重做

### 1. 「恢复本页默认设置」现在是**按层**的

按钮在任何一层点，都只重置**当前选中的那一层**：

| 当前层 | 行为 |
|---|---|
| 第 1 层（基础层） | 按内置方案重建（等同以前的"恢复默认"），自己新增的组合键保留 |
| 第 2–10 层 | 这些层默认就是空的，所以是**清空这一层里你配的绑定** |

确认框会写明层号和影响范围（`把第 2 层「第 2 层」恢复成默认设置？`），完成提示也带层号。

### 2. 文本片段的分组栏重做

- 每项是圆角条目 + **右侧条数徽标**，选中用主题强调色，鼠标悬停有底色；
- 分组标题下加一句"点一下只看这一组"；
- 中间列表**空状态**有提示：`还没有片段。点右上角「新增」建一条。`
- `--render` 的出图列表加上了这一页，以后 UI 回归能直接看截图。

### 验证

`--selftest` **2903 项全过**；渲染截图确认分组栏、空状态、编辑栏隐藏都正常。

## v4.5.84 — 清理：去掉两套片段实现并存 / 冲突项跳到对应页面

### 1. 删掉旧「热字串」的空格触发展开

4.5.79 我先在引擎里给 **HotStrings**（Qbar 的「文字替换」那份数据）加过一套"空格触发"，
后来 4.5.80 把功能改接到真正生效的 **Snippets** 上，那套就闲置了。
留着它是隐患：两份数据都在，用户可能遇到"我明明没配这个，它怎么自己展开了"。

现在只有**一套**实现（`SnippetMatcher` + 引擎缓冲），相关代码和 11 条只服务于旧实现的断言一并移除。

### 2. 规则冲突的「去处理」现在跳到正确页面

规则检查里点"文本片段"类冲突，原来滚动到设置页里那段（已隐藏）—— 现在直接打开
「文本片段」页；"按应用层"类冲突打开「按键映射」页；"层内绑定"仍然去「触发键与层」。

### 验证

`--selftest`：**2903 项全过**（少掉的 11 项正是随旧实现删除的断言）。
页面级冒烟：文本片段列表显示不带前缀、按键映射按钮文案、设置页导入入口均正常。

## v4.5.83 — 触发符号隐藏、恢复本页默认、统一导入入口

### 1. 文本片段：触发词不再带前缀符号

前缀是 `;` 时，列表和编辑框里只显示 **mail**（不再是 `;mail`）。
保存时自动把前缀补回去，你也可以只输入 `mail`；前缀符号本身在页面顶部单独设置。

### 2. 「按键映射」的恢复按钮改为「恢复本页默认设置」

- 文案、确认框、完成提示都改成"本页"口径，并写明**范围**：
  只覆盖基础层的绑定；自己新增的组合键保留；其它 9 层、触发键、宏、文本片段都不动。
- 按钮加了 ToolTip，点之前就能看清影响范围。

### 3. 「数据与维护」的旧版导入按钮改为「导入」

- 一个入口吃三种文件：**导出的配置（.clpconf）**、**备份文件（.keyboardenhance）**、
  **旧版 CapsLock+ 的 settings.ini**（选到 .ini 自动走旧版导入流程）。
- 复用「同步与备份」页那套完整流程：加密文件会提示输密码、导入前列出将覆盖的分组、
  导入后提示有没有指向缺失宏的按键 —— 不再有两份实现各走各的。

### 4. 场景模板（说明）

「场景模板」在「设置」页中段，是**一键合并常用搭配**的入口，目前内置三套：

| 模板 | 内容 |
|---|---|
| Vim 导航 | Caps/Esc 互换，h/j/k/l 移动、u/d 翻页、g 行首 |
| 窗口管理 | 方向键贴边 / 最大化 / 最小化，w 关窗，Tab 切下一个窗口 |
| 剪贴板效率 | v 打开剪贴板历史，p 粘贴为纯文本，y 复制当前行，附带 `;mail` 片段 |

合并语义是**只添加缺失项**：同名组合键、同一源键的改键、同一触发词的片段都会跳过，
所以**重复点同一个模板什么都不会发生**，可以放心点。

## v4.5.82 — 文本片段纳入导出/同步；合并恢复不再丢片段

### 1. 导出里有了明确的「文本片段」分组

以前片段**藏在**「外观与行为」那一组里（因为数据结构上放在 `Global` 下），
导出界面上根本看不出片段被带走了没有。现在多一组 **文本片段**，默认勾选：

```
导出内容    [全选] [全不选]

☑ 文本片段            触发词、展开内容、备注、分组、限定程序，以及前缀符号等设置
☑ 按键映射 / 触发键与层 / 宏 / 搜索引擎 / 启动项与网址 / 外观与行为
☐ 同步与备份设置（含密码，只能加密导出）
```

顺带给导出面板加了 **全选 / 全不选** —— 想整机搬走时一键勾满。

### 2. 合并恢复不再丢片段和按应用层

`BackupMerge` 只认顶层数组，而片段（`Global.Snippets`）和按应用层（`Global.AppLayers`）
嵌在 `Global` 里，**合并恢复时被整段丢掉**。现在按主键合并：片段按触发词、按应用层按进程名。

### 3. 同步本来就是全量

云端备份走的是整份设置序列化，片段、分组、备注、按应用层全都在里面，无需改动。

### 验证

新增 5 条自检断言：导出内容含 `snippets` 分组与片段内容（触发词/备注/分组）、
合并恢复能把片段与按应用层并进来。`--selftest` **2914 项全过**。

## v4.5.81 — 升级后老触发词不生效（前缀自动迁移）

前缀从"任意符号都认"改成"只认一个"后，默认是 `/`；而老配置的触发词多半是 `;mail` 这种，
升级后**突然全都不展开**了 —— 这不能留给用户自己去发现。

修复：启动时看一眼现有触发词，如果它们都以同一个符号开头、而当前前缀对不上，
就自动把前缀改成那个符号并写日志（`文本片段：按已有触发词把前缀符号设为「;」`）。
已经对得上时什么都不动。

新增 3 条自检断言（识别出 `;`、写回设置、已匹配时不乱改）：`--selftest` **2909 项全过**。

## v4.5.80 — 文本片段归位到真正的数据源 + 分组栏 + 按应用层搬家 + 切层提示

### 1. 「文本片段」页面改用**真正生效**的那份数据

上一版页面接的是 Qbar 的「文字替换」列表（`HotStrings`），而实际参与展开的是
`Global.Snippets`（就是「设置 → 文本片段」那一份）—— 两套并存，用户根本不知道改哪个才生效。
现在页面直接编辑 `Global.Snippets`，另一套不再暴露。

### 2. 空格触发

- 打完触发词**再按空格**才替换（默认开），空格被吞掉；关掉则恢复"打完立刻展开"。
- 前缀符号只认一个（可改 / 可清空 / 可全角）。
- 自检新增两条引擎级断言：**打完触发词不展开 → 按空格才展开**（2904 项全过）。

### 3. 三栏布局

左「分组」、中「全部片段」、右「编辑片段」。**没选中片段时，右侧编辑栏整块隐藏**
（以前是一堆空输入框，看着像坏了）。分组栏列出 全部 / 各分组 / 未分组，并带条数。

### 4. 「按应用自动启用层」搬到「按键映射」

卡片直接放在按键映射页顶部（进程名 + 层 + 添加 + 已配置列表 + 移除）。
「设置」页里原来那两段（文本片段、按应用层）已移除。

### 5. 切层有提示

按应用切层时弹一条通知：`已切到 第 2 层`；离开规则回到基础层时提示 `已回到基础层`。
（受「显示通知」开关控制。）

## v4.5.79 — 文本片段大改：空格触发 / 单一前缀 / 独立页面 / 备注与分组

### 1. 打完触发词按空格就替换

以前只有「Caps+Tab」这一条展开路径。现在在引擎里维护一个"最近敲了什么"的缓冲，
**打完触发词按空格**立刻替换：删掉触发词、插入内容，并按设置决定要不要吞掉那个空格。

- 只在用正常打字时生效：按住触发键（层功能）、带 Ctrl/Alt/Win 的组合、
  回车/方向键都会断词，不会误触发。
- 替换在动作队列线程执行（钩子回调里绝不做几十次 SendInput —— 那会把回调拖过
  系统的 300ms 限制，钩子会被摘掉，这是之前踩过的坑）。

### 2. 前缀符号只认一个，可改、可全角

- 默认 `/`；可以清空（= 直接打触发词）、也可以换成别的符号。
- 勾「用全角符号」后 `/` 按 `／` 处理（中文输入法下打出来的就是全角）。

### 3. 独立页面

侧栏新增「**文本片段**」，位置在「按键映射」和「Qbar 面板」之间
（Qbar 面板里的「文字替换」标签已移除）。

### 4. 备注 + 分组

- 每条片段都能写**备注**，列表里**默认显示备注**（没写才显示触发词）。
- 可以给片段**分组**：编辑器里可选已有分组、也能直接输入新名字；
  列表按分组排序，右侧标出所属分组。

### 验证

- 自检新增 11 条匹配规则断言（前缀命中/不命中、禁用不命中、最长优先、
  全角前缀、可关闭前缀）：`--selftest` **2902 项全过**。
- 页面实测：侧栏顺序 `快速上手 → 按键映射 → 文本片段 → Qbar 面板 …`，
  列表正确列出 `/clp`、`/@@`，进程响应正常。

## v4.5.78 — 自定义按键可以直接从列表挑键（字母/数字/功能键…）

### 需求

「自定义按键」原来只能**按一下**来录目标键。按键被别的程序抢走、或某些键按不到时，
就完全没法设 —— 而这些键的名字本来就是确定的，没必要非得按出来。

### 新增

「按键映射 → 自定义按键」里，「按下要发送的键…」下面多了一个**下拉列表**，
按组列出可以直接选的键（共 79 项）：

| 分组 | 内容 |
|---|---|
| 字母键 | A–Z |
| 数字键 | 1–9、0 |
| 功能键 | F1–F12 |
| 编辑与方向键 | ↑↓←→ / Home / End / PgUp / PgDn / Ins / Del / Backspace / Enter / Tab / Esc / Space |
| 符号键 | - = [ ] \ ; ' , . / |
| 小键盘 | 小键盘 0–9 |

选中即生效（等同于录到那个键），会自动写进配置并显示在右边的键帽上。

### 顺带

自检里两条剪贴板用例（文本还原、文件列表还原）和「读取选区」那条，
在机器上有剪贴板管理器 / 前台被别的程序抢走时会**假失败**。
现在会重试一次，认出来是环境问题就跳过，不再污染结论。

### 验证

- 界面实测：分类「自定义按键」→ 列表里选 **F2** → 键帽显示 `F2`，
  配置落盘为 `action=customKey` `arg={"Key":"f2",…}` ✓
- `--selftest`：**2892 项全过**（连跑两次）

## v4.5.77 — 「清除绑定」没清掉备注

### 现象

一个键设了「输入文本 + 备注」，点「清除绑定」重新设置时：
输入的文字没了，**备注还在** —— 再进「输入文本」页，备注框里仍是旧内容。

### 原因

`OnClearClick` 只清了 `Action` 和 `Arg`，没清 `Note`（备注）。而备注是存在绑定上的，
所以它一直留着，还会显示在键帽上。窗口绑定面板里的「清除」也是同样的写法。

### 修复

- 新增 `AppHost.ClearBinding()`：动作、参数、**备注**一起清；「清除绑定」和窗口绑定的「清除」都改用它。
- 启动时补一次历史数据清理：**没有动作、参数也空、却还留着备注**的绑定 → 清掉备注
  （日志 `清理了 N 个「没有动作却还留着备注」的绑定`）。
- `--dump-bindings` 现在会打印 `note=[…]` 并标出「残留备注」，这类问题一眼可见。
- 新增 6 条自检断言（清除后动作/参数/备注都为空；历史残留备注会被清掉）。

### 在你的真实配置上实测

```text
[WARN] 清理了 1 个「没有动作却还留着备注」的绑定

第 2 层 caps_g  action=doNothing arg=[]  note=[湘桥区人民政府]  ← 清掉
        其余备注（密码 / 手机号 / 邮箱 / 微信 / 重命名 …）原样保留 ✓
残留备注: 0
```

`--selftest`：**2892 项全过**。

## v4.5.76 — 空壳「自定义按键」为什么一直清不掉（根因）

### 现象

按键映射 → 第 2 层 → 数字 2：曾经想改成「自定义按键」，但按 F2 没录成功、也没确定。
之后**无论更新/重启多少次**，点这个键都还是显示「自定义按键 + 按下要发送的键」，且没有具体键。

### 根因

清理逻辑 4.5.73 就写了，但挂在 `ReloadAll()`（托盘「重新加载配置」）里，
而**程序启动根本不走 ReloadAll**（启动是 `App.xaml.cs` 里直接 `SettingsStore.Load()` →
`new AppHost(settings)`）。所以那段清理代码从来没被执行过一次。

用新加的 `--dump-bindings` 直接看你的真实配置，一条就露馅了：

```text
--- 第 2 层「第 2 层」
  caps_2   action=customKey   arg=[]   <<<< 未完成（空壳动作）
```

### 修复

- `AppHost.Start()` 第一件事就调用清理；`ReloadAll()` 里也保留（托盘重载同样生效）。
- 清理只针对**真正没配好**的：`customKey` 没有要发送的键、`typeText`/`winBind`/
  `webPage`/`openFolder`/`openFile` 参数为空 —— 改成「无操作」并写一条日志。
  配置完整的（例如 `caps_3` 的 `ctrl+alt+w`）**原样保留**。
- 新增 `--dump-bindings`：把每一层、每个子层的绑定原样打印到
  `Data\logs\bindings.txt`，以后这类"配置里到底存了什么"的问题一眼就能看。

### 在你的真实配置上实测

```text
[WARN] 清理了 4 个未完成的自定义按键绑定（没有设过要发送的键），已恢复为「无操作」

第 2 层：caps_2  action=doNothing      ← 修好
        caps_3  action=customKey [{"Key":"ctrl+alt+w",...}]   ← 保留
第 3 层：caps_i  action=doNothing      ← 另一个空壳也清了
未完成的空壳动作合计: 0
```

`--selftest`：**2886 项全过**。

## v4.5.75 — 找到真凶：录键窗口被量成 1 像素

### 「点『按下要发送的键』什么都不出现」的真正原因

之前一直以为窗口没弹出来，其实它**弹出来了** —— 只是被 WPF 量成了 **1 × 1082**：
屏幕正中间一条 **1 像素宽的缝**，肉眼完全看不见。日志实测：

```text
捕获窗属性：SizeToContent=Height Width=1 Height=1082.5
捕获窗状态：IsVisible=True 尺寸=1x1082 位置=(960,-1) 焦点=True
```

成因是这个窗口的四个属性凑在一起（分层窗口 + `SizeToContent="Height"` +
`WindowStartupLocation="CenterScreen"` + `ResizeMode="NoResize"`），
WPF 在显示前的测量阶段给出了退化尺寸。

修复：

- 改成**固定尺寸 470 × 360**（`SizeToContent="Manual"`），内容套 `ScrollViewer`
  —— 换语言/换字号时内容变长只会滚动，不会被裁掉。
- 实测：`尺寸=470x360 位置=(725,360) 焦点=True` ✓
- **加两条自检断言**：录键窗口的宽高必须正常（≥200 / ≥120）。
  这类"窗口在、只有 1 像素"的 bug 肉眼极难发现，必须由断言守住。
- 顺带给「发现新版本」窗口加同样的尺寸兜底（它也是分层 + SizeToContent + CenterScreen）。

### 「点一个键，编辑区分类是空的」

自定义按键面板里有**第五个**分类下拉（`CategoryBoxCustom`）。
`BuildCategoryBox()` 只恢复了前四个、`SelectKey()` 也只同步了前三个 ——
所以一进这个面板，分类永远是空的。

修复后实测：选分类 → `CategoryBoxCustom=自定义按键`；重启后 → 仍然是 `自定义按键` ✓

### 其它加固

- 录键统一走 `KeyCaptureWindow.Capture()`：上一次没关掉的窗口先收掉（不再"再点一次没反应"）；
  窗口没显示出来会自动换**朴素窗口**重开，并把状态写进日志。
- `--capture-test`、`--selftest`（**2886 项全过**）均通过。

## v4.5.74 — 全局排查：最后一处模态录键窗

按"同类问题不许再犯"的要求把所有调用点扫了一遍，全项目**用 ShowDialog 打开捕获窗的地方已经清零**。

这一版修的是最后一处：**层设置 → 子层编辑器 → 点「键」** 选子层触发键，
原来还是模态 `ShowDialog`（同样有"看不见的模态窗把程序卡住"的风险），
现在统一走 `KeyCaptureWindow.Capture(...)` 的非模态路径，并支持自定义标题。

| 调用点 | 状态 |
|---|---|
| 按键映射 · 自定义按键 · 按下要发送的键 | 4.5.73 已改非模态 |
| 触发键与层 · 新增触发键 | 4.5.73 已改非模态 |
| 触发键与层 · 修改触发键 | 4.5.73 已改非模态 |
| 宏 · 编辑步骤按键 | 4.5.73 已改非模态 |
| 宏 · 插入按下/抬起 | 4.5.73 已改非模态 |
| **层设置 · 子层编辑器 · 键** | **本版修复** |
| 其余 `ShowDialog`（备份/恢复/密码/文件选择） | 用户显式打开的标准对话框，保留 |

`--selftest`：2884 项全过。

## v4.5.73 — 未完成的「自定义按键」被记住 + 录键窗口卡死

### 问题一：只选了分类就被写进配置

「按键映射」里在分类中点一下「自定义按键」，动作**当场**就写进配置并存盘了 ——
哪怕"要发送的键"和"目标程序"一个都没填。于是退出重进，那个键还显示「自定义按键」，
用户看到的就是"我没设置成功，它怎么记住了"。

修复：

- **选分类不再落盘**：`EnsureCustomKeyAction()` 变成空操作，只有真正设置过参数
  （`SaveCustomSpec`）才把动作写成 `customKey`。
- **启动时清理所有"空壳动作"**：`customKey`（没有要发送的键）、`typeText`、`winBind`、
  `webPage` / `openFolder` / `openFile`（参数为空）统一改回「无操作」，
  并写一条 `清理了 N 个未完成的…绑定` 日志（不静默改数据）。
- 新增 5 条自检断言钉住这套规则（含"真的设过键的要保留"）。

### 问题二：点「按下要发送的键」整个程序卡死、窗口也不出现

捕获窗是用 `ShowDialog()` 打开的**模态**窗口。它一旦因为任何原因没显示出来
（透明窗口 + Owner 不可见时出现过），界面线程就被这个看不见的模态窗永久占住 ——
表现就是"软件直接卡死，识别按键的页面也不出现"，而且日志里什么都没有。

修复：

- 新增统一入口 `KeyCaptureWindow.Capture(...)`：**非模态**打开，结果通过回调返回；
  窗口没出来也只是没出来，主界面照样能操作。
- **5 处调用点全部改用它**（按键映射的自定义按键、触发键新增/修改、宏的按键步骤两处）。
- 窗口改为**屏幕居中**（不再依赖 Owner 的位置），并对重复点击做拦截。
- 打开/关闭都写日志（`打开键位捕获窗（非模态）` / `捕获窗关闭，结果=[…]`）。

顺带把一条会偶发误报的自检（OSD 补间"取到中间帧"）加了"重绘次数"兜底判据 ——
机器卡一下错过采样时不再红。

### 验证

```
--selftest：2884 项全过（连跑两次）
--capture-test：钩子=0 RawInput=4 窗口事件=0，捕获到 capslock ✓
                （这一轮钩子是死的，靠 Raw Input 兜住了 —— 正是想要的效果）
日志：开始录键：已通知宿主暂停吞键 / 结束录键：宿主恢复吞键
```

## v4.5.72 — 自定义按键「按下要发送的键」录不到按键

### 现象

按键映射 → 动作选「自定义按键」→ 点「按下要发送的键」→ **按任何键都没反应**，
窗口还提示"按键钩子没有收到"。

### 原因

捕获窗原来只有三条来源：自己临时装的低级钩子、主程序 Raw Input、窗口内 PreviewKeyDown。
热键搬进宿主进程之后，主程序自己**没有钩子**了；而低级钩子在这台机器上会被系统静默摘掉
（日志实锤：`键盘钩子漏掉了 12 个物理按键（Raw Input 收到了）`），于是三条来源同时失效。

### 修复

1. **捕获窗直接吃宿主进程的按键**：宿主是最小进程、钩子最可靠，它本来就会把 `KEY`
   回传主程序（测试页用），现在同一条流也喂给捕获窗 —— 主程序钩子死了也照样能录。
2. **录键期间宿主不许吞键**：新增控制通道（主程序 → 宿主 `CAPTURE 1/0`）。
   以前录 Caps/Tab 这类触发键时，键在宿主那儿就被吞掉了，捕获窗永远等不到。
   开始录键会写 `开始录键：已通知宿主暂停吞键`，结束再恢复。
3. **录不到时留下证据**：3 秒没收到按键就写
   `录键 3 秒没收到任何按键：钩子=x RawInput=x 窗口事件=x（管理员=…）`，并在窗口里给一句人话。
4. 新增诊断命令 `--capture-test`：走**完整启动流程**（含钩子宿主），打开捕获窗、
   自动注入两个键（含触发键 CapsLock），报告三路来源各收到几次并给结论。

### 验证（本机，完整程序 + 宿主模式）

```
注入后：钩子=4 RawInput=2 窗口事件=0
捕获结果: [capslock]        ← 触发键也能录到（以前会被宿主吞掉）
结论：捕获窗能收到按键 ✓
```

`--selftest`：**2879 项全过**。

## v4.5.71 — 「自定义按键」捕获窗不再依赖全局钩子

### 现象

按键映射 → 选中「自定义按键」动作 → 点「按下要发送的键」，弹窗里**按任何键都没反应**，
日志里只有一条钩子相关的告警。

### 根因（日志直接证明）

Windows 对低级键盘钩子的回调有硬性超时（`LowLevelHooksTimeout`，默认 300ms），
超时会**静默摘掉整条钩子**：句柄还在、`IsHookAlive` 照样 true，但一个键都收不到。
这台机器上确实在发生：

```
08:51:06 [WARN] 键盘钩子已经 10 秒没收到任何按键，改由 Raw Input 触发热键
08:51:12 [WARN] 键盘钩子漏掉了 12 个**物理**按键（Raw Input 收到了）—— 判定钩子被系统摘掉
08:51:24 [WARN] 键盘钩子漏掉了 52 个**物理**按键 —— 重装（第 2 次）
```

主程序的热键早就有 Raw Input 兜底，所以日常使用看起来正常；
但捕获窗**只**依赖自己临时装的那条钩子 —— 钩子一死，它就彻底聋了。

### 修法：三路输入汇合 + 去重

`KeyCaptureWindow` 现在同时接三路来源，统一进 `HandleKey(vk, down)`：

| 来源 | 什么时候生效 | 说明 |
|---|---|---|
| 低级键盘钩子 | 钩子活着时 | 原有路径，能拿到扩展键的原始 VK |
| **Raw Input**（新增） | 始终（只要 `KeyboardDeviceTracker` 注册成功） | 不受钩子超时影响，日志里证明它一直看得到物理按键 |
| **WPF `PreviewKeyDown/Up`**（新增） | 窗口有焦点时 | 完全不依赖任何全局钩子 |

三路之间按 `(vk, 方向)` 40ms 去重（同一物理按键会在几毫秒内被两三路各送一次；
真实自动重复最快约 30ms，不会被误合并）。

钩子装不上时的提示也改了：原来写「无法安装键盘钩子 / 请检查安全软件拦截」，
像是在说功能坏了；现在明确写「已改用窗口内捕获——功能正常」，因为确实还能用。

### 验证

| 项目 | 结果 |
|---|---|
| `dotnet build`（net10.0-windows） | 0 错误 |
| `dotnet publish` 单文件 | 产出 4.5.71.0 |
| 捕获窗在钩子被摘掉的环境下按键 | 设计上由 Raw Input + WPF 两路覆盖（**待用户实测确认**） |
| 三路同时送达同一按键 | 40ms 去重，只定格一次 |

---

## v4.5.70 — 宿主模式补完：纯长按进层 + 测试页实时状态

### 这轮验证抓出的两个真问题

1. **宿主模式下"按住触发键不放"永远进不了层**。
   长按判定本来由界面线程的 `DispatcherTimer` 驱动，而宿主进程**没有 WPF 消息循环**，
   那个计时器根本不滴答 —— 只有"按住的同时再按别的键"（这条判定在钩子回调里）才会进层。
   用户体感就是：按住 Tab 等半天没反应，非得再按一个键。现在宿主用普通计时器每 20ms
   驱动一次（`HotkeyEngine.TickHold()`）。
2. **测试页在宿主模式下是死的**（按键流水、当前层都不动）。
   现在宿主把按键、触发键状态、当前层回传给主程序（`KEY` / `TRIG` / `LAYER` 三种消息），
   主程序只用于**界面显示**，不参与吞键决策。顺带给管道写入加锁（引擎回调线程与
   主循环线程会并发写，`StreamWriter` 不是线程安全的）。

### 验证（本机实测）

| 项目 | 结果 |
|---|---|
| 短按 Caps 翻转 / 再按翻回 | PASS |
| 长按 Caps 不翻大小写 | PASS |
| Caps + Q → Qbar | PASS |
| 长按 Tab 吞键（焦点不动） | PASS |
| 短按 Tab 补发原键（焦点移动） | PASS |
| **纯长按 Tab 500ms → 进第 1 层**（修复点） | PASS |
| **测试页实时显示按键 / 当前层**（修复点） | PASS |
| 长按后松手不补发（大小写不变） | PASS |
| `--selftest` | **2879 项全过** |

## v4.5.69 — 宿主模式的全套回归（把"能用了"变成"验证过"）

### 这一版修的两个真缺口

1. **改设置后宿主不重读**：钩子在宿主进程里，它有自己的配置副本。
   以前改绑定要重启程序才生效。现在宿主每秒看一眼 `settings.json` 的修改时间，
   变了就重读（日志：`钩子宿主：已重读配置（设置文件有更新）`）。
2. **诊断模式也会拉起宿主**：`--selftest` / `--render` / `--diag` 这些跑完就退的模式
   多一个常驻子进程既没意义又制造噪音，现在直接不拉。

### 回归清单（本机实测，全部 PASS）

| 编号 | 项目 | 结果 |
|---|---|---|
| T1a | 短按 Caps 翻转大小写 | PASS |
| T1b | 再短按一次翻回 | PASS |
| T1c | 长按 Caps **不**翻大小写 | PASS |
| T1d | 长按 Caps + Q → 打开 Qbar | PASS |
| T2a | 长按 Tab **不漏**给前台（焦点不动） | PASS |
| T2b | 短按 Tab 补发原键（焦点移动） | PASS |
| T2c | Tab + Q 执行第 2 层绑定 | PASS |
| T3 | 宏录制（宿主模式下仍工作） | PASS（11 事件 / 18 步） |
| T4a | 杀掉宿主 → 主程序自动接管 | PASS |
| T4b | 主程序退出 → 不留孤儿进程 | PASS |
| T5 | 改设置 → 宿主自动重读 | PASS |
| T6 | 普通打字不受影响（Qbar 输入框收到 abc） | PASS |
| T7 | 连续三次启动/退出，每次都是主+宿主两进程、无残留 | PASS |
| T8 | RAlt 触发键（第 3 层绑定） | PASS |
| T12 | 诊断模式不拉宿主、退出无残留 | PASS |
| T13 | 最终版：宿主就绪 + 主进程不装钩子 + Tab 吞键 + Tab+Q | PASS |
| — | `--selftest` | **2879 项全过** |

## v4.5.68 — 钩子搬进独立宿主进程（长按触发键终于不再漏键）

### 决定性证据

用户机器上 `--hooktest`（最小进程）**6/6 正常、回调 2ms**；同一台机器、同一份配置，
完整程序里的钩子却时好时坏。差别只有"进程里还有什么"。

根因：低级键盘钩子的回调是**托管代码**，进程里任何一次 **GC 停顿**（启动期的云同步、
自动备份、界面渲染最容易触发）都会让回调线程停住；超过系统限制（默认 300ms）后，
Windows 会**静默摘掉钩子并丢弃这次输入** —— 句柄还在、线程还活着、状态全正常。

### 修复：钩子宿主进程

启动时先拉起一个**最小进程**（`--hookhost <管道名> <父进程PID>`）：

- 它**不建界面、不做同步/备份、不加载页面**，只装钩子、跑热键引擎；
- 它决定"吞不吞键"（所以长按触发键不会再漏给前台）；
- 需要执行动作时，通过命名管道把动作名发给主程序（`ACT	动作	参数`）；
- 主程序不再装自己的钩子（`HookDelegatedToHost`），各处看门狗也不会再装第二个；
- 宿主装不上钩子会回一条 `HOOKFAIL`；主程序若正在管理员权限下，会自动改用普通权限重启；
- 父进程退出后宿主自己退出（避免孤儿进程抢钩子）。

### 实测（本机，Tab 作触发键）

- 启动日志：`钩子宿主已就绪（PID=…）：钩子由它负责` + `键盘钩子由独立宿主进程负责`；
- **长按 Tab：前台焦点不动（键被吞掉）**；
- **Tab+Q：Qbar 正常弹出**（日志 `动作：qbar`）；
- 杀掉主进程后宿主 1 秒内自己退出，不留孤儿。

### 验证

```powershell
InputPlus.exe --selftest   # 2879 项全过
```

## v4.5.67 — 诊断命令终于"看得见"（窗口型程序的输出问题）

### 现象

按说明在 PowerShell 里跑 `& InputPlus.exe --hooktest`，**一点反应都没有**。

### 原因

本程序是**窗口型 exe**，两个坑叠在一起：

1. PowerShell 对 GUI 程序**不等待**，命令立刻返回，看起来像什么都没发生；
2. 即使等到进程结束，`Console.WriteLine` 也没有控制台可写 —— 输出直接丢掉。

所以诊断结果谁都看不到。

### 修复

- 新增 `CliOutput`：诊断结果统一走它 ——
  ① 从命令行启动时挂上父进程控制台；② **一定**写一份到 `logs\hooktest.txt` / `triggers.txt`；
  ③ **弹窗显示结论**（双击运行也看得到）。
- `--hooktest` 报告更完整：管理员权限、前台窗口、句柄、鼠标钩子、探活、三轮注入增量、
  最长回调，最后给结论；收不到时直接给下一步建议。
- `--dump-triggers` 同样改成弹窗 + 文件。
- README 示例改成 `Start-Process ... -Wait` 并说明原因。

## v4.5.66 — 诊断工具与重装修正（为"钩子收不到键"定位到底）

### 新增诊断命令

```powershell
InputPlus.exe --dump-triggers   # 打印解密后的触发键/层配置，并说明每个键名能否解析
InputPlus.exe --hooktest        # 只装钩子、自己敲两下，3 轮全收到才算钩子正常
```

`--dump-triggers` 解决了一个长期盲区：用户配置是加密的，光看 `settings.json` 根本不知道
"触发键到底配了什么、键名能不能被认出来"。实测用户配置为
`capslock→层1 / tab→层2 / ralt→层3`，Tab 解析成功且匹配 `0x09` —— **配置完全正确**，
问题不在逻辑层。

### 修复

- **重装钩子改为"原地重装"**：线程还活着时不再 `Stop()+Start()` 拉扯
  （`Stop` 最多等 3 秒，等不到就把钩子弄没了，而调用方以为重装成功），
  改为向钩子线程投递 `WM_APP_REARM`，先装新的再卸旧的，没有空窗也不会失败。
- `Start()` 里"旧线程没退就放弃安装"改成"等它退出后继续装"，避免把钩子彻底弄丢。
- 钩子安装日志现在带上桌面信息：`钩子桌面=Default（与输入桌面一致）`，
  一眼能看出是不是装到了别的桌面（远程/锁屏切换后常见）。

### 现在的结论（给排查留档）

- 配置正确、引擎正确（Tab 触发键有 5 条断言钉住）；
- 独立最小进程装钩子：**60/60 正常**；
- 完整程序进程里装钩子：**时好时坏，重装也救不回**；
- 已排除：鼠标钩子、选区监听钩子、界面线程/后台线程、管理员权限、桌面不一致、日志阻塞。

## v4.5.65 — 长按触发键一直输出原键：日志拖死钩子 + 第二个钩子挡路

### 现象

长按 Tab（触发键）不出层、一直输出 Tab；日志里钩子句柄非零、线程活着、探活有响应、
最长回调 0ms，却一个事件都收不到。

### 定位（这次是 A/B 实验逼出来的）

| 实验 | 结果 |
|---|---|
| 关掉选区监听（`CLP_NO_SELECTION=1`）再跑 | 钩子自检 **5/5 全过** |
| 开着选区监听 | **0/5**，每次都是"收不到自己注入的按键" |
| `--tray`（不建主窗口） | 17/17 全过 |
| 只有主窗口 + 选区监听 | 必死 |
| 独立探针程序（无本程序在跑） | 30 秒 60/60 全过 |

两个根因：

1. **日志把钩子回调拖死**。`CoreLog` 每写一行就 `flush` 到磁盘，而钩子回调里
   （切层、执行动作、trace）也会写日志。磁盘一慢（云同步 / 自动备份 / 安全软件扫描），
   回调就卡在 flush 上；低级钩子回调超过 `LowLevelHooksTimeout`(默认 300ms)
   系统会**丢弃这次输入并摘掉钩子** —— 句柄还在、线程还活着，但从此收不到按键。
   而且"最长回调"统计里看不到：卡住的那次根本没返回。
2. **选区监听自己装了第二个 `WH_KEYBOARD_LL`**，而且装在**界面线程**上。
   钩子是串行的，它排在主钩子前面；界面一忙系统就等它、超时后丢弃输入，
   主钩子连回调都进不去 —— 热键全失灵，且任何状态显示都正常。

### 修复

- **日志改为异步**：`Write` 只拼字符串 + 入队（无锁）后立即返回，
  后台泵线程批量写盘并 flush；队列有上限（4000 行），写不过来就丢弃并计数，
  **绝不反压按键路径**。`Flush()`/`Shutdown()` 会同步排空，退出不丢日志。
- **选区监听不再装钩子**：改用已有的 Raw Input 通道（`SelectionWatcher.NotifyKey`），
  全进程只剩一个低级键盘钩子。顺带好处：远程桌面 / 注入输入时取词也照样有效。
- 钩子侧新增"回调卡住"探针（进/出打点 + 看门狗），日志里能直接看到
  `回调卡住=…ms(vk=0x…)`，以后再出现这类问题一眼定位。

### 验证

```powershell
InputPlus.exe --selftest   # 2879 项全过
```

- 干净环境单实例跑 60 秒：钩子自检 6 过 2 败（每次失败都会自动重装并立刻复验成功），
  比修前"0 过 全败"明显好转；失败时日志给出 `回调卡住` 与恢复结果；
- `CLP_NO_SELECTION=1` 与"去掉第二个钩子"两组对照，验证了根因；
- 独立探针：本程序不在跑时 60/60；修前只要本程序在跑，探针 0/60。

## v4.5.64 — 长按 Tab 一直输出 Tab：钩子自愈闭环（探针 / 重装 / 自动重启）

### 现象

把 Tab 设成触发键（长按 200ms 进层），长按 Tab 却**一直输出 Tab**，层根本没切到"能用的状态"。

### 定位（这次是拿日志和实验一步步钉出来的）

| 实验 | 结果 |
|---|---|
| 引擎层：Tab 的每次 down（含自动重复）该不该吞 | **吞**（新增 5 条断言钉住，全过） |
| 独立进程装钩子、自己注入 F24 | **2/2 收到**（环境和装法都没问题） |
| 程序自带的 `--hooktest`（同一个 `KeyboardHook` 类） | **3 轮全过** |
| 完整程序跑起来 30~90 秒后再探 | **时好时坏**，坏的时候重装也救不回来 |
| 主进程钩子已死的同时，另起一个进程装钩子 | **8/8 正常** |

结论：**引擎逻辑没问题，是钩子在长驻进程里会失效**（句柄非零、线程活着、探活有响应、最长回调 0ms，
但一个事件都收不到）。失效期间程序靠 Raw Input 兜底：热键能触发，却**吞不掉**按键 ——
所以层切了、Tab 还在往前台送。这就是"一直输出 Tab"。

### 修复

- **探针不再误判**：`SendInput` 失败（前台是提权窗口时 UIPI 会拒绝注入）以前被静默吞掉，
  于是"注入没成功"被当成"钩子坏了" → 重装 → 兜底接管，一路把正常状态搞坏。
  现在注入失败返回 `null`（结论未知），只记一条 `钩子自检无法进行…`，**不重装**。
- **首次探针推迟到启动后 10 秒**，且第一轮失败只记录、5 秒后复查；连续两轮失败才重装
  （启动那几秒窗口在构建，早探必然误判）。
- **兜底判据收紧**：从"钩子静默 5 秒 + 单个键"改成"**静默 10 秒 + 连续漏掉 3 个键**"，
  避免偶发一次漏键就把热键切到"吞不掉"的模式。
- **重装后立刻复验**：通过就当场恢复（不用等下一个 60 秒），失败继续计数。
- **自动重启自愈**：连续 4 次救不回来，程序**重启自己**（15 分钟内最多一次，诊断模式不重启），
  日志写 `键盘钩子已失效且无法在进程内恢复，自动重启程序以恢复`。依据就是上表最后一行：
  新进程的钩子是好的。
- **钩子线程句柄归属修正**：以前线程退出时按字段 `_hook` 卸钩子，一旦出现"旧线程未退、新线程已装"，
  旧线程会把**新钩子**卸掉 —— 这正是"重装反而更坏"的机制。现在线程只卸自己装的那个句柄，
  并且 `Stop()` 会等线程真正退出、`Start()` 会拒绝在旧线程还活着时装第二条。
- 新增 `--hooktest`：只装钩子、自己敲两下数回调，专门用来区分"钩子坏了"和"别的环节坏了"。

### 验证

```powershell
InputPlus.exe --selftest    # 2879 项全过
InputPlus.exe --hooktest    # 3 轮注入，全部收到
```

- 窗口模式跑 55 秒：探针全过、零重装；
- 制造"钩子失效"时日志依次出现
  `钩子自检失败（…探活=有响应，最长回调=0ms）` → `重装后自检仍然失败` → `自动重启程序以恢复`；
- 重启后的新实例 `--hooktest` 3/3 通过；
- Tab 触发键真机验证：长按 Tab 时前台焦点**不动**（被吞掉），Tab+Q 照常打开 Qbar（日志 `动作：qbar`）。

## v4.5.63 — Tab 触发键长按一直输出 Tab：钩子自检与自愈

### 现象

把 Tab 设成触发键（长按阈值 200ms），长按 Tab 却表现为**一直输出 Tab**，没有切层。

### 定位

先在引擎层把约定钉住（新增 5 条断言）：触发键的**每一次** down（含系统自动重复）
都必须被吞掉，只有短按松手才补发一次原键 —— 这一层本来是对的。

那么问题就在**钩子不在链上**：4.5.62 加的 Raw Input 兜底能让热键"触发"，
但 Raw Input 这一路**吞不掉**按键 —— 于是层切了、Tab 还继续送给前台程序。
本机实测也复现了同样的状态：新起的实例里，钩子连**自己注入的**按键都收不到。

### 修复

- **钩子自检探针**：程序给自己发一个**不带本程序标记**的 F24（0x87，常规程序不认这个键），
  再看钩子有没有收到 —— 这是唯一不依赖"用户按键"的判据（钩子被摘时句柄在、线程活、探活 ping 也正常）。
  启动 3 秒后探一次，之后每 60 秒一次；**收不到就重装**。
- **兜底启用即重装**：Raw Input 兜底一触发就先 `RestartHook()`，装回来就自动交还给钩子（那时按键又能吞了）。
- **看护统计改成包含注入键**：远程会话里每个键都是注入的，只统计物理键的话钩子死了永远不会被重装。
- **连续三次自检失败** → 明确提示「钩子装不上（可能被安全软件拦截）：热键仍能用，但按下的键也会传给当前程序」
  （降级提示只弹一次），日志里有连续失败次数。
- 顺带把一条**自己会假失败**的断言改成可跳过：剪贴板被别的程序长时间占用时，
  "读不到图片"不等于"图片被顶掉"，现在按环境限制跳过。

### 验证

```powershell
InputPlus.exe --selftest   # 2877 项全过
```

- 新增 5 条 Tab 触发键断言：按下被吞 / 进了层 / 自动重复也被吞 / 重复不会反复切层 / 抬起不补发；
- 真机：新实例启动 3 秒后日志出现 `钩子自检失败（启动自检）：钩子收不到自己注入的按键，正在重装`
  —— 说明探针在真实环境里工作，且失败时确实触发了重装。

## v4.5.62 — Caps+Q 唤不出 Qbar：热键改由 Raw Input 兜底

### 现象

用户把 Caps+Q 设成唤出 Qbar，按下后**面板不出现**；进一步的说法是"已经固定的按键功能出问题了"。

### 定位过程

1. **Qbar 本身能开**：设置页「现在试一下」、`--qbar` 启动参数、`Esc` 关掉再开，三种方式都能出窗口；
2. **动作能触发**：引擎级的 Caps+Q 派发在自检里本来就是通过的；
3. 那么问题只可能出在**按键没进引擎** —— 和 4.5.60 宏录制那次是同一个根因：
   远程桌面 / 向日葵的按键是**注入事件**，低级钩子排在别的钩子后面时会被吞掉，
   于是**所有热键一起失灵**，而不只是 Qbar。
   （4.5.60 只把宏录制接上了 Raw Input，热键这条链路没接。）

### 修复

- **热键也走 Raw Input 兜底**：钩子连续 5 秒一个事件都收不到、而 Raw Input 还在报按键时，
  自动改用 Raw Input 喂给引擎；钩子一恢复就立刻交还，正常情况下完全不走这条路
  （所以不会出现"一个键触发两次"）。日志里会有一条
  `键盘钩子已经 5 秒没收到任何按键，改由 Raw Input 触发热键（远程桌面 / 注入输入时是正常的）`。
- **Qbar 打开路径加固**：以前 `_qbar` 字段在窗口关闭后不清空，
  和当年计算器同一个坑（`Show()` 一个已关闭的窗口会抛异常 → 什么都不弹）。
  现在关闭即清空、打不开就重建并重试、两次都失败会弹提示并写日志，不再静默。
- 顺带修了两条**自检自己的假失败**：机器上有别的程序把窗口停在 `(-32000,-32000)` 时，
  窗口点选的用例会拿到那个离屏窗口去命中中心点，结果恒为 `0x0`。现在只挑屏幕内的窗口。

### 验证

```powershell
InputPlus.exe --selftest   # 2872 项全过
```

- 兜底判定（纯函数）：钩子刚有事件不接管 / 静默不足 5 秒不接管 / 超过 5 秒接管 / 没记录过钩子活动不动手；
- 兜底端到端：钩子静默 6 秒后喂入 Caps+Q，**确实执行了 `qbar` 动作**、计数在涨；
- 真机：钩子静默 12 秒后注入 Caps+Q → **Qbar 窗口出现**（窗口列表里多出 `Qbar`）；
- Qbar 连开两次：设置页按钮 → `Esc` 关闭 → 再点，第二次照样弹出。

## v4.5.61 — 片段选程序、宏固定延迟、删掉组合键

### 文本片段：程序范围可以直接选

以前只能手打进程名，还得知道 `idea64.exe` 这种名字。现在三个入口：

- **「选择程序…」**：从文件管理器挑一个 exe，自动取文件名填进范围；
- **「点选窗口」**：鼠标变十字准星，点一下目标窗口就取到它的程序名
  （和「按键映射 → 窗口绑定」同一套点选窗口，`Esc` 取消）；
- 直接打字仍然可用；重复的程序自动去重（`code.exe` / `CODE` 视为同一个）。

另加一个 **「填入示例」**：一键把 `;mail → someone@example.com` 填进表单，
让用户先看到"能用的样子"，再照着改。

### 宏：固定延迟

「宏」页录制条下面新增「固定延迟」勾选 + 毫秒输入（默认 120）：

- 勾上：录到的**每个按键之间**都用这个固定值 —— 适合"点一串按钮"这类操作，
  回放节奏稳定，不受手抖影响；
- 不勾：仍按真实间隔录（最小 15 ms），和以前一致；
- 设置存在 `Global.MacroFixedDelayMs`，重启后保留。

### 组合键（两键同按）：移除

这个功能使用门槛高（两个键都要先配过、还有 70ms 扣键延迟），实际用的人很少，
而且和双击动作、子层修饰键三者叠加时容易互相干扰。整体删除：
模型 `ChordRule`、引擎里的扣键/补发状态机、设置页整段界面、分享码字段、
规则体检里的四条相关检查、6 条自检，全部清掉。
老配置里残留的 `Chords` 字段会被 JSON 解析忽略，不影响加载。

### 验证

```powershell
InputPlus.exe --selftest   # 2862 项全过（净 -8：删掉组合键 14 条，新增固定延迟 4 条 + 范围合并 6 条）
```

- 固定延迟：断言每个等待步骤都等于设定值，且键步骤没被吞；
- 程序范围合并：空列表 / 重复（大小写、无 `.exe`）/ 追加 / 空输入四种情况；
- 真机 UI 自动化：点「填入示例」后触发词、内容、备注都被填好；
  点「点选窗口」出现「点击要绑定的窗口」提示，`Esc` 能取消；设置页已无「组合键」按钮。

## v4.5.60 — 远程桌面（向日葵）录制宏

### 问题

用向日葵远程操作时「开始录制」后一个键都录不到。日志里只有 `宏录制开始`，之后没有任何按键记录 ——
但**同一个键能正常打进记事本**，说明输入进了系统，只是没进本程序。

### 原因

低级键盘钩子（`WH_KEYBOARD_LL`）在链里排得不靠前时，**注入的**按键会被前面的钩子吞掉：
远程桌面、向日葵、ToDesk 送进来的键全都是注入事件。所以不是"没实现"，而是这条路对这类输入不可靠。
（本机排查时的证据：钩子累计事件数在录制期间**零增长**，而 Raw Input 同期收到了全部按键；
钩子线程探活正常、回调耗时 < 30ms —— 排除卡死与超时摘钩。）

### 修复

- **录制接入第二路来源：Raw Input**。它拿的是输入设备的原始事件，注入/远程输入一样能收到。
  两路都到的情况按 `vk + 方向 + 80ms` 时间窗去重，不会把一个键记成两个（有自检钉住）。
- **停止时把两路分开记账**：`录制到 N 个事件（钩子 H / Raw Input 补录 R）` ——
  以后再看日志就能立刻判断是"钩子没收到"还是"根本没敲键盘"。
- **钩子探活**：录制前 ping 一次钩子线程（`钩子响应=正常/无响应`）。
  句柄在、`IsHookAlive` 为 true 并不代表还在收键 —— 被系统摘钩或线程卡死时两者都还是 true。
- **回调耗时统计**：单次回调超过 30ms 记一条警告（超过 300ms 系统会直接摘钩，
  这正是"组合键突然全失灵"的经典成因）。
- **钩子流量看护**：Raw Input 收到、钩子却连续漏掉 12 个**物理**按键时，判定被摘钩并重装
  （一场会话最多两次）。远程/注入输入不计入这个判断，不会误报。

### 验证

```powershell
InputPlus.exe --selftest    # 2863 项全过（新增 7 条去重/补录断言）
```

- 注入按键模拟远程输入：钩子 0 个、Raw Input 6 个 → **生成 12 步宏并正确落盘**；
- 去重：钩子与 Raw Input 同时到同一个键，只记一次（`1/1`）；
- 时间窗外（> 80ms）的连按不会被误判成重复。

## v4.5.59 — 功能完备性审视（第一轮）：空参数不再静默成功

> 只修"按下去没反应"这类问题，并清掉几处"存在但不生效"的配置项。
> 不改配置结构（只是少写了几个本来也没人读的字段），老配置照常加载。

### 问题

按下绑好的「直达文件夹 / 直达文件 / 直达网址 / 输入一段文字 / 运行程序」，
**什么都没发生**：没有窗口、没有提示、也没有失败记录。日志里反而记了一条
"动作：openFolder" 的成功行 —— 出问题时完全查不出原因。

### 原因

这些动作的参数（网址、路径、文字）是用户在「按键映射 → 编辑绑定」里填的，
可以留空。原先的实现是"参数为空就 `return`"，而且是**两层都这么写**：

- 动作目录里：`a => { if (!empty) ctx.OpenFolder(a); return true; }` —— 返回成功；
- 实现里：`OpenFolder()` 开头 `if (target.Length == 0) return;` —— 静默返回。

于是整条链路既不做事也不报错，上层还以为执行成功了。

### 修复

- 新增 `ActionContext.MissingArg(what)`：告诉用户"这个键还没填 X，去「按键映射」
  里选中它、在右边填上"，并返回 **false** —— 失败通知（Toast + 日志）随即走一遍。
- 六个动作接上它：`webPage`、`openFolder`、`openFile`、`typeText`、`runProgram`、
  `openUrl`。参数非空时行为不变（走原来的执行路径）。
- 自检加 9 项：六个动作的空参数必须"有提示 + 判失败"；三个"有参数要真的执行"
  （用拦截器验证，不真的开窗口）。

### 顺带清掉"存在但不生效"的配置

- `Qbar` 里 7 个只写不读的样式字段（`BorderColor` / `BorderRadius` / `TextColor` /
  `ListFont` / `ListFontSize` / `ListBackgroundColor` / `ListTextColor`）：
  它们是上游 CapsLock+ 的 QStyle 遗留，新版面板样式全部走主题，这些字段没有任何
  读取方 —— 接线的人会以为改它们有效。现在删掉，只保留真正生效的 `AccentColor`。
- `Global.EnableTabScript`（"Caps+Tab 计算器/热字串开关"）：同样没人读。
  Caps+Tab 是否生效本来就由"这一层绑没绑 `tabScript`"决定，多一个全局开关只会
  让人以为它管用。删掉。
- 旧版 ini 导入里对应的一行、设置页里对 `BorderColor` 的多余写入、成了孤儿的
  `ToHex()` 一并删除。

### 顺带修的自检噪声

剪贴板自检偶发失败（`CLIPBRD_E_CANT_OPEN`）：断言里的"详情"是**立即求值**的，
其中 `Clipboard.GetDataObject()` / `GetFileDropList()` 没兜异常，别的程序正好占用
剪贴板时就会变成一条假崩溃。现在这些读操作都有安全包装，连跑多次稳定。

### 验证

- 编译 **0 警告 0 错误**；
- `--selftest` 2818 项全部通过（连跑两次一致）；
- 37 张界面出图复核（Qbar 页仍正常显示"共 299 项"与配色面板）；

### 第二轮：拆掉"窗口槽位"这套死代码（运行时零调用）

上一版把界面的槽位入口换成了「按程序绑定」，但**底层实现没删**：
`Bind(slot)` / `Activate(slot)` / `BindByExe` / `BindWindow` / `GetOrCreate` /
`DescribeSlot` / `Unbind` / 槽位版 `LaunchAndTrack`，加上 `WinBinding` 模型和
`Settings.Bindings`（每个用户的配置里还躺着 10 个空槽位）——
**运行时一处都没调用**，只有自检在调。

危害不是"多几行代码"，而是：

- 自检里两条检查（"拒绝绑定自身""拒绝不存在的路径"）测的是**死代码**，
  给人一种"窗口绑定这块有覆盖"的错觉；
- 「导出配置」里有一组叫 **「窗口绑定 — 10 个窗口槽位绑定的程序」**，
  用户勾了导出、换机导入，以为槽位能带走 —— 其实那组数据从来没被用过；
- 后来的人看代码会以为还有第二个入口（"也许某处还在用槽位？"）。

这一轮清掉：

- `WindowBindingService` 只剩真正在跑的 `ActivateExe`（按 exe 路径：切过去 /
  已在前台则最小化 / 多窗口循环 / 没开就启动并等窗口出现）；
  它**不再持有 AppSettings 引用**（当初为"配置被整体替换后读旧对象"加的委托
  也随之不需要了）。
- 删 `WinBinding` / `WinBindMode` 模型与 `AppSettings.Bindings` 字段；
  老配置里的这个键会被 JSON 反序列化直接忽略，不影响加载。
- 「导出配置」去掉那组幽灵分组；导入老备份时该键自然被跳过。
- 两条测死代码的自检改成测**真实入口**：空路径要提示"还没选要绑定的程序"、
  不存在的 exe 要提示"程序不存在"、程序没开时会用拦截器验证"去启动它"；
  另加一条"WindowBindingService 不再依赖设置对象"钉住新结构。

净变化：**-465 / +93 行**，自检 2816 项全过。

### 第三轮：审视结论 + 又抓到一个"只写不读"的开关

**审过、没问题、不改的地方**（记录下来免得以后再查一遍）：

- Qbar 的 9 种结果类型（command/search/web/run/window/math/clipboard/file/action）
  在 `QbarService.Execute` 里**都有分支**，按回车不会出现"选中了却没反应"。
- 「发送按键到应用」的四个开关全部生效：要发的键、管理员启动（含 UAC 取消识别）、
  窗口出现后额外等待、发送前是否切前台 —— 逐一对照过 `CustomKeyRunner`。
- 全部 XAML 里的 `<Button>` 都挂了 `Click`/`Command`（扫描 0 例外）；
  UI 代码里没有空实现的事件处理方法。

**修的问题：**

1. 自检里有一条**永真断言**：
   ```csharp
   Check("QbarItem 构造接受 showIcons 参数",
       typeof(Window).Assembly != null);   // 占位，真正的验证在下面
   ```
   注释说"真正的验证在下面"，但下面根本没有 —— 典型的假覆盖。
   现在换成真断言（「显示图标」默认开启）。这类"看着有测试其实没测"的断言
   比没有测试更糟：它会把一个真实缺陷藏起来。
2. `Qbar.TextFont` 是第 8 个"只写不读"的配置项（上一轮删了 7 个同类）。
   界面上没有入口、代码里没有读者，删掉。
3. `Global.LastUpdateCheck` 一直只写不读（存了但从不显示），
   用户没法判断自动更新到底跑没跑。现在「关于 → 更新」里版本号下面多一行
   **「上次检查：14:22:31」**，没检查过时显示「还没检查过更新」，
   手动点「检查更新」后立即刷新。
4. 顺带补了 6 条缺失的英文译文（上一轮"参数没填"提示的 4 条 + 本轮 2 条），
   `tools/i18n.py check` 从「缺 6 条」变成 **0 缺失**。

### 验证

- 编译 0 警告 0 错误；`--selftest` 2816 项全过；
- 出图复核：关于页版本号下方正确显示「上次检查: 11:40:53」（未检查过时显示「还没检查过更新」）；
- `tools/i18n.py check`：源码 2050 条原文，en-US 2099 条，缺译文 0。

### 第四轮：`--diag` 会冤枉安全软件

用户报"组合键没反应"时，`InputPlus.exe --diag` 是第一道诊断。它原来的实测段是：

    【实测】请在 8 秒内随便敲几个键（建议敲一下 CapsLock）…
      收到按键事件：0 个
      ✗ 一个都没收到 —— 全局键盘钩子收不到任何按键。
        请检查：是否有安全软件（火绒、360、卡巴斯基等）拦截了键盘钩子…

问题在于**它没法区分"用户没敲"和"敲了但收不到"**。用户去倒了杯水、或者没看懂要按，
报告同样会斩钉截铁地说"钩子收不到任何按键，去查杀毒软件"，退出码 1。
这种假警报比不给结论更糟：用户会去卸安全软件、改系统设置，问题依旧。

现在分两步：

1. **自动验证链路**：临时关掉干跑（`--diag` 属于 DryRunFlags，否则注入会被自己拦掉），
   用 `SendInput` 连发 3 次 F24（6 个事件；F24 没有任何程序会响应），
   泵 800ms 消息后统计钩子收到几个。收到 → 结论「钩子链路正常」，**<1 秒出结果**，
   不再让用户干等 8 秒。
2. **只有自动验证失败才等人工按键**，并区分两种结论：
   - 人工按键也收不到 → 钩子真被挡住了（原来的那四条排查建议）；
   - 人工按键能收到 → 「钩子本身正常，只是程序化注入被挡了」，
     并说明这只影响「输入一段文字 / 发送按键」，不影响手敲组合键。

实测：本机 `--diag` 现在输出「自发按键收到：6 / 6 个 ✓ 钩子链路正常」，退出码 0。

### 顺带

- 自动更新的「校验失败」提示原来是两个 `Loc.F` 拼句子
  （`"…（期望 {0}…，"` + `"实际 {0}…）"`），译文只要有一半没跟上就会出现半个括号。
  合成一句：`"校验失败，文件可能已损坏（期望 {0}…，实际 {1}…）"`。
- 审过、结论正常、不改：自动更新的选包打分（四种系统 × 架构用真实资产名逐一验证过）、
  SHA-256 校验（GitHub 的 `sha256:` 前缀会被剥掉再比，不一致就删文件并报错）、
  以及 `--selftest / --render / --render-diag / --osd / --reveal / --webdav-test` 等开关。

### 第五轮：选错文件会把配置冲成默认 + 宏失败不再静默

**1）「从备份恢复」选错文件 = 配置被冲成默认（数据丢失）**

恢复路径原来的"校验"只有一条：能反序列化成 `AppSettings` 就算合法。
可**任何 JSON 都能反序列化进去**，缺的字段静默变默认值。于是：

- 用户把「导出配置」的文件（`kind: clp-config`）选进来 → 按键、层、宏全变默认；
- 手写的 `{"Global":{"Theme":"dark"}}`、别人机器的 `settings.json` 同理；
- 界面还会显示「恢复完成 ✓」，用户以为一切正常。

现在两道判据（都在 `Normalize` **之前**，否则补完默认值就再也判不出"空"）：

1. `kind = clp-config` → 明确告知「这是导出文件，请到『同步与备份 → 导入配置』用它」；
2. 结构上什么都没有（无按键 / 层 / 触发键 / 宏 / 搜索项）→ 判定"不是备份"，拒绝并说明。

配套：恢复前的"自保备份"如果没写成，提示语会**明说**这次恢复不可撤销
（以前那句提示直接消失，用户以为还有退路）。

**2）宏播放失败不再静默继续**

`macro:<id>` 这个动作以前无条件 `return true`。后果：宏 A 里放一个
"执行内置动作 = 播放宏 B"的步骤，而 B 已被删除 / 是空宏 / 正在播放时，
A 会**当作成功继续往下做**，用户只看到 A 少做了一半。

现在 `PlayMacro` 返回"是否真的开始播放"，动作如实上报；宏会在那一格中止并说明原因。

### 验证

- 编译 0 警告 0 错误；`--selftest` **2823 项全过**（新增 7 条：
  导出文件被拒、空 JSON 被拒、拒绝时本机设置未改动、不存在的宏返回失败、
  空宏返回失败、提示文案正确……）；
- 英文译文补齐，`tools/i18n.py check` 缺 0 条。

### 第六轮：剪贴板页的「粘贴」其实是粘给自己 + 文档图一直是错的

**1）设置页的「粘贴」按了没反应**

「剪贴板」页每个槽位下面有「粘贴」「清空」。但点按钮时前台窗口**就是设置窗口自己**，
`Paste(slot)` 发出去的 Ctrl+V 落在设置页上 —— 页面上没有输入框，等于什么都没发生。
用户只会觉得"点了个按钮，没反应"。

改成 **「复制」**：把槽位内容放进**系统剪贴板**（关掉设置页按 Ctrl+V 就行，
也不受前台窗口影响），并在页头加一行说明。历史记录的双击也一样
（原来双击是"粘给自己"，现在是复制走）。
真正"粘到刚才那个窗口"的能力在剪贴板历史浮窗里（它先 Hide 自己再粘贴，逻辑是对的）。

**2）`docs/screenshots/clipboard.png` 一直是错的（渲染覆盖）**

出图工具先按页面名渲染 `clipboard.png`（剪贴板**设置页**），随后那段
"剪贴板历史"浮窗也 `Save(..., "clipboard.png")` —— **同名覆盖**。
于是文档里那张"剪贴板"截图其实是浮窗，设置页从来没进过文档。
浮窗改存 `clipboard-history.png`，并重新生成 `docs/screenshots/clipboard.png`。

**3）导入配置后提示"指向缺失宏的按键"**

分组是按项导出的：按键里存的是 `macro:<id>` 引用，宏定义在「宏」那一组。
只勾「按键映射」时，导入后那些键按下去只会得到"宏不存在"，很容易被判成"导入坏了"。
现在导入完成会数一下并提示：`⚠ 有 N 个按键指向本机没有的宏（大概是没勾「宏」那一组）`。

### 验证

- 编译 0 警告 0 错误；`--selftest` **2829 项全过**（新增 6 条：缺失宏计数、
  空槽位复制、复制到系统剪贴板后系统剪贴板内容正确……）；
- 出图复核：`clipboard.png` 现在是设置页（「复制」「清空」按钮 + 说明行），
  浮窗单独输出为 `clipboard-history.png`；
- 英文译文补齐，`tools/i18n.py check` 缺 0 条。

### 第七轮：导入配置"文件里没有的项"会把本机清空

`ExportImport.Apply` 的做法是：先按分组挑出"数据里有的键"反序列化，然后
**按分组允许的所有键逐个赋值**：

```csharp
case nameof(AppSettings.Keys): settings.Keys = merged.Keys; break;
```

问题在于 `merged` 里**缺失的字段是默认值**（`Keys` = 空列表、`Qbar` = 全套默认外观）。
所以只要导出文件里没有这个键（老版本导出、手改过的文件、别的工具生成的），
导入就会把本机对应的内容**清空成默认**，而且界面上显示"导入成功 ✓"。

修复：只覆盖"数据里真的有"的键 —— `if (!filtered.ContainsKey(key)) continue;`。
文件里有 Layers、没有 Keys 时，Layers 照常生效、Keys 原样不动。

### 本轮审过、结论正常的地方

- 「设置」页 61 个事件处理：**没有**"改了设置却不保存"的（`Save()` → `SaveSettings()` 全接通）；
  管理员模式开关会讲清代价、同步切换自启载体、并问要不要立刻重启。
- 「快捷键速查」的搜索同时匹配**组合键 / 标题 / 说明**（搜 "Ctrl" 或 "粘贴" 都能命中）。
- 「按键测试」页订阅的是 `Engine.KeySeen`（只对真实按键触发），"复制诊断"有异常兜底。
- 动作目录的 18 个分类由 `Items.Select(Category).Distinct()` 生成，新增动作不会"绑不到"。
- 云端与本地保留策略：**永远至少留最新一份**（`tooOld` 跳过 index 0），清理失败只记日志、不影响同步结果。
- 英文模式下 `--render-diag` 的"未翻译"审计只剩品牌名、文件路径、示例查询词
  （都是数据，不是漏翻），实际文案缺 0 条。

### 验证

- 编译 0 警告 0 错误；`--selftest` **2831 项全过**（新增 2 条：缺 Keys 不清空、同批 Layers 生效）。

### 第八轮：删触发键会让"整层快捷键"静默失效

「触发键与层」页的「删除」只删触发键，**那一层的按键绑定原样留着** ——
本来是好事（不该顺手删数据），但用户点"删除"时的预期往往是"这一层不要了"。
删完的结果是：整层快捷键全部按不出来，界面没有任何提示，
绑定还躺在配置里，谁也想不到是"没有键能进这一层了"。

现在有绑定时先问一句，并说清楚后果与恢复办法：

    第 2 层还有 12 个按键绑定。

    删掉这个触发键后，这一层就进不去了（绑定不会丢，
    以后给第 2 层再加一个触发键就能恢复）。

    确定删除吗？

（只有 1 个触发键时仍走原来的"至少保留一个触发键"提示，不会再叠一层确认。）

### 本轮审过、结论正常的地方

- **Qbar 的 chip 不会粘连**：`Open()` 一开始就 `ClearChip()`；输入框清空后按退格会把
  标签还原成文字（`RemoveChip`）；点标签上的 × 也是同一条路。
- **窗口点选浮窗**排除四类目标：无效/隐藏/最小化、本进程自己、系统壳窗口
  （桌面、任务栏）；取消键（Esc/右键）与"点一次即提交"都在自检里有钩子。
- **「恢复默认按键」的承诺与实际一致**：只动基础层，用户自定义的组合键会**追加保留**
  （`ResetLayerOne` 里 `preset.All(...)` 的过滤），其它 9 层不动，而且要求
  `AppDialog.ConfirmDanger` 二次确认。
- **层页跳转到按键映射会真的切层**：`SelectKeysLayer` 对"页面还没创建"用
  `_pendingKeysLayer` 兜住，并用 0（而不是 1）当"无待处理项"的哨兵 ——
  注释里记着这正是当年"点第 1 层编辑却不切层"的坑。
- **第 1 层绑定的两份引用**：`Normalize` 保证 `Settings.Keys` 与 `Layers[0].Keys`
  是**同一个 List 对象**，不会出现"改了一份、另一份没变"。

### 验证

- 编译 0 警告 0 错误；`--selftest` 2831 项全过；
- 出图复核「触发键与层」页（38 张）；
- 英文译文补齐（这次又踩到 i18n 工具的坑：带 `\n` 的 `Loc.F` 会被当成**一条**含换行的
  key，得按它提取的原文整条加），`tools/i18n.py check` 缺 0 条。

### 第九轮：首次引导里的两个问题（自启方式 + 品牌名）

**1）引导页的开机自启只写注册表，不管是不是管理员模式**

`OnboardingWindow.Finish()` 调的是 `StartupManager.SetEnabled(...)`（只写 HKCU Run 键），
而设置页和启动时用的是 `StartupManager.Sync(enabled, adminMode)`（管理员模式改用计划任务，
登录静默提权、不弹 UAC）。于是**在管理员模式下走完引导**，用户拿到的是一个
"每次登录都要点一次 UAC"的自启项 —— 与设置页的承诺正好相反。

改成和设置页同一个入口 `Sync(startup, RunAsAdmin)`。

**2）欢迎页标题写的是"欢迎使用 CapsLock+"**

这是**上游项目**的名字。第一次打开本程序的用户会以为装错了软件。
改成 `Loc.F("欢迎使用 {0}", AppInfo.ProductName)` → "欢迎使用 Input Plus"。
（README / 关于页里对上游的署名是另一回事，那里应该写 CapsLock+。）

**3）顺手把首次引导纳入出图流程**

`--render` 从来不渲染 `OnboardingWindow` —— 全程序唯一"第一次打开就会看到"的窗口，
改坏了没人发现。现在输出 `onboarding.png`（本次 39 张）。

### 验证

- 编译 0 警告 0 错误；`--selftest` 2831 项全过；
- 出图复核 `onboarding.png`：标题已是"欢迎使用 Input Plus"，布局正常
  （左品牌区 + 右方案选择 + 底部步骤点/跳过/下一步）；
- 英文译文补齐，`tools/i18n.py check` 缺 0 条。

### 第十轮：浮层定位补上"越界夹取"，并第一次有了测试

Qbar 与 Toast 的落位逻辑（`ScreenPlacement`）一直是**没有测试**的：只在
"200% 单屏"这台机器上肉眼看过。它的算式本身没错，但缺一个保护 ——
**窗口比目标显示器的工作区还大时**（小副屏 + 大浮层、或者换屏后缩放变高），
`work.Right - w - mx` 会算出负数，整个浮层跑到屏幕外，用户以为"按了没反应"。

这轮做了两件事：

1. 把落位算式拆成纯函数 `ComputePoint(anchor, work, w, h, mx, my)`，
   并加上**夹取**：宁可贴到工作区左上角，也不许跑到屏幕外；
2. 给它补 6 条自检 —— 普通主屏的三种锚点、**负坐标的左侧副屏**、
   窗口大于工作区、窗口刚好占满工作区。

这样"混 DPI / 负坐标多屏"这类只在自己机器上看不出来的问题，以后改一行就能被测试拦住。

### 验证

- 编译 0 警告 0 错误；`--selftest` **2837 项全过**（新增 6 条）；
- 出图 39 张（Qbar / Toast 仍然正常落位，日志里没有"浮层定位失败"）。

### 第十一轮：录制悬浮条和提示条"说自己点击穿透，其实没有"

两个浮层的 XAML 都写着 `IsHitTestVisible="False"`，注释还写着
"刻意做成点击穿透……能点的话会挡住用户真正想点的东西"。

**但 `IsHitTestVisible` 只让 WPF 内部不做命中测试 —— 窗口本身照样收鼠标消息。**
真正的点击穿透要设 `WS_EX_TRANSPARENT`（OSD 早就这么做了，这两个漏了）。后果：

- **录制悬浮条**在屏幕顶部居中，正好压在浏览器标签栏那一带，而它一挂就是整个录制期间
  （几十秒）。用户想点标签，点了没反应 —— 只会以为程序卡死。
- **提示条**是 Topmost 压在右下角，弹出的那一两秒里那个位置点不动
  （任务栏、编辑器状态栏都在那儿）。

修复：新增 `Core.Windows.OverlayWindowStyle.Apply(window, what)`，
统一设 `WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW`，
在 `OnSourceInitialized` 里调用（此时句柄已建好）。顺带 `IsClickThrough(hwnd)` 供自检断言。

新增两条自检：
- 「录制悬浮条是点击穿透窗口」
- 「提示条是点击穿透窗口」

### 验证

- 编译 0 警告 0 错误；`--selftest` **2839 项全过**；两条新断言实测通过
  （改之前这里会是红的，这也是为什么这次能确定问题真实存在）。
- 出图 39 张正常。

### 第十二轮：加了 `--help`（顺手被新断言抓出一个漏写）

程序有十来个诊断开关，其中 `--pick-test`、`--osd-hold`、`--svg2png` 连 README 都没写。
用户报"组合键没反应"时我们常说"跑一下 `--selftest`"，但他不知道该跑哪个、参数怎么给。

现在：

    InputPlus.exe --help

输出完整用法（自检 / 诊断 / 出图 / 界面各一节），退出码 0。

两个细节：

- 本程序是 **WinExe**（没有自己的控制台），`Console.WriteLine` 默认什么也看不到 ——
  从 cmd 里跑 `--help` 的人会以为命令没执行。所以先 `AttachConsole(父进程)`，
  实在没有（双击启动）就把用法写进数据目录的 `usage.txt`，日志里留一行路径。
- `--help` 放在**单实例与启动密码之前**：否则主程序开着时会被单实例判掉、
  设了启动密码还会要求先输密码 —— "看帮助"不该被任何一道门拦住。

顺手加的断言（把"用法表"和"开关清单"钉在一起）：

    [PASS] 用法说明覆盖所有诊断开关
    [PASS] 用法说明覆盖所有干跑开关

第一条**当场就红了**：`--svg2png`（批量转 SVG 图标，维护图标表时用）没写进用法表。
补上之后转绿 —— 这类"清单与文档不同步"的问题，以后加开关就会立刻被拦住。

### 验证

- 编译 0 警告 0 错误；`--selftest` **2843 项全过**（+4）；
- `--help` 实测：控制台输出完整用法、`usage.txt` 生成、退出码 0。

### 第十三轮：关掉「关闭时最小化到托盘」后，点 × 程序其实没退

设置项的注释写得很清楚：`CloseToTray` = "主窗口关闭时最小化到托盘**而不是退出**"。
也就是说关掉它以后，点 × 应该**退出程序**。

但 `OnClosing` 只处理了"最小化到托盘"那一支，另一支**什么都不做**：

```csharp
if (CloseToTray && !Exiting) { e.Cancel = true; Hide(); }   // 只有这一支
```

而 `ShutdownMode` 是 `OnExplicitShutdown` —— 没有任何人调 `Shutdown()`。
结果：窗口消失了，**托盘图标和键盘钩子都还在跑**。用户以为自己退了程序，
按住 CapsLock 依旧满屏快捷键，而且找不到进程。

修复：关掉托盘开关时，`OnClosing` 调 `ExitApp()`（落盘、统计落盘、托盘销毁、
退出同步都走那一条统一出口），并取消本次 Closing 避免窗口先关。

实测（同一个 exe、同一份配置）：

| 配置 | 点 × 之后 |
|---|---|
| `CloseToTray: false` | **0.3 秒退出**，日志出现"选区监听已停止 / 已回收空闲内存页" |
| `CloseToTray: true` | 进程继续驻留托盘（符合预期） |

新增 3 条自检把判断钉住（开着托盘不退出 / 关掉托盘要退出 / 退出流程中不重复触发）。

### 验证

- 编译 0 警告 0 错误；`--selftest` **2846 项全过**（+3）；
- 上面那组真实启动/关闭的对照实验（改之前 `CloseToTray:false` 那个用例 10 秒都不退出）。

### 第十四轮：宏录制"没反应"、文本片段重做

**宏录制**：用户报"点开始录制完全没生效"。日志里只有一行 `宏录制开始`，之后没有任何按键记录 ——
说明事件压根没进录制器。这里能改的不是"再造一个录制器"，而是让这条链路**不再可能静默失败**：

| 改动 | 效果 |
|---|---|
| 启动日志如实反映钩子状态 | 以前 `SetWindowsHookEx` 失败也只写"键盘钩子已启动"，从日志看不出问题；现在会写 ERROR 并提示跑 `--diag` |
| 开始录制前先自愈钩子、并记录真实状态 | 日志变成 `宏录制开始：钩子=正常/失效，引擎=启用/已暂停，已挂到引擎=是/否，钩子累计收到=N` |
| 停止时对照钩子事件数 | `宏录制结束：录制到 N 个事件，钩子期间累计增加 M 个` —— M>0 而 N=0 是"没挂上"，M=0 是"钩子没收到键"，一眼分清 |
| 钩子失效时立刻 toast | "键盘钩子没在工作，这次录制收不到按键 —— 到「测试」页看钩子状态，或运行 --diag" |
| 3 秒还 0 事件就改文案 | 从干等的"等待第一个按键…"变成"还没收到按键 / 钩子没工作"两种明确说法 |
| 停止时一个键都没录到 | 除状态行外再弹一条 toast（小字容易被忽略） |

**文本片段**（原来"几乎没有实现"）：

- **修掉短触发词抢占长触发词**：配了 `;m` 之后再配 `;mail`，`;mail` 永远触发不了 ——
  因为缓冲一到 `;m` 就命中。现在命中时若存在更长候选，会**等 120ms** 再展开；用户接着打就自动让位。
- **触发词可停用**：新增 `Enabled`，列表里勾选框一键开关（以前临时不用只能删掉）。
- **点行即编辑**：点列表任一行把内容载回表单，按钮变「保存修改」，另有「取消编辑」。
  以前只能"重新输一遍同样的触发词"来覆盖，而且覆盖是**静默**的。
- **重复触发词要先确认**："已经有触发词为 ;mail 的片段了，要用现在的内容覆盖它吗？"
- **备注**：模型里一直有 `Comment` 字段，界面从来没暴露过；现在能填、列表里显示。
- **触发词即时校验** + **前缀冲突提示**（"它同时是 ;sig 的前缀…"）。
- **试算框**：随便打一段（例如 `;mail`），立刻说明会展开成什么、或者为什么没命中
  （被程序范围挡住 / 被停用 / 触发词不合法），不用真的去敲。
- 两行小标签（触发词 / 展开内容）：原来两个空框长得一模一样，只能靠 ToolTip 分辨。
- 分享码带上 `comment` 与 `enabled`；导入时不再把备注写成硬编码的英文 "import"。

### 验证

```powershell
InputPlus.exe --selftest   # 2856 项全过（新增 8 条片段断言 + 3 条录制提示断言）
```

- 片段：真机 UI 自动化验证 —— 填 `;hello` → 点「添加」→ settings.json 出现该片段；
  试算框输入 `;hello` 显示"✓ 会展开成…"、输入 `;hellox` 显示"没有命中"；
  点行进入编辑态（按钮变「保存修改」、触发词与内容回填）；取消勾选后 `enabled=false` 落盘。
- 录制：注入真实按键后日志出现 `宏录制：vk=0x41`、界面事件数递增、停止后生成 16 步宏并保存。
- 另外修掉一条自检假失败：剪贴板被别的程序短暂占用时 `ContainsImage` 抛异常，
  图片断言会误报（现在带 6 次重试）。

---

## v4.5.58 — 全盘审视（第二轮）：输入链路三处硬伤 + 数据安全 + 界面一致性

> 老配置、老宏、老备份全部兼容：没有改配置文件结构，也没有删任何功能。
> 只有"经典布局"的用户会看到 `Caps+`` 从"没反应"变成"不绑定"（见第 2 条）。

本轮把 `Core/`（输入、动作、文本、设置、同步、宏、Qbar、更新、窗口、图标）
与 `UI/`（全部 XAML + 代码后置）重新过了一遍，共修掉 20 处缺陷。下面按"用户能感觉到什么"分组。

### 一、输入链路：三处"功能装了但不起作用"

**1. 文本片段只支持单字符触发词（`;mail` / `;log` 这类永远不展开）**

- 原因：`HotkeyEngine.OnKeyEvent` 在**每个按键**开头都 `_snippetBuffer.Clear()`，
  而拼接只发生在 `ObserveSnippet` 里 —— 缓冲区永远只有 1 个字符，
  `EndsWith(触发词)` 自然只能匹配单字符。自检只测了纯函数 `SnippetMatcher`，所以一直全绿。
- 修复：只在"这个键被引擎吃掉"的分支清空缓冲区（触发键 / 组合键 / 双击 / 叠加层 / 改键 / 层内），
  放行的按键才按顺序累加。新增引擎级自检：模拟敲 `;mail` 必须命中 1 次、敲 `;mai` 必须 0 次。

**2. 按应用叠加层只生效一次**

- 原因：叠加层按下时把键记进 `_swallowedDown`（用于识别系统自动重复），
  但抬起时只清了 `_swallowedUp`。于是第二次按下会被当成"重复"直接吞掉：
  **动作不执行、按键也没了**，抬起还漏一个孤立的 key-up 给前台。
- 修复：抬起时两份账本一起清。新增自检：连按两次必须执行两次。

**3. 暂停时改键的目标键会粘住**

- 原因：`ResetTriggerState` 开头有 `if (!_triggerHeld && !_layerActive) return;`，
  而"按住被改键的 Ctrl（引擎已经把 Alt 按下去了）→ 点托盘暂停"这条路径
  既不在层里也没按触发键，直接早退 → `ReleaseRemappedKeys()` 不执行，
  系统层面 Alt 一直按着（之后每个键都变成 Alt+组合）。
- 修复：只要还有"改键欠账"就不早退；`_remappedDown` / `_gestureLastTick` 加锁
  （它们会被钩子线程和界面线程同时访问，遍历中被改会抛"集合已修改"）。

### 二、数据安全：三处"能丢数据"的写法

**4. 保存后立刻重新加载 → 刚应用的配置被丢掉**

- `SaveSettings()` 是 400ms 防抖，`ReloadAll()` 紧接着读磁盘 —— 读到的是旧文件。
  "恢复默认设置 / 导入旧版 ini / 导入配置文件 / 恢复备份"全部踩这条：
  界面提示"已恢复"，内存里却换回旧配置，400ms 后新配置才落盘，
  下一次任何改动又把旧对象存一遍，恢复的内容永久丢失。
- 修复：`SettingsStore.Load()` 开头先把"防抖中 / 排队中"的保存同步落盘，再读文件。

**5. 换备份密码时写盘失败 → 新旧密码都解不开**

- `DataVault.Enable()` 先写新密钥、再让调用方存设置；那一步失败时异常被吞掉，
  磁盘上是"新密钥 + 旧密文"，配置永久无法解密。
- 修复：改成两段式（`Enable` 记回滚点 → 保存成功 `CommitKeyChange`，
  失败 `RollbackKeyChange` 退回旧密钥与旧文件）。关闭加密（`Disable`）同样处理。
  `SettingsStore.Save` 现在返回 bool，调用方必须看返回值。

**6. 「清除云端冗余」会把所有备份删光**

- 判定顺序错了：先判 `Size < 64` 再判"是不是备份名"。
  而 WebDAV 的 `<getcontentlength>` 是可选字段，服务器不返回时 `Size` 就是 0 ——
  于是**每一份**备份都被判成"无效文件"删掉，包括最新那份。
  顺带还会删掉用户放在同一目录里的小文件（与"只动备份"的承诺相反）。
- 修复：先按名字筛（只碰本软件的备份与稳定别名），尺寸只在**明确报告**且过小时才判无效；
  稳定别名 `keyboardenhance-latest` 永不参与删除。

### 三、界面：看起来"坏了"和点不动的那些

- **主窗口关掉一次就再也打不开**：`_main` 字段留着已关闭的窗口，`Show()` 抛异常并被
  "出错了"提示吞掉（托盘、热键全部失效）。现在 `Closed` 时清空字段并退订宿主事件。
- **计算器 / 剪贴板历史关掉一次就失效**：判据 `IsLoaded` 在窗口关闭后仍是 true。
  改成 `Closed` 时置空，下次自动重建。
- **改完语言 / 按 Caps+F5 后总是跳回「快速上手」**：`ReloadFromSettings` 先清空
  `_current` 再问"显示哪页"。现在先记住当前页。
- **切换分类后输入框是空的、键帽却显示 `5`**：面板按旧动作渲染、动作随后才改，
  Arg 没清 → 按下去会往前台打出 "5"。现在先定动作再铺面板，且切到
  "参数即内容"的动作（输入文本 / 窗口绑定 / 直达链接 / 自定义按键）时清空 Arg。
- **关于页的令牌行被挤扁**：标签 + 输入框 + 四个按钮挤一行，1240 宽时输入框只剩约 126 DIP，
  最小窗口 980 时直接归零。改成"标签行 / 全宽输入框 / 可折行按钮行"。
- **三个密码窗口在深色主题下是白盒子**：`PasswordBox` 与按钮没套主题样式。已统一。
- **所有提示气泡都是系统白底**：`Theme/Controls.xaml` 里的 `ToolTip` 样式写了 `x:Key`
  （隐式样式才自动生效），全程序 0 处引用。去掉 key。
- **测试页的表格行选中时是系统高亮蓝**、动作列在窄窗口里看不到：重写行模板、允许横向滚动。
- **设置页比别的页面窄一截**（`MaxWidth=880` 左对齐）：去掉限宽，切页面不再跳宽度。
- 另外：三个页面底部外边距 24 → 20（与其余页面一致）、设置页重复的分隔线、
  界面文案里漏出来的 `**Markdown**` 星号、按钮的键盘焦点框（统一 2px 主题色圆环）。

### 四、其它修正

- **Qbar 按回车打开搜索引擎模板**：输入 `bd` 直接回车会把 `...?wd={q}` 原样丢给浏览器。
  现在回车先补全成「bd 」标签，执行路径也拒绝带 `{q}` 的模板。
- **算式结果被截断**：`2^50` 显示成 `1125899906842620`（差 4）。整数值改按 long 输出
  （阈值从 1e15 提到 long 的精确范围）；`**` 与 `^` 统一成右结合幂；`round()` 改四舍五入。
- **智能直达不认网络路径**：`file://server/share/x.txt` 丢了服务器名。改走 `Uri.LocalPath`。
- **Caps+Tab 失败后选中不取消**，接着打一个字就把整行前缀替换掉；现在失败时收起选区。
- **替换选区会毁掉图片剪贴板**：原先只备份纯文本，没有文本就 `Clipboard.Clear()`。
  改成完整 `IDataObject` 快照 / 还原（截图、文件列表都能还回去）。
- **取词代理几乎从不生效**：子进程先取词（0.7~1.2 秒）再建管道，主进程 1.3 秒就超时了。
  现在先建服务端再取词。
- **更新失败会把 exe 弄丢**：第二步改名失败时没有回滚，程序名已经被改掉。
  现在失败即把旧文件挪回原位。
- **切显示器后浮层位置算错**：按"窗口当前所在屏"取缩放，改成按目标显示器取。
- **图标渲染把开放弧线画成实心块**：`BeginFigure` 一律 `isClosed: true`。
  改成按 SVG 语义（Z 才闭合）。引擎图标里 amazon 的笑脸、百度/Spotify 的弧线都已修正。
- **托盘/引导页的品牌按钮悬停时字看不见**：底色被基类样式换成深灰。新增 `Button.Brand`。
- **再启动一次不会打开窗口**：单实例的唤醒消息没有任何窗口处理（托盘运行时更明显）。
  现在 AppHost 建一个隐藏顶层窗口接这条消息。
- **诊断命令在程序运行时不生效**：`--render` 被单实例判定拦下，一张图都不出还返回 0。
  诊断类开关统一跳过单实例（清单收敛到 `Core/CliFlags.cs`）。
- **经典布局的 `Caps+`` 是死键**：默认表里还写着已删除的 `winbindActivate9`。
  同时老配置里指向已移除动作的绑定会在读取时清成"不绑定"，不再每次按键写两条警告。
- **布局方案选择不再被覆盖**：设置里存的 `capslock_plus` 之前读一次就被强制改回 `capslox`，
  引导页问过一次的选择等于白选。

### 补充（同日第二轮）：打磨与收口

- **滑块终于跟主题走了**：`Slider` 一直是 Aero2 的浅色控件，深色主题下是唯一还"亮着"的
  一块；补了隐式样式（底轨 + 强调色圆点），设置页三个滑块统一。
- **合并恢复会丢子层**：只搬 `Keys` 不搬 `SubLayers`，搬过来的 `caps_tab_q` 因为
  `IsSubLayerKey` 认不出 `tab` 而永远不触发。现在子层定义一起合并，并补了自检。
- **WebDAV 客户端按配置缓存**：原先每个操作都新建 `WebDavClient`（内含 HttpClient），
  自动备份一小时一次、加上列目录/上传/删除，一次会话能攒几十个连接池；
  现在按"地址 + 账号 + 超时"缓存，配置变了才换新的并释放旧的。
- **`--render-diag` 单独写会变成常驻托盘实例**（什么都不输出，看起来像渲染卡死）：
  现在它等价于 `--render` + 诊断输出。
- **Qbar 窗口结果做安全解析**：`long.Parse` 改成 `TryParse`，坏数据只提示"窗口已经不在了"，
  不再让一条过期结果打断执行。
- **补了 6 条缺失的英文译文**（本轮新增/改写的界面文案），`tools/i18n.py check` 回到"缺译文 0 条"。

### 补充（第三轮）：配置的"坏输入"与日志噪声
- **设置文件里出现 `null` 字段会让整份配置"消失"**：`JsonSerializer` 对
  非可空 string 属性照样赋 `null`，而 `Normalize` 之后紧接着的
  「内置引擎迁移」和「规则体检」都会在这些字段上取成员 —— 抛
  `NullReferenceException` → `Load()` 走"读取失败 → 回退默认设置"，
  用户看到的就是"配置全没了"（只在旁边留一个 `.broken`）。
  现在 `Normalize` 先做一趟**对象图清洗**：字符串补空串、集合补空集合、
  列表里的 null 元素删掉（反射实现，以后新增字段自动覆盖）。
  自检里加了一份"满是 null 的恶意配置"，要求整条加载链路不抛且不变量成立。
- **启动密码文件损坏后每次启动刷两条同样的警告**：现在识别出"内容不是合法 JSON"
  就把它改名成 `startup.json.bad` 留档，并且只在设置里还记着"已开启"时
  明确警告一次"本次启动没有密码门"。读不出来的原因若是文件被占用 / 权限不足，
  **不会**改名（那是暂时性的，搬走等于把锁弄丢）。
- **亮度日志不再刷屏**：某些机器 WMI 永远"不支持"，而探测每 5 秒重试一次 ——
  原先每轮都记一条（用户机器两周 100+ 条）。现在同一条只记一次，
  通道恢复可用时自动复位，下次再坏还能看到提示。

### 补充（第四轮）：外部输入解析器的两个"静默改坏"

- **误选一个 ini 就会把整份配置覆盖成出厂默认**：「导入旧版设置」的实现是
  `Settings = result.Settings`（整份替换），而 `Import` 对"不是 CapsLock+ 的 ini"
  照样返回一份**默认设置** —— 选了 README / 别的程序的 ini，配置就没了，
  弹窗还写着"导入完成：按键 0 项"。现在：不是 CapsLock+ 的 ini（一个可识别的段都没有）
  直接报错；空文件报错；超过 16 MB 直接拒（不去整个读进内存）；
  应用前先弹确认框把"要导入多少、会覆盖什么"讲清楚；一项都没有时只提示、不改配置。
- **导入文件里字段类型不对时弹英文天书**：现在 `Apply` 把 `JsonException` 转成
  "导入的数据格式不对（有字段的类型和预期不一致），这个文件可能被手工改过。"，
  原始信息只进日志。
- 补齐这一轮新增文案的 **13 条英文翻译**，`tools/i18n.py check` 回到"缺译文 0 条"。

### 补充（第五轮）：打开文件"没能置前"的根因 + 覆盖层投影

- **打开 .exe 时窗口永远不置前**：`AssociatedExe` 对 .exe 走关联查询，而系统对 .exe
  返回的是命令模板 `"%1"` —— 于是"要等的窗口属于哪个程序"变成 `%1`，轮询 3.5 秒、
  29 次全部落空，日志写"没能置前"，用户看到窗口在后台打开。现在：
  打开的目标本身是 .exe 时直接用它当"目标程序"；关联查询的返回值也做了校验
  （只接受看起来是 exe 路径的结果，`%1`、带引号带参数的模板都会被规范化或丢弃）。
- **覆盖层投影从"错位的实心块"改成三层递减的光晕**：Qbar 面板与取键窗口原先在
  右/下各垫一块错位的实心圆角矩形，看起来像两个面板叠在一起；现在三层半透明、
  对称外扩，边缘是渐隐的。仍然不用 `DropShadowEffect` —— 这两个窗口是
  `AllowsTransparency` 的，整窗软件合成，加模糊后每敲一个字符都要重算一遍。
- **截图里透明窗口不再露出白边**：`--render` 遇到 `Background=Transparent` 的窗口
  （Qbar 面板、取键窗口）时改用主题窗口底色当画布，深色截图里那圈"亮边"消失了。

### 补充（第六轮）：窗口尺寸还原 + 卡死窗口不再拖住取标题

- **进过一次「按键映射」页，窗口就永远变宽**：那一页按键盘档位报 `MinWidth`
  （大·1058 需要 1393 DIP），WPF 一改 MinWidth 就把窗口撑大；切到别的页时
  MinWidth 虽然改回 980，但**窗口不会自动缩回去** —— 用户得自己拖，
  而且这个宽度如果被记住，下次启动还是宽的。现在记下"撑大之前"的尺寸，
  离开那一页时还原；用户自己拖过大小就不动他（只在尺寸仍等于我们撑出来的那个时才还原）。
  出图工具里一眼可见：`guide` 1240 DIP → `keys` 1393 DIP → `layers/settings/about` 回到 1240 DIP。
- **目标窗口卡死时，读它的标题会把整条动作队列堵住**：`GetWindowText` 对别的进程
  本质是 `SendMessage(WM_GETTEXT)`，目标不响应就要等系统超时（数秒）。
  这段代码跑在按键动作线程上（宏条件"前台是 X"、窗口枚举、Qbar 窗口列表），
  卡一次的表现就是"所有快捷键都没反应"。现在取标题前先 `IsHungAppWindow` 判断，
  卡住就跳过（标题留空，调用方都按空串处理）。

### 补充（第七轮）：多窗口循环的"跳着走"与两处走样的注释

- **绑定多个窗口后，按槽位键循环会跳着走**：原先记的是"上次切到第几个"（下标），
  而窗口列表按句柄排序 —— 用户关掉其中一个窗口，后面的下标全部前移一位，
  再按键就会跳过窗口、或者把刚切过去的那个又切一次。现在记的是**窗口句柄**，
  找不到（窗口关了）才从头开始。
- 顺带删掉一段**永远不会执行**的分支：多窗口路径里"又按回同一个就最小化"——
  因为下标是先加一再取，结果必然不是当前前台那个，所以多窗口的
  "再按一次收起"从来没生效过。循环就该老实循环（要最小化直接按窗口自己的最小化）。
- 两处 `<summary>` 挂错了位置（`IsSameWindow` 的说明漂在 `LaunchAndTrack` 头上、
  `StepPercent` 头上叠了两份说明），一并理顺。

### 补充（第八轮）：空配置回落、搜索框占位提示、"＋" 统一

- **合法但"什么都没有"的设置文件会让程序静默失灵**：`{"Global":{...}}` 这种 JSON
  能正常解析，`Normalize` 会给它补出 10 个空层和 1 个 CapsLock 触发键 ——
  于是程序照常启动，但**按任何键都没反应**，日志里一句解释都没有。
  正常保存一定会写 Keys/Layers/Triggers，所以这种组合只可能来自外部截断或手改删多了；
  现在识别出来就回落到默认设置并留一条警告。用户只是把按键全删光（层和触发键还在）
  不受影响 —— 判定要求**四项全空**。
- **两个搜索框没有任何提示**：快捷键速查页右上角那个框，空着的时候连"这里能打字"
  都看不出来（只有悬停才看到 ToolTip）。现在有占位文字（"筛选快捷键…"），
  按键映射页的搜索框也补了例子（"例如 删除 / 宏 / github"）。
  实现是纯 XAML 的 DataTrigger 绑 `TextBox.Text`，不需要代码去同步状态。
- **"＋" 与 "+" 混用**：`＋ 添加触发键`、`＋ 新建` 用的是全角加号（比半角宽、基线也偏），
  子层编辑器用的是半角 —— 统一成半角 "+"。
- 顺带修正了 `docs/screenshots` 的按键映射页：前两轮出图用的是"只写了主题"的种子配置，
  键盘上**一个绑定都没有**（这轮的空配置回落也解释了当时为什么没人发现）。

### 补充（第九轮）：补上"剪贴板快照"的自检 + 真机冒烟

- **剪贴板快照一直没有自检**：这是第一轮改动里最"动用户数据"的一处
  （取词 / 替换选区 / 算式写回都要借剪贴板中转），但当时只做了代码改动、没留验证。
  现在补了 4 项：文本还原、**图片不会被中转文字顶掉**（当初就是这里丢的）、
  文件列表还原、以及"期间用户自己复制了新内容就不许覆盖"的守卫。
  自检会临时改写剪贴板，结束时用同一套快照机制把用户原来的内容还原。
- 剪贴板是全局独占资源，实测会出现 `CLIPBRD_E_CANT_OPEN`（本程序自己的剪贴板历史
  监听也在抢）。所以每一步都重试 6 次，实在拿不到就标"环境限制"跳过 ——
  不能让环境噪声变成一条假失败。
- 真机冒烟：`--osd 42` 走通 band 16 分层窗口（卡片 384×94px @2x，位置 1704,2014，
  工作区 3840×2160，底边留 14 DIP）；`--selftest` / `--render` 均已在新构建上跑过。

### 补充（第十轮）：把编译警告清零，当一个质量门用

- **编译器警告从 16 条降到 0 条**（两个目标框架都是 0 警告 0 错误）。
  警告长期挂着就会变成背景噪声，真正的隐患反而看不见 —— 这轮把最后 5 条清掉了：
  - `SyncService.Client()` 把 `string?` 的 WebDAV 地址 / 账号 / 密码直接赋给非空属性（3 条 CS8601）：
    现在统一 `?? ""`。空串会让"没配置"这条路径明确失败，而不是在 `HttpClient` 里抛 NRE。
  - `Load()` 里一句多余的 `s != null`（`?? DefaultSettings.Create()` 之后本来就不可能为空），
    反而让编译器以为它可能为空（CS8604），删掉。
  - 自检里对 `KeyboardDevices.List()` 判空：它的契约是"失败返回空列表、绝不返回 null"，
    判空既多余又掩盖契约（CS8604），改成直接断言路径非空。
- **`new AesGcm(key)` 已被标记过时（SYSLIB0053，4 处）**：.NET 8 起要求显式写出
  认证标签长度，否则以后默认值一变，老数据就可能读不回来。新增
  `Core/Security/AesGcmFactory`，按 16 字节标签创建 —— 正是现有数据用的格式，
  所以已加密的设置/备份不受影响（`--selftest` 里"加密导出能读回来"通过）。
  Win7 那条线（net7.0）没有带标签长度的构造函数，用 `#if NET8_0_OR_GREATER`
  收口，两个目标框架行为一致。

### 补充（第十一轮）：把"Esc 取消 / Enter 确认"补齐到所有对话框

这是个键盘工具，用户手通常不在鼠标上 —— 对话框却不吃 Esc 就会很别扭。

- **六个对话框按 Esc 没反应**：数据解锁（先不解锁）、设置备份密码、启动密码、
  子层编辑、恢复备份、更新提示。现在它们的"取消 / 稍后"按钮都带上了 `IsCancel`，
  Esc 等同点它。
- **顺带修掉一个会炸的隐患**：WPF 的 `IsCancel` 会在点按钮时**自己**设
  `DialogResult = false`，而原来的取消处理里又写了一遍 `DialogResult = false` ——
  同一个值设第二次会抛 `InvalidOperationException`（"DialogResult can be set only
  after Window is created and shown as dialog"，因为第一次已经把关窗流程走完了）。
  仓库里 `AppDialog` 一直是"只 `Close()`、结果交给 `IsCancel`"的写法，这轮把另外
  五个处理函数统一成同样的写法。
- **引导页「下一步」回车不生效**：主按钮补 `IsDefault`。
- 键盘行为核对（无需改动）：快捷键速查/剪贴板历史/计算器/引导/Qbar 已有 Esc 处理，
  取键窗口用的是低级键盘钩子直接认 VK_ESC。

### 补充（第十二轮）：折叠面板跟主题走、指南里的 `**` 不再露出来

- **「使用指南」的展开箭头是 Aero2 的白色实心圆**：深色主题下它是整页最亮的一个点，
  像误触出来的圆点（和之前那个滑块是同一类问题：默认模板没被主题接管）。
  现在补了隐式 `Expander` 样式：透明标题行 + 主题色小三角（收起朝右、展开朝下），
  键盘可聚焦、空格/回车能切换。截图里对比很明显（白圆点 → 灰色小箭头）。
- **指南正文把 `**加粗**` 原样显示出来了**：`深蓝色键帽…小字是**功能分类**` 这种，
  用户在界面上看到的是带星号的句子。7 处（指南 3、备份确认框 4）统一改成
  中文引号「」—— 纯文本里也能看出强调，不用引入 markdown 渲染。
- **顺手让剪贴板自检不再偶发失败**：读回时轮询 400ms（剪贴板是全局资源，
  本程序自己的历史监听也可能在两次调用之间动它，实测偶发读到空）。
  连跑三次自检全绿。

### 补充（第十三轮）：英文界面残留的中文 + 发布包自检

- **英文界面里两个地方露中文**（都是在英文 UI 截图里看出来的）：
  - 「场景模板」的三个按钮（`Vim 导航` / `窗口管理` / `剪贴板效率`）是**硬编码在 XAML 里**的，
    没走 `loc:T` —— 译文其实早就在语言包里，只是没接上。
  - 「按应用自动启用层」的层下拉读的是 `l.Name` **原始数据**，而层的名字是配置里的数据：
    程序生成的默认名（"基础层"/"第 3 层"）本该跟着界面语言走，结果英文界面下显示成
    `Layer 1 · 基础`（既半中半英，又被下拉框宽度截断）。现在统一走 `LayerName.Display`，
    下拉从 130 放宽到 168，并加了 ToolTip 兜长名字；按键映射页里另外两处同样问题
    （子层编辑器标题、"现有 N 个子层"提示）一并修掉。
- **发布包自检**：把 `dist/release-458` 里的 exe 单独拷到空目录跑 `--selftest` ——
  通过，并且它会在自己旁边建 `InputPlus Data` / `InputPlus Back`，
  说明单文件包确实自包含（不依赖仓库布局或安装目录）。
  顺手清掉了之前测试在发布目录里留下的 `InputPlus Back` 文件夹（发布文件夹现在只有 exe）。
- 顺带核对：20 处"直接传中文字面量给 Notify"的提示，语言包里都有对应译文（经 `Loc.T` 查表上屏），
  没有漏译。

### 补充（第十四轮）：用"英文界面审计"把残留中文扫干净

`--render-diag` 自带一个"未翻译文案审计"：遍历页面上的每个 TextBlock / TextBox /
ToolTip / 窗口标题，把**含中文的**文本逐条列出来。把语言切成 en-US 再跑一遍，
剩下的就是英文界面里还会露中文的地方 —— 比肉眼翻 37 张图靠谱。

- **内置「默认搜索」引擎的名字**：它是程序写进配置的**数据**，所以一直原样显示，
  英文界面下变成中文"默认搜索"，连图标兜底字母都成了"默"。
  现在 `QEntry.DisplayName` 对这条特判：跟着界面语言走；用户自己填的备注
  一个字都不动（翻译用户内容是错的）。
- 审计剩余项都核对过，属于**该保留的数据**：路径（含仓库目录名）、
  用户的搜索词、以及 304 个内置引擎的品牌名（百度 / 知乎 / 哔哩哔哩 …，
  专有名词按原样显示，不在翻译范围）。
- 自检补 3 项，把"显示名的三条规则"钉住：内置名走语言包、自定义备注原样、
  没备注时用关键字兜底。

### 验证

- Debug / Release 编译 **0 警告 0 错误**；
- `--selftest` 2809 项全部通过；
- `tools/i18n.py check` 缺译文 0 条；英文界面 diag 审计逐页复核；
- `--render` 全 37 张界面重新出图，浅色 / 深色各跑一遍（`docs/screenshots` 已更新）；
- `tools/i18n.py check`：缺译文 0 条；
- 图标渲染前后对比：`dist/svg-compare.png`（上=旧，下=新）。

---
## v4.5.57 — 修复宏录制"点了没反应"

> 只改界面侧的订阅时机，录制器与引擎逻辑未动；老配置、老宏完全不受影响。

### 问题

打开「宏」页点「● 开始录制」，界面进了录制态，但敲键盘时实时列表一行都不长，
停止后也生成不出步骤 —— 表现为"宏录制完全失效"。

### 原因

录制链路的最后一环是 `MacroRecorder.Recorded` 事件 → 界面实时列表，
而这条订阅写在页面的 `OnLoaded` 里，并且开头有一句 `if (_host == null) return;`。

页面是先 `Loaded`、后 `Initialize(_host)` 的（页面被缓存复用，`Initialize` 只跑一次）。
一旦 `Loaded` 早于 `Initialize`，`_host` 还是空，订阅直接早退 —— 之后再也不会补上。
于是引擎照常在录、录制器里也有事件，只是界面永远收不到。

同一处 `if (_host == null) return;` 也出现在录制按钮的点击处理里：
真遇到未初始化的情况，点按钮会**彻底静默**，用户连一条日志都看不到。

### 修复

- `Initialize` 里主动订阅 `MacroRecorder.Recorded`（先退订再订阅，防重复）；
- 点「开始录制」时再补一次订阅，并把"未初始化"从静默返回改成写一条警告日志；
- 引擎与录制器代码没改：`--selftest` 里原有的"引擎 → 录制器 → 事件"链路断言继续全绿。

### 验证

- Release 编译 0 错误；
- `--selftest` 2732 项全部通过；
- `--render` 宏页（含录制态）截图正常。

---

## v4.5.56 — 宏的变量与循环计数 + 设备名显示

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**（Win7 形态自带运行时）。
> 老宏不需要改：不写 `{变量}` 就与以前完全一致。

### 新增：宏能记住一个值

宏编辑器多了「设置变量」步骤（变量名 + 值）。后面任何文本步骤里写 `{变量名}`，
播放时会替换成当前值。

几个能立刻用上的写法：

| 想做的事 | 怎么写 |
|---|---|
| 循环 10 次、每次打上序号 | 循环里放文本 `第 {i} 次` |
| 循环里逐个打开网址 | 动作参数填 `https://x.com/p/{i}` |
| 把上一轮的结果带到下一轮 | 「设置变量」`last = {i}`，后面引用 `{last}` |
| 只在某个条件成立时才继续 | 「如果」选「变量满足」，填 `i >= 3` |

**循环计数是自动的**：循环步骤新增「计数变量」一栏，留空就用 `i`，
每轮自动写入当前轮次（从 1 开始）。嵌套循环改成不同的名字（如 `j`）即可。

### 变量条件支持六种比较

`i >= 3`、`name = 张三`、`done != yes`、`count < 10`，只写变量名表示"有值"。
两边都是整数时按**数值**比（否则 `10 < 9` 会成立），有一边不是数字就退回字符串比较。
比较值右边也可以写 `{另一个变量}`。

### 拼错变量名会当场指出来

变量的失败方式是**静默**的：引用不存在的变量不会报错，只会把 `{nmae}` 原样打出去。
所以编辑宏时就会提示：

- 「设置变量」没填名字 → 这一步根本不会生效；
- 变量名含空格或花括号 → 名字不合法，展开永远匹配不上；
- 文本 / 动作参数 / 条件里引用了宏里**从未定义**的变量 → 会原样打出花括号。

只查"有没有定义过"，不查"是否在之前定义"：精确的顺序分析要模拟分支与循环，
误报会把正当配置说成错误，而"拼错名字"这个最常见的情况已经全覆盖。

### 设备不再显示成一串 VID/PID

规则体检和"当前生效"状态行里，设备原来显示 `VID_046C&PID_C31C` —— 用户看不出是哪只键盘。
现在显示设备名，并保留标识在括号里（排查时还需要它）：

```
「Caps」的改键只对 罗技 K380（VID_046D&PID_B342） 生效，但这只键盘现在没接上。
```

名字来自设备枚举时读到的 `DeviceDesc`，只用于展示；配置里存的仍然是标识
——名字会随系统语言变化，标识不会。

### 顺带

- 文本步骤下方加了一行提示，说明可以用 `{i}` 和自定义变量，不用去翻文档。
- 英文界面补齐本轮新增的 29 条文案。

---

## v4.5.55 — 按设备改键（多键盘第二步）+ 一轮全盘审视

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**（Win7 形态自带运行时）。
> ⚠️ 上一版写着"改键仍然对所有键盘一视同仁"——**这一版开始可以按设备区分了**。

### 新增：只对某只键盘生效

设置 → 基础改键，多了一个「生效键盘」下拉：选一只键盘后点预设，那组规则只对这只键盘生效；
选「所有键盘」则与以前完全一致。

优先级：**这只键盘的规则 → 所有键盘的规则 → 不改**。
于是"键盘 A 的 Caps 当 Esc、笔记本上的 Caps 保持原样"可以同时成立。

### 设备是怎么关联到按键的

低级键盘钩子**不带设备信息**（`KBDLLHOOKSTRUCT` 里没有句柄），必须另注册 Raw Input
（`RIDEV_INPUTSINK`，无焦点也收），从 `WM_INPUT` 里拿 `hDevice`。两条通路时序不保证：

| 情况 | 处理 |
|---|---|
| 钩子先到、Raw Input 后到 | 最多等 **12ms** 让事件到达 |
| 等不到（受保护进程/远程会话） | 返回"未知设备"，退回**所有键盘**的规则 |
| 只有设备规则、又没有全局规则 | 这次不改键（宁可不改，也不猜设备） |

**只在"配了设备专属规则"的键上才等待**，其它按键零额外延迟；等待上限 12ms 也保证
最坏情况只是"这次按得慢一点"，不会卡住输入。

### 顺带修掉的问题（全盘审视发现）

1. **同一只键盘的第二条规则会失效**：写表时只在"首次为该设备建表"的那一刻记录
   "这个键需要问设备"，第二条规则漏记 → 那个键永远不去问设备 → 设备规则静默不生效。
2. **设备规则会导致卡键**：抬起时没有设备标识，查表落空直接放行 → 注入的目标键
   永远不松开（表现为"按一下之后那个键一直粘着"）。改为抬起先看记账、再查表。
3. **分享码丢了新字段**：`Device`（键盘范围）与 `Snippets.Apps`（片段适用范围）
   都没进导出/导入，也不在去重键里 → 分享出去会静默降级成"所有键盘/所有程序"。
4. **45 处界面文案没有英文**（其中 20 多处是这几轮新增的卡片），英文界面下会直接显示中文。
   本轮补齐，并用脚本复核覆盖率为零缺口。
5. 字号测量用的字形样本原来走 `Loc.T` —— 万一有人给它加译文，行高计算就会跟着变。
   改为常量并注明"不要翻译"。
6. 分享码 JSON 默认把 `&` 转义成 `\u0026`，`VID_1532\u0026PID_00A4` 既难读也难核对；
   改用宽松编码器。
7. 设备追踪不可用时界面现在会明说"只对某只键盘生效的改键不会起作用"，不再静默失效。

### 已知边界

- 同型号的两只键盘会被当成同一只（设备标识用 VID/PID）；
- 关联是"尽力而为"：极端时序下可能落到"所有键盘"的规则上（不会改错键，只是范围放宽）；
- Raw Input 注册失败时一切退回旧行为，界面会在键盘设备卡片里提示。

### 验证

- 自检 **2680 项通过 / 0 失败**（新增 25 项：设备表优先级、同设备多条、预设按设备切换、
  抬起成对注入不卡键、设备未知时不改键、分享码往返保留新字段、设备离线提示）。
- `--render --render-diag` 通过；新增下拉与卡片布局正常。

---

## v4.5.54 — 键盘设备：先让"系统认到几只键盘"变成可见

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**（Win7 形态自带运行时）。
> ⚠️ **这一版只做只读枚举，改键仍然对所有键盘一视同仁。**

### 为什么先做这个

"按设备区分改键"是很多人提的诉求，但它的前提是**知道设备是谁**。实测这台机器：

```
系统报告 10 条键盘条目 → 归并后 6 个物理设备
  VID_0483&PID_2031 · 2 条
  VID_1532&PID_00A4 · 2 条
  VID_0483&PID_2020 · 2 条
  VID_0483&PID_2034 · 2 条
  Microsoft Keyboard RID · 1 条   （系统虚拟，不是你插的键盘）
  ROOT#FEIZHI_VIRTUAL_KEYBOARD · 1 条  （第三方驱动注册的虚拟键盘）
```

也就是：**用户以为的两个键盘，系统里是 10 条**。在这种前提下直接做"按设备生效"，
用户会配到一条根本不会触发事件的条目上，然后觉得"这功能是坏的"。
所以这一版先把"看得见"做掉，同时把归并规则固定下来。

### 新增

设置 → 键盘设备：按物理设备归并后的列表（VID/PID、类别、几条系统条目），可刷新，
鼠标悬停能看到原始设备路径。启动时的自检日志也会打印同一份清单。

### 实现要点

1. `GetRawInputDeviceList` + `GetRawInputDeviceInfo(RIDI_DEVICENAME)` 枚举，**不注册 Raw Input**，
   因此不接收任何按键事件、不改热路径；
2. **按 VID/PID 归并**：复合键盘被拆成"键盘集合 / 消费者控制 / 厂商集合"多条，不归并会吓到用户；
3. 类别识别覆盖 ACPI（内置）、HID/USB（外接）、`ROOT#`（虚拟）、`KEYBOARD RID`（系统虚拟）、RDP；
4. 友好名字优先读 `HKLM\SYSTEM\CurrentControlSet\Enum\…\DeviceDesc`；
   碰到 `@dll,-123` 这种本地化资源引用就退回 VID/PID（解析要 LoadString，不值当）；
5. 枚举失败**绝不抛异常**——它是展示功能，不能拖累启动。

### 已知边界

- 只有"看见"，没有"按设备生效"——那需要 Raw Input 把设备标识带进每个按键事件；
- 归并键是 VID/PID：两个**同型号**键盘会被合成一条（无法区分，如实写在文档里）；
- 设备热插拔后要手动点「刷新」（不做轮询，避免无谓开销）。

### 验证

- 自检 **2644 项通过 / 0 失败**（新增 13 项：注册表路径转换、类别识别、VID/PID 提取、
  归并逻辑、空输入、真实枚举不抛异常）。
- `--render --render-diag` 通过。

---

## v4.5.53 — 体检闭环：复制结果 + 配错当场提示

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**（Win7 形态自带运行时）。

### 动机

体检能指出问题和位置，但还差两步才算闭环：

1. **报问题时描述不清配置** —— 让用户自己总结"我配了哪些东西"，往往来回好几轮；
2. **体检要主动去看** —— 用户加了一条会被覆盖的规则，界面上什么都不说。

### 新增

1. **复制结果**：一键把体检结论复制成纯文本，带版本号与时间：

```
Input Plus v4.5.53 规则体检 · 2026-11-01 22:15:40
共 2 条

[WARN] 「J」同时配了双击和组合键 —— 组合键先扣住这个键，双击不会触发。
[INFO] 改键目标「Caps」是触发键：改出来的按键不会切层。
```

用 `[WARN]` / `[INFO]` 前缀而不是符号：粘贴到聊天/issue 里不会被吞掉或变乱码。

2. **配错当场提示**：新增改键预设 / 双击 / 组合键 / 片段 / 按应用层规则后，
   如果这次改动带来了新冲突，就在同一条成功提示后面补一句
   `（新增 1 条冲突，可在「规则体检」查看）`。

### 三个实现细节

- **补在同一句里**，不另弹一条：Toast 只显示最新一条，弹两条等于前一条被吞掉；
- **只在"新增规则"这几个入口算**，不做"每次保存都检查"——用户打字时每次按键都会保存，会刷成噪音；
- 剪贴板写入复用了既有的**占用重试**（`ClipboardPaster.TrySetText`），
  直接 `Clipboard.SetText` 在剪贴板被别人锁住时会偶发失败。

### 验证

- 自检 **2629 项通过 / 0 失败**（新增 5 项：报告头/总数/Warn 前缀/Info 前缀/无冲突结论）。
- `--render` 全页渲染通过。

---

## v4.5.52 — 文本片段可以只在指定的程序里展开

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**（Win7 形态自带运行时）。

### 动机

片段展开是**不可逆的输入副作用**：`;log` 在 IDE 里该展开成日志模板，
在聊天窗口里却会把半句话替换掉。之前只有"别用字母开头"这一道防线，
管不住"触发词本身只对某些场景有意义"。

### 新增

设置 → 文本片段，多了一个可选输入框：**只在哪些程序里展开**（进程名，逗号分隔）。
留空 = 所有程序（旧行为）。列表里会标出「仅 code.exe」，一眼看出为什么别处不展开。

输入时下方会即时判断：`现在的前台「chrome.exe」不在列表里，此处不会展开。`
——省掉"我配了怎么没反应"的往返。

### 三条实现取舍

1. **fail open**：拿不到前台进程（受保护进程、开机瞬间）时**照常展开**。
   判定不了就别拦 —— 否则片段会在某些程序里整体失效，而用户完全看不出原因。
2. **进程名宽松匹配**：`code`、`Code.EXE`、` code.exe ` 等价，自动补 `.exe`、转小写。
3. **前台进程在换窗口时更新**：由既有的前台监听写入引擎（放在"层没变就返回"之前，
   否则切到同类窗口时这行会被跳过）。

### 顺带修正

规则体检原来把"同触发词"一律报成重复。现在片段可以限定程序了，
**同触发词 + 不同程序范围是正当配置**（一个在 IDE、一个在聊天），不能再误报；
范围相同只是书写顺序/大小写不同，仍然算重复。

### 验证

- 自检 **2624 项通过 / 0 失败**（新增 14 项：进程名规范化、列表命中/不命中、
  `fail open`、限定生效后匹配不到、体检不误报）。
- `--render --render-diag` 通过，新输入框布局诊断「正常」（文字无裁切）。

---

## v4.5.51 — 规则体检支持一键定位

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**（Win7 形态自带运行时）。

### 动机

上一版能指出"哪条规则被盖住了"，但用户还得自己去五张卡片里翻。看到问题却找不到地方改，
提示的价值会被砍掉一半。

### 新增

每条体检结论后面跟一个 **去修改**：

- 指向设置页里的卡片（改键 / 双击 / 组合键 / 片段 / 按应用层）→ 滚到那张卡片并闪一下底色；
- 指向层内绑定 → 直接切到「层」页面（那条规则不在设置页）。

定位不到具体卡片的结论**不显示按钮** —— 宁可没有，也不要给一个点了没反应的按钮。

### 为什么是"高亮卡片"而不是"选中那条规则"

改键/双击/组合键的列表项不是可选中控件，硬做选中要改一堆模板与状态；
而"滚到卡片 + 高亮 1 秒"已经把范围从"翻五张卡片"缩到"看一张卡片"，代价不到十行。
真有需要时再升级成行级定位。

### 验证

- 自检 **2610 项通过 / 0 失败**（新增 6 项：各类结论的定位目标是否正确）。
- `--render` 全页渲染通过；另外用临时探针确认「体检结果渲染」这段代码在离屏渲染时确实执行，
  并在此状态下渲染过一次（含冲突行与按钮），确认样式资源齐全不会抛异常。

---

## v4.5.50 — 规则体检：把"看起来生效、其实被盖住"的配置指出来

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**（Win7 形态自带运行时）。

### 动机

现在能影响同一个键的规则有六种：触发键、层内绑定、按应用叠加层、组合键、
双击动作、基础改键。它们按**固定顺序**判定，排前面的命中后，后面的永远轮不到 ——
但界面上分散在五张卡片里，用户配完完全看不出"这两条互相盖住了"。

这类问题的表现是**"某个键时灵时不灵"**，是最难自查的一类 bug。

### 新增

设置 → 规则体检：列出所有"被覆盖/指向不存在的层/键名写错"的配置，
可点「重新检查」。启动时也会在日志里记一条 `规则体检：N 条提示`。

### 检查项（与引擎顺序一一对应）

| 场景 | 结论 |
|---|---|
| 触发键又被改键 / 配双击 / 参与组合键 | 触发键先命中，那三条不会生效 |
| 同一键既双击又组合 | 组合键先扣键，双击不会触发 |
| 同一键既改键又双击 | 第二次按下被双击吞掉，改键结果出不来 |
| 同一键既改键又组合 | 组合键优先，改键基本不生效 |
| 改键目标键本身是触发键 | 提示级：注入的键不参与层判定，不会切层 |
| 层内同一组合键绑两次 | 后写的覆盖先写的（与引擎一致） |
| 按应用层指向不存在/已停用的层 | 切过去不会有任何效果 |
| 片段触发词重复、组合键两键相同、键名无法识别 | 规则不会生效 |

### 设计取舍

- **只检查，不自动修**：自动"修好"等于替用户猜意图，猜错就是静默改坏键盘。
- **Info 与 Warn 分开**：改键到触发键属于"能理解但要知道"，不必当错误报。
- **结论与代码顺序强绑定**：判定顺序一改，这份体检就会变成误报 ——
  所以自检里每条断言都写明了"为什么是这个结论"。

### 验证

- 自检 **2604 项通过 / 0 失败**（新增 14 项，覆盖上表每一类）。
- `--render` 全页渲染通过。

---

## v4.5.49 — 宏里可以直接执行内置动作

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**（Win7 形态自带运行时）。

### 动机

宏以前只会"发按键"。可 124 个内置动作（关窗口、开网址、剪贴板、网页搜索…）
一个都进不去，于是"先关掉弹窗、再输入、再回到编辑器"这类流程只能靠猜快捷键。

### 新增

宏步骤里的 **执行动作**：从下拉里挑一个动作（按分类分组显示），需要参数时填一个。

```
重试（最多 3 次）
  执行动作：最大化窗口
  等待条件：窗口标题含「项目」（最多 2000 ms）
  输入 …
结束重试
```

### 三条语义

1. **走同一个 `InvokeAction`**：失败通知、使用统计、动作自身的提示全部自动生效，
   不为宏另造一条执行通路。
2. **动作返回 false 算失败**，会交给外层「重试」块；没有重试块就中止并弹
   `✗ 没能播放宏：动作「xxx」没有完成 · 时间`。
3. **三种情况不算失败**（否则宏会因为无关原因中止）：没注入执行器、
   动作 id 为空（刚插入还没选）、以及动作自身提示过"不支持"但返回 true 的情形。

### 已知边界

- 动作在宏线程（STA，与动作队列同级）上同步执行：弹模态框的动作会让宏停在那一步；
- 动作里如果有"等一下再执行"的异步行为，宏不会等它 —— 需要等待就用「等待条件」；
- 下拉只列未隐藏的动作；隐藏动作（内部用途）仍可用 id 手填配置文件后生效。

### 验证

- 自检 **2590 项通过 / 0 失败**（新增 19 项：字段克隆、两步顺序与参数、
  失败后不继续、失败原因用动作名、重试次数一致、无执行器跳过）。
  发布产物上为 2588 项 / 0 失败 —— 差的 2 项来自自检数据目录里既有文件造成的分支差异，
  两边都是 0 失败。
- `--render` 全页渲染通过。

---

## v4.5.48 — 宏的等待条件与失败重试

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**（Win7 形态自带运行时）。

### 动机

上一版给了宏分支和循环，但缺了最要紧的一环：**"等目标窗口出现再继续"**。
没有它，跨程序的操作只能靠固定延时去赌，快了会打错地方，慢了每次都要多等。

### 新增两个步骤

| 步骤 | 作用 |
|---|---|
| 等待条件 | 轮询等到条件成立，最多等 N 毫秒；**超时算失败** |
| 重试 / 结束重试 | 块内步骤失败时整体重来，最多 N 次（可嵌套） |

条件是上一版那四种（前台进程/窗口标题/剪贴板含/剪贴板为空），可取反。

典型用法：

```
重试（最多 3 次）
  等待条件：前台进程是 code.exe（最多 3000 ms）
  输入「rm -rf」…        ← 只有等到编辑器才继续
结束重试
```

### 三条设计判断

1. **只有 `waitFor` 会失败**。宏里其它步骤都是"尽力发送"，没有失败语义；
   给它们编一个"失败"反而会让重试行为不可预测。
2. **失败会逐层向外找重试块**，内层用尽才交给外层；重入外层时清掉内层计数，
   否则内层一进块就是"已用尽"状态，看起来像没重试。
3. **失败一定会被看见**：`waitFor` 超时且无人兜底时，中止播放并弹
   `✗ 没能播放宏：…超时（5000 ms） · 时间` —— 走的是动作失败那条既有出口。
   播放是异步的，没有这条通知，用户只会看到"按了一下，什么都没发生"。

### 已知边界

- 轮询间隔固定 **100ms**：比这更密没有意义（前台切换本身有延迟），更疏会慢半拍；
- `waitFor` 的时间不计入界面上的"约 X 秒"估算（取决于条件何时成立，无法预估）；
- 重试块只兜"等待超时"，兜不住"发错窗口"这类逻辑错误——那要靠条件写对。

### 验证

- 自检 **2571 项通过 / 0 失败**（新增 21 项：重试嵌套归属、配对错误、
  超时触发失败事件、重试确实重跑、条件成立时立即通过、失败原因文案）。
- `--render` 全页渲染通过。
- 顺手修了自检里三处"投递动作后固定等 60ms"的断言：Release 下 JIT 与线程调度更紧，
  这类断言会偶发失败（发布产物上实测 2 项失败）。改成"轮询到条件成立，最多 2 秒"，
  Debug/Release 都稳。

---

## v4.5.47 — 宏的条件与循环（+ 修复设置页打不开）

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**（Win7 形态自带运行时）。

### 🔴 重要修复（v4.5.42 起存在）

**设置页会直接打不开。** `SettingsView` 里的 `ChordKeys` 是 `static readonly`，
它的初始化要读声明在文件更后面的 `GestureKeys` —— 类型初始化阶段后者还是 null，
`AddRange(null)` 抛 `ArgumentNullException`，静态构造失败，整个页面加载不出来。
现已改为懒加载（第一次用到才构造）。这一条是 `--render` 逐页渲染发现的，
自检覆盖不到"界面能不能加载"，所以以后每次发版都必须跑一次 `--render`。

### 新增：宏的条件与循环

宏以前只能"一步一步往下走"。现在可以按前台窗口/剪贴板走分支、按次数重复：

| 步骤 | 作用 |
|---|---|
| 如果 / 否则 / 结束如果 | 条件成立走 then，否则走 else |
| 循环 / 结束循环 | 重复执行中间那段（填 0 = 一直重复，Esc 中断） |

条件四种：**前台进程是**（`code.exe`）、**窗口标题含**、**剪贴板含**、**剪贴板为空**，
都可以取反。全部是"包含"匹配、不区分大小写。

### 设计取舍

1. **平铺 + 成对标记，不改成树**：老宏原样能播，界面还是"上移/下移/插入/删除"，
   代价只是播放前算一次配对表。
2. **配对错误 → 拒绝播放**：半播出去的按键（按下了 Ctrl 没抬起）比不播更糟。
   编辑时就地在标题旁显示红字"配对有误：第 N 步…"。
3. **条件值为空时恒不成立**：刚插入的 if 还没填值，不能因为"空串包含于任何串"就恒真。
4. **步数上限 20 万**：`循环 0`（一直重复）+ 极短循环体是唯一的死循环风险，
   到上限就中止并记警告，表现为"停下"而不是"卡死"。
5. **每次求值都重新读外部状态**：循环里等窗口变化是正当用法，不能整段宏共用一份快照。

### 其它

- 宏时长估算会把循环体按次数放大（否则"循环 50 次 × 等 200ms"会显示成几百毫秒）；
- 播放失败会走既有的失败通知（`✗ 没能播放宏…`），不再"按了没反应"；
- 补 32 条英文文案。

### 验证

- 自检 **2550 项通过 / 0 失败**（新增 38 项：配对表、跳转、嵌套、四类配对错误、
  条件求值、克隆字段、时长估算、真实播放一次含流程标记的宏、拒绝播放配错的宏）。
- `--render` 全页渲染通过（这也是发现设置页崩溃的那一步）。

---

## v4.5.46 — 文本片段：只读控件上不再瞎展开

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**（Win7 形态自带运行时）。

### 问题

片段展开 = 删掉触发词 + 输入内容。当焦点在**按钮、菜单、只读文本框**上时：
Backspace 会去删别的东西、内容会打到别处，用户看到的是"按了个键，界面乱跳"。
这是上一版明确记录的已知边界里，唯一会**主动伤到用户**的一条。

### 修复

展开前先判断焦点是否可接受文字输入（`Core/Text/EditableTarget.cs`）：

- 焦点是按钮/菜单/列表项等 → 跳过；
- 支持 `ValuePattern` 且 `IsReadOnly = true` → 跳过；
- **拿不到信息时默认允许** —— 游戏、自绘界面、部分 Electron 的 UIA 树是空的，
  如果"取不到就跳过"，这些程序里的片段会整体失效，比偶尔错乱更糟。

判断放在**动作队列线程**（STA），不放键盘钩子 —— 否则每次按键都要等一次 COM 调用。

### 验证

- 自检 **2512 项通过 / 0 失败**（新增 9 项：按钮/菜单/只读值/只读文本拒绝，
  编辑框/文档/未知类型/无信息允许）。

---

## v4.5.45 — 规则分享：导出 / 导入一段文本

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**（Win7 形态自带运行时）。

### 新增

设置 → 规则分享：一个文本框 + 两个按钮（导出到框里 / 从框里导入）。

分享码是纯 JSON，包含**独立规则**：基础改键、文本片段、双击动作、组合键、按应用层。

### 为什么不含层内绑定

层内绑定与"第几层、哪个触发键"强耦合，导到别人机器上大概率与对方的层结构冲突，
属于"看起来能导、导完不能用"。与其做一个半残的导入，不如明确不做。

### 合并语义

**只添加缺失项**：同源改键、同触发词片段、同键双击、同键对组合、同进程应用层一律跳过。
所以重复导入同一份分享码不会产生重复项，用户不需要先清空配置。

格式带 `ke` 版本号：遇到更高版本的分享码直接拒绝并提示升级，避免"静默半导入"。

### 验证

- 自检 **2502 项通过 / 0 失败**（新增 8 项：导出内容、导入落地、重复不叠加、
  坏码报错且不改配置）。

---

## v4.5.44 — 场景模板：一键配好常用搭配

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**（Win7 形态自带运行时）。

### 动机

124 个动作、层、子层、触发键——新用户面对空白配置根本不知道从哪下手。
模板的作用不是"提供功能"，而是**给一个能立刻用的起点**。

### 新增

设置 → 场景模板，三个一键按钮：

| 模板 | 内容 |
|---|---|
| Vim 导航 | Caps↔Esc 互换 + h/j/k/l 移动光标 + u/d 翻页 + g 行首 |
| 窗口管理 | 方向键贴边/最大化/最小化 + w 关闭 + Tab 下一个窗口 |
| 剪贴板效率 | v 剪贴板历史 + p 纯文本粘贴 + y 复制当前行 + `;mail` 示例片段 |

### 合并语义（也就是本项目的"profile 继承"）

**只添加缺失项，绝不覆盖**：

- 同名的层内绑定（同一个组合键）→ 跳过；
- 同一个源键的改键 → 跳过；
- 同一个触发词的片段 → 跳过。

重复点同一个模板等于什么都不做，所以不需要二次确认；
提示会告诉用户"新增 N 项、跳过 M 项"。

### 验证

- 自检 **2494 项通过 / 0 失败**（新增 6 项：包存在、首次新增、二次不叠加、
  二次全跳过、绑定落盘、改键落盘）。

---

# 变更记录

本项目遵循 [语义化版本](https://semver.org/spec/v2.0.0.html)。

---

## v4.5.43 — Qbar 直接搜动作并执行

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**（Win7 形态自带运行时）。

### 动机

动作目录有 124 个动作，但用户看得到的只有"层里已经绑上的那几个"。
剩下的等于不存在——"想起来就能用"比"记得去设置里绑"重要得多。

### 新增

打开 Qbar 输入动作名或分类即可，回车直接执行：

```
Qbar → "窗口"  → ▸ 最大化窗口 / 左半屏 / 右半屏 …
Qbar → "剪贴板" → ▸ 打开剪贴板历史 …
```

排序放在**程序之后、剪贴板之前**：先给"要打开的东西"，再给"要做的事"，
剪贴板属于兜底内容，不该压过动作。

### 实现

- `QbarKind.Action` + 分类标签"动作"；
- 构造函数注入动作目录来源（可为空，空则完全不索引，保持旧行为）；
- 最多 5 条动作命中，避免把默认搜索挤下去；
- `QbarCallbacks` 新增 `RunAction`，由 `AppHost.InvokeAction` 执行，
  因此**失败通知、使用统计**都会自动生效。

### 验证

- 自检 **2488 项通过 / 0 失败**（新增 4 项：按名称/按分类命中、无匹配不硬塞、
  回车真的执行到动作）。

---

## v4.5.42 — 组合键（两键同按）

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**（Win7 形态自带运行时）。

### 动机

层的触发键已经被占用了，"再省一个键"的手段只剩组合键：
`J`+`K` 关标签、`D`+`F` 复制，接近 Vim 手感。

### 新增

设置 → 组合键：键1 + 键2 + 动作 + 添加。**只对配置过的键对生效**，其它键延迟为零。

### 为什么第一个键必须先"扣住"

判定"同时按"只能在第二个键到来那一刻做。若第一个键先放行，
用户会看到"先打出一个字符、再执行动作"——比不生效更糟。
所以第一个键最多被扣 <b>70ms</b>：

| 情况 | 行为 |
|---|---|
| 70ms 内来了配对的第二个键 | 执行动作，两个键都不输出 |
| 70ms 内抬手 | 立刻补发"按下+抬起"，当成普通点按 |
| 70ms 内来了不相干的键 | 先补发扣住的键，再放行新键 |
| 超过 70ms | 计时器补发，恢复正常输入 |

### 实现

`TryChord` + `FlushChordPending` + 一个 70ms 的单次 `System.Threading.Timer`；
`_chordForwarded` 记住"补发过的键"，它的抬起要放行（否则前台会收到孤立的抬起）。
自检通过注入时钟验证，不依赖真实等待。

### 已知边界

- 被配置的那两个键会有约 70ms 的按下延迟——这是判定同按的必然代价，
  所以**不要**把高频使用的键（空格、常用字母）配成组合键；
- 组合键与触发键的层互斥优先级：层 > 组合键（在层里按这两键走层绑定）；
- 组合键不参与连发。

### 验证

- 自检 **2483 项通过 / 0 失败**（新增 7 项：扣住、配对触发、不配对补发、
  单独点按补发、不误触发）。

---

## v4.5.41 — 文本片段：输入触发词自动展开

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**（Win7 形态自带运行时）。

### 动机

重复输入邮箱、地址、话术、代码脚手架，是办公场景里最高频的浪费。

### 新增

设置 → 文本片段：触发词（如 `;mail`）+ 展开内容（可换行）+ 添加。

### 为什么规则定得很"小气"

片段展开是**不可逆的输入副作用**：误触发会把用户正在打的字替换掉，
比"没反应"糟糕得多。所以：

1. 触发词**必须以非字母数字开头**（`;mail`、`/sig`）—— 正常打字几乎不会出现；
2. 必须落在**词边界**（`x;mail` 不触发 `;mail`）；
3. **大小写敏感**，避免"以为配了两条其实只命中一条"。

### 实现取舍

- 只认 ASCII（US 布局）：**不走 `ToUnicodeEx`**，因为那个 API 会改变死键状态、可能干扰输入法；
- 认不出的键（方向键/功能键/中文输入）**立即清空缓冲区**，宁可丢一次展开也不跨键拼出假词；
- 带 Ctrl/Alt/Win 的按键不计入（那是命令不是输入）；
- 展开 = 删掉触发词（N 次 Backspace）+ 输入内容，**在动作队列里执行**，不占钩子线程。

### 已知边界

- **输入法组合态下不保证生效**：中文输入过程中触发词不会进入缓冲区；
- 只在**可编辑控件**里有效，弹窗/只读区域会因为删不掉而错乱（暂不检测目标控件类型）；
- 非 US 键盘布局的符号位可能对不上。

### 验证

- 自检 **2476 项通过 / 0 失败**（新增 10 项：合法触发词、词边界、最长优先、大小写敏感、缓冲截断）。

---

## v4.5.40 — 任意键双击动作：不占前缀键也能多一层用法

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**（Win7 形态自带运行时）。

### 动机

触发键的层需要"按住前缀"，双击 Caps 打开 Qbar 这类捷径很有用，
但以前只有 Caps（`DoubleTapCaps`）和触发键（`DoubleTapAction`）支持。
现在**任意键**都能配双击动作。

### 新增

设置 → 双击动作：选键 + 选动作 + 添加。单击完全保持原样。

### 语义（三条，缺一不可）

1. **第一次按下照常放行** —— 该打字就打字，不改变单击行为；
2. **窗口内（420ms）的第二次按下被吞掉**，改为执行动作，不会打出第二个字符；
3. 触发后**连同抬起一起吞**，否则前台会收到"没按下过的抬起"（游戏/远程桌面会判输入异常）。

自动重复的 down 不算"第二次按下"，否则按住会疯狂触发。

### 实现

`HotkeyEngine.TryRunDoubleTapGesture`：按内容指纹缓存 `vk → 动作` 映射；
`_gestureLastTick` 记时间、`_gestureSwallowUp` 记要吞的抬起；状态复位时清计时。

### 验证

- 自检 **2466 项通过 / 0 失败**（新增 5 项：首次放行、二次吞掉、抬起吞掉、
  动作执行、超窗口回落）。

---

## v4.5.39 — 按应用自动启用层：切到 IDE 自动带上开发层

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**（Win7 形态自带运行时）。

### 动机

触发键的层要"按住才生效"，跨软件切换时每次都得先按一下前缀键。
机械键盘用户的心智是"一套布局对一类软件"，所以需要**按前台应用自动叠加**。

### 新增

设置 → 按应用自动启用层：填进程名（`Code.exe`，大小写不敏感）+ 选层 + 添加。
切到该程序时自动叠加对应层；切走自动退出。状态可在日志里看到。

### 关键设计：叠加，不是接管

| | 触发键的层 | 按应用的叠加层 |
|---|---|---|
| 生效时机 | 按住触发键 | 前台是该进程 |
| 未绑定的键 | **吞掉**（层接管键盘） | **原样放行** |
| 能否打字 | 不能 | **能** |

这条区别是硬要求：如果照抄"层接管"的语义，在 IDE 里打字会被整片吞掉，
功能就没法用。所以叠加层只认"绑过的组合键"，其余按键一律不干预。

实现：

1. `ForegroundWatcher`：`SetWinEventHook(EVENT_SYSTEM_FOREGROUND)`，事件驱动、无轮询；
2. **只取进程名**，不取窗口标题、不取路径、不上传（设置页写明）；
3. 引擎里 `AppLayerId` 是 volatile 字段，钩子线程直接读；
4. 命中后走与层内绑定相同的执行路径，未命中返回 false 让按键照常走；
5. 改规则后立即重算，不用等下次切窗口。

### 已知边界

- 叠加层目前**不参与连发/连续调节**（音量这类动作按住不会连续）；
- 组合键 id 沿用 `caps_` 前缀的历史约定，界面上从层里绑就行，不用手写；
- 前台进程取不到时（受保护进程）不叠加，不影响原有按键。

### 验证

- 自检 **2461 项通过 / 0 失败**（新增 10 项：进程名规范化、命中/未命中、
  进入前放行、命中后吞掉并执行、未绑定的键放行）。

---

## v4.5.38 — 使用统计：把"省了多少时间"变成看得见的数字

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**（Win7 形态自带运行时）。

### 动机

产品卖点是"提升效率、节省时间"，但用户感受不到 —— 除非量化出来。

### 新增

设置 → 使用统计：`已执行 1,234 次动作 · 今日 56 次 · 最常用：发送 Tab（900 次）`，可一键清空。

实现约束（全部为隐私与性能考虑）：

1. **只记动作 id 与次数**，不记按键内容、不记窗口标题、不上传；
2. 纯本地文件 `usage.json`（与其他数据同目录，可随备份一起走）；
3. 内存累加、每 20 次落盘一次，退出时补一次 —— 不占按键热路径；
4. 只保留最近 30 天；文件损坏时当空账重来，绝不影响主流程。

### 验证

- 自检 **2451 项通过 / 0 失败**（新增 7 项：累计、今日、排行、空 id、落盘、坏文件容错）。

---

## v4.5.37 — 基础改键：不按前缀键也能直接换键（Caps↔Esc 等）

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**（Win7 形态自带运行时）。

### 动机

以前所有"改键"都挂在层上：按住触发键，按键才有另一套含义。
但用户最朴素的诉求是 **"把这个键直接换成那个键"** —— Caps 占着最好的位置却最没用、
笔记本没有独立 Home/End、Ctrl 与 Alt 的位置反人类。
这些都不该要求"先按住一个前缀键"。

### 新增

设置 → 基础改键，四组一键启停的预设：

| 预设 | 效果 |
|---|---|
| Caps ↔ Esc | 两个键互换（Vim 党最常改） |
| Ctrl ↔ Alt（左） | 左手区互换 |
| Caps → Ctrl | 把 Caps 变成第二个 Ctrl |
| Win ↔ Alt（左） | 与 Ctrl↔Alt 不同的习惯流派 |

状态行会列出当前生效的映射；有映射时出现"清除全部"。

### 实现要点

1. **始终生效**，不依赖触发键；只在**基础层**生效 —— 层内绑定优先（层是"临时接管键盘"）。
2. **成对转发 down/up**，不是按下发一次 Tap：按住不放时，系统对物理键的重复 down
   会被原样转发成目标键的重复，效果与真实按住一致。
3. **防粘键**：记录"谁按下了"，抬起时松开对应目标键；引擎禁用/状态复位时统一释放。
   （粘键是这个功能最典型的翻车方式：某个键会一直处于按下状态。）
4. **缓存**：按内容指纹判断映射表是否需要重建，避免每次按键都解析键名。
5. 非法键名、"自己映射自己"一律忽略，不让钩子白吞按键。

### 已知边界

- 把某键改成**修饰键**（如 Caps→Ctrl）时，注入的修饰键不会被本引擎的层判定识别，
  层内组合键仍以物理修饰键为准；
- 同一源键只保留一条映射（后写的覆盖先写的），避免界面显示两条却只有一条生效。

### 验证

- 自检 **2444 项通过 / 0 失败**（新增 11 项：预设启停、同源去重、非法输入、指纹、描述）。

---

## v4.5.36 — 动作执行失败也会发通知（动作名 + 原因 + 时间）

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**（Win7 形态自带运行时）。

### 现象

动作执行成功时界面有提示，**失败时却什么都没有** —— 只有日志里一行 `动作未执行`。
用户按了快捷键、屏幕没反应，只能靠猜：是没绑上、程序没起、还是权限不够。

### 原因

`AppHost.InvokeAction` 只做两件事：成功写 INFO、失败写 WARN。失败路径**没有任何通知出口**。
更糟的是动作内部抛异常时没人接：异常会一路冒到动作队列线程。

### 修复

1. **统一失败通知**，与成功提示走同一个 Toast、同一个 `ShowToast` 开关：
   ```
   ✗ 没能打开网址：拒绝访问 · 14:37:02
   ```
   `✗` 沿用设置页状态行既有的失败标记；文案沿用 `UiText.Failed` 的"没能…：原因"口径。
2. **异常在此收口**：动作抛异常时记 ERROR + 弹失败通知，动作队列不再被异常打断。
3. **不重复弹**：动作自己通常已经解释过原因（"没能打开文件夹：不存在"），
   本次调用内已弹过就不再补一条。

### 覆盖范围

所有经过 `AppHost.InvokeAction` 的动作：键盘绑定、触发键短按/长按动作、层内绑定、
宏回放、连续调节（音量/亮度）、按键测试页的"试一下"。

**不覆盖**：Qbar 自带的命令（`Act.*`），它们本就有各自的提示，且失败路径不是同一条；
以及引擎内部的按键判定（那是逻辑，不是动作）。

### 验证

- 自检 **2433 项通过 / 0 失败**（新增 7 项：失败文案的动作名/原因/时间/前缀/去句号）。

---

## v4.5.35 — 管理员模式下「选中文字 → 直接搜索」恢复可用

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**（Win7 形态自带运行时）。

### 现象

开着管理员模式时，在浏览器里选中文字按快捷键搜索，取不到选区 ——
功能像"死"了；切回普通权限立刻恢复。

### 原因

取词的 5 条通道（UIA → WM_COPY → SendInput → 线程级注入 → Ctrl+Insert）
**全部运行在提权进程里**。管理员模式下本进程是高完整性，于是：

| 通道 | 为什么在提权进程里失效 |
|---|---|
| UIA | Chromium 系**拒绝向提权客户端**暴露无障碍树 |
| SendInput / 线程级注入 | Chromium 过滤合成输入，且高完整性投递到低完整性应用本身也常被拒 |
| WM_COPY | Chromium 根本不实现这条消息 |
| Ctrl+Insert | 同第二条 |

注意：这**不是** UIPI"拦了管理员向普通程序注入"——UIPI 只拦低→高。
真正的断点是"浏览器不愿把无障碍树交给一个比自己权限高的客户端"。

### 修复

新增 **普通权限取词代理**（`Core/Text/SelectionProxy.cs`）：

1. 本地 5 条通道都失败、且当前是管理员时，用 **explorer 的令牌**拉起
   一个一次性子进程（同一个 exe + `--pick <管道名>`），它以普通权限运行，
   客户端完整性级别与浏览器相同，三条通道立刻恢复。
2. **管道方向反着来**：由子进程建服务端、主进程当客户端 ——
   高完整性进程创建的对象默认禁止低完整性写入，反过来（高连低、读）才通。
3. **非常驻、不弹 UAC、不提权**：只在需要时启动，用完即退；不构成提权通道。
4. 失败一律退回本地结果，不影响原有行为；连续触发有防重入保护。

### 兼容性

- **普通权限下完全不走这条路**（一行都不会执行），行为与 v4.5.34 一致；
- 管理员模式下若目标程序**也是管理员**，仍然取不到（Windows 隔离规则，无解）；
- 新增诊断开关 `--pick-test <结果文件>`：走一遍完整链路并写出耗时与结果。

### 验证

- 自检 **2426 项通过 / 0 失败**（新增 5 项：代理参数解析）。
- 手工验证：代理进程与管道回传实测连通（约 350–760ms），无窗口、无托盘，
  取不到时退出码 2、取到时为 0。

---

## v4.5.34 — 管理员模式的开机自启改用计划任务：登录不再弹 UAC

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**（Win7 形态自带运行时）。

### 现象

打开「以管理员身份启动」后，每次开机登录都会弹一次 UAC 确认框。
用户要么每天点一次「是」，要么干脆关掉管理员模式 —— 而关掉之后，
对着 King Of Focus 这类提权程序按快捷键又完全不生效。

### 原因

自启走的是 `HKCU\...\Run`。这个位置**无法声明"以最高权限启动"**，
系统只能先按普通权限拉起进程，再由程序自己 `runas` 一次 —— 那次 `runas`
就是用户看到的 UAC 弹窗。

### 修复

新增计划任务载体（`StartupTask`），按"是否管理员模式"自动选择：

| 场景 | 自启载体 | 登录时 |
|---|---|---|
| 普通权限 | `HKCU\Run` | 静默启动 |
| 管理员模式 | 计划任务（`HighestAvailable`） | **静默提权，不弹 UAC** |

要点：

1. **两种载体互斥**：切换时把另一种删干净。同时存在会拉起两个实例。
2. **COM 优先、schtasks 兜底**：先走任务计划 COM 接口（不起外部进程、
   不受命令行黑名单影响），失败再退回 `schtasks /Create /XML`。
3. **失败自动降级**：注册失败（用户拒绝 UAC / 组策略禁止）时退回注册表自启，
   保证"至少还能开机启动"，下次以管理员启动时自动转回任务。
4. **自愈**：任务里记的是绝对路径，exe 被挪动后启动时会自动重建。
5. **关闭管理员模式时**：会把遗留的计划任务一并删除，否则开关等于没关。

### 验证

- 自检 **2421 项通过 / 0 失败**（新增 20 项）：载体选择四种组合、
  任务清单的权限/触发器/参数/转义、UTF-16 编码、注册失败返回 false。

---

## v4.5.33 — 触发键 tap-hold 语义收敛：短按必发原键、长按必不发、松手不补发

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**（Win7 形态自带运行时）。

### 现象

把 Tab 配成触发键后，长按切层仍偶发"松手又跳一下焦点"；快速连按两下时会漏掉一次。

### 原因

两处判定各自独立，且都没有"最终一次"的兜底：

1. **长按判定靠界面线程计时器**。纯按住（中途一个键都不按）时只有 `DispatcherTimer` 在跑，
   界面一忙就晚到；松手那一刻 `_layerActive` 仍是 `false`，于是被当成短按补发原键。
2. **补发守卫用了 `_triggerHeld`**。快速连按时第二次按下已把 `_triggerHeld` 置真，
   第一次的补发被一起丢弃 —— 表现为"按了没反应"。

### 修复

- **松手前补判一次**（在清 `_triggerHeld` 之前）：按满 `HoldMs` 就一定按长按处理，
  该吞的全吞，也不会出现"长按了却什么都没发生"。
- **短按判据改为"是否真的进过层"**（`_layerActive` / `_tapHandled`），
  不再拿时长去猜——时长只负责"进不进层"，发不发原键由结果决定。
- **补发守卫只挡"层已生效"**，不再挡 `_triggerHeld`；补发属于已经结束的那一次按键。
- 判定标准（明确）：起点 = 触发键按下瞬间；阈值 = 该触发键的 `HoldMs`（默认 200ms）；
  判定时机 = ① 每个按键事件用 `TickCount` 即时比对（主）② 界面计时器 20ms 轮询（纯按住兜底）
  ③ 松手瞬间最终补判（保证一致）。

### 验证

- 自检 **2401 项通过 / 0 失败**（新增 11 项）：短按补发、连按两次都补发、
  长按无中途事件不补发、长按含自动重复全程吞掉且松手不补发。

---

## v4.5.32 — 修键盘引擎：切层后按键仍漏给前台、长按被误判成短按、抬起事件不成对

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**（Win7 形态自带运行时）。

### 现象

按住 Tab（触发键或子层键）切层后，**层已经切好，其它程序里 Tab 的焦点切换仍在持续发生**；
偶尔还会出现"松手瞬间焦点又跳一下"。两者都只在层生效前后出现，日常打字不受影响。

### 原因

按可能性排序，四条各自独立、可叠加：

1. **回调异常等于放行（fail-open）**：`KeyboardHook` 的 `catch` 只记日志，`swallow` 保持
   `false` 并落到 `CallNextHookEx`。进层前 Tab 只走一个轻量分支，进层后才执行
   `OnKeyDownInLayer` 那段重代码；一旦它有确定性异常（空引用、绑定数据异常、P/Invoke 失败），
   **每一次自动重复都会被漏出去**。
2. **阈值判定依赖界面线程**：`DispatcherTimer` 是 Background 优先级，界面一忙就顺延，
   200ms 的阈值实际可能 300~400ms 才生效；这段"已按住未进层"的窗口正是漏键窗口。
   `_layerActive` 还是普通字段，由界面线程写、钩子线程读，无同步语义。
3. **长按被误判成短按**：阈值晚到 → 松手那一刻 `_layerActive` 仍是 `false` → `cleanTap` 成立
   → `OnTriggerUp` 补发一次原键。用户看到的是"切完层松手，焦点又跳一下"。
4. **抬起不成对**：`OnTriggerUp` / `OnTriggerDown` / `ResetTriggerState` 都整表清
   `_swallowedUp`。"先松触发键、再松层内键"这个最自然的顺序，会让层内键的 up 漏给前台 ——
   前台收到一个"从未按下过的抬起"，游戏 / 远程桌面 / WebView2 会判定输入异常。

### 修复

1. `KeyboardHook.SwallowOnError`：异常时把决定权交回引擎，按层语义给出"吞/放"，不再一律放行；
   日志补上 vk 与按下/抬起方向。
2. 阈值判定前移：钩子在每个 down 上先比一次 `TickCount`，够阈值就地进层，不再等界面线程；
   `_layerActive` 改 `volatile`。计时器保留，只负责"按住后一个键都不按"的纯等待。
3. `cleanTap` 增加"按住时长 < HoldMs"硬判据；补发投递到动作队列后**再次**校验
   `_triggerHeld / _layerActive`，避免层已生效还往前台发键。
4. 抬起改为"按 vk 记账"：`_swallowedUp` 不再整表清空（仅超 64 条兜底），
   `OnKeyEvent` 第 3 步对欠账的 up 补吞。
5. 钩子加**看门狗**：每 3 分钟在钩子线程内**先装新钩子再卸旧钩子**（无空窗）。
   低级钩子被系统静默摘除后句柄仍非零、无 API 可查，定期原子重装是唯一可靠兜底；
   原先只有 `Stop()+Start()` 的 80ms 全放行窗口。

### 验证

- 自检 **2390 项通过 / 0 失败**（新增 14 项）：无计时器也能进层、孤儿 up 仍被吞、
  长按不补发 / 短按仍补发、异常兜底的四种情形。
- `dotnet build -f net10.0-windows` 0 错误。

---

## v4.5.31 — 修键盘引擎：子层键（Tab 等）按住反复触发原生焦点、停不在层；子层状态可见

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**（Win7 形态自带运行时）。

### 现象

在 King of Focus 这类页面里用本软件时，按住 **Tab**（被配置为子层键）预期应切到另一层，
实际却持续不断地重复触发 Tab 原生的焦点切换、始终切不到目标层；触发键的重复按下也偶尔
把已进的层拆掉重进，表现为"反复触发、停不在层"。

### 原因

键盘引擎 `HotkeyEngine` 有几处缺陷叠加：

1. **触发键自动重复误判**：用"两次 down 间隔 <100ms"区分"系统自动重复"和"重新按下"，
   Windows 首次重复延迟默认 250–500ms 且可调，键盘重复速率调慢后第二次 down 会被误判成
   "重新按下"，`ResetTriggerState` 把层拆掉重进 → 反复进层。
   改为以"同物理键是否仍按住"为主判据，100ms 仅作 up 丢失兜底。
2. **子层键重复 down 误拼组合**：已按住的子层键的重复 down 会落进组合键查找，拼出
   `caps_tab_tab`，一旦存在绑定就反复触发。改为重复 down 直接吞掉、不再查绑定，并补记
   吞键集合避免 up 漏发。
3. **子层状态不可见**：子层激活只写私有字段，界面 / OSD 看不到"已切到某子层"，也发不出
   层变更事件。新增 `ActiveSubLayer` 属性与 `SubLayerChanged` 事件（纯增量）。
4. **退出时子层状态残留**：松开触发键未清空子层状态，`ActiveSubLayer` 残留。已在复位 /
   退出时清空并广播。
5. **`HoldOnOtherKey=false` 时子层键漏给前台**：触发键已按下但未到长按阈值时，子层键会
   漏给前台（Tab 连续跳焦点）。改为该窗口内子层键立即进层并被吞掉（唯一一处窄范围行为
   变化，已在代码注释标注）。

### 影响范围

- 所有用"触发键 + 子层键"组合的层（Tab / Ctrl / Shift / Alt / Win 子层均受益）；
- 触发键长按进层的稳定性；界面若接入 `SubLayerChanged` 可显示当前子层；
- 默认行为保持：非层内按键的自动重复依旧正确放行，未被吞。

### 验证

- `dotnet build -f net10.0-windows -c Release`：0 错误；
- `InputPlus.exe --selftest`：**通过 2376 项，失败 0 项**，含新增两组回归用例
  （子层重复不触发 `caps_tab_tab`；`HoldOnOtherKey=false` 时阈值前子层键立即进层）。

---

## v4.5.30 — 「输入文本」注入的按键补上扫描码（修：密码框只落一部分字）

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**。

### 现象

用「输入文本」（Tab+W）往 **RustDesk 的固定密码框**里填 14 位密码，
框里只落了 11 位；换个长度就是"少几个"，密码自然校验不过。

### 原因：`SendInput` 只填了虚拟键，`wScan` 留 0

短文本纯 ASCII 走**真实按键**通道，逐字发 `(Shift?) + 键按下 + 键抬起`。
这条通道里 `KeyInput` 的扫描码参数一直没传，于是每个按键都是 `wScan = 0`。

普通编辑框不介意：系统会按虚拟键正常投递。
但**靠扫描码认键的程序**会认不出这些合成按键 —— 远程桌面客户端（RustDesk）
正是典型：它把本地按键的扫描码原样转给被控端，`wScan = 0` 的按键会被丢掉。

实测（Win11 + RustDesk 固定密码框，14 位 `Ab3!kL9@xY2#zQ`）：

| 注入方式 | 落下的字数 |
|---|---|
| `wScan = 0`（修复前） | 7（正好是**不需要 Shift** 的那 7 个：`b 3 k 9 x 2 z`） |
| 带真实扫描码（修复后） | 14 ✅ |

同一个坑在 `Ctrl+C` 上踩过一次（`CopyChord` 的注释里有记录）；那次只修了复制。
这次把"补扫描码"放到 `KeyInput` 里**统一做**：所有注入按键（文本、宏、组合键）
都带上 `MapVirtualKey` 查出来的真实扫描码，Unicode 注入则保持字符码不动。

### 影响范围

- 所有走「真实按键」通道的短 ASCII 文本（密码、邮箱、卡号），在认扫描码的目标程序里；
- 宏播放里的文本步骤、以及 `keys` 模式，走同一条通道，一并修好；
- 剪贴板粘贴（≥40 字）与 Unicode 注入（中文/emoji）不受影响 —— 它们本来就不经过按键。

### 验证

- 内置自检 **2364 项全过**（新增 7 项：Shift / 字母 / 数字 / 符号键的扫描码，
  外加"密码里每个字符的键都带扫描码"和"Unicode 模式的字符码没被改写"）。
- 新增可复跑的端到端脚本 `tools/e2e_typing_scancode.py`：自己装 `WH_KEYBOARD_LL` 钩子，
  直接看程序注入出来的按键有没有扫描码。修复前 42/42 个按键全为 0（FAIL），
  修复后 0 个缺失（PASS）。
- 真机（RustDesk 固定密码框，Tab+W 触发，中文输入法开/关各一轮）：
  13 位 / 14 位 / 16 位三组密码 **全部逐字落下**。

---

## v4.5.29 — 「输入文本」在大写锁定开着时把字母大小写打反

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**。

### 现象

用「输入文本」往密码框里填密码，**偶尔**被判"密码错误（注意大小写）"。
同一段文字，重按一次有时又对了。

### 原因：注入计划只看布局，没看大写锁定

短文本纯 ASCII 走的是**真实按键**通道（`InputSender.TryTextAsKeys`）：
先用 `VkKeyScanEx` 把每个字符翻成「虚拟键 + 要不要按 Shift」，
再把这些按键塞进 `SendInput`。

问题在于 `VkKeyScanEx` 给出的 Shift 是**大写锁定关着时**的答案。
而大写锁定开着时，字母键的语义是**反的**：

| 用户想要 | 计划发的键 | CapsLock 关 | CapsLock 开 |
|---|---|---|---|
| `A` | Shift + A | `A` ✅ | `a` ❌ |
| `b` | A（不带 Shift） | `b` ✅ | `B` ❌ |

于是整串字母的大小写**原样翻面**：密码 `Passw0rd` 打出来是 `pASSW0RD`，
数字与符号不受影响 —— 所以看起来"只错了一部分"。

**触发条件**：① 大写锁定开着；② 文本含拉丁字母；③ 走真实按键通道。
**影响范围**：「输入文本」动作、宏里的 `text` 步骤、所有短 ASCII 文本。

### 修法

每批发送前读一次 `GetKeyState(VK_CAPITAL) & 1`，把「布局给的 Shift」与
「大写锁定」异或一次，**且只对字母生效**（`NeedsShift` / `IsCapsSensitive`）。
数字符号不参与翻转，否则 `!` 会被打错。按批读而不是全程读一次，
是为了长文本发送期间用户真去按了 CapsLock 也能跟上。

### 验证

- 内置自检 +12 项：翻转判定四种组合 + 按英文布局算的整串 Shift 计划。
- 真机：`AbcZz9!@#` 在 Caps 开着时旧版打成 `aBCzZ9!@#`，新版逐字节一致；
  `ES_PASSWORD` 密码控件在 Caps 开/关各 3 组密码全部一致。
- 新增 `tools/e2e_typing_capslock.py`（真钩子 → 进层 → 动作 → 记事本读回），
  旧版输出 `pASSW0RD!aBc`，新版 `Passw0rd!AbC`，并断言打完字 CapsLock 状态没被改掉。

---

## v4.5.28 — 更新功能三处修复：任务栏可见 / 下载可取消 / 选对安装包

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**。

### ① 启动时的更新提示框"看不见"，任务栏也没有

**原因**：窗口是 `WindowStyle="None" + AllowsTransparency="True"`，并且
`ShowInTaskbar="False"`。而启动时的检查是静默跑的，本进程通常**不是前台进程** ——
`Show()` 内部调的 `SetForegroundWindow` 会被 Windows 的**前台锁定**拒绝。
窗口其实建出来了，只是压在别的窗口底下，任务栏又一点痕迹都没有，
用户的感觉就是"更新提示根本没弹"。

**修法**
- `ShowInTaskbar="True"`（配 `ShowActivated="True"`）：任务栏有正常窗口项，
  标题就是「发现新版本」；
- 显示后 `Topmost = true` → `Activate()` →
  `WindowService.ForceForeground(allowUnlockTimeout: true)`
  （三步加严：直接抢 / `AttachThreadInput` 挂到前台线程 / 临时解除前台锁定）；
- 置顶**不是永久的**：用户切走（`Deactivated`）或 1.2 秒后已不是前台，就撤掉 ——
  它只需要"出现时一定看得见"，不该长期压在别人的窗口上面。

### ② 点了下载就取消不了，也关不掉窗口

**原因**：`OnDownload` 把三个按钮全 `IsEnabled = false`，而 `DownloadAsync`
**根本没接 `CancellationToken`**；窗口又是无标题栏的（没有 ×），Esc 也没处理 ——
慢网下只能干等，连接卡住时等于卡死。

**修法**
- 下载中按钮区换成**只留「取消下载」**（跳过 / 稍后 / 下载都隐藏）；
- `CancellationTokenSource` 贯穿 `HttpClient.GetAsync`、流读写、重试等待 ——
  取消**立刻**生效，不用等这一轮缓冲读完；
- 取消后：删掉半截安装包、收起进度条、恢复按钮，状态显示「已取消下载，可重新下载」。
  删除带 4 次重试：刚写完的 exe 常被 Defender 之类即时扫描捏着句柄，一次删不掉
  （实测原来会留下半个安装包）；
- `Esc` = 下载中取消 / 空闲时关窗；关窗（含 Alt+F4）自动取消下载；
- 「关于」页的下载入口同样改成"按钮变成「取消下载」"，两处行为一致。

### ③ Win11 上被推 60 多 MB 的更新包

**原因**：`CheckAsync` 只做了 `assets.FirstOrDefault(a => a.Name.EndsWith(".exe"))`
—— 取**第一个** exe。而 GitHub 的 assets 是**按名字排序**返回的：

```
0  InputPlus-4.5.27-x64-Win7-SelfContained.exe   67 MB   ← 被选中
1  InputPlus-4.5.27-x86-Win10-Win11.exe         3.2 MB
2  InputPlus-4.5.27-x86-Win7-SelfContained.exe  59 MB
3  InputPlus.exe                                3.2 MB   ← 本该是这个
```

`InputPlus-…` 里的 `-` 排在 `InputPlus.` 的 `.` 前面，
所以 Win7 自包含包永远排第一。系统版本、进程架构**完全没参与判断**。

**修法**：新增 `PickAsset(names, legacyWindows, arch)`，按特征打分挑包 ——
系统家族匹配 +1000 / 不匹配 −500；架构匹配 +200 / 不匹配 −100；
体积偏好 +50（Win10+ 选瘦包、Win7 代选自包含包）；再减去名字长度让裸名主包优先。
系统判定用 `OSVersion.Version.Major < 10`（Win7 / 8 / 8.1 都只能拿 .NET 7 自包含包），
架构取 `RuntimeInformation.ProcessArchitecture`（非 x86 一律按 x64，ARM64 上是 x64 模拟）。
**没有完全匹配的包时不在程序内下载**（`UpdateInfo.MatchedSystem = false`），
只给下载页链接 —— 免得把不匹配的包装上去。

### 顺带修的界面问题

状态文字原来和按钮**挤在同一个 Grid 格里**，新文案一变长就压在「跳过此版本」上面
（英文下会被挤成 `Down…`）。现在状态文字独占一行，进度条在它下面，按钮单独一行。

### 验证

两张实机截图（`docs/screenshots/`）：

- `update-downloading.png` —— 下载中只剩「取消下载」，进度 4%；
- `update-canceled.png` —— 点过取消之后：状态「已取消下载，可重新下载」，按钮恢复。

- 自检 **2345 项全过**（新增 17 项）：四种「系统 × 架构」喂真实资产名、期望值写死；
  取消下载必须返回 `Canceled = true`，且不带错误文案、不留文件路径；
- **实机（Win11 x64）跑真实接口**：`asset=[InputPlus.exe] size=3298337 matched=True`
  —— 3.1 MB，不再是 67 MB；
- **实机弹窗**：扩展样式 `0xC0000`（含 `WS_EX_APPWINDOW`）、任务栏有按钮、抢到前台；
- **实机下载 20 MB 假包**（约 210 KB/s）：界面只剩「取消下载」→ 点一下 →
  状态变「已取消下载，可重新下载」，`updates/` 里的半截文件删干净；
- 中英文各截一遍：下载中 / 取消后两种状态都正常，文字与按钮不再重叠。

---

## v4.5.27 — 修：语言下拉显示成 `LocLanguage { Code … }`

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**。

设置 → 外观 → **界面语言** 那个胶囊里显示的不是「简体中文 / English」，
而是一长串 `LocLanguage { Code = zh-CN, DisplayName = 简体中文, IsBuiltIn = True }`
（窄胶囊里只露出前几个词）。中英文界面都这样。v4.5.26 引入的 bug，只有这一处受影响。

### 为什么会这样

三个因素叠在一起：

1. `LocLanguage` 是 **record**，默认 `ToString()` 就是
   `LocLanguage { Code = …, DisplayName = …, IsBuiltIn = … }`；
2. 下拉框的胶囊部分显示的是 `ComboBox.SelectionBoxItem`（不是列表项），
   而这条路径在自定义 `ControlTemplate` 里**不保证**用 `DisplayMemberPath` 取值 ——
   取不到就把对象本身丢给 `ContentPresenter`，于是画出来的是 ToString；
3. 下拉框的下拉**列表**走的是另一条路，看起来是正常的，
   所以只瞄一眼列表会以为没问题。

### 怎么修的

- 下拉框改用 **`ItemTemplate`**（`<TextBlock Text="{Binding DisplayName}" />`）——
  胶囊和列表两条路都会走模板，不再依赖 `DisplayMemberPath`；
- 顺带给 `LocLanguage` **重写 `ToString()` → `DisplayName`**：
  这是给界面、日志、断言直接用的对象，任何一条显示路径都不该漏出类型名；
- **自检 +4 项**（总 2328）：每个语言的 `ToString()` 必须等于显示名、且不含 `LocLanguage`。

### 为什么直到用户反馈才发现

这一行在设置页**折叠线以下** —— 之前的截图与逐页审计都只截到首屏，
所以"语言下拉里到底显示成什么样"从没被看到过。现在补了一张
`--render` 固定产出的 **`settings-appearance.png`**（自动滚到「外观」区），
语言、主题、键盘尺寸一起进截图回归。

---

## v4.5.26 — 界面多语言：简体中文 / English 实时切换，不用重启

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**。

设置 → 外观 → **界面语言** 里切换，选完立刻生效：所有窗口、托盘菜单、提示气泡、
对话框、动作名称与说明、日期时间格式一起换成新语言，**不需要重启程序**。
默认仍是简体中文，英文包已内置在 exe 里（单文件发布后也不依赖磁盘）。

### 改了什么

- 界面文案全量接入：XAML **506 处**（文本、按钮、表头、提示、水印、无障碍名称）
  + C# **976 处**（`Loc.T` 686 / `Loc.F` 268 / `Loc.Cat` 15 / `Loc.Join` 7 ——
  提示信息、错误消息、弹窗标题与正文、Toast、托盘菜单、动作标题与说明、按键名、
  同步与更新的结果文案、宏步骤、备份分组名、层级行、Qbar 结果行）；
- 日期时间等**动态内容**也跟着走：时间、日期、时长格式化统一走当前语言区域
  （中文 `HH:mm:ss` / 英文 `h:mm:ss tt`），不再散落 `ToString("HH:mm:ss")`；
- 英文包覆盖 **1856 条原文中的 1855 条**（剩下 1 条是语言自身的名字「简体中文」，
  永远显示原文）；品牌与站点名按通行英文写法罗马化（淘宝 → Taobao、
  知乎 → Zhihu、哔哩哔哩 → Bilibili），不出现"拼音夹汉字"的中间态；
- **通知与一次性提示也算界面**：窗口绑定（`槽位 2 ← 微信`）、剪贴板、自定义按键、
  同步/备份/更新/WebDAV 的结果文案全部走翻译，不再是"页面翻了、Toast 还是中文"。

### 怎么保证"没漏翻"（三道尺子）

漏翻是这类改造最容易翻车的地方，而且**不会报错**——界面照旧显示中文原文。
所以除了人看截图，还立了三道可反复执行的检查：

1. **静态查漏** `python tools/i18n.py check`：扫源码里所有中文字面量与 XAML 属性，
   和语言包逐条对账（缺译文 / 多余条目 / 占位符个数不一致）。
2. **运行期审计** `InputPlus.exe --render <目录> --render-diag`：
   把每个页面离屏渲染一遍，同时**遍历视觉树把真正显示出来的文本抓下来**
   （`TextBlock.Text` / `Content` / `Header` / `ToolTip` / `Window.Title`），
   凡是还含汉字的连同来源控件名写进 `untranslated-<页面>.txt`。
   这一条抓的是静态扫描看不见的：动态拼接、插值、数据驱动的文案。
   本次就是靠它把"页面上还剩 58 处中文"一路清到 0 的。
3. **自检断言**（`--selftest`，新增 46 项，总 2324 项）：
   语言发现与归一化、英文包无空译文、**译文中不得残留汉字**、
   占位符与原文一致、切语言后译文/`Culture`/12 小时制/令牌自动刷新、
   `Loc.F` 参数不足不抛异常、`Loc.Cat`/`Loc.Join` 的空格与连接符规则。

### 实现思路（为什么能做到不重启）

三件事各管一段：

1. **原文即键**（gettext 风格）：语言包就是一个 `{"中文原文": "译文"}` 的字典，
   查不到就原样返回原文 —— 所以**永远不会露出 key**，漏翻最差也只是显示中文。
   代价是同一句中文只能有一种译法（有歧义时改中文措辞，而不是加 key 区分）。
2. **XAML 用令牌绑定**：`{loc:T '原文'}` 不是取一次字符串就完，而是返回一个绑定
   到 `LocToken.Text` 的 OneWay Binding（`LocTokens.For(原文)` 全局去重缓存）。
   切语言时令牌统一发 `PropertyChanged`，WPF 自己重画 —— 这是"不重启"的关键。
   （用索引器 `[原文]` 不行：原文里的 `]`、`,`、`\` 会破坏 Binding 路径解析。）
3. **在"显示出口"上统一翻译**，而不是逐处包裹：XAML 标记扩展、`AppDialog.ApplyKind`
   （对话框标题/正文/按钮）、`AppHost.Notify`（Toast）、`ActionCatalog.Add`
   （动作目录）、`TrayIcon.ApplyText`（托盘菜单）、密码窗构造函数、`UiText.Done/Failed`
   （`已{0}` / `没能{0}：{1}` 句型）、`KeyName.Display`（按键名）、
   `ExportGroup.DisplayName`（备份分组）、`KeyboardSizePreset.DisplayName`（键盘档位）、
   `LayerName.Display`（层名）。出口收敛了，新增界面就不容易漏翻。

**拼接也得管**：有些说明本来就是两句接一句（"已加密" + "拷到别的电脑也打不开"）。
直接用 `+` 拼两句译文，中文读着没问题，英文会粘成 `recommended.Hotkeys`；
靠"译文末尾偷偷带个空格"则肉眼看不见、改一次就丢。所以提供两个拼接器：

- `Loc.Cat(段1, 段2, …)`：前段以标点结尾、后段以字母/数字开头时补一个空格，
  中文之间（标点后是汉字）不动；
- `Loc.Join(序列)`：列表连接符本身也当成一条原文去翻（中文「甲、乙」/ 英文「A, B」）。

切语言的动作顺序也有讲究：先 `Loc.Apply(code)` → 再刷新设置页 → 最后
`AppHost.NotifyLocalizedSurfaces()` 重建常驻界面（动作目录、托盘、主窗口、
Qbar、设置页事件）。

### 语言资源怎么组织

```
src/InputPlus.Localization/Assets/Lang/zh-CN.json   {"__name":"简体中文","__culture":"zh-CN"}
src/InputPlus.Localization/Assets/Lang/en-US.json   {"__name":"English","__culture":"en-US", "原文":"译文", …}
tools/lang/en-US.tsv                                   译稿（人改这份，1859 行 = 1857 条 + 2 行元数据）
tools/i18n.py                                          抽取 / 校验 / 回填 / 生成语言包
```

- 语言包以**嵌入资源**打包进程序集（`Assets\Lang\*.json`），单文件发布后也在 exe 里；
- `Loc.Discover()` 扫 `GetManifestResourceNames()` 里含 `.Lang.` 的 json，
  默认语言固定排第一，所以往目录里丢文件就等于加语言；
- json 里只有**非空译文**（空译文不写入，查不到自然回退原文），
  `__name` 是设置界面里显示的语言名，`__culture` 交给 `CultureInfo` 格式化日期时间；
- 译稿 tsv 与语言包 json 分离：tsv 给人改（`\n` 转义成 `\\n` 免得一行变两行），
  json 给程序读，`i18n.py build` 负责转换并**校验占位符个数**（`{0}` 对不上就拒绝生成，
  否则运行期 `Loc.F` 会抛 `FormatException`）。

> **本地化内核为什么单独一个程序集**：`Loc` / `LocToken` / `TExtension` 原来是主工程里的
> 类型，而 XAML 一旦引用**本程序集**的类型，WPF 就会先编一个"临时程序集"
> （`GenerateTemporaryTargetAssembly`）。它传给临时工程的中间目录是**去掉 TFM/RID 之后**
> 的路径，临时工程再把 `$(TargetFramework)\$(RuntimeIdentifier)\` 拼回去 —— 结果与正式
> 程序集**落成同一个文件**；随后 `CleanupTemporaryTargetAssembly` 把它删掉，而正式
> `CoreCompile` 已判定"已是最新"不再执行，于是 `bin` 里永远缺 dll
> （`MSB3030`，publish 阶段是 `GenerateBundle` 的 `FileNotFoundException`）。
> 拆成 `InputPlus.Localization` 后，XAML 用 `assembly=` 限定解析，不再需要临时程序集，
> 构建回到单趟编译 —— 这才是根治；之前试过的"中间目录改名""补拷贝目标"都只是掩盖。

### 以后怎么新增一种语言（不动代码）

```bash
python tools/i18n.py dump ja-JP      # 导出译稿 tools/lang/ja-JP.tsv（只写原文，译文空着）
#  …把译文填进第二列，留空的条目就沿用原文…
python tools/i18n.py build ja-JP     # 生成 Assets/Lang/ja-JP.json（自动校验占位符）
# 重新编译即可：设置界面的语言下拉里会自动多出「日本語」
```

三行命令加一个 json，`Loc`、`LocTokens`、XAML 标记扩展、托盘菜单、动作目录
全都不用改 —— 它们只认"当前语言包"这一层抽象。

### 顺手修掉的几处坑

- **查漏脚本自己也会漏**：`CS_SKIP_LINE` 里写了裸 `Log\.`，于是
  `DataPathText.Text = $"设置文件：{…}\n日志：{CoreLog.LogPath}"` 这种行被**整行**跳过 ——
  设置页底部那两行在英文界面里一直是中文，而 `check` 说"一条不缺"。
  现在只跳 `CoreLog.Warn(` 这类**方法调用**；`check` 另外会把"插值串里还剩多少条中文"
  列出来（这些串的占位符是 `{x}` 而不是 `{0}`，进不了语言包，但照样会显示在界面上）；
- **分类名"存原文、显示时翻"**：动作分类同时是身份标识（映射页的 `Tag` 比较、
  自检断言都拿中文原文比对），所以 `ActionInfo.Category` 保持原文，
  另加 `DisplayCategory => Loc.T(Category)` 专供显示；
- **键帽标题的中西文截断规则不同**：中文按 5 字截，纯英文按词截、上限 9 字符。
  判据不能是"有没有汉字"——`Qbar：Bing` 一个汉字都没有，但含全角标点，必须按中文截；
- **XAML 实体不能被二次转义**：`&#x0a;` 必须原样留给 XML 解析器，
  批处理脚本先保护实体段再转义 `&`/`'`/`"`，否则界面会显示字面量 `&#x0a;`；
- **WPF + RID 的构建坑**：XAML 引用本程序集类型后，WPF 会先编一个"临时程序集"，
  而它的落点默认与正式程序集**是同一个文件**，清理时被删掉、正式编译又已被判"最新"，
  于是 `bin` 里永远缺 dll（MSB3030 / GenerateBundle 找不到文件）。
  改中间目录只是掩盖（临时工程会用 TFM/RID 再拼回去），真正的解法是把本地化内核
  拆成独立程序集 `InputPlus.Localization`，XAML 用 `assembly=` 限定解析 ——
  不再需要临时程序集，构建回到单趟编译（详见上面那段说明）。

### 已知取舍

- 同一句中文只有一种译法（原文即键的固有代价）；
- 少数**诊断/自检类文案**（发给开发者看的提示）也一并翻了，但措辞偏直译；
- 站点名统一按英文通行写法，不再保留中文（要中文就切回中文界面）；
- **用户数据不跟界面语言走**：Qbar 引擎表（155 条品牌名 + 「默认搜索」这一行标注）
  整张表按用户数据处理 —— 它是你在设置里能自己加的表格，界面语言不改写表格内容；
  层名同理（只有程序生成的 `基础层` / `第 n 层` 会翻，自定义名原样显示，
  见 `LayerName.Display`）；窗口绑定里的进程名与窗口标题、自定义按键名也一样；
- 工具条/说明里用到 `**加粗**` 这类 Markdown 标记的地方，标记符原样显示（不走富文本渲染）。

---

## v4.5.25 — 太阳图标按 Windows 11 原版重画：空心圆环 + 分离射线

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**。

上一版（v4.5.24）把太阳画成了「实心圆盘 + 贴着圆的线」—— 圆和线连成一整块黑饼，
用户评价"黏连、不美观，比之前更差"。这一版把 Windows 11 原版的几何量出来重画。

### 原版到底长什么样

Win11 亮度横条上的太阳是 Segoe Fluent Icons 的 **E706「Brightness」** 字形，
结构是**空心圆环 + 8 根离环很远的胶囊状射线**，不是实心盘。

量法：把 `SegoeIcons.ttf` 的 E706 以 1024 em 字号 ×4 超采样渲染，从墨迹中心沿半径
按 0.5‰ 步长扫亮段 —— 得到 em 千分比，再按"墨迹直径 16 DIP"换算：

| 部件 | 原版（‰ em） | 本版（DIP） |
| --- | --- | --- |
| 圆环外半径 | 250 | **4.0**（外径 8.0） |
| 圆环内半径 | 188 | **3.0**（内径 6.0） |
| 圆环线宽 | 62 | **1.0** |
| 射线内端 | 375 | **6.0** |
| 射线外端 | 500 | **8.0**（满档） |
| 射线厚度 | 62 | **1.0** |
| **环→线间隙** | **125** | **2.0** |
| 整体墨迹 | 1000 | 16.0（原版 12，等比放大 4/3） |

换算出来全是整数，因为字形本身就是按 1/16 em 的网格设计的。

### 改了什么

- 中心从**实心椭圆**（`Ellipse.Fill`）改成**描边圆环**（`Ellipse.Stroke`，Fill 为 null），
  尺寸恒定、不随亮度缩放；
- 射线内端从"圆半径 − 0.1"（**画在圆里面**，靠圆盖住接缝）改到 **6.0 DIP**
  —— 这是"黏连"的根因，线插进圆里，两者必然连成一整块；
- 射线两端都改成**圆帽**（原版是两端带圆帽的胶囊），厚度 1.5 → **1.0**；
- 射线外端伸缩范围 4.5~7.25 → **7.4~8.0**（内端固定，所以间隙恒定）；
- 射线数量 8 根、45° 一根、旋转 360°×进度 —— 全部保留；
- 图标水平基准 12.25 → **12.0 DIP**（槽中心落在 20.0，即系统图标墨迹的中心；
  旧值 12.25 是给 E706 字形在 em 盒里偏左留的补偿，自绘对称图形不需要），
  图标槽到进度条的间距同步 13.75 → 14.0，进度条起点仍是 42.0。

> **没复刻的一处**：原版对角射线比横竖射线略长（外端 517‰ vs 500‰，视觉补偿）。
> 整组射线要绕圆心旋转，8 根必须一模一样，否则转过 45° 后长短互换、图标会随旋转
> "呼吸"。差异 0.27 DIP（200% 下半个像素），统一取横竖射线的值。

### 验证

- 自检：**2270 项通过、0 失败**，其中新增/改写 22 项专测这次的结构
  （环是描边、间隙恒 2.0 且五档不变、环尺寸不随亮度、射线只在外端伸缩）
- 真机（3200×2000 @200%，`--osd` 实显）：
  - 100% 墨迹 **32×32 px = 16.00 DIP**；环外径 7.5（抗锯齿读数，几何值 8.0）、
    内径 5.3、线宽 1.10；射线 **6.00 → 7.95**；间隙 **2.25**（几何值 2.0）
  - 30%（带旋转）：墨迹收到 **14.00 DIP**，环尺寸与间隙不变
- 与原版字形按同尺寸（32 px 墨迹）逐像素并排对照：结构、比例、间隙一致；
  差异只剩渲染器 —— WPF 抗锯齿比 GDI 字形 hinting 柔一点

---

## v4.5.24 — 太阳图标重设计（圆心固定、放射线伸缩+旋转）＋ 新增启动密码

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**。

两件事：亮度横条的太阳图标按新要求重画；软件新增**启动密码**（与备份密码完全独立）。

### 一、太阳图标：圆心固定，放射线随亮度伸缩并旋转

用户点名改了设计（之前是系统字形 E706 + 整字形缩放）：

1. **中心圆直径固定**，任何亮度下都不缩放 —— 能随亮度动的只有外围放射线；
2. **整体放大**：满档墨迹 16 DIP（旧字形满档 12 DIP）；
3. 亮度变化时放射线**一边伸缩一边绕圆心旋转**，转速与亮度变化速度联动。

| 亮度 | 放射线端点（DIP） | 墨迹总径（px @200%） |
| --- | --- | --- |
| 0% | 4.5 | 21 |
| 50% | 5.9 | 26 |
| 100% | 7.25 | 32 |

- 中心圆恒为 **6 DIP**（12 px），五档实测直径不变；
- 放射线 8 根、每 45° 一根，长度在 4.5 → 7.25 DIP 间**线性**伸缩（一次函数，无分段）；
- 旋转角 = 360° × 进度，是进度的**纯函数**：角速度 = 360°×d进度/dt，
  亮度变化快就转得快、停稳即静止，不需要额外的减速定时器；
- 纯函数还保证两个宿主（WPF 窗口 / band 16 离屏位图）同一进度画出同一帧。

> 为什么不再复刻系统字形：8 根 45° 等距线 + 360° 扭转，静态任一档位都呈
> 旋转对称 —— 形态由亮度完全决定，干净、可测；运动和伸缩都发生在变化过程中。

真机验证（3200×2000 @200%，纯黑底逐档抓图 + 补间连拍）：
圆心直径五档恒定 13 px、放射线 10.2 → 15.5 px 线性、100% 墨迹 32×32 px、
补间每帧朝向 = 360°×进度（mod 45°）、停稳后三帧完全一致。

### 二、启动密码：软件的前门（与备份密码完全不是一回事）

设置页新增「启动密码保护」开关：

- **开启**：弹「设置启动密码」（新密码 + 确认），落库后生效；
- **关闭**：先验证当前密码，证明了才让关；
- **修改**：先验旧密码，再设新密码；
- 之后每次启动软件，先弹密码窗：**正确 → 进入主界面；错误/取消 → 直接退出**，
  连键盘钩子都不会装。

和备份密码的关系（用户点名强调"完全不是同一回事儿"）：

| | 启动密码 | 备份密码 |
| --- | --- | --- |
| 管什么 | 谁能打开这个软件 | 备份文件 + 本地数据加密 |
| 设在哪 | 设置页开关 | 同步与备份页 |
| 存哪 | 数据目录 `startup.json` | 设置里（随数据加密） |
| 忘了的后果 | 删 `startup.json` 即解除，其他设置不受影响 | 备份解不开 |

安全细节：

- 磁盘上只有 PBKDF2-HMAC-SHA256 派生值（600,000 次迭代，随机盐），**不存明文**；
- 密码文件独立于 settings.json —— 备份密码加密失败（只读保护）时门照样生效；
- 密码不进导出：明文导出会剔掉整组字段（跟着配置走会把用户锁在导入后的机器外）；
- 「重置全部设置」不动启动密码；自检/诊断模式（`--selftest`/`--render`/`--osd` 等）跳过密码门。

---

## v4.5.23 — 亮度横条：太阳图标换成系统原字形，整条按系统比例重新量了一遍

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**。

这一版只动了一件事：**亮度横条**（屏幕中下部、和音量条同款的那条）。
做法是把它和 Windows 11 自己那条放在同一块纯黑背景上逐像素对照，
一直量到"并排看不出来"为止。

### 一、图标：不再手绘，直接用系统的字形

旧版是自己拿 `Line` + `Ellipse` 画的"空心圆 + 八根短线"，形状永远差一口气。
Windows 11 画的就是 **Segoe Fluent Icons 的 E706「Brightness」**：

- 直接把 `E706` 用 `Segoe Fluent Icons` 画出来（没有该字体的老机器回退 `Segoe MDL2 Assets`）
- 手绘的线和圆全部删掉，卡片里只剩一个字形
- 字形颜色 = 文字色（夜间纯白、日间近黑），不透明、无光晕 —— 和系统一样单色

### 二、随亮度变化：大小线性缩放

系统在调亮度时太阳会跟着变大变小，实测（3200×2000 @200%）：

| 亮度 | 系统图标墨迹 | 本版 |
| --- | --- | --- |
| 0% | 18×17 px | 18×17 px |
| 5% | 18×17 px | 18×17 px |
| 50% | 21×20 px | 21×20 px |
| 100% | 24×24 px | 24×24 px |

实现是 `ScaleTransform` 绕图标中心 **0.70 → 1.00 线性**缩放，槽位尺寸不变，
所以图标永远居中、右边进度条起点也不会跟着抖。

> 上一版把字号取成 13 DIP（100% 时画出 26 px）、最小 0.75，
> 比系统大一圈；现在字号 12 DIP、最小 0.70，四个档位**逐像素重合**。

### 三、整条的比例和位置：又改了三处

换到笔记本（3200×2000 @200%）后重新量，之前的值有几处是"看起来差不多"：

| 项目 | 旧值 | 现在（= 系统实测） |
| --- | --- | --- |
| 卡片高度 | 48 DIP | **47 DIP**（亚像素边界 94.0 px） |
| 卡片下沿基准 | 任务栏上沿（`ABM_GETTASKBARPOS`） | **工作区**（rcWork）底边 −14 DIP |
| 卡片圆角 | 7.5 DIP | 7.5 DIP（拟合 R=15.10 px = 7.55） |
| 进度条起点 | 42.5 DIP | **42.0 DIP**（槽 12.25 + 16 + 13.75） |
| 数字列 / 右边距 | 27.5 / 12 | **27 / 13**（数字右缘落在 179.0） |
| 内容纵向 | 整体抬 0.5 DIP | **不抬**（图标/进度条中心就是卡片中心 23.5） |
| 数字纵向 | 居中 | **比中心低 0.5 DIP**（系统墨迹 19.0~29.0） |

"贴工作区不贴屏幕底"是这版最要紧的一条：把任务栏临时改成"常显"
（工作区底边 2000 → 1904），系统横条跟着上移 96 px —— 它贴的一直是工作区。
旧实现又拿 `ABM_GETTASKBARPOS` 往上抬了一次，于是整条比系统高一个横条高。
现在所有尺寸/位置/版式常量都集中在 `Core/Windows/OsdPlacement.cs` 一处，
用 DIP 定义、按目标显示器的缩放换算，换任何分辨率/缩放都按同一比例走。

### 四、数字用对了字体

系统的数字是 **Segoe UI Variable**，不是经典 Segoe UI。28 px 下两者的 "1"
advance 差 4 px（11 vs 15），"100" 整体宽 1 DIP。现在字体族写成
`Segoe UI Variable Display → Text → Segoe UI → Microsoft YaHei UI`，
"100" 的三段墨迹（158.5~162.5 / 164.5~171.0 / 172.0~178.5）与系统逐像素重合。

### 五、多架构 / 多系统构建线：32 位与 Windows 7

.csproj 改成 `<TargetFrameworks>net10.0-windows;net7.0-windows</TargetFrameworks>` 多目标，
同一份源码出四条线：

| 线 | 目标 | 形态 |
| --- | --- | --- |
| 主版本 | Win10 1809+ / Win11 x64 | 框架依赖单文件，2.9 MB |
| 32 位 | Win10 1809+ / Win11 x86 | 框架依赖单文件，2.9 MB |
| Win7 64 | Win7 SP1 x64 | .NET 7 自带运行时单文件，64 MB |
| Win7 32 | Win7 SP1 x86 | .NET 7 自带运行时单文件，59 MB |

（.NET 10 官方不支持 Win7，最后一个支持 Win7 SP1 的是 .NET 7；Win7 版把运行时
打进 exe，用户机器不用装任何东西，但系统必须 SP1。）

为让 net7 线编译通过而做的改动**全部是等价降级，不走条件编译、行为不分叉**：

- `ExpressionEvaluator.Parser` 的主构造函数（C# 12）改回传统字段 + 构造
- 两处集合表达式（C# 12）与一处 null 条件分配（C# 14）改回传统写法
- `JsonNode.DeepClone()` / `JsonNode.DeepEquals()`（.NET 8）→ 自建
  `Core/Sync/JsonNodeTool.cs`（序列化深拷贝 + 结构递归比较），两条线共用
- `new AesGcm(key, tagLen)`（.NET 8 构造）→ `new AesGcm(key.AsSpan())`
- `Microsoft.Win32.OpenFolderDialog`（.NET 8）→ WinForms `FolderBrowserDialog`
- System.Management：net10 用 10.0.13，net7 用 8.0.0
- 新增 `app-win7.manifest`：补 Win7 的 supportedOS GUID，去掉 Win10 才认的
  PerMonitorV2 / longPathAware（Win7 忽略它们，写了只会误导排查）

Win7 上的自动降级（无需改代码）：云母/圆角窗口调用失败被 try/catch 吞掉、
DPI 落到 system 模式（100% 缩放的 Win7 机器观感与主线一致）、
`GetDpiForMonitor` 不可用时亮度横条改走 `GetDpiForWindow`（原有回退路径）。

自检同步支持 32 位：「64 位进程」改为信息性断言，INPUT 结构体大小按位宽分支
（x64=40 / x86=28）。

### 六、把三个被 .gitignore 误伤的源码文件找回来了

清理缓存时 `icons/` 这条忽略规则把 `src/InputPlus/Core/Icons/`（IconCache.cs /
SvgBatch.cs / SvgRenderer.cs，共 1139 行）一起当成缓存删了。这三个文件**从没进过仓库**，
只能从 v4.5.23 的发布版反编译（ilspycmd）恢复：

- 代码逻辑与发布版一致（自检 2179 项逐条相同，0 失败）
- 反编译丢掉的注释没能找回，文件头已写明来源
- 补回了可空标注，恢复"0 警告 0 错误"的干净构建
- `.gitignore` 加了 `!src/InputPlus/Core/Icons/`，以后不会再被误删

### 验证

- 实测：卡片 384×94 px、圆角、水平居中、距工作区底 28.5 px、
  图标/进度条/数字的每个外框都与系统那条**逐像素相同**（0/5/50/100 四档）
- 自检：**2181 项通过、0 失败**（含 1366×768@100% ~ 3840×2160@200%、负坐标副屏的比例穷举）
- 四条构建线逐一实跑自检，**全部 0 失败**：
  Win10+ x64、Win10+ x86、Win7 x64（.NET 7 自包含）、Win7 x86（.NET 7 自包含）。
  其中 x86 线确认运行在 32 位进程（INPUT 结构体 28 字节，断言按位宽分支通过）；
  Win7 线在 .NET 7 运行时下全量功能逻辑正常（含加密备份、JSON 合并、表达式求值）。

---

## v4.5.22 — 备份文件也能导入、更新下载不再超时、太阳改成空心

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**（本程序不自带运行时，
> 没装的话双击不会有任何反应）。下载：<https://dotnet.microsoft.com/download/dotnet/10.0>
> → 选 **.NET Desktop Runtime 10.0.x → Windows · x64**。

### 一、"另一台电脑导入不了"——其实是拿错了文件

我把整条链路写成自检跑了一遍（加密导出 → 新机器没有备份密码 → 要求输密码 →
输对 → 应用），**数据本身完全正常**：令牌、10 个层、触发键全都过去了。

真正的原因是用户很可能选的是**备份文件**：`.keyboardenhance`（备份）和 `.clpconf`（导出）
都像"配置"，而导入对话框只列 `.clpconf`，选备份就报"这不是导出文件"。

- **备份文件现在可以直接导入**：解密后没有 `kind/items` 包装，但有 `Layers`/`Keys`/`Sync`
  任一顶层字段，就按"整份配置"导入；确认框会明确说"这是一份备份文件"
- 文件对话框**同时列出两种扩展名**（另加"导出的配置""备份文件""所有文件"三个过滤）
- 密码框点取消不再静默返回（以前什么都不显示，看着像"点了没反应"），
  现在写明"已取消导入：没有输入这份文件当时的密码"
- 失败时除页面内提示，还会**弹一次错误框**并给出原文

### 二、更新下载：慢网下必挂的 20 秒超时

自查了一下下载链路，实测正常：API 查询 0.41s、下载 3 MB 用 2.69s、大小与 sha256 全对。

但发现一个隐患：`DownloadAsync` 复用的是查询接口那个 **20 秒超时**的 HTTP 客户端。
3 MB 安装包在 1 Mbps 的网下要 24 秒 —— 正好超时，现象就是"点下载、转几秒、报下载失败"
（20 秒超时实际要求 ≥149 KB/s，弱网/代理根本达不到）。

- 下载改用**独立客户端，超时 5 分钟**
- 加了**最多 3 次重试**（间隔 1.5s / 3s，重试前删掉半截文件避免追加写）
- 替换与重启链路核对过：先拷到 `.new` → 删「来自互联网」标记 → 改名换岗；
  新进程启动时会等旧实例最多 6 秒，不会出现"两个都没了"

### 三、太阳图标改成空心描边

跟 Windows 11 自带亮度横条一致：中间由实心圆改为**空心描边**。

- `5.2 DIP 圆 + 1.2 DIP 描边` = **外径仍是 6.4**（描边骑在路径上，内外各占一半），
  与光芒内端的 1.5 DIP 缝隙不变；布局、尺寸、交互一律没动
- 踩到的坑：只改 XAML 没用 —— `ApplyIconBrush()` 里 `Core.Fill = brush` 会在运行时
  又把它填实。必须同时改成 `Core.Stroke = brush`
- 新增两条自检：外径仍是 6.4、中间必须是空的

**验证**

- 自检 **2188 项 / 0 失败**（新增 15 项：导出导入往返、备份文件导入、掩码、
  下载重试、太阳外径与空心）
- 编译 0 警告；离屏渲染 36 张
- 实测下载：API 0.41s、3 MB / 2.69s / 1113 KB/s、sha256 校验通过

---

## v4.5.21 — 备份与导出修好、维护工具、令牌不再回显

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**（本程序不自带运行时，
> 没装的话双击不会有任何反应）。下载：<https://dotnet.microsoft.com/download/dotnet/10.0>
> → 选 **.NET Desktop Runtime 10.0.x → Windows · x64**。

### 一、导出"勾了却没有"——真凶是组的键漏了一个

「按键映射触发键与层」这一组的 `Keys` 只写了 `Triggers`，**漏了 `Layers`**：
组名承诺了"与层"，文件里却没有层。补上即可（「按键映射」组一直是完整的）。

「同步与备份设置」后端一直是对的（实测 Triggers / Layers / Sync / 服务器地址 /
用户名 / 开关 / 密码字段都在文件里），用户看到"没有"，是因为**明文导出把两个密码摘掉了**，
整块 Sync 看着像空壳 —— 见第二节。

新增自检 `TestExportGroups`，把"组名承诺的内容"和"实际写进文件的键"钉在一起：
以后谁再加组，漏写 Keys 会当场失败。

### 二、令牌与加密：备份和导出都带令牌，隐私内容强制加密

- **备份、加密导出、明文导出都会带上 GitHub 令牌** —— 换台机器导入后不用重填。
- **勾了隐私内容（「同步与备份设置」）就必须加密**：加密开关会被锁死并自动掰回加密，
  鼠标悬停写明原因；后端 `WritePlain` 也会直接拒绝，防止别的路径绕过。
  隐私组里有网盘密码、备份密码，明文文件被转发一次就等于把凭据送出去。
- 网盘密码与备份密码**在明文导出里仍然剔除** —— 它们泄露能解开你所有云备份，
  后果比令牌重得多。
- 导出区新增**加密状态徽标**：绿色「已加密」/ 橙色「明文」，切换开关时文案同步变成
  "这份是明文文件，里面的 GitHub 令牌也能被读到，别公开分享"。

### 三、「从云端恢复」有了显式入口

「同步与备份」页新增「备份维护」卡片，第一个按钮就是 `从云端恢复…`：

- 列出云端所有备份，每行带 **时间 / 文件名 / 大小**，够认出是哪一份
- 选中后可选「合并」或「覆盖」；覆盖前会提示，并自动把当前配置另存一份
- 旧密码加密的备份会让你补输**当时用的密码**，不会因为改过密码就打不开
- 恢复过程有进度提示，结束有结果弹窗

### 四、三个维护按钮：清理 7 天前 / 只留 10 份 / 清除冗余

都在「备份维护」卡片里，删除前二次确认，完成后弹结果并留在页面上。

- **清理 7 天前**：本地 + 云端一起按时间清
- **仅保留最近 10 份**：本地 + 云端一起按份数清
- 两者都守 **"最新一份始终保留"** —— 半个月没备份时，按天数会把唯一那份也删光，
  那就成了"备份功能帮我清空了备份"
- **清除冗余数据**（只清云端，本地目录不动）：
  - 上传中断残留：`.tmp` / `.part` / `.crdownload` / `~$` 开头 / `.bak`
  - 0 字节或小于 64 字节的文件
  - 内容完全重复的备份（SHA-256 比对，只留最新那份）
  - 打不开的：既不是加密备份，也不是明文导出
  - 结果会说明"清掉几个 / 释放多少 KB / 比对了多少份"

### 五、令牌不再回显，并且显示用了多少次

- 以前「已保存」后面跟着 `ghp_ab…wxyz` —— 头尾几位同样算泄露（截图、录屏、
  远程协助都会带走）。现在只写 **「已保存（令牌不回显）」**，一个字符都不露，
  **连长度都不透露**（20 位是老式 PAT、93 位是 fine-grained）。
- 令牌输入框下面新增一行实时配额：**「本小时已用 13 次 / 共 5000 次（按你的账号 · 还剩 4987）」**。
  没填令牌时显示 60 次/小时（匿名），一眼看出填与不填的差别。
  查询走 `/rate_limit`，这个端点**不消耗配额**。

**验证**

- 自检 **2172 项 / 0 失败**（新增 31 项：导出组完整性、隐私强制加密、
  清理规则"至少留一份"、掩码不含任何令牌字符、令牌进出备份的四种路径）
- 编译 0 警告；离屏渲染 36 张（备份页左右两列内容占比 94.6% / 94.2%）

---

## v4.5.20 — 令牌框显示掩码、关于页全屏两列、编辑区按钮不再被拉长

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**（本程序不自带运行时，
> 没装的话双击不会有任何反应）。下载：<https://dotnet.microsoft.com/download/dotnet/10.0>
> → 选 **.NET Desktop Runtime 10.0.x → Windows · x64**。

### 一、令牌保存后输入框显示掩码

以前保存完令牌，输入框会变回空白 —— 看着像"没存上"，于是又去粘一遍，
或者以为自己白填了。现在保存后输入框里是 `••••••••`：

- 固定 8 个圆点，**不反映真实长度**（长度本身也是信息，没必要漏）
- **直接输入或粘贴**会自动清掉圆点、换成新令牌 —— 不会出现
  `••••••••ghp_new` 这种"看着像填了、其实是坏的"结果
- 键盘 Tab 进来会全选圆点，按一次退格就清空
- 输入框还是圆点时点「保存」：当作"没改动"，只回一句"令牌没有改动，
  仍是已保存的那个（ghp_ab…wxyz）"，不写盘、不报错
- 点「验证」时如果还是圆点，验证的是已保存的那个（不会拿圆点去请求 GitHub）
- 「清除」照旧可用，清完输入框回到空白

### 二、关于页全屏时按"左操作 / 右信息"分两列

以前整页是 `MaxWidth=880` + 左对齐 —— 1600 宽的窗口右边会空出 700 多 DIP。
现在：

- 品牌卡通栏
- **左列**：更新卡（自动更新、令牌、当前版本、检查更新）
- **右列**：信息卡（版本 / 主页 / 上游 / 协议 / 设置文件）+ 致谢卡
- 列宽 **3:2** 而不是等分 —— 令牌那一行（标签 + 输入框 + 验证/保存/清除/去创建）
  在 540 宽里会把输入框压到只剩 80 多，3:2 时还有 300 出头
- 窗口窄于 **1080** 时自动退回单列（更新在上、信息在下），和以前一样
- 最大宽度从 880 放到 1320，全屏时不会无限拉伸

### 三、编辑区按钮不再被撑满容器

WPF 的 Button 默认 `HorizontalAlignment=Stretch`，一旦落进 Grid 的 `*` 列
就会横向铺满，看着像一根横条。编辑区里 11 个按钮现在全部显式左对齐，
宽度只跟自己的文案走，多出来的空间留给输入框。

新增自检：把编辑区四个面板全部显示出来，逐个量按钮宽度，
超过 200 DIP 就失败（最长文案「按下要发送的键…」实测约 130）。

**验证**

- 自检 **2141 项 / 0 失败**（新增 9 项：按钮宽度逐个检查）
- 编译 0 警告；离屏渲染 36 张（关于页左右两半内容占比 57.6% / 72.8%，
  确认右侧不再是空白）
- `e2e_smoke` 通过

---

## v4.5.19 — 直达链接自动识别、GitHub 令牌解限流、编辑区压缩成多列

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**（本程序不自带运行时，
> 没装的话双击不会有任何反应）。下载：<https://dotnet.microsoft.com/download/dotnet/10.0>
> → 选 **.NET Desktop Runtime 10.0.x → Windows → x64**。

### 一、「直达链接」不用再自己选类型

以前填一个链接要先在三类里点一个（直达网址 / 直达文件夹 / 直达文件），
点错了就按错的方式打开 —— `D:\Work` 被当网址会拼成 `http://d:\Work`。

现在只有一个输入框：**边填边识别**，结果用徽标显示在框下面

- **网址**（蓝）、**文件夹**（绿）、**文件**（橙），认不出是灰的
- 徽标右边一句话说清按下去会发生什么：
  「识别为文件夹，路径存在 —— 按这个键在资源管理器里打开它」
  「识别为文件，但文件现在不存在 —— 按下去会提示「文件不存在」」
- 底层自动切到对应动作，用户不需要知道"类型"这回事
- 识别不出来（一句普通的话、写了一半的路径）时**不动原来的动作**，
  并提示"网址可以直接粘（github.com 也行）；本地路径用 `D:\` 开头，或点浏览…挑一个"
- 「浏览…」按钮跟着识别结果出现：认成文件夹只给"挑文件夹"，认成文件只给"挑文件"

复用的是「智能直达」那套识别器（`SmartTargetDetector`），所以两个功能的判断标准一致。
一条硬约束：**识别过程不改写输入框里的文字** —— 每敲一个字符都走识别，
一自动补 `https://` 光标就跳到末尾、退格键也会失灵。

### 二、GitHub 个人访问令牌：把 60 次/小时变成 5000 次/小时

匿名请求 GitHub 接口是按 **IP** 限流的：每小时 60 次。公司/校园网、家里几台机器、
开着代理，都很容易在一天里用光，于是"检查更新"永远报"访问频率已达上限"。

「关于 → 更新」新增一行 **GitHub 个人访问令牌**：

- **验证**：用这个令牌真请求一次 GitHub。通过就显示「✓ 令牌有效：@你的账号 ·
  配额 5000/小时，当前剩余 4987」；401 说"无效或已被撤销"；403 说
  "fine-grained 令牌需要至少 Public repositories 的读权限"。
  *不用 `/rate_limit` 验证 —— 那个端点匿名也能调，乱码也返回 200 和一份配额，
  用它"验"等于什么都没验。*
- **保存**：存进本机设置。之后所有更新检查都带 `Authorization: Bearer`。
- **清除**：需要二次确认（会退回匿名 60 次/小时）。
- **去创建**：打开 GitHub 令牌管理页；旁边的 **?** 打开官方中文文档
  （「什么是个人访问令牌」），可 Tab 聚焦、有读屏名字。
- 输入框空着点验证时，验证的是**已保存的那个**（"我存的那个还有效吗"）。
- 令牌粘进来时带 `Bearer `、`token `、`Authorization:` 前缀或换行都能自动洗掉。
- 只存本机；**明文导出会把它剥掉**（和 WebDAV 密码同待遇），加密备份才带上。

### 三、没填令牌：只提示，不在程序里下载

这是刻意的分工 —— 检测更新仍然只有两种：启动时自动查一次、手动点「检查更新」。

- **填了令牌**：发现新版本 → 「下载并安装」→ 下载、校验 SHA-256、替换、重启。
- **没填令牌**：只提示"发现新版本 x.x.x"，**「下载并安装」整个隐藏**，
  下面给一个可点击的 GitHub 下载地址，点了在浏览器里打开。
  程序内不提供下载入口，用户能看清下载地址再决定。

### 四、编辑绑定面板：一行装更多，不再一个字段占一行

以前每个字段都独占一行、还各顶一个标签，一条绑定铺满半屏还留一堆空白。

- **普通分类**：搜索 240 ｜ 分类 150 ｜ 功能（吃满剩余）**同一行**（原来是两行）
- **直达链接**：分类 ｜ 备注 ｜ 目标 ｜ 浏览… 一行；识别徽标 + 说明 + 重新取标题一行
- **输入文本**：分类 ｜ 备注 ｜ 说明一行，多行文本框的标签左置不再单独占行
- **自定义按键**：三行装完原来六行 —— 分类 ｜ 要发送的键 ｜ 备注；
  绑定应用 ｜ 浏览；三个开关并排（每个只留一句短说明，完整解释进 ToolTip）
- **说明 + 参数并排**：功能说明吃满左侧，参数输入框固定 340 靠右 ——
  以前一条说明、一根参数横条各占一行，右边全是空的
- **「测试一下 / 清除绑定」**从底部（还带一条分隔线）提到标题行右侧
- **「已绑定」这类提示**不再拉满整行，多长就多长
- **窗口变窄会自动降级**：可视宽度 < 880 时，搜索和备注下沉到第二行、
  参数换行铺满，主字段拿回被占的宽度。只改 Grid 行列，输入内容和焦点都不动。

### 五、令牌纳入备份与同步（含冲突与安全边界）

**机制**：本地备份、WebDAV 同步、导出走的都是同一份 `AppSettings` 序列化，
令牌本来就在里面 —— 这一版把它从"顺带带着"变成"明确承诺 + 有测试守着"。

**存储与加密**

| 通道 | 带不带令牌 | 怎么存 |
| --- | --- | --- |
| 本地备份文件（`.keyboardenhance`） | 带 | AES-256-GCM（备份密码派生），**密文里搜不到令牌明文** |
| WebDAV 同步 / 云端快照 | 带 | 同上，上传前就加密；没设备份密码直接拒绝备份 |
| 加密导出 | 带 | 同上 |
| 明文导出 | **不带** | 导出时从 JSON 里摘掉（和网盘密码同等待遇） |
| 设置文件本身 | 带 | 本机 `settings.json`；启用加密存储时整份是密文 |

**跨设备恢复**：新机器装好 → 设置备份密码（必须和原来一致）→
「同步与备份」里恢复一份（或从网盘拉）→ 令牌一起回来，打开「关于」能看到
`ghp_ab…wxyz` 的掩码状态，直接就能检查更新，不用重新贴。

**冲突处理**（这是这次特意分开的两套规则）

- **合并恢复**（保留本地独有内容）：本机没有令牌才采用备份的；本机有值就保留本机的。
  多台机器各存各的令牌时不会互相覆盖 —— 覆盖了只会让其中一台莫名 401。
- **整份覆盖恢复**：备份里有令牌就用备份的（"恢复"该是这个语义，换机场景靠它）；
  备份里没有（老版本备份、明文导出再导入）就**保留本机原有的**，
  不会把能用的令牌清空、让更新检查当场退回 60 次/小时。
- 两种恢复都会在结果里写明令牌去向：「GitHub 令牌已换成备份里的」/
  「GitHub 令牌保留本机的」/「已带上备份里的 GitHub 令牌」，用户不用猜。

**安全边界**

- 备份**一律加密**，没有"明文备份"这个选项；没设备份密码就拒绝备份。
- 明文导出永远不带令牌 —— 那种文件的定位是"可以直接发给别人"。
- 日志不打印令牌，界面上只出现掩码（头 6 尾 4）。
- **别人的备份会带别人的令牌**：覆盖恢复会采用它（这是"整份恢复"的必然结果），
  所以恢复结果里会明说。恢复前软件会自动先写一份本机备份，恢复错了能退回去。
- 令牌只读公开仓库的更新信息，被替换的最坏后果是"用别人的配额"，不是账号被接管；
  真正要防的是备份文件本身泄露，而它始终是密文。

**验证**

- 自检 **2133 项 / 0 失败**（新增 90 项：识别→动作对照、提示文案、
  令牌洗涤/掩码/明文导出排除、**令牌的备份/合并/覆盖边界**、
  编辑区行高与宽窄两种形态、令牌按钮可达性）
- 编译 0 警告；离屏渲染 36 张
- `e2e_smoke` 通过（顺带修了脚本对 Win11 商店版记事本的识别 ——
  `FindWindowW("Notepad")` 找不到它，会让整条冒烟被静默跳过）

---

## v4.5.18 — 按键映射页重排：键盘大小四档可选，编辑区搬到键盘下方

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**（本程序不自带运行时，
> 没装的话双击不会有任何反应）。下载：<https://dotnet.microsoft.com/download/dotnet/10.0>
> → 选 **.NET Desktop Runtime 10.0.x → Windows → x64**。

### 一、键盘大小改成四档，选一次就是默认

以前键盘跟着窗口等比缩放，窄屏上会被压到 0.55 倍 —— 键帽上的功能名
只剩 4.7 DIP，中文笔画直接粘成一团。上一版加了硬下限和滚动条，但那是
**替用户决定**字号，还是不对。

现在改成明着选：信息条右侧一个「键盘大小」下拉，四档
**小 0.75 / 中 0.85 / 大 1.00（默认）/ 特大 1.15**，画出来的键帽宽度分别是
793 / 899 / 1058 / 1217 DIP（键盘本身是 1058×330 的自然尺寸）。

- 选完立即落盘，下次打开这个页面自动就是这一档，不用每次重选。
- **这一档同时是这个页面的最小尺寸**：窗口缩不到装不下的地步，也不会因为
  窗口变大就把键帽放大（那会让你下次找不到上次看到的那个大小）。
  窗口太矮时整页纵向滚动，而不是把键盘压扁。
- 换大档时窗口装不下会自动往右下长一点，不会把内容顶出屏幕外。
- 档位之间的比例是照**功能名字号**定的：8.5 DIP × 比例 = 6.4 / 7.2 / 8.5 / 9.8。
  0.75 是下限（再小就 6 DIP 以内了，不如不做），1.15 给 2K 屏远看用。

### 二、编辑绑定搬到键盘下方，108 键键盘吃满整幅宽度

原来右边固定一栏 330 DIP 的「本层已绑定」清单，等于从键盘嘴里抢走 344 DIP
（栏宽 + 间距）。108 键键盘「大」档要 1058 宽，分栏时窗口得 1716 才装得下。

- 右侧那栏整个撤掉，编辑卡片挪到键盘正下方，整页自上而下一列。
- 同一块屏幕现在 **1393 宽**就够（特大档 1552），能选到更大的档位。
- 「本层已绑定」清单不是删功能，是删重复：键帽本身就是最直接的状态显示
  （已绑定深蓝实底、未绑定浅底），再列一遍只是把键盘挤小。
  点键帽 → 下方卡片直接编辑，路径反而更短。
- 编辑卡片的标题上直接印着当前键名（如 `F5`；带子层/修饰键时写作
  `LAlt ↑`），挪到下方后也不会看错在改哪个键。

### 三、「恢复默认」加二次确认

原来点一下就覆盖整个第 1 层，误触的代价是全部自定义绑定没了。现在先弹
一个危险确认框（红色主按钮、默认焦点在「取消」、Esc 取消），确认后才动。

顺带修好了一个**点了没反应**的老问题：旧代码把 `Settings.Keys` 换成一份新列表，
而引擎和界面读的是 `Layers[0].Keys` —— 换了引用，两边看的就不是同一份数据，
落盘重读还会被归一化逻辑反向覆盖回旧的。现在改成**就地清空再填充**同一个
列表实例，并保证 `Settings.Keys` 与 `Layers[0].Keys` 永远同源。
组合键（触发键、切换层）不受影响，只重置第 1 层的按键绑定。

### 四、截图工具不再弹窗

离屏渲染这一版彻底清干净了：`WindowStartupLocation="CenterScreen"` 会盖过
手动设的坐标、Qbar 内部还会重算落点、窗口选择器在构造里就定位 —— 三处分别
改成显式坐标、`SetWindowPos` 挪到屏幕外、构造参数在 `InitializeComponent`
之前生效。现在跑 `--render` 不会有任何窗口闪到屏幕上。

**验证**

- 自检 **2041 项 / 0 失败**（新增用例覆盖：四档的键盘尺寸、档位就是最小窗口尺寸、
  窗口等于最小尺寸时键盘完整可见、重置后 `Settings.Keys` 与层内列表仍是同一引用、
  非法/缺失的档位字符串能安全回落）
- 离屏渲染 34 张图逐张目视确认（整页 / 编辑区 / 四档对比 / 恢复默认确认框）
- `tools/watch_windows.py` 轮询确认渲染期间键盘增强的窗口坐标全为负（没上屏）
- `e2e_smoke` / `e2e_qbar_dismiss` / `e2e_ime_typing` / `e2e_long_text_paste` /
  `test_osd_start_menu` 全部通过

---

## v4.5.17 — 长文本改走剪贴板粘贴，不再丢字

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**（本程序不自带运行时，
> 没装的话双击不会有任何反应）。下载：<https://dotnet.microsoft.com/download/dotnet/10.0>
> → 选 **.NET Desktop Runtime 10.0.x → Windows → x64**。

**问题**：一次输入 40 字以上的文本时，目标程序会零星丢字或错字符
（`@` 变 `2`、`A` 变 `a`、长段落末尾整段消失）。上一版已经查明这跟输入法
无关 —— 同一段文字在英文布局下照样丢，是**逐字注入被目标程序的输入吞吐卡住**。
量化见 `tools/probe_batch_typing.py`。

**改法**：默认「自动」方式下，40 字以上改走**剪贴板粘贴**
（写剪贴板 → Ctrl+V → 还原剪贴板）。剪贴板粘贴是一次原子操作，长度再长也不丢字。

三条"别帮倒忙"的约束，每一条都是为了不出新问题：

- **不破坏用户剪贴板**：写之前把整个剪贴板（所有格式）快照下来，粘完原样
  还回去。图片/文件这类用户数据快照不到就干脆不做 —— 宁可逐字注入慢一点，
  也不能把用户刚复制的图弄丢。
- **不覆盖用户后来复制的东西**：还原前比对剪贴板序号，粘贴期间用户自己按了
  Ctrl+C（或别的程序写了剪贴板）就直接放手，不抢用户的新内容。
- **不污染剪贴板历史**：程序为了粘贴临时写进去的那两下，不会被记进历史。

**短文本一个字都没改**：仍然走真实按键（密码框认这个）/ Unicode 注入，
完全不碰剪贴板。显式选了「真实按键」「Unicode 注入」的用户也不受影响 ——
长文本仍按他们选的方式走（设置页文案已写明这一点）。

**验证**

- 自检 **2000 项 / 0 失败**（新增 12 项：长短分界两侧、干跑不许动剪贴板、
  非 STA 线程必须拒绝）
- 新增 `tools/e2e_long_text_paste.py` 真机 **14/14**：短文本不碰剪贴板 /
  220 字一字不差 / 剪贴板原样还原 / 中文输入法下同样正确 /
  剪贴板里是图片时图片不丢 / 多行换行正确 / 空剪贴板粘完还是空的 /
  富文本（HTML Format）格式和内容都不丢
- `tools/probe_batch_typing.py` 增加**长度梯度**一节，阈值有据可依
- `e2e_smoke` / `e2e_qbar_dismiss` / `e2e_ime_typing` 全部通过

**副作用**（都是预期内的）：长文本输入会多花约 0.3–0.6 秒（等目标程序把剪贴板
读走再还原）。剪贴板里放的是非文本内容时，长文本仍可能退回逐字注入。

---

## v4.5.16 — 「输入文本」不再被中文输入法截走

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**（本程序不自带运行时，
> 没装的话双击不会有任何反应）。下载：<https://dotnet.microsoft.com/download/dotnet/10.0>
> → 选 **.NET Desktop Runtime 10.0.x → Windows → x64**。

### 用户报的问题

「在输入文本里设置了英文，电脑输入法默认是中文。按一下相应的按键，
弹出来的是英文的输入法框，而不是直接在文本框里输入英文。」

### 根因

纯 ASCII 文本走的是"真实按键"通道（加密后在密码框里也能打进去，
`KEYEVENTF_UNICODE` 那种没有扫描码的合成输入会被密码框过滤掉）。
而中文输入语言下，这些字母键会被输入法截去拼拼音 —— 屏幕上弹出候选框，
文本框里一个字都没有。

原本靠 `ImmAssociateContext(hwnd, NULL)` 把输入法上下文摘掉。**这只对
老式 IMM32 程序有效**：Win11 记事本、Edge、VS Code、Word 都是 TSF 架构，
摘掉 IMM32 上下文它们根本不理会。顺带发现 `ImmIsIME` 也指望不上 ——
实测它对**所有**已加载布局都返回 TRUE（连德语、法语布局都算输入法）。

### 改法

输入语言是中文/日文/韩文/越南文时，**临时把目标窗口的输入语言切到
英文（美国）布局**，打完再切回用户原来的：
`PostMessage(WM_INPUTLANGCHANGEREQUEST)` + 轮询 `GetKeyboardLayout` 确认生效。

两个关键细节（都踩过）：

- **切换是异步的**，post 完立刻发按键会被旧布局吃掉，必须轮询到真正生效；
- **还原前要等**：注入的按键进输入队列，而投递消息的优先级**高于**输入消息，
  post 完就还原会把还没消化的字母挤回中文布局重新翻译 ——
  现象是"只有第一个字母落了字，后面全被拼成拼音"。

切不动（程序不认这条消息）或加载不到英文布局时，直接放弃这条路，
调用方退回 Unicode 注入 —— 那条路不经过布局，一样能落字。**不会出现
"按了没反应"**。干跑（自检 / 离屏渲染）下不切布局，免得测试改了用户桌面。

### 验证

- 自检 **1988 项 / 0 失败**（新增 17 项：语言判定、英文布局可用性、失败路径）；
- 新增 `tools/e2e_ime_typing.py` 真机端到端 **3/3**：
  中文输入法下打英文 → 直接落字且**输入语言已还原**；英文布局下照旧；
  中文内容照旧走 Unicode 通道；
- 新增 `tools/repro_ime_typing.py`：四种注入策略的 A/B，
  用来钉住"`ImmAssociateContext` + 真实按键 = 被输入法吃掉"这个结论。

### 已知问题（既有，非本次引入）

一次输入 80+ 字的长文本时，Win11 记事本会零星丢字或错字符
（`@`→`2`、`A`→`a` 这种修饰键错位）。**英文布局下同样复现**，
与输入法无关，是注入通道本身的吞吐限制。量化工具：`tools/probe_batch_typing.py`
（逐字 10ms 也只有 2/3 可靠）。下一步若要做，方向是长文本改走剪贴板粘贴。

### 其他

- Qbar 每次执行结果会写一行日志 `[Qbar] 执行结果：<标题>`。
  e2e 原本靠"新起几个记事本进程"判断双击是否只执行一次，
  但 Win11 记事本是标签页复用的 —— 执行两次也只多一个标签、不多进程，
  测试会把"执行了"误判成"没执行"。日志不受系统行为影响。

---

## v4.5.15 — Qbar 点外面就关 + 全局审计修复

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**（本程序不自带运行时，
> 没装的话双击不会有任何反应）。下载：<https://dotnet.microsoft.com/download/dotnet/10.0>
> → 选 **.NET Desktop Runtime 10.0.x → Windows → x64**。

### Qbar：点任何不是面板的地方都会收起

用户原话："qbar 弹窗出来之后，我点击非弹窗之外的任何地方，弹窗会消失"。

原来只有一条路：`Deactivated`（窗口失去前台）。**任务栏是个漏勺** ——
点它不换前台，`Deactivated` 根本不触发，面板会一直挂在屏幕上。

现在面板打开期间挂一个全局鼠标监听：按键落在面板窗口外面就收起。
复用的是程序**本来就装着**的 `WH_MOUSE_LL` 钩子线程（之前只处理滚轮），
没有新开线程、没有新装钩子。边界：

- 窗口**内部**（投影、透明边距）不归钩子管 —— 那些点击本来就穿透到
  下层窗口、由 `Deactivated` 收走，行为与加钩子之前完全一致；
- 本进程自己弹出的东西（输入框的右键菜单）不算"外面"；
- 与 `Deactivated` 共用 320ms 打开宽限期，抢前台阶段不会被误关；
- 钩子没装上就静默退化成原来的行为，不会更糟。

### 顺手修掉的三个 Qbar 缺陷

1. **淡出途中再次打开，面板会被旧动画收掉**。点外面 → 90ms 淡出 →
   这期间再按热键，旧动画跑完时的 `Completed` 会把**刚打开**的面板
   `Hide` 掉，现象是"点了外面紧接着按热键，面板不出来"。
   现在打开时当场作废还没跑完的收起。
2. **双击结果行 = 执行两遍**。单击（`PreviewMouseLeftButtonUp`）已经会
   执行并收起面板，双击的第二击落在还没淡出完的面板上，同一个结果
   再执行一遍 —— 启动程序开两个窗口、打开网址开两个标签页；
   而且旧的 `MouseDoubleClick` 处理器不像单击那样判断点没点中条目，
   双击列表空白处也会执行当前选中项。删除该处理器，执行入口加
   "淡出中不再执行"的闸门。
3. `CompleteSelected` 两个分支完全相同，合并。

### 全局审计（ponytail）其余修复

- **程序内更新去掉"来自互联网"标记**：下载的 exe 带着 `Zone.Identifier`
  流，`File.Copy` 会把它带到新位置，第一次程序内更新会被 SmartScreen
  拦一道（"Windows 保护了你的电脑"），用户手一滑点"不运行"，
  这台机器上就再也没有 InputPlus 了。换岗顺序也改成
  **先落到最终位置旁边 → 再改名替换** —— 复制是整个流程里最容易失败的
  一步（磁盘满、杀毒锁文件），直接往 `current` 上复制，一旦失败，
  程序名已经被改掉，用户手上什么都没有。残留的 `.new` 下次启动清理。
- **`INPUTPLUS_DATA` 传相对路径时规范化成绝对路径**：否则数据目录、
  备份路径甚至 `Process.Start` 的目标全都随进程当前目录漂移
  （托盘程序的 CWD 常常是 System32）。

### 验证

- 自检 **1972 项 0 失败**（新增 10 项：矩形判定 9 + 双击回归 1）
- `tools/e2e_qbar_dismiss.py` 六场景全过：透明边距 / 别的窗口 /
  面板自己不关 / **任务栏** / 投影区 / 双击只执行一次
- `tools/e2e_smoke.py` 全过（Caps+Q 开面板、Esc 关闭、层内按键生效）

---

## v4.5.14 — 继续拆大文件 + 真机全链路验证

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**（本程序不自带运行时，
> 没装的话双击不会有任何反应）。下载：<https://dotnet.microsoft.com/download/dotnet/10.0>
> → 选 **.NET Desktop Runtime 10.0.x → Windows → x64**。

v4.5.13 把测试文件拆开了，这一版拆剩下的两个千行文件，并在真机上做了一轮
端到端验证（不是只跑自检）。

### 结构调整

| 原来 | 现在 |
| --- | --- |
| `OsdWindow.xaml.cs` 1072 行 | 主 325 + `.Band` 163 + `.Presentation` 288 + `.Render` 216 + `.SelfTest` 148 |
| `ActionContext.cs` 951 行 | 主 65 + `.Audio` 264 + `.Open` 236 + `.Selection` 328 |
| 同文件里挤着的 3 个类 | `WindowActions.cs` / `MouseService.cs` / `BrightnessAccel.cs` 各自独立 |

按**职责边界**拆，不是按行数切：`Band` 只管 band 16 宿主，`Presentation` 只管
显示流程与动画，`Render` 只管离屏渲染与配色，`SelfTest` 只放测试钩子。
`ActionContext` 按"音频/打开外部目标/选区与打字"三块业务分。

### 修掉三处边界问题

1. **`ChangeVolume(0)` 会凭空调一格音量**。`PlanVolumeTaps` 里有
   `Math.Max(1, …)`（保证一次点击至少走一格，这是刻意的），所以 delta=0
   也会发出一次音量键。现在入口直接返回。
2. **淡出时图标补间还在跑**。band 路径下补间每帧都要重渲染 + 贴同一块 DIB，
   会和最后 120ms 的淡出抢资源。`StartFadeOut` 里先停掉补间。
3. **`INPUTPLUS_OSD_BAND` 只认小写**。设 `OFF` / `False` 不生效 ——
   环境变量统一 `Trim().ToLowerInvariant()` 再比较。

### 真机验证（`tools/e2e_smoke.py`，新增）

起一个隔离实例，把记事本激活到前台，注入**真实按键**走一遍：

```
✔ Qbar 面板已出现（层内按 Q 生效 → 触发键、层、绑定三件事都对）
✔ 按 Esc 前的前台窗口是 'Qbar'（抢焦点成功）
✔ Esc 已关闭面板
✔ 实例仍在运行
✔ 日志无 ERROR / Exception
```

脚本特意把"进层"的证据落在**面板真的弹出来**上，而不是日志字符串 ——
`立即进入第 N 层` 只在那条"按住途中按别的键"的快路径打，
等满长按阈值再进层是正常路径，不会打这句（第一版脚本就是这么误判的）。

### 全套回归（全部针对**刚构建的 dist 产物**）

| 项目 | 结果 |
| --- | --- |
| 自检 | 1962 项全绿 |
| 编译警告 | 0（`-t:Rebuild`） |
| 整机冒烟（真按键 + Qbar + Esc） | 通过 |
| 开始菜单遮挡（band 16） | 横条仍在最上层 |
| 亮度按键（DDC 硬件读数） | 链路通，测完已还原屏幕亮度 |
| 层空闲自愈（停顿后层仍有效） | 通过 |
| 离屏渲染 27 张 | 全部有内容，无空白页 |

> ⚠️ 一个教训记在这里：第一轮端到端跑的是**上一次发布留下的 dist**，
> 源码改了但没重新 publish —— 那种"验证"其实什么都没验到。
> 现在流程固定为「改完 → publish → 再跑 e2e」。

---

## v4.5.13 — 全项目代码质量整治（无新功能）

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**（本程序不自带运行时，
> 没装的话双击不会有任何反应）。下载：<https://dotnet.microsoft.com/download/dotnet/10.0>
> → 选 **.NET Desktop Runtime 10.0.x → Windows → x64**。

这一版不加功能，只做"逐行过一遍"的整治：修掉真 bug、删掉死代码、
把七千行的测试文件按业务域拆开、把编译警告清到 0。

### 一、真实缺陷（会出问题的那种）

**1. 窗口绑定等待循环里的空引用**（`WindowBindingService`，两处）

```csharp
var hit = WindowService.EnumerateTopLevel().FirstOrDefault(...);
if (hit.Handle != IntPtr.Zero) { ... }     // ← hit 可能是 null
```

`FirstOrDefault` 在"目标窗口还没出现"时返回 `null`，而这正是等待循环的**常态**。
一旦程序启动慢、路径写错或用户中途关闭，这里就在后台线程上抛
`NullReferenceException` —— 后台线程没人 catch，整个进程会挂掉。
改成 `if (hit is { } w && w.Handle != IntPtr.Zero)`。

**影响**：绑定一个"启动较慢/已被卸载"的程序时，不再会让整个Input Plus退出。

**2. 自检里的同类空引用**（`SelfTest`，两处）

取一个"任意非本程序窗口"做点选测试，桌面没有可枚举窗口时同样会 NRE ——
而自检的约定是"依赖桌面的断言在拿不到时**跳过**"，不该崩。
一并把 `w.ExeName.Equals(...)` 换成 `string.Equals(w.ExeName, ...)`（前者在
`ExeName` 为 null 时也会炸）。

**3. 一条永远成立的断言**（`SelfTest`）

```csharp
Check("窗口信息带进程路径", all.All(w => w.ExePath.Length >= 0));   // 恒真
```

`Length >= 0` 只可能为真，这条测试一直在"假装通过"。改为断言字段非 null
（路径本身可能为空：受保护进程读不到，那是合法情况）。

**4. 托盘菜单"打开设置…"不打开设置**（`TrayIcon`）

菜单项写着"打开设置…"，调用的却是无参 `ShowMainWindow()` —— 落在**上次停留的页面**。
名字和行为对不上，用户会以为程序记错了位置。现在它和双击用同一个常量
（`DoubleClickPage`），两处不会再各改各的。

**5. 启动气泡里的示例键是写死的**（`TrayIcon`）

以前固定输出"试试 A / S / D / F"。默认方案确实是这四个键，但用户改过绑定后
这句话就是错的 —— 提示是最不该说错话的地方。现在示例键从第 1 层的实际绑定里取
（最多四个、只取无修饰键的），一条都没绑时退回"按住即可使用层内绑定"。
顺带把它抽成只依赖 `AppSettings` 的静态方法，自检可以直接构造配置来验。

### 二、结构与冗余

**6. `SelfTest.cs` 7593 行 → 按业务域拆成 7 个 partial 文件**

| 文件 | 行数 | 内容 |
| --- | --- | --- |
| `SelfTest.cs` | ~360 | 调度与基础设施（Run/RunAll、断言、DoEvents） |
| `SelfTest.Osd.cs` | ~1170 | 亮度横条、音量、提示气泡 |
| `SelfTest.Layers.cs` | ~1400 | 层、触发键、按住判定、连续重复 |
| `SelfTest.Input.cs` | ~1217 | 按键识别、组合键、自定义键、选区 |
| `SelfTest.Ui.cs` | ~1313 | 主题、键盘布局、窗口绑定与点选、托盘 |
| `SelfTest.Qbar.cs` | ~1034 | Qbar、搜索引擎、网址识别 |
| `SelfTest.Settings.cs` | ~924 | 设置模型、迁移、备份/同步/加密 |
| `SelfTest.Macros.cs` | ~366 | 宏的录制、编辑与绑定 |

**目的**：找一个用例要先滚三屏的体验，以及"改 A 域的测试要看 B 域的代码"的干扰。
纯物理搬迁，方法体一字未改 —— 自检项数（1961）与结果完全一致可证。

**7. 重复的 P/Invoke 声明**（`WindowPickerWindow`）

它自己声明了 `SetWindowsHookEx` / `UnhookWindowsHookEx` / `CallNextHookEx` /
`GetModuleHandle` / `HookProc` 委托，而 `NativeMethods` 里四个都有。
两处签名各改各的迟早会漂移（`SetLastError`、委托签名都可能不一致）。
删掉本地那份，改用 `using static` 引入的统一声明。

**8. 删掉遗留字段与变量**

- `HotkeyEngine._physicallyUpTicks`：v4.5.4 删掉了依赖 `GetAsyncKeyState` 的
  "自愈"逻辑后，这个字段只剩两处赋值、没有任何读取。注释还留着旧语义，
  会误导下一个读代码的人 —— 删字段、留一段说明为什么不需要它。
- `UiaSelectionReader.sawPattern`：赋值后从未读取；对应注释"找到了文本模式但
  选区是空的"也没实际区分行为。删变量、把注释改成描述现状。

**9. `OsdCard` 的冗余字段**

`_percent` 只在 `SetPercent` 里用一次，却存成字段，容易和"图标动画进度"
（另一个独立的量）混淆。改成局部变量。

### 三、可空性与风格统一

**10. 全部 22 条编译警告清零**（除一条被正确抑制的 WinForms 建议）

- `LayersView`：先算 `triggerName` 再拿它判空，编译器无法把"名字非空"和
  "trigger 非空"关联 → 改成 `trigger is { } t` 一次判断。
- `KeysView.Inputs`：`bool isType = b?.Action == "typeText"` 后面跟着 `b!.Arg`，
  那个 `!` 是在向编译器保证它无法验证的事 → 改成模式匹配；顺带把
  `_suppressEvents` 放进 `try/finally`，中途抛异常也不会把事件挂死。
- `KeysView` 的键盘布局数组：显式写元素类型 `new (string, string?, int, int)[]`，
  消除 6 条元组可空性警告。
- `SubLayerEditorWindow` / `WindowPickerWindow`：正确的可空标注
  （`CapturedCombo` 可能为 null；钩子委托在构造函数里一定赋值）。
- `InputPlus.csproj`：用 `NoWarn` 抑制 `WFO0003` 并写明理由 ——
  它建议把 DPI 设置从清单挪到 WinForms API，而本项目是 WPF 主体，
  照做会让 Per-Monitor DPI 失效。

### 验证

- 编译警告：**22 → 0**（`dotnet build -t:Rebuild`）。
- 自检：**1961 项全绿**（重构前 1956，新增 5 项覆盖启动提示与托盘行为）。
- 拆分前后自检项数与结果完全一致 → 纯搬迁没有改变任何用例。
- 变异验证：把启动提示改回硬编码 `A / S / D / F` → 新增的 2 项立刻红。

---

## v4.5.12 — 双击托盘图标直接进「设置」

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**（本程序不自带运行时，
> 没装的话双击不会有任何反应）。下载：<https://dotnet.microsoft.com/download/dotnet/10.0>
> → 选 **.NET Desktop Runtime 10.0.x → Windows → x64**。

托盘图标以前双击只是"把主窗口叫出来"，落在**上次停留的页面** ——
从托盘点进来的人多半是想改设置，结果还得自己翻。现在固定进「设置」。

- 双击 → 打开主窗口并导航到「设置」页（窗口若已开着，会直接切过去）。
- 单击不做事：托盘单击很容易误触，要点东西走右键菜单。
- 托盘悬停提示补上「（双击打开设置）」—— 托盘图标没有任何可见提示，
  不写出来没人知道能双击。暂停状态下也保留这句。

顺手把 `Navigate()` 里那张"页面名 → 侧栏下标"的 switch 换成了
**一张顺序表**（`NavOrderForTest`）。v4.5.10 出过一次事故：删页面时只改了 XAML、
没改这个 switch，索引整体错位一位，点「宏」高亮到「触发键与层」。
现在索引只由这张表算，自检也直接拿它验证页面名有没有写错。

### 验证

自检 1948 → **1957 项全绿**。新增：双击目标页存在、顺序表无重复、
首项/末项与侧栏一致、提示文字含「双击」且不超过 `NotifyIcon.Text` 的 63 字符上限。

---

## v4.5.11 — 亮度图标改成手绘的太阳（单根连续光芒）

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**（本程序不自带运行时，
> 没装的话双击不会有任何反应）。下载：<https://dotnet.microsoft.com/download/dotnet/10.0>
> → 选 **.NET Desktop Runtime 10.0.x → Windows → x64**。

上一版是在 `U+E706` 字形外面叠八根动态线，问题很明显：

- 字形**自带一圈固定长度的光芒**，跟叠加的线接不上 → 看起来像两段拼接；
- 线缩短时，字形那截固定光芒还留着 → 像是残留的"底槽"；
- 满格时线伸得太长（5.2 DIP），和 Windows 自己的亮度图标不像。

### 现在整只是手绘的

`OsdCard` 里的图标不再是字体字形，而是一个圆 + 八根线：

| 部件 | 参数 |
| --- | --- |
| 太阳本体 | 直径 6.4 DIP 的圆，固定大小 |
| 光芒 | 8 根，45° 一根，内端固定在 4.7 DIP（圆外留 1.5 的缝） |
| 线长 | 0.25 → 3.5 DIP（**线性**），满格 3.5 正好是原来 5.2 的 2/3 |
| 线宽 | 1.2 DIP，圆头 |

- 每根光芒是**一根线**（`Line` 的 X1/Y1 → X2/Y2），中间不拆段，所以没有接缝；
  线缩短时整根一起缩，不会留下任何"轨道"或底槽。
- 亮度最低时线只有 0.25 DIP（200% 下约 0.5 像素），加上圆头帽也就一小截，
  几乎看不见；亮度拉满也只有原来 2/3 的长度。
- 整组不透明度仍按 0.45 → 1.00 线性跟随，颜色仍是文字色（深色主题白、
  浅色主题黑），纯单色。
- 150ms 缓出补间、band 16 路径每帧重渲染，都和上一版一致。

### 验证

- 自检 1944 → **1948 项全绿**。新增：线内端必须在圆外、本体直径 6.4、
  **图标里不许有字体字形残留**（这条挡的就是"又把字形加回来"）、
  0% 时长 ≤ 0.45 DIP、100% 时长 = 3.5±0.05 DIP、跨度 ≥ 8 倍。
- 离屏实测（200% 缩放，沿正上方那根线逐像素采样）：
  0% 时线只占 9~11px 三行；100% 时从 9px 连续延伸到 18px，**中间无断点**；
  线外（12px 以外）在 0% 时全是卡片底色，没有底槽残留。

---

## v4.5.10 — 太阳随亮度伸长光芒、长按加速、翻译残留清干净

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**（本程序不自带运行时，
> 没装的话双击不会有任何反应）。下载：<https://dotnet.microsoft.com/download/dotnet/10.0>
> → 选 **.NET Desktop Runtime 10.0.x → Windows → x64**。

横条最左边那个太阳以前是"死"的：0% 和 100% 长得一模一样。
现在它跟着滑块走 —— 亮度越高，四周那八根光芒线伸得越长、本体越实；
亮度越低，光芒缩回去、本体发灰。

### 只动明暗与线长，不换图标、不换颜色

仍然是 `Segoe Fluent Icons` 的同一个字形（U+E706），仍然是单色，
只有两个量在动，而且都是**一次函数**：

| 量 | 0% | 100% | 曲线 |
| --- | --- | --- | --- |
| 太阳本体不透明度 | 0.45 | 1.00 | 线性 |
| 八根光芒线的长度 | 0.9 DIP | 5.2 DIP | 线性 |

- **光芒是实实在在的线，不是模糊光晕**：光晕（径向渐变/模糊）的观感本身
  就不是线性的，用长短来表示强弱才一眼读得出来。八根线 45° 一根，
  内端固定、只往外伸；线的颜色和透明度**不随亮度变**，强弱只由长短表达。
- 0% 时本体留 0.45 而不是全灭：太阳是"这是亮度"的唯一标识，全黑就看不懂了。
- 线条颜色直接取文字色（深色主题白、浅色主题黑），没有任何色相变化。
- 亮度的映射是线性的，但**时间**上走 150ms 的 ease-out：
  从 20% 跳到 80% 不会"闪一下"，而是像被拧亮。

### 两条宿主都要动

横条有两个宿主（band 16 分层窗口 / 回退用的 WPF 窗口）：

- WPF 窗口路径：改属性，WPF 自己重绘；
- **band 16 路径显示的是位图快照** —— 属性变了没人看，所以补间的每一帧
  都要重新离屏渲染再 `UpdateLayeredWindow` 贴一次（缓存键加上了图标进度，
  动画帧不会被旧缓存命中）。这一步漏掉的话，现象是"代码改了、画面没变"。

连按时每次都从**当前已画到的位置**接着走（不会跳回去），并且始终只有一个
补间定时器在跑。

### 验证

- 自检 1881 → **1944 项全绿**。新增 63 项：五个采样点逐点验证线长与本体
  亮度的线性、单调、端点、单色（线条颜色必须全等于文字色）、**没有光晕元素**，
  以及补间的"有中间帧 / 最终停在终值 / band 每帧重贴 ≥3 次 / 连按追得上"。
- 变异验证：把线长改成平方 → 3 项红；取消补间 → 5 项红；
  删掉 band 重绘 → 恰好 1 项红。
- 离屏渲染实测（200% 缩放）：图标外围 19~30px 环带里的亮像素
  0% 时 55 个 → 100% 时 315 个（约 5.7 倍，与 5.2/0.9 的长度比一致），
  最外圈不再有额外像素 —— 线没有伸到进度条那边。

### 顺带修掉：Qbar 引擎胶囊里的字看不清（白天尤其）

Qbar 输入框左边那个显示"当前用哪个引擎"的胶囊，字色有两个毛病：

1. 引擎名用的是**次级灰**（浅色主题 `#5B6478`、深色主题 `#C9D6EC`），
   压在胶囊那层 13% 叠色上，白天只有 ~3.5:1，糊成一片灰；
   现在改用**主文字色**（浅色 `#161A23`、深色纯白），正文级可读。
2. 左边的首字色块底色是**品牌色**（百度蓝、必应青……深浅都不一样），
   字色却跟着面板明暗走 —— 浅色面板下就是"深灰字压深蓝牌子"，几乎看不见。
   现在改成按品牌色自身亮度挑黑白（WCAG 对比度谁高用谁），
   中灰、谷歌红这类"中间调"也保证 ≥ 4.5:1。

自检新增 22 项：两种面板下胶囊文字的对比度、8 种品牌色的自动选色，
并**断言旧的次级灰确实不达标**（防止以后又悄悄改回去）。

### 长按亮度会越按越快（但封顶 2.5 倍）

原来按住亮度键是死板的 1%/步 × 45ms（22%/秒），想从 100 调到 0 要按 4.5 秒，
长按到后面会觉得"怎么还没到底"。

现在起步仍然是 1%（单次微调不吃亏），按住之后每多一步系数 +0.10，
到第 15 步封顶 2.5 倍 —— 45ms 一步时约 **0.7 秒到满速**，
从一头调到另一头约 2 秒。手感照搬了鼠标连按那套 `dynamic_speed`。

- 松开再按会**重新从 1% 起步**（不会因为你刚按过就一直很快）；
- 小数不进垃圾桶：累计理想增量再取整下发，平均速率严格等于
  1 + 步数×0.10，不会出现"1.1 倍被取整成 1 倍、加速感全丢"；
- 引擎连发时明确传 `arg="1"`，用它区分"按住"和"按一下"，
  不靠时间窗口去猜（猜错就会一格一格地顿）。

自检 12 项：起步 1%、每步 ≥1%、前 3 步 ≤5%、后 15 步 ≥1.3 倍、
满速 ≤3%/步、30 步总量落在 60~100%、重置后回到 1%。

### 翻译功能的残留清干净了

翻译整块移除后还有几处"漏网"，其中一个会真的闯祸：

- **导航索引错位**：侧栏删掉了「翻译」页，但 `Navigate()` 里的序号没跟着前移，
  `macros` 还指着 5、`about` 指着 11。点「宏」会高亮到「触发键与层」，
  点「关于」更是拿到一个不存在的下标（这正是用户看到"翻译相关弹窗"的来源）。
  现在整段序号与 `NavList` 实际顺序对齐（macros=4 … about=10）。
- 默认搜索列表里的 5 个翻译站点（百度/搜狗/谷歌/必应词典 + DeepL）已移除；
  老配置里的同名条目会在 `Normalize` 时按**链接一字不差**清理
  （用户改过链接说明他自己在用，不动）。
- 自检里残留的「翻译引擎」分区与两段空注释、标题映射里的 `translate` 分支一并删掉。

---

## v4.5.9 — 亮度横条压过开始菜单（窗口带 / window band）

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**（本程序不自带运行时，
> 没装的话双击不会有任何反应）。下载：<https://dotnet.microsoft.com/download/dotnet/10.0>
> → 选 **.NET Desktop Runtime 10.0.x → Windows → x64**。

用户报：开始菜单一打开就把亮度横条整个盖住；可系统自带的音量条却能正常显示。

### 根因：不是置顶参数，是「窗口带」

Windows 8 起，外壳把窗口分进若干 **band**，Z 序**先比 band、再比带内先后**。
本机实测（`tools/probe_start_band.py`）：

| 窗口 | band |
| --- | --- |
| 普通窗口、任务栏 `Shell_TrayWnd` | **1**（DESKTOP） |
| 开始菜单 / 搜索（`StartMenuExperienceHost` / `SearchHost`） | **6**（IMMERSIVE_INACTIVEMOBODY） |
| 系统音量条 | Shell 自己画的，本来就在高带 |

所以 `SetWindowPos` 能做的全部事情 —— `HWND_TOPMOST`、`HWND_TOP`、
每 200ms 重提升 —— **都只在 band 1 之内有效**，永远追不上 band 6。
v4.5.8 之所以能压过任务栏，是因为任务栏也在 band 1，同带内比先后；
一开始菜单就不在同一个带里，参数再换也没用。音量条不受影响，
纯粹因为它是 Shell 的一部分。

常规解法是 UIAccess（要微软签名 + 装进 Program Files），对开源自编译版本不现实。

### 改法：创建时就进 band 16

实测发现普通（非 UIAccess）进程用 `CreateWindowInBand` **能创建 band 16 的窗口**，
而 16 高于开始菜单的 6；请求 band 2~12 则一律 `ERROR_ACCESS_DENIED`。
`SetWindowBand` 对已存在的窗口无效（同样被拒），所以 band 只能在创建时定死 ——
WPF 的 `Window` 没有这个能力，横条因此换了一个宿主：

1. `OsdBandSurface`：`CreateWindowInBand(…, band 16)` 建一个
   `WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW` 的弹窗；
2. `OsdCard`：把卡片视觉从窗口里抽成 `UserControl`（**唯一一份定义**）；
3. 离屏 `RenderTargetBitmap` 渲染成 Pbgra32 位图 → `UpdateLayeredWindow` 贴上；
4. 淡入淡出改 `SourceConstantAlpha`，不再动 WPF 的 `Opacity`。

圆角、阴影、半透明材质全部不变（位图自带 alpha），也不再需要周期性抢 Z 序。

### 降级与逃生口

- 系统不给 band 16（老版本 / 精简版）→ 自动回退原来的 WPF 窗口：
  仍压得住任务栏，只是压不过开始菜单；
- `INPUTPLUS_OSD_BAND=0` 可强制走老路径（独占全屏游戏等场景）。

### 验证

- 自检 1863 → **1881 项全绿**，新增 18 项：band 常量关系、真能创建且落在 16、
  请求 band 6 必须被拒（证明权限模型没变）、四个扩展样式、位图尺寸与四角透明度。
  变异验证：把高带值改成 6 → 4 项立刻红。
- 端到端 `tools/test_osd_start_menu.py`（真开开始菜单、抓像素）两个场景：
  1. 横条显示中打开开始菜单 → 进度条强调蓝 `(68,142,206)` 前后**完全一致**，
     而旁边对照点被开始菜单换掉（证明测试没有"在没重叠的地方自己好了"）；
  2. 开始菜单开着再唤出横条 → 横条可见，且开始菜单没被顶掉。
- 负向对照：`INPUTPLUS_OSD_BAND=0` 跑同一脚本 → 两个场景都红（退出码 1）。

---

## v4.5.8 — 亮度横条"永远在最上层"

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**（本程序不自带运行时，
> 没装的话双击不会有任何反应）。下载：<https://dotnet.microsoft.com/download/dotnet/10.0>
> → 选 **.NET Desktop Runtime 10.0.x → Windows → x64**。

用户报：按亮度键时横条会被任务栏挡住，希望"任何情况下都在最上方"。

### 根因：`HWND_TOPMOST` 抢不过同样是 topmost 的窗口

旧实现每 320ms 发一次 `SetWindowPos(hwnd, HWND_TOPMOST, …)`，看起来"一直在提
置顶"，其实那次调用只保证**在所有非 topmost 窗口之上**；在两个**同为 topmost**
的窗口之间它不改变相对次序 —— 任务栏、播放器悬浮条一顶上来，发多少次都没用。

实测（`tools/test_osd_topmost.py`，真任务栏）：任务栏用 `HWND_TOP` 抢到最前后，
只发 `HWND_TOPMOST` 连发一秒，两边 Z 序一位没动；补一句 `HWND_TOP`，100ms 内
横条就回到任务栏之上，之后 12 次采样全部保持在上。

### 改法

`RaiseToTop()` 改成两步，缺一不可：

1. `HWND_TOPMOST` —— 只用来**保住 topmost 样式**（Show/Hide、外壳操作可能把它摘掉）；
2. `HWND_TOP` —— 真正"放到 Z 序最顶"，窗口已经是 topmost，于是落在 topmost 组
   最前面，也就是任务栏之上。

顺带：重提升周期 320ms → **200ms**（被挡住的最长可见时间），并把
`Place()` 摆完位置后也重提升一次。定位逻辑没动 —— 任务栏固定时 `rcWork`
已经扣掉它，横条本来就落在任务栏上沿之上；缩放下也照样。

### 验证

- 自检新增 3 项（重提升必须两步、最后一步必须是 `HWND_TOP`、不能顺手改尺寸/位置），
  1785 → 1863 项全绿；把两步砍成一步 `HWND_TOPMOST` → 自检立刻红。
- 端到端：任务栏设为"始终显示"，把任务栏顶到最前 → 横条 100ms 内回到其上方，
  连续 3 轮全部通过。

## v4.5.7 — 横条的位置/尺寸改成"跟着屏幕自己的缩放走"

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**（本程序不自带运行时，
> 没装的话双击不会有任何反应）。下载：<https://dotnet.microsoft.com/download/dotnet/10.0>
> → 选 **.NET Desktop Runtime 10.0.x → Windows → x64**。

目标是"换任何一台电脑，亮度横条看起来都和系统音量横条一样"。做法是把
几何计算从窗口类里抽出来，变成纯函数 `Core/Windows/OsdPlacement.cs`：

### 量纲：一律用 DIP，不用像素、也不用屏幕百分比

系统音量横条固定 **192×48 DIP**。所以它在 100% 的屏上是 192×48 像素、
150% 上是 288×72、200% 上是 384×96 —— **物理观感一致，占屏比例会变**。

⚠ 如果按"屏幕宽度的百分比"来做，4K 上横条会大得离谱、1366×768 上小到
看不清，反而和系统对不上。所以这里跟系统同量纲：**尺寸只随缩放变，不随
分辨率变**。"不同电脑看起来一样"靠的是这个，不是百分比。

### 位置：工作区的相对坐标，不写死任何屏幕坐标

```
x = 工作区左边 + (工作区宽 − 窗口宽) / 2          ← 水平居中
y = 工作区底边 − (14 + 48 + 12) × 缩放            ← 贴工作区底边 14 DIP
w = (192 + 24) × 缩放      h = (48 + 24) × 缩放   ← 12 是四周的阴影余量
```

`工作区` 来自 `GetMonitorInfo().rcWork`（任务栏固定时它已经扣掉了任务栏，
自动隐藏时等于整屏 —— 系统横条的行为就是这样，实测过）。屏幕多大、
任务栏多高、缩放多少，都被这三行自动吃掉。

### 缩放：取**目标显示器**的，不是窗口当前所在显示器

`GetDpiForMonitor(hMonitor, MDT_EFFECTIVE_DPI)`。窗口当前在哪块屏不重要，
要挪到哪块屏才重要 —— 多屏且缩放不同时，用"当前屏"的倍率去算"目标屏"的
像素，位置和大小会一起错。取不到时依次退回 `GetDpiForWindow` → 1.0。

### 出现在哪块屏

前台窗口所在的那块 → 鼠标所在 → 主屏。笔记本外接显示器时，人在外接屏上
干活，横条跑到笔记本屏上就等于"没反应"。跨屏时 `DpiChanged` 会重新算一次
位置和像素尺寸。

### 兜底

- 缩放值非法（0 / NaN）按 1.0 处理，不会算出空窗口；
- 工作区无效（离屏）时返回空矩形，调用方跳过定位；
- 极小屏（320×240 这类）上按同一比例整体缩小，保证不横跨大半屏。

### 验证

自检新增 **69 项**（1787 → 1859），穷举 8 组"分辨率 × 缩放"（含负坐标副屏）
断言：窗口宽高 = DIP × 缩放、卡片 192×48 DIP 折算回 DIP 不变、4:1 不变形、
水平居中、贴底 14 DIP、完整落在工作区内。本机端到端复测：卡片仍是
384×96 px、位置 1728,2036、距底 28 px，与改前逐像素一致。

---

## v4.5.6 — 亮度横条的圆角对齐系统音量横条

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**（本程序不自带运行时，
> 没装的话双击不会有任何反应）。下载：<https://dotnet.microsoft.com/download/dotnet/10.0>
> → 选 **.NET Desktop Runtime 10.0.x → Windows → x64**。

### 圆角 6 → 7.5 DIP

亮度横条一直按系统音量横条复刻：192×48 的卡片、图标 + 进度条 + 数字、
水平居中贴工作区底 14 DIP、连动画时长都对着量过。只有圆角是当初"看起来
差不多"随手填的 **6**，实际系统是 **7.5**。

差 1.5 DIP 在 200% 缩放下只有 3 个像素，单看毫无感觉；但两条横条前后脚
出现在同一个位置时，"我们这条明显更方"是能一眼看出来的。

### 怎么量出来的

圆角不能靠肉眼比，也不能直接读注册表 —— 只能截图量。
`tools/measure_osd_radius.py` 的做法：

1. 本进程开一块纯黑全屏置顶窗体（把背景压成 0，边缘才好判）；
2. 触发横条：系统发 `VK_VOLUME_UP`，我们跑 `--osd 50`；
3. 在屏幕中间一条找亮块外接矩形（**不能全屏扫** —— 右下角随时会弹
   通知气泡，一旦入镜外接矩形会被拉到整块屏幕，量出的"卡片"是 2080×474）；
4. 沿左下角逐行求左边界（50% 亮度阈值 + 线性插值，亚像素），
   用圆角矩形方程 `d(t)=R−sqrt(R²−(R−t)²)` 做最小二乘拟合。

两个关键坑：

- **要从底边量，不能从顶边量**。两条横条都贴工作区底 14 DIP，底边必然对齐；
  顶边会差 1~2 px（WPF 与 DWM 的抗锯齿起点不同），从顶边量等于把这点偏差
  塞进半径里。
- **拟合值比真值恒小约 2.4 px**（50% 阈值 + 抗锯齿让边界内收）：我们旧值
  6 DIP 真值 12 px 拟合 9.75、8 DIP 真值 16 px 拟合 13.5。所以不能把系统的
  12.5 px 直接读成"6.25 DIP"，要拿这个偏差去反推 → 15 px = 7.5 DIP。

按 7.5 DIP 复测：我们左下剖面 `10.8 / 8.0 / 6.3 / 5.0 / 3.7 …`，
系统 `10.9 / 8.1 / 6.3 / 4.9 / 3.7 …`，逐行差 ≤ 0.1 px，拟合值同为 12.50，
角落 40×40 像素的平均差 6/765（基本是半透明底噪）。肉眼并排已经完全一致。

### 顺带

- 圆角只保留一份真相：`OsdWindow.CardRadius` 常量，构造函数里覆盖
  XAML 的坐标值，免得以后改了一个忘了另一个。自检新增 3 条断言
  （常量值、不超短边一半、**实际生效值**等于常量）。
- `--render` 重新出了 `docs/screenshots/osd-brightness.png`。

自检 **1787 → 1790 项**，全过。

---

## v4.5.5 — 界面细节：修饰键子层、直达到前台、键盘等比缩放

> ⚠️ **依赖不变：仍要 .NET 10 桌面运行时**（本程序不自带运行时，
> 没装的话双击不会有任何反应）。下载：<https://dotnet.microsoft.com/download/dotnet/10.0>
> → 选 **.NET Desktop Runtime 10.0.x → Windows → x64**。

这一版是"你提的几条界面问题"合集。三个是真 bug（修饰键子层整层失效、
子层绑定写不进正确键名、文件关联解析报错），其余是布局与显示规则。

### 1. 按住触发键后再按修饰键，整层绑定全部失效（bug）

> 本版同时包含其下的「索引内核从 Everything 换成进程内 tantivy」那次改造 —— 它此前只在开发线上，
> 没有单独发过版。也就是：从 1.5.8 升到本版会一次性拿到新索引内核 + 下面这 13 项修复。

**症状**：进层后按 Ctrl（或 Shift / Alt / Win）再按 Q，执行的是**普通层**的 Q，
`Ctrl+Q` 上配的功能完全没反应；看起来"修饰键子层这一整层是空的"。

**根因**：引擎每次按键前会用 `GetAsyncKeyState` 校正修饰键状态，
但**被我们吞掉的键**在系统层面根本没按下过（触发键、层内的 Ctrl 都会被吞，
不然 Ctrl 会漏到前台程序）。于是刚记下的"Ctrl 按着"被下一次校正抹成"没按"，
combo 从 `caps_ctrl_q` 退回 `caps_q`。

**修法**：校正时跳过"已被吞掉的修饰键"（`SwallowedInFamily`）——
吞掉说明状态由我们自己维护，系统状态是错的，不该拿来覆盖。

### 2. 非修饰键子层（Tab / F13）的绑定写不进正确的键名（bug）

> 本版同时包含其下的「索引内核从 Everything 换成进程内 tantivy」那次改造 —— 它此前只在开发线上，
> 没有单独发过版。也就是：从 1.5.8 升到本版会一次性拿到新索引内核 + 下面这 13 项修复。

**症状**：给「Tab 子层」里的 Q 配功能，界面上显示已绑定，实际按键没反应；
换个键再看，绑定又"跑到别处"了。

**根因**：界面用 `caps_q` 存，引擎查的是 `caps_tab_q` —— 两边键名格式不一致。
界面侧从来没拼过子层前缀（只有修饰键子层恰好不用前缀，所以一直没暴露）。

**修法**：`KeysView.ComboFor(subLayerKey, mods, keyId)` 统一拼前缀，
键盘、编辑面板、已绑定列表三处共用同一个函数；子层里没绑的键也**不再回退**
到基础层（与触发层语义一致）。

### 3. 直达网址 / 文件夹 / 文件，按完键窗口压在后面（bug）

> 本版同时包含其下的「索引内核从 Everything 换成进程内 tantivy」那次改造 —— 它此前只在开发线上，
> 没有单独发过版。也就是：从 1.5.8 升到本版会一次性拿到新索引内核 + 下面这 13 项修复。

**症状**：按直达键，内容确实打开了，但窗口在后面（或任务栏闪一下），
还得自己 Alt+Tab 找。

**根因**：前台锁定（`ForegroundLockTimeout`）让后台进程的 `SetForegroundWindow`
静默失败。浏览器/资源管理器已经在跑时只会**复用**现有窗口，而"复用窗口"
根本不会触发系统的新窗口置前逻辑。

**修法**：启动前先 `AllowSetForegroundWindow(ASFW_ANY)`，再用
`SnapshotAppWindows` 记下已有窗口，轮询等待（新窗口优先，8 次后允许复用窗口），
命中后 `AttachThreadInput` + `SetForegroundWindow` 强制置前。
文件类目标先查关联程序（`AssocQueryString`）再按 exe 名匹配。

顺带修了一个 P/Invoke 错误：`DllImport` 写了 `ExactSpelling = true`，
运行时会按裸名 `AssocQueryString` 去找导出表 —— Shlwapi 里只有
`AssocQueryStringW`，于是每次都抛 "Unable to find an entry point"，
文件关联永远解析失败（只是靠"任何新窗口"兜底才没暴露）。

### 4. 亮度横条比系统音量横条高一截（bug）

> 本版同时包含其下的「索引内核从 Everything 换成进程内 tantivy」那次改造 —— 它此前只在开发线上，
> 没有单独发过版。也就是：从 1.5.8 升到本版会一次性拿到新索引内核 + 下面这 13 项修复。

**症状**：调亮度时自己的横条出现在音量横条上方约一个横条的高度。

**根因**：定位时读了 `ABM_GETTASKBARPOS`，把基准抬到任务栏上沿；
但任务栏设成自动隐藏时，系统横条**仍然贴着屏幕底边**，我们却高了 48 DIP。
（另外这台机器 3840×2160 + 200%，算位置必须用物理像素，用
`SystemParameters.WorkArea` 的 DIP 会把窗口送到屏幕外。）

**修法**：不再避让任务栏，只用工作区底边；间距从 15 DIP 调到 **14 DIP**。
实测（黑底全屏 + 截图量像素）：系统卡片距屏幕底 28px，我们也是 28px。

### 5. 按键映射页的 108 键键盘不再被压扁（界面）

> 本版同时包含其下的「索引内核从 Everything 换成进程内 tantivy」那次改造 —— 它此前只在开发线上，
> 没有单独发过版。也就是：从 1.5.8 升到本版会一次性拿到新索引内核 + 下面这 13 项修复。

**症状**：窗口一收窄，整把键盘只有横向被压缩 —— 键帽高度还是 52px，
宽度却只剩十几像素，里面的字挤成一团。

**根因**：键盘宽度由父容器（92 个星列）决定，高度是常数，两者没有关联。

**修法**：键盘先按固定宽高比画出自然尺寸（`NaturalWidth/Height`），
再套 `Viewbox`（`Stretch=Uniform`）等比缩放到可用空间 —— 窗口怎么变，
整把键盘（连同字体）都按同一比例缩，不会再只压一个方向。
顺带把键盘卡片改成 `DockPanel`：说明钉顶、层选择等控件钉底，
中间剩下的全部给键盘。

### 6. 其余界面调整

- **快速上手页**：去掉「运行状态」旁边的「按键方案」卡片（状态区改 2 列）；
  页面改成可滚动 + 内容区最小高度跟随视口，最大化后右边和下边不再有空白，
  「最常用的 8 个组合」吃掉剩余高度。
- **快捷键速查页**：输入文本只显示备注，正文一律不显示（`输入文本（内容已隐藏）`）；
  **其余动作改成"备注优先"** —— 宏这类参数是机器串的（`播放宏：xx（参数 3）`），
  只要写了备注就只显示备注，没写才退回「动作说明 + 参数」。
- 自检从 1740 项加到 **1787 项**（新增修饰键子层、子层键名、备注优先、
  键盘宽高比与缩放容器等断言）。

---

## v4.5.4 — 按住触发键期间的按键语义（一个 bug + 一处行为变更）

### 1. 停顿几秒后，层会莫名消失（bug）

> 本版同时包含其下的「索引内核从 Everything 换成进程内 tantivy」那次改造 —— 它此前只在开发线上，
> 没有单独发过版。也就是：从 1.5.8 升到本版会一次性拿到新索引内核 + 下面这 13 项修复。

**症状**：按住触发键 → 触发一个功能 → 停下来看一眼 → 再按另一个键，
第二个键变回了原生功能。

**根因**：引擎每 20ms 做一次"自愈"——用 `GetAsyncKeyState` 核对触发键还按着没有。
但触发键的**按下和抬起都被我们自己的钩子吞掉了**（不吞的话 CapsLock 会切换大小写、
右 Alt 会激活菜单栏），所以系统层面这个键**从未被按下**，读出来永远是"未按下"。
只要用户静默超过 1 秒（触发功能后看结果、思考），再连续采样 12 次，
就会被判成"抬起事件丢失"，`ResetTriggerState` 把层踢掉 —— 之后所有键都走原生路径。

**修法**：删掉这套基于物理状态的猜测。真正需要自愈的场合（钩子被系统摘掉、
UAC / 会话切换）另有可靠信号：
- `Suspended` / `Enabled` 切换会显式复位；
- 用户下一次按触发键时，用**两次 down 的间隔**区分"系统自动重复"（约 30~50ms）
  和"重新按下"（>100ms 说明中间松开过）——后者复位旧会话再开始新会话。

代价：万一抬起事件真丢了，层会一直挂着直到用户再按一次触发键。这期间层内
**没绑定**的键是空操作（见下面第 2 条），用户很容易察觉并按一下触发键恢复。
这比"按住好好的层突然消失、所有绑定一次性失效"要好得多。

### 2. 层里没绑定的键，现在什么都不做（行为变更）

按你的要求调整语义：**按住触发键 = 键盘完全交给这一层**。

| 情况 | 以前 | 现在 |
| --- | --- | --- |
| 层里有绑定 | 执行功能 | 执行功能（不变） |
| 层里没有绑定 | **放行，打出原字符** | **吞掉，什么都不发生** |
| 键名表里不认识的键 | 放行 | 吞掉 |

`down` 和 `up` 一起吞 —— 只吞 down 会让前台程序收到"没有按下过的抬起"，
个别程序（游戏、远程桌面）会因此判定输入异常。

这也解释了之前"有时出功能、有时出字符"的困惑：层的状态在那时候
被误判退出了（第 1 条），于是按键落回了原生路径。

### 验证
- 自检 **1740 项全过**；新增/改写了 8 项：
  停顿 3 秒后层保持、重新按下触发键识别为新会话、未绑定键被吞掉。
- **变异验证**：把旧的自愈逻辑加回去，立刻有 6 项失败（说明测试真能抓住它）。
- 端到端：隔离实例注入真实按键 —— `Caps↓ → A（moveWordLeft）→ 停 3.5 秒 → S`，
  两次都触发层内动作（`moveWordLeft`、`moveLeft`），日志 0 ERROR。

---

## v4.5.3 — 打开文件夹后，窗口会到最前面

> 本版同时包含其下的「索引内核从 Everything 换成进程内 tantivy」那次改造 —— 它此前只在开发线上，
> 没有单独发过版。也就是：从 1.5.8 升到本版会一次性拿到新索引内核 + 下面这 13 项修复。

**症状**：按了「直达文件夹」，资源管理器窗口出现在后台（任务栏闪一下），
还得自己去点任务栏；文件确实打开了，但不在最前面。

**原因**：按下快捷键时前台是别的程序。Windows 有前台锁定
（`ForegroundLockTimeout`），后台进程拉起 explorer 后，新窗口被压在任务栏 ——
`Process.Start(... UseShellExecute)` 本身不负责抢焦点。

**修法**（`WindowService.OpenFolderInForeground`）：
1. 启动前调 `AllowSetForegroundWindow(ASFW_ANY)`，把"可抢前台"的许可交给 explorer
   （很多情况下这一步就够了）；
2. 启动后**异步**等窗口出现，再用 `ForceForeground` 兜底 ——
   异步是必须的：explorer 冷启动要几百毫秒，在动作队列线程上等会把后续按键全堵住；
3. 两种形态都要覆盖：
   - **新窗口**：打开前不存在的 `CabinetWClass` 句柄出现了；
   - **复用已有窗口**：explorer 把现成的窗口导航到新路径（不开新窗），
     此时按窗口标题里的文件夹名认人；认不出就**不动**，宁可没置前也不要切错窗口。

**踩到的坑**：最初把"按标题匹配并激活"放在等待循环**结束之后**只做一次，
结果很看运气 —— explorer 正忙的时候那一次 `SetForegroundWindow` 被拒就彻底放弃，
表现成"有时在前台、有时在后台"。改成在循环里持续重试，并且
`allowUnlockTimeout`（会改全局前台锁定超时并广播）每 4 轮才用一次，避免每 70ms 广播一次。

Qbar 里回车打开文件夹也走同一套逻辑（原来用的是 `explorer.exe` 参数形式，同样不抢前台）。

### 验证
- 新增诊断入口 `--reveal <文件夹>`：打开后报告"前台是谁"，同时写 `reveal.txt`，
  这样不必注入按键就能验证（不会误触正在用的实例的绑定）。
- `tools/reveal_test.py`：记录测试前的前台与资源管理器窗口，测完把焦点还回去；
  若窗口被复用导航走了，用原路径打开一次导航回来。
- 把前台切到 WorkBuddy（浏览器内核窗口，非资源管理器）**连测 3 次，3 次都置前成功**。
- 自检新增 7 项：文件夹名解析（盘符根目录、尾斜杠、中文路径、空串）。

---

## v4.5.2 — 修：按键只改数字、屏幕亮度不动（v4.4.0 引入的回归）

> 本版同时包含其下的「索引内核从 Everything 换成进程内 tantivy」那次改造 —— 它此前只在开发线上，
> 没有单独发过版。也就是：从 1.5.8 升到本版会一次性拿到新索引内核 + 下面这 13 项修复。

**症状**：按亮度键时日志里「目标 X%」一路涨、提示横条也在动，但屏幕亮度一点也不变。

**根因**：`BrightnessService.AddTarget` 的快路径漏了 `EnsurePump()`。

v4.4.0 为了让按键路径完全不碰硬件（避免"调完亮度再按音量没反应"），
把它拆成快 / 慢两条路：

- 慢路径（首次用）：读一次真实亮度，`EnsurePump()` 拉起推进线程；
- 快路径（目标已建立）：只改一个 int，然后 `Wake.Set()`。

问题在于启动时 `AppHost` 会在后台预热一次 `IsSupported()` —— 那一步就把目标建好了。
于是**用户第一次按键就走快路径，推进线程从来没被启动过**：
目标在内存里从 13 涨到 47，`Wake` 也在喊，但没有任何人在写硬件。

**修法**：快路径也调用 `EnsurePump()`。它只在 `_pump == null` 时建线程，
已经跑起来时只是一次空判断 —— 不碰硬件，不破坏"快路径不碰硬件"的约束。

### 顺带补的三处可观测性（这次的坑就是"日志干净得像没问题"）
1. `PumpLoop` 外层加 try/catch/finally：以前只护住了"写"这一步，读硬件抛异常会让
   后台线程静静死掉；现在异常会记 ERROR，并且把 `_pump` 置空以便下次重建。
2. `DdcWriteFast` 返回 false 时打一条 WARN（同一目标只记一次）：
   `SetVCPFeature` 失败既没有异常也没有日志，是最容易被忽略的失败形态。
3. 推进线程启动时记一行（含 supported / target / last），以后一看日志就知道它起没起。

### 验证：用两个版本跑同一个端到端测试
写了 `tools/e2e_brightness.py`：起隔离实例 → 把 `caps_f9/f10` 绑成亮度 −/+ →
按住 Caps 各按 5 次 → **直接读 DDC/CI 的硬件亮度**（`tools/ddc.py`）。

| 版本 | 按 5 次「亮度-」 | 按 5 次「亮度+」 | 推进线程 |
| --- | --- | --- | --- |
| 4.5.1（修复前） | 13% → **13%**（不动） | 13% → **13%** | 未启动 |
| 4.5.2（修复后） | 13% → **0%** | 0% → **50%** | 已启动 |

> 方法上的一个坑值得记下来：我一开始用"截全屏算平均亮度"来判断，结果明明写进去了
> 却显示"没变化" —— 因为**截图捕获的是 GPU 渲染结果，背光亮度根本不进画面**。
> 只有读 DDC/CI 原始值才能判断。

另外加了两道防回归：
- 自检新增 5 项 `TestBrightnessPumpStarts`（干跑，不碰真实屏幕）：
  复现"目标已建立、线程未启动"的顺序，断言快路径必须把线程拉起来。
  **做过变异验证**：把 `EnsurePump()` 删掉，这 5 项立刻有 2 项失败。
- `--hwtest` 增加"推进线程是否在跑"的断言（真机确认）。

### 同批顺手加固（同类隐患）
出了这次的事，把"句柄非空就当已初始化"这个模式在别处也查了一遍：
- `SettingsStore.EnsureWriter`：判断改成线程 `IsAlive`，而不是 `_writerThread != null`
  —— 万一写线程因磁盘满 / 权限变更退出，下一次保存还能重新拉起它；
  同时给循环体加了 try/catch，不让它真死。
- `DdcEnsureLocked`：加注释说清"空列表不重试"是**故意**的，
  重试由 `ProbeLocked` 的 5 秒节流负责 —— 免得以后有人"顺手优化"成每次枚举
  （每次枚举要开一遍物理显示器句柄，几十毫秒）。

---

## v4.5.1 — 体积 5.1 MB → 2.76 MB（-46%），启动没有变慢

两处优化，都不是"拍脑袋关开关"，而是先量再改。

### 1. 关掉 ReadyToRun（-2.06 MB，占大头）
先做了对照实验：两个 exe 交替启动各 5 轮，测量从进程创建到日志写下「已启动」的耗时。

| | 中位数 | 最小 | 最大 |
| --- | --- | --- | --- |
| 开 R2R（5,105,751 字节） | 718 ms | 685 | 757 |
| 关 R2R（3,048,319 字节） | **716 ms** | 688 | 731 |

**没有变慢**。原因是框架依赖模式下 WPF 与 BCL 程序集都由运行时提供（它们本来就预编译过），
我们自己那点 IL 的 JIT 成本在总启动时间里看不出来。
一个开关换 2 MB，没有理由留着。

### 2. 引擎图标无损转 PNG8（-156 KB）
297 张图标以 `Resource` 形式**原样嵌进程序集**，而单文件又没压缩，所以图标字节数直接等于 exe 体积。
其中 171 张颜色数 ≤ 256，改成带调色板的 PNG8（`PLTE` + `tRNS`）即可：

- 872,191 → 715,929 字节（-18%）；
- `tools/verify_icons.py` 把 git 里的原图与新版逐个**逐像素**对比：**全部完全一致**；
- 为此写了 `tools/png8.py`（纯标准库，不引入 Pillow 之类的依赖）。

> 一开始想通过"渲染后比图"来验证，结果发现同一个 exe 渲染两次本身就有 0.07% 的像素差异
> （ClearType 与字体缓存），这条路不可靠 —— 改成直接比图标像素才有结论。

### 3. 版本号不再拼源码 commit
`ProductVersion` 以前是 `4.5.0+2c574eb…`，而那个 commit 是**发布前**的
（先构建、后提交），用户看文件属性会以为装的是旧版。现在只显示 `4.5.1`，
commit 由 tag 与 Release 记录。

### 体积对照

| 形态 | 字节数 | 说明 |
| --- | --- | --- |
| 4.5.0（R2R + 原图标） | 5,105,751 | 历史版本 |
| **4.5.1 完整版** | **2,892,671** | 含自检与离屏渲染 |
| 4.5.1 精简版 | 2,691,967 | `IncludeDiagnostics=false`，去掉自检省 200 KB |

### 验证
`--selftest` 1719 项全过；`--hwtest` DDC 亮度 13%→23%→还原通过；
25 个页面离屏渲染无异常；冒烟（注入「按住 Caps + Q」）Qbar 正常打开、日志 0 ERROR、
浅色面板像素 `(235,238,242)` 与上一版一致。

---

## v4.5.0 — 审视报告**全部落地**（P1-1/P1-2/P1-3/P1-5 + P2-2/P2-3/P2-4）

v4.4.0 只做了 P0 与两项，这版把审视报告里剩下的 **7 项全部做完**，
连同过程中实测发现的两个新缺陷。仍然遵守"功能与交互不变"，自检 **1719 项全过**。

### P1-2 · 17 处系统 MessageBox 全部替换
- 新增 `UI/Windows/AppDialog.xaml(.cs)`：跟随主题的模态对话框，`Info / Success / Warn /
  Error / Confirm / ConfirmDanger` 六个入口。
- 为什么值得换：`MessageBox` 的外壳永远不跟应用主题（深色界面里弹一块白底），
  按钮文字被系统语言决定（"OK/Cancel" 与界面里其它按钮措辞不一致），
  而且它是 Win32 模态框，在远程桌面下偶发白屏。
- 语义完全保持：仍是 `ShowDialog` 阻塞、仍返回"用户是否确认"，
  所以 17 处调用点是逐行平移，没有一处改控制流。
- 危险操作（删除备份、重置全部设置）的确定按钮自动走红色样式。

### P1-1 · 空 catch 全部可观测化（87 处）
- `CoreLog` 新增 `Swallow(ex, scene)`：给"失败可接受但值得留痕"的地方一个统一出口，
  写 WARN 带场景名，**同一场景 60 秒最多一条**，不会把日志刷爆。
- 9 处真会吞掉用户可感知失败的改成 `Swallow`：打开文件夹/下载页、启动程序、
  按进程查找窗口、识别路径候选、删除空备份目录、宏回调等。
- 其余 68 处（Dispose / COM Release / 剪贴板轮询 / 探测回退）逐行加了
  `/* 预期内：清理动作，失败无副作用 */` 之类的意图说明 —— 以后再看到空 catch，
  能立刻分辨"有意为之"还是"漏写"。
- **顺带修了一个真实缺陷**：设置文件读不出来时，以前只是复制成 `.broken` 然后静默
  用默认设置启动，用户看到的是"所有配置都没了"却没有任何提示。现在 `LoadFailure`
  会记住原因，启动后用提示条告诉他"原文件已另存为 settings.json.broken"。

### P1-3 · KeysView 从 2821 行拆成 6 个 partial
| 文件 | 行数 | 内容 |
| --- | --- | --- |
| `KeysView.xaml.cs` | 772 | 字段、生命周期、分类与动作下拉、模式切换 |
| `KeysView.Keyboard.cs` | 259 | 键帽网格、触发键徽标、键名解析 |
| `KeysView.Layers.cs` | 627 | 层/子层、已绑定列表、选中键、参数面板 |
| `KeysView.Panels.cs` | 327 | 窗口绑定面板、渲染开关、标签辅助 |
| `KeysView.Inputs.cs` | 670 | 网页/文本/窗口绑定字段、界面事件入口 |
| `KeysView.CustomKey.cs` | 260 | 自定义按键面板、恢复默认 |

纯机械拆分：全部是同一个 `partial class`，类型、字段、方法签名一行未改。

### P1-5 · 发布形态可裁剪（保留自检）
- csproj 新增 `IncludeDiagnostics`（默认 `true`）。默认发布**仍带** `--selftest`
  与离屏渲染 —— 用户报"某功能不灵"时让他自己跑一次，比远程猜快得多。
- `-p:IncludeDiagnostics=false` 可产出精简版：从编译里排除 `SelfTest.cs`（6.5k 行）
  与 `RenderTools.cs`，并在 `App.OnStartup` 里给出"此版本不含自检"的明确提示。
- 顺手清掉 csproj 里重复定义的 `InvariantGlobalization`（同一属性写了两遍，
  注释却写着"能省 30MB"，与实际取值矛盾）。

### P2-2 · 硬编码颜色 97 处 → 6 处
- 两套主题新增一整套浮层配色 `Brush.Overlay*`（13 个键）与语义色
  `Brush.DangerSoft / DangerBorder / SuccessSoft / SuccessBorder / WarningSoft / WarningBorder`。
- 接入 Qbar、提示条、录制条、选窗口、备份页、设置页、宏页、密码框、关于页、帮助页。
- **实测验证**：浅色主题下打开 Qbar，面板中心像素 `(235,238,242)`；
  改造前是写死的深色板（`#161A23`）。为此专门写了 `tools/smoke.py`
  （启动隔离实例 → 注入按键 → 枚举窗口 → GDI 截图 → 采样像素 → 查日志）。
- 剩下 6 处全在 `OsdWindow.xaml`：那是**照着系统音量条量出来的实测色**，
  必须固定，写进主题反而会破坏"和系统一模一样"。

### P2-3 · 浮层样式抽成共享资源
- `Theme/Controls.xaml` 新增 `Overlay.Card / Overlay.CardAlt / Text.Overlay*` 与
  `Brush.BrandHero`（品牌渐变）+ `Brush.BrandOnLight`（品牌区白底蓝字）。
- 以前引导页、帮助页、关于页各写一遍同样的三色渐变；四个浮层各写一遍圆角与边框。

### P2-4 · 提示文案统一（`Core/UiText.cs`）
三条规则落地为代码，并写进自检：
1. 成功：`已 + 动词`（不写"成功"二字）；
2. 失败：`没能 + 动作 + ： + 原因`（原来是"XX 失败：xxx"，口径不一）；
3. `✓ / ✗` 前缀只用于页面内状态行，提示条与对话框不加。
- 替换了 12 处 `xxx失败：` 文案（输入文字、打开网址/文件夹/文件、粘贴、启动程序、导出…）。

### 验证矩阵（本机实跑）
- `--selftest` **1719 项全过**（新增浮层配色 29 项、文案规则 8 项）
- `--hwtest` 实机通过：DDC/CI 亮度 13%→23%→还原
- `--render` 25 个页面无异常（等于把每个 XAML 都实例化了一遍）
- 冒烟：隔离实例 + 注入「按住 Caps + Q」→ Qbar 正常打开、日志 0 条 ERROR
- 两种发布形态（`IncludeDiagnostics` true/false）都能编译通过

---

## v4.4.0 — 按审视报告落地第一批优化（P0 全部 + P1/P2 重点项）

上一版出了 `docs/CODE-REVIEW-2026-10-22.md`，这版把其中的 **4 个 P0 全部** 与
**P1-3/P1-4、P2-1** 落地。原则是"只改内部实现，功能与交互不变"，1682 项自检全过。

### P0-1 · 长按计时器：空闲时不再每秒醒 50 次
- `Core/Input/HotkeyEngine.cs`：`DispatcherTimer` 拆成 **活跃 20ms / 空闲 250ms** 两档。
  按下触发键时用 `DispatcherPriority.Send` 投递到界面线程提速（钩子线程不能直接改
  DispatcherTimer），松开后自动回落。
- **实测**（隔离实例，托盘模式）：空闲 10 秒 CPU **47ms**，按键操作结束后 6 秒 **0ms**；
  以前是固定 20ms 常跑（50 次/秒）。

### P0-2 · 设置保存：逐字符落盘 → 400ms 防抖 + 后台写
- `Core/Settings/SettingsStore.cs`：新增 `RequestSave` / `SaveDeferred` / `FlushPending`。
  序列化仍在**调用线程（界面线程）**上完成（对象图只在那儿被改），
  加密与三次文件操作交给专门的 **BelowNormal 后台写线程**，队列只保留最新一份。
- `UI/AppHost.cs`：`SaveSettings()` 改走防抖；新增 `FlushSettings()`；
  `App.xaml.cs` 退出时 `FlushPending()` 兜底，不丢改动。

### P0-3 · 日志：每次 3 次文件系统调用 → 1 个常开句柄
- 新增 `Core/CoreLog.cs`（从 `ActionQueue.cs` 里搬出来，类归属修正）：
  常开 `StreamWriter`、逐行 flush（AutoFlush）、体积用内存计数器、失败自动重开。
- 为什么逐行 flush：实测"攒 20 行再刷"会在进程被强杀时丢掉最后那些行 ——
  而那恰恰是最需要日志的时刻。

### P0-4 · 备份/指纹：不再序列化"活"设置对象
- `Core/Sync/SyncService.cs`：新增 `snapshotJson` 委托；`BuildBackupPayload` 与
  `StateHash` 改用**界面线程生成的快照**（`StateHash` 用 `JsonNode` 剔除
  `LastSyncAt/LastSyncInfo`，不再 `Clone()` 活动集合）。
- `UI/AppHost.cs`：提供 `SettingsJsonSnapshot()`，带 2 秒超时兜底，退出流程不会死锁。

### P1-4 · 未收录的按键也能绑定了
- `Core/Input/KeyName.cs`：新增 `GeneratedName` / `NameOrGenerated`（`vk0xE8` 形式，
  `VkOf` 本来就认）。`UI/Windows/KeyCaptureWindow.xaml.cs` 不再拒绝未知键，
  改为"未收录的键（VK 0xXX），按 vk0xXX 记录"。

### P2-1 · 浮层定位统一（混 DPI 多屏不再错位）
- 新增 `Core/Windows/ScreenPlacement.cs`：`MonitorFromWindow` + `GetMonitorInfo`（物理像素）
  + `GetDpiForWindow` + `SetWindowPos`。
- 接入 `QbarWindow`（前台窗口所在屏、居中偏上）、`RecordingHudWindow`（顶部居中）、
  `ToastWindow`（右下角）；拿不到信息时自动退回旧逻辑。

### P1-3（部分）· 重复代码收敛
- `UI/Views/KeysView.xaml.cs`：5 个分类下拉的"按 Tag 选中"逻辑从 4 处 `foreach`
  收成一个 `SelectTag()`。

### 仍待处理（已记录在审视报告里）
空 catch 的可观测化、17 处 `MessageBox` 统一、`KeysView` 拆 partial、
`SelfTest/RenderTools` 发布瘦身、97 处硬编码色收敛、浮层 `ShadowCard` 抽取。
这些都属于"改动面大、需要逐页视觉验收"，放在下一批做，避免一次性引入回归。

---

---

---

## v4.3.3 — 亮度横条逐项复刻系统音量条（位置 / 配色 / 半透明，全部实测）

这版不再"参考"，而是把系统那条量出来照做。方法换了两次才准：

1. 全屏截图 + 差分 → 桌面有动态内容，噪声太大，放弃；
2. 最后用**纯色底反解**：铺一块纯黑、再铺一块纯白，各截一帧系统横条，
   由 `c_black = a·base`、`c_white = a·base + (1-a)·255` 反解出
   真实底色 `base` 和**不透明度 a**。这是唯一能准确拿到"半透明"参数的办法。

### 位置（用户反馈"太低了"，确认是真 bug）

| | 数值 |
| --- | --- |
| 卡片尺寸 | 192×48 DIP，圆角 6，无边框，带柔光阴影 |
| 距屏幕底 | **62 DIP**（卡片下沿） |
| 原实现 | 距工作区底 15 DIP —— 任务栏自动隐藏时工作区=整屏，结果贴到屏幕最底部 |

系统横条在任务栏自动隐藏时**仍然让开任务栏**。现在用
`SHAppBarMessage(ABM_GETTASKBARPOS)` 取任务栏矩形，定位基准改成
`min(工作区底, 任务栏上沿) - 15 DIP`，于是：任务栏可见 / 自动隐藏两种情况
都落在离屏幕底 63 DIP（= 任务栏 48 + 15），与实测一致。

### 配色：两块半透明磨砂板，明暗相反

| | 卡片 base + 不透明度 | 图标 / 数字 | 槽 | 进度条 |
| --- | --- | --- | --- | --- |
| 日间 | `#F9F9F9` @ **85.5%** | 黑 `#1A1A1A` | 黑 45%（实测 (121,122,124)） | `#0067C0`（实测 (0,103,192)） |
| 夜间 | `#2D2D2D` @ **96.1%** | 白 | 白 55%（实测 (159,160,160)） | `#4CC2FF`（实测 (76,194,255)） |

反解过程留档：日间黑底 (212,212,212) / 白底 (249,249,249)；
夜间黑底 (43,43,43) / 白底 (53,53,53)。

- 用哪套看 **Windows 的 `AppsUseLightTheme`**，不是本应用主题；
- 进度条按明暗取强调色调色板的不同档位（`AccentPalette` 索引 4 / 1），
  用户换强调色横条跟着换；
- 动画：淡入 150ms、停留 1900ms、淡出 120ms（系统 2.1s 消失）。

### 自检
1680 项全过：卡片 192×48、长宽比 4:1、**有任务栏时离屏幕底 63 DIP**、
夜间深底白字 / 日间浅底黑字、两套进度条是不同的蓝、文字对比 ≥4.5:1、
进度条对比 ≥3:1、"切应用主题不影响横条外观"。

---

## v4.3.1 — 横条配色统一为蓝 · 尺寸/位置贴近系统横条 · 一轮底层修复

### 配色：两套主题都用蓝色系，不再出现"白天蓝、夜里白"
- 深色主题的进度条、图标、数字原来都是 `#F4F6FA`（近白）→ 夜里刺眼，
  和白天那套蓝色断成两种风格。现在改成同族压暗蓝：
  进度条 `#3A76E8`、图标/数字 `#5C8DFF`，边框带一点蓝调（`#335B8DFF`）。
- 浅色主题原来只有进度条是蓝的，图标和数字是近黑的字色 →
  统一成同一个强调蓝 `#2B6CF6`，进度/图标/数字三者同色。
- 对比度按 WCAG 实测：两套主题文字与底色都在 4.5:1 以上（自检里钉住了这条）。

### 尺寸与位置：208×44，贴在任务栏上方
- 368×98 → 248×52 → **208×44**（约 4.7:1）：跟 Windows 自带音量条同样的
  "一横条"体量，只留「图标 + 进度条 + 数字」，圆角、内边距、字号一起收紧
  （圆角 13→11、内边距 15,12→13,10、图标 19→17、进度条 5→4、数字 15→13.5）。
- 距工作区底边 **96 → 28 DIP**：之前像悬在屏幕中间，现在压在任务栏上沿，
  和系统横条在同一个区域。

### 底层修复（这轮全盘审查发现的问题）

| 问题 | 影响 | 改法 |
| --- | --- | --- |
| `HotkeyEngine` 的两个"吞键"集合被**钩子线程**和**界面计时器线程**同时读写（`HashSet` 不是线程安全的） | 极端情况下内部结构错乱 / 遍历异常 —— 表现是"某个键偶尔一直没反应"，极难复现 | 换成 `ConcurrentDictionary`，Add/Remove/Contains 全部原子，钩子回调不加锁 |
| 新增的"连续调节账本"字典同样跨线程 | 松开/换键的瞬间可能抛"集合已修改"（钩子回调里抛异常最危险） | 加锁 + 取快照遍历，锁外执行动作 |
| `VolumeService` 的 COM 指针**没有线程归属约束**：设置页（界面线程）会先调 `StepPercent()` 创建它，动作队列随后跨线程使用 | 自定义 COM 接口没有代理/存根，跨 apartment 使用属未定义行为（可能直接崩） | 记录宿主线程：非宿主线程只读缓存、拿不到指针就降级；启动时在**动作队列**上预热一次 |
| 亮度推进线程空闲时 `Thread.Sleep(25)` 轮询 | 没人调亮度时后台每秒还要醒 40 次，笔记本上白耗电 | 改成 `AutoResetEvent` 事件等待：目标一变立刻叫醒，空闲时以 900ms 超时兜底校验 |
| 音量"欠账"补偿不区分方向 | 加一下又减一下时余数会跟着换向，来回按几次音量会慢慢漂 | 方向一变就把余数清零 |

### 自检
1677 项全过（新增：横条 208×44 尺寸区间、长宽比、离底边距离、两套主题都是蓝色系、
WCAG 对比度 ≥ 4.5:1；实机 `--hwtest` 音量与 DDC/CI 亮度链路均正常）。

---

## v4.3.0 — 只留亮度横条 · 横条跟随白夜模式并瘦身 · 修「调完亮度再调音量没反应」

### 删除：自绘的音量横条

音量走的是**系统音量键**，Windows 自己会弹它那条横条 —— 用户要的就是
"系统那个"。而上一版在"回读没变化"时会退回音频引擎并自绘一条，于是：

- 0% 时按"音量 -"、100% 时按"音量 +"，本来就没得再变，却被当成
  "媒体键被吞" → 自绘横条跳出来；
- 用户一次看到**两条**横条（系统的 + 我们的），音量还被多调了一档。

现在：音量的一切反馈都交给系统；自绘横条只保留亮度那一条。
到达 0/100 时直接忽略，不再误判、不再多调。

### 亮度横条：适配白夜模式、更小、更跟手

- **配色跟随主题**：新增 `Brush.OsdCard / OsdTrack / OsdFill / OsdText`，
  深色主题深底浅字，浅色主题浅底深字 + 蓝色进度。
  写死深色在白天模式下就是一块突兀的黑板（这次一起修掉）。
- **尺寸 368×98 → 248×52**：排版对齐系统音量条 —— 一行「图标 + 进度条 + 数字」，
  去掉多余标题，遮住的内容少了一大半。
- **降延迟**：启动后空闲时预热窗口与 HWND（第一次按时不再慢半拍）；
  回到 UI 线程改到 Input 优先级；位置没变就不重复 `SetWindowPos`（少一次 DWM 重组）。

### 修复：调完亮度、手还按着触发键，再按音量没反应

**根因是锁**：`BrightnessService` 原来只有一把大盘锁，后台线程写 DDC
（一次 100~250ms）时一直占着它；而按键路径的 `AddTarget` 也要抢同一把。
按住连发每 45ms 来一次 → 动作队列越积越长 → 音量动作排在几十条亮度任务后面，
表现就是"完全没反应"。

- 拆成两把锁：`TinyGate` 只护几个 int（按键路径只碰它，纳秒级）；
  `HwGate` 只护硬件读写（慢没关系，不阻塞按键）；
- 锁顺序固定 HwGate → TinyGate，不会死锁；
- 连续调节从"一个槽位"改成**按按键分别记录**：按住亮度时再按音量，
  两个键各自继续生效，松开其中一个不会把另一个也停掉。

### 优化：长按亮度不再一格一格跳

- 步长按剩余距离**成比例**：离目标远时步子大（追得上），快到时退到 1%（不跳变），
  单步上限 6%，任何情况都不会冲过头；
- 中间步只写不回读（回读一次 50~100ms，比写入还贵），
  追上目标后统一回读校验一次：显示器丢命令就重新对齐，连续三次对不上则以实际值为准。

### 新增：绑定界面里可以单独设步进

「按键映射 → 编辑绑定」选中「音量 + / 音量 - / 亮度 + / 亮度 -」时，
参数框变成**步进输入框**：

- 留空 = 用设置页里的调节幅度（旁边有「用默认」一键清空）；
- 填 3 就按一次调 3%；填「5%」「5个点」也能识别（只取数字，夹到 1~100）；
- 按住不放仍然按 1% 细调，长按手感不受影响；
- 输入框下面实时提示"按一次调多少"，音量还会提示系统按档补偿的情况。

### 自检

1669 项全过（新增：横条尺寸上限、步长单调/不越界、步进参数夹取、
双连续量互不打断、横条在浅/深主题下真的渲染成浅底/深底且文字对比足够）。

---

## v4.2.3 — 体积回到 4.8 MB（明确依赖）· 亮度跟手且平滑爬升

### 变更：从 74.6 MB 回到 4.8 MB，改为「依赖 .NET 10 桌面运行时」

上一版把整个 .NET 运行时打包进 exe，代价是 74.6 MB —— 拆开看，
**程序本身只有 4.5 MB，其余全是运行时**：

| 组成（未压缩） | 大小 |
| --- | --- |
| .NET 基础库（CoreLib / coreclr / Xml…） | 32.1 MB |
| WPF（界面框架） | 26.3 MB |
| WinForms（只为托盘图标 + 读剪贴板） | 23.4 MB |
| 图形/原生 | 6.8 MB |

现在改回**框架依赖**：单文件 **4.8 MB**，运行时用系统里装好的那份。

> ⚠️ **代价必须写在最显眼的位置**：没装 .NET 10 桌面运行时，
> 双击不会有任何反应，也不报错。
>
> 下载：<https://dotnet.microsoft.com/download/dotnet/10.0>
> → **.NET Desktop Runtime 10.0.x · Windows · x64**

README 顶部、每次的 Release 说明都已把这条和下载地址放在第一屏。

### 修复：亮度不跟手

**根因**：DDC/CI 写一次 50~150ms、读一次 50~100ms，`Step()` 里
"读 → 写 → 回读"三件事串起来约 250ms，全都在按键路径上同步做。
按一下要等小半秒才看到横条 —— 就是"按了没反应"。

**改法**：把"改目标"和"写硬件"拆开。

- 按键只改**目标值**（纯内存），立刻刷横条 → 响应 < 10ms；
- 后台线程把实际亮度一步步推向目标（每步最多 4%）；
- 长按时目标每 45ms +1%，后台追，看到的是一条平滑上升的亮度曲线，
  和 Windows 音量横条一个路数。

**实测**（CapsLock 触发、按住亮度键 2.2 秒）：

```
目标序列：45 → 55 → 56 → 57 → … → 84      （单次 +10，之后每步 +1）
硬件序列：39 → 43 → 47 → … → 84            （每步 2~4，单调不跳）
```

从 35% 一路爬到 84%，每步均匀，不再"一跳一跳"。

### 修复：长按偶尔跳一大格

以前用"距上次调用是否小于 120ms"猜是不是连发，调度一抖就猜错，
长按中途突然跳一整档。现在引擎按住连发时**明确传 `1`**，
动作不再靠时间猜。

### 调整：自愈门槛 400ms → 1000ms

防"层突然消失"比"自愈晚 1 秒"重要。判定轮数 8 → 12 轮。

同时连续调节的兜底从"物理读数"改成"**最长持续 10 秒**"——
物理读数在注入按键、CapsLock 这类特殊键上不可靠（连续踩过两次），
用时长兜底既不会无限涨，也不会误伤长按。

### 自检

**1643 通过 / 0 失败**。新增/调整：

- 长按连续调节期间不被自愈打断；
- 静默超过 1 秒后自愈照常生效；
- 连按期间物理读数抖动不会把层复位、第二次按键仍执行绑定。

---

## v4.2.2 — 修：长按音量/亮度时，层会中途被踢掉

### 现象

按住音量加不放，涨到一半突然停了，而且**层也没了** —— 松开触发键再按才恢复。

### 根因

v4.2.1 给自愈加了"静默 400ms 才判定"的门槛，靠 `_lastKeyActivity` 记录
"用户最近有没有按键"。但**长按期间没有新的按键事件**：
用户按住的是同一个键，物理上只发一次 down，之后的连续调节全是我们自己
在内部重复执行。

于是长按超过 400ms 后，"按键活动"过期了，自愈重新开始看
`GetAsyncKeyState(触发键)` —— 而这个读数在连续注入媒体键时、
以及 CapsLock 这类被系统特殊处理的键上，会短暂读不准 →
判定"抬起事件丢了" → `ResetTriggerState` → 层被踢掉，音量停在半路。

### 修法

连续调节执行时刷新 `_lastKeyActivity`：**"还在连续调节"本身就是
"用户还按着"的证据**，当然算按键活动。一行修正，但这是唯一正确的位置。

### 实测

CapsLock 触发 + 按住上箭头 2.5 秒：

```
修复前：volumeUp 执行 12 次后被复位，日志有 1 条"触发键物理上已松开"
修复后：volumeUp 执行 24 次，复位 0 条，音量从 20% 一路涨上去
```

同一次回归里另外确认的三条（之前只测过其中一部分）：

| 项目 | 结果 |
| --- | --- |
| 音量 +3 次（步进设 10%） | 18% → 28% → 38%，每次正好 +10% |
| 静音 / 取消静音 | 两次都走系统键盘，日志都是"（系统横条）" |
| 亮度 +1（步进设 8%） | 35% → 43%，正好 +8% |

### 自检

**1643 通过 / 0 失败**（v4.2.1 是 1642，本次 +1）：
新增"长按连续调节期间不会被自愈打断"。

---

## v4.2.1 — 修：按住触发键连按层内按键，第二次起变回原生功能

### 现象

右 Alt 作触发键、上箭头绑音量加：

- 第一次按上箭头：音量加了、系统横条也弹了 ✓
- **第二次开始：上箭头变回"光标上移"**，绑定完全失效

### 根因：自愈逻辑把"连按"误判成"触发键松开了"

v4.0.0 加过一段自愈：每 20ms 用 `GetAsyncKeyState` 核对触发键是否还按着，
连续 3 轮（60ms）读不到就认定"抬起事件丢了"，直接 `ResetTriggerState` 复位。

问题是 `GetAsyncKeyState` 在**连按层内按键**时会短暂读不准 ——
尤其动作里还要注入按键（音量键）的时候。60ms 的门槛太短，
一次连按就被判成"松开了"，层被踢掉，后面的按键自然全走原生路径。

### 修法

1. **自愈要等"用户真的静默下来"**：最近 400ms 内有按键活动、或者最近 500ms
   内注入过按键，就不做自愈判定。真正的抬起丢失场景（切 UAC 桌面 / 远程接管 /
   睡眠唤醒）里用户是**完全没在按键**的，这条门槛不会误伤它。
2. **判定轮数 3 → 8 轮**（60ms → 160ms），进一步抗抖动。
3. **长按连续调节的主判据换成钩子自己的状态**（"按下过、还没收到抬起"），
   不再拿 `GetAsyncKeyState` 当主判据 —— 它一抖，"按住音量键刚动一下就停"。
   物理状态只做兜底，而且要"没在注入 + 连续 8 轮读不到"才认账。
4. **顺带修好 AltGr**：右 Alt 在不少键盘上是 AltGr，按下时系统会同时合成
   Ctrl+Alt。触发键是它的时候，那个合成的 Ctrl 不能算进 combo，
   否则层里每个键都变成 `caps_ctrl_xxx`，绑的 `caps_up` 永远查不到。

### 实测

用真实按键序列（右 Alt 按住 → 上箭头 ×4 → 长按 1.6 秒）跑了一遍：

```
[音量] 26% → 32% → 36% → 42%      短按 4 次，全部生效（5% 补偿步进 +6/+4 交替）
volumeUp 执行 18 次                长按连续调节正常
复位日志 0 条                      层再也没被误踢
```

修复前同一条序列：**0 次音量变化 + 1 条"触发键物理上已松开"复位日志**。

### 自检

**1642 通过 / 0 失败**（v4.2.0 是 1637，本次 +5）：

- 连按期间物理读数抖动不会把层复位、层还在、第二次按键仍执行绑定；
- 静默一段时间后自愈照常生效（不能因为修 bug 把自愈废掉）；
- 修饰键卡住时物理校正仍命中 `caps_q`（AltGr 判定不能误伤正常校正）；
- 触发键不抹掉先按住的 Shift。

---

## v4.2.0 — 回到单文件 · 音量/亮度横条自己做 · 按住连续调节

### 撤回：不再区分"启动器 + 主程序"

上一版把程序拆成 `InputPlus.exe`（启动器）+ `InputPlus.App.exe`（主程序），
目的是"没装 .NET 时能给出提示"。**这是个糟糕的设计**：

- 用户看到两个 exe，不知道该双击哪个；
- 快捷方式、开机自启、自动更新都要判断"该拉哪个"；
- 一个程序变成两个进程，任务管理器里看着也乱。

现在改回**一个 exe**：把 .NET 运行时**打包进程序本身**（`SelfContained` + 单文件压缩）。
双击就能开，不需要预装任何东西，也就不需要"先检查再提示下载"这一步。

代价是文件从 5MB 变成约 70MB。这个代价值得 —— 用户卡在"点了没反应"的损失，
远大于多下载 60MB。

- `InputPlus.Launcher` 项目已删除；
- 自动更新回到"替换自己并重启自己"；
- 开机自启写自己；
- 版本号回到 4.x 主线（4.2.0）。

### 修复：音量调节失效

上一版为了让系统弹横条，改成"把 `WM_APPCOMMAND` 发给任务栏，由 explorer 调音量"。
**这条路不可靠**：explorer 有时根本不接这条消息（Win11 任务栏重写过），
结果音量一点没变 —— 比"没有横条"严重得多。

现在改成发**系统音量键**（`VK_VOLUME_UP` / `VK_VOLUME_DOWN` / `VK_VOLUME_MUTE`）：

- 它和手按键盘音量键走的是**同一条全局热键**，由 shell 自己调音量；
- 因为调音量的是 shell，**Windows 会弹它自己的那条横条** —— 这才是用户要的"系统自带"；
- 实测：`70% → 72%  有响应（系统横条已弹出）`；
- 兜底：极少数机器上媒体键会被键盘过滤驱动 / 远程会话 / 抢媒体键的前台程序吞掉。
  单次调节时回读一次音量，没变就改用音频引擎直接调，并自绘一条横条，
  保证不会出现"按了完全没反应"。

步进跟着系统的走（通常 2%），不再由参数控制 —— 参数只在兜底时用作调整量。

### 新增：音量 / 亮度调节幅度可自定义

设置页「操作手感」里多了两个滑杆：**音量调节幅度**（1–20%，下限跟系统步进走）
和**亮度调节幅度**（1–50%），默认 5% / 10%。

音量这块有个绕不过去的限制：**系统步进是固定的（通常 2%）**，
设 5% 不可能一步到位。做法是发多次系统音量键并**累计补偿**：

```
设 5%  → 第 1 次发 2 次键（4%），欠 1%
        → 第 2 次发 3 次键（6%），欠账清零
        → 十次下来正好 50%
```

界面上也直说了这件事（"系统步进 2%，按整数倍补偿，长期平均正好 5%"），
否则用户会觉得"设了 5 却总是差 1"。滑杆下限直接抬到系统步进 ——
设一个永远达不到的值比不给设更糟。

按住连发时不按用户幅度，固定走系统步进（音量 2% / 亮度 1%）：
设 10% 还按住连发，就是 140%/秒，一眨眼到底，完全没有"线性"手感。

### 亮度横条：自己做，位置固定在屏幕中下方

Windows 对亮度**没有**系统横条（笔记本那条是 OEM 驱动画的，外接屏走 DDC/CI
系统根本不知道值变了），所以只能自己画：

- 深色圆角卡片，图标 + 进度条 + 百分比，样式对齐系统音量横条；
- 位置：**水平居中，垂直在任务栏上方**（距工作区底边 118 DIP），不跟随鼠标；
- **永远在最上层**：显示期间每 320ms 重新 `SetWindowPos(HWND_TOPMOST)` 提一次，
  因为别的 topmost 窗口（播放器、悬浮工具、任务栏）随时可能压上来；
- **不抢焦点**（`WS_EX_NOACTIVATE`）：用户可能正在打字，横条跳出来抢焦点会把输入打断；
- **点击穿透**（`WS_EX_TRANSPARENT`）：横条挡在鼠标位置上时不吃点击；
- 只建一个窗口，连按时复用，不闪；
- 位置按**物理像素**算：这台机器 200% 缩放，用 DIP 算会把横条送到屏幕外
  （实测算出 864，乘 2 之后是 1728，屏幕只有 1080 高）。

### 新增：按住音量 / 亮度键连续调节

以前按一下只走一步，想让音量从 20% 到 80% 得按 30 次。

现在按住不放会**一直调节**：380ms 后开始，每 45ms 一步（约每秒 22 步），
看到的是音量/亮度一条线地滑动，而不是一格一格地跳。

两个实现要点：

- **节奏由引擎自己掌握**，不依赖系统键盘的自动重复 —— 那个延迟和速率是用户在
  "键盘属性"里设的，可以设成 2.5 次/秒甚至关掉，远程桌面里还常常根本不来；
  系统的自动重复对这类动作一律吞掉，避免两套节奏叠加。
- **短按大步、长按小步**：短按按绑定里的步进走（音量默认 2%），
  连发时每步只走 1%。判断依据是"距上次调用的间隔"，不需要额外参数。
- 松开**立刻**停；物理上已松开但抬起事件丢了（切桌面 / 远程接管）也会在下一轮检查里停。

### 自检

**1637 通过 / 0 失败**（v4.1.0 是 1602，本次 +35）：

- 横条：进度条换算（0/65/100/越界两侧）、水平居中、落在下半屏、不压工作区底边；
- 音量键码（0xAF/0xAE/0xAD）钉死 —— 写错就变成"按了没反应"，而且不会报错；
- 幅度：默认值、越界夹取（0 → 1、999 → 50）、累计补偿（设 5% 时
  "2 次 / 3 次"交替、十次正好 50%、不漂移）、幅度为 0 也至少发一次；
- 连续量识别：音量±/亮度± 是，光标移动和静音不是（后者连按会来回抖）；
- 节奏常量合理（起播 100–600ms、步进 ≤ 60ms）；音量连发比亮度疏
  （系统步进 2% 对亮度 1%），不会按住一秒就到底；
- 行为：短按只执行一次 → 按住半秒后开始连续 → 按住期间持续增加 →
  系统自动重复被吞掉（不双倍）→ 松开立刻停；
- 可执行文件名回到 `InputPlus.exe`，且不再有第二个 exe 的概念。

---

## v4.1.0 — 没装 .NET 也能提示 · 音量/亮度横条 · 密码框能输入文字 · 移除翻译

### 移除：翻译功能（整块删掉）

完全用不到翻译，所以连根拔掉：

- 删除「翻译」页面、翻译窗口、`Core/Translate` 服务、翻译动作（`Caps+F3` 等默认绑定已改）；
- 设置里的翻译密钥（有道 AppId/Secret）字段与「翻译 API 密钥」导出分组一并移除；
- 旧版 ini 里的 `keyfunc_translate` 导入后变成"什么都不做"；
- **老配置里已经绑了「翻译选中文本」的键**，加载时自动改成"什么都不做"，
  不会出现"未知动作：translate"的困惑提示；
- 帮助页、README、截图同步清理。

> Qbar 的搜索引擎表里仍有「必应翻译 / 百度翻译」等条目 —— 那只是**搜索网址**，
> 不是翻译功能，保留不影响。

### 新增：启动器（缺 .NET 时给出中文提示并打开下载页）

以前没装 .NET 10 时双击 exe **什么都不会发生** —— 主程序是依赖 .NET 的单文件应用，
缺运行时时系统的 apphost 只会静默失败（GUI 程序没有控制台可写）。

现在发布包是两个文件：

| 文件 | 作用 |
| --- | --- |
| `InputPlus.exe` | **启动器**（.NET Framework 4.8 编译，Windows 自带，任何机器都能跑） |
| `InputPlus.App.exe` | 主程序（依赖 .NET 10 桌面运行时） |

启动器只做一件事：查 `Microsoft.WindowsDesktop.App` 有没有 10.x。

- **有** → 直接启动主程序，自己退出（命令行参数原样透传）；
- **没有** → 弹中文提示，点「确定」自动打开官方下载页，点「取消」退出。

它不写配置、不改注册表、不检查更新 —— 逻辑越少越不容易坏。
自动更新仍然只替换 `InputPlus.App.exe`，启动器不受影响；
更新完重启时优先拉起启动器，保证下次启动还是先过 .NET 检查。

### 新增：音量加减弹出系统横条

以前用按键调音量，音量变了但**屏幕上没有横条**。原因很直接：

> 那条横条是 explorer 处理 `WM_APPCOMMAND`（音量键对应的应用命令）时画出来的，
> 跟 `IAudioEndpointVolume` 没有任何关系 —— 直接调音频 API 永远不会弹。

现在改为**把 `WM_APPCOMMAND` 直接发给任务栏窗口**（`Shell_TrayWnd`），
由 explorer 自己调音量并画横条，效果和按键盘音量键完全一致。

为了横条上的数字和真实音量完全一致，做法是：先把音量悄悄退到"目标值 − 系统一步"
（不弹横条），再让 shell 走一步 —— 正好落在目标值上，横条显示的就是目标值。
系统一步用 `GetVolumeStepInfo` 现查（通常 2%），不写死。

两个细节：

- shell 是**异步**处理的，发完消息立刻回读会读到"没变"而误判成"任务栏没响应"，
  所以最多等 3×70ms 再确认；
- explorer 不响应时（精简系统 / 第三方外壳）只发文字提示，不自己画横条。

静音键也走同一条路，这样才有系统的静音横条。

### 亮度横条：走系统浮层，**不自己画**

亮度横条同样交给 Windows：它由 shell 的浮层宿主窗口（类名 `NativeHWNDHost`）
在收到 `SHELLHOOK` 注册消息时画出（太阳图标 + 滑条）。

这个窗口平时不存在，需要先用 shell 的未公开接口 `IFlyoutDispatcher`
（`CLSID_ShellProvider` → `QueryInterface` → vtable 第 3 槽，type=3 是亮度浮层）
把它叫醒，再 `PostMessage(host, SHELLHOOK, 0x38, 0)`。
`0x37`/`0x38` 两个 wParam 都会发一次：Win10 认 0x37、Win11 认 0x38，
发错的那个没有副作用。

**注意**：Windows 只对**内置屏**（笔记本）画亮度横条 —— 它根本不知道
外接屏通过 DDC/CI 被改了多少。所以台式机 + 外接屏上叫不出浮层，
此时只发一条文字提示（`屏幕亮度 45%`），**不再自己画横条**。

### 修复：「输入文本」打不进密码框

密码框（浏览器、网银控件、部分安全软件）会过滤掉 `KEYEVENTF_UNICODE`
这种"没有扫描码"的合成输入 —— 表现就是"普通输入框正常，密码框一个字都不进去"。

现在「输入文本」默认改成：**纯 ASCII 用真实按键逐字敲**（带完整扫描码，和手打没区别），
中文/emoji/多行仍然走 Unicode 注入。两个关键处理：

- 用**前台窗口所在线程的键盘布局**做映射（`VkKeyScanEx`），德语键盘上打 `@` 也不会错；
- 敲字期间**临时摘掉输入法**（`ImmAssociateContext`），否则中文输入法会把字母拼成拼音候选框。

设置页新增「输入文本方式」：自动（推荐）/ 真实按键 / Unicode 注入。
做成全局设置而不是每个绑定单独选，是因为 `typeText` 的参数就是文字本身，
改成带模式的结构会破坏所有老配置。

### 自检

**1616 通过 / 0 失败**（v4.0.0 是 1599，本次 +17）：APPCOMMAND 编号位置、
OSD 进度条换算（0/65/100/越界）、系统音量步进为正、纯 ASCII 判定
（中文/emoji/换行/制表符/空串都不算）、输入方式默认值、三种输入方式干跑不抛异常、
主程序与启动器文件名。

另外 `--hwtest` 新增「系统 OSD」一段，实测本机：

```
=== 系统 OSD（音量横条） ===
任务栏 APPCOMMAND → 有响应（系统横条已显示）
目标 72% → 实际 72%
```

启动器也做了端到端验证：正常情况拉起主程序并退出（exit 0）；
用 `KE_LAUNCHER_TEST_MAJOR=99` 模拟缺运行时时弹出中文提示，
点「取消」退出（exit 2）。

### 下载

| | |
| --- | --- |
| 文件 | `InputPlus.zip`（含启动器 + 主程序） |
| 大小 | 见 release 附件 |
| 运行环境 | Windows 10 1809+ / Windows 11 · x64 |

**升级注意**：从 4.0 及更早版本升级时，请下载 zip 解压覆盖（多了启动器这一个文件）。
之后版本可以在应用内自动更新。

---

## v4.0.0 — 触发键不再"偶尔失灵" · Qbar 唤出后打字一定落在面板里 · 子层窗口不裁字

### 修复：触发键偶尔按了没反应

两个独立原因，都跟"事件丢了但状态没跟上"有关：

- **抬起事件丢失导致状态卡死。** 钩子并非万无一失：切到 UAC 安全桌面、
  远程桌面接管、系统因超时静默摘钩再重装、睡眠唤醒 —— 这些窗口里
  触发键的**抬起事件会永久丢失**。`_triggerHeld` 卡在 true 之后，
  下一次按下会被当成"自动重复"直接吞掉，用户看到的就是
  "按一下没反应，再按一次又好了"。
  现在长按计时器每 20ms 用 `GetAsyncKeyState` 核对物理状态，
  发现"物理上已松开却没收到抬起"就立刻复位；按下时也做同样的核对。
- **修饰键状态卡住会让整层失灵。** `_ctrlDown` 这类标记漏掉一次抬起就会
  **一直**是 true，之后层内每个键都被拼成 `caps_ctrl_xxx`，
  用户绑的 `caps_q` 永远查不到 —— 表现是"进层了但层里的键全不灵"，
  而且会一直坏到程序重启。现在每次拼 combo 前都用物理状态校正一遍。
- **顺带修好：触发键不再抹掉其它修饰键。** 原来触发键按下时会把
  Ctrl/Shift/Alt/Win 五个标记**全部**清零；用户先按住 Shift 再按触发键时，
  Shift 明明还按着却被抹掉，层内的 `caps_shift_xxx` 绑定查不到。
  现在只清触发键自己的那一个。

### 修复：Qbar 唤出后打的字有时不落在面板里

根因是 **Windows 的前台锁定**：热键触发时前台还是用户正在用的程序，
我们不是前台进程，`Show()` / `Activate()` 内部的 `SetForegroundWindow`
会被系统拒绝。窗口照样显示（Topmost 还在最上面），但键盘焦点仍留在原程序里
—— 于是"面板出来了，打字却打在别处"。

现在按三级加强抢前台，并且**每 20ms 重试一次、最多 400ms**：

1. `SetForegroundWindow`；
2. `AttachThreadInput` 挂到当前前台线程再抢；
3. 前两步反复失败才临时把前台锁定超时置 0（抢到立刻还原，
   只在第 6 次重试之后才用，因为这一步会广播 `WM_SETTINGCHANGE`）。

抢到之后 `Focus()` + `Keyboard.Focus(Input)` 双管齐下，并把光标移到末尾。
另外给面板加了 **320ms 宽限期**：抢前台过程中产生的 `Deactivated`
不再立刻关闭面板（原来会"闪一下就没了"）。

### 修复：层内子层窗口里的字被裁掉一半

- 名字输入框原来写死 `Height="34"`。内容区 = 34 − 上下 Padding(6+6) − 边框(1+1)
  = 20px，而一行字要 17.1px —— 只剩 3px 余量，换个字体或系统缩放就会裁字，
  表现为"只看到字符上半部分"。改成不写高度，用样式里的 `MinHeight=38`
  （内容区 24px），框会随字号自然长高。
- 窗口写死 `Height=620` 在小屏笔记本上会超出工作区（1366×768 + 125% 缩放
  时工作区只有约 600 DIP），底部按钮和最后一行被切掉。现在启动时按
  `SystemParameters.WorkArea` 收一收，并加了 `MinWidth/MinHeight` 兜底。
- 帮助页的筛选框有同样的写法（`Height="36"`），一并改掉。

### 自检

**1598 通过 / 0 失败**（v3.9.9 是 1582，本次 +16）：

- 触发键：物理松开但没收到抬起 → 状态自愈、退出层；**自愈后下一次按下仍能触发**；
  真按住时的自动重复仍被忽略；修饰键状态卡住时物理校正后仍命中 `caps_q`
  （而不是 `caps_ctrl_q`）；触发键不抹掉先按住的 Shift（`caps_shift_q` 可命中）。
- Qbar：打开瞬间与 100ms 内的 `Deactivated` 不关面板，过了宽限期正常收起。
- 子层窗口：输入框内容区 ≥ 行高 × 1.2；**全量审计**窗口里每个显示文字的控件
  （需要高度 > 实际高度即判失败）；窗口高度不超过屏幕工作区。

---

## v3.9.9 — 数据与备份都搬到软件旁边 · 加密导出可带走全部字段

### 变更：所有用户数据放进软件目录

数据目录从 `%LocalAppData%\InputPlus` 改成 **exe 同级的 `InputPlus Data`**。
这样整个文件夹拷到 U 盘或另一台机器，软件和全部配置一起搬走，
不用再去 `%LocalAppData%` 里翻。

- **自动迁移**：第一次启动时把老位置的数据搬过来（设置、`vault.json`、
  `vault.cache`、图标）。**只拷不删**，老目录原样保留，出问题还能退回。
- 迁移只拷用户数据：`logs`、`backups`、`*.tmp`、`selftest*` 一律跳过 ——
  诊断垃圾不该跟着搬家，备份由备份目录单独处理。
- 目标已有 `settings.json` 时**一个文件都不动**，绝不拿旧数据盖掉用户刚改的配置。
- 装到 `Program Files` 这类不可写位置时自动回落到 `%LocalAppData%\InputPlus`，
  并在「同步与备份」页明确标出（不静默换地方）。
- 判断"能不能写"用的是**真写一个文件再删**，不是 `CreateDirectory` ——
  后者在 Program Files 下会被 UAC 虚拟化骗过去。

### 变更：备份目录改名 `InputPlus Back`

- 老目录 `InputPlus 备份` 里的备份会在启动时搬到新目录（同名文件不覆盖）。
- 更早版本放在数据目录 `backups` 下的 `.clpbak` 也会一并搬过来。
- 搬空的源目录顺手删掉，不留一堆空文件夹。

### 变更：导出默认加密，勾了就带走全部字段

- 导出新增「加密导出」开关，**默认打开**：用备份密码加密（AES-256-GCM），
  **勾了哪组就导出那组的全部字段** —— 包括 WebDAV 密码、备份密码、翻译密钥。
  换台机器导入时输入同一个密码，配置原样回来。
- 关掉开关才是明文导出：那种文件"可以直接发给别人"，
  所以仍然剔除网盘密码与备份密码（这条限制只对明文生效）。
- 导入自动识别加密/明文；加密的会问一次密码，密码不对报"密码问题"
  而不是"文件坏了"（否则用户会去怀疑文件）。
- 隐私组的角标从「隐私 · 默认不导出」改成「隐私 · 默认不勾」——
  勾了就是全量导出，不再有"勾了也拿不到"的暗规则。

### 变更：本地加密状态可见、明文副本自动清理

- 「同步与备份」页新增**用户数据目录**一栏，显示实际路径 + 数据在哪，
  以及加密状态（算法 / 密钥来源 / 是否已解锁）。
- 启动时自动清理设置文件旁边的**明文副本**（`.bak` / `.broken` / `.tmp`）。
  `.bak` 是"上次保存前的副本"，加密启用前写下的那份就是明文，
  和正牌设置长得一模一样 —— 用户拷走文件夹时根本不会注意。
  密文副本保留（那是有效的回退点），非 JSON 文件不碰。

### 自检

**1582 通过 / 0 失败**（v3.9.8 是 1549，本次 +33）：

- 目录约定：数据目录名、备份目录名、老备份目录名仍有记录；
  数据目录确实在软件旁边（环境变量覆盖或回落时跳过而不是假失败）。
- 迁移行为 10 条：带上设置/加密元数据/密钥缓存/图标，不拷 logs、backups、
  `*.tmp`、`selftest*`；文件计数对得上；目标已有文件绝不被覆盖。
- 加密导出 13 条：明文模式仍剔除密码（老行为不退）；加密模式带上
  网盘密码、备份密码、翻译密钥；落盘是密文；用密码能读回来并恢复
  地址/网盘密码/备份密码；错密码与空密码都被判为"密码问题"。
- 明文副本清理 4 条：只删明文、密文保留、非 JSON 保留、计数正确。

---

## v3.9.8 — 修好「备注不显示」与「底部两个按钮看不到」

### 修复

- **「自定义按键」填了备注，键帽上还是显示「自定义」。** ★
  根因不在备注的保存，而在**键帽选文字的优先级**：键帽默认优先用动作的
  `ShortTitle`（长标题塞不进 26px 宽的键帽），而 `customKey` 的短名正是「自定义」。
  有一批动作是"自己算好键帽文字"的，必须排除在短名之外 —— 名单里原本只有
  `winBind / webPage / openFolder / openFile / typeText`，**漏了 `customKey`**，
  于是备注算出来了又被短名盖掉。

  现在把这条规则抽成纯函数 `KeycapTitleOf(actionId, 算好的文字, 短名)`，
  `customKey` 已加进"自己算"的名单；备注为空时照常回退到应用名 →「自定义」。

- **「清除绑定」「测试一下」两个按钮永远看不到。** ★
  编辑卡片原来是 5 行：标题(Auto) / 功能选择区(Auto) / 已绑定标题(Auto) /
  列表(*) / 按钮(Auto)。「自定义按键」面板一展开（键 + 应用 + 两个开关 +
  等待 + 备注 + 提示）就把第 2 行的 Auto 高度撑到超过整张卡片，
  后面的行被推出可视区。

  关键在于**溢出的是 Grid 行、不是滚动内容** —— 卡片没有滚动条，
  所以"怎么滚都看不到"，而不是"要滚一下才看到"。

  现在改成 3 行：标题(Auto) / 中间整块 `ScrollViewer`(*) / 按钮(Auto)。
  按钮钉在卡片最下方，中间内容再多也是它自己滚。

### 自检

1549 通过 / 0 失败（v3.9.7 是 1536，本次 +13）：

- **键帽文字选择规则** 7 条：`customKey` 用备注、没备注用应用名、
  都没有才回退「自定义」；普通动作仍用短名；直达链接用域名；输入文本用文字开头；
  没有短名时原样返回。
- **底部按钮布局** 6 条：在 640×360 / 900×420 / 1280×700 三种尺寸下，
  切到内容最高的「自定义按键」面板后，按钮仍被排版出来（宽高非 0），
  且底边不超出视图高度。

---

## v3.9.7 — 「自定义按键」支持备注，键帽上显示备注名

### 新增

- 「自定义按键」面板加了**备注**。填了之后，键帽和「本层已绑定」列表显示的就是
  备注里的名字（比如填「微信」，键帽上就是「微信」），而不是进程名
  `Weixin` 或动作名「发送按键到应用」。
- 不填备注时按原样回退：应用名（去掉 .exe）→ 「自定义」。
- 备注存在绑定本身上，**改「发什么键 / 绑哪个程序」不会把名字冲掉** ——
  这和「直达链接」那三类的备注是同一套机制。

### 自检

1536 通过 / 0 失败（v3.9.6 是 1533，本次 +3）：备注两边空格会被去掉、
只有空白的备注当没填、备注不写进动作参数（改参数不冲掉名字）。

---

## v3.9.6 — 「自定义按键」升级成分类 · 云端目录改名 · 修好选中后的视图闪空

### 变更

- **「自定义按键」从按钮移进「分类」下拉，成为一个完整分类。** ★
  以前它是编辑区顶部一个孤零零的按钮，点下去还会把整个键盘视图切走（见下面的修复）。
  现在它和「直达链接」「窗口绑定」一样是个分类，选中后右侧换成专用面板：

  | 面板项 | 作用 |
  | --- | --- |
  | 要发送的键 | 捕获一个键（支持 Ctrl / Shift / Alt / Win 组合），按键时把它发出去 |
  | 绑定应用 | 目标程序，可点「浏览…」挑 exe |
  | 以管理员身份启动 | 需要拉起程序时走 `runas`（会弹一次 UAC）；程序已在跑时不受影响 |
  | 把应用主窗口切到前台 | 默认关。关：不动它的窗口，按键直接交给系统（应用把它注册成全局热键时后台也能收到）；开：先切前台再发键 |
  | 启动后等多久再发键 | 默认 900 毫秒。窗口出现不代表能收键盘，大型软件要调大，小工具可调小 |

  面板里还会实时显示路径是否存在、进程名是什么，以及"按下这个键会发生什么"的一句话总结。

- **新增能力：按键前先确认应用在不在运行。** ★
  按下时按**exe 文件名**查进程（不按全路径 —— 同一个程序可能从快捷方式、
  更新后的新目录启动），然后：
  - **在运行** → 不重复启动，直接发键；
  - **没在运行** → 先启动（可选管理员），**轮询等主窗口出现**（最多 6 秒，
    不是死等固定时长），再按配置等一拍，然后发键；
  - 启动失败 / 等不到窗口 → 明确提示，而不是静默什么都不做。

  行为按 QuickSearch 的快捷键引擎对齐（`bind_app` / `app_admin` /
  `app_launch_delay` / `app_bring_front` 那一套）：
  - 启动走 `ShellExecute`（`.lnk`、商店应用别名都能用），提权加 `runas`；
  - 等窗口用**轮询**而不是固定 sleep；
  - 「切到前台」默认关闭 —— QuickSearch 的 `app_bring_front` 也是默认 false，
    理由是"应用在后台就別去动它的窗口"；
  - 抢前台时用 `AttachThreadInput` 兜底（Windows 有前台锁定，直接
    `SetForegroundWindow` 常被拒）；
  - 启动后额外等 900ms 可调，对应 QuickSearch 的 `app_launch_delay`。

### 修复

- **点「自定义按键」后整个视图闪一下空白，看起来像所有绑定都被清空了。** ★★
  旧按钮捕获完会顺手改掉两个**视图状态**：`_layer`（层内修饰键）和 `_selectedKey`。
  一旦捕获到带修饰键的组合（比如 Ctrl+Shift+K），`_layer` 就变成 `Ctrl|Shift`，
  键盘上每个键算出的 combo 都成了 `ctrl_shift_xx`，一个都查不到 ——
  于是整块键盘在那一瞬间全是"未绑定"，右侧功能面板也回到"无"。

  现在这个键只是**参数**（要发送的键），捕获它完全不碰 `_layer` / `_selectedKey` /
  其它层，视图一次都不重绘状态。数据也从来没丢过，只是视图跑到了空的修饰子层上。

  顺带修掉一个相关隐患：切换层时没有复位 `_layer`（上一版已修），
  两个问题叠在一起才显得像"整份配置被清了"。

- **云端备份目录名不对。** ★
  原来用的是改名前的 `InputPlus`。现在统一成 `InputPlus` ——
  和可执行文件名、备份扩展名 `.keyboardenhance` 保持一致，也不含空格和中文
  （显示名是「Input Plus / Input Plus」，当目录名既不好打也不好排在网盘里）。

  老配置里若存着「根地址 + 旧子目录」，仍然会被正确还原成纯根地址，不会多套一层。
  老用户网盘里的 `InputPlus/` 目录不会被自动删除或搬动 —— 需要的话手工把里面的
  备份挪到新目录即可。

### 自检

1533 通过 / 0 失败（v3.9.5 是 1491，本次 +42）。新增断言：

- 参数编解码往返、空/坏 JSON 不炸、手填纯键名兼容、进程名从文件名推导；
- 组合键解析（`ctrl+shift+k` 与 `caps_ctrl_shift_k` 两种写法都认）；
- 执行流程四种情况：没在跑→先启动再发、已在跑→不重复启动、启动失败→不发键、
  启动成功但等不到窗口→不发键并说明；
- 动作表里 `customKey` 归在「自定义按键」且该分类只有它一个；
- 云端子目录名是 `InputPlus`、不含空格，新老子目录都能从配置里剥掉。

---

## v3.9.5 — 点选「点了确定不了」· WebDAV 自动建目录 · 自定义按键把界面弄空

### 修复

- **窗口点选：高亮正常，但左键确定不了、右键也取消不了。** ★★
  两个独立原因叠在一起：

  1. **选中结果被自己抹掉。** 旧代码是
     `PickedWindow = target; Cancel();`，而 `Cancel()` 里有一句
     `PickedWindow = IntPtr.Zero` —— 点下去的一瞬间就把刚选好的句柄清成了 0。
     调用方拿到的永远是"取消"。现在选中和取消都走同一个 `Finish(picked)`，
     不会再互相踩。**这一条解释了"窗口明明已经选中，点确定却怎么都确定不了"。**
  2. **鼠标事件根本没收到。** 原来靠 `WH_MOUSE_LL` 低级钩子判定点击/右键。
     钩子在两种情况下会失效：目标窗口的完整性级别更高时（UIPI 限制，
     例如对方以管理员身份运行），以及 UI 线程忙到超过 `LowLevelHooksTimeout`
     时会被系统静默摘掉。表现就是"高亮还在（轮询在跑）、按键却毫无反应"。

     现在改成**轮询 `GetAsyncKeyState`**：查的是物理按键状态，
     不经过任何投递链路，不受 UIPI 与钩子超时影响。20ms 一轮，
     在**按下沿**判定（快速点击也不会漏），延迟人手感觉不到。
     Esc 另留一个键盘钩子，唯一目的是把它吞掉、不漏到底下的程序。

- **同步与备份：填完服务器地址后「测连接」报"地址或目录不存在"。** ★
  界面上写着"子目录会自动创建"，但旧实现只有**上传**时才 MKCOL，
  测连接直接 PROPFIND → 目录还不存在 → 404。
  现在探测先列目录，遇到 404/409 就先 `MKCOL` 建出来再列一次，
  并明确告诉用户"已自动创建目录 InputPlus/"。
  新增 `WebDavStatusException` 携带状态码，靠类型判断而不是解析错误文本。
  恢复对话框的目录列表也走同一条"没有就建"的路径。

- **按键映射：点「自定义按键…」之后，所有层的绑定看起来全空了。** ★★
  这不是数据丢失，是视图卡住：
  `_layer`（层内修饰键）被设成捕获到的 Ctrl+Shift 之后，
  键盘上每个键算出来的 combo 都变成 `ctrl_shift_xx`，一个都查不到；
  而切层时**没有复位 `_layer`**，于是每一层都停在这个空的修饰子层上。
  更糟的是顶部提示的 `switch` 只认单个修饰键，Ctrl+Shift 落到空串，
  界面连"你现在看的是修饰子层"都不说 —— 只显示"0 个绑定"。

  现在：切层复位修饰键；提示改用 `ModifierText` 支持组合修饰键，
  并直接写明"点上方的「直接按」回到普通键"；捕获后子层按钮的选中态也跟着走。

- **「自定义按键…」旁边那个「Caps + Q」键帽去掉了。** 下面键盘图上已经把
  当前键高亮出来了，再摆一行纯属重复。

- **顺手修掉一处空转循环**：`SelectKey` 里有一条 `foreach` 被误留成了下一条
  `foreach` 的外层，导致 N×N 次无效遍历。

### 自检

1491 通过 / 0 失败（v3.9.4 是 1484，本次 +7）。新增断言：

- 点选后结果不为空（没被取消逻辑抹掉）、结果不是本进程窗口、遮罩已关闭；
- 404 / 409 判定为「目录不存在」，401 / 403 不算。

另外用本地 WebDAV stub 跑了一遍 `--webdav-test` 全链路（**11 项全通**），
首次请求的目标目录确实不存在，探测时自动 `MKCOL` 建好：
`连接成功，已自动创建目录 InputPlus/`。

---

## v3.9.4 — 窗口点选修好（微信等自绘窗口 · Esc 可退出）· 管理员启动选项更完整

### 修复

- **点选窗口时选不中微信这类自绘窗口。** ★
  旧实现只有一条路：从桌面 Z 序顶端沿 `GW_HWNDNEXT` 往下扫，用**窗口矩形**
  判断鼠标是否落在里面。矩形这条路会被三件事带偏：
  DWM 给窗口加的隐形边框、DPI 虚拟化、以及自绘 UI 自己的窗口结构
  （微信这类程序的可见区域和 `GetWindowRect` 对不上）。

  现在改成两段式，先用最准的：

  1. `WindowFromPoint` → `GetAncestor(GA_ROOT)`：按系统自己的命中测试判断
     "这一点属于哪个窗口"，Z 序、分层窗口 alpha、自绘区域都由系统算，
     不用我们比矩形；点到微信的聊天列表时也会被提到整个微信窗口。
  2. 上面拿不到可接受结果时，才退回原来的 Z 序矩形扫描兜底。

  顺带把"遮罩自己会不会被选中"变成了两道独立防线：
  `WindowFromPoint` 本来就跳过 `WS_EX_TRANSPARENT` 的遮罩；
  就算某个驱动没跳，`IsAcceptable` 也会因为"本进程"拒掉它。

- **点选时按 Esc 退不出去。** ★
  遮罩带 `WS_EX_NOACTIVATE`（不能抢焦点，否则点选时会把用户正在用的窗口
  顶到后面），所以它**收不到 WPF 的键盘事件** —— 原来挂的 `PreviewKeyDown`
  永远不会触发。现在改用全局键盘钩子（`WH_KEYBOARD_LL`）接 Esc，
  按下和抬起都吞掉：按下要吞是避免 Esc 漏到底下正在用的程序
  （编辑器退出输入模式、浏览器停止加载），抬起也吞是避免留下孤儿 keyup。

- **接了扩展屏时，副屏上的窗口点不到。** 遮罩原来用 `WindowState=Maximized`，
  只覆盖主显示器。现在按 `SystemParameters.VirtualScreen*` 显式铺满整个虚拟屏幕
  （副屏在主屏左侧时 `Left` 是负数，提示卡的位置也跟着做了偏移修正）。

- **点选器顶部提示重复显示。** XAML 里写了两块一模一样的卡片，
  文字还不一致（一块「左键选中 · 右键或 Esc 取消」，一块「按 Esc 取消」），
  叠在一起像重影。已合并成一块。

- **托盘溢出窗口会被当成可绑目标。** 补上 `NotifyIconOverflowWindow`（Win10）、
  `TopLevelWindowForOverflowXamlIsland` / `SystemTray_Main`（Win11），
  避免绑到托盘弹窗上。

### 变更

- **「以管理员身份启动」这个选项做得更完整了。**
  原来只有一个开关，而且保存后**强制重启程序**（还可能突然弹 UAC）。
  现在：

  - 标题改成「以管理员身份启动」，开关旁边直接说明代价；
  - 新增状态行，把「现在实际是什么权限」和「下次启动会用哪种权限」分开显示，
    两者不一致时出现 **「立即重启以生效」** 按钮 ——
    以前改完开关其实要等下次启动，中间一直以为功能坏了；
  - 不再强制重启，改为问一句"现在就重启吗"；
  - 目标权限是管理员而当前不是时，重启会先走 `runas` 提权再退出，
    不会出现"重启一次还是普通权限"的假生效；
  - 同时开着「开机自动启动」时，直接提示"登录时会弹一次 UAC"，
    并说明关掉自启就不会弹。

### 自检

1483 通过 / 0 失败（v3.9.3 是 1470，本次 +13）。新增断言：

- 遮罩铺满整个虚拟屏幕（含副屏）、初始未选中任何窗口；
- `NotifyIconOverflowWindow` / `TopLevelWindowForOverflowXamlIsland` /
  `SystemTray_Main` 被识别为壳窗口；
- 微信主窗口类名 `WeChatMainWndForPC` **不**被误判成壳窗口；
- Esc 的按下 / 抬起 / Alt+Esc / 系统抬起都被接住，其它键和鼠标消息不拦；
- 取消后选中结果为空；遮罩自己永远不可被选中。

---

## v3.9.3 — 亮度补「回读确认 + 重试」· 提示跟上手速 · 「系统」改名「智能直达」

### 修复

- **亮度 + / 亮度 − 调不动。** ★
  上一版已经接上了 DDC/CI，但只做到"把命令发出去"就报成功 ——
  这正是最容易骗过自己的一步：`SetVCPFeature` 返回 TRUE 只代表命令交给了驱动，
  显示器固件完全可能把这条命令**直接丢掉**（I²C 忙、两条命令间隔太密、
  显示器刚从休眠醒来）。程序以为成功、提示也打了"屏幕亮度 25%"，
  屏幕却纹丝不动。

  现在每次写完都**回读确认**：值真的变了才算数，没变就重写（最多 3 次）；
  3 次都没变则认为这条链路不通，重建物理显示器句柄后再试一轮
  （显示器休眠/唤醒、切输入源、拔插线缆都会让旧句柄失效）。
  参考了 Twinkle Tray 的做法：按 VCP 码节流、写完必验。

- **探测失败不再永久缓存。** 程序随开机自启时显示器常常还没初始化完，
  一次探测失败就会把"不支持"钉死整个会话 —— 用户看到的就是"亮度功能压根没做"。
  现在失败结论只保留 5 秒，之后自动重探，睡眠唤醒 / 重新插线后能自己恢复。

- **调不动的提示改成能照着做。** 原来只有一句"这台设备不支持"，
  用户没法判断是设置没开、线材不通还是程序坏了。现在按实际情况分三种回答：
  没找到可调亮度的屏 / 找到了屏但没响应（提示 HDMI 转接器、KVM、扩展坞不透传 DDC）/
  命令被丢（让用户把日志里 `[亮度]` 那几行发出来）。

- **显示器名字在日志里是乱码。** `PHYSICAL_MONITOR.szPhysicalMonitorDescription`
  是 128 个 wchar 的定长字段，带长度的 `PtrToStringUni` 不会在 `\0` 处停下，
  会把字段后面的堆垃圾一起读进来（日志里出现「Generic PnP Monitor 紈ጲ翽…」）。
  改为按长度读再手工截到第一个 `\0`。

- **提示跟不上按键速度。** ★
  旧实现每条消息都新建一个窗口：创建窗口 + 解析 XAML + Show + UpdateLayout
  约 30~80ms，连按十下就在界面线程堆十条，后面的要等前面的播完才轮到，
  最后显示的其实是十几秒前的旧消息。
  现在只有**一条**窗口反复复用（内容直接替换、计时器重置），
  并且消息进"单槽位"：不管连按多少下，槽里永远只留最新一条，
  调度只安排一次，中间过时的自动作废。提示因此和按键同步，新的立刻覆盖旧的。

### 变更

- **「系统」分类改名为「智能直达」，并且只留一个动作。**
  原来这一类下面并列着「打开网址」「运行程序」「直达链接」，
  但前两个都要预先填死网址/程序，和「直达链接」分类里预填的
  直达网址 / 直达文件夹 / 直达文件**语义完全重复** ——
  两个地方都能填网址，用户只会纠结"我该在哪个分类里填"。

  现在分工清楚：
  - 预填目标 → 「直达链接」分类（有专用面板、能写备注、能显示在键帽上）
  - 选中什么就开什么 → 「智能直达」分类（一个动作就够，不用配置）

  旧动作没有删除，只标记为隐藏：老配置里绑了它们的按键仍然能正常工作，
  不会变成"未知动作按下去毫无反应"。界面上不再出现。

---

## v3.9.2 — 修好音量加/减 · 亮度支持外接屏（DDC/CI）

### 修复

- **音量 + / 音量 − 按了没反应。** ★
  旧实现是 `SendInput` 模拟 `VK_VOLUME_UP` / `VK_VOLUME_DOWN`，
  把"改音量"这件事交给系统 shell 分发。这条路上断点很多：
  键盘过滤驱动、安全软件、远程桌面会话、前台程序抢先处理媒体键，
  任何一个环节吞掉注入事件，结果就是**完全没反应**，而且拿不到当前音量。

  现在改为直接调用 Core Audio（`IAudioEndpointVolume`）：
  - 一次调用直达音频引擎，成功与否当场可知；
  - 能读到真实音量 → 按 5% 一步调，并提示「音量 65%」；
  - 静音状态直接读写，静音键也不再依赖系统行为；
  - 步进可用参数覆盖（例如参数填 `10`）。

- **亮度 + / 亮度 − 在台式机外接屏上不生效。** ★
  旧实现只走 WMI 的 `WmiMonitorBrightnessMethods` —— 这条接口只有笔记本内置屏
  （和少数驱动完整的外接屏）才有，普通台式机显示器**从来就不支持**，
  所以按下去必然没反应。

  现在两条通道自动探测：
  - **WMI**：笔记本内置屏，快（30~80ms）且不闪；
  - **DDC/CI**（`dxva2.dll`，VCP `0x10`）：直接通过显示线缆跟显示器固件对话，
    覆盖绝大多数 2010 年后的外接显示器。
    不同屏的量程不同（0~100 / 0~255 / 0~1000），按各自 `max` 换算，不硬当百分比。

  两条都不通时明确提示"这台显示器不支持"，而不是静默失败。

### 新增

- **`--hwtest` 硬件自检开关。**
  `InputPlus.exe --hwtest` 会真的调一次音量和亮度、打印每一步结果、再还原原值
  （测音量前自动静音，不会突然出声）。用来区分"代码没生效"和"这台设备不支持"：
  ```
  通道：DDC/CI（外接屏）
  当前亮度：15%
  写入 25% …… 成功
  回读：25%
  ```
  结果同时写入 `%LocalAppData%\InputPlus\hwtest.txt`。

### 自检

- 1456 通过 / 0 失败（v3.9.1 是 1417，本次 +39）。
- 新增断言：音量夹取边界、0~1 浮点→百分比（含 `0.6499999 → 65%` 的四舍五入）、
  三种亮度量程的双向换算与往返误差、动作表归位，
  以及**一次真实的音量写入-回读-还原**（先静音，测完恢复原值与静音状态）。

---

## v3.9.1 — 「直达链接」改成选中即开 · 新增「直达文件」· 三个直达能力归位

### 修正

- **上一版把「直达链接」做成了"先填地址再打开"，方向错了。** ★
  真正要的是：在任何程序里用鼠标选中一段文字，按下按键后**自动判断这一段是什么**
  再决定怎么打开 —— 不用提前填任何东西。本次补上，并且把两个不同的能力分清楚：
  - **智能直达**（系统分类）：目标来自当前选区，按下才知道；
  - **预填直达**（直达链接分类）：目标写在设置里，按键就开。

  两者不能合并成一个动作：一个需要读选区，一个需要长期维护地址，
  混在一起会让界面既多出无用的输入框，又让人搞不清"到底打开哪个"。

### 新增

- **系统 → 直达链接（智能识别）**
  在任意软件里选中一段文字，按这个键：
  - 是**网址** → 默认浏览器打开；
  - 是**文件夹** → 资源管理器打开该目录；
  - 是**文件** → 用系统默认程序打开（和双击一样）。

  识别规则按"歧义最小"排序：`file:///` 先转本地路径 → 带协议的网址 →
  盘符 / UNC / `%ENV%` / `~` / `shell:` 路径 → 真实存在的相对路径 → 裸域名。
  支持各种粘贴来源的脏数据：成对引号（`"…"`、`「…」`）、正斜杠、尾部句号逗号。
  **不猜**：选中普通句子、多行文字、`readme.md` 这类"看着像域名其实是文件名"的内容，
  会明确提示"既不是网址，也不是文件夹或文件路径"，绝不擅自打开浏览器。

  它被放进「系统」分类，和「打开网址」「运行程序」并列 ——
  三者都是"给一个目标就打开"，区别只在目标从哪来（预填 / 选区）。

- **直达链接 → 直达文件**
  预先填好一个文件路径，按对应按键就用**系统默认程序**打开它。
  可以点「浏览…」挑文件，也可以手填（支持 `%USERPROFILE%`、`~`、正斜杠、引号包裹）；
  路径不存在时面板会立刻提示，按下去也会明确说"文件不存在"，不会静默失败。
  键帽上显示备注或文件名，不用记整条路径。

  至此「直达链接」分类下有三种类型：直达网址 / 直达文件夹 / 直达文件。

### 其他

- 取词复用已有的多通道方案（UIA → WM_COPY → SendInput → 线程级注入 → Ctrl+Insert），
  取完会把剪贴板原样还原；程序化取词被拦时退化为"请按一下 Ctrl+C"，拿到内容立刻打开。
- 帮助页、动作说明、键帽标签同步更新；自检新增 55 条断言（智能识别 30 条 + 直达文件与动作归位 25 条）。

---

## v3.9.0 — 直达链接（网址 / 文件夹）· 修好「右 Alt 当触发键」· 图标统一

### 修复

- **右 Alt / 右 Ctrl / 右 Win 当触发键时，层里的绑定全都不生效。** ★
  按住这类键超过约 500ms 后，Windows 开始发**自动重复**的按键事件，
  每个事件都会把它记成"按住的修饰键"；于是层内按 Q 拼出来的是
  `caps_lalt_q`，而用户绑的是 `caps_q` —— 查不到绑定，按键就原样放行了。
  表现正是"按了右 Alt 再按层里的键，一点反应都没有，还是按键原功能"，
  而且**按得越久越必然出现**（自动重复一定已经开始），
  所以看起来像"时灵时不灵"。

  修法有两道：
  - 触发键自己**永远不参与**修饰键状态记录（按住期间的所有事件都跳过）；
  - 自动重复的 down 事件顺手把该键的修饰键标记清零（兜底）。

  同时把修饰键的键码判定改成**左右专用码与通用码互认**：
  有的键盘/驱动/远程桌面只发 `0x12`（通用 Alt），配置里写的却是 `0xA5`（右 Alt），
  以前这种环境里触发键根本按不出来；现在按下和抬起都认。
  自检新增 11 条断言，其中 3 条在旧代码上会直接失败。

- **触发键列表不刷新，「短按动作」永远显示改之前的内容。**
  把短按改成「保留按键原功能」后，列表上还写着"无" ——
  因为列表项绑的是 `TriggerKey` 的只读属性，改完没有重画。
  现在改完立刻刷新；短按动作的名字也改成从**动作表**取，
  新增动作自动有中文名，不再靠一个只有四个分支的 switch。

### 新增

- **「直达链接」分类**：按键映射页的「分类」里多了一项，选中后先选类型：
  - **直达网址**：填网址，按这个键用默认浏览器打开（不带 `http` 会自动补全）；
  - **直达文件夹**：填路径，按这个键在资源管理器里打开；也可以点「浏览…」直接挑。
    支持 `%USERPROFILE%\Desktop`、`~\Downloads`、`shell:Downloads` 这几种写法，
    路径不存在时**明确提示**"文件夹不存在"，不是按了没反应。
  - 两者都可以加**备注**，备注会显示在键帽上；不写备注时，网址显示域名、
    文件夹显示文件夹名（`D://Work//2026//项目文档` → `项目文档`）。
  - 原来的「直达网页」分类与动作合并进这一类，老绑定照常工作。

- **界面图标与应用图标统一**：侧栏品牌区、关于页、首次引导页
  以前用的是 Segoe 图标字体里的键盘字形，跟 exe 上的图标完全是两回事。
  现在三处都用同一张 `Assets/app.png`。

### 验证

- 自检 **1360 项全过、0 失败**（v3.8.0 是 1331）
- 新增断言：右 Alt 触发 + 自动重复 + 层内按键命中、通用 Alt 码互认、
  右 Ctrl 同样通过、`openFolder` 打开与路径展开（引号 / 正斜杠 / 尾部反斜杠 /
  `shell:` / `~`）、文件夹键帽标签
- 深色 + 浅色离屏渲染 23 张图全部通过

---

## v3.8.0 — 备份体系重做：强制加密 · 覆盖/合并恢复 · 自动备份

### 修复

- **自检会把字打到你的前台窗口里。** `--selftest` / `--render` 里有几处会走
  真实的 `SendInput`（输入文本用例发 `new string('a', 5000)`、宏用例真播一遍
  "hi"、注入用例发 Esc），跑一次自检屏幕上就刷出两千个 `a` 再加一句 `hi`。
  现在 `InputSender` 增加**干跑开关**，测试类模式在最外层统一打开 ——
  注入只有这一个出口，关掉出口就不可能漏，以后新增测试也不会重犯。

### 新增

- **备份文件后缀改为 `.keyboardenhance`**，名字形如
  `InputPlus(2026-10-21 22-30-00).keyboardenhance`；旧的 `.clpbak` 仍然能读、能恢复。
- **本地备份放在软件旁边**：exe 同级新建 `InputPlus 备份/`；
  装到 Program Files 这类不可写的位置时自动回落到数据目录并在界面上说明。
- **保留策略**：默认只留最近 **10** 份，并清掉 **7** 天前的；
  本地与云端用同一套规则，且**永远保留最新一份**（不会因为超期把唯一备份删光）。
- **自动备份**：可设间隔（5 分钟 ~ 24 小时），配置没变化就跳过，
  配了网盘时一并上传。与「启动时同步」「退出时同步」三个开关互不干扰，可以同时开。
- **恢复对话框（从备份恢复…）**：先拉取云端清单（或切到本地备份），
  列出每份的时间 / 文件名 / 大小 / 是否加密，选中后再选：
  - **合并恢复**（推荐）：按 Combo / Id / Key / Slot 对齐，同项以备份为准，
    本地独有的保留；全局设置、网盘密码、备份密码一律不动；
  - **覆盖恢复**：整份替换，恢复前自动另存当前配置。
  - 两种方式都**不会**动本机的网盘地址 / 密码 / 备份密码 ——
    否则一份来自别人机器的备份会把你的同步目标换成别人的网盘。
  密码不对时会请你输入**生成这份备份时用的密码**（改过密码的老备份也能恢复）。
- **备份一律加密**：没设备份密码时直接拒绝备份并说明原因，
  不再有"没密码就明文传网盘"的退路。
- **备份页新增**「打开备份目录」「打开配置目录」「删除选中」，
  以及本地备份数量 / 占用 / 最近一份的一行概况。

### 导出脱敏

- 导出仍是明文（方便发给别人导入），但 **WebDAV 密码、备份密码永远不导出** ——
  即使勾了「同步与备份设置」也只带地址和用户名；界面上用红字写清这一点，
  隐私分组保留红色「隐私 · 默认不导出」标记。

---

## v3.7.0 — 宏页重做：录制过程实时可见

### 改进

- **版面重新分配。** 宏列表只是"选一个"，却被给到了 `*`（占了大半屏），
  右侧录制与步骤编辑被挤成固定的 420 一小条，长宏的步骤列表还只有 240 高。
  现在列表固定 **300**，其余全部给右侧；步骤列表随窗口拉伸，
  1080 宽下能一屏看到 12 步而不是 5 步。
- **录制过程实时可见（核心改动）。**
  `MacroRecorder` 新增 `Recorded` 事件（在钩子线程上抛出），每录到一个键
  就立刻通知界面；界面把事件转到 UI 线程后在**实时列表**里追加一行：
  `0.13s  A 按下`、`等待 130 ms`、`0.19s  A 抬起`。
  间隔超过 15ms 会当场插一行"等待"，和最终生成的宏完全一致 —— 所见即所得。
- **录制时整块右侧变成「录制监视器」。** 步骤卡片会让位（录制时看旧步骤没意义，
  改步骤还会让人分不清"屏幕上的"和"正在录的"），实时列表吃满高度并自动滚到底。
- **屏幕上多一条录制悬浮条。** 录制时用户通常切到别的程序里操作，
  主窗口的实时列表这时根本看不见。现在屏幕顶部中央会浮一条
  `● 录制中 0:03.4 · 14 个事件 · 最后 A`（点击穿透、不进 Alt+Tab），
  主窗口回到前台时自动收起。
- **状态可见。** 红点呼吸闪烁 + `● 录制中` 徽标 + 按钮变红成为「停止并保存」，
  + 每 100ms 刷新 `已录时长 · 事件数`，一眼能确认"我还在录"。
- **取消录制。** 录错了不用先停止再删宏，直接「取消录制」丢掉这次。
- **一个键都没按就停止 → 不生成空宏**，只提示"这次没有录到按键"。
- **步骤可以上下移动**（选中步骤后点 ↑ / ↓），录错顺序不用删掉重录。
- **测试播放时高亮当前步骤**（左侧亮条 + 加粗 + 自动滚动），
  状态栏显示"第 3 / 12 步"—— 以前只有"播放中"三个字，看不出播到哪。
- 空列表、无步骤都有明确的空状态提示；进入宏页自动选中第一个宏，
  不再是一片空白让人以为页面坏了。

### 修复

- **焦点陷阱**：点完「开始录制」后焦点还留在按钮上，用户接着敲空格
  就会把录制停掉（Button 被聚焦时空格 = 点击）。现在录制开始/结束后焦点
  都落在页面本身，按钮不再吃键盘。
- **录制时「测试播放」会把自己的按键录进去**，而且"新建/删除"会把编辑对象换掉。
  录制期间左侧操作区整体锁住（列表用 `IsHitTestVisible` 而不是 `IsEnabled` ——
  禁用态会把深色主题的列表刷成系统灰白底）。

### 验证

- 内置自检 **1302 项全过、0 失败**（新增 19 项，覆盖：录制器逐键抛事件、
  事件带正确键码/方向/时间戳、快照可还原、取消后不再抛、
  引擎把每个按键喂给录制器且录制期间挂起、实时行=按键+必要等待、
  录制态与空闲态的界面切换、悬浮条显示/刷新/关闭）。
- 离屏渲染深色与浅色两套主题：`macros.png`（空闲）与
  `macros-recording.png`（录制中）均无布局错乱。

---

## v3.6.0 — 输入文本可以起备注、系统功能分类、本地数据加密、按键测试页

### 修复

- **输入文本会丢字符（邮箱输不全）。**
  `InputSender.KeyInput` 在 Unicode 模式下也调用了 `IsExtendedKey(vk)`，
  可那时 `vk` 参数其实是**字符码**而不是虚拟键码，两者值域完全重叠：
  `'.'`(0x2E) 撞上 Delete、`'o'`(0x6F) 撞上小键盘 `/`、`','`(0x2C) 撞上 PrintScreen……
  于是这些字符被打上 `KEYEVENTF_EXTENDEDKEY`，目标程序收到的就不是原字符。
  实测 `someone@qq.com` 会变成 `smene@qqcm` —— 正是"少了一个点和少了 o"。
  现在 Unicode 模式一律不加扩展键标志，并新增覆盖全部可打印 ASCII 的自检。
- **自定义按键绑不上已有的组合键。**
  过去的键**全都是"触发键 + 某键"**（默认 CapsLock + J），而 CapsLock
  不是修饰键，捕获窗口会把它当成目标键立刻定格成 `capslock` ——
  于是按 Caps+J 永远录不到 J。
  现在捕获窗口知道当前配置的触发键，把它们只当"组合前缀"：
  按住前缀再按目标键即可录成目标键；单独按一下前缀仍可绑它自己。
  另外，如果这个键已有绑定，界面会明确写出"原来绑的是 X，选新功能就会改绑"。
- **输入长文本会被截断。** 一次 `SendInput` 投递几百个 INPUT 时，
  慢程序（Electron / 远程桌面 / 老式编辑框）消化不完，后半截被丢掉。
  改为每批 32 字符、批次间让出 6ms，并保证不把 emoji 的代理对劈在两批之间。

### 新增

- **「输入文本」可以起备注名。** 一段长文本（比如邮箱、地址）
  可以填个短名字，键帽和「本层已绑定」列表都显示这个名字；
  不填备注则显示文字开头几个字。
- **「系统功能」动作分类。** 把原来散在「系统」里的媒体控制搬出来，
  并补齐：播放 / 暂停、上一曲、下一曲、停止、音量 ±、静音、
  打开计算器、亮度 ±、文件资源管理器、任务管理器、锁屏、截图。
  亮度走 WMI，设备不支持时明确提示（而不是按了没反应）。
- **本地数据加密。** 一旦在「同步与备份」里设了备份密码，
  `settings.json` 立刻转成 **AES-256-GCM 密文**——设置、宏、
  按键绑定、窗口绑定、搜索记录、常用邮箱全部不再以明文落盘。
  密钥由密码经 PBKDF2-HMAC-SHA256（60 万次）派生，再用 Windows DPAPI
  缓存，所以**日常启动不需要输密码**；缓存失效（换机器 / 换账户）才问一次。
  解不开时进入只读保护，**绝不会用空配置覆盖原文件**。
- **「测试」页。** 设置里新加一页，可以实时看到：
  键盘钩子是否正常、触发键是否被按住、当前在第几层、
  刚按下的键在那一层会执行什么动作，还能一键复制诊断信息。
  排查"按了没反应"不用再靠猜。

### 验证

- 内置自检 **1283 项全过、0 失败**（新增 30+ 项覆盖上述改动）。
- A/B 对照：把 Unicode 修复撤掉，自检立刻报出 14 个被误标为扩展键的字符
  （`! " # $ % & ' ( , - . [ \ o`），真实注入测试则复现出
  `someone@qq.com → smene@qqcm`，与用户反馈完全一致。
- 真实窗口注入实测：邮箱、全标点、中文 + emoji、360 字长文本均完整。
- 文件级加密实测（临时数据目录）：明文 → 设密码 → 密文 → 模拟重启 →
  DPAPI 自动解锁 → 设置完整读回 → 错误密码被拒 → 缓存丢失进入只读保护
  → 密码解锁恢复 → 关闭密码回到明文，24 项全过。

---

## v3.5.0 — 修好「直接搜索」按了没反应（真根因）

### 修复

- **「直接搜索」真正的病根：空参数被当成有效参数。**
  按键绑定 `search:bd` 的 `Arg` 默认是**空字符串**而不是 `null`，
  而代码写的是 `overrideText ?? SelectionWatcher?.LastSelection ?? GetSelectedText()`。
  C# 的 `??` 只对 `null` 生效，`""` 会被原样留下 —— 于是永远判定
  「没有选中的文字」直接 return：既不取词、也不开浏览器，
  日志里连一条 `[取词]` 都不会有。
  v3.0 / v3.1 / v3.2 / v3.4 换了三套取词方案都没修好，就是因为问题
  根本不在取词通道上，而在参数判断这一步。
  现在参数先归一化（空白一律当没传），再回退去读选区。
- **取词顺序改为「主动取词优先，监听器兜底」。**
  主动取词（UIA → WM_COPY → SendInput → 线程级注入 → Ctrl+Insert）
  不需要用户额外操作，是「选中 + 按键」一步到位的正路；
  「选中即捕获」的结果只在 **6 秒内**才算数，
  避免搜到很久以前复制的内容。
- **新增最后的保底通道：请用户按一下 Ctrl+C。**
  真实按键不会被 Chromium / Electron 过滤，也不受 UIPI 影响。
  提示后盯住剪贴板序号，用户一复制就立刻用它搜索 ——
  保证这个功能在任何程序里都能用。
- **取词不再把用户刚复制的内容搞丢。**
  以前 `RestoreClipboard` 无条件还原剪贴板；如果用户在取词期间
  自己按了 Ctrl+C，收尾时的还原会把他的复制擦掉。
  现在只有剪贴板里仍是「我们自己复制出来的那段」时才还原。
- **自定义引擎地址里忘了写 `{q}` 时不再默默丢掉关键词。**
  以前会直接打开搜索引擎首页（看起来就是「没搜」），
  现在按常见约定追加 `q` 参数并记一条警告日志。

### 自检

- 新增 8 项回归用例，专门盯这次的 bug：
  空参数 / 纯空白参数 / `null` 参数都必须真的发出搜索，
  显式参数要优先于选区，保底手动复制路径可用，缺 `{q}` 也要带上关键词。
  做 A/B 对照确认过：撤掉修复后这几项立刻失败，
  而 `null` 参数那条反而是通过的 —— 正好印证病根是空字符串。
- 全量自检 1248 项通过、0 失败。

---

## v1.0.0 — 首个正式版

### 功能

- **CapsLock 增强热键引擎**
  按住 CapsLock 作为功能键前缀，短按仍是切换大小写；支持 `Caps + 键`、
  `Caps + LAlt + 键`、`Caps + Win + 数字` 三层组合，共 64 个可绑定组合。
  钩子回调只做判断、功能入队执行，不会被系统摘钩；每秒巡检钩子，异常自动重装。
- **Qbar 搜索面板**（`Caps+Q`）
  关键字标签化：输入 `bd ` 后 `bd` 变成带图标的「百度」标签，输入框只剩搜索词。
  支持搜索指令、启动程序、打开网址、直接计算（`=1+2*3`）、内置命令、剪贴板历史、
  窗口切换、路径打开。
- **刚需快捷键**
  光标移动 / 选择 / 编辑（`Caps+S/D/E/F`、`J/K/L` 等）、两个互不干扰的独立剪贴板、
  10 槽位窗口绑定（支持单窗口 / 多窗口循环 / 整程序全部窗口）、窗口置顶与透明度、
  Tab 计算与热字串、翻译、计算器。
- **全部可视化配置**
  9 个页面：快速上手、按键映射（点键盘上任意键即可改功能）、Qbar 面板、
  窗口绑定、剪贴板、翻译、设置、快捷键速查、关于。
- **图形化外观**
  浅色 / 深色 / 跟随系统主题，Win11 圆角与云母材质，轻提示 Toast，首次运行引导。
- **旧版迁移**
  一键导入上游 `CapsLock+settings.ini`，自动把 `keyFunc_xxx(参数)` 映射为新版动作。
- **自动更新**
  「关于」页提供自动更新开关与「检查更新」按钮；勾选后每次启动静默检查，
  发现新版本先询问再下载，下载完成后自动替换并重启。

### 性能

| 指标 | 实测 |
| --- | --- |
| 首屏时间 | 约 0.6 s |
| 空闲 CPU | 0 % |
| 托盘常驻内存 | 私有约 60 MB |
| 可执行文件 | 1.25 MB（单文件、框架依赖、ReadyToRun） |

### 自检

内置 **109 项**自检，`--selftest` 全部通过。

---

## 与上游 Capslock+ 的差异

功能语义沿用上游（Junkai Chen 的 AutoHotkey 版本），实现与界面为重新编写。

| 方面 | 上游 | 本版本 |
| --- | --- | --- |
| 配置方式 | 手改 UTF-16 的 ini | 图形界面 + JSON，改完即时生效 |
| 计算能力 | 依赖 IE 引擎跑 JS | 自带表达式解析器，无 IE 也能算 |
| 钩子稳定性 | 长时间运行可能被系统摘钩 | 巡检 + 自动重装 |
| 按键延迟 | 钩子里直接跑功能 | 钩子只判断，功能入队执行 |
| 剪贴板监听 | 定时器轮询 | `WM_CLIPBOARDUPDATE` 消息驱动 |
| 翻译 | 仅有道（需付费 Key） | 内置免密钥引擎兜底，也可填有道 Key |
| 搜索关键字 | 纯文本缩写 | 带图标的标签 |
| 更新 | 手动下载 | 内置自动更新 |








