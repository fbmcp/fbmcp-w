// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

namespace Fbmcp.Cli;

/// <summary>Process exit codes (docs/features/cli.md).</summary>
public static class ExitCodes
{
    public const int Ok = 0;
    public const int Failed = 1;
    public const int InvalidConfig = 2;
    public const int PartialSuccess = 3;
    public const int LicenseError = 4;
    public const int Cancelled = 130;
}
