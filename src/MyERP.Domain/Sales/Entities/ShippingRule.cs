using System;
using System.Collections.Generic;
using System.Linq;
using Volo.Abp;
using Volo.Abp.Domain.Entities;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Sales.Entities;

/// <summary>
/// Shipping Rule — calculates freight/shipping charges for transactions.
/// Supports fixed rate, net-total-based tiers, and weight-based tiers.
/// Applied as an "Actual" tax row on the transaction.
/// 
/// Per ERPNext:
/// - Selling rules can only be applied to selling docs, buying to buying docs
/// - Country-based filtering restricts rules to specific shipping destinations
/// - Currency conversion applies when doc currency != company currency
/// - Replaces existing shipping row if same account+cost center already exists
/// 
/// Source: erpnext/accounts/doctype/shipping_rule/shipping_rule.py
/// </summary>
public class ShippingRule : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }
    public Guid? CompanyId { get; set; }

    /// <summary>Display name for the rule.</summary>
    public string Label { get; set; } = null!;

    /// <summary>Whether this is a selling or buying shipping rule.</summary>
    public ShippingRuleType RuleType { get; set; }

    /// <summary>How the shipping amount is determined.</summary>
    public ShippingCalculationMode CalculationMode { get; set; }

    /// <summary>Fixed shipping amount (used when CalculationMode = Fixed).</summary>
    public decimal FixedAmount { get; set; }

    /// <summary>GL account to post shipping charges to.</summary>
    public Guid AccountId { get; set; }

    /// <summary>
    /// Cost center for the shipping charge. When null, falls back to company default cost center.
    /// Per ERPNext PR #57355: cost center is optional with company default fallback.
    /// </summary>
    public Guid? CostCenterId { get; set; }

    /// <summary>
    /// Project to assign to the shipping tax row.
    /// Per ERPNext PR #57355: project is passed through to the applied tax row.
    /// </summary>
    public Guid? ProjectId { get; set; }

    /// <summary>Whether this rule is active.</summary>
    public bool IsEnabled { get; set; } = true;

    /// <summary>Conditions (amount/weight tiers) for range-based calculation.</summary>
    public ICollection<ShippingRuleCondition> Conditions { get; private set; }
        = new List<ShippingRuleCondition>();

    /// <summary>Country restrictions. If empty, rule applies globally.</summary>
    public ICollection<ShippingRuleCountry> Countries { get; private set; }
        = new List<ShippingRuleCountry>();

    protected ShippingRule() { }

    public ShippingRule(
        Guid id,
        string label,
        ShippingRuleType ruleType,
        ShippingCalculationMode calculationMode,
        Guid accountId,
        Guid? companyId = null,
        Guid? tenantId = null) : base(id)
    {
        Label = Check.NotNullOrWhiteSpace(label, nameof(label));
        RuleType = ruleType;
        CalculationMode = calculationMode;
        AccountId = accountId;
        CompanyId = companyId;
        TenantId = tenantId;
    }

    /// <summary>
    /// Add a range-based condition (for NetTotal or NetWeight modes).
    /// </summary>
    public void AddCondition(decimal fromValue, decimal toValue, decimal shippingAmount)
    {
        Conditions.Add(new ShippingRuleCondition(
            Guid.NewGuid(), Id, fromValue, toValue, shippingAmount, Conditions.Count));
    }

    /// <summary>
    /// Add a country restriction.
    /// </summary>
    public void AddCountry(string countryCode)
    {
        Countries.Add(new ShippingRuleCountry(Guid.NewGuid(), Id, countryCode));
    }

    /// <summary>
    /// Validates that the shipping account belongs to the shipping rule's company.
    /// Per ERPNext PR #59142 / commit 340feb94a1.
    /// </summary>
    public void ValidateAccountCompany(Accounting.Entities.Account account)
    {
        Check.NotNull(account, nameof(account));
        if (CompanyId.HasValue && account.CompanyId != CompanyId.Value)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ShippingRuleAccountCompanyMismatch)
                .WithData("account", account.AccountName)
                .WithData("company", CompanyId.Value);
        }
    }

    /// <summary>
    /// Validate rule configuration.
    /// </summary>
    public void Validate()
    {
        if (CalculationMode == ShippingCalculationMode.Fixed)
        {
            // Fixed mode clears conditions (they're irrelevant per ERPNext PR #54415)
            if (Conditions.Any())
            {
                Conditions.Clear();
            }
            return;
        }

        if (!Conditions.Any())
        {
            throw new BusinessException("MyERP:03004")
                .WithData("rule", Label);
        }

        // Only ONE condition can have to_value = 0 (catch-all "and above")
        var blankToValues = Conditions.Count(c => c.ToValue == 0);
        if (blankToValues > 1)
        {
            throw new BusinessException("MyERP:03005")
                .WithData("rule", Label);
        }

        // Check for overlapping ranges
        var rangedConditions = Conditions
            .Where(c => c.ToValue > 0)
            .OrderBy(c => c.FromValue)
            .ToList();

        for (int i = 0; i < rangedConditions.Count - 1; i++)
        {
            if (rangedConditions[i].ToValue > rangedConditions[i + 1].FromValue)
            {
                throw new BusinessException("MyERP:03006")
                    .WithData("rule", Label)
                    .WithData("range1To", rangedConditions[i].ToValue)
                    .WithData("range2From", rangedConditions[i + 1].FromValue);
            }
        }
    }

    /// <summary>
    /// Calculate the shipping amount for a given value (net total or weight).
    /// </summary>
    public decimal Calculate(decimal value)
    {
        if (CalculationMode == ShippingCalculationMode.Fixed)
            return FixedAmount;

        // Find matching condition (ordered by FromValue ASC, first match wins)
        var orderedConditions = Conditions.OrderBy(c => c.FromValue).ToList();

        foreach (var condition in orderedConditions)
        {
            if (condition.ToValue == 0 || condition.ToValue == 0m)
            {
                // Catch-all: matches anything >= FromValue
                if (value >= condition.FromValue)
                    return condition.ShippingAmount;
            }
            else if (value >= condition.FromValue && value <= condition.ToValue)
            {
                return condition.ShippingAmount;
            }
        }

        // No condition matched
        throw new BusinessException("MyERP:03007")
            .WithData("rule", Label)
            .WithData("value", value);
    }

    /// <summary>
    /// Check if this rule applies to a given shipping country.
    /// Returns true if: no country restrictions, OR country matches.
    /// </summary>
    public bool AppliesToCountry(string? countryCode)
    {
        if (!Countries.Any()) return true; // No restrictions = global
        if (string.IsNullOrEmpty(countryCode)) return true;
        return Countries.Any(c =>
            string.Equals(c.CountryCode, countryCode, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Applies or updates this shipping rule's charge row on a transaction tax table per ERPNext PR #69629
    /// (commit <c>536d5f1a8c</c>, <c>shipping_rule.py</c>):
    /// - Keeps shipping charges separate from template charges via <see cref="ShippingTaxRowState.SetByShippingRule"/>.
    /// - Updates the last existing shipping-rule row in place (updating account, description, and cost center
    ///   when switching shipping rules) or appends a new row after the existing taxes.
    /// </summary>
    public ShippingTaxRowState UpsertShippingChargeRow(
        IList<ShippingTaxRowState> taxRows,
        decimal shippingAmount)
    {
        Check.NotNull(taxRows, nameof(taxRows));

        var existing = taxRows.LastOrDefault(r => r.SetByShippingRule);
        if (existing != null)
        {
            existing.AccountId = AccountId;
            existing.Description = Label;
            if (CostCenterId.HasValue)
            {
                existing.CostCenterId = CostCenterId;
            }
            existing.TaxAmount = shippingAmount;
            return existing;
        }

        var nextRowIdx = taxRows.Count > 0 ? taxRows.Max(r => r.RowIndex) + 1 : 1;
        var created = new ShippingTaxRowState
        {
            RowIndex = nextRowIdx,
            ChargeType = "Actual",
            AccountId = AccountId,
            CostCenterId = CostCenterId,
            Description = Label,
            TaxAmount = shippingAmount,
            AddDeductTax = RuleType == ShippingRuleType.Buying ? "Add" : null,
            SetByShippingRule = true,
        };
        taxRows.Add(created);
        return created;
    }

    /// <summary>
    /// Validates that no subsequent tax row charges tax on a shipping-rule row per ERPNext PR #69629
    /// (<c>validate_untaxed_shipping_charge</c>).
    /// </summary>
    public static void ValidateUntaxedShippingCharge(IReadOnlyList<ShippingTaxRowState>? taxRows)
    {
        if (taxRows == null || taxRows.Count == 0)
            return;

        var ordered = taxRows.OrderBy(r => r.RowIndex).ToList();
        for (var i = 0; i < ordered.Count; i++)
        {
            var shippingRow = ordered[i];
            if (!shippingRow.SetByShippingRule)
                continue;

            for (var j = i + 1; j < ordered.Count; j++)
            {
                var tax = ordered[j];
                if (IsChargedOnRow(tax, shippingRow.RowIndex))
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("taxRow", tax.RowIndex)
                        .WithData("shippingRow", shippingRow.RowIndex)
                        .WithData("detail",
                            $"Row #{tax.RowIndex}: tax cannot be charged on the shipping charge in row #{shippingRow.RowIndex}. Select the Taxes and Charges Template again to add the shipping charge after the taxes, or add shipping as a service item to charge tax on it.");
                }
            }
        }
    }

    /// <summary>
    /// Removes all <c>SetByShippingRule</c> rows from the tax table and shifts down <c>ReferenceRowIndex</c>
    /// on later cascading rows per ERPNext PR #69629 (<c>remove_shipping_charges</c> &amp; <c>shifts_with_removed_row</c>),
    /// leaving template charges untouched.
    /// </summary>
    public static bool RemoveShippingChargeRows(IList<ShippingTaxRowState>? taxRows)
    {
        if (taxRows == null || taxRows.Count == 0)
            return false;

        var shippingRows = taxRows.Where(r => r.SetByShippingRule).ToList();
        if (shippingRows.Count == 0)
            return false;

        foreach (var row in shippingRows)
        {
            var position = taxRows.IndexOf(row) + 1;
            if (position <= 0)
                continue;

            taxRows.Remove(row);
            foreach (var tax in taxRows)
            {
                if (ShiftsWithRemovedRow(tax, position) && tax.ReferenceRowIndex.HasValue)
                {
                    tax.ReferenceRowIndex = tax.ReferenceRowIndex.Value - 1;
                }
            }
        }

        for (var idx = 0; idx < taxRows.Count; idx++)
        {
            taxRows[idx].RowIndex = idx + 1;
        }

        return true;
    }

    private static bool IsChargedOnRow(ShippingTaxRowState tax, int shippingRowIndex)
    {
        if (!tax.ReferenceRowIndex.HasValue)
            return false;

        if (string.Equals(tax.ChargeType, "On Previous Row Total", StringComparison.OrdinalIgnoreCase))
            return tax.ReferenceRowIndex.Value >= shippingRowIndex;

        return string.Equals(tax.ChargeType, "On Previous Row Amount", StringComparison.OrdinalIgnoreCase)
            && tax.ReferenceRowIndex.Value == shippingRowIndex;
    }

    private static bool ShiftsWithRemovedRow(ShippingTaxRowState tax, int removedPosition)
    {
        if (!tax.ReferenceRowIndex.HasValue)
            return false;

        if (string.Equals(tax.ChargeType, "On Previous Row Total", StringComparison.OrdinalIgnoreCase))
            return tax.ReferenceRowIndex.Value >= removedPosition;

        return string.Equals(tax.ChargeType, "On Previous Row Amount", StringComparison.OrdinalIgnoreCase)
            && tax.ReferenceRowIndex.Value > removedPosition;
    }

    /// <summary>
    /// Computes the Net Total used to select a <c>Net Total</c>-based shipping band before applying
    /// a <c>Grand Total</c> discount (which itself depends on the shipping charge) per ERPNext PR #63799
    /// (<c>shipping_rule.py: get_net_total</c>). Non-Grand-Total discounts and cash/non-trade discounts
    /// return <paramref name="baseNetTotal"/> unchanged; otherwise sums each non-alternative item's
    /// pre-discount base net amount rounded per item to avoid drift.
    /// </summary>
    public static decimal GetNetTotalForShippingRule(
        string? applyDiscountOn,
        decimal discountAmount,
        bool isCashOrNonTradeDiscount,
        decimal baseNetTotal,
        decimal conversionRate,
        IEnumerable<(decimal NetAmount, decimal DistributedDiscountAmount, bool IsAlternative)>? items,
        int itemPrecision = 2,
        int totalPrecision = 2)
    {
        if (!string.Equals(applyDiscountOn?.Trim(), "Grand Total", StringComparison.OrdinalIgnoreCase)
            || discountAmount == 0m
            || isCashOrNonTradeDiscount
            || items == null)
        {
            return baseNetTotal;
        }

        var rate = conversionRate > 0m ? conversionRate : 1m;
        decimal sum = 0m;
        foreach (var item in items)
        {
            if (item.IsAlternative)
                continue;

            sum += Math.Round((item.NetAmount + item.DistributedDiscountAmount) * rate, itemPrecision, MidpointRounding.AwayFromZero);
        }

        return Math.Round(sum, totalPrecision, MidpointRounding.AwayFromZero);
    }
}

/// <summary>Mutable tax row state used for Shipping Rule placement and row-index shifting (ERPNext PR #69629).</summary>
public class ShippingTaxRowState
{
    public int RowIndex { get; set; }
    public string ChargeType { get; set; } = "Actual";
    public Guid? AccountId { get; set; }
    public Guid? CostCenterId { get; set; }
    public string Description { get; set; } = string.Empty;
    public int? ReferenceRowIndex { get; set; }
    public decimal TaxAmount { get; set; }
    public string? AddDeductTax { get; set; }
    public bool SetByShippingRule { get; set; }
}

/// <summary>
/// A condition/tier within a shipping rule (from_value → to_value → amount).
/// </summary>
public class ShippingRuleCondition : Entity<Guid>
{
    public Guid ShippingRuleId { get; set; }
    public decimal FromValue { get; set; }

    /// <summary>To value. 0 = catch-all ("and above").</summary>
    public decimal ToValue { get; set; }

    public decimal ShippingAmount { get; set; }
    public int SortOrder { get; set; }

    protected ShippingRuleCondition() { }

    public ShippingRuleCondition(Guid id, Guid ruleId, decimal fromValue, decimal toValue,
        decimal shippingAmount, int sortOrder) : base(id)
    {
        ShippingRuleId = ruleId;
        FromValue = fromValue;
        ToValue = toValue;
        ShippingAmount = shippingAmount;
        SortOrder = sortOrder;
    }
}

/// <summary>
/// Country restriction for a shipping rule.
/// </summary>
public class ShippingRuleCountry : Entity<Guid>
{
    public Guid ShippingRuleId { get; set; }
    public string CountryCode { get; set; } = null!;

    protected ShippingRuleCountry() { }

    public ShippingRuleCountry(Guid id, Guid ruleId, string countryCode) : base(id)
    {
        ShippingRuleId = ruleId;
        CountryCode = countryCode;
    }
}
