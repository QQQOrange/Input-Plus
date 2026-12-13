using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using InputPlus.Core.Settings;
using InputPlus.Core.Sync;

namespace InputPlus;

/// <summary>
/// 自检：启动密码（与备份密码完全独立的那一套）。
///
/// 覆盖四件事：
///   1. 合规规则（长短、空白、空值）—— 界面和落库必须同一把尺子；
///   2. 哈希行为（正确/错误/大小写/不修剪、盐随机、迭代次数记录在案）；
///   3. 文件真相（写→读往返、删文件即解除、损坏文件不把人关在外面）；
///   4. 边界（测试模式跳过密码门、导出不带密码、与备份密码互不干扰）。
///
/// ⚠ 全部跑在临时目录里（DirOverride）：自检绝不能碰真实数据目录，
/// 否则跑一次 --selftest 就在用户机器上留下一把锁。
/// </summary>
public static partial class SelfTest
{
    private static void TestStartupPassword()
    {
        string tmp = Path.Combine(Path.GetTempPath(),
            "clp-selftest-startup-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmp);
        StartupPassword.DirOverride = tmp;

        try
        {
            var sec = new SecurityOptions();

            /* ---- 1. 合规规则 ---- */
            Check("初始状态：没有启动密码", !StartupPassword.IsSet());
            Check("没设密码时校验一律不过", !StartupPassword.Verify("anything"));
            Check("空密码被拒", StartupPassword.ValidateNew("") != null);
            Check("null 被拒", StartupPassword.ValidateNew(null) != null);
            Check("全是空格被拒", StartupPassword.ValidateNew("   ") != null);
            Check("3 位太短被拒", StartupPassword.ValidateNew("abc") != null);
            Check("4 位可以", StartupPassword.ValidateNew("abcd") == null);
            Check("64 位可以", StartupPassword.ValidateNew(new string('a', 64)) == null);
            Check("65 位超长被拒", StartupPassword.ValidateNew(new string('a', 65)) != null);
            Check("TrySet 拒绝不合规密码", !StartupPassword.TrySet("ab", out _));
            Check("被拒后不会留下文件", !File.Exists(StartupPassword.FilePath));

            /* ---- 2. 哈希行为 ---- */
            Check("TrySet 合规密码成功",
                StartupPassword.TrySet("correct-horse", out string setErr), setErr);
            Check("设完文件存在", StartupPassword.IsSet());
            Check("正确密码通过", StartupPassword.Verify("correct-horse"));
            Check("错误密码不过", !StartupPassword.Verify("wrong-horse"));
            Check("大小写敏感", !StartupPassword.Verify("Correct-Horse"));
            Check("密码不做修剪（前后多个空格不过）",
                !StartupPassword.Verify(" correct-horse "));
            Check("空输入不过", !StartupPassword.Verify(""));

            string saltBefore = File.ReadAllText(StartupPassword.FilePath);
            Check("改成新密码成功", StartupPassword.TrySet("brand-new-pass", out _));
            string saltAfter = File.ReadAllText(StartupPassword.FilePath);
            Check("同一个密码两次设置，盐和派生值都不同（随机盐）",
                saltBefore != saltAfter);
            Check("改密码后旧密码失效", !StartupPassword.Verify("correct-horse"));
            Check("改密码后新密码有效", StartupPassword.Verify("brand-new-pass"));

            StartupPassword.MirrorTo(sec);
            Check("镜像：开关打开", sec.StartupPasswordEnabled);
            Check("镜像：盐非空", sec.StartupPasswordSalt.Length > 0);
            Check("镜像：派生值非空", sec.StartupPasswordHash.Length > 0);
            Check("镜像：迭代次数记录在案",
                sec.StartupPasswordIterations == StartupPassword.Iterations,
                $"iter={sec.StartupPasswordIterations}");
            Check("HasPassword 与文件一致", sec.HasPassword);

            /* ---- 3. 文件真相 ---- */
            StartupPassword.Clear();
            Check("清除后没有启动密码", !StartupPassword.IsSet());
            Check("清除后校验不过", !StartupPassword.Verify("correct-horse"));
            StartupPassword.MirrorTo(sec);
            Check("清除后镜像归零",
                !sec.StartupPasswordEnabled && !sec.HasPassword,
                $"enabled={sec.StartupPasswordEnabled}");

            // 损坏文件 = 视为没设（宁可放行也不把人永久关在门外）
            File.WriteAllText(StartupPassword.FilePath, "{ 这不是有效 JSON");
            Check("文件损坏视为未设置", !StartupPassword.IsSet());
            Check("文件损坏时校验不过", !StartupPassword.Verify("correct-horse"));

            /* 读不出来的文件会被改名成 .bad 留档：
             * 不这么做的话，每次启动都要读 2~3 遍、刷 2~3 条同样的 WARN，
             * 而保护本身早就失效了 —— 日志里只剩噪声。 */
            Check("损坏文件已被改名留档", File.Exists(StartupPassword.FilePath + ".bad"));
            Check("损坏文件不再占着原文件名", !File.Exists(StartupPassword.FilePath));
            try { File.Delete(StartupPassword.FilePath + ".bad"); } catch { }
            File.Delete(StartupPassword.FilePath);

            /* ---- 4. 边界 ---- */
            Check("--selftest 跳过密码门", StartupPassword.ShouldSkip(new[] { "--selftest" }));
            Check("--render 跳过密码门", StartupPassword.ShouldSkip(new[] { "--render" }));
            Check("--render-diag 跳过密码门", StartupPassword.ShouldSkip(new[] { "--render-diag" }));
            Check("--osd 跳过密码门", StartupPassword.ShouldSkip(new[] { "--osd", "50" }));
            Check("--diag 跳过密码门", StartupPassword.ShouldSkip(new[] { "--diag" }));
            Check("--hwtest 跳过密码门", StartupPassword.ShouldSkip(new[] { "--hwtest" }));
            Check("大小写不敏感地识别跳过标志", StartupPassword.ShouldSkip(new[] { "--SelfTest" }));
            Check("正常启动不跳过", !StartupPassword.ShouldSkip(Array.Empty<string>()));
            Check("--tray 不跳过（托盘启动也要密码）",
                !StartupPassword.ShouldSkip(new[] { "--tray" }));
            Check("--updated 不跳过（更新重启也要密码）",
                !StartupPassword.ShouldSkip(new[] { "--updated" }));
            Check("--page= 不跳过", !StartupPassword.ShouldSkip(new[] { "--page=keys" }));

            // 导出不带启动密码：跟着配置走会把用户锁在导入后的机器外
            Check("明文导出剔除启动密码开关",
                Array.Exists(ExportImport.NeverExport,
                    p => p == "Security.StartupPasswordEnabled"));
            Check("明文导出剔除启动密码盐",
                Array.Exists(ExportImport.NeverExport,
                    p => p == "Security.StartupPasswordSalt"));
            Check("明文导出剔除启动密码哈希",
                Array.Exists(ExportImport.NeverExport,
                    p => p == "Security.StartupPasswordHash"));
            Check("明文导出剔除启动密码迭代次数",
                Array.Exists(ExportImport.NeverExport,
                    p => p == "Security.StartupPasswordIterations"));

            /* ---- 5. 与备份密码完全独立 ---- */
            var settings = new AppSettings
            {
                Sync = { BackupPassword = "backup-secret" },
            };
            Check("设启动密码成功", StartupPassword.TrySet("gate-secret", out _));
            StartupPassword.MirrorTo(settings.Security);

            // 备份加密照常工作，且启动密码镜像不被它碰
            string secret = "一些用户数据";
            string box = Core.Sync.CryptoBox.Encrypt(secret, settings.Sync.BackupPassword);
            Check("备份密码仍能加密", Core.Sync.CryptoBox.LooksEncrypted(box));
            CheckEqual("备份密码仍能解密",
                Core.Sync.CryptoBox.Decrypt(box, settings.Sync.BackupPassword), secret);
            Check("启动密码镜像没被备份密码影响",
                settings.Security.StartupPasswordEnabled && settings.Security.HasPassword);

            // 整套设置往返（JSON）后两套密码各在各的区段
            var json = JsonSerializer.Serialize(settings, SettingsStore.JsonOptions);
            var back = JsonSerializer.Deserialize<AppSettings>(json, SettingsStore.JsonOptions)!;
            Check("往返后启动密码还在", back.Security.HasPassword);
            Check("往返后启动密码开关还在", back.Security.StartupPasswordEnabled);
            CheckEqual("往返后备份密码没被串位", back.Sync.BackupPassword, "backup-secret");
            Check("两份镜像内容一致",
                back.Security.StartupPasswordSalt == settings.Security.StartupPasswordSalt
                && back.Security.StartupPasswordHash == settings.Security.StartupPasswordHash);

            // 改启动密码不动备份密码，反之亦然
            StartupPassword.TrySet("gate-secret-2", out _);
            StartupPassword.MirrorTo(back.Security);
            CheckEqual("改启动密码后备份密码原样", back.Sync.BackupPassword, "backup-secret");
            back.Sync.BackupPassword = "another-backup";
            Check("改备份密码后启动密码镜像原样",
                StartupPassword.Verify("gate-secret-2"));

            StartupPassword.Clear();
        }
        finally
        {
            StartupPassword.DirOverride = null;
            try { Directory.Delete(tmp, true); }
            catch { /* 临时目录，删不掉也不影响结果 */ }
        }
    }

    /// <summary>
    /// 本地文件加密：写下去是密文、读回来是原文，旧明文能就地迁移。
    /// 这几条直接盯"磁盘上能不能搜到明文"，比只测加解密函数更接近真实风险。
    /// </summary>
    private static void TestLocalEncryption()
    {
        string dir = Path.Combine(Path.GetTempPath(), "clp-sec-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            string file = Path.Combine(dir, "usage.json");
            const string secret = "{\"secret\":\"张三的秘密\"}";

            Core.Security.SecureFile.WriteAllText(file, secret);
            string raw = File.ReadAllText(file);

            Check("加密：文件带密文头", raw.StartsWith("CLP2:"));
            Check("加密：磁盘上不含明文", !raw.Contains("张三的秘密"));
            CheckEqual("加密：能原样读回", Core.Security.SecureFile.ReadAllText(file), secret);

            string legacy = Path.Combine(dir, "legacy.json");
            File.WriteAllText(legacy, "{\"old\":1}");
            Check("加密：旧明文被就地转换", Core.Security.SecureFile.EncryptInPlace(legacy));
            Check("加密：转换后可读", Core.Security.SecureFile.ReadAllText(legacy).Contains("\"old\":1"));

            string log = Path.Combine(dir, "app.log");
            Core.Security.SecureFile.AppendBlock(log, "第一行\n第二行\n");
            Core.Security.SecureFile.AppendBlock(log, "第三行\n");

            Check("加密日志：两批都能解出", Core.Security.SecureFile.ReadLog(log).Contains("第三行"));
            Check("加密日志：磁盘无明文", !File.ReadAllText(log).Contains("第三行"));

            string marker = "秘密标记-" + Guid.NewGuid().ToString("N");
            Core.CoreLog.Info(marker);
            Core.CoreLog.Flush();
            Check("加密日志：CoreLog 写入后磁盘无明文",
                !File.ReadAllText(Core.CoreLog.LogPath).Contains(marker));
            Check("加密日志：CoreLog 能解出",
                Core.Security.SecureFile.ReadLog(Core.CoreLog.LogPath).Contains(marker));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    /// <summary>
    /// 换密钥的断点续做（v4.20.6）。
    ///
    /// 真实事故形态：改密码时新密钥已经写进 vault.json，settings.json 还是旧密文的，
    /// 这时断电/被强杀 —— 重启后新密码打不开旧密文、旧密码已被覆盖，配置永久丢失。
    ///
    /// 这里用真实的三个文件模拟三种现场，验证 <see cref="Core.Settings.VaultRecovery.Recover"/>
    /// 分别做出"收尾 / 回滚"的正确判断，且回滚能把旧 vault 与 DPAPI 缓存**逐字节**还原。
    /// 自检跑在临时数据目录里，结束时把四个文件原样还回去。
    /// </summary>
    private static void TestVaultRecovery()
    {
        string settingsFile = Core.AppPaths.SettingsFile;
        string vaultFile = Core.Settings.DataVault.VaultFile;
        string cacheFile = Core.Settings.DataVault.CachePath;
        string pendingFile = Core.Settings.VaultRecovery.PendingPath;
        var utf8 = new System.Text.UTF8Encoding(false);

        // 现场拍照（不存在记 null），finally 里逐字节还原
        byte[]? SavedOrNull(string path) => File.Exists(path) ? File.ReadAllBytes(path) : null;
        void RestoreOrDelete(string path, byte[]? bytes)
        {
            if (bytes == null) { if (File.Exists(path)) File.Delete(path); }
            else File.WriteAllBytes(path, bytes);
        }

        byte[]? sSettings = SavedOrNull(settingsFile);
        byte[]? sVault = SavedOrNull(vaultFile);
        byte[]? sCache = SavedOrNull(cacheFile);
        byte[]? sPending = SavedOrNull(pendingFile);

        string PendingJson(string stage, string? oldVault, byte[]? oldCache) =>
            ("{\"Version\":1,\"Stage\":\"" + stage + "\",\"OldVaultText\":" +
             (oldVault == null ? "null" : System.Text.Json.JsonSerializer.Serialize(oldVault)) +
             ",\"OldCacheBase64\":" +
             (oldCache == null ? "null" : "\"" + Convert.ToBase64String(oldCache) + "\"") +
             ",\"CreatedUtc\":\"2026-01-01T00:00:00Z\"}");

        // 造一段"需要 vault 密钥"的信封（内容随便，只要格式对）
        const string envelope = "{\"clpVault\":1,\"alg\":\"aes-256-gcm\"," +
                                "\"nonce\":\"AAAAAAAAAAAAAAAA\",\"tag\":\"AAAAAAAAAAAAAAAAAAAAAA==\"," +
                                "\"data\":\"AAAAAAAAAAAA\"}";

        try
        {
            Directory.CreateDirectory(Core.AppPaths.DataDir);

            // ⓪ 没有 pending：什么都不做
            if (File.Exists(pendingFile)) File.Delete(pendingFile);
            Check("vault 恢复：没有 pending 时不做任何事",
                Core.Settings.VaultRecovery.Recover() == Core.Settings.VaultRecovery.Outcome.None);

            /* ① 关闭加密已经写完：设置已是明文 → 收尾，不动 vault.json 现状 */
            File.WriteAllText(settingsFile, "{\"Global\":{}}", utf8);
            File.WriteAllText(pendingFile, PendingJson("disable", "{\"v\":1,\"old\":true}", new byte[] { 9, 9 }), utf8);
            File.WriteAllText(vaultFile, "{\"v\":1,\"new\":true}", utf8);
            if (File.Exists(cacheFile)) File.Delete(cacheFile);

            var r1 = Core.Settings.VaultRecovery.Recover();
            Check("vault 恢复：设置已明文 → 按已完成收尾",
                r1 == Core.Settings.VaultRecovery.Outcome.Completed);
            Check("vault 恢复：收尾后 pending 被删除", !File.Exists(pendingFile));
            CheckEqual("vault 恢复：收尾不改 vault.json", File.ReadAllText(vaultFile), "{\"v\":1,\"new\":true}");

            /* ② 新密钥没生效：设置还是 vault 密文，而缓存里没有能解它的密钥 → 回滚 */
            byte[] oldCacheBytes = { 1, 2, 3, 4 };
            const string oldVaultText = "{\"v\":1,\"salt\":\"OLD\"}";
            File.WriteAllText(settingsFile, Core.Security.LocalCrypto.Encrypt(envelope), utf8);
            if (File.Exists(cacheFile)) File.Delete(cacheFile);
            File.WriteAllText(pendingFile, PendingJson("enable", oldVaultText, oldCacheBytes), utf8);
            File.WriteAllText(vaultFile, "{\"v\":1,\"salt\":\"NEW\"}", utf8);

            var r2 = Core.Settings.VaultRecovery.Recover();
            Check("vault 恢复：新密钥解不开 → 回滚",
                r2 == Core.Settings.VaultRecovery.Outcome.RolledBack);
            CheckEqual("vault 恢复：回滚后 vault.json 逐字还原",
                File.ReadAllText(vaultFile), oldVaultText);
            Check("vault 恢复：回滚后 DPAPI 缓存逐字节还原",
                File.Exists(cacheFile) && File.ReadAllBytes(cacheFile).SequenceEqual(oldCacheBytes));
            Check("vault 恢复：回滚后 pending 被删除", !File.Exists(pendingFile));

            /* ③ 新密钥已生效：缓存里的密钥能解开设置 → 收尾，不动 vault.json */
            byte[] newKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
            File.WriteAllText(settingsFile,
                Core.Security.LocalCrypto.Encrypt(MakeVaultEnvelope(newKey, "{\"Global\":{}}")), utf8);
            File.WriteAllBytes(cacheFile, System.Security.Cryptography.ProtectedData.Protect(
                newKey, Core.Settings.DataVault.EntropyForTest,
                System.Security.Cryptography.DataProtectionScope.CurrentUser));
            File.WriteAllText(pendingFile, PendingJson("enable", "{\"v\":1,\"salt\":\"OLD\"}", null), utf8);
            File.WriteAllText(vaultFile, "{\"v\":1,\"salt\":\"NEW\"}", utf8);

            var r3 = Core.Settings.VaultRecovery.Recover();
            Check("vault 恢复：新密钥已生效 → 收尾",
                r3 == Core.Settings.VaultRecovery.Outcome.Committed);
            Check("vault 恢复：收尾后 vault.json 仍是新内容",
                File.ReadAllText(vaultFile).Contains("\"NEW\""));
            Check("vault 恢复：收尾后不会把旧缓存写回去",
                File.ReadAllBytes(cacheFile).Length > 4);
        }
        finally
        {
            RestoreOrDelete(settingsFile, sSettings);
            RestoreOrDelete(vaultFile, sVault);
            RestoreOrDelete(cacheFile, sCache);
            RestoreOrDelete(pendingFile, sPending);
            Core.Settings.DataVault.ForgetKeyForTest();
        }
    }

    /// <summary>构造一段真实的 vault 信封（供断点恢复用例使用）。</summary>
    private static string MakeVaultEnvelope(byte[] key, string plain)
    {
        byte[] nonce = System.Security.Cryptography.RandomNumberGenerator.GetBytes(12);
        byte[] data = System.Text.Encoding.UTF8.GetBytes(plain);
        byte[] cipher = new byte[data.Length];
        byte[] tag = new byte[16];
        using (var aes = Core.Security.AesGcmFactory.Create(key))
            aes.Encrypt(nonce, data, cipher, tag);

        return "{\"clpVault\":1,\"alg\":\"aes-256-gcm\",\"nonce\":\"" +
               Convert.ToBase64String(nonce) + "\",\"tag\":\"" + Convert.ToBase64String(tag) +
               "\",\"data\":\"" + Convert.ToBase64String(cipher) + "\"}";
    }

    /// <summary>
    /// 密码库（vault.json）进备份载荷（v6.0 云同步 / 换机恢复）。
    ///
    /// 三组用例，各钉一个真事故形状：
    ///   1. **校验**（<see cref="Core.Settings.DataVault.ValidateVaultText"/>）：
    ///      正确密码过、错密码不过、坏 iter / 坏 check 不过、**带 BOM 仍然过**。
    ///      最后那条是专门钉坑的：vault.json 带 UTF-8 BOM，而 `TrimStart()`
    ///      只剥空白不剥 `U+FEFF`，`JsonNode.Parse` 会把 BOM 判成非法起始字节。
    ///   2. **载荷往返**：`SnapshotJson(includeUsage, includeVault)` 里的 `"Vault"`
    ///      必须就是 vault.json 的原始字节；不传 includeVault 时**不许多出这个键**
    ///      （否则所有既有调用点都会带上密码库，备份判据也跟着变）。
    ///   3. **恢复逐字节**：本机换成另一份 vault（同密码、不同 salt）后，用带
    ///      `"Vault"` 的载荷覆盖恢复 → vault.json 必须与载荷里那份**逐字节相等**，
    ///      且旧 salt 的 `vault.cache` 不能留着。反向再验两条：密码不一致不采纳、
    ///      合并模式不换钥、默认（includeVault=false）一条字节都不动。
    ///
    /// ⚠ 全部在当次的数据目录里跑，finally 里把 vault.json / vault.cache /
    /// vault.pending.json 以及本次新生成的 vault-before-restore-*.json 全部还原 ——
    /// 跑一次 --selftest 绝不能改变用户的加密状态。
    /// </summary>
    private static void TestVaultInBackup()
    {
        string vaultFile = Core.Settings.DataVault.VaultFile;
        string cacheFile = Core.Settings.DataVault.CachePath;
        string pendingFile = Core.Settings.VaultRecovery.PendingPath;
        string dir = Core.AppPaths.DataDir;

        static byte[]? SavedOrNull(string path) => File.Exists(path) ? File.ReadAllBytes(path) : null;
        static void RestoreOrDelete(string path, byte[]? bytes)
        {
            if (bytes == null) { if (File.Exists(path)) File.Delete(path); }
            else File.WriteAllBytes(path, bytes);
        }
        static bool SameBytes(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }
        static JsonObject VaultJson(string text) => JsonNode.Parse(text.TrimStart('\uFEFF'))!.AsObject();
        static int NewlineCount(string s)
        {
            int n = 0;
            foreach (char c in s) if (c == '\n') n++;
            return n;
        }

        // 现场拍照（不存在记 null），finally 里逐字节还原
        byte[]? savedVault = SavedOrNull(vaultFile);
        byte[]? savedCache = SavedOrNull(cacheFile);
        byte[]? savedPending = SavedOrNull(pendingFile);

        string[] snapshotsBefore = Directory.Exists(dir)
            ? Directory.GetFiles(dir, "vault-before-restore-*.json")
            : Array.Empty<string>();

        try
        {
            Directory.CreateDirectory(dir);

            if (File.Exists(vaultFile)) File.Delete(vaultFile);
            if (File.Exists(cacheFile)) File.Delete(cacheFile);

            // ---------------- 造一份真 vault ----------------
            Core.Settings.DataVault.Enable("vault-pass");
            Core.Settings.DataVault.CommitKeyChange();       // 收掉 Enable 留下的 pending
            byte[] backupVaultBytes = File.ReadAllBytes(vaultFile);
            string vaultText = File.ReadAllText(vaultFile, System.Text.Encoding.UTF8);

            Check("密码库：vault.json 确实带 UTF-8 BOM（下面那条 BOM 用例才有意义）",
                backupVaultBytes.Length > 3
                && backupVaultBytes[0] == 0xEF && backupVaultBytes[1] == 0xBB
                && backupVaultBytes[2] == 0xBF,
                $"len={backupVaultBytes.Length} 首字节={backupVaultBytes[0]:X2}");

            /* ---- 1. ValidateVaultText ---- */
            Check("密码库校验：正确密码通过",
                Core.Settings.DataVault.ValidateVaultText(vaultText, "vault-pass", out string okErr), okErr);
            Check("密码库校验：错密码不通过",
                !Core.Settings.DataVault.ValidateVaultText(vaultText, "wrong-pass", out _));
            Check("密码库校验：空密码不通过",
                !Core.Settings.DataVault.ValidateVaultText(vaultText, "", out _));
            Check("密码库校验：空文本不通过",
                !Core.Settings.DataVault.ValidateVaultText("", "vault-pass", out _));

            var badIter = VaultJson(vaultText);
            badIter["iter"] = 999;
            Check("密码库校验：iter=999（荒谬 KDF 参数）被拒",
                !Core.Settings.DataVault.ValidateVaultText(badIter.ToJsonString(), "vault-pass", out _));

            var badCheck = VaultJson(vaultText);
            byte[] realCheck = Convert.FromBase64String(badCheck["check"]!.GetValue<string>());
            realCheck[0] ^= 0xFF;
            badCheck["check"] = Convert.ToBase64String(realCheck);
            Check("密码库校验：check 被改坏 → 不通过",
                !Core.Settings.DataVault.ValidateVaultText(badCheck.ToJsonString(), "vault-pass", out _));

            var badVersion = VaultJson(vaultText);
            badVersion["v"] = 2;
            Check("密码库校验：v 不是 1 被拒",
                !Core.Settings.DataVault.ValidateVaultText(badVersion.ToJsonString(), "vault-pass", out _));

            /* 这条专钉 BOM 坑：File.ReadAllText 已经把 BOM 剥掉了，
             * 这里再故意补回去 —— 校验必须照样过。 */
            Check("密码库校验：带 BOM 的文本仍然通过",
                Core.Settings.DataVault.ValidateVaultText("\uFEFF" + vaultText, "vault-pass", out _));

            /* ---- 2. 载荷往返 ---- */
            var payloadSettings = DefaultSettings.Create();
            var exporter = new Core.Sync.SyncService(() => payloadSettings);

            string withVault = exporter.SnapshotJson(includeUsage: true, includeVault: true);
            var withNode = VaultJson(withVault);
            string expectedBase64 = Convert.ToBase64String(File.ReadAllBytes(vaultFile));

            CheckEqual("密码库载荷：\"Vault\" 就是 vault.json 的原始字节（base64）",
                withNode["Vault"]?.GetValue<string>() ?? "", expectedBase64);
            Check("密码库载荷：\"Usage\" 也还在（两个增量互不覆盖）", withNode.ContainsKey("Usage"));

            string withoutVault = exporter.SnapshotJson(includeUsage: true);
            Check("密码库载荷：不传 includeVault 时没有 \"Vault\" 键",
                !VaultJson(withoutVault).ContainsKey("Vault"));
            Check("密码库载荷：默认参数（指纹判据）一个键都不多",
                !VaultJson(exporter.SnapshotJson()).ContainsKey("Vault"));

            string encryptedPayload = Core.Sync.CryptoBox.Encrypt(withVault, "vault-pass");
            string decryptedPayload = Core.Sync.CryptoBox.Decrypt(encryptedPayload, "vault-pass");
            CheckEqual("密码库载荷：加密 → 解密后 \"Vault\" 原样还在",
                VaultJson(decryptedPayload)["Vault"]?.GetValue<string>() ?? "", expectedBase64);

            /* ---- 3. 恢复后逐字节 ---- */

            // 先让本机换成另一把（同一个密码、不同 salt），这样"恢复回去"才是真替换
            Core.Settings.DataVault.Enable("vault-pass");
            Core.Settings.DataVault.CommitKeyChange();
            byte[] localVaultBytes = File.ReadAllBytes(vaultFile);
            Check("密码库恢复：换钥后本机 vault 与备份里那份不同（判据不是空转）",
                !SameBytes(localVaultBytes, backupVaultBytes));
            byte[]? cacheBefore = SavedOrNull(cacheFile);

            var target = DefaultSettings.Create();
            target.Sync.BackupPassword = "vault-pass";
            var restorer = new Core.Sync.SyncService(() => target);
            var outcome = restorer.RestoreFromText(encryptedPayload,
                Core.Sync.RestoreMode.Overwrite, "vault-pass", includeVault: true);

            Check("密码库恢复：标记为已采纳", outcome.VaultAdopted);
            Check("密码库恢复：摘要里写明密码库已一并恢复",
                outcome.Summary.Contains("密码库已一并恢复"), outcome.Summary);
            Check("密码库恢复：vault.json 与载荷里的字节逐字节相等",
                SameBytes(File.ReadAllBytes(vaultFile), backupVaultBytes),
                $"len={new FileInfo(vaultFile).Length}");
            Check("密码库恢复：vault.cache 不再是旧 salt 的缓存",
                !File.Exists(cacheFile) || cacheBefore == null
                || !SameBytes(File.ReadAllBytes(cacheFile), cacheBefore));
            Check("密码库恢复：同一个备份密码能解锁恢复后的 vault",
                Core.Settings.DataVault.VerifyPassword("vault-pass"));
            Check("密码库恢复：恢复前那份 vault 被另存了（可回滚）",
                restorer.LastVaultSnapshotPath != null
                && File.Exists(restorer.LastVaultSnapshotPath)
                && SameBytes(File.ReadAllBytes(restorer.LastVaultSnapshotPath), localVaultBytes),
                restorer.LastVaultSnapshotPath ?? "(null)");

            byte[] afterRestore = File.ReadAllBytes(vaultFile);

            /* 反向①：载荷能解开（密码对），但本机备份密码是另一个 →
             * 这条是"别把用户锁在外面"的硬判据，必须跳过。 */
            byte[] beforeMismatch = File.ReadAllBytes(vaultFile);
            var mismatched = DefaultSettings.Create();
            mismatched.Sync.BackupPassword = "another-pass";
            var mismatchOutcome = new Core.Sync.SyncService(() => mismatched)
                .RestoreFromText(encryptedPayload, Core.Sync.RestoreMode.Overwrite,
                    "vault-pass", includeVault: true);
            Check("密码库恢复：备份密码与本机不同 → 不采纳", !mismatchOutcome.VaultAdopted);
            Check("密码库恢复：不采纳时摘要说清是密码不同",
                mismatchOutcome.Summary.Contains("密码库没有恢复"), mismatchOutcome.Summary);
            Check("密码库恢复：不采纳时 vault.json 一个字节都没动",
                SameBytes(File.ReadAllBytes(vaultFile), beforeMismatch));

            /* 反向②：合并模式不换钥（合并是"取并集"，换钥没有意义） */
            var mergeTarget = DefaultSettings.Create();
            mergeTarget.Sync.BackupPassword = "vault-pass";
            var mergeOutcome = new Core.Sync.SyncService(() => mergeTarget)
                .RestoreFromText(encryptedPayload, Core.Sync.RestoreMode.Merge,
                    "vault-pass", includeVault: true);
            Check("密码库恢复：合并模式不换钥",
                !mergeOutcome.VaultAdopted && SameBytes(File.ReadAllBytes(vaultFile), afterRestore));

            /* 反向③：既有调用点（默认 includeVault=false）行为零变化 */
            var plainTarget = DefaultSettings.Create();
            plainTarget.Sync.BackupPassword = "vault-pass";
            var plainOutcome = new Core.Sync.SyncService(() => plainTarget)
                .RestoreFromText(encryptedPayload, Core.Sync.RestoreMode.Overwrite, "vault-pass");
            Check("密码库恢复：不传 includeVault 时既不采纳也不动文件",
                !plainOutcome.VaultAdopted && SameBytes(File.ReadAllBytes(vaultFile), afterRestore));
            Check("密码库恢复：不传 includeVault 时摘要里也不提密码库",
                !plainOutcome.Summary.Contains("密码库"), plainOutcome.Summary);

            /* ---- 4. 失败提示的英文与分段 ----
             *
             * 这 5 句是 `AppDialog` 的正文，靠 `\n\n` / `\n` 分段。译文一旦
             * 少了或多了换行，界面上就会少一个空行、或者三段挤成一段 ——
             * 而 `SelfTest.I18n` 的英文包体检只查"空译文 / 残留汉字 / 占位符"，
             * **换行数是盲点**（engineer-report 提的，这里补上）。
             *
             * 键就是源码里那串中文的逐字原文：以后改中文（哪怕只挪一下 \n），
             * 这两条会立刻红，提醒去改语言包，而不是留一个永远不会被命中的死键。 */
            string[] dialogLines =
            {
                "✗ 密码库没能恢复，配置也没保存 —— 已退回恢复前的状态。",
                "这次恢复没有生效。\n\n",
                "密码库（vault.json）已经还原成恢复前的样子，本机配置保持原样。\n",
                "请确认磁盘可写、备份密码正确后再试一次。",
                "恢复未完成",
            };

            var enPack = Core.Localization.Loc.PackForTest("en-US");
            string missingEn = "";
            string badBreaks = "";
            foreach (string zh in dialogLines)
            {
                string label = zh.Replace("\n", "⏎");

                if (!enPack.TryGetValue(zh, out string? en) || string.IsNullOrWhiteSpace(en))
                {
                    missingEn += (missingEn.Length > 0 ? " / " : "") + label;
                    continue;
                }

                if (NewlineCount(zh) != NewlineCount(en))
                {
                    badBreaks += (badBreaks.Length > 0 ? " / " : "")
                                 + $"换行 {NewlineCount(zh)}≠{NewlineCount(en)}：{label}";
                }
            }

            Check("密码库恢复失败提示 5 句都有英文译文（键＝源码中文原文）",
                missingEn.Length == 0, missingEn);
            Check("这 5 句英文的换行数与中文原文一致（AppDialog 正文靠 \\n 分段）",
                badBreaks.Length == 0, badBreaks);
        }
        finally
        {
            RestoreOrDelete(vaultFile, savedVault);
            RestoreOrDelete(cacheFile, savedCache);
            RestoreOrDelete(pendingFile, savedPending);
            Core.Settings.VaultRecovery.ClearPending();
            Core.Settings.DataVault.ForgetKeyForTest();

            try
            {
                foreach (string path in Directory.Exists(dir)
                             ? Directory.GetFiles(dir, "vault-before-restore-*.json")
                             : Array.Empty<string>())
                {
                    if (Array.IndexOf(snapshotsBefore, path) >= 0) continue;   // 本来就有，别动
                    File.Delete(path);
                }
            }
            catch { /* 临时目录里的副本，删不掉不影响结论 */ }
        }
    }

    /// <summary>
    /// 换机演练（第 5 组）：两套数据目录对拷，验证"配置 + 钥匙一起过去"。
    ///
    /// 为什么单目录自检证明不了这件事：<see cref="TestVaultInBackup"/> 全程在**同一个**
    /// 数据目录里换 vault 字节，它验的是"文件有没有被换对"，验不了"一台机器的
    /// vault + settings 搬到另一台之后，冷启动能不能读出来、能不能继续保存"。
    /// 而这次改造最怕的形态恰恰是那个 —— 落进只读保护（`_dataLocked`）或者
    /// 保存被静默跳过，用户看到的是"软件还能开，改什么都没反应"。
    ///
    /// 演练形态（全程只碰当次数据目录，finally 逐字节还原）：
    ///   · A（源）：启用加密 + 改主题 + 加一条设备备注 → Save → 出载荷 → 记 vault 哈希；
    ///   · B1（同口令）：B 自己先有一份 vault（同口令、不同盐）→ 覆盖恢复 →
    ///     要求 vault.json 与 A **逐字节相等**、cache 在、pending 没了、恢复前副本在；
    ///     Save 返回 true → **丢内存密钥重启**（只靠 vault.cache）→ 必须能解锁、
    ///     不是只读保护、A 的设置还在 → 再改一项 → 再重启 → 新改的还在；
    ///   · B2（全新机器）：没有 vault、没有备份密码 → 同样拿这份载荷恢复 →
    ///     密码不等，**vault 不许被采纳**，但配置必须恢复成功、能存、重启后不是只读。
    ///
    /// "重启"在同一个进程里用 `DataVault.ForgetKeyForTest()` + `SettingsStore.Load()`
    /// /`UnlockAndReload()` 模拟：内存密钥被丢掉，只剩磁盘上的 vault.json + vault.cache，
    /// 与真实冷启动走的是同一条解锁路径。
    /// </summary>
    private static void TestVaultMachineMoveDrill()
    {
        string dir = Core.AppPaths.DataDir;
        string settingsFile = Core.AppPaths.SettingsFile;
        string settingsBak = settingsFile + ".bak";
        string vaultFile = Core.Settings.DataVault.VaultFile;
        string cacheFile = Core.Settings.DataVault.CachePath;
        string pendingFile = Core.Settings.VaultRecovery.PendingPath;

        /* 只读保护是**进程级**的一次性开关（SettingsStore._dataLocked 只能由
         * UnlockAndReload 清掉）。前面的用例要是把它打开了，这场演练无论怎么跑
         * 都会"保存失败"，判出来的红是假的 —— 直接跳过并说清原因。 */
        if (Core.Settings.SettingsStore.IsDataLocked)
        {
            Skip("换机演练：两套数据目录对拷",
                "进程已处于只读保护（前面的用例留下的），演练判不出东西");
            return;
        }

        static byte[]? Shot(string path) => File.Exists(path) ? File.ReadAllBytes(path) : null;
        static void Put(string path, byte[]? bytes)
        {
            if (bytes == null) { if (File.Exists(path)) File.Delete(path); }
            else File.WriteAllBytes(path, bytes);
        }
        static bool Same(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }
        static string Hash16(byte[] bytes) =>
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))[..16];

        // 现场拍照
        byte[]? sSettings = Shot(settingsFile);
        byte[]? sBak = Shot(settingsBak);
        byte[]? sVault = Shot(vaultFile);
        byte[]? sCache = Shot(cacheFile);
        byte[]? sPending = Shot(pendingFile);
        string[] snapshotsBefore = Directory.Exists(dir)
            ? Directory.GetFiles(dir, "vault-before-restore-*.json")
            : Array.Empty<string>();

        string drillA = Path.Combine(dir, "drill-A");
        var utf8 = new System.Text.UTF8Encoding(false);

        try
        {
            Directory.CreateDirectory(dir);
            Directory.CreateDirectory(drillA);

            /* ---------------- A 机（源） ---------------- */
            if (File.Exists(vaultFile)) File.Delete(vaultFile);
            if (File.Exists(cacheFile)) File.Delete(cacheFile);
            Core.Settings.VaultRecovery.ClearPending();

            Core.Settings.DataVault.Enable("drill-pass");
            Core.Settings.DataVault.CommitKeyChange();

            var src = DefaultSettings.Create();
            src.Sync.BackupPassword = "drill-pass";
            src.Global.Theme = "dark";
            src.Global.DeviceAliases["drill-src"] = "from-A";

            bool savedA = Core.Settings.SettingsStore.Save(src);
            Check("演练A：源机器的配置落盘成功", savedA);

            byte[] aVault = File.ReadAllBytes(vaultFile);
            string payload = new Core.Sync.SyncService(() => src).BuildBackupPayload(out bool payloadEncrypted);

            // 真的落到 drill-A 目录里，证明这份载荷/钥匙是"可以拷走的东西"
            string payloadPath = Path.Combine(drillA, "payload.txt");
            File.WriteAllBytes(Path.Combine(drillA, "vault.json"), aVault);
            File.WriteAllText(payloadPath, payload, utf8);

            /* B 侧一律**从磁盘上那份**载荷恢复，不用内存里的字符串 ——
             * 换机真正的传输动作就是"拷贝一个文件"，这里必须过一遍文件边界。 */
            string payloadFromDisk = File.ReadAllText(payloadPath, System.Text.Encoding.UTF8);
            Check("演练A：载荷落盘再读回来逐字一致（B 侧用的是磁盘上那份）",
                payloadFromDisk == payload, $"{payload.Length} vs {payloadFromDisk.Length} 字符");

            string aHash = Hash16(aVault);
            Log.AppendLine($"  [观测] 演练A（源）：vault.json {aVault.Length} 字节 sha={aHash}；" +
                           $"载荷 {payload.Length} 字符（加密={payloadEncrypted}）；已拷到 {drillA}");

            // 解回来确认这份载荷里确实带着 A 的钥匙（不然下面 B 的"采纳"就是空转）
            string payloadPlain = Core.Sync.CryptoBox.Decrypt(payload, "drill-pass");
            Check("演练A：载荷里的 \"Vault\" 就是 A 的 vault 字节",
                JsonNode.Parse(payloadPlain) is JsonObject po
                && po["Vault"]?.GetValue<string>() == Convert.ToBase64String(aVault));

            /* ---------------- B1：目标机，同口令 ---------------- */

            // B 先有自己的一份 vault：同一个口令、不同 salt —— 这才是"两台机器"
            if (File.Exists(vaultFile)) File.Delete(vaultFile);
            Core.Settings.DataVault.Enable("drill-pass");
            Core.Settings.DataVault.CommitKeyChange();
            byte[] bOwnVault = File.ReadAllBytes(vaultFile);
            Check("演练B1：B 自己的 vault 与 A 的不是同一份（判据不是空转）",
                !Same(bOwnVault, aVault), $"B sha={Hash16(bOwnVault)}");

            // B 的基线配置（用 B 自己的钥加密），随后被载荷整份覆盖
            Core.Settings.SettingsStore.Save(DefaultSettings.Create());
            var sb = Core.Settings.SettingsStore.Load();
            sb.Sync.BackupPassword = "drill-pass";

            var svcB = new Core.Sync.SyncService(() => sb);
            var outcome1 = svcB.RestoreFromText(payloadFromDisk, Core.Sync.RestoreMode.Overwrite,
                "drill-pass", includeVault: true);

            byte[] bVaultAfter = File.ReadAllBytes(vaultFile);
            bool cacheAfter = File.Exists(cacheFile);
            bool pendingAfter = Core.Settings.VaultRecovery.HasPending;
            int snapshotCount = Directory.GetFiles(dir, "vault-before-restore-*.json").Length;

            Log.AppendLine($"  [观测] 演练B1（同口令）：VaultAdopted={outcome1.VaultAdopted}；" +
                           $"Summary=「{outcome1.Summary}」；vault.json {bVaultAfter.Length} 字节 " +
                           $"sha={Hash16(bVaultAfter)}（A={aHash}）；vault.cache={cacheAfter}；" +
                           $"vault.pending={pendingAfter}；vault-before-restore={snapshotCount} 份");

            Check("演练B1：采纳了密码库", outcome1.VaultAdopted);
            Check("演练B1：vault.json 与 A 的逐字节相等", Same(bVaultAfter, aVault),
                $"B sha={Hash16(bVaultAfter)} A sha={aHash}");
            Check("演练B1：vault.cache 存在（新 salt 的缓存已经写出来）", cacheAfter);
            /* 采纳之后、配置落盘之前**必须**留着 pending：
             * 那一段时间磁盘上是"新 vault + 旧密文"，进程要是这时被杀，
             * 下一次启动全靠这份现场自动回滚。落盘成功后才该撤掉（下面那条）。 */
            Check("演练B1：采纳到落盘之间留着 pending 现场（断电靠它回滚）", pendingAfter);
            Check("演练B1：生成了恢复前副本（能回滚）",
                snapshotCount > 0 && File.Exists(svcB.LastVaultSnapshotPath ?? ""));
            Check("演练B1：A 的主题恢复过来了", sb.Global.Theme == "dark", sb.Global.Theme);
            Check("演练B1：A 的设备备注恢复过来了",
                sb.Global.DeviceAliases.TryGetValue("drill-src", out string? fromA) && fromA == "from-A");

            bool savedB1 = Core.Settings.SettingsStore.Save(sb);
            if (savedB1) Core.Settings.DataVault.CommitKeyChange();
            Check("演练B1：按新钥同步落盘成功", savedB1);
            Check("演练B1：落盘成功后 pending 现场已清掉",
                !Core.Settings.VaultRecovery.HasPending);

            // ---- 模拟重启：丢掉内存密钥，只靠磁盘上的 vault.json + vault.cache ----
            Core.Settings.DataVault.ForgetKeyForTest();
            bool unlocked1 = Core.Settings.SettingsStore.UnlockAndReload("drill-pass", out var afterBoot1);

            Log.AppendLine($"  [观测] 演练B1（重启后）：解锁={unlocked1}；" +
                           $"IsDataLocked={Core.Settings.SettingsStore.IsDataLocked}；" +
                           $"LoadFailure={Core.Settings.SettingsStore.LoadFailure ?? "(null)"}；" +
                           $"Theme={afterBoot1.Global.Theme}");

            Check("演练B1：重启后能用备份密码解锁", unlocked1);
            Check("演练B1：重启后不是只读保护", !Core.Settings.SettingsStore.IsDataLocked);
            Check("演练B1：重启后没有加载失败说明",
                string.IsNullOrEmpty(Core.Settings.SettingsStore.LoadFailure),
                Core.Settings.SettingsStore.LoadFailure);
            Check("演练B1：重启后 A 的主题还在", afterBoot1.Global.Theme == "dark");

            // ---- 换机之后的日常改动必须还能落盘，且下一次启动还在 ----
            afterBoot1.Global.DeviceAliases["drill-new"] = "on-B";
            bool savedB1b = Core.Settings.SettingsStore.Save(afterBoot1);
            Check("演练B1：重启后改设置能存进去（Save 返回 true）", savedB1b);

            Core.Settings.DataVault.ForgetKeyForTest();
            Core.Settings.SettingsStore.UnlockAndReload("drill-pass", out var afterBoot2);
            Check("演练B1：再重启后新改的那项还在",
                afterBoot2.Global.DeviceAliases.TryGetValue("drill-new", out string? onB) && onB == "on-B");
            Check("演练B1：再重启后仍不是只读保护", !Core.Settings.SettingsStore.IsDataLocked);

            /* ---- B1-crash：采纳之后、配置落盘之前"断电" ----
             *
             * 这是换钥链上唯一没法靠正常流程验证的形态，也正是 pending 存在的理由：
             * 此刻磁盘上是"新 vault + 旧密文"，下一次启动必须靠 VaultRecovery 自动
             * 退回旧 vault，而不是让用户面对一个两个密码都打不开的配置。 */
            if (File.Exists(vaultFile)) File.Delete(vaultFile);
            if (File.Exists(cacheFile)) File.Delete(cacheFile);
            Core.Settings.VaultRecovery.ClearPending();
            Core.Settings.DataVault.Enable("drill-pass");
            Core.Settings.DataVault.CommitKeyChange();
            byte[] crashOwnVault = File.ReadAllBytes(vaultFile);

            Core.Settings.SettingsStore.Save(DefaultSettings.Create());   // 旧钥下的基线配置
            var crashSettings = Core.Settings.SettingsStore.Load();
            crashSettings.Sync.BackupPassword = "drill-pass";
            var crashOutcome = new Core.Sync.SyncService(() => crashSettings)
                .RestoreFromText(payloadFromDisk, Core.Sync.RestoreMode.Overwrite,
                    "drill-pass", includeVault: true);

            bool crashPending = Core.Settings.VaultRecovery.HasPending;
            byte[] crashAdoptedVault = File.ReadAllBytes(vaultFile);

            // ← 这里"断电"：不做 Save，直接丢掉内存密钥，走下次启动的恢复
            Core.Settings.DataVault.ForgetKeyForTest();
            var recovered = Core.Settings.VaultRecovery.Recover();
            var afterCrash = Core.Settings.SettingsStore.Load();

            byte[] crashVaultRestored = File.ReadAllBytes(vaultFile);
            Log.AppendLine($"  [观测] 演练B1-crash（采纳后未落盘就断电）：采纳={crashOutcome.VaultAdopted}；" +
                           $"pending={crashPending}；启动恢复判定={recovered}；" +
                           $"vault.json sha={Hash16(crashVaultRestored)}" +
                           $"（断电前={Hash16(crashAdoptedVault)}，B 自己={Hash16(crashOwnVault)}）；" +
                           $"IsDataLocked={Core.Settings.SettingsStore.IsDataLocked}；" +
                           $"LoadFailure={Core.Settings.SettingsStore.LoadFailure ?? "(null)"}");

            Check("演练B1-crash：采纳时留了 pending", crashPending);
            Check("演练B1-crash：断电后下次启动判定为回滚",
                recovered == Core.Settings.VaultRecovery.Outcome.RolledBack, recovered.ToString());
            Check("演练B1-crash：vault.json 不再是采纳进来那份",
                !Same(crashVaultRestored, crashAdoptedVault));
            /* 回滚是 `VaultRecovery.RestoreOldState` 用 `UTF8Encoding(false)` 重写文本，
             * 所以 BOM 会被去掉（内容一字不差）。这条按**内容**比，并把这个已知差异
             * 写在这里，免得以后有人把"逐字节"当成崩溃回滚路径的承诺。 */
            Check("演练B1-crash：vault.json 已退回 B 自己那份（内容一致）",
                System.Text.Encoding.UTF8.GetString(crashVaultRestored).TrimStart('\uFEFF')
                == System.Text.Encoding.UTF8.GetString(crashOwnVault).TrimStart('\uFEFF'));
            Check("演练B1-crash：退回后旧口令能解开",
                Core.Settings.DataVault.VerifyPassword("drill-pass"));
            Check("演练B1-crash：退回后不是只读保护", !Core.Settings.SettingsStore.IsDataLocked);
            Check("演练B1-crash：退回后读到的是 B 自己的基线配置",
                afterCrash.Global.Theme == "system", afterCrash.Global.Theme);
            Check("演练B1-crash：退回后 pending 已清掉", !Core.Settings.VaultRecovery.HasPending);

            /* ---------------- B2：全新机器，没有 vault、没有备份密码 ---------------- */
            if (File.Exists(vaultFile)) File.Delete(vaultFile);
            if (File.Exists(cacheFile)) File.Delete(cacheFile);
            Core.Settings.VaultRecovery.ClearPending();
            Core.Settings.DataVault.ForgetKeyForTest();

            Core.Settings.SettingsStore.Save(DefaultSettings.Create());   // 新机器的初始配置
            var s2 = Core.Settings.SettingsStore.Load();
            Check("演练B2：新机器没有备份密码", string.IsNullOrEmpty(s2.Sync.BackupPassword),
                s2.Sync.BackupPassword);

            var svc2 = new Core.Sync.SyncService(() => s2);
            var outcome2 = svc2.RestoreFromText(payloadFromDisk, Core.Sync.RestoreMode.Overwrite,
                "drill-pass", includeVault: true);

            Log.AppendLine($"  [观测] 演练B2（新机器）：VaultAdopted={outcome2.VaultAdopted}；" +
                           $"Summary=「{outcome2.Summary}」；vault.json存在={File.Exists(vaultFile)}；" +
                           $"vault.cache={File.Exists(cacheFile)}；" +
                           $"vault.pending={Core.Settings.VaultRecovery.HasPending}");

            Check("演练B2：密码不同 → 不采纳密码库", !outcome2.VaultAdopted);
            Check("演练B2：摘要说清密码库没恢复",
                outcome2.Summary.Contains("密码库没有恢复"), outcome2.Summary);
            Check("演练B2：没有凭空写出 vault.json", !File.Exists(vaultFile));
            Check("演练B2：没留下 vault.cache", !File.Exists(cacheFile));
            Check("演练B2：没留下 vault.pending.json", !Core.Settings.VaultRecovery.HasPending);
            Check("演练B2：配置本身恢复成功（主题）", s2.Global.Theme == "dark", s2.Global.Theme);

            bool savedB2 = Core.Settings.SettingsStore.Save(s2);
            Check("演练B2：同步落盘成功（没有落进只读保护）", savedB2);

            Core.Settings.DataVault.ForgetKeyForTest();
            var afterBoot3 = Core.Settings.SettingsStore.Load();

            Log.AppendLine($"  [观测] 演练B2（重启后）：" +
                           $"IsDataLocked={Core.Settings.SettingsStore.IsDataLocked}；" +
                           $"LoadFailure={Core.Settings.SettingsStore.LoadFailure ?? "(null)"}；" +
                           $"Theme={afterBoot3.Global.Theme}；" +
                           $"备份密码=「{afterBoot3.Sync.BackupPassword}」");

            Check("演练B2：重启后不是只读保护", !Core.Settings.SettingsStore.IsDataLocked);
            Check("演练B2：重启后没有加载失败说明",
                string.IsNullOrEmpty(Core.Settings.SettingsStore.LoadFailure),
                Core.Settings.SettingsStore.LoadFailure);
            Check("演练B2：重启后恢复的设置还在", afterBoot3.Global.Theme == "dark");
        }
        finally
        {
            Put(settingsFile, sSettings);
            Put(settingsBak, sBak);
            Put(vaultFile, sVault);
            Put(cacheFile, sCache);
            Put(pendingFile, sPending);
            Core.Settings.VaultRecovery.ClearPending();
            Core.Settings.DataVault.ForgetKeyForTest();

            try
            {
                foreach (string path in Directory.Exists(dir)
                             ? Directory.GetFiles(dir, "vault-before-restore-*.json")
                             : Array.Empty<string>())
                {
                    if (Array.IndexOf(snapshotsBefore, path) >= 0) continue;
                    File.Delete(path);
                }
            }
            catch { /* 临时目录里的副本，删不掉不影响结论 */ }

            try { if (Directory.Exists(drillA)) Directory.Delete(drillA, true); }
            catch { /* 同上 */ }
        }
    }
}
