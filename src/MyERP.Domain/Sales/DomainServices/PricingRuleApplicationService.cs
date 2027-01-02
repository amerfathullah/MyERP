using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Sales.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Sales.DomainServices;

/// <summary>
/// Applies pricing rules to transaction items during document creation.
/// Priority-based: higher priority wins, same priority = ambiguity error.
/// Supports discount percentage, discount amount, fixed rate, and free items.
/// </summary>
public class PricingRuleApplicationService : DomainService
{
    private readonly IRepository<PricingRule, Guid> _pricingRuleRepository;
    private readonly DiscountCeilingValidationService _discountCeilingValidationService;

    public PricingRuleApplicationService(
        IRepository<PricingRule, Guid> pricingRuleRepository,
        DiscountCeilingValidationService discountCeilingValidationService)
    {
        _pricingRuleRepository = pricingRuleRepository;
        _discountCeilingValidationService = discountCeilingValidationService;
    }

    /// <summary>
    /// Applies matching pricing rules to a list of transaction items.
    /// Modifies item rates/discounts in-place based on matched rules.
    /// Returns list of applied rule results for audit/display.
    /// </summary>
    public async Task<List<AppliedPricingRule>> ApplyToItemsAsync(
        List<PricingRuleContext> items,
        DateTime transactionDate,
        string applicableFor = "Selling",
        Guid? partyId = null,
        Guid? companyId = null)
    {
        var queryable = await _pricingRuleRepository.GetQueryableAsync();
        var rulesQuery = queryable.Where(r => !r.IsDisabled);

        // Filter by company if specified
        if (companyId.HasValue)
            rulesQuery = rulesQuery.Where(r => !r.CompanyId.HasValue || r.CompanyId == companyId);

        // Filter by party if specified
        if (partyId.HasValue)
            rulesQuery = rulesQuery.Where(r => !r.PartyId.HasValue || r.PartyId == partyId);

        var allRules = rulesQuery.ToList();
        if (!allRules.Any()) return new List<AppliedPricingRule>();

        // Per ERPNext pricing_rule.py (coupon_code_based): rules linked to a CouponCode must NOT
        // auto-apply during regular pricing rule evaluation — they only fire when the coupon is redeemed.
        var couponRepo = LazyServiceProvider?.LazyGetService<IRepository<CouponCode, Guid>>();
        if (couponRepo != null)
        {
            var couponQuery = await couponRepo.GetQueryableAsync();
            if (couponQuery != null)
            {
                var couponRuleIds = couponQuery.Select(c => c.PricingRuleId).Distinct().ToHashSet();
                if (couponRuleIds.Count > 0)
                {
                    allRules = allRules.Where(r => !couponRuleIds.Contains(r.Id)).ToList();
                    if (!allRules.Any()) return new List<AppliedPricingRule>();
                }
            }
        }

        var applied = new List<AppliedPricingRule>();

        foreach (var item in items)
        {
            // Per ERPNext PR #59406 (set correct transaction type on args copy while evaluating item-wise pricing rule):
            // Resolve transaction type per item row (item override > item doctype > document applicableFor)
            var itemApplicableFor = ResolveTransactionType(item.TransactionType, item.Doctype, applicableFor);

            var matching = allRules
                .Where(r => string.Equals(r.ApplicableFor, itemApplicableFor, StringComparison.OrdinalIgnoreCase)
                         && r.Matches(item.ItemId, item.ItemGroupId, item.Qty, item.Amount, transactionDate,
                             item.Campaign, item.UtmCampaign, item.ConversionFactor, item.SameTransactionUom))
                .OrderByDescending(r => r.Priority)
                .ToList();

            if (!matching.Any()) continue;

            // Ambiguity detection at highest priority
            var topPriority = matching[0].Priority;
            var topRules = matching.Where(r => r.Priority == topPriority).ToList();
            if (topRules.Count > 1)
            {
                throw new BusinessException("MyERP:11001")
                    .WithData("detail", $"Multiple pricing rules at priority {topPriority} match for item '{item.ItemName}'. Resolve ambiguity.");
            }

            var rule = topRules[0];
            var result = ApplyRule(rule, item);
            if (result != null)
                applied.Add(result);
        }

        // Per DiscountCeilingValidationService (Item.MaxDiscount, Gotcha #3222): a Pricing Rule is
        // configured independently of any specific item's discount ceiling, so it can easily exceed
        // one without the rule author noticing — validate every rule-computed percentage discount
        // against its item's ceiling before returning, so a misconfigured rule blocks the whole
        // document rather than silently overselling. Rate/DiscountAmount/FreeItem rule types are
        // exempt — MaxDiscount is defined as a percentage ceiling only, same as ERPNext. Selling-only:
        // MaxDiscount caps what a customer can be discounted, it isn't a ceiling on a bigger discount
        // a supplier grants us on the buying side.
        var percentageDiscounts = items
            .Where(i => i.DiscountPercentage > 0 && ResolveTransactionType(i.TransactionType, i.Doctype, applicableFor) == "Selling")
            .Select(i => (i.ItemId, i.DiscountPercentage));
        await _discountCeilingValidationService.ValidateDiscountsAsync(percentageDiscounts);

        return applied;
    }

    /// <summary>
    /// Sets and resolves correct transaction type (Selling vs Buying) for pricing rule evaluation context (ERPNext PR #59406).
    /// </summary>
    public static string ResolveTransactionType(string? transactionType, string? doctype, string fallback = "Selling")
    {
        if (!string.IsNullOrWhiteSpace(transactionType))
        {
            if (string.Equals(transactionType, "selling", StringComparison.OrdinalIgnoreCase)) return "Selling";
            if (string.Equals(transactionType, "buying", StringComparison.OrdinalIgnoreCase)) return "Buying";
        }

        if (!string.IsNullOrWhiteSpace(doctype))
        {
            switch (doctype.Trim().ToLowerInvariant())
            {
                case "opportunity":
                case "quotation":
                case "salesorder":
                case "sales order":
                case "deliverynote":
                case "delivery note":
                case "salesinvoice":
                case "sales invoice":
                    return "Selling";

                case "materialrequest":
                case "material request":
                case "supplierquotation":
                case "supplier quotation":
                case "purchaseorder":
                case "purchase order":
                case "purchasereceipt":
                case "purchase receipt":
                case "purchaseinvoice":
                case "purchase invoice":
                    return "Buying";
            }
        }

        return fallback;
    }

    /// <summary>
    /// Allow-list of transaction document types permitted to invoke the pricing engine
    /// (ERPNext PR #69273: <c>PRICING_TRANSACTION_DOCTYPES</c>).
    /// Accepts both ERPNext space-separated names and MyERP PascalCase names.
    /// </summary>
    public static readonly IReadOnlySet<string> PricingTransactionDoctypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Quotation",
        "Sales Order", "SalesOrder",
        "Delivery Note", "DeliveryNote",
        "Sales Invoice", "SalesInvoice",
        "POS Invoice", "PosInvoice",
        "Supplier Quotation", "SupplierQuotation",
        "Purchase Order", "PurchaseOrder",
        "Purchase Receipt", "PurchaseReceipt",
        "Purchase Invoice", "PurchaseInvoice",
        "Material Request", "MaterialRequest",
        "BOM",
        "Request for Quotation", "RequestForQuotation",
        "Opportunity"
    };

    /// <summary>
    /// Authorizes a client-supplied pricing context before running the pricing engine
    /// (ERPNext PR #69273: <c>validate_pricing_context</c>, <c>validate_pricing_parties</c>,
    /// <c>validate_pricing_price_lists</c>, <c>fits_price_list_side</c>).
    /// Validates transaction doctype allow-list, transaction read permission, company restriction scope,
    /// party select permission, and selling/buying price list side compatibility.
    /// </summary>
    public static void ValidatePricingContext(
        string? doctype,
        bool hasTransactionReadPermission,
        Guid? companyId = null,
        IReadOnlySet<Guid>? allowedCompanyIds = null,
        bool hasParty = false,
        bool hasPartySelectPermission = true,
        string? priceListName = null,
        bool priceListMatchesSide = true,
        bool isInternalParty = false,
        bool isReturnAgainstSamePriceList = false)
    {
        if (string.IsNullOrWhiteSpace(doctype) || !PricingTransactionDoctypes.Contains(doctype.Trim()))
        {
            throw new BusinessException("MyERP:11002")
                .WithData("detail", $"Invalid doctype '{doctype}' for pricing evaluation.");
        }

        if (!hasTransactionReadPermission)
        {
            throw new BusinessException("MyERP:11003")
                .WithData("detail", $"Not permitted to read '{doctype}' for pricing evaluation.");
        }

        if (companyId.HasValue && allowedCompanyIds != null && allowedCompanyIds.Count > 0
            && !allowedCompanyIds.Contains(companyId.Value))
        {
            throw new BusinessException("MyERP:11004")
                .WithData("detail", $"Not permitted for company '{companyId.Value}'.");
        }

        if (hasParty && !hasPartySelectPermission)
        {
            throw new BusinessException("MyERP:11005")
                .WithData("detail", "Not permitted to select the specified party for pricing evaluation.");
        }

        var trimmedDoctype = doctype.Trim();
        if (string.Equals(trimmedDoctype, "BOM", StringComparison.OrdinalIgnoreCase))
            return;

        if (!string.IsNullOrWhiteSpace(priceListName))
        {
            var side = ResolvePriceListSide(trimmedDoctype);
            var fits = side != null && FitsPriceListSide(priceListMatchesSide, isInternalParty, isReturnAgainstSamePriceList);
            if (!fits)
            {
                throw new BusinessException("MyERP:11006")
                    .WithData("detail", $"Price List '{priceListName}' cannot be used in {trimmedDoctype}.");
            }
        }
    }

    /// <summary>
    /// Returns whether a price list fits the transaction side per ERPNext PR #69273 (<c>fits_price_list_side</c>):
    /// matches side flag, or matches the submitted voucher's price list on a return, or party is internal.
    /// </summary>
    public static bool FitsPriceListSide(
        bool priceListMatchesSide,
        bool isInternalParty,
        bool isReturnAgainstSamePriceList)
    {
        return priceListMatchesSide || isReturnAgainstSamePriceList || isInternalParty;
    }

    /// <summary>
    /// Resolves which free item should be removed when a pricing rule stops applying to a row
    /// (ERPNext PR #69265: <c>reset_pricing_rule_details</c>).
    /// A "Same Item" free-item rule leaves <paramref name="freeItemId"/> unset, so removing the
    /// free row must check <paramref name="isSameItem"/> as well and return <paramref name="rowItemId"/>.
    /// </summary>
    public static Guid? ResolveFreeItemToRemoveOnRuleReset(
        bool isSameItem,
        Guid? freeItemId,
        Guid rowItemId,
        bool dontEnforceFreeItemQty = false)
    {
        if (dontEnforceFreeItemQty)
            return null;

        if (isSameItem)
            return rowItemId;

        return freeItemId;
    }

    /// <summary>
    /// Clears margin fields set by the previous item's pricing rules when a transaction row's item changes
    /// (ERPNext PR #69266: <c>TransactionBase.reset_pricing_rule_values</c>).
    /// </summary>
    public static (string? MarginType, decimal MarginRateOrAmount) ResetPricingRuleMarginOnItemChange(
        bool hasAppliedPricingRules,
        string? currentMarginType,
        decimal currentMarginRateOrAmount)
    {
        if (!hasAppliedPricingRules)
            return (currentMarginType, currentMarginRateOrAmount);

        if (string.Equals(currentMarginType, "Percentage", StringComparison.OrdinalIgnoreCase)
            || string.Equals(currentMarginType, "Amount", StringComparison.OrdinalIgnoreCase))
        {
            return (null, 0m);
        }

        return (currentMarginType, currentMarginRateOrAmount);
    }

    private static string? ResolvePriceListSide(string doctype)
    {
        switch (doctype.ToLowerInvariant())
        {
            case "quotation":
            case "sales order":
            case "salesorder":
            case "delivery note":
            case "deliverynote":
            case "sales invoice":
            case "salesinvoice":
            case "pos invoice":
            case "posinvoice":
                return "Selling";

            case "supplier quotation":
            case "supplierquotation":
            case "purchase order":
            case "purchaseorder":
            case "purchase receipt":
            case "purchasereceipt":
            case "purchase invoice":
            case "purchaseinvoice":
                return "Buying";

            default:
                return null;
        }
    }

    private static AppliedPricingRule? ApplyRule(PricingRule rule, PricingRuleContext item)
    {
        switch (rule.RuleType)
        {
            case PricingRuleType.Discount:
                // Per ERPNext PR #66398: reset conflicting discount fields when applying a pricing discount rule
                item.DiscountPercentage = 0m;
                item.DiscountAmount = 0m;
                if (rule.DiscountPercentage > 0)
                {
                    item.DiscountPercentage = rule.DiscountPercentage;
                    item.DiscountedRate = item.Rate * (1 - rule.DiscountPercentage / 100m);
                }
                else if (rule.DiscountAmount > 0)
                {
                    item.DiscountAmount = rule.DiscountAmount;
                    item.DiscountedRate = Math.Max(0, item.Rate - rule.DiscountAmount);
                }
                break;

            case PricingRuleType.Rate:
                // Per ERPNext PR #71334: always clear discount_percentage; only clear discount_amount
                // when it was carried from the last purchase, preserving a manual discount typed by the user.
                item.DiscountPercentage = 0m;
                if (item.HasLastPurchaseDiscount)
                {
                    item.DiscountAmount = 0m;
                }
                item.DiscountedRate = Math.Max(0m, rule.Rate - item.DiscountAmount);
                break;

            case PricingRuleType.FreeItem:
                // Free item rules don't modify rate — they add a separate free item
                return new AppliedPricingRule
                {
                    RuleId = rule.Id,
                    RuleTitle = rule.Title,
                    RuleType = rule.RuleType,
                    FreeItemId = rule.FreeItemId,
                    FreeItemQty = rule.FreeItemQty,
                    AppliedToItemId = item.ItemId,
                };

            default:
                return null;
        }

        return new AppliedPricingRule
        {
            RuleId = rule.Id,
            RuleTitle = rule.Title,
            RuleType = rule.RuleType,
            DiscountPercentage = item.DiscountPercentage,
            DiscountAmount = item.DiscountAmount,
            DiscountedRate = item.DiscountedRate,
            AppliedToItemId = item.ItemId,
        };
    }

    /// <summary>
    /// Resolves the matching UOM on a Pricing Rule for a transaction row
    /// (ERPNext PR #70591: <c>pricing_rule.py:update_pricing_rule_uom</c>):
    /// matches against the item (or its template <paramref name="variantOfItemId"/>),
    /// item group (or any ancestor in <paramref name="itemGroupAncestorIds"/>), or brand,
    /// and returns <paramref name="itemUom"/> only when a matching target row specifies that exact UOM.
    /// </summary>
    public static string? ResolvePricingRuleUom(
        PricingRuleApplyOn applyOn,
        string? itemUom,
        IEnumerable<(Guid TargetId, string? Uom)> ruleTargets,
        Guid? itemId = null,
        Guid? variantOfItemId = null,
        Guid? itemGroupId = null,
        IEnumerable<Guid>? itemGroupAncestorIds = null,
        Guid? brandId = null)
    {
        if (string.IsNullOrWhiteSpace(itemUom) || ruleTargets == null)
            return null;

        var candidateIds = new HashSet<Guid>();
        switch (applyOn)
        {
            case PricingRuleApplyOn.ItemCode:
                if (itemId.HasValue && itemId.Value != Guid.Empty)
                    candidateIds.Add(itemId.Value);
                if (variantOfItemId.HasValue && variantOfItemId.Value != Guid.Empty)
                    candidateIds.Add(variantOfItemId.Value);
                break;

            case PricingRuleApplyOn.ItemGroup:
                if (itemGroupId.HasValue && itemGroupId.Value != Guid.Empty)
                    candidateIds.Add(itemGroupId.Value);
                if (itemGroupAncestorIds != null)
                {
                    foreach (var ancestorId in itemGroupAncestorIds)
                    {
                        if (ancestorId != Guid.Empty)
                            candidateIds.Add(ancestorId);
                    }
                }
                break;

            case PricingRuleApplyOn.Brand:
                if (brandId.HasValue && brandId.Value != Guid.Empty)
                    candidateIds.Add(brandId.Value);
                break;

            default:
                return null;
        }

        if (candidateIds.Count == 0)
            return null;

        var normalizedUom = itemUom.Trim();
        foreach (var row in ruleTargets)
        {
            if (candidateIds.Contains(row.TargetId)
                && !string.IsNullOrWhiteSpace(row.Uom)
                && string.Equals(row.Uom.Trim(), normalizedUom, StringComparison.OrdinalIgnoreCase))
            {
                return row.Uom.Trim();
            }
        }

        return null;
    }

    /// <summary>
    /// Builds per-row pricing rule evaluation items preserving each row's own margin fields
    /// without mutating row 0 with a later row's margin
    /// per ERPNext PR #70548 (<c>transaction.js: _get_args</c>).
    /// </summary>
    public static IReadOnlyList<PricingRuleRequestRow> BuildPricingRuleRequestItems(
        IEnumerable<PricingRuleRequestRow>? rows)
    {
        if (rows == null)
        {
            return Array.Empty<PricingRuleRequestRow>();
        }

        return rows
            .Select(r => new PricingRuleRequestRow(
                r.ItemId,
                r.Qty,
                r.Rate,
                r.DiscountPercentage,
                r.DiscountAmount,
                r.MarginType,
                r.MarginRateOrAmount))
            .ToList();
    }

    /// <summary>
    /// Fast-path gate checking whether any enabled Pricing Rule applies to
    /// <paramref name="transactionType"/> (<c>"buying"</c> or <c>"selling"</c>) per ERPNext PR #70765
    /// (<c>pricing_rule/utils.py: has_enabled_pricing_rules</c>) so transactions skip rule lookup
    /// when no enabled rule exists for their direction.
    /// </summary>
    public static bool HasEnabledPricingRulesForTransactionType(
        string? transactionType,
        IEnumerable<(bool IsDisabled, bool IsBuying, bool IsSelling)>? rules)
    {
        if (rules == null)
        {
            return false;
        }

        var normalized = transactionType?.Trim() ?? string.Empty;
        if (string.Equals(normalized, "buying", StringComparison.OrdinalIgnoreCase))
        {
            return rules.Any(r => !r.IsDisabled && r.IsBuying);
        }

        if (string.Equals(normalized, "selling", StringComparison.OrdinalIgnoreCase))
        {
            return rules.Any(r => !r.IsDisabled && r.IsSelling);
        }

        return rules.Any();
    }

    /// <summary>
    /// Evaluates transaction-level <c>Price</c> pricing rules while preserving manual document discounts
    /// when a coupon-code-based rule is not matched per ERPNext PR #62694 (<c>pricing_rule/utils.py</c>):
    /// only updates <c>ApplyDiscountOn</c> and discount fields when a rule actually applies (non-coupon
    /// or matching selected coupon), never resetting manual discounts to 0 when no coupon is linked.
    /// </summary>
    public static (string? ApplyDiscountOn, decimal AdditionalDiscountPercentage, decimal DiscountAmount, bool RuleApplied)
        ApplyTransactionDiscountRulePreservingManual(
            string? currentApplyDiscountOn,
            decimal currentAdditionalDiscountPercentage,
            decimal currentDiscountAmount,
            bool isCouponCodeBased,
            Guid? ruleId,
            Guid? selectedCouponLinkedRuleId,
            string? ruleApplyDiscountOn,
            decimal? ruleDiscountPercentage,
            decimal? ruleDiscountAmount)
    {
        var shouldApply = !isCouponCodeBased
            || (ruleId.HasValue && selectedCouponLinkedRuleId.HasValue && ruleId.Value == selectedCouponLinkedRuleId.Value);

        if (!shouldApply)
        {
            return (currentApplyDiscountOn, currentAdditionalDiscountPercentage, currentDiscountAmount, false);
        }

        var nextApplyOn = !string.IsNullOrWhiteSpace(ruleApplyDiscountOn) ? ruleApplyDiscountOn : currentApplyDiscountOn;
        var hasPct = ruleDiscountPercentage.HasValue && ruleDiscountPercentage.Value != 0m;
        var hasAmt = ruleDiscountAmount.HasValue && ruleDiscountAmount.Value != 0m;

        if (!hasPct && !hasAmt)
        {
            return (nextApplyOn, currentAdditionalDiscountPercentage, currentDiscountAmount, true);
        }

        var nextPct = hasPct ? ruleDiscountPercentage!.Value : 0m;
        var nextAmt = hasAmt ? ruleDiscountAmount!.Value : 0m;
        return (nextApplyOn, nextPct, nextAmt, true);
    }

    /// <summary>
    /// Validates that <paramref name="transactionType"/> is strictly <c>buying</c> or <c>selling</c>
    /// per ERPNext PR #62740 (<c>pricing_rule/utils.py: _get_pricing_rules</c>).
    /// </summary>
    public static string ValidatePricingRuleTransactionType(string? transactionType)
    {
        var normalized = transactionType?.Trim().ToLowerInvariant() ?? string.Empty;
        if (normalized != "buying" && normalized != "selling")
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("transactionType", transactionType ?? string.Empty)
                .WithData("detail", "Invalid Transaction Type");
        }

        return normalized;
    }

    /// <summary>
    /// Preserves the normalized context <c>TransactionType</c> when merging child row fields into
    /// price-list evaluation context per ERPNext PR #62740 (<c>get_item_details.py: _apply_price_list</c>).
    /// </summary>
    public static string NormalizePriceListRowTransactionType(string contextTransactionType, string? rowTransactionType)
    {
        _ = rowTransactionType;
        return ValidatePricingRuleTransactionType(contextTransactionType);
    }

    /// <summary>
    /// Resolves the currency used to display Buying/Selling rates in the Item Price Stock report
    /// per ERPNext PR #61314 (<c>item_price_stock.py</c>): uses the Item Price row's own currency
    /// when set, falling back to the company default currency.
    /// </summary>
    public static string ResolveItemPriceStockDisplayCurrency(string? itemPriceCurrency, string companyDefaultCurrency)
    {
        return !string.IsNullOrWhiteSpace(itemPriceCurrency)
            ? itemPriceCurrency.Trim()
            : (companyDefaultCurrency ?? string.Empty).Trim();
    }

    /// <summary>
    /// Evaluates stacked item-level <c>Price</c> pricing rules in ERPNext PR #60522 deterministic 3-pass
    /// order (<c>Rate</c> → <c>Margin</c> → <c>Discount</c>) and preserves flat <c>Discount Amount</c> rules
    /// by zeroing <c>DiscountPercentage</c> and setting <c>PricingRuleFor = "Discount Amount"</c> so quantity
    /// edits do not drift via rounded percentage recalculation.
    /// </summary>
    public static (decimal DiscountPercentage, decimal DiscountAmount, string? PricingRuleFor, IReadOnlyList<string> ExecutionOrder)
        EvaluateOrderedItemPriceRulesPreservingFlatDiscount(
            IEnumerable<(string RuleName, string RateOrDiscount, bool HasMargin, decimal DiscountPercentage, decimal DiscountAmount)>? priceRules)
    {
        var order = new List<string>();
        if (priceRules == null)
        {
            return (0m, 0m, null, order);
        }

        var list = priceRules.ToList();
        decimal discountPct = 0m;
        decimal discountAmt = 0m;
        string? pricingRuleFor = null;

        // Pass 1: Rate rules
        foreach (var r in list.Where(x => string.Equals(x.RateOrDiscount, "Rate", StringComparison.OrdinalIgnoreCase)))
        {
            order.Add($"Rate:{r.RuleName}");
            pricingRuleFor = "Rate";
        }

        // Pass 2: Margin rules
        foreach (var r in list.Where(x => x.HasMargin))
        {
            order.Add($"Margin:{r.RuleName}");
        }

        // Pass 3: Discount rules (non-Rate)
        foreach (var r in list.Where(x => !string.Equals(x.RateOrDiscount, "Rate", StringComparison.OrdinalIgnoreCase)))
        {
            order.Add($"Discount:{r.RuleName}");
            pricingRuleFor = r.RateOrDiscount;
            if (string.Equals(r.RateOrDiscount, "Discount Percentage", StringComparison.OrdinalIgnoreCase))
            {
                discountPct += r.DiscountPercentage;
            }
            else if (string.Equals(r.RateOrDiscount, "Discount Amount", StringComparison.OrdinalIgnoreCase))
            {
                discountAmt += r.DiscountAmount;
            }
        }

        // Preserve flat discounts instead of recalculating from a rounded percentage
        if (list.Any(r => string.Equals(r.RateOrDiscount, "Discount Amount", StringComparison.OrdinalIgnoreCase) && r.DiscountAmount != 0m))
        {
            discountPct = 0m;
            if (string.Equals(pricingRuleFor, "Discount Percentage", StringComparison.OrdinalIgnoreCase))
            {
                pricingRuleFor = "Discount Amount";
            }
        }

        return (discountPct, discountAmt, pricingRuleFor, order);
    }

    /// <summary>
    /// Filters matched pricing rules down to those that should actively modify a transaction row
    /// per ERPNext PR #71714 (<c>taxes_and_totals.py: get_rules_to_apply</c>):
    /// returns empty when <paramref name="ignorePricingRule"/> is true, and excludes validate-only
    /// rules (<c>validate_applied_rule</c>) which only validate the row on save/submit and never alter it.
    /// </summary>
    public static IReadOnlyList<T> FilterApplicablePricingRules<T>(
        bool ignorePricingRule,
        IEnumerable<T>? matchedRules,
        Func<T, bool> isValidateOnly)
    {
        if (ignorePricingRule || matchedRules == null)
        {
            return Array.Empty<T>();
        }

        return matchedRules.Where(r => !isValidateOnly(r)).ToList();
    }

    /// <summary>
    /// Determines whether manual margin fields on a row should be cleared during pricing rule evaluation
    /// per ERPNext PR #71714 (<c>pricing_rule.py: get_pricing_rule_for_item</c>):
    /// only clears manual margin when at least one non-validate-only rule actually applies AND none of
    /// the applied rules sets a margin. Validate-only rules leave typed row margins untouched.
    /// </summary>
    public static bool ShouldResetManualMarginOnPricingRules(bool hasRuleToApply, bool hasRuleMargin)
    {
        return hasRuleToApply && !hasRuleMargin;
    }

    /// <summary>
    /// Computes the effective rate a Pricing Rule would produce for a row in deterministic
    /// <c>Rate</c> → <c>Margin</c> → <c>Discount</c> order per ERPNext PR #71714
    /// (<c>pricing_rule.py: get_rate_by_pricing_rule</c>).
    /// Returns <c>null</c> when the price-list / rule base rate with margin is zero (nothing to evaluate).
    /// </summary>
    public static decimal? CalculatePricingRuleRate(
        decimal priceListRate,
        string? rateOrDiscount,
        decimal ruleRate,
        decimal ruleDiscountPercentage,
        decimal ruleDiscountAmount,
        string? marginType = null,
        decimal marginRateOrAmount = 0m)
    {
        var baseRate = string.Equals(rateOrDiscount, "Rate", StringComparison.OrdinalIgnoreCase) && ruleRate > 0m
            ? ruleRate
            : priceListRate;

        decimal rateWithMargin = baseRate;
        if (string.Equals(marginType, "Percentage", StringComparison.OrdinalIgnoreCase))
        {
            rateWithMargin *= 1m + (marginRateOrAmount / 100m);
        }
        else if (string.Equals(marginType, "Amount", StringComparison.OrdinalIgnoreCase))
        {
            rateWithMargin += marginRateOrAmount;
        }

        if (rateWithMargin == 0m)
        {
            return null;
        }

        decimal discountAmount = 0m;
        if (string.Equals(rateOrDiscount, "Discount Percentage", StringComparison.OrdinalIgnoreCase))
        {
            discountAmount = rateWithMargin * (ruleDiscountPercentage / 100m);
        }
        else if (string.Equals(rateOrDiscount, "Discount Amount", StringComparison.OrdinalIgnoreCase))
        {
            discountAmount = ruleDiscountAmount;
        }

        return rateWithMargin - discountAmount;
    }

    /// <summary>
    /// Evaluates whether a validate-only Pricing Rule has been satisfied by the row's current
    /// <paramref name="itemRate"/> per ERPNext PR #71714 (<c>accounts_controller.py: is_pricing_rule_given</c>):
    /// a lower rate is better for the party, so only a rate strictly above the rule's computed rate misses it.
    /// </summary>
    public static bool IsValidateOnlyPricingRuleSatisfied(
        decimal itemRate,
        decimal? ruleRate,
        int ratePrecision = 2)
    {
        if (!ruleRate.HasValue)
        {
            return true;
        }

        return itemRate <= Math.Round(ruleRate.Value, ratePrecision, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Resolves the row's <c>price_list_rate</c> when a <c>Rate</c>-type Pricing Rule is removed
    /// per ERPNext PR #63813 (<c>pricing_rule.py: get_pricing_rule_for_item</c>):
    /// - Uses the freshly fetched Item Price when available.
    /// - Throws only when a removed Rate rule is coupon-code-based and no Item Price exists.
    /// - For non-coupon Rate rules removed without an Item Price, preserves the row's existing
    ///   <paramref name="existingRowPriceListRate"/> so replacement discount rules have a base rate.
    /// </summary>
    public static decimal ResolvePriceListRateAfterRateRuleRemoval(
        string itemCode,
        decimal existingRowPriceListRate,
        decimal? fetchedItemPriceListRate,
        bool anyRemovedRateRuleIsCouponBased)
    {
        if (fetchedItemPriceListRate.HasValue)
        {
            return fetchedItemPriceListRate.Value;
        }

        if (anyRemovedRateRuleIsCouponBased)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("itemCode", itemCode)
                .WithData("detail", $"Set an Item Price for item {itemCode} before removing or replacing its Rate pricing rule.");
        }

        return existingRowPriceListRate;
    }

    /// <summary>
    /// Converts a transaction amount into a Pricing Rule's configured currency before comparing against
    /// <c>MinAmount</c> / <c>MaxAmount</c> per ERPNext PR #71690 &amp; PR #73253
    /// (<c>pricing_rule/utils.py: get_amount_in_rule_currency</c>, <c>setup/utils.py: get_stored_rate_either_way</c>):
    /// - Documents without their own currency (e.g. Material Request) default to <paramref name="companyCurrency"/>.
    /// - Returns <paramref name="amount"/> unchanged when currencies match, no min/max amount is set, or currency is missing.
    /// - Uses <paramref name="documentConversionRate"/> directly when the rule currency is the company currency.
    /// - Otherwise uses stored <paramref name="crossCurrencyExchangeRate"/>, falling back to the inverse of
    ///   <paramref name="reverseCrossCurrencyExchangeRate"/>, returning <c>null</c> when unavailable.
    /// </summary>
    public static decimal? GetAmountInRuleCurrency(
        decimal amount,
        decimal ruleMinAmount,
        decimal ruleMaxAmount,
        string? ruleCurrency,
        string? documentCurrency,
        string? companyCurrency = null,
        decimal documentConversionRate = 0m,
        decimal? crossCurrencyExchangeRate = null,
        decimal? reverseCrossCurrencyExchangeRate = null)
    {
        var effectiveDocCurrency = !string.IsNullOrWhiteSpace(documentCurrency)
            ? documentCurrency.Trim()
            : companyCurrency?.Trim();

        if ((ruleMinAmount == 0m && ruleMaxAmount == 0m)
            || string.IsNullOrWhiteSpace(effectiveDocCurrency)
            || string.IsNullOrWhiteSpace(ruleCurrency)
            || string.Equals(effectiveDocCurrency, ruleCurrency.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return amount;
        }

        if (documentConversionRate > 0m
            && !string.IsNullOrWhiteSpace(companyCurrency)
            && string.Equals(ruleCurrency.Trim(), companyCurrency.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return amount * documentConversionRate;
        }

        if (crossCurrencyExchangeRate.HasValue && crossCurrencyExchangeRate.Value > 0m)
        {
            return amount * crossCurrencyExchangeRate.Value;
        }

        if (reverseCrossCurrencyExchangeRate.HasValue && reverseCrossCurrencyExchangeRate.Value > 0m)
        {
            return amount * (1m / reverseCrossCurrencyExchangeRate.Value);
        }

        return null;
    }

    /// <summary>
    /// Determines whether a flat <c>Discount Amount</c> or <c>Rate</c> Pricing Rule may apply to a transaction
    /// in <paramref name="documentCurrency"/> per ERPNext PR #71690 (<c>pricing_rule.py: apply_price_discount_rule</c>):
    /// flat currency amounts in another currency are skipped rather than applied numerically across currencies.
    /// </summary>
    public static bool ShouldApplyFlatRuleForCurrency(
        string? rateOrDiscount,
        string? ruleCurrency,
        string? documentCurrency)
    {
        if (!string.Equals(rateOrDiscount, "Discount Amount", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(rateOrDiscount, "Rate", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(ruleCurrency) || string.IsNullOrWhiteSpace(documentCurrency))
        {
            return true;
        }

        return string.Equals(ruleCurrency.Trim(), documentCurrency.Trim(), StringComparison.OrdinalIgnoreCase);
    }
}

public readonly record struct PricingRuleRequestRow(
    Guid ItemId,
    decimal Qty,
    decimal Rate,
    decimal DiscountPercentage = 0m,
    decimal DiscountAmount = 0m,
    string? MarginType = null,
    decimal MarginRateOrAmount = 0m);

/// <summary>Input context for pricing rule evaluation per item.</summary>
public class PricingRuleContext
{
    public Guid ItemId { get; set; }
    public Guid? ItemGroupId { get; set; }
    public string? ItemName { get; set; }
    public decimal Qty { get; set; }
    public decimal Rate { get; set; }
    public decimal Amount => Qty * Rate;
    public string? TransactionType { get; set; }
    public string? Doctype { get; set; }
    public string? Campaign { get; set; }
    public string? UtmCampaign { get; set; }
    public decimal ConversionFactor { get; set; } = 1m;
    public bool SameTransactionUom { get; set; }
    /// <summary>True when DiscountAmount was carried from the last purchase price list rate (ERPNext PR #71334).</summary>
    public bool HasLastPurchaseDiscount { get; set; }

    // Outputs (set by rule application)
    public decimal DiscountPercentage { get; set; }
    public decimal DiscountAmount { get; set; }
    public decimal DiscountedRate { get; set; }
}

/// <summary>Result of a pricing rule application (for audit trail).</summary>
public class AppliedPricingRule
{
    public Guid RuleId { get; set; }
    public string RuleTitle { get; set; } = null!;
    public PricingRuleType RuleType { get; set; }
    public decimal DiscountPercentage { get; set; }
    public decimal DiscountAmount { get; set; }
    public decimal DiscountedRate { get; set; }
    public Guid? FreeItemId { get; set; }
    public decimal FreeItemQty { get; set; }
    public Guid? AppliedToItemId { get; set; }
}
