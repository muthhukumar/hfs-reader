using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace HfsReader.Helper;

internal static partial class Native
{
    public const uint GenericRead = 0x80000000, GenericWrite = 0x40000000, ShareAll = 7, OpenExisting = 3, WriteThrough = 0x80000000;
    public const uint GetDriveLayoutEx = 0x00070050, GetLengthInfo = 0x0007405C, GetGeometry = 0x00070000, StorageQueryProperty = 0x002D1400, GetVolumeDiskExtents = 0x00560000, GetDeviceNumber = 0x002D1080;

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sec, uint disposition, uint flags, IntPtr template);
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool DeviceIoControl(SafeFileHandle h, uint code, void* input, int inSize, void* output, int outSize, out int returned, IntPtr overlapped);
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);

    public static SafeFileHandle Open(string path, uint access, uint flags = 0) => CreateFile(path, access, ShareAll, IntPtr.Zero, OpenExisting, flags, IntPtr.Zero);

    public static unsafe byte[]? Ioctl(SafeFileHandle h, uint code, byte[]? input, int outSize)
    {
        var o = new byte[outSize];
        fixed (byte* pi = input) fixed (byte* po = o)
            return DeviceIoControl(h, code, pi, input?.Length ?? 0, po, outSize, out int n, IntPtr.Zero) ? o[..n] : null;
    }

    // ---- safe removal ----
    [StructLayout(LayoutKind.Sequential)] public struct DevInfoData { public int Size; public Guid Class; public uint DevInst; public IntPtr Reserved; }
    [StructLayout(LayoutKind.Sequential)] public struct InterfaceData { public int Size; public Guid Class; public int Flags; public IntPtr Reserved; }
    [DllImport("setupapi.dll", SetLastError = true)] private static extern IntPtr SetupDiGetClassDevsW(ref Guid g, IntPtr e, IntPtr w, int flags);
    [DllImport("setupapi.dll", SetLastError = true)] private static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr info, ref Guid g, int index, ref InterfaceData data);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr set, ref InterfaceData data, IntPtr detail, int size, out int needed, ref DevInfoData info);
    [DllImport("setupapi.dll")] private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DllImport("cfgmgr32.dll")] private static extern int CM_Get_Parent(out uint parent, uint inst, int flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Request_Device_EjectW(uint inst, out int veto, System.Text.StringBuilder name, int length, int flags);

    /// <summary>Same as Windows' "Safely remove hardware". Returns false if something still uses the disk.</summary>
    public static bool Eject(int disk)
    {
        var g = new Guid("53f56307-b6bf-11d0-94f2-00a0c91efb8b"); // disk interfaces
        IntPtr set = SetupDiGetClassDevsW(ref g, IntPtr.Zero, IntPtr.Zero, 0x12);
        if (set == new IntPtr(-1)) return false;
        try
        {
            for (int i = 0; ; i++)
            {
                var d = new InterfaceData { Size = Marshal.SizeOf<InterfaceData>() };
                if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref g, i, ref d)) return false;
                var info = new DevInfoData { Size = Marshal.SizeOf<DevInfoData>() };
                SetupDiGetDeviceInterfaceDetailW(set, ref d, IntPtr.Zero, 0, out int need, ref info);
                IntPtr buf = Marshal.AllocHGlobal(need);
                try
                {
                    Marshal.WriteInt32(buf, 8);
                    if (!SetupDiGetDeviceInterfaceDetailW(set, ref d, buf, need, out _, ref info)) continue;
                    using (var h = Open(Marshal.PtrToStringUni(buf + 4)!, 0))
                    {
                        if (h.IsInvalid || Ioctl(h, GetDeviceNumber, null, 12) is not { Length: 12 } n || BitConverter.ToInt32(n, 4) != disk) continue;
                    }
                    if (CM_Get_Parent(out uint parent, info.DevInst, 0) != 0) return false;
                    for (int attempt = 0; attempt < 3; attempt++)
                    {
                        if (CM_Request_Device_EjectW(parent, out int veto, new System.Text.StringBuilder(260), 260, 0) == 0 && veto == 0) return true;
                        Thread.Sleep(400);
                    }
                    return false;
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
    }

    public static Exception LastError(string what) => new Hfs.Core.HfsException(what, new Win32Exception(Marshal.GetLastPInvokeError()));
}
