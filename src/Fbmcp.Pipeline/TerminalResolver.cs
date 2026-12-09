// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.RegularExpressions;
using Fbmcp.Config.Model;
using Fbmcp.Config.Native;
using Fbme;

namespace Fbmcp.Pipeline;

/// <summary>
/// Finds the terminal of each archive of a run (docs/features/terminals.md): the machine name, a regex on
/// the archive's name, or a regex on a file inside the archive or inside a sibling archive.
/// A holding archive is read once, however many log archives point to it. Problems never throw:
/// they become the result's error, and terminal.onMissing decides the value.
/// </summary>
internal sealed class TerminalResolver
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);

    private readonly WorkflowConfig _workflow;
    private readonly FbmeContext? _fbme;
    private readonly FbmeCancelToken _cancel;
    private readonly IReadOnlyList<string> _allowedRoots;
    private readonly Dictionary<string, (string? Text, string? File, string? Error)> _files = new(StringComparer.Ordinal);

    private readonly string _machineName;

    /// <param name="machineName">The name for terminal.source machineName; null: this computer's. The sandbox
    /// supplies one, because the server's own name would be wrong there.</param>
    public TerminalResolver(WorkflowConfig workflow, FbmeContext? fbme, FbmeCancelToken cancel, IReadOnlyList<string> allowedRoots,
        string? machineName = null)
    {
        _machineName = machineName ?? Environment.MachineName;
        _workflow = workflow;
        _fbme = fbme;
        _cancel = cancel;
        _allowedRoots = allowedRoots;
    }

    private TerminalConfig Config => _workflow.Terminal;

    public TerminalResult Resolve(string archive)
    {
        string source = SourceName(Config.Source);
        TerminalResult found = Config.Source switch
        {
            TerminalSource.None => new TerminalResult { Archive = archive, Source = source, Terminal = "" },
            TerminalSource.MachineName => new TerminalResult { Archive = archive, Source = source, Terminal = _machineName },
            TerminalSource.ArchiveName => FromText(archive, Path.GetFileName(archive), "the archive name"),
            _ => FromFile(archive),
        };
        if (found.Error is null)
        {
            return found;
        }
        return Config.OnMissing.Action switch
        {
            TerminalMissingAction.Empty => found with { Terminal = "" },
            TerminalMissingAction.Value => found with { Terminal = Config.OnMissing.Value ?? "" },
            _ => found with { Terminal = null },
        };
    }

    private TerminalResult FromText(string archive, string text, string what, string? holding = null, string? file = null)
    {
        var result = new TerminalResult { Archive = archive, Source = SourceName(Config.Source), HoldingArchive = holding, File = file };
        try
        {
            var re = new Regex(Config.Pattern!, RegexOptions.CultureInvariant | RegexOptions.Multiline, RegexTimeout);
            Match m = re.Match(text);
            if (!m.Success)
            {
                return result with { Error = $"terminal.pattern does not match {what}" };
            }
            Group g = re.GetGroupNames().Contains("terminal") ? m.Groups["terminal"] : m.Groups[1];
            string value = g.Value.Trim();
            return value.Length == 0
                ? result with { Error = $"terminal.pattern matched {what}, but its terminal group is empty" }
                : result with { Terminal = value };
        }
        catch (RegexMatchTimeoutException)
        {
            return result with { Error = $"terminal.pattern took too long on {what}" };
        }
    }

    private TerminalResult FromFile(string archive)
    {
        string holding = archive;
        if (Config.Archive is { } a)
        {
            string? name = HoldingName(Path.GetFileName(archive), a, out string? error);
            if (name is null)
            {
                return new TerminalResult { Archive = archive, Source = SourceName(Config.Source), Error = error };
            }
            holding = Path.Combine(Path.GetDirectoryName(archive) ?? "", name);
        }
        if (!_files.TryGetValue(holding, out var read))
        {
            read = Read(holding);
            _files[holding] = read;
        }
        return read.Error is not null
            ? new TerminalResult { Archive = archive, Source = SourceName(Config.Source), HoldingArchive = holding, File = read.File, Error = read.Error }
            : FromText(archive, read.Text!, $"'{read.File}' in '{Path.GetFileName(holding)}'", holding, read.File);
    }

    /// <summary>The holding archive's file name: terminal.archive.name with the match's groups filled in.</summary>
    internal static string? HoldingName(string archiveName, TerminalArchiveConfig a, out string? error)
    {
        error = null;
        try
        {
            var re = new Regex(a.Match, RegexOptions.CultureInvariant, RegexTimeout);
            Match m = re.Match(archiveName);
            if (!m.Success)
            {
                error = "terminal.archive.match does not match the archive name";
                return null;
            }
            string missing = "";
            string name = Regex.Replace(a.Name, @"\{([A-Za-z0-9_]+)\}", p =>
            {
                Group g = m.Groups[p.Groups[1].Value];
                if (!g.Success) missing = p.Groups[1].Value;
                return g.Value;
            }, RegexOptions.CultureInvariant, RegexTimeout);
            if (missing.Length > 0)
            {
                error = $"terminal.archive.name uses {{{missing}}}, which terminal.archive.match did not capture";
                return null;
            }
            return name;
        }
        catch (RegexMatchTimeoutException)
        {
            error = "terminal.archive.match took too long";
            return null;
        }
    }

    /// <summary>Reads terminal.file from <paramref name="holding"/>: its text, its path in the archive, or why not.</summary>
    private (string? Text, string? File, string? Error) Read(string holding)
    {
        IReadOnlyList<string> problems = InputGuard.Check([holding], _allowedRoots);
        if (problems.Count > 0)
        {
            return (null, null, problems[0]);
        }

        string file = Config.File!;
        bool path = file.Contains('/', StringComparison.Ordinal);
        ExtractConfig e = _workflow.Extract with
        {
            Folder = null,
            Match = new MatchConfig
            {
                Globs = path ? [] : [file],
                PathGlobs = path ? [file] : [],
                Recursive = true,
                CaseSensitive = false,
            },
            Strategy = ExtractStrategy.Callback,
            Callback = new CallbackConfig { Serial = true },
            Hints = new HintsConfig(),
        };
        if (Config.Kind is { } kind)
        {
            e = e with { Kind = kind, Format = null, InnerFormat = null };
        }

        long max = (long)Config.MaxFileKb * 1024;
        var bytes = new MemoryStream();
        string? found = null;
        string? error = null;
        try
        {
            FbmeRequest request = NativeMapping.ToFbmeRequest(e, [holding], FbmeOutputMode.Callback);
            // The validator refuses source archiveFile for plain files and workbooks, the only runs without fbme.
            FbmeContext fbme = _fbme ?? throw new InvalidOperationException("terminal.source archiveFile needs an archive input");
            using FbmeManifest m = fbme.Extract(request, (in FbmeChunk c) =>
            {
                string p = c.Path;
                if (found is not null && found != p)
                {
                    return FbmeCallbackAction.StopAll;
                }
                found = p;
                if (bytes.Length + c.Data.Length > max)
                {
                    error = $"'{p}' is larger than terminal.maxFileKb ({Config.MaxFileKb} KB)";
                    return FbmeCallbackAction.StopAll;
                }
                bytes.Write(c.Data);
                return c.Last ? FbmeCallbackAction.StopAll : FbmeCallbackAction.Continue;
            }, _cancel);
        }
        catch (FbmeException ex)
        {
            return (null, found, $"'{Path.GetFileName(holding)}' cannot be read: {ex.Message}");
        }
        if (error is not null)
        {
            return (null, found, error);
        }
        if (found is null)
        {
            return (null, null, $"'{file}' is not in '{Path.GetFileName(holding)}'");
        }
        return (Decode(bytes.ToArray(), Config.Encoding), found, null);
    }

    internal static string Decode(byte[] b, TerminalFileEncoding encoding)
    {
        switch (encoding)
        {
            case TerminalFileEncoding.Utf8: return Encoding.UTF8.GetString(b);
            case TerminalFileEncoding.Utf16Le: return Encoding.Unicode.GetString(b);
            case TerminalFileEncoding.Utf16Be: return Encoding.BigEndianUnicode.GetString(b);
            case TerminalFileEncoding.Latin1: return Encoding.Latin1.GetString(b);
        }
        if (b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF) return Encoding.UTF8.GetString(b, 3, b.Length - 3);
        if (b.Length >= 2 && b[0] == 0xFF && b[1] == 0xFE) return Encoding.Unicode.GetString(b, 2, b.Length - 2);
        if (b.Length >= 2 && b[0] == 0xFE && b[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(b, 2, b.Length - 2);

        // No BOM: text with a zero in most odd (or even) bytes is UTF-16 without a BOM, as in GenTrace.xml.
        int pairs = b.Length / 2, oddZeros = 0, evenZeros = 0;
        for (int i = 0; i + 1 < b.Length; i += 2)
        {
            if (b[i] == 0) evenZeros++;
            if (b[i + 1] == 0) oddZeros++;
        }
        if (pairs > 0 && oddZeros > pairs * 0.4 && evenZeros < pairs * 0.1) return Encoding.Unicode.GetString(b);
        if (pairs > 0 && evenZeros > pairs * 0.4 && oddZeros < pairs * 0.1) return Encoding.BigEndianUnicode.GetString(b);
        return Encoding.UTF8.GetString(b);
    }

    internal static string SourceName(TerminalSource s) => s switch
    {
        TerminalSource.MachineName => "machineName",
        TerminalSource.ArchiveName => "archiveName",
        TerminalSource.ArchiveFile => "archiveFile",
        _ => "none",
    };
}
