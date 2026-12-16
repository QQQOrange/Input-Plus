# 第三方代码与许可声明 / Third-Party Notices

> **适用范围**：本文件是**主仓的发行物声明**，只陈述 `Input-Plus源代码` 源码树中实际存在或链接的第三方组件。
> 孵化仓 `InputPlus-Next` 的 `NOTICES.md` 是孵化器自身的声明（三个纯托管库的资产与工具来源），
> 两边各自独立、互不复制，各自只陈述自己仓里的事实。

Input Plus 的「按住拖拽」(HoldDrag) 模块源自下面两个上游项目。派生代码保留各自的
版权与许可要求；Input Plus 自身以仓库根目录的 `LICENSE` 为准。

## AltSnap

- 项目：AltSnap — https://github.com/RaymondGillibert/AltSnap
- 版本/来源：上游主干的本地快照（2026 年采集）
- 许可：GNU General Public License v3.0 or later（上游 `License.txt`）
- 版权：Copyright (C) 2022 Raymond Gillibert；上游 AltDrag Copyright (C) 2015 Stefan Sundin
- **派生关系（不变）**：`src/InputPlus/Modules/HoldDrag/Core/` 下的窗口移动/缩放、边缘吸附与拖拽状态机
  派生自 AltSnap 的鼠标拖拽实现，按 GPLv3 分发。本节只作署名与许可声明；上游文件位置对照不在此列出。

## AltDrag

- 项目：AltDrag — https://github.com/stefansundin/altdrag
- 版本/来源：上游主干的本地快照（2026 年采集）
- 许可：GNU General Public License v3.0（上游 `LICENSE`）
- 版权：Copyright (C) 2015 Stefan Sundin
- **派生关系（不变）**：HoldDrag 模块的早期版本派生自 AltDrag 的窗口拖拽与吸附实现，
  这部分框架仍在 `Modules/HoldDrag/Core/AltDrag.cs` 与 `AltDragSink.cs` 中沿用。

## 运行时库（NuGet）

随 `InputPlus.exe` 分发的直接依赖。许可原文已逐字节取回并放在 `licenses/`，
本表的版权行与许可名称与各包的 nuspec / 许可正文一致：

| 包 | 版本 | 许可 | 版权 | 许可原文 |
|---|---|---|---|---|
| MoonSharp | 2.0.0 | BSD-3-Clause | Copyright (c) 2014-2016, Marco Mastropaolo | `licenses/moonsharp-BSD-3.txt` |
| PdfPig | 0.1.16 | Apache-2.0 | Copyright (c) UglyToad（UglyToad/PdfPig） | `licenses/pdfpig-Apache-2.0.txt` |
| Interop.UIAutomationClient | 10.16299.0 | MIT | Copyright (c) 2019 Roman | `licenses/uiautomationclient-MIT.txt` |
| System.Management | 10.0.13 | MIT | Copyright (c) .NET Foundation and Contributors | `licenses/system-management-MIT.txt` |
| TinyPinyin.Net | 1.0.2 | MIT | Copyright (c) 2017 Jay.M.Hu | `licenses/tinypinyin-MIT.txt` |

文本来源备注（便于复核）：MoonSharp 与 TinyPinyin.Net 的 NuGet 包内**不含**许可文件，
故取各自官方仓库的 LICENSE；PdfPig 取官方仓库的 Apache-2.0 全文；Interop.UIAutomationClient 取包内
`LICENSE.txt`；System.Management 取 .NET 运行时仓库的 `LICENSE.TXT`（与其 nuspec 的 MIT 表达式一致）。

## 许可兼容性说明

AltSnap 与 AltDrag 均为 **GPLv3（或更新版本）**，本仓库对这两处的派生在 GPLv3 下分发。

**2026-12-12 已按第 1 种做法执行**：仓库根目录的 `LICENSE` 由 GPLv2 正文换成 **GPLv3 全文**
（674 行，文本取自 GNU 官方发布的 GPLv3）。此前那句"`LICENSE` 是 GPLv2 文本（未声明 or later）"
描述的是更换前的状态，已作废。

上游 CapsLock+（`wo52616111/capslock-plus`）为 **GPL-2.0**；`upstream/` 是它的未修改副本，
沿用 GPLv2 原许可，本文件不对它做任何再许可。

在本文件所声明的派生代码上，AltSnap/AltDrag 的原始版权与 GPLv3 条款继续适用。

---

## tantivy

- 项目：tantivy — https://github.com/quickwit-oss/tantivy
- 版本：0.27.0（vendored 于 `third_party/tantivy/`，作为 `src/ipidx` 的路径依赖随 `ipidx.dll` 分发）
- 许可：MIT（原文见 `third_party/tantivy/LICENSE`，随包副本见 `licenses/tantivy-MIT.txt`）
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
- 许可：MIT（随包副本见 `licenses/liquidDX11-glass-example-MIT.txt`）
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
