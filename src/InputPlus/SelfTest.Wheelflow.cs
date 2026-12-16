using System;
using System.Collections.Generic;
using System.Text.Json;
using InputPlus.Core.Scroll;
using InputPlus.Core.Settings;
using InputPlus.Wheelflow;

namespace InputPlus;

/// <summary>
/// 自检：平滑滚动 W2 接线（引擎 <c>InputPlus.Wheelflow</c> + 宿主适配层 <see cref="ScrollPump"/>）。
///
/// 旧实现里的平滑滚动断言（<c>SelfTest.Scroll</c>：旧曲线公式 / <c>_pixels</c> 队列 /
/// 逐段取整）随旧内核一起退役；这里换成新引擎的**硬约束**断言：
///
///   ① 总量守恒：8 格 ×120（StepSize=120）走完整段 == 960 像素，首帧 |Δ|≥1 且方向正确；
///   ② 段内单调：同方向段里任一帧的符号不反转（累计只增不减）；
///   ③ 换轴结算：垂直动画中途来横向事件 → 同一次 Process 的 <c>Settled.Vertical</c> 补完垂直余量，
///      此后垂直车道清空（后续帧垂直分量恒 0）；
///   ④ 反向结算：同轴正→负 → 同一次 Process 结算上一段余量，新段方向为负且不回正；
///   ⑤ 关闭即冲刷：<c>Enabled=false</c> 的 Process → <c>Rejected=Disabled</c> 且 Settled 补齐余量，
///      <c>FlushAll()</c> 幂等（第二次为 0）；
///   ⑥ 路由分类：注入 / 设置关 / 例外禁用 / 触摸板 / 横向关 / 零增量 六种拒绝一一命中；
///   ⑦ 投影：<c>ScrollOptions.Active=false</c> 必须投影成引擎 <c>Enabled=false</c>
///      （引擎默认 true —— 这一条就是"升级后不突然开启"的机器断言）；
///   ⑧ 加速边界：间隔 == AccelerationDeltaMs 时倍数为 1、> 时 >1（含 Router 端到端）；
///   ⑨ 横向轴：<c>IsHorizontalWheel=true</c> → <c>Axis==Horizontal</c>，横向关 → <c>HorizontalDisabled</c>；
///   ⑩ 规则：全路径精确 + 同族 glob 的展开条数、命中顺序、步长/动画覆盖、Enabled 继承语义。
///
/// 末尾附一小段宿主闸门断言（<see cref="ScrollPump.OnWheel"/>）：设置关闭 / 零增量 /
/// 绑定占用 / 全局暂停走的是宿主侧短路，且计数桶归属正确。
/// </summary>
public static partial class SelfTest
{
    private static void TestWheelflowPump()
    {
        Section("平滑滚动 W2：引擎约束");

        const long T0 = 1_000_000L;   // 1s（微秒时钟的任意非零起点）
        const long NotchGapUs = 70_000L;

        var baseTuning = new WheelTuning
        {
            Enabled = true,
            StepSize = 120,
            AnimationTimeMs = 360,
            PulseScale = 4.0,
            Acceleration = false,
            AccelerationDeltaMs = 70,
            AccelerationMax = 7,
            Horizontal = true,
            HorizontalShift = true,
            Reverse = false,
            IgnoreTouchpad = true,
        };

        /* ── ① 总量守恒 + ② 段内单调 ───────────────────────────────── */
        {
            var engine = new WheelEngine(baseTuning);
            engine.RefreshHz = 60;
            engine.Advance(T0);   // 帧钟对到首格时刻（宿主 ScrollPump 首格同款做法）

            bool allAccepted = true;
            for (int i = 0; i < 8; i++)
            {
                WheelProcessResult r = engine.Process(new WheelInput
                {
                    Delta = 120,
                    AtUs = T0 + i * NotchGapUs,
                    IsInjected = false,
                    IsTouchpad = false,
                    IsShift = false,
                    IsHorizontalWheel = false,
                    Application = "",
                });
                if (!r.Decision.Accepted || r.Decision.Axis != WheelAxis.Vertical) allAccepted = false;
            }
            Check("W2 引擎：8 格垂直滚轮全部被接受（Axis=Vertical）", allAccepted);

            long lastPushUs = T0 + 7 * NotchGapUs;
            long supportEndUs = lastPushUs + baseTuning.SupportUs;
            long t = T0;
            int total = 0;
            int firstFrame = 0;
            bool anyNegative = false;
            bool anyAfterEnd = false;
            while (t < supportEndUs + 100_000)
            {
                t += 16_666;   // 60Hz 附近的帧间隔
                WheelFrameDelta f = engine.Advance(t);
                if (f.Vertical < 0) anyNegative = true;
                if (f.Vertical != 0 && firstFrame == 0) firstFrame = f.Vertical;
                if (t > supportEndUs + 50_000 && f.Vertical != 0) anyAfterEnd = true;
                total += f.Vertical;
            }

            Check("W2 守恒：8 格 ×120 → 整段累计发出 960 像素（±0）", total == 960, $"total={total}");
            Check("W2 首帧：第一帧非零位移 |Δ|≥1 且方向为正", firstFrame >= 1, $"firstFrame={firstFrame}");
            Check("W2 单调：同方向段内任一帧都不反转（无负帧）", !anyNegative);
            Check("W2 收尾：支撑期结束后不再出帧且引擎已停（IsAnimating=false）",
                !anyAfterEnd && !engine.IsAnimating, $"afterEnd={anyAfterEnd} · animating={engine.IsAnimating}");
        }

        /* ── ③ 换轴结算 ─────────────────────────────────────────── */
        {
            var engine = new WheelEngine(baseTuning);
            engine.RefreshHz = 60;
            engine.Advance(T0);

            WheelProcessResult v = engine.Process(new WheelInput { Delta = 120, AtUs = T0 });
            WheelFrameDelta before = engine.Advance(T0 + 50_000);
            WheelProcessResult h = engine.Process(new WheelInput
            {
                Delta = 120,
                AtUs = T0 + 50_000,
                IsHorizontalWheel = true,
            });

            Check("W2 换轴：横向事件被接受且 Axis=Horizontal",
                v.Decision.Accepted && h.Decision.Accepted && h.Decision.Axis == WheelAxis.Horizontal,
                $"v={v.Decision.Accepted} h={h.Decision.Accepted} axis={h.Decision.Axis}");
            Check("W2 换轴：同一次 Process 里结算垂直余量（Settled.Vertical > 0）",
                h.Settled.Vertical > 0, $"settled={h.Settled.Vertical}");
            Check("W2 换轴：此前已发 + 换轴结算 == 本段总量 120",
                before.Vertical + h.Settled.Vertical == 120,
                $"before={before.Vertical} settled={h.Settled.Vertical}");

            long end = T0 + 50_000 + baseTuning.SupportUs + 100_000;
            long t = T0 + 50_000;
            int verticalAfter = 0;
            int horizontalTotal = 0;
            while (t < end)
            {
                t += 16_666;
                WheelFrameDelta f = engine.Advance(t);
                verticalAfter += f.Vertical;
                horizontalTotal += f.Horizontal;
            }
            Check("W2 换轴：此后垂直车道已清空（后续帧垂直分量恒 0）", verticalAfter == 0,
                $"verticalAfter={verticalAfter}");
            Check("W2 换轴：横向车道独立走完 120 像素", horizontalTotal == 120,
                $"horizontalTotal={horizontalTotal}");
        }

        /* ── ④ 反向结算 ─────────────────────────────────────────── */
        {
            var engine = new WheelEngine(baseTuning);
            engine.RefreshHz = 60;
            engine.Advance(T0);
            engine.Process(new WheelInput { Delta = 120, AtUs = T0 });
            engine.Advance(T0 + 50_000);

            WheelProcessResult flip = engine.Process(new WheelInput { Delta = -120, AtUs = T0 + 50_000 });
            Check("W2 反向：同一次 Process 结算上一段垂直余量（Settled.Vertical 非 0）",
                flip.Decision.Accepted && flip.Settled.Vertical != 0,
                $"accepted={flip.Decision.Accepted} settled={flip.Settled.Vertical}");

            long end = T0 + 50_000 + baseTuning.SupportUs + 100_000;
            long t = T0 + 50_000;
            int newSegment = 0;
            bool sawPositive = false;
            while (t < end)
            {
                t += 16_666;
                WheelFrameDelta f = engine.Advance(t);
                if (f.Vertical > 0) sawPositive = true;
                newSegment += f.Vertical;
            }
            Check("W2 反向：新段方向为负、不回正，合计 -120",
                !sawPositive && newSegment == -120,
                $"sawPositive={sawPositive} sum={newSegment}");
        }

        /* ── ⑤ 关闭即冲刷 ───────────────────────────────────────── */
        {
            var engine = new WheelEngine(baseTuning);
            engine.RefreshHz = 60;
            engine.Advance(T0);
            engine.Process(new WheelInput { Delta = 120, AtUs = T0 });
            WheelFrameDelta early = engine.Advance(T0 + 50_000);
            engine.UpdateTuning(baseTuning with { Enabled = false });
            WheelProcessResult off = engine.Process(new WheelInput { Delta = 120, AtUs = T0 + 50_000 });

            Check("W2 关闭：Enabled=false 的 Process → Rejected=Disabled",
                !off.Decision.Accepted && off.Decision.Reject == WheelReject.Disabled,
                $"rejected={off.Decision.Reject}");
            Check("W2 关闭：Settled 补齐余量（此前已发 + 本次结算 == 120）",
                early.Vertical + off.Settled.Vertical == 120,
                $"early={early.Vertical} settled={off.Settled.Vertical}");

            WheelFrameDelta again = engine.FlushAll();
            Check("W2 关闭：FlushAll 幂等（第二次返回 0）",
                again.Vertical == 0 && again.Horizontal == 0,
                $"again=({again.Vertical},{again.Horizontal})");
        }

        /* ── ⑥ 路由分类（六种拒绝一一命中）─────────────────────────── */
        {
            WheelRouteDecision Route(WheelInput input, WheelTuning tuning, WheelRoutingTable? table = null)
                => new WheelRouter().Route(input, tuning, table);

            Check("W2 路由：注入事件 → Injected",
                Route(new WheelInput { Delta = 120, AtUs = T0, IsInjected = true }, baseTuning).Reject
                    == WheelReject.Injected);
            Check("W2 路由：全局开关关着 → Disabled",
                Route(new WheelInput { Delta = 120, AtUs = T0 }, baseTuning with { Enabled = false }).Reject
                    == WheelReject.Disabled);

            var blockTable = new WheelRoutingTable();
            blockTable.Add(new WheelRule { Pattern = "blocked.exe", Enabled = false });
            Check("W2 路由：例外规则禁用 → DisabledForApplication",
                Route(new WheelInput { Delta = 120, AtUs = T0, Application = "blocked.exe" },
                    baseTuning, blockTable).Reject == WheelReject.DisabledForApplication);

            Check("W2 路由：触摸板细碎 delta（IgnoreTouchpad 开着）→ Touchpad",
                Route(new WheelInput { Delta = 3, AtUs = T0, IsTouchpad = true }, baseTuning).Reject
                    == WheelReject.Touchpad);
            Check("W2 路由：横向关着 + 横向滚轮 → HorizontalDisabled",
                Route(new WheelInput { Delta = 120, AtUs = T0, IsHorizontalWheel = true },
                    baseTuning with { Horizontal = false }).Reject == WheelReject.HorizontalDisabled);
            Check("W2 路由：零增量 → ZeroDelta",
                Route(new WheelInput { Delta = 0, AtUs = T0 }, baseTuning).Reject == WheelReject.ZeroDelta);

            WheelRouteDecision ok = Route(new WheelInput { Delta = 120, AtUs = T0 }, baseTuning);
            Check("W2 路由：普通 120 格 → 接受、120 像素、垂直轴",
                ok.Accepted && ok.Axis == WheelAxis.Vertical && Math.Abs(ok.Pixels - 120.0) < 1e-9,
                $"accepted={ok.Accepted} axis={ok.Axis} px={ok.Pixels}");
        }

        Section("平滑滚动 W2：设置投影与横向");

        /* ── ⑦ 投影（升级安全断言）────────────────────────────── */
        {
            var o = new ScrollOptions
            {
                Active = false,
                StepPixels = 120,
                GlideMs = 360,
                GlideTailRatio = 4,
                BurstBoost = false,
                BurstWindowMs = 70,
                BurstCeiling = 7,
            };
            WheelTuning t = ScrollTuningProjection.ToTuning(o);

            Check("W2 投影：引擎默认 Enabled 仍是 true（所以投影必须显式传这一位）",
                new WheelTuning().Enabled);
            Check("W2 投影：ScrollOptions.Enabled=false → 引擎 Enabled=false（升级后不突然接管滚轮）",
                !t.Enabled, $"t.Enabled={t.Enabled}");
            Check("W2 投影：AnimationTime=360 → AnimationTimeMs=360", t.AnimationTimeMs == 360,
                $"AnimationTimeMs={t.AnimationTimeMs}");
            Check("W2 投影：AccelerationDelta=70 → AccelerationDeltaMs=70", t.AccelerationDeltaMs == 70,
                $"AccelerationDeltaMs={t.AccelerationDeltaMs}");
            Check("W2 投影：StepSize=120 → StepSize=120", t.StepSize == 120, $"StepSize={t.StepSize}");
            Check("W2 投影：null 走 ScrollOptions 出厂值（Enabled=false）",
                !ScrollTuningProjection.ToTuning(null).Enabled);
        }

        /* ── ⑦-b G3：持久化字段整数化 + 旧小数宽容读 ─────────────── */
        {
            Type so = typeof(ScrollOptions);
            Check("G3 类型：步长 / 动画时长 / 加速间隔 / 加速上限 都是 int",
                so.GetProperty("StepPixels")?.PropertyType == typeof(int)
                && so.GetProperty("GlideMs")?.PropertyType == typeof(int)
                && so.GetProperty("BurstWindowMs")?.PropertyType == typeof(int)
                && so.GetProperty("BurstCeiling")?.PropertyType == typeof(int));
            Check("G3 类型：GlideTailRatio 仍是 double（连续量）",
                so.GetProperty("GlideTailRatio")?.PropertyType == typeof(double));

            Type sr = typeof(ScrollAppRule);
            Check("G3 类型：ScrollAppRule 的两项覆盖是 int?",
                sr.GetProperty("StepPixels")?.PropertyType == typeof(int?)
                && sr.GetProperty("GlideMs")?.PropertyType == typeof(int?));

            /* 旧配置里的小数（137.5 这类）不抛、不丢：直接反序列化，四舍五入（远离零）。
             * 用 SettingsStore.JsonOptions 但**不走 Load**（避免读写盘）。 */
            const string oldJson =
                "{\"Scroll\":{\"StepSize\":137.5,\"AnimationTime\":360.4,\"AccelerationDelta\":70.6,"
                + "\"AccelerationMax\":7.5,\"PulseScale\":4.5}}";
            AppSettings oldParsed = JsonSerializer.Deserialize<AppSettings>(oldJson, SettingsStore.JsonOptions)!;
            Check("G3 旧小数：137.5→138 / 360.4→360 / 70.6→71 / 7.5→8，PulseScale 原样 double",
                oldParsed.Scroll.StepPixels == 138 && oldParsed.Scroll.GlideMs == 360
                && oldParsed.Scroll.BurstWindowMs == 71 && oldParsed.Scroll.BurstCeiling == 8
                && Math.Abs(oldParsed.Scroll.GlideTailRatio - 4.5) < 1e-9,
                $"step={oldParsed.Scroll.StepPixels} anim={oldParsed.Scroll.GlideMs}"
                + $" delta={oldParsed.Scroll.BurstWindowMs} max={oldParsed.Scroll.BurstCeiling}"
                + $" pulse={oldParsed.Scroll.GlideTailRatio}");

            /* Wave J：旧键只读新键 —— 旧 JSON 读入落到新属性，写回只出现自有命名的新键。 */
            string rewritten = JsonSerializer.Serialize(oldParsed, SettingsStore.JsonOptions);
            using (JsonDocument jdoc = JsonDocument.Parse(rewritten))
            {
                JsonElement sc = jdoc.RootElement.GetProperty("Scroll");
                bool newKeys = sc.TryGetProperty("Active", out _)
                    && sc.TryGetProperty("StepPixels", out _) && sc.TryGetProperty("GlideMs", out _)
                    && sc.TryGetProperty("BurstWindowMs", out _) && sc.TryGetProperty("BurstCeiling", out _)
                    && sc.TryGetProperty("GlideTailRatio", out _);
                bool noOldKeys = !sc.TryGetProperty("Enabled", out _) && !sc.TryGetProperty("StepSize", out _)
                    && !sc.TryGetProperty("AnimationTime", out _) && !sc.TryGetProperty("AccelerationDelta", out _)
                    && !sc.TryGetProperty("AccelerationMax", out _) && !sc.TryGetProperty("PulseScale", out _);
                Check("G3 旧键只读新键：旧 JSON 读入后写回只出现新键（StepPixels / GlideMs …）",
                    newKeys && noOldKeys, rewritten);
            }

            const string appsJson =
                "{\"ScrollApps\":[{\"AppPath\":\"C:/Tools/demo.exe\",\"StepSize\":55.5,\"AnimationTime\":499.5}]}";
            AppSettings appsParsed = JsonSerializer.Deserialize<AppSettings>(appsJson, SettingsStore.JsonOptions)!;
            ScrollAppRule parsedRule = appsParsed.ScrollApps[0];
            Check("G3 旧小数（例外规则）：StepSize 55.5→56、AnimationTime 499.5→500",
                parsedRule.StepPixels == 56 && parsedRule.GlideMs == 500,
                $"step={parsedRule.StepPixels} anim={parsedRule.GlideMs}");

            string appRewritten = JsonSerializer.Serialize(appsParsed.ScrollApps, SettingsStore.JsonOptions);
            Check("G3 旧键只读新键（例外规则）：写回只出现 StepPixels / GlideMs",
                appRewritten.Contains("\"StepPixels\": 56", StringComparison.Ordinal)
                && appRewritten.Contains("\"GlideMs\": 500", StringComparison.Ordinal)
                && !appRewritten.Contains("\"StepSize\"", StringComparison.Ordinal)
                && !appRewritten.Contains("\"AnimationTime\"", StringComparison.Ordinal),
                appRewritten);

            const string textJson = "{\"Scroll\":{\"StepSize\":\"137.5\"}}";
            AppSettings textParsed = JsonSerializer.Deserialize<AppSettings>(textJson, SettingsStore.JsonOptions)!;
            Check("G3 字符串数字：\"137.5\" 也吸收成 138", textParsed.Scroll.StepPixels == 138,
                $"step={textParsed.Scroll.StepPixels}");

            bool badThrew = false;
            try
            {
                JsonSerializer.Deserialize<AppSettings>("{\"Scroll\":{\"StepSize\":\"abc\"}}", SettingsStore.JsonOptions);
            }
            catch (JsonException) { badThrew = true; }
            Check("G3 坏值：解析不了的字符串仍抛 JsonException（不静默吞）", badThrew);

            WheelTuning wireSource = ScrollTuningProjection.ToTuning(
                new ScrollOptions { StepPixels = 240, GlideMs = 500, BurstCeiling = 4 });
            Dictionary<string, string> wire = ScrollOptionsWire.ToWire(wireSource);
            Check("G3 wire：11 个键齐全",
                wire.Count == 11 && ScrollOptionsWire.Keys.Length == 11, $"count={wire.Count}");
            WheelTuning wireBack = ScrollOptionsWire.FromWire(wire);
            Check("G3 wire：ToWire → FromWire 回等（引擎参数无损往返）",
                wireBack == wireSource, $"step={wireBack.StepSize} anim={wireBack.AnimationTimeMs}");
        }

        /* ── ⑧ 加速边界 ─────────────────────────────────────────── */
        {
            WheelTuning acc = baseTuning with { Acceleration = true, AccelerationDeltaMs = 70, AccelerationMax = 7 };
            double atBoundary = WheelStepUnits.AccelerationFactor(70_000, acc);
            double pastBoundary = WheelStepUnits.AccelerationFactor(140_000, acc);
            Check("W2 加速：间隔 == AccelerationDeltaMs(70ms) → 倍数 1.0（不加速）",
                Math.Abs(atBoundary - 1.0) < 1e-9, $"at={atBoundary}");
            Check("W2 加速：间隔 140ms（> 阈值）→ 倍数 1.5",
                Math.Abs(pastBoundary - 1.5) < 1e-9, $"past={pastBoundary}");

            var router = new WheelRouter();
            router.Route(new WheelInput { Delta = 120, AtUs = T0 }, acc);
            WheelRouteDecision d70 = router.Route(new WheelInput { Delta = 120, AtUs = T0 + 70_000 }, acc);
            WheelRouteDecision d140 = router.Route(new WheelInput { Delta = 120, AtUs = T0 + 70_000 + 140_000 }, acc);
            Check("W2 加速：Router 端到端 70ms 间隔 ×1.0、140ms 间隔 ×1.5（像素 180）",
                Math.Abs(d70.AccelerationFactor - 1.0) < 1e-9
                && Math.Abs(d140.AccelerationFactor - 1.5) < 1e-9
                && Math.Abs(d140.Pixels - 180.0) < 1e-9,
                $"f70={d70.AccelerationFactor} f140={d140.AccelerationFactor} px140={d140.Pixels}");
            Check("W2 加速：关着加速时任何间隔都是 ×1.0",
                Math.Abs(new WheelRouter().Route(new WheelInput { Delta = 120, AtUs = T0 },
                    baseTuning).AccelerationFactor - 1.0) < 1e-9);
        }

        /* ── ⑨ 横向轴 ─────────────────────────────────────────── */
        {
            WheelRouteDecision hw = new WheelRouter().Route(
                new WheelInput { Delta = 120, AtUs = T0, IsHorizontalWheel = true }, baseTuning);
            Check("W2 横向：IsHorizontalWheel=true → Axis=Horizontal、像素 120",
                hw.Accepted && hw.Axis == WheelAxis.Horizontal && Math.Abs(hw.Pixels - 120.0) < 1e-9,
                $"accepted={hw.Accepted} axis={hw.Axis} px={hw.Pixels}");

            WheelRouteDecision hwOff = new WheelRouter().Route(
                new WheelInput { Delta = 120, AtUs = T0, IsHorizontalWheel = true },
                baseTuning with { Horizontal = false });
            Check("W2 横向：Horizontal=false → HorizontalDisabled",
                hwOff.Reject == WheelReject.HorizontalDisabled, $"reject={hwOff.Reject}");

            WheelRouteDecision hwShift = new WheelRouter().Route(
                new WheelInput { Delta = 120, AtUs = T0, IsHorizontalWheel = true, IsShift = true },
                baseTuning with { HorizontalShift = false });
            Check("W2 横向：Shift 不改变 HWHEEL 的轴向（IsHorizontalWheel 独立生效）",
                hwShift.Accepted && hwShift.Axis == WheelAxis.Horizontal,
                $"accepted={hwShift.Accepted} axis={hwShift.Axis}");

            WheelRouteDecision vertShift = new WheelRouter().Route(
                new WheelInput { Delta = 120, AtUs = T0, IsShift = true }, baseTuning);
            Check("W2 横向：竖向事件带 IsShift + HorizontalShift → 走横轴（引擎侧口径）",
                vertShift.Accepted && vertShift.Axis == WheelAxis.Horizontal,
                $"accepted={vertShift.Accepted} axis={vertShift.Axis}");
        }

        /* ── ⑩ 规则投影（全路径 / 主干 / 同族 / WPS 套件，列表序第一命中）── */
        {
            const string Office6Dir = @"C:\Program Files\Kingsoft\WPS Office\12\office6";
            const string WpsExe = Office6Dir + @"\wps.exe";
            var apps = new List<ScrollAppRule>
            {
                new() { AppPath = WpsExe, Active = false },
                new() { AppPath = "code.exe", Active = true, StepPixels = 137, GlideMs = 500 },
            };
            WheelRoutingTable table = ScrollTuningProjection.BuildTable(apps);

            Check("W2 规则：每条例外只投影成 1 条规则（不再展开 <目录>\\*）→ 共 2 条",
                table.Rules.Count == 2, $"count={table.Rules.Count}");

            // 真值表 1：同一全路径相等（同时钉住 Enabled=false 原样投影）
            WheelRule? exact = table.Match(WpsExe);
            Check("W2 规则（表 1）：同一全路径命中，且 Enabled=false 原样投影",
                exact is not null && exact.Enabled == false && exact.Pattern == WpsExe,
                $"pattern={exact?.Pattern} enabled={exact?.Enabled}");

            // 真值表 2：同一 \office6\ 根下的 WPS 套件互认
            WheelRule? suiteEt = table.Match(Office6Dir + @"\et.exe");
            Check("W2 规则（表 2）：同 \\office6\\ 根下的 WPS 套件程序命中（wps 规则 → et.exe）",
                suiteEt is not null && suiteEt.Pattern == WpsExe, $"pattern={suiteEt?.Pattern}");

            // 真值表 3：同目录的无关程序不命中（撤销 <安装目录>\* 宽化）
            WheelRule? sameDirOther = table.Match(Office6Dir + @"\notepad.exe");
            Check("W2 规则（表 3）：同目录的无关程序不命中（不再有 <目录>\\* 宽化）",
                sameDirOther is null, $"pattern={sameDirOther?.Pattern}");

            // 真值表 4：别的目录的同名程序不命中（全路径精确不跨目录）
            WheelRule? otherDir = table.Match(@"D:\Elsewhere\wps.exe");
            Check("W2 规则（表 4）：别的目录的同名程序不命中（全路径精确不跨目录）",
                otherDir is null, $"pattern={otherDir?.Pattern}");

            // 真值表 5：裸名规则按主干命中任意目录的全路径
            WheelRule? bareFull = table.Match(@"D:\Tools\code.exe");
            Check("W2 规则（表 5）：裸名规则按主干命中任意目录的全路径输入",
                bareFull is not null && bareFull.Pattern == "code.exe", $"pattern={bareFull?.Pattern}");

            // 真值表 6：≥3 字母前缀同族（裸名规则不限安装目录）
            WheelRule? codeOss = table.Match(@"D:\Tools\code-oss.exe");
            Check("W2 规则（表 6）：裸名规则按前缀同族命中 code-oss.exe",
                codeOss is not null && codeOss.Pattern == "code.exe", $"pattern={codeOss?.Pattern}");

            // 真值表 7：裸名目标也命中裸名规则
            WheelRule? bareTarget = table.Match("code.exe");
            Check("W2 规则（表 7）：裸名目标命中裸名规则",
                bareTarget is not null && bareTarget.Pattern == "code.exe", $"pattern={bareTarget?.Pattern}");

            // 真值表 10：带路径规则 + 前缀同族 + 同一 \office6\ 根 → 命中
            WheelRule? suitePdf = table.Match(Office6Dir + @"\wpspdf.exe");
            Check("W2 规则（表 10）：带路径规则在同根下按前缀同族命中 wpspdf.exe",
                suitePdf is not null && suitePdf.Pattern == WpsExe, $"pattern={suitePdf?.Pattern}");

            // 真值表 8 / 9：裸名规则没有安装根 → 非同族的套件不命中，前缀同族的套件命中
            WheelRoutingTable bareSuite = ScrollTuningProjection.BuildTable(
                new List<ScrollAppRule> { new() { AppPath = "wps.exe", Active = false } });
            WheelRule? bareEt = bareSuite.Match(Office6Dir + @"\et.exe");
            Check("W2 规则（表 8）：裸名规则没有安装根，非同族的套件程序（et）不命中",
                bareEt is null, $"pattern={bareEt?.Pattern}");
            WheelRule? barePdf = bareSuite.Match(Office6Dir + @"\wpspdf.exe");
            Check("W2 规则（表 9）：裸名规则按前缀同族命中 wpspdf.exe",
                barePdf is not null && barePdf.Pattern == "wps.exe", $"pattern={barePdf?.Pattern}");

            // 真值表 11：主干不足 3 个字符不做同族
            WheelRoutingTable shortStemTable = ScrollTuningProjection.BuildTable(
                new List<ScrollAppRule> { new() { AppPath = "a.exe", Active = false } });
            WheelRule? shortStemHit = shortStemTable.Match("ab.exe");
            Check("W2 规则（表 11）：主干不足 3 个字符不按同族匹配（a.exe 不命中 ab.exe）",
                shortStemHit is null, $"pattern={shortStemHit?.Pattern}");

            // 真值表 13：? / * 是字面字符，不当通配
            WheelRoutingTable literalTable = ScrollTuningProjection.BuildTable(
                new List<ScrollAppRule> { new() { AppPath = @"C:\x\a?.exe", Active = false } });
            WheelRule? literalHit = literalTable.Match(@"C:\x\ab.exe");
            Check("W2 规则（表 13）：规则里的 ? 当字面量（C:\\x\\a?.exe 不命中 C:\\x\\ab.exe）",
                literalHit is null, $"pattern={literalHit?.Pattern}");

            // 真值表 14：同目录的无关程序不命中（撤销 <安装目录>\* 宽化）
            WheelRoutingTable gameTable = ScrollTuningProjection.BuildTable(
                new List<ScrollAppRule>
                {
                    new() { AppPath = @"C:\Games\Starfield\Starfield.exe", Active = false },
                });
            WheelRule? otherGame = gameTable.Match(@"C:\Games\Starfield\other.exe");
            Check("W2 规则（表 14）：同目录的无关程序不命中（Starfield.exe 不命中 other.exe）",
                otherGame is null, $"pattern={otherGame?.Pattern}");

            // 真值表 12：列表顺序第一命中（不再有「精确先于通配」的优先级）
            WheelRoutingTable orderedTable = ScrollTuningProjection.BuildTable(
                new List<ScrollAppRule>
                {
                    new() { AppPath = "code.exe", Active = false },
                    new() { AppPath = @"D:\Tools\code.exe", Active = true },
                });
            WheelRule? firstHit = orderedTable.Match(@"D:\Tools\code.exe");
            Check("W2 规则（表 12）：列表顺序第一命中（第一条裸名规则胜出，后面的精确规则不抢）",
                firstHit is not null && firstHit.Pattern == "code.exe", $"pattern={firstHit?.Pattern}");

            WheelRule? code = table.Match("code.exe");
            Check("W2 规则：Enabled=true 的规则投影成继承全局（null），不单独开闸",
                code is not null && code.Enabled is null && code.StepSize == 137 && code.AnimationTimeMs == 500,
                $"enabled={code?.Enabled} step={code?.StepSize} anim={code?.AnimationTimeMs}");

            WheelRouteDecision codeRoute = new WheelRouter().Route(
                new WheelInput { Delta = 120, AtUs = T0, Application = "code.exe" }, baseTuning, table);
            Check("W2 规则：命中后覆盖步长/动画（137 像素 / 500ms）",
                codeRoute.Accepted && Math.Abs(codeRoute.Pixels - 137.0) < 1e-9
                && codeRoute.Tuning.AnimationTimeMs == 500,
                $"px={codeRoute.Pixels} anim={codeRoute.Tuning.AnimationTimeMs}");

            WheelRouteDecision codeGlobalOff = new WheelRouter().Route(
                new WheelInput { Delta = 120, AtUs = T0, Application = "code.exe" },
                baseTuning with { Enabled = false }, table);
            Check("W2 规则：全局关着时，规则 Enabled=true 不开闸（Rejected=Disabled）",
                codeGlobalOff.Reject == WheelReject.Disabled, $"reject={codeGlobalOff.Reject}");

            WheelRouteDecision etRoute = new WheelRouter().Route(
                new WheelInput { Delta = 120, AtUs = T0, Application = Office6Dir + @"\et.exe" }, baseTuning, table);
            Check("W2 规则：同根套件程序命中禁用规则 → DisabledForApplication 且 MatchedRule 为那条规则",
                etRoute.Reject == WheelReject.DisabledForApplication && etRoute.MatchedRule == WpsExe,
                $"reject={etRoute.Reject} matched={etRoute.MatchedRule}");

            // 基类语义（未覆写）：精确先于通配 —— 本表不走这条，但基类行为必须原样保留。
            var precedence = new WheelRoutingTable();
            precedence.Add(new WheelRule { Pattern = @"C:\Apps\*", Enabled = false });
            precedence.Add(new WheelRule { Pattern = "special.exe", Enabled = true });
            WheelRule? picked = precedence.Match(@"C:\Apps\special.exe");
            Check("W2 规则：基类精确规则先于通配命中（通配排在前面也不抢）",
                picked is not null && picked.Pattern == "special.exe", $"pattern={picked?.Pattern}");
        }

        /* ── 宿主闸门（ScrollPump.OnWheel 的宿主短路与计数桶）──────── */
        Section("平滑滚动 W2：宿主闸门");
        {
            var settingsOff = new AppSettings();   // 出厂 Scroll.Enabled == false
            using (var pump = new ScrollPump(() => settingsOff))
            {
                pump.IsKeyDownForTest = _ => false;
                pump.TargetForTest = () => ("", "");
                bool taken = pump.OnWheel(120, false, false);
                Check("宿主：设置关着 → OnWheel 放行，并计入「设置关闭」桶",
                    !taken && pump.RejectedDisabled == 1 && pump.RejectedBlocked == 0
                    && pump.RejectedBinding == 0 && pump.RejectedRule == 0,
                    $"taken={taken} disabled={pump.RejectedDisabled} blocked={pump.RejectedBlocked}");
            }

            var settingsOn = new AppSettings();
            settingsOn.Scroll.Active = true;
            using (var pump = new ScrollPump(() => settingsOn) { IsKeyDownForTest = _ => false, TargetForTest = () => ("", "") })
            {
                bool zero = pump.OnWheel(0, false, false);
                Check("宿主：delta=0 不接管且不记账（ZeroDelta 不入任何桶）",
                    !zero && pump.RejectedDisabled == 0 && pump.RejectedBlocked == 0
                    && pump.RejectedBinding == 0 && pump.RejectedRule == 0
                    && pump.RejectedTouchpad == 0 && pump.RejectedInjected == 0,
                    $"zero={zero} disabled={pump.RejectedDisabled}");

                bool injected = pump.OnWheel(120, true, false);
                Check("宿主：自己注入的回声 → 放行并计入「判成自己注入」桶",
                    !injected && pump.RejectedInjected == 1, $"injected={injected} n={pump.RejectedInjected}");

                pump.WheelBindingHeld = (dir, horizontal) => dir == 1 && !horizontal;
                bool bound = pump.OnWheel(120, false, false);
                Check("宿主：触发键绑定占着 → 放行并计入「绑定占用」桶（早于调引擎）",
                    !bound && pump.RejectedBinding == 1 && pump.RejectedRule == 0,
                    $"bound={bound} binding={pump.RejectedBinding}");
                pump.WheelBindingHeld = null;

                pump.Suspended = true;
                long beforeDisabled = pump.RejectedDisabled;
                long beforeBinding = pump.RejectedBinding;
                bool paused = pump.OnWheel(120, false, false);
                Check("宿主：全局暂停优先于一切、且不记账",
                    !paused && pump.RejectedDisabled == beforeDisabled && pump.RejectedBinding == beforeBinding,
                    $"paused={paused} disabled={pump.RejectedDisabled} binding={pump.RejectedBinding}");
                pump.Suspended = false;
            }

            /* ── 横向滚轮不被「触摸板细碎 delta」闸门误伤（QA F-03 回归）──
             * 出厂 IgnoreTouchpad=true：竖向 ±30 这类非 120 倍数的 delta 会被判成触摸板而放行；
             * 横向没有这回事 —— 硬件 HWHEEL 本身就是小刻度，被判成触摸板会让横向平滑直接失效。
             * 旧实现（WheelVerdict.EvaluateTarget）就是在 `if (!x.Horizontal)` 里判的。 */
            var settingsHw = new AppSettings();
            settingsHw.Scroll.Active = true;
            ScrollPump.SendForTest = (_, _) => { };      // 拦掉真注入：这一条会真的进引擎并被接受
            try
            {
                using var pump = new ScrollPump(() => settingsHw)
                {
                    IsKeyDownForTest = _ => false,
                    TargetForTest = () => ("", ""),
                };

                bool vertSmall = pump.OnWheel(30, false, false);
                Check("宿主：竖向 ±30 细碎 delta → 计入「触摸板细碎 delta」桶并放行",
                    !vertSmall && pump.RejectedTouchpad == 1 && pump.SmoothCount == 0,
                    $"taken={vertSmall} touchpad={pump.RejectedTouchpad} smooth={pump.SmoothCount}");

                bool horizSmall = pump.OnWheel(30, false, true);
                Check("宿主：横向 ±30 细碎 delta → 不被触摸板闸门拒绝（F-03）",
                    horizSmall && pump.RejectedTouchpad == 1 && pump.SmoothCount == 1,
                    $"taken={horizSmall} touchpad={pump.RejectedTouchpad} smooth={pump.SmoothCount}");
            }
            finally
            {
                ScrollPump.SendForTest = null;
            }
        }
    }
}
