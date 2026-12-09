// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.IO.Enumeration;
using Fbmcp.Config.Model;

namespace Fbmcp.Pipeline;

/// <summary>What a file in the input folder is, from its first bytes (docs/features/cycles-and-backups.md).</summary>
public enum InputType
{
    /// <summary>A zip archive (<c>PK</c>) that is not a workbook.</summary>
    Zip,

    /// <summary>A cabinet archive (<c>MSCF</c>).</summary>
    Cab,

    /// <summary>An Excel workbook: a zip named <c>.xlsx</c> or <c>.xlsm</c>.</summary>
    Workbook,

    /// <summary>Anything else: a CSV, a log, JSON lines… Read by <c>file</c> workflows.</summary>
    Plain,

    /// <summary>A program or a script. Never read.</summary>
    Executable,

    /// <summary>A file left by another program: an Excel lock file, .DS_Store, a hidden or partial file. Never read.</summary>
    Junk,
}

/// <summary>
/// Sorts the files of the input folder, so the folder can take any file: archives go to archive workflows, workbooks
/// to workbook workflows, other files to file workflows, and programs and leftovers to none.
/// </summary>
public static class InputFiles
{
    private static readonly HashSet<string> ExecutableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".so", ".dylib", ".msi", ".bat", ".cmd", ".ps1", ".sh", ".app", ".com", ".scr", ".vbs", ".jar",
    };

    private static readonly HashSet<string> JunkNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Thumbs.db", "desktop.ini",
    };

    private static readonly HashSet<string> JunkExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".partial", ".tmp", ".crdownload", ".part",
    };

    /// <summary>What the file is. A file that cannot be opened is judged by its name.</summary>
    public static InputType Classify(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        string name = Path.GetFileName(path);
        string ext = Path.GetExtension(name);
        // An Excel lock file (~$book.xlsx) is left while the workbook is open; a dot file is hidden.
        if (name.StartsWith("~$", StringComparison.Ordinal) || name.StartsWith('.') || JunkNames.Contains(name) || JunkExtensions.Contains(ext))
            return InputType.Junk;
        if (ExecutableExtensions.Contains(ext)) return InputType.Executable;

        Span<byte> head = stackalloc byte[4];
        int n;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            n = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ByName(ext);
        }
        return ByHead(head[..n], ext);
    }

    /// <summary>The type from the first bytes and the extension.</summary>
    public static InputType ByHead(ReadOnlySpan<byte> head, string extension)
    {
        if (head.StartsWith("MZ"u8) || head.StartsWith("\u007fELF"u8) || head.StartsWith("#!"u8)
            || head.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xED, 0xFA, 0xCE]) || head.StartsWith((ReadOnlySpan<byte>)[0xCE, 0xFA, 0xED, 0xFE])
            || head.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xED, 0xFA, 0xCF]) || head.StartsWith((ReadOnlySpan<byte>)[0xCF, 0xFA, 0xED, 0xFE])
            || head.StartsWith((ReadOnlySpan<byte>)[0xCA, 0xFE, 0xBA, 0xBE]))
            return InputType.Executable;
        if (head.StartsWith("MSCF"u8)) return InputType.Cab;
        if (head.StartsWith("PK"u8)) return IsWorkbookName(extension) ? InputType.Workbook : InputType.Zip;
        return InputType.Plain;
    }

    private static InputType ByName(string ext) => ext.ToLowerInvariant() switch
    {
        ".cab" => InputType.Cab,
        ".zip" => InputType.Zip,
        ".xlsx" or ".xlsm" => InputType.Workbook,
        _ => InputType.Plain,
    };

    private static bool IsWorkbookName(string ext) =>
        ext.Equals(".xlsx", StringComparison.OrdinalIgnoreCase) || ext.Equals(".xlsm", StringComparison.OrdinalIgnoreCase);

    /// <summary>A file the input folder never passes on: a program or a leftover.</summary>
    public static bool Skipped(InputType type) => type is InputType.Executable or InputType.Junk;

    /// <summary>The input type an extract kind reads.</summary>
    public static InputType ReadBy(ArchiveKind kind) => kind switch
    {
        ArchiveKind.Zip or ArchiveKind.ZipWithCab => InputType.Zip,
        ArchiveKind.Cab or ArchiveKind.CabWithZip or ArchiveKind.CabWithCab => InputType.Cab,
        ArchiveKind.Xlsx => InputType.Workbook,
        _ => InputType.Plain,
    };

    /// <summary>
    /// For <c>file</c> and <c>xlsx</c> workflows: whether <c>extract.match</c> (globs on the name, extensions) takes the
    /// file. An empty match takes every file of the right type.
    /// </summary>
    public static bool Matches(MatchConfig match, string path)
    {
        ArgumentNullException.ThrowIfNull(match);
        string name = Path.GetFileName(path);
        bool ignoreCase = !match.CaseSensitive;
        StringComparison cmp = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (match.Extensions.Count > 0
            && !match.Extensions.Any(e => name.EndsWith(e.StartsWith('.') ? e : "." + e, cmp)))
            return false;
        if (match.Globs.Count > 0 && !match.Globs.Any(g => FileSystemName.MatchesSimpleExpression(g, name, ignoreCase)))
            return false;
        return true;
    }
}
