// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text;

namespace Fbmcp.Config.Validation;

/// <summary>
/// Reads the connection strings of fbmq's mysql and sqlserver drivers the way fbmq does, so the policy checks the host
/// the driver connects to and the source name never holds a password.
/// mysql: "host=db port=3306 user=reader password='a b'" (a value in single quotes may hold spaces, \' and \\).
/// sqlserver: ODBC, "Server=db,1433;Database=shop;UID=reader;PWD={a;b}" (a value in braces may hold anything, }} is }).
/// Keys are lower case. fbmq itself refuses keys it does not know.
/// </summary>
public static class DbConnInfo
{
    public const int MysqlPort = 3306;
    public const int SqlServerPort = 1433;

    public static bool TryParse(string driver, string text, out Dictionary<string, string> settings, out string? error) =>
        driver == "sqlserver" ? TryParseOdbc(text, out settings, out error) : TryParseKeyValues(text, out settings, out error);

    /// <summary>The (host, port) the driver connects to, or null when the string names no host.</summary>
    public static (string Host, int Port)? Target(string driver, IReadOnlyDictionary<string, string> settings)
    {
        if (driver == "sqlserver")
        {
            if (!settings.TryGetValue("server", out string? server) || server.Trim().Length == 0) return null;
            string s = server.Trim();
            if (s.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase)) s = s[4..];
            int port = SqlServerPort;
            int comma = s.LastIndexOf(',');
            if (comma >= 0)
            {
                port = Port(s[(comma + 1)..]);
                s = s[..comma];
            }
            else if (settings.TryGetValue("port", out string? p))
            {
                port = Port(p);
            }
            int slash = s.IndexOf('\\', StringComparison.Ordinal);
            if (slash >= 0) s = s[..slash]; // A named instance: its host.
            return (Bracket(s), port);
        }
        if (!settings.TryGetValue("host", out string? host) || host.Trim().Length == 0) return null;
        return (Bracket(host.Trim()), settings.TryGetValue("port", out string? mp) ? Port(mp) : MysqlPort);
    }

    /// <summary>The password setting's key: password for mysql, pwd for sqlserver.</summary>
    public static string PasswordKey(string driver) => driver == "sqlserver" ? "pwd" : "password";

    private static int Port(string text) =>
        int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int v) && v is > 0 and <= 65535 ? v : -1;

    private static string Bracket(string host)
    {
        // As in a URL: an IPv6 address in brackets, so it compares with host entries.
        string h = host.Contains(':') && !host.StartsWith('[') ? $"[{host}]" : host;
        return h.ToLowerInvariant();
    }

    public static bool TryParseKeyValues(string text, out Dictionary<string, string> settings, out string? error)
    {
        settings = new Dictionary<string, string>(StringComparer.Ordinal);
        error = null;
        int i = 0;
        string t = text;
        while (true)
        {
            while (i < t.Length && char.IsWhiteSpace(t[i])) i++;
            if (i >= t.Length) return true;
            int start = i;
            while (i < t.Length && t[i] != '=' && !char.IsWhiteSpace(t[i])) i++;
            string key = t[start..i].ToLowerInvariant();
            while (i < t.Length && char.IsWhiteSpace(t[i])) i++;
            if (key.Length == 0 || i >= t.Length || t[i] != '=')
            {
                error = "expected key=value";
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
                    char c = t[i++];
                    if (c == '\\' && i < t.Length) value.Append(t[i++]);
                    else if (c == '\'') { closed = true; break; }
                    else value.Append(c);
                }
                if (!closed)
                {
                    error = "unterminated quote";
                    return false;
                }
            }
            else
            {
                while (i < t.Length && !char.IsWhiteSpace(t[i]))
                {
                    char c = t[i++];
                    if (c == '\\' && i < t.Length) value.Append(t[i++]);
                    else value.Append(c);
                }
            }
            if (!settings.TryAdd(key, value.ToString()))
            {
                error = $"sets {key} twice";
                return false;
            }
        }
    }

    public static bool TryParseOdbc(string text, out Dictionary<string, string> settings, out string? error)
    {
        settings = new Dictionary<string, string>(StringComparer.Ordinal);
        error = null;
        string t = text;
        int i = 0;
        while (i < t.Length)
        {
            int eq = t.IndexOf('=', i);
            int semi = t.IndexOf(';', i);
            if (semi >= 0 && (eq < 0 || semi < eq))
            {
                if (t[i..semi].Trim().Length > 0)
                {
                    error = "expected key=value";
                    return false;
                }
                i = semi + 1;
                continue;
            }
            if (eq < 0)
            {
                if (t[i..].Trim().Length > 0)
                {
                    error = "expected key=value";
                    return false;
                }
                break;
            }
            string key = t[i..eq].Trim().ToLowerInvariant();
            if (key.Length == 0)
            {
                error = "expected key=value";
                return false;
            }
            i = eq + 1;
            while (i < t.Length && char.IsWhiteSpace(t[i])) i++;
            string value;
            if (i < t.Length && t[i] == '{')
            {
                i++;
                var sb = new StringBuilder();
                bool closed = false;
                while (i < t.Length)
                {
                    char c = t[i++];
                    if (c == '}')
                    {
                        if (i < t.Length && t[i] == '}') { sb.Append('}'); i++; }
                        else { closed = true; break; }
                    }
                    else sb.Append(c);
                }
                if (!closed)
                {
                    error = "unterminated brace";
                    return false;
                }
                while (i < t.Length && char.IsWhiteSpace(t[i])) i++;
                if (i < t.Length && t[i] != ';')
                {
                    error = "text after a braced value";
                    return false;
                }
                value = sb.ToString();
            }
            else
            {
                int end = t.IndexOf(';', i);
                value = (end < 0 ? t[i..] : t[i..end]).Trim();
                if (value.AsSpan().IndexOfAny('{', '}') >= 0)
                {
                    error = "a value with { or } must be in braces";
                    return false;
                }
                i = end < 0 ? t.Length : end;
            }
            if (i < t.Length) i++;
            if (!settings.TryAdd(key, value))
            {
                error = $"sets {key} twice";
                return false;
            }
        }
        return true;
    }
}
