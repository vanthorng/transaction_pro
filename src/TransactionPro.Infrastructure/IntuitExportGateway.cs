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
        var context = await ContextAsync(realmId, ct);
        var rows = new List<IReadOnlyDictionary<string, string>>();
        for (var start = 1; ; start += 1000)
        {
            ct.ThrowIfCancellationRequested();
            if (start > 50_000) throw new InvalidOperationException("Export exceeds 50,000 rows; narrow the date range");
            if (spec.Entity == "Invoice")
            {
                var conditions = new List<string>();
                if (from is not null) conditions.Add($"TxnDate >= '{from:yyyy-MM-dd}'");
                if (to is not null) conditions.Add($"TxnDate <= '{to:yyyy-MM-dd}'");
                var where = conditions.Count == 0 ? "" : " where " + string.Join(" and ", conditions);
                var query = $"select * from Invoice{where} startposition {start} maxresults 1000";
                var page = await Task.Run(() => new QueryService<Invoice>(context).ExecuteIdsQuery(query), ct);
                foreach (var invoice in page)
                    rows.Add(new Dictionary<string, string>
                    {
                        ["Id"] = invoice.Id ?? "", ["DocNumber"] = invoice.DocNumber ?? "",
                        ["TxnDate"] = invoice.TxnDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        ["CustomerId"] = invoice.CustomerRef?.Value ?? "",
                        ["TotalAmt"] = invoice.TotalAmt.ToString(CultureInfo.InvariantCulture)
                    });
                if (page.Count < 1000) break;
            }
            else
            {
                var page = await Task.Run(() => new QueryService<Customer>(context)
                    .ExecuteIdsQuery($"select * from Customer startposition {start} maxresults 1000"), ct);
                foreach (var customer in page)
                    rows.Add(new Dictionary<string, string>
                    {
                        ["Id"] = customer.Id ?? "", ["DisplayName"] = customer.DisplayName ?? "",
                        ["PrimaryEmail"] = customer.PrimaryEmailAddr?.Address ?? "",
                        ["Active"] = customer.Active.ToString()
                    });
                if (page.Count < 1000) break;
            }
        }
        return rows;
    }
}
