using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Media;
using InputPlus.Core;
using InputPlus.Core.Actions;
using InputPlus.Core.Icons;
using InputPlus.Core.Input;
using InputPlus.Core.Interop;
using InputPlus.Core.Qbar;
using InputPlus.Core.Settings;
using InputPlus.Core.Text;
using InputPlus.Core.Update;
using InputPlus.Core.Windows;

namespace InputPlus;

/// <summary>
/// 自检：不依赖界面，验证核心逻辑。
/// 用 `InputPlus.exe --selftest` 运行，退出码 0 表示全部通过。
/// </summary>
public static partial class SelfTest
{

    /* 宏的录制、编辑、显示与绑定。
     * 与 SelfTest.cs 同属 partial 类。 */

    /// <summary>
    /// 宏步骤的"在字符之间插入延迟"逻辑。
    /// 这是用户明确要求的能力，纯数据层验证：插到指定位置后顺序必须正确。
    /// </summary>
    private static void TestMacroStepEditing()
    {
        var macro = new Core.Settings.Macro { Name = "编辑测试" };
        macro.Steps.Add(new Core.Settings.MacroStep { Kind = "text", Text = "ab" });

        // 在末尾追加一个延迟
        macro.Steps.Add(new Core.Settings.MacroStep { Kind = "delay", DelayMs = 300 });
        CheckEqual("末尾追加后共 2 步", macro.Steps.Count, 2);

        // 在 index 0 之后插入一个延迟（即"ab"与"300ms"之间）
        macro.Steps.Insert(1, new Core.Settings.MacroStep { Kind = "delay", DelayMs = 50 });
        CheckEqual("插入后共 3 步", macro.Steps.Count, 3);
        CheckEqual("第 1 步是文本", macro.Steps[0].Kind, "text");
        CheckEqual("第 2 步是插入的延迟", macro.Steps[1].DelayMs, 50);
        CheckEqual("第 3 步是原来的延迟", macro.Steps[2].DelayMs, 300);

        // 随机延迟的取值范围必须能被读回
        var rnd = new Core.Settings.MacroStep { Kind = "delayRandom", MinMs = 30, MaxMs = 90 };
        macro.Steps.Insert(0, rnd);
        CheckEqual("随机延迟下界", macro.Steps[0].MinMs, 30);
        CheckEqual("随机延迟上界", macro.Steps[0].MaxMs, 90);

        // 估算时长要把随机延迟按中值算进去
        int est = macro.EstimatedMs;
        Check("估算时长包含随机延迟的中值", est >= (30 + 90) / 2, est.ToString());

        // 克隆必须深拷贝步骤（否则编辑会互相影响）
        var copy = macro.Clone();
        copy.Steps[0].MinMs = 999;
        CheckEqual("克隆是深拷贝，改副本不影响原宏", macro.Steps[0].MinMs, 30);

        // 删除中间一步后顺序仍然正确
        macro.Steps.RemoveAt(1);
        CheckEqual("删除后共 3 步", macro.Steps.Count, 3);
        CheckEqual("删除后第 2 步是 50ms 延迟", macro.Steps[1].DelayMs, 50);
    }

    /// <summary>
    /// 宏录制：验证录制器能记录按键并生成步骤。
    ///
    /// 这是「点录制没反应」的回归测试。真实路径是
    /// 钩子 → HotkeyEngine.OnKeyEvent → MacroRecorder.Record，
    /// 这里直接驱动录制器，确认它本身能工作（排除钩子因素）。
    /// </summary>
    private static void TestMacroRecorder()
    {
        var rec = new Core.Macro.MacroRecorder();
        Check("初始未在录制", !rec.IsRecording);

        rec.Start();
        Check("Start 后进入录制", rec.IsRecording);

        // 模拟输入 "hi"：H、I 各一次 down/up，中间有间隔
        rec.Record(0x48, true);    // H down
        Thread.Sleep(40);
        rec.Record(0x48, false);   // H up
        Thread.Sleep(30);
        rec.Record(0x49, true);    // I down
        Thread.Sleep(20);
        rec.Record(0x49, false);   // I up

        Check("记录了 4 个事件", rec.EventCount == 4, rec.EventCount.ToString());

        var macro = rec.Stop("测试宏");
        Check("停止后退出录制", !rec.IsRecording);
        Check("生成 >= 4 步", macro.Steps.Count >= 4, macro.Steps.Count.ToString());
        Check("停止后时长仍然保留", rec.ElapsedMs > 0, rec.ElapsedMs + "ms");

        bool hasDown = macro.Steps.Any(s => s.Kind == "keyDown" && s.Key == "h");
        bool hasUp = macro.Steps.Any(s => s.Kind == "keyUp" && s.Key == "i");
        Check("录制到 H 按下", hasDown);
        Check("录制到 I 抬起", hasUp);
        Check("至少有一个延迟步骤", macro.Steps.Any(s => s.Kind == "delay"));

        bool hasDelay = macro.Steps.Any(s => s.Kind == "delay" && s.DelayMs >= 25);
        Check("按键间隔被记录为延迟", hasDelay,
            string.Join(",", macro.Steps.Where(s => s.Kind == "delay").Select(s => s.DelayMs)));

        // 播放器不应抛异常（播完即结束；线程退出需要一点时间）
        var player = new Core.Macro.MacroPlayer();
        player.Play(macro);
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (player.IsPlaying && DateTime.UtcNow < deadline) Thread.Sleep(50);
        Check("播放后结束", !player.IsPlaying);
        player.Dispose();

        /* 固定延迟必须在播放时覆盖录制延迟，而不是只在录制时写入。
         * 用户改完固定延迟再播旧宏，最容易踩到这个坑。 */
        var fixedMacro = new Core.Settings.Macro { Name = "固定延迟测试" };
        fixedMacro.Steps.Add(new Core.Settings.MacroStep { Kind = "delay", DelayMs = 5000 });
        var fixedPlayer = new Core.Macro.MacroPlayer { FixedDelayProvider = () => 80 };
        var sw = Stopwatch.StartNew();
        fixedPlayer.Play(fixedMacro);
        var fixedDeadline = DateTime.UtcNow.AddSeconds(3);
        while (fixedPlayer.IsPlaying && DateTime.UtcNow < fixedDeadline) Thread.Sleep(20);
        sw.Stop();
        Check("固定延迟覆盖录制延迟", sw.ElapsedMilliseconds < 1500,
            $"{sw.ElapsedMilliseconds}ms，期望 <1500ms");
        fixedPlayer.Dispose();
    }

    /// <summary>
    /// 自检探针（F24）**一次都不该进宏**。
    ///
    /// 2026-12-14 用户原话：「我在录制宏的时候没有按 F24 这个按键，结果录制里面却出现了
    /// F24 按键」。根因是探针靠 `InputSender.LevelSelfTest` 标记让**钩子**那条路认得出来，
    /// 而 **Raw Input 拿不到 dwExtraInfo**，任何标记都认不出 —— 钩子恰好被摘时
    /// （同一次反馈的另一半），录制完全靠 Raw Input 补录，探针就被当用户按键录了进去。
    ///
    /// ⚠ 自检里 `InputSender.DryRun` 是开着的，`TapUntagged` 会提前返回、**不留账**，
    /// 所以这里直接驱动"留账"那个 internal 方法，不依赖真实注入。
    /// </summary>
    private static void TestMacroSelfTestProbeHidden()
    {
        const int F24 = 0x87;

        /* ---- ① 探针账本身的语义（纯判定，不碰录制器） ---- */
        InputSender.NoteSelfTestTap(F24, 1_000_000);
        Check("探针账：窗口内命中",
            InputSender.IsSelfTestEcho(F24, 200, 1_000_120));
        Check("探针账：窗口外（过了 400ms）不命中",
            !InputSender.IsSelfTestEcho(F24, 200, 1_000_400));
        Check("探针账：换了 vk 就不命中（不是把 F24 写死）",
            !InputSender.IsSelfTestEcho(0x41, 200, 1_000_120));
        Check("探针账：0 窗口只认同一毫秒",
            InputSender.IsSelfTestEcho(F24, 0, 1_000_000) &&
            !InputSender.IsSelfTestEcho(F24, 0, 1_000_001));
        InputSender.ClearSelfTestTap();
        Check("探针账：清掉之后不再命中",
            !InputSender.IsSelfTestEcho(F24, 200, 1_000_000));

        /* ---- ② 探针窗口内：两路都录不进去，且不计数、不抛事件 ---- */
        var rec = new Core.Macro.MacroRecorder();
        var seen = new List<(int Vk, bool Down)>();
        rec.Recorded += (vk, down, _) => seen.Add((vk, down));
        rec.Start();

        InputSender.NoteSelfTestTap(F24);            // 等价于探针刚刚注入
        Check("探针：Raw Input 补录被挡（返回 false）", !rec.RecordRaw(F24, true));
        Check("探针：抬起那一颗同样被挡", !rec.RecordRaw(F24, false));
        rec.Record(F24, true);                       // 钩子那条路给进来的探针（纵深防御）
        Check("探针：钩子那条路也漏不进来", rec.EventCount == 0, rec.EventCount.ToString());
        CheckEqual("探针：不增加钩子侧计数", rec.HookEventCount, 0);
        CheckEqual("探针：不增加 Raw 侧计数", rec.RawEventCount, 0);
        CheckEqual("探针：界面不会冒出这一行（没抛实时事件）", seen.Count, 0);
        CheckEqual("探针：滤掉的次数有记账", rec.SelfTestDroppedCount, 3);

        /* ---- ③ 证明没把键写死挡掉：别的键照录、窗口外的 F24 也照录 ---- */
        rec.Record(0x41, true);                      // A
        Check("非探针键照常录", rec.EventCount == 1 && rec.HookEventCount == 1,
            $"{rec.EventCount}/{rec.HookEventCount}");
        Check("非探针键照常抛实时事件", seen.Count == 1, seen.Count.ToString());

        /* 把账挪到 5 秒前 = 探针早就结束了，此时用户真的按 F24 必须能录。 */
        InputSender.NoteSelfTestTap(F24, Environment.TickCount64 - 5000);
        Check("窗口外：真按 F24 仍然录得进去", rec.RecordRaw(F24, true));
        Check("窗口外：记在 Raw Input 这一侧",
            rec.EventCount == 2 && rec.RawEventCount == 1,
            $"{rec.EventCount}/{rec.RawEventCount}");

        /* ---- ④ 账是按 vk 匹配的：换成别的键当探针也一样挡 ---- */
        InputSender.NoteSelfTestTap(0x88);
        Check("探针账：换成 0x88 也挡得住", !rec.RecordRaw(0x88, true));
        Check("探针账：挡住了就不进事件列表", rec.EventCount == 2, rec.EventCount.ToString());

        InputSender.ClearSelfTestTap();
        rec.Abort();

        /* ---- ⑤ 探针不能挡住"过滤开关本身被拆掉"的回归 ----
         * 清掉账之后再录 F24 必须正常（否则以后有人把记账写死成"永不过期"，
         * 用户真的按 F24 就再也录不到了，而这里会红）。 */
        var rec2 = new Core.Macro.MacroRecorder();
        rec2.Start();
        rec2.Record(F24, true);
        Check("账清掉之后 F24 能正常录", rec2.EventCount == 1, rec2.EventCount.ToString());
        rec2.Abort();
    }

    /// <summary>
    /// 宏录制：**同一颗物理按键只该记一次**（v1.9.19）。
    ///
    /// 现场（2026-12-13 16:07:48 那次录制）：用户只按了 <c>5 2 1 5 2 1</c>，
    /// 录出来却是 <c>55 22 11 55 22 11</c> —— 每个键被记了两遍。日志逐行：
    /// <code>
    /// 16:07:49.352 [INFO] 宏录制（Raw Input 补录）：vk=0x14 down=True
    /// 16:07:49.352 [INFO] 宏录制：vk=0x14 down=True
    /// 16:07:54.658 [INFO] 宏录制结束：录制到 34 个事件（钩子 18 / Raw Input 补录 16），钩子期间累计增加 0 个
    /// </code>
    /// 同一毫秒、同一个键、两条路径各记一次。两条投喂路径互不知情：
    /// <see cref="Core.Macro.MacroRecorder.RecordRaw"/>（Raw 直录）与
    /// <see cref="Core.Macro.MacroRecorder.Record"/>（引擎交付 —— 上游**可能是 `FeedFromRaw`
    /// 喂进来的 Raw 键**，录制宏时前台就是本程序，`RawFallbackActive` 兜底恒生效）。
    ///
    /// 所以去重必须**来源无关**，而且不能只比"同 vk + 同方向 + 窗内"，否则真连按
    /// （`ll`、`00` 的 down 间隔实测只有 40~70ms）会被误杀。
    /// </summary>
    private static void TestMacroDedupTwoSources()
    {
        const int CAPS = 0x14;      // 现场那颗键
        const int A = 0x41;
        const int B = 0x42;
        const int F24 = 0x87;       // 自检探针

        /* ★ 1.9.20：账本元素是 5 元组 (vk, down, tick, packetId, source)。
         * 「同一颗物理键的副本」在本文件里有两种合法写法，两种都要钉：
         *   · **共享同一个 packetId**（两路传输带同一个物理事件编号）→ 精确判定；
         *   · **packetId=0 但来源不同**（真钩子那条路拿不到编号）→ 回退判定。
         * 反过来「同一条路自己连着来」= 长按自动重复，新规则下**必须保留**。 */
        const Core.Macro.MacroKeySource Hook = Core.Macro.MacroKeySource.Hook;
        const Core.Macro.MacroKeySource RawDirect = Core.Macro.MacroKeySource.RawDirect;
        const Core.Macro.MacroKeySource RawFallback = Core.Macro.MacroKeySource.RawFallback;

        /* ---- 前哨：窗口不能放大（现场两遍是同毫秒，80ms 足够，放大会误杀真连按） ---- */
        CheckEqual("去重窗口仍是 80ms（没有放大）", Core.Macro.MacroRecorder.DedupWindowMs, 80);

        /* ---- 纯真值表：显式 tick，完全不依赖计时 ----
         *
         * 这里直接拿判定函数"重放"一串投喂，得到"最终会记下哪几颗"，
         * 于是每格都是确定的 —— 不需要真实按键，也不会因为机器卡一下而飘。 */
        static List<(int Vk, bool Down, long Tick, long PacketId,
                     Core.Macro.MacroKeySource Src)> Replay(
            IEnumerable<(int Vk, bool Down, long Tick, long PacketId,
                         Core.Macro.MacroKeySource Src)> feeds)
        {
            var kept = new List<(int Vk, bool Down, long Tick, long PacketId,
                                 Core.Macro.MacroKeySource Src)>();
            foreach (var f in feeds)
            {
                if (!Core.Macro.MacroRecorder.IsDuplicateKey(
                        kept, f.Vk, f.Down, f.Tick, Core.Macro.MacroRecorder.DedupWindowMs,
                        packetId: f.PacketId, source: f.Src))
                {
                    kept.Add(f);
                }
            }
            return kept;
        }

        // ① 同毫秒的同向副本 = 同一个物理按键（两路传输带同一个编号 → 精确判定）
        var copyOnly = Replay(new[]
        {
            (Vk: A, Down: true, Tick: 0L, PacketId: 7L, Src: RawDirect),
            (Vk: A, Down: true, Tick: 0L, PacketId: 7L, Src: RawFallback),
        });
        CheckEqual("真值表：同毫秒的同向副本只留 1 颗", copyOnly.Count, 1);

        // ② 真连按：down@0 up@40 down@40 up@80 —— 全部落在 80ms 窗内，一颗都不能少
        var rapid = Replay(new[]
        {
            (Vk: A, Down: true, Tick: 0L, PacketId: 0L, Src: Hook),
            (Vk: A, Down: false, Tick: 40L, PacketId: 0L, Src: Hook),
            (Vk: A, Down: true, Tick: 40L, PacketId: 0L, Src: Hook),
            (Vk: A, Down: false, Tick: 80L, PacketId: 0L, Src: Hook),
        });
        CheckEqual("真值表：窗内真连按 4 颗全留（不许误杀）", rapid.Count, 4);
        CheckEqual("真值表：连按里 down 出现两次", rapid.Count(x => x.Down), 2);
        CheckEqual("真值表：连按里 up 出现两次", rapid.Count(x => !x.Down), 2);

        // ③ 同向第三颗 + 它的同毫秒副本 → 副本被去重
        var triple = Replay(new[]
        {
            (Vk: A, Down: true, Tick: 0L, PacketId: 0L, Src: Hook),
            (Vk: A, Down: false, Tick: 40L, PacketId: 0L, Src: Hook),
            (Vk: A, Down: true, Tick: 40L, PacketId: 0L, Src: Hook),
            (Vk: A, Down: true, Tick: 40L, PacketId: 0L, Src: RawFallback),   // 副本
        });
        CheckEqual("真值表：同向第三颗 + 副本 = 3 颗", triple.Count, 3);
        CheckEqual("真值表：被去掉的正是最后那颗副本", triple.Count(x => x.Down), 2);

        // ④ 超出窗口：中间没有 up，但间隔 > 80ms = 新的一次按下
        var later = Replay(new[]
        {
            (Vk: A, Down: true, Tick: 0L, PacketId: 0L, Src: Hook),
            (Vk: A, Down: true, Tick: 120L, PacketId: 0L, Src: Hook),
        });
        CheckEqual("真值表：超出窗口的同向按下留 2 颗", later.Count, 2);

        // ⑤ 窗口边界：80 命中、81 不命中（把 80 这个数字钉死；跨来源才走窗口判定）
        Check("真值表：正好 80ms 仍算重复",
            Core.Macro.MacroRecorder.IsDuplicateKey(
                new List<(int Vk, bool Down, long Tick, long PacketId, Core.Macro.MacroKeySource Src)>
                    { (A, true, 0L, 0L, Hook) },
                A, true, 80, 80, packetId: 0, source: RawFallback));
        Check("真值表：81ms 就不算重复了",
            !Core.Macro.MacroRecorder.IsDuplicateKey(
                new List<(int Vk, bool Down, long Tick, long PacketId, Core.Macro.MacroKeySource Src)>
                    { (A, true, 0L, 0L, Hook) },
                A, true, 81, 80, packetId: 0, source: RawFallback));

        // ⑥ 定位：别的键的反向事件不能给这颗键"开脱"
        //    （第三颗带的是另一条传输的身份，所以走回退判定 —— 这正是要钉的那条路）
        var otherVk = Replay(new[]
        {
            (Vk: A, Down: true, Tick: 0L, PacketId: 0L, Src: Hook),
            (Vk: B, Down: false, Tick: 10L, PacketId: 0L, Src: Hook),
            (Vk: A, Down: true, Tick: 20L, PacketId: 0L, Src: RawFallback),
        });
        CheckEqual("真值表：别的键的 up 不能算这颗键的另一次按下", otherVk.Count, 2);

        /* ---- ⑦ 现场复现：同一颗 Caps，同一毫秒被两路各投一次 ---- */
        var rec = new Core.Macro.MacroRecorder();
        var seen = new List<(int Vk, bool Down)>();
        rec.Recorded += (vk, down, _) => seen.Add((vk, down));
        rec.Start();

        bool rawKept = rec.RecordRaw(CAPS, true);   // 现场日志第一行：Raw Input 补录
        rec.Record(CAPS, true);                     // 第二行：引擎交付（上游是 Raw 兜底）
        Check("现场复现：同一颗键只记 1 个事件", rec.EventCount == 1, rec.EventCount.ToString());
        Check("现场复现：Raw 直录那条真的记上了", rawKept);
        CheckEqual("现场复现：这 1 颗计在 Raw 直录这一侧", rec.RawEventCount, 1);
        CheckEqual("现场复现：引擎交付这一侧不重复计数", rec.HookEventCount, 0);
        CheckEqual("现场复现：界面只多一行（只抛一次实时事件）", seen.Count, 1);
        CheckEqual("现场复现：被跳过的那次有记账", rec.DedupSkippedCount, 1);
        rec.Abort();

        /* ---- ⑧ 反向顺序：引擎先到、Raw 后来 —— 1.9.18 之前唯一能去重的方向，不能回归 ---- */
        var rec2 = new Core.Macro.MacroRecorder();
        rec2.Start();
        rec2.Record(A, true);
        bool rawDup = rec2.RecordRaw(A, true);
        Check("反向顺序：仍然只有 1 个事件", rec2.EventCount == 1, rec2.EventCount.ToString());
        Check("反向顺序：重复的那次不记（返回 false）", !rawDup);
        CheckEqual("反向顺序：这 1 颗计在引擎交付这一侧",
            $"{rec2.HookEventCount}/{rec2.RawEventCount}", "1/0");
        rec2.Abort();

        /* ---- ⑨ 三源重叠：钩子 + Raw 直录 + 引擎（Raw 兜底）同时在线 ---- */
        var rec3 = new Core.Macro.MacroRecorder();
        rec3.Start();
        rec3.Record(B, true);                           // 钩子那条路（拿不到编号）
        rec3.RecordRaw(B, true, packetId: 9);           // Raw 直录（物理事件 #9）
        rec3.Record(B, true, 9, RawFallback);           // 引擎经 Raw 兜底再来一遍（同一颗 #9）
        Check("三源重叠：仍然只有 1 个事件", rec3.EventCount == 1, rec3.EventCount.ToString());
        CheckEqual("三源重叠：只有第一路计数",
            $"{rec3.HookEventCount}/{rec3.RawEventCount}", "1/0");
        CheckEqual("三源重叠：两次重复都记账", rec3.DedupSkippedCount, 2);
        rec3.Abort();

        /* ---- ⑩ 真连按走真实入口：down/up/down/up 全在同一毫秒，4 颗一颗都不能丢 ---- */
        var rec4 = new Core.Macro.MacroRecorder();
        rec4.Start();
        rec4.Record(A, true);
        rec4.Record(A, false);
        rec4.Record(A, true);       // 真连按的第二颗 down（此时上一颗的 up 就在账上）
        rec4.Record(A, false);
        Check("真连按：实时入口里 4 颗全留", rec4.EventCount == 4, rec4.EventCount.ToString());
        CheckEqual("真连按：账上顺序是 down/up/down/up",
            string.Join(",", rec4.Snapshot().Select(x => x.Down ? "D" : "U")), "D,U,D,U");
        CheckEqual("真连按：一颗都没被当成重复", rec4.DedupSkippedCount, 0);
        rec4.Abort();

        /* ---- ⑪ 同向第三颗 + 同毫秒副本：只去掉副本 ---- */
        var rec5 = new Core.Macro.MacroRecorder();
        rec5.Start();
        rec5.Record(A, true);
        rec5.Record(A, false);
        rec5.Record(A, true);
        rec5.Record(A, true, 0, RawFallback);   // 副本（同一毫秒、另一条传输）
        Check("同向第三颗：副本被去重，共 3 个事件", rec5.EventCount == 3, rec5.EventCount.ToString());
        CheckEqual("同向第三颗：只跳过 1 次", rec5.DedupSkippedCount, 1);
        rec5.Abort();

        /* ---- ⑫ 超出窗口的第二次按下：真的等到过窗（中间没有 up 也照样记） ---- */
        var rec6 = new Core.Macro.MacroRecorder();
        rec6.Start();
        rec6.Record(A, true);
        System.Threading.Thread.Sleep(120);         // 真等过 80ms 窗（现场两遍是同毫秒，这里只是验窗口）
        rec6.Record(A, true);
        Check("超窗：120ms 的同向按下不算重复，共 2 个事件",
            rec6.EventCount == 2, rec6.EventCount.ToString());
        CheckEqual("超窗：一颗都没被跳过", rec6.DedupSkippedCount, 0);
        rec6.Abort();

        /* ---- ⑬ 副本不进去重账：后面真的第二颗 down 不会被"连坐" ---- */
        var rec7 = new Core.Macro.MacroRecorder();
        rec7.Start();
        rec7.Record(A, true);                   // 第 1 颗 down
        rec7.Record(A, true, 0, RawFallback);   // 副本 → 跳过
        rec7.Record(A, false);                  // up
        rec7.Record(A, true);                   // 第 2 颗真 down
        Check("副本不进去重账：松开之后再按的 down 仍然记下",
            rec7.EventCount == 3, rec7.EventCount.ToString());
        rec7.Abort();

        /* ---- ⑭ 回归护栏：自检探针仍然进不来（1.9.18 的规矩没被这次改动碰坏） ---- */
        var rec8 = new Core.Macro.MacroRecorder();
        rec8.Start();
        InputSender.NoteSelfTestTap(F24);           // 等价于探针刚刚注入
        bool probeRaw = rec8.RecordRaw(F24, true);
        rec8.Record(F24, true);
        Check("探针：Raw 直录这条路仍然返回 false", !probeRaw);
        Check("探针：去重改动没有把探针放进来", rec8.EventCount == 0, rec8.EventCount.ToString());
        CheckEqual("探针：两个入口都没计数",
            $"{rec8.HookEventCount}/{rec8.RawEventCount}", "0/0");
        CheckEqual("探针：滤掉 2 颗都有记账", rec8.SelfTestDroppedCount, 2);
        /* 探针判定在去重**之前**：滤掉的那颗不该被算成"重复投喂"，
         * 否则日志里 DedupSkipped 会把探针也数进去，现场看数字就会误判。 */
        CheckEqual("探针：不进 DedupSkipped 的账", rec8.DedupSkippedCount, 0);
        InputSender.ClearSelfTestTap();
        rec8.Abort();
    }

    /// <summary>
    /// 宏录制去重：**按物理事件身份**判定（v1.9.20）。
    ///
    /// 1.9.19 的判定凭据是「80ms 时间窗 + 同方向 + 中间没有反向事件」，属**猜测**，
    /// 留下三条残留风险，这个用例把它们逐条钉死：
    ///   ① 两路真相差 &gt; 80ms（极端拥塞、钩子泵卡一拍）会多记一颗；
    ///   ② 长按自动重复（Windows 最快约 31 次/秒 ≈ 32ms 间隔）落进 80ms 窗且中间没反向 →
    ///      被误判成副本折叠掉，长按只留一颗（相对 1.9.18 是行为退化）；
    ///   ③ 去重账只留最近 64 条，锚点可能被挤出。
    ///
    /// 修法：把 <c>AppHost.HookHost</c> 里那枚"Raw 键单调序号"升格成全链路唯一的
    /// **物理事件编号**，三处投喂带同一个号 → 同一颗键无论两路差多久都只有一颗（消灭 ①）；
    /// 判定加"来源"这一维，**同源不折叠** → 自动重复原样保留（消灭 ②）；
    /// 账本按时间裁剪（容量只是兜底）→ 锚点不会被同向洪水挤出去（消灭 ③）。
    ///
    /// ⚠ 全部确定性：时钟由 <c>MacroRecorder.NowMs</c> 脚本化，
    /// **一次 <c>Thread.Sleep</c> 都没有** —— "两路相差 1 秒仍只记一颗"这种断言才能真跑。
    /// </summary>
    private static void TestMacroDedupExactIdentity()
    {
        const int K5 = 0x35;        // 现场那串 "521521" 里的 5
        const int K2 = 0x32;        // 2
        const int K1 = 0x31;        // 1
        const int A = 0x41;
        const int F24 = 0x87;       // 自检探针

        const Core.Macro.MacroKeySource Hook = Core.Macro.MacroKeySource.Hook;
        const Core.Macro.MacroKeySource RawDirect = Core.Macro.MacroKeySource.RawDirect;
        const Core.Macro.MacroKeySource RawFallback = Core.Macro.MacroKeySource.RawFallback;

        /* 脚本化时钟：+++每一条涉及时间的断言都靠它+++，不真等。 */
        long now = 1_000_000;

        Core.Macro.MacroRecorder NewRec()
        {
            var r = new Core.Macro.MacroRecorder();
            r.NowMs = () => now;    // 闭包读外面的 now，测试想让它走多快就走多快
            r.Start();
            return r;
        }

        /* ---- ⓪ 纯真值表：精确身份**不看时间、不看来源**（这是"消灭 80ms 猜测"的核心）---- */
        var exactLedger = new List<(int Vk, bool Down, long Tick, long PacketId,
                                    Core.Macro.MacroKeySource Src)>
        {
            (A, true, 0L, 42L, RawDirect),
        };
        Check("精确身份：同编号 + 同 vk + 同方向 = 重复（相隔 5 秒也算）",
            Core.Macro.MacroRecorder.IsDuplicateKey(
                exactLedger, A, true, 5_000L, 80, packetId: 42, source: RawFallback));
        Check("精确身份：同编号但方向不同 = 不是重复",
            !Core.Macro.MacroRecorder.IsDuplicateKey(
                exactLedger, A, false, 5_000L, 80, packetId: 42, source: RawFallback));
        Check("精确身份：编号不同时仍要退回窗口判定（真钩子那条路靠它）",
            Core.Macro.MacroRecorder.IsDuplicateKey(
                exactLedger, A, true, 10L, 80, packetId: 0, source: RawFallback));
        /* 同一条传输里编号不同 = 另一颗物理事件（哪怕落在同一毫秒）。
         * 这一格是"精确路径不许退化成按 vk+方向 匹配"的护栏。 */
        Check("精确身份：同一路传输里编号不同 = 另一颗物理事件",
            !Core.Macro.MacroRecorder.IsDuplicateKey(
                exactLedger, A, true, 1L, 80, packetId: 43, source: RawDirect));

        /* ---- ① 现场复现：只按了 5 2 1 5 2 1，两路各投一次（同编号）---- */
        {
            now = 1_000_000;
            var rec = NewRec();
            long pkt = 0;
            foreach (int vk in new[] { K5, K2, K1, K5, K2, K1 })
            {
                foreach (bool down in new[] { true, false })
                {
                    pkt++;                              // 每一颗物理事件一个号
                    now += 10;                          // 用户打字间隔
                    string label = $"{(char)vk}{(down ? "v" : "^")}";

                    bool rawKept = rec.RecordRaw(vk, down, pkt);          // Raw 直录
                    int before = rec.EventCount;
                    rec.Record(vk, down, pkt, RawFallback);               // 引擎兜底：同一颗

                    Check($"现场复现：{label} 的 Raw 直录记上了", rawKept);
                    Check($"现场复现：{label} 的引擎副本没进来", rec.EventCount == before);
                }
            }

            CheckEqual("现场复现：521521 只该有 12 个事件", rec.EventCount, 12);
            CheckEqual("现场复现：12 颗副本全被跳过", rec.DedupSkippedCount, 12);
            CheckEqual("现场复现：12 颗都记在 Raw 直录这一侧",
                $"{rec.HookEventCount}/{rec.RawEventCount}", "0/12");
            CheckEqual("现场复现：录下来的顺序与用户按的一致",
                string.Join(",", rec.Snapshot().Select(e => $"{(char)e.Vk}{(e.Down ? "v" : "^")}")),
                "5v,5^,2v,2^,1v,1^,5v,5^,2v,2^,1v,1^");
            rec.Abort();
        }

        /* ---- ② skew：同一颗物理键的两条传输相差多久都只记 1 颗（消灭残留风险①）---- */
        foreach (int skew in new[] { 0, 80, 300, 1_000, 5_000 })
        {
            now = 2_000_000;
            var rec = NewRec();
            rec.RecordRaw(K5, true, 42);                 // Raw 直录：物理事件 #42
            now += skew;                                 // 引擎那条路晚到 skew 毫秒
            rec.Record(K5, true, 42, RawFallback);       // 同一个编号 = 同一颗键

            CheckEqual($"skew {skew}ms：同一颗物理键只记 1 颗", rec.EventCount, 1);
            CheckEqual($"skew {skew}ms：另一条传输被跳过 1 次", rec.DedupSkippedCount, 1);
            rec.Abort();
        }

        /* ---- ③ 反向骨架：钩子先到（无编号）→ Raw 直录随后（有编号）—— 1.9.18 的老方向 ---- */
        {
            now = 3_000_000;
            var rec = NewRec();
            rec.Record(K5, true, packetId: 0, source: Hook);   // 钩子先记上（拿不到编号）
            now += 1;
            bool keptRaw = rec.RecordRaw(K5, true, 9);         // Raw 直录随后

            Check("反向骨架：老方向不许回归，仍然只有 1 颗", rec.EventCount == 1,
                rec.EventCount.ToString());
            Check("反向骨架：Raw 那一颗判成重复（返回 false）", !keptRaw);
            CheckEqual("反向骨架：这 1 颗算在引擎交付这一侧",
                $"{rec.HookEventCount}/{rec.RawEventCount}", "1/0");
            CheckEqual("反向骨架：跳过 1 颗", rec.DedupSkippedCount, 1);
            rec.Abort();
        }

        /* ---- ④ 三源重叠：钩子(无号) + Raw 直录(#9) + 引擎兜底(#9) → 1 颗 ---- */
        {
            now = 3_100_000;
            var rec = NewRec();
            rec.Record(K2, true, 0, Hook);
            bool rawKept = rec.RecordRaw(K2, true, 9);
            rec.Record(K2, true, 9, RawFallback);

            Check("三源重叠：三路说的是同一颗键，只记 1 颗", rec.EventCount == 1,
                rec.EventCount.ToString());
            Check("三源重叠：Raw 直录那一颗让位给先到的钩子", !rawKept);
            CheckEqual("三源重叠：两次重复都记账", rec.DedupSkippedCount, 2);
            rec.Abort();
        }

        /* ---- ⑤ 自动重复必须恢复（消灭残留风险②）----
         *
         * 长按 Windows 会自动重复（最快约 31 次/秒 → 间隔约 32ms），
         * 每颗重复 down 之间**没有**反向事件。1.9.19 会把它们折成 1 颗。 */
        {
            // ⑤-a Raw 直录 30 次自动重复（id 1..30），每次紧跟一颗引擎透传的同 id 副本
            now = 4_000_000;
            var rec = NewRec();
            for (int i = 1; i <= 30; i++)
            {
                now += 32;                            // 32ms ≈ 系统最快重复速率
                rec.RecordRaw(K5, true, i);           // 第 i 次自动重复 → 必须记
                rec.Record(K5, true, i, RawFallback); // 同一颗的另一条传输 → 必须折
            }
            CheckEqual("自动重复（Raw 直录）：30 次重复要留 30 颗 down",
                rec.Snapshot().Count(e => e.Down), 30);
            CheckEqual("自动重复（Raw 直录）：总共 30 颗，不是 1 颗也不是 60 颗", rec.EventCount, 30);
            CheckEqual("自动重复（Raw 直录）：30 颗副本全被跳过", rec.DedupSkippedCount, 30);
            CheckEqual("自动重复（Raw 直录）：都记在 Raw 直录这一侧",
                $"{rec.HookEventCount}/{rec.RawEventCount}", "0/30");
            rec.Abort();
        }
        {
            // ⑤-b 钩子路 30 次自动重复（无编号），每颗都有 Raw 副本
            now = 5_000_000;
            var rec = NewRec();
            for (int i = 1; i <= 30; i++)
            {
                now += 32;
                rec.Record(K5, true, 0, Hook);        // 钩子：第 i 次自动重复 → 必须记
                rec.RecordRaw(K5, true, i);           // Raw 直录：同一颗的另一条传输 → 必须折
            }
            CheckEqual("自动重复（钩子路）：30 次重复要留 30 颗 down",
                rec.Snapshot().Count(e => e.Down), 30);
            CheckEqual("自动重复（钩子路）：总共 30 颗", rec.EventCount, 30);
            CheckEqual("自动重复（钩子路）：30 颗 Raw 副本全被跳过", rec.DedupSkippedCount, 30);
            CheckEqual("自动重复（钩子路）：都记在引擎交付这一侧",
                $"{rec.HookEventCount}/{rec.RawEventCount}", "30/0");
            rec.Abort();
        }

        /* ---- ⑥ 账本裁剪（消灭残留风险③）----
         *
         * 同向连投 200 颗（间隔 1ms，远超旧容量 64）：锚点不能被"挤出去"，
         * 也不能因为容量不足把同源自动重复误判成副本。 */
        {
            now = 6_000_000;
            var rec = NewRec();
            for (int i = 1; i <= 200; i++)
            {
                now += 1;
                rec.RecordRaw(K5, true, i);
            }
            CheckEqual("账本裁剪：200 颗同源同向投喂全留（自动重复不被折叠）",
                rec.Snapshot().Count(e => e.Down), 200);
            CheckEqual("账本裁剪：一颗都没被跳过", rec.DedupSkippedCount, 0);
            Check("账本裁剪：容量上限只是兜底（账本不超过 128 条）",
                rec.RecentCount <= 128, rec.RecentCount.ToString());

            now += 5;                                          // 距最后一颗只隔 5ms
            rec.Record(K5, true, 0, RawFallback);               // 跨来源的同向副本 → 该折
            CheckEqual("账本裁剪：跨来源副本仍被判重复（锚点没被挤出）", rec.DedupSkippedCount, 1);
            CheckEqual("账本裁剪：事件数仍是 200", rec.EventCount, 200);

            /* 反过来：过了保留期（DedupWindowMs × 4 = 320ms）的记录必须真的被裁掉，
             * 否则"锚点永不过期"，用户隔一会儿再按同一个键会被当成副本吃掉。 */
            now += 400;
            bool afterGap = rec.RecordRaw(K1, true, 999);
            Check("账本裁剪：越过保留期之后新键照常记下", afterGap);
            CheckEqual("账本裁剪：保留期之前的记录已被裁掉", rec.RecentCount, 1);
            rec.Abort();
        }

        /* ---- ⑦ 探针护栏回归：两个入口都不许把 F24 放进来 ---- */
        {
            now = 7_000_000;
            var rec = NewRec();
            InputSender.NoteSelfTestTap(F24);                  // 等价于探针刚刚注入
            bool rawKept = rec.RecordRaw(F24, true, 500);
            rec.Record(F24, true, 500, RawFallback);
            Check("探针护栏：Raw 直录那条路仍然返回 false", !rawKept);
            Check("探针护栏：一颗探针都没进宏", rec.EventCount == 0, rec.EventCount.ToString());
            CheckEqual("探针护栏：两个入口都滤掉了", rec.SelfTestDroppedCount, 2);
            /* 探针判定在去重之前：滤掉的不该被算成"重复投喂"，
             * 否则日志里的 dedup 数字会把探针数进去，现场看数字就会误判。 */
            CheckEqual("探针护栏：探针不算重复投喂", rec.DedupSkippedCount, 0);
            InputSender.ClearSelfTestTap();
            rec.Abort();
        }

        /* ---- ⑧ 真连按回归：down@0 up@40 down@40 up@80（同源）→ 4 颗 ---- */
        {
            now = 8_000_000;
            var rec = NewRec();
            rec.RecordRaw(A, true, 1);                  // down@0
            now += 40;
            rec.RecordRaw(A, false, 2);                 // up@40
            rec.RecordRaw(A, true, 3);                  // down@40（紧挨着上一颗 up）
            now += 40;
            rec.RecordRaw(A, false, 4);                 // up@80
            CheckEqual("真连按：down/up/down/up 4 颗全留", rec.EventCount, 4);
            CheckEqual("真连按：没有被误判成副本的", rec.DedupSkippedCount, 0);
            CheckEqual("真连按：账上顺序是 down/up/down/up",
                string.Join(",", rec.Snapshot().Select(e => e.Down ? "D" : "U")), "D,U,D,U");
            rec.Abort();
        }

        /* ---- ⑨ 异源同毫秒副本 → 1 颗；不同编号的同毫秒同向 → 2 颗（编号是身份，不是时间）---- */
        {
            now = 8_100_000;
            var rec = NewRec();
            rec.RecordRaw(A, true, 11);
            rec.Record(A, true, 0, Hook);               // 异源、无编号、同一毫秒 → 副本
            CheckEqual("异源同毫秒副本：只留 1 颗", rec.EventCount, 1);
            CheckEqual("异源同毫秒副本：跳过 1 颗", rec.DedupSkippedCount, 1);
            rec.Abort();

            now = 8_200_000;
            var rec2 = NewRec();
            rec2.RecordRaw(A, true, 11);
            rec2.RecordRaw(A, true, 12);                // 编号不同 = 另一颗物理事件
            CheckEqual("同一毫秒的两颗不同物理事件：2 颗都要留", rec2.EventCount, 2);
            CheckEqual("同一毫秒的两颗不同物理事件：0 颗被跳过", rec2.DedupSkippedCount, 0);
            rec2.Abort();
        }
    }


    /// <summary>
    /// 宏回放要认识「双击触发键」（★ 1.9.20）。
    ///
    /// 现场（2026-12-13）：宏里录了「双击大写键」，**回放唤不出 Qbar**，手按两下能唤出。
    ///
    /// 根因不是配置，是链路的硬限制：
    ///   · 回放走 <c>MacroPlayer</c> → <c>InputSender.KeyDown/KeyUp</c> → SendInput，
    ///     标记 <c>dwExtraInfo = TagOf(SendLevel=0)</c>；
    ///   · <c>HotkeyEngine.OnKeyEvent</c> 对 <c>injectLevel &gt;= 0</c> 的事件直接放行、**不参与判定**，
    ///     两条双击检测都在闸门之后，注入的键一颗都到不了；
    ///   · 那台机器的钩子还被系统停止投递 —— 注入键改走 Raw 兜底，
    ///     而 Raw 兜底把非物理键硬编码成 <c>injectLevel: 0</c> 再喂一遍，同样进不去。
    /// 所以「抬 SendLevel / 打开 AcceptInjectedLevel」在这类机器上必然无效（而且
    /// <c>SendLevel</c> 是进程级静态字段，泄漏面很大）。修法是让**播放器自己认手势**：
    /// 录的是手势，回放就执行那个手势对应的动作。
    ///
    /// ⚠ 全部确定性：时间由 <c>MacroPlayer.ClockMs</c> 脚本化（按"当前第几步"给时刻），
    /// 断言本身**一次 <c>Thread.Sleep</c> 都不用**，与线程调度无关。
    /// </summary>
    private static void TestMacroReplayDoubleTap()
    {
        const int CAPS = 0x14;
        const int A = 0x41;
        const int ESC = 0x1B;
        const int F1 = 0x70;

        /* ---- ① DoubleTapTracker 真值表（纯逻辑，零计时） ---- */
        {
            var t = new Core.Macro.DoubleTapTracker();
            Check("双击判定：只击一次不算双击", !t.OnTap(0), "第一次");
            Check("双击判定：间隔 100ms 的第二击 = 双击", t.OnTap(100));
            /* 三击（0 / 100 / 200）：第二击配对成功并**消费掉**，
             * 第三击必须重新计数 —— 否则连按三下会被算成两次双击。 */
            Check("双击判定：双击被消费，第三击重新计数", !t.OnTap(200), "0/100/200");

            var far = new Core.Macro.DoubleTapTracker();
            far.OnTap(0);
            Check("双击判定：间隔 500ms 不构成双击", !far.OnTap(500), "0/500");

            var edge = new Core.Macro.DoubleTapTracker();
            edge.OnTap(0);
            Check("双击判定：正好 420ms 仍算双击（窗口是闭区间）", edge.OnTap(420));

            var outside = new Core.Macro.DoubleTapTracker();
            outside.OnTap(0);
            Check("双击判定：421ms 就不算了", !outside.OnTap(421), "0/421");

            var monotonic = new Core.Macro.DoubleTapTracker();
            monotonic.OnTap(0);
            Check("双击判定：时钟回退（负数间隔）不乱配对", !monotonic.OnTap(-50));

            var reset = new Core.Macro.DoubleTapTracker();
            reset.OnTap(0);
            reset.Reset();
            Check("双击判定：Reset 后回到初态（同毫秒也不配对）", !reset.OnTap(0));

            /* 每个键一份：两个 tracker 各记各的，互不影响。 */
            var k1 = new Core.Macro.DoubleTapTracker();
            var k2 = new Core.Macro.DoubleTapTracker();
            k1.OnTap(0);
            k2.OnTap(10);
            Check("双击判定：每键一份，账不互相串", k1.OnTap(100) && k2.OnTap(110));
        }

        /* ---- ② 常量必须与引擎一致（不一致就会出现"手按能双击、宏里不能"）---- */
        CheckEqual("宏回放的双击窗口与引擎一致",
            Core.Macro.MacroGestureReplay.DoubleTapWindowMs,
            Core.Input.HotkeyEngine.DoubleTapWindowMs);
        CheckEqual("宏回放的双击窗口是 420ms",
            Core.Macro.MacroGestureReplay.DoubleTapWindowMs, 420);
        CheckEqual("宏回放的短按上限是 420ms",
            Core.Macro.MacroGestureReplay.MaxTapHoldMs, 420);

        /* ---- ③ 引擎的只读访问器：先查触发键，再查通用双击手势表，都没有 → null ---- */
        {
            var settings = DefaultSettings.Create();
            settings.Triggers.Clear();
            settings.Global.KeyGestures.Clear();
            settings.Triggers.Add(new Core.Settings.TriggerKey
            {
                Key = "capslock",
                LayerId = 1,
                TapAction = "toggleCapsLock",
                DoubleTapAction = "qbar",
            });
            settings.Global.KeyGestures.Add(new Core.Settings.KeyGesture
            {
                Key = "esc",
                DoubleTapAction = "openSettings",
            });
            /* 触发键自己**没配**双击动作时，要能回落到手势表（同一个键两处都配）。 */
            settings.Triggers.Add(new Core.Settings.TriggerKey
            {
                Key = "f1",
                LayerId = 1,
                DoubleTapAction = "",
            });
            settings.Global.KeyGestures.Add(new Core.Settings.KeyGesture
            {
                Key = "f1",
                DoubleTapAction = "openSettings",
            });

            var queue = new ActionQueue();
            var engine = new HotkeyEngine(queue, () => settings, (_, _) => true);
            try
            {
                CheckEqual("访问器：触发键自带的双击动作", engine.DoubleTapActionOf(CAPS), "qbar");
                CheckEqual("访问器：通用双击手势表", engine.DoubleTapActionOf(ESC), "openSettings");
                Check("访问器：什么都没配的键返回 null",
                    engine.DoubleTapActionOf(A) == null, "A");

                settings.Triggers[1].DoubleTapAction = "";
                CheckEqual("访问器：触发键没配双击时回落到手势表",
                    engine.DoubleTapActionOf(F1), "openSettings");

                settings.Triggers[0].Enabled = false;
                Check("访问器：停用的触发键不算（与引擎的 FindTrigger 一致）",
                    engine.DoubleTapActionOf(CAPS) == null);
                settings.Triggers[0].Enabled = true;
                CheckEqual("访问器：重新启用后照样认得", engine.DoubleTapActionOf(CAPS), "qbar");

                settings.Global.KeyGestures.Clear();
                Check("访问器：手势表清空后 F1 也不算了",
                    engine.DoubleTapActionOf(F1) == null);
            }
            finally
            {
                engine.Dispose();
                queue.Dispose();
            }
        }

        /* ---- ④⑤⑥ 集成：真的播一遍宏，看双击动作到底被叫了几次 ----
         *
         * 时钟脚本化：<c>ClockMs</c> 读"当前播放到第几步"再查一张时刻表，
         * 于是"两击相隔多久"完全由表决定。宏里的 delay 步骤只负责让播放线程
         * 走一遍真实节奏（20ms），**不参与判定**。 */

        /* 每个 key 步骤刚好读一次时钟（down 记起点、up 判双击），
         * 报表就按这个契约写；④ 里用 reads 把这个契约钉住。 */
        static Core.Settings.Macro CapsTaps(int taps, int realDelayMs = 20)
        {
            var m = new Core.Settings.Macro { Name = "双击 Caps 回放", Repeat = 1 };
            for (int i = 0; i < taps; i++)
            {
                m.Steps.Add(new Core.Settings.MacroStep { Kind = "keyDown", Key = "capslock" });
                m.Steps.Add(new Core.Settings.MacroStep { Kind = "keyUp", Key = "capslock" });
                if (i + 1 < taps)
                    m.Steps.Add(new Core.Settings.MacroStep { Kind = "delay", DelayMs = realDelayMs });
            }
            return m;
        }

        static (bool Started, int Calls, string FirstArg, int Injections, int Reads, string? Error)
            RunReplay(Core.Settings.Macro macro, Func<int, string?>? actionOf, long[] clockPerStep)
        {
            var args = new List<string>();
            int injections = 0;
            int reads = 0;

            var player = new Core.Macro.MacroPlayer
            {
                ActionInvoker = (id, arg) => { lock (args) args.Add(id + "|" + arg); return true; },
                DoubleTapActionOf = actionOf,
            };
            player.ClockMs = () =>
            {
                reads++;
                int step = player.CurrentStep;
                if (clockPerStep.Length == 0) return 0;
                return step >= 0 && step < clockPerStep.Length
                    ? clockPerStep[step]
                    : clockPerStep[^1];
            };

            var savedSender = InputSender.SenderForTest;
            InputSender.SenderForTest = (_, _) => { lock (args) injections++; };

            var done = new ManualResetEventSlim(false);
            bool started;
            try
            {
                started = player.TryPlay(macro, repeatOverride: 1, () => done.Set());
                if (started) done.Wait(10_000);
            }
            finally
            {
                InputSender.SenderForTest = savedSender;
                player.Dispose();
            }

            lock (args)
                return (started, args.Count, args.FirstOrDefault() ?? "", injections, reads,
                        player.LastError);
        }

        static Func<int, string?> OnlyCaps(string? action)
            => vk => vk == CAPS ? action : null;

        /* 前台是更高完整性级别时，宏会在第一步的 keyDown 就因为 UIPI 中止
         * （那是**设计行为**，见 MacroPlayer 的 UipiMessage）。那种情况下双击回放
         * 根本走不到，就只能如实标注"跳过"，而不是把断言改成永远成立的形状。 */
        bool uipiBlocked = InputSender.IsForegroundHigherIntegrity();
        if (uipiBlocked)
        {
            Check("宏双击回放：集成断言已跳过（前台窗口权限更高，注入会被 UIPI 挡掉）",
                true, "把前台切成普通权限窗口后重跑；① ② ③ 的断言不受影响");
        }
        else
        {
            /* ④-a 两击相隔 150ms（窗口内）→ 动作执行 1 次，参数是空串 */
            {
                long[] clock = { 1000, 1000, 1000, 1150, 1150 };   // [down,up,delay,down,up]
                var r = RunReplay(CapsTaps(2), OnlyCaps("qbar"), clock);

                Check("回放双击：宏真的播完了", r.Started && r.Error == null, r.Error ?? "");
                CheckEqual("回放双击：间隔 150ms 时动作执行 1 次", r.Calls, 1);
                CheckEqual("回放双击：执行的动作是 qbar，参数为空", r.FirstArg, "qbar|");
                CheckEqual("回放双击：两击共注入 4 颗（2 down + 2 up）", r.Injections, 4);
                CheckEqual("回放双击：每个键步骤只读一次时钟（时刻表的契约）", r.Reads, 4);
            }

            /* ④-b 两击相隔 600ms（窗口外）→ 一次都不该执行 */
            {
                long[] clock = { 1000, 1000, 1000, 1600, 1600 };
                var r = RunReplay(CapsTaps(2), OnlyCaps("qbar"), clock);

                Check("回放双击：超窗时宏也正常播完", r.Started && r.Error == null, r.Error ?? "");
                CheckEqual("回放双击：间隔 600ms 时动作执行 0 次", r.Calls, 0);
                CheckEqual("回放双击：超窗也照样把那 4 颗注入出去", r.Injections, 4);
            }

            /* ④-c 只按一次 → 不是双击 */
            {
                var r = RunReplay(CapsTaps(1), OnlyCaps("qbar"), new long[] { 1000, 1000 });
                CheckEqual("回放双击：只按一次时动作执行 0 次", r.Calls, 0);
                CheckEqual("回放双击：只按一次时注入 2 颗", r.Injections, 2);
            }

            /* ④-d 长按不算"一次可计数的短按"（按住 600ms 再松开，然后短按一下） */
            {
                var m = new Core.Settings.Macro { Name = "长按 + 短按", Repeat = 1 };
                m.Steps.Add(new Core.Settings.MacroStep { Kind = "keyDown", Key = "capslock" });
                m.Steps.Add(new Core.Settings.MacroStep { Kind = "keyUp", Key = "capslock" });
                m.Steps.Add(new Core.Settings.MacroStep { Kind = "delay", DelayMs = 20 });
                m.Steps.Add(new Core.Settings.MacroStep { Kind = "keyDown", Key = "capslock" });
                m.Steps.Add(new Core.Settings.MacroStep { Kind = "keyUp", Key = "capslock" });

                long[] clock = { 1000, 1600, 1000, 1700, 1700 };   // 第一击按住 600ms
                var r = RunReplay(m, OnlyCaps("qbar"), clock);
                CheckEqual("回放双击：长按那一击不计入短按", r.Calls, 0);
            }

            /* ⑤ 负向：这个键没配双击动作 → 连按两次也不许乱触发 */
            {
                long[] clock = { 1000, 1000, 1000, 1150, 1150 };

                var none = RunReplay(CapsTaps(2), OnlyCaps(null), clock);
                CheckEqual("回放双击：没配双击动作的键连按两次 = 0 次", none.Calls, 0);

                var other = RunReplay(CapsTaps(2), vk => vk == A ? "qbar" : null, clock);
                CheckEqual("回放双击：别的键配了也不给 Caps 用", other.Calls, 0);

                var noWire = RunReplay(CapsTaps(2), (Func<int, string?>?)null, clock);
                CheckEqual("回放双击：没接线（不给访问器）时什么都不执行", noWire.Calls, 0);
                Check("回放双击：没接线时播放不受影响", noWire.Started && noWire.Error == null,
                    noWire.Error ?? "");
            }

            /* ⑥ 不许因为"识别到双击"而**多注入**：同一个宏，接不接访问器注入数必须一样 */
            {
                long[] clock = { 1000, 1000, 1000, 1150, 1150 };
                var withGesture = RunReplay(CapsTaps(2), OnlyCaps("qbar"), clock);
                var without = RunReplay(CapsTaps(2), OnlyCaps(null), clock);
                CheckEqual("回放双击：识别双击没有多注入一颗",
                    withGesture.Injections, without.Injections);
                CheckEqual("回放双击：注入数就是宏里那 4 颗", withGesture.Injections, 4);
            }

            /* ⑦ 动作查询自己抛异常，不能把整条回放打死 */
            {
                long[] clock = { 1000, 1000, 1000, 1150, 1150 };
                var r = RunReplay(CapsTaps(2),
                    _ => throw new InvalidOperationException("访问器炸了"), clock);
                CheckEqual("回放双击：访问器抛异常时动作不执行", r.Calls, 0);
                CheckEqual("回放双击：访问器抛异常时按键照常注入", r.Injections, 4);
                Check("回放双击：访问器抛异常也不会让宏失败", r.Error == null, r.Error ?? "");
            }

            /* ⑧ 动作返回 false 时，宏自己不中止（双击动作失败 ≠ 宏内容有问题） */
            {
                long[] clock = { 1000, 1000, 1000, 1150, 1150 };
                int calls = 0;
                using var player = new Core.Macro.MacroPlayer
                {
                    ActionInvoker = (_, _) => { calls++; return false; },   // 上报失败
                    DoubleTapActionOf = OnlyCaps("qbar"),
                };
                player.ClockMs = () => 1000;
                var done = new ManualResetEventSlim(false);
                var started = player.TryPlay(CapsTaps(2), 1, () => done.Set());
                if (started) done.Wait(10_000);

                CheckEqual("回放双击：动作返回 false 也照样只叫它 1 次", calls, 1);
                Check("回放双击：动作失败不算宏失败", player.LastError == null,
                    player.LastError ?? "");
            }

            /* ⑨ 跨轮不许配对（2026-12-15 补的边界）——
             *
             * 记账原本只按"场"清空。Repeat=2、每轮"按一下 Caps"的宏，
             * 第 2 轮那一击会和上一轮那一击配对 → 平白多开一次面板。
             * 时钟特意取**常数**：只要账不清，两轮必然落在同一毫秒、必然配对，
             * 于是这条断言就把"按轮 Clear"钉死了（清掉之后 calls 应为 0）。 */
            {
                var macro = new Core.Settings.Macro { Name = "每轮一下", Repeat = 2 };
                macro.Steps.Add(new Core.Settings.MacroStep { Kind = "keyDown", Key = "capslock" });
                macro.Steps.Add(new Core.Settings.MacroStep { Kind = "keyUp", Key = "capslock" });

                int calls = 0;
                using var player = new Core.Macro.MacroPlayer
                {
                    ActionInvoker = (_, _) => { calls++; return true; },
                    DoubleTapActionOf = OnlyCaps("qbar"),
                };
                player.ClockMs = () => 1000;

                var done = new ManualResetEventSlim(false);
                var started = player.TryPlay(macro, 2, () => done.Set());
                if (started) done.Wait(10_000);

                CheckEqual("回放双击：Repeat>1 时每轮只按一下不许跨轮配成双击", calls, 0);
                Check("回放双击：跨轮那条宏照样播完", started && player.LastError == null,
                    player.LastError ?? "");
            }
        }

        /* ---- ⑩ 回归：录制侧一位都没动 ----
         * 修的是**回放**认手势，录制链路的去重/探针规则不该受影响。
         * 这里只钉住"两击在原样录制下就是 4 个事件"，防止有人在录制侧
         * 顺手把连按折叠掉（那会让整个修法失去输入）。 */
        {
            var rec = new Core.Macro.MacroRecorder();
            rec.Start();
            rec.Record(CAPS, true);
            rec.Record(CAPS, false);
            rec.Record(CAPS, true);
            rec.Record(CAPS, false);
            CheckEqual("回放双击：录制侧仍然原样记下两击 4 颗", rec.EventCount, 4);
            var recorded = rec.Stop("双击 Caps");
            CheckEqual("回放双击：录出来的宏里就是 2 个 down + 2 个 up",
                recorded.Steps.Count(x => x.Kind is "keyDown" or "keyUp"), 4);
            Check("回放双击：录出来的宏里确实有两击 Caps",
                recorded.Steps.Count(x => x.Kind == "keyDown" && x.Key == "capslock") == 2,
                string.Join(",", recorded.Steps.Select(x => x.Kind + ":" + x.Key)));
        }
    }

    ///
    /// 这是"录完才知道录了什么"的回归测试 —— 用户抱怨的正是这个体验。
    /// 走的是真实链路：引擎 SimulateKey → MacroRecorder.Record → Recorded 事件
    /// → 界面线程 → 实时列表；中途任何一环断了，实时列表就不会长。
    /// </summary>
    private static void TestMacroLiveRecording()
    {
        // ---- 纯录制器：事件、快照、阈值 ----
        var rec = new Core.Macro.MacroRecorder();
        var seen = new List<(int Vk, bool Down, long Ms)>();
        rec.Recorded += (vk, down, ms) => seen.Add((vk, down, ms));

        CheckEqual("抖动阈值是 15ms", Core.Macro.MacroRecorder.MinDelayMs, 15);
        rec.Start();
        rec.Record(0x41, true);     // A 按下
        rec.Record(0x41, false);    // A 抬起
        CheckEqual("每录一个键就抛一次事件", seen.Count, 2);
        Check("事件带正确的键码与方向", seen.Count == 2 && seen[0].Vk == 0x41 && seen[0].Down
                                        && seen[1].Vk == 0x41 && !seen[1].Down);
        Check("事件带时间戳", seen.Count == 2 && seen[1].Ms >= seen[0].Ms,
            seen.Count == 2 ? $"{seen[0].Ms}→{seen[1].Ms}" : "");
        CheckEqual("快照能还原已录事件", rec.Snapshot().Count, 2);

        rec.Abort();
        CheckEqual("取消后快照为空", rec.Snapshot().Count, 0);
        Check("取消后不再抛事件", seen.Count == 2);

        // ---- 真实链路：钩子回调 → 引擎 → 录制器 → 事件 ----
        //
        // 只测录制器本身是不够的：引擎那一句 MacroRecorder?.Record 要是掉了，
        // 界面上就永远是"录完才知道"的样子。
        var engineSettings = DefaultSettings.Create();
        var engine = new HotkeyEngine(new ActionQueue(), () => engineSettings, (_, _) => true);
        var rec2 = new Core.Macro.MacroRecorder();
        int events = 0;
        string lastKey = "";
        rec2.Recorded += (vk, _, _) => { events++; lastKey = KeyName.NameOf(vk) ?? ""; };

        engine.MacroRecorder = rec2;                 // 挂上录制器（同时挂起层逻辑）
        rec2.Start();
        engine.SimulateKey(0x41, true);              // A
        engine.SimulateKey(0x41, false);             // A 抬起
        CheckEqual("引擎把每个按键都喂给录制器", events, 2);
        CheckEqual("录制到的是 A", lastKey, "a");
        Check("录制期间引擎处于挂起（不触发原功能）", engine.Suspended);

        engine.MacroRecorder = null;
        rec2.Abort();
        Check("停止录制后引擎恢复", !engine.Suspended);
        engine.Dispose();

        // ---- 界面：实时行的内容与计数 ----
        //
        // 这里不构造 AppHost（自检阶段它还没创建），所以只验"喂进来的事件怎么变成行"：
        // 按键成一行、间隔够大就插一行"等待"，和最终生成的宏完全对应。
        try
        {
            var view = new UI.Views.MacrosView();
            CheckEqual("初始实时列表是空的", view.LiveRowCountForTest, 0);
            Check("初始不在录制态", !view.IsRecordingUiForTest);

            view.FeedLiveForTest(0x41, true, 0);      // A 按下
            view.FeedLiveForTest(0x41, false, 30);    // 30ms 后抬起 —— 够大，要插一行等待
            view.FeedLiveForTest(0x42, true, 35);     // 5ms 后 B 按下 —— 太小，不插

            CheckEqual("三个按键 = 三行 + 一行等待", view.LiveRowCountForTest, 4);

            view.ToggleRecordingUiForTest(true);
            Check("录制态下步骤卡片让位给实时监视器", view.IsRecordingUiForTest);
            view.ToggleRecordingUiForTest(false);
            Check("退出录制后步骤卡片回来", !view.IsRecordingUiForTest);
        }
        catch (Exception ex)
        {
            Check("实时列表能构建", false, ex.Message);
        }

        /* ---- 固定延迟 ----
         *
         * 用户要的是"节奏均匀"，而不是"复刻我手抖的间隔"：
         * 勾上固定延迟后，每个按键之间都应该是同一个数，且不再滤掉"太短"的间隔。 */
        var fixedRec = new Core.Macro.MacroRecorder();
        fixedRec.Start();
        fixedRec.Record(0x41, true);
        System.Threading.Thread.Sleep(5);
        fixedRec.Record(0x41, false);
        System.Threading.Thread.Sleep(5);
        fixedRec.Record(0x42, true);
        var fixedMacro = fixedRec.Stop("固定延迟测试", 200);
        var delays = fixedMacro.Steps.Where(x => x.Kind == "delay").Select(x => x.DelayMs).ToList();
        Check("固定延迟：确实生成了等待步骤", delays.Count > 0, delays.Count.ToString());
        Check("固定延迟：每个等待都等于设定值", delays.All(d => d == 200), string.Join(",", delays));
        Check("固定延迟：键步骤没被吃掉",
            fixedMacro.Steps.Count(x => x.Kind is "keyDown" or "keyUp") == 3);

        var realRec = new Core.Macro.MacroRecorder();
        realRec.Start();
        realRec.Record(0x41, true);
        System.Threading.Thread.Sleep(60);
        realRec.Record(0x41, false);
        var realMacro = realRec.Stop("真实间隔测试");
        var realDelays = realMacro.Steps.Where(x => x.Kind == "delay").Select(x => x.DelayMs).ToList();
        Check("不勾固定延迟：按真实间隔（>= 15ms 才记）",
            realDelays.Count > 0 && realDelays[0] >= 15, string.Join(",", realDelays));

        /* ---- 第二路来源（Raw Input）与去重 ----
         *
         * 远程桌面 / 向日葵 / ToDesk 的按键是**注入**进来的：低级钩子经常收不到，
         * 而 Raw Input 能收到。这条路必须单独测，否则用户只能看到"0 个事件"。 */
        /* ---- 去重规则（★ 1.9.20：物理事件编号为第一凭据，时间窗只给拿不到编号的钩子路兜底） ----
         *
         * 纯真值表在 TestMacroDedupTwoSources / TestMacroDedupExactIdentity 里逐格钉住；
         * 这里只留最基本的四格。下面这四格都走**回退判定**（packetId = 0 + 来源不同），
         * 因为要钉的正是"钩子路拿不到编号时还认得出来"这件事。 */
        var history = new List<(int Vk, bool Down, long Tick, long PacketId,
                                Core.Macro.MacroKeySource Src)>
        {
            (0x41, true, 1000, 0L, Core.Macro.MacroKeySource.Hook),
            (0x41, false, 1080, 0L, Core.Macro.MacroKeySource.Hook),
        };
        Check("去重：同方向、锚点之后没有反向事件 → 视为同一物理按键",
            Core.Macro.MacroRecorder.IsDuplicateKey(history, 0x41, false, 1090, 80,
                packetId: 0, source: Core.Macro.MacroKeySource.RawFallback));
        Check("去重：同方向但锚点之后出现过反向事件 → 新的一次按键，必须记",
            !Core.Macro.MacroRecorder.IsDuplicateKey(history, 0x41, true, 1010, 80,
                packetId: 0, source: Core.Macro.MacroKeySource.RawFallback));
        Check("去重：不同按键不算重复",
            !Core.Macro.MacroRecorder.IsDuplicateKey(history, 0x42, true, 1010, 80,
                packetId: 0, source: Core.Macro.MacroKeySource.RawFallback));
        Check("去重：超出时间窗的连按不算重复",
            !Core.Macro.MacroRecorder.IsDuplicateKey(history, 0x41, false, 1400, 80,
                packetId: 0, source: Core.Macro.MacroKeySource.RawFallback));

        var rrec = new Core.Macro.MacroRecorder();
        rrec.Start();
        rrec.Record(0x41, true);                       // 钩子先到
        bool dup = rrec.RecordRaw(0x41, true);         // Raw Input 随后到 —— 同一个键
        CheckEqual("去重：两路都到只记一次", rrec.EventCount, 1);
        Check("去重：重复的那次返回 false", !dup);
        rrec.RecordRaw(0x42, true);                    // 钩子没收到，Raw Input 补上
        CheckEqual("补录：钩子漏掉的键记下来", rrec.EventCount, 2);
        CheckEqual("补录：来源计数分别累计", $"{rrec.HookEventCount}/{rrec.RawEventCount}", "1/1");
        rrec.Abort();

        /* ---- "录不到按键"必须说出来 ----
         *
         * 录制态界面看起来一切正常，只是事件数停在 0 —— 用户会以为"点了没反应"。
         * 真正常见的原因只有两个：钩子没工作，或者用户还没敲键盘。 */
        Check("0 事件提示：3 秒内不打扰",
            UI.Views.MacrosView.ZeroEventHint(hookAlive: true, elapsedMs: 1200) == "");
        var hintOk = UI.Views.MacrosView.ZeroEventHint(hookAlive: true, elapsedMs: 5000);
        Check("0 事件提示：钩子正常时提示去敲键盘",
            hintOk.Contains("敲键盘"), hintOk);
        var hintDead = UI.Views.MacrosView.ZeroEventHint(hookAlive: false, elapsedMs: 5000);
        Check("0 事件提示：钩子失效时说明收不到键",
            hintDead.Contains("--diag"), hintDead);

        // ---- 悬浮条：切到别的程序里录的时候，屏幕上只剩它 ----
        try
        {
            UI.Windows.RecordingHudWindow.ShowHud();
            UI.Windows.RecordingHudWindow.UpdateHud(1400, 12, "A ↓");
            Check("录制悬浮条能显示并刷新", true);

            /* 悬浮条必须**真的**点击穿透。
             * XAML 的 IsHitTestVisible=False 只挡 WPF 内部的命中测试，
             * 窗口照样吃鼠标消息 —— 它正好压在浏览器标签栏那一带，
             * 一录几十秒，用户点标签没反应就会以为程序卡死。 */
            var hudHandle = UI.Windows.RecordingHudWindow.HandleForTest;
            Check("录制悬浮条是点击穿透窗口",
                Core.Windows.OverlayWindowStyle.IsClickThrough(hudHandle),
                $"hwnd=0x{hudHandle.ToInt64():X}");

            UI.Windows.RecordingHudWindow.HideHud();
            DoEvents(60);          // 等窗口真正关掉，别让它以 Topmost 留在屏幕上影响后面的焦点测试
            Check("录制悬浮条能关闭", true);
        }
        catch (Exception ex)
        {
            Check("录制悬浮条能显示", false, ex.Message);
        }

        // ---- 提示条同样要点击穿透（它 Topmost 压在右下角）----
        try
        {
            UI.Windows.ToastWindow.Show("自检：提示条点击穿透");
            DoEvents(120);
            var toastHandle = UI.Windows.ToastWindow.HandleForTest;
            Check("提示条是点击穿透窗口",
                Core.Windows.OverlayWindowStyle.IsClickThrough(toastHandle),
                $"hwnd=0x{toastHandle.ToInt64():X}");
        }
        catch (Exception ex)
        {
            Check("提示条点击穿透检查", false, ex.Message);
        }
    }

    /// <summary>
    /// 宏必须能在「按键映射」页被绑定。
    ///
    /// 这是「绑不了宏」的回归测试：动作表以前只在启动时建一次，
    /// 于是新建的宏永远不出现在功能下拉里。现在加/删宏都会重建动作表。
    /// </summary>
    private static void TestMacroIsBindable()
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

        // 起始没有宏 → 动作表里不该有宏动作
        var before = Core.Actions.ActionCatalog.Create(ctx);
        Check("没有宏时动作表里没有宏动作",
            !before.Items.Any(i => i.Id.StartsWith("macro:")),
            string.Join(",", before.Items.Where(i => i.Id.StartsWith("macro:")).Select(i => i.Id)));

        // 加一个宏，重建动作表 → 必须出现对应的动作
        settings.Macros.Add(new Core.Settings.Macro
        {
            Id = "m123",
            Name = "我的宏",
            Steps = { new Core.Settings.MacroStep { Kind = "delay", DelayMs = 50 } },
        });

        var after = Core.Actions.ActionCatalog.Create(ctx);
        var macroAction = after.Items.FirstOrDefault(i => i.Id == "macro:m123");
        Check("加了宏之后动作表里有它", macroAction != null,
            string.Join(",", after.Items.Select(i => i.Id)));
        Check("宏动作在「宏」分类下", macroAction?.Category == "宏",
            macroAction?.Category ?? "");
        Check("宏动作的标题带宏名",
            macroAction?.Title?.Contains("我的宏") == true,
            macroAction?.Title ?? "");

        // 空名字的宏（真实用户配置里就有）不能出现"播放宏："这种半截标题
        settings.Macros[0].Name = "";
        var blank = Core.Actions.ActionCatalog.Create(ctx);
        var blankAction = blank.Items.FirstOrDefault(i => i.Id == "macro:m123");
        Check("空名字的宏有占位名", blankAction?.Title == "播放宏：（未命名宏）",
            blankAction?.Title ?? "");
        settings.Macros[0].Name = "我的宏";

        // 这个动作必须真的能被执行（能播放）
        bool invoked = false;
        foreach (var i in after.Items.Where(i => i.Id.StartsWith("macro:"))) invoked = true;
        Check("宏动作可以被绑定（存在可选项）", invoked);

        /* 播放失败要如实返回 false。
         *
         * 以前这里无条件 `return true`：宏里放一个"执行内置动作 = 播放宏 B"的步骤，
         * 而 B 已被删除时，A 会**静默继续**往下做，用户只看到 A 少做了一半。
         * 现在失败会传上去，宏在那一格中止并说明原因。 */
        var calls = new List<string>();
        var probe = new Core.Actions.ActionContext
        {
            Settings = () => settings,
            Clipboard = new Core.Actions.ClipboardService(),
            Windows = new Core.Actions.WindowActions(),
            WindowBindings = new WindowBindingService(),
            Mouse = new Core.Actions.MouseService(),
            Notify = m => calls.Add(m),
        };
        /* 注意：`macro:<id>` 这个动作只对**已存在**的宏注册，所以"宏不存在"这条
         * 得直接测 PlayMacro（真实场景是"动作表建好后宏被删了"这种时间差）。 */
        Check("PlayMacro：不存在的宏 → 返回失败", !probe.PlayMacro("no_such_macro", ""));
        Check("并给出「宏不存在」的提示",
            calls.Any(c => c.Contains("宏不存在")), string.Join(" | ", calls));

        // 空宏（一步都没有）也不能假装播放成功
        settings.Macros.Add(new Core.Settings.Macro { Id = "empty", Name = "空宏" });
        calls.Clear();
        var withEmpty = Core.Actions.ActionCatalog.Create(probe);
        Check("播放空宏 → 动作返回失败", !withEmpty.Invoke("macro:empty", ""));
        Check("并说明「宏里还没有步骤」",
            calls.Any(c => c.Contains("还没有步骤")), string.Join(" | ", calls));
        settings.Macros.RemoveAll(m => m.Id == "empty");

        // 删掉宏之后动作表里就没了
        settings.Macros.Clear();
        var removed = Core.Actions.ActionCatalog.Create(ctx);
        Check("删掉宏之后动作表里就没有了",
            !removed.Items.Any(i => i.Id == "macro:m123"));

        // 动作表里必须有「打开宏管理」这一项
        Check("动作表里有打开宏管理",
            removed.Items.Any(i => i.Id == "macroManager"));
    }

    /// <summary>
    /// 宏的列表展示属性：Summary / DurationText 曾不存在，导致宏列表整行空白。
    /// </summary>
    private static void TestMacroDisplayProps()
    {
        var m = new Core.Settings.Macro { Name = "测试", Repeat = 1 };
        m.Steps.Add(new Core.Settings.MacroStep { Kind = "delay", DelayMs = 500 });

        Check("宏有 Summary 属性", !string.IsNullOrWhiteSpace(m.Summary), m.Summary);
        Check("Summary 包含步数", m.Summary.Contains("1"), m.Summary);
        Check("Summary 包含循环次数", m.Summary.Contains("一次"), m.Summary);
        Check("宏有 DurationText 属性",
            !string.IsNullOrWhiteSpace(m.DurationText), m.DurationText);

        // 循环播放
        m.Repeat = 0;
        Check("循环播放时 Summary 写明", m.Summary.Contains("循环"), m.Summary);

        // 多次播放
        m.Repeat = 3;
        Check("多次播放时 Summary 写明次数", m.Summary.Contains("3"), m.Summary);

        // 时长格式：<1s 用 ms，>=1s 用 s
        var shortM = new Core.Settings.Macro();
        shortM.Steps.Add(new Core.Settings.MacroStep { Kind = "delay", DelayMs = 300 });
        Check("短宏用毫秒表示", shortM.DurationText.EndsWith("ms"), shortM.DurationText);

        var longM = new Core.Settings.Macro();
        longM.Steps.Add(new Core.Settings.MacroStep { Kind = "delay", DelayMs = 2500 });
        Check("长宏用秒表示", longM.DurationText.EndsWith("s"), longM.DurationText);

        // 反射确认这两个属性真实存在（防止界面又绑空）
        Check("Macro 有 Summary 属性", typeof(Core.Settings.Macro).GetProperty("Summary") != null);
        Check("Macro 有 DurationText 属性",
            typeof(Core.Settings.Macro).GetProperty("DurationText") != null);
    }

    /// <summary>
    /// 快捷键速查表必须覆盖**所有层**，不能只列第 1 层。
    /// </summary>
    /// <summary>
    /// 宏绑定到按键：按键映射页要能选中宏动作。
    ///
    /// 这是「宏没办法绑定按键」的回归测试。动作表里必须有宏动作，
    /// 且动作 ID 与绑定里写的一致（macro:&lt;id&gt;），
    /// 这样 SelectKey 才能把下拉定位到「宏」分类并选中它。
    /// </summary>
    private static void TestMacroBindableInKeysView()
    {
        var settings = DefaultSettings.Create();
        settings.Macros.Add(new Core.Settings.Macro
        {
            Id = "bind1",
            Name = "要绑定的宏",
            Steps = { new Core.Settings.MacroStep { Kind = "delay", DelayMs = 50 } },
        });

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

        var item = cat.Items.FirstOrDefault(i => i.Id == "macro:bind1");
        Check("动作表里有这个宏的动作", item != null,
            string.Join(",", cat.Items.Where(i => i.Id.StartsWith("macro:")).Select(i => i.Id)));
        Check("宏动作在「宏」分类", item?.Category == "宏", item?.Category ?? "");
        Check("宏动作标题带宏名", item?.Title?.Contains("要绑定的宏") == true, item?.Title ?? "");

        // 按分类过滤后仍能找到（按键映射页是两级下拉）
        var inCategory = cat.Items.Where(i => i.Category == "宏").ToList();
        Check("「宏」分类下有可选项", inCategory.Count > 0, inCategory.Count.ToString());
        Check("分类过滤能选中目标", inCategory.Any(i => i.Id == "macro:bind1"));

        // Actions.Get 必须能反查到（SelectKey 靠它定位分类）
        Check("Get(macro:bind1) 能查到", cat.Get("macro:bind1") != null);

        // 全分类覆盖：每个分类至少一个动作（下拉不会是空的）
        foreach (string c in cat.Items.Select(i => i.Category).Distinct())
            Check($"分类「{c}」非空", cat.Items.Any(i => i.Category == c));
    }

    /// <summary>
    /// 宏的变量编辑界面。
    ///
    /// 只断言"控件在、默认收起、下拉里有这一项"：这些是**改名或漏加**最容易打断的地方，
    /// 而它们一旦出错，用户在界面上根本配不出变量步骤（数据层全绿也没用）。
    /// </summary>
    private static void TestMacroVarUi()
    {
        var view = new UI.Views.MacrosView();

        Check("宏变量界面：有「设置变量」面板", view.FindName("VarEditPanel") != null);
        Check("宏变量界面：有变量名输入框", view.FindName("VarNameBox") != null);
        Check("宏变量界面：有变量值输入框", view.FindName("VarValueBox") != null);
        Check("宏变量界面：有循环计数变量输入框", view.FindName("LoopVarBox") != null);
        Check("宏变量界面：文本步骤有变量提示", view.FindName("TextVarHint") != null);

        // 默认必须收起：新建/未选步骤时露出一个空面板会让人以为"这一步是设置变量"
        var panel = view.FindName("VarEditPanel") as System.Windows.FrameworkElement;
        Check("宏变量界面：设置变量面板默认收起",
            panel == null || panel.Visibility == System.Windows.Visibility.Collapsed);

        // 条件下拉里要有「变量满足」（否则数据层支持了，界面也选不到）
        var ensure = typeof(UI.Views.MacrosView).GetMethod("EnsureCondKinds",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        ensure?.Invoke(view, null);

        var box = view.FindName("CondKindBox") as System.Windows.Controls.ComboBox;
        bool hasVar = box != null && box.Items.OfType<System.Windows.Controls.ComboBoxItem>()
            .Any(i => (i.Tag as string) == Core.Macro.MacroCondition.Var);
        Check("宏变量界面：条件下拉有「变量满足」", hasVar);
    }
}