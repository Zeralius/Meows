using System.Text.Json;
using System.Text.Json.Serialization;

namespace Meows.Plugins.Tongue.Services;

/// <summary>One picture and what was read in it.</summary>
/// <param name="Failed">It could not be read, and will not be tried again until it changes.</param>
public sealed record Entry(string Path, long Size, DateTime Changed, string Text, bool Failed = false)
{
    private string? _plain;
    private string? _alike;

    [JsonIgnore]
    public string Plain => _plain ??= Words.Plain(System.IO.Path.GetFileName(Path) + " " + Text);

    [JsonIgnore]
    public string Alike => _alike ??= Words.Alike(Plain).Text;
}

public sealed record Hits(IReadOnlyList<Entry> Entries, int Total);

/// <summary>
/// What has been read, one line of JSON per picture in one file. Read once at the start and kept in
/// memory, since a search goes through all of it. Safe from any thread.
/// </summary>
public sealed class TextIndex(string file)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private bool _changed;

    public int Count
    {
        get
        {
            lock (_gate)
                return _entries.Count(e => !e.Value.Failed);
        }
    }

    public void Load()
    {
        if (!File.Exists(file))
            return;
        var read = new List<Entry>();
        foreach (var line in File.ReadLines(file))
        {
            try
            {
                if (JsonSerializer.Deserialize<Entry>(line) is { Path: not null, Text: not null } entry)
                    read.Add(entry);
            }
            catch (JsonException)
            {
                // One broken line is one picture read again.
            }
        }
        lock (_gate)
            foreach (var entry in read)
                _entries.TryAdd(entry.Path, entry);
    }

    public void Save()
    {
        Entry[] all;
        lock (_gate)
        {
            if (!_changed)
                return;
            all = [.. _entries.Values];
            _changed = false;
        }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllLines(file + ".new", all.Select(e => JsonSerializer.Serialize(e)));
            File.Move(file + ".new", file, overwrite: true);
        }
        catch (Exception)
        {
            lock (_gate)
                _changed = true;
            throw;
        }
    }

    public bool Has(FileInfo picture)
    {
        lock (_gate)
            return _entries.TryGetValue(picture.FullName, out var known) && known.Size == picture.Length && known.Changed == picture.LastWriteTimeUtc;
    }

    public void Put(Entry entry)
    {
        lock (_gate)
        {
            _entries[entry.Path] = entry;
            _changed = true;
        }
    }

    public void Forget(Func<string, bool> which)
    {
        lock (_gate)
            foreach (var path in _entries.Keys.Where(which).ToList())
            {
                _entries.Remove(path);
                _changed = true;
            }
    }

    /// <summary>
    /// Pictures with every word in them, or in their name. The ones that say it as typed come first,
    /// then the ones where it only looks alike; the newest first in both.
    /// </summary>
    public Hits Search(string query, int limit, CancellationToken token = default)
    {
        var words = Words.Plain(query).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
            return new Hits([], 0);
        var alike = words.Select(w => Words.Alike(w).Text).ToArray();
        Entry[] all;
        lock (_gate)
            all = [.. _entries.Values];

        var (exact, close) = (new List<Entry>(), new List<Entry>());
        foreach (var entry in all)
        {
            token.ThrowIfCancellationRequested();
            if (words.All(w => entry.Plain.Contains(w, StringComparison.Ordinal)))
                exact.Add(entry);
            else if (words.Zip(alike).All(w => entry.Plain.Contains(w.First, StringComparison.Ordinal) || entry.Alike.Contains(w.Second, StringComparison.Ordinal)))
                close.Add(entry);
        }
        return new Hits([.. exact.OrderByDescending(e => e.Changed).Concat(close.OrderByDescending(e => e.Changed)).Take(limit)], exact.Count + close.Count);
    }
}
