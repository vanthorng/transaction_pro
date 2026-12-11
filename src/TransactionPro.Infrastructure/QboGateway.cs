using System.Net.Http.Headers;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Intuit.Ipp.Core;
using Intuit.Ipp.Data;
using Intuit.Ipp.DataService;
using Intuit.Ipp.QueryFilter;
using Intuit.Ipp.Security;
using Microsoft.EntityFrameworkCore;
using TransactionPro.Application;
using TransactionPro.Domain;
using Task = System.Threading.Tasks.Task;

namespace TransactionPro.Infrastructure;

public sealed class QboOptions
{
    public string ClientId { get; set; } = "";
    public string ClientSecret { get; set; } = "";
    public string RedirectUri { get; set; } = "";
    public bool Sandbox { get; set; } = true;
    public string TokenEncryptionKey { get; set; } = "";
}

public sealed class TokenCipher(QboOptions options)
{
    private readonly byte[] key = Decode(options.TokenEncryptionKey);
    private static byte[] Decode(string source)
    {
        if (string.IsNullOrEmpty(source)) throw new InvalidOperationException("Qbo:TokenEncryptionKey must be configured");
        byte[] key;
        try { key = Convert.FromBase64String(source); }
        catch (FormatException ex) { throw new InvalidOperationException("Qbo:TokenEncryptionKey must be 32 bytes in base64", ex); }
        if (key.Length != 32) throw new InvalidOperationException("Qbo:TokenEncryptionKey must be 32 bytes in base64");
        return key;
    }
    public string Encrypt(string value)
    {
        var nonce = System.Security.Cryptography.RandomNumberGenerator.GetBytes(12);
        var body = Encoding.UTF8.GetBytes(value);
        var cipher = new byte[body.Length];
        var tag = new byte[16];
        using var aes = new System.Security.Cryptography.AesGcm(key, 16);
        aes.Encrypt(nonce, body, cipher, tag);
        return Convert.ToBase64String([.. nonce, .. tag, .. cipher]);
    }
    public string Decrypt(string value)
    {
        var data = Convert.FromBase64String(value);
        var plain = new byte[data.Length - 28];
        using var aes = new System.Security.Cryptography.AesGcm(key, 16);
        aes.Decrypt(data[..12], data[28..], data[12..28], plain);
        return Encoding.UTF8.GetString(plain);
    }
}

public sealed class OAuthService(ImportDbContext db, HttpClient http, QboOptions options, TokenCipher cipher) : IConnectionService
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> RefreshLocks = new();
    private const string AuthUrl = "https://appcenter.intuit.com/connect/oauth2";
    private const string TokenUrl = "https://oauth.platform.intuit.com/oauth2/v1/tokens/bearer";

    public async Task<Uri> BeginAsync(string operatorId, Guid? initiatedByUserId, CancellationToken ct)
    {
        var state = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        db.OAuthStates.Add(new OAuthState { State = state, OperatorId = operatorId,
            OrganizationId = operatorId == "admin" ? TenantIds.Legacy : Guid.Parse(operatorId),
            InitiatedByUserId = initiatedByUserId, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10) });
        await db.SaveChangesAsync(ct);
        var query = $"client_id={Uri.EscapeDataString(options.ClientId)}&response_type=code&scope=com.intuit.quickbooks.accounting&redirect_uri={Uri.EscapeDataString(options.RedirectUri)}&state={state}";
        return new Uri($"{AuthUrl}?{query}");
    }

    public async Task CompleteAsync(string state, string code, string realmId, CancellationToken ct)
    {
        var pending = await db.OAuthStates.AsNoTracking().SingleOrDefaultAsync(x => x.State == state, ct);
        if (pending is null || pending.ExpiresAt <= DateTimeOffset.UtcNow) throw new InvalidOperationException("Invalid or expired OAuth state");
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""SELECT 1 FROM "Organizations" WHERE "Id" = {pending.OrganizationId} FOR UPDATE""", ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({realmId}, 48397))", ct);
        if (pending.InitiatedByUserId is Guid userId)
        {
            var authorized = await SubscriptionStore.ActiveTrials(db, DateTimeOffset.UtcNow)
                .AnyAsync(x => x.OrganizationId == pending.OrganizationId, ct) &&
                await db.Memberships.AnyAsync(x => x.OrganizationId == pending.OrganizationId && x.UserId == userId &&
                    (x.Role == "Owner" || x.Role == "Admin"), ct);
            if (!authorized) throw new InvalidOperationException("OAuth initiator no longer has company access");
            var connected = db.RealmConnections.Where(x => x.OrganizationId == pending.OrganizationId && x.IsConnected);
            if (!await connected.AnyAsync(x => x.RealmId == realmId, ct) &&
                await connected.CountAsync(ct) >= PlanCatalog.TrialCompanyLimit)
                throw new SubscriptionException("company_limit_reached");
        }
        else if (pending.OperatorId != "admin" ||
            await db.Organizations.AnyAsync(x => x.Id == TenantIds.Legacy && x.IsClaimed, ct))
            throw new InvalidOperationException("Legacy OAuth state is no longer valid");
        if (await db.RealmConnections.AnyAsync(x => x.RealmId == realmId && x.OrganizationId != pending.OrganizationId, ct))
            throw new InvalidOperationException("QBO company belongs to another organization");
        if (await db.OAuthStates.Where(x => x.State == state && x.ExpiresAt > DateTimeOffset.UtcNow).ExecuteDeleteAsync(ct) != 1)
            throw new InvalidOperationException("Invalid or expired OAuth state");
        var tokens = await ExchangeAsync(new Dictionary<string,string> { ["grant_type"]="authorization_code", ["code"]=code, ["redirect_uri"]=options.RedirectUri }, ct);
        var access = tokens.GetProperty("access_token").GetString()!;
        var host = options.Sandbox ? "sandbox-quickbooks.api.intuit.com" : "quickbooks.api.intuit.com";
        var escapedRealm = Uri.EscapeDataString(realmId);
        using var companyRequest = new HttpRequestMessage(HttpMethod.Get, $"https://{host}/v3/company/{escapedRealm}/companyinfo/{escapedRealm}");
        companyRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
        companyRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var company = await http.SendAsync(companyRequest, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!company.IsSuccessStatusCode)
            throw new InvalidOperationException("The QBO token could not be verified for the requested company");
        var connection = await db.RealmConnections.FindAsync([realmId], ct) ?? new RealmConnection { RealmId = realmId };
        if (db.Entry(connection).State != EntityState.Detached && connection.OrganizationId != pending.OrganizationId)
            throw new InvalidOperationException("QBO company is connected to another organization");
        connection.OrganizationId = pending.OrganizationId;
        connection.OperatorId = pending.OperatorId;
        connection.IsSandbox = options.Sandbox;
        connection.IsConnected = true;
        connection.AccessTokenCipher = cipher.Encrypt(access);
        connection.RefreshTokenCipher = cipher.Encrypt(tokens.GetProperty("refresh_token").GetString()!);
        connection.AccessExpiresAt = DateTimeOffset.UtcNow.AddSeconds(tokens.GetProperty("expires_in").GetInt32() - 60);
        if (db.Entry(connection).State == EntityState.Detached) db.RealmConnections.Add(connection);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    public async Task<string> GetAccessTokenAsync(string realmId, CancellationToken ct)
    {
        var gate = RefreshLocks.GetOrAdd(realmId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var connection = await db.RealmConnections.AsNoTracking().SingleAsync(x => x.RealmId == realmId, ct);
            if (connection.AccessExpiresAt > DateTimeOffset.UtcNow) return cipher.Decrypt(connection.AccessTokenCipher);
            var oldRefreshCipher = connection.RefreshTokenCipher;
            var tokens = await ExchangeAsync(new Dictionary<string,string> { ["grant_type"]="refresh_token", ["refresh_token"]=cipher.Decrypt(oldRefreshCipher) }, ct);
            var access = tokens.GetProperty("access_token").GetString()!;
            var refresh = tokens.GetProperty("refresh_token").GetString()!;
            var changed = await db.RealmConnections.Where(x => x.RealmId == realmId && x.RefreshTokenCipher == oldRefreshCipher)
                .ExecuteUpdateAsync(x => x.SetProperty(c => c.AccessTokenCipher, cipher.Encrypt(access))
                    .SetProperty(c => c.RefreshTokenCipher, cipher.Encrypt(refresh))
                    .SetProperty(c => c.AccessExpiresAt, DateTimeOffset.UtcNow.AddSeconds(tokens.GetProperty("expires_in").GetInt32() - 60)), ct);
            if (changed == 0)
            {
                var latest = await db.RealmConnections.AsNoTracking().SingleAsync(x => x.RealmId == realmId, ct);
                return cipher.Decrypt(latest.AccessTokenCipher);
            }
            return access;
        }
        finally { gate.Release(); }
    }

    private async Task<JsonElement> ExchangeAsync(Dictionary<string,string> form, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, TokenUrl);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ClientId}:{options.ClientSecret}")));
        request.Content = new FormUrlEncodedContent(form);
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return json.RootElement.Clone();
    }
}

public sealed partial class IntuitQboGateway(OAuthService oauth, ImportDbContext db) : IQboGateway, IBillGateway, IContactGateway
{
    private async Task<ServiceContext> Context(string realmId, CancellationToken ct)
    {
        var connection = await db.RealmConnections.SingleAsync(x => x.RealmId == realmId, ct);
        var token = await oauth.GetAccessTokenAsync(realmId, ct);
        var context = new ServiceContext(realmId, IntuitServicesType.QBO, new OAuth2RequestValidator(token));
        if (connection.IsSandbox) context.IppConfiguration.BaseUrl.Qbo = "https://sandbox-quickbooks.api.intuit.com/";
        context.TrackingID = Guid.NewGuid();
        return context;
    }

    private static string Escape(string value) => value.Replace("\\", "\\\\").Replace("'", "\\'");

    public async Task<string> GetCountryAsync(string realmId, CancellationToken ct = default)
    {
        var context = await Context(realmId, ct);
        return await Task.Run(() => new QueryService<CompanyInfo>(context).ExecuteIdsQuery("select * from CompanyInfo startposition 1 maxresults 1").First().Country, ct);
    }

    public async Task<string?> FindCustomerIdAsync(string realmId, string name, CancellationToken ct = default)
    {
        var context = await Context(realmId, ct);
        var found = await Task.Run(() => new QueryService<Customer>(context).ExecuteIdsQuery($"select * from Customer where DisplayName = '{Escape(name)}' maxresults 2"), ct);
        if (found.Count > 1) throw new AmbiguousReferenceException("Customer", name);
        return found.SingleOrDefault()?.Id;
    }

    public async Task<string?> FindItemIdAsync(string realmId, string name, CancellationToken ct = default)
    {
        var context = await Context(realmId, ct);
        var found = await Task.Run(() => new QueryService<Item>(context).ExecuteIdsQuery($"select * from Item where Name = '{Escape(name)}' maxresults 2"), ct);
        if (found.Count > 1) throw new AmbiguousReferenceException("Item", name);
        return found.SingleOrDefault()?.Id;
    }

    public async Task<string?> FindTaxCodeIdAsync(string realmId, string name, CancellationToken ct = default)
    {
        var context = await Context(realmId, ct);
        var found = await Task.Run(() => new QueryService<TaxCode>(context).ExecuteIdsQuery($"select * from TaxCode where Name = '{Escape(name)}' maxresults 2"), ct);
        if (found.Count > 1) throw new AmbiguousReferenceException("TaxCode", name);
        return found.SingleOrDefault()?.Id;
    }

    public async Task<string?> FindInvoiceIdAsync(string realmId, string refNumber, CancellationToken ct = default)
    {
        var context = await Context(realmId, ct);
        var found = await Task.Run(() => new QueryService<Invoice>(context).ExecuteIdsQuery($"select * from Invoice where DocNumber = '{Escape(refNumber)}' maxresults 2"), ct);
        return found.FirstOrDefault()?.Id;
    }

    public async Task<string> CreateInvoiceAsync(string realmId, PreparedInvoice prepared, CancellationToken ct = default)
    {
        var context = await Context(realmId, ct);
        var invoice = IntuitInvoiceFactory.Build(prepared);
        try
        {
            var created = await Task.Run(() => new DataService(context).Add(invoice), ct);
            return created.Id;
        }
        catch (Intuit.Ipp.Exception.ValidationException ex)
        {
            throw new QboRejectedException(ex.Message, ex);
        }
    }

    public async Task<string?> ResolveAsync(string realmId, BillReference type, string name, CancellationToken ct)
    {
        var context = await Context(realmId, ct);
        var escaped = Escape(name);
        var qualified = name.Contains(':') ? "FullyQualifiedName" : "Name";
        return type switch
        {
            BillReference.Vendor => await ResolveId<Vendor>(context, "Vendor", "DisplayName", escaped, x => x.Id, ct),
            BillReference.Item => await ResolveId<Item>(context, "Item", qualified, escaped, x => x.Id, ct),
            BillReference.Term => await ResolveId<Term>(context, "Term", "Name", escaped, x => x.Id, ct),
            BillReference.TaxCode => await ResolveId<TaxCode>(context, "TaxCode", "Name", escaped, x => x.Id, ct),
            BillReference.PayableAccount or BillReference.ExpenseAccount => await ResolveId<Account>(
                context, "Account", qualified, escaped,
                account => (account.AccountType == AccountTypeEnum.AccountsPayable) == (type == BillReference.PayableAccount) ? account.Id : null, ct),
            _ => throw new ArgumentOutOfRangeException(nameof(type))
        };
    }

    private static async Task<string?> ResolveId<T>(ServiceContext ctx, string entity, string field, string escaped,
        Func<T, string?> getId, CancellationToken ct) where T : IEntity
    {
        var found = await Task.Run(() => new QueryService<T>(ctx)
            .ExecuteIdsQuery($"select * from {entity} where {field} = '{escaped}' maxresults 2"), ct);
        if (found.Count > 1) throw new AmbiguousReferenceException(entity, escaped);
        return found.Count == 0 ? null : getId(found[0]);
    }

    public async Task<string?> FindBillIdAsync(string realmId, string vendorId, string refNumber, CancellationToken ct)
    {
        var ctx = await Context(realmId, ct);
        var query = new QueryService<Bill>(ctx);
        for (var offset = 1; ; offset += 1000)
        {
            ct.ThrowIfCancellationRequested();
            var page = await Task.Run(() => query.ExecuteIdsQuery(FormattableString.Invariant(
                $"select * from Bill where DocNumber = '{Escape(refNumber)}' startposition {offset} maxresults 1000")), ct);
            var match = page.FirstOrDefault(bill => bill.VendorRef?.Value == vendorId);
            if (match is not null) return match.Id;
            if (page.Count < 1000) return null;
        }
    }

    public async Task<string> CreateBillAsync(string realmId, PreparedBill prepared, CancellationToken ct)
    {
        var ctx = await Context(realmId, ct);
        var bill = IntuitBillFactory.Build(prepared);
        try
        {
            var created = await Task.Run(() => new DataService(ctx).Add(bill), ct);
            return !string.IsNullOrEmpty(created.Id) ? created.Id : throw new InvalidOperationException("QBO did not return a bill ID");
        }
        catch (Intuit.Ipp.Exception.ValidationException ex)
        {
            throw new QboRejectedException("QuickBooks rejected the bill. Review the vendor and line details.", ex);
        }
    }

    public async Task<IReadOnlyList<ContactConflict>> FindConflictsAsync(string realmId, IReadOnlyList<string> displayNames, CancellationToken ct)
    {
        if (displayNames.Count == 0) return [];
        var ctx = await Context(realmId, ct);
        var matches = new List<ContactConflict>();
        foreach (var names in displayNames.Chunk(20))
        {
            var values = string.Join(", ", names.Select(name => $"'{Escape(name)}'"));
            var filter = $"where DisplayName IN ({values}) and Active IN (true, false)";
            await ReadConflicts<Customer>(ctx, "Customer", filter, contact => contact.DisplayName, matches, ct);
            await ReadConflicts<Vendor>(ctx, "Vendor", filter, contact => contact.DisplayName, matches, ct);
            await ReadConflicts<Employee>(ctx, "Employee", filter, contact => contact.DisplayName, matches, ct);
        }
        return matches;
    }

    private static async Task ReadConflicts<T>(ServiceContext context, string entity, string filter,
        Func<T, string?> getName, List<ContactConflict> matches, CancellationToken ct) where T : IEntity
    {
        ct.ThrowIfCancellationRequested();
        var page = await Task.Run(() => new QueryService<T>(context)
            .ExecuteIdsQuery($"select * from {entity} {filter} maxresults 1000"), ct);
        foreach (var row in page)
            if (getName(row) is { Length: > 0 } name)
                matches.Add(new ContactConflict(entity, name));
    }

    public async Task<string> CreateContactAsync(string realmId, ContactEntity entity, ContactDetails details, CancellationToken ct)
    {
        var ctx = await Context(realmId, ct);
        var service = new DataService(ctx);
        try
        {
            var id = await Task.Run(() => entity switch
            {
                ContactEntity.Customer => service.Add(IntuitContactFactory.BuildCustomer(details)).Id,
                ContactEntity.Vendor => service.Add(IntuitContactFactory.BuildVendor(details)).Id,
                _ => throw new ArgumentOutOfRangeException(nameof(entity))
            }, ct);
            return !string.IsNullOrEmpty(id) ? id : throw new InvalidOperationException("QBO did not return a contact ID");
        }
        catch (Intuit.Ipp.Exception.ValidationException ex)
        {
            throw new QboRejectedException("QuickBooks rejected the contact. Review its display name and fields.", ex);
        }
    }
}



