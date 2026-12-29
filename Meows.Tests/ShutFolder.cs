using System.Security.AccessControl;
using System.Security.Principal;

#pragma warning disable CA1416 // Windows only, like the app and these tests

namespace Meows.Tests;

/// <summary>A folder this account may not list, until disposed.</summary>
internal sealed class ShutFolder : IDisposable
{
    private readonly DirectoryInfo _folder;

    private readonly FileSystemAccessRule _no = new(
        WindowsIdentity.GetCurrent().User!, FileSystemRights.ListDirectory, AccessControlType.Deny);

    public ShutFolder(string folder)
    {
        _folder = new DirectoryInfo(folder);
        var rules = _folder.GetAccessControl();
        rules.AddAccessRule(_no);
        _folder.SetAccessControl(rules);
    }

    public void Dispose()
    {
        var rules = _folder.GetAccessControl();
        rules.RemoveAccessRule(_no);
        _folder.SetAccessControl(rules);
    }
}
