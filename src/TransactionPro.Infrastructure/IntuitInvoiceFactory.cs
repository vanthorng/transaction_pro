using Intuit.Ipp.Data;
using TransactionPro.Application;
using TransactionPro.Domain;

namespace TransactionPro.Infrastructure;

public static class IntuitInvoiceFactory
{
    public static Invoice Build(PreparedInvoice prepared)
    {
        return new Invoice
        {
            DocNumber = prepared.RefNumber,
            CustomerRef = new ReferenceType { Value = prepared.CustomerId },
            TxnDate = prepared.Date.ToDateTime(TimeOnly.MinValue),
            TxnDateSpecified = true,
            GlobalTaxCalculation = prepared.AmountsInclTax switch
            {
                "TaxInclusive" => GlobalTaxCalculationEnum.TaxInclusive,
                "TaxExcluded" => GlobalTaxCalculationEnum.TaxExcluded,
                _ => GlobalTaxCalculationEnum.NotApplicable
            },
            GlobalTaxCalculationSpecified = prepared.Region == Region.NonUS,
            Line = prepared.Lines.Select(ToLine).ToArray()
        };
    }

    private static Line ToLine(PreparedLine line)
    {
        var detail = new SalesItemLineDetail
        {
            ItemRef = new ReferenceType { Value = line.ItemId },
            Qty = line.Quantity,
            QtySpecified = line.Quantity > 0,
            TaxCodeRef = string.IsNullOrWhiteSpace(line.TaxCode) ? null : new ReferenceType { Value = line.TaxCode }
        };
        if (line.Quantity > 0)
        {
            detail.AnyIntuitObject = line.Rate;
            detail.ItemElementName = ItemChoiceType.UnitPrice;
        }
        return new Line
        {
            Amount = line.Amount, AmountSpecified = true,
            Description = line.Description,
            DetailType = LineDetailTypeEnum.SalesItemLineDetail, DetailTypeSpecified = true,
            AnyIntuitObject = detail
        };
    }
}


