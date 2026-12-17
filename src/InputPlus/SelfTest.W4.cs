using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using InputPlus.Core.HoldDrag;
using InputPlus.Core.Input;
using InputPlus.Core.Settings;
using InputPlus.HoldDrag;

namespace InputPlus;

/// <summary>
/// 自检：按住拖拽（W4）的契约面 —— 旧 <c>HoldDragJson</c> 的投影（六个手感数字不漂）、
/// 触发键旧语法、黑名单合并、<c>--holddrag-config</c> 报告与 golden 逐字节对照、
/// <c>--drag-sim</c> 纯层回放与 golden 逐字节对照。
///
/// 旧实现那 378 条内部断言已随 <c>SelfTest.HoldDrag.cs</c> 退役（Wave E-2）；
/// 这里只钉两件用户看得见的事：**升级后手感不漂**、**报告契约不变**。
/// </summary>
public static partial class SelfTest
{
    /// <summary>golden 里固定写死的数据目录（报告首行会带它；实机比对时把本机目录换回这个占位）。</summary>
    private const string HoldDragGoldenDataDir = @"C:\InputPlusData";

    private static void TestW4Contracts()
    {
        Section("按住拖拽（W4 契约）");
        TestHoldDragProjection();
        TestHoldDragKeyboardWiring();
        TestHoldDragTriggerRelease();
        TestHoldDragTargetWindowGate();
        TestHoldDragResponsiveness();
        TestHoldDragResizeGeometry();
        TestHoldDragContractValues();
        TestHoldDragConfigCli();
        TestDragSimCli();
    }

    /// <summary>按 <see cref="HoldDragConfigCli.Run"/> 的口径拼一份报告入参（数据目录用 golden 的固定占位）。</summary>
    private static HoldDragCliConfig SampleHoldDragCliConfig(string holdDragJson, bool enabled = false)
    {
        HoldDragEffective effective = HoldDragConfigProjection.Project(holdDragJson);
        DragSettings doc = effective.Document;
        return new HoldDragCliConfig(
            DataDirectory: HoldDragGoldenDataDir,
            HoldDragEnabled: enabled,
            HoldDragJson: holdDragJson,
            TriggerKey: doc.TriggerChord,
            TriggerDisplayName: HoldDragKeyText.DisplayName(doc.TriggerChord),
            TriggerHoldMs: doc.HoldDelayMs,
            DeviceLabel: HoldDragDeviceScope.Label(doc.DeviceScope),
            SwallowTrigger: doc.ConsumeTrigger,
            ActionLeft: doc.LeftButtonAction,
            ActionRight: doc.RightButtonAction,
            ActionMiddle: doc.MiddleButtonAction,
            ActionX1: doc.Side1Action,
            ActionX2: doc.Side2Action,
            DefaultCenterFraction: DragSettings.DefaultCenterFraction,
            AutoSnap: doc.SnapMode > 0,
            SnapThreshold: doc.SnapEdgePx,
            Tuning: effective.Tuning)
        {
            AutoSnapLevel = doc.SnapMode,
        };
    }

    /// <summary>
    /// 回归（按住拖拽失效）：Wave E-2 把手势共用那条 mouse-only 钩子同时当键盘源，
    /// 那条只装 WH_MOUSE_LL，`KeyEvent` 永不触发，`_triggerDown` 恒 false ——
    /// 鼠标键回调一进 `OnMousePriority` 就 `if (!_triggerDown) return false;` 放行。
    ///
    /// 这里不装任何系统钩子、不发真实按键：只经 <see cref="KeyboardHook.RaiseKeyEventForTest"/>
    /// 走与真实钩子回调**同一个广播入口**（`RaiseKeyEvent`），钉住四件事：
    ///   · 触发键必须来自专用键盘钩子；旧接线的鼠标钩子上发 KeyEvent 不会再驱动适配层；
    ///   · 按下被吞并进入按住态、按住期间自动重复仍吞、松手放行并退出按住态；
    ///   · 没拖拽的短按补发恰好一颗（按下+抬起各一次）；
    ///   · 设备范围不匹配时既不吞键也不进入按住态。
    /// </summary>
    private static void TestHoldDragKeyboardWiring()
    {
        var settings = new AppSettings
        {
            HoldDragEnabled = true,
            HoldDragJson = "{\"TriggerChord\":\"K:0x0D\",\"ConsumeTrigger\":true}",
        };
        var svc = new HoldDragService(() => settings, null);
        var pointer = new KeyboardHook();
        var keys = new KeyboardHook();
        Action<int, bool>? prevSender = InputSender.SenderForTest;
        var sent = new List<(int Vk, bool Up)>();
        InputSender.SenderForTest = (vk, up) => sent.Add((vk, up));
        try
        {
            svc.Attach(pointer, keys);
            svc.ApplySettings();
            Check("W4 回归：按住拖拽键鼠两条钩子都接上且开关开着", svc.Installed);
            Check("W4 回归：适配层拿到的键盘钩子就是传入的专用实例",
                ReferenceEquals(svc.KeyHookForTest, keys) && ReferenceEquals(svc.PointerHookForTest, pointer));

            // 旧接线：手势共用（鼠标）钩子上的 KeyEvent 绝不能驱动按住拖拽。
            bool pointerKey = pointer.RaiseKeyEventForTest(0x0D, down: true);
            Check("W4 回归：旧接线（鼠标钩子）KeyEvent 不驱动按住拖拽",
                !pointerKey && !svc.IsTriggerHeld);

            // 新接线：专用键盘钩子的 KeyEvent 驱动触发键状态机。
            bool down = keys.RaiseKeyEventForTest(0x0D, down: true);
            Check("W4 回归：键盘钩子触发键按下 → 吞键并进入按住态", down && svc.IsTriggerHeld);
            bool repeat = keys.RaiseKeyEventForTest(0x0D, down: true);
            Check("W4 回归：按住期间自动重复仍吞键且保持按住", repeat && svc.IsTriggerHeld);

            bool up = keys.RaiseKeyEventForTest(0x0D, down: false);
            Check("W4 回归：触发键松开放行抬起并退出按住态", !up && !svc.IsTriggerHeld);
            Check("W4 回归：短按未拖拽 → 补发一次按下+抬起",
                sent.Count == 2 && sent[0] == (0x0D, false) && sent[1] == (0x0D, true),
                string.Join(",", sent));
            bool upAgain = keys.RaiseKeyEventForTest(0x0D, down: false);
            Check("W4 回归：多余的抬起不补发", !upAgain && sent.Count == 2, sent.Count.ToString());

            // 非触发键：一律不吞，也不改变按住态。
            bool other = keys.RaiseKeyEventForTest(0x41 /*A*/, down: true);
            Check("W4 回归：非触发键不被按住拖拽吞掉", !other && sent.Count == 2);

            // 设备范围：不匹配的物理键盘不吞键、不进入按住态；匹配后才接管。
            sent.Clear();
            settings.HoldDragJson =
                "{\"TriggerChord\":\"K:0x0D\",\"ConsumeTrigger\":true,\"DeviceScope\":\"VID_1111&PID_2222\"}";
            svc.ApplySettings();
            svc.DeviceResolver = _ => "VID_9999&PID_8888";
            bool rejected = keys.RaiseKeyEventForTest(0x0D, down: true);
            Check("W4 回归：设备范围不匹配 → 触发键不吞也不按住", !rejected && !svc.IsTriggerHeld);

            svc.DeviceResolver = _ => "VID_1111&PID_2222";
            bool allowed = keys.RaiseKeyEventForTest(0x0D, down: true);
            Check("W4 回归：设备范围匹配 → 吞键并按住", allowed && svc.IsTriggerHeld);
            keys.RaiseKeyEventForTest(0x0D, down: false);
            Check("W4 回归：匹配设备短按仍补发一颗", sent.Count == 2 && !svc.IsTriggerHeld,
                string.Join(",", sent));
        }
        finally
        {
            InputSender.SenderForTest = prevSender;
            try { svc.Dispose(); } catch { }
            try { pointer.Dispose(); } catch { }
            try { keys.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// 回归（松开触发键后左右键仍能拖 / 缩）：_triggerDown 过去只由按住拖拽专用键盘钩子的
    /// KeyEvent 清位。低级键盘钩子看不到投递给本程序窗口的按键（提权时前台是 inputplus.exe：
    /// 现场日志 Raw 收到 70 颗、钩子 0 颗）—— 触发键的抬起只到了 Raw Input，
    /// HandleTrigger(false) 永不执行，_triggerDown 一直停在 true，之后不按触发键点左右键
    /// 照样起 Move / Resize 会话（2026-12-17 反馈）。
    ///
    /// 这里钉住 Raw 第二路（<see cref="HoldDragService.NotifyRawKey"/>）的契约：
    ///   · 钩子看到按下（吞掉）→ Raw 看到抬起（钩子丢了抬起）→ 退出按住态；短按补发恰好一次；
    ///   · 钩子全程看不到（前台自家窗口）→ Raw 按下 / 抬起同样驱动状态机，且不补发（按下没被吞）；
    ///   · Raw 那一路按真实设备判名单（不经过会阻塞的 DeviceResolver），不在名单不进入按住态；
    ///   · 注入事件（physical=false）与非触发键不驱动；
    ///   · Raw 与钩子同一次按下 / 抬起两边都到只算一次（幂等）；Raw 先到也不丢补发；
    ///   · 会话恢复（锁屏 / 解锁）强制清掉残留的按住态。
    /// </summary>
    private static void TestHoldDragTriggerRelease()
    {
        var settings = new AppSettings
        {
            HoldDragEnabled = true,
            HoldDragJson =
                "{\"TriggerChord\":\"K:0x0D\",\"ConsumeTrigger\":true,\"DeviceScope\":\"VID_1111&PID_2222\"}",
        };
        var svc = new HoldDragService(() => settings, null);
        var pointer = new KeyboardHook();
        var keys = new KeyboardHook();
        Action<int, bool>? prevSender = InputSender.SenderForTest;
        var sent = new List<(int Vk, bool Up)>();
        InputSender.SenderForTest = (vk, up) => sent.Add((vk, up));
        try
        {
            svc.Attach(pointer, keys);
            svc.DeviceResolver = _ => "VID_1111&PID_2222";
            svc.ApplySettings();

            // ① 钩子看到按下（吞掉）→ 钩子没看到抬起 → Raw 看到抬起：退出按住态并补发一次。
            bool down = keys.RaiseKeyEventForTest(0x0D, down: true);
            Check("W4 释放回归：钩子按下触发键 → 吞键并进入按住态", down && svc.IsTriggerHeld);
            svc.NotifyRawKey(0x0D, down: false, physical: true, "VID_1111&PID_2222");
            Check("W4 释放回归：钩子丢了抬起、Raw 看到抬起 → 退出按住态（不再残留按住）", !svc.IsTriggerHeld);
            Check("W4 释放回归：被吞下的短按由 Raw 抬起补发恰好一颗（按下+抬起）",
                sent.Count == 2 && sent[0] == (0x0D, false) && sent[1] == (0x0D, true),
                string.Join(",", sent));
            svc.NotifyRawKey(0x0D, down: false, physical: true, "VID_1111&PID_2222");
            bool upAfterRaw = keys.RaiseKeyEventForTest(0x0D, down: false);
            Check("W4 释放回归：同一颗抬起钩子与 Raw 两边都到只算一次（不重复补发）",
                !upAfterRaw && sent.Count == 2 && !svc.IsTriggerHeld, sent.Count.ToString());

            // ② 钩子全程看不到（前台自家窗口）：Raw 按下 → 按住；Raw 抬起 → 退出。
            sent.Clear();
            svc.NotifyRawKey(0x0D, down: true, physical: true, "VID_1111&PID_2222");
            Check("W4 释放回归：钩子盲区里 Raw 按下同样进入按住态", svc.IsTriggerHeld);
            svc.NotifyRawKey(0x0D, down: false, physical: true, "VID_1111&PID_2222");
            Check("W4 释放回归：钩子盲区里 Raw 抬起同样退出按住态、且不补发（按下没被吞）",
                !svc.IsTriggerHeld && sent.Count == 0, sent.Count.ToString());

            // ③ Raw 那一路按真实设备判名单：不匹配的设备不进入按住态。
            svc.NotifyRawKey(0x0D, down: true, physical: true, "VID_9999&PID_8888");
            Check("W4 释放回归：Raw 设备不在名单 → 不进入按住态", !svc.IsTriggerHeld);

            // ④ 注入事件（physical=false）与非触发键不驱动。
            svc.NotifyRawKey(0x0D, down: true, physical: false, "VID_1111&PID_2222");
            svc.NotifyRawKey(0x41 /*A*/, down: true, physical: true, "VID_1111&PID_2222");
            Check("W4 释放回归：注入事件与非触发键不驱动触发键状态机", !svc.IsTriggerHeld);

            // ⑤ Raw 先到、钩子后到：Raw 按下 → 钩子按下（吞掉）→ 钩子抬起 → 补发一次；随后 Raw 抬起不重复。
            sent.Clear();
            svc.NotifyRawKey(0x0D, down: true, physical: true, "VID_1111&PID_2222");
            bool hookDown = keys.RaiseKeyEventForTest(0x0D, down: true);
            bool hookUp = keys.RaiseKeyEventForTest(0x0D, down: false);
            svc.NotifyRawKey(0x0D, down: false, physical: true, "VID_1111&PID_2222");
            Check("W4 释放回归：Raw 先到、钩子同一次按下仍吞键，抬起后退出按住态并补发一次",
                hookDown && !hookUp && !svc.IsTriggerHeld && sent.Count == 2,
                $"down={hookDown} up={hookUp} sent={sent.Count}");

            // ⑥ 会话恢复（锁屏 / 解锁）强制清掉残留的按住态，且不补发。
            sent.Clear();
            svc.NotifyRawKey(0x0D, down: true, physical: true, "VID_1111&PID_2222");
            svc.ReleaseTrigger("会话切换");
            Check("W4 释放回归：会话恢复强制退出残留的按住态（不补发）",
                !svc.IsTriggerHeld && sent.Count == 0, sent.Count.ToString());
        }
        finally
        {
            InputSender.SenderForTest = prevSender;
            try { svc.Dispose(); } catch { }
            try { pointer.Dispose(); } catch { }
            try { keys.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// 回归（按住拖拽对第三方窗口失效）：接管门曾写成
    /// `if (!OwnWindowRegistry.IsAllowed(hwnd)) { if (!IsOwnProcess(window) || !HasCaption(hwnd)) return false; }`
    /// —— 别家窗口的 hwnd 不在本程序登记表里（`ownAllowed=false`）、`isOwnProcess=false`，
    /// 于是**所有第三方窗口**在 `BeginSession` / `RunOneShot` 入口被静默拒绝，
    /// 触发了「按住触发键 + 左键拖」也一动不动。
    ///
    /// 正确口径：登记表只约束**本程序自己的窗口**；别家窗口一律放行。
    /// 这里钉住四象限（含"别家无标题栏窗口必须放行"这条回归点）。
    /// </summary>
    private static void TestHoldDragTargetWindowGate()
    {
        // 别家窗口：无论有没有标题栏、有没有登记，一律放行。
        Check("W4 接管门回归：别家普通窗口放行",
            HoldDragHostAdapter.AllowsTargetWindow(ownAllowed: false, isOwnProcess: false, hasCaption: true));
        Check("W4 接管门回归：别家无标题栏窗口（自绘/游戏/工具窗）也放行",
            HoldDragHostAdapter.AllowsTargetWindow(ownAllowed: false, isOwnProcess: false, hasCaption: false));
        // 本程序窗口：登记过的主窗口放行；没登记但有系统标题栏的设置窗/对话框放行；无标题栏的附加菜单/覆盖层/Toast 拒绝。
        Check("W4 接管门回归：本程序登记的主窗口放行",
            HoldDragHostAdapter.AllowsTargetWindow(ownAllowed: true, isOwnProcess: true, hasCaption: false));
        Check("W4 接管门回归：本程序有标题栏的设置窗/对话框放行",
            HoldDragHostAdapter.AllowsTargetWindow(ownAllowed: false, isOwnProcess: true, hasCaption: true));
        Check("W4 接管门回归：本程序无标题栏、未登记的附加菜单/覆盖层拒绝",
            !HoldDragHostAdapter.AllowsTargetWindow(ownAllowed: false, isOwnProcess: true, hasCaption: false));
    }

    /// <summary>
    /// 回归（按住拖拽「不跟手、比原版差」）：旧引擎每次移动都做加权粘性吸附
    /// （窗口被持续拉向工作区边/中心锚点，丢位移甚至反向），加上 8 ms 合并窗口
    /// 让首帧挂起、运动呈阶梯；这里钉住修复后的手感契约：
    ///   · 远离磁区时逐帧位移与光标 1:1，首帧立即提交（无 8 ms 延迟）；
    ///   · 屏幕中部不做居中/边缘拉拽（无粘性吸附）；
    ///   · 只有进入吸附阈值才贴工作区边，离开阈值立即脱离；
    ///   · 缩放拖动的边同样只在阈值内贴工作区边，且不突破最小尺寸。
    /// </summary>
    private static void TestHoldDragResponsiveness()
    {
        var snapshot = new DesktopSnapshot(new[]
        {
            new MonitorInfo(new Rect(0, 0, 1920, 1080), new Rect(0, 0, 1920, 1040), 96),
        });
        DragTuning tuning = DragTuning.Default with { HoldDelayMs = 0 };

        var controller = new DragController(snapshot, tuning);
        controller.PointerDown(1L, new Rect(300, 300, 400, 300), new PointD(500, 450), 0);
        controller.PointerMove(new PointD(560, 480), 1_000);
        Rect first = controller.CommittedRect;
        Check("W4 跟手回归：远离边时首帧立即提交且位移 1:1",
            controller.Committer.AppliedCount == 1 && first == new Rect(360, 330, 400, 300),
            $"count={controller.Committer.AppliedCount} rect={first}");
        controller.PointerMove(new PointD(960, 780), 2_000);
        Rect middle = controller.CommittedRect;
        Check("W4 跟手回归：屏幕中部不做居中/边缘拉拽（无粘性吸附）",
            middle == new Rect(760, 630, 400, 300),
            middle.ToString());
        controller.PointerUp(new PointD(960, 780), 3_000);
        Check("W4 跟手回归：松手停在最后光标位置（不漂移）",
            controller.CommittedRect == new Rect(760, 630, 400, 300),
            controller.CommittedRect.ToString());

        var edge = new DragController(snapshot, tuning);
        edge.PointerDown(2L, new Rect(10, 200, 400, 300), new PointD(210, 350), 0);
        edge.PointerMove(new PointD(213, 350), 1_000); // 提议左边 13，命中 14px 阈值
        Check("W4 跟手回归：进入吸附阈值内贴左工作区边",
            edge.CommittedRect == new Rect(0, 200, 400, 300),
            edge.CommittedRect.ToString());
        edge.PointerMove(new PointD(220, 350), 2_000); // 提议左边 20，已离开阈值
        Check("W4 跟手回归：离开吸附阈值立即脱离（不粘住）",
            edge.CommittedRect == new Rect(20, 200, 400, 300),
            edge.CommittedRect.ToString());

        Rect workArea = new(0, 0, 1920, 1040);
        SnapTuning snap = SnapTuning.Default;
        Rect leftSnap = SnapSolver.SnapResize(new Rect(9, 200, 400, 300), ResizeEdges.Left, workArea, 120, 90, snap);
        Check("W4 跟手回归：缩放拖动左边 9px 内贴工作区左边",
            leftSnap == new Rect(0, 200, 409, 300), leftSnap.ToString());
        Rect rightSnap = SnapSolver.SnapResize(new Rect(1500, 200, 412, 300), ResizeEdges.Right, workArea, 120, 90, snap);
        Check("W4 跟手回归：缩放拖动右边在阈值内贴工作区右边",
            rightSnap == new Rect(1500, 200, 420, 300), rightSnap.ToString());
        Rect bottomSnap = SnapSolver.SnapResize(new Rect(100, 700, 500, 333), ResizeEdges.Bottom, workArea, 120, 90, snap);
        Check("W4 跟手回归：缩放拖动下边在阈值内贴工作区下边",
            bottomSnap == new Rect(100, 700, 500, 340), bottomSnap.ToString());
        Rect minGuard = SnapSolver.SnapResize(new Rect(9, 200, 100, 500), ResizeEdges.Left, workArea, 120, 90, snap);
        Check("W4 跟手回归：缩放贴边不突破最小宽度",
            minGuard == new Rect(9, 200, 100, 500), minGuard.ToString());
    }

    /// <summary>
    /// 回归（右键不能调节窗口大小）：默认右键盘动作是 Resize、ResizeCenter=1（中间带四向扩张）。
    /// 旧 <see cref="LayoutSolver.Resize"/> 对四条边同加一个 delta，左右/上下同时选中时
    /// 宽度/高度不变、窗口仅平移 —— 日志里右键会话正常（动作=Resize、提交次数 2211）但窗口
    /// 尺寸恒为 2162x1350。这里钉住修复后的几何契约：
    ///   · 同轴两条对边都选中 → 绕原中心对称扩张/收缩（宽高各变 2*delta），撞最小尺寸夹取；
    ///   · 单边/单轴行为不变；
    ///   · 右键（forced Resize）抓中间带拖 → 宽高同时变；抓右边带拖出原窗口边界仍只拖右边；
    ///   · 四向扩张轴不做工作区贴边（贴一条边会破坏中心对称）；滚轮缩放同样绕中心对称。
    /// </summary>
    private static void TestHoldDragResizeGeometry()
    {
        var original = new Rect(700, 400, 500, 300);
        ResizeEdges all = ResizeEdges.Left | ResizeEdges.Top | ResizeEdges.Right | ResizeEdges.Bottom;

        Rect grown = LayoutSolver.Resize(original, all, new PointD(20, 20), 120, 90);
        Check("W4 缩放回归：四向扩张 +delta 绕中心对称放大（宽高各 +2*delta）",
            grown == new Rect(680, 380, 540, 340), grown.ToString());
        Rect shrunk = LayoutSolver.Resize(original, all, new PointD(-20, -20), 120, 90);
        Check("W4 缩放回归：四向扩张 -delta 绕中心对称缩小",
            shrunk == new Rect(720, 420, 460, 260), shrunk.ToString());
        Rect clamped = LayoutSolver.Resize(original, all, new PointD(-300, -300), 120, 90);
        Check("W4 缩放回归：四向扩张撞最小尺寸夹取且中心不动",
            clamped == new Rect(890, 505, 120, 90), clamped.ToString());
        Check("W4 缩放回归：单轴对边只变该轴、另一轴位移不生效",
            LayoutSolver.Resize(original, ResizeEdges.Left | ResizeEdges.Right, new PointD(10, 50), 120, 90)
                == new Rect(690, 400, 520, 300));
        Check("W4 缩放回归：单边缩放行为不变",
            LayoutSolver.Resize(original, ResizeEdges.Right, new PointD(20, 20), 120, 90)
                == new Rect(700, 400, 520, 300));

        var snapshot = new DesktopSnapshot(new[]
        {
            new MonitorInfo(new Rect(0, 0, 1920, 1080), new Rect(0, 0, 1920, 1040), 96),
        });
        DragTuning tuning = DragTuning.Default with { HoldDelayMs = 0 };

        // 右键（forced Resize）抓窗口正中：首帧落位为 Resize，随后拖动宽高同时变。
        var center = new DragController(snapshot, tuning);
        center.PointerDown(3L, original, new PointD(950, 550), 0, null, null, DragMode.Resize);
        center.PointerMove(new PointD(952, 552), 1_000);
        center.PointerMove(new PointD(970, 570), 2_000);
        Check("W4 缩放回归：右键抓中间带拖动 → Resizing 且宽高同时扩大",
            center.Phase == DragPhase.Resizing && center.CommittedRect == new Rect(682, 382, 536, 336),
            $"phase={center.Phase} rect={center.CommittedRect}");
        center.PointerUp(new PointD(970, 570), 3_000);
        Check("W4 缩放回归：松手停在最后缩放结果",
            center.CommittedRect == new Rect(682, 382, 536, 336), center.CommittedRect.ToString());

        // 右键抓右边带拖出原窗口范围：仍只拖右边（不因指针离开原矩形跳成四向扩张）。
        var edge = new DragController(snapshot, tuning);
        edge.PointerDown(4L, original, new PointD(1198, 550), 0, null, null, DragMode.Resize);
        edge.PointerMove(new PointD(1200, 550), 1_000);
        edge.PointerMove(new PointD(1400, 550), 2_000);
        Check("W4 缩放回归：右键抓右边带拖出原窗口仍只拉伸右边",
            edge.CommittedRect == new Rect(700, 400, 700, 300), edge.CommittedRect.ToString());
        edge.PointerUp(new PointD(1400, 550), 3_000);
        Check("W4 缩放回归：右边带缩放松手结果不漂移",
            edge.CommittedRect == new Rect(700, 400, 700, 300), edge.CommittedRect.ToString());

        Rect workArea = new(0, 0, 1920, 1040);
        SnapTuning snap = SnapTuning.Default;
        Rect horizontalPair = SnapSolver.SnapResize(
            new Rect(9, 200, 400, 300), ResizeEdges.Left | ResizeEdges.Right, workArea, 120, 90, snap);
        Check("W4 缩放回归：水平对边同时选中不做贴边（保住中心对称）",
            horizontalPair == new Rect(9, 200, 400, 300), horizontalPair.ToString());
        Rect verticalPair = SnapSolver.SnapResize(
            new Rect(100, 700, 500, 333), ResizeEdges.Top | ResizeEdges.Bottom, workArea, 120, 90, snap);
        Check("W4 缩放回归：垂直对边同时选中不做贴边",
            verticalPair == new Rect(100, 700, 500, 333), verticalPair.ToString());

        Rect wheelGrown = WheelResizeSolver.Resize(original, all, WheelResizeSolver.WheelDelta, tuning);
        Check("W4 缩放回归：四向扩张时滚轮绕中心缩放",
            wheelGrown == new Rect(687.5, 392.5, 525, 315), wheelGrown.ToString());
    }

    /// <summary>Q10 / Q11：老用户盘上那份旧 JSON → 新引擎的 DragTuning / SnapTuning。</summary>
    private static void TestHoldDragProjection()
    {
        // Q10：六个数就是"升级后手感不漂"的机器断言（长按 / 吸附 / 留缝 / 九宫格档 / 缩放步进 / 吸附开关）。
        const string legacyJson =
            "{\"TriggerHoldMs\":200,\"SnapThreshold\":20,\"SnapGap\":0,\"CenterFraction\":24,\"MoveTrans\":255,"
            + "\"ResizeCenter\":1,\"ResizeBothAxes\":true,\"ResizeAxesThreshold\":60,\"ZoomFrac\":16,\"AutoSnap\":3}";
        HoldDragEffective legacy = HoldDragConfigProjection.Project(legacyJson);
        CheckEqual("W4 投影：旧长按 200 ms 不漂", legacy.Tuning.HoldDelayMs, 200);
        CheckEqual("W4 投影：旧吸附 20 px 不漂", legacy.Snap.EdgeThresholdPx, 20.0);
        CheckEqual("W4 投影：旧留缝 0 px 不漂", legacy.Snap.GapPx, 0.0);
        CheckEqual("W4 投影：旧 ResizeCenter=1 仍是四向扩张", legacy.Tuning.ResizeCenter, 1);
        CheckEqual("W4 投影：旧缩放 16% 折算成每格 6%", legacy.Tuning.ResizeRate, 6);
        Check("W4 投影：AutoSnap=3 同时贴工作区与邻窗", legacy.Snap.SnapToWorkArea && legacy.Snap.SnapToNeighbors);
        CheckEqual("W4 投影：CenterFraction 直传", legacy.Tuning.CenterFraction, 24);
        CheckEqual("W4 投影：MoveTrans 哨兵直传", legacy.Tuning.MoveTrans, 255);
        Check("W4 投影：ResizeBothAxes 直传", legacy.Tuning.ResizeBothAxes);
        CheckEqual("W4 投影：ResizeAxesThreshold 直传", legacy.Tuning.ResizeAxesThreshold, 60);
        CheckEqual("W4 投影：旧 JSON 里的触发键仍是回车", legacy.TriggerVk, 0x0D);

        // Q11：四档 ResizeCenter 在新引擎里逐一保留，投影按恒等映射，不丢档。
        HoldDragEffective moved = HoldDragConfigProjection.Project("{\"ResizeCenter\":2}");
        CheckEqual("W4 投影：旧 2（抓正中改移动）按 2 保留", moved.Tuning.ResizeCenter, 2);
        HoldDragEffective fixedRight = HoldDragConfigProjection.Project("{\"ResizeCenter\":0}");
        CheckEqual("W4 投影：旧 0（固定改右下）按 0 保留", fixedRight.Tuning.ResizeCenter, 0);
        HoldDragEffective nearestEdge = HoldDragConfigProjection.Project("{\"ResizeCenter\":3}");
        CheckEqual("W4 投影：旧 3（最近边单轴）映射成 3", nearestEdge.Tuning.ResizeCenter, 3);
        HoldDragEffective negGap = HoldDragConfigProjection.Project("{\"SnapGap\":-40}");
        CheckEqual("W4 投影（反例）：负留缝夹到 0", negGap.Snap.GapPx, 0.0);
        bool normalizeOk = true;
        try
        {
            negGap.Snap.Normalize();
            negGap.Tuning.Normalize();
        }
        catch (Exception ex)
        {
            normalizeOk = false;
            Check("W4 投影（反例）：负留缝 Normalize 不抛", false, ex.Message);
        }
        if (normalizeOk) Check("W4 投影（反例）：负留缝 Normalize 不抛", true);

        // 映射表逐格对账：四档恒等保留（固定右下 / 四向扩张 / 抓中改移动 / 最近边单轴）。
        CheckEqual("W4 映射：ResizeCenter 0→0", HoldDragConfigProjection.MapResizeCenter(0), 0);
        CheckEqual("W4 映射：ResizeCenter 1→1", HoldDragConfigProjection.MapResizeCenter(1), 1);
        CheckEqual("W4 映射：ResizeCenter 2→2", HoldDragConfigProjection.MapResizeCenter(2), 2);
        CheckEqual("W4 映射：ResizeCenter 3→3", HoldDragConfigProjection.MapResizeCenter(3), 3);
        CheckEqual("W4 映射：ResizeCenter 未知值按四向扩张", HoldDragConfigProjection.MapResizeCenter(9), 1);
        CheckEqual("W4 映射：ResizeCenter 负值按四向扩张", HoldDragConfigProjection.MapResizeCenter(-1), 1);

        CheckEqual("W4 映射：ZoomFrac 16 → 6%/格", HoldDragConfigProjection.MapResizeRate(16), 6);
        CheckEqual("W4 映射：ZoomFrac 8 → 13%/格", HoldDragConfigProjection.MapResizeRate(8), 13);
        CheckEqual("W4 映射：ZoomFrac 20 → 5%/格", HoldDragConfigProjection.MapResizeRate(20), 5);
        CheckEqual("W4 映射：ZoomFrac 32 → 3%/格", HoldDragConfigProjection.MapResizeRate(32), 3);
        CheckEqual("W4 映射：ZoomFrac 64 → 2%/格", HoldDragConfigProjection.MapResizeRate(64), 2);
        CheckEqual("W4 映射：ZoomFrac 2 → 上限 32%/格", HoldDragConfigProjection.MapResizeRate(2), 32);
        CheckEqual("W4 映射：ZoomFrac 1 按至少 2 算", HoldDragConfigProjection.MapResizeRate(1), 32);
        CheckEqual("W4 映射：ZoomFrac 255 → 下限 1%/格", HoldDragConfigProjection.MapResizeRate(255), 1);

        // 新装用户（没存过 HoldDragJson）吃新引擎出厂值：长按 150 / 吸附 14 / 留缝 10 / 每格 5%。
        HoldDragEffective fresh = HoldDragConfigProjection.Project("");
        CheckEqual("W4 默认（新装）：长按 150 ms", fresh.Tuning.HoldDelayMs, 150);
        CheckEqual("W4 默认（新装）：吸附 14 px", fresh.Snap.EdgeThresholdPx, 14.0);
        CheckEqual("W4 默认（新装）：留缝 10 px", fresh.Snap.GapPx, 10.0);
        CheckEqual("W4 默认（新装）：缩放每格 5%", fresh.Tuning.ResizeRate, 5);
        CheckEqual("W4 默认（新装）：ResizeCenter 四向扩张", fresh.Tuning.ResizeCenter, 1);
        CheckEqual("W4 默认（新装）：触发键是回车 (0x0D)", fresh.TriggerVk, 0x0D);
        Check("W4 默认（新装）：触发键不是鼠标键", !fresh.TriggerIsMouse);
        Check("W4 默认（新装）：AutoSnap 两轴都贴", fresh.Snap.SnapToWorkArea && fresh.Snap.SnapToNeighbors);

        // AutoSnap 四档：0 关 / 1 只贴屏边 / 2、3 再加邻窗（内侧档没有等价物，2 与 3 合并）。
        (int Level, bool Work, bool Neighbor)[] levels = { (0, false, false), (1, true, false), (2, true, true), (3, true, true) };
        foreach ((int level, bool work, bool neighbor) in levels)
        {
            HoldDragEffective eff = HoldDragConfigProjection.Project("{\"AutoSnap\":" + level + "}");
            Check($"W4 投影：AutoSnap={level} → 贴工作区 {work} / 贴邻窗 {neighbor}",
                eff.Snap.SnapToWorkArea == work && eff.Snap.SnapToNeighbors == neighbor,
                $"{eff.Snap.SnapToWorkArea}/{eff.Snap.SnapToNeighbors}");
        }
        HoldDragEffective aeroOff = HoldDragConfigProjection.Project("{\"AeroSnap\":false,\"AutoSnap\":3}");
        Check("W4 投影：AeroSnap 关掉连屏幕边也不贴", !aeroOff.Snap.SnapToWorkArea && aeroOff.Snap.SnapToNeighbors);

        // 触发键旧语法（唯一真源 K:0xNN / K:LAlt / M:n）。
        HoldDragEffective mouseX1 = HoldDragConfigProjection.Project("{\"TriggerKey\":\"M:1\"}");
        CheckEqual("W4 触发键：M:1 是鼠标侧键 X1", mouseX1.TriggerVk, 0x05);
        Check("W4 触发键：M:1 认作鼠标键", mouseX1.TriggerIsMouse);
        CheckEqual("W4 触发键：K:LAlt 是左 Alt", HoldDragConfigProjection.Project("{\"TriggerKey\":\"K:LAlt\"}").TriggerVk, 0xA4);
        CheckEqual("W4 触发键：K:RShift 是右 Shift", HoldDragConfigProjection.Project("{\"TriggerKey\":\"K:RShift\"}").TriggerVk, 0xA1);
        CheckEqual("W4 触发键：认不出来的键退回回车", HoldDragConfigProjection.Project("{\"TriggerKey\":\"nonsense\"}").TriggerVk, 0x0D);
        Check("W4 触发键：空配置的触发键是 K:0x0D", fresh.Document.TriggerChord == HoldDragKeyText.DefaultTrigger);
        Check("W4 触发键：TryParseLegacy 拒空串与坏串",
            !KeyName.TryParseLegacy("", out _) && !KeyName.TryParseLegacy("K:0x00", out _) && !KeyName.TryParseLegacy("X:1", out _));
        Check("W4 触发键：TryParseLegacy 认小写 K:0xNN", KeyName.TryParseLegacy("K:0x0d", out int vk0d) && vk0d == 0x0D);

        // 黑名单：默认沿用旧窗口名册（不换新库自带那 5 条）；进程名带 .exe 两种写法都收。
        CheckEqual("W4 黑名单：默认 5 条（沿用旧窗口名册，一条一名册项）", fresh.Blacklist.Count, 5);
        Check("W4 黑名单：任务视图窗口照旧排除", fresh.Blacklist.IsBlocked("MultitaskingViewFrame", "", BlockedActions.Both));
        Check("W4 黑名单：任务栏切换窗口照旧排除", fresh.Blacklist.IsBlocked("TaskSwitcherWnd", "", BlockedActions.Both));
        Check("W4 黑名单：普通窗口不拦", !fresh.Blacklist.IsBlocked("Chrome_WidgetWin_1", "chrome", BlockedActions.Both));
        HoldDragEffective procRule = HoldDragConfigProjection.Project("{\"ProcessBlacklist\":\"game*.exe\"}");
        Check("W4 黑名单：进程名带 .exe 两种写法都收",
            procRule.Blacklist.IsBlocked("", "game1", BlockedActions.Both)
            && procRule.Blacklist.IsBlocked("", "game1.exe", BlockedActions.Both));
        CheckEqual("W4 黑名单：新库自带 6 条默认不混进旧名册", Blacklist.Default.Count, 6);

        // F-01 修订：窗口例外是「左（进程 / 去 .exe / 标题，三者 OR）且 右（窗口类）」的复合规则；
        // 默认名册的 Volume Control|Windows.UI.Core.CoreWindow 只拦音量控件，不拦一切 UWP 窗口。
        HoldDragEffective composite = HoldDragConfigProjection.Project(
            "{\"WindowBlacklist\":\"Notepad|NotepadClass,标题提示*|TitleClass\"}");
        Check("W4 黑名单：进程|类名 需两者同时才拦",
            composite.Blacklist.IsBlocked("NotepadClass", "notepad", BlockedActions.Both)
            && composite.Blacklist.IsBlocked("NotepadClass", "Notepad.exe", BlockedActions.Both)
            && !composite.Blacklist.IsBlocked("NotepadClass", "chrome", BlockedActions.Both)
            && !composite.Blacklist.IsBlocked("OtherClass", "notepad", BlockedActions.Both));
        Check("W4 黑名单：左边可按窗口标题匹配（仍要与类名同时命中）",
            composite.Blacklist.IsBlocked("TitleClass", "chrome", "标题提示 - 记事本", BlockedActions.Both)
            && !composite.Blacklist.IsBlocked("TitleClass", "chrome", "别的标题", BlockedActions.Both)
            && !composite.Blacklist.IsBlocked("OtherClass", "chrome", "标题提示 - 记事本", BlockedActions.Both));
        Check("W4 黑名单：默认名册只拦音量控件，不把 Windows.UI.Core.CoreWindow 整类拦",
            !fresh.Blacklist.IsBlocked("Windows.UI.Core.CoreWindow", "calc", "计算器", BlockedActions.Both)
            && fresh.Blacklist.IsBlocked("Windows.UI.Core.CoreWindow", "SystemSettings", "Volume Control", BlockedActions.Both)
            && fresh.Blacklist.IsBlocked("#32770", "anything", BlockedActions.Both));

        // SnapList：无标题窗口类仍按旧名单投影给宿主。
        CheckEqual("W4 SnapList：默认 5 个无标题窗口类", fresh.CaptionlessSnapClasses.Count, 5);
        Check("W4 SnapList：含 SpotifyMainWindow", fresh.CaptionlessSnapClasses.Contains("SpotifyMainWindow"));

        // 文档解析与夹取：坏 JSON 退回出厂值，越界值夹回旧版本认可的区间。
        DragSettings bad = DragSettings.Parse("{ not json");
        CheckEqual("W4 文档：坏 JSON 退回出厂文档", bad.HoldDelayMs, 150);
        DragSettings clamped = DragSettings.Parse(
            "{\"TriggerHoldMs\":99999,\"AutoSnap\":9,\"SnapGap\":999,\"ResizeCenter\":9,\"MoveTrans\":-5}");
        CheckEqual("W4 文档：长按夹到 2000（与 DragTuning.Normalize 一致）", clamped.HoldDelayMs, 2000);
        CheckEqual("W4 文档：AutoSnap 夹到 3", clamped.SnapMode, 3);
        CheckEqual("W4 文档：SnapGap 夹到 127", clamped.SnapGapPx, 127);
        CheckEqual("W4 文档：ResizeCenter 夹到 3", clamped.CenterResizeMode, 3);
        CheckEqual("W4 文档：MoveTrans 夹到 0", clamped.MoveOpacity, 0);
        Check("W4 文档：序列化再解析往返一致", DragSettings.Parse(clamped.Serialize()).Serialize() == clamped.Serialize());

        // Wave J：旧键只读新键 —— 旧 HoldDragJson 键名由 Compat/LegacyConfig 的 set-only 属性读入。
        DragSettings migrated = DragSettings.Parse(
            "{\"TriggerKey\":\"K:0x0D\",\"TriggerHoldMs\":321,\"AutoSnap\":1,"
            + "\"SnapThreshold\":30,\"SnapGap\":-8,\"ZoomFrac\":10,\"MoveTrans\":200,\"CenterFraction\":40}");
        Check("W4 旧键迁移：旧 JSON 键落到新属性",
            migrated.TriggerChord == "K:0x0D" && migrated.HoldDelayMs == 321 && migrated.SnapMode == 1
            && migrated.SnapEdgePx == 30 && migrated.SnapGapPx == -8 && migrated.ZoomDivisor == 10
            && migrated.MoveOpacity == 200 && migrated.CenterBandPct == 40,
            $"hold={migrated.HoldDelayMs} snap={migrated.SnapMode} zoom={migrated.ZoomDivisor} op={migrated.MoveOpacity}");
        string migratedJson = migrated.Serialize();
        Check("W4 旧键迁移：写回只有新键（TriggerChord / HoldDelayMs / ZoomDivisor …），旧键一个不写",
            migratedJson.Contains("\"TriggerChord\":\"K:0x0D\"", StringComparison.Ordinal)
            && migratedJson.Contains("\"HoldDelayMs\":321", StringComparison.Ordinal)
            && migratedJson.Contains("\"ZoomDivisor\":10", StringComparison.Ordinal)
            && !migratedJson.Contains("\"TriggerKey\"", StringComparison.Ordinal)
            && !migratedJson.Contains("\"TriggerHoldMs\"", StringComparison.Ordinal)
            && !migratedJson.Contains("\"AutoSnap\"", StringComparison.Ordinal)
            && !migratedJson.Contains("\"ZoomFrac\"", StringComparison.Ordinal),
            migratedJson);
        Check("W4 文档：出厂鼠标动作为 左=移动 右/中=缩放",
            bad.LeftButtonAction == HoldDragActions.Move && bad.RightButtonAction == HoldDragActions.Resize && bad.MiddleButtonAction == HoldDragActions.Resize);
        CheckEqual("W4 动作：认不出来的动作 id 规整成 Nothing", HoldDragActions.Normalize("teleport"), HoldDragActions.Nothing);
    }

    /// <summary>直接钉三个契约库类型的默认值与读入夹取（不经过旧配置投影）。</summary>
    private static void TestHoldDragContractValues()
    {
        DragTuning dt = DragTuning.Default;
        CheckEqual("W4 契约：DragTuning 默认 CenterFraction=24", dt.CenterFraction, 24);
        CheckEqual("W4 契约：DragTuning 默认 SidesFraction=255", dt.SidesFraction, 255);
        CheckEqual("W4 契约：DragTuning 默认 MoveTrans=255", dt.MoveTrans, 255);
        CheckEqual("W4 契约：DragTuning 默认 MoveRate=2", dt.MoveRate, 2);
        CheckEqual("W4 契约：DragTuning 默认 ResizeRate=5", dt.ResizeRate, 5);
        CheckEqual("W4 契约：DragTuning 默认 ResizeCenter=1", dt.ResizeCenter, 1);
        Check("W4 契约：DragTuning 默认 ResizeBothAxes=true", dt.ResizeBothAxes);
        CheckEqual("W4 契约：DragTuning 默认 ResizeAxesThreshold=60", dt.ResizeAxesThreshold, 60);
        CheckEqual("W4 契约：DragTuning 默认 HoldDelayMs=150", dt.HoldDelayMs, 150);
        CheckEqual("W4 契约：DragTuning 默认最小宽 120", dt.MinWindowWidth, 120);
        CheckEqual("W4 契约：DragTuning 默认最小高 90", dt.MinWindowHeight, 90);
        CheckEqual("W4 契约：DragTuning 默认 ResizeFineRate=2", dt.ResizeFineRate, 2);
        CheckEqual("W4 契约：DragTuning 默认 AutoRemaximize=1", dt.AutoRemaximize, 1);
        Check("W4 契约：DragTuning 默认 AutoFocus=false", !dt.AutoFocus);
        CheckEqual("W4 契约：DragTuning 默认 RefreshDelayMs=0", dt.RefreshDelayMs, 0);

        DragTuning dn = new DragTuning
        {
            ResizeCenter = 2, CenterFraction = 999, MoveTrans = -5, HoldDelayMs = 99999, ResizeRate = 77,
        }.Normalize();
        CheckEqual("W4 契约：Normalize 保留 ResizeCenter 2", dn.ResizeCenter, 2);
        CheckEqual("W4 契约：Normalize 把负 ResizeCenter 归到 1", new DragTuning { ResizeCenter = -1 }.Normalize().ResizeCenter, 1);
        CheckEqual("W4 契约：Normalize 保留 ResizeCenter 0", new DragTuning { ResizeCenter = 0 }.Normalize().ResizeCenter, 0);
        CheckEqual("W4 契约：Normalize 保留 ResizeCenter 3", new DragTuning { ResizeCenter = 3 }.Normalize().ResizeCenter, 3);
        CheckEqual("W4 契约：Normalize 把 CenterFraction 夹到 512", dn.CenterFraction, 512);
        CheckEqual("W4 契约：Normalize 把 MoveTrans 夹到 0", dn.MoveTrans, 0);
        CheckEqual("W4 契约：Normalize 把 HoldDelayMs 夹到 2000", dn.HoldDelayMs, 2000);
        CheckEqual("W4 契约：Normalize 把 ResizeRate 夹到 32", dn.ResizeRate, 32);
        CheckEqual("W4 契约：Normalize 把 ResizeFineRate 下限 1", new DragTuning { ResizeFineRate = 0 }.Normalize().ResizeFineRate, 1);
        CheckEqual("W4 契约：Normalize 把 ResizeFineRate 上限 32", new DragTuning { ResizeFineRate = 99 }.Normalize().ResizeFineRate, 32);
        CheckEqual("W4 契约：Normalize 把 AutoRemaximize 夹到 0..2", new DragTuning { AutoRemaximize = 9 }.Normalize().AutoRemaximize, 2);
        CheckEqual("W4 契约：Normalize 把 RefreshDelayMs 夹到 0..255", new DragTuning { RefreshDelayMs = 999 }.Normalize().RefreshDelayMs, 255);

        DragTuning round = DragTuning.Default with
        {
            CenterFraction = 30, ResizeRate = 7, HoldDelayMs = 180, ResizeBothAxes = false,
            ResizeFineRate = 4, AutoRemaximize = 2, AutoFocus = true, RefreshDelayMs = 12,
        };
        Check("W4 契约：DragOptionsWire 往返一致",
            DragOptionsWire.FromWire(DragOptionsWire.ToWire(round)) == round.Normalize());
        Check("W4 契约：DragOptionsWire 写出新键 15 个",
            DragOptionsWire.ToWire(round).Count == 15
            && DragOptionsWire.ToWire(round).ContainsKey(nameof(DragTuning.ResizeFineRate))
            && DragOptionsWire.ToWire(round).ContainsKey(nameof(DragTuning.AutoRemaximize))
            && DragOptionsWire.ToWire(round).ContainsKey(nameof(DragTuning.AutoFocus))
            && DragOptionsWire.ToWire(round).ContainsKey(nameof(DragTuning.RefreshDelayMs)));

        SnapTuning st = SnapTuning.Default;
        CheckEqual("W4 契约：SnapTuning 默认 EdgeThresholdPx=14", st.EdgeThresholdPx, 14.0);
        CheckEqual("W4 契约：SnapTuning 默认 NeighborThresholdPx=16", st.NeighborThresholdPx, 16.0);
        CheckEqual("W4 契约：SnapTuning 默认 GapPx=10", st.GapPx, 10.0);
        CheckEqual("W4 契约：SnapTuning 默认 GapWeight=1", st.GapWeight, 1.0);
        CheckEqual("W4 契约：SnapTuning 默认 AlignPenaltyPerPx=0.25", st.AlignPenaltyPerPx, 0.25);
        Check("W4 契约：SnapTuning 默认两轴都贴", st.SnapToWorkArea && st.SnapToNeighbors);
        Check("W4 契约：SnapTuning 默认内侧档与 Aero 贴边区开着", st.SnapInside && st.AeroZones);
        CheckEqual("W4 契约：SnapTuning 默认 AeroEdgeBandPx=8", st.AeroEdgeBandPx, 8.0);
        CheckEqual("W4 契约：SnapTuning 默认 AeroCornerBandPx=48", st.AeroCornerBandPx, 48.0);

        SnapTuning sn = new SnapTuning { EdgeThresholdPx = -5, GapPx = 999, GapWeight = double.NaN }.Normalize();
        CheckEqual("W4 契约：SnapTuning.Normalize 把负阈值夹到 0", sn.EdgeThresholdPx, 0.0);
        CheckEqual("W4 契约：SnapTuning.Normalize 把留缝夹到 512", sn.GapPx, 512.0);
        CheckEqual("W4 契约：SnapTuning.Normalize 把 NaN 权重退回 1", sn.GapWeight, 1.0);
        SnapTuning snAero = new SnapTuning { AeroEdgeBandPx = 999, AeroCornerBandPx = -3 }.Normalize();
        CheckEqual("W4 契约：SnapTuning.Normalize 把 Aero 边带夹到 64", snAero.AeroEdgeBandPx, 64.0);
        CheckEqual("W4 契约：SnapTuning.Normalize 把 Aero 角带夹到 0", snAero.AeroCornerBandPx, 0.0);
        SnapTuning sw = SnapTuning.Default with
        {
            EdgeThresholdPx = 20, GapPx = 0, SnapToWorkArea = false,
            SnapInside = false, AeroZones = false, AeroEdgeBandPx = 12, AeroCornerBandPx = 40,
        };
        Check("W4 契约：SnapOptionsWire 往返一致",
            SnapOptionsWire.FromWire(SnapOptionsWire.ToWire(sw)) == sw.Normalize());
        CheckEqual("W4 契约：SnapOptionsWire 写出新键 11 个", SnapOptionsWire.ToWire(sw).Count, 11);

        Translucency opaque = Translucency.FromAlpha(255);
        Check("W4 契约：255 是完全不透明", opaque.IsOpaque && !opaque.Dims);
        Translucency dim = Translucency.FromAlpha(128);
        Check("W4 契约：128 是拖拽期变暗", dim.Dims && !dim.IsOpaque);
        CheckNear("W4 契约：128/255 的不透明度", (float)dim.Opacity, 128f / 255f, 0.001f);
        CheckEqual("W4 契约：变暗时改窗口 alpha", dim.ApplyTo(255), 128);
        CheckEqual("W4 契约：不透明哨兵不改窗口 alpha", opaque.ApplyTo(200), 200);

        CheckEqual("W4 CLI：旗标名不变", HoldDragConfigCliContract.Flag, "--holddrag-config");
        CheckEqual("W4 CLI：报告文件名不变", HoldDragConfigCliContract.ReportFileName, "holddrag-config.txt");
        Check("W4 CLI：报告结尾提示不变",
            HoldDragConfigCliContract.FooterLine.Contains("设置 → 按住拖拽", StringComparison.Ordinal));
        Rect probe = HoldDragConfigCliContract.ProbeWindow;
        Check("W4 CLI：九宫格探针窗口 400x300 @ 100,100",
            probe.X == 100 && probe.Y == 100 && probe.Width == 400 && probe.Height == 300);

        CheckEqual("W4 CLI 判词：移动 → 换成移动",
            HoldDragConfigCliContract.Verdict(new NineGridRow("r", new PointD(0, 0), "Center", "Center", "移动")), "换成移动");
        CheckEqual("W4 CLI 判词：宽高同时变原样输出",
            HoldDragConfigCliContract.Verdict(new NineGridRow("r", new PointD(0, 0), "Center", "Center", "宽高同时变")),
            "宽高同时变");
        CheckEqual("W4 CLI 判词：四向扩张原样输出",
            HoldDragConfigCliContract.Verdict(new NineGridRow("r", new PointD(0, 0), "Center", "Center", "四向扩张（宽高同时变）")),
            "四向扩张（宽高同时变）");
        CheckEqual("W4 CLI 判词：只变宽 → 单轴（只变宽）",
            HoldDragConfigCliContract.Verdict(new NineGridRow("r", new PointD(0, 0), "Left", "Center", "只变宽")), "单轴（只变宽）");
        CheckEqual("W4 CLI 判词：只变高 → 单轴（只变高）",
            HoldDragConfigCliContract.Verdict(new NineGridRow("r", new PointD(0, 0), "Center", "Top", "只变高")), "单轴（只变高）");
        CheckEqual("W4 CLI 判词：无变化 → 无变化",
            HoldDragConfigCliContract.Verdict(new NineGridRow("r", new PointD(0, 0), "Center", "Center", "无变化")), "无变化");
        CheckEqual("W4 CLI 判词：未知判词原样返回",
            HoldDragConfigCliContract.Verdict(new NineGridRow("r", new PointD(0, 0), "Center", "Center", "别的")), "别的");

        CheckEqual("W4 CLI：ResizeCenter 0 标签沿用旧原文", HoldDragConfigProbe.ResizeCenterLabel(0), "（固定改右下）");
        CheckEqual("W4 CLI：ResizeCenter 1 标签沿用旧原文", HoldDragConfigProbe.ResizeCenterLabel(1), "（四向扩张，出厂值）");
        CheckEqual("W4 CLI：ResizeCenter 2 标签沿用旧原文", HoldDragConfigProbe.ResizeCenterLabel(2), "（转成移动）");
        CheckEqual("W4 CLI：ResizeCenter 3 标签沿用旧原文", HoldDragConfigProbe.ResizeCenterLabel(3), "（按最近的一条边 —— 单轴）");
        CheckEqual("W4 CLI：未知 ResizeCenter 标签", HoldDragConfigProbe.ResizeCenterLabel(7), "（未知，按四向扩张处理）");

        IReadOnlyList<NineGridRow> grid = HoldDragConfigProbe.NineGrid(HoldDragConfigCliContract.ProbeWindow, DragTuning.Default);
        CheckEqual("W4 CLI：九宫格正好 9 行", grid.Count, 9);
        CheckEqual("W4 CLI：正中间一格判四向扩张", grid[4].Verdict, "四向扩张（宽高同时变）");
        CheckEqual("W4 CLI：正中间一格边名为 Center/Center", grid[4].EdgeX + "/" + grid[4].EdgeY, "Center/Center");
        CheckEqual("W4 CLI：左上角判宽高同时变", grid[0].Verdict, "宽高同时变");
        CheckEqual("W4 CLI：上边中判单轴（只变高）", grid[1].Verdict, "只变高");

        IReadOnlyList<NineGridRow> fixedGrid = HoldDragConfigProbe.NineGrid(
            HoldDragConfigCliContract.ProbeWindow, new DragTuning { ResizeCenter = 0 });
        Check("W4 CLI：ResizeCenter=0 时正中间固定改右下（Right/Bottom，宽高同时变）",
            fixedGrid[4].EdgeX == "Right" && fixedGrid[4].EdgeY == "Bottom" && fixedGrid[4].Verdict == "宽高同时变",
            fixedGrid[4].ToString());
        Check("W4 CLI：ResizeCenter=0 时没有任何一格换成移动",
            fixedGrid.All(r => r.Verdict != "换成移动"));

        IReadOnlyList<NineGridRow> moveGrid = HoldDragConfigProbe.NineGrid(
            HoldDragConfigCliContract.ProbeWindow, new DragTuning { ResizeCenter = 2 });
        Check("W4 CLI：ResizeCenter=2 时只有正中间一格换成移动",
            moveGrid.Count == 9 && moveGrid[4].Verdict == "换成移动"
            && moveGrid.Where((_, i) => i != 4).All(r => r.Verdict != "换成移动"),
            string.Join(" | ", moveGrid.Select(r => r.Label + ":" + r.Verdict)));

        IReadOnlyList<NineGridRow> nearGrid = HoldDragConfigProbe.NineGrid(
            HoldDragConfigCliContract.ProbeWindow, new DragTuning { ResizeCenter = 3 });
        Check("W4 CLI：ResizeCenter=3 时正中间按最近边（平手取 Top）只变高",
            nearGrid[4].EdgeX == "Center" && nearGrid[4].EdgeY == "Top" && nearGrid[4].Verdict == "只变高",
            nearGrid[4].ToString());

        TestHoldDragOriginFeatures();
    }

    /// <summary>
    /// 原创能力补齐：四档 ResizeCenter、贴边分屏（AeroZones）、修饰键
    /// （Ctrl 夹屏 / Shift 锁轴与细调缩放 / Space 临时关吸附）、邻窗内侧档、
    /// 缩放贴邻窗边，以及新配置项的投影。
    /// </summary>
    private static void TestHoldDragOriginFeatures()
    {
        // ---- 投影：新补的配置面 ----
        HoldDragEffective extra = HoldDragConfigProjection.Project(
            "{\"FastZoomDivisor\":8,\"RestoreMaximizeMode\":2,\"AutoFocusOnDrag\":true,"
            + "\"FrameIntervalMs\":12,\"SnapMode\":3,\"SnapEnabled\":true}");
        CheckEqual("W4 新能力：FastZoomDivisor=8 → 细调缩放每格 13%", extra.Tuning.ResizeFineRate, 13);
        CheckEqual("W4 新能力：RestoreMaximizeMode=2 直传", extra.Tuning.AutoRemaximize, 2);
        Check("W4 新能力：AutoFocusOnDrag=true 直传", extra.Tuning.AutoFocus);
        CheckEqual("W4 新能力：FrameIntervalMs=12 直传节流", extra.Tuning.RefreshDelayMs, 12);
        Check("W4 新能力：SnapMode=3 → 邻窗内侧档打开", extra.Snap.SnapInside && extra.Snap.SnapToNeighbors);
        Check("W4 新能力：SnapEnabled=true → Aero 贴边分屏打开", extra.Snap.AeroZones);

        HoldDragEffective noInside = HoldDragConfigProjection.Project("{\"SnapMode\":2}");
        Check("W4 新能力：SnapMode=2 不给内侧档但仍贴邻窗",
            noInside.Snap.SnapToNeighbors && !noInside.Snap.SnapInside && noInside.Snap.AeroZones);
        HoldDragEffective noAero = HoldDragConfigProjection.Project("{\"SnapEnabled\":false,\"SnapMode\":3}");
        Check("W4 新能力：SnapEnabled=false 关掉 Aero 贴边分屏与工作区吸附",
            !noAero.Snap.AeroZones && !noAero.Snap.SnapToWorkArea && noAero.Snap.SnapToNeighbors);

        // ---- AeroZones 贴边分屏 ----
        Rect monitor = new(0, 0, 1920, 1080);
        Rect workArea = new(0, 0, 1920, 1040);
        SnapTuning aero = SnapTuning.Default;
        CheckEqual("W4 贴边分屏：右边带 → 右半屏", AeroZones.Classify(new PointD(1915, 500), monitor, aero), AeroDockZone.RightHalf);
        CheckEqual("W4 贴边分屏：左边带 → 左半屏", AeroZones.Classify(new PointD(3, 500), monitor, aero), AeroDockZone.LeftHalf);
        CheckEqual("W4 贴边分屏：顶边带 → 最大化", AeroZones.Classify(new PointD(960, 3), monitor, aero), AeroDockZone.Maximize);
        CheckEqual("W4 贴边分屏：底边带 → 下半屏", AeroZones.Classify(new PointD(960, 1075), monitor, aero), AeroDockZone.BottomHalf);
        CheckEqual("W4 贴边分屏：左上角 → 左上四分之一", AeroZones.Classify(new PointD(10, 10), monitor, aero), AeroDockZone.TopLeftQuarter);
        CheckEqual("W4 贴边分屏：右下角 → 右下四分之一", AeroZones.Classify(new PointD(1910, 1070), monitor, aero), AeroDockZone.BottomRightQuarter);
        CheckEqual("W4 贴边分屏：中间区域 → 不落位", AeroZones.Classify(new PointD(960, 500), monitor, aero), AeroDockZone.None);
        CheckEqual("W4 贴边分屏：关掉 AeroZones → 永不落位",
            AeroZones.Classify(new PointD(3, 500), monitor, aero with { AeroZones = false }), AeroDockZone.None);

        Rect half = new(0, 0, 960, 520);
        Check("W4 贴边分屏：左半屏目标 = 工作区左半", AeroZones.TargetRect(AeroDockZone.LeftHalf, workArea) == new Rect(0, 0, 960, 1040));
        Check("W4 贴边分屏：右半屏目标 = 工作区右半", AeroZones.TargetRect(AeroDockZone.RightHalf, workArea) == new Rect(960, 0, 960, 1040));
        Check("W4 贴边分屏：上半屏目标 = 工作区上半", AeroZones.TargetRect(AeroDockZone.TopHalf, workArea) == new Rect(0, 0, 1920, 520));
        Check("W4 贴边分屏：下半屏目标 = 工作区下半", AeroZones.TargetRect(AeroDockZone.BottomHalf, workArea) == new Rect(0, 520, 1920, 520));
        Check("W4 贴边分屏：左上四分之一", AeroZones.TargetRect(AeroDockZone.TopLeftQuarter, workArea) == half);
        Check("W4 贴边分屏：右下四分之一", AeroZones.TargetRect(AeroDockZone.BottomRightQuarter, workArea) == new Rect(960, 520, 960, 520));
        Check("W4 贴边分屏：最大化 = 整个工作区", AeroZones.TargetRect(AeroDockZone.Maximize, workArea) == workArea);
        Rect odd = new(0, 0, 1921, 1039);
        Check("W4 贴边分屏：奇数工作区下半取整后不越界",
            AeroZones.TargetRect(AeroDockZone.BottomHalf, odd) == new Rect(0, 519, 1921, 520),
            AeroZones.TargetRect(AeroDockZone.BottomHalf, odd).ToString());

        // 双击按窗口内 3x3 格落位：中心格不改。
        Rect win = new(100, 100, 300, 300);
        CheckEqual("W4 双击落位：左上格", AeroZones.DockByPosition(win, new PointD(110, 110)), AeroDockZone.TopLeftQuarter);
        CheckEqual("W4 双击落位：上中格", AeroZones.DockByPosition(win, new PointD(250, 110)), AeroDockZone.TopHalf);
        CheckEqual("W4 双击落位：右上格", AeroZones.DockByPosition(win, new PointD(390, 110)), AeroDockZone.TopRightQuarter);
        CheckEqual("W4 双击落位：左中格", AeroZones.DockByPosition(win, new PointD(110, 250)), AeroDockZone.LeftHalf);
        CheckEqual("W4 双击落位：正中格不改", AeroZones.DockByPosition(win, new PointD(250, 250)), AeroDockZone.None);
        CheckEqual("W4 双击落位：右中格", AeroZones.DockByPosition(win, new PointD(390, 250)), AeroDockZone.RightHalf);
        CheckEqual("W4 双击落位：下中格", AeroZones.DockByPosition(win, new PointD(250, 390)), AeroDockZone.BottomHalf);
        CheckEqual("W4 双击落位：窗口外不改", AeroZones.DockByPosition(win, new PointD(50, 50)), AeroDockZone.None);

        // ---- 四档 ResizeCenter（forced 缩放路径）----
        Rect centerWin = new(100, 100, 400, 300);
        PointD center = new(300, 250);
        PointD drag = new(10, 10);
        DragIntent forcedMove = DragIntentClassifier.ClassifyWithForce(centerWin, center, drag, DragTuning.Default, DragMode.Move);
        CheckEqual("W4 四档：给 Move 会话强制力 → 仍是移动", forcedMove.Mode, DragMode.Move);
        DragIntent forcedOne = DragIntentClassifier.ClassifyWithForce(centerWin, center, drag, new DragTuning { ResizeCenter = 1 }, DragMode.Resize);
        Check("W4 四档：1 = 正中间四向扩张",
            forcedOne.Mode == DragMode.Resize && forcedOne.Edges == (ResizeEdges.Left | ResizeEdges.Top | ResizeEdges.Right | ResizeEdges.Bottom),
            forcedOne.Edges.ToString());
        DragIntent forcedZero = DragIntentClassifier.ClassifyWithForce(centerWin, center, drag, new DragTuning { ResizeCenter = 0 }, DragMode.Resize);
        Check("W4 四档：0 = 正中间固定改右下",
            forcedZero.Mode == DragMode.Resize && forcedZero.Edges == (ResizeEdges.Right | ResizeEdges.Bottom),
            forcedZero.Edges.ToString());
        DragIntent forcedTwo = DragIntentClassifier.ClassifyWithForce(centerWin, center, drag, new DragTuning { ResizeCenter = 2 }, DragMode.Resize);
        Check("W4 四档：2 = 抓正中间转成移动", forcedTwo.Mode == DragMode.Move);
        DragIntent forcedThree = DragIntentClassifier.ClassifyWithForce(centerWin, center, drag, new DragTuning { ResizeCenter = 3 }, DragMode.Resize);
        Check("W4 四档：3 = 正中间按最近边（上下更近）单轴",
            forcedThree.Mode == DragMode.Resize && forcedThree.Edges == ResizeEdges.Top, forcedThree.Edges.ToString());
        DragIntent forcedEdge = DragIntentClassifier.ClassifyWithForce(centerWin, new PointD(104, 104), drag, new DragTuning { ResizeCenter = 2 }, DragMode.Resize);
        Check("W4 四档：边带命中不受中心带策略影响",
            forcedEdge.Mode == DragMode.Resize && (forcedEdge.Edges & (ResizeEdges.Left | ResizeEdges.Top)) == (ResizeEdges.Left | ResizeEdges.Top),
            forcedEdge.Edges.ToString());
        DragIntent plain = DragIntentClassifier.Classify(centerWin, center, drag, new DragTuning { ResizeCenter = 1 });
        Check("W4 四档：普通 Classify（无绑定）在正中间仍是移动", plain.Mode == DragMode.Move);
        CheckEqual("W4 四档：NearestSide 平手取左", DragIntentClassifier.NearestSide(1, 1, 2, 2), ResizeEdges.Left);
        CheckEqual("W4 四档：NearestSide 取最近边", DragIntentClassifier.NearestSide(8, 2, 5, 6), ResizeEdges.Right);

        // ---- 修饰键约束 ----
        Check("W4 修饰键：Ctrl 夹到整屏边界",
            DragConstraints.Constrain(new PointD(-50, 40), new PointD(10, 10), DragModifiers.Control, new Rect(0, 0, 100, 100)) == new PointD(0, 40));
        Check("W4 修饰键：Shift 锁水平轴",
            DragConstraints.Constrain(new PointD(100, 20), new PointD(10, 10), DragModifiers.Shift, new Rect(0, 0, 100, 100)) == new PointD(100, 10));
        Check("W4 修饰键：Shift 锁垂直轴",
            DragConstraints.Constrain(new PointD(20, 100), new PointD(10, 10), DragModifiers.Shift, new Rect(0, 0, 100, 100)) == new PointD(10, 100));
        Check("W4 修饰键：Ctrl+Shift 先夹屏再锁轴",
            DragConstraints.Constrain(new PointD(500, 20), new PointD(10, 10), DragModifiers.Control | DragModifiers.Shift, new Rect(0, 0, 100, 100)) == new PointD(100, 10));
        Check("W4 修饰键：Space 临时关吸附、不是细调",
            DragConstraints.SuppressesSnap(DragModifiers.Space) && !DragConstraints.FineZoom(DragModifiers.Space));
        Check("W4 修饰键：Shift 是细调缩放、不关吸附",
            DragConstraints.FineZoom(DragModifiers.Shift) && !DragConstraints.SuppressesSnap(DragModifiers.Shift));
        Check("W4 修饰键：Alt 不触发任何约束",
            !DragConstraints.ClampsCursor(DragModifiers.Alt) && !DragConstraints.LocksAxis(DragModifiers.Alt)
            && !DragConstraints.SuppressesSnap(DragModifiers.Alt) && !DragConstraints.FineZoom(DragModifiers.Alt));

        // ---- 滚轮缩放：普通档与 Shift 细调档 ----
        Rect wheelBase = new(200, 200, 400, 300);
        Rect wheelNormal = WheelResizeSolver.Resize(
            wheelBase, ResizeEdges.Left | ResizeEdges.Top | ResizeEdges.Right | ResizeEdges.Bottom, WheelResizeSolver.WheelDelta, DragTuning.Default);
        CheckNear("W4 滚轮：普通档每格 5% 宽 420", (float)wheelNormal.Width, 420f, 1e-3f);
        CheckNear("W4 滚轮：普通档四向绕中心 x=190", (float)wheelNormal.X, 190f, 1e-3f);
        CheckNear("W4 滚轮：普通档高 315", (float)wheelNormal.Height, 315f, 1e-3f);
        Rect wheelFine = WheelResizeSolver.Resize(
            wheelBase, ResizeEdges.Left | ResizeEdges.Top | ResizeEdges.Right | ResizeEdges.Bottom, WheelResizeSolver.WheelDelta, DragTuning.Default, 2);
        CheckNear("W4 滚轮：Shift 细调 2% 宽 408", (float)wheelFine.Width, 408f, 1e-3f);
        CheckNear("W4 滚轮：Shift 细调绕中心 x=196", (float)wheelFine.X, 196f, 1e-3f);

        // ---- 邻窗内侧档与缩放贴邻窗 ----
        SnapTuning snap = SnapTuning.Default with
        {
            SnapToWorkArea = false, SnapToNeighbors = true, SnapInside = true, GapPx = 10, NeighborThresholdPx = 16,
        };
        Rect neighbor = new(0, 0, 500, 600);
        Rect inside = new(10, 100, 200, 200);
        Rect snappedInside = SnapSolver.Apply(inside, new[] { neighbor }, workArea, snap);
        Check("W4 吸附内侧：窗口在邻窗纵向范围内 → 左边贴齐邻窗左边",
            snappedInside == new Rect(0, 100, 200, 200), snappedInside.ToString());
        Rect noInsideRect = SnapSolver.Apply(inside, new[] { neighbor }, workArea, snap with { SnapInside = false });
        Check("W4 吸附内侧：关掉 SnapInside 不再贴邻窗内边",
            noInsideRect == inside, noInsideRect.ToString());

        Rect neighborWide = new(0, 0, 600, 500);
        Rect insideY = new(100, 10, 200, 200);
        Rect snappedInsideY = SnapSolver.Apply(insideY, new[] { neighborWide }, workArea, snap);
        Check("W4 吸附内侧：窗口在邻窗横向范围内 → 上边贴齐邻窗上边",
            snappedInsideY == new Rect(100, 0, 200, 200), snappedInsideY.ToString());

        SnapTuning resizeSnap = SnapTuning.Default with { SnapToWorkArea = false, SnapToNeighbors = true };
        Rect neighborRight = new(500, 0, 400, 600);
        Rect resizeNear = new(100, 100, 390, 300);
        Rect resizeSnapped = SnapSolver.SnapResize(resizeNear, ResizeEdges.Right, workArea, 120, 90, resizeSnap, new[] { neighborRight });
        Check("W4 缩放吸附：右边距邻窗左边界 10px 内 → 贴到邻窗边",
            resizeSnapped == new Rect(100, 100, 400, 300), resizeSnapped.ToString());
        Rect resizeNoNeighbor = SnapSolver.SnapResize(
            resizeNear, ResizeEdges.Right, workArea, 120, 90, resizeSnap with { SnapToNeighbors = false }, new[] { neighborRight });
        Check("W4 缩放吸附：关掉 SnapToNeighbors 后不贴邻窗",
            resizeNoNeighbor == resizeNear, resizeNoNeighbor.ToString());
        Rect resizeMinGuard = SnapSolver.SnapResize(
            new Rect(10, 100, 100, 300), ResizeEdges.Right, workArea, 120, 90, resizeSnap, new[] { neighborRight });
        Check("W4 缩放吸附：最小宽度压过邻窗吸附", resizeMinGuard == new Rect(10, 100, 100, 300), resizeMinGuard.ToString());
        Rect resizeWork = SnapSolver.SnapResize(new Rect(2, 100, 300, 300), ResizeEdges.Left, workArea, 120, 90, SnapTuning.Default);
        Check("W4 缩放吸附：贴工作区左边仍生效", resizeWork == new Rect(0, 100, 302, 300), resizeWork.ToString());

        // ---- 控制器联动：Dragging（Move 意图）时滚轮按右下缩放、滚轮后平移保留尺寸、Shift 细调 ----
        var wheelSnapshot = new DesktopSnapshot(new[]
        {
            new MonitorInfo(new Rect(0, 0, 1920, 1080), new Rect(0, 0, 1920, 1040), 96),
        });
        DragTuning wheelTuning = new DragTuning { ResizeRate = 5, ResizeFineRate = 2, HoldDelayMs = 150 };
        SnapTuning noSnap = SnapTuning.Default with { SnapToWorkArea = false, SnapToNeighbors = false, AeroZones = false };
        var dragWheel = new DragController(wheelSnapshot, wheelTuning, null, noSnap);
        dragWheel.PointerDown(11L, new Rect(300, 200, 400, 300), new PointD(500, 350), 0);
        dragWheel.PointerMove(new PointD(560, 400), 200_000);
        CheckEqual("W4 拖动滚轮：Dragging 的 Move 意图 edges=None", dragWheel.LastIntent.Edges, ResizeEdges.None);
        DragStep wheelStep = dragWheel.PointerWheel(WheelResizeSolver.WheelDelta, 300_000);
        Check("W4 拖动滚轮：Dragging 阶段滚一格产出 ApplyResize",
            wheelStep.Effects.Contains(DragEffect.ApplyResize), string.Join(",", wheelStep.Effects));
        Rect afterWheel = dragWheel.CommittedRect;
        CheckNear("W4 拖动滚轮：Move 意图按右下放大 5% 宽 420", (float)afterWheel.Width, 420f, 1e-3f);
        CheckNear("W4 拖动滚轮：右下放大不动左上角 x=360", (float)afterWheel.X, 360f, 1e-3f);
        CheckNear("W4 拖动滚轮：右下放大高 315", (float)afterWheel.Height, 315f, 1e-3f);
        dragWheel.PointerMove(new PointD(600, 430), 400_000);
        Rect afterMoveWheel = dragWheel.CommittedRect;
        Check("W4 拖动滚轮：滚轮后继续平移保留缩放尺寸",
            Math.Abs(afterMoveWheel.Width - 420.0) < 1e-3 && Math.Abs(afterMoveWheel.Height - 315.0) < 1e-3
            && Math.Abs(afterMoveWheel.X - 400.0) < 1e-3 && Math.Abs(afterMoveWheel.Y - 280.0) < 1e-3,
            afterMoveWheel.ToString());
        dragWheel.PointerWheel(WheelResizeSolver.WheelDelta, 500_000, DragModifiers.Shift);
        Rect wheelFineRect = dragWheel.CommittedRect;
        CheckNear("W4 拖动滚轮：Shift 细调 2% 宽 428", (float)wheelFineRect.Width, 428f, 1e-3f);
        CheckNear("W4 拖动滚轮：Shift 细调高 321", (float)wheelFineRect.Height, 321f, 1e-3f);
        CheckNear("W4 拖动滚轮：Shift 细调仍不动左上角 x=400", (float)wheelFineRect.X, 400f, 1e-3f);
        dragWheel.PointerUp(new PointD(600, 430), 600_000);

        // ---- 控制器联动：贴边分屏落位、空格临时关掉落位、离开边带恢复原尺寸 ----
        var aeroCtl = new DragController(wheelSnapshot, wheelTuning, null, SnapTuning.Default with { SnapToWorkArea = false, SnapToNeighbors = false, AeroZones = true });
        aeroCtl.PointerDown(12L, new Rect(600, 400, 400, 300), new PointD(800, 550), 0);
        aeroCtl.PointerMove(new PointD(4, 550), 200_000, DragModifiers.Space);
        Rect spaceHeld = aeroCtl.CommittedRect;
        Check("W4 贴边分屏联动：按空格时不落位、只跟光标平移",
            spaceHeld == new Rect(-196, 400, 400, 300), spaceHeld.ToString());
        aeroCtl.PointerMove(new PointD(4, 550), 300_000, DragModifiers.None);
        Check("W4 贴边分屏联动：松开空格仍在左边带 → 落到左半屏",
            aeroCtl.CommittedRect == AeroZones.TargetRect(AeroDockZone.LeftHalf, new Rect(0, 0, 1920, 1040)),
            aeroCtl.CommittedRect.ToString());
        aeroCtl.PointerMove(new PointD(960, 520), 400_000, DragModifiers.None);
        Rect restoredAero = aeroCtl.CommittedRect;
        Check("W4 贴边分屏联动：离开边带从原矩形恢复、不保留半屏尺寸",
            restoredAero == new Rect(760, 370, 400, 300), restoredAero.ToString());
        aeroCtl.PointerUp(new PointD(960, 520), 500_000);

        TestGeometryPumpQueueOrdering();
    }

    /// <summary>
    /// 几何泵队列的排序契约（Wave N 后竞态修复）：自动再最大化 / 一秒后还原原先在钩子线程
    /// 与计时器线程直接写窗，泵线程可能晚一步把同一帧更早入队的普通移动帧写下去，把最大化
    /// 冲掉且之后冻结不再补写。现在三类写入同队、按入队序号落地：
    ///   · 同窗口连发移动帧只留最新一份（合并，不排队）；
    ///   · 先移动后最大化 → 陈旧移动被丢弃，只落地最大化；
    ///   · 最大化之后的新移动（新会话）→ 最大化在前、移动在后；
    ///   · 一秒后还原 + 补推最新矩形 → 还原在前、新移动在后（更早的旧移动丢弃）；
    ///   · 最大化尚未落地就到点还原 → 仍按最大化→还原顺序；
    ///   · 透明度独立合并为最新一份；多窗口分桶互不串。
    /// </summary>
    private static void TestGeometryPumpQueueOrdering()
    {
        static string Describe(List<GeometryWriteBatch> batches) => string.Join(" | ", batches.Select(b =>
            $"0x{b.Hwnd:X}:[{string.Join(",", b.Ops.Select(o => $"{o.Kind}@{o.Sequence}/{o.Ordinal}"))}]"
            + (b.HasAlpha ? $":a={b.Alpha}" : "")));

        var r1 = new Host.PixelRect(10, 20, 410, 320);
        var r2 = new Host.PixelRect(30, 40, 430, 340);
        var r3 = new Host.PixelRect(50, 60, 450, 360);
        var work = new Host.PixelRect(0, 0, 1920, 1040);

        // ① 连发多帧同窗口合并，只留最新一份；排空后无残留。
        var queue = new GeometryPumpQueue();
        queue.EnqueueMove(0x101, r1, 1);
        queue.EnqueueMove(0x101, r2, 2);
        queue.EnqueueMove(0x101, r3, 3);
        List<GeometryWriteBatch> burst = queue.DrainAll();
        Check("W4 几何泵队列：连发三帧同批只留最新一帧",
            burst.Count == 1 && burst[0].Hwnd == 0x101 && burst[0].Ops.Count == 1
            && burst[0].Ops[0].Kind == GeometryWriteKind.Move && burst[0].Ops[0].Rect == r3
            && burst[0].Ops[0].Ordinal == 3,
            Describe(burst));
        Check("W4 几何泵队列：排空后无残留", !queue.HasPending && queue.DrainAll().Count == 0);

        // ② 先移动、后最大化：陈旧的移动帧被丢弃，只落地最大化（不会被泵晚写盖掉最大化）。
        queue = new GeometryPumpQueue();
        queue.EnqueueMove(0x201, r1, 5);
        queue.EnqueueMaximize(0x201, work);
        List<GeometryWriteBatch> maxOnly = queue.DrainAll();
        Check("W4 几何泵队列：先移动后最大化 → 陈旧移动丢弃、仅最大化",
            maxOnly.Count == 1 && maxOnly[0].Ops.Count == 1
            && maxOnly[0].Ops[0].Kind == GeometryWriteKind.Maximize && maxOnly[0].Ops[0].Rect == work,
            Describe(maxOnly));

        // ③ 最大化之后的新移动（如新会话首帧）：最大化在前、移动在后。
        queue = new GeometryPumpQueue();
        queue.EnqueueMaximize(0x301, work);
        queue.EnqueueMove(0x301, r2, 7);
        List<GeometryWriteBatch> maxThenMove = queue.DrainAll();
        Check("W4 几何泵队列：最大化在前、其后新移动在后（按入队顺序）",
            maxThenMove.Count == 1 && maxThenMove[0].Ops.Count == 2
            && maxThenMove[0].Ops[0].Kind == GeometryWriteKind.Maximize && maxThenMove[0].Ops[0].Rect == work
            && maxThenMove[0].Ops[1].Kind == GeometryWriteKind.Move && maxThenMove[0].Ops[1].Rect == r2,
            Describe(maxThenMove));

        // ④ 一秒后还原 + 补推最新矩形：还原在前、新移动在后，更早的旧移动被丢弃。
        queue = new GeometryPumpQueue();
        queue.EnqueueMove(0x401, r1, 8);
        queue.EnqueueMaximize(0x401, work);
        List<GeometryWriteBatch> maxFirst = queue.DrainAll();
        Check("W4 几何泵队列：还原前先落地最大化",
            maxFirst.Count == 1 && maxFirst[0].Ops.Count == 1
            && maxFirst[0].Ops[0].Kind == GeometryWriteKind.Maximize,
            Describe(maxFirst));
        queue.EnqueueMove(0x401, r1, 9);      // 冻结前同帧/残留的旧移动
        queue.EnqueueRestore(0x401);
        queue.EnqueueMove(0x401, r2, 10);     // 还原后补推的最新矩形
        List<GeometryWriteBatch> restoreThenMove = queue.DrainAll();
        Check("W4 几何泵队列：还原后补推 → 还原在前、新移动在后、旧移动丢弃",
            restoreThenMove.Count == 1 && restoreThenMove[0].Ops.Count == 2
            && restoreThenMove[0].Ops[0].Kind == GeometryWriteKind.Restore
            && restoreThenMove[0].Ops[1].Kind == GeometryWriteKind.Move
            && restoreThenMove[0].Ops[1].Rect == r2 && restoreThenMove[0].Ops[1].Ordinal == 10,
            Describe(restoreThenMove));

        // ⑤ 最大化尚未落地就到点还原（泵被慢窗口拖住）：仍按最大化 → 还原顺序。
        queue = new GeometryPumpQueue();
        queue.EnqueueMaximize(0x501, work);
        queue.EnqueueRestore(0x501);
        List<GeometryWriteBatch> maxRestore = queue.DrainAll();
        Check("W4 几何泵队列：最大化未落地时到点还原 → 先最大化再还原",
            maxRestore.Count == 1 && maxRestore[0].Ops.Count == 2
            && maxRestore[0].Ops[0].Kind == GeometryWriteKind.Maximize
            && maxRestore[0].Ops[1].Kind == GeometryWriteKind.Restore,
            Describe(maxRestore));

        // ⑥ 还原晚于旧移动且之后没有新移动：只留还原。
        queue = new GeometryPumpQueue();
        queue.EnqueueMove(0x801, r1, 2);
        queue.EnqueueRestore(0x801);
        List<GeometryWriteBatch> restoreOnly = queue.DrainAll();
        Check("W4 几何泵队列：还原晚于旧移动 → 丢弃旧移动只留还原",
            restoreOnly.Count == 1 && restoreOnly[0].Ops.Count == 1
            && restoreOnly[0].Ops[0].Kind == GeometryWriteKind.Restore,
            Describe(restoreOnly));

        // ⑦ 透明度独立合并为最新一份，无几何操作也随批次落地。
        queue = new GeometryPumpQueue();
        queue.EnqueueAlpha(0x601, 200);
        queue.EnqueueAlpha(0x601, 255);
        List<GeometryWriteBatch> alpha = queue.DrainAll();
        Check("W4 几何泵队列：透明度合并为最新一份（无几何操作也落地）",
            alpha.Count == 1 && alpha[0].Ops.Count == 0 && alpha[0].HasAlpha && alpha[0].Alpha == 255,
            Describe(alpha));

        // ⑧ 多窗口分桶互不串：各自批次带各自的几何操作与透明度。
        queue = new GeometryPumpQueue();
        queue.EnqueueMove(0x701, r1, 1);
        queue.EnqueueMaximize(0x702, work);
        queue.EnqueueAlpha(0x702, 220);
        List<GeometryWriteBatch> multi = queue.DrainAll();
        Check("W4 几何泵队列：多窗口分桶互不串",
            multi.Count == 2
            && multi.Count(b => b.Hwnd == 0x701 && b.Ops.Count == 1
                && b.Ops[0].Kind == GeometryWriteKind.Move && !b.HasAlpha) == 1
            && multi.Count(b => b.Hwnd == 0x702 && b.Ops.Count == 1
                && b.Ops[0].Kind == GeometryWriteKind.Maximize && b.HasAlpha && b.Alpha == 220) == 1,
            Describe(multi));
    }

    /// <summary>Q15：<c>--holddrag-config</c> 报告形态 + 与 docs/golden/holddrag-config.golden.txt 逐字节对照。</summary>
    private static void TestHoldDragConfigCli()
    {
        HoldDragCliConfig freshConfig = SampleHoldDragCliConfig("");
        HoldDragConfigCliResult built = HoldDragConfigCliContract.Build(freshConfig);
        string report = built.Report;
        CheckEqual("W4 CLI：退出码 0", built.ExitCode, HoldDragConfigCliContract.ExitOk);
        Check("W4 CLI：首行写数据目录",
            report.StartsWith("按住拖拽配置（" + HoldDragGoldenDataDir + "）" + Environment.NewLine, StringComparison.Ordinal),
            report.Split('\n')[0]);
        Check("W4 CLI：含「总开关 HoldDragEnabled = 」", report.Contains("总开关 HoldDragEnabled = ", StringComparison.Ordinal));
        Check("W4 CLI：含「九宫格演算（窗口 400x300 @ 100,100）」",
            report.Contains("九宫格演算（窗口 400x300 @ 100,100）", StringComparison.Ordinal));
        Check("W4 CLI：含「四向扩张（宽高同时变）」", report.Contains("四向扩张（宽高同时变）", StringComparison.Ordinal));
        Check("W4 CLI：含「节流/步进    = 移动 2 / 缩放步进 5%」",
            report.Contains("节流/步进    = 移动 2 / 缩放步进 5%", StringComparison.Ordinal));
        Check("W4 CLI：含「同时两轴      = True（一轴在中间带时按手势收养）」",
            report.Contains("同时两轴      = True（一轴在中间带时按手势收养）", StringComparison.Ordinal));
        foreach (NineGridRow row in HoldDragConfigProbe.NineGrid(HoldDragConfigCliContract.ProbeWindow, freshConfig.Tuning))
        {
            Check($"W4 CLI：9 行抓点表含「{row.Label}」行",
                report.Contains("  " + row.Label, StringComparison.Ordinal), row.Label);
        }

        // Q15：与 golden 逐字节相同（含行尾）。仓库里找不到 golden 时按设计跳过。
        string? goldenPath = FindRepoFile("docs/golden/holddrag-config.golden.txt");
        if (goldenPath == null)
        {
            Skip("HoldDrag CLI：报告与 golden 逐字节对照", "找不到 docs/golden/holddrag-config.golden.txt（发布产物旁没有源码树）");
        }
        else
        {
            byte[] expected = File.ReadAllBytes(goldenPath);
            byte[] actual = Encoding.UTF8.GetBytes(report);
            Check("HoldDrag CLI：报告与 docs/golden/holddrag-config.golden.txt 逐字节相同",
                expected.AsSpan().SequenceEqual(actual),
                $"期望 {expected.Length} 字节 / 实际 {actual.Length} 字节");
        }

        // ResizeCenter=2（抓中间带才转成移动）：只有正中间一格写「换成移动」。
        const string moveJson = "{\"ResizeCenter\":2}";
        HoldDragCliConfig moveConfig = SampleHoldDragCliConfig(moveJson);
        string moveReport = HoldDragConfigCliContract.Build(moveConfig).Report;
        Check("W4 CLI：旧 ResizeCenter=2 的报告含「换成移动」", moveReport.Contains("换成移动", StringComparison.Ordinal));
        Check("W4 CLI：旧 ResizeCenter=2 时九宫格只有 1 行写换成移动",
            moveReport.Split('\n').Count(l => l.Contains("换成移动", StringComparison.Ordinal)) == 1,
            moveReport.Split('\n').Count(l => l.Contains("换成移动", StringComparison.Ordinal)).ToString());
        Check("W4 CLI：AutoSnap 仍打整数档（AutoSnap      = 3）",
            moveReport.Contains("AutoSnap      = 3", StringComparison.Ordinal));
        Check("W4 CLI：HoldDragJson 非空时写了长度",
            moveReport.Contains("HoldDragJson 长度 = " + moveJson.Length, StringComparison.Ordinal));
    }

    /// <summary>Q16：<c>--drag-sim</c> 的固定脚本（第一段按住中段拖动、第二段按边带后改缩放）。</summary>
    private const string DragSimScript =
        """
        # 第一段：按住窗口中部 → 静止过阈值 → 拖动 → 松手
        screen 1920 1080 96
        window 200 150 400 300 演示窗口
        down 400 300 0
        tick 200000
        move 420 310 210000
        move 560 400 260000
        up 560 400 300000
        # 第二段：按在左上角边带 → 静止过阈值 → 拖起后改缩放 → 向左上拉伸 → 松手
        down 205 155 400000
        tick 600000
        move 206 156 610000
        move 300 200 620000
        move 280 190 640000
        up 280 190 660000
        """;

    /// <summary>
    /// Q16：<c>--drag-sim</c> 纯层回放 —— 固定脚本 → 报告格式 / 退出码 / 参数校验 /
    /// 与 docs/golden/drag-sim.golden.txt 逐字节对照；并钉住「不往数据目录写文件」。
    /// </summary>
    private static void TestDragSimCli()
    {
        CheckEqual("W4 CLI：--drag-sim 旗标名不变", DragSimCliContract.Flag, "--drag-sim");
        DragSimResult built = DragSimCliContract.Build(DragSimScript);
        CheckEqual("W4 CLI：--drag-sim 正常脚本退出码 0", built.ExitCode, DragSimCliContract.ExitOk);
        string report = built.Report;
        Check("W4 CLI：--drag-sim 报告首行与结语行格式固定",
            report.StartsWith("1 down phase=HoldWait effects=BeginWait committed=200.0,150.0,400.0,300.0\r\n", StringComparison.Ordinal)
            && report.EndsWith("--- drag-sim: steps=11 final-phase=Settled\r\n", StringComparison.Ordinal),
            report.Split('\n')[0]);
        Check("W4 CLI：--drag-sim 两段各走完按住拖拽与改缩放",
            report.Contains("4 move phase=Dragging effects=ApplyMove committed=", StringComparison.Ordinal)
            && report.Contains("9 move phase=Resizing effects=ApplyResize committed=", StringComparison.Ordinal)
            && report.Contains("11 up phase=Settled effects=None committed=", StringComparison.Ordinal));
        Check("W4 跟手回归：--drag-sim 首段逐帧位移与光标 1:1（无粘性拉拽/无首帧挂起）",
            report.Contains("3 move phase=Dragging effects=BeginDrag,ApplyMove committed=220.0,160.0,400.0,300.0\r\n", StringComparison.Ordinal)
            && report.Contains("4 move phase=Dragging effects=ApplyMove committed=360.0,250.0,400.0,300.0\r\n", StringComparison.Ordinal)
            && report.Contains("5 up phase=Settled effects=None committed=360.0,250.0,400.0,300.0\r\n", StringComparison.Ordinal));

        // 两次构建逐字节一致（同一脚本恒定输出，可作回归基线）。
        DragSimResult again = DragSimCliContract.Build(DragSimScript);
        Check("W4 CLI：--drag-sim 两次构建逐字节一致",
            string.Equals(again.Report, report, StringComparison.Ordinal),
            $"{again.Report.Length} vs {report.Length}");

        // 坏脚本：未知动词 / 缺 screen / 参数不足 → 退出码 1，并指到出错行。
        DragSimResult unknown = DragSimCliContract.Build("screen 1920 1080 96\nfly 1 2 3\n");
        Check("W4 CLI：--drag-sim 未知动词 → 退出码 1 且指向第 2 行",
            unknown.ExitCode == DragSimCliContract.ExitBadScript
            && unknown.Error.Contains("第 2 行", StringComparison.Ordinal), unknown.Error);
        DragSimResult noScreen = DragSimCliContract.Build("window 100 100 200 200\ndown 150 150 0\n");
        Check("W4 CLI：--drag-sim 缺 screen → 退出码 1",
            noScreen.ExitCode == DragSimCliContract.ExitBadScript
            && noScreen.Error.Contains("screen", StringComparison.Ordinal), noScreen.Error);
        DragSimResult shortDown = DragSimCliContract.Build("screen 1920 1080 96\nwindow 100 100 200 200\ndown 150 150\n");
        Check("W4 CLI：--drag-sim 参数不足 → 退出码 1",
            shortDown.ExitCode == DragSimCliContract.ExitBadScript
            && shortDown.Error.Contains("第 3 行", StringComparison.Ordinal), shortDown.Error);

        // 缺脚本路径：用法错退出码 2；Run 不往数据目录写任何文件。
        string[] before = ListDataDirFiles();
        int usageCode = DragSimCli.Run(new[] { "--drag-sim" });
        string[] after = ListDataDirFiles();
        CheckEqual("W4 CLI：--drag-sim 缺脚本路径 → 退出码 2", usageCode, DragSimCliContract.ExitUsage);
        Check("W4 CLI：--drag-sim 不往数据目录写文件",
            before.AsSpan().SequenceEqual(after.AsSpan()), string.Join(",", after.Except(before)));

        // 与 golden 逐字节相同（仓库里找不到 golden 时按设计跳过）。
        string? goldenPath = FindRepoFile("docs/golden/drag-sim.golden.txt");
        if (goldenPath == null)
        {
            Skip("DragSim CLI：报告与 golden 逐字节对照", "找不到 docs/golden/drag-sim.golden.txt（发布产物旁没有源码树）");
        }
        else
        {
            byte[] expected = File.ReadAllBytes(goldenPath);
            byte[] actual = Encoding.UTF8.GetBytes(report);
            Check("DragSim CLI：报告与 docs/golden/drag-sim.golden.txt 逐字节相同",
                expected.AsSpan().SequenceEqual(actual),
                $"期望 {expected.Length} 字节 / 实际 {actual.Length} 字节");
        }
    }

    /// <summary>当前数据目录里的文件名清单（目录不存在时算空）。</summary>
    private static string[] ListDataDirFiles()
    {
        try
        {
            string dir = Core.AppPaths.DataDir;
            return Directory.Exists(dir) ? Directory.GetFiles(dir) : Array.Empty<string>();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }
}
