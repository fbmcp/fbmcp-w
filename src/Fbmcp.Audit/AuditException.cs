// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

namespace Fbmcp.Audit;

/// <summary>The audit trail cannot be written, or was tampered with. Work that needs it must stop.</summary>
public sealed class AuditException : Exception
{
    public AuditException()
    {
    }

    public AuditException(string message) : base(message)
    {
    }

    public AuditException(string message, Exception inner) : base(message, inner)
    {
    }
}
