using System.Net.Mail;
using System.Security.Cryptography;
using TransactionPro.Domain;

namespace TransactionPro.Application;

public enum ContactEntity { Customer, Vendor }

public sealed record ContactAddress(string Line1, string Line2, string Line3, string Line4, string City,
    string State, string PostalCode, string Country);

public sealed record ContactDetails(string DisplayName, string CompanyName, string Title, string FirstName, string MiddleName,
    string LastName, string Suffix, string PrintOnCheckName, string Email, string Phone, string Mobile, string Fax,
    string OtherPhone, string Website, string Notes, bool Active, ContactAddress? BillingAddress, ContactAddress? ShippingAddress);

public sealed record PreparedContact(ContactDetails Details, int[] SourceRows, IReadOnlyList<InvoiceIssue> Issues)
{
    public string DisplayName => Details.DisplayName;
}

public sealed record ContactConflict(string Entity, string DisplayName);

public interface IContactGateway
{
    Task<IReadOnlyList<ContactConflict>> FindConflictsAsync(string realmId, IReadOnlyList<string> displayNames, CancellationToken ct);
    Task<string> CreateContactAsync(string realmId, ContactEntity entity, ContactDetails details, CancellationToken ct);
}

public interface IContactPreviewStore
{
    Task<(Guid JobId, int PreviewVersion)> SaveContactPreviewAsync(string operatorId, string realmId, ContactEntity entity,
        string fileName, string fileSha256, IReadOnlyList<PreparedContact> contacts, CancellationToken ct);
}

public sealed record ContactPreviewResult(Guid JobId, int PreviewVersion, string Entity, string[] SheetNames, string[] Headers,
    string[] IgnoredHeaders, IReadOnlyList<PreparedContact> Contacts);

public sealed class PreviewContacts(ITabularReader reader, IContactPreviewStore store, IContactGateway gateway)
{
    private static readonly string[] AddressFields = ["Line1", "Line2", "Line3", "Line4", "City", "State", "PostalCode", "Country"];
    private static readonly string[] Common =
    [
        "DisplayName", "Company", "CompanyName", "Title", "FirstName", "MiddleName", "LastName", "Suffix",
        "PrintOnCheckName", "Email", "PrimaryEmail", "PhoneNumber", "MobileNumber", "FaxNumber", "OtherNumber", "WebSite", "Active"
    ];
    public static IReadOnlyList<string> NameFields { get; } = ["DisplayName", "Company", "CompanyName", "FirstName", "LastName"];
    private static readonly IReadOnlySet<string> CustomerFields = BuildSupportedFields(ContactEntity.Customer);
    private static readonly IReadOnlySet<string> VendorFields = BuildSupportedFields(ContactEntity.Vendor);
    private static readonly HashSet<string> UnsupportedSettings = new(StringComparer.OrdinalIgnoreCase)
    {
        "Currency", "SalesTerm", "DefaultTaxCode", "TaxExemptionReason", "ResaleNumber", "TaxIdentifier", "Vendor1099",
        "AcctNum", "BillRate", "BillWithParent", "CustomerType", "PaymentMethod", "PreferredDeliveryMethod",
        "ParentRef", "OpeningBalance", "Balance"
    };

    public static IReadOnlySet<string> SupportedFields(ContactEntity entity) => entity == ContactEntity.Customer ? CustomerFields : VendorFields;

    private static IReadOnlySet<string> BuildSupportedFields(ContactEntity entity)
    {
        var supported = new HashSet<string>(Common, StringComparer.OrdinalIgnoreCase);
        var billingPrefix = entity == ContactEntity.Customer ? "BillingAddress" : "Address";
        supported.UnionWith(AddressFields.Select(field => billingPrefix + field));
        if (entity == ContactEntity.Customer)
        {
            supported.Add("Notes");
            supported.UnionWith(AddressFields.Select(field => "ShippingAddress" + field));
        }
        return supported;
    }

    public async Task<ContactPreviewResult> ExecuteAsync(string operatorId, string realmId, ContactEntity entity,
        string fileName, Stream file, string? sheetName, bool ignoreUnsupportedFields, CancellationToken ct, string? scheduledMappingJson = null)
    {
        using var buffer = new MemoryStream();
        await file.CopyToAsync(buffer, ct);
        var hash = Convert.ToHexString(SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)));
        buffer.Position = 0;
        var document = reader.Read(buffer, fileName, sheetName, maxRows: ImportScheduleMapping.MaxListRows);
        if (scheduledMappingJson is not null) document = ImportScheduleMapping.Apply(entity.ToString(), document, scheduledMappingJson);
        if (!document.Headers.Intersect(NameFields, StringComparer.OrdinalIgnoreCase).Any())
            throw new InvalidDataException("Include DisplayName, a company name, or first and last name columns");
        if (document.Rows.Count == 0) throw new InvalidDataException("The file contains no contact rows");

        var billingPrefix = entity == ContactEntity.Customer ? "BillingAddress" : "Address";
        var supported = SupportedFields(entity);
        var ignored = document.Headers.Where(header => !supported.Contains(header)).ToArray();
        var parsed = document.Rows.Select(row => Parse(row, entity, billingPrefix, ignored, ignoreUnsupportedFields));

        // Keep one candidate per selectable name. Duplicate rows are blocked, never merged.
        var contacts = parsed.GroupBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase).Select(group =>
        {
            var first = group.First();
            var rows = group.SelectMany(x => x.SourceRows).ToArray();
            if (rows.Length == 1 || first.DisplayName.Length == 0)
                return first with { SourceRows = rows };
            return first with { SourceRows = rows, Issues = group.SelectMany(x => x.Issues)
                .Append(new InvoiceIssue("DUPLICATE_NAME_IN_FILE", "Display name occurs more than once in this file", rows)).ToArray() };
        }).ToList();

        var names = contacts.Where(x => !x.Issues.Any(issue => issue.Severity == IssueSeverity.Error))
            .Select(x => x.DisplayName).ToArray();
        if (names.Length > 0)
        {
            var matches = (await gateway.FindConflictsAsync(realmId, names, ct))
                .ToLookup(x => x.DisplayName, StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < contacts.Count; i++)
            {
                var contact = contacts[i];
                var types = matches[contact.DisplayName].Select(x => x.Entity).Distinct().ToArray();
                if (types.Length == 0) continue;
                contacts[i] = contact with { Issues = contact.Issues
                    .Append(new InvoiceIssue("DUPLICATE_NAME_IN_QBO",
                        $"This display name is already used by a QBO {string.Join(" or ", types)}", contact.SourceRows)).ToArray() };
            }
        }

        var saved = await store.SaveContactPreviewAsync(operatorId, realmId, entity, Path.GetFileName(fileName), hash, contacts, ct);
        return new(saved.JobId, saved.PreviewVersion, entity.ToString(), document.SheetNames, document.Headers, ignored, contacts);
    }

    private static PreparedContact Parse(SourceRow row, ContactEntity entity, string billingPrefix, string[] ignored,
        bool ignoreUnsupportedFields)
    {
        string Get(string field) => row.Get(field);
        var numbers = new[] { row.Number };
        var issues = new List<InvoiceIssue>();
        var company = Get("CompanyName");
        if (company.Length == 0) company = Get("Company");
        else if (Get("Company") is { Length: > 0 } alternate && !company.Equals(alternate, StringComparison.Ordinal))
            issues.Add(new("COMPANY_CONFLICT", "Company and CompanyName contain different values", numbers));
        var display = Get("DisplayName");
        if (display.Length == 0)
            display = company.Length > 0 ? company : string.Join(' ', new[] { Get("FirstName"), Get("MiddleName"), Get("LastName") }.Where(x => x.Length > 0));
        if (display.Length == 0) issues.Add(new("DISPLAY_NAME_REQUIRED", "Provide a display name, company name, or person name", numbers));
        foreach (var (field, value, limit) in new[]
        {
            ("DisplayName", display, 500), ("CompanyName", company, 100), ("Title", Get("Title"), 16),
            ("FirstName", Get("FirstName"), 100), ("MiddleName", Get("MiddleName"), 100), ("LastName", Get("LastName"), 100),
            ("Suffix", Get("Suffix"), 16), ("PrintOnCheckName", Get("PrintOnCheckName"), 100)
        })
        {
            if (value.Length > limit || value.Any(character => character == ':' || char.IsControl(character)))
                issues.Add(new("NAME_INVALID", $"{field} must fit within {limit} characters and cannot contain colons or control characters", numbers));
        }

        var email = Get("Email");
        var exportedEmail = Get("PrimaryEmail");
        if (email.Length == 0) email = exportedEmail;
        else if (exportedEmail.Length > 0 && !email.Equals(exportedEmail, StringComparison.OrdinalIgnoreCase))
            issues.Add(new("EMAIL_CONFLICT", "Email and PrimaryEmail contain different values", numbers));
        if (email.Length > 0 && (!MailAddress.TryCreate(email, out var address) || address.Address != email || !address.Host.Contains('.')))
            issues.Add(new("EMAIL_INVALID", "Email must be a single address with a complete domain", numbers));
        var website = Get("WebSite");
        if (website.Length > 0)
        {
            var candidate = website.Contains("://", StringComparison.Ordinal) ? website : "https://" + website;
            if (!Uri.TryCreate(candidate, UriKind.Absolute, out var url) ||
                (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps) ||
                !url.Host.Contains('.') || url.UserInfo.Length > 0)
                issues.Add(new("WEBSITE_INVALID", "WebSite must contain a domain and use HTTP or HTTPS", numbers));
            else website = url.AbsoluteUri;
        }
        var activeText = Get("Active");
        var active = true;
        if (activeText.Length > 0 && !bool.TryParse(activeText, out active))
            issues.Add(new("ACTIVE_INVALID", "Active must be true or false", numbers));
        foreach (var field in ignored.Where(field => Get(field).Length > 0))
        {
            var setting = UnsupportedSettings.Contains(field);
            issues.Add(new(setting ? "UNSUPPORTED_ACCOUNTING_FIELD" : "IGNORED_COLUMN",
                $"{entity} import does not map {field}", numbers,
                setting && !ignoreUnsupportedFields ? IssueSeverity.Error : IssueSeverity.Warning));
        }

        ContactAddress? Address(string prefix)
        {
            var values = AddressFields.Select(field => Get(prefix + field)).ToArray();
            return values.All(value => value.Length == 0) ? null : new(values[0], values[1], values[2], values[3],
                values[4], values[5], values[6], values[7]);
        }

        return new(new(display, company, Get("Title"), Get("FirstName"), Get("MiddleName"), Get("LastName"), Get("Suffix"),
            Get("PrintOnCheckName"), email, Get("PhoneNumber"), Get("MobileNumber"), Get("FaxNumber"), Get("OtherNumber"),
            website, entity == ContactEntity.Customer ? Get("Notes") : "", active, Address(billingPrefix),
            entity == ContactEntity.Customer ? Address("ShippingAddress") : null), numbers, issues);
    }
}
