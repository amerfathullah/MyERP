using System;
using System.Collections.Generic;
using System.Linq;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Sales.Entities;

/// <summary>
/// Coupon Code — promotional or gift card codes linked to Pricing Rules.
/// Promotional: auto-generated from first 8 non-digit uppercase chars of name.
/// Gift Card: random 10-char hex hash, forced maximum_use=1, customer required.
/// Maps to ERPNext accounts/doctype/coupon_code.
/// Per gotcha #165: auto-generation algorithm described in pricing-discounts instructions.
/// </summary>
public class CouponCode : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }
    public Guid? CompanyId { get; set; }

    /// <summary>The coupon code string (unique per tenant).</summary>
    public string Code { get; private set; } = null!;

    /// <summary>Display name.</summary>
    public string CouponName { get; set; } = null!;

    /// <summary>Promotional or Gift Card.</summary>
    public CouponType CouponType { get; set; } = CouponType.Promotional;

    /// <summary>Linked pricing rule that provides the discount.</summary>
    public Guid PricingRuleId { get; set; }

    /// <summary>Maximum number of times this coupon can be used. 0 = unlimited.</summary>
    public int MaximumUse { get; set; }

    /// <summary>Number of times this coupon has been used.</summary>
    public int Used { get; private set; }

    /// <summary>Valid from date.</summary>
    public DateTime? ValidFrom { get; set; }

    /// <summary>Valid until date.</summary>
    public DateTime? ValidUpto { get; set; }

    /// <summary>Required for Gift Card coupons.</summary>
    public Guid? CustomerId { get; set; }

    /// <summary>Maximum uses per customer (0 = no per-customer limit).</summary>
    public int MaximumUsePerCustomer { get; set; }

    public bool IsEnabled { get; set; } = true;

    public string? Description { get; set; }

    protected CouponCode() { }

    public CouponCode(
        Guid id,
        string code,
        string couponName,
        CouponType couponType,
        Guid pricingRuleId,
        Guid? tenantId = null) : base(id)
    {
        Code = Check.NotNullOrWhiteSpace(code, nameof(code), 50);
        CouponName = Check.NotNullOrWhiteSpace(couponName, nameof(couponName), 200);
        CouponType = couponType;
        PricingRuleId = Check.NotDefaultOrNull<Guid>(pricingRuleId, nameof(pricingRuleId));
        TenantId = tenantId;

        // Gift cards always max_use=1 and require customer
        if (couponType == CouponType.GiftCard)
        {
            MaximumUse = 1;
        }
    }

    /// <summary>Generate promotional code prefix from name: first 8 non-digit, non-whitespace uppercase chars (ERPNext commit 8fa3f79311).</summary>
    public static string GeneratePromotionalCode(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return string.Empty;

        var chars = new System.Text.StringBuilder();
        foreach (var c in name.ToUpperInvariant())
        {
            if (!char.IsDigit(c) && !char.IsWhiteSpace(c) && chars.Length < 8)
                chars.Append(c);
        }
        return chars.ToString();
    }

    /// <summary>Generate gift card code: random 10-char hex hash.</summary>
    public static string GenerateGiftCardCode()
    {
        return Guid.NewGuid().ToString("N")[..10].ToUpper();
    }

    /// <summary>Record a use of this coupon. Validates against maximum usage.</summary>
    public void RecordUse()
    {
        if (MaximumUse > 0 && Used >= MaximumUse)
            throw new BusinessException("MyERP:03017")
                .WithData("couponCode", Code)
                .WithData("maxUse", MaximumUse);

        Used++;
    }

    /// <summary>Reverse a coupon use (e.g., when invoice is cancelled).</summary>
    public void ReverseUse()
    {
        Used = Math.Max(0, Used - 1);
    }

    /// <summary>Check if coupon is currently valid.</summary>
    public bool IsValid(DateTime asOfDate, Guid? customerId = null)
    {
        if (!IsEnabled) return false;
        var day = asOfDate.Date;
        if (ValidFrom.HasValue && day < ValidFrom.Value.Date) return false;
        if (ValidUpto.HasValue && day > ValidUpto.Value.Date) return false;
        if (MaximumUse > 0 && Used >= MaximumUse) return false;
        if (CouponType == CouponType.GiftCard && customerId != CustomerId) return false;
        return true;
    }

    /// <summary>Check if coupon is valid including per-customer usage cap.</summary>
    public bool IsValidForCustomer(DateTime asOfDate, Guid? customerId, int customerUsedCount)
    {
        if (!IsValid(asOfDate, customerId)) return false;
        if (MaximumUsePerCustomer > 0 && customerId.HasValue && customerUsedCount >= MaximumUsePerCustomer)
            return false;
        return true;
    }

    public void UpdateDetails(
        string couponName,
        Guid pricingRuleId,
        int maximumUse,
        int maximumUsePerCustomer,
        DateTime? validFrom,
        DateTime? validUpto,
        Guid? customerId,
        string? description)
    {
        CouponName = Check.NotNullOrWhiteSpace(couponName, nameof(couponName), 200);
        PricingRuleId = Check.NotDefaultOrNull<Guid>(pricingRuleId, nameof(pricingRuleId));

        if (validFrom.HasValue && validUpto.HasValue && validUpto.Value < validFrom.Value)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidDateRange);

        if (maximumUse < 0 || maximumUsePerCustomer < 0)
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", "MaximumUse/MaximumUsePerCustomer");

        if (CouponType == CouponType.GiftCard && !customerId.HasValue)
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Please select the customer for Gift Card coupon.");

        var effectiveMaxUse = CouponType == CouponType.GiftCard ? 1 : maximumUse;
        if (effectiveMaxUse > 0 && effectiveMaxUse < Used)
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Maximum Use ({effectiveMaxUse}) cannot be less than current Used count ({Used}).");

        MaximumUse = effectiveMaxUse;
        MaximumUsePerCustomer = maximumUsePerCustomer;
        ValidFrom = validFrom;
        ValidUpto = validUpto;
        CustomerId = customerId;
        Description = description;
    }

    public void EnsureCanDelete()
    {
        if (Used > 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Cannot delete Coupon Code '{Code}' because it has been used {Used} time(s). Disable it instead.");
        }
    }

    /// <summary>
    /// Computes discounted unit prices for transaction rows given a coupon's linked Pricing Rule.
    /// Supports DiscountPercentage, flat DiscountAmount (prorated across matching rows), and fixed Rate.
    /// </summary>
    public static decimal[] CalculateDiscountedUnitPrices(
        PricingRule rule,
        IReadOnlyList<(Guid ItemId, decimal Qty, decimal UnitPrice)> rows)
    {
        var result = rows.Select(r => r.UnitPrice).ToArray();
        if (rule == null || rows.Count == 0 || rule.IsDisabled)
            return result;

        var matchingIndices = new List<int>();
        for (int i = 0; i < rows.Count; i++)
        {
            var matches = rule.ApplyOn switch
            {
                PricingRuleApplyOn.TransactionTotal => true,
                PricingRuleApplyOn.ItemCode => rule.ApplyOnId.HasValue && rows[i].ItemId == rule.ApplyOnId.Value,
                _ => true,
            };
            if (matches && rows[i].Qty > 0m && rows[i].UnitPrice > 0m)
                matchingIndices.Add(i);
        }

        if (matchingIndices.Count == 0)
            return result;

        var matchingSubtotal = matchingIndices.Sum(i => rows[i].Qty * rows[i].UnitPrice);
        if (rule.MinAmount > 0m && matchingSubtotal < rule.MinAmount)
            return result;
        if (rule.MaxAmount > 0m && matchingSubtotal > rule.MaxAmount)
            return result;

        if (rule.RuleType == PricingRuleType.Rate && rule.Rate > 0m)
        {
            foreach (var idx in matchingIndices)
                result[idx] = rule.Rate;
            return result;
        }

        if (rule.RuleType == PricingRuleType.Discount)
        {
            if (rule.DiscountPercentage > 0m)
            {
                var pct = Math.Min(100m, rule.DiscountPercentage);
                foreach (var idx in matchingIndices)
                {
                    result[idx] = Math.Max(0m, Math.Round(rows[idx].UnitPrice * (1m - pct / 100m), 2, MidpointRounding.AwayFromZero));
                }
            }
            else if (rule.DiscountAmount > 0m && matchingSubtotal > 0m)
            {
                var totalDiscount = Math.Min(matchingSubtotal, rule.DiscountAmount);
                foreach (var idx in matchingIndices)
                {
                    var lineTotal = rows[idx].Qty * rows[idx].UnitPrice;
                    var lineShare = totalDiscount * (lineTotal / matchingSubtotal);
                    var perUnitDiscount = lineShare / rows[idx].Qty;
                    result[idx] = Math.Max(0m, Math.Round(rows[idx].UnitPrice - perUnitDiscount, 2, MidpointRounding.AwayFromZero));
                }
            }
        }

        return result;
    }
}
