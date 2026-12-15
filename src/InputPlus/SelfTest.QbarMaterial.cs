using System.Reflection;
using System.Text.Json;
using InputPlus.Core.Settings;

namespace InputPlus;

/* 「面板材质」只剩「默认」一项的守卫（v1.9.49）。
 *
 * 用户原话："请修复 qbar 弹窗中默认选项逻辑的问题：不要再把'上一个版本选择的那一项'
 * 作为默认值。qbar 面板外观原本有两个选项：默认和液态磨砂，请删除液态磨砂选项，
 * 只保留设置里的'默认'这一项，并把该'默认'项设为面板默认使用的外观。请同时确保
 * 删除后，原有的外观选择逻辑不会继续引用液态磨砂，默认值在所有入口（首次打开、
 * 未设置过、设置项）都一致生效。"
 *
 * 落实成四组互不替代的证据：
 *
 *   A 组（反射，永远能跑）：设置页视图上有 `MaterialDefault` 这一个控件字段，而液态
 *      那套控件（MaterialLiquid / LiquidPanel / LiquidTunePanel / 四档 / 10 个滑杆 /
 *      3 个读数）和 13 个处理器/私有状态**一个都没有**；外观页其它控件必须都还在
 *      （防止删超了）。QbarWindow 的 `LiquidMaterial` 恒为 false（不再读设置）。
 *
 *   B 组（模型 + 真实加载路径）：`new QbarOptions()` 就是 "default"；旧配置里
 *      "liquid" / "LIQUID" / 空白 / null 走 SettingsStore.Normalize（Load 用的就是它）
 *      之后一律回到 "default"，而 Liquid* 那 15 个兼容字段一个不丢；Save 用的那条
 *      序列化通道吐出来的也只会是 "default"。QbarOptions 上不再有 IsLiquid 属性。
 *
 *   C 组（源码文本，仅开发产物可跑）：直接读设置页 XAML / 代码后置 / 设置模型 /
 *      设置存取 / AppHost / QbarWindow，钉死「只有默认这一项」「选择逻辑不再引用
 *      IsLiquid 与 "liquid" 判定」—— 反射证明不了 XAML 里有没有悄悄摆回第二个单选框。
 *
 * C 组为什么不判失败只 Skip：发布后的单文件 exe 旁边没有源码（本仓的源码级 grep
 * 门禁在 .github/workflows/build.yml 里，那是 CI 的事）。在开发产物
 * （src/InputPlus/bin/...）下从 AppContext.BaseDirectory 逐级向上找就一定能找到，
 * 见 FindRepoFile。
 */
public static partial class SelfTest
{
    /// <summary>「默认」这一项必须存在的控件字段（x:Name 生成的）。</summary>
    private const string MaterialDefaultField = "MaterialDefault";

    /// <summary>看到这些字段名就说明液态那套控件又回来了。</summary>
    private static readonly string[] LiquidControlFieldsGone =
    {
        "MaterialLiquid",
        "LiquidPanel", "LiquidTunePanel",
        "LiquidPresetThin", "LiquidPresetRegular", "LiquidPresetThick", "LiquidPresetCustom",
        "LiquidPresetNote",
        "LiquidOpacitySlider", "LiquidBlurSlider", "LiquidFrostSlider", "LiquidTintSlider",
        "LiquidRefractionSlider", "LiquidChromaSlider", "LiquidRimSlider", "LiquidAdaptSlider",
        "LiquidShadowSlider", "LiquidLensSlider",
        "LiquidOpacityValue", "LiquidBlurValue", "LiquidTintValue",
    };

    /// <summary>看到这些方法/属性名就说明液态的处理器或死代码还在（13 个，不恢复）。</summary>
    private static readonly string[] LiquidCodeMembersGone =
    {
        "OnMaterialChanged", "OnLiquidPresetChanged",
        "RefreshLiquidPanel", "RefreshLiquidTunePanel",
        "PushLiquidCustomToSliders", "IsLiquidSlider",
        "SelectLiquidPreset", "CurrentLiquidPresetKey",
        "UpdateLiquidPresetNote", "ApplyLiquidPreset", "UpdateLiquidLabels",
        "LiquidCustomActive", "_loadingLiquidPreset",
    };

    /// <summary>外观页里必须**留着**的控件（只删液态选项，不许连带删掉它们）。</summary>
    private static readonly string[] AppearanceControlFieldsKept =
    {
        "ColorSwatches",
        "ListCountSlider", "RecentCountSlider", "FontSizeSlider", "FontPreview",
        "ShowIconsBox", "ImeOnOpenBox", "ImeBackBox",
        "RecentCountValue", "PositionValue",
    };

    /// <summary>材质 / 液态的兼容字段（含 Material 本身）：15 个，一个都不许删。</summary>
    private static readonly string[] MaterialCompatFields =
    {
        "Material", "LiquidPreset", "LiquidCustomBase",
        "LiquidBlur", "LiquidTint", "LiquidRim", "LiquidFrost",
        "LiquidRefraction", "LiquidChroma", "LiquidOpacity",
        "LiquidSaturation", "LiquidBrightness", "LiquidAdapt",
        "LiquidShadow", "LiquidLens",
    };

    /// <summary>设置页 XAML 里必须有的字样（「面板材质」+ 只剩「默认」这一个按钮）。</summary>
    private static readonly string[] MaterialXamlRequired =
    {
        "面板材质", "x:Name=\"MaterialDefault\"", "Content=\"{loc:T '默认'}\"", "GroupName=\"QbarMaterial\"",
    };

    /// <summary>设置页 XAML 里不该再出现的字样（液态选项、容器、档位、滑杆、读数）。</summary>
    private static readonly string[] MaterialXamlForbidden =
    {
        "MaterialLiquid", "液态磨砂",
        "LiquidPanel", "LiquidTunePanel", "LiquidPreset", "LiquidPresetNote",
        "LiquidOpacitySlider", "LiquidBlurSlider", "LiquidFrostSlider", "LiquidTintSlider",
        "LiquidRefractionSlider", "LiquidChromaSlider", "LiquidRimSlider", "LiquidAdaptSlider",
        "LiquidShadowSlider", "LiquidLensSlider",
        "LiquidOpacityValue", "LiquidBlurValue", "LiquidTintValue",
    };

    /// <summary>设置页代码后置里必须有的字样（默认项 + 它的处理器 + 写回 default 的那一行）。</summary>
    private static readonly string[] MaterialCodeRequired =
    {
        "MaterialDefault",
        "OnMaterialDefaultChecked",
        "MaterialDefault.IsChecked = true",
        "Settings.Qbar.Material = QbarOptions.DefaultMaterial",
    };

    /// <summary>代码后置里不该再出现的控件名 / 处理器名 / 液态字样。</summary>
    private static readonly string[] MaterialCodeForbidden =
    {
        "MaterialLiquid", "液态磨砂", "IsLiquid",
        "LiquidPanel", "LiquidTunePanel",
        "LiquidPresetThin", "LiquidPresetRegular", "LiquidPresetThick", "LiquidPresetCustom",
        "LiquidPresetNote", "OnMaterialChanged", "OnLiquidPresetChanged",
        "RefreshLiquidPanel", "RefreshLiquidTunePanel", "PushLiquidCustomToSliders",
        "IsLiquidSlider", "SelectLiquidPreset", "CurrentLiquidPresetKey",
        "UpdateLiquidPresetNote", "ApplyLiquidPreset", "UpdateLiquidLabels",
        "LiquidCustomActive", "_loadingLiquidPreset",
    };

    private static void TestQbarMaterialSettingRemoved()
    {
        Section("面板材质：只剩「默认」一项（旧版本选过的材质不再沿用）");

        TestQbarMaterialControls();
        TestQbarMaterialDefaults();
        TestQbarMaterialNoLiquidReaders();
        TestQbarMaterialSourceText();
    }

    /// <summary>A-1：设置页上「默认」这一项在，液态那套控件/处理器一个都不在。</summary>
    private static void TestQbarMaterialControls()
    {
        const BindingFlags F = BindingFlags.Instance | BindingFlags.NonPublic
                             | BindingFlags.Public | BindingFlags.Static;
        Type view = typeof(UI.Views.QbarSettingsView);

        Check("面板材质：设置页恢复了「默认」这一项（MaterialDefault 字段在）",
            view.GetField(MaterialDefaultField, F) != null,
            "MaterialDefault 找不到 —— 「面板材质」那一项是不是又被整块删了？");

        var leftControls = new List<string>();
        foreach (string name in LiquidControlFieldsGone)
            if (view.GetField(name, F) != null) leftControls.Add(name);
        Check("面板材质：设置页没有液态控件字段（MaterialLiquid / LiquidPanel / 四档 / 10 滑杆 / 3 读数）",
            leftControls.Count == 0, string.Join(" / ", leftControls));

        var leftMembers = new List<string>();
        foreach (string name in LiquidCodeMembersGone)
        {
            if (view.GetMethod(name, F) != null
                || view.GetProperty(name, F) != null
                || view.GetField(name, F) != null)
                leftMembers.Add(name);
        }
        Check("面板材质：设置页没有液态的处理器与死代码（13 个成员都不恢复）",
            leftMembers.Count == 0, string.Join(" / ", leftMembers));

        /* 反向的一半：删液态选项不能把手上的其它外观设置一起删了。
         * （外面那个 `total` 只为了证明这段反射在本程序集上真的能看到 XAML 生成的字段 ——
         * 看不到的话，上面两条"字段全无"就会是永远绿的假阳性。） */
        var total = view.GetMember("ColorSwatches", BindingFlags.Instance | BindingFlags.NonPublic).Length;
        Check("面板材质：反射能看见 XAML 生成的字段（否则上面几条是假绿）", total > 0,
            "ColorSwatches 查不到 —— 字段是 internal 生成的？");

        var missingKept = new List<string>();
        foreach (string name in AppearanceControlFieldsKept)
            if (view.GetField(name, F) == null) missingKept.Add(name);
        Check("面板材质：外观页其它控件一个都没少", missingKept.Count == 0,
            string.Join(" / ", missingKept));
    }

    /// <summary>
    /// A-2：默认值在所有入口都一致 —— 没设置过（新建）、旧配置（真实加载/归一）、
    /// 落盘（Save 用的序列化通道）都是同一个「默认」外观。
    /// </summary>
    private static void TestQbarMaterialDefaults()
    {
        /* 入口一：没设置过 —— 新建对象就是「默认」。 */
        var fresh = new QbarOptions();
        CheckEqual("面板材质：没设置过时（new QbarOptions）材质就是 default",
            fresh.Material, QbarOptions.DefaultMaterial);

        /* 外观选择逻辑里不再有"是不是液态"这个属性：旧版本那个恒 false 的补丁已经删掉。 */
        Check("面板材质：QbarOptions 上不再有 IsLiquid 属性",
            typeof(QbarOptions).GetProperty("IsLiquid") == null,
            "IsLiquid 还在 —— 外观选择逻辑还在引用液态开关");

        /* 入口二：旧配置。这是「上一个版本选过的那一项」进入本版本的唯一真实通道，
         * 所以断言必须走 SettingsStore.Normalize（Load / TryLoadFile 都走它），
         * 而不是只测属性 setter 或者只钉常量。 */
        foreach (var (label, legacyValue) in new (string Label, string? Value)[]
                 {
                     ("liquid", "liquid"),
                     ("LIQUID", "LIQUID"),
                     ("空白串", "   "),
                     ("空串", ""),
                     ("null", null),
                 })
        {
            var s = DefaultSettings.Create();
            s.Qbar.Material = legacyValue!;
            SettingsStore.Normalize(s);
            CheckEqual($"面板材质：旧配置的「{label}」经加载归一后回到 default",
                s.Qbar.Material, QbarOptions.DefaultMaterial);
        }

        /* 老配置文件在磁盘上真的长这样：Material 写着 "liquid"。
         * 走「反序列化 → Normalize」（= Load 的主干）这条真实路径，再走 Save 用的那条
         * 序列化通道看落盘是不是 default。 */
        var seed = DefaultSettings.Create();
        seed.Qbar.LiquidPreset = "thick";
        seed.Qbar.LiquidTint = 63;
        string seedJson = JsonSerializer.Serialize(seed, SettingsStore.JsonOptions);
        string legacyJson = seedJson.Replace("\"Material\": \"default\"",
            "\"Material\": \"liquid\"", StringComparison.Ordinal);
        Check("面板材质：造出的老配置 JSON 确实写着 liquid（否则下面几条是空转）",
            legacyJson.Contains("\"Material\": \"liquid\"", StringComparison.Ordinal));

        var back = JsonSerializer.Deserialize<AppSettings>(legacyJson, SettingsStore.JsonOptions);
        Check("面板材质：老配置 JSON 读得回来", back != null && back.Qbar != null);
        if (back != null)
        {
            SettingsStore.Normalize(back);
            /* Normalize 一定会把 Qbar 补上（`s.Qbar ??= new QbarOptions()`）；
             * 这里取一次局部引用，免得编译器把"方法调用后属性可能被置空"报成 CS8602。 */
            QbarOptions q = back.Qbar!;

            CheckEqual("面板材质：老配置（liquid）加载归一后是 default",
                q.Material, QbarOptions.DefaultMaterial);
            CheckEqual("面板材质：兼容字段没丢（LiquidPreset 原样保留）",
                q.LiquidPreset, "thick");
            CheckEqual("面板材质：兼容字段没丢（LiquidTint 原样保留）",
                q.LiquidTint, 63);

            string? saved = SettingsStore.SerializeForTest(back);
            Check("面板材质：归一后的配置落盘写的是 default",
                saved != null
                    && saved.Contains("\"Material\": \"default\"", StringComparison.Ordinal)
                    && !saved.Contains("\"Material\": \"liquid\"", StringComparison.Ordinal),
                saved == null
                    ? "序列化返回 null（只读保护 / 加密未解锁？）"
                    : "落盘内容里材质不是 default");
        }

        /* 第二道防线（SerializeLocked 里的那一行）：就算有谁绕过 Normalize 拿到一个
         * 写着 "liquid" 的对象，落盘的也只许是 "default" —— 旧值不会被当有效值回写。 */
        var dirty = DefaultSettings.Create();
        dirty.Qbar.Material = "liquid";
        string? savedDirty = SettingsStore.SerializeForTest(dirty);
        Check("面板材质：绕过归一的对象也不会把 liquid 写进文件",
            savedDirty != null
                && savedDirty.Contains("\"Material\": \"default\"", StringComparison.Ordinal)
                && !savedDirty.Contains("\"Material\": \"liquid\"", StringComparison.Ordinal),
            savedDirty == null
                ? "序列化返回 null（只读保护 / 加密未解锁？）"
                : "落盘内容仍带旧材质值");

        /* 字段全部保留：旧配置读进来要能原样写回去（自检的往返断言也不许丢数据）。 */
        var kept = new List<string>();
        foreach (string name in MaterialCompatFields)
            if (typeof(QbarOptions).GetProperty(name) == null) kept.Add(name);
        Check("面板材质：材质/液态 15 个字段仍可作为配置兼容读写", kept.Count == 0,
            string.Join(" / ", kept));

        /* 渲染侧的纯函数还在（本次只删界面选项，不删液态渲染代码）。 */
        CheckEqual("面板材质：液态三档预设仍在（渲染代码未删）",
            Core.Glass.LiquidPresets.All.Length, 3);
    }

    /// <summary>
    /// A-3：外观选择逻辑不再引用液态 —— QbarWindow 的 <c>LiquidMaterial</c> 恒 false，
    /// 既不读设置里的材质，也不看窗口是不是分层的。
    /// </summary>
    private static void TestQbarMaterialNoLiquidReaders()
    {
        /* 不用 new QbarWindow(...)：那要起一个真窗口。拿一个没跑构造的壳子调用
         * 只读属性即可 —— 它的 getter 现在就是一个"常量 false"，不碰任何实例字段。 */
        PropertyInfo? liquid = typeof(UI.Windows.QbarWindow).GetProperty("LiquidMaterial",
            BindingFlags.Instance | BindingFlags.NonPublic);

        Check("QbarWindow：LiquidMaterial 还在且是 bool（渲染分支形状没变）",
            liquid != null && liquid.PropertyType == typeof(bool),
            liquid == null ? "找不到 LiquidMaterial" : liquid.PropertyType.Name);

        bool alwaysFalse = false;
        string detail = "";
        if (liquid != null)
        {
            try
            {
                object probe = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(
                    typeof(UI.Windows.QbarWindow));
                alwaysFalse = liquid.GetValue(probe) is bool b && !b;
                if (!alwaysFalse) detail = "LiquidMaterial 不再是恒 false";
            }
            catch (Exception ex)
            {
                detail = ex.GetType().Name + "：" + ex.Message;
            }
        }
        else
        {
            detail = "找不到 LiquidMaterial，无法验证";
        }
        Check("QbarWindow：LiquidMaterial 恒为 false（不再从设置或分层状态推导）",
            alwaysFalse, detail);
    }

    /// <summary>
    /// C 组：源码文本守卫。「默认」这一项必须在 XAML 里，液态那套控件 / 字样 /
    /// 选择逻辑对 IsLiquid 的引用都必须消失。
    /// 找不到源码（发布后的 exe 旁边没有源码）时按设计 Skip，不算失败。
    /// </summary>
    private static void TestQbarMaterialSourceText()
    {
        /* ① 设置页 XAML：有「面板材质 + 默认」，且材质单选组只剩一个按钮。 */
        string? xaml = ReadRepoSrc(Path.Combine("src", "InputPlus", "UI", "Views", "QbarSettingsView.xaml"));
        if (xaml == null)
        {
            Skip("面板材质：设置页 XAML 只有「默认」一项",
                "找不到/读不到 QbarSettingsView.xaml（非开发目录运行，按设计跳过）");
        }
        else
        {
            var missing = new List<string>();
            foreach (string token in MaterialXamlRequired)
                if (!xaml.Contains(token, StringComparison.Ordinal)) missing.Add(token);
            Check("面板材质：设置页 XAML 有「面板材质 + 默认」这一项（含 {loc:T '默认'}）",
                missing.Count == 0, string.Join(" / ", missing));

            CheckEqual("面板材质：设置页材质单选组只剩一个按钮（液态那个没了）",
                CountOf(xaml, "GroupName=\"QbarMaterial\""), 1);

            var hits = new List<string>();
            foreach (string token in MaterialXamlForbidden)
                if (xaml.Contains(token, StringComparison.Ordinal)) hits.Add(token);
            Check("面板材质：设置页 XAML 里没有液态选项/容器/档位/滑杆字样",
                hits.Count == 0, string.Join(" / ", hits));
        }

        /* ② 其余源码文件：该有的字样在、该没的字样一个都没有。 */
        (string Label, string Relative, string[] Required, string[] Forbidden)[] files =
        {
            ("设置页代码后置", Path.Combine("src", "InputPlus", "UI", "Views", "QbarSettingsView.xaml.cs"),
                MaterialCodeRequired, MaterialCodeForbidden),
            ("设置模型", Path.Combine("src", "InputPlus", "Core", "Settings", "AppSettings.cs"),
                new[]
                {
                    "public const string DefaultMaterial = \"default\";",
                    "public string Material { get; set; } = DefaultMaterial;",
                },
                new[] { "IsLiquid" }),
            ("设置存取", Path.Combine("src", "InputPlus", "Core", "Settings", "SettingsStore.cs"),
                new[] { "s.Qbar.Material = QbarOptions.DefaultMaterial;" },
                Array.Empty<string>()),
            ("AppHost", Path.Combine("src", "InputPlus", "UI", "AppHost.Windows.cs"),
                new[] { "new QbarWindow(this)" },
                new[] { "IsLiquid", "new QbarWindow(this," }),
            ("Qbar 窗口", Path.Combine("src", "InputPlus", "UI", "Windows", "QbarWindow.xaml.cs"),
                new[] { "LiquidMaterial => false" },
                new[] { "IsLiquid", "Qbar.Material" }),
        };

        foreach (var (label, relative, required, forbidden) in files)
        {
            string? text = ReadRepoSrc(relative);
            if (text == null)
            {
                Skip($"面板材质：{label} 只剩「默认」、不再引用液态",
                    $"找不到/读不到 {relative}（非开发目录运行，按设计跳过）");
                continue;
            }

            var missing = new List<string>();
            foreach (string token in required)
                if (!text.Contains(token, StringComparison.Ordinal)) missing.Add(token);
            Check($"面板材质：{label} 里有该有的字样（默认项 / 归一回 default）",
                missing.Count == 0, string.Join(" / ", missing));

            var hits = new List<string>();
            foreach (string token in forbidden)
                if (text.Contains(token, StringComparison.Ordinal)) hits.Add(token);
            Check($"面板材质：{label} 里不再引用液态选择（无液态控件/字样/IsLiquid）",
                hits.Count == 0, string.Join(" / ", hits));
        }

        /* ③ 默认外观路径（v1.9.49 逐行核对过 v1.9.1 的「默认」材质）：Qbar 的默认外观 =
         * 非分层窗口 + TintFill 面板色 55/255 + 原生系统亚克力
         * （user32!SetWindowCompositionAttribute 的 ACCENT_ENABLE_ACRYLICBLURBEHIND：
         * Attr=19 / AccentState=4 / AccentFlags=2 / GradientColor=0x40|B<<16|G<<8|R）
         * + DWM 原生圆角（WindowChrome.EnableRounded → DWMWA_WINDOW_CORNER_PREFERENCE=33）。
         * v1.9.1 的 QbarWindow.xaml.cs 的 ApplyPanelTint/ApplyAccent/EnableAccent 逐行如此；
         * 在源码层钉住它，防止以后有人把「默认」改成只在 Win11 22H2+ 生效的
         * DWMWA_SYSTEMBACKDROP_TYPE（本机 Win11 26H1 build 28000 实测只给均匀实色 tint、
         * 背后不糊，不是 v1.9.1 的观感），也防止又接上从未启用的 ThinAcrylic 回退分支。
         * 判据来源见 CHANGELOG v1.9.49 / PROGRESS 的 qbar 默认外观诊断。 */
        string? qbarSrc = ReadRepoSrc(Path.Combine("src", "InputPlus", "UI", "Windows", "QbarWindow.xaml.cs"));
        if (qbarSrc == null)
        {
            Skip("Qbar 默认外观：仍走 v1.9.1 的原生亚克力路径（Attr=19 / state=4）",
                "找不到/读不到 QbarWindow.xaml.cs（非开发目录运行，按设计跳过）");
        }
        else
        {
            var needAccent = new List<string>();
            foreach (string token in new[]
                     {
                         "EnableAccent(handle, flag ? 4 : 0, flag ? AccentGradient() : 0u);",
                         "Attribute = 19",
                         "CompositionTarget.BackgroundColor = Colors.Transparent",
                         "WindowChrome.EnableRounded(this)",
                     })
            {
                if (!qbarSrc.Contains(token, StringComparison.Ordinal)) needAccent.Add(token);
            }

            Check("Qbar 默认外观：仍调用 SetWindowCompositionAttribute(Attr=19, state=4)（与 v1.9.1 默认材质同一条路径）",
                needAccent.Count == 0, string.Join(" / ", needAccent));

            var drift = new List<string>();
            foreach (string token in new[] { "DwmSetWindowAttribute", "TrySetBackdrop", "ThinAcrylic" })
            {
                if (qbarSrc.Contains(token, StringComparison.Ordinal)) drift.Add(token);
            }

            Check("Qbar 默认外观：没有偏离到 DWMWA_SYSTEMBACKDROP_TYPE / ThinAcrylic 回退分支（v1.9.1 默认材质没有这两条）",
                drift.Count == 0, string.Join(" / ", drift));
        }

        /* ④ 定位时序守卫（v1.9.50）：Qbar 默认外观靠 Show() → OnSourceInitialized 挂系统亚克力；
         * F08 的 Show() 前定位若借 TryResolveWork / EnsureHandle 提前建 Qbar 的 HWND，
         * 亚克力会在窗口尚未显示时就被应用掉、随后失效 —— 显示后底层成黑色，
         * α≈55 的浅色 TintFill 叠上去变成深灰一块。钉死这两个量工作区的方法只读已存在句柄。 */
        string? placeSrc = ReadRepoSrc(Path.Combine("src", "InputPlus", "Core", "Windows", "ScreenPlacement.cs"));
        if (placeSrc == null)
        {
            Skip("Qbar 默认外观：Show() 前量目标屏工作区不提前建 Qbar 的 HWND（F08 定位不破坏亚克力）",
                "找不到/读不到 ScreenPlacement.cs（非开发目录运行，按设计跳过）");
        }
        else
        {
            int begin = placeSrc.IndexOf("public static bool TryGetWorkAreaDipFor(", StringComparison.Ordinal);
            int end = begin >= 0 ? placeSrc.IndexOf("internal static (int X, int Y) ComputePoint(", begin, StringComparison.Ordinal) : -1;
            string region = begin >= 0 && end > begin ? placeSrc.Substring(begin, end - begin) : "";
            bool clean = region.Length > 0
                         && !region.Contains("TryResolveWork(window", StringComparison.Ordinal)
                         && !region.Contains("helper.EnsureHandle()", StringComparison.Ordinal);
            Check("Qbar 默认外观：Show() 前量目标屏工作区不提前建 Qbar 的 HWND（F08 定位不破坏亚克力）",
                clean, region.Length == 0
                    ? "找不到 TryGetWorkAreaDipFor / TryGetWorkAreaDip 方法体"
                    : "TryGetWorkAreaDipFor/TryGetWorkAreaDip 仍经 TryResolveWork/EnsureHandle 提前建窗");
        }
    }

    /// <summary>读仓库里的源文件；找不到 / 读不到都返回 null（调用方按 Skip 处理）。</summary>
    private static string? ReadRepoSrc(string relativePath)
    {
        string? path = FindRepoFile(relativePath);
        if (path == null) return null;
        try { return File.ReadAllText(path); }
        catch { return null; }   // 源码守卫不该把整个自检拖红
    }

    /// <summary>数一段文本里某个字样出现几次（判断"只剩一个单选按钮"用）。</summary>
    private static int CountOf(string text, string token)
    {
        if (token.Length == 0) return 0;
        int count = 0, index = 0;
        while (true)
        {
            int hit = text.IndexOf(token, index, StringComparison.Ordinal);
            if (hit < 0) return count;
            count++;
            index = hit + token.Length;
        }
    }

    /// <summary>
    /// 从 exe 所在目录逐级向上找仓库里的文件（开发产物下 bin/Release/net10.0-windows
    /// 往上 5 级就是仓库根）。找不到返回 null —— 调用方按 Skip 处理，不判失败。
    /// </summary>
    private static string? FindRepoFile(string relativePath)
    {
        try
        {
            DirectoryInfo? dir = new(AppContext.BaseDirectory);
            for (int depth = 0; depth < 12 && dir != null; depth++, dir = dir.Parent)
            {
                string candidate = Path.Combine(dir.FullName, relativePath);
                if (File.Exists(candidate)) return candidate;
            }
        }
        catch
        {
            /* 路径异常（权限 / 非法字符）就当找不到：源码守卫不该把整个自检拖红。 */
        }
        return null;
    }
}
