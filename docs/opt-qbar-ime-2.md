# Qbar 就地展开：判据源换成物理键（实测收敛版规格）

> 状态：**施工规格**，不是分析报告。2026-12-13 重写：根因已由独立 WPF 探针在用户本机实测拿到，
> 本文删掉了上一版的「六种候选机制 + 待跑实验」，直接进方案。
>
> 行号锚点：`HEAD = ad61d34`（v1.9.5）。工作区里 `QbarWindow.xaml.cs` 有 engineer 未提交的
> 日志改动（+155 行）、`SnippetInlineExpand.cs` 也有改动，所以**一切行号以符号名定位为主、
> 行号为辅**；本文给的区间都在 HEAD 上核对过。
>
> 不要做的三件事：
> 1. 不要再设计任何"时序判据"（时间窗 / 事件先后 / 宽度启发）。它们作废了，见 ⑤。
> 2. 不要把旧路径留成"双保险"。留着只会让下一次排查更难 —— 这一条是用户方明确要求。
> 3. 不要用沙箱模拟当验收证据（本机没有 TSF 中文输入法可复现）。验收见 ⑥。

---

## ① 现象、两条路径的判据源差异、实测证据

### 1.1 用户报的现象

> 「qbar 弹窗上使用别名功能，只能通过切换成为英文然后来输入，如果是通过正常的中文输入法来输入
> 别名输入不了。但是在其他的文本框却能够这样。这说明有不一致的问题。」

配置现场：前缀 `;`、空格展开开、14 条别名、`;ipdv` 用过 89 次。

### 1.2 探针实测（`D:\tmp\imeprobe`，Win11 28000 / 微软拼音 ChsIME，真实 VK 注入）

用户敲 `；ipdv` 再按空格。原始日志（节选，两条提交是分开的）：

```
[PreviewKeyDown] key=ImeProcessed(155) imeKey=Oem1(140) composing=False
[TextInputUpdate] compLen=1 comp=[U+FF1B]
[TextChanged]    len=1 composing=True  tail=[U+FF1B]
[TextInput]      text=[U+FF1B]                      ← 第一次提交：全角分号
[TextChanged]    len=1 composing=False

[PreviewKeyDown] key=ImeProcessed(155) imeKey=I(52)   composing=False
[PreviewKeyDown] key=ImeProcessed(155) imeKey=P(59)   composing=False
[PreviewKeyDown] key=ImeProcessed(155) imeKey=D(47)   composing=False
[PreviewKeyDown] key=ImeProcessed(155) imeKey=V(65)   composing=False
[PreviewKeyDown] key=ImeProcessed(155) imeKey=Space(18) composing=True
[TextInputUpdate] compLen=4 comp=[U+0049 U+0050 U+5730 U+5740]   ← I P 地 址
[TextChanged]    len=5 composing=False tail=[U+FF1B U+0049 U+0050 U+5730 U+5740]
```

`U+5730 U+5740` = **地址**。也就是说：**用户敲 `；ipdv`，屏幕上落的是 `；IP地址`（5 个字符）。**

### 1.3 两条路的判据源，以及为什么它们必然给出不同答案

| | 引擎链（记事本里能成） | Qbar 就地展开（失败） |
|---|---|---|
| 判据输入 | `SnippetBuffer`：**物理键**折叠出的字符 | `Input.Text`：**屏幕上的最终文本** |
| 判定函数 | `SnippetMatcher.MatchSpan` | 同一个 `MatchSpan` |
| 送入的字符串 | `;ipdv` | `；IP地址` |
| `Fold` + `LowerAscii` 之后 | `;ipdv` | `;ip地址` |
| 是否以触发词结尾 | **是** | **否**（第 3 个字符起就分叉了） |
| 结果 | 展开 | `NoMatch`，一声不响 |

`SnippetMatcher.Fold(char)` 的语义是**一对一字符替换**（手写表 + NFKC，只收单字符结果），
它能把 `；`→`;`、把大小写抹平，**但它永远不删字符、也不认识"5 个键 = 5 个汉字"这种改写**。
所以「输入法把 `ipdv` 提交成 `IP地址`」这件事：

- 在**物理键**路径上不存在（键就是 `i p d v`）；
- 在**文本**路径上是致命的（`;ipdv` 对 `;ip地址`）。

**这就是"不一致"的全部结构性解释**。不是时序问题，不是"空格有没有落进控件"的问题，
是**判据的输入源根本不同**。前两轮（v1.9.4 / v1.9.5）都在给"文本判据"补时序证据，
补得再准也改变不了它拿来比较的那个字符串是错的。

### 1.4 一次现场日志就能对上的另一处铁证

v1.9.5 的 `CHANGELOG` 自己引的真机日志：

```
[Qbar提交] 组字结束 组字串长度=0 送出长度=4 在组字=True 有内容过=True 输入法键=True 跨时=375ms 算提交=1
```

`有内容过=True`（证据①成立）、`送出长度=4`（= `IP地址` 四个字，证据②成立）、`算提交=1`
（`realCommit` 早就是 true、补判**确实跑了**）。而同一段 CHANGELOG 的结论却写"①②同时落空"。
**它的病不在判据强度，在判据之后拿错了字符串** —— 补判跑起来以后，交给匹配器的是
`；IP地址`，当然 `NoMatch`。

---

## ② Qbar 路径静默失败点清单（为什么"一声不响"）

`SnippetInlineExpand.TryApply` 的每一个 `null` 出口在用户眼里长得一模一样：**什么都没发生**。
下表是 HEAD 上全部会吞掉这次展开的位置（行号 / 条件 / 用户看到什么 / 现在的日志能不能分开）。

| # | 位置（HEAD） | 条件 | 用户看到 | `CLP_QBTEXT` 能分开吗 |
|---|---|---|---|---|
| 1 | `QbarWindow.xaml.cs:4536` | `_chip != null` | 无反应 | 胶囊=1 |
| 2 | `:4540` | `Input.IsReadOnly` | 无反应 | 只读=1 |
| 3 | `:4546` | `text.Length == 0` | 无反应 | 文本长度=0 |
| 4 | `:4410` | 两个 `*Fresh` 都为 false ⇒ `separatorPending=false` 且尾部无分隔符 | 无反应 | 待分隔符=0 |
| 5 | `:4386` | `_imeComposing` 停在 true（组字没结束/上一局残留） | 无反应 | 组字=1（**会和正常组字混在一起**） |
| 6 | `SnippetInlineExpand.cs:196` | 尾部不是分隔符且没在等分隔符 | 无反应 | 原因=`NoSeparator` |
| 7 | `:219` | `ExpandOnSpace == false` | 无反应 | 原因=`ExpandOnSpaceOff` |
| 8 | `:225` | 一条片段都没配 / 配置 null | 无反应 | 原因=`NoSnippets` |
| 9 | `:236` | 前缀表过滤后没有候选 | 无反应 | 原因=`PrefixFilteredOut` |
| 10 | `:255` | `MatchSpan` 未命中（词边界/长度/停用/后缀不符） | 无反应 | 原因=`NoMatch` |
| 11 | `:268` | `ConsumedLength` 不合口径 | 无反应 | 原因=`BadConsumed` |
| 12 | `:291` | 展开结果与原文逐字相同 | 无反应 | 原因=`SameText` |
| 13 | `:3925 / :3936` | `_imeKeySeenAtMs` / `_snippetImeCommitAtMs` 被清 0 | 无反应 | 输入法键=0 / 提交窗=0 |
| 14 | `:3967 / :3980` | `_snippetSeparatorViaIme=true` 但 `_imeComposing` 仍为 true ⇒ 不拦空格、不展开 | 无反应 | 组字=1 |
| 15 | `:4788 / :4807` | 补判：待办为 0 / 已被别处消费 | 无反应 | 待补判=0 |
| 16 | `:4811` | 补判：又在组字了 | 无反应 | 组字=1 |
| 17 | `:4822` | 补判：刚按过 Esc（判成"取消了组字"） | 无反应 | 无字段 |
| 18 | `:4828` | 补判：超 600ms 窗 | 无反应 | 无字段 |

**第 19 格（不在代码里，在输入里）**：`Input.Text` 里根本没有触发词 —— 触发词被输入法改写成了
`IP地址`。这一格今天**任何日志都看不出来**，因为所有日志打的都是"输入/为什么没中"，
而真正的原因是**输入本身就不该被当成判据**。这一格就是本次的根因。

> 结论：④–⑱ 全部是"在错误的判据源上做加法"。它们越准，越会把人的注意力从第 19 格引开。

---

## ③ 三个 WPF/TSF 事实问题：实测答案（含对一处机制归属的更正）

### Q1：组字期间 WPF 会不会把**冒泡级** `KeyDown` 派发给 TextBox？

**实测：不派发。整份日志 `[PreviewKeyDown]` 6 条、`[KeyDown]` 0 条。**

⚠ 但由此推出的"`QbarWindow.OnInputKeyDown` 在中文输入法下一次都不会执行"**不成立**：
`src/InputPlus/UI/Windows/QbarWindow.xaml:46` 挂的是

```xml
<TextBox Name="Input" … TextChanged="OnInputChanged" PreviewKeyDown="OnInputKeyDown" />
```

即 `OnInputKeyDown`（`:3887`）接的是**隧道级 `PreviewKeyDown`**，它**每颗键都会执行**，
`e.Key = Key.ImeProcessed`、`e.ImeProcessedKey` 是真的键。

这个区别直接改变了 v1.9.5 失效的机械解释（结论不变，机制要改，否则会把一条假结论写进下次施工）：

| | 上一版（team-lead 消息里的说法） | 实际（代码 + 日志） |
|---|---|---|
| 证据③ `_imeKeySeenAtMs` | 永不可能被赋值 | `:3925` **被赋值了**（每颗键都跑） |
| 分隔符证据 `_snippetSeparatorAtMs` | 永不可能被赋值 | `:3966` **被赋值了**，且 `:3967` 记成 `ViaIme=true` ⇒ 2500ms 窗 |
| `realCommit` | 一直 false，补判没跑 | **true，补判确实跑了**（CHANGELOG 的 `算提交=1`） |
| 失效真因 | 判据强度不够 | **判据源不对**：补判拿 `；IP地址` 去比 `;ipdv` |

全仓**没有任何片段判定依赖冒泡级 `KeyDown`**。`QbarWindow` 的两处绑定都是隧道级，且第二处是
编译生成物（`obj/…/QbarWindow.g.cs:374`，由 `QbarWindow.xaml:46` 的 `PreviewKeyDown=` 生成）：

```
QbarWindow.g.cs:374   this.Input.PreviewKeyDown += new KeyEventHandler(this.OnInputKeyDown);
QbarWindow.xaml.cs:1005   PreviewKeyDown += OnWindowKeyDown;
```

所以"冒泡级不派发"这个事实对我们的方案**没有约束**。

### Q2：`KeyEventArgs.ImeProcessedKey` 在真实 TSF 输入法下有没有值？

**实测：有，且全对** —— `Oem1(140) / I(52) / P(59) / D(47) / V(65) / Space(18)`。

推论两条：

1. `QbarWindow.IsSeparatorKey`（`:4444`，同时看 `e.Key == Space` 和 `e.ImeProcessedKey == Space`）
   **本身是对的**，它当天也确实命中了空格分支。所以"`IsSeparatorKey` 在中文输入法下恒 false"
   这条假设是**错的**，不要写进任何文档。
2. 但它的**位置**决定了一件事：它在 `PreviewKeyDown` 里跑，所以它拿得到键 ——
   这恰好证明**键流在 qbar 里是可用的**，我们不需要为了拿键去引 Raw Input（见 ④5.7）。

另一条历史旁证（`CHANGELOG-archive.md:505`，v1.7.96 真机）：

```
22:37:07.132 [Qbar按键] 空格 key=ImeProcessed(155) ime=Space(18) 组字=True 文本=[；ipdv]
```

这行就是在 `IsSeparatorKey` 分支体内打的 ⇒ 该机器上 `ImeProcessedKey` 一直可用。

### Q3：IME 提交时 `TextComposition.Text` / `CompositionText` 是否为空？

**实测：都不空。**

- `CompositionText = [U+0049 U+0050 U+5730 U+5740]`（`IP地址` 4 字），`OnCompositionEnd` 里的
  `hadComposition = true`；
- `TextComposition.Text` 非空（v1.9.5 真机日志的 `送出长度=4` 就是它的 `Length`）；
- 组字期间组字串**不进 TextBox**：`;` 这一格 TextBox 里只有 `；`（len=1），提交后才变 5。

⇒ v1.9.5 注释里"①②同时落空"是**被自己的日志否掉的假设**。

### 三条事实合并成一句设计约束

> **键在 `PreviewKeyDown` 里一定拿得到（含 `ImeProcessedKey`），文本只在提交之后才有。
> 所以：判据用键，落盘用文本，两者都不能单挑。**

---

## ④ 规格：qbar 自持物理键缓冲 + 逐键文本长度快照

### 4.1 总原则

1. **判据源换成物理键。** qbar 自持一个 `QbarKeyTrace`（键字符 + 每键按下那一刻的
   `Input.Text.Length`），匹配仍走**同一个** `SnippetMatcher.MatchSpan` ——
   前缀、全角折叠、大小写不敏感、最长优先、词边界、`AllowedIn` 全部逐字继承，一个字都不另写。
2. **"删几个字符"由屏幕自己回答。** 命中 k 个键后，替换起点 = 缓冲里**倒数第 k 个键**那条
   文本长度快照，终点 = 落盘那一刻的 `Input.Text.Length`。**不用 `Trigger.Length`，
   也不用 `Fold(trigger).Length`，不用任何"按键数 ↔ 字符数"的换算。**
3. **落盘只认真实测出来的位置与跨度，不认"内容相等"。** 起点 = 触发词第一个键按下那一刻的
   屏幕长度，终点 = 现在；中间那一段是什么字**不解释、不校验**（解释它就会把这次要修的 case
   判死，见 4.5 的修订说明）。前置条件只有四个：光标在末尾、屏幕没变短、起点之前没被动过、
   第一个键按下时没在组字。
4. 判据与手术全部放在**纯函数**里（无 UI、无 IO、无静态状态），`--selftest` 逐格钉住。
5. 旧的时间窗判据**整体删除，不保留双保险**（清单见 ⑤）。

### 4.2 为什么不能沿用上一版的 `ObservedTailLength`

上一版我写的是 `onScreen = ObservedTailLength(Fold(text), Fold(trigger))`，然后
`target = text[..^(onScreen)] + 正文`。**team-lead 的批评是对的，我撤回**。它有两个洞：

- 它假定了"屏幕尾部折叠后一定是触发词的后缀"。真机上 `；IP地址` 折叠是 `;IP地址`，
  不是 `;ipdv` 的后缀 ⇒ `ObservedTailLength` 返回 **0** ⇒ `start = text.Length` ⇒
  **一个字符都不删，正文直接追加** ⇒ 屏幕变成 `；IP地址` + 正文。**静默产出垃圾**，
  而且比"不展开"更糟（用户还得手工收拾）。
- 它回答不了"键数 ≠ 字符数"。`nihao` 5 键 → `你好` 2 字：即使匹配成立，
  `Fold(trigger).Length` 给 5，屏幕上只有 2 个字 —— 多删 3 个字进用户正文。

**逐键快照把这两件事一起解决**：起点是"第一个键按下时屏幕的位置"，是**测出来的**，不是**算出来的**。
它天然覆盖任意 键数↔字符数 比例、覆盖分段提交、覆盖"退格了但屏幕没变"。

### 4.3 新模块 API（行级签名）

```csharp
// src/InputPlus/Core/Qbar/QbarKeyTrace.cs —— 纯数据，容量 = SnippetMatcher.MaxBuffer(64)
public sealed class QbarKeyTrace
{
    /// 按下过的一颗"产字符的键"。三条记录严格同长（Push 一起进、PopBack 一起出）。
    public void Push(char foldedChar, int textLengthBeforeKey, bool composingAtKey);

    /// 退格：只弹最后一颗（屏幕上是否真的少了一个字由下一次 Push 的快照自然纠正）。
    public void PopBack();

    /// token 边界 / 展开之后 / 换一局。**这是"引擎每次展开后 Reset()"的等价物。**
    public void Clear();

    public int Count { get; }
    public int Generation { get; }                        // 每次 Push/PopBack/Clear +1

    /// 交给 MatchSpan 的字符串（与 Push 的字符同长，未折叠；MatchSpan 自己会折）。
    public string Text();

    /// 倒数第 k 颗键按下**之前**，控件里有几个字符。k 从 1 数（1 = 最后一颗）。
    public int LengthBeforeFromEnd(int k);

    /// 倒数第 k 颗键按下时，输入法是否在组字。
    public bool ComposingAtFromEnd(int k);
}
```

```csharp
// src/InputPlus/Core/Qbar/QbarPhysicalExpand.cs —— 两个纯函数 + 三个小类型
public enum PhysicalExpandReason
{ Ok, NoKeys, EmptyText, NoSnippets, PrefixFilteredOut, ExpandOnSpaceOff,
  NoMatch, CaretNotAtEnd, ComposingAtFirstKey, BadSnapshot, WordBoundaryInText }

public readonly record struct PhysicalPlan(
    Snippet Snippet, string Trigger, string Payload,
    int KeyCount,        // = MatchSpan 的 ConsumedLength = 折叠后触发词长度 = 吃掉了几颗键
    int StartLen,        // 屏幕上替换起点（倒数第 KeyCount 颗键那条快照）
    int PreLen,          // 按空格那一刻的 Input.Text.Length
    string Prefix,       // text[..StartLen]，落盘时用它证明"起点之前没被动过"
    int TraceGeneration);

public readonly record struct PhysicalPlanAttempt(PhysicalPlan? Plan, PhysicalExpandReason Reason);

public static class QbarPhysicalExpand
{
    public static PhysicalPlanAttempt Plan(
        QbarKeyTrace trace, string? text, int caretIndex,
        IEnumerable<Snippet>? snippets, HotstringOptions? opt);

    /// composing = 调用那一刻 `_imeComposing` 的值（**状态**，不是"这一次 End 算不算提交"的推断）。
    /// 组字还在进行 ⇒ 一定 Waiting：屏幕上的字还没到齐，先别动。
    public static PhysicalCommit Commit(
        PhysicalPlan plan, string? text, int caretIndex, bool composing, bool keepSpace);
}

public enum PhysicalCommitOutcome { Ok, Waiting, Rejected }
public enum PhysicalCommitReason
{ None, NotYet, Composing, NothingOnScreen, TextShrank, PrefixChanged,
  CaretNotAtEnd, SpanTooLong, SameText }

public readonly record struct PhysicalCommit(
    PhysicalCommitOutcome Outcome, string? Target, PhysicalCommitReason Reason);
```

### 4.4 `Plan`：空格按下的那一刻（**只判定，绝不改文本**）

```
Plan(trace, text, caretIndex, snippets, opt):
  1  text 为空                → EmptyText
  2  trace.Count == 0         → NoKeys
  3  opt == null              → 用 new HotstringOptions()
  4  !opt.ExpandOnSpace       → ExpandOnSpaceOff          （与引擎 ⑤ 分支的入口条件逐字一致）
  5  caretIndex != text.Length→ CaretNotAtEnd             （光标不在末尾，替换区间没有意义）
  6  候选 = snippets 按 opt.EffectivePrefixes 过滤（与引擎 ② 一致）
     - snippets == null       → NoSnippets
     - 候选为空               → PrefixFilteredOut
  7  hit = SnippetMatcher.MatchSpan(候选, trace.Text(), process: null)
     - null                   → NoMatch
       ∈ MatchSpan 内部：fold(buffer) 与 fold(trigger) 比后缀、IsWordChar(folded[start-1]) 词边界、
         最长优先 / 等长取大小写一致 / 仍并列取配置顺序 —— 一行都不另写
  8  k = hit.ConsumedLength                     // = Fold(trigger).Length = 吃掉的键数
     若 k <= 0 或 k > trace.Count   → BadSnapshot
  9  startLen = trace.LengthBeforeFromEnd(k)
     若 startLen < 0 或 startLen > text.Length → BadSnapshot
 10  trace.ComposingAtFromEnd(k) == true → ComposingAtFirstKey
 11  词边界补充（见 4.6）：
       int start = Fold(trace.Text()).Length - Fold(hit.Snippet.Trigger).Length;  // = MatchSpan 内部的 start
       若 start == 0（触发词左边没有键痕迹 = 粘贴进来的文本）
          且 startLen > 0 且 IsWordChar(Fold(text[startLen - 1])) → WordBoundaryInText
 12  plan = { Snippet, Trigger, Payload = Snippet.Text ?? "",
               KeyCount = k, StartLen = startLen, PreLen = text.Length,
               Prefix = text[..startLen], TraceGeneration = trace.Generation }
     → Ok
```

### 4.5 `Commit`：文本真的变了之后落盘

> ⚠ **2026-12-13 修订（本规格最重要的一处）**：初版这里写的是"屏幕那一段折叠后必须等于触发词"。
> **那条是错的，且是致命的** —— `Fold("；IP地址")` = `;IP地址`，**不等于** `;ipdv`。
> 输入法把字母改写成汉字之后，屏幕字符与触发词**在折叠意义上也永远不可能相等**，这正是
> "文本判据不可能 work"的另一种写法。把它当安全门，等于把刚拆掉的假设换个位置装回去，
> 会把这次要修的 case 直接判死。
>
> **替换判据只能是位置与跨度，不能是内容相等。** 下面这一版是唯一有效的版本。

```
Commit(plan, text, caretIndex, composing, keepSpace):
  1  text == null                           → Waiting(NotYet)
  2  composing                              → Waiting(Composing)       // 组字还没结束：屏幕上的字没到齐
  3  caretIndex != text.Length               → Rejected(CaretNotAtEnd)
  4  text.Length < plan.StartLen             → Rejected(TextShrank)
  5  !text.StartsWith(plan.Prefix, Ordinal)  → Rejected(PrefixChanged)  // Prefix 是**存下来的原始字符串**
  6  span = text.Length - plan.StartLen
     span == 0                               → Waiting(NothingOnScreen) // 一个字都还没吐，等（不是拒绝）
     span > plan.KeyCount * 2 + 1            → Rejected(SpanTooLong)    // 只做减法的经验上限
  7  target = text[..StartLen] + plan.Payload + (keepSpace ? " " : "")
     target == text                          → Rejected(SameText)
     → Ok(target)

  ★ 第 6 步之后**不做任何对 `text[StartLen..]` 的内容校验**。
    那一段是谁写进去的、写成汉字还是拉丁字母、中间有没有多一个标点 —— 我们本来就不该知道，
    也不许去猜。唯一被保证的事情是：**删除的起点是"触发词第一个键按下那一刻"的屏幕位置
    （测出来的），终点是现在（测出来的）**，所以删除的范围一定落在"这几颗键吐出来的东西"上。
```

**为什么这一版是安全的（换了论证，请按这一版理解）**：

- 安全性不再来自"内容相等"，而来自**范围的来源**：`StartLen` 是触发词第一个键按下时的屏幕长度，
  `text.Length` 是现在。二者之间**只可能**是"这几颗键的产物"。我们不解释它、不校验它，
  只按测量的位置删掉它。
- **四道**位置类前置条件把范围锁死：`CaretNotAtEnd`（光标没被移走）、`TextShrank`（屏幕没变短）、
  `PrefixChanged`（起点之前没被动过）、`ComposingAtFirstKey`（第一个键按下时没有别的组字段在飞）。
  它们全部是"位置/状态"判据，没有一条看删除段的内容。
- **第 2 步的 `composing` 是状态查询，不是"这次 End 算不算真提交"的推断。** 它问的是
  "输入法此刻还在组字吗"，答案由 WPF 自己给（`OnCompositionStart/Update/End` 维护的那个 bool，
  `OnInputChanged` 早就靠它挡查询了）。用一个纯状态挡住"提交到一半"那一格 ——
  否则某个分段提交的 IME 会让我们在 `；I` 上就展开，尾巴上再落 `P地址`（见 ⑦ #8）。
  **它不设任何时间窗，也不组合任何证据**，与作废的 `IsRealImeCommit` 不是一回事。
- `span == 0` 是**等**不是拒绝：中文输入法下完全可能整条触发词都还在组字串里、屏幕上一个字都没有，
  这时提交还没到。`Waiting` 从不改文本，所以"多等"没有任何代价。
- `span > KeyCount*2+1` 是**只做减法**的手工上限（一枚键最多吐两个字符的经验值 × 2，再留 1 位余量）。
  它只可能拒绝、不可能放行；取宽了的最坏后果是"该拒绝时没拒绝"，那是 ⑦ #8 那一格的事，
  而不是本次要修的正常路径。

**`Waiting` 与 `Rejected` 的区别**：`Waiting` = "还没到齐/还不能判"，保留待办；`Rejected` =
"不可能成立了"，立刻丢弃待办。**两者都返回 `Target == null`，都不许改文本。**

> 🔒 **硬规则（team-lead 2026-12-13 定稿，防"补判复活"）**：
> **`composing == true` 时，唯一允许的结论是 `Waiting` —— 永远不许是 `Rejected`，更不许是 `Ok`。**
> 组字中意味着"事实还没定"，不是"失败"。谁把这一格改成 `Rejected`，`⑥6.1` 的 #5 与
> 现场序列用例会一起变红；谁把这一格绕过去（不传 `composing`），#5 与 #6 的差别就消失了，
> 而 ⑦ #8 那条垃圾输出会重新变得可复现。

### 4.6 词边界：键流里怎么做等价实现

team-lead 问的这一点，答案是**不需要额外实现**：

- 引擎那边 `MatchSpan` 判的是 `IsWordChar(folded[start - 1])`，`start = folded.Length - ft.Length`，
  也就是"**触发词左边紧挨着的那颗物理键**折叠出来是不是字母/数字"。
- 新方案把 `trace.Text()` 交给同一个 `MatchSpan`，`trace` 里装的就是**物理键**。
  ⇒ 词边界按构造与引擎**逐字等价**，连"触发词前面是拼音"这种已知分歧也一致
  （那是引擎的行为，我们保持同一套规则，不做第二套）。
- 只有一格 `MatchSpan` **结构上看不见**：触发词左边压根没有键（用户是**粘贴**进来的文本，
  或者刚 `Clear()` 过）。这时 `start == 0`，`MatchSpan` 不做词边界检查。补一行
  `WordBoundaryInText`（4.4 第 11 步）把它补上 —— 这不是第二道闸，是给
  `MatchSpan` 看不见的那一格**喂它缺的输入**（触发词左侧的屏幕字符）。
  代价 3 行，换来"`foo` 粘贴 + `;ipdv`"与记事本行为一致。

### 4.7 键流从哪来：`PreviewKeyDown` 够不够、要不要 Raw Input

**首选 `PreviewKeyDown`（`:3887`，隧道级），够用，探针已证**（6 条 PreviewKeyDown 全部到齐，
`ImeProcessedKey` 全对）。qbar 是焦点窗口的拥有者，隧道事件一定到。

**Raw Input 是备用源，不是首选**，而且只在一种情况下才动它：将来发现某个输入法连
`PreviewKeyDown` 都不派发（ImeProcessed 之外的可能性）。接入位置与约束（现在就写死，
免得下一个人随手改坏）：

| 项 | 规格 |
|---|---|
| 位置 | `AppHost.cs:261` `KeyCaptureSink.Push(vk, down);` 的**下一行** |
| 条件 | **无条件**（绝不许塞进 `if (!Engine.HookDelegatedToHost)` 里 —— 那个块只在"钩子没交给宿主"时跑，正是我们最需要的场景在外面） |
| 过滤 | `if (!physical) return;`（注入/远程键不算用户按键） |
| 归属 | 只在 `QbarWindow.IsVisible` 时转给 `_keyTrace`；面板不在前台就丢弃 |
| 重复计数 | **禁止**把 Raw Input 的键再 `Engine.FeedFromRaw(...)`（那是 `:305` 的活）。Raw 只喂 trace，绝不回灌引擎 |
| 切换成本 | `Plan`/`Commit` 与下游零改动（它们只看 trace，不看 trace 是谁喂的） |

### 4.8 与 team-lead 提的"逐键快照"方案的对照（采纳，并给反例）

他的原话：「每按一个键就并行记一条当时的 `Input.Text.Length`；命中 k 键后，起点 = 缓冲里
倒数第 k 个键那条快照值，终点 = 当前 `Input.Text.Length`」 —— **采纳，逐字实现**，
就是 4.3 的 `QbarKeyTrace.Push(char, textLengthBeforeKey, composing)` + `LengthBeforeFromEnd(k)`。

我原先把校验写成「`now` 以 snapshot **结尾**」。**那条是错的**，因为 payload 是**追加在快照之后**的：
正确形状是 `now.StartsWith(Prefix)`（`Prefix = text[..StartLen]`，**存下来的原始字符串**），
再加上 4.5 第 6 步的跨度判据（`span >= 1` 且 `span <= KeyCount*2+1`）。**不做内容相等校验。**

反例，说明为什么不能用 `Trigger.Length` 或 `Fold(trigger).Length` 当删除数：

| 触发词 | 按键数 | 屏幕上落的 | 按 `Trigger.Length` 删 | 按快照删 | 结果 |
|---|---|---|---|---|---|
| `;ipdv` | 5 | `；IP地址`（5 字） | 5 ✓（巧合） | 5 | ✓ |
| `;nihao`（假设存在） | 6 | `；你好`（3 字） | 6 ✗ 删进前面正文 | 3 | ✓ |
| `;ipdv` | 5 | `；`（组字串还没提交） | 5 ✗ 删进上一段正文 | 0（`StartLen` 就是快照值） | ✓ 等提交后删 5 |

第一行是"巧合"，第二行就是它一失效的地方。**"删几个字符"必须是测量值，不能是换算值。**

### 4.9 中间态：`PendingKeyExpand`（判据在空格、落盘在提交后）

这正是 `_snippetImePendingRecheckMs` 想干而没干成的事。新写法把"猜语义"换成"等事实"：

```csharp
// QbarWindow 字段
private readonly QbarKeyTrace _keyTrace = new();
private PhysicalPlan? _pendingKeyExpand;      // 非 null = "按了空格、判出要展开、等文本落定"
private long _pendingKeyExpandAtMs;           // 仅泄漏兜底 + 日志
internal const int PendingKeyExpandMaxWaitMs = 5000;
```

**空格分支（`:3941–3985` 整段替换）**：

```csharp
if (IsSeparatorKey(e) && Keyboard.Modifiers == ModifierKeys.None)
{
    PhysicalPlanAttempt a = QbarPhysicalExpand.Plan(
        _keyTrace, Input.Text, Input.CaretIndex,
        _host.Settings.Global.Snippets, _host.Settings.Hotstring);

    if (QbarTextDebugOn)
        CoreLog.Info($"[Qbar键] 空格 键数={_keyTrace.Count} 计划={a.Plan?.Trigger ?? "无"} 原因={a.Reason} " +
                     $"文本=[{CodePoints(Input.Text, 24)}]");

    bool handled = false;
    if (a.Plan is { } plan)
    {
        _pendingKeyExpand = plan;
        _pendingKeyExpandAtMs = Environment.TickCount64;
        /* handled 的取值**只看这一行有没有真的改文本**（TryCommitPendingKeyExpand 的返回值），
           绝不看"有没有命中"。详见下面的三格表。 */
        handled = TryCommitPendingKeyExpand();
    }

    _keyTrace.Clear();          // 空格 = token 硬边界（与引擎 ⑤ 分支的 Reset() 等价）
    if (handled) { e.Handled = true; return; }
}
```

**`e.Handled` 的三格（施工时最容易被写成"命中就 Handled"，所以单独钉一遍）**：

| 情形 | 文本改了吗 | `e.Handled` | 为什么 |
|---|---|---|---|
| 命中 + **正在组字** | 没改（`Commit` ⇒ `Waiting(NothingOnScreen)`，或 `Plan` ⇒ `ComposingAtFirstKey`） | **false** | 那颗空格是输入法的**提交键**。吞了它，用户的拼音就卡在半空（1.9.0 现场：面板里留下 `i'p'dv';'i'pd'v` 的残骸） |
| 命中 + 非组字（英文逐字） | **改了**（当场落盘） | **true** | 触发词已经在屏幕上，我们用自己的替换吃掉它；不吞的话屏幕上会多一个空格 |
| 未命中 / `Rejected` / `Waiting` | 没改 | **false** | 空格照常输入，用户打空格不受影响 |

> 一句话：**`e.Handled` 跟着"本轮是否真的改了文本"走，不跟着"是否命中"走。**
> 代码形状上就是 `if (handled) e.Handled = true;`，`handled` 的类型是
> `TryCommitPendingKeyExpand()` 的返回值（`Ok` 才有 true），不是 `a.Plan != null`。

**落盘（替换 `TryExpandSnippetInPlace`，`:4505–4632`）**：

```csharp
private bool TryCommitPendingKeyExpand()
{
    if (_pendingKeyExpand is not { } plan) return false;
    try
    {
        if (_chip != null || Input.IsReadOnly) { DropPendingKeyExpand("胶囊/只读"); return false; }

        PhysicalCommit r = QbarPhysicalExpand.Commit(
            plan, Input.Text, Input.CaretIndex,
            composing: _imeComposing, keepSpace: !SwallowSpaceEffective);

        if (r.Outcome == PhysicalCommitOutcome.Waiting) return false;   // 保留待办，等下一次文本变化
        if (r.Outcome == PhysicalCommitOutcome.Rejected) { DropPendingKeyExpand(r.Reason.ToString()); return false; }

        _suppressTextChanged = true;
        try { Input.Text = r.Target!; Input.CaretIndex = r.Target!.Length; }
        finally { _suppressTextChanged = false; }

        _host.Engine.NoteSnippetUsed(plan.Snippet);
        DropPendingKeyExpand(null);
        CoreLog.Info($"[Qbar] 片段展开：{plan.Trigger} → {plan.Payload.Length} 字" +
                     $"（物理键判据 键={plan.KeyCount} 起点={plan.StartLen} " +
                     $"跨度={Input.Text!.Length - plan.StartLen} 正文={plan.Payload.Length}）");
        ScheduleQuery(); ScheduleSuggestions();
        return true;
    }
    catch (Exception ex) { CoreLog.Swallow(ex, "Qbar 就地展开别名"); return false; }
}

private void DropPendingKeyExpand(string? why)
{
    if (_pendingKeyExpand != null && why != null && QbarTextDebugOn)
        CoreLog.Info($"[Qbar键] 放弃待展开（{plan.Trigger}）：{why}");
    _pendingKeyExpand = null;
    _pendingKeyExpandAtMs = 0;
}
```

**`OnInputChanged`（`:4380–4413` 改造）**：

```csharp
if (!_suppressTextChanged)
{
    if (_menuFile != null) CloseFileMenu();
    if (TryCommitPendingKeyExpand()) return;      // ← 必须在 _imeComposing 早退之前：
                                                  //    组字中也可能有"待办"要判（判完是 Waiting，不改文本）
    if (_imeComposing) { _pendingQueryAfterComposition = true; return; }
    ScheduleQuery(); ScheduleSuggestions();        // 原来那 23 行注释 + TryExpandSnippetInPlace 调用整段删除
}
```

**`OnCompositionEnd`（`:4674–4773`，100 行 ⇒ 6 行）**：

```csharp
private void OnCompositionEnd(object sender, TextCompositionEventArgs e)
{
    _imeComposing = false;                        // 先落状态，再试落盘
    TryCommitPendingKeyExpand();                  // 第二个尝试点（见下）
    if (_pendingQueryAfterComposition) { _pendingQueryAfterComposition = false; ScheduleQuery(); ScheduleSuggestions(); }
}
```

**为什么这里可以再试一次，且不算把"补判"装回来**：`TryCommitPendingKeyExpand` 是**幂等**的，
它只问"起点到现在的这段跨度多大、前置条件过不过"，**不问"这次 End 算不算真提交"**。
上一版补判的病根是它先花 100 行判"这是不是提交"，判错就全错；这里没有任何判断，
只是把同一个纯函数在"组字状态刚变"的那一刻再调一次。三次调用（空格键 / 每次 TextChanged /
组字结束）**共用同一个函数、同一个待办、同一份前置条件**，谁先满足谁落盘，落盘后待办立刻清空 ——
所以"正文贴两遍"在结构上不可能发生。

**待办的失效条件（只有事实，没有时间语义）**：

| 触发 | 动作 | 理由 |
|---|---|---|
| 任何新键按下（`FeedPhysicalKey` 第一行） | 丢弃 | 前提"用户刚按完分隔符、还没接着打字"已经破了 |
| 文本变短 / 前缀被改 / 光标离开末尾 | `Rejected` ⇒ 丢弃 | 屏幕已经不是我们计划要改的那段 |
| 尾部折叠后超过"触发词 + 1 个空格" | `Rejected` ⇒ 丢弃 | 结构上不可能再对齐 |
| Esc / 面板收起 / `Open()` / `OnClosed` | 丢弃 | 换局 |
| 组字结束（`OnCompositionEnd`） | **再试一次落盘**（不丢弃） | 状态变了，可能刚好到齐 |
| `PendingKeyExpandMaxWaitMs` (5000ms) | 丢弃 + 日志 | **仅泄漏兜底**，不参与语义 |

**它和"补判"有什么本质不同（team-lead 请我正面回答，我认为他的论证成立，但边界要说清）**：

| | 旧补判 | `PendingKeyExpand` |
|---|---|---|
| 等的是什么 | "这一次 `CompositionEnd` 算不算真提交"（**猜事件语义**，3 条证据 + 2 个时间窗 + 1 层 Esc 取消） | "文本变了没有"（**必然发生的事实**） |
| 失败方式 | 猜错 ⇒ 用错字符串判 ⇒ 静默不展开（这次）**或** 没按空格就展开（v1.9.1） | 等不到 ⇒ 不展开（= 今天的行为）；等到但折叠对不上 ⇒ 不展开 |
| 能不能改错用户正文 | 不能，但它会"在不该展开的时候展开" | 范围是**测**出来的（起点=触发词首键那一刻的屏幕长度），且被 4 个位置类前置条件锁住；写文本的入口只有一个 |
| 时间窗的角色 | 决定语义（600ms / 2000ms / 2500ms / 800ms 四个窗） | 只有 5s 的泄漏兜底，不参与任何判定 |

⇒ **论证成立**：它把失败模式从"改错文本 / 误触发"降级为"不展开"，而"不展开"就是用户今天
看到的东西（是一个可接受的、不会更糟的失败）。**要承认的边界**：它的正确性依赖
"输入法最终会把字符放进控件"这个前提；某个 IME 若永远不提交，就永远不展开 ——
但那时屏幕上也没有可展开的东西，所以这不是缺陷。

### 4.10 `FeedPhysicalKey`（`:3916–3940` 整段替换）

```csharp
private void FeedPhysicalKey(KeyEventArgs e)
{
    var mods = Keyboard.Modifiers;
    if ((mods & (ModifierKeys.Control | ModifierKeys.Alt)) != ModifierKeys.None) return;  // Ctrl+A / Alt+Tab 不产字符

    Key raw = e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key;
    switch (raw)
    {
        case Key.None: return;
        case Key.Space: return;                 // 空格由下面的空格分支处理（它会 Clear）
        case Key.Back: DropPendingKeyExpand("退格"); _keyTrace.PopBack(); return;
        case Key.Delete: DropPendingKeyExpand("前向删除"); _keyTrace.Clear(); return;   // 前向删除无法建模 ⇒ 不猜
        case Key.Left: case Key.Right:
        case Key.Up:   case Key.Down:
        case Key.Home: case Key.End: return;            // 只移光标：不清缓冲（引擎也不清）
        case Key.Escape: case Key.Tab: DropPendingKeyExpand("Esc/Tab"); _keyTrace.Clear(); return;
    }

    char? ch = HotkeyEngine.AsciiCharOf(KeyInterop.VirtualKeyFromKey(raw),
                                        (mods & ModifierKeys.Shift) != 0);
    if (ch == null) { _keyTrace.Clear(); return; }       // 认不出的键：见 ⑤ 的取舍说明

    DropPendingKeyExpand("新按键");                       // 见 4.9 失效表第一行
    _keyTrace.Push(ch.Value, Input.Text?.Length ?? 0, _imeComposing);
}
```

> ⚠ `DropPendingKeyExpand` 必须放在"这颗键**真的会改文本**"之后，不能无条件放在方法第一行：
> 输入法在提交组字时可能额外派发几颗不产字符的控制键（`Key.None` / `VK_PROCESSKEY`），
> 无条件丢弃会把"空格之后等提交"的那一次待办提前打掉 —— 症状是"中文输入法下时好时坏"，
> 正是本轮 bug 最讨厌的那种形状。

调用点：`OnInputKeyDown` 里**所有早退分支之前**（紧接着那堆 `//IL_…` 注释的第 3916 行位置）。
这一点是关键 —— 后面几十个分支里任何一个 `e.Handled = true` 都不能让它漏掉按键。

### 4.11 时序（新链路）

```mermaid
sequenceDiagram
  autonumber
  participant U as 用户/输入法
  participant TB as TextBox(Input)
  participant Q as QbarWindow
  participant T as QbarKeyTrace
  participant P as QbarPhysicalExpand

  U->>Q: PreviewKeyDown(';') ImeProcessed/Oem1
  Q->>T: Push(';', textLenBefore=0, composing=false)
  U->>Q: PreviewKeyDown('i','p','d','v') 全是 ImeProcessed
  Q->>T: Push('i',1,false) … Push('v',1,false)
  U->>Q: PreviewKeyDown(Space) ImeProcessed/Space
  Q->>P: Plan(trace, Input.Text="；", caret)
  P->>T: Text() 取键串 / LengthBeforeFromEnd(5)
  P-->>Q: Plan{StartLen=0, Prefix=""} (Ok)
  Q->>P: Commit(plan, "；") → Waiting（折出来的 ";" 只是触发词的前缀）
  Note over Q: 不拦空格、不改文本（_pendingKeyExpand 挂着）
  U->>TB: 输入法提交 → TextChanged("；IP地址")
  TB->>Q: OnInputChanged
  Q->>P: Commit(plan, "；IP地址")
  P-->>Q: Ok(Target=正文) 跨度 5 = 起点 0 到当前 5，前置条件全过
  Q->>TB: Input.Text = 正文（_suppressTextChanged 包住）
  Q->>T: Clear()
```

---

## ⑤ 行级改动清单 + 作废清单

### 5.1 新增文件

| 文件 | 内容 | 估计行数 |
|---|---|---|
| `src/InputPlus/Core/Qbar/QbarKeyTrace.cs` | 键缓冲 + 逐键文本长度快照 + 组字标记（4.3） | ~120 |
| `src/InputPlus/Core/Qbar/QbarPhysicalExpand.cs` | `Plan` / `Commit` / 三个类型 / 原因码（4.4、4.5） | ~260 |

### 5.2 删除文件（含一条**明确的行为删除**，不是"重构顺带"）

| 文件 | 行数 | 为什么删 |
|---|---|---|
| `src/InputPlus/Core/Qbar/SnippetInlineExpand.cs` | 326 | 它是**文本判据的唯一实现**，新方案整体取代它。留着就是双保险 + 死代码。`IsSeparator` / 前缀过滤 / `ExpandOnSpace` 这三段语义**搬进** `QbarPhysicalExpand`（4.4 第 4、6 步），不另写。 |

**但删它之前先回答一件事：那 326 行里除了"按文本匹配"，还有一条"粘贴/尾分隔符"路径**
（`text[^1]` 是空格就展开），键流方案**看不见粘贴**（Ctrl+V 不产生键缓冲）。取证结果：

| 取证项 | 结果 |
|---|---|
| 自检 / e2e 脚本覆盖"粘贴 `；ipdv ` 后展开" | **没有**。全部 e2e 只用 `--qbar --text=`（空或关键词）打开面板再用 `SendInput` 打字（`docs/fix-qbar-snippet-2026-12-03.md:19`、`docs/fix-qbar-snippet-host-scope-2026-12-11.md:23`）。唯一相关的只有 `SelfTest.QbarSnippet.cs:108` 的 `TryApply(";ipdv ", …)` —— 那是**文本路的单元测试**，不是用户在粘贴 |
| CHANGELOG 把它当特性写过 | **没有**。`grep 粘贴 | 别名 | 面板` 的命中全是"引擎展开后靠剪贴板粘贴正文"和"粘贴不经过片段判定"，与"面板里粘贴触发词能展开"无关 |
| 文档承诺过 | **没有**。`docs/fix-qbar-snippet-*.md` 里没有这一条 |

⇒ **team-lead 决定：删**（2026-12-13）。决定性的理由不是"没人测过"，而是下面这两条：

1. **它会把"两个写者"带回来。** 保留它就必须回答"尾部这个空格是谁放的" —— 也就是再引入一次
   "这次文本变化是从哪来的"推断（互斥条件 `_pendingKeyExpand == null && _keyTrace.Count == 0`
   本身就是这种推断）。这三轮拆掉的就是这类东西。
2. **删掉是向引擎对齐，不是功能倒退。** 用户的心智模型是"别名 = 打出来的"；记事本里粘贴
   `;ipdv ` 从来不展开。qbar 里能展开反倒是特例，而"同一个触发词在哪都一样"正是本次修复最值钱的副产品。

落地三件套（缺一不可）：

**① 规格里写明的行为删除（用户可感知）**

> **行为删除（用户可感知）**：改造后，在 Qbar 搜索框里**粘贴**一段以空格结尾的触发词
> （`；ipdv ` / `;ipdv `），或通过 `--qbar --text=";ipdv "` 预填，**不会再自动展开**；
> 必须重新用键盘敲一次（敲完按空格照常展开）。
>
> 差别只有这一种输入方式，且它是**向引擎对齐**：在记事本里粘贴 `;ipdv ` 也从来不会展开
> （引擎只认按键）。改造前 Qbar 比引擎"多展开一次"，属于两条路不一致的另一面。
>
> 不保留这条路径的理由：它是**又一份文本判据**。只要它留在仓库里，下一个人就会拿它当
> "文本路还有用"的证据，然后把这个 bug 再修一遍。

**② CHANGELOG 必须写一条，且写成"行为变更"不是"修复"**（下一版条目里独立一行）：

```markdown
### 行为变更
- **面板里粘贴不再展开别名**：Qbar 搜索框里粘贴以空格结尾的触发词（`；ipdv `）不再就地展开，
  需重新键入（键入照常按空格展开）。原因：面板改为按**按键**判定，与其它窗口一致；
  粘贴在其它窗口里本来也不会展开。
```

**③ 自检里那条用例的期望要反过来，且不许删**：`SelfTest.QbarSnippet.cs:108` 现在断言
`TryApply(";ipdv ", …)` 能展开 —— 改成断言**不展开**，并且把用例名改成能读出原因的样子：

```csharp
Check("粘贴带分隔符的触发词不再就地展开（2026-12-13 向引擎对齐，键流看不见粘贴）",
      /* 键流为空 + 文本尾部带分隔符 */ …);
```

> **不许直接删掉这条用例**：删掉等于下一次没人知道这是**有意**的行为变更，
> 而"某天有人发现它不 work 就顺手补回来"正是这类回归的唯一入口。

> ⚠ 合并顺序：engineer 正在这个文件里加 `原因码 + [Qbar流] 日志`（任务 #2）。
> **先合他的日志改动**（它独立、且正是 ②表格要的证据），再按本文重写 ——
> 重写时把 `LogInlineExpand` 的调用点接到 `PhysicalExpandReason` 上，
> **原因码名字保持不变**（`NoMatch` / `PrefixFilteredOut` / `ExpandOnSpaceOff` / `NoSnippets` / `SameText`），
> 这样已有的日志检索口径不失效。

### 5.3 `src/InputPlus/UI/Windows/QbarWindow.xaml.cs`（HEAD 行号）

| # | 位置 | 动作 |
|---|---|---|
| 1 | `:308–591`（284 行） | **删**：`_snippetSeparatorAtMs`、`_snippetSeparatorViaIme`、`_snippetImeCommitAtMs`、`SnippetImeCommitWindowMs`、`_imeHadComposition`、`_imeCompositionStartMs`、`_snippetImePendingRecheckMs`、`_imeRecheckQueued`、`_imeKeySeenAtMs`、`SnippetImeKeyWindowMs`、`ImeKeyEvidenceAfter`、`_imeCancelAtMs`、`IsImeCommitCancelled`、`ShouldTreatAsImeCommit`、`IsRealImeCommit`(×2)、`TimestampFresh`、`SnippetImeCommitFresh`、`SnippetSeparatorFresh` 及全部注释 |
| 2 | `:652` 附近 | **加** 4.9 的 3 个字段 + 1 个常量（放在 `_imeComposing` 旁边） |
| 3 | `Open()` `:3261–3287` | **换成** 5 行：`_keyTrace.Clear(); DropPendingKeyExpand(null); _imeComposing = false; _pendingQueryAfterComposition = false;` （`_imeApplied` 那几行保留） |
| 4 | `OnClosed` `:3557` / `HideQbar` `:3591` | 在 `ReleaseSnippetScope()` 之后各加 `_keyTrace.Clear(); DropPendingKeyExpand("关面板");` |
| 5 | `OnWindowKeyDown` `:3822–3836`（15 行） | **删**（Esc 记账） |
| 6 | `OnInputKeyDown` `:3916–3940`（25 行） | **换成** 一行 `FeedPhysicalKey(e);`，方法体见 4.10 |
| 7 | `OnInputKeyDown` `:3941–3985`（45 行） | **换成** 4.9 的空格分支 |
| 8 | `OnInputChanged` `:4391–4413`（23 行） | **删**，换成 4.9 的三行（`TryCommitPendingKeyExpand` 放在 `_imeComposing` 早退之前） |
| 9 | `TryExpandSnippetInPlace` `:4505–4632`（123 行） | **换成** `TryCommitPendingKeyExpand` + `DropPendingKeyExpand`（4.9） |
| 10 | `OnCompositionStart` `:4634–4645` | 保留 `_imeComposing = true` 与日志；**删** `_imeCompositionStartMs` |
| 11 | `OnCompositionUpdate` `:4647–4663` | 保留 `_imeComposing` / `_pendingQueryAfterComposition` / 日志；**删** `_imeHadComposition` |
| 12 | `OnCompositionEnd` `:4674–4773`（100 行） | **缩成 6 行**（4.9 给了全文）：`_imeComposing = false;` + `TryCommitPendingKeyExpand();` + 原来的查询收尾。**这是第三个落盘尝试点** |
| 13 | `ScheduleImeCommitRecheck` `:4775–4794`、`RecheckImeCommitExpansion` `:4796–4848`（63 行） | **删** |
| 14 | `IsSeparatorKey` `:4444`、`QbarTextDebugOn` `:4427`、`Escaped` `:4433`、`CompositionLength` `:4671`、`CodePoints`（engineer 新增） | **留**（新代码还要用；`CodePoints` 是 4.9 的日志依赖） |

净账（估算 ±10%）：**删 ~700 行（含注释），加 ~100 行接线 + 2 个新文件 ~380 行**。

### 5.4 `src/InputPlus/Core/Input/HotkeyEngine.Bindings.cs`

| 位置 | 动作 |
|---|---|
| `:915` | `private static char? AsciiCharOf(int vk, bool shift)` → **`internal static`**。理由：`AsciiCharOf` 是"VK → 字符"的**唯一 US 布局表**，qbar 必须复用它。**禁止**在 qbar 里另写一份映射（另一份的下场是"同一个键在面板里和在记事本里产出不同字符"）。函数体一个字都不改。 |

### 5.5 作废清单（逐项：删 / 留 / 为什么）

| 成员 | 处置 | 理由 |
|---|---|---|
| `IsRealImeCommit`（三参数版 `:530`） | **删** | 它在回答"这一次 `CompositionEnd` 算不算真提交"。新方案不问这个问题 —— 它只问"文本变了没有"。 |
| `IsRealImeCommit`（两参数活标本 `:541`） | **删** | 只为自检兼容留的重载，跟着一起走。 |
| `ImeKeyEvidenceAfter` `:464` | **删** | 证据③的记账规则。它当初被设计出来的前提是"`PreviewKeyDown` 的键不可靠，只能靠 `ImeProcessed` 标记反推" —— 实测证伪（键就是可靠的，且带 `ImeProcessedKey`）。 |
| `SnippetImeKeyWindowMs` `:455` | **删** | 2000ms 的证据窗，随证据③一起作废。 |
| `_imeKeySeenAtMs` `:443` | **删** | 同上。 |
| `_snippetImeCommitAtMs` `:361` + `SnippetImeCommitWindowMs` `:364` + `SnippetImeCommitFresh` `:566` | **删** | "600ms 内所有文本变化都按有分隔符处理"。这是**用时间近似因果**：它既会在真提交时判错字符串（本次 bug），又会在"刚打完中文紧接着切英文打触发词"时误触发（v1.9.1 回归）。新方案不需要它：分隔符由**空格那颗键**直接给出。 |
| `_snippetSeparatorAtMs` `:329` + `_snippetSeparatorViaIme` `:339` + `SnippetSeparatorFresh` `:584` | **删** | "800ms / 2500ms 内任意一次文本变化都重新判一次"。它的两个时间窗都是在补偿"空格那颗键没有可靠信号"这个假设 —— 实测证伪：空格那颗键**到得了** `PreviewKeyDown`，而且 `ImeProcessedKey == Space`。 |
| `_snippetImePendingRecheckMs` `:419` + `_imeRecheckQueued` `:425` + `ScheduleImeCommitRecheck` + `RecheckImeCommitExpansion` | **删** | 被 `_pendingKeyExpand` 整体取代（4.9 有逐项对照）。**不保留**：两套"等文本落定"的机制并存时，谁先命中谁生效，出问题时无法判定是哪一套动的手。 |
| Esc 取消层 `_imeCancelAtMs` `:482` + `IsImeCommitCancelled` `:492` + `ShouldTreatAsImeCommit` `:503` + `_imeHadComposition` `:384` + `_imeCompositionStartMs` `:397` | **删** | 它们全部是"这次 `CompositionEnd` 的语义是不是真提交"的**减法**。新方案里"语义"不参与判定：Esc 取消 ⇒ 文本没变 ⇒ 停在 `Waiting`；文本变了 ⇒ 只按跨度落盘。**Esc 之后不可能误展开**，因为文本根本没变（`span == 0` ⇒ `Waiting`）。 |
| `TimestampFresh` `:552` | **删** | 四个时间窗的唯一工具函数，唯一的调用方就是上面这些。qbar 之外只有自检用它。 |
| `SnippetInlineExpand` 整个文件 | **删** | 见 5.2。 |
| `IsSeparatorKey` `:4444` | **留** | 它判"这一颗是不是空格"，与服务哪套判据无关，新空格分支继续用它。 |
| `SnippetScope` / `HoldSnippetScope` / `ReleaseSnippetScope` / `SNIPSCOPE` 桥 | **留，一个字不改** | 它管的是"两条路不要同时展开"，与判据源无关。见 ⑦ 的丢包兜底。 |
| `ApplyImePreference` / `ImeSwitch` | **留，一个字不改** | 用户原话「input plus 不应该能够自己换输入法」。新方案不碰输入语言。 |

**有没有"不留会坏掉"的项？我逐项找过，没有。** 唯一要说明的一格：`ExpandOnSpace` 关掉时，
旧代码的 `SnippetSeparatorFresh` 也可能让一次"尾部带空格"的粘贴展开 —— 新方案里 `Plan`
第 4 步直接 `ExpandOnSpaceOff` 就返回，与引擎 ⑤ 分支入口条件一致。**行为是收紧的、正确的**。

### 5.6 `src/InputPlus/SelfTest.QbarSnippet.cs`（HEAD 815 行）

| 位置 | 动作 |
|---|---|
> **落地注记（2026-12-12）**：`TestQbarSnippetInlineExpand` 已改名为 `TestQbarSnippetPhysicalMatch` ——
> 旧名指的是随后被删掉的 `SnippetInlineExpand`。下文保留设计期的原名，读的时候按新名对应。

| `TestQbarSnippetInlineExpand` `:97–245` | **改造，不删**（`:108` 那条 `";ipdv "` 的期望**反转为"不展开"**并改名，见 5.2 落地三件套 ③）：这 40 多条断言钉的是"匹配规则一个字都没另写"（全角折叠、大小写、最长优先、前缀表、`ExpandOnSpace`、`AllowedIn=null`、64 字窗、词边界）。把调用从 `SnippetInlineExpand.TryApply(text, …)` 换成 `QbarPhysicalExpand.Plan(trace, …)`：每条用例构造一个 `trace`（`Push` 每个键，快照取 `0,1,2,…` 或按用例需要），断言不变。 |
| `TestQbarSnippetImeSeparator` `:325–428` | **删**（`TimestampFresh` / `IsRealImeCommit` 的格子） |
| `TestQbarSnippetComposition` `:430–619` | **删**（证据①②③④ + Esc 取消 + 逐步重放） |
| `TestQbarSnippetScopeGate` `:39`、`TestQbarSnippetEngineYield` `:254`、`TestQbarSnippetHostScopeBridge` `:650` | **留，不动**（闸门与本次判据无关） |
| 新增 `TestQbarPhysicalTrace` | `Push`/`PopBack`/`Clear`/容量 64/`LengthBeforeFromEnd` 越界/`Generation` |
| 新增 `TestQbarPhysicalPlan` | 快照取值（`;ipdv` 五键 → 0）、`nihao`→`你好`（键 5 字符 2）、`CaretNotAtEnd`、`ComposingAtFirstKey`、`WordBoundaryInText`、`BadSnapshot` |
| 新增 `TestQbarPhysicalCommit` | `；IP地址`→Ok / `；I` + `composing:true`→`Waiting(Composing)` / `；I` + `composing:false`→Ok（残余风险格，钉住「不许在这里加内容校验」）/ 前缀被改→`PrefixChanged` / 文本变短→`TextShrank` / `keepSpace:false`→正文带空格 |
| 新增 `TestQbarPhysicalTextUnchanged` | **不改文本的三条**：`Waiting` / `Rejected` 的任何一格都返回 `Target == null` |

`SelfTest.cs` 注册表（`:684–693`）同步增删。

---

### 5.7 交付形态：两个提交，② 能单独 revert

| 提交 | 内容 | 能否单独 revert |
|---|---|---|
| **① engineer 的纯日志** | `SnippetInlineExpand.cs` 的 `InlineExpandReason` / `TryApplyDetailed` / `Attempt`、`QbarWindow` 的 `CLP_QBTEXT` 档位化 + `[Qbar流]` 逐事件日志 + `CodePoints`、`SelfTest.QbarSnippet.ExpandReason` | **能**。零行为变更，revert 之后只丢日志 |
| **② 按键流重写** | 新增 `QbarKeyTrace.cs` / `QbarPhysicalExpand.cs`、删 `SnippetInlineExpand.cs`、`QbarWindow` 的 14 项改造、`AsciiCharOf` 改 `internal`、自检改造 | **能**。② 不 import ① 的任何新符号；它只**使用** ① 定义的 `QbarTextDebugOn` / `CodePoints` / `ParseQbarTextDebug`，不修改它们的定义 —— 这是 ② 能单独 revert 而不带上 ① 的前提 |

为什么必须拆成两个：①是**证据基础设施**（下一次真机日志靠它），②是**行为变更**（可能引入新 bug）。
混在一个 commit 里，回滚 ② 会连证据一起丢掉，于是又回到"下一轮只能猜"。
理由与上次把 CHANGELOG/文档/代码拆成三个提交相同。

**验收附带物**：施工完成后必须贴 `git diff --stat` **实数**（不是估算）。
本文 5.3 里的"约 700 行"是设计期估计，只用来判断改动规模量级，不许写进 CHANGELOG。

---

## ⑥ 验证

### 6.1 纯函数断言（`--selftest --only=QbarSnippet`）

**★ 用例 0（放在最前面，整个改动里最重要的一条）：现场序列回放**

这一段**不是设计者想出来的**，是 2026-12-12/13 用户在 Win11 28000 + 微软拼音（ChsIME）上
用独立探针（`D:/tmp/imeprobe`，真实 VK 注入）录下来的原始序列。把它写成用例，
是因为它是唯一一条"来自真机"的规格，也是将来任何文本校验复活的现场证词。

```csharp
/* 现场：用户敲 `；ipdv` + 空格，屏幕上落 `；IP地址`。
 * 来源：D:/tmp/imeprobe/Probe.cs 2026-12-12 真机日志（Win11 28000 / 微软拼音 ChsIME）。
 * 这条用例一红，说明有人又把"折叠后必须相等"之类的**文本**校验加回了落盘判据；
 * 那不是风格问题 —— 它会把本条 bug 的 case 直接判死。 */
var trace = new QbarKeyTrace();
trace.Push(';', 0, composing: false);   // [PreviewKeyDown] imeKey=Oem1 composing=False
trace.Push('i', 1, composing: false);   // 以下四颗键全在组字，文本一直只有 `；`
trace.Push('p', 1, composing: false);
trace.Push('d', 1, composing: false);
trace.Push('v', 1, composing: false);

const string onScreen = "\uFF1BIP\u5730\u5740";   // `；IP地址`，5 个字符
CheckEqual("现场序列(2026-12-12 微软拼音)：屏幕上是 5 个字符", onScreen.Length, 5);
Check("现场序列(2026-12-12 微软拼音)：折叠后**不等于**触发词（所以任何文本相等校验都是错的）",
      SnippetMatcher.Fold(onScreen) != SnippetMatcher.Fold(";ipdv"));

var a = QbarPhysicalExpand.Plan(trace, "\uFF1B", 1, one, opt);
CheckEqual("现场序列：命中 ;ipdv", a.Plan?.Trigger ?? "<null>", ";ipdv");
CheckEqual("现场序列：屏幕起点 = 0", a.Plan?.StartLen ?? -1, 0);

var r = QbarPhysicalExpand.Commit(a.Plan!.Value, onScreen, onScreen.Length,
                                  composing: false, keepSpace: true);
Check("现场序列：落盘", r.Outcome == PhysicalCommitOutcome.Ok);
CheckEqual("现场序列：跨度 = 5（删掉 `；IP地址` 五个字）", onScreen.Length - 0, 5);
CheckEqual("现场序列：结果就是片段正文", r.Target ?? "<null>", "身份证号码");
```

> 提示：`CheckEqual` 需支持 `string` 重载（已有断言里就在比字符串）；`one`/`opt` 沿用
> `TestQbarSnippetInlineExpand` 顶部那组配置（`one`：触发词 `;ipdv`、正文 `身份证号码`；`opt`：前缀 `;`、`ExpandOnSpace=true`）。

**功能断言**（其余；`Commit` 的 `composing` 参数一律显式写，不许默认）：

| # | 输入 | 期望 |
|---|---|---|
| 1 | trace `;i p d v`，快照 `0,1,1,1,1`，`text="；"`，`caret=1` | `Plan.Ok`，`StartLen=0`，`Prefix=""`，`KeyCount=5` |
| 2 | 接上：`Commit(plan, "；IP地址", 5, composing:false, keepSpace:true)` | `Ok`，`Target == 正文`（**删 5 个字**） |
| 3 | trace 5 键、快照 `0,1,2,3,4`，`text=";ipdv"`（英文逐字） | `Ok`，`Target == 正文`（同样删 5 个字，与 #2 同一条代码） |
| 4 | trace `n i h a o`，快照 `7,8,8,8,8`，`text="xxxxxxx你好"`(9) | `Plan.StartLen==7`；`Commit(...)` 删 **2** 个字（**键数 ≠ 字符数**的正面证据） |
| 5 | `text="；I"`（提交到一半）、`composing:true` | `Waiting(Composing)`，`Target == null` |
| 6 | 同上但 `composing:false`（轨迹里只有 2 个字、组字却已结束） | `Ok`，删除跨度为 2 —— **这是已知的残余风险**，见 ⑦ #8；不许在这里加内容校验来"修"它 |
| 7 | `text="；"`、`StartLen=1`（一个字符都没吐到起点之后） | `Waiting(NothingOnScreen)` |
| 8 | `text="；IP地址"` 但 `Prefix=""`、`StartLen=2` | `Rejected(PrefixChanged)` |
| 9 | `StartLen=4`、`text="；IP"`（比起点还短） | `Rejected(TextShrank)` |
| 10 | `span = KeyCount*2+2` | `Rejected(SpanTooLong)` |
| 11 | `caretIndex=3`、`text.Length=5` | `Rejected(CaretNotAtEnd)` |
| 12 | `ExpandOnSpace=false` | `Plan.ExpandOnSpaceOff` |
| 13 | trace 里触发词前面是字母（`h e l l o ; i p d v`） | `Plan.NoMatch`（词边界，与引擎逐字一致） |
| 14 | 粘贴：trace 只有 `;ipdv`、`text="foo；ipdv"`、`StartLen=3`、`'o'` 是词字符 | `Plan.WordBoundaryInText` |
| 15 | `ComposingAtFirstKey` / `BadSnapshot(k > Count)` | 各一格 |
| 16 | `keepSpace=false` | `Target` 以 `" "` 结尾 |

**"改回去会变红"的断言**（防倒退的锚，必须存在且必须能红）：

| 断言 | 改回什么会让它红 |
|---|---|
| 2b（专治初版那个致命写法，与用例 0 的折叠断言**互为备份**：0 用真机串，2b 用最小串）：`Check(Fold("；IP地址") != Fold(";ipdv"))`（把这条 IME 改写当**事实**钉住，注释写明"所以任何对删除段的内容相等校验都是错的"） | 有人把"删掉的那一段折叠后必须等于触发词"加回来时，#2 会红，而 #2b 会把**为什么红**直接写在测试名里 |
| #2：`text="；IP地址"` 必须展开、删 5 个字 | 任何"把判据换回 `text`"或"加内容相等校验"的改动 |
| #4：`StartLen == 7` 且删 2 个字 | 任何用 `Trigger.Length` / `Fold(trigger).Length` 当删除数的改动（会删 5 或 6 个） |
| #5 + #7 + `Rejected` 全部：`Target == null` | 任何"非 `Ok` 也动文本"的改动（一破，屏幕上会先出现半段正文） |
| #5：`composing:true ⇒ Waiting` | 任何"不看组字状态就落盘"的改动（一破，分段提交的 IME 会在 `；I` 上展开，尾巴上落 `P地址`） |

### 6.2 真机验收（用户本机，Win11 + 微软拼音；**不许用沙箱当证据**）

| # | 动作 | 判据 |
|---|---|---|
| 1 | `CLP_QBTEXT=2`，面板里中文输入法打 `；ipdv` + 空格 | 日志出现 `[Qbar键] 空格 键数=5 计划=;ipdv 原因=Ok`，随后 `[Qbar] 片段展开`，屏幕上只有正文（没有 `；IP地址` 残留、没有多一个空格） |
| 2 | 同上但切英文输入法逐字打 `;ipdv` + 空格 | 同 #1；日志里 `键数=5`、`原因=Ok` |
| 3 | 记事本里中文输入法打 `；ipdv` + 空格 | 与改造前一致（引擎那条路没动过） |
| 4 | 面板里打 `；ipd`（少一个键）+ 空格 | 不展开，日志 `原因=NoMatch`；屏幕上留 `；IPD`/`；ipd` 原样 |
| 5 | 面板里打 `你好；ipdv` + 空格 | 不展开，`原因=NoMatch`（词边界，与记事本一致） |
| 6 | 面板里打 `；ipdv` + 空格 + **立刻**再打 `；ipdv` + 空格 | 两次都展开，**正文不重复**（这一格验"展开后 `Clear()`"） |
| 7 | 面板里打 `；ipdv` + Esc（取消组字）+ 空格 | 不展开，屏幕上没有正文 |
| 8 | 连打两条不同的别名（第二条紧跟第一条正文，正文尾部是 ASCII 字母） | 第二条也展开（这一格验 `Clear()` 消掉了"缓冲残留 ⇒ 词边界假阴性"） |
| 9 | 面板里粘贴 `foo` 再打 `；ipdv` + 空格 | 不展开（与记事本一致，`WordBoundaryInText`） |
| 10 | 面板里粘贴 `；ipdv `（带尾空格），再按一次空格 | **不展开**（= 5.2 的行为删除）。这一格同时验"删掉粘贴路之后没有留下别的入口" |
| 11 | 看真机日志的 `[Qbar] 片段展开 … 键=N 跨度=M` | `键=5 跨度=5`（`；IP地址`）。**若出现 `跨度 < 键数` 且已落盘**，说明撞上 ⑦ #8 的分段提交，把那一行日志连同输入法名字报回来 —— 这是唯一能证伪 `composing` 那道门的现场证据 |

`CHANGELOG` 的写法约束：**不许**再写「沙箱 e2e 通过 ⇒ 已修复」。要么写"用户真机 #1/#2 通过"，
要么写"未验证"。前三轮就是这么把结论写反的。

---

## ⑦ 风险与回滚

| # | 风险 | 发生条件 | 影响 | 处置 |
|---|---|---|---|---|
| 1 | **有人把"内容相等校验"加回来**（初版我就是这么写的） | 下一次重构觉得"范围没校验不安全" | 会把本次要修的全部 case 判死：`Fold("；IP地址") = ";IP地址" ≠ ";ipdv"` | 断言 ⑥#2b 就是为这条立的：它把 `Fold("；IP地址") != ";ipdv"` 写成**事实断言**，谁加回相等校验都会当场变红 |
| 1b | `span` 上限（`KeyCount*2+1`）太紧，某 IME 吐字更多 | 罕见 IME | 该次不展开（不改文本） | 上限是**只做减法**的；现场撞上再按日志调，不许改成"默认放行" |
| 2 | `PreviewKeyDown` 某台机器不派发 | 未观察到的 IME | 键流空 ⇒ 不展开 | 4.7 的 Raw Input 备用源（已给接线位置与 4 条约束） |
| 3 | 快照比真实位置大（某 IME 先改文本、后派发 Preview） | 顺序颠倒的 IME | `StartLen` 偏大 ⇒ 删得**少**（`span` 变小），最坏是"没删干净/不满足 span>=1" ⇒ 不展开 | 快照只可能偏大不可能偏小（读的是按键那一刻的真实长度），偏大方向是安全的 |
| 4 | SNIPSCOPE 丢包 ⇒ 宿主那份引擎也展开 ⇒ 正文贴两遍 | `--hookhost` 模式下 `SNIPSCOPE 1` 丢包（`HookHost.OrphanScopeExpired` 3s 窗口外） | 正文出现两遍 | **兜底只留痕、不二次展开**：`HoldSnippetScope` 已有"发送 + 3s 内重发"；若仍检测到宿主在展开，只写 `[Qbar] 闸门可能未生效（只记录，不修正）`。**任何"检测到重复就回滚"的动作都比贴两遍更危险**（回滚等于改用户正文） |
| 5 | 之前"侥幸正确"的场景变坏 | IME 场景下旧代码靠"文本里恰好带空格"偶尔展开成功 | 现在由键流稳定展开 ⇒ 行为**变严格**，不会漏 | 见 ⑥6.2 #4/#5 两条负向用例 |
| 6 | 与 engineer 的日志改动冲突 | 同一文件同一区域 | 合并冲突 | 先合日志（5.2 的说明），再重写；原因码名字保持 |
| 7 | 删了 ~700 行之后有人"顺手加回一个时间窗" | 下一次 bug | 重回本轮困境 | 5.5 的表格就是防线：每一项写清"为什么作废"，特别是"用时间近似因果"那一句 |
| 8 | **分段提交的 IME**：文本一次只上屏一两个字，中间也会发 `TextChanged` | 某个 IME 分多次提交，且不维持 `_imeComposing` | 在 `；I` 这一步就落盘，随后 `P地址` 落在正文后面（可见垃圾） | 第一道防线就是 `Commit` 第 2 步的 `composing`（组字没结束 ⇒ `Waiting`）。第二道：真机日志里 `[Qbar] 片段展开` 那一行会打 `键=N 跨度=M`，一旦现场出现 `跨度 < 键数` 且已落盘，先看这一格。**不许用"内容相等"去修它** —— 那会把本次要修的 case 一起判死（初版就是死在这里） |
| 9 | `_imeComposing` 卡在 true（组字中途关面板/IME 不发 End） | 异常退出路径 | 永远 `Waiting` ⇒ 不展开（= 今天的行为，不会更坏） | `Open()` / `OnClosed` / `HideQbar` 三处已清（`:3265` 那段注释写的就是这个坑），保留不动 |

**回滚**：改动完全落在 3 个文件 + 1 个删除 + 自检里，`git revert` 单个 commit 即可；
运行期没有新持久化状态（`QbarKeyTrace` 是内存对象，换局即清），所以**不需要数据迁移、
不需要配置开关**。若需要灰度，可以只把 `FeedPhysicalKey` 与空格分支打开、
`OnInputChanged` 的落盘仍走旧路 —— 但**这就变成双保险了，我不建议**。

---

## 附：一句话总结

> 引擎按**键**判，qbar 按**文本**判；输入法让"文本"不再是"键"的函数（`;ipdv` → `；IP地址`），
> 所以同一个 `MatchSpan` 在两条路上必然给出不同答案。修法不是给文本判据补时间窗，
> 而是**让 qbar 也用键判**，并用"每颗键按下时的屏幕长度"把"删几个字"变成测量值，
> 用"删除的起点是触发词首键按下那一刻的屏幕位置（测出来的），终点是现在（测出来的）"
> 把安全变成构造性的 —— **永远不要试图校验那一段里的内容等于触发词**，那等于要求输入法不改写。
