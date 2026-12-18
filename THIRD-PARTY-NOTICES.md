# 第三方代码与许可声明 / Third-Party Notices

> **口径（留痕式声明）**：本文件同时陈述两类事实 ——
> ① **当前源码树**实际存在或链接的第三方组件（见「当前源码树实际第三方依赖」：vendored tantivy 0.27.0
> 及其 Rust crates、`src/iphook` 的 Rust crates）；
> ② **历史版本**（v1.9.50 及以前）曾随包分发、现已从当前树移除的组件（AltSnap / AltDrag 历史派生、
> 5 个 NuGet 运行时库）。
> **历史版本已产生的许可义务不因本文件更新而撤回**：已发布版本的分发仍受当时所附许可约束。
> 本文件不是法律意见；许可切换、披露范围与衍生性最终认定以律师书面意见为准（`docs/GATE.md` G2）。

> **适用范围**：本文件是**主仓的发行物声明**，只陈述 `Input-Plus源代码` 源码树中实际存在或曾随包分发的第三方组件。
> 孵化仓 `InputPlus-Next` 的 `NOTICES.md` 是孵化器自身的声明（三个纯托管库的资产与工具来源），
> 两边各自独立、互不复制，各自只陈述自己仓里的事实。

Input Plus 的「按住拖拽」(HoldDrag) 模块的早期版本源自下面两个上游项目。历史版本中的派生代码
保留各自的版权与许可要求（GPLv3）；Input Plus 自身以仓库根目录的 `LICENSE`（GPLv3）为准。
当前分支的 HoldDrag 实现位于 `src/InputPlus.HoldDrag/`（隔离重写）。

## AltSnap

- 项目：AltSnap — https://github.com/RaymondGillibert/AltSnap
- 版本/来源：上游主干的本地快照（2026 年采集）
- 许可：GNU General Public License v3.0 or later（上游 `License.txt`）
- 版权：Copyright (C) 2022 Raymond Gillibert；上游 AltDrag Copyright (C) 2015 Stefan Sundin
- **派生关系（历史留痕）**：v1.9.50 及以前随包分发的 HoldDrag 实现中，原 `src/InputPlus/Modules/HoldDrag/Core/`
  下的窗口移动/缩放、边缘吸附与拖拽状态机派生自 AltSnap 的鼠标拖拽实现，按 GPLv3 分发。
  该目录在合规改造中已删除（见 `docs/PROVENANCE-LEDGER.csv` 的 `DELETED_WAVEE` 行）；当前实现位于
  `src/InputPlus.HoldDrag/`（隔离重写）。历史版本的 GPLv3 义务继续适用；派生关系的最终认定与披露口径
  以律师意见（`docs/GATE.md` G2）为准。本节只作署名与许可声明；上游文件位置对照不在此列出。

## AltDrag

- 项目：AltDrag — https://github.com/stefansundin/altdrag
- 版本/来源：上游主干的本地快照（2026 年采集）
- 许可：GNU General Public License v3.0（上游 `LICENSE`）
- 版权：Copyright (C) 2015 Stefan Sundin
- **派生关系（历史留痕）**：HoldDrag 模块的早期版本派生自 AltDrag 的窗口拖拽与吸附实现，这部分框架
  原位于 `Modules/HoldDrag/Core/AltDrag.cs` 与 `AltDragSink.cs`；该目录已在合规改造中删除，
  当前树不再包含这两个文件。历史版本的 GPLv3 义务继续适用；最终认定与披露口径以律师意见
  （`docs/GATE.md` G2）为准。

## 许可兼容性说明

AltSnap 与 AltDrag 均为 **GPLv3（或更新版本）**；历史版本中这两处的派生在 GPLv3 下分发。
仓库根目录的 `LICENSE` 为 **GPLv3 全文**（2026-12-12 由 GPLv2 正文更换为 GNU 官方发布的 GPLv3 全文，674 行）。
在本文件所声明的历史派生代码上，AltSnap/AltDrag 的原始版权与 GPLv3 条款继续适用。

上游 CapsLock+（`wo52616111/capslock-plus`）为 **GPL-2.0**；`upstream/` 是它的未修改副本，
沿用 GPLv2 原许可，本文件不对它做任何再许可。

在 G2（律师意见）未闭合前，本仓库继续以 GPLv3 发布，不宣称「已切换许可」「已 clean room」或「零法律风险」。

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

## 历史记录：运行时库（NuGet，v1.9.50 及以前随包，当前已移除）

v1.9.50 及以前随 `InputPlus.exe` 分发过下列 5 个 NuGet 依赖。当前 `src/InputPlus/InputPlus.csproj`
**不含任何 `PackageReference`**，当前源码树不再引用、也不再随包分发这些包。下表保留当时的版本 / 许可 / 版权行，
以及当时放在 `licenses/` 的许可原文文件名（现行 `licenses/` 只列当前依赖的许可文本；历史副本见已发布版本目录）：

| 包 | 版本 | 许可 | 版权 | 历史许可原文（现行 `licenses/` 不再收录） |
|---|---|---|---|---|
| MoonSharp | 2.0.0 | BSD-3-Clause | Copyright (c) 2014-2016, Marco Mastropaolo | `licenses/moonsharp-BSD-3.txt` |
| PdfPig | 0.1.16 | Apache-2.0 | Copyright (c) UglyToad（UglyToad/PdfPig） | `licenses/pdfpig-Apache-2.0.txt` |
| Interop.UIAutomationClient | 10.16299.0 | MIT | Copyright (c) 2019 Roman | `licenses/uiautomationclient-MIT.txt` |
| System.Management | 10.0.13 | MIT | Copyright (c) .NET Foundation and Contributors | `licenses/system-management-MIT.txt` |
| TinyPinyin.Net | 1.0.2 | MIT | Copyright (c) 2017 Jay.M.Hu | `licenses/tinypinyin-MIT.txt` |

当时文本来源备注（便于复核）：MoonSharp 与 TinyPinyin.Net 的 NuGet 包内**不含**许可文件，
故取各自官方仓库的 LICENSE；PdfPig 取官方仓库的 Apache-2.0 全文；Interop.UIAutomationClient 取包内
`LICENSE.txt`；System.Management 取 .NET 运行时仓库的 `LICENSE.TXT`（与其 nuspec 的 MIT 表达式一致）。

当前树内的替代实现（均为自研，不依赖上述包）：脚本引擎 = `Core/Scripting/` 自研 Lua 运行时；
PDF 文本抽取 = `Core/Qbar/Content/PdfTextExtractor.cs`；拼音 = `Core/Qbar/ChinesePinyin.cs`；
WMI 亮度 = `Core/Windows/WmiBrightness.cs`；UI Automation 改用 .NET 桌面运行时内置的
`System.Windows.Automation`（Microsoft .NET，MIT）。框架依赖发布（`--self-contained false`）
不随包分发 .NET 运行时，由用户机器上的 .NET 10 桌面运行时提供。

---

## 当前源码树实际第三方依赖

当前树内第三方代码依赖：
- `src/ipidx`：vendored tantivy 0.27.0（`third_party/tantivy/`）及 `src/ipidx/Cargo.lock` 解析出的
  135 个传递 Rust crates（构建期路径依赖 / crates.io 依赖，逐个组件与 SPDX 表达式见
  `tools/gen_sbom.py` 生成的 CycloneDX SBOM）；
- `src/iphook`：15 个 Rust crates（构建期拉取的库，见下表）。
主程序 `InputPlus.csproj` 无 NuGet `PackageReference`。

### Rust crates（`src/iphook/Cargo.lock`，15 个）

| crate | 版本 | 许可 |
|---|---|---|
| windows | 0.62.2 | MIT OR Apache-2.0 |
| windows-collections | 0.3.2 | MIT OR Apache-2.0 |
| windows-core | 0.62.2 | MIT OR Apache-2.0 |
| windows-future | 0.3.2 | MIT OR Apache-2.0 |
| windows-implement | 0.60.2 | MIT OR Apache-2.0 |
| windows-interface | 0.59.3 | MIT OR Apache-2.0 |
| windows-link | 0.2.1 | MIT OR Apache-2.0 |
| windows-numerics | 0.3.1 | MIT OR Apache-2.0 |
| windows-result | 0.4.1 | MIT OR Apache-2.0 |
| windows-strings | 0.5.1 | MIT OR Apache-2.0 |
| windows-threading | 0.2.1 | MIT OR Apache-2.0 |
| proc-macro2 | 1.0.107 | MIT OR Apache-2.0 |
| quote | 1.0.47 | MIT OR Apache-2.0 |
| syn | 2.0.119 | MIT OR Apache-2.0 |
| unicode-ident | 1.0.27 | (MIT OR Apache-2.0) AND Unicode-3.0 |

许可原文（取自本机 cargo registry 的 crate 源码目录，逐字节复制）放在 `licenses/`：
`windows-rs-MIT.txt`、`windows-rs-Apache-2.0.txt`（windows 系，Copyright (c) Microsoft Corporation）；
`rust-proc-macro-MIT.txt`、`rust-proc-macro-Apache-2.0.txt`（proc-macro2 / quote / syn / unicode-ident）；
`unicode-ident-Unicode-3.0.txt`（Unicode License V3，Copyright (c) 1991-2023 Unicode, Inc.）；
`tantivy-MIT.txt`（tantivy，Copyright (c) 2018 by the project authors）。
`tools/license.sha256` 登记 `LICENSE` 与上述 6 份文本的 sha256；`tools/gen_sbom.py` 生成的
CycloneDX SBOM 以本表为准（`src/ipidx` 135 个 crates + `src/iphook` 15 个 crates + 4 个历史/参考条目 = 154 个组件；
vendored tantivy 本体作为本地路径依赖不入 SBOM，其许可见上节与 `licenses/tantivy-MIT.txt`）。

## 键盘钩子（`src/iphook`）参考说明

`src/iphook` 的早期实现曾参考 AutoHotkey 公开仓库（GPLv2）的部分实现细节（线程消息泵的重试写法与若干判据注释）。当前合规分支已把键盘钩子运行时整体重写为独立的策略状态机与平台边界（消息专用窗口投递命令、按代际“先装后卸”轮换重装、吞键判定与 Win32 调用分离），不再沿用上述重试环、判据与常数组合。本说明仅记录事实；是否披露、披露范围与许可结论以律师意见为准（见 `docs/GATE.md` G2）。
