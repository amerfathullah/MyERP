using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Assets;
using MyERP.Assets.Entities;
using MyERP.Purchasing.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Purchasing.DomainServices;

/// <summary>
/// Domain service for Purchase Receipt business rules.
/// Validates receipt against linked PO, return documents, and dependent cancellation guards.
/// </summary>
public class PurchaseReceiptManager : DomainService
{
    private readonly IRepository<PurchaseOrder, Guid> _poRepository;
    private readonly IRepository<PurchaseReceipt, Guid> _prRepository;
    private readonly IRepository<Tax.Entities.TransactionTaxRow, Guid>? _taxRowRepository;

    public PurchaseReceiptManager(
        IRepository<PurchaseOrder, Guid> poRepository,
        IRepository<PurchaseReceipt, Guid> prRepository)
        : this(poRepository, prRepository, null)
    {
    }

    public PurchaseReceiptManager(
        IRepository<PurchaseOrder, Guid> poRepository,
        IRepository<PurchaseReceipt, Guid> prRepository,
        IRepository<Tax.Entities.TransactionTaxRow, Guid>? taxRowRepository)
    {
        _poRepository = poRepository;
        _prRepository = prRepository;
        _taxRowRepository = taxRowRepository;
    }

    /// <summary>
    /// Mandatory PO linkage: every PR item must reference a Purchase Order.
    /// Per ERPNext stock/doctype/purchase_receipt/purchase_receipt.py → po_required().
    /// Skipped for return receipts.
    /// </summary>
    public static void ValidatePoRequired(PurchaseReceipt receipt, bool poRequired)
    {
        if (!poRequired || receipt.IsReturn) return;

        var unlinkedItem = receipt.Items.FirstOrDefault(i => !i.PurchaseOrderItemId.HasValue);
        if (unlinkedItem != null)
        {
            throw new BusinessException(MyERPDomainErrorCodes.PurchaseOrderLinkRequired)
                .WithData("itemDescription", unlinkedItem.Description);
        }
    }

    /// <summary>
    /// Validates receipt quantities and posting date against the linked Purchase Order.
    /// Prevents over-receipt and temporal ordering violations.
    /// <summary>
    /// Validates linked PO: active status, temporal ordering, and pending receipt limits.
    /// Per ERPNext PR #58126: purchase returns against a Closed PO are allowed (cancelled POs are always blocked).
    /// </summary>
    public async Task ValidateAgainstPurchaseOrderAsync(PurchaseReceipt receipt, decimal overDeliveryReceiptAllowance = 0m)
    {
        var poIds = new HashSet<Guid>();
        if (receipt.PurchaseOrderId.HasValue)
        {
            poIds.Add(receipt.PurchaseOrderId.Value);
        }

        var linkedPoItemIds = receipt.Items
            .Where(i => i.PurchaseOrderItemId.HasValue)
            .Select(i => i.PurchaseOrderItemId!.Value)
            .Distinct()
            .ToList();

        if (linkedPoItemIds.Count > 0)
        {
            var poQuery = await _poRepository.GetQueryableAsync();
            var itemPoIds = poQuery
                .Where(p => p.Items.Any(pi => linkedPoItemIds.Contains(pi.Id)))
                .Select(p => p.Id)
                .ToList();
            foreach (var pid in itemPoIds) poIds.Add(pid);
        }

        if (poIds.Count == 0) return;

        var poList = new List<PurchaseOrder>();
        foreach (var pid in poIds)
        {
            poList.Add(await _poRepository.GetAsync(pid));
        }

        // Validate combinability across multiple Purchase Orders (PR #60510 / commit 77e0c43997)
        if (poList.Count > 1)
        {
            await ValidateCombinablePurchaseOrdersAsync(receipt, poList);
        }

        foreach (var po in poList)
        {
            // PO must be in an active fulfillment state (returns allowed against Closed PO, but blocked against Cancelled)
            if (po.Status == Core.DocumentStatus.Cancelled || (!receipt.IsReturn && po.Status == Core.DocumentStatus.Closed))
            {
                throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                    .WithData("documentType", "Purchase Order")
                    .WithData("status", po.Status.ToString());
            }

            // Return PRs bypass temporal ordering and pending quantity checks against PO
            if (receipt.IsReturn) continue;

            // Temporal ordering: cannot receive before ordering
            if (receipt.PostingDate.Date < po.OrderDate.Date)
            {
                throw new BusinessException(MyERPDomainErrorCodes.PostingDateBeforePODate)
                    .WithData("postingDate", receipt.PostingDate)
                    .WithData("poDate", po.OrderDate)
                    .WithData("poNumber", po.OrderNumber);
            }

            var attemptedByPoItem = new Dictionary<Guid, (PurchaseOrderItem PoItem, decimal Attempted, string Description)>();
            foreach (var prItem in receipt.Items)
            {
                var poItem = prItem.PurchaseOrderItemId.HasValue
                    ? po.Items.FirstOrDefault(i => i.Id == prItem.PurchaseOrderItemId.Value)
                    : (po.Id == receipt.PurchaseOrderId ? po.Items.FirstOrDefault(i => i.ItemId == prItem.ItemId) : null);

                if (poItem != null)
                {
                    if (poItem.IsClosed)
                    {
                        throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                            .WithData("detail", $"Item {prItem.Description} is closed in Purchase Order {po.OrderNumber} and cannot be processed further.");
                    }
                    var prFactor = prItem.ConversionFactor > 0 ? prItem.ConversionFactor : 1m;
                    var poFactor = poItem.ConversionFactor > 0 ? poItem.ConversionFactor : 1m;
                    var attemptedInPoUom = (prItem.Quantity * prFactor) / poFactor;

                    if (attemptedByPoItem.TryGetValue(poItem.Id, out var prior))
                    {
                        attemptedByPoItem[poItem.Id] = (poItem, prior.Attempted + attemptedInPoUom, prior.Description);
                    }
                    else
                    {
                        attemptedByPoItem[poItem.Id] = (poItem, attemptedInPoUom, prItem.Description);
                    }
                }
            }

            foreach (var (_, entry) in attemptedByPoItem)
            {
                var maxAllowed = overDeliveryReceiptAllowance > 0m
                    ? entry.PoItem.GetMaxReceivableQty(overDeliveryReceiptAllowance)
                    : entry.PoItem.Quantity;
                var remainingAllowed = maxAllowed - entry.PoItem.ReceivedQty;
                if (entry.Attempted > remainingAllowed)
                {
                    throw new BusinessException("MyERP:08006")
                        .WithData("itemName", entry.Description)
                        .WithData("orderedQty", entry.PoItem.Quantity)
                        .WithData("receivedQty", entry.PoItem.ReceivedQty)
                        .WithData("attemptedQty", entry.Attempted);
                }
            }
        }
    }

    /// <summary>
    /// Validates asset returns per ERPNext PR #63606 / commit bb1ef484dc:
    /// Allows partial returns of asset purchases as long as the quantity of active (draft or submitted)
    /// assets linked to each purchase row/item does not exceed the remaining quantity kept after this return.
    /// Blocks returns if unlinked submitted assets exist on the original document, or if active asset count
    /// exceeds the kept quantity.
    /// </summary>
    public async Task ValidateAssetReturnAsync(
        PurchaseReceipt returnReceipt,
        IRepository<Asset, Guid> assetRepository)
    {
        if (!returnReceipt.IsReturn || !returnReceipt.ReturnAgainstId.HasValue) return;

        var originalId = returnReceipt.ReturnAgainstId.Value;
        var assetQuery = await assetRepository.GetQueryableAsync();
        var linkedAssets = assetQuery
            .Where(a => a.PurchaseReceiptId == originalId && a.Status != AssetStatus.Cancelled)
            .ToList();

        if (linkedAssets.Count == 0) return;

        var original = await _prRepository.FindAsync(originalId);
        if (original == null) return;

        // If any submitted asset is not linked to an ItemId that exists on original PR,
        // it cannot be attributed to a specific retained quantity (ERPNext PR #63606).
        var unlinkedSubmittedAssets = linkedAssets
            .Where(a => a.Status != AssetStatus.Draft
                && (!a.ItemId.HasValue || !original.Items.Any(oi => oi.ItemId == a.ItemId.Value)))
            .ToList();

        if (unlinkedSubmittedAssets.Count > 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AssetExistsOnReturnDocument)
                .WithData("documentType", "Purchase Receipt")
                .WithData("returnAgainst", returnReceipt.ReturnAgainstId.Value);
        }

        // Query prior submitted/posted returns against this same original purchase receipt
        var prQuery = await _prRepository.GetQueryableAsync();
        var priorReturns = prQuery
            .Where(pr => pr.ReturnAgainstId == originalId
                && pr.Id != returnReceipt.Id
                && (pr.Status == Core.DocumentStatus.Submitted || pr.Status == Core.DocumentStatus.Posted))
            .SelectMany(pr => pr.Items)
            .ToList();

        var priorReturnedByItem = priorReturns
            .GroupBy(i => i.ItemId)
            .ToDictionary(g => g.Key, g => g.Sum(i => Math.Abs(i.Quantity)));

        var currentReturnedByItem = returnReceipt.Items
            .GroupBy(i => i.ItemId)
            .ToDictionary(g => g.Key, g => g.Sum(i => Math.Abs(i.Quantity)));

        foreach (var (itemId, returnQty) in currentReturnedByItem)
        {
            var originalQty = original.Items.Where(i => i.ItemId == itemId).Sum(i => i.Quantity);
            var priorReturned = priorReturnedByItem.GetValueOrDefault(itemId, 0m);
            var keptQty = originalQty - priorReturned - returnQty;

            var activeAssetsForItem = linkedAssets
                .Where(a => a.ItemId == itemId)
                .Sum(a => a.AssetQuantity > 0 ? a.AssetQuantity : 1m);

            if (activeAssetsForItem > keptQty)
            {
                throw new BusinessException(MyERPDomainErrorCodes.AssetExistsOnReturnDocument)
                    .WithData("documentType", "Purchase Receipt")
                    .WithData("returnAgainst", returnReceipt.ReturnAgainstId.Value)
                    .WithData("keptQty", keptQty)
                    .WithData("activeAssetCount", activeAssetsForItem);
            }
        }
    }

    /// <summary>
    /// Validates from_warehouse rules on purchase document items.
    /// (1) from_warehouse cannot equal target warehouse (no-op transfer blocked)
    /// (2) from_warehouse cannot be set on subcontracted documents
    /// </summary>
    public void ValidateFromWarehouse(PurchaseReceipt receipt)
    {
        foreach (var item in receipt.Items)
        {
            if (item.FromWarehouseId.HasValue && item.FromWarehouseId == item.WarehouseId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.FromWarehouseEqualsTargetWarehouse)
                    .WithData("row", item.Description);
            }

            if (item.FromWarehouseId.HasValue && receipt.IsSubcontracted)
            {
                throw new BusinessException(MyERPDomainErrorCodes.FromWarehouseOnSubcontractedDocument)
                    .WithData("row", item.Description);
            }
        }
    }

    /// <summary>
    /// Validates return receipt (goods return to supplier) business rules.
    /// Return qty per item cannot exceed original receipt qty.
    /// </summary>
    public async Task ValidateReturnAsync(PurchaseReceipt returnReceipt)
    {
        if (!returnReceipt.IsReturn || !returnReceipt.ReturnAgainstId.HasValue) return;

        // Must have negative quantities and at least one item with negative quantity or negative rejected quantity (PR #57645 / PR #59280)
        if (returnReceipt.Items.Any(i => i.Quantity > 0 || i.RejectedQty > 0) ||
            !returnReceipt.Items.Any(i => i.Quantity < 0 || i.RejectedQty < 0))
        {
            throw new BusinessException("MyERP:08001")
                .WithData("documentType", "Purchase Receipt");
        }

        var original = await _prRepository.GetAsync(returnReceipt.ReturnAgainstId.Value);

        // Validate supplier and company match original document (ERPNext PR #48588 / commit e073075834)
        if (original.SupplierId != returnReceipt.SupplierId || original.CompanyId != returnReceipt.CompanyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ReturnPartyMismatch)
                .WithData("documentType", "Purchase Receipt")
                .WithData("returnSupplier", returnReceipt.SupplierId)
                .WithData("originalSupplier", original.SupplierId);
        }

        // Query prior submitted/posted returns against this same original purchase receipt
        var prQuery = await _prRepository.GetQueryableAsync();
        var priorReturns = prQuery
            .Where(pr => pr.ReturnAgainstId == original.Id
                && pr.Id != returnReceipt.Id
                && (pr.Status == Core.DocumentStatus.Submitted || pr.Status == Core.DocumentStatus.Posted))
            .SelectMany(pr => pr.Items)
            .ToList();

        var priorReturnedByItem = priorReturns
            .Where(i => !i.ReturnQtyFromRejectedWarehouse)
            .GroupBy(i => i.ItemId)
            .ToDictionary(g => g.Key, g => g.Sum(i => Math.Abs(i.Quantity * (i.ConversionFactor > 0 ? i.ConversionFactor : 1m))));

        var priorReturnedRejectedByItem = priorReturns
            .GroupBy(i => i.ItemId)
            .ToDictionary(g => g.Key, g => g.Sum(i => (Math.Abs(i.RejectedQty) + (i.ReturnQtyFromRejectedWarehouse ? Math.Abs(i.Quantity) : 0m)) * (i.ConversionFactor > 0 ? i.ConversionFactor : 1m)));

        // Validate that all return items exist in the original Purchase Receipt (ERPNext PR #59820)
        var validItemIds = original.Items.Select(i => i.ItemId).ToHashSet();
        foreach (var returnItem in returnReceipt.Items)
        {
            if (!validItemIds.Contains(returnItem.ItemId))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ReturnItemNotFoundInOriginal)
                    .WithData("item", returnItem.Description)
                    .WithData("referenceDoc", original.ReceiptNumber);
            }
        }

        // Return qty per item cannot exceed (original qty - already_returned)
        // Uses stock qty comparison to support different UOM returns (ERPNext commit abf94bc72d, PR #59280).
        var accumulatedReturnedByItem = priorReturnedByItem.ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
        var accumulatedReturnedRejectedByItem = priorReturnedRejectedByItem.ToDictionary(kvp => kvp.Key, kvp => kvp.Value);

        foreach (var returnItem in returnReceipt.Items)
        {
            var returnFactor = returnItem.ConversionFactor > 0 ? returnItem.ConversionFactor : 1m;

            // Validate accepted or rejected-warehouse return (PR #60672 / commit 4cc2ffb2a8)
            if (returnItem.Quantity < 0)
            {
                var returnStockQty = Math.Abs(returnItem.Quantity) * returnFactor;

                if (returnItem.ReturnQtyFromRejectedWarehouse)
                {
                    var originalRejectedStock = original.Items
                        .Where(i => i.ItemId == returnItem.ItemId)
                        .Sum(i => i.RejectedQty * (i.ConversionFactor > 0 ? i.ConversionFactor : 1m));

                    var alreadyReturnedRejected = accumulatedReturnedRejectedByItem.GetValueOrDefault(returnItem.ItemId, 0m);
                    var maxReturnableRejected = originalRejectedStock - alreadyReturnedRejected;

                    if (returnStockQty > maxReturnableRejected + 0.0000001m)
                    {
                        throw new BusinessException("MyERP:08004")
                            .WithData("itemName", returnItem.Description)
                            .WithData("originalQty", originalRejectedStock / returnFactor)
                            .WithData("alreadyReturned", alreadyReturnedRejected / returnFactor)
                            .WithData("returnQty", Math.Abs(returnItem.Quantity));
                    }

                    accumulatedReturnedRejectedByItem[returnItem.ItemId] = alreadyReturnedRejected + returnStockQty;
                }
                else
                {
                    var originalStockQty = original.Items
                        .Where(i => i.ItemId == returnItem.ItemId)
                        .Sum(i => i.Quantity * (i.ConversionFactor > 0 ? i.ConversionFactor : 1m));

                    var alreadyReturnedStock = accumulatedReturnedByItem.GetValueOrDefault(returnItem.ItemId, 0m);
                    var maxReturnableStock = originalStockQty - alreadyReturnedStock;

                    if (returnStockQty > maxReturnableStock + 0.0000001m)
                    {
                        throw new BusinessException("MyERP:08004")
                            .WithData("itemName", returnItem.Description)
                            .WithData("originalQty", originalStockQty / returnFactor)
                            .WithData("alreadyReturned", alreadyReturnedStock / returnFactor)
                            .WithData("returnQty", Math.Abs(returnItem.Quantity));
                    }

                    accumulatedReturnedByItem[returnItem.ItemId] = alreadyReturnedStock + returnStockQty;
                }
            }

            // Validate rejected qty return (PR #59280 / commit b3d55db893)
            if (returnItem.RejectedQty < 0)
            {
                var returnRejectedStock = Math.Abs(returnItem.RejectedQty) * returnFactor;
                var originalRejectedStock = original.Items
                    .Where(i => i.ItemId == returnItem.ItemId)
                    .Sum(i => i.RejectedQty * (i.ConversionFactor > 0 ? i.ConversionFactor : 1m));

                var alreadyReturnedRejected = accumulatedReturnedRejectedByItem.GetValueOrDefault(returnItem.ItemId, 0m);
                var maxReturnableRejected = originalRejectedStock - alreadyReturnedRejected;

                if (returnRejectedStock > maxReturnableRejected + 0.0000001m)
                {
                    throw new BusinessException("MyERP:08004")
                        .WithData("itemName", returnItem.Description)
                        .WithData("originalQty", originalRejectedStock / returnFactor)
                        .WithData("alreadyReturned", alreadyReturnedRejected / returnFactor)
                        .WithData("returnQty", Math.Abs(returnItem.RejectedQty));
                }

                accumulatedReturnedRejectedByItem[returnItem.ItemId] = alreadyReturnedRejected + returnRejectedStock;
            }
        }
    }

    /// <summary>
    /// Validates a PR can be cancelled — blocks if submitted Purchase Invoices reference this receipt.
    /// Per DO-NOT: must cancel children first.
    /// </summary>
    public async Task ValidateCanCancelAsync(
        PurchaseReceipt receipt,
        IRepository<PurchaseInvoice, Guid> piRepository)
    {
        var piQuery = await piRepository.GetQueryableAsync();
        var prItemIds = receipt.Items.Select(i => i.Id).ToList();
        var hasSubmittedPI = piQuery.Any(pi =>
            pi.Items.Any(i => i.PurchaseReceiptItemId.HasValue && prItemIds.Contains(i.PurchaseReceiptItemId.Value))
            && pi.Status != Core.DocumentStatus.Draft
            && pi.Status != Core.DocumentStatus.Cancelled);

        if (hasSubmittedPI)
        {
            throw new BusinessException("MyERP:01010")
                .WithData("documentType", "Purchase Receipt")
                .WithData("dependent", "Purchase Invoice");
        }
    }

    /// <summary>
    /// Validates that items are not duplicated when AllowMultipleItems is disabled in Buying Settings.
    /// Per ERPNext: rows from different purchase orders do not count as duplicates, nor do rows
    /// receiving different rows of a purchase invoice.
    /// </summary>
    public void ValidateDuplicateItems(PurchaseReceipt receipt, bool allowMultipleItems)
    {
        if (allowMultipleItems)
            return;

        var duplicates = receipt.Items
            .GroupBy(i => (i.ItemId, i.PurchaseOrderItemId, i.PurchaseInvoiceItemId))
            .Any(g => g.Count() > 1);

        if (duplicates)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Same item cannot be entered multiple times.");
        }
    }

    /// <summary>
    /// Validates whether multiple Purchase Orders can be combined into a single Purchase Receipt.
    /// Per ERPNext PR #60510 (commit 77e0c43997 / 7fda3d0b4f):
    /// "One Purchase Receipt carries one currency, one set of rate-based taxes and one header discount."
    /// A percentage discount can be shared by orders; an amount discount belongs to its order alone.
    /// Rate-based taxes (plus actual charges if referenced by previous rows) must match across orders.
    /// </summary>
    public async Task ValidateCombinablePurchaseOrdersAsync(PurchaseReceipt receipt, IReadOnlyList<PurchaseOrder> orders)
    {
        if (orders.Count < 2) return;

        // 1. Currency validation: orders must all share the receipt's currency
        var currencies = orders.Select(o => o.CurrencyCode).Distinct().ToList();
        if (currencies.Count > 1 || (receipt != null && orders.Any(o => !string.Equals(o.CurrencyCode, receipt.CurrencyCode, StringComparison.OrdinalIgnoreCase))))
        {
            throw new BusinessException(MyERPDomainErrorCodes.CannotCombinePurchaseOrders)
                .WithData("orders", string.Join(", ", orders.Select(o => o.OrderNumber)))
                .WithData("reason", "Currencies do not match.");
        }

        // 2. Discount terms validation
        // Per ERPNext: an amount discount belongs to its order alone; a percentage discount can be shared.
        var hasAmountDiscount = orders.Any(o => o.DiscountAmount > 0);
        if (hasAmountDiscount)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CannotCombinePurchaseOrders)
                .WithData("orders", string.Join(", ", orders.Select(o => o.OrderNumber)))
                .WithData("reason", "Orders with header discount amounts cannot be combined.");
        }

        var discountTerms = orders.Select(o => o.AdditionalDiscountPercentage > 0
            ? (o.ApplyDiscountOn ?? "Net Total", o.AdditionalDiscountPercentage)
            : ("None", 0m)).Distinct().ToList();

        if (discountTerms.Count > 1)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CannotCombinePurchaseOrders)
                .WithData("orders", string.Join(", ", orders.Select(o => o.OrderNumber)))
                .WithData("reason", "Orders have different discount percentages or discount basis.");
        }

        // 3. Tax terms validation
        if (_taxRowRepository != null)
        {
            var taxQueryable = await _taxRowRepository.GetQueryableAsync();
            var orderIds = orders.Select(o => o.Id).ToList();
            var allTaxes = taxQueryable
                .Where(t => t.ParentType == "PurchaseOrder" && orderIds.Contains(t.ParentId))
                .ToList();

            var taxesByOrder = allTaxes.GroupBy(t => t.ParentId).ToDictionary(g => g.Key, g => g.OrderBy(t => t.RowIndex).ToList());

            var orderTaxSignatures = new List<string>();
            foreach (var order in orders)
            {
                var taxes = taxesByOrder.GetValueOrDefault(order.Id, new List<Tax.Entities.TransactionTaxRow>());
                var hasRowBasedTax = taxes.Any(t => t.ChargeType is "On Previous Row Amount" or "On Previous Row Total");
                var rateBasedTaxes = taxes
                    .Where(t => hasRowBasedTax || t.ChargeType != "Actual")
                    .OrderBy(t => t.RowIndex)
                    .Select(t => $"{t.ChargeType}|{t.Rate}|{t.AccountId}|{t.CostCenterId}|{t.IncludedInPrintRate}|{t.AddDeductTax}|{t.TaxCategory}")
                    .ToList();

                orderTaxSignatures.Add(string.Join(";", rateBasedTaxes));
            }

            if (orderTaxSignatures.Distinct().Count() > 1)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CannotCombinePurchaseOrders)
                    .WithData("orders", string.Join(", ", orders.Select(o => o.OrderNumber)))
                    .WithData("reason", "Orders have different rate-based taxes or tax charge terms.");
            }
        }
    }

    /// <summary>
    /// Computes the currency exchange rate difference for a Purchase Receipt item billed across different exchange rates
    /// per ERPNext commit ce1484591d (add_lcv_gl_entries):
    /// Rounds qty * netRate * (purchaseInvoiceExchangeRate - purchaseReceiptExchangeRate) to baseNetAmountPrecision
    /// before checking non-zero or posting to Exchange Gain/Loss, preventing sub-cent residuals from outliving
    /// GL Debit/Credit rounding.
    /// </summary>
    public static decimal CalculateExchangeRateDifference(
        decimal qty,
        decimal netRate,
        decimal purchaseInvoiceExchangeRate,
        decimal purchaseReceiptExchangeRate,
        int baseNetAmountPrecision = 2)
    {
        var rawDiff = qty * netRate * (purchaseInvoiceExchangeRate - purchaseReceiptExchangeRate);
        return Math.Round(rawDiff, baseNetAmountPrecision, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Builds the Debit/Credit and Account-Currency Debit/Credit amounts for a Purchase Receipt
    /// exchange rate difference GL row per ERPNext commit 7eab0353ba (gl_composer.py):
    /// Ensures Credit rows populate <c>CreditInAccountCurrency</c> (not negative <c>DebitInAccountCurrency</c>)
    /// and Debit rows populate positive <c>DebitInAccountCurrency</c>.
    /// </summary>
    public static (decimal Debit, decimal Credit, decimal DebitInAccountCurrency, decimal CreditInAccountCurrency)
        BuildExchangeRateDifferenceGlSides(decimal exchangeRateDifference, int precision = 2)
    {
        var rounded = Math.Round(exchangeRateDifference, precision, MidpointRounding.AwayFromZero);
        if (rounded > 0m)
        {
            return (0m, rounded, 0m, rounded);
        }

        if (rounded < 0m)
        {
            var abs = Math.Abs(rounded);
            return (abs, 0m, abs, 0m);
        }

        return (0m, 0m, 0m, 0m);
    }

    /// <summary>
    /// Resolves the stock quantity that an internal Purchase Receipt row takes out of the in-transit
    /// source warehouse per ERPNext commits 99e9697f80, 5b81b52467, 82aa27155f, and d510a998d1:
    /// - Non-internal receipts, return receipts, rows without a linked Delivery Note item, or rows with
    ///   an accepted or rejected Serial and Batch Bundle take their full <paramref name="receivedStockQty"/>.
    /// - When the cumulative unrounded stock qty received across all receipts (and their returns) for the
    ///   same Delivery Note item exceeds <paramref name="deliveredStockQtyInTransit"/> (an over-receipt),
    ///   no transit cap is applied (only UOM rounding is capped).
    /// - Otherwise caps the row's source warehouse qty to <c>Min(receivedStockQty, deliveredStockQtyInTransit + otherReceiptsNetTakenFromTransit)</c>.
    /// </summary>
    public static decimal ResolveInternalReceiptSourceWarehouseStockQty(
        decimal receivedStockQty,
        bool isInternalReceipt,
        bool isReturn,
        Guid? deliveryNoteItemId,
        bool hasSerialOrBatchPackage,
        decimal deliveredStockQtyInTransit,
        decimal currentRowUnroundedReceivedStockQty,
        decimal otherReceiptsAndReturnsUnroundedReceivedStockQty,
        decimal otherReceiptsAndReturnsSleActualQtyInTransit,
        int stockQtyPrecision = 4)
    {
        if (!isInternalReceipt ||
            isReturn ||
            !deliveryNoteItemId.HasValue ||
            deliveryNoteItemId.Value == Guid.Empty ||
            hasSerialOrBatchPackage ||
            deliveredStockQtyInTransit <= 0m)
        {
            return receivedStockQty;
        }

        var cumulativeReceived = Math.Round(
            otherReceiptsAndReturnsUnroundedReceivedStockQty + currentRowUnroundedReceivedStockQty,
            stockQtyPrecision,
            MidpointRounding.AwayFromZero);

        if (cumulativeReceived > deliveredStockQtyInTransit)
        {
            return receivedStockQty;
        }

        // otherReceiptsAndReturnsSleActualQtyInTransit is negative when prior receipts took stock out of transit
        // and positive for what receipt returns put back into transit.
        var qtyLeftInTransit = Math.Round(
            deliveredStockQtyInTransit + otherReceiptsAndReturnsSleActualQtyInTransit,
            stockQtyPrecision,
            MidpointRounding.AwayFromZero);

        return Math.Min(receivedStockQty, qtyLeftInTransit);
    }

    /// <summary>
    /// Resolves the stock quantity that an internal Purchase Receipt Return row puts back into the
    /// in-transit source warehouse per ERPNext commits bebce66db8, 42c7a9d78b, and efa1c14797:
    /// - Only counts what the original receipt row actually took out of transit (<paramref name="originalReceiptOutwardSleActualQtyInTransit"/> &lt; 0,
    ///   ignoring rejected stock that stayed in transit) and what other submitted returns already put back into transit
    ///   (<paramref name="otherReturnsInwardSleActualQtyInTransit"/> &gt; 0).
    /// - Caps the return's negative stock quantity to <c>Max(returnStockQty, -qtyLeftToReturnToTransit)</c>
    ///   so returns never put more back into transit than the original receipt took out.
    /// </summary>
    public static decimal ResolveInternalReceiptReturnSourceWarehouseStockQty(
        decimal returnStockQty,
        bool isInternalReceipt,
        bool isReturn,
        Guid? originalPurchaseReceiptItemId,
        bool hasSerialOrBatchPackage,
        decimal originalReceiptOutwardSleActualQtyInTransit,
        decimal otherReturnsInwardSleActualQtyInTransit,
        int stockQtyPrecision = 4)
    {
        if (!isInternalReceipt ||
            !isReturn ||
            !originalPurchaseReceiptItemId.HasValue ||
            originalPurchaseReceiptItemId.Value == Guid.Empty ||
            hasSerialOrBatchPackage)
        {
            return returnStockQty;
        }

        var outwardOnly = originalReceiptOutwardSleActualQtyInTransit < 0m
            ? originalReceiptOutwardSleActualQtyInTransit
            : -Math.Abs(originalReceiptOutwardSleActualQtyInTransit);
        var inwardOnly = otherReturnsInwardSleActualQtyInTransit > 0m
            ? otherReturnsInwardSleActualQtyInTransit
            : Math.Abs(otherReturnsInwardSleActualQtyInTransit);

        var qtyLeftToReturn = Math.Round(-(outwardOnly + inwardOnly), stockQtyPrecision, MidpointRounding.AwayFromZero);
        if (qtyLeftToReturn <= 0m)
        {
            return returnStockQty;
        }

        var negativeReturnQty = returnStockQty <= 0m ? returnStockQty : -returnStockQty;
        return Math.Max(negativeReturnQty, -qtyLeftToReturn);
    }

    /// <summary>
    /// Looks up the stock quantity of a row's posted (or cancelled) Stock Ledger Entry in a transit warehouse
    /// per ERPNext PR #68435 (commit 2cb8e068a1) and PR #68373 (commit 95a51eabe3, <c>get_posted_qty</c>):
    /// Explicitly orders matching entries by <c>CreationTime ASC</c> so when <paramref name="cancelled"/> is true,
    /// the oldest (original) cancelled entry is taken rather than a newer reversal of a rejected-into-transit entry.
    /// </summary>
    public static decimal? GetPostedTransitSleQty(
        IEnumerable<Inventory.Entities.StockLedgerEntry>? entries,
        Guid voucherDetailNo,
        Guid warehouseId,
        bool outward,
        bool cancelled = false)
    {
        if (entries == null || voucherDetailNo == Guid.Empty || warehouseId == Guid.Empty)
        {
            return null;
        }

        var match = entries
            .Where(e =>
                e.VoucherDetailNo == voucherDetailNo &&
                e.WarehouseId == warehouseId &&
                e.IsCancelled == cancelled &&
                (outward ? e.QuantityChange < 0m : e.QuantityChange > 0m))
            .OrderBy(e => e.CreationTime)
            .FirstOrDefault();

        return match?.QuantityChange;
    }

    /// <summary>
    /// Resolves the in-transit source warehouse quantity for an internal Purchase Receipt (or Return) row
    /// when reposted (e.g. by a Landed Cost Voucher or SLE repost) or cancelled, per ERPNext PR #68435
    /// (commit 2cb8e068a1) and PR #68373 (commit 95a51eabe3, <c>get_qty_for_transit</c>):
    /// - On cancel (<paramref name="isCancelling"/>): reverses what the active SLE posted.
    /// - On repost: if an oldest cancelled SLE exists for the row in <paramref name="fromWarehouseId"/>,
    ///   reuses <c>-repostedQty</c> so returns posted after the receipt do not alter the original transit quantity.
    /// - Otherwise falls back to <paramref name="computedTransitQty"/>.
    /// </summary>
    public static decimal ResolveRepostedInternalReceiptTransitQty(
        decimal computedTransitQty,
        bool isCancelling,
        bool isReturn,
        Guid voucherDetailNo,
        Guid fromWarehouseId,
        IEnumerable<Inventory.Entities.StockLedgerEntry>? existingSles)
    {
        if (isCancelling)
        {
            var activeQty = GetPostedTransitSleQty(
                existingSles, voucherDetailNo, fromWarehouseId, outward: !isReturn, cancelled: false);
            return activeQty.HasValue && activeQty.Value != 0m
                ? -activeQty.Value
                : computedTransitQty;
        }

        var repostedQty = GetPostedTransitSleQty(
            existingSles, voucherDetailNo, fromWarehouseId, outward: !isReturn, cancelled: true);
        if (repostedQty.HasValue && repostedQty.Value != 0m)
        {
            return -repostedQty.Value;
        }

        return computedTransitQty;
    }

    /// <summary>
    /// Determines whether an internal receipt or return row has a non-zero rejected stock quantity in stock UOM
    /// requiring a rejected Serial and Batch Bundle, and computes the rounded package stock quantity
    /// per ERPNext commits 33410f737d, ae011f50fc, and ca0c0ce86a.
    /// </summary>
    public static (bool ShouldCreatePackage, decimal RoundedStockQty) EvaluateInternalReceiptPackageStockQty(
        decimal qtyInTransactionUom,
        decimal conversionFactor,
        int stockQtyPrecision = 4)
    {
        var factor = conversionFactor > 0m ? conversionFactor : 1m;
        var roundedStockQty = Math.Round(qtyInTransactionUom * factor, stockQtyPrecision, MidpointRounding.AwayFromZero);
        return (Math.Abs(roundedStockQty) > 0m, roundedStockQty);
    }

    /// <summary>
    /// Computes the transit valuation amount of an internal transfer receipt or return row at its incoming transit rate
    /// per ERPNext commits 86229973c0 and cceafa6af4 (get_transit_amount):
    /// Values the row at the rounded stock quantity that the Stock Ledger Entry moves (<c>Round(qty * conversionFactor, stockQtyPrecision) * salesIncomingRate / conversionFactor</c>).
    /// </summary>
    public static decimal CalculateInternalTransferTransitAmount(
        decimal qtyInTransactionUom,
        decimal conversionFactor,
        decimal salesIncomingRate,
        int stockQtyPrecision = 4)
    {
        var factor = conversionFactor > 0m ? conversionFactor : 1m;
        var roundedStockQty = Math.Round(qtyInTransactionUom * factor, stockQtyPrecision, MidpointRounding.AwayFromZero);
        return (roundedStockQty * salesIncomingRate) / factor;
    }

    /// <summary>
    /// Resolves the transit stock value and warehouse debit amount for an internal transfer Purchase Invoice (or Return)
    /// per ERPNext commits 5c38112008, 1d5eb2a43d, 0c17bbd80c, 42fb302bca, e661476a74, and d0942983e5:
    /// - Returns <c>TransitStockValue = null</c> when not an internal transfer, no <paramref name="fromWarehouseId"/>,
    ///   when <paramref name="rejectedWarehouseId"/> equals <paramref name="fromWarehouseId"/> (rejected material stays in transit, e661476a74),
    ///   or when no SLE exists in the transit warehouse (<paramref name="transitWarehouseSleStockValue"/> is null).
    /// - Preserves an explicit <c>0m</c> transit SLE value (<c>42fb302bca</c>).
    /// - Computes <c>WarehouseDebitAmount = Round(Round(TransitStockValue, precision) - Round(RejectedSleStockValue, precision) + LandedCostVoucherAmount, precision)</c>.
    /// </summary>
    public static (decimal? TransitStockValue, decimal WarehouseDebitAmount) ResolveInternalTransferInvoiceTransitAndWarehouseGlAmounts(
        bool isInternalTransfer,
        Guid? fromWarehouseId,
        Guid? rejectedWarehouseId,
        decimal? transitWarehouseSleStockValue,
        decimal? rejectedWarehouseSleStockValue,
        decimal landedCostVoucherAmount,
        decimal fallbackWarehouseDebitAmount,
        int netAmountPrecision = 2)
    {
        if (!isInternalTransfer ||
            !fromWarehouseId.HasValue ||
            fromWarehouseId.Value == Guid.Empty ||
            (rejectedWarehouseId.HasValue && rejectedWarehouseId.Value == fromWarehouseId.Value) ||
            !transitWarehouseSleStockValue.HasValue)
        {
            return (null, Math.Round(fallbackWarehouseDebitAmount, netAmountPrecision, MidpointRounding.AwayFromZero));
        }

        var transitStockValue = -transitWarehouseSleStockValue.Value;
        var roundedTransit = Math.Round(transitStockValue, netAmountPrecision, MidpointRounding.AwayFromZero);
        var roundedRejected = Math.Round(rejectedWarehouseSleStockValue ?? 0m, netAmountPrecision, MidpointRounding.AwayFromZero);
        var warehouseDebit = Math.Round(
            roundedTransit - roundedRejected + landedCostVoucherAmount,
            netAmountPrecision,
            MidpointRounding.AwayFromZero);

        return (transitStockValue, warehouseDebit);
    }

    /// <summary>
    /// Computes the negative returned share of each Actual valuation charge on a Purchase Receipt Return
    /// or stock-updating Purchase Invoice Return (Debit Note) per ERPNext commits d8a07e8d66, ff4f660d34,
    /// 235499af25, ae1ba15068, 5fe1e4f6cc, 703f40f23b, and 28a9b6ff5b (ReturnChargesService):
    /// - If any return item row is not linked to an original row (<c>!OriginalRowId.HasValue</c>), leaves the return's charges unchanged.
    /// - Matches each return Actual valuation charge to the original document's Actual valuation charges by <c>(AccountId, Description)</c> in order.
    /// - Spreads the original charge's <c>BaseTaxAmount</c> (company currency) across original items, scales by the returned stock qty
    ///   over the original row's carried stock qty, and converts back to transaction currency via <paramref name="returnConversionRate"/>.
    /// </summary>
    public static List<(Guid ReturnChargeId, decimal TaxAmount)> CalculateReturnedActualValuationCharges(
        IReadOnlyList<(Guid ReturnChargeId, Guid AccountId, string? Description, decimal CurrentTaxAmount)> returnCharges,
        IReadOnlyList<(Guid AccountId, string? Description, decimal BaseTaxAmount, bool AllocateFullAmountToStockItems)> originalCharges,
        IReadOnlyList<(Guid OriginalRowId, bool IsStockOrAssetItem, decimal AcceptedStockQty, decimal RejectedStockQty, decimal ItemShareRatio)> originalItems,
        IReadOnlyList<(Guid? OriginalRowId, decimal AcceptedStockQty, decimal RejectedStockQty, bool ReturnQtyFromRejectedWarehouse)> returnItems,
        bool billsRejectedQuantity = false,
        decimal returnConversionRate = 1m,
        int taxAmountPrecision = 2)
    {
        var result = new List<(Guid ReturnChargeId, decimal TaxAmount)>();
        if (returnCharges == null || returnCharges.Count == 0)
        {
            return result;
        }

        if (returnItems == null ||
            returnItems.Count == 0 ||
            returnItems.Any(r => !r.OriginalRowId.HasValue || r.OriginalRowId.Value == Guid.Empty) ||
            originalCharges == null ||
            originalItems == null)
        {
            foreach (var rc in returnCharges)
            {
                result.Add((rc.ReturnChargeId, rc.CurrentTaxAmount));
            }
            return result;
        }

        var returnedByOrigRow = new Dictionary<Guid, (decimal Accepted, decimal Rejected)>();
        foreach (var row in returnItems)
        {
            var origId = row.OriginalRowId!.Value;
            var cur = returnedByOrigRow.GetValueOrDefault(origId, (Accepted: 0m, Rejected: 0m));
            decimal addAccepted, addRejected;
            if (row.ReturnQtyFromRejectedWarehouse)
            {
                addAccepted = 0m;
                addRejected = Math.Abs(row.AcceptedStockQty);
            }
            else
            {
                addAccepted = Math.Abs(row.AcceptedStockQty);
                addRejected = Math.Abs(row.RejectedStockQty);
            }
            returnedByOrigRow[origId] = (Accepted: cur.Accepted + addAccepted, Rejected: cur.Rejected + addRejected);
        }

        var origChargeQueues = new Dictionary<(Guid AccountId, string Description), Queue<(decimal BaseTaxAmount, bool AllocateFullAmountToStockItems)>>();
        foreach (var oc in originalCharges)
        {
            var key = (oc.AccountId, (oc.Description ?? string.Empty).Trim());
            if (!origChargeQueues.TryGetValue(key, out var q))
            {
                q = new Queue<(decimal, bool)>();
                origChargeQueues[key] = q;
            }
            q.Enqueue((oc.BaseTaxAmount, oc.AllocateFullAmountToStockItems));
        }

        var fx = returnConversionRate > 0m ? returnConversionRate : 1m;
        foreach (var rc in returnCharges)
        {
            var key = (rc.AccountId, (rc.Description ?? string.Empty).Trim());
            if (!origChargeQueues.TryGetValue(key, out var q) || q.Count == 0)
            {
                result.Add((rc.ReturnChargeId, rc.CurrentTaxAmount));
                continue;
            }

            var (baseTaxAmount, stockOnly) = q.Dequeue();
            var eligibleItems = stockOnly
                ? originalItems.Where(i => i.IsStockOrAssetItem).ToList()
                : originalItems.ToList();

            var totalRatio = eligibleItems.Sum(i => i.ItemShareRatio);
            decimal baseShare = 0m;

            foreach (var origRow in eligibleItems)
            {
                var rowCharge = totalRatio > 0m
                    ? baseTaxAmount * (origRow.ItemShareRatio / totalRatio)
                    : (eligibleItems.Count > 0 ? baseTaxAmount / eligibleItems.Count : 0m);

                var retQty = returnedByOrigRow.GetValueOrDefault(origRow.OriginalRowId, (Accepted: 0m, Rejected: 0m));
                decimal carriedQty;
                decimal returnedStock;

                if (origRow.AcceptedStockQty != 0m)
                {
                    carriedQty = origRow.AcceptedStockQty + (billsRejectedQuantity ? origRow.RejectedStockQty : 0m);
                    returnedStock = retQty.Accepted + (billsRejectedQuantity ? retQty.Rejected : 0m);
                }
                else
                {
                    carriedQty = origRow.RejectedStockQty;
                    returnedStock = retQty.Rejected;
                }

                if (carriedQty != 0m)
                {
                    baseShare += rowCharge * (returnedStock / carriedQty);
                }
            }

            var taxAmount = -Math.Round(baseShare / fx, taxAmountPrecision, MidpointRounding.AwayFromZero);
            result.Add((rc.ReturnChargeId, taxAmount));
        }

        return result;
    }

    /// <summary>
    /// Computes the remaining quantity to order on a Purchase Order in the source row's own UOM
    /// from the unrounded stock quantities of submitted Purchase Orders per ERPNext commits 393217f004 and c4c278ceb9.
    /// </summary>
    public static decimal CalculateRemainingQtyToOrderInRowUom(
        decimal sourceRowQty,
        decimal sourceRowConversionFactor,
        IEnumerable<(decimal OrderedQty, decimal OrderedConversionFactor)>? submittedPurchaseOrderRows,
        int qtyPrecision = 4)
    {
        var factor = sourceRowConversionFactor > 0m ? sourceRowConversionFactor : 1m;
        var orderedUnroundedStockQty = submittedPurchaseOrderRows != null
            ? submittedPurchaseOrderRows.Sum(r => r.OrderedQty * (r.OrderedConversionFactor > 0m ? r.OrderedConversionFactor : 1m))
            : 0m;
        var remaining = Math.Round(sourceRowQty - (orderedUnroundedStockQty / factor), qtyPrecision, MidpointRounding.AwayFromZero);
        return Math.Max(0m, remaining);
    }

    /// <summary>
    /// Aggregates ordered or received stock quantity across partial Purchase Order / Purchase Receipt / Purchase Invoice rows
    /// per ERPNext commits 0e77c8d15e, 21d02fa8bf, 127f4070e0, and 04b2ca0ed1:
    /// When <paramref name="sumUnroundedProduct"/> is true, sums <c>Qty * ConversionFactor</c> across rows instead of
    /// pre-rounded <c>RoundedStockQty</c>, and rounds the total once at the end only when <paramref name="roundTotalToTargetPrecision"/> is true.
    /// </summary>
    public static decimal AggregateSourceOrderedOrReceivedStockQty(
        IEnumerable<(decimal Qty, decimal ConversionFactor, decimal RoundedStockQty)>? rows,
        bool sumUnroundedProduct,
        bool roundTotalToTargetPrecision,
        int targetPrecision = 4)
    {
        if (rows == null)
        {
            return 0m;
        }

        if (!sumUnroundedProduct)
        {
            return rows.Sum(r => r.RoundedStockQty);
        }

        var unroundedSum = rows.Sum(r => r.Qty * (r.ConversionFactor > 0m ? r.ConversionFactor : 1m));
        return roundTotalToTargetPrecision
            ? Math.Round(unroundedSum, targetPrecision, MidpointRounding.AwayFromZero)
            : unroundedSum;
    }

    /// <summary>
    /// Returns whether a purchase target row rounds its stock quantity
    /// (<c>allow_to_edit_stock_uom_qty_for_purchase || stock_uom.must_be_whole_number</c>)
    /// per ERPNext PR #66665 (<c>buying_controller.py:rounds_stock_qty</c>).
    /// </summary>
    public static bool ShouldRoundReceivedStockQtyTotal(
        bool allowToEditStockUomQtyForPurchase,
        bool stockUomMustBeWholeNumber)
    {
        return allowToEditStockUomQtyForPurchase || stockUomMustBeWholeNumber;
    }

    /// <summary>
    /// Aggregates received stock quantity for a Material Request row across Purchase Receipts and
    /// update-stock Purchase Invoices per ERPNext PR #66665 (<c>get_received_stock_qty_status_args</c>):
    /// always sums unrounded <c>Qty * ConversionFactor</c> across receipts (even when row-level stock qty
    /// was rounded), rounding once at the total only when <see cref="ShouldRoundReceivedStockQtyTotal"/> is true.
    /// </summary>
    public static decimal AggregateMaterialRequestReceivedStockQty(
        IEnumerable<(decimal Qty, decimal ConversionFactor)>? receiptRows,
        bool allowToEditStockUomQtyForPurchase,
        bool stockUomMustBeWholeNumber,
        int targetPrecision = 4)
    {
        if (receiptRows == null)
        {
            return 0m;
        }

        var unroundedTotal = receiptRows.Sum(r => r.Qty * (r.ConversionFactor > 0m ? r.ConversionFactor : 1m));
        return ShouldRoundReceivedStockQtyTotal(allowToEditStockUomQtyForPurchase, stockUomMustBeWholeNumber)
            ? Math.Round(unroundedTotal, targetPrecision, MidpointRounding.AwayFromZero)
            : unroundedTotal;
    }

    /// <summary>
    /// Returns the quantity over which a valuation charge spreads when no row has a net amount
    /// per ERPNext PR #65147 (<c>BuyingController.get_chargeable_qty</c>):
    /// a non-internal Purchase Receipt row with zero accepted qty carries the charge on its
    /// <paramref name="rejectedQty"/> only when <paramref name="setValuationRateForRejectedMaterials"/> is enabled;
    /// internal transfers and non-receipt documents never spread valuation charges over rejected-only rows.
    /// </summary>
    public static decimal GetValuationChargeableQty(
        decimal qty,
        decimal rejectedQty,
        bool isPurchaseReceipt,
        bool isInternalTransfer,
        bool setValuationRateForRejectedMaterials)
    {
        if (qty != 0m || !isPurchaseReceipt || isInternalTransfer)
        {
            return qty;
        }

        return setValuationRateForRejectedMaterials ? rejectedQty : 0m;
    }

    /// <summary>
    /// Distributes a document-level valuation charge across rows proportional to <c>BaseNetAmount</c> when
    /// total net amount is non-zero, or proportional to <see cref="GetValuationChargeableQty"/> otherwise,
    /// assigning the rounding residual to the last row per ERPNext PR #65147 (<c>buying_controller.py</c>).
    /// </summary>
    public static Dictionary<int, decimal> DistributeValuationChargeAcrossRows(
        IReadOnlyList<(int RowIdx, decimal BaseNetAmount, decimal Qty, decimal RejectedQty)>? items,
        decimal totalCharge,
        bool isPurchaseReceipt,
        bool isInternalTransfer,
        bool setValuationRateForRejectedMaterials,
        int precision = 2)
    {
        var result = new Dictionary<int, decimal>();
        if (items == null || items.Count == 0 || totalCharge == 0m)
        {
            return result;
        }

        var totalAmount = items.Sum(d => d.BaseNetAmount);
        var chargeableQtys = items
            .Select(d => GetValuationChargeableQty(d.Qty, d.RejectedQty, isPurchaseReceipt, isInternalTransfer, setValuationRateForRejectedMaterials))
            .ToList();
        var totalQty = chargeableQtys.Sum();

        if (totalAmount == 0m && totalQty == 0m)
        {
            return result;
        }

        var remaining = totalCharge;
        for (var i = 0; i < items.Count - 1; i++)
        {
            var proportion = totalAmount != 0m
                ? items[i].BaseNetAmount / totalAmount
                : chargeableQtys[i] / totalQty;
            var charge = Math.Round(proportion * totalCharge, precision, MidpointRounding.AwayFromZero);
            result[items[i].RowIdx] = result.GetValueOrDefault(items[i].RowIdx) + charge;
            remaining -= charge;
        }

        var last = items[^1];
        result[last.RowIdx] = result.GetValueOrDefault(last.RowIdx) + Math.Round(remaining, precision, MidpointRounding.AwayFromZero);
        return result;
    }

    private static readonly HashSet<string> PreviousRowChargeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "On Previous Row Amount",
        "On Previous Row Total",
    };

    /// <summary>
    /// Determines whether a purchase tax row should set <c>allocate_by_item_wise_tax</c>
    /// per ERPNext PR #67431 (<c>BuyingController.set_allocate_by_item_wise_tax</c>):
    /// Previous Row charges default to item-wise tax allocation on new documents and inherit
    /// the original document's per-<c>(ChargeType, AccountId)</c> split on return documents.
    /// </summary>
    public static bool ResolveAllocateByItemWiseTaxFlag(
        string? chargeType,
        Guid accountId,
        bool isReturn,
        IReadOnlyDictionary<(string ChargeType, Guid AccountId), bool>? originalReturnSplits = null)
    {
        if (string.IsNullOrWhiteSpace(chargeType) || !PreviousRowChargeTypes.Contains(chargeType.Trim()))
        {
            return false;
        }

        if (isReturn && originalReturnSplits != null)
        {
            foreach (var kvp in originalReturnSplits)
            {
                if (kvp.Key.AccountId == accountId
                    && string.Equals(kvp.Key.ChargeType, chargeType.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return kvp.Value;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Returns true when a valuation tax row's per-item share comes directly from item-wise tax calculation
    /// rather than net-amount pro-rating per ERPNext PR #67431 (<c>is_valued_by_item_wise_tax</c>):
    /// always true for <c>On Item Quantity</c>, and true for Previous Row charges when
    /// <paramref name="allocateByItemWiseTax"/> is enabled and <paramref name="baseTaxAmountAfterDiscount"/> is non-zero.
    /// </summary>
    public static bool IsValuedByItemWiseTax(
        string? chargeType,
        bool allocateByItemWiseTax,
        decimal baseTaxAmountAfterDiscount)
    {
        if (string.IsNullOrWhiteSpace(chargeType))
        {
            return false;
        }

        var normalized = chargeType.Trim();
        if (string.Equals(normalized, "On Item Quantity", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return PreviousRowChargeTypes.Contains(normalized)
            && allocateByItemWiseTax
            && baseTaxAmountAfterDiscount != 0m;
    }

    /// <summary>
    /// Allocates valuation charges across rows using each item's own tax amount for charges matching
    /// <see cref="IsValuedByItemWiseTax"/> and net-amount pro-rating for legacy/Actual charges
    /// per ERPNext PR #67431 (<c>BuyingController.get_item_wise_tax_amounts</c>).
    /// </summary>
    public static Dictionary<int, decimal> AllocateValuationChargesWithItemWiseTax(
        IReadOnlyList<(int RowIdx, decimal BaseNetAmount, decimal Qty, decimal RejectedQty)>? items,
        IEnumerable<PurchaseValuationTaxCharge>? taxes,
        bool isPurchaseReceipt = true,
        bool isInternalTransfer = false,
        bool setValuationRateForRejectedMaterials = false,
        int precision = 2)
    {
        var chargePerItem = new Dictionary<int, decimal>();
        if (items == null || items.Count == 0 || taxes == null)
        {
            return chargePerItem;
        }

        var netAmountSpreadTotal = 0m;
        var itemWiseCharges = new List<PurchaseValuationTaxCharge>();

        foreach (var tax in taxes)
        {
            if (IsValuedByItemWiseTax(tax.ChargeType, tax.AllocateByItemWiseTax, tax.BaseTaxAmountAfterDiscount))
            {
                itemWiseCharges.Add(tax);
            }
            else
            {
                netAmountSpreadTotal += tax.BaseTaxAmountAfterDiscount;
            }
        }

        if (netAmountSpreadTotal != 0m)
        {
            foreach (var (rowIdx, amount) in DistributeValuationChargeAcrossRows(
                items, netAmountSpreadTotal, isPurchaseReceipt, isInternalTransfer, setValuationRateForRejectedMaterials, precision))
            {
                chargePerItem[rowIdx] = chargePerItem.GetValueOrDefault(rowIdx) + amount;
            }
        }

        foreach (var tax in itemWiseCharges)
        {
            if (tax.ItemWiseTaxAmounts == null)
            {
                continue;
            }

            foreach (var (rowIdx, amount) in tax.ItemWiseTaxAmounts)
            {
                chargePerItem[rowIdx] = chargePerItem.GetValueOrDefault(rowIdx) + amount;
            }
        }

        return chargePerItem;
    }

    /// <summary>
    /// Computes the per-stock-UOM transit valuation rate for rejected in-transit batch material
    /// per ERPNext PR #66258 (<c>SerialandBatchBundle.get_transit_rate</c>):
    /// <paramref name="salesIncomingRate"/> is denominated per purchase UOM whereas bundle entries hold
    /// stock UOM quantities, so it divides by <paramref name="conversionFactor"/> (defaulting to <c>1</c>).
    /// </summary>
    public static decimal CalculateRejectedTransitBatchRatePerStockUom(
        decimal salesIncomingRate,
        decimal conversionFactor)
    {
        var factor = conversionFactor > 0m ? conversionFactor : 1m;
        return salesIncomingRate / factor;
    }

    /// <summary>
    /// Resolves the credit/outgoing amount taken back from <c>Stock Received But Not Billed</c> when returning
    /// stock from a rejected warehouse on a non-internal Purchase Receipt return
    /// per ERPNext commits 39a75b170e, 097411fb47, and 3837f7b46a (<c>purchase_receipt/services/gl_composer.py</c>):
    /// When the original receipt row had accepted quantity (<paramref name="originalReceiptAcceptedQty"/> != 0),
    /// its valuation charges were absorbed by the accepted stock and the rejected stock was credited at net rate,
    /// so the return debits <c>Stock Received But Not Billed</c> at the receipt's net rate
    /// (<c>stockQty * baseNetRate / conversionFactor</c>) instead of the warehouse's current SLE value.
    /// </summary>
    public static decimal ResolveRejectedWarehouseReturnCreditAmount(
        bool isReturn,
        bool returnQtyFromRejectedWarehouse,
        bool isInternalTransfer,
        Guid? originalPurchaseReceiptItemId,
        decimal originalReceiptAcceptedQty,
        decimal returnStockQty,
        decimal returnBaseNetRate,
        decimal returnConversionFactor,
        decimal sleStockValueDifference)
    {
        if (isReturn &&
            returnQtyFromRejectedWarehouse &&
            !isInternalTransfer &&
            originalPurchaseReceiptItemId.HasValue &&
            originalPurchaseReceiptItemId.Value != Guid.Empty &&
            originalReceiptAcceptedQty != 0m)
        {
            var factor = returnConversionFactor > 0m ? returnConversionFactor : 1m;
            return returnStockQty * returnBaseNetRate / factor;
        }

        return sleStockValueDifference;
    }

    /// <summary>
    /// Determines whether a Purchase Receipt row (or Purchase Receipt Return row) was received at its linked
    /// Purchase Invoice row's net rate and computes the exchange rate difference discrepancy to book/reverse
    /// per ERPNext commits 1d8fad1d6b and 81f685b0f8 (<c>purchase_receipt/services/gl_composer.py</c>):
    /// A return row in another UOM checks whether its original receipt row's net rate matched the invoice row's net rate.
    /// </summary>
    public static (bool IsAtInvoiceRate, decimal ExchangeRateDiscrepancy) CalculatePurchaseReceiptInvoiceExchangeDiscrepancy(
        bool isReturn,
        decimal receiptRowQty,
        decimal receiptRowNetRate,
        decimal receiptConversionRate,
        decimal? originalReceiptRowNetRate,
        decimal invoiceRowNetRate,
        decimal invoiceConversionRate,
        int precision = 2)
    {
        var isAtInvoiceRate = isReturn
            ? (originalReceiptRowNetRate.HasValue && originalReceiptRowNetRate.Value == invoiceRowNetRate)
            : (receiptRowNetRate == invoiceRowNetRate);

        if (!isAtInvoiceRate || invoiceConversionRate <= 0m || receiptConversionRate == invoiceConversionRate)
        {
            return (isAtInvoiceRate, 0m);
        }

        var discrepancy = Math.Round(
            (receiptRowQty * receiptRowNetRate) * (receiptConversionRate - invoiceConversionRate),
            precision,
            MidpointRounding.AwayFromZero);

        return (true, discrepancy);
    }

    /// <summary>
    /// Resolves the incoming rate for an internal-transfer Purchase Receipt or Purchase Invoice row (including returns),
    /// reaching the outward delivery/invoice row through the original receipt/invoice row on a return
    /// and adding any Landed Cost Voucher rate per ERPNext commit 93f8c80982 (<c>stock_ledger.py</c>).
    /// </summary>
    public static decimal ResolveInternalTransferIncomingRate(
        decimal outwardDeliverySleStockValueDifference,
        decimal outwardDeliverySleActualQty,
        decimal landedCostVoucherAmount = 0m,
        decimal currentSleActualQty = 0m)
    {
        var baseRate = outwardDeliverySleActualQty != 0m
            ? Math.Abs(outwardDeliverySleStockValueDifference / outwardDeliverySleActualQty)
            : 0m;

        if (landedCostVoucherAmount != 0m && currentSleActualQty != 0m)
        {
            baseRate += landedCostVoucherAmount / Math.Abs(currentSleActualQty);
        }

        return baseRate;
    }

    /// <summary>
    /// Selects the latest purchase voucher for <c>get_last_purchase_details</c> across Purchase Order,
    /// Purchase Receipt, and Purchase Invoice, skipping free rows and internal supplier purchases,
    /// and tie-breaking on the same date in priority order (Purchase Order &gt; Purchase Receipt &gt; Purchase Invoice)
    /// per ERPNext commits c08a053ae3 and 9d7f0c4807 (<c>item.py</c>).
    /// </summary>
    public static (string VoucherType, DateTime PurchaseDate, decimal BaseNetRatePerStockUom)? ResolveLastPurchaseDetails(
        IEnumerable<(string VoucherType, DateTime PurchaseDate, decimal BaseNetRate, decimal ConversionFactor, bool IsFreeItem, bool IsInternalSupplier)>? candidates)
    {
        if (candidates == null)
        {
            return null;
        }

        static int GetVoucherPriority(string voucherType) =>
            voucherType.Replace(" ", string.Empty).ToUpperInvariant() switch
            {
                "PURCHASEORDER" => 3,
                "PURCHASERECEIPT" => 2,
                "PURCHASEINVOICE" => 1,
                _ => 0
            };

        var eligible = candidates
            .Where(c => !c.IsFreeItem && !c.IsInternalSupplier)
            .OrderByDescending(c => c.PurchaseDate.Date)
            .ThenByDescending(c => GetVoucherPriority(c.VoucherType))
            .ToList();

        if (eligible.Count == 0)
        {
            return null;
        }

        var winner = eligible[0];
        var factor = winner.ConversionFactor > 0m ? winner.ConversionFactor : 1m;
        return (winner.VoucherType, winner.PurchaseDate.Date, winner.BaseNetRate / factor);
    }

    /// <summary>
    /// Resolves the default supplier for a buying document from its item rows' item defaults or item group defaults,
    /// stopping at the first row that yields a default supplier per ERPNext commit 63717f769f (<c>buying_controller.py</c>).
    /// </summary>
    public static Guid? ResolveFirstDefaultSupplierFromItems(
        IEnumerable<(Guid? ItemDefaultSupplierId, Guid? ItemGroupDefaultSupplierId)>? itemRows)
    {
        if (itemRows == null)
        {
            return null;
        }

        foreach (var row in itemRows)
        {
            var supplierId = (row.ItemDefaultSupplierId.HasValue && row.ItemDefaultSupplierId.Value != Guid.Empty)
                ? row.ItemDefaultSupplierId
                : ((row.ItemGroupDefaultSupplierId.HasValue && row.ItemGroupDefaultSupplierId.Value != Guid.Empty)
                    ? row.ItemGroupDefaultSupplierId
                    : null);

            if (supplierId.HasValue)
            {
                return supplierId.Value;
            }
        }

        return null;
    }

    /// <summary>
    /// Computes the Stock Received But Not Billed debit/outgoing amount for a Purchase Receipt return
    /// from a rejected warehouse: when the original receipt had accepted quantity (<paramref name="originalAcceptedQty"/> &gt; 0)
    /// and is not an internal transfer, debits at the receipt's net rate (<c>stockQty * baseNetRate / conversionFactor</c>)
    /// without valuation charges and immune to later batch revaluation or standard-rate changes.
    /// Per ERPNext commits <c>097411fb47</c> and <c>3837f7b46a</c> (<c>PurchaseReceiptGLComposer</c>).
    /// </summary>
    public static decimal ResolveRejectedWarehouseReturnDebitAmount(
        bool isReturn,
        bool returnQtyFromRejectedWarehouse,
        bool isInternalTransfer,
        decimal originalAcceptedQty,
        decimal returnStockQty,
        decimal baseNetRate,
        decimal conversionFactor,
        decimal fallbackOutgoingAmount,
        int precision = 2)
    {
        if (isReturn
            && returnQtyFromRejectedWarehouse
            && !isInternalTransfer
            && originalAcceptedQty > 0m)
        {
            var factor = conversionFactor > 0m ? conversionFactor : 1m;
            return Math.Round((returnStockQty * baseNetRate) / factor, precision, MidpointRounding.AwayFromZero);
        }

        return Math.Round(fallbackOutgoingAmount, precision, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Clears stale <c>ReceivedQty</c> and <c>RejectedQty</c> left over from <c>UpdateStock</c> once
    /// <c>UpdateStock</c> is turned off on a Purchase Invoice, while preserving rows linked to an
    /// existing Purchase Receipt item (<c>PurchaseReceiptItemId.HasValue</c>).
    /// Per ERPNext commit <c>3496853eae</c> (<c>PurchaseInvoice.reset_receipt_qty</c>).
    /// </summary>
    public static List<(Guid RowId, decimal ReceivedQty, decimal RejectedQty)> ResetUnlinkedPurchaseInvoiceReceiptQuantities(
        bool updateStock,
        IEnumerable<(Guid RowId, Guid? PurchaseReceiptItemId, decimal ReceivedQty, decimal RejectedQty)>? rows)
    {
        var result = new List<(Guid RowId, decimal ReceivedQty, decimal RejectedQty)>();
        if (rows == null)
        {
            return result;
        }

        foreach (var row in rows)
        {
            var shouldClear = !updateStock && (!row.PurchaseReceiptItemId.HasValue || row.PurchaseReceiptItemId.Value == Guid.Empty);
            result.Add((row.RowId, shouldClear ? 0m : row.ReceivedQty, shouldClear ? 0m : row.RejectedQty));
        }

        return result;
    }

    /// <summary>
    /// Computes the remaining quantity to receive on a Purchase Receipt mapped from a Purchase Invoice row:
    /// sums debit notes in stock UOM from unrounded <c>-debitQty * debitConversionFactor</c> BEFORE dividing
    /// by the invoice row's <paramref name="invoiceConversionFactor"/> (avoiding rounded stock-qty and
    /// per-row division drift), subtracts received/mapped and debited qty from <paramref name="invoiceQty"/>,
    /// rounds to <paramref name="qtyPrecision"/>, and clamps to <c>&gt;= 0</c>.
    /// Per ERPNext commits <c>4dd309aec7</c>, <c>3e5f527cfd</c>, and <c>d82d54cf42</c> (<c>purchase_invoice/mapper.py</c>).
    /// </summary>
    public static decimal CalculatePurchaseInvoicePendingReceiptQty(
        decimal invoiceQty,
        decimal invoiceConversionFactor,
        decimal receivedAndMappedQty,
        IEnumerable<(decimal DebitNoteQty, decimal DebitNoteConversionFactor)>? submittedDebitNotes,
        int qtyPrecision = 4)
    {
        var invFactor = invoiceConversionFactor > 0m ? invoiceConversionFactor : 1m;
        var returnedStockQty = 0m;
        if (submittedDebitNotes != null)
        {
            foreach (var (dnQty, dnFactor) in submittedDebitNotes)
            {
                var factor = dnFactor > 0m ? dnFactor : 1m;
                returnedStockQty += (-dnQty) * factor;
            }
        }

        var returnedInRowUom = returnedStockQty / invFactor;
        var pending = invoiceQty - receivedAndMappedQty - returnedInRowUom;
        return Math.Max(Math.Round(pending, qtyPrecision, MidpointRounding.AwayFromZero), 0m);
    }

    /// <summary>
    /// Computes the absolute stock quantity checked against available warehouse stock during
    /// <c>validate_return_warehouse_stock</c>: forces conversion factor to <c>1</c> whenever the return
    /// row's transaction UOM equals its stock UOM (before <c>validate</c> resets a stale factor).
    /// Per ERPNext commit <c>2812f1bf12</c> (<c>sales_and_purchase_return.py</c>).
    /// </summary>
    public static decimal CalculateReturnWarehouseCheckStockQty(
        decimal qty,
        string? uom,
        string? stockUom,
        decimal conversionFactor,
        int stockQtyPrecision = 4)
    {
        var isStockUom = !string.IsNullOrWhiteSpace(uom)
            && !string.IsNullOrWhiteSpace(stockUom)
            && string.Equals(uom.Trim(), stockUom.Trim(), StringComparison.OrdinalIgnoreCase);

        var effectiveFactor = isStockUom ? 1m : (conversionFactor > 0m ? conversionFactor : 1m);
        return Math.Abs(Math.Round(qty * effectiveFactor, stockQtyPrecision, MidpointRounding.AwayFromZero));
    }

    /// <summary>
    /// Computes incoming rate for an inter-company transfer SLE per ERPNext PR #67439
    /// (<c>stock_ledger.py: get_incoming_rate_for_inter_company_transfer</c>):
    /// adds landed cost per unit ONLY to the accepted inward leg, never to the outward transit leg
    /// (<paramref name="sleActualQty"/> &lt; 0) or the rejected warehouse leg.
    /// </summary>
    public static decimal CalculateInterCompanyIncomingRate(
        decimal baseOutgoingRate,
        decimal sleActualQty,
        Guid sleWarehouseId,
        Guid? rejectedWarehouseId,
        decimal landedCostVoucherAmount)
    {
        if (sleActualQty < 0m
            || (rejectedWarehouseId.HasValue && sleWarehouseId == rejectedWarehouseId.Value))
        {
            return baseOutgoingRate;
        }

        var absQty = Math.Abs(sleActualQty);
        var lcvRate = absQty > 0m ? landedCostVoucherAmount / absQty : 0m;
        return baseOutgoingRate + lcvRate;
    }

    /// <summary>
    /// Computes the valuation rate of accepted stock on an internal receipt during reposting:
    /// transit outgoing rate plus landed cost spread over accepted stock qty.
    /// Per ERPNext PR #67439 (<c>stock_ledger.py: get_internal_receipt_valuation_rate</c>).
    /// </summary>
    public static decimal CalculateInternalReceiptValuationRate(
        decimal transitOutgoingRate,
        decimal landedCostVoucherAmount,
        decimal acceptedStockQty)
    {
        var lcvRate = acceptedStockQty > 0m ? landedCostVoucherAmount / acceptedStockQty : 0m;
        return transitOutgoingRate + lcvRate;
    }

    /// <summary>
    /// Validates that when a purchase return moves a FIFO/LIFO non-serial/non-batch item out of a
    /// warehouse DIFFERENT from its original receipt row's accepted/rejected warehouses, the return
    /// warehouse holds enough stock in its FIFO/LIFO queue at the exact receipt rate.
    /// Processes non-moved (same-warehouse) return rows first so they take the receipt lot first.
    /// Per ERPNext PR #67530 (<c>sales_and_purchase_return.py</c>).
    /// </summary>
    public static void ValidateReturnWarehouseHoldsFifoLifoReceiptStock(
        IEnumerable<(
            int RowIdx,
            string ItemCode,
            Guid ReturnWarehouseId,
            string ReturnWarehouseName,
            decimal Qty,
            string? Uom,
            string? StockUom,
            decimal ConversionFactor,
            decimal ReceiptRate,
            IReadOnlyCollection<Guid> OriginalReceiptWarehouseIds,
            string PrimaryOriginalWarehouseName,
            bool IsFifoOrLifoNonTrackedStock)>? returnRows,
        IReadOnlyDictionary<(string ItemCode, Guid WarehouseId, decimal Rate), decimal>? queueQtyByKey,
        string returnAgainstNumber,
        int stockQtyPrecision = 4)
    {
        if (returnRows == null)
            return;

        var rows = returnRows.Where(r => r.Qty < 0m && r.IsFifoOrLifoNonTrackedStock).ToList();
        if (rows.Count == 0)
            return;

        var movedRowIndices = rows
            .Where(r => r.OriginalReceiptWarehouseIds != null
                && r.OriginalReceiptWarehouseIds.Count > 0
                && !r.OriginalReceiptWarehouseIds.Contains(r.ReturnWarehouseId))
            .Select(r => r.RowIdx)
            .ToHashSet();

        if (movedRowIndices.Count == 0)
            return;

        var movedTargets = rows
            .Where(r => movedRowIndices.Contains(r.RowIdx))
            .Select(r => (r.ItemCode, r.ReturnWarehouseId))
            .ToHashSet();

        // Same-warehouse rows take the receipt lot first, moved rows last (PR #67530)
        var ordered = rows
            .Where(r => movedTargets.Contains((r.ItemCode, r.ReturnWarehouseId)))
            .OrderBy(r => movedRowIndices.Contains(r.RowIdx) ? 1 : 0)
            .ThenBy(r => r.RowIdx)
            .ToList();

        var qtyLeft = new Dictionary<(string ItemCode, Guid WarehouseId, decimal Rate), decimal>();
        foreach (var row in ordered)
        {
            var key = (row.ItemCode, row.ReturnWarehouseId, row.ReceiptRate);
            if (!qtyLeft.ContainsKey(key))
            {
                qtyLeft[key] = queueQtyByKey != null ? queueQtyByKey.GetValueOrDefault(key, 0m) : 0m;
            }

            var returnStockQty = CalculateReturnWarehouseCheckStockQty(
                row.Qty, row.Uom, row.StockUom, row.ConversionFactor, stockQtyPrecision);
            qtyLeft[key] -= returnStockQty;

            if (movedRowIndices.Contains(row.RowIdx)
                && Math.Round(qtyLeft[key], stockQtyPrecision, MidpointRounding.AwayFromZero) < 0m)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail",
                        $"Row #{row.RowIdx}: {row.ReturnWarehouseName} does not hold enough of item {row.ItemCode} at the rate of {row.ReceiptRate}, at which {returnAgainstNumber} received it. Move the goods back to {row.PrimaryOriginalWarehouseName} and return them from there.");
            }
        }
    }

    /// <summary>
    /// Determines whether an internal receipt row keeps the Outward serial/batch package of its
    /// in-transit warehouse per ERPNext PR #68787 (<c>BuyingController.keeps_transit_package</c>):
    /// - Inter-company receipts have no in-transit warehouse, so they ALWAYS build an Inward package of the accepted warehouse.
    /// - Same-company internal transfer rows keep the transit package ONLY when rejecting nothing (<paramref name="hasRejectedStock"/> == false).
    /// </summary>
    public static bool KeepsTransitPackage(
        bool isSameCompanyInternalTransfer,
        bool isInterCompanyReceipt,
        bool hasRejectedStock)
    {
        if (isInterCompanyReceipt || !isSameCompanyInternalTransfer)
            return false;

        return !hasRejectedStock;
    }

    /// <summary>
    /// Resolves how a receipt row's rejected Serial &amp; Batch Bundle should be updated when qty or
    /// rejected warehouse changes per ERPNext PR #68787 (<c>BuyingController.set_rejected_package</c>):
    /// - Zero rejected qty -> Remove existing bundle.
    /// - Existing bundle already in target rejected warehouse -> Resize in place.
    /// - Target rejected warehouse changed (or no existing bundle) -> RecreateAtNewWarehouse (moving selected rejected batches).
    /// - Target rejected warehouse cleared -> Remove.
    /// </summary>
    public static RejectedPackageAction ResolveRejectedPackageAction(
        decimal rejectedStockQty,
        Guid? existingRejectedBundleId,
        Guid? existingRejectedBundleWarehouseId,
        Guid? currentRejectedWarehouseId)
    {
        if (rejectedStockQty <= 0m)
            return RejectedPackageAction.Remove;

        if (existingRejectedBundleId.HasValue
            && existingRejectedBundleId.Value != Guid.Empty
            && existingRejectedBundleWarehouseId == currentRejectedWarehouseId
            && currentRejectedWarehouseId.HasValue)
        {
            return RejectedPackageAction.Resize;
        }

        if (currentRejectedWarehouseId.HasValue && currentRejectedWarehouseId.Value != Guid.Empty)
            return RejectedPackageAction.RecreateAtNewWarehouse;

        return RejectedPackageAction.Remove;
    }

    /// <summary>
    /// Computes the unrounded and posted stock quantities remaining on a receipt row in
    /// <paramref name="warehouseId"/> across the original receipt row and its other submitted returns
    /// per ERPNext PR #67194 (<c>BuyingController.get_receipt_row_left_to_return</c>):
    /// ignores rows that posted no SLE in <paramref name="warehouseId"/> (such as non-stock debit notes)
    /// and includes both accepted (<c>AcceptedWarehouseId</c>) and rejected (<c>RejectedWarehouseId</c>) legs.
    /// </summary>
    public static (decimal UnroundedLeftStockQty, decimal PostedLeftStockQty) CalculateReceiptRowLeftToReturn(
        Guid warehouseId,
        IReadOnlyDictionary<Guid, decimal> postedSleQtyByRowId,
        IEnumerable<PurchaseReceiptReturnLegRow> receiptAndOtherReturnRows,
        int stockQtyPrecision = 4)
    {
        decimal unroundedLeft = 0m;
        foreach (var row in receiptAndOtherReturnRows)
        {
            if (!postedSleQtyByRowId.ContainsKey(row.RowId))
                continue;

            var factor = row.ConversionFactor > 0m ? row.ConversionFactor : 1m;
            if (row.AcceptedWarehouseId == warehouseId)
            {
                unroundedLeft += row.Qty * factor;
            }

            if (row.RejectedWarehouseId == warehouseId)
            {
                unroundedLeft += row.RejectedQty * factor;
            }
        }

        var postedLeft = Math.Round(postedSleQtyByRowId.Values.Sum(), stockQtyPrecision, MidpointRounding.AwayFromZero);
        return (unroundedLeft, postedLeft);
    }

    /// <summary>
    /// Caps the negative stock quantity a Purchase Receipt or Purchase Invoice return row takes back
    /// from a warehouse so split returns never take more stock out than the original receipt row put in
    /// per ERPNext PR #67194 (<c>BuyingController.get_accepted_stock_qty</c> &amp; <c>get_return_stock_qty</c>):
    /// - Non-returns and rows with a Serial &amp; Batch Bundle return un-capped rounded stock qty.
    /// - Cancelled returns reverse their exact posted return SLE qty when present.
    /// - Final partial return whose unrounded remainder reaches &lt;= 0 takes all remaining posted stock (<c>-postedLeft</c>).
    /// - Intermediate partial returns clamp to <c>Math.Max(stockQty, -postedLeft)</c>.
    /// </summary>
    public static decimal CalculateCappedPurchaseReturnStockQty(
        bool isReturn,
        bool hasSerialAndBatchBundle,
        bool isCancelled,
        decimal? postedReturnSleQty,
        decimal returnQty,
        decimal conversionFactor,
        decimal unroundedLeftToReturn,
        decimal postedLeftToReturnStockQty,
        int stockQtyPrecision = 4)
    {
        var factor = conversionFactor > 0m ? conversionFactor : 1m;
        var stockQty = Math.Round(returnQty * factor, stockQtyPrecision, MidpointRounding.AwayFromZero);

        if (!isReturn || hasSerialAndBatchBundle)
            return stockQty;

        if (isCancelled)
        {
            return postedReturnSleQty.HasValue && postedReturnSleQty.Value != 0m
                ? postedReturnSleQty.Value
                : stockQty;
        }

        var postedLeft = Math.Round(postedLeftToReturnStockQty, stockQtyPrecision, MidpointRounding.AwayFromZero);
        if (postedLeft <= 0m)
            return stockQty;

        var unreturnedStockQty = Math.Round(
            unroundedLeftToReturn + returnQty * factor,
            stockQtyPrecision,
            MidpointRounding.AwayFromZero);

        if (unreturnedStockQty <= 0m)
            return -postedLeft;

        return Math.Max(stockQty, -postedLeft);
    }

    /// <summary>
    /// Computes the outgoing / Stock Received But Not Billed reversal amount for a non-internal return
    /// from a Rejected Warehouse against a Purchase Receipt row that also had accepted qty per ERPNext PR #68080
    /// (<c>PurchaseReceiptGLComposer</c>):
    /// a receipt with accepted qty credited its rejected stock at net rate without charges, so returning
    /// from the rejected warehouse reverses <c>stockQty * baseNetRate / conversionFactor</c>.
    /// Returns <c>null</c> when the special rule does not apply.
    /// </summary>
    public static decimal? CalculateRejectedWarehouseReturnCreditAmount(
        bool isReturn,
        bool returnQtyFromRejectedWarehouse,
        bool isInternalTransfer,
        Guid? originalPurchaseReceiptItemId,
        decimal originalReceiptAcceptedQty,
        decimal stockQty,
        decimal baseNetRate,
        decimal conversionFactor)
    {
        if (!isReturn
            || !returnQtyFromRejectedWarehouse
            || isInternalTransfer
            || !originalPurchaseReceiptItemId.HasValue
            || originalPurchaseReceiptItemId.Value == Guid.Empty
            || originalReceiptAcceptedQty == 0m)
        {
            return null;
        }

        var factor = conversionFactor > 0m ? conversionFactor : 1m;
        return stockQty * baseNetRate / factor;
    }

    /// <summary>
    /// Identifies which Purchase Receipt rows were received at their linked Purchase Invoice's net rate
    /// (so exchange-rate difference GL entries apply and reverse on return) per ERPNext PR #67798
    /// (<c>purchase_receipt/services/gl_composer.py: get_rows_at_invoice_rate</c>):
    /// - For normal receipts: matches rows where <c>row.NetRate == invoiceItemNetRate</c>.
    /// - For return receipts: follows each return row's original Purchase Receipt row
    ///   (<c>originalReceiptRow.NetRate == invoiceItemNetRate</c>) so returning a receipt made from a
    ///   foreign-currency invoice reverses the exchange-rate difference even when the return rate differs.
    /// </summary>
    public static HashSet<Guid> ResolveRowsReceivedAtPurchaseInvoiceNetRate(
        bool isReturn,
        IEnumerable<(Guid RowId, Guid? PurchaseInvoiceItemId, Guid? OriginalPurchaseReceiptItemId, decimal NetRate)> currentRows,
        IReadOnlyDictionary<Guid, decimal> invoiceItemNetRateById,
        IEnumerable<(Guid OriginalReceiptItemId, Guid? PurchaseInvoiceItemId, decimal NetRate)>? originalReceiptRows = null)
    {
        var matched = new HashSet<Guid>();
        if (!isReturn)
        {
            foreach (var row in currentRows)
            {
                if (row.PurchaseInvoiceItemId.HasValue
                    && invoiceItemNetRateById.TryGetValue(row.PurchaseInvoiceItemId.Value, out var invoiceRate)
                    && row.NetRate == invoiceRate)
                {
                    matched.Add(row.RowId);
                }
            }

            return matched;
        }

        var originalMatchedIds = new HashSet<Guid>();
        if (originalReceiptRows != null)
        {
            foreach (var orig in originalReceiptRows)
            {
                if (orig.PurchaseInvoiceItemId.HasValue
                    && invoiceItemNetRateById.TryGetValue(orig.PurchaseInvoiceItemId.Value, out var invoiceRate)
                    && orig.NetRate == invoiceRate)
                {
                    originalMatchedIds.Add(orig.OriginalReceiptItemId);
                }
            }
        }

        foreach (var row in currentRows)
        {
            if (row.OriginalPurchaseReceiptItemId.HasValue
                && originalMatchedIds.Contains(row.OriginalPurchaseReceiptItemId.Value))
            {
                matched.Add(row.RowId);
            }
        }

        return matched;
    }

    /// <summary>
    /// Refuses a Purchase Receipt / stock-updating Purchase Invoice return from a warehouse the original
    /// receipt row did not stock unless that warehouse holds enough quantity of the item at the exact
    /// receipt return rate per ERPNext PR #67530 (<c>sales_and_purchase_return.py: validate_return_warehouse_stock</c>).
    /// Non-moved rows sharing the same <c>(ItemId, WarehouseId, Rate)</c> consume the warehouse's stock first,
    /// and moved rows are validated last.
    /// </summary>
    public static void ValidateReturnWarehouseStockAtReceiptRate(
        string returnAgainstDocType,
        string returnAgainstDocName,
        IReadOnlyList<PurchaseReturnMovedWarehouseRow> returnRows,
        Func<Guid, Guid, decimal, decimal> getQtyHeldAtRate,
        int stockQtyPrecision = 4,
        int ratePrecision = 4)
    {
        if (returnRows == null || returnRows.Count == 0)
            return;

        var movedSet = returnRows
            .Where(r => r.IsMovedWarehouse)
            .Select(r => (r.ItemId, r.WarehouseId))
            .ToHashSet();

        if (movedSet.Count == 0)
            return;

        // Non-moved rows sharing a moved row's (item, warehouse) go first; moved rows last
        var ordered = returnRows
            .Where(r => movedSet.Contains((r.ItemId, r.WarehouseId)))
            .OrderBy(r => r.IsMovedWarehouse ? 1 : 0)
            .ThenBy(r => r.RowIdx)
            .ToList();

        var qtyLeft = new Dictionary<(Guid ItemId, Guid WarehouseId, decimal Rate), decimal>();

        foreach (var row in ordered)
        {
            var rate = Math.Round(row.ReceiptReturnRate, ratePrecision, MidpointRounding.AwayFromZero);
            var key = (row.ItemId, row.WarehouseId, rate);
            if (!qtyLeft.ContainsKey(key))
            {
                qtyLeft[key] = getQtyHeldAtRate(row.ItemId, row.WarehouseId, rate);
            }

            var factor = string.Equals(row.Uom, row.StockUom, StringComparison.OrdinalIgnoreCase)
                ? 1m
                : (row.ConversionFactor > 0m ? row.ConversionFactor : 1m);
            var returnStockQty = Math.Abs(Math.Round(row.Qty * factor, stockQtyPrecision, MidpointRounding.AwayFromZero));
            qtyLeft[key] -= returnStockQty;

            if (row.IsMovedWarehouse && Math.Round(qtyLeft[key], stockQtyPrecision, MidpointRounding.AwayFromZero) < 0m)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("rowIdx", row.RowIdx)
                    .WithData("itemCode", row.ItemCode)
                    .WithData("warehouse", row.WarehouseName)
                    .WithData("originalWarehouse", row.OriginalReceiptWarehouseName)
                    .WithData("rate", rate)
                    .WithData(
                        "detail",
                        $"Row #{row.RowIdx}: {row.WarehouseName} does not hold enough of item {row.ItemCode} at the rate of {rate}, at which {returnAgainstDocType} {returnAgainstDocName} received it. Move the goods back to {row.OriginalReceiptWarehouseName} and return them from there.");
            }
        }
    }

    /// <summary>
    /// Determines whether rejected material on a Purchase Receipt row gets its own booked stock/GL entry
    /// per ERPNext PR #66966 (<c>gl_composer.py: has_booked_rejected_material</c>):
    /// returns <c>true</c> only when <paramref name="rejectedQty"/> != 0, rejected material valuation is enabled,
    /// AND the rejected material actually leaves the in-transit <paramref name="fromWarehouseId"/>
    /// (i.e. <paramref name="rejectedWarehouseId"/> != <paramref name="fromWarehouseId"/>).
    /// </summary>
    public static bool HasBookedRejectedMaterial(
        decimal rejectedQty,
        bool isRejectedMaterialValued,
        Guid? fromWarehouseId,
        Guid? rejectedWarehouseId)
    {
        if (rejectedQty == 0m || !isRejectedMaterialValued)
        {
            return false;
        }

        return !(fromWarehouseId.HasValue
            && fromWarehouseId.Value != Guid.Empty
            && rejectedWarehouseId.HasValue
            && rejectedWarehouseId.Value == fromWarehouseId.Value);
    }

    /// <summary>
    /// Sums <c>StockValueDifference</c> across all active (non-cancelled) Stock Ledger Entries for a
    /// Purchase Receipt row in a warehouse per ERPNext PR #66966 (<c>purchase_receipt.py: get_stock_value_difference</c>):
    /// a row whose rejected material stays in the in-transit warehouse can post two SLEs in that warehouse,
    /// so all active SLEs for the row/warehouse must be summed rather than reading only the first row.
    /// </summary>
    public static decimal SumStockValueDifferenceForRowInWarehouse(
        Guid voucherId,
        Guid voucherDetailId,
        Guid warehouseId,
        IEnumerable<(Guid VoucherId, Guid VoucherDetailId, Guid WarehouseId, bool IsCancelled, decimal StockValueDifference)>? ledgerEntries)
    {
        if (ledgerEntries == null)
        {
            return 0m;
        }

        return ledgerEntries
            .Where(e => !e.IsCancelled
                && e.VoucherId == voucherId
                && e.VoucherDetailId == voucherDetailId
                && e.WarehouseId == warehouseId)
            .Sum(e => e.StockValueDifference);
    }

    /// <summary>
    /// Populates missing <c>ReceivedQty</c> (<c>acceptedQty + rejectedQty</c>) BEFORE converting to
    /// stock UOM on Purchase Receipt or stock-updating Purchase Invoice rows per ERPNext PR #67433
    /// (<c>buying_controller.py: set_received_qty</c>), returning both the resolved <c>ReceivedQty</c>
    /// and <c>ReceivedStockQty</c>.
    /// </summary>
    public static (decimal ReceivedQty, decimal ReceivedStockQty) PopulateReceivedQtyBeforeStockUomConversion(
        bool isPurchaseReceiptOrUpdateStockInvoice,
        decimal existingReceivedQty,
        decimal acceptedQty,
        decimal rejectedQty,
        decimal conversionFactor,
        int receivedQtyPrecision = 4,
        int stockQtyPrecision = 4)
    {
        var receivedQty = existingReceivedQty;
        if (isPurchaseReceiptOrUpdateStockInvoice
            && receivedQty == 0m
            && (acceptedQty != 0m || rejectedQty != 0m))
        {
            receivedQty = Math.Round(acceptedQty + rejectedQty, receivedQtyPrecision, MidpointRounding.AwayFromZero);
        }

        var factor = conversionFactor > 0m ? conversionFactor : 1m;
        var receivedStockQty = Math.Round(receivedQty * factor, stockQtyPrecision, MidpointRounding.AwayFromZero);
        return (receivedQty, receivedStockQty);
    }

    /// <summary>
    /// Resolves the transit stock quantity for an internal Purchase Receipt/Invoice row across normal
    /// submit, cancel, and Landed Cost Voucher / repost replays per ERPNext PR #68211
    /// (<c>buying_controller.py: get_qty_for_transit</c> / <c>get_posted_qty</c>):
    /// - Cancelled doc: reverses the active posted transit qty (<c>-activePostedQty</c>).
    /// - Repost / LCV replay: when an earlier cancelled SLE exists (earliest by creation), preserves
    ///   what the row originally moved out of transit (<c>-earliestCancelledPostedQty</c>).
    /// - Otherwise on returns, caps by remaining returnable qty when positive.
    /// </summary>
    public static decimal ResolveInternalReceiptTransitQtyOnRepost(
        bool isCancelledDoc,
        bool isReturn,
        decimal requestedQty,
        decimal? activePostedQty = null,
        decimal? earliestCancelledPostedQty = null,
        decimal? qtyLeftToReturn = null)
    {
        if (isCancelledDoc)
        {
            return activePostedQty.HasValue && activePostedQty.Value != 0m
                ? -activePostedQty.Value
                : requestedQty;
        }

        if (earliestCancelledPostedQty.HasValue && earliestCancelledPostedQty.Value != 0m)
        {
            return -earliestCancelledPostedQty.Value;
        }

        if (isReturn && qtyLeftToReturn.HasValue && qtyLeftToReturn.Value > 0m)
        {
            return Math.Max(requestedQty, -qtyLeftToReturn.Value);
        }

        return requestedQty;
    }

    /// <summary>
    /// Determines whether an internal transfer Purchase Receipt or stock-updating Purchase Invoice
    /// should create a transfer Serial &amp; Batch package per ERPNext PR #67725
    /// (<c>BuyingController.create_package_for_transfer</c>):
    /// skips package creation when <paramref name="isReturn"/> is true.
    /// </summary>
    public static bool ShouldCreateTransferPackageForReceipt(
        bool isInternalTransfer,
        bool isReturn,
        bool isPurchaseReceipt,
        bool isPurchaseInvoiceWithUpdateStock)
    {
        if (isReturn)
        {
            return false;
        }

        return isInternalTransfer && (isPurchaseReceipt || isPurchaseInvoiceWithUpdateStock);
    }

    /// <summary>
    /// Copies source row references onto a Purchase Receipt return row per ERPNext PR #67725
    /// (<c>sales_and_purchase_return.py: make_return_doc</c>):
    /// preserves <paramref name="sourceDeliveryNoteItemId"/> (and <paramref name="sourceDeliveryNotePackedItemId"/>)
    /// alongside <paramref name="sourcePurchaseOrderItemId"/>, <paramref name="sourceRejectedWarehouseId"/>,
    /// and <paramref name="sourcePurchaseReceiptItemId"/> so inter-company receipt returns keep their
    /// Delivery Note row link.
    /// </summary>
    public static PurchaseReceiptReturnRowLinks CopyReturnRowDeliveryNoteLinks(
        Guid? sourcePurchaseOrderItemId,
        Guid? sourceRejectedWarehouseId,
        Guid sourcePurchaseReceiptItemId,
        Guid? sourceDeliveryNoteItemId,
        Guid? sourceDeliveryNotePackedItemId = null)
    {
        return new PurchaseReceiptReturnRowLinks(
            PurchaseOrderItemId: sourcePurchaseOrderItemId,
            RejectedWarehouseId: sourceRejectedWarehouseId,
            PurchaseReceiptItemId: sourcePurchaseReceiptItemId,
            DeliveryNoteItemId: sourceDeliveryNoteItemId,
            DeliveryNotePackedItemId: sourceDeliveryNotePackedItemId);
    }

    /// <summary>
    /// Identifies a non-stock Purchase Invoice return row referencing an original invoice row
    /// (a rate-difference debit note) per ERPNext PR #70713 (<c>billing_status.py: is_invoice_debit_note</c>).
    /// </summary>
    public static bool IsInvoiceDebitNote(
        bool isReturn,
        bool updateStock,
        Guid? purchaseInvoiceItemId)
    {
        return isReturn
            && !updateStock
            && purchaseInvoiceItemId.HasValue
            && purchaseInvoiceItemId.Value != Guid.Empty;
    }

    /// <summary>
    /// Computes how much returned receipt quantity remains unbilled on return receipts and can therefore
    /// be covered by invoice debit notes per ERPNext PR #70713
    /// (<c>billing_status.py: get_returned_qty_left_for_invoice_debit_notes</c>).
    /// </summary>
    public static Dictionary<Guid, decimal> ComputeReturnedQtyLeftForInvoiceDebitNotes(
        IReadOnlyDictionary<Guid, decimal> returnedQtyByPrItem,
        IReadOnlyDictionary<Guid, decimal>? billedOnReturnsByPrItem = null)
    {
        var result = new Dictionary<Guid, decimal>();
        if (returnedQtyByPrItem == null)
        {
            return result;
        }

        foreach (var (prItemId, returnedQty) in returnedQtyByPrItem)
        {
            var billedOnReturns = billedOnReturnsByPrItem != null && billedOnReturnsByPrItem.TryGetValue(prItemId, out var billed)
                ? billed
                : 0m;
            result[prItemId] = Math.Max(returnedQty - billedOnReturns, 0m);
        }

        return result;
    }

    /// <summary>
    /// Computes billed amount and billed qty per Purchase Receipt row so rate-only invoice debit notes
    /// reduce billed amount (lowering receipt incoming rate) without reducing billed qty, except up to
    /// any remaining unbilled returned receipt quantity
    /// (ERPNext PR #70713 / <c>billing_status.py: get_billed_qty_amount_against_purchase_receipt</c>).
    /// </summary>
    public static Dictionary<Guid, PurchaseReceiptBilledQtyAmount> ComputeBilledQtyAndAmountForPurchaseReceiptRows(
        IEnumerable<PurchaseInvoiceReceiptRowSnapshot> invoiceRows,
        IReadOnlyDictionary<Guid, decimal>? returnedQtyLeftForDebitNotes = null)
    {
        var result = new Dictionary<Guid, PurchaseReceiptBilledQtyAmount>();
        if (invoiceRows == null)
        {
            return result;
        }

        foreach (var group in invoiceRows.GroupBy(r => r.PurchaseReceiptItemId))
        {
            var amount = 0m;
            var qty = 0m;
            var debitNoteQty = 0m;

            foreach (var row in group)
            {
                amount += row.BaseNetAmount;
                if (IsInvoiceDebitNote(row.IsReturn, row.UpdateStock, row.PurchaseInvoiceItemId))
                {
                    debitNoteQty += -row.Qty;
                }
                else
                {
                    qty += row.Qty;
                }
            }

            if (debitNoteQty > 0m && returnedQtyLeftForDebitNotes != null
                && returnedQtyLeftForDebitNotes.TryGetValue(group.Key, out var returnedLeft)
                && returnedLeft > 0m)
            {
                qty -= Math.Min(debitNoteQty, returnedLeft);
                // Drop tiny float/decimal residue after debit-note deduction, keeping every other qty exact (ERPNext PR #71622)
                if (Math.Round(qty, 9, MidpointRounding.AwayFromZero) == 0m)
                {
                    qty = 0m;
                }
            }

            result[group.Key] = new PurchaseReceiptBilledQtyAmount(amount, qty);
        }

        return result;
    }

    /// <summary>
    /// Computes returned quantity per Purchase Receipt Item in the receipt row's UOM
    /// per ERPNext PR #71622 (<c>billing_status.py: get_item_wise_returned_qty</c>):
    /// sums <c>Abs(returnRow.Qty) * returnFactor</c> across all submitted accepted-warehouse return rows first,
    /// then divides once by <c>receiptRow.ConversionFactor</c> (without rounding intermediate returns).
    /// </summary>
    public static Dictionary<Guid, decimal> ComputeItemWiseReturnedQtyInReceiptUom(
        IEnumerable<PurchaseReceiptReturnUomRow>? returnRows,
        IReadOnlyDictionary<Guid, decimal>? receiptRowConversionFactors)
    {
        var result = new Dictionary<Guid, decimal>();
        if (returnRows == null || receiptRowConversionFactors == null || receiptRowConversionFactors.Count == 0)
        {
            return result;
        }

        foreach (var group in returnRows
            .Where(r => r.IsSubmitted
                && r.IsReturn
                && !r.ReturnQtyFromRejectedWarehouse
                && receiptRowConversionFactors.ContainsKey(r.OriginalPurchaseReceiptItemId))
            .GroupBy(r => r.OriginalPurchaseReceiptItemId))
        {
            var receiptFactor = receiptRowConversionFactors[group.Key];
            if (receiptFactor <= 0m)
            {
                receiptFactor = 1m;
            }

            var totalReturnedStockQty = group.Sum(r =>
            {
                var returnFactor = r.ConversionFactor > 0m ? r.ConversionFactor : 1m;
                return Math.Abs(r.Qty) * returnFactor;
            });

            result[group.Key] = totalReturnedStockQty / receiptFactor;
        }

        return result;
    }

    /// <summary>
    /// Computes unbilled returned receipt quantity available to be covered by invoice debit notes,
    /// converting both return receipt rows and invoices billed on return receipts into each original
    /// receipt row's UOM per ERPNext PR #71622 (<c>billing_status.py: get_returned_qty_left_for_invoice_debit_notes</c>).
    /// </summary>
    public static Dictionary<Guid, decimal> ComputeReturnedQtyLeftForInvoiceDebitNotes(
        IEnumerable<PurchaseReceiptReturnUomRow>? returnRows,
        IEnumerable<PurchaseInvoiceReturnUomRow>? billedOnReturnInvoiceRows,
        IReadOnlyDictionary<Guid, decimal>? receiptRowConversionFactors)
    {
        var returnedByPrItem = ComputeItemWiseReturnedQtyInReceiptUom(returnRows, receiptRowConversionFactors);
        if (returnedByPrItem.Count == 0 || receiptRowConversionFactors == null)
        {
            return returnedByPrItem;
        }

        var eligibleReturnRowToOriginal = (returnRows ?? Enumerable.Empty<PurchaseReceiptReturnUomRow>())
            .Where(r => r.IsSubmitted
                && r.IsReturn
                && !r.ReturnQtyFromRejectedWarehouse
                && r.ReturnReceiptItemId != Guid.Empty
                && receiptRowConversionFactors.ContainsKey(r.OriginalPurchaseReceiptItemId))
            .GroupBy(r => r.ReturnReceiptItemId)
            .ToDictionary(g => g.Key, g => g.First().OriginalPurchaseReceiptItemId);

        var billedOnReturnsByPrItem = new Dictionary<Guid, decimal>();
        if (billedOnReturnInvoiceRows != null && eligibleReturnRowToOriginal.Count > 0)
        {
            foreach (var group in billedOnReturnInvoiceRows
                .Where(inv => inv.IsSubmitted && eligibleReturnRowToOriginal.ContainsKey(inv.ReturnReceiptItemId))
                .GroupBy(inv => eligibleReturnRowToOriginal[inv.ReturnReceiptItemId]))
            {
                var receiptFactor = receiptRowConversionFactors[group.Key];
                if (receiptFactor <= 0m)
                {
                    receiptFactor = 1m;
                }

                var totalBilledStockQty = group.Sum(inv =>
                {
                    var invFactor = inv.ConversionFactor > 0m ? inv.ConversionFactor : 1m;
                    return Math.Abs(inv.Qty) * invFactor;
                });

                billedOnReturnsByPrItem[group.Key] = totalBilledStockQty / receiptFactor;
            }
        }

        return ComputeReturnedQtyLeftForInvoiceDebitNotes(returnedByPrItem, billedOnReturnsByPrItem);
    }

    /// <summary>
    /// Validates Purchase Receipt over-billing allowance per ERPNext PR #65432
    /// (<c>purchase_receipt/services/billing_status.py: get_percent_billed_by_amount</c>):
    /// computes <c>Round((billedAmount / billableAmount) * 100 - 100, 2)</c> without intermediate
    /// 2-decimal truncation on the ratio so billing at the exact allowance limit is never rejected.
    /// </summary>
    public static void ValidateOverBillingAllowance(
        string receiptItemReference,
        string itemCode,
        decimal billedAmount,
        decimal billableAmount,
        decimal overBillingAllowancePercent,
        bool hasRoleAllowedToOverBill = false)
    {
        if (billableAmount <= 0m || billedAmount <= billableAmount)
        {
            return;
        }

        var perOverBilled = Math.Round((billedAmount / billableAmount) * 100m - 100m, 2, MidpointRounding.AwayFromZero);
        if (perOverBilled > overBillingAllowancePercent && !hasRoleAllowedToOverBill)
        {
            var excess = Math.Round(perOverBilled - overBillingAllowancePercent, 2, MidpointRounding.AwayFromZero);
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("receiptItem", receiptItemReference)
                .WithData("itemCode", itemCode)
                .WithData("excessPercent", excess)
                .WithData("detail",
                    $"Over Billing Allowance exceeded for Purchase Receipt Item {receiptItemReference} ({itemCode}) by {excess}%.");
        }
    }

    /// <summary>
    /// Computes posted-to-replayed provision scaling factors (<c>OpenFactor</c>, <c>ReversedFactor</c>)
    /// per ERPNext PR #61568 (<c>get_posted_to_replayed_factors</c>) so provisional accounting reversals
    /// scale strictly to the actually posted provision balances and never over-reverse.
    /// </summary>
    public static (decimal OpenFactor, decimal ReversedFactor) CalculatePostedToReplayedProvisionFactors(
        decimal postedBookedAmount,
        decimal postedReversedAmount,
        decimal replayedOpenAmount,
        decimal replayedReversedAmount)
    {
        var openRemainingPosted = postedBookedAmount - postedReversedAmount;
        var openFactor = replayedOpenAmount != 0m ? openRemainingPosted / replayedOpenAmount : 0m;
        var reversedFactor = replayedReversedAmount != 0m ? postedReversedAmount / replayedReversedAmount : 0m;
        return (openFactor, reversedFactor);
    }

    /// <summary>
    /// Scopes invoiced quantities strictly to a single Purchase Receipt's rows when shared multi-receipt
    /// <paramref name="invoicedByReceiptItemId"/> contains rows from sibling receipts per ERPNext PR #72188
    /// (<c>purchase_receipt/services/billing_status.py: get_invoiced_qty</c>).
    /// Direct Purchase-Invoice-linked receipt rows use their own <c>Qty</c>.
    /// </summary>
    public static Dictionary<Guid, decimal> FilterReceiptInvoicedQuantities(
        IReadOnlyList<(Guid ReceiptItemId, decimal Qty, Guid? PurchaseInvoiceItemId)> receiptItems,
        IReadOnlyDictionary<Guid, decimal> invoicedByReceiptItemId)
    {
        var result = new Dictionary<Guid, decimal>();
        foreach (var item in receiptItems)
        {
            if (item.PurchaseInvoiceItemId.HasValue)
            {
                result[item.ReceiptItemId] = item.Qty;
            }
            else if (invoicedByReceiptItemId.TryGetValue(item.ReceiptItemId, out var qty))
            {
                result[item.ReceiptItemId] = qty;
            }
        }

        return result;
    }

    /// <summary>
    /// Validates over-billing on a Purchase Receipt row during billing percentage calculation,
    /// allowing repair/recalculation callers to disable enforcement via <paramref name="validateOverBilling"/>
    /// so already over-billed receipts do not abort repair batches per ERPNext PR #72188
    /// (<c>billing_status.py: get_percent_billed_by_amount</c>).
    /// </summary>
    public static void ValidateReceiptRowOverBilling(
        decimal itemAmount,
        decimal rejectedAmount,
        decimal billedAmount,
        decimal overBillingAllowance,
        bool hasOverBillRole,
        bool validateOverBilling = true)
    {
        if (!validateOverBilling)
        {
            return;
        }

        var totalAmount = itemAmount + rejectedAmount;
        if (totalAmount == 0m || billedAmount <= totalAmount)
        {
            return;
        }

        var perOverBilled = Math.Round((billedAmount / totalAmount * 100m) - 100m, 2, MidpointRounding.AwayFromZero);
        if (perOverBilled > overBillingAllowance && !hasOverBillRole)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("billedAmount", billedAmount)
                .WithData("totalAmount", totalAmount)
                .WithData("perOverBilled", perOverBilled)
                .WithData("allowance", overBillingAllowance)
                .WithData("detail",
                    $"Over-billing of {perOverBilled:F2}% exceeds allowed over-billing allowance ({overBillingAllowance:F2}%).");
        }
    }

    /// <summary>
    /// Builds balanced exchange-rate difference GL legs between Stock Received But Not Billed (SRNB)
    /// and Exchange Gain/Loss when a pre-billed Purchase Receipt is booked at a different exchange rate
    /// than its Purchase Invoice per ERPNext PR #67455 (<c>purchase_receipt/services/gl_composer.py</c>):
    /// rounds <c>qty * netRate * (invoiceExchangeRate - receiptExchangeRate)</c> to currency precision
    /// and ensures both legs carry matching company-currency and account-currency debit/credit amounts.
    /// </summary>
    public static IReadOnlyList<PurchaseReceiptExchangeDiffGlLeg> BuildExchangeRateDifferenceGlLegs(
        Guid srnbAccountId,
        Guid exchangeGainLossAccountId,
        decimal qty,
        decimal netRate,
        decimal invoiceExchangeRate,
        decimal receiptExchangeRate,
        int precision = 2)
    {
        if (invoiceExchangeRate == receiptExchangeRate)
        {
            return Array.Empty<PurchaseReceiptExchangeDiffGlLeg>();
        }

        var discrepancy = Math.Round(
            qty * netRate * (invoiceExchangeRate - receiptExchangeRate),
            precision,
            MidpointRounding.AwayFromZero);

        if (discrepancy == 0m)
        {
            return Array.Empty<PurchaseReceiptExchangeDiffGlLeg>();
        }

        var absAmount = Math.Abs(discrepancy);
        var srnbIsCredit = discrepancy > 0m;

        return new[]
        {
            new PurchaseReceiptExchangeDiffGlLeg(
                AccountId: srnbAccountId,
                Debit: srnbIsCredit ? 0m : absAmount,
                Credit: srnbIsCredit ? absAmount : 0m,
                DebitInAccountCurrency: srnbIsCredit ? 0m : absAmount,
                CreditInAccountCurrency: srnbIsCredit ? absAmount : 0m),
            new PurchaseReceiptExchangeDiffGlLeg(
                AccountId: exchangeGainLossAccountId,
                Debit: srnbIsCredit ? absAmount : 0m,
                Credit: srnbIsCredit ? 0m : absAmount,
                DebitInAccountCurrency: srnbIsCredit ? absAmount : 0m,
                CreditInAccountCurrency: srnbIsCredit ? 0m : absAmount)
        };
    }

    /// <summary>
    /// Aggregates non-cancelled Purchase Receipt Stock Ledger Entry value differences by
    /// <c>(VoucherDetailId, WarehouseId)</c> in a single pass per ERPNext PR #70597
    /// (<c>purchase_receipt.py: get_stock_value_differences</c>), replacing per-row SLE lookups.
    /// </summary>
    public static Dictionary<(Guid VoucherDetailId, Guid WarehouseId), decimal> AggregateStockValueDifferencesByRowAndWarehouse(
        IEnumerable<ReceiptStockValueDiffRow>? rows)
    {
        var map = new Dictionary<(Guid VoucherDetailId, Guid WarehouseId), decimal>();
        if (rows == null)
        {
            return map;
        }

        foreach (var row in rows)
        {
            if (row.IsCancelled)
            {
                continue;
            }

            var key = (row.VoucherDetailId, row.WarehouseId);
            map[key] = map.GetValueOrDefault(key, 0m) + row.StockValueDifference;
        }

        return map;
    }
}

public readonly record struct PurchaseReceiptExchangeDiffGlLeg(
    Guid AccountId,
    decimal Debit,
    decimal Credit,
    decimal DebitInAccountCurrency,
    decimal CreditInAccountCurrency);

public readonly record struct ReceiptStockValueDiffRow(
    Guid VoucherDetailId,
    Guid WarehouseId,
    decimal StockValueDifference,
    bool IsCancelled = false);

public readonly record struct PurchaseReceiptReturnUomRow(
    Guid ReturnReceiptItemId,
    Guid OriginalPurchaseReceiptItemId,
    decimal Qty,
    decimal ConversionFactor,
    bool IsSubmitted = true,
    bool IsReturn = true,
    bool ReturnQtyFromRejectedWarehouse = false);

public readonly record struct PurchaseInvoiceReturnUomRow(
    Guid ReturnReceiptItemId,
    decimal Qty,
    decimal ConversionFactor,
    bool IsSubmitted = true);

public readonly record struct PurchaseValuationTaxCharge(
    string ChargeType,
    bool AllocateByItemWiseTax,
    decimal BaseTaxAmountAfterDiscount,
    IReadOnlyDictionary<int, decimal>? ItemWiseTaxAmounts = null);

public readonly record struct PurchaseInvoiceReceiptRowSnapshot(
    Guid PurchaseReceiptItemId,
    decimal BaseNetAmount,
    decimal Qty,
    bool IsReturn,
    bool UpdateStock,
    Guid? PurchaseInvoiceItemId);

public readonly record struct PurchaseReceiptBilledQtyAmount(
    decimal Amount,
    decimal Qty);

public readonly record struct PurchaseReceiptReturnRowLinks(
    Guid? PurchaseOrderItemId,
    Guid? RejectedWarehouseId,
    Guid PurchaseReceiptItemId,
    Guid? DeliveryNoteItemId,
    Guid? DeliveryNotePackedItemId);

public sealed record PurchaseReturnMovedWarehouseRow(
    int RowIdx,
    Guid ItemId,
    string ItemCode,
    Guid WarehouseId,
    string WarehouseName,
    string OriginalReceiptWarehouseName,
    bool IsMovedWarehouse,
    decimal Qty,
    string Uom,
    string StockUom,
    decimal ConversionFactor,
    decimal ReceiptReturnRate);

public readonly record struct PurchaseReceiptReturnLegRow(
    Guid RowId,
    decimal Qty,
    decimal RejectedQty,
    decimal ConversionFactor,
    Guid? AcceptedWarehouseId,
    Guid? RejectedWarehouseId);

public enum RejectedPackageAction
{
    Remove = 0,
    Resize = 1,
    RecreateAtNewWarehouse = 2
}
