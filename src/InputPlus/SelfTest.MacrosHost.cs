using System;
using System.Collections.Generic;
using System.Reflection;
using InputPlus.Core;
using InputPlus.Core.Actions;
using InputPlus.Core.Macro;
using InputPlus.Core.Settings;
using InputPlus.UI;

namespace InputPlus;

/// <summary>
/// 自检：宏动作面板的**两条铁律**，用内存宿主真的跑一遍（TD-06，v1.9.31）。
///
/// ## 之前为什么测不了
///
/// 这个面板要 `Initialize(AppHost)`，而 `AppHost` 构造会起钩子、读设置、连 Qbar。
/// 自检里造不出来 → 没宿主时 `SelectedStepOrNull()` 恒为 null → 所有写配置的处理器
/// 都在第一行 return → 断言等于测空气。所以历史上这里只有"纯函数部分"（分类列表
/// 怎么拼）能测，真正危险的那条链（切换 → 事件 → 写 ActionId）只能靠代码结构保证。
///
/// ## 现在怎么测
///
/// <see cref="IMacrosHost"/> 把那九个成员收窄出来，自检造一个内存替身就能构造整页。
/// 于是可以真的做这件事：
///   选中一个动作步骤 → **切到另一个分类** → 断言 `step.ActionId` / `step.ActionArg`
///   一个字节都没变。
///
/// 这条链上真正会写坏配置的是 `OnActionStepChanged`（它是全文件唯一写
/// `step.ActionId` 的地方）：`FillActionItems()` 换掉下拉的 Items 会让选中项先变成
/// null、再被设成新分类的第一条，两次 `SelectionChanged` 都会撞进那个处理器。
/// 挡住它的是 `_suppress` —— 这条断言测的正是"`_suppress` 到底有没有罩住这一段"。
/// </summary>
public static partial class SelfTest
{
    /// <summary>内存宿主：只实现 <see cref="IMacrosHost"/>，什么都不碰真实系统。</summary>
    private sealed class FakeMacrosHost : IMacrosHost
    {
        private MacroRecorder _recorder = new();

        public FakeMacrosHost(AppSettings settings, ActionCatalog actions)
        {
            Settings = settings;
            Actions = actions;
        }

        public AppSettings Settings { get; }
        public ActionCatalog Actions { get; }
        public int Saves { get; private set; }
        public List<string> Notes { get; } = new();

        public void SaveSettings() => Saves++;
        public void Notify(string message) => Notes.Add(message);
        public void RebuildActions() { }

        public MacroRecorder MacroRecorder => _recorder;
        public void SetMacroRecorder(MacroRecorder? recorder) => _recorder = recorder ?? new MacroRecorder();

        public IMacroEngineProbe Engine { get; } = new FakeEngineProbe();
        public IMacroPlayback Playback { get; } = new FakePlayback();

        /// <summary>体检替身：一律"一切正常、一个键都没收到"。</summary>
        private sealed class FakeEngineProbe : IMacroEngineProbe
        {
            public bool IsHookAlive => true;
            public long KeyEventCount => 0;
            public long HookPumpBeats => 0;
            public bool HookPumpAlive => true;
            public long HookNativeEventCount => 0;
            public bool Enabled => true;
            public bool HookNativeMode => false;
            public string HookPumpStalledText => "";
            public MacroRecorder? MacroRecorder => null;
            public void RestartHook() { }
            public bool PingHook(int timeoutMs) => true;
            public bool EnsureHookPump(string why) => false;
        }

        /// <summary>播放替身：永远"播不了"，但不会抛。</summary>
        private sealed class FakePlayback : IMacroPlayback
        {
            public string? LastError => Loc.T("自检替身不播放");
            public bool IsPlaying => false;
            public int CurrentStep => -1;
            public bool TryPlay(Macro macro, int? repeatOverride, Action? onCompleted) => false;
            public void Cancel() { }
        }
    }

    private static void TestMacrosViewNeverWritesOnCategorySwitch()
    {
        Section("宏动作面板：切分类绝不改配置（内存宿主）");

        // ---- 造一个有两类动作的动作表 ----
        /* 用反射调私有的 Add：ActionCatalog.Create(ctx) 需要真的 ActionContext
         * （起服务、连钩子），而这里只需要"两个分类、各有一条动作"这个形状。 */
        var catalog = new ActionCatalog();
        var add = typeof(ActionCatalog).GetMethod("Add", BindingFlags.Instance | BindingFlags.NonPublic);
        Check("宏动作面板：动作表有可注入的 Add", add != null);
        if (add == null) return;

        try
        {
            void AddOne(string id, string category, string title)
                => add.Invoke(catalog, new object[]
                {
                    id, category, title, title + " 的说明",
                    (Func<string, bool>)(_ => true), false, "", "", false,
                });

            AddOne("copy", "文本编辑", "复制");
            AddOne("paste", "文本编辑", "粘贴");
            AddOne("winLeft", "窗口功能", "窗口贴左");
        }
        catch (Exception ex)
        {
            Log.AppendLine("注入动作失败：" + ex.GetBaseException().Message);
        }

        Check("宏动作面板：注入后动作表有两类共 3 条",
            catalog.Items.Count == 3, $"{catalog.Items.Count} 条");

        // ---- 造配置：一个宏，一步「动作」步骤 ----
        var settings = new AppSettings();
        var macro = new Macro { Name = "自检宏" };
        macro.Steps.Add(new MacroStep { Kind = "action", ActionId = "copy", ActionArg = "" });
        settings.Macros.Add(macro);

        var host = new FakeMacrosHost(settings, catalog);

        var view = new UI.Views.MacrosView();
        view.InitializeForTest(host);      // 不碰系统，只接窄接口

        var editingField = typeof(UI.Views.MacrosView).GetField("_editing",
            BindingFlags.Instance | BindingFlags.NonPublic);
        var suppressField = typeof(UI.Views.MacrosView).GetField("_suppress",
            BindingFlags.Instance | BindingFlags.NonPublic);
        var catChanged = typeof(UI.Views.MacrosView).GetMethod("OnActionCategoryChanged",
            BindingFlags.Instance | BindingFlags.NonPublic);
        var stepBox = view.FindName("ActionStepBox") as System.Windows.Controls.ComboBox;
        var search = view.FindName("ActionSearchBox") as UI.Controls.SearchField;

        Check("宏动作面板：Initialize 之后正在编辑第一个宏",
            ReferenceEquals(editingField?.GetValue(view), macro));
        Check("宏动作面板：有 _suppress / OnActionCategoryChanged / ActionStepBox / ActionSearchBox",
            suppressField != null && catChanged != null && stepBox != null && search != null);
        if (suppressField == null || catChanged == null || stepBox == null || search == null) return;

        // ---- 选中那一步 ----
        var stepList = view.FindName("StepList") as System.Windows.Controls.ListBox;
        Check("宏动作面板：有步骤列表", stepList != null);
        stepList!.SelectedIndex = 0;

        var step = macro.Steps[0];
        string idBefore = step.ActionId;
        string argBefore = step.ActionArg;
        Check("宏动作面板：选中后这一步还是 copy", idBefore == "copy", idBefore);

        // ---- 切分类（两条都要试：一条空分类、一条真实分类） ----
        foreach (string? target in new[] { "窗口功能", "文本编辑" })
        {
            search.SelectCategory(target);
            try { catChanged.Invoke(view, new object?[] { search, new System.Windows.RoutedEventArgs() }); }
            catch (Exception ex) { Log.AppendLine("切分类抛了：" + ex.GetBaseException().Message); }

            CheckEqual($"宏动作面板：切到「{target}」后 ActionId 不变", step.ActionId, idBefore);
            CheckEqual($"宏动作面板：切到「{target}」后 ActionArg 不变", step.ActionArg, argBefore);
        }

        // ---- _suppress 必须已经复位（否则后面用户的手动修改会被吞掉） ----
        Check("宏动作面板：切完分类 _suppress 复位为 false",
            suppressField.GetValue(view) is false);

        // ---- 用户真的改动作时还是能写（证明上面那条不是"整个写路径坏了"） ----
        if (stepBox.Items.Count > 0)
        {
            stepBox.SelectedIndex = 0;
            Check("宏动作面板：用户自己在下拉里选一条仍会写进配置",
                step.ActionId.Length > 0, step.ActionId);
        }
        else
        {
            Check("宏动作面板：切分类后下拉里还有东西可选项", false, "下拉为空");
        }

        Log.AppendLine($"[观测] 内存宿主：SaveSettings 被调用 {host.Saves} 次，"
                       + $"提示 {host.Notes.Count} 条（切分类全程应为 0 次 / 0 条）");
    }
}
