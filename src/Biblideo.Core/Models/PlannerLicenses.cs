using System.Text.Json.Serialization;
using Biblideo.Core.Services;

namespace Biblideo.Core.Models;

public sealed record PlannerLicenseRow(string Product, string Version, string Module, string CompanyName,
    string CompanyReference, string CompanyAddress, string ContactName, string ContactPhone, string ContactEmail,
    string MachineKey, string UserKey, string ExpirationDate)
{
    [JsonIgnore] public string Key => MachineKey.Length != 0 ? MachineKey : UserKey;
    [JsonIgnore] public string KeyId => LicenseManagementService.KeyFingerprint(Key);
    [JsonIgnore] public string Identity => string.Join("\u001f", Product.ToUpperInvariant(), Version.ToUpperInvariant(),
        Module.ToUpperInvariant(), KeyId);
}

public enum LicenseRenewalFrequency
{
    Unspecified = 0,
    Monthly = 1,
    Quarterly = 3,
    Annual = 12
}

[Flags]
public enum PlannerExportBlocker
{
    None = 0,
    Frequency = 1,
    PlannerData = 2,
    Pending = 4
}

public sealed record PlannerLicense(Guid ClientId, PlannerLicenseRow Row, DateOnly ConfirmedUntil, string MailModule,
    string? PreviousUserKey = null)
{
    [JsonIgnore] public string? PreviousIdentity => PreviousUserKey is null ? null
        : (Row with { MachineKey = string.Empty, UserKey = PreviousUserKey }).Identity;
}

public sealed record PlannerMachineKeyCorrection(PlannerLicense Original, PlannerLicense Corrected, bool IsPending);

public sealed record PlannerRenewal(PlannerLicense License, DateOnly RequestedUntil)
{
    [JsonIgnore] public string Identity => License.Row.Identity;
}

public sealed record PlannerBatch(Guid Id, DateTimeOffset CreatedAt, string Operator, PlannerRenewal[] Lines, bool Cancelled = false);
public sealed record PlannerAudit(DateTimeOffset Timestamp, string Operator, string Action, Guid? BatchId, int Count);
public sealed record PlannerRegister(long Revision, PlannerLicense[] Licenses, PlannerBatch[] Batches, PlannerAudit[] Audit,
    Dictionary<Guid, LicenseRenewalFrequency>? ClientFrequencies = null)
{
    public LicenseRenewalFrequency FrequencyFor(Guid clientId) =>
        ClientFrequencies?.GetValueOrDefault(clientId) ?? LicenseRenewalFrequency.Unspecified;

    public static PlannerRegister Empty { get; } = new(0, [], [], []);
}

public sealed record PlannerReceipt(Guid? ClientId, ParsedLicenseMessage Message);
