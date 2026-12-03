using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Biblideo.App.Services;
using Biblideo.Core.Models;
using Biblideo.Core.Services;

namespace Biblideo.App.Views;

public partial class PlannerExportPreviewWindow : Window
{
    private const string DisplayDateFormat = "dd/MM/yyyy";
    private static readonly CultureInfo French = CultureInfo.GetCultureInfo("fr-FR");
    private readonly PreviewRow[] _rows;

    internal PlannerRenewal[] ExportLines { get; private set; } = [];
    internal bool ReviewBlocked { get; private set; }

    internal PlannerExportPreviewWindow(PlannerRenewal[] lines, int blockedCount)
    {
        InitializeComponent();
        SourceInitialized += (_, _) => WindowAppearance.ApplyDarkTitleBar(this);
        _rows = lines.Select(line => new PreviewRow(line)).ToArray();
        foreach (var row in _rows) row.PropertyChanged += (_, _) => UpdateSelection();
        PreviewGrid.ItemsSource = _rows;
        if (blockedCount > 0)
        {
            BlockedText.Text = $"{blockedCount} licence(s) à compléter dans le suivi des clients.";
            BlockedText.Visibility = ReviewBlockedButton.Visibility = Visibility.Visible;
        }
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        var count = _rows.Count(row => row.Included);
        SelectionText.Text = $"{count} ligne(s) retenue(s) sur {_rows.Length}";
        ValidateButton.IsEnabled = count > 0;
        ErrorText.Text = string.Empty;
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in _rows) row.Included = true;
    }

    private void DeselectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in _rows) row.Included = false;
    }

    private void ReviewBlocked_Click(object sender, RoutedEventArgs e)
    {
        ReviewBlocked = true;
        DialogResult = false;
    }

    private void Validate_Click(object sender, RoutedEventArgs e)
    {
        if (!PreviewGrid.CommitEdit(DataGridEditingUnit.Cell, true) || !PreviewGrid.CommitEdit(DataGridEditingUnit.Row, true)) return;

        var lines = new List<PlannerRenewal>();
        foreach (var row in _rows.Where(row => row.Included))
        {
            if (!DateOnly.TryParseExact(row.NewExpiry.Trim(), DisplayDateFormat, French, DateTimeStyles.None, out var date))
            {
                ShowError(row, "Saisis la nouvelle échéance au format JJ/MM/AAAA.");
                return;
            }

            var license = row.Original.License;
            var line = new PlannerRenewal(license with { Row = license.Row with { ContactEmail = row.ContactEmail.Trim() } }, date);
            if (PlannerWorkflow.ValidateRenewalExport(line) is { } error)
            {
                ShowError(row, error);
                return;
            }
            lines.Add(line);
        }
        if (lines.Count == 0) return;

        try { _ = PlannerCsv.Write(lines); }
        catch (EncoderFallbackException)
        {
            ErrorText.Text = "Le CSV TopSolid Planner ne peut pas encoder certains caractères. Vérifie les adresses saisies.";
            return;
        }

        ExportLines = lines.ToArray();
        DialogResult = true;
    }

    private void ShowError(PreviewRow row, string message)
    {
        ErrorText.Text = $"{row.Company} · {row.Key} · {message}";
        PreviewGrid.ScrollIntoView(row);
    }

    private sealed class PreviewRow(PlannerRenewal original) : INotifyPropertyChanged
    {
        private bool _included = true;
        public event PropertyChangedEventHandler? PropertyChanged;
        public PlannerRenewal Original { get; } = original;
        public string Company => Original.License.Row.CompanyName;
        public string Key => Original.License.Row.Key;
        public string Module => Original.License.Row.Module;
        public DateOnly CurrentExpiry => Original.License.ConfirmedUntil;
        public string NewExpiry { get; set; } = original.RequestedUntil.ToString(DisplayDateFormat, French);
        public string ContactEmail { get; set; } = original.License.Row.ContactEmail;

        public bool Included
        {
            get => _included;
            set
            {
                if (_included == value) return;
                _included = value;
                PropertyChanged?.Invoke(this, new(nameof(Included)));
            }
        }
    }
}
