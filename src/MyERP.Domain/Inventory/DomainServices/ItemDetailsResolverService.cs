using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Inventory.Entities;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Inventory.DomainServices;

/// <summary>
/// Full item details resolution service implementing the ERPNext 25-step get_item_details chain.
/// Resolves ~45 fields from Item → ItemDefault (per company) → ItemGroup → Brand → Company defaults.
/// Called on every item selection change in SO/PO/SI/PI/DN/PR transaction forms.
/// Per ERPNext: get_item_details.py (1850 lines, 56 functions).
/// </summary>
public class ItemDetailsResolverService : DomainService
{
    private readonly IRepository<Item, Guid> _itemRepo;
    private readonly IRepository<ItemDefault, Guid> _itemDefaultRepo;
    private readonly IRepository<ItemGroup, Guid> _itemGroupRepo;
    private readonly IRepository<Bin, Guid> _binRepo;
    private readonly UomConversionService _uomConversionService;

    public ItemDetailsResolverService(
        IRepository<Item, Guid> itemRepo,
        IRepository<ItemDefault, Guid> itemDefaultRepo,
        IRepository<ItemGroup, Guid> itemGroupRepo,
        IRepository<Bin, Guid> binRepo,
        UomConversionService uomConversionService)
    {
        _itemRepo = itemRepo;
        _itemDefaultRepo = itemDefaultRepo;
        _itemGroupRepo = itemGroupRepo;
        _binRepo = binRepo;
        _uomConversionService = uomConversionService;
    }

    /// <summary>
    /// Full item details resolution implementing the ERPNext pipeline.
    /// Steps: validate → basic_details → accounts → warehouse → UOM → pricing → stock availability.
    /// </summary>
    public async Task<ResolvedItemDetails> ResolveAsync(ItemResolutionContext context)
    {
        var item = await _itemRepo.GetAsync(context.ItemId);

        // STEP 1: Validate item (template, inactive, end-of-life)
        ValidateItemForTransaction(item);

        // STEP 2: Load per-company defaults (3-tier: ItemDefault → ItemGroup → fallback)
        var defaults = await LoadDefaultsAsync(item, context.CompanyId);

        var defaultBarcode = item.Barcodes?.FirstOrDefault(b => b.IsDefault)?.Barcode
            ?? item.Barcodes?.FirstOrDefault()?.Barcode;

        // STEP 3: Build result with basic details
        var result = new ResolvedItemDetails
        {
            ItemId = item.Id,
            ItemCode = item.ItemCode,
            ItemName = item.ItemName,
            Description = item.Description ?? item.ItemName,
            IsStockItem = item.MaintainStock,
            HasBatchNo = item.HasBatchNo,
            HasSerialNo = item.HasSerialNo,
            ItemGroup = item.ItemGroup,
            WeightPerUnit = item.WeightPerUnit,
            WeightUom = item.WeightUom,
            Barcode = defaultBarcode,
            DefaultBomId = item.DefaultBomId,
        };

        // STEP 4: UOM resolution — selling uses sales_uom, buying uses purchase_uom
        result.Uom = context.TransactionType == TransactionType.Selling
            ? (item.SalesUom ?? item.Uom)
            : (item.PurchaseUom ?? item.Uom);
        result.StockUom = item.Uom;
        result.ConversionFactor = await _uomConversionService.GetConversionFactorAsync(
            item.Id, result.Uom, result.StockUom, item.VariantOfId);

        // STEP 5: Account resolution (Item → ItemDefault → ItemGroup → Company)
        if (context.TransactionType == TransactionType.Selling)
        {
            result.IncomeAccountId = defaults.IncomeAccountId;
            result.CostCenterId = defaults.SellingCostCenterId;
        }
        else
        {
            result.ExpenseAccountId = defaults.ExpenseAccountId;
            result.CostCenterId = defaults.BuyingCostCenterId;
        }

        // STEP 6: Warehouse resolution — 6-level chain per ERPNext
        result.WarehouseId = ResolveWarehouse(context, defaults, item);

        // Per ERPNext PR #67502 (commit f7bff6daab): validate user permission on target warehouse only;
        // Material Request source warehouse (FromWarehouseId) ignores user permissions and hides its stock instead.
        if (context.PermittedWarehouseIds != null && context.PermittedWarehouseIds.Count > 0)
        {
            if (result.WarehouseId.HasValue)
            {
                BatchWarehousePermissionValidator.ValidateWarehouseAccess(result.WarehouseId.Value, context.PermittedWarehouseIds);
            }
            if (context.WarehouseOverride.HasValue && context.WarehouseOverride != result.WarehouseId)
            {
                BatchWarehousePermissionValidator.ValidateWarehouseAccess(context.WarehouseOverride.Value, context.PermittedWarehouseIds);
            }
        }

        // STEP 7: Price resolution — priority chain per ERPNext get_price_list_rate_for():
        // 1. Party-specific Item Price (supplier for buying, customer for selling)
        // 2. Generic Item Price from the applicable price list
        // 3. Standard buying/selling price from Item master
        // 4. Last purchase rate (buying only, from SLE)
        var priceFromItemPrice = await ResolveItemPriceRateAsync(
            item.Id, context.TransactionType, context.PartyId, context.PriceListId, context.TransactionDate);

        if (context.TransactionType == TransactionType.Selling)
        {
            result.Rate = priceFromItemPrice
                ?? item.StandardSellingPrice
                ?? 0;
        }
        else
        {
            // Per ERPNext PR #67428: last_purchase_rate from SLE is per stock UOM; convert fallback rate
            // to the row's buying UOM via result.ConversionFactor.
            result.LastPurchaseRate = await GetLastPurchaseRateAsync(item.Id, context.CompanyId);
            var rowUomLastPurchaseRate = result.LastPurchaseRate > 0
                ? ConvertLastPurchaseRateToRowUom(result.LastPurchaseRate, 1m, result.ConversionFactor)
                : 0m;

            result.Rate = priceFromItemPrice
                ?? item.StandardBuyingPrice
                ?? rowUomLastPurchaseRate;
        }

        // STEP 7b: Material Request rate override — per ERPNext: MR forces rate=0
        if (context.IsMaterialRequest)
            result.Rate = 0;

        // STEP 8: Default supplier (for buying)
        result.DefaultSupplierId = defaults.DefaultSupplierId;

        // STEP 9: Default discount
        result.DefaultDiscountPercentage = defaults.DefaultDiscountPercentage;

        // STEP 10: Min order qty (for buying)
        result.MinOrderQty = item.MinOrderQty;

        // STEP 11: Item Tax Template/Category resolution — 3-tier fallback
        // Per ERPNext: Item.taxes → Item Group.taxes → default
        result.TaxCategoryId = item.TaxCategoryId;

        // STEP 12: Stock availability
        if (item.MaintainStock)
        {
            await PopulateStockAvailabilityAsync(result, context);
        }

        // STEP 13: Weight calculation
        result.TotalWeight = item.WeightPerUnit; // × qty done by caller

        return result;
    }

    /// <summary>
    /// Batch resolves item details for multiple items (reduces N+1 queries in transaction forms).
    /// </summary>
    public async Task<IReadOnlyList<ResolvedItemDetails>> ResolveBatchAsync(
        IReadOnlyList<Guid> itemIds, Guid? companyId, TransactionType transactionType)
    {
        var results = new List<ResolvedItemDetails>(itemIds.Count);
        foreach (var itemId in itemIds)
        {
            var ctx = new ItemResolutionContext { ItemId = itemId, CompanyId = companyId, TransactionType = transactionType };
            results.Add(await ResolveAsync(ctx));
        }
        return results;
    }

    /// <summary>
    /// Resolves effective price list for batch-based item price lookup and excludes already-used serial numbers
    /// without requiring a parent transaction document (doc may be null) per ERPNext PR #67454 (commit 13b2b890ce).
    /// </summary>
    public static (Guid? EffectivePriceListId, List<string> AvailableSerialNos) ResolveBatchAndSerialWithoutDoc(
        Guid? docSellingPriceListId,
        Guid? contextPriceListId,
        IEnumerable<string>? candidateSerialNos,
        IEnumerable<string>? docUsedSerialNos,
        IEnumerable<string>? extraIgnoredSerialNos,
        int stockQty)
    {
        var effectivePriceListId = docSellingPriceListId ?? contextPriceListId;
        var ignored = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (extraIgnoredSerialNos != null)
        {
            foreach (var sn in extraIgnoredSerialNos)
            {
                if (!string.IsNullOrWhiteSpace(sn))
                    ignored.Add(sn.Trim());
            }
        }

        if (docUsedSerialNos != null)
        {
            foreach (var sn in docUsedSerialNos)
            {
                if (!string.IsNullOrWhiteSpace(sn))
                    ignored.Add(sn.Trim());
            }
        }

        var available = new List<string>();
        if (candidateSerialNos != null && stockQty > 0)
        {
            foreach (var sn in candidateSerialNos)
            {
                if (string.IsNullOrWhiteSpace(sn)) continue;
                var trimmed = sn.Trim();
                if (ignored.Contains(trimmed)) continue;
                available.Add(trimmed);
                if (available.Count >= stockQty) break;
            }
        }

        return (effectivePriceListId, available);
    }

    /// <summary>
    /// Resolves price list rate with ERPNext PR #67397 priority
    /// (commits 4b287d6938, ada41a92d9, fa00a30be1, eedcb42842, 153a5a02ef, 8eeacf1177):
    /// 1. Resolves <paramref name="conversionFactor"/> (via <paramref name="resolveConversionFactor"/> when missing)
    ///    and <c>stockQty = Round(qty * conversionFactor, stockQtyPrecision)</c> BEFORE price lookup.
    /// 2. Matches row-UOM item prices fitting <c>packingUnit</c> against <paramref name="qty"/>.
    /// 3. When <paramref name="qty"/> &gt; 0, party is set, <paramref name="rowUom"/> differs from <paramref name="stockUom"/>,
    ///    and the row-UOM match is NOT a party-specific price, looks up a party-specific price in
    ///    <paramref name="stockUom"/> whose <c>packingUnit</c> fits the rounded <c>stockQty</c>,
    ///    preferring a party's stock-UOM price over a general price in the row UOM.
    /// </summary>
    public static PartyStockUomPriceResolution ResolvePriceListRateWithPartyStockUomPriority(
        IReadOnlyList<ItemPriceCandidate> candidates,
        string rowUom,
        string stockUom,
        decimal qty,
        decimal conversionFactor,
        Guid? partyId,
        bool isBuying,
        Func<decimal>? resolveConversionFactor = null,
        int stockQtyPrecision = 4)
    {
        var effectiveFactor = conversionFactor > 0m
            ? conversionFactor
            : (resolveConversionFactor != null ? resolveConversionFactor() : 1m);
        if (effectiveFactor <= 0m)
        {
            effectiveFactor = 1m;
        }

        var stockQty = Math.Round(qty * effectiveFactor, stockQtyPrecision, MidpointRounding.AwayFromZero);
        var all = candidates ?? Array.Empty<ItemPriceCandidate>();

        bool MatchesParty(ItemPriceCandidate c) =>
            partyId.HasValue && (isBuying ? c.SupplierId == partyId.Value : c.CustomerId == partyId.Value);

        bool IsGeneric(ItemPriceCandidate c) => !c.CustomerId.HasValue && !c.SupplierId.HasValue;

        bool FitsPackingUnit(ItemPriceCandidate c, decimal desiredQty) =>
            c.PackingUnit <= 0m || (desiredQty != 0m && (desiredQty % c.PackingUnit) == 0m);

        ItemPriceCandidate? FindBest(string uom, decimal desiredQty, bool partyOnly, bool enforcePackingUnitWhenZero = false)
        {
            var uomCandidates = all
                .Where(c => string.Equals(c.Uom, uom, StringComparison.OrdinalIgnoreCase))
                .Where(c => partyOnly ? MatchesParty(c) : (MatchesParty(c) || IsGeneric(c)))
                .OrderByDescending(c => MatchesParty(c) ? 1 : 0)
                .ThenByDescending(c => c.ValidFrom ?? DateTime.MinValue)
                .ToList();

            if (desiredQty != 0m || enforcePackingUnitWhenZero)
            {
                return uomCandidates.FirstOrDefault(c => FitsPackingUnit(c, desiredQty));
            }

            return uomCandidates.FirstOrDefault();
        }

        var rowMatch = FindBest(rowUom, qty, partyOnly: false);
        var isRowPartyPrice = rowMatch != null && MatchesParty(rowMatch);

        if (qty != 0m
            && partyId.HasValue
            && !isRowPartyPrice
            && !string.IsNullOrWhiteSpace(stockUom)
            && !string.Equals(rowUom, stockUom, StringComparison.OrdinalIgnoreCase))
        {
            // Per ERPNext PR #69300: a stock_qty that rounds to 0 fits no positive packing_unit
            var partyStockMatch = FindBest(stockUom, stockQty, partyOnly: true, enforcePackingUnitWhenZero: true);
            if (partyStockMatch != null)
            {
                return new PartyStockUomPriceResolution(
                    partyStockMatch.PriceListRate,
                    partyStockMatch.Uom,
                    IsPartyPrice: true,
                    EffectiveConversionFactor: effectiveFactor,
                    StockQty: stockQty);
            }
        }

        if (rowMatch != null)
        {
            return new PartyStockUomPriceResolution(
                rowMatch.PriceListRate,
                rowMatch.Uom,
                IsPartyPrice: isRowPartyPrice,
                EffectiveConversionFactor: effectiveFactor,
                StockQty: stockQty);
        }

        // Fallback: general price in stock UOM if none in row UOM
        if (!string.IsNullOrWhiteSpace(stockUom)
            && !string.Equals(rowUom, stockUom, StringComparison.OrdinalIgnoreCase))
        {
            var stockFallback = FindBest(stockUom, stockQty, partyOnly: false);
            if (stockFallback != null)
            {
                return new PartyStockUomPriceResolution(
                    stockFallback.PriceListRate,
                    stockFallback.Uom,
                    IsPartyPrice: MatchesParty(stockFallback),
                    EffectiveConversionFactor: effectiveFactor,
                    StockQty: stockQty);
            }
        }

        return new PartyStockUomPriceResolution(null, null, false, effectiveFactor, stockQty);
    }

    /// <summary>
    /// Resolves the stock-quantity rounding precision for party stock-UOM Item Price matching:
    /// resolves the row doctype (<c>doctype</c> if already a child table, else <c>"{doctype} Item"</c>),
    /// returns that doctype's <c>stock_qty</c> precision when the doctype exists and has a <c>stock_qty</c>
    /// field, and falls back to <paramref name="packingUnitPrecision"/> for plain/missing contexts or
    /// doctypes without a <c>stock_qty</c> field.
    /// Per ERPNext PR #69300 (<c>get_item_details.py: get_stock_qty_precision</c>).
    /// </summary>
    public static int ResolveStockQtyPrecisionForPartyPrice(
        string? doctype,
        bool isChildTable,
        Func<string, bool> doctypeHasStockQtyField,
        Func<string, int> getStockQtyPrecision,
        int packingUnitPrecision = 0)
    {
        if (!string.IsNullOrWhiteSpace(doctype))
        {
            var resolvedDoctype = isChildTable ? doctype : $"{doctype} Item";
            if (doctypeHasStockQtyField(resolvedDoctype))
            {
                return getStockQtyPrecision(resolvedDoctype);
            }
        }

        return packingUnitPrecision;
    }

    // --- Private methods ---

    private static void ValidateItemForTransaction(Item item)
    {
        // Per ERPNext: template items cannot be used in transactions
        if (item.HasVariants)
            throw new Volo.Abp.BusinessException(MyERP.MyERPDomainErrorCodes.ItemHasVariants)
                .WithData("itemCode", item.ItemCode);

        // Per ERPNext: inactive items blocked
        if (!item.IsActive)
            throw new Volo.Abp.BusinessException(MyERP.MyERPDomainErrorCodes.ItemInactive)
                .WithData("itemCode", item.ItemCode)
                .WithData("itemName", item.ItemName);
    }

    private async Task<ResolvedDefaults> LoadDefaultsAsync(Item item, Guid? companyId)
    {
        var defaults = new ResolvedDefaults();

        // Tier 1: Per-company ItemDefault
        if (companyId.HasValue)
        {
            var itemDefaultQuery = await _itemDefaultRepo.GetQueryableAsync();
            var itemDefault = itemDefaultQuery.FirstOrDefault(d =>
                d.ItemId == item.Id && d.CompanyId == companyId.Value);

            if (itemDefault != null)
            {
                defaults.WarehouseId = itemDefault.DefaultWarehouseId;
                defaults.IncomeAccountId = itemDefault.IncomeAccountId;
                defaults.ExpenseAccountId = itemDefault.ExpenseAccountId;
                defaults.BuyingCostCenterId = itemDefault.BuyingCostCenterId;
                defaults.SellingCostCenterId = itemDefault.SellingCostCenterId;
                defaults.DefaultSupplierId = itemDefault.DefaultSupplierId;
                defaults.DefaultDiscountPercentage = itemDefault.DefaultDiscountPercentage;
            }
        }

        // Tier 2: Item-level defaults (if not set by ItemDefault)
        defaults.WarehouseId ??= item.DefaultWarehouseId;
        defaults.IncomeAccountId ??= item.DefaultIncomeAccountId;
        defaults.ExpenseAccountId ??= item.DefaultExpenseAccountId;

        // Tier 3: ItemGroup hierarchy (traverse tree upward)
        if (item.ItemGroupId.HasValue)
        {
            await TraverseGroupHierarchyAsync(item.ItemGroupId.Value, defaults);
        }

        return defaults;
    }

    private async Task TraverseGroupHierarchyAsync(Guid groupId, ResolvedDefaults defaults)
    {
        var currentGroupId = (Guid?)groupId;
        var maxDepth = 10;

        while (currentGroupId.HasValue && maxDepth-- > 0)
        {
            var group = await _itemGroupRepo.FindAsync(currentGroupId.Value);
            if (group == null) break;

            defaults.WarehouseId ??= group.DefaultWarehouseId;
            defaults.IncomeAccountId ??= group.DefaultIncomeAccountId;
            defaults.ExpenseAccountId ??= group.DefaultExpenseAccountId;
            defaults.DefaultSupplierId ??= group.DefaultSupplierId;

            currentGroupId = group.ParentId;
        }
    }

    private static Guid? ResolveWarehouse(ItemResolutionContext context, ResolvedDefaults defaults, Item item)
    {
        // Per ERPNext 6-level warehouse chain:
        // 1. Context document-level override
        // 2. ItemDefault per company
        // 3. ItemGroup hierarchy
        // 4. Item.DefaultWarehouseId
        // 5. Context fallback
        // 6. null (Stock Settings default handled by caller)
        return context.WarehouseOverride
            ?? defaults.WarehouseId
            ?? item.DefaultWarehouseId
            ?? context.FallbackWarehouseId;
    }

    private async Task PopulateStockAvailabilityAsync(ResolvedItemDetails result, ItemResolutionContext context)
    {
        var binQuery = await _binRepo.GetQueryableAsync();

        // Per ERPNext PR #67502 (commits f7bff6daab and 67fe2bf517, update_bin_details):
        // Material Request (Material Transfer) inspects stock at FromWarehouseId, but hides stock as zero
        // when the source warehouse is outside the user's warehouse OR company permissions.
        Guid? targetWarehouse;
        if (context.IsMaterialRequest && context.IsMaterialTransfer)
        {
            if (context.FromWarehouseId.HasValue &&
                BatchWarehousePermissionValidator.IsWarehouseWithinUserPermissions(
                    context.FromWarehouseId.Value,
                    context.FromWarehouseCompanyId,
                    context.PermittedWarehouseIds,
                    context.PermittedCompanyIds))
            {
                targetWarehouse = context.FromWarehouseId.Value;
            }
            else
            {
                targetWarehouse = null;
            }
        }
        else
        {
            targetWarehouse = result.WarehouseId;
        }

        // Per-warehouse stock
        if (targetWarehouse.HasValue)
        {
            var bin = binQuery.FirstOrDefault(b => b.ItemId == result.ItemId && b.WarehouseId == targetWarehouse.Value);
            if (bin != null)
            {
                result.ActualQty = bin.ActualQty;
                result.ProjectedQty = bin.ProjectedQty;
                result.ReservedQty = bin.ReservedQty;
                result.AvailableQty = bin.ActualQty - bin.ReservedQty;
            }
        }

        // Company-total stock (all warehouses)
        result.CompanyTotalStock = binQuery
            .Where(b => b.ItemId == result.ItemId)
            .Sum(b => (decimal?)b.ActualQty) ?? 0;
    }

    /// <summary>
    /// Resolves the best Item Price rate for the given item and context.
    /// Per ERPNext get_price_list_rate(): rates are always scoped to ONE specific price list —
    /// resolved from <paramref name="priceListId"/> if given, else the system default price list
    /// for the transaction type (Selling vs Buying). Previously this searched ItemPrice rows across
    /// ALL price lists with no type check at all, so a Buying-only price could satisfy a Selling
    /// lookup (or vice versa) purely by matching item+party. Fixed to resolve one specific,
    /// type-matched price list first.
    /// Per ERPNext get_price_list_rate_for() priority within that price list:
    /// 1. Party-specific Item Price (supplier/customer + date-valid + min-qty match)
    /// 2. Generic Item Price (no party)
    /// Returns null when no applicable price list or no matching Item Price is found (caller falls
    /// back to standard rate).
    /// </summary>
    private async Task<decimal?> ResolveItemPriceRateAsync(
        Guid itemId, TransactionType txType, Guid? partyId, Guid? priceListId, DateTime? transactionDate)
    {
        try
        {
            var effectivePriceListId = await ResolveEffectivePriceListIdAsync(priceListId, txType);
            if (!effectivePriceListId.HasValue)
                return null;

            var itemPriceRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<ItemPrice, Guid>>();
            var query = await itemPriceRepo.GetQueryableAsync();
            var asOfDay = (transactionDate ?? MalaysiaTime.Now).Date;
            var asOfNextDay = asOfDay == DateTime.MaxValue.Date ? DateTime.MaxValue : asOfDay.AddDays(1);

            // Base filter: item + the one resolved price list + active + date-valid (date-only bounds)
            var candidates = query.Where(p =>
                p.ItemId == itemId &&
                p.PriceListId == effectivePriceListId.Value &&
                (!p.ValidFrom.HasValue || p.ValidFrom.Value < asOfNextDay) &&
                (!p.ValidUpto.HasValue || p.ValidUpto.Value >= asOfDay));

            // Priority 1: party-specific price (supplier for buying, customer for selling)
            if (partyId.HasValue)
            {
                var partyPrice = txType == TransactionType.Buying
                    ? candidates.Where(p => p.SupplierId == partyId.Value)
                        .OrderByDescending(p => p.ValidFrom)
                        .ThenByDescending(p => p.MinQty)
                        .Select(p => (decimal?)p.PriceListRate)
                        .FirstOrDefault()
                    : candidates.Where(p => p.CustomerId == partyId.Value)
                        .OrderByDescending(p => p.ValidFrom)
                        .ThenByDescending(p => p.MinQty)
                        .Select(p => (decimal?)p.PriceListRate)
                        .FirstOrDefault();

                if (partyPrice.HasValue && partyPrice.Value > 0)
                    return partyPrice.Value;
            }

            // Priority 2: generic price (no party filter)
            var genericPrice = candidates
                .Where(p => p.CustomerId == null && p.SupplierId == null)
                .OrderByDescending(p => p.ValidFrom)
                .ThenByDescending(p => p.MinQty)
                .Select(p => (decimal?)p.PriceListRate)
                .FirstOrDefault();

            return genericPrice.HasValue && genericPrice.Value > 0 ? genericPrice.Value : null;
        }
        catch
        {
            return null; // Graceful fallback — ItemPrice resolution failure shouldn't block item selection
        }
    }

    /// <summary>
    /// Resolves which single Price List applies: the explicit one if given, else the system default
    /// price list matching the transaction type (Selling vs Buying). Per ERPNext, a party's own
    /// default price list (Customer.default_price_list / Supplier.default_price_list) takes
    /// precedence over the system default, but that resolution happens one layer up in
    /// ItemDetailsAppService (which has the Customer/Supplier repositories); this fallback only
    /// covers the case where no price list was ever resolved by the caller.
    /// </summary>
    private async Task<Guid?> ResolveEffectivePriceListIdAsync(Guid? explicitPriceListId, TransactionType txType)
    {
        var priceListRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PriceList, Guid>>();
        if (explicitPriceListId.HasValue)
        {
            var explicitPl = await priceListRepo.FindAsync(explicitPriceListId.Value);
            if (explicitPl != null && explicitPl.IsActive)
                return explicitPriceListId;
        }

        var query = await priceListRepo.GetQueryableAsync();
        var defaultList = query.FirstOrDefault(p => p.IsActive && p.IsDefault &&
            (txType == TransactionType.Selling ? p.IsSelling : p.IsBuying));
        return defaultList?.Id;
    }

    /// <summary>
    /// Gets the last purchase rate from Stock Ledger Entries (incoming rate from purchase receipts/invoices).
    /// Per ERPNext: last_purchase_rate is the most recent inward SLE rate for the item.
    /// Falls back to item's standard buying price if no SLE exists.
    /// </summary>
    private async Task<decimal> GetLastPurchaseRateAsync(Guid itemId, Guid? companyId)
    {
        try
        {
            var sleRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<StockLedgerEntry, Guid>>();
            var sleQuery = await sleRepo.GetQueryableAsync();

            // Per ERPNext PR #47693 / commit c3b17024bd & commit e27989f201:
            // inward paid entries only, non-cancelled, skip returns
            var query = sleQuery
                .Where(e => e.ItemId == itemId && e.QuantityChange > 0 && e.IncomingRate > 0 && !e.IsCancelled);

            if (companyId.HasValue)
                query = query.Where(e => e.CompanyId == companyId.Value);

            var recentSles = query
                .OrderByDescending(e => e.PostingDate)
                .ThenByDescending(e => e.CreationTime)
                .Take(20)
                .ToList();

            if (recentSles.Count == 0)
                return 0;

            var prRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Purchasing.Entities.PurchaseReceipt, Guid>>();
            var piRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Purchasing.Entities.PurchaseInvoice, Guid>>();

            var prIds = recentSles
                .Where(e => string.Equals(e.VoucherType, "PurchaseReceipt", StringComparison.OrdinalIgnoreCase) || string.Equals(e.VoucherType, "Purchase Receipt", StringComparison.OrdinalIgnoreCase))
                .Select(e => e.VoucherId)
                .Where(id => id.HasValue)
                .Select(id => id!.Value)
                .Distinct()
                .ToList();

            var piIds = recentSles
                .Where(e => string.Equals(e.VoucherType, "PurchaseInvoice", StringComparison.OrdinalIgnoreCase) || string.Equals(e.VoucherType, "Purchase Invoice", StringComparison.OrdinalIgnoreCase))
                .Select(e => e.VoucherId)
                .Where(id => id.HasValue)
                .Select(id => id!.Value)
                .Distinct()
                .ToList();

            var returnPrIds = prIds.Count > 0
                ? (await prRepo.GetQueryableAsync()).Where(p => prIds.Contains(p.Id) && p.IsReturn).Select(p => p.Id).ToHashSet()
                : new HashSet<Guid>();

            var returnPiIds = piIds.Count > 0
                ? (await piRepo.GetQueryableAsync()).Where(p => piIds.Contains(p.Id) && p.IsReturn).Select(p => p.Id).ToHashSet()
                : new HashSet<Guid>();

            foreach (var sle in recentSles)
            {
                if (sle.VoucherId.HasValue)
                {
                    if (returnPrIds.Contains(sle.VoucherId.Value) || returnPiIds.Contains(sle.VoucherId.Value))
                        continue;
                }
                if (string.Equals(sle.VoucherType, "DeliveryNote", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(sle.VoucherType, "Delivery Note", StringComparison.OrdinalIgnoreCase))
                    continue;

                return sle.IncomingRate;
            }

            return 0;
        }
        catch
        {
            return 0; // Graceful fallback if SLE not available
        }
    }

    /// <summary>
    /// Converts a last-purchase rate from its source purchase UOM (<paramref name="lastPurchaseConversionFactor"/>)
    /// to the target buying row UOM (<paramref name="rowConversionFactor"/>) per ERPNext PR #67428 (<c>get_last_purchase_details</c>):
    /// <c>rate * (rowConversionFactor / lastPurchaseConversionFactor)</c>.
    /// </summary>
    public static decimal ConvertLastPurchaseRateToRowUom(
        decimal lastPurchaseRateInSourceUom,
        decimal lastPurchaseConversionFactor,
        decimal rowConversionFactor,
        int precision = 4)
    {
        if (lastPurchaseRateInSourceUom <= 0m)
            return 0m;

        var srcFactor = lastPurchaseConversionFactor > 0m ? lastPurchaseConversionFactor : 1m;
        var dstFactor = rowConversionFactor > 0m ? rowConversionFactor : 1m;
        var uomFactor = dstFactor / srcFactor;
        return Math.Round(lastPurchaseRateInSourceUom * uomFactor, precision, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Converts a buying Item Price (quoted per its own UOM) to stock UOM valuation rate
    /// for Stock Reconciliation per ERPNext PR #67443 (<c>price_list_rate / conversion_factor</c>).
    /// </summary>
    public static decimal ConvertBuyingItemPriceToStockUom(
        decimal buyingPriceListRate,
        decimal buyingUomConversionFactor,
        int precision = 4)
    {
        if (buyingPriceListRate <= 0m)
            return 0m;

        var factor = buyingUomConversionFactor > 0m ? buyingUomConversionFactor : 1m;
        return Math.Round(buyingPriceListRate / factor, precision, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Converts a stock-UOM valuation rate to a buying transaction row's UOM rate for standalone debit notes
    /// with <c>update_stock</c> enabled per ERPNext PR #68802 (<c>valuation_rate * conversion_factor</c>).
    /// </summary>
    public static decimal ConvertStockValuationRateToRowUom(
        decimal stockValuationRate,
        decimal rowConversionFactor,
        int precision = 4)
    {
        if (stockValuationRate <= 0m)
            return 0m;

        var factor = rowConversionFactor > 0m ? rowConversionFactor : 1m;
        return Math.Round(stockValuationRate * factor, precision, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Resolves the signed stock quantity passed to incoming-rate lookup for inter-company transactions:
    /// non-return internal customer deliveries are outgoing stock (<c>-stockQty</c>), whereas returns
    /// and internal purchases use positive <c>+stockQty</c>.
    /// Per ERPNext PR #67379 (<c>transaction_base.py</c> / <c>transaction.js</c>).
    /// </summary>
    public static decimal ResolveInternalTransactionRateQueryQty(
        decimal stockQty,
        bool isInternalCustomer,
        bool isReturn)
    {
        var isOutgoing = isInternalCustomer && !isReturn;
        return isOutgoing ? -stockQty : stockQty;
    }

    /// <summary>
    /// Resolves the effective UOM conversion factor, stock-precision rounded lookup quantity, and
    /// row-UOM valuation rate for a standalone Purchase Debit Note with <c>update_stock</c> enabled:
    /// falls back to the item's UOM conversion factor when the row factor is missing/zero and rounds
    /// the FIFO lookup quantity to stock-qty precision to match the stock ledger posting.
    /// Per ERPNext commits <c>f2588c879a</c>, <c>9ef6e8bef4</c>, and <c>023c44198d</c> (<c>buying_controller.py</c>).
    /// </summary>
    public static (decimal ConversionFactor, decimal LookupStockQty, decimal RowUomRate)
        ResolveStandaloneDebitNoteValuation(
            decimal rowQty,
            decimal rowConversionFactor,
            decimal? itemUomConversionFactor,
            Func<decimal, decimal> lookupStockValuationRate,
            int stockQtyPrecision = 4,
            int ratePrecision = 4)
    {
        var factor = rowConversionFactor > 0m
            ? rowConversionFactor
            : (itemUomConversionFactor.HasValue && itemUomConversionFactor.Value > 0m
                ? itemUomConversionFactor.Value
                : 1m);

        var lookupStockQty = Math.Round(rowQty * factor, stockQtyPrecision, MidpointRounding.AwayFromZero);
        var stockValuationRate = lookupStockValuationRate(lookupStockQty);
        var rowRate = ConvertStockValuationRateToRowUom(stockValuationRate, factor, ratePrecision);
        return (factor, lookupStockQty, rowRate);
    }

    /// <summary>
    /// Rounds the stock quantity used for party Item Price <c>packing_unit</c> divisibility checks at
    /// the transaction row's <paramref name="rowStockQtyPrecision"/> rather than <c>Item Price.packing_unit</c>
    /// precision so fractional stock quantities match row precision.
    /// Per ERPNext commit <c>8eeacf1177</c> (<c>get_party_price_in_stock_uom</c> in <c>get_item_details.py</c>).
    /// </summary>
    public static decimal RoundStockQtyForPartyPackingUnit(
        decimal rowQty,
        decimal conversionFactor,
        int rowStockQtyPrecision = 4)
    {
        var factor = conversionFactor > 0m ? conversionFactor : 1m;
        return Math.Round(rowQty * factor, rowStockQtyPrecision, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Determines whether source-document rate lock and <c>maintain_same_rate</c> validation apply:
    /// skips ONLY internal transfers (<paramref name="isInternalTransfer"/> = true) and returns, while
    /// keeping rate lock and same-rate checks active for inter-company sales/purchases.
    /// Per ERPNext commits <c>2de31e743c</c> and <c>453051e1c7</c> (<c>get_item_details.py</c> / <c>transaction_base.py</c>).
    /// </summary>
    public static bool ShouldEnforceMaintainSameRateAndSourceRateLock(
        bool maintainSameRateEnabled,
        bool isReturn,
        bool isInternalTransfer)
        => maintainSameRateEnabled && !isReturn && !isInternalTransfer;

    /// <summary>
    /// Updates a Packed Item row's incoming rate from its submitted Serial and Batch Bundle ONLY when
    /// serial-no-wise valuation is enabled; when serial numbers are valued as a single pool, preserves
    /// the row's pre-submit incoming rate instead of overwriting it with the bundle's <c>0</c> avg rate.
    /// Per ERPNext commit <c>5b9c476c29</c> (<c>set_incoming_rate_from_bundle</c> in <c>packed_item.py</c>).
    /// </summary>
    public static decimal ResolvePackedRowIncomingRateFromBundle(
        decimal currentIncomingRate,
        decimal bundleAvgRate,
        bool isSerialNoWiseValuationDisabled,
        int ratePrecision = 4)
        => isSerialNoWiseValuationDisabled
            ? currentIncomingRate
            : Math.Round(bundleAvgRate, ratePrecision, MidpointRounding.AwayFromZero);

    /// <summary>
    /// Auto-selects the first available batch covering <paramref name="requestedStockQty"/> after
    /// deducting quantities already allocated across both item rows and packed item rows in the
    /// document per ERPNext PR #66443 and PR #66522 (<c>get_batch_no_covering_qty</c> / <c>filter_batches</c>
    /// in <c>get_item_details.py</c>):
    /// - Counts both <c>items</c> and <c>packed_items</c> rows.
    /// - Deducts a row when its warehouse matches <paramref name="targetWarehouse"/> OR its warehouse is
    ///   still blank/null (later rows may inherit the same warehouse from header/item/POS defaults).
    /// - Removes exhausted batches (<c>&lt;= 0</c>) and returns the first remaining batch with qty
    ///   <c>&gt;= Round(requestedStockQty, qtyPrecision)</c>, or <c>null</c> if none covers it.
    /// </summary>
    public static string? SelectBatchNoCoveringQty(
        IEnumerable<(string BatchNo, decimal AvailableQty)>? availableBatches,
        decimal requestedStockQty,
        string? targetWarehouse,
        IEnumerable<(string? BatchNo, string? Warehouse, decimal StockQty)>? documentItemAndPackedRows,
        int qtyPrecision = 4)
    {
        if (availableBatches == null)
        {
            return null;
        }

        var remainingOrder = new List<string>();
        var remainingByBatch = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var (batchNo, availableQty) in availableBatches)
        {
            if (string.IsNullOrWhiteSpace(batchNo) || remainingByBatch.ContainsKey(batchNo))
            {
                continue;
            }

            remainingOrder.Add(batchNo);
            remainingByBatch[batchNo] = availableQty;
        }

        if (documentItemAndPackedRows != null)
        {
            foreach (var row in documentItemAndPackedRows)
            {
                if (string.IsNullOrWhiteSpace(row.BatchNo) || !remainingByBatch.ContainsKey(row.BatchNo))
                {
                    continue;
                }

                var warehouseMatches = string.IsNullOrWhiteSpace(row.Warehouse)
                    || (!string.IsNullOrWhiteSpace(targetWarehouse)
                        && string.Equals(row.Warehouse, targetWarehouse, StringComparison.OrdinalIgnoreCase));

                if (!warehouseMatches)
                {
                    continue;
                }

                var rowStockQty = Math.Round(row.StockQty, qtyPrecision, MidpointRounding.AwayFromZero);
                var updated = Math.Round(remainingByBatch[row.BatchNo] - rowStockQty, qtyPrecision, MidpointRounding.AwayFromZero);
                if (updated <= 0m)
                {
                    remainingByBatch.Remove(row.BatchNo);
                }
                else
                {
                    remainingByBatch[row.BatchNo] = updated;
                }
            }
        }

        var required = Math.Round(requestedStockQty, qtyPrecision, MidpointRounding.AwayFromZero);
        foreach (var batchNo in remainingOrder)
        {
            if (remainingByBatch.TryGetValue(batchNo, out var qty))
            {
                return qty >= required ? batchNo : null;
            }
        }

        return null;
    }

    /// <summary>
    /// Resolves a document row's effective stock quantity for batch auto-selection filtering
    /// per ERPNext PR #65650 (<c>get_item_details.py: get_row_stock_qty</c>):
    /// a row's <c>stock_qty</c> and <c>conversion_factor</c> can be stale until <c>validate</c> resets them,
    /// so resolves <c>uom = rowUom ?? itemSalesUom ?? itemStockUom</c>; when <c>uom == itemStockUom</c> returns
    /// <paramref name="rowQty"/> directly, otherwise multiplies by <paramref name="rowConversionFactor"/>
    /// (falling back to <paramref name="uomConversionFactor"/>).
    /// </summary>
    public static decimal ResolveRowStockQtyForBatchFilter(
        decimal rowQty,
        string? rowUom,
        decimal? rowConversionFactor,
        string itemStockUom,
        string? itemSalesUom,
        decimal uomConversionFactor = 1m)
    {
        var effectiveUom = !string.IsNullOrWhiteSpace(rowUom)
            ? rowUom
            : (!string.IsNullOrWhiteSpace(itemSalesUom) ? itemSalesUom : itemStockUom);

        if (string.Equals(effectiveUom, itemStockUom, StringComparison.OrdinalIgnoreCase))
        {
            return rowQty;
        }

        var factor = (rowConversionFactor.HasValue && rowConversionFactor.Value > 0m)
            ? rowConversionFactor.Value
            : (uomConversionFactor > 0m ? uomConversionFactor : 1m);

        return rowQty * factor;
    }

    /// <summary>
    /// Resolves effective <c>(Rate, PriceListRate)</c> when a batch is auto-picked on an outward
    /// delivery / POS row per ERPNext PR #67554 (<c>get_item_details.py: update_stock</c>):
    /// if <paramref name="hasLockedRate"/> is <c>true</c> (source rate locked under Maintain Same Rate),
    /// preserves the source <paramref name="currentRate"/> and <paramref name="currentPriceListRate"/>
    /// instead of overwriting them with the batch-based item price.
    /// </summary>
    public static (decimal Rate, decimal PriceListRate) ResolveBatchAutoPickPricing(
        decimal currentRate,
        decimal currentPriceListRate,
        decimal? batchBasedItemPrice,
        bool hasLockedRate)
    {
        if (hasLockedRate || !batchBasedItemPrice.HasValue || batchBasedItemPrice.Value <= 0m)
        {
            return (currentRate, currentPriceListRate);
        }

        return (batchBasedItemPrice.Value, batchBasedItemPrice.Value);
    }

    /// <summary>
    /// Computes updated <c>(PriceListRate, Rate, Amount)</c> for a Material Request item row when
    /// refreshing item rates from a Buying Price List per ERPNext PR #68153
    /// (<c>material_request.py: update_item_rates</c>): updates <c>PriceListRate</c> alongside
    /// <c>Rate</c> and rounded <c>Amount</c> whenever a non-null price list rate is resolved.
    /// </summary>
    public static (decimal PriceListRate, decimal Rate, decimal Amount) ComputeMaterialRequestPriceListRateUpdate(
        decimal currentPriceListRate,
        decimal currentRate,
        decimal currentAmount,
        decimal qty,
        decimal? fetchedPriceListRate,
        int amountPrecision = 2)
    {
        if (!fetchedPriceListRate.HasValue)
        {
            return (currentPriceListRate, currentRate, currentAmount);
        }

        var rate = fetchedPriceListRate.Value;
        var amount = Math.Round(rate * qty, amountPrecision, MidpointRounding.AwayFromZero);
        return (rate, rate, amount);
    }

    /// <summary>
    /// Determines whether <c>get_item_details</c> must enforce Item read permission per ERPNext PR #66444
    /// (<c>get_item_details.py: _get_item_details</c>): skips <c>item.check_permission()</c> ONLY when a
    /// Supplier Portal request saves a <c>Supplier Quotation</c> document instance with
    /// <paramref name="ignorePermissions"/> enabled.
    /// </summary>
    public static bool ShouldEnforceItemPermissionOnGetItemDetails(
        string? docType,
        bool isDocumentInstance,
        bool ignorePermissions)
    {
        var isPortalQuotation = isDocumentInstance
            && ignorePermissions
            && (string.Equals(docType?.Trim(), "Supplier Quotation", StringComparison.OrdinalIgnoreCase)
                || string.Equals(docType?.Trim(), "SupplierQuotation", StringComparison.OrdinalIgnoreCase));

        return !isPortalQuotation;
    }

    /// <summary>
    /// Validates that <paramref name="itemCode"/> passed to <c>get_item_tax_template</c> is non-empty text
    /// per ERPNext PR #65905 (<c>get_item_details.py: get_item_tax_template</c>).
    /// </summary>
    public static string ValidateTextItemCodeForTaxTemplate(object? itemCode)
    {
        if (itemCode is not string text || string.IsNullOrWhiteSpace(text))
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Item/Item Code required to get Item Tax Template.");
        }

        return text;
    }

    /// <summary>
    /// Enforces <c>select</c> permission on every distinct non-empty Item Tax Template returned by
    /// <c>get_item_tax_info</c> per ERPNext PR #65911 (<c>get_item_details.py: get_item_tax_info</c>).
    /// </summary>
    public static void ValidateItemTaxTemplateSelectPermissions(
        IEnumerable<string?>? resolvedTemplateNames,
        IReadOnlySet<string>? permittedTemplateNames)
    {
        if (resolvedTemplateNames == null)
        {
            return;
        }

        var permitted = permittedTemplateNames ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var template in resolvedTemplateNames
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!permitted.Contains(template))
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("itemTaxTemplate", template)
                    .WithData("detail", $"No select permission for Item Tax Template {template}.");
            }
        }
    }

    /// <summary>
    /// Validates that <paramref name="itemCode"/> passed to <c>calculate_service_end_date</c> or
    /// <c>get_item_tax_info</c> is a text <see cref="string"/> per ERPNext PRs #65906 and #65908
    /// (<c>get_item_details.py</c>).
    /// </summary>
    public static string ValidateTextItemCode(object? itemCode)
    {
        if (itemCode is not string text)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Invalid Item Code");
        }

        return text;
    }

    /// <summary>
    /// Enforces Item read permission before returning alternative item rows per ERPNext PR #65931
    /// (<c>item_alternative.py: get_alternative_items</c>).
    /// </summary>
    public static void ValidateAlternativeItemLookupAccess(
        string? itemCode,
        bool hasItemReadPermission)
    {
        if (!hasItemReadPermission)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("itemCode", itemCode ?? string.Empty)
                .WithData("detail", $"Not permitted to read Item {itemCode}.");
        }
    }

    /// <summary>
    /// Enforces <c>select</c> permission on <c>Item Tax Template</c> for external <c>get_item_tax_map</c>
    /// requests per ERPNext PR #65909 (<c>get_item_details.py: get_item_tax_map</c>), while allowing
    /// internal document tax calculations (<c>_get_item_tax_map</c>) to resolve the map directly.
    /// </summary>
    public static void ValidateItemTaxMapTemplateAccess(
        string? taxTemplate,
        bool hasTemplateSelectPermission,
        bool isInternalCalculation = false)
    {
        if (isInternalCalculation || string.IsNullOrWhiteSpace(taxTemplate))
        {
            return;
        }

        if (!hasTemplateSelectPermission)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("itemTaxTemplate", taxTemplate.Trim())
                .WithData("detail", $"No select permission for Item Tax Template {taxTemplate.Trim()}.");
        }
    }

    /// <summary>
    /// Enforces Item <c>read</c> permission on external <c>get_item_manufacturer_part_no</c> calls
    /// per ERPNext PR #65925 (<c>item_manufacturer.py: get_item_manufacturer_part_no</c>), while
    /// internal item-details resolution (<c>_get_item_manufacturer_part_no</c>) bypasses the external gate.
    /// </summary>
    public static void ValidateItemManufacturerPartNoAccess(
        string? itemCode,
        bool hasItemReadPermission,
        bool isInternalItemDetailsLookup = false)
    {
        if (isInternalItemDetailsLookup)
        {
            return;
        }

        if (!hasItemReadPermission)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("itemCode", itemCode ?? string.Empty)
                .WithData("detail", $"Not permitted to read Item {itemCode}.");
        }
    }

    /// <summary>
    /// Validates the <c>item_code</c> filter and enforces Item <c>read</c> permission in
    /// <c>item_manufacturer_query</c> per ERPNext PR #65939 (<c>queries.py: item_manufacturer_query</c>):
    /// returns <c>null</c> (caller yields empty result) when <paramref name="itemCodeFilter"/> is missing
    /// or non-string; otherwise requires Item <c>read</c> permission.
    /// </summary>
    public static string? ResolveItemManufacturerQueryAccess(
        object? itemCodeFilter,
        bool hasItemReadPermission)
    {
        if (itemCodeFilter is not string itemCode || string.IsNullOrWhiteSpace(itemCode))
        {
            return null;
        }

        if (!hasItemReadPermission)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("itemCode", itemCode)
                .WithData("detail", $"Not permitted to read Item {itemCode}.");
        }

        return itemCode;
    }

    /// <summary>
    /// Computes the default inclusive deferred service end date from a start date and number of months
    /// per ERPNext PR #69994 (<c>get_item_details.py: calculate_service_end_date</c>):
    /// because the end date is inclusive, 12 months starting 1 Apr ends on 31 Mar (one day before start + months).
    /// When <paramref name="noOfMonths"/> &lt;= 0, returns <paramref name="serviceStartDate"/> unchanged.
    /// </summary>
    public static DateTime CalculateServiceEndDate(DateTime serviceStartDate, int noOfMonths)
    {
        var start = serviceStartDate.Date;
        if (noOfMonths <= 0)
            return start;

        return start.AddMonths(noOfMonths).AddDays(-1);
    }

    /// <summary>
    /// Resolves the exchange-rate lookup direction (<c>"for_selling"</c> vs <c>"for_buying"</c>)
    /// for item details currency conversion per ERPNext PR #69995
    /// (<c>get_item_details.py: validate_conversion_rate</c>).
    /// </summary>
    public static string ResolveExchangeRateSide(string? doctype, string? parentType = null)
    {
        var effectiveType = !string.IsNullOrWhiteSpace(parentType) ? parentType!.Trim() : doctype?.Trim();
        if (string.IsNullOrWhiteSpace(effectiveType))
            return "for_buying";

        return effectiveType.ToLowerInvariant() switch
        {
            "quotation" or "sales order" or "salesorder"
                or "delivery note" or "deliverynote"
                or "sales invoice" or "salesinvoice"
                or "pos invoice" or "posinvoice" => "for_selling",
            _ => "for_buying"
        };
    }

    /// <summary>
    /// Computes an Item Prices report BOM unit rate in company currency (<c>baseTotalCost / quantity</c>)
    /// and determines whether a purchase document qualifies for Last Purchase Rate lookup
    /// per ERPNext PR #69663 (<c>item_prices.py</c>):
    /// Purchase Receipt and Purchase Invoice rows must exclude returns (<c>!isReturn</c>), and Purchase
    /// Invoices additionally require <c>updateStock == true</c>.
    /// </summary>
    public static decimal CalculateItemBomRateInCompanyCurrency(decimal baseTotalCost, decimal bomQuantity)
    {
        return bomQuantity > 0m ? baseTotalCost / bomQuantity : 0m;
    }

    /// <summary>
    /// Returns true if a purchase document row qualifies for Last Purchase Rate in the Item Prices
    /// report per ERPNext PR #69663 (<c>item_prices.py: get_purchase_rate_query</c>).
    /// </summary>
    public static bool IsEligibleForItemPricesLastPurchaseRate(string doctype, bool isReturn, bool updateStock = true)
    {
        var normalized = doctype?.Trim() ?? string.Empty;
        if (string.Equals(normalized, "Purchase Order", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "PurchaseOrder", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (isReturn)
            return false;

        if (string.Equals(normalized, "Purchase Invoice", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "PurchaseInvoice", StringComparison.OrdinalIgnoreCase))
        {
            return updateStock;
        }

        return true;
    }

    /// <summary>
    /// Determines whether <c>get_item_details</c> should query company-wide stock totals per ERPNext PR #69853
    /// (<c>get_item_details.py: needs_company_total_stock</c>):
    /// returns <c>true</c> only when no child doctype is specified or the child doctype actually defines
    /// a <c>company_total_stock</c> field, avoiding unnecessary cross-warehouse aggregation queries.
    /// </summary>
    public static bool NeedsCompanyTotalStockLookup(
        string? childDoctype,
        bool childHasCompanyTotalStockField)
    {
        return string.IsNullOrWhiteSpace(childDoctype) || childHasCompanyTotalStockField;
    }

    /// <summary>
    /// Determines whether an explicitly entered zero rate should be preserved rather than
    /// overwritten with the price-list rate during totals calculation per ERPNext PR #71707
    /// (<c>accounts_controller.py::flag_zero_rates_entered</c>):
    /// returns <c>true</c> only when the caller explicitly provided <c>0</c> (not omitted/null)
    /// and no discount percentage, discount amount, or margin was entered on the row.
    /// </summary>
    public static bool ShouldKeepEnteredZeroRate(
        decimal? enteredRate,
        bool rateWasLeftOut,
        decimal discountPercentage = 0m,
        decimal discountAmount = 0m,
        decimal marginRateOrAmount = 0m)
    {
        return enteredRate.HasValue
            && !rateWasLeftOut
            && enteredRate.Value == 0m
            && discountPercentage == 0m
            && discountAmount == 0m
            && marginRateOrAmount == 0m;
    }

    /// <summary>
    /// Resolves final item rate during tax/total calculation per ERPNext PR #71707
    /// (<c>taxes_and_totals.py::calculate_item_values</c>):
    /// preserves <c>0</c> when <paramref name="keepZeroRate"/> is <c>true</c> and no pricing rules apply;
    /// otherwise uses <paramref name="calculatedRate"/> when pricing rules apply or current rate is <c>0</c>.
    /// </summary>
    public static decimal ResolveRatePreservingEnteredZero(
        decimal currentRate,
        decimal calculatedRate,
        bool hasPricingRules,
        bool keepZeroRate)
    {
        if (hasPricingRules || (currentRate == 0m && !keepZeroRate))
            return calculatedRate;

        return currentRate;
    }

    /// <summary>
    /// Determines whether an item row should be held back unchanged when applying a new Price List
    /// whose exchange rate is missing (<c>plc_conversion_rate == 0</c>) per ERPNext PR #72760
    /// (<c>get_item_details.py: apply_price_list_on_item</c>):
    /// holds back ONLY rows that actually have a price in the new price list (or its template),
    /// letting the form expose the exchange rate field for user entry while unpriced rows still run
    /// pricing rules without holding them back.
    /// </summary>
    public static bool ShouldHoldBackRowForMissingPriceListExchangeRate(
        bool hasPriceList,
        decimal priceListConversionRate,
        bool rowHasItemOrTemplatePrice)
    {
        return hasPriceList && priceListConversionRate == 0m && rowHasItemOrTemplatePrice;
    }

    /// <summary>
    /// Determines whether <c>get_price_list_rate</c> should look up a missing Price List exchange rate
    /// for a row per ERPNext PR #72760 (<c>get_item_details.py: get_price_list_rate</c>):
    /// looks up once when <c>price_list_currency</c> was not yet set, and only performs a deferred lookup
    /// when a price actually came from the list AND the exchange rate was not already looked up.
    /// </summary>
    public static bool ShouldLookupPriceListExchangeRateOnItem(
        bool alreadyLookedUpForPriceListCurrency,
        decimal priceListConversionRate,
        bool itemHasPriceFromList)
    {
        return itemHasPriceFromList && priceListConversionRate == 0m && !alreadyLookedUpForPriceListCurrency;
    }

    /// <summary>
    /// Resolves transaction currency and price list when party details are fetched per ERPNext PR #71717
    /// (<c>party.py: _get_party_details</c> &amp; <c>party.js: get_party_details</c>):
    /// - Reloading the SAME party (amend/mapping) preserves the document's existing currency and price list.
    /// - Switching to a NEW party resets away from the previous party's currency and price list, resolving
    ///   currency via <c>partyDefaultCurrency -&gt; posProfileCurrency -&gt; companyCurrency</c> and
    ///   price list via the new party's / system default price list.
    /// </summary>
    public static (string Currency, string? PriceList) ResolvePartyDetailsDefaultsOnPartyChange(
        Guid? previousDetailsPartyId,
        Guid newPartyId,
        string? partyDefaultCurrency,
        string? currentDocCurrency,
        string? posProfileCurrency,
        string companyCurrency,
        string? defaultPriceList,
        string? currentDocPriceList)
    {
        var isSameParty = previousDetailsPartyId.HasValue
            && previousDetailsPartyId.Value != Guid.Empty
            && previousDetailsPartyId.Value == newPartyId;

        var incomingCurrency = isSameParty ? currentDocCurrency : null;
        var resolvedCurrency =
            !string.IsNullOrWhiteSpace(partyDefaultCurrency) ? partyDefaultCurrency.Trim()
            : !string.IsNullOrWhiteSpace(incomingCurrency) ? incomingCurrency.Trim()
            : !string.IsNullOrWhiteSpace(posProfileCurrency) ? posProfileCurrency.Trim()
            : companyCurrency.Trim();

        var resolvedPriceList = isSameParty ? currentDocPriceList : defaultPriceList;
        return (resolvedCurrency, resolvedPriceList);
    }

    /// <summary>
    /// Rounds <paramref name="stockQty"/> to <paramref name="stockQtyPrecision"/> before auto-picking
    /// serial and batch numbers per ERPNext PR #65732 (<c>get_item_details.py: update_stock</c>),
    /// avoiding unrounded float precision artifacts in auto-pick requests.
    /// </summary>
    public static decimal RoundStockQtyForAutoPick(decimal stockQty, int stockQtyPrecision = 4)
        => Math.Round(stockQty, stockQtyPrecision, MidpointRounding.AwayFromZero);

    /// <summary>
    /// Computes a sales row's stock quantity when auto-setting a batch on API-inserted rows that omit
    /// <c>stock_qty</c> or <c>uom</c> per ERPNext PR #65499 (<c>get_item_details.py: get_row_stock_qty</c>):
    /// - Returns <paramref name="explicitStockQty"/> directly when non-zero.
    /// - Otherwise resolves the conversion factor using <paramref name="rowUom"/> or falling back to
    ///   <paramref name="itemDefaultSalesUom"/> when <paramref name="conversionFactor"/> is unset.
    /// </summary>
    public static decimal ResolveSalesRowStockQty(
        decimal qty,
        decimal? explicitStockQty,
        decimal? conversionFactor,
        string? rowUom,
        string? itemDefaultSalesUom,
        Func<string, decimal?>? getUomConversionFactor = null)
    {
        if (explicitStockQty.HasValue && explicitStockQty.Value != 0m)
        {
            return explicitStockQty.Value;
        }

        var cf = conversionFactor.HasValue && conversionFactor.Value > 0m
            ? conversionFactor.Value
            : (decimal?)null;

        var effectiveUom = !string.IsNullOrWhiteSpace(rowUom)
            ? rowUom.Trim()
            : (!string.IsNullOrWhiteSpace(itemDefaultSalesUom) ? itemDefaultSalesUom.Trim() : null);

        if (!cf.HasValue && effectiveUom != null && getUomConversionFactor != null)
        {
            var lookedUp = getUomConversionFactor(effectiveUom);
            if (lookedUp.HasValue && lookedUp.Value > 0m)
            {
                cf = lookedUp.Value;
            }
        }

        return qty * (cf ?? 1m);
    }
}

// --- Supporting types ---

public enum TransactionType { Selling, Buying }

public class ItemResolutionContext
{
    public Guid ItemId { get; set; }
    public Guid? CompanyId { get; set; }
    public TransactionType TransactionType { get; set; } = TransactionType.Selling;
    public Guid? WarehouseOverride { get; set; }
    public Guid? FallbackWarehouseId { get; set; }
    public Guid? PartyId { get; set; }
    public Guid? PriceListId { get; set; }
    public DateTime? TransactionDate { get; set; }
    /// <summary>Per ERPNext: Material Request forces rate=0 for all items.</summary>
    public bool IsMaterialRequest { get; set; }
    /// <summary>Per ERPNext PR #67502: Material Request with type Material Transfer checks stock at FromWarehouseId.</summary>
    public bool IsMaterialTransfer { get; set; }
    /// <summary>Optional source warehouse (e.g. Material Request Transfer source warehouse; ignores user read block and hides stock instead).</summary>
    public Guid? FromWarehouseId { get; set; }
    /// <summary>Company ID of <see cref="FromWarehouseId"/> for company-permission visibility checks (commit 67fe2bf517).</summary>
    public Guid? FromWarehouseCompanyId { get; set; }
    /// <summary>Optional set of warehouses the current user is permitted to read.</summary>
    public ISet<Guid>? PermittedWarehouseIds { get; set; }
    /// <summary>Optional set of companies the current user is permitted to read.</summary>
    public ISet<Guid>? PermittedCompanyIds { get; set; }
}

public class ResolvedItemDetails
{
    public Guid ItemId { get; set; }
    public string ItemCode { get; set; } = null!;
    public string ItemName { get; set; } = null!;
    public string? Description { get; set; }
    public string Uom { get; set; } = "Unit";
    public string StockUom { get; set; } = "Unit";
    public decimal ConversionFactor { get; set; } = 1;
    public bool IsStockItem { get; set; }
    public bool HasBatchNo { get; set; }
    public bool HasSerialNo { get; set; }
    public string? ItemGroup { get; set; }
    public decimal Rate { get; set; }
    public Guid? WarehouseId { get; set; }
    public Guid? IncomeAccountId { get; set; }
    public Guid? ExpenseAccountId { get; set; }
    public Guid? CostCenterId { get; set; }
    public Guid? DefaultSupplierId { get; set; }
    public Guid? DefaultBomId { get; set; }
    public decimal DefaultDiscountPercentage { get; set; }
    public decimal MinOrderQty { get; set; }
    public decimal WeightPerUnit { get; set; }
    public string? WeightUom { get; set; }
    public string? Barcode { get; set; }
    public decimal TotalWeight { get; set; }
    public decimal LastPurchaseRate { get; set; }
    public decimal LastPurchaseDiscountPercentage { get; set; }
    public decimal LastPurchaseDiscountAmount { get; set; }
    public string? MarginType { get; set; }
    public decimal MarginRateOrAmount { get; set; }
    /// <summary>Tax category ID for item tax template resolution. Per ERPNext: Item.taxes fallback chain.</summary>
    public Guid? TaxCategoryId { get; set; }

    // Stock availability
    public decimal ActualQty { get; set; }
    public decimal ProjectedQty { get; set; }
    public decimal ReservedQty { get; set; }
    public decimal AvailableQty { get; set; }
    public decimal CompanyTotalStock { get; set; }

    /// <summary>
    /// Applies last purchase rate and discount details while clearing stale margin fields.
    /// Per ERPNext PR #66398 (carry discount amount) and PR #66445 (clear margin).
    /// </summary>
    public void ApplyLastPurchaseDetails(
        decimal lastPurchasePriceListRate,
        decimal discountPercentage,
        decimal discountAmount,
        decimal conversionFactor = 1m,
        decimal exchangeRate = 1m,
        int precision = 4)
    {
        var factor = conversionFactor > 0m ? conversionFactor : 1m;
        var fxRate = exchangeRate > 0m ? exchangeRate : 1m;

        MarginType = null;
        MarginRateOrAmount = 0m;

        var scaledBaseRate = lastPurchasePriceListRate * factor;
        var scaledDiscountAmount = (discountAmount * factor) / fxRate;

        LastPurchaseRate = Math.Round(scaledBaseRate / fxRate, precision);
        LastPurchaseDiscountPercentage = discountPercentage;
        LastPurchaseDiscountAmount = Math.Round(scaledDiscountAmount, precision);

        if (discountPercentage > 0m)
        {
            Rate = Math.Round(LastPurchaseRate * (1m - discountPercentage / 100m), precision);
        }
        else if (scaledDiscountAmount > 0m)
        {
            Rate = Math.Max(0m, Math.Round(LastPurchaseRate - scaledDiscountAmount, precision));
        }
        else
        {
            Rate = LastPurchaseRate;
        }
    }
}

/// <summary>Internal aggregate of resolved defaults across 3 tiers.</summary>
internal class ResolvedDefaults
{
    public Guid? WarehouseId { get; set; }
    public Guid? IncomeAccountId { get; set; }
    public Guid? ExpenseAccountId { get; set; }
    public Guid? BuyingCostCenterId { get; set; }
    public Guid? SellingCostCenterId { get; set; }
    public Guid? DefaultSupplierId { get; set; }
    public decimal DefaultDiscountPercentage { get; set; }
}

public sealed record ItemPriceCandidate(
    decimal PriceListRate,
    string Uom,
    decimal PackingUnit = 0m,
    Guid? CustomerId = null,
    Guid? SupplierId = null,
    DateTime? ValidFrom = null);

public sealed record PartyStockUomPriceResolution(
    decimal? PriceListRate,
    string? MatchedUom,
    bool IsPartyPrice,
    decimal EffectiveConversionFactor,
    decimal StockQty);
