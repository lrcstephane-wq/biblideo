using System.Globalization;
using System.Net.Mail;
using System.Text;
using Biblideo.Core.Models;
using Microsoft.VisualBasic.FileIO;

namespace Biblideo.Core.Services;

public static class PlannerCsv
{
    private static readonly string[] Header = ["Product", "Version", "Module", "Company name", "Company reference",
        "Company address", "Contact name", "Contact phone", "Contact email", "Machine key", "User key", "Expiration date"];
    public const string DateFormat = "MM/dd/yyyy";

    private static readonly Encoding Windows1252 = GetEncoding();

    private static Encoding GetEncoding()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(1252, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    }

    public static PlannerLicenseRow[] Read(byte[] content)
    {
        string text;
        try { text = new UTF8Encoding(false, true).GetString(content).TrimStart('\uFEFF'); }
        catch (DecoderFallbackException) { text = Windows1252.GetString(content); }

        using var parser = new TextFieldParser(new StringReader(text)) { TrimWhiteSpace = false, HasFieldsEnclosedInQuotes = true };
        parser.SetDelimiters(";");
        try
        {
            if (!(parser.ReadFields() ?? []).SequenceEqual(Header, StringComparer.OrdinalIgnoreCase))
                throw new InvalidDataException("Les colonnes ne correspondent pas au modèle d’import TopSolid Planner.");
            var rows = new List<PlannerLicenseRow>();
            while (!parser.EndOfData)
            {
                var line = parser.LineNumber;
                if (parser.ReadFields() is not { Length: 12 } field)
                    throw new InvalidDataException($"Ligne {line} : 12 colonnes attendues.");
                rows.Add(new(field[0], field[1], field[2], field[3], field[4], field[5], field[6], field[7],
                    field[8], field[9], field[10], field[11]));
            }
            return rows.ToArray();
        }
        catch (MalformedLineException error)
        {
            throw new InvalidDataException($"CSV invalide à la ligne {error.LineNumber}.", error);
        }
    }

    public static byte[] Write(IEnumerable<PlannerRenewal> rows)
    {
        var lines = rows.Select(renewal =>
        {
            var r = renewal.License.Row;
            return Join([r.Product, r.Version, r.Module, r.CompanyName, r.CompanyReference, r.CompanyAddress,
                r.ContactName, r.ContactPhone, r.ContactEmail, r.MachineKey, r.UserKey,
                renewal.RequestedUntil.ToString(DateFormat, CultureInfo.InvariantCulture)]);
        });
        return Windows1252.GetBytes(string.Join("\r\n", lines.Prepend(Join(Header))) + "\r\n");
    }

    private static string Join(IEnumerable<string> fields) => string.Join(';', fields.Select(field =>
        field.IndexOfAny([';', '"', '\r', '\n']) < 0 ? field : $"\"{field.Replace("\"", "\"\"")}\""));

    public static bool TryDate(string value, out DateOnly date) =>
        DateOnly.TryParseExact(value.Trim(), DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    public static bool HasMachinePrefix(string key) => key.StartsWith("0x", StringComparison.OrdinalIgnoreCase);

    public static bool CanRestoreMachinePrefix(string previousKey, string correctedKey) =>
        !HasMachinePrefix(previousKey) && HasMachinePrefix(correctedKey)
        && previousKey.Length > 0 && previousKey.All(Uri.IsHexDigit)
        && string.Equals(correctedKey[2..], previousKey, StringComparison.OrdinalIgnoreCase);

    public static string? Validate(PlannerLicenseRow row)
    {
        if (new[] { row.Product, row.Version, row.Module, row.CompanyName, row.CompanyReference }.Any(string.IsNullOrWhiteSpace))
            return "Produit, version, module, société et référence sont requis.";
        if (!MailAddress.TryCreate(row.ContactEmail, out var address) || address.Address != row.ContactEmail)
            return "Adresse de réception invalide.";
        if ((row.MachineKey.Length == 0) == (row.UserKey.Length == 0)
            || row.MachineKey.Length != 0 && (!HasMachinePrefix(row.MachineKey)
                || row.MachineKey.Length <= 2 || !row.MachineKey[2..].All(Uri.IsHexDigit))
            || HasMachinePrefix(row.UserKey) || row.Key.Any(char.IsWhiteSpace))
            return "Une clé Machine (0x…) ou Utilisateur est requise, dans sa colonne.";
        if (!TryDate(row.ExpirationDate, out _)) return "Échéance invalide (format du CSV : MM/JJ/AAAA).";
        return null;
    }
}
