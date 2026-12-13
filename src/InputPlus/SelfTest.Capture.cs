namespace InputPlus;

/// <summary>
/// 自检：录键只认**手按的键**。
///
/// 2026-12-15 现场：`--selftest` 里那条「右键之后再收到无名字的键」忽然变成
/// `ctrl+alt+5` —— 并行跑着的宏脚本用 SendInput 敲 `5 2 1 5 2 1`，
/// `0x35`（5）经 Raw Input 进了录键窗口，把刚设好的 `ctrl+alt+z` 顶掉。
/// 同一个洞能让真实用户"刚录好的组合键自己变成上一个动作"。
/// 修法在 <see cref="Core.Input.CaptureKeyFilter"/>，这里逐格钉真值表 + 一个
/// 端到端的 spy（Push 到底有没有把注入键漏给窗口）。
/// </summary>
public static partial class SelfTest
{
    private static void TestCaptureKeyHygiene()
    {
        const int A = 0x41;
        const int Five = 0x35;
        const int F24 = 0x87;

        /* ---- 真值表：physical / injected 两个信号 ---- */
        CheckEqual("手按的键放行",
            Core.Input.CaptureKeyFilter.Judge(A, true, false), Core.Input.CaptureKeyDrop.Accept);
        CheckEqual("钩子里标了注入的键挡掉（LLKHF_INJECTED）",
            Core.Input.CaptureKeyFilter.Judge(A, true, true), Core.Input.CaptureKeyDrop.Injected);
        CheckEqual("Raw Input 说这不是物理设备 → 挡掉（现场那颗 5 就是这样进来的）",
            Core.Input.CaptureKeyFilter.Judge(Five, false, false), Core.Input.CaptureKeyDrop.Injected);
        CheckEqual("两个信号同时命中，仍只给一个理由",
            Core.Input.CaptureKeyFilter.Judge(A, false, true), Core.Input.CaptureKeyDrop.Injected);
        CheckEqual("vk=0 不是一颗键",
            Core.Input.CaptureKeyFilter.Judge(0, true, false), Core.Input.CaptureKeyDrop.NoKey);
        Check("注入键挡掉之后不能靠 physical 翻案",
            !Core.Input.CaptureKeyFilter.Accepts(Five, false, false));

        /* ---- 探针：不管 physical 都先认出它，且只在窗口内 ---- */
        long t0 = 1_000_000;
        Core.Input.InputSender.NoteSelfTestTap(F24, t0);
        CheckEqual("探针正值窗口内 → 认成探针而不是注入",
            Core.Input.CaptureKeyFilter.Judge(F24, true, false, t0), Core.Input.CaptureKeyDrop.SelfTestProbe);
        CheckEqual("探针窗口内、physical=false 也一样认得出（日志要能分辨来源）",
            Core.Input.CaptureKeyFilter.Judge(F24, false, true, t0 + 100), Core.Input.CaptureKeyDrop.SelfTestProbe);
        CheckEqual("过窗口之后的 F24 还放行（判据是记账，不是把 F24 永久拉黑）",
            Core.Input.CaptureKeyFilter.Judge(F24, true, false, t0 + 5_000), Core.Input.CaptureKeyDrop.Accept);
        Check("Describe 每种都有人话",
            new[] { Core.Input.CaptureKeyDrop.Accept, Core.Input.CaptureKeyDrop.NoKey,
                    Core.Input.CaptureKeyDrop.SelfTestProbe, Core.Input.CaptureKeyDrop.Injected }
                .All(d => !string.IsNullOrWhiteSpace(Core.Input.CaptureKeyFilter.Describe(d))));

        /* ---- 端到端：Push 是不是真的把注入键挡在窗口外 ---- *
         *
         * 只测纯函数等于没测：真正漏的那一行是 `KeyCaptureSink.Push`。
         * 用一个 spy 代替窗口，逐格数"窗口收到几次"。 */
        {
            var prev = Core.Input.KeyCaptureSink.Current;
            int hits = 0;
            var got = new List<(int Vk, bool Down)>();
            Core.Input.KeyCaptureSink.Current = (vk, down) => { hits++; got.Add((vk, down)); };
            try
            {
                Core.Input.KeyCaptureSink.Push(A, true, physical: true, injected: false);
                Check("手按的键真的送到了窗口", hits == 1, $"hits={hits}");

                Core.Input.KeyCaptureSink.Push(Five, true, physical: false);
                Check("注入的键（physical=false）没送到窗口", hits == 1, $"hits={hits}");

                Core.Input.KeyCaptureSink.Push(A, true, physical: true, injected: true);
                Check("钩子标了注入的键也没送到窗口", hits == 1, $"hits={hits}");

                Core.Input.KeyCaptureSink.Push(0, true);
                Check("vk=0 没送到窗口", hits == 1, $"hits={hits}");

                CheckEqual("窗口只收到一颗键（那颗手按的 A）", got.Count, 1);
                Check("窗口收到的是 A / 按下",
                    got.Count == 1 && got[0].Vk == A && got[0].Down,
                    got.Count == 1 ? $"vk=0x{got[0].Vk:X2} down={got[0].Down}" : $"hits={got.Count}");

                /* 探针：用户点开「按下要发送的键」时正好赶上那一轮 —— 也不许进来。 */
                Core.Input.InputSender.NoteSelfTestTap(F24);
                Core.Input.KeyCaptureSink.Push(F24, true);
                Check("正当时机的探针 F24 没送到窗口", hits == 1, $"hits={hits}");
            }
            finally
            {
                Core.Input.KeyCaptureSink.Current = prev;
            }
        }
    }
}
