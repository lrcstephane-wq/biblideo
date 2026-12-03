using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Biblideo.App.Services;
using Biblideo.Core.Models;
using Biblideo.Core.Services;
using Microsoft.Win32;

namespace Biblideo.App.Views;

public partial class PlannerLicensesWindow : Window
{
    private readonly ILookup<string, (ClientRecord Client, BiblideoLicenseDetail Detail)> _trackedKeys;
    private PlannerRegister _register = PlannerRegister.Empty;
    private bool CanEdit { get; set; }
    private PlannerLicenseRow[]? _csv;

    internal PlannerLicensesWindow(IEnumerable<ClientLicenseSummary> clients)
    {
        _trackedKeys = clients.SelectMany(summary => summary.Licenses.Select(detail => (summary.Client, Detail: detail)))
            .ToLookup(item => item.Detail.License.KeyId);
        InitializeComponent();
        SourceInitialized += (_, _) => WindowAppearance.ApplyDarkTitleBar(this);
        Loaded += async (_, _) => await RunAsync(ReloadAsync);
    }

    private async Task ReloadAsync()
    {
        var usage = await NexusRegistryClient.LoadBiblideoUsageAsync();
        CanEdit = usage.CanEdit;
        _register = await NexusRegistryClient.ReadPlannerAsync();
        RefreshBatches();
        RefreshComparison();
        StatusText.Text = $"{_register.Licenses.Length} licence(s) renseignée(s) · {_register.Batches.Length} lot(s). {usage.Notice}".Trim();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RunAsync(ReloadAsync);

    private async void Read_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "CSV TopSolid Planner (*.csv)|*.csv", CheckFileExists = true };
        if (dialog.ShowDialog(this) != true) return;
        await RunAsync(async () =>
        {
            _csv = PlannerWorkflow.ReviewRows(PlannerCsv.Read(await File.ReadAllBytesAsync(dialog.FileName)));
            RefreshComparison();
        });
    }

    private async void CorrectMachineKeys_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (!CanEdit || _csv is not { } csv) return;
        var corrections = PlannerWorkflow.PreviewCsvMachineKeyCorrections(_register, csv);
        var count = corrections.Count(correction => !correction.IsPending);
        if (count == 0) return;

        if (!IdeoDialog.Confirm("Corriger les préfixes 0x",
                $"{count} licence(s) seront rétablies en Machine selon le CSV. Le rattachement, l’échéance et le suivi seront conservés.",
                primaryLabel: "Appliquer les corrections")) return;

        await NexusRegistryClient.CorrectPlannerMachineKeysAsync(_register.Revision, csv);
        await ReloadAsync();
        StatusText.Text = $"{count} préfixe(s) 0x rétabli(s) dans le registre Nexus.";
    });

    private void RefreshComparison()
    {
        if (_csv is null) return;
        var registered = _register.Licenses.ToDictionary(license => license.Row.Identity);
        var corrections = PlannerWorkflow.PreviewCsvMachineKeyCorrections(_register, _csv);
        var byMachineKey = corrections.ToDictionary(correction => correction.Corrected.Row.Identity);
        var prefixlessIdentities = corrections.Select(correction => correction.Original.Row.Identity).ToHashSet();
        var pendingCount = corrections.Count(correction => correction.IsPending);
        var actionable = corrections.Length - pendingCount;
        CorrectMachineKeysButton.IsEnabled = CanEdit && actionable > 0;
        var csvIdentities = _csv.Select(row => row.Identity).ToHashSet();
        var rows = _csv.Select(row =>
        {
            var expiry = PlannerCsv.TryDate(row.ExpirationDate, out var date) ? date : (DateOnly?)null;
            if (!registered.TryGetValue(row.Identity, out var current))
            {
                if (byMachineKey.TryGetValue(row.Identity, out var correction))
                    return new ComparisonRow(row.CompanyName, row.Key, row.Module, ShowDate(expiry),
                        ShowDate(correction.Original.ConfirmedUntil), correction.IsPending
                            ? "Préfixe 0x manquant · lot en attente"
                            : "Préfixe 0x manquant · correction proposée");
                var explicitUserKey = row.MachineKey.Length > 2
                    && csvIdentities.Contains((row with { MachineKey = string.Empty, UserKey = row.MachineKey[2..] }).Identity);
                var tracked = PlannerWorkflow.FindTrackedCsvLicenses(row, _register, _trackedKeys, !explicitUserKey,
                    out var prefixless, out var otherCandidates);
                var trackedDate = tracked.Length == 1 ? DateOnly.FromDateTime(tracked[0].License.ExpiryDate) : (DateOnly?)null;
                var result = (tracked.Length, prefixless) switch
                {
                    (0, _) when otherCandidates => "Clé trouvée · vérifier la société ou le module",
                    (0, _) => "Clé absente du suivi Nexus",
                    (> 1, _) => "Clé suivie · vérifier le module sur la fiche",
                    (1, true) when expiry != trackedDate => "Mail sans 0x · écart d’échéance · compléter pour Planner",
                    (1, true) => "Mail sans 0x · échéance identique · compléter pour Planner",
                    _ when expiry != trackedDate => "Écart d’échéance · données Planner à compléter",
                    _ => "Échéance identique · données Planner à compléter"
                };
                return new ComparisonRow(row.CompanyName, row.Key, row.Module, ShowDate(expiry), ShowDate(trackedDate), result);
            }

            var differences = new List<string>();
            if (expiry != current.ConfirmedUntil) differences.Add("Échéance");
            if (!string.Equals(row.ContactEmail, current.Row.ContactEmail, StringComparison.OrdinalIgnoreCase)) differences.Add("Destinataire");
            if (!string.Equals(row.CompanyReference, current.Row.CompanyReference, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(row.CompanyName, current.Row.CompanyName, StringComparison.OrdinalIgnoreCase)) differences.Add("Société");
            return new ComparisonRow(row.CompanyName, row.Key, row.Module, ShowDate(expiry), ShowDate(current.ConfirmedUntil),
                differences.Count == 0 ? "Concorde" : $"Écart · {string.Join(", ", differences)}");
        }).Concat(_register.Licenses.Where(license => !csvIdentities.Contains(license.Row.Identity) && !prefixlessIdentities.Contains(license.Row.Identity))
            .Select(license => new ComparisonRow(license.Row.CompanyName, license.Row.Key, license.Row.Module, "—",
                ShowDate(license.ConfirmedUntil), "Licence Nexus absente du CSV"))).ToArray();
        ReviewGrid.ItemsSource = rows;
        var pendingText = pendingCount > 0 ? $" · {pendingCount} préfixe(s) dans un lot en attente" : string.Empty;
        ReviewResultText.Text = $"{rows.Count(row => row.Result != "Concorde")} écart(s) sur {rows.Length} ligne(s) · "
            + $"{actionable} préfixe(s) 0x à rétablir{pendingText}.";
    }

    private void FitColumns_Click(object sender, RoutedEventArgs e)
    {
        DataGrid[] grids = PlannerTabs.SelectedItem == ReviewTab ? [ReviewGrid] : [BatchGrid, BatchLinesGrid];
        foreach (var grid in grids)
        {
            foreach (var column in grid.Columns) column.Width = DataGridLength.SizeToHeader;
            grid.UpdateLayout();
            foreach (var column in grid.Columns) column.Width = DataGridLength.Auto;
        }
    }

    private static string ShowDate(DateOnly? date) => date?.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) ?? "—";
    private sealed record ComparisonRow(string Company, string Key, string Module, string CsvExpiry, string NexusExpiry, string Result);

    private void RefreshBatches()
    {
        var actual = _register.Licenses.ToDictionary(row => row.Row.Identity, row => row.ConfirmedUntil);
        BatchGrid.ItemsSource = Enumerable.Reverse(_register.Batches).Select(batch =>
        {
            var lines = batch.Lines.Select(line =>
            {
                if (!actual.TryGetValue(line.Identity, out var confirmed))
                    confirmed = _register.Licenses.FirstOrDefault(license => PlannerWorkflow.IsMachineKeyCorrection(license, line.License))
                        ?.ConfirmedUntil ?? line.License.ConfirmedUntil;
                return new BatchLine(line, confirmed);
            }).ToArray();
            return new BatchView(batch, lines);
        }).ToArray();
        BatchSelection_Changed(this, null);
    }

    private void BatchSelection_Changed(object sender, SelectionChangedEventArgs? e)
    {
        if (BatchLinesGrid is null || ExportAgainButton is null || CancelBatchButton is null) return;
        var batch = BatchGrid.SelectedItem as BatchView;
        BatchLinesGrid.ItemsSource = batch?.Lines;
        ExportAgainButton.IsEnabled = CancelBatchButton.IsEnabled = CanEdit && batch is { Batch.Cancelled: false, Remaining: > 0 };
    }

    private async void ExportAgain_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (!CanEdit || BatchGrid.SelectedItem is not BatchView { Batch.Cancelled: false } batch) return;
        var path = ChooseCsv(this, batch.Batch);
        if (path is null) return;
        var latest = await NexusRegistryClient.ReadPlannerAsync();
        if (latest.Revision != _register.Revision)
            throw new InvalidOperationException("Le registre a changé. Actualise avant de réexporter.");
        await SaveCsvAsync(path, batch.Lines.Where(line => line.IsPending).Select(line => line.Line));
        StatusText.Text = "CSV des lignes en attente réexporté.";
    });

    private async void CancelBatch_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (!CanEdit || BatchGrid.SelectedItem is not BatchView { Batch.Cancelled: false } batch
            || !IdeoDialog.Confirm("Annuler l’attente de ce lot", "Les droits encore en attente redeviendront disponibles pour un prochain lot. Si le CSV a déjà été importé, vérifie d’abord dans le Planner.",
                primaryLabel: "Annuler l’attente")) return;
        await NexusRegistryClient.CancelPlannerBatchAsync(_register.Revision, batch.Batch.Id);
        await ReloadAsync();
    });

    internal static string? ChooseCsv(Window? owner, PlannerBatch batch)
    {
        var dialog = new SaveFileDialog { Filter = "CSV TopSolid Planner (*.csv)|*.csv", DefaultExt = ".csv",
            FileName = $"Biblideo_Planner_{batch.CreatedAt:yyyyMMdd}_{batch.Id.ToString("N")[..8]}.csv", OverwritePrompt = true };
        return dialog.ShowDialog(owner) == true ? dialog.FileName : null;
    }

    internal static async Task SaveCsvAsync(string path, IEnumerable<PlannerRenewal> lines)
    {
        var temp = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllBytesAsync(temp, PlannerCsv.Write(lines));
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    private async Task RunAsync(Func<Task> action)
    {
        IsEnabled = false;
        try { await action(); }
        catch (Exception error) { IdeoDialog.Warning("Licences Planner", error.Message); }
        finally { IsEnabled = true; }
    }

    private sealed record BatchView(PlannerBatch Batch, BatchLine[] Lines)
    {
        public int Remaining => Lines.Count(line => line.IsPending);
        public string Status => Batch.Cancelled ? "Attente annulée" : $"{Lines.Length - Remaining}/{Lines.Length} confirmé(s)";
    }

    private sealed record BatchLine(PlannerRenewal Line, DateOnly Actual)
    {
        public string Company => Line.License.Row.CompanyName;
        public string Key => Line.License.Row.Key;
        public string Module => Line.License.Row.Module;
        public DateOnly Expected => Line.RequestedUntil;
        public bool IsPending => Actual < Expected;
        public string Status => Actual == Expected ? "Confirmée" : Actual > Expected ? "Date confirmée supérieure"
            : Actual > Line.License.ConfirmedUntil ? "Écart · à vérifier" : "En attente";
    }
}
