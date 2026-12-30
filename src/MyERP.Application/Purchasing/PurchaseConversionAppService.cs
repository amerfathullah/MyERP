using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Inventory.Entities;
using MyERP.Permissions;
using MyERP.Purchasing.Entities;
using MyERP.Settings;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Settings;

namespace MyERP.Purchasing;

/// <summary>
/// Implements document-to-document conversion along the purchase pipeline.
/// Mirrors ERPNext's "Make Purchase Receipt", "Make Purchase Invoice" buttons.
/// </summary>
[Authorize(MyERPPermissions.PurchaseOrders.Default)]
public class PurchaseConversionAppService : ApplicationService, IPurchaseConversionAppService
{
    private readonly IRepository<PurchaseOrder, Guid> _purchaseOrderRepository;
    private readonly IRepository<PurchaseReceipt, Guid> _purchaseReceiptRepository;
    private readonly IRepository<PurchaseInvoice, Guid> _purchaseInvoiceRepository;
    private readonly IRepository<MaterialRequest, Guid> _materialRequestRepository;
    private readonly IRepository<RequestForQuotation, Guid> _rfqRepository;
    private readonly IRepository<SupplierQuotation, Guid> _sqRepository;
    private readonly IRepository<Supplier, Guid> _supplierRepository;
    private readonly IRepository<Item, Guid> _itemRepository;
    private readonly IDocumentNumberGenerator _numberGenerator;
    private readonly DocumentActivityLogService _activityLog;

    public PurchaseConversionAppService(
        IRepository<PurchaseOrder, Guid> purchaseOrderRepository,
        IRepository<PurchaseReceipt, Guid> purchaseReceiptRepository,
        IRepository<PurchaseInvoice, Guid> purchaseInvoiceRepository,
        IRepository<MaterialRequest, Guid> materialRequestRepository,
        IRepository<RequestForQuotation, Guid> rfqRepository,
        IRepository<SupplierQuotation, Guid> sqRepository,
        IRepository<Supplier, Guid> supplierRepository,
        IRepository<Item, Guid> itemRepository,
        IDocumentNumberGenerator numberGenerator,
        DocumentActivityLogService activityLog)
    {
        _purchaseOrderRepository = purchaseOrderRepository;
        _purchaseReceiptRepository = purchaseReceiptRepository;
        _purchaseInvoiceRepository = purchaseInvoiceRepository;
        _materialRequestRepository = materialRequestRepository;
        _rfqRepository = rfqRepository;
        _sqRepository = sqRepository;
        _supplierRepository = supplierRepository;
        _itemRepository = itemRepository;
        _numberGenerator = numberGenerator;
        _activityLog = activityLog;
    }

    private async Task PopulatePurchaseInvoiceLhdnDefaultsAsync(PurchaseInvoice invoice)
    {
        if (string.IsNullOrWhiteSpace(invoice.SupplierTin))
        {
            var supplier = await _supplierRepository.FindAsync(invoice.SupplierId);
            if (!string.IsNullOrWhiteSpace(supplier?.Tin))
            {
                invoice.SupplierTin = supplier!.Tin;
            }
        }

        if (string.IsNullOrWhiteSpace(invoice.BuyerTin))
        {
            var companyRepo = LazyServiceProvider?.LazyGetService<IRepository<Company, Guid>>();
            if (companyRepo != null)
            {
                var company = await companyRepo.FindAsync(invoice.CompanyId);
                if (!string.IsNullOrWhiteSpace(company?.TaxId))
                {
                    invoice.BuyerTin = company!.TaxId;
                }
            }
        }

        var missingClassItems = invoice.Items
            .Where(i => string.IsNullOrWhiteSpace(i.ClassificationCode))
            .ToList();
        if (missingClassItems.Count > 0)
        {
            var itemIds = missingClassItems.Select(i => i.ItemId).Distinct().ToList();
            var itemMasters = await _itemRepository.GetListAsync(i => itemIds.Contains(i.Id));
            if (itemMasters is { Count: > 0 })
            {
                var classByItemId = itemMasters
                    .Where(i => !string.IsNullOrWhiteSpace(i.LhdnClassificationCode))
                    .ToDictionary(i => i.Id, i => i.LhdnClassificationCode!);
                foreach (var row in missingClassItems)
                {
                    if (classByItemId.TryGetValue(row.ItemId, out var code))
                    {
                        row.ClassificationCode = code;
                    }
                }
            }
        }
    }

    [Authorize(MyERPPermissions.PurchaseReceipts.Create)]
    public async Task<PurchaseReceiptDto> ConvertPurchaseOrderToReceiptAsync(Guid purchaseOrderId)
    {
        var po = await _purchaseOrderRepository.GetAsync(purchaseOrderId);

        if (po.Status == Core.DocumentStatus.Draft || po.Status == Core.DocumentStatus.Cancelled)
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustBeSubmittedForConversion);

        var receiptNumber = await _numberGenerator.GenerateAsync("PurchaseReceipt", po.CompanyId);

        var receipt = new PurchaseReceipt(
            GuidGenerator.Create(),
            po.CompanyId,
            po.SupplierId,
            po.Items.FirstOrDefault(i => i.WarehouseId.HasValue)?.WarehouseId
                ?? throw new BusinessException("MyERP:01007")
                    .WithData("documentType", "Purchase Receipt — no warehouse set on Purchase Order items"),
            receiptNumber,
            MalaysiaTime.Today,
            po.TenantId);

        receipt.PurchaseOrderId = po.Id;
        receipt.IsSubcontracted = po.IsSubcontracted;
        receipt.CurrencyCode = po.CurrencyCode;
        var (prExchangeRate, prUseTxRate) = await ResolveExchangeRateForMappingFromOrderAsync(
            po.CompanyId, po.CurrencyCode, po.ExchangeRate, receipt.PostingDate);
        receipt.ExchangeRate = prExchangeRate;
        receipt.UseTransactionDateExchangeRate = prUseTxRate;

        // Deduct quantities already mapped in draft Purchase Receipts (per ERPNext PR #58617)
        var prQuery = await _purchaseReceiptRepository.GetQueryableAsync();
        var draftReceipts = prQuery
            .Where(pr => pr.Status == Core.DocumentStatus.Draft)
            .SelectMany(pr => pr.Items)
            .Where(i => i.PurchaseOrderItemId.HasValue)
            .GroupBy(i => i.PurchaseOrderItemId!.Value)
            .Select(g => new { PoItemId = g.Key, Qty = g.Sum(i => i.Quantity) })
            .ToList();
        var draftReceiptQtyByItem = draftReceipts.ToDictionary(x => x.PoItemId, x => x.Qty);

        foreach (var item in po.Items)
        {
            // Only convert pending receipt qty minus draft mapped qty (supports partial receipts)
            var draftQty = draftReceiptQtyByItem.GetValueOrDefault(item.Id, 0m);
            var pendingQty = Math.Max(0, item.PendingReceiptQty - draftQty);
            if (pendingQty > 0)
            {
                var itemTax = item.Quantity > 0 ? Math.Round(item.TaxAmount * (pendingQty / item.Quantity), 2) : 0m;
                receipt.AddItem(item.ItemId, item.Description, pendingQty, item.UnitPrice, itemTax, item.Uom, item.Id);
                // Carry forward UOM conversion data from PO item
                var lastItem = receipt.Items[^1];
                lastItem.StockUom = item.StockUom;
                lastItem.ConversionFactor = item.ConversionFactor;
                lastItem.MaterialRequestItemId = item.MaterialRequestItemId;
                // Propagate per-item warehouse override
                if (item.WarehouseId.HasValue)
                    lastItem.WarehouseId = item.WarehouseId;
            }
        }

        if (receipt.Items.Count == 0)
            throw new BusinessException(MyERPDomainErrorCodes.DocumentAlreadyConverted)
                .WithData("documentType", "PurchaseOrder")
                .WithData("documentNumber", po.OrderNumber)
                .WithData("reason", "All items in this Purchase Order have been fully received or have pending draft receipts.");

        await _purchaseReceiptRepository.InsertAsync(receipt, autoSave: true);

        // Audit trail
        await _activityLog.LogConvertedAsync("PurchaseOrder", po.Id, po.CompanyId,
            "PurchaseReceipt", receipt.Id, po.OrderNumber, po.TenantId);

        return ObjectMapper.Map<PurchaseReceipt, PurchaseReceiptDto>(receipt);
    }

    [Authorize(MyERPPermissions.PurchaseInvoices.Create)]
    public async Task<PurchaseInvoiceDto> ConvertPurchaseOrderToInvoiceAsync(Guid purchaseOrderId)
    {
        var po = await _purchaseOrderRepository.GetAsync(purchaseOrderId);

        if (po.Status == Core.DocumentStatus.Draft || po.Status == Core.DocumentStatus.Cancelled)
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustBeSubmittedForConversion);

        // Per ERPNext PR #58966 / PR #58816: exclude fully billed orders
        if (po.PerBilled >= 100m && po.Items.All(i => i.PendingBillingQty <= 0))
            throw new BusinessException(MyERPDomainErrorCodes.DocumentAlreadyConverted)
                .WithData("documentType", "PurchaseOrder")
                .WithData("documentNumber", po.OrderNumber)
                .WithData("reason", "Purchase Order is already fully billed.");

        var invoiceNumber = await _numberGenerator.GenerateAsync("PurchaseInvoice", po.CompanyId);

        var invoice = new PurchaseInvoice(
            GuidGenerator.Create(),
            po.CompanyId,
            po.SupplierId,
            invoiceNumber,
            MalaysiaTime.Today,
            po.TenantId);

        invoice.CurrencyCode = po.CurrencyCode;
        invoice.PriceListId = po.PriceListId;
        invoice.CostCenterId = po.CostCenterId;
        invoice.ProjectId = po.ProjectId;
        invoice.BillingAddressId = po.BillingAddressId;
        invoice.TermsAndConditionsId = po.TermsAndConditionsId;
        invoice.Terms = po.Terms;
        invoice.IsSubcontracted = po.IsSubcontracted;
        invoice.Notes = po.Notes;
        var (piExchangeRate, piUseTxRate) = await ResolveExchangeRateForMappingFromOrderAsync(
            po.CompanyId, po.CurrencyCode, po.ExchangeRate, invoice.IssueDate);
        invoice.ExchangeRate = piExchangeRate;
        invoice.UseTransactionDateExchangeRate = piUseTxRate;

        // Deduct quantities already mapped in draft Purchase Invoices (per ERPNext PR #58617, PR #61336 / commit a92445f67e, b0f8368c93)
        var poItemIds = po.Items.Select(i => i.Id).ToList();
        var draftInvoiceQtyByItem = new Dictionary<Guid, decimal>();

        if (poItemIds.Count > 0)
        {
            var piQuery = await _purchaseInvoiceRepository.GetQueryableAsync();
            var draftInvoices = piQuery
                .Where(pi => pi.Status == Core.DocumentStatus.Draft && !pi.IsReturn && !pi.IsDebitNote)
                .SelectMany(pi => pi.Items)
                .Where(i => i.PurchaseOrderItemId.HasValue && poItemIds.Contains(i.PurchaseOrderItemId.Value))
                .ToList();

            draftInvoiceQtyByItem = draftInvoices
                .GroupBy(i => i.PurchaseOrderItemId!.Value)
                .ToDictionary(
                    g => g.Key,
                    g => g.Sum(i =>
                    {
                        var poItem = po.Items.FirstOrDefault(poi => poi.Id == g.Key);
                        var factor = poItem != null && poItem.ConversionFactor > 0 ? poItem.ConversionFactor : 1m;
                        return (i.Quantity * i.ConversionFactor) / factor;
                    })
                );
        }

        foreach (var item in po.Items)
        {
            // Only bill pending qty minus draft mapped qty (rounded to precision per PR #61336 / commit b0f8368c93)
            var draftQty = draftInvoiceQtyByItem.GetValueOrDefault(item.Id, 0m);
            var pendingQty = Math.Max(0, Math.Round(item.PendingBillingQty - draftQty, 4));
            if (pendingQty > 0.0001m)
            {
                var itemTax = item.Quantity > 0 ? Math.Round(item.TaxAmount * (pendingQty / item.Quantity), 2) : 0m;
                invoice.AddItem(item.ItemId, item.Description, pendingQty, item.UnitPrice, itemTax, item.Uom, item.WarehouseId);
                var lastItem = invoice.Items.Last();
                lastItem.PurchaseOrderItemId = item.Id;
                lastItem.MaterialRequestItemId = item.MaterialRequestItemId;
                lastItem.StockUom = item.StockUom;
                lastItem.ConversionFactor = item.ConversionFactor;
            }
        }

        if (invoice.Items.Count == 0)
            throw new BusinessException(MyERPDomainErrorCodes.DocumentAlreadyConverted)
                .WithData("documentType", "PurchaseOrder")
                .WithData("documentNumber", po.OrderNumber)
                .WithData("reason", "All items in this Purchase Order have been fully billed or have pending draft invoices.");

        if (po.AdditionalDiscountPercentage > 0m)
        {
            invoice.AdditionalDiscountPercentage = po.AdditionalDiscountPercentage;
        }
        if (po.DiscountAmount > 0m)
        {
            var poGross = po.Items.Sum(i => i.Quantity * i.UnitPrice);
            var ratio = poGross > 0m ? Math.Min(1m, invoice.NetTotal / poGross) : 1m;
            invoice.DiscountAmount = Math.Round(po.DiscountAmount * ratio, 2, MidpointRounding.AwayFromZero);
        }

        await PopulatePurchaseInvoiceLhdnDefaultsAsync(invoice);

        await _purchaseInvoiceRepository.InsertAsync(invoice, autoSave: true);

        // Audit trail
        await _activityLog.LogConvertedAsync("PurchaseOrder", po.Id, po.CompanyId,
            "PurchaseInvoice", invoice.Id, po.OrderNumber, po.TenantId);

        return ObjectMapper.Map<PurchaseInvoice, PurchaseInvoiceDto>(invoice);
    }

    [Authorize(MyERPPermissions.PurchaseInvoices.Create)]
    public async Task<PurchaseInvoiceDto> ConvertPurchaseReceiptToInvoiceAsync(Guid purchaseReceiptId)
    {
        var receipt = await _purchaseReceiptRepository.GetAsync(purchaseReceiptId);

        if (receipt.Status != Core.DocumentStatus.Submitted)
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustBeSubmittedForConversion);

        // Per ERPNext PR #58966 / commit 5f216c5d55: exclude fully billed receipts
        if (receipt.PerBilled >= 100m)
            throw new BusinessException(MyERPDomainErrorCodes.DocumentAlreadyConverted)
                .WithData("documentType", "PurchaseReceipt")
                .WithData("documentNumber", receipt.ReceiptNumber)
                .WithData("reason", "Purchase Receipt is already fully billed.");

        var invoiceNumber = await _numberGenerator.GenerateAsync("PurchaseInvoice", receipt.CompanyId);

        var invoice = new PurchaseInvoice(
            GuidGenerator.Create(),
            receipt.CompanyId,
            receipt.SupplierId,
            invoiceNumber,
            MalaysiaTime.Today,
            receipt.TenantId);

        invoice.BranchId = receipt.BranchId;
        invoice.IsSubcontracted = receipt.IsSubcontracted;
        invoice.CurrencyCode = receipt.CurrencyCode;
        invoice.Notes = receipt.Notes;
        invoice.ExchangeRate = receipt.ExchangeRate > 0 ? receipt.ExchangeRate : 1m;
        invoice.UseTransactionDateExchangeRate = false;
        invoice.UpdateStock = false; // Stock is already received via Purchase Receipt
        invoice.IsReturn = receipt.IsReturn;

        // Inherit PO-level accounting & terms defaults when linked (ERPNext purchase_receipt/mapper.py)
        var firstPoItemId = receipt.Items.FirstOrDefault(i => i.PurchaseOrderItemId.HasValue)?.PurchaseOrderItemId;
        if (firstPoItemId.HasValue)
        {
            var poQuery = await _purchaseOrderRepository.GetQueryableAsync();
            var linkedPo = poQuery.FirstOrDefault(p => p.Items.Any(i => i.Id == firstPoItemId.Value));
            if (linkedPo != null)
            {
                invoice.CostCenterId ??= linkedPo.CostCenterId;
                invoice.ProjectId ??= linkedPo.ProjectId;
                invoice.PriceListId ??= linkedPo.PriceListId;
                invoice.BillingAddressId ??= linkedPo.BillingAddressId;
                invoice.TermsAndConditionsId ??= linkedPo.TermsAndConditionsId;
                invoice.Terms ??= linkedPo.Terms;
            }
        }

        PurchaseInvoice? origPrInv = null;
        if (receipt.IsReturn)
        {
            invoice.EInvoiceDocType = Sales.EInvoiceDocumentType.SelfBilledCreditNote;
            if (receipt.ReturnAgainstId.HasValue)
            {
                var origPr = await _purchaseReceiptRepository.FindAsync(receipt.ReturnAgainstId.Value, includeDetails: true);
                var origPrItemIds = origPr?.Items.Select(x => x.Id).ToHashSet() ?? new HashSet<Guid>();
                if (origPrItemIds.Count > 0)
                {
                    var origPiCandidates = await _purchaseInvoiceRepository.WithDetailsAsync(p => p.Items);
                    origPrInv = origPiCandidates.FirstOrDefault(p =>
                        !p.IsReturn
                        && p.Status != Core.DocumentStatus.Cancelled
                        && p.Items.Any(item => item.PurchaseReceiptItemId.HasValue && origPrItemIds.Contains(item.PurchaseReceiptItemId.Value)));
                }

                if (origPrInv != null)
                {
                    invoice.ReturnAgainstId = origPrInv.Id;
                    invoice.CurrencyCode = origPrInv.CurrencyCode;
                    invoice.ExchangeRate = origPrInv.ExchangeRate > 0 ? origPrInv.ExchangeRate : invoice.ExchangeRate;
                    invoice.CostCenterId = origPrInv.CostCenterId;
                    if (origPrInv.CreditToAccountId != Guid.Empty)
                        invoice.CreditToAccountId = origPrInv.CreditToAccountId;
                    invoice.SupplierTin = origPrInv.SupplierTin;
                    invoice.BuyerTin = origPrInv.BuyerTin;
                    invoice.IsSubmitToLhdn = origPrInv.IsSubmitToLhdn;
                }
            }
        }

        // Deduct quantities already mapped in draft Purchase Invoices (per ERPNext PR #58617 & PR #60570)
        var prItemIds = receipt.Items.Select(i => i.Id).ToList();
        var draftInvoiceQtyByPrItem = new Dictionary<Guid, decimal>();

        if (prItemIds.Count > 0)
        {
            var piQuery2 = await _purchaseInvoiceRepository.GetQueryableAsync();
            var draftInvoices2 = piQuery2
                .Where(pi => pi.Status == Core.DocumentStatus.Draft && pi.IsReturn == receipt.IsReturn && !pi.IsDebitNote)
                .SelectMany(pi => pi.Items)
                .Where(i => i.PurchaseReceiptItemId.HasValue && prItemIds.Contains(i.PurchaseReceiptItemId.Value))
                .ToList();

            draftInvoiceQtyByPrItem = draftInvoices2
                .GroupBy(i => i.PurchaseReceiptItemId!.Value)
                .ToDictionary(
                    g => g.Key,
                    g => g.Sum(i =>
                    {
                        var prItem = receipt.Items.FirstOrDefault(pri => pri.Id == g.Key);
                        var factor = prItem != null && prItem.ConversionFactor > 0 ? prItem.ConversionFactor : 1m;
                        return (Math.Abs(i.Quantity) * (i.ConversionFactor > 0 ? i.ConversionFactor : 1m)) / factor;
                    })
                );
        }

        foreach (var item in receipt.Items)
        {
            if (item.IsClosed) continue;
            var draftQty = draftInvoiceQtyByPrItem.GetValueOrDefault(item.Id, 0m);
            // Use PendingBillingQty (includes rejected qty when accepted qty is 0, per PR #58885)
            var pendingQty = Math.Max(0, item.PendingBillingQty - draftQty);
            if (pendingQty <= 0) continue;

            var absItemQty = Math.Abs(item.Quantity);
            var scaledTax = absItemQty > 0m
                ? Math.Round(Math.Abs(item.TaxAmount) * (pendingQty / absItemQty), 2, MidpointRounding.AwayFromZero)
                : Math.Abs(item.TaxAmount);
            var itemQty = receipt.IsReturn ? -pendingQty : pendingQty;
            var itemTax = receipt.IsReturn ? -scaledTax : scaledTax;
            invoice.AddItem(item.ItemId, item.Description, itemQty, item.UnitPrice, itemTax, item.Uom, item.WarehouseId ?? receipt.WarehouseId);
            var lastItem = invoice.Items.Last();
            lastItem.PurchaseOrderItemId = item.PurchaseOrderItemId;
            lastItem.PurchaseReceiptItemId = item.Id;
            lastItem.MaterialRequestItemId = item.MaterialRequestItemId;
            lastItem.StockUom = item.StockUom;
            lastItem.ConversionFactor = item.ConversionFactor;

            if (origPrInv != null)
            {
                var origPiItem = origPrInv.Items.FirstOrDefault(oi =>
                    (item.PurchaseOrderItemId.HasValue && oi.PurchaseOrderItemId == item.PurchaseOrderItemId) ||
                    oi.ItemId == item.ItemId);
                if (origPiItem != null)
                {
                    lastItem.TaxCategoryId ??= origPiItem.TaxCategoryId;
                    lastItem.ClassificationCode ??= origPiItem.ClassificationCode;
                }
            }
        }

        if (invoice.Items.Count == 0)
            throw new BusinessException(MyERPDomainErrorCodes.DocumentAlreadyConverted)
                .WithData("documentType", "PurchaseReceipt")
                .WithData("documentNumber", receipt.ReceiptNumber)
                .WithData("reason", "All items in this Purchase Receipt have been fully billed or have pending draft invoices.");

        await PopulatePurchaseInvoiceLhdnDefaultsAsync(invoice);

        await _purchaseInvoiceRepository.InsertAsync(invoice, autoSave: true);

        // Audit trail
        await _activityLog.LogConvertedAsync("PurchaseReceipt", receipt.Id, receipt.CompanyId,
            "PurchaseInvoice", invoice.Id, receipt.ReceiptNumber, receipt.TenantId);

        return ObjectMapper.Map<PurchaseInvoice, PurchaseInvoiceDto>(invoice);
    }

    /// <summary>
    /// Converts a submitted Purchase Invoice into a Purchase Receipt.
    /// Per ERPNext purchase_invoice/mapper.py (make_purchase_receipt): each row carries over what is neither
    /// received nor given back by a debit note yet, and keeps a link to the invoice row it receives.
    /// </summary>
    [Authorize(MyERPPermissions.PurchaseReceipts.Create)]
    public async Task<PurchaseReceiptDto> ConvertPurchaseInvoiceToReceiptAsync(Guid purchaseInvoiceId)
    {
        var pi = await _purchaseInvoiceRepository.GetAsync(purchaseInvoiceId);

        if (pi.Status == Core.DocumentStatus.Draft || pi.Status == Core.DocumentStatus.Cancelled)
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustBeSubmittedForConversion);

        if (pi.IsReturn || pi.IsDebitNote)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Cannot create a Purchase Receipt for return Purchase Invoices (Debit Notes).");

        var receiptNumber = await _numberGenerator.GenerateAsync("PurchaseReceipt", pi.CompanyId);

        // Find debit notes against this purchase invoice to subtract returned quantities (PR #50971 / commit 66407d22fc).
        // Project Items directly in LINQ so EF Core loads child rows instead of returning empty navigation collections.
        var piQuery = await _purchaseInvoiceRepository.GetQueryableAsync();
        var debitNoteItems = piQuery
            .Where(d => d.IsReturn
                     && d.ReturnAgainstId == pi.Id
                     && d.Status != Core.DocumentStatus.Draft
                     && d.Status != Core.DocumentStatus.Cancelled)
            .SelectMany(d => d.Items)
            .Select(i => new { i.ItemId, i.PurchaseInvoiceItemId, i.Quantity, i.ConversionFactor })
            .ToList();
        var debitNoteRowsByInvoiceRow = debitNoteItems
            .Where(i => i.PurchaseInvoiceItemId.HasValue)
            .ToLookup(i => i.PurchaseInvoiceItemId!.Value, i => (i.Quantity, i.ConversionFactor));

        // Debit note rows that name no invoice row are taken off the item's rows in order
        var remainingReturnedStockByItem = debitNoteItems
            .Where(i => !i.PurchaseInvoiceItemId.HasValue)
            .GroupBy(dni => dni.ItemId)
            .ToDictionary(
                g => g.Key,
                g => g.Sum(dni => Math.Abs(dni.Quantity) * (dni.ConversionFactor > 0 ? dni.ConversionFactor : 1m)));

        var warehouseId = pi.WarehouseId
            ?? pi.Items.FirstOrDefault(i => i.WarehouseId.HasValue)?.WarehouseId
            ?? (await _itemRepository.FindAsync(pi.Items.FirstOrDefault()?.ItemId ?? Guid.Empty))?.DefaultWarehouseId
            ?? throw new BusinessException("MyERP:01007")
                .WithData("documentType", "Purchase Receipt — no warehouse set on Purchase Invoice items");

        var receipt = new PurchaseReceipt(
            GuidGenerator.Create(),
            pi.CompanyId,
            pi.SupplierId,
            warehouseId,
            receiptNumber,
            MalaysiaTime.Today,
            pi.TenantId);

        receipt.BranchId = pi.BranchId;
        receipt.IsSubcontracted = pi.IsSubcontracted;
        receipt.CurrencyCode = pi.CurrencyCode;
        receipt.ExchangeRate = pi.ExchangeRate > 0 ? pi.ExchangeRate : 1m;
        receipt.UseTransactionDateExchangeRate = false;

        // Quantities already on draft receipts are not offered twice
        var invoiceRowIds = pi.Items.Select(i => i.Id).ToList();
        var receiptQuery = await _purchaseReceiptRepository.GetQueryableAsync();
        var draftStockByInvoiceRow = receiptQuery
            .Where(pr => pr.Status == Core.DocumentStatus.Draft && !pr.IsReturn)
            .SelectMany(pr => pr.Items)
            .Where(i => i.PurchaseInvoiceItemId.HasValue && invoiceRowIds.Contains(i.PurchaseInvoiceItemId.Value))
            .Select(i => new { InvoiceRowId = i.PurchaseInvoiceItemId!.Value, i.ReceivedQty, i.ConversionFactor })
            .ToList()
            .GroupBy(i => i.InvoiceRowId)
            .ToDictionary(g => g.Key, g => g.Sum(i => i.ReceivedQty * (i.ConversionFactor > 0 ? i.ConversionFactor : 1m)));

        foreach (var item in pi.Items)
        {
            // Billed from a receipt, or put in stock by the invoice itself: nothing left to receive
            if (pi.UpdateStock || item.PurchaseReceiptItemId.HasValue) continue;

            var factor = item.ConversionFactor > 0 ? item.ConversionFactor : 1m;
            var openQty = DomainServices.PurchaseInvoiceManager.CalculateMappedPurchaseReceiptItemFromInvoice(
                item.Quantity, factor, item.UnitPrice, pi.ExchangeRate,
                item.ReceivedQty + draftStockByInvoiceRow.GetValueOrDefault(item.Id) / factor,
                debitNoteRowsByInvoiceRow[item.Id]).Qty;
            var itemStockQty = openQty * factor;
            var availReturnedStock = remainingReturnedStockByItem.GetValueOrDefault(item.ItemId, 0m);
            var consumedReturnedStock = Math.Min(itemStockQty, availReturnedStock);
            remainingReturnedStockByItem[item.ItemId] = Math.Max(0m, availReturnedStock - consumedReturnedStock);
            var pendingQty = Math.Max(0m, (itemStockQty - consumedReturnedStock) / factor);
            if (pendingQty <= 0.0000001m) continue;

            var itemTax = item.Quantity > 0
                ? Math.Round(item.TaxAmount * (pendingQty / item.Quantity), 2, MidpointRounding.AwayFromZero)
                : 0m;
            receipt.AddItem(item.ItemId, item.Description, pendingQty, item.UnitPrice, itemTax, item.Uom, purchaseOrderItemId: item.PurchaseOrderItemId,
                purchaseInvoiceItemId: item.Id);
            var lastItem = receipt.Items[^1];
            lastItem.StockUom = item.StockUom;
            lastItem.ConversionFactor = factor;
            lastItem.MaterialRequestItemId = item.MaterialRequestItemId;
            if (item.WarehouseId.HasValue)
                lastItem.WarehouseId = item.WarehouseId;
        }

        if (receipt.Items.Count == 0)
            throw new BusinessException(MyERPDomainErrorCodes.DocumentAlreadyConverted)
                .WithData("documentType", "PurchaseInvoice")
                .WithData("documentNumber", pi.InvoiceNumber)
                .WithData("reason", "All items have already been received or returned.");

        await _purchaseReceiptRepository.InsertAsync(receipt, autoSave: true);

        await _activityLog.LogConvertedAsync("PurchaseInvoice", pi.Id, pi.CompanyId,
            "PurchaseReceipt", receipt.Id, pi.InvoiceNumber, pi.TenantId);

        return ObjectMapper.Map<PurchaseReceipt, PurchaseReceiptDto>(receipt);
    }

    /// <summary>
    /// Converts a submitted Material Request (Purchase type) into a Purchase Order.
    /// MR items where OrderedQuantity &lt; Quantity get carried over.
    /// </summary>
    [Authorize(MyERPPermissions.PurchaseOrders.Create)]
    public async Task<PurchaseOrderDto> ConvertMaterialRequestToPurchaseOrderAsync(
        Guid materialRequestId, Guid supplierId)
    {
        var mr = await _materialRequestRepository.GetAsync(materialRequestId);

        if (mr.Status != Core.DocumentStatus.Submitted)
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustBeSubmittedForConversion);

        if (mr.RequestType != MaterialRequestType.Purchase && mr.RequestType != MaterialRequestType.Subcontracting)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("reason", "Only Purchase and Subcontracting Material Requests can be converted to PO");

        var orderNumber = await _numberGenerator.GenerateAsync("PurchaseOrder", mr.CompanyId);

        var today = MalaysiaTime.Today;
        var expectedDate = mr.RequiredByDate.HasValue && mr.RequiredByDate.Value.Date >= today
            ? mr.RequiredByDate.Value
            : today;

        var po = new PurchaseOrder(
            GuidGenerator.Create(), mr.CompanyId, supplierId, orderNumber,
            today, mr.TenantId)
        {
            ExpectedDeliveryDate = expectedDate,
            ProjectId = mr.ProjectId,
            IsSubcontracted = mr.RequestType == MaterialRequestType.Subcontracting
        };

        // Account for draft Purchase Orders in the system (per ERPNext PR #58617 / commit d8432d92c8)
        // Sum draft PO quantities in stock UOM before converting back to MR UOM (per ERPNext PR #66281)
        var poQuery = await _purchaseOrderRepository.GetQueryableAsync();
        var draftPoStockQtyMap = poQuery
            .Where(p => p.CompanyId == mr.CompanyId && p.Status == Core.DocumentStatus.Draft)
            .SelectMany(p => p.Items)
            .Where(i => i.MaterialRequestItemId.HasValue)
            .Select(i => new
            {
                MrItemId = i.MaterialRequestItemId!.Value,
                i.Quantity,
                i.ConversionFactor
            })
            .ToList()
            .GroupBy(i => i.MrItemId)
            .ToDictionary(
                g => g.Key,
                g => g.Sum(i => i.Quantity * (i.ConversionFactor > 0 ? i.ConversionFactor : 1m)));

        foreach (var mrItem in mr.Items)
        {
            var mrFactor = mrItem.ConversionFactor > 0 ? mrItem.ConversionFactor : 1m;
            var draftStockQty = draftPoStockQtyMap.GetValueOrDefault(mrItem.Id, 0m);
            var pendingStockQty = Math.Max(0m, (MyERP.Purchasing.DomainServices.MaterialRequestManager.GetPendingQty(mrItem) * mrFactor) - draftStockQty);
            var pendingQty = mrFactor == 1m ? pendingStockQty : pendingStockQty / mrFactor;
            if (pendingQty <= 0) continue;

            // Get item for buying price
            var item = await _itemRepository.FindAsync(mrItem.ItemId);
            var rate = item?.StandardBuyingPrice ?? 0m;

            po.AddItem(mrItem.ItemId, mrItem.ItemName, pendingQty, rate, 0m, mrItem.Uom);

            // Link PO item back to MR item and preserve warehouse/project (ERPNext material_request/mapper.py)
            var poItem = po.Items.Last();
            poItem.MaterialRequestItemId = mrItem.Id;
            poItem.WarehouseId = mrItem.WarehouseId ?? mr.TargetWarehouseId;
            poItem.ProjectId = mrItem.ProjectId ?? mr.ProjectId;
            poItem.ConversionFactor = mrFactor;
            poItem.StockUom = item?.Uom ?? mrItem.Uom;
            poItem.ExpectedDeliveryDate = expectedDate;
        }

        if (!po.Items.Any())
            throw new BusinessException(MyERPDomainErrorCodes.DocumentAlreadyConverted)
                .WithData("documentType", "MaterialRequest")
                .WithData("documentNumber", mr.RequestNumber)
                .WithData("reason", "All items in this Material Request have been fully ordered or have pending draft Purchase Orders.");

        await _purchaseOrderRepository.InsertAsync(po, autoSave: true);

        await _activityLog.LogConvertedAsync("MaterialRequest", mr.Id, mr.CompanyId,
            "PurchaseOrder", po.Id, mr.RequestNumber, mr.TenantId);

        return ObjectMapper.Map<PurchaseOrder, PurchaseOrderDto>(po);
    }

    /// <summary>
    /// Creates Purchase Orders from MR with per-item supplier selection and qty adjustment.
    /// Per ERPNext PR #57676: creates one PO per supplier from selected items.
    /// Rejects duplicate MR items, validates qty against pending, groups by supplier.
    /// </summary>
    [Authorize(MyERPPermissions.PurchaseOrders.Create)]
    public async Task<SupplierSelectionResultDto> CreatePurchaseOrdersFromMaterialRequestAsync(
        CreatePurchaseOrdersFromMrDto input)
    {
        var mr = await _materialRequestRepository.GetAsync(input.MaterialRequestId);

        if (mr.Status != Core.DocumentStatus.Submitted)
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustBeSubmittedForConversion);

        if (mr.RequestType != MaterialRequestType.Purchase && mr.RequestType != MaterialRequestType.Subcontracting)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("reason", "Only Purchase and Subcontracting Material Requests can be converted to PO");

        if (!input.Items.Any())
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustHaveItems);

        // Per PR #57676: reject duplicate MR items in same selection
        var duplicateItemIds = input.Items
            .GroupBy(i => i.MaterialRequestItemId)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToList();
        if (duplicateItemIds.Any())
            throw new BusinessException(MyERPDomainErrorCodes.DuplicateMaterialRequestItemSelection)
                .WithData("reason", "Same Material Request item cannot be selected twice");

        // Validate each item's qty against pending
        foreach (var selItem in input.Items)
        {
            var mrItem = mr.Items.FirstOrDefault(i => i.Id == selItem.MaterialRequestItemId);
            if (mrItem == null)
                throw new BusinessException(MyERPDomainErrorCodes.MaterialRequestItemNotFound)
                    .WithData("reason", $"Material Request item not found");

            var pendingQty = MyERP.Purchasing.DomainServices.MaterialRequestManager.GetPendingQty(mrItem);
            if (selItem.Quantity > pendingQty)
                throw new BusinessException(MyERPDomainErrorCodes.QtyExceedsPendingMaterialRequest)
                    .WithData("reason", $"Requested qty ({selItem.Quantity}) exceeds pending qty ({pendingQty})");
        }

        // Group items by supplier → one PO per supplier
        var groupedBySupplier = input.Items.GroupBy(i => i.SupplierId);
        var result = new SupplierSelectionResultDto();
        var today = MalaysiaTime.Today;
        var expectedDate = mr.RequiredByDate.HasValue && mr.RequiredByDate.Value.Date >= today
            ? mr.RequiredByDate.Value
            : today;

        foreach (var group in groupedBySupplier)
        {
            var supplierId = group.Key;
            var orderNumber = await _numberGenerator.GenerateAsync("PurchaseOrder", mr.CompanyId);

            var po = new PurchaseOrder(
                GuidGenerator.Create(), mr.CompanyId, supplierId, orderNumber,
                today, mr.TenantId)
            {
                ExpectedDeliveryDate = expectedDate,
                ProjectId = mr.ProjectId,
                IsSubcontracted = mr.RequestType == MaterialRequestType.Subcontracting
            };

            var itemPriceRepo = LazyServiceProvider?.LazyGetService<IRepository<Inventory.Entities.ItemPrice, Guid>>();
            IQueryable<Inventory.Entities.ItemPrice>? itemPriceQuery = itemPriceRepo != null
                ? await itemPriceRepo.GetQueryableAsync()
                : null;

            foreach (var selItem in group)
            {
                var mrItem = mr.Items.First(i => i.Id == selItem.MaterialRequestItemId);
                var item = await _itemRepository.FindAsync(mrItem.ItemId);

                // Per ERPNext PR #63911: unpriced Material Request rows fetch the PO supplier's price
                decimal? supplierPrice = null;
                if (itemPriceQuery != null)
                {
                    var matchingSupplierPrice = itemPriceQuery
                        .Where(p => p.ItemId == mrItem.ItemId && p.SupplierId == supplierId && p.PriceListRate > 0m)
                        .ToList()
                        .Where(p => p.IsValidOnDate(today) && p.MinQty <= selItem.Quantity)
                        .OrderByDescending(p => p.MinQty)
                        .ThenByDescending(p => p.ValidFrom ?? DateTime.MinValue)
                        .FirstOrDefault();
                    supplierPrice = matchingSupplierPrice?.PriceListRate;
                }

                var rate = MyERP.Purchasing.DomainServices.MaterialRequestManager.ResolveMappedPoItemRate(
                    mrRowRate: null,
                    mrRowPriceListRate: null,
                    supplierItemPriceRate: supplierPrice,
                    fallbackStandardBuyingPrice: item?.StandardBuyingPrice ?? 0m);

                po.AddItem(mrItem.ItemId, mrItem.ItemName, selItem.Quantity, rate, 0m, mrItem.Uom);

                var poItem = po.Items.Last();
                poItem.MaterialRequestItemId = mrItem.Id;
                poItem.WarehouseId = mrItem.WarehouseId ?? mr.TargetWarehouseId;
                poItem.ProjectId = mrItem.ProjectId ?? mr.ProjectId;
                poItem.ConversionFactor = mrItem.ConversionFactor > 0 ? mrItem.ConversionFactor : 1m;
                poItem.StockUom = item?.Uom ?? mrItem.Uom;
                poItem.ExpectedDeliveryDate = expectedDate;
            }

            await _purchaseOrderRepository.InsertAsync(po, autoSave: true);

            // Resolve supplier name for result
            var supplier = await _supplierRepository.FindAsync(supplierId);

            result.PurchaseOrders.Add(new CreatedPurchaseOrderInfo
            {
                PurchaseOrderId = po.Id,
                OrderNumber = po.OrderNumber,
                SupplierName = supplier?.Name,
                ItemCount = po.Items.Count,
                TotalAmount = po.GrandTotal
            });
            result.TotalItemsOrdered += po.Items.Count;
        }

        await _activityLog.LogConvertedAsync("MaterialRequest", mr.Id, mr.CompanyId,
            "PurchaseOrder", result.PurchaseOrders.First().PurchaseOrderId, mr.RequestNumber, mr.TenantId);

        return result;
    }

    /// <summary>
    /// Creates Supplier Quotations from a submitted RFQ — one SQ per RFQ supplier.
    /// Per ERPNext: RFQ detail has "Make Supplier Quotation" per supplier.
    /// </summary>
    [Authorize(MyERPPermissions.PurchaseOrders.Create)]
    public async Task<SupplierQuotationDto> ConvertRfqToSupplierQuotationAsync(
        Guid rfqId, Guid supplierId)
    {
        var rfq = await _rfqRepository.GetAsync(rfqId);

        if (rfq.Status != Core.DocumentStatus.Submitted)
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustBeSubmittedForConversion);

        // Validate that the supplier is on the RFQ
        var rfqSupplier = rfq.Suppliers.FirstOrDefault(s => s.SupplierId == supplierId);
        if (rfqSupplier == null)
            throw new BusinessException("MyERP:04016")
                .WithData("reason", "Supplier is not listed on this RFQ");

        // Check if SQ already exists for this RFQ + supplier
        var existingQuery = await _sqRepository.GetQueryableAsync();
        var alreadyExists = existingQuery.Any(sq =>
            sq.RequestForQuotationId == rfqId &&
            sq.SupplierId == supplierId &&
            sq.Status != Core.DocumentStatus.Cancelled);
        if (alreadyExists)
            throw new BusinessException(MyERPDomainErrorCodes.DocumentAlreadyConverted)
                .WithData("reason", "Supplier Quotation already exists for this supplier on this RFQ");

        var sqNumber = await _numberGenerator.GenerateAsync("SupplierQuotation", rfq.CompanyId);

        var sq = new SupplierQuotation(
            GuidGenerator.Create(),
            rfq.CompanyId,
            supplierId,
            MalaysiaTime.Today,
            rfq.TenantId);

        sq.QuotationNumber = sqNumber;
        sq.RequestForQuotationId = rfq.Id;
        sq.Currency = rfq.CurrencyCode;

        var allowZeroQty = await SettingProvider.IsTrueAsync(MyERP.Settings.MyERPSettings.Buying.AllowZeroQtyInSupplierQuotation);
        foreach (var rfqItem in rfq.Items)
        {
            if (rfqItem.Qty <= 0 && !allowZeroQty)
                continue;

            // Rate starts at 0 — supplier fills in their quoted rate
            sq.AddItem(rfqItem.ItemId, rfqItem.Qty, 0m, rfqItem.Description,
                rfqItem.Uom);
            sq.Items[^1].MaterialRequestItemId = rfqItem.MaterialRequestItemId;
        }

        await _sqRepository.InsertAsync(sq, autoSave: true);

        // Mark RFQ supplier as quote received (will be updated when SQ is submitted)
        rfqSupplier.EmailSent = true;
        await _rfqRepository.UpdateAsync(rfq, autoSave: true);

        await _activityLog.LogConvertedAsync("RequestForQuotation", rfq.Id, rfq.CompanyId,
            "SupplierQuotation", sq.Id, rfq.RfqNumber, rfq.TenantId);

        return ObjectMapper.Map<SupplierQuotation, SupplierQuotationDto>(sq);
    }

    /// <summary>
    /// Converts a Supplier Quotation to a Purchase Order.
    /// Per ERPNext PR #58572: copies items with remaining pending order qty to a new PO.
    /// SQ must be Submitted or Partially Ordered. Creates Draft PO for review before submission.
    /// This completes the procurement cycle: MR → RFQ → SQ → PO → PR → PI.
    /// </summary>
    [Authorize(MyERPPermissions.PurchaseOrders.Create)]
    public async Task<PurchaseOrderDto> ConvertSupplierQuotationToPurchaseOrderAsync(Guid supplierQuotationId)
    {
        var sq = await _sqRepository.GetAsync(supplierQuotationId);

        if (sq.Status != Core.DocumentStatus.Submitted && sq.Status != Core.DocumentStatus.ToDeliverAndBill)
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustBeSubmittedForConversion);

        if (!sq.Items.Any())
            throw new BusinessException(MyERPDomainErrorCodes.SupplierQuotationHasNoItems)
                .WithData("reason", "Supplier Quotation has no items to convert");

        // Compute unrounded ordered stock qty from submitted Purchase Orders per SQ item (ERPNext commits 393217f004 & c4c278ceb9)
        var sqItemIds = sq.Items.Select(i => i.Id).ToList();
        var orderedStockBySqItem = new Dictionary<Guid, decimal>();
        var poQuery = await _purchaseOrderRepository.GetQueryableAsync();
        if (poQuery != null && sqItemIds.Count > 0)
        {
            var submittedPoItems = poQuery
                .Where(po => po.Status != Core.DocumentStatus.Draft && po.Status != Core.DocumentStatus.Cancelled)
                .SelectMany(po => po.Items)
                .Where(pi => pi.SupplierQuotationItemId.HasValue && sqItemIds.Contains(pi.SupplierQuotationItemId.Value))
                .Select(pi => new
                {
                    SqItemId = pi.SupplierQuotationItemId!.Value,
                    pi.Quantity,
                    pi.ConversionFactor
                })
                .ToList();

            foreach (var group in submittedPoItems.GroupBy(x => x.SqItemId))
            {
                orderedStockBySqItem[group.Key] = group.Sum(x => x.Quantity * (x.ConversionFactor > 0 ? x.ConversionFactor : 1m));
            }
        }

        // Choose rows to order from the qty left in their own UOM (ERPNext commit c4c278ceb9)
        var pendingItems = sq.Items
            .Select(i =>
            {
                var orderedStock = orderedStockBySqItem.TryGetValue(i.Id, out var fromPo)
                    ? Math.Max(fromPo, i.OrderedQty)
                    : i.OrderedQty;
                var qtyToOrder = i.GetQtyToOrder(orderedStock);
                return (Item: i, QtyToOrder: qtyToOrder, OrderedStock: orderedStock);
            })
            .Where(x => x.QtyToOrder > 0m || (x.Item.Qty == 0m && x.OrderedStock == 0m))
            .ToList();

        if (!pendingItems.Any())
        {
            throw new BusinessException(MyERPDomainErrorCodes.DocumentAlreadyConverted)
                .WithData("documentType", "SupplierQuotation")
                .WithData("documentNumber", sq.QuotationNumber ?? "")
                .WithData("reason", "All items in this Supplier Quotation have already been fully ordered.");
        }

        var orderNumber = await _numberGenerator.GenerateAsync("PurchaseOrder", sq.CompanyId);

        var po = new PurchaseOrder(
            GuidGenerator.Create(),
            sq.CompanyId,
            sq.SupplierId,
            orderNumber,
            MalaysiaTime.Today,
            sq.TenantId);

        po.SupplierQuotationId = supplierQuotationId;
        po.CurrencyCode = sq.Currency;
        po.ExchangeRate = sq.ExchangeRate;
        po.Notes = sq.Notes;

        foreach (var (sqItem, convertQty, _) in pendingItems)
        {
            po.AddItem(sqItem.ItemId, sqItem.ItemName ?? "", convertQty > 0 ? convertQty : sqItem.Qty, sqItem.Rate, 0m, sqItem.Uom ?? "Unit");
            var lastPoItem = po.Items.Last();
            lastPoItem.SupplierQuotationItemId = sqItem.Id;
            lastPoItem.MaterialRequestItemId = sqItem.MaterialRequestItemId;
            lastPoItem.StockUom = sqItem.StockUom;
            lastPoItem.ConversionFactor = sqItem.ConversionFactor;
        }

        await _purchaseOrderRepository.InsertAsync(po, autoSave: true);

        await _activityLog.LogConvertedAsync("SupplierQuotation", sq.Id, sq.CompanyId,
            "PurchaseOrder", po.Id, sq.QuotationNumber, sq.TenantId);

        return ObjectMapper.Map<PurchaseOrder, PurchaseOrderDto>(po);
    }

    /// <summary>
    /// Converts a submitted Material Request into a Request for Quotation.
    /// Per ERPNext PR #58534 (commit c93815b4ae): filters out fully ordered and received items.
    /// Qty is set to remaining stock qty divided by conversion factor.
    /// </summary>
    [Authorize(MyERPPermissions.PurchaseOrders.Create)]
    public async Task<RfqDto> ConvertMaterialRequestToRfqAsync(Guid materialRequestId)
    {
        var mr = await _materialRequestRepository.GetAsync(materialRequestId);

        if (mr.Status == Core.DocumentStatus.Draft || mr.Status == Core.DocumentStatus.Cancelled)
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustBeSubmittedForConversion);

        if (mr.RequestType != MaterialRequestType.Purchase && mr.RequestType != MaterialRequestType.Subcontracting)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("reason", "Only Purchase and Subcontracting Material Requests can be converted to Request for Quotation");
        }

        if (!mr.Items.Any())
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustHaveItems);

        // Account for draft RFQs in the system to prevent double conversion (per ERPNext PR #58617 / commit d8432d92c8)
        var rfqQuery = await _rfqRepository.GetQueryableAsync();
        var draftRfqItems = rfqQuery
            .Where(r => r.CompanyId == mr.CompanyId && r.Status == Core.DocumentStatus.Draft)
            .SelectMany(r => r.Items)
            .Where(i => i.MaterialRequestItemId.HasValue)
            .GroupBy(i => i.MaterialRequestItemId!.Value)
            .Select(g => new { MrItemId = g.Key, Qty = g.Sum(i => i.Qty) })
            .ToList();
        var draftRfqQtyMap = draftRfqItems.ToDictionary(x => x.MrItemId, x => x.Qty);

        // Per ERPNext commit c93815b4ae: filter out items where ordered_qty or received_qty covers MR qty (both in MR UOM)
        var pendingItems = mr.Items
            .Where(i => Math.Max(i.OrderedQuantity, i.ReceivedQuantity) < i.Quantity)
            .ToList();

        if (!pendingItems.Any())
        {
            throw new BusinessException(MyERPDomainErrorCodes.DocumentAlreadyConverted)
                .WithData("documentType", "MaterialRequest")
                .WithData("documentNumber", mr.RequestNumber)
                .WithData("reason", "All items in this Material Request have already been fully ordered or received.");
        }

        var rfqNumber = await _numberGenerator.GenerateAsync("RFQ", mr.CompanyId);

        var rfq = new RequestForQuotation(
            GuidGenerator.Create(),
            mr.CompanyId,
            rfqNumber,
            MalaysiaTime.Today,
            mr.TenantId);

        foreach (var mrItem in pendingItems)
        {
            var remainingQty = MyERP.Purchasing.DomainServices.MaterialRequestManager.GetPendingQty(mrItem);

            var draftQty = draftRfqQtyMap.GetValueOrDefault(mrItem.Id, 0m);
            var finalQty = remainingQty - draftQty;

            if (finalQty <= 0) continue;

            rfq.AddItem(
                mrItem.ItemId,
                mrItem.ItemName,
                finalQty,
                mrItem.Uom,
                mrItem.WarehouseId,
                mrItem.Id);
        }

        if (!rfq.Items.Any())
        {
            throw new BusinessException(MyERPDomainErrorCodes.DocumentAlreadyConverted)
                .WithData("documentType", "MaterialRequest")
                .WithData("documentNumber", mr.RequestNumber)
                .WithData("reason", "All items in this Material Request have already been converted or have pending draft RFQs.");
        }

        // Pre-populate default suppliers with fallback chain (ItemDefault -> Item.Suppliers -> ItemGroup)
        var candidateItemIds = rfq.Items.Select(i => i.ItemId).Distinct().ToList();
        var itemDefaultsService = LazyServiceProvider.LazyGetRequiredService<MyERP.Inventory.DomainServices.ItemDefaultsResolutionService>();
        var defaultSuppliers = new HashSet<Guid>();
        foreach (var itemId in candidateItemIds)
        {
            var resolvedSupplier = await itemDefaultsService.ResolveDefaultSupplierAsync(itemId, mr.CompanyId);
            if (resolvedSupplier.HasValue && resolvedSupplier.Value != Guid.Empty)
            {
                defaultSuppliers.Add(resolvedSupplier.Value);
            }
        }

        foreach (var supplierId in defaultSuppliers)
        {
            var supplier = await _supplierRepository.FindAsync(supplierId);
            if (supplier != null && supplier.IsActive && !supplier.IsOnHold && !supplier.PreventRfqs)
            {
                rfq.AddSupplier(supplier.Id, supplier.Name, supplier.Email);
            }
        }

        await _rfqRepository.InsertAsync(rfq, autoSave: true);

        await _activityLog.LogConvertedAsync("MaterialRequest", mr.Id, mr.CompanyId,
            "RequestForQuotation", rfq.Id, mr.RequestNumber, mr.TenantId);

        return ObjectMapper.Map<RequestForQuotation, RfqDto>(rfq);
    }

    /// <summary>
    /// Resolves exchange rate when mapping from a Purchase Order to Purchase Receipt or Purchase Invoice.
    /// Per ERPNext PR #60180: If BuyingSettings.UseTransactionDateExchangeRate is enabled, fetch the exchange rate
    /// as of the target document's posting/transaction date rather than inheriting the PO's exchange rate.
    /// </summary>
    private async Task<(decimal ExchangeRate, bool UseTransactionDateRate)> ResolveExchangeRateForMappingFromOrderAsync(
        Guid companyId,
        string currencyCode,
        decimal orderExchangeRate,
        DateTime postingDate)
    {
        var fallbackRate = orderExchangeRate > 0 ? orderExchangeRate : 1m;
        var settingProvider = LazyServiceProvider.LazyGetService<ISettingProvider>() ?? SettingProvider;
        var rawUseTxRate = settingProvider != null
            ? await settingProvider.GetOrNullAsync(MyERPSettings.Buying.UseTransactionDateExchangeRate)
            : null;
        var useTxRate = string.Equals(rawUseTxRate, "true", StringComparison.OrdinalIgnoreCase);

        if (!useTxRate)
        {
            return (fallbackRate, false);
        }

        var companyRepo = LazyServiceProvider.LazyGetService<IRepository<Company, Guid>>();
        var company = companyRepo != null ? await companyRepo.FindAsync(companyId) : null;
        var companyCurrency = company?.CurrencyCode ?? "MYR";

        if (string.Equals(currencyCode, companyCurrency, StringComparison.OrdinalIgnoreCase))
        {
            return (1m, true);
        }

        var exchangeService = LazyServiceProvider.LazyGetService<Accounting.DomainServices.CurrencyExchangeService>();
        if (exchangeService != null)
        {
            var rate = await exchangeService.GetExchangeRateAsync(currencyCode, companyCurrency, postingDate);
            return (rate > 0 ? rate : fallbackRate, true);
        }

        return (fallbackRate, true);
    }

    [Authorize(MyERPPermissions.PurchaseReceipts.Create)]
    public async Task<PurchaseReceiptDto> MakePurchaseReceiptReturnAsync(Guid purchaseReceiptId, bool returnAgainstRejectedQty = false)
    {
        var original = await _purchaseReceiptRepository.GetAsync(purchaseReceiptId, includeDetails: true);

        if (original.Status != Core.DocumentStatus.Submitted)
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustBeSubmittedForConversion);

        if (original.IsReturn)
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Cannot create a return against a return document.");

        var prQuery = await _purchaseReceiptRepository.GetQueryableAsync();
        var priorReturns = prQuery
            .Where(pr => pr.ReturnAgainstId == original.Id
                      && pr.Id != original.Id
                      && pr.Status != Core.DocumentStatus.Draft
                      && pr.Status != Core.DocumentStatus.Cancelled)
            .SelectMany(pr => pr.Items)
            .ToList();

        var priorReturnedAccepted = priorReturns
            .Where(i => !i.ReturnQtyFromRejectedWarehouse)
            .GroupBy(i => i.ItemId)
            .ToDictionary(g => g.Key, g => g.Sum(i => Math.Abs(i.Quantity * (i.ConversionFactor > 0 ? i.ConversionFactor : 1m))));

        var priorReturnedRejected = priorReturns
            .GroupBy(i => i.ItemId)
            .ToDictionary(g => g.Key, g => g.Sum(i => (Math.Abs(i.RejectedQty) + (i.ReturnQtyFromRejectedWarehouse ? Math.Abs(i.Quantity) : 0m)) * (i.ConversionFactor > 0 ? i.ConversionFactor : 1m)));

        var returnNumber = await _numberGenerator.GenerateAsync("PurchaseReceipt", original.CompanyId);

        var returnPr = new PurchaseReceipt(
            GuidGenerator.Create(),
            original.CompanyId,
            original.SupplierId,
            original.WarehouseId,
            returnNumber,
            MalaysiaTime.Today >= original.PostingDate ? MalaysiaTime.Today : original.PostingDate,
            original.TenantId);

        returnPr.PurchaseOrderId = original.PurchaseOrderId;
        returnPr.BranchId = original.BranchId;
        returnPr.IsReturn = true;
        returnPr.ReturnAgainstId = original.Id;
        returnPr.IsSubcontracted = original.IsSubcontracted;
        returnPr.CurrencyCode = original.CurrencyCode;
        returnPr.ExchangeRate = original.ExchangeRate;
        returnPr.UseTransactionDateExchangeRate = original.UseTransactionDateExchangeRate;
        returnPr.Notes = $"Return against Purchase Receipt {original.ReceiptNumber}";

        var remainingPriorAccepted = new Dictionary<Guid, decimal>(priorReturnedAccepted);
        var remainingPriorRejected = new Dictionary<Guid, decimal>(priorReturnedRejected);
        var returnableCount = 0;
        foreach (var origItem in original.Items)
        {
            var factor = origItem.ConversionFactor > 0 ? origItem.ConversionFactor : 1m;

            if (returnAgainstRejectedQty)
            {
                var origRejectedStock = origItem.RejectedQty * factor;
                var availRej = remainingPriorRejected.GetValueOrDefault(origItem.ItemId, 0m);
                var consumedRej = Math.Min(origRejectedStock, availRej);
                remainingPriorRejected[origItem.ItemId] = Math.Max(0m, availRej - consumedRej);
                var remainingRejected = Math.Max(0m, (origRejectedStock - consumedRej) / factor);

                if (remainingRejected > 0.0000001m)
                {
                    returnableCount++;
                    returnPr.AddItem(
                        origItem.ItemId,
                        origItem.Description,
                        -1m * remainingRejected,
                        origItem.UnitPrice,
                        0m,
                        origItem.Uom,
                        origItem.PurchaseOrderItemId,
                        origItem.RejectedWarehouseId ?? original.WarehouseId,
                        rejectedQty: 0m,
                        rejectedWarehouseId: null,
                        receivedQty: -1m * remainingRejected,
                        fromWarehouseId: origItem.FromWarehouseId,
                        materialRequestItemId: origItem.MaterialRequestItemId,
                        returnQtyFromRejectedWarehouse: true,
                        purchaseReceiptItemId: origItem.Id);
                    var retItem = returnPr.Items[^1];
                    retItem.StockUom = origItem.StockUom;
                    retItem.ConversionFactor = factor;
                }
            }
            else
            {
                var origAcceptedStock = origItem.Quantity * factor;
                var availAcc = remainingPriorAccepted.GetValueOrDefault(origItem.ItemId, 0m);
                var consumedAcc = Math.Min(origAcceptedStock, availAcc);
                remainingPriorAccepted[origItem.ItemId] = Math.Max(0m, availAcc - consumedAcc);
                var remainingAccepted = Math.Max(0m, (origAcceptedStock - consumedAcc) / factor);

                var origRejectedStock = origItem.RejectedQty * factor;
                var availRej = remainingPriorRejected.GetValueOrDefault(origItem.ItemId, 0m);
                var consumedRej = Math.Min(origRejectedStock, availRej);
                remainingPriorRejected[origItem.ItemId] = Math.Max(0m, availRej - consumedRej);
                var remainingRejected = Math.Max(0m, (origRejectedStock - consumedRej) / factor);

                if (remainingAccepted > 0.0000001m || remainingRejected > 0.0000001m)
                {
                    returnableCount++;
                    var scaledTax = origItem.TaxAmount > 0 && origItem.Quantity > 0
                        ? -1m * Math.Round(origItem.TaxAmount * (remainingAccepted / origItem.Quantity), 2, MidpointRounding.AwayFromZero)
                        : 0m;
                    returnPr.AddItem(
                        origItem.ItemId,
                        origItem.Description,
                        remainingAccepted > 0 ? -1m * remainingAccepted : 0m,
                        origItem.UnitPrice,
                        scaledTax,
                        origItem.Uom,
                        origItem.PurchaseOrderItemId,
                        origItem.WarehouseId,
                        rejectedQty: remainingRejected > 0 ? -1m * remainingRejected : 0m,
                        rejectedWarehouseId: origItem.RejectedWarehouseId,
                        receivedQty: -1m * (remainingAccepted + remainingRejected),
                        fromWarehouseId: origItem.FromWarehouseId,
                        materialRequestItemId: origItem.MaterialRequestItemId,
                        returnQtyFromRejectedWarehouse: false,
                        purchaseReceiptItemId: origItem.Id);
                    var retItem = returnPr.Items[^1];
                    retItem.StockUom = origItem.StockUom;
                    retItem.ConversionFactor = factor;
                }
            }
        }

        if (returnableCount == 0)
        {
            // Per ERPNext PR #67404 (commit ef84f3c6bd): surface rejected-qty specific message when returning rejected stock.
            var detail = returnAgainstRejectedQty
                ? $"All rejected qty of Purchase Receipt {original.ReceiptNumber} is already returned."
                : $"All items in Purchase Receipt {original.ReceiptNumber} have already been returned.";
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", detail);
        }

        await _purchaseReceiptRepository.InsertAsync(returnPr, autoSave: true);

        await _activityLog.LogConvertedAsync("PurchaseReceipt", original.Id, original.CompanyId,
            "PurchaseReceipt", returnPr.Id, original.ReceiptNumber, original.TenantId);

        var dto = ObjectMapper.Map<PurchaseReceipt, PurchaseReceiptDto>(returnPr);
        var supplier = await _supplierRepository.FindAsync(returnPr.SupplierId);
        dto.SupplierName = supplier?.Name;
        return dto;
    }

    [Authorize(MyERPPermissions.PurchaseInvoices.Create)]
    public async Task<PurchaseInvoiceDto> MakePurchaseInvoiceReturnAsync(Guid purchaseInvoiceId)
    {
        var original = await _purchaseInvoiceRepository.GetAsync(purchaseInvoiceId, includeDetails: true);

        if (original.Status != Core.DocumentStatus.Submitted && original.Status != Core.DocumentStatus.Posted)
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustBeSubmittedForConversion);

        if (original.IsReturn)
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Cannot create a return against a return document.");

        var piQuery = await _purchaseInvoiceRepository.GetQueryableAsync();
        var priorReturns = piQuery
            .Where(pi => pi.ReturnAgainstId == original.Id
                      && pi.Id != original.Id
                      && pi.Status != Core.DocumentStatus.Draft
                      && pi.Status != Core.DocumentStatus.Cancelled)
            .SelectMany(pi => pi.Items)
            .ToList();

        var priorReturnedByItem = priorReturns
            .GroupBy(i => i.ItemId)
            .ToDictionary(g => g.Key, g => g.Sum(i => Math.Abs(i.Quantity * (i.ConversionFactor > 0 ? i.ConversionFactor : 1m))));

        var returnNumber = await _numberGenerator.GenerateAsync("PurchaseInvoice", original.CompanyId);

        var debitNote = new PurchaseInvoice(
            GuidGenerator.Create(),
            original.CompanyId,
            original.SupplierId,
            returnNumber,
            MalaysiaTime.Today >= original.IssueDate ? MalaysiaTime.Today : original.IssueDate,
            original.TenantId);

        debitNote.IsReturn = true;
        debitNote.ReturnAgainstId = original.Id;
        debitNote.BranchId = original.BranchId;
        debitNote.BillingAddressId = original.BillingAddressId;
        debitNote.TermsAndConditionsId = original.TermsAndConditionsId;
        debitNote.IsSubcontracted = original.IsSubcontracted;
        debitNote.CurrencyCode = original.CurrencyCode;
        debitNote.ExchangeRate = original.ExchangeRate;
        debitNote.CreditToAccountId = original.CreditToAccountId;
        debitNote.CostCenterId = original.CostCenterId;
        debitNote.ProjectId = original.ProjectId;
        debitNote.PriceListId = original.PriceListId;
        debitNote.UpdateStock = original.UpdateStock;
        debitNote.WarehouseId = original.WarehouseId;
        debitNote.RejectedWarehouseId = original.RejectedWarehouseId;
        debitNote.AdditionalDiscountPercentage = original.AdditionalDiscountPercentage;
        debitNote.Terms = original.Terms;
        debitNote.SupplierTin = original.SupplierTin;
        debitNote.BuyerTin = original.BuyerTin;
        debitNote.IsSubmitToLhdn = original.IsSubmitToLhdn;
        debitNote.EInvoiceDocType = Sales.EInvoiceDocumentType.SelfBilledCreditNote;
        debitNote.Notes = $"Debit Note against Purchase Invoice {original.InvoiceNumber}";
        debitNote.TotalAdvance = 0; // Per ERPNext PR #59612
        debitNote.AmountPaid = 0m;

        var remainingPriorByItem = new Dictionary<Guid, decimal>(priorReturnedByItem);
        var returnableCount = 0;
        foreach (var origItem in original.Items)
        {
            var factor = origItem.ConversionFactor > 0 ? origItem.ConversionFactor : 1m;
            var origStock = origItem.Quantity * factor;
            var availablePrior = remainingPriorByItem.GetValueOrDefault(origItem.ItemId, 0m);
            var consumedPrior = Math.Min(origStock, availablePrior);
            remainingPriorByItem[origItem.ItemId] = Math.Max(0m, availablePrior - consumedPrior);
            var remaining = Math.Max(0m, (origStock - consumedPrior) / factor);

            if (remaining > 0.0000001m)
            {
                returnableCount++;
                var scaledTax = origItem.TaxAmount > 0 && origItem.Quantity > 0
                    ? -1m * Math.Round(origItem.TaxAmount * (remaining / origItem.Quantity), 2, MidpointRounding.AwayFromZero)
                    : 0m;
                debitNote.AddItem(
                    origItem.ItemId,
                    origItem.Description,
                    -1m * remaining,
                    origItem.UnitPrice,
                    scaledTax,
                    origItem.Uom,
                    origItem.WarehouseId,
                    materialRequestItemId: origItem.MaterialRequestItemId);
                var retItem = debitNote.Items[^1];
                retItem.StockUom = origItem.StockUom;
                retItem.ConversionFactor = factor;
                retItem.PurchaseOrderItemId = origItem.PurchaseOrderItemId;
                retItem.PurchaseReceiptItemId = origItem.PurchaseReceiptItemId;
                retItem.PurchaseInvoiceItemId = origItem.Id;
                retItem.SalesInvoiceItemId = origItem.SalesInvoiceItemId;
                retItem.TaxCategoryId = origItem.TaxCategoryId;
                retItem.ClassificationCode = origItem.ClassificationCode;

                if (origItem.EnableDeferredExpense)
                {
                    retItem.EnableDeferredExpense = true;
                    retItem.DeferredExpenseAccountId = origItem.DeferredExpenseAccountId;
                    retItem.ServiceStartDate = origItem.ServiceStartDate;
                    retItem.ServiceEndDate = origItem.ServiceEndDate;
                    retItem.ServiceStopDate = origItem.ServiceStopDate;
                }
            }
        }

        if (returnableCount == 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"All items in Purchase Invoice {original.InvoiceNumber} have already been returned.");
        }

        if (original.DiscountAmount > 0)
        {
            var origGross = original.Items.Sum(i => Math.Abs(i.Quantity) * i.UnitPrice);
            var returnGross = debitNote.Items.Sum(i => Math.Abs(i.Quantity) * i.UnitPrice);
            var ratio = origGross > 0m ? Math.Min(1m, returnGross / origGross) : 1m;
            debitNote.DiscountAmount = -1m * Math.Round(original.DiscountAmount * ratio, 2, MidpointRounding.AwayFromZero);
        }

        await _purchaseInvoiceRepository.InsertAsync(debitNote, autoSave: true);

        await _activityLog.LogConvertedAsync("PurchaseInvoice", original.Id, original.CompanyId,
            "PurchaseInvoice", debitNote.Id, original.InvoiceNumber, original.TenantId);

        var dto = ObjectMapper.Map<PurchaseInvoice, PurchaseInvoiceDto>(debitNote);
        var supplier = await _supplierRepository.FindAsync(debitNote.SupplierId);
        dto.SupplierName = supplier?.Name;
        return dto;
    }
}
