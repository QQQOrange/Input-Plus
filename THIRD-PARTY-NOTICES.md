# 第三方代码与许可声明 / Third-Party Notices

Input Plus 的「按住拖拽」(HoldDrag) 模块是从下面两个项目移植而来。移植代码保留了各自的
版权与许可要求；Input Plus 自身以仓库根目录的 `LICENSE` 为准。

## AltSnap

- 项目：AltSnap — https://github.com/RaymondGillibert/AltSnap
- 版本/来源：`AltSnap-main`（本地权威副本 `D:\Downloads\Compressed\AltSnap-main`）
- 许可：GNU General Public License v3.0 or later（`License.txt`）
- 版权：Copyright (C) 2022 Raymond Gillibert；上游 AltDrag Copyright (C) 2015 Stefan Sundin

被移植的部分（行号指 AltSnap-main 的 `hooks.c`）：

| AltSnap 位置 | 内容 | Input Plus 落点 |
|---|---|---|
| `hooks.c:454-466` | `IsSamePTT` / `IsPtDragOut`（同点判定、拖动阈值） | `Modules/HoldDrag/Core/AltDragSink.cs` `OnMove` / `StillInsideDragOut` |
| `hooks.c:3733-3775` | `ActionMove`：起拖、双击、`DragThreshold` → `DRAG_WAIT` | `AltDragSink.cs` `BeginDrag` / `ShouldDragWait` |
| `hooks.c:3776-3856` | `SetEdgeAndOffsetCF` / `SetEdgeToClosestSide` / `SetEdgeAndOffset`（`CenterFraction`、`SidesFraction`） | `Core/AltDrag.cs` 同名方法 |
| `hooks.c:4002-4044` | `ActionResize`：`ResizeCenter` 的 0/2/3 分支 | `AltDrag.cs` `ApplyResizeCenter` |
| `hooks.c:1365-1405` | `MoveWindowAsync`（resize 位反推） | `AltDragSink.cs` `WriteWindow`（`moveOnly` 判定） |
| `hooks.c:1410-1465` | `LetWindowKickBack`（`WM_SIZING` 让终端类程序按字符格回弹） | `AltDrag.cs` `LetWindowKickBack` / `WmszFlag` |
| `hooks.c:1469-1567` | `MoveResizeWindowNow_` / `MoveWindowNow`（flag 选择、`Sleep(8)`、`WM_SYNCPAINT`） | `AltDragSink.cs` `WriteWindow` |
| `hooks.c:1969-2060` | `RestoreOldWin` / `RestrictCursorToMon`（按比例重算锚点、Ctrl 夹光标） | `AltDrag.cs` `Rebase` / `AltDragSink.cs` `MoveMouse` |
| `hooks.c:2206-2392` | `MouseMoveNow`：`static RECT wnd`、`GetClipCursor`、缩放九宫格、锁轴 | `AltDragSink.cs` `MoveMouse`、`AltDrag.cs` `ResizeGeometry` |
| `hooks.c:5462-5515` | `LowLevelMouseProc` 的 WM_MOUSEMOVE：`SamePt` 去重、`DRAG_WAIT`、`RezTimer` 抽帧 | `AltDragSink.cs` `OnMove` |

## AltDrag

- 项目：AltDrag — https://github.com/stefansundin/altdrag
- 版本/来源：`altdrag-master`（本地副本 `D:\Downloads\Compressed\altdrag-master`）
- 许可：GNU General Public License v3.0
- 版权：Copyright (C) 2015 Stefan Sundin

HoldDrag 模块的早期版本是 AltDrag `hooks.c` 的逐条移植（`MouseMove`、`MoveSnap`/`ResizeSnap`、
九宫格分区、起拖流程），这部分框架仍在 `Modules/HoldDrag/Core/AltDrag.cs` 与
`AltDragSink.cs` 中沿用。

## 许可兼容性说明

AltSnap 与 AltDrag 均为 **GPLv3（或更新版本）**，本仓库对这两处的移植在 GPLv3 下分发。

**2026-12-12 已按第 1 种做法执行**：仓库根目录的 `LICENSE` 由 GPLv2 正文换成 **GPLv3 全文**
（674 行，文本取自 GNU 官方发布的 GPLv3）。此前那句"`LICENSE` 是 GPLv2 文本（未声明 or later）"
描述的是更换前的状态，已作废。

上游 CapsLock+（`wo52616111/capslock-plus`）为 **GPL-2.0**；`upstream/` 是它的未修改副本，
沿用 GPLv2 原许可，本文件不对它做任何再许可。

在本文件所声明的移植代码上，AltSnap/AltDrag 的原始版权与 GPLv3 条款继续适用。

---

## tantivy

- 项目：tantivy — https://github.com/quickwit-oss/tantivy
- 版本：0.27.0（vendored 于 `third_party/tantivy/`，作为 `src/ipidx` 的路径依赖随 `ipidx.dll` 分发）
- 许可：MIT（原文见 `third_party/tantivy/LICENSE`）
- 版权：Copyright (c) 2018 by the project authors, as listed in the AUTHORS file.
  （权利人清单见 `third_party/tantivy/AUTHORS`）
- 变更：含 Input Plus 的 2 处补丁（索引线程死因记录、原子写拒绝访问有界重试），
  详见 `third_party/tantivy/VENDOR.md`；`LICENSE`、`AUTHORS`、`CHANGELOG.md` 原样保留。
- 对外说明：本程序的本地全文索引基于 tantivy（MIT）构建，`ipidx` 为自有的 FFI/业务层。

### MIT License（tantivy）

```text
Copyright (c) 2018 by the project authors, as listed in the AUTHORS file.

Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated documentation files (the "Software"), to deal in the Software without restriction, including without limitation the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit persons to whom the Software is furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
```

## liquidDX11（玻璃着色器参考实现）

- 项目：liquidDX11 示例 `examples/example_win32_directx11/src/glass/`
  （`shaders.h`、`glass.h`、`glass.cpp`、`backdrop.cpp`；仅作参考，未作为运行库链接）
- 许可：MIT
- 版权：Copyright (c) 2026 poncipp (https://github.com/poncippg-spec)
- 说明：`src/ipglass/src/shaders.rs` 的玻璃着色器与 `src/InputPlus/Core/Glass/*` 的参数集
  参考了上述目录的公开实现。该示例目录的 MIT 适用于其项目自有源码（`src/`、`docs/`、`scripts/`
  与构建文件）；Dear ImGui 本体（Copyright (c) 2014-2026 Omar Cornut）及其它 UI/字体组件
  未被 `ipglass` 链接或使用，不在本条目范围内。

### MIT License（liquidDX11 glass example）

```text
MIT License

Copyright (c) 2026 poncipp (https://github.com/poncippg-spec)

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## 键盘钩子（`src/iphook`）参考说明

`src/iphook` 的实现过程中曾参考 AutoHotkey 公开仓库（GPLv2）的部分实现细节（线程消息泵的重试写法与若干判据注释）。当前合规分支已移除相关引用、注释与常数组合（重试改为指数退避并与超时参数解耦）。本说明仅记录事实；是否披露、披露范围与许可结论以律师意见为准（见 `docs/GATE.md` G2）。

