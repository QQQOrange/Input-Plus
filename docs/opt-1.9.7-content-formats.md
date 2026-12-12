# 1.9.7 正文索引：Tier B/C 格式覆盖的可行性与代价评估

> **2026-12-12 补记**：许可证已由仓库所有者决定**整体改 GPLv3**，`LICENSE` 已换成 GPLv3 全文，
> `README.md` / `README.en.md` / `THIRD-PARTY-NOTICES.md` / `DELIVERY.md` 同步改；上游实测为
> **GPL-2.0（不是 3.0）**，本次换证未取得上游书面许可，风险见 `DECISIONS.md` D29。
> 本文档中凡出现"`LICENSE` 是 GPLv2 正文""许可证三处矛盾/待定"的段落，描述的都是**决定之前**的状态，
> 为可审计保留原样，不再逐行改写。

> 只读分析产物。**本文未改任何产品代码。**
> 仓库 `D:\Local AI\git\Input-Plus源代码`，main。分析起于 `20a6e48`，结论落笔时工程师的 Tier A 已提交为
> **`fc2f960 feat(content): 正文抽取补齐 odf/epub/rtf 与 docx/pptx 非正文，白名单并成单一真源`**
> （`TextExtractor.cs` 655 行）。本文的"现状"按 **`fc2f960`** 描述（内容与提交前的工作区一致，已逐条复核行号）。
> 所有体积数字均为**本机实测**（`dotnet 10.0.402`，与 `InputPlus.csproj` 同发布配置），测量方法与原始输出见 §8 证据附录。

---

## 0. 结论先行

1. **【B：旧版二进制 Office】不引 NPOI。** 两条硬理由：**① 编译器裁决 NPOI 2.8.1/2.7.4/2.6.2/2.5.6 全都不含 `NPOI.HWPF`、`NPOI.HSLF`、`NPOI.XSLF`（CS0234）** —— 它只能给你 `.xls`，拿不到 `.doc` 和 `.ppt`；**② 为一个 `.xls` 要付 +23.69 MiB**（实测 169,121 B → 25,014,003 B），其中 `libSkiaSharp.dll` 一个原生库就占 11.09 MiB，与 `TextExtractor.cs:16-20` 选 PdfPig 时写下的"纯托管、无原生依赖"取舍直接冲突。
2. **【B：唯一可行路线】自研 CFB(OLE2) 读取器 + MS-DOC / MS-XLS / MS-PPT 最小文本抽取，纯托管、零依赖、零体积。** 估算 1,000–1,450 行（拆解见 §4.6）。先 `.doc`，再 `.xls`，`.ppt` 最后。排 **1.9.8**，不进 1.9.7。
3. **【C：扫描 PDF OCR】明确不做，下一版也不优先。** 不是"稍贵"，是**结构性不可行**：`MaxFileBytes` 默认 **2 MiB**（`AppSettings.cs:1617`），200 dpi 扫描件每页 100–500 KB ⇒ 50 页就是 5–25 MB，**绝大多数扫描 PDF 在 `ContentIndex.cs:969` 就被 `too-large` 挡掉，根本到不了 OCR 那一层**。
4. **【C：前提必须纠正】** team-lead 说"用户机器上已有 OCR 能力，请查清现成的 OCR 实现" —— **仓库里一个 OCR 实现都没有**：`grep -rn "OCR\|Ocr"`（排除 bin/obj/artifacts）零命中，无 `Windows.Media.*`、无 `Windows.Data.Pdf`、无百度 OCR 端点/密钥；`InputPlus.csproj:9` 原话"**本程序一行 WinRT 类型都没用**"。C 的代价要从**从零引入 +25.04 MiB** 算起，不是"接一下现有的"。（见 §5.0）
5. **【顺带 7 类】只有 `.vsdx`/`.vsdm` 和 `.eml`/`.mht` 值得进 1.9.7**（各 20–120 行、纯托管、零体积，复用现成 `FromOpc`/`StripHtml`）。`.chm`、`.one` 明确不做；`.msg`、`.xps`、`.wps/.et/.dps` 等 CFB 或需样本验证。
6. **【两个阻塞项，不在工程侧】** ① **许可证**：仓库里**三方六份文件三个说法**（`LICENSE`=GPLv2 正文且未声明 "or later" / `README.md:1303`+`README.en.md:740`=GPL-3.0 / `THIRD-PARTY-NOTICES.md:39-49`=已知矛盾并要求二选一）——**这是法律取舍，团队不自行决定，已上报用户**（§5.6、§8.10）。② **Tier B 需要 5 个真实样本**才能开工，清单已成表、**可直接转发给用户**（§4.8）。

---

## 1. 现状表（按 `fc2f960`，已含工程师 Tier A 提交）

### 1.1 索引链路

| 层 | 文件 | 事实 |
|---|---|---|
| 倒排与查询 | `src/ipidx/`（Rust，vendored tantivy 0.27.0，MIT） | **只做倒排与查询，不解析任何文档格式**。正文分词器 `NgramTokenizer::all_ngrams(2,3)` + `LowerCaser` + `RemoveLongFilter(64)`（`src/ipidx/src/lib.rs:2050-2058`）；路径/标题类用 `all_ngrams(1,2)`（`lib.rs:429-435`） |
| 抽取 | `src/InputPlus/Core/Qbar/Content/TextExtractor.cs` | **格式覆盖面的唯一真源**。`MaxChars = 64_000`、`MaxReadBytes = 8 MB` |
| 调度 | `ContentIndex.cs` | `IncrementalLoop` / `BuildWorker` 均 `ThreadPriority.Lowest`；`TryMakeDoc`（`:969` `too-large`、`:981` 隐藏/临时 + `CloudPlaceholder`）→ `:987` 调 `TryExtract` |
| 上限 | `AppSettings.cs:1617 / :1620` | `MaxFileBytes = 2 MiB`（UI clamp 1–512 MB）、`MaxPdfPages = 50`（UI clamp 1–2000） |

### 1.2 `TextExtractor.Supported` 当前覆盖（`fc2f960`，**66 项**）

| 族 | 扩展名 | 实现 |
|---|---|---|
| PDF | `pdf` | PdfPig 0.1.16，逐页 `page.Text`，受 `maxPdfPages` 限制 |
| OOXML | `docx docm dotx` `xlsx xlsm xltx` `pptx pptm` | `ZipArchive` + `XmlReader`。**`fc2f960` 新增**：docx 的 `header*.xml`/`footer*.xml`/`footnotes`/`endnotes`/`comments`（`:304-311`）；pptx 的 `ppt/notesSlides/`（`:346-358`） |
| ODF | `odt ods odp` `fodt fods fodp` | **`fc2f960` 新增**（`:113-125`）。前三个复用 OPC 通路，后三个走 `XmlText` |
| 电子书 | `epub` | **`fc2f960` 新增**（`:394`），OPC 通路 |
| 富文本 | `rtf` | **`fc2f960` 新增**（`:430`），手写解析 |
| 纯文本 | `txt text md markdown log rst tex` `json xml csv tsv ini cfg conf toml yaml yml properties` `html htm xhtml` | BOM → UTF-8 严格 → GB18030 |
| 源码 | `cs java js mjs ts tsx jsx py rs go c cc cpp h hpp css scss less sql sh bash ps1 bat cmd lua vb php rb` | 纯文本通路 |

`DefaultExtensionsCsv`（`:79-83`）已与 `Supported` **并成同一真源**，**66 项**全部出厂默认开启（自检 `TestQbarContentWhitelistSource` 双向断言）。

> **计数口径（别再对不上）**：**66** 是真值，取自**运行期** `Supported.Count`，工程师逐行加也是 66；
> 我上一版写 68 是笔误。核对方法（我这边复核用）：
> ```bash
> sed -n '80,83p' src/InputPlus/Core/Qbar/Content/TextExtractor.cs | tr -d '"+ \n' | tr ';' '\n' | grep . | sort -u | wc -l
> # → 66
> ```
> 1.9.7 追加 `.vsdx` / `.vsdm` 两项之后落地为 **68**（截至本文落笔 `fc2f960`，`grep -c vsdx` = 0，工程师尚未提交）。
> **以后引用这个数一律以运行期为准，不要按文档表格数。**

### 1.3 项目自己写下的三条取舍（这是判断 Tier B/C 的**宪法**）

`TextExtractor.cs:14-20` 原文：

> 支持面按**能不能离线、准不准**挑的：
> · docx / xlsx / pptx：Office 的 OPC 就是 zip + xml，用 `ZipArchive` + `XmlReader` 直接取文本节点 —— **不引第三方库**，也不会因为用户没装 Office / WPS 就抽不出字（**Windows 自带的 IFilter 恰恰依赖装没装**）；
> · pdf：PdfPig（**纯托管、MIT、无原生依赖**）。加密/损坏/扫描件会失败，失败计数会显示在设置页，不假装成功；

`InputPlus.csproj:5-13` 原文（体积取舍）：

> 目标框架**不带平台版本**……带平台版本会让 SDK 引用 `Microsoft.Windows.SDK.NET.Ref` 那套 WinRT 托管投影，单文件包直接多 25.7 MB（`Microsoft.Windows.SDK.NET.dll` 25,717,792 字节 + `WinRT.Runtime.dll` 528,944），而**本程序一行 WinRT 类型都没用**。实测：不带平台版本 12.7 MiB，带了 37.7 MiB。

⇒ 任何 Tier B/C 方案必须在下面三道门里通过：
**门一：离线**（不得依赖用户装了 Office/WPS/网络）；
**门二：纯托管**（不引入原生 dll）；
**门三：体积**（一个已经为了 25.7 MB 拒绝 WinRT 的项目，不可能为 `.xls` 接受 +23.69 MiB）。

---

## 2. 缺口表

| # | 格式族 | 状态 | 用户感知 | 缺口性质 |
|---|---|---|---|---|
| G1 | `.doc` `.xls` `.ppt`（Word/Excel/PowerPoint 97-2003） | **完全不支持**，落 `unsupported` | 搜不到任何旧版 Office 文件正文，且设置页只说"不支持"，不说"我们知道的格式" | 真缺口（中文政企环境存量仍大） |
| G2 | `.wps` `.et` `.dps`（WPS 自有格式） | 完全不支持 | 同上 | 真缺口，但**需样本验证**内部结构 |
| G3 | 扫描版 PDF（无文字层） | `FromPdf` 返回 `empty`（PdfPig 抽不到字） | 扫描件搜不到，设置页显示失败计数里最多的是 `pdf` 空正文 | 真缺口，但代价结构性偏高（§5） |
| G4 | `.eml` `.mht` `.msg` | 完全不支持 | 邮件导出件搜不到 | `.eml`/`.mht` 便宜；`.msg` 需 CFB |
| G5 | `.xps` | 完全不支持 | 少见 | 便宜但抽取**近似**（字形索引） |
| G6 | `.vsdx` | 完全不支持 | 少见 | 很便宜（OPC + XML） |
| G7 | `.chm` `.one` | 完全不支持 | 少见 | 昂贵（LZX / MS-ONE） |
| G8 | `.xlsb`（二进制 xlsx） | 完全不支持 | 少见 | 昂贵（BIFF12 记录流），本文不展开 |

---

## 3. 方法论说明：为什么"体积"必须实测

单文件发布（`PublishSingleFile=true` + `SelfContained=false` + `IncludeNativeLibrariesForSelfExtract=true`）的体积**不等于** nupkg 体积，也不等于 lib 目录 dll 之和 —— 单文件会对托管 dll 做压缩，而原生 dll 走 `IncludeNativeLibrariesForSelfExtract` 直接嵌入。所以本文全部用**同配置 publish 后的 exe 字节数**做差，基线是同一份空 WPF 工程：

| 工程 | 单文件 exe 字节数 | 差 |
|---|---|---|
| 基线（`net10.0-windows`，空 Main） | **169,121** | — |
| + NPOI 2.8.1 | **25,014,003** | **+24,844,882 B = +23.69 MiB** |
| + NPOI 2.7.4 | **18,038,269** | **+17,869,148 B = +17.04 MiB** |
| TFM 改 `net10.0-windows10.0.22000.0`（不写任何 WinRT 代码） | **26,421,196** | **+26,252,075 B = +25.04 MiB** |

最后一行与 `csproj:7-10` 声称的 25.7 MB 互相印证（`Microsoft.Windows.SDK.NET.dll` 25,718,784 B + `WinRT.Runtime.dll` 532,480 B = 26,251,264 B）。

---

## 4. 【B】旧版二进制 Office `.doc` / `.xls` / `.ppt`

### 4.1 四候选对比表（结论列全部有据，见下方逐条展开）

| | **NPOI** | **Apache POI 官方 .NET** | **OLE 自解析** | **Windows IFilter** |
|---|---|---|---|---|
| 是否存在 | 2.8.1（2025） | **不存在**。POI 是 Java 项目，官方从无 .NET 移植 | 自己写 | 系统组件 |
| 能覆盖 | **只有 `.xls`**（HWPF/HSLF 已不存在） | — | `.doc` `.xls` `.ppt` 三个都能 | 取决于装了哪个 IFilter |
| 许可证 | Apache-2.0 **+ OSMF EULA**（收入 ≥ US$10k 需按月付费，构建期强制 `AcceptNPOIOSMFLicense`） | — | 无（自研） | 系统组件，无 |
| 体积（实测） | **+23.69 MiB**（2.7.4 为 +17.04） | — | **+0** | **+0** |
| 原生 dll | **是**：`libSkiaSharp.dll` 11,628,896 B | — | 否 | 否 |
| 加密文件 | HSSF 支持解密（`Biff8EncryptionKey`）；HWPF/HSLF 无实现 | — | 需自己判 FIB `fEncrypted` | 由 IFilter 决定 |
| 损坏文件 | 抛异常（要 catch-all） | — | 需自己全链防御 | COM 异常，可能崩宿主 |
| 中文 `.doc` 质量 | **无法评估 —— 没有 HWPF** | — | 高（piece table 的 UTF-16 分支） | 高（但依赖装了 Word/WPS） |
| 违反项目宪法 | **门二（原生 dll）、门一（需接受 EULA）、门三** | — | 不违反 | **门一**（`TextExtractor.cs:16-18` 明写） |

### 4.2 NPOI：许可证不是 Apache-2.0 那么干净

`npoi.2.8.1.nuspec` 里 `license` 字段指向 `OSMFEULA.txt`（`licenseUrl` 已被弃用为 `aka.ms/deprecateLicenseUrl`）。包内**同时**有 `LICENSE`（Apache-2.0 全文）和 `OSMFEULA.txt`。后者原文关键段落：

> This Open Source Maintenance Fee Agreement … an open source software project licensed under the **Apache License 2.0** … Project offers a **Binary Release** of the Software to Users in exchange for a maintenance fee.
> **1. Applicability** … The Fee applies only to Users that use the Software as part of revenue-generating activities and have an annual gross revenue greater than or equal to **US$10,000**.
> **4. Conflicts with OSI License** … the OSI License shall govern. This Agreement applies only to the Binary Release…

而且**这是构建期强制的**：实测 `dotnet publish` 输出

```
warning : NPOI: You must accept the OSMF EULA license to use NPOI.
          Add <AcceptNPOIOSMFLicense>true</AcceptNPOIOSMFLicense> to your project file.
```

`NPOI.targets(8,5)`。也就是说，1.9.7 若引 NPOI，`InputPlus.csproj` 里就必须出现一行 `<AcceptNPOIOSMFLicense>true</AcceptNPOIOSMFLicense>` —— 对一个以 GPL 分发的免费软件，这是一条需要用户侧自行判断的法务声明，**而它换来的只有一个 `.xls`**。

### 4.3 NPOI：`HWPF` / `HSLF` 根本不存在（这是决定性的一条）

这一条我不是靠搜索或推测，是**让编译器裁决**的。工程只做一件事：逐个引用目标类型。

```
PackageReference Include="NPOI" Version="2.8.1"   →
  Program.cs(3,42): error CS0234: 命名空间"NPOI"中不存在类型或命名空间名"HWPF"
  Program.cs(4,42): error CS0234: 命名空间"NPOI"中不存在类型或命名空间名"HSLF"
  Program.cs(5,42): error CS0234: 命名空间"NPOI"中不存在类型或命名空间名"XSLF"
  Program.cs(7,42): error CS0234: 命名空间"NPOI"中不存在类型或命名空间名"HWPF"   (HWPF.Extractor.WordExtractor)
  Program.cs(8,42): error CS0234: 命名空间"NPOI"中不存在类型或命名空间名"HSLF"   (HSLF.Extractor.PowerPointExtractor)
                                              ← 只有 POIFS.FileSystem.POIFSFileSystem 编译通过
```

逐版本重跑，**2.7.4 / 2.6.2 / 2.5.6 全部同一个结果**（每次都只有 `HSLF`/`HWPF`/`XSLF` 三条 CS0234）。

字节流层面的旁证（`lib/net10.0/`，UTF-8 元数据里检索命名空间字符串）：

```
NPOI.Core.dll        HSSF=94  XWPF=0   HSLF=0  HWPF=0  POIFS=46
NPOI.OOXML.dll       HSSF=8   XWPF=57  HSLF=0  HWPF=0  POIFS=13
NPOI.OpenXml4Net.dll HSSF=0   XWPF=0   HSLF=0  HWPF=0  POIFS=1
NPOI.OpenXmlFormats  HSSF=0   XWPF=0   HSLF=0  HWPF=0  POIFS=0
```

⇒ NPOI 能给你的只有 **HSSF(`.xls`) + XWPF(`.docx`) + XSSF(`.xlsx`)**。后两个我们已经用 `ZipArchive` + `XmlReader` 自己做完了（还省了 20 MiB），所以 NPOI 的**全部增量价值 = 一个 `.xls`**。

另有一个独立包 `NPOI.HWPF`，但 NuGet 上**只有 `2.3.0` 一个版本**（历史 fork，`projectUrl` 指向 `github.com/ziyunhx/npoi`，`copyright` Neuzilla，`licenseUrl` 是已下线的 `npoi.codeplex.com/license` ⇒ **许可证事实不可核**），且依赖 `NPOI 2.3.0`（会把整个 NPOI 钉回 2016 年）+ `SharpZipLib 0.86.0`（2013 年，已知漏洞）。不可用。

### 4.4 NPOI：体积去向（实测明细，非单文件发布，便于归因）

NPOI 2.8.1：

| dll | 字节 | 说明 |
|---|---|---|
| `libSkiaSharp.dll` | **11,628,896** | **原生**。仅 NPOI 的画图/图片导出用，文本抽取用不到 |
| `BouncyCastle.Cryptography.dll` | 4,924,576 | 加密 OOXML/OLE 用 |
| `NPOI.OpenXmlFormats.dll` | 2,227,712 | OOXML schema 类（我们已有更轻的路） |
| `NPOI.Core.dll` | 2,091,520 | **HSSF/POIFS 在这里** |
| `MathNet.Numerics.dll` | 1,602,560 | 图表数学 |
| `NPOI.OOXML.dll` | 1,553,920 | XWPF/XSSF |
| `ICSharpCode.SharpZipLib.dll` | 258,048 | 替代 `System.IO.Compression` |
| `ZString.dll` / `Enums.NET.dll` / `NPOI.OpenXml4Net.dll` / `Microsoft.IO.RecyclableMemoryStream.dll` / `ExtendedNumerics.BigDecimal.dll` | 192,512 / 123,392 / 108,032 / 65,968 / 36,864 | |

NPOI 2.7.4 把 SkiaSharp 换成 `SixLabors.ImageSharp 2.1.10`（**纯托管**，1,806,848 B）+ `SixLabors.Fonts 1.0.1`（1,135,616 B），所以小 6.65 MiB —— 但仍 +17.04 MiB，因为 `BouncyCastle` 在 2.7.4 是 7,072,536 B（2.8.1 换了更小的构建）。**2.7.4 还额外引入 ImageSharp 的许可证问题**（3.x 起是 Six Labors Split License，2.1.10 是 Apache-2.0，但钉在 2.1.10 意味着此后无法升级）。

**能不能只引 `NPOI.Core.dll` 单程序集、把剩下 21 MiB 丢掉？** 实测不能：只挂 `HintPath` 引 `NPOI.Core.dll` 时，`NPOI.HWPF` / `NPOI.HSLF` 编译不过（同上 CS0234）—— 它们本来就不在任何 dll 里。HSSF 那条路能编过，但 `NPOI.Core.dll` 的图片相关类型与 SkiaSharp 有 IL 引用，`ExcludeAssets="runtime"` 属于未受支持用法，一旦某条代码路径触到就 `FileNotFoundException`，与"永不抛"（`TextExtractor.cs:24`）冲突。**不做这种赌。**

### 4.5 NPOI 的文本质量：能测的那一半是好的

`.xls` 中文往返**实测通过**（用 NPOI 2.8.1 写一个含中文的 `.xls` 再读回）：

```
[write] bytes=4096
[read] 身份证号码|北京市朝阳区建国路88号|  ///  混合ABC文字123与标点，。；：|  ///
```

⇒ HSSF 的中文（含全角标点、中英混排）**完全正确**。质量不是问题，**问题是拿不到 `.doc`，而体积是为它付的**。

`.doc` 的中文质量**无法用 NPOI 评估 —— 因为没有 HWPF**。这一点必须诚实标注：任何"HWPF 对中文 .doc 支持良好"的说法，在 2.5.6 及之后的 NPOI 上都**没有可执行的对象**。（Apache POI 的 Java 版 HWPF 对中文 `.doc` 是可靠的，因为 `.doc` 的 piece table 在 `fCompressed==0` 时就是 UTF-16LE；但那是 Java，不是 .NET。）

### 4.6 推荐：自研 CFB + 三个最小抽取器（纯托管、零依赖、零体积）

**为什么这是唯一过得了三道门的路**：门一过（全离线、不依赖 Office）；门二过（零原生 dll）；门三过（+0 字节）。代价是行数和格式边角风险。

工作量拆解（估算，按"读规范 + 写 + 自检"算）：

| 模块 | 依据 | 估算行数 | 难点 |
|---|---|---|---|
| **CFB/OLE2 读取器**（三格式共用） | MS-CFB | 250–350 | 512B 头、FAT/DIFAT 扇区链、MiniFAT（<4096B 流）、目录红黑树、大端/小端混用 |
| `.doc`（MS-DOC） | MS-DOC | 300–450 | FIB → `Table` 流 → `Clx` piece table → 每 piece 按 `fcCompressed` 选 CP1252 或 **UTF-16LE**；fast-save 多 piece、域代码、脚注 |
| `.xls`（MS-XLS, BIFF8） | MS-XLS | 300–400 | `Workbook` 流 → `BOUNDSHEET` → `SST(0x00FC)` 的 **`CONTINUE` 跨记录字符切分**（最容易错的一处）+ `LABELSST(0x00FD)`/`NUMBER`/`RK` |
| `.ppt`（MS-PPT） | MS-PPT | 150–250 | `Document` 流 → `TextCharsAtom(0x0FA0, UTF-16LE)` + `TextBytesAtom(0x0FA8, CP1252)` + `CString`。三者里**最简单** |
| **合计** | | **1,000–1,450 行** | |

**推荐顺序与理由**：`.doc` 先做（中文政企存量最大、`UTF-16LE` 分支对中文天然友好）；`.xls` 第二（`SST` 的 `CONTINUE` 是唯一硬骨头）；`.ppt` 最后（最简单但存量最少）。

**挂载点（三个格式完全同构，一个任务就能落）**：
1. `TextExtractor.Supported`（`:46-63`）加 `"doc", "xls", "ppt"`；
2. `DefaultExtensionsCsv`（`:79-83`）**必须同步加**，否则自检 `TestQbarContentWhitelistSource` 立刻红（这正是那条自检存在的意义）；
3. `TryExtract` 的 `switch`（`:97`）加 `case "doc": case "xls": case "ppt":`，走 `FromLegacyOffice(path, ext)`；
4. **新增上限**：旧格式**没有 zip 结构**，但有"记录条数"型炸弹（`SST` 可以声明 10 万个字符串）。建议：沿用 `MaxReadBytes = 8 MB`（`FileStream` 读头 8 MB 足够覆盖绝大多数 `.doc/.xls`），**新增 `MaxLegacyPieces = 4096`**（piece table / sheet / slide 数量上限）与 `MaxLegacyStreamBytes = 8 MB`（单个 CFB 流解压后上限），超出返回新原因码 `legacy-too-complex`；
5. **新增原因码**：`legacy-encrypted`（FIB `fEncrypted` / `EncryptionInfo` 流存在）、`legacy-corrupt`（CFB 头签名不是 `D0 CF 11 E0 A1 B1 1A E1`）。二者分开，用户才知道"加密了"和"文件坏了"不是一回事；
6. **自检**：三个格式各要一个"手工构造的最小样本"（constructor-built byte 数组，不能依赖本机有无 `.doc` 文件）；中文断言必须包含**全角标点**与**中英混排**，与上面 HSSF 那条实测同规格。

**风险与回滚**：三个格式拆三个提交，各自可单独 revert；与 `TextExtractor` 现有 OPC/PDF 通路零交叉，不进 `ContentIndex`；`Supported` 少一项就是"少支持一个格式"，不会让已有格式变坏。

### 4.7 其余三个候选为什么落选

- **Apache POI 官方 .NET 版**：**不存在**。POI 是 Apache 的 Java 项目，从未发布 .NET 移植。NetBeans/IKVM 路线的产物要背上 JVM（数十 MB 且是原生），违反门二、门三。**此候选应直接划掉，不必再评估。**
- **OLE 自解析**：这就是 §4.6 的推荐本身。单列为候选时它同时是"最贵但唯一可行"的选项。
- **Windows IFilter**：技术上能在 Windows 上装 `Word Document Filter` 后拿到高质量文本，但 —— `TextExtractor.cs:16-18` 已经把这条路写死否决了：IFilter "**恰恰依赖装没装**"，而 Office/WPS 的 IFilter 只在装了对应软件（且位数匹配，64 位进程要 64 位 IFilter）的机器上存在。再加上 IFilter 是 COM，在 `ThreadPriority.Lowest` 的后台线程里调用第三方 COM 组件，一旦对方崩就是整个进程崩 —— 违反 `TextExtractor.cs:24` 的"**永不抛**"。**否决理由与项目既有取舍一致，不是新加的。**

### 4.8 落地前需要的真实样本清单（**可直接转发给用户**）

§8.9 已经交代：本文对 `.doc/.xls/.ppt` 的中文质量判断是**基于格式规范的结构性判断**，不是实测 —— 因为本机
`Documents`/`Desktop`/`Downloads`/`Program Files` 下 `find` 不到任何 `.doc/.xls/.ppt`。
Tier B 开工前需要用户提供下面 **5 个样本**（每个都不必大，100 KB 以内即可，**内容可否脱敏由用户决定**）。
每个样本后面写明"**验的是哪条解析路径**"和"**没有它会漏掉哪种失败**"：

| # | 样本要求 | 验的解析路径 | 没有它会漏掉什么 |
|---|---|---|---|
| **①** | **中文正文 + 全角标点**（`，。；：“”` 等），中英混排 | MS-DOC 的 piece table → `fCompressed==0` 走 **UTF-16LE**；MS-XLS 的 `SST` 压缩/非压缩两种字符编码 | 中文整体乱码或只剩 ASCII —— 这是最容易"看起来成功、实际全是问号"的一类。**最低限度的一个，没有它不能开工** |
| **②** | **含表格**（≥2 列表格，最好有合并单元格） | MS-DOC 的表格文本在 piece table 里与正文同流，但**单元格分隔靠 `\x07`**；MS-XLS 的 `BOUNDSHEET` 多 sheet + `RK`/`NUMBER` 数值单元格 | 会把整张表拼成一行长字符串、或把 `\x07` 当可见字符写进索引，导致搜到的摘要里全是怪符号；多 sheet 只抽到第一张 |
| **③** | **含图片与文本框/艺术字** | MS-DOC 的 `PlcfSpa`/`OfficeArt` 区段与正文的**穿插顺序**；MS-PPT 的 `TextCharsAtom` 在含图形页里的位置 | 文本框里的字**整个丢**（它是 `TextBox` 子文档，不在主文档流里）；或把图片二进制当文本塞进索引，把 `MaxChars` 提前撑满 |
| **④** | **经过多次编辑 / 另存为的旧文件**（Word 的 fast-save 会留下**多段 piece table**） | MS-DOC 的 `Clx` 多 `Pcdt`、`PlcPcd` 的乱序 `fc`；MS-XLS 的 `CONTINUE` 跨记录字符切分 | 只抽到最后一次编辑的那一段、或抽到**重复内容**；`SST` 的 `CONTINUE` 切在字符中间时会**串字/错位**（这是 BIFF8 最经典的坑） |
| **⑤** | **加密的**（打开要密码） | `CFB` 里是否存在 `EncryptionInfo` 流；MS-DOC 的 `FIB.fEncrypted` | 不加这层判断，要么抛异常带崩扫描线程（违反"永不抛"），要么把密文当乱码索引进去，用户搜到的是噪声。**这件事只需要一个加密样本就能定，且必须返回 `legacy-encrypted` 而不是 `unsupported`** |

**另外两个"最好也给，但不阻塞开工"的**：

| # | 样本 | 为什么 |
|---|---|---|
| ⑥ | `.ppt`（含中文备注/文本框） | `.ppt` 排最后，但 `TextBytesAtom(CP1252)` 与 `TextCharsAtom(UTF-16LE)` **两条路要各验一次**，中文只会走后者 |
| ⑦ | `.wps` / `.et` / `.dps` **各一** | §6 已标"需样本验证"。有了它才能回答"能不能复用同一解析器"，否则 Tier B 之后这三项仍然悬空 |

> **给用户的说明模板**（可直接粘）："为了支持旧版 Office 文件（`.doc/.xls/.ppt`）的全文搜索，需要 5 个样本文件，
> 分别覆盖：中文正文、含表格、含图片文本框、多次编辑过的、加密的。文件请控制在 100 KB 以内，内容可以做脱敏替换
> （只要**结构和字符类型**保持原样）。这些文件只用于本地验证抽取路径，不会进仓库、不会上传。"

---

## 5. 【C】扫描版 PDF 走 OCR

### 5.0 先纠正前提：仓库里没有任何 OCR 实现

team-lead 的任务描述是"用户机器上已有 OCR 能力，请先查清 `src/InputPlus/` 里现成的 OCR 实现（`Windows.Media.Ocr` 与百度 OCR 两条路，找它们的入口与接口）"。**这个前提不成立**，证据：

| 检查项 | 命令 | 结果 |
|---|---|---|
| OCR 代码 | `grep -rn "OCR\|Ocr"`（排除 `bin/obj/artifacts`） | **零命中** |
| WinRT | `grep -rn "Windows\.Media\|Windows\.Data\|Windows\.Graphics"` | 只有 `System.Windows.Media`（WPF），**无任何 WinRT 命名空间** |
| 百度 OCR | `grep -rn "aip\.baidubce\|ocr\.bdmov\|textRecognize\|API_KEY"` | **零命中** |
| 还原图 | `grep "Microsoft.Windows.SDK.NET.Ref" src/InputPlus/obj/project.assets.json` | **0 次** |
| 项目自述 | `InputPlus.csproj:9` | "**本程序一行 WinRT 类型都没用**（界面全是 WPF，系统能力全是 P/Invoke）" |

⇒ C 的代价必须从"**从零引入**"算，而不是"接一下现有能力"。这也意味着：**任何 OCR 方案的第一笔账就是 +25.04 MiB**，因为 OCR 的可用实现里只有 `Windows.Media.Ocr` 是离线的（Tesseract 是原生 dll；百度/腾讯 OCR 是在线 API，直接违反门一）。

### 5.1 核实：PdfPig **不能**渲染页面位图（证据）

| 证据 | 内容 |
|---|---|
| 程序集内引用计数（`UglyToad.PdfPig.dll` 0.1.16 字节流） | `SkiaSharp`=0、`ImageSharp`=0、`System.Drawing`=0、`PdfiumViewer`=0、`Windows.Data`=0 |
| 公共 API | 没有任何 `ToImage` / `ToBitmap` / `GetBitmap` / `RenderPage` 成员。XML 文档里 `Render*` 的全部命中都是 `RenderGlyph` / `RenderXObjectImage` / `RenderInlineImage` —— 这些是 `BaseStreamProcessor<T>` 上**由调用方实现的内部回调**（"Render glyph implement."），不是"把页画成像素" |
| 包依赖 | `pdfpig.0.1.16` 的 nuspec 无任何图像库依赖；`lib/net9.0/` 只有 7 个纯托管 dll，合计 5,721,600 B |

⇒ **PdfPig 是"文本 + 矢量模型"库，不是渲染器。** 扫描件（页面只有一张图、无文字层）用 PdfPig 只能得到空字符串 —— 这正是 `FromPdf` 现在返回 `empty` 的原因。**要 OCR 必须先有渲染器，这一步绕不过去。**

### 5.2 三条渲染路线的对比（体积全部实测）

| | **`Windows.Data.Pdf`**（WinRT） | **PDFium** | **MuPDF** |
|---|---|---|---|
| 引入方式 | TFM 改 `net10.0-windows10.0.22000.0` | NuGet `bblanchon.PDFium.Win32 161.0.8206` + 托管包装 | NuGet `MuPDFCore`（**只有 prerelease**，最新 `2.0.2-a3`） |
| 体积 | 见下方**关键反转** | `pdfium.dll` win-x64 = **8,073,216 B（7.70 MiB）**，nupkg 11,619,887 B | 未实测（原生库拆到独立包，且许可证已成否决理由，体积不影响结论） |
| 原生 dll | **无** | 有 | 有 |
| 许可证 | 系统组件 | BSD-3（Chromium） | **AGPL-3.0** |
| 在 `net10.0-windows`（TPV 7.0）下可用？ | **不可用**。实测 `error CS0103: 当前上下文中不存在名称"Windows"` | 可用（纯 dll + P/Invoke） | 可用 |
| 稳定性 | 系统组件，随 OS 更新 | 随包版本走，需自己管 dll 落地 | 同左 |

**关键反转（这一条决定了整个 C 的结论）：`Windows.Data.Pdf` 的 25 MiB 不是它的成本，是 OCR 的成本。**

因为 OCR 唯一离线可用的实现 `Windows.Media.Ocr` **本身就是 WinRT**。也就是说：

- 只要做 OCR ⇒ 必须付 `Microsoft.Windows.SDK.NET.Ref` 那 25.04 MiB（实测 169,121 → 26,421,196）；
- 那 25.04 MiB 里**已经包含了 `Windows.Data.Pdf`** ⇒ 渲染器**免费**；
- 反过来选 PDFium ⇒ 在 25.04 MiB 之上**再**加 7.70 MiB ⇒ **纯多付**。

实测验证这两个类型都在同一投影里，且**本机 OCR 语言包齐全**：

```
Windows.Media.Ocr.OcrEngine            ← 编译通过
Windows.Data.Pdf.PdfDocument           ← 编译通过
Windows.Data.Pdf.PdfPageRenderOptions  ← 编译通过
ocr-lang: en-US
ocr-lang: zh-Hans-CN                   ← 简体中文 OCR 可用（本机实测）
```

⇒ **PDFium 与 MuPDF 都不该选**。前者多付 7.70 MiB 换零收益；后者除了多付体积还要把整个项目**从 GPL 改成 AGPL**（见 §5.6）。

### 5.3 实测耗时（本机，Win11，A4）

用 WPF 画一页 A4@200 dpi 的中文正文（1654×2338，PNG 1,188 KB），再走 `BitmapDecoder` → `OcrEngine(zh-Hans-CN).RecognizeAsync`；另用手构造的单页 A4 PDF 走 `PdfDocument` 渲染：

```
[bitmap] 1654x2338 png=1188 KB
[ocr] engine=zh-Hans-CN ok
[ocr] run0 = 316 ms   run1 = 267 ms   run2 = 258 ms      lines=40
[pdf] load = 33 ms, pages=1
[pdf] render page0 run0 = 227 ms  run1 = 117 ms  run2 = 118 ms   bytes=679471
```

⇒ **单页 ≈ 117（渲染）+ 258（OCR）≈ 375 ms**，首页 545 ms（含 `LoadFromFileAsync` 33 ms 与初始化）。
⇒ 默认 `MaxPdfPages = 50` ⇒ **一张 50 页扫描件 ≈ +19 s**；UI 上限 2000 页 ⇒ **≈ 12.5 min**。全程在 `ThreadPriority.Lowest` 线程（`ContentIndex.cs:598-604 / 739-747`），不卡界面，但**索引建成时间被拉长一个量级**。
（注：真实扫描件每页是一整张位图，渲染只是解码 + 缩放，**比上面用矢量文字页测出的 117 ms 更便宜**；所以 375 ms 是偏保守的估计。）

### 5.4 实测质量问题：中文 OCR 输出**逐字插空格**

这是最容易被忽略、但对我们这套索引**最致命**的一条。同一个引擎识别上面那页中文，`OcrResult.Lines[0].Text` 实际是：

```
本 地 搜 索 的 全 文 能 力 评 估 报 告 第 一 章 旧 版 二 进 制 Offi ce 文 档 的 抽 取 代 价
身 份 证 号 码 北 京 市 朝 阳 区 建 国 路 八 十 八 号 测 试 中 文 讠
```

三处问题：
1. **每个汉字之间一个空格**（`Windows.Media.Ocr` 按"词"切，CJK 每字算一个词）；
2. **拉丁词被拆开**：`Offi ce`；
3. **行尾截断**：`...中 文 讠`（`识` 只剩左半边）。

为什么第 1 条是致命的：正文分词器是 `NgramTokenizer::all_ngrams(2,3)`（`src/ipidx/src/lib.rs:2054`）。`本地搜索` 生成 bigram `本地`、`地搜`、`搜索`；而 OCR 文本 `本 地 搜 索` 生成的是 `本 `、` 地`、`地 `… —— **`本地` 这个 bigram 不存在**，用户搜 `本地搜索` **打不中**。
而现成的 `Clean`（`TextExtractor.cs:632-654`）只把**连续**空白折叠成一个空格，**不会删掉 CJK 之间的单个空格**。

⇒ 必须新增一步"删除两个 CJK 之间的空格"。而这一步会**顺手把 `Offi ce` 这类被 OCR 拆开的拉丁词越修越坏**（删 CJK 间空格无法区分 `本 地` 和 `Offi ce`；若规则只对 CJK 对生效，`Offi ce` 留空格 ⇒ 搜 `Office` 仍然打不中）。这是一个**没有干净解**的质量窟窿，只能靠"接受召回损失"或"上词典"，两者都超出 1.9.7 的范围。

### 5.5 结构性死结：`MaxFileBytes = 2 MiB` 让绝大多数扫描件**根本到不了 OCR**

`AppSettings.cs:1617` → `MaxFileBytes = 2 * 1024 * 1024`（2 MiB）。`ContentIndex.cs:969`：

```csharp
if (info.Length > _options.MaxFileBytes) { reason = "too-large"; return false; }
```

200 dpi 的彩色扫描件每页大约 100–500 KB（取决于压缩），所以：
- 5 页扫描件 ≈ 0.5–2.5 MB（**已到边界**）
- 50 页扫描件 ≈ 5–25 MB（**必然 `too-large`**）

⇒ 要让 OCR 真正有用，**必须同时抬 `MaxFileBytes`**。而 `MaxFileBytes` 是索引器的全局闸门，抬它等于让**所有格式**的文件都变大 —— 这是把一个"小众格式的增强"变成"全局行为变更"，与 1.9.7 的收敛基调相反。
（另外 `MaxChars = 64_000` 也会截断：一页 OCR 约 1,500 字，50 页 ≈ 7.5 万字，直接截掉一半。）

### 5.6 许可证口径矛盾（三处说法不一致；**这是法律取舍，不是工程取舍**）

> **口径说明**：本节此前写过"上游 Capslock+ 采用 GPL-3.0"，**那是错的，已作废**。
> 实测 `upstream/LICENSE` 与 `upstream/license` **两份都是 GPL v2 正文**（`Version 2, June 1991`，见 §8.10）。
> 真正声称 GPL-3.0 的是**我们自己**的 `README.md:1303` 与 `README.en.md:740`。谢谢 team-lead 纠正。

仓库里**三处**说法互不一致：

| # | 位置 | 说什么 |
|---|---|---|
| 1 | `LICENSE`（仓根） | **GPL v2 正文**，且**未声明 "or later"** |
| 2 | `README.md:1303` / `README.en.md:740` | "本项目同样遵循 **GPL-3.0**"；理由写的是"上游 Capslock+ 采用 GPL-3.0" —— **该理由与 `upstream/LICENSE` 的事实不符** |
| 3 | `THIRD-PARTY-NOTICES.md:39-49`「许可兼容性说明」 | 已**明确记录**这个矛盾，并要求二选一（见下） |

`THIRD-PARTY-NOTICES.md:41-49` 原文（这是仓库里最完整的一份记录，比我上一版的分析更权威）：

> AltSnap 与 AltDrag 均为 **GPLv3（或更新）**。Input Plus 仓库根目录的 `LICENSE` 是 **GPLv2**
> 文本（未声明 "or later"）。GPLv2-only 与 GPLv3 代码组合发布，按 FSF 的解释需要 GPLv3 授权；
> 二者并不等价。本条留给仓库所有者确认：
> 1. 若 Input Plus 整体按 GPLv3（或更高）发布 —— 只需把 `LICENSE` 更新为 GPLv3 文本并保留本文件；
> 2. 若 Input Plus 必须维持 GPLv2-only —— 则需要从权利人处取得 GPLv3 → GPLv2 的兼容许可，
>    或移除 HoldDrag 模块中来自 AltSnap 的部分。

⇒ 矛盾的实质不是"文档写错了"，而是 **`LICENSE`(v2-only) 与 HoldDrag 里 AltSnap/AltDrag 的 GPLv3 代码已经并存**。这是**法律取舍，不是工程取舍：团队不自行决定，已上报用户。** 本文只按两种假设各自给结论，不选边。

**据此重算 MuPDF/AGPL 的结论链**（结论不变，依据要写对）：

| 假设 | 与本项目的关系 | MuPDF(AGPL-3.0) 可用性 |
|---|---|---|
| **A. 按现状**（`LICENSE` 的 GPLv2-only） | GPLv2-only 与 **GPLv3 已不兼容**（AltSnap 那一段本身就是待解问题），更谈不上 AGPL | **不兼容，不能用** |
| **B. 按 `README` 声称**（GPLv3 / or later） | AGPL-3.0 通过 §13 与 GPLv3 兼容 | 技术上可组合，但**整包必须变成 AGPL**（网络服务端也要开源）—— 为渲染 PDF 而换整包许可证 |

⇒ **两种假设下都不选 MuPDF**，只是理由不同：A 是"不能用"，B 是"不该为此付整包换证的代价"。这条也提示：**在许可证取舍落定之前，任何新增第三方依赖都应该先按"最严格的 GPLv2-only"假设审一遍**（NPOI 的 OSMF EULA 也一样，见 §4.2）。

### 5.7 C 的结论

**"能做，但代价明显大于收益"—— 而且不是"稍贵"，是结构性不可行。** 七条实测代价叠加：

1. 仓库从零引入 OCR，**+25.04 MiB**（169,121 → 26,421,196，实测）；
2. 必须换 TFM 到带平台版本，`csproj:5-13` 记录的"不带平台版本"是刻意决定，且 `SupportedOSPlatformVersion` 限制会让现有 `EnsureSupportedOs()` 的逻辑需要重看（`NETSDK1135`）；
3. 单页 ≈ 375 ms，50 页 ≈ 19 s，**索引建成时间拉长一个量级**；
4. `MaxFileBytes = 2 MiB` 让绝大多数扫描件**到不了 OCR**，要动就得改全局闸门；
5. 中文 OCR 输出逐字插空格，与 `all_ngrams(2,3)` 冲突，**搜 `本地搜索` 打不中 `本 地 搜 索`**，且与 `Clean` 不兼容；
6. 拉丁词会被拆（`Offi ce`），没有干净修法；
7. 语言包依赖：本机（用户这台 Win11 中文环境）有 `zh-Hans-CN`，但**不保证**所有用户机器都有 —— 装不到就只能退回 `en-US`，对中文扫描件等于没做。

**建议**：**1.9.7 不做；下一版也不作为默认能力。** 如果将来真要做，形态应该是**独立的、默认关闭的可选组件**（用户显式开启 + 显式接受体积），并且必须**先解决 4 和 5**。

---

## 6. 顺带 7 类：一行判断

| 格式 | 结论 | 依据 / 成本 |
|---|---|---|
| `.eml` `.mht` | **建议进 1.9.7** | 纯文本 MIME 解析（头 + quoted-printable + base64 + multipart 边界），约 60–120 行；正文是 HTML 时复用现成 `StripHtml`。零依赖、零体积 |
| `.msg` | **等 CFB 落地后顺带做** | OLE2 复合文档里的 `__substg1.0_*` 流 + MAPI 属性拼装。**与 §4.6 的 CFB 读取器共用**，单独为它写一份 CFB 不值 |
| `.xps` | **下一版，低优先级** | OPC(zip) + 每页 `.fpage` 的 XAML，文本在 `<Glyphs Unicode="…">`，复用 `FromOpc`/`XmlText`，约 40–80 行。**但 `Glyphs` 的 `Indices` 是字形索引、`Unicode` 属性不保证存在 ⇒ 抽取是近似的，可能缺字** |
| `.chm` | **明确不做** | ITSF 容器 + **LZX 压缩**（`#STRINGS`/`#TOPICS`/`#URLSTR`），要实现 LZX 解码器（~500 行起）或引原生第三方 ⇒ 违反门二 |
| `.one` | **明确不做** | MS-ONE 自有节点化二进制 + 增量修订，复杂度接近重写一个格式库 |
| `.vsdx` | **建议进 1.9.7** | OPC(zip) + `visio/pages/page*.xml` 的 `<Text>` 节点，约 20–40 行，复用现成 OPC 通路。**性价比最高的一项** |
| `.wps` `.et` `.dps` | **跟随 Tier B，先只做识别** | 三者都是 **OLE2/CFB 容器**（文件头可读），主体与 MS-DOC/MS-XLS/MS-PPT 高度同构但**不完全相同 ⇒ 必须样本验证，标不确定**。建议 1.9.7 只把它们加进"已知但未支持"的原因码，抽取等 §4.6 的 CFB 落地后再以"同一解析器的额外扩展名"试点 |

---

## 7. 分档建议

### 进 1.9.7（低成本、零依赖、零体积、不动架构）

| 项 | 落点 | 成本 |
|---|---|---|
| `.vsdx` | `Supported` + `DefaultExtensionsCsv` + `FromOpc` 分支 | 20–40 行 |
| `.eml` / `.mht` | `Supported` + `DefaultExtensionsCsv` + `FromMime`（复用 `StripHtml`） | 60–120 行 |
| `.doc/.xls/.ppt/.wps/.et/.dps` **只加原因码** `legacy-office` | `TryExtract` 头部早退 + 原因码表 + 设置页文案 | ~10 行 |

> 第 3 项的收益很小但很实在：现在这 7 个扩展名落 `unsupported`，用户和我们都无法从失败统计里区分"我们不认识这个格式"和"我们知道但还没做"。改成 `legacy-office` 之后，设置页的失败归因才说得清 —— 这也符合 `TextExtractor.cs:26` 写的"**可解释**"那条硬约束。
> **注意**：加了 `legacy-office` 就**不要**同时把它们塞进 `Supported`（否则 `Supports()` 为真但 `TryExtract` 什么都不做，属于自欺）。二者择一，推荐走原因码。

### 排下一版（1.9.8 / 2.0）

| 顺序 | 项 | 前置 |
|---|---|---|
| 1 | CFB/OLE2 读取器 + `.doc`（MS-DOC piece table，UTF-16LE 分支） | 无。**这是 Tier B 的唯一可行路线** |
| 2 | `.xls`（MS-XLS BIFF8，`SST` 的 `CONTINUE` 跨记录切分是唯一硬骨头） | 1 |
| 3 | `.msg`（共用 CFB）、`.xps`（OPC + `Glyphs`，近似抽取） | 1 |
| 4 | `.ppt`（MS-PPT，三者里最简单） | 1 |
| 5 | `.wps`/`.et`/`.dps`（样本验证后作为同一解析器的额外扩展名） | 1–4 + 真实样本 |

**为什么"源被否掉"不等于"`.xls` 不值得自研" —— 这两件事必须分开看：**

1. 被否掉的是**引入 NPOI 这个依赖**，理由是**体积 + 原生 dll + EULA + 它拿不到 `.doc`**（§4.2–4.4），与"`.xls` 的文本能不能抽对"**无关**。
2. `.xls` 的**文本质量本身已被我实测证明可控**：用 NPOI 2.8.1 的 HSSF 写一个含中文的 `.xls` 再读回，得到
   `身份证号码|北京市朝阳区建国路88号|  ///  混合ABC文字123与标点，。；：|` ——
   **中文、全角标点、中英混排全部正确**（§4.5）。这说明 BIFF8 的 `SST` 里存的就是 UTF-16/压缩 Unicode 的**干净字符串**，不是"要靠猜"的编码泥潭。
3. 我们要自研的只是**读**（`BOUNDSHEET` → `SST` → `LABELSST`/`NUMBER`/`RK`），比写简单一个量级；而且它与现有口径完全一致 —— 现在 `.xlsx` 就是 `ZipArchive` + `XmlReader` 自己做的，那么 `.xls` 用 `FromLegacyOffice` 自己做，正如 `FromXlsx` 之于 `.xlsx`。
4. 所以路线是：**`.doc` 先做**，因为它是这条路上**最难、且中文存量最大**的一段（piece table + `fcCompressed` 分支 + fast-save 多 piece）；**把最难的一段打通，`.xls`/`.ppt` 是同一套 CFB 底座上的两条更短的记录解析**。反过来先做 `.xls` 会让人误以为"CFB 整条都很轻松"，到 `.doc` 才发现难点在后面。
   **"CFB 整条都危险"是误读** —— 危险的只有 `.doc` 的 piece table 与 fast-save；`CFB` 容器本身（MS-CFB）是稳定、公开、有完整规范的。

### 明确不做（并写明理由）

| 项 | 理由 |
|---|---|
| **NPOI** | ① 编译器裁决：2.8.1/2.7.4/2.6.2/2.5.6 **均无 HWPF/HSLF**，只能给 `.xls`；② 为 `.xls` 付 **+23.69 MiB**，其中 `libSkiaSharp.dll` 一个原生库 11.09 MiB，违反 `TextExtractor.cs:16-20` 的"纯托管、无原生依赖"；③ OSMF EULA 要求年收入 ≥ US$10k 的用户按月付费且构建期强制 `AcceptNPOIOSMFLicense`；④ `NPOI.HWPF` 独立包只有 2.3.0、许可证不可核、依赖 2013 年的 SharpZipLib |
| **Apache POI .NET** | **不存在**。POI 是 Java 项目，从无 .NET 官方移植。此候选不必再评估 |
| **Windows IFilter** | 违反门一（`TextExtractor.cs:16-18` 明写依赖"装没装"）+ 违反"永不抛"（第三方 COM 在后台线程，崩即整进程崩） |
| **扫描 PDF OCR** | §5.7 七条，核心是 `MaxFileBytes=2 MiB` 结构性挡住 + 中文 OCR 逐字插空格与 `all_ngrams(2,3)` 冲突 |
| **PDFium** | 若做 OCR，`Windows.Data.Pdf` 已在 25 MiB 门槛内免费；PDFium 是**额外** +7.70 MiB（实测 `pdfium.dll` 8,073,216 B），零收益 |
| **MuPDF** | AGPL-3.0。按现状（`LICENSE` = GPLv2-only，且 GPLv2-only 与 AltSnap 的 GPLv3 已不兼容）⇒ **不兼容**；按 `README` 声称（GPLv3）⇒ 技术可组合但**整包要改成 AGPL**。两种假设下都不选（§5.6）。且 `MuPDFCore` 目前只有 prerelease |
| `.chm` / `.one` | 见 §6 |

### 必须先澄清（阻塞项）

**许可证矛盾在三处**：① `LICENSE` = **GPL v2 正文且未声明 "or later"**；② `README.md:1303` / `README.en.md:740` = 声称 **GPL-3.0**（理由"上游是 GPL-3.0"**与 `upstream/LICENSE` 不符**，上游两份都是 v2）；③ `THIRD-PARTY-NOTICES.md:39-49` = **已知该矛盾**并要求二选一（整体改 GPLv3 文本 / 取 GPLv3→GPLv2 兼容许可或移除 AltSnap 部分）。

**这是法律取舍，不是工程取舍：团队不自行决定，已上报用户。** 它影响：① MuPDF/AGPL 类依赖能不能谈；② NPOI 的 OSMF EULA 在 GPL 语境下如何表述；③ 以后任何第三方依赖的可用性 —— **在落定之前，新依赖一律先按最严格的 GPLv2-only 假设审**。

---

## 8. 证据附录（每个数字的来源）

### 8.1 发布体积实测（本机 `dotnet 10.0.402`，`net10.0-windows`，`RuntimeIdentifier=win-x64`，`SelfContained=false`，`PublishSingleFile=true`，`IncludeNativeLibrariesForSelfExtract=true`，`PublishTrimmed=false`）

| 工程 | 命令 | 单文件 exe 字节 |
|---|---|---|
| 基线（`UseWPF=true`，空 `Main`） | `dotnet publish -c Release -o out` | 169,121 |
| `PackageReference NPOI 2.8.1` | 同上 | 25,014,003 |
| `PackageReference NPOI 2.7.4` | 同上 | 18,038,269 |
| `TargetFramework=net10.0-windows10.0.22000.0`（零 WinRT 代码） | 同上 | 26,421,196 |

NPOI 2.8.1 非单文件发布明细（`-p:PublishSingleFile=false`，`>30 KB` 才列）：
```
84033536 libSkiaSharp.pdb
11628896 libSkiaSharp.dll          ← 原生
 4924576 BouncyCastle.Cryptography.dll
 2227712 NPOI.OpenXmlFormats.dll
 2091520 NPOI.Core.dll
 1602560 MathNet.Numerics.dll
 1553920 NPOI.OOXML.dll
  258048 ICSharpCode.SharpZipLib.dll
  192512 ZString.dll
  123392 Enums.NET.dll
  108032 NPOI.OpenXml4Net.dll
   65968 Microsoft.IO.RecyclableMemoryStream.dll
   36864 ExtendedNumerics.BigDecimal.dll
```
（`libSkiaSharp.pdb` 不进单文件；25,014,003 ≈ 169,121 + 上表 dll 之和 + 原生库，可自行复核。）

NPOI 2.7.4 非单文件发布明细（`>80 KB`）：
```
7072536 BouncyCastle.Cryptography.dll
2192896 NPOI.OpenXmlFormats.dll
1999360 NPOI.Core.dll
1806848 SixLabors.ImageSharp.dll      ← 纯托管（2.1.10，Apache-2.0）
1602560 MathNet.Numerics.dll
1241600 NPOI.OOXML.dll
1135616 SixLabors.Fonts.dll
 258048 ICSharpCode.SharpZipLib.dll
 192512 ZString.dll
 123392 Enums.NET.dll
 102400 NPOI.OpenXml4Net.dll
```

### 8.2 NPOI 元数据

- `npoi.2.8.1.nupkg` = 17,258,106 B；`lib/net10.0/` 四个 dll：`NPOI.Core.dll` 2,091,520 / `NPOI.OOXML.dll` 1,553,920 / `NPOI.OpenXml4Net.dll` 108,032 / `NPOI.OpenXmlFormats.dll` 2,227,712（合计 5,981,184）。
- nuspec：`<license type="file">OSMFEULA.txt</license>`；`copyright` Nissl LLC；`repository` `github.com/nissl-lab/npoi` @ `ab1aa0f7`。
- 依赖（net10.0 组）：`BouncyCastle.Cryptography 2.6.2`、`Enums.NET 5.0.0`、`ExtendedNumerics.BigDecimal`、`MathNet.Numerics.Signed 5.0.0`、`Microsoft.IO.RecyclableMemoryStream 3.0.1`、`SharpZipLib 1.4.2`、**`SkiaSharp 3.119.4`**、**`SkiaSharp.NativeAssets.Linux.NoDependencies 3.119.4`**、`System.Security.Cryptography.Xml 10.0.10`、`ZString 2.6.0`。
- 依赖随版本漂移（图像栈三代）：`2.5.6` = `System.Drawing.Common` → `2.6.2`/`2.7.4` = `SixLabors.ImageSharp 2.1.10` + `SixLabors.Fonts 1.0.1` → `2.8.1` = `SkiaSharp 3.119.4`。
- 构建期门槛（实测警告，`NPOI.targets(8,5)`）：`NPOI: You must accept the OSMF EULA license to use NPOI. Add <AcceptNPOIOSMFLicense>true</AcceptNPOIOSMFLicense> to your project file.`
- `NPOI.HWPF` 独立包：NuGet 上**仅 2.3.0**；`licenseUrl` = `http://npoi.codeplex.com/license`（站点已下线）；依赖 `NPOI 2.3.0` + `SharpZipLib 0.86.0`。

### 8.3 NPOI 类型存在性（编译器裁决）

四个版本各建一个工程，`Program.cs` 只引用 `NPOI.HWPF.HWPFDocument`、`NPOI.HSLF.UserModel.HSLFSlideShow`、`NPOI.XSLF.UserModel.XSLFWorkbook`、`NPOI.POIFS.FileSystem.POIFSFileSystem`、`NPOI.HWPF.Extractor.WordExtractor`、`NPOI.HSLF.Extractor.PowerPointExtractor`。`2.8.1`/`2.7.4`/`2.6.2`/`2.5.6` **全部**产出同样的 3 类 CS0234（`HWPF`/`HSLF`/`XSLF` 各 2 处 = 10 条错误），**只有 `NPOI.POIFS` 编过**。

字节流旁证（`lib/net10.0/*.dll`，UTF-8 元数据检索）：`HWPF`/`HSLF` 在四个 dll 里命中数**全为 0**；`HSSF` 在 `NPOI.Core.dll` 94 处、`NPOI.OOXML.dll` 8 处；`XWPF` 在 `NPOI.OOXML.dll` 57 处；`POIFS` 在 `NPOI.Core.dll` 46 处。

### 8.4 NPOI 中文质量实测（HSSF 往返）

用 NPOI 2.8.1 写含中文的 `.xls` 再读回，输出（`Console.OutputEncoding = UTF8`）：
```
[write] bytes=4096
[read] 身份证号码|北京市朝阳区建国路88号|  ///  混合ABC文字123与标点，。；：|  ///
```
⇒ 中文、全角标点、中英混排全部正确。

### 8.5 PdfPig 无渲染能力

- `UglyToad.PdfPig.dll`（0.1.16，`lib/net9.0`）字节流检索：`SkiaSharp`=0、`ImageSharp`=0、`System.Drawing`=0、`PdfiumViewer`=0、`Windows.Data`=0。
- `UglyToad.PdfPig.xml` 中 `Render*` 的命中全部是 `Graphics.BaseStreamProcessor<T>.RenderGlyph` / `RenderXObjectImage` / `RenderInlineImage`（文档注释 "Render glyph implement." —— 是**由调用方实现的内部回调**），以及 `RenderingMode` / `RenderingIntent` 枚举。**无 `ToImage` / `ToBitmap` / `GetBitmap` / `RenderPage`。**
- `lib/net9.0/` 全部 dll 合计 **5,721,600 B**（`UglyToad.PdfPig.dll` 4,251,648 为主），全部纯托管。

### 8.6 PDFium / MuPDF

- `bblanchon.pdfium.win32 161.0.8206`：nupkg 11,619,887 B；`runtimes/win-x64/native/pdfium.dll` = **8,073,216 B**（win-x86 7,446,528；win-arm64 7,262,720）。
- `MuPDFCore`：NuGet 最新为 **prerelease `2.0.2-a3`**，nupkg 仅 121,287 B（原生库拆到独立包，本次未解析 —— 许可证已成否决理由，体积不影响结论）。

### 8.7 WinRT 可用性与 OCR 实测

- `net10.0-windows`（TPV 7.0）下引用 `Windows.Storage.*` ⇒ `error CS0103: 当前上下文中不存在名称"Windows"`；
- `net10.0-windows10.0.22000.0` 下同一代码 ⇒ `已成功生成，0 个警告`；
- 该 TFM 下 `Windows.Media.Ocr.OcrEngine`、`Windows.Data.Pdf.PdfDocument`、`Windows.Data.Pdf.PdfPageRenderOptions` 均编译通过；
- 运行时 `OcrEngine.AvailableRecognizerLanguages` = `en-US`、**`zh-Hans-CN`**；
- A4@200dpi（1654×2338）中文页 OCR：**258 / 267 / 316 ms**（3 次），40 行；
- 单页 A4 PDF：`LoadFromFileAsync` **33 ms**；`RenderToStreamAsync`（1654×2339）**227 / 117 / 118 ms**，输出 679,471 B；
- OCR 输出质量原样：`本 地 搜 索 的 全 文 能 力 评 估 报 告 第 一 章 旧 版 二 进 制 Offi ce 文 档 的 抽 取 代 价` / `身 份 证 号 码 … 测 试 中 文 讠`。

### 8.8 仓库内代码依据

| 结论 | 依据 |
|---|---|
| 抽取器是格式覆盖的唯一真源 | `TextExtractor.cs:46-63`（`Supported`）、`:79-83`（`DefaultExtensionsCsv`）、`:97` 起 switch |
| 三道硬约束 | `TextExtractor.cs:22-27`（永不抛 / 有限 / 可解释） |
| IFilter 已被否决 | `TextExtractor.cs:16-18` |
| PdfPig 选型理由 | `TextExtractor.cs:20`、`InputPlus.csproj` 的 `PdfPig 0.1.16` 注释 |
| `Clean` 不去 CJK 间空格 | `TextExtractor.cs:632-654`（只折叠**连续**空白） |
| 正文分词器为 2–3 gram | `src/ipidx/src/lib.rs:2050-2058`（`all_ngrams(2,3)`）；路径类 `all_ngrams(1,2)` 在 `:429-435` |
| `too-large` 在抽取之前 | `ContentIndex.cs:969` |
| 抽取线程 Lowest | `ContentIndex.cs:598-604`（`IncrementalLoop`）、`:739-747`（`BuildWorker`） |
| `MaxFileBytes = 2 MiB` / `MaxPdfPages = 50` | `AppSettings.cs:1617` / `:1620`；UI clamp 见 `QbarSettingsView.xaml.cs:2259-2260` |
| `MaxChars = 64_000` / `MaxReadBytes = 8 MB` | `TextExtractor.cs` 头部常量 |
| 项目刻意不用 WinRT | `InputPlus.csproj:5-13`（含 12.7 MiB vs 37.7 MiB 实测记录） |
| 仓库无 OCR | `grep -rn "OCR\|Ocr"` 零命中；`project.assets.json` 中 `Microsoft.Windows.SDK.NET.Ref` 0 次 |
| 许可证三处矛盾 | `LICENSE` = GPL v2 正文（未声明 "or later"）；`README.md:1303` / `README.en.md:740` = GPL-3.0；`upstream/LICENSE` 与 `upstream/license` = **均为 GPL v2 正文**（`Version 2, June 1991`）；`THIRD-PARTY-NOTICES.md:39-49` 已记录并要求二选一 |

### 8.9 本文没能做到的（诚实标注）

1. **没有真实 `.doc` / `.xls` / `.ppt` 样本**：本机 `Documents`/`Desktop`/`Downloads`/`Program Files` 下 `find` 未找到任何 `.doc/.xls/.ppt`。所以 §4.6 的"抽取质量"是**基于格式规范的结构性判断 + 行数估算**，不是实测。落地前需要的样本已列成可勾选清单：**§4.8（可直接转发给用户）**，共 5 个必需 + 2 个建议。
2. **`.wps` / `.et` / `.dps` 的内部结构未验证**：只能确认"属 OLE2/CFB 容器"这一层，与 MS-DOC/MS-XLS/MS-PPT 的差异必须样本核实。**本文标为不确定**，样本见 §4.8 第 ⑦ 项。
3. **MuPDF 原生体积未实测**（`MuPDFCore` 把原生库拆包，且许可证已否决）。
4. **OCR 单页耗时用矢量文字页测的渲染**，真实扫描件（整页一张图）渲染会更便宜；375 ms 是偏保守值。
5. **NPOI 2.7.4 的 `BouncyCastle` 为何比 2.8.1 大 2.1 MB** 未深究（不影响结论）。

### 8.10 许可证三处矛盾的原始证据

```
$ head -6 upstream/LICENSE
                    GNU GENERAL PUBLIC LICENSE
                       Version 2, June 1991
$ head -6 upstream/license
                    GNU GENERAL PUBLIC LICENSE
                       Version 2, June 1991
```

`THIRD-PARTY-NOTICES.md:39-49`（`## 许可兼容性说明`）：

```
39: ## 许可兼容性说明
41: AltSnap 与 AltDrag 均为 **GPLv3（或更新）**。Input Plus 仓库根目录的 `LICENSE` 是 **GPLv2**
42: 文本（未声明 "or later"）。GPLv2-only 与 GPLv3 代码组合发布，按 FSF 的解释需要 GPLv3 授权；
43: 二者并不等价。本条留给仓库所有者确认：
45: 1. 若 Input Plus 整体按 GPLv3（或更高）发布 —— 只需把 `LICENSE` 更新为 GPLv3 文本并保留本文件；
46: 2. 若 Input Plus 必须维持 GPLv2-only —— 则需要从权利人处取得 GPLv3 → GPLv2 的兼容许可，
47:    或移除 HoldDrag 模块中来自 AltSnap 的部分。
49: 在本文件所声明的移植代码上，AltSnap/AltDrag 的原始版权与 GPLv3 条款继续适用。
```

`README.md:1303-1304`：

```
上游 Capslock+ 采用 GPL-3.0，本项目作为其衍生作品同样遵循 **GPL-3.0**，
详见 [LICENSE](LICENSE)。上游源码保留在 `upstream/` 目录以便对照。
```

`README.en.md:740`：

```
Upstream CapsLock+ is GPL-3.0; this derivative is **GPL-3.0** as well. See [LICENSE](LICENSE).
```

⇒ `README` 两处与 `upstream/` 两处**直接冲突**；`LICENSE` 本体与 `THIRD-PARTY-NOTICES` 一致（v2），但 `THIRD-PARTY-NOTICES` 又指出 HoldDrag 内含 GPLv3 代码。**三方六份文件，三个说法。**
