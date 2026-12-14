using System;
using System.Collections.Generic;
using InputPlus.Core.App;
using InputPlus.Core.Input;
using static InputPlus.Core.Interop.NativeMethods;

namespace InputPlus;

/// <summary>
/// 自检：注入**部分落地**必须补抬（v1.9.44）。
///
/// ── 缺陷 ────────────────────────────────────────────────────────────
/// <c>SendInput</c> 返回"真的插进队列几条"，而它是从第 0 条起**连续插入**的 —— 所以
/// sent∈1..len-1 精确等于"前 sent 条进去了、后面没进去"。以前这一段只记 <c>_landedEvents</c>
/// 就 return，不补抬也不熔断。批里 down 永远排在 up 前面（Tap / Click / TapAll / TextUnicode），
/// 于是最常见的现场就是"**按下进去了、抬起没进去**" —— 目标程序会一直当那颗键按着。
/// 鼠标键还没有任何兜底：<c>InputSafety.ReleaseMouseButtons</c> 只在启停/暂停/会话切换/宿主死亡
/// 时调，粘键巡检 <c>HealIfStuck</c>（InputSafety.cs:282-306）的门是「30 秒没有输入」，而左键
/// 粘住时用户正拖着鼠标、idle 永远归零。修法：失败分支里**只补抬起**（见 ResendOrphanUps）。
///
/// ── 这里测得到什么、测不到什么 ──────────────────────────────────────
/// 真机上"down 落地、up 被 UIPI 挡在半路"没法在自检里制造（要前台窗口在批次中途切到更高完整性，
/// 那不是测试摆得出来的现场）。这里用 <c>InputSender.SendInputForTest</c> 缝把"落地几条"固定
/// 下来，走的是**同一条代码路径**（SendCount 的 sent != inputs.Length 分支 → ResendOrphanUps）。
/// 一条恒真的假断言都没有写：每一条都真的调了 Tap / Click / Wheel 并看缝收到的批。
///
/// <c>CopyChord</c>（InputSender.cs ≈:1515）用的是裸 <c>SendInput</c>、连返回值都不看 ——
/// 本次**未改**。它每次只发 1 条，不可能部分落地；但失败时也没有记账（已知未改，不为它编断言）。
///
/// ── 安全 ────────────────────────────────────────────────────────────
/// 自检进程平时 <c>DryRun = true</c>。要让 SendCount 走真分支必须临时关掉它 —— 这段窗口里
/// 真的 <c>SendInput</c> 被缝整个替代（<c>SendRaw</c> 先看缝），并且把进程强制标成"未提升"
/// （断掉下沉中继，保证一定走 SendRaw 而不是被转发出去）。收尾在 finally 里先恢复 DryRun、
/// 再恢复静默期，与 SelfTest.Input 里既有的安全顺序一致。
/// </summary>
public static partial class SelfTest
{
    private static bool IsKeyUp(in INPUT x)
        => x.type == INPUT_KEYBOARD && (x.U.ki.dwFlags & KEYEVENTF_KEYUP) != 0;

    private static bool IsLeftButtonUp(in INPUT x)
        => x.type == INPUT_MOUSE && (x.U.mi.dwFlags & MOUSEEVENTF_LEFTUP) != 0;

    private static void TestInjectPartialLanding()
    {
        Section("注入：部分落地必须补抬");

        bool savedDry = InputSender.DryRun;
        DateTime savedQuiet = InputSender.QuietUntil;
        var savedSeam = InputSender.SendInputForTest;
        var savedSenderSpy = InputSender.SenderForTest;

        var calls = new List<INPUT[]>();
        var returns = new Queue<int>();

        try
        {
            /* 先断中继、再关干跑：ElevationState 强制"未提升" ⇒ TryForwardToRelay 恒 false ⇒
             * 一定走 SendRaw（= 缝），这一窗口不可能有事件真的出进程。 */
            ElevationState.ForceElevatedForTest(false);
            InputSender.SenderForTest = null;
            InputSender.DryRun = false;
            InputSender.QuietUntil = DateTime.MinValue;

            InputSender.SendInputForTest = batch =>
            {
                calls.Add(batch);
                return returns.Count > 0 ? returns.Dequeue() : batch.Length;
            };

            InputSender.ClearInjectionBlocked("自检：部分落地用例准备");
            InputSender.ExpireBlockForTest();
            InputSender.ExpireWheelBlockForTest();

            /* ── ① 键盘：Tap('A') = [A↓, A↑]，第一批发 2 条只落地 1 条 ──────────
             * 第 1 次调用是原批（长度 2）；第 2 次必须是补发的那一条，且只能是 A↑。 */
            returns.Clear(); calls.Clear();
            returns.Enqueue(1); returns.Enqueue(1);
            InputSender.Tap(0x41);

            Check("部分落地补抬：键盘批 [A↓,A↑] 只落地 1 条 → 第二次发送只有 1 条且是 A↑",
                calls.Count == 2 && calls[0].Length == 2 && calls[1].Length == 1 && IsKeyUp(calls[1][0]),
                $"calls={calls.Count}" + (calls.Count == 2 ? $" · 第二批长度={calls[1].Length}" : ""));

            /* ── ② 记账：只加 sent（1），补发的那条不计入 _landedEvents ──────────
             * 那个数被 SendMouseTapCounted 当"我这一批落地了没有"用；把补发算进去
             * 等于把"部分落地"粉饰成"成功"。 */
            long landedBefore = InputSender.LandedEventCountForTest;
            returns.Clear(); calls.Clear();
            returns.Enqueue(1); returns.Enqueue(1);
            InputSender.Tap(0x41);
            CheckEqual("部分落地补抬：LandedEventCount 只增加 sent（补发的不算）",
                InputSender.LandedEventCountForTest - landedBefore, 1L);

            /* ── ③ 一条都没落地（0）→ 仍走熔断路径，且一条抬起都不该补 ──────────
             * 跑自检时不在锁屏，IsAvailable 本来应为真；仍显式钉一次，免得环境抖动把
             * NoteZeroLanding 的那条锁屏早退误读成"没熔断"。 */
            Core.Input.InputDesktop.OverrideForTest(true);
            InputSender.ClearInjectionBlocked("自检：全失用例准备");
            InputSender.ExpireBlockForTest();
            returns.Clear(); calls.Clear();
            returns.Enqueue(0);
            InputSender.Tap(0x41);
            Check("部分落地补抬：缝返回 0 → 照旧点亮手势熔断，且补发次数为 0",
                InputSender.InjectionBlocked && calls.Count == 1,
                $"InjectionBlocked={InputSender.InjectionBlocked} · calls={calls.Count}");
            InputSender.ExpireBlockForTest();
            InputSender.ClearInjectionBlocked("自检：全失用例复位");

            /* ── ④ 全部落地 → 补发调用次数为 0（正常路径不许被这条修复碰到） ────── */
            returns.Clear(); calls.Clear();
            returns.Enqueue(2);
            InputSender.Tap(0x41);
            Check("部分落地补抬：全部落地 → 补发次数为 0（正常路径只发一次）",
                calls.Count == 1 && !InputSender.InjectionBlocked,
                $"calls={calls.Count}");

            /* ── ⑤ 鼠标：Click = [LBUTTONDOWN, LBUTTONUP]，只落地 1 条 → 补 LBUTTONUP ──
             * 这是"左键粘住"的现场：没有兜底，补抬就是唯一的止血。 */
            returns.Clear(); calls.Clear();
            returns.Enqueue(1); returns.Enqueue(1);
            InputSender.Click(false);
            Check("部分落地补抬：鼠标批 [LBUTTONDOWN,LBUTTONUP] 只落地 1 条 → 补发的是 LBUTTONUP",
                calls.Count == 2 && calls[0].Length == 2
                && calls[1].Length == 1 && IsLeftButtonUp(calls[1][0]),
                $"calls={calls.Count}" + (calls.Count == 2 ? $" · 第二批长度={calls[1].Length}" : ""));

            /* ── ⑥ 滚轮：单条批（len == 1）返回 0 → 没有抬起可补，补发次数为 0 ── */
            InputSender.ExpireWheelBlockForTest();
            returns.Clear(); calls.Clear();
            returns.Enqueue(0);
            InputSender.Wheel(1);
            Check("部分落地补抬：滚轮单条批返回 0 → 补发次数为 0（滚轮没有抬起）",
                calls.Count == 1,
                $"calls={calls.Count}");
        }
        finally
        {
            InputSender.SendInputForTest = savedSeam;
            InputSender.SenderForTest = savedSenderSpy;
            /* 先恢复干跑、再恢复静默期：这一窗口里不允许留"既不干跑、也不在静默期"的真空。 */
            InputSender.DryRun = savedDry;
            InputSender.QuietUntil = savedQuiet;
            ElevationState.ForceElevatedForTest(null);
            InputSender.ExpireWheelBlockForTest();
            InputSender.ExpireBlockForTest();
            InputSender.ClearInjectionBlocked("自检：部分落地用例收尾");
        }
    }
}
