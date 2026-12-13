using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using InputPlus.Core.Security;

namespace InputPlus.Core.Settings;

/// <summary>
/// 本地数据的静态加密（"备份密码"一设，磁盘上就不再有明文用户数据）。
///
/// 为什么需要它：设置文件里躺着搜索记录、常用邮箱地址、宏脚本、
/// 窗口绑定路径这些隐私内容，之前是明文 JSON，任何人拿到这个文件
/// （共享电脑、备份盘、云同步盘）都能直接读。
///
/// 方案（兼顾安全与可用）：
///   · 数据用 AES-256-GCM 加密，每条记录带随机 nonce，篡改会被认证标签抓出来；
///   · 密钥由**备份密码**经 PBKDF2-HMAC-SHA256（60 万次）派生 —— 密码真的参与了加密；
///   · 派生结果用 Windows DPAPI 缓存（<c>vault.cache</c>，绑定当前用户），
///     所以日常启动**不需要每次输密码**；
///   · 缓存丢了（换机器 / 换用户 / 手动删了）才需要输一次密码。
///
/// 这样文件拷到别的电脑上既解不开（DPAPI + 密码），也不会因为
/// 忘记"启动要输密码"而天天被拦一次。
/// </summary>
public static class DataVault
{
    private const int SaltLen = 16;
    private const int NonceLen = 12;
    private const int TagLen = 16;
    private const int KeyLen = 32;
    private const int Iterations = 600_000;
    private const string Magic = "clpVault";

    /// <summary>DPAPI 附加熵：同一用户下别的程序也解不开我们的缓存。</summary>
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("InputPlus.DataVault.v1");

    private static readonly object Gate = new();
    private static byte[]? _key;

    public static string VaultFile => Path.Combine(AppPaths.DataDir, "vault.json");
    private static string CacheFile => Path.Combine(AppPaths.DataDir, "vault.cache");

    /// <summary>DPAPI 缓存文件路径（换密钥的断点恢复需要直接读写它）。</summary>
    internal static string CachePath => CacheFile;

    /// <summary>是否已启用加密（存在 vault.json）。</summary>
    public static bool IsEnabled => File.Exists(VaultFile);

    /// <summary>当前会话是否已拿到密钥。</summary>
    public static bool IsUnlocked { get { lock (Gate) return _key != null; } }

    /// <summary>这段文本是不是加密后的信封。</summary>
    public static bool LooksEncrypted(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        // 加密后是紧凑的 JSON，明文设置的第一个非空白字符是 '{'，
        // 快速判断能省掉绝大多数 JSON 解析
        if (!text.TrimStart().StartsWith('{')) return false;
        try
        {
            var node = JsonNode.Parse(text);
            return node?[Magic]?.GetValue<int>() == 1;
        }
        catch { return false; }
    }

    // ---------------- 密钥生命周期 ----------------

    /// <summary>
    /// 启用加密：用密码派生密钥，写 vault.json 与 DPAPI 缓存。
    /// 调用方负责在此之前把设置以加密形式重新保存一次。
    ///
    /// ⚠ **换密钥是有中间态的**：新密钥一写进 vault.json，磁盘上那份
    /// 旧密文（用旧密钥加密的 settings.json）就再也解不开了。
    /// 所以这里是"两段式"：
    ///   1. <see cref="Enable"/> 记下旧密钥/旧文件（回滚点），装上新的；
    ///   2. 调用方把设置按新密钥写盘成功 → <see cref="CommitKeyChange"/>；
    ///      写盘失败 → <see cref="RollbackKeyChange"/>。
    /// 早先没有这一步：Save 失败时异常被吞掉，vault.json 已经是新密钥，
    /// settings.json 还是旧密文 —— 两个密码都打不开，配置永久丢失。
    /// </summary>
    public static void Enable(string password)
    {
        if (string.IsNullOrWhiteSpace(password))
            throw new ArgumentException("密码不能为空", nameof(password));

        lock (Gate)
        {
            Directory.CreateDirectory(AppPaths.DataDir);

            // 回滚点：必须在改动任何文件之前抓下来
            _undoVaultText = File.Exists(VaultFile) ? File.ReadAllText(VaultFile) : null;
            _undoCacheBytes = File.Exists(CacheFile) ? File.ReadAllBytes(CacheFile) : null;
            _undoKey = _key;
            _keyChangePending = true;

            /* 落盘保护：进程在中途被强杀时，下次启动靠它回滚。
             * 必须在写 vault.json 之前写。 */
            VaultRecovery.WritePending("enable");

            byte[] salt = RandomNumberGenerator.GetBytes(SaltLen);
            byte[] key = Derive(password, salt, Iterations);

            var meta = new JsonObject
            {
                ["v"] = 1,
                ["kdf"] = "pbkdf2-sha256",
                ["iter"] = Iterations,
                ["salt"] = Convert.ToBase64String(salt),
                ["check"] = Convert.ToBase64String(CheckOf(key)),
            };
            WriteVaultText(meta.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            _key = key;
            WriteCache(key);
        }
    }

    private static string? _undoVaultText;
    private static byte[]? _undoCacheBytes;
    private static byte[]? _undoKey;
    private static bool _keyChangePending;

    /// <summary>
    /// 新密钥下的设置已经写盘成功 → 回滚点作废。
    /// 不调用也不影响正确性（下次 Enable 会覆盖回滚点），但会多留一份旧密钥在内存里。
    /// </summary>
    public static void CommitKeyChange()
    {
        lock (Gate)
        {
            _keyChangePending = false;
            if (_undoKey != null) CryptographicOperations.ZeroMemory(_undoKey);
            _undoKey = null;
            _undoVaultText = null;
            _undoCacheBytes = null;
            VaultRecovery.ClearPending();     // 新密钥已落盘成功，断电保护现场可以撤了
        }
    }

    /// <summary>
    /// 新密钥没能落盘 → 把 vault.json / 缓存 / 内存密钥全部退回去，
    /// 让"旧密钥 + 旧密文"这个一致状态继续可用。
    /// </summary>
    public static void RollbackKeyChange()
    {
        lock (Gate)
        {
            if (!_keyChangePending) return;
            _keyChangePending = false;

            try
            {
                if (_undoVaultText == null) TryDelete(VaultFile);
                else WriteVaultText(_undoVaultText);

                if (_undoCacheBytes == null) TryDelete(CacheFile);
                else File.WriteAllBytes(CacheFile, _undoCacheBytes);

                CoreLog.Warn("[加密] 换密钥失败，已回滚到原密钥（配置没有丢失）");
            }
            catch (Exception ex)
            {
                CoreLog.Error("[加密] 回滚密钥失败 —— 配置可能已无法读取", ex);
            }

            _key = _undoKey;          // 旧密钥（之前没加密时是 null）
            _undoKey = null;
            _undoVaultText = null;
            _undoCacheBytes = null;
            VaultRecovery.ClearPending();   // 已经回滚到一致状态，断电保护现场不需要了
        }
    }

    /// <summary>
    /// 关闭加密：删掉 vault.json 与缓存，清空内存密钥。
    /// 调用方负责把设置改存成明文。
    ///
    /// ⚠ 和 <see cref="Enable"/> 一样是两段式：删掉 vault.json 之后，
    /// 磁盘上那份密文就再也解不开了。所以这里也记回滚点 ——
    /// 调用方写明文失败时必须 <see cref="RollbackKeyChange"/>，
    /// 否则"关掉加密"失败 = 配置永久读不出来。
    /// </summary>
    public static void Disable()
    {
        lock (Gate)
        {
            _undoVaultText = File.Exists(VaultFile) ? File.ReadAllText(VaultFile) : null;
            _undoCacheBytes = File.Exists(CacheFile) ? File.ReadAllBytes(CacheFile) : null;
            _undoKey = _key;
            _keyChangePending = true;

            /* 和 Enable 一样：先落盘旧状态，删 vault 之后才断电也能救回来。 */
            VaultRecovery.WritePending("disable");

            _key = null;
            TryDelete(VaultFile);
            TryDelete(CacheFile);
        }
    }

    /// <summary>用密码解锁。密码不对返回 false（不会覆盖已有密钥）。</summary>
    public static bool UnlockWithPassword(string password)
    {
        lock (Gate)
        {
            if (!TryReadMeta(out var salt, out var iter, out var check)) return false;

            byte[] key = Derive(password, salt, iter);
            if (!CryptographicOperations.FixedTimeEquals(CheckOf(key), check)) return false;

            _key = key;
            WriteCache(key);
            return true;
        }
    }

    /// <summary>
    /// 删掉设置文件旁边可能残留的**明文**副本（`.bak` / `.broken` / `.tmp`）。
    ///
    /// 为什么必须做：`.bak` 是"上次保存前的副本"。启用加密之前写下的那份就是明文，
    /// 留在同一个目录里等于把加密白做了 —— 而且它长得和正牌设置一模一样，
    /// 用户拷走整个文件夹时根本不会注意到。
    ///
    /// 只删确认是明文 JSON 的那些；已经是密文的副本保留（那是有效的回退点）。
    /// 返回删了几个。
    /// </summary>
    public static int PurgePlaintextCopies(string settingsFile)
    {
        int removed = 0;
        foreach (string suffix in new[] { ".bak", ".broken", ".tmp" })
        {
            try
            {
                string path = settingsFile + suffix;
                if (!File.Exists(path)) continue;

                string text = File.ReadAllText(path);
                if (LooksEncrypted(text)) continue;          // 密文副本留着
                if (!text.TrimStart().StartsWith('{')) continue;   // 不是 JSON，别乱删

                if (suffix == ".broken")
                {
                    /* 损坏副本是用户最后的恢复线索：只加密，不删除。 */
                    SecureFile.EncryptInPlace(path);
                    continue;
                }

                File.Delete(path);
                removed++;
                CoreLog.Info($"[加密] 已删除明文副本 {Path.GetFileName(path)}");
            }
            catch (Exception ex)
            {
                CoreLog.Warn("[加密] 清理明文副本失败：" + ex.Message);
            }
        }
        return removed;
    }

    /// <summary>
    /// 尝试用 DPAPI 缓存解锁（日常启动走这条）。
    /// 缓存不存在 / 换了用户 / 换机器 → 返回 false，由上层提示输密码。
    /// </summary>
    public static bool TryUnlockCached()
    {
        lock (Gate)
        {
            if (!IsEnabled) return false;
            if (_key != null) return true;

            try
            {
                if (!File.Exists(CacheFile)) return false;
                if (!TryReadMeta(out _, out _, out byte[] check))
                {
                    CoreLog.Warn("[加密] vault.json 元数据无效，缓存密钥不能使用");
                    return false;
                }

                byte[] wrapped = File.ReadAllBytes(CacheFile);
                byte[] key = ProtectedData.Unprotect(wrapped, Entropy, DataProtectionScope.CurrentUser);
                if (key.Length != KeyLen) return false;

                /* 缓存可能在改密码/写入失败后变成旧的：必须用 vault.json 的校验值确认，
                 * 否则会用旧密钥去解新密文，表现为“密码正确却永远打不开”。 */
                if (!CryptographicOperations.FixedTimeEquals(CheckOf(key), check))
                {
                    CoreLog.Warn("[加密] 缓存密钥与 vault.json 不匹配，删除旧缓存并要求输入密码");
                    TryDelete(CacheFile);
                    return false;
                }

                _key = key;
                return true;
            }
            catch (Exception ex)
            {
                CoreLog.Warn("[加密] 缓存解锁失败（需要输密码）：" + ex.Message);
                return false;
            }
        }
    }

    /// <summary>
    /// 换密码：用新密码重新派生密钥并覆盖 vault.json。
    /// 必须在**旧密钥仍可用于读写**的时候调用 —— 调用方先换、再立刻 Save，
    /// Save 会用新密钥加密。
    /// </summary>
    public static void ChangePassword(string newPassword) => Enable(newPassword);

    // ---------------- 断点恢复用的小工具 ----------------

    /// <summary>
    /// 直接读出 DPAPI 缓存里的密钥（**不**与 vault.json 校验）。
    ///
    /// 只给 <see cref="VaultRecovery"/> 用：换密钥中途崩溃时，缓存里可能已经是
    /// 新密钥而 vault.json 还是旧的（或反过来），正是要靠这个"不对齐"来判断
    /// 当时到底写完了没有。日常路径必须继续走 <see cref="TryUnlockCached"/>。
    /// </summary>
    internal static byte[]? ReadCachedKeyForRecovery()
    {
        try
        {
            if (!File.Exists(CacheFile)) return null;
            byte[] key = ProtectedData.Unprotect(
                File.ReadAllBytes(CacheFile), Entropy, DataProtectionScope.CurrentUser);
            return key.Length == KeyLen ? key : null;
        }
        catch (Exception ex)
        {
            CoreLog.Warn("[加密] 读取缓存密钥失败：" + ex.Message);
            return null;
        }
    }

    /// <summary>自检用：DPAPI 的附加熵（与真实缓存文件保持同一份）。</summary>
    internal static byte[] EntropyForTest => Entropy;

    /// <summary>用**指定**密钥试解一段 vault 信封（不动当前会话密钥）。</summary>
    internal static bool CanDecryptEnvelope(byte[] key, string text)
    {
        if (!LooksEncrypted(text)) return false;
        try
        {
            var node = JsonNode.Parse(text)!;
            byte[] nonce = Convert.FromBase64String(node["nonce"]!.GetValue<string>());
            byte[] tag = Convert.FromBase64String(node["tag"]!.GetValue<string>());
            byte[] data = Convert.FromBase64String(node["data"]!.GetValue<string>());

            byte[] plain = new byte[data.Length];
            using var aes = AesGcmFactory.Create(key.AsSpan());
            aes.Decrypt(nonce, data, tag, plain);
            return true;
        }
        catch
        {
            return false;   // 密钥不对 / 被篡改：都算"解不开"
        }
    }

    // ---------------- 加解密 ----------------

    /// <summary>加密一段文本；未启用加密时原样返回。</summary>
    public static string Encrypt(string plain)
    {
        lock (Gate)
        {
            if (_key == null) return plain;

            byte[] nonce = RandomNumberGenerator.GetBytes(NonceLen);
            byte[] plainBytes = Encoding.UTF8.GetBytes(plain);
            byte[] cipher = new byte[plainBytes.Length];
            byte[] tag = new byte[TagLen];

            using var aes = AesGcmFactory.Create(_key.AsSpan());
            aes.Encrypt(nonce, plainBytes, cipher, tag);

            var env = new JsonObject
            {
                [Magic] = 1,
                ["alg"] = "aes-256-gcm",
                ["nonce"] = Convert.ToBase64String(nonce),
                ["tag"] = Convert.ToBase64String(tag),
                ["data"] = Convert.ToBase64String(cipher),
            };
            return env.ToJsonString();
        }
    }

    /// <summary>
    /// 解密。未启用加密 / 不是信封格式时原样返回。
    /// 密钥不对或内容被篡改时返回 null（调用方必须当作"读不到"处理，
    /// 绝不能拿 null 当空配置去覆盖原文件）。
    /// </summary>
    public static string? Decrypt(string text)
    {
        lock (Gate)
        {
            if (!LooksEncrypted(text)) return text;
            if (_key == null) return null;

            try
            {
                var node = JsonNode.Parse(text)!;
                byte[] nonce = Convert.FromBase64String(node["nonce"]!.GetValue<string>());
                byte[] tag = Convert.FromBase64String(node["tag"]!.GetValue<string>());
                byte[] data = Convert.FromBase64String(node["data"]!.GetValue<string>());

                byte[] plain = new byte[data.Length];
                using var aes = AesGcmFactory.Create(_key.AsSpan());
                aes.Decrypt(nonce, data, tag, plain);
                return Encoding.UTF8.GetString(plain);
            }
            catch (Exception ex)
            {
                CoreLog.Error("解密本地数据失败", ex);
                return null;
            }
        }
    }

    /// <summary>
    /// 备份密码是否真的能把数据解回来（用于界面提示"密码已生效"）。
    /// 只校验密钥能否派生并匹配校验值，不动数据。
    /// </summary>
    public static bool VerifyPassword(string password)
    {
        lock (Gate)
        {
            if (!IsEnabled) return true;
            if (!TryReadMeta(out var salt, out var iter, out var check)) return false;
            return CryptographicOperations.FixedTimeEquals(CheckOf(Derive(password, salt, iter)), check);
        }
    }

    // ---------------- 备份恢复：校验与采纳 ----------------

    /// <summary>
    /// vault.json 允许的最大字节数。真实文件是 130 字节左右，给到 64 KB 是
    /// 为了留足"以后多存几个字段"的余地，同时挡住"被塞了一个超大文件"这种情况
    /// （它会被 base64 进备份载荷，也会在采纳时被反复解析）。
    /// 备份侧与恢复侧共用这一把尺子，避免"能写进去、读不回来"。
    /// </summary>
    internal const int MaxVaultBytes = 65536;

    /// <summary>
    /// 校验一段 vault.json 文本能不能被 <paramref name="password"/> 打开。
    ///
    /// 为什么恢复备份时必须先过这一关：备份里带的 vault.json 决定**磁盘上的密钥**，
    /// 采纳一份用别的密码加密的 vault，等于让用户按界面上显示的那个备份密码
    /// 永远解不开自己的配置 —— 加载路径会进只读保护（SettingsStore 的
    /// `_dataLocked`），之后每次保存都静默跳过，用户只会看到"设置改不动了"。
    ///
    /// 判据与 <see cref="UnlockWithPassword"/> **完全同源**：同一个 salt / iter 派生，
    /// 同一个 <see cref="CheckOf"/> 比对，不另造一套算法，避免出现
    /// "校验能过、真解锁过不了"这种自相矛盾。
    ///
    /// ⚠ vault.json 是**带 UTF-8 BOM** 的文本，而 JsonNode.Parse(string) 不认 BOM
    /// （会报 "0xEF 不是合法值的开头"）。所以这里显式 TrimStart('\uFEFF') ——
    /// 用 `text.TrimStart()` 是不够的，它只剥空白，不剥 BOM。
    /// </summary>
    /// <param name="text">vault.json 的完整文本（可带 BOM）。</param>
    /// <param name="password">要验证的密码（通常是本机备份密码）。</param>
    /// <param name="error">不通过时的人话原因（用于日志与恢复摘要）。</param>
    internal static bool ValidateVaultText(string text, string password, out string error)
    {
        error = "";

        if (string.IsNullOrWhiteSpace(text)) { error = "内容为空"; return false; }
        if (string.IsNullOrEmpty(password)) { error = "没有可用的密码"; return false; }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(text.TrimStart('\uFEFF'));
        }
        catch (Exception ex)
        {
            error = "不是有效 JSON：" + ex.Message;
            return false;
        }

        if (node is not JsonObject obj) { error = "不是 JSON 对象"; return false; }

        int version;
        try { version = obj["v"]?.GetValue<int>() ?? 0; } catch { version = 0; }
        if (version != 1) { error = $"版本不是 1（{version}）"; return false; }

        /* KDF 只认我们自己写的那一种；老文件没有 kdf 字段时按默认值算
         * （Enable 写出的一定有，这里兼容手工整理过 / 早期版本的文件）。 */
        string kdf;
        try { kdf = obj["kdf"]?.GetValue<string>() ?? "pbkdf2-sha256"; } catch { kdf = ""; }
        if (!kdf.Equals("pbkdf2-sha256", StringComparison.OrdinalIgnoreCase))
        {
            error = "不支持的密钥派生算法：" + (kdf.Length > 0 ? kdf : "(空)");
            return false;
        }

        byte[] salt;
        try { salt = Convert.FromBase64String(obj["salt"]?.GetValue<string>() ?? ""); }
        catch { salt = Array.Empty<byte>(); }
        if (salt.Length == 0) { error = "缺少 salt"; return false; }

        byte[] check;
        try { check = Convert.FromBase64String(obj["check"]?.GetValue<string>() ?? ""); }
        catch { check = Array.Empty<byte>(); }
        if (check.Length == 0) { error = "缺少 check"; return false; }

        int iterations;
        try { iterations = obj["iter"]?.GetValue<int>() ?? Iterations; } catch { iterations = 0; }

        /* 防呆：手改过的文件可能给出荒谬的迭代次数（几亿次 → 这里会卡死，
         * 而这段代码跑在恢复流程里）。与 CryptoBox 的尺子保持一致。 */
        if (iterations < 10_000 || iterations > 10_000_000)
        {
            error = $"KDF 迭代次数不合理（{iterations}）";
            return false;
        }

        byte[] key = Derive(password, salt, iterations);
        try
        {
            if (!CryptographicOperations.FixedTimeEquals(CheckOf(key), check))
            {
                error = "密码不对（校验值不匹配）";
                return false;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }

        return true;
    }

    /// <summary>
    /// 用备份里那份 vault.json 的**原始字节**替换本机密钥元数据，然后立刻按新 salt 解锁。
    ///
    /// 为什么传字节而不是文本：vault.json 带 UTF-8 BOM + CRLF，按 string 重写会变成
    /// "BOM + 一点 BOM"（`Encoding.UTF8` 自己会写前导码）或者把换行改写掉 ——
    /// 解析结果一样，但"恢复后逐字节一致"这条承诺就没了，日后对比两份文件也说不清。
    ///
    /// 顺序是有意的：
    ///   1. 先原子写 vault.json；
    ///   2. 再删 DPAPI 缓存 —— 缓存里是**旧 salt** 派生的密钥，留着只会让
    ///      <see cref="TryUnlockCached"/> 多一次必然失败的尝试；
    ///   3. 丢掉内存里的旧密钥，按新 salt 重新派生并解锁（顺带把新缓存写出来）。
    ///
    /// 第 3 步失败说明这份 vault 与本机密码其实不匹配 —— 调用方**必须**回滚
    /// （见 <see cref="RollbackVaultSnapshot"/>），否则磁盘会停在
    /// "新 vault + 旧密钥密文"这个稳态，下次启动就是永久只读。
    /// </summary>
    /// <returns>写盘并且解锁成功返回 true。</returns>
    internal static bool AdoptVault(byte[] vaultBytes, string password)
    {
        if (vaultBytes == null || vaultBytes.Length == 0) return false;
        if (string.IsNullOrWhiteSpace(password)) return false;

        lock (Gate)
        {
            Directory.CreateDirectory(AppPaths.DataDir);

            /* 落盘保护：从这一刻起，磁盘上"新 vault + 旧密钥密文"的中间态
             * 是真实存在的。进程要是在调用方把设置按新钥重写之前被杀掉，
             * 下次启动靠这份 pending 自动回滚（与改密码时同一套机制）。 */
            VaultRecovery.WritePending("restore");

            WriteVaultBytes(vaultBytes);
            TryDelete(CacheFile);
            _key = null;
            _undoVaultText = null;
            _undoCacheBytes = null;
            _undoKey = null;
        }

        return UnlockWithPassword(password);
    }

    /// <summary>
    /// 采纳 vault 之后紧接着的同步保存失败了 → 把 vault.json 退回恢复前的样子。
    ///
    /// <paramref name="snapshotPath"/> 为 null 表示"恢复前本机根本没有 vault.json"，
    /// 那就把刚写进去的那份删掉（恢复前的状态就是"没加密"）。
    ///
    /// 缓存一定是旧 salt 的，直接删；然后把内存密钥按 <paramref name="password"/>
    /// 重新派生一次，让这次会话能继续按**旧钥**读写配置 —— 不然界面里所有保存
    /// 都会因为"加密已启用但未解锁"被静默跳过。
    /// </summary>
    internal static void RollbackVaultSnapshot(string? snapshotPath, string? password)
    {
        bool restored = false;

        lock (Gate)
        {
            try
            {
                if (string.IsNullOrEmpty(snapshotPath))
                {
                    TryDelete(VaultFile);          // 恢复前没有 vault = 恢复前没加密
                }
                else
                {
                    WriteVaultBytes(File.ReadAllBytes(snapshotPath));
                }

                TryDelete(CacheFile);
                _key = null;
                _keyChangePending = false;
                _undoVaultText = null;
                _undoCacheBytes = null;
                _undoKey = null;
                restored = true;
            }
            catch (Exception ex)
            {
                CoreLog.Error("[加密] 回滚 vault.json 失败 —— 配置可能已无法读取", ex);
            }
        }

        if (!restored) return;

        /* 已经回到恢复前的一致状态，采纳时写下的断电保护现场可以撤了
         * （留着它下次启动会拿它再判一遍，没有必要）。 */
        VaultRecovery.ClearPending();

        if (string.IsNullOrEmpty(snapshotPath) || string.IsNullOrWhiteSpace(password)) return;
        if (!UnlockWithPassword(password))
        {
            CoreLog.Warn("[加密] 回滚后无法用备份密码重新解锁（这次会话需要重新输入一次密码）");
        }
    }

    // ---------------- 内部 ----------------

    private static byte[] Derive(string password, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations,
            HashAlgorithmName.SHA256, KeyLen);

    /// <summary>密钥校验值（只存前 8 字节，够用且不泄露密钥）。</summary>
    private static byte[] CheckOf(byte[] key)
    {
        byte[] mac = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes("clp-vault-check"));
        return mac[..8];
    }

    private static bool TryReadMeta(out byte[] salt, out int iterations, out byte[] check)
    {
        salt = Array.Empty<byte>();
        iterations = Iterations;
        check = Array.Empty<byte>();
        try
        {
            if (!File.Exists(VaultFile)) return false;
            var node = JsonNode.Parse(File.ReadAllText(VaultFile, Encoding.UTF8));
            if (node == null) return false;
            salt = Convert.FromBase64String(node["salt"]!.GetValue<string>());
            iterations = node["iter"]?.GetValue<int>() ?? Iterations;
            check = Convert.FromBase64String(node["check"]!.GetValue<string>());
            return salt.Length > 0 && check.Length > 0;
        }
        catch (Exception ex)
        {
            CoreLog.Warn("[加密] vault.json 读取失败：" + ex.Message);
            return false;
        }
    }

    private static void WriteCache(byte[] key)
    {
        try
        {
            byte[] wrapped = ProtectedData.Protect(key, Entropy, DataProtectionScope.CurrentUser);
            string tmp = CacheFile + ".tmp";
            File.WriteAllBytes(tmp, wrapped);
            File.Move(tmp, CacheFile, true);
        }
        catch (Exception ex)
        {
            // 缓存写不了不影响本次会话，只是下次启动要输密码。
            // 但必须删掉旧缓存：否则旧密钥会残留并被 TryUnlockCached 当成新密钥。
            CoreLog.Warn("[加密] 密钥缓存写入失败，已删除旧缓存：" + ex.Message);
            TryDelete(CacheFile);
        }
    }

    /// <summary>vault.json 必须先写临时文件再原子换位，避免断电留下半个元数据文件。</summary>
    private static void WriteVaultText(string text)
    {
        string tmp = VaultFile + ".tmp";
        File.WriteAllText(tmp, text, Encoding.UTF8);
        File.Move(tmp, VaultFile, true);
    }

    /// <summary>
    /// 按**原始字节**原子写 vault.json（恢复备份时用）。
    /// 不用 <see cref="WriteVaultText"/> 是为了保住 BOM 与换行符逐字节一致：
    /// 把一段已经带 BOM 的字符串再按 UTF-8 写一遍，会得到两个 BOM。
    /// </summary>
    private static void WriteVaultBytes(byte[] bytes)
    {
        string tmp = VaultFile + ".tmp";
        File.WriteAllBytes(tmp, bytes);
        File.Move(tmp, VaultFile, true);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) { CoreLog.Warn($"[加密] 删除 {Path.GetFileName(path)} 失败：" + ex.Message); }
    }

    /// <summary>仅供自检：强制清空内存密钥（模拟"重启"）。</summary>
    internal static void ForgetKeyForTest()
    {
        lock (Gate) _key = null;
    }

    /// <summary>
    /// 仅供自检：直接注入内存密钥，不碰磁盘上的 vault.json。
    /// 用于验证加解密算法本身，又不会污染用户真实数据。
    /// </summary>
    internal static void SetKeyForTest(byte[] key)
    {
        lock (Gate) _key = key;
    }

    /// <summary>仅供自检：当前是否持有密钥。</summary>
    internal static bool HasKeyForTest => _key != null;
}
