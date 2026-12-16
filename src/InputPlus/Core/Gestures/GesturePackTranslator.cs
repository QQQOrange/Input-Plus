using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using InputPlus.Core.Scripting;
using InputPlus.Core.Settings;
using InputPlus.Gestures;

namespace InputPlus.Core.Gestures;

/// <summary>
/// 把外部鼠标手势配置（gestures.json / 备份包）翻译成本软件的手势。
///
/// 文件解析交给 <see cref="GestureImportFormat"/>（只读、不写设置）；
/// 这里只负责宿主侧的"读文件 → 按作用域落库 → 翻译动作 → 签名去重"。
/// 翻译是"尽力而为"：按键、启动程序、打开网址、窗口控制都能一一对上；
/// 脚本动作没有对应物，只能跳过并在结果里计数，绝不硬塞一条看起来像、
/// 按下去却是错的手势。每条导入的手势都带 <see cref="MouseGesture.FromWGestures"/>，
/// 重复导入时按签名去重。
/// </summary>
public static class GesturePackTranslator
{
    /// <summary>读一个 gestures.json，把能翻译的手势追加到 settings.Gestures。</summary>
    public static (int Imported, int Skipped) ImportFile(string path, AppSettings settings)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("配置路径为空", nameof(path));
        if (settings == null) throw new ArgumentNullException(nameof(settings));

        string text = File.ReadAllText(path, Encoding.UTF8);   // 自动识别 BOM
        GestureFileKind kind = GestureImportFormat.Detect(text);
        if (kind == GestureFileKind.BuiltinPack)
        {
            BuiltinGesturePack pack = GestureImportFormat.ParseBuiltinPack(text)
                ?? throw new InvalidDataException("手势包格式无法解析");
            return ImportBuiltinPack(pack, settings);
        }

        GestureConfigDocument doc = GestureImportFormat.ParseUserConfig(text)
            ?? throw new InvalidDataException("手势配置格式无法解析");
        return Translate(doc, text, settings);
    }

    // ───────────────────────── 内置包 ─────────────────────────

    private static (int Imported, int Skipped) ImportBuiltinPack(BuiltinGesturePack pack, AppSettings settings)
    {
        settings.Gestures ??= new List<MouseGesture>();
        var seen = new HashSet<string>(
            settings.Gestures.Where(g => g.FromWGestures).Select(Signature),
            StringComparer.Ordinal);

        var fresh = new List<MouseGesture>();
        foreach (BuiltinGestureEntry entry in pack.Gestures)
        {
            if (string.IsNullOrWhiteSpace(entry.Name) || string.IsNullOrWhiteSpace(entry.Action)) continue;

            var g = new MouseGesture
            {
                Id = string.IsNullOrWhiteSpace(entry.Id) ? MouseGesture.NewId() : entry.Id,
                Name = entry.Name,
                Kind = string.IsNullOrWhiteSpace(entry.Kind) ? "stroke" : entry.Kind,
                Button = entry.Button,
                Chord = entry.Chord,
                Wheel = entry.Wheel,
                Corner = entry.Corner,
                Edge = entry.Edge,
                Action = entry.Action,
                Arg = entry.Arg,
                AppPath = entry.AppPath,
                Enabled = entry.Enabled,
                Immediate = entry.Immediate,
                HideLabel = entry.HideLabel,
                Note = entry.Note,
                FromWGestures = true,
            };

            if (entry.Path.Count >= 2)
            {
                var pts = new List<GestureMath.Pt>(entry.Path.Count);
                foreach (Vec2 v in entry.Path)
                    pts.Add(new GestureMath.Pt(v.X * GestureMath.Size, v.Y * GestureMath.Size));
                g.Path = GestureMath.ToFlat(GestureMath.Normalize(pts));
            }
            if (!string.IsNullOrEmpty(entry.Pattern)) g.Pattern = entry.Pattern;
            if (string.IsNullOrEmpty(g.Pattern) && g.Kind == "stroke" && g.HasPath && !g.IsWildcard)
                g.EnsurePattern();

            if (!seen.Add(Signature(g))) continue;
            fresh.Add(g);
        }

        settings.Gestures.AddRange(fresh);
        return (fresh.Count, pack.Skipped);
    }

    // ───────────────────────── 用户配置 ─────────────────────────

    private static (int Imported, int Skipped) Translate(GestureConfigDocument doc, string text, AppSettings settings)
    {
        settings.Gestures ??= new List<MouseGesture>();
        var seen = new HashSet<string>(
            settings.Gestures.Where(g => g.FromWGestures).Select(Signature),
            StringComparer.Ordinal);

        var fresh = new List<MouseGesture>();
        int skipped = doc.SkippedIntents;

        /* Applications 这一遍先把 Id → exe 全路径收下来：Groups 只存 Children（一串 Guid），
         * 没有这张表就还原不出成员。 */
        var appPaths = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (GestureScopeRecord scope in doc.Scopes)
        {
            if (scope.Kind != GestureScopeKind.Application) continue;
            string appPath = scope.Path;
            string appId = scope.Id;
            if (appId.Length > 0 && appPath.Trim().Length > 0)
            {
                string key = IdKey(appId);
                if (key.Length > 0) appPaths[key] = appPath.Trim();
            }
        }

        /* 菜单命令的嵌套条目（Commands）在只读解析里只留计数，这里拿原文补出来；
         * 按作用域与意图名对应回原 JSON 的命令对象。 */
        var rawScopes = new List<JsonElement>();
        using (JsonDocument raw = JsonDocument.Parse(text))
        {
            CollectRawScopes(raw.RootElement, rawScopes);
        }

        for (int i = 0; i < doc.Scopes.Count; i++)
        {
            GestureScopeRecord scope = doc.Scopes[i];
            var menus = i < rawScopes.Count ? BuildMenuQueue(rawScopes[i]) : null;

            switch (scope.Kind)
            {
                case GestureScopeKind.General:
                    ReadIntents(scope, "", settings, fresh, seen, ref skipped, menus);
                    break;

                case GestureScopeKind.Application:
                    ReadIntents(scope, scope.Path, settings, fresh, seen, ref skipped, menus);
                    break;

                case GestureScopeKind.Group:
                {
                    string groupScope = GestureIdentity.GroupId(scope.Id);
                    if (groupScope.Length == 0)
                    {
                        skipped += scope.Intents.Count;
                        break;
                    }

                    var members = new List<string>();
                    var memberSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (string child in scope.Children)
                    {
                        string key = IdKey(child);
                        if (key.Length == 0) continue;
                        // 查不到的 Id = 已被删掉的 App，丢掉就好。
                        if (!appPaths.TryGetValue(key, out string? member)) continue;
                        if (memberSet.Add(member)) members.Add(member);
                    }

                    if (members.Count == 0)
                    {
                        skipped += scope.Intents.Count;
                        break;
                    }

                    EnsureGroupTarget(settings, groupScope, scope.Name, members);
                    ReadIntents(scope, groupScope, settings, fresh, seen, ref skipped, menus);
                    break;
                }

                case GestureScopeKind.Special:
                {
                    string? specialId = SpecialTargetId(scope.Id);
                    if (specialId == null)
                    {
                        // 认不出的特殊目标：绝不能退回全局导，整块跳过并计数。
                        skipped += scope.Intents.Count;
                        break;
                    }
                    ReadIntents(scope, specialId, settings, fresh, seen, ref skipped, menus);
                    break;
                }
            }
        }

        settings.Gestures.AddRange(fresh);
        return (fresh.Count, skipped);
    }

    private static void ReadIntents(
        GestureScopeRecord scope, string appPath, AppSettings settings, List<MouseGesture> fresh,
        HashSet<string> seen, ref int skipped, Dictionary<string, Queue<JsonElement>>? menus)
    {
        foreach (GestureIntentRecord intent in scope.Intents)
        {
            JsonElement? menuCommand = null;
            if (intent.Command is { Type: "Menu" }
                && menus != null
                && menus.TryGetValue(intent.Name ?? "", out Queue<JsonElement>? queue)
                && queue.Count > 0)
            {
                menuCommand = queue.Dequeue();
            }

            MouseGesture? gesture = Parse(intent, appPath, settings, menuCommand);
            if (gesture == null)
            {
                skipped++;
                continue;
            }

            string sig = Signature(gesture);
            if (!seen.Add(sig)) continue;        // 同一份配置里重复的条目，或之前已经导入过
            fresh.Add(gesture);
        }
    }

    /// <summary>原 JSON 里的作用域顺序必须与 <see cref="GestureImportFormat"/> 的解析顺序一致。</summary>
    private static void CollectRawScopes(JsonElement root, List<JsonElement> scopes)
    {
        if (root.ValueKind != JsonValueKind.Object) return;

        if (root.TryGetProperty("General", out JsonElement general) && general.ValueKind == JsonValueKind.Object)
            scopes.Add(general.Clone());

        if (root.TryGetProperty("Apps", out JsonElement apps) && apps.ValueKind == JsonValueKind.Array)
            foreach (JsonElement app in apps.EnumerateArray())
                if (app.ValueKind == JsonValueKind.Object) scopes.Add(app.Clone());

        if (root.TryGetProperty("Groups", out JsonElement groups) && groups.ValueKind == JsonValueKind.Array)
            foreach (JsonElement group in groups.EnumerateArray())
                if (group.ValueKind == JsonValueKind.Object) scopes.Add(group.Clone());

        if (root.TryGetProperty("Specials", out JsonElement specials) && specials.ValueKind == JsonValueKind.Array)
            foreach (JsonElement special in specials.EnumerateArray())
                if (special.ValueKind == JsonValueKind.Object) scopes.Add(special.Clone());
    }

    /// <summary>一个作用域里所有 Menu 命令，按意图名排队（同名多条按原顺序取）。</summary>
    private static Dictionary<string, Queue<JsonElement>>? BuildMenuQueue(JsonElement scope)
    {
        if (scope.ValueKind != JsonValueKind.Object
            || !scope.TryGetProperty("Intents", out JsonElement intents)
            || intents.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var map = new Dictionary<string, Queue<JsonElement>>(StringComparer.Ordinal);
        foreach (JsonElement intent in intents.EnumerateArray())
        {
            if (intent.ValueKind != JsonValueKind.Object) continue;
            if (!intent.TryGetProperty("Command", out JsonElement command)
                || command.ValueKind != JsonValueKind.Object) continue;
            if (Str(command, "$type") != "Menu") continue;

            string name = Str(intent, "Name");
            if (!map.TryGetValue(name, out Queue<JsonElement>? queue))
                map[name] = queue = new Queue<JsonElement>();
            queue.Enqueue(command);
        }
        return map;
    }

    // ───────────────────────── 解析 ─────────────────────────

    /// <summary>
    /// 一个 WG2 特殊目标 → 我们的作用域标识；认不出返回 null。
    /// 按子串认而不是全等：配置里带上程序集前缀也不会整层丢光。
    /// </summary>
    private static string? SpecialTargetId(string type)
    {
        if (string.IsNullOrEmpty(type)) return null;
        if (type.Contains("Desktop", StringComparison.OrdinalIgnoreCase)) return GestureTarget.DesktopId;
        if (type.Contains("Taskbar", StringComparison.OrdinalIgnoreCase)) return GestureTarget.TaskbarId;
        return null;
    }

    /// <summary>Guid 归一化后的查表键：同一 Guid 的带花括号/无连字符写法能对上。</summary>
    private static string IdKey(string raw)
    {
        string text = (raw ?? "").Trim();
        if (text.Length == 0) return "";
        return Guid.TryParse(text, out Guid guid)
            ? guid.ToString("D")
            : text.ToLowerInvariant();
    }

    /// <summary>
    /// 把一个分组落成运行期的目标：
    ///   ① 幂等：同一个 group:&lt;guid&gt; 只该有一条目标；
    ///   ② 不冲掉用户的改动：已存在时只补缺失的成员。
    /// </summary>
    private static void EnsureGroupTarget(AppSettings settings, string scope, string name, List<string> members)
    {
        settings.GestureOptions ??= new GestureOptions();
        List<GestureTarget> targets = settings.GestureOptions.Targets2();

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

    /// <summary>一条 WG2 intent → 一条手势；翻译不了返回 null。</summary>
    private static MouseGesture? Parse(
        GestureIntentRecord intent, string appPath, AppSettings settings, JsonElement? menuCommand)
    {
        string name = intent.Name;
        if (string.IsNullOrWhiteSpace(name)) name = "WG 手势";

        string? button = null;                   // left/right/middle/x1/x2
        string? chord = null;                    // 第二颗鼠标键：按住 button 再点它
        int wheel = 0;                           // -1 上、+1 下
        int corner = 0;
        int edge = 0;
        List<GestureMath.Pt>? path = null;

        foreach (GestureStepRecord step in intent.Steps)
        {
            switch (step.Kind)
            {
                case "KeyDown":
                {
                    string key = step.Key ?? "";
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
                }

                case "Stroke":
                {
                    if (step.Path.Count >= 2)
                    {
                        var pts = new List<GestureMath.Pt>(step.Path.Count);
                        foreach (Vec2 v in step.Path) pts.Add(new GestureMath.Pt(v.X, v.Y));
                        path = pts;
                    }
                    break;
                }

                case "MoveToEdgeCorner":
                    (corner, edge) = ParseEdgeCorner(step.EdgeMask);
                    break;
            }
        }

        if (intent.Command == null) return null;

        (string action, string arg, string note) = TranslateCommand(intent.Command, settings, name, menuCommand);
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
            /* 「贴边/贴角 + 滚轮」= 贴边滚轮（edgewheel）；其余 = 按住某颗键 + 滚轮。 */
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
             * 边（没有角）上的纯悬停没有对应物，跳过。 */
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

            /* 「先甩到边/角，再画这一笔」：把那一"甩"落成起手约束。
             * 只在真的写过 MoveToEdgeCorner 时才写，普通手势保持 0（随便在哪画都算）。 */
            if (corner != 0) g.StartCorner = corner;
            else if (edge != 0) g.StartEdge = edge;

            g.Path = GestureMath.ToFlat(GestureMath.Normalize(path));
            if (g.Path.Count < 4) return null;      // 起止点重合，画不出一条线

            /* 方向串按原始像素算：归一化后再算会让"斜着一小段"被放大成整段。 */
            g.Pattern = GesturePattern.FromPoints(
                path, GesturePattern.DefaultActivation,
                GesturePattern.DefaultTurnTolerance, GesturePattern.DefaultMaxTurn);
        }
        else if (button != null)
        {
            /* 只写了键、没有笔画的条目 = 零笔画触发：
             *   · 贴边 + 按中键；
             *   · 右键按住 + 点一下左键；
             * 落成 Kind="tap"（位置约束放 Edge/Corner，第二颗键放 Chord）。
             * ⚠ 纯单击（没有位置、也没有第二颗键）还是不导。 */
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

        /* ExecuteOnRecognize = 认出来就执行，不等松手。只对笔画有意义。 */
        if (g.Kind == "stroke" && intent.ExecuteOnRecognize)
        {
            g.Immediate = true;
            g.Note = Join(g.Note, "原手势是认出来就执行（不等松手）");
        }

        return g;
    }

    /// <summary>
    /// WG2 的 <c>MoveToEdgeCorner</c> → (角落编号, 边缘编号)。
    /// <c>EdgeCorner.Value</c> 是位掩码：1=左、2=上、4=右、8=下；
    /// 两条边相加就是一个角（3=左上、6=右上、9=左下、12=右下）。
    /// </summary>
    private static (int Corner, int Edge) ParseEdgeCorner(int mask) => mask switch
    {
        /* 角：Corner 1=左上 2=右上 3=左下 4=右下 */
        3 => (1, 0),
        6 => (2, 0),
        9 => (3, 0),
        12 => (4, 0),
        /* 边：Edge 1=上 2=右 3=下 4=左 */
        1 => (0, 4),
        2 => (0, 1),
        4 => (0, 2),
        8 => (0, 3),
        _ => (0, 0),
    };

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
        GestureCommandRecord cmd, AppSettings settings, string gestureName, JsonElement? menuCommand)
    {
        switch (cmd.Type)
        {
            case "SendKeys":
                return TranslateSendKeys(Field(cmd, "Keys"));

            case "RunApp":
            {
                string path = Field(cmd, "Path").Trim();
                string extra = Field(cmd, "Cmd").Trim();
                if (path.Length == 0 && extra.Length > 0) return ("runProgram", extra, "");
                if (path.Length == 0) return ("", "", "");
                string arg = extra.Length > 0 ? $"\"{path}\" {extra}" : path;
                return ("runProgram", arg, "");
            }

            case "WebSearch":
            {
                string url = Field(cmd, "Engine").Trim();
                if (url.Length == 0) return ("", "", "");
                // {WG_SELECTED_TEXT} 在本软件里没有对应物，留空比乱填一段文字诚实。
                bool hadSelection = url.Contains("{WG_SELECTED_TEXT}", StringComparison.OrdinalIgnoreCase);
                url = url.Replace("{WG_SELECTED_TEXT}", "", StringComparison.OrdinalIgnoreCase);
                return ("webPage", url, hadSelection ? "原动作会带上选中的文字搜索，这里只打开网址" : "");
            }

            case "Cmd":
            {
                string code = Field(cmd, "Code").Trim();
                if (code.Length == 0) return ("", "", "");
                return ("runProgram", "cmd.exe /c " + code, "原来是无窗口执行的命令，现在会闪一下命令行窗口");
            }

            case "WindowControl":
                return Field(cmd, "Command") switch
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
                string code = Field(cmd, "Code");
                if (code.Contains("ShowSettings", StringComparison.OrdinalIgnoreCase))
                    return ("openSettings", "", "原动作是 WGestures 脚本，已改为打开设置页");
                return ("", "", "");
            }

            case "Menu":
                return menuCommand is { } raw ? ImportMenu(raw, settings, gestureName) : ("", "", "");

            default:
                return ("", "", "");
        }
    }

    private static string Field(GestureCommandRecord cmd, string name)
        => cmd.Fields != null && cmd.Fields.TryGetValue(name, out string? value) ? value ?? "" : "";

    /// <summary>把原 JSON 里的一个命令对象转成只读记录（与 <see cref="GestureImportFormat"/> 同口径）。</summary>
    private static GestureCommandRecord ToRecord(JsonElement command)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (JsonProperty property in command.EnumerateObject())
        {
            switch (property.Value.ValueKind)
            {
                case JsonValueKind.String:
                    fields[property.Name] = property.Value.GetString() ?? "";
                    break;
                case JsonValueKind.Number:
                case JsonValueKind.True:
                case JsonValueKind.False:
                    fields[property.Name] = property.Value.GetRawText();
                    break;
            }
        }
        return new GestureCommandRecord(Str(command, "$type"), fields, 0);
    }

    /// <summary>
    /// WG2 的 <c>MenuCommand</c> → 手势菜单 + <c>menu:&lt;id&gt;</c> 动作。
    /// 只取第一层，嵌套的子菜单不展开并把丢了几项写进备注；菜单真的建进
    /// <see cref="AppSettings.GestureMenus"/>，并按内容指纹幂等（重复导入复用）。
    /// </summary>
    private static (string Action, string Arg, string Note) ImportMenu(
        JsonElement cmd, AppSettings settings, string gestureName)
    {
        settings.GestureMenus ??= new List<GestureMenuDef>();

        var items = new List<GestureMenuItem>();
        int nested = 0, dropped = 0, overflow = 0;

        if (cmd.TryGetProperty("Commands", out JsonElement commands) && commands.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement entry in commands.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object
                    || !entry.TryGetProperty("Command", out JsonElement sub))
                {
                    dropped++;                              // 没有 Command 的项 = 空壳，点了也没动作
                    continue;
                }

                if (Str(sub, "$type") == "Menu")
                {
                    nested++;                               // 嵌套的子菜单不展开
                    continue;
                }

                (string action, string arg, string itemNote) =
                    TranslateCommand(ToRecord(sub), settings, gestureName, null);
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

        /* 一项都翻不出来就别建空菜单：整条不导，计进跳过数。 */
        if (items.Count == 0) return ("", "", "");

        /* 列数：源里是裸数字，越界一律夹回 1..8。 */
        int columns = cmd.TryGetProperty("Columns", out JsonElement colEl)
                      && colEl.ValueKind == JsonValueKind.Number
                      && colEl.TryGetInt32(out int rawColumns)
            ? GestureMenuDef.ClampColumns(rawColumns)
            : GestureMenuDef.MinColumns;

        /* 菜单名取手势名（MenuCommand 自己没有标题字段）。 */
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
        GestureMenuDef? existing = settings.GestureMenus.FirstOrDefault(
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

        if (nested > 0) note = Join(note, $"{nested} 项是 WGestures 的子菜单，没有导入");
        if (dropped > 0) note = Join(note, $"{dropped} 项动作这里没有对应物，没有导入");
        if (overflow > 0) note = Join(note, $"超过 {GestureMenuDef.MaxItems} 项的部分没有导入");

        return ("menu:" + def.Id, "", note);
    }

    /// <summary>一份菜单的内容指纹：名字 + 列数 + 每项（标题/动作/参数），不含 Id。</summary>
    private static string MenuSignature(GestureMenuDef menu)
    {
        var items = menu.Items ?? new List<GestureMenuItem>();
        return string.Join('|',
            menu.Name ?? "",
            menu.Columns,
            string.Join(';', items.Select(i => (i?.Title ?? "") + "=" + (i?.Action ?? "") + " " + (i?.Arg ?? ""))));
    }

    /// <summary>给新导入的菜单取一个本机不撞车的 Id。</summary>
    private static string NewMenuId(AppSettings settings)
    {
        for (int attempt = 0; attempt < 8; attempt++)
        {
            string id = Guid.NewGuid().ToString("N")[..8];
            if (!settings.GestureMenus.Any(m => m != null && string.Equals(m.Id, id, StringComparison.Ordinal)))
                return id;
        }

        // 连撞 8 次只可能是手改出来的脏数据，退到 32 位全 Id。
        return Guid.NewGuid().ToString("N");
    }

    /// <summary>
    /// SendKeys 的按键串写法（<c>^v</c>、<c>%{F4}</c>、<c>{LCtrl}(c)</c> 等）。
    /// 整条命令就是单个音量/媒体键时映射到专用动作；其余翻译成
    /// <c>customKey</c> 的组合键格式（<c>ctrl+v enter</c>）。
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
        return ("customKey", new InputPlus.Core.Actions.CustomKeySpec
        {
            Key = InputPlus.Core.Actions.CustomKeyRunner.Canonical(seq),
        }.ToArg(), "");
    }

    /// <summary>按键串 → <c>ctrl+shift+k space enter</c> 这种格式。</summary>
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

    /// <summary>按键串里的键名 → 本软件的键名；音量/媒体键用专用名字。</summary>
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
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? ""
            : "";
}
