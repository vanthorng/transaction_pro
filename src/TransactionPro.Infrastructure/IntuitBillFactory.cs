using Intuit.Ipp.Data;
using TransactionPro.Application;
using TransactionPro.Domain;

namespace TransactionPro.Infrastructure;

public static class IntuitBillFactory
{
    public static Bill Build(PreparedBill bill) => new()
    {
        DocNumber = bill.RefNumber,
        VendorRef = Ref(bill.VendorId),
        APAccountRef = Ref(bill.PayableAccountId),
        SalesTermRef = Ref(bill.TermId),
        TxnDate = bill.Date.ToDateTime(TimeOnly.MinValue),
        TxnDateSpecified = true,
        DueDate = bill.DueDate?.ToDateTime(TimeOnly.MinValue) ?? default,
        DueDateSpecified = bill.DueDate is not null,
        PrivateNote = bill.Memo.Length > 0 ? bill.Memo : null,
        GlobalTaxCalculation = bill.TaxMode switch
        {
            "TaxInclusive" => GlobalTaxCalculationEnum.TaxInclusive,
            "NotApplicable" => GlobalTaxCalculationEnum.NotApplicable,
            _ => GlobalTaxCalculationEnum.TaxExcluded
        },
        GlobalTaxCalculationSpecified = bill.Region == Region.NonUS,
        Line = bill.Lines.Select(BuildLine).ToArray()
    };

    private static ReferenceType? Ref(string? id) => string.IsNullOrEmpty(id) ? null : new ReferenceType { Value = id };

    private static Line BuildLine(PreparedBillLine source)
    {
        var line = new Line
        {
            Amount = source.Amount,
            AmountSpecified = true,
            Description = source.Description,
            DetailTypeSpecified = true
        };
        if (source.IsItem)
        {
            var detail = new ItemBasedExpenseLineDetail
            {
                ItemRef = Ref(source.ReferenceId),
                TaxCodeRef = Ref(source.TaxCodeId)
            };
            if (source.Quantity is decimal qty && source.UnitPrice is decimal price)
            {
                detail.Qty = qty;
                detail.QtySpecified = true;
                detail.AnyIntuitObject = price;
                detail.ItemElementName = ItemChoiceType.UnitPrice;
            }
            line.DetailType = LineDetailTypeEnum.ItemBasedExpenseLineDetail;
            line.AnyIntuitObject = detail;
        }
        else
        {
            line.DetailType = LineDetailTypeEnum.AccountBasedExpenseLineDetail;
            line.AnyIntuitObject = new AccountBasedExpenseLineDetail
            {
                AccountRef = Ref(source.ReferenceId),
                TaxCodeRef = Ref(source.TaxCodeId)
            };
        }
        return line;
    }
}
