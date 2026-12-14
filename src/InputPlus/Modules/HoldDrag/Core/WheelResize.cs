#nullable disable
// HoldDrag · Core/WheelResize.cs
//
// 拖动期间用滚轮缩放窗口（AltSnap 的 AC_ZOOM / AC_ZOOM2 → ActionZoom，hooks.c:3649-3732）。
//
// 上游不是"专门给滚轮写一条缩放逻辑"，而是**按边算四个增量、再按 delta 统一收/放**：
//
//   left / right / top / bottom 四个数按 state.resize 那条边算出来（hooks.c:3677-3696），
//   然后 `if (delta < 0) { rc.left += left; rc.right -= right; ... }`
//        `else         { rc.left -= left; rc.right += right; ... }`（:3698-3710）
//
// 照抄这个结构是**方向正确**的全部保证：不是"滚轮向上就变大"这种拍脑袋映射，
// 而是"每格把窗口放大一档 / 缩小一档"，方向由 delta 的符号一次性决定。
//
// 左边/右边的**交替**也是上游的核心手感（:3677-3696）：每滚一格把那条轴翻到对面。
// 于是连续滚是"一左一右交替长"，窗口在光标附近长大，而不是一直往一个方向甩出去。
// 这个行为在这里靠调用方把 `edgeX/edgeY` 传引用进来、算完写回实现。
//
// 与 SnapGap 的关系：上游 ActionZoom 用的是 `GetWindowRect`（unfuck.h:1183，不带 gap），
// 不是 `GetWindowRectL` —— 所以滚轮缩放**不参与留缝**。这里也不参与，两边一致。
// （"吸边"那一步走 SnapEngine，留缝是 SnapGap.Expand/Shrink 包在 SnapEngine 两边做的，
//   和拖动路径同一套；换的只是阈值，见 SnapThresholdFor。）
//
// 上游 ActionZoom 的后半段（:3712-3728）在本文件里对应两个纯函数：
//   SnapThresholdFor —— `min(max(left,right)-1, SnapThreshold)`，阈值不是 SnapThreshold 本身；
//   ClampAfterSnap   —— 吸完之后的钉边 / 居中回退 / 再钳一次。
// 两者的位置关系是「先吸（SnapEngine）、后钳（ClampAfterSnap）」，与上游 :3712 → :3722 同序。

using System;

namespace InputPlus.Modules.HoldDrag;

/// <summary>
/// 滚轮缩放的五个纯函数：解 delta、算步长、改矩形、算吸附阈值、吸附后收尾。
///
/// <para>为什么全部做成纯函数：这条链路上"滚轮没反应"和"滚轮把窗口甩飞了"是两个
/// 完全不同的现场，而它们的分界就在这两个数上（步长、方向）。拆成纯函数就可在
/// 不碰真窗口的前提下把边界全钉住 —— 接线那层只剩"三个前置判断"要验。</para>
/// </summary>
internal static class WheelResize
{
	/// <summary>
	/// 从 <c>MSLLHOOKSTRUCT.mouseData</c> 的高位字取出滚轮 delta。
	///
	/// <para>低位字是按键/滚轮的类型标志（XButton 用它区分侧键），滚轮的实际位移在**高 16 位**，
	/// 而且必须按**有符号 short** 解释：向上滚是 +120，向下滚是 -120（Windows 的 WHEEL_DELTA 约定）。
	/// 掩码之后再转 <see cref="short"/> 就是上游 `(short)HIWORD(mouseData)` 的等价写法。</para>
	///
	/// <para>返回值是"格数 × 120"的原样，不做 /120 归一：高精度滚轮（触控板、罗技的自由滚轮）
	/// 会送来 40、80 这种非整格值，归一化会把它们变成 0 —— 表现就是"触控板滚了没反应"。</para>
	/// </summary>
	internal static int DeltaOf(uint mouseData)
	{
		return (short)((mouseData >> 16) & 0xFFFFu);
	}

	/// <summary>
	/// 一格滚轮在这一轴要改多少像素（hooks.c:3662-3671 的 <c>max(T, dimension/div)</c>）。
	///
	/// <para>两个下限叠在一起，缺一不可：</para>
	/// <list type="bullet">
	/// <item><c>dimension / div</c> —— 比例档：出厂 16 就是每格 1/16。用小窗口时它会小于 11，
	/// 于是直接被下面的 T 兜住（否则一个 100px 宽的窗口每格只动 6px，手感是"滚不动"）。</item>
	/// <item><c>T</c> —— 绝对下限：Shift 细调时是 1（不然细调可能整格 0 像素 = 没反应），
	/// 否则 <c>SnapThreshold/2 + 1</c>（出厂 20 → 11）。这个 11 的来历是"吸附阈值的一半再 +1"：
	/// 比吸附判定的距离大一丁点，保证每格都在吸附死区之外，不会算完又被吸回去。</item>
	/// </list>
	///
	/// <para><paramref name="autoSnap"/> 为 false 时 <c>T = 1</c>（hooks.c:3668-3671）：
	/// 没开吸附就没有"被吸回去"这回事，强制 11px 只是让用户没法细调。
	/// 居中模式那条轴同理（上游 <c>CT</c> 那个判断），由调用方把该轴当 <c>autoSnap=false</c> 传进来。</para>
	/// </summary>
	/// <param name="dimension">这一轴当前的尺寸（像素）。</param>
	/// <param name="zoomFrac">
	/// 生效的分母：**调用方按 Shift 选好** <see cref="AppConfig.ZoomFrac"/> 或
	/// <see cref="AppConfig.ZoomFracShift"/> 再传进来。
	/// （规格里那个签名只留了一个 <c>zoomFrac</c> 参数、却在注释里写 <c>shift ? ZoomFracShift : ZoomFrac</c>
	/// —— 一个参数装不下两个配置值。选择把"选哪个"留在调用方，纯函数只认生效值，
	/// 这样 Shift 与分母的对应关系在接线处一眼能看见，也不用在纯函数里塞常量。）
	/// </param>
	/// <param name="snapThreshold"><see cref="AppConfig.SnapThreshold"/>（像素）。</param>
	/// <param name="autoSnap">这一轴要不要按吸附死区留最小步长。</param>
	/// <param name="shift">是否按着 Shift（只影响下限 T，不影响分母）。</param>
	internal static int Step(int dimension, int zoomFrac, int snapThreshold, bool autoSnap, bool shift)
	{
		int div = zoomFrac < 2 ? 2 : zoomFrac;
		int min = shift ? 1 : snapThreshold / 2 + 1;
		if (!autoSnap)
		{
			min = 1;
		}
		if (dimension < 1)
		{
			dimension = 1;
		}
		return Math.Max(min, dimension / div);
	}

	/// <summary>
	/// 把一格滚轮作用到矩形上（hooks.c:3677-3730）。
	///
	/// <para>四条边各一支，语义是"这一格动哪条边"，**不是**"光标贴在哪条边"：</para>
	/// <list type="bullet">
	/// <item>边在 Left → 动右边（<c>rc.Right</c>），然后翻到 Right；</item>
	/// <item>边在 Right → 动左边（<c>rc.Left</c>），然后翻到 Left；</item>
	/// <item>边在 Center → 两边一起动（上游 AC_ZOOM2 的居中模式）。</item>
	/// </list>
	///
	/// <para>放大 / 缩小由 <paramref name="wheelDelta"/> 的符号决定，一次定全四条边 ——
	/// 上游就是这么写的（先算四个增量，再一个 if）。分成两支各写一遍很容易把某一轴写反，
	/// 而"上下反了"这种 bug 在真机上看起来像"窗口自己在跑"。</para>
	///
	/// <para>末尾钳制（hooks.c:3722-3723）：改完之后如果宽度被 min/max 拽住了，
	/// **必须把没动的那条边钉住**。不钉的话，缩到最小尺寸之后继续缩，窗口会整块往左漂 ——
	/// 用户以为窗口在走路。上游用 <c>state.resize</c> 的翻转结果判断哪条边是锚：
	/// 翻到 Left 说明这一格动的是右边 → 钉住 Right，反之类推。</para>
	/// </summary>
	/// <param name="wheelDelta">滚轮位移（120 = 一格）；正 = 放大，负 = 缩小，0 = 不动。</param>
	/// <param name="stepX">横向一格改多少像素（<see cref="Step"/> 算好的）。</param>
	/// <param name="stepY">纵向一格改多少像素。</param>
	/// <param name="minW">目标窗口自己报的最小宽度（WM_GETMINMAXINFO.ptMinTrackSize.x）。</param>
	/// <param name="minH">同上，高度。</param>
	/// <param name="maxW">最大宽度（ptMaxTrackSize.x）。</param>
	/// <param name="maxH">同上，高度。</param>
	/// <param name="rc">就地改写的窗口矩形。</param>
	/// <param name="edgeX">就地改写：这一格动过之后下一条竖边。</param>
	/// <param name="edgeY">就地改写：这一格动过之后下一条横边。</param>
	internal static void Apply(int wheelDelta, int stepX, int stepY,
		int minW, int minH, int maxW, int maxH,
		ref Native.RECT rc, ref DragEdge edgeX, ref DragEdgeY edgeY)
	{
		if (wheelDelta == 0)
		{
			return;
		}
		bool grow = wheelDelta > 0;
		int sx = stepX < 0 ? 0 : stepX;
		int sy = stepY < 0 ? 0 : stepY;

		if (edgeX == DragEdge.Left)
		{
			rc.Right = grow ? rc.Right + sx : rc.Right - sx;
			edgeX = DragEdge.Right;
		}
		else if (edgeX == DragEdge.Right)
		{
			rc.Left = grow ? rc.Left - sx : rc.Left + sx;
			edgeX = DragEdge.Left;
		}
		else
		{
			// Center：两边对称长（上游 AC_ZOOM2 的居中模式，hooks.c:3683-3686）。
			rc.Left = grow ? rc.Left - sx : rc.Left + sx;
			rc.Right = grow ? rc.Right + sx : rc.Right - sx;
		}

		if (edgeY == DragEdgeY.Top)
		{
			rc.Bottom = grow ? rc.Bottom + sy : rc.Bottom - sy;
			edgeY = DragEdgeY.Bottom;
		}
		else if (edgeY == DragEdgeY.Bottom)
		{
			rc.Top = grow ? rc.Top - sy : rc.Top + sy;
			edgeY = DragEdgeY.Top;
		}
		else
		{
			rc.Top = grow ? rc.Top - sy : rc.Top + sy;
			rc.Bottom = grow ? rc.Bottom + sy : rc.Bottom - sy;
		}

		// 钳制：min/max 反了（目标窗口报了 0）时按 min 走，别让 Math.Clamp 抛异常 ——
		// 钩子回调里抛异常等于把这一下滚轮吞掉且不留痕迹。
		if (maxW < minW)
		{
			maxW = minW;
		}
		if (maxH < minH)
		{
			maxH = minH;
		}
		int w = Math.Clamp(rc.Width, minW < 1 ? 1 : minW, maxW < 1 ? 1 : maxW);
		if (w != rc.Width)
		{
			/* 翻过之后的 edgeX 就是「这一格动过的那条边」（上面 Left 支动 rc.Right 再翻成 Right，
			 * Right 支动 rc.Left 再翻成 Left）。所以：
			 *   edgeX == Left  → 动的是左边 → 钉住 Right（rc.Left = rc.Right - w）
			 *   edgeX == Right → 动的是右边 → 钉住 Left （rc.Right = rc.Left + w）
			 * Center（两边一起动）落进 else，钉 Left —— 居中模式本来就两边对称，钉哪边都一样。
			 * 这一段和 ClampAfterSnap 里的钳制是同一套约定，改一处要一起看。 */
			if (edgeX == DragEdge.Left)
			{
				rc.Left = rc.Right - w;
			}
			else
			{
				rc.Right = rc.Left + w;
			}
		}
		int h = Math.Clamp(rc.Height, minH < 1 ? 1 : minH, maxH < 1 ? 1 : maxH);
		if (h != rc.Height)
		{
			if (edgeY == DragEdgeY.Top)
			{
				rc.Top = rc.Bottom - h;
			}
			else
			{
				rc.Bottom = rc.Top + h;
			}
		}
	}

	/// <summary>
	/// 这一格的吸附阈值（hooks.c:3712-3719 里那两个实参）：
	/// <c>min(max(left, right) - 1, conf.SnapThreshold)</c>，逐字对应。
	///
	/// <para>**不是 <see cref="AppConfig.SnapThreshold"/> 本身。** 滚轮一格把这条边推了
	/// <paramref name="step"/> 像素，阈值取「step − 1」而不是用户配的 20：
	/// 每格位移必须比吸附判定距离大一丁点，吸住之后下一格才滚得出去。
	/// 阈值 &gt;= step 的后果是**死锁在边上**——每滚一格吸回原地，用户觉得"滚轮卡住了"。
	/// 上限仍旧封顶到 <paramref name="snapThreshold"/>，否则大窗口（1920 宽一格 120px）
	/// 一格之内会把屏幕上任何边都吸一遍。</para>
	///
	/// <para>Shift 细调时 <paramref name="step"/> 可以掉到 1（<see cref="Step"/> 的下限 T=1）→
	/// 阈值 0 → 事实上不吸（<see cref="SnapEngine.Resize"/> 在 threshold &lt;= 0 时当场返回）。
	/// 这就是"Shift 微调不该被吸附打扰"的来源，不是另写了一条 if。</para>
	/// </summary>
	/// <param name="step">这一格在这一轴的增量（<see cref="Step"/> 算好的 stepX / stepY）。</param>
	/// <param name="snapThreshold"><see cref="AppConfig.SnapThreshold"/>（像素）。</param>
	internal static int SnapThresholdFor(int step, int snapThreshold)
	{
		// max(left,right) - 1：step 为 0/负数时按 0 算（配置层已把 step 钳到 >= 1，这里只防手写调用）。
		int t = step - 1;
		if (t < 0)
		{
			t = 0;
		}
		// 配置层把 SnapThreshold 钳在 0..200，这里只防绕过配置直接调用的负数把阈值变成负的。
		if (snapThreshold < 0)
		{
			snapThreshold = 0;
		}
		return t < snapThreshold ? t : snapThreshold;
	}

	/// <summary>
	/// 吸附之后的收尾（hooks.c:3722-3728）：**先吸、后钳** —— 钳的是吸完的那个矩形。
	///
	/// <para>三步，顺序照上游：</para>
	/// <list type="number">
	/// <item>居中轴（<see cref="DragEdge.Center"/> / <see cref="DragEdgeY.Center"/>）整轴退回到
	/// <paramref name="beforeSnap"/> —— 上游 :3725-3726 的 runaway 回退。居中缩放是"两边一起动"，
	/// 吸附只会挪一条边、于是整块窗口被拽走；这一轴干脆不吃吸附的结果。</item>
	/// <item>宽度/高度撞到 min/max 时**钉住不动的那条边**（:3722-3723）：吸附把右边推出去、
	/// 又被 maxW 拽回来时，不许连左边一起挪 —— 不钉的话窗口会整块平移，用户以为它在走路。</item>
	/// <item>:3727-3728 再 CLAMP 一次（就是上面第 2 步那次，上游写了两次，这里合并成一条路）。</item>
	/// </list>
	///
	/// <para><paramref name="edgeX"/> / <paramref name="edgeY"/> 用的是 <see cref="Apply"/> 翻过之后的
	/// 那个值 —— 也就是**这一格动过的那条边**（Apply 的 Left 支动 rc.Right 再翻成 Right）。
	/// EdgeX==Left 表示左边在动 → 钉住右边 → <c>rc.Left = rc.Right - w</c>。
	/// 这个约定和 <see cref="SnapEngine.Resize"/> 一致（那边 edgeX==Left 吸的也是 posx）。</para>
	///
	/// <para>纯函数：只读入参、只改 <paramref name="rc"/>，不碰窗口也不读配置 ——
	/// 自检可以直接喂一组数把三条行为全钉住。</para>
	/// </summary>
	/// <param name="minW">最小宽度（ptMinTrackSize.x）。</param>
	/// <param name="minH">最小高度。</param>
	/// <param name="maxW">最大宽度（ptMaxTrackSize.x）。</param>
	/// <param name="maxH">最大高度。</param>
	/// <param name="rc">吸附之后的矩形，就地钳制。</param>
	/// <param name="edgeX">这一格动过的竖边（<see cref="Apply"/> 翻过之后的值）。</param>
	/// <param name="edgeY">这一格动过的横边。</param>
	/// <param name="beforeSnap">吸附之前的矩形（Apply 之后、SnapEngine 之前的那份），Center 轴回退用。</param>
	internal static void ClampAfterSnap(int minW, int minH, int maxW, int maxH,
		ref Native.RECT rc, DragEdge edgeX, DragEdgeY edgeY, Native.RECT beforeSnap)
	{
		// 居中轴：吸附会让"两边一起动"变成"一边不动"（窗口整块漂走）→ 这一轴退回吸附前。
		// 上游是同一句话分两条轴写；Center 轴在 SnapEngine 里一个分支都命不中，
		// 所以这里在正常情况下是空操作，留着是为了"以后谁给 Center 加吸附"时不至于漏。
		if (edgeX == DragEdge.Center)
		{
			rc.Left = beforeSnap.Left;
			rc.Right = beforeSnap.Right;
		}
		if (edgeY == DragEdgeY.Center)
		{
			rc.Top = beforeSnap.Top;
			rc.Bottom = beforeSnap.Bottom;
		}

		// 和 Apply 的尾巴同一套：min/max 反了（目标窗口报 0）时按 min 走，别让 Math.Clamp 抛异常。
		if (maxW < minW)
		{
			maxW = minW;
		}
		if (maxH < minH)
		{
			maxH = minH;
		}
		int w = Math.Clamp(rc.Width, minW < 1 ? 1 : minW, maxW < 1 ? 1 : maxW);
		if (w != rc.Width)
		{
			// EdgeX == Left → 左边在动 → 钉住 Right（右边留在这儿，左边被钳回去）。
			if (edgeX == DragEdge.Left)
			{
				rc.Left = rc.Right - w;
			}
			else
			{
				rc.Right = rc.Left + w;
			}
		}
		int h = Math.Clamp(rc.Height, minH < 1 ? 1 : minH, maxH < 1 ? 1 : maxH);
		if (h != rc.Height)
		{
			if (edgeY == DragEdgeY.Top)
			{
				rc.Top = rc.Bottom - h;
			}
			else
			{
				rc.Bottom = rc.Top + h;
			}
		}
	}
}
