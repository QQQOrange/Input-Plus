# 自研内核来源复核（Wave K 五模块）

> 版本：v1.0（Wave M · M10）｜ 2026-12-17
> 范围：`src/InputPlus/Core/Scripting`（Lua 运行时）、`src/ipidx`（索引/搜索内核）、
> `src/InputPlus/Core/Qbar/Content/PdfTextExtractor.cs`、`src/InputPlus/Core/Qbar/ChinesePinyin.cs`、
> `src/InputPlus/Core/Windows/WmiBrightness.cs`。
> 口径限缩（先读这一段）：本页**只陈述「当前源码树里查不到第三方标识与第三方依赖」**。
> 它不证明独立创作过程，不构成法律意见；G2 律师书面意见、G6 FTO 专利检索仍为外部依赖（见 `docs/GATE.md`）。
> 与 `docs/COMPAT-REGISTER.md` 的分工：那页管「兼容层（读旧写新）」；本页管「自研内核的来源证据」。

## 1. 复核方法

三条互相独立的证据线，全部可在仓根用命令复跑（下节「结果」给实测输出）。

### 1.1 关键词 / 标识符扫描

对 Wave K 移除的五类第三方依赖，按库名 + 典型命名空间/包名逐个扫（大小写不敏感）：

| 目标 | 扫描对象 | 扫描词 |
| --- | --- | --- |
| Lua 运行时 | `src/InputPlus/Core/Scripting/` | `moonsharp` `lua-cs` `nlua` `luanet` `keralua` `moon#` `PUC-Rio` `Lua.org` |
| 索引/搜索 | `src/ipidx/src` `src/ipidx/tests` `src/ipidx/Cargo.toml` | `tantivy` `quickwit` `bincode` `serde` `regex-automata` `aho-corasick` `memmap2` `unicode-segmentation` |
| PDF 文本抽取 | `src/InputPlus/Core/Qbar/Content/PdfTextExtractor.cs` | `pdfpig` `pdfbox` `itext` `pdftotext` `poppler` `mutool` |
| 拼音 | `src/InputPlus/Core/Qbar/ChinesePinyin.cs` | `tinypinyin` `pinyin4net` `npinyin` `hyjiacan` `microsoft.international` |
| WMI 亮度 | `src/InputPlus/Core/Windows/WmiBrightness.cs` | `System.Management` `ManagementObject` `WbemScripting` `Roome` `Win32_Battery` |

另外在整棵 `src/`（`*.cs` / `*.rs` / `*.csproj` / `*.toml` / `*.xaml`）上按被删库名
（`moonsharp` / `pdfpig` / `tantivy` / `tinypinyin`）做一次总扫。

### 1.2 依赖清单（「装了谁」比「写了谁」更硬的证据）

- `src/ipidx/Cargo.lock`：`[[package]]` 条目数与 `name =` 清单；
- `src/ipidx/Cargo.toml` 的 `[dependencies]` 段；
- `src/iphook/Cargo.toml` 的 `[dependencies]` 段（本仓唯一有外部 crate 的 Rust 组件）；
- 全部 `src/*/*.csproj` 的 `PackageReference` 命中数（应为 0）。

### 1.3 SBOM 取证

`python tools/gen_sbom.py --strict --out <临时目录>`：组件数、带许可数、白名单数、缺失数。
脚本只读仓内依赖清单与 `licenses/`，不回写仓库。

## 2. 结果

以下命令均在 `D:/Local AI/git/Input-Plus源代码`（分支 `compliance/wave-m`，基线 `8ca6613`）执行，2026-12-17。

### 2.1 关键词扫描：全部 0 命中

| 命令（简写） | 实测 |
| --- | --- |
| `grep -rniE "moonsharp\|lua-cs\|nlua\|luanet\|keralua\|moon#\|PUC-Rio\|Lua\.org" src/InputPlus/Core/Scripting/` | `0` 行 |
| `grep -rniE "tantivy\|quickwit\|bincode\|serde\|regex-automata\|aho-corasick\|memmap2\|unicode-segmentation" src/ipidx/src src/ipidx/tests src/ipidx/Cargo.toml` | `0` 行 |
| `grep -niE "pdfpig\|pdfbox\|itext\|pdftotext\|poppler\|mutool" src/InputPlus/Core/Qbar/Content/PdfTextExtractor.cs` | `0` 行 |
| `grep -niE "tinypinyin\|pinyin4net\|npinyin\|hyjiacan\|microsoft\.international" src/InputPlus/Core/Qbar/ChinesePinyin.cs` | `0` 行 |
| `grep -niE "System\.Management\|ManagementObject\|WbemScripting\|Roome\|Win32_Battery" src/InputPlus/Core/Windows/WmiBrightness.cs` | `0` 行 |
| `grep -rniE "moonsharp\|pdfpig\|tantivy\|tinypinyin" src --include=*.cs --include=*.rs --include=*.csproj --include=*.toml --include=*.xaml \| wc -l` | `0` |

### 2.2 依赖清单：零第三方托管依赖

| 项 | 实测 |
| --- | --- |
| `src/ipidx/Cargo.lock` | `[[package]]` 1 条，`name = "ipidx"`（自身），无第三方 crate |
| `src/ipidx/Cargo.toml` `[dependencies]` | 空（注释写明零依赖：索引/查询/JSON 解析/正则子集/只读映射均在本 crate 内） |
| `src/iphook/Cargo.toml` `[dependencies]` | 只有 `windows = "0.62"`（微软官方 Win32 绑定）一个 crate |
| `grep -rn "PackageReference" --include=*.csproj src \| wc -l` | `0`（6 个 csproj 全部无 NuGet 包引用） |
| `python tools/gen_sbom.py --strict --out <tmp>` | `components=19 with_license=19 allowlisted=0 missing=0` |

### 2.3 逐模块文件清单（当前树中的实现体量）

| 模块 | 文件 | 行数 |
| --- | --- | --- |
| Lua 运行时 | `Core/Scripting/LuaSyntax.cs` `LuaRuntime.cs` `LuaStdLib.cs` `LuaPattern.cs` `LuaRunner.cs` | 949 / 946 / 758 / 485 / 732 |
| Lua 模板/模型 | `Core/Scripting/LuaTemplates.cs` `ScriptModels.cs` | 1174 / 192 |
| 索引内核 | `src/ipidx/src/lib.rs` `index.rs` `search.rs` `regex.rs` `json.rs` `mmap.rs` + `tests/fixture.rs` | 2107 / 762 / 1142 / 614 / 554 / 182 + 478 |
| PDF 文本抽取 | `Core/Qbar/Content/PdfTextExtractor.cs` | 1754 |
| 拼音 | `Core/Qbar/ChinesePinyin.cs` | 244 |
| WMI 亮度 | `Core/Windows/WmiBrightness.cs` | 332 |

`WmiBrightness.cs` 的做法是声明 Windows 自带的 WMI COM 接口（`CLSID_WbemLocator`）按虚表顺序调用，
只发两条固定查询（`WmiMonitorBrightness.CurrentBrightness` / `WmiMonitorBrightnessMethods.WmiSetBrightness`），
不引入外部托管 WMI 组件（文件头注释自述同样口径，见该文件 :7-11）。

### 2.4 结论（本页能证明的那一句）

按 2026-12-17 的实测，**这五个模块的当前源码树内查不到上列第三方标识符，全部 csproj 无 `PackageReference`，
`ipidx` 无第三方 crate，SBOM 19 个组件全部带许可且无 missing**。
Wave K 之后没有再引入第三方库（本轮 Wave M 也未改依赖）。

## 3. 边界（这几条必须一起读，不能只引上一节）

1. **只证明「当前源码树」**：扫描结论的时间点 = 上表命令的实测时间；之后新增依赖/文件要重跑（见 §4）。
2. **不证明独立创作过程**：旧实现与新实现出自同一作者/同一团队；「当前树里没有第三方标识」不等于
   「没有参考过旧实现」。本页不使用、也不支持 clean-room 之类的自认表述。
3. **不构成法律意见**：衍生性认定、许可义务、披露口径以 G2 律师书面意见为准；专利（FTO）以 G6 检索为准。
4. **不覆盖兼容层**：`src/InputPlus/Compat/*` 是有意保留的读旧兼容代码（见 `docs/COMPAT-REGISTER.md`），
   不在本页范围，也不按自研口径陈述。
5. **关键词扫描的固有局限**：按库名/命名空间扫描只能发现「明显残留」；系统性改名后的复制无法靠 grep 排除。

## 4. 待办

| # | 事项 | 归属 |
| --- | --- | --- |
| 1 | 律师复核本页 + `docs/GATE.md` 的 G2 条目（许可 / 披露 / 衍生性） | 外部依赖（G2） |
| 2 | G6 FTO 检索（手势 / 滚动 / 吸附 / 索引相关专利） | 外部依赖（G6） |
| 3 | 后续若新增 NuGet / crate / 本地库：先跑 `python tools/gen_sbom.py --strict` 重新取证并更新本页 | 工程（下个 Wave） |
| 4 | GATE 的 G2 / G6 状态保持「未闭合」；本轮不改许可、不宣称已合规 | 工程（口径） |
