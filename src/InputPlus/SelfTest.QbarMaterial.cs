using System.Reflection;
using InputPlus.Core.Settings;

namespace InputPlus;

/* 「面板材质」设置项整块删除的守卫（v1.9.47）。
 *
 * 用户原话："删除 qbar 面板中'面板材质'处的液态磨砂值设置项，保留当前默认值，
 * 并且该默认值也不在界面中显示。"
 *
 * 落实成两条互不替代的证据：
 *
 *   A 组（反射，永远能跑）：设置页视图类型上不再有材质/液态相关的控件字段、处理器
 *      和私有状态；同时设置对象的新建默认值仍是 default 材质、IsLiquid 恒 false
 *      （旧配置里写着 "liquid" 也不激活液态层）；而外观页其它控件必须**都还在**
 *      （防止删超了 —— 断言只增不减，这里连"没删错"也一起钉住）。
 *
 *   B 组（源码文本，仅开发产物可跑）：直接读 QbarSettingsView.xaml / .xaml.cs，
 *      钉死"界面源码里根本没有这些字样"—— 反射只能证明字段没了，证明不了
 *      XAML 里是不是还留着一句 `面板材质` 的标题或一段注释式的说明文字。
 *
 * B 组为什么不判失败只 Skip：发布后的单文件 exe 旁边没有源码（本仓的源码级 grep
 * 门禁在 .github/workflows/build.yml 里，那是 CI 的事）。在开发产物
 * （src/InputPlus/bin/...）下从 AppContext.BaseDirectory 逐级向上找就一定能找到，
 * 见 FindRepoFile。
 */
public static partial class SelfTest
{
    /// <summary>看到这些字段名就说明控件还在 —— x:Name 生成的字段名（含 10 个液态滑杆）。</summary>
    private static readonly string[] MaterialControlFields =
    {
        "MaterialDefault", "MaterialLiquid",
        "LiquidPanel", "LiquidTunePanel",
        "LiquidPresetThin", "LiquidPresetRegular", "LiquidPresetThick", "LiquidPresetCustom",
        "LiquidPresetNote",
        "LiquidOpacitySlider", "LiquidBlurSlider", "LiquidFrostSlider", "LiquidTintSlider",
        "LiquidRefractionSlider", "LiquidChromaSlider", "LiquidRimSlider", "LiquidAdaptSlider",
        "LiquidShadowSlider", "LiquidLensSlider",
        "LiquidOpacityValue", "LiquidBlurValue", "LiquidTintValue",
    };

    /// <summary>看到这些方法/属性名就说明处理器或它的死代码还在。</summary>
    private static readonly string[] MaterialCodeMembers =
    {
        "OnMaterialChanged", "OnLiquidPresetChanged",
        "RefreshLiquidPanel", "RefreshLiquidTunePanel",
        "PushLiquidCustomToSliders", "IsLiquidSlider",
        "SelectLiquidPreset", "CurrentLiquidPresetKey",
        "UpdateLiquidPresetNote", "ApplyLiquidPreset", "UpdateLiquidLabels",
        "LiquidCustomActive", "_loadingLiquidPreset",
    };

    /// <summary>外观页里必须**留着**的控件（删「面板材质」不许连带删掉它们）。</summary>
    private static readonly string[] AppearanceControlFieldsKept =
    {
        "ColorSwatches",
        "ListCountSlider", "RecentCountSlider", "FontSizeSlider", "FontPreview",
        "ShowIconsBox", "ImeOnOpenBox", "ImeBackBox",
        "RecentCountValue", "PositionValue",
    };

    /// <summary>XAML 源码里不该再出现的字样（标题、单选、容器、档位）。</summary>
    private static readonly string[] MaterialXamlForbidden =
    {
        "面板材质", "液态磨砂", "MaterialDefault", "MaterialLiquid",
        "LiquidPanel", "LiquidPreset", "LiquidTunePanel",
    };

    /// <summary>代码后置里不该再出现的控件名 / 处理器名（注释里的中文说明不算）。</summary>
    private static readonly string[] MaterialCodeForbidden =
    {
        "MaterialDefault", "MaterialLiquid", "LiquidPanel", "LiquidTunePanel",
        "LiquidPresetThin", "LiquidPresetRegular", "LiquidPresetThick", "LiquidPresetCustom",
        "LiquidPresetNote", "OnMaterialChanged", "OnLiquidPresetChanged",
        "RefreshLiquidPanel", "RefreshLiquidTunePanel", "PushLiquidCustomToSliders",
        "IsLiquidSlider", "SelectLiquidPreset", "CurrentLiquidPresetKey",
        "UpdateLiquidPresetNote", "ApplyLiquidPreset", "UpdateLiquidLabels",
        "LiquidCustomActive", "_loadingLiquidPreset",
    };

    private static void TestQbarMaterialSettingRemoved()
    {
        Section("面板材质：设置项已移除，运行期恒默认材质");

        TestQbarMaterialControlsGone();
        TestQbarMaterialDefaultsPinned();
        TestQbarMaterialSourceClean();
    }

    /// <summary>A-1：设置页视图上不再有材质/液态的控件、处理器和私有状态。</summary>
    private static void TestQbarMaterialControlsGone()
    {
        const BindingFlags F = BindingFlags.Instance | BindingFlags.NonPublic
                             | BindingFlags.Public | BindingFlags.Static;
        Type view = typeof(UI.Views.QbarSettingsView);

        var total = typeof(UI.Views.QbarSettingsView)
            .GetMember("ColorSwatches", BindingFlags.Instance | BindingFlags.NonPublic)
            .Length;

        var leftControls = new List<string>();
        foreach (string name in MaterialControlFields)
            if (view.GetField(name, F) != null) leftControls.Add(name);
        Check("面板材质：设置页没有材质/液态控件字段", leftControls.Count == 0,
            string.Join(" / ", leftControls));

        var leftMembers = new List<string>();
        foreach (string name in MaterialCodeMembers)
        {
            if (view.GetMethod(name, F) != null
                || view.GetProperty(name, F) != null
                || view.GetField(name, F) != null)
                leftMembers.Add(name);
        }
        Check("面板材质：设置页没有材质/液态的处理器与死代码", leftMembers.Count == 0,
            string.Join(" / ", leftMembers));

        /* 反向的一半：删「面板材质」不能把手上的其它外观设置一起删了。
         * （外面那个 `total` 只为了证明这段反射在本程序集上真的能看到 XAML 生成的字段 ——
         * 看不到的话，上面两条"字段全无"就会是永远绿的假阳性。） */
        Check("面板材质：反射能看见 XAML 生成的字段（否则上面两条是假绿）", total > 0,
            "ColorSwatches 查不到 —— 字段是 internal 生成的？");

        var missingKept = new List<string>();
        foreach (string name in AppearanceControlFieldsKept)
            if (view.GetField(name, F) == null) missingKept.Add(name);
        Check("面板材质：外观页其它控件一个都没少", missingKept.Count == 0,
            string.Join(" / ", missingKept));
    }

    /// <summary>A-2：默认值仍在设置里（界面上不显示），运行期恒走默认材质。</summary>
    private static void TestQbarMaterialDefaultsPinned()
    {
        var fresh = new QbarOptions();
        CheckEqual("面板材质：新建设置的材质默认值仍是 default", fresh.Material, "default");
        Check("面板材质：新建设置不走液态材质", !fresh.IsLiquid);

        /* 旧配置里存着 "liquid" 也不能再激活液态层 —— 界面已经没有关掉它的入口了，
         * 真让它生效就等于把用户锁在一个改不掉的材质里。 */
        var legacy = new QbarOptions { Material = "liquid" };
        Check("面板材质：旧配置写着 liquid 也不激活液态层", !legacy.IsLiquid,
            $"Material={legacy.Material}，IsLiquid={legacy.IsLiquid}");
        legacy.Material = "LIQUID";
        Check("面板材质：大小写变体同样不激活液态层", !legacy.IsLiquid);

        /* 字段全部保留：旧配置读进来要能原样写回去（自检的往返断言也不许丢数据）。 */
        var kept = new List<string>();
        foreach (string name in new[]
                 {
                     "Material", "LiquidPreset", "LiquidCustomBase",
                     "LiquidBlur", "LiquidTint", "LiquidRim", "LiquidFrost",
                     "LiquidRefraction", "LiquidChroma", "LiquidOpacity",
                     "LiquidSaturation", "LiquidBrightness", "LiquidAdapt",
                     "LiquidShadow", "LiquidLens",
                 })
        {
            if (typeof(QbarOptions).GetProperty(name) == null) kept.Add(name);
        }
        Check("面板材质：材质/液态字段仍可作为配置兼容读写", kept.Count == 0,
            string.Join(" / ", kept));

        /* 渲染侧的纯函数还在（本次只删界面入口，不删液态渲染代码）。 */
        CheckEqual("面板材质：液态三档预设仍在（渲染代码未删）",
            Core.Glass.LiquidPresets.All.Length, 3);
    }

    /// <summary>
    /// B 组：源码文本里不许再有这些字样。
    /// 找不到源码（发布后的 exe 旁边没有源码）时按设计 Skip，不算失败。
    /// </summary>
    private static void TestQbarMaterialSourceClean()
    {
        (string Label, string Relative, string[] Forbidden)[] files =
        {
            ("设置页 XAML", Path.Combine("src", "InputPlus", "UI", "Views", "QbarSettingsView.xaml"),
                MaterialXamlForbidden),
            ("设置页代码后置", Path.Combine("src", "InputPlus", "UI", "Views", "QbarSettingsView.xaml.cs"),
                MaterialCodeForbidden),
        };

        foreach (var (label, relative, forbidden) in files)
        {
            string? path = FindRepoFile(relative);
            if (path == null)
            {
                Skip($"面板材质：{label} 里没有材质/液态字样",
                    $"找不到 {relative}（非开发目录运行，按设计跳过）");
                continue;
            }

            string text = "";
            try { text = File.ReadAllText(path); }
            catch (Exception ex)
            {
                Skip($"面板材质：{label} 里没有材质/液态字样", $"读不到 {path}：{ex.Message}");
                continue;
            }

            var hits = new List<string>();
            foreach (string token in forbidden)
                if (text.Contains(token, StringComparison.Ordinal)) hits.Add(token);
            Check($"面板材质：{label} 里没有材质/液态字样", hits.Count == 0,
                string.Join(" / ", hits));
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
