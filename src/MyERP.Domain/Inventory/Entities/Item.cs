using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using MyERP.Inventory;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Inventory.Entities;

/// <summary>
/// Item (Product/Service) master data.
/// Maps to ERPNext stock/doctype/item.
/// </summary>
public class Item : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }
    public Guid CompanyId { get; set; }

    public string ItemCode { get; private set; } = null!;
    public string ItemName { get; private set; } = null!;
    public string? Barcode { get; set; }
    public string? Description { get; set; }

    public ItemType ItemType { get; set; }
    public bool IsFixedAsset => ItemType == ItemType.FixedAsset;
    public string? ItemGroup { get; set; }

    /// <summary>Reference to ItemGroup entity (structured hierarchy).</summary>
    public Guid? ItemGroupId { get; set; }

    public string? Brand { get; set; }

    /// <summary>Default unit of measure (e.g., "Unit", "Kg", "Box").</summary>
    public string Uom { get; set; } = "Unit";

    public ValuationMethod ValuationMethod { get; set; } = ValuationMethod.FIFO;

    /// <summary>Standard selling price (default, can be overridden by price lists).</summary>
    public decimal? StandardSellingPrice { get; set; }

    /// <summary>Standard buying price.</summary>
    public decimal? StandardBuyingPrice { get; set; }

    /// <summary>Tax category for SST calculation.</summary>
    public Guid? TaxCategoryId { get; set; }

    /// <summary>Track stock for this item (false for services).</summary>
    public bool MaintainStock { get; set; } = true;

    /// <summary>Alias for MaintainStock matching ERPNext is_stock_item.</summary>
    public bool IsStockItem => MaintainStock;

    /// <summary>Item requires serial number tracking (per-unit identification).</summary>
    public bool HasSerialNo { get; set; }

    /// <summary>
    /// Serial number naming series (e.g., "SN-.#####").
    /// Maps to ERPNext stock/doctype/item/item.json: serial_no_series.
    /// </summary>
    public string? SerialNoSeries { get; set; }

    /// <summary>
    /// When true, each serial number maintains its own distinct valuation rate.
    /// When false, serialized units share the warehouse-level pooled valuation.
    /// Maps to ERPNext stock/doctype/item: use_serial_no_wise_valuation. Default: false.
    /// </summary>
    public bool UseSerialNoWiseValuation { get; set; }

    /// <summary>Item requires batch/lot number tracking.</summary>
    public bool HasBatchNo { get; set; }

    /// <summary>
    /// Automatically create a new batch when inward stock transactions occur for this item.
    /// Maps to ERPNext stock/doctype/item/item.json: create_new_batch.
    /// </summary>
    public bool CreateNewBatch { get; set; }

    /// <summary>
    /// Batch number series prefix (e.g., "BATCH-.#####"). Must end with '#'.
    /// Takes precedence over global Stock Settings batch naming series.
    /// Maps to ERPNext stock/doctype/item/item.json: batch_number_series.
    /// </summary>
    public string? BatchNumberSeries { get; set; }

    /// <summary>
    /// Whether batches for this item have an expiry date.
    /// Maps to ERPNext stock/doctype/item/item.json: has_expiry_date.
    /// </summary>
    public bool HasExpiryDate { get; set; }

    /// <summary>
    /// Shelf life in days. When HasExpiryDate and CreateNewBatch are enabled,
    /// this must be greater than zero to calculate batch expiry date (PR #58911 / commit b2bdeaa672).
    /// Maps to ERPNext stock/doctype/item/item.json: shelf_life_in_days.
    /// </summary>
    public int? ShelfLifeInDays { get; set; }

    /// <summary>
    /// Enable to reserve a sample from each batch for inspection/quality analysis.
    /// Only applicable for batch items. Maps to ERPNext stock/doctype/item/item.json: retain_sample.
    /// </summary>
    public bool RetainSample { get; set; }

    /// <summary>
    /// Maximum sample quantity that can be retained from a batch. Must be > 0 if RetainSample is enabled.
    /// Maps to ERPNext stock/doctype/item/item.json: sample_quantity.
    /// </summary>
    public int SampleQuantity { get; set; }

    /// <summary>Allow negative stock for this specific item (overrides global setting).</summary>
    public bool AllowNegativeStock { get; set; }

    /// <summary>Default income account for sales.</summary>
    public Guid? DefaultIncomeAccountId { get; set; }

    /// <summary>Default expense account for purchases/COGS.</summary>
    public Guid? DefaultExpenseAccountId { get; set; }

    /// <summary>Default inventory/stock asset account (used when Company.EnableItemWiseInventoryAccount is true).</summary>
    public Guid? DefaultInventoryAccountId { get; set; }

    /// <summary>
    /// When true, this item is eligible for sales commission calculations.
    /// Per ERPNext: grant_commission field on Item master (gotcha #6156). Default: true.
    /// </summary>
    public bool GrantCommission { get; set; } = true;

    /// <summary>
    /// Maximum discount percentage allowed for this item in sales transactions.
    /// Per ERPNext: max_discount field on Item master (gotcha #3222). Null = no limit.
    /// </summary>
    public decimal? MaxDiscount { get; set; }

    /// <summary>
    /// Percentage by which over-billing is allowed against a Sales/Purchase Order for this item.
    /// If 0, value from Accounts Settings / Company will be used.
    /// Maps to ERPNext stock/doctype/item: over_billing_allowance (PR #58751).
    /// </summary>
    public decimal OverBillingAllowance { get; set; }

    public bool IsActive { get; set; } = true;

    // Reorder settings
    /// <summary>Minimum stock level that triggers reorder alert/MR creation.</summary>
    public decimal ReorderLevel { get; set; }

    /// <summary>Quantity to order when reorder is triggered.</summary>
    public decimal ReorderQty { get; set; }

    /// <summary>Safety stock buffer (kept above reorder level).</summary>
    public decimal SafetyStock { get; set; }

    /// <summary>Default warehouse for reorder (used in auto-MR creation).</summary>
    public Guid? DefaultWarehouseId { get; set; }

    /// <summary>
    /// Type of Material Request to create when auto-reorder triggers.
    /// Per ERPNext: Purchase (buy from supplier), Transfer (move from another warehouse),
    /// Manufacture (create work order to produce). Default: Purchase.
    /// </summary>
    public MyERP.Purchasing.MaterialRequestType DefaultMaterialRequestType { get; set; }
        = MyERP.Purchasing.MaterialRequestType.Purchase;

    /// <summary>Minimum order quantity for purchasing (hard error if PO qty below this).</summary>
    public decimal MinOrderQty { get; set; }

    /// <summary>Require submitted+accepted Quality Inspection before Purchase Receipt can be submitted.</summary>
    public bool InspectionRequiredBeforePurchase { get; set; }

    /// <summary>Require submitted+accepted Quality Inspection before Delivery Note can be submitted.</summary>
    public bool InspectionRequiredBeforeDelivery { get; set; }

    /// <summary>
    /// When true, this item is restricted to specific companies (per PR #57258/#57352).
    /// Transactions in companies not in the AllowedCompanies list will be blocked.
    /// </summary>
    public bool RestrictToCompanies { get; set; }

    // UOM settings per ERPNext Item master
    /// <summary>Sales UOM (defaults to stock UOM if null). Per ERPNext: sales_uom field.</summary>
    public string? SalesUom { get; set; }

    /// <summary>Purchase UOM (defaults to stock UOM if null). Per ERPNext: purchase_uom field.</summary>
    public string? PurchaseUom { get; set; }

    /// <summary>Weight per unit in weight UOM. Per ERPNext: weight_per_unit field.</summary>
    public decimal WeightPerUnit { get; set; }

    /// <summary>Weight UOM (e.g., "Kg", "Gram"). Per ERPNext: weight_uom field.</summary>
    public string? WeightUom { get; set; }

    /// <summary>Default BOM for manufacturing. Per ERPNext: default_bom field.</summary>
    public Guid? DefaultBomId { get; set; }

    /// <summary>Lead time in days for procurement planning. Per ERPNext: lead_time_days.</summary>
    public int LeadTimeDays { get; set; }

    /// <summary>Customs Tariff Number (HS Code) for export/import declaration.</summary>
    public Guid? CustomsTariffNumberId { get; set; }

    /// <summary>LHDN MyInvois item classification code (001-045, e.g., 022 = Others).</summary>
    public string? LhdnClassificationCode { get; set; }

    /// <summary>Allow alternative/substitute item in transactions.</summary>
    public bool AllowAlternativeItem { get; set; }

    /// <summary>Default item manufacturer.</summary>
    public Guid? DefaultManufacturerId { get; set; }

    /// <summary>Default manufacturer part number.</summary>
    public string? DefaultManufacturerPartNo { get; set; }

    // Variant system
    /// <summary>True if this is a template item that has variants (cannot be used directly in transactions).</summary>
    public bool HasVariants { get; set; }

    /// <summary>For variants: the template item this was created from.</summary>
    public Guid? VariantOfId { get; set; }

    /// <summary>Variant attribute values (only populated for variant items).</summary>
    public ICollection<ItemVariantAttribute> VariantAttributes { get; private set; }
        = new List<ItemVariantAttribute>();

    /// <summary>
    /// Additional barcodes for this item (EAN/UPC/case codes, etc).
    /// The legacy single Barcode field above remains as the primary/default scan code;
    /// this collection supports items with multiple package sizes or barcode standards.
    /// Per ERPNext stock/doctype/item_barcode (child table).
    /// </summary>
    public ICollection<ItemBarcode> Barcodes { get; private set; }
        = new List<ItemBarcode>();

    /// <summary>Preferred/approved suppliers for this item. Per ERPNext stock/doctype/item_supplier (child table).</summary>
    public ICollection<ItemSupplier> Suppliers { get; private set; }
        = new List<ItemSupplier>();

    /// <summary>Customer-specific item codes for this item. Per ERPNext stock/doctype/item_customer_detail (child table).</summary>
    public ICollection<ItemCustomerDetail> CustomerDetails { get; private set; }
        = new List<ItemCustomerDetail>();

    /// <summary>
    /// Per-warehouse reorder level/qty overrides. When a warehouse has a row here, it replaces
    /// the global ReorderLevel/ReorderQty/DefaultMaterialRequestType above for that warehouse.
    /// Per ERPNext stock/doctype/item_reorder (child table).
    /// </summary>
    public ICollection<ItemReorder> Reorders { get; private set; }
        = new List<ItemReorder>();

    protected Item() { }

    public Item(Guid id, Guid companyId, string itemCode, string itemName, ItemType itemType, Guid? tenantId = null)
        : base(id)
    {
        CompanyId = companyId;
        SetItemCode(itemCode);
        SetItemName(itemName);
        ItemType = itemType;
        MaintainStock = itemType == ItemType.Goods;
        TenantId = tenantId;
    }

    public void SetItemCode(string itemCode)
    {
        ItemCode = Check.NotNullOrWhiteSpace(itemCode, nameof(itemCode), ItemConsts.MaxCodeLength);
    }

    public void SetItemName(string itemName)
    {
        ItemName = Check.NotNullOrWhiteSpace(itemName, nameof(itemName), ItemConsts.MaxNameLength);
    }

    /// <summary>
    /// Safely sets the valuation method with SLE-existence guard.
    /// Per DO-NOT: "Allow valuation_method change from Moving Average → FIFO after SLE exists"
    /// Per DO-NOT: "Switch item to/from Standard Cost valuation method after SLE exists (always blocked both directions)"
    /// Exception: FIFO → Moving Average is permitted.
    /// </summary>
    public void SetValuationMethod(ValuationMethod newMethod, bool hasStockLedgerEntries)
    {
        if (newMethod == ValuationMethod) return; // No change

        if (hasStockLedgerEntries)
        {
            // Standard Cost: blocked in both directions when SLE exists
            if (ValuationMethod == ValuationMethod.StandardCost || newMethod == ValuationMethod.StandardCost)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValuationMethodChangeLocked)
                    .WithData("item", ItemCode)
                    .WithData("currentMethod", ValuationMethod.ToString())
                    .WithData("newMethod", newMethod.ToString());
            }

            // MA → FIFO: blocked after SLE exists
            if (ValuationMethod == ValuationMethod.WeightedAverage && newMethod == ValuationMethod.FIFO)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValuationMethodChangeLocked)
                    .WithData("item", ItemCode)
                    .WithData("currentMethod", ValuationMethod.ToString())
                    .WithData("newMethod", newMethod.ToString());
            }

            // FIFO → MA: explicitly allowed (only permitted direction when SLE exists)
        }

        ValuationMethod = newMethod;
    }

    /// <summary>
    /// Validates batch tracking, auto-creation, shelf life, and sample retention rules.
    /// Per ERPNext PR #58911 / commit b2bdeaa672 and stock item doctype invariants.
    /// </summary>
    public void ValidateBatchSettings()
    {
        // Per ERPNext PR #70519: non-stock items cannot carry batch tracking flags;
        // items without serial tracking clear stale serial series.
        if (!MaintainStock)
        {
            HasBatchNo = false;
            CreateNewBatch = false;
        }
        if (!HasSerialNo && !string.IsNullOrWhiteSpace(SerialNoSeries))
        {
            SerialNoSeries = null;
        }

        // PR #58911: shelf life required and > 0 for auto-created expiring batches
        if (HasBatchNo && HasExpiryDate && CreateNewBatch && (!ShelfLifeInDays.HasValue || ShelfLifeInDays.Value <= 0))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ShelfLifeMustBeGreaterThanZero)
                .WithData("item", ItemCode);
        }

        // Batch number series must end with '#' if provided
        if (HasBatchNo && CreateNewBatch && !string.IsNullOrWhiteSpace(BatchNumberSeries) && !BatchNumberSeries.EndsWith("#"))
        {
            throw new BusinessException(MyERPDomainErrorCodes.BatchSeriesMustEndWithHash)
                .WithData("item", ItemCode)
                .WithData("series", BatchNumberSeries);
        }

        // Retain sample is only allowed for batch items
        if (RetainSample && !HasBatchNo)
        {
            throw new BusinessException(MyERPDomainErrorCodes.RetainSampleOnlyForBatchItems)
                .WithData("item", ItemCode);
        }

        // Retain sample requires positive sample quantity
        if (RetainSample && SampleQuantity <= 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.SampleQuantityMustBeGreaterThanZero)
                .WithData("item", ItemCode)
                .WithData("sampleQuantity", SampleQuantity);
        }
    }

    private static readonly HashSet<string> SeriesDateParts = new(StringComparer.Ordinal)
    {
        "YY", "MM", "DD", "YYYY", "JJJ", "WW", "timestamp"
    };

    private static readonly Regex AllowedSeriesCharRegex = new(@"^[\w\- /.#{}]$", RegexOptions.Compiled);
    private static readonly Regex FieldPartRegex = new(@"^\{([^{}]+)\}$", RegexOptions.Compiled);
    private static readonly Regex RunningNumberRegex = new(@"#+", RegexOptions.Compiled);
    private static readonly Regex FieldTokenRegex = new(@"\{([^{}]+)\}", RegexOptions.Compiled);

    private static readonly Dictionary<string, string> SeriesFieldAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["item_code"] = "item",
        ["item"] = "item_code"
    };

    /// <summary>
    /// Validates a Serial No or Batch Number naming series string per ERPNext PR #70230
    /// (<c>item_series.py: ItemSeries.validate</c>):
    /// - Rejects characters outside letters, numbers, spaces, and <c>- / . # { }</c>.
    /// - Requires running numbers (<c>#+</c>) to be separated from text by a dot (<c>.</c>) and allows at most one running number group.
    /// - Requires <c>{field}</c> placeholders to have balanced braces, stand alone between dots, and exist in <paramref name="validFields"/> (if supplied).
    /// - Requires a meaningful prefix (alphanumeric text, date token, or <c>{field}</c>) before the running number.
    /// Returns the trimmed series (or <c>null</c> when blank).
    /// </summary>
    public static string? ValidateSeriesFormat(
        string? series,
        string fieldLabel,
        string targetEntityName,
        IReadOnlySet<string>? validFields = null)
    {
        var trimmed = series?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return null;

        var parts = trimmed.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var problems = new List<string>();

        // 1. Character check
        var invalidChars = trimmed
            .Where(c => !AllowedSeriesCharRegex.IsMatch(c.ToString()))
            .Distinct()
            .OrderBy(c => c)
            .ToList();
        if (invalidChars.Count > 0)
        {
            problems.Add(
                $"It contains {string.Join(", ", invalidChars)}, which cannot be used. Use only letters, numbers, spaces and - / . # {{ }}.");
        }

        // 2. Running number (#) checks
        var numberParts = RunningNumberRegex.Matches(trimmed).Select(m => m.Value).ToList();
        var joinedNumberPart = parts.FirstOrDefault(p => p.Contains('#') && p.Trim('#').Length > 0);
        if (joinedNumberPart != null)
        {
            var suggested = string.Join(".", parts.SelectMany(p =>
                Regex.Split(p, @"(#+)").Where(piece => !string.IsNullOrEmpty(piece))));
            var numToken = RunningNumberRegex.Match(joinedNumberPart).Value;
            problems.Add(
                $"The running number {numToken} must be separated from the text next to it by a dot (.). Write it as {suggested}.");
        }

        if (numberParts.Count > 1)
        {
            problems.Add(
                $"It has more than one running number ({string.Join(", ", numberParts)}), but only the first one is used. Keep only one.");
        }

        // 3. Field placeholder ({field}) checks
        foreach (var part in parts)
        {
            if (!part.Contains('{') && !part.Contains('}'))
                continue;

            if (part.Count(c => c == '{') != part.Count(c => c == '}'))
            {
                problems.Add($"{part} is missing an opening {{ or a closing }}.");
                continue;
            }

            if (!FieldPartRegex.IsMatch(part))
            {
                var suggested = string.Join(".", Regex.Split(part, @"(\{[^{}]+\})").Where(piece => !string.IsNullOrEmpty(piece)));
                problems.Add($"{part} must be on its own between dots, otherwise it is left blank. Write it as {suggested}.");
            }

            if (validFields != null)
            {
                foreach (Match match in FieldTokenRegex.Matches(part))
                {
                    var field = match.Groups[1].Value.Trim();
                    if (validFields.Contains(field))
                        continue;

                    var msg = $"{{{field}}} is not a field of {targetEntityName}, so it would be left blank.";
                    if (SeriesFieldAliases.TryGetValue(field, out var alias) && validFields.Contains(alias))
                    {
                        msg += $" Did you mean {{{alias}}}?";
                    }
                    problems.Add(msg);
                }
            }
        }

        // 4. Meaningful prefix check (only when no syntax issues found)
        if (problems.Count == 0)
        {
            var normalizedParts = numberParts.Count > 0
                ? parts
                : parts.Append("#####").ToArray();
            var numberIndex = Array.FindIndex(normalizedParts, p => p.StartsWith('#'));
            if (numberIndex >= 0)
            {
                var hasMeaningfulPrefix = normalizedParts
                    .Take(numberIndex)
                    .Any(p => SeriesDateParts.Contains(p) || p.StartsWith('{') || p.Any(char.IsLetterOrDigit));

                if (!hasMeaningfulPrefix)
                {
                    var samplePrefix = string.Equals(targetEntityName, "Serial No", StringComparison.OrdinalIgnoreCase)
                        ? "SN-"
                        : "BATCH-";
                    problems.Add(
                        $"There are no letters or numbers before the running number, so every {targetEntityName} would collide. Add a prefix before it, for example {samplePrefix}.{normalizedParts[numberIndex]}.");
                }
            }
        }

        if (problems.Count > 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("field", fieldLabel)
                .WithData("series", trimmed)
                .WithData("detail", $"Invalid {fieldLabel} '{trimmed}': {string.Join(" ", problems)}");
        }

        return trimmed;
    }

    /// <summary>
    /// Validates that deferred revenue/expense month counts are non-negative.
    /// Per ERPNext commits 67cbeeee42 and b1dd2aff0a.
    /// </summary>
    public void ValidateDeferredMonths(int? noOfMonthsRevenue = null, int? noOfMonthsExpense = null)
    {
        if (noOfMonthsRevenue.HasValue && noOfMonthsRevenue.Value < 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", "NoOfMonths")
                .WithData("detail", "No of Months (Revenue) cannot be negative");
        }

        if (noOfMonthsExpense.HasValue && noOfMonthsExpense.Value < 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", "NoOfMonthsExp")
                .WithData("detail", "No of Months (Expense) cannot be negative");
        }
    }

    /// <summary>
    /// Validates serial and batch settings when creating a stock item with positive opening stock.
    /// Maps to ERPNext stock/doctype/item/item.py: validate_opening_stock (PR #60319 / commit 19c81cec44).
    /// </summary>
    public void ValidateOpeningStockSettings(decimal openingStock, string? serialNoSeries = null)
    {
        if (!MaintainStock || openingStock <= 0)
            return;

        var effectiveSerialSeries = serialNoSeries ?? SerialNoSeries;
        if (HasSerialNo && string.IsNullOrWhiteSpace(effectiveSerialSeries))
        {
            throw new BusinessException(MyERPDomainErrorCodes.OpeningStockRequiresSerialNoSeries)
                .WithData("item", ItemCode);
        }

        if (HasBatchNo && !CreateNewBatch)
        {
            throw new BusinessException(MyERPDomainErrorCodes.OpeningStockRequiresCreateNewBatch)
                .WithData("item", ItemCode);
        }
    }

    /// <summary>
    /// Blocks removing a UOM from the Item's UOM conversion table while an Item Price still uses that UOM
    /// per ERPNext commit bbc5b1285f (<c>validate_removed_uoms_not_in_item_price</c> in <c>item.py</c>).
    /// </summary>
    public static void ValidateRemovedUomsNotInItemPrice(
        IEnumerable<string>? previousUoms,
        IEnumerable<string>? currentUoms,
        IEnumerable<(string ItemPriceName, string Uom)>? existingItemPrices)
    {
        if (previousUoms == null || existingItemPrices == null)
        {
            return;
        }

        var currentSet = new HashSet<string>(
            (currentUoms ?? Enumerable.Empty<string>()).Where(u => !string.IsNullOrWhiteSpace(u)),
            StringComparer.OrdinalIgnoreCase);

        var removedUoms = new HashSet<string>(
            previousUoms.Where(u => !string.IsNullOrWhiteSpace(u) && !currentSet.Contains(u)),
            StringComparer.OrdinalIgnoreCase);

        if (removedUoms.Count == 0)
        {
            return;
        }

        foreach (var price in existingItemPrices)
        {
            if (!string.IsNullOrWhiteSpace(price.Uom) && removedUoms.Contains(price.Uom))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"UOM {price.Uom} cannot be removed from the Item as Item Price {price.ItemPriceName} uses it.");
            }
        }
    }

    /// <summary>
    /// Resolves the latest purchase voucher for an Item across Purchase Order, Purchase Receipt,
    /// and Purchase Invoice per ERPNext PR #67432 (<c>item.py: get_last_purchase_details</c>):
    /// - Excludes free item rows (<c>IsFreeItem == true</c>) and internal-supplier documents (<c>IsInternalSupplier == true</c>).
    /// - Picks the candidate with the latest <c>VoucherDate</c>.
    /// - On equal dates, breaks ties in ERPNext priority order: Purchase Order, then Purchase Receipt, then Purchase Invoice.
    /// </summary>
    public static LastPurchaseVoucherCandidate? ResolveLatestPurchaseVoucher(
        IEnumerable<LastPurchaseVoucherCandidate>? candidates)
    {
        if (candidates == null)
        {
            return null;
        }

        static int DocTypePriority(string docType) => docType switch
        {
            "Purchase Order" => 0,
            "Purchase Receipt" => 1,
            "Purchase Invoice" => 2,
            _ => 3
        };

        return candidates
            .Where(c => c.IsSubmitted && !c.IsFreeItem && !c.IsInternalSupplier)
            .OrderByDescending(c => c.VoucherDate.Date)
            .ThenBy(c => DocTypePriority(c.DocType))
            .FirstOrDefault();
    }

    /// <summary>
    /// Validates whether this Item can be merged into <paramref name="target"/> per ERPNext PR #69988
    /// (<c>item.py: validate_properties_before_merge</c>):
    /// requires <see cref="MaintainStock"/>, <see cref="HasSerialNo"/>, and <see cref="HasBatchNo"/> to match,
    /// while allowing merging a standalone item with a variant (does not block on <see cref="HasVariants"/>
    /// or <see cref="VariantOfId"/>).
    /// </summary>
    public void ValidateCanMergeInto(Item target)
    {
        if (target == null)
            throw new ArgumentNullException(nameof(target));

        if (MaintainStock != target.MaintainStock
            || HasSerialNo != target.HasSerialNo
            || HasBatchNo != target.HasBatchNo)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("sourceItem", ItemCode)
                .WithData("targetItem", target.ItemCode)
                .WithData("detail",
                    $"Cannot merge Item '{ItemCode}' into '{target.ItemCode}' because Maintain Stock, Has Serial No, and Has Batch No must match.");
        }
    }

    /// <summary>
    /// Validates that stock-critical fields cannot be altered after stock transactions exist for the item
    /// (ERPNext PR #70519 / <c>item.py: cant_change</c>, adding <c>is_customer_provided_item</c>).
    /// </summary>
    public static void ValidateRestrictedStockFieldsOnExistingTransactions(
        string itemCode,
        bool hasStockTransactions,
        ItemRestrictedFieldSnapshot previous,
        ItemRestrictedFieldSnapshot current)
    {
        if (!hasStockTransactions)
        {
            return;
        }

        var changed = new List<string>();
        if (previous.HasSerialNo != current.HasSerialNo) changed.Add("Has Serial No");
        if (previous.MaintainStock != current.MaintainStock) changed.Add("Maintain Stock");
        if (previous.IsCustomerProvidedItem != current.IsCustomerProvidedItem) changed.Add("Is Customer Provided Item");
        if (previous.ValuationMethod != current.ValuationMethod) changed.Add("Valuation Method");
        if (previous.HasBatchNo != current.HasBatchNo) changed.Add("Has Batch No");

        if (changed.Count > 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("itemCode", itemCode)
                .WithData("fields", string.Join(", ", changed))
                .WithData("detail",
                    $"As there are existing stock transactions for Item '{itemCode}', you can not change the values for {string.Join(", ", changed)}.");
        }
    }

    /// <summary>
    /// Determines whether an Item's linked <c>ItemLeadTime</c> record must be renamed to keep
    /// matching its parent Item code after an Item rename per ERPNext PR #68027
    /// (<c>item.py: after_rename / rename_lead_time</c>).
    /// </summary>
    public static bool ShouldRenameItemLeadTime(string? existingLeadTimeName, string newItemCode)
    {
        if (string.IsNullOrWhiteSpace(existingLeadTimeName) || string.IsNullOrWhiteSpace(newItemCode))
            return false;

        return !string.Equals(existingLeadTimeName.Trim(), newItemCode.Trim(), StringComparison.Ordinal);
    }

    /// <summary>
    /// Enforces that Item Default stock-expense pair accounts (<c>Purchase Expense Account</c>,
    /// <c>Purchase Expense Contra Account</c>, <c>Expenses Added To Stock Account</c>, and
    /// <c>Expenses Added To Stock Contra Account</c>) are denominated in the company's default currency
    /// per ERPNext PR #71772 (<c>item.py: validate_expense_pair_account_currency</c>).
    /// </summary>
    public static void ValidateItemDefaultExpensePairAccountCurrencies(
        int rowIdx,
        string companyCurrency,
        IEnumerable<(string FieldLabel, string? AccountName, string? AccountCurrency)>? expensePairAccounts)
    {
        if (expensePairAccounts == null || string.IsNullOrWhiteSpace(companyCurrency))
        {
            return;
        }

        var expected = companyCurrency.Trim();
        foreach (var (fieldLabel, accountName, accountCurrency) in expensePairAccounts)
        {
            if (string.IsNullOrWhiteSpace(accountName))
            {
                continue;
            }

            if (!string.Equals(accountCurrency?.Trim(), expected, StringComparison.OrdinalIgnoreCase))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("rowIdx", rowIdx)
                    .WithData("fieldLabel", fieldLabel)
                    .WithData("accountName", accountName)
                    .WithData("companyCurrency", expected)
                    .WithData("detail",
                        $"Row #{rowIdx}: {fieldLabel} {accountName} must be in the company currency {expected}.");
            }
        }
    }

    /// <summary>
    /// Prevents removing any UOM from an Item's UOM conversion table while an active Item Price still
    /// references that UOM per ERPNext PR #67693 (<c>item.py: validate_removed_uoms_not_in_item_price</c>).
    /// </summary>
    public static void ValidateRemovedUomsNotInItemPrice(
        IEnumerable<string>? previousUoms,
        IEnumerable<string>? currentUoms,
        IReadOnlyDictionary<string, string>? itemPriceNameByUom)
    {
        if (previousUoms == null || itemPriceNameByUom == null || itemPriceNameByUom.Count == 0)
        {
            return;
        }

        var currentSet = new HashSet<string>(
            (currentUoms ?? Array.Empty<string>())
                .Where(u => !string.IsNullOrWhiteSpace(u))
                .Select(u => u.Trim()),
            StringComparer.OrdinalIgnoreCase);

        foreach (var prev in previousUoms)
        {
            if (string.IsNullOrWhiteSpace(prev)) continue;
            var uom = prev.Trim();
            if (currentSet.Contains(uom)) continue;

            if (itemPriceNameByUom.TryGetValue(uom, out var priceName) && !string.IsNullOrWhiteSpace(priceName))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("uom", uom)
                    .WithData("itemPrice", priceName)
                    .WithData("detail",
                        $"UOM {uom} cannot be removed from the Item as Item Price {priceName} uses it.");
            }
        }
    }

    /// <summary>
    /// Aggregates Item timeline heatmap counts per posting date for the trailing year while excluding
    /// cancelled Stock Ledger Entries per ERPNext PR #61867 (<c>item.py: get_timeline_data</c>).
    /// </summary>
    public static Dictionary<DateTime, int> BuildItemHeatmapActivityCounts(
        IEnumerable<(DateTime PostingDate, bool IsCancelled)>? ledgerEntries,
        DateTime referenceDate)
    {
        var counts = new Dictionary<DateTime, int>();
        if (ledgerEntries == null)
        {
            return counts;
        }

        var cutoff = referenceDate.Date.AddYears(-1);
        foreach (var (postingDate, isCancelled) in ledgerEntries)
        {
            if (isCancelled)
            {
                continue;
            }

            var day = postingDate.Date;
            if (day <= cutoff)
            {
                continue;
            }

            counts[day] = counts.GetValueOrDefault(day, 0) + 1;
        }

        return counts;
    }

    /// <summary>
    /// Disallows negative valuation rates on an Item per ERPNext PR #63996
    /// (<c>item.json: valuation_rate.non_negative = 1</c>).
    /// </summary>
    public static void ValidateNonNegativeValuationRate(decimal? valuationRate)
    {
        if (valuationRate.HasValue && valuationRate.Value < 0m)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("field", "ValuationRate")
                .WithData("value", valuationRate.Value)
                .WithData("detail", "Valuation Rate cannot be negative.");
        }
    }
}

public readonly record struct ItemRestrictedFieldSnapshot(
    bool MaintainStock,
    bool HasSerialNo,
    bool HasBatchNo,
    bool IsCustomerProvidedItem,
    ValuationMethod ValuationMethod);

public sealed record LastPurchaseVoucherCandidate(
    string DocType,
    string VoucherNumber,
    DateTime VoucherDate,
    decimal Rate,
    decimal ConversionFactor,
    bool IsSubmitted = true,
    bool IsFreeItem = false,
    bool IsInternalSupplier = false);
