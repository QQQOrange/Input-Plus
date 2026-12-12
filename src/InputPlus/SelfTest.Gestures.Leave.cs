using System;
using InputPlus.Core.Gestures;
using InputPlus.UI;

namespace InputPlus;

/// <summary>
/// 自检：v1.7.120 的两件事 ——「离开角/边就结算」（用户第二类差别的后半）
/// 与「零笔画触发」（第三类：`静音` 贴边 + 中键、`新建` 右键 + 左键）。
///
/// 这两件事在运行期都长在鼠标钩子里，自检点不了鼠标。所以判据都抽成了纯函数
/// （<see cref="GestureService.CornerLeaveVerdict"/>、<see cref="GestureService.TapMatches"/>、
/// <see cref="GestureService.TapChordMatches"/>），这里喂矩阵 —— 每一条断言对着一个用户能感知的行为。
/// </summary>
public static partial class SelfTest
{
    private static void TestCornerLeaveAndTap()
    {
        Section("离开角即结算 + 零笔画触发（v1.7.120）");

        /* 掩码：上 1 / 右 2 / 下 4 / 左 8；两位 = 角。
         * （原先这里还声明了个 rightTop = 3，但从没用过 —— 用例里右上角是拿
         *  Zone(W - 2, 2) 表达的，走的是坐标不是掩码。v1.9.11 清 CS0219 时删掉。） */
        const int topEdge = 1, leftEdge = 8, topLeft = 9;

        var on = new GestureOptions();                       // Enabled 默认就是 true
        var off = new GestureOptions { Enabled = false };

        bool Leave(int before, int zone, bool active = true, bool fired = false,
                   bool hasCandidate = true, bool hasSteps = false, bool mouseDown = true,
                   double dist = 12.0, GestureOptions? opts = null, bool suspended = false,
                   bool recording = false)
            => GestureService.CornerLeaveVerdict(before, zone, active, fired, hasCandidate,
                hasSteps, mouseDown, dist, opts ?? on, suspended, recording);

        /* ── 1. 阈值与边角常量的关系 ─────────────────────────────────── */
        /* 阈值必须比"离开一个角"的距离大：否则状态机刚判定"离开"，
         * 这一刻的位移就已经超过阈值，等于这一族永远结算不了。 */
        Check("离开即结算：阈值大于「离开角」的距离",
            GestureService.CornerLeaveFirePx > Wg2EdgeTrack.LeaveCornerPx,
            $"{GestureService.CornerLeaveFirePx} vs {Wg2EdgeTrack.LeaveCornerPx}");
        /* 也别大到把"划出去"的笔画手势吃掉：一次快甩通常在 60~120px 之间就已经离开。 */
        Check("离开即结算：阈值不超过角地盘的半径（100px）",
            GestureService.CornerLeaveFirePx <= Wg2EdgeTrack.CornerBlockPx,
            $"{GestureService.CornerLeaveFirePx} vs {Wg2EdgeTrack.CornerBlockPx}");

        /* ── 2. 核心：离开角那一拍就结算，不用抬手 ─────────────────────── */
        Check("离开即结算：左上角滑到左边缘中段 → 当场执行（手指还按着）",
            Leave(topLeft, leftEdge, dist: 4.0));
        Check("离开即结算：左上角滑到上边缘中段 → 当场执行",
            Leave(topLeft, topEdge, dist: 2.0));
        Check("离开即结算：还在同一个角里 → 不结算（状态没变）",
            !Leave(topLeft, topLeft));
        Check("离开即结算：之前是纯边（不在角里）→ 不结算",
            !Leave(leftEdge, 0));

        /* ── 3. 「划出去」是笔画手势的地盘，不能被抢 ─────────────────── */
        Check("离开即结算：一次甩出去 80px → 不结算（那是笔画手势）",
            !Leave(topLeft, 0, dist: 80.0));
        Check("离开即结算：位移刚好等于阈值 → 仍然结算",
            Leave(topLeft, 0, dist: GestureService.CornerLeaveFirePx));
        Check("离开即结算：位移刚过阈值 0.1px → 不结算",
            !Leave(topLeft, 0, dist: GestureService.CornerLeaveFirePx + 0.1));

        /* ── 4. 该不该揽这一下的其余闸门 ─────────────────────────────── */
        Check("离开即结算：没按着键（只是悬停移开）→ 不结算（那是热角的事）",
            !Leave(topLeft, leftEdge, mouseDown: false));
        Check("离开即结算：这一笔已经结算过 → 不再执行（松手也不补）",
            !Leave(topLeft, leftEdge, fired: true));
        Check("离开即结算：按下时不在这里的角上 → 不结算",
            !Leave(topLeft, leftEdge, hasCandidate: false));
        Check("离开即结算：多步角落手势 → 不结算（后续步骤还要走）",
            !Leave(topLeft, leftEdge, hasSteps: true));
        Check("离开即结算：没有正在进行的这一笔 → 不结算",
            !Leave(topLeft, leftEdge, active: false));
        Check("离开即结算：手势总开关关着 → 不结算", !Leave(topLeft, leftEdge, opts: off));
        Check("离开即结算：挂起中（锁屏/暂停）→ 不结算", !Leave(topLeft, leftEdge, suspended: true));
        Check("离开即结算：正在录制新手势 → 不结算", !Leave(topLeft, leftEdge, recording: true));

        /* ── 5. 零笔画「贴边 + 按键」（Kind="tap"） ───────────────────── */
        const double W = 1920, H = 1080;
        int Zone(double x, double y) => Wg2EdgeTrack.ZoneOf(0, 0, W, H, x, y);

        int zoneLeft = Zone(2, H / 2);        // 纯左边缘 → 8
        int zoneTopLeft = Zone(2, 2);         // 左上角 → 9
        int zoneMiddle = Zone(W / 2, H / 2);  // 屏幕中间 → 0

        var mute = new MouseGesture { Kind = "tap", Button = GestureButtons.Middle, Edge = 4, Name = "静音" };

        Check("按键触发：贴左边缘按中键 → 命中", GestureService.TapMatches(mute, GestureButtons.Middle, zoneLeft, "", on));
        Check("按键触发：指针在屏幕中间按中键 → 不命中", !GestureService.TapMatches(mute, GestureButtons.Middle, zoneMiddle, "", on));
        /* 这一条是「掩码位」判定的意义：指针在**角上**时，两条边都算贴着。
         * 少了它，「贴左边缘」在离上角 100px 以内就失效 —— 而 WG2 里它照样触发。 */
        Check("按键触发：贴左边缘的手势在左上角上照样命中（角上两位都算贴边）",
            GestureService.TapMatches(mute, GestureButtons.Middle, zoneTopLeft, "", on));
        Check("按键触发：换成右键按 → 不命中",
            !GestureService.TapMatches(mute, GestureButtons.Right, zoneLeft, "", on));

        /* 没有位置约束的"纯单击"绝不能走这条：否则一次普通中键点击就被吞了。 */
        var bare = new MouseGesture { Kind = "tap", Button = GestureButtons.Middle, Name = "裸按键" };
        Check("按键触发：没写位置约束 → 不命中（普通单击不归这里管）",
            !GestureService.TapMatches(bare, GestureButtons.Middle, zoneLeft, "", on));

        /* 带第二颗键的是另一条路（要等第二颗键按下来）。 */
        var withChord = new MouseGesture
        {
            Kind = "tap", Button = GestureButtons.Middle, Chord = GestureButtons.Left, Edge = 4,
        };
        Check("按键触发：带第二颗键 → 不走这条（等第二颗键，见组合那条）",
            !GestureService.TapMatches(withChord, GestureButtons.Middle, zoneLeft, "", on));

        var strokeKind = new MouseGesture { Kind = "stroke", Button = GestureButtons.Middle, Edge = 4 };
        Check("按键触发：Kind=stroke 的贴边手势 → 不走这条",
            !GestureService.TapMatches(strokeKind, GestureButtons.Middle, zoneLeft, "", on));

        var atCorner = new MouseGesture { Kind = "tap", Button = GestureButtons.Middle, Corner = 1, Name = "左上角中键" };
        Check("按键触发：角落 + 中键，指针在左上角 → 命中",
            GestureService.TapMatches(atCorner, GestureButtons.Middle, zoneTopLeft, "", on));
        Check("按键触发：角落 + 中键，指针在右上角 → 不命中",
            !GestureService.TapMatches(atCorner, GestureButtons.Middle, Zone(W - 2, 2), "", on));

        /* 作用域：这条手势只属于某个程序时，别的前台程序里不该触发。 */
        var scoped = new MouseGesture
        {
            Kind = "tap", Button = GestureButtons.Middle, Edge = 4, AppPath = @"C:\Apps\foo.exe",
        };
        Check("按键触发：只配给别的程序 → 不命中",
            !GestureService.TapMatches(scoped, GestureButtons.Middle, zoneLeft, @"C:\Apps\bar.exe", on));
        Check("按键触发：就是配给这个程序 → 命中",
            GestureService.TapMatches(scoped, GestureButtons.Middle, zoneLeft, @"C:\Apps\foo.exe", on));

        /* ── 5b. 吞不吞：这一下值不值得接管 ───────────────────────────── */
        /* 这是"普通中键会不会被吃掉"的闸门。位置不对的贴边按键必须**不进候选**，
         * 否则每一次中键都走"吞掉 → 注入补发"，提权窗口里补发被 UIPI 丢掉，
         * 表现成"中键在管理员程序里没反应"（v1.4.x 修过的老毛病）。 */
        Check("按键触发：指针在左边缘 → 进候选（这一下要吞）",
            GestureService.TapCandidate(mute, GestureButtons.Middle, zoneLeft, "", on));
        Check("按键触发：指针在屏幕中间 → 不进候选（普通中键照常放行）",
            !GestureService.TapCandidate(mute, GestureButtons.Middle, zoneMiddle, "", on));
        /* 反过来，带第二颗键的那条**必须**进候选：它要开一笔等第二颗键，
         * 不进候选就永远等不到（「新建」直接失效）。 */
        var create = new MouseGesture
        {
            Kind = "tap", Button = GestureButtons.Right, Chord = GestureButtons.Left, Name = "新建",
        };
        Check("按键组合：右键按下时进候选（要开一笔等左键）",
            GestureService.TapCandidate(create, GestureButtons.Right, zoneMiddle, "", on));
        var edgeChord0 = new MouseGesture
        {
            Kind = "tap", Button = GestureButtons.Right, Chord = GestureButtons.Left, Edge = 4,
        };
        Check("按键组合：带位置约束但指针不在那条边 → 不进候选",
            !GestureService.TapCandidate(edgeChord0, GestureButtons.Right, zoneMiddle, "", on));

        /* ── 6. 零笔画组合（Kind="tap" + Chord）：新建 = 右键 + 左键 ──── */
        Check("按键组合：右键 + 左键、一笔不划、无位置约束 → 命中",
            GestureService.TapChordMatches(create, GestureButtons.Right, GestureButtons.Left, zoneMiddle, "", on));
        Check("按键组合：第二颗键换成中键 → 不命中",
            !GestureService.TapChordMatches(create, GestureButtons.Right, GestureButtons.Middle, zoneMiddle, "", on));
        Check("按键组合：起始键换成左键 → 不命中",
            !GestureService.TapChordMatches(create, GestureButtons.Left, GestureButtons.Left, zoneMiddle, "", on));
        Check("按键组合：没配第二颗键的 Kind=tap → 不命中（那是贴边按键那条路）",
            !GestureService.TapChordMatches(mute, GestureButtons.Middle, GestureButtons.Left, zoneLeft, "", on));

        var edgeChord = new MouseGesture
        {
            Kind = "tap", Button = GestureButtons.Right, Chord = GestureButtons.Left, Edge = 4,
        };
        Check("按键组合：带位置约束时，指针不在那条边 → 不命中",
            !GestureService.TapChordMatches(edgeChord, GestureButtons.Right, GestureButtons.Left, zoneMiddle, "", on));
        Check("按键组合：带位置约束时，指针在那条边 → 命中",
            GestureService.TapChordMatches(edgeChord, GestureButtons.Right, GestureButtons.Left, zoneLeft, "", on));

        /* ── 7. 导入器：这两族不再被丢掉 ─────────────────────────────── */
        /* 用户 WG2 配置里真实存在的两条：
         *   · 静音 = 移到左边缘 + 中键（一笔不划）
         *   · 新建 = 右键 + 左键（一笔不划、也没有位置）
         * 以前 Parse() 在"只写了键、没笔画"这条分支上 return null，两条都进不来。
         *
         * ⚠ `KeyDown Key="MOUSE:n"` 的 n 是 **Windows 鼠标数据编号**：
         *   0 左 / 1 右 / 2 中 / 3 侧键1 / 4 侧键2。
         *   它和 `Wg2Triggers` 里那套"触发串"编号（1 左 / 2 右 / 0 中）**不是同一套** ——
         *   同一个文件里两套编号并存，抄错一次「静音」就从"中键"变成"左键"。
         *   下面第 3 条断言就是专门钉这个的（拿 WG2 自带的 Mute = MOUSE:2 当样本）。 */
        const string json = """
        {
          "General": { "Intents": [
            { "Name": "静音", "Gesture": [
                { "$type": "MoveToEdgeCorner", "EdgeCorner": { "Value": 1 } },
                { "$type": "KeyDown", "Key": "MOUSE:2" } ],
              "Command": { "$type": "SendKeys", "Keys": "0xAD" } },
            { "Name": "新建", "Gesture": [
                { "$type": "KeyDown", "Key": "MOUSE:1" },
                { "$type": "KeyDown", "Key": "MOUSE:0" } ],
              "Command": { "$type": "SendKeys", "Keys": "^n" } },
            { "Name": "新建窗口", "Gesture": [
                { "$type": "KeyDown", "Key": "MOUSE:1" },
                { "$type": "KeyDown", "Key": "MOUSE:3" } ],
              "Command": { "$type": "SendKeys", "Keys": "^N" } }
          ] }
        }
        """;

        string path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "wg-tap-" + Guid.NewGuid().ToString("N") + ".json");
        System.IO.File.WriteAllText(path, json, new System.Text.UTF8Encoding(false));
        try
        {
            var settings = new Core.Settings.AppSettings();
            WGesturesImporter.ImportFile(path, settings);

            MouseGesture? Find(string n) => settings.Gestures.Find(g => g.Name == n);

            var impMute = Find("静音");
            Check("WG 导入：贴边 + 中键不再被丢掉，落成 Kind=tap（左边缘、中键）",
                impMute is { Kind: "tap" } && impMute.Edge == 4
                && string.Equals(impMute.Button, GestureButtons.Middle, StringComparison.Ordinal),
                impMute == null ? "缺失" : $"{impMute.Kind} edge={impMute.Edge} button='{impMute.Button}'");
            Check("WG 导入：静音的原触发位置写进了备注",
                impMute?.Note.Contains("左边缘") == true && impMute.Note.Contains("中键"),
                impMute?.Note ?? "缺失");

            var impCreate = Find("新建");
            Check("WG 导入：右键 + 左键不再被丢掉，落成 Kind=tap（右键 + 左键、无位置）",
                impCreate is { Kind: "tap" } && impCreate.Edge == 0 && impCreate.Corner == 0
                && string.Equals(impCreate.Button, GestureButtons.Right, StringComparison.Ordinal)
                && string.Equals(impCreate.Chord, GestureButtons.Left, StringComparison.Ordinal),
                impCreate == null ? "缺失" : $"{impCreate.Kind} edge={impCreate.Edge} button='{impCreate.Button}' chord='{impCreate.Chord}'");

            /* 导进来的东西必须**真能触发** —— 只断言字段等于什么，等于没测那条链。
             * 这里直接拿导入结果去喂运行期用的那个纯函数。 */
            Check("WG 导入 → 运行时：导进来的「静音」在左边缘按中键真的命中",
                impMute != null && GestureService.TapMatches(impMute, GestureButtons.Middle, zoneLeft, "", on),
                impMute == null ? "缺失" : $"edge={impMute.Edge}");
            Check("WG 导入 → 运行时：导进来的「新建」右键 + 左键真的命中",
                impCreate != null && GestureService.TapChordMatches(
                    impCreate, GestureButtons.Right, GestureButtons.Left, zoneMiddle, "", on),
                impCreate == null ? "缺失" : $"chord='{impCreate.Chord}'");

            /* 侧键那一族同样不能丢：WG2 里「右键 + 侧键1」也是零笔画组合。 */
            var impX = Find("新建窗口");
            Check("WG 导入：右键 + 侧键1 也落成 Kind=tap",
                impX is { Kind: "tap" }
                && string.Equals(impX.Button, GestureButtons.Right, StringComparison.Ordinal)
                && string.Equals(impX.Chord, GestureButtons.X1, StringComparison.Ordinal),
                impX == null ? "缺失" : $"{impX.Kind} button='{impX.Button}' chord='{impX.Chord}'");
        }
        finally
        {
            try { System.IO.File.Delete(path); } catch { }
        }
    }
}
