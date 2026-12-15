using System;
using System.Reflection;
using System.Threading;
using InputPlus.UI;

namespace InputPlus;

/// <summary>
/// 自检：「跟踪中，这一笔不许自己消失」。
///
/// 规则（v1.7.112 之后的最终形态）只有两条：
///   ① 覆盖层在**跟踪中**不许被排期收起 —— 靠 `HideOverlay` / `OnOverlayGuard`
///      里的 `IsTracking` 闸；
///   ② 唯一的例外：停手满 8 秒（多半是抬手丢了）由看门狗收掉，而且必须
///      「变灰 + 提示 → 停一下 → 才收」，不能同帧硬清。
///
/// ⚠ v1.7.112 删掉了原来的第 ②③ 条 ——「立即执行之后手指还按着也不许收」
/// （v1.7.11 加，v1.7.101 又给它补了 8 秒超时提示）。上游 <c>A/T.cs:497-527</c>
/// 是**识别到就结算画面、不等松手**，用户 2026-12-08 明确要求与上游一致。
/// 配套的 `_immediateHoldVk` / `CompleteImmediateHold` / `ExpireImmediateHold` /
/// `ImmediateHoldExpired` 已整体删除，这里的用例只保留还成立的部分。
/// 抬起照旧要吞（`_swallowUpVk`）—— 那是"配对 MouseUp"的问题，跟画面留多久无关。
///
/// ── v1.7.101：用户第四次报"按键没松，轨迹提前消失" ─────────────────────
///
/// 现场（<c>%TEMP%\inputplus-gesture.log</c>，一次性抓到 15 次同款）：
/// <code>
///   20:50:49.602  ClearTrail caller=Begin
///   20:50:50.433  ResetActive tracking=True activeSince=49635734 lastMove=49636218 points=286
///   20:50:50.434  hide delay=0 tracking=False epoch=51 immediateHold=0
/// </code>
/// 从 `Begin` 到 `ResetActive` 恒为 830~1040ms，与笔画长短无关 —— 那个 800ms
/// 就是已经删掉的 `HealStuckButton`：它拿 `GetAsyncKeyState` 判"键还按着吗"，
/// 而这一笔的**按下正是被我们吞掉的**，查询永远返回 0，于是每一笔都在第 800ms
/// 被判成"抬手丢了"硬收。同一段还顺手清掉 `_swallowUpVk`
/// （把"立即执行等松手"拆了）并补发一次点击（按住不放反而凭空点一下）。
/// </summary>
public static partial class SelfTest
{
    private static void TestGestureHold()
    {
        CheckEqual("手势：按住上限就是 8 秒", GestureService.GestureHoldLimitMs, 8000);

        long t0 = 1_000_000;
        CheckEqual("手势：刚画完一个点不算超时", GestureService.StrokeExpired(t0, t0), false);
        CheckEqual("手势：差 1ms 到 8 秒仍不算超时",
            GestureService.StrokeExpired(t0 + 7999, t0), false);
        CheckEqual("手势：正好 8 秒仍不算超时（要「超过」）",
            GestureService.StrokeExpired(t0 + 8000, t0), false);
        CheckEqual("手势：停手超过 8 秒才算超时",
            GestureService.StrokeExpired(t0 + 8001, t0), true);

        /* 口径是"最后一个轨迹点之后"（v1.7.14），不是"按下之后"：
         * 画 1 分钟、每个点都在刷新计时 → 永远不超时。以前从按下算，
         * 画 2 秒再按住想 6 秒就被收掉 —— 用户报的"手还按着线自己没了"。 */
        CheckEqual("手势：一直有新的点就一直不超时（画一分钟也没事）",
            GestureService.StrokeExpired(t0 + 60_000, t0 + 59_900), false);
        CheckEqual("手势：点停住之后才开始计 8 秒",
            GestureService.StrokeExpired(t0 + 60_000, t0 + 51_999), true);

        TestGestureHoldExpiryUx();
        TestGestureStuckHealGone();
        TestGestureUpSwallowPairing();
    }

    /// <summary>
    /// 「按下被吞、抬起要配对吞」这条标记只能活在一次按压里（v1.7.114）。
    ///
    /// 现场（用户 2026-12-08）：「划完手势之后有一段时间鼠标会失灵」。
    /// 能产生那种手感的只有这一条：某次立即执行的**抬起丢了**，标记留在
    /// `_swallowUpVk` 上，之后吞掉**后来某一次普通点击的抬起** —— 那一下的按下
    /// 是放行的，前台程序只收到按下、收不到抬起，于是"某个键一直按着"：
    /// 右键菜单不弹、拖拽粘在光标上、点什么都没反应，直到下一次按下把它顶回来。
    ///
    /// 判据只有"同一颗键又按下"（鼠标键没有自动重复）。组合手势按的是**另一颗**键，
    /// 那时主键的抬起还该吞 —— 所以不能让"任意按下"都清掉它，必须按 vk 比。
    /// </summary>
    private static void TestGestureUpSwallowPairing()
    {
        /* 作废：同一颗键又按下 = 上一拍的抬起丢了。 */
        CheckEqual("配对：同一颗右键又按下 → 上一拍的抬起标记作废",
            GestureService.DropStaleUpSwallow(0x02, 0x02), true);
        CheckEqual("配对：中键同样成立",
            GestureService.DropStaleUpSwallow(0x04, 0x04), true);

        /* 不作废：换了一颗键 —— 这正是组合手势（按住右键补左键），
         * 主键的抬起还没到，清掉它就会漏一个没有配对的 MouseUp 给前台。 */
        CheckEqual("配对：按住右键补左键时，右键的标记不许被清",
            GestureService.DropStaleUpSwallow(0x02, 0x01), false);
        CheckEqual("配对：本来就没挂着标记 → 什么都不用做",
            GestureService.DropStaleUpSwallow(0, 0x02), false);

        /* 接线必须真的在按下入口上：只写纯函数不调用，等于没修。
         * 判据取 OnButtonCore 的 IL 里有没有出现那个方法的元数据令牌 ——
         * 改名字、搬到别处不调用，这里都会红。 */
        var core = typeof(GestureService).GetMethod("OnButtonCore",
            BindingFlags.Instance | BindingFlags.NonPublic);
        var drop = typeof(GestureService).GetMethod("DropStaleUpSwallow",
            BindingFlags.Static | BindingFlags.NonPublic);
        Check("配对：按下入口真的调用了「作废旧标记」",
            core != null && drop != null && CallsToken(core, drop));

        /* 补发一次点击时，按下与抬起必须用**同一个点**（v1.7.114）。
         *
         * 以前两条各自取一次光标：中间 40ms 里光标只要挪过一条窗口边，抬起就落到
         * 另一个窗口上 —— 前一个窗口只收到按下、永远等不到抬起，"点什么都像失灵"。
         * 判据钉在 IL 上：坐标只算一次（CursorAsAbsolute ×1），事件发两次（SendMouseAt ×2）。 */
        var sender = typeof(InputPlus.Core.Input.InputSender);
        var tap = sender.GetMethod("TapMouseWithHold",
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        var abs = sender.GetMethod("CursorAsAbsolute",
            BindingFlags.Static | BindingFlags.NonPublic);
        var at = sender.GetMethod("SendMouseAt",
            BindingFlags.Static | BindingFlags.NonPublic);
        Check("补发：坐标只取一次",
            tap != null && abs != null && CountToken(tap, abs) == 1,
            tap == null || abs == null ? "方法缺失" : "×" + CountToken(tap, abs));
        Check("补发：按下与抬起各发一条（共用同一份坐标）",
            tap != null && at != null && CountToken(tap, at) == 2,
            tap == null || at == null ? "方法缺失" : "×" + CountToken(tap, at));
        Check("补发：不再有「各取一次坐标」的老函数",
            sender.GetMethod("SendMouseAtCursor",
                BindingFlags.Static | BindingFlags.NonPublic) == null);
    }

    /// <summary>
    /// <paramref name="caller"/> 的 IL 里有没有调用 <paramref name="callee"/>。
    ///
    /// 找的是**元数据令牌**（call 指令后面那 4 个字节），不是方法名字符串 ——
    /// 名字在元数据堆里，方法体里一个字节都没有（第一版按名字找，红了）。
    /// 4 字节随机撞上的概率是 2⁻³²，不需要再逐个 opcode 走一遍 IL。
    /// </summary>
    private static bool CallsToken(System.Reflection.MethodBase caller, System.Reflection.MethodBase callee)
        => CountToken(caller, callee) > 0;

    /// <summary>见 <see cref="CallsToken"/>：数出现次数（用来钉"只取一次坐标 / 发两条事件"）。</summary>
    private static int CountToken(System.Reflection.MethodBase caller, System.Reflection.MethodBase callee)
    {
        try
        {
            var il = caller.GetMethodBody()?.GetILAsByteArray();
            if (il == null) return 0;
            byte[] token = BitConverter.GetBytes(callee.MetadataToken);
            int count = 0;
            for (int i = 0; i + token.Length <= il.Length; i++)
            {
                bool hit = true;
                for (int j = 0; j < token.Length; j++)
                {
                    if (il[i + j] != token[j]) { hit = false; break; }
                }
                if (hit) count++;
            }
            return count;
        }
        catch { return 0; }
    }

    /// <summary>超时那一屏的观感：变灰 + 「手势超时」→ 停一下 → 才收。</summary>
    private static void TestGestureHoldExpiryUx()
    {
        /* 「变灰 + 提示」要真的停留：0 就是同帧硬清（WPF 只提交最终状态），
         * 用户看到的还是"凭空消失"。上限 1 秒，免得一条作废的轨迹赖在屏上。 */
        int linger = GestureService.HoldTimeoutLingerMs;
        Check("超时提示停得够久，但不超过 1 秒", linger is >= 400 and <= 1000, linger + "ms");
        /* v1.7.122：「未识别」改成同帧清空（0），所以这条不再比大小 ——
         * 只钉住"超时提示必须真的停留"，不然它俩会一起变成"凭空消失"。 */
        Check("超时提示必须 > 0（0 就是同帧硬清，等于没提示）", linger > 0, linger + "ms");

        /* 这条收尾必须存在，而且必须分成「收状态」和「变灰+提示」两步：
         * 只有把 ResetActive 的 hideOverlay 关掉，灰色那一帧才画得出来。 */
        var expire = typeof(GestureService).GetMethod("ExpireStrokeOnHold",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Check("手势服务：8 秒收尾统一走 ExpireStrokeOnHold", expire != null);
        Check("手势服务：「变灰 + 提示」入口存在", typeof(GestureService).GetMethod("ShowHoldTimeout",
            BindingFlags.Instance | BindingFlags.NonPublic) != null);

        /* v1.7.112：这里原来还有一条「「立即执行」也有同一套超时收尾」
         * （断言 ExpireImmediateHold 存在）—— 那套机制已整体删除，断言跟着删。
         * 留着它会逼着以后的人把死方法加回来。 */

        var reset = typeof(GestureService).GetMethod("ResetActive",
            BindingFlags.Instance | BindingFlags.NonPublic);
        var pars = reset?.GetParameters() ?? Array.Empty<ParameterInfo>();
        Check("手势服务：ResetActive 能只收状态、不擦屏（hideOverlay 参数）",
            pars.Length == 1 && pars[0].ParameterType == typeof(bool) && pars[0].Name == "hideOverlay"
            && pars[0].HasDefaultValue && (bool)pars[0].DefaultValue!,
            pars.Length == 0 ? "没有参数" : string.Join(", ", Array.ConvertAll(pars, p => p.Name)));

        /* 覆盖层要用同一支「未识别」笔写「手势超时」：颜色语义一致（这一笔作废了），
         * 只是文案不同。真建一个窗口验一遍：字对了，轨迹也必须是灰的。 */
        try
        {
            var overlay = new InputPlus.UI.Windows.GestureOverlayWindow();
            overlay.ShowUnrecognized(120, 240, "手势超时");
            CheckEqual("超时：名称框写「手势超时」", overlay.LabelTextForTest, "手势超时");
            var color = overlay.TrailColorForTest;
            Check("超时：轨迹同样是灰的（R=G=B）",
                color.R == color.G && color.G == color.B, color.ToString());
            try { overlay.Close(); } catch { }
        }
        catch (Exception ex)
        {
            Check("超时：覆盖层能画出「手势超时」", false, ex.GetType().Name + ": " + ex.Message);
        }
    }

    /// <summary>
    /// 那个 800ms 的 `GetAsyncKeyState` 自愈不许回来 —— 它是"手还按着、线自己没了"的根因。
    ///
    /// 判据本身不成立：起手那一下的按下被 `OnButton` 吞掉，系统队列里没有这次按下，
    /// `GetAsyncKeyState` 对这一整笔永远说"没按下"。只要它回来，每笔手势都会在第 800ms
    /// 被硬收（<c>%TEMP%\inputplus-gesture.log</c> 里 15 次现场，见文件头）。
    /// </summary>
    private static void TestGestureStuckHealGone()
    {
        const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Static
            | BindingFlags.Public;
        Check("手势：不再有 GetAsyncKeyState 那种「键卡住」自愈（它每笔都在第 800ms 误收）",
            typeof(GestureService).GetMethod("HealStuckButton", Any) == null);
        Check("手势：也不留那个 800ms 计时字段",
            typeof(GestureService).GetField("_stuckSince", Any) == null);
    }

    /// <summary>
    /// F10：手势鼠标采样（委托缓存 + 采样环序号 long）。
    ///
    /// 旧实现每次入队 `new Action(() => ...)`（闭包分配）；`_moveWrite/_moveRead` 是 int，
    /// 序号回绕后读写差依赖 unchecked 溢出语义。这一组钉住：
    ///   ① 纯判据（溢出窗口、环形索引）在跨 int 上限后仍正确；
    ///   ② 委托在构造时就存在、且采样入口不再 new Action（IL 令牌 + 元数据）；
    ///   ③ 真实入口走一遍：同一拍连发折成一次、排队的那一拍就是缓存的那个委托、执行后 pending 复位。
    /// </summary>
    private static void TestGestureMoveRing()
    {
        // ---- 1~6：采样环纯判据 ----
        Check("采样环：跨过 int 上限后读写差仍正确",
            !GestureService.MoveRingOverrun((long)int.MaxValue + 100, (long)int.MaxValue + 50));
        Check("采样环：落后一整圈算溢出", GestureService.MoveRingOverrun(5000, 0));
        Check("采样环：正好落后一圈减一格不算溢出",
            !GestureService.MoveRingOverrun(GestureService.MoveRingCap - 1, 0));
        Check("采样环：溢出后窗口只保留最近一圈",
            GestureService.MoveRingOverrun(GestureService.MoveRingCap, 0)
            && (long)5_000_000_000L - (GestureService.MoveRingCap - 1) > 0);
        {
            int idx = GestureService.MoveRingIndex((long)int.MaxValue + 5);
            Check("采样环索引：int.MaxValue+5 仍落在合法槽位",
                idx == (int)(((long)int.MaxValue + 5) & (GestureService.MoveRingCap - 1))
                && idx >= 0 && idx < GestureService.MoveRingCap);
        }
        Check("采样环索引：long 大序号（2^32+3）与低 11 位一致",
            GestureService.MoveRingIndex((1L << 32) + 3) == 3);

        // ---- 7：委托在构造时就绪（字段只读 + 构造函数真的赋值 + 目标方法存在）----
        const BindingFlags Inst = BindingFlags.Instance | BindingFlags.NonPublic;
        var fld = typeof(GestureService).GetField("_edgeSampleAction", Inst);
        var ctor = typeof(GestureService).GetConstructor(new[] { typeof(AppHost) });
        var tick = typeof(GestureService).GetMethod("OnEdgeSampleTick", Inst);
        Check("鼠标采样委托：构造时已就绪，不靠懒建",
            fld != null && fld.FieldType == typeof(Action) && fld.IsInitOnly
            && tick != null && ctor != null && CountFieldToken(ctor, fld) >= 1,
            fld == null ? "字段缺失" : ctor == null ? "构造函数缺失" : "token×" + CountFieldToken(ctor, fld));

        // ---- 8：采样入口复用缓存委托，不再每次 new Action ----
        var moveSample = typeof(GestureService).GetMethod("OnMouseMoveSample",
            Inst | BindingFlags.Static);
        /* 委托的构造函数在反射里不是无参的：是 (object, IntPtr)。IL 里 new Action(...) 用的就是它。 */
        var actionCtor = typeof(Action).GetConstructor(
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null,
            new[] { typeof(object), typeof(IntPtr) }, null);
        int newActions = (moveSample != null && actionCtor != null)
            ? CountToken(moveSample, actionCtor) : -1;
        int fieldRefs = (moveSample != null && fld != null) ? CountFieldToken(moveSample, fld) : 0;
        Check("鼠标采样入口不再每次 new Action（复用缓存委托）",
            moveSample != null && fld != null && actionCtor != null
            && fieldRefs >= 1 && newActions == 0,
            moveSample == null ? "入口缺失" : "newAction×" + newActions + " field×" + fieldRefs);

        // ---- 9：真实入口：折流 + 委托实例复用 + 排队的一拍执行后 pending 复位 ----
        /* GestureService 的构造函数要 AppHost（会起整台程序），自检里不建真的；
         * 用未初始化实例 + 反射把缓存委托换成探针，直接走真实的 OnMouseMoveSample 方法体。
         * 只有 _active=false / 坐标 / pending / 委托这几个字段会被碰到。 */
        try
        {
            var fake = (GestureService)System.Runtime.CompilerServices.RuntimeHelpers
                .GetUninitializedObject(typeof(GestureService));
            int runs = 0;
            Action counting = () => Interlocked.Increment(ref runs);
            fld!.SetValue(fake, counting);

            var before = fake.EdgeSampleActionForTest;
            fake.OnMouseMoveSampleForTest(10, 20);
            var after = fake.EdgeSampleActionForTest;
            Check("鼠标采样委托：连续两次采样用的是同一个委托实例",
                ReferenceEquals(counting, before) && ReferenceEquals(before, after));
            CheckEqual("鼠标采样：首拍入队（pending=1）", fake.EdgeSamplePendingForTest, 1);

            fake.OnMouseMoveSampleForTest(11, 21);
            CheckEqual("鼠标采样：同一拍连发折成一次（pending 仍是 1）",
                fake.EdgeSamplePendingForTest, 1);

            DoEvents(60);
            CheckEqual("鼠标采样：排队的那一拍就是缓存的那个委托（只跑一次）", runs, 1);

            /* 换成真实的 OnEdgeSampleTick（绑到同一个假实例）：它第一件事就是把 pending 清 0，
             * 之后 SampleEdgeZone 读 _host 会 NRE —— 被它自己的 catch 吞掉，不影响复位。
             * 先直接调一次清掉上一拍的 pending（counting 探针不会清它）。 */
            var real = (Action)Delegate.CreateDelegate(typeof(Action), fake, tick!);
            real();
            CheckEqual("鼠标采样：真实的一拍会把 pending 清回 0", fake.EdgeSamplePendingForTest, 0);
            fld.SetValue(fake, real);
            fake.OnMouseMoveSampleForTest(1, 1);
            DoEvents(60);
            CheckEqual("鼠标采样：排队的一拍执行后 pending 复位（不会卡在 1）",
                fake.EdgeSamplePendingForTest, 0);

            fake.OnMouseMoveSampleForTest(2, 2);
            CheckEqual("鼠标采样：复位后能再次入队", fake.EdgeSamplePendingForTest, 1);
            DoEvents(60);
            CheckEqual("鼠标采样：再执行一拍后 pending 又是 0", fake.EdgeSamplePendingForTest, 0);
        }
        catch (Exception ex)
        {
            Check("鼠标采样：真实入口（OnMouseMoveSample）可驱动", false,
                ex.GetType().Name + ": " + ex.Message);
        }
    }

    /// <summary>IL 里出现某个字段元数据令牌的次数（用于"构造函数真的给这个字段赋值"）。</summary>
    private static int CountFieldToken(MethodBase caller, System.Reflection.FieldInfo field)
    {
        try
        {
            var il = caller.GetMethodBody()?.GetILAsByteArray();
            if (il == null) return 0;
            byte[] token = BitConverter.GetBytes(field.MetadataToken);
            int count = 0;
            for (int i = 0; i + token.Length <= il.Length; i++)
            {
                bool hit = true;
                for (int j = 0; j < token.Length; j++)
                {
                    if (il[i + j] != token[j]) { hit = false; break; }
                }
                if (hit) count++;
            }
            return count;
        }
        catch { return 0; }
    }
}
