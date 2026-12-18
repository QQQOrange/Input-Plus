using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using InputPlus.Core.Gestures;
using InputPlus.Core.Input;
using InputPlus.UI;
using InputPlus.Core.Settings;

namespace InputPlus;

/// <summary>
/// 自检：鼠标手势的形状数学、旧版手势工具 按键翻译与导入。
///
/// 这些用例不碰钩子、不碰界面，跑在纯内存对象上 —— 手势识别最容易出错的
/// 地方是"归一化和打分"，与有没有鼠标无关。
/// </summary>
public static partial class SelfTest
{
    private static void TestGestures()
    {
        // ---- 归一化：同样形状、不同位置与大小，应当几乎是同一条线 ----
        var big = new List<GestureMath.Pt> { new(100, 200), new(400, 200), new(700, 200) };
        var small = new List<GestureMath.Pt> { new(10, 10), new(40, 10), new(70, 10) };
        var normBig = GestureMath.Normalize(big);
        var normSmall = GestureMath.Normalize(small);
        Check("手势形状与画多大无关",
            GestureMath.Distance(normBig, normSmall) < 0.03,
            GestureMath.Distance(normBig, normSmall).ToString("0.000"));

        // ---- 方向不同不能认成同一笔 ----
        var down = new List<GestureMath.Pt> { new(200, 100), new(200, 400), new(200, 700) };
        Check("向右不会认成向下",
            GestureMath.Distance(normBig, GestureMath.Normalize(down)) > 0.25,
            GestureMath.Distance(normBig, GestureMath.Normalize(down)).ToString("0.000"));

        // ---- 引擎只在阈值内返回结果（形状相似度距离，唯一引擎） ----
        var right = new MouseGesture
        {
            Id = "right",
            Kind = "stroke",
            Action = "sendKeys",
            Arg = "ctrl+c",
            Path = GestureMath.ToFlat(normBig)
        };
        var downward = new MouseGesture
        {
            Id = "down",
            Kind = "stroke",
            Action = "sendKeys",
            Arg = "ctrl+v",
            Path = GestureMath.ToFlat(GestureMath.Normalize(down))
        };
        var (hit, _) = GestureEngineAdapter.Match(new[] { right, downward }, big, GestureOptions.Default);
        CheckEqual("手势匹配选中同方向的那条", hit?.Id, "right");

        var (miss, _) = GestureEngineAdapter.Match(new[] { downward }, big, GestureOptions.Default);
        Check("方向不符时宁可不认", miss == null);

        // ---- 按键串 → 本软件的序列写法 ----
        CheckEqual("^v 翻译成 ctrl+v", GesturePackTranslator.ConvertKeys("^v"), "ctrl+v");
        CheckEqual("{LCtrl}(c) 翻译成 ctrl+c", GesturePackTranslator.ConvertKeys("{LCtrl}(c)"), "ctrl+c");
        CheckEqual("%{F4} 翻译成 alt+f4", GesturePackTranslator.ConvertKeys("%{F4}"), "alt+f4");
        CheckEqual("粘贴后回车是两段", GesturePackTranslator.ConvertKeys("^v{ENTER}"), "ctrl+v enter");
        CheckEqual("带次数的音量键展开", GesturePackTranslator.ConvertKeys("{VOLUME_DOWN 2}"), "volumedown volumedown");

        // ---- 导入：一份最小配置，覆盖三种触发与两种命令 ----
        /* 注意「任务管理器」那条：EdgeCorner 是位掩码（1=左 2=上 4=右 8=下），
         * 3 = 左上角。老用例写的是 1（左边缘），那是照着老映射写反了的期望；
         * 2026-11-29 修正映射后必须用真正的角。 */
        string json = """
        {
          "General": {
            "Intents": [
              {
                "Name": "粘贴",
                "Gesture": [
                  { "$type": "KeyDown", "Key": "MOUSE:1" },
                  { "$type": "Stroke", "P": [ 100, 300, 110, 100 ] }
                ],
                "Command": { "$type": "SendKeys", "Keys": "^v" }
              },
              {
                "Name": "静音",
                "Gesture": [
                  { "$type": "KeyDown", "Key": "MOUSE:2" }
                ],
                "Command": { "$type": "SendKeys", "Keys": "{VOLUME_MUTE}" }
              },
              {
                "Name": "任务管理器",
                "Gesture": [
                  { "$type": "MoveToEdgeCorner", "EdgeCorner": { "Value": 3 } },
                  { "$type": "KeyDown", "Key": "MOUSE:4" }
                ],
                "Command": { "$type": "RunApp", "Path": "taskmgr.exe", "Cmd": "" }
              },
              {
                "Name": "右键加左键",
                "Gesture": [
                  { "$type": "KeyDown", "Key": "MOUSE:1" },
                  { "$type": "KeyDown", "Key": "MOUSE:0" }
                ],
                "Command": { "$type": "SendKeys", "Keys": "^v{ENTER}" }
              },
              {
                "Name": "自家脚本",
                "Gesture": [
                  { "$type": "KeyDown", "Key": "MOUSE:1" },
                  { "$type": "Stroke", "P": [ 100, 100, 300, 300 ] }
                ],
                "Command": { "$type": "Script", "Code": "WG.DoSomething()" }
              }
            ]
          },
          "Apps": [
            {
              "Id": "A1B2C3D4-1111-2222-3333-444455556666",
              "Name": "记事本",
              "Path": "C:\\Windows\\System32\\notepad.exe",
              "Intents": []
            }
          ],
          "Groups": [
            {
              "Id": "{6F1C1D2E-3A4B-4C5D-8E9F-0A1B2C3D4E5F}",
              "Name": "办公",
              "Children": [
                "{a1b2c3d4-1111-2222-3333-444455556666}",
                "{DEADBEEF-0000-0000-0000-000000000000}"
              ],
              "Intents": [
                {
                  "Name": "分组复制",
                  "Gesture": [
                    { "$type": "KeyDown", "Key": "MOUSE:1" },
                    { "$type": "Stroke", "P": [ 700, 200, 900, 200 ] }
                  ],
                  "Command": { "$type": "SendKeys", "Keys": "^c" }
                }
              ]
            },
            {
              "Id": "{7A2B3C4D-5E6F-4A5B-9C8D-1E2F3A4B5C6D}",
              "Name": "坏分组",
              "Children": [ "{00000000-0000-0000-0000-0000000000AA}" ],
              "Intents": [
                {
                  "Name": "坏分组手势",
                  "Gesture": [
                    { "$type": "KeyDown", "Key": "MOUSE:1" },
                    { "$type": "Stroke", "P": [ 200, 600, 400, 600 ] }
                  ],
                  "Command": { "$type": "SendKeys", "Keys": "^x" }
                }
              ]
            }
          ],
          "Specials": [
            {
              "$type": "WinDesktopTarget",
              "Name": "桌面",
              "Intents": [
                {
                  "Name": "桌面最小化",
                  "Gesture": [
                    { "$type": "KeyDown", "Key": "MOUSE:1" },
                    { "$type": "Stroke", "P": [ 400, 400, 600, 400 ] }
                  ],
                  "Command": { "$type": "WindowControl", "Command": "WINDOW_CLOSE" }
                }
              ]
            },
            {
              "$type": "WinTaskbarTarget",
              "Name": "任务栏",
              "Intents": [
                {
                  "Name": "任务栏音量",
                  "Gesture": [
                    { "$type": "KeyDown", "Key": "MOUSE:1" },
                    { "$type": "Stroke", "P": [ 500, 900, 500, 700 ] }
                  ],
                  "Command": { "$type": "SendKeys", "Keys": "{VOLUME_UP}" }
                }
              ]
            },
            {
              "$type": "WinStartMenuTarget",
              "Name": "开始菜单",
              "Intents": [
                {
                  "Name": "认不出的特殊目标",
                  "Gesture": [
                    { "$type": "KeyDown", "Key": "MOUSE:2" },
                    { "$type": "Stroke", "P": [ 100, 500, 300, 500 ] }
                  ],
                  "Command": { "$type": "RunApp", "Path": "notepad.exe", "Cmd": "" }
                }
              ]
            }
          ]
        }
        """;

        /* 临时文件名必须唯一：自检可能和别的实例（部署脚本会再起一个）同时跑，
         * 固定名字会撞上「文件被独占」→ UnauthorizedAccessException，整轮自检中断。 */
        string path = Path.Combine(Path.GetTempPath(),
            $"clp-gestures-selftest-{Environment.ProcessId}-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, json, new UTF8Encoding(false));

        var settings = new AppSettings();
        var (imported, skipped) = GesturePackTranslator.ImportFile(path, settings);
        /* ★ v1.7.120：这里的期望从 2/3 改成 3/2 ——「右键加左键」不再被丢掉。
         * 它不是"纯单击"，而是**零笔画组合**（旧版手势引擎的「新建」就是这一族），
         * 现在落成 Kind="tap" + Chord（见下面的断言）。
         * 「静音」（只写了中键、没有位置也没有第二颗键）仍然不导：
         * 那是 Input Plus「单击也触发」那套的分工，导进来只会是一条触发不了的死条目。
         * 「自家脚本」仍然跳过：脚本动作翻译不了。 */
        /* ★ v1.7.125：期望从 3/2 变成 **5/3** —— 夹具里多了 Specials 三块：
         * 桌面、任务栏各一条（都该导进来），外加一块认不出的特殊目标（该整块跳过）。
         * 这三条一起钉住"特殊目标这一层不能丢、也不能降级成全局"。 */
        /* ★ v1.7.126：期望从 5/3 变成 **6/4** —— 夹具里多了 Groups 两块：
         *   · 「办公」组：Children 指着一个真实存在的 App（记事本）+ 一个查不到的 Guid，
         *     组里一条手势「分组复制」→ 导进来 1 条（成员查不到的那个直接丢掉）；
         *   · 「坏分组」：Children 全是查不到的 App → Members 为空，整块跳过并计数 1 条。
         * 一起钉住"分组层不能丢、也不能落成空目标/全局"这两件事。 */
        CheckEqual("导入六条（笔画/角落/零笔画组合/桌面/任务栏/分组）、跳过四条（纯单击、脚本、认不出的特殊目标、坏分组）",
            $"{imported}/{skipped}", "6/4");
        /* 动作 5.13 起统一走「自定义按键」：参数是 CustomKeySpec 的 JSON，
         * 键序本身放在 Key 里 —— 断言要看 Key，不能再看旧动作 ID 和裸串。 */
        Check("粘贴导入成笔画 + customKey",
            settings.Gestures.Any(g => g.Name == "粘贴" && g.Kind == "stroke" &&
                                       g.Action == "customKey" &&
                                       InputPlus.Core.Actions.CustomKeySpec.FromArg(g.Arg).Key == "ctrl+v" &&
                                       g.HasPath));
        Check("纯单击配置仍然不导入（那是「单击也触发」的分工）",
            !settings.Gestures.Any(g => g.Kind == "click" || g.Name is "静音"));
        /* ★ v1.7.120：零笔画组合要导进来，并且导成运行期**真能触发**的形状：
         * Kind="tap"、起始键右键、第二颗键左键、没有位置约束。 */
        var impChordTap = settings.Gestures.Find(g => g.Name == "右键加左键");
        Check("右键 + 左键导入成零笔画组合（Kind=tap、右键 + 左键、无位置）",
            impChordTap is { Kind: "tap", Edge: 0, Corner: 0 }
            && impChordTap.Button == "right" && impChordTap.Chord == "left",
            impChordTap == null ? "缺失" : $"{impChordTap.Kind} button={impChordTap.Button} chord={impChordTap.Chord}");
        Check("角落 + 侧键导入成 corner（3=左上角，角编号 1）",
            settings.Gestures.Any(g => g.Name == "任务管理器" && g.Kind == "corner" &&
                                       g.Corner == 1 && g.Button == "x2" && g.Action == "runProgram"));

        /* ★ v1.7.125：特殊目标（桌面 / 任务栏）—— 旧版手势引擎 设置根的第 4 个集合。
         *
         * 以前只读 General + Apps，`Specials` 整块没人管：用户在 旧版手势引擎里配在桌面、
         * 任务栏上的手势导进来**一条都没有**，而运行期（v1.7.124）和设置页那两栏早就
         * 认 `special:*` —— 功能看着做了，实际永远空着。 */
        var impDesktop = settings.Gestures.Find(g => g.Name == "桌面最小化");
        Check("桌面目标的手势导成 special:desktop，且排在第 3 档（a.s = 10000）",
            impDesktop is { Kind: "stroke" } && impDesktop.AppPath == GestureTarget.DesktopId
            && GestureService.ScopeRank(impDesktop) == 3,
            impDesktop == null ? "缺失" : $"app={impDesktop.AppPath} rank={GestureService.ScopeRank(impDesktop)}");

        var impTaskbar = settings.Gestures.Find(g => g.Name == "任务栏音量");
        Check("任务栏目标的手势导成 special:taskbar",
            impTaskbar is { Kind: "stroke" } && impTaskbar.AppPath == GestureTarget.TaskbarId,
            impTaskbar == null ? "缺失" : $"app={impTaskbar.AppPath}");

        /* 认不出的特殊目标（夹具里那块 WinStartMenuTarget）**不能**降级成全局：
         * 降级的后果是"只在开始菜单生效"变成"到处都生效"，比丢掉更难查。 */
        Check("认不出的特殊目标整块跳过，绝不落成全局手势",
            !settings.Gestures.Any(g => g.Name == "认不出的特殊目标")
            && !settings.Gestures.Any(g => string.IsNullOrWhiteSpace(g.AppPath) && g.Name.Contains("开始菜单")));

        /* ★ v1.7.126：Groups（分组层）—— 旧版手势引擎 设置根的第 2 个集合。
         *
         * 分组的本意是"一组程序共用一套手势"，旧版手势引擎 把成员记成 `标识集合 Children`
         *（只存 App 的 Id）。所以导入必须落成**两半**，缺一半这一层就是白导：
         *   ① 手势的作用域写成 `group:<guid>`（可被去重、排序、界面认出来）；
         *   ② 目标清单里真有一条 Id 相同、**Members 非空**的 GestureTarget ——
         *      运行期 `GestureService.AppMatches` 的 `group:` 分支是
         *      `if (group?.Members == null || group.Members.Count == 0) return false;`，
         *      没有目标 / 成员为空 = 这条手势**永远不响**，
         *      用户看到的就是"导进来了，按下去没反应"。
         *
         * 上面那条 6/4 里的 +1 就是「分组复制」；它只证明"条数对"，下面这四条才证明"能用"。 */
        string groupScope = GestureIdentity.GroupId("{6F1C1D2E-3A4B-4C5D-8E9F-0A1B2C3D4E5F}");
        const string groupMember = @"C:\Windows\System32\notepad.exe";

        var impGroupGesture = settings.Gestures.Find(g => g.Name == "分组复制");
        Check("分组里的手势导成 group:<guid>（Guid 统一成小写连字符写法）",
            impGroupGesture is { Kind: "stroke" } && impGroupGesture.AppPath == groupScope,
            impGroupGesture == null ? "缺失" : "app=" + impGroupGesture.AppPath + " 期望=" + groupScope);

        var impGroupTarget = settings.GestureOptions.Targets2().FirstOrDefault(t =>
            t != null && string.Equals(t.Id, groupScope, StringComparison.OrdinalIgnoreCase));
        Check("分组落成了真的目标：Id 对得上，Members 含组里那台程序的 exe 全路径（空 Members 在运行期恒不触发）",
            impGroupTarget != null
            && impGroupTarget.Members != null
            && impGroupTarget.Members.Contains(groupMember, StringComparer.OrdinalIgnoreCase),
            impGroupTarget == null
                ? "目标缺失"
                : "Members=" + string.Join(",", impGroupTarget.Members ?? new List<string>()));

        Check("分组名能说成人话（导入报告的作用域列印「办公」，不是 group:6f1c…）",
            GestureIdentity.ScopeText(groupScope, settings.GestureOptions.Targets2()) == "办公",
            GestureIdentity.ScopeText(groupScope, settings.GestureOptions.Targets2()));

        /* 坏分组：Children 全是查不到的 App（旧版手势引擎 自己也这么清孤儿，`Q.cs:259-277`）——
         * Members 为空 → 整块跳过、**绝不**建一条空目标，更**绝不**退回全局导。
         * 降级成全局的后果是"只在这组程序里生效"变成"到处乱响"，比少导几条难查得多。 */
        string badScope = GestureIdentity.GroupId("{7A2B3C4D-5E6F-4A5B-9C8D-1E2F3A4B5C6D}");
        Check("坏分组（Children 全查不到）整块跳过：不建手势（更不降级成全局），也不建空目标",
            !settings.Gestures.Any(g => g.Name == "坏分组手势")
            && !settings.Gestures.Any(g => string.Equals(g.AppPath, badScope, StringComparison.OrdinalIgnoreCase))
            && settings.GestureOptions.Targets2().All(t =>
                !string.Equals(t?.Id, badScope, StringComparison.OrdinalIgnoreCase)),
            "手势数=" + settings.Gestures.Count);

        /* 特殊目标必须和全局**分开**去重：同形笔画在桌面那层和全局是两条手势，
         * 签名里没有 AppPath 就会被合并掉一条（用户看到的就是"导进来少一条"）。 */
        Check("同形手势在不同作用域不算重复",
            GestureIdentity.Signature(new MouseGesture { Kind = "stroke", Button = "right", AppPath = GestureTarget.DesktopId })
            != GestureIdentity.Signature(new MouseGesture { Kind = "stroke", Button = "right", AppPath = "" }));

        var again = GesturePackTranslator.ImportFile(path, settings);
        CheckEqual("重复导入不产生重复手势", again.Imported, 0);
        /* 分组目标同样要幂等：旧版手势引擎的备份用户可能连着导两次，
         * 第二次不能再长出一条同名目标、也不能把同一个成员塞两遍
         * （Members 里重复项不会导致误判，但会让设置页那一栏看着像出了 bug）。 */
        Check("重复导入不重复建分组目标、也不重复塞成员",
            settings.GestureOptions.Targets2()
                    .Count(t => string.Equals(t?.Id, groupScope, StringComparison.OrdinalIgnoreCase)) == 1
            && (impGroupTarget?.Members ?? new List<string>())
                    .Count(m => string.Equals(m, groupMember, StringComparison.OrdinalIgnoreCase)) == 1,
            "目标数=" + settings.GestureOptions.Targets2()
                .Count(t => string.Equals(t?.Id, groupScope, StringComparison.OrdinalIgnoreCase))
            + " 成员数=" + (impGroupTarget?.Members?.Count ?? -1));
        /* 重复导入时跳过数照算（跳过计数是"这份文件里有几条翻不出来"，与去重无关）。 */
        CheckEqual("重复导入时跳过数照样是四条", again.Skipped, 4);
        try { File.Delete(path); } catch { /* 临时文件删不掉不影响结论 */ }

        // ---- 应用手势优先于全局手势 ----
        var scopedSettings = new AppSettings();
        var strokePts = new List<GestureMath.Pt> { new(100, 100), new(300, 100), new(500, 100) };
        var flat = GestureMath.ToFlat(GestureMath.Normalize(strokePts));
        scopedSettings.Gestures.Add(new MouseGesture
        {
            Id = "global", Name = "全局", Kind = "stroke", Button = "right", Path = flat, Action = "copy"
        });
        scopedSettings.Gestures.Add(new MouseGesture
        {
            Id = "scoped", Name = "应用", Kind = "stroke", Button = "right", Path = flat,
            Action = "winClose", AppPath = @"C:\Apps\browser.exe"
        });
        var inApp = GestureService.PickStroke(
            scopedSettings, 0x02, @"C:\Apps\browser.exe", strokePts, scopedSettings.GestureOptions);
        var elsewhere = GestureService.PickStroke(
            scopedSettings, 0x02, @"C:\Apps\notepad.exe", strokePts, scopedSettings.GestureOptions);
        Check("同一手势：应用里配了就用应用的那条", inApp.Hit?.Id == "scoped", inApp.Hit?.Name ?? "null");
        Check("同一个手势换到别的程序走全局", elsewhere.Hit?.Id == "global", elsewhere.Hit?.Name ?? "null");

        // ---- 方向串：识别真正用的键 ----
        var rightPts = new List<GestureMath.Pt>();
        for (int x = 100; x <= 420; x += 20) rightPts.Add(new GestureMath.Pt(x, 300));
        CheckEqual("向右一笔读成 →",
            GesturePattern.FromPoints(rightPts, 20, 0.10, 120), "→");

        var diagDownRight = new List<GestureMath.Pt>();
        for (int i = 0; i <= 15; i++) diagDownRight.Add(new GestureMath.Pt(100 + i * 20, 100 + i * 20));
        CheckEqual("右下斜线读成 ↘",
            GesturePattern.FromPoints(diagDownRight, 20, 0.10, 120), "↘");

        var diagUpLeft = new List<GestureMath.Pt>();
        for (int i = 0; i <= 15; i++) diagUpLeft.Add(new GestureMath.Pt(400 - i * 20, 400 - i * 20));
        CheckEqual("左上斜线读成 ↖",
            GesturePattern.FromPoints(diagUpLeft, 20, 0.10, 120), "↖");

        var downThenLeft = new List<GestureMath.Pt>();
        for (int y = 100; y <= 400; y += 20) downThenLeft.Add(new GestureMath.Pt(400, y));
        for (int x = 380; x >= 100; x -= 20) downThenLeft.Add(new GestureMath.Pt(x, 400));
        CheckEqual("向下再向左仍是直角 ↓←，不会被斜线抢走",
            GesturePattern.FromPoints(downThenLeft, 20, 0.10, 120), "↓←");

        var shallow = new List<GestureMath.Pt>();
        for (int i = 0; i <= 15; i++) shallow.Add(new GestureMath.Pt(100 + i * 20, 100 + i * 8));
        CheckEqual("轻微倾斜仍按水平 → 处理",
            GesturePattern.FromPoints(shallow, 20, 0.10, 120), "→");

        var upRight = new List<GestureMath.Pt>();
        for (int y = 600; y >= 300; y -= 20) upRight.Add(new GestureMath.Pt(400, y));
        for (int x = 420; x <= 720; x += 20) upRight.Add(new GestureMath.Pt(x, 300));
        CheckEqual("先上再右读成 ↑→",
            GesturePattern.FromPoints(upRight, 20, 0.10, 120), "↑→");

        // 手抖：来回 4px 不该被读成一个新方向
        var shaky = new List<GestureMath.Pt> { new(100, 300) };
        for (int i = 0; i < 20; i++) shaky.Add(new GestureMath.Pt(100 + i * 10, 300 + (i % 2 == 0 ? 4 : -4)));
        CheckEqual("横向手抖不会多出一段", GesturePattern.FromPoints(shaky, 20, 0.10, 120), "→");

        Check("方向串能画成箭头", GesturePattern.Describe("↑→") == "↑ →", GesturePattern.Describe("↑→"));
        Check("斜线也能画成箭头", GesturePattern.Describe("↘") == "↘", GesturePattern.Describe("↘"));
        Check("斜线可拆成单箭头", GesturePattern.Arrows("↘").Length == 1);

        // ---- 斜线与它的分量是同一笔 ----
        // Direction 的分界卡在 29° 附近：一条 45° 的斜线抖两下就会在 ↗ 与 ↑ 之间来回跳。
        // 旧版每跳一次就记一段，用户画一条"最大化"得到 ↗↑↗↑↗↑↗ 七个箭头。
        CheckEqual("斜线与它的分量算同一笔", GesturePattern.Clean("↗↑↗↑↗↑↗"), "↗");
        CheckEqual("斜着往右下也只算一笔", GesturePattern.Clean("↘→↘↓"), "↘");
        CheckEqual("真·直角折线不会被合并掉", GesturePattern.Clean("↑↗→"), "↑→");
        CheckEqual("反方向的来回是真的两笔", GesturePattern.Clean("→←"), "→←");
        CheckEqual("通配符原样保留", GesturePattern.Clean("*"), "*");

        // 端到端：一条斜着往上推、斜率在阈值附近抖的轨迹，最后只能有一笔
        var wavy = new List<GestureMath.Pt>();
        int wx = 300, wy = 700;
        for (int i = 0; i < 24; i++)
        {
            // 陡一点（判成 ↑）与缓一点（判成 ↗）交替，正是 45° 手抖的样子
            wx += i % 2 == 0 ? 20 : 26;
            wy -= i % 2 == 0 ? 42 : 40;
            wavy.Add(new GestureMath.Pt(wx, wy));
        }
        string wavyPattern = GesturePattern.FromPoints(wavy, 20, 0.10, 120);
        Check("斜着往上推只算一笔", GesturePattern.Arrows(wavyPattern).Length == 1, wavyPattern);

        // ---- 通配 * 兜底，但精确串优先 ----
        var wildSettings = new AppSettings();
        var anyFlat = new List<int> { 0, 0, 1000, 0, 1000, 1000, 0, 1000 };
        wildSettings.Gestures.Add(new MouseGesture
        {
            Id = "wild", Name = "通配", Kind = "stroke", Button = "right",
            Pattern = GesturePattern.Wildcard, Path = anyFlat, Action = "copy"
        });
        wildSettings.Gestures.Add(new MouseGesture
        {
            Id = "exact", Name = "精确", Kind = "stroke", Button = "right",
            Pattern = "→", Path = flat, Action = "paste"
        });
        var exactHit = GestureService.PickStroke(wildSettings, 0x02, "", rightPts, wildSettings.GestureOptions);
        Check("有精确方向串时不用通配", exactHit.Hit?.Id == "exact", exactHit.Hit?.Id ?? "null");

        /* 换一条表里没有的笔画（↓→ 的 L 形）再试通配：形状差得远、方向串也对不上，
         * 这才是 * 该接的活儿。以前这里复用同一批点、只换一个串 —— 串不再是判定依据之后
         * 那条「→」会被按形状认走，所以必须换形状来测。 */
        var wildLPts = new List<GestureMath.Pt>();
        for (int y = 100; y <= 400; y += 20) wildLPts.Add(new GestureMath.Pt(400, y));
        for (int x = 420; x <= 720; x += 20) wildLPts.Add(new GestureMath.Pt(x, 400));
        var wildHit = GestureService.PickStroke(wildSettings, 0x02, "", wildLPts, wildSettings.GestureOptions);
        Check("没配过的笔画交给通配", wildHit.Hit?.Id == "wild", wildHit.Hit?.Id ?? "null");

        // ---- 长方向串不能被更短的串抢走：↓→ 关闭 vs ↓ 粘贴 ----
        var lPts = new List<GestureMath.Pt>();
        for (int y = 100; y <= 400; y += 20) lPts.Add(new GestureMath.Pt(400, y));
        for (int x = 420; x <= 720; x += 20) lPts.Add(new GestureMath.Pt(x, 400));
        var downPts = new List<GestureMath.Pt>();
        for (int y = 100; y <= 400; y += 20) downPts.Add(new GestureMath.Pt(400, y));
        var dirSettings = new AppSettings();
        dirSettings.Gestures.Add(new MouseGesture
        {
            Id = "paste", Name = "粘贴", Kind = "stroke", Button = "right",
            Pattern = "↓", Path = GestureMath.ToFlat(GestureMath.Normalize(downPts)), Action = "sendKeys"
        });
        dirSettings.Gestures.Add(new MouseGesture
        {
            Id = "close", Name = "关闭", Kind = "stroke", Button = "right",
            Pattern = "↓→", Path = GestureMath.ToFlat(GestureMath.Normalize(lPts)), Action = "winClose"
        });
        var dirHit = GestureService.PickStroke(
            dirSettings, 0x02, "", lPts, dirSettings.GestureOptions);
        Check("长方向串优先，不会退回更短的 ↓", dirHit.Hit?.Id == "close", dirHit.Hit?.Id ?? "null");

        // ---- 画 S 不能被认成 QQ：方向串撞车时还要形状对得上 ----
        // 现场报障：画一个 S，结果打开了 QQ。QQ 那条手势存了 463 个点（用户真的画过一个圈），
        // 而 S 走一趟也可能把方向串凑成同一个 →↑←↓→，只看串就直接命中了。
        var sPts = new List<GestureMath.Pt>();
        for (int i = 0; i <= 60; i++)   // 一笔写成的大写 S
        {
            double t = i / 60.0;
            sPts.Add(new GestureMath.Pt(500 + 200 * Math.Sin(Math.PI * 2 * t), 160 + 680 * t));
        }
        var loopPts = new List<GestureMath.Pt>();
        for (int i = 0; i <= 64; i++)   // 画一个圈
        {
            double a = Math.PI * 2 * i / 64.0;
            loopPts.Add(new GestureMath.Pt(500 + 300 * Math.Cos(a), 500 + 300 * Math.Sin(a)));
        }
        for (int i = 1; i <= 12; i++) loopPts.Add(new GestureMath.Pt(800 + i * 12, 500 + i * 12));  // 再加个尾巴
        var loopGesture = new MouseGesture
        {
            Id = "qq", Name = "QQ", Kind = "stroke", Button = "right", Action = "openFile",
            Path = GestureMath.ToFlat(GestureMath.Normalize(loopPts)),
        };
        loopGesture.EnsurePattern();
        var loopSettings = new AppSettings();
        loopSettings.Gestures.Add(loopGesture);
        string sPattern = GesturePattern.FromPoints(sPts);
        Check("大写 S 读成五段", GesturePattern.Arrows(sPattern).Length >= 3, sPattern);
        Check("S 和 QQ 的方向串不是同一条（只是转了个起笔位置）",
            GesturePattern.Arrows(sPattern).Length != GesturePattern.Arrows(loopGesture.Pattern).Length ||
            !string.Equals(sPattern, loopGesture.Pattern, StringComparison.Ordinal),
            sPattern + " vs " + loopGesture.Pattern);
        var sHit = GestureService.PickStroke(loopSettings, 0x02, "", sPts, loopSettings.GestureOptions);
        Check("画 S 不会命中记过详细形状的 QQ 手势", sHit.Hit == null, sHit.Hit?.Name ?? "null");
        var againLoop = GestureService.PickStroke(
            loopSettings, 0x02, "", loopPts, loopSettings.GestureOptions);
        Check("照原样再画一次那个圈，仍然命中", againLoop.Hit?.Id == "qq", againLoop.Hit?.Id ?? "null");
        // 手再画一遍同一个圈（位置偏一点、大小差一点）必须还认得出来
        var redraw = new List<GestureMath.Pt>();
        for (int i = 0; i <= 64; i++)
        {
            double a = Math.PI * 2 * i / 64.0;
            redraw.Add(new GestureMath.Pt(520 + 285 * Math.Cos(a), 520 + 285 * Math.Sin(a)));
        }
        for (int i = 1; i <= 12; i++) redraw.Add(new GestureMath.Pt(805 + i * 13, 520 + i * 9));
        string redrawPattern = GesturePattern.FromPoints(redraw);
        var redrawHit = GestureService.PickStroke(
            loopSettings, 0x02, "", redraw, loopSettings.GestureOptions);
        Check("手再画一遍同一个圈，仍然命中", redrawHit.Hit?.Id == "qq",
            redrawPattern + " -> " + (redrawHit.Hit?.Id ?? "null"));

        /* ---- 闭环容错：同一个圈从哪儿起笔、正着绕还是反着绕都得认 ----
         * 这是"QQ 手势画了 Q 却不触发"的正题：引擎按"起笔固定的 (弧长, 方向)"比曲线，
         * 换个地方起笔、反着绕一圈曲线就完全不同；容错在 GestureEngineAdapter.Match 里
         * （闭环 8 个起点 × 正反共 16 条变体取最小距离，见 LoopVariants）。 */
        Check("同一个圈自己比自己：距离 0", GestureEngineAdapter.Distance(loopGesture, loopPts) < 0.01,
            GestureEngineAdapter.Distance(loopGesture, loopPts).ToString("F3"));

        // 从圆上 40% 处起笔再画一遍（用户每次画 Q 的起笔位置都不一样）
        var offsetLoop = new List<GestureMath.Pt>();
        int spin = (int)(loopPts.Count * 0.4);
        for (int i = 0; i < loopPts.Count; i++) offsetLoop.Add(loopPts[(i + spin) % loopPts.Count]);
        Check("换个位置起笔画同一个圈：方向串已经变了（说明只能靠形状）",
            !string.Equals(GesturePattern.FromPoints(offsetLoop), loopGesture.Pattern, StringComparison.Ordinal),
            GesturePattern.FromPoints(offsetLoop) + " vs " + loopGesture.Pattern);
        var offsetHit = GestureService.PickStroke(
            loopSettings, 0x02, "", offsetLoop, loopSettings.GestureOptions);
        Check("换个位置起笔画同一个圈，不再命中（不做闭环变体容错）", offsetHit.Hit?.Id != "qq",
            GesturePattern.FromPoints(offsetLoop) + " -> " + (offsetHit.Hit?.Id ?? "null"));

        // 反着绕一圈：顺时针和逆时针是同一个"圈"
        var reverseLoop = new List<GestureMath.Pt>(loopPts);
        reverseLoop.Reverse();
        var reverseHit = GestureService.PickStroke(
            loopSettings, 0x02, "", reverseLoop, loopSettings.GestureOptions);
        Check("反着绕同一个圈，不再命中（同上）", reverseHit.Hit?.Id != "qq",
            GesturePattern.FromPoints(reverseLoop) + " -> " + (reverseHit.Hit?.Id ?? "null"));

        // 闭环 / 开笔要分得开（S 不能被当成"绕了一圈"）
        Check("圈是闭环", GestureMath.IsLoop(loopPts));
        Check("S 不是闭环", !GestureMath.IsLoop(sPts),
            GestureMath.NetTurning(sPts).ToString("F2"));

        // 圈和"Z 字折返"（QQ界面）、直线，形状上必须差得远
        var zPts = new List<GestureMath.Pt>
        {
            new(1000, 100), new(500, 400), new(1000, 700),   // ↘ ↙ ↘
        };
        Check("Q 和 Z 字手势不像", GestureEngineAdapter.Distance(loopGesture, zPts) > 0.05,
            GestureEngineAdapter.Distance(loopGesture, zPts).ToString("F3"));

        // 只有一条直线的老手势不能参与形状兜底：一条直线压成包围盒后跟 S 只差 0.14，
        // 一旦参与，画 S 就会被判成「最大化」。
        var lineSettings = new AppSettings();
        var linePts = new List<GestureMath.Pt>();
        for (int i = 0; i <= 60; i++) linePts.Add(new GestureMath.Pt(200 + i * 8, 800 - i * 8));
        lineSettings.Gestures.Add(new MouseGesture
        {
            Id = "max", Name = "最大化", Kind = "stroke", Button = "right", Action = "winMax",
            Pattern = "↗", Path = GestureMath.ToFlat(GestureMath.Normalize(linePts)),
        });
        var sVsLine = GestureService.PickStroke(
            lineSettings, 0x02, "", sPts, lineSettings.GestureOptions);
        Check("画 S 不会被判成只写了一个方向的手势", sVsLine.Hit == null, sVsLine.Hit?.Name ?? "null");

        // 两条一样像时宁可不猜（宁可什么都不显示，也别触发错的动作）
        var twin = new MouseGesture
        {
            Id = "qq2", Name = "QQ2", Kind = "stroke", Button = "right", Action = "openFile",
            Path = GestureMath.ToFlat(GestureMath.Normalize(redraw)),
        };
        twin.EnsurePattern();
        var twinSettings = new AppSettings();
        twinSettings.Gestures.Add(loopGesture);
        twinSettings.Gestures.Add(twin);
        var twinHit = GestureService.PickStroke(
            twinSettings, 0x02, "", loopPts, twinSettings.GestureOptions);
        Check("两条几乎一样的手势：要么不猜、要么取其一，绝不串到别人头上",
            twinHit.Hit == null || twinHit.Hit.Id == "qq" || twinHit.Hit.Id == "qq2",
            twinHit.Hit?.Id ?? "null");

        // ---- 改键回声的「手势通行证」一次性 ----
        InputSender.AllowGesturePass(0x04);
        Check("改键回声放行一次手势", InputSender.TakeGesturePass(0x04));
        Check("通行证用完即作废", !InputSender.TakeGesturePass(0x04));
        Check("没申请过的键不会被放行", !InputSender.TakeGesturePass(0x05));

        // ---- 贴边滚轮：四条边都认得出，屏幕中间不误判 ----
        // 用 WinForms 的虚拟屏矩形（物理像素），别用 WPF 的 SystemParameters（DIP，
        // 高 DPI 下会比真实像素小，右/下边测试会假失败）。
        var vs = System.Windows.Forms.SystemInformation.VirtualScreen;
        CheckEqual("上边缘", GestureService.EdgeAt(vs.Left + vs.Width / 2.0, vs.Top + 1, 3), 1);
        CheckEqual("右边缘", GestureService.EdgeAt(vs.Right - 1, vs.Top + vs.Height / 2.0, 3), 2);
        CheckEqual("下边缘", GestureService.EdgeAt(vs.Left + vs.Width / 2.0, vs.Bottom - 1, 3), 3);
        CheckEqual("左边缘", GestureService.EdgeAt(vs.Left + 1, vs.Top + vs.Height / 2.0, 3), 4);
        CheckEqual("屏幕中间不算贴边", GestureService.EdgeAt(vs.Left + vs.Width / 2.0, vs.Top + vs.Height / 2.0, 3), 0);

        // ---- 内置边角手势：只播一次，用户删了不会又被塞回来 ----
        var fresh = new AppSettings();
        Check("首次启动补上内置边角手势", GestureDefaults.Ensure(fresh));
        CheckEqual("四个热角 + 八条贴边滚轮",
            $"{fresh.Gestures.Count(g => g.Kind == "hotcorner")}/{fresh.Gestures.Count(g => g.Kind == "edgewheel")}",
            "4/8");
        Check("热角默认不用按鼠标键",
            fresh.Gestures.Where(g => g.Kind == "hotcorner").All(g => g.Button.Length == 0));
        Check("左下角默认打开开始菜单",
            fresh.Gestures.Any(g => g.Kind == "hotcorner" && g.Corner == 3 && g.Action == "openStartMenu"));
        Check("贴边滚轮都指定了边缘和方向",
            fresh.Gestures.Where(g => g.Kind == "edgewheel").All(g => g.Edge is 1 or 2 or 3 or 4 && g.Wheel is -1 or 1));
        Check("左右边缘默认留空给用户自定义",
            fresh.Gestures.Where(g => g.Kind == "edgewheel" && g.Edge is 2 or 4)
                .All(g => string.IsNullOrEmpty(g.Action)));

        /* ---- 1.0：内置手势库（把手势直接带在软件里）----
         * 用户的要求是"新装就能用"，所以这里钉住条数和"没有本机痕迹"。
         * 条数变化必须同步改这里 —— 这条断言就是提醒：改库要重新审视下面那些检查。 */
        var lib = BuiltinGestures.Create();
        CheckEqual("内置手势库条数", lib.Count, 52);
        Check("内置手势 id 唯一", lib.Select(g => g.Id).Distinct().Count() == lib.Count);
        Check("内置手势都带名字", lib.All(g => !string.IsNullOrWhiteSpace(g.Name)));
        Check("内置手势默认启用", lib.All(g => g.Enabled));

        /* 「音量-」「音量+」是 旧版手势工具 导入时留下的"屏幕角落 + 滚轮"音量手势，
         * 启动迁移（GestureDefaults 的 <9 段）会明确删掉它们 —— 贴边滚轮调音量更顺手。
         * 库里要是还带着这两条，铺进去又被删，条数就对不上了，所以这里也钉住。 */
        Check("内置手势里没有会被启动迁移删掉的音量滚轮",
            !lib.Any(g => g.Kind == "wheel" && string.IsNullOrWhiteSpace(g.Button)
                          && ((g.Arg ?? "").Contains("volume", StringComparison.OrdinalIgnoreCase)
                              || (g.Arg ?? "").Contains("mute", StringComparison.OrdinalIgnoreCase)
                              || (g.Name ?? "").StartsWith("音量", StringComparison.Ordinal))),
            string.Join(",", lib.Where(g => g.Kind == "wheel").Select(g => g.Name)));

        /* 脱敏是发版前的硬要求（用户明确说过：邮箱那类敏感数据不许打包）。
         * 这里扫的是**会被带出去**的字段：参数、限定程序、名字。
         * 一旦有人把带本机用户名的路径加回库里，自检就红。 */
        var pii = new System.Text.RegularExpressions.Regex(
            @"/Users/[^/\\\s]+|\\Users\\|D:\\software|WindowsGet|AppData\\Local\\Programs",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var dirty = lib.Where(g => pii.IsMatch((g.Arg ?? "") + "|" + (g.AppPath ?? "") + "|" + g.Name))
            .Select(g => g.Name).ToList();
        Check("内置手势里没有本机路径/用户名", dirty.Count == 0,
            dirty.Count == 0 ? "" : string.Join(",", dirty));
        Check("内置手势的运行参数不含写死的盘符路径",
            lib.Where(g => g.Action == "runProgram")
               .All(g => !System.Text.RegularExpressions.Regex.IsMatch(g.Arg ?? "", @"^[A-Za-z]:\\")),
            string.Join(" | ", lib.Where(g => g.Action == "runProgram").Select(g => g.Arg)));
        Check("内置手势里有靠环境变量占位的路径（说明脱敏真的做了）",
            lib.Any(g => (g.Arg ?? "").Contains("%ProgramFiles%"))
            && lib.Any(g => (g.Arg ?? "").Contains("%LOCALAPPDATA%")));

        /* 库里不能自带"画哪个都像"的撞车对：老库里「关闭」和「休眠」的形状
         * 只差 0.0071，谁排前面谁赢，用户会发现其中一个永远不触发。
         * 同样，「新建」曾经有两条同形状（一条给资源管理器、一条开 cmd）。 */
        Check("内置库里没有与「关闭」撞车的「休眠」", !lib.Any(g => g.Name == "休眠"));
        Check("内置库里「新建」只有一条", lib.Count(g => g.Name == "新建") == 1,
            string.Join(",", lib.Where(g => g.Name == "新建").Select(g => g.AppPath)));

        /* 铺的时候必须"只在空表上铺"：老用户手里那套自己调的不能被冲掉。 */
        Check("新手势表里已经带了内置手势",
            fresh.Gestures.Any(g => g.Name == lib[0].Name), fresh.Gestures.Count.ToString());
        CheckEqual("内置手势 + 12 条边角默认",
            fresh.Gestures.Count, lib.Count + 12);

        var veteran = new AppSettings();
        var mine = lib[0].Clone();
        mine.Id = "mine";
        mine.Name = "我自己的手势";
        veteran.Gestures.Add(mine);
        veteran.GestureOptions.BuiltinsVersion = 10;   // 从 5.x 升上来的老配置
        GestureDefaults.Ensure(veteran);
        CheckEqual("老用户升级时不会被塞一套内置手势", veteran.Gestures.Count, 13);
        Check("老用户自己的手势还在",
            veteran.Gestures.Any(g => g.Id == "mine" && g.Name == "我自己的手势"));

        // ---- 内置手势的动作必须在动作表里能查到 ----
        // 「截图」以前配的是 sendKeys win+s（打开 Windows 搜索），画了手势却截不到图；
        // 这类"动作 id 写错/写了个不存在的功能"没人验过，所以在这里钉死。
        var gsettings = DefaultSettings.Create();
        var gctx = new Core.Actions.ActionContext
        {
            Settings = () => gsettings,
            Clipboard = new Core.Actions.ClipboardService(),
            Windows = new Core.Actions.WindowActions(),
            WindowBindings = new Core.Actions.WindowBindingService(),
            Mouse = new Core.Actions.MouseService(),
            Notify = _ => { },
        };
        var gcat = Core.Actions.ActionCatalog.Create(gctx);
        foreach (var g in fresh.Gestures.Where(g => !string.IsNullOrEmpty(g.Action)))
        {
            string id = g.Action.Contains(':') ? g.Action[..(g.Action.IndexOf(':') + 1)] + "*" : g.Action;
            Check("默认手势「" + g.Name + "」的动作存在：" + g.Action, gcat.Get(g.Action) != null, id);
        }
        Check("动作表里「截图」是内置动作，不靠发送 Win+S",
            gcat.Get("screenshot") != null && gcat.Get("screenshot")!.NeedsArg == false);
        Check("第二次启动不重复播种", !GestureDefaults.Ensure(fresh));
        fresh.Gestures.RemoveAll(g => g.Kind == "hotcorner");
        Check("用户删掉默认热角后不会偷偷补回",
            !GestureDefaults.Ensure(fresh) && !fresh.Gestures.Any(g => g.Kind == "hotcorner"));

        /* 「右键画 ↓ 再点左键」这个组合手势在 旧版手势引擎的原配置里是"刷新"（发 F5），
         * 5.10.1 又按同名需求补过一条"粘贴并 Enter"。两者同一个形状，用户后来明确
         * 拍了板：**保留刷新、去掉粘贴并 Enter**（理由见 docs/手势识别诊断与修复.md）。
         *
         * 1.0 起内置库里就有"刷新"，所以老配置（BuiltinsVersion = 7）升级时，
         * <8 段那条补植会因为"已经有同形状的手势"而跳过 —— 这里钉住这个行为，
         * 免得哪天有人把补植条件放宽，又给用户塞进第二条撞车的组合手势。 */
        var pasteGone = new AppSettings();
        pasteGone.GestureOptions.BuiltinsVersion = 7;
        GestureDefaults.Ensure(pasteGone);
        var chordOnes = pasteGone.Gestures.Where(g =>
            string.Equals(g.Chord, "left", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(g.Pattern, "↓", StringComparison.Ordinal)).ToList();
        CheckEqual("同一形状（右键 + 左键的 ↓）只留一条", chordOnes.Count, 1);
        CheckEqual("留下来的是「刷新」而不是「粘贴并 Enter」", chordOnes[0].Name, "刷新");
        Check("不会再塞第二条「粘贴并 Enter」",
            !pasteGone.Gestures.Any(g => g.Name == "粘贴并 Enter"));
        Check("刷新带稳定 Id（否则编辑/删除对不上）", !string.IsNullOrEmpty(chordOnes[0].Id));

        pasteGone.Gestures.RemoveAll(g => string.Equals(g.Chord, "left", StringComparison.OrdinalIgnoreCase));
        Check("补过一次之后再删就不会又被塞回来",
            !GestureDefaults.Ensure(pasteGone) && !pasteGone.Gestures.Any(g => g.Chord == "left"));

        // 旧版把斜线记成单方向；升级后只迁移“整条轨迹本来就是斜线”的条目。
        var legacy = new AppSettings();
        legacy.GestureOptions.BuiltinsVersion = 4;
        legacy.Gestures.Add(new MouseGesture
        {
            Id = "legacy-diagonal", Name = "旧斜线", Kind = "stroke", Button = "right",
            Pattern = "↓", Path = new List<int> { 0, 0, 1000, 1000 }, Action = "copy"
        });
        GestureDefaults.Ensure(legacy);
        CheckEqual("旧斜线迁移成 ↘", legacy.Gestures.First(g => g.Id == "legacy-diagonal").Pattern, "↘");

        /* 旧版把一条左下斜线记成“↓←”，新识别器按 Path 重算后应变成 ↙；
         * 真正的直角（先下再右）必须保持 ↓→，不能被误改成斜线。 */
        var legacyCurve = new AppSettings();
        legacyCurve.GestureOptions.BuiltinsVersion = 5;
        legacyCurve.Gestures.Add(new MouseGesture
        {
            Id = "legacy-curve", Name = "旧左下斜线", Kind = "stroke", Button = "right",
            Pattern = "↓←", Path = new List<int> { 1000, 0, 0, 1000 }, Action = "copy"
        });
        legacyCurve.Gestures.Add(new MouseGesture
        {
            Id = "legacy-right-angle", Name = "旧直角", Kind = "stroke", Button = "right",
            Pattern = "↓→", Path = new List<int> { 0, 0, 0, 500, 500, 500 }, Action = "paste"
        });
        GestureDefaults.Ensure(legacyCurve);
        CheckEqual("旧多段斜线重算成 ↙", legacyCurve.Gestures.First(g => g.Id == "legacy-curve").Pattern, "↙");
        CheckEqual("真正的直角保持 ↓→", legacyCurve.Gestures.First(g => g.Id == "legacy-right-angle").Pattern, "↓→");

        Check("斜线和直角手势不算重复",
            GestureIdentity.Find(new[]
            {
                new MouseGesture { Kind = "stroke", Button = "right", Pattern = "↓←" }
            }, new MouseGesture { Kind = "stroke", Button = "right", Pattern = "↙" }, null) == null);

        /* ---- 只有方向串的存量手势：合成折线进同一个引擎，方向串本身不再参与打分 ---- */
        var skUp = GesturePattern.Sketch("↑");
        var skDown = GesturePattern.Sketch("↓");
        CheckEqual("↑→ 合成 3 个点（起点 + 两段）", GesturePattern.Sketch("↑→").Count, 3);
        Check("通配合不出折线", GesturePattern.Sketch(GesturePattern.Wildcard).Count == 0);
        Check("↑ 合成到屏幕上方、↓ 合成到下方",
            skUp.Count == 2 && skDown.Count == 2 && skUp[^1].Y < 0 && skDown[^1].Y > 0,
            $"{skUp[^1].Y:0} / {skDown[^1].Y:0}");
        var skA = GesturePattern.Sketch("↘↗");
        var skB = GesturePattern.Sketch("↘↗");
        Check("同一条方向串合成的折线逐点相同",
            skA.Count == skB.Count && skA.Zip(skB).All(p => p.First == p.Second));

        /* 微信的 W：存下来的方向串是 ↑↓↑↓（错的），真画出来是 ↘↗↘↗。
         * 只要轨迹对得上就该触发 —— 箭头串不参与形状手势的判定。 */
        var wGesture = new MouseGesture
        {
            Id = "weixin-w", Name = "微信", Kind = "stroke", Button = "right", Action = "openFile",
            Pattern = "↑↓↑↓",
            Path = new List<int> { 0, 0, 229, 909, 396, 153, 553, 902, 1000, -95 },
        };
        var wSettings = new AppSettings();
        wSettings.Gestures.Add(wGesture);
        var wDraw = new List<GestureMath.Pt>();
        var wCorners = new[] { (0.0, 0.0), (229.0, 909.0), (396.0, 153.0), (553.0, 902.0), (1000.0, 0.0) };
        for (int i = 1; i < wCorners.Length; i++)
        {
            var (x0, y0) = wCorners[i - 1];
            var (x1, y1) = wCorners[i];
            for (int k = 0; k <= 20; k++)
            {
                double t = k / 20.0;
                wDraw.Add(new GestureMath.Pt(
                    x0 + (x1 - x0) * t + 6 * Math.Sin(k * 1.7),
                    y0 + (y1 - y0) * t + 6 * Math.Cos(k * 1.3)));
            }
        }
        string wPattern = GesturePattern.FromPoints(wDraw);
        var wHit = GestureService.PickStroke(wSettings, 0x02, "", wDraw, wSettings.GestureOptions);
        Check("画一个 W 能命中 W 手势（存的方向串是错的也无所谓）",
            wHit.Hit?.Id == "weixin-w", wPattern + " -> " + (wHit.Hit?.Id ?? "null"));
        Check("W 和存下来的方向串确实不一样（说明是形状认出来的）",
            string.Equals(wPattern, wGesture.Pattern, StringComparison.Ordinal) == false, wPattern);
        Check("偏差分数是阈值归一化的刻度（≤1 才算命中）", wHit.Score <= 1.0, wHit.Score.ToString("F3"));

        /* ---- 5.13.0：存量手势只有方向串、没有轨迹 → 合成折线，从此走同一套形状判定 ---- */
        var v9 = new AppSettings();
        v9.GestureOptions.BuiltinsVersion = 9;
        v9.Gestures.Add(new MouseGesture { Id = "v9-down", Name = "旧向下", Kind = "stroke", Button = "right", Pattern = "↓", Action = "copy" });
        v9.Gestures.Add(new MouseGesture { Id = "v9-two", Name = "旧两段", Kind = "stroke", Button = "right", Pattern = "↑→", Action = "paste" });
        v9.Gestures.Add(new MouseGesture { Id = "v9-wild", Name = "通配", Kind = "stroke", Button = "right", Pattern = "*", Action = "copy" });
        v9.Gestures.Add(new MouseGesture { Id = "v9-wheel", Name = "滚轮", Kind = "wheel", Corner = 1, Wheel = -1, Action = "volumeDown" });
        GestureDefaults.Ensure(v9);
        var v9Down = v9.Gestures.First(g => g.Id == "v9-down");
        Check("v10：只有方向串的手势合成了轨迹", v9Down.HasPath, v9Down.Path.Count + " 个坐标");
        CheckEqual("v10：方向串原样留着（只是不再参与判定）", v9Down.Pattern, "↓");
        Check("v10：合成出来的轨迹能进引擎", GestureEngineAdapter.CanMatch(v9Down));
        CheckEqual("v10：迁移后版本号提到最新", v9.GestureOptions.BuiltinsVersion, GestureDefaults.Version);
        var v9Path = new List<int>(v9Down.Path);
        GestureDefaults.Ensure(v9);
        Check("v10：再跑一次迁移不会改已经合成好的轨迹", v9Down.Path.SequenceEqual(v9Path));
        Check("v10：通配手势不合成轨迹", !v9.Gestures.First(g => g.Id == "v9-wild").HasPath);
        Check("v10：滚轮手势不合成轨迹", !v9.Gestures.First(g => g.Id == "v9-wheel").HasPath);

        /* 合成出来的折线真的能认出来：照 ↓ 的方向画一笔（带手抖）。 */
        var v9Draw = new List<GestureMath.Pt>();
        for (int i = 0; i <= 40; i++)
            v9Draw.Add(new GestureMath.Pt(500 + 1.5 * Math.Sin(i * 0.3), 200 + i * 12 + 0.8 * Math.Cos(i * 0.4)));
        var v9Hit = GestureEngineAdapter.Match(
            new[] { v9Down, v9.Gestures.First(g => g.Id == "v9-two") }, v9Draw, v9.GestureOptions);
        CheckEqual("v10：往下画一笔命中合成出来的 ↓", v9Hit.Hit?.Id, "v9-down");

        /* ---- 5.15.0：识别前的加工（等距重采样 → 平滑 → 按尺度丢点）----
         * 老 bug：运行期每 2px 记一个点，1~2px 的手抖让每小段方向乱跳，18° 合并压不掉，
         * 手绘折点轻松到 200+，超过引擎 128 点上限 → 一律"不可比"、界面上永远是未识别。
         * 现场 45 条手势自测 0/129 次认出自己。 */
        var noisy = new List<GestureMath.Pt>();
        for (int i = 0; i <= 500; i++)
            noisy.Add(new GestureMath.Pt(100 + i, 300 + 1.2 * Math.Sin(i * 2.1)));
        var noisyStroke = GestureEngineAdapter.DrawnShape(noisy);
        Check("5.15：500 个抖动点的直线压得进引擎上限",
            noisyStroke != null && noisyStroke.Stroke.Count <= GestureEngineAdapter.MaxTemplatePoints,
            noisyStroke?.Stroke.Count.ToString() ?? "null");

        /* 3 点折线模板 vs 同形手绘：平滑必须按"几何"而不是按"点数"，
         * 否则同样半径对 3 点模板就是整条链一起抹，直角被削成斜坡 —— 实测距离 0.12，超阈两倍多。 */
        var cornerTpl = new MouseGesture
        {
            Id = "corner", Name = "直角", Kind = "stroke", Button = "right", Action = "copy",
            Path = new List<int> { 0, 1000, 600, 1000, 600, 0 },
        };
        var cornerDraw = new List<GestureMath.Pt>();
        for (int i = 0; i <= 600; i += 2)
            cornerDraw.Add(new GestureMath.Pt(i, 1000 + 0.8 * Math.Sin(i * 1.7)));
        for (int i = 2; i <= 1000; i += 2)
            cornerDraw.Add(new GestureMath.Pt(600 + 0.8 * Math.Cos(i * 1.3), 1000 - i));
        double cornerDistance = GestureEngineAdapter.Distance(cornerTpl, cornerDraw);
        Check("5.15：三点折线模板与同形手绘的距离近似为零", cornerDistance < 0.01, cornerDistance.ToString("F4"));

        var dense = new List<GestureMath.Pt>();
        for (int i = 0; i <= 600; i += 8) dense.Add(new GestureMath.Pt(i, 1000));
        for (int i = 8; i <= 1000; i += 8) dense.Add(new GestureMath.Pt(600, 1000 - i));
        double denseDistance = GestureEngineAdapter.Distance(cornerTpl, dense);
        Check("5.15：画快画慢（采样密度差 4 倍）不影响判定", denseDistance < 0.01, denseDistance.ToString("F4"));

        /* v1.7.6：识别前的滑动平均已删。*/
        /* ---- 5.10.6：手势表清理 + 老动作升级 ---- */
        var cleanup = new AppSettings();
        cleanup.GestureOptions.BuiltinsVersion = 8;
        /* 音量那两条要照着现场数据造：Kind=wheel、Button 空、Corner 有值、
         * 两条的滚轮方向不同（否则先被"同一条手势去重"删掉，测的就不是迁移了）。 */
        cleanup.Gestures.Add(new MouseGesture { Id = "vol1", Name = "音量-", Kind = "wheel", Button = "", Corner = 1, Wheel = -1, Arg = "volumedown", Action = "volumeDown" });
        cleanup.Gestures.Add(new MouseGesture { Id = "vol2", Name = "音量+", Kind = "wheel", Button = "", Corner = 1, Wheel = 1, Arg = "volumeup", Action = "volumeUp" });
        cleanup.Gestures.Add(new MouseGesture { Id = "edgevol", Name = "上边缘 · 滚轮向上调音量", Kind = "edgewheel", Edge = 1, Wheel = -1, Action = "volumeUp" });
        cleanup.Gestures.Add(new MouseGesture { Id = "tm", Name = "任务管理器", Kind = "stroke", Button = "right", Pattern = "↓", Action = "runProgram", Arg = "cmd.exe /c taskmgr" });
        cleanup.Gestures.Add(new MouseGesture { Id = "weixin", Name = "微信", Kind = "stroke", Button = "right", Pattern = "↗", Action = "runProgram", Arg = "\"D:\\software\\Weixin\\Weixin.exe\"" });
        cleanup.Gestures.Add(new MouseGesture { Id = "url", Name = "打开网址", Kind = "stroke", Button = "right", Pattern = "↑", Action = "openUrl", Arg = "https://baidu.com" });
        cleanup.Gestures.Add(new MouseGesture { Id = "find", Name = "搜一搜", Kind = "stroke", Button = "right", Pattern = "←", Action = "search:bd", Arg = "https://baidu.com/s?wd=" });
        GestureDefaults.Ensure(cleanup);
        Check("5.10.6：删掉「音量-」「音量+」", !cleanup.Gestures.Any(g => g.Name is "音量-" or "音量+"));
        Check("5.10.6：贴边滚轮的调音量不动", cleanup.Gestures.Any(g => g.Id == "edgevol"));
        CheckEqual("5.10.6：cmd.exe /c taskmgr 改成内置动作",
            cleanup.Gestures.First(g => g.Id == "tm").Action, "openTaskManager");
        Check("5.10.6：任务管理器不再带参数", string.IsNullOrEmpty(cleanup.Gestures.First(g => g.Id == "tm").Arg));
        /* 收窄语义之后：exe 路径是「运行命令」能直接启动的东西，不该再迁去「直达文件」。
         * 迁过去等于让"打开文件"的入口去干"运行程序"的事 —— 又回到两个功能打架。 */
        CheckEqual("5.10.6：裸 exe 路径保持「运行命令」",
            cleanup.Gestures.First(g => g.Id == "weixin").Action, "runProgram");
        Check("5.10.6：exe 参数原样留着（带引号也能拆）",
            cleanup.Gestures.First(g => g.Id == "weixin").Arg!.Contains("Weixin.exe", StringComparison.Ordinal),
            cleanup.Gestures.First(g => g.Id == "weixin").Arg ?? "null");
        CheckEqual("5.10.6：openUrl 改成直达网址",
            cleanup.Gestures.First(g => g.Id == "url").Action, "webPage");
        Check("5.10.6：搜索动作里的网址模板参数被清掉",
            string.IsNullOrEmpty(cleanup.Gestures.First(g => g.Id == "find").Arg),
            cleanup.Gestures.First(g => g.Id == "find").Arg ?? "null");

        /* 编辑器吞动作的善后：动作是被隐藏的兼容动作时，老版本会把它改成
         * 「禁用这个键」（swallowKey）并把参数清空。迁移要把名字对得上的修回来。 */
        var clobbered = new AppSettings();
        clobbered.GestureOptions.BuiltinsVersion = 8;
        clobbered.Gestures.Add(new MouseGesture { Id = "tm2", Name = "任务管理器", Kind = "stroke", Button = "right", Pattern = "↑", Action = "swallowKey" });
        clobbered.Gestures.Add(new MouseGesture { Id = "wx2", Name = "微信", Kind = "stroke", Button = "right", Pattern = "↘", Action = "swallowKey" });
        clobbered.Gestures.Add(new MouseGesture { Id = "bookx", Name = "Bookxnote pro", Kind = "stroke", Button = "right", Pattern = "←", Action = "runProgram", Arg = @"C:\Program Files\Bookx Software\BookxNote Pro\BookxNotePro.exe" });
        GestureDefaults.Ensure(clobbered);

        CheckEqual("被吞成「禁用这个键」的任务管理器修回内置动作",
            clobbered.Gestures.First(g => g.Id == "tm2").Action, "openTaskManager");
        var wx2 = clobbered.Gestures.First(g => g.Id == "wx2");
        Check("微信要么修成直达文件、要么保持原样（这台机器没装微信时不动）",
            wx2.Action == "swallowKey" || (wx2.Action == "openFile" && System.IO.File.Exists(wx2.Arg)),
            wx2.Action + " " + wx2.Arg);
        var bookx = clobbered.Gestures.First(g => g.Id == "bookx");
        CheckEqual("带空格的 exe 路径也保持「运行命令」", bookx.Action, "runProgram");
        CheckEqual("带空格的路径原样保留", bookx.Arg, @"C:\Program Files\Bookx Software\BookxNote Pro\BookxNotePro.exe");

        /* 文档路径才是该迁去「直达文件」的：它以前靠 UseShellExecute 双击打开，
         * 收窄后的「运行命令」会拒绝它。临时文件保证 File.Exists 这一路真的走到。 */
        string docPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "inputplus-migrate-doc.txt");
        System.IO.File.WriteAllText(docPath, "x");
        try
        {
            var docSettings = new AppSettings();
            docSettings.GestureOptions.BuiltinsVersion = 8;
            docSettings.Gestures.Add(new MouseGesture
            {
                Id = "doc", Name = "打开文档", Kind = "stroke", Button = "right",
                Pattern = "↗", Action = "runProgram", Arg = docPath,
            });
            GestureDefaults.Ensure(docSettings);
            var docG = docSettings.Gestures.First(g => g.Id == "doc");
            CheckEqual("文档路径迁到「直达文件」", docG.Action, "openFile");
            CheckEqual("文档路径原样带走", docG.Arg, docPath);
        }
        finally
        {
            try { System.IO.File.Delete(docPath); } catch { }
        }

        // ---- 同一手势只能绑一个动作（去重键） ----
        var dupA = new MouseGesture { Kind = "stroke", Button = "right", Pattern = "↓", Action = "sendKeys", Arg = "ctrl+v" };
        var dupB = new MouseGesture { Kind = "stroke", Button = "right", Pattern = "↓", Action = "runProgram" };
        Check("同笔画同键不同动作算重复", GestureIdentity.Find(new[] { dupA }, dupB, null) != null);
        var dupChord = new MouseGesture { Kind = "stroke", Button = "right", Chord = "left", Pattern = "↓" };
        Check("组合键不同不算重复", GestureIdentity.Find(new[] { dupA }, dupChord, null) == null);
        var dupApp = new MouseGesture { Kind = "stroke", Button = "right", Pattern = "↓", AppPath = @"C:\demo.exe" };
        Check("不同作用目标不算重复", GestureIdentity.Find(new[] { dupA }, dupApp, null) == null);
        CheckEqual("启动清理重复（次数相同留列表靠前的）",
            GestureIdentity.RemoveDuplicates(new List<MouseGesture> { dupA, dupB, dupChord }), 1);

        /* 用户实拍：画「关闭」（右键 ↓→）却触发了「休眠」。两条方向串一模一样，
         * 形状只差 0.7%（1000 空间）—— 手画的时候根本分不出来，引擎只能按距离
         * 随便挑一条，挑错就是"我画的是关闭，它给我休眠"。这种差别必须当成重复
         * 在清理阶段收掉。两条次数都是 0，所以留排在前面的「关闭」（与旧版一致）。 */
        var closeG = new MouseGesture
        {
            Id = "g-close", Name = "关闭", Kind = "stroke", Button = "right", Pattern = "↓→",
            Action = "customKey", Arg = "ctrl+w",
            Path = new List<int> { 0, 0, -130, 825, 28, 858, 1000, 659 }
        };
        var sleepG = new MouseGesture
        {
            Id = "g-sleep", Name = "休眠", Kind = "stroke", Button = "right", Pattern = "↓→",
            Action = "runProgram", Arg = "rundll32.exe powrprof.dll,SetSuspendState",
            Path = new List<int> { 0, 0, -118, 806, 36, 862, 1000, 650 }
        };
        var nearDup = new List<MouseGesture> { closeG, sleepG };
        CheckEqual("方向串一样、形状只差 0.7% 的两条算重复（关闭/休眠）",
            GestureIdentity.RemoveDuplicates(nearDup), 1);
        CheckEqual("收掉重复后留下的是排在前面的「关闭」", nearDup.Count == 1 ? nearDup[0].Name : "?", "关闭");

        /* 反过来：方向串一样但形状差得开（一条直着一拐 vs 一条大 L），
         * 仍然要各自保留 —— 门槛不能宽到把真手势也吃掉。 */
        var farShape = new MouseGesture
        {
            Id = "g-prev", Name = "换个样", Kind = "stroke", Button = "right", Pattern = "↓→",
            Action = "customKey", Arg = "ctrl+pageup",
            Path = new List<int> { 0, 0, 20, 1000, 1000, 1000 }
        };
        CheckEqual("方向串一样但形状差得开的两条都留着",
            GestureIdentity.RemoveDuplicates(new List<MouseGesture> { closeG.Clone(), farShape }), 0);

        /* ---- 去重改成"保留最有用的那条"（2026-12-03） ----
         *
         * 旧实现只认"列表靠前"，而列表顺序由导入顺序 / 补内置手势的顺序决定，
         * 跟用户实际在用的那条无关 —— 症状是"我以前明明能用，升级后按了没反应，
         * 列表里那条也没了"。现在同一冲突组里留 UseCount 最大的那条。
         * 现场对应：右键 ↓ 一簇四条（粘贴 / 粘贴并 Enter / 系统设置 / 刷新↓）
         * 只有排第一的能响，右键 ← 里「后退」永远不响。 */
        var usedLess = new MouseGesture
        {
            Id = "g-less", Name = "用得少的", Kind = "stroke", Button = "right", Pattern = "↓→",
            Action = "customKey", Arg = "ctrl+w", UseCount = 1,
            Path = new List<int> { 0, 0, -130, 825, 28, 858, 1000, 659 }
        };
        var usedMore = usedLess.Clone();
        usedMore.Id = "g-more";
        usedMore.Name = "常用的那条";
        usedMore.UseCount = 37;

        var pickUsed = new List<MouseGesture> { usedLess, usedMore };
        CheckEqual("重复组里只删一条", GestureIdentity.RemoveDuplicates(pickUsed), 1);
        CheckEqual("保留使用次数最多的那条（不是列表靠前的那条）",
            pickUsed.Count == 1 ? pickUsed[0].Name : "?", "常用的那条");
        Check("保留的那条带着自己的使用次数", pickUsed.Count == 1 && pickUsed[0].UseCount == 37);

        // 次数相同 → 退回"留列表靠前"（老配置里 UseCount 全是 0，行为与旧版一致）
        var tieA = usedLess.Clone();
        tieA.Name = "靠前的";
        tieA.UseCount = 5;
        var tieB = usedLess.Clone();
        tieB.Name = "靠后的";
        tieB.UseCount = 5;
        var pickTie = new List<MouseGesture> { tieA, tieB };
        CheckEqual("次数相同也删一条", GestureIdentity.RemoveDuplicates(pickTie), 1);
        CheckEqual("次数相同保留列表靠前的那条",
            pickTie.Count == 1 ? pickTie[0].Name : "?", "靠前的");
        CheckEqual("合并幂等：同一份表再跑一次是 0", GestureIdentity.RemoveDuplicates(pickTie), 0);

        // 老配置（全是 0 次）必须和旧版表现完全一致：留列表靠前那条
        var legacyA = usedLess.Clone();
        legacyA.Name = "老甲";
        legacyA.UseCount = 0;
        var legacyB = usedLess.Clone();
        legacyB.Name = "老乙";
        legacyB.UseCount = 0;
        var legacyDup = new List<MouseGesture> { legacyA, legacyB };
        CheckEqual("老配置（次数全 0）照旧删一条", GestureIdentity.RemoveDuplicates(legacyDup), 1);
        CheckEqual("老配置（次数全 0）照旧留列表靠前的那条",
            legacyDup.Count == 1 ? legacyDup[0].Name : "?", "老甲");

        /* ★ 2026-12-04（BUG-03）：安全阀 —— **绝不能因为去重让一条手势"从能用变成不能用"**。
         *
         * 旧规则只看 UseCount，于是「开着但次数少」的那条会被「关着但次数多」的那条
         * 挤掉：用户看到的不是"少了一条"，而是"这条手势怎么按都没反应，而且列表里
         * 找不到了" —— 而 `LogRemoval` 那一格以前只写一行 Warn，不阻止。
         * 这四条钉住「启用状态优先于次数」，同时不破坏「同级并列留先遇到的那条」。 */
        {
            // ① 开着但次数少 vs 关着但次数多 → 必须留开着的那条
            var onFew = usedLess.Clone();
            onFew.Id = "s-on-few"; onFew.Name = "开着·用得少"; onFew.UseCount = 0; onFew.Enabled = true;
            var offMany = usedLess.Clone();
            offMany.Id = "s-off-many"; offMany.Name = "关着·用得多"; offMany.UseCount = 99; offMany.Enabled = false;
            var pickEnabled = new List<MouseGesture> { offMany, onFew };   // 关着的那条排在前面
            CheckEqual("安全阀：一条开一条关也只删一条", GestureIdentity.RemoveDuplicates(pickEnabled), 1);
            CheckEqual("安全阀：次数不能盖过启用状态（留开着的那条）",
                pickEnabled.Count == 1 ? pickEnabled[0].Name : "?", "开着·用得少");
            Check("安全阀：留下的那条确实是开着的",
                pickEnabled.Count == 1 && pickEnabled[0].Enabled);

            // ② 反过来排（开着的在前、关着的在后）→ 同样留开着的那条，删掉的是关着的那条
            var onFew2 = usedLess.Clone();
            onFew2.Id = "s-on-few2"; onFew2.Name = "开着·用得少2"; onFew2.UseCount = 0; onFew2.Enabled = true;
            var offMany2 = usedLess.Clone();
            offMany2.Id = "s-off-many2"; offMany2.Name = "关着·用得多2"; offMany2.UseCount = 99; offMany2.Enabled = false;
            var pickEnabled2 = new List<MouseGesture> { onFew2, offMany2 };
            CheckEqual("安全阀：开着的在前也只删一条", GestureIdentity.RemoveDuplicates(pickEnabled2), 1);
            CheckEqual("安全阀：开着的在前，被删的必须是关着的那条",
                pickEnabled2.Count == 1 ? pickEnabled2[0].Name : "?", "开着·用得少2");

            // ③ 两条都开着 → 规则不变，次数多的留
            var bothOn1 = usedLess.Clone();
            bothOn1.Id = "s-both-1"; bothOn1.Name = "都开·少"; bothOn1.UseCount = 1; bothOn1.Enabled = true;
            var bothOn2 = usedLess.Clone();
            bothOn2.Id = "s-both-2"; bothOn2.Name = "都开·多"; bothOn2.UseCount = 37; bothOn2.Enabled = true;
            var pickBothOn = new List<MouseGesture> { bothOn1, bothOn2 };
            CheckEqual("安全阀：两条都开着时规则不变（留次数多的）",
                GestureIdentity.RemoveDuplicates(pickBothOn), 1);
            CheckEqual("安全阀：两条都开着 → 留「都开·多」",
                pickBothOn.Count == 1 ? pickBothOn[0].Name : "?", "都开·多");

            // ④ 两条都关着 → 规则不变，次数多的留（它们本来就不触发，删哪条都不影响可用性）
            var bothOff1 = usedLess.Clone();
            bothOff1.Id = "s-off-1"; bothOff1.Name = "都关·少"; bothOff1.UseCount = 1; bothOff1.Enabled = false;
            var bothOff2 = usedLess.Clone();
            bothOff2.Id = "s-off-2"; bothOff2.Name = "都关·多"; bothOff2.UseCount = 37; bothOff2.Enabled = false;
            var pickBothOff = new List<MouseGesture> { bothOff1, bothOff2 };
            CheckEqual("安全阀：两条都关着时规则不变（留次数多的）",
                GestureIdentity.RemoveDuplicates(pickBothOff), 1);
            CheckEqual("安全阀：两条都关着 → 留「都关·多」",
                pickBothOff.Count == 1 ? pickBothOff[0].Name : "?", "都关·多");
        }

        /* ★ 2026-12-04（BUG-03）：导入路径 / 启动路径都要留独立于 `.bak` 的快照。
         * `.bak` 只保一代（任何一次后续保存都会轮换掉），所以 `WriteGestureSnapshot`
         * 必须真的落一份文件出来，且不参与 .bak 轮换。 */
        {
            string dataDir = InputPlus.Core.AppPaths.DataDir;
            var snapshotSource = new List<MouseGesture>
            {
                usedLess.Clone(),
                usedMore.Clone(),
            };
            snapshotSource[0].Id = "snap-a"; snapshotSource[0].Name = "快照甲";
            snapshotSource[1].Id = "snap-b"; snapshotSource[1].Name = "快照乙";

            int before = SettingsStore.ListGestureSnapshots().Count;
            string snapPath = SettingsStore.WriteGestureSnapshot(snapshotSource);
            Check("手势快照：写得出文件", snapPath.Length > 0, snapPath);
            Check("手势快照：落在数据目录里",
                snapPath.Length > 0 && snapPath.StartsWith(dataDir, StringComparison.OrdinalIgnoreCase), snapPath);
            Check("手势快照：文件名带 settings.gestures- 前缀",
                snapPath.Length > 0 && Path.GetFileName(snapPath).StartsWith("settings.gestures-", StringComparison.Ordinal), snapPath);
            Check("手势快照：真的落盘了", snapPath.Length > 0 && File.Exists(snapPath), snapPath);
            Check("手势快照：写完能枚举到（比写之前多）",
                SettingsStore.ListGestureSnapshots().Count > before);
            Check("手势快照：不影响 settings.json.bak 的轮换（没有顺手改主设置文件）",
                !File.Exists(InputPlus.Core.AppPaths.SettingsFile + ".tmp"));
        }

        /* ★ NEW-06（v1.7.98）：<see cref="GestureDefaults.Ensure"/> 里有**六处**会静默删掉
         * 用户手势（两次 RemoveAll、四次 RemoveDuplicates、UnifyCorners 的同角去重），
         * 而 BUG-03 只给 AppHost.MergeDuplicateGestures 与 GestureImport 两条路径加了快照 ——
         * 也就是说启动迁移这条**最主要**的删除路径以前一条快照都不落，
         * 撤销入口只剩 settings.json.bak（只保一代，界面上任何一次改动就冲掉了）。
         * 与 docs/DATA-LOSS-POSTMORTEM-2026-11-17.md 的结论同构。
         *
         * 判据用"新增了哪个文件"而不是"数量变多了"：ListGestureSnapshots 写完会
         * PruneGestureSnapshots（只留 10 份），数量在满额时不会变。 */
        {
            var beforeFiles = new HashSet<string>(
                SettingsStore.ListGestureSnapshots(), StringComparer.OrdinalIgnoreCase);

            /* BuiltinsVersion 直接给到最新：版本迁移块全部跳过，只留"每次启动都跑"的
             * 那几段（:57 的 RemoveDuplicates + UnifyCorners），这样断言盯的就是
             * 启动时那条真实的删除路径，而不是某个只升级一次才跑的分支。 */
            var migrate = new AppSettings();
            migrate.GestureOptions.BuiltinsVersion = GestureDefaults.Version;
            migrate.Gestures.Add(new MouseGesture
            {
                Id = "mig-1", Name = "迁移甲", Kind = "stroke", Button = "right", Pattern = "↓",
                Action = "customKey", Arg = "ctrl+c", Path = new List<int> { 0, 0, 0, 1000 }
            });
            migrate.Gestures.Add(new MouseGesture
            {
                Id = "mig-2", Name = "迁移乙", Kind = "stroke", Button = "right", Pattern = "↓",
                Action = "customKey", Arg = "ctrl+v", Path = new List<int> { 0, 0, 0, 1000 }
            });

            bool migrateChanged = GestureDefaults.Ensure(migrate);
            string? freshSnap = SettingsStore.ListGestureSnapshots()
                .FirstOrDefault(p => !beforeFiles.Contains(p));

            Check("手势迁移：Ensure 确实删掉了重复手势（这条用例真的走到了删除路径）",
                migrateChanged && migrate.Gestures.Count == 1,
                $"changed={migrateChanged}，剩 {migrate.Gestures.Count} 条");
            Check("手势迁移：Ensure 删手势之前必须落一份独立于 .bak 的快照",
                freshSnap != null && File.Exists(freshSnap), freshSnap ?? "（没有新快照）");
            Check("手势迁移：快照不是空文件",
                freshSnap != null && new FileInfo(freshSnap).Length > 0,
                freshSnap != null ? new FileInfo(freshSnap).Length.ToString() : "-");

            /* 反向：一条都不删时**不许**写快照 —— 每次启动都写会把 10 份配额里
             * 真正的历史挤掉。 */
            var beforeNoop = new HashSet<string>(
                SettingsStore.ListGestureSnapshots(), StringComparer.OrdinalIgnoreCase);
            var noop = new AppSettings();
            noop.GestureOptions.BuiltinsVersion = GestureDefaults.Version;
            noop.Gestures.Add(new MouseGesture
            {
                Id = "noop-1", Name = "不重复", Kind = "stroke", Button = "right", Pattern = "→",
                Action = "customKey", Arg = "ctrl+w", Path = new List<int> { 0, 0, 1000, 0 }
            });
            GestureDefaults.Ensure(noop);
            Check("手势迁移：一条都没删时不许写快照（否则会挤掉真正的历史）",
                !SettingsStore.ListGestureSnapshots().Any(p => !beforeNoop.Contains(p)));
        }

        /* 同触发键、不同作用目标 → **不许**合并。
         * 「新建」在全局 / explorer / cmd 各有一条，那是"按应用覆盖"，
         * Signature 里含 AppPath，所以它们本来就不会撞成一个签名（别放宽这一条）。 */
        var globalNew = new MouseGesture
        {
            Id = "n-global", Name = "新建", Kind = "stroke", Button = "right", Pattern = "→↓",
            Action = "openExplorerNew", Path = new List<int> { 0, 0, 1000, 0, 1000, 1000 }
        };
        var explorerNew = globalNew.Clone();
        explorerNew.Id = "n-explorer";
        explorerNew.AppPath = @"C:\Windows\explorer.exe";
        var cmdNew = globalNew.Clone();
        cmdNew.Id = "n-cmd";
        cmdNew.AppPath = @"C:\Windows\System32\cmd.exe";
        var scoped = new List<MouseGesture> { globalNew, explorerNew, cmdNew };
        CheckEqual("按目标不同的同名手势不合并（全局 / explorer / cmd 的「新建」）",
            GestureIdentity.RemoveDuplicates(scoped), 0);
        CheckEqual("三条「新建」都还在", scoped.Count, 3);

        /* 2% 门槛没被放宽也没收紧：构造"只挪一个中间点"的两条，
         * 先算出真实形状距离再断言它落在预期的哪一侧 ——
         * 这样 GestureMath 的刻度万一变了，自检红的是"距离不对"，不是一句莫名其妙的"没合并"。 */
        var basePath = new List<int> { 0, 0, 200, 800, 400, 850, 1000, 700 };
        MouseGesture Bent(int dy, string id, string name) => new()
        {
            Id = id, Name = name, Kind = "stroke", Button = "right", Pattern = "↓→",
            Action = "customKey", Arg = "ctrl+w",
            Path = new List<int> { 0, 0, 200, 800, 400, 850 + dy, 1000, 700 }
        };
        var baseGesture = Bent(0, "b-base", "原形");
        var nearGesture = Bent(-30, "b-near", "几乎一样");
        var farGesture = Bent(-200, "b-far", "差得开");

        double nearDistance = GestureMath.Distance(GestureMath.Normalize(nearGesture.Points()), baseGesture.Points());
        double farDistance = GestureMath.Distance(GestureMath.Normalize(farGesture.Points()), baseGesture.Points());
        Check($"2% 边界：近的那对距离 {nearDistance:0.0000} 在门槛内", nearDistance <= 0.02);
        Check($"2% 边界：远的那对距离 {farDistance:0.0000} 在门槛外", farDistance > 0.02);
        CheckEqual("2% 以内仍然按重复收掉（门槛没变）",
            GestureIdentity.RemoveDuplicates(new List<MouseGesture> { baseGesture.Clone(), nearGesture.Clone() }), 1);
        CheckEqual("超过 2% 的两条各自保留（门槛没变）",
            GestureIdentity.RemoveDuplicates(new List<MouseGesture> { baseGesture.Clone(), farGesture.Clone() }), 0);

        /* ---- GestureDedupe：同一次运行里同一份表只跑一次 ----
         * 手势页每保存一次都会调它；没有这道闸门，日志里会刷出一串"没有重复手势"，
         * 提示也会重复弹（要求是一次运行最多一条）。 */
        GestureDedupe.ForgetForTests();
        var dedupeSettings = new AppSettings();
        dedupeSettings.Gestures.Add(new MouseGesture
        {
            Id = "d1", Name = "甲", Kind = "stroke", Button = "right", Pattern = "↓",
            Action = "customKey", Arg = "ctrl+c", Path = new List<int> { 0, 0, 0, 1000 }
        });
        dedupeSettings.Gestures.Add(new MouseGesture
        {
            Id = "d2", Name = "乙", Kind = "stroke", Button = "right", Pattern = "↓",
            Action = "customKey", Arg = "ctrl+v", Path = new List<int> { 0, 0, 0, 1000 }
        });
        dedupeSettings.Gestures.Add(new MouseGesture
        {
            Id = "d3", Name = "丙", Kind = "stroke", Button = "right", Pattern = "→",
            Action = "customKey", Arg = "ctrl+x", Path = new List<int> { 0, 0, 1000, 0 }
        });
        CheckEqual("调度器：合并掉 1 条", GestureDedupe.Merge(dedupeSettings, "自检"), 1);
        CheckEqual("调度器：合并后剩两条", dedupeSettings.Gestures.Count, 2);
        Check("调度器：留下的是排在前面的「甲」",
            dedupeSettings.Gestures.Any(g => g.Id == "d1"), string.Join(",", dedupeSettings.Gestures.Select(g => g.Name)));
        CheckEqual("调度器：同一份表再跑一次返回 0（同进程只跑一次）",
            GestureDedupe.Merge(dedupeSettings, "自检"), 0);

        // 表变了（用户又加了一条同形的）→ 闸门放行，重新收敛
        dedupeSettings.Gestures.Add(new MouseGesture
        {
            Id = "d4", Name = "丁", Kind = "stroke", Button = "right", Pattern = "↓",
            Action = "customKey", Arg = "ctrl+z", Path = new List<int> { 0, 0, 0, 1000 }
        });
        CheckEqual("调度器：手势表变了会重新合并", GestureDedupe.Merge(dedupeSettings, "自检"), 1);
        CheckEqual("调度器：再跑一次又回到 0（幂等）", GestureDedupe.Merge(dedupeSettings, "自检"), 0);
        GestureDedupe.ForgetForTests();   // 别影响后面的用例

        // ---- 手势执行期间不再补一条成功提示 ----
        Check("手势执行期间「已发送 Ctrl+W」这类成功提示被拦下",
            AppHost.ShouldSuppressToast(1, "已发送 Ctrl+W（未绑定应用，发给当前窗口）"));
        Check("手势执行期间失败提示照常显示",
            !AppHost.ShouldSuppressToast(1, "✗ 没能关闭窗口：目标窗口已关闭"));
        Check("不在手势里时成功提示照常显示",
            !AppHost.ShouldSuppressToast(0, "已恢复默认设置"));

        // ---- 按下拦截：用不到的触发方式不该把右键变成“注入补发” ----
        var defaults = new GestureOptions();
        Check("单击触发已移除",
            !GestureService.CanStart(new MouseGesture { Kind = "click", Button = "right" }, defaults, 1));
        Check("角落手势不在角落不拦",
            !GestureService.CanStart(new MouseGesture { Kind = "corner", Corner = 2, Button = "right" }, defaults, 0));
        Check("角落手势在对的角落才拦",
            GestureService.CanStart(new MouseGesture { Kind = "corner", Corner = 2, Button = "right" }, defaults, 2));
        Check("笔画手势任何位置都拦",
            GestureService.CanStart(new MouseGesture { Kind = "stroke", Button = "right" }, defaults, 0));
        Check("普通笔画不再受边缘字段影响",
            GestureService.CanStart(new MouseGesture { Kind = "stroke", Button = "right", Edge = 1 }, defaults, 0));
        Check("同方向串的普通笔画仍然算重复",
            GestureIdentity.Find(new[]
            {
                new MouseGesture { Kind = "stroke", Button = "right", Pattern = "→" }
            }, new MouseGesture { Kind = "stroke", Button = "right", Pattern = "→" }, null) != null);

        // ---- 每条手势自己的开关与分按键颜色 ----
        var flags = new MouseGesture { Immediate = true, HideLabel = true };
        var flagsCopy = flags.Clone();
        Check("复制手势时带上立即执行/隐藏名称", flagsCopy.Immediate && flagsCopy.HideLabel);

        var colors = new GestureOptions { TrailColor = "#112233" };
        CheckEqual("没配分键颜色时用统一色", colors.TrailColorFor("right"), "#112233");
        colors.ButtonTrailColors["right"] = "#AABBCC";
        CheckEqual("右键单独配色覆盖统一色", colors.TrailColorFor("right"), "#AABBCC");
        CheckEqual("没配过的中键仍用统一色", colors.TrailColorFor("middle"), "#112233");
        CheckEqual("热角/贴边这种空按键也用统一色", colors.TrailColorFor(""), "#112233");

        // ---- 手势作用目标：默认是指针下方，写错的值一律退回默认 ----
        var targetOpts = new GestureOptions();
        CheckEqual("手势作用目标默认是指针下方的应用", targetOpts.TargetMode, GestureOptions.TargetPointer);
        Check("默认按指针下方的应用匹配", targetOpts.UsesPointerTarget);
        targetOpts.TargetMode = GestureOptions.TargetActive;
        Check("选活动窗口后不再看指针下方", !targetOpts.UsesPointerTarget);
        targetOpts.TargetMode = "ACTIVE";
        Check("作用目标大小写不敏感", !targetOpts.UsesPointerTarget);
        targetOpts.TargetMode = "乱写的";
        Check("作用目标写错退回指针下方", targetOpts.UsesPointerTarget);

        // ---- 真的去解析一次：选活动窗口时目标窗口必须留空（留空 = 不切窗口） ----
        var (activeApp, activeWindow) = GestureService.ResolveTargetForTest(GestureOptions.TargetActive);
        Check("作用目标=活动窗口时不切窗口", activeWindow == IntPtr.Zero);
        Check("作用目标=活动窗口时也给出程序路径", activeApp != null);

        var (pointerApp, pointerWindow) = GestureService.ResolveTargetForTest(GestureOptions.TargetPointer);
        Check("指针下方解析不会抛异常", pointerApp != null);
        Check("记了目标窗口就一定拿到了程序路径", pointerWindow == IntPtr.Zero || (pointerApp != null && pointerApp.Length > 0));

        /* ---- 程序归属判定：规则里**带路径就只认那一条** ----
         *
         * 「禁用手势」和应用程序作用域都用它。以前无条件退化成"文件名主干相等"，
         * 于是 `python.exe` / `setup.exe` / `chrome.exe` 这种同名不同程序全被当成一家：
         * 给 A 程序点了「禁用手势」，机器上所有叫 A.exe 的别的程序也一起没有手势，
         * 而用户看到的清单里明明只写了一条路径。
         *
         * 参数顺序是 (规则, 目标)，反过来"裸名规则"那一支就不成立 —— 这几条一起钉住。 */
        Check("程序归属：规则带路径时，别处同名的程序不算同一程序",
            !InputPlus.Core.Gestures.GestureTriggerMap.SamePathOfRule(
                @"C:\Games\Foo\foo.exe", @"D:\Tools\foo.exe"));
        Check("程序归属：规则带路径时，同一条路径（大小写/斜杠不同）算同一程序",
            InputPlus.Core.Gestures.GestureTriggerMap.SamePathOfRule(
                @"C:/Games/Foo/foo.exe", @"c:\games\foo\FOO.EXE"));
        Check("程序归属：规则只写了文件名时，任意路径下的同名 exe 都算",
            InputPlus.Core.Gestures.GestureTriggerMap.SamePathOfRule(
                "foo.exe", @"D:\Tools\foo.exe"));
        Check("程序归属：不同名的裸名规则不串台",
            !InputPlus.Core.Gestures.GestureTriggerMap.SamePathOfRule("bar.exe", @"D:\Tools\foo.exe"));

        /* ---- T5：引导页「试一试」的练习模式必须一个动作都不发 ----
         *
         * 内置手势里右键 ↓← 同时绑着「退出」(alt+f4) 和「强制退出」(killApp)。
         * 引导页让用户"按住右键画 ↓← 试试"，如果照常执行，用户这一笔就把
         * 引导页自己关掉 —— 等于当场演示了审计里那条缺陷。
         *
         * 断言直接打 ShouldFireAction —— 它就是 Execute 里那道 if 调的同一个函数
         * （不是副本）。把 Execute 里那次调用拿掉，这两条会同时红。
         * 自检不真建 GestureService：它的构造函数会装钩子。 */
        Check("练习模式：这一笔不许发动作", !GestureService.ShouldFireAction(true));
        Check("平时：这一笔照发（证明闸门不是恒假）", GestureService.ShouldFireAction(false));

        /* 引导页自身：四步 + 练习模式/识别事件两个入口必须在。
         * 这几条是"少了就红"的结构断言 —— 引导页那三个改动（多一步、
         * Esc 只关窗、Finish 读手势开关）没有别的自检能兜底。 */
        var obType = typeof(InputPlus.UI.Windows.OnboardingWindow);
        Check("引导页：四步（最后一页是 3）",
            obType.GetField("LastStep",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)
                ?.GetRawConstantValue() is 3);
        Check("引导页：仍然有 Finish（下一步/跳过走它，Esc 不走）",
            obType.GetMethod("Finish",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic) != null);
        Check("手势服务：练习模式开关存在", typeof(GestureService).GetProperty("PracticeMode") != null);
        Check("手势服务：识别事件存在（引导页订阅它打勾）",
            typeof(GestureService).GetEvent("GestureRecognized") != null);

        // ---- 名称与轨迹同生同灭 ----
        // 命中后名称框（以及陪它的轨迹）停留多久，全由 LabelHoldMs 决定：
        // 以前轨迹立刻清、名称再挂 1.2 秒，看起来就是"手势没了名字还在"。
        var holdOpts = new GestureOptions { LabelLingerMs = 0 };
        CheckEqual("名称停留时间不会低于 1.2 秒", GestureService.LabelHoldMs(holdOpts), 1200);
        holdOpts.LabelLingerMs = 3000;
        CheckEqual("名称停留时间跟着配置放大", GestureService.LabelHoldMs(holdOpts), 3000);
        holdOpts.LabelLingerMs = -500;
        Check("配置写了负数也不会提前收", GestureService.LabelHoldMs(holdOpts) >= 1200);

        /* 未识别的收尾：v1.7.122 起**同帧清空**，屏幕上什么都不留 —— 照旧版实现。
         *
         * 旧版实现的证据是两条，缺一不可：
         * · —— 抬起事件 的唯一处理是 （清轨迹）+ `e`；
         *     它**不看**有没有识别出来，所有收尾都走这一句；
         * · —— 未识别（intent == null）时名称框 `a(0)`，连字都不写。
         *
         * 历史：v1.0.0 留 120ms、v1.2.4 整段删（沿用旧版实现）、v1.7.17 恢复 500ms、
         * 之后收到 250ms。这次用户实测"松手了线还赖着"，要求与旧版实现一致 → 0。
         * 这条断言就是**别再改回去**的闸门：非 0 就红。 */
        CheckEqual("未识别：松手同帧清空",
            GestureService.UnrecognizedHoldMs, 0);
        Check("覆盖层仍保留「变灰 + 一句话」这套笔（按住超时在用）",
            typeof(InputPlus.UI.Windows.GestureOverlayWindow).GetMethod("ShowUnrecognized") != null);

        /* 更硬的一道闸门：抬起收尾 `Finish` 里**不许再出现**「变灰 + 一句话」这条调用。
         * 只钉常量不够 —— 有人可以绕开常量直接调 ShowGrayFlash 把提示加回来。
         * 判据走 IL 令牌（见 SelfTest.GestureHold 的 CountToken）。 */
        var finishMethod = typeof(GestureService).GetMethod("Finish",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        var grayFlash = typeof(GestureService).GetMethod("ShowGrayFlash",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Check("未识别：抬起收尾不再走「变灰 + 一句话」",
            finishMethod != null && grayFlash != null && !CallsToken(finishMethod, grayFlash),
            finishMethod == null || grayFlash == null ? "方法缺失" : "调用了 ShowGrayFlash");

        /* 真建一个覆盖层把「未识别」画出来：名称框里必须是那三个字，
         * 轨迹主线必须是**灰的**（R=G=B）且够淡 —— 「按住超时」那一屏要的正是这一套。 */
        try
        {
            var overlay = new InputPlus.UI.Windows.GestureOverlayWindow();
            overlay.ShowUnrecognized(200, 200);
            CheckEqual("未识别：名称框写「未识别」", overlay.LabelTextForTest, "未识别");
            var trailColor = overlay.TrailColorForTest;
            Check("未识别：轨迹是灰的（R=G=B）", trailColor.R == trailColor.G && trailColor.G == trailColor.B, trailColor.ToString());
            Check("未识别：轨迹够淡（alpha < 0x60）", trailColor.A < 0x60, "A=0x" + trailColor.A.ToString("X2"));
            try { overlay.Close(); } catch { }
        }
        catch (Exception ex)
        {
            Check("未识别：覆盖层能画出「未识别」", false, ex.GetType().Name + ": " + ex.Message);
        }

        /* ---- 轨迹两色模型：起手/滑动 = PathColorNormal，认出来 = PathColorRecognized ----
         *
         * 旧版手势引擎就是这么分工的：淡灰（出厂 #00000030）画的时候用，
         * 识别结果一出来由 的 `)` 换成 PathColorRecognized
         * （出厂 #FF5900FF 紫）。
         *
         * ★ v1.7.112（用户 2026-12-08："各个方面都跟旧版实现一致"）：这组断言整体反转。
         * 2026-12-04 晚的 T6 当时把起手改成了配置色（用户原话是"应从上手开始就使用
         * 用户设定的颜色"），与旧版实现正相反；现在起手必须是**灰**，认出之后才变色。
         * 别再照着 T6 的注释把它改回去 —— 那一版的理由已经被这条新要求覆盖了。 */
        try
        {
            var beginOverlay = new InputPlus.UI.Windows.GestureOverlayWindow();
            var beginOpts = new GestureOptions();
            beginOverlay.Begin(beginOpts);
            var beginColor = beginOverlay.TrailColorForTest;
            var mainColor = RgbaColorText.Parse(beginOpts.PathColorRecognized, System.Windows.Media.Colors.Black);
            var normalColor = RgbaColorText.Parse(beginOpts.PathColorNormal, System.Windows.Media.Colors.Black);
            byte expectedA = (byte)Math.Clamp(
                Math.Round(normalColor.A * 1.0 * Math.Clamp(beginOpts.TrailOpacity, 0.05, 1.0)), 0, 255);

            Check("起手：用的是「正在画」的色（旧版实现 PathColorNormal）",
                beginColor.R == normalColor.R && beginColor.G == normalColor.G && beginColor.B == normalColor.B,
                $"{beginColor} vs PathColorNormal {normalColor}");
            Check("起手：还不是配置的「轨迹色」（那要等认出来才换）",
                !(beginColor.R == mainColor.R && beginColor.G == mainColor.G && beginColor.B == mainColor.B),
                $"{beginColor} vs 轨迹色 {mainColor}");
            Check("起手：alpha = PathColorNormal 的 alpha × 轨迹透明度",
                beginColor.A == expectedA, $"A=0x{beginColor.A:X2} 期望 0x{expectedA:X2}");

            /* 认出来之后必须换成用户配的色 —— 设置里的颜色得真的用上。
             * 换个正红来验，免得跟出厂那个紫撞在一起看不出差别。 */
            beginOpts.PathColorRecognized = "#FF0000FF";
            beginOverlay.Begin(beginOpts);
            beginOverlay.MarkRecognized();
            var userRed = beginOverlay.TrailColorForTest;
            Check("认出之后：换成配置的轨迹色（正红）",
                userRed.R == 0xFF && userRed.G == 0 && userRed.B == 0, userRed.ToString());

            /* 分键颜色属于「轨迹色」那一层，所以也只在认出来之后生效。 */
            beginOpts.ButtonTrailColors["right"] = "#00FF00";
            beginOverlay.Begin(beginOpts, "right");
            beginOverlay.MarkRecognized();
            var byButton = beginOverlay.TrailColorForTest;
            Check("认出之后：分键颜色生效（右键 = 绿）",
                byButton.R == 0 && byButton.G == 0xFF && byButton.B == 0, byButton.ToString());
            beginOverlay.Begin(beginOpts, "middle");
            beginOverlay.MarkRecognized();
            var noButton = beginOverlay.TrailColorForTest;
            Check("认出之后：没配的键回落到全局轨迹色（中键 = 红，不是分键的绿）",
                noButton.R == 0xFF && noButton.G == 0 && noButton.B == 0, noButton.ToString());

            Check("起手：仍然没有「正在画」单独配色的入口（DrawingColor 已删）",
                typeof(InputPlus.UI.Windows.GestureOverlayWindow).GetMethod("DrawingColor",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic) == null);

            /* 反方向也要钉：未识别收尾必须回到灰，不能被分键的绿带跑。 */
            beginOverlay.MarkUnrecognized();
            var unrecognized = beginOverlay.TrailColorForTest;
            Check("未识别收尾：即使配了分键色，也换回灰（R=G=B）",
                unrecognized.R == unrecognized.G && unrecognized.G == unrecognized.B, unrecognized.ToString());
            try { beginOverlay.Close(); } catch { }
        }
        catch (Exception ex)
        {
            Check("起手：覆盖层能画出两色模型的轨迹", false, ex.GetType().Name + ": " + ex.Message);
        }

        /* ---- 预览阶段真的会把颜色换过去（v1.7.113）----
         *
         * 上一版把 `MarkRecognized()` 从预览路径里删了，只留 `SettleOverlay` 里那一次 ——
         * 而那一拍 `keepTrail:false` 把轨迹同帧清空，于是**颜色一次都不会变**：
         * 起手灰、收笔还是灰，只有名称框换了个底色。用户 2026-12-08 报的就是这个。
         *
         * 旧版实现是两处都换：在识别事件里 ` : C)`，
         * 意图来了换、意图没了也换回去。这里把「预览标题变化」这层决策连同落地一起钉住：
         * 纯函数四个格子 + 真覆盖层上的颜色跳变 + 「关掉名称也照样换色」。 */
        CheckEqual("预览标题：从无到有 = 认出来了",
            GestureService.ClassifyPreviewTitle("右", ""), GestureService.PreviewTitleStep.Show);
        CheckEqual("预览标题：换成另一条也走同一步",
            GestureService.ClassifyPreviewTitle("上右", "右"), GestureService.PreviewTitleStep.Show);
        CheckEqual("预览标题：没变就不动它",
            GestureService.ClassifyPreviewTitle("右", "右"), GestureService.PreviewTitleStep.Ignore);
        CheckEqual("预览标题：认出来又丢了 = 退回灰",
            GestureService.ClassifyPreviewTitle(null, "右"), GestureService.PreviewTitleStep.RevertToPending);
        CheckEqual("预览标题：一直没认出来就一直是灰",
            GestureService.ClassifyPreviewTitle(null, ""), GestureService.PreviewTitleStep.Ignore);

        try
        {
            var wireOverlay = new InputPlus.UI.Windows.GestureOverlayWindow();
            /* ★ TD-08：ApplyPreviewStep 的参数从"一个窗口"改成了覆盖层宿主
             * （换色要落到所有屏、名字只落到点所在那台屏）。这里把它包成单屏 host，
             * 断言的东西一个字没变：颜色真的跟着识别结果跳。 */
            var wireHost = InputPlus.UI.Windows.GestureOverlayHost.ForTest(wireOverlay);
            var wireOpts = new GestureOptions { PathColorNormal = "#00000030", PathColorRecognized = "#FF0000FF" };
            wireOverlay.Begin(wireOpts);
            var wirePending = wireOverlay.TrailColorForTest;
            Check("预览换色：起手是灰（R=G=B）",
                wirePending.R == wirePending.G && wirePending.G == wirePending.B, wirePending.ToString());

            GestureService.ApplyPreviewStep(wireHost, GestureService.PreviewTitleStep.Show, "右", showName: true, 300, 300);
            var wireHit = wireOverlay.TrailColorForTest;
            Check("预览换色：认出来的那一刻换成正红（配置的「轨迹色」）",
                wireHit.R == 0xFF && wireHit.G == 0 && wireHit.B == 0, wireHit.ToString());
            CheckEqual("预览换色：名字也摆出来了", wireOverlay.LabelTextForTest, "右");

            GestureService.ApplyPreviewStep(wireHost, GestureService.PreviewTitleStep.RevertToPending, null, showName: true, 300, 300);
            var wireReverted = wireOverlay.TrailColorForTest;
            Check("预览换色：认出来又不像了，颜色跟着退回灰",
                wireReverted.R == wireReverted.G && wireReverted.G == wireReverted.B, wireReverted.ToString());

            /* 关掉「显示手势名称」只挡名字，不挡颜色 —— 旧版实现换色那一行在 if 外面。*/
            GestureService.ApplyPreviewStep(wireHost, GestureService.PreviewTitleStep.Show, "右", showName: false, 300, 300);
            var wireNoName = wireOverlay.TrailColorForTest;
            Check("预览换色：关掉名称不影响换色", wireNoName.R == 0xFF && wireNoName.G == 0, wireNoName.ToString());
            Check("预览换色：关掉名称时名称框不显示", !wireOverlay.LabelVisibleForTest);
            try { wireHost.Close(); } catch { }
        }
        catch (Exception ex)
        {
            Check("预览换色：覆盖层能跟着识别结果换色", false, ex.GetType().Name + ": " + ex.Message);
        }

        /* ---- 轨迹颜色必须以**配置**为准（T5）----
         *
         * 用户报的：设置里配了颜色，轨迹始终是出厂 19% 黑 #00000030。
         * 三个可疑点全部量一遍，别靠猜：
         *   ① 分键颜色 ButtonTrailColors 会不会把全局「轨迹色」遮蔽掉；
         *   ② 取色器把 alpha 钉死在旧值 —— 出厂 alpha 是 0x30，挑什么色都成"19% 的色"；
         *   ③ _opts 是不是陈旧快照（Begin 每次重新赋值，两处调用点传的都是
         *      `_host.Settings.GestureOptions` 这个活对象 → 不是快照，见 GestureService.cs:1343/1675）。
         * ②③ 是"配了色上不上屏"，① 是"谁赢"，三段分开断言，失败时能一眼看出是哪一环。
         *
         * ★ T6：这里改口径 —— 上屏的是 **PathColorRecognized（设置页「轨迹色」）**，
         * 不再是 PathColorNormal。以前这一段拿「未识别」色当"用户配的色"来验，
         * 恰好把"起手读的是未识别色"这个 bug 当成正确行为钉死了。 */
        Section("手势轨迹色 · 从配置到上屏（T5/T6）");

        /* ② 取色语义：取色框只决定色相，**轨迹色**一律不透明（浓淡交给「轨迹透明度」）。
         * 以前轨迹这条也走"把原 alpha 贴回去"，从出厂 0x30 出发挑正红得到 #FF000030 ——
         * 19% 的红，屏上就是一层淡到发灰的粉，而色块被 0x66 下限提亮了，两边对不上。
         * 现在轨迹走 `PickOpaqueRgba`，名称框 / 提示条仍走 `PickRgba`（保留 alpha）。 */
        string pickedRed = InputPlus.UI.ColorSwatch.ToOpaqueRgba(System.Windows.Media.Color.FromRgb(0xFF, 0, 0));
        CheckEqual("轨迹色：挑正红 → 存盘口径是不透明的红", pickedRed, "#FF0000FF");
        Check("轨迹色：不再继承出厂的 19% alpha（回归指向）",
            RgbaColorText.Parse(pickedRed, System.Windows.Media.Colors.Black).A == 0xFF,
            "A=0x" + RgbaColorText.Parse(pickedRed, System.Windows.Media.Colors.Black).A.ToString("X2"));

        /* ★ 2026-12-04（T5 复核）：`PickOpaqueRgba` 只管**轨迹色**。取色器是三个地方共用的，
         * 另外两处（手势名称框底色 / 提示条底色）**必须保留原 alpha** ——
         * 它们没有「不透明度」控件，alpha 是唯一的浓淡表达（出厂都是 #00000030）。
         * 这两条是护栏：以后谁再想把"一律不透明"写回公共路径，自检立刻红。 */
        var labelBefore = RgbaColorText.Parse(InputPlus.Core.Gestures.RgbaColorText.LabelColorNormal,
            System.Windows.Media.Colors.Black);
        string labelAfter = InputPlus.UI.ColorSwatch.ToKeepAlphaRgba(
            System.Windows.Media.Color.FromRgb(0xFF, 0, 0), labelBefore);
        CheckEqual("名称框底色：挑完保留原 0x30 的 alpha", labelAfter, "#FF000030");

        var toastBefore = RgbaColorText.Parse("#00000030", System.Windows.Media.Colors.Black);
        string toastAfter = InputPlus.UI.ColorSwatch.ToKeepAlphaRgba(
            System.Windows.Media.Color.FromRgb(0x12, 0x34, 0x56), toastBefore);
        CheckEqual("提示条底色：挑完保留原 alpha", toastAfter, "#12345630");

        if (!Core.AppPaths.DataDirIsRedirected)
        {
            /* 写设置要真落盘。数据目录没被重定向（用户拿真配置直接跑自检）时
             * 绝不能动手 —— 那会把用户的手势配色改掉。 */
            Skip("轨迹色存盘往返", "数据目录没有重定向（写下去会改坏用户配置），跳过");
        }
        else
        {
            string originalRecognized = "";
            try
            {
                /* 第 1 步：存盘往返（存盘丢 = 持久化 bug）。写的是「轨迹色」那一格 ——
                 * 它才是上屏的色源，写「未识别」色再断言它在屏上出现，等于自证错误。 */
                var s = SettingsStore.Load();
                originalRecognized = s.GestureOptions.PathColorRecognized;
                s.GestureOptions.PathColorRecognized = "#FF0000FF";
                Check("轨迹色存盘：Save 返回成功", SettingsStore.Save(s));
                var reloaded = SettingsStore.Load();
                CheckEqual("轨迹色存盘：重新读回来仍是 #FF0000FF",
                    reloaded.GestureOptions.PathColorRecognized, "#FF0000FF");

                /* 第 2 步：渲染（存盘对但画不对 = 渲染 bug）。两步分开报，才能定位。 */
                var trailOverlay = new InputPlus.UI.Windows.GestureOverlayWindow();
                trailOverlay.Begin(reloaded.GestureOptions, "right");
                /* v1.7.112：起手铺的是灰（旧版实现 PathColorNormal），配置色要等认出来。
                 * 这里必须显式走一步 MarkRecognized，否则量到的是灰。 */
                trailOverlay.MarkRecognized();
                var drawn = trailOverlay.TrailColorForTest;
                Check("轨迹色渲染：认出来之后主线 RGB = 配置的正红",
                    drawn.R == 0xFF && drawn.G == 0 && drawn.B == 0, drawn.ToString());
                Check("轨迹色渲染：主线不透明度 = 配置 alpha × 轨迹透明度（100% → 255）",
                    drawn.A == 0xFF, "A=0x" + drawn.A.ToString("X2"));
                try { trailOverlay.Close(); } catch { }

                /* 第 3 步：分键颜色与全局色的遮蔽关系（先往同一份夹具里塞灰）。 */
                reloaded.GestureOptions.ButtonTrailColors["right"] = "#808080";
                var buttonOverlay = new InputPlus.UI.Windows.GestureOverlayWindow();
                buttonOverlay.Begin(reloaded.GestureOptions, "right");
                buttonOverlay.MarkRecognized();
                var masked = buttonOverlay.TrailColorForTest;
                Check("轨迹色遮蔽：配了分键色时**分键色赢**（右=#808080）",
                    masked.R == 0x80 && masked.G == 0x80 && masked.B == 0x80, masked.ToString());
                buttonOverlay.Begin(reloaded.GestureOptions, "middle");
                buttonOverlay.MarkRecognized();
                var fallback = buttonOverlay.TrailColorForTest;
                Check("轨迹色遮蔽：没配的键回落到全局「轨迹色」（正红，不是分键的灰）",
                    fallback.R == 0xFF && fallback.G == 0 && fallback.B == 0, fallback.ToString());
                try { buttonOverlay.Close(); } catch { }
            }
            catch (Exception ex)
            {
                Check("轨迹色：整条链路能跑通", false, ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                /* 把配置改回去：本用例写过盘，后面的用例读的是同一份文件。 */
                try
                {
                    var restore = SettingsStore.Load();
                    restore.GestureOptions.PathColorRecognized = originalRecognized.Length > 0
                        ? originalRecognized : InputPlus.Core.Gestures.RgbaColorText.PathColorRecognized;
                    restore.GestureOptions.ButtonTrailColors.Remove("right");
                    SettingsStore.Save(restore);
                }
                catch (Exception ex) { InputPlus.Core.CoreLog.Swallow(ex, "轨迹色自检：还原配置"); }
            }
        }

        /* 看门狗只该收「漏收的残留」，不能顺手把还在排期里的名字/提示/红点一起清掉：
         * 以前它只问"有没有可见内容"，100ms 一刀，热角名字和「手势太频繁」提示
         * 实际只闪 0.1 秒，FadeOutExecuted 的淡出也基本被吃掉。 */
        Check("看门狗：排期没到就不动手", GestureService.OverlayHoldActive(1000, 1400));
        Check("看门狗：到点了照收", !GestureService.OverlayHoldActive(1500, 1400));
        Check("看门狗：没有排期（0）时立刻可收", !GestureService.OverlayHoldActive(1, 0));

        /* 收起覆盖层必须走"空帧后隐藏"：直接 Clear()+Hide() 会把上一笔的位图留在
         * 窗口表面上，下一次 Show() 先把它贴出来 —— 用户报的"上一笔闪一下"。
         * `--gesture-overlay-diag` 场景 ④ 实测：旧写法再显示后 1704 像素，新写法 0。 */
        Check("覆盖层提供「空帧后隐藏」入口",
            typeof(InputPlus.UI.Windows.GestureOverlayWindow).GetMethod("HideWhenBlank") != null);
        Check("覆盖层提供「作废待隐藏」入口",
            typeof(InputPlus.UI.Windows.GestureOverlayWindow).GetMethod("CancelPendingHide") != null);

        /* 命中的手势是"命令已经发出去了"，用户要的是动作，不是名字。
         *
         * 收尾时长**不再有任何"停留 X 毫秒"的常量** —— 完全由覆盖层的
         * FadeOutTiming 按旧版实现的两处决定（出厂 FadeOutExecuted=true）：
         *   · :519「识别即执行」→ 勾：停 100ms / 1ms；不勾：停 250ms / 250ms
         *   · :540「松手才执行」→ 勾：停 100ms / 1ms；不勾：停  50ms / 250ms
         *
         * ⚠ 旧版实现那两处**本身就是不对称的**（同一个开关，延迟写成 250 和 50）。
         * 这四条断言就是在钉"我们沿用了这份不对称"，谁要是"顺手统一"就会红。
         *
         * 以前这里钉过一个 GestureService.HitLabelLingerMs = 250，但那是个**死常量**：
         * SettleOverlay 走 HideOverlayFading()（内部只 HoldOverlay(600) 兜底），
         * 从头到尾没读过它。断言等于在给一个没人用的数字打包票，而真实行为
         * （100ms/1ms）反而没人测。 */
        var fadeExec = InputPlus.UI.Windows.GestureOverlayWindow.FadeOutTiming(true);
        CheckEqual("执行后淡出（立即执行）：停 100ms", fadeExec.DelayMs, 100);
        CheckEqual("执行后淡出（立即执行）：1ms 内消失（:519 的 E()?1）", fadeExec.DurationMs, 1);
        var fadeExecOnRelease = InputPlus.UI.Windows.GestureOverlayWindow.FadeOutTiming(true, immediate: false);
        CheckEqual("执行后淡出（松手执行）：停 100ms（:540 的 E()?100）", fadeExecOnRelease.DelayMs, 100);
        CheckEqual("执行后淡出（松手执行）：1ms 内消失（:540 的 E()?1）", fadeExecOnRelease.DurationMs, 1);

        var fadeSlowImmediate = InputPlus.UI.Windows.GestureOverlayWindow.FadeOutTiming(false, immediate: true);
        CheckEqual("关掉执行后淡出（立即执行）：停 250ms（:519 的 250）", fadeSlowImmediate.DelayMs, 250);
        CheckEqual("关掉执行后淡出（立即执行）：再花 250ms 淡完", fadeSlowImmediate.DurationMs, 250);

        var fadeSlowOnRelease = InputPlus.UI.Windows.GestureOverlayWindow.FadeOutTiming(false, immediate: false);
        CheckEqual("关掉执行后淡出（松手执行）：停 50ms（540 的 50，旧版实现就是不对称）",
            fadeSlowOnRelease.DelayMs, 50);
        CheckEqual("关掉执行后淡出（松手执行）：再花 250ms 淡完", fadeSlowOnRelease.DurationMs, 250);

        try
        {
            var fadeOverlay = new InputPlus.UI.Windows.GestureOverlayWindow();
            CheckEqual("没有名称框时不用等，可以立刻清", fadeOverlay.FadeOutLabel(), 0);
            fadeOverlay.ShowLabel("右", 200, 200);
            CheckEqual("有名称框：按 FadeOutExecuted=true 排期（100+1，另加 30ms 余量）",
                fadeOverlay.FadeOutLabel(), 101 + 30);
            try { fadeOverlay.Close(); } catch { }
        }
        catch (Exception ex)
        {
            Check("覆盖层能排出名称框淡出", false, ex.GetType().Name + ": " + ex.Message);
        }

        /* ---- 轨迹几何：自适应抽稀（间距 6px、拐弯 ≥12° 才留）+ 三次贝塞尔链 ----
         * 旧的 20px 固定采样 + ≤128 点一轮切角已退役，改由 InputPlus.Gestures 的
         * GestureTrailBuilder 供数（观感差异登记在 PRODUCT-GAP-04）。
         * 这里钉「留点规则 / 清空 / 笔尖顶替 / 成链」四组可机检契约。 */
        var trail = new InputPlus.Gestures.GestureTrailBuilder();
        trail.Add(new InputPlus.Gestures.Vec2(0, 0));
        CheckEqual("轨迹第一个点一定收下", trail.Points.Count, 1);
        trail.Add(new InputPlus.Gestures.Vec2(5, 0));
        CheckEqual("离上一个点不到 6px、又不拐弯的点丢弃", trail.Points.Count, 1);
        trail.Add(new InputPlus.Gestures.Vec2(20, 0));
        CheckEqual("走够 6px 的点收下", trail.Points.Count, 2);
        CheckEqual("收下的是采样点坐标", $"{(int)trail.Points[1].X},{(int)trail.Points[1].Y}", "20,0");
        CheckEqual("原始点数含被丢掉的那一个", trail.RawCount, 3);
        CheckEqual("两点成一段贝塞尔", trail.BuildBezier().Count, 1);
        CheckEqual("一个点成不了链（画不出东西）",
            new InputPlus.Gestures.GestureTrailBuilder().BuildBezier().Count, 0);

        trail.Reset();
        CheckEqual("清空后一个点都不剩（手势结束）", trail.Points.Count, 0);
        CheckEqual("清空后原始计数也归零", trail.RawCount, 0);

        // 拐弯保点：直走 5px 丢、直角拐 5px 留
        trail.Add(new InputPlus.Gestures.Vec2(0, 0));
        trail.Add(new InputPlus.Gestures.Vec2(20, 0));
        trail.Add(new InputPlus.Gestures.Vec2(25, 0));
        CheckEqual("直走 5px 的点丢弃", trail.Points.Count, 2);
        trail.Add(new InputPlus.Gestures.Vec2(20, 5));
        CheckEqual("拐 90° 的 5px 点收下", trail.Points.Count, 3);
        CheckEqual("三点成两段贝塞尔", trail.BuildBezier().Count, 2);

        /* 笔尖（Seal）：两次采样之间移动鼠标，线头也要跟着走 ——
         * 间距不够时顶掉最后一个点，而不是再添一个。 */
        var live = new InputPlus.Gestures.GestureTrailBuilder();
        live.Seal(new InputPlus.Gestures.Vec2(0, 0));
        live.Seal(new InputPlus.Gestures.Vec2(0, 30));
        live.Seal(new InputPlus.Gestures.Vec2(0, 33));
        CheckEqual("笔尖顶掉最后一个点、不多出点", live.Points.Count, 2);
        CheckEqual("笔尖就是光标坐标", $"{(int)live.Points[^1].X},{(int)live.Points[^1].Y}", "0,33");

        // 贝塞尔链采样回折线：首尾两点必须落在链的两端，直线链不跑偏
        var chain = live.BuildBezier();
        CheckEqual("两点成一段链", chain.Count, 1);
        var sampled = InputPlus.Gestures.TrailGeometry.SamplePolyline(chain, 8);
        Check("采样回折线至少两点", sampled.Count >= 2, $"{sampled.Count}");
        CheckEqual("采样回折线首点在起点", $"{(int)sampled[0].X},{(int)sampled[0].Y}", "0,0");
        CheckEqual("采样回折线尾点在终点", $"{(int)sampled[^1].X},{(int)sampled[^1].Y}", "0,33");
        var rawLine = new List<InputPlus.Gestures.Vec2>
        {
            new(0, 0), new(0, 30), new(0, 33),
        };
        double deviation = InputPlus.Gestures.TrailGeometry.MaxDeviation(rawLine, sampled);
        Check("直线链的采样不离线（≤ 0.5px）", deviation <= 0.5, deviation.ToString("0.000"));

        try { File.Delete(path); } catch { }
    }

    /// <summary>
    /// 自检：角落手势"每个角只留一个功能"。
    ///
    /// 现场（2026-11-29）：WG 导入留下 3 条 corner（到角上点一下），补导入又加了 hotcorner；
    /// 同一个角上悬停出一条、点一下又出一条，右下角只有 corner 所以"能触发但列表里看不见"。
    /// 这里钉住 13 号迁移：角上已有热角就保留；没有就把那条 corner 改成热角（动作不丢）；
    /// 同一个角上多余的 corner 删掉；合并完不再补种默认四角/贴边。
    /// </summary>
    private static void TestCornerSingleBinding()
    {
        Section("角落手势：每角只留一个");

        var s = new AppSettings();
        s.GestureOptions.BuiltinsVersion = 12;          // 让 13 号迁移跑起来
        s.Gestures.Add(new MouseGesture { Kind = "hotcorner", Corner = 1, Name = "通知", Action = "notify", Enabled = true });
        s.Gestures.Add(new MouseGesture { Kind = "corner", Corner = 1, Name = "切换 App", Action = "switchNextApp", Button = "right", Enabled = true });
        s.Gestures.Add(new MouseGesture { Kind = "corner", Corner = 4, Name = "显示桌面", Action = "showDesktop", Button = "right", Enabled = true });

        int before = s.Gestures.Count;
        bool changed = GestureDefaults.Ensure(s);
        var hot = s.Gestures.Where(g => g.Kind == "hotcorner").ToList();

        Check("角落：迁移确实动了设置", changed);
        Check("角落：一个角只有一条热角",
            hot.Count == hot.Select(g => g.Corner).Distinct().Count(),
            string.Join(",", hot.Select(g => g.Corner)));
        Check("角落：右下角从「点一下」变成「悬停」且保住显示桌面",
            hot.Any(g => g.Corner == 4 && g.Action == "showDesktop"));
        Check("角落：角上的 corner 全部并掉，不再有第二条触发路径",
            !s.Gestures.Any(g => g.Kind == "corner"));
        Check("角落：左上角还是「通知」，没被同一角的旧条目顶掉",
            hot.Count(g => g.Corner == 1) == 1 && hot.First(g => g.Corner == 1).Name == "通知");
        CheckEqual("角落：合并之后四角齐全（缺的角由默认值补上）", hot.Count, 4);

        /* ── 触发侧：边/角判定走 InputPlus.Gestures 的 CornerEdgeTracker（见 EdgeZone）。
         *    这里逐条钉住 ZoneContract 的 8 个数和每一次状态迁移 ——
         *    这些数字被随手改回去，就是用户抱怨的"沿边蹭一下连响 / 有时候不触发"。 */
        var zc = InputPlus.Gestures.ZoneContract.Default;
        CheckEqual("边角：进入距离 6px", EdgeZone.EnterPx, 6.0);
        CheckEqual("边角：契约进入距离 6px", zc.EnterPx, 6);
        CheckEqual("边角：离开一条边 16px", zc.EdgeExitPx, 16);
        CheckEqual("边角：离开一个角 20px", EdgeZone.LeaveCornerPx, 20.0);
        CheckEqual("边角：角迟滞 20px", zc.CornerExitPx, 20);
        CheckEqual("边角：近边屏蔽带 100px", zc.NearPx, 100);
        CheckEqual("边角：离角 60px 内松手仍算角", zc.CornerLeaveFirePx, 60);
        CheckEqual("边角：离角 100ms 内按下仍借这个角", zc.CornerBorrowMs, 100);
        CheckEqual("边角：沿边滑 20px 触发", zc.EdgeSlidePx, 20);
        CheckEqual("边角：沿边滑窗口 250ms", zc.EdgeSlideMs, 250);

        const double L = 0, T = 0, R = 1920, B = 1080;

        /* 上边缘正中间：进 6px 是"边"，走开 16px 就离开，来回 100 次都只算边。 */
        var track = new EdgeZone();
        Check("边角：离上边缘 7px 还不算贴边", !track.Update(L, T, R, B, 960, 7));
        CheckEqual("边角：离上边缘 7px 时状态为空", track.Current, 0);
        Check("边角：贴到上边缘 6px 进「上边」", track.Update(L, T, R, B, 960, 6));
        CheckEqual("边角：状态 = 上边缘掩码 1", track.Current, TriggerKeys.EdgeTop);
        Check("边角：在边带里挪动不算状态变化（不重复触发）", !track.Update(L, T, R, B, 1000, 5));
        Check("边角：走开 15px 还想赖在边上", !track.Update(L, T, R, B, 1000, 15));
        Check("边角：走开 17px 才算离开", track.Update(L, T, R, B, 1000, 17));
        CheckEqual("边角：离开后状态为空", track.Current, 0);

        /* 角：两个方向都进 6px 才成角；**任一方向**出 20px 就离开（单向迟滞）。 */
        track = new EdgeZone();
        Check("边角：左上角 6px 内进角", track.Update(L, T, R, B, 5, 5));
        CheckEqual("边角：状态 = 左上角掩码 9", track.Current, 9);
        CheckEqual("边角：掩码 9 就是角 1", EdgeZone.MaskCorner(9), 1);
        Check("边角：沿上边缘往右滑 200px 已经离开角（x 越过 20px）",
            track.Update(L, T, R, B, 200, 5));
        CheckEqual("边角：离角 200px 又不贴边，状态为空", track.Current, 0);

        /* 新追踪器没有"离角 100px 内不算边"的方块模型：离开角（任一方向 > 20px）
         * 的那一次采样只结算"离开角"，下一次采样按贴边（≤ 6px）进入边。 */
        track = new EdgeZone();
        track.Update(L, T, R, B, 2, 2);
        CheckEqual("边角：先从角里出发", track.Current, 9);
        track.Update(L, T, R, B, 50, 2);
        CheckEqual("边角：贴边但刚离开角（x 越过 20px）→ 这一次状态为空", track.Current, 0);
        track.Update(L, T, R, B, 500, 2);
        CheckEqual("边角：下一次采样还在边带里才算纯上边",
            track.Current, TriggerKeys.EdgeTop);
        /* 手搭在角上原地抖（全程都在角 20px 见方内）：**一次都不该再触发**。
         * 现场 14:07:13.495 / .888 / 14:07:14.262 那三条 390ms 间隔的连响，
         * 就是"沿边蹭 + 稍微抖回来"造成的 —— 这条用例把它钉死。 */
        track = new EdgeZone();
        track.Update(L, T, R, B, 2, 2);                  // 进左上角
        int fired = 0;
        int prev = track.Current;
        foreach (var (x, y) in new[] { (8.0, 8.0), (4.0, 12.0), (6.0, 3.0), (14.0, 16.0), (2.0, 2.0) })
        {
            track.Update(L, T, R, B, x, y);
            if (track.Current != prev && track.Current != 0) fired++;
            prev = track.Current;
        }
        CheckEqual("边角：手在角上原地抖（全程 < 20px）不再触发", fired, 0);
        CheckEqual("边角：抖完仍然停在角 1", EdgeZone.MaskCorner(track.Current), 1);

        /* 换区要**两次采样**：追踪器一次只做一件事 —— 先"离开当前区"，
         * 下一次采样才"进入新区"。真机上每次移动都会来一次采样，所以感觉不到；
         * 这里必须照这个顺序喂，别写成"一步到位"把语义改坏了。 */
        Check("边角：从左上角直接跳到右下角，这一次只是「离开角」",
            track.Update(L, T, R, B, 1919, 1080 - 3));
        CheckEqual("边角：离开后状态为空（还没进新角）", track.Current, 0);
        Check("边角：下一次采样才进右下角", track.Update(L, T, R, B, 1919, 1080 - 3));
        CheckEqual("边角：右下角掩码 6 就是角 4",
            EdgeZone.MaskCorner(track.Current), 4);
        CheckEqual("边角：下边缘掩码 4 就是「下」",
            EdgeZone.MaskEdge(TriggerKeys.EdgeBottom), 3);

        /* ── 角落/贴边几何：必须按「指针所在那台显示器」算，不是整个虚拟桌面 ──
         *
         * 双屏左右并排（左 0,0-1920,1080；右 1920,0-3840,1080）时，
         * 虚拟桌面的外接矩形只有一个"左上角"和一个"右下角" —— 用外接矩形判角，
         * 副屏的左上角 (1920,0) 既不在左边也不在右边，于是**不算角**：
         * 角落手势在副屏上完全不触发，而热角（一直按单屏算）却正常工作。
         *
         * 2026-12-15 之前 CornerAt/EdgeAt/NearestCorner 走的就是外接矩形。
         * 这三条断言单屏环境下永远绿，只有喂"副屏矩形"才会红 —— 所以把判定
         * 拆成纯函数（CornerIn/EdgeIn），在这里直接喂假显示器。
         */
        const double ML = 1920, MT = 0, MR = 3840, MB = 1080;   // 右边那台副屏
        CheckEqual("几何：副屏左上角算角 1（不能用虚拟桌面外接矩形判）",
            GestureService.CornerIn(ML, MT, MR, MB, 1925, 5, 20), 1);
        CheckEqual("几何：副屏左边缘算左边 4", GestureService.EdgeIn(ML, MT, MR, MB, 1925, 500, 20), 4);
        CheckEqual("几何：副屏右下角算角 4", GestureService.CornerIn(ML, MT, MR, MB, 3835, 1075, 20), 4);
        CheckEqual("几何：副屏正中不算角", GestureService.CornerIn(ML, MT, MR, MB, 2880, 540, 20), 0);
        CheckEqual("几何：副屏正中不算边", GestureService.EdgeIn(ML, MT, MR, MB, 2880, 540, 20), 0);
        /* 同一点在"左屏"里也必须是角 —— 说明判据只跟传入的矩形有关，
         * 不掺任何"全局第几块屏"的隐含状态。 */
        CheckEqual("几何：同一坐标在左屏里是右下角 4",
            GestureService.CornerIn(0, 0, 1920, 1080, 1915, 1075, 20), 4);
    }

    /// <summary>
    /// 自检：混合 DPI 下**每台显示器一个覆盖窗口**（TD-08）。
    ///
    /// 现场（用户）：笔记本 150% + 外接 100%，"手势拖影和鼠标不是一条线"。
    /// 根因：`app.manifest` 声明 PerMonitorV2（"窗口跟着它所在那台显示器缩放"），
    /// 而覆盖层**一个窗口铺满整个虚拟屏幕** —— 平台层面不存在"一个窗口两个 DPI"，
    /// 于是窗口只拿到其中一台屏的缩放比：另一台屏上轨迹粗细/圆角/光晕按错误的
    /// 比例画，落点圆环与指针还有系统性像素偏移。
    ///
    /// 修法：每台屏一个窗口（<see cref="InputPlus.UI.Windows.GestureOverlayHost"/>），
    /// 点按它落在哪台屏分派。这里钉三层：
    /// <list type="number">
    /// <item>**判据**：<c>PickMonitor</c> / <c>LocalizePoint</c> 在混合 DPI、
    ///       上下排列（原点为负）、虚拟桌面外、接缝这几种情况下的答案；</item>
    /// <item>**接线**：<c>AddPoint</c> 真的把点喂给了"点所在那台屏"的窗口 ——
    ///       上一轮的 P0 就是"判据对但没接线"，只断言纯函数不够；</item>
    /// <item>**跨屏那一笔**：两台窗口各画自己那半截（接缝处各补一个点），
    ///       而不是把整条轨迹灌进两个窗口（那会看到两条线）。</item>
    /// </list>
    /// </summary>
    private static void TestGestureOverlayPerMonitor()
    {
        Section("手势覆盖层：混合 DPI 每屏一个窗口");

        System.Windows.Rect R(double l, double t, double w, double h)
            => new System.Windows.Rect(l, t, w, h);

        /* 最常见的组合：左屏 1920×1080 @150%（笔记本），右屏 1920×1080 @100%（外接）。 */
        var left = R(0, 0, 1920, 1080);
        var right = R(1920, 0, 1920, 1080);
        var monitors = new[] { left, right };

        // ---- ① 判据：点在左屏 / 点在右屏 ----
        CheckEqual("混合 DPI：点在左屏 → 选中第 0 台",
            InputPlus.UI.Windows.GestureOverlayHost.PickMonitor(monitors, 100, 500), 0);
        CheckEqual("混合 DPI：点在右屏 → 选中第 1 台",
            InputPlus.UI.Windows.GestureOverlayHost.PickMonitor(monitors, 1925, 500), 1);

        var (lx, ly) = InputPlus.UI.Windows.GestureOverlayHost.LocalizePoint(left, 1.5, 100, 500);
        Check("混合 DPI：左屏（150%）的局部坐标按 1.5 折算",
            Math.Abs(lx - 100.0 / 1.5) < 1e-6 && Math.Abs(ly - 500.0 / 1.5) < 1e-6,
            $"{lx:0.###},{ly:0.###} 期望 {(100.0 / 1.5):0.###},{(500.0 / 1.5):0.###}");

        /* ★ 这条就是这次修复的核心：同一个物理点 (1925,500) 在右屏窗口里必须
         * 按**右屏自己的 1.0** 折算并且减掉右屏原点 1920 —— 除以 1.5 的话
         * 线会整段偏离指针（屏越大偏得越多），那正是用户看到的"拖影和鼠标不在一条线"。 */
        var (rx, ry) = InputPlus.UI.Windows.GestureOverlayHost.LocalizePoint(right, 1.0, 1925, 500);
        Check("混合 DPI：右屏（100%）的局部坐标 = 5,500（减掉右屏原点，不按 1.5 折算）",
            Math.Abs(rx - 5) < 1e-6 && Math.Abs(ry - 500) < 1e-6,
            $"{rx:0.###},{ry:0.###}");
        Check("混合 DPI：右屏的局部坐标不是「按 1.5 折算」的那个错值",
            Math.Abs(rx - (1925 - 1920) / 1.5) > 1e-3, $"{rx:0.###}");

        // ---- ② 接缝与虚拟桌面外：必须有明确答案，且不抛异常 ----
        CheckEqual("接缝：两块屏的交界 x=1920 归右边那台（半边开区间，只有一个答案）",
            InputPlus.UI.Windows.GestureOverlayHost.PickMonitor(monitors, 1920, 500), 1);
        CheckEqual("虚拟桌面外：右边沿之外（x=5000）→ -1",
            InputPlus.UI.Windows.GestureOverlayHost.PickMonitor(monitors, 5000, 500), -1);
        CheckEqual("虚拟桌面外：左边沿之外（x=-10）→ -1",
            InputPlus.UI.Windows.GestureOverlayHost.PickMonitor(monitors, -10, 500), -1);
        CheckEqual("虚拟桌面外：下边沿之外（y=2000）→ -1",
            InputPlus.UI.Windows.GestureOverlayHost.PickMonitor(monitors, 100, 2000), -1);
        CheckEqual("没有显示器（空表）→ -1",
            InputPlus.UI.Windows.GestureOverlayHost.PickMonitor(Array.Empty<System.Windows.Rect>(), 100, 500), -1);

        /* 显示器热插拔/分辨率切换的那一两拍里，系统可能报出宽或高为 0 的矩形。
         * 这种矩形不能参与分派：否则一个点在"宽 0"的屏上也会被认领，
         * 窗口却根本没有可画的面积（画面消失几帧）。 */
        CheckEqual("退化矩形（高 0）不参与分派 → 落进它的点没有归属（-1）",
            InputPlus.UI.Windows.GestureOverlayHost.PickMonitor(
                new[] { R(0, 0, 1920, 1080), R(1920, 0, 1920, 0) }, 1925, 500), -1);

        // ---- ③ 上下排列：副屏在上，原点 y 为负 ----
        /* 副屏是 1920×1080 整块屏，只是**挂在上面**，所以 Top = -1080、Bottom = 0。
         * 上下排列的接缝就是 y = 0（下屏 Top）；原点为负正是"别把虚拟屏原点当 0"的考点。 */
        var main = R(0, 0, 1920, 1080);
        var above = R(0, -1080, 1920, 1080);
        var stacked = new[] { main, above };
        CheckEqual("上下排列：点在副屏（原点 y=-1080）→ 选中第 1 台",
            InputPlus.UI.Windows.GestureOverlayHost.PickMonitor(stacked, 100, -100), 1);
        CheckEqual("上下排列：横缝 y=0 归下面那台（上屏 Bottom == 下屏 Top）",
            InputPlus.UI.Windows.GestureOverlayHost.PickMonitor(stacked, 100, 0), 0);

        var (ax, ay) = InputPlus.UI.Windows.GestureOverlayHost.LocalizePoint(above, 1.25, 100, -100);
        Check("上下排列：局部坐标先减掉负原点再按 1.25 折算（80,784）",
            Math.Abs(ax - 80) < 1e-6 && Math.Abs(ay - 784) < 1e-6,
            $"{ax:0.###},{ay:0.###} 期望 80,784");

        // ---- ④ 接线：AddPoint 真的按"点所在那台屏"分派 ----
        /* 纯函数对不等于接了线 —— 上一轮的 P0 就是栽在这里。这里用两块假表面
         * 建一个双屏 host，直接调 AddPoint 看它落进了哪一块。 */
        var leftSurface = new FakeOverlaySurface();
        var rightSurface = new FakeOverlaySurface();
        var host = InputPlus.UI.Windows.GestureOverlayHost.ForTest(
            new[] { (Bounds: left, Scale: 1.5), (Bounds: right, Scale: 1.0) },
            (bounds, _) => bounds.Left < 1 ? leftSurface : rightSurface);

        CheckEqual("接线：两台显示器 → 建两块表面", host.SurfaceCount, 2);

        host.AddPoint(100, 500);
        CheckEqual("接线：左屏的点只进左屏窗口", leftSurface.Points.Count, 1);
        CheckEqual("接线：右屏窗口一个点都没收到（不是两边都画）", rightSurface.Points.Count, 0);
        CheckEqual("接线：左屏收到的就是那个物理点",
            $"{(int)leftSurface.Points[0].X},{(int)leftSurface.Points[0].Y}", "100,500");

        host.AddPoint(200, 500);            // 左屏第二个点
        host.AddPoint(1925, 500);           // 划到右屏：接缝那一拍

        /* 接缝：右屏窗口先补上"左屏的最后一个点"，再收当前点 —— 那段跨缝的线
         * 才能在右屏窗口里画出来（窗口会裁掉画在自己外面的部分）。 */
        CheckEqual("跨屏：右屏窗口收了两个点（先补上一台屏的最后一个点，再收当前点）",
            rightSurface.Points.Count, 2);
        CheckEqual("跨屏：右屏窗口的起点是左屏最后一个点",
            $"{(int)rightSurface.Points[0].X},{(int)rightSurface.Points[0].Y}", "200,500");
        CheckEqual("跨屏：右屏窗口的终点就是刚划到的那一点",
            $"{(int)rightSurface.Points[^1].X},{(int)rightSurface.Points[^1].Y}", "1925,500");
        CheckEqual("跨屏：左屏窗口的线头顶到接缝（多收一个点）",
            $"{(int)leftSurface.Points[^1].X},{(int)leftSurface.Points[^1].Y}", "1925,500");
        CheckEqual("跨屏：左屏窗口的采样点没被整条重灌（3 个点，不是右屏的全部）",
            leftSurface.Points.Count, 3);

        // ---- ⑤ 名称框只出现在点所在那台屏 ----
        /* 先让左屏也拿到一个名字，这样下面那条"另一台屏不显示"才是真的断言，
         * 而不是"启动时本来就空"。 */
        host.ShowLabel("左", 100, 500);
        CheckEqual("名称框：先摆到点所在那台屏（左）", leftSurface.LabelText, "左");

        host.ShowLabel("右", 1925, 500);
        CheckEqual("名称框：摆到点所在那台屏的窗口里", rightSurface.LabelText, "右");
        CheckEqual("名称框：另一台屏不显示（一块屏上不该出现两个名字）", leftSurface.LabelText, null);

        try { host.Close(); } catch { }
    }

    /// <summary>
    /// 2026-12-17：用户报「提示手势太频繁 / 轨迹不流畅 / 划完到触发间隔久」的回归钉子。
    /// <list type="number">
    /// <item>频率护栏阈值 60 次/10s（不再是 20），点击 59 不算、60 才算；</item>
    /// <item>覆盖层成批喂点：批内不重建几何、批尾只重建一次，批外单点仍是同步语义；</item>
    /// <item>host 成批喂点逐点分派与接缝规则与单点 AddPoint 完全一致。</item>
    /// </list>
    /// </summary>
    private static void TestGestureSmoothnessGuard()
    {
        Section("手势：频率护栏与覆盖层合并重绘");

        Check("频率护栏：窗口内 59 次还没到上限", !GestureService.BurstLimitReached(59));
        Check("频率护栏：第 60 次才触发上限", GestureService.BurstLimitReached(60));
        Check("频率护栏：超过 60 也只算触发", GestureService.BurstLimitReached(61));

        InputPlus.UI.Windows.GestureOverlayWindow? overlay = null;
        try
        {
            overlay = new InputPlus.UI.Windows.GestureOverlayWindow();
            overlay.Begin(new GestureOptions());
            var trail = overlay.FindName("Trail") as System.Windows.Shapes.Path;
            int before = overlay.RepaintCountForTest;

            overlay.BeginBatch();
            overlay.AddPoint(0, 0);
            overlay.AddPoint(30, 0);
            overlay.AddPoint(60, 0);
            overlay.AddPoint(90, 0);
            CheckEqual("成批喂点：批内不重建几何", overlay.RepaintCountForTest, before);
            Check("成批喂点：批内同步看几何还是空的（等批尾一次画）", trail?.Data == null);

            overlay.EndBatch();
            CheckEqual("成批喂点：批尾整批只重建一次几何", overlay.RepaintCountForTest, before + 1);
            Check("成批喂点：批尾几何同步就位（不依赖下一帧）", trail?.Data != null);

            overlay.EndBatch();
            CheckEqual("成批喂点：多余的收批不重复重建", overlay.RepaintCountForTest, before + 1);

            overlay.AddPoint(120, 0);
            CheckEqual("单点 AddPoint：批外仍同步重建一次", overlay.RepaintCountForTest, before + 2);
        }
        catch (Exception ex)
        {
            Check("覆盖层合并重绘能走通", false, ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            try { overlay?.Close(); } catch { }
        }

        var left = new System.Windows.Rect(0, 0, 1920, 1080);
        var right = new System.Windows.Rect(1920, 0, 1920, 1080);
        var leftSurface = new FakeOverlaySurface();
        var rightSurface = new FakeOverlaySurface();
        var monitorList = new List<(System.Windows.Rect Bounds, double Scale)>
        {
            (left, 1.5), (right, 1.0),
        };
        var host = InputPlus.UI.Windows.GestureOverlayHost.ForTest(
            monitorList,
            (bounds, _) => bounds.Left < 1 ? leftSurface : rightSurface);
        try
        {
            host.Begin(new GestureOptions());
            leftSurface.Points.Clear();
            rightSurface.Points.Clear();

            host.AddPoints(new[]
            {
                new GestureMath.Pt(100, 500),
                new GestureMath.Pt(200, 500),
                new GestureMath.Pt(1925, 500),
            });

            CheckEqual("成批喂点：左屏共收 3 个点（2 个自己的 + 跨屏顶缝 1 个）",
                leftSurface.Points.Count, 3);
            CheckEqual("成批喂点：左屏线头顶到接缝",
                $"{(int)leftSurface.Points[^1].X},{(int)leftSurface.Points[^1].Y}", "1925,500");
            CheckEqual("成批喂点：右屏收 2 个点（上一台屏最后点 + 当前点）",
                rightSurface.Points.Count, 2);
            CheckEqual("成批喂点：右屏起点是左屏最后一个点",
                $"{(int)rightSurface.Points[0].X},{(int)rightSurface.Points[0].Y}", "200,500");
            CheckEqual("成批喂点：右屏终点是当前点",
                $"{(int)rightSurface.Points[^1].X},{(int)rightSurface.Points[^1].Y}", "1925,500");

            leftSurface.Points.Clear();
            rightSurface.Points.Clear();
            host.AddPoints(Array.Empty<GestureMath.Pt>());
            Check("成批喂点：空批什么都不喂",
                leftSurface.Points.Count == 0 && rightSurface.Points.Count == 0);
        }
        finally
        {
            try { host.Close(); } catch { }
        }
    }

    /// <summary>
    /// 2026-12-17：用户报「轨迹锯齿特别严重」的回归钉子。
    /// 2px 采样 + ±3px 手抖时，旧轨迹构建器每个采样点都满足"转角 ≥ 12°"，
    /// 200 多个噪声点全收成顶点，贝塞尔又逐点穿过，屏幕上就是锯齿。
    /// </summary>
    private static void TestGestureTrailSmooth()
    {
        Section("手势：轨迹平滑（锯齿修复）");

        var trail = new InputPlus.Gestures.GestureTrailBuilder();
        var rnd = new Random(4217);
        for (int i = 0; i <= 120; i++)
        {
            trail.Seal(new InputPlus.Gestures.Vec2(
                (rnd.NextDouble() - 0.5) * 6, i * 2 + (rnd.NextDouble() - 0.5) * 6));
        }
        for (int i = 1; i <= 120; i++)
        {
            trail.Seal(new InputPlus.Gestures.Vec2(
                i * 2 + (rnd.NextDouble() - 0.5) * 6, 240 + (rnd.NextDouble() - 0.5) * 6));
        }

        var poly = InputPlus.Gestures.TrailGeometry.SamplePolyline(trail.BuildBezier(), 4);
        double length = 0, turnSum = 0, maxTurn = 0, prevAngle = double.NaN;
        for (int i = 1; i < poly.Count; i++)
        {
            double dx = poly[i].X - poly[i - 1].X, dy = poly[i].Y - poly[i - 1].Y;
            double seg = Math.Sqrt(dx * dx + dy * dy);
            if (seg < 1e-9) continue;
            length += seg;
            double angle = Math.Atan2(dy, dx);
            if (!double.IsNaN(prevAngle))
            {
                double d = Math.Abs(angle - prevAngle);
                if (d > Math.PI) d = 2 * Math.PI - d;
                d = d * 180.0 / Math.PI;
                turnSum += d;
                if (d > maxTurn) maxTurn = d;
            }
            prevAngle = angle;
        }
        Log.AppendLine($"  [数值] 抖动轨迹：顶点={trail.Points.Count} 长度={length:0} 总转角={turnSum:0}° 最大转角={maxTurn:0}°");
        Check("抖动 2px 采样：顶点数不再每个采样点一个", trail.Points.Count <= 120, trail.Points.Count.ToString());
        Check("抖动轨迹平滑：总转角被压到 1200° 以内", turnSum < 1200, turnSum.ToString("0"));
        Check("抖动轨迹平滑：长度贴近真实路径（480px ±60）",
            length > 420 && length < 540, length.ToString("0.0"));
        Check("抖动轨迹平滑：单步最大转角 ≤ 45°", maxTurn <= 45, maxTurn.ToString("0.0"));

        /* 干净的大圆弧顶点很稀（约 30px 一个）：不能被当手抖低通抹小。 */
        var circle = new InputPlus.Gestures.GestureTrailBuilder();
        for (int i = 0; i <= 250; i++)
        {
            double a = 2 * Math.PI * i / 250;
            circle.Seal(new InputPlus.Gestures.Vec2(80 * Math.Cos(a), 80 * Math.Sin(a)));
        }
        var circlePoly = InputPlus.Gestures.TrailGeometry.SamplePolyline(circle.BuildBezier(), 4);
        double radiusSum = 0;
        int radiusCount = 0;
        foreach (var p in circlePoly)
        {
            radiusSum += Math.Sqrt(p.X * p.X + p.Y * p.Y);
            radiusCount++;
        }
        double meanRadius = radiusCount == 0 ? 0 : radiusSum / radiusCount;
        Log.AppendLine($"  [数值] 干净圆弧：顶点={circle.Points.Count} 平均半径={meanRadius:0.00}px（应为 80）");
        Check("干净大圆弧不被平滑抹小（平均半径 80±1px）",
            Math.Abs(meanRadius - 80.0) <= 1.0, meanRadius.ToString("0.00"));
    }

    /// <summary>
    /// 自检用的假表面：只记"收到了哪些点 / 被要求显示什么"，一个 WPF 对象都不建。
    /// 有了它，<c>GestureOverlayHost</c> 的分派逻辑能在**不需要真实显示器**的前提下被钉住。
    /// </summary>
    private sealed class FakeOverlaySurface : InputPlus.UI.Windows.IOverlaySurface
    {
        internal readonly List<(double X, double Y)> Points = new();
        internal string? LabelText;

        public bool IsVisible { get; private set; }

        public bool IsLabelVisible => LabelText != null;

        public void Begin(GestureOptions opts, string? button = null)
        {
            Points.Clear();
            LabelText = null;
            IsVisible = false;
        }

        public void AddPoint(double px, double py) => Points.Add((px, py));

        public void ShowPassive() => IsVisible = true;

        public void MarkRecognized() { }

        public void MarkUnrecognized() { }

        public void HideLabelOnly() => LabelText = null;

        public void ShowLabel(string text, double px, double py, bool keepTrail = false, bool executed = false)
            => LabelText = text;

        public void ShowUnrecognized(double px, double py, string? text = null)
            => LabelText = text ?? "未识别";

        public void ShowTimeoutDot(double px, double py) { }

        public int FadeOutLabel(bool immediate = false) => 0;

        public void ClearTrail() => Points.Clear();

        public void Clear()
        {
            Points.Clear();
            LabelText = null;
            IsVisible = false;
        }

        public void HideWhenBlank() => IsVisible = false;

        public void CancelPendingHide() { }

        public void Close() => IsVisible = false;
    }
}
