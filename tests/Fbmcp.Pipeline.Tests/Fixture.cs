// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.IO.Compression;
using System.Text;
using Fbmcp.Config.Loading;
using Fbmcp.Config.Model;
using Fbmcp.Native;

namespace Fbmcp.Pipeline.Tests;

/// <summary>A temporary run folder with a workflow and test archives.</summary>
internal sealed class Fixture : IDisposable
{
    public const string Pattern = "%{ts:iso8601} [%{level}] %{thread} %{logger}: %{msg}";

    public Fixture()
    {
        NativeLibraries.Initialize();
        Root = Path.Combine(Path.GetTempPath(), "fbmcp-pipeline-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(Root, "workflows"));
        Directory.CreateDirectory(Path.Combine(Root, "in"));
    }

    public string Root { get; }

    public string WorkDir => Path.Combine(Root, "work");

    public string Csv => Path.Combine(Root, "workflows", "out", "report.csv");

    public string Input(string name) => Path.Combine(Root, "in", name);

    /// <summary>Log lines: every 3rd is ERROR, every 5th WARN, the rest INFO.</summary>
    public static string LogLines(int count, int hour = 10)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < count; i++)
        {
            string level = i % 3 == 0 ? "ERROR" : i % 5 == 0 ? "WARN" : "INFO";
            var t = new DateTime(2026, 11, 29, hour, 0, 0, DateTimeKind.Utc).AddSeconds(i);
            sb.Append(System.Globalization.CultureInfo.InvariantCulture, $"{t:yyyy-MM-ddTHH:mm:ssZ} [{level}] t{i % 4} app: message {i}\n");
        }
        return sb.ToString();
    }

    /// <summary>A ZIP with (path, content, stored?) entries.</summary>
    public string Zip(string name, params (string Path, string Content, bool Stored)[] entries) =>
        ZipBytes(name, entries.Select(e => (e.Path, Encoding.UTF8.GetBytes(e.Content), e.Stored)).ToArray());

    public string ZipBytes(string name, params (string Path, byte[] Content, bool Stored)[] entries)
    {
        string path = Input(name);
        using (ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            foreach (var (entryPath, content, stored) in entries)
            {
                ZipArchiveEntry e = zip.CreateEntry(entryPath, stored ? CompressionLevel.NoCompression : CompressionLevel.Optimal);
                using Stream s = e.Open();
                s.Write(content);
            }
        }
        return path;
    }

    /// <summary>Writes the workflow and loads it. <paramref name="extra"/> is added inside the top object.</summary>
    public LoadedConfig<WorkflowConfig> Workflow(
        string extract = """{ "match": { "extensions": [".log"], "recursive": true } }""",
        string parse = $$"""{ "parser": "pattern", "settings": { "pattern": "{{Pattern}}" } }""",
        string? reporters = null,
        string attributes = """[ "level", "msg" ]""",
        string extra = "",
        IReadOnlyList<string>? sets = null,
        string id = "wf")
    {
        reporters ??= """[ { "type": "csv", "path": "out/report.csv" } ]""";
        string json = $$"""
            {
              "schemaVersion": 10,
              "id": "{{id}}",
              "extract": {{extract}},
              "parse": {{parse}},
              "report": { "attributes": {{attributes}}, "reporters": {{reporters}} }{{extra}}
            }
            """;
        string file = Path.Combine(Root, "workflows", id + ".json");
        File.WriteAllText(file, json);
        _fields = ["file", "line", .. System.Text.Json.Nodes.JsonNode.Parse(attributes)!.AsArray().Select(a => a!.GetValue<string>())];
        LoadedConfig<WorkflowConfig> loaded = ConfigLoader.LoadWorkflow(file, new LoadOptions { Sets = sets ?? [] });
        Assert.False(loaded.HasErrors, string.Join("; ", loaded.Issues));
        return loaded;
    }

    public RunResult Run(LoadedConfig<WorkflowConfig> wf, IReadOnlyList<string> archives,
        IRunObserver? observer = null, IReadOnlyList<string>? allowedRoots = null, string? fbmdrLicensePath = null,
        bool reportRun = false, CancellationToken ct = default) =>
        WorkflowRunner.Run(new RunRequest
        {
            Workflow = wf,
            Archives = archives,
            WorkDir = WorkDir,
            Observer = observer,
            AllowedInputRoots = allowedRoots ?? [],
            FbmdrLicensePath = fbmdrLicensePath,
            ReportRun = reportRun,
        }, ct);

    private List<string> _fields = [];

    /// <summary>
    /// The CSV rows without the header, sorted, so strategies with different orders compare equal.
    /// Only file, line and the workflow's attributes are kept, in their order: the other standard columns
    /// hold run ids and hashes that differ from run to run (see <see cref="CsvTable"/> for all columns).
    /// </summary>
    public List<string> CsvRows() =>
        [.. CsvTable().Select(r => string.Join(',', _fields.Select(f => r[f]))).Order(StringComparer.Ordinal)];

    /// <summary>Every CSV row as column name to value.</summary>
    public List<Dictionary<string, string>> CsvTable(string? path = null)
    {
        List<List<string>> rows = ParseCsv(File.ReadAllText(path ?? Csv));
        List<string> header = rows[0];
        return [.. rows.Skip(1).Select(r => header.Select((h, i) => (h, v: i < r.Count ? r[i] : "")).ToDictionary(x => x.h, x => x.v))];
    }

    /// <summary>RFC 4180 CSV: quoted fields may hold commas, quotes ("") and newlines.</summary>
    public static List<List<string>> ParseCsv(string text)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        bool quoted = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else field.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == ',') { row.Add(field.ToString()); field.Clear(); }
            else if (c == '\n')
            {
                row.Add(field.ToString());
                field.Clear();
                rows.Add(row);
                row = [];
            }
            else if (c != '\r') field.Append(c);
        }
        if (field.Length > 0 || row.Count > 0)
        {
            row.Add(field.ToString());
            rows.Add(row);
        }
        return rows;
    }

    public static string FbmeTestData(string relative)
    {
        string src = Environment.GetEnvironmentVariable("FBMCP_SRC") is { Length: > 0 } s ? s : Path.Combine(RepoRoot(), "..");
        return Path.GetFullPath(Path.Combine(src, "fbme", "testdata", relative));
    }

    public static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "fbmcp-w.slnx"))) return dir.FullName;
        }
        throw new InvalidOperationException("fbmcp-w.slnx not found");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // Leftover temp files are harmless.
        }
    }
}
