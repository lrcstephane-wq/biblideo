using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Biblideo.Core.Models;

namespace Biblideo.Core.Services;

public sealed partial class LicenseManagementService
{
    public static DateTime? ParseExpiryDate(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        var match = ExpiryDateRegex().Match(body);
        if (!match.Success) return null;
        return DateTime.TryParseExact(
            match.Groups["date"].Value,
            "dd/MM/yyyy",
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None,
            out var parsed)
            ? parsed.Date
            : null;
    }

    public LicenseInboxItem Match(ParsedLicenseMessage message, IReadOnlyList<ClientRecord> clients)
    {
        if (!string.IsNullOrWhiteSpace(message.Error))
            return new LicenseInboxItem { Message = message, MatchStatus = LicenseMatchStatus.Unreadable };

        var recipients = message.Recipients.Select(NormalizeEmail).Where(value => value.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var candidates = clients
            .Where(client => client.Emails.Select(NormalizeEmail).Any(email => recipients.Contains(email, StringComparer.OrdinalIgnoreCase)))
            .DistinctBy(client => client.MetadataId)
            .ToArray();
        if (candidates.Length == 1)
        {
            var address = candidates[0].Emails.Select(NormalizeEmail).First(email => recipients.Contains(email, StringComparer.OrdinalIgnoreCase));
            return new LicenseInboxItem { Message = message, MatchStatus = LicenseMatchStatus.Matched, MatchedClient = candidates[0], CandidateClients = candidates, MatchedAddress = address };
        }
        return new LicenseInboxItem
        {
            Message = message,
            MatchStatus = candidates.Length == 0 ? LicenseMatchStatus.Unmatched : LicenseMatchStatus.Ambiguous,
            CandidateClients = candidates
        };
    }

    public static IReadOnlyList<ArchivedBiblideoLicense> ParseLicenses(string? body) =>
        ReadLicenseFields(body).Select(field =>
        {
            var id = KeyFingerprint(field.Key);
            var label = field.Key.Length >= 9 ? $"{field.Key[..3]}…{field.Key[^4..]}" : $"Réf. {id[..8]}";
            return new ArchivedBiblideoLicense(id, label, field.ExpiryDate, field.Version, field.Module, KeyFingerprint(field.Key, normalizeMachine: false));
        }).ToArray();

    public static string? FindLicenseKey(string? body, string keyId) =>
        ReadLicenseFields(body).FirstOrDefault(field => KeyFingerprint(field.Key) == keyId).Key;

    public static string KeyFingerprint(string key, bool normalizeMachine = true)
    {
        if (normalizeMachine && key.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) key = key.ToUpperInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    }

    private static IEnumerable<(string Key, DateTime ExpiryDate, string? Version, string? Module)> ReadLicenseFields(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) yield break;
        string? key = null;
        string? version = null;
        string? module = null;
        foreach (Match field in LicenseFieldRegex().Matches(body))
        {
            if (field.Groups["version"].Success)
            {
                version = field.Groups["version"].Value;
                continue;
            }

            if (field.Groups["module"].Success)
            {
                module = field.Groups["module"].Value.Trim();
                continue;
            }

            if (field.Groups["key"].Success)
            {
                key = field.Groups["key"].Length > 0 ? field.Groups["key"].Value : null;
                continue;
            }

            if (key is not null && DateTime.TryParseExact(field.Groups["date"].Value, "dd/MM/yyyy",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var expiry))
                yield return (key, expiry, version, module);

            key = version = module = null;
        }
    }

    public ClientLicenseSummary Summarize(ClientRecord client, IReadOnlyList<ParsedLicenseMessage> messages, DateTime today,
        int warningDays, IEnumerable<string>? unusedKeys = null, IEnumerable<PlannerLicense>? registered = null,
        LicenseRenewalFrequency renewalFrequency = LicenseRenewalFrequency.Unspecified)
    {
        var unused = unusedKeys?.ToHashSet(StringComparer.Ordinal) ?? [];
        string UsageKey(ArchivedBiblideoLicense license) => unused.Contains(license.KeyId)
            ? license.KeyId : license.LegacyKeyId is { } legacy && unused.Contains(legacy) ? legacy : license.KeyId;
        var planner = (registered ?? []).ToLookup(row => row.Row.KeyId);
        var previousKeys = planner.SelectMany(group => group)
            .SelectMany(row => PlannerWorkflow.PreviousMailKeyIds(row).Select(keyId => (keyId, row)))
            .ToLookup(item => item.keyId, item => item.row);
        bool IsCovered(ArchivedBiblideoLicense license) => previousKeys[license.KeyId].Any(row =>
            (string.IsNullOrEmpty(license.Module) || string.Equals(row.MailModule, license.Module, StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrEmpty(license.Version) || string.Equals(row.Row.Version, license.Version, StringComparison.OrdinalIgnoreCase)))
            || planner[license.KeyId].Any(row =>
            PlannerWorkflow.Matches(row, license) || (row.MailModule.Length == 0 || string.IsNullOrEmpty(license.Module))
                && (string.IsNullOrEmpty(license.Version) || string.Equals(row.Row.Version, license.Version, StringComparison.OrdinalIgnoreCase)));
        var mailDetails = messages.Where(message => string.IsNullOrWhiteSpace(message.Error))
            .SelectMany(message => message.Licenses.Where(license => !IsCovered(license)).Select(license =>
            {
                var usageId = UsageKey(license);
                var recipients = message.Recipients.Select(NormalizeEmail).Where(email => email.Length > 0).Distinct().Take(2).ToArray();
                return new BiblideoLicenseDetail(license, message.FullPath, unused.Contains(usageId),
                    ContactEmail: recipients.Length == 1 ? recipients[0] : null, UsageKeyId: usageId);
            }));
        var legacyDetails = mailDetails.GroupBy(detail => detail.License.KeyId).SelectMany(LatestLegacyRights);
        var registeredDetails = planner.SelectMany(group => group).Select(row =>
        {
            var license = new ArchivedBiblideoLicense(row.Row.KeyId, string.Empty, row.ConfirmedUntil.ToDateTime(TimeOnly.MinValue),
                row.Row.Version, row.MailModule, KeyFingerprint(row.Row.Key, normalizeMachine: false));
            var usageId = UsageKey(license);
            if (!unused.Contains(usageId) && row.PreviousUserKey is { } previous && unused.Contains(KeyFingerprint(previous)))
                usageId = KeyFingerprint(previous);
            return new BiblideoLicenseDetail(license, string.Empty, unused.Contains(usageId), row.Row.Key, row.Row.Module,
                row.Row.ContactEmail, usageId, row);
        });
        var licenses = legacyDetails.Concat(registeredDetails)
            .OrderBy(detail => detail.IsUnused)
            .ThenBy(detail => detail.License.ExpiryDate)
            .ThenBy(detail => detail.License.KeyId, StringComparer.Ordinal)
            .ToArray();
        var active = licenses.Where(detail => !detail.IsUnused).ToArray();
        var currentDate = today.Date;
        var warningDate = currentDate.AddDays(Math.Clamp(warningDays, 0, (DateTime.MaxValue.Date - currentDate).Days));
        var expiry = active.FirstOrDefault()?.License.ExpiryDate.Date;
        var unreadable = messages.Count(message => !string.IsNullOrWhiteSpace(message.Error) || message.Licenses.Count == 0);
        int? days = expiry.HasValue ? (expiry.Value - currentDate).Days : null;
        var state = days switch
        {
            < 0 => ClientLicenseState.Expired,
            int remaining when remaining <= warningDays => ClientLicenseState.RenewSoon,
            int => ClientLicenseState.Valid,
            _ when unreadable > 0 => ClientLicenseState.Unreadable,
            _ when licenses.Length > 0 => ClientLicenseState.Unused,
            _ when !client.IsSubscribed => ClientLicenseState.OffSubscription,
            _ => ClientLicenseState.Missing
        };
        return new ClientLicenseSummary
        {
            Client = client,
            RenewalFrequency = renewalFrequency,
            ExpiryDate = expiry,
            MessageCount = messages.Count,
            ValidLicenseCount = active.Count(detail => detail.License.ExpiryDate.Date >= currentDate),
            Licenses = licenses,
            HasUpcomingRenewal = warningDays >= 0 && active.Any(detail => detail.License.ExpiryDate.Date >= currentDate
                && detail.License.ExpiryDate.Date <= warningDate),
            UnreadableCount = unreadable,
            State = state,
            DaysRemaining = days
        };
    }

    private static IEnumerable<BiblideoLicenseDetail> LatestLegacyRights(IEnumerable<BiblideoLicenseDetail> source)
    {
        var known = source.Where(detail => !string.IsNullOrEmpty(detail.License.Module))
            .GroupBy(detail => (detail.License.Version?.ToUpperInvariant(), detail.License.Module?.ToUpperInvariant())).ToArray();
        return known.Length <= 1
            ? [source.MaxBy(detail => detail.License.ExpiryDate)!]
            : known.Select(group => group.MaxBy(detail => detail.License.ExpiryDate)!);
    }

    public LicenseMoveResult MoveVerified(string sourcePath, string clientFolder)
    {
        try
        {
            if (!File.Exists(sourcePath)) throw new FileNotFoundException("Le mail source est introuvable.", sourcePath);
            Directory.CreateDirectory(clientFolder);
            var destination = Path.Combine(clientFolder, Path.GetFileName(sourcePath));
            if (File.Exists(destination))
            {
                if (FilesAreIdentical(sourcePath, destination))
                {
                    File.Delete(sourcePath);
                    return new LicenseMoveResult(sourcePath, destination, true, null);
                }
                destination = BuildUniqueDestination(clientFolder, Path.GetFileNameWithoutExtension(sourcePath), Path.GetExtension(sourcePath));
            }
            File.Copy(sourcePath, destination, false);
            if (!FilesAreIdentical(sourcePath, destination))
            {
                try { File.Delete(destination); } catch { }
                throw new IOException("La copie créée ne correspond pas au mail source. Le source a été conservé.");
            }
            File.Delete(sourcePath);
            return new LicenseMoveResult(sourcePath, destination, true, null);
        }
        catch (Exception exception)
        {
            return new LicenseMoveResult(sourcePath, null, false, exception.Message);
        }
    }

    public static string NormalizeEmail(string? value) => (value ?? string.Empty).Trim().Trim('<', '>').ToLowerInvariant();

    private static string BuildUniqueDestination(string folder, string baseName, string extension)
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var candidate = Path.Combine(folder, $"{baseName}__{stamp}{extension}");
        return File.Exists(candidate)
            ? Path.Combine(folder, $"{baseName}__{stamp}_{Guid.NewGuid():N}" + extension)
            : candidate;
    }

    private static bool FilesAreIdentical(string first, string second)
    {
        var firstInfo = new FileInfo(first);
        var secondInfo = new FileInfo(second);
        if (firstInfo.Length != secondInfo.Length) return false;
        using var sha = SHA256.Create();
        using var firstStream = File.OpenRead(first);
        var firstHash = sha.ComputeHash(firstStream);
        using var secondStream = File.OpenRead(second);
        var secondHash = sha.ComputeHash(secondStream);
        return firstHash.AsSpan().SequenceEqual(secondHash);
    }

    [GeneratedRegex(@"\bdate\s*=\s*(?<date>\d{2}/\d{2}/\d{4})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExpiryDateRegex();

    [GeneratedRegex(@"\bkey[^\S\r\n]*=[^\S\r\n]*[""']?(?<key>[^\s,;<>""']*)|\bdate[^\S\r\n]*=[^\S\r\n]*[""']?(?:(?<date>\d{2}/\d{2}/\d{4})\b|[^\s,;<>""']*)|\bversion[^\S\r\n]*=[^\S\r\n]*[""']?(?<version>[^\s,;<>""']+)|\bmodule[^\S\r\n]*=[^\S\r\n]*[""']?(?<module>[^,;<>""'\r\n]+?)(?=\s+\w+\s*=|[,;<>""'\r\n]|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LicenseFieldRegex();
}
