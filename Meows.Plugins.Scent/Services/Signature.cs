using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;

namespace Meows.Plugins.Scent.Services;

public enum Signed { Yes, No, Broken }

/// <summary>Who made a program: from its signature when Windows accepts it, else only what the file says of itself.</summary>
public sealed record Maker(Signed Signed, string? Name);

/// <summary>Asks Windows whether a program's signature holds, without going online to ask further.</summary>
public static class Signature
{
    private const int NoSignature = unchecked((int)0x800B0100);
    private const int UnknownForm = unchecked((int)0x800B0003);
    private const int UnknownProvider = unchecked((int)0x800B0001);

    public static Maker Of(string file)
    {
        if (!OperatingSystem.IsWindows())
            return new Maker(Signed.No, null);
        try
        {
            var result = Verify(file);
            if (result == 0)
            {
#pragma warning disable SYSLIB0057 // The replacement does not read a certificate out of a program.
                using var certificate = new X509Certificate2(X509Certificate.CreateFromSignedFile(file));
#pragma warning restore SYSLIB0057
                return new Maker(Signed.Yes, certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false));
            }
            var said = FileVersionInfo.GetVersionInfo(file).CompanyName;
            return new Maker(result is NoSignature or UnknownForm or UnknownProvider ? Signed.No : Signed.Broken, string.IsNullOrWhiteSpace(said) ? null : said.Trim());
        }
        catch (Exception)
        {
            return new Maker(Signed.No, null);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FileInfo_
    {
        public int Size;
        [MarshalAs(UnmanagedType.LPWStr)] public string Path;
        public nint File;
        public nint KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        public int Size;
        public nint PolicyCallbackData;
        public nint SipClientData;
        public int UiChoice;
        public int RevocationChecks;
        public int UnionChoice;
        public nint File;
        public int StateAction;
        public nint StateData;
        public nint UrlReference;
        public int ProviderFlags;
        public int UiContext;
        public nint SignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern int WinVerifyTrust(nint window, in Guid action, in TrustData data);

    private static int Verify(string path)
    {
        const int noUi = 2, noRevocation = 0, aFile = 1, ignoreState = 0, cacheOnly = 0x1000;
        var genericVerify = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
        var info = new FileInfo_ { Size = Marshal.SizeOf<FileInfo_>(), Path = path };
        var pointer = Marshal.AllocHGlobal(info.Size);
        try
        {
            Marshal.StructureToPtr(info, pointer, false);
            var data = new TrustData
            {
                Size = Marshal.SizeOf<TrustData>(), UiChoice = noUi, RevocationChecks = noRevocation,
                UnionChoice = aFile, File = pointer, StateAction = ignoreState, ProviderFlags = cacheOnly,
            };
            return WinVerifyTrust(-1, genericVerify, data);
        }
        finally
        {
            Marshal.DestroyStructure<FileInfo_>(pointer);
            Marshal.FreeHGlobal(pointer);
        }
    }
}
