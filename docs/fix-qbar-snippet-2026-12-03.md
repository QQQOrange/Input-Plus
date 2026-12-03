# Qbar 里别名（文本片段）完全不展开 — 根因与修法

日期：2026-12-03　版本：1.7.88（问题版本）　负责：工程师（Qbar 侧）

## 一句话

**不是缓冲区被反复清空，也不是命中后被拒绝展开——是键盘钩子在 Qbar 打开后
「静默失联」：句柄还在、系统不再回调，引擎一个键都收不到。** 而 Raw Input 兜底
在提权/中继模式下被一条错误的判据关掉了，用户"刚打开 Qbar 就打字"的整串按键
于是从头到尾没人看见——不命中、不展开、不删字，也不留任何 `[片段]` 日志。

## 复现（可重复执行）

脚本：`artifacts/qbar-snippet/repro.py`

* 用**用户的 1.7.88 二进制**（`dist/1.7.88/InputPlus.exe`）；
* 数据目录用沙箱副本，并灌入一条与用户一致的别名
  `;ipdv` → 390 字（`artifacts/qbar-snippet/seed`，DPAPI + AES-GCM 写入 `CLP2:` 信封）；
* `--qbar --text=` 打开面板，`SendInput` 连打 3 轮 `;ipdv` + 空格（每轮前确认 Qbar 是前台）；
* 结束后 `--export-log` 看引擎自己的日志。

对照跑（`control.py`）：同一构建、同一沙箱，改在**记事本**里打同一串键。

结果（用户日志 19:19 与沙箱复现完全一致）：

| 场景 | 引擎看到的按键 | `[片段]` 日志 | 结果 |
|---|---|---|---|
| 记事本 | 全部 | `预装吞空格 ;ipdv` → `展开=;ipdv … 删除 5/5` | 正常展开 |
| Qbar | **0**（Raw Input 收到 18 个） | 一条都没有 | 什么都没发生 |

引擎自检原话（`--selftest` 同款判据）：

```
[WARN] 钩子自检失败，且 Raw Input 收到 18 个按键而钩子 0 个：钩子确实被摘掉了（启动自检）
[WARN] 键盘钩子漏掉了 30 个**物理**按键（Raw Input 收到了）—— 判定钩子被系统摘掉，正在重装（第 1 次）
```

新加的逐秒探针 `CLP_HOOK_WATCH=1` 把状态钉死：

```
[钩子看护] nativeRunning=True installed=True eventCount=0 osStripped=0 dropped=0 pumpSeen=0
```

即：**钩子句柄在、没有被卸（`osStripped=0`）、C# 泵线程也活着，但系统一次回调都没有**
（`eventCount`/`pumpSeen` 同时不动）——不是匹配器、不是焦点判据、也不是泵线程卡住。

## 根因分类：系统不再投递，不是回调超时、也不是我们的泵卡住

三个计数放在一起看（`CLP_HOOK_WATCH=1`，每秒一条）：

| 计数 | 在哪自增 | 观测 | 说明 |
|---|---|---|---|
| `eventCount` | **iphook 的 Rust 回调 `ll_keyboard` 里**（`EVENT_COUNT.fetch_add`，在入队之前） | 全程 **0** | 回调**一次都没被调用** |
| `pumpSeen` | C# 原生泵线程 `Drain` 之后 | 全程 **0** | 泵没收到任何事件（与上一条一致） |
| `pumpBeats` | C# 原生泵循环每转一圈 | **每秒 +10** | 泵线程活着、在正常空转（100ms 超时一拍） |
| `osStripped` | 重装时 `UnhookWindowsHookEx` 返回 1404 才 +1 | **0**（rearms=4 时仍为 0） | 卸载成功 ⇒ 句柄**仍然有效**、钩子没被系统摘掉 |

结论：

* **不是 `LowLevelHooksTimeout`（回调超时被悄悄摘钩）**——真被摘掉的话，
  重装时卸载会拿到 `ERROR_INVALID_HOOK_HANDLE`，`osStripped` 必然增长；实测 4 次
  重装、`osStripped=0`，句柄有效。也不可能是"我们的回调太慢"——回调压根没跑
  （`eventCount=0`、`iphook_max_callback_ns=0`）。
* **不是我们的 C# 泵卡住**——`pumpBeats` 每秒 +10，泵活着。
* 剩下的解释只有一个：**系统/上层输入链不再把键盘事件投递给这条钩子**
  （典型是另一个不调用 `CallNextHookEx` 的钩子，或安全软件对提升进程的输入过滤）。
  "谁拦的"本轮没有定论，需要真机钩子链工具（本轮只保证拦了之后引擎仍能工作）。

## 事件计数的含义（避免误读）

* `NativeHook.EventCount()` → `iphook_event_count()` → **Rust 钩子回调内自增**，
  所以它不动 = 回调没被调用，而不是"回调跑了但没人取"。
* `KeyboardHook.KeyEventCount`（日志里的 `pumpSeen`）→ C# 原生泵 `Drain` 到事件后自增，
  所以它不动 = 泵没拿到事件（与上一条互相印证）。
* `pumpBeats` 是本轮新加的心跳，专门用来区分"泵死"与"系统不投递"。

## 为什么"别的程序都行、只有 Qbar 不行"（放大器）

1. 用户是**管理员运行**：宿主以「中继」模式启动（只代发注入，**不装钩子**），
   键盘钩子在主进程里；但 `_hookHostReady` 仍然是 `true`。
2. 旧判据 `if (!_hookHostReady) Engine.FeedFromRaw(...)`（`UI/AppHost.cs:268`）
   把「宿主就绪」当成「本进程没有钩子」——提权模式下这条恒为假，
   **Raw Input 兜底整条被关掉**。
3. 同一盏灯还点歪了两处：`CheckHookTraffic` 拿宿主的 `RemoteKeyCount`（中继宿主
   恒 0）当钩子计数（`UI/AppHost.HookHost.cs:939`），每场会话误报两次「钩子被摘」；
   判定死了之后把 `REHOOK` 发给**不装钩子的中继宿主**（`HookHost` 直接忽略），
   所以永远修不回来。
4. 钩子一被摘，引擎就彻底瞎：Qbar 里打的 `;ipdv` 一个键都进不了缓冲区。
   19:20:06 那条「漏掉 53 个物理按键」正是用户在 Qbar 里的 53 下击键。

## 修法（均不涉及别名判定逻辑）

| 文件 | 改动 |
|---|---|
| `UI/AppHost.cs` | 兜底判据改为 `Engine.HookDelegatedToHost`（**一句话：谁装钩子，谁开兜底**——宿主装就宿主兜，钩子在本进程就本进程兜）；Raw Input 那一路记下「钩子计数没动期间看到的按键」（有界 128 颗 / 带单调序号） |
| `UI/AppHost.HookHost.cs` | 新增纯判据 `HostOwnsHookFor(hostReady, hookDelegated)`；流量对比 / SWALLOW / REHOOK / 接管分支全走它；判死→本进程 `RestartHook`（**30 秒限频**，超限只留一条 Warn + 纯 Raw 兜底）；把静默期间的键按策略补喂 |
| `Core/Input/RawReplayPolicy.cs`（新） | 补喂与重装的纯策略：**一次 ≤32 颗、只补最近 3 秒、一场 ≤2 次、每颗键按 Seq 只补一次**；重装间隔 ≥30 秒 |
| `Core/Input/HotkeyEngine.RawReplay.cs`（新） | `FeedMissedRawKeys()`：按原顺序把历史按键喂回引擎并点亮 `RawFallbackActive`，不再等 10 秒静默期 |
| `Core/Input/KeyboardHook.cs` | `CLP_HOOK_WATCH=1` 逐秒只读诊断（**默认关、零开销**）：`installed/eventCount/osStripped/pumpSeen/pumpBeats` |
| `Core/Input/NativeHook.cs` | 新增只读属性 `HookInstalled`（诊断用） |
| `UI/Windows/QbarWindow.xaml.cs` | 引擎钩子在本进程时，不再起 Qbar 自己那条 mouse-only 低级钩子（悬停/点击仍由 `Engine.MouseDownEvent` + 120ms 前台巡检兜住） |
| `SelfTest.HookHostGate.cs`（新） | `TestHookHostGate`（钩子归属三格 + 前台是本程序时别名仍命中）+ `TestRawReplayPolicy`（补喂有界/幂等、重装限频） |

> 三只临时诊断开关 `CLP_QBAR_NO_{FORCE_FG,OUTSIDE_HOOK,GLASS}` 已删干净
> （`grep -rn "CLP_QBAR_NO" src/` 零命中）。
>
> 没有改 `HotkeyEngine.{Bindings,Triggers,Layers}.cs` / `KeyName.cs`（归另一位工程师）。
> 没有改任何命中/删除/焦点判据——`ShouldResetSnippetFocus` 的测试全绿，且本故障
> 在它之前就发生了（引擎根本没收到键）。

## 补喂为什么要"有界 + 幂等"（四条硬规矩）

写错一次，用户就会看到"打了 3 个字、屏幕上出现 6 个"。所以：

1. **每颗键只补一次**：Raw Input 每颗键带单调 `Seq`，补完记 `ThroughSeq`，
   小于等于它的一律不再补（含被丢弃的——丢弃是"有意不补"，不许下一次捞回来）。
2. **有界**：一次最多 32 颗（只取最近 32 颗）、只补最近 3000ms 的；
   超出部分计入 `Dropped`，日志一条汇总：`补了 N 颗、丢弃 M 颗（本场第 K/2 次）`。
3. **一场最多 2 次**：超过之后只保留"实时 Raw 兜底"，不再翻历史。
4. **重装限频**：两次 `RestartHook` 至少 30 秒；超限只记一条 Warn 并退化为
   纯 Raw 兜底——重装会在 Alt+Tab 期间漏键，连着重装比不修更糟。


## 发版前四条收口（逐条证据）

1. **临时诊断开关删干净**：`grep -rn "CLP_QBAR_NO" src/` → **0 命中**。
   `CLP_HOOK_WATCH` 保留，但它**只读**（只写日志、不改任何状态），默认关。
2. **补喂有界 + 幂等**：见上一节；自检 `TestRawReplayPolicy` 23 条断言全绿。
   现场验收日志：`补喂汇总：补了 14 颗、丢弃 16 颗（第 1/2 次，窗口 3000ms）`，
   同一次验收 `片段展开` 只出现 **1 次**（没有重复输入）。
3. **重启钩子限频**：`RawReplayPolicy.RestartIntervalMs = 30000`；同一次验收里
   第二次判死被挡下：`30 秒内已经重装过一次，本次不再重装：先只用 Raw Input 兜底`。
4. **中继模式兜底确实开着**：`AppHost.cs` 的判据是
   `if (!Engine.HookDelegatedToHost) Engine.FeedFromRaw(...)` —— **谁装钩子，谁开兜底**。
   验收日志里钩子全程 0 事件，而 `;ipdv` 仍然展开，证明这一格是开的。

## 验证

* `dotnet build src\InputPlus\InputPlus.csproj -c Debug -t:Rebuild` → **0 error**
* `-c Release -t:Rebuild` → **0 error**
* 全量 `--selftest` → **通过 8065 项，失败 0 项，按设计跳过 1 项**，rc=0
* `--selftest --only=Snippet` → rc=0（8 用例 / 255 断言）
* `--selftest --only=Input` → rc=0
* `--selftest --only=HookHostGate` → rc=0（13 断言）
* `--selftest --only=RawReplayPolicy` → rc=0（23 断言）
* `--selftest --only=QbarIndex` → rc=0
* 端到端（关键验收，Release 构建）：Qbar 前台 `;ipdv` + 空格
  → `[钩子] 补喂汇总：补了 14 颗、丢弃 16 颗（第 1/2 次）`
  → `[片段] 预装吞空格 ;ipdv` → `[片段DBG] 开始展开 ;ipdv：删除=5 内容=390 字`
  → `片段展开：;ipdv → 390 字，删除 5/5 字`（**只展开 1 次**）
  （修复前同一脚本 0 条 `[片段]`）
* 回归对照：同一 Release 构建在记事本里连打两轮 `;ipdv ` → 恰好两次展开，
  日志里**没有**任何 `补喂` 行（补喂只在钩子真的静默时才走）

## 残留风险 / 后续

1. **钩子为什么会静默失联，本轮没有定论。** 探针证明"句柄在、系统不回调"，
   与代码注释里记过的「安全软件掐提升进程的全局低级钩子」一致；本轮只保证
   **失联之后引擎仍然能工作**（Raw Input + 补喂），没有解决"失联本身"。
   下次现场请开 `CLP_HOOK_WATCH=1` + `CLP_TRACE=1`，把 `keys-trace.log` 一起带回。
2. **补喂重复输入**：已用"单调 Seq + ThroughSeq + 一次 ≤32 颗 + 3 秒窗口 +
   一场 ≤2 次"封死；钩子一有进展立刻清空队列。仍存在的理论窗口：钩子**延迟**
   数秒才把同一批事件补上来（系统/驱动异常），此时这串键会被引擎消费两次。
   概率远低于"整串字丢掉"，且不会重复注入文字（展开有内容代际号作废）。
   下次现场若出现"一个动作触发两次"，先看日志有没有 `补喂汇总`。
3. **重启钩子导致 Alt+Tab 漏键**：已加 30 秒限频 + 超限退化为纯 Raw 兜底；
   验收日志里第二次判死确实被挡下并只留一条 Warn。极端情况下（30 秒内真的
   又需要重装）会有一小段"吞不掉键"的窗口——比每秒重装安全。
4. **Qbar 自己的 mouse-only 钩子被取消**（仅限钩子在本进程时）：若用户机器上
   引擎的 `MouseDownEvent` 也不工作，"点面板外面收起"会退化到 120ms 前台巡检
   （点到别的窗口仍会收起；点到本程序自己的其它窗口不会）。宿主模式下保持原样。
5. 端到端脚本不是 `--selftest` 用例：故障在 OS 钩子层，进程内用例只会假绿。
   要进 CI 的话建议放到 `tools/` 按 e2e 跑（需要真实桌面）。
6. **测试侧顺带修了一个 flaky**：`SelfTest.SnippetBuffer` 的并发用例用
   `ManualResetEventSlim` 让读线程先跑一圈再让写线程开始 —— 之前写线程可能
   在 4000 次全写完后读循环还没进，`reads > 0` 偶发为 0（本轮全量自检撞到过一次假红）。
