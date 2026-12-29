using System.Text;

namespace Meows.Plugins.Tongue.Services;

/// <summary>
/// Text made comparable. Recognised text is a guess: a capital I for a small l, a zero for an O, "rn"
/// for m. Searching for the word as it was typed would miss exactly the pictures that were read a
/// little wrong, so letters that look alike are made the same on both sides.
/// </summary>
public static class Words
{
    /// <summary>Small letters without accents, one letter for one letter.</summary>
    public static string Plain(string text) => string.Create(text.Length, text, static (into, from) =>
    {
        for (var i = 0; i < from.Length; i++)
            into[i] = Plain(from[i]);
    });

    private static char Plain(char c)
    {
        if (char.IsWhiteSpace(c))
            return ' ';
        if (c < 128)
            return char.ToLowerInvariant(c);
        var bare = char.IsSurrogate(c) ? c : c.ToString().Normalize(NormalizationForm.FormD)[0];
        return char.ToLowerInvariant(bare);
    }

    /// <summary>Plain text with the letters that look alike made the same, and where each came from.</summary>
    public static (string Text, int[]? From) Alike(string plain, bool withPlaces = false)
    {
        var text = new StringBuilder(plain.Length);
        var from = withPlaces ? new List<int>(plain.Length) : null;
        for (var i = 0; i < plain.Length; i++)
        {
            from?.Add(i);
            switch (plain[i])
            {
                case 'i' or '1' or '|' or '!':
                    text.Append('l');
                    break;
                case '0':
                    text.Append('o');
                    break;
                case 'r' when i + 1 < plain.Length && plain[i + 1] == 'n':
                    text.Append('m');
                    i++;
                    break;
                default:
                    text.Append(plain[i]);
                    break;
            }
        }
        return (text.ToString(), from?.ToArray());
    }

    /// <summary>The words around the first hit, on one line.</summary>
    public static string Around(string text, IReadOnlyList<string> plainWords, int length = 140)
    {
        var plain = Plain(text);
        var at = plainWords.Select(w => plain.IndexOf(w, StringComparison.Ordinal)).Where(i => i >= 0).DefaultIfEmpty(-1).Min();
        if (at < 0)
        {
            var (alike, from) = Alike(plain, withPlaces: true);
            at = plainWords.Select(w => alike.IndexOf(Alike(w).Text, StringComparison.Ordinal)).Where(i => i >= 0).Select(i => from![i]).DefaultIfEmpty(0).Min();
        }
        var start = Math.Max(0, at - length / 3);
        if (start > 0 && text.IndexOf(' ', start) is var space && space >= 0 && space < at)
            start = space + 1;
        var end = Math.Min(text.Length, start + length);
        var cut = string.Join(' ', text[start..end].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return (start > 0 ? "… " : "") + cut + (end < text.Length ? " …" : "");
    }
}
