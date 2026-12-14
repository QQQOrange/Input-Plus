using System;
using System.Linq;
using System.Reflection;

namespace InputPlus;

/// <summary>
/// 自检：按键映射页顶部搜索的**范围**（TD-03，2026-12-14）。
///
/// 用户看到的症状：左上角选着「窗口功能」，在顶部搜「贴左」，弹层里冒出来的却是
/// 「文本编辑」里的贴左。原因是那一页有两个互不相干的分类真值 ——
/// 页面分类下拉（`CategoryBox`）一个，搜索框自带的分类下拉（`SearchField.SelectedTag`）另一个，
/// 后者默认「全部」，于是"先筛分类再搜"实际只筛了一半。
///
/// 修法定的是**只留一个真值**：搜索范围 = 页面分类（`KeysView.SelectedCategory`），
/// 搜索框自己的分类下拉不再装（`BuildSearchCategories` 已删）。
///
/// 这一组只验能被纯函数断言的判据 + 两条接线：
///   · 判据：`BindingHaystack` / `HaystackMatches`（主查询与"别处有几条"共用同一份）；
///   · 接线①：`AddCategoryBlockedHint` 在没有宿主时**不许**往弹层里塞假行
///     （没宿主 = 自检/渲染场景，塞一条空行会让 `ActivateHit` 去跳一个空键）；
///   · 接线②：提示行点下去不许抛（它是"说明"不是"候选"）。
/// </summary>
public static partial class SelfTest
{
    private static void TestKeysSearchFollowsCategory()
    {
        Section("按键映射页：搜索范围跟着分类下拉");

        // ---- 判据：haystack 组成 ----
        string stack = UI.Views.KeysView.BindingHaystack(
            "Win + ←", "win+left", "窗口贴左", null, null);

        Check("绑定搜索：键名进搜索文本", UI.Views.KeysView.HaystackMatches(stack, "win"));
        Check("绑定搜索：内部 combo id 进搜索文本", UI.Views.KeysView.HaystackMatches(stack, "left"));
        Check("绑定搜索：功能说明进搜索文本", UI.Views.KeysView.HaystackMatches(stack, "贴左"));
        Check("绑定搜索：没有备注/参数时不拼出 \"null\"",
            !UI.Views.KeysView.HaystackMatches(stack, "null"), stack.Replace("\n", "\\n"));

        // 备注、参数（网址 / 程序路径）也要能搜到 —— 这是"记得住微信记不住键"的那条路
        string withArgs = UI.Views.KeysView.BindingHaystack(
            "Ctrl + W", "ctrl+w", "打开应用", "平时用这个", @"C:\Program Files\WeChat\WeChat.exe");
        Check("绑定搜索：备注进搜索文本", UI.Views.KeysView.HaystackMatches(withArgs, "平时"));
        Check("绑定搜索：参数（程序路径）进搜索文本",
            UI.Views.KeysView.HaystackMatches(withArgs, "wechat.exe"));

        // ---- 判据：大小写 / 空词 ----
        Check("绑定搜索：大小写不敏感",
            UI.Views.KeysView.HaystackMatches(stack, "WIN") && UI.Views.KeysView.HaystackMatches(stack, "Win"));
        /* 空词必须判"不命中"：调用方靠 `query.Length == 0` 提前收起弹层，
         * 但判据自己也该是完整的 —— 否则哪天有人绕过那道早退，
         * "空搜索命中全部条目"会让弹层一打开就铺满 8 条。 */
        Check("绑定搜索：空关键词不算命中", !UI.Views.KeysView.HaystackMatches(stack, ""));

        // ---- 接线①：没宿主时不许塞提示行 ----
        var view = new UI.Views.KeysView();

        const BindingFlags F = BindingFlags.Instance | BindingFlags.NonPublic;
        var hint = typeof(UI.Views.KeysView).GetMethod("AddCategoryBlockedHint", F);
        Check("按键映射页：有 AddCategoryBlockedHint 这个方法", hint != null);
        if (hint != null)
        {
            bool added = (bool)hint.Invoke(view, new object[] { "贴左", "窗口功能" })!;
            Check("按键映射页：没有宿主时不往弹层塞提示行", !added);
        }

        // ---- 接线②：提示行点下去不许抛、不许跳转 ----
        var hitsField = typeof(UI.Views.KeysView).GetField("_bindingHits", F);
        var activate = typeof(UI.Views.KeysView).GetMethod("ActivateHit", F);
        var hitType = typeof(UI.Views.KeysView).GetNestedType("BindingSearchHit", F);
        Check("按键映射页：有 _bindingHits / ActivateHit / BindingSearchHit",
            hitsField != null && activate != null && hitType != null);

        if (hitsField != null && activate != null && hitType != null)
        {
            /* 造一条"提示行"：Combo 空、ActionId 空（就是 AddCategoryBlockedHint 造的形状）。 */
            object? hintRow = null;
            try
            {
                hintRow = Activator.CreateInstance(hitType,
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    binder: null,
                    args: new object?[] { "", "「贴左」在其它分类里有 3 条", "当前分类「窗口功能」里没有", null },
                    culture: null);
            }
            catch (Exception ex)
            {
                Log.AppendLine(ex.ToString());
            }

            Check("按键映射页：提示行能构造出来（记录形状没变）", hintRow != null);
            if (hintRow != null)
            {
                bool threw = false;
                try { activate.Invoke(view, new[] { hintRow }); }
                catch (Exception ex)
                {
                    threw = true;
                    Log.AppendLine("ActivateHit(提示行) 抛出：" + ex.GetBaseException().Message);
                }

                Check("按键映射页：点提示行不抛异常（它是说明不是候选）", !threw);
            }
        }

        // ---- TD-05：「全部分类」这个出口的身份 ----
        /* Tag 必须就是空串（= ActionCatalog.AllCategories），和宏动作面板同一个值：
         * 两边各用一个"全部"的表示法，回填时就会对不上。 */
        Check("按键映射页：「全部分类」的 Tag 就是空串（与宏动作面板同值）",
            Core.Actions.ActionCatalog.AllCategories.Length == 0);

        var modeOf = typeof(UI.Views.KeysView).GetMethod("ModeOf",
            BindingFlags.Static | BindingFlags.NonPublic);
        Check("按键映射页：有 ModeOf 这个方法", modeOf != null);
        if (modeOf != null)
        {
            object? mode = modeOf.Invoke(null, new object?[] { Core.Actions.ActionCatalog.AllCategories });
            CheckEqual("按键映射页：「全部分类」落在普通模式（不会掉进窗口绑定/网页/取键面板）",
                mode?.ToString(), "Normal");
        }

        Log.AppendLine("[观测] 搜索范围真值 = 页面左上角分类下拉（KeysView.SelectedCategory）；"
                       + "搜索框自身不再装分类下拉");
    }
}
