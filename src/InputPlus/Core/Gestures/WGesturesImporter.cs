using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using InputPlus.Core.Scripting;
using InputPlus.Core.Settings;

namespace InputPlus.Core.Gestures;

/// <summary>
/// 把 WGestures 的 gestures.json 翻译成本软件的手势。
///
/// 翻译是"尽力而为"：WGestures 的动作类型里，按键、启动程序、打开网址、
/// 窗口控制都能一一对上；它自家的 Lua 脚本没有对应物，只能跳过并在
/// 结果里计数，绝不硬塞一条看起来像、按下去却是错的手势。
/// 每条导入的手势都带 <see cref="MouseGesture.FromWGestures"/>，
/// 列表里显示 WG 徽章，重复导入时按签名去重。
/// </summary>
public static class WGesturesImporter
{
    /// <summary>读一个 gestures.json，把能翻译的手势追加到 settings.Gestures。</summary>
    public static (int Imported, int Skipped) ImportFile(string path, AppSettings settings)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("配置路径为空", nameof(path));
        if (settings == null) throw new ArgumentNullException(nameof(settings));

        string text = File.ReadAllText(path, Encoding.UTF8);   // 自动识别 BOM
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;

        settings.Gestures ??= new List<MouseGesture>();
        var seen = new HashSet<string>(
            settings.Gestures.Where(g => g.FromWGestures).Select(Signature),
            StringComparer.Ordinal);

        var fresh = new List<MouseGesture>();
        int skipped = 0;

        if (root.TryGetProperty("General", out var general))
            ReadIntents(general, "", settings, fresh, seen, ref skipped);

        /* ★ v1.7.126：Apps 这一遍顺带把 **Id → exe 全路径** 收下来 ——
         * 下面的 Groups 只存 Children（一串 Guid），没有这张表就还原不出成员。
         * 别为了分组再读一遍 JSON：同一份文件读两遍，出错时两份现场还容易对不上。 */
        var appPaths = new Dictionary<string, string>(StringComparer.Ordinal);
        if (root.TryGetProperty("Apps", out var apps) && apps.ValueKind == JsonValueKind.Array)
        {
            foreach (var app in apps.EnumerateArray())
            {
                string appPath = Str(app, "Path");
                string appId = Str(app, "Id");
                if (appId.Length > 0 && appPath.Trim().Length > 0)
                {
                    string key = IdKey(appId);
                    if (key.Length > 0) appPaths[key] = appPath.Trim();
                }
                ReadIntents(app, appPath, settings, fresh, seen, ref skipped);
            }
        }

        /* ★ v1.7.126：Groups（分组层）—— WG2 设置根的第 2 个集合（`A/Q.cs:169-426`）。
         *
         * 分组的本意是「一组程序共用一套手势」，不是"给组另存一份手势"。WG2 把成员
         * 记成 `RxSet<Guid> Children`（只存 App/Special 的 Id，`A/R.cs:78-110`），
         * 于是这里必须先把 Children 还原成 exe 全路径，落成运行期认识的
         * `group:<guid>` 作用域 + 一条 `Members` 非空的 <see cref="GestureTarget"/>。
         *
         * 为什么 Members 为空就必须整块跳过（同 v1.7.125 处理认不出的特殊目标那条原则）：
         * 运行期 `GestureService.AppMatches` 的 `group:` 分支是
         * `if (group?.Members == null || group.Members.Count == 0) return false;` ——
         * 空目标在运行期**恒 false**，是一条永远不响的死条目。导进来只会让用户以为
         * "这组手势明明配了却不生效"，比明确告诉用户"这几条没导"难查得多。 */
        if (root.TryGetProperty("Groups", out var groups) && groups.ValueKind == JsonValueKind.Array)
        {
            foreach (var group in groups.EnumerateArray())
            {
                string scope = GestureIdentity.GroupId(Str(group, "Id"));
                if (scope.Length == 0)
                {
                    skipped += IntentCount(group);
                    continue;
                }

                var members = new List<string>();
                var memberSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (group.TryGetProperty("Children", out var children) && children.ValueKind == JsonValueKind.Array)
                {
                    foreach (var child in children.EnumerateArray())
                    {
                        if (child.ValueKind != JsonValueKind.String) continue;
                        string key = IdKey(child.GetString() ?? "");
                        if (key.Length == 0) continue;
                        // 查不到的 Id = 已经被删掉的 App（WG2 自己加载时也会清这种孤儿），丢掉就好。
                        if (!appPaths.TryGetValue(key, out string? member)) continue;
                        if (memberSet.Add(member)) members.Add(member);
                    }
                }

                if (members.Count == 0)
                {
                    skipped += IntentCount(group);
                    continue;
                }

                EnsureGroupTarget(settings, scope, Str(group, "Name"), members);
                ReadIntents(group, scope, settings, fresh, seen, ref skipped);
            }
        }

        /* ★ v1.7.125：特殊目标（桌面 / 任务栏）。
         *
         * WG2 的设置根是**四个**集合：General / Groups / Apps / **Specials**
         * （`A/Q.cs:190-231`，`Specials` 的元素类型是 `a.s`，Level 10000）。
         * 这里以前只读 General 和 Apps（v1.7.126 补上了 Groups，见上面那一大段），
         * 于是用户在 WG2 里配在桌面、任务栏上的手势
         * **导进来一条都没有** —— 而 v1.7.124 已经把运行期对齐到认 `special:*`，
         * 设置页那两栏也早就有（`GestureTarget.DesktopId/TaskbarId`）。
         * 结果是功能看着做了、实际永远空着：WG2 默认配置里本来就有一个桌面目标
         * （`docs/wg2-settings-spec.md:79`：`Specials 1 个（Desktop）`）。
         *
         * 作用域直接写 `special:*`，与运行期、界面、排序（`ScopeRank=3`）同一套标识。 */
        if (root.TryGetProperty("Specials", out var specials) && specials.ValueKind == JsonValueKind.Array)
        {
            foreach (var special in specials.EnumerateArray())
            {
                string? specialId = SpecialTargetId(special);
                if (specialId == null)
                {
                    /* 认不出的特殊目标：**绝不能退回全局导**。
                     * 那会把「只在桌面上生效」变成「在任何地方都生效」——
                     * 多了几条到处乱响的手势，比少几条难查得多。整块跳过并计数。 */
                    skipped += IntentCount(special);
                    continue;
                }
                ReadIntents(special, specialId, settings, fresh, seen, ref skipped);
            }
        }

        foreach (var g in fresh) settings.Gestures.Add(g);
        return (fresh.Count, skipped);
    }

    // ───────────────────────── 解析 ─────────────────────────

    private static void ReadIntents(
        JsonElement owner, string appPath, AppSettings settings, List<MouseGesture> fresh,
        HashSet<string> seen, ref int skipped)
    {
        if (!owner.TryGetProperty("Intents", out var intents) || intents.ValueKind != JsonValueKind.Array)
            return;

        foreach (var intent in intents.EnumerateArray())
        {
            var gesture = Parse(intent, appPath, settings);
            if (gesture == null) { skipped++; continue; }

            string sig = Signature(gesture);
            if (!seen.Add(sig)) continue;        // 同一份配置里重复的条目，或之前已经导入过
            fresh.Add(gesture);
        }
    }

    /// <summary>
    /// 一个 WG2 特殊目标 → 我们的作用域标识；认不出返回 null。
    ///
    /// 序列化类型 id 就是类名（`[SerializationTypeId("WinDesktopTarget", null)]`，
    /// 见 `YingDev.WGApp/WinDesktopTarget.cs:9` 与 `WinTaskbarTarget.cs:9`；
    /// WG2 用 Newtonsoft 的 `SerializationTypeIdRegistry` 把它绑成短名，`A/X.cs:199-207`）。
    /// 这里按**子串**认而不是全等：哪天配置里带上程序集前缀
    /// （`YingDev.WGApp.WinDesktopTarget, ...`）也不会整层丢光。
    /// </summary>
    private static string? SpecialTargetId(JsonElement special)
    {
        string type = Str(special, "$type");
        if (type.Length == 0) return null;
        if (type.Contains("Desktop", StringComparison.OrdinalIgnoreCase)) return GestureTarget.DesktopId;
        if (type.Contains("Taskbar", StringComparison.OrdinalIgnoreCase)) return GestureTarget.TaskbarId;
        return null;
    }

    /// <summary>一个目标下挂了几条手势 —— 整块跳过时用它把跳过数算准。</summary>
    private static int IntentCount(JsonElement owner)
        => owner.ValueKind == JsonValueKind.Object
           && owner.TryGetProperty("Intents", out var intents)
           && intents.ValueKind == JsonValueKind.Array
            ? intents.GetArrayLength()
            : 0;

    /// <summary>
    /// WG2 里一个 Guid（App 的 Id / Groups.Children 的一项）→ 查表用的键（v1.7.126）。
    ///
    /// 必须归一化：同一个 Guid 在 JSON 里可能是 `{6f1c…}`、`6f1c…` 或 `6f1c…`（无连字符），
    /// 原样当键会让 `Children` 明明指着某个 App 却"查不到"，那一组就白导了。
    /// 解析不了就退回去空白原文 —— 至少同一种写法两次导入能对上。
    /// 返回空串 = 这个值根本不成形，调用方丢掉它。
    /// </summary>
    private static string IdKey(string raw)
    {
        string text = (raw ?? "").Trim();
        if (text.Length == 0) return "";
        return Guid.TryParse(text, out Guid guid)
            ? guid.ToString("D")
            : text.ToLowerInvariant();
    }

    /// <summary>
    /// 把一个分组落成运行期的目标（v1.7.126）。
    ///
    /// 两条规矩写在前面：
    ///   ① **幂等**：同一个 `group:<guid>` 只该有一条 <see cref="GestureTarget"/>。
    ///      WG2 的备份可以连着导两次，第二次不能再长出一条来；
    ///   ② **不冲掉用户的改动**：已经存在这一条时只补缺失的成员 ——
    ///      名字是用户可能在设置页改过的东西，绝不能拿文件里的旧名字盖回去。
    /// </summary>
    private static void EnsureGroupTarget(AppSettings settings, string scope, string name, List<string> members)
    {
        settings.GestureOptions ??= new GestureOptions();
        var targets = settings.GestureOptions.Targets2();

        GestureTarget? target = targets.FirstOrDefault(t =>
            t != null && string.Equals(t.Id, scope, StringComparison.OrdinalIgnoreCase));
        if (target == null)
        {
            targets.Add(new GestureTarget
            {
                Id = scope,
                Name = string.IsNullOrWhiteSpace(name) ? "分组" : name.Trim(),
                Members = new List<string>(members),
            });
            return;
        }

        target.Members ??= new List<string>();
        var have = new HashSet<string>(target.Members, StringComparer.OrdinalIgnoreCase);
        foreach (string member in members)
        {
            if (have.Add(member)) target.Members.Add(member);
        }
    }

    /// <summary>一条 WGestures intent → 一条手势；翻译不了返回 null。</summary>
    private static MouseGesture? Parse(JsonElement intent, string appPath, AppSettings settings)
    {
        string name = Str(intent, "Name");
        if (string.IsNullOrWhiteSpace(name)) name = "WG 手势";

        string? button = null;                   // left/right/middle/x1/x2
        string? chord = null;                    // 第二颗鼠标键：按住 button 再点它
        int wheel = 0;                            // -1 上、+1 下
        int corner = 0;
        int edge = 0;
        List<GestureMath.Pt>? path = null;

        if (intent.TryGetProperty("Gesture", out var parts) && parts.ValueKind == JsonValueKind.Array)
        {
            foreach (var part in parts.EnumerateArray())
            {
                switch (Str(part, "$type"))
                {
                    case "KeyDown":
                        string key = Str(part, "Key");
                        if (key.StartsWith("MOUSE:", StringComparison.OrdinalIgnoreCase))
                        {
                            string b = MouseButton(key[6..]);
                            if (b.Length > 0)
                            {
                                if (button == null) button = b;
                                else if (chord == null && b != button) chord = b;
                            }
                        }
                        else if (key.StartsWith("VSCROLL:", StringComparison.OrdinalIgnoreCase))
                        {
                            if (int.TryParse(key[8..], out int delta))
                                wheel = delta > 0 ? -1 : 1;
                        }
                        break;

                    case "Stroke":
                        var pts = new List<GestureMath.Pt>();
                        if (part.TryGetProperty("P", out var raw) && raw.ValueKind == JsonValueKind.Array)
                        {
                            int x = 0; bool hasX = false;
                            foreach (var n in raw.EnumerateArray())
                            {
                                if (n.ValueKind != JsonValueKind.Number) continue;
                                if (!hasX) { x = n.GetInt32(); hasX = true; }
                                else { pts.Add(new GestureMath.Pt(x, n.GetInt32())); hasX = false; }
                            }
                        }
                        if (pts.Count >= 2) path = pts;
                        break;

                    case "MoveToEdgeCorner":
                        (corner, edge) = ParseEdgeCorner(part);
                        break;
                }
            }
        }

        if (!intent.TryGetProperty("Command", out var cmd)) return null;

        var (action, arg, note) = TranslateCommand(cmd, settings, name);
        if (string.IsNullOrEmpty(action)) return null;

        var g = new MouseGesture
        {
            Id = MouseGesture.NewId(),
            Name = name,
            Button = button ?? (wheel != 0 || (path == null && corner != 0) ? "" : GestureButtons.Right),
            Chord = chord ?? "",
            Action = action,
            Arg = arg,
            AppPath = appPath ?? "",
            FromWGestures = true,
            Note = note
        };

        if (wheel != 0)
        {
            /* 「贴边/贴角 + 滚轮」= Input Plus 的贴边滚轮（edgewheel）。
             *
             * 以前这里一律写 Kind="wheel"（按住某颗键 + 滚轮），而 button 是空的 ——
             * 那条手势的触发条件永远凑不齐，界面上的「音量- / 音量+」全是死条目。
             * 用户的原话就是"边缘手势（滚轮）没了"（2026-11-29）。 */
            g.Wheel = wheel;
            g.Corner = corner;
            if (button == null && (edge != 0 || corner != 0))
            {
                g.Kind = "edgewheel";
                /* 贴角滚轮只认一条边：按角落所在的上/下半屏取。 */
                g.Edge = edge != 0 ? edge : (corner is 1 or 2 ? 1 : 3);
                g.Note = Join(g.Note, edge != 0
                    ? "原触发位置：" + EdgeName(edge) + " + 滚轮"
                    : "原触发位置：屏幕角落 + 滚轮（按" + EdgeName(g.Edge) + "处理）");
            }
            else
            {
                g.Kind = "wheel";
                if (corner != 0) g.Note = Join(g.Note, "原触发位置：屏幕角落 + 滚轮");
            }
        }
        else if (path == null && button == null && corner != 0)
        {
            /* 只写了「移到边/角」、没有别的动作 = 悬停触发 → 热角。
             *
             * 以前映射成 corner（甩到角落**单击**）：语义完全不同 ——
             * 光把指针停在角落什么都不会发生，用户看到的就是"角落手势没了"。
             * 边（没有角）上的纯悬停在 Input Plus 里没有对应物，跳过。 */
            g.Kind = "hotcorner";
            g.Corner = corner;
            g.Button = "";
            g.Note = Join(g.Note, "原触发位置：悬停到" + CornerName(corner));
        }
        else if (corner != 0 && path == null)
        {
            g.Kind = "corner";
            g.Corner = corner;
        }
        else if (path != null)
        {
            g.Kind = "stroke";

            /* ★ v1.7.116：「先甩到边/角，再画这一笔」—— 把那一"甩"落成起手约束。
             *
             * WG2 的手势是**步序列**，`MoveToEdgeCorner + Stroke` 是两步：
             * 位置不对就不可比。以前这里只取后面那一笔，位置条件整个丢掉，于是：
             *   · 「休眠」（左边缘 + ↓→）退化成普通 ↓→，和「关闭」（↓→）
             *     形状一模一样 —— probe 实测两条距离 0.0000，各 1/3 的识别率；
             *   · 「任务管理器」（上边缘 + ↑↓↑↓）变成在任何地方画都触发。
             * 用户 2026-12-08 报的"角落/边缘手势要抬手才生效"就落在这一族上。
             *
             * 只在**真的写过** MoveToEdgeCorner 时才写：普通手势的这两个字段保持 0，
             * 也就是"随便在哪画都算"，一个都没被收紧。 */
            if (corner != 0) g.StartCorner = corner;
            else if (edge != 0) g.StartEdge = edge;

            g.Path = GestureMath.ToFlat(GestureMath.Normalize(path));
            if (g.Path.Count < 4) return null;      // 起止点重合，画不出一条线

            /* 方向串按原始像素算：WGestures 的笔是按屏幕坐标记的，
             * 归一化后再算会让"斜着一小段"被放大成整段，串就变了。 */
            g.Pattern = GesturePattern.FromPoints(
                path, GesturePattern.DefaultActivation,
                GesturePattern.DefaultTurnTolerance, GesturePattern.DefaultMaxTurn);
        }
        else if (button != null)
        {
            /* ★ v1.7.120：只写了键、没有笔画的条目 —— 以前这里 `return null` 丢掉，
             * 于是用户 WG2 里的「静音（贴边 + 中键）」「新建（右键 + 左键）」导进来
             * 是"死条目"甚至根本不存在。这两条恰恰是**零笔画**的触发方式：
             *   · 静音：指针贴边 + 按中键，不划；
             *   · 新建：右键按住 + 点一下左键，也不划。
             *
             * 现在落成 Kind="tap"（按键触发）：位置约束放 Edge/Corner，第二颗键放 Chord，
             * 运行时按"贴边/角落 + 按键"去匹配 —— 见 GestureService.TryTap / TryTapChord。
             *
             * ⚠ 但**纯单击**（没有位置、也没有第二颗键）还是不导：那正是 Input Plus
             * 自己「单击也触发」那套的分工，导成 Kind="tap" 既触发不了（试过：
             * 位置约束、第二颗键一个都没有，两条路都进不去），又会在手势表里留一条死条目。
             * v1.7.120 的自检盯这条（"纯单击配置不再导入"）。 */
            if (edge == 0 && corner == 0 && chord == null) return null;

            g.Kind = "tap";
            g.Edge = edge;
            g.Corner = corner;
            g.Note = Join(g.Note, edge != 0
                ? "原触发位置：" + EdgeName(edge) + " + " + ButtonName(button)
                : corner != 0
                    ? "原触发位置：" + CornerName(corner) + " + " + ButtonName(button)
                    : "原触发位置：" + ButtonName(button) + (chord == null ? "" : " + " + ButtonName(chord)));
        }
        else
        {
            return null;                            // 既没有键也没有笔画/角落/滚轮，无从还原
        }

        /* ★ v1.7.116：WG2 的 ExecuteOnRecognize = 认出来就执行，不等松手。
         *
         * 以前没搬，于是「任务管理器」（上边缘 + ↑↓↑↓）在 WG2 里画完就炸，
         * 在我们这边得抬手才执行 —— 用户 2026-12-08 说的"要抬手才生效"就是这个。
         * 只对笔画有意义：边角/滚轮手势本来就不用等松手。
         *
         * 代价要知道：Immediate 用的是更严的一档阈值（0.035 对 0.05），
         * 「两条都像」也不给结论（见 GestureEngine.Match）。所以只对
         * WG2 自己标了 ExecuteOnRecognize 的那几条开，不搞全局。 */
        if (g.Kind == "stroke"
            && intent.TryGetProperty("ExecuteOnRecognize", out var eor)
            && eor.ValueKind == JsonValueKind.True)
        {
            g.Immediate = true;
            g.Note = Join(g.Note, "原手势是认出来就执行（不等松手）");
        }

        return g;
    }

    /// <summary>
    /// WG2 的 <c>MoveToEdgeCorner</c> → (角落编号, 边缘编号)。
    ///
    /// <c>EdgeCorner.Value</c> 是**位掩码**：1=左、2=上、4=右、8=下；
    /// 两条边相加就是一个角（3=左上、6=右上、9=左下、12=右下）。
    /// 老代码把 1/2/4/8 当成"四个角"、3/6/9/12 当成"整条边"，正好反了 ——
    /// 于是「音量-（左边缘 + 滚轮）」被当成"左下角"，
    /// 而「显示桌面（右上角悬停）」因为 6 不在表里直接归零。
    /// </summary>
    private static (int Corner, int Edge) ParseEdgeCorner(JsonElement part)
    {
        if (!part.TryGetProperty("EdgeCorner", out var edge)) return (0, 0);
        if (!edge.TryGetProperty("Value", out var value) || value.ValueKind != JsonValueKind.Number) return (0, 0);

        return value.GetInt32() switch
        {
            /* 角：Input Plus 的 Corner 1=左上 2=右上 3=左下 4=右下 */
            3 => (1, 0),
            6 => (2, 0),
            9 => (3, 0),
            12 => (4, 0),
            /* 边：Input Plus 的 Edge 1=上 2=右 3=下 4=左 */
            1 => (0, 4),
            2 => (0, 1),
            4 => (0, 2),
            8 => (0, 3),
            _ => (0, 0),
        };
    }

    private static string CornerName(int corner) => corner switch
    {
        1 => "左上角",
        2 => "右上角",
        3 => "左下角",
        4 => "右下角",
        _ => "角落",
    };

    private static string EdgeName(int edge) => edge switch
    {
        1 => "上边缘",
        2 => "右边缘",
        3 => "下边缘",
        4 => "左边缘",
        _ => "屏幕边缘",
    };

    /// <summary>按键的中文名（只用于导入时写 Note，认不出来就原样回显）。</summary>
    private static string ButtonName(string button) => button switch
    {
        GestureButtons.Left => "左键",
        GestureButtons.Right => "右键",
        GestureButtons.Middle => "中键",
        GestureButtons.X1 => "侧键1",
        GestureButtons.X2 => "侧键2",
        _ => button,
    };

    private static string MouseButton(string code) => code switch
    {
        "0" => GestureButtons.Left,
        "1" => GestureButtons.Right,
        "2" => GestureButtons.Middle,
        "3" => GestureButtons.X1,
        "4" => GestureButtons.X2,
        _ => GestureButtons.Right
    };

    // ───────────────────────── 命令翻译 ─────────────────────────

    private static (string Action, string Arg, string Note) TranslateCommand(
        JsonElement cmd, AppSettings settings, string gestureName)
    {
        string type = Str(cmd, "$type");

        switch (type)
        {
            case "SendKeys":
                return TranslateSendKeys(Str(cmd, "Keys"));

            case "RunApp":
            {
                string path = Str(cmd, "Path").Trim();
                string extra = Str(cmd, "Cmd").Trim();
                if (path.Length == 0 && extra.Length > 0) return ("runProgram", extra, "");
                if (path.Length == 0) return ("", "", "");
                string arg = extra.Length > 0 ? $"\"{path}\" {extra}" : path;
                return ("runProgram", arg, "");
            }

            case "WebSearch":
            {
                string url = Str(cmd, "Engine").Trim();
                if (url.Length == 0) return ("", "", "");
                // {WG_SELECTED_TEXT} 在本软件里没有对应物，留空比乱填一段文字诚实。
                bool hadSelection = url.Contains("{WG_SELECTED_TEXT}", StringComparison.OrdinalIgnoreCase);
                url = url.Replace("{WG_SELECTED_TEXT}", "", StringComparison.OrdinalIgnoreCase);
                /* 写正式动作「直达网址」（webPage），不写隐藏的兼容动作 openUrl：
                 * 两者执行同一件事（都用默认浏览器打开网址），但只有 webPage
                 * 在界面上选得出来 —— 写 openUrl 会让这条手势在编辑时变成"旧功能"。 */
                return ("webPage", url, hadSelection ? "原动作会带上选中的文字搜索，这里只打开网址" : "");
            }

            case "Cmd":
            {
                string code = Str(cmd, "Code").Trim();
                if (code.Length == 0) return ("", "", "");
                return ("runProgram", "cmd.exe /c " + code, "原来是无窗口执行的命令，现在会闪一下命令行窗口");
            }

            case "WindowControl":
                return Str(cmd, "Command") switch
                {
                    "WINDOW_MINIMIZE" => ("winMinimize", "", ""),
                    "WINDOW_TOGGLE_MAXIMIZE" => ("winMaximize", "", ""),
                    "WINDOW_TOGGLE_TOPMOST" => ("winPin", "", ""),
                    "WINDOW_CLOSE" => ("winClose", "", ""),
                    "WINDOW_CENTER" => ("winCenter", "", ""),
                    _ => ("", "", "")
                };

            case "Script":
            {
                string code = Str(cmd, "Code");
                if (code.Contains("ShowSettings", StringComparison.OrdinalIgnoreCase))
                    return ("openSettings", "", "原动作是 WGestures 脚本，已改为打开设置页");
                return ("", "", "");
            }

            /* ★ v1.9.38：WG2 的「菜单」命令（`[SerializationTypeId("Menu")]`，
             * `YingDev.WGApp.Command/MenuCommand.cs:21`）。
             *
             * 以前这里没有分支 → 落到 default 返回空动作 → `Parse` 返回 null →
             * 这条手势被计进"跳过"里，用户在列表上**看不到它**，也没人告诉他为什么。
             * 而 `MenuCommand` 恰恰是 WG2 默认配置里就有的东西
             * （`full/Resources/gestures.json` 的 `General.Intents[3]`：两个脚本按钮），
             * 于是"从 WGestures 2 导入"对这几条挂菜单的手势 = **静默死条目**。
             *
             * 嵌套决策（题目要求写清理由）：**只取第一层，嵌套的子菜单不展开，
             * 把丢了几项写进备注**。三条理由，从参考实现到本项目依次收紧：
             *  1) 参考实现自己就没有二级：`MenuCommandWindow.xaml` 只有一个
             *     `<UniformGrid Name="items">`，点击即 `menuCommand.Execute(item)`，
             *     **没有任何下钻/子菜单 UI**。也就是说 WG2 里嵌套的 Menu 项
             *     在它自己的界面上就是点不到的死数据，我们没有可比着搬的语义。
             *  2) 本项目的 `GestureMenuItem.Children` 语义是"悬停展开的手写分组"，
             *     不是"菜单里再放一个菜单动作"。把 WG2 的嵌套 Menu 递归展开成
             *     `menu:<新id>` 子项，等于在菜单里再挂一个菜单弹窗 —— 套娃且没有出口。
             *  3) 递归展开会给"多个菜单互相引用"开一条自引用路径（A 的项指向 B、
             *     B 的项又指向 A），运行期 `RequestGestureMenu` 会一层层往上弹。
             *     宁可少导几条并说清楚，也不要埋一颗能卡住界面的雷。 */
            case "Menu":
                return ImportMenu(cmd, settings, gestureName);

            default:
                return ("", "", "");
        }
    }

    /// <summary>
    /// WG2 的 <c>MenuCommand</c> → 本软件的「手势菜单」+ <c>menu:&lt;id&gt;</c> 动作。
    ///
    /// 菜单是**真的建进 <see cref="AppSettings.GestureMenus"/>** 的，不是只给手势填个 id：
    /// 运行期 `ActionCatalog` 是照 `ctx.Settings().GestureMenus` 逐个注册 `menu:<id>`
    /// （`ActionCatalog.cs:972-983`），配置里没有这份菜单，那条手势就是个按了没反应的 id。
    ///
    /// 幂等：`ReadIntents` 的签名去重要在 `Parse` **之后**才生效（本文件 `:158-168`），
    /// 也就是重复导入同一份配置时 `Parse`（含本方法）会再跑一遍。若这里无条件 `Add`，
    /// 第二次导入会多出一份一模一样的菜单，而手势那边被去重掉 —— 结果是一堆没人引用的
    /// 孤儿菜单。所以先按内容指纹找一遍已存在的菜单，找到就复用它的 Id。
    /// （`ImportFile` 里所有"会抛异常"的步骤都在建菜单之前：读文件、`JsonDocument.Parse`。
    ///  所以中途失败不会留下"菜单建了、手势没进"的半截状态。）
    /// </summary>
    private static (string Action, string Arg, string Note) ImportMenu(
        JsonElement cmd, AppSettings settings, string gestureName)
    {
        settings.GestureMenus ??= new List<GestureMenuDef>();

        var items = new List<GestureMenuItem>();
        int nested = 0, dropped = 0, overflow = 0;

        if (cmd.TryGetProperty("Commands", out var commands) && commands.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in commands.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object
                    || !entry.TryGetProperty("Command", out var sub))
                {
                    dropped++;                              // 没有 Command 的项 = 空壳，点了也没动作
                    continue;
                }

                if (Str(sub, "$type") == "Menu")
                {
                    nested++;                               // 见 switch 里 `case "Menu":` 的三条理由
                    continue;
                }

                /* 子命令走**同一个**翻译表：WG2 的菜单项可以挂任意 ICommand
                 * （`MenuCommandItem.cs:9-11`），`SendKeys` / `RunApp` / `WebSearch` 之类
                 * 在这里和顶层是同一回事，另写一套解析只会让两边慢慢跑偏。 */
                var (action, arg, itemNote) = TranslateCommand(sub, settings, gestureName);
                if (string.IsNullOrEmpty(action)) { dropped++; continue; }

                if (items.Count >= GestureMenuDef.MaxItems) { overflow++; continue; }

                string title = Str(entry, "Name").Trim();
                items.Add(new GestureMenuItem
                {
                    Title = title.Length > 0 ? title : (items.Count + 1).ToString(CultureInfo.InvariantCulture),
                    Action = action,
                    Arg = arg,
                    Note = itemNote
                });
            }
        }

        /* 一项都翻不出来就别建空菜单：空菜单在菜单管理器里是一具空壳，
         * 手势那边也不该留一条"弹出来什么都没有"的条目 —— 整条不导，计进跳过数。 */
        if (items.Count == 0) return ("", "", "");

        /* 列数：WG2 是 `RxProp<int>`，JSON 里就是裸数字（`"Columns": 2`）；
         * 越界一律夹回 1..8（`MenuCommand.cs:50` 的 `Math.Clamp(columns, 1, 8)`）。 */
        int columns = cmd.TryGetProperty("Columns", out var colEl)
                      && colEl.ValueKind == JsonValueKind.Number
                      && colEl.TryGetInt32(out int rawColumns)
            ? GestureMenuDef.ClampColumns(rawColumns)
            : GestureMenuDef.MinColumns;

        /* 菜单名取手势名：`MenuCommand` 自己没有标题字段，参考实现也是拿 `intent.Name`
         * 当菜单标题（`MenuCommand.cs:98`：`Title = intent.Name;`）。 */
        string menuName = string.IsNullOrWhiteSpace(gestureName) ? "手势菜单" : gestureName.Trim();

        var def = new GestureMenuDef
        {
            Id = NewMenuId(settings),
            Name = menuName,
            Hint = "从 WGestures 2 导入",
            Columns = columns,
            Items = items
        };

        string signature = MenuSignature(def);
        var existing = settings.GestureMenus.FirstOrDefault(
            m => m != null && string.Equals(MenuSignature(m), signature, StringComparison.Ordinal));

        string note = $"已创建手势菜单「{menuName}」（{items.Count} 项）";
        if (existing != null)
        {
            def = existing;                                  // 重复导入：复用，不加第二份
            note = $"已复用同内容的手势菜单「{existing.DisplayName}」（{items.Count} 项）";
        }
        else
        {
            settings.GestureMenus.Add(def);
        }

        /* 丢东西必须说出来。导入报告本来就只有一个 (成功, 跳过) 计数（`ImportFile` 的返回值），
         * 逐项细节没有别的出口 —— 备注是手势列表里那行小字，用户真会看到。 */
        if (nested > 0) note = Join(note, $"{nested} 项是 WGestures 的子菜单，没有导入");
        if (dropped > 0) note = Join(note, $"{dropped} 项动作这里没有对应物，没有导入");
        if (overflow > 0) note = Join(note, $"超过 {GestureMenuDef.MaxItems} 项的部分没有导入");

        return ("menu:" + def.Id, "", note);
    }

    /// <summary>
    /// 一份菜单的"内容指纹"：名字 + 列数 + 每项（标题/动作/参数）。
    /// 只用来判"是不是同一份菜单"，**故意不含 Id** —— 含 Id 就永远比不中了。
    /// </summary>
    private static string MenuSignature(GestureMenuDef menu)
    {
        var items = menu.Items ?? new List<GestureMenuItem>();
        return string.Join('|',
            menu.Name ?? "",
            menu.Columns,
            string.Join(';', items.Select(i => (i?.Title ?? "") + "=" + (i?.Action ?? "") + " " + (i?.Arg ?? ""))));
    }

    /// <summary>
    /// 给新导入的菜单取一个在本机不撞车的 Id（<c>menu:&lt;id&gt;</c> 的后半截）。
    ///
    /// 来源就是 <see cref="GestureMenuDef"/> 的类默认值（8 位 GUID 前缀）。8 位十六进制撞车
    /// 概率 ~1/4e9，但 Id 是**用户能在设置文件里手改的明文**，脏数据里出现一批同 Id 是可能的；
    /// 撞上就换一个，**绝不覆盖已有菜单** —— 覆盖等于悄悄改掉别人绑好的手势。
    /// </summary>
    private static string NewMenuId(AppSettings settings)
    {
        for (int attempt = 0; attempt < 8; attempt++)
        {
            string id = Guid.NewGuid().ToString("N")[..8];
            if (!settings.GestureMenus.Any(m => m != null && string.Equals(m.Id, id, StringComparison.Ordinal)))
                return id;
        }

        // 连撞 8 次只可能是手改出来的脏数据，退到 32 位全 Id（Id 只要求本机唯一）。
        return Guid.NewGuid().ToString("N");
    }

    /// <summary>
    /// WGestures 的 SendKeys 是 AutoHotkey 语法（<c>^v</c>、<c>%{F4}</c>、
    /// <c>{LCtrl}(c)</c>、<c>{VOLUME_DOWN 2}</c>）。
    ///
    /// 只有整条命令就是单个音量/媒体键时，才映射到本软件的专用动作
    /// （这样音量条、Toast 和键盘快捷键完全一致）；其余一律翻译成
    /// <c>sendKeys</c> 的"空格分隔组合键"格式，例如 <c>ctrl+v enter</c>。
    /// </summary>
    private static (string Action, string Arg, string Note) TranslateSendKeys(string keys)
    {
        string raw = (keys ?? "").Trim();
        if (raw.Length == 0) return ("", "", "");

        string single = raw.ToUpperInvariant() switch
        {
            "{VOLUME_MUTE}" => "volumeMute",
            "{VOLUME_UP}" => "volumeUp",
            "{VOLUME_DOWN}" => "volumeDown",
            "{MEDIA_PLAY_PAUSE}" => "mediaPlayPause",
            "{MEDIA_NEXT}" => "mediaNext",
            "{MEDIA_PREV}" => "mediaPrev",
            _ => ""
        };
        if (single.Length > 0) return (single, "", "");

        string seq = ConvertKeys(raw);
        if (seq.Length == 0) return ("", "", "按键写法无法翻译");
        /* 5.13：sendKeys 已经并入 customKey（同一个动作、同一种参数），
         * 导入时直接给新形态，省得导入完再等迁移跑一遍。 */
        return ("customKey", new InputPlus.Core.Actions.CustomKeySpec
        {
            Key = InputPlus.Core.Actions.CustomKeyRunner.Canonical(seq),
        }.ToArg(), "");
    }

    /// <summary>AutoHotkey 的按键串 → <c>ctrl+shift+k space enter</c> 这种格式。</summary>
    internal static string ConvertKeys(string keys)
    {
        var tokens = new List<string>();
        var mods = new List<string>();                 // ctrl / shift / alt / win
        int i = 0;

        void Flush(string key, int times = 1)
        {
            if (key.Length == 0) return;
            string token = mods.Count > 0 ? string.Join('+', mods) + "+" + key : key;
            for (int n = 0; n < times && n < 8; n++) tokens.Add(token);
        }

        while (i < keys.Length)
        {
            char c = keys[i];

            if (c == '^') { AddMod(mods, "ctrl"); i++; continue; }
            if (c == '+') { AddMod(mods, "shift"); i++; continue; }
            if (c == '%') { AddMod(mods, "alt"); i++; continue; }
            if (c == '#') { AddMod(mods, "win"); i++; continue; }

            if (c == '{')
            {
                int end = keys.IndexOf('}', i + 1);
                if (end < 0) break;
                string inner = keys[(i + 1)..end].Trim();
                i = end + 1;

                string[] bits = inner.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                string name = bits.Length > 0 ? bits[0] : "";
                int times = bits.Length > 1 && int.TryParse(bits[1], out int n) ? n : 1;

                if (IsModifierName(name)) { AddMod(mods, ModifierOf(name)); continue; }

                string? key = MapKey(name);
                if (key != null) { Flush(key, times); mods.Clear(); }
                continue;
            }

            if (c == '(')
            {
                int end = keys.IndexOf(')', i + 1);
                string inner = end < 0 ? keys[(i + 1)..] : keys[(i + 1)..end];
                foreach (char ch in inner)
                {
                    string? key = MapChar(ch);
                    if (key != null) Flush(key);
                }
                mods.Clear();
                i = end < 0 ? keys.Length : end + 1;
                continue;
            }

            if (c == ' ') { i++; continue; }

            string? plain = MapChar(c);
            if (plain != null) { Flush(plain); mods.Clear(); }
            i++;
        }

        return string.Join(' ', tokens);
    }

    private static void AddMod(List<string> mods, string mod)
    {
        if (!mods.Contains(mod)) mods.Add(mod);
    }

    private static bool IsModifierName(string name) => name.ToUpperInvariant() switch
    {
        "LCTRL" or "RCTRL" or "CTRL" => true,
        "LSHIFT" or "RSHIFT" or "SHIFT" => true,
        "LALT" or "RALT" or "ALT" => true,
        "LWIN" or "RWIN" => true,
        _ => false
    };

    private static string ModifierOf(string name) => name.ToUpperInvariant() switch
    {
        "LCTRL" or "RCTRL" or "CTRL" => "ctrl",
        "LSHIFT" or "RSHIFT" or "SHIFT" => "shift",
        "LALT" or "RALT" or "ALT" => "alt",
        _ => "win"
    };

    /// <summary>AHK 键名 → 本软件的键名；音量/媒体键用专用名字（见 sendKeys 动作）。</summary>
    private static string? MapKey(string name) => name.ToUpperInvariant() switch
    {
        "ENTER" or "RETURN" => "enter",
        "TAB" => "tab",
        "SPACE" => "space",
        "ESC" or "ESCAPE" => "esc",
        "BACKSPACE" => "backspace",
        "DELETE" or "DEL" => "delete",
        "INSERT" or "INS" => "insert",
        "HOME" => "home",
        "END" => "end",
        "UP" => "up",
        "DOWN" => "down",
        "LEFT" => "left",
        "RIGHT" => "right",
        "PGUP" => "pageup",
        "PGDN" => "pagedown",
        "CAPSLOCK" => "capslock",
        "PRINTSCREEN" => "printscreen",
        "VOLUME_MUTE" => "volumemute",
        "VOLUME_UP" => "volumeup",
        "VOLUME_DOWN" => "volumedown",
        "MEDIA_PLAY_PAUSE" => "mediaplay",
        "MEDIA_NEXT" => "medianext",
        "MEDIA_PREV" => "mediaprev",
        "MEDIA_STOP" => "mediastop",
        _ when name.Length == 1 => MapChar(name[0]),
        _ when name.Length is 2 or 3 && (name[0] is 'F' or 'f') && int.TryParse(name[1..], out int fn) && fn is >= 1 and <= 24
            => "f" + fn,
        _ => null
    };

    private static string? MapChar(char c) => c switch
    {
        >= 'a' and <= 'z' => c.ToString(),
        >= 'A' and <= 'Z' => char.ToLowerInvariant(c).ToString(),
        >= '0' and <= '9' => c.ToString(),
        '/' => "slash",
        '.' => "dot",
        ',' => "comma",
        ';' => "semicolon",
        '\'' => "quote",
        '-' => "minus",
        '=' => "equal",
        '\\' => "backslash",
        '`' => "backquote",
        ' ' => "space",
        _ => null
    };

    private static string Signature(MouseGesture g) => string.Join('|',
        g.Name, g.Button, g.Kind, g.Wheel, g.Corner, g.AppPath, string.Join(',', g.Path));

    private static string Join(string a, string b)
        => string.IsNullOrWhiteSpace(a) ? b : string.IsNullOrWhiteSpace(b) ? a : a + "；" + b;

    private static string Str(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? ""
            : "";
}
