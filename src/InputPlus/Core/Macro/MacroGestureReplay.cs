namespace InputPlus.Core.Macro;

/// <summary>
/// 宏回放时的「双击」记账（每个键一份）。
///
/// 语义（与 <c>HotkeyEngine</c> 的双击判定一致）：同一个键在
/// <see cref="MacroGestureReplay.DoubleTapWindowMs"/> 内被**短按**两次 → 构成一次双击。
///
/// 为什么是结构体：它只是两个字段的判定器，跟着字典走、不共享、不跨线程；
/// 用类会给每个键多一次堆分配，而这种记账在长宏里会被反复重建。
///
/// ⚠ 结构体放在 <see cref="Dictionary{TKey,TValue}"/> 里时，索引器返回的是**副本**，
/// 直接 <c>dict[vk].OnTap(..)</c> 改的是副本、状态永远不前进。
/// 调用方必须"取 → 调 → 存回"（<c>MacroPlayer.TryReplayDoubleTap</c> 就是这么写的）。
/// </summary>
internal struct DoubleTapTracker
{
    /// <summary>上一击的时刻（毫秒，来源由调用方决定；本类型只做减法）。</summary>
    private long _lastTapMs;

    /// <summary>是否已经有一击在账上（false = 初态，此时任何一击都不可能与它配对）。</summary>
    private bool _hasLast;

    /// <summary>喂一次"完整短按"（down→up）。返回 true 表示这一击与上一击构成双击。</summary>
    /// <param name="nowMs">这一击的时刻（毫秒）。</param>
    /// <param name="windowMs">双击窗口；两次击间隔**小于等于**它才算双击。</param>
    /// <remarks>
    /// 判定成功时**消费掉这一对**（回到初态）：否则连按三下会被算成两次双击，
    /// 而用户的意思是"一下、两下"，不是"两下、四下"。
    ///
    /// 间隔为负（时钟回退、或调用方把锚点换成了更早的时刻）按"不配对"处理 ——
    /// 宁可少触发一次动作，也不要在时间线错乱时乱放炮。
    /// </remarks>
    public bool OnTap(long nowMs, int windowMs = MacroGestureReplay.DoubleTapWindowMs)
    {
        if (windowMs < 0) windowMs = 0;

        if (_hasLast)
        {
            long gap = nowMs - _lastTapMs;
            if (gap >= 0 && gap <= windowMs)
            {
                Reset();            // 双击只算一次：避免三击继续触发
                return true;
            }
        }

        _lastTapMs = nowMs;
        _hasLast = true;
        return false;
    }

    /// <summary>回到初态（下一击会被当成"第一击"）。</summary>
    public void Reset()
    {
        _lastTapMs = 0;
        _hasLast = false;
    }
}

/// <summary>
/// 宏回放里的「手势」常量与判定（纯逻辑，不碰任何真实输入）。
///
/// ★ 1.9.20 用户现场：宏里录了「双击 CapsLock」，回放却唤不出 Qbar，手按两下能唤出。
/// 根因是**注入事件根本不参与热键判定**：
///   · <c>HotkeyEngine.OnKeyEvent</c> 对 <c>injectLevel &gt;= 0</c> 的事件直接放行不判定；
///   · 钩子被系统停止投递时，注入键改走 Raw 兜底，而那条路把非物理键硬编码成
///     <c>injectLevel: 0</c> 再喂一次 —— 同样进不了双击判定。
/// 所以"抬 SendLevel / 打开 AcceptInjectedLevel"在这类机器上必然无效。
///
/// 采用的语义：**录的是手势，回放就执行那个手势对应的动作**。
/// 宏播放器自己认双击，不再指望注入的键去触发它（见 <c>MacroPlayer.TryReplayDoubleTap</c>）。
/// </summary>
internal static class MacroGestureReplay
{
    /// <summary>
    /// 与 <c>HotkeyEngine.DoubleTapWindowMs</c> 一致（420ms）。
    ///
    /// 这里**重复定义**而不是引用引擎实例：<c>MacroPlayer</c> 在 Core/Macro，
    /// 不该为了一个常量去依赖一个需要钩子/队列的引擎对象（自检也构造不出真引擎）。
    /// 两边一旦不一致会"宏里能双击、手按不能"或者反过来 ——
    /// 自检 <c>TestMacroReplayDoubleTap</c> 把两个数字钉在一起，改一边就会红。
    /// </summary>
    public const int DoubleTapWindowMs = 420;

    /// <summary>
    /// 回放时一次"短按"的判定：按下到抬起不超过这个值才算一次可计数的短按。
    ///
    /// 为什么要有它：长按是另一套语义（进层 / 连续触发）。把"按住 2 秒"也记成
    /// 一次短按，宏里"按住某个键再松开"就会莫名其妙地配成双击。
    /// 取 420：与双击窗口同一个数，用户"两下短按"的每一按都不可能超过它。
    /// </summary>
    public const int MaxTapHoldMs = 420;
}
