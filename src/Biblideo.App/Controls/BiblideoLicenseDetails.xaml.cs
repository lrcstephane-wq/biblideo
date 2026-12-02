using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Biblideo.App.Services;
using Biblideo.App.ViewModels;
using Biblideo.App.Views;
using Biblideo.Core.Services;
using Biblideo.Core.Models;

namespace Biblideo.App.Controls;

public partial class BiblideoLicenseDetails : UserControl
{
    private readonly OutlookMsgReader _reader = new();
    private ClientRecord? _client;
    private int _displayVersion;

    private LicenseRenewalFrequency _shownFrequency;
    private static readonly IReadOnlyDictionary<string, DateOnly> NoPending = new Dictionary<string, DateOnly>();
    private static readonly FrequencyOption[] Frequencies = Enum.GetValues<LicenseRenewalFrequency>()
        .Select(value => new FrequencyOption(value, PlannerWorkflow.FrequencyLabel(value))).ToArray();

    public BiblideoLicenseDetails()
    {
        InitializeComponent();
        FrequencyBox.ItemsSource = Frequencies;
    }

    internal ClientModuleContext? Context { get; set; }
    internal event EventHandler? UsageChanged;

    internal void ShowLoading(string message)
    {
        _displayVersion++;
        _client = null;
        RenewalControls.Visibility = Visibility.Collapsed;
        KeysList.ItemsSource = null;
        CountText.Text = message;
        NoticeText.Text = string.Empty;
    }

    internal void Show(ClientLicenseSummary summary, NexusBiblideoUsage usage, IReadOnlyDictionary<string, DateOnly>? pending = null)
    {
        var version = ++_displayVersion;
        _client = summary.Client;
        _shownFrequency = summary.RenewalFrequency;
        FrequencyBox.SelectedItem = Frequencies.FirstOrDefault(option => option.Value == _shownFrequency) ?? Frequencies[0];
        FrequencyBox.IsEnabled = SaveFrequency.IsEnabled = AddLicense.IsEnabled = usage.CanEdit;
        RenewalControls.Visibility = Visibility.Visible;
        var view = new ClientLicenseRowViewModel(summary);
        CountText.Text = view.ValidLicenseDisplay;
        var notices = new List<string>();
        if (summary.Licenses.Count == 0) notices.Add("Aucune clé identifiée.");
        if (summary.UnreadableCount > 0) notices.Add($"{summary.UnreadableCount} mail(s) sans clé ou échéance lisible.");
        if (usage.Notice is not null) notices.Add(usage.Notice);
        NoticeText.Text = string.Join("\n", notices);
        DisplayRows(summary.Licenses, usage.CanEdit, "Lecture de la clé…", pending ?? NoPending);
        if (summary.Licenses.Any(detail => detail.Key is null))
            _ = LoadKeysAsync(summary.Licenses, usage.CanEdit, version, pending ?? NoPending);
    }

    private async Task LoadKeysAsync(IReadOnlyList<BiblideoLicenseDetail> details, bool canEdit, int version, IReadOnlyDictionary<string, DateOnly> pending)
    {
        IReadOnlyDictionary<string, string>? keys = null;
        try
        {
            keys = await _reader.ReadKeysAsync(details.Where(detail => detail.Key is null).ToArray());
        }
        catch (Exception)
        {
            // Les échéances indexées restent consultables si le mail ne peut être ouvert.
        }

        if (version == _displayVersion)
            DisplayRows(details, canEdit, "Clé indisponible", pending, keys);
    }

    private void DisplayRows(IReadOnlyList<BiblideoLicenseDetail> details, bool canEdit, string fallback,
        IReadOnlyDictionary<string, DateOnly> pending, IReadOnlyDictionary<string, string>? keys = null)
    {
        var today = DateTime.Today;
        KeysList.ItemsSource = details.Select(detail =>
        {
            var expired = detail.License.ExpiryDate.Date < today;
            var status = detail.IsUnused ? "Inutilisée" : expired ? "Expirée" : "Valide";
            var brush = detail.IsUnused ? "MutedBrush" : expired ? "WarningBrush" : "SuccessBrush";
            var key = detail.Key ?? keys?.GetValueOrDefault(detail.License.KeyId);
            var exportStatus = string.Empty;
            var exportBrush = "MutedBrush";
            if (!detail.IsUnused && PlannerWorkflow.IsRenewalWindow(DateOnly.FromDateTime(detail.License.ExpiryDate), DateOnly.FromDateTime(today)))
            {
                if (_client?.IsSubscribed != true) exportStatus = "CSV Planner · client hors abonnement";
                else
                {
                    var blockers = PlannerWorkflow.ExportBlockers(detail.RenewalProfile, _shownFrequency, pending);
                    exportStatus = blockers switch
                    {
                        PlannerExportBlocker.None => "CSV Planner · prête à exporter",
                        PlannerExportBlocker.Pending => "CSV Planner · déjà dans un lot en attente",
                        PlannerExportBlocker.Frequency => "CSV Planner · fréquence client à enregistrer",
                        PlannerExportBlocker.PlannerData => "CSV Planner · données de la licence à compléter",
                        _ => "CSV Planner · fréquence client et données de la licence à compléter"
                    };
                    exportBrush = PlannerWorkflow.NeedsExportSetup(blockers) ? "WarningBrush"
                        : blockers == PlannerExportBlocker.None ? "SuccessBrush" : "MutedBrush";
                }
            }

            return new DetailRow(detail, key ?? fallback, $"Échéance · {detail.License.ExpiryDate:dd/MM/yyyy}",
                status, (Brush)FindResource(brush), canEdit, key, exportStatus, (Brush)FindResource(exportBrush));
        }).ToArray();
    }

    private async void SaveFrequency_Click(object sender, RoutedEventArgs e)
    {
        if (_client is not { } client || Context is not { } context
            || FrequencyBox.SelectedItem is not FrequencyOption choice || choice.Value == _shownFrequency) return;
        IsEnabled = false;
        try
        {
            var register = await NexusRegistryClient.ReadPlannerAsync();
            if (register.FrequencyFor(client.MetadataId) != _shownFrequency)
                throw new InvalidOperationException("La fréquence a changé. Actualise la fiche.");
            await NexusRegistryClient.SetClientRenewalFrequencyAsync(context, register.Revision, client.MetadataId, choice.Value);
            UsageChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception error) { IdeoDialog.Warning("Fréquence non enregistrée", error.Message); }
        finally { IsEnabled = true; }
    }

    private async void AddLicense_Click(object sender, RoutedEventArgs e) => await EditLicenseAsync(null);

    private async void EditLicense_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: DetailRow row }) await EditLicenseAsync(row);
    }

    private async Task EditLicenseAsync(DetailRow? row)
    {
        if (_client is not { } client || Context is not { } context || row is { CanEditProfile: false }) return;
        IsEnabled = false;
        try
        {
            var register = await NexusRegistryClient.ReadPlannerAsync();
            if (_client != client || !IsVisible) return;
            var editor = new ClientLicenseEditorWindow(context, client, register, row?.Detail, row?.KeyValue)
            {
                Owner = Window.GetWindow(this)
            };
            if (editor.ShowDialog() == true) UsageChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception error) { IdeoDialog.Warning("Licence non enregistrée", error.Message); }
        finally { IsEnabled = true; }
    }

    private sealed record FrequencyOption(LicenseRenewalFrequency Value, string Label);

    private async void SetUsage_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton { Tag: DetailRow row } toggle || _client is not { } client || Context is not { } context) return;
        var detail = row.Detail;
        var unused = !detail.IsUnused;
        toggle.SetCurrentValue(ToggleButton.IsCheckedProperty, row.IsFollowed);
        if (unused && !IdeoDialog.Confirm("Marquer la clé comme inutilisée",
                $"Cette clé de {client.DisplayName} sera exclue du compteur et des alertes pour tous ses modules. Son échéance et son mail seront conservés.",
                primaryLabel: "Marquer inutilisée")) return;

        IsEnabled = false;
        try
        {
            await NexusRegistryClient.SetBiblideoUsageAsync(context, client.MetadataId, detail.UsageKeyId ?? detail.License.KeyId, unused);
            toggle.SetCurrentValue(ToggleButton.IsCheckedProperty, !unused);
            UsageChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception error)
        {
            IdeoDialog.Warning("Suivi de la clé indisponible", error.Message);
        }
        finally
        {
            IsEnabled = true;
        }
    }

    private sealed record DetailRow(BiblideoLicenseDetail Detail, string KeyText, string DateLabel,
        string StatusLabel, Brush StatusBrush, bool CanEdit, string? KeyValue, string ExportStatus, Brush ExportBrush)
    {
        public Visibility ExportStatusVisibility => ExportStatus.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        public string Context => string.Join(" · ", new[] { Detail.ModuleLabel ?? Detail.License.Module, Detail.ContactEmail }
            .Where(value => !string.IsNullOrWhiteSpace(value)));
        public bool CanEditProfile => CanEdit && KeyValue is not null;
        public string EditLabel => Detail.RenewalProfile is null ? "Compléter pour le Planner" : "Modifier les données Planner";
        public bool IsFollowed => !Detail.IsUnused;
        public string FollowLabel => IsFollowed ? "Suivie" : "Inutilisée";
        public string ActionLabel => IsFollowed ? "Marquer cette clé comme inutilisée" : "Remettre cette clé en suivi";
    }
}
