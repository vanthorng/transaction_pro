using Intuit.Ipp.Data;
using Intuit.Ipp.DataService;
using Intuit.Ipp.QueryFilter;
using TransactionPro.Application;
using Task = System.Threading.Tasks.Task;

namespace TransactionPro.Infrastructure;

public sealed partial class IntuitQboGateway : IPurchaseOrderGateway, IVendorCreditGateway
{
    public async Task<PurchaseOrderPreferences> ReadPurchaseOrderPreferencesAsync(string realmId, CancellationToken ct)
    {
        var preferences = await ReadPurchasePreferencesAsync(realmId, ct);
        return new(PurchaseSettingEnabled(preferences, "PurchaseOrderEnabled"), PurchaseSettingEnabled(preferences, "UseCustomTxnNumbers"),
            preferences?.CurrencyPrefs is { MultiCurrencyEnabled: true });
    }

    public async Task<bool> CanImportVendorCreditsAsync(string realmId, CancellationToken ct)
    {
        var preferences = await ReadPurchasePreferencesAsync(realmId, ct);
        return preferences is not null && preferences.CurrencyPrefs is not { MultiCurrencyEnabled: true } &&
            PurchaseSettingEnabled(preferences, "UseCustomTxnNumbers");
    }

    private async Task<Preferences?> ReadPurchasePreferencesAsync(string realmId, CancellationToken ct)
    {
        var context = await Context(realmId, ct);
        return await Task.Run(() => new QueryService<Preferences>(context)
            .ExecuteIdsQuery("select * from Preferences").SingleOrDefault(), ct);
    }

    private static bool PurchaseSettingEnabled(Preferences? preferences, string key) =>
        preferences?.OtherPrefs?.Any(setting => setting.Name == $"VendorAndPurchasesPrefs.{key}" &&
            bool.TryParse(setting.Value, out var value) && value) == true;

    public async Task<string?> FindVendorCreditIdAsync(string realmId, string refNumber, CancellationToken ct)
    {
        var context = await Context(realmId, ct);
        return await Task.Run(() => new QueryService<VendorCredit>(context)
            .ExecuteIdsQuery($"select * from VendorCredit where DocNumber = '{Escape(refNumber)}' maxresults 1")
            .FirstOrDefault()?.Id, ct);
    }

    public async Task<string> CreateVendorCreditAsync(string realmId, PreparedBill credit, CancellationToken ct)
    {
        var context = await Context(realmId, ct);
        var request = IntuitBillFactory.BuildVendorCredit(credit);
        try
        {
            var created = await Task.Run(() => new DataService(context).Add(request), ct);
            if (created?.Id is not { Length: > 0 } id ||
                !string.Equals(created.DocNumber, credit.RefNumber, StringComparison.OrdinalIgnoreCase) ||
                created.VendorRef?.Value != credit.VendorId)
                throw new InvalidOperationException("QuickBooks did not confirm the vendor credit ID, reference and vendor.");
            return id;
        }
        catch (Intuit.Ipp.Exception.ValidationException ex)
        {
            throw new QboRejectedException("QuickBooks rejected the vendor credit. Review the vendor, accounts and lines.", ex);
        }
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
