# 构建与运行（Windows 10 1809+ / Windows 11 x64 / .NET 10）

构建需要 **.NET 10 SDK** 和 **Rust 1.91+**（文件索引内核是 Rust cdylib）；
**运行只需要 .NET 10 桌面运行时** —— 单文件发布里已经包含我们自己的原生库。

## 1. 先编原生索引内核（ipidx.dll）

```powershell
# 推荐：带路径重映射的包装脚本（产物：src\ipidx\target\release\ipidx.dll）
python tools\build_ipidx.py
# 等价于在 src\ipidx 下用 CARGO_ENCODED_RUSTFLAGS=--remap-path-prefix=<仓库根>=. 调 cargo build --release
```

> 必须重映射路径：`third_party\tantivy` 在 `src\ipidx` 包目录外，rustc 会把它的
> 绝对源路径写进 panic location；不重映射时单文件发行物会带出本机源码根目录，
> 命中 `tools/check_symbols.py` 的隐私规则（`D:\Local AI` / `C:\Users\<用户>`）。
> 直接 `cargo build --release` 编出来的 dll 只适合本地调试，不要用于发布。

- 依赖：vendored **tantivy 0.27.0**（`src/ipidx/Cargo.toml` 的 `tantivy = { path = "../../third_party/tantivy", default-features = false, features = ["mmap","lz4-compression","zstd-compression"] }`，
  连同 `serde` / `serde_json` 等传递依赖共 135 个 crates；`src/ipidx/Cargo.lock` 已锁定，离线即可构建）；
  `third_party\tantivy` 为保留 MIT 许可原文的本地源码树（`licenses/tantivy-MIT.txt`、`tools/license.sha256` 已登记，`THIRD-PARTY-NOTICES.md` 已署名）；
- 自测：`cargo test --offline --manifest-path src/ipidx/Cargo.toml`（2026-12-18 实测夹具集成测试 28 passed / 0 failed；
  覆盖中文子串 / 拼音 / ext / size / date / path / 取反 / 目录 vs 文件 / 正则 / glob / 排序 / 删除 / 统计）；
- `ipidx.dll` 由主工程 csproj 以 `Content` 拷进输出目录与发布目录，
  单文件发布时靠 `IncludeNativeLibrariesForSelfExtract` 一起打包、运行时解压加载；
- **Release 构建缺这个 dll 会直接失败**（`EnsureIpIdxNative` 目标），
  Debug 只警告 —— 少一个 dll 的包"能启动、搜索永远没结果"，那种错必须在构建期拦住。

## 2. 再编主程序

```powershell
# 还原 & 构建
dotnet build src\InputPlus\InputPlus.csproj

# 单文件发布（框架依赖；运行前需装 .NET 10 桌面运行时）
dotnet publish src\InputPlus\InputPlus.csproj -c Release -f net10.0-windows -r win-x64 --self-contained false -p:PublishSingleFile=true -o dist

# 需要更小（放弃内置自检与离屏渲染，再省约 0.5 MB）
dotnet publish src\InputPlus\InputPlus.csproj -c Release -f net10.0-windows -r win-x64 --self-contained false -p:PublishSingleFile=true -p:IncludeDiagnostics=false -o dist-lean
```

### 发布形态只有一个

v1.5.8.2 起支持 **Windows 10 1809+（build 17763）与 Windows 11，x64**（TFM `net10.0-windows` / `win-x64`）。
目标框架**故意不带平台版本**：带 `10.0.xxxxx` 会让 SDK 引用 25.7 MB 的 WinRT 托管投影
（`Microsoft.Windows.SDK.NET.dll`），而本程序一个 WinRT 类型都没用。实测单文件 12.7 MiB vs 37.7 MiB
（**这是一组 A/B 对比实验，说明"省掉了什么"，不是"现在多大"**；绝对值随功能增长，
当前体积见下面「发布形态只有一个」那节）。
代价是失去编译期的系统版本约束，最低版本改在 `App.EnsureSupportedOs()`（运行期检查）里。
Win7/Win10 与 x86 的形态已经删除：Rust 侧（`ipidx` / `iphook`）要求 1.91+ 工具链，
两条线共用一份源码的代价已经大过收益。

```powershell
# 出产物 + 哈希清单 + 发布说明 + manifest（产物在 dist\<版本>\）
powershell -ExecutionPolicy Bypass -File tools\release.ps1

# 不重新构建，只按目录里已有的 exe 重算哈希与清单（上传前复核）
powershell -ExecutionPolicy Bypass -File tools\release.ps1 -SkipBuild
```

产物：

```
dist\<版本>\
  InputPlus.exe       Windows 10 1809+ / Windows 11（x64，框架依赖）
  SHA256SUMS.txt      每行「哈希  文件名」，certutil / 7-Zip 都能校验
  manifest.json       版本 / 大小 / 哈希（CI 与上传脚本用）
  release-notes.md    从 CHANGELOG.md 抽出的本版说明（Release 正文）
```
```

> 版本号只认 `src\InputPlus\InputPlus.csproj` 里的 `<Version>`；
> 文件名、页脚版本、更新检查全都跟它走，所以**发版第一步是改 csproj**。
> 标签和 csproj 版本不一致时，CI 会直接失败（避免用错版本号覆盖已发布资产）。

### 部署到本机（替换正在运行的那个 exe）

`D:\software\myself\InputPlus.exe` 是日常在跑的便携版。**它一开着就删不掉、覆盖不了**
（`Copy-Item` 报「正由另一进程使用」；提权进程连 `Stop-Process` 都是「拒绝访问」）。
这里绕过去的办法是**先改名再拷** —— NTFS 允许重命名正在运行的镜像：

```powershell
$dst = "D:\software\myself\InputPlus.exe"
$bak = "D:\software\myself\InputPlus.exe.bak-$(Get-Date -f yyyyMMdd-HHmmss)-<旧版本号>"
Rename-Item $dst (Split-Path $bak -Leaf)     # 运行中的进程继续从改名后的镜像跑
Copy-Item "dist\<版本>\InputPlus.exe" $dst   # 新文件落到原路径
```

进程**不会**自己换成新版：托盘退出再启动，才是新的。别用 `taskkill` 硬杀 ——
钩子宿主留下的话，下次启动会出现两个钩子互相抢键。

### 持续集成

`.github/workflows/build.yml`：每次推 main / 开 PR 跑两件事 ——
两个 TFM 各构建一遍（必过），再用发布产物跑 `--selftest`（提醒性，
CI 机器没有真实桌面，个别用例会因环境限制跳过）。

`.github/workflows/release.yml`：推 `v*` 标签或手动 Run workflow 时，
用同一份 `tools/release.ps1` 出齐四个形态并创建 / 更新 GitHub Release，
附带 `SHA256SUMS.txt` 与 `manifest.json`。

> **发布资产的正本是 CI 的产物**（2026-12-08 踩过）。
> 推 tag 之后 CI 会重新构建、并用同名文件**覆盖**该 Release 的资产；
> 本地 `tools/publish-release.py` 先传上去的那个 exe 会被替换掉。
> 两次构建出来的是同一个提交、同一个脚本，功能一致，但**字节不同**
> （构建环境/时间戳），所以"本机部署的哈希 == Release 资产哈希"只在
> **CI 跑完之后**才成立。
>
> 正确顺序：改 csproj → `tools/release.ps1` 出包并本地自检 →
> `git push` 含 tag → **等 release 工作流跑完** → 下载 Release 里的
> `InputPlus.exe` 与 `SHA256SUMS.txt` → 核对 → 用这个文件部署到本机。
> `publish-release.py` 只在 CI 不可用时手动补传，别和 tag 推送抢跑。

> **只有一个 exe**。曾经拆成"启动器 + 主程序"两个文件来解决
> "没装 .NET 点了没反应"，但那让用户不知道该双击哪个；
> 也试过把运行时整个打进去，体积从 5 MB 涨到 75 MB。
> 现在是一个**框架依赖的单文件**（**Wave L 实测 6,490,127 B ≈ 6.2 MiB**，Release、`-p:IncludeDiagnostics=false`；
> 1.7.128 时代为 19,653,671 B ≈ 18.7 MiB，仅作历史对照）：体积和"只有一个 exe"都保住了，
> 代价是机器上要先装 .NET 10 桌面运行时（README 顶部有下载地址）。
> 这里曾写「约 3.8 MB」，那个数早已过期（`tools\release.ps1` 的产物随 Qbar / 原生索引内核等先后长进来）。
> **报体积前先实测，不要引用本文的数字** —— 数字会漂，命令不会。

## 自检

程序内置 10000+ 项自检，覆盖按键模型、表达式求值、Qbar 检索与标签、
设置读写、旧版 ini 迁移、窗口与进程、输入注入、键盘钩子、组合键状态机、
加密与备份、横条与连续调节。

> 2026-12-17 实测基线（Debug 构建、隔离 `INPUTPLUS_DATA` 临时目录）：
> `--selftest` 退出码 0，`==== 通过 10669 项，失败 0 项，按设计跳过 1 项 ====`（2026-12-17 Wave L-10 后实测 10669（较 Wave L-9 基线 10658 多 11：新增 `TestW10StaleInstanceGuard` 回归断言 12 条，1 条为前台焦点相关环境依赖差异 ±2））；
> `dotnet build src\InputPlus\InputPlus.csproj -c Debug -v:minimal` 0 警告 0 错误。

```powershell
dist\<版本>\InputPlus.exe --selftest
```

> `dist\` 根目录那份 `dist\InputPlus.exe` 是 **1.7.96** 的早期遗留（2026-12-03 22:46，
> 19,411,493 B），别拿它当当前产物 —— 照它跑自检，测到的是旧版代码。

退出码 0 表示全部通过。自检日志写在数据目录（默认在 exe 同级的
`InputPlus Data`，不可写时回落 `%LocalAppData%\InputPlus`），
可用环境变量 `INPUTPLUS_DATA` 覆盖（便于测试与截图，互不干扰）。

### 部署到本机（发版前必做）

**不要**用 `Stop-Process -Force` 直接覆盖 exe（早期的安装脚本（从未入库）就是这么干的）：
强杀会掐断 400ms 防抖保存和自检 `finally` 的写回窗口，2026-11-17 连续丢配置
就是这条链路，复盘见 `docs\DATA-LOSS-POSTMORTEM-2026-11-17.md`。

**仓库里唯一的部署脚本是 `tools\install-to-myself.ps1`。** 本文以前写的
`dist\check-data-loss.ps1` 与 `dist\deploy.ps1` **从来没有进过仓库**
（`git log -- "dist/*.ps1"` 为空；`dist/` 在 `.gitignore` 里，那两个是当年在本机磁盘上
手写的，现在已经不在了）—— 照那两个名字做的人只会撞上"文件不存在"。

```powershell
# 1) 先确认没有实例在跑（含 --hookhost）：脚本会等它退出，等不到就报错
tasklist | findstr /I inputplus

# 2) 部署：等进程退出 → 备份旧 exe → 覆盖 → 启动新的
powershell -ExecutionPolicy Bypass -File tools\install-to-myself.ps1 -SourceExe "dist\<版本>\InputPlus.exe"
```

> **托盘程序收不到"关窗即退出"**：`taskkill /PID <pid>`（不带 `/F`，等于发 WM_CLOSE）
> 只会把它收进托盘、进程照旧占着 exe，`install-to-myself.ps1` 的 60 秒等待会一直等不到
> （2026-12-12 实测）。所以部署前从托盘正常退出；**不要**用 `Stop-Process -Force`
> （理由见上一条 postmortem）。
>
> 省略 `-SourceExe` 时，脚本按 `src\InputPlus\InputPlus.csproj` 的 `<Version>` 推
> `dist\<版本>\InputPlus.exe`，推断不出来或文件不存在就抛错 —— 它**不会**回落到
> `dist\InputPlus.exe`（1.7.96 的早期遗留）。脚本还会把"源版本 → 目标版本"并排打出来；
> 源版本更低（降级）时必须显式加 `-AllowDowngrade`。

> `--selftest` 现在自动使用 `%TEMP%\InputPlus-selftest-<pid>`，
> 备份目录也跟着数据目录走；即便如此，发版流程里也不要指到用户真实目录。
>
> **一份机器上同一时间只跑一份自检**（v1.7.126）：
> 「按住拖拽」那三段用真窗口 + `WindowFromPoint` 判断"抓点归谁"，
> 而靶窗的矩形是写死的 (200,200,400,300)。两份自检同时跑时，
> 两边的置顶靶窗叠在同一块屏幕上，会互相把对方判成"按下不接管"。
> v1.7.126 起这三段用跨进程命名互斥量排队（`ScreenGate`，最多等 3 分钟），
> 但**比它更早的版本没有这把锁**，同时跑必然互相污染 —— 复跑验证时一定串行。
>
> **跑之前先查实例**（v1.7.126）：互斥量只管"自己这一版"，而自检报告的结论要绑在源码指纹上。
> 起跑前先 `tasklist | findstr /I inputplus` 确认没有别的实例（**含 `--hookhost`**）——
> 托盘里挂着的 GUI 实例也会参与抢屏幕。
>
> **落盘即换指纹，换指纹即作废旧数据**（v1.7.126）：报告里的每一批数据都要写明它跑的是哪个
> `md5sum`。验证过程中任何人保存一次源码，之前那批数据就不再属于新代码 ——
> 判绿之前先在报告里对一遍"开工指纹 = 收工指纹"。注入实验请在 `git archive` 出来的
> **独立副本**里做，别动工作区；还原后用 `dotnet build -t:Rebuild`（`cp -p` 还原会带回旧
> mtime，MSBuild 增量编译会直接跳过、让你跑到旧产物上）。
> **但 `-t:Rebuild` 有 Clean 语义**（先删输出目录再重编），只许在跑道确认为空时用 ——
> 详见下面「起跑四件套」后面那条，v1.7.128 实测它删掉了别人正在跑的进程需要的 `TinyPinyin.dll`。
>
> **跑道一次只借给一个人**（v1.7.126）：机器上只有一块屏幕、一套抓点，所以"谁在跑"必须显式交接 ——
> 交棒时说清三样：**指纹 + 刚跑了什么 + 预计占用多久**；接棒的人看到 `tasklist` 里有任何
> `InputPlus` 进程就不许开跑；跑道没交出去之前不许离开。没有这条时，一次 40 秒的小改会连带
> 作废一整批 ×3。
>
> **"跑道空" = 没有自检实例，不是没有 `InputPlus.exe`**（v1.7.127）：用户自己那份 GUI 常驻在托盘，
> 而且是**提权**跑的 —— 普通权限的 shell 连 `Stop-Process` / `taskkill /F` 都是「拒绝访问」，
> `CloseMainWindow()` 也返回 false（托盘型窗口没有 `MainWindowHandle`）。所以守卫要按 PID
> 排除已知的用户实例，否则每段都要空等 240 秒。但它确实**占像素**：实测 `中键菜单：完整入口不崩`
> 的 `(4,4)` 从 `Desktop/Blank` 变成 `Other/Occupied`。压到 (200,150) 就是一次白白重跑 —— 能退就退。
>
> **验收线写"代码 +N"，不写绝对总数**（v1.7.127）：本机全量 8674，代码面是 8673（8669 + 4），
> 多出来那 1 条是环境数（外接屏这次能读到 DDC/CI，亮度通道那 1 条翻了分支、一换二）。
> 拿绝对总数当验收线，会在换机器 / 插拔显示器 / 换驱动时变成假红或假绿。比对方法：把两批日志的
> 断言名集合 `comm` 逐行比，"新增/消失"逐条列出来 —— 别只看末行的总数。
>
> **起跑四件套（v1.7.128）**：这四条里任何一条不满足，那次数据就不算。它们不是理论风险，
> 每一条都在 2026-12-10 那天制造过一份"看起来全绿"的假数据。
>
> 1. **`--selftest` 与 `--only=` 必须同时给。** 只给 `--only=TestHoldDrag` 会按普通启动走，
>    撞上托盘那份 GUI 的单实例锁 → **1.5 秒静默退出、`exit=0`、零日志**，你读到的还是上一个
>    目录的旧日志。识别信号：`用时` 只有 0–2 秒，或日志行数不是该子集应有的行数
>    （`--only=TestHoldDrag` 是 261 行、`--only=TestAuditFindings` 是 278 行）。
> 2. **必须拿真实退出码。** PowerShell 的 `& $exe` 对 WinExe **不等待**：实测 `elapsed_sec=0.01`、
>    `$LASTEXITCODE` 是**空的**、新实例还在跑。一律 `Start-Process -Wait -PassThru` 取 `ExitCode`，
>    或在 bash 里直接起（bash 会同步等）。
> 3. **核"这份日志是不是本次起的"。** 三条独立信号：日志目录名 = 本次的 PID、目录 `birth` 晚于
>    启动时刻、日志 `mtime` 落在运行区间内。**Git Bash 的 `$!` 是 MSYS PID，不是 Windows PID**
>    （实测 `$!`=1010、真实目录是 `36336`），**不许拿 `$!` 核目录**；用"起跑前/后目录差集"。
> 4. **跑之前先核产物哈希 = 本次构建的产物。** `-t:Rebuild` 失败时 `bin` 里留着上一次的 dll，
>    照跑就是"build 失败但跑出全绿"。
>
> **`-t:Rebuild` 带 Clean 语义，只许在跑道确认为空时用**（v1.7.128）：它先**删**输出目录再重编，
> 所以中间有一段"文件不存在"的窗口。实测 `TinyPinyin.dll` 被删后按**源文件时间戳**（2020-12-30）
> 拷回，那 19 秒里另一个正在跑的自检走到 `TestFavorites` 懒加载 → `FileNotFoundException`、
> `exit=1`、16 秒中止。**文件在 ≠ 不会 `FileNotFound`，取决于加载那一刻在不在。**
> 有实例在跑时只许增量 `dotnet build`（只拷改动文件，不会造成整段缺失）。
>
> **这类"绿得假"发生在别人的进程里**（v1.7.128）：上面第 2、3、4 条都只看自己的输出，
> 而 Clean 删文件伤的是**别人**的进程 —— 自己那份日志从头到尾没有任何异常，只是别人的崩了。
> 所以"起跑前 `tasklist`"只防一半，另一半必须是**发通告 + 对方真的等**；通告要发给**所有**
> 可能动这棵树的人，发一半等于没发。
>
> **pin 产物哈希只对"拷贝来的产物"成立**（v1.7.128）：Debug 产物把源码路径嵌进去了，同一份
> 源码在 `%TEMP%` 副本里 `-t:Rebuild` 出来是 `2848ec39`，工作区是 `2b76cd98`。所以注入实验的
> 前后一致性要用**源码 md5** 比，别拿重建出来的 dll 哈希判"用错了版本"。
>
> **子集绿 ≠ 全量绿，报数必须带范围前缀**（v1.7.128）：`[全量] N/M` 与
> `[子集 TestHoldDrag] 250/0` 分开写，**没走到 `TestFavorites` 的跑不许用"全量"这个词**。
> 活证据：`TestHoldDrag` 绿 100 遍也走不到 `SelfTest.Favorites.cs:43`，而 `TinyPinyin` 的
> 懒加载就在那儿 —— 那天 5 份子集全绿，全量一跑就崩在它上面。
>
> **发布形态（单文件）与 Debug 产物是两个口径**（v1.7.128）：单文件 exe 的依赖是启动时自解压到
> `%TEMP%\.net\...` 再加载，**不读 `bin\Debug`**，所以在发布目录里 `ls` 永远看不到
> `TinyPinyin.dll`（`PublishSingleFile=true` + `IncludeNativeLibrariesForSelfExtract=true`）。
> 好处是它免疫上面那个 Clean 窗口；代价是**它绿了不能证明 Debug 树**，反之亦然。报"全量通过"
> 必须写明是哪一形态哪一指纹。

## 发版（`tools\release.ps1`）

```powershell
Set-ExecutionPolicy -Scope Process Bypass
& '.\tools\release.ps1' -OutRoot 'D:\ipdist'
```

> **这条命令在本机会被安全删除钩子挡住，而且每次都会**（v1.7.127 记录）：脚本的
> `Clear-Intermediates` 会删 `src\InputPlus\obj`（612 个文件，超过钩子阈值 50），
> 钩子返回 `[safe-delete][SAFE_DELETE_BULK_CONFIRM_REQUIRED]` → `throw`。
> 绕法（与脚本自己做的事等价，**`-KeepStaging` 必不可少**，否则收尾那次 `Remove-Item $stage`
> 会再撞一次同样的钩子）：
>
> ```powershell
> dotnet publish src\InputPlus\InputPlus.csproj -c Release -f net10.0-windows -r win-x64 `
>   --self-contained false -o D:\ipdist\_staging-<版本>\win-x64 -v:minimal
> & '.\tools\release.ps1' -OutRoot 'D:\ipdist' -SkipBuild -KeepStaging
> ```
>
> publish 的参数必须**照抄脚本第 121-122 行**（`-c Release -f <Tfm> -r <Rid> --self-contained false`），
> 少一个就会得到不同产物。另外：BOM / 注释类改动之后源文件 mtime 可能早于产物，
> 增量编译会跳过 —— 验证一律 `-t:Rebuild`。

> **部署位优先选「与 Release 资产同一份」（v1.7.128）**：CI 产物和本机 publish 产物
> **不是同一个二进制**（实测 1.7.128：CI `19,650,190 B` / `1CD97819…`，本机
> `19,653,671 B` / `5430B8C1…`，差 3,481 B，属构建环境差异）。两份都验过时，
> 部署位取**身份与 Release 一致**的那份，而不是「先验过的那份」——
> 出问题时要能拿同一个二进制复现，而不是拿一份"名字对得上"的产物。
> 顺序固定：**先对 CI 资产跑一次全量 → 再备份 → 再覆盖 → 覆盖后核 sha256**。
> 只跑 `--selftest` 不算数，还要核 `FileVersion` 与"无 `InputPlus` 在跑"。

> **`tools/install-to-myself.ps1` 的最后一步是启动 GUI**（`:54 Start-Process`），
> 所以"部署完成"和"用户开始用"在它里面是同一个动作。脚本本体在 1.7.128 部署时**仍未被执行**
> —— 它的操作序列（等进程退出 → 备份 → 覆盖 → 核 `FileVersion`）是手工等价执行的，两次都成功
> （09:20 本机产物、10:00 CI 资产）。没执行的就是那行 `Start-Process`：用户那份 GUI 是提权的，
> 无人看管地起会弹 UAC。要把它塞进自动化，先决定"装完是否立刻起"。

## 界面截图 / 回归

离屏渲染所有页面与浮层，结果不受桌面遮挡、DPI 缩放和焦点动画影响，可复现：

```powershell
dist\InputPlus.exe --render docs\screenshots
```

## 性能基准

```powershell
tools\bench.ps1
```

## 命令行参数

| 参数 | 作用 |
| --- | --- |
| `--selftest` | 跑自检并退出 |
| `--render <目录>` | 离屏渲染全部界面 |
| `--page=<页面>` | 启动并直接打开某页（guide/keys/qbar/clipboard/macros/layers/backup/settings/test/help/about） |
| `--qbar [--text=关键词]` | 直接打开 Qbar |
| `--tray` | 只驻留托盘，不显示窗口 |
| `--noelevate` | 不请求管理员权限（调试用） |
| `--elevated` | 内部使用：标记已提权，避免反复弹 UAC |

## 目录结构

```
src/InputPlus/
├─ Core/                  与界面无关的核心逻辑（可无界面自检）
│  ├─ Input/              键盘钩子、Caps 组合键状态机、按键名映射、输入注入
│  ├─ Actions/            动作目录、动作上下文、剪贴板、窗口绑定
│  ├─ Windows/            窗口枚举 / 激活 / 贴边 / 置顶 / 透明度
│  ├─ Text/               选区读写、表达式求值
│  ├─ Qbar/               Qbar 检索、标签（Chip）
│  ├─ Icons/              图标缓存、极简 SVG 渲染器
│  ├─ Settings/           JSON 设置、旧版 ini 迁移、开机自启
│  ├─ Update/             检查 / 下载 / 替换更新
├─ UI/                    WPF 界面
│  ├─ Windows/            主窗口、Qbar、计算器、引导、Toast、更新提示
│  ├─ Views/              9 个页面
│  ├─ Theme/              主题、Win11 窗口外观
│  └─ AppHost.cs          装配中心：引擎 + 托盘 + 窗口
├─ Theme/                 浅色/深色调色板与控件模板
└─ SelfTest.cs            自检
```

新增一个可绑定动作只需在 `Core/Actions/ActionCatalog.cs` 里加一行，
界面（按键映射页、快捷键速查页）会自动出现该动作。
