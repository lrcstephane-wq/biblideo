using Biblideo.Core.Models;
using Biblideo.Core.Services;

namespace Biblideo.App.ViewModels;

public sealed class ClientLicenseRowViewModel
{
    private static readonly IReadOnlyDictionary<string, DateOnly> NoPending = new Dictionary<string, DateOnly>();

    public ClientLicenseRowViewModel(ClientLicenseSummary summary, IReadOnlyDictionary<string, DateOnly>? pending = null)
    {
        Summary = summary;
        var today = DateOnly.FromDateTime(DateTime.Today);
        var eligible = Client.IsSubscribed ? summary.Licenses
            .Where(detail => !detail.IsUnused && PlannerWorkflow.IsRenewalWindow(DateOnly.FromDateTime(detail.License.ExpiryDate), today))
            .Select(detail => PlannerWorkflow.ExportBlockers(detail.RenewalProfile, summary.RenewalFrequency, pending ?? NoPending))
            .ToArray() : [];
        PlannerReady = eligible.Count(blockers => blockers == PlannerExportBlocker.None);
        PlannerNeedsSetup = eligible.Count(PlannerWorkflow.NeedsExportSetup);
        PlannerPending = eligible.Length - PlannerReady - PlannerNeedsSetup;
    }

    public int PlannerReady { get; }
    public int PlannerNeedsSetup { get; }
    public int PlannerPending { get; }
    public string PlannerStatus => PlannerNeedsSetup > 0 ? $"CSV Planner · {PlannerNeedsSetup} à compléter"
        : PlannerReady > 0 ? $"CSV Planner · {PlannerReady} prête(s)"
        : PlannerPending > 0 ? "CSV Planner · en attente de confirmation" : string.Empty;
    public ClientLicenseSummary Summary { get; }
    public ClientRecord Client => Summary.Client;
    public string ClientName => Client.DisplayName;
    public string Initials
    {
        get
        {
            var words = Client.DisplayName.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return string.Concat(words.Take(2).Select(word => char.ToUpperInvariant(word[0])));
        }
    }
    public string Variant => Client.Variant.ToFolderToken();
    public string ExpiryDisplay => Summary.ExpiryDate?.ToString("dd/MM/yyyy") ?? "Aucune échéance";
    public string DaysDisplay => Summary.DaysRemaining switch
    {
        null when Summary.State == ClientLicenseState.Unused => "Aucune échéance suivie",
        null when Summary.State == ClientLicenseState.OffSubscription => "Aucune clé suivie",
        null => Summary.State == ClientLicenseState.Missing ? "Import possible à tout moment" : "À vérifier",
        < 0 => $"Expirée depuis {-Summary.DaysRemaining.Value} j",
        0 => "Expire aujourd’hui",
        _ => $"{Summary.DaysRemaining} jours restants"
    };
    public string StateDisplay => Summary.State switch
    {
        ClientLicenseState.Valid => "Valide",
        ClientLicenseState.RenewSoon => "À renouveler",
        ClientLicenseState.Expired => "Expirée",
        ClientLicenseState.Missing => "Sans licence rattachée",
        ClientLicenseState.OffSubscription => "Hors mise à jour",
        ClientLicenseState.Unused => "Clés inutilisées",
        _ => "À vérifier"
    };
    public string ValidLicenseDisplay => Summary.ValidLicenseCount <= 1
        ? $"{Summary.ValidLicenseCount} licence valide"
        : $"{Summary.ValidLicenseCount} licences valides";
    public string MessageDisplay => Summary.MessageCount switch
    {
        0 => "Aucun mail archivé",
        1 => "1 mail archivé",
        _ => $"{Summary.MessageCount} mails archivés"
    };
    public string StateColor => Summary.State switch
    {
        ClientLicenseState.Valid => "#56C99B",
        ClientLicenseState.RenewSoon => "#D89B54",
        ClientLicenseState.Expired => "#EF7777",
        ClientLicenseState.OffSubscription or ClientLicenseState.Unused => "#748399",
        ClientLicenseState.Unreadable => "#C68BE3",
        _ => "#7FB4EF"
    };
}
