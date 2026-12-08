# 鼠标手势：与 WGestures 2 的逐项对照

> 基准：`D:\Local AI\_归档\WGestures 2\src`（反编译源码）。
> 被对照方：`src\InputPlus`，采集时间 2026-11-24。
> **以 WG2 为准**：凡是两边不一致、且 WG2 的做法说得通的，一律改成 WG2 的做法。
> 表格里 `✅` = 已一致；`⚠️` = 有差异但代价/收益不明确，暂留；`❌` = 还没做。

## 一、取点（从钩子到"一笔"）

| 项 | WGestures 2 | Input Plus | 状态 |
|---|---|---|---|
| 可触发键 | 5 颗全部：左/右/中/X1/X2（`A/R.cs:791-798`） | 同样 5 颗（`GestureButtons.All`） | ✅ |
| 按下即进入手势态 | `B/d.cs:190-198`，同步链路内完成，无延迟 | `OnButton` 按下分支当场置 `_active` | ✅ |
| 出点阈值（钩子层） | 20px：`A/H.cs:97 a_f2 = 20`，`B/d.cs:259-266` | `DrainHookPointsLocked` 的 20px（400 平方） | ✅ |
| 记录入点（识别层） | 30px，带 `RectEdge` 参数时 37px：`A/L.cs:60,136-142,263-268` | `RecognitionSnapshotLocked` 的 30px | ✅ |
| 首个采样点位置 | **落在按下的那一点**（`B/d.cs:277-282` 反向偏移 20px 强制首点通过） | `_points` 首个点是按下点（`OnButton`） | ✅ |
| 点上限 | 1024（`A/L.cs:55`） | 1024（`DrainHookPointsLocked`） | ✅ |
| 取整 | `P_0.Rounded()`（`A/P.cs:216`） | `WgVec2.Rounded()`（`WgStroke.Add`） | ✅ |
| 补点 | `GetMouseMovePointsEx` 回补被合并的移动，判据 32px（`A/D.cs:357`） | 无 | ❌ |

## 二、识别（从"一笔"到"命中"）

| 项 | WGestures 2 | Input Plus | 状态 |
|---|---|---|---|
| 平滑 | 识别链路**没有** Chaikin / RDP / 滑动平均；Chaikin 只在 UI 预览（`A/G.cs:251-266`） | ~~滑动平均 + RDP~~ → 2026-11-24 去掉，只剩归一化 + 等距重采样 | ✅ |
| 同向合并 | 方向差 < 0.1 rad 时替换末点（`A/P.cs:238-267`） | `WgStroke.MergeAngle = 0.1` | ✅ |
| 手绘采点步长 | 按**固定 32 设备像素**记点（`A/D.cs:357`，`A_f8 = 1024` 平方判据）。300px 一笔只存 ~10 点 | v1.7.118 起 `GestureEngine.Decimate(points, CollectStepPx=32)`，**只抽手绘那一侧**；模板是 0~1000 归一化坐标，套 32 等于按整笔 3% 改形状，不能抽 | ✅ |
| 签名 | (累计弧长 s, 方向角 θ/π)，惰性缓存（`A/P.cs:194-212`） | `WgStroke.Signature()` | ✅ |
| 距离 | 带剪枝的 DP，格初值 0.2（`A/G.cs:300-323`） | `WgStrokeDistance.Compute`，`MaxDistance = 0.2` | ✅ |
| 点数门限 | 任一侧 <2 / 参数侧 >128 / 点数比 >10 → +∞（`A/P.cs:307-316`） | `WgStroke.DistanceTo` 同上 | ✅ |
| 判定阈值 | 整条路径 DP 距离和 ≤ **0.05**（`A/m.cs:126,499`） | `WgThreshold = 0.05` | ✅ |
| 歧义容差 | 0.01（`A/m.cs:129`） | `WgTieMargin = 0.01` | ✅ |
| 候选筛选顺序 | 前缀筛（`J.a`）→ 步数必须相等 → 求和 → ≤0.05 → 每 Level 取最优 → Level 升序 → 模板近似(<0.01)取高 Level（`A/m.cs:498-528`） | `PickStroke`：应用专属 → 全局 → 应用专属通配 → 全局通配（兜底取第一条） | ⚠️ 没有 Level 概念（Input Plus 的作用域是 2/1/0 三级，语义接近但排序规则不同） |
| 识别频率 | **每收一个采样点/每一个按键步都跑一次**（`A/L.cs:287-290` → `A/m.cs:478`；`A/K.cs:328-338`） | ~~6 点或 60ms 节流~~ → 2026-11-24 去掉，每点一次 | ✅ |
| 立即执行 | 全局 `ExecuteOnRecognize`；认出来就执行（`A/m.cs:544-560`） | 每条手势单独勾 `Immediate`；`TryImmediate` | ⚠️ 粒度不同（按手势 vs 全局），行为等价 |
| 变色时机 | 认出来那一刻把轨迹切成 `PathColorRecognized`（`A/T.cs:130`） | ~~只有结算帧变色（同一帧又被清掉，等于看不见）~~ → 2026-11-24 加 `PreviewSteps`：**每收一段就做前缀识别，唯一命中即变色** | ✅ |

## 三、会话（何时算结束）

| 项 | WGestures 2 | Input Plus | 状态 |
|---|---|---|---|
| 松手 | 吞 Up + 弹掉末段笔画 + **保持手势态**（`A/K.cs:470-489`） | 松手即结算（`Finish`） | ⚠️ 见下行 |
| 多笔 | 靠"手势态不结束"实现：按-画-松-按-画（`A/K.cs:311-327`） | 2026-11-24 加待命：单独认不出、但确实是某多步手势前缀时，松手后保持 900ms，同键再按下接第二笔 | ⚠️ 加了窗口，不是无限期保持（WG2 不设上限） |
| 停顿切段 | **没有**（步与步之间由按键/角落步分隔） | 停 300ms 自动切一段（`StepPauseMs`） | ⚠️ Input Plus 独有：按住不动 300ms 也能断句 |
| 换键 | 手势中按下别的键 → 吞掉并复位（`B/d.cs:179-189`） | `TryChord`：可选和弦手势，否则第二键放行、本笔继续 | ⚠️ 语义不同 |
| 起笔超时 | 250ms（代码默认），设置 0 = 永不；X1/X2 下限 500ms；超时 = **取消**（`A/m.cs:148`、`B/d.cs:237-250`） | 500ms，`Clamp(100,3000)`；超时 = 取消 + 抬起时补发一次点击 | ⚠️ 数值与"补发"都不同；补发是为修右键菜单不弹，属有意偏离 |
| 判拖拽超时 | 越过起手门限时若按下已超 `StartDragTimeout` → **当场**还键（`B/d.cs:267-269` 调 `A()`） | v1.7.117 起同样**当场**补发（`QueueReplayTap`），不再等抬起；侧键 `max(500,值)` 同位置 | ✅ |
| 手势中停顿超时 | **没有** | 只有 8s 兜底（判"抬起丢了"） | ✅ |
| 离开角落 | 结算并执行（`A/K.cs:491-512,543-551`） | 无此路径（角落只在松手时由 `PickEdge` 判） | ❌ |

## 四、角落 / 边缘

| 项 | WGestures 2 | Input Plus | 状态 |
|---|---|---|---|
| 进入距离 | 6px（`A/O.cs:11`） | `WgZoneTracker.EnterPx = 6`（可被"角落感应区"覆盖） | ✅ |
| 纯边退出 | 16px（`A/O.cs:14`） | `EdgeExitPx = 16` | ✅ |
| 角落退出 | 20px（`A/O.cs:17`） | `CornerExitPx = 20` | ✅ |
| 邻边最短 | 100px（`A/O.cs:19`） | `NearPx = 100` | ✅ |
| 判定顺序 | Top → Bottom → Right → Left（`A/O.cs:82-95`） | 同 | ✅ |
| 输出 | 一个合成值（主边 \| 邻边），距离取 min | `WgZoneTracker.Current/Distance` | ✅ |
| 角与边并存 | 不可能（一个值） | ~~同时成立~~ → 2026-11-24 改为互斥 | ✅ |
| 沿边再走一步 | 沿边位移 >20px 且距上次 >250ms 才再触发（`B/E.cs:115-134`、`A/K.cs:514-537`） | 无 | ❌ |

## 五、绘制

| 项 | WGestures 2 | Input Plus | 状态 |
|---|---|---|---|
| 抽稀 | 20px（`A/U.cs:27 C_f = 20f`） | `GestureTrail.MinDistance = 20` | ✅ |
| 重绘节流 | 16ms（`B/X.cs:119-122`） | `PaintIntervalMs`（16ms） | ✅ |
| 平滑 | ≤128 点做 1 轮 Chaikin，t=0.05+0.5×0.4（`A/U.cs` `F()`、`A/G.cs:251-266`） | `GestureTrail.Build` → `Chaikin(points, 1)`，同 t | ✅ |
| 线宽 | `PathLineWidth` 出厂 **1.5**（`full/Resources/prefs.json`）。`A/a.cs:90` 的字段初值是 2f，但那是反编译出来的**初值**、不是出厂值 —— 同一份 prefs 里 `ShowPath=True`、`FadeOutExecuted=True` 都跟字段初值不同，一律以 prefs.json 为准 | 默认 **2.0**（T2 主动提到 2.0：1.5 DIP 在 100% 缩放下不足 2 物理像素）。**本机 WG2 实测 1.73** | ⚠️ 有意偏离；导入时按 `prefs.json` 搬（v1.7.115） |
| 三支笔 | 主色 / 白描边 alpha×0.75 / 外黑 alpha×0.075（`A/U.cs:137-172`） | 同结构，描边按亮度取自黑/白 | ✅ |
| 轨迹配色 | 两色模型（`A/T.cs:506` 的 `A_f.A_f3.A(gestureIntent != null ? c() : C())`）：画的全程 `PathColorNormal`，**每一次识别事件**里换 —— 意图来了换 `PathColorRecognized`，意图没了退回 `PathColorNormal` | 同：`Begin` 铺 `PathColorNormal`；预览命中（`ApplyPreviewTitle` → `ApplyPreviewStep`）换 `PathColorRecognized`，命中丢了退回灰；结算那一拍再换一次后同帧清空轨迹。出厂 `#00000030` → `#FF5900FF` | ✅ v1.7.113 补齐接线（v1.7.112 只在结算那一拍换，看不见） |
| 谁来喂轨迹 | 每个移动事件都进 `U.A()`（`A/D.cs:207`） | ~~被 `if (!add) return;` 挡住，几乎不喂~~ → 2026-11-24 每拍都喂，钩子采到的点逐个补上 | ✅ |
| 轨迹层 | 分层窗口 + 脏矩形，`WS_EX_TRANSPARENT`（`B/X.cs:125-126`） | WPF 全屏透明窗 + `ToGeometry` 重建 | ⚠️ 实现不同，效果等价 |
| 标签位置 | 取**鼠标所在屏幕**的 `WorkingArea`（`Screen.FromPoint(cursor)`），纵向 `top + (h − 标签高) × (1 − GestureNamePos)`，水平居中，出厂 `GestureNamePos=0.25`（`A/T.cs:387-393`、`prefs.json`） | 同：`Screen.FromPoint(鼠标)` + `GestureLabelStyle.Position` 默认 `0.25`，同一条算式 | ✅ |
| 标签停留 | `FadeOutExecuted`（出厂 **true**）→ 停 100ms / 淡 1ms；关掉 → **立即执行** 停 250ms、**松手执行** 停 50ms，淡出都 250ms（`A/T.cs:519` / `:540`） | `GestureOverlayWindow.FadeOutTiming(exec, immediate)`，四格逐一对齐 | ✅ |
| 标签外观 | `CornerRadius=16` / `BorderThickness=2` / `Background=#55000000` / `BorderBrush=White` / `Padding=24,14,24,16` / `FontSize=24` / `TextTrimming=CharacterEllipsis`；`DropShadowEffect Opacity=0.5 Direction=-90 ShadowDepth=0 BlurRadius=8`（`GestureLabelView.xaml`） | 逐项相同（v1.7.112 对齐：圆角 12→16、阴影 16/0.45→8/0.5、去掉多余的文字阴影） | ✅ |
| 标签进场动画 | **没有** —— `ExOpacity` 就是 `UIElement.Opacity`，直接赋 1.0（`A/T.cs` 的 `A(...)`、`GestureLabelView.xaml.cs:14-24`） | 同：`Opacity=1.0` + 清掉动画 | ✅ |

> 2026-12-08 订正：「标签位置」此前写成"跟随**轨迹包围盒**、默认 0.75"，两处都错 ——
> 上游入参是**鼠标所在屏幕**的矩形，0.75 是 `1 − Position(0.25)` 折算出来的屏幕比例，
> 不是配置值。

## 六、未命中与执行

| 项 | WGestures 2 | Input Plus | 状态 |
|---|---|---|---|
| 未命中 | 抬起时用 SendInput 重放 **Up**；先把光标挪回按下点；左键永不重放（`B/d.cs:141-158`） | `QueueReplayTap`：按下→Sleep 40ms→抬起，绝对坐标，不挪光标 | ⚠️ 补发的是"完整点击"而不是"只补 Up" |
| 自注入识别 | `dwExtraInfo = 20210421`（`A/D.cs:331`） | `InjectionTag` 同理 | ✅ |
| 执行线程 | hook 线程（`A/D.cs:524-581`） | UI 线程（WPF 必须） | ⚠️ 不可对齐，影响仅在时序 |
| 立即执行的收尾时机 | 识别到就结算画面，**不等松手**（`A/T.cs:497-527`） | 同（v1.7.112 删掉了 v1.7.11 那套"按住不收"） | ✅ |
| 未命中提示 | 同帧透明、一个字不留（`A/T.cs:511` 的 `a(0.0)`） | 灰轨迹 + 「未识别」250ms 后收起 | ⚠️ **有意保留**，见第九节 |

## 七、仍未对齐（下一步）

1. **沿边再走一步**：20px / 250ms 的边缘步重触发。
2. **离开角落即结算**：WG2 在指针离开角落/边缘时立刻结算执行，Input Plus 没有这条路径。
3. **补点**：`GetMouseMovePointsEx`（32px 判据），快划时能补回被系统合并的移动。
4. **候选排序的 Level 规则**：WG2 按 `target.Level()` 升序 + 模板近似取高 Level；Input Plus 用 2/1/0 作用域覆盖。

> 2026-12-08 删掉两条**假缺口**：
> · "线宽 1.5 → 2.0" —— 上游出厂就是 1.5（prefs.json），我们本来就对；
> · "标签位置跟随轨迹包围盒 + 0.75" —— 上游跟的是鼠标所在屏幕 + 0.25，我们本来就对。

## 八、本轮修掉的（2026-11-24）

| 症状 | 真因 | 改动 |
|---|---|---|
| 手势轨迹完全不显示 | 绘制代码在 `if (!add) return;` 之后，而 `add` 的基准点被钩子线程实时顶到光标旁边 → 几乎永远 false | 新增 `PaintTrail`，每拍都喂；钩子采到的点也逐个补 |
| 多笔手势触发后轨迹不变色 | `MarkRecognized()` 与 `ShowLabel(keepTrail:false)` 在同一帧，颜色刚改完线就被清掉 | `PreviewSteps`：每收一段做前缀识别，唯一命中即变色（WG2 的"认出即变色"） |
| 角上那一下常认错 | corner / edge 两套独立判定，角内同时成立 | `WgZoneTracker` 逐行移植 `A/O.cs` |
| 长笔画被 8 秒中断 | 兜底判据用 `_activeSince`（按下时刻） | 改用 `_lastMoveAt` |
| 通配手势"立即执行"不生效 | `Match` 无条件跳过通配，那段是死分支 | 加 `allowWildcard` |
| 设置里"统一色"选了没反应 | 绘制侧只读分键色 + `PathColorNormal` | 加 `TrailColorSet`，绘制认它 |
| 识别与上游不是一个尺子 | 识别链路多了滑动平均 + RDP | 去掉两步（对齐 `A/P.cs` 的输入口径） |
| 实时识别慢半拍 | 6 点 / 60ms 节流 | 每点一次 |
| 多笔只能靠停顿切段 | 松手即结算 | 加 900ms 待命窗口（同键再按下接第二笔） |

## 九、有意偏离：不打算改的（2026-12-08 与用户逐项确认）

| 项 | 上游 | Input Plus | 为什么保留 |
|---|---|---|---|
| 未命中提示 | 同帧透明、一个字不留（`A/T.cs:511` 的 `a(0.0)`） | 灰轨迹 + 「未识别」250ms 后收起 | v1.7.17 用户明确要求：v1.7.8 按上游删干净之后，他分不清"没认出来"和"根本没触发" |
| 提示停留下限 | 上游没有这个概念 | `LabelHoldMs` 不低于 1200ms | 只作用于**预览 / 滚轮换层**这类本项目独有的提示；太短的提示来不及读完 |

这两条是**唯一**主动保留的偏离，做对照时不要再当成"待修"。

原先的几处偏离已在 v1.7.112 全部退回上游（细节见 `CHANGELOG.md` 与 `DECISIONS.md` D15）：

- 立即执行后「按住不收」 → 删，改回识别即收；
- 起手就用配置色（2026-12-04 T6） → 删，改回"起手灰、认出变色"；
- 名称框 `MinWidth=120 / MinHeight=52` → 删；
- 名称框圆角 12 / 投影 16-0.45 / 文字黑晕 → 对齐上游 16 / 8-0.5 / 无；
- `HitLabelLingerMs = 250` 死常量 → 删，改成断言 `FadeOutTiming` 的四格。

## 十、外观与收尾节奏：靠 prefs.json 迁移（v1.7.115）

2026-12-08 用户反馈"我感觉两者在使用上存在一些差别"。把两边摊开对完，**手势逻辑本身没差多少**，
差的是**外观与收尾节奏** —— 导入器以前只读 `gestures.json`，从不读 `prefs.json`。

本机 WG2 2.9.1 的真实取值（`%APPDATA%\WGestures2\2.9.1\prefs.json`）与我们原来的默认：

| 项 | WG2（本机） | 我们原默认 | 现在 |
|---|---|---|---|
| `PathColorRecognized` | `#35B3FFFF` | `#FF5900FF` | 导入后跟随 WG2 |
| `PathColorNormal` | `#00000030` | `#00000030` | 本来就一致 |
| `LabelColorExecuted` | `#20D678E6` | `#FF5900FF` | 导入后跟随 WG2 |
| `PathLineWidth` | 1.73 | 2.0 | 导入后跟随 WG2 |
| `GestureNamePos` | 0.17 | 0.25 | 导入后跟随 WG2 |
| `LabelBorderWidth` | 1.0 | 1 | 一致 |
| `PathBorderWidth` | 1.0 | `ShowPathBorder=true` | 按 >0 折算成开关 |
| `FadeOutExecuted` | **false** | true | 导入后跟随 WG2 |
| `StrokeMinMove` | 30 | 30 | 一致 |
| `StartDragTimeout` | 500 | 0 | 导入后跟随 WG2（**v1.7.117 起**，见下） |
| `ShowStartDragTimeoutIndicator` | true | true | 一致 |

**`StartDragTimeout` 为什么到 v1.7.117 才写**：WG2 的语义是"按住超过 500ms 才动 →
判定你想拖拽/要右键菜单，**当场**把按键还给你"（`B/d.cs:267-269` 判出超时后直接调 `A()`，
而 `A()` 是 `B/d.cs:101` 的抬起收尾路径，补发就在里面）。我们这条路径原先只在**抬起时**
补发点击，照搬数字会变成"手势被取消、菜单还要等松手"——比不写更糟，所以 v1.7.115 故意跳过。

v1.7.117 把补发改到超时当场（`GestureService.OnPoll` 的 drag-timeout 分支调 `QueueReplayTap`，
不再挂 `_replayClickOnUpVk`），两边语义一致后才照搬。侧键 X1/X2 的 `max(500, 值)` 下限
（`B/d.cs:237-244`）在 `GestureService.DragLimitFor` 里同位置实现。

**第二件没动的**：同形撞车（`粘贴` / `粘贴并 Enter` / `刷新` / `系统设置` = 右键 ↓）。
WG2 靠**尾步**区分（松手 vs 中键），我们的导入器把尾步丢了，四条变一条。
`gesture-probe` 里这四条是 0/3 —— 要修得让"步序列 + 松手步"进识别，牵动 `PickSteps`
与会话生命周期，单独一版做。

> **2026-12-08 复核：这一族已经解决了**（v1.7.105 的 `Dejitter` 之后）。
> 现在 probe 里 `粘贴` 3/3、`粘贴并 Enter` 3/3、`刷新` 3/3、`系统设置` 3/3，
> 撞车表里也不再出现。上面这段留着是记录"当时为什么没修"，
> 别当成还没做的事。

---

## 十一、边/角 + 笔画：`MoveToEdgeCorner` 那一步（v1.7.116）

WG2 的手势是**步序列**。`MoveToEdgeCorner + Stroke` 是两步：先甩到边上，再画那一笔。
我们以前只取后面那一笔 —— 因为 `MouseGesture` 里没有存"从哪儿起手"的字段
（`Edge` 只对 `edgewheel` 有意义）。后果：

| 手势 | WG2 | 丢步之后 |
|---|---|---|
| 休眠 | 左边缘 + 右键 + `↓→` | 普通 `↓→`，**与「关闭」形状完全一样** |
| 任务管理器 | 上边缘 + `↑↓↑↓`（认出来就执行） | 任何地方画都触发，还得多抬一次手 |
| 静音 | 左边缘 + 中键 | 整条丢失（当成"只写了起始键"跳过） |
| 新建 | 右键 + 左键 | 整条丢失（没有笔画，走不到任何分支） |

`--gesture-probe` 实测（修复前）：

```
关闭　≈　休眠　距离 0.0000     ← 撞车表里唯一一条"完全一样"
休眠 1/3（手抖 0.5px 认成了 关闭）
关闭 1/3（手抖 1.5px 认成了 休眠）
```

修复：`StartEdge` / `StartCorner` 两个字段 + 模板变两步 + 识别按起手位置分层。

| | 修复前 | 修复后 |
|---|---|---|
| 合计认出自己 | 149/168（88%） | **152/168（90%）** |
| 休眠 | 1/3 | 3/3 |
| 关闭 | 1/3 | 2/3 |
| 「关闭 ≈ 休眠」撞车 | 0.0000 | 已消失 |

**还剩两条没搬**（需要新触发方式，不是丢字段）：

- `静音` = 左边缘 + 中键 —— 我们只有 `edgewheel`（贴边 + 滚轮），没有"贴边 + 按键"；
- `新建` = 右键 + 左键（纯组合键、没有笔画）—— `Kind=stroke` 要求有 `Path`，
  这种"只有组合没有形状"的手势现在无处落脚。
