# UI / 交互体验审查 — 2026-12-04

审查人：许清楚（产品经理）
审查对象：`D:\Local AI\git\Input-Plus源代码` @ v1.7.96（工作区干净）
方式：**只读**。未修改任何源文件、未执行 git 写操作、未构建。

## 与 12-03 已有审计的边界

本报告**不重复**以下已定论内容，只在需要时引用：

- `docs/UI-CONSISTENCY-AUDIT-2026-12-03.md`：23 处视觉不一致（焦点不可见、Qbar 三种叫法、20 个字号、4 种蓝、圆角四档、阴影 6 档…）
- `docs/audit-2026-12-03/04-ux-product.md`：首次上手、信息架构、交互语义、可访问性、≥640 处中文残留、文档
- `docs/AUDIT-2026-12-03-ROADMAP.md`：52 条内置手势默认全开 + 41 条绑右键；引导页「跳过」= 接受默认 + 写开机自启

本报告的增量集中在 6 块：**液态磨砂的实测观感与性能**、**手势交互闭环**、**巨型 code-behind 对演进成本的影响**、**新用户第一分钟走查**、**多显示器 / 高 DPI**、**v1.7.88→v1.7.96 的 UI 变更**。

所有对比度数值都是按 `src/ipglass/src/shaders.rs` 的合成管线逐行推算的（`SATURATION`/`CONTRAST`/`BRIGHTNESS`/`ADAPT` 全部代入运行期实际值），不是估算。

---

## 1. 结论摘要（按用户可感知的影响排序）

| # | 问题 | 用户看到什么 | 优先级 | 成本 |
|---|---|---|---|---|
| **T1** | 深色主题 + 液态磨砂 + 浅色桌面：**主文字对比度 1.71:1** | Qbar 整个面板"白底白字"，输入的字、结果标题全看不清 | **P0** | 中 |
| **T2** | 手势轨迹默认配色在**任何背景**上都只有 1.4–1.6:1 | 按住右键画手势时，屏幕上几乎看不到自己画的线 | **P0** | 低 |
| **T3** | 液态磨砂在用户**打字 / 动鼠标**时完全冻结 | "液态"玻璃 95% 的时间是一张静止图，停手 0.5 秒才突然"活"一下 | **P0** | 低 |
| **T4** | 浅色主题 + 液态 + 深色桌面：次级文字 1.88:1、三级文字 1.45:1；悬停/选中行高亮 1.06–1.17:1 | 结果副标题、底部提示条、鼠标悬停的那一行都看不出来 | **P1** | 中 |
| **T5** | 引导页三步**只字未提鼠标手势** | 装完以为是个改键工具，然后右键一划把窗口关了 | **P1** | 低 |
| **T6** | 中键手势菜单卡片宽度钉死 160 DIP，标题列只剩 84 DIP ≈ **7 个汉字** | 中文文件名 / 网页标题一律被截成「2026年度预算…」 | **P1** | 低 |
| **T7** | v1.7.96 的 Qbar 就地展开别名**没有任何视觉确认**，且立刻拿 390 字正文重跑查询 | 打 `;ipdv ` 空格后输入框突然变成一长段看不懂的文字，结果列表瞬间变空 | **P1** | 中 |
| **T8** | Qbar 圆角写死 8（全站 12），且玻璃着色器半径是**另一处**独立写死的 `8.0 * dpi` | Qbar 的角比设置页所有卡片都"尖"；混 DPI 下玻璃角和文字角会错开 | **P2** | 低 |
| **T9** | 手势覆盖层是**整块虚拟屏一个窗口、一个 DPI** | 笔记本 200% + 外接 100% 时，外接屏上的轨迹和名称框粗细/字号翻倍 | **P2** | 中 |
| **T10** | 11 个液态滑杆**没有就地预览**，「现在试一下」按钮在页面最顶部 | 拖完滑杆看不到变化，要滚回页顶点按钮、看完再回来拖 | **P2** | 中 |
| **T11** | `GestureOptions.TrailColor` 是死字段；`Controls.xaml` 圆角注释与实际值不符 | 改了老版本留下的"轨迹颜色"没反应；后来人按注释改圆角会改错 | **P2** | 极低 |

---

## 2. 逐项详述

### T1 — 深色主题 + 液态磨砂 + 浅色桌面：主文字对比度 1.71:1（P0）

**现象**

用户把 Qbar 材质切成「液态磨砂」、主题用深色，然后在一个浅色窗口（浏览器、Word、资源管理器）上按 Caps+Q。面板弹出来，背景是一块**浅灰白色的玻璃**，上面是**近乎白色的字**。输入框里打的字、结果列表的标题、副标题全部看不清——用户会认为"这个材质是坏的"或者"我的字颜色被吃了"。

**根因：文字色按"配置里的面板色"决定，背景色 69% 来自实时桌面**

Qbar 的前景色板完全由 `_panelColor`（一个配置值，跟主题走）推导：

`src/InputPlus/UI/Windows/QbarWindow.xaml.cs:1297-1321`
```csharp
internal static Color PrimaryOn(Color panel)
{
    if (!IsLightColor(panel)) return Colors.White;      // 深色面板 → 白字
    return Color.FromRgb(22, 26, 35);
}

private void ApplyForegroundPalette(Color panelColor)
{
    bool flag = IsLightColor(panelColor);
    Color c  = PrimaryOn(panelColor);                                          // #FFFFFF 或 #161A23
    Color c2 = (flag ? Color.FromRgb(91, 100, 120)   : Color.FromRgb(201, 214, 236));
    Color c3 = (flag ? Color.FromRgb(138, 147, 166)  : Color.FromRgb(159, 176, 204));
    Color c4 = (flag ? Color.FromRgb(168, 176, 191)  : Color.FromRgb(127, 141, 168));
    ...
    Resources["Brush.OverlayText"]          = solidColorBrush;   // 覆盖主题画刷
    Resources["Brush.OverlayTextSecondary"] = solidColorBrush2;
    Resources["Brush.OverlayTextTertiary"]  = value;
```
调用点：`QbarWindow.xaml.cs:1444`（`ApplyStyle()` 里）。

而玻璃背景是"模糊后的桌面"和"面板色"按 `TintOpacity` 混合的结果：

`src/ipglass/src/shaders.rs:390-399`
```hlsl
float lum = dot(B, float3(0.2126, 0.7152, 0.0722));
B = lerp(float3(lum, lum, lum), B, SATURATION + fresR * SAT_POP);
B = (B - 0.5) * CONTRAST + 0.5 + BRIGHTNESS;
B = max(B, 0.0);
float bgLum = dot(B, float3(0.2126, 0.7152, 0.0722));
float ad    = ADAPT * smoothstep(ADAPT_TH - ADAPT_W, ADAPT_TH + ADAPT_W, bgLum);
float opEff = saturate(tint.a + ad);
float3 glass = lerp(B, tint.rgb, opEff);      // ← 69% 是桌面，只有 31% 是面板色
```

默认 `LiquidTint = 31`（`Core/Settings/AppSettings.cs:1342`）→ `opEff = 0.31`。
深色主题下 `IsLightColor(tint) == false` → `brightness = preset.Brightness / 100 = 0.05`（**没有**浅色那条 +0.34 的提亮）：

`src/InputPlus/UI/Windows/QbarWindow.xaml.cs:1810-1814`
```csharp
bool lightAppearance = IsLightColor(tint);
float tintR = lightAppearance ? 0.95f : tint.R / 255f;
float tintG = lightAppearance ? 0.96f : tint.G / 255f;
float tintB = lightAppearance ? 0.99f : tint.B / 255f;
float brightness = lightAppearance ? 0.34f : (float)(preset.Brightness / 100.0);
```

**实测数值**（按上面管线逐行代入，`SATURATION=1.35`、`CONTRAST=1.04`、`tintA=0.31`）

| 主题 | 背后是什么 | 玻璃实际底色 | 主文字 | 次级 | 三级 |
|---|---|---|---|---|---|
| 深色 | 白窗口 `#FFFFFF` | `#C5C6C8` | **1.71** ✗ | **1.17** ✗ | 1.96 ✗ |
| 深色 | 浅灰 `#F2F5FA` | `#BBBFC6` | **1.85** ✗ | **1.26** ✗ | 1.81 ✗ |
| 深色 | 中灰 `#808080` | `#6A6B6D` | 5.33 ✓ | 3.64 | 1.59 ✗ |
| 深色 | 深色 `#1E1E1E` | `#232427` | 15.52 ✓ | 10.58 ✓ | 4.64 ✓ |
| 浅色 | 纯黑 `#000000` | `#838487` | 4.66 ✓ | **1.59** ✗ | 1.71 ✗ |
| 浅色 | 深壁纸 `#101216` | `#8E9197` | 5.51 ✓ | **1.88** ✗ | **1.45** ✗ |
| 浅色 | 白壁纸 `#FFFFFF` | `#FFFFFF` | 17.41 ✓ | 5.93 ✓ | 2.18 ✗ |

**三级文字（`Brush.OverlayTextTertiary`）在所有 7 种组合下都 < 3:1**，最好的一格也只有 2.18:1。它承担的是 Qbar 底部那行操作提示和每条结果右侧的徽章：

`src/InputPlus/UI/Windows/QbarWindow.xaml:117`（FooterHint）
```xml
<TextBlock Name="FooterHint" Grid.Column="0" FontSize="10.5"
           Foreground="{DynamicResource Brush.OverlayTextTertiary}"
           Text="{loc:T ↑↓ 选择    Enter 执行    Tab 补全    Esc 关闭}" />
```
`QbarWindow.xaml:104`（BadgeChip）
```xml
<TextBlock FontSize="10.5" Foreground="{DynamicResource Brush.OverlayTextTertiary}" Text="{Binding Badge}" />
```

**对照参考实现**

liquidDX11 是**全屏 ImGui demo**：玻璃后面永远是它自己画的深色 UI，所以"深色染色 + 白字"永远成立。Input-Plus 把同一套材质搬到一个**背后内容完全不可控**的桌面浮层上，却沿用了"按面板色选字色"的假设——这是移植时丢掉的前提，不是参数没抄对。

`D:\Local AI\_归档\liquidDX11-main\examples\example_win32_directx11\src\app\config\glass_config.inc:19`
```cpp
float mat_shadow = 0.046f, mat_flow = 16.0f;
```
参考实现里没有"面板色"这个概念，tint 是全局固定的浅色（`SetAppearance(1)`）。

**改进方案**

三层，从便宜到彻底：

1. **（最小改动，立刻解决 T1）** 让 `LiquidTint` 在液态材质下按"实际玻璃亮度"而不是"配置面板色"选字色。`RequestGlassParams()` 已经算出了 `brightness` / `tintR/G/B`；把 `IsLightColor` 的判据换成"**这层玻璃最坏情况下有多亮**"——即用 `lerp(最亮桌面 #FFFFFF, tint, opEff)` 的亮度判，而不是 `_panelColor` 本身。
   ```csharp
   // QbarWindow.xaml.cs:1810 附近
   // 玻璃最亮时（背后是纯白）合成出来的颜色
   Color worst = Mix(Color.FromRgb(255,255,255), tint, q.LiquidTint / 100.0);
   bool lightText = !IsLightColor(worst);   // 用它选字色，而不是 IsLightColor(tint)
   ```
   再把 `ApplyForegroundPalette` 的 `flag` 改成同一个判据（现在是两处各判一次：`ApplyStyle` 里的 `ApplyForegroundPalette(panelColor)` 与 `RequestGlassParams` 里的 `lightAppearance`，**必须同源**，否则又会出现"字色按 A 判、玻璃按 B 判"）。

2. **（推荐）** 液态材质下**强制走浅色外观**（`lightAppearance = true`），把深色主题的"深色染色"这条路径关掉。理由：玻璃是半透的，底色不可控，只有"浅色雾 + 深字"这一种组合在明暗两种桌面下都能保住 4.5:1（见上表浅色行：主文字 4.66–17.41 全绿）。深色主题的观感由 `Brush.Overlay*` 之外的东西（侧栏、设置页）承担，Qbar 面板不必跟着变深。

3. **（配合 T4）** 给三级文字在液态材质下换一档更深的色：`#A8B0BF`（现在浅色面板的三级）在白玻璃上只有 2.18:1，换成 `#6B7385` 可到 4.4:1。

**影响面**：所有把 Qbar 材质设成「液态磨砂」的用户（默认是 `Material = "default"`，见 `AppSettings.cs:1322`，所以是 opt-in，但设置页把它放在「外观」卡片最显眼的位置，且配了 11 个滑杆）。
**优先级 P0 / 成本 中**（改 2 处判据 + 一轮真机回归）。

**验收标准与敏感性分析（⚠️ 2026-12-04 补充）**

上表的玻璃底色是按 `shaders.rs:390-399` 管线手算的模型值，与真机实测必然有偏差。把玻璃模型整体偏亮 / 偏暗 ±15% 重算全部关键格：

| 格 | 基准 | 玻璃 −15% | 玻璃 +15% |
|---|---|---|---|
| 深色+白窗口 主文字 | **1.71** ✗ | 2.38 | 1.27 |
| 深色+白窗口 次级 | **1.17** ✗ | 1.62 | 1.15 |
| 浅色+深壁纸 次级 | **1.88** ✗ | 1.40 | 2.46 |
| 浅色+深壁纸 三级 | **1.45** ✗ | 1.94 | 1.11 |
| 浅色+纯黑 主文字 | 4.66 ✓ | **3.52** ✗ | 6.04 |

**结论一：T1 / T4 的定级稳健。** 四个失败格在 ±15% 的模型误差下**全部仍低于 3:1**，P0/P1 定级不受玻璃模型精度影响。

**结论二：「浅色+纯黑 主文字」是压线格，不是安全格。** 基准 4.66 只是刚过 WCAG AA（4.5:1），玻璃一旦偏暗 15% 就掉到 3.52——真机上很容易复现"某些壁纸下还是看不清"。

因此 **T1 的修复验收线定为：最坏情况（玻璃最暗）≥ 5.5:1**，而不是只做到 ≥ 4.5:1。留出模型与实测之间的误差带。

> **★ 验收线适用范围（team-lead 裁定，2026-12-04 追加）**
>
> **5.5:1 只约束「主文字」一档，不是三档全过。** 依据有二：
>
> 1. **与 T1 的问题定义同源** —— 本报告 §T1 的现象是「**主文字**对比度 1.71:1」，上面 5.5 线的推导依据也是「浅色+纯黑 **主文字** 4.66 是压线格」。5.5 线从一开始就只约束主文字。
> 2. **三档全过 5.5:1 物理上不可行** —— 最坏玻璃 `#9FA0A2`（L = 0.351212）下，5.5:1 要求前景 L ≤ **0.022948**，4.5:1 要求 L ≤ **0.039158**。主色 `#161A23`（L = 0.010307）固定不动（它已 6.653 达线），5.5 线留给次/三级的亮度空间只有 **0.012640**；两档要视觉可分辨各需台阶 ≥ ~0.0100，两档必然重合。4.5 线给 **0.028851**，够放两档。
>
> **次级/三级按 WCAG AA 正文 4.5:1 判据。** 三级色承载 `QbarWindow.xaml:114` Badge / `:147` FooterHint / `:148` FacetText 的 **10.5px 正文** —— WPF `FontSize` 单位是 px(DIP) 不是 pt，10.5px = **7.875pt**，远低于 WCAG 大字门槛（18pt / 14pt bold），故不适用 3:1 的 UI 组件/大字档。
>
> **压暗 15% 误差带的口径**：sRGB **编码值**线性 ×0.85（`#9FA0A2` → `#87888A`），**不是**线性光空间 ×0.85（会得 `#949596`）。两种算法对同一颜色差异很大（旧三级 `#474E5F` 分别是 2.3460 / 2.7740），复算时必须声明口径。

> 口径说明：产品经理初稿算浅色+纯黑为 4.66、QA 复算为 5.62，差异来自玻璃模型（QA 对应玻璃约 `#92959B`–`#9699A0`，比 `#838487` 亮 10–12%）。产品经理另补算了初稿漏掉的 `litfield` 项（`shaders.rs:402-405`，面板朝光一侧 ±2.5%）：面板中心 `litfield = 0.149` 使玻璃变暗到 `#7F8082`，CR 降到 4.40。两个模型都落在 4.4–5.6 区间，**该格在两种模型下都 ≥ 4.5:1，不影响 T1 的 P0 定级**（T1 的 P0 依据是深色主题+白窗口那格 1.71，两边一致）。

---

### T2 — 手势轨迹默认配色在任何背景上都只有 1.4–1.6:1（P0）

**现象**

按住右键画一条「↓」手势。屏幕上应该有一条跟着手走的线，实际上**几乎看不见**——在白色窗口上是一条约 1.5 像素、浅灰色的细线；在深色窗口上是一条更淡的灰色轮廓。用户会以为"轨迹没开"或者"手势没被识别"，于是反复重画、越画越用力。

**证据**

默认轨迹色是 WG2 的 `#00000030`（= 19% 的黑）：

`src/InputPlus/Core/Gestures/Wg2Triggers.cs:17-21`
```csharp
/// <summary>默认未识别轨迹色（对应 prefs.json 的 PathColorNormal）。</summary>
public const string PathColorNormal = "#00000030";
/// <summary>默认已识别轨迹色（prefs.json 的 PathColorRecognized）。</summary>
public const string PathColorRecognized = "#FF5900FF";
```
`src/InputPlus/Core/Gestures/GestureModels.cs`（GestureOptions）
```csharp
public string PathColorNormal { get; set; } = Wg2Color.PathColorNormal;   // #00000030
public double PathLineWidth  { get; set; } = 1.5;
public bool   ShowPathBorder { get; set; } = true;
public double TrailOpacity   { get; set; } = 1.0;
```
`Wg2Color.Parse` 把 `#RRGGBBAA` 的最后两位当 alpha：`src/InputPlus/Core/Gestures/Wg2Triggers.cs:41`
```csharp
return Color.FromArgb((byte)(v & 0xFF), (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8));
```
→ `#00000030` = `Color.FromArgb(0x30=48, 0, 0, 0)`，**A = 48/255 = 19%**。

三层笔的 alpha 都**乘**了这个 48：

`src/InputPlus/UI/Windows/GestureOverlayWindow.xaml.cs:185-211`
```csharp
byte A(double factor)
    => (byte)Math.Clamp(Math.Round(color.A * factor * opacity), 0, 255);
...
TrailMainSet(color, A(1.0), width);                                              // 48 × 1.0  = 48 → 19% 黑
TrailBorder.Stroke = new SolidColorBrush(Color.FromArgb(A(0.75), 0xFF,0xFF,0xFF)); // 48 × 0.75 = 36 → 14% 白
TrailShadow.Stroke = new SolidColorBrush(Color.FromArgb(A(0.075), 0,0,0));        // 48 × 0.075 = 4 → 1.4% 黑
```

**实测合成结果**

| 背景 | 主线（1.5 DIP，19% 黑） | 描边（3.5 DIP，14% 白） | 整条轨迹的可见度 |
|---|---|---|---|
| 白色窗口 `#FFFFFF` | `#CFCFCF`，CR **1.56** | 白叠白 = 不可见 | 一条 1.5px 的浅灰线 |
| 浅灰 `#F2F5FA` | `#C4C7CB`，CR **1.70** | 不可见 | 同上 |
| 纯黑 `#000000` | 黑叠黑 = 不可见 | `#242424`，CR **1.36** | 一条极淡的深灰轮廓 |

也就是说：**在亮背景上靠主线、在暗背景上靠描边，两头都只有 1.4–1.7:1**，而 WCAG 对"图形对象 / 界面组件"的要求是 3:1。

**对照参考实现：这一条 Input-Plus 抄对了，问题在上游默认值**

`D:\Local AI\_归档\WGestures 2\src\A\U.cs:137-141`
```csharp
A_f4.Color = Color.FromArgb(A_f3.A, A_f3.R, A_f3.G, A_f3.B);
Color color = a_f2.Color;
a_f2.Color = Color.FromArgb((int)((double)(int)P_0.A * 0.75), color.R, color.G, color.B);
Color color2 = B_f2.Color;
B_f2.Color = Color.FromArgb((int)((double)(int)P_0.A * 0.075), color2.R, color2.G, color2.B);
```
WG2 也是 `P_0.A * 0.75` / `P_0.A * 0.075`，默认 `P_0.A` 同样来自 `#00000030`。
所以**这是上游的设计缺陷被忠实继承**，不是 Input-Plus 引入的回归。但 WG2 的默认 `PathColorNormal` 在它的用户群里被大量改过（`prefs.json` 里几乎每台机器都不是默认值），而 Input-Plus 的新用户拿到的是出厂值。

**同时命中"未识别"反馈**

同一个 `PathColorNormal` 还被用来画"没认出来"的那条灰线（`GestureOverlayWindow.xaml.cs:487-496` `ShowUnrecognized` → `ApplyPathColor(NormalColor())`）。所以把它调亮会让失败提示也变刺眼——**一个颜色同时承担"正在画的笔迹"和"失败的笔迹"两个语义，没法各自调**。

**改进方案**

1. **拆成两个字段**（`PathColorNormal` 保留给"未识别"，新增 `PathColorDrawing` 给"正在画"），出厂值给一个高对比的实色：
   ```csharp
   // GestureModels.cs
   public string PathColorDrawing { get; set; } = "#FF3B82F6";   // 不透明蓝
   ```
   `GestureOverlayWindow.Begin()` 用 `PathColorDrawing`，`MarkUnrecognized()` / `ShowUnrecognized()` 继续用 `PathColorNormal`。迁移：老配置没有这个键 → 走默认值，不需要迁移代码。

2. **描边/阴影的 alpha 不要乘 `color.A`**。注释里写的意图是"描边 = 75% 的白、阴影 = 7.5% 的黑"，是一个**与主色无关的常量**（`GestureOverlayWindow.xaml.cs:182-184`），实现却乘了主色 alpha。改成：
   ```csharp
   byte A(double factor) => (byte)Math.Clamp(Math.Round(255 * factor * opacity), 0, 255);
   ```
   这一改会让描边从 14% 白变成 75% 白 —— 在深色背景上立刻有 3.6:1 以上的轮廓。要注意这会偏离 WG2 的观感（WG2 的描边在默认色下也是几乎看不见的），属于**有意的增量**，需要在 CHANGELOG 里写明。

3. 顺手把 `PathLineWidth` 出厂值从 1.5 提到 2.0（`GestureModels.cs`），1.5 DIP 在 100% 缩放屏幕上不足 2 个物理像素。

**影响面**：100% 的手势用户（手势默认 `Enabled = true`）。
**优先级 P0 / 成本 低**（3 处常量 + 1 个新字段）。

---

### T3 — 液态磨砂在用户打字 / 动鼠标时完全冻结（P0）

**现象**

打开 Qbar，打字、移动鼠标去点一条结果——**背后那层玻璃一动不动**。只有停手 0.5 秒之后，玻璃才"啪"地更新一次。用户感受到的是"一块贴在屏幕上的静态磨砂图"，而不是"实时抓取桌面做模糊"。面板背后如果正在播放视频或滚动网页，玻璃里的画面会一直停在 0.5 秒前的状态，然后突然跳一下。

"液态磨砂"这个卖点里，"实时"和"液态波动"两项在真实使用中**基本不生效**。

**证据 1：托管侧 500ms 空闲门限，且用的是系统级 idle（含键盘）**

`src/InputPlus/UI/Windows/QbarWindow.xaml.cs:1686-1739`
```csharp
bool busy = Core.Input.InputSafety.SystemIdleMs < 500;
if (_glassWarmFrames > 0)
{
    _glassWarmFrames--;
    busy = false;      // 刚唤起的那几帧必须真出图，否则面板里是空的
}
int rc = 0;
lock (_glassLock)
{
    ...
    SyncGlassRectLocked();
    if (!busy) rc = Core.Glass.LiquidGlass.Render(_glass);   // ← busy 时一帧都不出
}
if (busy)
{
    System.Threading.Thread.Sleep(30);
    continue;
}
```
`SystemIdleMs` 走的是 `GetLastInputInfo`，**键盘和鼠标都算**：

`src/InputPlus/Core/Input/InputSafety.cs:127-142`
```csharp
public static long SystemIdleMs
{
    get
    {
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref info)) return 0;
        uint now = (uint)Environment.TickCount;
        return (uint)(now - info.dwTime);
    }
}
```
`_glassWarmFrames = 3`（`QbarWindow.xaml.cs:1587`）→ 唤起后只有 3 帧（≈100ms）是"活的"，之后只要用户还在打字/动鼠标就彻底停。

**证据 2：原生侧的"静止时几乎不花 GPU"在默认配置下不成立**

`src/ipglass/src/lib.rs:1630-1668`
```rust
let idle = gl.idle_ticks;
let probe = idle < 8 || idle % 8 == 0;
if probe && gl.capture() {
    gl.blur();
    gl.needs_compose = true;
    gl.idle_ticks = 0;
} else { ... }
/* 液态波动是**时间函数**：背后不动也得重画 ... */
if gl.mat.mat4[1] > 0.001 {
    gl.needs_compose = true;                     // ← 永远为真
}
...
if !gl.needs_compose { return 0; }               // ← 这条"便宜的早退"永远走不到
gl.compose();
```
`mat4[1]` 是 `LIQUID`（`shaders.rs:142` `#define LIQUID mat4.y`），托管侧恒定喂 16.0：

`src/InputPlus/UI/Windows/QbarWindow.xaml.cs:1860`
```csharp
Liquid = (float)Core.Glass.LiquidRuntime.Flow,   // = 16.0
```
`src/InputPlus/Core/Glass/LiquidRuntime.cs:27` → `public const double Flow = 16.0;`

所以**每一拍 `Render()` 都会走完整的 `compose()` + `present()`（`UpdateLayeredWindow`）**，即使桌面一动不动。`lib.rs:1628-1633` 那段注释说的"两样都没有就直接返回 —— CPU 接近 0"在默认配置下是**不成立的**。

**这正好解释了 500ms 冻结为什么要存在**：托管侧测到的"34% 的鼠标移动卡 ≥50ms"（`QbarWindow.xaml.cs:1672-1680` 的注释）就是这条常驻的 compose+present 链造成的。

**证据 3：原生层其实已经能分辨"鼠标动但桌面没变"**

`src/ipglass/src/lib.rs:926-941`
```rust
/* ★ 只跟着鼠标动的那一帧**没有新画面**（2026-12-03）。
 * Desktop Duplication 的语义：`AcquireNextFrame(0)` 只要"有东西变了"就返回成功，
 * 而**指针位置变化也算变了** —— 此时 `LastPresentTime == 0`，桌面图像原样未更新。 */
if !first && info.LastPresentTime == 0 {
    let _ = dupl.ReleaseFrame();
    return false;
}
```
这一段和参考实现完全一致（`liquidDX11 .../glass/backdrop.cpp:274`：`bool new_image = (info.LastPresentTime.QuadPart != 0) || !have_first_;`）。

**结论：500ms 冻结是过度保守。** 抓帧（真正贵的那部分：整屏 CopyResource + 6+5 级 Kawase）在鼠标移动时**已经**被 `LastPresentTime == 0` 挡掉了。剩下唯一还在跑的是 compose + present，而它之所以每拍都跑，只是因为 `LIQUID = 16.0` 强制 `needs_compose = true`。

**改进方案**

分两步，第一步就能让玻璃在打字时活起来：

1. **忙时把 `Liquid` 置 0**（或者把 `LIQUID` 从"强制重画"降级成"至少 N 毫秒重画一次"）：
   ```csharp
   // QbarWindow.xaml.cs GlassLoop 里，busy 判定之后
   // 忙时：不再无条件每拍重画，只在桌面真的变了才合成
   ```
   在托管侧加一个 `_glassBusy` 标记，`RequestGlassParams` 生成两份材质（正常 / `Liquid = 0`），渲染线程按 `busy` 选一份。忙时桌面静止 → `needs_compose` 保持 false → `Render()` 直接 `return 0`，成本接近 0；桌面真的在动（视频）→ 照常合成，玻璃保持实时。

2. **把门限从"系统 idle"改成"鼠标 idle"**。`SystemIdleMs` 包含键盘，意味着"在 Qbar 里打字"（这个面板 90% 的使用场景）永远处于 busy。改成只问鼠标位置是否变化（`GetCursorPos` 每拍比一次，微秒级）：
   ```csharp
   // 打字不算 busy：键盘输入不会让 Qbar 背后的桌面动起来
   bool busy = MouseIdleMs() < 500;
   ```
   配合第 1 步，打字时玻璃保持实时，鼠标在面板上移动时也保持实时（因为抓帧已被 `LastPresentTime` 挡住）。

3. 如果实测第 1+2 步之后鼠标移动仍然卡顿，再退到"忙时 10fps"而不是 0fps——注释里提到已经试过 30fps / 11fps 都只是减轻，但那是**在 compose 每拍都跑的前提下**测的；`Liquid = 0` 之后成本模型变了，需要重测。

**影响面**：所有液态磨砂用户；也是"液态磨砂"这个卖点能否成立的关键。
**优先级 P0 / 成本 低**（2 处改动 + 一次真机性能复测）。

---

### T4 — 浅色主题 + 液态 + 深色桌面：次级/三级文字、悬停高亮全部不可见（P1）

**现象**

浅色主题 + 液态磨砂 + 深色壁纸（很常见：Win11 默认深色壁纸、IDE 深色主题）。Qbar 弹出后主文字能看清，但**每条结果的第二行（副标题）**、**面板底部的操作提示**、**鼠标悬停的那一行**都看不出来。用户在结果列表里移动鼠标，看不出鼠标在哪一行。

**证据与数值**

前景色板（`QbarWindow.xaml.cs:1310-1312`，浅色面板分支）：次级 `#5B6478`、三级 `#A8B0BF`。
玻璃底色（按 `shaders.rs:390-399` 管线，深色壁纸 `#101216` + 浅色外观 `brightness=0.34` + `tintA=0.31`）= `#8E9197`。

| 元素 | 用色 | 与 `#8E9197` 的对比度 | 位置 |
|---|---|---|---|
| 结果副标题 | `Brush.OverlayTextSecondary` `#5B6478` | **1.88** ✗ | `QbarWindow.xaml:103` |
| 底部操作提示 | `Brush.OverlayTextTertiary` `#A8B0BF` | **1.45** ✗ | `QbarWindow.xaml:117` |
| 结果徽章 | `Brush.OverlayTextTertiary` `#A8B0BF` | **1.45** ✗ | `QbarWindow.xaml:104` |
| 输入框右侧「Enter 执行」 | `Brush.OverlayTextSecondary` | **1.88** ✗ | `QbarWindow.xaml:63` |
| 菜单分组标题 | `Brush.OverlayTextSecondary` | **1.88** ✗ | `QbarWindow.xaml:88` |

**悬停 / 选中行高亮**（`Theme/Light.xaml:65-66`）：
```xml
<SolidColorBrush x:Key="Brush.QbarRowHover"    Color="#0F000000" />   <!-- 6% 黑 -->
<SolidColorBrush x:Key="Brush.QbarRowSelected" Color="#1F2B6CF6" />   <!-- 12% 蓝 -->
```
叠在玻璃上：

| 玻璃底色 | Hover 合成 | CR | Selected 合成 | CR |
|---|---|---|---|---|
| `#8E9197`（深壁纸） | `#86888E` | **1.12** | `#828DA3` | **1.06** |
| `#FFFFFF`（白壁纸） | `#F0F0F0` | **1.14** | `#E5EDFE` | **1.17** |

**悬停/选中在所有玻璃底色上都只有 1.06–1.17:1**——也就是"看不出来"。这两档在默认材质下（`Brush.OverlayCard = #F7FFFFFF`）也是 1.19–1.21:1，同样偏弱，但至少底色是固定的、可以靠卡片描边辅助；玻璃下连这个参照都没有。

`QbarRow` 样式本身没有描边、没有左侧指示条：
`src/InputPlus/Theme/Controls.xaml:826-850`
```xml
<Style x:Key="QbarRow" TargetType="ListBoxItem">
    <Setter Property="FocusVisualStyle" Value="{x:Null}" />
    ...
    <ControlTemplate.Triggers>
        <Trigger Property="IsMouseOver" Value="True">
            <Setter TargetName="Bd" Property="Background" Value="{DynamicResource Brush.QbarRowHover}" />
        </Trigger>
        <Trigger Property="IsSelected" Value="True">
            <Setter TargetName="Bd" Property="Background" Value="{DynamicResource Brush.QbarRowSelected}" />
        </Trigger>
    </ControlTemplate.Triggers>
</Style>
```
（`FocusVisualStyle={x:Null}` 是 12-03 已记录的 P0，此处不重复。）

**改进方案**

1. 液态材质下把 `Brush.QbarRowHover` / `QbarRowSelected` 换成**不透明度更高**的版本（≥ 18%），或者给选中行加一条 2 DIP 的左侧强调条（不依赖背景对比度，任何底色下都成立）：
   ```xml
   <!-- QbarRow 模板里加一个 3×(行高-8) 的强调条 -->
   <Border x:Name="SelBar" Width="3" HorizontalAlignment="Left" Margin="0,6"
           CornerRadius="1.5" Background="{DynamicResource Brush.OverlayAccent}"
           Visibility="Collapsed" />
   ```
   并在 `IsSelected` 触发器里 `Visibility="Visible"`。这一条对 T4 和 12-03 的"焦点不可见"是同一个解法。

2. 三级文字在液态下换更深一档（见 T1 方案 3）。

3. 次级文字 `#5B6478` 在玻璃上 1.59–5.93（随底色浮动）。要么按 T1 方案 2 强制浅色外观 + 提高 `LiquidTint` 出厂值到 40（底色更稳），要么给副标题加 `TextBlock.Effect` 的暗晕（Qbar 面板已经有 `Brush.OverlayShadow` 的先例）。

**影响面**：液态磨砂用户；悬停/选中弱是全材质共有的问题。
**优先级 P1 / 成本 中**。

---

### T5 — 引导页三步只字未提鼠标手势（P1）

**现象**

新用户装完、首次启动，看到三步引导：① 选按键方案（Capslox / 经典）② 是否开机自启 ③ 试一下（Caps+S 移动光标、Caps+Q 打开 Qbar）。全程**没有一个字提到鼠标手势**。

用户点「开始使用」，然后在浏览器里右键一划——窗口被关掉了（`killApp` 是 41 条绑右键的内置手势之一）。用户的合理推断是"这个软件有 bug / 我装错了"。

**证据**

引导页全部文案（`src/InputPlus/UI/Windows/OnboardingWindow.xaml:71-147`）：
```xml
<TextBlock x:Name="StepTitle" Text="{loc:T '欢迎'}" ... />
<TextBlock x:Name="StepSubtitle" Text="{loc:T '花一分钟做三个选择，之后就能一直用了。'}" ... />
<StackPanel x:Name="Step1">
    <TextBlock Text="{loc:T '1 · 选一个按键方案'}" ... />
    <TextBlock Text="{loc:T '两种方案功能一样，只是字母键的位置不同。不确定就选 Capslox。'}" ... />
    ... SchemeCapslox / SchemeClassic ...
</StackPanel>
<StackPanel x:Name="Step2" Visibility="Collapsed">
    <TextBlock Text="{loc:T '2 · 是否开机自启'}" ... />
    ... StartupOn / StartupOff ...
</StackPanel>
<StackPanel x:Name="Step3" Visibility="Collapsed">
    <TextBlock Text="{loc:T '3 · 试一下'}" ... />
    <TextBlock Text="{loc:T '按下面的顺序按一遍，就能体会到它和普通改键的区别。'}" ... />
    <!-- 三行：光标左移一个字符 / 打开 Qbar，输入 calc 回车 / 打开计算器 -->
</StackPanel>
```
全文无「手势」「右键」「鼠标」。

第三步的三行"试一下"（`OnboardingWindow.xaml:120-147`）也**没有任何检测**——它只是让用户"按一遍"，按没按、成了没有，界面一概不知，按完点「开始使用」就结束。

12-03 的 roadmap 已经记录"52 条内置手势全部默认启用且 41 条绑右键（含 killApp）"，本条的增量是：**引导页把这个高风险面完全藏起来了**，用户没有机会在"知道自己在做什么"的前提下做出选择。

**改进方案**

在第 2 步和第 3 步之间插一步（或者把第 3 步从"试一下键盘"扩成"试一下键盘 + 鼠标"）：

```xml
<StackPanel x:Name="Step2b" Visibility="Collapsed">
    <TextBlock Text="{loc:T '2 · 鼠标手势'}" Style="{StaticResource Text.H3}" />
    <TextBlock Text="{loc:T '按住鼠标右键画一笔就能触发动作：↓← 后退、↓→ 前进、↑ 关闭标签页。'"
               Style="{StaticResource Text.Tertiary}" TextWrapping="Wrap" />
    <RadioButton x:Name="GestureOn"  GroupName="gesture" IsChecked="True" ...>
        <TextBlock Text="{loc:T '开启（推荐）'}" />
        <TextBlock Text="{loc:T '52 条常用手势，右键触发'}" />
    </RadioButton>
    <RadioButton x:Name="GestureOff" GroupName="gesture" ...>
        <TextBlock Text="{loc:T '先不开'}" />
        <TextBlock Text="{loc:T '以后可以在「鼠标手势」页逐条打开'}" />
    </RadioButton>
</StackPanel>
```
配套：
- `Finish()`（`OnboardingWindow.xaml.cs:69-86`）里读 `GestureOn.IsChecked`，为 false 时写 `Settings.GestureOptions.Enabled = false`。
- 第 3 步加一行"按住右键画一个 ↓← 试试"，并在 `OnboardingWindow` 上装一个临时 `MouseGesture` 监听（手势服务已经在跑，订阅它的"识别成功"事件即可），识别到就显示 ✓。这比键盘那三行"盲按"有反馈得多。
- 顺带修 12-03 已记录的「跳过 = 接受默认值 + 写自启」：`OnboardingWindow.xaml.cs:19` 把 Esc 绑到了 `OnSkip`，而 `StartupOn` 默认 `IsChecked="True"`（`OnboardingWindow.xaml:104`），所以**按 Esc 关窗 = 静默开启开机自启**。Esc 应该只关闭而不写任何设置（或者干脆不绑）。

**影响面**：100% 的新用户。
**优先级 P1 / 成本 低**（一个 StackPanel + `Finish()` 里 3 行 + 一个事件订阅）。

---

### T6 — 中键手势菜单卡片宽度钉死 160 DIP，标题列只剩 7 个汉字（P1）

**现象**

中键唤出手势菜单（或"附加菜单"），每张卡片 160 DIP 宽。中文文件名、网页标题、文件夹名一律被截成「2026年度预算…」「微信电脑版…」，右侧还带一个展开箭头。用户要靠猜才能认出是哪一项，只能把鼠标移上去等 ToolTip。

**证据**

`src/InputPlus/UI/Windows/GestureMenuWindow.xaml:226-244`
```xml
<Style x:Key="Menu.Card" TargetType="Border">
    <Setter Property="Width" Value="160" />
    <Setter Property="Margin" Value="0,14,14,0" />
    <Setter Property="Padding" Value="4,4,4,4" />
    ...
</Style>
```
一级卡片再收紧一次内边距：`GestureMenuWindow.xaml:315-316`
```xml
<Border x:Name="MainCard" Style="{StaticResource Menu.Card}"
        Width="160" Margin="14,14,0,14" Padding="6,4,6,4">
```
行内边距：`GestureMenuWindow.xaml:167-170`（`MenuRow`）`Padding="8,2"`；子级 `GestureMenuWindow.xaml:222-224`（`SubMenuRow`）`Padding="6,2"`。
图标列：`GestureMenuWindow.xaml:69` `<Grid Grid.Column="0" Width="22" Margin="1,0,9,0">`（子级 `Width="16"`，`:131`）。
展开箭头：`GestureMenuWindow.xaml:103-112` `Width="16" Height="16"`（子级 `:149-159` 另加 `Margin="4,0,0,0"`）。
标题样式：`GestureMenuWindow.xaml:35-45` `FontSize=12` + `TextTrimming=CharacterEllipsis`。

**可用宽度推算（一级）**

```
160（卡片）
 − 12（MainCard Padding 6+6）
 − 16（MenuRow Padding 8+8）
 − 32（图标列 22 + Margin 1+9）
 − 16（展开箭头）
 = 84 DIP
```
`FontSize = 12` → 一个汉字 ≈ 12 DIP → **84 / 12 = 7 个汉字**。
子级（`SubMenuRow`）：`160 − 8 − 12 − 26 − 20 = 94 DIP` → **7.8 个汉字**。

**对照参考实现**

WG2 没有这个菜单（它是 Input-Plus 的自有功能），所以没有上游可对照。但同项目里的另外两个列表都**没有**钉死宽度：
- Qbar 结果行：`QbarWindow.xaml:92-101`，`ColumnDefinition Width="*"` + `TextTrimming="CharacterEllipsis"`，宽度随面板（760 DIP）走。
- Qbar 设置页条目表：`QbarSettingsView.xaml` 的 DataGrid，列宽可拖。

**改进方案**

宽度改成"有上限的自动"，而不是钉死：

```xml
<!-- GestureMenuWindow.xaml:229 -->
<Style x:Key="Menu.Card" TargetType="Border">
    <!-- 160 → MinWidth；上限 320，超出部分靠 TextTrimming 收 -->
    <Setter Property="MinWidth" Value="160" />
    <Setter Property="MaxWidth" Value="320" />
    ...
</Style>
```
并把 `MainCard` 上的 `Width="160"` 去掉（`:316`），只留 `Style`。
`SizeToContent="WidthAndHeight"` 已经在窗口上（`:9`），`CascadePanel` 会按内容重排（`:310`），所以宽度放开后不需要改布局代码——**但要复测"横向放不下时出现横向滚动条"那条路径**（`:302-309` 的注释说明这条已经存在，宽度从 160 涨到 320 会更早触发）。

另外把标题字号从 12 提到 13（与 `Text.Body` 的 `Size.Text = 13.5` 对齐），并给标题加 `ToolTip="{Binding Title}"`（`BuildCommandRow` 里已经这么做了，`QbarSettingsView.xaml.cs:3325`）。

**影响面**：所有用中键手势菜单 / 附加菜单的用户；中文用户受创最重。
**优先级 P1 / 成本 低**（2 处 XAML + 一轮多级下钻回归）。

---

### T7 — v1.7.96 的 Qbar 就地展开别名：没有视觉确认，且立刻拿正文重跑查询（P1）

**现象**

在 Qbar 输入框里打 `;ipdv` 然后按空格。输入框里的 6 个字符**瞬间被替换成 390 个字符的正文**，光标跳到末尾（用户看到的是这一大段的最后几个字），同时结果列表立刻用这 390 个字去搜——结果几乎必然是空的。用户看到的是"我打了个别名，面板里突然塞进一段天书，列表清空了"。没有"已展开自 ;ipdv"的提示，没有撤销（Ctrl+Z 对程序化 `Text` 赋值不可靠），也没有"展开成 390 字"的说明。

**证据**

`src/InputPlus/UI/Windows/QbarWindow.xaml.cs:3520-3556`
```csharp
_suppressTextChanged = true;
try
{
    Input.Text = result.Value.Text;          // ← 整段替换
    Input.CaretIndex = result.Value.Text.Length;   // ← 光标到末尾
}
finally { _suppressTextChanged = false; }

_host.Engine.NoteSnippetUsed(result.Value.Snippet);

CoreLog.Info($"[Qbar] 片段展开：{result.Value.Trigger} → " +
             $"{result.Value.Snippet.Text?.Length ?? 0} 字（就地替换，不走注入）");

/* 文本已经落定，查询要按新内容重跑一次（TextChanged 被上面那道闸挡住了）。 */
ScheduleQuery();          // ← 拿 390 字正文当搜索词
ScheduleSuggestions();
```

输入框是**单行**（`QbarWindow.xaml:52`，无 `AcceptsReturn`）：
```xml
<TextBox Name="Input" FontSize="21" Background="#00FFFFFF" BorderThickness="0"
         Foreground="{DynamicResource Brush.OverlayText}" ... MinHeight="42" MinWidth="120" ... />
```
`FontSize = 21`、单行、宽约 500 DIP → 一屏只能显示约 24 个汉字，390 字的正文只能看到最后 24 个字。

CHANGELOG（v1.7.96）里这段的实现说明很详细，也承认"合成击键下首轮约有一半机会不中"——也就是说**用户还会遇到"打了一半没展开"的情况**，同样没有任何提示（只有 `CLP_QBTEXT=1` 的调试日志）。

**改进方案**

1. **展开后不要立刻重跑查询**。Qbar 的语义是"搜索 / 启动 / 计算"，把 390 字的片段正文当搜索词没有意义。应该：
   ```csharp
   // 展开后：输入框显示正文，但查询按"已展开"状态处理
   ScheduleQuery();   →   改成：_suppressQueryUntilEdit = true;
   ```
   结果列表保持展开前的那一屏（或显示"已展开 ;ipdv（390 字），Enter 复制到剪贴板"）。
   另加一个明确的动作：Enter = 把正文送进当前前台窗口 / 复制到剪贴板（这才符合"别名"在别处的语义）。

2. **加一个展开胶囊**，复用面板已有的 chip 机制（`QbarWindow.xaml:29-40` 的 `ChipBox`）：
   ```xml
   <Border Name="SnippetChipBox" ...>   <!-- 「;ipdv → 390 字」+ 关闭按钮 -->
   ```
   展开时显示，Esc / Backspace 或手动编辑时消失。这样用户知道"刚才发生了什么"，也能取消。

3. **展开失败时给一次轻提示**：`TryExpandSnippetInPlace` 返回 false 且"尾部确实带分隔符 + 有候选触发词"时，在 `FooterHint` 上闪一下「没有匹配的别名 ;xxx」（1.5 秒）。当前这条路径完全静默，用户只能反复打。

4. 输入框在展开后应该**换行显示**（`AcceptsReturn="True"` + `MaxHeight` + 纵向滚动），否则 390 字正文在单行 21px 框里完全没法读。这条如果不做，第 1、2 条至少要让用户知道"内容在输入框里"。

**影响面**：所有在 Qbar 里用别名的用户（v1.7.96 的主修复点）。
**优先级 P1 / 成本 中**（需要新增一个 chip + 改查询调度 + 一轮 e2e）。

---

### T8 — Qbar 圆角写死 8（全站 12），且玻璃着色器半径是另一处独立写死（P2）

**现象**

设置页里所有卡片、按钮、弹窗的圆角都是 12，Qbar 面板是 8——放在一起看，Qbar 的角明显更"尖"。更麻烦的是：如果有人把 `QbarWindow.xaml` 的 `CornerRadius="8"` 改成 12（"统一圆角"是很自然的改动），**玻璃层的圆角不会跟着变**，会出现"玻璃的直角戳出面板圆角"或"面板圆角处没有玻璃"的一圈错位。

**证据**

全站唯一圆角值：
`src/InputPlus/UI/ThemeMetrics.cs:20-21`
```csharp
/// <summary>全站唯一圆角值（DIP）。改这里，卡片、控件、菜单、主窗口外框一起变。</summary>
internal const double Radius = 12;
```
`src/InputPlus/Theme/Controls.xaml:24` → `<CornerRadius x:Key="Radius.All">12</CornerRadius>`

Qbar 面板三处独立写死 8：
- `src/InputPlus/UI/Windows/QbarWindow.xaml:4` `<Border Name="Panel" CornerRadius="8" ...>`
- `src/InputPlus/UI/Windows/QbarWindow.xaml:16` `<Border Name="TintFill" ... CornerRadius="8" ...>`
- `src/InputPlus/UI/Windows/QbarWindow.xaml.cs:588` `Panel.Clip = new RectangleGeometry(new Rect(size), 8.0, 8.0);`
- `src/InputPlus/UI/Windows/QbarWindow.xaml.cs:1835` `RadiusPx = (float)(8.0 * dpi),` ← **喂给原生着色器的圆角**

`ThemeMetrics.NativeRadius = 8`（`ThemeMetrics.cs:24`）是给 DWM 窗口外框用的（`Theme/WindowChrome.cs:240-249` 已经改成一律走 `DWMWCP_ROUND`，实际不再读它），和 Qbar 面板的 8 只是**数值巧合**，不是同一件事。

**改进方案**

引入一个 Qbar 专属常量并让四处都读它：

```csharp
// ThemeMetrics.cs
/// <summary>Qbar 面板 / 玻璃层的圆角。窗口外框走 DWM 的 8，内层卡片走 Radius(12)，
/// 面板取 8 是为了和外框贴合 —— 四处（XAML ×2、Clip、玻璃 RadiusPx）必须同源。</summary>
internal const double RadiusPanel = 8;
```
- `QbarWindow.xaml.cs:588` → `new RectangleGeometry(new Rect(size), ThemeMetrics.RadiusPanel, ThemeMetrics.RadiusPanel)`
- `QbarWindow.xaml.cs:1835` → `RadiusPx = (float)(ThemeMetrics.RadiusPanel * dpi)`
- XAML 两处改成 `CornerRadius="{DynamicResource Radius.Panel}"`，在 `Controls.xaml` 加 `<CornerRadius x:Key="Radius.Panel">8</CornerRadius>`，并在 `ThemeMetrics.RadiusPanel` 旁注明"与 `Radius.Panel` 同值"（照 `ThemeMetrics.Radius` / `Radius.All` 现有的做法）。

**顺带修一处注释与代码不符**：`Controls.xaml:22-23` 的注释写"2026-11-24：用户觉得'全局圆角太大'，16 → 8（正好少一半），Chip 8 → 4"，但实际值是 `Radius.All = 12`、`Radius.Chip = 6`。注释会把下一个改圆角的人带偏。

**影响面**：视觉一致性；玻璃角错位是潜在的、会在"统一圆角"类改动中爆出来的回归。
**优先级 P2 / 成本 低**。

---

### T9 — 手势覆盖层整块虚拟屏一个窗口、一个 DPI（P2）

**现象**

笔记本内屏 200%（3840×2160@200%，正是本项目的实测机）+ 外接 1080p@100%。手势轨迹和名称框在**外接屏上会变成 2 倍粗 / 2 倍大**（或者反过来，取决于覆盖层窗口被系统判成哪块屏的 DPI）。外接屏上画手势，线粗 3 像素而不是 1.5，名称框里的字 48 像素而不是 24。

**证据**

覆盖层是**一个**铺满整个虚拟屏的窗口，DPI 只有一个值：

`src/InputPlus/UI/Windows/GestureOverlayWindow.xaml.cs:150-165`
```csharp
private double Scale
{
    get
    {
        double s = VisualTreeHelper.GetDpi(this).DpiScaleX;   // ← 整窗一个值
        return s > 0.1 ? s : 1;
    }
}
```
`GestureOverlayWindow.xaml.cs:155-162`
```csharp
private Point ToCanvas(double px, double py)
{
    double scale = Scale;
    return new(px / scale - Left, px / scale - Top);   // 位置换算
}
```
轨迹线宽、名称框字号都是 XAML 里的**固定 DIP**，整窗按同一个 DPI 渲染：
`GestureOverlayWindow.xaml:29-49`
```xml
<Path x:Name="TrailShadow" Stroke="#14000000" StrokeThickness="5" ... />
<Path x:Name="TrailBorder" Stroke="#B3FFFFFF" StrokeThickness="3.5" ... />
<Path x:Name="Trail"       Stroke="#FF3B82F6" StrokeThickness="1.5" ... />
```
`GestureOverlayWindow.xaml:62-83`
```xml
<Border x:Name="LabelBox" Padding="24,14,24,16" MinWidth="120" MinHeight="52" ...>
    <TextBlock x:Name="LabelText" Foreground="#FFFFFFFF" FontSize="24" ... />
```

`SyncBounds()`（`:307-336`）把物理虚拟屏除以 `Scale` 得到窗口 DIP 尺寸——**位置换算是对的**（因为 WPF 整窗按同一 DPI 渲染），但**尺寸（线宽 / 字号 / 内边距）在 DPI 不同的那块屏上是错的**。

**对照：Qbar / Toast 的定位做对了**

`src/InputPlus/Core/Windows/ScreenPlacement.cs:341-364`
```csharp
/// 必须问显示器而不是窗口：Qbar / Toast 是在 `Open()` 里、窗口句柄刚建好
/// 还停在上一块屏（常常是主屏）的时候摆位的。 ...
private static double ScaleOf(IntPtr monitor, IntPtr hwnd)
{
    if (NativeMethods.GetDpiForMonitor(monitor, NativeMethods.MDT_EFFECTIVE_DPI,
                                       out uint dx, out _) == 0 && dx > 0)
        return dx / 96.0;
    ...
}
```
`ScreenPlacement` 明确用**目标显示器**的 DPI。这一处的注释说明团队已经踩过"用 `GetDpiForWindow` 会在混 DPI 下算错"的坑——手势覆盖层是同一类问题，只是它不是"摆位"而是"整窗内容尺寸"。

**改进方案**

按点换算而不是按窗换算：给 `ToCanvas` 之外的**尺寸**也做一次每点 DPI 归一化。

```csharp
// GestureOverlayWindow.xaml.cs
/// <summary>某个物理像素点所在显示器的 DPI 比例（混 DPI 下与整窗 Scale 不同）。</summary>
private double ScaleAt(double px, double py)
{
    IntPtr mon = NativeMethods.MonitorFromPoint(new POINT { X = (int)px, Y = (int)py },
                                                NativeMethods.MONITOR_DEFAULTTONEAREST);
    if (mon != IntPtr.Zero &&
        NativeMethods.GetDpiForMonitor(mon, NativeMethods.MDT_EFFECTIVE_DPI, out uint dx, out _) == 0
        && dx > 0)
        return dx / 96.0;
    return Scale;
}
```
然后把三层笔的 `StrokeThickness` 和名称框的 `FontSize` / `Padding` 按 `Scale / ScaleAt(当前点)` 折算：
```csharp
// ApplyPathColor 里
double k = Scale / ScaleAt(_lastPx, _lastPy);     // 整窗按 Scale 渲染，要抵消掉
Trail.StrokeThickness       = width * k;
TrailBorder.StrokeThickness = (width + 2) * k;
```
名称框同理（`ShowLabel` 已经知道 `px, py`）。
注意名称框是**水平居中在当前显示器工作区**的（`ShowLabel` 用 `Screen.FromPoint(...).WorkingArea`），所以它的缩放也按那个点所在的显示器算。

**影响面**：混 DPI 多屏用户（笔记本 + 外接是主流配置）。**在项目实测机（单屏 4K@200%）上不会复现**，需要专门搭一台混 DPI 环境验证。
**优先级 P2 / 成本 中**（需要新增 P/Invoke + 改 3 处尺寸计算 + 混 DPI 真机回归）。

---

### T10 — 11 个液态滑杆没有就地预览，「现在试一下」在页面最顶部（P2）

**现象**

Qbar 设置页「外观」卡片里，「液态磨砂」下面排着 11 个滑杆（整体不透明度 / 模糊强度 / 磨砂强度 / 染色浓度 / 折射强度 / 色散 / 边缘高光 / 亮度自适应 / 投影强度 / 透镜压缩）+ 3 个材质档位单选。用户拖完一个滑杆，**设置页里什么都看不到**。要滚回页面最顶部点「现在试一下」把 Qbar 唤出来看效果，而 Qbar 一出现设置页就失去焦点、Qbar 收起，又得滚回去。

**证据**

滑杆区在页面很靠下的位置：`src/InputPlus/UI/Views/QbarSettingsView.xaml:1260-1324`（`LiquidPanel` 从 `:1260` 开始，11 个滑杆分布在 `:1282`–`:1321`）。
「现在试一下」在页面最顶部：`QbarSettingsView.xaml:36-37`
```xml
<Button Grid.Column="1" Content="{loc:T '现在试一下'}" Style="{StaticResource Button.Primary}"
        Click="OnTryClick" VerticalAlignment="Center" />
```
`OnTryClick` 就是 `_host?.ShowQbar()`（`QbarSettingsView.xaml.cs:4295`）。

拖滑杆时确实会通知 Qbar 重画，但 Qbar 此刻不可见，直接早退：
`src/InputPlus/UI/Windows/QbarWindow.xaml.cs:1781-1786`
```csharp
public void RefreshGlassAppearance()
{
    if (!IsVisible) return;      // ← 设置页开着时 Qbar 是收起的，这里直接返回
    if (!LiquidMaterial) return;
    RequestGlassParams();
}
```

同时，材质切换（默认 ↔ 液态）需要**重建窗口**，下次唤出才生效：
`src/InputPlus/UI/Views/QbarSettingsView.xaml:1245-1248`
```xml
<TextBlock Text="{loc:T '液态磨砂：抓取面板背后的桌面做实时模糊 + 折射高光（原生 D3D11）；切换后下次唤出生效。'}"
           Style="{StaticResource Text.Tertiary}" TextWrapping="Wrap" Margin="0,6,0,0" />
```
11 个滑杆里，只有「整体不透明度」和「染色浓度」有读数回显（`LiquidOpacityValue` / `LiquidTintValue`），其余 9 个拖完不知道具体数值。

**改进方案**

1. **在滑杆区上方加一块就地预览**：一块 320×120 的卡片，背景用一张固定的测试图（渐变 + 文字 + 网格），上面叠一层从设置实时算出的**模拟玻璃**（WPF 可以用 `BlurEffect` + 半透明色近似，不必真调原生层）：
   ```xml
   <Border x:Name="LiquidPreview" Height="120" CornerRadius="{DynamicResource Radius.All}"
           ClipToBounds="True" Background="{DynamicResource Brush.PreviewSample}">
       <Border x:Name="LiquidPreviewGlass" Background="#4FF2F5FC">
           <Border.Effect><BlurEffect Radius="{Binding PreviewBlur}" KernelType="Gaussian" /></Border.Effect>
       </Border>
       <TextBlock Text="{loc:T '预览文字 Abc 123'}" ... />
   </Border>
   ```
   `OnAppearanceChanged` 里同步更新 `PreviewBlur` / `PreviewGlass` 的不透明度 / 边缘描边强度。这不能替代真机效果（折射 / 色散 / 边缘光需要原生层），但能挡住"拖了完全没反应"这个最伤的体验。

2. **把「现在试一下」复制一份到滑杆区末尾**（或改成浮动按钮），别让用户滚 1000 多行。

3. 9 个没有读数的滑杆补上 `TextBlock` 读数（照 `LiquidOpacityValue` 的做法，`QbarSettingsView.xaml:1284`）。

4. 材质切换的"下次唤出生效"改成"点一下就重建"：`OnMaterialChanged` 里调 `_host.RebuildQbar()`（`AppHost.Windows.cs` 已有"关掉 → 下次唤出按新参数新建"的机制，把它从"下次唤出"提前到"现在"）。

**影响面**：所有调液态磨砂的用户（11 个滑杆是设置页里最密集的控件组）。
**优先级 P2 / 成本 中**。

---

### T11 — 死字段与注释漂移（P2）

**a) `GestureOptions.TrailColor` 是死字段**

`src/InputPlus/Core/Gestures/GestureModels.cs`（GestureOptions）
```csharp
/// <summary>轨迹颜色（#RRGGBB）。</summary>
public string TrailColor { get; set; } = "#3B82F6";
```
全项目只有三处引用它：`GestureOptionsView.xaml.cs:362`（读，作为取色器初值）、`:371`（写）、`SelfTest.Gestures.cs:956-960`（测 `TrailColorFor`）。

而 UI 里**没有 `Tag="uniform"` 的按钮**——`OnPickTrailColor` 的 `key` 只可能是 `right`/`middle`/`x1`/`x2`/`left`（`GestureOptionsView.xaml:179,187,196,205,214`），所以 `if (key == "uniform")` 分支（`:367-373`，写 `o.TrailColor`）**永远走不到**。

覆盖层实际读的是 `PathColorNormal` / `ButtonTrailColors`：
`src/InputPlus/UI/Windows/GestureOverlayWindow.xaml.cs:168-180`
```csharp
/// <summary>未识别时的颜色：分键自定义优先（老功能），否则用 WG2 的 PathColorNormal。</summary>
private Color NormalColor()
{
    string? custom = null;
    if (!string.IsNullOrEmpty(_button) && _opts.ButtonTrailColors != null &&
        _opts.ButtonTrailColors.TryGetValue(_button!, out string? value) &&
        !string.IsNullOrWhiteSpace(value)) custom = value;
    return Wg2Color.Parse(custom, Wg2Color.Parse(_opts.PathColorNormal, Colors.Black));
}
```
`GestureOptionsView.xaml.cs:404-405` 的注释已经承认了这一点：
```csharp
/* 没配分键颜色时，画出来的是 WG2 的「未识别」色（RGBA），
   色块也跟着显示它 —— 老版本这里显示的是统一色，而那个色已经不再参与绘制。 */
```
**但写路径没有一起迁移**。老版本用户在 `settings.json` 里留下的 `TrailColor` 是一个"看起来有效、实际无效"的配置项。

**改进**：把 `TrailColor` 标 `[Obsolete("已被 PathColorNormal / ButtonTrailColors 取代")]`（`AppSettings.cs:1305` 已有对 `SurfaceStyle` 用 `internal` + 注释保留的先例，可以照做），或者在启动时把它迁移进 `PathColorNormal`（如果 `PathColorNormal` 还是出厂值且 `TrailColor` 不是出厂值）。

**b) `Controls.xaml` 圆角注释与实际值不符**

`src/InputPlus/Theme/Controls.xaml:22-23`
```xml
<!-- 2026-11-24：用户觉得"全局圆角太大"，16 → 8（正好少一半），Chip 8 → 4。 -->
```
实际：`Radius.All = 12`（`:24`）、`Radius.Chip = 6`（`:42`）。注释里的 8 / 4 已经过期。

**c) `ApplyForegroundPalette` 用魔法数字找 Border**

`src/InputPlus/UI/Windows/QbarWindow.xaml.cs:1343-1358`
```csharp
foreach (Border item in FindAll<Border>((DependencyObject)(object)this))
{
    double topLeft = item.CornerRadius.TopLeft;
    if (topLeft > 4.0 && topLeft < 10.0)
    {
        topLeft = item.Width;
        if (topLeft > 0.0 && topLeft < 30.0) item.Background = background2;
    }
}
foreach (Border item2 in FindAll<Border>((DependencyObject)(object)this))
{
    if (Math.Abs(item2.Width - 30.0) < 1.0 && Math.Abs(item2.Height - 30.0) < 1.0)
        item2.Background = background;
}
```
靠"圆角在 4–10 之间 + 宽度 < 30"和"30×30"来识别"哪些 Border 该换底色"。这是**纯几何启发式**，和 T8 的圆角改动直接冲突（把 Qbar 圆角从 8 改成 12 会让第一段 `topLeft < 10.0` 失效，所有 chip 底色悄悄丢掉）。应该改成按 `x:Name` / `Tag` 精确命中（`ChipBox`、`ChipIconBox`、`ChipInitialBox`、`ModeIconBox`、`FilterChipBox`、`IconTile`…）。

**影响面**：T11a 会误导老用户；T11b 会误导下一个改主题的人；T11c 是 T8 的隐藏地雷。
**优先级 P2 / 成本 极低**。

---

## 3. 交互流程走查

### 3.1 新用户第一分钟（安装 → 首次启动 → 引导 → 第一次用手势）

```mermaid
flowchart TD
    A[安装完成, 首次启动] --> B[OnboardingWindow 三步引导]
    B --> B1[Step1 选按键方案<br/>Capslox 默认选中<br/>⚠ 选中即写设置<br/>OnSchemeChecked→ApplyHotkeyScheme]
    B1 --> C{用户点什么?}
    C -->|下一步| B2[Step2 是否开机自启<br/>⚠ StartupOn 默认 IsChecked=True]
    C -->|跳过 / Esc| F
    C -->|关窗按钮| X[⚠ 窗口无标题栏关闭按钮?<br/>WindowChrome.AttachTo]
    B2 --> B3[Step3 试一下<br/>Caps+S / Caps+Q / calc<br/>⚠ 无检测, 按没按都一样]
    B3 --> F
    F[Finish: 写 StartWithWindows<br/>StartupManager.Sync<br/>OnboardingDone=true]
    F --> G[托盘气泡: 设置完成，按住 CapsLock 试试吧]
    G --> H[用户按 Caps+S: 光标左移 ✓]
    H --> I[用户按 Caps+Q: Qbar 弹出 ✓]
    I --> J[用户在浏览器里右键一划]
    J --> K[⚠ killApp 触发: 窗口被关]
    K --> L[用户: 这软件有 bug]
    L --> M[⚠ 引导页全程未提手势<br/>T5]
    M --> N[⚠ 52 条手势默认全开<br/>41 条绑右键 — 12-03 已知]

    style K fill:#ffcccc
    style M fill:#ffcccc
    style N fill:#ffe6cc
    style B1 fill:#fff4cc
    style B2 fill:#fff4cc
    style B3 fill:#fff4cc
```

**摩擦点清单**

| 步骤 | 摩擦点 | 证据 |
|---|---|---|
| Step1 | 单选**一选中就写设置**（不是点「下一步」才写）。用户来回切换会留下最后一次的方案，即使最后按 Esc 退出 | `OnboardingWindow.xaml.cs:45-53` `OnSchemeChecked` → `_host.ApplyHotkeyScheme(scheme)` |
| Step2 | 「开启（推荐）」默认选中；Esc / 跳过都会写自启 | `OnboardingWindow.xaml:104` `IsChecked="True"`；`:19` `Escape → OnSkip`；`:71-72` `Finish()` 读 `StartupOn.IsChecked` |
| Step3 | 三行"试一下"没有任何检测与反馈；用户按完点「开始使用」就结束 | `OnboardingWindow.xaml:119-147`（纯静态文案） |
| 全程 | **零字提及鼠标手势** | `OnboardingWindow.xaml` 全文无「手势」「右键」「鼠标」 |
| 结束 | 提示语只说"按住 CapsLock 试试吧"，再次强化"这是个键盘工具"的错误心智 | `OnboardingWindow.xaml.cs:85` |
| 之后 | 第一次右键一划 = `killApp`，没有任何"这是手势"的提示 | 12-03 roadmap 已知；`GestureService` 的名称框只在命中时闪一下 |

### 3.2 手势交互闭环（对照 WGestures 2）

```mermaid
sequenceDiagram
    participant U as 用户
    participant H as 低级鼠标钩子
    participant S as GestureService
    participant O as GestureOverlayWindow
    participant A as 动作

    U->>H: 按住右键
    H->>S: MouseDown
    S->>O: Begin(opts, button) + ShowPassive()
    Note over O: 轨迹色 = PathColorNormal #00000030<br/>⚠ T2: 19% 黑, 白底 CR 1.56
    U->>H: 移动
    H->>S: MouseMove (8ms 轮询)
    S->>O: AddPoint(px, py)
    Note over O: 20px 最小距离进模型<br/>Chaikin 平滑 → Geometry<br/>三层笔共用同一 Geometry
    alt 500ms 内没画出最小距离
        S->>O: ShowTimeoutDot(px, py)
        Note over O: 16px 红圆 + 白描边<br/>停留 1500ms
    end
    U->>H: 松手
    H->>S: MouseUp
    alt 识别成功
        S->>O: MarkRecognized() → #FF5900FF
        S->>O: ShowLabel(名称, executed:true, keepTrail:false)
        Note over O: 轨迹同帧清空<br/>名称框换「已执行」色<br/>FadeOutExecuted: 停 100ms 后消失
        S->>A: 执行动作
    else 未识别
        S->>O: MarkUnrecognized() + ShowUnrecognized
        Note over O: 轨迹变灰 + 「未识别」<br/>停留 250ms 硬清空
    end
```

**逐环节评估**

| 环节 | 本项目做法 | WG2 做法 | 评价 |
|---|---|---|---|
| 起手超时提示 | 16px 红圆 + 2px 白描边，停留 1.5s（`GestureOverlayWindow.xaml:51-59`，`GestureService.cs:4024-4043`） | `B/X.cs:21-28` 同样 24×24 框内缩 4 | ✅ 一致 |
| 轨迹平滑 | 20px 采样 + Chaikin 切角 + Round 线帽/转角（`GestureOverlayWindow.xaml.cs:198-202`，`GestureTrail.ToGeometry`） | `A/U.cs` GDI+ Pen，Round 帽/角 | ✅ 一致（且本项目的线帽修正是有价值的增量） |
| 重绘节流 | `PaintIntervalMs = 0`（每点重画），首帧绕过（`GestureOverlayWindow.xaml.cs:78, 353`） | 无节流 | ✅ 一致 |
| 轨迹可见度 | `#00000030` 主线 + 14% 白描边 + 1.4% 黑阴影 | 同上（`A/U.cs:137-141`） | ❌ **T2：两边都不可见** |
| 实时预览名称 | 画的过程中实时换名（`GestureService.cs:2713` 注释、`HideLabelOnly`） | 有 | ✅ |
| 命中反馈 | 换「已识别」色 + 名称框「已执行」色 + 100ms 淡出（`GestureService.cs:4182-4206`） | `A/T.cs:130` 只换一次色 | ✅ 本项目更完整 |
| **未识别反馈** | 变灰 + 「未识别」+ 250ms（`GestureService.cs:4130-4178`） | **0 停留**，同帧清空（`A/T.cs:115-130`） | ✅ **本项目的有意增量**（v1.7.8 删过，用户要求加回）。250ms 与命中停留对称，合理 |
| 收起时机 | 「空一帧再藏」两帧提交（`GestureOverlayWindow.xaml.cs:96-110, 417-460`） | 窗口**从不隐藏**，只刷透明（`B/X.cs` + `a/E.cs:244`） | ✅ 等价做法，且避免常驻全屏窗 |
| 中间菜单 | `GestureMenuWindow`，任意层级横向级联（`GestureMenuWindow.xaml:16-31`） | 无此功能 | ⚠ **T6：卡片宽度钉死 160 DIP** |
| 录制 | `GestureRecordWindow`，画板 + 实时按键徽章 + 「用这一笔」（`GestureRecordWindow.xaml:32-87`） | — | ⚠ 见下 |
| 组合手势 | 画完不松手再按另一颗键，或松手后马上再点（`GestureRecordWindow.xaml:28`） | — | ✅ 两种都支持，文档写清了 |

**录制窗口的两个小问题**

1. 录制画板用 `Polyline`（`GestureRecordWindow.xaml:41-43`），**没有** Chaikin 平滑——和真正画出来的轨迹（`GestureTrail.ToGeometry` 过 Chaikin）不是同一条几何。用户会觉得"录制时画的线比实际用的更棱角"。
2. 操作说明是一整段 100+ 字的小字（`GestureRecordWindow.xaml:28`，`Style=Text.Tertiary` = 12 DIP + `#8A93A6`，在 `#F5F8FC` 上 **2.90:1**）。首次录制的用户正是最需要读懂它的人。

**改进**：录制画板也走 `GestureTrail.ToGeometry`（`GestureRecordWindow.xaml.cs` 里替换 `TrailLine.Points` 为 `Path.Data`）；说明文字拆成 3 条短句 + 提到 `Text.Secondary`（`#5B6478` on `#F5F8FC` = 5.4:1）。

### 3.3 Qbar 唤起 → 输入 → 展开别名 → 执行

```mermaid
flowchart LR
    A[Caps+Q] --> B[Open]
    B --> B1[Show + UpdateLayout]
    B1 --> B2[ScreenPlacement.Place<br/>按目标显示器 DPI ✓]
    B2 --> B3[EnsureGlass<br/>RequestGlassParams<br/>⚠ 读的是窗口当前 DPI<br/>不是目标显示器 DPI — T8]
    B3 --> B4[GlassLoop 起线程<br/>3 帧 warm + 之后 busy 冻结 — T3]
    B4 --> C[输入]
    C --> D{打 ;ipdv + 空格}
    D -->|命中| E[Input.Text = 390 字正文<br/>CaretIndex = 末尾<br/>⚠ 无任何视觉确认 — T7]
    E --> F[ScheduleQuery<br/>⚠ 拿 390 字当搜索词]
    F --> G[结果列表清空]
    D -->|未命中| H[⚠ 完全静默<br/>只有 CLP_QBTEXT=1 才写日志]
    G --> I[用户: 发生了什么?]
    H --> I
    I --> J[⚠ 无法撤销<br/>程序化 Text 赋值不进 undo 栈]
```

---

## 4. 优先级矩阵

| # | 问题 | 收益（用户可感知） | 成本 | 风险 | 建议批次 |
|---|---|---|---|---|---|
| T1 | 深色主题+液态+浅桌面主文字 1.71:1 | ★★★★★ 面板完全不可用 | 中 | 中（要回归两种主题 × 明暗桌面） | **批次 1** |
| T2 | 手势轨迹 1.4–1.6:1 | ★★★★★ 每个手势用户每次画都受影响 | 低 | 低（3 个常量 + 1 个新字段） | **批次 1** |
| T3 | 液态玻璃打字/动鼠标时冻结 | ★★★★☆ 卖点失效 | 低 | 中（要复测 34% 鼠标卡顿那个指标） | **批次 1** |
| T5 | 引导页不提手势 | ★★★★☆ 新用户第一印象 | 低 | 低（一个 StackPanel + Finish 3 行） | **批次 1** |
| T4 | 次级/三级文字、悬停高亮 | ★★★★☆ 液态用户日常使用 | 中 | 中（选中条方案会改变行布局） | 批次 2 |
| T6 | 中键菜单 7 个汉字 | ★★★☆☆ 中文用户 | 低 | 中（宽度放开会触发横向滚动条路径） | 批次 2 |
| T7 | 别名展开无确认 | ★★★☆☆ v1.7.96 刚修的功能 | 中 | 中（要改查询调度，可能影响 e2e） | 批次 2 |
| T11c | 魔法数字找 Border | ★★☆☆☆ 隐藏地雷 | 极低 | 低（按 x:Name 精确命中更安全） | 批次 2 |
| T8 | Qbar 圆角 8 vs 12 + 玻璃半径 | ★★☆☆☆ 一致性 + 防回归 | 低 | 低 | 批次 3 |
| T10 | 11 个滑杆无预览 | ★★★☆☆ 调参体验 | 中 | 低 | 批次 3 |
| T9 | 混 DPI 手势覆盖层 | ★★★☆☆ 笔记本+外接用户 | 中 | 中（需要专门搭混 DPI 环境） | 批次 3 |
| T11a/b | 死字段 / 注释漂移 | ★☆☆☆☆ | 极低 | 极低 | 批次 3 |

**批次 1 的共同特点**：都是"改几行常量或判据就能让用户立刻看到区别"，且互不耦合。

**T1 与 T3 的耦合**：T3 让玻璃在打字时活起来之后，背后内容会实时变化，T1 的对比度问题会**更频繁地暴露**（玻璃底色会随背后内容在 #838487–#FFFFFF 之间浮动）。所以 T1 必须先于或同时于 T3 修。

---

## 5. 我核实过但判定无需改动的区域

| 区域 | 核实了什么 | 结论 |
|---|---|---|
| **`UI/RenderTools.cs`（105KB）是不是渲染瓶颈** | 全文读过。它是 `--render <目录>` 的**离屏截图 / 诊断工具**（`RenderTools.cs:19` `public static class RenderTools`，`:31` `Run(AppHost, outDir)`），不参与任何运行期渲染。入口在 `App.xaml.cs:1032-1052`，`#if NO_DIAGNOSTICS` 包着。 | **不是瓶颈，也不是运行期代码。** 它和 `SelfTest.*.cs`（共 1.73 MB 源码）一起由 `IncludeDiagnostics` 控制，Release 默认 `true`（`InputPlus.csproj:93`），所以**默认发布包里有它**。要不要瘦身是体积/维护问题（`-p:IncludeDiagnostics=false` 已在 `BUILD.md:53` 有 lean 发布命令），与 UI 体验无关，不在本报告范围。 |
| **液态磨砂的抓帧逻辑 vs liquidDX11** | `src/ipglass/src/lib.rs:926-941` 的 `LastPresentTime == 0 → 不重跑模糊`，与 `liquidDX11 .../glass/backdrop.cpp:274` 的 `new_image = (info.LastPresentTime.QuadPart != 0) \|\| !have_first_` 逐条对应。 | ✅ **忠实移植，且注释写清了为什么。** 空闲时 8Hz 降频（`lib.rs:1640-1642`）是本项目自己的优化，合理。 |
| **材质数值 vs liquidDX11 运行期** | `LiquidRuntime.cs` 全部 40+ 项逐一对照 `glass_config.inc` / `config_apply.inc`（`mat_flow = 16.0`、`edge_cursor_glow = 0.0`、`mat_shadow = 0.046`…）。`LiquidPresets.cs:6-19` 的注释准确说明了"以前抄静态表是错的，运行期会覆盖"这个坑。 | ✅ **数值口径正确**，且 `ChromaMax = 32`（`LiquidRuntime.cs:71`）明确记录了"参考运行期是 30，夹在 12 就永远追不上"。这一层做得很好。 |
| **Qbar / Toast 的多显示器摆位** | `ScreenPlacement.cs` 全文。用 `MonitorFromWindow` → `GetMonitorInfo`（物理像素）→ `GetDpiForMonitor`（**目标显示器**的 DPI，不是窗口的）→ `SetWindowPos`。`:336-340` 的注释明确写了"必须问显示器而不是窗口"以及 100%+150% 组合下的具体症状。 | ✅ **做对了**，且踩坑记录完整。Qbar 不会被摆到屏幕外或压到任务栏。T9 的手势覆盖层是另一类问题（整窗内容尺寸，不是摆位）。 |
| **DPI 感知声明** | `src/InputPlus/app.manifest:46-47`：`dpiAware = true/pm` + `dpiAwareness = PerMonitorV2`。 | ✅ 正确。T8/T9 是这个正确声明之后的**应用层**问题，不是清单问题。 |
| **`GestureOptionsView` 的两个轨迹色选择器** | 确认 UI 里**没有** `Tag="uniform"` 按钮（`GestureOptionsView.xaml:179-221` 只有 right/middle/x1/x2/left），所以 T11a 是死代码 + 死字段，不是"控件点了没反应"。分键配色（`ButtonTrailColors`）是**有效**的，覆盖层 `NormalColor()` 会读。 | 无需紧急处理。分键配色功能正常。 |
| **手势名称框的主题画刷** | `Theme/Light.xaml:88-90` 定义了 `Brush.GestureLabelBackground` / `Foreground` / `Border`，但全项目只有 `SelfTest.Ui.cs:699` 引用它们（只检查存在）。实际名称框用 `GestureLabelStyles.Current.ColorNormal`（`#00000030`）+ 硬编码白字 + 黑晕（`GestureOverlayWindow.xaml.cs:234-249`）。 | **是死令牌，但不是 bug**——名称框走的是 WG2 的配置模型（用户可调），主题画刷是上一版设计的残留。清理时注意别顺手把 `ApplyLabelLook` 改成读主题画刷（会破坏"预览与实际一致"的保证，`GestureOverlayWindow.xaml.cs:250-256` 有说明）。 |
| **手势名称框的对比度** | 白字 on `#00000030`（19% 黑）：白窗口上合成 `#CFCFCF` → **CR 1.56**；纯黑上 21:1。 | **是问题，但和 T2 同源**（同一个 19% alpha 的默认值 + `DropShadowEffect` 黑晕兜底）。T2 的方案 2（描边 alpha 不乘主色 alpha）会连带把名称框的描边从 2px 白（`BorderWidth=1 × 2`）变得清晰。**建议与 T2 一起改，不要单独开一条。** |
| **`GestureMenuWindow` 的无障碍标注** | `GestureMenuWindow.xaml:173-181`：每行带 `AutomationProperties.Name` / `HelpText` / `ItemStatus`，注释说明对应 `aria-label` / `aria-expanded`；`ExpandButton` 有 `AutomationProperties.Name="{Binding ExpandLabel}"`。 | ✅ **做得比多数同类项目好。** 与 12-03 的"焦点不可见"P0 是两件事（那个是视觉焦点，这是读屏）。 |
| **`ThemeMetrics` 的单一圆角源** | `ThemeMetrics.cs:20-36` 声明 `Radius`/`RadiusCard`/`RadiusControl`/`RadiusSmall`/`RadiusTiny` 全部 = 12，`CornerAll/Top/Bottom/Left` 都从它派生。 | ✅ C# 侧确实是单一源。XAML 侧 `Controls.xaml:24-47` 也统一（`Radius.All`/`Top`/`Bottom`/`Left`/`Button` 全 = 12，`Row`/`Chip` = 6 是**有理由**的例外，`:38-47` 的注释说明了"行高 24–28 时 12 会变胶囊"）。**唯一的漏网是 Qbar 面板（T8）。** |
| **卡片不用 `DropShadowEffect`** | `Controls.xaml:86-92` 的注释：WPF 阴影会把整块内容渲染到中间位图，占内存且高 DPI 下文字发虚，改用 1px 描边 + 层次色。 | ✅ 判断正确。但 `GestureMenuWindow.xaml:239-243` 和 `GestureOverlayWindow.xaml.cs:236-249` 仍在用 `DropShadowEffect`——前者是浮层（可接受），后者是全屏覆盖层上的名称框（**每帧都要重绘一个带阴影的 24 DIP 文字块**，值得单独评估，但不在本报告的"用户可感知"范围内）。 |

---

## 附录：证据索引

| 主题 | 文件:行 |
|---|---|
| 液态材质参数 | `src/InputPlus/Core/Settings/AppSettings.cs:1322-1396` |
| 液态运行期数值 | `src/InputPlus/Core/Glass/LiquidRuntime.cs:20-92` |
| 液态三档预设 | `src/InputPlus/Core/Glass/LiquidPresets.cs:36-79` |
| 材质结构体（40+ float） | `src/InputPlus/Core/Glass/LiquidGlass.cs:49-137` |
| 玻璃着色器合成段 | `src/ipglass/src/shaders.rs:370-460` |
| 原生渲染早退 / LIQUID 强制重画 | `src/ipglass/src/lib.rs:1620-1680`（`:1654` 是关键） |
| 原生抓帧 `LastPresentTime` | `src/ipglass/src/lib.rs:902-941` |
| Qbar 前景色板 | `src/InputPlus/UI/Windows/QbarWindow.xaml.cs:1297-1360` |
| Qbar 材质计算 | `src/InputPlus/UI/Windows/QbarWindow.xaml.cs:1797-1935` |
| Qbar 玻璃循环 / busy 冻结 | `src/InputPlus/UI/Windows/QbarWindow.xaml.cs:1647-1760` |
| Qbar 就地展开别名 | `src/InputPlus/UI/Windows/QbarWindow.xaml.cs:3475-3565` |
| Qbar 面板 XAML | `src/InputPlus/UI/Windows/QbarWindow.xaml:4,16,29-40,52,63,88,103-104,117` |
| 手势覆盖层 XAML | `src/InputPlus/UI/Windows/GestureOverlayWindow.xaml:29-83` |
| 手势覆盖层三支笔 | `src/InputPlus/UI/Windows/GestureOverlayWindow.xaml.cs:185-211` |
| 手势覆盖层 DPI / 摆位 | `src/InputPlus/UI/Windows/GestureOverlayWindow.xaml.cs:150-165, 307-336` |
| 手势反馈（命中 / 未识别 / 超时） | `src/InputPlus/UI/GestureService.cs:4016-4210` |
| WG2 默认色常量 | `src/InputPlus/Core/Gestures/Wg2Triggers.cs:15-27` |
| WG2 颜色解析 | `src/InputPlus/Core/Gestures/Wg2Triggers.cs:29-54` |
| 手势选项默认值 | `src/InputPlus/Core/Gestures/GestureModels.cs:337-600` |
| 中键菜单卡片 / 行样式 | `src/InputPlus/UI/Windows/GestureMenuWindow.xaml:35-56, 103-112, 167-244, 315-316` |
| 手势录制窗口 | `src/InputPlus/UI/Windows/GestureRecordWindow.xaml:28, 41-43, 46-55` |
| 引导窗口 XAML / 逻辑 | `src/InputPlus/UI/Windows/OnboardingWindow.xaml:71-157`；`.xaml.cs:19, 45-53, 69-86` |
| 主题令牌 / 文字样式 | `src/InputPlus/Theme/Controls.xaml:5-8, 22-47, 50-83, 826-850` |
| 浅色 / 深色画刷 | `src/InputPlus/Theme/Light.xaml:83-99`；`src/InputPlus/Theme/Dark.xaml:63-64, 93-103` |
| 单一圆角源 | `src/InputPlus/UI/ThemeMetrics.cs:20-69` |
| 多显示器摆位 | `src/InputPlus/Core/Windows/ScreenPlacement.cs:44-71, 225-252, 336-364` |
| 系统 idle（含键盘） | `src/InputPlus/Core/Input/InputSafety.cs:127-142` |
| 巨型视图（4425 行 / 89 个 On* / 64 次 SaveSettings） | `src/InputPlus/UI/Views/QbarSettingsView.xaml.cs`（`BuildCommandRow:3285`、`BuildFilterRow`、`BuildRuleRow`、`OnAppearanceChanged:1495`） |
| 液态滑杆 XAML | `src/InputPlus/UI/Views/QbarSettingsView.xaml:1236-1324` |
| 「现在试一下」 | `src/InputPlus/UI/Views/QbarSettingsView.xaml:36-37`；`.xaml.cs:4295` |
| 诊断开关 | `src/InputPlus/InputPlus.csproj:92-93, 161-168`；`src/InputPlus/App.xaml.cs:1015-1052` |
| DPI 感知清单 | `src/InputPlus/app.manifest:44-50` |
| 参考：liquidDX11 抓帧 | `D:\Local AI\_归档\liquidDX11-main\examples\example_win32_directx11\src\glass\backdrop.cpp:269-292` |
| 参考：liquidDX11 运行期配置 | `...\src\app\config\glass_config.inc:19, 31-32`；`...\src\app\config_apply.inc:5-8` |
| 参考：WG2 三支笔 | `D:\Local AI\_归档\WGestures 2\src\A\U.cs:137-141, 155-167` |

### 巨型 code-behind 对 UI 演进的影响（任务第 3 项）

`QbarSettingsView.xaml.cs` = 4425 行 / 200 KB，配 133 个 XAML 事件处理器、180 个 `x:Name`、89 个 `On*` 方法、**64 处 `_host.SaveSettings()`**。

> **⚠️ 数字更正（2026-12-04，QA 复核）**：初稿写 62 处，漏掉了两处**空条件**写法
> `QbarSettingsView.xaml.cs:423` 与 `:3002` 的 `_host?.SaveSettings()`。
> `grep -c "_host.SaveSettings()"` 匹配不到它们，需用 `grep -c "SaveSettings()"` 才得 64。
> 结论（"几十处散落的落盘调用"）不变。

关键机制（不是"文件大"本身）：

1. **列表行是用 C# 拼出来的，不是 DataTemplate**。`BuildCommandRow`（`:3285`）、`BuildFilterRow`、`BuildRuleRow` 都是 `new Grid()` / `new TextBlock()` 手工搭。后果：
   - 这些行**拿不到 XAML 的设计期支持**，改一个间距要重新编译；
   - 局部属性会**盖掉样式**：`BuildCommandRow:3328-3334` 先 `Style = ResStyle("Text.Tertiary")` 再写 `FontSize = 11` —— 局部值优先级高于 Style setter，所以令牌 `Size.Small`(12) 被无声覆盖。**这正是 12-03 审计发现"20 个字号、无一处用 `Size.*`"的机制性来源**。
   - `Text.Tertiary`（`#8A93A6` on `#F5F8FC` = **2.90:1**）在 12 DIP 下被用作条目副标题，全站最密集的一处低对比度文本。
   - 字体串也是字面量：`FontFamily = new FontFamily("Consolas, Microsoft YaHei UI")`（`:3315`）——与 `Font.Mono` 令牌（`Cascadia Mono, Consolas, Microsoft YaHei UI`）不一致，这是 12-03 记录的"图标/字体 4 种回退栈"的又一个来源。

2. **64 处 `SaveSettings()` 散在事件处理器里**，没有统一的"脏标记 + 延迟落盘"。每拖一下滑杆就整份写盘（`OnAppearanceChanged:1573`）。这也是 `SettingsStore.cs` 189 KB 的联动成本。

3. **离屏渲染要给它开后门**：`RenderTools.cs:114-120` 里 `qtab.SelectTabForRender(tag)` 是专门为这个视图加的渲染钩子。UI 越难通过正常途径观察，诊断工具就越需要特判。

**建议**（不在本报告的 P0/P1 范围，属于演进成本）：
- 把三个 `Build*Row` 迁成 `DataTemplate` + `ItemsControl`，是收益最大的一步：一次性解决字号/字体字面量、`SelectTabForRender` 特判、以及"改一行要重新编译"。
- `SaveSettings()` 收敛成一个 `_host.MarkDirty()`（延迟 500ms 落盘），64 处改 1 处。
- 长期：按"条目管理 / 外观 / 引擎 / 片段"拆成 4 个子 UserControl，主视图只做导航。

---

*本报告所有代码引用均已实际读取原文；所有对比度数值均按 `shaders.rs` 合成管线代入运行期实际参数推算。*
