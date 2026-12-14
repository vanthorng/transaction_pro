using Intuit.Ipp.Data;
using TransactionPro.Application;

namespace TransactionPro.Infrastructure;

public static class IntuitSalesDocumentFactory
{
    public static SalesTransaction Build(SalesDocumentEntity entity, PreparedSalesDocument document)
    {
        SalesTransaction transaction = entity switch
        {
            SalesDocumentEntity.SalesReceipt => new SalesReceipt
            {
                DepositToAccountRef = document.DepositAccountId is { } account ? new ReferenceType { Value = account } : null
            },
            SalesDocumentEntity.CreditMemo => new CreditMemo(),
            SalesDocumentEntity.Estimate => new Estimate
            {
                ExpirationDate = document.ExpirationDate?.ToDateTime(TimeOnly.MinValue) ?? default,
                ExpirationDateSpecified = document.ExpirationDate.HasValue
            },
            _ => throw new ArgumentOutOfRangeException(nameof(entity))
        };
        transaction.PrivateNote = string.IsNullOrWhiteSpace(document.PrivateNote) ? null : document.PrivateNote;
        return IntuitInvoiceFactory.Populate(transaction, document.SalesLines());
    }
}
