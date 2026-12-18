using System.Runtime.InteropServices;

namespace InputPlus.Core.Input;

/// <summary>
/// `iphook.dll` 的 P/Invoke 封装 —— InputPlus 的原生低级键盘钩子。
///
/// ## 为什么需要它
///
/// `KeyboardHook.cs` 那套是用 C# 装的，跑在托管层。GC 的 stop-the-world 一停，
/// 低级钩子回调就赶不上 Windows 给的 300ms 预算，系统直接把钩子摘掉。
/// 2026-12-02 现场：文件索引重建把主进程压到 170%~320% CPU，Alt 的 KEYUP 丢掉，
/// 系统认为 Alt 一直按着，用户在键盘上按什么都是 Alt 组合键 —— "键盘失灵"。
///
/// 原生层没有 GC，回调实测 0.3 微秒，跟 C# 那边的 1.86 毫秒差三个数量级。
///
/// ## 用法（双轨：原生优先，不可用就退回 C#）
///
/// ```csharp
/// if (NativeHook.TryStart())
/// {
///     // 走原生：用 Drain 取事件，用 PushSwallowTable 下发吞键策略
/// }
/// else
/// {
///     // 原生不可用（dll 缺失 / 装不上）→ 沿用 KeyboardHook.cs，行为完全不变
/// }
/// ```
///
/// ## 线程约定
///
/// * `Drain` 可以在任意线程调，但只该有一个线程在取（SPSC 队列）
/// * `PushSwallowTable` / `SetSwallowEnabled` 随时可调，内部是原子位操作
/// * 钩子回调**绝不**进 C#，所有交互都是 C# 主动拉
/// </summary>
internal static class NativeHook
{
    private const string Dll = "iphook.dll";

    /// <summary>与 Rust 侧 `HookEvent` 一一对应，32 字节。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct HookEvent
    {
        public ulong Seq;
        public uint Vk;
        public uint Down;
        public int Level;
        public uint Flags;
        public ulong TimeNs;
    }

    /// <summary>事件队列容量（与 Rust 的 RING_CAP 一致）。</summary>
    public const int RingCapacity = 1024;

    // ── 生命周期 ──
    [DllImport(Dll)] private static extern int iphook_start();
    [DllImport(Dll)] private static extern int iphook_stop();
    [DllImport(Dll)] private static extern int iphook_is_running();
    [DllImport(Dll)] private static extern int iphook_hook_installed();
    [DllImport(Dll)] private static extern int iphook_rearm();
    [DllImport(Dll)] private static extern ulong iphook_rearms();
    [DllImport(Dll)] private static extern int iphook_force_strip();
    [DllImport(Dll)] private static extern ulong iphook_stripped();
    [DllImport(Dll)] private static extern ulong iphook_os_stripped();

    // ── 事件流 ──
    [DllImport(Dll)] private static extern uint iphook_drain([Out] HookEvent[] buffer, uint cap);
    /* 泵强制重建时的"消费代次"绑定（新 dll 才有）。旧 dll 缺导出时下面两个包装
     * 会吞掉 EntryPointNotFoundException/DllNotFoundException，降级为"不修"。 */
    [DllImport(Dll)] private static extern uint iphook_drain_epoch([Out] HookEvent[] buffer, uint cap, ulong epoch);
    [DllImport(Dll)] private static extern void iphook_bind_consumer(ulong epoch);
    [DllImport(Dll)] private static extern uint iphook_pending();
    [DllImport(Dll)] private static extern ulong iphook_dropped();
    [DllImport(Dll)] private static extern void iphook_ring_clear();

    /// <summary>
    /// 阻塞等一个按键事件（K1）。返回 0 = 有事件、1 = 超时、2 = 没有事件对象。
    ///
    /// 原生侧在 <c>push_event</c> 里 <c>SetEvent</c>，所以"没有按键时一个唤醒都没有"。
    /// 以前宿主泵是 <c>Thread.Sleep(2)</c> 空转 —— 每秒 500 次唤醒、整夜常驻，
    /// 在笔记本上就是白白多出来的耗电。
    /// </summary>
    [DllImport(Dll)] private static extern uint iphook_wait(uint timeoutMs);

    // ── 统计 ──
    [DllImport(Dll)] private static extern ulong iphook_event_count();
    [DllImport(Dll)] private static extern ulong iphook_down_count();
    [DllImport(Dll)] private static extern ulong iphook_up_count();
    [DllImport(Dll)] private static extern ulong iphook_max_callback_ns();
    [DllImport(Dll)] private static extern ulong iphook_avg_callback_ns();
    [DllImport(Dll)] private static extern void iphook_reset_stats();

    // ── 吞键决策表 ──
    [DllImport(Dll)] private static extern void iphook_swallow_enabled(int on);
    [DllImport(Dll)] private static extern void iphook_swallow_set(uint vk, int on);
    [DllImport(Dll)] private static extern void iphook_swallow_set_mods(uint vk, uint mask);
    [DllImport(Dll)] private static extern void iphook_swallow_clear();
    [DllImport(Dll)] private static extern ulong iphook_swallowed_count();

    /// <summary>K2：Win 组合键被吞后补一次 Ctrl 伪装（见 <see cref="SetDisguise"/>）。</summary>
    [DllImport(Dll)] private static extern void iphook_disguise_enabled(int on);

    // ── 修饰键卡住自动释放 ──
    [DllImport(Dll)] private static extern uint iphook_phys_mods();
    [DllImport(Dll)] private static extern ulong iphook_auto_released();
    [DllImport(Dll)] private static extern void iphook_set_release_after_ms(uint ms);
    [DllImport(Dll)] private static extern uint iphook_release_mods_now();

    private static volatile bool _started;

    /// <summary>
    /// 还有几个 <see cref="KeyboardHook"/> 实例在用这条原生钩子（引用计数）。
    ///
    /// **为什么必须有**：iphook 是**进程级单例**（Rust 侧一个全局状态），而
    /// <see cref="KeyboardHook"/> 可以被实例化多条（引擎一条、手势模块自建一条）。
    /// 2026-12-03 现场：手势模块改成"复用引擎的鼠标钩子"之后，把它自建那条
    /// Dispose 掉 → `KeyboardHook.Stop()` 里那句 `NativeHook.Stop()` 把**整个进程**
    /// 的原生钩子停了；而引擎那条的 `_nativeMode` 仍为 true，它以为自己还在跑。
    /// 结果是"启动约 2 秒后键盘彻底失灵，直到看门狗十几秒后重装"——
    /// 用户看到的正是"一启动就开 Qbar，怎么打都没反应；过一会儿别的程序又能用"。
    ///
    /// 语义：谁 TryStart 成功谁持有一份引用，Stop 只减自己那一份，
    /// 减到 0 才真的停。多减不会压成负数（钳到 0）。
    ///
    /// ★ 2026-12-04（BUG-05）：`_started` 与 `_refs` 的**判断-动作必须成对原子** ——
    /// 单独一个原子计数不够。v1.7.90 那次 P0 只加了引用计数，没有把
    /// 「先看 `_started`，再决定加不加 / 减不减引用」收进同一个临界区，于是：
    ///   · 界面线程（`FeedFromRaw` → `RestartHook`）与看护后台线程
    ///     （`AppHost.HookHost.CheckHookTraffic` → `Engine.RestartHook`）
    ///     在**同一个失联现场**的同一时间窗里各调一次；
    ///   · B 在 `Stop()` 的 `finally` 里 `_started = false; Exchange(_refs, 0)`
    ///     会把 A 刚加上的那一份引用抹成 0；
    ///   · 或 A 读到 `_started == true` → `Increment`（变 2）→ `return IsActive`，
    ///     而 B 恰好已 `Decrement` 到 1 并 return —— A 拿到的 `IsActive` 是 false →
    ///     `TryStartNative` 返回 false → **A 退回托管 C# 钩子**，于是同一个进程里
    ///     原生钩子与托管钩子并存，同一个按键被两条链各判一次（动作双触发）；
    ///     而 A 那一份引用永远没人还，原生钩子此后再也停不掉。
    /// 修法：整段 `TryStart` / `Stop` 收进 <see cref="LifecycleGate"/>。
    /// </summary>
    private static int _refs;

    /// <summary>
    /// `_started` 与 `_refs` 的判断-动作对必须成对原子（见 <see cref="_refs"/> 的说明）。
    /// 只锁生命周期这两个方法，**不锁** `Drain` / 吞键表等热路径。
    /// </summary>
    private static readonly object LifecycleGate = new();

    private static readonly HookEvent[] DrainBuffer = new HookEvent[256];

    /// <summary>原生钩子当前是否可用（启动成功且句柄在手）。</summary>
    public static bool IsActive => _started && iphook_is_running() != 0 && iphook_hook_installed() != 0;

    /// <summary>
    /// 钩子句柄此刻是不是还挂在系统链上（诊断用）。
    ///
    /// 与 <see cref="IsActive"/> 的区别：这里只问"句柄在不在"，不要求 `running`。
    /// 排查"钩子静默收不到键"时，两个数一起看才能分清
    /// "被系统摘了（句柄 0）"和"句柄还在但收不到（桌面/权限/输入队列问题）"。
    /// </summary>
    public static bool HookInstalled
    {
        get
        {
            try { return _started && iphook_hook_installed() != 0; }
            catch (Exception ex) { CoreLog.Swallow(ex, "探测原生钩子句柄"); return false; }
        }
    }

    /// <summary>
    /// 尝试启动原生钩子。返回 false 表示这条路走不通 —— 调用方应当**原样沿用**
    /// 现有的 C# 钩子，不要因为这里失败而改变任何行为。
    ///
    /// ★ 2026-12-04（BUG-05）：整段收进 <see cref="LifecycleGate"/> ——
    /// 「先看 `_started`，再决定加不加引用」这个判断-动作对必须是原子的。
    /// </summary>
    public static bool TryStart()
    {
        lock (LifecycleGate)
        {
            if (_started)
            {
                /* ★ 2026-12-04（BUG-05）补的一格：`_started == true` 但 `IsActive == false`
                 * = 钩子已被系统摘掉。此时**不能**只加一份孤儿引用就返回 false ——
                 * 调用方会退回托管 C# 钩子（原生 + 托管并存，同一个按键被两条链各判一次），
                 * 而这一份引用永远没人归还，原生钩子此后再也停不掉。
                 * 正确做法：先停干净再重装。 */
                if (!IsActive)
                {
                    CoreLog.Warn("[原生钩子] 标记为已启动但句柄不在（被系统摘掉）：先停干净再重装");
                    TeardownLocked();
                }
                else
                {
                    /* 已经有别人在用：只加一份引用，绝不重复 iphook_start。 */
                    Interlocked.Increment(ref _refs);
                    return true;
                }
            }

            try
            {
                int rc = iphook_start();
                if (rc != 0)
                {
                    CoreLog.Warn($"[原生钩子] 启动失败，rc={rc}，沿用 C# 钩子");
                    return false;
                }
                _started = true;
                Interlocked.Exchange(ref _refs, 1);   // 首启：记第一份引用
                Swallow.ResetPushed();
                /* 显式把"按时间强拆修饰键"关掉：默认值必须是关的（Rust 侧也是 0）。
                 * 按时间猜"人手松了"必然误伤长按修饰键的操作（按住 Shift 拖鼠标选字、
                 * 按住 Alt 悬停菜单），2026-12-02 现场就是"一用鼠标选区就断"。 */
                try { iphook_set_release_after_ms(0); } catch { /* 旧 dll 没有这个导出 */ }
                return IsActive;
            }
            catch (DllNotFoundException)
            {
                CoreLog.Info("[原生钩子] 未找到 iphook.dll，沿用 C# 钩子");
                return false;
            }
            catch (EntryPointNotFoundException ex)
            {
                CoreLog.Warn("[原生钩子] iphook.dll 版本不匹配：" + ex.Message + "，沿用 C# 钩子");
                return false;
            }
            catch (Exception ex)
            {
                CoreLog.Swallow(ex, "启动原生钩子");
                return false;
            }
        }
    }

    /// <summary>停止原生钩子。幂等。</summary>
    public static void Stop()
    {
        lock (LifecycleGate)
        {
            if (!_started)
            {
                return;
            }

            /* 引用计数：还有人（引擎/手势/其它 KeyboardHook 实例）在用时只减自己那份。
             * 漏了这一句的表现见 _refs 的注释：停掉一条实例，整个进程的键盘失灵。 */
            int left = Interlocked.Decrement(ref _refs);
            if (left > 0) return;
            if (left < 0) Interlocked.Exchange(ref _refs, 0);
            TeardownLocked();
        }
    }

    /// <summary>
    /// 真的把原生钩子停掉（调用方必须已持有 <see cref="LifecycleGate"/>）。
    ///
    /// ★ 2026-12-04（BUG-05）：`_started = false` 与 `_refs = 0` 收进同一个临界区，
    /// 不会把并发的 `TryStart` 刚加的那一份引用抹掉。
    /// </summary>
    private static void TeardownLocked()
    {
        try
        {
            iphook_swallow_clear();
            Swallow.ResetPushed();
            iphook_stop();
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "停止原生钩子");
        }
        finally
        {
            _started = false;
            Interlocked.Exchange(ref _refs, 0);
        }
    }

    /// <summary>
    /// 取走一批事件，返回实际取到的条数（0 表示这次没有）。
    /// 缓冲区是静态复用的，调用方拿到的是**副本**语义：用完即弃，别持有。
    /// </summary>
    public static int Drain(out HookEvent[] buffer, int max = 256)
    {
        buffer = DrainBuffer;
        if (!IsActive)
        {
            return 0;
        }
        int cap = Math.Min(max, DrainBuffer.Length);
        try
        {
            return (int)iphook_drain(DrainBuffer, (uint)cap);
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "drain 原生事件");
            return 0;
        }
    }

    /// <summary>这个 dll 是否支持消费代次绑定（旧 dll 缺导出时为 false，调用方必须降级为"不修"）。</summary>
    internal static bool EpochBindingSupported => !_epochUnsupported;
    private static volatile bool _epochUnsupported;

    /// <summary>
    /// 带代次取事件：只有当前绑定的那一代消费者能取到，旧泵一行都拿不到（也不会推进 read_pos）。
    /// 旧 dll 没有 <c>iphook_drain_epoch</c> 时静默降级为 0 —— 调用方据此退回普通 <see cref="Drain"/>。
    /// </summary>
    internal static uint DrainEpoch(ulong epoch, out HookEvent[] buffer, int max = 256)
    {
        buffer = DrainBuffer;
        if (!IsActive || _epochUnsupported) return 0;
        int cap = Math.Min(max, DrainBuffer.Length);
        try
        {
            return iphook_drain_epoch(DrainBuffer, (uint)cap, epoch);
        }
        catch (EntryPointNotFoundException)
        {
            _epochUnsupported = true;
            return 0;
        }
        catch (DllNotFoundException)
        {
            _epochUnsupported = true;
            return 0;
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "drain 原生事件（代次）");
            return 0;
        }
    }

    /// <summary>设计里的单参签名：只问"取到几条"，缓冲区仍是静态复用的那一块。</summary>
    internal static uint DrainEpoch(ulong epoch) => DrainEpoch(epoch, out _, 256);

    /// <summary>
    /// 绑定新的消费代次并丢弃旧泵留下的积压；<c>seq</c> 仍单调，故不会重复/乱序。
    /// 旧 dll 缺导出时只是记一次日志并置位降级标志，**绝不抛异常打崩泵线程**。
    /// </summary>
    internal static void BindConsumer(ulong epoch)
    {
        if (_epochUnsupported) return;
        try
        {
            iphook_bind_consumer(epoch);
        }
        catch (EntryPointNotFoundException)
        {
            _epochUnsupported = true;
            CoreLog.Warn("[原生钩子] 这个 iphook.dll 不支持消费代次绑定，强制重建泵的功能不可用（降级为只报不修）");
        }
        catch (DllNotFoundException)
        {
            _epochUnsupported = true;
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "绑定原生泵消费代次");
        }
    }

    /// <summary>队列里还有多少条待取。</summary>
    public static uint Pending()
    {
        try { return iphook_pending(); } catch { return 0; }
    }

    /// <summary>
    /// 阻塞等一个按键事件（K1）。true = 等到了（或有超时之外的返回），false = 超时。
    ///
    /// dll 里没有 <c>iphook_wait</c>（旧 dll）时返回 false 并由调用方退回 Sleep ——
    /// 这条路径必须是"退得回去"的：钩子宿主是个可选依赖，缺了照样要能跑。
    /// </summary>
    public static bool WaitForEvent(int timeoutMs)
    {
        if (!IsActive) return false;
        try
        {
            uint rc = iphook_wait((uint)Math.Max(1, timeoutMs));
            /* 0 = 有事件；1 = 超时；2 = 原生侧没有事件对象（极旧 dll / 创建失败）。 */
            return rc == 0;
        }
        catch (EntryPointNotFoundException)
        {
            _waitUnsupported = true;
            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>原生 dll 不提供 <c>iphook_wait</c>（旧版）—— 泵要退回 Sleep 轮询。</summary>
    private static volatile bool _waitUnsupported;
    public static bool WaitUnsupported => _waitUnsupported;

    /// <summary>队列满丢弃的累计条数。持续增长说明 drain 不够勤。</summary>
    public static ulong Dropped()
    {
        try { return iphook_dropped(); } catch { return 0; }
    }

    /// <summary>清掉当前积压（接管/恢复之前用）。</summary>
    public static void ClearRing()
    {
        try { iphook_ring_clear(); } catch { /* 预期内 */ }
    }

    // ── 吞键策略下发 ──

    /// <summary>
    /// 把"哪些 vk、在哪些修饰键组合下要吞"推给原生层 —— **只翻转变化的位**。
    ///
    /// 以前的写法是"关总闸 → 清空整表 → 逐位重填 → 开总闸"。那中间每一个 vk
    /// 都有一小段"谁都能过"的窗口：层切得勤的时候（连按 Caps+键）就会偶发漏键。
    ///
    /// 2026-12-02 又加了修饰键维度：
    /// 只按 vk 判断会把"层里绑了 a"错当成"任何情况按 a 都吞"，于是层里的
    /// Ctrl+C、Shift+方向键也被吃掉 —— 用户看到的是"进了层快捷键全没了"。
    /// </summary>
    public static void PushSwallowTable(IReadOnlyCollection<int> vks, bool enable)
    {
        var masks = new Dictionary<int, int>(vks.Count);
        foreach (int vk in vks)
        {
            if (vk is >= 0 and <= 255) masks[vk] = 0xFFFF;
        }
        PushSwallowTable(masks, enable);
    }

    /// <summary>vk → 16 位修饰键掩码（bit1=Ctrl bit2=Shift bit4=Alt bit8=Win）。</summary>
    public static void PushSwallowTable(IReadOnlyDictionary<int, int> vkMasks, bool enable)
    {
        if (!_started)
        {
            return;
        }
        try
        {
            /* 期望值先整体替换（不在表里的 vk 一律清零 —— 退层之后要恢复成"不吞"），
             * 再只写差分。差分由 SwallowTable 算，是纯函数，自检逐格钉住。 */
            Swallow.WantAll(vkMasks);
            foreach (var (vk, mask) in Swallow.PendingWrites())
            {
                SetMask(vk, mask);
                /* 写成功才记账：先记后写的话，写失败会留下"缓存说推了、原生没推"
                 * 的脱节，而那种脱节正是本类要根治的东西。 */
                Swallow.MarkPushed(vk, mask);
            }
            Swallow.SetEnabled(enable);
            iphook_swallow_enabled(enable ? 1 : 0);
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "下发吞键表");
            /* 下发失败就 fail-open：宁可少吞一个键，也不能让键盘卡住。
             * 缓存一起清掉 —— 原生表已经空了，缓存不能还写着"已对齐"。 */
            try { iphook_swallow_clear(); Swallow.ResetPushed(); } catch { /* 预期内 */ }
        }
    }

    /// <summary>
    /// 写单个 vk 的掩码。dll 是旧版（没有 `iphook_swallow_set_mods` 导出）时
    /// 退化成"有这个键就吞"，行为与加维度之前一致 —— 老 dll 也得能用。
    /// </summary>
    private static void SetMask(int vk, int mask)
    {
        if (!_modsUnsupported)
        {
            try
            {
                iphook_swallow_set_mods((uint)vk, (uint)mask);
                return;
            }
            catch (EntryPointNotFoundException)
            {
                _modsUnsupported = true;
                CoreLog.Warn("[原生钩子] 这个 iphook.dll 不支持修饰键维度，退回按 vk 整键吞");
            }
        }
        iphook_swallow_set((uint)vk, mask != 0 ? 1 : 0);
    }

    private static bool _modsUnsupported;

    /// <summary>
    /// 吞键表的唯一一份账（期望值 + 已推值 + 总闸）。
    ///
    /// 以前这里是裸的 `LastMask[256]`，只管"已推值"；期望值散在
    /// `HotkeyEngine` 的字典里，两边没有对账（见 <see cref="SwallowTable"/> 的注释）。
    /// </summary>
    private static readonly SwallowTable Swallow = new();

    /// <summary>诊断：吞键表里"期望与已推不一致"的 vk 个数（正常恒为 0）。</summary>
    internal static int SwallowDrift => Swallow.DriftCount;

    /// <summary>自检用：当前期望的掩码。</summary>
    internal static int SwallowWantedMaskOf(int vk) => Swallow.WantedMaskOf(vk);

    /// <summary>自检用：当前记着"已推下去"的掩码。</summary>
    internal static int SwallowPushedMaskOf(int vk) => Swallow.PushedMaskOf(vk);

    /// <summary>
    /// 只开关总闸，不动表内容（层内切子层时用）。
    /// </summary>
    public static void SetSwallowEnabled(bool enable)
    {
        if (!_started)
        {
            return;
        }
        Swallow.SetEnabled(enable);
        try { iphook_swallow_enabled(enable ? 1 : 0); }
        catch (Exception ex) { CoreLog.Swallow(ex, "切换吞键总闸"); }
    }

    /// <summary>自检用：拦下"单键掩码直写"，用来证明 arm/disarm 真的改了原生表。</summary>
    internal static Action<int, int>? SwallowMaskWriterForTest { get; set; }

    /// <summary>
    /// 立刻把某个 vk 的掩码写进原生表（**同步**，顺带同步差分表）。
    ///
    /// 为什么不能只排一次 <see cref="PushSwallowTable(IReadOnlyDictionary{int,int}, bool)"/>：
    /// 那条路是给"层/绑定变化"用的，投给动作队列（界面线程）异步执行。
    /// 而"预装吞空格"（见 <c>HotkeyEngine.SpaceArm</c>）必须在**下一颗空格到来之前**
    /// 落地 —— 用户打完 `;ipdv` 立刻按空格时，排队的那次下发很可能还没跑，
    /// 于是这颗空格漏到前台，展开后屏幕上就多一个空格。
    ///
    /// `iphook_swallow_set_mods` 只是一次原子写，代价可以忽略。
    /// 差分表 <see cref="SwallowTable"/> 一起更新：全量推表时就不会把它当"已对齐"而漏写回来。
    ///
    /// 返回 false = 原生库没启动（或写失败）。调用方据此决定要不要留痕。
    /// </summary>
    public static bool SetSwallowMaskNow(int vk, int mask)
    {
        int want = mask & 0xFFFF;

        /* 自检探针放在"是否启动"之前：自检进程里原生库通常没有启动，
         * 而用例要证明的正是"引擎有没有按预期改表"，不是 dll 装没装。 */
        if (SwallowMaskWriterForTest is { } spy)
        {
            if (vk is >= 0 and <= 255) spy(vk, want);
            /* 探针也要记账：否则"预装吞空格"在自检里改完表，下一次全量推表会
             * 以为它还没推过而重复写一遍 —— 断言数就对不上了。 */
            Swallow.Want(vk, want);
            Swallow.MarkPushed(vk, want);
            return true;
        }

        if (!_started || vk is < 0 or > 255) return false;
        try
        {
            SetMask(vk, want);
            Swallow.Want(vk, want);
            Swallow.MarkPushed(vk, want);
            return true;
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "直写吞键掩码");
            return false;
        }
    }

    /// <summary>
    /// 让原生层把键盘钩子原地重装一遍。返回 false = 投不进去（线程不在）。
    ///
    /// 为什么要重装：低级钩子被系统静默摘掉之后句柄仍然非零，没有任何 API 能查出来。
    /// 定期"先卸再装"是唯一可靠的兜底，而且必须发生在**装钩子的那条线程**上 ——
    /// 这件事只有原生层自己能做到。
    /// </summary>
    public static bool Rearm()
    {
        if (!_started) return false;
        try
        {
            ulong before = OsStripped();
            bool ok = iphook_rearm() == 0;
            if (ok)
            {
                /* 重装是投递给钩子线程异步做的，所以过 60ms 再看计数：
                 * 如果这次"卸旧钩子"拿到了 ERROR_INVALID_HOOK_HANDLE，说明系统
                 * 早就把它摘了（卸载时返回 ERROR_INVALID_HOOK_HANDLE 的判据）。这是**确认**，不是推断 —— 
                 * 写进可解密的日志，下次再问"为什么掉钩子"就有据可查。 */
                _ = System.Threading.Tasks.Task.Delay(60).ContinueWith(_ =>
                {
                    ulong after = OsStripped();
                    if (after > before)
                    {
                        CoreLog.Warn($"[原生钩子] 系统已把键盘钩子摘掉（累计 {after} 次）—— 本次巡检已原地重装并恢复");
                        KeyboardHook.TraceNote($"os-strip: count={after}");
                    }
                }, System.Threading.Tasks.TaskScheduler.Default);
            }
            return ok;
        }
        catch (EntryPointNotFoundException) { return false; }   // 旧 dll
        catch (Exception ex) { CoreLog.Swallow(ex, "重装原生钩子"); return false; }
    }

    /// <summary>
    /// 系统/第三方摘钩的**确认**次数（判据：卸钩时 `ERROR_INVALID_HOOK_HANDLE`）。
    ///
    /// 和 <see cref="Rearms"/> 的区别：那个是"我们重装了几次"，这个是"其中几次发现
    /// 钩子早就不在链上了"。后者才是"钩子被摘"的铁证。
    /// </summary>
    public static ulong OsStripped()
    {
        try { return iphook_os_stripped(); } catch { return 0; }
    }

    /// <summary>累计原地重装次数（诊断用：正常应该缓慢增长）。</summary>
    public static ulong Rearms()
    {
        try { return iphook_rearms(); } catch { return 0; }
    }

    /// <summary>
    /// **诊断用**：把键盘钩子静默摘掉（卸掉但句柄保持非零）。
    ///
    /// 这就是"被系统/安全软件摘钩"之后的样子 —— 任何 API 都查不出来，
    /// 只能靠"收不到事件"发现。配合 `CLP_HOOK_STRIP_AFTER=<秒>` 可以
    /// 完整复现：摘钩 → 判据触发 → 重装 → 恢复。
    /// </summary>
    public static bool ForceStrip()
    {
        if (!_started) return false;
        try { return iphook_force_strip() == 0; }
        catch (EntryPointNotFoundException) { return false; }   // 旧 dll
        catch (Exception ex) { CoreLog.Swallow(ex, "强制摘钩"); return false; }
    }

    /// <summary>人为摘钩次数（诊断用）。</summary>
    public static ulong Stripped()
    {
        try { return iphook_stripped(); } catch { return 0; }
    }

    public static ulong SwallowedCount()
    {
        try { return iphook_swallowed_count(); } catch { return 0; }
    }

    // ── 修饰键 ──

    /// <summary>物理层判定为"按着"的修饰键位掩码（bit0=LCTRL … bit7=RWIN）。</summary>
    public static uint PhysicalModifiers()
    {
        try { return iphook_phys_mods(); } catch { return 0; }
    }

    /// <summary>累计自动释放次数。</summary>
    public static ulong AutoReleased()
    {
        try { return iphook_auto_released(); } catch { return 0; }
    }

    /// <summary>卡住阈值（毫秒）；0 = 关掉自动释放。</summary>
    public static void SetReleaseAfterMs(uint ms)
    {
        try { iphook_set_release_after_ms(ms); }
        catch (Exception ex) { CoreLog.Swallow(ex, "设置卡键释放阈值"); }
    }

    /// <summary>立刻补发一次抬起，返回释放了几个。</summary>
    public static uint ReleaseModifiersNow()
    {
        try { return iphook_release_mods_now(); } catch { return 0; }
    }

    /// <summary>
    /// Win 组合键被吞掉后补一次 Ctrl 伪装（K2）。
    ///
    /// 不开的话：绑了 `Win+X` 这类键、吞掉之后松手时**开始菜单照样弹出来**
    /// （系统认为用户只按了 Win）。开了之后由原生层在吞键那一刻注入一对 Ctrl，
    /// 只影响"真的吞掉了 Win 组合"这一条路径 —— 没吞就一个事件都不发。
    /// 旧 dll 没有这个导出，`EntryPointNotFoundException` 静默忽略。
    /// </summary>
    public static void SetDisguise(bool on)
    {
        try { iphook_disguise_enabled(on ? 1 : 0); }
        catch (EntryPointNotFoundException) { /* 旧 dll：没有伪装这一项，忽略 */ }
        catch (Exception ex) { CoreLog.Swallow(ex, "设置 Win 键伪装"); }
    }

    // ── 统计 ──

    public static ulong EventCount()
    {
        try { return iphook_event_count(); } catch { return 0; }
    }

    public static ulong MaxCallbackNs()
    {
        try { return iphook_max_callback_ns(); } catch { return 0; }
    }

    public static ulong AvgCallbackNs()
    {
        try { return iphook_avg_callback_ns(); } catch { return 0; }
    }

    /// <summary>
    /// 只探测 dll 能否加载、导出是否齐全，**不装钩子**。
    ///
    /// 给 `--diag` 用：诊断进程自己已经装了一个键盘钩子，不该再往链上挂第二个。
    /// 这个方法只回答"这台机器上这条路走不走得通"。
    /// </summary>
    public static (bool Loadable, string Detail) ProbeLoadable()
    {
        try
        {
            /* 直接调一次导出，而不是 NativeLibrary.TryLoad("iphook.dll")。
             *
             * 区别很致命：单文件发布时 native dll 是**嵌在 exe 里**、运行时解压到
             * 临时目录再由 .NET 的 DllImport 解析器找到的；`NativeLibrary.TryLoad`
             * 按标准 DLL 搜索路径找，压根不认那个解压目录 —— 于是明明打进去了，
             * 探测却报"找不到 iphok.dll"（实测踩过）。
             *
             * 走 DllImport 就和真正启动时是同一条解析路径，探到的结果才有意义。 */
            int running = iphook_is_running();
            return (true, Dll + " 可加载（关键导出齐全，当前 running=" + running + "）");
        }
        catch (DllNotFoundException)
        {
            return (false, "找不到 " + Dll + "（没构建，或没随程序发布）");
        }
        catch (EntryPointNotFoundException ex)
        {
            return (false, Dll + " 版本不匹配：" + ex.Message);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>一行给人看的原生钩子状态，塞进日志/诊断用。</summary>
    public static string Describe()
    {
        if (!_started)
        {
            return "原生钩子：未启用";
        }
        try
        {
            return $"原生钩子：运行中={IsActive} 事件={EventCount()} 吞键={SwallowedCount()} "
                 + $"物理修饰键=0x{PhysicalModifiers():X} 自动释放={AutoReleased()} "
                 + $"重装={Rearms()} 丢弃={Dropped()} "
                 + $"回调最长={MaxCallbackNs() / 1000.0:F2}us 平均={AvgCallbackNs() / 1000.0:F2}us";
        }
        catch (Exception ex)
        {
            return "原生钩子：状态读取失败（" + ex.Message + "）";
        }
    }
}
