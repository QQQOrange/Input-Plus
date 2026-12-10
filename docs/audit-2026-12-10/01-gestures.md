# 鼠标手势审计（Input-Plus ↔ WGestures 2）— 2026-12-10 · v1.7.128

> 基线：`D:\Local AI\git\Input-Plus源代码`，HEAD `90103b9` / tag `v1.7.128`。
> 上游：`D:\Local AI\_归档\WGestures 2\src`（反编译）。本报告**只读**产品源码，未改动 `src\` 下任何文件。
> 每条结论后的 `文件:行号` 均为当前 HEAD 的行号；标「推断」的条目没有直接证据。

---

## 1. 结论

**① 与上游最关键的三条行为差异**

1. **松手结算的最终识别跑在鼠标钩子回调里**（`UI/GestureService.cs:1648` → `:3856` → `:3952/:3955/:3959`）。上游是把钩子事件入队、由引擎线程识别（`A/D.cs:207-208` 的 `Enqueue` + `PostMessage(32772)`，`A/m.cs:478`）。差异不是"快慢"，而是**系统级风险**：`WH_MOUSE_LL` 回调不返回，整台机器的鼠标输入都在等我们（这条风险项目自己在 `GestureService.cs:1191-1199` 已经写下并为此加了 20ms 抢锁上限，却没有对"计算"加任何闸）。
2. **可视轨迹的喂点从"每个移动事件"退回"每 8ms 一个点"**（`GestureService.cs:3442` 已把钩子点全部 drain 进识别轨迹，但 `:3585-3586` 只把**当前光标**喂给覆盖层）。加上重绘节流被整段去掉（`GestureOverlayWindow.xaml.cs:75` `PaintIntervalMs = 0`），快画时描出来的是一条粗折线，且线头落后手里最多一拍。`docs/GESTURE-WG2-PARITY.md:93,98` 那两行 ✅ 已与代码不符。
3. **识别诊断（未命中日志）对"带起手约束"的手势恒报"模板不是单笔"**（`GestureEngine.cs:642-644` 只取 `tpl.Steps[0]`），而这批手势恰好是最容易认不出的（角落/贴边起手）。同一段还**对每条候选重算一次手绘笔画**（`:628` 在 `foreach` 内），把本该一次的开销乘上候选数。

**② 现存最严重的 bug**：第 ①-1 条。它不是"某个手势不灵"，而是把一次 DP + RDP + 轨迹校正放在全局鼠标钩子的同步回调里——`Explain` 那一支还会再乘一遍候选数，最坏路径（长笔 + 未命中 + 几十条候选 + 同时挂了组合候选）实测量级是**十几毫秒级的全局鼠标阻塞**，且 `_gate` 被占着时其余线程只能等 `TryEnter(20ms)`。

**③ 最值得先做的三件事**

1. 把 `Finish` 的**识别**移出钩子线程（只带 `points/vk/app/corner` 四个值 → 线程池/UI 线程算；`_swallowUpVk`/`_active` 的写仍留在钩子里）。改动集中在 `OnButtonCore` 抬起分支，回归面小、收益是结构性的。
2. 修覆盖层喂点与节流：`DrainMoveSamples` 出来的点逐个 `AddPoint`，并把 `PaintIntervalMs` 恢复成 16（首帧仍 `force`）。
3. 修 `Explain`：把 `DrawnStroke(points)` 提到循环外，并按 `HasStartConstraint` 走 `DrawnWithStart`。

---

## 2. 历史项复核表

| 项 | 历史结论 | 当前状态 | 证据 |
|---|---|---|---|
| 采样来源（BUG-2 / G4） | 依赖 8ms 定时器轮询 → 改钩子环 + `GetMouseMovePointsEx` 补点 | **已修**（且 v1.7.124 补了上游三条判据） | `GestureService.cs:2554-2585` 钩子里入环、`:2609-2627` 定长环、`:2666` 补点触发、`:2730-2757` 锚点匹配 + `ExtraInfo` 过滤 |
| 补点仍保留"定时器补当前点" | — | **仍存在，但合理**：`OnPoll` 先 drain 环再补 `CursorPos()`（顺带当 8ms 心跳） | `GestureService.cs:3442-3455` |
| 起手双闸（G6） | 20px 硬门限 + 250ms 判拖拽 | **已修**；判拖拽默认 0（有意，项目已有 `StartTimeoutMs=500`） | `GestureModels.cs:467-481`（`MinStartMovePx=20`、`EffectiveMinMove`）、`GestureService.cs:3471-3501`、`GestureModels.cs:456-465` 说明 |
| 识别算法（DP/18°/RDP/归一化） | 忠实移植 | **已对齐** | `WG/WgEngine.cs:26-43`（0.2 哨兵 / 0.05 阈值）、`WG/WgStroke.cs:28-34,212-239`、`WgStrokeDistance``:292-366`、`GestureEngine.cs:225`(32px 抽稀)`:271-335` |
| 预判与立即执行（G1/G2） | 界面线程跑 DP → 线程池 + 快照 + 20ms 闸 | **已修** | `GestureService.cs:3618-3660`（`_previewBusy`/`_previewGen`）、`:3518`（≥3 点且 ≥20ms）、`ApplyImmediate`:3816-3848 复核 |
| 覆盖层（G3） | WPF 全屏窗 + 每 200ms 顶 Z 序；脏矩形未做 | **部分**：Z 序节流已做；脏矩形未做（结论仍成立）。**本轮新发现节流被删**（见 F5） | `GestureService.cs:3578-3583`（200ms）、`GestureOverlayWindow.xaml.cs:75` |
| 作用域 Level 四档（v1.7.124） | 每档取最优 + 升序 + `min(模板距离,|Δ分|)<0.01` | **已对齐** | `GestureService.cs:4641-4646`（`ScopeRank`）、`:4665-4713`（`MatchWithScope`）、`:4726-4741`（`PreferHigherScope`） |
| 组合手势 | 上游"手势中按第二键 → 吞掉并复位"；本项目"可选和弦 + 松手后 300ms 等待窗" | **有意偏离**（文档已记）；注意 F6 | `GestureService.cs:1820-1870`、`:1938-1959`、`:1985-2054` |
| 角落三面（离开即结算 / 落下借用 / 沿边再走一步） | v1.7.120/123 三条一起落地 | **已对齐** | `:2916-2962`（离开即执行）、`:3101-3121`（100ms 借用）、`:2841-2844`（沿边走一步） |
| 判拖拽当场补发（v1.7.117） | 对齐 `B/d.cs:267-269` | **已对齐** | `GestureService.cs:3474-3500`、出锁后 `:3527-3531`；侧键下限 `DragLimitFor` |
| 未识别同帧清空（v1.7.122） | 对齐 `A/T.cs:492-514` | **已对齐**（`UnrecognizedHoldMs = 0`） | `:5334`、`:4052` |
| 立即执行轨迹留到抬起（v1.7.123） | 对齐 `A/T.cs:492-496` | **已对齐** | `:5373-5400`（`keepTrail = immediate`）、`:1252` `ClearTrailAtUp` |
| 编辑体验：去重/迁移删项的快照（NEW-06） | 六处静默删除 → 都落快照 | **已修** | `GestureDefaults.cs:58-69`（深拷贝 + `SnapshotBeforeDelete`）、`:94-96,166-168,190,380-382` |
| 执行线程 | 上游 hook 线程、本项目 UI 线程 | **已对齐（不可对齐项）**：`Execute` 只 `Ui()` 投递，钩子里不做重活 | `GestureService.cs:4104-4218`（`:4148` `Ui(...)`）、`:5072-5082`（`BeginInvoke`，不阻塞） |
| 多显示器 / DPI | 物理像素坐标 + 窗口单一缩放 | **自洽**：`SyncBounds` 与 `ToCanvas` 用同一个 `Scale` | `GestureOverlayWindow.xaml.cs:389-416`、`:158-164` |
| 按住修饰键起步 | 无专项语义 | **无分支，未见上游判据（推断）**：按键只被记成多步的一步 | `GestureService.cs:4553-4577` |

---

## 3. 九个对照点逐条结论

| # | 对照点 | Input-Plus 现状 | 上游做法 | 差异性质 / 影响 |
|---|---|---|---|---|
| 1 | 采样来源 | 钩子事件 → 定长环（2048）→ `OnPoll` drain；补点按"跳 >80px 且距上次 >50ms"问一次 | 钩子事件入队 + `GetMouseMovePointsEx`（起笔那一跳问一次，32px 栅格） | **已等价**（`GestureService.cs:2554-2793` vs `A/D.cs:169-207`）。触发条件有意不同，理由见 `:2646-2653` |
| 2 | 起手判据 | `max(20, MinMove)` 门限；`StartTimeoutMs` 500 取消 + 抬起补发；判拖拽 0（关） | 20px 硬门限 + 250ms 判拖拽当场还键 | **近似**（`GestureService.cs:3471-3501` vs `A/H.cs:85,97` + `B/d.cs:237-269`）；"画到一半停住"= 500ms 后取消并补发点击，比上游宽容 |
| 3 | 识别算法 | 18° 合并 + (s,θ) DP，阈值 0.05 / 立即 0.035，歧义 0.01 | 同（0.05 / 0.01） | **同口径**；多候选取舍：桶优先（应用 > 全局）+ Level 四档 + 歧义拒判（`GestureService.cs:4463-4502,4665-4713`） |
| 4 | 预判与立即执行 | 20ms 时间闸 + ≥3 点 + `_previewBusy` 单槽 + 代号作废；动作在 UI 线程 | 每个采样点/按键步都识别，引擎线程 | **实现不同、语义接近**；缺的是"结算那一次也在钩子里"（F1） |
| 5 | 覆盖层渲染 | WPF 全屏透明窗（`WS_EX_TRANSPARENT/NOACTIVATE`）+ 单一 DPI 缩放 + 200ms 顶 Z 序 | `UpdateLayeredWindow` + 脏矩形 + 轨迹窗常驻 | **实现不同**（`GestureOverlayWindow.xaml.cs:129-164,389-416`）；脏矩形仍缺（G3），且本轮新增喂点/节流两个回退（F2） |
| 6 | 作用域与匹配优先级 | exe 全路径 / 同名 exe / `group:*` / `special:desktop|taskbar`（按壳窗口类名判）；排除列表 `DisabledTargets` | App 目标 + 分组 + Specials，Level 10/100/1000/10000 | **已对齐**（`GestureService.cs:4257-4285,4945-4956`、`Wg2Triggers.cs:277-280`）；无 pid 指纹，同名 exe 会互相命中（`SameApp` 回退文件名，有意，`GestureModels.cs:425-429`）；无窗口标题匹配（上游也没有，**推断**） |
| 7 | 组合 / 角落 / 修饰键 | 组合：手势中按第二键（`TryChord`）或松手后 300ms 等待窗（opt-in）；角落三面齐全；修饰键无专门语义 | 组合：手势中按第二键即结算并复位；角落同样三面 | 组合**有意偏离**（多一个等待窗，代价 300ms 延迟）；角落**已对齐**；修饰键**无差异（推断）** |
| 8 | 编辑体验 | 录制含组合键（`HandleRecordButton`/`TryRecordChord`）；保存走签名去重（同签名 + 形状 ≤2%，留 `UseCount` 最大）；排序 自定义 + 三种只读；导入后跑 `GestureDedupe.Merge` 并落快照 | 无"去重"，靠 Level 让同形共存 | **主动不同**：本项目用"去重 + 快照"替代"同形共存"，删除有撤销入口（`GestureDefaults.cs:58-69`、`GestureImport.cs:129-131`）。风险点是"同形的程序手势与全局手势根本进不了同一张表"，只能靠 Level 兜住已存在的那部分 |
| 9 | 触发后的动作执行 | 钩子里只取目标窗口/置 `_gestureSuppressUntil=700ms`，动作 `Ui()` 投递；按下与抬起成对吞 + `QueueReplayTap` 补发 | 动作在 hook 线程执行（`A/D.cs:524-581`），未命中重放 Up | **不可对齐项**（WPF 要求 UI 线程）；时序上补发的是完整点击而非只补 Up（`GESTURE-WG2-PARITY.md:113` 已记）——这是右键菜单能用的前提，别改 |

---

## 4. 新发现的问题

### F1（P1）松手结算的最终识别在鼠标钩子回调里同步执行

- **现象**：用户松开手势键的那一拍，`Finish → PickSteps/PickStroke/PickEdge → MatchLayered → MatchWithScope → Match`，再加 `HasChordTwin` 的另一次 `Match`（组合候选），未命中时还有 `Explain` 的再一次全量遍历，全部发生在 `WH_MOUSE_LL` 回调栈内。
- **证据**：`Core/Input/KeyboardHook.cs:1299`（钩子回调里直接 `GestureButtonEvent(...)`）→ `UI/GestureService.cs:1648` `Finish(execute: true)`；`Finish` 内 `:3952/:3955/:3959`；`HasChordTwin` `:1916-1926`（内部 `GestureEngine.Match`）；未命中 `:4064` `Explain`。同一文件 `:1200` 已为"钩子里抢锁"设了 20ms 上限，却没有为"钩子里算 DP"设任何闸。
- **上游**：`A/D.cs:147/192/207` 只 `Enqueue`，`:208` `PostMessage(32772)` 唤醒引擎窗口，识别在 `A/m.cs:478` 的引擎侧完成。
- **影响**：① 回调超 `LowLevelHooksTimeout` 会被系统摘钩（用户形态是"鼠标整体失灵"，不是"少一个手势"）；② 每次抬起把一次 RDP + 轨迹校正 + DP 压在全局输入链上，拖拽/连击场景能感到顿；③ 与 G1 的初衷（"界面线程被自己的预判吃满"）相反——现在是**钩子**被吃满。
- **建议**：抬起分支只做"取快照 + 置 `_swallowUpVk` + 停定时器"，把 `Finish` 的识别部分投到 UI 线程（`Ui(...)`）或线程池；`_active/_vk` 的切断仍留钩子内。风险点是"抬起后立刻又按下同一颗键"的竞态，需要一次 `_previewGen` 式的代号校验。
- **优先级**：P1（结构；单次量级为几毫秒，最坏十几毫秒）。

### F2（P1，用户可感）可视轨迹只按"每拍一个点"喂，且重绘节流被整段删掉

- **现象**：识别用的轨迹是完整的（钩子环 drain），但**画出来**的轨迹每 8ms 才收一个点；`PaintIntervalMs = 0` 使每收一个点就整条重建一次几何。快画一条 500px 的圆弧，屏幕上只有 ~25 个点连成的折线；慢画则正常。
- **证据**：`UI/GestureService.cs:3442`（`DrainMoveSamples` 一次性并入识别轨迹）、`:3585-3586`（只 `_overlay?.AddPoint(px, py)` 一个点）；`UI/Windows/GestureOverlayWindow.xaml.cs:75`（`PaintIntervalMs = 0`）、`:443-446`（每次都 `Repaint`）；`GestureTrail.cs:83-92`（画用点列 1px 门槛，说明本来就是为"每事件一点"设计的）。
- **上游**：每个移动事件都进 `A/D.cs:147-207` 的队列并被轨迹窗消费；`B/X.cs:119-122` 的重绘节流是 16ms。
- **影响**：① 快画时"看到的形状"和"识别的形状"不是同一条（用户会怀疑自己画歪了）；② 长笔（>1000 点、4K）每 8ms 重建整条 `StreamGeometry` × 3 支笔，UI 线程有可测的常驻开销。
- **建议**：drain 循环里把每个"通过 2px 门槛"的点收集到 `List`，出锁后一次性 `_overlay.AddPoint(...)`；`PaintIntervalMs` 恢复 16（首帧 `force`）。
- **优先级**：P1（用户可感 + 与文档 ✅ 不符）。

### F3（P2）`GestureEngine.Explain` 对每条候选重算手绘笔画，且不支持两步模板

- **现象**：未命中日志里，带起手约束的手势（角落/贴边）永远是"没有一条可比：X —— 模板不是单笔"，因为它们的第一步是 `WgCornerStep`；同时 `DrawnStroke(points)` 写在 `foreach` 内，每条候选都重跑一次 `Decimate + Dejitter + RDP + StrokeCanonicalizer`。
- **证据**：`Core/Gestures/GestureEngine.cs:628`（循环内构造）、`:642-644`（`tpl.Steps[0] is WgStrokeStep` 否则判不可比）；调用点 `UI/GestureService.cs:4064`。
- **上游**：无对应物（上游不打这种诊断），但它的候选循环是"每条只算一次距离"（`A/m.cs:495-533`）。
- **影响**：① 诊断结论**误导**——最难认的那批手势在日志里永远显示"没比过"，而排查正是靠这一行；② 未命中路径多出 N 倍预处理，而这条路径在 F1 的前提下刚好落在钩子里。
- **建议**：`drawn` 提到循环外；按 `g.HasStartConstraint` 用 `DrawnWithStart(startZone, points)`，比较 `tpl.DistanceTo(drawn)`（两步对两步）。
- **优先级**：P2（P1 若与 F1 叠加）。

### F4（P2）`MatchWithScope` 把同一批候选的 DP 算了两遍

- **现象**：`GestureEngine.Match` 内部已经对每条候选算过 `Distance`，但结果没带出来；`MatchWithScope` 为了做 Level 择优又对每条候选重算一遍（`:4682-4689`）。命中路径因此是 2× 全量 DP，而这段正是 F1 里钩子内的那段。
- **证据**：`UI/GestureService.cs:4676-4690` 与 `Core/Gestures/GestureEngine.cs:565-588`。
- **上游**：`A/m.cs:495-505` 一次循环里把 `num` 存进 `A_f21`，择优直接用缓存值。
- **影响**：最热路径 2 倍开销；候选数越多越明显（20 条候选 ≈ 多 20 次 DP）。
- **建议**：`Match` 改成返回 `(hit, score, bestDistance, second, 逐条距离表)`，或让 `MatchLayered` 直接用一张 `Dictionary<MouseGesture,double>`。
- **优先级**：P2。

### F5（P2）组合手势命中后没有停 8ms 采样定时器

- **现象**：`TryChord` 命中时只把 `_active = false`、吞掉两颗键，没 `_poll?.Stop()`；此后 `OnPoll` 每 8ms 空转（进来就 `if (!_active) return;`）直到下一次手势 `Finish`。
- **证据**：`UI/GestureService.cs:1856-1869`（无 `Stop`）；对照 `:3840`（`ApplyImmediate` 有）、`:2953`（离开角结算有）、`:3890`（`Finish` 有）。
- **上游**：无定时器（点全部来自钩子）。
- **影响**：一次 300ms 的组合手势换来一个不确定时长的 125Hz 空转 UI 定时器（直到下一笔结束）；也让"有手势在跟踪"的日志判据偶尔失真。
- **建议**：`TryChord` 命中分支补 `_poll?.Stop();`（一行）。
- **优先级**：P2（轻）。

### F6（P3）注释与实现不符（两处，容易被后人当依据）

- `WG/WgStroke.cs:169-178`：`Clone()` 的注释写"深拷贝（含缓存状态）"，实际没有复制 `_sigCache`（重建即可，行为无害，但注释错）。
- `UI/Windows/GestureTrail.cs:127`：`Build()` 注释写"≤128 点的笔画做**两轮** Chaikin"，实现与 `:156` 是 **1 轮**（与上游 `count <= 128 ? 1 : 0` 一致，是注释错）。
- **影响**：只在有人照注释改代码时出问题。
- **优先级**：P3。

### F7（P3）`TryChord` 的"是否已起手"用的门槛与其余路径不同

- **现象**：`TryChord` 用 `opts.ActivationDistance`（默认 20）判"手抖 vs 真画"，而"算不算画了一笔"在其它地方是 `EffectiveMinMove = max(20, MinMove)`（默认 30）。用户把最小识别距离调到 60 时，20~60px 的笔迹在松手时算"没成笔 → 补发点击"，但按住第二颗键时却会去试组合。
- **证据**：`UI/GestureService.cs:1839`；对照 `:3426`、`:3954`。
- **影响**：边角场景下"组合先响、普通那条不响"的偶发不一致。
- **优先级**：P3（要改需连跑 probe）。

### F8（P3）`TryFireCornerOnLeave` 里 `armed` 的可空性（CS8604），逻辑上不可达但写法脆

- **现象**：`Execute(armed, px, py)` 的 `armed` 声明为 `MouseGesture?`，`Execute` 参数是非空 `MouseGesture g` 且首行就 `g.Action`（`:4106`）——编译器在 `:2956` 报 CS8604。
- **证据**：`UI/GestureService.cs:2916`（`MouseGesture? armed;`）、`:2924`（第一次读 `_cornerCandidate`）、`:2936-2938`（判决里 `hasCandidate: armed != null`，为 null 直接 `return false`）、`:2942-2944`（第二次进门再判 `_cornerCandidate == null` 才返回）。所以走到 `:2956` 时 `armed` **一定非空**，是纯告警，不是空引用。
- **上游**：`B/E.cs:74-92` 的 `leave` 回调只在"确实存在角手势候选"时才 `fire(true)`（`A/K.cs:491-512`），语义上同样保证非空。
- **影响**：零崩溃风险；但第二次进门用的是**字段**、`Execute` 用的是**锁外的局部快照**：两者之间若 `_cornerCandidate` 被换成**另一个非空**手势，结果是"执行旧快照 + 把新候选置空丢掉"——不会 NRE，但会执行错那条。窗口极窄（要同一拍里换候选），仍值得顺手关掉。
- **建议**：第二次 `lock` 内把 `if (!_active || _cornerFired || _cornerCandidate == null) return false;` 之后补一行 `armed = _cornerCandidate;`——一举三得：流分析消掉 CS8604、执行的就是刚判过的那个候选、读代码的人不必来回翻两次。
- **优先级**：P3（告警清零 + 一致性窗口 + 可读性）。

### F9（P3）`_moveWrite`/`_moveRead` 用 `int`，越 2^31 后 `read < w` 的循环条件失效一拍

- **现象**：`PushMoveSample` 里 `w + 1` 无溢出检查（`unchecked`，翻成负数）；`DrainMoveSamples` 用 `for (; read < w; read++)` 做**有符号**比较。跨过翻负那一拍时 `read` 是正大数、`w` 是负大数，条件恒假 → 这一拍一个点都不取，随后 `_moveRead = w` 自愈。
- **证据**：`UI/GestureService.cs:2613`（`private int _moveWrite;`）、`:2627`（`Volatile.Write(ref _moveWrite, w + 1)`）、`:2770-2772`（`int w = …; int read = _moveRead; if (w - read > MoveRingCap - 1) …`）、`:2778`（`for (; read < w; read++)`）。
- **实测量级（与告警描述不同，请以此为准）**：`w - read` 的**差**在二补数下仍正确（真差只有个位数），所以"落后超过一圈"的保护不会误判；真正失效的只有 `read < w` 这一条，后果是**丢一拍、即约 8ms 的采样点**，下一拍自动恢复。不是"翻负后永久失效"。按每笔数十点、每天数十次手势估，2^31 次采样约需数周到数月连续使用才发生一次。
- **上游**：无对应物（上游不靠序号环，靠 `Enqueue` + 消息唤醒）。
- **影响**：极低频、单拍、不可感知（`GestureTrail` 的画点门槛 1px，丢 8ms 的点最多是一个小缺口）。
- **建议（两选一）**：① 不改类型，把循环改成计数式——`int n = w - read; if (n > MoveRingCap - 1) { read = w - (MoveRingCap - 1); n = MoveRingCap - 1; }`，随后 `for (int i = 0; i < n; i++, read++)`。3 行，彻底去掉有符号比较，且 `int` 环序号继续可绕回；② 改 `long`。**原子性不是问题**（`Volatile.Read/Write(ref long)` 在 CLR 下保证 64 位原子，不依赖进程位数），但改动面更大：`_moveRing` 的下标掩码 `(read & (MoveRingCap - 1)) * 2`、`PushMoveSample` 的 `w + 1`、`DrainMoveSamples` 的 `_moveRead = w` 与两处判空逻辑都要跟着改类型，而收益与 ① 完全相同。推荐 ①。
- **优先级**：P3（先把"永久失效"这个说法纠正掉，再决定要不要动）。

---

## 5. 可直接修的 bug 清单

| # | 位置 | 根因（一句话） | 最小改法 | 风险 |
|---|---|---|---|---|
| 1 | `UI/GestureService.cs:1856-1869` | 组合命中只结算状态，没停轮询定时器 | 命中分支加 `_poll?.Stop();` | 低（幂等操作） |
| 2 | `Core/Gestures/GestureEngine.cs:628` | 每条候选各建一次手绘笔画 | `var drawn = DrawnStroke(points);` 提到 `foreach` 前 | 低（纯诊断路径，不参与判定） |
| 3 | `Core/Gestures/GestureEngine.cs:642-644` | 只看 `Steps[0]`，两步模板一律判不可比 | 按 `HasStartConstraint` 用 `DrawnWithStart`，`why` 改为 `tpl.DistanceTo(drawn)` 的结果 | 低-中（只改日志内容，需与 probe 文案核对） |
| 4 | `UI/GestureService.cs:3585-3586` | drain 出来的点没喂给覆盖层 | drain 返回本拍新点，循环内 `AddPoint` | 低（`AddPoint` 自带 20px/1px 门槛） |
| 5 | `UI/Windows/GestureOverlayWindow.xaml.cs:75` | 重绘节流被设成 0，和 parity 文档相反 | 恢复 `PaintIntervalMs = 16`，首帧仍走 `force` | 低-中（线头略滞后 16ms，需肉眼验收） |
| 6 | `UI/GestureService.cs:4676-4690` | Level 择优重算全量 DP | `Match` 带出逐条距离，择优复用 | 中（触命中判定，要跑 168 组 probe） |
| 7 | `UI/GestureService.cs:1648` | 识别在钩子回调里跑 | 抬起分支只取快照，`Finish` 的识别段投线程池，用 `_previewGen` 式代号防重 | 中-高（状态竞态，必须自检 + 真机） |
| 8 | `WG/WgStroke.cs:169-178`、`UI/Windows/GestureTrail.cs:127` | 注释错（非代码错） | 改注释 | 无 |
| 9 | `UI/GestureService.cs:2942-2944` → `:2956` | `armed` 是锁外快照，`Execute` 要非空，报 CS8604（逻辑上已保证非空） | 第二次 `lock` 内 `_cornerCandidate == null` 判定之后补 `armed = _cornerCandidate;` | 低（赋值即已判非空） |
| 10 | `UI/GestureService.cs:2778` | `for (; read < w; read++)` 有符号比较，序号翻负那一拍取不到点 | 改成计数式 `int n = w - read; … for (int i = 0; i < n; i++, read++)`（见 F9） | 低（等价替换，建议加一条 probe） |

> 1–5、8–10 是"可以直接改、回归面小"的一档；6 需要 probe；7 单列一轮做。**本报告不改任何代码。**

---

## 6. 明确不要做的

1. **不要**为了"和上游一致"把识别搬回钩子执行（上游是入队 + 引擎线程，`A/D.cs:207`）；也不要照抄"钩子回调里加锁"。
2. **不要**给 `_moveRing` 的读写加锁/改 `Interlocked`——单生产者 + `Volatile` 序号的现有写法是对的（`GestureService.cs:2618-2627`）。
3. **不要**把 `Dejitter` / `CollectStepPx=32` / 32px 抽稀那套去掉"以还原上游"：上游是**采点阶段**就按 32px 记点（`A/D.cs:357` 的 `A_f8 = 1024`），我们是在入引擎前等效达成（`GestureEngine.cs:225,271-335`）；去掉会直接撞上 `>128 点` 与 `10 倍点数比` 两道闸。
4. **不要**把 `Match` 的"歧义不猜"（`GestureEngine.cs:597-598`）当成缺陷删掉——`docs/analysis-gesture-2026-12-03.md:129,185` 与 `docs/gestures-vs-wg2.md:21` 已论证并保留。
5. **不要**顺手删 `StartDragTimeoutMs = 0` 的出厂值（`GestureModels.cs:456-467`）；改成 250 是行为变化，需要用户确认。
6. **不要**把覆盖层改成 `UpdateLayeredWindow` + 脏矩形来"对齐上游"——那是重写而非优化（`OPTIMIZATION-DONE-2026-12-03.md:29` 已结论），先做 F2 的两行级修正更划算。
7. **不要**在 `GestureDefaults.Ensure` 里再加"静默删项"分支而不配快照（`GestureDefaults.cs:58-69` 的 `SnapshotBeforeDelete` 是硬约束）。
