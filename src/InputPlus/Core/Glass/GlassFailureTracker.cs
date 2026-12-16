namespace InputPlus.Core.Glass;

/// <summary>
/// 「液态磨砂」的失败计数：连续 <see cref="GiveUpAfter"/> 帧失败就整层退回默认材质。
///
/// ★ 为什么把它单独抽出来（TD-09，2026-12-05）：
///
/// 这条兜底在改造前是 **死代码**。现场是这样的：`QbarWindow.GlassLoop` 里写了
///
/// <code>
/// if (rc &gt;= 0) { _glassFailures = 0; ... }          // ← 只要不是负数就清零
/// else if (++_glassFailures &gt;= 30) { StopGlass(); }  // ← 永远数不到
/// </code>
///
/// 而原生侧 `ipglass_render` 在"这一拍不需要合成"时也回 **0**。设备丢失之后
/// `capture()` 每拍都失败 → `needs_compose` 永远是 false → 每拍都回 0（"成功"）→
/// 计数每一帧都被清零。于是：面板**永久**没有背景（薄/常规/厚三档看起来一模一样），
/// 那条"连续 30 帧失败就退回默认材质"的兜底一次都没执行过，日志一片安静。
///
/// 修法分两半，缺一不可：
///   1. 原生侧把"没干活"和"成功"分成两个码（`0` / `1`，见 `GlassSurface.Classify`）；
///   2. 计数逻辑从窗口类里抽出来，变成**能被断言**的形态 —— 也就是这个类。
///
/// 为什么第 2 点必须做：只把判据抽成纯函数（`Classify`）是不够的，那会重演
/// "判据对、但没接线"的老毛病（`Classify` 断言全绿，一上线仍然数不到失败）。
/// 断言必须落在 `Record(30 次 Failed)` → `true` 这一步上，见
/// `SelfTest.GlassRender.cs` 的 `TestGlassRenderVerdict`。
///
/// 线程模型：只由出图线程（`QbarWindow.GlassLoop`）读写，界面线程只在
/// `EnsureGlass` 里调一次 <see cref="Reset"/> —— 那条路径与出图线程通过
/// `_glassLock` 串行化，所以这里不需要再加锁（加了反而会在 60Hz 的热路径上
/// 多一次内核对象争用）。
/// </summary>
internal sealed class GlassFailureTracker
{
    /// <summary>
    /// 连续多少帧失败就撤掉玻璃层。
    ///
    /// 30 帧 ≈ 1 秒（出图线程 30fps）。为什么是 1 秒：锁屏 / 远程桌面接管的那一瞬间
    /// 会抖几帧，立刻撤会让玻璃在"挪窗口、切全屏"时闪；而真的拿不到桌面时
    /// 1 秒之内撤掉，用户看到的是"玻璃没出来"，不是"玻璃出来一块空洞然后才消失"。
    /// </summary>
    public const int GiveUpAfter = 30;

    private int _count;

    /// <summary>当前连续失败帧数（0 ~ <see cref="GiveUpAfter"/>）。日志用。</summary>
    public int Count => _count;

    /// <summary>清零（面板重新显示 / 换了一代设备 / 成功画出一帧时）。</summary>
    public void Reset() => _count = 0;

    /// <summary>
    /// 记一帧的判定，返回"是否到了该整层撤掉"的时刻。
    ///
    /// ★ 三种判定的动作是**必须区分**的，别再退回 `rc &gt;= 0`：
    /// <list type="bullet">
    /// <item><see cref="GlassSurface.GlassFrameVerdict.Composed"/>（0）：清零 —— 玻璃是活的。</item>
    /// <item><see cref="GlassSurface.GlassFrameVerdict.Skipped"/>（1）：**既不清零也不累加** ——
    ///       这一拍没干活，它既不证明玻璃是活的，也不证明它坏了。</item>
    /// <item><see cref="GlassSurface.GlassFrameVerdict.Failed"/>（负数）：累加，到阈值返回 <c>true</c>。</item>
    /// </list>
    /// </summary>
    /// <returns><c>true</c> = 连续失败已达 <see cref="GiveUpAfter"/> 帧，调用方应当撤掉玻璃层。</returns>
    public bool Record(GlassSurface.GlassFrameVerdict verdict)
    {
        switch (verdict)
        {
            case GlassSurface.GlassFrameVerdict.Composed:
                _count = 0;
                return false;

            case GlassSurface.GlassFrameVerdict.Skipped:
                /* 注意这里**故意**什么都不做（不清零）。
                 * 以前"没干活"会走到 `rc >= 0` 分支把计数清零，这就是 TD-09。 */
                return false;

            default:
                /* 累加但**封顶**在阈值：`_count` 只用来记日志和判断，
                 * 不封顶的话"玻璃已经撤了但线程还在跑"的那几拍会把它推到几千。 */
                if (_count < GiveUpAfter)
                {
                    _count++;
                }
                return _count >= GiveUpAfter;
        }
    }

    /// <summary>
    /// 直接喂原生侧返回码的便捷重载（内部按 <see cref="GlassSurface.Classify"/> 翻成判定）。
    ///
    /// 保留它是因为调用点手里本来就只有一个 `int rc` —— 让调用点自己调 `Classify`
    /// 再传进来，等于把"判据"和"接线"又拆成两处，正是本缺陷的形状。
    /// </summary>
    public bool Record(int rc) => Record(GlassSurface.Classify(rc));
}
