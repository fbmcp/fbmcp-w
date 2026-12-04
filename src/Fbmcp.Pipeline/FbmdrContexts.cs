// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmdr;

namespace Fbmcp.Pipeline;

/// <summary>Creates fbmdr contexts with the instance's fbmdr license (license.fbmdrPath, else license.dir/fbmdr.lic).</summary>
internal static class FbmdrContexts
{
    /// <summary>
    /// An fbmdr context for <paramref name="fbmdrConfig"/>. With <paramref name="licensePath"/> it uses that license file;
    /// without, fbmdr finds its own (FBMDR_LICENSE, FBMDR_LICENSE_FILE, fbmdr.lic). Throws when the license is not
    /// usable, so a run stops before it reads any input.
    /// </summary>
    public static FbmdrContext Create(string fbmdrConfig, string? licensePath)
    {
        FbmdrContext context = FbmdrContext.FromConfig(fbmdrConfig);
        try
        {
            FbmdrLicenseInfo license = licensePath is null ? context.GetLicenseInfo() : context.SetLicense(licensePath);
            if (!license.Usable)
            {
                throw new FbmdrException((Status)license.Status, $"fbmdr license: {license.State}");
            }
            return context;
        }
        catch
        {
            context.Dispose();
            throw;
        }
    }
}
