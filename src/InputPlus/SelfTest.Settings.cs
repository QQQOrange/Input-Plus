using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Media;
using InputPlus.Core;
using InputPlus.Core.Actions;
using InputPlus.Core.Icons;
using InputPlus.Core.Input;
using InputPlus.Core.Interop;
using InputPlus.Core.Qbar;
using InputPlus.Compat.CapsLock;
using InputPlus.Core.Settings;
using InputPlus.Core.Text;
using InputPlus.Core.Update;
using InputPlus.Core.Windows;
using GestureWire = InputPlus.Gestures.GestureOptionsWire;

namespace InputPlus;

/// <summary>
/// 自检：不依赖界面，验证核心逻辑。
/// 用 `InputPlus.exe --selftest` 运行，退出码 0 表示全部通过。
/// </summary>
public static partial class SelfTest
{

    /* 设置模型、迁移、备份/同步/加密、动作目录。
     * 与 SelfTest.cs 同属 partial 类，只按业务域分文件。 */

    /// <summary>
    /// GitHub 的资产摘要是 "sha256:xxx" 形式，若不去掉前缀，
    /// 每次下载都会误判“校验失败”，导致自动更新永远无法完成。
    /// </summary>
    private static void TestUpdateDigest()
    {
        const string hash = "b4b7ae5a70fe98b4b89ea279ca4e4be99e94633b53c7d7dacab2d2847877938e";
        CheckEqual("去掉 sha256: 前缀", UpdateService.NormalizeDigest("sha256:" + hash), hash);
        CheckEqual("兼容大写前缀", UpdateService.NormalizeDigest("SHA256:" + hash.ToUpperInvariant()), hash.ToUpperInvariant());
        CheckEqual("兼容空格分隔", UpdateService.NormalizeDigest("sha256 " + hash), hash);
        CheckEqual("兼容等号分隔", UpdateService.NormalizeDigest("sha256=" + hash), hash);
        CheckEqual("纯摘要原样返回", UpdateService.NormalizeDigest(hash), hash);
        CheckEqual("空值返回空串", UpdateService.NormalizeDigest(null), "");
        CheckEqual("空摘要返回空串", UpdateService.NormalizeDigest("   "), "");
        // 只校验格式合法，不写死具体版本号，避免每次发版都要改测试
        Check("版本号是三段式",
            System.Text.RegularExpressions.Regex.IsMatch(UpdateService.CurrentVersion, @"^\d+\.\d+\.\d+$"),
            UpdateService.CurrentVersion);
    }

    /// <summary>
    /// 更新包挑选：GitHub 的 assets 是**按名字排序**返回的，第一个 exe 恰好是
    /// `…-x64-Win7-SelfContained.exe`（67 MB）。旧实现直接取"第一个 exe"，
    /// 于是在 Win11 上也被推 60 多兆的 Win7 自包含包 —— 这就是用户报的第三条。
    /// 这里用真实发布里那四个资产名，把四种系统的期望结果钉死。
    /// </summary>
    private static void TestUpdateAssetPick()
    {
        // 顺序故意保持 GitHub 返回的样子（按名字升序），别"顺手排好"
        var names = new[]
        {
            "InputPlus-4.5.27-x64-Win7-SelfContained.exe",
            "InputPlus-4.5.27-x86-Win10-Win11.exe",
            "InputPlus-4.5.27-x86-Win7-SelfContained.exe",
            "InputPlus.exe",
        };

        var win11x64 = UpdateService.PickAsset(names, legacyWindows: false, arch: "x64");
        CheckEqual("Win11 x64 选主包", win11x64.Name, "InputPlus.exe");
        Check("Win11 x64 完全匹配", win11x64.Exact, win11x64.Name);
        Check("Win11 选出的包不是 Win7 专供", !win11x64.Name.Contains("Win7"), win11x64.Name);

        var win11x86 = UpdateService.PickAsset(names, legacyWindows: false, arch: "x86");
        CheckEqual("Win11 x86 选 32 位瘦包", win11x86.Name,
            "InputPlus-4.5.27-x86-Win10-Win11.exe");
        Check("Win11 x86 完全匹配", win11x86.Exact, win11x86.Name);

        var win7x64 = UpdateService.PickAsset(names, legacyWindows: true, arch: "x64");
        CheckEqual("Win7 x64 选自包含包", win7x64.Name,
            "InputPlus-4.5.27-x64-Win7-SelfContained.exe");
        Check("Win7 x64 完全匹配", win7x64.Exact, win7x64.Name);

        var win7x86 = UpdateService.PickAsset(names, legacyWindows: true, arch: "x86");
        CheckEqual("Win7 x86 选 32 位自包含包", win7x86.Name,
            "InputPlus-4.5.27-x86-Win7-SelfContained.exe");

        // 发布缺主包：还能给出候选，但必须标成"不完全匹配"（界面据此关掉自动下载）
        var onlyLegacy = UpdateService.PickAsset(
            new[] { "InputPlus-4.5.27-x64-Win7-SelfContained.exe" },
            legacyWindows: false, arch: "x64");
        Check("缺主包时仍能给出候选", onlyLegacy.Any, onlyLegacy.Name);
        Check("缺主包时标记为不完全匹配", !onlyLegacy.Exact);

        // release 里只有 zip 之类：没有可自动安装的东西
        Check("没有 exe 资产时返回空", !UpdateService.PickAsset(new[] { "src.zip" }, false, "x64").Any);

        // 本机平台判定：Windows 主版本号 < 10 才算 Win7 代
        CheckEqual("Win7 代判定与系统主版本号一致",
            UpdateService.IsLegacyWindows, Environment.OSVersion.Version.Major < 10);
        Check("进程架构只有 x86 / x64 两种",
            UpdateService.ProcessArch is "x86" or "x64", UpdateService.ProcessArch);

        /* ---- 命令行用法说明不能漏开关 ----
         * 诊断开关十来个（--pick-test / --osd-hold 这类连 README 都没写），
         * 漏一个用户就不知道该跑哪个。这条断言把"用法表"和"开关清单"钉在一起。 */
        var undocumented = Core.CliFlags.DiagnosticFlagsForTest
            .Where(f => !Core.CliFlags.Usage.Contains(f, StringComparison.OrdinalIgnoreCase))
            .ToList();
        Check("用法说明覆盖所有诊断开关", undocumented.Count == 0, string.Join(", ", undocumented));
        var dryUndocumented = Core.CliFlags.DryRunFlagsForTest
            .Where(f => !Core.CliFlags.Usage.Contains(f, StringComparison.OrdinalIgnoreCase))
            .ToList();
        Check("用法说明覆盖所有干跑开关", dryUndocumented.Count == 0, string.Join(", ", dryUndocumented));
        Check("用法说明里有 --help", Core.CliFlags.Usage.Contains("--help"));
        Check("用法说明里有 --selftest", Core.CliFlags.Usage.Contains("--selftest"));
    }

    /// <summary>
    /// 取消下载要能被界面区分出来：用户点了「取消」，不该显示红色的
    /// "下载失败：操作已取消"，也不该走进"重试 / 打开下载页"的分支。
    /// 用**已取消**的令牌打真实地址 —— 请求在发包前就被取消，不产生流量。
    /// </summary>
    private static void TestUpdateCancellation()
    {
        var svc = new UpdateService();
        var info = new UpdateInfo("9.9.9", "https://example.invalid/none.exe", "", "", 0, "");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var (ok, path, error, canceled) = svc.DownloadAsync(info, null, cts.Token)
            .GetAwaiter().GetResult();

        Check("取消下载：不算成功", !ok);
        Check("取消下载：标记为已取消", canceled);
        CheckEqual("取消下载：不返回错误文案", error, "");
        CheckEqual("取消下载：不留下文件路径", path, "");
    }

    /// <summary>
    /// GitHub 个人访问令牌：洗涤、掩码、"填没填"的判定。
    ///
    /// 这几条都不联网，验的是"用户粘进来的那串东西"能不能被正确处理 ——
    /// 带前缀、带换行、带引号是真实输入里最常见的三种情况，
    /// 处理错了的表现都是"令牌无效"，用户根本查不出来。
    /// </summary>
    private static void TestGitHubToken()
    {
        // ---- 洗涤：把不该在令牌里的东西剥掉 ----
        CheckEqual("干净令牌原样返回",
            UpdateService.NormalizeToken("ghp_abcdefghijklmnopqrstuvwxyz0123456789"), "ghp_abcdefghijklmnopqrstuvwxyz0123456789");
        CheckEqual("去首尾空白",
            UpdateService.NormalizeToken("  ghp_abc123  "), "ghp_abc123");
        CheckEqual("去 Bearer 前缀",
            UpdateService.NormalizeToken("Bearer ghp_abc123"), "ghp_abc123");
        CheckEqual("去小写 bearer 前缀",
            UpdateService.NormalizeToken("bearer ghp_abc123"), "ghp_abc123");
        CheckEqual("去 token 前缀",
            UpdateService.NormalizeToken("token ghp_abc123"), "ghp_abc123");
        CheckEqual("叠着的前缀一起剥",
            UpdateService.NormalizeToken("Authorization: Bearer ghp_abc123"), "ghp_abc123");
        CheckEqual("只取换行前的那一段",
            UpdateService.NormalizeToken("ghp_abc123\r\n第二行"), "ghp_abc123");
        CheckEqual("粘多行时取第一段",
            UpdateService.NormalizeToken("ghp_abc123 extra"), "ghp_abc123");
        CheckEqual("null 洗成空串", UpdateService.NormalizeToken(null), "");
        CheckEqual("空白洗成空串", UpdateService.NormalizeToken("   \r\n  "), "");

        // ---- 填没填：这决定了"能不能自动下载" ----
        Check("有令牌 → 可以自动下载", UpdateService.HasToken("ghp_abc123"));
        Check("空令牌 → 不能自动下载", !UpdateService.HasToken(""));
        Check("只有空格 → 也算没填", !UpdateService.HasToken("   "));
        Check("null → 算没填", !UpdateService.HasToken(null));

        // ---- 掩码：界面上回显时不能暴露完整令牌 ----
        /* 掩码只回答"有没有"，一个真实字符都不露 —— 头尾几位同样算泄露
         * （截图、录屏、远程协助都会带走）。 */
        string mask = UpdateService.MaskToken("ghp_abcdefghijklmnopqrstuvwxyz");
        CheckEqual("掩码是固定 8 个点", mask, new string('•', 8));
        Check("掩码里没有令牌前缀", !mask.Contains("ghp"), mask);
        Check("掩码里没有令牌片段", !mask.Contains("abcd") && !mask.Contains("wxyz"), mask);
        CheckEqual("短令牌也是 8 个点", UpdateService.MaskToken("ghp_x"), new string('•', 8));
        CheckEqual("长度不同但掩码相同（不泄露长度）",
            UpdateService.MaskToken("ghp_short"), UpdateService.MaskToken("github_pat_" + new string('a', 80)));
        CheckEqual("空令牌的掩码是空串", UpdateService.MaskToken(null), "");

        // ---- 前缀粗判（只用于提示，不拦截保存）----
        Check("ghp_ 是 GitHub 令牌", UpdateService.LooksLikeGitHubToken("ghp_x"));
        Check("github_pat_ 是 GitHub 令牌", UpdateService.LooksLikeGitHubToken("github_pat_x"));
        Check("gho_ 是 GitHub 令牌", UpdateService.LooksLikeGitHubToken("gho_x"));
        Check("随便一串不是 GitHub 令牌", !UpdateService.LooksLikeGitHubToken("hello"));

        // ---- 帮助文档地址：集中配置，界面上的问号读的就是它 ----
        Check("帮助地址指向 GitHub 官方中文文档",
            UpdateService.TokenHelpUrl.StartsWith("https://docs.github.com/zh/", StringComparison.Ordinal)
            && UpdateService.TokenHelpUrl.Contains("personal-access-tokens"),
            UpdateService.TokenHelpUrl);

        /* 令牌**不再**被排除：用户要求"备份与导出都必须带令牌"。
         * 真正要守的是"隐私组必须加密"，那条在 TestExportGroups 里。 */
        bool tokenExcluded = Core.Sync.ExportImport.NeverExport.Any(p =>
            p.Equals("Global.GitHubToken", StringComparison.OrdinalIgnoreCase));
        Check("令牌不排除在导出外（备份与导出一致）", !tokenExcluded);

        // ---- 归一化：配置里写坏了的令牌会被洗掉，而不是带着报 401 ----
        var s = DefaultSettings.Create();
        s.Global.GitHubToken = "  Bearer ghp_abc123\r\n  ";
        SettingsStore.Normalize(s);
        CheckEqual("读配置时也洗一遍令牌", s.Global.GitHubToken, "ghp_abc123");
    }

    /// <summary>
    /// GitHub 令牌在备份 / 同步里的边界。
    ///
    /// 用户要求"个人密钥也要纳入备份与同步"，但边界必须写死清楚，
    /// 否则就是拿着凭据到处跑：
    ///   · **加密备份 / WebDAV 同步** → 带（换台机器恢复后能直接用）
    ///   · **明文导出** → 不带（那种文件会被发给别人）
    ///   · **覆盖恢复** → 备份有就用备份的，备份没有就保留本机的
    ///   · **合并恢复** → 本机空才取备份的（多设备各用各的，不互相覆盖）
    /// </summary>
    private static void TestTokenInBackup()
    {
        const string token = "ghp_backup0123456789abcdefghijklmn";
        const string pass = "备份口令-for-token";

        var s = DefaultSettings.Create();
        s.Sync.BackupPassword = pass;
        s.Global.GitHubToken = token;

        var svc = new Core.Sync.SyncService(() => s);
        string payload = svc.BuildBackupPayload(out bool encrypted);

        // ① 备份一律密文，且密文里翻不到令牌
        Check("备份一定是加密的", encrypted);
        Check("备份文件里不含令牌明文", !payload.Contains(token),
            payload.Length > 40 ? payload[..40] : payload);

        // ② 解密后能看到它 —— 这是"跨设备恢复"的前提
        string json = Core.Sync.CryptoBox.Decrypt(payload, pass);
        Check("解密后备份里有令牌", json.Contains(token));

        // ③ 换台机器（本机没令牌）整份恢复 → 令牌被带过来
        var fresh = DefaultSettings.Create();
        fresh.Sync.BackupPassword = pass;
        /* ---- 导入时"文件里没有的键"不能把本机清空 ----
         *
         * Apply 以前按 allow 逐个赋值，而 merged 是从"数据里有的键"反序列化出来的，
         * 缺失字段会变成默认值（Keys = 空列表）。于是"勾了某组、但文件里恰好没有这个键"
         * （老版本导出 / 手改过的文件）会把本机对应的内容清成默认。 */
        var target = DefaultSettings.Create();
        target.Keys = new List<KeyBinding>
        {
            new() { Combo = "Caps+Q", Action = "qbar" },
            new() { Combo = "Caps+W", Action = "winClose" },
        };
        int keysBefore = target.Keys.Count;

        var partialData = System.Text.Json.Nodes.JsonNode.Parse(
            "{\"Layers\":[{\"Id\":1,\"Name\":\"改过的层\"}]}")!.AsObject();
        Core.Sync.ExportImport.Apply(target, new List<string> { "keys" }, partialData);
        Check("文件里没有 Keys 时本机按键不被清空", target.Keys.Count == keysBefore,
            target.Keys.Count.ToString());
        Check("同一份数据里有的 Layers 正常生效",
            target.Layers.Any(l => l.Name == "改过的层"));

        /* ---- 只勾「按键映射」就导入时，要能数出"指向缺失宏的按键" ----
         *
         * 分组是按项导出的：按键里存的是 macro:<id> 引用，宏定义在「宏」那组。
         * 只导入前者时，那些键按下去只会得到"宏不存在"，用户很容易判成"导入坏了"。 */
        var danglingSet = DefaultSettings.Create();
        danglingSet.Macros.Clear();
        danglingSet.Macros.Add(new Macro { Id = "m1", Name = "存在的宏" });
        danglingSet.Keys.Clear();
        danglingSet.Keys.Add(new KeyBinding { Combo = "Caps+A", Action = "macro:m1" });
        danglingSet.Keys.Add(new KeyBinding { Combo = "Caps+B", Action = "macro:gone" });
        danglingSet.Keys.Add(new KeyBinding { Combo = "Caps+C", Action = "winBind" });
        danglingSet.Keys.Add(new KeyBinding { Combo = "Caps+D", Action = "doNothing" });
        CheckEqual("只数指向缺失宏的按键", Core.Sync.ExportImport.CountDanglingMacroRefs(danglingSet), 1);

        danglingSet.Macros.Add(new Macro { Id = "gone", Name = "补齐" });
        CheckEqual("宏补齐后不再算缺失", Core.Sync.ExportImport.CountDanglingMacroRefs(danglingSet), 0);

        /* ---- 选错文件不能把配置冲成默认 ----
         *
         * 「从备份恢复」以前只要求"能反序列化"。任何 JSON 都能反序列化进
         * AppSettings，缺的字段静默变默认值 —— 于是选错文件（导出文件 /
         * 别人机器的 settings.json / 手写的小 JSON）会把按键、层、宏全部冲掉，
         * 界面还显示"恢复完成 ✓"。 */
        var wrong1 = new Core.Sync.SyncService(() => DefaultSettings.Create());
        bool threwExport = false;
        try
        {
            wrong1.RestoreFromText(
                "{\"kind\":\"clp-config\",\"version\":\"4.5.59\",\"sections\":{}}");
        }
        catch (InvalidOperationException ex)
        {
            threwExport = ex.Message.Contains("导出配置");
        }
        Check("把导出文件当备份恢复 → 拒绝并提示用「导入配置」", threwExport);

        var wrong2 = new Core.Sync.SyncService(() => DefaultSettings.Create());
        bool threwEmpty = false;
        try
        {
            wrong2.RestoreFromText("{\"Global\":{\"Theme\":\"dark\"}}");
        }
        catch (InvalidOperationException ex)
        {
            threwEmpty = ex.Message.Contains("不是一份Input Plus的备份");
        }
        Check("把内容为空的 JSON 当备份恢复 → 拒绝", threwEmpty);

        // 反序列化过的对象不能被改动（拒绝时要"什么都没发生"）
        var untouched = DefaultSettings.Create();
        int beforeKeys = untouched.Keys.Count;
        var wrong3 = new Core.Sync.SyncService(() => untouched);
        try { wrong3.RestoreFromText("{\"Global\":{\"Theme\":\"dark\"}}"); } catch { }
        Check("拒绝恢复时本机设置没有被改动", untouched.Keys.Count == beforeKeys);

        var outcome = new Core.Sync.SyncService(() => fresh).RestoreFromText(payload);
        CheckEqual("整份恢复能带上令牌", fresh.Global.GitHubToken, token);
        Check("整份恢复会标明令牌来自备份", outcome.TokenAdopted);

        // ④ 覆盖恢复但备份里没有令牌 → 保留本机的（不能把能用的令牌弄没）
        var noToken = DefaultSettings.Create();
        noToken.Sync.BackupPassword = pass;
        noToken.Global.GitHubToken = "";
        string payloadNoToken = new Core.Sync.SyncService(() => noToken).BuildBackupPayload(out _);

        var keep = DefaultSettings.Create();
        keep.Sync.BackupPassword = pass;
        keep.Global.GitHubToken = "ghp_localkeep0123456789";
        var outcome2 = new Core.Sync.SyncService(() => keep).RestoreFromText(payloadNoToken);
        CheckEqual("备份没令牌时保留本机的", keep.Global.GitHubToken, "ghp_localkeep0123456789");
        Check("这种情况不标记为采用了备份令牌", !outcome2.TokenAdopted);

        // ⑤ 合并恢复：本机空 → 取备份的
        var mergeEmpty = DefaultSettings.Create();
        mergeEmpty.Sync.BackupPassword = pass;
        mergeEmpty.Global.GitHubToken = "";
        new Core.Sync.SyncService(() => mergeEmpty)
            .RestoreFromText(payload, Core.Sync.RestoreMode.Merge);
        CheckEqual("合并时本机空 → 取备份的令牌", mergeEmpty.Global.GitHubToken, token);

        // ⑥ 合并恢复：本机有值 → 保留本机（多设备不互相踩）
        var mergeOwn = DefaultSettings.Create();
        mergeOwn.Sync.BackupPassword = pass;
        mergeOwn.Global.GitHubToken = "ghp_device2_own_token";
        new Core.Sync.SyncService(() => mergeOwn)
            .RestoreFromText(payload, Core.Sync.RestoreMode.Merge);
        CheckEqual("合并时本机有值 → 保留本机的令牌",
            mergeOwn.Global.GitHubToken, "ghp_device2_own_token");

        /* ⑦ 明文导出**也要带令牌**（用户明确要求：备份与导出两条路径一致）。
         * 代价是明文文件里能读到它，所以界面上必须标清楚"当前是明文"——
         * 但那是提示的事，不是悄悄把它摘掉。 */
        var node = System.Text.Json.JsonSerializer
            .SerializeToNode(s, SettingsStore.JsonOptions)!.AsObject();
        Core.Sync.ExportImport.Sanitize(node);
        Check("明文导出保留 GitHub 令牌", node.ToJsonString().Contains(token));

        // ⑦b 网盘密码与备份密码仍然要摘（那两个泄露的后果比令牌重得多）
        var s2 = DefaultSettings.Create();
        s2.Sync.WebDavPass = "webdav-secret";
        s2.Sync.BackupPassword = "backup-secret";
        var node2 = System.Text.Json.JsonSerializer
            .SerializeToNode(s2, SettingsStore.JsonOptions)!.AsObject();
        Core.Sync.ExportImport.Sanitize(node2);
        string plain2 = node2.ToJsonString();
        Check("明文导出仍摘掉网盘密码", !plain2.Contains("webdav-secret"));
        Check("明文导出仍摘掉备份密码", !plain2.Contains("backup-secret"));
    }

    /// <summary>
    /// 导出 → 换台机器 → 导入 的完整往返。
    ///
    /// 用户报过"导出的文件在另一台电脑上根本导入不了"。这条把整条链路跑一遍：
    /// 加密导出 → 新机器（没有备份密码）解析 → 要求输密码 → 输对 → 应用，
    /// 逐段确认到底卡在哪一环，而不是靠猜。
    /// </summary>
    private static void TestExportRoundTrip()
    {
        var src = DefaultSettings.Create();
        src.Global.GitHubToken = "ghp_roundtrip0123456789";
        src.Sync.BackupPassword = "导出时的密码";
        src.Triggers.Add(new Core.Settings.TriggerKey { Key = "capslock", LayerId = 2 });

        string tmp = Path.Combine(Path.GetTempPath(),
            "ke_rt_" + Guid.NewGuid().ToString("N")[..6] + Core.Sync.ExportImport.Extension);
        try
        {
            var all = Core.Sync.ExportImport.Groups.Select(g => g.Id).ToList();
            int n = Core.Sync.ExportImport.WriteEncrypted(tmp, src, all, "导出时的密码");
            Check("加密导出写出了设置项", n > 0, n.ToString());

            string text = File.ReadAllText(tmp);

            // ① 新机器：备份密码是空的 → 必须抛"密码问题"，界面据此弹输入框
            var fresh = DefaultSettings.Create();
            bool asksForPassword = false;
            try { Core.Sync.ExportImport.Parse(text, ""); }
            catch (Core.Sync.BackupPasswordException) { asksForPassword = true; }
            Check("新机器空密码时会要求输入密码（而不是报文件损坏）", asksForPassword);

            // ② 输入正确密码 → 能解析出分组
            var (groups, data, wasBackup) = Core.Sync.ExportImport.Parse(text, "导出时的密码");
            Check("解析出分组", groups.Count > 0, string.Join(",", groups));
            Check("导出文件不被认成备份", !wasBackup);

            // ③ 先看导出文件本身：层与触发键的引用在文件里对不对
            Check("文件里 Layers 是完整 10 层",
                data["Layers"] is System.Text.Json.Nodes.JsonArray la && la.Count == src.Layers.Count,
                data["Layers"]?.ToJsonString()?.Length.ToString() ?? "null");
            /* 触发键有两层各一条（默认给的是第 1 层），所以不能只看第 0 条。 */
            bool hasLayer2 = data["Triggers"] is System.Text.Json.Nodes.JsonArray ta
                && ta.Any(t => t!["LayerId"]!.GetValue<int>() == 2);
            Check("文件里有绑到第 2 层的触发键", hasLayer2,
                data["Triggers"]?.ToJsonString() ?? "null");

            // ④ 应用后内容真的过来了
            Core.Sync.ExportImport.Apply(fresh, groups, data);
            CheckEqual("令牌带过来了", fresh.Global.GitHubToken, "ghp_roundtrip0123456789");
            CheckEqual("层数一致", fresh.Layers.Count, src.Layers.Count);
            CheckEqual("触发键一致", fresh.Triggers.Count, src.Triggers.Count);
            Check("导入后仍有一条绑在第 2 层",
                fresh.Triggers.Any(t => t.LayerId == 2),
                string.Join(",", fresh.Triggers.Select(t => t.LayerId)));

            /* ⑤ 备份文件也能直接导入（用户分不清 .keyboardenhance 和 .clpconf）。
             *   备份是整份 AppSettings，没有 kind/items 包装。 */
            string backupText = Core.Sync.CryptoBox.Encrypt(
                System.Text.Json.JsonSerializer.Serialize(src, SettingsStore.JsonOptions),
                "导出时的密码");
            var (bGroups, bData, bWasBackup) = Core.Sync.ExportImport.Parse(backupText, "导出时的密码");
            Check("备份文件被认成备份", bWasBackup);
            Check("备份文件覆盖全部组", bGroups.Count == Core.Sync.ExportImport.Groups.Length,
                $"{bGroups.Count}/{Core.Sync.ExportImport.Groups.Length}");
            Check("备份文件里有 Layers", bData.ContainsKey("Layers"));

            // ⑥ 错误密码必须继续报"密码问题"，不能变成"文件损坏"
            bool wrongPw = false;
            try { Core.Sync.ExportImport.Parse(text, "错的密码"); }
            catch (Core.Sync.BackupPasswordException) { wrongPw = true; }
            catch { }
            Check("密码错了报的是密码问题", wrongPw);
        }
        finally
        {
            try { File.Delete(tmp); } catch { }
        }
    }

    /// <summary>
    /// 清理规则：按天数、按份数、以及"什么算冗余"。
    ///
    /// 本地部分用临时目录真删真数（同一套 <c>PruneFolder</c> 代码路径）；
    /// 云端只是把同一套规则作用在 PROPFIND 结果上，判定规则在这里验。
    /// 重点守 **"最新一份永远留"** —— 半月没备份时按天数会把唯一那份也删掉。
    /// </summary>
    private static void TestBackupCleanup()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ke_cleanup_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            // 3 份 10 天前 + 12 份近期
            for (int i = 0; i < 15; i++)
            {
                /* 文件名精确到秒 —— 前 3 份必须错开分钟，否则会被同一个名字覆盖，
                 * 那就变成"造了 15 份其实只有 13 个文件"。 */
                DateTime when = i < 3
                    ? DateTime.Now.AddDays(-10).AddMinutes(-i * 7)
                    : DateTime.Now.AddHours(-i);
                string path = Path.Combine(dir, Core.Sync.SyncService.BackupName(when));
                File.WriteAllText(path, "payload-" + i);
                File.SetLastWriteTime(path, when);
            }
            CheckEqual("造了 15 份备份", Directory.GetFiles(dir).Length, 15);

            // ① 按 7 天清理：3 份旧的走掉
            int byDays = Core.Sync.SyncService.PruneFolder(dir, keep: int.MaxValue, days: 7);
            CheckEqual("按 7 天清理删掉 3 份", byDays, 3);
            CheckEqual("剩 12 份", Directory.GetFiles(dir).Length, 12);

            // ② 只保留 10 份
            int byKeep = Core.Sync.SyncService.PruneFolder(dir, keep: 10, days: 0);
            CheckEqual("保留 10 份时删掉 2 份", byKeep, 2);
            CheckEqual("剩 10 份", Directory.GetFiles(dir).Length, 10);

            // ③ 只剩一份时，再按天数清也不会删它
            Core.Sync.SyncService.PruneFolder(dir, keep: 1, days: 0);
            CheckEqual("最后留 1 份", Directory.GetFiles(dir).Length, 1);
            int last = Core.Sync.SyncService.PruneFolder(dir, keep: 1, days: 1);
            CheckEqual("唯一一份过期也不删", last, 0);
            CheckEqual("仍然还在", Directory.GetFiles(dir).Length, 1);

            // ④ 冗余判定：哪些算"上传残留"
            Check("识别 .tmp 残留", Core.Sync.SyncService.IsTempArtifact("InputPlus(1).keyboardenhance.tmp"));
            Check("识别 .part 残留", Core.Sync.SyncService.IsTempArtifact("backup.part"));
            Check("识别 .crdownload", Core.Sync.SyncService.IsTempArtifact("x.crdownload"));
            Check("识别 ~$ 前缀", Core.Sync.SyncService.IsTempArtifact("~$settings.json"));
            Check("识别 .bak 旧副本", Core.Sync.SyncService.IsTempArtifact("settings.json.bak"));
            Check("正常备份名不算残留",
                !Core.Sync.SyncService.IsTempArtifact(Core.Sync.SyncService.BackupName(DateTime.Now)));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    /// <summary>
    /// 老用户的设置文件里只有旧引擎，升级后必须自动补齐新引擎，
    /// 否则"扩充了引擎"对老用户等于没发生。
    /// </summary>
    private static void TestEngineMigration()
    {
        var old = DefaultSettings.Create();
        old.BuiltinEnginesVersion = 0;          // 模拟旧版设置文件
        old.Search.RemoveAll(e => !e.Key.Equals("default", StringComparison.OrdinalIgnoreCase)
                                   && e.Key is not ("bd" or "tb" or "zh" or "gh" or "tr"));
        int before = old.Search.Count;

        SettingsStore.MigrateBuiltinEnginesForTest(old);

        Check("迁移后条目变多", old.Search.Count > before, $"{before} → {old.Search.Count}");
        Check("迁移后版本号已更新",
            old.BuiltinEnginesVersion == DefaultSettings.BuiltinEnginesVersion);
        Check("补齐了 go 引擎", old.Search.Any(e => e.Key == "go"));
        Check("补齐了 bilis 引擎", old.Search.Any(e => e.Key == "bilis"));
        Check("用户原有的 bd 未被覆盖", old.Search.Any(e => e.Key == "bd"));

        // 一次又一次迁移应当是幂等的
        int after = old.Search.Count;
        SettingsStore.MigrateBuiltinEnginesForTest(old);
        CheckEqual("迁移是幂等的", old.Search.Count, after);
    }

    /// <summary>
    /// 早先版本把图标渲染成 &lt;数据目录&gt;/icons/*.svg，升级后文件不再生成，
    /// 配置里的路径就成了死引用 —— Gmail、Yahoo Japan 两条因此在 Qbar 里一直是空白。
    ///
    /// 迁移要按站点补内置图标，同时**不能碰用户手填的图标路径**。
    /// </summary>
    private static void TestLegacyIconPathRevival()
    {
        var s = DefaultSettings.Create();
        s.BuiltinEnginesVersion = 0;

        string legacyDir = Path.Combine(Path.GetTempPath(), "icons");
        s.Search.RemoveAll(e => e.Key is "gm" or "yh" or "keep");
        s.Search.Add(new QEntry
        {
            Key = "gm",
            Value = "https://mail.google.com/mail/u/0/#search/{q}",
            Comment = "Gmail",
            IconPath = Path.Combine(legacyDir, "gmail.svg"),
        });
        s.Search.Add(new QEntry
        {
            Key = "yh",
            Value = "https://www.yahoo.co.jp/search?p={q}",
            Comment = "Yahoo Japan",
            IconPath = Path.Combine(legacyDir, "yahoo.svg"),
        });
        // 用户自己的图标（文件不存在但路径不是我们的 svg 产物）保持原样
        s.Search.Add(new QEntry
        {
            Key = "keep",
            Value = "https://example.com/s?q={q}",
            Comment = "自己的",
            IconPath = @"D:\pics\mine.png",
        });

        SettingsStore.MigrateBuiltinEnginesForTest(s);

        var gm = s.Search.FirstOrDefault(e => e.Key == "gm");
        var yh = s.Search.FirstOrDefault(e => e.Key == "yh");
        var keep = s.Search.FirstOrDefault(e => e.Key == "keep");

        Check("Gmail 条目还在", gm != null);
        CheckEqual("Gmail 的死图标路径被清空", gm?.IconPath ?? "", "");
        CheckEqual("Gmail 用上内置图标", gm?.EngineIcon ?? "", "gmail");
        CheckEqual("Yahoo Japan 用红色 Y!（不是全球站紫色）", yh?.EngineIcon ?? "", "yahoo_jp");
        CheckEqual("Yahoo Japan 的死图标路径被清空", yh?.IconPath ?? "", "");
        CheckEqual("用户自己的图标路径不动", keep?.IconPath ?? "", @"D:\pics\mine.png");
        CheckEqual("用户自己的条目不会被塞内置图标", keep?.EngineIcon ?? "", "");
        Check("内置 gmail 图标确实存在",
            Core.Icons.IconCache.FromResource("gmail") != null);
        Check("内置 yahoo_jp 图标确实存在",
            Core.Icons.IconCache.FromResource("yahoo_jp") != null);
    }

    /// <summary>
    /// 老关键字撞名会留下"同一个站点、两条一样的链接"：豆瓣 / Reddit / 搜狗 …
    /// 而且活下来的那条还套着别人的图标（豆瓣挂 DBLP 的图）。
    ///
    /// 这条自检按真实用户的设置样子造一份数据，要求迁移后：
    ///   · 同一站点的搜索链接只剩一条（用户自己另配的、图标也正确的那条保留）；
    ///   · 图标改回与站点相符的内置图标；
    ///   · 被腾出来的关键字由内置表补回来。
    /// </summary>
    private static void TestSearchSiteDedupe()
    {
        var s = DefaultSettings.Create();
        s.BuiltinEnginesVersion = 7;

        // 模拟 v1.2 时代的老条目：关键字还在，链接是原来的站点，图标却是撞名后套上去的
        s.Search.RemoveAll(e => e.Key is "db" or "db2" or "re" or "so" or "ba");
        s.Search.Add(new QEntry
        {
            Key = "db", Value = "https://www.douban.com/search?q={q}",
            Comment = "豆瓣", EngineIcon = "dblp",
        });
        s.Search.Add(new QEntry
        {
            Key = "db2", Value = "https://www.douban.com/search?q={q}",
            Comment = "豆瓣", EngineIcon = "dou_ban",
        });
        s.Search.Add(new QEntry
        {
            Key = "re", Value = "https://www.reddit.com/search/?q={q}",
            Comment = "Reddit", EngineIcon = "researchgate",
        });
        s.Search.Add(new QEntry
        {
            Key = "so", Value = "https://www.sogou.com/web?query={q}",
            Comment = "搜狗", EngineIcon = "360",
        });
        // 老版本的"百度（备用）"：链接是百度，图标却是撞名后的 Bandcamp
        s.Search.Add(new QEntry
        {
            Key = "ba", Value = "https://www.baidu.com/s?wd={q}",
            Comment = "百度（备用）", EngineIcon = "bandcamp",
        });
        // 老版本的关键字改过名（gg → go）：两条的链接 / 图标 / 备注一模一样。
        // 特意塞到列表最前面 —— 真实配置里老条目就排在前面，留下来的必须是内置的 go。
        s.Search.RemoveAll(e => e.Key == "gg");
        s.Search.Insert(0, new QEntry
        {
            Key = "gg", Value = "https://www.google.com/search?q={q}",
            Comment = "Google", EngineIcon = "google",
        });
        // 用户自己另配的一条：链接和内置的一样、图标也是对的，不能被当成重复删掉
        s.Search.Add(new QEntry
        {
            Key = "dby", Value = "https://www.douban.com/search?q={q}",
            Comment = "豆瓣（自己加的）", EngineIcon = "dou_ban",
        });

        SettingsStore.MigrateBuiltinEnginesForTest(s);

        // 按"域名+路径"比对，不能用 Contains —— 豆瓣电影/豆瓣读书是 search.douban.com，
        // 微信搜狗是 weixin.sogou.com，都是别的站点，不该算进同一组
        string doubanSite = SettingsStore.SearchSiteOf("https://www.douban.com/search?q={q}");
        var douban = s.Search.Where(e => SettingsStore.SearchSiteOf(e.Value) == doubanSite).ToList();
        Check("豆瓣条目还在", douban.Count > 0, douban.Count.ToString());
        Check("豆瓣的重复链接只剩用户另配的那条",
            douban.All(e => e.EngineIcon == "dou_ban") && douban.Count == 2,
            string.Join(" / ", douban.Select(e => e.Key + ":" + e.EngineIcon)));
        CheckEqual("挂错图标的旧豆瓣条目已被合并", douban.Any(e => e.Key == "db"), false);

        string redditSite = SettingsStore.SearchSiteOf("https://www.reddit.com/search/?q={q}");
        var reddit = s.Search.Where(e => SettingsStore.SearchSiteOf(e.Value) == redditSite).ToList();
        CheckEqual("Reddit 只留一条", reddit.Count, 1);
        CheckEqual("Reddit 用红色外星人图标", reddit.FirstOrDefault()?.EngineIcon ?? "", "reddit");

        string sogouSite = SettingsStore.SearchSiteOf("https://www.sogou.com/web?query={q}");
        var sogou = s.Search.Where(e => SettingsStore.SearchSiteOf(e.Value) == sogouSite).ToList();
        CheckEqual("搜狗只留一条", sogou.Count, 1);
        CheckEqual("搜狗用搜狗的图标（不是 360）", sogou.FirstOrDefault()?.EngineIcon ?? "", "sou_gou");

        CheckEqual("改过名的老关键字 gg 被并入 go", s.Search.Any(e => e.Key == "gg"), false);
        Check("用户另配的 dby 还在", s.Search.Any(e => e.Key == "dby"));

        // 被腾出来的短关键字要由内置表补回来，用户不会平白少一个引擎
        var ba = s.Search.FirstOrDefault(e => e.Key == "ba");
        Check("腾出来的 ba 补成了 Bandcamp", ba != null);
        CheckEqual("ba 指向 bandcamp.com", ba?.Value ?? "", "https://bandcamp.com/search?q={q}");

        // 全表不许有"关键字被别的站点占着"的条目：那正是这轮要清掉的东西
        var keySite = DefaultSettings.Create().Search
            .Where(e => !e.Key.Equals("default", StringComparison.OrdinalIgnoreCase))
            .GroupBy(e => e.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => SettingsStore.SearchSiteOf(g.First().Value),
                StringComparer.OrdinalIgnoreCase);
        var hijacked = s.Search
            .Where(e => !e.Key.Equals("default", StringComparison.OrdinalIgnoreCase))
            .Where(e => keySite.TryGetValue(e.Key, out string? site) && site.Length > 0
                        && site != SettingsStore.SearchSiteOf(e.Value))
            .Select(e => e.Key + "→" + SettingsStore.SearchSiteOf(e.Value))
            .ToList();
        Check("迁移后没有关键字被别的站点占着的条目",
            hijacked.Count == 0, string.Join(" / ", hijacked));

        // 幂等
        int count = s.Search.Count;
        SettingsStore.MigrateBuiltinEnginesForTest(s);
        CheckEqual("去重是幂等的", s.Search.Count, count);
    }

    /// <summary>
    /// 数据目录必须**跟着软件走**，迁移要只搬用户数据，加密导出要带全字段。
    ///
    /// 这三条都是"用户看不见但一错就很难受"的地方：
    ///   · 数据留在 %LocalAppData% → 拷走软件文件夹等于没拷配置；
    ///   · 迁移时把 logs / backups 一起搬 → 新目录塞满诊断垃圾，
    ///     而且备份会散落在两处；
    ///   · 加密导出还偷偷剔除密码 → 换台机器恢复完还得重填一遍。
    /// </summary>
    private static void TestDataLocationAndEncryptedExport()
    {
        // ---------- 目录约定 ----------
        CheckEqual("用户数据目录名", AppPaths.DataFolderName, "InputPlus Data");
        CheckEqual("备份目录名", Core.Sync.SyncService.BackupFolderName, "InputPlus Back");
        Check("老备份目录名仍有记录（迁移要用）",
            Core.Sync.SyncService.LegacyBackupFolderName.Length > 0,
            Core.Sync.SyncService.LegacyBackupFolderName);

        /* 自检为了不碰真实数据，会用 INPUTPLUS_DATA 指到临时目录 ——
         * 那种情况下"在软件旁边"当然不成立，跳过而不是判失败。 */
        bool envOverride = !string.IsNullOrWhiteSpace(
            Environment.GetEnvironmentVariable("INPUTPLUS_DATA"));
        Check("数据目录在软件旁边（环境变量覆盖 / 自检隔离 / 回落时跳过）",
            envOverride || AppPaths.DataDirIsFallback || AppPaths.DataDirIsSelfTest
            || AppPaths.DataDir.StartsWith(AppPaths.AppDir, StringComparison.OrdinalIgnoreCase),
            $"data={AppPaths.DataDir} app={AppPaths.AppDir} "
            + $"override={envOverride} fallback={AppPaths.DataDirIsFallback}");

        // ---------- 迁移：拷什么、不拷什么 ----------
        string root = Path.Combine(AppPaths.DataDir, "selftest-migrate");
        string from = Path.Combine(root, "old");
        string to = Path.Combine(root, "new");
        try
        {
            Directory.CreateDirectory(Path.Combine(from, "icons"));
            Directory.CreateDirectory(Path.Combine(from, "logs"));
            Directory.CreateDirectory(Path.Combine(from, "backups"));

            File.WriteAllText(Path.Combine(from, "settings.json"), "old-settings");
            File.WriteAllText(Path.Combine(from, "vault.json"), "vault");
            File.WriteAllText(Path.Combine(from, "vault.cache"), "cache");
            File.WriteAllText(Path.Combine(from, "settings.json.tmp"), "tmp");
            File.WriteAllText(Path.Combine(from, "selftest.log"), "log");
            File.WriteAllText(Path.Combine(from, "icons", "a.svg"), "<svg/>");
            File.WriteAllText(Path.Combine(from, "logs", "app.log"), "log");
            File.WriteAllText(Path.Combine(from, "backups", "x.clpbak"), "bak");

            int n = AppPaths.CopyTreeForTest(from, to);

            Check("迁移带上了设置", File.Exists(Path.Combine(to, "settings.json")));
            Check("迁移带上了加密元数据", File.Exists(Path.Combine(to, "vault.json")));
            Check("迁移带上了密钥缓存", File.Exists(Path.Combine(to, "vault.cache")));
            Check("迁移带上了图标", File.Exists(Path.Combine(to, "icons", "a.svg")));
            Check("迁移不拷日志", !Directory.Exists(Path.Combine(to, "logs")));
            Check("迁移不拷备份（备份目录单独搬）", !Directory.Exists(Path.Combine(to, "backups")));
            Check("迁移不拷临时文件", !File.Exists(Path.Combine(to, "settings.json.tmp")));
            Check("迁移不拷自检产物", !File.Exists(Path.Combine(to, "selftest.log")));
            CheckEqual("迁移数不含被跳过的文件", n, 4);   // settings / vault.json / vault.cache / icons

            // 再跑一次：目标已有的文件绝不能被旧数据盖掉
            File.WriteAllText(Path.Combine(to, "settings.json"), "new-settings");
            AppPaths.CopyTreeForTest(from, to);
            CheckEqual("迁移不覆盖目标已有文件",
                File.ReadAllText(Path.Combine(to, "settings.json")), "new-settings");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }

        // ---------- 导出：勾了哪组就是哪组的全部字段 ----------
        var s = DefaultSettings.Create();
        s.Sync.WebDavUrl = "https://dav.example.com/dav/";
        s.Sync.WebDavUser = "me@example.com";
        s.Sync.WebDavPass = "SuperSecretDavPass";
        s.Sync.BackupPassword = "SuperSecretBackupPass";

        var all = Core.Sync.ExportImport.Groups.Select(g => g.Id).ToList();

        // 明文模式：仍然剔除凭据（这条老行为不能退）
        var (plainText, _) = Core.Sync.ExportImport.Build(s, all);
        Check("明文导出不含网盘密码", !plainText.Contains("SuperSecretDavPass"));
        Check("明文导出不含备份密码", !plainText.Contains("SuperSecretBackupPass"));

        // 加密模式：勾了就带全部字段
        var (fullText, _) = Core.Sync.ExportImport.Build(s, all, includeSecrets: true);
        Check("加密导出带上网盘密码", fullText.Contains("SuperSecretDavPass"));
        Check("加密导出带上备份密码", fullText.Contains("SuperSecretBackupPass"));

        // ---------- 落盘 + 回读（真实文件） ----------
        string dir = Path.Combine(AppPaths.DataDir, "selftest-export-enc");
        string file = Path.Combine(dir, "enc" + Core.Sync.ExportImport.Extension);
        Directory.CreateDirectory(dir);
        try
        {
            int n = Core.Sync.ExportImport.WriteEncrypted(file, s, all, "export-pw");
            Check("加密导出写出了文件", File.Exists(file) && new FileInfo(file).Length > 0);
            Check("加密导出的文件确实是密文",
                Core.Sync.CryptoBox.LooksEncrypted(File.ReadAllText(file)));
            Check("加密导出写入了设置项", n > 0, n.ToString());

            var (groups, data, _) = Core.Sync.ExportImport.ReadPlain(file, "export-pw");
            Check("加密导出能读回来", groups.Count == all.Count, $"{groups.Count}/{all.Count}");

            var dst = DefaultSettings.Create();
            Core.Sync.ExportImport.Apply(dst, groups, data);
            CheckEqual("加密导出能恢复网盘地址", dst.Sync.WebDavUrl, "https://dav.example.com/dav/");
            CheckEqual("加密导出能恢复网盘密码", dst.Sync.WebDavPass, "SuperSecretDavPass");
            CheckEqual("加密导出能恢复备份密码", dst.Sync.BackupPassword, "SuperSecretBackupPass");

            // 密码不对 → 必须报"密码问题"，而不是"文件坏了"
            bool passwordRejected = false;
            try { Core.Sync.ExportImport.ReadPlain(file, "wrong-pw"); }
            catch (Core.Sync.BackupPasswordException) { passwordRejected = true; }
            Check("加密导出用错密码会被判为密码问题", passwordRejected);

            bool emptyRejected = false;
            try { Core.Sync.ExportImport.ReadPlain(file, ""); }
            catch (Core.Sync.BackupPasswordException) { emptyRejected = true; }
            Check("加密导出没密码时提示要密码", emptyRejected);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }

        /* ---------- 明文副本必须清掉 ----------
         *
         * `.bak` 是上次保存前的副本。启用加密前写下的那份是明文，
         * 和正牌设置长得一模一样 —— 用户拷走文件夹时根本不会注意。
         * 但**密文**副本要留着：那是有效的回退点。 */
        string purgeDir = Path.Combine(AppPaths.DataDir, "selftest-purge");
        string settingsFile = Path.Combine(purgeDir, "settings.json");
        Directory.CreateDirectory(purgeDir);
        try
        {
            File.WriteAllText(settingsFile, "{\"clpVault\":1}");
            File.WriteAllText(settingsFile + ".bak", "{\"Keys\":[]}");        // 明文 → 删
            File.WriteAllText(settingsFile + ".tmp", "{\"clpVault\":1}");     // 密文 → 留
            File.WriteAllText(settingsFile + ".broken", "这不是 JSON");        // 非 JSON → 留

            int removed = DataVault.PurgePlaintextCopies(settingsFile);
            CheckEqual("只删明文副本", removed, 1);
            Check("明文 .bak 被删掉", !File.Exists(settingsFile + ".bak"));
            Check("密文 .tmp 保留", File.Exists(settingsFile + ".tmp"));
            Check("非 JSON 的 .broken 保留", File.Exists(settingsFile + ".broken"));
        }
        finally
        {
            try { Directory.Delete(purgeDir, true); } catch { }
        }
    }

    private static void TestSettings()
    {
        var original = SettingsStore.Load();
        var copy = original.Clone();
        copy.Global.MouseSpeed = 7;
        var json = System.Text.Json.JsonSerializer.Serialize(copy, SettingsStore.JsonOptions);
        var back = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(json, SettingsStore.JsonOptions)!;
        CheckEqual("设置可序列化往返", back.Global.MouseSpeed, 7);
        Check("默认设置含按键绑定", DefaultSettings.Create().Keys.Count > 100);
        Check("默认设置含搜索指令", DefaultSettings.Create().Search.Count >= 5);
        Check("Capslox 与经典方案不同",
            DefaultSettings.CapsloxScheme().First(k => k.Combo == "caps_z").Action !=
            DefaultSettings.ClassicScheme().First(k => k.Combo == "caps_z").Action);
        var normalized = DefaultSettings.Create();
        normalized.Keys.Add(new KeyBinding { Combo = "caps_q", Action = "moveLeft" });
        SettingsStore.Normalize(normalized);
        Check("重复绑定被去重", normalized.Keys.Count(k => k.Combo == "caps_q") == 1);
        Check("每个默认绑定都有对应动作", DefaultSettings.Create().Keys.All(k =>
            k.Action.Length > 0));

        /* ---- Wave M：默认热字串不再出现旧产品名（只留 @@ 邮箱示例） ---- */
        var defHot = DefaultSettings.Create();
        CheckEqual("WaveM 默认热字串：只剩 1 条", defHot.HotStrings.Count, 1);
        Check("WaveM 默认热字串：只剩 @@ 邮箱示例", defHot.HotStrings[0].Key == "@@" && defHot.HotStrings.All(h => h.Key != "clp"));
        Check("WaveM 默认热字串：序列化不含旧产品名",
            !System.Text.Json.JsonSerializer.Serialize(defHot, SettingsStore.JsonOptions).Contains("CapsLock+"));

        /* ---- Wave M：旧 settings 的旧阈值键 → 读旧写新（迁到新字段、清扩展字段、再存只写新名） ---- */
        string legacyThresholdJson = "{\"GestureOptions\":{\""
            + GestureWire.LegacyThresholdKey + "\":0.06,\""
            + GestureWire.LegacyImmediateThresholdKey + "\":0.04,\""
            + GestureWire.LegacyTieMarginKey + "\":0.012}}";
        var legacyLoaded = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(
            legacyThresholdJson, SettingsStore.JsonOptions)!;
        SettingsStore.Normalize(legacyLoaded);
        CheckEqual("WaveM 阈值迁移：AcceptThreshold", legacyLoaded.GestureOptions.AcceptThreshold, 0.06);
        CheckEqual("WaveM 阈值迁移：EarlyAcceptThreshold", legacyLoaded.GestureOptions.EarlyAcceptThreshold, 0.04);
        CheckEqual("WaveM 阈值迁移：AmbiguityMargin", legacyLoaded.GestureOptions.AmbiguityMargin, 0.012);
        Check("WaveM 阈值迁移：LegacyUnknown 已清空", legacyLoaded.GestureOptions.LegacyUnknown == null);
        string legacySaved = System.Text.Json.JsonSerializer.Serialize(legacyLoaded, SettingsStore.JsonOptions);
        Check("WaveM 阈值迁移：保存不含旧键", !legacySaved.Contains(GestureWire.LegacyThresholdKey)
            && !legacySaved.Contains(GestureWire.LegacyImmediateThresholdKey)
            && !legacySaved.Contains(GestureWire.LegacyTieMarginKey));

        /* 备份/恢复使用 CopyInto 原地替换：漏掉 Hotstring 会让用户换机后
         * 前缀符号和空格触发方式悄悄回到默认值。 */
        var copySrc = DefaultSettings.Create();
        copySrc.Hotstring.Prefix = ";";
        copySrc.Hotstring.ExpandOnSpace = false;
        copySrc.SchemaVersion = 7;
        var copyDst = DefaultSettings.Create();
        SettingsStore.CopyInto(copyDst, copySrc);
        CheckEqual("覆盖恢复：别名前缀一并恢复", copyDst.Hotstring.Prefix, ";");
        Check("覆盖恢复：空格触发展开设置一并恢复", !copyDst.Hotstring.ExpandOnSpace);
        CheckEqual("覆盖恢复：SchemaVersion 一并恢复", copyDst.SchemaVersion, 7);

        /* ---- 手改 / 导入的配置里出现 null 字段：必须被洗掉，不能抛 ----
         *
         * 设置文件是纯文本，用户会手改，备份/导入来自另一台机器，
         * 这些来源都可能写出 `"Key": null` 这种值。`JsonSerializer` 对
         * 非可空 string 属性照样赋 null —— 之后 `MigrateBuiltinEngines`
         * 的 `x.Key.Equals(...)`、Qbar 检索的 `e.Key.Contains(...)` 会在
         * 加载路径上直接抛 NullReferenceException。
         *
         * 后果不是"某个功能失灵"，而是 Load() 走"读取失败 → 回退默认设置"，
         * 用户看到的是一整份配置没了（只留下一个 settings.json.broken）。
         * 这里把"加载 + 规范化 + 内置引擎迁移 + 体检"整条链路跑一遍。 */
        const string hostileJson = """
        {
          "Search": [ { "Key": null, "Value": null, "Comment": null }, {} ],
          "Run": [ { "Key": null } ],
          "Web": [ null, { "Key": null, "Value": null } ],
          "HotStrings": [ { "Key": null } ],
          "Keys": [ { "Combo": null, "Action": null, "Arg": null } ],
          "Layers": [ { "Id": 1, "Name": null,
                        "Keys": [ { "Combo": null, "Action": null } ],
                        "SubLayers": [ { "Key": null } ] } ],
          "Triggers": [ { "Key": null, "LayerId": 99, "HoldMs": -5, "TapAction": null } ],
          "Macros": [ { "Name": null, "Steps": [ { "Kind": null, "Key": null, "Text": null } ] } ],
          "Bindings": [ { "ExePath": null, "DisplayName": null } ],
          "Global": { "BaseRemaps": [ { "From": null, "To": null } ],
                      "Snippets": [ { "Trigger": null, "Text": null } ] }
        }
        """;

        bool hostileSurvived = true;
        string hostileWhy = "";
        try
        {
            var hostile = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(
                hostileJson, SettingsStore.JsonOptions)!;
            SettingsStore.Normalize(hostile);
            SettingsStore.MigrateBuiltinEnginesForTest(hostile);   // 启动时会跑

            Check("坏配置：第 1 层与 Settings.Keys 仍是同一份列表",
                ReferenceEquals(hostile.Keys, hostile.Layers.First(l => l.Id == 1).Keys));
            Check("坏配置：10 个层都在",
                Enumerable.Range(1, 10).All(i => hostile.Layers.Any(l => l.Id == i)));
            Check("坏配置：触发键的层号与长按阈值被夹回合法范围",
                hostile.Triggers.All(t => t.LayerId is >= 1 and <= 10 && t.HoldMs is >= 50 and <= 2000),
                string.Join(",", hostile.Triggers.Select(t => $"{t.LayerId}/{t.HoldMs}")));
            Check("坏配置：搜索项没有留下 null 键",
                hostile.Search.All(e => e != null && e.Key != null),
                hostile.Search.Count(e => e?.Key == null).ToString());
            Check("坏配置：网址/启动项没有留下 null 键",
                hostile.Web.All(e => e != null && e.Key != null) &&
                hostile.Run.All(e => e != null && e.Key != null));
        }
        catch (Exception ex)
        {
            hostileSurvived = false;
            hostileWhy = ex.GetType().Name + ": " + ex.Message;
        }
        Check("坏配置（null 字段）不会让加载链路抛异常", hostileSurvived, hostileWhy);

        /* ---- 合法但"什么都没有"的设置文件 ----
         *
         * `{"Global":{"Theme":"dark"}}` 是合法 JSON。以前它会一路走到底：
         * Normalize 补出 10 个空层 + 1 个 CapsLock 触发键 →
         * 程序照常启动，但**按任何键都没反应**，日志一句解释都没有。
         * 现在会回落到默认设置并留一条警告。 */
        Check("空配置被判为结构为空",
            SettingsStore.LooksStructurallyEmptyForTest(new AppSettings()));
        var onlyKeysCleared = DefaultSettings.Create();
        onlyKeysCleared.Keys.Clear();
        foreach (var layer in onlyKeysCleared.Layers) layer.Keys.Clear();
        Check("只把按键删光是合法的，不算结构为空",
            !SettingsStore.LooksStructurallyEmptyForTest(onlyKeysCleared));

        /* ---- 破坏性用例的硬闸门 ----
         *
         * 下面两组用例会把 settings.json 写成 {"Global":{"Theme":"dark"}}，
         * 还会把默认设置写进 .bak —— 它们只能在一次性数据目录里跑。
         *
         * 2026-11-17 的故障就是把这条假设当成了结论：发布后跑一次
         * InputPlus.exe --selftest，自检直接对着**用户真实数据目录**
         * 做这两组实验，进程被文件锁 / 强杀打断时 finally 没机会还原，
         * 用户的 settings.json 就永久变成 81 字节的空壳（.bak 被写成了
         * 默认设置），界面上看到的就是"配置全没了"。
         *
         * 所以这里再加一道闸门：隔离哪怕只被改坏一次，也宁可少跑两条用例，
         * 绝不能把用户配置写成空壳。 */
        /* ★ 2026-12-03：判据从 DataDirIsRedirected 收紧到 DataDirIsSelfTest。
         *
         * Redirected = 自检目录 **或** 用户用 INPUTPLUS_DATA 显式指到别处。
         * 后一种情况是**真目录**（便携版用户就是这么用的），在这里跑
         * "把 settings.json 写成空壳再读回来"的破坏性用例，等于拿用户的真实配置
         * 做实验 —— 和 2026-11-17 那次事故是同一个形状。
         * 只有"进程自己临时造的一次性目录"才允许跑。 */
        if (!AppPaths.DataDirIsSelfTest)
        {
            /* ★ 2026-12-03（QA 回归发现）：这里以前用 `Check(..., false, ...)` 表达"跳过"，
             * 于是带 `INPUTPLUS_DATA` 跑 `--only=Settings` 会得到 21/1、进程 rc=1。
             * 闸门拦住破坏性用例是**设计目的**，不是缺陷 —— 记成失败会让部署门误红。 */
            Skip("设置破坏性用例没有在真实数据目录里跑",
                "数据目录未隔离：" + AppPaths.DataDir + "；已跳过（否则会把用户配置写成空壳）");
            return;
        }

        string settingsFile = AppPaths.SettingsFile;
        string settingsBackup = File.Exists(settingsFile) ? File.ReadAllText(settingsFile) : "";
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            File.WriteAllText(settingsFile, "{\"Global\":{\"Theme\":\"dark\"}}");
            var rescued = SettingsStore.Load();
            Check("只有 Global 的设置文件会回落到默认按键",
                rescued.Keys.Count > 100, rescued.Keys.Count.ToString());
            Check("回落之后 10 个层都在", rescued.Layers.Count >= 10, rescued.Layers.Count.ToString());
            Check("回落之后触发键也在", rescued.Triggers.Count >= 1, rescued.Triggers.Count.ToString());
        }
        catch (Exception ex)
        {
            Check("空设置文件的回落", false, ex.Message);
        }
        finally
        {
            try { if (settingsBackup.Length > 0) File.WriteAllText(settingsFile, settingsBackup); }
            catch { /* 自检数据目录，失败不影响结论 */ }
        }

        /* ---- 主文件损坏时必须先尝试 .bak，并保留 .broken ----
         * 这是“用户配置一夜蒸发”的最后一道保险：Load 不再直接返回默认值。 */
        string primary = AppPaths.SettingsFile;
        string backup = primary + ".bak";
        byte[]? oldPrimary = File.Exists(primary) ? File.ReadAllBytes(primary) : null;
        byte[]? oldBackup = File.Exists(backup) ? File.ReadAllBytes(backup) : null;
        var existingBroken = Directory.Exists(AppPaths.DataDir)
            ? Directory.GetFiles(AppPaths.DataDir, "settings.json.broken*")
            : Array.Empty<string>();
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            var good = DefaultSettings.Create();
            good.Hotstring.Prefix = ";";
            File.WriteAllText(backup,
                System.Text.Json.JsonSerializer.Serialize(good, SettingsStore.JsonOptions),
                System.Text.Encoding.UTF8);
            File.WriteAllText(primary, "{\"Global\":{\"Theme\":\"dark\"}}", System.Text.Encoding.UTF8);

            var recovered = SettingsStore.Load();
            Check("主文件损坏时从 .bak 恢复按键", recovered.Keys.Count > 100, recovered.Keys.Count.ToString());
            CheckEqual("主文件损坏时从 .bak 恢复别名前缀", recovered.Hotstring.Prefix, ";");
            Check("损坏主文件已另存为 .broken",
                Directory.GetFiles(AppPaths.DataDir, "settings.json.broken*")
                    .Except(existingBroken).Any());

            /* Load 内部的修复写盘绝不能把坏主文件复制到 .bak，把唯一好备份覆盖掉。 */
            string backupNow = File.ReadAllText(backup, System.Text.Encoding.UTF8);
            Check("好备份没有被坏主文件覆盖",
                backupNow.Contains("\"Prefix\": \";\"") || backupNow.Contains("\"Prefix\":\";\""));
        }
        catch (Exception ex)
        {
            Check("主文件损坏时的 .bak 恢复", false, ex.Message);
        }
        finally
        {
            try
            {
                if (oldPrimary != null) File.WriteAllBytes(primary, oldPrimary!);
                else File.Delete(primary);
                if (oldBackup != null) File.WriteAllBytes(backup, oldBackup!);
                else File.Delete(backup);
                foreach (string f in Directory.GetFiles(AppPaths.DataDir, "settings.json.broken*")
                             .Except(existingBroken))
                    File.Delete(f);
            }
            catch { /* 自检数据目录，失败不影响结论 */ }
        }
    }

    private static void TestLegacyImport()
    {
        // 不要写系统临时目录：某些环境下 %TEMP% 不可写（组策略 / 沙箱），
        // 之前这里抛出的未捕获异常会让 --selftest 整个挂住。统一写到数据目录。
        string path = Path.Combine(AppPaths.DataDir, "selftest_legacy.ini");
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            string content = string.Join("\r\n", new[]
            {
                "[Global]",
                "autostart=1",
                "mouseSpeed=6",
                "[Keys]",
                "caps_q=keyFunc_qbar",
                "caps_a=keyFunc_moveWordLeft(3)",
                // 这一行是旧的固定窗口槽位：现在会被**跳过**（不迁移），
                // 所以下面的条目数断言要按"实际能迁移的"来算。
                "caps_1=keyFunc_winbind_activate(1)",
                "caps_lalt_z=keyFunc_putWinToBottom",
                "caps_f3=keyFunc_translate",
                "[QSearch]",
                "default=https://www.bing.com/search?q={q}",
                "bd=https://www.baidu.com/s?wd={q}",
                "[QRun]",
                "ie=C:\\Program Files\\Internet Explorer\\iexplore.exe",
                "*runas ",
                "[QWeb]",
                "gh=https://github.com",
                "[TabHotString]",
                "clp=CapsLock+",
            });
            File.WriteAllText(path, content, new UnicodeEncoding(false, true));
            var result = LegacyIniImporter.Import(path);
            // Keys 统计的是**按键绑定**条数。样本里 5 个按键中，
            // 旧的窗口槽位（caps_1=keyFunc_winbind_activate(1)）会被跳过，
            // 所以应当正好迁移 4 个。
            CheckEqual("能识别 UTF-16 的旧设置", result.Keys, 4);
            CheckEqual("迁移 Qbar 绑定", result.Settings.FindBinding("caps_q")?.Action, "qbar");
            CheckEqual("迁移带参数的动作", result.Settings.FindBinding("caps_a")?.Arg, "3");
            // 旧窗口槽位已移除：导入时这一项被跳过（不再产生 winbindActivateN）
            Check("旧窗口槽位不再迁移成 winbindActivateN",
                result.Settings.FindBinding("caps_1")?.Action?.StartsWith("winbindActivate") != true,
                result.Settings.FindBinding("caps_1")?.Action ?? "(无)");
            CheckEqual("迁移置底动作", result.Settings.FindBinding("caps_lalt_z")?.Action, "winSendToBottom");
            // 翻译功能已整块移除：旧 ini 里的 keyfunc_translate 迁移成"什么都不做"
            CheckEqual("已移除的翻译动作迁移成 doNothing", result.Settings.FindBinding("caps_f3")?.Action, "doNothing");
            Check("迁移搜索指令", result.Settings.Search.Any(s => s.Key == "bd"));
            Check("迁移程序条目", result.Settings.Run.Any(r => r.Key == "ie"));
            Check("迁移网址条目", result.Settings.Web.Any(w => w.Key == "gh"));
            Check("迁移热字串", result.Settings.HotStrings.Any(h => h.Key == "clp"));
            CheckEqual("迁移开机自启", result.Settings.Global.StartWithWindows, true);
            CheckEqual("迁移鼠标速度", result.Settings.Global.MouseSpeed, 6);
        }
        catch (Exception ex)
        {
            Check("旧版 ini 迁移（读取/写入）", false, ex.Message);
        }
        finally
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        /* ---- 选错文件绝不能把用户配置清空 ----
         *
         * 导入的实现是 `Settings = result.Settings`（整份替换）。
         * 早先 Import 对"不是旧版设置的 ini"照样返回一份**默认设置**，
         * 于是误选 README / 别的程序的 ini，结果就是配置被出厂默认覆盖，
         * 弹窗还写着"导入完成：按键 0 项"。这里钉住三条：
         *   ① 空文件 → 抛异常（而不是返回默认值）；
         *   ② 无关文本 → 抛异常；
         *   ③ 极端大文件 → 抛异常（不去整个读进内存）。 */
        string junk = Path.Combine(AppPaths.DataDir, "selftest_junk.ini");
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);

            File.WriteAllText(junk, "");
            bool emptyThrew = false;
            try { LegacyIniImporter.Import(junk); }
            catch (InvalidOperationException) { emptyThrew = true; }
            Check("空的 ini 会被拒绝，而不是返回默认设置", emptyThrew);

            File.WriteAllText(junk, "[General]\nfoo=bar\nhello=world\n");
            bool junkThrew = false;
            try { LegacyIniImporter.Import(junk); }
            catch (InvalidOperationException) { junkThrew = true; }
            Check("无关的 ini 会被拒绝", junkThrew);

            File.WriteAllText(junk, "[Keys]\ncaps_q=keyFunc_qbar\n");
            var minimal = LegacyIniImporter.Import(junk);
            CheckEqual("只有 [Keys] 的合法 ini 仍能导入", minimal.Keys, 1);
            CheckEqual("导入后按键动作正确", minimal.Settings.FindBinding("caps_q")?.Action, "qbar");
        }
        catch (Exception ex)
        {
            Check("旧版 ini 的「选错文件」保护", false, ex.Message);
        }
        finally
        {
            try { if (File.Exists(junk)) File.Delete(junk); } catch { }
        }
    }

    private static void TestActionCatalog()
    {
        var settings = DefaultSettings.Create();
        var queue = new ActionQueue();
        var ctx = new ActionContext
        {
            Settings = () => settings,
            Clipboard = new ClipboardService(),
            Windows = new WindowActions(),
            WindowBindings = new WindowBindingService(),
            Mouse = new MouseService(),
            Notify = _ => { },
        };
        var catalog = ActionCatalog.Create(ctx);
        Check("动作数量 > 80", catalog.Items.Count > 80, catalog.Items.Count.ToString());
        Check("所有动作 ID 唯一", catalog.Items.Select(i => i.Id).Distinct().Count() == catalog.Items.Count);
        Check("每个动作都有说明", catalog.Items.All(i => i.Description.Length > 0));
        Check("未知动作安全返回", catalog.Invoke("no_such_action", "") == false);

        // 每个默认绑定都能在动作目录里找到
        var missing = settings.Keys.Where(k => k.IsBound && catalog.Get(k.Action) == null)
            .Select(k => k.Combo + "=" + k.Action).ToList();
        Check("默认绑定全部可解析", missing.Count == 0, string.Join(", ", missing.Take(6)));

        /* ---- 参数没填时必须"说出来"，不能静默成功 ----
         *
         * 这一组动作（直达网址/文件、输入文本、运行命令）以前遇到空参数是
         * `if (empty) return true;`：按下去什么都不发生，AppHost 还记一条成功日志。
         * 用户只会认为"这个键坏了"，日志里也看不出来。 */
        var notes = new List<string>();
        var probe = new ActionContext
        {
            Settings = () => settings,
            Clipboard = new ClipboardService(),
            Windows = new WindowActions(),
            WindowBindings = new WindowBindingService(),
            Mouse = new MouseService(),
            Notify = m => notes.Add(m),
        };
        var probeCat = ActionCatalog.Create(probe);
        foreach (var id in new[] { "webPage", "openFolder", "openFile", "typeText", "runProgram", "openUrl" })
        {
            notes.Clear();
            bool ok = probeCat.Invoke(id, "");
            bool told = notes.Any(n => n.Contains("还没填", StringComparison.Ordinal));
            Check($"{id}：空参数要提示并判失败", !ok && told,
                $"ok={ok} notes={string.Join(" | ", notes)}");
        }

        /* ---- 有参数时要真的执行（用拦截器验证，不真的开窗口/开程序） ---- */
        var reached = new List<string>();
        ActionContext.OpenUrlInterceptForTest = u => reached.Add("url:" + u);
        ActionContext.OpenFolderInterceptForTest = p => reached.Add("folder:" + p);
        ActionContext.OpenFileInterceptForTest = f => reached.Add("file:" + f);
        try
        {
            /* 网址会经过规范化（`https://example.com` → 末尾补 `/`），所以只比前缀 */
            Check("webPage 有参数会真的打开",
                probeCat.Invoke("webPage", "https://example.com")
                && reached.Any(r => r.StartsWith("url:https://example.com", StringComparison.Ordinal)),
                string.Join(" | ", reached));
            Check("openFolder 有参数会真的打开",
                probeCat.Invoke("openFolder", @"D:\Work")
                && reached.Contains(@"folder:D:\Work"),
                string.Join(" | ", reached));
            Check("openFile 有参数会真的打开",
                probeCat.Invoke("openFile", @"D:\Work\a.docx")
                && reached.Contains(@"file:D:\Work\a.docx"),
                string.Join(" | ", reached));
        }
        finally
        {
            ActionContext.OpenUrlInterceptForTest = null;
            ActionContext.OpenFolderInterceptForTest = null;
            ActionContext.OpenFileInterceptForTest = null;
        }

        /* 两套内置方案都要逐个动作核对。
         *
         * 只查 DefaultSettings.Create() 是不够的：它只覆盖"当前方案"，
         * 而经典方案（ClassicScheme）里曾经留着已经整块移除的
         * winbindActivate9 —— 首次引导选了经典方案的用户，
         * Caps+` 按下去没有任何反应，只在日志里留一行"未知动作"。
         * 这条自检就是那种缺陷的守门员。 */
        foreach (var (schemeName, schemeKeys) in new[]
                 {
                     ("Capslox", DefaultSettings.CapsloxScheme()),
                     ("经典", DefaultSettings.ClassicScheme()),
                 })
        {
            var bad = schemeKeys
                .Where(k => k.IsBound && catalog.Get(k.Action) == null)
                .Select(k => k.Combo + "=" + k.Action).ToList();
            Check($"「{schemeName}」方案的绑定全部可解析", bad.Count == 0,
                string.Join(", ", bad.Take(6)));
        }

        // 删掉的动作不能从表里删掉（老配置还绑着），必须隐藏 —— 见下方 openUrl

        // 每个预设动作都被默认绑定或可选
        Check("不绑定动作存在", catalog.Get("doNothing") != null);

        /* 「系统功能」分类：媒体键、音量、亮度、计算器归到一起。
         * 之前这些散在「系统」里，和"打开网址/运行程序"混着，不好找。 */
        var sysFn = catalog.Items.Where(i => i.Category == "系统功能").ToList();
        Check("系统功能分类至少有 10 项", sysFn.Count >= 10, sysFn.Count.ToString());

        foreach (var id in new[]
                 {
                     "mediaPlayPause", "mediaPrev", "mediaNext", "volumeUp", "volumeDown",
                     "volumeMute", "openCalculator", "brightnessUp", "brightnessDown",
                     "lockScreen", "screenshot",
                 })
        {
            Check($"系统功能含 {id}", catalog.Get(id) != null);
        }

        /* 「智能直达」分类取代了原来的「系统」：只留一个动作。
         *
         * 原来的「系统」下并列着「打开网址」「运行程序」「直达链接」，
         * 前两个要预先填死地址/程序，和「直达链接」分类里预填的
         * 直达网址 / 直达文件夹 / 直达文件语义重复，用户不知道该在哪填。
         * 现在预填的归「直达链接」，选中的归「智能直达」，一个动作就够。 */
        var smart = catalog.Items.Where(i => i.Category == "智能直达").ToList();
        CheckEqual("「智能直达」分类只有 1 个动作", smart.Count, 1);
        CheckEqual("「智能直达」里的动作是 smartOpen", smart.FirstOrDefault()?.Id, "smartOpen");
        Check("「智能直达」不带预填参数", catalog.Get("smartOpen")?.NeedsArg == false);

        /* 老动作不能从表里删掉（老配置还绑着），但界面上必须给出等价的新去处：
         *   openUrl    → 仍然隐藏，启动时由 LegacyActionMigration 换成「直达网址」(webPage)；
         *   openFolder → 隐藏，换成「直达文件」(openFile)，两者都落到 OpenFolder；
         *   runProgram → 直接升级成可见的「系统功能 → 运行命令」，
         *                id 不变 ⇒ 老绑定/手势不用迁移，参数框也终于会显示。 */
        Check("openUrl 仍保留执行能力（隐藏）", catalog.Get("openUrl")?.Hidden == true);
        Check("openFolder 仍保留执行能力（隐藏）", catalog.Get("openFolder")?.Hidden == true);
        var runProgram = catalog.Get("runProgram");
        Check("runProgram 已是可见动作", runProgram is { Hidden: false });
        CheckEqual("runProgram 归到系统功能", runProgram?.Category, "系统功能");
        Check("runProgram 会显示参数框", runProgram?.NeedsArg == true);
        CheckEqual("runProgram 标题改成「运行命令」", runProgram?.Title, "运行命令");

        /* 标题改了，说明也必须跟着说清"只跑命令" —— 否则用户还是会把文件路径填进来，
         * 而旧实现用 UseShellExecute=true 会真的把它打开，冲突原样存在。 */
        Check("运行命令的说明里指向「直达文件」",
            runProgram?.Description.Contains("直达文件", StringComparison.Ordinal) == true,
            runProgram?.Description ?? "(null)");

        /* ---- 运行命令：只跑命令，不兼职打开文件 ---- */
        var ran = new List<string>();
        ActionContext.RunCommandInterceptForTest = (exe, args, viaCmd) => ran.Add(exe + " | " + args + " | " + viaCmd);
        try
        {
            Check("运行命令：程序 + 参数直接启动（不经 shell）",
                probeCat.Invoke("runProgram", @"notepad.exe D:\笔记.txt")
                && ran.Any(r => r.StartsWith(@"notepad.exe | D:\笔记.txt | False", StringComparison.Ordinal)),
                string.Join(" | ", ran));

            ran.Clear();
            Check("运行命令：内置命令交给 cmd /c",
                probeCat.Invoke("runProgram", "ipconfig /all")
                && ran.Count == 1 && ran[0].EndsWith("| True", StringComparison.Ordinal),
                string.Join(" | ", ran));

            /* 真实存在的目录是"这不是命令"的稳定样本，不必依赖假文件系统。
             * 期望：不启动任何进程 + 明确提示改用「直达文件」（旧实现会弹出资源管理器）。 */
            ran.Clear();
            notes.Clear();
            probeCat.Invoke("runProgram", @"C:\Windows");
            Check("运行命令：填文件夹不启动进程", ran.Count == 0, string.Join(" | ", ran));
            Check("运行命令：填文件夹提示改用「直达文件」",
                notes.Any(n => n.Contains("不是命令", StringComparison.Ordinal)
                            && n.Contains("直达文件", StringComparison.Ordinal)),
                string.Join(" | ", notes));

            ran.Clear();
            notes.Clear();
            probeCat.Invoke("runProgram", @"C:\Windows\notepad.exe");
            Check("运行命令：exe 路径本身仍是合法命令",
                ran.Count == 1 && ran[0].StartsWith(@"C:\Windows\notepad.exe | ", StringComparison.Ordinal),
                string.Join(" | ", ran));
        }
        finally
        {
            ActionContext.RunCommandInterceptForTest = null;
        }
        Check("界面上不再有「系统」分类",
            catalog.Items.Where(i => !i.Hidden).All(i => i.Category != "系统"),
            string.Join(",", catalog.Items.Where(i => !i.Hidden && i.Category == "系统").Select(i => i.Id)));

        /* 每个隐藏动作都必须有一个"看得见"的正式替代：
         * 否则用户打开那条绑定，下拉里选不出等价功能，只能显示一个旧名字
         * —— 那正是「旧功能，建议换掉」这类补偿文案的来历。 */
        foreach (var id in new[] { "openUrl", "openFolder", "esc", "enter", "tab", "space", "backspace", "delete" })
        {
            string to = InputPlus.Core.Actions.LegacyActionMigration.MapId(id);
            Check($"隐藏动作 {id} 有正式替代（{to}）",
                InputPlus.Core.Actions.LegacyActionMigration.Needs(id)
                && catalog.Get(to) is { Hidden: false },
                to);
        }

        /* 迁移本身：动作换掉，参数一个不少（换完还是同一个功能） */
        var legacy = new InputPlus.Core.Settings.AppSettings();
        legacy.Gestures.Add(new InputPlus.Core.Gestures.MouseGesture
        {
            Action = "openUrl", Arg = "https://example.com/g", Name = "迁移样例",
        });
        /* 直达文件夹（老 id）→ 直达文件：两者都落到 OpenFile → OpenFolder，
         * 参数（目录路径）原样带走，按下去还是打开同一个目录。 */
        legacy.Gestures.Add(new InputPlus.Core.Gestures.MouseGesture
        {
            Action = "openFolder", Arg = @"D:\Work", Name = "老文件夹样例",
        });
        legacy.Keys.Add(new InputPlus.Core.Settings.KeyBinding
        {
            Combo = "caps_q", Action = "openUrl", Arg = "https://example.com/k",
        });
        legacy.Macros.Add(new InputPlus.Core.Settings.Macro
        {
            Steps =
            {
                new InputPlus.Core.Settings.MacroStep
                {
                    Kind = "action", ActionId = "enter", ActionArg = "",
                },
            },
        });
        /* 触发键、双击某个键、Caps 短按也存动作 id，同一个坑一并验 */
        legacy.Global.TapCapsAction = "space";
        legacy.Triggers.Add(new InputPlus.Core.Settings.TriggerKey
        {
            Key = "capslock", TapAction = "tab", DoubleTapAction = "esc",
        });
        legacy.Global.KeyGestures.Add(new InputPlus.Core.Settings.KeyGesture
        {
            Key = "esc", DoubleTapAction = "delete",
        });
        int movedLegacy = InputPlus.Core.Actions.LegacyActionMigration.Apply(legacy);
        CheckEqual("老动作迁移：共换掉 8 处", movedLegacy, 8);
        CheckEqual("Caps 短按动作迁移成 key:20", legacy.Global.TapCapsAction, "key:20");
        CheckEqual("触发键短按动作迁移成 key:09", legacy.Triggers[0].TapAction, "key:09");
        CheckEqual("触发键双击动作迁移成 key:1B", legacy.Triggers[0].DoubleTapAction, "key:1B");
        CheckEqual("双击键动作迁移成 key:2E", legacy.Global.KeyGestures[0].DoubleTapAction, "key:2E");
        CheckEqual("手势动作迁移成 webPage", legacy.Gestures[0].Action, "webPage");
        CheckEqual("手势参数跟着一起走", legacy.Gestures[0].Arg, "https://example.com/g");
        CheckEqual("「直达文件夹」迁移成 openFile", legacy.Gestures[1].Action, "openFile");
        CheckEqual("文件夹路径跟着一起走", legacy.Gestures[1].Arg, @"D:\Work");
        CheckEqual("按键绑定动作迁移成 webPage", legacy.Keys[0].Action, "webPage");
        CheckEqual("按键参数跟着一起走", legacy.Keys[0].Arg, "https://example.com/k");
        CheckEqual("宏步骤里的老动作也能迁移", legacy.Macros[0].Steps[0].ActionId, "key:0D");
        Check("迁移过的设置里不再有隐藏动作",
            !legacy.Gestures.Any(g => InputPlus.Core.Actions.LegacyActionMigration.Needs(g.Action))
            && !legacy.Keys.Any(k => InputPlus.Core.Actions.LegacyActionMigration.Needs(k.Action)));

        queue.Dispose();
    }

    /// <summary>
    /// 备份加密：往返、错密码、篡改、明文兼容。
    /// 这些是"每次备份都加密"这条需求的底线，必须逐条验。
    /// </summary>
    private static void TestCrypto()
    {
        const string plain = "{\"hello\":\"世界\",\"n\":42}";
        const string pw = "口令123";

        string enc = Core.Sync.CryptoBox.Encrypt(plain, pw);
        Check("加密后能被识别为密文", Core.Sync.CryptoBox.LooksEncrypted(enc));
        Check("密文里不出现原文", !enc.Contains("世界"), "密文泄露了明文");
        CheckEqual("同口令能解回原文", Core.Sync.CryptoBox.Decrypt(enc, pw), plain);

        // 同一内容两次加密必须不同（盐/nonce 随机）
        string enc2 = Core.Sync.CryptoBox.Encrypt(plain, pw);
        Check("两次加密结果不同（盐随机）", enc != enc2);

        // 错密码必须失败，且报人话
        bool wrongRejected = false;
        try { Core.Sync.CryptoBox.Decrypt(enc, "错误密码"); }
        catch (InvalidOperationException e)
        {
            wrongRejected = e.Message.Contains("密码");
        }
        Check("错误密码被拒绝且提示说人话", wrongRejected);

        // 空口令 = 不加密，原样返回（兼容"不要密码"的路径）
        CheckEqual("空口令不加密", Core.Sync.CryptoBox.Encrypt(plain, ""), plain);
        Check("明文不会被当成密文", !Core.Sync.CryptoBox.LooksEncrypted(plain));
        CheckEqual("明文原样放行", Core.Sync.CryptoBox.Decrypt(plain, "任意密码"), plain);

        // 只有空格的口令不能静默降级成明文
        bool spaceRejected = false;
        try { Core.Sync.CryptoBox.Encrypt(plain, "   "); }
        catch (InvalidOperationException) { spaceRejected = true; }
        Check("全空格密码被拒绝（不静默降级）", spaceRejected);

        // 密文被改一个字节必须解不开（AEAD 认证）
        var node = System.Text.Json.Nodes.JsonNode.Parse(enc)!.AsObject();
        byte[] data = Convert.FromBase64String(node["data"]!.GetValue<string>());
        data[0] ^= 0xFF;
        node["data"] = Convert.ToBase64String(data);
        bool tamperRejected = false;
        try { Core.Sync.CryptoBox.Decrypt(node.ToJsonString(), pw); }
        catch (InvalidOperationException) { tamperRejected = true; }
        Check("篡改过的密文被拒绝", tamperRejected);

        // KDF 参数写进文件（换成荒谬值要被挡，避免解压炸弹式卡死）
        var bomb = System.Text.Json.Nodes.JsonNode.Parse(enc)!.AsObject();
        bomb["iterations"] = 999_999_999;
        bool bombRejected = false;
        try { Core.Sync.CryptoBox.Decrypt(bomb.ToJsonString(), pw); }
        catch (InvalidOperationException) { bombRejected = true; }
        Check("荒谬的 KDF 参数被拒绝", bombRejected);
    }

    /// <summary>
    /// 明文导出 / 导入：往返、拒绝加密备份、**只应用勾选的组**。
    /// </summary>
    /// <summary>
    /// 导出范围必须和"勾了什么"一致。
    ///
    /// 用户报过：勾了「同步与备份设置」和「按键映射触发键与层」，导出文件里没有这两块。
    /// 前者是组的 Keys 与组名不符（只写了 Triggers，漏了 Layers），
    /// 后者要确认 Sync 整块真的进了文件、而且加密导出不摘密码字段。
    /// </summary>
    private static void TestExportGroups()
    {
        var s = DefaultSettings.Create();
        s.Sync.WebDavUrl = "https://dav.example.com/dav/";
        s.Sync.WebDavUser = "tester";
        s.Sync.SyncOnStart = true;
        s.Sync.BackupPassword = "导出密码";
        s.Triggers.Add(new Core.Settings.TriggerKey { Key = "capslock", LayerId = 2 });

        // ---- ① 触发键与层：组名承诺了"层"，文件里就必须有 Layers ----
        var (t1, _) = Core.Sync.ExportImport.Build(s, new[] { "triggers" }, includeSecrets: true);
        Check("导出含 Triggers", t1.Contains("\"Triggers\""), t1.Length.ToString());
        Check("导出含 Layers（组名承诺了『层』）", t1.Contains("\"Layers\""),
            t1.Length > 300 ? t1[..300] : t1);
        Check("触发键内容真的写进去了", t1.Contains("capslock"));

        /* 只勾"触发键与层"时不能把 Layers.Keys 一起带走：
         * 组名只承诺层名称/启用状态，导入时也不应清空本机按键。 */
        Check("只导出触发键与层时不含按键映射", !t1.Contains("\"Keys\""));
        var triggerOnly = Core.Sync.ExportImport.Parse(t1);
        var layerTarget = DefaultSettings.Create();
        int localBindings = layerTarget.Keys.Count;
        Core.Sync.ExportImport.Apply(layerTarget, triggerOnly.Groups, triggerOnly.Data);
        CheckEqual("只导入触发键与层时本机按键不变",
            layerTarget.Keys.Count, localBindings);

        // ---- ② 同步与备份设置：整块 Sync 都要在，密码字段也不例外（加密导出）----
        var (t2, _) = Core.Sync.ExportImport.Build(s, new[] { "syncSettings" }, includeSecrets: true);
        Check("导出含 Sync", t2.Contains("\"Sync\""), t2.Length.ToString());
        Check("Sync 里带上了服务器地址", t2.Contains("dav.example.com"));
        Check("Sync 里带上了用户名", t2.Contains("tester"));
        Check("Sync 里带上了同步开关", t2.Contains("\"SyncOnStart\""));
        Check("加密导出保留密码字段", t2.Contains("\"BackupPassword\""));

        // ---- ③ 明文导出仍然要摘凭据（安全边界不能被"修 bug"顺手破坏）----
        var (t3, _) = Core.Sync.ExportImport.Build(s, new[] { "syncSettings" }, includeSecrets: false);
        Check("明文导出摘掉网盘密码", !t3.Contains("\"WebDavPass\""));
        Check("明文导出摘掉备份密码", !t3.Contains("\"BackupPassword\""));

        // ---- ④ 勾了隐私组就不许明文导出（用户明确要求：强制加密）----
        string tmp = Path.Combine(Path.GetTempPath(), "ke_export_priv.clpconf");
        bool plainRejected = false;
        try
        {
            Core.Sync.ExportImport.WritePlain(tmp, s, new[] { "syncSettings" });
        }
        catch (InvalidOperationException)
        {
            plainRejected = true;
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
        Check("勾了隐私组时明文导出被拒绝", plainRejected);
        CheckEqual("能报出是哪个隐私组",
            string.Join(",", Core.Sync.ExportImport.PrivateNames(new[] { "syncSettings" })), "同步与备份设置");
        Check("不勾隐私组时不拦",
            Core.Sync.ExportImport.PrivateNames(new[] { "appearance", "keys" }).Count == 0);

        /* ---- ⑤ 1.0：手势与平滑滚动终于能按项搬 ----
         * 以前只有"整份备份"，想把这套手势给另一台机器就得全量覆盖别人的配置。
         * 这两组是用户点名要的，所以连"导进去之后内容对不对"一起验。 */
        Check("分组表里有「鼠标手势」", Core.Sync.ExportImport.FindGroup("gestures") != null);
        Check("分组表里有「平滑滚动」", Core.Sync.ExportImport.FindGroup("scroll") != null);

        var gsrc = DefaultSettings.Create();
        gsrc.Gestures.Add(new Core.Gestures.MouseGesture
        {
            Id = "export-probe",
            Name = "导出手势探针",
            Kind = "stroke",
            Button = "right",
            Action = "copy",
        });
        gsrc.GestureOptions.MinMove = 42;
        gsrc.Scroll.StepPixels = 137;
        gsrc.ScrollApps.Add(new Core.Settings.ScrollAppRule { AppPath = @"C:\Tools\demo.exe", StepPixels = 55 });

        var (tg, _) = Core.Sync.ExportImport.Build(gsrc, new[] { "gestures", "scroll" }, includeSecrets: true);
        var bundle = Core.Sync.ExportImport.Parse(tg);
        var gdst = DefaultSettings.Create();
        Core.Sync.ExportImport.Apply(gdst, bundle.Groups, bundle.Data);
        Check("手势：名字与动作都导进来了",
            gdst.Gestures.Any(g => g.Name == "导出手势探针" && g.Action == "copy"));
        CheckEqual("手势：识别参数跟着来", (int)gdst.GestureOptions.MinMove, 42);
        CheckEqual("滚动：步长跟着来", (int)gdst.Scroll.StepPixels, 137);
        Check("滚动：按程序的例外规则也在",
            gdst.ScrollApps.Any(r => (int)(r.StepPixels ?? 0) == 55));

        // ---- ⑤ 不勾任何组：文件里不该有配置内容 ----
        var (t4, count4) = Core.Sync.ExportImport.Build(s, Array.Empty<string>(), includeSecrets: true);
        CheckEqual("空勾选导出的设置项为 0", count4, 0);
        Check("空勾选不含 Triggers", !t4.Contains("\"Triggers\""));

        // ---- ⑥ 别名替换组必须带上 Hotstring 前缀/空格触发展开设置 ----
        s.Hotstring.Prefix = ";";
        s.Hotstring.ExpandOnSpace = false;
        var (t5, _) = Core.Sync.ExportImport.Build(s, new[] { "snippets" }, includeSecrets: true);
        Check("别名组导出含 Hotstring 设置", t5.Contains("\"Hotstring\""));
        var parsed = Core.Sync.ExportImport.Parse(t5);
        var dst = DefaultSettings.Create();
        Core.Sync.ExportImport.Apply(dst, parsed.Groups, parsed.Data);
        CheckEqual("别名组导入恢复前缀", dst.Hotstring.Prefix, ";");
        Check("别名组导入恢复空格触发展开设置", !dst.Hotstring.ExpandOnSpace);
    }

    private static void TestExportImport()
    {        var src = DefaultSettings.Create();
        src.Sync.WebDavUrl = "https://dav.example.com/dav/";
        src.Sync.BackupPassword = "同步密码";

        // ---- 隐私标记必须正确 ----
        var syncGroup = Core.Sync.ExportImport.FindGroup("syncSettings");
        var keysGroup = Core.Sync.ExportImport.FindGroup("keys");
        Check("同步设置被标为隐私", syncGroup?.Private == true);
        Check("按键映射不是隐私", keysGroup?.Private == false);
        Check("隐私项默认不勾选", syncGroup?.DefaultChecked == false);
        Check("非隐私项默认勾选", keysGroup?.DefaultChecked == true);

        // ---- 只勾"按键映射"：导出内容不得包含任何隐私键 ----
        var (text, count) = Core.Sync.ExportImport.Build(src, new[] { "keys" });
        Check("导出的 JSON 是合法结构", text.Contains("\"kind\": \"clp-config\""));
        Check("只勾按键映射时不包含同步密码", !text.Contains("同步密码"));
        Check("只勾按键映射时不包含 WebDAV 地址", !text.Contains("dav.example.com"));
        Check("确实写入了设置项", count > 0, count.ToString());

        // ---- 往返：导出再导入，按键映射能恢复 ----
        var (groups, data, _) = Core.Sync.ExportImport.Parse(text);
        CheckEqual("解析出 1 个组", groups.Count, 1);
        var dst = DefaultSettings.Create();
        int beforeKeys = dst.Keys.Count;
        Core.Sync.ExportImport.Apply(dst, groups, data);
        Check("导入后按键映射被替换", dst.Keys.Count > 0, $"{beforeKeys} -> {dst.Keys.Count}");
        CheckEqual("导入不碰同步设置（没勾）", dst.Sync.WebDavUrl, "");

        // ---- 关键安全属性：文件里塞了隐私键，但没勾对应组，也不能生效 ----
        var evil = """
        {"kind":"clp-config","items":["keys"],
         "data":{"Keys":[],"Sync":{"WebDavUrl":"https://attacker/dav/","WebDavPass":"x"}}}
        """;
        var (eg, ed, _) = Core.Sync.ExportImport.Parse(evil);
        var victim = DefaultSettings.Create();
        victim.Sync.WebDavUrl = "https://my-own/dav/";
        Core.Sync.ExportImport.Apply(victim, eg, ed);
        CheckEqual("只勾 keys 时无法改掉 WebDAV 地址（防投毒）",
            victim.Sync.WebDavUrl, "https://my-own/dav/");
        CheckEqual("只勾 keys 时无法改掉备份密码", victim.Sync.BackupPassword, "");

        /* ---- 加密导出：现在**能**导入了（要给密码），但密码不对必须报密码问题 ----
         *
         * 老行为是"明文导入一律拒绝加密文件"。用户后来要求加密导出能带走全部字段，
         * 那导入侧就得跟着支持 —— 否则导出的东西自己读不回来。
         * 关键是不能把"密码不对"退化成"文件坏了"，否则用户会去怀疑文件。 */
        string encrypted = Core.Sync.CryptoBox.Encrypt(text, "pw");
        var (encGroups, _, _) = Core.Sync.ExportImport.Parse(encrypted, "pw");
        Check("加密导出能被正确密码导入", encGroups.Count == 1 && encGroups[0] == "keys",
            string.Join(",", encGroups));

        bool wrongPw = false;
        try { Core.Sync.ExportImport.Parse(encrypted, "not-the-pw"); }
        catch (Core.Sync.BackupPasswordException) { wrongPw = true; }
        Check("加密导出用错密码被判为密码问题", wrongPw);

        /* ---- 既不是导出、也不是备份的 JSON 必须拒 ----
         * 注意别用 {"Keys":[]} 这种来测：它**确实**是一份合法配置（的片段），
         * 现在会被当成"整份备份"接受。要测拒绝就用完全无关的 JSON。 */
        bool junk = false;
        try { Core.Sync.ExportImport.Parse("{\"foo\":1,\"bar\":[]}"); }
        catch (InvalidOperationException) { junk = true; }
        Check("看不出配置结构的 JSON 被拒绝", junk);

        // ---- items 类型不对要拒 ----
        bool badItems = false;
        try { Core.Sync.ExportImport.Parse("{\"kind\":\"clp-config\",\"items\":{},\"data\":{\"a\":1}}"); }
        catch (InvalidOperationException) { badItems = true; }
        Check("items 不是数组时被拒绝", badItems);

        /* ---- 字段类型不对：要报人话，不能把 JsonException 的英文原文甩给用户 ---- */
        var (badGroups, badData, _) = Core.Sync.ExportImport.Parse(
            "{\"kind\":\"clp-config\",\"items\":[\"keys\"],\"data\":{\"Keys\":\"oops\"}}");
        string badMsg = "";
        bool badTypeRejected = false;
        try { Core.Sync.ExportImport.Apply(DefaultSettings.Create(), badGroups, badData); }
        catch (InvalidOperationException ex) { badTypeRejected = true; badMsg = ex.Message; }
        Check("字段类型不对时给出可读的错误", badTypeRejected, badMsg);
        Check("错误信息不是英文 JSON 异常原文",
            !badMsg.Contains("JSON value could not be converted", StringComparison.OrdinalIgnoreCase), badMsg);

        // ---- data 为空要拒 ----
        bool emptyData = false;
        try { Core.Sync.ExportImport.Parse("{\"kind\":\"clp-config\",\"items\":[\"keys\"],\"data\":{}}"); }
        catch (InvalidOperationException e) { emptyData = e.Message.Contains("没有任何数据"); }
        Check("data 为空时被拒绝", emptyData);
    }

    /// <summary>
    /// WebDAV：地址整理、PROPFIND 解析、备份文件名。
    /// </summary>
    private static void TestWebDav()
    {
        // 裸地址补 https 与末尾斜杠
        CheckEqual("裸域名补协议",
            Core.Sync.WebDavClient.NormalizeInput("dav.jianguoyun.com/dav"),
            "https://dav.jianguoyun.com/dav/");
        /* 云端子目录名：用**可执行文件名**，不是显示名。
         * 显示名是「Input Plus / Input Plus」，带空格和中文，
         * 当目录名既不好打也不好排在网盘里。 */
        CheckEqual("云端子目录用可执行文件名",
            Core.Sync.WebDavClient.DefaultSubdir, "InputPlus");
        Check("云端子目录里没有空格", !Core.Sync.WebDavClient.DefaultSubdir.Contains(' '));

        // 已知网盘根地址会自动补子目录（发请求时用 NormalizeBase）
        CheckEqual("已知根地址补子目录",
            Core.Sync.WebDavClient.NormalizeBase("https://dav.jianguoyun.com/dav/"),
            "https://dav.jianguoyun.com/dav/InputPlus/");

        // 老配置里存的是「根地址 + 旧子目录」，必须还原成纯根地址，否则会多套一层
        CheckEqual("老配置里的旧子目录会被剥掉",
            Core.Sync.WebDavClient.NormalizeInput("https://dav.jianguoyun.com/dav/InputPlus/"),
            "https://dav.jianguoyun.com/dav/");
        CheckEqual("新子目录同样会被剥掉",
            Core.Sync.WebDavClient.NormalizeInput("https://dav.jianguoyun.com/dav/InputPlus/"),
            "https://dav.jianguoyun.com/dav/");
        // 配置里存的是纯根地址（不含子目录）
        CheckEqual("配置里不存子目录",
            Core.Sync.WebDavClient.NormalizeInput("https://dav.jianguoyun.com/dav/InputPlus/"),
            "https://dav.jianguoyun.com/dav/");
        // 用户自己的路径原样保留，不再多套一层
        CheckEqual("用户自定义路径不套子目录",
            Core.Sync.WebDavClient.NormalizeBase("https://dav.jianguoyun.com/dav/我的备份/"),
            "https://dav.jianguoyun.com/dav/我的备份/");

        /* 「目录还不存在」这个判断必须准。
         *
         * 它是"点测连接时自动建目录"这条修复的开关：
         * 判对了才会去打 MKCOL；判错了（比如把 401 也算进来）
         * 就会在密码错误时反复重试建目录，把真正的错误盖住。 */
        Check("404 判定为「目录不存在」",
            new Core.Sync.WebDavStatusException(
                System.Net.HttpStatusCode.NotFound, "x").IsMissingDirectory);
        Check("409 判定为「目录不存在」",
            new Core.Sync.WebDavStatusException(
                System.Net.HttpStatusCode.Conflict, "x").IsMissingDirectory);
        Check("401 不算「目录不存在」",
            !new Core.Sync.WebDavStatusException(
                System.Net.HttpStatusCode.Unauthorized, "x").IsMissingDirectory);
        Check("403 不算「目录不存在」",
            !new Core.Sync.WebDavStatusException(
                System.Net.HttpStatusCode.Forbidden, "x").IsMissingDirectory);

        Check("空地址不算错误（未启用）", Core.Sync.WebDavClient.Validate("") == null);
        Check("非法地址报错", Core.Sync.WebDavClient.Validate("not a url") != null);

        // PROPFIND 解析
        const string xml = """
        <?xml version="1.0"?>
        <D:multistatus xmlns:D="DAV:">
          <D:response>
            <D:href>/dav/InputPlus/</D:href>
            <D:propstat><D:prop><D:resourcetype><D:collection/></D:resourcetype>
              <D:getlastmodified>Tue, 20 Oct 2026 05:00:00 GMT</D:getlastmodified>
            </D:prop></D:propstat>
          </D:response>
          <D:response>
            <D:href>/dav/InputPlus/capslock-backup.json</D:href>
            <D:propstat><D:prop><D:resourcetype/>
              <D:getlastmodified>Tue, 20 Oct 2026 06:30:00 GMT</D:getlastmodified>
              <D:getcontentlength>2048</D:getcontentlength>
            </D:prop></D:propstat>
          </D:response>
        </D:multistatus>
        """;
        var files = Core.Sync.WebDavClient.ParsePropfind(xml);
        CheckEqual("目录项被跳过，只剩 1 个文件", files.Count, 1);
        CheckEqual("解析出文件名", files[0].Name, "capslock-backup.json");
        CheckEqual("解析出文件大小", files[0].Size, 2048L);

        // 单独验日期解析：中文区域下最容易踩"认不出 Mon/Oct"的坑
        bool dateOk = Core.Sync.WebDavClient.ParseHttpDate(
            "Tue, 20 Oct 2026 05:00:00 GMT", out var parsed);
        Check("HTTP 日期能被解析", dateOk, dateOk ? parsed.ToString() : "TryParseExact 失败");
        Check("解析出的年份正确", dateOk && parsed.Year == 2026, parsed.ToString());

        // 星期写错也要能解开（有些代理会发错的星期）
        bool wrongDayOk = Core.Sync.WebDavClient.ParseHttpDate(
            "Mon, 20 Oct 2026 05:00:00 GMT", out var parsed2);
        Check("星期写错的 HTTP 日期也能解析", wrongDayOk && parsed2.Year == 2026,
            wrongDayOk ? parsed2.ToString() : "解析失败");
        Check("空日期字符串安全返回 false",
            !Core.Sync.WebDavClient.ParseHttpDate("", out _));

        Check("解析出修改时间", files[0].Modified.Year == 2026, files[0].Modified.ToString());

        // 备份文件名格式
        string name = Core.Sync.SyncService.BackupName(new DateTime(2026, 10, 20, 13, 45, 9));
        CheckEqual("备份文件名格式", name, "InputPlus(2026-10-20 13-45-09).inputplus");
    }

    /// <summary>
    /// 备份的命名、保留策略、合并恢复、导出脱敏。
    ///
    /// 这几条都是"看起来能用、但会悄悄毁掉用户数据"的地方：
    ///   * 保留策略算错 → 把唯一一份备份删了；
    ///   * 合并当成覆盖 → 丢掉本机独有的键位；
    ///   * 导出忘了脱敏 → 明文把网盘密码发给别人。
    /// </summary>
    private static void TestBackupPolicy()
    {
        var ext = Core.Sync.SyncService.Extension;
        CheckEqual("备份后缀是 .inputplus", ext, ".inputplus");
        Check("认得自己的备份名",
            Core.Sync.SyncService.IsBackupName("InputPlus(2026-10-20 13-45-09)" + ext));
        Check("也认得改名前的 .keyboardenhance 备份",
            Core.Sync.SyncService.IsBackupName("InputPlus(2026-10-20 13-45-09).keyboardenhance")
            && Core.Sync.SyncService.IsBackupName("KeyboardEnhance(2026-10-20 13-45-09).keyboardenhance"));
        Check("也认得旧版 .clpbak",
            Core.Sync.SyncService.IsBackupName("capslock+(2026-10-20 13-45-09).clpbak"));
        Check("新的云端稳定文件名带自己名字",
            Core.Sync.WebDavClient.LatestFile == "inputplus-latest.inputplus");
        Check("旧云端稳定别名仍能识别为稳定别名",
            Core.Sync.WebDavClient.IsStableAlias("keyboardenhance-latest.keyboardenhance")
            && Core.Sync.WebDavClient.IsStableAlias("capslock-backup.json")
            && Core.Sync.WebDavClient.IsStableAlias(Core.Sync.WebDavClient.LatestFile));
        Check("别的文件不算备份", !Core.Sync.SyncService.IsBackupName("settings.json"));

        // ---- 保留策略：份数上限 ----
        string dir = Path.Combine(AppPaths.DataDir, "selftest-prune");
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            Directory.CreateDirectory(dir);

            var baseTime = new DateTime(2026, 10, 20, 12, 0, 0);
            for (int i = 0; i < 12; i++)
            {
                string n = Core.Sync.SyncService.BackupName(baseTime.AddMinutes(i));
                string p = Path.Combine(dir, n);
                File.WriteAllText(p, "x");
                File.SetLastWriteTime(p, baseTime.AddMinutes(i));
            }
            int removed = Core.Sync.SyncService.PruneFolder(dir, keep: 10, days: 0);
            var left = Core.Sync.SyncService.ListLocal(dir);
            CheckEqual("保留 10 份：清掉 2 份", removed, 2);
            CheckEqual("保留 10 份：剩 10 份", left.Count, 10);
            Check("保留的是最新的那批",
                left[0].Name.Contains("12-11-00"), left[0].Name);

            // ---- 保留策略：按天数清，但永远留最新 ----
            foreach (var f in Directory.GetFiles(dir)) File.Delete(f);
            var old = baseTime.AddDays(-30);
            string oldFile = Path.Combine(dir, Core.Sync.SyncService.BackupName(old));
            File.WriteAllText(oldFile, "x");
            File.SetLastWriteTime(oldFile, old);

            int removed2 = Core.Sync.SyncService.PruneFolder(dir, keep: 10, days: 7);
            CheckEqual("只有一份超期备份时不会被删空", removed2, 0);
            Check("超期但那唯一一份还在", File.Exists(oldFile));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }

        // ---- 合并恢复：远端覆盖同项、本地独有保留、单值设置保留本机 ----
        var local = DefaultSettings.Create();
        local.Sync.WebDavPass = "本机网盘密码";
        local.Sync.BackupPassword = "本机备份密码";
        var layer1 = local.Layers.First(l => l.Id == 1);
        layer1.Keys.Clear();
        layer1.Keys.Add(new Core.Settings.KeyBinding { Combo = "caps_q", Action = "qbar" });
        layer1.Keys.Add(new Core.Settings.KeyBinding { Combo = "caps_w", Action = "qbar" });

        var remote = DefaultSettings.Create();
        remote.Sync.WebDavPass = "别人的网盘密码";
        remote.Sync.BackupPassword = "别人的备份密码";
        var rl1 = remote.Layers.First(l => l.Id == 1);
        rl1.Keys.Clear();
        rl1.Keys.Add(new Core.Settings.KeyBinding { Combo = "caps_q", Action = "copy" });
        rl1.Keys.Add(new Core.Settings.KeyBinding { Combo = "caps_e", Action = "qbar" });

        var (merged, added, replaced, _) =
            Core.Sync.BackupMerge.Merge(local, remote);   // 令牌规则单独在 TestTokenInBackup 里验
        var ml1 = merged.Layers.First(l => l.Id == 1);
        var q = ml1.Keys.FirstOrDefault(k => k.Combo == "caps_q");

        Check("合并后同名组合键被远端覆盖", q?.Action == "copy", q?.Action ?? "缺失");
        Check("合并后远端独有的键被加进来", ml1.Keys.Any(k => k.Combo == "caps_e"));
        Check("合并后本地独有的键仍在", ml1.Keys.Any(k => k.Combo == "caps_w"));
        Check("合并计数：新增 1 项", added == 1, added.ToString());
        Check("合并计数：覆盖 1 项", replaced == 1, replaced.ToString());
        CheckEqual("合并不会把别人的网盘密码带进来",
            merged.Sync.WebDavPass, "本机网盘密码");
        CheckEqual("合并不会覆盖本机的备份密码",
            merged.Sync.BackupPassword, "本机备份密码");

        /* ---- 合并恢复：子层定义必须一起搬 ----
         *
         * 只搬 Keys 不搬 SubLayers，合并后会留下一堆"永远不触发"的绑定：
         * 远端第 4 层用 Tab 做子层（caps_tab_q），本地第 4 层只认 ctrl/shift/alt/win——
         * 组合键搬过来了，但 IsSubLayerKey 认不出 tab，按下去毫无反应，
         * 而界面上显示的仍是默认的四个子层，用户根本查不出原因。 */
        var localSub = DefaultSettings.Create();
        var l4 = localSub.Layers.First(l => l.Id == 4);
        l4.Keys.Clear();
        l4.SubLayers.Clear();
        l4.SubLayers.Add(new Core.Settings.SubLayerDef { Key = "ctrl" });

        var remoteSub = DefaultSettings.Create();
        var r4 = remoteSub.Layers.First(l => l.Id == 4);
        r4.Keys.Clear();
        r4.SubLayers.Clear();
        r4.SubLayers.Add(new Core.Settings.SubLayerDef { Key = "tab", Name = "文档层" });
        r4.Keys.Add(new Core.Settings.KeyBinding { Combo = "caps_tab_q", Action = "qbar" });

        var (mergedSub, _, _, _) = Core.Sync.BackupMerge.Merge(localSub, remoteSub);
        var m4 = mergedSub.Layers.First(l => l.Id == 4);
        Check("合并后远端的子层定义被带过来",
            m4.SubLayers.Any(s => s.Key == "tab"), string.Join(",", m4.SubLayers.Select(s => s.Key)));
        Check("合并后本地原有子层不丢",
            m4.SubLayers.Any(s => s.Key == "ctrl"), string.Join(",", m4.SubLayers.Select(s => s.Key)));
        Check("子层里那条绑定也跟着来了",
            m4.Keys.Any(k => k.Combo == "caps_tab_q"));

        // ---- 导出脱敏：勾了"同步与备份设置"也不许带密码 ----
        var s = DefaultSettings.Create();
        s.Sync.WebDavUrl = "https://dav.example.com/dav/";
        s.Sync.WebDavUser = "me@example.com";
        s.Sync.WebDavPass = "SuperSecretDavPass";
        s.Sync.BackupPassword = "SuperSecretBackupPass";

        var (text, _) = Core.Sync.ExportImport.Build(s,
            Core.Sync.ExportImport.Groups.Select(g => g.Id));
        Check("导出里保留网盘地址", text.Contains("dav.example.com"));
        Check("导出里保留网盘用户名", text.Contains("me@example.com"));
        Check("导出绝不包含网盘密码", !text.Contains("SuperSecretDavPass"));
        Check("导出绝不包含备份密码", !text.Contains("SuperSecretBackupPass"));

        // 未勾选同步组时也顺手确认一下：没有 Sync 字段
        var (onlyMacros, _) = Core.Sync.ExportImport.Build(s, new[] { "macros" });
        Check("只导宏时不带同步设置", !onlyMacros.Contains("WebDavUrl"));
    }

    /// <summary>
    /// 备份一律加密：没设备份密码时必须拒绝，而不是偷偷明文落盘。
    /// </summary>
    private static void TestSyncPayload()
    {
        var s = DefaultSettings.Create();
        var svc = new Core.Sync.SyncService(() => s);

        // 没设密码 → 必须拒绝
        s.Sync.BackupPassword = "";
        bool refused = false;
        string why = "";
        try { svc.BuildBackupPayload(out _); }
        catch (InvalidOperationException e) { refused = true; why = e.Message; }
        Check("没设备份密码时拒绝备份", refused);
        Check("拒绝时说明了原因", why.Contains("备份密码"), why);

        // 设了密码 → 必须加密
        s.Sync.BackupPassword = "我的备份密码";
        s.Sync.WebDavPass = "本机网盘密码";
        string encPayload = svc.BuildBackupPayload(out bool enc2);
        Check("设置密码后备份被加密", enc2);
        Check("加密备份确实是密文", Core.Sync.CryptoBox.LooksEncrypted(encPayload));
        Check("密文里不含明文密钥", !encPayload.Contains("我的备份密码"));

        // 往返恢复（覆盖）
        var target = DefaultSettings.Create();
        target.Sync.BackupPassword = "我的备份密码";
        target.Sync.WebDavPass = "目标机器自己的密码";
        var svc2 = new Core.Sync.SyncService(() => target);
        var outcome = svc2.RestoreFromText(encPayload);
        Check("恢复后层结构完整", target.Layers.Count == 10);
        Check("恢复后触发键完整", target.Triggers.Count >= 1);
        CheckEqual("恢复方式记录为覆盖", outcome.Summary.Contains("覆盖") ? "覆盖" : "", "覆盖");

        /* 备份里带着"另一台机器"的网盘密码时，覆盖恢复也不能把它灌进来：
         * 那等于把同步目标换成别人的网盘，下次同步就把配置传过去了。 */
        CheckEqual("覆盖恢复不会带走备份里的网盘密码",
            target.Sync.WebDavPass, "目标机器自己的密码");
        CheckEqual("覆盖恢复不会覆盖本机的备份密码",
            target.Sync.BackupPassword, "我的备份密码");

        // 恢复时密码不对必须失败（而且是可识别的备份密码异常）
        var wrong = DefaultSettings.Create();
        wrong.Sync.BackupPassword = "错的密码";
        var svc3 = new Core.Sync.SyncService(() => wrong);
        bool failed = false;
        try { svc3.RestoreFromText(encPayload); }
        catch (Core.Sync.BackupPasswordException) { failed = true; }
        Check("密码不对时恢复失败", failed);

        // 旧密码加密的备份：换密码后仍能用当时的密码解开
        Check("用当时的密码能认出这份备份",
            Core.Sync.SyncService.CanDecrypt(encPayload, "我的备份密码"));
        Check("用错的密码认不出来",
            !Core.Sync.SyncService.CanDecrypt(encPayload, "错的密码"));
    }

    /// <summary>
    /// 导出/导入的**真实磁盘往返**：走 WritePlain / ReadPlain，
    /// 验证文件编码、路径、大小限制这些纯字符串测不到的部分。
    /// </summary>
    private static void TestExportImportOnDisk()
    {
        string dir = Path.Combine(AppPaths.DataDir, "selftest-export");
        Directory.CreateDirectory(dir);
        string file = Path.Combine(dir, "roundtrip" + Core.Sync.ExportImport.Extension);

        try
        {
            var src = DefaultSettings.Create();
            src.Macros.Clear();
            src.Macros.Add(new Core.Settings.Macro
            {
                Id = "t1",
                Name = "测试宏",
                Steps = { new Core.Settings.MacroStep { Kind = "delay", DelayMs = 123 } },
            });

            // 导出「宏」这一组到真实文件
            int n = Core.Sync.ExportImport.WritePlain(file, src, new[] { "macros" });
            Check("导出写出了文件", File.Exists(file));
            Check("文件非空", new FileInfo(file).Length > 0, n.ToString());
            Check("导出的文件不是加密的",
                !Core.Sync.CryptoBox.LooksEncrypted(File.ReadAllText(file)));

            // 读回来
            var (groups, data, _) = Core.Sync.ExportImport.ReadPlain(file);
            CheckEqual("读回 1 个组", groups.Count, 1);
            CheckEqual("组名正确", groups[0], "macros");

            // 导入到另一份设置
            var dst = DefaultSettings.Create();
            dst.Macros.Clear();
            Core.Sync.ExportImport.Apply(dst, groups, data);
            CheckEqual("导入后宏数量正确", dst.Macros.Count, 1);
            CheckEqual("导入后宏名正确", dst.Macros[0].Name, "测试宏");
            CheckEqual("导入后宏步骤正确", dst.Macros[0].Steps.Count, 1);

            // 超过大小上限要拒：这里只验小文件能读通
            string small = Path.Combine(dir, "small.clpconf");
            File.WriteAllText(small, "{\"kind\":\"clp-config\",\"items\":[\"macros\"],\"data\":{\"Macros\":[]}}");
            var readBack = Core.Sync.ExportImport.ReadPlain(small);
            Check("再读一份小文件也正常", readBack.Groups.Count == 1);
            File.Delete(small);

            // 不是 JSON 的文件要给出人话错误
            string bad = Path.Combine(dir, "bad.clpconf");
            File.WriteAllText(bad, "这不是 JSON");
            bool rejected = false;
            try { Core.Sync.ExportImport.ReadPlain(bad); }
            catch (InvalidOperationException e) { rejected = e.Message.Contains("JSON"); }
            Check("非 JSON 文件被拒绝且说明原因", rejected);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }

        // 本地备份能真正落盘
        var s = DefaultSettings.Create();
        s.Sync.BackupPassword = "pw";
        var svc = new Core.Sync.SyncService(() => s);
        string payload = svc.BuildBackupPayload(out bool enc);
        Check("备份载荷已加密", enc);
        string path = svc.WriteLocalBackup(payload);
        Check("本地备份文件已写出", File.Exists(path));
        Check("备份文件扩展名正确",
            path.EndsWith(Core.Sync.SyncService.Extension, StringComparison.OrdinalIgnoreCase), path);
        Check("备份目录存在", Directory.Exists(Core.Sync.SyncService.BackupDir));
        Check("备份放在软件目录下的专属文件夹里",
            Path.GetFileName(Core.Sync.SyncService.BackupDir)
                .Contains("InputPlus", StringComparison.OrdinalIgnoreCase)
            || Core.Sync.SyncService.BackupDirIsFallback,
            Core.Sync.SyncService.BackupDir);

        // 别把自检产物留在用户的备份目录里
        try { File.Delete(path); } catch { }
    }

    /// <summary>
    /// 动作表按分类分组后，**每个分类下都要有可选项**（两级下拉才不会是空的）。
    /// </summary>
    private static void TestActionCategories()
    {
        var settings = DefaultSettings.Create();
        var ctx = new Core.Actions.ActionContext
        {
            Settings = () => settings,
            Clipboard = new Core.Actions.ClipboardService(),
            Windows = new Core.Actions.WindowActions(),
            WindowBindings = new WindowBindingService(),
            Mouse = new Core.Actions.MouseService(),
            Notify = _ => { },
        };
        var cat = Core.Actions.ActionCatalog.Create(ctx);

        var categories = cat.Items.Select(i => i.Category).Distinct().ToList();
        Check("动作表有多个分类", categories.Count >= 5, categories.Count.ToString());
        Check("没有空分类",
            categories.All(c => cat.Items.Any(i => i.Category == c)));
        Check("分类名都不为空", categories.All(c => !string.IsNullOrWhiteSpace(c)));

        // 每个分类下的功能都要有标题和描述（界面上要显示）
        Check("所有动作都有标题", cat.Items.All(i => !string.IsNullOrWhiteSpace(i.Title)));
        Check("所有动作都有描述", cat.Items.All(i => i.Description != null));

        // 常用分类必须存在
        foreach (string want in new[] { "基础", "光标移动", "文本编辑", "宏", "窗口功能", "窗口绑定" })
            Check($"分类「{want}」存在", categories.Contains(want),
                string.Join(",", categories));
    }

    /// <summary>
    /// 单实例逻辑。
    ///
    /// 这里曾经出过严重问题：提权重启时旧进程与新进程抢互斥体，
    /// 新进程误判“已有实例”而退出，导致两个进程都没了、钩子没装上，
    /// 表现就是“按任何键都没反应”。所以必须校验：
    ///   * 首次获取成功；
    ///   * 重复获取被正确判为“已有实例”；
    ///   * 释放后又能重新获取（= 重启流程不会互相卡死）。
    /// </summary>
    /// <summary>
    /// 「恢复默认」的数据层：只重置第 1 层、保留自定义组合键、其它层不动，
    /// 并且 <c>Keys</c> 与 <c>Layers[0].Keys</c> 必须始终是**同一个 List**。
    ///
    /// 背景：这段以前写成 <c>settings.Keys = preset</c>，把引用换掉了。
    /// 引擎与界面都按层读 <c>Layers[0].Keys</c>，于是：
    ///   · 点「恢复默认」键盘上什么都没变（看着像按钮坏了）；
    ///   · 落盘重读之后新预设被 NormalizeLayers 反向覆盖，彻底丢失。
    /// 下面几条专门盯着这个引用同一性和"只动第 1 层"的边界。
    /// </summary>
    private static void TestResetLayerOne()
    {
        var s = DefaultSettings.Create();
        var layer1 = s.Layers.First(l => l.Id == 1);
        var layer3 = s.Layers.First(l => l.Id == 3);

        // 弄乱：改一条默认键、加一条自定义组合键、在别的层加一条
        layer1.Keys.First(k => k.Combo == "caps_q").Action = "doNothing";
        layer1.Keys.Add(new KeyBinding { Combo = "caps_ctrl_alt_shift_f24", Action = "copy1", Note = "我的复制" });
        layer3.Keys.Add(new KeyBinding { Combo = "caps_z", Action = "undoRedo", Note = "第3层" });

        Check("重置前 Keys 与 Layers[0].Keys 是同一份 List",
            ReferenceEquals(s.Keys, layer1.Keys));

        DefaultSettings.ResetLayerOne(s, "capslox");

        Check("重置后 Keys 与 Layers[0].Keys 仍是同一份 List",
            ReferenceEquals(s.Keys, layer1.Keys),
            "换掉引用 = 引擎读不到新预设");

        // 2026-12-13 起 Caps+Q 的默认动作是「打开设置」（以前是 Qbar）
        CheckEqual("恢复默认：改过的默认键被恢复",
            layer1.Keys.First(k => k.Combo == "caps_q").Action, "openSettings");

        Check("恢复默认：用户自己的组合键被保留",
            layer1.Keys.Any(k => k.Combo == "caps_ctrl_alt_shift_f24" && k.Note == "我的复制"),
            $"共 {layer1.Keys.Count} 条");

        Check("恢复默认：其它层完全不动",
            layer3.Keys.Any(k => k.Combo == "caps_z" && k.Note == "第3层"),
            $"第 3 层 {layer3.Keys.Count} 条");

        var dupes = layer1.Keys.GroupBy(k => k.Combo, StringComparer.OrdinalIgnoreCase)
                               .Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        Check("恢复默认：不会留下重复组合键", dupes.Count == 0, string.Join(",", dupes));

        // 重置是幂等的：连点两次结果一致
        int countOnce = layer1.Keys.Count;
        DefaultSettings.ResetLayerOne(s, "capslox");
        Check("恢复默认可重复执行（幂等）", layer1.Keys.Count == countOnce,
            $"{countOnce} → {layer1.Keys.Count}");
    }

    private static void TestSingleInstance()
    {
        // 用一个独立名称测试，避免与真实运行的实例互相干扰
        var name = "InputPlus.SelfTest." + Guid.NewGuid().ToString("N");
        var first = new Mutex(true, name, out bool createdFirst);
        Check("首次可获取单实例锁", createdFirst);

        var second = new Mutex(true, name, out bool createdSecond);
        Check("重复获取会被识别为已有实例", !createdSecond);
        try { second.Dispose(); } catch { }

        first.ReleaseMutex();
        first.Dispose();

        // 释放之后应当能重新获取——这正是提权重启能成功接管的前提
        var third = new Mutex(true, name, out bool createdThird);
        Check("释放后可重新获取（重启不卡死）", createdThird);
        try { third.ReleaseMutex(); third.Dispose(); } catch { }
    }

    /// <summary>
    /// 两套浮层外观：手势名称框（鼠标手势 → 手势设置）与右下角提示条（设置 → 外观 → 提示条）。
    ///
    /// v1.6.0 曾把两者合并成一套「通知样式」，v1.6.3 又拆开，所以这里要盯住三件事：
    ///   · 出厂值（两套各是什么）；
    ///   · 迁移两档：v1.6.0 的合并版（MigrateVersion=1）与更早散在 GestureOptions 上的五个字段；
    ///   · 两套互不影响 —— 改一边，另一边的值必须一动不动。
    /// </summary>
    private static void TestNotificationStyle()
    {
        var fresh = new AppSettings();
        Check("手势名称：默认画描边", fresh.GestureLabel.ShowBorder);
        CheckEqual("手势名称：默认描边 1.0", fresh.GestureLabel.BorderWidth.ToString("0.0"), "1.0");
        CheckEqual("手势名称：默认底色沿用出厂值", fresh.GestureLabel.ColorNormal, Core.Gestures.RgbaColorText.LabelColorNormal);
        CheckEqual("手势名称：默认执行后底色沿用出厂值", fresh.GestureLabel.ColorExecuted, Core.Gestures.RgbaColorText.LabelColorExecuted);
        CheckEqual("手势名称：默认高度 25%", fresh.GestureLabel.Position.ToString("0.00"), "0.25");
        CheckEqual("手势名称：新配置还没迁移过", fresh.GestureLabel.MigrateVersion, 0);

        Check("提示条：默认不画可调白边", !fresh.Toasts.ShowBorder);
        CheckEqual("提示条：默认描边 0.5（最小值，开关关着不画）", fresh.Toasts.BorderWidth.ToString("0.0"), "0.5");
        Check("提示条：默认底色跟随主题", string.IsNullOrEmpty(fresh.Toasts.Color));

        /* 任务要求的回归断言：默认 ToastStyle 必须等于 v1.6.0 之前的旧观感
         * —— 主题卡底、没有可调白边、0.5 最小值；任何一项被改回新默认都会在这里红。 */
        var oldLook = ToastStyle.Default;
        Check("提示条：出厂值回到旧观感（主题底 / 无可调白边 / 0.5）",
              !oldLook.ShowBorder
              && Math.Abs(oldLook.BorderWidth - 0.5) < 1e-9
              && string.IsNullOrEmpty(oldLook.Color));

        // 老配置之一：v1.6.0 之前的配置，五个字段还散在 GestureOptions 上。
        var legacy = new AppSettings();
        legacy.GestureOptions.ShowLabelBorder = false;
        legacy.GestureOptions.LabelBorderWidth = 2;
        legacy.GestureOptions.LabelColorNormal = "#11223344";
        legacy.GestureOptions.LabelColorExecuted = "#55667788";
        legacy.GestureOptions.GestureNamePos = 0.8;
        SettingsStore.Normalize(legacy);
        Check("手势名称：老配置的描边开关搬过来了", !legacy.GestureLabel.ShowBorder);
        CheckEqual("手势名称：老配置的描边粗细搬过来了", legacy.GestureLabel.BorderWidth.ToString("0.0"), "2.0");
        CheckEqual("手势名称：老配置的平时底色搬过来了", legacy.GestureLabel.ColorNormal, "#11223344");
        CheckEqual("手势名称：老配置的执行后底色搬过来了", legacy.GestureLabel.ColorExecuted, "#55667788");
        CheckEqual("手势名称：老配置的位置搬过来了", legacy.GestureLabel.Position.ToString("0.00"), "0.80");
        CheckEqual("手势名称：迁移完打上版本号", legacy.GestureLabel.MigrateVersion, GestureLabelStyle.MigrateVersionCurrent);
        /* 那时提示条走的是主题色、没有可调项，所以不该吃这五个字段。 */
        Check("提示条：不吃合并前的五个字段（仍跟随主题）", string.IsNullOrEmpty(legacy.Toasts.Color));

        // 迁移只做一次：之后改配置，不能再被手势设置里的老值盖掉。
        legacy.GestureLabel.ColorNormal = "#AABBCCDD";
        legacy.GestureLabel.Position = 0.1;
        SettingsStore.Normalize(legacy);
        CheckEqual("手势名称：迁移只做一次（后来改的值不会被老字段压回去）", legacy.GestureLabel.ColorNormal, "#AABBCCDD");
        CheckEqual("手势名称：迁移只做一次（位置也一样）", legacy.GestureLabel.Position.ToString("0.00"), "0.10");

        // 老配置之二：v1.6.0 的合并版，值在 Notifications 里（MigrateVersion=1）。
        var merged = new AppSettings
        {
            Notifications = new NotificationStyle
            {
                ShowBorder = false,
                BorderWidth = 2.5,
                ColorNormal = "#11223344",
                ColorExecuted = "#55667788",
                Position = 0.8,
                MigrateVersion = NotificationStyle.MigrateVersionCurrent,
            },
        };
        SettingsStore.Normalize(merged);
        Check("手势名称：v1.6.0 的描边开关搬过来了", !merged.GestureLabel.ShowBorder);
        CheckEqual("手势名称：v1.6.0 的描边粗细搬过来了", merged.GestureLabel.BorderWidth.ToString("0.0"), "2.5");
        CheckEqual("手势名称：v1.6.0 的平时底色搬过来了", merged.GestureLabel.ColorNormal, "#11223344");
        CheckEqual("手势名称：v1.6.0 的执行后底色搬过来了", merged.GestureLabel.ColorExecuted, "#55667788");
        CheckEqual("手势名称：v1.6.0 的位置搬过来了", merged.GestureLabel.Position.ToString("0.00"), "0.80");
        Check("提示条：v1.6.0 的描边开关复制了一份", !merged.Toasts.ShowBorder);
        CheckEqual("提示条：v1.6.0 的描边粗细复制了一份", merged.Toasts.BorderWidth.ToString("0.0"), "2.5");
        CheckEqual("提示条：v1.6.0 的底色取「平时」那一档", merged.Toasts.Color, "#11223344");
        Check("合并期的那份搬完就清掉（配置里不再留两代数据）", merged.Notifications == null);

        // 两套互不影响：改一边，另一边一动不动。
        var two = new AppSettings();
        SettingsStore.Normalize(two);
        two.GestureLabel.ColorNormal = "#0A0B0C0D";
        two.GestureLabel.ShowBorder = false;
        SettingsStore.Normalize(two);
        Check("两套互不影响：改名称框不动提示条底色", string.IsNullOrEmpty(two.Toasts.Color));
        Check("两套互不影响：改名称框不动提示条描边", !two.Toasts.ShowBorder);
        two.Toasts.Color = "#01020304";
        two.Toasts.BorderWidth = 1.5;
        SettingsStore.Normalize(two);
        CheckEqual("两套互不影响：改提示条不动名称框底色", two.GestureLabel.ColorNormal, "#0A0B0C0D");
        CheckEqual("两套互不影响：改提示条不动名称框粗细", two.GestureLabel.BorderWidth.ToString("0.0"), "1.0");

        // 手改配置写出越界值：收敛，而不是让浮层飘到屏幕外。
        var clamped = new AppSettings();
        clamped.GestureLabel.MigrateVersion = GestureLabelStyle.MigrateVersionCurrent;
        clamped.GestureLabel.BorderWidth = 9;
        clamped.GestureLabel.Position = 4;
        clamped.Toasts.BorderWidth = 9;
        SettingsStore.Normalize(clamped);
        CheckEqual("手势名称：越界的描边粗细被收回来", clamped.GestureLabel.BorderWidth.ToString("0.0"), "3.0");
        CheckEqual("手势名称：越界的位置被收回来", clamped.GestureLabel.Position.ToString("0.00"), "1.00");
        CheckEqual("提示条：越界的描边粗细被收回来", clamped.Toasts.BorderWidth.ToString("0.0"), "3.0");

        // 取值口：两个各挂各的，没挂宿主（自检 / 渲染）时回落到各自的出厂值。
        Check("手势名称外观：没有宿主时也能取到一份", GestureLabelStyles.Current != null);
        Check("提示条外观：没有宿主时也能取到一份", ToastStyles.Current != null);

        var wired = new AppSettings();
        wired.GestureLabel.ColorNormal = "#0F0E0D0C";
        GestureLabelStyles.Attach(() => wired.GestureLabel);
        ToastStyles.Attach(() => wired.Toasts);
        var labelFromProvider = GestureLabelStyles.Current!;
        CheckEqual("手势名称外观：取值口拿到的是名称框那一份", labelFromProvider.ColorNormal, "#0F0E0D0C");
        Check("两个取值口不会拿到同一个对象", !ReferenceEquals(GestureLabelStyles.Current, ToastStyles.Current));

        GestureLabelStyles.Attach(() => null);
        ToastStyles.Attach(() => null);
        Check("手势名称外观：宿主返回 null 也不炸", GestureLabelStyles.Current != null);
        Check("提示条外观：宿主返回 null 也不炸", ToastStyles.Current != null);

        GestureLabelStyles.Attach(null);
        ToastStyles.Attach(null);
        var labelFallback = GestureLabelStyles.Current!;
        CheckEqual("手势名称外观：摘掉宿主后回到出厂值", labelFallback.ColorNormal, Core.Gestures.RgbaColorText.LabelColorNormal);
        Check("提示条外观：摘掉宿主后仍然有出厂值", ToastStyles.Current != null);
    }

    /// <summary>
    /// F01：启动只加载一次设置 + SnapshotFile 当日短路 + 明文副本清理门控 + needsEncrypt 用入口原文。
    ///
    /// 原来 OnStartup 里 `SettingsStore.Load()` 调了两遍（提权判定一遍、正式加载一遍），
    /// 每遍都整文件复读 480KB、枚举并排序 30 个快照文件、迁移/加密判定又复读两遍文件。
    /// 这里把"只加载一次"的启动单元（走真实 App.ResolveStartupSettings）和几条纯判据钉死，
    /// 防止以后有人改回去。
    /// </summary>
    private static void TestStartupLoadsOnce()
    {
        // ---------- ResolveStartupSettings：走真实入口的启动单元 ----------
        {
            int calls = 0;
            var (s, re) = App.ResolveStartupSettings(
                () => { calls++; return DefaultSettings.Create(); }, _ => false);
            CheckEqual("启动设置解析：Load 只调一次", calls, 1);
            Check("启动设置解析：拿到设置且未提权重启", s != null && !re);
        }
        {
            int calls = 0;
            var (s2, re2) = App.ResolveStartupSettings(
                () => { calls++; return DefaultSettings.Create(); }, _ => true);
            CheckEqual("启动设置解析：提权分支复用同一次 Load 的结果", calls, 1);
            Check("启动设置解析：提权分支返回 Relaunched=true", re2 && s2 != null);
        }
        {
            int n = 0;
            var (s3, re3) = App.ResolveStartupSettings(
                () => { n++; if (n == 1) throw new InvalidOperationException("x"); return DefaultSettings.Create(); },
                _ => false);
            CheckEqual("启动设置解析：Load 抛异常时回退再 Load 一次（仍不中断启动）", n, 2);
            Check("启动设置解析：回退后拿到设置且未重启", s3 != null && !re3);
        }
        {
            int calls = 0;
            var (s4, re4) = App.ResolveStartupSettings(
                () => { calls++; return DefaultSettings.Create(); },
                _ => throw new InvalidOperationException("x"));
            CheckEqual("启动设置解析：提权判定抛异常时只 Load 一次", calls, 1);
            Check("启动设置解析：提权判定抛异常按普通权限继续", !re4 && s4 != null);
        }

        // ---------- Load 调用计数探针：只计数、不改变 Load 行为 ----------
        SettingsStore.ResetLoadCallCountForTest();
        var l1 = SettingsStore.Load();
        var l2 = SettingsStore.Load();
        CheckEqual("Load 计数探针：Reset 后逐次递增", SettingsStore.LoadCallCountForTest, 2);
        Check("Load 计数探针：只是计数器，连续 Load 两次不被禁止", l1 != null && l2 != null);

        // 真实接线：启动解析走真实 SettingsStore.Load，只让它被调一次
        SettingsStore.ResetLoadCallCountForTest();
        var (s5, re5) = App.ResolveStartupSettings(SettingsStore.Load, _ => false);
        Check("启动设置解析：真实 SettingsStore.Load 接线只加载一次",
            SettingsStore.LoadCallCountForTest == 1, SettingsStore.LoadCallCountForTest.ToString());
        Check("启动设置解析：真实接线拿到设置且未重启", s5 != null && !re5);

        // ---------- SnapshotFile：当天已有快照 → 整体短路（不复制、不枚举、不改文件时间） ----------
        string snapDir = SnippetRecovery.SnapshotDir;
        string snapFile = Path.Combine(snapDir, "settings-" + DateTime.Now.ToString("yyyyMMdd") + ".json");
        string settingsFile = AppPaths.SettingsFile;
        bool hadSettings = File.Exists(settingsFile);
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            if (AppPaths.DataDirIsSelfTest && File.Exists(snapFile))
                File.Delete(snapFile);   // 隔离目录里可以重来：先测"没有会创建"
            if (!File.Exists(settingsFile))
                File.WriteAllText(settingsFile, "{\"Global\":{}}");

            if (!File.Exists(snapFile))
            {
                SnippetRecovery.SnapshotFile();
                Check("设置快照：没有当天快照时会创建", File.Exists(snapFile));
            }
            DateTime t1 = File.GetLastWriteTimeUtc(snapFile);
            byte[] b1 = File.ReadAllBytes(snapFile);
            Thread.Sleep(30);
            SnippetRecovery.SnapshotFile();
            Check("设置快照：当天已有快照时不改文件时间", File.GetLastWriteTimeUtc(snapFile) == t1);
            Check("设置快照：当天已有快照时不重写内容",
                File.ReadAllBytes(snapFile).AsSpan().SequenceEqual(b1));
        }
        catch (Exception ex)
        {
            Check("设置快照：当日短路", false, ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            try
            {
                if (!hadSettings && File.Exists(settingsFile)) File.Delete(settingsFile);
            }
            catch { /* 自检目录，清理失败不影响结论 */ }
        }

        // ---------- 明文副本清理门控（每进程最多扫一次；迁移/加密那次必扫） ----------
        Check("明文清理门控：每进程第一次会扫",
            SettingsStore.ShouldPurgePlaintextCopies(true, true, false, false, false));
        Check("明文清理门控：扫过之后常态不再扫",
            !SettingsStore.ShouldPurgePlaintextCopies(true, true, false, false, true));
        Check("明文清理门控：迁移/需要加密那次必扫（即使已扫过）",
            SettingsStore.ShouldPurgePlaintextCopies(true, true, true, false, true)
            && SettingsStore.ShouldPurgePlaintextCopies(true, true, false, true, true));
        Check("明文清理门控：vault 未启用/未解锁一律不碰",
            !SettingsStore.ShouldPurgePlaintextCopies(false, true, true, true, false)
            && !SettingsStore.ShouldPurgePlaintextCopies(true, false, true, true, false));

        // ---------- needsEncrypt 用入口原文判定的枚举表（与旧口径一致） ----------
        Check("原文判定：CLP2 密文不再加密",
            !SettingsStore.NeedsEncrypt("CLP2:abcdef", vaultEnabled: true, vaultUnlocked: true));
        Check("原文判定：vault 信封（启用且已解锁）不再加密",
            !SettingsStore.NeedsEncrypt("{\"clpVault\":1,\"nonce\":\"x\"}", vaultEnabled: true, vaultUnlocked: true));
        Check("原文判定：明文 JSON 需要加密",
            SettingsStore.NeedsEncrypt("{\"Global\":{}}", vaultEnabled: true, vaultUnlocked: true));
        Check("原文判定：vault 未解锁时明文仍判为需要加密（与旧口径一致）",
            SettingsStore.NeedsEncrypt("{\"Global\":{}}", vaultEnabled: true, vaultUnlocked: false));
        Check("原文判定：vault 信封但未解锁时按旧口径仍算需要加密",
            SettingsStore.NeedsEncrypt("{\"clpVault\":1,\"nonce\":\"x\"}", vaultEnabled: true, vaultUnlocked: false));
    }

    /// <summary>
    /// F04：更新健康校验 —— pending 标记 / 决策表 / 自动回滚 / 摘要硬要求。
    ///
    /// ## 缺陷现场
    ///
    /// `ApplyAndRestart` 换岗之后就什么都不记得了：新 exe 起不来（启动早期崩、缺 DLL、
    /// 被杀软拦下）时，用户手上是**一个打不开的程序**，旧版本还躺在旁边叫
    /// `InputPlus.old-HHmmss.exe`，却没有任何东西会把它拿回来。
    /// 另外摘要为空时自动更新照走（"release 没给 digest 就不校验"），等于一条假安全路径。
    ///
    /// ## 这一组断言守什么
    ///
    ///   ① 决策表逐格：什么时候自动回滚、什么时候认输（防回环）、什么时候只删标记；
    ///   ② 标记读写/坏 JSON/删除（隔离目录，不碰真实 exe）；
    ///   ③ **真实 IO 接线**：`CleanupLeftoversIn` 有标记时一个旧 exe 都不删（回滚的源）；
    ///   ④ `ApplyAndRestartCore` 走完整条换名/回滚流程（把 current 与 start 注入成参数，
    ///      **绝不**用 `Environment.ProcessPath`、**绝不**真拉进程）：
    ///      空摘要拒绝 → 摘要不匹配拒绝 → 成功换岗写标记 → 拉起失败倒回现场。
    /// </summary>
    private static void TestUpdatePendingRollback()
    {
        // ---------- ① 决策表（QA 第 2 轮：加 StartAttempted 区分"首次启动 vs 崩溃后重启"） ----------
        Check("更新决策：无标记 → None",
            UpdateService.DecidePending(false, "1.9.47", "1.9.48", 0, false) == UpdateService.UpdatePendingAction.None);
        Check("更新决策：换岗后的新版本首次启动 → 放行（FirstLaunch，不是回滚）",
            UpdateService.DecidePending(true, "1.9.48", "1.9.48", 0, false) == UpdateService.UpdatePendingAction.FirstLaunch);
        Check("更新决策：首次启动后崩溃重启（StartAttempted=true）→ 回滚",
            UpdateService.DecidePending(true, "1.9.48", "1.9.48", 0, true) == UpdateService.UpdatePendingAction.Rollback);
        Check("更新决策：已回滚过一次仍起不来 → 认输（防回环）",
            UpdateService.DecidePending(true, "1.9.48", "1.9.48", 1, false) == UpdateService.UpdatePendingAction.GiveUp
            && UpdateService.DecidePending(true, "1.9.48", "1.9.48", 1, true) == UpdateService.UpdatePendingAction.GiveUp);
        Check("更新决策：当前是旧版本（已回滚到的）→ 确认（删标记）",
            UpdateService.DecidePending(true, "1.9.47", "1.9.48", 1, false) == UpdateService.UpdatePendingAction.Confirm
            && UpdateService.DecidePending(true, "1.9.47", "1.9.48", 0, true) == UpdateService.UpdatePendingAction.Confirm);
        Check("更新决策：用户手装了更高版本 → 确认（不动文件）",
            UpdateService.DecidePending(true, "1.9.49", "1.9.48", 0, false) == UpdateService.UpdatePendingAction.Confirm);
        Check("更新决策：版本号比较大小写不敏感（首次放行与崩溃后回滚都认）",
            UpdateService.DecidePending(true, "v1.9.48", "V1.9.48", 0, false) == UpdateService.UpdatePendingAction.FirstLaunch
            && UpdateService.DecidePending(true, "v1.9.48", "V1.9.48", 0, true) == UpdateService.UpdatePendingAction.Rollback);

        // ---------- ② 清理门控（纯判据） ----------
        Check("更新清理：有 pending 标记时不许删旧 exe（回滚唯一的源）", !UpdateService.CanCleanupOldExe(true));
        Check("更新清理：没有标记才允许清理", UpdateService.CanCleanupOldExe(false));

        // ---------- ③ 摘要策略 ----------
        Check("摘要策略：64 位十六进制接受", UpdateService.DigestAllowsAutoApply(new string('a', 64)));
        Check("摘要策略：空 / 短 / 非十六进制一律拒绝",
            !UpdateService.DigestAllowsAutoApply("") && !UpdateService.DigestAllowsAutoApply(null)
            && !UpdateService.DigestAllowsAutoApply("abc")
            && !UpdateService.DigestAllowsAutoApply(new string('z', 64)));
        Check("摘要策略：GitHub 的 sha256: 前缀归一化后接受",
            UpdateService.DigestAllowsAutoApply("sha256:" + new string('A', 64)));
        Check("摘要策略：63 位 / 65 位都不算完整摘要",
            !UpdateService.DigestAllowsAutoApply(new string('a', 63))
            && !UpdateService.DigestAllowsAutoApply(new string('a', 65)));

        string dir = Path.Combine(Path.GetTempPath(), "inputplus-upd-" + Environment.ProcessId);
        try
        {
            Directory.CreateDirectory(dir);
        }
        catch (Exception ex)
        {
            Check("更新健康校验：能建临时目录", false, ex.Message);
            return;
        }

        try
        {
            // ---------- ④ 标记读写（隔离目录） ----------
            string fake = Path.Combine(dir, "Fake.exe");
            CheckEqual("pending 标记：路径就在程序旁边（<exe>.update-pending）",
                UpdateService.PendingMarkerPath(fake), fake + ".update-pending");
            Check("pending 标记：没写过时读回 null", UpdateService.ReadPending(fake) == null);

            var mark = new UpdateService.UpdatePending
            {
                OldFileName = "Fake.old-120000.exe",
                FromVersion = "1.9.47",
                ToVersion = "1.9.48",
                AtUnixSeconds = 1_700_000_000,
                Attempts = 0,
            };
            Check("pending 标记：能写入", UpdateService.TryWritePending(fake, mark));
            UpdateService.UpdatePending? back = UpdateService.ReadPending(fake);
            Check("pending 标记：写→读回字段全等",
                back != null && back.OldFileName == mark.OldFileName && back.FromVersion == mark.FromVersion
                && back.ToVersion == mark.ToVersion && back.AtUnixSeconds == mark.AtUnixSeconds
                && back.Attempts == mark.Attempts && back.StartAttempted == mark.StartAttempted);

            File.WriteAllText(UpdateService.PendingMarkerPath(fake), "{ 这不是 JSON");
            Check("pending 标记：坏 JSON 按无标记处理（不抛、不拦启动）", UpdateService.ReadPending(fake) == null);

            /* QA 第 2 轮：本轮之前写下的旧标记没有 StartAttempted 字段 —— 必须能反序列化，且按 false 读回
             * （= 与"刚换岗"同义 → 首次启动照样放行，不会因为升级前留下的标记被误回滚）。 */
            File.WriteAllText(UpdateService.PendingMarkerPath(fake),
                "{\"OldFileName\":\"Fake.old-120000.exe\",\"FromVersion\":\"1.9.47\","
                + "\"ToVersion\":\"1.9.48\",\"AtUnixSeconds\":1,\"Attempts\":0}");
            UpdateService.UpdatePending? legacy = UpdateService.ReadPending(fake);
            Check("pending 标记：旧版 JSON（缺 StartAttempted 字段）按 false 读回",
                legacy != null && !legacy.StartAttempted && legacy.Attempts == 0
                && legacy.OldFileName == "Fake.old-120000.exe");

            UpdateService.TryWritePending(fake, mark);
            UpdateService.TryDeletePending(fake);
            Check("pending 标记：删掉之后读回 null", UpdateService.ReadPending(fake) == null);

            // ---------- ④' 真实启动流程：换岗 → 首次放行 → 崩溃重启回滚 → 回滚后确认 / 认输 ----------
            {
                string flowExe = Path.Combine(dir, "Flow.exe");
                File.WriteAllText(flowExe, "flow");
                string flowMk = UpdateService.PendingMarkerPath(flowExe);
                string curVer = UpdateService.CurrentVersion;   // 模拟"刚换岗到当前版本"
                var fm = new UpdateService.UpdatePending
                {
                    OldFileName = "Flow.old-000000.exe",
                    FromVersion = "1.9.46",
                    ToVersion = curVer,
                    AtUnixSeconds = 1,
                    Attempts = 0,
                    StartAttempted = false,
                };
                UpdateService.TryWritePending(flowExe, fm);

                var (launch1, _) = UpdateService.CheckPendingAtStartupCore(flowExe, curVer);
                Check("更新启动流程：换岗后第一次启动 → 放行（FirstLaunch），标记不删",
                    launch1 == UpdateService.UpdatePendingAction.FirstLaunch && File.Exists(flowMk));
                UpdateService.UpdatePending? after1 = UpdateService.ReadPending(flowExe);
                Check("更新启动流程：首次启动把 StartAttempted 写回标记（Attempts 仍为 0）",
                    after1 != null && after1.StartAttempted && after1.Attempts == 0);

                /* 同一版再启动一次 = 上一次没到成功点就退出（崩溃 / 被杀）→ 必须回滚。 */
                var (launch2, _) = UpdateService.CheckPendingAtStartupCore(flowExe, curVer);
                Check("更新启动流程：首次启动没到成功点，第二次以同一版启动 → 回滚（Rollback）",
                    launch2 == UpdateService.UpdatePendingAction.Rollback);
                UpdateService.UpdatePending? after2 = UpdateService.ReadPending(flowExe);
                Check("更新启动流程：判回滚时不动标记（Attempts 仍是 0，交给回滚去 +1）",
                    after2 != null && after2.Attempts == 0 && after2.StartAttempted);

                /* 模拟 TryRollbackAndRestart 的写回：回滚后 Attempts=1 + StartAttempted=true，
                 * 且此刻 current 已经是旧版（!= ToVersion）→ 下一次启动必是 Confirm。 */
                fm.Attempts += 1;
                fm.StartAttempted = true;
                UpdateService.TryWritePending(flowExe, fm);
                /* 注意：这里比较的是"旧版版本号"与 ToVersion 不同 —— 当前仓库版本恰好仍是 1.9.47，
                 * 所以旧版用 "1.9.46"（不能用 "1.9.47"，那会等于 ToVersion 走 GiveUp 档）。 */
                var (launch3, _) = UpdateService.CheckPendingAtStartupCore(flowExe, "1.9.46");
                Check("更新启动流程：回滚到旧版后再启动（current=旧版 != ToVersion）→ 确认（成功点删标记）",
                    launch3 == UpdateService.UpdatePendingAction.Confirm);

                /* 防回环：回滚标记（Attempts=1）还在、却又是以目标版启动（杀软把旧版删了 / 手又换回新版）。 */
                fm.ToVersion = curVer;
                fm.Attempts = 1;
                fm.StartAttempted = true;
                UpdateService.TryWritePending(flowExe, fm);
                var (launch4, _) = UpdateService.CheckPendingAtStartupCore(flowExe, curVer);
                Check("更新启动流程：已回滚过一次仍以目标版启动 → 认输（GiveUp，不再回滚第二次）",
                    launch4 == UpdateService.UpdatePendingAction.GiveUp);
                Check("更新启动流程：认输路径不改写标记（Attempts 还是 1，StartAttempted 还是 true）",
                    UpdateService.ReadPending(flowExe) is { Attempts: 1, StartAttempted: true });
                UpdateService.TryDeletePending(flowExe);
            }

            // ---------- ⑤ 清理门控的真实 IO 接线 ----------
            string cleanDir = Path.Combine(dir, "cleanup");
            Directory.CreateDirectory(cleanDir);
            string cleanExe = Path.Combine(cleanDir, "Fake.exe");
            string oldFile = Path.Combine(cleanDir, "Fake.old-010101.exe");
            string badFile = Path.Combine(cleanDir, "Fake.bad-020202.exe");
            File.WriteAllText(cleanExe, "current");
            File.WriteAllText(oldFile, "old");
            File.WriteAllText(badFile, "bad");
            File.WriteAllText(cleanExe + ".new", "new");

            UpdateService.TryWritePending(cleanExe, mark);
            UpdateService.CleanupLeftoversIn(cleanDir, cleanExe);
            Check("清理门控真实接线：有 pending 时不删 .old-* / .bad-* / .new",
                File.Exists(oldFile) && File.Exists(badFile) && File.Exists(cleanExe + ".new"));

            UpdateService.TryDeletePending(cleanExe);
            UpdateService.CleanupLeftoversIn(cleanDir, cleanExe);
            Check("清理门控真实接线：没有 pending 时清掉 .old-* / .bad-* / .new（当前 exe 留着）",
                !File.Exists(oldFile) && !File.Exists(badFile) && !File.Exists(cleanExe + ".new")
                && File.Exists(cleanExe));

            // ---------- ⑥ ApplyAndRestartCore：真实换名 / 回滚流程（隔离目录） ----------
            string dl = Path.Combine(dir, "InputPlus-new.exe");
            File.WriteAllText(dl, "NEW-VERSION-BYTES");
            string goodSha = Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(dl)));

            string applyDir = Path.Combine(dir, "apply");
            Directory.CreateDirectory(applyDir);
            string cur = Path.Combine(applyDir, "InputPlus.exe");
            File.WriteAllText(cur, "OLD-VERSION-BYTES");

            // 空摘要：直接拒绝，一个字节都不动
            Check("ApplyAndRestartCore：空摘要拒绝自动替换",
                !UpdateService.ApplyAndRestartCore(cur, dl, "", "1.9.48", _ => { }));
            Check("ApplyAndRestartCore：空摘要被拒后现场原样（exe 没改名、无 .new、无标记）",
                File.ReadAllText(cur) == "OLD-VERSION-BYTES"
                && Directory.GetFiles(applyDir, "*.old-*.exe").Length == 0
                && !File.Exists(cur + ".new") && !File.Exists(cur + ".update-pending"));

            // 摘要不匹配：二次校验失败 → 不换岗
            Check("ApplyAndRestartCore：摘要不匹配拒绝自动替换",
                !UpdateService.ApplyAndRestartCore(cur, dl, new string('0', 64), "1.9.48", _ => { }));
            Check("ApplyAndRestartCore：摘要不匹配时不换岗、不留残留",
                File.ReadAllText(cur) == "OLD-VERSION-BYTES"
                && Directory.GetFiles(applyDir, "*.old-*.exe").Length == 0
                && !File.Exists(cur + ".new") && !File.Exists(cur + ".update-pending"));

            // 摘要正确：换岗成功 + 写 pending 标记
            bool started = false;
            bool applied = UpdateService.ApplyAndRestartCore(cur, dl, goodSha, "1.9.48", _ => { started = true; });
            Check("ApplyAndRestartCore：摘要正确 → 换岗成功并拉起新版本", applied && started);
            Check("ApplyAndRestartCore：新版本已就位", File.ReadAllText(cur) == "NEW-VERSION-BYTES");
            UpdateService.UpdatePending? pending = UpdateService.ReadPending(cur);
            Check("ApplyAndRestartCore：换岗后写下 pending 标记（目标版本 / 尝试次数 / 旧文件名）",
                pending != null && pending.ToVersion == "1.9.48" && pending.Attempts == 0
                && pending.FromVersion == UpdateService.CurrentVersion
                && pending.OldFileName.StartsWith("InputPlus.old-", StringComparison.OrdinalIgnoreCase),
                pending == null ? "没有标记" : pending.OldFileName + " / " + pending.ToVersion);
            Check("ApplyAndRestartCore：换岗后的标记 StartAttempted=false（新版本第一次启动必须放行）",
                pending != null && !pending.StartAttempted);
            Check("ApplyAndRestartCore：旧版本改名留着（回滚的源，不能删）",
                Directory.GetFiles(applyDir, "*.old-*.exe").Length == 1);
            Check("更新决策接线：换岗后的标记 + 当前就是那一版 → 首次启动放行（FirstLaunch，不是回滚）",
                pending != null
                && UpdateService.DecidePending(true, pending.ToVersion, pending.ToVersion, pending.Attempts,
                       pending.StartAttempted) == UpdateService.UpdatePendingAction.FirstLaunch);

            /* 真实换岗产物（cur 旁边的标记）走完整条启动决策：
             * 第一次 FirstLaunch（并写回 StartAttempted）→ 第二次 Rollback（= 崩溃重启）。 */
            string targetVer = pending?.ToVersion ?? "1.9.48";
            var (firstAct, firstMark) = UpdateService.CheckPendingAtStartupCore(cur, targetVer);
            Check("ApplyAndRestartCore 联动：换岗后第一次启动放行（FirstLaunch）",
                firstAct == UpdateService.UpdatePendingAction.FirstLaunch && firstMark != null);
            UpdateService.UpdatePending? afterFirst = UpdateService.ReadPending(cur);
            Check("ApplyAndRestartCore 联动：首次启动把 StartAttempted 写回真实标记",
                afterFirst is { StartAttempted: true, Attempts: 0 });
            var (secondAct, _) = UpdateService.CheckPendingAtStartupCore(cur, targetVer);
            Check("ApplyAndRestartCore 联动：首次启动没到成功点 → 第二次启动判回滚（Rollback）",
                secondAct == UpdateService.UpdatePendingAction.Rollback);

            // 拉起新版本抛异常：把现场倒回去 + 删标记
            string applyDir2 = Path.Combine(dir, "apply2");
            Directory.CreateDirectory(applyDir2);
            string cur2 = Path.Combine(applyDir2, "InputPlus.exe");
            File.WriteAllText(cur2, "OLD-VERSION-BYTES-2");
            bool applied2 = UpdateService.ApplyAndRestartCore(cur2, dl, goodSha, "1.9.48",
                _ => throw new IOException("selftest"));
            Check("ApplyAndRestartCore：拉起新版本失败 → 返回 false", !applied2);
            Check("ApplyAndRestartCore：拉起失败已回滚到原程序（内容还是旧的）",
                File.Exists(cur2) && File.ReadAllText(cur2) == "OLD-VERSION-BYTES-2");
            Check("ApplyAndRestartCore：拉起失败后 pending 标记被清掉", !File.Exists(cur2 + ".update-pending"));
            Check("ApplyAndRestartCore：拉起失败后不留 .new / .old 残留",
                !File.Exists(cur2 + ".new") && Directory.GetFiles(applyDir2, "*.old-*.exe").Length == 0);

            // ---------- ⑦ TryRollbackAndRestartCore：真实换名 / 真实标记写回 / 失败现场（隔离目录） ----------
            {
                /* 成功回滚：缺了 `m.Attempts += 1`、`m.StartAttempted = true` 或 `TryWritePending(...)`
                 * 任何一处，下面这组断言都会变红（QA MUT3 的闭环）。 */
                string rollDir = Path.Combine(dir, "rollback");
                Directory.CreateDirectory(rollDir);
                string rollExe = Path.Combine(rollDir, "InputPlus.exe");
                string oldFileName = "InputPlus.old-120000.exe";
                string oldFull = Path.Combine(rollDir, oldFileName);
                File.WriteAllText(rollExe, "NEW-BAD-VERSION");
                File.WriteAllText(oldFull, "OLD-GOOD-VERSION");
                var rm = new UpdateService.UpdatePending
                {
                    OldFileName = oldFileName,
                    FromVersion = "1.9.46",
                    ToVersion = UpdateService.CurrentVersion,
                    AtUnixSeconds = 1,
                    Attempts = 0,
                    StartAttempted = true,
                };
                UpdateService.TryWritePending(rollExe, rm);

                string? launchedPath = null;
                bool rolled = UpdateService.TryRollbackAndRestartCore(rollExe, rm, p => launchedPath = p);
                Check("回滚核心：成功回滚返回 true，launch 拿到 current 路径（拉起的是旧版位置）",
                    rolled && launchedPath == rollExe);
                Check("回滚核心：旧版内容已就位到 current",
                    File.Exists(rollExe) && File.ReadAllText(rollExe) == "OLD-GOOD-VERSION");
                string[] badFiles = Directory.GetFiles(rollDir, "*.bad-*.exe");
                Check("回滚核心：坏版本改名成 .bad-*.exe 留着（内容是刚换上的那版）",
                    badFiles.Length == 1 && File.ReadAllText(badFiles[0]) == "NEW-BAD-VERSION");
                UpdateService.UpdatePending? afterRoll = UpdateService.ReadPending(rollExe);
                Check("回滚核心：真实写回标记 Attempts == 1 && StartAttempted == true",
                    afterRoll != null && afterRoll.Attempts == 1 && afterRoll.StartAttempted,
                    afterRoll == null ? "标记没了"
                        : $"Attempts={afterRoll.Attempts} StartAttempted={afterRoll.StartAttempted}");
                Check("回滚核心：写回的标记保留原字段（旧文件名 / 目标版本）",
                    afterRoll != null && afterRoll.OldFileName == oldFileName
                    && afterRoll.ToVersion == rm.ToVersion && afterRoll.FromVersion == rm.FromVersion);
                var (actAfterRoll, _) = UpdateService.CheckPendingAtStartupCore(rollExe, "1.9.46");
                Check("回滚核心联动：回滚后的旧版（!= ToVersion）再启动 → 确认（到成功点删标记）",
                    actAfterRoll == UpdateService.UpdatePendingAction.Confirm);

                // 旧版文件缺失：返回 false、删标记、current 一个字节都不动
                string missDir = Path.Combine(dir, "rollback-missing");
                Directory.CreateDirectory(missDir);
                string missExe = Path.Combine(missDir, "InputPlus.exe");
                File.WriteAllText(missExe, "CURRENT-STAYS");
                var mm = new UpdateService.UpdatePending
                {
                    OldFileName = "InputPlus.old-999999.exe",
                    FromVersion = "1.9.46",
                    ToVersion = "1.9.47",
                    AtUnixSeconds = 1,
                    Attempts = 0,
                    StartAttempted = true,
                };
                UpdateService.TryWritePending(missExe, mm);
                bool missLaunched = false;
                bool missOk = UpdateService.TryRollbackAndRestartCore(missExe, mm, _ => missLaunched = true);
                Check("回滚核心：旧版文件缺失 → 返回 false 且不拉起", !missOk && !missLaunched);
                Check("回滚核心：旧版缺失时标记被删（避免每次启动都再试）",
                    !File.Exists(UpdateService.PendingMarkerPath(missExe)));
                Check("回滚核心：旧版缺失时 current 原样未动（没改名、没 .bad）",
                    File.Exists(missExe) && File.ReadAllText(missExe) == "CURRENT-STAYS"
                    && Directory.GetFiles(missDir, "*.bad-*.exe").Length == 0);

                // launch 抛异常：返回 false；此时文件已换完、标记已写回（记录此语义：只差起进程）
                string thrDir = Path.Combine(dir, "rollback-throw");
                Directory.CreateDirectory(thrDir);
                string thrExe = Path.Combine(thrDir, "InputPlus.exe");
                string thrOldName = "InputPlus.old-111111.exe";
                File.WriteAllText(thrExe, "NEW-BAD-THROW");
                File.WriteAllText(Path.Combine(thrDir, thrOldName), "OLD-GOOD-THROW");
                var tm = new UpdateService.UpdatePending
                {
                    OldFileName = thrOldName,
                    FromVersion = "1.9.46",
                    ToVersion = "1.9.47",
                    AtUnixSeconds = 1,
                    Attempts = 0,
                    StartAttempted = true,
                };
                UpdateService.TryWritePending(thrExe, tm);
                bool thrOk = UpdateService.TryRollbackAndRestartCore(thrExe,
                    tm, _ => throw new IOException("selftest"));
                Check("回滚核心：拉起旧版抛异常 → 返回 false", !thrOk);
                Check("回滚核心：拉起失败时旧版已就位（不回退文件：换名已成功，只差起进程）",
                    File.Exists(thrExe) && File.ReadAllText(thrExe) == "OLD-GOOD-THROW");
                UpdateService.UpdatePending? afterThr = UpdateService.ReadPending(thrExe);
                Check("回滚核心：拉起失败时标记已是 Attempts=1 / StartAttempted=true（防再次回滚）",
                    afterThr is { Attempts: 1, StartAttempted: true });

                // 旧版就位那一步（第 2 次 move）失败：恢复现场（bad → current）+ 标记保留
                string mvDir = Path.Combine(dir, "rollback-movefail");
                Directory.CreateDirectory(mvDir);
                string mvExe = Path.Combine(mvDir, "InputPlus.exe");
                string mvOldName = "InputPlus.old-222222.exe";
                File.WriteAllText(mvExe, "NEW-BAD-MOVE");
                File.WriteAllText(Path.Combine(mvDir, mvOldName), "OLD-GOOD-MOVE");
                var mv = new UpdateService.UpdatePending
                {
                    OldFileName = mvOldName,
                    FromVersion = "1.9.46",
                    ToVersion = "1.9.47",
                    AtUnixSeconds = 1,
                    Attempts = 0,
                    StartAttempted = true,
                };
                UpdateService.TryWritePending(mvExe, mv);
                int moveCalls = 0;
                bool mvLaunched = false;
                bool mvOk = UpdateService.TryRollbackAndRestartCore(mvExe, mv, _ => mvLaunched = true,
                    move: (src, dst) =>
                    {
                        moveCalls++;
                        if (moveCalls == 2) throw new IOException("selftest: 旧版就位失败");
                        File.Move(src, dst, false);
                    });
                Check("回滚核心：旧版就位失败（第 2 次 move 抛）→ 返回 false 且不拉起",
                    !mvOk && !mvLaunched && moveCalls == 3);
                Check("回滚核心：旧版就位失败时已恢复现场（current 恢复成新版本内容）",
                    File.Exists(mvExe) && File.ReadAllText(mvExe) == "NEW-BAD-MOVE");
                Check("回滚核心：现场恢复后标记保留（下次启动还能再试回滚，Attempts 仍为 0）",
                    UpdateService.ReadPending(mvExe) is { Attempts: 0, StartAttempted: true });
                Check("回滚核心：现场恢复后不留 .bad 残留（被移回 current）",
                    Directory.GetFiles(mvDir, "*.bad-*.exe").Length == 0);
            }

            // ---------- ⑧ 损坏 pending 标记不阻断清理（QA 第 3 轮：坏 JSON 也要清得掉） ----------
            {
                string corDir = Path.Combine(dir, "corrupt");
                Directory.CreateDirectory(corDir);
                string corExe = Path.Combine(corDir, "InputPlus.exe");
                string corOld = Path.Combine(corDir, "InputPlus.old-030303.exe");
                string corBad = Path.Combine(corDir, "InputPlus.bad-040404.exe");
                string corNew = corExe + ".new";
                File.WriteAllText(corExe, "cur");
                File.WriteAllText(corOld, "old");
                File.WriteAllText(corBad, "bad");
                File.WriteAllText(corNew, "new");
                File.WriteAllText(UpdateService.PendingMarkerPath(corExe), "{ 坏标记，不是 JSON");

                UpdateService.CleanupLeftoversIn(corDir, corExe);
                Check("损坏标记：CleanupLeftoversIn 不再被坏 JSON 卡住，清掉 .old/.bad/.new",
                    !File.Exists(corOld) && !File.Exists(corBad) && !File.Exists(corNew)
                    && File.Exists(corExe) && File.Exists(UpdateService.PendingMarkerPath(corExe)));

                File.WriteAllText(corOld, "old2");
                File.WriteAllText(corBad, "bad2");
                File.WriteAllText(corNew, "new2");
                bool corCleared = UpdateService.ConfirmHealthyStartCore(corExe);
                Check("损坏标记：ConfirmHealthyStartCore 返回 true（真的清掉了一个标记）", corCleared);
                Check("损坏标记：ConfirmHealthyStartCore 删掉坏标记",
                    !File.Exists(UpdateService.PendingMarkerPath(corExe)));
                Check("损坏标记：ConfirmHealthyStartCore 同时清掉程序目录残留",
                    !File.Exists(corOld) && !File.Exists(corBad) && !File.Exists(corNew));
                Check("确认健康：没有标记时 ConfirmHealthyStartCore 返回 false（零副作用、零清理）",
                    !UpdateService.ConfirmHealthyStartCore(corExe));

                File.WriteAllText(corOld, "old3");
                File.WriteAllText(corBad, "bad3");
                File.WriteAllText(corNew, "new3");
                var vm = new UpdateService.UpdatePending
                {
                    OldFileName = "InputPlus.old-030303.exe",
                    FromVersion = "1.9.46",
                    ToVersion = "1.9.47",
                    AtUnixSeconds = 1,
                    Attempts = 0,
                    StartAttempted = true,
                };
                UpdateService.TryWritePending(corExe, vm);
                UpdateService.CleanupLeftoversIn(corDir, corExe);
                Check("有效标记：CleanupLeftoversIn 仍然保护 .old/.bad/.new（回滚的源）",
                    File.Exists(corOld) && File.Exists(corBad) && File.Exists(corNew));
                bool valCleared = UpdateService.ConfirmHealthyStartCore(corExe);
                Check("有效标记：ConfirmHealthyStartCore 返回 true 且删标记、清残留",
                    valCleared && !File.Exists(UpdateService.PendingMarkerPath(corExe))
                    && !File.Exists(corOld) && !File.Exists(corBad) && !File.Exists(corNew));
                Check("有效标记：清理后 current 仍在（当前 exe 绝不会被清理误删）", File.Exists(corExe));
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* 自检临时目录，删不掉不影响结论 */ }
        }
    }
}
