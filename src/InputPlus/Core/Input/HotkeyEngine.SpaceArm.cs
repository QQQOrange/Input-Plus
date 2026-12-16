using System;
using System.Collections.Generic;
using InputPlus.Core.Settings;

namespace InputPlus.Core.Input;

/// <summary>
/// "预装吞空格"（arming）—— 别名展开在**原生钩子**下不再猜那个空格上不上屏。
///
/// ## 为什么需要这套东西（2026-12-03 第二次返工）
///
/// 前一版的做法是：原生钩子模式下 `KeyEvent` 的返回值被丢弃（Rust 侧按静态表吞键），
/// 于是判定"这个触发空格**必然**落到前台"，回删数改成 `consumed + 1`。
///
/// 用户实测：**多删了一个字符**。
///
/// 根因不是"那张表里没有 VK_SPACE"（那是事实），而是 **`+1` 本身是猜测**：
/// 中文输入法里那个空格经常被拿去**提交组字**，根本没有作为空格字符落到控件里。
/// 屏幕上是 5 个字，却删了 6 个 —— 多出来的那一个是从用户正文里吃的。
///
/// 结论：**不能再猜**。要让空格"根本不落屏"，删除数恒等于 `consumedLength`。
///
/// ## 机制
///
/// 原生吞键表是**运行时可变**的（见 <see cref="NativeHook"/> 的原子位操作），
/// 所以引擎可以在"缓冲区里已经打出一条能展开的触发词"那一刻，把 `VK_SPACE`
/// 预装进表里（<see cref="ArmSnippetSpace"/>）。下一颗空格于是**在原生层就被吞掉**：
///
///   · 命中 → 正常展开，删除数 = 屏幕上真实存在的那几个字（≤ consumedLength）；
///   · 不命中 / 处理不了 → **补发一个空格**（<see cref="ReinjectSnippetSpace"/>），
///     用户看到的仍然是"我按了空格，出现一个空格"，只是晚了十几毫秒。
///
/// ## 安全底线（改这里之前先读这三条）
///
/// 1. **任何路径都不允许多删用户正文**：删除数上界恒为 `consumedLength`。
///    宁可屏幕上留一个空格，也不能吃掉一个字 —— 前者是观感，后者是数据损坏。
/// 2. **armed 状态下不能把空格吞掉却不补**：不命中必须补，而且**只补一次**
///    （补不进去就 `CoreLog.Warn`，绝不死循环重试）。
/// 3. **宁可漏一次展开，也不能让用户打不出空格**：看门狗到期无条件 disarm；
///    任何"这一下可能不再由我负责"的信号（按别的键、带修饰键、换焦点、
///    设置重载、钩子重装、暂停/退出、注入熔断）都必须 disarm。
///
/// 为什么 disarm 要在这么多地方做：armed 的语义是"下一颗空格归我"。只要有一丝
/// "下一颗空格可能不归我"的可能 —— 比如用户按了 Ctrl（Ctrl+Space 走的是另一条
/// 早退分支，根本不会进片段判定）—— 那颗空格就会被我们吞掉且没人补发，
/// 用户看到的是"空格失灵"，比别名不展开严重得多。
/// </summary>
public sealed partial class HotkeyEngine
{
    /// <summary>空格键的虚拟码。</summary>
    private const int VkSpace = 0x20;

    /// <summary>空白掩码：任何修饰键状态下都吞（与 <see cref="SwallowMaskForCombo"/> 的约定一致）。</summary>
    private const int SwallowMaskAll = 0xFFFF;

    /// <summary>
    /// 预装吞空格的**看门狗期限**（毫秒）。
    ///
    /// 为什么要有期限：armed 之后如果那一颗空格永远不来（用户改主意、切走了窗口），
    /// 表里就一直留着"吞空格"。2 秒后无条件撤掉 —— 最坏的结果是"这次别名没展开"
    /// （用户再按一次空格即可），而不是"空格打不出来"。
    /// </summary>
    internal const int SnippetSpaceArmTtlMs = 2000;

    /// <summary>
    /// 下一颗空格是否已经被预装进原生吞键表（true = 会被原生层吞掉）。
    ///
    /// 只有**原生/宿主钩子模式**会置真：托管钩子模式下 `ObserveSnippet` 的返回值
    /// 真的会被 `HookCallback` 执行，空格本来就吞得掉，不需要也不应该动那张表
    /// （理由见 <see cref="ShouldArmSnippetSpace"/>）。
    /// </summary>
    private volatile bool _snippetSpaceArmed;

    /// <summary>置真的时刻（<see cref="SnippetSpaceArmTtlMs"/> 看门狗按它判到期）。</summary>
    private long _snippetSpaceArmedAtMs;

    /// <summary>这次 armed 是为了哪条触发词（只用于日志；不参与任何判定）。</summary>
    private string _snippetSpaceArmedTrigger = "";

    /// <summary>
    /// 置真时的设置对象。设置被换掉（重载 / 另一份配置）就 disarm ——
    /// 触发词可能已经不是同一条了，那颗空格不该再替旧配置挨刀。
    /// </summary>
    private AppSettings? _snippetSpaceArmSettings;

    /// <summary>
    /// **额外**要并进原生吞键表的键（-1 = 没有）。
    ///
    /// 为什么要单独一个字段而不是直接改 <see cref="PushSwallowTableToNative"/> 的字典：
    /// 那张表是"全量重算"的（层进出、菜单开关、设置变化都会推），
    /// 而 arming 是**每打一个字**就可能翻转一次的动态状态。做成"表 = 绑定键 + 本字段"
    /// 之后，全量推表不会把空格这一位冲掉，arming 也不用重新遍历全部绑定。
    /// </summary>
    private int _swallowExtraVk = -1;

    /// <summary>累计"补发空格"成功的次数（自检用来证明"恰好一次"）。</summary>
    private int _snippetSpaceReinjects;

    /// <summary>
    /// 自检用：替换"这台进程里有没有原生吞键表"（null = 按真实钩子状态）。
    ///
    /// 为什么需要：自检进程里 iphook 通常没启动（`--selftest` 不装钩子），
    /// 而 arming 只在"真的有一张原生表可写"时才有意义。没有这个缝，
    /// 整条 arming 链路在自检里一行都走不到 —— 那才是真正的"假绿"。
    /// </summary>
    internal bool? NativeModeForTest { get; set; }

    /// <summary>这台进程里有没有原生吞键表可用（预装只对这条路径有意义）。</summary>
    private bool NativeSwallowTable => NativeModeForTest ?? _hook.NativeMode;

    /// <summary>
    /// 下一颗空格**该不该**预装吞掉（纯函数，自检逐条钉住）。
    ///
    /// 三个条件缺一不可：
    ///   · <paramref name="matched"/>：缓冲区尾巴**现在**就是一条可用触发词 ——
    ///     装早了会把用户正常打的空格吞掉；
    ///   · <paramref name="expandOnSpace"/>：「按空格才展开」开着。关掉时展开发生在
    ///     打字的瞬间，空格与别名无关，一个都不该吞；
    ///   · <paramref name="swallowEffective"/> == false：只有**吞键算数**时才需要预装。
    ///     托管钩子模式下空格由 `ObserveSnippet` 的返回值吞掉（那条路真的会执行），
    ///     预装进原生表没有意义 —— 而且会让"不命中要补发"这条逻辑多出一份判断。
    /// </summary>
    internal static bool ShouldArmSnippetSpace(bool matched, bool expandOnSpace, bool swallowEffective)
        => matched && expandOnSpace && !swallowEffective;

    /// <summary>
    /// 看门狗是不是已经到期（纯函数）。
    ///
    /// <paramref name="nowMs"/> 比置真时刻还小（时钟被改过）也算到期：
    /// 我们对"什么时候该放手"只能保守，不能因为时钟回拨而永远搂着一颗空格。
    /// </summary>
    internal static bool SnippetSpaceArmExpired(bool armed, long armedAtMs, long nowMs)
        => armed && (nowMs - armedAtMs >= SnippetSpaceArmTtlMs || nowMs < armedAtMs);

    /// <summary>
    /// 把"额外要吞的键"并进 vk → 掩码表（纯函数，自检钉住）。
    ///
    /// <paramref name="extraVk"/> 非法（-1 / &gt;255）时**不动**表 —— disarm 走的就是这一格，
    /// 表于是恢复成"只有绑定键"的原样（差分推表会把 0x20 那一位清零）。
    /// </summary>
    internal static void MergeSwallowExtra(Dictionary<int, int> masks, int extraVk)
    {
        if (extraVk is < 0 or > 255) return;
        masks[extraVk] = masks.TryGetValue(extraVk, out int old)
            ? (old | SwallowMaskAll)
            : SwallowMaskAll;
    }

    /// <summary>仅自检：下一颗空格是否已被预装吞掉。</summary>
    internal bool SnippetSpaceArmedForTest => _snippetSpaceArmed;

    /// <summary>仅自检：当前要额外并进原生表的键（-1 = 没有）。</summary>
    internal int SnippetSpaceExtraVkForTest => Volatile.Read(ref _swallowExtraVk);

    /// <summary>仅自检：累计补发了几个空格（"恰好一次"的判据）。</summary>
    internal int SnippetSpaceReinjectsForTest => Volatile.Read(ref _snippetSpaceReinjects);

    /// <summary>
    /// 预装下一颗空格（幂等）。
    ///
    /// 调用点：<see cref="RefreshSnippetSpaceArming"/>，即"每个可打印字符写进缓冲之后"。
    /// 已经 armed 时只**续期**（重置看门狗），不重复写表 —— 用户慢慢打
    /// `;ipdv` 的五个字母，不应该产生五次 P/Invoke。
    /// </summary>
    private void ArmSnippetSpace(string trigger)
    {
        try
        {
            _snippetSpaceArmedAtMs = ClockForTest();
            _snippetSpaceArmedTrigger = trigger ?? "";
            if (_snippetSpaceArmed)
            {
                return;         // 已 armed：只续期
            }

            _snippetSpaceArmed = true;
            SetSwallowExtraVk(VkSpace);
            CoreLog.Info($"[片段] 预装吞空格：缓冲区命中 {trigger}，下一颗空格在原生层吞掉" +
                         $"（看门狗 {SnippetSpaceArmTtlMs}ms）");
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "预装吞空格"); }
    }

    /// <summary>
    /// 撤掉预装（幂等）。<paramref name="reason"/> 只用于日志。
    ///
    /// **这是安全阀，不是优化**：每一个调用点都对应一句"下一颗空格可能不再归我"。
    /// 漏掉一个，用户在那里就会打不出空格。
    /// </summary>
    private void DisarmSnippetSpace(string reason)
    {
        try
        {
            bool wasArmed = _snippetSpaceArmed;
            int hadExtra = Volatile.Read(ref _swallowExtraVk);
            if (!wasArmed && hadExtra < 0) return;      // 本来就没装：什么都不做

            string trigger = _snippetSpaceArmedTrigger;
            _snippetSpaceArmed = false;
            _snippetSpaceArmedTrigger = "";
            _snippetSpaceArmSettings = null;
            SetSwallowExtraVk(-1);

            if (wasArmed)
            {
                CoreLog.Info($"[片段] 撤掉预装吞空格（{reason}）：{trigger} 不再接管下一颗空格");
            }
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "撤掉预装吞空格"); }
    }

    /// <summary>
    /// 把 `_swallowExtraVk` 落到原生表上 —— **同步**写，不排队。
    ///
    /// 为什么不能只排一次 <see cref="ScheduleSwallowTablePush"/>：那条路投给动作队列
    /// （界面线程），用户打完 `;ipdv` 立刻按空格时它很可能还没跑；而这颗空格
    /// 一旦没被预装吞掉，展开时就会在屏幕上留一个空格（旧机制下则是多删一个字）。
    /// `iphook_swallow_set_mods` 是一次原子写，代价可以忽略。
    ///
    /// 全量推表（<see cref="PushSwallowTableToNative"/>）里也并了同一字段，
    /// 所以不存在"这次直写被下一次全量推表冲掉"的问题。
    /// </summary>
    private void SetSwallowExtraVk(int vk)
    {
        Interlocked.Exchange(ref _swallowExtraVk, vk);
        int mask = vk > 0 ? SwallowMaskAll : 0;

        /* 为什么在托管模式也调一次：`SetSwallowMaskNow` 在原生库没启动时是空操作，
         * 而自检要能用写表探针证明"armed / disarm 真的改了表"。
         * 生产路径下托管模式永远不会走到这里（`ShouldArmSnippetSpace` 已经排除）。 */
        bool ok = NativeHook.SetSwallowMaskNow(VkSpace, mask);
        if (!ok && NativeSwallowTable && vk > 0)
        {
            CoreLog.Warn("[片段] 空格预装下发失败：原生钩子不可用 —— 这一颗空格不会被吞，" +
                         "展开可能留下一个空格（不会多删正文）");
        }
    }

    /// <summary>
    /// 重算"下一颗空格要不要预装吞掉"。**每个可能改变缓冲区内容的点**都要调：
    /// 可打印字符写入、退格/删除、回读覆盖（ApplyMirror）。
    ///
    /// 判据复用匹配层（<see cref="SnippetMatcher.MatchSpan"/>，带前台进程过滤），
    /// 不另写一套 —— 两套判据迟早会漂移成"arm 了但展开判定说没命中"。
    /// </summary>
    private void RefreshSnippetSpaceArming(AppSettings s, List<Snippet> list, HotstringOptions opt)
    {
        try
        {
            /* 1) 设置换了对象 = 重载过：旧 arm 作废（触发词可能已经不在了）。 */
            if (_snippetSpaceArmSettings != null && !ReferenceEquals(_snippetSpaceArmSettings, s))
            {
                DisarmSnippetSpace("设置重载");
            }

            /* 2) 托管模式：空格本来就能吞（返回值会执行），一个都不该预装。 */
            if (SwallowEffective)
            {
                DisarmSnippetSpace("托管钩子模式（由返回值吞键，不需要预装）");
                return;
            }

            /* 3) 没有原生表可写：预装没有意义，保持"未 armed"。 */
            if (!NativeSwallowTable)
            {
                DisarmSnippetSpace("当前没有原生吞键表");
                return;
            }

            string snapshot = _snippetBuffer.Snapshot();
            var match = SnippetMatcher.MatchSpan(list, snapshot, ForegroundProcess);
            if (!ShouldArmSnippetSpace(match != null, opt.ExpandOnSpace, SwallowEffective))
            {
                DisarmSnippetSpace("缓冲区尾巴不再是可用触发词");
                return;
            }

            _snippetSpaceArmSettings = s;
            ArmSnippetSpace(match!.Value.Snippet.Trigger ?? "");
        }
        catch (Exception ex)
        {
            /* 这里绝不能抛到钩子/泵线程上：宁可这次不预装（最坏是多一个空格）。 */
            CoreLog.Swallow(ex, "重算预装吞空格");
            DisarmSnippetSpace("重算时异常");
        }
    }

    /// <summary>
    /// 看门狗：armed 超过 <see cref="SnippetSpaceArmTtlMs"/> 必须无条件撤掉。
    ///
    /// 调用点：<see cref="CheckHoldThreshold"/>（界面线程 20/250ms、宿主 20ms 计时器
    /// 都会走到），以及每次按键的最前面。**不依赖"下一次按键"** —— 用户可能
    /// 根本不按下一个键，只是停在原地，然后过一会儿想按空格。
    /// </summary>
    private void CheckSnippetSpaceWatchdog()
    {
        if (!_snippetSpaceArmed) return;
        if (!SnippetSpaceArmExpired(true, _snippetSpaceArmedAtMs, ClockForTest())) return;
        DisarmSnippetSpace($"看门狗 {SnippetSpaceArmTtlMs}ms 到期");
    }

    /// <summary>
    /// 补发一颗**真实**空格（预装状态把用户这一颗吞掉之后、又没有用于展开时用）。
    ///
    /// 走 <see cref="InputSender.TapAll"/> 而不是 `Tap`：只有它带可注入缝
    /// （`TapAllForTest`），自检才能证明"恰好补了一次" ——
    /// 而 `InputSender.DryRun` 下 `SendCount` 直接返回成功，
    /// 光看返回值在自检里是**恒绿**的（上一轮 QA 抓到的假绿）。
    ///
    /// 注入事件带 <see cref="InputSender.InjectionDepth"/> 标记（`KeyInput` 里填 dwExtraInfo），
    /// 所以：① 原生层一律放行（`should_swallow` 见 level ≥ 0 → false），不会再被吞一次；
    /// ② 引擎自己只旁观不处理（`OnKeyEvent` 对注入事件提前返回）。
    /// </summary>
    private void ReinjectSnippetSpace(string reason)
    {
        try
        {
            int sent = InputSender.TapAll(VkSpace, 1);
            if (sent < 1)
            {
                CoreLog.Warn($"[片段] 补发空格失败（{reason}）：SendInput 没接住 —— 这一颗空格丢了");
                return;
            }
            Interlocked.Increment(ref _snippetSpaceReinjects);
            CoreLog.Info($"[片段] 补发空格（{reason}）：预装的吞键没有对应的展开，把空格还给前台");
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "补发空格"); }
    }

    /// <summary>
    /// 仅供自检 / 宿主：设置被整体重载了（`SettingsStore.Load()` 换了一份配置）。
    ///
    /// 不调也不会崩 —— <see cref="RefreshSnippetSpaceArming"/> 里的对象比对会兜住；
    /// 但那要等下一次按键，而"设置一换就该立刻放手"更符合直觉（也是 disarm 清单里的一条）。
    /// </summary>
    public void NotifySettingsReloaded() => DisarmSnippetSpace("设置重载（显式通知）");
}
