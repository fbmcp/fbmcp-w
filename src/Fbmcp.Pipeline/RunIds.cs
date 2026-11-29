// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;

namespace Fbmcp.Pipeline;

/// <summary>ULIDs: 48 bits of milliseconds and 80 random bits, in Crockford base32. They sort by time.</summary>
public static class RunIds
{
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    public static string New() => New(DateTimeOffset.UtcNow);

    public static string New(DateTimeOffset time)
    {
        Span<byte> bytes = stackalloc byte[16];
        long ms = time.ToUnixTimeMilliseconds();
        for (int i = 5; i >= 0; i--)
        {
            bytes[i] = (byte)(ms & 0xFF);
            ms >>= 8;
        }
        RandomNumberGenerator.Fill(bytes[6..]);

        // 128 bits as 26 base32 digits (the first digit carries 3 bits).
        Span<char> chars = stackalloc char[26];
        UInt128 value = 0;
        foreach (byte b in bytes)
        {
            value = (value << 8) | b;
        }
        for (int i = 25; i >= 0; i--)
        {
            chars[i] = Alphabet[(int)(value & 31)];
            value >>= 5;
        }
        return new string(chars);
    }

    public static bool IsValid(string id) =>
        id.Length == 26 && id[0] <= '7' && id.All(c => Alphabet.Contains(c, StringComparison.Ordinal));
}
