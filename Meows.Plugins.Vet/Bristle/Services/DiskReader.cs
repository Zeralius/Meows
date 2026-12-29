using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Meows.Plugins.Bristle.Services;

/// <summary>
/// What one physical disk said about itself. A number it did not give is null, never zero: a disk
/// that will not tell and a disk with nothing to tell are different answers.
/// </summary>
public sealed record DiskHealth
{
    /// <summary>Model and serial number, so a disk keeps its history when it moves to another port.</summary>
    public string Id { get; init; } = "";

    public string Model { get; init; } = "";

    public long Size { get; init; }

    /// <summary>The drive letters on it, "C: D:".</summary>
    public string Letters { get; init; } = "";

    public bool? IsMechanical { get; init; }

    /// <summary>Whether it answered at all beyond its name.</summary>
    public bool Tells { get; init; }

    /// <summary>The disk's own verdict: it expects to fail, or has stopped being reliable.</summary>
    public bool SaysFailing { get; init; }

    public int? Temperature { get; init; }

    public long? Hours { get; init; }

    /// <summary>Bad sectors already replaced by spare ones.</summary>
    public long? Reallocated { get; init; }

    /// <summary>Sectors it could not read and has not given up on yet.</summary>
    public long? Pending { get; init; }

    /// <summary>Reads that failed for good.</summary>
    public long? Uncorrectable { get; init; }

    /// <summary>Transfers damaged on the way, which is the cable or the port rather than the disk.</summary>
    public long? CableErrors { get; init; }

    /// <summary>How much of its rated life is used, in percent. Can pass a hundred.</summary>
    public int? Used { get; init; }

    public long? BytesWritten { get; init; }
}

/// <summary>
/// Reads the health record of every disk. Only queries Windows allows without administrator rights,
/// on a handle that can neither read nor write the disk.
/// </summary>
public static class DiskReader
{
    private const uint QueryProperty = 0x2D1400;
    private const uint PredictFailure = 0x2D1100;
    private const uint VolumeExtents = 0x560000;
    private const uint Geometry = 0x700A0;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[]? input, int inputLength, byte[] output, int outputLength, out int returned, IntPtr overlapped);

    private static SafeFileHandle Open(string name) => CreateFileW(name, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);

    private static byte[]? Ask(SafeFileHandle device, uint code, byte[]? input, int length)
    {
        var output = new byte[length];
        return DeviceIoControl(device, code, input, input?.Length ?? 0, output, length, out var returned, IntPtr.Zero) && returned > 0 ? output : null;
    }

    public static IReadOnlyList<DiskHealth> ReadAll()
    {
        if (!OperatingSystem.IsWindows())
            return [];

        var letters = LettersByDisk();
        var disks = new List<DiskHealth>();
        for (var number = 0; number < 32; number++)
        {
            using var device = Open($@"\\.\PhysicalDrive{number}");
            if (device.IsInvalid)
                continue;

            var about = Ask(device, QueryProperty, new byte[12], 1024);
            var (model, serial) = about is null ? ("", "") : (Words(about, 16), Words(about, 24));
            var geometry = Ask(device, Geometry, null, 256);
            var seek = Ask(device, QueryProperty, [7, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0], 12);

            var said = Ask(device, QueryProperty, NvmeQuery(), 560) is { } nvme ? ParseNvme(nvme.AsSpan(48)) : null;
            if (said is null && Ask(device, PredictFailure, null, 516) is { } ata)
                said = Predicted(ParseAta(ata.AsSpan(4)), BinaryPrimitives.ReadInt32LittleEndian(ata) != 0);

            disks.Add((said ?? new DiskHealth()) with
            {
                Id = $"{model}|{serial}",
                Model = model.Length > 0 ? model : $"Disk {number}",
                Size = geometry is null ? 0 : BinaryPrimitives.ReadInt64LittleEndian(geometry.AsSpan(24)),
                Letters = string.Join(" ", letters.Where(l => l.Disk == number).Select(l => l.Letter)),
                IsMechanical = seek is null ? null : seek[8] != 0,
            });
        }
        return disks;
    }

    /// <summary>
    /// Windows' own yes or no beside the table it came with. A yes counts by itself. A no without a
    /// readable table is what many cable adapters answer for any disk, so it is not "no trouble".
    /// </summary>
    public static DiskHealth Predicted(DiskHealth table, bool failing) =>
        table with { SaysFailing = failing, Tells = table.Tells || failing };

    private static List<(string Letter, int Disk)> LettersByDisk()
    {
        var found = new List<(string, int)>();
        foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType is DriveType.Fixed or DriveType.Removable))
        {
            var letter = drive.Name.TrimEnd('\\');
            using var volume = Open(@"\\.\" + letter);
            if (volume.IsInvalid || Ask(volume, VolumeExtents, null, 1024) is not { } extents)
                continue;
            // A volume can lie across several disks, and each of them carries its letter.
            var count = Math.Min(BinaryPrimitives.ReadInt32LittleEndian(extents), 40);
            for (var i = 0; i < count; i++)
                found.Add((letter, BinaryPrimitives.ReadInt32LittleEndian(extents.AsSpan(8 + i * 24))));
        }
        return found.Distinct().ToList();
    }

    /// <summary>A string in a storage descriptor, whose offset stands at the given place.</summary>
    private static string Words(byte[] descriptor, int at)
    {
        var start = BinaryPrimitives.ReadInt32LittleEndian(descriptor.AsSpan(at));
        if (start <= 0 || start >= descriptor.Length)
            return "";
        var end = Array.IndexOf(descriptor, (byte)0, start);
        return Encoding.ASCII.GetString(descriptor, start, (end < 0 ? descriptor.Length : end) - start).Trim();
    }

    /// <summary>The question for an NVMe disk's own health page.</summary>
    private static byte[] NvmeQuery()
    {
        var query = new byte[560];
        int[] words = [50, 0, 3, 2, 2, 0, 40, 512];
        for (var i = 0; i < words.Length; i++)
            BinaryPrimitives.WriteInt32LittleEndian(query.AsSpan(i * 4), words[i]);
        return query;
    }

    /// <summary>The health page every NVMe disk keeps, in the order the standard gives.</summary>
    public static DiskHealth? ParseNvme(ReadOnlySpan<byte> page)
    {
        if (page.Length < 176 || page[..176].IndexOfAnyExcept((byte)0) < 0)
            return null;
        var kelvin = BinaryPrimitives.ReadUInt16LittleEndian(page[1..]);
        return new DiskHealth
        {
            Tells = true,
            // Bit 1 is only the temperature, which is judged by itself. The others are spare blocks
            // running out, reliability degraded, read-only, and the backup of its memory failed.
            SaysFailing = (page[0] & 0b1_1101) != 0,
            Temperature = kelvin > 0 ? kelvin - 273 : null,
            Used = page[5],
            BytesWritten = Clamp(BinaryPrimitives.ReadUInt64LittleEndian(page[48..]), 512_000),
            Hours = Clamp(BinaryPrimitives.ReadUInt64LittleEndian(page[128..]), 1),
            Uncorrectable = Clamp(BinaryPrimitives.ReadUInt64LittleEndian(page[160..]), 1),
        };
    }

    private static long Clamp(ulong value, ulong times) => value > (ulong)long.MaxValue / times ? long.MaxValue : (long)(value * times);

    /// <summary>
    /// The SMART table of a SATA disk. Most of its numbers mean something different at every maker;
    /// taken are only the few that mean the same everywhere. A page whose checksum is off is not one.
    /// </summary>
    public static DiskHealth ParseAta(ReadOnlySpan<byte> page)
    {
        if (page.Length < 512)
            return new DiskHealth();
        byte sum = 0;
        foreach (var b in page[..512])
            sum += b;
        if (sum != 0)
            return new DiskHealth();

        var raw = new Dictionary<byte, uint>();
        for (var i = 0; i < 30; i++)
        {
            var row = page.Slice(2 + i * 12, 12);
            if (row[0] != 0)
                raw.TryAdd(row[0], BinaryPrimitives.ReadUInt32LittleEndian(row[5..]));
        }
        if (raw.Count == 0)
            return new DiskHealth();

        long? Of(byte id) => raw.TryGetValue(id, out var value) ? value : null;
        // The lowest byte is the temperature now; the rest is the coldest and hottest it has been.
        var degrees = (Of(194) ?? Of(190)) & 0xFF;
        return new DiskHealth
        {
            Tells = true,
            Reallocated = Of(5),
            Pending = Of(197),
            Uncorrectable = Of(198) ?? Of(187),
            CableErrors = Of(199),
            Hours = Of(9),
            Temperature = degrees is > 0 and < 120 ? (int)degrees : null,
        };
    }
}
