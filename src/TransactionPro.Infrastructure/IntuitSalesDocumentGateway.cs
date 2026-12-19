using Intuit.Ipp.Data;
using Intuit.Ipp.DataService;
using Intuit.Ipp.QueryFilter;
using TransactionPro.Application;
using Task = System.Threading.Tasks.Task;

namespace TransactionPro.Infrastructure;

public sealed partial class IntuitQboGateway : ISalesDocumentGateway
{
    public async Task<SalesImportPreferences> ReadSalesImportPreferencesAsync(string realmId, CancellationToken ct)
    {
        var context = await Context(realmId, ct);
        var preferences = await Task.Run(() => new QueryService<Preferences>(context)
            .ExecuteIdsQuery("select * from Preferences").SingleOrDefault(), ct);
        var sales = preferences?.SalesFormsPrefs;
        return new(sales is { CustomTxnNumbersSpecified: true, CustomTxnNumbers: true },
            sales is { AutoApplyCreditSpecified: true } ? sales.AutoApplyCredit : null,
            preferences?.CurrencyPrefs is { MultiCurrencyEnabled: true });
    }

    public async Task<string?> FindSalesDocumentIdAsync(string realmId, SalesDocumentEntity entity, string refNumber, CancellationToken ct)
    {
        var context = await Context(realmId, ct);
        var filter = $"where DocNumber = '{Escape(refNumber)}' maxresults 1";
        return await Task.Run(() => entity switch
        {
            SalesDocumentEntity.SalesReceipt => new QueryService<SalesReceipt>(context)
                .ExecuteIdsQuery($"select * from SalesReceipt {filter}").FirstOrDefault()?.Id,
            SalesDocumentEntity.CreditMemo => new QueryService<CreditMemo>(context)
                .ExecuteIdsQuery($"select * from CreditMemo {filter}").FirstOrDefault()?.Id,
            SalesDocumentEntity.Estimate => new QueryService<Estimate>(context)
                .ExecuteIdsQuery($"select * from Estimate {filter}").FirstOrDefault()?.Id,
            SalesDocumentEntity.RefundReceipt => new QueryService<RefundReceipt>(context)
                .ExecuteIdsQuery($"select * from RefundReceipt {filter}").FirstOrDefault()?.Id,
            _ => throw new ArgumentOutOfRangeException(nameof(entity))
        }, ct);
    }

    public async Task<string?> FindDepositAccountIdAsync(string realmId, string account, CancellationToken ct)
    {
        var context = await Context(realmId, ct);
        var field = account.Contains(':') ? "FullyQualifiedName" : "Name";
        var filter = $"where {field} = '{Escape(account)}' and Active = true maxresults 2";
        var found = await Task.Run(() => new QueryService<Account>(context).ExecuteIdsQuery($"select * from Account {filter}"), ct);
        if (found.Count > 1) throw new AmbiguousReferenceException("Deposit account", account);
        var match = found.SingleOrDefault();
        return match is { AccountTypeSpecified: true, AccountType: AccountTypeEnum.Bank or AccountTypeEnum.OtherCurrentAsset }
            ? match.Id : null;
    }

    public async Task<string> CreateSalesDocumentAsync(string realmId, SalesDocumentEntity entity, PreparedSalesDocument document, CancellationToken ct)
    {
        var context = await Context(realmId, ct);
        var service = new DataService(context);
        var transaction = IntuitSalesDocumentFactory.Build(entity, document);
        try
        {
            var created = await Task.Run<SalesTransaction?>(() => transaction switch
            {
                SalesReceipt receipt => service.Add(receipt),
                CreditMemo memo => service.Add(memo),
                Estimate estimate => service.Add(estimate),
                RefundReceipt refund => service.Add(refund),
                _ => throw new ArgumentOutOfRangeException(nameof(entity))
            }, ct);
            if (created?.Id is not { Length: > 0 } id || !string.Equals(created.DocNumber, document.RefNumber, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("QuickBooks did not confirm the document ID and reference number.");
            if (created is RefundReceipt refundReceipt &&
                (refundReceipt.DepositToAccountRef?.Value != document.DepositAccountId ||
                 refundReceipt.PaymentRefNum != document.PaymentRefNumber))
                throw new InvalidOperationException("QuickBooks did not confirm the requested refund account and payment reference.");
            return id;
        }
        catch (Intuit.Ipp.Exception.ValidationException ex)
        {
            throw new QboRejectedException("QuickBooks rejected the sales document. Review the customer, account, and line details.", ex);
        }
    }
}
