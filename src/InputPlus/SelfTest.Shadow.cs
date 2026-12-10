using InputPlus.Core.Glass;
using InputPlus.UI;

namespace InputPlus;

/// <summary>
/// 自检：浮层阴影（v1.8.14）。
///
/// 这条设置有两种落点，**两处都必须离线可证**，否则"开关是死的"这种缺陷
/// 只能靠肉眼对比截图发现：
///
///   1. 玻璃面（横条 / 展开面板 / 网格页）—— 投影由原生着色器画，
///      开关最终变成一个数字：<see cref="LiquidRuntime.ShadowStrength"/>。纯函数，直接钉。
///   2. 纯 WPF 浮层（右键菜单卡 / 文件对话框横条 / 搜索面板）——
///      三个共享的 <c>DropShadowEffect</c> 实例，<see cref="OverlayShadow.Apply"/> 改它们的
///      不透明度与模糊半径。这里核对"关掉真的变 0"和"打开能逐字还原出厂值"。
///
/// 全程不建窗口、不碰真实配置 —— 断言里的常量就是 XAML 里原来写死的那几个数。
/// </summary>
public static partial class SelfTest
{
    private static void TestOverlayShadow()
    {
        /* ── 一、玻璃面：开关 × 滑杆 → shadow_strength ── */

        /* 关掉时必须**精确 0**，不是"很小"。着色器里 shadowA = saf*saf*SHADOW_S，
         * 只要不是 0，面板外那圈像素就不等于 (0,0,0,0)，用户看到的"完全无影"就不成立。 */
        CheckNear("玻璃投影：关 → 滑杆拉满也是 0", LiquidRuntime.ShadowStrength(false, 100), 0f);
        CheckNear("玻璃投影：关 → 滑杆为 0 也是 0", LiquidRuntime.ShadowStrength(false, 0), 0f);
        /* 打开时按滑杆百分比换算，满值 0.6（与 FromPercent(p, 0.6) 同一个口径）。 */
        CheckNear("玻璃投影：开 + 100% → 0.6", LiquidRuntime.ShadowStrength(true, 100), 0.6f);
        /* 出厂 8% → 0.048。这条钉住的是"默认关之所以看不出变化"的依据：
         * 8% 换算出来只有 0.048，肉眼本来就看不见。 */
        CheckNear("玻璃投影：开 + 出厂 8% → 0.048", LiquidRuntime.ShadowStrength(true, 8), 0.048f, 1e-5f);
        CheckNear("玻璃投影：开 + 0% → 0", LiquidRuntime.ShadowStrength(true, 0), 0f);

        /* ── 二、纯 WPF 浮层：绑定源属性的启停 ── */

        Check("纯 WPF 浮层：受管 3 张（菜单卡 / 对话框横条 / 搜索面板）",
              OverlayShadow.SurfaceCount == 3, OverlayShadow.SurfaceCount.ToString());

        /* 出厂参数与 XAML 里原来写死的值逐项对齐 —— 对齐了才有资格说"打开 = 改造前的样子"。 */
        (double Blur, double Opacity) menu = OverlayShadow.Factory(0);
        (double Blur, double Opacity) dialog = OverlayShadow.Factory(1);
        (double Blur, double Opacity) search = OverlayShadow.Factory(2);
        CheckNear("出厂参数：菜单卡 16 / 0.18", (float)menu.Blur, 16f);
        CheckNear("出厂参数：菜单卡不透明度 0.18", (float)menu.Opacity, 0.18f);
        CheckNear("出厂参数：对话框横条 16 / 0.38", (float)dialog.Blur, 16f);
        CheckNear("出厂参数：对话框横条不透明度 0.38", (float)dialog.Opacity, 0.38f);
        CheckNear("出厂参数：搜索面板 26 / 0.35", (float)search.Blur, 26f);
        CheckNear("出厂参数：搜索面板不透明度 0.35", (float)search.Opacity, 0.35f);

        /* 先记下进入时的状态：本方法可能在"用户配置=开"的进程里跑（--selftest 读真配置），
         * 结束时必须还回去，否则排在后面的窗口类自检会看到被我们改过的投影。 */
        bool before = OverlayShadow.Enabled;

        OverlayShadow.Apply(false);
        Check("关：Enabled = false", !OverlayShadow.Enabled);
        for (int i = 0; i < OverlayShadow.SurfaceCount; i++)
        {
            /* 关掉时绑定源返回 **null**，而不是"Opacity = 0 的 Effect"。
             * 这是"完全无影"字面意义上的实现：WPF 连那趟中间位图都不会走。 */
            Check("关：第 " + i + " 张浮层 Effect 为 null", OverlayShadow.Instance(i) == null);
            (double b, double o) = OverlayShadow.Current(i);
            CheckNear("关：第 " + i + " 张浮层生效强度归 0", (float)b + (float)o, 0f);
        }

        OverlayShadow.Apply(true);
        Check("开：Enabled = true", OverlayShadow.Enabled);
        for (int i = 0; i < OverlayShadow.SurfaceCount; i++)
        {
            System.Windows.Media.Effects.DropShadowEffect? fx = OverlayShadow.Instance(i);
            (double fb, double fo) = OverlayShadow.Factory(i);
            (double cb, double co) = OverlayShadow.Current(i);
            Check("开：第 " + i + " 张浮层拿到实例", fx != null);
            /* 往返：关→开必须**逐字**还原，包括模糊半径。
             * 漏还原半径的错法是"影子回来了但边缘糊得不对"，肉眼很难定性。 */
            CheckNear("开：第 " + i + " 张浮层模糊半径还原", (float)cb, (float)fb);
            CheckNear("开：第 " + i + " 张浮层不透明度还原", (float)co, (float)fo);
            if (fx != null)
            {
                CheckNear("开：第 " + i + " 张浮层实例自带同一组参数",
                          (float)fx.BlurRadius, (float)fb);
                CheckNear("开：第 " + i + " 张浮层实例不透明度一致",
                          (float)fx.Opacity, (float)fo);
            }
        }

        /* 实例必须是**同一份**：改一次开关不该在下次打开时换一批新对象，
         * 否则"共享"这个前提不成立，样式里引用的老值也会跟着出现新旧两套。 */
        System.Windows.Media.Effects.DropShadowEffect? first = OverlayShadow.Instance(0);
        OverlayShadow.Apply(false);
        OverlayShadow.Apply(true);
        Check("开→关→开：仍是同一个实例", ReferenceEquals(first, OverlayShadow.Instance(0)));

        /* 文案：两个状态不能长一样，否则 settings 落盘文本与诊断输出读不出区别。 */
        string on = OverlayShadow.Describe();
        OverlayShadow.Apply(false);
        string off = OverlayShadow.Describe();
        Check("文案：开/关不同", !string.Equals(on, off));
        Check("文案：关说'无影'", off.Contains("无影"), off);
        Check("文案：开说'有影'且不含'无影'", on.Contains("有影") && !on.Contains("无影"), on);

        /* 还原进入时的状态（幂等，见 OverlayShadow.Apply 注释）。 */
        OverlayShadow.Apply(before);
    }
}
