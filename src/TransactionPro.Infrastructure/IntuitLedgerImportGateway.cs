using System.Globalization;
using Intuit.Ipp.Core;
using Intuit.Ipp.Data;
using Intuit.Ipp.DataService;
using TransactionPro.Application;
using Task = System.Threading.Tasks.Task;

namespace TransactionPro.Infrastructure;

public sealed partial class IntuitQboGateway : ILedgerImportGateway
{
    public async Task<IReadOnlyDictionary<string, CatalogAccount>> ReadLedgerAccountsAsync(string realmId, string[] ids, CancellationToken ct)
    {
        var context = await Context(realmId, ct);
        var accounts = await ReadActiveLedgerRecordsAsync<Account>(context, "Account", ids, ct);
        return accounts.Where(x => x.AccountTypeSpecified).ToDictionary(x => x.Id, x =>
            new CatalogAccount(x.Id, x.Name ?? "", x.FullyQualifiedName ?? x.Name ?? "", x.AccountType.ToString(), x.AccountSubType));
    }

    public async Task<IReadOnlySet<string>> ReadActiveLedgerContactsAsync(string realmId, ContactEntity entity, string[] ids, CancellationToken ct)
    {
        var context = await Context(realmId, ct);
        return entity == ContactEntity.Customer
            ? (await ReadActiveLedgerRecordsAsync<Customer>(context, "Customer", ids, ct)).Where(x => !x.IsProject).Select(x => x.Id).ToHashSet()
            : (await ReadActiveLedgerRecordsAsync<Vendor>(context, "Vendor", ids, ct)).Select(x => x.Id).ToHashSet();
    }

    private static async Task<List<T>> ReadActiveLedgerRecordsAsync<T>(ServiceContext context, string type, string[] ids,
        CancellationToken ct) where T : IEntity
    {
        var result = new List<T>();
        foreach (var chunk in ids.Chunk(25))
        {
            var filter = $"where Id IN ({IdList(chunk)}) and Active = true";
            result.AddRange(await ReadCatalogAsync<T>(context, type, filter, ct));
        }
        return result;
    }

    public async Task<IReadOnlySet<string>> FindLedgerReferencesAsync(string realmId, LedgerImportEntity entity,
        IReadOnlyList<PreparedLedgerDocument> documents, CancellationToken ct)
    {
        var context = await Context(realmId, ct);
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (entity == LedgerImportEntity.JournalEntry)
        {
            foreach (var chunk in documents.Chunk(25))
            {
                var numbers = string.Join(", ", chunk.Select(x => $"'{Escape(x.RefNumber)}'"));
                var rows = await ReadCatalogAsync<JournalEntry>(context, "JournalEntry", $"where DocNumber IN ({numbers})", ct);
                foreach (var row in rows)
                    if (row.DocNumber is { Length: > 0 } number) found.Add(number);
            }
            return found;
        }

        // Deposits and transfers use a stable reference in the memo.
        foreach (var day in documents.GroupBy(x => x.Date))
        {
            var date = day.Key.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var filter = $"where TxnDate = '{date}'";
            var notes = entity == LedgerImportEntity.Transfer
                ? (await ReadCatalogAsync<Transfer>(context, "Transfer", filter, ct)).Select(row => row.PrivateNote).ToArray()
                : (await ReadCatalogAsync<Deposit>(context, "Deposit", filter, ct)).Select(row => row.PrivateNote).ToArray();
            foreach (var document in day)
            {
                if (notes.Any(note => MatchesReferenceNote(note, document.RefNumber)))
                    found.Add(document.RefNumber);
            }
        }
        return found;
    }

    private static bool MatchesReferenceNote(string? note, string reference)
    {
        var prefix = PreviewLedgerImports.ReferenceNotePrefix(reference);
        return note is not null && (note.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
            note.StartsWith(prefix + " ", StringComparison.OrdinalIgnoreCase));
    }

    public async Task<string> CreateLedgerDocumentAsync(string realmId, LedgerImportEntity entity,
        PreparedLedgerDocument document, CancellationToken ct)
    {
        var context = await Context(realmId, ct);
        var useGlobalTax = false;
        if (entity == LedgerImportEntity.JournalEntry)
        {
            var country = (await GetCountryAsync(realmId, ct))?.Trim().ToUpperInvariant();
            if (string.IsNullOrEmpty(country))
                throw new InvalidOperationException("QuickBooks did not return a company country.");
            useGlobalTax = country is not ("US" or "USA");
        }
        var request = BuildLedgerDocument(entity, document, useGlobalTax);
        try
        {
            var service = new DataService(context);
            var created = await Task.Run<Transaction?>(() => request switch
            {
                JournalEntry journal => service.Add(journal),
                Deposit deposit => service.Add(deposit),
                Transfer transfer => service.Add(transfer),
                _ => throw new ArgumentOutOfRangeException(nameof(entity))
            }, ct);
            if (created?.Id is not { Length: > 0 } id || !MatchesLedgerDocument(created, document))
                throw new InvalidOperationException("QuickBooks did not confirm the requested transaction details.");
            return id;
        }
        catch (Intuit.Ipp.Exception.ValidationException ex)
        {
            throw new QboRejectedException("QuickBooks rejected the ledger transaction. Review the accounts and posting date.", ex);
        }
    }

    internal static Transaction BuildLedgerDocument(LedgerImportEntity entity, PreparedLedgerDocument document, bool useGlobalTax)
    {
        Transaction request = entity switch
        {
            LedgerImportEntity.JournalEntry => new JournalEntry
            {
                DocNumber = document.RefNumber,
                GlobalTaxCalculation = GlobalTaxCalculationEnum.TaxExcluded,
                GlobalTaxCalculationSpecified = useGlobalTax,
                PrivateNote = document.PrivateNote.Length == 0 ? null : document.PrivateNote,
                Line = document.Lines.Select(BuildJournalLine).ToArray()
            },
            LedgerImportEntity.Deposit => new Deposit
            {
                DepositToAccountRef = new ReferenceType { Value = document.DepositToAccountId },
                PrivateNote = ReferenceNote(document),
                Line = document.Lines.Select(line => new Line
                {
                    Amount = line.Amount, AmountSpecified = true,
                    Description = line.Description.Length == 0 ? null : line.Description,
                    DetailType = LineDetailTypeEnum.DepositLineDetail, DetailTypeSpecified = true,
                    AnyIntuitObject = new DepositLineDetail { AccountRef = new ReferenceType { Value = line.AccountId } }
                }).ToArray()
            },
            LedgerImportEntity.Transfer => new Transfer
            {
                FromAccountRef = new ReferenceType { Value = document.Lines.Single().AccountId },
                ToAccountRef = new ReferenceType { Value = document.TransferToAccountId ??
                    throw new ArgumentException("Transfer destination is required.", nameof(document)) },
                Amount = document.Total,
                AmountSpecified = true,
                PrivateNote = ReferenceNote(document)
            },
            _ => throw new ArgumentOutOfRangeException(nameof(entity))
        };
        request.TxnDate = document.Date.ToDateTime(TimeOnly.MinValue);
        request.TxnDateSpecified = true;
        return request;
    }

    private static string ReferenceNote(PreparedLedgerDocument document) =>
        PreviewLedgerImports.ReferenceNotePrefix(document.RefNumber) +
        (document.PrivateNote.Length == 0 ? "" : " " + document.PrivateNote);

    private static Line BuildJournalLine(LedgerLine line) => new()
    {
        Amount = line.Amount, AmountSpecified = true,
        Description = line.Description.Length == 0 ? null : line.Description,
        DetailType = LineDetailTypeEnum.JournalEntryLineDetail, DetailTypeSpecified = true,
        AnyIntuitObject = new JournalEntryLineDetail
        {
            AccountRef = new ReferenceType { Value = line.AccountId },
            PostingType = line.PostingType == JournalPosting.Debit ? PostingTypeEnum.Debit : PostingTypeEnum.Credit,
            PostingTypeSpecified = true,
            Entity = line.EntityType is { } entity ? new EntityTypeRef
            {
                Type = entity == ContactEntity.Customer ? EntityTypeEnum.Customer : EntityTypeEnum.Vendor,
                TypeSpecified = true,
                EntityRef = new ReferenceType { Value = line.EntityId }
            } : null
        }
    };

    private static bool MatchesLedgerDocument(Transaction result, PreparedLedgerDocument document)
    {
        if (!result.TxnDateSpecified || DateOnly.FromDateTime(result.TxnDate) != document.Date)
            return false;
        if (result is Transfer transfer)
            return transfer.AmountSpecified && transfer.Amount == document.Total &&
                transfer.FromAccountRef?.Value == document.Lines.Single().AccountId &&
                transfer.ToAccountRef?.Value == document.TransferToAccountId &&
                MatchesReferenceNote(transfer.PrivateNote, document.RefNumber);
        if (result.Line is not { } lines || lines.Length != document.Lines.Length)
            return false;
        return result switch
        {
            JournalEntry journal => string.Equals(journal.DocNumber, document.RefNumber, StringComparison.OrdinalIgnoreCase) &&
                lines.Zip(document.Lines).All(pair => MatchesJournalLine(pair.First, pair.Second)),
            Deposit deposit => deposit.DepositToAccountRef?.Value == document.DepositToAccountId &&
                MatchesReferenceNote(deposit.PrivateNote, document.RefNumber) &&
                lines.Zip(document.Lines).All(pair => pair.First.AmountSpecified && pair.First.Amount == pair.Second.Amount &&
                    pair.First.AnyIntuitObject is DepositLineDetail detail && detail.AccountRef?.Value == pair.Second.AccountId),
            _ => false
        };
    }

    private static bool MatchesJournalLine(Line actual, LedgerLine expected) =>
        actual.AmountSpecified && actual.Amount == expected.Amount && actual.AnyIntuitObject is JournalEntryLineDetail detail &&
        detail.AccountRef?.Value == expected.AccountId && detail.PostingTypeSpecified &&
        detail.PostingType == (expected.PostingType == JournalPosting.Debit ? PostingTypeEnum.Debit : PostingTypeEnum.Credit) &&
        (expected.EntityType is null || detail.Entity?.EntityRef?.Value == expected.EntityId);
}
