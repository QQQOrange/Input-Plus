using System;
using System.Collections.Generic;

namespace InputPlus.Core.Bar;

/// <summary>
/// 「按应用绑定」的一条规则：某个 exe 前台时，横条只摆这几条。
///
/// 为什么 <see cref="App"/> 存的是**小写 exe 文件名**而不是全路径：
///   · 路径会随安装位置变（用户换盘、绿色版、Microsoft Store 版本），
///     C:\Program Files\Google\Chrome\Application\chrome.exe 这类值一改版就失效；
///   · exe 名是稳定的身份（chrome.exe 永远是 chrome.exe）；
///   · 大小写不敏感（Windows 上本来就无所谓），落盘统一小写，比较时也统一小写。
/// </summary>
public sealed class BarAppRule
{
    /// <summary>小写 exe 文件名，例如 <c>chrome.exe</c>。空串 = 这条规则无效（加载时会被丢掉）。</summary>
    public string App { get; set; } = "";

    /// <summary>这个应用里横条要摆的引擎名（与 <see cref="BarSettings.Items"/> 同一个命名空间）。</summary>
    public List<string> Items { get; set; } = new();

    /// <summary>
    /// true = 这个应用里**根本不弹**横条。
    ///
    /// 为什么要有这个开关：有些窗口里横条纯属打扰（全屏游戏、远程桌面、
    /// 密码输入框旁边），用户想要的是"别在这儿冒出来"，而不是"换个引擎列表"。
    /// </summary>
    public bool Disabled { get; set; }

    /// <summary>深拷贝（设置页"取消"要靠它回滚，绝不能共享同一个 List 实例）。</summary>
    public BarAppRule Clone() => new()
    {
        App = App,
        Items = new List<string>(Items ?? new List<string>()),
        Disabled = Disabled,
    };

    /// <summary>调试/日志用：别再往日志里写列表内容，只写条数。</summary>
    public override string ToString() => App + (Disabled ? "（停用）" : "（" + Items.Count + " 条）");
}
