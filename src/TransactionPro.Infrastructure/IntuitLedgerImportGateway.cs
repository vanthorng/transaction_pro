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

    public async Task<IReadOnlyDictionary<DepositSourceLink, DepositSourceState>> ReadDepositSourcesAsync(string realmId,
        IReadOnlySet<DepositSourceLink> links, CancellationToken ct)
    {
        var context = await Context(realmId, ct);
        var deposited = await FindDepositedTransactionsAsync(context,
            links.Select(link => (link.Type.ToString(), link.Id)).ToHashSet(), ct);
        var records = new Dictionary<DepositSourceLink, (Transaction Transaction, string? AccountId, decimal? Amount, bool Protected)>();
        foreach (var group in links.GroupBy(x => x.Type))
        {
            foreach (var chunk in group.Select(x => x.Id).Chunk(25))
            {
                var filter = $"where Id IN ({IdList(chunk)})";
                if (group.Key == DepositSourceType.Payment)
                    foreach (var payment in await ReadCatalogAsync<Payment>(context, "Payment", filter, ct))
                        records[new(group.Key, payment.Id)] = (payment, payment.DepositToAccountRef?.Value,
                            payment.TotalAmtSpecified ? payment.TotalAmt : null, payment.ProcessPayment || payment.AnyIntuitObject is CreditCardPayment);
                else
                    foreach (var receipt in await ReadCatalogAsync<SalesReceipt>(context, "SalesReceipt", filter, ct))
                        records[new(group.Key, receipt.Id)] = (receipt, receipt.DepositToAccountRef?.Value,
                            receipt.TotalAmtSpecified ? receipt.TotalAmt : null, receipt.AnyIntuitObject is CreditCardPayment);
            }
        }

        var accountIds = records.Values.Select(x => x.AccountId).OfType<string>().Where(id => id.Length > 0).Distinct().ToArray();
        var funding = await ReadActiveLedgerRecordsAsync<Account>(context, "Account", accountIds, ct);
        var undeposited = funding.Where(account => account.AccountSubType == "UndepositedFunds").Select(account => account.Id).ToHashSet();
        return records.ToDictionary(x => x.Key, x =>
        {
            var (transaction, accountId, amount, protectedPayment) = x.Value;
            var hasDepositLink = (transaction.LinkedTxn ?? []).Concat(LineLinks(transaction.Line))
                .Any(link => string.Equals(link.TxnType, "Deposit", StringComparison.OrdinalIgnoreCase));
            return new DepositSourceState(
                transaction.TxnDateSpecified ? DateOnly.FromDateTime(transaction.TxnDate) : null,
                amount,
                accountId is not null && undeposited.Contains(accountId),
                hasDepositLink || deposited.Contains((x.Key.Type.ToString(), x.Key.Id)),
                protectedPayment || IsIntuitPayment(transaction) || IsVoided(transaction) || transaction.status == EntityStatusEnum.Deleted);
        });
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

        // Some Purchase payment types do not retain DocNumber. Use the same date and memo key as deposits and transfers.
        foreach (var day in documents.GroupBy(x => x.Date))
        {
            var date = day.Key.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var filter = $"where TxnDate = '{date}'";
            var notes = entity switch
            {
                LedgerImportEntity.Transfer => (await ReadCatalogAsync<Transfer>(context, "Transfer", filter, ct)).Select(row => row.PrivateNote).ToArray(),
                LedgerImportEntity.Expense or LedgerImportEntity.CreditCardCredit =>
                    (await ReadCatalogAsync<Purchase>(context, "Purchase", filter, ct))
                    .Where(row => IsPurchaseDirection(row, entity == LedgerImportEntity.CreditCardCredit))
                    .Select(row => row.PrivateNote).ToArray(),
                _ => (await ReadCatalogAsync<Deposit>(context, "Deposit", filter, ct)).Select(row => row.PrivateNote).ToArray()
            };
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
        PreparedLedgerDocument document, bool useGlobalTax, CancellationToken ct)
    {
        var context = await Context(realmId, ct);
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
                Purchase purchase => service.Add(purchase),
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
                GlobalTaxCalculation = GlobalTaxCalculationEnum.NotApplicable,
                GlobalTaxCalculationSpecified = useGlobalTax,
                PrivateNote = ReferenceNote(document),
                Line = document.Lines.Select(BuildDepositLine).ToArray()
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
            LedgerImportEntity.Expense or LedgerImportEntity.CreditCardCredit => BuildPurchase(entity, document, useGlobalTax),
            _ => throw new ArgumentOutOfRangeException(nameof(entity))
        };
        request.TxnDate = document.Date.ToDateTime(TimeOnly.MinValue);
        request.TxnDateSpecified = true;
        return request;
    }

    private static Line BuildDepositLine(LedgerLine line) => line.LinkedTxn is { } link
        ? new Line { LinkedTxn = [new LinkedTxn { TxnType = link.Type.ToString(), TxnId = link.Id, TxnLineId = "0" }] }
        : new Line
        {
            Amount = line.Amount, AmountSpecified = true,
            Description = line.Description.Length == 0 ? null : line.Description,
            DetailType = LineDetailTypeEnum.DepositLineDetail, DetailTypeSpecified = true,
            AnyIntuitObject = new DepositLineDetail { AccountRef = new ReferenceType { Value = line.AccountId } }
        };

    private static Purchase BuildPurchase(LedgerImportEntity entity, PreparedLedgerDocument document, bool useGlobalTax)
    {
        var funding = document.Purchase ?? throw new ArgumentException("Purchase funding is required.", nameof(document));
        if (funding.Credit != (entity == LedgerImportEntity.CreditCardCredit) ||
            (funding.Credit && funding.PaymentType != ExpensePaymentType.CreditCard))
            throw new ArgumentException("Purchase funding does not match the transaction type.", nameof(document));
        return new Purchase
        {
            GlobalTaxCalculation = GlobalTaxCalculationEnum.NotApplicable,
            GlobalTaxCalculationSpecified = useGlobalTax,
            AccountRef = new ReferenceType { Value = funding.PaymentAccountId },
            PaymentType = ToQboPaymentType(funding.PaymentType),
            PaymentTypeSpecified = true,
            Credit = funding.Credit,
            CreditSpecified = funding.PaymentType == ExpensePaymentType.CreditCard,
            EntityRef = funding.VendorId.Length == 0 ? null : new ReferenceType { Value = funding.VendorId, type = "Vendor" },
            PrivateNote = ReferenceNote(document),
            Line = document.Lines.Select(line => new Line
            {
                Amount = line.Amount, AmountSpecified = true,
                Description = line.Description.Length == 0 ? null : line.Description,
                DetailType = LineDetailTypeEnum.AccountBasedExpenseLineDetail, DetailTypeSpecified = true,
                AnyIntuitObject = new AccountBasedExpenseLineDetail { AccountRef = new ReferenceType { Value = line.AccountId } }
            }).ToArray()
        };
    }

    private static PaymentTypeEnum ToQboPaymentType(ExpensePaymentType paymentType) => paymentType switch
    {
        ExpensePaymentType.Cash => PaymentTypeEnum.Cash,
        ExpensePaymentType.Check => PaymentTypeEnum.Check,
        ExpensePaymentType.CreditCard => PaymentTypeEnum.CreditCard,
        _ => throw new ArgumentOutOfRangeException(nameof(paymentType))
    };

    internal static bool IsPurchaseDirection(Purchase purchase, bool credit) =>
        credit ? purchase.CreditSpecified && purchase.Credit : !purchase.CreditSpecified || !purchase.Credit;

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

    internal static bool MatchesLedgerDocument(Transaction result, PreparedLedgerDocument document)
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
            Purchase purchase => document.Purchase is { } funding &&
                IsPurchaseDirection(purchase, funding.Credit) &&
                purchase.TotalAmtSpecified && purchase.TotalAmt == document.Total &&
                purchase.PaymentTypeSpecified && purchase.PaymentType == ToQboPaymentType(funding.PaymentType) &&
                purchase.AccountRef?.Value == funding.PaymentAccountId &&
                (funding.VendorId.Length == 0 ||
                    (purchase.EntityRef?.Value == funding.VendorId &&
                        (string.IsNullOrEmpty(purchase.EntityRef.type) ||
                            purchase.EntityRef.type.Equals("Vendor", StringComparison.OrdinalIgnoreCase)))) &&
                MatchesReferenceNote(purchase.PrivateNote, document.RefNumber) &&
                lines.Zip(document.Lines).All(pair => pair.First.AmountSpecified && pair.First.Amount == pair.Second.Amount &&
                    pair.First.AnyIntuitObject is AccountBasedExpenseLineDetail detail && detail.AccountRef?.Value == pair.Second.AccountId),
            Deposit deposit when document.Lines.Any(line => line.LinkedTxn is not null) =>
                MatchesLinkedDeposit(deposit, document, lines),
            Deposit deposit => deposit.DepositToAccountRef?.Value == document.DepositToAccountId &&
                MatchesReferenceNote(deposit.PrivateNote, document.RefNumber) &&
                lines.Zip(document.Lines).All(pair => pair.First.AmountSpecified && pair.First.Amount == pair.Second.Amount &&
                    pair.First.AnyIntuitObject is DepositLineDetail detail && detail.AccountRef?.Value == pair.Second.AccountId),
            _ => false
        };
    }

    private static bool MatchesLinkedDeposit(Deposit deposit, PreparedLedgerDocument document, Line[] actual)
    {
        if (deposit.DepositToAccountRef?.Value != document.DepositToAccountId ||
            !MatchesReferenceNote(deposit.PrivateNote, document.RefNumber) ||
            !deposit.TotalAmtSpecified || deposit.TotalAmt != document.Total)
            return false;

        var remaining = document.Lines.ToDictionary(line => (line.LinkedTxn!.Type.ToString(), line.LinkedTxn.Id),
            line => line.Amount);
        foreach (var line in actual)
        {
            if (!line.AmountSpecified || line.LinkedTxn is not [var link] ||
                link.TxnType is null || link.TxnId is null || !remaining.Remove((link.TxnType, link.TxnId), out var amount) ||
                line.Amount != amount)
                return false;
        }
        return remaining.Count == 0;
    }

    private static bool MatchesJournalLine(Line actual, LedgerLine expected) =>
        actual.AmountSpecified && actual.Amount == expected.Amount && actual.AnyIntuitObject is JournalEntryLineDetail detail &&
        detail.AccountRef?.Value == expected.AccountId && detail.PostingTypeSpecified &&
        detail.PostingType == (expected.PostingType == JournalPosting.Debit ? PostingTypeEnum.Debit : PostingTypeEnum.Credit) &&
        (expected.EntityType is null || detail.Entity?.EntityRef?.Value == expected.EntityId);
}
