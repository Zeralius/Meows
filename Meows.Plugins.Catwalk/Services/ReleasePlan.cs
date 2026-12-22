using System.Text.RegularExpressions;

namespace Meows.Plugins.Catwalk.Services;

public enum StepState
{
    Open,

    /// <summary><c>[~]</c>: begun, and not finished.</summary>
    Partly,

    Done,
}

/// <summary>One checkbox of a plan.</summary>
/// <param name="Section">The heading it stands under.</param>
/// <param name="Owner">Who does it, as the plan writes it: <c>Z</c>, <c>A</c>, <c>Z+A</c>. Empty when it does not say.</param>
/// <param name="Line">Counted from one.</param>
public sealed record Step(string Section, string Text, StepState State, string Owner, int Line)
{
    /// <summary>
    /// Whether it needs a person. In these plans A is an agent and any other letter is somebody;
    /// a step that names nobody is listed too, because hiding it would be a guess.
    /// </summary>
    public bool NeedsAPerson => Owner.Length == 0 || Owner.Split('+').Any(o => o != "A");
}

/// <summary>
/// A <c>docs/RELEASE.md</c> as it is written: checkboxes under headings, with an owner in front,
/// and somewhere near the top the next few steps as a numbered list. Read only; the plan belongs
/// to the project.
/// </summary>
public sealed partial record ReleasePlan(string Title, IReadOnlyList<string> Next, IReadOnlyList<Step> Steps, bool ForSteam, bool ForItch)
{
    public int Done => Steps.Count(s => s.State == StepState.Done);

    public static ReleasePlan Parse(string markdown)
    {
        var title = "";
        var section = "";
        var next = new List<string>();
        var steps = new List<Step>();
        var forSteam = false;
        var forItch = false;
        var inNext = false;
        var inCode = false;
        // What a wrapped line belongs to: the last checkbox or the last of the next steps.
        Action<string>? carryOn = null;

        var lines = markdown.ReplaceLineEndings("\n").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var text = line.Trim();
            if (text.StartsWith("```", StringComparison.Ordinal))
            {
                inCode = !inCode;
                carryOn = null;
                continue;
            }
            if (inCode)
                continue;

            if (Heading().Match(line) is { Success: true } heading)
            {
                var words = Plain(heading.Groups[2].Value);
                if (title.Length == 0 && heading.Groups[1].Length == 1)
                    title = words;
                section = words;
                forSteam |= words.Contains("Steam", StringComparison.OrdinalIgnoreCase);
                forItch |= words.Contains("itch.io", StringComparison.OrdinalIgnoreCase);
                inNext = IsNext(words);
                carryOn = null;
                continue;
            }

            if (Box().Match(line) is { Success: true } box)
            {
                inNext = false;
                var (owner, rest) = OwnerOf(box.Groups[2].Value);
                var state = box.Groups[1].Value switch { "x" or "X" => StepState.Done, "~" => StepState.Partly, _ => StepState.Open };
                steps.Add(new Step(section, Plain(rest), state, owner, i + 1));
                carryOn = more => steps[^1] = steps[^1] with { Text = steps[^1].Text + " " + Plain(more) };
                continue;
            }

            if (text.Length == 0)
            {
                carryOn = null;
                continue;
            }

            // The plans that keep the next steps under a bold line instead of a heading.
            if (text.StartsWith("**", StringComparison.Ordinal) && text.Length < 80 && IsNext(text))
            {
                inNext = true;
                carryOn = null;
                continue;
            }

            if (inNext && Numbered().Match(text) is { Success: true } numbered)
            {
                carryOn = null;
                if (Plain(numbered.Groups[1].Value).StartsWith("[x]", StringComparison.OrdinalIgnoreCase))
                    continue;
                next.Add(Plain(numbered.Groups[1].Value));
                carryOn = more => next[^1] += " " + Plain(more);
                continue;
            }

            if (text == "---" || text.StartsWith('|') || text.StartsWith("- ", StringComparison.Ordinal) || text.StartsWith("* ", StringComparison.Ordinal))
            {
                carryOn = null;
                continue;
            }

            carryOn?.Invoke(text);
        }

        return new ReleasePlan(TitleOf(title), next, steps, forSteam, forItch);
    }

    private static bool IsNext(string words) =>
        words.Contains("next", StringComparison.OrdinalIgnoreCase) && words.Contains("step", StringComparison.OrdinalIgnoreCase);

    /// <summary>"Isobar: release plan" is Isobar, and "Release checklist" names nobody.</summary>
    private static string TitleOf(string heading)
    {
        var name = PlanWords().Replace(heading, "").Trim(' ', ':', '-', '–', '—');
        return name;
    }

    private static (string Owner, string Text) OwnerOf(string text)
    {
        var match = OwnerMark().Match(text);
        if (!match.Success)
            return ("", text);
        var owner = (match.Groups[1].Success ? match.Groups[1] : match.Groups[2]).Value.Replace(" ", "");
        return (owner, text[match.Length..]);
    }

    /// <summary>Markdown as the words it shows.</summary>
    public static string Plain(string text) =>
        Link().Replace(text, "$1").Replace("**", "").Replace("`", "").Replace("~~", "").Trim();

    [GeneratedRegex(@"^(#{1,6})\s+(.*)$")]
    private static partial Regex Heading();

    [GeneratedRegex(@"^\s*[-*]\s+\[([ xX~])\]\s+(.*)$")]
    private static partial Regex Box();

    [GeneratedRegex(@"^\d+\.\s+(.*)$")]
    private static partial Regex Numbered();

    [GeneratedRegex(@"^(?:\*\*([A-Z](?:\s*\+\s*[A-Z])*):?\*\*:?|([A-Z](?:\s*\+\s*[A-Z])*):)\s+")]
    private static partial Regex OwnerMark();

    [GeneratedRegex(@"\[([^\]]*)\]\([^)]*\)")]
    private static partial Regex Link();

    [GeneratedRegex(@"release (plan|checklist)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex PlanWords();
}
