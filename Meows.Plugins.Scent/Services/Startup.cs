using System.Xml;
using Meows.Disk;
using Microsoft.Win32;

namespace Meows.Plugins.Scent.Services;

public enum StartupKind { User, Machine, UserFolder, CommonFolder, Task, Service }

/// <summary>One thing that starts by itself. <paramref name="Key"/> is its name where it is switched on and off.</summary>
public sealed record StartupEntry(StartupKind Kind, string Key, string Name, string Command, string? Program, bool IsOn)
{
    /// <summary>
    /// Whether it can be switched from here: what is this user's own. The rest needs an
    /// administrator, and Meows is not one.
    /// </summary>
    public bool CanSwitch => Kind is StartupKind.User or StartupKind.UserFolder;
}

/// <summary>
/// What starts with Windows: the Run keys, the Startup folders, tasks set to run at logon, and
/// services set to start on their own. Off means what Task Manager means by it: the entry stays,
/// with a mark beside it that says not to. Nothing is ever deleted.
/// </summary>
public static class Startup
{
    private const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Run32 = @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run";
    private const string Approved = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\";

    public static IReadOnlyList<StartupEntry> Read(Action<string> failed)
    {
        var found = new List<StartupEntry>();
        if (!OperatingSystem.IsWindows())
            return found;

        void Try(string what, Action read)
        {
            // One place that cannot be read is said, and the others are still shown.
            try { read(); } catch (Exception ex) { failed($"{what}: {ex.Message}"); }
        }

        Try("HKCU Run", () => ReadRun(Registry.CurrentUser, Run, "Run", StartupKind.User, found));
        Try("HKLM Run", () => ReadRun(Registry.LocalMachine, Run, "Run", StartupKind.Machine, found));
        Try("HKLM Run32", () => ReadRun(Registry.LocalMachine, Run32, "Run32", StartupKind.Machine, found));
        Try("Startup", () => ReadFolder(Environment.SpecialFolder.Startup, Registry.CurrentUser, StartupKind.UserFolder, found));
        Try("Common Startup", () => ReadFolder(Environment.SpecialFolder.CommonStartup, Registry.LocalMachine, StartupKind.CommonFolder, found));
        Try("Task Scheduler", () => ReadTasks(found));
        Try("Services", () => ReadServices(found));
        return found;
    }

    private static string? ProgramOf(string command)
    {
        var (program, _) = CommandLine.Split(command);
        if (!Path.IsPathFullyQualified(program))
            return null;
        // A 32-bit program that says System32 is given SysWOW64 by Windows.
        var system = Environment.SystemDirectory + Path.DirectorySeparatorChar;
        if (!File.Exists(program) && program.StartsWith(system, StringComparison.OrdinalIgnoreCase))
            program = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SystemX86), program[system.Length..]);
        return File.Exists(program) ? program : null;
    }

    /// <summary>The program behind a file in a Startup folder: itself, or what the shortcut leads to.</summary>
    private static string? Behind(FileInfo file)
    {
        var target = file.Extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase) ? ShellLink.TargetOf(file.FullName) : file.FullName;
        return target is not null && File.Exists(target) ? target : null;
    }

    private static void ReadRun(RegistryKey hive, string path, string approved, StartupKind kind, List<StartupEntry> into)
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var key = hive.OpenSubKey(path);
        using var marks = hive.OpenSubKey(Approved + approved);
        foreach (var name in key?.GetValueNames() ?? [])
            if (name.Length > 0 && key!.GetValue(name) is string { Length: > 0 } command)
                into.Add(new StartupEntry(kind, name, name, command, ProgramOf(command), IsOn(marks?.GetValue(name))));
    }

    private static void ReadFolder(Environment.SpecialFolder folder, RegistryKey hive, StartupKind kind, List<StartupEntry> into)
    {
        if (!OperatingSystem.IsWindows())
            return;
        var path = Environment.GetFolderPath(folder);
        if (!Directory.Exists(path))
            return;
        using var marks = hive.OpenSubKey(Approved + "StartupFolder");
        foreach (var file in new DirectoryInfo(path).GetFiles().Where(f => !f.Name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)))
            into.Add(new StartupEntry(kind, file.Name, Path.GetFileNameWithoutExtension(file.Name), file.FullName,
                Behind(file), IsOn(marks?.GetValue(file.Name))));
    }

    /// <summary>Twelve bytes: an odd first one means off, and then the last eight say since when. No mark at all means on.</summary>
    public static bool IsOn(object? mark) => mark is not byte[] { Length: > 0 } bytes || (bytes[0] & 1) == 0;

    /// <summary>The mark as Task Manager writes it.</summary>
    public static byte[] Mark(bool on, DateTime now)
    {
        var mark = new byte[12];
        mark[0] = (byte)(on ? 2 : 3);
        if (!on)
            BitConverter.TryWriteBytes(mark.AsSpan(4), now.ToFileTimeUtc());
        return mark;
    }

    /// <summary>Switches one of the user's own, in the registry they have to themselves.</summary>
    public static void Switch(StartupEntry entry, bool on)
    {
        if (!entry.CanSwitch || !OperatingSystem.IsWindows())
            throw new InvalidOperationException(entry.Name);
        using var marks = Registry.CurrentUser.CreateSubKey(Approved + (entry.Kind == StartupKind.UserFolder ? "StartupFolder" : "Run"));
        marks.SetValue(entry.Key, Mark(on, DateTime.UtcNow), RegistryValueKind.Binary);
    }

    /// <summary>
    /// Tasks that run at logon or at boot, from the Task Scheduler itself. Its command line would
    /// do, but writes names in the console's code page and loses half the alphabet. Windows' own
    /// folder of tasks is left out.
    /// </summary>
    private static void ReadTasks(List<StartupEntry> into)
    {
        if (!OperatingSystem.IsWindows())
            return;
        const int withHidden = 1;
        dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!)!;
        service.Connect();
        var folders = new Stack<dynamic>([service.GetFolder("\\")]);
        while (folders.TryPop(out var folder))
        {
            foreach (var child in folder.GetFolders(0))
                if (!string.Equals((string)child.Path, @"\Microsoft", StringComparison.OrdinalIgnoreCase))
                    folders.Push(child);
            foreach (var task in folder.GetTasks(withHidden))
            {
                if (TaskCommand((string)task.Xml) is not { } command)
                    continue;
                into.Add(new StartupEntry(StartupKind.Task, (string)task.Path, (string)task.Name, command, ProgramOf(command), (bool)task.Enabled));
            }
        }
    }

    /// <summary>What a task starts, or nothing when it is not started by a logon or the boot.</summary>
    public static string? TaskCommand(string xml)
    {
        var document = new XmlDocument { XmlResolver = null };
        document.LoadXml(xml);
        var names = new XmlNamespaceManager(document.NameTable);
        names.AddNamespace("t", "http://schemas.microsoft.com/windows/2004/02/mit/task");
        if (document.SelectSingleNode("//t:Triggers/t:LogonTrigger | //t:Triggers/t:BootTrigger", names) is null)
            return null;
        var exec = document.SelectSingleNode("//t:Actions/t:Exec", names);
        var program = exec?.SelectSingleNode("t:Command", names)?.InnerText.Trim().Trim('"') ?? "";
        var arguments = exec?.SelectSingleNode("t:Arguments", names)?.InnerText.Trim() ?? "";
        return program.Length == 0 ? "" : $"\"{program}\" {arguments}".TrimEnd();
    }

    /// <summary>Services that start on their own and whose program is not in Windows' folder.</summary>
    private static void ReadServices(List<StartupEntry> into)
    {
        if (!OperatingSystem.IsWindows())
            return;
        const int automatic = 2, itsOwnProcess = 0x30;
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows) + @"\";
        using var services = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services");
        foreach (var name in services?.GetSubKeyNames() ?? [])
        {
            using var key = services!.OpenSubKey(name);
            if (key?.GetValue("Start") is not automatic || key.GetValue("Type") is not int type || (type & itsOwnProcess) == 0 ||
                key.GetValue("ImagePath") is not string { Length: > 0 } command)
                continue;
            var (program, _) = CommandLine.Split(command);
            if (program.StartsWith(windows, StringComparison.OrdinalIgnoreCase) || !Path.IsPathFullyQualified(program))
                continue;
            // A display name starting with @ points into a library; the plain name says enough.
            var display = key.GetValue("DisplayName") as string;
            into.Add(new StartupEntry(StartupKind.Service, name, display is { Length: > 0 } && display[0] != '@' ? display : name,
                command, File.Exists(program) ? program : null, true));
        }
    }
}
