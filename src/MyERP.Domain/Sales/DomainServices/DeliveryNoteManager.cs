using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Sales.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Sales.DomainServices;

/// <summary>
/// Domain service for Delivery Note business rules.
/// Validates return documents, over-delivery against SO, and cancel guards.
/// Mirrors PurchaseReceiptManager for purchasing parity.
/// </summary>
public class DeliveryNoteManager : DomainService
{
    private readonly IRepository<DeliveryNote, Guid> _dnRepository;
    private readonly IRepository<SalesOrder, Guid> _orderRepository;
    private readonly IRepository<Company, Guid> _companyRepository;
    private readonly IRepository<Item, Guid> _itemRepository;
    private readonly IRepository<Uom, Guid>? _uomRepository;
    private readonly SerialNoValidationService? _serialNoValidationService;
    private readonly ProductBundleDecompositionService? _bundleDecompositionService;

    public DeliveryNoteManager(
        IRepository<DeliveryNote, Guid> dnRepository,
        IRepository<SalesOrder, Guid> orderRepository,
        IRepository<Company, Guid> companyRepository,
        IRepository<Item, Guid> itemRepository,
        IRepository<Uom, Guid>? uomRepository = null,
        SerialNoValidationService? serialNoValidationService = null,
        ProductBundleDecompositionService? bundleDecompositionService = null)
    {
        _dnRepository = dnRepository;
        _orderRepository = orderRepository;
        _companyRepository = companyRepository;
        _itemRepository = itemRepository;
        _uomRepository = uomRepository;
        _serialNoValidationService = serialNoValidationService;
        _bundleDecompositionService = bundleDecompositionService;
    }

    /// <summary>
    /// Validates receipt quantities against the linked Sales Order.
    /// Prevents over-delivery: each DN item qty must not exceed SO item's allowed qty,
    /// including the company's over-delivery tolerance percentage, floored for whole number UOMs (PR #60140).
    /// Per ERPNext StatusUpdater: max_allowed = ordered_qty × (1 + allowance_pct / 100).
    /// Only applies to non-return DNs linked to a SO.
    /// </summary>
    public async Task ValidateAgainstSalesOrderAsync(DeliveryNote dn)
    {
        if (dn.IsReturn || !dn.SalesOrderId.HasValue) return;

        var so = await _orderRepository.GetAsync(dn.SalesOrderId.Value);

        // SO must be in an active fulfillment state
        if (so.Status == Core.DocumentStatus.Cancelled || so.Status == Core.DocumentStatus.Closed)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("documentType", "Sales Order")
                .WithData("status", so.Status.ToString());
        }

        var company = await _companyRepository.GetAsync(dn.CompanyId);
        var allowancePct = company.OverDeliveryReceiptAllowance;

        var uomRepo = _uomRepository ?? LazyServiceProvider?.LazyGetService<IRepository<Uom, Guid>>();
        Dictionary<string, bool> wholeNumberUoms = new(StringComparer.OrdinalIgnoreCase);
        if (uomRepo != null)
        {
            var uomNames = so.Items.Select(i => i.Uom).Distinct().ToList();
            var uomQuery = await uomRepo.GetQueryableAsync();
            wholeNumberUoms = uomQuery
                .Where(u => uomNames.Contains(u.Name))
                .Select(u => new { u.Name, u.MustBeWholeNumber })
                .ToDictionary(u => u.Name, u => u.MustBeWholeNumber, StringComparer.OrdinalIgnoreCase);
        }

        foreach (var dnItem in dn.Items)
        {
            var soItem = dnItem.SalesOrderItemId.HasValue
                ? so.Items.FirstOrDefault(i => i.Id == dnItem.SalesOrderItemId.Value)
                : so.Items.FirstOrDefault(i => i.ItemId == dnItem.ItemId);
            if (soItem == null) continue;

            if (soItem.IsClosed)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Item {dnItem.Description} is closed in Sales Order {so.OrderNumber} and cannot be processed further.");
            }

            var isWhole = wholeNumberUoms.GetValueOrDefault(soItem.Uom, false);
            var maxAllowedTotal = soItem.GetMaxDeliverableQty(allowancePct, isWhole);
            var remainingAllowed = maxAllowedTotal - soItem.DeliveredQty;

            var dnFactor = dnItem.ConversionFactor > 0 ? dnItem.ConversionFactor : 1m;
            var soFactor = soItem.ConversionFactor > 0 ? soItem.ConversionFactor : 1m;
            var dnQtyInSoUom = (dnItem.Quantity * dnFactor) / soFactor;

            if (dnQtyInSoUom > remainingAllowed)
            {
                throw new BusinessException(MyERPDomainErrorCodes.OverDelivery)
                    .WithData("itemName", dnItem.Description)
                    .WithData("orderedQty", soItem.Quantity)
                    .WithData("deliveredQty", soItem.DeliveredQty)
                    .WithData("attemptedQty", dnQtyInSoUom);
            }
        }
    }

    /// <summary>
    /// Validates return DN (goods return from customer) business rules.
    /// Per ERPNext PR #59820 (commit 13ccd6e49f), PR #59816 (commit dc898340dc), and PR #59823 (commit 1623fcde72):
    /// 1. All return rows must reference items delivered in the original DN.
    /// 2. Return quantities across all rows (with or without detail links) must not exceed total delivered qty net of prior returns.
    /// 3. Returns of batch items cannot exceed the quantity delivered from each batch net of prior returns.
    /// 4. Return rates cannot exceed original sale rates (weighted-average valuation exempt).
    /// </summary>
    public async Task ValidateReturnAsync(DeliveryNote returnDN)
    {
        if (!returnDN.IsReturn) return;

        // Returns must have negative quantities and at least one item with negative quantity
        if (returnDN.Items.Any(i => i.Quantity > 0) || !returnDN.Items.Any(i => i.Quantity < 0))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ReturnQtyMustBeNegative)
                .WithData("documentType", "Delivery Note");
        }

        // Must reference an original delivery note or be an allowed external standalone return
        if (!returnDN.ReturnAgainstId.HasValue)
        {
            var company = await _companyRepository.FindAsync(returnDN.CompanyId);
            var isExternalAllowed = company?.AllowCreditNoteWithoutOriginalInvoice == true;

            if (!isExternalAllowed)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ReturnMustReferenceOriginal)
                    .WithData("documentType", "Delivery Note");
            }

            // Validate standalone serial ownership against return customer (PR selling_controller validate_standalone_serial_nos_customer)
            var serialValidation = _serialNoValidationService ?? LazyServiceProvider?.LazyGetService<SerialNoValidationService>();
            if (serialValidation != null)
            {
                var serialIds = returnDN.Items.Where(i => i.SerialNoId.HasValue).Select(i => i.SerialNoId!.Value);
                var bundleIds = returnDN.Items.Where(i => i.SerialAndBatchBundleId.HasValue).Select(i => i.SerialAndBatchBundleId!.Value);
                await serialValidation.ValidateStandaloneReturnCustomerAsync(returnDN.CustomerId, serialIds, bundleIds: bundleIds);
            }

            return;
        }

        var original = await _dnRepository.GetAsync(returnDN.ReturnAgainstId.Value);

        // Validate customer and company match original document (ERPNext PR #48588 / commit e073075834)
        if (original.CustomerId != returnDN.CustomerId || original.CompanyId != returnDN.CompanyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ReturnPartyMismatch)
                .WithData("documentType", "Delivery Note")
                .WithData("returnCustomer", returnDN.CustomerId)
                .WithData("originalCustomer", original.CustomerId);
        }

        // Valid returnable items include original items AND packed Product Bundle components
        // Per ERPNext: individual components of a Product Bundle can be returned separately.
        var bundleService = _bundleDecompositionService ?? LazyServiceProvider?.LazyGetService<ProductBundleDecompositionService>();
        List<DecomposedItem> originalPackedComponents = new();
        if (bundleService != null)
        {
            var origBundleItems = original.Items.Select(i => new BundleTransactionItem(
                i.ItemId,
                Math.Abs(i.Quantity) * (i.ConversionFactor > 0 ? i.ConversionFactor : 1m),
                i.UnitPrice,
                original.WarehouseId,
                i.Id
            )).ToList();
            var decomp = await bundleService.DecomposeTransactionItemsAsync(origBundleItems, isReturn: true);
            originalPackedComponents = decomp.PackedItems;
        }

        var validItemIds = original.Items.Select(i => i.ItemId)
            .Concat(originalPackedComponents.Select(p => p.ComponentItemId))
            .ToHashSet();

        foreach (var returnItem in returnDN.Items)
        {
            if (!validItemIds.Contains(returnItem.ItemId))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ReturnItemNotFoundInOriginal)
                    .WithData("item", returnItem.Description)
                    .WithData("referenceDoc", original.DeliveryNumber);
            }
        }

        // Query prior submitted/posted returns against this same original delivery note
        var dnQuery = await _dnRepository.GetQueryableAsync();
        var priorReturnDocs = dnQuery
            .Where(dn => dn.ReturnAgainstId == original.Id
                && dn.Id != returnDN.Id
                && (dn.Status == Core.DocumentStatus.Submitted || dn.Status == Core.DocumentStatus.Posted))
            .ToList();

        var priorReturns = priorReturnDocs
            .SelectMany(dn => dn.Items)
            .ToList();

        // Seed accumulated return trackers with quantities from prior submitted returns
        var accumulatedReturnedByItem = priorReturns
            .GroupBy(i => i.ItemId)
            .ToDictionary(g => g.Key, g => g.Sum(i => Math.Abs(i.Quantity * (i.ConversionFactor > 0 ? i.ConversionFactor : 1m))));

        // Seed batch-level returns: direct BatchId on DeliveryNoteItem
        var accumulatedReturnedBatchStock = priorReturns
            .Where(i => i.BatchId.HasValue)
            .GroupBy(i => (i.ItemId, i.BatchId!.Value))
            .ToDictionary(g => g.Key, g => g.Sum(i => Math.Abs(i.Quantity * (i.ConversionFactor > 0 ? i.ConversionFactor : 1m))));

        // Seed serial-level tracking: delivered serials vs prior returned serials (ERPNext PR #64590)
        var originalDeliveredSerialIds = original.Items
            .Where(i => i.SerialNoId.HasValue)
            .GroupBy(i => i.ItemId)
            .ToDictionary(g => g.Key, g => g.Select(i => i.SerialNoId!.Value).ToHashSet());

        var priorReturnedSerialIds = priorReturns
            .Where(i => i.SerialNoId.HasValue)
            .Select(i => i.SerialNoId!.Value)
            .ToHashSet();

        var currentReturnSerialIds = new HashSet<Guid>();

        // Also check if SerialAndBatchBundle exists in LazyServiceProvider
        var bundleRepo = LazyServiceProvider?.LazyGetService<IRepository<SerialAndBatchBundle, Guid>>();
        var originalBundleBatches = new Dictionary<(Guid ItemId, Guid BatchId), decimal>();
        var priorBundleReturnedBatches = new Dictionary<(Guid ItemId, Guid BatchId), decimal>();

        if (bundleRepo != null)
        {
            var priorReturnIds = priorReturnDocs.Select(d => d.Id).ToHashSet();
            var bundleQuery = await bundleRepo.GetQueryableAsync();
            var relevantBundles = bundleQuery
                .Where(b => (b.VoucherType == "DeliveryNote" || b.VoucherType == "Delivery Note")
                    && (b.VoucherId == original.Id || priorReturnIds.Contains(b.VoucherId))
                    && !b.IsCancelled)
                .ToList();

            foreach (var bundle in relevantBundles)
            {
                var isOrig = bundle.VoucherId == original.Id;
                foreach (var entry in bundle.Entries.Where(e => e.BatchId.HasValue))
                {
                    var key = (bundle.ItemId, entry.BatchId!.Value);
                    var entryQty = Math.Abs(entry.Qty);
                    if (isOrig)
                    {
                        originalBundleBatches[key] = originalBundleBatches.GetValueOrDefault(key, 0m) + entryQty;
                    }
                    else
                    {
                        priorBundleReturnedBatches[key] = priorBundleReturnedBatches.GetValueOrDefault(key, 0m) + entryQty;
                    }
                }
            }

            foreach (var kvp in priorBundleReturnedBatches)
            {
                accumulatedReturnedBatchStock[kvp.Key] = accumulatedReturnedBatchStock.GetValueOrDefault(kvp.Key, 0m) + kvp.Value;
            }
        }

        if (priorReturns.Count > 0 && bundleService != null)
        {
            var priorBundleItems = priorReturns.Select(i => new BundleTransactionItem(
                i.ItemId,
                Math.Abs(i.Quantity) * (i.ConversionFactor > 0 ? i.ConversionFactor : 1m),
                i.UnitPrice,
                null,
                i.Id
            )).ToList();
            var priorDecomp = await bundleService.DecomposeTransactionItemsAsync(priorBundleItems, isReturn: true);
            foreach (var p in priorDecomp.PackedItems)
            {
                accumulatedReturnedByItem[p.ComponentItemId] = accumulatedReturnedByItem.GetValueOrDefault(p.ComponentItemId, 0m) + Math.Abs(p.Qty);
            }
        }

        foreach (var returnItem in returnDN.Items)
        {
            var returnFactor = returnItem.ConversionFactor > 0 ? returnItem.ConversionFactor : 1m;
            // PR #59823: calculate current return stock qty directly from current qty & factor
            var returnStockQty = Math.Abs(returnItem.Quantity) * returnFactor;

            // Total delivered stock qty for this item across all original rows (PR #59820)
            // or from decomposed bundle components if returning bundle children individually
            decimal originalItemStockQty;
            var origMatchingRows = original.Items.Where(i => i.ItemId == returnItem.ItemId).ToList();
            if (origMatchingRows.Count > 0)
            {
                originalItemStockQty = origMatchingRows.Sum(i => i.Quantity * (i.ConversionFactor > 0 ? i.ConversionFactor : 1m));
            }
            else
            {
                originalItemStockQty = originalPackedComponents
                    .Where(p => p.ComponentItemId == returnItem.ItemId)
                    .Sum(p => p.Qty);
            }

            var alreadyReturnedStock = accumulatedReturnedByItem.GetValueOrDefault(returnItem.ItemId, 0m);
            var maxReturnableStock = originalItemStockQty - alreadyReturnedStock;

            if (returnStockQty > maxReturnableStock + 0.0000001m)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ReturnQtyExceedsOriginal)
                    .WithData("itemName", returnItem.Description)
                    .WithData("originalQty", originalItemStockQty / returnFactor)
                    .WithData("alreadyReturned", alreadyReturnedStock / returnFactor)
                    .WithData("returnQty", Math.Abs(returnItem.Quantity));
            }

            // Accumulate returned qty for this item so multiple rows in this same return document are bounded (PR #59820)
            accumulatedReturnedByItem[returnItem.ItemId] = alreadyReturnedStock + returnStockQty;

            // Batch validation: limit sales returns to qty delivered from each batch (PR #59816)
            if (returnItem.BatchId.HasValue)
            {
                var batchKey = (returnItem.ItemId, returnItem.BatchId.Value);

                // Delivered batch qty from original DN items + bundles
                var originalDeliveredBatchStock = original.Items
                    .Where(i => i.ItemId == returnItem.ItemId && i.BatchId == returnItem.BatchId.Value)
                    .Sum(i => i.Quantity * (i.ConversionFactor > 0 ? i.ConversionFactor : 1m))
                    + originalBundleBatches.GetValueOrDefault(batchKey, 0m);

                var alreadyReturnedBatchStock = accumulatedReturnedBatchStock.GetValueOrDefault(batchKey, 0m);
                var remainingBatchStock = originalDeliveredBatchStock - alreadyReturnedBatchStock;

                if (returnStockQty > remainingBatchStock + 0.0000001m)
                {
                    var batchRepo = LazyServiceProvider?.LazyGetService<IRepository<Batch, Guid>>();
                    var batch = batchRepo != null ? await batchRepo.FindAsync(returnItem.BatchId.Value) : null;
                    var batchNo = batch?.BatchNo ?? returnItem.BatchId.Value.ToString();

                    throw new BusinessException(MyERPDomainErrorCodes.ReturnBatchQtyExceedsDelivered)
                        .WithData("item", returnItem.Description)
                        .WithData("batch", batchNo)
                        .WithData("returnQty", Math.Abs(returnItem.Quantity))
                        .WithData("deliveredQty", Math.Max(0m, remainingBatchStock / returnFactor));
                }

                accumulatedReturnedBatchStock[batchKey] = Math.Round(alreadyReturnedBatchStock + returnStockQty, 6);
            }

            // Serial number validation: ensure serial was delivered on original, not already returned, and not duplicated across rows (ERPNext PR #64590)
            if (returnItem.SerialNoId.HasValue)
            {
                var serialId = returnItem.SerialNoId.Value;
                if (!currentReturnSerialIds.Add(serialId))
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ReturnDuplicateSerialInDocument)
                        .WithData("serialNo", serialId.ToString())
                        .WithData("item", returnItem.Description);
                }

                var deliveredSerials = originalDeliveredSerialIds.GetValueOrDefault(returnItem.ItemId);
                if (deliveredSerials == null || !deliveredSerials.Contains(serialId))
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ReturnSerialNotFoundInOriginal)
                        .WithData("serialNo", serialId.ToString())
                        .WithData("referenceDoc", original.DeliveryNumber);
                }

                if (priorReturnedSerialIds.Contains(serialId))
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ReturnSerialAlreadyReturned)
                        .WithData("serialNo", serialId.ToString())
                        .WithData("item", returnItem.Description);
                }
            }

            // Return rate cannot exceed original sale rate — Moving Average items are exempt
            // (their rate legitimately fluctuates). Per returns-inter-company skill.
            var originalItem = original.Items.FirstOrDefault(i => i.ItemId == returnItem.ItemId);
            if (originalItem != null && returnItem.UnitPrice > originalItem.UnitPrice)
            {
                var item = await _itemRepository.FindAsync(returnItem.ItemId);
                if (item?.ValuationMethod != ValuationMethod.WeightedAverage)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ReturnRateExceedsOriginal)
                        .WithData("item", returnItem.Description)
                        .WithData("returnRate", returnItem.UnitPrice)
                        .WithData("originalRate", originalItem.UnitPrice);
                }
            }
        }
    }

    /// <summary>
    /// Prevents delivering items from sample retention warehouse per ERPNext PR #55613.
    /// </summary>
    public async Task ValidateSampleRetentionWarehouseAsync(DeliveryNote dn)
    {
        if (dn.IsReturn) return;

        var company = await _companyRepository.FindAsync(dn.CompanyId);
        if (company?.SampleRetentionWarehouseId == null) return;

        var sampleWarehouseId = company.SampleRetentionWarehouseId.Value;
        foreach (var item in dn.Items)
        {
            if (item.WarehouseId == sampleWarehouseId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CannotSellFromSampleRetentionWarehouse)
                    .WithData("itemName", item.Description)
                    .WithData("warehouseId", sampleWarehouseId);
            }
        }
    }

    /// <summary>
    /// Computes how much returned quantity on each Delivery Note row is already settled by
    /// over-billing on its linked Sales Order row (so duplicate credit notes are not needed).
    /// Per ERPNext PR #60607 (get_so_overbilled_stock_qty &amp; get_overbilled_qty_of_delivery_rows):
    /// - Over-billed stock qty per SO row is max(0, min(billedStockQty - netDeliveredStockQty, billedAgainstSoDirectlyStockQty)).
    /// - Shares SO over-billed qty chronologically across Delivery Note rows up to each row's uninvoiced returned qty.
    /// </summary>
    public static Dictionary<Guid, decimal> CalculateSettledReturnQtyByDeliveryRow(
        IReadOnlyDictionary<Guid, (decimal TotalBilledStockQty, decimal BilledAgainstSoStockQty, decimal NetDeliveredStockQty)> soBillingSummary,
        IEnumerable<(Guid DeliveryRowId, Guid SalesOrderItemId, decimal Qty, decimal ConversionFactor, decimal InvoicedQty, decimal ReturnedStockQty)> chronologicalDeliveryRows,
        int precision = 4)
    {
        var remainingOverbilled = new Dictionary<Guid, decimal>();
        foreach (var (soItemId, s) in soBillingSummary)
        {
            var overbilled = Math.Round(s.TotalBilledStockQty - s.NetDeliveredStockQty, precision);
            var settledPool = Math.Max(0m, Math.Min(overbilled, s.BilledAgainstSoStockQty));
            if (settledPool > 0m)
            {
                remainingOverbilled[soItemId] = settledPool;
            }
        }

        var result = new Dictionary<Guid, decimal>();
        if (remainingOverbilled.Count == 0)
        {
            return result;
        }

        foreach (var row in chronologicalDeliveryRows)
        {
            if (!remainingOverbilled.TryGetValue(row.SalesOrderItemId, out var availablePool) || availablePool <= 0m)
            {
                continue;
            }

            var factor = row.ConversionFactor > 0m ? row.ConversionFactor : 1m;
            var returnedAbsStock = Math.Abs(row.ReturnedStockQty);
            var uninvoicedStock = Math.Max(0m, (row.Qty - row.InvoicedQty) * factor);
            var uninvoicedReturned = Math.Max(0m, Math.Min(returnedAbsStock, uninvoicedStock));
            var shareStock = Math.Min(uninvoicedReturned, availablePool);

            if (shareStock > 0m)
            {
                remainingOverbilled[row.SalesOrderItemId] = availablePool - shareStock;
                result[row.DeliveryRowId] = Math.Round(shareStock / factor, precision);
            }
        }

        return result;
    }

    /// <summary>
    /// Refuses any Delivery Note or stock-updating Sales Invoice row whose <c>ItemId</c> does not
    /// match the item picked on its referenced Pick List row.
    /// Per ERPNext commit <c>ca335b6613</c> (<c>SellingController.validate_against_pick_list_items</c>).
    /// </summary>
    public static void ValidateDeliveryItemsMatchPickListItems(
        IEnumerable<(int RowNumber, Guid ItemId, Guid? PickListItemId)>? deliveryRows,
        IReadOnlyDictionary<Guid, Guid>? pickedItemIdByPickListItemId)
    {
        if (deliveryRows == null || pickedItemIdByPickListItemId == null)
        {
            return;
        }

        foreach (var row in deliveryRows)
        {
            if (!row.PickListItemId.HasValue || row.PickListItemId.Value == Guid.Empty)
                continue;

            if (pickedItemIdByPickListItemId.TryGetValue(row.PickListItemId.Value, out var pickedItemId)
                && pickedItemId != row.ItemId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("rowNumber", row.RowNumber)
                    .WithData("itemId", row.ItemId)
                    .WithData("pickedItemId", pickedItemId)
                    .WithData("detail", $"Row #{row.RowNumber}: Item does not match the item picked on Pick List row {row.PickListItemId.Value}.");
            }
        }
    }

    /// <summary>
    /// Computes the capped stock quantity a return row (delivery return or receipt return) moves,
    /// signed as <paramref name="returnQty"/> (negative), per ERPNext PR #67207 (<c>StockController.get_return_stock_qty</c>):
    /// - On cancel (<paramref name="isCancelled"/> == true), returns the exact posted return SLE quantity so reversal matches.
    /// - Never moves more stock than the original row moved less its other submitted returns (across all warehouses
    ///   for delivery returns, since a return may go to a different return warehouse).
    /// - Once the return closes out the remaining unrounded quantity of the original row, moves all remaining posted stock.
    /// </summary>
    public static decimal CalculateCappedReturnStockQty(
        decimal returnQty,
        decimal conversionFactor,
        decimal unroundedLeftToReturn,
        decimal postedLeftToReturnStockQty,
        bool isCancelled = false,
        decimal? postedReturnSleQty = null,
        bool isSerialOrBatchBundled = false,
        bool isInternalTransfer = false,
        bool isPackedItem = false,
        int stockQtyPrecision = 4)
    {
        var factor = conversionFactor > 0m ? conversionFactor : 1m;
        var stockQty = Math.Round(returnQty * factor, stockQtyPrecision, MidpointRounding.AwayFromZero);

        if (isSerialOrBatchBundled || isInternalTransfer || isPackedItem)
            return stockQty;

        if (isCancelled)
            return postedReturnSleQty.HasValue && postedReturnSleQty.Value != 0m ? postedReturnSleQty.Value : stockQty;

        var leftPosted = Math.Round(postedLeftToReturnStockQty, stockQtyPrecision, MidpointRounding.AwayFromZero);
        if (leftPosted <= 0m)
            return stockQty;

        var unreturnedAfterThis = Math.Round(
            unroundedLeftToReturn + returnQty * factor,
            stockQtyPrecision,
            MidpointRounding.AwayFromZero);
        if (unreturnedAfterThis <= 0m)
            return -leftPosted;

        return Math.Max(stockQty, -leftPosted);
    }

    /// <summary>
    /// Computes <c>(UnroundedLeft, PostedLeftStockQty)</c> remaining to return for an original row across all
    /// warehouses its delivery and prior returns used (for delivery returns) or the target warehouse only (for stock receipts).
    /// Per ERPNext PR #67207 (<c>StockController.get_row_left_to_return</c>).
    /// </summary>
    public static (decimal UnroundedLeftToReturn, decimal PostedLeftStockQty) CalculateRowLeftToReturn(
        IEnumerable<(Guid RowId, decimal Qty, decimal ConversionFactor, Guid WarehouseId, decimal RejectedQty, Guid? RejectedWarehouseId)>? submittedOriginalAndPriorReturnRows,
        IReadOnlyDictionary<Guid, decimal>? postedSleActualQtyByRowId,
        bool isStockReceipt,
        Guid targetWarehouseId,
        int stockQtyPrecision = 4)
    {
        if (submittedOriginalAndPriorReturnRows == null || postedSleActualQtyByRowId == null)
            return (0m, 0m);

        var rows = submittedOriginalAndPriorReturnRows.ToList();
        if (rows.Count == 0)
            return (0m, 0m);

        var warehouses = isStockReceipt
            ? new HashSet<Guid> { targetWarehouseId }
            : rows.Select(r => r.WarehouseId).ToHashSet();

        decimal unrounded = 0m;
        decimal postedSum = 0m;
        foreach (var row in rows)
        {
            if (!postedSleActualQtyByRowId.TryGetValue(row.RowId, out var sleQty))
                continue; // moved no stock (e.g. debit/credit note without Update Stock)

            var factor = row.ConversionFactor > 0m ? row.ConversionFactor : 1m;
            if (warehouses.Contains(row.WarehouseId))
                unrounded += row.Qty * factor;
            if (row.RejectedWarehouseId.HasValue && warehouses.Contains(row.RejectedWarehouseId.Value))
                unrounded += row.RejectedQty * factor;

            postedSum += sleQty;
        }

        // Stock receipts post positive SLEs (sign +1); deliveries post negative SLEs (sign -1)
        var sign = isStockReceipt ? 1m : -1m;
        var postedLeft = Math.Round(postedSum * sign, stockQtyPrecision, MidpointRounding.AwayFromZero);
        return (unrounded, postedLeft);
    }

    /// <summary>
    /// Computes stock quantities taken by each row of a split return document against the same original row,
    /// processing earlier rows of the current return in table order per ERPNext PR #69324
    /// (<c>StockController.get_return_stock_qty</c>, <c>take_from_row_left_to_return</c>,
    /// <c>get_row_left_to_return</c>, and <c>SellingController.posts_stock_ledger_entry</c>):
    /// - On cancel, returns the exact posted SLE qty (0 if the row posted nothing).
    /// - If the original row posted no SLE in the target warehouse(s), returns unconstrained rounded stock qty.
    /// - Skips rows from non-stock-updating documents (<c>UpdateStock == false</c>).
    /// - Earlier rows of this same return that post an SLE (<c>IsStockItem &amp;&amp; RoundedStockQty != 0</c>)
    ///   deduct from <c>left</c>; rows that post nothing take 0 from <c>PostedLeftStockQty</c> while still
    ///   advancing <c>UnroundedLeftToReturn</c>.
    /// </summary>
    public static List<decimal> CalculateSplitReturnStockQuantities(
        Guid originalRowId,
        IReadOnlyList<ReturnDocumentRowSnapshot> currentReturnRows,
        IEnumerable<SubmittedOriginalOrPriorReturnRow> submittedOriginalAndPriorReturnRows,
        IReadOnlyDictionary<Guid, decimal> postedSleActualQtyByRowId,
        bool isStockReceipt,
        Guid targetWarehouseId,
        bool isCancelled = false,
        IReadOnlyDictionary<Guid, decimal>? postedCurrentReturnSleQtyByRowId = null,
        int stockQtyPrecision = 4)
    {
        var results = new List<decimal>(currentReturnRows.Count);
        var sign = isStockReceipt ? 1m : -1m;

        if (isCancelled)
        {
            foreach (var row in currentReturnRows)
            {
                var posted = postedCurrentReturnSleQtyByRowId != null
                    && postedCurrentReturnSleQtyByRowId.TryGetValue(row.RowId, out var sle)
                    ? sle * sign
                    : 0m;
                results.Add(posted);
            }
            return results;
        }

        var priorRows = submittedOriginalAndPriorReturnRows.ToList();
        var warehouses = isStockReceipt
            ? new HashSet<Guid> { targetWarehouseId }
            : priorRows.Select(r => r.WarehouseId)
                .Concat(currentReturnRows.Select(r => r.WarehouseId))
                .ToHashSet();

        var originalPosted = postedSleActualQtyByRowId.ContainsKey(originalRowId);
        if (!originalPosted)
        {
            foreach (var row in currentReturnRows)
            {
                var factor = row.ConversionFactor > 0m ? row.ConversionFactor : 1m;
                results.Add(Math.Round(row.Qty * factor, stockQtyPrecision, MidpointRounding.AwayFromZero));
            }
            return results;
        }

        decimal unroundedLeft = 0m;
        decimal postedSum = 0m;
        foreach (var d in priorRows)
        {
            if (postedSleActualQtyByRowId.TryGetValue(d.RowId, out var sleQty))
            {
                postedSum += sleQty;
            }

            if (!d.UpdateStock)
                continue;

            var factor = d.ConversionFactor > 0m ? d.ConversionFactor : 1m;
            if (warehouses.Contains(d.WarehouseId))
                unroundedLeft += d.Qty * factor;
            if (d.RejectedWarehouseId.HasValue && warehouses.Contains(d.RejectedWarehouseId.Value))
                unroundedLeft += d.RejectedQty * factor;
        }

        var postedLeft = Math.Max(Math.Round(postedSum * sign, stockQtyPrecision, MidpointRounding.AwayFromZero), 0m);

        foreach (var row in currentReturnRows)
        {
            var factor = row.ConversionFactor > 0m ? row.ConversionFactor : 1m;
            var rawStockQty = Math.Round(row.Qty * factor, stockQtyPrecision, MidpointRounding.AwayFromZero);

            if (!warehouses.Contains(row.WarehouseId))
            {
                results.Add(rawStockQty);
                continue;
            }

            var postsSle = row.IsStockItem && rawStockQty != 0m;
            if (!postsSle)
            {
                // Row posts nothing: takes 0 from posted stock left, but still advances unrounded qty.
                unroundedLeft += row.Qty * factor;
                results.Add(0m);
                continue;
            }

            unroundedLeft += row.Qty * factor;
            decimal taken;
            if (Math.Round(unroundedLeft, stockQtyPrecision, MidpointRounding.AwayFromZero) <= 0m)
            {
                taken = -postedLeft;
            }
            else
            {
                taken = Math.Max(rawStockQty, -postedLeft);
            }

            postedLeft = Math.Round(postedLeft + taken, stockQtyPrecision, MidpointRounding.AwayFromZero);
            results.Add(taken);
        }

        return results;
    }

    /// <summary>
    /// Resolves the quantity passed to incoming-rate lookup on a selling stock row per ERPNext PR #68364
    /// (<c>SellingController.set_incoming_rate</c>):
    /// - For <c>Packed Item</c> rows, uses <paramref name="qty"/> directly (already in stock UOM).
    /// - For normal item rows, falls back <paramref name="stockQty"/> -&gt; <paramref name="actualQty"/> -&gt; <paramref name="qty"/>.
    /// </summary>
    public static decimal ResolveSellingIncomingRateLookupQty(
        bool isPackedItem,
        decimal qty,
        decimal? stockQty,
        decimal? actualQty = null)
    {
        if (isPackedItem)
            return qty;

        if (stockQty.HasValue && stockQty.Value != 0m)
            return stockQty.Value;

        if (actualQty.HasValue && actualQty.Value != 0m)
            return actualQty.Value;

        return qty;
    }

    /// <summary>
    /// Refuses any Delivery Note or update-stock Sales Invoice row referencing a Pick List item row
    /// whose item does not match the item actually picked on that Pick List row per ERPNext PR #67802
    /// (<c>SellingController.validate_against_pick_list_items</c>).
    /// </summary>
    public static void ValidateDeliveryRowsMatchPickedItems(
        IEnumerable<(int RowIdx, Guid? PickListItemId, string? PickListName, string ItemCode)> deliveryRows,
        IReadOnlyDictionary<Guid, string> pickedItemCodeByPickListItemId)
    {
        foreach (var row in deliveryRows)
        {
            if (!row.PickListItemId.HasValue || row.PickListItemId.Value == Guid.Empty)
                continue;

            if (pickedItemCodeByPickListItemId.TryGetValue(row.PickListItemId.Value, out var pickedItemCode)
                && !string.IsNullOrWhiteSpace(pickedItemCode)
                && !string.Equals(row.ItemCode, pickedItemCode, StringComparison.OrdinalIgnoreCase))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("rowIdx", row.RowIdx)
                    .WithData("itemCode", row.ItemCode)
                    .WithData("pickedItemCode", pickedItemCode)
                    .WithData("detail", $"Row #{row.RowIdx}: Item {row.ItemCode} is not the item {pickedItemCode} picked in {row.PickListName}.");
            }
        }
    }

    /// <summary>
    /// Filters submitted return Delivery Notes linked to a Delivery Note, skipping any returns
    /// already updated in the current pass per ERPNext PR #69286
    /// (<c>billing_status.py: update_billing_percentage_of_returns</c>).
    /// </summary>
    public static List<Guid> GetPendingReturnDeliveryNotesToUpdateBilling(
        IEnumerable<Guid>? submittedReturnDeliveryNoteIds,
        IReadOnlySet<Guid>? alreadyUpdatedDeliveryNoteIds)
    {
        if (submittedReturnDeliveryNoteIds == null)
            return new List<Guid>();

        var result = new List<Guid>();
        var seen = new HashSet<Guid>();
        foreach (var id in submittedReturnDeliveryNoteIds)
        {
            if (id == Guid.Empty)
                continue;
            if (alreadyUpdatedDeliveryNoteIds != null && alreadyUpdatedDeliveryNoteIds.Contains(id))
                continue;
            if (seen.Add(id))
                result.Add(id);
        }

        return result;
    }

    /// <summary>
    /// Combines direct Delivery Note invoiced quantities with Sales Order-based FIFO-attributed
    /// invoiced quantities per Delivery Note row per ERPNext PR #68232
    /// (<c>billing_status.py: get_invoiced_qty_of_rows</c> / <c>get_settled_return_qty</c>),
    /// so sales returns deducted on an invoice created from the Sales Order settle just like
    /// returns deducted on an invoice created from the Delivery Note.
    /// </summary>
    public static Dictionary<Guid, decimal> ResolveInvoicedQtyByDeliveryNoteRow(
        IReadOnlyDictionary<Guid, decimal>? directInvoicedQtyByDnRow,
        IReadOnlyDictionary<Guid, decimal>? soAttributedInvoicedQtyByDnRow)
    {
        var merged = new Dictionary<Guid, decimal>();
        if (directInvoicedQtyByDnRow != null)
        {
            foreach (var (dnRowId, qty) in directInvoicedQtyByDnRow)
            {
                merged[dnRowId] = qty;
            }
        }

        if (soAttributedInvoicedQtyByDnRow != null)
        {
            foreach (var (dnRowId, qty) in soAttributedInvoicedQtyByDnRow)
            {
                merged[dnRowId] = qty;
            }
        }

        return merged;
    }

    /// <summary>
    /// Computes the UOM conversion factor used to validate return quantities per ERPNext PR #67697
    /// (<c>sales_and_purchase_return.py: get_return_check_uom_factor</c>):
    /// invoices without <c>Update Stock</c> validate in the row's UOM (<paramref name="conversionFactor"/>),
    /// unlinked Delivery Note item totals validate in stock UOM (<c>1</c>), and all other stock returns
    /// validate in the finer of the row and stock UOMs (<c>min(conversionFactor, 1)</c>).
    /// </summary>
    public static decimal GetReturnCheckUomFactor(
        string? doctype,
        bool isUnlinkedDeliveryNoteTotal,
        bool billsInRowUom,
        decimal conversionFactor)
    {
        var cf = conversionFactor > 0m ? conversionFactor : 1m;
        if (billsInRowUom)
            return cf;

        var normalized = doctype?.Trim() ?? string.Empty;
        if (isUnlinkedDeliveryNoteTotal
            && (string.Equals(normalized, "Delivery Note", StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalized, "DeliveryNote", StringComparison.OrdinalIgnoreCase)))
        {
            return 1m;
        }

        return Math.Min(cf, 1m);
    }

    /// <summary>
    /// Determines whether a return row's UOM can hold <paramref name="stockQty"/> exactly per ERPNext PR #67695
    /// (<c>sales_and_purchase_return.py: fits_in_uom</c>): returns true only when <paramref name="uom"/> is
    /// empty or equals <paramref name="stockUom"/>; does NOT short-circuit on <c>conversionFactor == 1</c> so
    /// whole-number UOMs of factor 1 still reject fractional quantities and map the remainder in stock UOM.
    /// </summary>
    public static bool FitsInReturnUom(
        string? uom,
        string? stockUom,
        decimal conversionFactor,
        decimal stockQty,
        bool mustBeWholeNumber,
        int qtyPrecision = 4)
    {
        if (string.IsNullOrWhiteSpace(uom)
            || string.Equals(uom.Trim(), stockUom?.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var cf = conversionFactor > 0m ? conversionFactor : 1m;
        var qty = Math.Round(stockQty / cf, qtyPrecision, MidpointRounding.AwayFromZero);

        if (mustBeWholeNumber && qty != Math.Truncate(qty))
            return false;

        return Math.Round(qty * cf, qtyPrecision, MidpointRounding.AwayFromZero)
            == Math.Round(stockQty, qtyPrecision, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Validates a return row's rate against the original document's stock UOM rate scaled by the
    /// return row's conversion factor per ERPNext PR #67441 (<c>sales_and_purchase_return.py</c>):
    /// allows returns in a different UOM than the original while blocking over-inflated rates on
    /// non-Moving Average items.
    /// </summary>
    public static void ValidateReturnRatePerStockUom(
        decimal returnRowRate,
        decimal originalStockUomRate,
        decimal returnConversionFactor,
        string? valuationMethod,
        int ratePrecision = 2)
    {
        if (originalStockUomRate <= 0m)
            return;

        var normalizedMethod = valuationMethod?.Trim() ?? string.Empty;
        if (string.Equals(normalizedMethod, "Moving Average", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalizedMethod, "WeightedAverage", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var cf = returnConversionFactor > 0m ? returnConversionFactor : 1m;
        var allowedRate = Math.Round(originalStockUomRate * cf, ratePrecision, MidpointRounding.AwayFromZero);
        var actualRate = Math.Round(returnRowRate, ratePrecision, MidpointRounding.AwayFromZero);

        if (actualRate > allowedRate)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("returnRate", actualRate)
                .WithData("allowedRate", allowedRate)
                .WithData("detail",
                    $"Return rate {actualRate} cannot exceed original rate {allowedRate} in the return UOM.");
        }
    }

    /// <summary>
    /// Validates the <c>Sales Order Required</c> selling setting on Delivery Note rows while exempting
    /// Delivery Returns (<paramref name="isReturn"/> = <c>true</c>) per ERPNext PR #61600
    /// (<c>delivery_note.py: so_required</c>).
    /// </summary>
    public static void ValidateSalesOrderRequiredOnDeliveryNote(
        bool isReturn,
        bool salesOrderRequiredSetting,
        IEnumerable<(int RowIdx, Guid? SalesOrderId)>? items)
    {
        if (isReturn || !salesOrderRequiredSetting || items == null)
        {
            return;
        }

        foreach (var (rowIdx, salesOrderId) in items)
        {
            if (!salesOrderId.HasValue || salesOrderId.Value == Guid.Empty)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("rowIdx", rowIdx)
                    .WithData("detail", $"Row #{rowIdx}: Sales Order is required for creating a Delivery Note.");
            }
        }
    }

    /// <summary>
    /// Selects the latest positive-qty delivery row per Sales Order for the Delayed Order Report
    /// per ERPNext PR #60838 (<c>delayed_order_report.py: get_data</c>): skips return/zero rows
    /// (<c>Qty &lt;= 0</c>) and retains the row with the latest <c>PostingDate</c> per order.
    /// </summary>
    public static IReadOnlyDictionary<Guid, (Guid DeliveryNoteId, DateTime PostingDate, decimal Qty)>
        SelectLatestPositiveDeliveryPerSalesOrder(
            IEnumerable<(Guid SalesOrderId, Guid DeliveryNoteId, DateTime PostingDate, decimal Qty)>? deliveryRows)
    {
        var latest = new Dictionary<Guid, (Guid DeliveryNoteId, DateTime PostingDate, decimal Qty)>();
        if (deliveryRows == null)
        {
            return latest;
        }

        foreach (var row in deliveryRows)
        {
            if (row.Qty <= 0m)
            {
                continue;
            }

            if (!latest.TryGetValue(row.SalesOrderId, out var existing)
                || row.PostingDate.Date > existing.PostingDate.Date)
            {
                latest[row.SalesOrderId] = (row.DeliveryNoteId, row.PostingDate.Date, row.Qty);
            }
        }

        return latest;
    }
}

public sealed record ReturnDocumentRowSnapshot(
    Guid RowId,
    decimal Qty,
    decimal ConversionFactor,
    Guid WarehouseId,
    bool IsStockItem = true);

public sealed record SubmittedOriginalOrPriorReturnRow(
    Guid RowId,
    decimal Qty,
    decimal ConversionFactor,
    Guid WarehouseId,
    decimal RejectedQty = 0m,
    Guid? RejectedWarehouseId = null,
    bool UpdateStock = true);
