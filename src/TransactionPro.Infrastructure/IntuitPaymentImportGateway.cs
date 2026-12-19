using Intuit.Ipp.Data;
using Intuit.Ipp.DataService;
using Intuit.Ipp.QueryFilter;
using TransactionPro.Application;
using Task = System.Threading.Tasks.Task;

namespace TransactionPro.Infrastructure;

public sealed partial class IntuitQboGateway : IPaymentImportGateway
{
    public async Task<bool> IsSingleCurrencyAsync(string realmId, CancellationToken ct)
    {
        var context = await Context(realmId, ct);
        var preferences = await Task.Run(() => new QueryService<Preferences>(context)
            .ExecuteIdsQuery("select * from Preferences").SingleOrDefault(), ct);
        return preferences is not null && preferences.CurrencyPrefs?.MultiCurrencyEnabled != true;
    }

    public async Task<PaymentTarget?> ReadPaymentTargetAsync(string realmId, PaymentImportEntity entity, string id, CancellationToken ct)
    {
        var context = await Context(realmId, ct);
        var filter = $"where Id = '{Escape(id)}' maxresults 1";
        if (entity == PaymentImportEntity.Payment)
        {
            var invoice = await Task.Run(() => new QueryService<Invoice>(context)
                .ExecuteIdsQuery($"select * from Invoice {filter}").FirstOrDefault(), ct);
            return invoice is null ? null : new(invoice.CustomerRef?.Value ?? "", invoice.SyncToken,
                invoice.BalanceSpecified ? invoice.Balance : null, null);
        }

        var bill = await Task.Run(() => new QueryService<Bill>(context)
            .ExecuteIdsQuery($"select * from Bill {filter}").FirstOrDefault(), ct);
        if (bill is null) return null;
        var payableAccount = bill.APAccountRef?.Value;
        if (string.IsNullOrEmpty(payableAccount))
        {
            var accounts = await Task.Run(() => new QueryService<Account>(context)
                .ExecuteIdsQuery("select * from Account where AccountType = 'Accounts Payable' and Active = true maxresults 2"), ct);
            if (accounts.Count == 1) payableAccount = accounts[0].Id;
        }
        return new(bill.VendorRef?.Value ?? "", bill.SyncToken, bill.BalanceSpecified ? bill.Balance : null, payableAccount);
    }

    public async Task<bool> IsPaymentAccountEligibleAsync(string realmId, PaymentImportEntity entity, string id, CancellationToken ct)
    {
        var context = await Context(realmId, ct);
        var account = await Task.Run(() => new QueryService<Account>(context)
            .ExecuteIdsQuery($"select * from Account where Id = '{Escape(id)}' and Active = true maxresults 1")
            .FirstOrDefault(), ct);
        return account is { AccountTypeSpecified: true } && (account.AccountType == AccountTypeEnum.Bank ||
            (entity == PaymentImportEntity.Payment && account.AccountType == AccountTypeEnum.OtherCurrentAsset &&
                account.AccountSubType == "UndepositedFunds"));
    }

    public async Task<bool> PaymentReferenceExistsAsync(string realmId, PaymentImportEntity entity, string payeeId,
        string reference, CancellationToken ct)
    {
        var context = await Context(realmId, ct);
        if (entity == PaymentImportEntity.BillPayment)
            return await Task.Run(() => new QueryService<BillPayment>(context)
                .ExecuteIdsQuery($"select * from BillPayment where DocNumber = '{Escape(reference)}' maxresults 1").Count > 0, ct);

        // QuickBooks queries can filter by customer, but not by PaymentRefNum.
        var query = new QueryService<Payment>(context);
        const int pageSize = 1_000;
        const int limit = 10_000;
        for (var start = 1; start <= limit + 1; start += pageSize)
        {
            var fetch = start > limit ? 1 : pageSize;
            var page = await Task.Run(() => query.ExecuteIdsQuery(FormattableString.Invariant(
                $"select * from Payment where CustomerRef = '{Escape(payeeId)}' startposition {start} maxresults {fetch}")), ct);
            if (page.Any(row => string.Equals(row.PaymentRefNum, reference, StringComparison.OrdinalIgnoreCase))) return true;
            if (page.Count < fetch) return false;
        }
        throw new InvalidDataException("This customer's payment history exceeds the duplicate-check limit.");
    }

    public async Task<string> CreateRecordedPaymentAsync(string realmId, PaymentImportEntity entity, PreparedPayment payment, CancellationToken ct)
    {
        var context = await Context(realmId, ct);
        var service = new DataService(context);
        var request = BuildRecordedPayment(entity, payment);
        try
        {
            var created = await Task.Run<Transaction?>(() => request switch
            {
                Payment receipt => service.Add(receipt),
                BillPayment bill => service.Add(bill),
                _ => throw new ArgumentOutOfRangeException(nameof(entity))
            }, ct);

            var detailsMatch = created switch
            {
                Payment receipt => receipt.TotalAmtSpecified && receipt.TotalAmt == payment.Amount &&
                    (!receipt.UnappliedAmtSpecified || receipt.UnappliedAmt == 0m) &&
                    receipt.CustomerRef?.Value == payment.PayeeId && receipt.DepositToAccountRef?.Value == payment.AccountId &&
                    string.Equals(receipt.PaymentRefNum, payment.RefNumber, StringComparison.OrdinalIgnoreCase),
                BillPayment bill => bill.TotalAmtSpecified && bill.TotalAmt == payment.Amount &&
                    bill.VendorRef?.Value == payment.PayeeId && bill.APAccountRef?.Value == payment.Target?.PayableAccountId &&
                    bill.AnyIntuitObject is BillPaymentCheck check && check.BankAccountRef?.Value == payment.AccountId &&
                    string.Equals(bill.DocNumber, payment.RefNumber, StringComparison.OrdinalIgnoreCase),
                _ => false
            };
            if (!detailsMatch || created?.Id is not { Length: > 0 } id ||
                !MatchesPaymentAllocations(created.Line, entity, payment))
                throw new InvalidOperationException("QuickBooks did not confirm the requested payment and application.");
            return id;
        }
        catch (Intuit.Ipp.Exception.ValidationException ex)
        {
            throw new QboRejectedException("QuickBooks rejected the payment record. Review the payment and target document.", ex);
        }
    }

    internal static bool MatchesPaymentAllocations(Line[]? lines, PaymentImportEntity entity, PreparedPayment payment)
    {
        var allocations = payment.GetAllocations();
        if (lines is null || lines.Length != allocations.Count) return false;

        var expectedType = entity == PaymentImportEntity.Payment ? "Invoice" : "Bill";
        var expected = allocations.ToDictionary(line => line.DocumentId, line => line.Amount);
        foreach (var line in lines)
        {
            if (!line.AmountSpecified || line.LinkedTxn is not [{ TxnId: { } id, TxnType: var type }] ||
                !string.Equals(type, expectedType, StringComparison.OrdinalIgnoreCase) ||
                !expected.Remove(id, out var amount) || line.Amount != amount)
                return false;
        }
        return expected.Count == 0;
    }

    internal static Transaction BuildRecordedPayment(PaymentImportEntity entity, PreparedPayment payment)
    {
        var receipt = entity == PaymentImportEntity.Payment;
        Transaction request = receipt
            ? new Payment
            {
                CustomerRef = new ReferenceType { Value = payment.PayeeId },
                DepositToAccountRef = new ReferenceType { Value = payment.AccountId },
                PaymentRefNum = payment.RefNumber,
                TotalAmt = payment.Amount,
                TotalAmtSpecified = true,
                ProcessPayment = false,
                ProcessPaymentSpecified = true
            }
            : new BillPayment
            {
                DocNumber = payment.RefNumber,
                VendorRef = new ReferenceType { Value = payment.PayeeId },
                APAccountRef = new ReferenceType { Value = payment.Target!.PayableAccountId },
                PayType = BillPaymentTypeEnum.Check,
                PayTypeSpecified = true,
                AnyIntuitObject = new BillPaymentCheck
                {
                    BankAccountRef = new ReferenceType { Value = payment.AccountId },
                    PrintStatus = PrintStatusEnum.NotSet,
                    PrintStatusSpecified = true
                },
                TotalAmt = payment.Amount,
                TotalAmtSpecified = true
            };
        request.TxnDate = payment.Date.ToDateTime(TimeOnly.MinValue);
        request.TxnDateSpecified = true;
        request.PrivateNote = payment.PrivateNote.Length == 0 ? null : payment.PrivateNote;
        request.Line = payment.GetAllocations().Select(line => new Line
        {
            Amount = line.Amount, AmountSpecified = true,
            LinkedTxn = [new LinkedTxn { TxnId = line.DocumentId, TxnType = receipt ? "Invoice" : "Bill" }]
        }).ToArray();
        return request;
    }
}
