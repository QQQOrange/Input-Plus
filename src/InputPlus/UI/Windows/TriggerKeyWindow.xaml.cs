using System.Windows;
using System.Windows.Input;
using InputPlus.Core.HoldDrag;
using Loc = InputPlus.Core.Localization.Loc;

namespace InputPlus.UI.Windows;

/// <summary>
/// 单键捕获窗：按哪个键就返回哪个键，<b>不做组合键</b>。
///
/// 触发键在配置里就是一个键名串（<c>K:0x0D</c> / <c>K:LShift</c> / <c>M:1</c>），单个键就够；所以这里
/// 和「按键映射」那套 KeyCaptureWindow（组合键 + 前缀键）分开写，换来两件事：
/// · Enter / 空格 / Tab 这些在组合键捕获里会被当成"确认/取消"的键，在这里能正常选；
/// · Esc 也能被选成触发键（要取消就点按钮，键盘上不留取消键，避免和触发键抢）。
/// </summary>
public partial class TriggerKeyWindow : Window
{
    /// <summary>选中的键（配置里的键名形式，如 K:0x0D / K:LShift）；取消时为 null。</summary>
    public string? SelectedKey { get; private set; }

    public TriggerKeyWindow(string? current)
    {
        InitializeComponent();
        CurrentText.Text = string.IsNullOrEmpty(current)
            ? Loc.T("现在是：未设置。")
            : Loc.T("现在是：") + HoldDragKeyText.DisplayName(current!);
        Loaded += (_, _) =>
        {
            Activate();
            Focus();
            Keyboard.Focus(this);
        };

        /* 标题栏跟随主题 —— 和其它 12 个对话框一样。
         * 这个窗没有 WindowChrome 的 XAML 声明，所以必须在这里挂一次，
         * 否则深色主题下顶着一根系统白条（Windows 不会自己擦）。 */
        Theme.WindowChrome.AttachTo(this);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        string id = IdOf(e);
        if (id.Length == 0)
        {
            return;
        }
        e.Handled = true;
        Accept(id);
    }

    private void OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        // 鼠标侧键也允许当触发键（旧版触发键只认键盘码，这里是本软件的扩展）。
        string? id = IdOfMouseButton(e.ChangedButton);
        if (id == null)
        {
            return;
        }
        e.Handled = true;
        Accept(id);
    }

    private void Accept(string id)
    {
        SelectedKey = id;
        KeyText.Text = HoldDragKeyText.DisplayName(id);
        DialogResult = true;
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

    /// <summary>鼠标侧键 → 触发键名：只有 X1 / X2 两颗，其它鼠标键不当触发键。</summary>
    private static string? IdOfMouseButton(System.Windows.Input.MouseButton button) => button switch
    {
        System.Windows.Input.MouseButton.XButton1 => "M:1",
        System.Windows.Input.MouseButton.XButton2 => "M:2",
        _ => null,
    };

    /// <summary>修饰键与 Win 键的固定键名（与旧版配置里的写法一字不差）。</summary>
    private static string IdOfModifier(Key key) => key switch
    {
        Key.LeftShift => "K:LShift",
        Key.RightShift => "K:RShift",
        Key.LeftCtrl => "K:LCtrl",
        Key.RightCtrl => "K:RCtrl",
        Key.LeftAlt => "K:LAlt",
        Key.RightAlt => "K:RAlt",
        Key.LWin => "K:0x5B",
        Key.RWin => "K:0x5C",
        _ => string.Empty,
    };

    /// <summary>把 WPF 的按键翻译成配置里的键名。返回空串表示这个键不记（纯修饰状态、IME 合成等）。</summary>
    private static string IdOf(KeyEventArgs e)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        switch (key)
        {
            case Key.LeftShift:
            case Key.RightShift:
            case Key.LeftCtrl:
            case Key.RightCtrl:
            case Key.LeftAlt:
            case Key.RightAlt:
            case Key.LWin:
            case Key.RWin:
                return IdOfModifier(key);
            case Key.ImeProcessed:
            case Key.DeadCharProcessed:
            case Key.None:
                return string.Empty;
            default: break;
        }
        int vk = KeyInterop.VirtualKeyFromKey(key);
        if (vk <= 0)
        {
            return string.Empty;
        }
        return "K:0x" + vk.ToString("X2");
    }
}
