namespace InputPlus.Core.Input;

/// <summary>
/// 一颗键能不能进「录键」窗口，以及为什么不能。
///
/// ## 为什么要拦
///
/// 录键窗口是三路来源汇总的：低级钩子、Raw Input、WPF 预览。三路都**只看得到
/// 事件、看不出这颗键是谁按的** —— 于是：
///
/// * 我们自己在别处（宏回放、自检探针）用 <c>SendInput</c> 注入的键，会被
///   Raw Input 当成用户按键送进录键窗口（`RAWINPUTHEADER.hDevice` 为 NULL ⇒
///   <c>physical == false</c>）；
/// * 注入事件在低级钩子里带 <c>LLKHF_INJECTED</c>（0x10）标志位；
/// * 自检探针 F24 每 60 秒一轮，正好在用户点「按下要发送的键」时按下去，
///   就被当成他刚录的组合键存进配置。
///
/// 现场证据（2026-12-15 自检）：<c>--selftest</c> 里那条「右键之后再收到无名字的键」
/// 断言忽然变成 <c>ctrl+alt+5</c> —— 不是 flake，是另一条并行自检/脚本用
/// SendInput 敲 `5 2 1 5 2 1`，`0x35`（= 5）经 Raw Input 灌进了录键窗口。
/// 同一个洞还能让用户"刚设好的组合键自己变成上一个动作"。
///
/// ## 判据
///
/// * <c>physical</c>：这颗键来自**真实设备**（Raw Input 的 <c>hDevice</c> 非空，
///   包括远程桌面/向日葵解析出的 <c>ROOT\RDP_*</c> 虚拟设备）。注入一律为 false。
/// * <c>injected</c>：钩子里的 <c>LLKHF_INJECTED</c>，比 physical 更早、
///   对"我们或别的程序合成"同样有效。窗口内钩子这条路才有意义。
///
/// 两个信号任一命中即丢，且都**只丢、不记账**：录键是往配置里写值的事，
/// 宁可少收一颗（用户再按一次）也不能把注入的键当成他按的。
/// </summary>
public enum CaptureKeyDrop
{
    /// <summary>放行。</summary>
    Accept = 0,

    /// <summary>vk=0，不是一颗键。</summary>
    NoKey = 1,

    /// <summary>自检探针（60 秒一轮的 F24），不是用户按的。</summary>
    SelfTestProbe = 2,

    /// <summary>别的程序（含我们自己的宏回放）合成的键。</summary>
    Injected = 3,
}

/// <summary>录键窗口的收键判据（纯函数，自检逐格钉）。</summary>
public static class CaptureKeyFilter
{
    /// <summary>
    /// 这颗键收不收。
    /// </summary>
    /// <param name="vk">虚拟键码。</param>
    /// <param name="physical">是否来自真实设备（Raw Input 才有这个信息；钩子那路传 true）。</param>
    /// <param name="injected">低级钩子是否标了 <c>LLKHF_INJECTED</c>。</param>
    /// <param name="nowMs">当前时刻（自检把时钟挪来挪去，不必真等）。</param>
    public static CaptureKeyDrop Judge(int vk, bool physical, bool injected, long nowMs)
    {
        if (vk <= 0) return CaptureKeyDrop.NoKey;

        /* 探针排在最前：它既"是物理事件"（走的是真发送路径）又带注入标志，
         * 但唯一正确的名字是"自检探针"，日志要能一眼分出来。 */
        if (InputSender.IsSelfTestEcho(vk, InputSender.SelfTestEchoWindowMs, nowMs))
            return CaptureKeyDrop.SelfTestProbe;

        if (!physical || injected) return CaptureKeyDrop.Injected;

        return CaptureKeyDrop.Accept;
    }

    /// <summary>同上，时刻取当前（产品路径）。</summary>
    public static CaptureKeyDrop Judge(int vk, bool physical, bool injected)
        => Judge(vk, physical, injected, Environment.TickCount64);

    /// <summary>放行与否（调用方只关心这个时用）。</summary>
    public static bool Accepts(int vk, bool physical, bool injected)
        => Judge(vk, physical, injected) == CaptureKeyDrop.Accept;

    /// <summary>写日志用的人话。</summary>
    public static string Describe(CaptureKeyDrop drop) => drop switch
    {
        CaptureKeyDrop.Accept => "放行",
        CaptureKeyDrop.NoKey => "vk=0（不是一颗键）",
        CaptureKeyDrop.SelfTestProbe => "自检探针，不是用户按的",
        CaptureKeyDrop.Injected => "注入键，不是手按的",
        _ => drop.ToString(),
    };
}
