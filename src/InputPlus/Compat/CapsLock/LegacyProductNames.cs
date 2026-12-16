using System;

namespace InputPlus.Compat.CapsLock;

/// <summary>
/// 旧版产品的历史命名（产品名 / 环境变量 / 自启项 / 备份前缀 / 数据目录）。
/// 全仓唯一出处：核心代码只按「旧位置、旧名称」的语义引用这里，用来一次性把旧数据迁到新名字下；
/// 新数据、新接口一律使用当前产品自己的命名。兼容周期（2 个大版本）结束后整文件可删。
/// </summary>
public static class LegacyProductNames
{
    /// <summary>改名前的数据目录环境变量名。</summary>
    public const string DataDirEnvVar = "CAPSLOCKPLUS_DATA";

    /// <summary>改名前的自启 Run 值名。</summary>
    public static readonly string[] StartupValueNames =
    {
        "KeyboardEnhance", "Input Plus", "CapsLock+", "CapslockPlus", "CapsLockPlus",
        "CLP", "KeyboardEnhancer",
    };

    /// <summary>改名前的备份文件主名前缀（含左括号）。</summary>
    public static readonly string[] BackupStemPrefixes =
    {
        "KeyboardEnhance(", "capslock+(", "capslockplus(",
    };

    /// <summary>改名前的软件目录下数据目录名。</summary>
    public static readonly string[] PortableDataDirNames =
    {
        "KeyboardEnhance Data", "Keyboard Enhance Data", "CapsLockPlus Data",
    };

    /// <summary>改名前的 %LocalAppData% 数据目录名。</summary>
    public static readonly string[] LocalDataDirNames =
    {
        "KeyboardEnhance", "CapsLockPlus",
    };

    /// <summary>读旧的环境变量（没设返回 null）。</summary>
    public static string? DataDirFromLegacyEnv() => Environment.GetEnvironmentVariable(DataDirEnvVar);
}
