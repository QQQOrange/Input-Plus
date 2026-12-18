using InputPlus.Core;
using InputPlus.Core.Input;
using InputPlus.UI;

namespace InputPlus;

/// <summary>
/// 自检：跨进程状态"以可观察事实为准"（P0-2）。
///
/// 只验纯函数与"最新值槽"的语义，不启动宿主、不碰全局钩子。
/// </summary>
public static partial class SelfTest
{
    private static void TestHostState()
    {
        /* ① 往返编解码：32 种组合逐个走 wire，任何一位丢失都会让"补发"变成错状态。 */
        int roundTrips = 0;
        for (int mask = 0; mask < 32; mask++)
        {
            var s = new HookHost.HostStateSnapshot(
                (mask & 1) != 0, (mask & 2) != 0, (mask & 4) != 0,
                (mask & 8) != 0, (mask & 16) != 0);
            string wire = HookHost.ToHostStateWire(s);
            HookHost.HostStateSnapshot? back = HookHost.ParseHostState(wire);
            if (back == s && wire.StartsWith(HookHost.StateCommandPrefix + " ", StringComparison.Ordinal))
                roundTrips++;
        }
        Check("宿主状态：STATE wire 往返 32 种组合无损", roundTrips == 32, $"往返成功 {roundTrips}/32");

        /* 坏行一律不认：宁可不下结论，也不能把宿主状态改成"半个真值"。 */
        bool junkRejected =
               HookHost.ParseHostState(null) == null
            && HookHost.ParseHostState("") == null
            && HookHost.ParseHostState("STATE") == null
            && HookHost.ParseHostState("STATE 1 0 1") == null
            && HookHost.ParseHostState("STATE 1 0 1 0 x") == null
            && HookHost.ParseHostState("SNIPSCOPE 1") == null;   // 老协议不能被当成新状态
        Check("宿主状态：格式不对/旧协议的行解析为 null", junkRejected);

        /* ② 幂等：连发两次同一份快照，闸门深度不许翻倍；
         * 再发一份全关的快照，闸门必须收回（"回到自家窗口"那一格靠它）。 */
        SnippetScope.Reset();
        var open = new HookHost.HostStateSnapshot(true, true, true, true, true);
        HookHost.ApplyHostState(open, null);
        bool first = SnippetScope.ExpandedByPopup;
        int depthAfterFirst = SnippetScope.Depth;
        HookHost.ApplyHostState(open, null);
        bool second = SnippetScope.ExpandedByPopup;
        int depthAfterSecond = SnippetScope.Depth;
        HookHost.ApplyHostState(default, null);
        bool closed = !SnippetScope.ExpandedByPopup;
        Check("宿主状态：ApplyHostState 连发两次幂等（闸门不叠加）",
            first && second && depthAfterFirst == 1 && depthAfterSecond == 1 && closed,
            $"深度 {depthAfterFirst}→{depthAfterSecond}，收回={closed}");
        SnippetScope.Reset();

        /* ③ 最新值槽：发送失败必须留槽；期间状态翻了要被新值覆盖；
         * 成功后只清"我推出去的那个值"，再 flush 一次什么都不发。 */
        string? slot = HookHost.ToHostStateWire(
            new HookHost.HostStateSnapshot(true, false, false, false, false));
        var sent = new List<string>();
        bool blocked = AppHost.TryFlushLatestState(ref slot, line => { sent.Add(line); return false; });
        bool kept = slot != null;
        string latest = HookHost.ToHostStateWire(
            new HookHost.HostStateSnapshot(false, true, false, true, false));
        slot = latest;
        bool flushed = AppHost.TryFlushLatestState(ref slot, line => { sent.Add(line); return true; });
        bool cleared = slot == null;
        bool noop = AppHost.TryFlushLatestState(ref slot, line => { sent.Add(line); return true; });
        Check("宿主状态：最新值槽失败留槽、新值覆盖、成功清槽、无待发不发送",
            !blocked && kept && flushed && cleared && noop
            && sent.Count == 2 && sent[1] == latest,
            $"发送 {sent.Count} 次，槽清空={cleared}");

        /* ④ 断线重连补发：第一次连接槽满（false），第二次连接（重连）把同一状态送出去。
         * 这一条钉的是"状态丢了不会永久失联" —— 老行为是一次性命令，丢了就没了。 */
        string? reconnectSlot = HookHost.ToHostStateWire(
            new HookHost.HostStateSnapshot(true, false, false, true, true));
        var reconnectSent = new List<string>();
        AppHost.TryFlushLatestState(ref reconnectSlot, line => { reconnectSent.Add(line); return false; });
        AppHost.TryFlushLatestState(ref reconnectSlot, line => { reconnectSent.Add(line); return true; });
        Check("宿主状态：断线时留在槽里、重连后补发同一份真值",
            reconnectSent.Count == 2 && reconnectSent[0] == reconnectSent[1]
            && reconnectSlot == null);

        /* ⑤ OrphanScopeExpired 真值表 —— 含"回到自家窗口"那一格：
         * 泛一直开着、missSince 已经记了，但前台又回到本程序时，兜底不能误收闸门。 */
        Check("闸门兜底：前台不是本程序且超时 → 判无人认领",
            HookHost.OrphanScopeExpired(true, false, 1000, 1000 + HookHost.OrphanScopeGraceMs,
                                        HookHost.OrphanScopeGraceMs));
        Check("闸门兜底：回到自家窗口 → 不判无人认领（靠 STATE 补发真值）",
            !HookHost.OrphanScopeExpired(true, true, 1000, 1000 + HookHost.OrphanScopeGraceMs * 2,
                                         HookHost.OrphanScopeGraceMs));
        Check("闸门兜底：闸门没开 → 永远不判无人认领",
            !HookHost.OrphanScopeExpired(false, false, 1000, 999999, HookHost.OrphanScopeGraceMs));
        Check("闸门兜底：还没开始计时 → 不判无人认领",
            !HookHost.OrphanScopeExpired(true, false, 0, 999999, HookHost.OrphanScopeGraceMs));
        Check("闸门兜底：没到宽限期 → 不抢跑",
            !HookHost.OrphanScopeExpired(true, false, 1000, 1000 + HookHost.OrphanScopeGraceMs - 1,
                                         HookHost.OrphanScopeGraceMs));

        /* ⑥ 接线（D26）：两个补发点都登记在代码里，只写纯函数不接调用点等于没修。
         * 宿主侧忽略未知 STATE 行，所以新增这一行对旧宿主零副作用。 */
        bool wired = AppHost.HostStateCheckpoints.Length == 2
            && AppHost.HostStateCheckpoints[0].Contains("PumpHookTraffic", StringComparison.Ordinal)
            && AppHost.HostStateCheckpoints[1].Contains("StartHookHostControlPipe", StringComparison.Ordinal);
        Check("宿主状态：补发调用点已接（3s 巡检 + 控制管道重连）", wired,
            string.Join(" / ", AppHost.HostStateCheckpoints));
    }
}
