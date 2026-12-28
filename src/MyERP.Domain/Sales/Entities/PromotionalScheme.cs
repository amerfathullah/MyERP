using System;
using System.Collections.Generic;
using System.Linq;
using Volo.Abp;
using Volo.Abp.Domain.Entities;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Sales.Entities;

/// <summary>
/// Promotional Scheme — a template that generates a batch of Pricing Rules from
/// price-discount and product-discount (free item) slabs, cross joined against the
/// scheme's apply-on targets (items/groups/brands) and applicable-for parties.
/// Maps to ERPNext accounts/doctype/promotional_scheme.
/// </summary>
public class PromotionalScheme : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }
    public Guid CompanyId { get; set; }

    public string Title { get; set; } = null!;

    public bool IsDisabled { get; set; }

    /// <summary>What the generated rules match: ItemCode, ItemGroup, Brand, TransactionTotal.</summary>
    public PricingRuleApplyOn ApplyOn { get; set; } = PricingRuleApplyOn.ItemCode;

    /// <summary>When true, all conditions across items/groups must match together rather than any one.</summary>
    public bool MixedConditions { get; set; }

    /// <summary>When true, discounts across matching rules stack instead of only the best one applying.</summary>
    public bool IsCumulative { get; set; }

    /// <summary>Apply the discount to a different item/group/brand than the one that triggered it.</summary>
    public bool ApplyRuleOnOtherItem { get; set; }
    public PricingRuleApplyOn? OtherApplyOn { get; set; }
    public Guid? OtherTargetId { get; set; }

    public bool Selling { get; set; }
    public bool Buying { get; set; }

    public PromotionalSchemeApplicableFor ApplicableFor { get; set; } = PromotionalSchemeApplicableFor.None;

    public DateTime? ValidFrom { get; set; }
    public DateTime? ValidUpto { get; set; }
    public Guid? CurrencyId { get; set; }

    private readonly List<PromotionalSchemeTarget> _targets = new();
    /// <summary>Items/groups/brands the scheme applies on (semantics driven by <see cref="ApplyOn"/>). Empty = all.</summary>
    public IReadOnlyList<PromotionalSchemeTarget> Targets => _targets.AsReadOnly();

    private readonly List<PromotionalSchemeParty> _parties = new();
    /// <summary>Party restriction values (semantics driven by <see cref="ApplicableFor"/>). Empty = no restriction.</summary>
    public IReadOnlyList<PromotionalSchemeParty> Parties => _parties.AsReadOnly();

    private readonly List<PromotionalSchemePriceDiscountSlab> _priceDiscountSlabs = new();
    public IReadOnlyList<PromotionalSchemePriceDiscountSlab> PriceDiscountSlabs => _priceDiscountSlabs.AsReadOnly();

    private readonly List<PromotionalSchemeProductDiscountSlab> _productDiscountSlabs = new();
    public IReadOnlyList<PromotionalSchemeProductDiscountSlab> ProductDiscountSlabs => _productDiscountSlabs.AsReadOnly();

    protected PromotionalScheme() { }

    public PromotionalScheme(Guid id, Guid companyId, string title, PricingRuleApplyOn applyOn, Guid? tenantId = null)
        : base(id)
    {
        CompanyId = companyId;
        Title = Check.NotNullOrWhiteSpace(title, nameof(title), 140);
        ApplyOn = applyOn;
        TenantId = tenantId;
    }

    public void Validate()
    {
        if (!Selling && !Buying)
            throw new BusinessException(MyERPDomainErrorCodes.PromotionalSchemeRequiresSellingOrBuying);

        if (!_priceDiscountSlabs.Any() && !_productDiscountSlabs.Any())
            throw new BusinessException(MyERPDomainErrorCodes.PromotionalSchemeRequiresSlabs);

        if (ValidFrom.HasValue && ValidUpto.HasValue && ValidUpto.Value < ValidFrom.Value)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidDateRange);

        if (ApplicableFor != PromotionalSchemeApplicableFor.None && !_parties.Any())
            throw new BusinessException(MyERPDomainErrorCodes.PromotionalSchemeApplicableForRequiresParty)
                .WithData("applicableFor", ApplicableFor.ToString());

        if (ApplyRuleOnOtherItem && (!OtherApplyOn.HasValue || !OtherTargetId.HasValue || OtherTargetId.Value == Guid.Empty))
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Other Apply On and Other Target are required when Apply Rule On Other Item is enabled.");

        if (MixedConditions && _productDiscountSlabs.Any(s => s.IsRecursive))
            throw new BusinessException(MyERPDomainErrorCodes.PromotionalSchemeRecursiveWithMixedConditions);

        var windows = new List<PromotionalSlabWindow>();
        var rowIdx = 0;

        foreach (var s in _priceDiscountSlabs)
        {
            rowIdx++;
            if (s.DiscountPercentage < 0m || s.DiscountPercentage > 100m)
                throw new BusinessException(MyERPDomainErrorCodes.InvalidDiscountPercentage);

            if (s.DiscountAmount < 0m || s.Rate < 0m || s.MinQty < 0m || s.MaxQty < 0m || s.MinAmount < 0m || s.MaxAmount < 0m)
                throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                    .WithData("field", "PriceDiscountSlabs");

            if (s.MaxQty > 0m && s.MinQty > s.MaxQty)
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Price discount slab row {rowIdx}: Min Qty cannot exceed Max Qty.");

            if (s.MaxAmount > 0m && s.MinAmount > s.MaxAmount)
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Price discount slab row {rowIdx}: Min Amount cannot exceed Max Amount.");

            windows.Add(new PromotionalSlabWindow(
                rowIdx,
                s.MinQty,
                s.MaxQty,
                s.MinAmount,
                s.MaxAmount,
                Priority: s.Priority,
                ApplyMultiplePricingRules: IsCumulative,
                WarehouseId: s.WarehouseId,
                RateOrDiscount: s.RateOrDiscount == PricingRuleType.Rate ? "Rate" : "Discount Percentage",
                IsDisabled: s.IsDisabled));
        }

        foreach (var s in _productDiscountSlabs)
        {
            rowIdx++;
            if (s.FreeQty <= 0m)
                throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                    .WithData("field", "FreeQty");

            if (s.FreeItemRate < 0m || s.MinQty < 0m || s.MaxQty < 0m || s.MinAmount < 0m || s.MaxAmount < 0m || s.RecurseFor < 0m)
                throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                    .WithData("field", "ProductDiscountSlabs");

            if (!s.SameItem && (!s.FreeItemId.HasValue || s.FreeItemId.Value == Guid.Empty))
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Product discount slab row {rowIdx}: Free Item is required when Same Item is unchecked.");

            if (s.MaxQty > 0m && s.MinQty > s.MaxQty)
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Product discount slab row {rowIdx}: Min Qty cannot exceed Max Qty.");

            if (s.MaxAmount > 0m && s.MinAmount > s.MaxAmount)
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Product discount slab row {rowIdx}: Min Amount cannot exceed Max Amount.");

            if (s.IsRecursive && s.RecurseFor <= 0m)
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Product discount slab row {rowIdx}: Recurse For must be greater than zero when Is Recursive is enabled.");

            windows.Add(new PromotionalSlabWindow(
                rowIdx,
                s.MinQty,
                s.MaxQty,
                s.MinAmount,
                s.MaxAmount,
                Priority: s.Priority,
                ApplyMultiplePricingRules: IsCumulative,
                WarehouseId: s.WarehouseId,
                RateOrDiscount: "Free Item",
                IsDisabled: s.IsDisabled));
        }

        ValidateNoOverlappingSlabs(IsDisabled, ApplyOn == PricingRuleApplyOn.TransactionTotal, windows);
    }

    public void AddTarget(Guid targetId, string? targetName = null)
    {
        if (_targets.Any(t => t.TargetId == targetId)) return;
        _targets.Add(new PromotionalSchemeTarget(Guid.NewGuid(), Id, targetId, targetName));
    }

    public void ClearTargets() => _targets.Clear();

    public void AddParty(Guid partyId, string? partyName = null)
    {
        if (_parties.Any(p => p.PartyId == partyId)) return;
        _parties.Add(new PromotionalSchemeParty(Guid.NewGuid(), Id, partyId, partyName));
    }

    public void ClearParties() => _parties.Clear();

    public PromotionalSchemePriceDiscountSlab AddPriceDiscountSlab(
        PricingRuleType rateOrDiscount, decimal discountPercentage, decimal discountAmount, decimal rate,
        decimal minQty = 0, decimal maxQty = 0, decimal minAmount = 0, decimal maxAmount = 0,
        int priority = 1, Guid? warehouseId = null, string? description = null, bool isDisabled = false)
    {
        var slab = new PromotionalSchemePriceDiscountSlab(Guid.NewGuid(), Id, rateOrDiscount,
            discountPercentage, discountAmount, rate, minQty, maxQty, minAmount, maxAmount,
            priority, warehouseId, description, isDisabled);
        _priceDiscountSlabs.Add(slab);
        return slab;
    }

    public void ClearPriceDiscountSlabs() => _priceDiscountSlabs.Clear();

    public PromotionalSchemeProductDiscountSlab AddProductDiscountSlab(
        Guid? freeItemId, decimal freeQty, decimal freeItemRate, bool sameItem,
        decimal minQty = 0, decimal maxQty = 0, decimal minAmount = 0, decimal maxAmount = 0,
        int priority = 1, Guid? warehouseId = null, string? description = null,
        bool isRecursive = false, decimal recurseFor = 0, bool roundFreeQty = false, bool isDisabled = false)
    {
        var normalizedFreeItemId = sameItem ? null : (freeItemId == Guid.Empty ? null : freeItemId);
        var slab = new PromotionalSchemeProductDiscountSlab(Guid.NewGuid(), Id, normalizedFreeItemId, freeQty,
            freeItemRate, sameItem, minQty, maxQty, minAmount, maxAmount, priority, warehouseId,
            description, isRecursive, recurseFor, roundFreeQty, isDisabled);
        _productDiscountSlabs.Add(slab);
        return slab;
    }

    public void ClearProductDiscountSlabs() => _productDiscountSlabs.Clear();

    /// <summary>
    /// Checks whether two Promotional Scheme slabs conflict per ERPNext PR #62492
    /// (<c>promotional_scheme.py: are_slabs_conflicting</c>):
    /// conflicts when priority matches, not both allow multiple pricing rules, warehouses overlap,
    /// price lists are not distinct, and both qty and amount ranges overlap.
    /// </summary>
    public static bool AreSlabsConflicting(PromotionalSlabWindow a, PromotionalSlabWindow b)
    {
        if (a.Priority != b.Priority)
            return false;

        if (a.ApplyMultiplePricingRules && b.ApplyMultiplePricingRules)
            return false;

        if (AreWarehousesDistinct(a, b))
            return false;

        if (ArePriceListsDistinct(a, b))
            return false;

        return AreRangesOverlapping(a.MinQty, a.MaxQty, b.MinQty, b.MaxQty)
            && AreRangesOverlapping(a.MinAmount, a.MaxAmount, b.MinAmount, b.MaxAmount);
    }

    private static bool AreWarehousesDistinct(PromotionalSlabWindow a, PromotionalSlabWindow b)
    {
        if (!a.WarehouseId.HasValue || !b.WarehouseId.HasValue || a.WarehouseId == b.WarehouseId)
            return false;

        if (a.WarehouseLft.HasValue && a.WarehouseRgt.HasValue && b.WarehouseLft.HasValue && b.WarehouseRgt.HasValue)
        {
            return a.WarehouseRgt.Value < b.WarehouseLft.Value || b.WarehouseRgt.Value < a.WarehouseLft.Value;
        }

        return true;
    }

    private static bool ArePriceListsDistinct(PromotionalSlabWindow a, PromotionalSlabWindow b)
    {
        var plA = (a.ForPriceList ?? string.Empty).Trim();
        var plB = (b.ForPriceList ?? string.Empty).Trim();
        if (string.Equals(plA, plB, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!string.IsNullOrEmpty(plA) && !string.IsNullOrEmpty(plB))
            return true;

        return string.Equals(a.RateOrDiscount ?? "Discount Percentage", "Discount Percentage", StringComparison.OrdinalIgnoreCase)
            && string.Equals(b.RateOrDiscount ?? "Discount Percentage", "Discount Percentage", StringComparison.OrdinalIgnoreCase);
    }

    private static bool AreRangesOverlapping(decimal minA, decimal maxA, decimal minB, decimal maxB)
    {
        var upperA = maxA > 0m ? maxA : decimal.MaxValue;
        var upperB = maxB > 0m ? maxB : decimal.MaxValue;
        return Math.Max(minA, minB) <= Math.Min(upperA, upperB);
    }

    /// <summary>
    /// Rejects overlapping enabled slabs on active non-Transaction Promotional Schemes per ERPNext PR #62492
    /// (<c>promotional_scheme.py: validate_overlapping_slabs</c>).
    /// </summary>
    public static void ValidateNoOverlappingSlabs(
        bool isSchemeDisabled,
        bool applyOnTransaction,
        IEnumerable<PromotionalSlabWindow>? slabs)
    {
        if (isSchemeDisabled || applyOnTransaction || slabs == null)
            return;

        var active = slabs.Where(s => !s.IsDisabled).ToList();
        for (int i = 0; i < active.Count; i++)
        {
            for (int j = i + 1; j < active.Count; j++)
            {
                if (AreSlabsConflicting(active[i], active[j]))
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("row1", active[i].RowIdx)
                        .WithData("row2", active[j].RowIdx)
                        .WithData("detail",
                            $"Row {active[i].RowIdx} and row {active[j].RowIdx} apply to the same quantity and amount. Change the ranges, set a different Priority, or enable Apply Multiple Pricing Rules on both rows.");
                }
            }
        }
    }

    /// <summary>
    /// Partitions Pricing Rules belonging to deleted Promotional Scheme slabs into rules to delete
    /// (unlinked) versus rules to disable (already linked to transactions) per ERPNext PR #62492
    /// (<c>promotional_scheme.py: remove_pricing_rules_of_deleted_slabs</c>).
    /// </summary>
    public static (IReadOnlyList<Guid> ToDelete, IReadOnlyList<Guid> ToDisable) PartitionDeletedSlabPricingRules(
        IEnumerable<(Guid PricingRuleId, Guid? SlabId, bool IsDisabled)>? existingRules,
        IReadOnlySet<Guid>? currentSlabIds,
        IReadOnlySet<Guid>? linkedPricingRuleIds)
    {
        var toDelete = new List<Guid>();
        var toDisable = new List<Guid>();
        if (existingRules == null)
            return (toDelete, toDisable);

        var activeSlabs = currentSlabIds ?? new HashSet<Guid>();
        var linked = linkedPricingRuleIds ?? new HashSet<Guid>();

        foreach (var (ruleId, slabId, isDisabled) in existingRules)
        {
            if (slabId.HasValue && activeSlabs.Contains(slabId.Value))
                continue;

            if (!linked.Contains(ruleId))
            {
                toDelete.Add(ruleId);
            }
            else if (!isDisabled)
            {
                toDisable.Add(ruleId);
            }
        }

        return (toDelete, toDisable);
    }
}

public sealed record PromotionalSlabWindow(
    int RowIdx,
    decimal MinQty,
    decimal MaxQty,
    decimal MinAmount,
    decimal MaxAmount,
    int Priority = 0,
    bool ApplyMultiplePricingRules = false,
    Guid? WarehouseId = null,
    int? WarehouseLft = null,
    int? WarehouseRgt = null,
    string? ForPriceList = null,
    string? RateOrDiscount = "Discount Percentage",
    bool IsDisabled = false);

/// <summary>Apply-on target (item/group/brand id) for a Promotional Scheme, matched per the scheme's ApplyOn.</summary>
public class PromotionalSchemeTarget : Entity<Guid>
{
    public Guid PromotionalSchemeId { get; set; }
    public Guid TargetId { get; set; }
    public string? TargetName { get; set; }

    protected PromotionalSchemeTarget() { }

    public PromotionalSchemeTarget(Guid id, Guid promotionalSchemeId, Guid targetId, string? targetName = null) : base(id)
    {
        PromotionalSchemeId = promotionalSchemeId;
        TargetId = targetId;
        TargetName = targetName;
    }

    public override object[] GetKeys() => new object[] { Id };
}

/// <summary>Applicable-for party restriction value for a Promotional Scheme.</summary>
public class PromotionalSchemeParty : Entity<Guid>
{
    public Guid PromotionalSchemeId { get; set; }
    public Guid PartyId { get; set; }
    public string? PartyName { get; set; }

    protected PromotionalSchemeParty() { }

    public PromotionalSchemeParty(Guid id, Guid promotionalSchemeId, Guid partyId, string? partyName = null) : base(id)
    {
        PromotionalSchemeId = promotionalSchemeId;
        PartyId = partyId;
        PartyName = partyName;
    }

    public override object[] GetKeys() => new object[] { Id };
}

/// <summary>Price/rate discount slab. One Pricing Rule is generated per slab x target x party.</summary>
public class PromotionalSchemePriceDiscountSlab : Entity<Guid>
{
    public Guid PromotionalSchemeId { get; set; }

    /// <summary>Discount (percentage/amount) or Rate (fixed price).</summary>
    public PricingRuleType RateOrDiscount { get; set; } = PricingRuleType.Discount;
    public decimal DiscountPercentage { get; set; }
    public decimal DiscountAmount { get; set; }
    public decimal Rate { get; set; }

    public decimal MinQty { get; set; }
    public decimal MaxQty { get; set; }
    public decimal MinAmount { get; set; }
    public decimal MaxAmount { get; set; }
    public int Priority { get; set; } = 1;
    public Guid? WarehouseId { get; set; }
    public string? Description { get; set; }
    public bool IsDisabled { get; set; }

    protected PromotionalSchemePriceDiscountSlab() { }

    public PromotionalSchemePriceDiscountSlab(Guid id, Guid promotionalSchemeId, PricingRuleType rateOrDiscount,
        decimal discountPercentage, decimal discountAmount, decimal rate,
        decimal minQty, decimal maxQty, decimal minAmount, decimal maxAmount,
        int priority, Guid? warehouseId, string? description, bool isDisabled = false) : base(id)
    {
        PromotionalSchemeId = promotionalSchemeId;
        RateOrDiscount = rateOrDiscount;
        DiscountPercentage = discountPercentage;
        DiscountAmount = discountAmount;
        Rate = rate;
        MinQty = minQty;
        MaxQty = maxQty;
        MinAmount = minAmount;
        MaxAmount = maxAmount;
        Priority = priority;
        WarehouseId = warehouseId;
        Description = description;
        IsDisabled = isDisabled;
    }

    public override object[] GetKeys() => new object[] { Id };
}

/// <summary>Free-item (buy X get Y) discount slab. One Pricing Rule is generated per slab x target x party.</summary>
public class PromotionalSchemeProductDiscountSlab : Entity<Guid>
{
    public Guid PromotionalSchemeId { get; set; }

    public Guid? FreeItemId { get; set; }
    public decimal FreeQty { get; set; }
    public decimal FreeItemRate { get; set; }
    /// <summary>When true, the free item is the same as the item that triggered the rule.</summary>
    public bool SameItem { get; set; }

    public decimal MinQty { get; set; }
    public decimal MaxQty { get; set; }
    public decimal MinAmount { get; set; }
    public decimal MaxAmount { get; set; }
    public int Priority { get; set; } = 1;
    public Guid? WarehouseId { get; set; }
    public string? Description { get; set; }

    /// <summary>Recursive: repeat the free-item award every RecurseFor units above MinQty/MinAmount.</summary>
    public bool IsRecursive { get; set; }
    public decimal RecurseFor { get; set; }
    public bool RoundFreeQty { get; set; }
    public bool IsDisabled { get; set; }

    protected PromotionalSchemeProductDiscountSlab() { }

    public PromotionalSchemeProductDiscountSlab(Guid id, Guid promotionalSchemeId, Guid? freeItemId, decimal freeQty,
        decimal freeItemRate, bool sameItem, decimal minQty, decimal maxQty, decimal minAmount, decimal maxAmount,
        int priority, Guid? warehouseId, string? description, bool isRecursive, decimal recurseFor, bool roundFreeQty,
        bool isDisabled = false) : base(id)
    {
        PromotionalSchemeId = promotionalSchemeId;
        FreeItemId = freeItemId;
        FreeQty = freeQty;
        FreeItemRate = freeItemRate;
        SameItem = sameItem;
        MinQty = minQty;
        MaxQty = maxQty;
        MinAmount = minAmount;
        MaxAmount = maxAmount;
        Priority = priority;
        WarehouseId = warehouseId;
        Description = description;
        IsRecursive = isRecursive;
        RecurseFor = recurseFor;
        RoundFreeQty = roundFreeQty;
        IsDisabled = isDisabled;
    }

    public override object[] GetKeys() => new object[] { Id };
}
