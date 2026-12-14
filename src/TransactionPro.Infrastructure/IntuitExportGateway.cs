using System.Globalization;
using Intuit.Ipp.Core;
using Intuit.Ipp.Data;
using Intuit.Ipp.QueryFilter;
using Intuit.Ipp.Security;
using Microsoft.EntityFrameworkCore;
using TransactionPro.Application;
using Task = System.Threading.Tasks.Task;

namespace TransactionPro.Infrastructure;

public sealed class IntuitExportGateway(OAuthService oauth, ImportDbContext db) : IExportGateway
{
    private async Task<ServiceContext> ContextAsync(string realmId, CancellationToken ct)
    {
        var connection = await db.RealmConnections.AsNoTracking().SingleAsync(x => x.RealmId == realmId, ct);
        var token = await oauth.GetAccessTokenAsync(realmId, ct);
        var context = new ServiceContext(realmId, IntuitServicesType.QBO, new OAuth2RequestValidator(token));
        if (connection.IsSandbox) context.IppConfiguration.BaseUrl.Qbo = "https://sandbox-quickbooks.api.intuit.com/";
        context.TrackingID = Guid.NewGuid();
        return context;
    }

    public async Task<IReadOnlyList<IReadOnlyDictionary<string, string>>> QueryAsync(string realmId, ExportSpec spec,
        DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        if (!spec.AcceptsDateRange(from, to)) throw new ArgumentException("Invalid date range for this entity");
        var context = await ContextAsync(realmId, ct);
        var query = spec.Entity switch
        {
            "Invoice" => ReadAsync<Invoice>(context, "Invoice", TransactionDateFilter(from, to), invoice => Row(
                ("Id", invoice.Id), ("DocNumber", invoice.DocNumber), ("TxnDate", Date(invoice.TxnDate)),
                ("CustomerId", invoice.CustomerRef?.Value), ("TotalAmt", Number(invoice.TotalAmt))), ct),
            "Customer" => ReadAsync<Customer>(context, "Customer", "", customer => Row(
                ("Id", customer.Id), ("DisplayName", customer.DisplayName), ("PrimaryEmail", customer.PrimaryEmailAddr?.Address),
                ("Active", customer.Active.ToString())), ct),
            "Bill" => ReadAsync<Bill>(context, "Bill", TransactionDateFilter(from, to), bill => Row(
                ("Id", bill.Id), ("DocNumber", bill.DocNumber), ("TxnDate", Date(bill.TxnDate)), ("DueDate", Date(bill.DueDate)),
                ("VendorId", bill.VendorRef?.Value), ("TotalAmt", bill.TotalAmtSpecified ? Number(bill.TotalAmt) : null),
                ("Balance", bill.BalanceSpecified ? Number(bill.Balance) : null), ("Currency", bill.CurrencyRef?.Value)), ct),
            "SalesReceipt" => ReadAsync<SalesReceipt>(context, "SalesReceipt", TransactionDateFilter(from, to), receipt =>
                SalesRow(receipt, ("DepositToAccountId", receipt.DepositToAccountRef?.Value)), ct),
            "CreditMemo" => ReadAsync<CreditMemo>(context, "CreditMemo", TransactionDateFilter(from, to), memo =>
                SalesRow(memo, ("Balance", memo.BalanceSpecified ? Number(memo.Balance) : null)), ct),
            "Estimate" => ReadAsync<Estimate>(context, "Estimate", TransactionDateFilter(from, to), estimate =>
                SalesRow(estimate, ("ExpirationDate", estimate.ExpirationDateSpecified ? Date(estimate.ExpirationDate) : null),
                    ("TxnStatus", estimate.TxnStatus)), ct),
            "PurchaseOrder" => ReadAsync<PurchaseOrder>(context, "PurchaseOrder", TransactionDateFilter(from, to), order => Row(
                ("Id", order.Id), ("DocNumber", order.DocNumber), ("TxnDate", order.TxnDateSpecified ? Date(order.TxnDate) : null),
                ("VendorId", order.VendorRef?.Value), ("TotalAmt", order.TotalAmtSpecified ? Number(order.TotalAmt) : null),
                ("Currency", order.CurrencyRef?.Value), ("APAccountId", order.APAccountRef?.Value),
                ("POStatus", order.POStatusSpecified ? order.POStatus.ToString() : null)), ct),
            "Payment" => ReadAsync<Payment>(context, "Payment", TransactionDateFilter(from, to), PaymentRow, ct),
            "BillPayment" => ReadAsync<BillPayment>(context, "BillPayment", TransactionDateFilter(from, to), BillPaymentRow, ct),
            "Vendor" => ReadAsync<Vendor>(context, "Vendor", AllActiveStatuses, vendor => Row(
                ("Id", vendor.Id), ("DisplayName", vendor.DisplayName), ("CompanyName", vendor.CompanyName),
                ("PrimaryEmail", vendor.PrimaryEmailAddr?.Address), ("Active", vendor.Active.ToString())), ct),
            "Item" => ReadAsync<Item>(context, "Item", AllActiveStatuses, item => Row(
                ("Id", item.Id), ("Name", item.Name), ("Sku", item.Sku), ("Type", item.TypeSpecified ? item.Type.ToString() : null),
                ("UnitPrice", item.UnitPriceSpecified ? Number(item.UnitPrice) : null),
                ("IncomeAccountId", item.IncomeAccountRef?.Value), ("Active", item.Active.ToString())), ct),
            "Account" => ReadAsync<Account>(context, "Account", AllActiveStatuses, account => Row(
                ("Id", account.Id), ("Name", account.Name), ("FullyQualifiedName", account.FullyQualifiedName),
                ("AccountType", account.AccountTypeSpecified ? account.AccountType.ToString() : null),
                ("AccountSubType", account.AccountSubType), ("AccountNumber", account.AcctNum), ("Active", account.Active.ToString())), ct),
            _ => throw new ArgumentException("Unsupported export entity", nameof(spec))
        };
        return await query;
    }

    private const string AllActiveStatuses = " where Active IN (true, false)";
    private const int PageSize = 1_000;
    private const int RowLimit = 50_000;

    private static async Task<IReadOnlyList<IReadOnlyDictionary<string, string>>> ReadAsync<T>(
        ServiceContext context, string entity, string where, Func<T, IReadOnlyDictionary<string, string>> map,
        CancellationToken ct) where T : IEntity
    {
        var rows = new List<IReadOnlyDictionary<string, string>>();
        var service = new QueryService<T>(context);
        for (var start = 1; ; start += PageSize)
        {
            ct.ThrowIfCancellationRequested();
            var pageSize = start > RowLimit ? 1 : PageSize;
            var query = FormattableString.Invariant($"select * from {entity}{where} startposition {start} maxresults {pageSize}");
            var page = await Task.Run(() => service.ExecuteIdsQuery(query), ct);
            if (rows.Count + page.Count > RowLimit)
                throw new ExportRowLimitException(RowLimit);
            rows.AddRange(page.Select(map));
            if (page.Count < pageSize) return rows;
        }
    }

    private static string TransactionDateFilter(DateOnly? from, DateOnly? to)
    {
        var conditions = new List<string>(2);
        if (from is DateOnly start) conditions.Add(FormattableString.Invariant($"TxnDate >= '{start:yyyy-MM-dd}'"));
        if (to is DateOnly end) conditions.Add(FormattableString.Invariant($"TxnDate <= '{end:yyyy-MM-dd}'"));
        return conditions.Count == 0 ? "" : " where " + string.Join(" and ", conditions);
    }

    private static IReadOnlyDictionary<string, string> SalesRow(SalesTransaction document, params (string Field, string? Value)[] extra) =>
        Row([("Id", document.Id), ("DocNumber", document.DocNumber), ("TxnDate", document.TxnDateSpecified ? Date(document.TxnDate) : null),
            ("CustomerId", document.CustomerRef?.Value), ("TotalAmt", document.TotalAmtSpecified ? Number(document.TotalAmt) : null),
            ("Currency", document.CurrencyRef?.Value), ..extra]);

    internal static IReadOnlyDictionary<string, string> PaymentRow(Payment payment) =>
        Row(("Id", payment.Id), ("PaymentRefNum", payment.PaymentRefNum),
            ("TxnDate", payment.TxnDateSpecified ? Date(payment.TxnDate) : null),
            ("CustomerId", payment.CustomerRef?.Value), ("TotalAmt", payment.TotalAmtSpecified ? Number(payment.TotalAmt) : null),
            ("UnappliedAmt", payment.UnappliedAmtSpecified ? Number(payment.UnappliedAmt) : null), ("Currency", payment.CurrencyRef?.Value),
            ("DepositToAccountId", payment.DepositToAccountRef?.Value), ("PaymentMethodId", payment.PaymentMethodRef?.Value));

    internal static IReadOnlyDictionary<string, string> BillPaymentRow(BillPayment payment) =>
        Row(("Id", payment.Id), ("DocNumber", payment.DocNumber),
            ("TxnDate", payment.TxnDateSpecified ? Date(payment.TxnDate) : null),
            ("VendorId", payment.VendorRef?.Value), ("TotalAmt", payment.TotalAmtSpecified ? Number(payment.TotalAmt) : null),
            ("Currency", payment.CurrencyRef?.Value), ("PayType", payment.PayTypeSpecified ? payment.PayType.ToString() : null),
            ("APAccountId", payment.APAccountRef?.Value),
            ("BankAccountId", (payment.AnyIntuitObject as BillPaymentCheck)?.BankAccountRef?.Value),
            ("CreditCardAccountId", (payment.AnyIntuitObject as BillPaymentCreditCard)?.CCAccountRef?.Value));

    private static string? Date(DateTime value) =>
        value == default ? null : value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Number(decimal value) => value.ToString(CultureInfo.InvariantCulture);
    private static IReadOnlyDictionary<string, string> Row(params (string Field, string? Value)[] fields) =>
        fields.ToDictionary(x => x.Field, x => x.Value ?? "");
}
