# 自检（`--selftest`）的两个已知坑

> 2026-11-23 修 v1.5.9.2 那批缺陷时踩到的，写下来免得下次再查一遍。

## 1. 文件索引那组用例在「整跑」时会串状态

现象（全量 `--selftest`）：

```
[FAIL] 索引：校准确实走了一遍夹具树   → 第一次 19 条 / 第二次 0 条
[FAIL] 索引：校准后统计可读           → commit 失败 … PermissionDenied … .idx / .fieldnorm
```

但 `--selftest --only=QbarIndex` 单跑 **116 项全绿**。

结论：不是索引实现坏了，是**用例之间的状态耦合** —— 前面的用例动过同一个索引
实例（同一进程内只有一个索引目录与 writer），轮到 `TestQbarIndex` 时上一段
writer/reader 还没放干净，commit 就撞 `PermissionDenied`。

**排查顺序**：先 `--only=QbarIndex` 单跑；绿 = 别在这上面浪费时间，
要修就修用例之间的句柄释放，不要动索引逻辑。

## 2. 程序正在运行时，索引用例会「看起来坏了」

`QbarIndex` 用的是用户数据目录下的真实索引。主程序在跑（它持有那段索引）时，
自检里的 `UpsertForTest` 会写不进去，报的也是 `PermissionDenied`。

**正确姿势**：先关掉 Input Plus 再跑全量自检；或者只跑与索引无关的子集
（`--only=SnippetStream` / `--only=HoldDrag` / …）。

## 3. 子集跑法

`--selftest --only=<方法名里的片段>` —— 过滤的是**用例方法名**，不是断言名。
例：`--only=SnippetStream`、`--only=QbarIndex`、`--only=HoldDrag`、`--only=GestureWheel`。

## 4. 怎么证明一次索引失败是"环境的"而不是"改坏的"（2026-12-11 补）

上面第 1、2 条说的现象，判据不能只靠"单跑一次绿了就没事"—— 单跑也可能偶发。

**用未改动的发布二进制跑同一组用例**，这是唯一能分清责任的办法：

```bash
# 同一个 --only=QbarIndex，各跑三次
dist/1.9.0/InputPlus.exe --selftest --only=QbarIndex     # 基线
src/InputPlus/bin/Debug/.../InputPlus.exe --selftest --only=QbarIndex
```

当天实测：**基线二进制三次里也失败过一次**（`PermissionDenied` 在 `.pos/.fieldnorm`），
改动后的二进制同组用例三次全绿。结论是环境（杀软实时扫描 / 临时目录里的段文件被带走），
与改动无关 —— 错误信息全是原生 IO 词（`PermissionDenied` / `FileDoesNotExist`），
而且一条失败会级联出一片（索引不可用之后每条断言都跟着红）。

**别拿"全量跑偶发 1~2 项索引失败"去改索引逻辑。** 先按这条比一遍基线。

---

## 5. 夹具索引目录会自己清理了（v1.9.2）

以前 `PublishForTest` 每建一个夹具索引就开一个 `%TEMP%\inputplus-qbar-idx-<guid>` 目录，
**从不删除** —— 2026-12-11 清出 **2,484 个 / 309 MB**。

现在两件事：`PublishForTest` 把目录记进进程内名单（`_fixtureDirs`），
`SelfTest.Run` 写报告前调 `CleanupFixtureDirsForTest()` 先 `Close()` 再递归删；
纯函数 `IsFixtureDir` 钉了 6 条断言判"这目录能不能删"。

判据刻意窄：**只看最后一段目录名以 `inputplus-qbar-idx-` 开头、且前缀后面还有内容**，
并且**只删本进程记过账的路径**，不去 `%TEMP%` 按前缀扫 —— 扫前缀会把另一个正在跑的
自检进程的目录一起删掉，那时对方正拿着 writer 在写。

看到 `[观测] 已清理本轮夹具索引临时目录 N 个` 是正常的，N 通常是 2–4。
**`%TEMP%` 里剩的老目录不会自己消失**（那是修复之前留下的），要清得手动删。

## 6. 钉子数会变，别按老数字对账

`--only=LogThrottle` 里放的是纯函数钉子（节流 / 退避 / 判据 / 记账口径）。
**"只增不减"是错的**（1.9.2 那版这里就是这么写的，1.9.3 打脸）：函数被删掉时，
它的钉子必须一起删 —— 留着一台绿着的仪器去证明一个不再被调用的函数，比留着红的更危险。

| 版本 | 条数 | 变化 |
|---|---|---|
| 1.9.1 | 24 → 51 | `RoundIncomplete` 七例、`IsFixtureDir` 六例 |
| 1.9.1 收尾 | 58 | `BackoffDelayMs` / `IsWriterKilledError` / `ReplayBudgetExceeded` / `ReplayTailStart` / `HealLogDue` / `ShouldTryReopen` / `ShouldHealOnAddFailure` |
| 1.9.2 | 65 → **93** | `ReplayShortfall` 七例、`ReplayLandedShort` 六例、`ReplayBooked` 十二例、`ExpectedGrow` 三例、`ReplaySkipAdds` 六例 + r8 验收线 |
| 1.9.3 | **82** | **删掉 11 条**：`ReplayTailStart` 四例、`ReplaySkipAdds` 六例、r8 验收线一条（三个函数一起被删，见第十章） |
| 1.9.4 | **82** | 没删也没加纯函数（删除失败那条不变式**不是**纯函数能证的，它靠控制流，见下） |

`--only=QbarIndex` 是 **180 条**（1.9.3 是 171），失败时先看是不是 `.idx/.pos/.term/.fast`
的 `PermissionDenied`，按第 4 条做 A/B 归因。

**1.9.4 那 9 条钉子在哪**：不在 `LogThrottle`，在 `QbarIndex` —— 它们要证的是
"删除失败时不写重"，那是一个**控制流**性质，纯函数证不了。靠
`SetDeleteFaultForTest(n)` 注入删除失败，让每次自检都真的走一遍那条分支
（健康机器上它 30 轮也不发生一次）。注入次数要算准：`TryDeletePaths` 每个位置连试
2 次，重放路径要注入 4 次。
