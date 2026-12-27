// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

namespace Fbmcp.Audit;

/// <summary>
/// Creates folders only their owner can open (0700), for the audit trail and
/// the run folders, which can briefly hold extracted log content. Existing folders are left as
/// they are.
/// </summary>
public static class PrivateDirectory
{
    public const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    public static DirectoryInfo Create(string path)
    {
        // CreateDirectory(path, mode) applies the mode to every folder it creates on the way.
        return Directory.CreateDirectory(path, OwnerOnly);
    }
}
