using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Sales.DomainServices;

/// <summary>
/// Domain service for Sales Invoice business rules.
/// Validates return documents (credit notes), over-billing, cancel guards,
/// and credit note outstanding reduction.
/// Mirrors PurchaseInvoiceManager for purchasing parity.
/// </summary>
public class SalesInvoiceManager : DomainService
{
    private readonly IRepository<SalesInvoice, Guid> _invoiceRepository;
    private readonly IRepository<SalesOrder, Guid> _orderRepository;
    private readonly IRepository<Item, Guid> _itemRepository;
    private readonly IRepository<Company, Guid>? _companyRepository;
    private readonly SerialNoValidationService? _serialNoValidationService;
    private readonly ProductBundleDecompositionService? _bundleDecompositionService;

    public SalesInvoiceManager(
        IRepository<SalesInvoice, Guid> invoiceRepository,
        IRepository<SalesOrder, Guid> orderRepository,
        IRepository<Item, Guid> itemRepository,
        IRepository<Company, Guid>? companyRepository = null,
        SerialNoValidationService? serialNoValidationService = null,
        ProductBundleDecompositionService? bundleDecompositionService = null)
    {
        _invoiceRepository = invoiceRepository;
        _orderRepository = orderRepository;
        _itemRepository = itemRepository;
        _companyRepository = companyRepository;
        _serialNoValidationService = serialNoValidationService;
        _bundleDecompositionService = bundleDecompositionService;
    }

    /// <summary>
    /// Mandatory SO linkage: every SI item must reference a Sales Order.
    /// Per ERPNext accounts/doctype/sales_invoice/sales_invoice.py → so_dn_required().
    /// Skipped for returns and POS/opening invoices (which post stock immediately with no SO).
    /// </summary>
    public static void ValidateSoRequired(SalesInvoice invoice, bool soRequired)
    {
        if (!soRequired || invoice.IsReturn || invoice.IsPos || invoice.IsDebitNote) return;

        var unlinkedItem = invoice.Items.FirstOrDefault(i => !i.SalesOrderItemId.HasValue);
        if (unlinkedItem != null)
        {
            throw new BusinessException(MyERPDomainErrorCodes.SalesOrderLinkRequired)
                .WithData("itemDescription", unlinkedItem.Description);
        }
    }

    /// <summary>
    /// Mandatory DN linkage: every SI item must reference a Delivery Note.
    /// Per ERPNext accounts/doctype/sales_invoice/sales_invoice.py → so_dn_required() and PR #61970:
    /// Skipped for returns, invoices that update stock directly, and items linked to a Sales Order row
    /// that is drop-shipped (DeliveredBySupplier) or skips delivery.
    /// </summary>
    public static void ValidateDnRequired(SalesInvoice invoice, bool dnRequired, ISet<Guid>? skipDeliverySoItemIds = null)
    {
        if (!dnRequired || invoice.IsReturn || invoice.UpdateStock || invoice.IsDebitNote) return;

        var unlinkedItem = invoice.Items.FirstOrDefault(i =>
            !i.DeliveryNoteItemId.HasValue &&
            !(i.SalesOrderItemId.HasValue && skipDeliverySoItemIds != null && skipDeliverySoItemIds.Contains(i.SalesOrderItemId.Value)));
        if (unlinkedItem != null)
        {
            throw new BusinessException(MyERPDomainErrorCodes.DeliveryNoteLinkRequired)
                .WithData("itemDescription", unlinkedItem.Description);
        }
    }

    /// <summary>
    /// Blocks updating stock on non-return Sales/POS Invoices for items delivered directly by a supplier (drop ship).
    /// Per ERPNext commits f3d29a314e &amp; a3d2c6e60d (<c>sales_invoice.py: validate_dropship_item</c>).
    /// </summary>
    public static void ValidateDropShipStockUpdate(SalesInvoice invoice, ISet<Guid>? dropShipSoItemIds)
    {
        if (!invoice.UpdateStock || invoice.IsReturn || dropShipSoItemIds == null || dropShipSoItemIds.Count == 0)
            return;

        var blocked = invoice.Items.FirstOrDefault(i =>
            i.SalesOrderItemId.HasValue && dropShipSoItemIds.Contains(i.SalesOrderItemId.Value));
        if (blocked != null)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Item '{blocked.Description}' is delivered by supplier (drop ship) and cannot update stock on a Sales Invoice.");
        }
    }

    /// <summary>
    /// Validates Debit Note constraints per ERPNext:
    /// - Mutually exclusive with IsReturn
    /// - Cannot update stock (financial-only)
    /// </summary>
    public static void ValidateDebitNote(SalesInvoice invoice)
    {
        invoice.ValidateDebitNote();
    }

    /// <summary>
    /// Validates return invoice (credit note) business rules.
    /// Per DO-NOT: negative qty required, must reference original, exchange rate must match,
    /// return qty cannot exceed original.
    /// </summary>
    public async Task ValidateReturnAsync(SalesInvoice returnInvoice)
    {
        if (!returnInvoice.IsReturn) return;

        // Returns must have negative quantities and at least one item with negative quantity (PR #57647 / commit a3e9d13da3)
        if (returnInvoice.Items.Any(i => i.Quantity > 0) || !returnInvoice.Items.Any(i => i.Quantity < 0))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ReturnQtyMustBeNegative)
                .WithData("documentType", "Sales Invoice");
        }

        // Must reference an original invoice or be an allowed external standalone return
        if (!returnInvoice.ReturnAgainstId.HasValue)
        {
            var companyRepo = _companyRepository ?? LazyServiceProvider?.LazyGetService<IRepository<Company, Guid>>();
            var company = companyRepo != null ? await companyRepo.FindAsync(returnInvoice.CompanyId) : null;
            var isExternalAllowed = company?.AllowCreditNoteWithoutOriginalInvoice == true
                && (!string.IsNullOrWhiteSpace(returnInvoice.OriginalInvoiceNumber) || !string.IsNullOrWhiteSpace(returnInvoice.OriginalInvoiceUuid));

            if (!isExternalAllowed)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ReturnMustReferenceOriginal)
                    .WithData("documentType", "Sales Invoice");
            }

            // Standalone return: keep advances out of return
            returnInvoice.TotalAdvance = 0;

            // Validate standalone serial ownership against return customer (PR selling_controller validate_standalone_serial_nos_customer)
            var serialValidation = _serialNoValidationService ?? LazyServiceProvider?.LazyGetService<SerialNoValidationService>();
            if (serialValidation != null)
            {
                var serialIds = returnInvoice.Items.Where(i => i.SerialNoId.HasValue).Select(i => i.SerialNoId!.Value);
                var serialStrings = returnInvoice.Items.Where(i => !string.IsNullOrWhiteSpace(i.SerialNo)).Select(i => i.SerialNo!);
                var bundleIds = returnInvoice.Items.Where(i => i.SerialAndBatchBundleId.HasValue).Select(i => i.SerialAndBatchBundleId!.Value);
                await serialValidation.ValidateStandaloneReturnCustomerAsync(returnInvoice.CustomerId, serialIds, serialStrings, bundleIds: bundleIds);
            }

            return;
        }

        // Per ERPNext PR #59612 / commit 8260d62362: Keep the original invoice's advances out of the return
        returnInvoice.TotalAdvance = 0;

        var original = await _invoiceRepository.GetAsync(returnInvoice.ReturnAgainstId.Value);

        // Party account (debit_to) must match original
        if (returnInvoice.DebitToAccountId != Guid.Empty &&
            original.DebitToAccountId != Guid.Empty &&
            returnInvoice.DebitToAccountId != original.DebitToAccountId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ReturnAccountMismatch)
                .WithData("documentType", "Sales Invoice")
                .WithData("expectedAccount", original.DebitToAccountId);
        }

        // Exchange rate must match original document
        if (returnInvoice.ExchangeRate != original.ExchangeRate)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ReturnExchangeRateMismatch)
                .WithData("expected", original.ExchangeRate)
                .WithData("actual", returnInvoice.ExchangeRate);
        }

        // Query prior submitted/posted returns against this same original invoice
        var siQuery = await _invoiceRepository.GetQueryableAsync();
        var priorReturns = siQuery
            .Where(si => si.ReturnAgainstId == original.Id
                && si.Id != returnInvoice.Id
                && (si.Status == Core.DocumentStatus.Submitted || si.Status == Core.DocumentStatus.Posted))
            .SelectMany(si => si.Items)
            .ToList();

        var priorReturnedByItem = priorReturns
            .GroupBy(i => i.ItemId)
            .ToDictionary(g => g.Key, g => g.Sum(i => Math.Abs(i.Quantity * (i.ConversionFactor > 0 ? i.ConversionFactor : 1m))));

        // Valid returnable items include original invoice items AND packed Product Bundle components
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

        foreach (var returnItem in returnInvoice.Items)
        {
            if (!validItemIds.Contains(returnItem.ItemId))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ReturnItemNotFoundInOriginal)
                    .WithData("item", returnItem.Description)
                    .WithData("referenceDoc", original.InvoiceNumber);
            }
        }

        // Return qty per item cannot exceed (original qty - already_returned); return rate cannot exceed original
        // rate (Moving Average valuation items are exempt — their rate legitimately fluctuates).
        // Uses stock qty comparison to support different UOM returns (ERPNext commit abf94bc72d).
        var accumulatedReturnedByItem = priorReturnedByItem.ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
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

        foreach (var returnItem in returnInvoice.Items)
        {
            var returnFactor = returnItem.ConversionFactor > 0 ? returnItem.ConversionFactor : 1m;
            // PR #59823: calculate current return stock qty directly from current qty & factor
            var returnStockQty = Math.Abs(returnItem.Quantity) * returnFactor;

            // Total invoiced stock qty for this item across all original rows (PR #59820)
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

            // Rate ceiling: original row rate, or proportional component rate for bundle children
            var originalItem = original.Items.FirstOrDefault(i => i.ItemId == returnItem.ItemId);
            decimal? maxAllowedRate = originalItem?.UnitPrice;
            if (originalItem == null)
            {
                var componentRates = originalPackedComponents
                    .Where(p => p.ComponentItemId == returnItem.ItemId)
                    .Select(p => p.Rate)
                    .ToList();
                if (componentRates.Count > 0) maxAllowedRate = componentRates.Max();
            }

            if (maxAllowedRate.HasValue && returnItem.UnitPrice > maxAllowedRate.Value)
            {
                var item = await _itemRepository.FindAsync(returnItem.ItemId);
                if (item?.ValuationMethod != ValuationMethod.WeightedAverage)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ReturnRateExceedsOriginal)
                        .WithData("item", returnItem.Description)
                        .WithData("returnRate", returnItem.UnitPrice)
                        .WithData("originalRate", maxAllowedRate);
                }
            }
        }
    }

    /// <summary>
    /// Validates over-billing: SI item qty cannot cause SO BilledQty to exceed ordered qty,
    /// including the company's over-billing tolerance percentage.
    /// Per ERPNext StatusUpdater: max_allowed = ordered_qty × (1 + allowance_pct / 100).
    /// Only applies to non-return invoices linked to a Sales Order.
    /// </summary>
    public async Task ValidateOverBillingAsync(SalesInvoice invoice, decimal overBillingAllowancePct = 0m)
    {
        if (invoice.IsReturn) return;

        var soItemIds = invoice.Items
            .Where(i => i.SalesOrderItemId.HasValue)
            .Select(i => i.SalesOrderItemId!.Value)
            .Distinct()
            .ToList();

        if (!soItemIds.Any()) return;

        var orderQuery = await _orderRepository.GetQueryableAsync();
        var affectedOrders = orderQuery
            .Where(so => so.Items.Any(soi => soItemIds.Contains(soi.Id)))
            .ToList();

        foreach (var so in affectedOrders)
        {
            foreach (var siItem in invoice.Items.Where(i => i.SalesOrderItemId.HasValue))
            {
                var soItem = so.Items.FirstOrDefault(i => i.Id == siItem.SalesOrderItemId!.Value);
                if (soItem == null) continue;

                if (soItem.IsClosed)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Item {siItem.Description} is closed in Sales Order {so.OrderNumber} and cannot be processed further.");
                }

                var siFactor = siItem.ConversionFactor > 0 ? siItem.ConversionFactor : 1m;
                var soFactor = soItem.ConversionFactor > 0 ? soItem.ConversionFactor : 1m;
                var siQtyInSoUom = (siItem.Quantity * siFactor) / soFactor;

                var maxAllowedTotal = soItem.Quantity * (1m + overBillingAllowancePct / 100m);
                if (soItem.BilledQty + siQtyInSoUom > maxAllowedTotal)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.OverBilling)
                        .WithData("itemName", siItem.Description)
                        .WithData("orderedQty", soItem.Quantity)
                        .WithData("billedQty", soItem.BilledQty)
                        .WithData("attemptedQty", siQtyInSoUom);
                }
            }
        }
    }

    /// <summary>
    /// Updates linked Sales Order BilledQty and fulfillment status after SI submit.
    /// Per ERPNext PR #60569: converts invoice quantity to Sales Order item UOM.
    /// </summary>
    public async Task UpdateLinkedOrderBillingAsync(SalesInvoice invoice, bool reverse = false)
    {
        // Per ERPNext PR #59947 / sales_invoice.py:
        // if is_return and not update_billed_amount_in_sales_order, do not update linked sales order
        if (invoice.IsReturn && !invoice.UpdateBilledAmountInSalesOrder)
            return;

        var soItemIds = invoice.Items
            .Where(i => i.SalesOrderItemId.HasValue)
            .Select(i => i.SalesOrderItemId!.Value)
            .Distinct()
            .ToList();

        if (!soItemIds.Any()) return;

        var orderQuery = await _orderRepository.GetQueryableAsync();
        var affectedOrders = orderQuery
            .Where(so => so.Items.Any(soi => soItemIds.Contains(soi.Id)))
            .ToList();

        foreach (var so in affectedOrders)
        {
            foreach (var siItem in invoice.Items.Where(i => i.SalesOrderItemId.HasValue))
            {
                var soItem = so.Items.FirstOrDefault(i => i.Id == siItem.SalesOrderItemId!.Value);
                if (soItem != null)
                {
                    var siFactor = siItem.ConversionFactor > 0 ? siItem.ConversionFactor : 1m;
                    var soFactor = soItem.ConversionFactor > 0 ? soItem.ConversionFactor : 1m;
                    var deltaInSoUom = (siItem.Quantity * siFactor) / soFactor;

                    if (reverse)
                        soItem.BilledQty = Math.Max(0, soItem.BilledQty - deltaInSoUom);
                    else
                        soItem.BilledQty = Math.Max(0, soItem.BilledQty + deltaInSoUom);
                }
            }
            so.UpdateFulfillmentStatus();
            await _orderRepository.UpdateAsync(so, autoSave: true);
        }
    }

    /// <summary>
    /// Applies credit note outstanding reduction to the original invoice.
    /// Note: caller should wrap with concurrency retry at AppService level.
    /// </summary>
    public async Task ApplyCreditNoteAsync(SalesInvoice creditNote)
    {
        if (!creditNote.IsReturn || !creditNote.ReturnAgainstId.HasValue) return;

        var original = await _invoiceRepository.GetAsync(creditNote.ReturnAgainstId.Value);
        original.AmountPaid += Math.Abs(creditNote.GrandTotal);
        await _invoiceRepository.UpdateAsync(original, autoSave: true);
    }

    /// <summary>
    /// Reverses credit note outstanding reduction on the original invoice when the credit note is cancelled.
    /// </summary>
    public async Task ReverseCreditNoteAsync(SalesInvoice creditNote)
    {
        if (!creditNote.IsReturn || !creditNote.ReturnAgainstId.HasValue) return;

        var original = await _invoiceRepository.FindAsync(creditNote.ReturnAgainstId.Value);
        if (original == null) return;

        original.AmountPaid = Math.Max(0, original.AmountPaid - Math.Abs(creditNote.GrandTotal));
        await _invoiceRepository.UpdateAsync(original, autoSave: true);
    }

    /// <summary>
    /// Validates that an SI cannot be cancelled if it has been paid.
    /// Must reverse payments before cancelling.
    /// </summary>
    public void ValidateCanCancel(SalesInvoice invoice)
    {
        if (invoice.AmountPaid > 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CannotCancelWithPayments)
                .WithData("documentType", "Sales Invoice")
                .WithData("amountPaid", invoice.AmountPaid);
        }
    }

    /// <summary>
    /// Validates that return invoices with stock effect have no zero-qty items.
    /// Stock-affecting returns MUST move stock — a zero-qty line would create
    /// valueless SLE entries corrupting FIFO queues.
    /// Source: erpnext/controllers/accounts_controller.py → validate_zero_qty_for_return_invoices_with_stock
    /// </summary>
    public static void ValidateReturnWithStockNoZeroQty(SalesInvoice invoice)
    {
        if (!invoice.IsReturn || !invoice.UpdateStock) return;

        var zeroQtyRows = invoice.Items.Where(i => i.Quantity == 0).ToList();
        if (zeroQtyRows.Any())
        {
            throw new BusinessException(MyERPDomainErrorCodes.ReturnWithStockZeroQty)
                .WithData("documentType", "Sales Invoice")
                .WithData("affectedRows", string.Join(", ", zeroQtyRows.Select((_, idx) => $"#{idx + 1}")));
        }
    }

    /// <summary>
    /// Validates selling price is not below buying/valuation rate.
    /// Per ERPNext validate_selling_price (Selling Settings.validate_selling_price).
    /// Action: "Stop" = hard error, "Warn" = soft warning (allow but flag).
    /// </summary>
    public static SellingPriceCheckResult ValidateSellingPrice(
        IReadOnlyList<SalesInvoiceItem> items,
        Func<Guid, decimal> getValuationRate,
        string action = "Stop")
    {
        var itemData = items.Select(i => (i.ItemId, i.UnitPrice, i.Description)).ToList();
        return ValidateSellingPrice(itemData, getValuationRate, action);
    }

    /// <summary>
    /// Validates selling price for any document type (SO, SI, DN, Quotation).
    /// Accepts a generic list of (ItemId, UnitPrice, Description) for cross-document reuse.
    /// </summary>
    public static SellingPriceCheckResult ValidateSellingPrice(
        IReadOnlyList<(Guid ItemId, decimal UnitPrice, string Description)> items,
        Func<Guid, decimal> getValuationRate,
        string action = "Stop")
    {
        var warnings = new List<string>();

        foreach (var item in items)
        {
            var valuationRate = getValuationRate(item.ItemId);
            if (valuationRate <= 0) continue; // no cost data → skip

            if (item.UnitPrice < valuationRate)
            {
                var message = $"Item '{item.Description}' selling rate ({item.UnitPrice:N2}) is below buying/valuation rate ({valuationRate:N2})";

                if (action == "Stop")
                {
                    throw new BusinessException(MyERPDomainErrorCodes.SellingPriceBelowCost)
                        .WithData("item", item.Description)
                        .WithData("sellingRate", item.UnitPrice)
                        .WithData("buyingRate", valuationRate);
                }

                warnings.Add(message);
            }
        }

        return new SellingPriceCheckResult { Warnings = warnings };
    }
    /// <summary>
    /// Async overload for ValidateSellingPrice that avoids sync-over-async in calling code.
    /// Resolves valuation rates asynchronously before validation.
    /// </summary>
    public static async Task<SellingPriceCheckResult> ValidateSellingPriceAsync(
        IReadOnlyList<(Guid ItemId, decimal UnitPrice, string Description)> items,
        Func<Guid, Task<decimal>> getValuationRateAsync,
        string action = "Stop")
    {
        var warnings = new List<string>();

        foreach (var item in items)
        {
            var valuationRate = await getValuationRateAsync(item.ItemId);
            if (valuationRate <= 0) continue;

            if (item.UnitPrice < valuationRate)
            {
                var message = $"Item '{item.Description}' selling rate ({item.UnitPrice:N2}) is below buying/valuation rate ({valuationRate:N2})";

                if (action == "Stop")
                {
                    throw new BusinessException(MyERPDomainErrorCodes.SellingPriceBelowCost)
                        .WithData("item", item.Description)
                        .WithData("sellingRate", item.UnitPrice)
                        .WithData("buyingRate", valuationRate);
                }

                warnings.Add(message);
            }
        }

        return new SellingPriceCheckResult { Warnings = warnings };
    }

    /// <summary>Line descriptor for selling price validation against last purchase and stock valuation rates.</summary>
    public record SellingPriceLineCheck(
        Guid ItemId,
        decimal UnitPrice,
        string Description,
        decimal ConversionFactor,
        Guid? WarehouseId,
        bool IsExempt = false);

    /// <summary>
    /// Validates selling price against last purchase rate and (for external stock items) warehouse valuation rate.
    /// Per ERPNext selling_controller.py validate_selling_price (commits ed42be1c15, 8cd5a12107 &amp; PR #69996):
    /// - Return documents, debit notes (extra charges on an earlier sale), and internal transfers skip both checks.
    /// - Inter-company sales (internal customer representing another company) keep the last purchase rate check
    ///   and skip the stock valuation rate check.
    /// - External sales validate both last purchase rate (all items) and valuation rate (stock items).
    /// </summary>
    public static async Task ValidateDocumentSellingPriceAsync(
        Guid companyId,
        bool isReturn,
        bool isInternalTransfer,
        bool isInternalCustomer,
        decimal exchangeRate,
        IReadOnlyList<SellingPriceLineCheck> items,
        StockValuationService valuationService,
        IRepository<Item, Guid> itemRepository,
        IRepository<PurchaseReceipt, Guid>? purchaseReceiptRepository = null,
        IRepository<PurchaseInvoice, Guid>? purchaseInvoiceRepository = null,
        bool isDebitNote = false)
    {
        if (isReturn || isDebitNote || isInternalTransfer || items.Count == 0)
            return;

        var activeItems = items.Where(i => !i.IsExempt).ToList();
        if (activeItems.Count == 0)
            return;

        var itemIds = activeItems.Select(i => i.ItemId).Distinct().ToList();
        var itemQuery = await itemRepository.GetQueryableAsync();
        var itemEntities = itemQuery != null
            ? itemQuery.Where(i => itemIds.Contains(i.Id)).ToList()
            : await itemRepository.GetListAsync(i => itemIds.Contains(i.Id));
        var maintainStockMap = itemEntities.ToDictionary(i => i.Id, i => i.MaintainStock);

        var lastPurchaseRates = await GetLastPurchaseRateMapAsync(
            companyId, itemIds, purchaseReceiptRepository, purchaseInvoiceRepository);

        var docExchangeRate = exchangeRate > 0m ? exchangeRate : 1m;
        foreach (var row in activeItems)
        {
            var factor = row.ConversionFactor > 0m ? row.ConversionFactor : 1m;
            var baseSellingRate = Math.Round(row.UnitPrice * docExchangeRate, 4);

            if (lastPurchaseRates.TryGetValue(row.ItemId, out var lastPurchaseRate) && lastPurchaseRate > 0m)
            {
                var lprInSalesUom = Math.Round(lastPurchaseRate * factor, 4);
                if (baseSellingRate < lprInSalesUom)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.SellingPriceBelowCost)
                        .WithData("item", row.Description)
                        .WithData("sellingRate", baseSellingRate)
                        .WithData("buyingRate", lprInSalesUom);
                }
            }

            var maintainStock = maintainStockMap.GetValueOrDefault(row.ItemId, true);
            if (isInternalCustomer || !maintainStock || !row.WarehouseId.HasValue)
                continue;

            var balance = await valuationService.GetCurrentBalanceAsync(row.ItemId, row.WarehouseId.Value);
            if (balance.ValuationRate > 0m)
            {
                var valInSalesUom = Math.Round(balance.ValuationRate * factor, 4);
                if (baseSellingRate < valInSalesUom)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.SellingPriceBelowCost)
                        .WithData("item", row.Description)
                        .WithData("sellingRate", baseSellingRate)
                        .WithData("buyingRate", valInSalesUom);
                }
            }
        }
    }

    private static async Task<Dictionary<Guid, decimal>> GetLastPurchaseRateMapAsync(
        Guid companyId,
        IReadOnlyCollection<Guid> itemIds,
        IRepository<PurchaseReceipt, Guid>? prRepository,
        IRepository<PurchaseInvoice, Guid>? piRepository)
    {
        var candidates = new Dictionary<Guid, (DateTime Date, DateTime CreationTime, decimal BaseStockRate)>();
        var idSet = itemIds.ToHashSet();

        void Consider(Guid itemId, DateTime postingDate, DateTime creationTime, decimal unitPrice, decimal fxRate, decimal convFactor)
        {
            if (unitPrice <= 0m || !idSet.Contains(itemId)) return;
            var rate = Math.Round((unitPrice * (fxRate > 0m ? fxRate : 1m)) / (convFactor > 0m ? convFactor : 1m), 4);
            if (rate <= 0m) return;

            if (!candidates.TryGetValue(itemId, out var cur)
                || postingDate > cur.Date
                || (postingDate == cur.Date && creationTime > cur.CreationTime))
            {
                candidates[itemId] = (postingDate, creationTime, rate);
            }
        }

        if (prRepository != null)
        {
            var prQuery = await prRepository.WithDetailsAsync(p => p.Items) ?? await prRepository.GetQueryableAsync();
            if (prQuery != null)
            {
                var prs = prQuery
                    .Where(p => p.CompanyId == companyId
                        && p.Status != DocumentStatus.Draft
                        && p.Status != DocumentStatus.Cancelled
                        && !p.IsReturn
                        && p.Items.Any(i => idSet.Contains(i.ItemId)))
                    .ToList();
                foreach (var pr in prs)
                {
                    foreach (var item in pr.Items)
                        Consider(item.ItemId, pr.PostingDate, pr.CreationTime, item.UnitPrice, pr.ExchangeRate, item.ConversionFactor);
                }
            }
        }

        if (piRepository != null)
        {
            var piQuery = await piRepository.WithDetailsAsync(p => p.Items) ?? await piRepository.GetQueryableAsync();
            if (piQuery != null)
            {
                var pis = piQuery
                    .Where(p => p.CompanyId == companyId
                        && p.Status != DocumentStatus.Draft
                        && p.Status != DocumentStatus.Cancelled
                        && !p.IsReturn
                        && p.Items.Any(i => idSet.Contains(i.ItemId)))
                    .ToList();
                foreach (var pi in pis)
                {
                    foreach (var item in pi.Items)
                        Consider(item.ItemId, pi.IssueDate, pi.CreationTime, item.UnitPrice, pi.ExchangeRate, item.ConversionFactor);
                }
            }
        }

        return candidates.ToDictionary(kv => kv.Key, kv => kv.Value.BaseStockRate);
    }

    /// <summary>
    /// Validates linked Delivery Notes: blocks submitting against closed DN items (per ERPNext PR #57596).
    /// </summary>
    public async Task ValidateLinkedDeliveryNotesAsync(SalesInvoice invoice)
    {
        if (invoice.UpdateStock) return;

        var dnItemIds = invoice.Items
            .Where(i => i.DeliveryNoteItemId.HasValue)
            .Select(i => i.DeliveryNoteItemId!.Value)
            .Distinct()
            .ToList();

        if (!dnItemIds.Any()) return;

        var dnRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<DeliveryNote, Guid>>();
        var dnQuery = await dnRepo.GetQueryableAsync();
        var affectedDns = dnQuery
            .Where(dn => dn.Items.Any(i => dnItemIds.Contains(i.Id)))
            .ToList();

        foreach (var dn in affectedDns)
        {
            foreach (var siItem in invoice.Items.Where(i => i.DeliveryNoteItemId.HasValue))
            {
                var dnItem = dn.Items.FirstOrDefault(i => i.Id == siItem.DeliveryNoteItemId!.Value);
                if (dnItem != null && dnItem.IsClosed)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Item {siItem.Description} is closed in Delivery Note {dn.DeliveryNumber} and cannot be processed further.");
                }
            }
        }
    }

    /// <summary>
    /// Updates linked Sales Order DeliveredQty and ReturnedQty when Sales Invoice has UpdateStock=true.
    /// Per ERPNext PR #60569 (commit aaf0a339a3 / 7fbbbfff20):
    /// Sums quantity in stock UOM and divides by Sales Order item conversion factor.
    /// </summary>
    public async Task UpdateLinkedOrderStockDeliveryAsync(SalesInvoice invoice, bool reverse = false)
    {
        if (!invoice.UpdateStock) return;

        var soItemIds = invoice.Items
            .Where(i => i.SalesOrderItemId.HasValue)
            .Select(i => i.SalesOrderItemId!.Value)
            .Distinct()
            .ToList();

        if (!soItemIds.Any()) return;

        var orderQuery = await _orderRepository.GetQueryableAsync();
        var affectedOrders = orderQuery
            .Where(so => so.Items.Any(soi => soItemIds.Contains(soi.Id)))
            .ToList();

        foreach (var so in affectedOrders)
        {
            foreach (var siItem in invoice.Items.Where(i => i.SalesOrderItemId.HasValue))
            {
                var soItem = so.Items.FirstOrDefault(i => i.Id == siItem.SalesOrderItemId!.Value);
                if (soItem == null) continue;

                var siFactor = siItem.ConversionFactor > 0 ? siItem.ConversionFactor : 1m;
                var soFactor = soItem.ConversionFactor > 0 ? soItem.ConversionFactor : 1m;
                var qtyInSoUom = (Math.Abs(siItem.Quantity) * siFactor) / soFactor;

                if (invoice.IsReturn)
                {
                    if (reverse) // cancelling credit note with update_stock
                    {
                        soItem.ReturnedQty = Math.Max(0, soItem.ReturnedQty - qtyInSoUom);
                        soItem.DeliveredQty += qtyInSoUom;
                    }
                    else // submitting credit note with update_stock
                    {
                        soItem.ReturnedQty += qtyInSoUom;
                        soItem.DeliveredQty = Math.Max(0, soItem.DeliveredQty - qtyInSoUom);
                    }
                }
                else
                {
                    if (reverse) // cancelling invoice with update_stock
                    {
                        soItem.DeliveredQty = Math.Max(0, soItem.DeliveredQty - qtyInSoUom);
                    }
                    else // submitting invoice with update_stock
                    {
                        soItem.DeliveredQty += qtyInSoUom;
                    }
                }
            }
            so.UpdateFulfillmentStatus();
            await _orderRepository.UpdateAsync(so, autoSave: true);
        }
    }

    /// <summary>
    /// Updates linked Delivery Note BilledQty after Sales Invoice submit/cancel.
    /// Per ERPNext PR #60570:
    /// Invoiced quantity mapped from Sales Invoice Items to Delivery Note Items sums in stock UOM
    /// and divides by the Delivery Note item's conversion factor: (Sum(sii.qty * sii.conversion_factor) / dni.conversion_factor).
    /// When reverse=true (cancel), reverses the change.
    /// </summary>
    public async Task UpdateLinkedDeliveryNoteBillingAsync(SalesInvoice invoice, bool reverse = false)
    {
        // Per ERPNext commit 6dc459db58: only invoices with update_stock == 0 contribute to Delivery Note billing.
        // Invoices with update_stock == 1 perform stock delivery directly and do not bill Delivery Notes.
        if (invoice.UpdateStock) return;

        var dnItemIds = invoice.Items
            .Where(i => i.DeliveryNoteItemId.HasValue)
            .Select(i => i.DeliveryNoteItemId!.Value)
            .Distinct()
            .ToList();

        if (!dnItemIds.Any()) return;

        var dnRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<DeliveryNote, Guid>>();
        var dnQuery = await dnRepo.GetQueryableAsync();
        var affectedDns = dnQuery
            .Where(dn => dn.Items.Any(i => dnItemIds.Contains(i.Id)))
            .ToList();

        foreach (var dn in affectedDns)
        {
            foreach (var siItem in invoice.Items.Where(i => i.DeliveryNoteItemId.HasValue))
            {
                var dnItem = dn.Items.FirstOrDefault(i => i.Id == siItem.DeliveryNoteItemId!.Value);
                if (dnItem != null)
                {
                    var siFactor = siItem.ConversionFactor > 0 ? siItem.ConversionFactor : 1m;
                    var dnFactor = dnItem.ConversionFactor > 0 ? dnItem.ConversionFactor : 1m;
                    var rawQty = dn.IsReturn && invoice.IsReturn ? Math.Abs(siItem.Quantity) : siItem.Quantity;
                    var billedDelta = (rawQty * siFactor) / dnFactor;

                    if (reverse)
                        dnItem.BilledQty = Math.Max(0, dnItem.BilledQty - billedDelta);
                    else
                        dnItem.BilledQty = Math.Max(0, dnItem.BilledQty + billedDelta);
                }
            }
            dn.UpdateBillingStatus();
            await dnRepo.UpdateAsync(dn, autoSave: true);
        }

        var billingStatusService = LazyServiceProvider?.LazyGetService<DeliveryNoteBillingStatusService>();
        if (billingStatusService != null)
        {
            foreach (var dn in affectedDns)
            {
                var targetDnId = dn.IsReturn && dn.ReturnAgainstId.HasValue ? dn.ReturnAgainstId.Value : dn.Id;
                await billingStatusService.RecalculateSettledReturnsAsync(targetDnId);
            }
        }
    }

    /// <summary>
    /// Determines whether default taxes from a tax template/rule should be auto-applied to a document
    /// per ERPNext commit 7b630d1df1:
    /// Never adds default taxes to a return document created against a source document that had no taxes.
    /// </summary>
    public static bool ShouldApplyDefaultTaxes(bool isReturn, Guid? returnAgainstId, bool sourceDocumentHasTaxes)
    {
        if (isReturn && returnAgainstId.HasValue && returnAgainstId.Value != Guid.Empty && !sourceDocumentHasTaxes)
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Resets <c>ConversionRate</c> to <c>0</c> whenever copying fields from a POS Profile changes the
    /// Sales Invoice currency per ERPNext PR #66569 (<c>sales_invoice/services/pos.py</c>), ensuring
    /// the exchange rate is refreshed for the new currency instead of keeping the old rate.
    /// </summary>
    public static decimal ResolveConversionRateAfterPosProfileCopy(
        string? previousCurrency,
        string? newCurrency,
        decimal currentConversionRate)
    {
        var changed = !string.Equals(
            previousCurrency?.Trim(),
            newCurrency?.Trim(),
            StringComparison.OrdinalIgnoreCase);

        return changed ? 0m : currentConversionRate;
    }

    /// <summary>
    /// Requires <c>Payment Request</c> <c>email</c> permission before resending an existing POS phone
    /// payment request per ERPNext PR #64854 (<c>pos_invoice.py: create_payment_request</c>).
    /// </summary>
    public static void ValidateResendPosPhonePaymentRequestPermission(bool hasPaymentRequestEmailPermission)
    {
        if (!hasPaymentRequestEmailPermission)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Not permitted to resend Payment Request (email permission required).");
        }
    }

    /// <summary>
    /// Determines whether the <c>Inter Company / Internal Purchase Invoice</c> Create button should
    /// be shown on a submitted Sales Invoice per ERPNext PR #69494 (<c>sales_invoice.js</c>):
    /// hides when the invoice was created from a Purchase Invoice (inter-company reference present with
    /// no item-level received map) or when every item has 0 pending stock qty.
    /// </summary>
    public static bool ShouldShowInterCompanyPurchaseInvoiceButton(
        bool isSubmitted,
        bool isInternalCustomer,
        bool hasInterCompanyInvoiceReference,
        IReadOnlyDictionary<Guid, decimal>? receivedQtyBySiItemId,
        IEnumerable<(Guid SiItemId, decimal StockQty)>? items,
        int precision = 4)
    {
        if (!isSubmitted || !isInternalCustomer || items == null)
            return false;

        var received = receivedQtyBySiItemId ?? new Dictionary<Guid, decimal>();
        if (hasInterCompanyInvoiceReference && received.Count == 0)
            return false;

        return items.Any(item =>
            Math.Round(item.StockQty - received.GetValueOrDefault(item.SiItemId, 0m), precision, MidpointRounding.AwayFromZero) > 0m);
    }

    /// <summary>
    /// Validates fixed-asset sale row constraints per ERPNext commit af2b95e50e
    /// (<c>FixedAssetService.validate_fixed_asset</c>): rejects <c>UpdateStock</c> on fixed asset
    /// sales, enforces matching asset <c>CompanyId</c> and <c>ItemId</c>, and rejects Draft,
    /// Scrapped, Cancelled, Capitalized, or (for non-returns) already Sold assets.
    /// </summary>
    public static void ValidateFixedAssetSale(
        bool updateStock,
        bool isReturn,
        Guid invoiceCompanyId,
        Guid? rowItemId,
        int rowNumber,
        MyERP.Assets.Entities.Asset asset)
    {
        if (updateStock)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "'Update Stock' cannot be checked for fixed asset sale.");
        }

        if (asset.CompanyId != invoiceCompanyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("assetCompany", asset.CompanyId)
                .WithData("invoiceCompany", invoiceCompanyId);
        }

        if (asset.ItemId.HasValue && rowItemId.HasValue && asset.ItemId.Value != rowItemId.Value)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Row #{rowNumber}: Asset {asset.AssetNumber} is not an asset of the invoiced item in this company.");
        }

        if (asset.Status == MyERP.Assets.AssetStatus.Draft)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Row #{rowNumber}: Asset {asset.AssetNumber} must be submitted.");
        }

        if (asset.Status is MyERP.Assets.AssetStatus.Scrapped
            or MyERP.Assets.AssetStatus.Cancelled
            or MyERP.Assets.AssetStatus.Capitalized)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Row #{rowNumber}: Asset {asset.AssetNumber} is {asset.Status} and cannot be sold.");
        }

        if (!isReturn && asset.Status == MyERP.Assets.AssetStatus.Sold)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Row #{rowNumber}: Asset {asset.AssetNumber} is already Sold.");
        }
    }
}

/// <summary>Result of selling price validation. Contains warnings when action is "Warn".</summary>
public class SellingPriceCheckResult
{
    public System.Collections.Generic.List<string> Warnings { get; set; } = new();
    public bool HasWarnings => Warnings.Count > 0;
}
