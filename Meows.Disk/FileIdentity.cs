using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Meows.Disk;

/// <summary>
/// Which file a path leads to, rather than what it is called. One file can be reached by a short
/// name, through a junction or by a second hard link, and then looks exactly like a copy of itself.
/// </summary>
public static class FileIdentity
{
    private const int FileIdInfo = 18;

    [StructLayout(LayoutKind.Sequential)]
    private struct Id
    {
        public ulong Volume;
        public ulong Low;
        public ulong High;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out Id id, int size);

    /// <summary>The same text for every path to one file, or null when Windows does not say.</summary>
    public static string? Of(string path)
    {
        if (!OperatingSystem.IsWindows())
            return null;
        try
        {
            using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return GetFileInformationByHandleEx(file, FileIdInfo, out var id, Marshal.SizeOf<Id>()) && (id.Low | id.High) != 0
                ? $"{id.Volume:X}-{id.High:X}-{id.Low:X}"
                : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>A file kept only in the cloud: opening it downloads it.</summary>
    public static bool IsCloudOnly(FileInfo file) =>
        (file.Attributes & (FileAttributes.Offline | (FileAttributes)0x00040000 | (FileAttributes)0x00400000)) != 0;
}
