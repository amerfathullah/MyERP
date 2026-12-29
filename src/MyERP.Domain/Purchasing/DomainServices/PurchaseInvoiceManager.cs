using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Assets;
using MyERP.Assets.Entities;
using MyERP.Core.Entities;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Purchasing.DomainServices;

/// <summary>
/// Domain service for Purchase Invoice business rules.
/// Validates return documents, supplier hold, over-billing, duplicate supplier invoice numbers,
/// and temporal ordering against linked purchase orders.
/// </summary>
public class PurchaseInvoiceManager : DomainService
{
    private readonly IRepository<Supplier, Guid> _supplierRepository;
    private readonly IRepository<PurchaseInvoice, Guid> _invoiceRepository;
    private readonly IRepository<PurchaseOrder, Guid> _poRepository;
    private readonly IRepository<Company, Guid>? _companyRepository;

    public PurchaseInvoiceManager(
        IRepository<Supplier, Guid> supplierRepository,
        IRepository<PurchaseInvoice, Guid> invoiceRepository,
        IRepository<PurchaseOrder, Guid> poRepository,
        IRepository<Company, Guid>? companyRepository = null)
    {
        _supplierRepository = supplierRepository;
        _invoiceRepository = invoiceRepository;
        _poRepository = poRepository;
        _companyRepository = companyRepository;
    }

    /// <summary>
    /// Validates PI posting date is not before any linked PO's transaction date.
    /// Per ERPNext validate_posting_date_with_po: temporal ordering enforcement.
    /// </summary>
    public async Task ValidatePostingDateWithPOAsync(PurchaseInvoice invoice)
    {
        var poIds = invoice.Items
            .Where(i => i.PurchaseOrderItemId.HasValue)
            .Select(i => i.PurchaseOrderItemId!.Value)
            .Distinct()
            .ToList();

        if (!poIds.Any()) return;

        // Get all linked POs via item references (PurchaseOrderItemId → find parent PO)
        var poQuery = await _poRepository.GetQueryableAsync();
        var linkedPOs = poQuery
            .Where(po => po.Items.Any(i => poIds.Contains(i.Id)))
            .Select(po => new { po.OrderNumber, po.OrderDate })
            .ToList();

        foreach (var po in linkedPOs)
        {
            if (po.OrderDate > invoice.IssueDate)
            {
                throw new BusinessException(MyERPDomainErrorCodes.PostingDateBeforePODate)
                    .WithData("postingDate", invoice.IssueDate)
                    .WithData("poDate", po.OrderDate)
                    .WithData("poNumber", po.OrderNumber);
            }
        }
    }

    /// <summary>
    /// Validates linked Purchase Orders are not cancelled or closed.
    /// Per ERPNext PR #58126: purchase returns (IsReturn=true) are allowed against Closed POs,
    /// but blocked against Cancelled POs. Regular invoices are blocked against both Closed and Cancelled.
    /// </summary>
    public async Task ValidatePurchaseOrderStatusAsync(PurchaseInvoice invoice)
    {
        var poItemIds = invoice.Items
            .Where(i => i.PurchaseOrderItemId.HasValue)
            .Select(i => i.PurchaseOrderItemId!.Value)
            .Distinct()
            .ToList();

        if (!poItemIds.Any()) return;

        var poQuery = await _poRepository.GetQueryableAsync();
        var linkedPOs = poQuery
            .Where(po => po.Items.Any(i => poItemIds.Contains(i.Id)))
            .ToList();

        foreach (var po in linkedPOs)
        {
            if (po.Status == Core.DocumentStatus.Cancelled || (!invoice.IsReturn && po.Status == Core.DocumentStatus.Closed))
            {
                throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                    .WithData("documentType", "Purchase Order")
                    .WithData("status", po.Status.ToString())
                    .WithData("poNumber", po.OrderNumber);
            }

            if (!invoice.IsReturn)
            {
                foreach (var piItem in invoice.Items.Where(i => i.PurchaseOrderItemId.HasValue))
                {
                    var poItem = po.Items.FirstOrDefault(i => i.Id == piItem.PurchaseOrderItemId!.Value);
                    if (poItem != null && poItem.IsClosed)
                    {
                        throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                            .WithData("detail", $"Item {piItem.Description} is closed in Purchase Order {po.OrderNumber} and cannot be processed further.");
                    }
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
        PurchaseInvoice returnInvoice,
        IRepository<Asset, Guid> assetRepository)
    {
        if (!returnInvoice.IsReturn || !returnInvoice.ReturnAgainstId.HasValue) return;

        var originalId = returnInvoice.ReturnAgainstId.Value;
        var assetQuery = await assetRepository.GetQueryableAsync();
        var linkedAssets = assetQuery
            .Where(a => a.PurchaseInvoiceId == originalId && a.Status != AssetStatus.Cancelled)
            .ToList();

        if (linkedAssets.Count == 0) return;

        var original = await _invoiceRepository.FindAsync(originalId);
        if (original == null) return;

        // If any submitted asset is not linked to an ItemId that exists on original PI,
        // it cannot be attributed to a specific retained quantity (ERPNext PR #63606).
        var unlinkedSubmittedAssets = linkedAssets
            .Where(a => a.Status != AssetStatus.Draft
                && (!a.ItemId.HasValue || !original.Items.Any(oi => oi.ItemId == a.ItemId.Value)))
            .ToList();

        if (unlinkedSubmittedAssets.Count > 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AssetExistsOnReturnDocument)
                .WithData("documentType", "Purchase Invoice")
                .WithData("returnAgainst", returnInvoice.ReturnAgainstId.Value);
        }

        // Query prior submitted/posted returns against this same original purchase invoice
        var piQuery = await _invoiceRepository.GetQueryableAsync();
        var priorReturns = piQuery
            .Where(pi => pi.ReturnAgainstId == originalId
                && pi.Id != returnInvoice.Id
                && (pi.Status == Core.DocumentStatus.Submitted || pi.Status == Core.DocumentStatus.Posted))
            .SelectMany(pi => pi.Items)
            .ToList();

        var priorReturnedByItem = priorReturns
            .GroupBy(i => i.ItemId)
            .ToDictionary(g => g.Key, g => g.Sum(i => Math.Abs(i.Quantity)));

        var currentReturnedByItem = returnInvoice.Items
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
                    .WithData("documentType", "Purchase Invoice")
                    .WithData("returnAgainst", returnInvoice.ReturnAgainstId.Value)
                    .WithData("keptQty", keptQty)
                    .WithData("activeAssetCount", activeAssetsForItem);
            }
        }
    }

    /// <summary>
    /// Validates supplier eligibility for purchase invoices.
    /// HoldType.All or HoldType.Invoices blocks PI submission.
    /// Returns (debit notes) are allowed even when supplier is on hold.
    /// </summary>
    public async Task ValidateSupplierForInvoiceAsync(Guid supplierId, bool isReturn)
    {
        if (isReturn) return; // Debit notes always allowed per ERPNext

        var supplier = await _supplierRepository.GetAsync(supplierId);

        if (supplier.HoldType == SupplierHoldType.All ||
            supplier.HoldType == SupplierHoldType.Invoices)
        {
            throw new BusinessException(MyERPDomainErrorCodes.SupplierOnHold)
                .WithData("supplierName", supplier.Name)
                .WithData("holdType", supplier.HoldType.ToString());
        }
    }

    /// <summary>
    /// Validates return invoice (debit note) business rules.
    /// Per DO-NOT: negative qty required, must reference original, exchange rate must match,
    /// return qty cannot exceed original.
    /// </summary>
    public async Task ValidateReturnAsync(PurchaseInvoice returnInvoice)
    {
        if (!returnInvoice.IsReturn) return;

        // Must have negative quantities and at least one item with negative quantity (PR #57645 / commit d44ed5357d, PR #59280 / commit b3d55db893)
        if (returnInvoice.Items.Any(i => i.Quantity > 0 || i.RejectedQty > 0) || !returnInvoice.Items.Any(i => i.Quantity < 0 || i.RejectedQty < 0))
        {
            throw new BusinessException("MyERP:08001")
                .WithData("documentType", "Purchase Invoice");
        }

        // Must reference original invoice or be an allowed external standalone return
        if (!returnInvoice.ReturnAgainstId.HasValue)
        {
            var companyRepo = _companyRepository ?? LazyServiceProvider?.LazyGetService<IRepository<Company, Guid>>();
            var company = companyRepo != null ? await companyRepo.FindAsync(returnInvoice.CompanyId) : null;
            var isExternalAllowed = company?.AllowCreditNoteWithoutOriginalInvoice == true
                && (!string.IsNullOrWhiteSpace(returnInvoice.OriginalInvoiceNumber) || !string.IsNullOrWhiteSpace(returnInvoice.OriginalInvoiceUuid));

            if (!isExternalAllowed)
            {
                throw new BusinessException("MyERP:08002")
                    .WithData("documentType", "Purchase Invoice");
            }

            // Standalone return: keep advances out of return
            returnInvoice.TotalAdvance = 0;
            return;
        }

        // Per ERPNext PR #59612 / commit 8260d62362: Keep the original invoice's advances out of the return
        returnInvoice.TotalAdvance = 0;

        // Load original to validate exchange rate and qty caps
        var original = await _invoiceRepository.GetAsync(returnInvoice.ReturnAgainstId.Value);

        // Party account (credit_to) must match original
        if (returnInvoice.CreditToAccountId != Guid.Empty &&
            original.CreditToAccountId != Guid.Empty &&
            returnInvoice.CreditToAccountId != original.CreditToAccountId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ReturnAccountMismatch)
                .WithData("documentType", "Purchase Invoice")
                .WithData("expectedAccount", original.CreditToAccountId);
        }

        if (returnInvoice.ExchangeRate != original.ExchangeRate)
        {
            throw new BusinessException("MyERP:08003")
                .WithData("expected", original.ExchangeRate)
                .WithData("actual", returnInvoice.ExchangeRate);
        }

        // Query prior submitted/posted returns against this same original invoice
        var piQuery = await _invoiceRepository.GetQueryableAsync();
        var priorReturns = piQuery
            .Where(pi => pi.ReturnAgainstId == original.Id
                && pi.Id != returnInvoice.Id
                && (pi.Status == Core.DocumentStatus.Submitted || pi.Status == Core.DocumentStatus.Posted))
            .SelectMany(pi => pi.Items)
            .ToList();

        var priorReturnedAcceptedByItem = priorReturns
            .GroupBy(i => i.ItemId)
            .ToDictionary(g => g.Key, g => g.Sum(i => Math.Abs(i.Quantity * (i.ConversionFactor > 0 ? i.ConversionFactor : 1m))));

        var priorReturnedRejectedByItem = priorReturns
            .GroupBy(i => i.ItemId)
            .ToDictionary(g => g.Key, g => g.Sum(i => Math.Abs(i.RejectedQty * (i.ConversionFactor > 0 ? i.ConversionFactor : 1m))));

        // Validate that all return items exist in the original Purchase Invoice (ERPNext PR #59820)
        var validItemIds = original.Items.Select(i => i.ItemId).ToHashSet();
        foreach (var returnItem in returnInvoice.Items)
        {
            if (!validItemIds.Contains(returnItem.ItemId))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ReturnItemNotFoundInOriginal)
                    .WithData("item", returnItem.Description)
                    .WithData("referenceDoc", original.InvoiceNumber);
            }
        }

        // Return qty per item cannot exceed (original qty - already_returned)
        // Uses stock qty comparison to support different UOM returns (ERPNext commit abf94bc72d).
        var accumulatedReturnedAcceptedByItem = priorReturnedAcceptedByItem.ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
        var accumulatedReturnedRejectedByItem = priorReturnedRejectedByItem.ToDictionary(kvp => kvp.Key, kvp => kvp.Value);

        foreach (var returnItem in returnInvoice.Items)
        {
            var returnFactor = returnItem.ConversionFactor > 0 ? returnItem.ConversionFactor : 1m;

            if (returnItem.Quantity < 0)
            {
                var returnStockQty = Math.Abs(returnItem.Quantity) * returnFactor;
                var originalStockQty = original.Items
                    .Where(i => i.ItemId == returnItem.ItemId)
                    .Sum(i => i.Quantity * (i.ConversionFactor > 0 ? i.ConversionFactor : 1m));

                var alreadyReturnedStock = accumulatedReturnedAcceptedByItem.GetValueOrDefault(returnItem.ItemId, 0m);
                var maxReturnableStock = originalStockQty - alreadyReturnedStock;

                if (returnStockQty > maxReturnableStock + 0.0000001m)
                {
                    throw new BusinessException("MyERP:08004")
                        .WithData("itemName", returnItem.Description)
                        .WithData("originalQty", originalStockQty / returnFactor)
                        .WithData("alreadyReturned", alreadyReturnedStock / returnFactor)
                        .WithData("returnQty", Math.Abs(returnItem.Quantity));
                }

                accumulatedReturnedAcceptedByItem[returnItem.ItemId] = alreadyReturnedStock + returnStockQty;
            }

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
    /// Validates no duplicate supplier invoice numbers exist for the same supplier + company.
    /// Prevents accidental double-entry of the same vendor bill.
    /// </summary>
    public async Task ValidateNoDuplicateSupplierInvoiceAsync(
        Guid supplierId, Guid companyId, string? supplierInvoiceNumber, Guid? excludeId = null)
    {
        if (string.IsNullOrWhiteSpace(supplierInvoiceNumber)) return;

        var query = await _invoiceRepository.GetQueryableAsync();
        var exists = query.Any(pi =>
            pi.SupplierId == supplierId
            && pi.CompanyId == companyId
            && pi.SupplierInvoiceNumber == supplierInvoiceNumber
            && pi.Status != Core.DocumentStatus.Cancelled
            && (!excludeId.HasValue || pi.Id != excludeId.Value));

        if (exists)
        {
            throw new BusinessException("MyERP:04009")
                .WithData("supplierInvoiceNumber", supplierInvoiceNumber);
        }
    }

    /// <summary>
    /// Validates that a PI cannot be cancelled if it has been paid.
    /// Must reverse payments before cancelling.
    /// </summary>
    public void ValidateCanCancel(PurchaseInvoice invoice)
    {
        if (invoice.AmountPaid > 0)
        {
            throw new BusinessException("MyERP:01002")
                .WithData("documentType", "Purchase Invoice")
                .WithData("amountPaid", invoice.AmountPaid);
        }
    }

    /// <summary>
    /// Validates that return invoices with stock effect have no zero-qty items.
    /// Stock-affecting returns MUST move stock — a zero-qty line would corrupt FIFO queues.
    /// Source: erpnext/controllers/accounts_controller.py → validate_zero_qty_for_return_invoices_with_stock
    /// </summary>
    public static void ValidateReturnWithStockNoZeroQty(PurchaseInvoice invoice)
    {
        if (!invoice.IsReturn || !invoice.UpdateStock) return;

        var zeroQtyRows = invoice.Items.Where(i => i.Quantity == 0 && i.RejectedQty == 0).ToList();
        if (zeroQtyRows.Any())
        {
            throw new BusinessException(MyERPDomainErrorCodes.ReturnWithStockZeroQty)
                .WithData("documentType", "Purchase Invoice")
                .WithData("affectedRows", string.Join(", ", zeroQtyRows.Select((_, idx) => $"#{idx + 1}")));
        }
    }

    /// <summary>
    /// Mandatory PO linkage: every PI item must reference a Purchase Order.
    /// Per ERPNext accounts/doctype/purchase_invoice/purchase_invoice.py → po_required().
    /// Skipped for return invoices and internal transfer / inter-company invoices (PR #53791).
    /// </summary>
    public static void ValidatePoRequired(PurchaseInvoice invoice, bool poRequired)
    {
        if (!poRequired || invoice.IsReturn || invoice.InterCompanyInvoiceId.HasValue) return;

        var unlinkedItem = invoice.Items.FirstOrDefault(i => !i.PurchaseOrderItemId.HasValue);
        if (unlinkedItem != null)
        {
            throw new BusinessException(MyERPDomainErrorCodes.PurchaseOrderLinkRequired)
                .WithData("itemDescription", unlinkedItem.Description);
        }
    }

    /// <summary>
    /// Mandatory PR linkage: every stock/asset PI item must reference a Purchase Receipt.
    /// Per ERPNext accounts/doctype/purchase_invoice/purchase_invoice.py → pr_required().
    /// Distinct from <see cref="ValidateThreeWayMatching"/>, which checks billed qty against
    /// received qty for items that already have a link — this checks the link itself exists.
    /// Skipped for return invoices.
    /// </summary>
    /// <param name="isStockItem">Resolves whether an item requires stock (Item.MaintainStock).</param>
    public static void ValidatePrRequiredLinkage(
        PurchaseInvoice invoice, bool prRequired, Func<Guid, bool> isStockItem)
    {
        if (!prRequired || invoice.IsReturn) return;

        var unlinkedItem = invoice.Items.FirstOrDefault(
            i => !i.PurchaseReceiptItemId.HasValue && isStockItem(i.ItemId));
        if (unlinkedItem != null)
        {
            throw new BusinessException(MyERPDomainErrorCodes.PurchaseReceiptLinkRequired)
                .WithData("itemDescription", unlinkedItem.Description);
        }
    }

    /// <summary>
    /// 3-Way Matching Validation: validates PI items against PR received qty.
    /// Per ERPNext buying_controller.validate_received_qty:
    /// - If pr_required is enabled (Buying Settings), PI cannot bill more than received.
    /// - Compares PI item qty against sum of PR items received for the same PO item.
    /// This prevents billing fraud (invoicing before goods are verified received).
    /// </summary>
    /// <param name="invoice">Purchase Invoice to validate</param>
    /// <param name="getReceivedQtyForPOItem">
    /// Function that returns total received qty for a specific PO item ID
    /// (resolved from PurchaseReceipt items linked to the same PO item).
    /// </param>
    /// <param name="prRequired">Whether Purchase Receipt is required before PI (from Buying Settings)</param>
    public static void ValidateThreeWayMatching(
        PurchaseInvoice invoice,
        Func<Guid, decimal> getReceivedQtyForPOItem,
        bool prRequired = false,
        Func<Guid, decimal>? getAlreadyBilledQtyForPOItem = null)
    {
        if (!prRequired || invoice.IsReturn) return;

        foreach (var group in invoice.Items
            .Where(i => i.PurchaseOrderItemId.HasValue)
            .GroupBy(i => i.PurchaseOrderItemId!.Value))
        {
            var invoicedQty = group.Sum(i => i.Quantity);
            var receivedQty = getReceivedQtyForPOItem(group.Key);
            var alreadyBilledQty = getAlreadyBilledQtyForPOItem?.Invoke(group.Key) ?? 0m;

            var maxBillableQty = receivedQty - alreadyBilledQty;
            if (invoicedQty > maxBillableQty)
            {
                var firstItem = group.First();
                throw new BusinessException(MyERPDomainErrorCodes.ThreeWayMatchingFailed)
                    .WithData("itemDescription", firstItem.Description)
                    .WithData("invoicedQty", invoicedQty)
                    .WithData("receivedQty", receivedQty)
                    .WithData("maxBillableQty", Math.Max(0m, maxBillableQty));
            }
        }
    }

    /// <summary>
    /// Validates linked Purchase Receipts: blocks submitting against closed PR items (per ERPNext PR #57596).
    /// </summary>
    public async Task ValidateLinkedPurchaseReceiptsAsync(PurchaseInvoice invoice)
    {
        if (invoice.IsReturn) return;

        var prItemIds = invoice.Items
            .Where(i => i.PurchaseReceiptItemId.HasValue)
            .Select(i => i.PurchaseReceiptItemId!.Value)
            .Distinct()
            .ToList();

        if (!prItemIds.Any()) return;

        var prRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseReceipt, Guid>>();
        var prQuery = await prRepo.GetQueryableAsync();
        var affectedPrs = prQuery
            .Where(pr => pr.Items.Any(i => prItemIds.Contains(i.Id)))
            .ToList();

        foreach (var pr in affectedPrs)
        {
            if (pr.Status == Core.DocumentStatus.Closed)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("purchaseReceiptNumber", pr.ReceiptNumber)
                    .WithData("detail", $"Purchase Receipt {pr.ReceiptNumber} is closed and cannot be invoiced.");
            }

            foreach (var piItem in invoice.Items.Where(i => i.PurchaseReceiptItemId.HasValue))
            {
                var prItem = pr.Items.FirstOrDefault(i => i.Id == piItem.PurchaseReceiptItemId!.Value);
                if (prItem != null && prItem.IsClosed)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Item {piItem.Description} is closed in Purchase Receipt {pr.ReceiptNumber} and cannot be processed further.");
                }
            }
        }
    }

    /// <summary>
    /// Updates linked Purchase Receipt item BilledQty after PI submit.
    /// Per ERPNext: update_billed_amount_in_pr updates PR Item billed_amt using FIFO.
    /// When reverse=true (cancel), decrements BilledQty.
    /// </summary>
    public async Task UpdateLinkedPurchaseReceiptBillingAsync(PurchaseInvoice invoice, bool reverse = false)
    {
        var prItemIds = invoice.Items
            .Where(i => i.PurchaseReceiptItemId.HasValue)
            .Select(i => i.PurchaseReceiptItemId!.Value)
            .Distinct()
            .ToList();

        if (!prItemIds.Any()) return;

        var prRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseReceipt, Guid>>();
        var prQuery = await prRepo.GetQueryableAsync();
        var affectedPrs = prQuery
            .Where(pr => pr.Items.Any(i => prItemIds.Contains(i.Id)))
            .ToList();

        var isCreditOrDebit = invoice.IsReturn || invoice.IsDebitNote;
        foreach (var pr in affectedPrs)
        {
            var prItemGroups = invoice.Items
                .Where(i => i.PurchaseReceiptItemId.HasValue)
                .GroupBy(i => i.PurchaseReceiptItemId!.Value);

            foreach (var group in prItemGroups)
            {
                var prItem = pr.Items.FirstOrDefault(i => i.Id == group.Key);
                if (prItem != null)
                {
                    var prFactor = prItem.ConversionFactor > 0 ? prItem.ConversionFactor : 1m;
                    var totalStockQty = group.Sum(i => Math.Abs(i.Quantity) * (i.ConversionFactor > 0 ? i.ConversionFactor : 1m));
                    var qtyInPrUom = Math.Round(totalStockQty / prFactor, 4);

                    // Per ERPNext billing_status.py: amount_difference_with_purchase_invoice =
                    // (pi_billed_rate - pr_rate) × billed_qty — tracks how much this PI's rate
                    // diverged from what was recorded at receipt time, accumulated across every
                    // PI that bills against this row.
                    var variance = group.Sum(i => (i.UnitPrice - prItem.UnitPrice) * Math.Abs(i.Quantity));

                    // Per ERPNext commit 00a2402839: a debit note made from a Purchase Return bills THAT
                    // return row (so it increases BilledQty on submit and decreases it on cancel/reverse),
                    // whereas a debit note against a normal Purchase Receipt reduces its billed qty.
                    var isReturnBillingReturnPr = invoice.IsReturn && (pr.IsReturn || prItem.Quantity < 0m);
                    if (isCreditOrDebit && !isReturnBillingReturnPr)
                    {
                        if (reverse)
                        {
                            // Reversing a debit note / return restores the billed quantity and variance
                            prItem.BilledQty = Math.Round(prItem.BilledQty + qtyInPrUom, 4);
                            prItem.AmountDifferenceWithPurchaseInvoice += variance;
                        }
                        else
                        {
                            // A debit note / return reduces the billed quantity and backs out its variance
                            prItem.BilledQty = Math.Max(0, Math.Round(prItem.BilledQty - qtyInPrUom, 4));
                            prItem.AmountDifferenceWithPurchaseInvoice -= variance;
                        }
                    }
                    else
                    {
                        if (reverse)
                        {
                            prItem.BilledQty = Math.Max(0, Math.Round(prItem.BilledQty - qtyInPrUom, 4));
                            prItem.AmountDifferenceWithPurchaseInvoice -= variance;
                        }
                        else
                        {
                            prItem.BilledQty = Math.Round(prItem.BilledQty + qtyInPrUom, 4);
                            prItem.AmountDifferenceWithPurchaseInvoice += variance;
                        }
                    }
                }
            }
            await prRepo.UpdateAsync(pr, autoSave: true);
        }
    }

    /// <summary>
    /// Validates exchange rate parity between Purchase Invoice and linked Purchase Receipts.
    /// Per ERPNext PR #58177: when billing against a PR under perpetual inventory, the PI exchange rate
    /// must match the PR exchange rate unless set_landed_cost_based_on_purchase_invoice_rate is enabled.
    /// </summary>
    public async Task ValidateExchangeRateWithPurchaseReceiptAsync(
        PurchaseInvoice invoice,
        IRepository<PurchaseReceipt, Guid> prRepository,
        bool isPerpetualInventory = true,
        bool setLandedCostBasedOnPiRate = false)
    {
        if (!isPerpetualInventory || setLandedCostBasedOnPiRate || invoice.IsReturn) return;

        var prItemIds = invoice.Items
            .Where(i => i.PurchaseReceiptItemId.HasValue)
            .Select(i => i.PurchaseReceiptItemId!.Value)
            .Distinct()
            .ToList();

        // Per ERPNext PR #64006 (commit 0479c32dc3): order invoices (without PR item links) that bill
        // against a PO already partially/unbilled received on submitted PRs must also match PR exchange rate.
        var poItemIds = invoice.UpdateStock
            ? new List<Guid>()
            : invoice.Items
                .Where(i => i.PurchaseOrderItemId.HasValue && !i.PurchaseReceiptItemId.HasValue)
                .Select(i => i.PurchaseOrderItemId!.Value)
                .Distinct()
                .ToList();

        if (!prItemIds.Any() && !poItemIds.Any()) return;

        var prQuery = await prRepository.WithDetailsAsync(p => p.Items);
        if (prQuery == null || !prQuery.Any())
        {
            prQuery = await prRepository.GetQueryableAsync();
        }
        var linkedPrs = prQuery
            .Where(pr => pr.Items.Any(pri => prItemIds.Contains(pri.Id))
                || (poItemIds.Count > 0
                    && pr.Status == Core.DocumentStatus.Submitted
                    && !pr.IsReturn
                    && pr.Items.Any(pri => pri.PurchaseOrderItemId.HasValue && poItemIds.Contains(pri.PurchaseOrderItemId.Value))))
            .ToList()
            .Where(pr => pr.Items.Any(pri => prItemIds.Contains(pri.Id))
                || pr.Items.Any(pri => pri.PurchaseOrderItemId.HasValue
                    && poItemIds.Contains(pri.PurchaseOrderItemId.Value)
                    && pri.PendingBillingQty > 0m))
            .ToList();

        foreach (var pr in linkedPrs)
        {
            if (pr.CurrencyCode == invoice.CurrencyCode && pr.ExchangeRate > 0 && pr.ExchangeRate != invoice.ExchangeRate)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ReturnExchangeRateMismatch)
                    .WithData("expected", pr.ExchangeRate)
                    .WithData("actual", invoice.ExchangeRate)
                    .WithData("purchaseReceiptNumber", pr.ReceiptNumber ?? pr.Id.ToString());
            }
        }
    }

    /// <summary>
    /// Validates that items are not duplicated when AllowMultipleItems is disabled in Buying Settings.
    /// Per ERPNext PR #59598 (commit 5a699ec5d3):
    /// Rows from different purchase receipts or orders do not count as duplicates,
    /// so the unique key is (ItemId, PurchaseReceiptItemId, PurchaseOrderItemId).
    /// </summary>
    public void ValidateDuplicateItems(PurchaseInvoice invoice, bool allowMultipleItems)
    {
        if (allowMultipleItems)
            return;

        var duplicates = invoice.Items
            .GroupBy(i => (i.ItemId, i.PurchaseReceiptItemId, i.PurchaseOrderItemId))
            .Any(g => g.Count() > 1);

        if (duplicates)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Same item cannot be entered multiple times.");
        }
    }

    /// <summary>
    /// Maps the remaining quantity to receive from a Purchase Invoice row onto a Purchase Receipt row,
    /// subtracting debit notes summed in stock UOM and converted to the invoice row's UOM
    /// per ERPNext commits d82d54cf42, e460e60a30, 3e5f527cfd, and 4dd309aec7 (<c>purchase_invoice/mapper.py</c>).
    /// </summary>
    public static (decimal Qty, decimal ReceivedQty, decimal StockQty, decimal Amount, decimal BaseAmount) CalculateMappedPurchaseReceiptItemFromInvoice(
        decimal invoiceRowQty,
        decimal invoiceRowConversionFactor,
        decimal invoiceRowRate,
        decimal invoiceConversionRate,
        decimal receivedAndMappedQtyInInvoiceUom,
        IEnumerable<(decimal DebitNoteQty, decimal DebitNoteConversionFactor)>? submittedDebitNoteRows,
        int qtyPrecision = 4)
    {
        var rowFactor = invoiceRowConversionFactor > 0m ? invoiceRowConversionFactor : 1m;
        var returnedStockQty = submittedDebitNoteRows?
            .Sum(d => -d.DebitNoteQty * (d.DebitNoteConversionFactor > 0m ? d.DebitNoteConversionFactor : 1m)) ?? 0m;
        var returnedQtyInRowUom = returnedStockQty / rowFactor;

        var rawPendingQty = invoiceRowQty - receivedAndMappedQtyInInvoiceUom - returnedQtyInRowUom;
        var pendingQty = Math.Max(Math.Round(rawPendingQty, qtyPrecision, MidpointRounding.AwayFromZero), 0m);

        var stockQty = pendingQty * rowFactor;
        var amount = pendingQty * invoiceRowRate;
        var baseAmount = amount * (invoiceConversionRate > 0m ? invoiceConversionRate : 1m);

        return (pendingQty, pendingQty, stockQty, amount, baseAmount);
    }

    /// <summary>
    /// Computes the returned quantity, stock-returned quantity, and billing-only returned quantity
    /// in the original Purchase Invoice row's UOM for the Billed Items To Be Received report
    /// per ERPNext commit ac3371a279 (<c>billed_items_to_be_received.py</c>).
    /// </summary>
    public static (decimal ReturnedQtyInInvoiceUom, decimal StockReturnedQtyInInvoiceUom, decimal BillingOnlyQtyInInvoiceUom) CalculateBilledItemsToBeReceivedDebitNoteQuantities(
        decimal originalInvoiceRowConversionFactor,
        IEnumerable<(bool UpdateStock, decimal Qty, decimal ReceivedQty, decimal ConversionFactor)>? submittedDebitNoteRows)
    {
        var originalFactor = originalInvoiceRowConversionFactor > 0m ? originalInvoiceRowConversionFactor : 1m;
        if (submittedDebitNoteRows == null)
        {
            return (0m, 0m, 0m);
        }

        decimal totalStockQty = 0m;
        decimal stockMovedQty = 0m;
        decimal billingOnlyStockQty = 0m;

        foreach (var row in submittedDebitNoteRows)
        {
            var factor = row.ConversionFactor > 0m ? row.ConversionFactor : 1m;
            var qtyInStockUom = -row.Qty * factor;
            totalStockQty += qtyInStockUom;

            if (row.UpdateStock)
            {
                stockMovedQty += -row.ReceivedQty * factor;
            }
            else
            {
                billingOnlyStockQty += qtyInStockUom;
            }
        }

        return (
            totalStockQty / originalFactor,
            stockMovedQty / originalFactor,
            billingOnlyStockQty / originalFactor);
    }

    /// <summary>
    /// Determines whether Tax Withholding (<c>apply_tds</c>) should be enabled and flagged in onload
    /// when creating a Purchase Invoice from another document per ERPNext commit f1504e8c71.
    /// </summary>
    public static bool ShouldEnableApplyTdsFromSupplierDefault(
        bool forValidate,
        Guid? supplierTaxWithholdingCategoryId,
        Guid? supplierTaxWithholdingGroupId)
    {
        if (forValidate)
        {
            return false;
        }

        return (supplierTaxWithholdingCategoryId.HasValue && supplierTaxWithholdingCategoryId.Value != Guid.Empty)
            || (supplierTaxWithholdingGroupId.HasValue && supplierTaxWithholdingGroupId.Value != Guid.Empty);
    }

    /// <summary>
    /// Computes the row-UOM rate for a standalone stock-updating Purchase Invoice Debit Note
    /// when the row rate is unset (<c>&lt;= 0</c>) per ERPNext PR #68802 (<c>buying_controller.py</c>):
    /// resolves missing conversion factor from item UOM metadata, rounds the stock lookup qty
    /// to <paramref name="stockQtyPrecision"/> to match SLE posting, and converts the stock-UOM
    /// valuation rate back to the row's transaction UOM.
    /// </summary>
    public static decimal CalculateStandaloneDebitNoteRowRate(
        decimal rowQty,
        decimal? rowConversionFactor,
        decimal? itemUomConversionFactor,
        Func<decimal, decimal> getStockValuationRate,
        int stockQtyPrecision = 6)
    {
        var conversionFactor = rowConversionFactor.HasValue && rowConversionFactor.Value > 0m
            ? rowConversionFactor.Value
            : (itemUomConversionFactor.HasValue && itemUomConversionFactor.Value > 0m
                ? itemUomConversionFactor.Value
                : 1m);

        var stockLookupQty = Math.Round(rowQty * conversionFactor, stockQtyPrecision, MidpointRounding.AwayFromZero);
        var stockValuationRate = getStockValuationRate(stockLookupQty);
        return stockValuationRate * conversionFactor;
    }

    /// <summary>
    /// Resolves the conversion factor for a standalone stock-updating Debit Note row whose UOM
    /// and stock UOM may not have been populated yet per ERPNext PR #69242 and PR #69301
    /// (<c>BuyingController.get_standalone_debit_note_conversion_factor</c>):
    /// - When <paramref name="rowUom"/> is blank, ignores any stale <paramref name="rowConversionFactor"/>
    ///   sent without a UOM and resolves from <paramref name="itemPurchaseUom"/> -&gt; <paramref name="itemStockUom"/>
    ///   using <paramref name="itemUomConversionFactor"/>.
    /// - Returns <c>1</c> whenever the effective UOM equals <paramref name="itemStockUom"/>.
    /// </summary>
    public static decimal ResolveStandaloneDebitNoteConversionFactor(
        string? rowUom,
        string? itemPurchaseUom,
        string? itemStockUom,
        decimal? rowConversionFactor,
        decimal? itemUomConversionFactor)
    {
        var hasExplicitRowUom = !string.IsNullOrWhiteSpace(rowUom);
        var effectiveUom = hasExplicitRowUom
            ? rowUom
            : (!string.IsNullOrWhiteSpace(itemPurchaseUom) ? itemPurchaseUom : itemStockUom);

        if (!string.IsNullOrWhiteSpace(effectiveUom)
            && !string.IsNullOrWhiteSpace(itemStockUom)
            && string.Equals(effectiveUom, itemStockUom, StringComparison.OrdinalIgnoreCase))
        {
            return 1m;
        }

        if (hasExplicitRowUom && rowConversionFactor.HasValue && rowConversionFactor.Value > 0m)
        {
            return rowConversionFactor.Value;
        }

        return itemUomConversionFactor.HasValue && itemUomConversionFactor.Value > 0m
            ? itemUomConversionFactor.Value
            : 1m;
    }

    /// <summary>
    /// Resolves the exchange rate used to price a standalone stock-updating Debit Note row
    /// per ERPNext PR #69301 (<c>BuyingController.get_standalone_debit_note_exchange_rate</c>):
    /// falls back <paramref name="invoiceCurrency"/> -&gt; <paramref name="supplierDefaultCurrency"/> -&gt;
    /// <paramref name="companyCurrency"/>; returns <c>1</c> when effective currency matches
    /// <paramref name="companyCurrency"/>, else <paramref name="conversionRate"/> (or <c>1</c> if unset).
    /// </summary>
    public static decimal ResolveStandaloneDebitNoteExchangeRate(
        string? invoiceCurrency,
        string? supplierDefaultCurrency,
        string? companyCurrency,
        decimal conversionRate)
    {
        var effectiveCurrency = !string.IsNullOrWhiteSpace(invoiceCurrency)
            ? invoiceCurrency
            : (!string.IsNullOrWhiteSpace(supplierDefaultCurrency) ? supplierDefaultCurrency : companyCurrency);

        if (string.IsNullOrWhiteSpace(effectiveCurrency)
            || string.Equals(effectiveCurrency, companyCurrency, StringComparison.OrdinalIgnoreCase))
        {
            return 1m;
        }

        return conversionRate > 0m ? conversionRate : 1m;
    }

    /// <summary>
    /// Prices a standalone stock-updating Purchase Invoice Debit Note row in both its own UOM and
    /// invoice currency per ERPNext PR #69242 (<c>BuyingController.set_rate_for_standalone_debit_note</c>):
    /// resolves the row UOM conversion factor, converts stock valuation rate by
    /// <c>valuationRate * conversionFactor / conversionRate</c> rounded to <paramref name="ratePrecision"/>,
    /// and rejects positive valuation rates that round down to <c>0</c> in the invoice currency.
    /// </summary>
    public static decimal CalculateStandaloneDebitNoteRowRate(
        int rowIdx,
        string itemCode,
        decimal rowQty,
        string? rowUom,
        string? itemPurchaseUom,
        string? itemStockUom,
        decimal? rowConversionFactor,
        decimal? itemUomConversionFactor,
        decimal conversionRate,
        Func<decimal, decimal> getStockValuationRate,
        int ratePrecision = 2,
        int stockQtyPrecision = 6)
    {
        var conversionFactor = ResolveStandaloneDebitNoteConversionFactor(
            rowUom, itemPurchaseUom, itemStockUom, rowConversionFactor, itemUomConversionFactor);
        var stockLookupQty = Math.Round(rowQty * conversionFactor, stockQtyPrecision, MidpointRounding.AwayFromZero);
        var stockValuationRate = getStockValuationRate(stockLookupQty);
        var fxRate = conversionRate > 0m ? conversionRate : 1m;
        var rowRate = Math.Round(
            stockValuationRate * conversionFactor / fxRate,
            ratePrecision,
            MidpointRounding.AwayFromZero);

        if (rowRate == 0m && stockValuationRate > 0m)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Row #{rowIdx}: The valuation rate of Item {itemCode} rounds to 0 in the invoice currency. Increase the precision of Rate or enter the rate.");
        }

        return rowRate;
    }

    /// <summary>
    /// Computes the remaining receivable quantity, stock quantity, and amounts when mapping a
    /// Purchase Invoice row to a Purchase Receipt per ERPNext PR #67799
    /// (<c>purchase_invoice/mapper.py: make_purchase_receipt</c>):
    /// deducts both already received/mapped qty AND returned qty (<c>returnedStockQty / conversionFactor</c>),
    /// rounds and clamps at <c>0</c>, and derives <c>StockQty</c>, <c>Amount</c>, and <c>BaseAmount</c>
    /// from the clamped pending qty.
    /// </summary>
    public static (decimal PendingQty, decimal StockQty, decimal Amount, decimal BaseAmount)
        CalculatePendingReceiptQtyFromPurchaseInvoice(
            decimal invoiceRowQty,
            decimal receivedAndMappedQty,
            decimal returnedStockQty,
            decimal conversionFactor,
            decimal rate,
            decimal conversionRate = 1m,
            int qtyPrecision = 4)
    {
        var factor = conversionFactor > 0m ? conversionFactor : 1m;
        var returnedQty = returnedStockQty / factor;
        var rawPending = invoiceRowQty - receivedAndMappedQty - returnedQty;
        var pendingQty = Math.Max(Math.Round(rawPending, qtyPrecision, MidpointRounding.AwayFromZero), 0m);
        var stockQty = pendingQty * factor;
        var amount = pendingQty * rate;
        var fxRate = conversionRate > 0m ? conversionRate : 1m;
        var baseAmount = amount * fxRate;
        return (pendingQty, stockQty, amount, baseAmount);
    }

    /// <summary>
    /// Computes row <c>Amount</c> for a return or debit-note row per ERPNext PR #66263
    /// (<c>taxes_and_totals.py</c>):
    /// - A return row with BOTH <c>qty == 0</c> and <c>rejectedQty == 0</c> (and not a Purchase Receipt)
    ///   is a rate adjustment return (<c>-rate</c>).
    /// - A fully rejected return row (<c>qty == 0</c>, <c>rejectedQty != 0</c>) moves its rejected qty
    ///   and bills <c>0</c> (matching the original invoice), NOT <c>-rate</c>.
    /// - A debit note with <c>qty == 0</c> bills <c>+rate</c>; otherwise <c>qty * rate</c>.
    /// </summary>
    public static decimal CalculateReturnOrDebitNoteRowAmount(
        decimal qty,
        decimal rejectedQty,
        decimal rate,
        bool isReturn,
        bool isDebitNote,
        bool isPurchaseReceipt,
        int precision = 2)
    {
        if (qty == 0m && rejectedQty == 0m && isReturn && !isPurchaseReceipt)
        {
            return Math.Round(-1m * rate, precision, MidpointRounding.AwayFromZero);
        }

        if (qty == 0m && isDebitNote)
        {
            return Math.Round(rate, precision, MidpointRounding.AwayFromZero);
        }

        return Math.Round(qty * rate, precision, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Resolves <c>ApplyTds</c> and its onload preservation flag when creating/mapping a Purchase Invoice
    /// from another document (e.g. Purchase Order / Purchase Receipt) per ERPNext PR #68529
    /// (<c>purchase_invoice.py: set_missing_values</c>):
    /// when not validating (<paramref name="forValidate"/> = false) and the supplier has a
    /// <paramref name="taxWithholdingCategory"/> or <paramref name="taxWithholdingGroup"/>,
    /// enables <c>ApplyTds</c> and marks <c>PreserveApplyTdsOnLoad = true</c> so client onload
    /// supplier refresh does not clear the flag.
    /// </summary>
    public static (bool ApplyTds, bool PreserveApplyTdsOnLoad) ResolveMappedInvoiceApplyTds(
        bool currentApplyTds,
        string? taxWithholdingCategory,
        string? taxWithholdingGroup,
        bool forValidate)
    {
        if (!forValidate
            && (!string.IsNullOrWhiteSpace(taxWithholdingCategory)
                || !string.IsNullOrWhiteSpace(taxWithholdingGroup)))
        {
            return (true, true);
        }

        return (currentApplyTds, false);
    }

    /// <summary>
    /// Computes the row rate for a standalone stock-updating Debit Note in its own UOM and invoice
    /// currency per ERPNext PR #69242 (<c>buying_controller.py: set_rate_for_standalone_debit_note</c>):
    /// <c>round(valuationRate * conversionFactor / exchangeRate, ratePrecision)</c>, throwing if a
    /// positive valuation rate rounds down to 0 in the invoice currency.
    /// </summary>
    public static decimal CalculateStandaloneDebitNoteRate(
        int rowIdx,
        string itemCode,
        decimal valuationRate,
        decimal conversionFactor,
        decimal exchangeRate,
        int ratePrecision = 2)
    {
        var cf = conversionFactor > 0m ? conversionFactor : 1m;
        var fx = exchangeRate > 0m ? exchangeRate : 1m;
        var rate = Math.Round(valuationRate * cf / fx, ratePrecision, MidpointRounding.AwayFromZero);

        if (rate == 0m && valuationRate > 0m)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("rowIdx", rowIdx)
                .WithData("itemCode", itemCode)
                .WithData("detail",
                    $"Row #{rowIdx}: The valuation rate of Item {itemCode} rounds to 0 in the invoice currency. Increase the precision of Rate or enter the rate.");
        }

        return rate;
    }

    /// <summary>
    /// Computes Purchase Invoice Debit Note quantities converted into the original invoice row's UOM
    /// per ERPNext PR #67696 (<c>purchase_invoice/mapper.py</c> &amp; <c>billed_items_to_be_received.py</c>):
    /// sums <c>-qty * conversionFactor</c> across submitted debit notes and divides once by
    /// <paramref name="originalInvoiceRowConversionFactor"/>, breaking out stock-updating vs billing-only returns.
    /// </summary>
    public static PurchaseInvoiceDebitNoteUomSummary CalculateDebitNoteReturnedQtyInInvoiceUom(
        decimal originalInvoiceRowConversionFactor,
        IEnumerable<PurchaseInvoiceDebitNoteRow>? debitNoteRows,
        decimal pendingQtyBeforeDebitNotes = 0m,
        int qtyPrecision = 4)
    {
        var origFactor = originalInvoiceRowConversionFactor > 0m ? originalInvoiceRowConversionFactor : 1m;
        var totalStockQty = 0m;
        var stockReturnedStockQty = 0m;
        var billingOnlyStockQty = 0m;

        if (debitNoteRows != null)
        {
            foreach (var row in debitNoteRows)
            {
                if (!row.IsSubmitted || !row.IsReturn)
                {
                    continue;
                }

                var cf = row.ConversionFactor > 0m ? row.ConversionFactor : 1m;
                var rowQtyInStock = -row.Qty * cf;
                totalStockQty += rowQtyInStock;

                if (row.UpdateStock)
                {
                    stockReturnedStockQty += -row.ReceivedQty * cf;
                }
                else
                {
                    billingOnlyStockQty += rowQtyInStock;
                }
            }
        }

        var returnedQty = totalStockQty / origFactor;
        var stockReturnedQty = stockReturnedStockQty / origFactor;
        var billingOnlyQty = billingOnlyStockQty / origFactor;
        var mappedReceiptQty = Math.Round(pendingQtyBeforeDebitNotes - returnedQty, qtyPrecision, MidpointRounding.AwayFromZero);

        return new PurchaseInvoiceDebitNoteUomSummary(
            returnedQty,
            stockReturnedQty,
            billingOnlyQty,
            mappedReceiptQty);
    }

    /// <summary>
    /// Values an internal transfer receipt row at the rounded stock quantity that leaves the in-transit
    /// warehouse per ERPNext PR #66943 (commit aa6aa4b971, <c>buying_controller.py: get_transit_amount</c>):
    /// <c>Round(qty * conversionFactor, stockQtyPrecision) * salesIncomingRate / conversionFactor</c>.
    /// </summary>
    public static decimal CalculateInternalTransferTransitAmount(
        decimal qty,
        decimal conversionFactor,
        decimal salesIncomingRate,
        int stockQtyPrecision = 4)
    {
        var factor = conversionFactor > 0m ? conversionFactor : 1m;
        var stockQty = Math.Round(qty * factor, stockQtyPrecision, MidpointRounding.AwayFromZero);
        return stockQty * salesIncomingRate / factor;
    }

    /// <summary>
    /// Computes the combined accepted + rejected transit valuation for an internal transfer return
    /// per ERPNext PR #66943 (<c>gl_composer.py: make_stock_adjustment_entry</c>).
    /// </summary>
    public static decimal CalculateInternalTransferReturnTransitNetRate(
        decimal acceptedQty,
        decimal rejectedQty,
        decimal conversionFactor,
        decimal salesIncomingRate,
        int stockQtyPrecision = 4)
    {
        return CalculateInternalTransferTransitAmount(acceptedQty, conversionFactor, salesIncomingRate, stockQtyPrecision)
             + CalculateInternalTransferTransitAmount(rejectedQty, conversionFactor, salesIncomingRate, stockQtyPrecision);
    }

    /// <summary>
    /// Returns the stock value that an internal transfer Purchase Invoice took out of the in-transit
    /// warehouse (positive for receipts, negative for returns) per ERPNext PR #66843 (commit 071a96ab14,
    /// <c>gl_composer.py: get_transit_stock_value</c>).
    /// Returns <c>null</c> when not an internal transfer, when <paramref name="fromWarehouseId"/> is missing,
    /// when <paramref name="rejectedWarehouseId"/> equals <paramref name="fromWarehouseId"/> (rejected stock
    /// stays in transit so its value cannot be isolated), or when no transit SLE value exists.
    /// </summary>
    public static decimal? ResolveInternalTransferTransitStockValue(
        bool isInternalTransfer,
        Guid? fromWarehouseId,
        Guid? rejectedWarehouseId,
        decimal? fromWarehouseStockValueDifference)
    {
        if (!isInternalTransfer
            || !fromWarehouseId.HasValue
            || fromWarehouseId.Value == Guid.Empty
            || (rejectedWarehouseId.HasValue && rejectedWarehouseId.Value == fromWarehouseId.Value)
            || !fromWarehouseStockValueDifference.HasValue)
        {
            return null;
        }

        return -fromWarehouseStockValueDifference.Value;
    }

    /// <summary>
    /// Computes the balanced accepted-warehouse debit amount for an internal transfer Purchase Invoice
    /// from the stock value leaving transit, minus the rounded rejected-warehouse stock value, plus
    /// landed cost voucher charges, rounded at <paramref name="precision"/> per ERPNext PR #66843
    /// (<c>gl_composer.py: make_stock_adjustment_entry</c>).
    /// </summary>
    public static decimal CalculateInternalTransferWarehouseDebitAmount(
        decimal transitStockValue,
        decimal? rejectedStockValue,
        decimal landedCostVoucherAmount,
        int precision = 2)
    {
        var roundedTransit = Math.Round(transitStockValue, precision, MidpointRounding.AwayFromZero);
        var roundedRejected = Math.Round(rejectedStockValue ?? 0m, precision, MidpointRounding.AwayFromZero);
        return Math.Round(roundedTransit - roundedRejected + landedCostVoucherAmount, precision, MidpointRounding.AwayFromZero);
    }
}

public readonly record struct PurchaseInvoiceDebitNoteRow(
    decimal Qty,
    decimal ReceivedQty,
    decimal ConversionFactor,
    bool UpdateStock,
    bool IsReturn = true,
    bool IsSubmitted = true);

public readonly record struct PurchaseInvoiceDebitNoteUomSummary(
    decimal ReturnedQtyInInvoiceUom,
    decimal StockReturnedQtyInInvoiceUom,
    decimal BillingOnlyQtyInInvoiceUom,
    decimal MappedPurchaseReceiptQty);
