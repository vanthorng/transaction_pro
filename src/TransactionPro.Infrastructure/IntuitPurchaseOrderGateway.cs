using Intuit.Ipp.Data;
using Intuit.Ipp.DataService;
using Intuit.Ipp.QueryFilter;
using TransactionPro.Application;
using Task = System.Threading.Tasks.Task;

namespace TransactionPro.Infrastructure;

public sealed partial class IntuitQboGateway : IPurchaseOrderGateway
{
    public async Task<PurchaseOrderPreferences> ReadPurchaseOrderPreferencesAsync(string realmId, CancellationToken ct)
    {
        var context = await Context(realmId, ct);
        var preferences = await Task.Run(() => new QueryService<Preferences>(context)
            .ExecuteIdsQuery("select * from Preferences").SingleOrDefault(), ct);
        bool Enabled(string key) => preferences?.OtherPrefs?.Any(setting =>
            setting.Name == $"VendorAndPurchasesPrefs.{key}" && bool.TryParse(setting.Value, out var value) && value) == true;

        return new(Enabled("PurchaseOrderEnabled"), Enabled("UseCustomTxnNumbers"),
            preferences?.CurrencyPrefs is { MultiCurrencyEnabled: true });
    }

    public async Task<string?> FindPurchaseOrderIdAsync(string realmId, string refNumber, CancellationToken ct)
    {
        var context = await Context(realmId, ct);
        return await Task.Run(() => new QueryService<PurchaseOrder>(context)
            .ExecuteIdsQuery($"select * from PurchaseOrder where DocNumber = '{Escape(refNumber)}' maxresults 1")
            .FirstOrDefault()?.Id, ct);
    }

    public async Task<string> CreatePurchaseOrderAsync(string realmId, PreparedBill purchaseOrder, CancellationToken ct)
    {
        var context = await Context(realmId, ct);
        var order = IntuitBillFactory.BuildPurchaseOrder(purchaseOrder);
        try
        {
            var created = await Task.Run(() => new DataService(context).Add(order), ct);
            if (created?.Id is not { Length: > 0 } id ||
                !string.Equals(created.DocNumber, purchaseOrder.RefNumber, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("QuickBooks did not confirm the purchase order ID and reference number.");
            return id;
        }
        catch (Intuit.Ipp.Exception.ValidationException ex)
        {
            throw new QboRejectedException("QuickBooks rejected the purchase order. Review the vendor, A/P account, and item details.", ex);
        }
    }
}
