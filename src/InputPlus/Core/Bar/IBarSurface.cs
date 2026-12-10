using System;
using System.Collections.Generic;
using InputPlus.Core.Interop;

namespace InputPlus.Core.Bar;

/// <summary>
/// 横条"表面"：一块能把引擎图标摆出来的东西。
///
/// 为什么要有这层接口：<see cref="BarService"/> 住在 <c>Core</c>，
/// 而真正的窗口在 <c>UI</c> —— 这个项目一直守"Core 不引用 UI"这条线
/// （<c>Core</c> 里不该出现 <c>System.Windows.Window</c> 的实现依赖）。
/// 有了它，服务只管策略（什么时候弹、点了干什么、什么时候收），
/// 窗口只管画。自检也能拿一个假表面把策略整条跑一遍。
/// </summary>
/// <remarks>
/// 是 <c>public</c> 而不是 <c>internal</c>：实现它的窗口由 XAML 生成器声明成
/// <c>public partial class</c>（见 obj/.../Xxx.g.cs），而 public 类型不能实现
/// 一个比它更不可见的接口（CS0061）。把接口提成 public 是唯一不改生成代码的办法。
/// </remarks>
public interface IBarSurface
{
    /// <summary><c>GetWindowRect</c> 用的窗口句柄。0 = 还没建出来。</summary>
    IntPtr Handle { get; }

    /// <summary>当前是否可见（只在界面线程上读）。</summary>
    bool IsVisible { get; }

    /// <summary>排版后的实际宽（DIP）。日志里那行 "bar shown w=…" 取的就是它。</summary>
    double ActualWidth { get; }

    /// <summary>排版后的实际高（DIP）。</summary>
    double ActualHeight { get; }

    /// <summary>当前承载的文字（点搜索类引擎时取它）。</summary>
    string CurrentText { get; }

    /// <summary>
    /// 点了某个引擎（或"执行选中的这一批"）。
    ///
    /// 为什么是**一批**而不是一个：按住 Shift 点几下是"多选"，松开 Shift 再点一下
    /// 就是"把选中的这些一起执行"。窗口只负责算出这一批是哪几个（用
    /// <see cref="BarMultiSelect.Plan"/>），执行与收起仍然是服务的活。
    /// 没有选中项时这一批里就是被点的那一个 —— 老行为不变。
    /// </summary>
    event Action<IReadOnlyList<BarEngineItem>>? PickedMany;

    /// <summary>用户点了右端那个 <c>≡</c>：请求打开网格页（服务负责开窗与句柄白名单）。</summary>
    event Action? GridRequested;

    /// <summary>
    /// 用户拖完了顺序：这一批名字就是新的 <see cref="BarSettings.Items"/>（按显示顺序）。
    ///
    /// 为什么窗口不自己存：存盘要知道整个 <c>AppSettings</c> 与防抖队列，
    /// 那是宿主的活。窗口只报"用户把顺序改成了这样"，落盘由 <see cref="BarService"/> 做
    /// —— 与"窗口不认识引擎逻辑"这条线一致。
    /// </summary>
    event Action<IReadOnlyList<string>>? Reordered;

    /// <summary>在锚点（屏幕物理像素）附近弹出。</summary>
    void ShowBar(string text, NativeMethods.POINT anchor, IReadOnlyList<BarEngineItem> items, BarSettings settings);

    /// <summary>
    /// 暂停/恢复自动收起。
    ///
    /// 网格页打开期间横条必须留在原地（用户是从它上面点过去的，
    /// 它一消失，网格页看起来就像凭空冒出来的）。恢复时计时**重新开始**，
    /// 否则"暂停了两秒再恢复，第一个 Tick 立刻把条收掉"。
    /// </summary>
    void HoldOpen(bool hold);

    /// <summary>收起（不销毁）。</summary>
    void HideBar();

    /// <summary>真销毁（退出时）。</summary>
    void Shutdown();
}
