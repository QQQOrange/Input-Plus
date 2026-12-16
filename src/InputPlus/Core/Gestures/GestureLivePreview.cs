using System.Collections.Generic;

namespace InputPlus.Core.Gestures;

/// <summary>
/// 录制窗实时预览的节流器（纯逻辑、可自检）。
///
/// 口径照抄全局预判（<c>GestureService.Sample.cs:379</c>）：**至少 3 个新点、且距上次刷新满 20ms**
/// 才放行一次。录制窗在鼠标移动里跑匹配，不节流会明显掉帧 ——
/// 一条快笔在一个界面拍里能进十几个点，光按点数触发等于每一拍都重跑整条管线。
/// </summary>
internal sealed class LivePreviewThrottle
{
    /// <summary>两次刷新之间的最小间隔（毫秒）。与全局预判同值（20ms ≈ 50fps）。</summary>
    public const int IntervalMs = 20;

    /// <summary>两次刷新之间至少要新落几个点。与全局预判同值。</summary>
    public const int MinNewPoints = 3;

    private int _lastCount;
    private long _lastAt;

    /// <summary>
    /// 已经放行过几次（也就是"真的跑了一遍匹配"的次数）。
    /// 给自检读的那颗计数器 —— 节流这回事只能靠数次数证明，看代码看不出来。
    /// </summary>
    public int Runs { get; private set; }

    /// <summary>起手时调用：以"当前已有 <paramref name="pointCount"/> 个点、从未刷新过"为基准。</summary>
    public void ResetTo(int pointCount)
    {
        _lastCount = pointCount;
        _lastAt = 0;
    }

    /// <summary>
    /// 现在该不该刷新一次。返回 true 时就地记下"这次刷新了"。
    /// </summary>
    /// <param name="pointsNow">当前这一笔累计的点数。</param>
    /// <param name="nowMs">当前时刻（<see cref="System.Environment.TickCount64"/> 同源）。</param>
    public bool ShouldRun(int pointsNow, long nowMs)
    {
        if (pointsNow - _lastCount < MinNewPoints) return false;
        if (nowMs - _lastAt < IntervalMs) return false;
        _lastCount = pointsNow;
        _lastAt = nowMs;
        Runs++;
        return true;
    }
}

/// <summary>实时预览这一笔要说的话，按"和结算同源"的结论分四类。</summary>
internal enum PreviewVerdictKind
{
    /// <summary>还没到能判的时候（点太少 / 没有候选）：什么都不显示。</summary>
    Empty,

    /// <summary>会认成某条手势（<see cref="GestureEngineAdapter.Match"/> 给出了非空命中）。</summary>
    Recognized,

    /// <summary>有过阈值的候选，但 <see cref="GestureEngineAdapter.Match"/> 因为两条太像判了歧义 —— 不猜。</summary>
    Ambiguous,

    /// <summary>
    /// 形状上一条都没过阈值，但那一桶里有**通配**手势（<see cref="MouseGesture.IsWildcard"/>）。
    /// 结算最后一步就是通配兜底（<c>GestureService.Query.cs</c> 的 <c>PickStroke</c>），
    /// 所以这一笔照样会认成它 —— 说"没有相似的手势"会是假话。
    /// </summary>
    Wildcard,

    /// <summary>没有过阈值的，但最近一条已经比较接近（显示用途）。</summary>
    Close,

    /// <summary>没有过阈值的，而且最近一条也不接近。</summary>
    Dissimilar,
}

/// <summary>
/// 一次预览的结论：分类 + 相关的几条手势（由调用方负责翻成人话）。
///
/// 只带手势引用与比值，不带任何界面文案 —— 这样它可以被自检直接钉住，
/// 而文案（走语言包）留给界面层拼。
/// </summary>
internal readonly record struct PreviewVerdict(
    PreviewVerdictKind Kind,
    MouseGesture? Hit,
    MouseGesture? Nearest,
    MouseGesture? RunnerUp,
    double NearestRatio,
    MouseGesture? Wildcard)
{
    /// <summary>"没到能判的时候"。</summary>
    public static PreviewVerdict Empty =>
        new(PreviewVerdictKind.Empty, null, null, null, double.PositiveInfinity, null);
}

/// <summary>
/// 把"权威命中结论 + 排名"折成一句该显示什么。
///
/// ★ 这里**不另发明一套判据**：命中与否只认 <see cref="GestureEngineAdapter.Match"/> 的返回；
/// 本类只负责在它返回 null 时，借助排名把那句"为什么没认出来"说清楚（歧义 / 不够近）。
///
/// 为什么"命中为 null 且第一名过阈值"就一定是歧义（而不是别的原因）：
/// <see cref="GestureEngineAdapter.Match"/> 里，只要存在一条 &lt;= 阈值的可比候选（bestDistance &lt;= threshold），
/// 返回 null 的唯一路径就是那条 tie 分支（<c>GestureEngineAdapter.cs:597</c>：bestDistance &gt; tie 且
/// 次佳 - 最佳 &lt;= tie）。所以"null + 第一名过阈值"⟺ 歧义，可由此判定，不必另开诊断出口。
/// </summary>
internal static class GesturePreview
{
    /// <summary>"接近"的展示阈值：最近一条的 d/T 落在这以内就算"还不太像"，否则"不像"。
    /// 纯展示口径，**不参与任何行为判定**（结算只看 <see cref="GestureEngineAdapter.Match"/>）。</summary>
    public const double CloseRatio = 1.3;

    /// <summary>从权威命中与排名折出该显示的结论。</summary>
    /// <param name="hit">结算同一个 <see cref="GestureEngineAdapter.Match"/> 的命中（null = 没认出来）。</param>
    /// <param name="ranking">同一批点、同一批候选的排名（<see cref="GestureRanking.TopN"/>）。</param>
    /// <param name="wildcard">
    /// 那一桶里的通配手势（<see cref="GestureRanking.WildcardForStroke"/>），没有就传 <c>null</c>。
    /// 顺序照抄结算：形状先比，形状全不中才轮到通配。
    /// </param>
    public static PreviewVerdict Decide(
        MouseGesture? hit, IReadOnlyList<RankedGesture>? ranking, MouseGesture? wildcard = null)
    {
        int n = ranking?.Count ?? 0;
        MouseGesture? nearest = n > 0 ? ranking![0].Gesture : null;
        MouseGesture? runnerUp = n > 1 ? ranking![1].Gesture : null;
        double ratio = n > 0 ? ranking![0].Ratio : double.PositiveInfinity;

        if (hit != null)
            return new PreviewVerdict(PreviewVerdictKind.Recognized, hit, nearest ?? hit, runnerUp, ratio, wildcard);

        /* 有候选过阈值、Match 却返回 null：那就是歧义（见类型注释的推导）。
         * 需要次佳才能把"「A」和「B」太像"说完整，所以并要求 runnerUp 存在 ——
         * 这条在数学上恒成立：Match 返回 null 且 bestDistance <= threshold 时，
         * tie 分支必然已经看到了一个有限的 secondDistance（否则 d 都在阈值内却不并列，
         * 那不是歧义，而是命中）。 */
        if (nearest != null && ranking![0].WithinThreshold && runnerUp != null)
            return new PreviewVerdict(PreviewVerdictKind.Ambiguous, null, nearest, runnerUp, ratio, wildcard);

        /* 形状不中、但有通配：这一笔会认成通配那条（结算最后一步）。
         * 这时报"距离/不像"是错的 —— 用户松手就是会触发它。 */
        if (wildcard != null)
            return new PreviewVerdict(PreviewVerdictKind.Wildcard, null, nearest, runnerUp, ratio, wildcard);

        if (nearest == null)
            return PreviewVerdict.Empty;

        if (ratio <= CloseRatio)
            return new PreviewVerdict(PreviewVerdictKind.Close, null, nearest, runnerUp, ratio, null);

        return new PreviewVerdict(PreviewVerdictKind.Dissimilar, null, nearest, runnerUp, ratio, null);
    }
}
