#nullable disable
// HoldDrag · Core/SnapGap.cs
//
// 吸附后留缝（AltSnap 的 [Advanced] SnapGap）。
//
// 上游的做法（altsnap.c:32 / unfuck.h:1184-1195）：
//   `#define GetWindowRectL(hwnd, rect) GetWindowRectLL(hwnd, rect, SnapGap)`
//   量任何窗口矩形时先 `InflateRect(rect, SnapGap, SnapGap)`。
// 也就是"缝"不是吸附完再补的，而是**从一开始就把窗口看成比实际大一圈**——
// 矩形的右边对齐到显示器右边时，真窗口的右边自然就落在了里面 SnapGap 像素处。
//
// 我们这边的 SnapEngine（SnapEngine.cs:75 / :183）不吞矩形、只回吐目标坐标：
// 命中就 `posx = stickx`（SnapEngine.cs:170），而且**不告诉调用方是哪条边赢了**。
// 所以事后按边补缝隙是做不到的（不知道该往哪个方向补）。
// 只能把同一件事换个顺序做：算之前把目标矩形撑开，算完再缩回去。
//
// 这个变换和 InflateRect 在数学上等价：
//   左吸 → posx' = mon.Left      → posx = mon.Left + gap          （离左边 gap）
//   右吸 → posx' = mon.Right - w' → posx = mon.Right - w - gap     （右边缘离右边 gap）
// 一次覆盖四条边和四个角，不需要知道是哪条边赢的。
//
// **不作用于 Aero 半屏 / 贴边最大化**：那两条路在 AltDragSink 里是
// `AeroOutcome.Written` 直接 WriteWindow 之后 return，根本走不到这里；
// 上游 AeroMoveSnap（hooks.c:1652-1760）同样全程用工作区矩形、一次都没走
// GetWindowRectL。两边一致是刻意的：半屏就该严丝合缝，留缝会变成"没对齐"。

using System;

namespace InputPlus.Modules.HoldDrag;

internal static class SnapGap
{
	/// <summary>
	/// 把「真要写下去的窗口矩形」换成「参与吸附的虚拟矩形」：四边各外扩 gap。
	///
	/// <para>gap == 0（出厂值）时直接返回，一次加法都不做 —— 出厂配置必须是**零行为变化**，
	/// 也包括零整型误差、零多余的 ref 写入。</para>
	///
	/// <para>负数也照算：gap = -20 时矩形四边内缩 20，吸上之后真窗口会溢出到屏幕外
	/// |gap| 像素（上游给的就是这个语义，altsnap.c:24 的那个 <c>char</c> 是有符号的）。</para>
	/// </summary>
	/// <param name="gap">留缝像素数，正数往里、负数往外。</param>
	/// <param name="posx">左上角 X，就地改写。</param>
	/// <param name="posy">左上角 Y，就地改写。</param>
	/// <param name="w">宽，就地改写。</param>
	/// <param name="h">高，就地改写。</param>
	internal static void Expand(int gap, ref int posx, ref int posy, ref int w, ref int h)
	{
		if (gap == 0)
		{
			return;
		}
		posx -= gap;
		posy -= gap;
		w += gap * 2;
		h += gap * 2;
	}

	/// <summary>
	/// 把吸附算完的虚拟矩形缩回真窗口矩形。与 <see cref="Expand"/> 严格互逆。
	///
	/// <para>互逆这件事是这套做法的全部正确性来源：只要中间那一步（SnapEngine）
	/// 只是把坐标改成绝对值、没有改宽高以外的映射，`Shrink(Expand(x)) == x` 就成立，
	/// 于是「加了 gap」和「没加 gap」在 gap=0 时是同一个函数。
	/// SelfTest.HoldDrag 里单独有一条断言钉这个互逆性。</para>
	/// </summary>
	internal static void Shrink(int gap, ref int posx, ref int posy, ref int w, ref int h)
	{
		if (gap == 0)
		{
			return;
		}
		posx += gap;
		posy += gap;
		w -= gap * 2;
		h -= gap * 2;
	}

	/// <summary>
	/// 判断一个矩形"算不算贴着工作区某条边"时要放的容差。
	///
	/// <para>为什么不是一个常数：吸上之后窗口离边正好 |SnapGap| 像素，用写死的 2px
	/// 就判不出「贴着」，于是 DragThreshold==1 的窗口不再走 DRAG_WAIT——
	/// 用户感觉到的就是"吸过的窗口反而没有起手死区"。容差必须跟着 gap 走。</para>
	///
	/// <para>2px 那一档是原来写死的值（AltDragSink.IsAnySnapped 的历史实现），
	/// 代表「窗口边框 / DWM 不可见边框带来的正常误差」，和 gap 是两个来源，要相加。</para>
	/// </summary>
	internal static int TouchTolerance(int gap)
	{
		return 2 + Math.Abs(gap);
	}
}
