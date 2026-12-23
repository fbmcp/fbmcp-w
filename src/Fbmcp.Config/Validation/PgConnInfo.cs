// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text;

namespace Fbmcp.Config.Validation;

/// <summary>
/// Reads a libpq connection string, in either form libpq takes: "host=db port=5432 user=reader" or
/// "postgresql://reader@db:5432/shop?sslmode=require". The policy checks the settings libpq would use, never the text.
/// </summary>
public static class PgConnInfo
{
    /// <summary>The settings, keyword to value (later ones win, like libpq). False when libpq would refuse the text.</summary>
    public static bool TryParse(string text, out Dictionary<string, string> settings, out string? error)
    {
        settings = new Dictionary<string, string>(StringComparer.Ordinal);
        error = null;
        string t = text.Trim();
        return t.StartsWith("postgresql://", StringComparison.Ordinal) || t.StartsWith("postgres://", StringComparison.Ordinal)
            ? TryParseUri(t, settings, out error)
            : TryParsePairs(t, settings, out error);
    }

    /// <summary>The (host, port) pairs libpq connects to: hostaddr wins over host; one port applies to every host.</summary>
    public static IReadOnlyList<(string Host, int Port)> Targets(IReadOnlyDictionary<string, string> settings)
    {
        string hosts = settings.TryGetValue("hostaddr", out string? a) && a.Length > 0 ? a
            : settings.TryGetValue("host", out string? h) ? h : "";
        string[] hostList = hosts.Split(',');
        string[] portList = (settings.TryGetValue("port", out string? p) ? p : "").Split(',');
        var targets = new List<(string, int)>();
        for (int i = 0; i < hostList.Length; i++)
        {
            string port = portList.Length == 1 ? portList[0] : i < portList.Length ? portList[i] : "";
            int n = port.Length == 0 ? 5432
                : int.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out int v) ? v : -1;
            string host = hostList[i].Trim();
            // As in a URL: an IPv6 address in brackets, so it compares with host entries.
            if (host.Contains(':') && !host.StartsWith('[') && !host.StartsWith('/')) host = $"[{host}]";
            targets.Add((host.ToLowerInvariant(), n));
        }
        return targets;
    }

    private static bool TryParsePairs(string t, Dictionary<string, string> settings, out string? error)
    {
        error = null;
        int i = 0;
        while (true)
        {
            while (i < t.Length && char.IsWhiteSpace(t[i])) i++;
            if (i >= t.Length) return true;
            int start = i;
            while (i < t.Length && t[i] != '=' && !char.IsWhiteSpace(t[i])) i++;
            string key = t[start..i];
            while (i < t.Length && char.IsWhiteSpace(t[i])) i++;
            if (key.Length == 0 || i >= t.Length || t[i] != '=')
            {
                error = $"missing \"=\" after \"{key}\"";
                return false;
            }
            i++;
            while (i < t.Length && char.IsWhiteSpace(t[i])) i++;
            var value = new StringBuilder();
            if (i < t.Length && t[i] == '\'')
            {
                i++;
                bool closed = false;
                while (i < t.Length)
                {
                    if (t[i] == '\\' && i + 1 < t.Length) { value.Append(t[i + 1]); i += 2; continue; }
                    if (t[i] == '\'') { closed = true; i++; break; }
                    value.Append(t[i++]);
                }
                if (!closed)
                {
                    error = "unterminated quoted string";
                    return false;
                }
            }
            else
            {
                while (i < t.Length && !char.IsWhiteSpace(t[i]))
                {
                    if (t[i] == '\\' && i + 1 < t.Length) { value.Append(t[i + 1]); i += 2; continue; }
                    value.Append(t[i++]);
                }
            }
            settings[key] = value.ToString();
        }
    }

    private static bool TryParseUri(string t, Dictionary<string, string> settings, out string? error)
    {
        error = null;
        string rest = t[(t.IndexOf("://", StringComparison.Ordinal) + 3)..];
        string? query = null;
        int q = rest.IndexOf('?', StringComparison.Ordinal);
        if (q >= 0)
        {
            query = rest[(q + 1)..];
            rest = rest[..q];
        }
        int slash = rest.IndexOf('/', StringComparison.Ordinal);
        string authority = slash >= 0 ? rest[..slash] : rest;
        if (slash >= 0 && rest[(slash + 1)..] is { Length: > 0 } db) settings["dbname"] = Decode(db);
        int at = authority.LastIndexOf('@');
        if (at >= 0)
        {
            string user = authority[..at];
            authority = authority[(at + 1)..];
            int colon = user.IndexOf(':', StringComparison.Ordinal);
            if (colon >= 0)
            {
                settings["password"] = Decode(user[(colon + 1)..]);
                user = user[..colon];
            }
            if (user.Length > 0) settings["user"] = Decode(user);
        }
        var hosts = new List<string>();
        var ports = new List<string>();
        foreach (string spec in authority.Split(','))
        {
            if (spec.Length == 0) continue;
            string host = spec, port = "";
            if (spec.StartsWith('['))
            {
                int close = spec.IndexOf(']', StringComparison.Ordinal);
                if (close < 0)
                {
                    error = "an IPv6 address is not closed with ]";
                    return false;
                }
                host = spec[1..close];
                if (spec.Length > close + 1 && spec[close + 1] == ':') port = spec[(close + 2)..];
            }
            else if (spec.IndexOf(':', StringComparison.Ordinal) is int c and >= 0)
            {
                host = spec[..c];
                port = spec[(c + 1)..];
            }
            hosts.Add(Decode(host));
            ports.Add(port);
        }
        if (hosts.Count > 0) settings["host"] = string.Join(',', hosts);
        if (ports.Any(p => p.Length > 0)) settings["port"] = string.Join(',', ports);
        if (query is not null)
        {
            foreach (string pair in query.Split('&'))
            {
                if (pair.Length == 0) continue;
                int eq = pair.IndexOf('=', StringComparison.Ordinal);
                if (eq <= 0)
                {
                    error = $"bad URI parameter \"{pair}\"";
                    return false;
                }
                settings[Decode(pair[..eq])] = Decode(pair[(eq + 1)..]);
            }
        }
        return true;
    }

    private static string Decode(string s) => Uri.UnescapeDataString(s);
}
