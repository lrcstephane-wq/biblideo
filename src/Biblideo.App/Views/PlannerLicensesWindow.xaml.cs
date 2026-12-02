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
    private static readonly CultureInfo French = CultureInfo.GetCultureInfo("fr-FR");
    private const string DisplayDate = "dd/MM/yyyy";
    private readonly ClientModuleContext _context;
    private readonly IReadOnlyDictionary<Guid, ParsedLicenseMessage[]> _archives;
    private PlannerRegister _register = PlannerRegister.Empty;
    private NexusBiblideoUsage? _usage;
    private ReviewLine[] _review = [];
    private DueLine[] _due = [];
    private DateOnly _cutoff;
    private bool _isPreview;

    internal PlannerLicensesWindow(ClientModuleContext context, IReadOnlyDictionary<Guid, ParsedLicenseMessage[]> archives)
    {
        _context = context;
        _archives = archives;
        InitializeComponent();
        SourceInitialized += (_, _) => WindowAppearance.ApplyDarkTitleBar(this);
        Language = System.Windows.Markup.XmlLanguage.GetLanguage("fr-FR");
        DataContext = this;
        var today = DateTime.Today;
        CutoffDate.SelectedDate = new DateTime(today.Year, today.Month, DateTime.DaysInMonth(today.Year, today.Month));
        Loaded += async (_, _) => await RunAsync(ReloadAsync);
    }

    internal NexusCustomer[] Customers { get; private set; } = [];
    public bool CanEdit => _usage?.CanEdit == true;
    public System.Collections.IEnumerable ClientChoices => Customers;

    private async Task ReloadAsync()
    {
        _usage = await NexusRegistryClient.LoadBiblideoUsageAsync();
        _register = await NexusRegistryClient.ReadPlannerAsync();
        Customers = await BiblideoClientDirectory.ReadAsync(_context);
        DataContext = null;
        DataContext = this;
        ReadButton.IsEnabled = LinkGroupButton.IsEnabled = CodeGroupButton.IsEnabled = CanEdit;
        if (_isPreview)
            CheckReview();
        else
            ShowSaved();
        RefreshBatches();
        RefreshDue();
        StatusText.Text = $"{_register.Licenses.Length} droit(s) enregistré(s) · {_register.Batches.Length} lot(s). {_usage.Notice}".Trim();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RunAsync(ReloadAsync);

    private async void Read_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "CSV TopSolid Planner (*.csv)|*.csv", CheckFileExists = true };
        if (!CanEdit || dialog.ShowDialog(this) != true || !ConfirmDiscardPreview()) return;
        await RunAsync(async () =>
        {
            var raw = PlannerCsv.Read(await File.ReadAllBytesAsync(dialog.FileName));
            var rows = PlannerWorkflow.ReviewRows(raw);
            var prior = _register.Licenses.ToDictionary(license => license.Row.Identity);
            _review = rows.Select(row =>
            {
                prior.TryGetValue(row.Identity, out var saved);
                var sameReference = _register.Licenses.Where(license => string.Equals(license.Row.CompanyReference,
                    row.CompanyReference, StringComparison.OrdinalIgnoreCase)).Select(license => license.ClientId).Distinct().ToArray();
                var byName = Customers.Where(client => SameName(client.Name, row.CompanyReference) || SameName(client.Name, row.CompanyName)).ToArray();
                Guid? clientId = saved?.ClientId ?? (sameReference.Length == 1 ? sameReference[0] : byName.Length == 1 ? byName[0].Id : null);
                return new ReviewLine(row, clientId, saved?.MailModule ?? string.Empty, selected: false);
            }).ToArray();

            var suggestions = _review.Where(row => row.ClientId.HasValue)
                .SelectMany(row => GetArchived(row).Where(mail => mail.Module is { Length: > 0 }
                    && PlannerCsv.TryDate(row.Source.ExpirationDate, out var date) && mail.ExpiryDate.Date == date.ToDateTime(TimeOnly.MinValue))
                    .Select(mail => (row.Source.Module, Code: mail.Module!)))
                .ToLookup(item => item.Module, item => item.Code, StringComparer.OrdinalIgnoreCase);
            foreach (var row in _review.Where(row => row.MailModule.Length == 0))
            {
                var codes = suggestions[row.Source.Module].Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if (codes.Length == 1 && suggestions.Where(group => !string.Equals(group.Key, row.Source.Module, StringComparison.OrdinalIgnoreCase))
                    .All(group => !group.Contains(codes[0], StringComparer.OrdinalIgnoreCase)))
                    row.MailModule = codes[0];
            }
            _isPreview = true;
            ReviewGrid.ItemsSource = _review;
            CheckReview();
            ReviewActionText.Text = $"{raw.Length} lignes lues · {rows.Length} droits à contrôler. Coche une ligne pour tester ou utilise « Cocher les lignes prêtes », puis enregistre.";
        });
    }

    private static bool SameName(string left, string right) =>
        ClientFolderNamingService.BuildCanonicalName(left) == ClientFolderNamingService.BuildCanonicalName(right);

    private void ReviewSaved_Click(object sender, RoutedEventArgs e)
    {
        if (ConfirmDiscardPreview()) ShowSaved();
    }

    private bool ConfirmDiscardPreview() =>
        !_isPreview || _review.All(row => row.SavedIdentity is not null) || IdeoDialog.Confirm(
            "Quitter l’aperçu du CSV", "Les lignes du CSV qui restent à enregistrer seront retirées de cet aperçu.",
            primaryLabel: "Quitter l’aperçu");

    private void ShowSaved()
    {
        _isPreview = false;
        ReviewActionText.Text = string.Empty;
        _review = _register.Licenses.OrderBy(license => license.Row.CompanyName).ThenBy(license => license.Row.Key)
            .Select(license => new ReviewLine(license.Row with
            {
                ExpirationDate = license.ConfirmedUntil.ToString(PlannerCsv.DateFormat, CultureInfo.InvariantCulture)
            }, license.ClientId, license.MailModule, selected: false, savedIdentity: license.Row.Identity)).ToArray();
        ReviewGrid.ItemsSource = _review;
        ReviewGrid.IsReadOnly = !CanEdit;
        CheckReview();
    }

    private IEnumerable<ArchivedBiblideoLicense> GetArchived(ReviewLine row)
    {
        if (row.ClientId is not { } clientId || !_archives.TryGetValue(clientId, out var messages)) return [];
        return messages.Where(message => string.IsNullOrWhiteSpace(message.Error))
            .SelectMany(message => message.Licenses).Where(mail => mail.KeyId == row.EditedRow.KeyId
                && string.Equals(mail.Version, row.Source.Version, StringComparison.OrdinalIgnoreCase));
    }

    private void LinkGroup_Click(object sender, RoutedEventArgs e)
    {
        Commit(ReviewGrid);
        if (!CanEdit || FocusedReviewLine() is not { ClientId: { } id } current)
        {
            ReviewActionText.Text = "Choisis une ligne, puis une fiche dans la colonne « Fiche client Nexus ».";
            return;
        }

        var targets = _review.Where(line => line.SavedIdentity is null && line.ClientId is null
            && string.Equals(line.Reference, current.Reference, StringComparison.OrdinalIgnoreCase)).ToArray();
        foreach (var line in targets) line.ClientId = id;
        CheckReview();
        var name = Customers.FirstOrDefault(client => client.Id == id)?.Name ?? current.Reference;
        ReviewActionText.Text = targets.Length == 0
            ? $"Aucune autre ligne sans fiche pour « {current.Reference} »."
            : $"Fiche « {name} » appliquée à {targets.Length} autre(s) ligne(s) de « {current.Reference} ». Coche les lignes à conserver, puis enregistre.";
    }

    private void CodeGroup_Click(object sender, RoutedEventArgs e)
    {
        Commit(ReviewGrid);
        if (!CanEdit || FocusedReviewLine() is not { } current || string.IsNullOrWhiteSpace(current.MailModule))
        {
            ReviewActionText.Text = "Choisis une ligne et renseigne son « Module mail » avec la valeur qui suit module= dans le mail TopSolid.";
            return;
        }

        var code = current.MailModule.Trim();
        var targets = _review.Where(line => string.IsNullOrWhiteSpace(line.MailModule)
            && string.Equals(line.Module, current.Module, StringComparison.OrdinalIgnoreCase)
            && string.Equals(line.Source.Version, current.Source.Version, StringComparison.OrdinalIgnoreCase)
            && string.Equals(line.Source.Product, current.Source.Product, StringComparison.OrdinalIgnoreCase)).ToArray();
        foreach (var line in targets) line.MailModule = code;
        CheckReview();
        ReviewActionText.Text = targets.Length == 0
            ? $"Aucune autre ligne sans code pour « {current.Module} », version {current.Source.Version}."
            : $"Code « {code} » recopié sur {targets.Length} autre(s) ligne(s) du module « {current.Module} ». Coche les lignes à conserver, puis enregistre.";
    }

    private ReviewLine? FocusedReviewLine() => ReviewGrid.SelectedItem as ReviewLine ?? ReviewGrid.CurrentItem as ReviewLine;

    private void SelectReady_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit || !_isPreview) return;
        CheckReview(selectReady: true);
        var selected = _review.Count(row => row.Selected);
        ReviewActionText.Text = selected == 0 ? "Aucune ligne prête à enregistrer. Consulte la colonne Contrôle."
            : $"{selected} ligne(s) prête(s) cochée(s). Vérifie les écarts éventuels avant d’enregistrer.";
    }

    private void Check_Click(object sender, RoutedEventArgs e)
    {
        var approved = CheckReview();
        var count = _review.Count(row => row.Selected);
        var issues = _review.Where(row => row is { Selected: true, CanSave: false })
            .GroupBy(row => row.Check).Select(group => $"{group.Count()} × {group.Key.TrimEnd('.')}").ToArray();
        ReviewActionText.Text = count == 0 ? "Coche d’abord les lignes à vérifier."
            : issues.Length == 0 ? $"Vérification terminée · {approved.Length} ligne(s) prête(s) à enregistrer. Les écarts éventuels sont indiqués dans la dernière colonne."
            : $"Vérification terminée · {string.Join(" · ", issues)}.";
        if (issues.Length > 0)
        {
            var first = _review.First(row => row is { Selected: true, CanSave: false });
            ReviewGrid.SelectedItem = first;
            ReviewGrid.ScrollIntoView(first);
        }
    }

    private void OpenReview_Click(object sender, RoutedEventArgs e) => PlannerTabs.SelectedItem = ReviewTab;

    private void FitColumns_Click(object sender, RoutedEventArgs e)
    {
        DataGrid[] grids = PlannerTabs.SelectedItem == ReviewTab ? [ReviewGrid]
            : PlannerTabs.SelectedItem == RenewalTab ? [DueGrid] : [BatchGrid, BatchLinesGrid];
        foreach (var grid in grids)
        {
            foreach (var column in grid.Columns) column.Width = DataGridLength.SizeToHeader;
            grid.UpdateLayout();
            foreach (var column in grid.Columns) column.Width = DataGridLength.Auto;
        }
    }

    private PlannerLicense[] CheckReview(bool selectReady = false)
    {
        Commit(ReviewGrid);
        var candidates = _review.Where(row => selectReady ? row.SavedIdentity is null : row.Selected).ToArray();
        var selected = candidates.ToHashSet();
        var duplicate = candidates.GroupBy(row => row.EditedRow.Identity).Where(group => group.Count() > 1)
            .Select(group => group.Key).ToHashSet();
        var approved = new List<PlannerLicense>();
        foreach (var line in _review)
        {
            var row = line.EditedRow;
            var error = PlannerCsv.Validate(row);
            if (line.ClientId is not { } clientId || Customers.All(client => client.Id != clientId))
                error = "Fiche client à choisir.";
            else if (line.SavedIdentity is { } saved && saved != row.Identity)
                error = "Le registre conserve l’identité de la licence. Passe par l’import pour une nouvelle clé.";
            else if (duplicate.Contains(row.Identity))
                error = "Plusieurs lignes cochées pour le même droit.";
            line.CanSave = error is null;
            if (error is not null)
            {
                line.Check = error;
                continue;
            }

            PlannerCsv.TryDate(row.ExpirationDate, out var date);
            var module = line.MailModule.Trim();
            var latest = GetArchived(line).Where(mail => string.Equals(mail.Module, module, StringComparison.OrdinalIgnoreCase))
                .Select(mail => (DateOnly?)DateOnly.FromDateTime(mail.ExpiryDate)).Max();
            line.Check = module.Length == 0 ? "Code module du mail à confirmer."
                : latest is null ? "Aucun mail archivé correspondant."
                : latest != date ? $"Écart · dernier mail {latest:dd/MM/yyyy}" : "Concorde avec le dernier mail.";
            if (selected.Contains(line)) approved.Add(new(line.ClientId!.Value, row, date, module));
        }
        if (selectReady)
        {
            foreach (var line in _review) line.Selected = selected.Contains(line) && line.CanSave;
        }
        var checkedCount = _review.Count(row => row.Selected);
        var current = ReviewGrid.SelectedItem;
        ReviewGrid.Items.Refresh();
        if (current is not null) ReviewGrid.SelectedItem = current;
        var remaining = _isPreview ? _review.Count(row => row.SavedIdentity is null) : 0;
        var waiting = remaining == 0 ? string.Empty : $" · {remaining} ligne(s) du CSV à enregistrer";
        ReviewResultText.Text = _review.Length == 0
            ? "Le registre est vide. Ouvre le CSV Planner, choisis les fiches clients, puis enregistre les lignes cochées."
            : $"{checkedCount} cochée(s) · {approved.Count} prête(s) · {checkedCount - approved.Count} bloquée(s){waiting}.";
        SaveButton.IsEnabled = CanEdit && _review.Length > 0;
        SelectReadyButton.IsEnabled = CanEdit && remaining > 0;
        ReviewGrid.IsReadOnly = !CanEdit;
        return approved.ToArray();
    }

    private async void Save_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (!CanEdit) return;
        var approved = CheckReview();
        if (approved.Length == 0 || approved.Length != _review.Count(row => row.Selected))
        {
            Check_Click(sender, e);
            return;
        }
        var noModule = approved.Count(row => row.MailModule.Length == 0);
        var message = $"{approved.Length} droit(s) vont être enregistrés dans Nexus.";
        if (noModule > 0) message += $" {noModule} droit(s) nécessitent encore un code module pour confirmer automatiquement les futurs mails.";
        if (!IdeoDialog.Confirm("Valider le registre Planner", message, primaryLabel: "Enregistrer")) return;
        await NexusRegistryClient.ImportPlannerAsync(_context, _register.Revision, approved);
        foreach (var line in _review.Where(row => row.Selected))
        {
            line.SavedIdentity = line.EditedRow.Identity;
            line.Selected = false;
        }
        await ReloadAsync();
        ReviewActionText.Text = $"{approved.Length} droit(s) enregistré(s). Ils sont disponibles dans Renouvellements selon leur échéance. Les autres lignes restent dans cette fenêtre.";
    });

    private void Due_Click(object sender, RoutedEventArgs e) => RefreshDue();

    private void RefreshDue()
    {
        if (_usage is null) return;

        if (CutoffDate.SelectedDate is not { } cutoff)
        {
            _due = [];
            DueGrid.ItemsSource = _due;
            GenerateButton.IsEnabled = ApplyDateButton.IsEnabled = false;
            DueResultText.Text = "Choisis une date limite valide dans « Échéances jusqu’au ».";
            return;
        }

        Commit(DueGrid);
        var previous = _due.ToDictionary(row => row.License.Row.Identity);
        _cutoff = DateOnly.FromDateTime(cutoff);
        _due = PlannerWorkflow.Due(_register, _cutoff, Customers.Select(client => client.Id).ToHashSet(), _usage.UnusedKeys)
            .Select(license =>
            {
                if (previous.TryGetValue(license.Row.Identity, out var draft))
                    return new DueLine(license) { Selected = draft.Selected, Expiry = draft.Expiry };
                return new DueLine(license);
            }).ToArray();
        DueGrid.ItemsSource = _due;
        DueGrid.IsReadOnly = !CanEdit;
        GenerateButton.IsEnabled = ApplyDateButton.IsEnabled = CanEdit && _due.Length > 0;
        OpenReviewButton.Visibility = _register.Licenses.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        DueResultText.Text = _register.Licenses.Length == 0
            ? "Aucune licence enregistrée. Ouvre le CSV dans Import et registre, puis enregistre au moins une ligne cochée."
            : _due.Length == 0
                ? $"Aucune licence à renouveler jusqu’au {_cutoff:dd/MM/yyyy}. Les clés inutilisées et les lots en attente sont exclus."
                : $"{_due.Length} licence(s) à renouveler jusqu’au {_cutoff:dd/MM/yyyy}. Choisis les lignes et renseigne leur nouvelle échéance.";
    }

    private void ApplyDate_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit) return;
        if (NewDate.SelectedDate is not { } date)
        {
            DueResultText.Text = "Renseigne d’abord une nouvelle échéance commune.";
            return;
        }

        Commit(DueGrid);
        var selected = _due.Where(row => row.Selected).ToArray();
        foreach (var row in selected) row.Expiry = date.ToString(DisplayDate, French);
        DueGrid.Items.Refresh();
        DueResultText.Text = selected.Length == 0 ? "Coche au moins une licence avant d’appliquer la date."
            : $"Échéance du {date:dd/MM/yyyy} appliquée à {selected.Length} licence(s). Vérifie les dates avant de générer le CSV.";
    }

    private async void Generate_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (!CanEdit) return;
        Commit(DueGrid);
        if (CutoffDate.SelectedDate is not { } current || DateOnly.FromDateTime(current) != _cutoff)
            throw new InvalidOperationException("Actualise la sélection après avoir modifié la date des échéances.");
        var lines = _due.Where(row => row.Selected).Select(row =>
        {
            if (!TryDisplayDate(row.Expiry, out var date))
                throw new InvalidOperationException("Renseigne chaque nouvelle échéance au format JJ/MM/AAAA.");
            return new PlannerRenewal(row.License, date);
        }).ToArray();
        if (lines.Length == 0) throw new InvalidOperationException("Sélectionne les droits à renouveler.");
        var noModule = lines.Count(line => line.License.MailModule.Length == 0);
        if (noModule > 0 && !IdeoDialog.Confirm("Modules de mail à confirmer",
                $"{noModule} droit(s) pourront être exportés, mais leur retour ne pourra être rapproché automatiquement qu’après avoir renseigné le code module.",
                primaryLabel: "Continuer")) return;
        var batch = new PlannerBatch(Guid.NewGuid(), DateTimeOffset.Now, Environment.UserName, lines);
        var path = ChooseCsv(batch);
        if (path is null) return;
        await NexusRegistryClient.PreparePlannerBatchAsync(_context, _register.Revision, batch, _cutoff);
        try { await SaveCsvAsync(path, lines); }
        finally { await ReloadAsync(); }
        StatusText.Text = $"CSV créé pour {lines.Length} droit(s). Importe-le dans le Planner puis dépose les mails reçus.";
    });

    private void RefreshBatches()
    {
        var actual = _register.Licenses.ToDictionary(row => row.Row.Identity, row => row.ConfirmedUntil);
        BatchGrid.ItemsSource = Enumerable.Reverse(_register.Batches).Select(batch =>
        {
            var lines = batch.Lines.Select(line => new BatchLine(line, actual.GetValueOrDefault(line.Identity, line.License.ConfirmedUntil))).ToArray();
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
        var path = ChooseCsv(batch.Batch);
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

    private string? ChooseCsv(PlannerBatch batch)
    {
        var dialog = new SaveFileDialog { Filter = "CSV TopSolid Planner (*.csv)|*.csv", DefaultExt = ".csv",
            FileName = $"Biblideo_Planner_{batch.CreatedAt:yyyyMMdd}_{batch.Id.ToString("N")[..8]}.csv", OverwritePrompt = true };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    private static async Task SaveCsvAsync(string path, IEnumerable<PlannerRenewal> lines)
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

    private static void Commit(DataGrid grid)
    {
        grid.CommitEdit(DataGridEditingUnit.Cell, true);
        grid.CommitEdit(DataGridEditingUnit.Row, true);
    }

    private static bool TryDisplayDate(string value, out DateOnly date) =>
        DateOnly.TryParseExact(value.Trim(), DisplayDate, French, DateTimeStyles.None, out date);

    private sealed class ReviewLine(PlannerLicenseRow source, Guid? clientId, string mailModule, bool selected, string? savedIdentity = null)
    {
        public PlannerLicenseRow Source { get; } = source;
        public string? SavedIdentity { get; set; } = savedIdentity;
        public bool CanSave { get; set; }
        public string Reference => Source.CompanyReference;
        public string Module => Source.Module;
        public Guid? ClientId { get; set; } = clientId;
        public string MailModule { get; set; } = mailModule;
        public bool Selected { get; set; } = selected;
        public string MachineKey { get; set; } = source.MachineKey;
        public string UserKey { get; set; } = source.UserKey;
        public string Email { get; set; } = source.ContactEmail;
        public string Expiry { get; set; } = PlannerCsv.TryDate(source.ExpirationDate, out var date)
            ? date.ToString(DisplayDate, French) : string.Empty;
        public string Check { get; set; } = string.Empty;
        public PlannerLicenseRow EditedRow => Source with
        {
            MachineKey = MachineKey.Trim(), UserKey = UserKey.Trim(), ContactEmail = Email.Trim(),
            ExpirationDate = TryDisplayDate(Expiry, out var date)
                ? date.ToString(PlannerCsv.DateFormat, CultureInfo.InvariantCulture) : string.Empty
        };
    }

    private sealed class DueLine(PlannerLicense license)
    {
        public PlannerLicense License { get; } = license;
        public bool Selected { get; set; } = true;
        public string Expiry { get; set; } = string.Empty;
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
