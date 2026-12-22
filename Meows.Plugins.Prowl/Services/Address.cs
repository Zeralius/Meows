namespace Meows.Plugins.Prowl.Services;

public enum CheckKind
{
    /// <summary>A web address: it is asked for, and its certificate is read.</summary>
    Web,

    /// <summary>A host and a port: something has to take the connection.</summary>
    Port,

    /// <summary>A host alone: it is pinged.</summary>
    Ping,
}

/// <summary>An address as it was typed, understood. What it looks like decides how it is checked.</summary>
public sealed record Address(CheckKind Kind, string Host, int Port, Uri? Url)
{
    /// <summary>Null for something that is no address, and for one with a password in it, which has no business in a list.</summary>
    public static Address? Parse(string? typed)
    {
        var text = (typed ?? "").Trim();
        if (text.Length == 0 || text.Any(char.IsWhiteSpace))
            return null;

        if (text.Contains("://", StringComparison.Ordinal))
        {
            return Uri.TryCreate(text, UriKind.Absolute, out var url) && url.Scheme is "http" or "https" &&
                   url.Host.Length > 0 && url.UserInfo.Length == 0
                ? new Address(CheckKind.Web, url.Host, url.Port, url)
                : null;
        }

        // Read as a host with an optional port. An IPv6 address needs its brackets for one.
        if (Uri.CheckHostName(text) is UriHostNameType.IPv6)
            return new Address(CheckKind.Ping, text, 0, null);
        var colon = text.LastIndexOf(':');
        var host = colon < 0 ? text : text[..colon];
        if (Uri.CheckHostName(host.Trim('[', ']')) == UriHostNameType.Unknown)
            return null;
        if (colon < 0)
            return new Address(CheckKind.Ping, host, 0, null);
        return int.TryParse(text[(colon + 1)..], out var port) && port is > 0 and <= 65535
            ? new Address(CheckKind.Port, host.Trim('[', ']'), port, null)
            : null;
    }

    /// <summary>
    /// The server set on the Settings tab, as something to check: an SFTP address becomes its
    /// port, a share the port shares are on. Null for a mapped drive, which names no host.
    /// </summary>
    public static string? OfServer(string? where)
    {
        if (string.IsNullOrWhiteSpace(where))
            return null;
        if (where.StartsWith(@"\\", StringComparison.Ordinal))
        {
            var host = where[2..].Split('\\', '/')[0];
            return host.Length > 0 && Uri.CheckHostName(host) != UriHostNameType.Unknown ? host + ":445" : null;
        }
        return Uri.TryCreate(where, UriKind.Absolute, out var url) && url.Scheme == "sftp" && url.Host.Length > 0
            ? $"{url.Host}:{(url.Port > 0 ? url.Port : 22)}"
            : null;
    }
}
