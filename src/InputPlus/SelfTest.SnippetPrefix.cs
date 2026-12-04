using System;
using System.Collections.Generic;
using System.Linq;
using InputPlus.Core.Input;
using InputPlus.Core.Settings;

namespace InputPlus;

/// <summary>
/// 别名（文本片段）的自检：前缀多值、输入法全角/半角等价、以及"找回丢失的别名"。
///
/// 这一组盯的是用户实际踩到的两个坑：
///   · 前缀改成 `、` 之后**怎么打都不触发** —— 中文输入法打 `、` 时按下的是 `\` 键，
///     缓冲区里记的是 `\`，只做字符串相等比较永远对不上；
///   · 升几次级之后**别名不见了** —— 保存是防抖的、读盘失败会回退备份，
///     两条路径都不会在界面上留痕迹，只能靠历史副本找回来。
/// </summary>
public static partial class SelfTest
{
    /// <summary>
    /// 分组里的两条 UI 规则（用户反馈的「删除按钮是灰的」「新增不在当前分组」）：
    /// 抽成纯函数后在这里钉住，避免以后又被改回去。
    /// </summary>
    private static void TestHotstringGroupRules()
    {
        Check("分组：没选中时删除/移动不可用", !UI.Views.HotstringView.CanActOnSelection(0));
        Check("分组：选中 1 条可用", UI.Views.HotstringView.CanActOnSelection(1));
        Check("分组：多选保持可用", UI.Views.HotstringView.CanActOnSelection(5));

        CheckEqual("分组：在「全部」里新增落到未分组",
            UI.Views.HotstringView.ResolveNewGroup(true, null, "工作"), "");
        CheckEqual("分组：在「未分组」里新增仍是未分组",
            UI.Views.HotstringView.ResolveNewGroup(true, "", "工作"), "");
        CheckEqual("分组：在「工作」里新增落到工作",
            UI.Views.HotstringView.ResolveNewGroup(true, "工作", null), "工作");
        CheckEqual("分组：选中项在刷新瞬间丢了，退回上一次的分组",
            UI.Views.HotstringView.ResolveNewGroup(false, null, "工作"), "工作");
        CheckEqual("分组：连上一次都没有就落到未分组",
            UI.Views.HotstringView.ResolveNewGroup(false, null, null), "");
    }
    private static void TestSnippetPrefixes()
    {
        /* ① 折叠：全角符号折成半角，长度必须 1:1（Match 靠下标判词边界）。 */
        CheckEqual("折叠：顿号折成反斜杠", SnippetMatcher.Fold('、'), '\\');
        CheckEqual("折叠：全角逗号", SnippetMatcher.Fold('，'), ',');
        CheckEqual("折叠：全角问号", SnippetMatcher.Fold('？'), '?');
        CheckEqual("折叠：半角原样", SnippetMatcher.Fold(';'), ';');
        CheckEqual("折叠：中文原样", SnippetMatcher.Fold('中'), '中');

        /* ①b 输入法「符号面板 / 全角模式」打出来的写法（2026-11-29 用户报的那条）：
         * 表里那 40 个符号只覆盖 U+FF01–U+FF5E 这一段的常见形态，
         * 输入法还会送 `﹔`(U+FE54)、`︓`(U+FE13) 这类兼容形式，全角模式下
         * 连字母都是全角的（`ｍａｉｌ`）。这些以前一个都折不掉 ——
         * 表现就是"用输入法打符号触发别名"整条路不通。现在靠 NFKC 兜底。 */
        CheckEqual("折叠：全角分号", SnippetMatcher.Fold('；'), ';');
        CheckEqual("折叠：兼容形式小分号 ﹔", SnippetMatcher.Fold('﹔'), ';');
        CheckEqual("折叠：兼容形式竖分号 ︓", SnippetMatcher.Fold('︓'), ':');
        CheckEqual("折叠：全角斜杠", SnippetMatcher.Fold('／'), '/');
        CheckEqual("折叠：全角字母（全角模式下打出来的）", SnippetMatcher.Fold('ｍ'), 'm');
        CheckEqual("折叠：整串全角 → 半角", SnippetMatcher.Fold("；ｍａｉｌ"), ";mail");
        CheckEqual("折叠：最长串仍是 1:1（删除数靠它）", SnippetMatcher.Fold("；ｍａｉｌ").Length, 5);
        CheckEqual("折叠：表里没有的中文原样", SnippetMatcher.Fold('中'), '中');
        Check("匹配：输入法送兼容形式时也能展开",
            SnippetMatcher.Match(
                new List<Snippet> { new() { Trigger = ";mail", Text = "x", Enabled = true } },
                "﹔mail", "") != null);
        CheckEqual("折叠字符串不改变长度", SnippetMatcher.Fold("、mail").Length, 5);
        CheckEqual("折叠字符串结果", SnippetMatcher.Fold("、mail"), "\\mail");

        /* ② 前缀命中：IME 打 `、` → 缓冲区 `\`，配置里的 `、mail` 必须能对上。 */
        var prefixes = new List<string> { "、", ";" };
        Check("前缀：顿号前缀认得缓冲区里的反斜杠",
            SnippetMatcher.StartsWithAnyPrefix("、mail", prefixes));
        Check("前缀：分号前缀也认",
            SnippetMatcher.StartsWithAnyPrefix(";mail", prefixes));
        Check("前缀：不在列表里的符号不认",
            !SnippetMatcher.StartsWithAnyPrefix("+mail", prefixes));
        Check("前缀：空列表一律放行",
            SnippetMatcher.StartsWithAnyPrefix("任何", new List<string>()));

        /* ③ 真正走一遍 Match：缓冲区是 `\`，配置里写的是 `、mail`。 */
        var snippets = new List<Snippet>
        {
            new() { Trigger = "、mail", Text = "someone@example.com", Enabled = true },
        };
        var hit = SnippetMatcher.Match(snippets, "\\mail", "");
        Check("匹配：反斜杠缓冲区能展开顿号别名", hit != null);
        CheckEqual("匹配：展开的是同一条", hit?.Trigger ?? "", "、mail");

        /* ④ 前缀列表：老配置（单个 Prefix + 全角开关）要能读成列表。 */
        var legacy = new HotstringOptions { Prefix = "、", FullWidth = false };
        CheckEqual("老配置：单前缀读成列表", legacy.EffectivePrefixes.Count, 1);
        CheckEqual("老配置：值不变", legacy.EffectivePrefix, "、");

        var legacyFull = new HotstringOptions { Prefix = "/", FullWidth = true };
        CheckEqual("老配置：全角开关仍换算", legacyFull.EffectivePrefix, "／");
        legacyFull.NormalizePrefixes();
        CheckEqual("归一后前缀写回列表", legacyFull.Prefix, "／");
        Check("归一后关掉全角开关", !legacyFull.FullWidth);

        var multi = new HotstringOptions { Prefixes = new List<string> { "、", ";", "、", "  " } };
        CheckEqual("多前缀去重与去空白", multi.EffectivePrefixes.Count, 2);
        CheckEqual("多前缀顺序不变", string.Join("", multi.EffectivePrefixes), "、;");

        /* ⑤ 剥 / 补：多个前缀时按命中的那个剥，补的时候统一补第一个。 */
        CheckEqual("剥前缀：顿号", SnippetPrefixOps.StripAny("、mail", prefixes), "mail");
        CheckEqual("剥前缀：分号", SnippetPrefixOps.StripAny(";mail", prefixes), "mail");
        CheckEqual("剥前缀：没前缀原样", SnippetPrefixOps.StripAny("mail", prefixes), "mail");
        CheckEqual("补前缀：裸词补第一个", SnippetPrefixOps.ApplyAny("mail", prefixes), "、mail");
        CheckEqual("补前缀：已带另一个前缀不动",
            SnippetPrefixOps.ApplyAny(";mail", prefixes), ";mail");

        /* ⑥ 换前缀：旧符号换成新符号，裸词补默认，已有的不动。 */
        var settings = new AppSettings();
        settings.Global.Snippets.Add(new Snippet { Trigger = ";mail", Text = "a" });
        settings.Global.Snippets.Add(new Snippet { Trigger = "、tel", Text = "b" });
        settings.Global.Snippets.Add(new Snippet { Trigger = "bare", Text = "c" });
        SnippetPrefixOps.MigrateAll(settings, new[] { ";" }, new List<string> { "、", ";" });
        CheckEqual("迁移：旧前缀保留为多前缀之一时不动",
            settings.Global.Snippets.First(x => x.Text == "a").Trigger, ";mail");
        SnippetPrefixOps.MigrateAll(settings, new[] { "、" }, new List<string> { "/" });
        CheckEqual("迁移：旧前缀换成新前缀",
            settings.Global.Snippets.First(x => x.Text == "b").Trigger, "/tel");
        CheckEqual("迁移：裸词补新前缀",
            settings.Global.Snippets.First(x => x.Text == "c").Trigger, "/bare");

        /* ⑦ 找回：只补当前没有的，同触发词不覆盖。 */
        var target = new AppSettings();
        target.Global.Snippets.Add(new Snippet { Trigger = "、keep", Text = "现在的版本" });
        var picks = new List<SnippetRecovery.Candidate>
        {
            new("、keep", "旧版本", "", "settings.json.bak", DateTime.Now),
            new("、lost", "被弄丢的内容", "工作", "settings.json.bak", DateTime.Now),
            new("   ", "空触发词", "", "x", DateTime.Now),
        };
        int added = SnippetRecovery.Restore(target, picks);
        CheckEqual("找回：只加当前没有的那条", added, 1);
        CheckEqual("找回：已存在的保持现有内容",
            target.Global.Snippets.First(x => x.Trigger == "、keep").Text, "现在的版本");
        CheckEqual("找回：新加的落在原分组",
            target.Global.Snippets.First(x => x.Trigger == "、lost").Group, "工作");
        Check("找回：空触发词被丢掉",
            target.Global.Snippets.All(x => x.Trigger.Trim().Length > 0));

        /* ⑫ 展开路径的分流（v1.7.33 回退的依据）：
         *   纯 ASCII 触发词走 v1.5.8.1 的老路（按触发词长度回删），
         *   含汉字才走"取消组字 / 回读控件文本"那套。判据本身在这里钉住。 */
        Check("分流：分号别名是纯 ASCII", SnippetMatcher.IsAsciiOnly(";mail"));
        Check("分流：全角分号别名折完也是纯 ASCII", SnippetMatcher.IsAsciiOnly("；mail"));
        Check("分流：顿号别名折完是反斜杠 + ASCII", SnippetMatcher.IsAsciiOnly("、mail"));
        Check("分流：中文触发词不算", !SnippetMatcher.IsAsciiOnly("中文"));
        Check("分流：中文加英文也不算", !SnippetMatcher.IsAsciiOnly("中文mail"));
        Check("分流：空触发词不算", !SnippetMatcher.IsAsciiOnly(""));

        /* ⑦c 找回时保留备注/适用程序/使用统计，不能造出一个“干净但没备注”的条目。 */
        var metaTarget = new AppSettings();
        var metaPick = new SnippetRecovery.Candidate(
            "、meta", "内容", "工作", "settings.json.bak", DateTime.Now,
            "这是一条备注", "code.exe", false, 7, DateTime.Today, 3);
        SnippetRecovery.Restore(metaTarget, new[] { metaPick });
        var meta = metaTarget.Global.Snippets.First(x => x.Trigger == "、meta");
        CheckEqual("找回：备注保留", meta.Comment, "这是一条备注");
        CheckEqual("找回：适用程序保留", meta.Apps, "code.exe");
        Check("找回：启用状态保留", !meta.Enabled);
        CheckEqual("找回：使用次数保留", meta.UseCount, 7);
        CheckEqual("找回：最近使用保留", meta.LastUsed, DateTime.Today);
        CheckEqual("找回：排序保留", meta.Order, 3);

        /* ⑧ 触发词合法性：`、mail` 这类符号开头要算合法（否则列表里存了也不展开）。 */
        Check("触发器：顿号开头合法", SnippetMatcher.IsValidTrigger("、mail"));
        Check("触发器：字母开头不合法", !SnippetMatcher.IsValidTrigger("mail"));

        /* ⑦b 中文触发词：汉字不再算"词字符"，所以「中文」「地址」这类触发词合法。
         * 少了这条，用户存下来的中文别名永远不会展开 —— 表现就是"别名只能设英文"。 */
        Check("触发器：中文开头合法", SnippetMatcher.IsValidTrigger("中文"));
        Check("触发器：中文短语合法", SnippetMatcher.IsValidTrigger("地址公司"));
        Check("触发器：中文+英文混合合法", SnippetMatcher.IsValidTrigger("中文mail"));
        Check("触发器：英文开头仍不合法", !SnippetMatcher.IsValidTrigger("mail中文"));
        Check("触发器：中文中间有空格不合法", !SnippetMatcher.IsValidTrigger("中文 别名"));

        /* ⑨ 界面上那一组可选符号：八个、全是**半角单字符**，胶囊里只列它们。 */
        CheckEqual("可选符号个数", HotstringOptions.SymbolChoices.Length, 8);
        Check("可选符号都是半角单字符",
            HotstringOptions.SymbolChoices.All(x => x.Symbol.Length == 1 && x.Symbol[0] < 0x80),
            string.Join(" ", HotstringOptions.SymbolChoices.Select(x => x.Symbol)));
        CheckEqual("可选符号首项是冒号", HotstringOptions.SymbolChoices[0].Symbol, ":");
        Check("每个可选符号都配了中文名",
            HotstringOptions.SymbolChoices.All(x => !string.IsNullOrWhiteSpace(x.Label)));
        CheckEqual("符号能反查名字", HotstringOptions.LabelOf(";"), "分号");
        CheckEqual("列表外的符号没有名字", HotstringOptions.LabelOf("、"), "");

        /* 全新配置默认就是冒号 —— 老配置里的前缀不受影响（读盘时按原值生效）。 */
        var fresh = new HotstringOptions();
        CheckEqual("新配置默认前缀", fresh.EffectivePrefix, ":");

        /* ⑩ 展开后自动补一下 Shift：**默认关**（软件不替用户改输入法状态），
         * 显式勾上之后能存住这个 true。 */
        Check("新配置默认不补 Shift（不替用户切输入法）", !fresh.RestoreImeAfterExpand);

        var onShift = new AppSettings { Hotstring = { RestoreImeAfterExpand = true } };
        string onJson = System.Text.Json.JsonSerializer.Serialize(onShift, SettingsStore.JsonOptions);
        var onBack = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(onJson, SettingsStore.JsonOptions);
        Check("勾上补 Shift 能存进配置", onBack != null && onBack.Hotstring.RestoreImeAfterExpand);

        var off = new AppSettings();
        off.Hotstring.RestoreImeAfterExpand = false;
        string json = System.Text.Json.JsonSerializer.Serialize(off, SettingsStore.JsonOptions);
        var back = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(json, SettingsStore.JsonOptions);
        Check("关掉补 Shift 能存进配置", back != null && !back.Hotstring.RestoreImeAfterExpand);

        /* ⑪ Qbar 的两个输入法开关：默认都关（不替用户改输入法状态），打开后能存住。 */
        var qbar = new QbarOptions();
        Check("Qbar 默认不切换输入法", !qbar.SwitchToEnglishOnOpen && !qbar.SwitchBackOnEngine);

        var qOn = new AppSettings();
        qOn.Qbar.SwitchToEnglishOnOpen = true;
        qOn.Qbar.SwitchBackOnEngine = true;
        string qjson = System.Text.Json.JsonSerializer.Serialize(qOn, SettingsStore.JsonOptions);
        var qback = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(qjson, SettingsStore.JsonOptions);
        Check("Qbar 输入法开关能存进配置",
            qback != null && qback.Qbar.SwitchToEnglishOnOpen && qback.Qbar.SwitchBackOnEngine);
    }

    /// <summary>
    /// 全角触发符 + 输入法：为什么全角 `；ipdv` 打不出来、半角 `;ipdv` 却行。
    ///
    /// 现场（用户 2026-12-04 报的）：中文标点模式下打 `；ipdv` 再按空格，别名不展开。
    /// 三个独立原因，逐条钉住：
    ///   ① <see cref="HotkeyEngine.HasNonAsciiTrigger"/> 用**原文**判 `&gt;0x7F`，
    ///      于是 `；ipdv` 被当成"只能从控件文本匹配的中文别名" → 回读走**权威**分支，
    ///      把物理缓冲（"用户确实打了 ipdv"的唯一证据）冲成屏幕上的那一个 `；`；
    ///      半角 `;ipdv` 不走这条路（后缀校验失败就保留缓冲），所以只有全角坏。
    ///   ② 回车 / 输入法提交那一下（`SnippetBufferSurvivesTerminator`）：TSF 程序里
    ///      IMM32 拿不到组字串，老判据以为是"普通换行" → Reset，把 ④ 刚读到的
    ///      正确文本扔掉 → 之后按空格无缓冲可匹配。
    ///   ③ 设置页的剥/补前缀按 Ordinal 比：`；ipdv` 配半角前缀 `;` 时剥不掉却补得上，
    ///      保存一次就变成 `;；ipdv`（列表里看起来还是 `；ipdv`），从此永不命中。
    ///
    /// 单独跑：`InputPlus.exe --selftest --only=SnippetFullWidthIme`。
    /// </summary>
    private static void TestSnippetFullWidthIme()
    {
        Section("别名 · 全角触发符 + 输入法（T5-3）");

        /* ① 用户要求的那个夹具：**组字串里带着触发词字母 + 屏幕末尾是全角前缀**。
         *    屏幕上是 `；`（输入法提交的标点），字母 ipdv 还在组字串里没上屏
         *    → 判据必须为真（否则展开时按 5 个字符去删，删的是拼音）。 */
        Check("全角组字：屏幕只剩全角前缀 + 字母在组字串里 → 判据为真",
            HotkeyEngine.LooksSwallowedByIme("；", "；ipdv"));
        /* 同一格换成半角前缀：判据必须一致（这就是"全角/半角不该有两套答案"）。 */
        Check("全角组字：半角触发词 + 屏幕上只有全角前缀，判据同样为真",
            HotkeyEngine.LooksSwallowedByIme("；", ";ipdv"));
        /* 触发词整条已经上屏 = 没被吞，不许当成组字（否则会去取消用户的组字）。 */
        Check("全角组字：触发词已经整条上屏 → 判据为假（不是组字）",
            !HotkeyEngine.LooksSwallowedByIme("；ipdv", "；ipdv"));
        Check("全角组字：屏幕末尾与触发词无关 → 判据为假",
            !HotkeyEngine.LooksSwallowedByIme("今天天气", "；ipdv"));
        Check("全角组字：屏幕读不到（空串）→ 判据为假",
            !HotkeyEngine.LooksSwallowedByIme("", "；ipdv"));
        Check("全角组字：触发词为空 → 判据为假",
            !HotkeyEngine.LooksSwallowedByIme("；", ""));

        /* ② 回读的"权威性"：全角符号折完是 ASCII，钩子打得出，**不该**算中文别名。
         *    以前这里返回 true → ApplyMirror 无条件覆盖 → 物理缓冲丢失。 */
        var fullWidthOnly = new List<Snippet> { new() { Trigger = "；ipdv", Text = "身份证" } };
        var halfWidthOnly = new List<Snippet> { new() { Trigger = ";ipdv", Text = "身份证" } };
        var chineseOnly = new List<Snippet> { new() { Trigger = "中文", Text = "x" } };
        var mixed = new List<Snippet>
        {
            new() { Trigger = "；ipdv", Text = "身份证" },
            new() { Trigger = "地址", Text = "y" },
        };

        Check("回读权威性：全角前缀 + ASCII 字母不算中文别名（不覆盖物理缓冲）",
            !HotkeyEngine.HasNonAsciiTrigger(fullWidthOnly));
        Check("回读权威性：半角前缀同样不算", !HotkeyEngine.HasNonAsciiTrigger(halfWidthOnly));
        Check("回读权威性：中文触发词仍然算（必须靠控件文本）",
            HotkeyEngine.HasNonAsciiTrigger(chineseOnly));
        Check("回读权威性：全角 + 中文混合时仍然算",
            HotkeyEngine.HasNonAsciiTrigger(mixed));
        Check("回读权威性：空候选不算", !HotkeyEngine.HasNonAsciiTrigger(new List<Snippet>()));

        /* ③ 终止符之后缓冲留不留（回车 / 输入法提交键 / 普通换行）。 */
        Check("终止符：组字串非空时的回车 = 提交上屏 → 保留缓冲",
            HotkeyEngine.SnippetBufferSurvivesTerminator(0x0D, 4, false));
        Check("终止符：TSF 程序里读不到组字串，但回读刚换过缓冲 → 保留",
            HotkeyEngine.SnippetBufferSurvivesTerminator(0x0D, 0, true));
        Check("终止符：普通换行（没组字、回读也没换内容）→ 清空（不许把换行当提交）",
            !HotkeyEngine.SnippetBufferSurvivesTerminator(0x0D, 0, false));
        Check("终止符：输入法提交键（VK_PROCESSKEY 0xE5）→ 保留缓冲",
            HotkeyEngine.SnippetBufferSurvivesTerminator(0xE5, 0, false));
        Check("终止符：空格走的是展开分支，这里一律清空",
            !HotkeyEngine.SnippetBufferSurvivesTerminator(0x20, 0, true));

        /* ④ 设置页的剥/补前缀：全角前缀不能被当成"没前缀"再补一个半角上去。 */
        var semi = new List<string> { ";" };
        var full = new List<string> { "；" };

        /* 全角触发词配半角前缀：**原样保留**（折叠后它已经带着前缀了）。
         * 以前这里是 `;；ipdv` —— 保存一次就叠一个，而且列表里看不出来。 */
        CheckEqual("前缀往返：全角触发词 + 半角前缀 → 原样保留，不叠成 ;；ipdv",
            SnippetPrefixOps.ApplyAny("；ipdv", semi), "；ipdv");
        CheckEqual("前缀往返：全角触发词在列表里剥得掉（显示 ipdv）",
            SnippetPrefixOps.StripAny("；ipdv", semi), "ipdv");
        CheckEqual("前缀往返：剥完再补 = 规范化成配置里的那个前缀（匹配上完全等价）",
            SnippetPrefixOps.ApplyAny(SnippetPrefixOps.StripAny("；ipdv", semi), semi), ";ipdv");
        CheckEqual("前缀往返：全角前缀下原样保留",
            SnippetPrefixOps.ApplyAny(SnippetPrefixOps.StripAny("；ipdv", full), full), "；ipdv");
        CheckEqual("前缀往返：半角触发词不受影响", SnippetPrefixOps.ApplyAny(";ipdv", semi), ";ipdv");
        CheckEqual("前缀往返：裸词仍然补第一个前缀", SnippetPrefixOps.ApplyAny("ipdv", semi), ";ipdv");

        /* 已经存坏的条目（`;；ipdv`，老版本每保存一次叠一个）**保存一次就自愈**：
         * 剥掉一个前缀之后剩下的 `；ipdv` 折叠后已经带前缀 → 不再补，存回去是干净的。 */
        CheckEqual("前缀往返：已存坏的 ;；ipdv 保存一次自愈成 ；ipdv",
            SnippetPrefixOps.ApplyAny(SnippetPrefixOps.StripAny(";；ipdv", semi), semi), "；ipdv");

        /* ⑤ 换前缀时也按折叠比：`；ipdv` 遇到 old=";" 要能被换掉，而不是被当裸词再补一个。 */
        var migrated = new AppSettings();
        migrated.Global.Snippets.Add(new Snippet { Trigger = "；ipdv", Text = "身份证" });
        SnippetPrefixOps.MigrateAll(migrated, new[] { ";" }, new List<string> { "/" });
        CheckEqual("换前缀：全角前缀跟着旧前缀一起换掉",
            migrated.Global.Snippets[0].Trigger, "/ipdv");
    }
}
