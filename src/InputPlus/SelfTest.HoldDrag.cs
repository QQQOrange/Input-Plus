using System;
using System.Threading;
using InputPlus.Core.HoldDrag;
using InputPlus.Core.Settings;
using InputPlus.Modules.HoldDrag;

namespace InputPlus;

/// <summary>
/// 自检：并进来的「按住拖拽」（AltDrag 的 hooks.c）。
///
/// 分两层：
///   · 配置 / 黑名单 / 动作表这些纯函数，直接算；
///   · 拖拽本身用**真窗口 + 假光标**走一遍完整链路（按住触发键 → 按下 → 移动 → 松开），
///     假光标是为了不挪用户的鼠标，真窗口是为了走真正的 MoveWindow。
///
/// 最要紧的一条断言是「没有队列、没有写线程」：MouseMove 事件一返回，窗口就得已经在
/// 新位置上 —— 几何当场算、MoveWindow 当场写（hooks.c:927 就是这一句）。
/// （v1.3.1 曾把写窗口挪到独立写入线程，窗口从此永远落后一到两帧，用户说"不跟手"；
/// 现在整条链路回到 altdrag 的同步语义，TestHoldDragSync 专门钉这一点。）
/// </summary>
public static partial class SelfTest
{
    private static void TestHoldDrag()
    {
        // 本组自检的靶子都是本进程自己造的窗口，而运行时自家窗口一律不拖（见 AltDragSink）。
        bool previousOwn = AltDragSink.DragOwnWindowForTest;
        AltDragSink.DragOwnWindowForTest = true;
        // 全链路已经是同步写了（hooks.c:927），这一组的几何断言"OnMouse 之后立刻 GetWindowRect
        // 比对"才成立。InlineWriteForTest 现在只做一件事：松手那一帧别拿假光标补写。
        // 同步语义本身由 TestHoldDragSync 单独钉（含抽帧与 MOVE_TIMER 补帧）。
        bool previousInline = AltDragSink.InlineWriteForTest;
        AltDragSink.InlineWriteForTest = true;
        try
        {
            TestHoldDragCore();
        }
        finally
        {
            AltDragSink.DragOwnWindowForTest = previousOwn;
            AltDragSink.InlineWriteForTest = previousInline;
        }
    }

    /// <summary>
    /// 「按住拖拽也要能在 Input Plus 自己的窗口上用」。
    ///
    /// 分两段：
    ///   · 登记表（主窗口 Loaded 时登记 / Closed 时注销）；
    ///   · 类型判据（<see cref="AltDragSink.DraggableOwnWindow"/>）—— 设置窗/对话框靠它放行。
    ///
    /// 只放行"像正常窗口"的自家窗口：附加菜单 / OSD / Toast 这些浮层铺在屏幕上，
    /// 被误拖走会让界面乱掉（历史事故：主窗口被拖到 -426,0），判据里仍然挡着。
    /// </summary>
    private static void TestHoldDragOwnWindow()
    {
        Core.HoldDrag.OwnWindowRegistry.ClearForTest();

        IntPtr main = new(0x1234);
        IntPtr menu = new(0x5678);

        Check("拖拽白名单：没登记就不是可拖窗口",
            !Core.HoldDrag.OwnWindowRegistry.IsAllowed(main));

        Core.HoldDrag.OwnWindowRegistry.Register(main);
        Check("拖拽白名单：登记后允许拖本程序窗口",
            Core.HoldDrag.OwnWindowRegistry.IsAllowed(main));
        Check("拖拽白名单：没登记的自家浮层仍然跳过",
            !Core.HoldDrag.OwnWindowRegistry.IsAllowed(menu));

        Core.HoldDrag.OwnWindowRegistry.Unregister(main);
        Check("拖拽白名单：注销后不再允许",
            !Core.HoldDrag.OwnWindowRegistry.IsAllowed(main));
        Check("拖拽白名单：空句柄永远不允许",
            !Core.HoldDrag.OwnWindowRegistry.IsAllowed(IntPtr.Zero));

        Core.HoldDrag.OwnWindowRegistry.ClearForTest();

        TestHoldDragOwnWindowPolicy();
    }

    /// <summary>
    /// 自家窗口"能不能拖"的判据本身（<see cref="AltDragSink.DraggableOwnWindow"/>）。
    ///
    /// 为什么单独钉：这里出错的形态是"点了没反应"，而且不报错、没日志 —— 2026-11-29
    /// 用户报「对于 Input Plus 的窗口调整不了」就是这条：上一版把 `GW_OWNER != 0` 和
    /// `WS_EX_TOOLWINDOW` 当成"浮层"，而本程序所有二级窗口都是以 Owner 弹出的
    /// （手势设置窗 / 手势菜单 / Lua 脚本窗），于是全被一票否决。
    /// 判据是纯函数，所以这里直接喂样式位，不需要真窗口、也不需要人动手。
    /// </summary>
    private static void TestHoldDragOwnWindowPolicy()
    {
        const long Caption = Native.WS_CAPTION;
        const long ThickFrame = Native.WS_THICKFRAME;

        Check("拖拽判据：登记过的主窗口能拖",
            AltDragSink.DraggableOwnWindow(registered: true, style: Caption, exStyle: 0));

        /* 本程序的手势设置窗 / 手势菜单 / Lua 脚本窗：普通系统标题栏 + owner，
         * 有几种 WPF 窗口还会带 WS_EX_TOOLWINDOW（WindowStyle=ToolWindow 的输入框就是）。
         * 三种"看起来像弹窗"的特征全占，但用户就是要能拖它 —— 所以三样都不许当否决条件。 */
        Check("拖拽判据：有标题栏的对话框能拖（owner 不是否决条件，2026-11-29）",
            AltDragSink.DraggableOwnWindow(false, Caption | ThickFrame, 0));
        Check("拖拽判据：toolwindow 样式但有标题栏照拖（AltSnap hooks.c:3054 同判法）",
            AltDragSink.DraggableOwnWindow(false, Caption, Native.WS_EX_TOOLWINDOW));

        Check("拖拽判据：点击穿透浮层不拖（手势覆盖层 / Toast / OSD）",
            !AltDragSink.DraggableOwnWindow(false, Caption, Native.WS_EX_TRANSPARENT));
        Check("拖拽判据：不抢焦点浮层不拖（录制条 / 文件对话框搜索条）",
            !AltDragSink.DraggableOwnWindow(false, Caption, Native.WS_EX_NOACTIVATE));
        Check("拖拽判据：自绘无标题栏弹层不拖（附加菜单 / Qbar / 搜索面板 / 中键菜单）",
            !AltDragSink.DraggableOwnWindow(false, Native.WS_VISIBLE, 0));

        /* 登记优先：主窗口被判据挡住，等于用户最想拖的那扇窗拖不动 ——
         * 这一步防的是"以后给主窗口加个分层样式，顺手把它自己排除掉"。 */
        Check("拖拽判据：主窗口即使被改成浮层样式也照拖（登记优先）",
            AltDragSink.DraggableOwnWindow(registered: true, style: 0,
                exStyle: Native.WS_EX_TRANSPARENT | Native.WS_EX_NOACTIVATE));
    }

    private static void TestHoldDragCore()
    {
        var fresh = new AppSettings();
        Check("按住拖拽：默认是关的", !fresh.HoldDragEnabled);
        CheckEqual("按住拖拽：默认没存过配置", fresh.HoldDragJson, "");

        /* WM_SIZING 的九宫格映射：中心缩放这一格以前返回 0（等于"不问了"），
         * AltSnap 的 map[2][2] 给的是 BOTTOMRIGHT + 事后回正中心（hooks.c:1429/1454）。
         * 这里把整张表钉住，免得以后有人把"中心"那一格又改回 0。 */
        CheckEqual("按住拖拽：WM_SIZING 九宫格-左上", AltDragCore.WmszFlag(DragEdge.Left, DragEdgeY.Top), Native.WMSZ_TOPLEFT);
        CheckEqual("按住拖拽：WM_SIZING 九宫格-上", AltDragCore.WmszFlag(DragEdge.Center, DragEdgeY.Top), Native.WMSZ_TOP);
        CheckEqual("按住拖拽：WM_SIZING 九宫格-右上", AltDragCore.WmszFlag(DragEdge.Right, DragEdgeY.Top), Native.WMSZ_TOPRIGHT);
        CheckEqual("按住拖拽：WM_SIZING 九宫格-左", AltDragCore.WmszFlag(DragEdge.Left, DragEdgeY.Center), Native.WMSZ_LEFT);
        CheckEqual("按住拖拽：WM_SIZING 九宫格-右", AltDragCore.WmszFlag(DragEdge.Right, DragEdgeY.Center), Native.WMSZ_RIGHT);
        CheckEqual("按住拖拽：WM_SIZING 九宫格-左下", AltDragCore.WmszFlag(DragEdge.Left, DragEdgeY.Bottom), Native.WMSZ_BOTTOMLEFT);
        CheckEqual("按住拖拽：WM_SIZING 九宫格-下", AltDragCore.WmszFlag(DragEdge.Center, DragEdgeY.Bottom), Native.WMSZ_BOTTOM);
        CheckEqual("按住拖拽：WM_SIZING 九宫格-右下", AltDragCore.WmszFlag(DragEdge.Right, DragEdgeY.Bottom), Native.WMSZ_BOTTOMRIGHT);
        CheckEqual("按住拖拽：WM_SIZING 九宫格-中心（AltSnap 用 BOTTOMRIGHT 问一次）",
            AltDragCore.WmszFlag(DragEdge.Center, DragEdgeY.Center), Native.WMSZ_BOTTOMRIGHT);

        TestHoldDragConfig();
        TestHoldDragSnapGap();
        TestHoldDragWheelResize();
        TestResizeEdges();
        TestHoldDragRules();
        TestHoldDragLive();
        TestHoldDragSync();
        TestTriggerHold();
        TestHoldDragPause();
        TestHoldDragRefreshThrottle();
    }

    // ---------------- 配置：默认值 / 往返 / 收敛 ----------------

    private static void TestHoldDragConfig()
    {
        var cfg = AppConfig.Parse("");
        CheckEqual("按住拖拽：默认触发键是 Enter", cfg.TriggerKey, "K:0x0D");
        Check("按住拖拽：回车显示成 Enter",
            KeysUtil.DisplayName("K:0x0D").Contains("Enter", StringComparison.OrdinalIgnoreCase),
            KeysUtil.DisplayName("K:0x0D"));
        Check("按住拖拽：触发键的虚拟键码认得出来", KeysUtil.ToVirtualKey("K:0x0D") == 13);
        CheckEqual("按住拖拽：默认左键拖动窗口", cfg.ActionLeft, Actions.Move);
        CheckEqual("按住拖拽：默认右键改大小", cfg.ActionRight, Actions.Resize);
        CheckEqual("按住拖拽：默认中键也改大小", cfg.ActionMiddle, Actions.Resize);
        CheckEqual("按住拖拽：默认侧键什么都不做", cfg.ActionX1 + "/" + cfg.ActionX2, Actions.Nothing + "/" + Actions.Nothing);
        Check("按住拖拽：默认贴到窗口内侧（AltDrag.ini 的 AutoSnap=3）", cfg.AutoSnap == 3);
        Check("按住拖拽：默认吸附距离 20（AltDrag 的 SnapThreshold）", cfg.SnapThreshold == 20);
        Check("按住拖拽：默认开 Aero 贴边", cfg.AeroSnap);
        Check("按住拖拽：默认拖到别的屏就最大化（AutoRemaximize=1）", cfg.AutoRemaximize == 1);
        Check("按住拖拽：默认不抢焦点", !cfg.AutoFocus);
        Check("按住拖拽：出厂抽帧跟 AltDrag.ini 一样（移动 2、缩放 5）",
            cfg.MoveRate == AppConfig.DefaultMoveRate && cfg.ResizeRate == AppConfig.DefaultResizeRate,
            cfg.MoveRate + "/" + cfg.ResizeRate);
        Check("按住拖拽：默认不吞触发键（回车该打还是打）", !cfg.SwallowTrigger);

        // ---- 往返：界面改的每一项都得原样存回来 ----
        cfg.TriggerKey = "K:0x20";
        cfg.ActionLeft = Actions.Resize;
        cfg.ActionMiddle = Actions.Center;
        cfg.ActionRight = Actions.Move;
        cfg.ActionX1 = Actions.AlwaysOnTop;
        cfg.ActionX2 = Actions.Close;
        cfg.AeroSnap = false;
        cfg.AutoSnap = 2;
        cfg.SnapThreshold = 33;
        cfg.AutoRemaximize = 2;
        cfg.AutoFocus = true;
        cfg.MoveRate = 3;
        cfg.ResizeRate = 4;
        cfg.ProcessBlacklist = "wps.exe\ncode.exe";
        cfg.WindowBlacklist = "*|FooWnd";
        // v1.7.0：吞键重新变成用户可选项 —— 存进去什么读出来就是什么。
        cfg.SwallowTrigger = true;
        var back = AppConfig.Parse(cfg.Serialize());
        CheckEqual("按住拖拽：往返保住触发键", back.TriggerKey, "K:0x20");
        Check("按住拖拽：往返保住吞键开关（v1.7.0 起是用户可选项，不再收敛成关）", back.SwallowTrigger);
        CheckEqual("按住拖拽：往返保住五个鼠标动作",
            back.ActionLeft + "/" + back.ActionMiddle + "/" + back.ActionRight + "/" + back.ActionX1 + "/" + back.ActionX2,
            "Resize/Center/Move/AlwaysOnTop/Close");
        Check("按住拖拽：往返保住贴边设置", !back.AeroSnap && back.AutoSnap == 2 && back.SnapThreshold == 33);
        Check("按住拖拽：往返保住多显示器与焦点设置", back.AutoRemaximize == 2 && back.AutoFocus);
        Check("按住拖拽：往返保住抽帧倍数", back.MoveRate == 3 && back.ResizeRate == 4);
        Check("按住拖拽：往返保住程序例外", back.ProcessBlacklist == "wps.exe\ncode.exe", back.ProcessBlacklist);
        CheckEqual("按住拖拽：往返保住窗口例外", back.WindowBlacklist, "*|FooWnd");

        // ---- 越界值收敛 ----
        var wild = AppConfig.Parse("{\"AutoSnap\":9,\"SnapThreshold\":-50,\"AutoRemaximize\":7,\"MoveRate\":0,\"ResizeRate\":99,\"ActionLeft\":\"炸\",\"TriggerKey\":\"\"}");
        Check("按住拖拽：AutoSnap 9 收到 3", wild.AutoSnap == 3, wild.AutoSnap.ToString());
        Check("按住拖拽：吸附距离负数收到 0", wild.SnapThreshold == 0, wild.SnapThreshold.ToString());
        Check("按住拖拽：AutoRemaximize 7 收到 2", wild.AutoRemaximize == 2, wild.AutoRemaximize.ToString());
        Check("按住拖拽：抽帧 0 收到 1", wild.MoveRate == 1 && wild.ResizeRate == 8, wild.MoveRate + "/" + wild.ResizeRate);
        CheckEqual("按住拖拽：认不出的动作落到 Nothing", wild.ActionLeft, Actions.Nothing);
        CheckEqual("按住拖拽：空触发键回到 Enter", wild.TriggerKey, "K:0x0D");
        Check("按住拖拽：坏 JSON 也回默认值", AppConfig.Parse("{ 不是 json").AutoSnap == 3);

        // ---- 动作表：AltDrag 的八个动作 ----
        Check("按住拖拽：动作表就是 AltDrag 那八个", Actions.All.Length == 8);
        Check("按住拖拽：动作编号从 1 开始（0 留给「没有动作」）",
            Actions.ToCode(Actions.Move) == 1 && Actions.ToCode(Actions.Nothing) == 8);
        Check("按住拖拽：动作名大小写不敏感", Actions.ToCode("move") == Actions.ToCode(Actions.Move));

        // ---- 旧引擎必须彻底不在：留着就等于队列还在 ----
        var asm = typeof(SelfTest).Assembly;
        Check("按住拖拽：旧的工作线程队列已经删掉",
            asm.GetType("InputPlus.Modules.HoldDrag.DragWorker") == null
            && asm.GetType("InputPlus.Modules.HoldDrag.DragEngine") == null);
        Check("按住拖拽：旧的协调器已经删掉", asm.GetType("InputPlus.Modules.HoldDrag.Coordinator") == null);
        Check("按住拖拽：引擎直接挂在钩子上（IInputSink）",
            typeof(IInputSink).IsAssignableFrom(typeof(AltDragSink)));
        Check("按住拖拽：抽帧补帧定时器还在（hooks.c 的 MOVE_TIMER）",
            typeof(AltDragSink).GetMethod("StartMoveTimer", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic) != null);
        Check("按住拖拽：单键捕获窗在（Enter 也能选）",
            typeof(UI.Windows.TriggerKeyWindow).GetMethod("OnPreviewKeyDown", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly) != null);

        /* ======================================================================
         * 拖动半透明（AltSnap [General] MoveTrans / hooks.c:632-666）
         *
         * 两层，一个真窗口都不需要：
         *   · 配置层：出厂 255 = 关闭、往返、越界收敛；
         *   · 判据层：DragOpacity.Decide 的 8 条 + PlanRestore 的 4 条 + 账本行的格式/解析。
         *
         * 为什么"纯函数层"和"接线层"要分开验（接线那几条在 TestHoldDragSync 里）：
         * 这条链路上"少做"(不动窗口)和"做坏"(动了别人的 layered 位) 是两个完全不同的现场，
         * 而它们的分界就在 Decide 的返回值上 —— 纯函数钉不牢，接线层红了也不知道是谁的锅。
         * ==================================================================== */

        // ---- 配置：出厂值 = 关闭，且"没配过"必须等于"没这个功能" ----
        var opa = AppConfig.Parse("");
        Check("拖动半透明：出厂是 255 = 关闭（hooks.c:322）", opa.MoveTrans == AppConfig.DefaultMoveTrans,
            opa.MoveTrans.ToString());
        CheckEqual("拖动半透明：出厂值常量就是 255", AppConfig.DefaultMoveTrans, 255);
        opa.MoveTrans = 180;
        CheckEqual("拖动半透明：往返保住 180", AppConfig.Parse(opa.Serialize()).MoveTrans, 180);
        CheckEqual("拖动半透明：300 钳到 255（UCHAR 上界）",
            AppConfig.Parse("{\"MoveTrans\":300}").MoveTrans, 255);
        CheckEqual("拖动半透明：-5 钳到 0", AppConfig.Parse("{\"MoveTrans\":-5}").MoveTrans, 0);
        CheckEqual("拖动半透明：1 原样保留（最小有效值）",
            AppConfig.Parse("{\"MoveTrans\":1}").MoveTrans, 1);
        CheckEqual("拖动半透明：254 原样保留（最大有效值）",
            AppConfig.Parse("{\"MoveTrans\":254}").MoveTrans, 254);

        // ---- Decide 判据 1/2（0 与 255 都是关；没分层 = 我们自己加位）----
        Check("拖动半透明：moveTrans=255 不动窗口（出厂值零行为变化）",
            !DragOpacity.Decide(255, 0, false, 0u, 0).Apply);
        Check("拖动半透明：moveTrans=0 也不动窗口（0 与 255 都是关，hooks.c:636）",
            !DragOpacity.Decide(0, 0, false, 0u, 0).Apply);
        var minOn = DragOpacity.Decide(1, 0, false, 0u, 0);
        Check("拖动半透明：moveTrans=1 是有效值 → 动，本来不透明、原始 alpha 记 255",
            minOn.Apply && !minOn.WasLayered && minOn.AlphaBefore == 255 && minOn.Target == 1,
            "apply=" + minOn.Apply + " layered=" + minOn.WasLayered + " before=" + minOn.AlphaBefore);
        var maxOn = DragOpacity.Decide(254, 0, false, 0u, 0);
        Check("拖动半透明：moveTrans=254 是有效值 → 动，原始 alpha 仍记 255",
            maxOn.Apply && maxOn.AlphaBefore == 255 && maxOn.Target == 254,
            "apply=" + maxOn.Apply + " before=" + maxOn.AlphaBefore);

        // ---- Decide 判据 5：本来就是分层窗口 → 原始 alpha 必须原样记回来 ----
        var layered255 = DragOpacity.Decide(180, Native.WS_EX_LAYERED, true, Native.LWA_ALPHA, 255);
        Check("拖动半透明：本来分层的窗口 → 动，WasLayered=true，原始 alpha 255",
            layered255.Apply && layered255.WasLayered && layered255.AlphaBefore == 255,
            "apply=" + layered255.Apply + " layered=" + layered255.WasLayered + " before=" + layered255.AlphaBefore);
        var layered140 = DragOpacity.Decide(180, Native.WS_EX_LAYERED, true, Native.LWA_ALPHA, 140);
        Check("拖动半透明：原有半透明 140 要原样记回来（不许当成 255）",
            layered140.Apply && layered140.WasLayered && layered140.AlphaBefore == 140,
            layered140.AlphaBefore.ToString());

        // ---- Decide 判据 3（本次最要紧的一条）：ULW 类窗口探不出来 → 不许碰 ----
        Check("拖动半透明：探不出 layered 属性的窗口一律不动（WPF AllowsTransparency / 自家 OSD）",
            !DragOpacity.Decide(180, Native.WS_EX_LAYERED, false, 0u, 0).Apply);
        // ---- 判据 4：颜色键窗口不许碰（给 LWA_ALPHA 会把颜色键撤掉）----
        Check("拖动半透明：带 LWA_COLORKEY 的窗口一律不动（不然毛边会突然回来）",
            !DragOpacity.Decide(180, Native.WS_EX_LAYERED, true, Native.LWA_COLORKEY | Native.LWA_ALPHA, 255).Apply);
        // 判据 3 之后那条护栏（实测撞到过的一条）：分层窗口探得出属性、但 flags 里
        // 既没有 LWA_ALPHA 也没有 LWA_COLORKEY（alpha 读数不作数）→ 也不碰。
        // 实测：只打 WS_EX_LAYERED、没设过属性的窗口，GetLayeredWindowAttributes 会
        // **成功**并回填 flags=0 / alpha=0。这种窗口不知道原 alpha，唯一能"还原"的动作
        // （摘位）会破坏它的分层属性 —— 又是上游 bug ① 的形态，换个入口而已。
        var unsetFlags = DragOpacity.Decide(180, Native.WS_EX_LAYERED, true, 0u, 0);
        Check("拖动半透明：探得出但 flags 里没有 LWA_ALPHA → 也不许碰（不知原值就没法原样还回去）",
            !unsetFlags.Apply, "apply=" + unsetFlags.Apply + " before=" + unsetFlags.AlphaBefore);

        // ---- PlanRestore 四条 ----
        Check("拖动半透明：本来不是分层的 → 摘掉我们自己加的 WS_EX_LAYERED",
            DragOpacity.PlanRestore(new OpacityDecision(true, false, 255, 180)) == RestoreAction.StripLayered);
        Check("拖动半透明：本来分层但不透明（255）→ 也是摘位（视觉完全一致，省掉分层渲染路径）",
            DragOpacity.PlanRestore(new OpacityDecision(true, true, 255, 180)) == RestoreAction.StripLayered);
        var plan140 = new OpacityDecision(true, true, 140, 180);
        Check("拖动半透明：原本 140 → 只把 alpha 写回 140，不动 layered 位",
            DragOpacity.PlanRestore(plan140) == RestoreAction.SetAlpha && plan140.AlphaBefore == 140);
        Check("拖动半透明：原本 1（最小非零）→ 也是写回 1，不许当成 0 或 255",
            DragOpacity.PlanRestore(new OpacityDecision(true, true, 1, 180)) == RestoreAction.SetAlpha);
        Check("拖动半透明：Decide 判了「不动」时计划就是什么都不做（防误用）",
            DragOpacity.PlanRestore(new OpacityDecision(false, true, 140, 180)) == RestoreAction.None);

        // ---- 账本行格式（纯函数）：一行一窗口，pid 与 layered 都在里面 ----
        CheckEqual("拖动半透明：账本行格式 0x{hwnd:X}:{pid}:{layered}:{alpha}",
            DragOpacityLedger.FormatLine((nint)0x1A2B, 4242u, true, 140), "0x1A2B:4242:1:140");
        bool parsedLine = DragOpacityLedger.TryParseLine("0x1A2B:4242:1:140",
            out nint pHwnd, out uint pPid, out bool pLayered, out byte pAlpha);
        Check("拖动半透明：账本行能原样解析回来",
            parsedLine && pHwnd == (nint)0x1A2B && pPid == 4242u && pLayered && pAlpha == 140,
            parsedLine ? ("0x" + ((long)pHwnd).ToString("X") + ":" + pPid + ":" + pLayered + ":" + pAlpha) : "解析失败");
        Check("拖动半透明：坏账本行一律解析失败、绝不抛",
            !DragOpacityLedger.TryParseLine("这不是账本", out _, out _, out _, out _)
            && !DragOpacityLedger.TryParseLine("0xZZ:1:0:255", out _, out _, out _, out _)
            && !DragOpacityLedger.TryParseLine("0x10:1:2:255", out _, out _, out _, out _)
            && !DragOpacityLedger.TryParseLine("0x10:1:0:999", out _, out _, out _, out _)
            && !DragOpacityLedger.TryParseLine("0x0:1:0:255", out _, out _, out _, out _));

        /* ---- 账本删除粒度（碰盘）：还原成功只删自己那一行 ----
         *
         * 为什么这两条必须单独钉：`Restore` 以前删整份文件。某次还原失败（Warn 已记、文件留着）
         * 之后用户又拖了另一个窗口并成功还原，那次删整份就顺手把"还没救成"那行的线索销毁了 ——
         * 而那个窗口此刻还是半透明的，下次 `--reset-opacity` 也再找不到它。
         * 分界就在"删一行 vs 删整份"上，靠人眼 review 很容易漏（两行代码长得一样）。
         *
         * 这一段会动数据目录里的 drag-opacity.ledger：先备份、finally 原样写回，
         * 免得在非隔离的数据目录里跑时把用户真正需要的账（一次崩溃留下的）删掉。 */
        string ledgerPath = DragOpacityLedger.LedgerPath;
        string? ledgerBackup = System.IO.File.Exists(ledgerPath) ? System.IO.File.ReadAllText(ledgerPath) : null;
        try
        {
            DragOpacityLedger.Delete();
            DragOpacityLedger.Write((nint)0x1A2B, false, 255);
            DragOpacityLedger.Write((nint)0x3C4D, true, 140);
            DragOpacityLedger.DeleteRow((nint)0x1A2B);
            string[] rows = System.IO.File.Exists(ledgerPath)
                ? System.IO.File.ReadAllLines(ledgerPath)
                : Array.Empty<string>();
            bool onlyOther = rows.Length == 1
                && DragOpacityLedger.TryParseLine(rows[0], out nint remainHwnd, out _, out bool remainLayered, out byte remainAlpha)
                && remainHwnd == (nint)0x3C4D && remainLayered && remainAlpha == 140;
            Check("拖动半透明：只删自己那一行 → 文件还在，另一笔账原样留着",
                onlyOther, "行数=" + rows.Length + (rows.Length > 0 ? " 首行=" + rows[0] : "（文件不存在）"));

            DragOpacityLedger.DeleteRow((nint)0x3C4D);
            Check("拖动半透明：删到没有别的账 → 文件跟着消失（不留空壳让下次启动空跑）",
                !System.IO.File.Exists(ledgerPath));
        }
        finally
        {
            // 备份原样写回：本来有就还回去，本来没有就保证不留（见上面为什么必须备份）。
            try
            {
                if (ledgerBackup != null)
                {
                    System.IO.File.WriteAllText(ledgerPath, ledgerBackup);
                }
                else
                {
                    DragOpacityLedger.Delete();
                }
            }
            catch (Exception ex)
            {
                Check("拖动半透明：账本备份写回失败（真实数据目录里可能少了一笔待救的账）", false, ex.Message);
            }
        }
    }

    // ---------------- SnapGap：吸附后留缝（altsnap.c:24 / :81） ----------------

    /// <summary>
    /// SnapGap 的三层判据：纯函数（外扩/内缩互逆）、出厂值零行为变化、以及
    /// 「已吸附」容忍度跟着 gap 走这条接线判据。
    ///
    /// 第三层单独存在的理由：前两层都绿、第三层漏掉的话，表现是「能留缝了，但吸过的窗口
    /// 起手没有死区」—— 一半好一半坏，靠手感验收基本发现不了，只有断言能钉住。
    /// </summary>
    private static void TestHoldDragSnapGap()
    {
        // ---- 1. 外扩 / 内缩：五条边界 ----
        int x = 100, y = 100, w = 800, h = 600;
        SnapGap.Expand(0, ref x, ref y, ref w, ref h);
        Check("SnapGap：gap=0 原样返回（出厂值必须零行为变化）",
            x == 100 && y == 100 && w == 800 && h == 600, $"{x},{y} {w}x{h}");

        SnapGap.Expand(10, ref x, ref y, ref w, ref h);
        Check("SnapGap：gap=10 四边各外扩 10",
            x == 90 && y == 90 && w == 820 && h == 620, $"{x},{y} {w}x{h}");

        // 核心：外扩再内缩必须回到原值 —— 这套做法（撑开→吸附→缩回）的全部正确性在这里。
        SnapGap.Shrink(10, ref x, ref y, ref w, ref h);
        Check("SnapGap：gap=10 外扩再内缩回到原值（严格互逆）",
            x == 100 && y == 100 && w == 800 && h == 600, $"{x},{y} {w}x{h}");

        x = 100; y = 100; w = 800; h = 600;
        SnapGap.Expand(-128, ref x, ref y, ref w, ref h);
        Check("SnapGap：gap=-128（下边界）四边内缩 128",
            x == 228 && y == 228 && w == 544 && h == 344, $"{x},{y} {w}x{h}");

        x = 100; y = 100; w = 800; h = 600;
        SnapGap.Expand(127, ref x, ref y, ref w, ref h);
        Check("SnapGap：gap=127（上边界）允许算出负坐标",
            x == -27 && y == -27 && w == 1054 && h == 854, $"{x},{y} {w}x{h}");

        // ---- 2. 等价性：撑开→吸附→缩回 必须等于「吸完按边补 gap」----
        // 左吸：SnapEngine 命中后会把 posx 设成显示器左边（绝对坐标），这里直接模拟那一步。
        int gx = 100, gy = 100, gw = 800, gh = 600;
        const int MonLeft = 0;
        const int MonRight = 1920;
        SnapGap.Expand(20, ref gx, ref gy, ref gw, ref gh);
        gx = MonLeft;                       // ← SnapEngine.Move 命中左边时做的事
        SnapGap.Shrink(20, ref gx, ref gy, ref gw, ref gh);
        Check("SnapGap：gap=20 贴左边 → 左边缘落在 20（离屏幕边 20px）",
            gx == 20 && gw == 800, $"x={gx} w={gw}");

        gx = 100; gw = 800;
        SnapGap.Expand(20, ref gx, ref gy, ref gw, ref gh);
        gx = MonRight - gw;                 // ← 命中右边时做的事（显示右边减宽）
        SnapGap.Shrink(20, ref gx, ref gy, ref gw, ref gh);
        Check("SnapGap：gap=20 贴右边 → 右边缘落在 1900（离屏幕边 20px）",
            gx == 1100 && gx + gw == 1900, $"x={gx} right={gx + gw}");

        gx = 100; gw = 800;
        SnapGap.Expand(-20, ref gx, ref gy, ref gw, ref gh);
        gx = MonLeft;
        SnapGap.Shrink(-20, ref gx, ref gy, ref gw, ref gh);
        Check("SnapGap：gap=-20 贴左边 → 左边缘落在 -20（溢出屏幕）",
            gx == -20 && gw == 800, $"x={gx} w={gw}");

        gx = 100; gw = 800;
        SnapGap.Expand(-20, ref gx, ref gy, ref gw, ref gh);
        gx = MonRight - gw;
        SnapGap.Shrink(-20, ref gx, ref gy, ref gw, ref gh);
        Check("SnapGap：gap=-20 贴右边 → 右边缘落在 1940（溢出屏幕）",
            gx == 1140 && gx + gw == 1940, $"x={gx} right={gx + gw}");

        // ---- 3. 出厂值零行为变化：走真 SnapEngine，加不加 gap=0 的包装必须逐像素相同 ----
        // snap=1 只用显示器矩形 + 任务栏，两份调用的快照键（snap, dragged）一致，
        // 读到的是同一份缓存快照，所以这个比较是确定的、不依赖枚举顺序。
        int r1x = 3, r1y = 120;
        SnapEngine.Move(1, 20, IntPtr.Zero, ref r1x, ref r1y, 800, 600);
        int r2x = 3, r2y = 120, r2w = 800, r2h = 600;
        const int Gap0 = 0;
        SnapGap.Expand(Gap0, ref r2x, ref r2y, ref r2w, ref r2h);
        SnapEngine.Move(1, 20, IntPtr.Zero, ref r2x, ref r2y, 800, 600);
        SnapGap.Shrink(Gap0, ref r2x, ref r2y, ref r2w, ref r2h);
        Check("SnapGap：gap=0 走真 SnapEngine 与不包 SnapGap 逐像素一致",
            r1x == r2x && r1y == r2y && r2w == 800 && r2h == 600,
            $"直接={r1x},{r1y} 包装={r2x},{r2y} {r2w}x{r2h}");

        // ---- 4. 配置：出厂值 / 往返 / 上下界钳制 ----
        var cfg = AppConfig.Parse("");
        Check("SnapGap：出厂值是 0（altsnap.c:81）", cfg.SnapGap == 0, cfg.SnapGap.ToString());
        cfg.SnapGap = 17;
        Check("SnapGap：往返保住数值（含正负号）", AppConfig.Parse(cfg.Serialize()).SnapGap == 17,
            AppConfig.Parse(cfg.Serialize()).SnapGap.ToString());
        cfg.SnapGap = -40;
        Check("SnapGap：往返保住负值", AppConfig.Parse(cfg.Serialize()).SnapGap == -40);
        Check("SnapGap：200 钳到 127（char 上界）", AppConfig.Parse("{\"SnapGap\":200}").SnapGap == 127);
        Check("SnapGap：-300 钳到 -128（char 下界）", AppConfig.Parse("{\"SnapGap\":-300}").SnapGap == -128);
        Check("SnapGap：127 原样保留（边界不越界）", AppConfig.Parse("{\"SnapGap\":127}").SnapGap == 127);
        Check("SnapGap：-128 原样保留（边界不越界）", AppConfig.Parse("{\"SnapGap\":-128}").SnapGap == -128);

        // ---- 5. 接线：已吸附容忍度必须跟着 gap 走 ----
        Check("SnapGap：容忍度 = 2 + |gap|", SnapGap.TouchTolerance(0) == 2 && SnapGap.TouchTolerance(10) == 12,
            $"{SnapGap.TouchTolerance(0)}/{SnapGap.TouchTolerance(10)}");
        Check("SnapGap：容忍度对负 gap 取绝对值", SnapGap.TouchTolerance(-30) == 32,
            SnapGap.TouchTolerance(-30).ToString());

        TestSnapGapAlreadySnapped();
    }

    /// <summary>
    /// 「已吸附」判定必须认识 SnapGap：窗口离工作区左边正好 10px、SnapGap=10 时，
    /// DragThreshold==1 的窗口仍然要走 DRAG_WAIT。改之前这一步是 false。
    /// </summary>
    private static void TestSnapGapAlreadySnapped()
    {
        using var screenGate = ScreenGate.Take();
        Native.RECT work = Native.GetMonitorInfoAt(new Native.POINT(0, 0)).rcWork;
        if (work.Width < 200 || work.Height < 200)
        {
            Check("SnapGap：工作区太小，跳过已吸附判定", true, work.ToString());
            return;
        }

        // 造一个「离工作区左边正好 10px、高度占满大半屏但上下不贴边」的窗口。
        //
        // 上下各让开 20px 是必须的：IsAnySnapped 只要有一条边贴着、另一轴够长就算「已吸附」，
        // 让窗口贴住顶边的话，tol=2 时靠 touchT 也会返回 true，这条用例就永远测不到左边那一条
        //（第一版就是这么红的）。这里要的是「左 10px、右 10px、上下 20px，四条边都不在 2px 内，
        // 但都在 12px 内」——这样 gap=0 必 false、gap=10 必 true，判据才只落在容差上。
        int x = work.Left + 10;
        int y = work.Top + 20;
        int w = work.Width - 20;
        int h = work.Height - 40;

        // 建在自检线程上、也在自检线程上 SetWindowPos：全程没有跨线程同步消息，
        // 所以不需要消息泵线程（TestHoldDragLive 那个泵是给跨线程 MoveWindow 用的）。
        nint hwnd = Native.CreateWindowExW(0u, "STATIC", "inputplus-snapgap-selftest", 0x80000000u /*WS_POPUP*/,
            x, y, w, h, IntPtr.Zero, IntPtr.Zero, Native.GetModuleHandleW(null), IntPtr.Zero);
        if (hwnd == IntPtr.Zero)
        {
            Check("SnapGap：已吸附判定用的窗口建不出来（跳过）", true, "CreateWindowEx 返回 0");
            return;
        }

        using var sink = new AltDragSink(() => null);
        try
        {
            Native.SetWindowPos(hwnd, IntPtr.Zero, x, y, w, h, 0x0014u /*NOZORDER|NOACTIVATE*/);
            Native.RECT got;
            if (!Native.GetWindowRect(hwnd, out got))
            {
                Check("SnapGap：已吸附判定拿不到窗口矩形（跳过）", true, "GetWindowRect 失败");
                return;
            }

            var cfg = AppConfig.Parse("");
            cfg.DragThreshold = 1;
            cfg.SnapGap = 0;
            bool wait0 = sink.ShouldDragWaitForTest(cfg, Actions.ToCode(Actions.Move), hwnd);
            cfg.SnapGap = 10;
            bool wait10 = sink.ShouldDragWaitForTest(cfg, Actions.ToCode(Actions.Move), hwnd);

            Check("SnapGap：离边 10px、gap=0 时不算已吸附（不起手死区）", !wait0);
            Check("SnapGap：离边 10px、gap=10 时算已吸附（起手有死区）→ 容差跟着 gap 走", wait10,
                $"rect={got} work={work}");
        }
        finally
        {
            Native.DestroyWindow(hwnd);
        }
    }

    // ---------------- WheelResize：拖动中滚轮缩放（hooks.c:3649-3732） ----------------

    /// <summary>
    /// 滚轮缩放的三层判据：
    ///   1. 纯函数（<see cref="WheelResize.Step"/> / <see cref="WheelResize.DeltaOf"/> /
    ///      <see cref="WheelResize.Apply"/>）—— 步长、方向、交替边、最小尺寸钳制；
    ///   2. 配置（出厂开、往返、上下界）；
    ///   3. 接线 —— **没起拖时滚轮必须原样放行**，起拖后三个前置判断各有一条断言。
    ///
    /// 第 3 层里"没起拖时放行"是最要紧的一条：滚轮吞错了没有第二次机会，
    /// 用户正常滚页面会全部失效，比"滚轮缩放没反应"严重一个数量级。
    /// </summary>
    private static void TestHoldDragWheelResize()
    {
        // ---- 1. Step：比例档、绝对下限 T、边界取整 ----
        CheckEqual("WheelResize：Step 800/16 = 50", WheelResize.Step(800, 16, 20, true, false), 50);
        CheckEqual("WheelResize：Step 小窗口吃掉 T=11（100/16=6 < 11）",
            WheelResize.Step(100, 16, 20, true, false), 11);
        // 边界：176/16 正好 11，不许因为"多半格"之类的取整变成 12。
        CheckEqual("WheelResize：Step 176/16 正好等于 T，必须是 11 不是 12",
            WheelResize.Step(176, 16, 20, true, false), 11);
        CheckEqual("WheelResize：Step Shift 细调 800/64 = 12（T 退化成 1）",
            WheelResize.Step(800, 64, 20, true, true), 12);
        CheckEqual("WheelResize：Step 关吸附时 T=1，比例档仍优先",
            WheelResize.Step(800, 16, 20, false, false), 50);
        CheckEqual("WheelResize：Step 极小尺寸至少动 1px",
            WheelResize.Step(3, 255, 0, false, true), 1);

        // ---- 2. DeltaOf：高位字、有符号 ----
        CheckEqual("WheelResize：DeltaOf 上滚一格 = +120", WheelResize.DeltaOf(0x00780000u), 120);
        CheckEqual("WheelResize：DeltaOf 下滚一格 = -120（按有符号 short 解释）",
            WheelResize.DeltaOf(0xFF880000u), -120);
        CheckEqual("WheelResize：DeltaOf 空位移 = 0", WheelResize.DeltaOf(0u), 0);

        // ---- 3. Apply：方向、交替边、最小尺寸不许把窗口推走 ----
        static string FmtRc(Native.RECT r) => r.Left + "," + r.Top + " " + r.Width + "x" + r.Height;

        var rc = new Native.RECT(100, 100, 900, 700);   // 800x600
        var edgeX = DragEdge.Left;
        var edgeY = DragEdgeY.Top;
        WheelResize.Apply(120, 50, 40, 1, 1, 10000, 10000, ref rc, ref edgeX, ref edgeY);
        Check("WheelResize：放大只动右边和下边（左边/上边不动）",
            rc.Left == 100 && rc.Top == 100 && rc.Right == 950 && rc.Bottom == 740, FmtRc(rc));
        Check("WheelResize：动过的边翻到对面（左→右、上→下）",
            edgeX == DragEdge.Right && edgeY == DragEdgeY.Bottom, edgeX + "/" + edgeY);

        WheelResize.Apply(120, 50, 40, 1, 1, 10000, 10000, ref rc, ref edgeX, ref edgeY);
        Check("WheelResize：再来一格改对面那条边（交替，窗口原地长大）",
            rc.Left == 50 && rc.Top == 60 && rc.Right == 950 && rc.Bottom == 740, FmtRc(rc));
        Check("WheelResize：交替之后边翻回来",
            edgeX == DragEdge.Left && edgeY == DragEdgeY.Top, edgeX + "/" + edgeY);

        WheelResize.Apply(-120, 50, 40, 1, 1, 10000, 10000, ref rc, ref edgeX, ref edgeY);
        Check("WheelResize：向下滚是缩小（方向由 delta 符号一次定）",
            rc.Left == 50 && rc.Top == 60 && rc.Right == 900 && rc.Bottom == 700, FmtRc(rc));
        Check("WheelResize：缩小之后边又翻过去",
            edgeX == DragEdge.Right && edgeY == DragEdgeY.Bottom, edgeX + "/" + edgeY);

        // 缩到最小尺寸：宽度被钳住时**右边不许动**（否则窗口会整块往左漂）。
        var minRc = new Native.RECT(100, 100, 900, 700);
        var minEx = DragEdge.Left;
        var minEy = DragEdgeY.Top;
        WheelResize.Apply(-120, 50, 40, 800, 600, 10000, 10000, ref minRc, ref minEx, ref minEy);
        Check("WheelResize：已经是最小尺寸再缩小 → 尺寸不变、右边/下边不动",
            minRc.Left == 100 && minRc.Top == 100 && minRc.Right == 900 && minRc.Bottom == 700,
            FmtRc(minRc));

        // 居中模式（两边一起动）：这里只钉"两轴都参与、且边不变"，
        // 因为上游 AC_ZOOM2 的居中分支本来就要求两边同时长。
        var cenRc = new Native.RECT(100, 100, 900, 700);
        var cenEx = DragEdge.Center;
        var cenEy = DragEdgeY.Center;
        WheelResize.Apply(120, 50, 40, 1, 1, 10000, 10000, ref cenRc, ref cenEx, ref cenEy);
        Check("WheelResize：居中模式两边一起长（左-50/右+50、上-40/下+40）",
            cenRc.Left == 50 && cenRc.Top == 60 && cenRc.Right == 950 && cenRc.Bottom == 740, FmtRc(cenRc));
        Check("WheelResize：居中模式不改边的状态",
            cenEx == DragEdge.Center && cenEy == DragEdgeY.Center, cenEx + "/" + cenEy);

        // ---- 3b. SnapThresholdFor：「这一格单边增量 − 1」封顶 SnapThreshold（hooks.c:3712-3719）----
        CheckEqual("WheelResize：SnapThresholdFor(50,20) 封顶到 SnapThreshold=20",
            WheelResize.SnapThresholdFor(50, 20), 20);
        CheckEqual("WheelResize：SnapThresholdFor(1,20) = 0（Shift 细调 step=1 不吸）",
            WheelResize.SnapThresholdFor(1, 20), 0);
        CheckEqual("WheelResize：SnapThresholdFor 未封顶时就是 step-1（11 → 10）",
            WheelResize.SnapThresholdFor(11, 20), 10);
        CheckEqual("WheelResize：SnapThresholdFor 边界（step-1 正好 20 → 20，不是 21）",
            WheelResize.SnapThresholdFor(21, 20), 20);
        CheckEqual("WheelResize：SnapThresholdFor(50,0) = 0（SnapThreshold=0 时永不吸）",
            WheelResize.SnapThresholdFor(50, 0), 0);

        /* 阈值 0（= SnapThresholdFor(1,20) 的结果）时 SnapEngine 当场返回：
         * 矩形一个像素都不改。这是"Shift 细调不被吸走"在下游那一端的判据。 */
        var thZero = new Native.RECT(100, 100, 500, 400);
        int tzX = thZero.Left, tzY = thZero.Top, tzW = thZero.Width, tzH = thZero.Height;
        SnapEngine.Resize(3, WheelResize.SnapThresholdFor(1, 20), IntPtr.Zero,
            DragEdge.Right, DragEdgeY.Bottom, ref tzX, ref tzY, ref tzW, ref tzH);
        Check("WheelResize：阈值 0 时吸附一个像素都不改（Shift 细调不被吸走）",
            tzX == 100 && tzY == 100 && tzW == 400 && tzH == 300,
            tzX + "," + tzY + " " + tzW + "x" + tzH);

        /* 吸附只碰「正在动的那条边」（hooks.c:1056-1281 四个分支都要求 resize 边匹配）。
         * Apply 翻过之后的 EdgeX 就是这一格动过的那条边（Left 支动 rc.Right 再翻成 Right），
         * 所以 EdgeX==Right 时 SnapEngine 只改 rc.Right，rc.Left 与高度一个像素都不动。
         * 目标取主屏的整屏矩形（SnapEngine.Collect 收的就是 Screen.AllScreens[].Bounds，snap=1 只有屏+任务栏）。 */
        System.Windows.Forms.Screen[] allScreens = System.Windows.Forms.Screen.AllScreens;
        System.Drawing.Rectangle pscr = allScreens[0].Bounds;
        var oneEdge = new Native.RECT(100, 100, pscr.Right - 5, 400);
        int oeX = oneEdge.Left, oeY = oneEdge.Top, oeW = oneEdge.Width, oeH = oneEdge.Height;
        SnapEngine.Resize(1, 20, IntPtr.Zero, DragEdge.Right, DragEdgeY.Center, ref oeX, ref oeY, ref oeW, ref oeH);
        Check("WheelResize：吸附只改正在动的那条边（EdgeX=Right → 只吸 rc.Right，rc.Left 不动）",
            oeX == 100 && oeX + oeW == pscr.Right,
            "x=" + oeX + " right=" + (oeX + oeW) + " w=" + oeW + " 屏右=" + pscr.Right);
        Check("WheelResize：吸附后 Width 仍等于 Right-Left（且高度没被碰）",
            oeW == pscr.Right - 100 && oeW == (oeX + oeW) - oeX && oeH == 300,
            "w=" + oeW + " h=" + oeH);

        // ---- 3c. ClampAfterSnap：先吸后钳（hooks.c:3722-3728）----
        /* 钉边：EdgeX==Left = 这一格动的是左边 → 钉住右边（rc.Left = rc.Right - w）。
         * 900x500 吸完撞上 maxW=600 / maxH=460 → 右边 1000 / 下边 600 不动，左边/上边被钳回去。 */
        var pinLeftRc = new Native.RECT(100, 100, 1000, 600);
        var pinBefore = new Native.RECT(100, 100, 640, 480);
        WheelResize.ClampAfterSnap(100, 100, 600, 460, ref pinLeftRc, DragEdge.Left, DragEdgeY.Top, pinBefore);
        Check("WheelResize：吸完撞 max 时钉住不动的那条边（EdgeX=Left → rc.Right 不动、rc.Left 被钳回去）",
            pinLeftRc.Right == 1000 && pinLeftRc.Left == 400 && pinLeftRc.Bottom == 600 && pinLeftRc.Top == 140,
            FmtRc(pinLeftRc));
        Check("WheelResize：钳完之后仍在最大尺寸内（宽 600 / 高 460，且宽 == Right-Left）",
            pinLeftRc.Width == 600 && pinLeftRc.Height == 460 && pinLeftRc.Width == pinLeftRc.Right - pinLeftRc.Left,
            FmtRc(pinLeftRc));

        // EdgeX==Right = 这一格动的是右边 → 钉左边（rc.Right = rc.Left + w）。
        var pinRightRc = new Native.RECT(100, 100, 1000, 600);
        WheelResize.ClampAfterSnap(100, 100, 600, 460, ref pinRightRc, DragEdge.Right, DragEdgeY.Bottom, pinBefore);
        Check("WheelResize：EdgeX=Right 时钉住左边（rc.Left 不动、rc.Right 被钳回去）",
            pinRightRc.Left == 100 && pinRightRc.Right == 700 && pinRightRc.Top == 100 && pinRightRc.Bottom == 560,
            FmtRc(pinRightRc));

        /* 居中轴的 runaway 回退（hooks.c:3725-3726）：Center 是"两边一起动"，
         * 吸附只挪一条边 = 整块窗口被拽走 → 这一轴退回到吸附前那份矩形。 */
        var cenSnapRc = new Native.RECT(150, 180, 650, 480);
        var cenSnapBefore = new Native.RECT(200, 200, 600, 500);
        WheelResize.ClampAfterSnap(10, 10, 10000, 10000, ref cenSnapRc, DragEdge.Center, DragEdgeY.Center, cenSnapBefore);
        Check("WheelResize：居中轴（Center）吸附后整轴回退到吸附前（runaway 回退）",
            cenSnapRc.Left == 200 && cenSnapRc.Right == 600 && cenSnapRc.Top == 200 && cenSnapRc.Bottom == 500,
            FmtRc(cenSnapRc));

        // 一字不改：没撞 min/max、没有 Center 轴时，ClampAfterSnap 什么都不该动。
        var keepRc = new Native.RECT(120, 130, 520, 430);
        var keepBefore = new Native.RECT(120, 130, 520, 430);
        WheelResize.ClampAfterSnap(100, 100, 4000, 4000, ref keepRc, DragEdge.Right, DragEdgeY.Bottom, keepBefore);
        Check("WheelResize：没撞 min/max 时 ClampAfterSnap 一个像素都不改",
            keepRc.Left == 120 && keepRc.Top == 130 && keepRc.Right == 520 && keepRc.Bottom == 430, FmtRc(keepRc));

        // ---- 4. 配置 ----
        var cfg0 = AppConfig.Parse("");
        Check("WheelResize：出厂是开的", cfg0.WheelResize);
        CheckEqual("WheelResize：ZoomFrac 出厂 16", cfg0.ZoomFrac, 16);
        CheckEqual("WheelResize：ZoomFracShift 出厂 64", cfg0.ZoomFracShift, 64);
        cfg0.ZoomFrac = 12;
        cfg0.ZoomFracShift = 96;
        var back = AppConfig.Parse(cfg0.Serialize());
        Check("WheelResize：两个分母往返保住", back.ZoomFrac == 12 && back.ZoomFracShift == 96,
            back.ZoomFrac + "/" + back.ZoomFracShift);
        CheckEqual("WheelResize：ZoomFrac=1 钳到 2（上游 max(2,…)）",
            AppConfig.Parse("{\"ZoomFrac\":1}").ZoomFrac, 2);
        CheckEqual("WheelResize：ZoomFrac=999 钳到 255（UCHAR 上界）",
            AppConfig.Parse("{\"ZoomFrac\":999}").ZoomFrac, 255);

        TestHoldDragWheelResizeWiring();
    }

    /// <summary>
    /// 接线：三个前置判断逐个断言 + 真窗口上的一格滚轮。
    ///
    /// 用真窗口而不是打桩，是因为这里要验的正是"判断顺序在真实状态上成立"：
    /// 没起拖 / 关了开关 / 没有 <c>WS_THICKFRAME</c> 三条都必须原样放行滚轮。
    /// 三条各自单独断言（其余条件保持满足），任一条被删掉都会有一条红。
    /// </summary>
    private static void TestHoldDragWheelResizeWiring()
    {
        // 真窗口 + 真实几何：和其它三段真窗口用例排队（见 ScreenGate）。
        using var screenGate = ScreenGate.Take();
        nint hwnd = IntPtr.Zero;
        var ready = new ManualResetEventSlim(initialState: false);
        var pump = new Thread(() =>
        {
            // 0x00CF0000 = WS_OVERLAPPEDWINDOW：有 WS_THICKFRAME，能改大小。
            hwnd = Native.CreateWindowExW(0u, "STATIC", "inputplus-wheelresize-selftest", 0x00CF0000u,
                200, 200, 400, 300, IntPtr.Zero, IntPtr.Zero, Native.GetModuleHandleW(null), IntPtr.Zero);
            ready.Set();
            Native.MSG msg;
            while (Native.GetMessageW(out msg, IntPtr.Zero, 0u, 0u) > 0)
            {
                Native.DispatchMessageW(ref msg);
            }
        });
        pump.IsBackground = true;
        pump.Start();
        ready.Wait(3000);

        Func<Native.POINT?>? previousCursor = AltDragSink.CursorProbeForTest;
        Func<bool>? previousTrigger = AltDragSink.TriggerProbeForTest;
        Func<MouseButton, bool>? previousButton = AltDragSink.ButtonProbeForTest;
        AltDragSink.ButtonProbeForTest = _ => true;
        AltDragSink? sink = null;
        try
        {
            if (hwnd == IntPtr.Zero)
            {
                Check("WheelResize：自检窗口建不出来（跳过接线断言）", true, "CreateWindowEx 返回 0");
                return;
            }
            CoordSpace.SetScaleForTest(1.0);
            Native.SetWindowPos(hwnd, IntPtr.Zero, 200, 200, 400, 300, 0x0040u);
            Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0, 0x0011u);
            Thread.Sleep(80);

            /* 抓点按**实际矩形**算，不写死 (203,203)：CreateWindowEx 的坐标会受 DPI/窗口站影响，
             * 靶窗实际落在 (0,0) 时写死的点会跑到窗口正中间 —— 边就成了 Center/Bottom，
             * 几何断言全部对不上（第一版就是这么红的：0,0 400x300 → -25,-18 450x318）。 */
            Native.RECT start;
            Native.GetWindowRect(hwnd, out start);
            // 左上角内侧 3px：EdgeX=Left、EdgeY=Top，几何断言只该动右下两条边。
            int fx = start.Left + 3;
            int fy = start.Top + 3;
            for (int i = 0; i < 3 && Native.WindowFromPoint(new Native.POINT(fx, fy)) != hwnd; i++)
            {
                Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0, 0x0011u);
                Thread.Sleep(70);
            }
            nint at = Native.WindowFromPoint(new Native.POINT(fx, fy));
            if (at != hwnd)
            {
                Skip("WheelResize：抓点被外来窗口占用（环境闸门，不是产品断言）",
                    "at=" + Native.GetClassName(at) + "\"" + Native.GetWindowTitle(at) + "\"");
                Check("WheelResize：三次置顶后仍拿不回抓点（本轮接线结果不可信）", false,
                    "at=" + Native.GetClassName(at) + "\"" + Native.GetWindowTitle(at) + "\"");
                return;
            }

            var cfg = AppConfig.Parse("");
            cfg.TriggerKey = "K:0x0D";
            cfg.TriggerHoldMs = 0;
            cfg.SwallowTrigger = false;
            cfg.ActionLeft = Actions.Resize;
            cfg.AutoSnap = 3;
            cfg.SnapThreshold = 20;
            cfg.AeroSnap = false;
            cfg.AutoRemaximize = 0;
            cfg.AsyncWindowPos = false;
            cfg.KickBack = false;

            var wheel = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy), mouseData = 120u << 16 };

            /* ① 没起拖：必须放行。放在起手之前、另外两条前置还"不成立"的时候 ——
             * 这条要是坏了，用户不按触发键滚页面也会全部失效。 */
            using (var idle = new AltDragSink(() => cfg))
            {
                Check("WheelResize：没起拖时滚轮原样交给目标程序（return false）",
                    !idle.OnMouse(Native.WM_MOUSEWHEEL, ref wheel));
            }

            AltDragSink.CursorProbeForTest = () => new Native.POINT(fx, fy);
            AltDragSink.TriggerProbeForTest = () => true;
            sink = new AltDragSink(() => cfg);
            var enter = new Native.KBDLLHOOKSTRUCT { vkCode = 0x0D, scanCode = 0x1C };
            sink.OnKeyboard(true, ref enter);
            var down = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            bool taken = sink.OnMouse(Native.WM_LBUTTONDOWN, ref down);
            Check("WheelResize：按住触发键 + 左键按在左上角能起手", taken, "skip=" + sink.LastBeginSkipForTest);
            Check("WheelResize：起手动作确实是缩放", sink.ActionForTest == Actions.ToCode(Actions.Resize),
                sink.ActionForTest.ToString());
            if (!taken)
            {
                return;
            }

            Native.RECT before = start;
            // 400x300、SnapThreshold=20、ZoomFrac=16 → 步长 25 / 18（300/16=18 > T=11）。
            AltState? dragState = sink.StateForTest;
            Check("WheelResize：起手选中的是左上两条边（抓点在内侧 3px）",
                dragState != null && dragState.EdgeX == DragEdge.Left && dragState.EdgeY == DragEdgeY.Top,
                dragState == null ? "state=null" : dragState.EdgeX + "/" + dragState.EdgeY);
            Check("WheelResize：滚之前窗口还是 400x300", before.Width == 400 && before.Height == 300,
                before.Left + "," + before.Top + " " + before.Width + "x" + before.Height);

            bool swallowed = sink.OnMouse(Native.WM_MOUSEWHEEL, ref wheel);
            Native.GetWindowRect(hwnd, out var grown);
            Check("WheelResize：拖动中一格滚轮被吞掉（return true）", swallowed);
            Check("WheelResize：向上滚放大，且只动右边/下边（左边/上边不动）",
                grown.Left == before.Left && grown.Top == before.Top
                && grown.Width == before.Width + 25 && grown.Height == before.Height + 18,
                before.Left + "," + before.Top + " " + before.Width + "x" + before.Height
                + " → " + grown.Left + "," + grown.Top + " " + grown.Width + "x" + grown.Height);

            sink.OnMouse(Native.WM_MOUSEWHEEL, ref wheel);
            Native.GetWindowRect(hwnd, out var grown2);
            /* 第二格的步长按**当前尺寸**重算（上游每格都用 rc 的现有宽高 /div）：
             * 425/16 = 26、318/16 = 19，不是第一格的 25/18。写死 25/18 会把
             * "步长随尺寸变大"这个正常行为判成 bug（第一版就是这么红的：差了 1px）。 */
            int stepX2 = WheelResize.Step(grown.Width, 16, 20, true, false);
            int stepY2 = WheelResize.Step(grown.Height, 16, 20, true, false);
            Check("WheelResize：第二格改对面两条边（交替），窗口在光标附近长大",
                grown2.Left == before.Left - stepX2 && grown2.Top == before.Top - stepY2
                && grown2.Width == before.Width + 25 + stepX2 && grown2.Height == before.Height + 18 + stepY2,
                grown2.Left + "," + grown2.Top + " " + grown2.Width + "x" + grown2.Height
                + "（第二格步长 " + stepX2 + "/" + stepY2 + "）");

            // ② 开关关掉：即使其他条件都成立也必须放行，且窗口一动不动。
            cfg.WheelResize = false;
            Native.GetWindowRect(hwnd, out var offBefore);
            bool offSwallowed = sink.OnMouse(Native.WM_MOUSEWHEEL, ref wheel);
            Native.GetWindowRect(hwnd, out var offAfter);
            Check("WheelResize：开关关掉时滚轮放行（return false）", !offSwallowed);
            Check("WheelResize：开关关掉时窗口不动",
                offBefore.Left == offAfter.Left && offBefore.Top == offAfter.Top
                && offBefore.Width == offAfter.Width && offBefore.Height == offAfter.Height,
                offBefore + " → " + offAfter);
            cfg.WheelResize = true;

            // ③ delta == 0：横向滚轮 / 驱动抽风，不许当成"放大"。
            var zero = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy), mouseData = 0u };
            Check("WheelResize：delta=0 的滚轮事件放行（不许当成放大）",
                !sink.OnMouse(Native.WM_MOUSEWHEEL, ref zero));

            // ④ 没有 WS_THICKFRAME：改不了大小的窗口上不许白吞滚轮。
            long style = Native.GetWindowLong(hwnd, Native.GWL_STYLE);
            Native.SetWindowLong(hwnd, Native.GWL_STYLE, style & ~Native.WS_THICKFRAME);
            Native.GetWindowRect(hwnd, out var thinBefore);
            bool thinSwallowed = sink.OnMouse(Native.WM_MOUSEWHEEL, ref wheel);
            Native.GetWindowRect(hwnd, out var thinAfter);
            Native.SetWindowLong(hwnd, Native.GWL_STYLE, style);
            Check("WheelResize：没有 WS_THICKFRAME 的窗口上滚轮放行（return false）", !thinSwallowed);
            Check("WheelResize：不可缩放的窗口上一格滚轮不动窗口",
                thinBefore.Left == thinAfter.Left && thinBefore.Top == thinAfter.Top
                && thinBefore.Width == thinAfter.Width && thinBefore.Height == thinAfter.Height,
                thinBefore + " → " + thinAfter);

            // ⑤ 松手之后回到"不接管"。
            var up = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            sink.OnMouse(Native.WM_LBUTTONUP, ref up);
            Check("WheelResize：松手之后滚轮又原样放行",
                !sink.OnMouse(Native.WM_MOUSEWHEEL, ref wheel));

            /* ---- ⑥ 缩放之后吸边（hooks.c:3712-3719）—— 「没做就会失败」的那条判据 ----
             *
             * 摆位：400x300 的窗口，右边距工作区右边界 8px，抓左上角内侧 3px
             * → EdgeX=Left / EdgeY=Top（九宫格：最左/最上的那条边带）。
             * 滚轮放大一格：400/16 = 25 → 右边落到边界外 17px 处。
             * 阈值不是 SnapThreshold 本身，是 SnapThresholdFor(25, 20) = min(24,20) = 20 → 17 < 20 判中
             * → 右边被吸回边界（work.Right）。**不做这一步，右边就停在 work.Right + 17**
             * —— 下面那条 AutoSnap=0 的对照正是这个值。 */
            cfg.AutoSnap = 3;
            cfg.SnapThreshold = 20;
            cfg.SnapGap = 0;
            Native.MONITORINFO mi0 = Native.GetMonitorInfoAt(new Native.POINT(0, 0));
            Native.RECT work = mi0.rcWork;
            Native.RECT mon0 = mi0.rcMonitor;
            const int gw = 400;
            const int gh = 300;
            int dblMs = (int)Native.GetDoubleClickTime();
            if (dblMs <= 0 || dblMs > 5000)
            {
                dblMs = 500;
            }
            Thread.Sleep(dblMs + 60);   // 上一次 LBUTTONDOWN 还在双击判定窗口里 → 等过去
            Native.SetWindowPos(hwnd, IntPtr.Zero, work.Right - 8 - gw, work.Top + 40, gw, gh, 0x0040u);
            // 0x0013 = SWP_NOMOVE|SWP_NOSIZE|SWP_NOACTIVATE（**不是**全篇别处那个 0x0011：
            // 那个缺 SWP_NOMOVE，会把窗口挪到 0,0 —— 这里的摆位就白摆了）。
            Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0, 0x0013u);
            Thread.Sleep(80);
            Native.GetWindowRect(hwnd, out Native.RECT snapStart);
            fx = snapStart.Left + 3;
            fy = snapStart.Top + 3;
            nint atSnap = Native.WindowFromPoint(new Native.POINT(fx, fy));
            if (atSnap != hwnd)
            {
                // 抓点被别人的窗口压着：这两段是真窗口断言，环境问题不该记成回归。
                Skip("WheelResize：吸边用例的抓点被外来窗口占用（环境闸门，不是产品断言）",
                    "at=" + Native.GetClassName(atSnap) + "\"" + Native.GetWindowTitle(atSnap) + "\"");
                Check("WheelResize：吸边用例的抓点拿不回来（本轮接线结果不可信）", false,
                    "at=" + Native.GetClassName(atSnap));
            }
            else
            {
                var zdown = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
                bool ztaken = sink.OnMouse(Native.WM_LBUTTONDOWN, ref zdown);
                AltState? zst = sink.StateForTest;
                Check("WheelResize：吸边用例起手是缩放、选中左上两条边（抓点在内侧 3px）",
                    ztaken && sink.ActionForTest == Actions.ToCode(Actions.Resize)
                    && zst != null && zst.EdgeX == DragEdge.Left && zst.EdgeY == DragEdgeY.Top,
                    ztaken + " " + (zst == null ? "state=null" : zst.EdgeX + "/" + zst.EdgeY)
                    + " skip=" + sink.LastBeginSkipForTest);
                if (ztaken)
                {
                    var zwheel = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy), mouseData = 120u << 16 };
                    bool zw = sink.OnMouse(Native.WM_MOUSEWHEEL, ref zwheel);
                    Thread.Sleep(30);
                    Native.GetWindowRect(hwnd, out Native.RECT snapped);
                    Check("WheelResize：右边离工作区 8px、滚一格放大 → 右边被吸到屏幕边界（hooks.c:3712-3719）",
                        zw && (snapped.Right == work.Right || snapped.Right == mon0.Right),
                        "右边界 " + snapped.Right + "，工作区右 " + work.Right + " / 整屏右 " + mon0.Right
                        + "（不吸的话是 " + (snapStart.Right + 25) + "）");
                    Check("WheelResize：吸边只动正在动的那条边（左边一个像素都没动）",
                        snapped.Left == snapStart.Left, "left " + snapStart.Left + " → " + snapped.Left);
                    Check("WheelResize：吸完 Width 仍等于 Right-Left",
                        snapped.Width == snapped.Right - snapped.Left,
                        snapped.Left + "," + snapped.Top + " " + snapped.Width + "x" + snapped.Height);
                    var zup = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
                    sink.OnMouse(Native.WM_LBUTTONUP, ref zup);
                }

                /* 对照：AutoSnap=0 → 同一格**不许**被吸。右边就停在边界外 17px（8 → +25），
                 * 说明上一条的红/绿确实来自吸附，不是别的什么把它拉回原处。 */
                cfg.AutoSnap = 0;
                Thread.Sleep(dblMs + 60);
                Native.SetWindowPos(hwnd, IntPtr.Zero, work.Right - 8 - gw, work.Top + 40, gw, gh, 0x0040u);
                Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0, 0x0013u);
                Thread.Sleep(80);
                Native.GetWindowRect(hwnd, out Native.RECT plainStart);
                fx = plainStart.Left + 3;
                fy = plainStart.Top + 3;
                nint atPlain = Native.WindowFromPoint(new Native.POINT(fx, fy));
                if (atPlain != hwnd)
                {
                    Skip("WheelResize：AutoSnap=0 对照的抓点被外来窗口占用（环境闸门）",
                        "at=" + Native.GetClassName(atPlain));
                    Check("WheelResize：AutoSnap=0 对照的抓点拿不回来（本轮接线结果不可信）", false,
                        "at=" + Native.GetClassName(atPlain));
                }
                else
                {
                    var pdown = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
                    bool ptaken = sink.OnMouse(Native.WM_LBUTTONDOWN, ref pdown);
                    if (ptaken)
                    {
                        var pwheel = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy), mouseData = 120u << 16 };
                        sink.OnMouse(Native.WM_MOUSEWHEEL, ref pwheel);
                        Thread.Sleep(30);
                        Native.GetWindowRect(hwnd, out Native.RECT plain);
                        Check("WheelResize：AutoSnap=0 时同一格不被吸（右边停在边界外 17px，没被拉回边界）",
                            plain.Right == plainStart.Right + 25 && plain.Left == plainStart.Left,
                            "右 " + plainStart.Right + " → " + plain.Right + "（+25 才算没被吸），边界 " + work.Right);
                        var pup = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
                        sink.OnMouse(Native.WM_LBUTTONUP, ref pup);
                    }
                    else
                    {
                        Check("WheelResize：AutoSnap=0 对照起手失败（这条得是 true 才有对照）", false,
                            "skip=" + sink.LastBeginSkipForTest);
                    }
                }
                cfg.AutoSnap = 3;
            }

            /* ---- ⑦ 最大化窗口：滚一格前先还原成「监视器工作区大小」，本格继续缩放（hooks.c:3653-3657）----
             *
             * 现场长这样：缩放起手时窗口还是普通窗口，**拖动中**被最大化，滚轮这一下命中的就是
             * 上游 :3654 那个 if (IsZoomed(hwnd)) → RestoreToMonitorSize 的分支。
             * 还原必须「就地改 rc、本格继续算」，且不能 return（否则这一格滚轮什么也没发生）。
             * 这一条把 AutoSnap 关掉，几何才好精确断言（吸附会把差一格的尺寸再拉回去）。 */
            cfg.AutoSnap = 0;
            Thread.Sleep(dblMs + 60);
            Native.SetWindowPos(hwnd, IntPtr.Zero, work.Left + 80, work.Top + 80, gw, gh, 0x0040u);
            Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0, 0x0013u);
            Thread.Sleep(80);
            Native.GetWindowRect(hwnd, out Native.RECT preMax);
            fx = preMax.Left + 3;
            fy = preMax.Top + 3;
            nint atMax = Native.WindowFromPoint(new Native.POINT(fx, fy));
            if (atMax != hwnd)
            {
                Skip("WheelResize：最大化用例的抓点被外来窗口占用（环境闸门，不是产品断言）",
                    "at=" + Native.GetClassName(atMax));
                Check("WheelResize：最大化用例的抓点拿不回来（本轮接线结果不可信）", false,
                    "at=" + Native.GetClassName(atMax));
            }
            else
            {
                var mxDown = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
                bool mxTaken = sink.OnMouse(Native.WM_LBUTTONDOWN, ref mxDown);
                Check("WheelResize：最大化用例先起一次 resize", mxTaken, "skip=" + sink.LastBeginSkipForTest);
                if (mxTaken)
                {
                    Native.ShowWindow(hwnd, Native.SW_MAXIMIZE);
                    Thread.Sleep(200);
                    Check("WheelResize：自检窗口已经最大化（IsZoomed）", Native.IsZoomed(hwnd), preMax.ToString());
                    // 滚轮点放在工作区左上角内侧 5px：还原之后 SetEdgeAndOffset 按它选出 Left/Top 两条边。
                    var mxWheel = new Native.MSLLHOOKSTRUCT
                    {
                        pt = new Native.POINT(work.Left + 5, work.Top + 5),
                        mouseData = 120u << 16
                    };
                    bool mxSw = sink.OnMouse(Native.WM_MOUSEWHEEL, ref mxWheel);
                    Thread.Sleep(30);
                    Native.GetWindowRect(hwnd, out Native.RECT maxAfter);
                    Check("WheelResize：最大化窗口滚一格 → 先退出最大化（!IsZoomed）",
                        mxSw && !Native.IsZoomed(hwnd), "swallowed=" + mxSw + " " + maxAfter);
                    int expX = WheelResize.Step(work.Width, cfg.ZoomFrac, cfg.SnapThreshold, false, false);
                    int expY = WheelResize.Step(work.Height, cfg.ZoomFrac, cfg.SnapThreshold, false, false);
                    /* 诊断串里必须带 MinTrack/MaxTrack —— 这组断言的环境依赖就落在 alt.MaxTrack 上：
                     * 若机器上工作区铺满整屏、而窗口的 WM_GETMINMAXINFO 报回来的 ptMaxTrackSize
                     * 正好等于屏大小（QueryMinMax 读的就是它），alt.MaxTrack == work，那么放大那一格
                     * 会被 Apply/ClampAfterSnap 的 max 钳制按回工作区（上游 hooks.c:3727-3728 同样钳）。
                     * ① 用「落在工作区」这个形态就是为此；如果实测 MaxTrack > work，① 会红并把值打出来
                     * —— 那说明这条断言的「被钳回」前提不成立，要回头查截断发生在哪一步。 */
                    AltState? mxState = sink.StateForTest;
                    string mxMm = mxState == null
                        ? "state=null"
                        : "min=" + mxState.MinTrack.X + "x" + mxState.MinTrack.Y
                          + " max=" + mxState.MaxTrack.X + "x" + mxState.MaxTrack.Y;
                    /* ① 放大那一格（「滚上去长不动」的现实形态）：还原成工作区 + 一格放大，被 max track
                     * 按回工作区 → 结果正好是 work。环境无关：不假设 max track 一定比工作区大。 */
                    Check("WheelResize：退出最大化后落在工作区（还原 + 一格放大被 max track 按回工作区）",
                        Math.Abs(maxAfter.Left - work.Left) <= 2 && Math.Abs(maxAfter.Top - work.Top) <= 2
                        && maxAfter.Width == work.Width && maxAfter.Height == work.Height,
                        maxAfter + " work=" + work + " 一格=" + expX + "/" + expY + " " + mxMm);
                    /* ② 同一用例再滚一格缩小（-120，反向）。这一格往小里缩、不碰 max 钳制，
                     * 所以它是「还原就地改 rc、本格继续算（不 return）」的真判据 ——
                     * 实现若改成「还原完就 return」，窗口停在工作区大小，Width 不会变成 work.Width−expX → 必红；
                     * 而它不依赖 max track 是否等于工作区（缩小永远在 max 以内）。
                     * 步长按当前尺寸现算：第一格被钳回 work 之后 Track 的宽高就是 work.Width/Height。 */
                    var mxWheel2 = new Native.MSLLHOOKSTRUCT
                    {
                        pt = new Native.POINT(work.Left + 5, work.Top + 5),
                        mouseData = unchecked((uint)(-120 << 16))
                    };
                    bool mxSw2 = sink.OnMouse(Native.WM_MOUSEWHEEL, ref mxWheel2);
                    Thread.Sleep(30);
                    Native.GetWindowRect(hwnd, out Native.RECT shrunk);
                    Check("WheelResize：退出最大化后再滚一格缩小 → 真的变小了（Width == work.Width − 一格）",
                        mxSw2 && shrunk.Width == work.Width - expX && shrunk.Height == work.Height - expY
                        && shrunk.Width < work.Width && shrunk.Height < work.Height,
                        shrunk + " work=" + work + " 一格=" + expX + "/" + expY + " " + mxMm);
                    /* ③ 翻边方向以代码为准（不是「缩小后仍贴工作区左上」）：第一格 grow 从 EdgeX=Left 起手
                     * → 动的是 rc.Right、翻成 Right（EdgeY 同理 Top→Bottom）；第二格 shrink 走 Right 支
                     * → 动的是 rc.Left（rc.Left += stepX），右边不动 → 右/下仍贴工作区边界，左/上各让出一格。
                     * 这是 Apply 的交替翻边，不是 ClampAfterSnap 的钉边。 */
                    Check("WheelResize：缩小那一格动的是左/上边（交替翻边），右/下仍贴工作区边界",
                        shrunk.Right == work.Right && shrunk.Bottom == work.Bottom
                        && shrunk.Left == work.Left + expX && shrunk.Top == work.Top + expY,
                        shrunk + " 期望 left=" + (work.Left + expX) + " top=" + (work.Top + expY)
                        + " right=" + work.Right + " bottom=" + work.Bottom + " " + mxMm);
                    var mxUp = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
                    sink.OnMouse(Native.WM_LBUTTONUP, ref mxUp);
                }
            }
            cfg.AutoSnap = 3;
        }
        finally
        {
            sink?.Dispose();
            AltDragSink.CursorProbeForTest = previousCursor;
            AltDragSink.TriggerProbeForTest = previousTrigger;
            AltDragSink.ButtonProbeForTest = previousButton;
            CloseProbeWindow(hwnd);
        }
    }

    // ---------------- 九宫格选边：四角必须两轴同时生效 ----------------

    /// <summary>
    /// 用户报的「右键调整大小只能左右、或者单独上下，不能两者同时进行」（m01585）。
    ///
    /// 根因在上游的第二刀：先按 CenterFraction 切一刀，再按 SidesFraction 切第二刀并调
    /// SetEdgeToClosestSide —— 出厂 SidesFraction=255，第二刀把两个轴全清成 Center，
    /// 之后只挑一条边，四角拖拽于是永远退化成单轴。v1.7.0 改成只切一刀，
    /// 这里直接对选边函数下断言：角上两轴都命中，边上只命中一个轴，中间带留 Center。
    /// </summary>
    private static void TestResizeEdges()
    {
        var cfg = AppConfig.Parse("");
        cfg.CenterFraction = AppConfig.DefaultCenterFraction;   // 24%：中间带
        // 400x300 的窗口，左/上边带 96/72 像素宽。
        var wnd = new Native.RECT { Left = 100, Top = 100, Right = 500, Bottom = 400 };

        static (DragEdge, DragEdgeY) Pick(AltState alt, Native.RECT w, Native.POINT pt, AppConfig c)
        {
            AltDragCore.SetEdgeAndOffset(alt, w, pt, c);
            return (alt.EdgeX, alt.EdgeY);
        }

        var alt = new AltState();
        Check("按住拖拽：抓左上角 = 左 + 上（宽高同时变）",
            Pick(alt, wnd, new Native.POINT(104, 104), cfg) == (DragEdge.Left, DragEdgeY.Top),
            alt.EdgeX + "/" + alt.EdgeY);
        Check("按住拖拽：抓右下角 = 右 + 下（宽高同时变）",
            Pick(alt, wnd, new Native.POINT(496, 396), cfg) == (DragEdge.Right, DragEdgeY.Bottom),
            alt.EdgeX + "/" + alt.EdgeY);
        Check("按住拖拽：抓右上角 = 右 + 上",
            Pick(alt, wnd, new Native.POINT(496, 104), cfg) == (DragEdge.Right, DragEdgeY.Top),
            alt.EdgeX + "/" + alt.EdgeY);
        Check("按住拖拽：抓左边框中段 = 只变宽，高度锁死",
            Pick(alt, wnd, new Native.POINT(104, 250), cfg) == (DragEdge.Left, DragEdgeY.Center),
            alt.EdgeX + "/" + alt.EdgeY);
        Check("按住拖拽：抓下边框中段 = 只变高，宽度锁死",
            Pick(alt, wnd, new Native.POINT(300, 396), cfg) == (DragEdge.Center, DragEdgeY.Bottom),
            alt.EdgeX + "/" + alt.EdgeY);
        Check("按住拖拽：抓正中间 = 两轴都 Center（交给 ResizeCenter）",
            Pick(alt, wnd, new Native.POINT(300, 250), cfg) == (DragEdge.Center, DragEdgeY.Center),
            alt.EdgeX + "/" + alt.EdgeY);

        // SidesFraction 只剩 ini 往返兼容，不许再影响选边 —— 两个极值都得给出同一个角。
        cfg.SidesFraction = 0;
        var atZero = Pick(alt, wnd, new Native.POINT(496, 396), cfg);
        cfg.SidesFraction = 255;
        var atMax = Pick(alt, wnd, new Native.POINT(496, 396), cfg);
        Check("按住拖拽：SidesFraction 不再参与选边（0 和 255 结果一样，都是右下角）",
            atZero == (DragEdge.Right, DragEdgeY.Bottom) && atMax == atZero, atZero + " vs " + atMax);

        // ---------------- m05425：边带抓点斜着拖 → 两轴一起变 ----------------
        // 用户报「右键缩放有时候只能上下、或者只能左右」。九宫格边带各占 38%，抓点八成落边带里，
        // 那一轴于是纹丝不动。修法：斜着拖够阈值就收养另一轴（AdoptFollowAxis）。
        var both = AppConfig.Parse("");
        both.ResizeBothAxes = true;
        both.ResizeAxesThreshold = AppConfig.DefaultResizeAxesThreshold;
        var box = new Native.RECT { Left = 100, Top = 100, Right = 500, Bottom = 400 };

        var drag = new AltState();
        drag.MinTrack = new Native.POINT(100, 100);      // 真拖拽里这两个值由 QueryMinMax 从目标窗口问出来
        drag.MaxTrack = new Native.POINT(4000, 4000);    // 这里给一份合理值，否则 Clamp 到 0 会算出 0x0
        var startPt = new Native.POINT(300, 104);        // 上边带中段：只有 Y 是 Top
        AltDragCore.Rebase(drag, move: false, startPt, box, both);
        Check("按住拖拽：上边带起手 = 中间带 + 上边",
            drag.EdgeX == DragEdge.Center && drag.EdgeY == DragEdgeY.Top, drag.EdgeX + "/" + drag.EdgeY);

        var tiny = new Native.POINT(330, 104);           // 只移 30px（阈值 60）：不算斜着拖，不许收养
        Check("按住拖拽：沿边小幅抖动不收养（还是单轴）",
            !AltDragCore.AdoptFollowAxis(drag, tiny, box, both) && drag.EdgeX == DragEdge.Center,
            drag.EdgeX + "/" + drag.EdgeY);

        var diag = new Native.POINT(370, 104);           // 横着拖了 70px >= 60：收养右边
        bool adopted = AltDragCore.AdoptFollowAxis(drag, diag, box, both);
        Check("按住拖拽：斜着拖过阈值后收养另一轴（Center+Top → Right+Top）",
            adopted && drag.EdgeX == DragEdge.Right && drag.EdgeY == DragEdgeY.Top,
            drag.EdgeX + "/" + drag.EdgeY);

        int px = 0, py = 0, pw = 0, ph = 0;
        AltDragCore.ResizeGeometry(drag, diag, drag.Track, ref px, ref py, ref pw, ref ph);
        Check("按住拖拽：收养那一帧尺寸不跳（还是 400x300）", pw == 400 && ph == 300, pw + "x" + ph);

        var track = new Native.RECT { Left = px, Top = py, Right = px + pw, Bottom = py + ph };
        drag.Track = track;
        var diag2 = new Native.POINT(420, 160);          // 继续往右下拖：宽变宽、高变高（往下=压扁上边）
        AltDragCore.ResizeGeometry(drag, diag2, drag.Track, ref px, ref py, ref pw, ref ph);
        Check("按住拖拽：收养之后宽高同时变（右边 + 上边）",
            pw > 400 && ph != 300, pw + "x" + ph);

        var strict = new AltState();
        var strictCfg = AppConfig.Parse("");
        strictCfg.ResizeBothAxes = false;
        AltDragCore.Rebase(strict, move: false, startPt, box, strictCfg);
        bool strictAdopted = AltDragCore.AdoptFollowAxis(strict, diag, box, strictCfg);
        Check("按住拖拽：关掉 ResizeBothAxes 就退回严格九宫格（不收养）",
            !strictAdopted && strict.EdgeX == DragEdge.Center, strict.EdgeX + "/" + strict.EdgeY);
    }

    // ---------------- 黑名单：AltDrag 的 [Blacklist] ----------------

    private static void TestHoldDragRules()
    {
        Check("按住拖拽：进程例外按程序名匹配", AppRules.MatchesProcesses("wps.exe", "wps.exe"));
        Check("按住拖拽：进程例外带 .exe 和不带都认", AppRules.MatchesProcesses("wps", "wps.exe"));
        Check("按住拖拽：进程例外支持通配", AppRules.MatchesProcesses("*team*", "teams.exe"));
        Check("按住拖拽：进程例外空清单不拦任何程序", !AppRules.MatchesProcesses("", "chrome.exe"));
        Check("按住拖拽：进程例外命中就不接管", AppRules.MatchesProcesses("chrome.exe", "Chrome.exe"));

        Check("按住拖拽：窗口例外只要类名对得上就拦",
            AppRules.MatchesWindows("|#32770", "explorer.exe", "#32770"));
        Check("按住拖拽：窗口例外只要进程对得上也拦",
            AppRules.MatchesWindows("explorer.exe|", "explorer.exe", "CabinetWClass"));
        Check("按住拖拽：窗口例外两边都要对上",
            !AppRules.MatchesWindows("explorer.exe|#32770", "explorer.exe", "CabinetWClass"));
        Check("按住拖拽：窗口例外支持 * 任意",
            AppRules.MatchesWindows("*|TaskSwitcherWnd", "anything.exe", "TaskSwitcherWnd"));

        var cfg = AppConfig.Parse("");
        Check("按住拖拽：默认窗口例外里带着 AltDrag 那几条",
            AppRules.MatchesWindows(cfg.WindowBlacklist, "x.exe", "MultitaskingViewFrame")
            && AppRules.MatchesWindows(cfg.WindowBlacklist, "x.exe", "#32770"),
            cfg.WindowBlacklist);
        CheckEqual("按住拖拽：例外清单换行/逗号/分号都当分隔符",
            string.Join("|", AppRules.Rows("a.exe\nb.exe, c.exe; d.exe")), "a.exe|b.exe|c.exe|d.exe");
    }

    // ---------------- 真窗口 + 假光标：整条链路 ----------------

    /// <summary>
    /// 把自检靶窗**在它自己的线程上**拆掉（v1.7.126）。
    ///
    /// 这一条是本文件「全量偶发红、单跑全绿」的根因修复，值得写清来龙去脉：
    ///
    /// `TestHoldDragLive` / `TestHoldDragSync` / `TestHoldDragRefreshThrottle` 都各造一扇
    /// **同样矩形 (200,200,400,300) 的 STATIC 靶窗**，都调 `SetWindowPos(hwnd, HWND_TOPMOST, …)`，
    /// 而收尾时：
    ///   · 前两个根本没拆；
    ///   · 第一个虽然写了 `Native.DestroyWindow(hwnd)`，但那是**跨线程**调用 ——
    ///     Win32 规定拆窗必须由创建它的线程来做，别线程调用返回 false 就完事，窗口照旧留在屏幕上。
    ///
    /// 于是**只要进程还没退**（跑挂、被外部工具挂起，或者干脆只是同一时刻还有另一份自检），
    /// 屏幕上就一直躺着那扇置顶靶窗 —— 它盖住的正是 (200,200,400,300) 这一块，
    /// 而那是本文件所有"真像素"判断共用的矩形。之后任何一次按下都会读到它：
    /// `WindowFromPoint` 返回别人的窗 → `BeginDrag` 按设计拒绝接管（或者把拖动交给那扇窗）
    /// → 「按下就接管」「设置里关掉吸附」「右键按在底边能改大小」就红成"产品坏了"。
    /// 这就是"偶发"的成因：只有一份、且它干净地退了才不红；叠上就红。与手势改动无关，
    /// 也与断言松紧无关。`--only=TestHoldDrag` 看起来更稳，只是因为它跑得短、撞上的机会小。
    ///
    /// 两半动作：`WM_CLOSE`（泵线程派给 DefWindowProc，它内部才调 DestroyWindow）把窗拆掉；
    /// `WM_QUIT` 让泵线程的 GetMessageW 退出。泵线程是后台线程，退不掉也不拦进程结束，
    /// 但留着它抱一条消息队列没有意义。
    /// </summary>
    private static void CloseProbeWindow(nint hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        uint tid = Native.GetWindowThreadProcessId(hwnd, out uint _);
        Native.PostMessageW(hwnd, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero);
        for (int i = 0; i < 30 && Native.IsWindow(hwnd); i++)
        {
            Thread.Sleep(10);
        }
        if (tid != 0u)
        {
            Native.PostThreadMessageW(tid, 0x0012 /* WM_QUIT */, IntPtr.Zero, IntPtr.Zero);
        }
    }

    /// <summary>
    /// 真窗口用例的**屏幕独占闸**：跨进程命名互斥量（v1.7.126）。
    ///
    /// 为什么需要（这条不是"防 flaky"的撒手锏，是补一个结构性缺口）：
    /// `TestHoldDragLive` / `TestHoldDragSync` / `TestHoldDragRefreshThrottle` 三段都用
    /// **写死的矩形 (200,200,400,300)** 造置顶靶窗，靠 `WindowFromPoint` 判断"抓点归谁"。
    /// 屏幕只有一块 —— 同一个用户同时跑两份自检（QA 复跑、命令行手跑、`--only` 并行、
    /// 本机调试时忘了关上一份）时，两边的靶窗叠在同一个矩形上，
    /// 谁的窗在上面谁就拿走抓点，两份自检互相把对方判成"按下不接管"。
    ///
    /// 实测形态（v1.7.126 修复过程里抓到的一次）：
    /// `at=Static"inputplus-holddrag-selftest"` 而 `target` 是**另一个进程**里的同名窗口……
    /// 这种红和产品一点关系都没有，但报告里长得和"起手逻辑坏了"一模一样。
    ///
    /// 处置：命名互斥量把这三段串起来 —— 谁先拿到谁先跑完，另一份等着。
    /// 拿不到不许把自检挂死：最多等 3 分钟，超时就照常跑（退化成旧行为），
    /// 并在报告里留一行 `[观测]`，免得"等了很久"变成又一个说不出原因的现象。
    /// </summary>
    private sealed class ScreenGate : IDisposable
    {
        /// <summary>会话内唯一；不加 Global\ —— 跨登录会话的两份自检本来就在不同的桌面/分辨率上，不冲突。</summary>
        private const string GateName = "InputPlus-selftest-real-window-gate";

        private readonly Mutex? _mutex;
        private readonly bool _held;

        private ScreenGate(Mutex? mutex, bool held)
        {
            _mutex = mutex;
            _held = held;
        }

        /// <summary>拿闸。拿不到（超时 / 互斥量本身建不出来）都返回一个可用但没上锁的闸。</summary>
        internal static ScreenGate Take()
        {
            Mutex? mutex = null;
            bool held = false;
            try
            {
                mutex = new Mutex(initiallyOwned: false, name: GateName);
                try
                {
                    held = mutex.WaitOne(TimeSpan.FromMinutes(3));
                }
                catch (AbandonedMutexException)
                {
                    // 上一份自检跑到一半被杀（进程没了）：按 Win32 语义互斥量归我们。
                    held = true;
                }
                if (!held)
                {
                    Log.AppendLine("  [观测] 等了三分钟没拿到屏幕独占闸 —— 多半还有一份自检在跑；"
                                   + "本次照常继续，两边可能互相盖住靶窗");
                }
            }
            catch (Exception ex)
            {
                // 互斥量建不出来（权限/配额）：不许因此让自检红或挂。
                Log.AppendLine("  [观测] 屏幕独占闸建不出来（" + ex.GetType().Name + "），本次不加锁");
                held = false;
            }
            return new ScreenGate(mutex, held);
        }

        public void Dispose()
        {
            try
            {
                if (_held) _mutex?.ReleaseMutex();
            }
            catch { }
            try { _mutex?.Dispose(); } catch { }
        }
    }

    private static void TestHoldDragLive()
    {
        // 这一段用真窗口 + 真像素判断"抓点归谁"，屏幕是独占资源（见 ScreenGate）。
        using var screenGate = ScreenGate.Take();
        nint hwnd = IntPtr.Zero;
        var ready = new ManualResetEventSlim(initialState: false);
        var pump = new Thread(() =>
        {
            // 窗口必须建在一台会转消息的线程上：钩子这边同步 MoveWindow 时要跨线程发消息，
            // 那边不抽消息，写窗口的那一帧就会卡住（测试反而超时）。
            // 0x00CF0000 = WS_OVERLAPPEDWINDOW：有标题栏、有可调边框，跟普通窗口一样。
            hwnd = Native.CreateWindowExW(0u, "STATIC", "inputplus-holddrag-selftest", 0x00CF0000u,
                200, 200, 400, 300, IntPtr.Zero, IntPtr.Zero, Native.GetModuleHandleW(null), IntPtr.Zero);
            ready.Set();
            Native.MSG msg;
            while (Native.GetMessageW(out msg, IntPtr.Zero, 0u, 0u) > 0)
            {
                Native.DispatchMessageW(ref msg);
            }
        });
        pump.IsBackground = true;
        pump.Start();
        ready.Wait(3000);

        Func<Native.POINT?>? previousCursor = AltDragSink.CursorProbeForTest;
        Func<bool>? previousTrigger = AltDragSink.TriggerProbeForTest;
        Func<MouseButton, bool>? previousButton = AltDragSink.ButtonProbeForTest;
        // 按键状态也假造：这一组是「假光标 + 假事件」的链路测试，不该被真实鼠标键左右。
        // 以前只读物理 GetAsyncKeyState：用户正巧按着左键跑自检时，BeginDrag 会记下
        // _lostUpArmed=true，300ms 后那拍读成 false，up 丢失体检就把这一帧吞掉
        //（[FAIL] 光标没动也照样写一帧 → 0，六跑偶发一次）。
        AltDragSink.ButtonProbeForTest = _ => true;
        AltDragSink? sink = null;
        try
        {
            if (hwnd == IntPtr.Zero)
            {
                Check("按住拖拽：自检窗口建不出来（跳过拖动行为断言）", true, "CreateWindowEx 返回 0");
                return;
            }

            // 自检进程的 DPI 缩放会影响坐标换算：钉成 1，坐标就是物理像素。
            CoordSpace.SetScaleForTest(1.0);

            Native.SetWindowPos(hwnd, IntPtr.Zero, 200, 200, 400, 300, 0x0040u);
            Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0, 0x0011u);
            Thread.Sleep(80);
            Native.RECT start;
            Native.GetWindowRect(hwnd, out start);

            var cfg = AppConfig.Parse("");
            cfg.TriggerKey = "K:0x0D";
            // 这一组要的是「按下就接管」的老时序：阈值留 0，不等 200ms。
            cfg.TriggerHoldMs = 0;
            cfg.SwallowTrigger = false;
            cfg.ActionLeft = Actions.Move;
            cfg.ActionRight = Actions.Resize;
            cfg.ActionMiddle = Actions.Nothing;
            cfg.AutoSnap = 0;
            cfg.AeroSnap = false;
            cfg.AutoRemaximize = 0;
            cfg.AutoFocus = false;
            cfg.MoveRate = 1;
            cfg.ResizeRate = 1;
            sink = new AltDragSink(() => cfg);

            /* 两条钉住 v1.7.126 那条**未解现场**的断言（QA 在 %TEMP%\InputPlus-selftest-17340 抓到的）：
             *
             *   报告里写着 `skip=黑名单 class=Static title=inputplus-holddrag-selftest`，
             *   同一行里 `at=Static"…" (就是我)` —— 抓点明明归自检窗口，起手却被判成黑名单。
             *   按出厂黑名单（`*|MultitaskingViewFrame, Volume Control|Windows.UI.Core.CoreWindow,
             *   *|TaskSwitcherWnd, *|TaskSwitcherOverlayWnd, |#32770`）`#32770` 匹配不上 `STATIC`，
             *   这个组合**按配置不可能出现**。
             *
             * 真凶不是 `_beginSkip` 赋值放错分支，也不是多出来的第 6 条拦截分支：是
             * `AppRules.Describe` 曾经**按句柄缓存 (进程名, 类名)**。自检前面造过的 `#32770`
             * 对话框销毁后句柄被复用给这扇 `STATIC` 靶窗，`Describe` 仍答 "#32770"，
             * `|#32770`（左边为空 = 任何进程）当场命中。生产里的形态就是"这扇窗明明能拖却拖不动，
             * 攒够 256 条缓存自己好"。修法是把"类名 + 标题"当指纹校验（见 AppRules.Describe）。
             *
             * 这两条就是那个 bug 的回归钉子，判据是纯函数，不依赖屏幕层叠（不 Skip、也不受外来窗口影响）：
             *   1) 靶窗绝不能命中出厂黑名单；红了就把命中的那条规则原文打出来；
             *   2) `Describe` 报的类名必须等于**现查**的类名（句柄被回收也不会沿用上一个窗口的旧值）。
             */
            Check("按住拖拽：出厂黑名单认不出自检靶窗（若命中，起手必被拒，且诊断会打出误导的「黑名单」）",
                !AppRules.IsBlacklisted(cfg, hwnd),
                "class=" + AppRules.ClassNameOf(hwnd) + " title=" + AppRules.TitleOf(hwnd)
                + " 命中=" + AppRules.BlacklistHit(cfg, hwnd));
            Check("按住拖拽：窗口描述里的类名是现查的（句柄被回收也不会沿用旧值）",
                string.Equals(AppRules.Describe(hwnd).ClassName, AppRules.ClassNameOf(hwnd), StringComparison.Ordinal),
                "Describe=" + AppRules.Describe(hwnd).ClassName + " 现查=" + AppRules.ClassNameOf(hwnd));

            /* ---- pid 校验取代标题校验（v1.7.126 收尾）----
             *
             * 缓存里唯一存的东西是"进程名"，而**进程名是 pid 的函数** —— 所以 pid + 类名就够当指纹，
             * 标题完全不必参与。换成 pid 之后同时消掉两条已知残留：
             *   ① 同 class + 同标题（尤其空标题）的窗口串味 → 现在 pid 不同必重查；
             *   ② 标题常变的窗口（浏览器）每次换标题都让指纹失配、每次 mousedown 多一次
             *      `ProcessNameOf`（要 OpenProcess，贵）→ 现在标题怎么变都不重查。
             * 这条钉子钉住"②真的消掉了"：改标题之后查询次数不许涨。
             * （"①消掉了"没有可观测形态，只能靠 Describe 的判据本身：pid 不同必不命中。） */
            AppRules.Describe(hwnd);                       // 预热：让缓存里先有这一条
            string titleWas = AppRules.TitleOf(hwnd);
            int queriesWas = AppRules.ProcessNameQueries;
            bool renamed = Native.SetWindowTextW(hwnd, titleWas + "-标题改一下");
            AppRules.Describe(hwnd);                       // 标题变了，类名/pid 没变
            int queriesNow = AppRules.ProcessNameQueries;
            Native.SetWindowTextW(hwnd, titleWas);         // 还原，别影响后面的用例
            AppRules.Describe(hwnd);
            Check("窗口描述：只改标题不触发重查进程名（pid 校验取代标题校验）",
                renamed && queriesNow == queriesWas && AppRules.ProcessNameQueries == queriesNow,
                "改名=" + renamed + " 查询次数 " + queriesWas + " → " + queriesNow
                + " → " + AppRules.ProcessNameQueries + " 现标题=" + AppRules.TitleOf(hwnd));

            /* ---- 缓存命中判据的四格真值表（纯函数，不依赖屏幕/句柄/进程）----
             *
             * 为什么单独钉它：v1.7.127 那条钉子钉的是"改标题不重查"，
             * 也就是**标题不进指纹**；它钉不到"pid 进指纹"。QA 把 `value.Pid == pid`
             * 注入成 `&& true`（等价"退回只看类名"）后全绿 —— 那个 bug 能静默复活。
             * 这四格把判据本身钉死：删 pid 那条第 2 格必红，删类名那条第 3 格必红。 */
            Check("窗口描述：命中判据 类名同/pid 同 → 必命中",
                AppRules.CacheHit("STATIC", 100, "STATIC", 100), "应当是 true");
            Check("窗口描述：命中判据 类名同/pid 不同 → 必不命中（pid 进了指纹）",
                !AppRules.CacheHit("STATIC", 100, "STATIC", 200), "应当不命中：退回只看类名就会红在这里");
            Check("窗口描述：命中判据 类名不同/pid 同 → 必不命中（类名仍在比）",
                !AppRules.CacheHit("STATIC", 100, "EDIT", 100), "应当不命中：同进程内句柄复用靠这一格");
            Check("窗口描述：命中判据 类名不同/pid 不同 → 必不命中",
                !AppRules.CacheHit("STATIC", 100, "EDIT", 200), "应当不命中");

            /* ---- 调用点：同一扇**活**窗口上手工塞一条假记录 ----
             *
             * 四格真值表钉的是函数本体，钉不到"Describe 有没有走它"。
             * 这里两条方向相反：①塞了必须**认**（证明缓存真被采用，否则这条组变空断言）；
             * ②pid 差 1 必须**不认**（证明 pid 在调用点也真参与）。
             * 盖住的退化：Describe 改回 `Cache.TryGetValue` 无条件命中 → ②红；
             * Describe 整个不走缓存 → ①红。 */
            string realClass = AppRules.ClassNameOf(hwnd);
            uint realPid = AppRules.PidOf(hwnd);
            const string FakeProc = "fake-proc-for-selftest.exe";
            AppRules.Describe(hwnd);                                  // 预热，确保后面的写回路径被走过
            AppRules.SeedCacheForTest(hwnd, FakeProc, realClass, realPid);
            string seeded = AppRules.Describe(hwnd).Process;           // pid/类名都对 → 必须答假名
            AppRules.SeedCacheForTest(hwnd, FakeProc, realClass, realPid + 1);
            string pidOff = AppRules.Describe(hwnd).Process;           // pid 差 1 → 必须重查，不许答假名
            string recovered = AppRules.Describe(hwnd).Process;        // 上面那次已用现查真值写回缓存
            Check("窗口描述：缓存记录会被采用（塞假进程名，Describe 必须答它）",
                string.Equals(seeded, FakeProc, StringComparison.Ordinal),
                "seeded=" + seeded + " 假名=" + FakeProc);
            Check("窗口描述：pid 差 1 必重查（Describe 不许认那条假记录）",
                !string.Equals(pidOff, FakeProc, StringComparison.Ordinal),
                "pidOff=" + pidOff + " 真pid=" + realPid);
            Check("窗口描述：pid 失配那次重查把真值写回缓存（假记录不会赖着不走）",
                string.Equals(recovered, AppRules.ProcessNameOf(hwnd), StringComparison.Ordinal),
                "recovered=" + recovered + " 现查=" + AppRules.ProcessNameOf(hwnd));

            /* 复位：上面把一条**假记录**塞进了真实缓存（见 SeedCacheForTest），
             * 正常绿路径下第 7 条那次重查已经用真值写回；但在故障注入下"写回"这一段
             * 正是被破坏的那一步，假记录会赖在缓存里，让后面每个调 Describe 的用例连带变红。
             * 这里直接拿现查的真值硬塞回去，把注入的爆炸半径钉在 3 条 / 2 条以内，
             * 报告里"预期的红"和"外溢的红"才能分得开。
             * 不用 `recovered`：注入时它自己就是假名，用它复位等于把假名塞回去。
             * 这条会多一次 OpenProcess（`ProcessNameQueries` +1），不影响任何断言 ——
             * 它们全在上面，且都在这行之前读计数。 */
            AppRules.SeedCacheForTest(hwnd, AppRules.ProcessNameOf(hwnd), realClass, realPid);

            int fx = start.Left + 200;
            int fy = start.Top + 150;
            AltDragSink.CursorProbeForTest = () => new Native.POINT(fx, fy);
            // 自检不真的按住 Enter：冒充"触发键按着"，同时也测得到"其实已经松了"那条路。
            AltDragSink.TriggerProbeForTest = () => true;

            static bool Near(int a, int b) => Math.Abs(a - b) <= 2;
            static string Fmt(Native.RECT r) => r.Left + "," + r.Top + " " + r.Width + "x" + r.Height;

            /* 起手前的**环境闸门**：那个像素现在真的归自检窗口吗。
             *
             * 为什么必须显式做：断言写的是「按下就接管」，可它悄悄依赖了「WindowFromPoint(fx,fy)
             * 就是我们这扇窗」。全量自检要跑七十多秒，屏幕上随时可能多出一扇更上层的窗口压在这点上
             * —— shell 的任务切换器、系统通知、别的程序（或另一份自检）的窗口。压上了，
             * BeginDrag 会**按设计**拒绝接管（出厂黑名单里 `|#32770`、`*|TaskSwitcherWnd`、
             * `MultitaskingViewFrame` 都在），于是 WasTaken=false 被读成「产品坏了」。
             *
             * 处置分两步：**先救，救不回才判**（v1.7.126 收尾；QA 用故障注入实测后定的）：
             *   ① 先救：三次 `SetWindowPos(HWND_TOPMOST)`；还不行再来一轮**强恢复**
             *      （AttachThreadInput 到前台线程 → BringWindowToTop + SetForegroundWindow
             *      → 再三次置顶）。偶发层叠基本都在这一步救回来，代价只有失败路径 ~0.6s。
             *   ② 救不回才判：`Skip` 一条（说明"这一组本次不判"）+ `Check(false)` 一条
             *      （说明"本轮结果不可信"）。
             *
             * 为什么②必须带 `Check` 而不能只 `Skip` —— 这是 QA 注入实测出来的硬事实：
             * 5 个闸门的出口都是 `return`，**一次失败就把这一组剩下的 54 条断言全部跳过**
             * （实测 242 → 188、FAIL=0、exit=0）。只 Skip 的话，报告是"通过数少一截 + 跳过 1 项"，
             * 发布门**仍然是绿的** —— 等于把唯一能发现"自检靶窗自己不可被命中"的证据关掉了。
             * 先用①把假命中压到很低，剩下真命中就必须红。
             *
             * （先前试过"跳过预算"棘轮：累计到第 4 次再红。它在现结构里**永远走不到**——
             *   第一处失败就 `return` 出方法，后 4 处根本不执行，计数器取值域只有 {0,1}，
             *   所以 `== 4` 是死代码。要让它可达得把这一组拆成 5 个用例方法，代价是每段各自建窗、
             *   耗时与 8669 那个基线全变，收尾阶段不值得。故改成"先强恢复，再判"。）
             *
             * `[观测]` 那几行只是现场记录（不计任何计数），用来区分"被谁压住"和"起手逻辑坏了"。 */
            static bool EnsureGrabOwned(nint h, int x, int y)
            {
                nint first = Native.WindowFromPoint(new Native.POINT(x, y));
                if (first == h)
                {
                    return true;
                }
                // 挡路的是谁：这条是**观测**，不影响通过/失败计数，但全量偶发红时它就是现场证据
                // （报告里能直接读成「被 TaskSwitcherWnd 压住了」而不是「起手逻辑坏了」）。
                Log.AppendLine("  [观测] 抓点 (" + x + "," + y + ") 起先不归自检窗口，挡在前面的是 "
                    + Native.GetClassName(first) + "\"" + Native.GetWindowTitle(first) + "\" —— 顶到最上层再试");
                for (int i = 0; i < 3; i++)
                {
                    Native.SetWindowPos(h, Native.HWND_TOPMOST, 0, 0, 0, 0, 0x0011u);
                    Thread.Sleep(70);
                    nint now = Native.WindowFromPoint(new Native.POINT(x, y));
                    if (now == h)
                    {
                        Log.AppendLine("  [观测] 第 " + (i + 1) + " 次置顶后拿回来了（说明前面那次是层叠问题，不是产品问题）");
                        return true;
                    }
                }

                /* ① 强恢复一轮。
                 *
                 * 只靠 HWND_TOPMOST 救不回某些层叠：前台窗口不属于我们、或者它自己也在抢 Z 序时，
                 * topmost 会互相压。这时把自检窗**真的拿到前台**再顶一次。
                 * `SetForegroundWindow` 在"前台锁"下会直接返回 false —— 所以先
                 * `AttachThreadInput` 把**靶窗所在线程**接到当前前台线程上，用完立刻解开（finally）。
                 * 拿不到前台窗（`GetForegroundWindow() == 0`，例如切到了别的桌面）就跳过这一步，
                 * 只做置顶重试。
                 *
                 * **抢来的前台要还**（任务 #6）：`SelfTest.ElevatedPick` / `SelfTest.Ui` 那批用例
                 * 的前置条件里有"前台是谁"，一次层叠把前台留在自检窗上，会连带改变它们几十条断言的
                 * 环境 —— 与本轮"宁可一红、不可假绿"的方向正相反。所以记下原前台，在**强恢复段的
                 * 两个出口**（成功 return true 前、失败 return false 前）都还回去。还的时机必须在
                 * detach 之后，且**不能**放进上面那个 `finally`：那会在刚顶上去之后立刻撤掉激活，
                 * 强恢复等于白做（Z 序不受影响，`WindowFromPoint` 仍判我们）。还原属于"卫生"、
                 * 不是断言：拿不到原前台（0）就不还，还失败了也不改本次返回值。 */
                uint targetThread = Native.GetWindowThreadProcessId(h, out _);
                // 前台**在这里**才取：前面那三次置顶根本不碰前台，抓早了只是白记一个值。
                nint foreground = Native.GetForegroundWindow();
                uint foregroundThread = foreground == 0 ? 0u : Native.GetWindowThreadProcessId(foreground, out _);
                bool attached = foregroundThread != 0 && foregroundThread != targetThread
                    && Native.AttachThreadInput(targetThread, foregroundThread, true);
                // 只有真的从"别人"手里把前台抢过来才需要还；本来就是自己、或取不到前台，都别碰。
                bool stoleForeground = false;
                try
                {
                    Native.BringWindowToTop(h);
                    if (foreground != 0 && foreground != h)
                    {
                        stoleForeground = Native.SetForegroundWindow(h);
                    }
                }
                finally
                {
                    if (attached)
                    {
                        Native.AttachThreadInput(targetThread, foregroundThread, false);
                    }
                }
                Thread.Sleep(500);

                // 「抢」这个动作本身也要有一行：不然日志里只看得见"还回去"，看不见"什么时候抢的"。
                if (stoleForeground)
                {
                    Log.AppendLine("  [观测] 强恢复：已把自检窗抢到前台（原前台是 " + Native.GetClassName(foreground)
                        + "\"" + Native.GetWindowTitle(foreground) + "\"），再顶三次，收尾时还回去");
                }

                /* 还原是卫生，不是断言：本次返回值、下面那条 Check 的结果都不受它影响。
                 * 但**必须可观测** —— 没有 `[观测]` 行，"抢了前台又还回去"就是一段没人能验证的代码。
                 * 所以成功还给谁、失败没还成，各打一行（`[观测]` 不参与任何计数）。 */
                static void GiveForegroundBack(nint original)
                {
                    if (original == 0)
                    {
                        return;
                    }
                    if (Native.SetForegroundWindow(original))
                    {
                        Log.AppendLine("  [观测] 已把前台还给 " + Native.GetClassName(original)
                            + "\"" + Native.GetWindowTitle(original) + "\"");
                    }
                    else
                    {
                        Log.AppendLine("  [观测] 前台没能还回去（原窗口可能已经关掉了，或被别的进程抢在前头）："
                            + Native.GetClassName(original) + "\"" + Native.GetWindowTitle(original) + "\"");
                    }
                }
                for (int i = 0; i < 3; i++)
                {
                    Native.SetWindowPos(h, Native.HWND_TOPMOST, 0, 0, 0, 0, 0x0011u);
                    Thread.Sleep(70);
                    nint recovered = Native.WindowFromPoint(new Native.POINT(x, y));
                    if (recovered == h)
                    {
                        Log.AppendLine("  [观测] 强恢复（前台 + 置顶）后拿回来了（说明前面是层叠问题，不是产品问题）");
                        if (stoleForeground)
                        {
                            GiveForegroundBack(foreground);
                        }
                        return true;
                    }
                }

                nint last = Native.WindowFromPoint(new Native.POINT(x, y));
                Log.AppendLine("  [观测] 三次置顶 + 一次强恢复都拿不回来，这一点仍是 "
                    + Native.GetClassName(last) + "\"" + Native.GetWindowTitle(last) + "\" —— 下面那条红了就是这个原因");
                if (stoleForeground)
                {
                    GiveForegroundBack(foreground);
                }
                return false;
            }

            /* 环境闸门的**唯一出口**：救不回来就判"本轮不可信"，并让调用方跳过后面的断言。
             *
             * 两件事一起做，缺一不可：
             *   · `Skip` —— 让报告里**看得见**"这一组本次不判"（计入 `_skipped`、打 `[SKIP]`；
             *     不是 `[观测]` 那种不参与任何计数、等于没发生的记录）；
             *   · `Check(false)` —— 让发布门**必须响**。只 Skip 的话，一次失败静默吃掉
             *     这一组 54 条断言、exit 还是 0（QA 注入实测 242 → 188、FAIL=0），那种绿没意义。
             * 两处 detail 都带 class + title：读报告的人得知道是谁占着抓点，否则下次同样的红还得靠猜。 */
            static bool GrabGate(nint h, int x, int y)
            {
                if (EnsureGrabOwned(h, x, y))
                {
                    return true;
                }
                nint at = Native.WindowFromPoint(new Native.POINT(x, y));
                string who = "at=(" + x + "," + y + ") class=" + Native.GetClassName(at)
                    + " title=" + Native.GetWindowTitle(at);
                Skip("按住拖拽：抓点被外来窗口占用（环境闸门，不是产品断言）",
                    who + " —— 这一组剩下的断言本次不判（窗口层叠不是被测逻辑）");
                Check("按住拖拽：三次置顶 + 一次强恢复后仍拿不回抓点（屏幕层叠异常或自检靶窗不可被命中，本轮结果不可信）",
                    false, who);
                return false;
            }

            /* 越过「双击判定窗口」。
             *
             * 判据本身是 **GetDoubleClickTime()**，它是**用户可调**的（控制面板 200~5000ms）。
             * 原来这里写死 600ms，等于假设"系统一定是默认的 500" —— 换一台把双击速度调慢的机器，
             * 这一段就全走双击分支（起手不成、档位不重算），红的是产品其实没错的那几条断言。
             * 现在直接问系统真值，多给 60ms 余量；读不到才退回出厂默认。 */
            static void WaitOutDoubleClick()
            {
                int limit = (int)Native.GetDoubleClickTime();
                if (limit <= 0 || limit > 5000)
                {
                    limit = 500;
                }
                Thread.Sleep(limit + 60);
            }

            // 抓点被别人（Windows 通知横幅就在右下角）压着时：把自检窗口再提到最上层试几次，
            // 还不行就沿右边框往上挪几个候选点。返回 false = 这个角落确实不归我们。
            static bool TryOwned(nint h, ref int fx2, ref int fy2, Native.RECT area)
            {
                int[] backups = new int[3] { 0, 140, 260 };
                foreach (int backup in backups)
                {
                    int x = area.Right - 8;
                    int y = area.Bottom - 8 - backup;
                    for (int i = 0; i < 3; i++)
                    {
                        if (Native.WindowFromPoint(new Native.POINT(x, y)) == h)
                        {
                            fx2 = x;
                            fy2 = y;
                            return true;
                        }
                        Native.SetWindowPos(h, Native.HWND_TOPMOST, 0, 0, 0, 0, 0x0011u);
                        Thread.Sleep(70);
                    }
                }
                return false;
            }

            // 诊断用：这个点上 WindowFromPoint 到底是谁、跟自检窗口是不是同一个。
            static string What(nint hwnd, int x, int y)
            {
                nint at = Native.WindowFromPoint(new Native.POINT(x, y));
                return Native.GetClassName(at) + "\"" + Native.GetWindowTitle(at) + "\"" + (at == hwnd ? " (就是我)" : "");
            }

            // ---- 触发键 ----
            var enterDown = new Native.KBDLLHOOKSTRUCT { vkCode = 0x0D, scanCode = 0x1C };
            Check("按住拖拽：默认不吞 Enter", !sink.OnKeyboard(true, ref enterDown));
            Check("按住拖拽：按住触发键时对外报 TriggerHeld（手势要让路）", sink.TriggerHeld);
            // v1.7.0：吞键记账是按次算的 —— 这一下是按在 SwallowTrigger=false 时开始的，
            // 所以后面 keyup 不补发；吞键自己的用例放在本段末尾单独跑。
            cfg.SwallowTrigger = true;

            // ---- 移动：按下 → 跟手 → 手停就停 ----
            // 整段的第一下先过环境闸门：抓点得归自检窗口；拿不回来就 Skip 并跳过这一组。
            if (!GrabGate(hwnd, fx, fy)) return;
            var down = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            Check("按住拖拽：按住 Enter + 左键按下能接管窗口", sink.OnMouse(Native.WM_LBUTTONDOWN, ref down),
                "skip=" + sink.LastBeginSkipForTest);
            Check("按住拖拽：接管的是鼠标下的那个窗口", sink.TargetForTest == hwnd, sink.TargetForTest.ToString());
            Check("按住拖拽：左键按下后就已经在拖动", sink.IsDragging);

            fx += 40;
            fy += 30;
            var move = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            sink.OnMouse(Native.WM_MOUSEMOVE, ref move);
            Native.GetWindowRect(hwnd, out Native.RECT moved);
            // 关键：这里不 sleep。事件一返回窗口就得在新位置 —— 没有队列，就没有追帧。
            Check("按住拖拽：鼠标事件一返回，窗口就已经在新的位置",
                Near(moved.Left, start.Left + 40) && Near(moved.Top, start.Top + 30), Fmt(moved));

            long frames = sink.FramesWritten;
            Thread.Sleep(300);
            Native.GetWindowRect(hwnd, out Native.RECT still);
            Check("按住拖拽：手停下来，窗口也停下来（不会自己再跑一段）",
                Near(still.Left, moved.Left) && Near(still.Top, moved.Top), Fmt(still));
            Check("按住拖拽：没人在偷偷补帧", sink.FramesWritten == frames, (sink.FramesWritten - frames).ToString());

            // 同一个点的重复事件：AltSnap 的 hooks.c:5476 第一句就是 SamePt 去重 —— 直接让过、不写窗口
            // （altDrag 那边是每帧一写；这里以 AltSnap 为准：几何一模一样，再写一帧纯浪费目标窗口的时间）。
            var dupMove = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            long beforeDup = sink.FramesWritten;
            sink.OnMouse(Native.WM_MOUSEMOVE, ref dupMove);
            Check("按住拖拽：同一坐标的重复移动事件不重复写窗口（hooks.c:5476 SamePt）", sink.FramesWritten == beforeDup, (sink.FramesWritten - beforeDup).ToString());
            // 去重只认"同一个点"，不是"几何没变就跳过"：坐标一变就必须照样写一帧。
            fx += 12;
            var moveOn = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            sink.OnMouse(Native.WM_MOUSEMOVE, ref moveOn);
            Check("按住拖拽：坐标一变就照写一帧（去重不等于挑帧）", sink.FramesWritten == beforeDup + 1, (sink.FramesWritten - beforeDup).ToString());
            fx -= 12;
            var moveBack = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            sink.OnMouse(Native.WM_MOUSEMOVE, ref moveBack);
            Check("按住拖拽：挪回去也写一帧", sink.FramesWritten == beforeDup + 2, (sink.FramesWritten - beforeDup).ToString());
            Native.GetWindowRect(hwnd, out Native.RECT backHome);
            Check("按住拖拽：来回一趟窗口几何不变", Near(backHome.Left, still.Left) && Near(backHome.Top, still.Top), Fmt(backHome));

            // ---- 松手 ----
            var up = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            sink.OnMouse(Native.WM_LBUTTONUP, ref up);
            Check("按住拖拽：松开鼠标就结束拖动", !sink.IsDragging);
            fx += 200;
            fy += 200;
            var afterUp = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            sink.OnMouse(Native.WM_MOUSEMOVE, ref afterUp);
            Thread.Sleep(80);
            Native.GetWindowRect(hwnd, out Native.RECT afterUpRect);
            Check("按住拖拽：松手之后的鼠标移动不再动窗口", Near(afterUpRect.Left, still.Left), Fmt(afterUpRect));

            // ---- 缩放：抓底边往下拖，只长高 ----
            WaitOutDoubleClick();
            Native.SetWindowPos(hwnd, IntPtr.Zero, 200, 200, 400, 300, 0x0014u);
            Thread.Sleep(60);
            Native.GetWindowRect(hwnd, out start);
            fx = start.Left + 200;
            fy = start.Bottom - 4;
            // 先过环境闸门（抓点归自检窗口），再钉行为。以前这两件事揉在同一条断言里，
            // 于是「窗口被别的置顶窗口压着」和「右键起不了手」在报告里长得一模一样。
            if (!GrabGate(hwnd, fx, fy)) return;
            var rdown = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            bool resizeStarted = sink.OnMouse(Native.WM_RBUTTONDOWN, ref rdown);
            Check("按住拖拽：右键按在底边能开始改大小", resizeStarted && sink.IsDragging,
                "OnMouse=" + resizeStarted + " dragging=" + sink.IsDragging + " skip=" + sink.LastBeginSkipForTest
                + " at=" + What(hwnd, fx, fy));
            fy += 60;
            var rmove = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            sink.OnMouse(Native.WM_MOUSEMOVE, ref rmove);
            Native.GetWindowRect(hwnd, out Native.RECT resized);
            Check("按住拖拽：抓底边往下 60，高度跟着长 60",
                Near(resized.Height, start.Height + 60) && Near(resized.Top, start.Top) && Near(resized.Width, start.Width),
                Fmt(resized) + " 起点 " + Fmt(start) + " skip=" + sink.LastBeginSkipForTest);
            var rdrop = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            long beforeResizeDup = sink.FramesWritten;
            sink.OnMouse(Native.WM_MOUSEMOVE, ref rdrop);
            Check("按住拖拽：缩放时同一坐标的重复事件不重复写（hooks.c:5476 SamePt）", sink.FramesWritten == beforeResizeDup, (sink.FramesWritten - beforeResizeDup).ToString());
            var rup = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            sink.OnMouse(Native.WM_RBUTTONUP, ref rup);
            Check("按住拖拽：松开右键结束缩放", !sink.IsDragging);

            // ---- 缩放 → 移动 → 再缩放：第二段缩放的高度必须还能跟着走 ----
            // 用户报的现象：先改一次大小、再移动窗口、然后第二次改大小，竖直方向拖不动高度（横向正常）。
            // 三段之间都要越过双击判定窗口（GetDoubleClickTime 默认 500ms），否则会走双击分支。
            WaitOutDoubleClick();
            Native.GetWindowRect(hwnd, out Native.RECT seq0);
            // ① 抓右边框中段：只改宽（高度按 AltDrag 的九宫格规矩本来就锁死）
            fx = seq0.Right - 4;
            fy = seq0.Top + seq0.Height / 2;
            var seq1Down = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            sink.OnMouse(Native.WM_RBUTTONDOWN, ref seq1Down);
            fx += 70;
            var seq1Move = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            sink.OnMouse(Native.WM_MOUSEMOVE, ref seq1Move);
            var seq1Up = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            sink.OnMouse(Native.WM_RBUTTONUP, ref seq1Up);
            Native.GetWindowRect(hwnd, out Native.RECT seq1);
            Check("按住拖拽：缩放序列 ① 抓右边框中段只改宽",
                Near(seq1.Width, seq0.Width + 70) && Near(seq1.Height, seq0.Height), Fmt(seq1));

            // ② 移动窗口
            WaitOutDoubleClick();
            fx = seq1.Left + seq1.Width / 2;
            fy = seq1.Top + 20;
            var seq2Down = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            sink.OnMouse(Native.WM_LBUTTONDOWN, ref seq2Down);
            fx += 40;
            fy += 30;
            var seq2Move = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            sink.OnMouse(Native.WM_MOUSEMOVE, ref seq2Move);
            var seq2Up = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            sink.OnMouse(Native.WM_LBUTTONUP, ref seq2Up);
            Native.GetWindowRect(hwnd, out Native.RECT seq2);
            Check("按住拖拽：缩放序列 ② 移动窗口",
                Near(seq2.Left, seq1.Left + 40) && Near(seq2.Top, seq1.Top + 30), Fmt(seq2));

            // ③ 移动之后再抓底边：高度必须照样跟着长
            WaitOutDoubleClick();
            fx = seq2.Left + seq2.Width / 2;
            fy = seq2.Bottom - 4;
            var seq3Down = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            sink.OnMouse(Native.WM_RBUTTONDOWN, ref seq3Down);
            fy += 80;
            var seq3Move = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            sink.OnMouse(Native.WM_MOUSEMOVE, ref seq3Move);
            Native.GetWindowRect(hwnd, out Native.RECT seq3);
            Check("按住拖拽：缩放序列 ③ 移动之后再抓底边，高度照样长 80",
                Near(seq3.Height, seq2.Height + 80), Fmt(seq3));
            var seq3Up = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            sink.OnMouse(Native.WM_RBUTTONUP, ref seq3Up);

            // ④ 出厂设置（AutoSnap=3、AeroSnap、MoveRate=2 / ResizeRate=5 的抽样 + 补帧）再走一遍。
            //    注意 OnMove 的抽样：_updateRate = (_updateRate + 1) % rate，单个 mousemove 有
            //    4/5 的概率被丢掉；真实拖动是 60~120Hz 的连续事件，这里也要一小步一小步地挪。
            WaitOutDoubleClick();
            cfg.AutoSnap = 3;
            cfg.SnapThreshold = AltDragCore.DefaultSnapThreshold;
            cfg.AeroSnap = true;
            cfg.MoveRate = AppConfig.DefaultMoveRate;
            cfg.ResizeRate = AppConfig.DefaultResizeRate;
            Native.SetWindowPos(hwnd, IntPtr.Zero, 300, 260, 420, 320, 0x0014u);
            Thread.Sleep(80);
            Native.GetWindowRect(hwnd, out Native.RECT d0);

            // ① 抓右边框中段：横向分 12 小步挪 60px
            fx = d0.Right - 4;
            fy = d0.Top + d0.Height / 2;
            var d1Down = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            bool t1 = sink.OnMouse(Native.WM_RBUTTONDOWN, ref d1Down);
            for (int i = 0; i < 12; i++)
            {
                fx += 5;
                var d1Step = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
                sink.OnMouse(Native.WM_MOUSEMOVE, ref d1Step);
                Thread.Sleep(3);
            }
            var d1Up = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            sink.OnMouse(Native.WM_RBUTTONUP, ref d1Up);
            Thread.Sleep(120);
            Native.GetWindowRect(hwnd, out Native.RECT d1);

            // ② 移动 36/26，同样分步
            WaitOutDoubleClick();
            fx = d1.Left + d1.Width / 2;
            fy = d1.Top + 18;
            var d2Down = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            bool t2 = sink.OnMouse(Native.WM_LBUTTONDOWN, ref d2Down);
            for (int i = 0; i < 13; i++)
            {
                fx += 3;
                fy += 2;
                var d2Step = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
                sink.OnMouse(Native.WM_MOUSEMOVE, ref d2Step);
                Thread.Sleep(3);
            }
            var d2Up = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            sink.OnMouse(Native.WM_LBUTTONUP, ref d2Up);
            Thread.Sleep(120);
            Native.GetWindowRect(hwnd, out Native.RECT d2);

            // ③ 再抓底边，往下分 14 小步挪 70px
            WaitOutDoubleClick();
            fx = d2.Left + d2.Width / 2;
            fy = d2.Bottom - 4;
            var d3Down = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            bool t3 = sink.OnMouse(Native.WM_RBUTTONDOWN, ref d3Down);
            for (int i = 0; i < 14; i++)
            {
                fy += 5;
                var d3Step = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
                sink.OnMouse(Native.WM_MOUSEMOVE, ref d3Step);
                Thread.Sleep(3);
            }
            Thread.Sleep(120);
            Native.GetWindowRect(hwnd, out Native.RECT d3);
            // ResizeRate=5 时 5 个 mousemove 只吃 1 个，最后没抽中的那几帧就没了 —— 这是 AltDrag 原版
            // 的手感（hooks.c:1122-1127 先记 prevpt 再抽样，2002-2010 的 MOVE_TIMER 只在光标动过时才补），
            // 所以这里只断"确实长高了、上边没动"，不锁死 70 这个理论值。
            Check("按住拖拽：出厂吸附 + 补帧下，移动之后再抓底边，高度照样长",
                d3.Height > d2.Height + 40 && d3.Height <= d2.Height + 70 && Near(d3.Top, d2.Top),
                Fmt(d3) + " 上一步 " + Fmt(d2) + " d0=" + Fmt(d0) + " d1=" + Fmt(d1)
                + " taken=" + t1 + "/" + t2 + "/" + t3 + " target=0x" + sink.TargetForTest.ToString("X") + " hwnd=0x" + hwnd.ToString("X") + " at=" + What(hwnd, fx, fy));
            var d3Up = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            sink.OnMouse(Native.WM_RBUTTONUP, ref d3Up);
            cfg.AutoSnap = 0;
            cfg.AeroSnap = false;
            cfg.MoveRate = 1;
            cfg.ResizeRate = 1;

            // ⑤ 九宫格原样（hooks.c:1700-1746）：抓右边框中段 —— 竖直那一条轴是 Center，锁死；
            //    横着拉才改宽。自创的"轴向收养"已经删掉（它让起手那一路的几何错位，用户看到的
            //    就是"调整功能失灵"）。这里两条都钉：竖着拖不动、横着拖跟手。
            WaitOutDoubleClick();
            // 这一段钉的是**上游九宫格原样**（Center 轴锁死），所以先把 m05425 的「收养另一轴」关掉；
            // 收养本身由下面 ⑥ 与 TestResizeEdges 的纯几何断言覆盖。
            cfg.ResizeBothAxes = false;
            Native.SetWindowPos(hwnd, IntPtr.Zero, 260, 240, 420, 320, 0x0014u);
            Thread.Sleep(80);
            Native.GetWindowRect(hwnd, out Native.RECT a0);
            fx = a0.Right - 4;
            fy = a0.Top + a0.Height / 2;
            var a1Down = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            sink.OnMouse(Native.WM_RBUTTONDOWN, ref a1Down);
            var st0 = sink.StateForTest;
            string stx0 = st0 == null ? "state=null"
                : "edge=" + st0.EdgeX + "/" + st0.EdgeY + " off=" + st0.OffsetX + "," + st0.OffsetY
                  + " min=" + st0.MinTrack.X + "x" + st0.MinTrack.Y
                  + " max=" + st0.MaxTrack.X + "x" + st0.MaxTrack.Y
                  + " tv=" + st0.TrackValid
                  + " track=" + st0.Track.Left + "," + st0.Track.Top + " " + st0.Track.Width + "x" + st0.Track.Height
                  + " origin=" + st0.OriginWidth + "x" + st0.OriginHeight + " right=" + st0.OriginRight;
            // 竖直方向 12 小步共 60：Center 轴整段锁死，矩形一点不动。
            for (int i = 0; i < 12; i++)
            {
                fy += 5;
                var a1Step = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
                sink.OnMouse(Native.WM_MOUSEMOVE, ref a1Step);
                Thread.Sleep(3);
            }
            /* 这条断言 v1.7.118 发版前红过，红法是 420 → 436（右边框自己长出去 16px）。
             *
             * 一开始以为是"落地层读太早"（SetWindowPos 投给窗口线程，最后一帧晚到），
             * 加了"等稳定再读"也没救 —— 稳定下来就是 436。真正的原因是**产品缺陷**：
             * BeginDrag 里写的是 `if (_snap == 0) _snap = cfg.AutoSnap`，
             * 于是只要 _snap 曾经是 3（上面 ④ 段把 AutoSnap 调成 3 跑过一遍），
             * 后面即使把 AutoSnap 改回 0 也不生效 —— 吸附还在，右边缘被吸到 696，
             * 宽度就从 420 变成 436。修在 AltDragSink 的 BeginDrag（见那里的注释）。
             *
             * 所以这里按"挪完立刻读"就行：这条断言本来就是对的层，错的是产品。
             * 下面留一次 +80ms 复读和状态回显，是给下一次红的时候省一轮排查。 */
            Native.GetWindowRect(hwnd, out Native.RECT a1);
            Thread.Sleep(80);
            Native.GetWindowRect(hwnd, out Native.RECT a1Late);
            var st1 = sink.StateForTest;
            string stx1 = st1 == null ? "state=null"
                : "edge=" + st1.EdgeX + "/" + st1.EdgeY + " off=" + st1.OffsetX + "," + st1.OffsetY
                  + " tv=" + st1.TrackValid
                  + " track=" + st1.Track.Left + "," + st1.Track.Top + " " + st1.Track.Width + "x" + st1.Track.Height;
            Check("按住拖拽：抓右边框中段竖着拖不改高度（九宫格 Center 轴锁死，同 AltDrag）",
                Near(a1.Height, a0.Height) && Near(a1.Top, a0.Top) && Near(a1.Width, a0.Width)
                && Near(a1Late.Height, a0.Height) && Near(a1Late.Top, a0.Top) && Near(a1Late.Width, a0.Width),
                Fmt(a1) + " 起点 " + Fmt(a0) + " +80ms " + Fmt(a1Late)
                + "\n        起手[" + stx0 + "]\n        收尾[" + stx1 + "]");
            // 横着拉 70：右边缘跟着光标走，高度仍然不动 —— 这才是"调整能用、而且跟手"。
            //
            // 断言拆成两层，因为这两件事本来就是两层：
            //   ① **解算层**（ResizeGeometry）：给定起始矩形 + 一次鼠标位移，算出来的目标矩形
            //      必须立刻是「宽 -70、左边不动、高度不动」。纯函数，不读真实窗口，不可能 flake。
            //   ② **落地层**（真实窗口矩形）：SetWindowPos 是投给窗口线程的，高负载下它可能
            //      晚一帧才被处理 —— 所以这一条用 WaitUntil 等条件成立，而不是"挪完立刻读"。
            // 以前只有 ②，而且按"当场到位"断言，于是窗口系统一忙就 FAIL；那是断言打错了层，
            // 不是解算算错了。
            var solver = new AltState();
            Native.RECT solveTrack = a0;
            var grabPoint = new Native.POINT(a0.Right - 4, a0.Top + a0.Height / 2);
            AltDragCore.RecordOrigin(solver, hwnd, solveTrack);
            AltDragCore.QueryMinMax(hwnd, grabPoint, out Native.POINT solveMin, out Native.POINT solveMax);
            solver.MinTrack = solveMin;
            solver.MaxTrack = solveMax;
            AltDragCore.Rebase(solver, move: false, grabPoint, solveTrack, cfg);
            int goalX = 0, goalY = 0, goalW = 0, goalH = 0;
            AltDragCore.ResizeGeometry(solver, new Native.POINT(grabPoint.X - 70, grabPoint.Y),
                solveTrack, ref goalX, ref goalY, ref goalW, ref goalH);
            Check("按住拖拽：解算层算出的目标矩形当场跟手（不读真实窗口）",
                goalW == solveTrack.Width - 70 && goalX == solveTrack.Left && goalH == solveTrack.Height,
                "目标 " + goalX + "," + goalY + " " + goalW + "x" + goalH + " 起点 " + Fmt(solveTrack)
                + " 边=" + solver.EdgeX + "/" + solver.EdgeY + " offset=" + solver.OffsetX + "," + solver.OffsetY);

            fx -= 70;
            var a2Step = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            sink.OnMouse(Native.WM_MOUSEMOVE, ref a2Step);
            /* 判据改成"宽度确实跟着光标缩小了"，而不是死磕 70px 整：
             * 抓点可能被别的窗口（通知横幅、我们自己的终端）压住一角，
             * 系统会先把拖动交给那个窗口，剩下的位移少几像素 —— 那是环境，
             * 不是被测逻辑错。轮询也放宽到 4 秒（冷启动时窗口落地慢）。 */
            bool landed = WaitUntil(() =>
            {
                Native.GetWindowRect(hwnd, out Native.RECT now);
                return now.Width <= a1.Width - 40 && Near(now.Left, a1.Left) && Near(now.Height, a1.Height);
            }, 4000);
            Native.GetWindowRect(hwnd, out Native.RECT a2);
            Check("按住拖拽：抓右边框中段横着拖，宽度跟着光标变（轮询等窗口落地）",
                landed,
                Fmt(a2) + " 上一帧 " + Fmt(a1));
            var a1Up = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            sink.OnMouse(Native.WM_RBUTTONUP, ref a1Up);

            // ⑥ m05425：边带起手 + 斜着拖 → 另一轴被收养，宽高一起变。
            //    这正是用户报的「右键缩放只能上下、或者只能左右，不能同时」。
            cfg.ResizeBothAxes = true;
            WaitOutDoubleClick();
            Native.SetWindowPos(hwnd, IntPtr.Zero, 260, 240, 420, 320, 0x0014u);
            Thread.Sleep(80);
            Native.GetWindowRect(hwnd, out Native.RECT b0);
            fx = b0.Right - 4;                       // 右边带 → EdgeX=Right
            fy = b0.Top + b0.Height / 2;             // 竖直中线 → EdgeY=Center
            var b1Down = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            sink.OnMouse(Native.WM_RBUTTONDOWN, ref b1Down);
            // 斜着拖：往外 40、往下 100（越过 60 的收养阈值）——高度必须跟着变。
            for (int i = 0; i < 10; i++)
            {
                fx += 4;
                fy += 10;
                var b1Step = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
                sink.OnMouse(Native.WM_MOUSEMOVE, ref b1Step);
                Thread.Sleep(3);
            }
            Thread.Sleep(140);
            Native.GetWindowRect(hwnd, out Native.RECT b1);
            /* 断言分两层（和 ⑤ 同一套规矩，v1.7.1）：
             *   ① 解算层：纯函数，必须**精确**给出「宽 +40、高 +40、左上角不动」。
             *   ② 落地层：真窗口那张矩形还要过一遍目标程序的 WM_SIZING（KickBack，出厂开、
             *      AltSnap 同款），所以只能断言方向与量级 —— 探针实测这个 STATIC 靶子在
             *      收养那一帧被 WM_SIZING 改写成 471 宽，按 ±2 钉死会误报成回归。 */
            var adoptSolver = new AltState();
            var adoptTrack = new Native.RECT { Left = 260, Top = 240, Right = 680, Bottom = 560 };
            adoptSolver.MinTrack = new Native.POINT(100, 100);
            adoptSolver.MaxTrack = new Native.POINT(4000, 4000);
            AltDragCore.Rebase(adoptSolver, move: false, new Native.POINT(676, 400), adoptTrack, cfg);
            bool adoptSolved = AltDragCore.AdoptFollowAxis(adoptSolver, new Native.POINT(708, 460), adoptTrack, cfg);
            int sxs = 0, sys = 0, sws = 0, shs = 0;
            AltDragCore.ResizeGeometry(adoptSolver, new Native.POINT(716, 500), adoptTrack, ref sxs, ref sys, ref sws, ref shs);
            Check("按住拖拽：收养之后宽只跟光标走（+40）、高只跟收养点走（+40），左上角不动（解算层）",
                adoptSolved && sws == 460 && shs == 360 && sxs == 260 && sys == 240,
                "解算 " + sxs + "," + sys + " " + sws + "x" + shs + " 收养=" + adoptSolved);
            // 高度只涨「越过阈值之后」的那一段（100-60=40）：收养时重算 offset 是为了不跳，
            // 代价是阈值之前那段位移不计入 —— 这是有意的，跳一下比少涨一点难看得多。
            /* 宽度门槛从 +30 放到 +20（2026-11-24）：光标右移 40，但目标程序自己的
             * WM_SIZING（KickBack，出厂开）会在收养那一帧把宽度改写成它自己的值 ——
             * 实测这个 STATIC 靶子落在 +23（420 → 443）。+30 那条是按"光标位移"
             * 算的，没给 KickBack 留余量，于是每跑必红。
             * 解算层的精确值（+40/+40、左上不动）由上面那条断言钉死，这条只管
             * "落地之后方向对不对、量级够不够"。 */
            Check("按住拖拽：边带起手斜着拖，宽高同时变（收养另一轴，m05425）",
                b1.Width >= b0.Width + 20 && b1.Height >= b0.Height + 30 && b1.Height <= b0.Height + 56
                && Near(b1.Left, b0.Left) && Near(b1.Top, b0.Top),
                Fmt(b1) + " 起点 " + Fmt(b0));
            var b1Up = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            sink.OnMouse(Native.WM_RBUTTONUP, ref b1Up);

            // ---- 触发键其实早松了：不许接管（hooks.c:1491-1508）----
            WaitOutDoubleClick();
            var enterAgain = new Native.KBDLLHOOKSTRUCT { vkCode = 0x0D, scanCode = 0x1C };
            sink.OnKeyboard(true, ref enterAgain);
            AltDragSink.TriggerProbeForTest = () => false;
            var staleDown = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(start.Left + 60, start.Top + 40) };
            bool staleTaken = sink.OnMouse(Native.WM_LBUTTONDOWN, ref staleDown);
            Check("按住拖拽：触发键物理上已经松了就不接管（钩子漏掉抬起也不会瞎拖）", !staleTaken && !sink.IsDragging);
            Check("按住拖拽：复查不过就把 TriggerHeld 归零（手势立刻恢复）", !sink.TriggerHeld);
            AltDragSink.TriggerProbeForTest = () => true;

            // ---- 拖着的时候按别的键（hooks.c:1487-1489 / 958-968 / 970-975）----
            sink.OnKeyboard(true, ref enterAgain);
            var dragDown = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(start.Left + 200, start.Top + 150) };
            // 闸门：这一点得归自检窗口（前一段拖过右边带，窗口几何已经变过）。
            if (!GrabGate(hwnd, start.Left + 200, start.Top + 150)) return;
            Check("按住拖拽：复查修好以后能正常起拖", sink.OnMouse(Native.WM_LBUTTONDOWN, ref dragDown) && sink.IsDragging,
                "skip=" + sink.LastBeginSkipForTest + " at=" + What(hwnd, start.Left + 200, start.Top + 150));
            var midDown = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(start.Left + 200, start.Top + 150) };
            Check("按住拖拽：拖着的过程中再按鼠标中键被吞掉（不会换成别的动作）",
                sink.OnMouse(Native.WM_MBUTTONDOWN, ref midDown) && sink.IsDragging);
            var dragShiftDown = new Native.KBDLLHOOKSTRUCT { vkCode = 0x10, scanCode = 0x2A };
            Check("按住拖拽：拖动中按下 Shift 被吞掉（不会去改输入法/选区）", sink.OnKeyboard(true, ref dragShiftDown));
            var dragSpaceDown = new Native.KBDLLHOOKSTRUCT { vkCode = 0x20, scanCode = 0x39 };
            Check("按住拖拽：拖动中按空格被吞掉（顺手关掉本次吸附）", sink.OnKeyboard(true, ref dragSpaceDown));
            sink.OnKeyboard(false, ref dragShiftDown);
            Check("按住拖拽：Snaplist 默认值跟 AltDrag.ini 一样", cfg.SnapList == AppConfig.DefaultSnapList, cfg.SnapList);
            var dragUp = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(start.Left + 200, start.Top + 150) };
            sink.OnMouse(Native.WM_LBUTTONUP, ref dragUp);
            Check("按住拖拽：这一笔拖动正常收尾", !sink.IsDragging);
            Check("按住拖拽：黑名单左边写窗口标题也能命中（hooks.c:213 用的是 GetWindowText）",
                AppRules.MatchesWindows("My Title|Static", "other.exe", "My Title", "Static")
                && !AppRules.MatchesWindows("My Title|Static", "other.exe", "别的标题", "Static"));
            // 右下角可能压着别的置顶窗口（Windows 通知横幅就爱待在那儿）：挨个试几个抓点，
            // 都被压着就跳过这两段 —— 环境问题不该把自检变红。
            Native.RECT work = Native.GetMonitorInfoAt(new Native.POINT(0, 0)).rcWork;
            int cx = work.Right - 8;
            int cy = work.Bottom - 8;
            bool owned = TryOwned(hwnd, ref cx, ref cy, work);
            if (!owned)
            {
                // 常见于前台开着全屏播放器/浏览器：右下角整片都归别人。这两段是"环境可依赖"的真窗口断言，
                // 抓点不归我们就明确跳过（写进日志的原因），别把环境噪音记成回归。
                Check("按住拖拽：右下角被别的窗口压着，跳过最大化/假全屏两段（这不是失败）", true,
                    What(hwnd, work.Right - 8, work.Bottom - 8));
            }
            if (owned)
            {
                fx = cx;
                fy = cy;
                // ---- 最大化窗口：右键缩放要先把窗口还原成普通窗口（AltDrag hooks.c:1685-1712）----
                WaitOutDoubleClick();
                Native.ShowWindow(hwnd, Native.SW_MAXIMIZE);
                Thread.Sleep(200);
                Check("按住拖拽：自检窗口已经最大化（IsZoomed）", Native.IsZoomed(hwnd));
                var mdown = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
                bool started = sink.OnMouse(Native.WM_RBUTTONDOWN, ref mdown);
                Check("按住拖拽：最大化的窗口也能开始改大小", started && sink.IsDragging, started.ToString() + " target=0x" + sink.TargetForTest.ToString("X") + " hwnd=0x" + hwnd.ToString("X") + " at=" + What(hwnd, fx, fy));
                Native.GetWindowRect(hwnd, out Native.RECT restored);
                Check("按住拖拽：一开始改大小就先退出最大化（变成普通窗口）", !Native.IsZoomed(hwnd), Fmt(restored) + " target=0x" + sink.TargetForTest.ToString("X") + " hwnd=0x" + hwnd.ToString("X") + " at=" + What(hwnd, fx, fy));
                Check("按住拖拽：退出最大化后铺满工作区（不是继续顶满整块屏幕）",
                    Near(restored.Left, work.Left) && Near(restored.Top, work.Top)
                    && Near(restored.Right, work.Right) && Near(restored.Bottom, work.Bottom), Fmt(restored) + " work=" + Fmt(work) + " target=0x" + sink.TargetForTest.ToString("X") + " hwnd=0x" + hwnd.ToString("X") + " at=" + What(hwnd, fx, fy));
                fx -= 160;
                fy -= 120;
                var mmove = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
                sink.OnMouse(Native.WM_MOUSEMOVE, ref mmove);
                Native.GetWindowRect(hwnd, out Native.RECT shrunk);
                Check("按住拖拽：拖回来以后窗口比工作区小（真的在改大小）",
                    shrunk.Width <= work.Width - 100 && shrunk.Height <= work.Height - 80, Fmt(shrunk));
                var mup = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
                sink.OnMouse(Native.WM_RBUTTONUP, ref mup);

                // ---- 假全屏（浏览器 F11 那种）：没最大化但铺满整块显示器 ----
                WaitOutDoubleClick();
                Native.MONITORINFO mi = Native.GetMonitorInfoAt(new Native.POINT(0, 0));
                Native.RECT fmon = mi.rcMonitor;
                Native.SetWindowPos(hwnd, IntPtr.Zero, fmon.Left, fmon.Top, fmon.Width, fmon.Height, 0x0040u);
                Thread.Sleep(120);
                Native.GetWindowRect(hwnd, out Native.RECT full);
                Check("按住拖拽：自检窗口已经铺满整块显示器、但没有最大化",
                    !Native.IsZoomed(hwnd) && Near(full.Left, fmon.Left) && Near(full.Width, fmon.Width), Fmt(full) + " fmon=" + Fmt(fmon) + " target=0x" + sink.TargetForTest.ToString("X") + " hwnd=0x" + hwnd.ToString("X") + " at=" + What(hwnd, fx, fy));
                fx = fmon.Right - 8;
                fy = fmon.Bottom - 8;
                TryOwned(hwnd, ref fx, ref fy, fmon);
                var fdown = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
                bool fstarted = sink.OnMouse(Native.WM_RBUTTONDOWN, ref fdown);
                Native.GetWindowRect(hwnd, out Native.RECT restoredFull);
                Check("按住拖拽：铺满显示器的窗口一开始改大小就先变回普通窗口",
                    fstarted && restoredFull.Width < fmon.Width - 100 && restoredFull.Height < fmon.Height - 100, Fmt(restoredFull));
                fx -= 120;
                fy -= 90;
                var fmove = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
                sink.OnMouse(Native.WM_MOUSEMOVE, ref fmove);
                Native.GetWindowRect(hwnd, out Native.RECT fullResized);
                Check("按住拖拽：变回普通窗口以后继续跟手改大小",
                    fullResized.Width <= restoredFull.Width && fullResized.Height <= restoredFull.Height, Fmt(fullResized));
                var fup = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
                sink.OnMouse(Native.WM_RBUTTONUP, ref fup);
            }

            // ---- Esc：立刻收手 ----
            WaitOutDoubleClick();
            Native.SetWindowPos(hwnd, IntPtr.Zero, 200, 200, 400, 300, 0x0014u);
            Thread.Sleep(60);
            Native.GetWindowRect(hwnd, out start);
            fx = start.Left + 200;
            fy = start.Top + 150;
            var edown = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            sink.OnMouse(Native.WM_LBUTTONDOWN, ref edown);
            fx += 40;
            fy += 30;
            var emove = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            sink.OnMouse(Native.WM_MOUSEMOVE, ref emove);
            Native.GetWindowRect(hwnd, out Native.RECT beforeEsc);
            var esc = new Native.KBDLLHOOKSTRUCT { vkCode = 0x1B, scanCode = 0x01 };
            Check("按住拖拽：Esc 不吞（别的程序还能用它）", !sink.OnKeyboard(true, ref esc));
            Check("按住拖拽：Esc 立刻结束拖动", !sink.IsDragging);
            fx += 300;
            fy += 300;
            var emove2 = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            sink.OnMouse(Native.WM_MOUSEMOVE, ref emove2);
            Native.GetWindowRect(hwnd, out Native.RECT afterEsc);
            Check("按住拖拽：Esc 之后窗口停在原地", Near(afterEsc.Left, beforeEsc.Left) && Near(afterEsc.Top, beforeEsc.Top), Fmt(afterEsc));
            var eup = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            sink.OnMouse(Native.WM_LBUTTONUP, ref eup);

            // ---- Shift：临时把吸附拉到最高档 ----
            WaitOutDoubleClick();
            cfg.AutoSnap = 1;
            Native.SetWindowPos(hwnd, IntPtr.Zero, 200, 200, 400, 300, 0x0014u);
            Thread.Sleep(60);
            Native.GetWindowRect(hwnd, out start);
            fx = start.Left + 200;
            fy = start.Top + 150;
            var sdown = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            sink.OnMouse(Native.WM_LBUTTONDOWN, ref sdown);
            Check("按住拖拽：起拖时吸附档位取配置", sink.SnapForTest == 1, sink.SnapForTest.ToString());
            var shiftDown = new Native.KBDLLHOOKSTRUCT { vkCode = 0x10, scanCode = 0x2A };
            sink.OnKeyboard(true, ref shiftDown);
            Check("按住拖拽：拖的时候按 Shift 拉到最高档", sink.SnapForTest == 3, sink.SnapForTest.ToString());
            var shiftUp = new Native.KBDLLHOOKSTRUCT { vkCode = 0x10, scanCode = 0x2A };
            sink.OnKeyboard(false, ref shiftUp);
            Check("按住拖拽：松开 Shift 回到配置档位", sink.SnapForTest == 1, sink.SnapForTest.ToString());
            var sup = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            sink.OnMouse(Native.WM_LBUTTONUP, ref sup);
            Check("按住拖拽：收尾干净（不在拖动）", !sink.IsDragging);

            // ---- 吸附档位必须跟着配置走（v1.7.118）----
            // 以前 BeginDrag 写的是 `if (_snap == 0) _snap = cfg.AutoSnap`：只要 _snap
            // 曾经是 3（上一次拖动开着吸附，或者按过一次 Shift），把设置改成 0 也不生效。
            // 用户那边看到的就是「吸附关不掉」；自检里发作成「抓右边框竖着拖，宽度自己长 16px」。
            WaitOutDoubleClick();
            cfg.AutoSnap = 0;
            // 先过闸门（抓点归自检窗口），再钉"档位跟着配置走"。
            // 两件事揉在一起时，起手被别的置顶窗口挡掉会伪装成"吸附关不掉"的产品缺陷（v1.7.118 那次的假红）。
            if (!GrabGate(hwnd, fx, fy)) return;
            var snapOffDown = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            sink.OnMouse(Native.WM_LBUTTONDOWN, ref snapOffDown);
            Check("按住拖拽：设置里关掉吸附，下一次起拖立刻不吸附（v1.7.118）",
                sink.SnapForTest == 0, "snap=" + sink.SnapForTest + " 上一步是 3 skip=" + sink.LastBeginSkipForTest);
            var snapOffUp = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            sink.OnMouse(Native.WM_LBUTTONUP, ref snapOffUp);
            WaitOutDoubleClick();
            // 反过来：Shift 按着起拖，就算配置是 0 也照样拉满（hooks.c:958-963）。
            var shiftPre = new Native.KBDLLHOOKSTRUCT { vkCode = 0x10, scanCode = 0x2A };
            sink.OnKeyboard(true, ref shiftPre);
            sink.OnMouse(Native.WM_LBUTTONDOWN, ref snapOffDown);
            Check("按住拖拽：Shift 按着起拖照样拉满吸附档位（配置 0 时也是 3）",
                sink.SnapForTest == 3, "snap=" + sink.SnapForTest);
            sink.OnMouse(Native.WM_LBUTTONUP, ref snapOffUp);
            cfg.AutoSnap = 1;                     // 下面还要用 1，先放回去再松 Shift
            sink.OnKeyboard(false, ref shiftPre);
            Check("按住拖拽：松 Shift 回到配置档位（这次配置是 0 → 1 的复原）",
                sink.SnapForTest == 1, "snap=" + sink.SnapForTest);
            // ---- 写窗口把光标挤走：锚点必须跟着更新，否则补帧定时器会自激 ----
            // 用户报过的严重 bug：在 kelivo 里右键拖右下角，手早就不动了、键也松了，窗口还在一直放大，
            // 只有 Esc 能停。最后一环是 MoveWindow 把光标挤走十几像素，旧代码把这个位移当成新输入，
            // 100ms 后再写一帧、再挤一次 —— 10Hz 自激，屏幕上就是"窗口一直抖"。
            // 注意：这一段会改窗口几何，所以放在所有几何断言之后，避免污染前面那些用例。
            WaitOutDoubleClick();
            Native.SetWindowPos(hwnd, IntPtr.Zero, 200, 200, 400, 300, 0x0014u);
            Thread.Sleep(60);
            Native.GetWindowRect(hwnd, out Native.RECT warp0);
            fx = warp0.Left + 120;
            fy = warp0.Bottom - 4;
            int warpCalls = 0;
            int warpTarget = fy - 11;
            // 这一段同样要先过闸门：抓点归自检窗口，否则「起手不了」会被读成「挤光标把锚点搞坏了」。
            if (!GrabGate(hwnd, fx, fy)) return;
            try
            {
                AltDragSink.CursorProbeForTest = () => new Native.POINT(fx, (warpCalls++ == 0) ? fy : warpTarget);
                var wdown = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
                Check("按住拖拽：右键按在底边能开始改大小（挤光标场景）",
                    sink.OnMouse(Native.WM_RBUTTONDOWN, ref wdown) && sink.IsDragging,
                    "skip=" + sink.LastBeginSkipForTest + " at=" + What(hwnd, fx, fy));
                fy += 60;
                long framesAtMove = sink.FramesWritten;
                var wmove = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
                sink.OnMouse(Native.WM_MOUSEMOVE, ref wmove);
                // 两次探针读数的差就是"被挤走"的 11px；只有真写成功了才需要修锚点。
                // 这一帧没写（窗口没动）本来也不会自激，所以两种都算过。
                Check("按住拖拽：写窗口把光标挤走之后，锚点跟着走", sink.AnchorForTest.Y != fy || sink.FramesWritten == framesAtMove, sink.AnchorForTest.Y + " vs " + fy);
                long warpFrames = sink.FramesWritten;
                Thread.Sleep(260);
                Check("按住拖拽：被挤出来的位移不会变成新的拖动（补帧不再自激）",
                    sink.FramesWritten == warpFrames, (sink.FramesWritten - warpFrames).ToString());
                var wup = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
                sink.OnMouse(Native.WM_RBUTTONUP, ref wup);
            }
            finally
            {
                AltDragSink.CursorProbeForTest = null;
            }

            /* 审计 B 缺陷 2（v1.9.28）：「看门狗重建钩子线程之后，触发键像黏住了」。
             *
             * HookWatchdog 曾经在「线程已退出」分支直接 _hooks.Install()，而 Install() 不广播
             * HooksReinstalled —— sink 于是停在被掐断那一刻的 _alt / _triggerHeld 上，
             * 用户不用按触发键也能拖窗口，一直到他再按一次那个键为止。
             *
             * 这条链路没法用黑盒断言（要先把钩子线程弄死，还会在全机钩子链上造假空窗），
             * 所以钉的是**调用关系**：重建成功 ⇒ Rearm 跑且只跑一次；重建失败 ⇒ 一次都不跑
             * （那正是 HookEngine.Reinstall() 里 `if (flag) RaiseReinstalled();` 的语义）。
             * 接线照抄 HoldDragService（HooksReinstalled += sink.Rearm）；
             * 「装」这一步用 InstallForTest 换掉，不碰全机钩子链。 */
            {
                var releaseSink = new AltDragSink(() => cfg);
                var releaseHooks = new HookEngine(releaseSink);
                releaseHooks.HooksReinstalled += releaseSink.Rearm;
                int rearmsBefore = releaseSink.RearmCount;
                try
                {
                    releaseHooks.InstallForTest = () => true;
                    bool reinstalled = releaseHooks.Reinstall();
                    Check("按住拖拽：重建钩子成功一定让 sink 复位一次（触发键不会黏住）",
                        reinstalled && releaseSink.RearmCount == rearmsBefore + 1);
                    releaseHooks.InstallForTest = () => false;
                    bool failed = releaseHooks.Reinstall();
                    Check("按住拖拽：重建失败时不广播（不白清刚按下的触发状态）",
                        !failed && releaseSink.RearmCount == rearmsBefore + 1);
                }
                finally
                {
                    releaseHooks.InstallForTest = null;
                    releaseHooks.Dispose();
                    releaseSink.Dispose();
                }
            }

            /* 再钉一层：上面那段只证明了「Reinstall ⇒ 广播一次」，但现场坏掉的从来不是
             * Reinstall —— 是**看门狗没有调它**。看门狗「线程已退出」分支曾经直接
             * _hooks.Install()，于是上面那条断言全绿、sink 照样黏键。
             * 这里拿一只没起过线程的引擎（HookThreadAlive 恒 false、ReinstallCount 从 0 起）
             * 走一遍真实的 CheckOnce()，断言它落到「重建」分支并且**走的是会广播的那条路**：
             * 计数 +1 且 Rearm 恰好跑一次。Install 仍由桩替掉，不碰全机钩子链。 */
            {
                var watchdogSink = new AltDragSink(() => cfg);
                var watchdogHooks = new HookEngine(watchdogSink);
                watchdogHooks.HooksReinstalled += watchdogSink.Rearm;
                int rearmBeforeWatchdog = watchdogSink.RearmCount;
                using var watchdog = new HookWatchdog(watchdogHooks);
                try
                {
                    watchdogHooks.InstallForTest = () => true;
                    // 该分支按设计返回 false（"这次没有做 strike 救援"），所以只看计数。
                    watchdog.CheckOnce();
                    Check("按住拖拽：看门狗发现钩子线程没了，走的是会广播的重建路径",
                        watchdogHooks.ReinstallCount == 1 && watchdogSink.RearmCount == rearmBeforeWatchdog + 1,
                        "reinstall=" + watchdogHooks.ReinstallCount + " rearm=" + (watchdogSink.RearmCount - rearmBeforeWatchdog));
                }
                finally
                {
                    watchdogHooks.InstallForTest = null;
                    watchdogHooks.Dispose();
                    watchdogSink.Dispose();
                }
            }

            /* m02540：抬起那一下丢了（钩子被系统摘掉重装 / 安全软件拦 / 前台被抢），
             * 锁存位会留在 1 上，鼠标手势就被永久让路 —— 用户看到的是"按住拖拽用过一次
             * 之后手势全哑、非得重启"。TriggerHeld 现在拿钩子自己记的按下/抬起复核，
             * 确认早松了就自己把旗子放下。 */
            /* 用一只干净的 sink，并且临时摘掉本段测试桩里"假装按着"的那个 TriggerProbeForTest ——
             * 不然复核永远答"按着"，僵尸锁存根本走不到自愈分支。 */
            Func<bool>? latchProbe = AltDragSink.TriggerProbeForTest;
            try
            {
                AltDragSink.TriggerProbeForTest = null;
                var latchSink = new AltDragSink(() => cfg);
                latchSink.FakeTriggerForTest(latch: true, stillDown: true);
                Check("按住拖拽：触发键真按着时 TriggerHeld 仍是 true", latchSink.TriggerHeld);
                latchSink.FakeTriggerForTest(latch: true, stillDown: false);
                Check("按住拖拽：抬起丢了留下的锁存位会自己松开", !latchSink.TriggerHeld);
                Check("按住拖拽：松过一次之后锁存位真的被清掉了", !latchSink.TriggerHeld);
            }
            finally
            {
                AltDragSink.TriggerProbeForTest = latchProbe;
            }

            var enterUp = new Native.KBDLLHOOKSTRUCT { vkCode = 0x0D, scanCode = 0x1C };
            sink.OnKeyboard(false, ref enterUp);
            Check("按住拖拽：松开触发键后 TriggerHeld 归零（手势重新接管）", !sink.TriggerHeld);

            // ---- v1.7.0「吞掉触发键」：真拖一次，前台一个回车都不该收到 ----
            //
            // 用户场景（m01578）：Enter 当触发键，按住它拖窗口时前台对话框先收到一串回车。
            // 打开吞键之后 keydown/keyup 都归我们，只有「按一下就松开、没拖」才补发一次。
            Action<int>? previousSwallowReplay = AltDragSink.ReplayProbeForTest;
            var swallowReplayed = new System.Collections.Generic.List<int>();
            AltDragSink.ReplayProbeForTest = vk => swallowReplayed.Add(vk);
            try
            {
                cfg.SwallowTrigger = true;
                Native.GetWindowRect(hwnd, out Native.RECT live);
                int sx = live.Left + live.Width / 2;
                int sy = live.Top + live.Height / 2;
                if (Native.WindowFromPoint(new Native.POINT(sx, sy)) == hwnd)
                {
                    var swDown = new Native.KBDLLHOOKSTRUCT { vkCode = 0x0D, scanCode = 0x1C };
                    bool swDownEaten = sink.OnKeyboard(true, ref swDown);
                    Check("按住拖拽：打开吞键后触发键按下被吞（前台收不到）", swDownEaten);
                    var swStart = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(sx, sy) };
                    bool swTaken = sink.OnMouse(Native.WM_LBUTTONDOWN, ref swStart) && sink.IsDragging;
                    var swMove = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(sx + 25, sy + 18) };
                    sink.OnMouse(Native.WM_MOUSEMOVE, ref swMove);
                    var swEnd = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(sx + 25, sy + 18) };
                    sink.OnMouse(Native.WM_LBUTTONUP, ref swEnd);
                    var swKeyUp = new Native.KBDLLHOOKSTRUCT { vkCode = 0x0D, scanCode = 0x1C };
                    bool swUpEaten = sink.OnKeyboard(false, ref swKeyUp);
                    Check("按住拖拽：吞键 + 真拖了窗口 → 抬起也吞掉，而且不补发按键",
                        swTaken && swUpEaten && swallowReplayed.Count == 0,
                        "taken=" + swTaken + " upEaten=" + swUpEaten + " replayed=" + string.Join(",", swallowReplayed));
                }
                else
                {
                    Check("按住拖拽：窗口中心被别的窗口压着，跳过吞键拖拽段（这不是失败）", true);
                }
                cfg.SwallowTrigger = false;
            }
            finally
            {
                AltDragSink.ReplayProbeForTest = previousSwallowReplay;
            }
        }
        finally
        {
            AltDragSink.CursorProbeForTest = previousCursor;
            AltDragSink.TriggerProbeForTest = previousTrigger;
            AltDragSink.ButtonProbeForTest = previousButton;
            try { sink?.Dispose(); } catch { }
            try
            {
                if (hwnd != IntPtr.Zero)
                {
                    Native.SetWindowPos(hwnd, Native.HWND_NOTOPMOST, 0, 0, 0, 0, 0x0011u);
                }
                // 拆窗必须回到泵线程（跨线程 DestroyWindow 是空操作，见 CloseProbeWindow）。
                CloseProbeWindow(hwnd);
            }
            catch { }
            try { CoordSpace.Init(); } catch { }
        }
    }

    // ---------------- v1.6.0：长按阈值 + 只认选中的键盘 ----------------

    /// <summary>
    /// 触发键不再「按下就归我」：短按把键还给前台（Enter 还是回车），
    /// 按住超过阈值才算「按住触发键」；设备选择只认选中那台键盘。
    /// </summary>
    private static void TestTriggerHold()
    {
        Func<bool>? previousTrigger = AltDragSink.TriggerProbeForTest;
        Action<int>? previousReplay = AltDragSink.ReplayProbeForTest;
        Func<int, string?>? previousDevice = AltDragSink.DeviceResolver;
        AltDragSink? sink = null;
        try
        {
            var cfg = AppConfig.Parse("");
            cfg.TriggerKey = "K:0x0D";
            cfg.SwallowTrigger = false;
            cfg.TriggerHoldMs = 200;
            cfg.Device = "";
            AltDragSink.TriggerProbeForTest = () => true;

            var replayed = new List<int>();
            AltDragSink.ReplayProbeForTest = vk => replayed.Add(vk);

            sink = new AltDragSink(() => cfg);

            // v1.6.1：触发键永远即时透传 —— 按下这一下不能吞，否则 Enter 就得等 200ms
            // 或者等抬起之后再补发（用户说的「按完过一段延迟才触发」）。
            var down = new Native.KBDLLHOOKSTRUCT { vkCode = 0x0D, scanCode = 0x1C };
            Check("按住拖拽：触发键按下就放行（回车要立刻打出来）", !sink.OnKeyboard(true, ref down));
            Check("按住拖拽：刚按下还没转正（TriggerHeld 仍是 false）", !sink.TriggerHeld);
            var up = new Native.KBDLLHOOKSTRUCT { vkCode = 0x0D, scanCode = 0x1C };
            Check("按住拖拽：触发键抬起也放行", !sink.OnKeyboard(false, ref up));
            CheckEqual("按住拖拽：短按不再补发按键（前台早收到了，补发就是两个回车）", string.Join(",", replayed), "");
            Check("按住拖拽：短按之后没有进入按住状态", !sink.TriggerHeld);

            // 长按：按够阈值转正；松开归零。
            var down2 = new Native.KBDLLHOOKSTRUCT { vkCode = 0x0D, scanCode = 0x1C };
            sink.OnKeyboard(true, ref down2);
            Check("按住拖拽：阈值内还是 pending", !sink.TriggerHeld);
            Thread.Sleep(320);
            Check("按住拖拽：按住超过 200ms 就转成按住状态", sink.TriggerHeld);
            var up2 = new Native.KBDLLHOOKSTRUCT { vkCode = 0x0D, scanCode = 0x1C };
            sink.OnKeyboard(false, ref up2);
            Check("按住拖拽：长按松开之后 TriggerHeld 归零", !sink.TriggerHeld);
            CheckEqual("按住拖拽：长按松开不补发按键（那是在按住，不是在打字）", replayed.Count, 0);

            // 自动重复（按住不放，系统一遍遍发 keydown）不能把阈值重新数一遍，
            // 否则按住不放永远转正不了 —— v1.6.0「按住 Enter 点左右键没反应」就是它。
            var rep1 = new Native.KBDLLHOOKSTRUCT { vkCode = 0x0D, scanCode = 0x1C };
            sink.OnKeyboard(true, ref rep1);
            Thread.Sleep(120);
            var rep2 = new Native.KBDLLHOOKSTRUCT { vkCode = 0x0D, scanCode = 0x1C };
            Check("按住拖拽：自动重复的第二次按下也放行", !sink.OnKeyboard(true, ref rep2));
            Thread.Sleep(160);
            Check("按住拖拽：自动重复不重新计时（总共 280ms 早该转正）", sink.TriggerHeld);
            var repUp = new Native.KBDLLHOOKSTRUCT { vkCode = 0x0D, scanCode = 0x1C };
            sink.OnKeyboard(false, ref repUp);
            Check("按住拖拽：自动重复那一轮松开也能收尾", !sink.TriggerHeld);

            /* ---- v1.7.1：自动重复不能把「已经转正」的那次按压重新打回长按计时 ----
             *
             * 现场（holddrag.log）就是这个形状：只有一串「触发键已按住」，既没有「已松开」
             * 也没有「接管」—— 用户按住了触发键，可鼠标点击全被无声拦掉。原因链：
             *   1) ArmTrigger 转正时会把 _triggerPending 清掉；
             *   2) 自动重复的下一次 keydown 于是又开了一轮 200ms 计时（旧代码只看 pending）；
             *   3) 用户松手时 pending 正醒着 → 抬起那一段把它当"短按"直接 return，
             *      _alt / _triggerHeld 留在 1 上：钩子记的是"已松开"，于是之后每一次
             *      mousedown 都在 BeginDrag 的「触发键复查」那一关被拦掉。
             * 现在 (2) 被闸掉、(3) 改成一定放状态 —— 两条分别钉住。 */
            var holdDown = new Native.KBDLLHOOKSTRUCT { vkCode = 0x0D, scanCode = 0x1C };
            sink.OnKeyboard(true, ref holdDown);
            Thread.Sleep(320);
            Check("按住拖拽：按住够阈值就转正（自动重复之前）", sink.TriggerHeld && sink.ArmedForTest,
                "held=" + sink.TriggerHeld + " armed=" + sink.ArmedForTest);
            for (int i = 0; i < 4; i++)
            {
                var repeatDown = new Native.KBDLLHOOKSTRUCT { vkCode = 0x0D, scanCode = 0x1C };
                sink.OnKeyboard(true, ref repeatDown);
            }
            Check("按住拖拽：自动重复不会把已经转正的按压重新打回长按计时（v1.7.1）",
                !sink.PendingForTest, "pending=" + sink.PendingForTest + " armed=" + sink.ArmedForTest);
            var holdUp = new Native.KBDLLHOOKSTRUCT { vkCode = 0x0D, scanCode = 0x1C };
            sink.OnKeyboard(false, ref holdUp);
            Check("按住拖拽：按住一阵再松开一定放掉按住状态（不留下让后续点击全被拦的锁存位）",
                !sink.TriggerHeld && !sink.ArmedForTest && !sink.PendingForTest,
                "held=" + sink.TriggerHeld + " armed=" + sink.ArmedForTest + " pending=" + sink.PendingForTest);

            /* ---- v1.7.1：鼠标钩子的「装/卸」请求成对 ----
             *
             * 鼠标钩子是按需装的（不拖的时候必须卸着）。但 CancelPendingTrigger 末尾曾经有一句
             * 无条件的 WantMouseHook(false)，它绕过了 `_alt` 这道闸 —— 短按（或任何一次取消）
             * 都可能把刚装上的钩子卸掉，而钩子不在链上就等于"这一下点击根本进不来"，
             * 用户看到的是「按住触发键点鼠标完全没反应」。这里直接盯请求序列。 */
            var wants = new List<bool>();
            var hookSink = new AltDragSink(() => cfg, w => { lock (wants) wants.Add(w); });
            try
            {
                var pressDown = new Native.KBDLLHOOKSTRUCT { vkCode = 0x0D, scanCode = 0x1C };
                hookSink.OnKeyboard(true, ref pressDown);
                Check("按住拖拽：按下触发键就请求鼠标钩子（兜底点击要靠它）", wants.Count > 0 && wants[0],
                    string.Join(",", wants));
                var pressUp = new Native.KBDLLHOOKSTRUCT { vkCode = 0x0D, scanCode = 0x1C };
                hookSink.OnKeyboard(false, ref pressUp);
                Check("按住拖拽：短按之后把鼠标钩子请求撤回（不常驻在钩子链头）",
                    wants.Count > 0 && !wants[wants.Count - 1], string.Join(",", wants));
                Check("按住拖拽：短按也不会留下按住状态", !hookSink.TriggerHeld && !hookSink.ArmedForTest,
                    "held=" + hookSink.TriggerHeld + " armed=" + hookSink.ArmedForTest);
            }
            finally
            {
                try { hookSink.Dispose(); } catch { }
            }

            // 阈值 0 = 老行为：按下立刻算按住，留给不想等的人。
            cfg.TriggerHoldMs = 0;
            var down3 = new Native.KBDLLHOOKSTRUCT { vkCode = 0x0D, scanCode = 0x1C };
            sink.OnKeyboard(true, ref down3);
            Check("按住拖拽：阈值设 0 就是按下即生效", sink.TriggerHeld);
            var up3 = new Native.KBDLLHOOKSTRUCT { vkCode = 0x0D, scanCode = 0x1C };
            sink.OnKeyboard(false, ref up3);

            // ---- v1.7.0「吞掉触发键」----
            // 打开后：keydown 不给前台；这一下没起拖（短按）就在抬起时补发一次完整的按键。
            // 关着的时候（上面那一整段）行为必须是老样子：放行、不补发。
            cfg.SwallowTrigger = true;
            cfg.TriggerHoldMs = 200;
            replayed.Clear();
            var swDown = new Native.KBDLLHOOKSTRUCT { vkCode = 0x0D, scanCode = 0x1C };
            Check("按住拖拽：吞键打开后触发键按下被吞（前台收不到）", sink.OnKeyboard(true, ref swDown));
            Check("按住拖拽：吞键的按下不立刻补发（抬起才知道是短按还是拖）", replayed.Count == 0);
            var swUp = new Native.KBDLLHOOKSTRUCT { vkCode = 0x0D, scanCode = 0x1C };
            Check("按住拖拽：吞键打开后抬起也被吞", sink.OnKeyboard(false, ref swUp));
            CheckEqual("按住拖拽：吞键 + 短按 → 抬起补发一次回车", string.Join(",", replayed), "13");
            Check("按住拖拽：同一次按压只补一次（不留两个回车）", replayed.Count == 1, replayed.Count.ToString());

            // 长按但一直没按鼠标：仍然只补一次 —— 用户的 Enter 不能因为我们吞了它而消失。
            replayed.Clear();
            var heldDown = new Native.KBDLLHOOKSTRUCT { vkCode = 0x0D, scanCode = 0x1C };
            Check("按住拖拽：吞键下按下照旧被吞", sink.OnKeyboard(true, ref heldDown));
            Thread.Sleep(320);
            Check("按住拖拽：吞键 + 按住超过阈值照旧转正", sink.TriggerHeld);
            var heldUp = new Native.KBDLLHOOKSTRUCT { vkCode = 0x0D, scanCode = 0x1C };
            bool heldUpEaten = sink.OnKeyboard(false, ref heldUp);
            Check("按住拖拽：吞键 + 长按没拖 → 抬起补发一次，TriggerHeld 归零",
                heldUpEaten && !sink.TriggerHeld && replayed.Count == 1,
                "up=" + heldUpEaten + " held=" + sink.TriggerHeld + " replayed=" + string.Join(",", replayed));
            cfg.SwallowTrigger = false;
            // 后面的设备用例依赖「按下即接管」（阈值 0），把这一段改过的阈值还回去。
            cfg.TriggerHoldMs = 0;

            // 设备：只认选中那台键盘；解析不出来一律放行。
            cfg.Device = "kb:aaa";
            AltDragSink.DeviceResolver = _ => "kb:bbb";
            var down4 = new Native.KBDLLHOOKSTRUCT { vkCode = 0x0D, scanCode = 0x1C };
            Check("按住拖拽：别的键盘按 Enter 不接管", !sink.OnKeyboard(true, ref down4));
            sink.WaitDeviceResolvedForTest();
            Check("按住拖拽：被别的键盘按了也不进入按住状态", !sink.TriggerHeld);

            // 先松开再按：设备结论是「在按下那一刻去解析」的，一直按着不放不会重新解析。
            var up4 = new Native.KBDLLHOOKSTRUCT { vkCode = 0x0D, scanCode = 0x1C };
            sink.OnKeyboard(false, ref up4);

            AltDragSink.DeviceResolver = _ => "kb:AAA";
            var down5 = new Native.KBDLLHOOKSTRUCT { vkCode = 0x0D, scanCode = 0x1C };
            sink.OnKeyboard(true, ref down5);
            Check("按住拖拽：选中的那台键盘按 Enter 就接管（键名不分大小写）", sink.WaitHeldForTest(true), sink.TriggerHeld.ToString());
            var up5 = new Native.KBDLLHOOKSTRUCT { vkCode = 0x0D, scanCode = 0x1C };
            sink.OnKeyboard(false, ref up5);

            AltDragSink.DeviceResolver = _ => null;
            var down6 = new Native.KBDLLHOOKSTRUCT { vkCode = 0x0D, scanCode = 0x1C };
            sink.OnKeyboard(true, ref down6);
            Check("按住拖拽：设备解析不出来时放行（不把人挡在门外）", sink.WaitHeldForTest(true), sink.TriggerHeld.ToString());
            var up6 = new Native.KBDLLHOOKSTRUCT { vkCode = 0x0D, scanCode = 0x1C };
            sink.OnKeyboard(false, ref up6);

            cfg.Device = "";
            var down7 = new Native.KBDLLHOOKSTRUCT { vkCode = 0x0D, scanCode = 0x1C };
            sink.OnKeyboard(true, ref down7);
            Check("按住拖拽：设备留空 = 所有键盘都算", sink.TriggerHeld);
            var up7 = new Native.KBDLLHOOKSTRUCT { vkCode = 0x0D, scanCode = 0x1C };
            sink.OnKeyboard(false, ref up7);

            // v1.6.1：设备可以勾多台（';' 分隔），勾上的任意一台都算。
            cfg.Device = "kb:bbb;kb:ccc";
            AltDragSink.DeviceResolver = _ => "kb:ccc";
            var down8 = new Native.KBDLLHOOKSTRUCT { vkCode = 0x0D, scanCode = 0x1C };
            sink.OnKeyboard(true, ref down8);
            Check("按住拖拽：勾了两台键盘，第二台按 Enter 也接管", sink.WaitHeldForTest(true), sink.TriggerHeld.ToString());
            var up8 = new Native.KBDLLHOOKSTRUCT { vkCode = 0x0D, scanCode = 0x1C };
            sink.OnKeyboard(false, ref up8);

            AltDragSink.DeviceResolver = _ => "kb:ddd";
            var down9 = new Native.KBDLLHOOKSTRUCT { vkCode = 0x0D, scanCode = 0x1C };
            sink.OnKeyboard(true, ref down9);
            sink.WaitDeviceResolvedForTest();
            Check("按住拖拽：没勾的键盘按 Enter 一概不认", !sink.TriggerHeld);
            var up9 = new Native.KBDLLHOOKSTRUCT { vkCode = 0x0D, scanCode = 0x1C };
            sink.OnKeyboard(false, ref up9);

            CheckEqual("按住拖拽：多选设备往返保住两台（顺序也不动）",
                AppConfig.JoinDevices(AppConfig.SplitDevices(" kb:bbb ;; kb:ccc ")), "kb:bbb;kb:ccc");
            CheckEqual("按住拖拽：多选设备去重不分大小写（留先出现的那条）",
                AppConfig.JoinDevices(AppConfig.SplitDevices("kb:aaa;kb:BBB;kb:bbb")), "kb:aaa;kb:BBB");
            Check("按住拖拽：设备列表为空放行任何键盘", AppConfig.DeviceAllowed("", "kb:x"));
            Check("按住拖拽：设备列表为空、解析结果也为空照样放行", AppConfig.DeviceAllowed(null, null));
            Check("按住拖拽：多选命中不挑大小写", AppConfig.DeviceAllowed("kb:a;kb:b", "KB:B"));
            Check("按住拖拽：多选全不命中就拦住", !AppConfig.DeviceAllowed("kb:a;kb:b", "kb:c"));
            Check("按住拖拽：解析不出是哪台键盘时放行", AppConfig.DeviceAllowed("kb:a", null));

            /* 三态（v1.6.5）：留空＝所有键盘、清单＝只认这几台、none＝一台都不认。
             * 关键是不能让"取消完最后一台"又退回空串 —— 那等于所有键盘，
             * 方框会全部打回来（用户看到的"勾擦不掉"就是这个）。 */
            Check("按住拖拽：设备三态的空串＝所有键盘", AppConfig.DeviceScopeIsAll(""));
            Check("按住拖拽：设备三态的 none＝一台都不认",
                AppConfig.DeviceScopeIsNone(AppConfig.NoDevice) && !AppConfig.DeviceScopeIsAll(AppConfig.NoDevice));
            Check("按住拖拽：设备三态 none 谁都不放行", !AppConfig.DeviceAllowed(AppConfig.NoDevice, "kb:a"));
            Check("按住拖拽：设备三态 none 连解析不出设备的按键也不放行",
                !AppConfig.DeviceAllowed(AppConfig.NoDevice, null));
            CheckEqual("按住拖拽：勾「所有键盘」写回留空",
                AppConfig.ApplyDeviceToggle("kb:a;kb:b", "", true, new[] { "kb:a", "kb:b" }), "");
            CheckEqual("按住拖拽：取消「所有键盘」写回 none",
                AppConfig.ApplyDeviceToggle("", "", false, new[] { "kb:a" }), AppConfig.NoDevice);
            CheckEqual("按住拖拽：所有键盘下单独勾一台＝只认这一台",
                AppConfig.ApplyDeviceToggle("", "kb:b", true, new[] { "kb:a", "kb:b" }), "kb:b");
            CheckEqual("按住拖拽：所有键盘下取消一台＝其余转成显式清单",
                AppConfig.ApplyDeviceToggle("", "kb:a", false, new[] { "kb:a", "kb:b", "kb:c" }), "kb:b;kb:c");
            CheckEqual("按住拖拽：清单里再加一台",
                AppConfig.ApplyDeviceToggle("kb:a", "kb:b", true, new[] { "kb:a", "kb:b" }), "kb:a;kb:b");
            CheckEqual("按住拖拽：取消完最后一台＝none（不会退回所有键盘）",
                AppConfig.ApplyDeviceToggle("kb:a", "kb:a", false, new[] { "kb:a" }), AppConfig.NoDevice);
            CheckEqual("按住拖拽：设备名单的日志说法",
                AppConfig.DeviceLabel("") + "|" + AppConfig.DeviceLabel(AppConfig.NoDevice) + "|" + AppConfig.DeviceLabel("kb:a;kb:b"),
                "所有键盘|未勾选任何键盘|kb:a；kb:b");
        }
        finally
        {
            AltDragSink.TriggerProbeForTest = previousTrigger;
            AltDragSink.ReplayProbeForTest = previousReplay;
            AltDragSink.DeviceResolver = previousDevice;
            try { sink?.Dispose(); } catch { }
        }
    }
    // ---------------- 全局暂停（标题栏的「暂停」）：钩子连装都不装 ----------------

    private static void TestHoldDragPause()
    {
        var settings = new AppSettings { HoldDragEnabled = true };
        using var service = new HoldDragService(() => settings);
        service.ApplySettings();
        Check("全局暂停：开关是开着的时候钩子装上了", service.Installed);

        service.Suspended = true;
        Check("全局暂停：按住拖拽的钩子被卸下", !service.Installed);
        Check("全局暂停：设置里的开关没被改（恢复时照原样装回来）", settings.HoldDragEnabled);

        service.Suspended = false;
        Check("全局暂停：恢复后钩子照原样装回来", service.Installed);

        settings.HoldDragEnabled = false;
        service.ApplySettings();
        Check("全局暂停：页面开关关掉之后照样卸下", !service.Installed);

        service.Suspended = true;
        service.Suspended = false;
        Check("全局暂停：开关是关的时候恢复也不会硬装上", !service.Installed);
    }

    // ---------------- 同步写 + 事件计数抽帧 + MOVE_TIMER 补帧 ----------------

    /// <summary>
    /// 「跟手」这一组，全部照 altdrag 的 hooks.c 钉：
    ///
    /// 1) **同步写**（hooks.c:927）：OnMouse(WM_MOUSEMOVE) 返回的那一刻，窗口必须已经在新位置。
    ///    v1.3.1 曾把写窗口挪进一条独立的写入线程 —— 窗口永远落后一到两帧，"不跟手"就是从那儿来的。
    /// 2) **事件计数抽帧**（hooks.c:1115-1135）：MoveRate=2 时第一个事件不写、第二个才写。
    ///    不是时间片、不是队列合并，就是数事件。
    /// 3) **MOVE_TIMER 补帧**（hooks.c:1999-2008）：光标动了、事件却没送来（被系统合并掉）才补一帧；
    ///    光标不动就一帧都不写（空闲不出帧 —— 松手之后帧数不涨靠的就是它）。
    /// </summary>
    private static void TestHoldDragSync()
    {
        // 同一块屏幕上的置顶靶窗：跟 TestHoldDragLive 排队（见 ScreenGate）。
        using var screenGate = ScreenGate.Take();
        nint hwnd = IntPtr.Zero;
        var ready = new ManualResetEventSlim(initialState: false);
        var pump = new Thread(() =>
        {
            hwnd = Native.CreateWindowExW(0u, "STATIC", "inputplus-holddrag-sync", 0x00CF0000u,
                200, 200, 400, 300, IntPtr.Zero, IntPtr.Zero, Native.GetModuleHandleW(null), IntPtr.Zero);
            ready.Set();
            Native.MSG msg;
            while (Native.GetMessageW(out msg, IntPtr.Zero, 0u, 0u) > 0)
            {
                Native.DispatchMessageW(ref msg);
            }
        });
        pump.IsBackground = true;
        pump.Start();
        ready.Wait(3000);
        if (hwnd == IntPtr.Zero)
        {
            Check("同步写：自检窗口建不出来（跳过）", true, "CreateWindowEx 返回 0");
            return;
        }

        CoordSpace.SetScaleForTest(1.0);
        Native.SetWindowPos(hwnd, IntPtr.Zero, 200, 200, 400, 300, 0x0040u);
        Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0, 0x0011u);
        Thread.Sleep(80);
        Native.GetWindowRect(hwnd, out Native.RECT start);

        var cfg = AppConfig.Parse("");
        cfg.TriggerKey = "K:0x0D";
        cfg.TriggerHoldMs = 0;
        cfg.SwallowTrigger = false;
        cfg.ActionLeft = Actions.Move;
        cfg.ActionRight = Actions.Resize;
        cfg.ActionMiddle = Actions.Nothing;
        cfg.AutoSnap = 0;
        cfg.AeroSnap = false;
        cfg.AutoRemaximize = 0;
        cfg.AutoFocus = false;
        cfg.MoveRate = 1;
        cfg.ResizeRate = 1;

        bool previousInline = AltDragSink.InlineWriteForTest;
        Func<Native.POINT?>? previousCursor = AltDragSink.CursorProbeForTest;
        Func<bool>? previousTrigger = AltDragSink.TriggerProbeForTest;

        /* ---- 账本自保：⑤/⑥ 要"干净账本"才能验，但不许因此销毁用户的账 ----
         *
         * ⑤ 和 ⑥ 起手都会 `DragOpacityLedger.Delete()`（不干净的话"首行断言"会验到上一次的
         * 内容 / 救援用例会读到别人的行）。可是在**没隔离的数据目录**里跑全量自检时，
         * 盘上那份账本可能是用户机器上一次崩溃遗留、**还没救成**的那笔 —— 它对应的窗口
         * 此刻还是半透明的，删了就等于让 `--reset-opacity` 永远救不回来（v1.9.27 的形态）。
         *
         * 所以：起手把原文备份到内存，整段跑完在 finally 原样写回；本来没有就保证不留
         * （`Delete()` 那一支）。写回失败走一条 `Check(..., false, ex)` —— **不许静默成功**，
         * 否则"备份没还回去"这件事会以"用例全绿"的样子混过去。
         *
         * 备份读在 `try` 之前、也在任何 `Delete()` 之前：真读不出来就当场抛（红），
         * 而那时盘上那笔账**一个字节都没动过**。 */
        bool hadLedger = System.IO.File.Exists(DragOpacityLedger.LedgerPath);
        string savedLedger = hadLedger ? System.IO.File.ReadAllText(DragOpacityLedger.LedgerPath) : string.Empty;

        using var sink = new AltDragSink(() => cfg);
        try
        {
            // 松手那一帧的补写跳过：自检里的光标是假的，别拿它算几何。
            AltDragSink.InlineWriteForTest = true;
            int fx = start.Left + 200;
            int fy = start.Top + 150;
            AltDragSink.CursorProbeForTest = () => new Native.POINT(fx, fy);
            AltDragSink.TriggerProbeForTest = () => true;
            static bool Near(int a, int b) => Math.Abs(a - b) <= 2;

            var down = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            Check("同步写：按下当场接管", sink.OnMouse(Native.WM_LBUTTONDOWN, ref down));

            // ① 同步写：事件一返回，窗口就在新位置（没有队列、没有写线程）。
            long framesBefore = sink.FramesWritten;
            fx += 60;
            fy += 40;
            var move = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            var watch = System.Diagnostics.Stopwatch.StartNew();
            sink.OnMouse(Native.WM_MOUSEMOVE, ref move);
            watch.Stop();
            Native.GetWindowRect(hwnd, out Native.RECT immediate);
            Check("同步写：鼠标回调返回时窗口已经在新位置（不落后任何一帧）",
                Near(immediate.Left, start.Left + 60) && Near(immediate.Top, start.Top + 40),
                immediate.Left + "," + immediate.Top + " 期望 " + (start.Left + 60) + "," + (start.Top + 40));
            Check("同步写：一个事件写一帧", sink.FramesWritten == framesBefore + 1,
                sink.FramesWritten + " vs " + (framesBefore + 1));
            Check("同步写：回调耗时没有被别的线程拖住", watch.ElapsedMilliseconds <= 200, watch.ElapsedMilliseconds + "ms");

            // ② 事件计数抽帧：MoveRate=2，第一个事件不写、第二个才写。
            cfg.MoveRate = 2;
            framesBefore = sink.FramesWritten;
            int baseLeft = immediate.Left;
            fx += 25;
            var m1 = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            sink.OnMouse(Native.WM_MOUSEMOVE, ref m1);
            Native.GetWindowRect(hwnd, out Native.RECT afterFirst);
            Check("抽帧：MoveRate=2 时第一个事件不写窗口",
                sink.FramesWritten == framesBefore && Near(afterFirst.Left, baseLeft),
                sink.FramesWritten + " vs " + framesBefore + " 左=" + afterFirst.Left);
            fx += 25;
            var m2 = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            sink.OnMouse(Native.WM_MOUSEMOVE, ref m2);
            Native.GetWindowRect(hwnd, out Native.RECT afterSecond);
            Check("抽帧：第二个事件当场写到最新坐标（数事件，不是时间片）",
                sink.FramesWritten == framesBefore + 1 && Near(afterSecond.Left, baseLeft + 50),
                sink.FramesWritten + " vs " + (framesBefore + 1) + " 左=" + afterSecond.Left + " 期望 " + (baseLeft + 50));

            // ③ MOVE_TIMER 补帧：光标动了、事件却没送来（被系统合并 / 钩子漏掉）。
            cfg.MoveRate = 1;
            framesBefore = sink.FramesWritten;
            int target = afterSecond.Left + 37;
            fx += 37;
            long deadline = Environment.TickCount64 + 900;
            Native.RECT later;
            do
            {
                Thread.Sleep(10);
                Native.GetWindowRect(hwnd, out later);
            }
            while (Environment.TickCount64 < deadline && !Near(later.Left, target));
            Check("补帧：事件被合并掉时 MOVE_TIMER 把窗口补到位（hooks.c:2003）",
                Near(later.Left, target), later.Left + " 期望 " + target);
            Check("补帧：补完就停（光标没再动，不多写）",
                sink.FramesWritten >= framesBefore + 1 && sink.FramesWritten <= framesBefore + 2,
                sink.FramesWritten + " vs " + (framesBefore + 1));

            // ④ 空闲不出帧。
            long settled = sink.FramesWritten;
            Thread.Sleep(320);
            Check("空闲：光标不动就一帧都不写（定时器只在 prevpt != pt 时 MouseMove）",
                sink.FramesWritten == settled, sink.FramesWritten + " vs " + settled);

            var up = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            sink.OnMouse(Native.WM_LBUTTONUP, ref up);
            Check("松手：拖动状态清掉", !sink.IsDragging);
            settled = sink.FramesWritten;
            Thread.Sleep(220);
            Check("松手之后定时器收工，不再刷目标窗口", sink.FramesWritten == settled,
                sink.FramesWritten + " vs " + settled);

            /* ======================================================================
             * ⑤ 拖动半透明（AltSnap [General] MoveTrans / hooks.c:632-666）—— 接线断言
             *
             * 为什么在这里用**真窗口 + 假光标**验，而不是只验纯函数（那些在
             * TestHoldDragConfig 里）：这四条要钉住的是"接线点选对了没有"，纯函数永远绿。
             * 尤其第 2 条（触发键还按着也要还原）—— 那正是上游 `hooks.c:3343` 那个
             * "漏还原"的形态，只有把 EndDrag 走一遍才看得出来。
             *
             * 每个用例一只**新 sink**：双击判定用的是 sink 自己的 _clickTick
             * （BeginDrag 里 `_clickTick = TickCount64`），同一只 sink 上两次按下
             * 间隔小于 GetDoubleClickTime() 会被当成双击 → 靶窗被最大化，几何全乱。
             * 换新 sink（_clickTick=0）就走不到那条分支，不依赖等满双击时间窗。
             * ==================================================================== */

            // 靶窗在原有用例里被拖过，抓点按**当前矩形**重算（写死会落到窗口外）。
            Native.GetWindowRect(hwnd, out Native.RECT opRect);
            fx = opRect.Left + 40;
            fy = opRect.Top + 40;
            cfg.MoveTrans = 180;   // 有效区间中段：和 215/175/135/90 那四档都不撞
            string ledger = DragOpacityLedger.LedgerPath;
            DragOpacityLedger.Delete();   // 起手先清干净：残留会让"首行断言"验到上一次的内容
            // （用户原来那笔账已在 `try` 之前备份成 savedLedger，finally 里原样写回）

            // ---- ① 按下压到 180、松手还原（含账本进出）----
            using (var opacity = new AltDragSink(() => cfg))
            {
                var opDown = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
                bool opTaken = opacity.OnMouse(Native.WM_LBUTTONDOWN, ref opDown);
                Check("拖动半透明：按住触发键 + 左键按下能起手", opTaken, "skip=" + opacity.LastBeginSkipForTest);
                if (opTaken)
                {
                    long exDown = Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE);
                    bool probedDown = Native.GetLayeredWindowAttributes(hwnd, out _, out byte alphaDown, out uint flagsDown);
                    Check("拖动半透明：按下就把窗口压到 180（加了 WS_EX_LAYERED，alpha 读到 180）",
                        (exDown & Native.WS_EX_LAYERED) != 0 && probedDown
                        && (flagsDown & Native.LWA_ALPHA) != 0 && alphaDown == 180,
                        "ex=0x" + exDown.ToString("X") + " probed=" + probedDown + " alpha=" + alphaDown);

                    // 账本：Apply 是「先写盘、再改窗口」，所以这一刻文件里必须已经有本窗口那一行。
                    string[] ledgerLines = System.IO.File.Exists(ledger)
                        ? System.IO.File.ReadAllLines(ledger) : Array.Empty<string>();
                    bool ledgerFirst = ledgerLines.Length > 0
                        && DragOpacityLedger.TryParseLine(ledgerLines[0], out nint ledgerHwnd, out uint ledgerPid,
                            out bool ledgerLayered, out byte ledgerAlpha)
                        && ledgerHwnd == hwnd && ledgerPid == (uint)Environment.ProcessId
                        && !ledgerLayered && ledgerAlpha == 255;
                    Check("拖动半透明：账本首行 = 0x{hwnd}:pid:0:255（进程被杀之后靠它救）", ledgerFirst,
                        ledgerLines.Length == 0 ? "账本文件不存在或为空" : ledgerLines[0]);

                    /* 松手。这一笔**从来没有发过 keyup**，所以 `_alt` 还是 true ——
                     * EndDrag 里 `if (!_alt)` 那个分支不会走 ResetDragState。
                     * 还原必须写在那个 if **之前**，否则这里就是"窗口永久半透明"。 */
                    var opUp = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
                    opacity.OnMouse(Native.WM_LBUTTONUP, ref opUp);
                    long exUp = Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE);
                    Check("拖动半透明：松手 → WS_EX_LAYERED 位被摘掉（我们加的那一位必须还回去）",
                        (exUp & Native.WS_EX_LAYERED) == 0, "ex=0x" + exUp.ToString("X"));
                    Check("拖动半透明：触发键还按着（_alt=true）也照样还原 —— _state 还在但窗口已归位",
                        opacity.ArmedForTest && opacity.StateForTest != null,
                        "armed=" + opacity.ArmedForTest + " state=" + (opacity.StateForTest != null));
                    Check("拖动半透明：还原之后账本文件被删掉", !System.IO.File.Exists(ledger));
                }
            }

            // ---- ② 本来就半透明的窗口：原始 alpha 必须原样写回去（上游 bug ② 的反例）----
            // 先手工把它做成分层 + alpha 140（等价于用户开着 "半透明" 效果的窗口）。
            Native.SetWindowLong(hwnd, Native.GWL_EXSTYLE,
                Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE) | Native.WS_EX_LAYERED);
            Native.SetLayeredWindowAttributes(hwnd, 0u, 140, Native.LWA_ALPHA);
            using (var layeredSink = new AltDragSink(() => cfg))
            {
                var layDown = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
                bool layTaken = layeredSink.OnMouse(Native.WM_LBUTTONDOWN, ref layDown);
                Check("拖动半透明（原本半透明）：能起手", layTaken, "skip=" + layeredSink.LastBeginSkipForTest);
                if (layTaken)
                {
                    Native.GetLayeredWindowAttributes(hwnd, out _, out byte layAlpha, out _);
                    Check("拖动半透明（原本半透明）：拖动中压到 180", layAlpha == 180, layAlpha.ToString());
                    string[] layLines = System.IO.File.Exists(ledger)
                        ? System.IO.File.ReadAllLines(ledger) : Array.Empty<string>();
                    bool layLedger = layLines.Length > 0
                        && DragOpacityLedger.TryParseLine(layLines[0], out _, out _, out bool layFlag, out byte layBefore)
                        && layFlag && layBefore == 140;
                    Check("拖动半透明（原本半透明）：账本记的是 layered=1、原始 alpha=140",
                        layLedger, layLines.Length == 0 ? "账本文件不存在或为空" : layLines[0]);

                    var layUp = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
                    layeredSink.OnMouse(Native.WM_LBUTTONUP, ref layUp);
                    bool layProbe = Native.GetLayeredWindowAttributes(hwnd, out _, out byte layBack, out _);
                    long layEx = Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE);
                    Check("拖动半透明（原本半透明）：松手后 alpha 回到 140（原始那一档没被丢掉）",
                        layProbe && layBack == 140, "probed=" + layProbe + " alpha=" + layBack);
                    Check("拖动半透明（原本半透明）：WS_EX_LAYERED 是**人家的**位，不许摘",
                        (layEx & Native.WS_EX_LAYERED) != 0, "ex=0x" + layEx.ToString("X"));
                }
            }
            // 收拾：把靶窗还原成"不分层"的干净状态，后面的用例才不是靠运气。
            Native.SetLayeredWindowAttributes(hwnd, 0u, 255, Native.LWA_ALPHA);
            Native.SetWindowLong(hwnd, Native.GWL_EXSTYLE,
                Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE) & ~Native.WS_EX_LAYERED);

            // ---- ③ Dispose（程序正常退出）也是兜底还原路径之一 ----
            {
                var dying = new AltDragSink(() => cfg);
                var dieDown = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
                bool dieTaken = dying.OnMouse(Native.WM_LBUTTONDOWN, ref dieDown);
                Native.GetLayeredWindowAttributes(hwnd, out _, out byte dieAlpha, out _);
                Check("拖动半透明（Dispose）：拖动中确实压到 180", dieTaken && dieAlpha == 180,
                    "taken=" + dieTaken + " alpha=" + dieAlpha);
                // 不发 mouseup，直接 Dispose：等价于用户拖到一半程序退出。
                dying.Dispose();
                long dieEx = Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE);
                Check("拖动半透明（Dispose）：退出时还原，不留半透明窗口",
                    (dieEx & Native.WS_EX_LAYERED) == 0, "ex=0x" + dieEx.ToString("X"));
                Check("拖动半透明（Dispose）：账本也被清掉", !System.IO.File.Exists(ledger));
            }

            // ---- ④ 非移动动作（最小化）不许把窗口变半透明 ----
            // 这条钉的是接线点的**位置**：Apply 写在
            // `if (action != CodeMove && action != CodeResize) return true;` 之后，
            // 所以最小化 / 居中 / 置顶 / 关闭 都在它之前就 return 了（上游也只在 MOUVEMENT 分支里调）。
            {
                string previousLeft = cfg.ActionLeft;
                cfg.ActionLeft = Actions.Minimize;
                long exBefore = Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE);
                var minSink = new AltDragSink(() => cfg);
                var minDown = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
                bool minTaken = minSink.OnMouse(Native.WM_LBUTTONDOWN, ref minDown);
                long exAfter = Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE);
                Check("拖动半透明：最小化动作仍然接管了这一下（吞掉点击，原版同样吞）", minTaken,
                    "skip=" + minSink.LastBeginSkipForTest);
                Check("拖动半透明：最小化不改窗口的分层属性（WS_EX_LAYERED 一个字节都没动）",
                    (exAfter & Native.WS_EX_LAYERED) == (exBefore & Native.WS_EX_LAYERED)
                    && (exAfter & Native.WS_EX_LAYERED) == 0,
                    "before=0x" + exBefore.ToString("X") + " after=0x" + exAfter.ToString("X"));
                Check("拖动半透明：最小化不会留账本", !System.IO.File.Exists(ledger));
                minSink.Dispose();
                Native.ShowWindow(hwnd, Native.SW_RESTORE);
                cfg.ActionLeft = previousLeft;
            }

            /* ---- ⑤ 判据 4 走真实入口：颜色键窗口不许碰 ----
             *
             * 环境自保（诚实说明覆盖范围）：判据 3 的"<c>GetLayeredWindowAttributes</c> 探不出来"
             * **造不出一扇真窗口**来验 —— 那需要自己建 DIB 再 UpdateLayeredWindow，代码比被测逻辑还长；
             * 而"只打 WS_EX_LAYERED、不设属性"这条捷径在这扇靶窗上也不成立：窗口会**记住**
             * 之前用例调过的 LWA_ALPHA 属性（实测重新打上位之后 GetLayeredWindowAttributes
             * 直接回填 flags=2 / alpha=255），造不出"没设过属性"的窗口。
             * 所以判据 3（以及"探得出但 flags 里没有 LWA_ALPHA"那条同源护栏）
             * **仅有纯函数覆盖**，见 TestHoldDragConfig 里那两条 —— 这里不假装验过。
             *
             * 判据 4 造得出来，就走真入口：给颜色键窗口 LWA_ALPHA 会**替换** flags，
             * 颜色键当场失效（用户看到毛边回来）。 */
            {
                Native.SetWindowLong(hwnd, Native.GWL_EXSTYLE,
                    Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE) | Native.WS_EX_LAYERED);
                Native.SetLayeredWindowAttributes(hwnd, 0x0000FF00u, 0, Native.LWA_COLORKEY);
                using (var colorSink = new AltDragSink(() => cfg))
                {
                    var colorDown = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
                    colorSink.OnMouse(Native.WM_LBUTTONDOWN, ref colorDown);
                    bool colorProbe = Native.GetLayeredWindowAttributes(hwnd, out uint colorKey, out _, out uint colorFlags);
                    Check("拖动半透明：颜色键窗口 → 不许碰（flags 里的 LWA_COLORKEY 还在，颜色键没被撤掉）",
                        colorProbe && (colorFlags & Native.LWA_COLORKEY) != 0
                        && (colorFlags & Native.LWA_ALPHA) == 0 && colorKey == 0x0000FF00u
                        && !System.IO.File.Exists(ledger),
                        "probed=" + colorProbe + " flags=" + colorFlags + " key=0x" + colorKey.ToString("X")
                        + " 账本=" + System.IO.File.Exists(ledger));
                    var colorUp = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
                    colorSink.OnMouse(Native.WM_LBUTTONUP, ref colorUp);
                }
                // 收拾干净：先 alpha 拉满再摘位（顺序见 DragOpacity.RestoreWindow 的说明）
                Native.SetLayeredWindowAttributes(hwnd, 0u, 255, Native.LWA_ALPHA);
                Native.SetWindowLong(hwnd, Native.GWL_EXSTYLE,
                    Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE) & ~Native.WS_EX_LAYERED);
            }

            /* ---- ⑥ 账本救援：伪造一行"已死窗口"，--reset-opacity 那一遍不许抛、且要清掉文件 ----
             *
             * 这一条是整条链路的最后一道保险：用户 taskkill /f 之后那个窗口靠的是
             * 下次启动 WindowService.RestoreAllOpacity 的第一遍（按账本还原）。
             * 它自己抛异常就等于没人救 —— 表现是程序启动到一半退出。
             * 死句柄用 0x7FFF0000：既不可能是真窗口，也比 0 更接近"曾经有过一个句柄"。
             * 起手这一下 `Delete()` 同样会清掉盘上内容 —— 用户原来那笔账在 `try` 之前
             * 已经备份成 savedLedger，finally 里原样写回。 */
            DragOpacityLedger.Delete();
            DragOpacityLedger.Write((nint)0x7FFF0000, false, 255);
            Check("拖动半透明（救援）：伪造的死窗口账本已写入", System.IO.File.Exists(ledger));
            bool rescueThrew = false;
            try
            {
                InputPlus.Core.Windows.WindowService.RestoreAllOpacity();
            }
            catch (Exception ex)
            {
                rescueThrew = true;
                Check("拖动半透明（救援）：RestoreAllOpacity 抛出异常（这是缺陷）", false, ex.ToString());
            }
            Check("拖动半透明（救援）：对着死窗口也不抛异常", !rescueThrew);
            Check("拖动半透明（救援）：处理完整份账本之后文件被清掉", !System.IO.File.Exists(ledger));
        }
        finally
        {
            AltDragSink.InlineWriteForTest = previousInline;
            AltDragSink.CursorProbeForTest = previousCursor;
            AltDragSink.TriggerProbeForTest = previousTrigger;

            /* 账本原样写回（见 `try` 之前那段说明）：本来有就还回去，本来没有就保证不留。
             * 写回失败必须是一条**红**：这条 finally 管的正是"不许把用户待救的账弄丢"，
             * 悄悄成功等于把缺陷伪装成通过。 */
            try
            {
                if (hadLedger)
                {
                    System.IO.File.WriteAllText(DragOpacityLedger.LedgerPath, savedLedger);
                }
                else
                {
                    DragOpacityLedger.Delete();
                }
            }
            catch (Exception ex)
            {
                Check("拖动半透明：账本备份写回失败（真实数据目录里可能少了一笔待救的账）",
                    false, ex.GetType().Name + "：" + ex.Message);
            }

            // 靶窗必须拆掉：这扇窗是置顶的，留着就会压住后面用例（同一个矩形）的抓点，
            // 那些用例的「按下就接管」会红成产品缺陷 —— 全量偶发红的根因（见 CloseProbeWindow）。
            CloseProbeWindow(hwnd);
        }
    }

    /// <summary>
    /// 自检：拖动过程中的刷新节流（上游 AltSnap hooks.c:879 / :1496 / :6762，unfuck.h:490）。
    ///
    /// 上游**只有一档**：用户手填「两次重绘之间的最小间隔（毫秒）」，出厂 0 = 不限制。
    /// 上游没有「自动 / 跟随屏幕」模式、不读显示器刷新率、也没有下限钳制 —— 本项目照做，
    /// 下面第一条断言就用反射钉住「我们没有自己发明模式字段」。
    ///
    /// 分三层，**每条断言名都如实说明它到底测了什么** —— 上一轮 NEW-10 的教训是
    /// 「断言名声称测 A、实际读的是 B」，结果恒绿。这里把边界写进名字里：
    ///   · 纯函数层：<see cref="AppConfig.RefreshDelayMs"/> 的每种组合 —— 不碰窗口、不睡；
    ///   · 配置层：默认值 / 往返落盘 / 越界收敛 —— 走真正的 Parse → Serialize；
    ///   · 真链路层：真窗口 + 假光标走一遍拖拽，钉住「节流确实挂在写窗口之后」。
    ///     这一层把 <see cref="AltDragSink.ThrottleSleepForTest"/> 关掉 —— **只计数、不真睡**，
    ///     所以它验的是「节流被触发了几次、计划睡几毫秒」，**不是**「真的睡了这么久」。
    ///     真睡由下面单独三条直接量 <see cref="Native.AccurateSleep"/> 耗时的断言负责。
    /// </summary>
    private static void TestHoldDragRefreshThrottle()
    {
        // 建靶窗之前先排队（这扇窗同样是置顶 + 同一矩形，见 ScreenGate）。
        using var screenGate = ScreenGate.Take();

        // ---- 没有自己发明上游没有的东西 ----
        Check("刷新节流：AppConfig 里没有 RefreshMode 字段（上游只有手填毫秒一档，没有自动/跟随屏幕模式）",
            typeof(AppConfig).GetProperty("RefreshMode") == null);

        // ---- 出厂：不节流，与上游 { "RefreshRate", 0 }（hooks.c:363）逐字一致 ----
        var fresh = AppConfig.Parse("");
        CheckEqual("刷新节流：出厂 RefreshRate = 0（与上游 hooks.c:363 的 { \"RefreshRate\", 0 } 一致）",
            fresh.RefreshRate, 0);
        CheckEqual("刷新节流：出厂算出来的延迟是 0ms（不睡）", AppConfig.RefreshDelayMs(fresh), 0);

        // ---- 手填毫秒：原样睡，不换算 ----
        var cfg = AppConfig.Parse("");
        cfg.RefreshRate = 0;
        CheckEqual("刷新节流：0 = 不限制（上游 `if (conf.RefreshRate)` 的语义）", AppConfig.RefreshDelayMs(cfg), 0);
        cfg.RefreshRate = 16;
        CheckEqual("刷新节流：填 16 就睡 16ms（上游 changelog：60Hz 屏填 16）", AppConfig.RefreshDelayMs(cfg), 16);
        cfg.RefreshRate = 1;
        CheckEqual("刷新节流：填 1 就睡 1ms（上游无下限钳制，不像 MoveRate 有 max(1,…)）",
            AppConfig.RefreshDelayMs(cfg), 1);
        cfg.RefreshRate = 255;
        CheckEqual("刷新节流：填 255 就睡 255ms（上游 UCHAR 的真实上限）", AppConfig.RefreshDelayMs(cfg), 255);
        CheckEqual("刷新节流：配置为 null 时不睡（拿不到配置不该凭空睡）", AppConfig.RefreshDelayMs(null), 0);

        // ---- RezTimer 模式不节流（hooks.c:6762 `if (conf.RezTimer) conf.RefreshRate=0;`）----
        var rez = AppConfig.Parse("");
        rez.RefreshRate = 16;
        rez.RezTimer = 1;
        CheckEqual("刷新节流：RezTimer=1 时不节流（上游 hooks.c:6762：RezTimer 模式下忽略刷新率）",
            AppConfig.RefreshDelayMs(rez), 0);
        rez.RezTimer = 3;
        CheckEqual("刷新节流：RezTimer=3 时同样不节流", AppConfig.RefreshDelayMs(rez), 0);
        rez.RezTimer = 0;
        CheckEqual("刷新节流：RezTimer=0 时节流照常生效", AppConfig.RefreshDelayMs(rez), 16);

        // ---- 越界收敛（走真正的 Parse → Normalize）----
        var neg = AppConfig.Parse("{\"RefreshRate\":-3}");
        CheckEqual("刷新节流：负数收敛成 0（= 不限制，不会算出负的睡眠时长）", neg.RefreshRate, 0);
        var high = AppConfig.Parse("{\"RefreshRate\":99999}");
        CheckEqual("刷新节流：超大值被钳到 255（上游 UCHAR 上限）", high.RefreshRate, 255);
        var one = AppConfig.Parse("{\"RefreshRate\":1}");
        CheckEqual("刷新节流：1 原样保留（上游对 RefreshRate 没有任何下限钳制）", one.RefreshRate, 1);

        // ---- 往返落盘 ----
        var round = AppConfig.Parse("");
        round.RefreshRate = 75;
        var back = AppConfig.Parse(round.Serialize());
        CheckEqual("刷新节流：往返保住毫秒值（真走 Serialize→Parse，不是只在内存里）", back.RefreshRate, 75);

        // ---- ASleep 原语真的睡（直接量耗时；测的是 sleep 本身，不是拖拽链路）----
        // 只钉下界：证明它确实睡了。上界（"比默认 15.6ms 粒度更准"）在负载高的机器上会飘，
        // 钉了就是给自己造一个 flaky 用例 —— 上一轮已经吃过 flaky 的亏。
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Native.AccurateSleep(30);
        sw.Stop();
        Check("刷新节流：ASleep(30) 真的睡了 ≥25ms（直接量耗时；>15ms 走普通 Sleep）",
            sw.ElapsedMilliseconds >= 25, sw.ElapsedMilliseconds + "ms");
        sw.Restart();
        Native.AccurateSleep(5);
        sw.Stop();
        Check("刷新节流：ASleep(5) 真的睡了 ≥4ms（直接量耗时；≤15ms 走 winmm 高精度分支）",
            sw.ElapsedMilliseconds >= 4, sw.ElapsedMilliseconds + "ms");
        sw.Restart();
        Native.AccurateSleep(0);
        sw.Stop();
        Check("刷新节流：ASleep(0) 立刻返回（不睡）", sw.ElapsedMilliseconds <= 50, sw.ElapsedMilliseconds + "ms");

        // ---- 真链路：节流确实挂在「写完窗口」之后 ----
        nint hwnd = IntPtr.Zero;
        var ready = new ManualResetEventSlim(initialState: false);
        var pump = new Thread(() =>
        {
            hwnd = Native.CreateWindowExW(0u, "STATIC", "inputplus-refresh-throttle", 0x00CF0000u,
                200, 200, 400, 300, IntPtr.Zero, IntPtr.Zero, Native.GetModuleHandleW(null), IntPtr.Zero);
            ready.Set();
            Native.MSG msg;
            while (Native.GetMessageW(out msg, IntPtr.Zero, 0u, 0u) > 0)
            {
                Native.DispatchMessageW(ref msg);
            }
        });
        pump.IsBackground = true;
        pump.Start();
        ready.Wait(3000);
        if (hwnd == IntPtr.Zero)
        {
            Skip("刷新节流：真链路这一组没跑（自检窗口建不出来）", "CreateWindowEx 返回 0");
            return;
        }

        CoordSpace.SetScaleForTest(1.0);
        Native.SetWindowPos(hwnd, IntPtr.Zero, 200, 200, 400, 300, 0x0040u);
        Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0, 0x0011u);
        Thread.Sleep(80);
        Native.GetWindowRect(hwnd, out Native.RECT start);

        var dragCfg = AppConfig.Parse("");
        dragCfg.TriggerKey = "K:0x0D";
        dragCfg.TriggerHoldMs = 0;
        dragCfg.SwallowTrigger = false;
        dragCfg.ActionLeft = Actions.Move;
        dragCfg.ActionRight = Actions.Resize;
        dragCfg.ActionMiddle = Actions.Nothing;
        dragCfg.AutoSnap = 0;
        dragCfg.AeroSnap = false;
        dragCfg.AutoRemaximize = 0;
        dragCfg.AutoFocus = false;
        dragCfg.MoveRate = 1;
        dragCfg.ResizeRate = 1;
        dragCfg.RefreshRate = 0;   // 先钉「不节流」

        bool previousInline = AltDragSink.InlineWriteForTest;
        bool previousThrottle = AltDragSink.ThrottleSleepForTest;
        Func<Native.POINT?>? previousCursor = AltDragSink.CursorProbeForTest;
        Func<bool>? previousTrigger = AltDragSink.TriggerProbeForTest;
        using var sink = new AltDragSink(() => dragCfg);
        try
        {
            AltDragSink.InlineWriteForTest = true;
            // 只计数、不真睡：这一组验的是「节流被触发了几次 / 算出来几毫秒」，不是「真睡了多久」。
            AltDragSink.ThrottleSleepForTest = false;
            int fx = start.Left + 200;
            int fy = start.Top + 150;
            AltDragSink.CursorProbeForTest = () => new Native.POINT(fx, fy);
            AltDragSink.TriggerProbeForTest = () => true;

            var down = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            Check("刷新节流：按下当场接管", sink.OnMouse(Native.WM_LBUTTONDOWN, ref down));

            // ① 填 0：写窗口，但不触发节流。
            long sleeps0 = AltDragSink.ThrottleSleeps;
            long frames0 = sink.FramesWritten;
            fx += 40;
            var mv1 = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy), time = 1001 };
            sink.OnMouse(Native.WM_MOUSEMOVE, ref mv1);
            Check("刷新节流：填 0 时写了帧但一次节流都没触发",
                sink.FramesWritten == frames0 + 1 && AltDragSink.ThrottleSleeps == sleeps0,
                "帧 " + (sink.FramesWritten - frames0) + " 节流 " + (AltDragSink.ThrottleSleeps - sleeps0));

            // ② 填 16：一帧一次节流，计划 16ms，且**不吞帧**。
            dragCfg.RefreshRate = 16;
            long sleeps1 = AltDragSink.ThrottleSleeps;
            long ms1 = AltDragSink.ThrottleSleptMs;
            long frames1 = sink.FramesWritten;
            fx += 40;
            var mv2 = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy), time = 1002 };
            sink.OnMouse(Native.WM_MOUSEMOVE, ref mv2);
            Check("刷新节流：填 16 时写一帧触发一次节流（只计数，未真睡）",
                AltDragSink.ThrottleSleeps == sleeps1 + 1,
                "节流 " + (AltDragSink.ThrottleSleeps - sleeps1));
            CheckEqual("刷新节流：计划睡眠 16ms（就是配置里的毫秒数，不换算；只计数，未真睡）",
                AltDragSink.ThrottleSleptMs - ms1, 16L);
            Check("刷新节流：节流不吞帧 —— 这一帧照样写进窗口",
                sink.FramesWritten == frames1 + 1, "帧 " + (sink.FramesWritten - frames1));

            // ③ RezTimer 开着：帧照写，但节流被上游 hooks.c:6762 的语义关掉。
            //    注意：RezTimer==1 只在**事件时间戳变了**时才写帧（hooks.c:5503-5506），
            //    所以这里必须给一个全新的 time —— 上一版用例所有事件 time 都是 0，
            //    帧被抽帧逻辑合法地跳过了，断言名却写着「帧照写」，那就是 NEW-10 那种
            //    「断言名声称测 A、实际读的是 B」的恒假断言。现在给足条件，名字才名副其实。
            dragCfg.RezTimer = 1;
            long sleeps2 = AltDragSink.ThrottleSleeps;
            long frames2 = sink.FramesWritten;
            fx += 40;
            var mv3 = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy), time = 1003 };
            sink.OnMouse(Native.WM_MOUSEMOVE, ref mv3);
            Check("刷新节流：RezTimer=1 时帧照写、节流一次都不触发（hooks.c:6762）",
                sink.FramesWritten == frames2 + 1 && AltDragSink.ThrottleSleeps == sleeps2,
                "帧 " + (sink.FramesWritten - frames2) + " 节流 " + (AltDragSink.ThrottleSleeps - sleeps2));
            dragCfg.RezTimer = 0;

            // ④ AsyncWindowPos 开着时两者共存：WM_SYNCPAINT 那条路照走，节流也照触发。
            //    这条钉的是「节流没有把 H1 熔断语义改掉」——熔断判据在节流之前，两者互不读写。
            dragCfg.AsyncWindowPos = true;
            dragCfg.RefreshRate = 16;
            long sleeps3 = AltDragSink.ThrottleSleeps;
            long frames3 = sink.FramesWritten;
            fx += 40;
            var mv4 = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy), time = 1004 };
            sink.OnMouse(Native.WM_MOUSEMOVE, ref mv4);
            Check("刷新节流：AsyncWindowPos 开着时帧照写、节流照触发（与 WM_SYNCPAINT 等待共存）",
                sink.FramesWritten == frames3 + 1 && AltDragSink.ThrottleSleeps == sleeps3 + 1,
                "帧 " + (sink.FramesWritten - frames3) + " 节流 " + (AltDragSink.ThrottleSleeps - sleeps3));

            var up = new Native.MSLLHOOKSTRUCT { pt = new Native.POINT(fx, fy) };
            sink.OnMouse(Native.WM_LBUTTONUP, ref up);
            Check("刷新节流：松手后拖动状态清掉", !sink.IsDragging);
        }
        finally
        {
            AltDragSink.InlineWriteForTest = previousInline;
            AltDragSink.ThrottleSleepForTest = previousThrottle;
            AltDragSink.CursorProbeForTest = previousCursor;
            AltDragSink.TriggerProbeForTest = previousTrigger;
            // 同上：置顶靶窗不拆，后面的用例就抓不到自己的窗口（全量偶发红的根因，见 CloseProbeWindow）。
            CloseProbeWindow(hwnd);
        }
    }

}