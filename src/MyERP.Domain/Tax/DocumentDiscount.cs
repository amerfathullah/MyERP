using System;
using Volo.Abp;

namespace MyERP.Tax;

/// <summary>
/// Document-level additional discount. ERPNext (taxes_and_totals.py: apply_discount_amount) spreads
/// the discount over the item net amounts and recalculates tax on what is left, so net and tax both
/// shrink and always add up to the discounted grand total. The ledger relies on that: income,
/// tax and party legs are posted from those three totals.
/// </summary>
public static class DocumentDiscount
{
    public const int MaxApplyOnLength = 20;
    public const string OnGrandTotal = "GrandTotal";
    public const string OnNetTotal = "NetTotal";

    /// <summary>Accepts both the DTO form ("NetTotal") and the ERPNext label ("Net Total").</summary>
    public static bool IsOnNetTotal(string? applyOn)
        => string.Equals(applyOn?.Replace(" ", ""), OnNetTotal, StringComparison.OrdinalIgnoreCase);

    public static string Normalize(string? applyOn) => IsOnNetTotal(applyOn) ? OnNetTotal : OnGrandTotal;

    /// <summary>The amount a discount percentage refers to.</summary>
    public static decimal BaseAmount(decimal net, decimal tax, string? applyOn)
        => IsOnNetTotal(applyOn) ? net : net + tax;

    /// <summary>
    /// Completes a discount entered as either a percentage or an amount. An explicit amount wins, so
    /// a percentage rounded for display never changes what the user typed.
    /// </summary>
    public static (decimal Percentage, decimal Amount) Resolve(decimal percentage, decimal amount, decimal baseAmount)
    {
        if (amount < 0m)
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive).WithData("field", "DiscountAmount");
        if (percentage is < 0m or > 100m)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidDiscountPercentage);

        if (amount == 0m)
            return (percentage, Math.Round(baseAmount * percentage / 100m, 2, MidpointRounding.AwayFromZero));

        EnsureWithinBase(amount, baseAmount);
        return (percentage != 0m ? percentage : Math.Round(amount / baseAmount * 100m, 4), amount);
    }

    public static void EnsureWithinBase(decimal discount, decimal baseAmount)
    {
        if (Math.Abs(discount) <= Math.Abs(baseAmount)) return;

        throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
            .WithData("detail", $"Additional Discount Amount ({discount:N2}) cannot exceed the total before discount ({baseAmount:N2}).");
    }

    /// <summary>
    /// Net and tax after the discount. A return carries negative totals and a negative discount.
    /// A discount whose sign does not match the totals is ignored, and one larger than the totals
    /// takes them to zero: both occur while rows are still being added to a document.
    /// </summary>
    public static (decimal Net, decimal Tax) Apply(decimal net, decimal tax, decimal discount, string? applyOn)
    {
        var baseAmount = BaseAmount(net, tax, applyOn);
        if (discount == 0m || baseAmount == 0m || Math.Sign(discount) != Math.Sign(baseAmount))
            return (net, tax);

        var keep = 1m - Math.Min(1m, discount / baseAmount);
        var grand = Math.Round((net + tax) * keep, 2, MidpointRounding.AwayFromZero);
        var discountedTax = Math.Round(tax * keep, 2, MidpointRounding.AwayFromZero);
        return (grand - discountedTax, discountedTax);
    }
}
