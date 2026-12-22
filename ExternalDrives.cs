using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DriveTextSearch;

/// <summary>
/// USB hard drives and SSDs report themselves as "local disk", like the one inside the computer.
/// Asking the drive how it is connected tells them apart. Doesn't need administrator rights.
/// </summary>
internal static class ExternalDrives
{
    private const uint IoctlStorageQueryProperty = 0x002D1400;
    private const int BusTypeOffset = 28; // in STORAGE_DEVICE_DESCRIPTOR
    private const int BusFirewire = 4, BusUsb = 7, BusSdCard = 12;

    /// <param name="root">A drive root such as "E:\".</param>
    public static bool IsExternal(string root)
    {
        try
        {
            using var handle = CreateFileW(@"\\.\" + root.TrimEnd('\\'), 0, FileShare.ReadWrite, 0, FileMode.Open, 0, 0);
            if (handle.IsInvalid) return false;

            var query = new byte[12]; // STORAGE_PROPERTY_QUERY: StorageDeviceProperty, PropertyStandardQuery
            var result = new byte[1024];
            return DeviceIoControl(handle, IoctlStorageQueryProperty, query, query.Length, result, result.Length, out int length, 0)
                && length >= BusTypeOffset + 4
                && BitConverter.ToInt32(result, BusTypeOffset) is BusUsb or BusFirewire or BusSdCard;
        }
        catch (Exception)
        {
            return false; // "Show all drives" still lists it
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, FileShare share, nint security,
        FileMode mode, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[] input, int inputSize,
        byte[] output, int outputSize, out int returned, nint overlapped);
}
