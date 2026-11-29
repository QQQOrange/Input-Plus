# 记忆归档：角落手势（热角）+ 贴边滚轮 — CCG 六要素

> 检索关键字：`CCG-角落手势`
>
> **v1.7.33 起判定整套是 WGestures 2 `src/A/O.cs` 的逐行移植**（`Core/Gestures/Wg2EdgeTrack.cs`）。
> 那之前是自己调的 8px/24px 方块迟滞（离角 60 → 220 → 24 一路改），**别再回去调那些数**。

## CCG-角落手势

**① 功能名**

「边缘手势」= 屏幕四角悬停（热角，`Kind = "hotcorner"`）+ 贴边滚轮（`Kind = "edgewheel"`），
外加「角落 + 滚轮」（`Kind = "wheel"` 且 `Button` 为空、`Corner` 命中）。
界面上的名字见 `GesturesView.xaml` 的「边缘手势」栏（悬停提示：「屏幕四角悬停、上/下边缘滚轮触发的手势」）。

**② 生效条件**

- 手势总开关 `GestureOptions.Enabled = true`；未挂起（`Suspended`）、未在录制、未在画手势（`IsTracking`）。
- **进角那一下指针上没有任何鼠标键**（按着键 = 拖窗口/选择，不算）——GH 反过来：
  WG2 的角触发要按住键，我们这条是悬停触发，所以按键时必须放弃。
- 该角有 `Enabled` 的 `hotcorner` 条目，且作用目标未被 `DisabledTargets` 禁用、`AppMatches` 通过。
- 数据侧约束：**每个角只允许一条** `hotcorner`（`GestureDefaults.UnifyCorners` 每次启动幂等收敛；
  同角只剩 `corner` 的会被原地改成 `hotcorner`，其余同角条目删除）。
- 判定用的是**指针所在那块显示器**的矩形（`MonitorFromPoint` → `rcMonitor`），不是整个虚拟桌面。

**③ 子功能（WG2 `A/O.cs` 的四个数，一个都别改）**

| 数 | 值 | 出处 |
| --- | --- | --- |
| 进入距离 `EnterPx` | 6px | `O.cs A_f = 6.0` |
| 离开一条边 `LeaveEdgePx` | 16px | `O.cs a_f = 16.0` |
| 离开一个角 `LeaveCornerPx` | 20px（**任一方向**） | `O.cs B_f = 20.0` |
| 角/边分界 `CornerBlockPx` | 100px | `O.cs b_f = 100.0` |

- 只认**单方向**迟滞：在角上，x 或 y 任一方向走出 20px 就算离开（不是"两个方向都离开"）。
- 纯边要求两个垂直方向都 ≥100px，所以**离角不到 100px 的地方既不是角也不是边** ——
  "贴着上边缘从角上往右蹭"不会在角与边之间来回切，这是"连响"的根治点。
- **换区要两次采样**：一次只做「离开」，下一次才「进入」（`O.cs` 就是这么写的，
  自检 `边角：从上边直接跳到右下角…` 钉住了）。真机每次移动都采一次，感觉不到。
- 无时间冷却：离开再回来立刻再触发（WG2 的 100ms 分支 `K.cs:318` 也是这个意思）。

**④ 执行**

- 采样来源三处：`KeyboardHook.MouseMoveEvent`（主力，钩子线程只记位置、折成一次
  界面线程采样，`_edgeSamplePending` 去重）、60ms `_hotWatch` 兜底（指针静止/钩子没挂上）、
  滚轮到来前再采一次（`SampleEdgeZone(..., allowFire:false)`）。
- `GestureService.SampleEdgeZone` → `UpdateEdgeZone` → `_edgeTrack.Update(rect,x,y,out dist)`
  → **只有 `Current` 变了才继续** → `Wg2EdgeTrack.MaskCorner(mask)` 非 0 才算进角 →
  查 `hotcorner` 条目 → `SetActionTarget` + `Execute` + `ShowLabelOnly`。
- 每次状态迁移写两处：加密 app.log（`CoreLog`）与明文 `%TEMP%\inputplus-gesture.log`
  （`边角 9→0 于 (12,15) 距离=12.0`；触发时是 `热角触发：角 X「名字」→ 动作`）。
- 贴边滚轮 `OnWheel` 用**同一套**边角状态：`MaskEdge(zone)` 非 0 才查 `edgewheel`，
  不再用 `EdgeSize`（出厂 3px 那条死带子已经取消）。

**⑤ 验证方式**

- 自检：`InputPlus.exe --selftest --only=CornerSingleBinding`（37 项：常量、进/离边、
  进/离角、100px 方块、换区两次采样、掩码↔角号、以及"手在角上原地抖 0 次触发"）。
- 回归：`--only=Gesture` 369 项、`--only=Snippet` 202 项、全量 7653 项。
- 运行期证据：`%TEMP%\inputplus-gesture.log` 的 `边角 a→b` 行与 `热角触发：` 行。
- 真机手测：进角 1 次 → 角内原地抖 0 次 → 离开（>20px）再回来 1 次。

**⑥ 不适用条件**

- `CursorOverOwnWindow`、全屏程序、HoldDrag 触发键按住期间：整条手势链路早退，热角不触发。
- `hotcorner` 若带 `Button`（非空）不合法（保存时会被清空）；`Corner == 0` 表示"任意角"。
- 「按住键画到角」（`Kind = "corner"`）走的是 `CanStart` / `CornerAt(CornerSize)` 另一条路，
  和本文这套 WG2 判定无关，别混。
- 高 DPI 下这些数字是**物理像素**：200% 缩放下 6px 只有 3 逻辑像素，改数值前先换算。
