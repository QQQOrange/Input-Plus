using System;
using System.Text.Json;
using InputPlus.Core.Glass;
using InputPlus.Core.Settings;

namespace InputPlus;

/// <summary>
/// 自检：液态磨砂「薄 / 常规 / 厚」三档必须**各自是一整套默认参数**，
/// 只有「自定义」才读界面下方那排滑杆（v1.9.45）。
///
/// ── 缺陷 ────────────────────────────────────────────────────────────
/// 旧模型里三档预设只提供 9 个"参考运行期不覆盖"的字段，另外 7 个主参数
/// （染色 / 磨砂 / 折射 / 色散 / 边缘高光 / 投影 / 饱和度）外加模糊 / 不透明度 /
/// 自适应 / 透镜，渲染时直接读 <c>QbarOptions.Liquid*</c>；而 <c>ApplyLiquidPreset</c>
/// 换档时只会写其中 6 个滑杆、写的还全是三档相同的值。
/// 结果：选薄 / 常规 / 厚，画面都由下面的滑杆决定，换档等于没换。
///
/// ── 修法 ────────────────────────────────────────────────────────────
///   · <see cref="LiquidPreset"/> 扩成 20 项完整参数，三档各取参考 kMaterials 整行；
///   · <see cref="LiquidPresets.Resolve"/> 是渲染唯一入口：预设档只读档位表，
///     完全忽略 <c>q.Liquid*</c>；自定义档读 10 个滑杆 + 基准档的 10 个光学项；
///   · 界面：选预设档时滑杆区隐藏，选「自定义」才显示；切进自定义时把当前档位
///     整套参数抄进滑杆（画面不跳）。
///
/// 这里测不到 XAML 的可见性（无头自检不构造窗口），但把决定可见性与取值的
/// 纯逻辑（NormalizeKey / IsCustom / Resolve / SeedCustomFrom / 设置往返）都钉住了。
/// </summary>
public static partial class SelfTest
{
    private static void TestLiquidPresets()
    {
        Section("Qbar 液态磨砂 · 档位完整参数与自定义");

        LiquidPreset[] all = LiquidPresets.All;

        /* ── ① 三档齐全、Key 唯一、For 能取回同一档 ────────────────── */
        Check("液态档位：三套预设齐全（薄 / 常规 / 厚）", all.Length == 3, $"共 {all.Length} 档");
        Check("液态档位：三档 Key 互不相同",
            all[0].Key != all[1].Key && all[1].Key != all[2].Key && all[0].Key != all[2].Key,
            $"{all[0].Key}/{all[1].Key}/{all[2].Key}");
        Check("液态档位：For 按 Key 取回同一档（不认识的值退回常规）",
            LiquidPresets.For("thin") == LiquidPresets.Thin
            && LiquidPresets.For("regular") == LiquidPresets.Regular
            && LiquidPresets.For("thick") == LiquidPresets.Thick
            && LiquidPresets.For("没有这个档") == LiquidPresets.Regular,
            $"for(unknown).Key={LiquidPresets.For("没有这个档").Key}");

        /* ── ② 每档 20 项全部写全且在合法区间 ──────────────────────── */
        foreach (LiquidPreset p in all)
        {
            bool ok = p.Opacity is >= 20 and <= 100
                && p.Blur is >= 0.3 and <= 3.0
                && p.Frost is >= 0 and <= 100
                && p.Tint is >= 0 and <= 100
                && p.Refraction is >= 0 and <= 100
                && p.Chroma is >= 0 and <= 100
                && p.Rim is >= 0 and <= 100
                && p.Adapt is >= 0 and <= 100
                && p.Shadow is >= 0 and <= 100
                && p.Lens is >= 0 and <= 100
                && p.Saturation is >= 50 and <= 200
                && p.Brightness is >= -30 and <= 30
                && p.Contrast is > 0 and <= 2
                && p.Grain is >= 0 and <= 1
                && p.InnerShadow is >= 0 and <= 1
                && p.BorderIntensity is >= 0 and <= 1
                && p.BorderWidth is > 0 and <= 10
                && p.Sheen is >= 0 and <= 2
                && p.ShadowRadius is > 0 and <= 200
                && p.ShadowOffsetY is >= 0 and <= 100;
            Check($"液态档位：{p.Key} 整档 20 项参数齐全且在合法区间", ok, p.Label);
        }

        /* ── ③ 三档两两必须有多项不同（防止退化成"三档一样"）──────── */
        int dTR = DiffCount(LiquidPresets.Thin, LiquidPresets.Regular);
        int dRT = DiffCount(LiquidPresets.Regular, LiquidPresets.Thick);
        int dTT = DiffCount(LiquidPresets.Thin, LiquidPresets.Thick);
        Check("液态档位：薄 / 常规 / 厚两两至少 8 项参数不同", dTR >= 8 && dRT >= 8 && dTT >= 8,
            $"薄↔常 {dTR} 项，常↔厚 {dRT} 项，薄↔厚 {dTT} 项");

        Check("液态档位：染色 / 磨砂 / 折射 / 边缘光 / 投影在三档之间互不相同",
            LiquidPresets.Thin.Tint != LiquidPresets.Regular.Tint
            && LiquidPresets.Regular.Tint != LiquidPresets.Thick.Tint
            && LiquidPresets.Thin.Tint != LiquidPresets.Thick.Tint
            && LiquidPresets.Thin.Frost != LiquidPresets.Regular.Frost
            && LiquidPresets.Regular.Frost != LiquidPresets.Thick.Frost
            && LiquidPresets.Thin.Frost != LiquidPresets.Thick.Frost
            && LiquidPresets.Thin.Refraction != LiquidPresets.Regular.Refraction
            && LiquidPresets.Regular.Refraction != LiquidPresets.Thick.Refraction
            && LiquidPresets.Thin.Refraction != LiquidPresets.Thick.Refraction
            && LiquidPresets.Thin.Rim != LiquidPresets.Regular.Rim
            && LiquidPresets.Regular.Rim != LiquidPresets.Thick.Rim
            && LiquidPresets.Thin.Rim != LiquidPresets.Thick.Rim
            && LiquidPresets.Thin.Shadow != LiquidPresets.Regular.Shadow
            && LiquidPresets.Regular.Shadow != LiquidPresets.Thick.Shadow
            && LiquidPresets.Thin.Shadow != LiquidPresets.Thick.Shadow,
            $"Tint {LiquidPresets.Thin.Tint}/{LiquidPresets.Regular.Tint}/{LiquidPresets.Thick.Tint}，"
            + $"Frost {LiquidPresets.Thin.Frost}/{LiquidPresets.Regular.Frost}/{LiquidPresets.Thick.Frost}，"
            + $"Shadow {LiquidPresets.Thin.Shadow}/{LiquidPresets.Regular.Shadow}/{LiquidPresets.Thick.Shadow}");

        /* ── ④ 预设档：渲染完全忽略自定义滑杆值 ──────────────────── */
        var q = new AppSettings().Qbar;
        q.LiquidPreset = "thin";
        q.LiquidTint = 99; q.LiquidFrost = 0; q.LiquidRefraction = 77; q.LiquidChroma = 1;
        q.LiquidRim = 9; q.LiquidShadow = 88; q.LiquidBlur = 2.5; q.LiquidOpacity = 25;
        q.LiquidAdapt = 70; q.LiquidLens = 10;
        LiquidPreset rThin = LiquidPresets.Resolve(q);
        Check("液态档位：选预设档时忽略自定义滑杆（整套取档位表）",
            rThin == LiquidPresets.Thin,
            $"解析到 {rThin.Key}：Tint={rThin.Tint}/Frost={rThin.Frost}/Blur={rThin.Blur}/Shadow={rThin.Shadow}");

        q.LiquidPreset = "thick";
        Check("液态档位：换成厚档得到厚档整行参数（滑杆一个都不读）",
            LiquidPresets.Resolve(q) == LiquidPresets.Thick,
            $"Tint={LiquidPresets.Resolve(q).Tint}/Sheen={LiquidPresets.Resolve(q).Sheen}");

        /* ── ⑤ 自定义档：10 个滑杆项读设置，10 个光学项跟基准档 ──── */
        q.LiquidPreset = "custom";
        q.LiquidCustomBase = "thick";
        q.LiquidTint = 42; q.LiquidBlur = 1.6; q.LiquidOpacity = 88; q.LiquidFrost = 66;
        q.LiquidRefraction = 12; q.LiquidChroma = 34; q.LiquidRim = 56;
        q.LiquidAdapt = 22; q.LiquidShadow = 44; q.LiquidLens = 78;
        LiquidPreset rc = LiquidPresets.Resolve(q);
        Check("液态自定义：10 个滑杆项全部取设置值",
            rc.Key == LiquidPresets.CustomKey
            && rc.Tint == 42 && Math.Abs(rc.Blur - 1.6) < 1e-9 && rc.Opacity == 88
            && rc.Frost == 66 && rc.Refraction == 12 && rc.Chroma == 34 && rc.Rim == 56
            && rc.Adapt == 22 && rc.Shadow == 44 && rc.Lens == 78,
            $"Tint={rc.Tint}/Blur={rc.Blur}/Opacity={rc.Opacity}/Lens={rc.Lens}");

        Check("液态自定义：非滑杆项跟着基准档（LiquidCustomBase）走",
            rc.Saturation == LiquidPresets.Thick.Saturation
            && rc.Brightness == LiquidPresets.Thick.Brightness
            && rc.Contrast == LiquidPresets.Thick.Contrast
            && rc.Grain == LiquidPresets.Thick.Grain
            && rc.InnerShadow == LiquidPresets.Thick.InnerShadow
            && rc.BorderIntensity == LiquidPresets.Thick.BorderIntensity
            && rc.BorderWidth == LiquidPresets.Thick.BorderWidth
            && rc.Sheen == LiquidPresets.Thick.Sheen
            && rc.ShadowRadius == LiquidPresets.Thick.ShadowRadius
            && rc.ShadowOffsetY == LiquidPresets.Thick.ShadowOffsetY,
            $"Sheen={rc.Sheen}/Radius={rc.ShadowRadius}/Grain={rc.Grain}");

        /* ── ⑥ 越界设置值夹回滑杆区间 ─────────────────────────────── */
        q.LiquidTint = 999; q.LiquidBlur = 0.01; q.LiquidOpacity = 5; q.LiquidShadow = -7; q.LiquidLens = 500;
        LiquidPreset rClamp = LiquidPresets.Resolve(q);
        Check("液态自定义：越界设置值夹回滑杆区间（不把非法值喂给原生）",
            rClamp.Tint == 100 && Math.Abs(rClamp.Blur - 0.3) < 1e-9 && rClamp.Opacity == 20
            && rClamp.Shadow == 0 && rClamp.Lens == 100,
            $"Tint={rClamp.Tint}/Blur={rClamp.Blur}/Opacity={rClamp.Opacity}/Shadow={rClamp.Shadow}/Lens={rClamp.Lens}");

        /* ── ⑦ 切进自定义：把当前档整套参数抄进滑杆，画面不跳 ──────── */
        var q2 = new AppSettings().Qbar;
        q2.LiquidPreset = "thin";
        q2.LiquidCustomBase = "regular";
        LiquidPresets.SeedCustomFrom(q2, "thick");
        Check("液态自定义：从预设切进来时种下该档整套滑杆值",
            q2.LiquidCustomBase == "thick"
            && q2.LiquidOpacity == LiquidPresets.Thick.Opacity
            && Math.Abs(q2.LiquidBlur - LiquidPresets.Thick.Blur) < 1e-9
            && q2.LiquidFrost == LiquidPresets.Thick.Frost
            && q2.LiquidTint == LiquidPresets.Thick.Tint
            && q2.LiquidRefraction == LiquidPresets.Thick.Refraction
            && q2.LiquidChroma == LiquidPresets.Thick.Chroma
            && q2.LiquidRim == LiquidPresets.Thick.Rim
            && q2.LiquidAdapt == LiquidPresets.Thick.Adapt
            && q2.LiquidShadow == LiquidPresets.Thick.Shadow
            && q2.LiquidLens == LiquidPresets.Thick.Lens,
            $"Base={q2.LiquidCustomBase}，Tint={q2.LiquidTint}，Blur={q2.LiquidBlur}");

        q2.LiquidPreset = "custom";
        Check("液态自定义：种下的值经 Resolve 与来源预设逐项一致（切档不跳画面）",
            SameParams(LiquidPresets.Resolve(q2), LiquidPresets.Thick),
            $"Resolve Tint={LiquidPresets.Resolve(q2).Tint} vs Thick {LiquidPresets.Thick.Tint}");

        /* ── ⑧ NormalizeKey / IsCustom ────────────────────────────── */
        Check("液态档位：NormalizeKey 兼容大小写 / 空白 / 未知值",
            LiquidPresets.NormalizeKey(" THIN ") == "thin"
            && LiquidPresets.NormalizeKey("Custom") == LiquidPresets.CustomKey
            && LiquidPresets.NormalizeKey("thick") == "thick"
            && LiquidPresets.NormalizeKey(null) == LiquidPresets.DefaultKey
            && LiquidPresets.NormalizeKey("没有这个档") == LiquidPresets.DefaultKey
            && LiquidPresets.IsCustom(" custom ") && !LiquidPresets.IsCustom("thin"),
            $"'{LiquidPresets.NormalizeKey(" THIN ")}' / '{LiquidPresets.NormalizeKey(null)}'");

        /* ── ⑨ 设置往返：档位与自定义值都能存回来 ─────────────────── */
        var s = new AppSettings();
        s.Qbar.LiquidPreset = "custom";
        s.Qbar.LiquidCustomBase = "thin";
        s.Qbar.LiquidTint = 63;
        s.Qbar.LiquidBlur = 1.75;
        s.Qbar.LiquidFrost = 41;
        s.Qbar.LiquidOpacity = 93;
        s.Qbar.LiquidAdapt = 17;
        s.Qbar.LiquidLens = 64;
        s.Qbar.LiquidShadow = 52;
        s.Qbar.LiquidRefraction = 23;
        s.Qbar.LiquidChroma = 71;
        s.Qbar.LiquidRim = 37;
        AppSettings back = s.Clone();
        Check("液态自定义：设置克隆/回写保留档位与全部自定义值",
            back.Qbar.LiquidPreset == "custom" && back.Qbar.LiquidCustomBase == "thin"
            && back.Qbar.LiquidTint == 63 && Math.Abs(back.Qbar.LiquidBlur - 1.75) < 1e-9
            && back.Qbar.LiquidFrost == 41 && back.Qbar.LiquidOpacity == 93
            && back.Qbar.LiquidAdapt == 17 && back.Qbar.LiquidLens == 64
            && back.Qbar.LiquidShadow == 52 && back.Qbar.LiquidRefraction == 23
            && back.Qbar.LiquidChroma == 71 && back.Qbar.LiquidRim == 37,
            $"Preset={back.Qbar.LiquidPreset}，Base={back.Qbar.LiquidCustomBase}，Tint={back.Qbar.LiquidTint}");

        /* ── ⑩ 老配置兼容：没有 LiquidCustomBase 键时按常规档 ────── */
        AppSettings? legacy = JsonSerializer.Deserialize<AppSettings>(
            "{\"Qbar\":{\"LiquidPreset\":\"regular\",\"LiquidTint\":77}}", SettingsStore.JsonOptions);
        bool legacyOk = legacy != null
            && legacy.Qbar.LiquidPreset == "regular"
            && legacy.Qbar.LiquidCustomBase == "regular"
            && legacy.Qbar.LiquidTint == 77;
        Check("液态档位：老配置缺 LiquidCustomBase 时默认按常规档且不丢老值", legacyOk,
            legacy == null ? "反序列化为 null" : $"Base={legacy.Qbar.LiquidCustomBase}，Tint={legacy.Qbar.LiquidTint}");
    }

    /// <summary>逐项比较两套参数（不含 Key / Label）。</summary>
    private static bool SameParams(LiquidPreset a, LiquidPreset b) =>
        a.Opacity == b.Opacity && a.Blur == b.Blur && a.Frost == b.Frost && a.Tint == b.Tint
        && a.Refraction == b.Refraction && a.Chroma == b.Chroma && a.Rim == b.Rim && a.Adapt == b.Adapt
        && a.Shadow == b.Shadow && a.Lens == b.Lens && a.Saturation == b.Saturation
        && a.Brightness == b.Brightness && a.Contrast == b.Contrast && a.Grain == b.Grain
        && a.InnerShadow == b.InnerShadow && a.BorderIntensity == b.BorderIntensity
        && a.BorderWidth == b.BorderWidth && a.Sheen == b.Sheen
        && a.ShadowRadius == b.ShadowRadius && a.ShadowOffsetY == b.ShadowOffsetY;

    /// <summary>数两套参数有多少项不同（20 项数值参数）。</summary>
    private static int DiffCount(LiquidPreset a, LiquidPreset b)
    {
        int n = 0;
        if (a.Opacity != b.Opacity) n++;
        if (a.Blur != b.Blur) n++;
        if (a.Frost != b.Frost) n++;
        if (a.Tint != b.Tint) n++;
        if (a.Refraction != b.Refraction) n++;
        if (a.Chroma != b.Chroma) n++;
        if (a.Rim != b.Rim) n++;
        if (a.Adapt != b.Adapt) n++;
        if (a.Shadow != b.Shadow) n++;
        if (a.Lens != b.Lens) n++;
        if (a.Saturation != b.Saturation) n++;
        if (a.Brightness != b.Brightness) n++;
        if (a.Contrast != b.Contrast) n++;
        if (a.Grain != b.Grain) n++;
        if (a.InnerShadow != b.InnerShadow) n++;
        if (a.BorderIntensity != b.BorderIntensity) n++;
        if (a.BorderWidth != b.BorderWidth) n++;
        if (a.Sheen != b.Sheen) n++;
        if (a.ShadowRadius != b.ShadowRadius) n++;
        if (a.ShadowOffsetY != b.ShadowOffsetY) n++;
        return n;
    }
}
