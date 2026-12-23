// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;

namespace Fbmcp.Config.Validation;

/// <summary>
/// One entry of a host list in the instance config: "host", "host:port", "[ipv6]" or "[ipv6]:port". A host alone
/// matches any port. Hosts compare without case.
/// </summary>
public readonly record struct HostEntry(string Host, int? Port)
{
    /// <summary>Parses an entry. False for anything else (a scheme, a path, a bare IPv6 address).</summary>
    public static bool TryParse(string? text, out HostEntry entry)
    {
        entry = default;
        if (string.IsNullOrWhiteSpace(text) || text.Trim() != text || text.Contains('/') || text.Contains('@'))
        {
            return false;
        }
        string host = text;
        int? port = null;
        if (text.StartsWith('['))
        {
            int close = text.IndexOf(']', StringComparison.Ordinal);
            if (close < 2) return false;
            host = text[..(close + 1)];
            string rest = text[(close + 1)..];
            if (rest.Length > 0)
            {
                if (!rest.StartsWith(':') || !TryPort(rest[1..], out int p)) return false;
                port = p;
            }
            if (Uri.CheckHostName(host.Trim('[', ']')) != UriHostNameType.IPv6) return false;
        }
        else
        {
            int colon = text.IndexOf(':', StringComparison.Ordinal);
            if (colon >= 0)
            {
                if (text.IndexOf(':', colon + 1) >= 0) return false; // An IPv6 address needs brackets.
                if (!TryPort(text[(colon + 1)..], out int p)) return false;
                host = text[..colon];
                port = p;
            }
            if (Uri.CheckHostName(host) is UriHostNameType.Unknown or UriHostNameType.IPv6) return false;
        }
        entry = new HostEntry(host.ToLowerInvariant(), port);
        return true;
    }

    /// <summary>True when <paramref name="host"/> (as in a URL, IPv6 in brackets) and <paramref name="port"/> match.</summary>
    public bool Matches(string host, int port) =>
        string.Equals(Host, host, StringComparison.OrdinalIgnoreCase) && (Port is null || Port == port);

    /// <summary>True when any entry of <paramref name="entries"/> matches.</summary>
    public static bool AnyMatches(IEnumerable<string> entries, string host, int port) =>
        entries.Any(e => TryParse(e, out HostEntry h) && h.Matches(host, port));

    public override string ToString() => Port is { } p ? $"{Host}:{p.ToString(CultureInfo.InvariantCulture)}" : Host;

    private static bool TryPort(string s, out int port) =>
        int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out port) && port is > 0 and <= 65535;
}
