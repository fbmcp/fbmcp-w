// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Serialization;

namespace Fbmcp.Config.Licensing;

[JsonConverter(typeof(JsonStringEnumConverter<LicenseState>))]
public enum LicenseState
{
    Valid = 0,
    ExpiringSoon = 1,
    GracePeriod = 2,
    Missing = 3,
    InvalidFormat = 4,
    UnknownKey = 5,
    InvalidSignature = 6,
    WrongProduct = 7,
    UnsupportedVersion = 8,
    Revoked = 9,
    ClockSkew = 10,
    NotYetValid = 11,
    Expired = 12,
}

public sealed record LicensePayload
{
    [JsonPropertyName("v")]
    public int V { get; set; } = 1;

    [JsonPropertyName("kid")]
    public string Kid { get; set; } = "";

    [JsonPropertyName("jti")]
    public string Jti { get; set; } = "";

    [JsonPropertyName("product")]
    public string Product { get; set; } = "";

    [JsonPropertyName("customer")]
    public string Customer { get; set; } = "";

    [JsonPropertyName("iat")]
    public long Iat { get; set; }

    [JsonPropertyName("nbf")]
    public long Nbf { get; set; }

    [JsonPropertyName("exp")]
    public long Exp { get; set; }

    [JsonPropertyName("warn_days")]
    public int WarnDays { get; set; } = 30;

    [JsonPropertyName("grace_days")]
    public int GraceDays { get; set; } = 14;

    [JsonPropertyName("max_major")]
    public int MaxMajor { get; set; }
}

public sealed record LicenseVerificationResult(
    LicenseState State,
    bool IsUsable,
    LicensePayload? Payload,
    string Reason,
    string Source = "",
    long? DaysRemaining = null,
    long? GraceDaysRemaining = null)
{
    internal Fbmcp.Config.Runtime.RuntimeSeal.LicenseProof? Proof { get; init; }
    public bool InGrace => State == LicenseState.GracePeriod;
    public bool ExpiringSoon => State == LicenseState.ExpiringSoon;
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = true)]
[JsonSerializable(typeof(LicensePayload))]
[JsonSerializable(typeof(LicenseVerificationResult))]
internal sealed partial class LicenseJsonContext : JsonSerializerContext;
