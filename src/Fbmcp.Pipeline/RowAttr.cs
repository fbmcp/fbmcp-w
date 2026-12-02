// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

namespace Fbmcp.Pipeline;

/// <summary>One deduplicated attribute of a record, as the bridge sorts and writes it.</summary>
internal struct RowAttr
{
    public string Key;
    public string Value;
    public string FirstValue;
    public List<string>? Values;
}
