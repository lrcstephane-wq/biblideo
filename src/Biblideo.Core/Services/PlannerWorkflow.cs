using System.Globalization;
using Biblideo.Core.Models;

namespace Biblideo.Core.Services;

public static class PlannerWorkflow
{
    public static PlannerLicenseRow[] ReviewRows(IEnumerable<PlannerLicenseRow> rows) =>
        rows.Distinct().GroupBy(row => row with { ExpirationDate = string.Empty })
            .SelectMany(group => group.Any(row => !PlannerCsv.TryDate(row.ExpirationDate, out _))
                ? group
                : group.OrderByDescending(row => PlannerCsv.TryDate(row.ExpirationDate, out var date) ? date : default).Take(1))
            .ToArray();

    public const string BiblideoProduct = "Protection bibliothèque - Idéo";

    public static string FrequencyLabel(LicenseRenewalFrequency frequency) => frequency switch
    {
        LicenseRenewalFrequency.Monthly => "Mensuelle",
        LicenseRenewalFrequency.Quarterly => "Trimestrielle",
        LicenseRenewalFrequency.Annual => "Annuelle",
        _ => "Fréquence à renseigner"
    };

    public static bool IsRenewalWindow(DateOnly expiry, DateOnly today) =>
        expiry.DayNumber - today.DayNumber is >= 0 and < 7;

    public static DateOnly? SuggestedExpiry(DateOnly expiry, LicenseRenewalFrequency frequency)
    {
        var months = (int)frequency;
        return frequency is LicenseRenewalFrequency.Monthly or LicenseRenewalFrequency.Quarterly or LicenseRenewalFrequency.Annual
            && expiry <= DateOnly.MaxValue.AddMonths(-months) ? expiry.AddMonths(months) : null;
    }

    public static PlannerExportBlocker ExportBlockers(PlannerLicense? profile, LicenseRenewalFrequency frequency,
        IReadOnlyDictionary<string, DateOnly> pending)
    {
        if (profile is not null && pending.ContainsKey(profile.Row.Identity)) return PlannerExportBlocker.Pending;

        var blockers = frequency is LicenseRenewalFrequency.Monthly or LicenseRenewalFrequency.Quarterly or LicenseRenewalFrequency.Annual
            ? PlannerExportBlocker.None : PlannerExportBlocker.Frequency;
        if (profile is null || PlannerCsv.Validate(profile.Row) is not null
            || blockers == PlannerExportBlocker.None && SuggestedExpiry(profile.ConfirmedUntil, frequency) is null)
            blockers |= PlannerExportBlocker.PlannerData;
        return blockers;
    }

    public static bool NeedsExportSetup(PlannerExportBlocker blockers) =>
        (blockers & (PlannerExportBlocker.Frequency | PlannerExportBlocker.PlannerData)) != 0;

    public static PlannerRenewal[] BuildRenewals(PlannerRegister register, DateOnly today, IReadOnlySet<Guid> clients,
        ILookup<Guid, string> unused)
    {
        var pending = Pending(register);
        var renewals = new List<PlannerRenewal>();
        foreach (var license in register.Licenses)
        {
            var frequency = register.FrequencyFor(license.ClientId);
            if (!clients.Contains(license.ClientId) || !IsRenewalWindow(license.ConfirmedUntil, today)
                || IsUnused(license, unused) || ExportBlockers(license, frequency, pending) != PlannerExportBlocker.None
                || SuggestedExpiry(license.ConfirmedUntil, frequency) is not { } target) continue;
            renewals.Add(new(license, target));
        }
        return renewals.OrderBy(line => line.License.ConfirmedUntil).ThenBy(line => line.License.Row.CompanyName).ToArray();
    }

    public static bool IsUnused(PlannerLicense license, ILookup<Guid, string> unused) =>
        unused[license.ClientId].Contains(license.Row.KeyId)
        || unused[license.ClientId].Contains(LicenseManagementService.KeyFingerprint(license.Row.Key, normalizeMachine: false))
        || license.PreviousUserKey is { } previous && unused[license.ClientId].Contains(LicenseManagementService.KeyFingerprint(previous));

    public static string? ValidateRenewalExport(PlannerRenewal line) =>
        line.RequestedUntil <= line.License.ConfirmedUntil
            ? "La nouvelle échéance doit être postérieure à l’échéance actuelle."
            : PlannerCsv.Validate(line.License.Row);

    public static PlannerLicense LinkArchivedKey(PlannerLicense license, string archivedKey)
    {
        if (license.Row.KeyId == LicenseManagementService.KeyFingerprint(archivedKey)) return license;
        if (!PlannerCsv.CanRestoreMachinePrefix(archivedKey, license.Row.MachineKey))
            throw new InvalidOperationException("Pour corriger cette clé, ajoute 0x en conservant le reste du code.");
        return license with { PreviousUserKey = archivedKey };
    }

    public static PlannerLicense[] Merge(PlannerRegister register, IReadOnlyList<PlannerLicense> approved, string? originalIdentity = null)
    {
        if (approved.Count == 0 || approved.Any(row => row.ClientId == Guid.Empty || PlannerCsv.Validate(row.Row) != null)
            || approved.Select(row => row.Row.Identity).Distinct().Count() != approved.Count)
            throw new InvalidOperationException("Vérifie les champs et sélectionne une seule ligne par clé, produit, version et module.");

        var merged = register.Licenses.ToDictionary(row => row.Row.Identity);
        var pending = Pending(register);
        if (originalIdentity is not null && (approved.Count != 1 || !merged.ContainsKey(originalIdentity)))
            throw new InvalidOperationException("La licence a changé. Actualise la fiche.");
        foreach (var row in approved)
        {
            var identity = row.Row.Identity;
            if (originalIdentity is not null && originalIdentity != identity)
            {
                var old = merged[originalIdentity];
                if (old.ClientId != row.ClientId || !PlannerCsv.CanRestoreMachinePrefix(old.Row.Key, row.Row.MachineKey)
                    || (row.Row with { MachineKey = string.Empty, UserKey = old.Row.UserKey }).Identity != originalIdentity)
                    throw new InvalidOperationException("Seul le rétablissement du préfixe 0x est possible sur cette licence.");
                if (pending.ContainsKey(originalIdentity))
                    throw new InvalidOperationException("Ce code figure dans un lot en attente. Annule l’attente dans « Lots et contrôle CSV » avant de le corriger.");
                if (merged.ContainsKey(identity))
                    throw new InvalidOperationException("Cette clé Machine existe déjà dans le suivi. Vérifie les deux fiches avant de corriger.");
                merged.Remove(originalIdentity);
                merged.Add(identity, row with { ConfirmedUntil = old.ConfirmedUntil, PreviousUserKey = old.Row.UserKey });
                continue;
            }
            if (merged.TryGetValue(identity, out var existing))
            {
                if (existing.ClientId != row.ClientId)
                    throw new InvalidOperationException("Une licence existe déjà pour une autre fiche client.");
                if (row.PreviousUserKey is not null && (existing.MailModule != row.MailModule
                    || existing.PreviousUserKey is not null && existing.PreviousUserKey != row.PreviousUserKey))
                    throw new InvalidOperationException("Cette clé Machine est déjà associée à un autre droit. Vérifie les deux licences.");
                if (pending.ContainsKey(identity) && (row.ConfirmedUntil != existing.ConfirmedUntil
                    || (existing.Row with { ExpirationDate = row.Row.ExpirationDate }) != row.Row))
                    throw new InvalidOperationException("Annule ou termine le renouvellement en cours avant de modifier ses données d’export.");
                merged[identity] = row with
                {
                    ConfirmedUntil = existing.ConfirmedUntil > row.ConfirmedUntil ? existing.ConfirmedUntil : row.ConfirmedUntil,
                    PreviousUserKey = existing.PreviousUserKey ?? row.PreviousUserKey
                };
            }
            else merged.Add(identity, row);
        }

        if (merged.Values.GroupBy(row => row.Row.CompanyReference, StringComparer.OrdinalIgnoreCase)
            .Any(group => group.Select(row => row.ClientId).Distinct().Skip(1).Any()))
            throw new InvalidOperationException("Une référence société Planner doit rester rattachée à une seule fiche client.");

        if (merged.Values.Where(row => row.MailModule.Length > 0)
            .GroupBy(row => (row.Row.KeyId, row.Row.Version.ToUpperInvariant(), row.MailModule.ToUpperInvariant()))
            .Any(group => group.Skip(1).Any()))
            throw new InvalidOperationException("Le même module de mail a été attribué à plusieurs droits pour une même clé et version.");

        return merged.Values.ToArray();
    }

    public static Dictionary<string, DateOnly> Pending(PlannerRegister register)
    {
        var dates = register.Licenses.ToDictionary(row => row.Row.Identity, row => row.ConfirmedUntil);
        return register.Batches.Where(batch => !batch.Cancelled).SelectMany(batch => batch.Lines)
            .Where(line => dates.TryGetValue(line.Identity, out var expiry) && expiry < line.RequestedUntil)
            .GroupBy(line => line.Identity).ToDictionary(group => group.Key, group => group.Max(line => line.RequestedUntil));
    }

    public static PlannerLicense[] Confirm(PlannerRegister register, IReadOnlyList<PlannerReceipt> receipts)
    {
        var readable = receipts.Where(receipt => string.IsNullOrWhiteSpace(receipt.Message.Error)).ToArray();
        var repaired = RestoreMachinePrefixes(register, readable);
        var confirmed = repaired.ToDictionary(row => row.Row.Identity);
        var candidates = repaired.ToLookup(row => row.Row.KeyId);
        var historicalKeys = repaired.SelectMany(row => PreviousMailKeyIds(row).Select(keyId => (keyId, row)))
            .ToLookup(item => item.keyId, item => item.row);
        var exportAddresses = ReceiptExportAddresses(register);
        foreach (var receipt in readable)
        {
            var recipients = receipt.Message.Recipients.Select(LicenseManagementService.NormalizeEmail).ToHashSet();
            foreach (var item in receipt.Message.Licenses)
            {
                var date = DateOnly.FromDateTime(item.ExpiryDate);
                var exact = candidates[item.KeyId].Where(row => Matches(row, item)
                    && (receipt.ClientId is null || receipt.ClientId == row.ClientId)).ToArray();
                var matching = exact.Where(row => FindReceiptAddress(row, date, recipients, exportAddresses) is not null).ToArray();
                if (matching.Length == 0 && receipt.ClientId is { } owner)
                {
                    var archived = candidates[item.KeyId].Concat(historicalKeys[item.KeyId])
                        .Where(row => row.ClientId == owner && CompatibleMailFields(row, item)).Distinct().ToArray();
                    if (archived.Length == 1 && exportAddresses.Contains((owner, archived[0].Row.Identity, date)))
                        matching = archived;
                }
                if (matching.Length != 1) continue;
                var row = confirmed[matching[0].Row.Identity];
                if (date > row.ConfirmedUntil) confirmed[row.Row.Identity] = row with { ConfirmedUntil = date };
            }
        }
        return confirmed.Values.ToArray();
    }

    private static PlannerLicense[] RestoreMachinePrefixes(PlannerRegister register, PlannerReceipt[] receipts)
    {
        if (receipts.Length == 0) return register.Licenses;
        var pending = Pending(register);
        var readKeys = receipts.SelectMany(receipt => receipt.Message.Licenses.Select(item => (Receipt: receipt, Key: item)))
            .ToLookup(item => item.Key.KeyId);
        var repaired = register;
        var restoredIdentities = new Dictionary<string, string>();
        foreach (var license in register.Licenses)
        {
            var row = license.Row;
            var machineKey = "0x" + row.UserKey;
            if (row.MachineKey.Length != 0 || !PlannerCsv.CanRestoreMachinePrefix(row.UserKey, machineKey)
                || pending.ContainsKey(row.Identity)) continue;

            var corrected = license with { Row = row with { MachineKey = machineKey, UserKey = string.Empty } };
            bool HasMatchingMail(PlannerLicense candidate) => readKeys[candidate.Row.KeyId].Any(item =>
                item.Receipt.ClientId == license.ClientId && Matches(candidate, item.Key)
                && item.Receipt.Message.Recipients.Any(email =>
                    LicenseManagementService.NormalizeEmail(email) == LicenseManagementService.NormalizeEmail(row.ContactEmail)));
            if (!HasMatchingMail(corrected) || HasMatchingMail(license)) continue;

            // Une collision exige une vérification humaine. La licence existante reste disponible à l’écran.
            try
            {
                repaired = repaired with { Licenses = Merge(repaired, [corrected], row.Identity) };
                restoredIdentities.Add(row.Identity, corrected.Row.Identity);
            }
            catch (InvalidOperationException) { }
        }
        // Garder l’ordre du registre pour que la détection des modifications reste stable.
        if (restoredIdentities.Count == 0) return register.Licenses;
        var byIdentity = repaired.Licenses.ToDictionary(license => license.Row.Identity);
        return register.Licenses.Select(license => byIdentity[restoredIdentities.GetValueOrDefault(license.Row.Identity, license.Row.Identity)]).ToArray();
    }

    public static PlannerMachineKeyCorrection[] PreviewCsvMachineKeyCorrections(PlannerRegister register,
        IReadOnlyList<PlannerLicenseRow> csv)
    {
        if (csv.Count == 0) return [];
        var csvIdentities = csv.Select(row => row.Identity).ToHashSet();
        var registered = register.Licenses.Select(license => license.Row.Identity).ToHashSet();
        var pending = Pending(register);
        var machineRows = csv.Where(row => row.MachineKey.Length > 0 && PlannerCsv.Validate(row) is null).ToArray();
        var corrections = new List<PlannerMachineKeyCorrection>();
        foreach (var license in register.Licenses)
        {
            var row = license.Row;
            if (row.MachineKey.Length != 0 || csvIdentities.Contains(row.Identity)) continue;

            var matches = machineRows.Where(reference => PlannerCsv.CanRestoreMachinePrefix(row.UserKey, reference.MachineKey)
                && string.Equals(row.Product, reference.Product, StringComparison.OrdinalIgnoreCase)
                && string.Equals(row.Version, reference.Version, StringComparison.OrdinalIgnoreCase)
                && string.Equals(row.Module, reference.Module, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length == 0 || matches.Any(match => !string.Equals(row.CompanyReference, match.CompanyReference,
                    StringComparison.OrdinalIgnoreCase))) continue;

            var key = matches[0].MachineKey;
            var corrected = license with { Row = row with { MachineKey = key, UserKey = string.Empty } };
            if (registered.Contains(corrected.Row.Identity) || PlannerCsv.Validate(corrected.Row) is not null) continue;
            if (license.MailModule.Length > 0 && register.Licenses.Any(other => other.Row.KeyId == corrected.Row.KeyId
                && string.Equals(other.Row.Version, row.Version, StringComparison.OrdinalIgnoreCase)
                && string.Equals(other.MailModule, license.MailModule, StringComparison.OrdinalIgnoreCase))) continue;
            corrections.Add(new(license, corrected, pending.ContainsKey(row.Identity)));
        }

        var ambiguousMailModules = corrections.Where(correction => correction.Original.MailModule.Length > 0)
            .GroupBy(correction => (correction.Corrected.Row.KeyId, correction.Corrected.Row.Version.ToUpperInvariant(),
                correction.Corrected.MailModule.ToUpperInvariant()))
            .Where(group => group.Skip(1).Any()).SelectMany(group => group).ToHashSet();
        return corrections.GroupBy(correction => correction.Corrected.Row.Identity)
            .Where(group => group.Count() == 1).SelectMany(group => group)
            .Where(correction => !ambiguousMailModules.Contains(correction)).ToArray();
    }

    public static PlannerLicense[] ApplyCsvMachineKeyCorrections(PlannerRegister register, IReadOnlyList<PlannerLicenseRow> csv)
    {
        var applicable = PreviewCsvMachineKeyCorrections(register, csv).Where(correction => !correction.IsPending).ToArray();
        var current = register;
        foreach (var correction in applicable)
            current = current with { Licenses = Merge(current, [correction.Corrected], correction.Original.Row.Identity) };
        return current.Licenses;
    }

    public static BiblideoLicenseDetail[] FindTrackedCsvLicenses(PlannerLicenseRow row, PlannerRegister register,
        ILookup<string, (ClientRecord Client, BiblideoLicenseDetail Detail)> tracked, bool allowPrefixless,
        out bool prefixless, out bool hasOtherCandidates)
    {
        static bool SameCompanyName(string name, string expected) => !string.IsNullOrWhiteSpace(expected)
            && CultureInfo.InvariantCulture.CompareInfo.Compare(name, expected,
                CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace | CompareOptions.IgnoreSymbols) == 0;

        var clientIds = register.Licenses
            .Where(item => !string.IsNullOrWhiteSpace(row.CompanyReference)
                && string.Equals(row.CompanyReference.Trim(), item.Row.CompanyReference.Trim(), StringComparison.OrdinalIgnoreCase))
            .Select(item => item.ClientId).ToHashSet();
        var mailModules = register.Licenses.Where(item => item.MailModule.Length > 0
            && string.Equals(item.Row.Product, row.Product, StringComparison.OrdinalIgnoreCase)
            && string.Equals(item.Row.Version, row.Version, StringComparison.OrdinalIgnoreCase)
            && string.Equals(item.Row.Module, row.Module, StringComparison.OrdinalIgnoreCase))
            .Select(item => item.MailModule).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        BiblideoLicenseDetail[] Match(string keyId) => tracked[keyId].Where(item =>
            (clientIds.Count > 0 ? clientIds.Contains(item.Client.MetadataId)
                : SameCompanyName(item.Client.DisplayName, row.CompanyName) || SameCompanyName(item.Client.DisplayName, row.CompanyReference)
                  || SameCompanyName(item.Client.BaseName, row.CompanyName) || SameCompanyName(item.Client.BaseName, row.CompanyReference))
            && item.Detail.RenewalProfile is null
            && (string.IsNullOrWhiteSpace(item.Detail.License.Version)
                || string.Equals(item.Detail.License.Version, row.Version, StringComparison.OrdinalIgnoreCase))
            && (mailModules.Length == 0 || mailModules.Contains(item.Detail.License.Module ?? string.Empty, StringComparer.OrdinalIgnoreCase)))
            .Select(item => item.Detail).ToArray();

        prefixless = false;
        hasOtherCandidates = tracked.Contains(row.KeyId);
        var exact = Match(row.KeyId);
        if (exact.Length != 0 || !PlannerCsv.HasMachinePrefix(row.MachineKey)
            || row.MachineKey.Length <= 2 || row.UserKey.Length != 0) return exact;

        var bareKey = row.MachineKey[2..];
        if (!bareKey.All(Uri.IsHexDigit)) return exact;
        var bareKeyId = LicenseManagementService.KeyFingerprint(bareKey);
        hasOtherCandidates |= tracked.Contains(bareKeyId);
        if (!allowPrefixless) return exact;
        var bare = Match(bareKeyId);
        prefixless = bare.Length > 0;
        return bare;
    }

    public static bool IsMachineKeyCorrection(PlannerLicense license, PlannerLicense legacy) =>
        license.ClientId == legacy.ClientId && license.PreviousIdentity == legacy.Row.Identity;

    public static PlannerLicense[] MatchReceipt(PlannerRegister register, ParsedLicenseMessage message)
    {
        if (message.Licenses.Count == 0 || !string.IsNullOrWhiteSpace(message.Error)) return [];
        var recipients = message.Recipients.Select(LicenseManagementService.NormalizeEmail).ToHashSet();
        var exportAddresses = ReceiptExportAddresses(register);
        var result = new List<PlannerLicense>();
        foreach (var item in message.Licenses)
        {
            var date = DateOnly.FromDateTime(item.ExpiryDate);
            var candidates = register.Licenses.Where(row => Matches(row, item))
                .Select(row => (Row: row, Address: FindReceiptAddress(row, date, recipients, exportAddresses)))
                .Where(match => match.Address is not null).Take(2).ToArray();
            if (candidates.Length != 1) return [];
            var match = candidates[0];
            result.Add(match.Row with { Row = match.Row.Row with { ContactEmail = match.Address! } });
        }
        return result.Distinct().ToArray();
    }

    private static ILookup<(Guid Client, string Identity, DateOnly Expiry), string> ReceiptExportAddresses(PlannerRegister register) =>
        register.Batches.Where(batch => !batch.Cancelled)
            .SelectMany(batch => batch.Lines)
            .ToLookup(line => (line.License.ClientId, line.Identity, line.RequestedUntil), line => line.License.Row.ContactEmail);

    private static string? FindReceiptAddress(PlannerLicense license, DateOnly expiry, IReadOnlySet<string> recipients,
        ILookup<(Guid Client, string Identity, DateOnly Expiry), string> exportAddresses)
    {
        var registeredAddress = license.Row.ContactEmail;
        if (recipients.Contains(LicenseManagementService.NormalizeEmail(registeredAddress))) return registeredAddress;
        return exportAddresses[(license.ClientId, license.Row.Identity, expiry)]
            .FirstOrDefault(address => recipients.Contains(LicenseManagementService.NormalizeEmail(address)));
    }

    internal static IEnumerable<string> PreviousMailKeyIds(PlannerLicense license)
    {
        if (license.PreviousUserKey is not { } previous) return [];
        return new[] { previous, previous.ToLowerInvariant(), previous.ToUpperInvariant() }
            .Distinct(StringComparer.Ordinal).Select(key => LicenseManagementService.KeyFingerprint(key));
    }

    public static bool Matches(PlannerLicense row, ArchivedBiblideoLicense item) =>
        row.Row.KeyId == item.KeyId && MatchesMailFields(row, item);

    private static bool MatchesMailFields(PlannerLicense row, ArchivedBiblideoLicense item) =>
        row.MailModule.Length > 0
        && string.Equals(row.MailModule, item.Module, StringComparison.OrdinalIgnoreCase)
        && string.Equals(row.Row.Version, item.Version, StringComparison.OrdinalIgnoreCase);

    private static bool CompatibleMailFields(PlannerLicense row, ArchivedBiblideoLicense item) =>
        (string.IsNullOrEmpty(item.Module) || row.MailModule.Length == 0
            || string.Equals(row.MailModule, item.Module, StringComparison.OrdinalIgnoreCase))
        && (string.IsNullOrEmpty(item.Version) || string.Equals(row.Row.Version, item.Version, StringComparison.OrdinalIgnoreCase));
}
