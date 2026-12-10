# 本轮审计统一口径（2026-12-10，v1.7.128）

## 对象与基线

- 产品源码：`D:\Local AI\git\Input-Plus源代码`（csproj `<Version>` = 1.7.128，HEAD `90103b9`，tag `v1.7.128`）
- 发布产物：`D:\software\myself\InputPlus.exe`
- 仓库：`git@github.com:QQQOrange/Input-Plus.git`
- 技术栈：C# / .NET 10 / WPF（`src/InputPlus`）、Rust 原生层（`src/iphook` 键盘钩子、`src/ipidx` 本地索引、`src/ipglass` 液态磨砂）、`src/InputPlus.Localization`

## 已知历史结论（**不要重复报告，但必须验证是否仍然存在**）

1. `docs/OPTIMIZATION-REVIEW-2026-12-03.md` — 六功能对照上游的 27 项优化建议 + 3 个已修 bug（BUG-1/2/3）
2. `docs/OPTIMIZATION-DONE-2026-12-03.md` — 上述 27 项的落地状态逐条记录（G3 部分、H3 不适用）
3. `docs/AUDIT-2026-12-03-ROADMAP.md` — 42 项系统级问题（发布/CI/架构/交互/性能），含"附录 B 无问题猎区"
4. `docs/GESTURE-WG2-PARITY.md`、`docs/gestures-vs-wg2.md`、`docs/wg2-settings-spec.md` — 手势与 WGestures 2 的对账
5. `docs/UI-CONSISTENCY-AUDIT-2026-12-03.md`、`docs/MEMORY-ARCH-REVIEW-2026-12-03.md`、`docs/CODE-REVIEW-2026-10-22.md`

**处理方式**：凡历史文档已记录的项，先到当前代码里核实行号与状态：
- 已修 → 在报告里一句话确认"已修"，不占篇幅；
- 仍存在 → 归入本轮清单，但注明"历史遗留 + 复核状态"；
- **只有本轮新发现的问题才是主要产出。**

## 硬性要求

1. **只读产品源码**。可以读任意文件、跑 `git log/diff`、grep、读上游源码；**不要修改 `src/` 下任何文件**（本轮并行多人审计，避免互相覆盖）。唯一允许写入的位置：`docs/audit-2026-12-10/` 下你自己的报告文件。
2. **每条结论必须有 `文件:行号` 证据**（当前 HEAD 的行号）。没有证据的猜测一律标注「推断」。
3. **区分"差异"与"缺陷"**：与上游实现不同 ≠ 错。先判断差异是否有意为之（读周边注释——本项目注释里常写着决策理由与复盘），再判断是否构成行为偏差或 bug。
4. **不要建议**照抄上游已知的坏实践（REALTIME 优先级、全局改 `SPI_SETWHEELSCROLLLINES`、`del_docs_ratio_before_merge(0.3)`、合并线程降到 1、手势钩子回调里加锁）。历史文档已论证过。
5. **优先级定义**：
   - **P0**：会导致数据丢失、崩溃、功能静默失效、或用户可感知的错误行为；
   - **P1**：与上游行为明显不一致且用户可感、或性能/资源有量级差异；
   - **P2**：一致性打磨、可维护性、边界场景；
   - **P3**：风格、注释、可读性。
6. **输出中文**，结构化（表格 + 分级标题），每项给出：现象 / 证据 / 上游怎么做 / 影响 / 建议动作 / 优先级。
7. 报告控制在 **150–300 行**，密度优先于篇幅。宁少而准，不要罗列。
8. 结论段落必须回答三个问题：①本模块与上游最关键的行为差异是什么（≤3 条）②现存最严重的 bug 是什么 ③哪 3 件事最值得先做。

## 上游参考根目录

`D:\Local AI\_归档\` 下：`WGestures 2`、`SmoothScroll`、`AltSnap-main`、`tantivy-main`、`AutoHotkey-alpha`、`liquidDX11-main`
