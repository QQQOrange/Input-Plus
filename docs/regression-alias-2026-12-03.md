# 别名修复回归验证 — 2026-12-03（QA 独立复核）

> 验证人：Edward（QA）。**不接受实现者结论，全部自己读代码 + 自己跑。**
> 共两轮：第 1 轮在 16:52:33 快照上提出 4 条代码级问题，第 2 轮在 17:07:30 快照上验证修复。
> **最终结论见 §①**，第 2 轮的快照/命令/原始输出见 §⑧。
>
> 第 1 轮被测快照（md5，保留作历史；第 2 轮快照见 §⑧ —— 验证期间工作区被多次并发修改，见 §②）：

| 文件 | md5 |
|---|---|
| `Core/Input/HotkeyEngine.Bindings.cs` | `c0c96598d9e3c0eec1de52d5ec1427f8` |
| `Core/Input/HotkeyEngine.Triggers.cs` | `d34246a6d3cd27878b5d3041670c917d` |
| `Core/Input/HotkeyEngine.KeyEvents.cs` | `8664f0e0345f91c4d2a22644f7c1db50` |
| `Core/Input/SnippetMatcher.cs` | `4d753652d43c8f0c96a0342645446313` |
| `Core/Input/InputSender.cs` | `65cb9d61d557108d0e6c81f7f0fae9b4` |
| `Core/Input/TextMirror.cs` | `e93d4e5e9af583ceb8101329f6e3f9fd` |
| `Core/Interop/NativeMethods.cs` | `77fa4b93ef2170c508a8f672ebbd2b55` |
| `Core/Settings/SnippetDraft.cs` | `65e37f449ecebf02733d4964c492327a` |
| `Core/Settings/SnippetAudit.cs` | `f2c547934b98cdeb632d6efba38df487` |
| `UI/GestureService.cs` | `b0a3ea81f7995f69d64c6191f3e47061` |
| `SelfTest.Alias.cs` | `14ec19fa3e5a906514d70f93b79e9bc8` |
| `SelfTest.cs` | `c4cd3d45116556ccc7d0d89a835796bc` |
| `SelfTest.Settings.cs` | `1346ed1e0eb23b2cfaecd05a6a3fb1b5` |
| `SelfTest.Startup.cs` | `211d9b182edc9859ddc284b3b7161274` |
| `SelfTest.SnippetBuffer.cs` | `7f2e81366849aeb93d8ab350e618037d` |
| `SelfTest.SnippetDraft.cs` | `a719ca198b8e8470671de4d9d28a206b` |
| `docs/fix-alias-2026-12-03.md`（16:53:49 版） | `0c1ee316656f2cfed02e9c2ae77455bd` |

> 17 个 md5 已与实现者声明的交付快照**逐条核对一致**（17:00 复核）；源码最后一次落盘 16:52:33、
> 文档 16:53:49，此后冻结。§5 原先记的"文档与代码不一致"针对的是 **16:48 版文档**，
> 已在 16:53:49 版改完，结论见 §5（已更新）。

---

## ① 结论（**第 2 轮，最终**）

**可交付。** 第 1 轮提出的 4 条代码级问题**全部已修并逐条验证通过**，没有遗留阻塞项，
也没有"原症状可复发"的已知路径（唯一未覆盖的是**屏幕级**实测，需人工 1 分钟，见 §6）。

第 2 轮验证快照（源码 17:07:30 采集、构建前后各校验一次、17:12:29 再核一次 —— **16 个 `.cs` 三次均未变动**）：
产物 `InputPlus.dll` = `81307273…`（`mtime 17:08:14`），源码 16 个 `.cs` 的 md5 见 §8.1。
`bin` 里那份 DLL 与我自己 build 的**逐字节相同**，且晚于源码 → "源码→产物"链没断（§8.1 三件套）。

另：本轮最有价值的产出不是"4 条修好了"，而是**为什么以前自检全绿、用户却一直在报**——
见 **§⑨ 结构性盲点：`DryRun` 让"依赖真实注入的分支"不可测**。

| 第 1 轮问题 | 第 2 轮现状 | 验证方式 |
|---|---|---|
| ① 镜像**弱证据**能推翻模式**强证据**（`;` 残留可复发） | **已修**：抽出纯函数 `ResolveSpaceReachedTarget(...) => !swallowEffective \|\| (…)`，证据只许加 | 自检 16 组合矩阵全绿 + **我的独立探针**（16 组"原生模式下恒 true、0 处被置假"）+ 全仓只有 1 处赋值、无绕过 |
| ② `inserted < deleteCount` **静默少删** | **已修**：差额**补发一次**、仍不够则 `CoreLog.Warn`；记账改成真实条数 | 自检用 `TapAllForTest` 构造"首次少 2 个"，断言请求序列 **6 → 2**、只补一次、记账 6 |
| ③ 组字路径删除数**无上界**（能删进正文） | **已修**：`CapComposingDeletes` + `MaxDeletesOverConsumed = 1`，截断有 `Warn` | 探针：`DecideComposingDeletes=13` → 截断 **6**；且 `1→1`、`5→5` 没被夹坏；`≥consumed` 不会反过来少删 |
| ④ 自检闸门把"跳过"记成**失败**（便携版 rc=1） | **已修**：`Skip()` 三态 | 带 `INPUTPLUS_DATA` 跑 `--only=Settings` → **rc=0**、`通过 21 项，失败 0 项，按设计跳过 1 项`、输出含 `[SKIP]` |
| 低：`SnippetDraft` 过期注释 / `ForegroundTitle` 空标题不缓存 | **已修** | 读代码复核 |
| 低：6 处 `LooksLikeWindowTitle` 冗余 | **已删**（第 2 轮内先保留、后清理） | 我复核过"删得安全"：全仓 `WM_GETTEXT` 只剩 `TextMirror` 一处、10 个读正文的调用点**全部**走 `TryReadTail` → 守卫仍是单一出口，没有旁路（见 §8.5） |

构建与自检（第 2 轮全部重跑）：`Release --no-incremental` → **0 error / 104 warning**；
`Debug` → **0 error / 104 warning**；子集 Alias **123**、Snippet **224**、SnippetDraft 35、SnippetBuffer 27、
Gesture 371、GestureCandidates 5、Settings 28、Startup 89、Input 108 —— **全 0 失败**；
**全量 `--selftest` → 7918 项 0 失败，rc=0**。

---

## ①-bis 第 1 轮结论（历史，已被上一节取代）

第 1 轮在 16:52:33 快照上判"可交付（有条件）"，理由是上述 4 条问题仍在。
下面保留第 1 轮的分析与证据，便于回溯为什么这几处必须改（也便于解释"为什么不是回归"）。


---

## ② 验证过程中发现的事实（会影响任何后续复验）

1. **验证期间源码被并发修改**，我抓到 3 个不同状态：
   - 16:49:57 启动的构建：**6 error**（`SelfTest.Alias.cs` 还引用已被删除的
     `HotkeyEngine.SpaceBecameChar` / `ImeNativeModeForTest`）—— 约 30 秒窗口内**这棵树编译不过**；
   - 16:50:15 快照（我第一次跑自检用的二进制）；
   - **16:52:33 快照**（`spaceOnScreen` → `spaceReachedTarget` 全量重命名）—— 本报告以此为准，
     并在此快照上重跑了**全部**构建与自检。
   → 17:00 复核：17 个 md5 与实现者声明的交付快照**逐条一致**，源码 16:52:33 后无落盘、
     文档 16:53:49 后无落盘 → 本报告结论对交付快照有效。
2. **直接 `dotnet build -c Debug` 到 `bin\` 会失败**，因为用户正在运行的 InputPlus
   （PID 35072）锁着 `bin\Debug\net10.0-windows\win-x64\InputPlus.exe`：
   `error MSB3027 / MSB3021 ... 文件被"Input Plus (35072)"锁定`。这不是代码问题，
   验证请用 `-o <临时目录>` 或 `dotnet publish -o`。

---

## ③ 跑过的命令与原始输出摘要

```
# 1) Release
dotnet build src\InputPlus\InputPlus.csproj -c Release
  → 104 个警告 / 0 个错误 / 00:00:38.72          # 与实现者声明的基线一致

# 2) Debug（输出到临时目录，避开被锁的 exe）
dotnet build src\InputPlus\InputPlus.csproj -c Debug -o %TEMP%\qa-dbgbuild
  → 104 个警告 / 0 个错误 / 00:00:39.55          # 与基线一致，未新增 CS86xx

# 3) 隔离发布（单文件，iphook/ipidx/ipglass 内嵌 → 原生钩子模式可复现）
dotnet publish src\InputPlus\InputPlus.csproj -c Debug -o out-test\qa-debug-20261203

# 4) 自检（每个进程单独起、跑完即退；数据目录由 --selftest 自己隔离到 %TEMP%\InputPlus-selftest-<pid>）
InputPlus.exe --selftest --only=<X>
  --only=Alias              → 通过 100 项，失败 0 项   (rc=0, 5 个用例方法)
  --only=Snippet            → 通过 219 项，失败 0 项   (rc=0, 6 个)
  --only=SnippetDraft       → 通过  35 项，失败 0 项   (rc=0, 1 个)
  --only=SnippetBuffer      → 通过  27 项，失败 0 项   (rc=0, 1 个)
  --only=Gesture            → 通过 371 项，失败 0 项   (rc=0, 9 个)
  --only=GestureCandidates  → 通过   5 项，失败 0 项   (rc=0, 1 个)
  --only=Settings           → 通过  28 项，失败 0 项   (rc=0, 1 个)
  --only=Startup            → 通过  89 项，失败 0 项   (rc=0, 5 个)
  --only=Input              → 通过 108 项，失败 0 项   (rc=0, 3 个)
  --selftest（全量）        → 通过 7890 项，失败 0 项  (rc=0, 00:01:42)

# 5) 隔离方式对比（团队约定的 INPUTPLUS_DATA 方式）
INPUTPLUS_DATA=<临时目录> InputPlus.exe --selftest --only=Settings
  → 通过 21 项，失败 1 项 (rc=1)
  [FAIL] 设置破坏性用例没有在真实数据目录里跑 → 数据目录未隔离：…；已跳过
```

**实现者点名要重点打的三处，逐条给原始输出**（`38852` = 冻结快照前的第一次跑，`36384` = 冻结快照重跑，
两轮结果一致，说明重命名那次改动没有改变行为）：

```
[PASS] 吞键回归：托管模式（空格被吞）删 5 个          ← 期望 5
[PASS] 吞键回归：原生模式（空格漏出）删 6 个          ← 期望 6
[PASS] 空删数：上限就是 触发词长度 + 1（永远不多删）  ← observed=9 → 6
[PASS] 片段：大小写不敏感（;Mail 命中 ;mail）        ← 语义变更（旧断言是"大小写敏感"）
[PASS] 草稿：大小写变体算撞名，自动加后缀            ← 语义变更（旧断言是"不算撞名"）
```
→ 三个重点全部按新语义通过，**两条被改过语义的老断言不是回归**，我按行为变更接受。
（同时说明其局限：`TestAliasSpaceSwallow` 断的是 `SnippetDeletesForTest`，即**计划值**，
且全程 `DryRun` 一个键都没发 —— 只锁算术，不锁投递，见 §4 风险点 1 末尾。）

**独立探针**（`%TEMP%\qa-probe`，反射直接调用上面那批 md5 对应的编译产物，
不是复制函数重写）：7 组、0 失败。输出见下面各风险点。

---

## ④ 8 个风险点逐条

### 1. `TapAll` 批量退格与随后 `InputSender.Text()` 的时序 —— **有问题（中）**

**时序本身成立**：`TapAll` 一次 `SendInput` 发 2N 条事件，随后 `Text()` 三条通道
（真实按键 / Unicode / 剪贴板 Ctrl+V）都还是**同一线程继续调 `SendInput`**，
系统输入队列 FIFO，不存在"插到第 3、4 个退格之间"。老写法"发一下睡 20ms"反而更糟。

**例外（低概率）**：管理员模式下 `TryForwardToRelay` 会把事件**下沉给钩子宿主进程**
（跨进程 IPC），且 `ResolveRoute` 每次重新计算 —— 若两批之间宿主掉线，退格走宿主、
正文退回本进程，就没有顺序保证了。

**"少删"是静默的（这条是硬伤）**：

```csharp
int inserted = InputSender.TapAll(0x08, deleteCount);   // Bindings.cs:553
SnippetDeletesForTest += deleteCount;                    // 记的是**计划值**
…
CoreLog.Info($"片段展开：{hit.Trigger} → {text.Length} 字，删除 {inserted}/{deleteCount} 字");
```

`inserted` 只进日志，**没有补删、没有重试、没有告警级日志**。`SendCount` 内部虽然会
`ReportInjectFailure`，但退格这条路径**不看返回值做补偿**。于是：

- 能读到正文 → `RemoveSnippetLeftover` 的自愈可能补上（最快 70ms 一轮，最多 4 轮）；
- **读不到正文 → 少删就永久残留**，而这正是用户最初看到的现象（Chromium/Electron 全是这条）。

**附带一条容易被误读的测试证据**：`TestAliasSpaceSwallow` 断言的是
`SnippetDeletesForTest`（= **计划值**，且全程 `DryRun` 一个键都没发），
所以它只锁住"算术对不对"，**不能证明字真的被删掉了**。这不是缺陷，但别拿它当"已修净"的证据。

### 2. 删除数上界 —— **部分通过，有一条越界路径**

- 上界扫描（反射调用真实 `PlannedDeletes`，`consumed` 0…10 × `observed` 0…80 × 4 种布尔组合 = 3564 组）：
  ```
  [ok] PlannedDeletes 恒 ≤ consumed+1，且 !spaceReachedTarget 时恒 ≤ consumed —— 0 处越界
  ```
- 但"**PlannedDeletes 只可能等于 consumed 或 consumed+1**"这个说法**不成立**：
  镜像可读且 `observed > 0` 时返回 `min(observed, consumed)`，可以是 `1…consumed` 之间任何值
  —— 这正是本次修复的本意（`；ip` 只删 2），不是缺陷，但验收口径要改。
- **能删到 consumed+2 以上的路径确实存在**（都是改造前就有的，本批未收敛）：
  1. 组字路径 `DecideComposingDeletes`：`return prefix + committedChars;`
     ``` 
     [ok] 组字路径：提交 12 字 + 前缀 1 → 实际删除数 13，可远超 consumed+1 —— 返回 13（consumed=5）
     ```
     `committedChars` 来自 `TryCommitImeComposition` 的 `afterLen - beforeLen`（整段文本长度差），**无上限**；
  2. `RemoveSnippetLeftover` 的补删预算 `budget = foldedTrigger.Length` 是**在主删之外的额外额度**，
     最坏总删除 ≈ `(consumed+1) + consumed`。
  → 文档写"补删加总额上限"，容易被读成"整次展开有上限"，实际只限制了补删那一半。

### 3. `ObservedTailLength` 的末尾空白处理 —— **没问题（不多删），但有反向欠删风险**

探针逐格复刻了 `ExpandSnippet` 那 4 行（切最后一行 → 判末尾空白 → `TrimEnd` → 数触发词），
对真实 `ObservedTailLength` 求值：

| mirror 内容 | 摘空白后 | observed | 末尾空白 | 计划删 |
|---|---|---|---|---|
| `abc;ipdv␣` | `abc;ipdv` | 5 | true | 6 |
| `abc;ipdv` | `abc;ipdv` | 5 | false | 5 |
| `abc;ipdv\t` | `abc;ipdv` | 5 | true | 6 |
| `abc;ipdv␣␣␣` | `abc;ipdv` | 5 | true | **6**（3 个空格只 +1 → 少删 2，符号不会留下） |
| `;ipdv`（整篇就是触发词） | `;ipdv` | 5 | false | **5** ← 见下 |
| `正文第一行\nabc;ipdv␣` | `abc;ipdv` | 5 | true | 6 |
| `abc;ip`（只放行半个） | `abc;ip` | 3 | false | 3 |

**没有找到能多删用户正文的反例**，理由是可证的：`observed` 是"尾巴上**看得见**的触发词字符数"
（上界即真实值），`+1` 又要求确实存在一个尾部空白字符 → 删除数 ≤ 屏幕实际字符数。
`TrimEnd()` 摘掉**所有**尾部空白却只 +1，方向是"少删"，安全。

**但反向风险是真的**（`Bindings.cs:484-485`）：

```csharp
if (mirrorReadable && observeTail && observedOnScreen > 0)
    spaceReachedTarget = trailingSpaceAfterTrigger;   // ← 可以把 true 改回 false
```

证据只能**减少**删除数，不能增加。所以只要"镜像可读、但镜像里还没有那个空格"
（读数早于前台消化按键 / 控件只回可视线 / 控件自己 trim 尾部空白），
原生模式下就会删 5 而屏幕是 6 —— **又剩一个 `;`**，用户报的正是这个画面。
上表第 5 行就是最小复现：mirror=`;ipdv`（无尾随空格）→ 计划删 5，而原生模式下屏幕必然是 6。

> **建议：把证据改成"只许加"** —— `spaceReachedTarget = !SwallowEffective || trailingSpaceAfterTrigger`，
> 或在"镜像总长 = 触发词长度 + 1"时保留 `true`。
>
> **补充（读到 16:53:49 版文档后重估）**：实现者把这一格作为**取舍**写进了文档
> （"读到了但**没有**空格 → 不 +1"），我仍然不同意，但性质要改口径：
> 这不是"漏了一步"，而是**让弱证据推翻强证据**。原生模式下"空格上屏"由静态绑定表
> 决定，是**确定事实**；镜像只是某一时刻的快照，可能早于前台把那个空格消化进控件。
> 一旦两者不同步，代价就是症状原样复发（`;` 留下）。我无法在静态审查中证伪
> "镜像一定不滞后"，也不愿在本机真打键去撞这个窗口（会打到用户焦点窗口），
> 所以这条按**中低 + 未实测**记，建议按上面的写法改成单调（证据只增不减），
> 那样即使镜像滞后也只是"多删一个空格"（可见、可解释），不会退回"留一个 `;`"。

### 4. 大小写不敏感的连带影响 —— **通过（有一处需要写进更新说明）**

- `HasLongerCandidate` **只在 `ExpandOnSpace=false` 的"边打边判"路径被调用**
  （`Triggers.cs:817` 在它之前就 `if (opt.ExpandOnSpace) return false;`），
  所以"按空格展开"的用户完全不受影响。
- 探针：
  ```
  [ok] 敲 ;m 时会等 ;mail（既有行为）
  [ok] 敲 ;M（大写）现在也会等 ;mail —— 行为变更点
  [ok] 只有 ;m 一条时不等
  ```
  旧版本 `;M` 根本不命中任何别名（完全大小写敏感），所以"现在会等"不是回归，是同一变更的一部分。
- `GlobalSearch` 是**命令/动作搜索**，与别名判重无关；`SnippetAudit.Fix` 只从界面按钮调用
  （`HotstringView.xaml.cs:2188`），**不会在启动时静默改配置**。但用户点"体检→一键修复"时，
  `;Mail` 与 `;mail` 会被判成重复、后者被**改名**成 `;mail2` —— 这是可见的配置变更，需在更新说明里写清。
- 14 条真实别名：**拿不到用户真实清单**（见 §6），改用同形状合成清单（5 字符、`;` 前缀、互不为前缀）
  验证 `MatchSpan`：原样与大写各自命中自己、删除数 = 触发词长度，**0 次失败**。
  匹配是纯函数，结果与正文内容无关，形状等价即可。
- 遗留文档漂移：`SnippetDraft.cs:189` 注释仍写「两个触发词是否撞名：折叠后逐字相等（**区分大小写**）」，
  实现已是 `SameTrigger`（不区分）。

### 5. `TextMirror` 出口拦标题的副作用 —— **通过，有一个已知窄副作用 + 一处缓存漏洞**

- **副作用确认存在**。探针在本机实测：
  ```
  本进程前台窗口标题 = [文档 - 文件资源管理器]
  [ok] 正文恰好等于标题后缀 [件资源管理器] → 被判成窗口标题（TryReadTail 会返回 false）
  [ok] 正文 = 触发词本身不会被误判   ;ipdv → False
  ```
  判据是 `text == title || title.EndsWith(text)`（都 ≥3 字），所以"合法正文恰好是标题后缀"
  会被判成不可读。对别名展开**影响极小**（正文必须以触发词结尾，标题几乎不会以 `;ipdv` 结尾），
  但会让 `TryCommitImeComposition` / `CanHandleImeComposition` 退化成"读不到"。
- **性能：不是热路径**。`TryReadTail` 只在 token 边界（空格/回车/IME 提交且 `ShouldReadMirror`）
  与展开路径调用，不在每个按键上；`ForegroundTitle()` 走 `GetWindowText` 快路 + 250ms 缓存，
  边际成本是每 250ms 最多 4 次廉价 USER32 调用。
- **缓存漏洞（建议修）**：`ForegroundTitle()` 在"标题为空 / 读取失败"的分支**不写缓存**
  （`if (!TrySend(...)) return "";`、`if (len <= 0) return "";` 都没更新 `_titleAtMs`），
  于是前台是无标题窗口时，每次 `TryReadTail` 都会重取一次（还可再叠加 1 次同步 `SendMessage`）。
- 顺带：`TryReadTail` 出口已经拦标题，`RemoveSnippetLeftover:111`、`TryCommitImeComposition:344`、
  `CanHandleImeComposition:376`、`ApplyMirror:859`、`Triggers.cs:1410/1488` 里那 6 处
  `LooksLikeWindowTitle` 现在是**死代码**（有缓存，无害，但会误导后来人）。

### 6. `_swallowedUp` 不再记账 —— **通过**

`KeyEvents.cs:458` 改成 `if (SwallowEffective) _swallowedUp.TryAdd(vk, 0);`。
原生模式下：空格 down 没被吞（静态表无 `VK_SPACE`）、也没记账 → 抬起时
`_swallowedUp.TryRemove` 落空 → 不吞、原样放行 → **down/up 成对放行**，
不会出现"前台收到一个从未按下过的抬起"，也不会留下永远结不掉的台账。
别名路径前面还有一层 `if (_ctrlDown || _laltDown || _lwinDown || _rwinDown)` 早退，
修饰键台账在这条路上不会被写。

### 7. 隐私 / 诊断 —— **通过**

- `clp-snippet-last.txt` 全仓**只有一个写入点**（`SnippetTrace`），三个入口
  （`TraceSnippetExpand`、`RemoveSnippetLeftover` 尾巴、展开结束）全部被 `if (!SnippetTraceOn) return;` 挡住；
  `SnippetTraceOn` 是 `static readonly`，类初始化时读 `INPUTPLUS_TRACE_SNIPPET == "1"`。默认**一次都不写**。
- `CoreLog` 那一行只含判定与长度：
  `展开=<触发词> 可见= 计划删= 实发= 空格上屏= 组字= 镜像= 前长= 残留= 吞键= IME=` —— **没有用户正文**。
  唯一算"内容"的是 `展开=<触发词>`，那是配置里的别名本身，不是用户输入的正文，可接受。

### 8. 另外 5 条的小回归

| 项 | 结论 | 证据 |
|---|---|---|
| `SetLastError` 影响面 | **通过** | 全仓只有 `InputSender.IsForegroundHigherIntegrity`（`InputSender.cs:384-386`）在 `SendMessageTimeoutW` 之后读 `GetLastWin32Error`；`BlankHit`/`UiaSelectionReader`/`TextMirror`/`DialogNative` 四处只看返回值。代价只是每次调用多一次 error 捕获 |
| `ToArray()` 改变手势选择稳定性 | **通过** | 副本保持原顺序 → 选择结果不变；`--only=Gesture` 371/0、`--only=GestureCandidates` 5/0。遗留：`EnsurePattern()` 仍在**钩子线程**写共享的 `MouseGesture.Pattern`，`ToArray` 只解决"集合被改"，不解决"对象被改"（改造前就有） |
| 自检闸门收窄后 `--only=Settings` | **有问题（中低）** | 不带 `INPUTPLUS_DATA`：28/0，用例**没有把自己跳过**；带 `INPUTPLUS_DATA`（团队约定的隔离方式）：**21/1**，失败项就是 `设置破坏性用例没有在真实数据目录里跑`。闸门本身更安全了，但把"跳过"记成了"失败"，便携版用户/部署脚本会拿到 rc=1。建议改成不计入失败 |
| 诊断写盘移出热路径 | **通过** | 写盘在 `Task.Run` 里，且默认不执行（见风险点 7） |
| `TextMirror` 出口拦标题 | 见风险点 5 | — |

---

## ⑤ 文档一致性（16:53:49 版已核对，**原先的 3 处不一致已修**）

我最初读到的是 **16:48 版**文档，当时记录 3 处与代码不一致。实现者在 16:53:49 改完后，
我按冻结快照逐条复对（`docs/fix-alias-2026-12-03.md` = `0c1ee316…`）：

| 原记录 | 16:53:49 版实况 | 判定 |
|---|---|---|
| ② 写 `!SwallowEffective && SpaceBecameChar(...CurrentImeNativeMode())` | 已改为 `bool spaceReachedTarget = !SwallowEffective;`，并加 ⚠ 段说明"按 `IME_CMODE_NATIVE` 打补丁是错的、已删"（`grep` 三个符号在 `src/InputPlus` **零命中**） | **已修** |
| ③ 表格"读不到正文 + 中文模式 → 不 +1"这一格 | 整表删除，替换为 §"已知残留风险"（如实写明 `+1` 的例外：组字串读不到 + 空格被拿去提交组字 → 可能多吃一个字） | **已修，且比原表格更诚实** |
| ⑤ 文件清单列 `SpaceBecameChar`、`--only=Alias 103 项` | `SpaceBecameChar` 已移除；`ImeNativeMode` 标注"仅诊断，不参与判定"（确在 `Triggers.cs:1183`）；数字改为 **100 项**，与我实测一致 | **已修** |

**仍然存在的两处小漂移（不阻塞）**：

1. `Core/Settings/SnippetDraft.cs:189` 的注释还写着「两个触发词是否撞名：折叠后逐字相等（**区分大小写**）」，
   而实现已是 `SnippetMatcher.SameTrigger`（不区分）—— 代码注释与代码本身不一致。
2. 文档 §② 第 5 条写"补删（自愈）加**总额**上限：一次展开最多再删'触发词长度'个字"。
   这个"总额"只覆盖补删那一半；主删 + 组字路径并不受它约束（见 §4 风险点 2）。措辞建议改"补删额度"。

---

## ⑥ 未覆盖 / 需人工确认

| # | 项 | 为什么没做 | 建议 |
|---|---|---|---|
| 1 | **屏幕级最终效果**（记事本里真打 `;ipdv` + 空格） | 本机有 InputPlus 实例常驻占着键盘钩子，真打会往用户当前焦点窗口注入按键，不安全 | **需人工 1 分钟**：记事本里打 `;ipdv` + 空格，期望屏幕只剩正文；`INPUTPLUS_TRACE_SNIPPET=1` 时日志应出现 `空格上屏=True 计划删=6 吞键=被丢弃` |
| 2 | 用户真实的 14 条别名逐条可达 | 真实 `settings.json` 不在仓库里（`artifacts/verify/*` 里没有 Snippets） | 用同形状 14 条合成清单替代验证（纯函数，形状等价）；如需逐条确认，请提供触发词清单 |
| 3 | `IsForegroundHigherIntegrity` 的实际返回值 | 需要一个**管理员权限**的前台窗口才能观察到 `LastError == 5` | 人工：以管理员开一个记事本，看 `IsForegroundHigherIntegrity()` 是否返回 true |
| 4 | 中文输入法组字现场（`取消/提交/回删` 三格） | 自检全程 `DryRun`，一个键都不发；真机需要真实输入法 + 真实输入框 | 人工：中文模式下打 `；ipdv` + 空格，看是否只剩正文 |
| 5 | 管理员模式下的注入下沉（顺序风险，见风险点 1 的例外） | 需要提升权限进程 + 钩子宿主同时在线 | 低优先级，记入后续项 |

---

## ⑦ 建议的最小改动（按性价比排序）

1. `Bindings.cs:484-485`：证据只许加不许减
   `spaceReachedTarget = !SwallowEffective || trailingSpaceAfterTrigger;` —— 直接堵住"原症状复发"那条路。
2. `Bindings.cs:553`：`inserted < deleteCount` 时补删一次（`TapAll(0x08, deleteCount - inserted)`），
   或至少 `CoreLog.Warn`。当前是静默少删。
3. `SelfTest.Settings.cs:978-983`：把闸门的 `Check(..., false, ...)` 改成"跳过"语义（不计入 `_failed`）。
4. `TextMirror.ForegroundTitle()`：标题为空时也写缓存（`_titleCache = ""; _titleAtMs = now;`）。
5. 删掉 6 处已被 `TryReadTail` 出口覆盖的 `LooksLikeWindowTitle` 调用，并修 `SnippetDraft.cs:189` 的过期注释。
6. ~~更新 `docs/fix-alias-2026-12-03.md`~~ —— **已由实现者在 16:53:49 完成**，核对通过（见 §5）。
   仅剩文档 §② 第 5 条"补删加**总额**上限"的措辞建议改成"补删额度"。

---

## ⑧ 第 2 轮：快照、命令、原始输出

### 8.1 快照（源码 17:07:30 采集；构建 17:08:14 结束后再次校验，**逐个 OK、无一变动**）

```
d27b55cd423c8c6aa60c4a273b7571fa  Core/Input/HotkeyEngine.Bindings.cs
f990f6103850c4d36b38f89a338659a1  Core/Input/HotkeyEngine.Triggers.cs
8664f0e0345f91c4d2a22644f7c1db50  Core/Input/HotkeyEngine.KeyEvents.cs
942eef935c924c5a858612d8a61c9f49  Core/Input/InputSender.cs
1e05f87756cdb5a6263714ae01d85bf8  Core/Input/TextMirror.cs
4d753652d43c8f0c96a0342645446313  Core/Input/SnippetMatcher.cs
77fa4b93ef2170c508a8f672ebbd2b55  Core/Interop/NativeMethods.cs
b715d42a170b573902d96cac95295710  Core/Settings/SnippetDraft.cs
f2c547934b98cdeb632d6efba38df487  Core/Settings/SnippetAudit.cs
b0a3ea81f7995f69d64c6191f3e47061  UI/GestureService.cs
e7e459be78ea03778205ce8ceb8ea948  SelfTest.cs
026e39f99e16db94b1df929482b8632d  SelfTest.Alias.cs
14007be279c037e1a180e10f7e6506d9  SelfTest.Settings.cs
211d9b182edc9859ddc284b3b7161274  SelfTest.Startup.cs
acd6427429a6a949fb75585c3012f8c8  SelfTest.SnippetBuffer.cs
a719ca198b8e8470671de4d9d28a206b  SelfTest.SnippetDraft.cs
```
产物：`InputPlus.dll` = `813072731f0b0b260c3387c482f5f8e5`（17:08:14）、`InputPlus.exe` = `fb3ca863…`。

**三件套核对（team-lead 要求）**：`src\InputPlus\bin\Debug\...\InputPlus.dll` 的 md5 = `813072731f0b0b260c3387c482f5f8e5`，
**与我自己 build 出来的 DLL 逐字节相同**（同为 17:08 那一版）。所以：
- "源码 → 产物"这条链没断（不是"源码改了产物没重建"）；
- `bin` 的 DLL（17:08:30）**晚于**源码最后修改（17:06:59），没有时间倒挂；
- 单文件 `publish` 出来的 `InputPlus.exe` 的 md5 与他那份不同 —— 实现者说的"PE 头带时间戳、不保证逐字节可复现"**是对的**，
  所以验收口径钉在**源码 md5 + 非单文件 DLL md5**上，不拿单文件 exe 的 md5 判等。

（`docs/fix-alias-2026-12-03.md` 在我 build 之后又被更新到 `6729a91e…`（17:08:48）—— 只影响文档，不影响二进制；
我按该版复核过：`SpaceBecameChar` 零命中、`--only=Alias` 写 **123** 与实测一致、4 条修复均已写入、
且它自己标注了 `TestAliasSpaceSwallow` 是"非端到端"。）

### 8.2 命令

```
# 1) Release（强制全量，避免增量 no-op 掩盖告警）
dotnet build src\InputPlus\InputPlus.csproj -c Release --no-incremental
  → 104 个警告 / 0 个错误 / 00:00:40.94

# 2) Debug（输出到临时目录：bin\ 下那份 exe 被用户运行中的实例锁着）
dotnet build src\InputPlus\InputPlus.csproj -c Debug -o %TEMP%\qa-r2-build
  → 104 个警告 / 0 个错误 / 00:00:44.36

# 3) 探针只对上面那份产物跑（先拷 dll 再 --no-build，避免测到旧二进制）
  → 被加载程序集 InputPlus.dll md5=81307273… mtime=17:09:02，探针失败 0 项

# 4) 子集自检（每个进程单独起、跑完即退）
  --only=Alias 123/0   --only=Snippet 224/0   --only=SnippetDraft 35/0   --only=SnippetBuffer 27/0
  --only=Gesture 371/0 --only=GestureCandidates 5/0 --only=Settings 28/0 --only=Startup 89/0 --only=Input 108/0

# 5) 全量
  --selftest → 通过 7918 项，失败 0 项，rc=0

# 6) 闸门三态（团队口径）
  INPUTPLUS_DATA=<临时目录> --selftest --only=Settings
  → rc=0；[SKIP] 设置破坏性用例没有在真实数据目录里跑；==== 通过 21 项，失败 0 项，按设计跳过 1 项 ====
```

### 8.3 五个重点逐条的原始证据

**① `spaceReachedTarget` 不可能被置假**
- grep：全仓 `ResolveSpaceReachedTarget` 只有 **1 处调用**（`Bindings.cs:506`），
  `spaceReachedTarget` 的唯一赋值点就是它（另一处是 `Triggers.cs:715` 的初值 `!SwallowEffective`）。
  **没有任何调用点绕开函数、自己用 `||`/`&&` 拼。**
- 自检 16 组合矩阵全 PASS，含：
  ```
  [PASS] 空格证据：原生模式下 16 格全为 true（镜像永远不能把它改回 false）
  [PASS] 空格证据：QA 的复现场景（镜像=`;ipdv`、原生模式）最终删 6
  [PASS] 空格证据：粒度没丢 —— 删几个仍然按数字算（observed=3 → 4）
  ```
- 我的探针（独立反射调用同一个二进制）：
  ```
  [ok] 原生模式（swallowEffective=false）下无论镜像怎么说，判定恒 true  —— 0 处被置假
  [ok] 托管模式 + 镜像显示没有空格 → false（+1 不生效）
  [ok] 【①的回归锁】原生 + 镜像可读(;ipdv, 无空格) → 计划删 6（第1轮是 5）
  ```

**② 补发一次 + Warn**（`Bindings.cs:588-607`）
```
[PASS] 补发：首次请求 6、补发请求 2（应为 6 → 2）
[PASS] 补发：主回删只请求了一次大批量（不在发不出去的地方死循环）
[PASS] 补发：记账按真的发出去的下数 = 6，不重复计
```
用例用 `InputSender.TapAllForTest` 这个缝构造"SendInput 只插进去一部分"，**不是**靠读代码推断。

**③ 组字上界**（`CapComposingDeletes` + `MaxDeletesOverConsumed = 1`）

> **读到这里先别误会**：`DecideComposingDeletes(committed=12, prefix=1, consumed=5)` **直调仍然返回 13**。
> 这是**有意保留的历史行为**（纯函数"照实算"），上界由**调用点**的 `CapComposingDeletes` 施加，两者组合才是 6。
> 换句话说：**"纯函数保持无界，上界在调用点"** —— 不是没修。

```
[ok] 组字路径：committed=12 + 前缀 1、consumed=5 → 经 CapComposingDeletes 夹到 6  —— DecideComposingDeletes=13 → 截断后 6
[ok] 截断后仍 ≥ 触发词长度（不能反过来少删：正文已上屏却没删净）  —— 截断后 6
[ok] 上界不夹坏小数目：计划 1、consumed 5 → 仍是 1
[ok] 上界不夹坏正常路径：计划 5、consumed 5 → 仍是 5
```
截断时 `CoreLog.Warn($"[片段] 组字回删被截断：计划 {x} → {y}（提交/前缀/触发词长度）")`。

**后续项（不阻塞本轮）**：这种"约束放在调用点"的写法，风险是**将来新增调用点会绕过安全阀**。
建议后续把上界并入纯函数签名（例如 `DecideComposingDeletes(..., int consumedLength)` 内部自己夹），
让"算出来的数"和"能删的数"不可能分开。本轮不改：保持"算法值可断言、安全阀可断言"这两层反而更清楚，
且当前只有 1 个调用点（`Bindings.cs:552-559`），暂不存在绕过风险。

**④ 闸门三态**：见 8.2 第 6 条（rc=0 / 21 过 / SKIP 1），且 `Skip()` 只 `_skipped++`，
`return _failed == 0 ? 0 : 1` —— SKIP 不参与退出码。

### 8.4 这轮暴露的两个"验证环境"问题（供后续复验参考，非产品缺陷）

1. **源码与 `bin` 产物不同步**：`Bindings.cs` 17:03:36 / `bin\...\InputPlus.dll` 17:01:40。
   我探针一度加载到 17:01 的中间版（`ResolveSpaceReachedTarget` 还是 4 个 bool 的旧签名），
   在"原生+镜像可读+无空格"下返回 false，差点误判成实现写成 `&&`。**那批读数已作废、未进本报告。**
   → 现在探针启动即打印被加载程序集的 md5/mtime，报告里同时钉源码 md5 与产物 md5。
2. **快照声明晚于落盘**：实现者第一次给的"17:02:42 快照"的 md5 表里，有 5 个文件在声明之后
   （17:03:21 / 17:03:42 / 17:04:18 / 17:04:18 / 17:05:09）又改过。第 2 轮我改成
   **"构建前后各采一次 md5、逐个比对"**，才敢出结论。
3. 附带一条自查：我自己的探针也踩过两个坑（`System.IO` 未引用；按参数名装配实参时
   `trailingSpaceAfterTrigger` 含 "trigger" 被错映射成 `triggerVisible`）。两处都修好后重跑才是上面的数字 ——
   **探针自身的 bug 同样会"判红产品"**，所以探针结论必须能对应到源码行。

### 8.5 标题守卫现在是"单一出口"，且没有旁路（第 2 轮新增复核）

第 2 轮里 6 处 `LooksLikeWindowTitle` 冗余调用被删掉了，所以必须重新确认"守卫没漏"：

```
# ① 全仓还有谁直接读控件文本（会绕过 TryReadTail 出口的守卫）
grep -rn "NativeMethods.WM_GETTEXT|WM_GETTEXT," --include=*.cs src/InputPlus | grep -v TextMirror.cs
  → 零命中（只剩注释里提到 WM_GETTEXT 的历史说明）

# ② 读正文的调用点是否全部走 TryReadTail
grep -rn "TextMirror.TryReadTail" → 10 处，覆盖 Bindings 5 处 / Triggers 4 处（含 ApplyMirror、补删、组字提交、CanHandleImeComposition）

# ③ 守卫本体只剩一处
LooksLikeWindowTitle：TextMirror.cs:72（TryReadTail 出口） + 定义 :101 —— HotkeyEngine.*.cs 已零命中
```
→ **结论：守卫是单一出口，没有第二份判据、也没有旁路。** 这比我第 1 轮"保留冗余更好"的判断更干净：
我当时担心"删错一次就是缺陷 1 复发"，现在的前提是"**没有第二条读正文的路**"，
而这条前提我用上面三条 grep 证过了，所以删得安全。

第 1 轮那条实测在新快照上**仍然成立**（同一份产物上重跑）：
```
本进程前台窗口标题 = [文档 - 文件资源管理器]
[ok] 正文恰好等于标题后缀 [件资源管理器] → 被判成窗口标题（已知窄副作用）  —— True
[ok] 正文 = 触发词本身不会被误判  —— False
```

---

## ⑨ 结构性盲点：`DryRun` 让"依赖真实注入的分支"不可测（**本项目自检体系的通病，不是某个人的错**）

这一轮最有价值的发现不是某个缺陷，而是**"自检全绿 ≠ 功能可用"在这里有一条具体的、可复现的机制**。

### 9.1 机制

```
App.xaml.cs:546   if (CliFlags.NeedDryRun(e.Args)) InputSender.DryRun = true;   // --selftest 走这条
ExpandSnippet     bool observeTail = !InputSender.DryRun;                      // → 自检里恒 false
                  if (mirrorReadable && observeTail && observedOnScreen > 0) …  // → 这一支永不执行
InputSender.SendCount  if (inputs.Length == 0 || DryRun) return inputs.Length;  // → 永远"全成功"
```
后果有两层，**第 2 层才是致命的**：

1. **依赖"观察控件文本"的分支不可测**：`observeTail=false`，`observedOnScreen` 那条路在自检里从不生效；
2. **依赖"注入返回值"的分支不可测**：`SendCount` 在干跑下直接假装全成功，
   于是"少发 → 补发 → 再判"这类**只有真机才会走**的代码，自检里一行都跑不到。
   → 任何"失败自愈"逻辑在自检里都是**恒绿**的，不管它写没写对。

这正是本次缺陷能活这么久的原因：用户一直在报"触发符号留着"，
而自检 7000+ 项全绿 —— 因为自检从来没走过那条路。

### 9.2 为什么这次能测到了

不是靠"多写用例"，而是**把判定从"副作用路径"里拽出来变成纯函数 / 可注入缝**：

| 原来不可测的东西 | 改成 | 谁能测 |
|---|---|---|
| `spaceReachedTarget` 的赋值（内联、且被 `observeTail` 挡住） | `ResolveSpaceReachedTarget(...)` 纯函数 | 自检 16 组合 + 我的反射探针 |
| "SendInput 只插进去一部分" | `InputSender.TapAllForTest` 注入缝 | 自检断言 `6 → 2`、只补一次 |
| "删几个" | `PlannedDeletes` / `DecideDeleteCount` / `CapComposingDeletes` 纯函数 | 自检 + 探针双重 |

### 9.3 建议（给交付说明用）

1. **凡是"只在真机上才走"的分支，必须留一个纯函数或注入缝**，否则该分支等价于**没有测试**。
   判定标准可以很土：**"这次修复如果改坏了，自检会不会变红？"** 不会红的，就是没测到。
2. 自检报告里应当能区分三种状态：`PASS` / `FAIL` / **`SKIP（按设计跳过）`**。
   本轮之前"跳过"被记成 FAIL（`--only=Settings` 带 `INPUTPLUS_DATA` 时 rc=1），
   这轮加了 `SelfTest.Skip()`，方向对了 —— **但 `DryRun` 造成的不可测仍然是"隐式跳过"，报告里看不出来**，
   这是下一层要补的（建议：在自检报告里固定打一行"本次 `DryRun=true`，以下分支未执行：…"）。
3. 不要把 `TestAliasSpaceSwallow` 当端到端证据引用：它断言的是**计划值/请求序列**。
   屏幕级必须人工，见 §6.

---

# ⑩ 第 3 轮：预装吞空格（2026-12-03 第二次返工后）

> 范围：`PlannedDeletes` / `ResolveSpaceReachedTarget` 删除 + `MaxDeletesOverConsumed = 0` + 新增 `HotkeyEngine.SpaceArm.cs` 预装吞空格。
> 方式：只读代码链 + **独立构建** + 子集/全量自检。**没有启动带钩子的真机实例**（会在本机装全局键盘钩子并吞物理键，不适合在核查机上做）。
> 本轮源码快照：`git HEAD = bfbd9f7`，工作区 `M/D` 未提交（详见 ⑩.8）。源码摘要 md5 = `e28f15edf8a3e54a56914bc43f638d7f`（673 个 cs/xaml/csproj 按路径排序后内容拼接）。

## ⑩.0 八条速览

| # | 验的项 | 结论 |
|---|---|---|
| 4 | **宿主模式 arm 是否生效** | ✅ **生效**（写掩码的进程 == 持钩子的进程），证据链见 ⑩.4 |
| 1 | 10 条 disarm 路径 | ✅ 全部接上，**全部同步撤**（`SetSwallowMaskNow` 直写），无"下次再撤"；表见 ⑩.1 |
| 2 | 补发恰好一次 | ✅ 自检用 `TapAllForTest` + `SwallowMaskWriterForTest` 断言 0/1/1 次；结构上唯一补发点在 `OnKeyEventCore` finally |
| 3 | `deleteCount > consumed` | ✅ 单次展开 ≤ consumed（两处硬夹）；⚠ **但** `RemoveSnippetLeftover` 另有独立预算 = consumed，最坏总退格 ≈ 2×consumed（口径问题，见 ⑩.3） |
| 5 | 直写掩码 vs 全量推表 | ✅ 直写会同步 `LastMask`（`NativeHook.cs:370`），全量推表前合并 `_swallowExtraVk`（`Layers.cs:202`），不会互相抹掉；纯函数有自检 |
| 6 | 2s 看门狗 | ✅ 到期即撤；触发源有两处：宿主 20ms `Timer` → `TickHold`，主进程 20/250ms `DispatcherTimer` → `CheckHoldThreshold`（都进 `SpaceArm.cs:296`） |
| 7 | 正常打字不受影响 | 🟡 代码路径成立（退格/删除后重算、禁用后不匹配→撤装），但**自检缺 2 条针对性断言**（见 ⑩.7） |
| 8 | 构建 / 自检 / md5 | ✅ 0 error；**Debug 112 警告 / Release 104 警告**（"104"只对 Release 成立）；`--only=Alias` **135/135**；全量 **7966/7966**；md5 见 ⑩.8 |

## ⑩.1 十条 disarm 路径 → 调用点 → 同步/排队

所有路径最终都走 `DisarmSnippetSpace(reason)`（`SpaceArm.cs:190-210`）→ `SetSwallowExtraVk(-1)`（`:223-237`）→ `NativeHook.SetSwallowMaskNow(0x20, 0)`（**同步原子写**，`NativeHook.cs:354-378`）。**没有一条走 `ScheduleSwallowTablePush` 那种排队路径。**

| # | 触发场景 | 调用点（file:line） | 同步? | 备注 |
|---|---|---|---|---|
| ① | 按下任何**非空格**键 | `HotkeyEngine.KeyEvents.cs:148-151` | 同步 | 在 `OnKeyEventCoreInner` 所有分支之前 |
| ② | 带修饰键的键（Ctrl/Alt/Win + Space 的系统语义） | `KeyEvents.cs:508-517` | 同步 | 与①是两条独立判据（空格本身可被修饰） |
| ③ | 2s 看门狗到期 | `SpaceArm.cs:296-300`，调用自 `KeyEvents.cs:112` + `HotkeyEngine.cs:769` | 同步 | 周期源：宿主 20ms `Timer`（`HookHost.cs:304-307`）/ 主进程 `DispatcherTimer` 20/250ms（`HotkeyEngine.cs:705-720`）；**不是"等下一次按键"** |
| ④ | 换输入框/换焦点 | `Triggers.cs:1030-1039` | 同步 | 清缓冲同时撤装 |
| ⑤ | 设置重载 | `SpaceArm.cs:251-254`（对象变了）+ `:337 NotifySettingsReloaded`；宿主发现 settings.json 变化后调 `engine.NotifySettingsReloaded()`（`HookHost.cs:341-348`） | 同步 | 宿主和主进程两条重载路都接上 |
| ⑥ | 钩子重装 / 交还宿主 | `HotkeyEngine.cs:419`、`:1275`、`:1295` | 同步 | 经 `ResetTriggerState` 第一行，且在早退之前 |
| ⑦ | 暂停 / 挂起 / 录键 / 退出 | `HotkeyEngine.cs:335`(Enabled) / `:350`(Suspended) / `:474`(CaptureMode) / `Bindings.cs:1208`(Dispose 引擎退出) | 同步 | `Dispose` 那条是"托盘重启/宿主重启"的窗口 |
| ⑧ | 附加菜单/弹出物独占键鼠 | `KeyEvents.cs:287-293` | 同步 | 菜单里空格是确认/翻页键，必须放行 |
| ⑨ | 钩子吞不住键 / 注入熔断 | `KeyEvents.cs:303-306` / `:327-330` | 同步 | fail-open |
| ⑩ | 这个键被配成触发键 / 进入层模式 | `KeyEvents.cs:407` / `:557` | 同步 | 层内空格可能有绑定 |
| 补 | 缓冲区尾巴不再是可用触发词 | `SpaceArm.cs:272-274`（每个可打印字符 `Triggers.cs:856`、退格 `:820`、删除 `:826`、回读覆盖后都调） | 同步 | 这条是"退格把触发词删掉"的兜底 |

> 并发说明（审查过，不构成"空格永久消失"）：`ArmSnippetSpace` 先置 `_snippetSpaceArmed=true` 再写表；`DisarmSnippetSpace` 先清标志再写 0。最坏交错只会落到"armed=true 但表已清零"→ 多一个空格（观感），**不会**落到"表=0xFFFF 但没人认领"（数据/可用性事故），因为清 0 只发生在观察到 wasArmed=true 之后，而 Arm 只有在观察到 false 时才写 0xFFFF。

## ⑩.2 补发恰好一次

- 唯一补发点：`KeyEvents.cs:106` 先取"这颗空格进门前是否已预装"（必须在 `CheckSnippetSpaceWatchdog()` 之前取，`:112`），`:114-126` 的 `finally` 里 `if (spaceSwallowedByTable && !swallowed) ReinjectSnippetSpace(...)`。
- `swallowed` 初值 `false` → 判定中途抛异常也会补；`ReinjectSnippetSpace`（`SpaceArm.cs:315-329`）用 `InputSender.TapAll(VkSpace, 1)`，**只发 1 次点击**，失败只 `CoreLog.Warn`，没有重试循环。
- 自检证据（`TestAliasSpaceSwallow`，本次实跑 PASS）：
  - 命中：`原生模式：命中后不补发空格` + `命中后立刻撤掉预装`
  - 未命中：`补发：**恰好**补 1 颗空格（不是 0 也不是 2）` + `补的是 1 次点击`
  - 中途撤离：`换焦点：恰好补 1 颗空格（被吞的那颗要还回去）`
  - 托管模式：`从不需要补发空格`

## ⑩.3 删除数上界（**口径要改**）

- 单次展开的计算值**已被两处硬夹**：
  - 组字：`CapComposingDeletes(planned, ConsumedLength)`（当前 `Bindings.cs:878-879`），`MaxDeletesOverConsumed=0`。
    **17:47 已按本轮预检把 `Math.Max(1, consumedLength)` 改成 `Math.Max(0, consumedLength)`** —— 原文靠"`ConsumedLength` 恒 ≥ 1"这个外部假设才等价，现在按函数承诺字面成立，并补了 `CapComposingDeletes(5,0)==0` 的自检。这条是我这轮唯一直接促成的产品代码改动。
  - 统一兜底：`if (deleteCount > Math.Max(0, match.ConsumedLength)) deleteCount = ...`（`Bindings.cs:580-589`），对组字和非组字都生效。
  - ⇒ **`deleteCount ≤ consumed` 成立**（第 2 轮那条"组字能删到 13"的路径已被 `CapComposingDeletes` 收敛）。
- ⚠ **但"整次展开的总退格 ≤ consumed"不成立**：`RemoveSnippetLeftover`（`Bindings.cs:60-128`）在"回读发现触发词残留"时会**额外**补删，预算 `budget = foldedTrigger.Length`（`:75`），最多再删 consumed 个。最坏总退格 ≈ `consumed（主删）+ consumed（自愈）`。
  - 这是**自愈语义**（只在前一次删除没落地时才触发），不是多删正文；但**验收口径必须写成"计划删除数 ≤ consumed；自愈补删另有 ≤ consumed 的预算"**，否则"上界 = consumed"是错的。
  - 9.2 节里 `ResolveSpaceReachedTarget` 那一格已随函数删除，本条现在是**唯一的额外删除源**。建议在自检里加一条"主删 + 自愈总和 ≤ 2×consumed 且自愈仅在回读残留时触发"。

## ⑩.4 【重点】宿主模式下 arm 究竟是谁写的掩码

**结论：arm 一定发生在"持有钩子的那个进程"里，默认宿主模式下就是 `--hookhost` 子进程。** 四条代码证据串起来：

1. 默认启动先拉宿主，成功则主进程**不装钩子**：
   `AppHost.cs:501` `bool hookHostReady = StartHookHost();` → `:507` `Engine.Start(installHook: !hookHostReady);`
2. 非中继宿主里**构造并 Start 了引擎**（钩子在这里）：
   `HookHost.cs:154` `engine = new HotkeyEngine(...)`；`HookHost.cs:298-300` `else { engine.Start(); ... }`。
   宿主还自己驱动长按/看门狗：`HookHost.cs:304-307` 每 20ms `engine.TickHold()`。
3. 中继模式（主进程是管理员）则**故意不交钩子**：
   `AppHost.HookHost.cs` 中「返回值 false 是有意的：调用方据此让本进程继续装钩子」→ 主进程 `installHook:true`；
   同时宿主侧 `HookHost.cs:283-297` 只发 `READY`，**不 `engine.Start()`**，即中继宿主根本没有可 arm 的引擎。
4. 主进程在宿主模式收到的按键镜像**只用于显示**，不会 arm：
   `HotkeyEngine.Remote.cs:13` 注释「这些成员只用于**显示与健康度统计**，吞键决策全在宿主那边」；`:33-37` `ApplyRemoteKey` 只 `Interlocked.Increment` + 触发 `KeySeen`。
   即使主进程真的走到 arm，`NativeSwallowTable => _hook.NativeMode`（`SpaceArm.cs:109`）在"没装钩子"时为 false → `RefreshSnippetSpaceArming` 在 `:264-268` 直接撤装返回，不会写表。

**没有做真机运行探针的原因**：跑 `--hookhost` 会在这台核查机上装全局键盘钩子并可能吞物理空格，属于会干扰用户机器的操作，未做。上链是**静态但闭合**的证据；如需运行期铁证，建议在用户机做 ⑩.9 的人工 6 步，并看"预装吞空格"日志出现在 **hookhost.log**（而不是 app.log 的主进程段）。

> 另注：`SwallowMaskWriterForTest` 探针的是**下发动作**，不是"原生层真的吞了"。自动化只能证明"表被写/被撤"，**物理空格是否被吞必须人工**——与第 2 轮 §9 的口径一致。

## ⑩.5 直写掩码 vs 全量推表（不打架）

- 直写：`NativeHook.SetSwallowMaskNow` 写完 `SetMask` 后**同步** `LastMask[vk] = want`（`NativeHook.cs:367-371`）——差分表不会因此变脏。
- 全量推表：`PushSwallowTableToNative` 构建完 `masks` 后先 `MergeSwallowExtra(masks, _swallowExtraVk)`（`Layers.cs:202`）再 `NativeHook.PushSwallowTable`，所以：
  - arm 期间层切换/菜单弹开重推 → 空格仍是 `0xFFFF`（合并进来）；若 `LastMask` 已是 `0xFFFF` 则跳过写（表本来就对）。
  - disarm 之后重推 → `want=0` 且 `LastMask=0`（直写时已同步）→ 一致；
  - 即使将来 0x20 又是绑定键，`LastMask` 也被直写同步成 0，重推会算出 `0xFFFF≠0` 并重新写回。
- 自检覆盖纯函数：`并表：空格以 0xFFFF 并入` / `绑定键一位都没动` / `已有空格掩码按位或成全吞` / `撤装：-1 不往表里加任何东西` / `撤装：非法 vk 不动表`。
- **未覆盖**：层切换/附加菜单的**集成**重推（需要真原生表）。按代码推演无冲突，标记为"静态通过、运行期未测"。

## ⑩.6 看门狗

- 常量 `SnippetSpaceArmTtlMs = 2000`（`SpaceArm.cs:63`），纯函数 `SnippetSpaceArmExpired`（含时钟回拨也判到期，`:132-133`）。
- 触发源不是"等下一次按键"：宿主 20ms `Timer`（`HookHost.cs:304-307`）与主进程 `DispatcherTimer`（20ms 活跃 / 250ms 空闲，`HotkeyEngine.cs:705-720`）都会进 `CheckHoldThreshold` → `CheckSnippetSpaceWatchdog`（`HotkeyEngine.cs:769`）。
- 所以最坏撤装时刻 ≈ 2000 + 一个 tick（宿主 ≤20ms / 主进程 ≤250ms）。
- 自检：`1999ms 不算到期` / `正好 2000ms 到期` / `时钟回拨也算到期` 全 PASS。
- "撤销后立即打空格能正常出空格"：撤销后表=0，空格直接放行；自检 `撤装：之后按空格不预装、也不补发` PASS。

## ⑩.7 正常打字不受影响（**有一处覆盖缺口**）

代码路径成立：
- 退格/删除 → `RefreshSnippetSpaceArming`（`Triggers.cs:816-828`）→ 若尾巴不再匹配，`SpaceArm.cs:272-274` 撤装（表写 0）→ 空格正常。
- 别名被禁用 → `SnippetMatcher.MatchSpan` 不再命中（`IsValidTrigger`/`Enabled` 过滤）→ 同样走 `:272-274` 撤装。
- "命中但没预装"（设置刚重载/下发失败）→ 照旧展开、只 Warn（`Triggers.cs:737-740`），**不为了抹空格多删字**。

**缺口**：自检里**没有**针对这两条的直接断言。`⑦ 暂停/退出` 那段虽然按了 5 次退格，但目的是清缓冲，没有断言"退格后 `SnippetSpaceArmedForTest == false` / 掩码写回 0"；也没有"禁用别名后打空格"的用例。
建议补 2 条（不阻塞本轮结论）：
```csharp
// 退格把触发词删掉 → 必须撤装、且表写回 0
foreach (var _ in Enumerable.Range(0, 5)) { e.SimulateKey(0x08, true); e.SimulateKey(0x08, false); }
Check("退格删掉触发词后不再 armed", !e.SnippetSpaceArmedForTest && e.SnippetSpaceExtraVkForTest == -1);
// 禁用别名后打触发词不再预装
s.Global.Snippets[0].Enabled = false; e.NotifySettingsReloaded(); TypeTrigger(e);
Check("禁用别名后不预装", !e.SnippetSpaceArmedForTest);
```

## ⑩.8 构建 / 自检 / md5

| 项 | 结果 |
|---|---|
| `dotnet build -c Debug -t:Rebuild` | **0 error / 112 warning** |
| `dotnet build -c Release -t:Rebuild` | **0 error / 104 warning** |
| `--selftest --only=Alias` | **通过 135 项，失败 0 项**（5 个用例方法） |
| `--selftest`（全量） | **通过 7966 项，失败 0 项**，退出码 0 |
| `dotnet publish ... -o out-test/publish-qa` | 成功，单文件 19,374,117 B |

> ⚠ 两个数字与实现者的说法有出入，**以实测为准**：`--only=Alias` 是 **135**（不是 132）、全量是 **7966**（不是 7936）。警告数 "104" 只在 **Release** 成立，**Debug 是 112**（Debug 多 8 条，通常是非优化配置下多出来的可空性/用未赋值告警；若要写进交付说明，建议写"Release 104 / Debug 112"）。

md5 三件套（本次构建）：
```
源码摘要  e28f15edf8a3e54a56914bc43f638d7f   (673 个 cs/xaml/csproj 排序拼接; HEAD bfbd9f7 + 未提交改动)
Release DLL  065da0759491034b5e268e5ecbd5e2ed
Release exe  fb3ca8638163147080a91756ccd7bb82   (bin\Release\...\win-x64\InputPlus.exe, 215040 B)
publish exe  49fa538101168e6bbf37e3ca408525f0   (out-test\publish-qa\InputPlus.exe, 19,374,117 B)
Debug DLL    5e976962c9b9f83d7f4ebfe07c4f96dc
```
**前提我接受**：DLL md5 **不是**稳定性判据 —— 同源码重编两次 md5 就会变（本轮亲眼看到：17:51 的 DLL `aa63cf…` 在 publish 重编后变成 `065da0…`）。只有"源码摘要"能回答"代码变没变"。publish 单文件 md5 也依赖打包时间戳，只有同一台机同一次产物内可比。

## ⑩.9 屏幕级人工 6 步（自动化覆盖不了，必须人工）

前置：用本轮 publish 的 exe，正常启动（托盘），确认**钩子宿主起来了**（设置→按键「测试」页有实时流水；或退出后用第 6 步导出的日志里 `hookhost.log` 段有 `钩子宿主启动：…；钩子模式`）。
日志：`InputPlus.exe --export-log %TEMP%\ip-log.txt`（把 app.log/hookhost.log 解密成明文；搜 `[片段]`）。

1. **基线**：记事本里打 `abc`，按空格 → 必须出 `abc `（一个空格，不多不少）。
2. **命中**：打 `;ipdv`（前缀+4 字母），**先别按空格**，停 1 秒；再按 1 次空格 → 必须展开成"身份证"，且**光标前没有多余空格**；日志里应有 `[片段] 预装吞空格：缓冲区命中 ;ipdv` 且随后 `撤掉预装吞空格（预装后按了空格且命中，交给展开）`。
3. **看门狗**：再打 `;ipdv`，**等 3 秒以上**再按空格 → 必须打出**一个空格**（别名不展开）；日志里应有 `撤掉预装吞空格（看门狗 2000ms 到期）`。
4. **退格**：打 `;ipdv`，按 5 次退格清掉，再按空格 → 必须出一个空格；日志里应有 `撤掉预装吞空格（缓冲区尾巴不再是可用触发词）`。
5. **修饰键**：打 `;ipdv` 后按 `Ctrl+Space` / `Alt+Space` / `Win+Space` → 输入法切换/窗口菜单/系统表情必须照常；日志里应有 `撤掉预装吞空格（带修饰键的键…）`。
6. **中文组字 + 换焦点**：中文输入法下打 `;ipdv` 再按空格 → 展开且**不多删正文字**；然后在 A 窗口打 `;ipdv`、点进 B 窗口再按空格 → B 窗口必须出一个空格。日志里搜 `补发空格`、`命中 … 但空格没有预装（原生模式）`（后者出现即代表有一次"漏吞"，要把现场记下来）。
判据：**任何一步"按空格没反应"都算阻断缺陷**，其余（多一个空格/别名没展开）算观感缺陷。

