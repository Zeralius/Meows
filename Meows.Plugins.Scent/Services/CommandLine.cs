namespace Meows.Plugins.Scent.Services;

/// <summary>A command as the registry holds it, taken apart into the program and the rest.</summary>
public static class CommandLine
{
    /// <summary>
    /// The program and its arguments. Half of what is written there has a path with spaces and no
    /// quotes; Windows tries each space in turn, and so does this, taking the first that is there
    /// and otherwise the first that ends in .exe.
    /// </summary>
    public static (string Program, string Arguments) Split(string command, Func<string, bool>? exists = null)
    {
        exists ??= File.Exists;
        var text = Environment.ExpandEnvironmentVariables(command).Trim();
        if (text.StartsWith('"'))
        {
            var close = text.IndexOf('"', 1);
            return close < 0 ? (text[1..], "") : (text[1..close], text[(close + 1)..].Trim());
        }

        (string, string)? named = null;
        for (var at = text.IndexOf(' '); ; at = text.IndexOf(' ', at + 1))
        {
            var program = at < 0 ? text : text[..at];
            var rest = at < 0 ? "" : text[(at + 1)..].Trim();
            if (exists(program))
                return (program, rest);
            if (program.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                named ??= (program, rest);
            if (at < 0)
                break;
        }
        if (named is { } found)
            return found;
        var space = text.IndexOf(' ');
        return space < 0 ? (text, "") : (text[..space], text[(space + 1)..].Trim());
    }

    /// <summary>
    /// What to start for an uninstall command, or nothing when it cannot be told: only a program
    /// that is there under its full path, and Windows' own installer, asked to remove rather than
    /// to change, which is what half of its entries say.
    /// </summary>
    public static (string Program, string Arguments)? Uninstaller(string? command, Func<string, bool>? exists = null)
    {
        if (string.IsNullOrWhiteSpace(command))
            return null;
        exists ??= File.Exists;
        var (program, arguments) = Split(command, exists);

        if (string.Equals(Path.GetFileNameWithoutExtension(program), "msiexec", StringComparison.OrdinalIgnoreCase))
        {
            var product = arguments.IndexOf('{') is >= 0 and var open && arguments.IndexOf('}', open) is > 0 and var close ? arguments[open..(close + 1)] : null;
            return product is null || !Guid.TryParse(product, out _)
                ? null
                : (Path.Combine(Environment.SystemDirectory, "msiexec.exe"), "/X" + product);
        }
        return Path.IsPathFullyQualified(program) && exists(program) ? (program, arguments) : null;
    }
}
