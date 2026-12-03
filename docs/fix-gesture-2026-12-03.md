# 手势三项修复（未识别停留 / 去重策略 / 去重覆盖到全路径）

日期：2026-12-03
性质：**改产品代码**（C#/WPF，`src/InputPlus/**`）+ 新增自检用例；**未改用户配置**
上游核查：`docs/analysis-gesture-2026-12-03.md`（只读取证）
构建：`dotnet build -c Debug` / `-c Release` 各 **0 error**，104 warning（既有基线，未增减）

---

## 0. 一句话结论

| # | 用户反馈 | 真因 | 本次改动 |
|---|---|---|---|
| 1 | 未识别的手势轨迹变灰后停留太久 | `UnrecognizedFlashMs = 500`（一条路径**没有淡出动画**，停留时长＝这一个常量） | 500 → **250** |
| 2 | 画「关闭」却提示「休眠」、疑似有重复手势 | 「关闭/休眠」已被 2% 去重修掉；真正没修的是**去重只挑"列表靠前"那条**（等于随机），而且**只有启动会跑** | 改成"留使用次数最多的"，并挂到导入 / 恢复 / 保存 / 启动四条路径 |

---

## 1. 未识别停留：500 → 250

| 项 | 内容 |
|---|---|
| 改动 | `src/InputPlus/UI/GestureService.cs:4157` `internal const int UnrecognizedFlashMs = 500 → 250` |
| 注释订正 | 同处 xml doc 重写：①旧注释写"v1.7.12 恢复"，git 实证落值提交是 **v1.7.17（`9be3dbb`）**，已改；②写明 250 的由来（与 `HitLabelLingerMs = 250` 对称、上游 WG2 对未命中是 **0 停留**、120 曾"闪一下看不出"所以不取更小）；③点明这条路径**没有淡出动画**（`ShowUnrecognized` → `HideOverlay(250)` → 到点 `Clear()` 硬清空），"停留久"完全由这个常量决定 |
| 连带订正 | `GestureService.cs:4104`（`ShowUnrecognized` 文档）、`GestureService.cs:3072`（未识别分支注释）、`UI/GestureOverlayDiag.cs:110`（诊断注释里的 `(500ms)`） |
| 自检 | `SelfTest.Gestures.cs:877` 断言从「200~900ms」收紧到 **「200~300ms」** —— 改回 500 会红 |
| 未动 | `UnrecognizedHoldMs(opts)` 签名、`HideOverlay` 的定时器/看门狗逻辑、任何动画代码 |

感知时长：松手 → 屏幕上彻底看不见，从 **≈510ms → ≈260ms**（−49%）。

> 明确说明：**没有**给未识别加淡出动画。核查文档 A.2 已确认它不走 `FadeOutLabel`（250+250），
> 加动画属于另一类改动（要过"新手势抢屏 / epoch 作废"回归），本次不做。

---

## 2. 去重策略：从"留列表靠前"改成"留最有用的那条"

`src/InputPlus/Core/Gestures/GestureIdentity.cs:118` `RemoveDuplicates`

| | 旧 | 新 |
|---|---|---|
| 冲突判据 | 同签名（作用目标+类型+起手键+组合键+方向串）**且** 形状 `GestureMath.Distance ≤ 0.02` | **不变**（`SameShape` 一字未动，`:216`） |
| 组内保留谁 | 列表**靠前**的那条（等于随机：顺序由导入/补内置手势决定） | **`UseCount` 最大**；次数相同才退回"列表靠前" |
| 日志 | 一行 `「A」和「B」画法一样…只保留排在前面的「A」`，无次数 | 每删一条一行：`[手势] 去重：删「A」（用过 N 次），留「B」（用过 M 次） —— [全局] 笔画 right ↓，它用得更多` |
| 额外告警 | 无 | 若"留下的是关掉的那条、删掉的是开着的那条"，再补一条 `CoreLog.Warn`（规则照旧按次数执行，但这不是用户想要的结果，日志里标出来） |
| 返回值 | 删掉几条 | **不变**（调用点语义不变） |
| 幂等 | 是 | 是（同一份表第二次返回 0，自检钉住） |

**为什么必须动这个**：现场「右键 ↓」一簇四条（粘贴 / 粘贴并 Enter / 系统设置 / 刷新↓）里，
用户真在用的那条完全可能排在后面 —— 旧规则下它就是"被静默删掉且永远不触发"的那条。
用户能感知到的只有"我以前明明能用，升级后按了没反应，列表里那条也没了"。

### 新增字段 `MouseGesture.UseCount` / `LastUsed`（本版新增）

`src/InputPlus/Core/Gestures/GestureModels.cs:127` / `:130`

**说明**：`MouseGesture` 原本**没有** `UseCount`（只有 `Snippet` / `QEntry` / 热键绑定有）。
"留最有用的那条"必须有依据，所以本版补了两个字段：

- `UseCount`：执行次数。**唯一自增点**是 `GestureService.Execute`（`:3153`）—— 那是松手命中、
  立即执行、组合手势三条路径的**唯一出口**；记在识别处会把"认出来但没执行"（限流/暂停）也算成用过。
- `LastUsed`：最近一次执行时间，只用于排查，不参与排序。
- `Clone()` / `CopyFrom()` 都带上（`:238` 一带）—— 否则编辑器保存一次、备份/同步往返一次，
  计数就被抹成 0，去重的依据刚好丢掉。
- 只在内存 +1，落盘交给既有保存时机（退出 / 改设置），**不额外写盘**。
- 老配置没有这个字段 → 反序列化得 0 → 全是 0 时退回"留列表靠前"，**与旧行为完全一致**（无迁移）。

---

## 3. 让去重真正跑起来（覆盖每一条会改手势表的路径）

新增 `src/InputPlus/Core/Gestures/GestureDedupe.cs`（调度器，只改内存、不写盘）
+ `src/InputPlus/UI/AppHost.Settings.cs:97` `MergeDuplicateGestures(reason, announce)`（UI 侧：保存 + 一条提示）。

| 路径 | 挂载点 | 说明 |
|---|---|---|
| 启动（设置就绪） | `src/InputPlus/UI/AppHost.cs:480` `MergeDuplicateGestures("启动")` | 位置在 `ResetIncompleteCustomKeys()` 之后、`GestureService` 的 `ApplicationIdle` 初始化之前；比构造函数晚（那时提示弹不出去），比空闲初始化早（否则第一笔手势仍会撞"靠前那条"） |
| 重新加载 / 恢复备份 / 云端同步 | `src/InputPlus/UI/AppHost.Settings.cs:436`（`ReloadAll` 开头） | `BackupView` 导入、`RestoreWindow`、`SettingsView` 恢复默认、托盘"重新加载配置"**全部**经过 `ReloadAll`；必须在刷新界面之前合并，否则各页面按未合并的列表建模 |
| 命令行整表导入 | `src/InputPlus/Core/Gestures/GestureImport.cs:93` `GestureDedupe.Merge(settings, "导入手势表")` | 旧代码**只打印**"启动时只会保留第一条"、当场不删（"导入后、重启前"这段重复项并存）。现在当场合并，并在 `gesture-import.txt` 里逐条列出"合并掉：X" |
| 手势页保存 | `src/InputPlus/UI/Views/GesturesView.xaml.cs:2476` | 保存本身已有 `GestureIdentity.Find` 挡住"完全重复"，所以这里正常路径恒为 0；它兜的是"被别处改过的老表"（恢复过带重复项的配置、删了又加），省掉"等下次完整重启" |

### 约束的落实

| 要求 | 落实方式 |
|---|---|
| 合并前必须有备份，沿用 `SettingsStore` 的 `.bak` | 合并后调 `SaveSettings()`；`SettingsStore.WriteJsonLocked` 每次保存都**先把上一代主文件复制成 `settings.json.bak`**（`SettingsStore.cs:777-791`），所以 `.bak` 天然就是"合并前"那一份。**没有**新造备份机制 |
| 一次运行最多弹一条提示 | `AppHost._gestureMergeNotified` 闸门 + 只在 `merged > 0` 时才弹；文案固定为「已合并 N 条重复手势（保留使用次数最多的）」（`AppHost.Settings.cs:109`，en-US 译文已补）。`ReloadAll` 那条用 `announce:false`，把数字拼进「配置已重新加载，已合并 N 条…」（`:476`），不弹两条 |
| 幂等 | `RemoveDuplicates` 自身幂等（自检钉住）；`GestureDedupe` 另有一道"同一份表指纹相同就直接返回 0"的闸门（手势页每保存一次都会调它，没闸门会刷日志） |
| 不许把"同触发键但不同目标"的 `新建` 删掉 | `SameTrigger` = `Signature`，其中**含 `AppPath`**，`SameShape` 未动，门槛未放宽；自检新增 3 条「新建」用例 |

---

## 4. 验证结果

### 4.1 构建

| 配置 | 结果 |
|---|---|
| `dotnet build -c Debug` | **0 error**，104 warning |
| `dotnet build -c Release`（`--no-incremental` 强制重编） | **0 error**，104 warning |
| 隔离产物目录复验（`--artifacts-path out-test/build-gesture`，Debug + Release 各一遍） | **0 error / 104 warning**（两份都是） |

> 说明：Release 有一次报了 3 个 `CS1566 读取资源 InputPlus.g.resources 失败` —— 那是**两个进程同时
> 编译同一个 `obj/Release`** 撞出来的（另一位工程师正在改 `HotkeyEngine*.cs` / `InputSender.cs`，
> 同一时刻也在 `dotnet build`）。换到独立 `--artifacts-path` 后两种配置都是 0 error，可判定为构建竞争，
> 不是代码问题。

### 4.2 自检

| 运行 | 结果 |
|---|---|
| `--selftest --only=Gesture`（隔离数据目录） | **通过 391 项，失败 0 项**（用隔离产物目录编出来的 exe 复跑一遍，同样 391/0） |
| `--selftest`（全量，隔离数据目录，最终版代码） | **通过 7974 项，失败 0 项，按设计跳过 1 项** |
| 全量中途曾出现过 2 条失败（`索引：取反词剔除对应条目`、`按住拖拽：抓右边框中段横着拖`） | 两条**单独复跑都是 0 失败**（`--only=QbarIndex` 125 项 / `--only=HoldDrag` 210 项全绿），最终版全量也全绿 → 属时序类偶发，且在**无关子系统**（工作树里 `Qbar/QbarIndex.cs`、`Interop/NativeMethods.cs` 另有他人未提交改动），与本次改动无关 |

隔离方式：`INPUTPLUS_DATA` 指向 `out-test/gesture-fix-data`，自检不碰用户配置（自检本身也会走一次性临时目录）。

新增/修改的断言（均绿）：

- 「保留使用次数最多的那条（不是列表靠前的那条）」`SelfTest.Gestures.cs:816`
- 「次数相同保留列表靠前的那条」`:829`；「合并幂等：同一份表再跑一次是 0」`:830`
- 「老配置（次数全 0）照旧留列表靠前的那条」
- 「按目标不同的同名手势不合并（全局 / explorer / cmd 的「新建」）」`:205` 一带，且三条都还在
- 「2% 边界」：近的那对真实距离 **0.0088 ≤ 0.02 → 合并**；远的那对 **0.0519 > 0.02 → 两条都留**
  （先算距离再断言落在哪一侧，刻度一旦变化红的是"距离不对"，不会变成一句莫名其妙的"没合并"）
- 调度器 5 条：合并 1 条 / 剩两条 / 留下靠前的「甲」/ 同表再跑 0 / 表变了会重新合并 / 再跑又 0
- 既有 `SelfTest.Gestures.cs:469`（内置库无「休眠」）、`:764-783`（关闭/休眠 0.7% 判重且留「关闭」）**仍绿**
- `换用 250` 的断言：`:877`「未识别停留够看清（200~300ms）」

### 4.3 实机核验（**只读副本**，零风险）

用户 `InputPlus.exe`（PID 4656）**正在运行**，因此**没有**启动它、也**没有**碰 `InputPlus Data`：
把 `settings.json` / `.bak` / `vault.cache` / `keys/` **复制**到 `out-test/gesture-verify-data`，
用 `INPUTPLUS_DATA` 指向副本跑（真身 mtime 仍是 `12-03 17:24`，与本次工作前一致）。

用副本跑 `--gesture-probe`（诊断）与一个一次性小工具直接调 `GestureDedupe.Merge`：

```
before=70
merged=2  after=68
  删掉：系统设置 [全局] right ↓
  删掉：刷新     [全局] right ↓
第二次 Merge（幂等）=0
「新建」几条：全局, explorer, cmd
「后退」在吗：True；「backspace」在吗：True
「粘贴」在吗：True；「粘贴并 Enter」在吗：True
```

---

## 5. 用户重启后**预期看到什么**

（依据上面的副本实测，不是推测）

1. 弹**一条**提示：「已合并 2 条重复手势（保留使用次数最多的）」，手势列表 70 → **68 条**。
2. **消失的两条**（都是"右键 ↓"，与「粘贴并 Enter」判为同一笔）：
   - **系统设置**（右键 ↓，形状距离 ≈0.0105）
   - **刷新**（右键 ↓，与「粘贴并 Enter」逐点一致）
3. **留下的**：
   - 「**粘贴**」「**粘贴并 Enter**」（两条都在 —— 它们的形状距离是 **0.025 > 2%**，按现有门槛不算重复）
   - 三处「**新建**」（全局 / explorer / cmd）一条不少
   - 「**后退**」「**backspace**」都还在
4. `logs\app.log` 里会有两行 `[手势] 去重：删「…」（用过 0 次），留「粘贴并 Enter」（用过 0 次） —— [全局] 笔画 right ↓，次数相同，它排在前面`。
5. 想反悔：`InputPlus Data\settings.json.bak` 就是**合并前**那一代（本次保存时轮换的），关掉程序后改名换回即可。
6. 未识别的灰线和「未识别」三个字，感知停留从半秒左右缩到 **约 1/4 秒**。

> **与核查文档 B.5 的预测有差异，以本次实测为准**：文档预测"↓ 簇收敛为「粘贴」、← 簇收敛为「后退」"。
> 实测是 ↓ 簇收敛为「粘贴」+「粘贴并 Enter」两条、删「系统设置」和「刷新」；← 簇的两条**都没被删**。

---

## 6. 风险 / 已知未解决（如实写）

| 项 | 说明 |
|---|---|
| **`UseCount` 从本版开始累计** | 老配置里全是 0，所以"留最有用的那条"**要跑一段时间才有真实差别**；当前这一轮实际生效的仍是"次数相同 → 留列表靠前"（=旧行为）。这不是缺陷，是数据还没有；报告里不夸大。 |
| **2% 门槛抓不住真正撞车的两对** | 「后退 vs backspace」WG 引擎形状距离 **0.0019**（手画分不出），但 `GestureMath.Distance` 是 **0.049 > 0.02** → 不去重，运行期仍是 backspace 抢，「后退」永不响；「粘贴 vs 粘贴并 Enter」同理（0.0005 / 0.025）。**门槛本次按任务要求未动**，这两对仍然撞。要根治得换判据（用引擎距离而不是 `GestureMath.Distance`）或收窄/改形状，属独立议题，建议单开。 |
| 静默删除的用户感知 | 现在至少有：一条 Toast（一次运行一条）+ 每条删除一行日志 + `.bak`。如果用户关掉了「显示提示条」，就只剩日志。 |
| 合并发生在启动早期 | 若用户在启动那一瞬就画手势（毫秒级），理论上可能撞上未合并的表 —— 概率极低，且下一笔就正常。 |
| 合并会改 `Settings.Gestures` 这个活集合 | 与"用户在设置页里增删手势"是同一种并发形态（钩子线程用 `Candidates` 里的 `ToArray()` 快照容错，见 `GestureService.cs:3364` 那段注释），风险等级与既有一致，**没有**引入新的并发模型。 |
| 只在内存累计次数 | 进程被强杀（非正常退出）会丢掉本次会话的计数。可接受（统计用途，不参与功能判定）。 |
| 诊断模式 | `--selftest` / `--gesture-probe` 等走的是 `App.xaml.cs` 的另一条分流，**不会**触发 `AppHost.Start()`，所以诊断/自检不会顺手改用户的手势表。 |

## 7. 回滚

三处独立，可按需回退：
1. `UnrecognizedFlashMs` 250 → 500（一行）；记得把自检上限从 300 放宽。
2. `GestureIdentity.RemoveDuplicates` 换回"留 `kept.FirstOrDefault`"；
   `MouseGesture.UseCount` / `LastUsed` 可以先留着不读（序列化多两个字段，无害）。
3. 删掉 `AppHost.cs:480` / `AppHost.Settings.cs:436` / `GestureImport.cs:93` / `GesturesView.xaml.cs:2476`
   四处调用即可恢复"只在启动去重"。

## 8. 本次产出的文件

改：
- `src/InputPlus/UI/GestureService.cs`（常量 + 注释 + `Execute` 计数）
- `src/InputPlus/UI/GestureOverlayDiag.cs`（注释）
- `src/InputPlus/Core/Gestures/GestureIdentity.cs`（去重策略 + 日志）
- `src/InputPlus/Core/Gestures/GestureModels.cs`（`UseCount` / `LastUsed`）
- `src/InputPlus/Core/Gestures/GestureDefaults.cs`（注释订正）
- `src/InputPlus/Core/Gestures/GestureImport.cs`（导入后合并 + 报告）
- `src/InputPlus/UI/AppHost.cs` / `AppHost.Settings.cs`（启动 + ReloadAll + 提示）
- `src/InputPlus/UI/Views/GesturesView.xaml.cs`（保存后合并）
- `src/InputPlus/SelfTest.Gestures.cs`（新用例 + 收紧未识别时长）
- `src/InputPlus.Localization/Assets/Lang/en-US.json`（两条新文案的英文）

新增：
- `src/InputPlus/Core/Gestures/GestureDedupe.cs`
- 本报告

未提交、未打 tag、未改版本号；未执行 `git checkout/stash/reset`。
验证用的一次性工具与用户配置副本都在 `out-test/`（已被 `.gitignore` 的 `out-*/` 覆盖）。
