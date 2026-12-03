using System.IO;
using System.Text.Json;
using Biblideo.Core.Models;
using Biblideo.Core.Services;

namespace Biblideo.App.Services;

internal sealed record NexusCustomer(Guid Id, string Name);

public sealed record NexusAtlasRight(string Id, Guid ClientId, string Customer, string DeviceId, DateOnly ValidUntil, bool IsCreator, long Revision)
{
    public string Offer => IsCreator ? "Créateur" : "Standard";
    public bool IsActiveOn(DateOnly date) => ValidUntil >= date;
    public string Status => IsActiveOn(DateOnly.FromDateTime(DateTime.Today)) ? "Valide" : "Expirée";
}

internal sealed record NexusAtlasEvent(string Operation, DateTimeOffset RecordedAtUtc, NexusAtlasRight? Previous, NexusAtlasRight Current);

internal sealed record NexusBiblideoUsage(ILookup<Guid, string> UnusedKeys, bool CanEdit, string? Notice);

internal static class NexusRegistryClient
{
    public static NexusRegistryLocation Location => NexusRegistryLocation.Load();

    private static NexusFileRegistry Open()
    {
        var location = Location;
        return location.ActiveRoot is { } root
            ? new NexusFileRegistry(root, location.UseCloud)
            : throw new InvalidOperationException("Renseigne l’emplacement du registre Nexus dans Paramètres.");
    }

    public static async Task<NexusBiblideoUsage> LoadBiblideoUsageAsync()
    {
        try
        {
            var location = Location;
            if (location.ActiveRoot is { } root)
            {
                var unused = await new NexusFileRegistry(root, location.UseCloud).ReadUnusedBiblideoKeysAsync();
                return new(unused, !location.UseCloud, location.UseCloud ? "Copie cloud · lecture seule" : null);
            }
            return EmptyBiblideoUsage("Configure le registre Nexus pour modifier l’utilisation des clés.");
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or JsonException)
        {
            return EmptyBiblideoUsage("Suivi partagé indisponible · les clés inutilisées ne peuvent pas être identifiées.");
        }
    }

    private static NexusBiblideoUsage EmptyBiblideoUsage(string notice) =>
        new(Array.Empty<string>().ToLookup(_ => Guid.Empty), false, notice);

    public static async Task SetBiblideoUsageAsync(ClientModuleContext context, Guid clientId, string keyId, bool isUnused)
    {
        var registry = Open();
        var customers = await BiblideoClientDirectory.ReadAsync(context);
        if (!customers.Any(customer => customer.Id == clientId))
            throw new InvalidOperationException("La fiche client a changé. Actualise les clients puis réessaie.");
        await registry.SetBiblideoUsageAsync(clientId, keyId, isUnused);
    }

    public static async Task<PlannerRegister> ReadPlannerAsync()
    {
        var location = Location;
        return location.ActiveRoot is null ? PlannerRegister.Empty : await Open().ReadPlannerAsync();
    }

    public static async Task<PlannerRegister> ReconcilePlannerAsync(PlannerReceipt[] receipts, bool canEdit)
    {
        var register = await ReadPlannerAsync();
        if (!canEdit || receipts.Length == 0 || register.Licenses.Length == 0
            || PlannerWorkflow.Confirm(register, receipts).SequenceEqual(register.Licenses))
            return register;
        var registry = Open();
        await registry.ConfirmPlannerAsync(receipts);
        return await registry.ReadPlannerAsync();
    }

    public static async Task SaveClientLicenseAsync(ClientModuleContext context, long revision, PlannerLicense license, string? originalIdentity = null)
    {
        var clients = await BiblideoClientDirectory.ReadAsync(context);
        if (!clients.Any(client => client.Id == license.ClientId))
            throw new InvalidOperationException("La fiche client a changé. Actualise les clients.");
        await Open().SaveClientLicenseAsync(revision, license, originalIdentity);
    }

    public static Task CorrectPlannerMachineKeysAsync(long revision, PlannerLicenseRow[] csv) =>
        Open().CorrectPlannerMachineKeysAsync(revision, csv);

    public static async Task SetClientRenewalFrequencyAsync(ClientModuleContext context, long revision, Guid clientId, LicenseRenewalFrequency frequency)
    {
        var clients = await BiblideoClientDirectory.ReadAsync(context);
        if (!clients.Any(client => client.Id == clientId))
            throw new InvalidOperationException("La fiche client a changé. Actualise les clients.");
        await Open().SetClientRenewalFrequencyAsync(revision, clientId, frequency);
    }

    public static async Task PreparePlannerBatchAsync(ClientModuleContext context, long revision, PlannerBatch batch, DateOnly today)
    {
        var clients = await BiblideoClientDirectory.ReadAsync(context, subscribedOnly: true);
        await Open().PreparePlannerBatchAsync(revision, batch, today, clients.Select(client => client.Id).ToHashSet());
    }

    public static Task CancelPlannerBatchAsync(long revision, Guid id) => Open().CancelPlannerBatchAsync(revision, id);

    public static Task<NexusAtlasRight[]> LoadAtlasAsync() => Open().ReadAtlasAsync();
    public static Task<NexusAtlasEvent[]> LoadAtlasHistoryAsync(string id) => Open().ReadHistoryAsync(id);
    public static Task<string> DownloadAtlasAsync(string id) => Open().ReadCodeAsync(id);

    public static Task RemoveAtlasAsync(Guid clientId, IReadOnlyList<NexusAtlasRight> expected, bool entireCompany) =>
        Open().RemoveAtlasAsync(clientId, expected, entireCompany);

    public static async Task WriteAtlasAsync(ClientModuleContext context, string id, NexusCustomer customer,
        string code, long revision, string operation)
    {
        var registry = Open();
        var customers = await BiblideoClientDirectory.ReadAsync(context);
        if (!customers.Contains(customer))
            throw new InvalidOperationException("La fiche client ou son dossier a changé. Actualise avant de signer.");
        if (operation == "link"
            && (await registry.ReadAtlasAsync()).Any(right => right.Id == id && customers.Any(client => client.Id == right.ClientId)))
            throw new InvalidOperationException("La licence est déjà rattachée à une fiche active.");

        await registry.WriteAtlasAsync(id, customer, code, revision, operation);
    }
}
