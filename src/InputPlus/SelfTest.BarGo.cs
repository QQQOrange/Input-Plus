using System;
using System.Diagnostics;
using InputPlus.Core;
using InputPlus.Core.Actions;
using InputPlus.Core.Bar;
using InputPlus.Core.Qa;

namespace InputPlus;

/// <summary>
/// 自检：智能直达（P0-4 / T04a）。
///
/// <h3>为什么这一块必须用可替换委托</h3>
/// <see cref="BarGo.TryRun"/> 的正常路径是**真的去启动一个程序 / 打开一个网址**。
/// 自检跑在用户机器上，真起来一个记事本窗口会抢走前台、留在任务栏里，
/// 而"验证一下就能弹出一个浏览器"根本不是验证。
/// 所以启动与打开各留一个委托（<see cref="BarGo.Launch"/> / <see cref="BarGo.Open"/>），
/// 用例把它们换成记数替身 —— 验的是"该发的指令发了、参数对不对、不该发的没发"，
/// 而机器上什么都不会被拉起来。
///
/// <h3>这一块真正守的是什么</h3>
/// 不是"能不能打开"（那由 Windows 决定），而是**打不开的时候用户能不能知道**：
/// 直达的载荷是用户自己填的路径/网址，最常见的失效就是"目标不在了"。
/// 那条路径上如果返回 true 或一声不响，用户看到的是"点了没反应"——
/// 而这是所有失效里最难自查的一种（见 <see cref="BarGo"/> 的类注释）。
///
/// <h3>命名约定</h3>
/// 全部带 <c>BarGo</c> / <c>直达</c>，方便 <c>--selftest --only=BarGo</c> 单跑。
/// </summary>
public static partial class SelfTest
{
    /// <summary>造一个 <c>goto</c> 条目（<see cref="BarGo.TryRun"/> 要吃的东西）。</summary>
    private static BarEngineItem GoItem(string name, string type, string target) => new()
    {
        Name = name,
        Kind = "goto",
        Go = new GoEntry { Id = "g:selftest", Type = type, Target = target, Name = name },
    };

    /// <summary>
    /// 三类目标各自走对路：app / file 走"启动进程"，url 走"交给默认浏览器"。
    ///
    /// 为什么这三条要分开验：<c>UseShellExecute</c> 忘了设，网址会被当成 exe 去启动
    /// （表里的 search 类曾经踩过一次）；而 url 走成"启动进程"的话，
    /// 中文/空格被 Uri 转义后的那串东西会被当成文件名 —— 两种都表现为"点了没反应"。
    /// </summary>
    private static void TestBarGoTargets()
    {
        BarGo.Launcher savedLaunch = BarGo.Launch;
        Func<string, bool> savedOpen = BarGo.Open;

        try
        {
            var launched = new List<ProcessStartInfo>();
            BarGo.Launch = (ProcessStartInfo psi, out string error) =>
            {
                launched.Add(psi);
                error = "";
                return true;
            };

            string? opened = null;
            BarGo.Open = url =>
            {
                opened = url;
                return true;
            };

            /* app：拿当前进程的 exe 当目标 —— 它一定存在、一定是全路径，
             * 不依赖用户机器上装没装别的软件（用 notepad.exe 就得赌 PATH）。 */
            string exe = Environment.ProcessPath ?? "";
            Check("直达：拿得到当前进程的 exe 路径（下面几条用例的前提）",
                exe.Length > 0 && Path.IsPathRooted(exe), exe);

            Check("直达：app 类能打开", BarGo.TryRun(GoItem("记事本", "app", exe), out string appWhy), appWhy);
            CheckEqual("直达：app 类调用了一次启动", launched.Count, 1);
            Check("直达：app 类走的是 shell（UseShellExecute=true）",
                launched.Count == 1 && launched[0].UseShellExecute);
            CheckEqual("直达：app 类启动的目标就是填的路径",
                launched.Count == 1 ? launched[0].FileName : "", exe);

            /* file：用当前进程的 exe 当"一个确实存在的文件"（不需要额外资源，
             * 也不用 Assembly.Location —— 单文件发布时它返回空串）。 */
            launched.Clear();
            string exeFile = Environment.ProcessPath ?? "";
            Check("直达：file 类能打开", BarGo.TryRun(GoItem("程序本体", "file", exeFile), out string fileWhy), fileWhy);
            CheckEqual("直达：file 类也走 shell", launched.Count == 1 && launched[0].UseShellExecute, true);

            /* file 允许目录：这是 GoEntry.Target 注释里明写的口径
             * （"文件或文件夹"），漏掉会让"打开下载目录"这种最自然的用法失效。 */
            launched.Clear();
            string tempDir = Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar);
            Check("直达：file 类能打开一个文件夹",
                BarGo.TryRun(GoItem("临时目录", "file", tempDir), out string dirWhy), dirWhy);

            /* url：必须走 Open（BarExecutor.OpenUrl），而且**不许**顺带启动进程。 */
            launched.Clear();
            Check("直达：url 类能打开",
                BarGo.TryRun(GoItem("必应", "url", "https://www.bing.com"), out string urlWhy), urlWhy);
            CheckEqual("直达：url 交给默认浏览器（不是启动进程）", opened, "https://www.bing.com");
            CheckEqual("直达：url 类一次进程都没启动", launched.Count, 0);
        }
        finally
        {
            BarGo.Launch = savedLaunch;
            BarGo.Open = savedOpen;
        }
    }

    /// <summary>
    /// <b>T04a 的守门断言</b>：目标不存在 → 返回 false 且 reason 非空（不静默）。
    ///
    /// 这是整块功能最要紧的一条：三种失效（路径没了 / 网址写漏了协议 / 条目没填目标）
    /// 都必须变成"一句话"，而不是"点了没反应"。
    /// </summary>
    private static void TestBarGoMissingTarget()
    {
        BarGo.Launcher savedLaunch = BarGo.Launch;
        Func<string, bool> savedOpen = BarGo.Open;

        try
        {
            int launches = 0;
            BarGo.Launch = (ProcessStartInfo psi, out string error) =>
            {
                launches++;
                error = "";
                return true;
            };

            int opens = 0;
            BarGo.Open = url =>
            {
                opens++;
                return true;
            };

            /* 一个**一定不存在**的全路径（临时目录下面一层随机名字）。 */
            string missing = Path.Combine(Path.GetTempPath(),
                "ip-selftest-missing-" + Guid.NewGuid().ToString("N"), "nope.exe");

            bool ok = BarGo.TryRun(GoItem("旧程序", "app", missing), out string why);
            Check("直达：目标不存在时返回 false", !ok);
            Check("直达：目标不存在时 reason 非空（不静默）", why.Length > 0, why);
            Check("直达：reason 说清了是「目标不存在」", why.Contains("目标不存在"), why);
            Check("直达：reason 里带着那个路径（用户要能看出是哪一条坏了）", why.Contains(missing), why);
            CheckEqual("直达：目标不存在时一次启动都没发", launches, 0);

            /* 网址少了协议：这是手填最常见的错法，必须当场说清楚，而不是交给 shell 去失败。 */
            bool urlOk = BarGo.TryRun(GoItem("某站", "url", "www.bing.com"), out string urlWhy);
            Check("直达：网址缺协议时返回 false", !urlOk);
            Check("直达：网址缺协议时 reason 非空", urlWhy.Length > 0, urlWhy);
            CheckEqual("直达：网址缺协议时没有真的去打开", opens, 0);

            /* 条目没填目标 / 根本没有载荷：两种"数据不完整"也要说出来。 */
            bool emptyOk = BarGo.TryRun(GoItem("空目标", "app", ""), out string emptyWhy);
            Check("直达：目标为空时返回 false", !emptyOk);
            Check("直达：目标为空时 reason 非空", emptyWhy.Length > 0, emptyWhy);

            bool noGoOk = BarGo.TryRun(new BarEngineItem { Name = "没载荷", Kind = "goto" }, out string noGoWhy);
            Check("直达：条目没带载荷时返回 false", !noGoOk);
            Check("直达：条目没带载荷时 reason 非空", noGoWhy.Length > 0, noGoWhy);

            bool nullOk = BarGo.TryRun(null, out string nullWhy);
            Check("直达：条目为 null 时返回 false 且不抛", !nullOk && nullWhy.Length > 0, nullWhy);
        }
        finally
        {
            BarGo.Launch = savedLaunch;
            BarGo.Open = savedOpen;
        }
    }

    /// <summary>
    /// 启动失败时，<c>Win32Exception.NativeErrorCode</c> 必须原样抬到 reason 里。
    ///
    /// 分两段验：
    ///   ① 用替身验"失败信息会一路抬出来"（离线、确定）；
    ///   ② 用**真的**启动路径验一次裸名字（<c>*.exe</c> 不存在）——
    ///      非全路径不判存在性（它可能靠 PATH），所以会真的走到 <c>Process.Start</c>，
    ///      而它必然抛 <c>Win32Exception</c>(2 = 系统找不到指定的文件)。
    ///      这一下不会弹任何窗口（文件根本不存在），所以放在自检里是安全的。
    /// </summary>
    private static void TestBarGoLaunchFailure()
    {
        BarGo.Launcher savedLaunch = BarGo.Launch;

        try
        {
            BarGo.Launch = (ProcessStartInfo psi, out string error) =>
            {
                error = "启动失败：对路径的访问被拒绝（错误 5）";
                return false;
            };

            string exe = Environment.ProcessPath ?? "";
            bool ok = BarGo.TryRun(GoItem("某程序", "app", exe), out string why);
            Check("直达：启动失败时返回 false", !ok);
            Check("直达：启动失败的 reason 带着错误码（5 = 拒绝访问）", why.Contains("错误 5"), why);

            /* ② 真的启动一次：裸名字 + 一定不存在 → Win32Exception(2)。 */
            BarGo.Launch = savedLaunch;

            string ghost = "ip-selftest-no-such-program-" + Guid.NewGuid().ToString("N") + ".exe";
            bool ghostOk = BarGo.TryRun(GoItem("幽灵程序", "app", ghost), out string ghostWhy);
            Check("直达：裸名字找不到时返回 false（真启动路径的兜底生效）", !ghostOk);
            Check("直达：裸名字失败时 reason 带着系统错误码（2 = 找不到文件）",
                ghostWhy.Contains("错误 2"), ghostWhy);
        }
        finally
        {
            BarGo.Launch = savedLaunch;
        }
    }

    /// <summary>
    /// 执行器接线：<c>goto</c> 必须由 <see cref="BarGo"/> 处理，而且**不许**掉进
    /// hotkey 分支（那会替用户在任意窗口里按一串键）。
    ///
    /// 失败时还要弹一条提示 —— 这里连"同一句 60 秒内只弹一次"一起验，
    /// 因为去重表是整句当键（含目标路径），写错就是"每点一次弹一条"。
    /// </summary>
    private static void TestBarGoExecutorWiring()
    {
        IQaActionHost? savedHost = BarExecutor.Host;
        BarGo.Launcher savedLaunch = BarGo.Launch;
        Action<string>? savedSend = CustomKeyRunner.SendForTest;

        try
        {
            var fake = new FakeQaHost();
            BarExecutor.Host = fake;
            FeatureNotifier.ResetForTest();

            string sent = "";
            CustomKeyRunner.SendForTest = combo => sent = combo;

            string exe = Environment.ProcessPath ?? "";
            BarGo.Launch = (ProcessStartInfo psi, out string error) =>
            {
                error = "";
                return true;
            };

            Check("直达：执行器执行 goto 条目返回 true（横条会收起）",
                BarExecutor.Execute(GoItem("记事本", "app", exe), ""), "返回 false 时横条不会收起");
            CheckEqual("直达：成功路径不该有失败提示", fake.NotifyFailureCalls, 0);
            CheckEqual("直达：goto 条目一个键都没发（没掉进 hotkey 分支）", sent, "");

            /* 失败路径：一个不存在的全路径 → false + 一条"打开失败：…"。 */
            string missing = Path.Combine(Path.GetTempPath(),
                "ip-selftest-missing-" + Guid.NewGuid().ToString("N"), "nope.exe");

            Check("直达：执行器遇到不存在的目标返回 false",
                !BarExecutor.Execute(GoItem("旧程序", "app", missing), ""));

            CheckEqual("直达：执行器失败时弹了一条提示（不静默）", fake.NotifyFailureCalls, 1);
            Check("直达：提示以「打开失败：」开头（不是「已使用：」）",
                fake.LastFailure.StartsWith("打开失败：", StringComparison.Ordinal), fake.LastFailure);
            Check("直达：提示里带着为什么（目标不存在）",
                fake.LastFailure.Contains("目标不存在"), fake.LastFailure);

            /* 再点一次同一格：60 秒内不该再弹（去重键是整句话）。 */
            BarExecutor.Execute(GoItem("旧程序", "app", missing), "");
            CheckEqual("直达：同一句失败提示 60 秒内只弹一次", fake.NotifyFailureCalls, 1);

            CheckEqual("直达：失败路径也一个键都没发", sent, "");
        }
        finally
        {
            BarExecutor.Host = savedHost;
            BarGo.Launch = savedLaunch;
            CustomKeyRunner.SendForTest = savedSend;
            FeatureNotifier.ResetForTest();
        }
    }

    /// <summary>
    /// 探测口径（<see cref="BarGo.ProbeOf"/>，编辑器里那个「重新检查」按钮用它）。
    ///
    /// 这里守的是"**不下结论**"的三种情形：目标为空、网址、裸名字。
    /// 给它们安一个 <c>missing</c> 会让编辑器把好好的条目显示成"找不到"，
    /// 而用户会因为这个假警报去改一条本来没问题的直达。
    /// </summary>
    private static void TestBarGoProbe()
    {
        string exe = Environment.ProcessPath ?? "";
        string tempDir = Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar);
        string missing = Path.Combine(Path.GetTempPath(),
            "ip-selftest-missing-" + Guid.NewGuid().ToString("N"), "nope.exe");

        CheckEqual("直达：探测——目标为空时不下结论", BarGo.ProbeOf("app", ""), "");
        CheckEqual("直达：探测——裸名字不下结论（靠 PATH，判不存在会误杀）",
            BarGo.ProbeOf("app", "notepad.exe"), "");
        CheckEqual("直达：探测——存在的 exe 是 ok", BarGo.ProbeOf("app", exe), "ok");
        CheckEqual("直达：探测——存在的文件是 ok", BarGo.ProbeOf("file", exe), "ok");
        CheckEqual("直达：探测——不存在的全路径是 missing", BarGo.ProbeOf("app", missing), "missing");
        CheckEqual("直达：探测——文件夹按 file 类型算存在", BarGo.ProbeOf("file", tempDir), "ok");
        CheckEqual("直达：探测——同一个文件夹按 app 类型算不存在", BarGo.ProbeOf("app", tempDir), "missing");
        CheckEqual("直达：探测——网址不发网络请求（写法对就不下结论）",
            BarGo.ProbeOf("url", "https://www.bing.com"), "");
        CheckEqual("直达：探测——网址缺协议算 missing", BarGo.ProbeOf("url", "www.bing.com"), "missing");
        CheckEqual("直达：探测——类型写错按 url 解释（NormalizeType）",
            BarGo.ProbeOf("zzz", "https://www.bing.com"), "");
    }
}
