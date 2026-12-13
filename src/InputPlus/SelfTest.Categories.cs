using System;
using System.Collections.Generic;
using System.Linq;
using InputPlus.Core;
using InputPlus.Core.Actions;
using InputPlus.Core.Settings;

namespace InputPlus;

/// <summary>
/// 「分类」下拉里的两组：键盘按键 / 鼠标功能。
///
/// 用户反馈（m02525）：分类里没有「键盘按键」，而「鼠标」那一组只有左键右键、
/// 名字也不该叫「鼠标」。这几条都是**看得见的东西**，靠自检钉住比靠肉眼可靠。
/// </summary>
public static partial class SelfTest
{
    private static void TestKeyAndMouseCategories()
    {
        var settings = DefaultSettings.Create();
        var ctx = new ActionContext
        {
            Settings = () => settings,
            Clipboard = new ClipboardService(),
            Windows = new WindowActions(),
            WindowBindings = new WindowBindingService(),
            Mouse = new MouseService(),
            Notify = _ => { },
        };
        var cat = ActionCatalog.Create(ctx);

        /* ① 「键盘按键」分类存在，且真的是"键盘的所有按键"。
         * 数量用下限而不是精确值：以后键盘表增删键不该连带改断言。 */
        var keyboard = cat.Items.Where(i => i.Category == "键盘按键").ToList();
        Check("「键盘按键」分类存在", keyboard.Count > 0, keyboard.Count.ToString());
        Check("「键盘按键」覆盖整块键盘（>80 个键）", keyboard.Count > 80, keyboard.Count.ToString());

        Check("字母键 A 在「键盘按键」里", keyboard.Any(i => i.Id == "key:41"));
        Check("F5 在「键盘按键」里", keyboard.Any(i => i.Id == "key:74"));
        Check("删除键在「键盘按键」里", keyboard.Any(i => i.Id == "key:2E"));
        Check("小键盘 0 在「键盘按键」里", keyboard.Any(i => i.Id == "key:60"));

        // 鼠标键与纯修饰键不该混进来：前者归「鼠标功能」，后者单独发没意义
        var mouseIds = new[] { "key:01", "key:02", "key:04", "key:05", "key:06" };
        Check("「键盘按键」里没有鼠标键", keyboard.All(i => !mouseIds.Contains(i.Id)),
            string.Join(", ", keyboard.Where(i => mouseIds.Contains(i.Id)).Select(i => i.Id)));
        Check("「键盘按键」里没有单独的 Ctrl", keyboard.All(i => i.Id != "key:A2" && i.Id != "key:11"));
        Check("「键盘按键」里有单独的 Win",
            keyboard.Any(i => i.Id == "key:5B") && keyboard.Any(i => i.Id == "key:5C"));

        // 每条都要能在键帽上显示（长键名靠短名压到 5 字内）
        var tooLong = keyboard.Where(i => i.KeycapTitle.Length is 0 or > 5).ToList();
        Check("「键盘按键」每条键帽都够短", tooLong.Count == 0,
            string.Join(", ", tooLong.Take(3).Select(i => $"{i.Title}→{i.KeycapTitle}")));

        /* ② 鼠标这一组：名字是「鼠标功能」，中键与两个侧键都在。 */
        Check("分类叫「鼠标功能」", cat.Items.Any(i => i.Category == "鼠标功能"));
        Check("旧的「鼠标」分类已改名（没有残留）", cat.Items.All(i => i.Category != "鼠标"),
            string.Join(", ", cat.Items.Where(i => i.Category == "鼠标").Select(i => i.Id).Take(3)));

        foreach (string id in new[] { "clickLeft", "clickRight", "clickMiddle", "clickX1", "clickX2",
                                      "wheelLeft", "wheelRight" })
        {
            var action = cat.Get(id);
            Check($"鼠标动作 {id} 存在", action != null, "");
            Check($"鼠标动作 {id} 在「鼠标功能」分类", action?.Category == "鼠标功能", action?.Category ?? "null");
        }

        // 中键/侧键必须真的能发出鼠标事件（走 InputSender.Tap 的鼠标分支）
        var taps = new List<int>();
        try
        {
            InputPlus.Core.Input.InputSender.SenderForTest = (vk, _) => taps.Add(vk);
            cat.Invoke("clickMiddle", "");
            cat.Invoke("clickX1", "");
            cat.Invoke("clickX2", "");
        }
        finally
        {
            InputPlus.Core.Input.InputSender.SenderForTest = null;
        }
        Check("点中键发出 0x04", taps.Count >= 1 && taps[0] == 0x04,
            string.Join(",", taps.Select(v => v.ToString("X2"))));
        Check("点侧键 1 发出 0x05", taps.Contains(0x05), string.Join(",", taps.Select(v => v.ToString("X2"))));
        Check("点侧键 2 发出 0x06", taps.Contains(0x06), string.Join(",", taps.Select(v => v.ToString("X2"))));

        /* ③ 滚轮左右拨：Windows 没有现成的 VK，这里用 0x0A / 0x0B 当内部键码。
         * 名字、反查、鼠标判定三者必须一致，否则键帽显示出来是 "0x0A"。 */
        Check("滚轮键：wheelLeft 有名字", InputPlus.Core.Input.KeyName.NameOf(0x0A) == "wheelLeft", InputPlus.Core.Input.KeyName.NameOf(0x0A) ?? "null");
        Check("滚轮键：wheelRight 有名字", InputPlus.Core.Input.KeyName.NameOf(0x0B) == "wheelRight", InputPlus.Core.Input.KeyName.NameOf(0x0B) ?? "null");
        Check("滚轮键：反查一致",
            InputPlus.Core.Input.KeyName.VkOf("wheelLeft") == 0x0A && InputPlus.Core.Input.KeyName.VkOf("wheelRight") == 0x0B);
        Check("滚轮键：算鼠标键", InputPlus.Core.Input.InputDevices.IsMouseButton(0x0A));
        Check("滚轮键：算鼠标发送目标", InputPlus.Core.Input.InputSender.IsMouseVk(0x0B));

        /* ④ CategoryOf：动作 ID → 分类（中文原文）。
         *
         * 这是「筛选跟步骤走」（宏动作面板 v1.9.26）的地基：宏步骤回填时要把分类
         * 挪到动作所属的那一类，靠的就是它。三条必须成立：
         *   · 与目录里那份 Categories 完全一致（静态表和实例目录不许分家）；
         *   · 返回**原文**，不是译文（分类是身份，翻了就对不上）；
         *   · 查不到 / 空 id → null（调用方据此判断"动作已消失"，别瞎猜分类）。
         * 在这里验而不是在宏面板那组验：这里手上就有真目录，静态表刚被填过。 */
        var mismatched = cat.Items
            .Where(i => !string.Equals(ActionCatalog.CategoryOf(i.Id), i.Category, StringComparison.Ordinal))
            .Take(3)
            .Select(i => $"{i.Id}:{ActionCatalog.CategoryOf(i.Id)}≠{i.Category}")
            .ToList();
        Check("CategoryOf：每条动作都能查到分类，且与目录一致", mismatched.Count == 0,
            string.Join(", ", mismatched));

        CheckEqual("CategoryOf：返回中文原文（不翻）", ActionCatalog.CategoryOf("winSnapLeft"), "窗口功能");
        Check("CategoryOf：查不到的动作 → null",
            ActionCatalog.CategoryOf("根本没有这个动作") == null);
        Check("CategoryOf：空 / 空白 id → null",
            ActionCatalog.CategoryOf(null) == null && ActionCatalog.CategoryOf("   ") == null);
        Check("CategoryOf：大小写不敏感（配置里手写的 Id 也能查）",
            ActionCatalog.CategoryOf("WINPIN") == ActionCatalog.CategoryOf("winPin"));
    }
}
