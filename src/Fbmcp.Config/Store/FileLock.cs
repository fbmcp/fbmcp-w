// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

namespace Fbmcp.Config.Store;

/// <summary>
/// An exclusive lock held by opening a file with no sharing. Works across processes (the CLI and
/// the service) and across threads. Released when disposed.
/// </summary>
public static class FileLock
{
    public static FileStream Acquire(string path, TimeSpan timeout)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        DateTime giveUp = DateTime.UtcNow + timeout;
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (DateTime.UtcNow < giveUp)
            {
                Thread.Sleep(Random.Shared.Next(5, 25));
            }
            catch (IOException ex)
            {
                throw new IOException($"The lock '{path}' is held by someone else for more than {timeout.TotalSeconds:0} seconds.", ex);
            }
        }
    }
}
