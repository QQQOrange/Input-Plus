# Qbar 里别名（全角 / 输入法）不展开 — 第五轮：闸门跨进程 + 控制通道根本没启动

日期：2026-12-11　版本：1.9.0（问题版本）→ 1.9.1（修复版本）　负责：Qbar 侧 + 钩子宿主侧

## 一句话

**前四轮都在修"主进程这一侧的判据"，可用户的别名展开根本不发生在主进程。**
非管理员运行时钩子在 `--hookhost` 宿主进程里，而 Qbar 的「片段展开归我」闸门
（`SnippetScope`）是**进程内静态量** —— 宿主看不见。于是宿主按物理键回删 + 注入、
Qbar 同时就地替换，两条路同时活着：文本被贴两遍、Qbar 那侧的命中日志**全程是"否"**。

顺带挖出两件同一领域的事故，都在这一轮一起修掉：

1. **宿主的控制通道线程被 `new` 出来之后从来没 `Start()`** —— `CAPTURE` / `ENABLED` /
   `SUSPEND` / `SWALLOW` / `REHOOK` 在钩子模式下**一次都没有生效过**（录键、暂停、
   钩子自愈全部静默失效），而且不报错、不写日志。
2. **`OnCompositionEnd` 被当成"输入法提交"，可 WPF 对普通键盘输入也会派发它** ——
   "组字提交"退化成"刚敲了一个字"，别名在触发词刚打完、还没按空格时就展开，
   用户随后按的那颗空格变成正文尾巴上的多余空格。

## 复现（可重复执行）

沙箱 + 真实二进制，`--qbar --text=` 打开面板，`SendInput` 打字：

```
数据目录         %TEMP%\ipqbar\sandbox3（每次重建）
settings.json    从 --dump-settings-json 导出的明文模板，追加一条
                 ;zzqd → SANDBOX-OK，Hotstring.Prefix=";"、ExpandOnSpace=true
启动             InputPlus.exe --qbar --text=   （CLP_SNIPDBG=1 CLP_QBTEXT=1）
三轮             ① 物理键 ;zzqd + 空格   ② 全角 ；zzqd（KEYEVENTF_UNICODE）+ 空格
                 ③ 清空后再来一遍 ①     ④ Esc 收起面板
结束             --export-log 导出明文日志
```

### 修复前的日志（1.9.0）

```
13:31:55.609 [片段DBG] vk=0xBA … fg=inputplus.exe composing=False
13:31:55.820 [片段] 预装吞空格：缓冲区命中 ;zzqd，下一颗空格在原生层吞掉（看门狗 2000ms）
13:31:56.198 [片段DBG] 空格判定：buf=[;zzqd] trusted=True 命中=;zzqd 删除数=5 armed=True
13:31:56.229 [片段DBG] 开始展开 ;zzqd：删除=5 内容=10 字 可编辑=True 前台=inputplus.exe
13:31:56.239 [注入#1] backspace↓ ×5
13:31:56.555 [Qbar文本] 文本=[SANDBOX-OK] 待分隔符=1 … 命中=否
```

* `前台=inputplus.exe` —— 宿主引擎**在 Qbar 里**展开了；
* `[Qbar文本] … 命中=否` —— Qbar 的就地替换每次扑空（文本已经被宿主换掉了）；
* 再打一轮，搜索框里是 `SANDBOX-OKSANDBOX-OK`（正文两遍）。

## 根因一：闸门是进程内的，钩子在另一个进程

`AppHost.StartHookHost`：

```csharp
bool elevated = Core.App.ElevationState.Elevated;
bool wantRelay = elevated;      // 管理员 → 宿主只当中继；非管理员 → 宿主装钩子
```

用户是普通权限运行，于是 **钩子在宿主进程里**，`HotkeyEngine.ObserveSnippet` 也在宿主里跑。
`SnippetScope` 的注释早就写着这条边界（"闸门是**进程内**的静态量……要覆盖跨进程得加 IPC"），
当时判断"那种模式里 Qbar 收不到钩子事件，引擎那条链本来就走不到"——
这条判断是错的：宿主的钩子是**全局**的，Qbar 前台时的按键它一样看得见。

## 根因二：控制通道线程从来没启动（同一轮挖出来的）

`Core/HookHost.cs`：

```csharp
_ = new Thread(() => { … CAPTURE/ENABLED/SUSPEND/SWALLOW/REHOOK … })
    { IsBackground = true, Name = "HookHost.Ctl" };
```

只 `new`、没有 `.Start()`。对照同一文件里的写线程是有 `writerThread.Start();` 的。
后果（钩子模式下全部静默失效）：

| 命令 | 本意 | 实际 |
|---|---|---|
| `CAPTURE 1/0` | 录键期间宿主停止吞键 | 录 Caps/Tab 时仍被吞，录不到 |
| `ENABLED 0` | 托盘"暂停" | 暂停后宿主照常吞键、照常触发 |
| `SUSPEND` | 录制中挂起引擎 | 无效 |
| `SWALLOW 0/1` | 钩子失效时先放行按键 | 无效 |
| `REHOOK` | 宿主重装被系统摘掉的钩子 | 无效（日志写着"让宿主重装"，宿主什么都没做） |

这次的现场证据最直接：主进程发 `SNIPSCOPE 1` 之后，管道服务端连"已连上"都没有 ——
客户端根本没人 `Connect`。

## 根因三：`OnCompositionEnd` 不是"输入法提交"

WPF 对**普通键盘输入**也会派发 `PreviewTextInputStart/Update/TextInput` 这一串事件，
只是 `CompositionText` 一直是空的。而 `OnCompositionEnd` 里无条件：

```csharp
_snippetImeCommitAtMs = Environment.TickCount64;   // 每个字符都刷新
if (TryExpandSnippetInPlace(separatorPending: true)) return;
```

于是"组字提交"退化成"刚敲了一个字"，600ms 窗口一直新鲜。修复前的实测（英文模式逐字输入）：

```
13:49:09.025 文本=[;]     待分隔符=1      ← 第一个字就"有分隔符"
13:49:09.245 文本=[;zzqd] 待分隔符=1 命中=;zzqd   ← 还没按空格就展开
13:49:09.602 [Qbar按键] 空格 … 文本=[SANDBOX-OK]   ← 用户按的空格多出来了
```

三条用户能直接感知的后果：**没按空格就展开**（违背 `ExpandOnSpace`）、
展开后**多一个空格**、以及想接着打 `;zzqdx` 时触发词已经被换掉了。

## 修法

### 1. 闸门跨进程（`SNIPSCOPE 1/0`）

* `AppHost.NotifyHostPopupSnippetScope(bool)`：只在 `HookDelegatedToHost` 时发一条命令；
* `HookHost` 的控制通道新增分支 → `ApplySnippetScope(taken, engine)`：
  进/出 `SnippetScope`，并**同时**调 `engine.YieldSnippetToPopup()`
  （光设闸门挡不住已经预装进 iphook 原生表的那颗空格）；
* `QbarWindow.HoldSnippetScope / ReleaseSnippetScope` 一并调用，日志留痕
  （`[片段] Qbar 接管就地展开…` / `…交回片段展开（闸门关）`）。

### 2. 漏还的兜底（不依赖管道）

`SNIPSCOPE 0` 是**状态**不是心跳，丢一次就永远收不到 —— 用户会看到"关掉 Qbar 之后
哪儿都不展开别名"，而且只能重启。兜底判据只看一个与管道无关的事实：

```csharp
HookHost.OrphanScopeExpired(scopeHeld, foregroundIsOwn, missSinceMs, nowMs, graceMs)
// 闸门开着 + 前台连续 3 秒不是本程序 ⇒ 这条闸门没人认领
```

3 秒是刻意放宽的：`SNIPSCOPE 1` 走管道要几十毫秒，Qbar 的前台切换通知同一时刻才发 ——
太紧会在"面板刚弹出"那一瞬误判。另外交接补发：宿主 READY 时如果 Qbar 已经接管，
补投一条 `SNIPSCOPE 1`（`--qbar` 启动可能赶在宿主就绪之前）。

### 3. 控制线程启动

```csharp
var ctlThread = new Thread(...) { IsBackground = true, Name = "HookHost.Ctl" };
ctlThread.Start();
```

### 4. 只认真提交

纯函数 `QbarWindow.IsRealImeCommit(hadComposition, committedLength)`：

* 之前确实有组字内容（`CompositionText` 非空）→ 算提交（中文输入法提交汉字/字母串）；
* 或者这次送出的文本 ≥ 2 字 → 算提交（一次按键送不出两个字）；
* 两者都不成立 → **普通打字**，不刷新提交窗口，不就地展开，等空格那一格。

容忍"单字符提交被当成普通打字"：那种情况下用户接着按空格，
`OnInputKeyDown` 会当场按 `separatorPending: true` 再判一次，照样能展开；
反过来（把普通打字当成提交）没法补救。

## 验证

### 自检（`--only=QbarSnippet`）

```
==== 通过 100 项，失败 0 项 ====     （修复前 96 项，新增 4 项 IsRealImeCommit + 16 项宿主闸门）
```

新增 `TestQbarSnippetHostScopeBridge`，钉住 16 条：

* 命令字面量/解析往返（拼错 = 命令发出去、宿主不认识）；
* `ApplySnippetScope` 进/出闸门、重复交回不压负；
* 接管时**真的撤掉原生表里的 0x20**（`SwallowMaskWriterForTest` 抓到 `0x20 → 0`，
  不是只改状态位）；
* 接管期间宿主引擎 `SnippetMatchesForTest` / `SnippetDeletesForTest` 都不动；
* 交回之后照常展开（删除 5 个字符）；
* `OrphanScopeExpired` 五个边界 + 宽限值 3000ms。

### 端到端（1.9.1 Debug 二进制，沙箱）

```
宿主让开(SNIPSCOPE 1): True      钩子宿主：片段展开交给弹出层（本进程让开）
宿主收回(SNIPSCOPE 0): True      钩子宿主：片段展开收回本进程（Esc 收起面板后）
宿主抢跑(预装吞空格): False      ← 修复前 True
宿主回删(backspace↓):  False      ← 修复前 True
Qbar 就地展开次数:     3          ← 三轮各一次，正文没有被贴两遍
控制通道连上:          True
```

逐轮日志（`待分隔符` 从修复前的恒 1 变成"打字期间 0、按空格才 1"）：

```
A  ;zzqd      文本=[;zzqd] 待分隔符=0 → [Qbar按键] 空格 → 待分隔符=1 命中=;zzqd → 就地替换
B  ；zzqd     文本=[；zzqd] 待分隔符=0 → 空格 → 命中=;zzqd（全角折叠）→ 就地替换
C  ;zzqd      同上（闸门交回后再开，仍是一次）
D  Esc        钩子宿主：片段展开收回本进程（SNIPSCOPE 0）
```

## 没覆盖到 / 需要人工验收

* **真实中文输入法组字提交**（`；` + 拼音 `ipdv` + 空格）：沙箱只能送 unicode 字符
  或物理键，模拟不了 TSF 组字。代码路径已由 `hadComposition` 保留，但**必须人工过一次**：
  记事本与 Qbar 各 3 次，`;ipdv` / `；ipdv` 两种写法。
* 录键（`CAPTURE`）、托盘暂停（`ENABLED`）、`REHOOK` 自愈现在才真正通到宿主 ——
  它们之前是死的，行为变化需要人工确认一遍（尤其"录 Caps 能不能录到"）。
