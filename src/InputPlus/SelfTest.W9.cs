using System;
using System.Collections.Generic;
using System.Linq;
using InputPlus.Core;
using InputPlus.Core.Input;
using InputPlus.Core.Settings;
using InputPlus.Core.Windows;

namespace InputPlus;

/// <summary>
/// 自检：Wave L-9（2026-12-17）——「用着用着鼠标按键突然失效，疯狂按 Esc 才恢复」。
///
/// 现场因果链（日志 15:40:03–15:40:17）：
///   按住 Caps 在层里按 Caps+Win 调出附加菜单 → 菜单（本程序窗口）成为前台 →
///   提权时低级钩子收不到投递给本进程窗口的输入 → 菜单开着时松开的 Caps 抬起
///   只有 Raw Input 看到，而 FeedFromRaw 当时把它当"钩子已处理过的重复键"丢掉 →
///   菜单关掉后 _triggerHeld/_layerActive 永久残留，层把未绑定的鼠标左右键全吞掉。
///
/// 修复：Raw Input 的物理按键状态（<see cref="IPhysicalKeyState"/>）当第二事实来源：
///   · 触发键物理抬起事件由 Raw 直接补喂给 OnTriggerUp，不被 hookJustMoved / 静默期门槛丢弃；
///   · 其余 Raw 键进来时、弹出物关闸门时、鼠标按键时、前台离开自家窗口时，按 Raw 物理状态对账；
///   · 闸门开着时的修饰键抬起照常记录并销账；自家窗口判据合并"此刻直接问系统"。
/// </summary>
public static partial class SelfTest
{
    private static void TestW9RawReconcile()
    {
        Section("Wave L-9：Raw 物理状态对账（幽灵层 / 鼠标按键失效）");
        TestW9EffectiveOwnWindow();
        TestW9PhysicalTracker();
        TestW9TriggerReconcile();
        TestW9ShortTapThroughRaw();
        TestW9GateModifiers();
    }

    /// <summary>纯判据：缓存命中自家 或 (提权且此刻前台窗口确实是本进程)。</summary>
    private static void TestW9EffectiveOwnWindow()
    {
        Check("W9 纯判据：前台监听缓存命中自家 → 自家窗口通道",
            HotkeyEngine.EffectiveOwnWindowInput(cachedOwn: true, elevated: false, foregroundSelfNow: false));
        Check("W9 纯判据：提权且此刻前台就是自己 → 自家窗口通道",
            HotkeyEngine.EffectiveOwnWindowInput(cachedOwn: false, elevated: true, foregroundSelfNow: true));
        Check("W9 纯判据：非提权不看此刻前台（避免普通进程前台同名误判）",
            !HotkeyEngine.EffectiveOwnWindowInput(cachedOwn: false, elevated: false, foregroundSelfNow: true));
        Check("W9 纯判据：提权但此刻前台不是自己 → 普通通道",
            !HotkeyEngine.EffectiveOwnWindowInput(cachedOwn: false, elevated: true, foregroundSelfNow: false));
        Check("W9 纯判据：都不是 → 普通通道",
            !HotkeyEngine.EffectiveOwnWindowInput(cachedOwn: false, elevated: false, foregroundSelfNow: false));
        Check("W9 纯判据：自己进程名判定（空/别的进程都不算）",
            HotkeyEngine.IsOwnProcess(HotkeyEngine.SelfProcessName)
            && !HotkeyEngine.IsOwnProcess("") && !HotkeyEngine.IsOwnProcess(null)
            && !HotkeyEngine.IsOwnProcess("definitely-not-inputplus.exe"));
    }

    /// <summary>Raw 物理按键状态追踪器：只记真实设备事件，注入不计。</summary>
    private static void TestW9PhysicalTracker()
    {
        var tracker = new KeyboardDeviceTracker();
        try
        {
            var adapter = new TrackerPhysicalKeyState(tracker);
            IPhysicalKeyState keys = adapter;
            CheckEqual("W9 物理状态：初始序号 0", keys.Sequence, 0L);
            Check("W9 物理状态：初始无键按着、无抬起序号",
                !keys.IsDown(VK.CapsLock) && keys.LastUpSequence(VK.CapsLock) == 0);

            tracker.TrackPhysicalForTest(VK.CapsLock, down: true, physical: true);
            Check("W9 物理状态：物理按下记入且序号前进",
                keys.IsDown(VK.CapsLock) && keys.Sequence == 1 && keys.LastUpSequence(VK.CapsLock) == 0,
                $"down={keys.IsDown(VK.CapsLock)} seq={keys.Sequence}");

            // 键盘自动重复会反复发 down：一次抬起就必须离地（集合语义，不能计数失衡）。
            tracker.TrackPhysicalForTest(VK.CapsLock, down: true, physical: true);
            tracker.TrackPhysicalForTest(VK.CapsLock, down: true, physical: true);
            tracker.TrackPhysicalForTest(VK.CapsLock, down: false, physical: true);
            Check("W9 物理状态：重复按下后一次抬起即离地，并记下抬起序号",
                !keys.IsDown(VK.CapsLock) && keys.LastUpSequence(VK.CapsLock) == keys.Sequence && keys.Sequence == 4,
                $"down={keys.IsDown(VK.CapsLock)} up={keys.LastUpSequence(VK.CapsLock)} seq={keys.Sequence}");

            long seqBefore = keys.Sequence;
            tracker.TrackPhysicalForTest(VK.CapsLock, down: true, physical: false);
            tracker.TrackPhysicalForTest(VK.CapsLock, down: false, physical: false);
            Check("W9 物理状态：注入事件不计入物理状态与序号",
                !keys.IsDown(VK.CapsLock) && keys.Sequence == seqBefore
                && keys.LastUpSequence(VK.CapsLock) == seqBefore,
                $"seq={keys.Sequence} before={seqBefore}");
        }
        finally
        {
            try { tracker.Dispose(); } catch { }
        }
    }

    /// <summary>幽灵层的四条自愈路径 + 不误伤正常长按 + 无 Raw 探针时跳过。</summary>
    private static void TestW9TriggerReconcile()
    {
        // ---- ① 现场复现：自家窗口前台、钩子刚处理过 Win 按下 → 触发键抬起只到 Raw ----
        {
            AppSettings s = WaveL9Settings(holdMs: 60);
            var queue = new ActionQueue();
            var engine = new HotkeyEngine(queue, () => s, (_, _) => true) { EnterLayerImmediatelyForTest = true };
            var phys = new FakePhysicalKeys();
            engine.PhysicalKeys = phys;
            try
            {
                engine.ForegroundProcess = HotkeyEngine.SelfProcessName;
                phys.Down(VK.CapsLock);
                engine.SimulateKey(VK.CapsLock, down: true);
                Check("W9 现场：按住 Caps 进层（前置）", engine.IsTriggerHeld && engine.ActiveLayer == 1);
                Check("W9 现场：层内未绑定鼠标左键被吞（前置症状）",
                    engine.SimulateMouseButtonForTest(0x01, down: true));
                engine.SimulateMouseButtonForTest(0x01, down: false);

                PopupInputGate.Enter();                       // 附加菜单弹出：闸门开
                phys.Up(VK.CapsLock);
                engine.FeedFromRaw(VK.CapsLock, down: false, hookCount: 42,
                    nowMs: Environment.TickCount64);           // hookCount 前进 = 钩子刚动过
                Check("W9 现场：自家窗口前台的触发键抬起不被 hookJustMoved 丢弃，层当场退出",
                    !engine.IsTriggerHeld && engine.ActiveLayer == -1,
                    $"held={engine.IsTriggerHeld} layer={engine.ActiveLayer}");
                PopupInputGate.Exit();
                bool swallowed = engine.SimulateMouseButtonForTest(0x01, down: true);
                engine.SimulateMouseButtonForTest(0x01, down: false);
                Check("W9 现场：菜单关闭后鼠标左键不再被幽灵层吞掉", !swallowed);
            }
            finally
            {
                PopupInputGate.Reset();
                engine.Dispose();
                queue.Dispose();
            }
        }

        // ---- ② 弹出物关闸门时对账：Raw 看到了抬起但引擎没收到任何键 ----
        {
            AppSettings s = WaveL9Settings(holdMs: 60);
            var queue = new ActionQueue();
            var engine = new HotkeyEngine(queue, () => s, (_, _) => true) { EnterLayerImmediatelyForTest = true };
            var phys = new FakePhysicalKeys();
            engine.PhysicalKeys = phys;
            try
            {
                engine.ForegroundProcess = HotkeyEngine.SelfProcessName;
                phys.Down(VK.CapsLock);
                engine.SimulateKey(VK.CapsLock, down: true);
                PopupInputGate.Enter();
                phys.Up(VK.CapsLock);
                Check("W9 闸门：关闸门前仍停在幽灵层（前置）", engine.IsTriggerHeld && engine.ActiveLayer == 1);
                PopupInputGate.Exit();
                Check("W9 闸门：关闸门立刻按 Raw 物理状态复位幽灵会话",
                    !engine.IsTriggerHeld && engine.ActiveLayer == -1);
                bool swallowed = engine.SimulateMouseButtonForTest(0x01, down: true);
                engine.SimulateMouseButtonForTest(0x01, down: false);
                Check("W9 闸门：复位后鼠标左键不再被吞", !swallowed);
            }
            finally
            {
                PopupInputGate.Reset();
                engine.Dispose();
                queue.Dispose();
            }
        }

        // ---- ③ 只点鼠标也能自愈（不等 Esc / 30 秒看门狗） ----
        {
            AppSettings s = WaveL9Settings(holdMs: 60);
            var queue = new ActionQueue();
            var engine = new HotkeyEngine(queue, () => s, (_, _) => true) { EnterLayerImmediatelyForTest = true };
            var phys = new FakePhysicalKeys();
            engine.PhysicalKeys = phys;
            try
            {
                engine.ForegroundProcess = HotkeyEngine.SelfProcessName;
                phys.Down(VK.CapsLock);
                engine.SimulateKey(VK.CapsLock, down: true);
                phys.Up(VK.CapsLock);                      // Raw 看到了抬起，但引擎还没被喂
                bool swallowed = engine.SimulateMouseButtonForTest(0x01, down: true);
                engine.SimulateMouseButtonForTest(0x01, down: false);
                Check("W9 鼠标自愈：点鼠标时按 Raw 物理状态复位，点击本身不再被吞",
                    !swallowed && !engine.IsTriggerHeld && engine.ActiveLayer == -1,
                    $"swallowed={swallowed} held={engine.IsTriggerHeld} layer={engine.ActiveLayer}");
            }
            finally
            {
                PopupInputGate.Reset();
                engine.Dispose();
                queue.Dispose();
            }
        }

        // ---- ④ 不误伤正常长按：真按着时序号动了也不复位 ----
        {
            AppSettings s = WaveL9Settings(holdMs: 60);
            var queue = new ActionQueue();
            var engine = new HotkeyEngine(queue, () => s, (_, _) => true) { EnterLayerImmediatelyForTest = true };
            var phys = new FakePhysicalKeys();
            engine.PhysicalKeys = phys;
            try
            {
                phys.Down(VK.CapsLock);
                engine.SimulateKey(VK.CapsLock, down: true);
                System.Threading.Thread.Sleep(330);
                phys.Down(0x41);                           // 按住期间又按了别的键（序号前进）
                bool reset = engine.ReconcileTriggerWithPhysical("自检：长按中");
                Check("W9 不误伤：长按超过 300ms 但触发键仍物理按着 → 不复位",
                    !reset && engine.IsTriggerHeld && engine.ActiveLayer == 1);
                phys.Up(0x41);
                phys.Up(VK.CapsLock);
                engine.SimulateKey(VK.CapsLock, down: false);
                Check("W9 不误伤：正常松开后干净退出", !engine.IsTriggerHeld && engine.ActiveLayer == -1);
            }
            finally
            {
                engine.Dispose();
                queue.Dispose();
            }
        }

        // ---- ⑤ 没有 Raw 探针（注册失败 / 自检未注入）：所有对账跳过，行为同旧版 ----
        {
            AppSettings s = WaveL9Settings(holdMs: 60);
            var queue = new ActionQueue();
            var engine = new HotkeyEngine(queue, () => s, (_, _) => true) { EnterLayerImmediatelyForTest = true };
            try
            {
                engine.PhysicalKeys = null;
                engine.SimulateKey(VK.CapsLock, down: true);
                bool reset = engine.ReconcileTriggerWithPhysical("自检：无探针");
                bool mods = engine.ReconcileModifiersWithPhysical("自检：无探针");
                Check("W9 无探针：触发键/修饰键对账一律跳过，不改变状态",
                    !reset && !mods && engine.IsTriggerHeld && engine.ActiveLayer == 1);
                engine.SimulateKey(VK.CapsLock, down: false);
            }
            finally
            {
                engine.Dispose();
                queue.Dispose();
            }
        }

        // ---- ⑥ 前台离开自家窗口：AppHost 走的判据（IsOwnProcess(prev)&&!IsOwnProcess(now)） ----
        {
            string self = HotkeyEngine.SelfProcessName;
            Check("W9 前台切换：从自家窗口切到别的程序命中离开判据",
                HotkeyEngine.IsOwnProcess(self) && !HotkeyEngine.IsOwnProcess("notepad.exe"));
            Check("W9 前台切换：别的程序 → 别的程序不算离开自家窗口",
                !HotkeyEngine.IsOwnProcess("notepad.exe") && !HotkeyEngine.IsOwnProcess("explorer.exe"));
            Check("W9 前台切换：自家窗口 → 自家窗口不算离开自家窗口",
                HotkeyEngine.IsOwnProcess(self) && HotkeyEngine.IsOwnProcess(self));
        }
    }

    /// <summary>
    /// 钩子盲区（自家窗口前台）里的短按：Raw 按下 → 按住；Raw 抬起 → 必须走 OnTriggerUp
    /// 补发一次原键（不能在对账里被 ResetTriggerState 抢先复位的回归）。
    /// </summary>
    private static void TestW9ShortTapThroughRaw()
    {
        AppSettings s = WaveL9Settings(holdMs: 5000);      // 长阈值：短按不满足长按
        var queue = new ActionQueue();
        var engine = new HotkeyEngine(queue, () => s, (_, _) => true);
        var phys = new FakePhysicalKeys();
        engine.PhysicalKeys = phys;
        try
        {
            engine.ForegroundProcess = HotkeyEngine.SelfProcessName;
            int tapsBefore = engine.TapReplayCountForTest;
            phys.Down(VK.CapsLock);
            engine.FeedFromRaw(VK.CapsLock, down: true, hookCount: 0, nowMs: Environment.TickCount64);
            Check("W9 短按：自家窗口前台 Raw 按下进入按住态",
                engine.IsTriggerHeld && engine.ActiveLayer == -1);

            phys.Up(VK.CapsLock);
            engine.FeedFromRaw(VK.CapsLock, down: false, hookCount: 0, nowMs: Environment.TickCount64);
            DoEvents(200);
            Check("W9 短按：自家窗口前台 Raw 抬起走 OnTriggerUp，补发一次原键",
                engine.TapReplayCountForTest == tapsBefore + 1
                && !engine.IsTriggerHeld && engine.ActiveLayer == -1,
                $"taps={engine.TapReplayCountForTest - tapsBefore} held={engine.IsTriggerHeld}");
        }
        finally
        {
            PopupInputGate.Reset();
            engine.Dispose();
            queue.Dispose();
        }
    }

    /// <summary>
    /// 闸门开着期间松开的修饰键必须照常销账（不能用完就留在 _lwinDown=true 上）；
    /// 关闸门时再按 Raw 物理状态兜底清除残留修饰键。
    /// </summary>
    private static void TestW9GateModifiers()
    {
        AppSettings s = WaveL9Settings(holdMs: 60);
        LayerOptions layer = s.Layers.First(l => l.Id == 1);
        layer.Keys.RemoveAll(k => k.Combo is "caps_b" or "caps_lwin_b");
        layer.Keys.Add(new KeyBinding { Combo = "caps_b", Action = "qbar" });
        layer.Keys.Add(new KeyBinding { Combo = "caps_lwin_b", Action = "openSettings" });

        var queue = new ActionQueue();
        var fired = new List<string>();
        var engine = new HotkeyEngine(queue, () => s, (a, _) => { lock (fired) fired.Add(a); return true; })
        { EnterLayerImmediatelyForTest = true };
        var phys = new FakePhysicalKeys();
        engine.PhysicalKeys = phys;
        try
        {
            engine.ForegroundProcess = HotkeyEngine.SelfProcessName;
            phys.Down(VK.CapsLock);
            engine.SimulateKey(VK.CapsLock, down: true);
            engine.SimulateKey(VK.LWin, down: true);       // 层里按下 Win
            PopupInputGate.Enter();                        // 菜单弹出，闸门开
            engine.SimulateKey(VK.LWin, down: false);      // 菜单开着时松开 Win（走 0.1 放行分支）
            PopupInputGate.Exit();
            DoEvents(80);

            engine.SimulateKey(0x42 /*B*/, down: true);    // 再按 B：应命中 caps_b 而非 caps_lwin_b
            engine.SimulateKey(0x42, down: false);
            DoEvents(120);
            lock (fired)
            {
                Check("W9 闸门修饰键：菜单开着时松开的 Win 不再残留（命中 caps_b）",
                    fired.Contains("qbar") && !fired.Contains("openSettings"),
                    string.Join(",", fired));
            }
        }
        finally
        {
            PopupInputGate.Reset();
            engine.Dispose();
            queue.Dispose();
        }

        // 关闸门对账：假装修饰键抬起没进任何一条路（物理已松开），关闸门时清掉残留。
        {
            AppSettings s2 = WaveL9Settings(holdMs: 60);
            LayerOptions layer2 = s2.Layers.First(l => l.Id == 1);
            layer2.Keys.RemoveAll(k => k.Combo is "caps_q" or "caps_ctrl_q");
            layer2.Keys.Add(new KeyBinding { Combo = "caps_q", Action = "qbar" });
            layer2.Keys.Add(new KeyBinding { Combo = "caps_ctrl_q", Action = "openSettings" });

            var queue2 = new ActionQueue();
            var fired2 = new List<string>();
            var e2 = new HotkeyEngine(queue2, () => s2, (a, _) =>
            {
                lock (fired2) fired2.Add(a);
                return true;
            }) { EnterLayerImmediatelyForTest = true };
            var phys2 = new FakePhysicalKeys();
            e2.PhysicalKeys = phys2;
            try
            {
                e2.ForegroundProcess = HotkeyEngine.SelfProcessName;
                phys2.Down(VK.CapsLock);
                e2.SimulateKey(VK.CapsLock, down: true);   // 进层并保持按住
                phys2.Down(0xA2 /*左 Ctrl*/);
                e2.SimulateKey(0xA2, down: true);          // 层里记下 Ctrl 按下
                PopupInputGate.Enter();
                phys2.Up(0xA2);                            // 物理已松开，但引擎没收到抬起
                PopupInputGate.Exit();                     // 关闸门对账清掉残留 Ctrl
                e2.SimulateKey(0x51 /*Q*/, down: true);
                e2.SimulateKey(0x51, down: false);
                DoEvents(120);
                lock (fired2)
                {
                    Check("W9 修饰键对账：关闸门按 Raw 清除残留 Ctrl（按 Q 命中 caps_q 而非 caps_ctrl_q）",
                        fired2.Contains("qbar") && !fired2.Contains("openSettings"),
                        string.Join(",", fired2));
                }
            }
            finally
            {
                PopupInputGate.Reset();
                e2.Dispose();
                queue2.Dispose();
            }
        }
    }

    private static AppSettings WaveL9Settings(int holdMs)
    {
        AppSettings s = DefaultSettings.Create();
        foreach (TriggerKey t in s.Triggers) t.Enabled = false;
        s.Triggers.Add(new TriggerKey
        {
            Key = "capslock", LayerId = 1, HoldMs = holdMs, Enabled = true,
            TapAction = "toggleCapsLock",
        });
        return s;
    }

    /// <summary>自检用可控物理状态（模拟 Raw Input 追踪器）。</summary>
    private sealed class FakePhysicalKeys : IPhysicalKeyState
    {
        private readonly HashSet<int> _down = new();
        private readonly Dictionary<int, long> _lastUp = new();
        private long _seq;

        public long Sequence => _seq;
        public bool IsDown(int vk) => _down.Contains(vk);
        public long LastUpSequence(int vk) => _lastUp.TryGetValue(vk, out long s) ? s : 0;

        public void Down(int vk)
        {
            _seq++;
            _down.Add(vk);
        }

        public void Up(int vk)
        {
            _seq++;
            _down.Remove(vk);
            _lastUp[vk] = _seq;
        }
    }
}
