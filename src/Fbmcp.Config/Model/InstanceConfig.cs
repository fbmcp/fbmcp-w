// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.ComponentModel;
using System.Text.Json.Serialization;

namespace Fbmcp.Config.Model;

/// <summary>
/// The instance config (<c>fbmcp.json</c>): settings of the machine and the process.
/// It is local only and never synced. Relative paths are relative to the file's folder.
/// </summary>
public sealed record InstanceConfig
{
    /// <summary>The only instance config format version fbmcp-w reads.</summary>
    public const int CurrentSchemaVersion = 1;

    [JsonPropertyName("$schema")]
    [Description("Optional link to the JSON Schema, for editors. Ignored by fbmcp-w.")]
    public string? Schema { get; set; }

    [Description("The config format version. Must be 1.")]
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    [Description("Required. The unique id of this instance: reported on every row, and its agent id towards the remote API. 1-128 letters, digits, '.', '_' and '-'.")]
    public string? InstanceId { get; set; }

    public RuntimeConfig Runtime { get; set; } = new();

    public NativePathsConfig Native { get; set; } = new();

    [Description("The folder with the workflow files (<id>.json).")]
    public string WorkflowsDir { get; set; } = "./workflows";

    public InstanceAuditConfig Audit { get; set; } = new();

    public RemoteConfig Remote { get; set; } = new();

    [Description("Where analyzed archives go after a cycle. Reported on every row.")]
    public BackupConfig Backup { get; set; } = new();

    [Description("Cycles: every workflow runs on a set of archives, then the archives are backed up.")]
    public CycleConfig Cycle { get; set; } = new();

    [Description("Offline licensing paths for fbmcp-w and the native libraries.")]
    public LicenseConfig License { get; set; } = new();
}

public sealed record LicenseConfig
{
    [Description("Folder checked for fbmcp-w.lic, fbme.lic, fbmp.lic, fbma.lic, fbmq.lic and fbmdr.lic when explicit paths are not set.")]
    public string Dir { get; set; } = "./licenses";

    [Description("Explicit path to fbmcp-w's license file. Overrides license.dir and environment variables.")]
    public string? Path { get; set; }

    [Description("Explicit path to fbme's license file. Overrides license.dir and FBME_LICENSE*.")]
    public string? FbmePath { get; set; }

    [Description("Explicit path to fbmp's license file. Overrides license.dir and FBMP_LICENSE*.")]
    public string? FbmpPath { get; set; }

    [Description("Explicit path to fbma's license file (API sources). Overrides license.dir and FBMA_LICENSE*.")]
    public string? FbmaPath { get; set; }

    [Description("Explicit path to fbmq's license file (database sources). Overrides license.dir and FBMQ_LICENSE*.")]
    public string? FbmqPath { get; set; }

    [Description("Explicit path to fbmdr's license file. Overrides license.dir and FBMDR_LICENSE*.")]
    public string? FbmdrPath { get; set; }
}

public sealed record BackupConfig
{
    [Description("The backup folder of this instance. Archives go to <dir>/<yyyy-MM-dd>/<cycleId>/, failed ones to <dir>/failed/<yyyy-MM-dd>/<cycleId>/.")]
    public string Dir { get; set; } = "./backup";

    [Description("copy keeps the archives where they are; move deletes them after the copy is checked.")]
    public BackupMode Mode { get; set; } = BackupMode.Copy;

    [Description("Delete the backup's day folders (<dir>/<yyyy-MM-dd>, <dir>/failed/<yyyy-MM-dd>) older than this many UTC days, after each cycle. Null: keep everything. The agent reports it to fbmcp-c.")]
    public int? RetentionDays { get; set; }
}

public sealed record CycleConfig
{
    [Description("The folder that scheduled cycles and `fbmcp cycle` without --archive take their archives from. Null: only archives passed in.")]
    public string? InputDir { get; set; }

    [Description("File name patterns (* and ?) of the files in inputDir. Case is ignored. Programs (by their first bytes or extension) and leftovers (~$ lock files, hidden, .partial and .tmp files) are never read.")]
    public IReadOnlyList<string> Patterns { get; set; } = ["*"];

    [Description("Include the sub-folders of inputDir.")]
    public bool Recursive { get; set; }

    [Description("Skip files changed less than this many seconds ago: they may still be written.")]
    public int SettleSec { get; set; } = 30;

    [Description("fbmcp serve starts a cycle this often. 0 means never.")]
    public int IntervalSec { get; set; }
}

public sealed record RuntimeConfig
{
    [Description("How many runs may execute at the same time.")]
    public int MaxConcurrentRuns { get; set; } = 4;

    [Description("Where runs keep their temporary files.")]
    public string WorkDir { get; set; } = "./work";

    [Description("Archives must be under one of these folders. Empty means no limit; required in remote mode.")]
    public IReadOnlyList<string> AllowedInputRoots { get; set; } = [];

    [Description("Remote mode: the only parser plugins, reporter plugins and plugin folders a workflow may load. Empty means none.")]
    public IReadOnlyList<string> AllowedPlugins { get; set; } = [];

    [Description("Remote mode: the only environment variables a workflow may read with ${env:NAME}. The API token, the audit key and KEYCLOAK_* are never allowed.")]
    public IReadOnlyList<string> AllowedEnv { get; set; } = [];

    [Description("Remote mode: reporter files (path, dead_letter_path, ca_file) must be under one of these folders. workDir is always allowed.")]
    public IReadOnlyList<string> AllowedOutputRoots { get; set; } = [];

    [Description("Remote mode: the hosts reporters may send to (url and proxy). The remote API's host is always allowed.")]
    public IReadOnlyList<string> AllowedReportHosts { get; set; } = [];

    [Description("Remote mode: the hosts API sources may read, as host or host:port (docs/features/sources.md). Empty means none.")]
    public IReadOnlyList<string> AllowedApiHosts { get; set; } = [];

    [Description("Remote mode: the API hosts that may also be read over plain http, for internal services without TLS. Each must be in allowedApiHosts.")]
    public IReadOnlyList<string> AllowedHttpApiHosts { get; set; } = [];

    [Description("Remote mode: the database servers database sources may read, as host or host:port (a socket folder for a local server). SQLite files must be under allowedInputRoots. Empty means none.")]
    public IReadOnlyList<string> AllowedConnections { get; set; } = [];

    [Description("A proxy for API sources, for networks that reach the internet only through one: http://proxy:3128 or https://proxy:3128. Every request goes through a CONNECT tunnel, so TLS runs to the API. Null: no proxy; the HTTPS_PROXY variable is never read.")]
    public string? HttpsProxy { get; set; }

    [Description("The proxy's Proxy-Authorization value (\"Basic ...\"). Use ${env:NAME}.")]
    public string? HttpsProxyAuthorization { get; set; }

    [Description("API hosts read directly, not through httpsProxy, as host or host:port: internal services the proxy cannot reach.")]
    public IReadOnlyList<string> NoProxyHosts { get; set; } = [];

    [Description("The plugs workflows may use as a source (docs/features/plugs.md): programs that fetch data from one website or service. Empty means none, in local mode too.")]
    public IReadOnlyList<PlugConfig> Plugs { get; set; } = [];
}

/// <summary>One plug of this instance: a program fbmcp-w may start. A workflow names it and never gives a path.</summary>
public sealed record PlugConfig
{
    [Description("The name workflows use in source.plug.name: small letters, digits and '-'.")]
    public string Name { get; set; } = "";

    [Description("The program's full path.")]
    public string Path { get; set; } = "";

    [Description("The hosts the plug may call, as host or host:port. fbmcp-w hands them to the plug, which refuses every other host.")]
    public IReadOnlyList<string> AllowedHosts { get; set; } = [];

    [Description("Seconds one fetch may take before the plug is stopped. Default 6 hours.")]
    public int TimeoutSec { get; set; } = 21600;
}

/// <summary>Where the native libraries are. Each value is a file or a folder; null uses the default.</summary>
public sealed record NativePathsConfig
{
    public string? Fbme { get; set; }
    public string? Fbmp { get; set; }
    public string? Fbmdr { get; set; }
    public string? Fbma { get; set; }
    public string? Fbmq { get; set; }

    [Description("Refuse native libraries that report other versions than the ones fbmcp-w was built and tested with.")]
    public bool CheckVersions { get; set; } = true;
}

public sealed record InstanceAuditConfig
{
    [Description("Where the audit trail is written.")]
    public string Dir { get; set; } = "./audit";

    [Description("The HMAC-SHA-256 key for audit entries. Use ${env:NAME}; never write the key itself here.")]
    public string? HmacKey { get; set; }

    [Description("Allow running without an HMAC key. For local development only.")]
    public bool AllowUnsigned { get; set; }
}

public sealed record RemoteConfig
{
    public bool Enabled { get; set; }

    [Description("The remote API's base URL (https).")]
    public string? BaseUrl { get; set; }

    public RemoteAuthConfig Auth { get; set; } = new();

    public RemoteSyncConfig Sync { get; set; } = new();

    [Description("The workflows this instance syncs and runs.")]
    public IReadOnlyList<string> Workflows { get; set; } = [];
}

public sealed record RemoteAuthConfig
{
    public RemoteAuthType Type { get; set; } = RemoteAuthType.Bearer;

    [Description("The token or API key. Use ${env:NAME}.")]
    public string? Token { get; set; }

    [Description("The header that carries an API key.")]
    public string HeaderName { get; set; } = "X-Api-Key";
}

public sealed record RemoteSyncConfig
{
    [Description("Seconds between config syncs.")]
    public int IntervalSec { get; set; } = 300;
}
