using System.Runtime.InteropServices;
using Meows.Disk;
using Microsoft.Win32;

namespace Meows.Plugins.Scent.Services;

/// <summary>Something opened from the desktop, the taskbar or the Start menu, and when last.</summary>
public sealed record Opened(string Target, DateTime When);

/// <summary>
/// When programs were last opened, from the list Explorer keeps for the Start menu. Windows has
/// a better one in Prefetch, but only an administrator may read it. This one knows only what was
/// opened by hand, so a program it does not mention is <em>not known</em>, never <em>never</em>.
/// </summary>
public static class LastOpened
{
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Explorer\UserAssist";

    public static IReadOnlyList<Opened> Read()
    {
        var found = new List<Opened>();
        if (!OperatingSystem.IsWindows())
            return found;
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(Key);
            foreach (var guid in root?.GetSubKeyNames() ?? [])
            {
                using var count = root!.OpenSubKey(guid + @"\Count");
                foreach (var name in count?.GetValueNames() ?? [])
                    if (count!.GetValue(name) is byte[] data && Decode(name, data) is { } opened)
                        found.Add(opened);
            }
        }
        catch (Exception)
        {
            // Not being told is the same as not knowing.
        }
        return found;
    }

    /// <summary>One value: the name in ROT13, the time as a FILETIME at byte 60 of 72.</summary>
    public static Opened? Decode(string name, byte[] data)
    {
        if (data.Length != 72)
            return null;
        var time = BitConverter.ToInt64(data, 60);
        if (time <= 0 || time > DateTime.MaxValue.ToFileTimeUtc())
            return null;
        var target = string.Concat(name.Select(c => c switch
        {
            >= 'a' and <= 'z' => (char)((c - 'a' + 13) % 26 + 'a'),
            >= 'A' and <= 'Z' => (char)((c - 'A' + 13) % 26 + 'A'),
            _ => c,
        }));
        return new Opened(Expand(target), DateTime.FromFileTimeUtc(time).ToLocalTime());
    }

    /// <summary>"{6D809377-…}\WinRAR\WinRAR.exe" with the folder the GUID stands for.</summary>
    private static string Expand(string target)
    {
        var slash = target.IndexOf('\\');
        if (slash < 0 || !Guid.TryParseExact(target[..slash], "B", out var folder) || !OperatingSystem.IsWindows())
            return target;
        try
        {
            return SHGetKnownFolderPath(folder, 0, 0) + target[slash..];
        }
        catch (Exception)
        {
            return target;
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern string SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid id, uint flags, nint token);

    /// <summary>The last time anything in the program's folder was opened, or a shortcut with its name.</summary>
    public static DateTime? Of(InstalledProgram program, IReadOnlyList<Opened> opened)
    {
        var folder = Installed.OwnFolder(program.Location) is { } own ? own + Path.DirectorySeparatorChar : null;
        DateTime? last = null;
        foreach (var one in opened)
        {
            var isIt = folder is not null && one.Target.StartsWith(folder, StringComparison.OrdinalIgnoreCase)
                       || one.Target.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
                       && program.BareName.Length > 0
                       && string.Equals(InstalledProgram.Normalise(Path.GetFileNameWithoutExtension(one.Target)), program.BareName, StringComparison.OrdinalIgnoreCase);
            if (isIt && (last is null || one.When > last))
                last = one.When;
        }
        return last;
    }
}
