> **归档说明（2026-12-16）**：本文描述已废弃的 v1.9.50 及更早版本的实现或对照关系，已被独立实现替换；仅作历史记录保留，不构成现行实现说明，也不随发行包分发。现行合规状态见 [`../GATE.md`](../GATE.md)。

# HoldDrag 三缺口施工规格（Transparency / WheelResize / SnapGap）

上游基准：`_归档\AltSnap-main`（hooks.c / config.c / altsnap.c / unfuck.h）。
本文件行号以 HEAD `e0595f5` 为准。**这是一份施工清单。**

三个功能的共同点：都是 AltSnap 有、我们完全没有的缺口，都不是 bug。
共同的风险点：**只有 `MoveTrans` 会永久改变别的窗口的属性**，所以它排最后。

---

## ✅ 销账（三个缺口全部落地，按本文顺序做的）

| 序 | 功能 | 落地版本 | 落点 |
|---|---|---|---|
| 1 | `SnapGap` | v1.9.34 | `Modules/HoldDrag/Core/SnapGap.cs`；`SnapEngine` 调用点外层包 `Expand`/`Shrink` |
| 2 | `WheelResize` | v1.9.34 | `Modules/HoldDrag/Core/WheelResize.cs`；`AltDragSink.WM_MOUSEWHEEL` → `OnWheel` |
| 3 | `MoveTrans` | v1.9.35 | `Modules/HoldDrag/Core/DragOpacity.cs` + `DragOpacityLedger.cs`；`AltDragSink` 三处接线 |

正文保留原文不改：它是**当时的判断依据**，改了就没法回头核对
"为什么当时认为第 3 个必须先有账本再接线"。已经和正文结论不一致的地方在下面单列。

**落地时偏离本文的三处（都是有意的，别再按正文改回去）：**

1. §三「上游两处 bug」只写了 `UpdateLayeredWindow` 探不出这一种。实际落地时撞出**第二种**
   （自检逼出来的）：只打过 `WS_EX_LAYERED`、一次属性都没设过的窗口，
   `GetLayeredWindowAttributes` **会成功**，回填 `flags=0, alpha=0`。
   按 255 记账 → 还原时摘位 = 上游 bug ① 换个入口。
   所以判据多了一条：`layered && probeOk && (flags & LWA_ALPHA) == 0` → `Apply = false`。
2. §三「判据」写的是"6 条"，实际是 7 条（上面那条是设计时没想到、自检撞出来的）。
3. §三「`--reset-opacity` 必须认这本账」里说"复用 `WindowService.OpacityRestore`，
   日志格式自动对齐"——**这句是错的**。原记录只有 `(Hwnd, From, Proc, Title)`，
   报告里硬编码打印 `→ 255`；账本那遍可能还的是 140，会印出 `140 → 255` 这种假信息。
   实际做法：记录结构加了 `To` 字段，EnumWindows 那遍仍传 255（老输出一字节未变）。

---

## 施工顺序（有依赖，不要打乱）

| 序 | 功能 | 风险 | 为什么排在它这个位置 |
|---|---|---|---|
| 1 | `SnapGap` | 低 | 只动 `SnapEngine` 的调用点和 `IsAnySnapped`，不新增运行时状态、不碰 Win32 属性。先把"吸附链"的回归面摸清。 |
| 2 | `WheelResize` | 中 | 新分支 + 新纯函数，出错只会"滚轮没反应"，不会把窗口搞坏。 |
| 3 | `MoveTrans` | **高** | 唯一会**永久**改变别的窗口属性的功能。必须先有账本 + `--reset-opacity` 第二遍，再接线。顺序反过来就是在没有安全网的情况下动这个。 |

三个都不需要改 `Cargo.toml` / 任何 Rust 侧文件，也不碰 `ipglass`。

---

## 一、SnapGap（吸附后留缝）

### 上游事实

- `altsnap.c:24` `static char SnapGap = 0;`，`altsnap.c:81` `CLAMP(-128, GetPrivateProfileInt("[Advanced]","SnapGap",0), 127)`。
- 出厂 **0**，范围 **-128..127**（`char` 的物理边界）。
- 语义：进 `GetWindowRectLL(hwnd, rect, SnapGap)`（`unfuck.h:1184-1195`）做 `InflateRect(rect, SnapGap, SnapGap)`。**正数 = 往里留缝**，负数 = 窗口溢出屏幕外 `|SnapGap|` 像素。
- **和 `SnapThreshold` 完全两件事**：`SnapThreshold`(20) 是"多近算贴上"（判定半径），`SnapGap`(0) 是"贴上之后退多少"（结果偏移）。
- **不对 Aero 半屏 / 贴边最大化生效**：`AeroMoveSnap`（`hooks.c:1652-1760`）全程用 `GetMonitorRect(&pt, 0, &mon)` 工作区，一次都没走 `GetWindowRectL`。`GetAeroSnappingMetrics`（`:1574`）同理。
- 优先级：`ActionMove` 里 `:2274 AeroMoveSnap` → `ret==1` 就 `return`；只有没接管才走到 `:2276 MoveSnap` → `:2277 MoveSnapToZone`。

### 我们这边现状

- `SnapGap` 在 `src/InputPlus` 里完全不存在（已 grep 确认）。
- `SnapEngine.Move`（`SnapEngine.cs:75`）/ `Resize`（`:183`）把 `posx/posy/w/h` 当**目标值**，命中就 `posx = stickx`（绝对对齐），不经过任何"测量矩形"。
- 调用点：`AltDragSink.cs:1512-1515`（移动）、`:1532-1535`（缩放）。

### 改哪里

**配置** `AppConfig.cs:95`（`SnapThreshold` 声明）之后：

```csharp
	/// <summary>
	/// [Advanced] SnapGap（altsnap.c:24 / :81，出厂 0，范围 -128..127）。
	/// 正数 = 往里留缝，负数 = 往外溢出。只对移动/缩放吸附生效，不对 Aero 半屏和贴边最大化生效。
	/// </summary>
	public int SnapGap { get; set; }

	internal const int SnapGapMin = -128;
	internal const int SnapGapMax = 127;
```

`AppConfig.cs:513` 之后：`SnapGap = Math.Clamp(SnapGap, SnapGapMin, SnapGapMax);`

**新文件** `src/InputPlus/Modules/HoldDrag/Core/SnapGap.cs` —— 只有两个严格互逆的纯函数：

```csharp
internal static void Expand(int gap, ref int posx, ref int posy, ref int w, ref int h)
{ posx -= gap; posy -= gap; w += gap * 2; h += gap * 2; }

internal static void Shrink(int gap, ref int posx, ref int posy, ref int w, ref int h)
{ posx += gap; posy += gap; w -= gap * 2; h -= gap * 2; }
```

`gap == 0` 必须原样返回（零开销、零误差）。

**为什么是"外扩 → 吸附 → 内缩"而不是"吸附后按边加减"**：`SnapEngine.Move` 只回吐最终 `posx/posy`，不告诉你哪条边赢了（哪个 `stickx`），事后没法判断往哪个方向补。外扩-内缩不需要知道吸到哪条边，且与 `InflateRect` 数学等价：左吸得 `mon.Left + gap`，右吸得 `mon.Right − w − gap`。

**接线** `AltDragSink.cs:1512-1515`：

```csharp
			int gap = cfg.SnapGap;
			SnapGap.Expand(gap, ref posx, ref posy, ref wndwidth, ref wndheight);
			SnapEngine.Move(_snap, num, _hwnd, ref posx, ref posy, wndwidth, wndheight);
			SnapGap.Shrink(gap, ref posx, ref posy, ref wndwidth, ref wndheight);
```

`:1532-1535` 同样三段包 `SnapEngine.Resize`。

**唯一的回归风险点 —— 必须一起改**：`AltDragSink.cs:2012`（`ShouldDragWait` 里的 `IsAnySnapped(hwnd)`）与 `:2022`（`IsAnySnapped` 签名）、`:2043-2046`（四条边的比较容差）：

```csharp
			return cfg.DragThreshold >= 2 || (cfg.DragThreshold == 1 && IsAnySnapped(cfg, hwnd));
```

```csharp
	private static bool IsAnySnapped(AppConfig cfg, nint hwnd)
	...
		int tol = 2 + Math.Abs(cfg.SnapGap);   // 原来写死 2px
```

原来写死 2px 的容差，加了 SnapGap 之后就是错的：吸上之后窗口离边正好 `|SnapGap|` 像素，`SnapGap=20` 时"贴着边"判不出来 → `DragThreshold==1` 的窗口不再走 `DRAG_WAIT` → 用户感觉"吸过的窗口反而没有起手死区"。**只改 `SnapEngine` 那两处不改这里，表现是"能留缝了，但吸过的窗口起手没死区"—— 这种只坏一半的行为很难在验收时被发现。**

**设置界面** `HoldDragView.xaml:280` 之后加 `SnapGapBox`（照 274-281 那块现成写法）；`HoldDragView.xaml.cs:135` 之后 `SnapGapBox.Text = Num(cfg.SnapGap);`；`:519` 之后加 `case "SnapGap":`；`:649` 之后 `_cfg.SnapGap = 0;`。

### 判据

纯函数 `Expand`/`Shrink`：

| # | 输入 | 期望 |
|---|---|---|
| 1 | `gap=0, (100,100,800,600)` | 原样 |
| 2 | `gap=10` 同上 | `(90,90,820,620)` |
| 3 | 上一条再 `Shrink(10)` | 回到 `(100,100,800,600)` ← **核心，严格互逆** |
| 4 | `gap=-128` | `(228,228,544,344)` |
| 5 | `gap=127` | `(-27,-27,1054,854)`（允许负坐标） |

等价性（`Expand→Move→Shrink` 与"吸完按边补 gap"一致）：`gap=20, monLeft=0, monRight=1920, w=800` → 左吸 `20`、右吸 `1100`（右边缘 1900）；`gap=-20` → 左吸 `-20`、右吸 `1140`（右边缘 1940）。

接线断言：
1. 贴左留缝：`AutoSnap=1, SnapGap=12, SnapThreshold=20`，光标拖到离工作区左边 5px 内 → `Left == rcWork.Left + 12`。
2. 贴右留缝 → `Right == rcWork.Right - 12`。
3. **Aero 半屏不受影响**：`AeroSnap=true, SnapGap=12`，拖到屏幕上边 → 宽度等于工作区宽，不加不减。
4. `SnapGap=0` 与加功能之前逐像素一致（出厂值必须零行为变化）。
5. `IsAnySnapped` 容差：窗口离左边正好 10px、`SnapGap=10`、`DragThreshold=1` → `ShouldDragWait` 返回 `true`（改之前 `false`）。

### 不建议做的部分

**不要把 `SnapGap` 套到 Aero Snap / 双击半屏 / 贴边最大化上。** 上游就是不套。更重要的是语义：用户开 Aero 要的是"这块屏幕的一半"，留缝之后既不是一半也不贴边，而且 Windows 自己的 Aero Snap 是零缝 —— 我们会变成唯一一个"半屏也带缝"的程序，用户第一反应是"没对齐"。要留缝的人开 `AutoSnap` 就够了。

---

## 二、WheelResize（拖动时滚轮调大小）

### 上游事实

- 上游**按映射表**，不按功能分类：`conf.Mouse[NACPB*(20+4)]`（`hooks.c:296`）里 `BT_WHEELD..BT_HWHEELU` 那几格填什么动作就干什么。`DoWheelActions`（`hooks.c:4974-5019`）内置 12 种：`AC_ALTTAB / AC_VOLUME / AC_TRANSPARENCY / AC_LOWER / AC_MAXIMIZE / AC_ROLL / AC_HSCROLL / AC_ZOOM / AC_ZOOM2 / AC_NPSTACKED / AC_NPLAYOUT / AC_SHRT`。
- "滚轮调大小" = **`AC_ZOOM` / `AC_ZOOM2` → `ActionZoom`（`hooks.c:3649-3732`）**。上游**没有** `AC_SCROLLRESIZE` 这种东西。
- 改哪个边：先 `SetEdgeAndOffset(&rc, state.prevpt)` 按**光标最近的那条边**定 `state.resize.x/y`，然后**每滚一格把那条轴翻到对面**（`hooks.c:3677-3696`）。所以连续滚是"一左一右交替长"，窗口在光标附近长大而不是往一个方向甩。`ZOOM2`（`center=1`）在 `RZ_XCENTER` 那支里两边一起改 = 等比。
- 步长：`div = shift ? ZoomFracShift(64) : ZoomFrac(16)`；每格移动 `dimension / div`，出厂 16 → 宽度每格变 1/16 ≈ 6.25%。
- 最小步长：`UCHAR T = shift ? 1 : SnapThreshold/2 + 1`（`hooks.c:3664`，出厂 20 → **T=11**）；`!conf.AutoSnap` 时强制 `T=1`。每格至少动 `max(T, dim/div)`。
- 最小尺寸钳制：走 `CLAMPWL/CLAMPHL` ← `GetMinMaxInfo`（目标窗口自己的 `WM_GETMINMAXINFO.ptMinTrackSize`，`hooks.c:3674-3675 / 3727-3728`）；先 `IsZoomed` 就先 `RestoreToMonitorSize`。
- **与目标程序打架**：靠返回值。`DoWheelActions` 返回 `1` = 吞滚轮；返回 `0` = `CallNextHookEx` 放行。`AC_ZOOM` 正常路径返回 1（`:3731`），唯一放行口是 `BlkLst.Scroll` 黑名单（`:4978-4980`，`[Blacklist] Scroll`）+ `IsResizable` 失败返回 0（`:3651`）。
- 还有一层：`state.blockaltup = ret && state.alt > BT_HWHEELU`（`:5017`）—— 吞了滚轮就顺手把 Alt 抬起也吞掉，否则松 Alt 会把菜单栏点亮。

### 我们这边现状

- `AltDragSink.OnMouse`（`:793`）的 `switch`（`:813-835`）**没有 wheel 分支**，`default: return false`。
- `Native.WM_MOUSEWHEEL`（`Native.cs:376`）声明了但**从未被引用**。
- `MSLLHOOKSTRUCT.mouseData`（`Native.cs:112`）在 `XButtonOf`（`AltDragSink.cs:2473`）里已用 `(ms.mouseData >> 16) & 0xFFFF` 取过高位字 —— 滚轮 delta 在同一位置，只是要按**有符号 short** 解释。

### 改哪里

**配置** `AppConfig.cs:107`（`ResizeRate`）之后：

```csharp
	/// <summary>
	/// 拖动期间滚轮缩放（AltSnap 的 AC_ZOOM / hooks.c:3649-3732）。
	/// 必须留一个能关的闸：DoWheelActions 返回 1 时滚轮被吞掉，而吞滚轮没有后悔药
	/// （用户想顺手滚一下页面就彻底没救）。出厂开。
	/// </summary>
	public bool WheelResize { get; set; } = true;

	internal const int DefaultZoomFrac = 16;
	internal const int DefaultZoomFracShift = 64;
	public int ZoomFrac { get; set; } = DefaultZoomFrac;
	public int ZoomFracShift { get; set; } = DefaultZoomFracShift;
```

`AppConfig.cs:543`（`ResizeAxesThreshold` 之后）：`ZoomFrac = Math.Clamp(ZoomFrac, 2, 255); ZoomFracShift = Math.Clamp(ZoomFracShift, 2, 255);`
（上游 `:6734-6735` 只夹下限 `max(2, …)`，无上限 —— 字段是 UCHAR，天然 ≤255。）

**新文件** `src/InputPlus/Modules/HoldDrag/Core/WheelResize.cs`：

```csharp
internal static int Step(int dimension, int zoomFrac, int snapThreshold, bool autoSnap, bool shift)
// div = shift ? ZoomFracShift : ZoomFrac
// T   = shift ? 1 : snapThreshold / 2 + 1
// 若 !autoSnap 或某轴居中 → T = 1
// return Math.Max(T, dimension / div)

internal static void Apply(int wheelDelta, int stepX, int stepY,
                           int minW, int minH, int maxW, int maxH,
                           ref Native.RECT rc,
                           ref DragEdge edgeX, ref DragEdgeY edgeY)

internal static int DeltaOf(uint mouseData) => (short)((mouseData >> 16) & 0xFFFF);
```

`Apply` 逐条照 `hooks.c:3677-3730`：

```
edgeX == Left   → rc.Right -= stepX;  edgeX = Right
edgeX == Right  → rc.Left  += stepX;  edgeX = Left
edgeX == Center → rc.Left -= s; rc.Right += s        （仅 ZOOM2/居中模式）
```

⚠ 方向按 `delta` 定：`delta < 0`（向用户方向滚）= 缩小，`delta > 0` = 放大。上游写法是"先按边算出四个增量，再统一 `if (delta<0) 收 / else 放`"（`hooks.c:3698-3710`），照抄这个结构就不会把方向搞反。

末尾钳制：`max(minW, min(maxW, w))`，且"改左边/上边时保持右边/下边不动"（`hooks.c:3722-3723`）。

**接线** `AltDragSink.cs:833`（`default:` 之前）：

```csharp
		case Native.WM_MOUSEWHEEL:
			return OnWheel(appConfig, pt, WheelResize.DeltaOf(ms.mouseData));
```

`AltDragSink.cs:866`（`OnButton` 闭合）之后新增 `OnWheel(AppConfig cfg, Native.POINT pt, int delta)`，三个前提顺序不能换：

1. `cfg.WheelResize` 且 `delta != 0`；
2. `_action` 是 `CodeMove`/`CodeResize`（对应上游只在 `state.alt && MOUVEMENT` 时走到）；
3. `(GetWindowLong(GWL_STYLE) & WS_THICKFRAME) != 0`（对应 `hooks.c:3651` 的 `IsResizable`）。

任何一条不满足 `return false` —— **这就是上游 `DoWheelActions` 返回 0 那条路**。全体包在 `lock (_gate)` 里（`MoveMouse` 会被 100ms 补帧定时器在线程池线程上调，见 `:60`），用 `alt.Track` 而不是 `GetWindowRect`（这是 `AltDrag.cs:157-165` 那条"跟手"注释的根 —— 目标窗口晚一拍也不会让滚轮缩放漂）。写回 `alt.EdgeX/EdgeY` 实现交替边。成功 `return true`（吞滚轮）。

**不要在 `OnWheel` 里调 `AdoptFollowAxis`** —— 那是给"光标斜着拖"用的，滚轮没有光标位移。

### 判据

`Step`：

| # | 输入 | 期望 |
|---|---|---|
| 1 | `(800, 16, 20, true, false)` | `50` |
| 2 | `(100, 16, 20, true, false)` | **`11`**（100/16=6 < T=11） |
| 3 | `(800, 16, 20, true, true)` | **`12`**（800/64=12 > T=1） |
| 4 | `(800, 16, 20, false, false)` | `50`（`!AutoSnap` 时 T 退化成 1，但 `dim/div` 仍优先） |
| 5 | `(176, 16, 20, true, false)` | `11` ← 边界：176/16=11 正好等于 T，不能是 12 |

`DeltaOf`：`0x00780000`→`120`；`0xFF880000`→**`-120`**；`0`→`0`。

`Apply`：`edgeX=Left, delta=+120, step=50` → `Left -= 50` 且 `edgeX→Right`；再来一格 → `Left += 50`（交替）且 `edgeX→Left`；`delta=-120` 方向相反；`w == minW` 时 `delta=-120` → `w` 不变、`Right` 不动。

接线断言：
1. 拖动中滚轮改大小：真窗口 `ActionLeft="Resize"`，`OnWheel(+120)` → 宽度变大且**只动一条边**（另一边坐标不变）。
2. 吞键：`OnWheel` 返回 `true`。
3. **不拖时不接管**：没起拖，`OnMouse(WM_MOUSEWHEEL)` 返回 `false` ← 最重要，否则正常滚页面会坏。
4. 不可缩放窗口（无 `WS_THICKFRAME`）→ `false`。
5. `cfg.WheelResize=false` → `false`。

### 与现有配置的冲突

- `ResizeBothAxes` / `ResizeAxesThreshold` / `AdoptFollowAxis` 管"光标斜拖时另一轴要不要收养"，滚轮没有光标位移，不交叉。
- `MoveRate` / `ResizeRate` / `RezTimer` 是抽帧，滚轮是离散事件，不走 `MoveMouse`，不受影响。

❓**待确认**：`_shift` 的取值时机。滚轮事件若比 Shift 的 keydown 先到，`_shift` 可能还是上一拍的值。要不要改用 `GetAsyncKeyState(VK_SHIFT) & 0x8000` 兜一次，得看真机时序。

---

## 三、MoveTrans（拖动时窗口半透明）—— 风险最高，最后做

### 上游事实

- 名字：**`[General] MoveTrans`**。`hooks.c:214` 声明 `UCHAR MoveTrans`，`hooks.c:322` 出厂 **255**。
- **`hooks.c:636` `if (conf.MoveTrans == 0 || conf.MoveTrans == 255) return;` → 0 和 255 都是"关"**。有效区间 1..254。
- 唯一实现：`hooks.c:632-666` 的 `SetWindowTrans()`（不是 `translucency.c`，上游没这个文件）。
- **按下就设，不等任何拖动阈值**：`hooks.c:5176`，在 `init_movement_and_actions()` 里 `ActionMove`/`ActionResize` 返回之后、`UpdateCursor()` 之后，无条件一行 `SetWindowTrans(state.hwnd)`。只在 `MOUVEMENT(action)` 这一支里；最小化/关闭/置顶那些动作不设。
- 松手还原：`hooks.c:5648`，`BUTTON_UP` 分支的**第一件事**就是 `SetWindowTrans(NULL)`，在"算不算点击/要不要补发"那些判断之前。
- 取消还原：`hooks.c:5730`，`UnhookMouse()` 里 `SetWindowTrans(NULL)`。Esc、钩子失效、窗口消失都走这条。
- **中途窗口被重建 → 透明度会丢，而且上游不会补**。`static HWND oldhwnd` 只在设和清两个时刻各读一次，拖动中间不复查。
- API 序列：`GetWindowLongPtr(GWL_EXSTYLE)` → 若已有 `WS_EX_LAYERED` 就 `GetLayeredWindowAttributes` 存 alpha；否则 `exstyle|WS_EX_LAYERED` 且记 `oldtrans=255`（= 本来不透明，还原时要摘位）→ `SetLayeredWindowAttributes(hwnd, 0, MoveTrans, LWA_ALPHA)`。
- 原始 alpha 只存在 `static BYTE oldtrans` —— **进程内、单窗口、崩溃即失**。这正是 v1.9.27 那次的坑。

### 上游两处 bug，**不能照抄**

1. **`hooks.c:638-642` + 还原路径的 `if (!oldtrans || oldtrans == 255)` 会摘掉别人的 layered 位。**
   `GetLayeredWindowAttributes` 失败或 `ctrans==0` 时 `oldtrans` 保持 0，还原时会把 `WS_EX_LAYERED` 摘掉。对 `UpdateLayeredWindow` 类窗口（WPF `AllowsTransparency`、我们自己的 `OsdWindow` / `OsdBandSurface`）这个 API 是失败的 → **上游会摘掉它们的 layered 位，等于把人家画好的分层窗口打成普通窗口**。

2. **`hooks.c:3343` 滚轮改透明度会永久丢原始 alpha。**
   `if (state.action.ac && MOUVEMENT(state.action)) SetWindowTrans((HWND)-1);` —— `(HWND)-1` 分支（`:638-642`）只做 `oldhwnd=NULL; oldtrans=0;` **不还原**。于是拖动中滚一下滚轮 → 拖动前那一档原始 alpha 被彻底丢弃 → 松手时 `SetWindowTrans(NULL)` 因为 `oldhwnd==NULL` 什么都不做 → 窗口停在滚轮最后调到的 alpha 上。**这就是"漏还原"的现成样本。**

### 我们这边现状

`Platform/Native.cs:930` 与 `:933` 的 `GetLayeredWindowAttributes` / `SetLayeredWindowAttributes` **已声明但从未被调用** —— 插入点现成，只是没接线。

### 改哪里

**配置** `AppConfig.cs:37` 之后：`internal const int DefaultMoveTrans = 255;`
`AppConfig.cs:101`（`AutoFocus`）之后：`public int MoveTrans { get; set; } = DefaultMoveTrans;`（注释里写死"0 与 255 都是关，有效区间 1..254"、"按下就生效，不等 DragThreshold"）
`AppConfig.cs:513` 之后：`MoveTrans = Math.Clamp(MoveTrans, 0, 255);`

字段名用 `MoveTrans` 而不是 `DragOpacity`：`AppConfig` 的约定是"字段名与 AltDrag.ini 一一对应"，用户拿原版 ini 对照不用二次翻译。

**新文件** `src/InputPlus/Modules/HoldDrag/Core/DragOpacity.cs`，三块：

```csharp
internal readonly record struct OpacityDecision(bool Apply, bool WasLayered, byte AlphaBefore, byte Target);

internal static OpacityDecision Decide(int moveTrans, long exStyle, bool probeOk, uint flags, byte alpha)
```

五条判据（第 3、4 条是上游没有的）：

1. `moveTrans is 0 or 255` → `Apply=false`。
2. `(exStyle & WS_EX_LAYERED) == 0` → `Apply=true, WasLayered=false, AlphaBefore=255`（还原 = 摘位）。
3. 已 layered 但 `probeOk == false` → **`Apply=false`** ← `UpdateLayeredWindow` 类窗口（WPF `AllowsTransparency`、我们自己的 `OsdWindow`/`OsdBandSurface`）探不出来，碰它就是把它画好的分层窗口打散。**宁可不做，不能做坏。**
4. 已 layered 且 `(flags & LWA_COLORKEY) != 0` → **`Apply=false`** ← 颜色键窗口用 `LWA_COLORKEY` 抠背景，我们给 `LWA_ALPHA` 会**顺手把颜色键撤掉**，用户看到"毛边突然回来了"。
5. 已 layered、`probeOk`、无颜色键 → `Apply=true, WasLayered=true, AlphaBefore=alpha`。

```csharp
internal static RestoreAction PlanRestore(OpacityDecision d)
// WasLayered == false            → StripLayered
// WasLayered && AlphaBefore==255 → StripLayered
// 其余                            → SetAlpha(AlphaBefore)
```

执行层：`Apply(nint hwnd, int moveTrans, ref DragOpacityState state)` / `Restore(nint hwnd, ref DragOpacityState state)`（幂等，`state.Applied == false` 立刻返回，随时可调含 Dispose）。

```csharp
internal struct DragOpacityState { internal bool Applied; internal bool WasLayered; internal byte AlphaBefore; }
```

**账本** `DragOpacityLedger` → `AppPaths.DataDir\drag-opacity.ledger`：
- 行格式 `0x{hwnd:X}:{pid}:{layered:0|1}:{alphaBefore}`
- `Apply` 成功后**先写盘再改窗口**（反过来就是"改了但没记上" = 无法救）。写盘失败也继续改窗口（不能因磁盘问题让功能静默失效），但要 `Log.Warn`。
- `Restore` 成功后 `File.Delete`。
- `RestoreAll()`：逐行读，`IsWindow(hwnd)` **且** `GetWindowThreadProcessId(hwnd) == pid` 才动（**pid 校验防 HWND 被别的进程复用** —— 没有它，一次崩溃可能把无关窗口的 layered 位摘掉），按 `PlanRestore` 归位，然后删文件。

### 接线：三个点，不是一个

1. **`AltDragSink.cs:1266` 之后**（`if (action != CodeMove && action != CodeResize) { return true; }` 闭合括号之后）→ `DragOpacity.Apply(num2, cfg.MoveTrans, ref _state.Opacity);`
   放在 1266 而不是 1218 之后，是因为 1230-1265 那段会把最小化/居中/置顶/关闭直接 `return` —— 那些动作不该把窗口变半透明（上游也只在 `MOUVEMENT` 分支里调）。

2. **`AltDragSink.cs:1355`（`EndDrag` 里 `StopTimers();`）之后** → `if (_state != null) DragOpacity.Restore(_hwnd, ref _state.Opacity);`
   必须在 `if (!_alt)` 那个条件**之前** —— `_alt` 在用户仍按着触发键时是 true，那时 `ResetDragState()` 不会被调用（1363-1366），还原就漏了。上游在 `BUTTON_UP` 分支开头无条件清，照它。

3. **`AltDragSink.cs:2054`（`ResetDragState` 里 `_state = null;` 之前）** → 同样的 `Restore`。
   兜底漏斗：`CancelDrag(1999)` / `AbortLostMouseUp(1984)` / `Dispose(2515)` / `EndDrag` 的 `if (!_alt)` 分支(1365) 全走这里。必须写在 `_state = null` 之前。

4. **`AltDrag.cs:194`（`AltState` 闭合 `}` 之前）** → `public DragOpacityState Opacity;`

### `--reset-opacity` 必须认这本账

**`WindowService.cs:529`（`RestoreAllOpacity()` 的 `try {` 之后、`EnumWindows` 之前）** → `done.AddRange(DragOpacityLedger.RestoreAll());`

原因：下面那条 `EnumWindows` 的判据是 `IsOurOpacityStep(alpha)`（`:511`），只认 215/175/135/90 四档。拖动透明的 alpha 是 1..254 任意值，**永远不会命中那四档** —— 不加这一遍，v1.9.27 那种"窗口永久半透明"会原样复现，而且更难查：用户根本没按过 `winTransparent`。

复用现成的 `WindowService.OpacityRestore`（`:514`），日志格式自动对齐。

**不要**把 `MoveTrans` 加进 `OurOpacitySteps`（`:508`）：那会让 `EnumWindows` 那一遍也去动它，两遍互相打。账本是唯一权威。

### 设置界面

`HoldDragView.xaml:280` 之后加 `MoveTransBox`；`HoldDragView.xaml.cs:135` / `:519` / `:649` 三处同步。

### 判据

`Decide`：

| # | 输入 | 期望 | 说明 |
|---|---|---|---|
| 1 | `moveTrans=255, exStyle=0` | `Apply=false` | 出厂值 = 关 |
| 2 | `moveTrans=0, exStyle=0` | `Apply=false` | 0 也是关（hooks.c:636） |
| 3 | `moveTrans=1, exStyle=0` | `Apply=true, WasLayered=false, AlphaBefore=255` | **最小有效值** |
| 4 | `moveTrans=254, exStyle=0` | `Apply=true, AlphaBefore=255` | 最大有效值 |
| 5 | `moveTrans=180, layered, probeOk=true, flags=LWA_ALPHA, alpha=255` | `Apply=true, WasLayered=true, AlphaBefore=255` | 本来不透明的 layered |
| 6 | 同上但 `alpha=140` | `AlphaBefore=140` | 原有半透明要原样记回来 |
| 7 | 同上但 `probeOk=false` | **`Apply=false`** | ULW 类窗口，不许碰（上游 bug 的反例） |
| 8 | 同上但 `flags=LWA_COLORKEY\|LWA_ALPHA` | **`Apply=false`** | 颜色键窗口，不许碰 |

`PlanRestore`：`WasLayered=false, AlphaBefore=255` → `StripLayered`；`WasLayered=true, AlphaBefore=255` → `StripLayered`；`WasLayered=true, AlphaBefore=140` → `SetAlpha(140)`；`WasLayered=true, AlphaBefore=1` → `SetAlpha(1)`（最小非零边界）。

接线断言：

1. **松手必还原**：真窗口（`TestHoldDrag` 第 24 行那套 `DragOwnWindowForTest = true` + 假光标已在用），`cfg.MoveTrans = 180`，走 `OnMouse(LBUTTONDOWN)` → 断言 `GetLayeredWindowAttributes` 读到 180；再 `LBUTTONUP` → 断言 alpha 回 255 且 `WS_EX_LAYERED` 位被摘掉。
2. **`_alt` 还按着也要还原**（堵 1363 那个漏）：松手前不释放触发键（`_alt` 保持 true），断言松手后 `_state != null`（说明没走 `ResetDragState`）而 alpha 已回 255。
3. **非移动动作不透明**：`ActionLeft = "Minimize"`，按下 → 断言 `WS_EX_LAYERED` 位没被动过。
4. **账本**：`Apply` 后断言 `drag-opacity.ledger` 存在且首行 hwnd 正确；`Restore` 后断言文件不存在。伪造一行"已死窗口"的账本，调 `WindowService.RestoreAllOpacity()`，断言不抛异常且文件被清掉。

### 「漏还原会怎样」—— 专门一段

- **原始 alpha 存哪**：内存 `AltState.Opacity.AlphaBefore`（跟着这次拖动走，天然不串下一次），磁盘 `drag-opacity.ledger`（跟着进程走，救崩溃）。
- **什么条件下一定会还原**，逐条：
  1. 正常松手 → `EndDrag:1355`。
  2. 松手时触发键还按着 → 同上（那一行在 `if (!_alt)` **之前**）。
  3. Esc → `CancelDrag:1999` → `ResetDragState:2054`。
  4. 鼠标 up 被钩子丢了、体检发现键已松 → `AbortLostMouseUp:1984` → 同上。
  5. 被拖的窗口中途消失 / 钩子被安全软件摘掉 → 同上那两条。
  6. 程序正常退出 → `Dispose:2515` → 同上。
  7. **进程被杀 / 崩 / 断电**（只能靠盘）→ 下次启动 `--reset-opacity` → `WindowService.RestoreAllOpacity:529` 先按账本救。
- **一定有救不回来的情形**：用户直接 `taskkill /f` 之后**再也不运行本程序**，那个窗口会一直半透明直到它自己关掉。这是"窗口属性被外部程序改了"的物理极限 —— 除非注册 `SetWindowBand` 级的看门狗，代价不值得。**上游连这一步都没有**（`oldtrans` 只是 static）。
- **不要**在 `Apply` 时把 `MoveTrans` 也塞进 `WindowService.OpacityOf`（`:581`）的缓存：那是 `winTransparent` 档位用的，混进去会让 `NextOpacity` 从 180 往上跳时算出没意义的下一档。

### 不建议做的部分

**不要提供"拖动中滚轮调透明度"（上游 `AC_TRANSPARENCY`）。** 不是难写，是它和目标一直接抢同一个窗口属性 —— 上游在这里有个实证 bug（`hooks.c:3343` 的 `SetWindowTrans((HWND)-1)` 把原始 alpha 丢掉不还）。要做对就得定义"拖动中改的透明度和拖动前那一档谁赢"，而这个语义对用户没法解释（同一根滚轮，拖动中改"临时遮罩"，`winTransparent` 改"永久档位"，两个值叠在一个 alpha 上）。本轮只做"拖动半透明固定一档 + 滚轮缩放"，语义彼此不交叉。

---

## ❓ 施工前的一处待确认

`AltDragSink._config` 是 `Func<AppConfig?>`（`:58`），每帧调用（`:1408` 的 `SnapEngine.SnapList = cfg.SnapList` 就是每帧同步）。`SnapGap` / `MoveTrans` / `ZoomFrac` 都从这个 `cfg` 读，所以"设置界面改完立刻生效"本来就已经成立。但这一点是**读代码推断的，没有跑起来验证**。如果施工时发现 `cfg` 是拖动开始时快照的，那三个功能都需要在 `BeginDrag` 里补一次重读。
