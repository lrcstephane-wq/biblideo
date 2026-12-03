using System.Globalization;
using System.Windows;
using Biblideo.App.Services;
using Biblideo.Core.Models;
using Biblideo.Core.Services;

namespace Biblideo.App.Views;

public partial class ClientLicenseEditorWindow : Window
{
    private static readonly CultureInfo French = CultureInfo.GetCultureInfo("fr-FR");
    private readonly ClientModuleContext _context;
    private readonly ClientRecord _client;
    private readonly PlannerLicense? _existing;
    private readonly string? _archivedKey;
    private readonly long _revision;

    internal ClientLicenseEditorWindow(ClientModuleContext context, ClientRecord client, PlannerRegister register,
        BiblideoLicenseDetail? detail, string? key)
    {
        _context = context;
        _client = client;
        _revision = register.Revision;
        _existing = detail?.RenewalProfile is { } profile
            ? register.Licenses.FirstOrDefault(row => row.ClientId == client.MetadataId && row.Row.Identity == profile.Row.Identity)
              ?? throw new InvalidOperationException("La licence a changé. Actualise la fiche.")
            : null;
        _archivedKey = _existing is null && detail is not null ? key : null;
        InitializeComponent();
        SourceInitialized += (_, _) => WindowAppearance.ApplyDarkTitleBar(this);
        ClientNameText.Text = client.DisplayName;

        var row = _existing?.Row;
        var known = register.Licenses.Where(license => license.ClientId == client.MetadataId).ToArray();
        var reference = known.Select(license => license.Row.CompanyReference).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        CompanyBox.Text = row?.CompanyName ?? client.DisplayName;
        ReferenceBox.Text = row?.CompanyReference ?? (reference.Length == 1 ? reference[0] : string.Empty);
        EmailBox.Text = row?.ContactEmail ?? detail?.ContactEmail ?? (client.Emails.Count == 1 ? client.Emails[0] : string.Empty);
        KeyBox.Text = row?.Key ?? key ?? string.Empty;
        VersionBox.Text = row?.Version ?? detail?.License.Version ?? "xx";
        MailModuleBox.Text = _existing?.MailModule ?? detail?.License.Module ?? string.Empty;
        var labels = new List<string> { "Mode Administrateur", "mode Utilisateur" };
        if (row is not null && !labels.Contains(row.Module)) labels.Add(row.Module);
        var suggestedLabel = MailModuleBox.Text.Length == 0 ? [] : register.Licenses
            .Where(item => item.MailModule == MailModuleBox.Text && item.Row.Version == VersionBox.Text)
            .Select(item => item.Row.Module).Distinct().Take(2).ToArray();
        ModuleBox.ItemsSource = labels;
        ModuleBox.SelectedItem = row?.Module ?? (suggestedLabel.Length == 1 ? suggestedLabel[0] : null);
        var expiry = _existing?.ConfirmedUntil ?? (detail is not null ? DateOnly.FromDateTime(detail.License.ExpiryDate) : (DateOnly?)null);
        ExpiryBox.Text = expiry?.ToString("dd/MM/yyyy", French) ?? string.Empty;
        ExpiryBox.IsReadOnly = detail is not null;
        var canRestorePrefix = detail is not null && PlannerCsv.CanRestoreMachinePrefix(KeyBox.Text, "0x" + KeyBox.Text);
        KeyBox.IsReadOnly = detail is not null && !canRestorePrefix;
        KeyHint.Visibility = canRestorePrefix ? Visibility.Visible : Visibility.Collapsed;
        VersionBox.IsReadOnly = _existing is not null || detail?.License.Version is { Length: > 0 };
        MailModuleBox.IsReadOnly = _existing is null && detail?.License.Module is { Length: > 0 };
        ModuleBox.IsEnabled = _existing is null;
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        ErrorText.Text = string.Empty;
        if (!DateOnly.TryParseExact(ExpiryBox.Text.Trim(), "dd/MM/yyyy", French, DateTimeStyles.None, out var expiry))
        {
            ErrorText.Text = "Renseigne l’échéance actuelle au format JJ/MM/AAAA.";
            return;
        }

        var key = KeyBox.Text.Trim();
        var machine = PlannerCsv.HasMachinePrefix(key);
        var prior = _existing?.Row;
        var row = new PlannerLicenseRow(prior?.Product ?? PlannerWorkflow.BiblideoProduct, VersionBox.Text.Trim(),
            ModuleBox.SelectedItem as string ?? string.Empty, CompanyBox.Text.Trim(), ReferenceBox.Text.Trim(),
            prior?.CompanyAddress ?? string.Empty, prior?.ContactName ?? string.Empty, prior?.ContactPhone ?? string.Empty,
            EmailBox.Text.Trim(), machine ? key : string.Empty, machine ? string.Empty : key,
            expiry.ToString(PlannerCsv.DateFormat, CultureInfo.InvariantCulture));
        if (PlannerCsv.Validate(row) is { } error)
        {
            ErrorText.Text = error;
            return;
        }

        SaveButton.IsEnabled = false;
        try
        {
            var license = new PlannerLicense(_client.MetadataId, row, expiry, MailModuleBox.Text.Trim());
            if (_archivedKey is not null)
                license = PlannerWorkflow.LinkArchivedKey(license, _archivedKey);
            await NexusRegistryClient.SaveClientLicenseAsync(_context, _revision, license, _existing?.Row.Identity);
            DialogResult = true;
        }
        catch (Exception exception) { ErrorText.Text = exception.Message; }
        finally { SaveButton.IsEnabled = true; }
    }
}
