using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace Nova.Browser.Recording;

/// <summary>一个可用的录音设备（Id 为 WASAPI 端点 ID，可跨次录制稳定使用）。</summary>
internal sealed record AudioInputDevice(string Id, string Name);

/// <summary>
/// MMDeviceEnumerator 的 COM 类。
/// 必须**全工程只有这一个类型**：CLR 按 GUID 缓存同一 coclass 的 RCW 类型身份，
/// 若另建一个同 GUID 的 [ComImport] 类，第二次 cast 会报
/// 「Unable to cast object of type 'MMDeviceEnumeratorComObject' to type 'MMDeviceEnumeratorComObject'」。
/// </summary>
[ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
internal class MMDeviceEnumeratorComObject { }

/// <summary>
/// 录音设备枚举：给设置页的「麦克风设备」下拉用。
/// 只列 **活动状态** 的 capture 端点；默认设备单独给出名字，便于界面上显示“系统默认（xxx）”。
/// COM 只在工作线程上初始化与释放，不干扰 WPF 的 STA。
/// </summary>
internal static class WasapiDevices
{
    private const int eCapture = 1;
    private const int eConsole = 0;
    private const int DEVICE_STATE_ACTIVE = 0x1;
    private const int STGM_READ = 0;
    private const ushort VT_LPWSTR = 31;

    public static Task<(IReadOnlyList<AudioInputDevice> Devices, string DefaultName)> ListAsync()
        => Task.Run(ListCore);

    /// <summary>按端点 ID 取设备友好名（给 MME 备用通道匹配设备用）；空 ID = 默认设备名，找不到返回空串。</summary>
    public static string NameOf(string? deviceId)
    {
        try
        {
            var (devices, defaultName) = ListAsync().GetAwaiter().GetResult();
            if (string.IsNullOrWhiteSpace(deviceId)) return defaultName;
            foreach (var device in devices)
                if (device.Id == deviceId) return device.Name;
        }
        catch { /* 枚举失败按“没有名字”处理 */ }
        return "";
    }

    private static (IReadOnlyList<AudioInputDevice> Devices, string DefaultName) ListCore()
    {
        var list = new List<AudioInputDevice>();
        var defaultName = "";
        var comInitialized = false;
        try
        {
            Ole32.CoInitializeEx(IntPtr.Zero, 0); // MTA
            comInitialized = true;

            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();

            if (enumerator.GetDefaultAudioEndpoint(eCapture, eConsole, out var defaultDevice) >= 0
                && defaultDevice != null)
            {
                defaultName = FriendlyName(defaultDevice);
                Release(defaultDevice);
            }

            if (enumerator.EnumAudioEndpoints(eCapture, DEVICE_STATE_ACTIVE, out var collection) >= 0
                && collection != null)
            {
                try
                {
                    if (collection.GetCount(out var count) >= 0)
                    {
                        for (uint i = 0; i < count; i++)
                        {
                            if (collection.Item(i, out var device) < 0 || device == null) continue;
                            try
                            {
                                var name = FriendlyName(device);
                                var id = DeviceId(device);
                                if (id.Length > 0 && name.Length > 0) list.Add(new AudioInputDevice(id, name));
                            }
                            finally { Release(device); }
                        }
                    }
                }
                finally { Release(collection); }
            }
        }
        catch { /* 枚举失败按“没有设备”处理，设置页会给出提示 */ }
        finally
        {
            if (comInitialized) { try { Ole32.CoUninitialize(); } catch { } }
        }
        return (list, defaultName);
    }

    private static string FriendlyName(IMMDevice device)
    {
        if (device.OpenPropertyStore(STGM_READ, out var store) < 0 || store == null) return "";
        try
        {
            var key = PKEY_Device_FriendlyName;
            if (store.GetValue(ref key, out var value) < 0) return "";
            try
            {
                return value.vt == VT_LPWSTR && value.p != IntPtr.Zero
                    ? Marshal.PtrToStringUni(value.p) ?? ""
                    : "";
            }
            finally { Ole32.PropVariantClear(ref value); }
        }
        finally { Release(store); }
    }

    private static string DeviceId(IMMDevice device)
        => device.GetId(out var id) >= 0 ? id ?? "" : "";

    private static void Release(object com)
    {
        try { if (Marshal.IsComObject(com)) Marshal.ReleaseComObject(com); } catch { }
    }

    private static readonly PROPERTYKEY PKEY_Device_FriendlyName = new()
    {
        fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"),
        pid = 14,
    };

    // ==================== COM / WASAPI 互操作（仅本文件使用） ====================

    private static class Ole32
    {
        [DllImport("ole32.dll", ExactSpelling = true)]
        public static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

        [DllImport("ole32.dll", ExactSpelling = true)]
        public static extern void CoUninitialize();

        [DllImport("ole32.dll", ExactSpelling = true)]
        public static extern int PropVariantClear(ref PROPVARIANT pvar);
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
        void RegisterEndpointNotificationCallback();
        void UnregisterEndpointNotificationCallback();
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
        [PreserveSig] int OpenPropertyStore(uint access, out IPropertyStore properties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out uint state);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PROPERTYKEY key);
        [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT value);
        [PreserveSig] int SetValue(ref PROPERTYKEY key, ref PROPVARIANT value);
        [PreserveSig] int Commit();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPERTYKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    /// <summary>PROPVARIANT（x64 共 24 字节）：本文件只读 VT_LPWSTR 字符串。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct PROPVARIANT
    {
        public ushort vt;
        public ushort wReserved1;
        public ushort wReserved2;
        public ushort wReserved3;
        public IntPtr p;
        public IntPtr p2;
    }
}
