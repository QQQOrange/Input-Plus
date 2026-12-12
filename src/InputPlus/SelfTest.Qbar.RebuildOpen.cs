using System;
using System.IO;
using InputPlus.Core;
using InputPlus.Core.Qbar;
using InputPlus.Core.Qbar.Search;

namespace InputPlus;

/// <summary>
/// 自检：点「重建索引」→ 没有进度条 → 直接提示「索引打开失败」（用户现场 2026-12-12）。
///
/// ── 现场的形状 ────────────────────────────────────────────────────
///
/// 用户点「重建索引」，界面既不显示进度条、也没有任何"正在重建"的过程，
/// 只有一句「索引打开失败」。日志里是
/// `ipidx_open` 返回 <b>-6</b>（`创建写入器失败：Failed to acquire Lockfile … code: 5`）。
///
/// ── 为什么这组用例必须存在 ────────────────────────────────────────
///
/// 修法（<see cref="QbarIndex"/> 的 `RequestRebuildCore`：先等老线程退出 → 再关 writer →
/// 最后才开门）是**顺序修复**，而顺序最容易在以后被"顺手整理一下"改回去 ——
/// 改回去之后的所有症状都不响亮：只是"某一个用户偶尔点了没反应"。
/// 所以这里要钉住三件事：
/// <list type="number">
/// <item><b>根因本身</b>：同一份索引目录，不关闭就再开一次**必然**返回 -6。
///   这一条如果哪天变成 0，说明 ipidx / tantivy 的行为变了，整套修法的前提就不成立 ——
///   那时该重新论证，而不是来这里改小这条断言。</item>
/// <item><b>dryRun 的守卫</b>：自检走的重建请求（<see cref="QbarIndex.RequestRebuildForTest"/>）
///   **不许**关掉真实 writer。守卫一旦被删，一条自检用例就能把用户那份索引的 writer 关掉。</item>
/// <item><b>修复后的形状</b>：原来必 -6 的第二次打开，经过 "接班"（
///   <see cref="QbarIndex.QuiesceWriterForTest"/>，即生产代码那两行）之后必须成功。</item>
/// </list>
///
/// 这组用例会切换**全局**索引引擎（<see cref="TantivyApi.CurrentDir"/> 是进程级的），
/// 所以 finally 里一律还原成进来时那个目录 —— 不还原的话，后面所有索引断言都会在
/// 一份临时目录上跑，红得莫名其妙。
/// 临时目录取 <see cref="Path.GetTempPath"/> 下的唯一名字，**绝不**碰用户的数据目录。
///
/// 单独跑：<c>InputPlus.exe --selftest --only=QbarRebuildOpen</c>。
/// </summary>
public static partial class SelfTest
{
    private static void TestQbarRebuildOpen()
    {
        Section("索引重建：先接班再开门");

        if (!TantivyApi.IsAvailable)
        {
            Check("qbar 重建打开：ipidx 可用", false, "ipidx 不可用：" + TantivyApi.StatusText);
            return;
        }

        string dir = Path.Combine(Path.GetTempPath(), "ip-qbar-rebuild-" + Guid.NewGuid().ToString("N"));
        string prev = TantivyApi.CurrentDir;
        try
        {
            Directory.CreateDirectory(dir);

            // ───────── 1. 现场根因的可执行证据 ─────────
            TantivyApi.Close();
            int r1 = TantivyApi.OpenEx(dir);
            Check("r1: 首次打开 == 0", r1 == 0, "rc=" + r1 + " " + TantivyApi.LastError);

            /* ★ 这一条如果**不是 -6**，说明"点了重建就打不开索引"的根因不是
             * "同一份索引同时只允许一个 IndexWriter"（连同一进程内也不行）——
             * 那样整套修法的前提就错了，要停下来重新论证，而不是改这条断言。 */
            int r2 = TantivyApi.OpenEx(dir);
            Check("r2: 不关闭就再开必然 -6（现场根因）", r2 == -6,
                "rc=" + r2 + " " + TantivyApi.LastError);

            TantivyApi.Close();
            int r3 = TantivyApi.OpenEx(dir);
            Check("r3: 关掉之后又能打开 == 0", r3 == 0, "rc=" + r3 + " " + TantivyApi.LastError);

            // ───────── 2. dryRun 不许动 writer ─────────
            string before = TantivyApi.CurrentDir;
            Check("dryRun: 用例开始前索引确实是开着的（否则下面那条断言测不到东西）",
                before.Length > 0, "CurrentDir=" + (before.Length == 0 ? "（空）" : before));

            QbarIndex.RequestRebuildForTest();

            Check("dryRun: 自检的重建请求不许关掉真实 writer（CurrentDir 不能变）",
                string.Equals(TantivyApi.CurrentDir, before, StringComparison.OrdinalIgnoreCase),
                "之前 " + before + " → 之后 "
                + (TantivyApi.CurrentDir.Length == 0 ? "（空）" : TantivyApi.CurrentDir));

            /* RequestRebuildForTest 走的是**真记账**：槽位占上了、状态机停在 Rebuilding。
             * 先还原再继续 —— 否则第三组会在一份"槽位已占、状态是重建中"的环境里跑，
             * 收尾留下的 Rebuilding 还会污染后面所有索引断言。
             * ResetForTest 同时会关掉 writer，正好是第三组要的起点。 */
            QbarIndex.ResetForTest();

            // ───────── 3. 修复后的形状：接班之后再开门必须成功 ─────────
            int r4 = TantivyApi.OpenEx(dir);
            Check("修复后: 接班前先打开一次 == 0", r4 == 0, "rc=" + r4 + " " + TantivyApi.LastError);

            QbarIndex.QuiesceWriterForTest();

            Check("修复后: 接班会把 writer 关掉（CurrentDir 被清空）",
                TantivyApi.CurrentDir.Length == 0,
                "CurrentDir=" + (TantivyApi.CurrentDir.Length == 0 ? "（空）" : TantivyApi.CurrentDir));

            /* 这一条就是"用户点的重建"修好之后应该发生的形状：
             * 老 writer 已经接班收掉，新一轮的 ipidx_open 才拿得到写入器锁。 */
            int r5 = TantivyApi.OpenEx(dir);
            Check("修复后: 原来必 -6 的第二次打开，经过接班之后必须 == 0", r5 == 0,
                "rc=" + r5 + " " + TantivyApi.LastError);
        }
        finally
        {
            /* 还原全局索引引擎：先关掉临时目录上的 writer（ResetForTest 内部就是
             * `lock (WriteGate) { TantivyApi.Close(); }` 并把槽位/状态机归零），
             * 再把进来时那个目录重新打开。顺序反了会撞上同一把写入器锁 ——
             * 也就是本文件第 1 组刚证明过的那个 -6。 */
            QbarIndex.ResetForTest();
            if (prev.Length > 0) TantivyApi.OpenEx(prev);

            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
            catch (Exception ex) { CoreLog.Swallow(ex, "删除自检临时索引目录"); }
        }
    }
}
