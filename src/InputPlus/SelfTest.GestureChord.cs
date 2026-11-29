using System;
using System.Collections.Generic;
using InputPlus.Core.Gestures;

namespace InputPlus;

/// <summary>
/// 自检：组合手势（主键画一笔 + 末尾再点第二颗键）必须能和普通手势区分开（v1.7.19）。
///
/// 现场：用户已有「关闭」= 右键 ↓←；想再建一条「强制关闭」= 右键 ↓← **末尾点一下左键**。
/// 录制完保存时被拒："同样的手势已经存在"。两个原因叠在一起：
///   ① 去重签名里其实**有** `Chord`，但录制端从来不记组合键 → 录出来的 `Chord` 是空串，
///      和「关闭」逐字段相同；
///   ② 录制端收到第二颗键时把它当成"新手势起点"重置整笔。
/// 这里把 ① 的判定钉死：Chord 不同 = 两条手势，不许判重复。
/// </summary>
public static partial class SelfTest
{
    private static MouseGesture ChordProbe(string chord, string? id = null) => new()
    {
        Id = id ?? Guid.NewGuid().ToString("N"),
        Name = "probe",
        Button = GestureButtons.FromVk(0x02),      // 右键
        Chord = chord,
        Kind = "stroke",
        /* 两笔完全一样的路径：只有 Chord 不同 —— 这正是用户那一对。 */
        Path = new List<int> { 0, 0, 0, 500, 500, 1000 },
    };

    private static void TestGestureChordIdentity()
    {
        string left = GestureButtons.FromVk(0x01);     // 左键（末尾那一下）

        var close = ChordProbe("", "g-close");
        var force = ChordProbe(left, "g-force");

        Check("组合手势：左键名解析得出来", left.Length > 0, left);
        Check("组合手势：Chord 不同 → 签名不同",
            !string.Equals(GestureIdentity.Signature(close), GestureIdentity.Signature(force), StringComparison.Ordinal),
            GestureIdentity.Signature(close) + "  vs  " + GestureIdentity.Signature(force));

        CheckEqual("组合手势：形状一样但 Chord 不同，**不算**重复",
            GestureIdentity.Find(new[] { close }, force, null), null);

        var forceTwin = ChordProbe(left, "g-force2");
        Check("组合手势：Chord 也相同才算重复",
            GestureIdentity.Find(new[] { close, force }, forceTwin, null) != null);

        /* 编辑自己时不该被自己挡住（excludeId 的老行为，顺手钉一下）。 */
        CheckEqual("组合手势：排除自己后不算重复",
            GestureIdentity.Find(new[] { force }, ChordProbe(left), excludeId: force.Id), null);

        /* 右键 + 左键 与 右键 + 中键 是三条不同的手势。 */
        string middle = GestureButtons.FromVk(0x04);
        Check("组合手势：不同第二键互不相等",
            !string.Equals(GestureIdentity.Signature(ChordProbe(left)), GestureIdentity.Signature(ChordProbe(middle)), StringComparison.Ordinal),
            left + " vs " + middle);

        /* 松手等待窗的门槛（v1.7.22）：只有"确实有同形状的组合孪生 + 这一笔是笔画 +
         * 真画开了"三条同时成立，才值得多等 ChordGraceMs。少一条就一秒都不多等。 */
        var strokeProbe = ChordProbe(left);
        Check("组合等待：有孪生 + 画开了 → 等",
            InputPlus.UI.GestureService.AwaitChordPlanned(true, strokeProbe, 500, 24));
        Check("组合等待：没有孪生 → 不等",
            !InputPlus.UI.GestureService.AwaitChordPlanned(false, strokeProbe, 500, 24));
        Check("组合等待：没画开（只是点了一下）→ 不等",
            !InputPlus.UI.GestureService.AwaitChordPlanned(true, strokeProbe, 10, 24));
        Check("组合等待：角落/滚轮手势 → 不等",
            !InputPlus.UI.GestureService.AwaitChordPlanned(true,
                new MouseGesture { Kind = "corner", Corner = 1 }, 500, 24));

        /* 「松手后补键」默认关（v1.7.25）。现场：导入后多了「全屏 ↗+左键」这条组合手势，
         * 于是每次画「最大化 ↗」都被挂进 0.3 秒等待窗 —— 用户看到的是
         * "松手之后它还停一会儿才消失，消失之后才触发功能"。 */
        Check("组合等待：组合手势默认不让普通那条多等",
            !InputPlus.UI.GestureService.WaitChordFor(strokeProbe));
        var flagged = ChordProbe(left);
        flagged.WaitChordAfterRelease = true;
        Check("组合等待：勾了「松手后补键」才等",
            InputPlus.UI.GestureService.WaitChordFor(flagged));
        var noChord = ChordProbe("");
        noChord.WaitChordAfterRelease = true;
        Check("组合等待：没有组合键的条目勾了也不等",
            !InputPlus.UI.GestureService.WaitChordFor(noChord));
    }
}
