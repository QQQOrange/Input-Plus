using InputPlus.Core.Input;
using Loc = InputPlus.Core.Localization.Loc;

namespace InputPlus.Core.HoldDrag;

/// <summary>
/// 「按住拖拽」触发键的键名工具：只认旧版那一种写法（<c>K:0x0D</c> / <c>K:LShift</c> / <c>M:1</c>）。
///
/// 这一份只管"给人看"和"出厂值"，真正的解析在 <see cref="KeyName.TryParseLegacy"/>。
/// 界面上的选键窗产出同一种串，所以同一个键从头到尾只有一种名字。
/// </summary>
internal static class HoldDragKeyText
{
    /// <summary>出厂触发键：回车（旧版 <c>K:0x0D</c>）。</summary>
    public const string DefaultTrigger = "K:0x0D";

    /// <summary>把键名写法翻成界面上的字。认不出来就原样返回（不让界面出现空白按钮）。</summary>
    public static string DisplayName(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return Loc.T("（未设置）");
        string key = id.Trim();

        string? named = Named(key);
        if (named != null) return Loc.T(named);

        if (!KeyName.TryParseLegacy(key, out int vk)) return key;
        if (vk is >= 0x30 and <= 0x39) return Loc.T("数字 ") + (char)('0' + (vk - 0x30));
        if (vk is >= 0x41 and <= 0x5A) return Loc.T("字母 ") + (char)('A' + (vk - 0x41));
        if (vk is >= 0x70 and <= 0x87) return "F" + (vk - 0x6F).ToString();
        if (vk is >= 0x60 and <= 0x69) return Loc.T("小键盘 ") + (vk - 0x60).ToString();
        return Loc.T("虚拟键 0x") + vk.ToString("X2");
    }

    private static string? Named(string key)
    {
        if (key.Equals("K:LAlt", StringComparison.OrdinalIgnoreCase)) return "左 Alt";
        if (key.Equals("K:RAlt", StringComparison.OrdinalIgnoreCase)) return "右 Alt（AltGr）";
        if (key.Equals("K:LCtrl", StringComparison.OrdinalIgnoreCase)) return "左 Ctrl";
        if (key.Equals("K:RCtrl", StringComparison.OrdinalIgnoreCase)) return "右 Ctrl";
        if (key.Equals("K:LShift", StringComparison.OrdinalIgnoreCase)) return "左 Shift";
        if (key.Equals("K:RShift", StringComparison.OrdinalIgnoreCase)) return "右 Shift";
        if (key.Equals("M:1", StringComparison.OrdinalIgnoreCase)) return "鼠标侧键 前进 (X1)";
        if (key.Equals("M:2", StringComparison.OrdinalIgnoreCase)) return "鼠标侧键 后退 (X2)";

        if (!KeyName.TryParseLegacy(key, out int vk)) return null;
        return vk switch
        {
            0x0D => "回车",
            0x20 => "空格",
            0x09 => "Tab",
            0x14 => "大写锁定",
            0x5D => "菜单键",
            0x08 => "退格",
            0x2D => "Insert",
            0x2E => "Delete",
            0x24 => "Home",
            0x23 => "End",
            0x21 => "Page Up",
            0x22 => "Page Down",
            0x25 => "方向键 左",
            0x26 => "方向键 上",
            0x27 => "方向键 右",
            0x28 => "方向键 下",
            0x1B => "Esc",
            0x5B => "左 Win",
            0x5C => "右 Win",
            0x90 => "NumLock",
            0x91 => "ScrollLock",
            0x13 => "Pause",
            0x2C => "PrintScreen",
            0xC0 => "` ~",
            0xBD => "- _",
            0xBB => "= +",
            0xDB => "[ {",
            0xDD => "] }",
            0xDC => "\\ |",
            0xBA => "; :",
            0xDE => "' \"",
            0xBC => ", <",
            0xBE => ". >",
            0xBF => "/ ?",
            0x6A => "小键盘 *",
            0x6B => "小键盘 +",
            0x6D => "小键盘 -",
            0x6E => "小键盘 .",
            0x6F => "小键盘 /",
            _ => null,
        };
    }
}
