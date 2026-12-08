using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace HantekUsb;

public record UsbDevice(string InstanceId, string Name, string Service, string Driver, uint Status, uint Problem, string[] Paths)
{
    public override string ToString() => $"{Name} — {Service} — {InstanceId}";
}
public static class Devices
{
    public static List<UsbDevice> Find()
    {
        var result = new List<UsbDevice>();
        nint set = Native.SetupDiGetClassDevsW(0, "USB", 0, 6); // PRESENT | ALLCLASSES
        if (set == -1) throw new Win32Exception();
        try
        {
            for (uint i = 0; ; i++)
            {
                var info = Native.Info.Create();
                if (!Native.SetupDiEnumDeviceInfo(set, i, ref info))
                {
                    if (Marshal.GetLastWin32Error() == 259) break;
                    throw new Win32Exception();
                }
                string id = Native.Instance(set, ref info);
                if (!id.Contains("VID_049F&PID_505A", StringComparison.OrdinalIgnoreCase)) continue;
                string service = Property(set, ref info, 4);
                string name = Property(set, ref info, 12);
                if (name.Length == 0) name = Property(set, ref info, 0);
                string driver = Property(set, ref info, 9);
                uint status = 0, problem = 0;
                uint cr = Native.CM_Get_DevNode_Status(out status, out problem, info.DevInst, 0);
                if (cr != 0) problem = 0xFFFFFFFF;
                var paths = new List<string>();
                using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\" + id + @"\Device Parameters");
                var guids = new List<string>();
                if (key?.GetValue("DeviceInterfaceGUIDs") is string[] many) guids.AddRange(many);
                if (key?.GetValue("DeviceInterfaceGUID") is string one) guids.Add(one);
                foreach (string s in guids.Distinct())
                    if (Guid.TryParse(s, out var guid)) paths.AddRange(FindPaths(guid, id));
                result.Add(new(id, name, service, driver, status, problem, paths.Distinct().ToArray()));
            }
        }
        finally { Native.SetupDiDestroyDeviceInfoList(set); }
        return result;
    }
    static string Property(nint set, ref Native.Info info, uint property)
    {
        byte[] bytes = new byte[4096];
        return Native.SetupDiGetDeviceRegistryPropertyW(set, ref info, property, out _, bytes, (uint)bytes.Length, out _)
            ? Encoding.Unicode.GetString(bytes).TrimEnd('\0') : "";
    }
    static List<string> FindPaths(Guid guid, string instance)
    {
        List<string> paths = [];
        nint set = Native.SetupDiGetClassDevsGuid(ref guid, null, 0, 18); // PRESENT | DEVICEINTERFACE
        if (set == -1) throw new Win32Exception();
        try
        {
            for (uint i = 0; ; i++)
            {
                var data = Native.InterfaceData.Create();
                if (!Native.SetupDiEnumDeviceInterfaces(set, 0, ref guid, i, ref data))
                {
                    if (Marshal.GetLastWin32Error() == 259) break;
                    throw new Win32Exception();
                }
                Native.SetupDiGetDeviceInterfaceDetailW(set, ref data, 0, 0, out uint size, 0);
                nint detail = Marshal.AllocHGlobal((int)size);
                try
                {
                    Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);
                    var info = Native.Info.Create();
                    if (!Native.SetupDiGetDeviceInterfaceDetailInfo(set, ref data, detail, size, out _, ref info)) throw new Win32Exception();
                    if (Native.Instance(set, ref info).Equals(instance, StringComparison.OrdinalIgnoreCase))
                        paths.Add(Marshal.PtrToStringUni(detail + 4)!);
                }
                finally { Marshal.FreeHGlobal(detail); }
            }
        }
        finally { Native.SetupDiDestroyDeviceInfoList(set); }
        return paths;
    }
}
public sealed class WinUsbTransport : ITransport
{
    readonly SafeFileHandle file;
    nint usb;
    public WinUsbTransport(UsbDevice device)
    {
        if (device.Problem != 0) throw new IOException($"Ошибка устройства Windows: код {device.Problem}.");
        if (!device.Service.Equals("WinUSB", StringComparison.OrdinalIgnoreCase))
            throw new IOException($"Установлен драйвер «{device.Service}». Этот прототип передаёт данные только через WinUSB. Официальный DSO505A обнаруживается, но его транспорт не реализован. См. README.");
        if (device.Paths.Length == 0) throw new IOException("WinUSB найден, но DeviceInterfaceGUIDs отсутствуют. Переустановите WinUSB для выбранного прибора с регистрацией интерфейса (например, Zadig).");
        if (device.Paths.Length != 1) throw new IOException("Найдено несколько USB-интерфейсов. Автоматический выбор запрещён; сохраните диагностику для анализа.");
        file = Native.CreateFileW(device.Paths[0], 0xC0000000, 3, 0, 3, 0x40000000, 0);
        if (file.IsInvalid) { int error = Marshal.GetLastWin32Error(); file.Dispose(); throw new Win32Exception(error, "Не удалось открыть USB-интерфейс."); }
        try
        {
            if (!Native.WinUsb_Initialize(file, out usb)) throw new Win32Exception();
            if (!Native.WinUsb_QueryInterfaceSettings(usb, 0, out var descriptor)) throw new Win32Exception();
            var pipes = new List<byte>();
            for (byte i = 0; i < descriptor.NumEndpoints; i++)
            {
                if (!Native.WinUsb_QueryPipe(usb, 0, i, out var pipe)) throw new Win32Exception();
                if (pipe.Type == 2) pipes.Add(pipe.Id);
            }
            if (!pipes.Contains(0x02) || !pipes.Contains(0x81)) throw new IOException("USB endpoints не совпадают с профилем DSO5102P (OUT 02 / IN 81).");
            uint timeout = 500;
            foreach (byte pipe in new byte[] { 0x02, 0x81 })
                if (!Native.WinUsb_SetPipePolicy(usb, pipe, 3, 4, ref timeout)) throw new Win32Exception();
            if (!Native.WinUsb_FlushPipe(usb, 0x81)) throw new Win32Exception();
        }
        catch { Dispose(); throw; }
    }
    public void Write(byte[] bytes)
    {
        if (!Native.WinUsb_WritePipe(usb, 0x02, bytes, (uint)bytes.Length, out uint written, 0)) throw new Win32Exception();
        if (written != bytes.Length) throw new IOException("Неполная запись USB.");
    }
    public byte[] Read()
    {
        byte[] bytes = new byte[65536];
        if (!Native.WinUsb_ReadPipe(usb, 0x81, bytes, (uint)bytes.Length, out uint count, 0))
        {
            int error = Marshal.GetLastWin32Error();
            if (error == 121) return [];
            throw new Win32Exception(error);
        }
        return bytes[..(int)count];
    }
    public void Dispose()
    {
        if (usb != 0) { Native.WinUsb_Free(usb); usb = 0; }
        file.Dispose();
    }
}
internal static class Native
{
    [StructLayout(LayoutKind.Sequential)] internal struct Info
    {
        public uint Size; public Guid ClassGuid; public uint DevInst; public nuint Reserved;
        public static Info Create() => new() { Size = (uint)Marshal.SizeOf<Info>() };
    }
    [StructLayout(LayoutKind.Sequential)] internal struct InterfaceData
    {
        public uint Size; public Guid Guid; public uint Flags; public nuint Reserved;
        public static InterfaceData Create() => new() { Size = (uint)Marshal.SizeOf<InterfaceData>() };
    }
    [StructLayout(LayoutKind.Sequential, Pack = 1)] internal struct Descriptor
    {
        public byte Length, Type, Number, Alternate, NumEndpoints, Class, SubClass, Protocol, String;
    }
    [StructLayout(LayoutKind.Sequential)] internal struct Pipe { public int Type; public byte Id; public ushort MaxPacket; public byte Interval; }
    internal static string Instance(nint set, ref Info info)
    {
        var s = new StringBuilder(1024);
        if (!SetupDiGetDeviceInstanceIdW(set, ref info, s, 1024, out _)) throw new Win32Exception();
        return s.ToString();
    }
    [DllImport("setupapi.dll", CharSet=CharSet.Unicode, SetLastError=true)] internal static extern nint SetupDiGetClassDevsW(nint guid, string enumerator, nint parent, uint flags);
    [DllImport("setupapi.dll", EntryPoint="SetupDiGetClassDevsW", CharSet=CharSet.Unicode, SetLastError=true)] internal static extern nint SetupDiGetClassDevsGuid(ref Guid guid, string? enumerator, nint parent, uint flags);
    [DllImport("setupapi.dll", SetLastError=true)] internal static extern bool SetupDiEnumDeviceInfo(nint set, uint index, ref Info info);
    [DllImport("setupapi.dll", CharSet=CharSet.Unicode, SetLastError=true)] internal static extern bool SetupDiGetDeviceInstanceIdW(nint set, ref Info info, StringBuilder id, uint size, out uint required);
    [DllImport("setupapi.dll", SetLastError=true)] internal static extern bool SetupDiGetDeviceRegistryPropertyW(nint set, ref Info info, uint property, out uint type, byte[] buffer, uint size, out uint required);
    [DllImport("setupapi.dll")] internal static extern bool SetupDiDestroyDeviceInfoList(nint set);
    [DllImport("setupapi.dll", SetLastError=true)] internal static extern bool SetupDiEnumDeviceInterfaces(nint set, nint info, ref Guid guid, uint index, ref InterfaceData data);
    [DllImport("setupapi.dll", SetLastError=true)] internal static extern bool SetupDiGetDeviceInterfaceDetailW(nint set, ref InterfaceData data, nint detail, uint size, out uint required, nint info);
    [DllImport("setupapi.dll", EntryPoint="SetupDiGetDeviceInterfaceDetailW", SetLastError=true)] internal static extern bool SetupDiGetDeviceInterfaceDetailInfo(nint set, ref InterfaceData data, nint detail, uint size, out uint required, ref Info info);
    [DllImport("cfgmgr32.dll")] internal static extern uint CM_Get_DevNode_Status(out uint status, out uint problem, uint devinst, uint flags);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] internal static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint creation, uint flags, nint template);
    [DllImport("winusb.dll", SetLastError=true)] internal static extern bool WinUsb_Initialize(SafeFileHandle file, out nint usb);
    [DllImport("winusb.dll")] internal static extern bool WinUsb_Free(nint usb);
    [DllImport("winusb.dll", SetLastError=true)] internal static extern bool WinUsb_QueryInterfaceSettings(nint usb, byte alternate, out Descriptor descriptor);
    [DllImport("winusb.dll", SetLastError=true)] internal static extern bool WinUsb_QueryPipe(nint usb, byte alternate, byte index, out Pipe pipe);
    [DllImport("winusb.dll", SetLastError=true)] internal static extern bool WinUsb_SetPipePolicy(nint usb, byte pipe, uint policy, uint length, ref uint value);
    [DllImport("winusb.dll", SetLastError=true)] internal static extern bool WinUsb_FlushPipe(nint usb, byte pipe);
    [DllImport("winusb.dll", SetLastError=true)] internal static extern bool WinUsb_ReadPipe(nint usb, byte pipe, [Out] byte[] bytes, uint length, out uint transferred, nint overlapped);
    [DllImport("winusb.dll", SetLastError=true)] internal static extern bool WinUsb_WritePipe(nint usb, byte pipe, byte[] bytes, uint length, out uint transferred, nint overlapped);
}
