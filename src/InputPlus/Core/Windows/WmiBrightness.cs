using System;
using System.Runtime.InteropServices;

namespace InputPlus.Core.Windows;

/// <summary>
/// 自带的轻量 WMI 客户端：只做两件事 —— 读 <c>WmiMonitorBrightness.CurrentBrightness</c>、
/// 调 <c>WmiMonitorBrightnessMethods.WmiSetBrightness</c>。
///
/// 亮度只是两条固定查询，发版物里没必要为此背上一整包外部托管 WMI 组件及其许可文本。
/// 这里直接声明 Windows 自带的 WMI COM 接口（CLSID_WbemLocator）并按虚表顺序调用，
/// 不依赖任何额外程序集。
/// </summary>
internal static class WmiBrightness
{
    private const string Scope = @"root\wmi";
    private const string QueryState = "SELECT CurrentBrightness FROM WmiMonitorBrightness";
    private const string QueryMethods = "SELECT * FROM WmiMonitorBrightnessMethods";
    private const int QueryForward = 0x30; // RETURN_IMMEDIATELY | FORWARD_ONLY
    private const int WaitInfinite = -1;

    private static readonly Guid ClsidWbemLocator = new("4590F811-1D3A-11D0-891F-00AA004B2E24");

    internal static int ReadBrightness(out string error)
    {
        error = "";
        IWbemServices? services = null;
        IEnumWbemClassObject? enumerator = null;
        try
        {
            services = Connect();
            int hr = services.ExecQuery("WQL", QueryState, QueryForward, IntPtr.Zero, out enumerator);
            if (hr != 0 || enumerator == null)
            {
                error = "WMI 查询亮度失败（0x" + hr.ToString("X8") + "）";
                return -1;
            }

            hr = enumerator.Next(WaitInfinite, 1, out IWbemClassObject? item, out uint returned);
            while (hr == 0 && returned == 1 && item != null)
            {
                if (item.Get("CurrentBrightness", 0, out object? value, out _, out _) == 0 && value != null)
                {
                    int result = Convert.ToInt32(value);
                    Release(item);
                    return result;
                }
                Release(item);
                hr = enumerator.Next(WaitInfinite, 1, out item, out returned);
            }

            error = "WMI 没有返回亮度实例";
            return -1;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return -1;
        }
        finally
        {
            Release(enumerator);
            Release(services);
        }
    }

    internal static bool WriteBrightness(byte percent, out string error)
    {
        error = "";
        IWbemServices? services = null;
        IEnumWbemClassObject? enumerator = null;
        try
        {
            services = Connect();
            int hr = services.ExecQuery("WQL", QueryMethods, QueryForward, IntPtr.Zero, out enumerator);
            if (hr != 0 || enumerator == null)
            {
                error = "WMI 查询亮度方法失败（0x" + hr.ToString("X8") + "）";
                return false;
            }

            bool any = false;
            hr = enumerator.Next(WaitInfinite, 1, out IWbemClassObject? methodClass, out uint returned);
            while (hr == 0 && returned == 1 && methodClass != null)
            {
                try
                {
                    string path = methodClass.Get("__PATH", 0, out object? rawPath, out _, out _) == 0 && rawPath is string p
                        ? p : "";
                    if (path.Length == 0)
                    {
                        error = "WMI 实例缺少 __PATH";
                    }
                    else if (SetOnInstance(services, methodClass, path, percent, out string setError))
                    {
                        any = true;
                    }
                    else if (setError.Length > 0)
                    {
                        error = setError;
                    }
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                }
                finally
                {
                    Release(methodClass);
                }

                hr = enumerator.Next(WaitInfinite, 1, out methodClass, out returned);
            }

            if (!any && error.Length == 0) error = "WMI 没有可写亮度的实例";
            return any;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            Release(enumerator);
            Release(services);
        }
    }

    private static bool SetOnInstance(IWbemServices services, IWbemClassObject methodClass,
        string objectPath, byte percent, out string error)
    {
        error = "";
        IWbemClassObject? inputSignature = null;
        IWbemClassObject? outputSignature = null;
        IWbemClassObject? input = null;
        IWbemClassObject? output = null;
        IWbemClassObject? callResult = null;
        try
        {
            int hr = methodClass.GetMethod("WmiSetBrightness", 0, out inputSignature, out outputSignature);
            if (hr != 0 || inputSignature == null)
            {
                error = "WMI 取不到 WmiSetBrightness 方法签名";
                return false;
            }
            hr = inputSignature.SpawnInstance(0, out input);
            if (hr != 0 || input == null)
            {
                error = "WMI 无法创建方法入参";
                return false;
            }

            /* WmiSetBrightness(TimeoutSeconds, Brightness)。 */
            object? timeout = 1;
            hr = input.Put("Timeout", 0, ref timeout, 3 /* VT_I4 */);
            if (hr != 0) { error = "WMI 写入 Timeout 入参失败"; return false; }
            object? brightness = (byte)percent;
            hr = input.Put("Brightness", 0, ref brightness, 17 /* VT_UI1 */);
            if (hr != 0) { error = "WMI 写入 Brightness 入参失败"; return false; }

            hr = services.ExecMethod(objectPath, "WmiSetBrightness", 0, IntPtr.Zero, input, out output, out callResult);
            if (hr != 0)
            {
                error = "WMI 执行 WmiSetBrightness 失败（0x" + hr.ToString("X8") + "）";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            Release(callResult);
            Release(output);
            Release(input);
            Release(inputSignature);
            Release(outputSignature);
        }
    }

    private static IWbemServices Connect()
    {
        Type locatorType = Type.GetTypeFromCLSID(ClsidWbemLocator, throwOnError: true)!;
        object locatorObject = Activator.CreateInstance(locatorType)!;
        try
        {
            var locator = (IWbemLocator)locatorObject;
            int hr = locator.ConnectServer(Scope, null, null, null, 0, null, IntPtr.Zero, out IWbemServices? services);
            if (hr != 0 || services == null) Marshal.ThrowExceptionForHR(hr);
            return services!;
        }
        finally
        {
            Release(locatorObject);
        }
    }

    private static void Release(object? com)
    {
        if (com == null) return;
        try
        {
            if (Marshal.IsComObject(com)) Marshal.FinalReleaseComObject(com);
        }
        catch { }
    }

    /* ── WMI COM 接口（按 wbemcli.h 虚表顺序声明） ── */

    [ComImport, Guid("DC12A687-737F-11CF-884D-00AA004B2E24"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWbemLocator
    {
        [PreserveSig]
        int ConnectServer(
            [MarshalAs(UnmanagedType.BStr)] string networkResource,
            [MarshalAs(UnmanagedType.BStr)] string? user,
            [MarshalAs(UnmanagedType.BStr)] string? password,
            [MarshalAs(UnmanagedType.BStr)] string? locale,
            int securityFlags,
            [MarshalAs(UnmanagedType.BStr)] string? authority,
            IntPtr ctx,
            [MarshalAs(UnmanagedType.Interface)] out IWbemServices? services);
    }

    [ComImport, Guid("9556DC99-828C-11CF-A37E-00AA003240C7"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWbemServices
    {
        [PreserveSig] int OpenNamespace(IntPtr a, IntPtr b, IntPtr c, IntPtr d, IntPtr e);
        [PreserveSig] int CancelAsyncCall(IntPtr a);
        [PreserveSig] int QueryObjectSink(IntPtr a, IntPtr b);
        [PreserveSig] int GetObject(IntPtr a, IntPtr b, IntPtr c, IntPtr d, IntPtr e);
        [PreserveSig] int GetObjectAsync(IntPtr a, IntPtr b, IntPtr c, IntPtr d);
        [PreserveSig] int PutClass(IntPtr a, IntPtr b, IntPtr c, IntPtr d);
        [PreserveSig] int PutClassAsync(IntPtr a, IntPtr b, IntPtr c, IntPtr d);
        [PreserveSig] int DeleteClass(IntPtr a, IntPtr b, IntPtr c, IntPtr d);
        [PreserveSig] int DeleteClassAsync(IntPtr a, IntPtr b, IntPtr c, IntPtr d);
        [PreserveSig] int CreateClassEnum(IntPtr a, IntPtr b, IntPtr c, IntPtr d, IntPtr e);
        [PreserveSig] int CreateClassEnumAsync(IntPtr a, IntPtr b, IntPtr c, IntPtr d, IntPtr e);
        [PreserveSig] int PutInstance(IntPtr a, IntPtr b, IntPtr c, IntPtr d);
        [PreserveSig] int PutInstanceAsync(IntPtr a, IntPtr b, IntPtr c, IntPtr d);
        [PreserveSig] int DeleteInstance(IntPtr a, IntPtr b, IntPtr c, IntPtr d);
        [PreserveSig] int DeleteInstanceAsync(IntPtr a, IntPtr b, IntPtr c, IntPtr d);
        [PreserveSig] int CreateInstanceEnum(IntPtr a, IntPtr b, IntPtr c, IntPtr d, IntPtr e);
        [PreserveSig] int CreateInstanceEnumAsync(IntPtr a, IntPtr b, IntPtr c, IntPtr d, IntPtr e);

        [PreserveSig]
        int ExecQuery(
            [MarshalAs(UnmanagedType.BStr)] string queryLanguage,
            [MarshalAs(UnmanagedType.BStr)] string query,
            int flags,
            IntPtr ctx,
            [MarshalAs(UnmanagedType.Interface)] out IEnumWbemClassObject? enumerator);

        [PreserveSig] int ExecQueryAsync(IntPtr a, IntPtr b, IntPtr c, IntPtr d, IntPtr e);
        [PreserveSig] int ExecNotificationQuery(IntPtr a, IntPtr b, IntPtr c, IntPtr d, IntPtr e);
        [PreserveSig] int ExecNotificationQueryAsync(IntPtr a, IntPtr b, IntPtr c, IntPtr d, IntPtr e);

        [PreserveSig]
        int ExecMethod(
            [MarshalAs(UnmanagedType.BStr)] string objectPath,
            [MarshalAs(UnmanagedType.BStr)] string methodName,
            int flags,
            IntPtr ctx,
            [MarshalAs(UnmanagedType.Interface)] IWbemClassObject inParams,
            [MarshalAs(UnmanagedType.Interface)] out IWbemClassObject? outParams,
            [MarshalAs(UnmanagedType.Interface)] out IWbemClassObject? callResult);
    }

    [ComImport, Guid("027947E1-D731-11CE-A357-000000000001"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEnumWbemClassObject
    {
        [PreserveSig] int Reset();
        [PreserveSig]
        int Next(
            int timeoutMs,
            uint count,
            [MarshalAs(UnmanagedType.Interface)] out IWbemClassObject? obj,
            out uint returned);
        [PreserveSig] int NextAsync(IntPtr a, IntPtr b);
        [PreserveSig] int Clone(IntPtr a);
        [PreserveSig] int Skip(int timeoutMs, uint count, out uint skipped);
    }

    [ComImport, Guid("DC12A681-737F-11CF-884D-00AA004B2E24"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWbemClassObject
    {
        [PreserveSig] int GetQualifierSet(IntPtr a);
        [PreserveSig]
        int Get(
            [MarshalAs(UnmanagedType.LPWStr)] string name,
            int flags,
            [MarshalAs(UnmanagedType.Struct)] out object? value,
            out int type,
            out int flavor);
        [PreserveSig]
        int Put(
            [MarshalAs(UnmanagedType.LPWStr)] string name,
            int flags,
            [MarshalAs(UnmanagedType.Struct)] ref object? value,
            int type);
        [PreserveSig] int Delete([MarshalAs(UnmanagedType.LPWStr)] string name, int flags);
        [PreserveSig] int GetNames(IntPtr a, int b, IntPtr c, IntPtr d);
        [PreserveSig] int BeginEnumeration(int flags);
        [PreserveSig] int Next(IntPtr a, IntPtr b, IntPtr c, IntPtr d, IntPtr e);
        [PreserveSig] int EndEnumeration();
        [PreserveSig] int GetPropertyQualifierSet(IntPtr a, IntPtr b);
        [PreserveSig] int GetObjectText(int flags, IntPtr text);
        [PreserveSig] int SpawnDerivedClass(int flags, IntPtr newClass);
        [PreserveSig]
        int SpawnInstance(int flags, [MarshalAs(UnmanagedType.Interface)] out IWbemClassObject? instance);
        [PreserveSig] int CompareTo(int flags, IntPtr other);
        [PreserveSig] int GetPropertyOrigin(IntPtr a, IntPtr b);
        [PreserveSig] int InheritsFrom(IntPtr a);
        [PreserveSig]
        int GetMethod(
            [MarshalAs(UnmanagedType.LPWStr)] string name,
            int flags,
            [MarshalAs(UnmanagedType.Interface)] out IWbemClassObject? inSignature,
            [MarshalAs(UnmanagedType.Interface)] out IWbemClassObject? outSignature);
        [PreserveSig] int PutMethod(IntPtr a, int b, IntPtr c, IntPtr d);
        [PreserveSig] int DeleteMethod(IntPtr a, int b);
        [PreserveSig] int BeginMethodEnumeration(int flags);
        [PreserveSig] int NextMethod(IntPtr a, IntPtr b, IntPtr c);
        [PreserveSig] int EndMethodEnumeration();
        [PreserveSig] int GetMethodQualifierSet(IntPtr a, IntPtr b);
        [PreserveSig] int GetMethodOrigin(IntPtr a, IntPtr b);
    }
}
