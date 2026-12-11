using System.Security.Cryptography;
using System.Text.Json;
using TransactionPro.Domain;

namespace TransactionPro.Application;

public sealed record PreviewCommand(string OperatorId, string RealmId, Region Region, string FileName,
    Stream File, string? SheetName, string? MappingJson, Guid? PresetId, bool Scheduled = false);

public sealed record PreviewResult(Guid JobId, int PreviewVersion, string[] SheetNames, string[] Headers,
    IReadOnlyDictionary<string, string> Mapping, string[] IgnoredHeaders, IReadOnlyList<PreparedInvoice> Invoices);

public sealed class PreviewInvoices(ITabularReader reader, IImportStore store, IQboGateway qbo)
{
    public async Task<PreviewResult?> ExecuteAsync(PreviewCommand command, CancellationToken ct)
    {
        if (!await store.RealmAllowedAsync(command.OperatorId, command.RealmId, ct)) return null;
        using var memory = new MemoryStream();
        await command.File.CopyToAsync(memory, ct);
        var hash = Convert.ToHexString(SHA256.HashData(memory.ToArray()));
        memory.Position = 0;
        var document = command.Scheduled ? reader.Read(memory, command.FileName, command.SheetName, ImportScheduleMapping.MaxRows)
            : reader.Read(memory, command.FileName, command.SheetName);
        InvoiceMap map;
        if (command.Scheduled)
        {
            map = new InvoiceMap(ImportScheduleMapping.Parse("Invoice", command.MappingJson!));
            ImportScheduleMapping.ValidateDocument("Invoice", document, map.Fields);
        }
        else if (!string.IsNullOrEmpty(command.MappingJson))
            map = new InvoiceMap(JsonSerializer.Deserialize<Dictionary<string, string>>(command.MappingJson) ?? []);
        else if (command.PresetId is Guid presetId)
        {
            var fields = await store.GetPresetFieldsJsonAsync(presetId, command.RealmId, command.Region, ct)
                ?? throw new InvalidDataException("Mapping preset not found for this realm and region");
            map = new InvoiceMap(JsonSerializer.Deserialize<Dictionary<string, string>>(fields) ?? []);
        }
        else map = InvoiceMap.FromMatchingHeaders(document);

        var consumedHeaders = map.Fields.Where(x => InvoiceMap.SupportedFields.Contains(x.Key)).Select(x => x.Value);
        var ignoredHeaders = document.Headers.Except(consumedHeaders, StringComparer.OrdinalIgnoreCase).ToArray();
        var candidates = InvoiceNormalizer.Normalize(map.Apply(document), command.Region);
        var prepared = new List<PreparedInvoice>();
        foreach (var candidate in candidates)
            prepared.Add(await InvoicePreflight.CheckAsync(command.RealmId, candidate, qbo, ct));
        var saved = await store.SavePreviewAsync(command.OperatorId, command.RealmId, command.Region,
            Path.GetFileName(command.FileName), hash, prepared, ct);
        return new(saved.JobId, saved.PreviewVersion, document.SheetNames, document.Headers, map.Fields, ignoredHeaders, prepared);
    }
}
