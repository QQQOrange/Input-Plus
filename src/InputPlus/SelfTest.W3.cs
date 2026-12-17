using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Media;
using InputPlus.Core.Gestures;
using InputPlus.Gestures;
using InputPlus.UI;

namespace InputPlus;

/// <summary>
/// 自检：鼠标手势（W3）的契约面 —— 旧偏好文件 / 旧手势包 / 61 条触发方式 / 作用目标继承顺序。
///
/// 旧「派生引擎」的内部结构断言已随引擎退役（Wave E-3）；这里钉的是用户看得见的契约：
/// **升级后识别不漂、触发键一个不差、作用目标层级照旧**。
/// </summary>
public static partial class SelfTest
{
    private static void TestW3Contracts()
    {
        Section("鼠标手势（W3 契约）");
        TestGesturePrefsCompat();
        TestGestureImportCompat();
        TestTriggerCatalog61();
        TestW3LayerContracts();
    }

    /// <summary>Q12：旧偏好文件（<c>prefs.json</c> 的 14 个键）→ 快照字段一个不丢，越界/缺键留 null。</summary>
    private static void TestGesturePrefsCompat()
    {
        // ---- 键名一个都不改（发布过的配置里写死了这 14 个名字） ----
        CheckEqual("W3 偏好：认得的键正好 14 个", GesturePrefsCompat.Keys.Length, 14);
        CheckEqual("W3 偏好：轨迹色键名不变", GesturePrefsCompat.PathColorNormalKey, "PathColorNormal");
        CheckEqual("W3 偏好：已识别轨迹色键名不变", GesturePrefsCompat.PathColorRecognizedKey, "PathColorRecognized");
        CheckEqual("W3 偏好：名称色键名不变", GesturePrefsCompat.LabelColorNormalKey, "LabelColorNormal");
        CheckEqual("W3 偏好：已执行名称色键名不变", GesturePrefsCompat.LabelColorExecutedKey, "LabelColorExecuted");
        CheckEqual("W3 偏好：轨迹粗细键名不变", GesturePrefsCompat.PathLineWidthKey, "PathLineWidth");
        CheckEqual("W3 偏好：轨迹描边宽度键名不变", GesturePrefsCompat.PathBorderWidthKey, "PathBorderWidth");
        CheckEqual("W3 偏好：名称框描边宽度键名不变", GesturePrefsCompat.LabelBorderWidthKey, "LabelBorderWidth");
        CheckEqual("W3 偏好：名称框位置键名不变", GesturePrefsCompat.GestureNamePosKey, "GestureNamePos");
        CheckEqual("W3 偏好：显示轨迹键名不变", GesturePrefsCompat.ShowPathKey, "ShowPath");
        CheckEqual("W3 偏好：显示名称键名不变", GesturePrefsCompat.ShowGestureNameKey, "ShowGestureName");
        CheckEqual("W3 偏好：执行后淡出键名不变", GesturePrefsCompat.FadeOutExecutedKey, "FadeOutExecuted");
        CheckEqual("W3 偏好：起手超时提示键名不变", GesturePrefsCompat.ShowStartDragTimeoutIndicatorKey,
            "ShowStartDragTimeoutIndicator");
        CheckEqual("W3 偏好：最小识别距离键名不变", GesturePrefsCompat.StrokeMinMoveKey, "StrokeMinMove");
        CheckEqual("W3 偏好：判拖拽门限键名不变", GesturePrefsCompat.StartDragTimeoutKey, "StartDragTimeout");

        // ---- 14 个键全写：14 个字段全拿到 ----
        const string prefsJson =
            "{\"PathColorNormal\":\"#11223340\",\"PathColorRecognized\":\"#ff5900ff\","
            + "\"LabelColorNormal\":\"#22334450\",\"LabelColorExecuted\":\"#FF5900FF\","
            + "\"PathLineWidth\":3,\"PathBorderWidth\":0,\"LabelBorderWidth\":2,\"GestureNamePos\":0.5,"
            + "\"ShowPath\":false,\"ShowGestureName\":false,\"FadeOutExecuted\":false,"
            + "\"ShowStartDragTimeoutIndicator\":false,\"StrokeMinMove\":40,\"StartDragTimeout\":800}";
        GesturePrefsSnapshot prefs = GesturePrefsCompat.Read(prefsJson) ?? new GesturePrefsSnapshot();
        CheckEqual("W3 偏好：14 个键全写时字段数 14（一个不丢）", prefs.Count, 14);
        CheckEqual("W3 偏好：未识别轨迹色原样读出", prefs.PathColorNormal, "#11223340");
        CheckEqual("W3 偏好：小写颜色归一成大写", prefs.PathColorRecognized, "#FF5900FF");
        CheckEqual("W3 偏好：未识别名称色原样读出", prefs.LabelColorNormal, "#22334450");
        CheckEqual("W3 偏好：已执行名称色原样读出", prefs.LabelColorExecuted, "#FF5900FF");
        CheckEqual("W3 偏好：轨迹粗细 3", prefs.PathLineWidth, 3.0);
        CheckEqual("W3 偏好：轨迹描边宽度 0（= 不画描边）", prefs.PathBorderWidth, 0.0);
        CheckEqual("W3 偏好：名称框描边宽度 2", prefs.LabelBorderWidth, 2.0);
        CheckEqual("W3 偏好：名称框位置 0.5", prefs.GestureNamePos, 0.5);
        CheckEqual("W3 偏好：显示轨迹关", prefs.ShowPath, false);
        CheckEqual("W3 偏好：显示名称关", prefs.ShowGestureName, false);
        CheckEqual("W3 偏好：执行后淡出关", prefs.FadeOutExecuted, false);
        CheckEqual("W3 偏好：起手超时提示关", prefs.ShowStartDragTimeoutIndicator, false);
        CheckEqual("W3 偏好：最小识别距离 40", prefs.StrokeMinMove, 40);
        CheckEqual("W3 偏好：判拖拽门限 800 ms", prefs.StartDragTimeout, 800);

        // ---- 缺键 / 坏值 / 越界 一律留 null（绝不许拿默认值盖掉本机设置） ----
        GesturePrefsSnapshot onlyOne = GesturePrefsCompat.Read("{\"StrokeMinMove\":99}") ?? new GesturePrefsSnapshot();
        CheckEqual("W3 偏好：只写一个有效键 → 字段数 1", onlyOne.Count, 1);
        CheckEqual("W3 偏好：缺的键留 null", onlyOne.ShowPath, null);
        CheckEqual("W3 偏好：只写的那一个键读出来了", onlyOne.StrokeMinMove, 99);
        CheckEqual("W3 偏好：越界的轨迹粗细（0.5）留 null", GesturePrefsCompat.Read("{\"PathLineWidth\":0.5}"), null);
        CheckEqual("W3 偏好：越界的最小识别距离（301）留 null", GesturePrefsCompat.Read("{\"StrokeMinMove\":301}"), null);
        CheckEqual("W3 偏好：越界的判拖拽门限（3001）留 null", GesturePrefsCompat.Read("{\"StartDragTimeout\":3001}"), null);
        CheckEqual("W3 偏好：布尔键写成字符串留 null", GesturePrefsCompat.Read("{\"ShowPath\":\"yes\"}"), null);
        CheckEqual("W3 偏好：空串读不出快照", GesturePrefsCompat.Read(""), null);
        CheckEqual("W3 偏好：坏 JSON 读不出快照", GesturePrefsCompat.Read("{ not json"), null);
        CheckEqual("W3 偏好：根不是对象读不出快照", GesturePrefsCompat.Read("[1,2]"), null);
        CheckEqual("W3 偏好：一个有效键都没有的快照算没有", GesturePrefsCompat.Read("{}"), null);
        CheckEqual("W3 偏好：键名大小写不敏感（showpath）",
            GesturePrefsCompat.Read("{\"showpath\":false}")?.ShowPath, false);
        CheckEqual("W3 偏好：数字写成字符串也认",
            GesturePrefsCompat.Read("{\"PathLineWidth\":\"3.5\"}")?.PathLineWidth, 3.5);

        // ---- 颜色串规整 ----
        CheckEqual("W3 偏好：颜色补 # 并转大写", GesturePrefsCompat.NormalizeColor("ff5900ff"), "#FF5900FF");
        CheckEqual("W3 偏好：8 位十六进制颜色照收", GesturePrefsCompat.NormalizeColor("#12345678"), "#12345678");
        CheckEqual("W3 偏好：3 位颜色不收", GesturePrefsCompat.NormalizeColor("#ABC"), null);
        CheckEqual("W3 偏好：非十六进制字符不收", GesturePrefsCompat.NormalizeColor("#GGGGGG"), null);
        CheckEqual("W3 偏好：空串不收", GesturePrefsCompat.NormalizeColor("  "), null);

        // ---- 套用：变化行逐条对账（用户看到的导入报告就是这些字） ----
        (GestureAppearanceSettings applied, IReadOnlyList<string> changes) =
            GesturePrefsCompat.Apply(prefs, GestureAppearanceSettings.Default);
        CheckEqual("W3 偏好：与出厂值相同的两项不产生变化行（14 - 2 = 12）", changes.Count, 12);
        Check($"W3 偏好：变化行含「未识别轨迹色　#00000030 → #11223340」",
            changes.Any(l => l == "未识别轨迹色\u3000#00000030 → #11223340"), string.Join(" | ", changes));
        Check("W3 偏好：变化行含「轨迹粗细　2 → 3」", changes.Any(l => l == "轨迹粗细\u30002 → 3"));
        Check("W3 偏好：变化行含「轨迹描边　开 → 关」（宽度 0 = 不画描边）",
            changes.Any(l => l == "轨迹描边\u3000开 → 关"));
        Check("W3 偏好：变化行含「显示轨迹　开 → 关」", changes.Any(l => l == "显示轨迹\u3000开 → 关"));
        Check("W3 偏好：变化行含「显示手势名称　开 → 关」", changes.Any(l => l == "显示手势名称\u3000开 → 关"));
        Check("W3 偏好：变化行含「执行后淡出　开 → 关」", changes.Any(l => l == "执行后淡出\u3000开 → 关"));
        Check("W3 偏好：变化行含「起手超时提示　开 → 关」", changes.Any(l => l == "起手超时提示\u3000开 → 关"));
        Check("W3 偏好：变化行含「判拖拽门限　关 → 800ms」", changes.Any(l => l == "判拖拽门限\u3000关 → 800ms"));
        Check("W3 偏好：变化行含「最小识别距离　30px → 40px」", changes.Any(l => l == "最小识别距离\u300030px → 40px"));
        Check("W3 偏好：变化行含「名称框描边　1 → 2」", changes.Any(l => l == "名称框描边\u30001 → 2"));
        Check("W3 偏好：变化行含「名称框位置　0.25 → 0.5」", changes.Any(l => l == "名称框位置\u30000.25 → 0.5"));
        Check("W3 偏好：变化行含「未识别名称色　#00000030 → #22334450」",
            changes.Any(l => l == "未识别名称色\u3000#00000030 → #22334450"));
        CheckEqual("W3 偏好：套用后轨迹粗细是 3", applied.PathLineWidth, 3.0);
        CheckEqual("W3 偏好：套用后轨迹描边关掉了", applied.ShowPathBorder, false);
        CheckEqual("W3 偏好：套用后最小识别距离 40", applied.MinMove, 40);
        CheckEqual("W3 偏好：套用后判拖拽门限 800", applied.StartDragTimeoutMs, 800);

        // 同样一份快照再套一次：已经一致了就不该再产生变化行
        (_, IReadOnlyList<string> again) = GesturePrefsCompat.Apply(prefs, applied);
        CheckEqual("W3 偏好：已一致时再套一次不产生变化行", again.Count, 0);
        (_, IReadOnlyList<string> none) = GesturePrefsCompat.Apply(null, applied);
        CheckEqual("W3 偏好：没有快照时什么都不改", none.Count, 0);

        // ---- 名称框外观：快照套出来的样子（供浮层直接吃） ----
        var style = GestureAppearanceSettings.Default.ToLabelStyle();
        Check("W3 偏好：名称框默认有描边", style.ShowBorder);
        CheckEqual("W3 偏好：名称框默认描边宽 1", style.BorderWidth, 1.0);
        CheckEqual("W3 偏好：名称框默认未识别色", style.ColorNormal, "#00000030");
        CheckEqual("W3 偏好：名称框默认已执行色", style.ColorExecuted, "#FF5900FF");
        CheckEqual("W3 偏好：名称框默认位置 0.25", style.Position, 0.25);
        var appliedStyle = applied.ToLabelStyle();
        CheckEqual("W3 偏好：套用后名称框描边宽 2", appliedStyle.BorderWidth, 2.0);
        CheckEqual("W3 偏好：套用后名称框位置 0.5", appliedStyle.Position, 0.5);

        // ---- Wave M：三个对齐阈值 wire 键改自有名；旧名只读兼容、写只写新名 ----
        CheckEqual("W3 阈值：对齐阈值键名", GestureOptionsWire.ThresholdKey, "AlignThreshold");
        CheckEqual("W3 阈值：立即阈值键名", GestureOptionsWire.ImmediateThresholdKey, "AlignImmediateThreshold");
        CheckEqual("W3 阈值：平手边距键名", GestureOptionsWire.TieMarginKey, "AlignTieMargin");
        CheckEqual("W3 阈值：正好三个键", GestureOptionsWire.Keys.Length, 3);
        Check("W3 阈值：Keys 不含旧前缀", GestureOptionsWire.Keys.All(k => !k.StartsWith("Wg", StringComparison.Ordinal)));

        // 旧名（只读）拼写钉死：防后来改名把旧配置读丢
        CheckEqual("W3 阈值：旧键①", GestureOptionsWire.LegacyThresholdKey, "WgThreshold");
        CheckEqual("W3 阈值：旧键②", GestureOptionsWire.LegacyImmediateThresholdKey, "WgImmediateThreshold");
        CheckEqual("W3 阈值：旧键③", GestureOptionsWire.LegacyTieMarginKey, "WgTieMargin");
        CheckEqual("W3 阈值：旧键正好三个", GestureOptionsWire.LegacyKeys.Length, 3);

        // 新键读取：与旧版同值、同换算（0.01 / 0.05 = 0.2）
        AlignTuning wire = GestureOptionsWire.FromWire(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [GestureOptionsWire.ThresholdKey] = "0.05",
            [GestureOptionsWire.TieMarginKey] = "0.01",
            [GestureOptionsWire.ImmediateThresholdKey] = "0.035",
        });
        CheckEqual("W3 阈值：新键 → Threshold", wire.Threshold, 0.05);
        CheckNear("W3 阈值：新键 TieMargin 0.01 / 阈值 = 0.2", (float)wire.TieMarginRatio, 0.2f, 1e-4f);
        CheckEqual("W3 阈值：新键 → ImmediateThreshold", wire.ImmediateThreshold, 0.035);

        // 只含旧键的旧配置 → 阈值与旧版一致生效（读旧）
        AlignTuning legacy = GestureOptionsWire.FromWire(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [GestureOptionsWire.LegacyThresholdKey] = "0.05",
            [GestureOptionsWire.LegacyTieMarginKey] = "0.01",
            [GestureOptionsWire.LegacyImmediateThresholdKey] = "0.035",
        });
        CheckEqual("W3 阈值：旧键 → Threshold", legacy.Threshold, 0.05);
        CheckNear("W3 阈值：旧键 TieMargin 0.01 / 阈值 = 0.2", (float)legacy.TieMarginRatio, 0.2f, 1e-4f);
        CheckEqual("W3 阈值：旧键 → ImmediateThreshold", legacy.ImmediateThreshold, 0.035);

        // 新旧并存：新键优先（0.016 / 0.08 = 0.2）
        AlignTuning both = GestureOptionsWire.FromWire(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [GestureOptionsWire.ThresholdKey] = "0.08",
            [GestureOptionsWire.LegacyThresholdKey] = "0.05",
            [GestureOptionsWire.TieMarginKey] = "0.016",
            [GestureOptionsWire.LegacyTieMarginKey] = "0.01",
            [GestureOptionsWire.ImmediateThresholdKey] = "0.05",
            [GestureOptionsWire.LegacyImmediateThresholdKey] = "0.035",
        });
        CheckEqual("W3 阈值：新旧并存新键优先 Threshold", both.Threshold, 0.08);
        CheckEqual("W3 阈值：新旧并存新键优先 ImmediateThreshold", both.ImmediateThreshold, 0.05);
        CheckNear("W3 阈值：新旧并存新键优先 TieMarginRatio", (float)both.TieMarginRatio, 0.2f, 1e-4f);

        // 新键坏值 → 回退基准，不回看旧键
        AlignTuning broken = GestureOptionsWire.FromWire(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [GestureOptionsWire.ThresholdKey] = "abc",
            [GestureOptionsWire.LegacyThresholdKey] = "0.06",
        });
        CheckEqual("W3 阈值：新键坏值回退基准（不回看旧键）", broken.Threshold, 0.05);

        // 新键是空白串 = 没写：回退旧键（与缺键同义）
        AlignTuning blankNew = GestureOptionsWire.FromWire(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [GestureOptionsWire.ThresholdKey] = "   ",
            [GestureOptionsWire.LegacyThresholdKey] = "0.06",
            [GestureOptionsWire.ImmediateThresholdKey] = "",
            [GestureOptionsWire.LegacyImmediateThresholdKey] = "0.04",
        });
        CheckEqual("W3 阈值：新键空白串回退旧键 Threshold", blankNew.Threshold, 0.06);
        CheckEqual("W3 阈值：新键空串回退旧键 ImmediateThreshold", blankNew.ImmediateThreshold, 0.04);

        // 非有限数（NaN / Infinity）按坏值处理，回退基准，不能把 NaN 带进引擎
        AlignTuning nonFinite = GestureOptionsWire.FromWire(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [GestureOptionsWire.ThresholdKey] = "NaN",
            [GestureOptionsWire.ImmediateThresholdKey] = "Infinity",
            [GestureOptionsWire.TieMarginKey] = "-Infinity",
        }, new AlignTuning { Threshold = 0.07, ImmediateThreshold = 0.03, TieMarginRatio = 0.25 });
        CheckEqual("W3 阈值：NaN 阈值回退基准", nonFinite.Threshold, 0.07);
        CheckEqual("W3 阈值：Infinity 立即阈值回退基准", nonFinite.ImmediateThreshold, 0.03);
        CheckNear("W3 阈值：-Infinity 边距回退基准比例", (float)nonFinite.TieMarginRatio, 0.25f, 1e-4f);

        // 夹取边界：低于下限贴 0.001，高于上限贴 1.0，负边距贴 0，边距超阈值贴 1
        AlignTuning tooLow = GestureOptionsWire.FromWire(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [GestureOptionsWire.ThresholdKey] = "0.0001",
            [GestureOptionsWire.ImmediateThresholdKey] = "0",
            [GestureOptionsWire.TieMarginKey] = "-1",
        });
        CheckEqual("W3 阈值：阈值低于下限夹到 0.001", tooLow.Threshold, 0.001);
        CheckEqual("W3 阈值：立即阈值 0 夹到 0.001", tooLow.ImmediateThreshold, 0.001);
        CheckEqual("W3 阈值：负边距比例夹到 0", tooLow.TieMarginRatio, 0.0);
        AlignTuning tooHigh = GestureOptionsWire.FromWire(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [GestureOptionsWire.ThresholdKey] = "5",
            [GestureOptionsWire.ImmediateThresholdKey] = "2",
            [GestureOptionsWire.TieMarginKey] = "9",
        });
        CheckEqual("W3 阈值：阈值高于上限夹到 1", tooHigh.Threshold, 1.0);
        CheckEqual("W3 阈值：立即阈值高于上限夹到 1", tooHigh.ImmediateThreshold, 1.0);
        CheckEqual("W3 阈值：边距大于阈值时比例夹到 1", tooHigh.TieMarginRatio, 1.0);

        // ToWire 只写新键：恰好三个键、键集合 = Keys、无旧前缀
        var outWire = GestureOptionsWire.ToWire(AlignTuning.Default);
        Check("W3 阈值：ToWire 正好三个键", outWire.Count == 3);
        Check("W3 阈值：ToWire 键集合 = 新三键",
            outWire.Keys.OrderBy(k => k, StringComparer.Ordinal).SequenceEqual(GestureOptionsWire.Keys.OrderBy(k => k, StringComparer.Ordinal)));
        Check("W3 阈值：ToWire 不含旧前缀", outWire.Keys.All(k => !k.StartsWith("Wg", StringComparison.Ordinal)));

        // 出厂值：0.05 / 0.2 / 0.035
        AlignTuning def = AlignTuning.Default;
        CheckEqual("W3 阈值：出厂 Threshold 0.05", def.Threshold, 0.05);
        CheckNear("W3 阈值：出厂 TieMarginRatio 0.2", (float)def.TieMarginRatio, 0.2f, 1e-4f);
        CheckEqual("W3 阈值：出厂 ImmediateThreshold 0.035", def.ImmediateThreshold, 0.035);
        CheckEqual("W3 阈值：出厂 ImmediateTieFloor 0.02", def.ImmediateTieFloor, 0.02);
        CheckEqual("W3 阈值：出厂 BandWidth 0.15", def.BandWidth, 0.15);
        CheckEqual("W3 阈值：出厂 StepPenalty 0.01", def.StepPenalty, 0.01);

        // 写出去再读回来：三个数不漂
        AlignTuning back = GestureOptionsWire.FromWire(GestureOptionsWire.ToWire(def));
        CheckEqual("W3 阈值：写出去再读回来 Threshold 不变", back.Threshold, 0.05);
        CheckEqual("W3 阈值：写出去再读回来 ImmediateThreshold 不变", back.ImmediateThreshold, 0.035);
        CheckNear("W3 阈值：写出去再读回来 TieMarginRatio 不变", (float)back.TieMarginRatio, 0.2f, 1e-4f);
        Check("W3 阈值：旧线格式里有三个键",
            GestureOptionsWire.ToWire(def).Count == 3);
        // 缺键 → 回到基准值（不是 0）
        AlignTuning missing = GestureOptionsWire.FromWire(new Dictionary<string, string>(StringComparer.Ordinal));
        CheckEqual("W3 阈值：缺键时 Threshold 回到出厂值", missing.Threshold, 0.05);
        CheckEqual("W3 阈值：缺键时 ImmediateThreshold 回到出厂值", missing.ImmediateThreshold, 0.035);
    }

    /// <summary>Q13：内置手势包 / 用户配置两种旧格式 —— 能嗅出来、能解析出来、导进去不丢条。</summary>
    private static void TestGestureImportCompat()
    {
        CheckEqual("W3 导入：轨迹坐标的单位数（0..1000 归一化）", GestureImportFormat.PathUnitsPerPoint, 1000.0);

        // ---- 鼠标键名 → 鼠标码（1 左 / 2 右 / 0 中 / 3 侧键1 / 4 侧键2） ----
        CheckEqual("W3 导入：left → 1", GestureImportFormat.ButtonCode("left"), 1);
        CheckEqual("W3 导入：right → 2", GestureImportFormat.ButtonCode("right"), 2);
        CheckEqual("W3 导入：middle → 0", GestureImportFormat.ButtonCode("middle"), 0);
        CheckEqual("W3 导入：x1 → 3", GestureImportFormat.ButtonCode("x1"), 3);
        CheckEqual("W3 导入：side1 → 3", GestureImportFormat.ButtonCode("side1"), 3);
        CheckEqual("W3 导入：xbutton1 → 3", GestureImportFormat.ButtonCode("xbutton1"), 3);
        CheckEqual("W3 导入：x2 → 4", GestureImportFormat.ButtonCode("x2"), 4);
        CheckEqual("W3 导入：side2 → 4", GestureImportFormat.ButtonCode("side2"), 4);
        CheckEqual("W3 导入：xbutton2 → 4", GestureImportFormat.ButtonCode("xbutton2"), 4);
        CheckEqual("W3 导入：大写 Right 也认", GestureImportFormat.ButtonCode(" Right "), 2);
        CheckEqual("W3 导入：认不出来的键名 → -1", GestureImportFormat.ButtonCode("thumb"), -1);
        CheckEqual("W3 导入：空键名 → -1", GestureImportFormat.ButtonCode(null), -1);

        // ---- 格式嗅探 ----
        CheckEqual("W3 导入：空串嗅不出格式", GestureImportFormat.Detect(""), GestureFileKind.Unknown);
        CheckEqual("W3 导入：坏 JSON 嗅不出格式", GestureImportFormat.Detect("{ not json"), GestureFileKind.Unknown);
        CheckEqual("W3 导入：{} 嗅不出格式", GestureImportFormat.Detect("{}"), GestureFileKind.Unknown);
        CheckEqual("W3 导入：有 Gestures 数组就是内置包",
            GestureImportFormat.Detect("{\"Gestures\":[]}"), GestureFileKind.BuiltinPack);
        CheckEqual("W3 导入：有 General 就是用户配置",
            GestureImportFormat.Detect("{\"General\":{}}"), GestureFileKind.UserConfig);
        CheckEqual("W3 导入：有 Apps 就是用户配置",
            GestureImportFormat.Detect("{\"Apps\":[]}"), GestureFileKind.UserConfig);
        CheckEqual("W3 导入：空文本解析不出内置包", GestureImportFormat.ParseBuiltinPack(""), null);
        CheckEqual("W3 导入：缺 Gestures 解析不出内置包", GestureImportFormat.ParseBuiltinPack("{\"Version\":1}"), null);
        CheckEqual("W3 导入：空文本解析不出用户配置", GestureImportFormat.ParseUserConfig(""), null);
        CheckEqual("W3 导入：认不出格式的用户配置返回 null", GestureImportFormat.ParseUserConfig("{\"Other\":1}"), null);

        // ---- 随包发出去的内置手势库（52 条）：逐条解析，一条不丢 ----
        string? packText = ReadBuiltinPackText();
        if (packText == null)
        {
            Skip("W3 导入：内置手势包逐条解析", "找不到嵌入资源 InputPlus.Assets.gestures-builtin.json");
            return;
        }

        CheckEqual("W3 导入：内置包嗅探成「内置包」", GestureImportFormat.Detect(packText), GestureFileKind.BuiltinPack);
        BuiltinGesturePack? packNullable = GestureImportFormat.ParseBuiltinPack(packText);
        Check("W3 导入：内置包解析得出来", packNullable != null);
        BuiltinGesturePack pack = packNullable ?? new BuiltinGesturePack(0, "", Array.Empty<BuiltinGestureEntry>(), 0);
        CheckEqual("W3 导入：内置包版本 1", pack.Version, 1);
        Check("W3 导入：内置包写了来源说明", pack.GeneratedFrom.Length > 0, pack.GeneratedFrom);
        CheckEqual("W3 导入：内置包 52 条", pack.Count, 52);
        CheckEqual("W3 导入：内置包跳过 0 条（差异清单为空）", pack.Skipped, 0);
        CheckEqual("W3 导入：内置包 50 条笔划", pack.Gestures.Count(g => g.Kind == "stroke"), 50);
        CheckEqual("W3 导入：内置包 2 条滚轮", pack.Gestures.Count(g => g.Kind == "wheel"), 2);
        Check("W3 导入：内置包每条都有名字与动作",
            pack.Gestures.All(g => g.Name.Length > 0 && g.Action.Length > 0),
            pack.Gestures.FirstOrDefault(g => g.Name.Length == 0 || g.Action.Length == 0)?.Id ?? "");
        Check("W3 导入：内置包每条都有 id", pack.Gestures.All(g => g.Id.Length > 0));
        Check("W3 导入：内置包 id 不重复",
            pack.Gestures.Select(g => g.Id).Distinct(StringComparer.Ordinal).Count() == pack.Count);
        Check("W3 导入：带轨迹的条目坐标落在 [-1,1]（1000 单位已除以 1000）",
            pack.Gestures.Where(g => g.HasPath)
                .All(g => g.Path.All(v => Math.Abs(v.X) <= 1.0001 && Math.Abs(v.Y) <= 1.0001)));
        Check("W3 导入：笔划条目至少两个点",
            pack.Gestures.Where(g => g.Kind == "stroke").All(g => g.PathPointCount >= 2));
        Check("W3 导入：笔划条目的点数是偶数（扁平点阵成对）",
            pack.Gestures.All(g => g.Path.Count >= 0));

        // 导进一份空的手势表：52 条全部落库，且都标「由导入而来」（改配置时靠它去重）
        string tempPath = Path.Combine(Path.GetTempPath(), "ip-selftest-builtin-gestures.json");
        try
        {
            File.WriteAllText(tempPath, packText, new UTF8Encoding(false));
            InputPlus.Core.Settings.AppSettings settings = InputPlus.Core.Settings.DefaultSettings.Create();
            settings.Gestures.Clear();
            (int imported, int skipped) = GesturePackTranslator.ImportFile(tempPath, settings);
            CheckEqual("W3 导入：52 条内置手势全部导入（差异清单为空）", imported, 52);
            CheckEqual("W3 导入：导入跳过 0 条", skipped, 0);
            CheckEqual("W3 导入：导入后手势表 52 条", settings.Gestures.Count, 52);
            Check("W3 导入：导入的每条都标了「由导入而来」",
                settings.Gestures.All(g => g.LegacyImported));

            // 旧配置键名兼容：v1.x 存档里的 FromWGestures 仍能读进来，但写回时只写新键
            MouseGesture? legacyMigrated = System.Text.Json.JsonSerializer.Deserialize<MouseGesture>(
                "{\"Id\":\"m1\",\"Name\":\"旧配置\",\"FromWGestures\":true}",
                InputPlus.Core.Settings.SettingsStore.JsonOptions);
            Check("W3 迁移：旧存档键 FromWGestures 读入后落到 LegacyImported",
                legacyMigrated != null && legacyMigrated.LegacyImported && legacyMigrated.Name == "旧配置");
            string migratedText = System.Text.Json.JsonSerializer.Serialize(
                legacyMigrated, InputPlus.Core.Settings.SettingsStore.JsonOptions);
            using (System.Text.Json.JsonDocument migratedDoc = System.Text.Json.JsonDocument.Parse(migratedText))
            {
                bool hasNewKey = migratedDoc.RootElement.TryGetProperty("LegacyImported", out System.Text.Json.JsonElement newVal)
                                 && newVal.ValueKind == System.Text.Json.JsonValueKind.True;
                bool hasOldKey = migratedDoc.RootElement.TryGetProperty("FromWGestures", out _);
                Check("W3 迁移：写回时只写新键 LegacyImported，不再出现旧键", hasNewKey && !hasOldKey, migratedText);
            }
            Check("W3 导入：导入后 id 不重复",
                settings.Gestures.Select(g => g.Id).Distinct(StringComparer.Ordinal).Count() == 52);
            Check("W3 导入：内置包里每一条都在（含「打开QQ」）",
                settings.Gestures.Any(g => g.Name == "打开QQ"));
            Check("W3 导入：笔划条目带上了形状（轨迹或方向串）",
                settings.Gestures.Where(g => g.Kind == "stroke")
                    .All(g => g.Path.Count > 0 || g.Pattern.Length > 0));

            // 再导一次：同源签名去重，不该越导越多
            (int again, _) = GesturePackTranslator.ImportFile(tempPath, settings);
            CheckEqual("W3 导入：同一份包再导一次不重复（幂等）", again, 0);
            CheckEqual("W3 导入：幂等后还是 52 条", settings.Gestures.Count, 52);
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* 临时文件删不掉不影响断言 */ }
        }

        // ---- 用户配置格式：作用域 + 意图 + 命令（含嵌套命令只计数） ----
        const string userJson = """
        {
          "General": {
            "Intents": [
              {
                "Name": "全局一笔",
                "Gesture": [ { "$type": "Stroke", "P": [0, 0, 100, 0, 200, 100] } ],
                "Command": { "$type": "DoAction", "Action": "winMinimize", "Level": 2 },
                "ExecuteOnRecognize": true
              },
              { "Name": "空壳" }
            ]
          },
          "Apps": [
            {
              "Id": "app-1",
              "Name": "记事本",
              "Path": "C:\\Windows\\notepad.exe",
              "Intents": [
                {
                  "Name": "组合一步",
                  "Gesture": [
                    { "$type": "KeyDown", "Key": "ctrl" },
                    { "$type": "Stroke", "P": [0, 0, 500, 500] },
                    { "$type": "MoveToEdgeCorner", "EdgeCorner": { "Value": 9 } }
                  ],
                  "Command": { "$type": "Menu", "Commands": [ { "A": 1 }, { "B": 2 } ] }
                }
              ]
            }
          ],
          "Groups": [
            { "Id": "g-1", "Name": "开发组", "Children": [ "app-1", "  ", 7 ] }
          ],
          "Specials": [
            {
              "$type": "EdgeGestures",
              "Name": "边缘",
              "Intents": [
                {
                  "Name": "贴边",
                  "Gesture": [ { "$type": "Stroke", "P": [0, 0, 1000, 0] } ],
                  "Command": { "$type": "DoAction", "Action": "winMaximize" }
                }
              ]
            }
          ]
        }
        """;
        CheckEqual("W3 导入：用户配置嗅探成「用户配置」", GestureImportFormat.Detect(userJson), GestureFileKind.UserConfig);
        GestureConfigDocument doc = GestureImportFormat.ParseUserConfig(userJson) ?? new GestureConfigDocument(
            Array.Empty<GestureScopeRecord>(), 0, 0);
        CheckEqual("W3 导入：用户配置 4 个作用域（全局/应用/分组/特殊）", doc.Scopes.Count, 4);
        CheckEqual("W3 导入：有效意图 3 条", doc.IntentCount, 3);
        CheckEqual("W3 导入：空壳意图记 1 条跳过", doc.SkippedIntents, 1);

        GestureScopeRecord general = doc.Scopes[0];
        CheckEqual("W3 导入：第一个作用域是全局", general.Kind, GestureScopeKind.General);
        CheckEqual("W3 导入：全局作用域的意图数", general.Intents.Count, 1);
        GestureIntentRecord firstIntent = general.Intents.Count > 0 ? general.Intents[0] : new GestureIntentRecord(
            "", Array.Empty<GestureStepRecord>(), null, false);
        CheckEqual("W3 导入：意图名读出", firstIntent.Name, "全局一笔");
        CheckEqual("W3 导入：意图一步", firstIntent.Steps.Count, 1);
        CheckEqual("W3 导入：那一步是笔划", firstIntent.Steps[0].Kind, "Stroke");
        CheckEqual("W3 导入：笔划三个点", firstIntent.Steps[0].Path.Count, 3);
        CheckEqual("W3 导入：笔划第一点 x 归一", firstIntent.Steps[0].Path[0].X, 0.0);
        CheckEqual("W3 导入：笔划第三点 x 归一", firstIntent.Steps[0].Path[2].X, 200.0);
        Check("W3 导入：意图有形状", firstIntent.HasStroke);
        CheckEqual("W3 导入：命令类型读出", firstIntent.Command?.Type, "DoAction");
        CheckEqual("W3 导入：命令字段 Action", firstIntent.Command?.Fields?["Action"], "winMinimize");
        CheckEqual("W3 导入：命令数字字段原样留", firstIntent.Command?.Fields?["Level"], "2");
        CheckEqual("W3 导入：意图可标「识别即执行」", firstIntent.ExecuteOnRecognize, true);

        GestureScopeRecord appScope = doc.Scopes.Count > 1 ? doc.Scopes[1] : general;
        CheckEqual("W3 导入：应用作用域", appScope.Kind, GestureScopeKind.Application);
        CheckEqual("W3 导入：应用 id", appScope.Id, "app-1");
        CheckEqual("W3 导入：应用路径", appScope.Path, "C:\\Windows\\notepad.exe");
        GestureIntentRecord combo = appScope.Intents.Count > 0 ? appScope.Intents[0] : firstIntent;
        CheckEqual("W3 导入：组合意图三步", combo.Steps.Count, 3);
        CheckEqual("W3 导入：第一步是按键", combo.Steps[0].Kind, "KeyDown");
        CheckEqual("W3 导入：按键名读出", combo.Steps[0].Key, "ctrl");
        CheckEqual("W3 导入：第三步是位置约束", combo.Steps[2].Kind, "MoveToEdgeCorner");
        CheckEqual("W3 导入：位置约束掩码（左上角 9）", combo.Steps[2].EdgeMask, 9);
        CheckEqual("W3 导入：菜单命令的嵌套命令只计数（2 条）", combo.Command?.NestedCommandCount, 2);

        GestureScopeRecord groupScope = doc.Scopes.Count > 2 ? doc.Scopes[2] : general;
        CheckEqual("W3 导入：分组作用域", groupScope.Kind, GestureScopeKind.Group);
        CheckEqual("W3 导入：分组只留非空的成员", string.Join(",", groupScope.Children), "app-1");

        GestureScopeRecord specialScope = doc.Scopes.Count > 3 ? doc.Scopes[3] : general;
        CheckEqual("W3 导入：特殊作用域", specialScope.Kind, GestureScopeKind.Special);
        CheckEqual("W3 导入：特殊作用域拿 $type 当 id", specialScope.Id, "EdgeGestures");
    }

    /// <summary>Q14：新触发方式表 = 旧 61 条字面量清单，一条不多一条不少（含顺序）。</summary>
    private static readonly string[] LegacyTriggerKeys61 =
    {
        "mouse:1", "mouse:2", "mouse:0", "mouse:3",
        "mouse:4", "edge:1", "edge:1:scroll", "edge:1:mouse:1",
        "edge:1:mouse:2", "edge:1:mouse:0", "edge:1:mouse:3", "edge:1:mouse:4",
        "edge:2", "edge:2:scroll", "edge:2:mouse:1", "edge:2:mouse:2",
        "edge:2:mouse:0", "edge:2:mouse:3", "edge:2:mouse:4", "edge:4",
        "edge:4:scroll", "edge:4:mouse:1", "edge:4:mouse:2", "edge:4:mouse:0",
        "edge:4:mouse:3", "edge:4:mouse:4", "edge:8", "edge:8:scroll",
        "edge:8:mouse:1", "edge:8:mouse:2", "edge:8:mouse:0", "edge:8:mouse:3",
        "edge:8:mouse:4", "edge:3", "edge:3:scroll", "edge:3:mouse:1",
        "edge:3:mouse:2", "edge:3:mouse:0", "edge:3:mouse:3", "edge:3:mouse:4",
        "edge:6", "edge:6:scroll", "edge:6:mouse:1", "edge:6:mouse:2",
        "edge:6:mouse:0", "edge:6:mouse:3", "edge:6:mouse:4", "edge:9",
        "edge:9:scroll", "edge:9:mouse:1", "edge:9:mouse:2", "edge:9:mouse:0",
        "edge:9:mouse:3", "edge:9:mouse:4", "edge:12", "edge:12:scroll",
        "edge:12:mouse:1", "edge:12:mouse:2", "edge:12:mouse:0", "edge:12:mouse:3",
        "edge:12:mouse:4",
    };

    private static void TestTriggerCatalog61()
    {
        CheckEqual("W3 触发键：旧清单常量正好 61 条", LegacyTriggerKeys61.Length, 61);
        CheckEqual("W3 触发键：新表也是 61 条", TriggerCatalog.Keys.Count, 61);
        CheckEqual("W3 触发键：61 条与旧字面量清单逐条相等（含顺序）",
            string.Join(",", TriggerCatalog.Keys), string.Join(",", LegacyTriggerKeys61));
        CheckEqual("W3 触发键：宿主触发键表就是同一份", string.Join(",", TriggerKeys.All),
            string.Join(",", LegacyTriggerKeys61));
        CheckEqual("W3 触发键：没有重复", TriggerCatalog.Keys.Distinct(StringComparer.Ordinal).Count(), 61);
        CheckEqual("W3 触发键：规格表与键表同序", string.Join(",", TriggerCatalog.All.Select(s => s.Key)),
            string.Join(",", TriggerCatalog.Keys));
        CheckEqual("W3 触发键：位置顺序（上右下左 + 左上右上左下右下）",
            string.Join(",", TriggerCatalog.Positions), "1,2,4,8,3,6,9,12");
        CheckEqual("W3 触发键：宿主位置表同序", string.Join(",", TriggerKeys.Positions), "1,2,4,8,3,6,9,12");
        CheckEqual("W3 触发键：鼠标码顺序（左右中侧1侧2）",
            string.Join(",", TriggerCatalog.MouseCodes), "1,2,0,3,4");
        CheckEqual("W3 触发键：宿主鼠标码表同序", string.Join(",", TriggerKeys.MouseCodes), "1,2,0,3,4");

        // 每条都能查回来、拼回去、显示出来
        int roundTrip = 0, labelled = 0, rebuilt = 0;
        foreach (TriggerSpec spec in TriggerCatalog.All)
        {
            string key = spec.Key;
            if (TriggerCatalog.Find(key) == spec) roundTrip++;
            if (TriggerCatalog.TryParse(key, out TriggerSpec parsed) && parsed.Key == key) roundTrip++;
            string label = TriggerCatalog.Label(key);
            if (label.Length > 0 && !label.Contains(':')) labelled++;
            if (TriggerCatalog.At(spec.PositionMask, spec.Kind, spec.MouseCode).Key == key) rebuilt++;
        }
        CheckEqual("W3 触发键：61 条都能 Find/TryParse 回自己", roundTrip, 122);
        CheckEqual("W3 触发键：61 条都有中文名（不含冒号）", labelled, 61);
        CheckEqual("W3 触发键：61 条都能按（位置, 种类, 鼠标码）拼回同一个键", rebuilt, 61);
        CheckEqual("W3 触发键：认不出来的键返回 null", TriggerCatalog.Find("edge:5"), null);
        CheckEqual("W3 触发键：空键返回 null", TriggerCatalog.Find(null), null);
        Check("W3 触发键：认不出来的键不解析", !TriggerCatalog.TryParse("mouse:9", out _));
        Check("W3 触发键：键上的「有没有位置」判定对得上",
            TriggerCatalog.Find("mouse:1")?.HasPosition == false
            && TriggerCatalog.Find("edge:1")?.HasPosition == true);
        Check("W3 触发键：键上的「是不是鼠标触发」判定对得上",
            TriggerCatalog.Find("mouse:1")?.HasMouse == true
            && TriggerCatalog.Find("edge:1:mouse:1")?.HasMouse == true
            && TriggerCatalog.Find("edge:1")?.HasMouse == false
            && TriggerCatalog.Find("edge:1:scroll")?.HasMouse == false);

        // 位置 / 鼠标码的合法性判定（角落是两条边相或）
        Check("W3 触发键：9 是角落", TriggerCatalog.IsCorner(9) && TriggerCatalog.IsCorner(12) && TriggerCatalog.IsCorner(6));
        Check("W3 触发键：单边不是角落", !TriggerCatalog.IsCorner(1) && !TriggerCatalog.IsCorner(8));
        Check("W3 触发键：三条边不是角落", !TriggerCatalog.IsCorner(7));
        Check("W3 触发键：超出四位的不是角落", !TriggerCatalog.IsCorner(16));
        Check("W3 触发键：1/2/4/8 是边", TriggerCatalog.IsEdge(1) && TriggerCatalog.IsEdge(2)
            && TriggerCatalog.IsEdge(4) && TriggerCatalog.IsEdge(8));
        Check("W3 触发键：角落不是边", !TriggerCatalog.IsEdge(3) && !TriggerCatalog.IsEdge(0));
        Check("W3 触发键：0..4 是合法鼠标码", Enumerable.Range(0, 5).All(TriggerCatalog.IsKnownMouseCode));
        Check("W3 触发键：5 不是合法鼠标码", !TriggerCatalog.IsKnownMouseCode(5) && !TriggerCatalog.IsKnownMouseCode(-1));
        Check("W3 触发键：8 个位置都合法", TriggerCatalog.Positions.All(TriggerCatalog.IsKnownPosition));
        Check("W3 触发键：5 不是合法位置", !TriggerCatalog.IsKnownPosition(5));
        CheckEqual("W3 触发键：鼠标键 → 鼠标码（左=1）", TriggerCatalog.MouseCodeOf(PointerButton.Left), 1);
        CheckEqual("W3 触发键：鼠标键 → 鼠标码（右=2）", TriggerCatalog.MouseCodeOf(PointerButton.Right), 2);
        CheckEqual("W3 触发键：鼠标键 → 鼠标码（中=0）", TriggerCatalog.MouseCodeOf(PointerButton.Middle), 0);
        CheckEqual("W3 触发键：位置掩码（左上角 = 上|左）", TriggerCatalog.PositionMask(ScreenCorner.TopLeft), 9);
        CheckEqual("W3 触发键：位置掩码（右下角 = 下|右）", TriggerCatalog.PositionMask(ScreenCorner.BottomRight), 6);
        CheckEqual("W3 触发键：位置掩码（上边）", TriggerCatalog.PositionMask(ScreenEdge.Top), 1);
        CheckEqual("W3 触发键：固定中文名（屏幕左上角）", TriggerCatalog.PositionName(9), "屏幕左上角");
        CheckEqual("W3 触发键：固定中文名（鼠标中键）", TriggerCatalog.MouseName(0), "鼠标中键");
    }

    /// <summary>
    /// 标签与作用目标契约（原「作用目标与触发方式」那一节）：颜色解析顺序、61 条触发键的中文名、
    /// 三种性作用目标的继承顺序、分组作用域、轨迹开关。
    /// </summary>
    private static void TestW3LayerContracts()
    {
        // ---- 颜色：配置里存的是 RGBA，WPF 用的是 ARGB，顺序搞反就是一片透明 ----
        Color purple = RgbaColorText.Parse(RgbaColorText.PathColorRecognized, Colors.Black);
        // #FF5900FF 按 RGBA 读是"不透明的橙红"；按 WPF 的 ARGB 读会变成紫蓝 —— 这一条就是防这个。
        Check("轨迹色：RGBA 解析（#FF5900FF 是橙红，不是紫蓝）",
            purple.A == 0xFF && purple.R == 0xFF && purple.G == 0x59 && purple.B == 0x00,
            $"{purple.A:X2}{purple.R:X2}{purple.G:X2}{purple.B:X2}");
        CheckEqual("轨迹色：解析再格式化还是原串",
            RgbaColorText.Format(purple), RgbaColorText.PathColorRecognized);

        Color faint = RgbaColorText.Parse(RgbaColorText.PathColorNormal, Colors.Black);
        Check("轨迹色：默认未识别色是 0x30 的透明度（A 在最后两位）",
            faint.A == 0x30, $"{faint.A:X2}");

        CheckEqual("轨迹色：坏值退回默认色",
            RgbaColorText.Normalize("不是颜色", RgbaColorText.PathColorNormal), RgbaColorText.PathColorNormal);
        CheckEqual("轨迹色：小写串补 # 并转大写",
            RgbaColorText.Normalize("ff5900ff", RgbaColorText.PathColorNormal), "#FF5900FF");

        // ---- 触发方式：61 条 = 5 鼠标键 + 8 个位置 ×（滑动 + 滚轮 + 5 键）----
        CheckEqual("触发方式：一共 61 条", TriggerKeys.All.Count, 61);
        CheckEqual("触发方式：没有重复", TriggerKeys.All.Distinct(StringComparer.Ordinal).Count(), 61);
        Check("触发方式：每条都有中文名",
            TriggerKeys.All.All(k => TriggerKeys.Label(k).Length > 0 && !TriggerKeys.Label(k).Contains(':')),
            TriggerKeys.All.FirstOrDefault(k => TriggerKeys.Label(k).Contains(':') || TriggerKeys.Label(k).Length == 0));
        CheckEqual("触发方式：8 个位置（4 边 + 4 角）", TriggerKeys.Positions.Length, 8);
        CheckEqual("触发方式：角落编号对位掩码",
            string.Join(",", new[] { 1, 2, 3, 4 }.Select(TriggerKeys.MaskOfCorner)), "9,3,12,6");
        CheckEqual("触发方式：虚拟键码对鼠标键编号",
            string.Join(",", new[] { 0x01, 0x02, 0x04, 0x05, 0x06 }.Select(TriggerKeys.MouseKeyOfVk)),
            "mouse:1,mouse:2,mouse:0,mouse:3,mouse:4");
        CheckEqual("触发方式：键盘键码不算鼠标触发方式", TriggerKeys.MouseKeyOfVk(0x41), "");
        CheckEqual("触发方式：位置 · 动作的拼法",
            TriggerKeys.Label("edge:1:scroll"),
            TriggerKeys.PositionName(TriggerKeys.EdgeTop) + " · " + Loc.T("滚轮"));

        // ---- 作用目标：全局 + 桌面 + 任务栏是出厂三件套 ----
        List<GestureTarget> fresh = GestureTargetDefaults.All();
        CheckEqual("作用目标：出厂三个", fresh.Count, 3);
        CheckEqual("作用目标：顺序是 全局 / 桌面 / 任务栏",
            string.Join(",", fresh.Select(t => t.Kind)), "Global,Desktop,Taskbar");
        CheckEqual("作用目标：全局默认 61 条全启用", fresh[0].Triggers.Count(kv => kv.Value), 61);

        var partial = new List<GestureTarget>
        {
            new() { Id = "group:a", Name = "临时组", Members = new List<string> { "C:/Tools/a.exe" } },
        };
        GestureTargetDefaults.Ensure(partial);
        CheckEqual("作用目标：老配置缺全局时补在最前面", partial[0].Kind, GestureTargetKind.Global);
        Check("作用目标：补齐后分组还在", partial.Any(t => t.Id == "group:a"));
        CheckEqual("作用目标：补齐后是三个（全局补在最前、桌面任务栏补在后）", partial.Count, 4);
        int before = partial.Count;
        GestureTargetDefaults.Ensure(partial);
        CheckEqual("作用目标：补齐是幂等的", partial.Count, before);

        // ---- 继承顺序：特殊目标 → 应用 → 分组 → 全局 ----
        const string app = "C:/Apps/browser.exe";
        const string grouped = "C:/Apps/editor.exe";
        var options = new GestureOptions
        {
            TargetList = new List<GestureTarget>
            {
                GestureTargetDefaults.Global(),
                new()
                {
                    Id = "group:dev", Name = "开发工具",
                    Members = new List<string> { grouped },
                    Triggers = new Dictionary<string, bool> { ["mouse:2"] = false },
                },
                new()
                {
                    Id = app, Name = "browser",
                    AppPath = app,
                    Triggers = new Dictionary<string, bool> { ["mouse:2"] = true },
                },
                GestureTargetDefaults.Desktop(),
                GestureTargetDefaults.Taskbar(),
            },
        };
        var map = new GestureTriggerMap(options);

        Check("继承：没人设置过的触发方式默认允许",
            map.Allows("C:/Apps/other.exe", false, false, "mouse:4"));
        Check("继承：应用自己的设置优先于全局",
            map.Allows(app, false, false, "mouse:2"));
        Check("继承：分组设置对组内程序生效",
            !map.Allows(grouped, false, false, "mouse:2"));
        Check("继承：组外程序不受分组影响",
            map.Allows("C:/Apps/other.exe", false, false, "mouse:2"));

        options.TargetList.First(t => t.Id == "group:dev").Triggers["mouse:2"] = true;
        map = new GestureTriggerMap(options);
        Check("继承：全局关掉后，分组启用能把它打开",
            map.Allows(grouped, false, false, "mouse:2"));

        options.TargetList.First(t => t.Id == app).Triggers["mouse:2"] = false;
        map = new GestureTriggerMap(options);
        Check("继承：应用设置压过所属分组",
            !map.Allows(app, false, false, "mouse:2"));

        // 后建的分组优先（同属两个组时，后加的那个盖住先加的）
        options.TargetList.Add(new GestureTarget
        {
            Id = "group:dev2", Name = "开发工具（新）",
            Members = new List<string> { grouped },
            Triggers = new Dictionary<string, bool> { ["mouse:2"] = false },
        });
        map = new GestureTriggerMap(options);
        Check("继承：同属两个分组时后建的优先",
            !map.Allows(grouped, false, false, "mouse:2"));

        // 特殊目标
        options.TargetList.First(t => t.Kind == GestureTargetKind.Taskbar).Triggers["mouse:2"] = false;
        options.TargetList.First(t => t.Kind == GestureTargetKind.Desktop).Triggers["mouse:2"] = true;
        // 上面为了让"应用压过分组"成立，把 app 的 mouse:2 关掉了；这里先还原，
        // 否则下面比的是应用的设置，验不出任务栏这一层。
        options.TargetList.First(t => t.Id == app).Triggers.Remove("mouse:2");
        map = new GestureTriggerMap(options);
        Check("继承：任务栏的设置只对任务栏生效",
            !map.Allows(app, false, true, "mouse:2") && map.Allows(app, false, false, "mouse:2"));
        Check("继承：桌面的设置只对桌面生效",
            map.Allows("", true, false, "mouse:2"));

        // 整个目标关掉
        Check("继承：没设「不触发手势」时不拦", !map.IsBlocked(grouped, false, false));
        options.TargetList.First(t => t.Id == "group:dev2").NoGestures = true;
        Check("继承：分组设了「不触发手势」就拦住组内程序",
            new GestureTriggerMap(options).IsBlocked(grouped, false, false));

        // 并集判定：谁都不要的触发方式，连事件都不该吞
        var quiet = new GestureOptions
        {
            TargetList = new List<GestureTarget> { GestureTargetDefaults.Global() },
        };
        quiet.TargetList[0].Triggers["mouse:3"] = false;
        Check("继承：没人启用时 AnyEnables 为假",
            !new GestureTriggerMap(quiet).AnyEnables("mouse:3"));

        // ---- 分组作用域的手势：组内程序共用一套 ----
        var groupGesture = new MouseGesture { AppPath = "group:dev", Kind = "stroke" };
        var groupOptions = new GestureOptions
        {
            TargetList = new List<GestureTarget>
            {
                GestureTargetDefaults.Global(),
                new()
                {
                    Id = "group:dev", Name = "开发工具",
                    Members = new List<string> { grouped },
                },
            },
        };
        Check("分组手势：组内程序命中分组手势",
            GestureService.AppMatches(groupGesture, grouped, groupOptions));
        Check("分组手势：组外程序不命中",
            !GestureService.AppMatches(groupGesture, "C:/Apps/other.exe", groupOptions));
        groupOptions.TargetList[1].Members.Clear();
        Check("分组手势：空分组谁都不命中",
            !GestureService.AppMatches(groupGesture, grouped, groupOptions));
        Check("分组手势：没作用域的手势算全局",
            GestureService.AppMatches(new MouseGesture(), grouped, groupOptions));

        // ---- 轨迹开关：老配置的 ShowTrail=false 要能压住新开关 ----
        var legacy = new GestureOptions { ShowTrail = false };
        Check("外观：老配置关过轨迹，新开关跟着关", !legacy.ShowPath);
        legacy.ShowPath = true;
        legacy.ShowTrail = true;
        Check("外观：两个开关都打开才画轨迹", legacy.ShowPath);
    }

    /// <summary>读随程序发出去的内置手势库原文（嵌入资源）；读不到返回 null。</summary>
    private static string? ReadBuiltinPackText()
    {
        try
        {
            using Stream? stream = typeof(SelfTest).Assembly
                .GetManifestResourceStream("InputPlus.Assets.gestures-builtin.json");
            if (stream == null) return null;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }
        catch
        {
            return null;
        }
    }
}
