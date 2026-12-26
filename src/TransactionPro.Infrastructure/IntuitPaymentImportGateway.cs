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

    public async Task<PaymentTarget?> ReadPaymentTargetAsync(string realmId, PaymentImportEntity entity, string id,
        bool requireSourcePayableAccount, CancellationToken ct)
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
        if (bill is null || IsVoided(bill) || bill.status == EntityStatusEnum.Deleted) return null;
        var payableAccount = bill.APAccountRef?.Value;
        if (!requireSourcePayableAccount && string.IsNullOrEmpty(payableAccount))
        {
            var accounts = await Task.Run(() => new QueryService<Account>(context)
                .ExecuteIdsQuery("select * from Account where AccountType = 'Accounts Payable' and Active = true maxresults 2"), ct);
            if (accounts.Count == 1) payableAccount = accounts[0].Id;
        }
        return new(bill.VendorRef?.Value ?? "", bill.SyncToken, bill.BalanceSpecified ? bill.Balance : null, payableAccount);
    }

    public async Task<VendorCreditTarget?> ReadVendorCreditTargetAsync(string realmId, string id, CancellationToken ct)
    {
        var context = await Context(realmId, ct);
        var credit = await Task.Run(() => new QueryService<VendorCredit>(context)
            .ExecuteIdsQuery($"select * from VendorCredit where Id = '{Escape(id)}' maxresults 1").FirstOrDefault(), ct);
        if (credit is null || IsVoided(credit) || credit.status == EntityStatusEnum.Deleted) return null;

        decimal? balance = credit.BalanceSpecified ? credit.Balance : null;
        return new(credit.VendorRef?.Value ?? "", credit.SyncToken, balance, credit.APAccountRef?.Value,
            credit.TxnDateSpecified ? DateOnly.FromDateTime(credit.TxnDate) : null);
    }

    public async Task<CreditMemoTarget?> ReadCreditMemoTargetAsync(string realmId, string id, CancellationToken ct)
    {
        var context = await Context(realmId, ct);
        var memo = await Task.Run(() => new QueryService<CreditMemo>(context)
            .ExecuteIdsQuery($"select * from CreditMemo where Id = '{Escape(id)}' maxresults 1").FirstOrDefault(), ct);
        return MapCreditMemoTarget(memo);
    }

    internal static CreditMemoTarget? MapCreditMemoTarget(CreditMemo? memo)
    {
        if (memo is null || IsVoided(memo) || (memo.statusSpecified && memo.status == EntityStatusEnum.Deleted)) return null;
        return new(memo.CustomerRef?.Value ?? "", memo.SyncToken,
            memo.RemainingCreditSpecified ? memo.RemainingCredit : null,
            memo.TxnDateSpecified ? DateOnly.FromDateTime(memo.TxnDate) : null);
    }

    public async Task<bool> IsPaymentAccountEligibleAsync(string realmId, PaymentImportEntity entity, string id, BillPaymentPayType payType, CancellationToken ct)
    {
        var context = await Context(realmId, ct);
        var account = await Task.Run(() => new QueryService<Account>(context)
            .ExecuteIdsQuery($"select * from Account where Id = '{Escape(id)}' and Active = true maxresults 1")
            .FirstOrDefault(), ct);
        return account is { AccountTypeSpecified: true } && (entity == PaymentImportEntity.BillPayment
            ? account.AccountType == (payType == BillPaymentPayType.CreditCard ? AccountTypeEnum.CreditCard : AccountTypeEnum.Bank)
            : (account.AccountType == AccountTypeEnum.Bank ||
            (entity == PaymentImportEntity.Payment && account.AccountType == AccountTypeEnum.OtherCurrentAsset &&
                account.AccountSubType == "UndepositedFunds")));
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
                Payment receipt => MatchesCustomerPayment(receipt, payment),
                BillPayment bill => MatchesBillPayment(bill, payment),
                _ => false
            };
            const string unconfirmed = "QuickBooks did not confirm the requested payment and application.";
            if (created?.Id is not { Length: > 0 } id)
                throw new InvalidOperationException(unconfirmed);
            if (!detailsMatch || !MatchesPaymentAllocations(created.Line, entity, payment))
                throw new QboUnconfirmedCreateException(id, unconfirmed);
            return id;
        }
        catch (Intuit.Ipp.Exception.ValidationException ex)
        {
            throw new QboRejectedException("QuickBooks rejected the payment record. Review the payment and target document.", ex);
        }
    }

    internal static bool MatchesCustomerPayment(Payment receipt, PreparedPayment payment)
    {
        var received = payment.GetReceivedAmount();
        var usesCredit = payment.HasCreditMemos();
        var creditOnly = usesCredit && received == 0m;
        var account = receipt.DepositToAccountRef?.Value;
        return receipt.TotalAmtSpecified && receipt.TotalAmt == received &&
            (!receipt.UnappliedAmtSpecified || receipt.UnappliedAmt == 0m) &&
            receipt.CustomerRef?.Value == payment.PayeeId &&
            (account == payment.AccountId || (creditOnly && (payment.AccountId.Length == 0 || string.IsNullOrEmpty(account)))) &&
            (string.Equals(receipt.PaymentRefNum, payment.RefNumber, StringComparison.OrdinalIgnoreCase) ||
                (creditOnly && string.IsNullOrEmpty(receipt.PaymentRefNum))) &&
            (!usesCredit || (receipt.TxnDateSpecified && DateOnly.FromDateTime(receipt.TxnDate) == payment.Date));
    }

    internal static bool MatchesBillPayment(BillPayment bill, PreparedPayment payment)
    {
        if (payment.PayType == BillPaymentPayType.CreditCard)
            return bill.PayTypeSpecified && bill.PayType == BillPaymentTypeEnum.CreditCard &&
                bill.AnyIntuitObject is BillPaymentCreditCard card && card.CCAccountRef?.Value == payment.AccountId &&
                bill.TotalAmtSpecified && bill.TotalAmt == payment.GetFundedAmount() && bill.VendorRef?.Value == payment.PayeeId &&
                bill.APAccountRef?.Value == payment.GetPayableAccountId() &&
                string.Equals(bill.DocNumber, payment.RefNumber, StringComparison.OrdinalIgnoreCase) &&
                bill.TxnDateSpecified && DateOnly.FromDateTime(bill.TxnDate) == payment.Date;

        var hasCredit = payment.HasVendorCredits();
        var creditOnly = hasCredit && payment.GetFundedAmount() == 0m;
        var requireCheckDetails = hasCredit || payment.GetAllocations().Count > 1;
        var bankId = (bill.AnyIntuitObject as BillPaymentCheck)?.BankAccountRef?.Value;
        // Exact linked sources can confirm A/P when QuickBooks omits the optional response field.
        // A zero-dollar application can also omit the bank account and document number.
        return bill.TotalAmtSpecified && bill.TotalAmt == payment.GetFundedAmount() &&
            bill.VendorRef?.Value == payment.PayeeId &&
            (bill.APAccountRef?.Value == payment.GetPayableAccountId() || (hasCredit && bill.APAccountRef is null)) &&
            (bankId == payment.AccountId ||
                (creditOnly && bankId is null && bill.AnyIntuitObject is null or BillPaymentCheck)) &&
            (string.Equals(bill.DocNumber, payment.RefNumber, StringComparison.OrdinalIgnoreCase) ||
                (creditOnly && string.IsNullOrEmpty(bill.DocNumber))) &&
            (!requireCheckDetails || (bill.PayTypeSpecified && bill.PayType == BillPaymentTypeEnum.Check &&
                bill.TxnDateSpecified && DateOnly.FromDateTime(bill.TxnDate) == payment.Date));
    }

    internal static bool MatchesPaymentAllocations(Line[]? lines, PaymentImportEntity entity, PreparedPayment payment)
    {
        var allocations = payment.GetAllocations();
        var receipt = entity == PaymentImportEntity.Payment;
        var credits = receipt ? payment.GetCreditMemos().ToDictionary(credit => credit.Id, credit => credit.Amount)
            : payment.GetCredits().ToDictionary(credit => credit.Id, credit => credit.Amount);
        if (lines is null || lines.Length != allocations.Count + credits.Count) return false;

        var expectedType = receipt ? "Invoice" : "Bill";
        var expectedCreditType = receipt ? "CreditMemo" : "VendorCredit";
        var expected = allocations.ToDictionary(line => line.DocumentId, line => line.Amount);
        foreach (var line in lines)
        {
            if (!line.AmountSpecified || line.LinkedTxn is not [{ TxnId: { } id, TxnType: var type }]) return false;
            if (string.Equals(type, expectedCreditType, StringComparison.OrdinalIgnoreCase))
            {
                if (!credits.Remove(id, out var creditAmount) || line.Amount != creditAmount) return false;
            }
            else if (!string.Equals(type, expectedType, StringComparison.OrdinalIgnoreCase) ||
                !expected.Remove(id, out var amount) || line.Amount != amount)
                return false;
        }
        return expected.Count == 0 && credits.Count == 0;
    }

    internal static Transaction BuildRecordedPayment(PaymentImportEntity entity, PreparedPayment payment)
    {
        var receipt = entity == PaymentImportEntity.Payment;
        Transaction request = receipt
            ? new Payment
            {
                CustomerRef = new ReferenceType { Value = payment.PayeeId },
                DepositToAccountRef = payment.AccountId.Length == 0 ? null : new ReferenceType { Value = payment.AccountId },
                PaymentRefNum = payment.RefNumber,
                TotalAmt = payment.GetReceivedAmount(),
                TotalAmtSpecified = true,
                ProcessPayment = false,
                ProcessPaymentSpecified = true
            }
            : new BillPayment
            {
                DocNumber = payment.RefNumber,
                VendorRef = new ReferenceType { Value = payment.PayeeId },
                APAccountRef = new ReferenceType { Value = payment.GetPayableAccountId() },
                PayType = payment.PayType == BillPaymentPayType.CreditCard ? BillPaymentTypeEnum.CreditCard : BillPaymentTypeEnum.Check,
                PayTypeSpecified = true,
                AnyIntuitObject = payment.PayType == BillPaymentPayType.CreditCard
                    ? new BillPaymentCreditCard { CCAccountRef = new ReferenceType { Value = payment.AccountId } }
                    : new BillPaymentCheck
                {
                    BankAccountRef = new ReferenceType { Value = payment.AccountId },
                    PrintStatus = PrintStatusEnum.NotSet,
                    PrintStatusSpecified = true
                },
                TotalAmt = payment.GetFundedAmount(),
                TotalAmtSpecified = true
            };
        request.TxnDate = payment.Date.ToDateTime(TimeOnly.MinValue);
        request.TxnDateSpecified = true;
        request.PrivateNote = payment.PrivateNote.Length == 0 ? null : payment.PrivateNote;
        var invoiceOrBill = payment.GetAllocations().Select(line => LinkedLine(line.DocumentId, line.Amount, receipt ? "Invoice" : "Bill"));
        var credits = receipt
            ? payment.GetCreditMemos().Select(credit => LinkedLine(credit.Id, credit.Amount, "CreditMemo"))
            : payment.GetCredits().Select(credit => LinkedLine(credit.Id, credit.Amount, "VendorCredit"));
        request.Line = invoiceOrBill.Concat(credits).ToArray();
        return request;
    }

    private static Line LinkedLine(string id, decimal amount, string type) => new()
    {
        Amount = amount, AmountSpecified = true,
        LinkedTxn = [new LinkedTxn { TxnId = id, TxnType = type }]
    };
}
