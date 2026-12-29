using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Purchasing.DomainServices;

/// <summary>
/// Keeps a purchase invoice's received quantity in step with the receipts made from it.
/// Mirrors the "Purchase Receipt Item → Purchase Invoice Item" status updater in ERPNext
/// stock/doctype/purchase_receipt/purchase_receipt.py: the quantity is recomputed as the sum over
/// submitted receipts, so submitting and cancelling always land on the same figure.
/// A return receipt links to the receipt row only and leaves the invoice's received quantity as it was;
/// the Billed Items To Be Received report nets it off.
/// </summary>
public class PurchaseInvoiceReceiptManager : DomainService
{
    private const int QtyPrecision = 4;

    private readonly IRepository<PurchaseInvoice, Guid> _invoiceRepository;
    private readonly IRepository<PurchaseReceipt, Guid> _receiptRepository;
    private readonly IRepository<Item, Guid> _itemRepository;

    public PurchaseInvoiceReceiptManager(
        IRepository<PurchaseInvoice, Guid> invoiceRepository,
        IRepository<PurchaseReceipt, Guid> receiptRepository,
        IRepository<Item, Guid> itemRepository)
    {
        _invoiceRepository = invoiceRepository;
        _receiptRepository = receiptRepository;
        _itemRepository = itemRepository;
    }

    public static bool HasInvoiceLinks(PurchaseReceipt receipt)
        => receipt.Items.Any(i => i.PurchaseInvoiceItemId.HasValue);

    /// <summary>
    /// Every linked invoice row must exist, be open for receipt, and belong to the receipt's company,
    /// supplier and item.
    /// </summary>
    public async Task ValidateInvoiceLinksAsync(PurchaseReceipt receipt)
    {
        if (!HasInvoiceLinks(receipt)) return;

        var invoices = await GetLinkedInvoicesAsync(receipt);
        foreach (var row in receipt.Items.Where(i => i.PurchaseInvoiceItemId.HasValue))
        {
            var invoice = invoices.FirstOrDefault(pi => pi.Items.Any(i => i.Id == row.PurchaseInvoiceItemId!.Value))
                ?? throw Invalid($"The purchase invoice row that item '{row.Description}' receives does not exist.");
            var invoiceRow = invoice.Items.First(i => i.Id == row.PurchaseInvoiceItemId!.Value);

            if (invoice.CompanyId != receipt.CompanyId)
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("purchaseInvoiceCompany", invoice.CompanyId)
                    .WithData("receiptCompany", receipt.CompanyId);
            if (invoice.SupplierId != receipt.SupplierId)
                throw Invalid($"Purchase Invoice {invoice.InvoiceNumber} belongs to another supplier.");
            if (invoice.Status is DocumentStatus.Draft or DocumentStatus.Cancelled)
                throw Invalid($"Purchase Invoice {invoice.InvoiceNumber} must be submitted before its goods can be received.");
            if (invoice.IsReturn || invoice.IsDebitNote)
                throw Invalid($"Goods cannot be received against debit note {invoice.InvoiceNumber}.");
            if (invoiceRow.ItemId != row.ItemId)
                throw Invalid($"Item '{row.Description}' does not match the row of Purchase Invoice {invoice.InvoiceNumber} it receives.");
            if (invoice.UpdateStock || invoiceRow.PurchaseReceiptItemId.HasValue)
                throw Invalid($"Item '{row.Description}' on Purchase Invoice {invoice.InvoiceNumber} is already in stock.");
        }
    }

    /// <summary>
    /// Refuses a receipt that takes an invoice row past its invoiced quantity plus the company's allowance.
    /// ERPNext applies the limit to stock items only.
    /// </summary>
    public async Task ValidateNotOverReceivedAsync(PurchaseReceipt receipt, decimal allowancePercent)
    {
        if (!HasInvoiceLinks(receipt)) return;

        var invoices = await GetLinkedInvoicesAsync(receipt);
        var receivedElsewhere = await GetReceivedStockQtyElsewhereAsync(receipt);
        var itemIds = receipt.Items.Select(i => i.ItemId).Distinct().ToList();
        var stockItems = (await _itemRepository.GetListAsync(i => itemIds.Contains(i.Id) && i.MaintainStock))
            .ToDictionary(i => i.Id);

        foreach (var invoiceRow in LinkedRows(invoices, receipt))
        {
            if (!stockItems.TryGetValue(invoiceRow.ItemId, out var item)) continue;

            var already = ToRowUom(receivedElsewhere.GetValueOrDefault(invoiceRow.Id), invoiceRow);
            var attempted = ToRowUom(GetOwnStockQty(receipt, invoiceRow.Id), invoiceRow);
            var allowed = Math.Round(invoiceRow.Quantity * (1m + allowancePercent / 100m), QtyPrecision, MidpointRounding.AwayFromZero);
            if (already + attempted > allowed)
            {
                throw new BusinessException(MyERPDomainErrorCodes.OverReceiptAgainstInvoice)
                    .WithData("itemName", item.ItemName)
                    .WithData("invoicedQty", invoiceRow.Quantity.ToString("0.####"))
                    .WithData("receivedQty", already.ToString("0.####"))
                    .WithData("attemptedQty", attempted.ToString("0.####"));
            }
        }
    }

    /// <summary>
    /// Call once the receipt has its new status, on submit and on cancel. The invoice's concurrency stamp
    /// makes two receipts posted at the same moment fail rather than overwrite each other's quantity.
    /// </summary>
    public async Task UpdateInvoiceReceivedQtyAsync(PurchaseReceipt receipt)
    {
        if (!HasInvoiceLinks(receipt)) return;

        // Invoices first: a receipt committed after this read bumps the stamp and is caught on save.
        var invoices = await GetLinkedInvoicesAsync(receipt);
        var receivedElsewhere = await GetReceivedStockQtyElsewhereAsync(receipt);
        var counts = !receipt.IsReturn && receipt.Status is not (DocumentStatus.Draft or DocumentStatus.Cancelled);

        foreach (var invoiceRow in LinkedRows(invoices, receipt))
        {
            var stockQty = receivedElsewhere.GetValueOrDefault(invoiceRow.Id)
                + (counts ? GetOwnStockQty(receipt, invoiceRow.Id) : 0m);
            invoiceRow.ReceivedQty = ToRowUom(stockQty, invoiceRow);
        }

        foreach (var invoice in invoices)
            await _invoiceRepository.UpdateAsync(invoice, autoSave: true);
    }

    /// <summary>
    /// Goods received against an invoice are already billed by it (ERPNext billing_status.py bills such
    /// rows in full), so the receipt never shows up as waiting for an invoice.
    /// </summary>
    public static void MarkBilledByInvoice(PurchaseReceipt receipt)
    {
        foreach (var row in receipt.Items.Where(i => i.PurchaseInvoiceItemId.HasValue))
            row.BilledQty = row.Quantity != 0m ? row.Quantity : row.RejectedQty;
    }

    /// <summary>An invoice cannot be cancelled while a submitted receipt was made from it.</summary>
    public async Task EnsureInvoiceHasNoReceiptsAsync(PurchaseInvoice invoice)
    {
        var rowIds = invoice.Items.Select(i => i.Id).ToList();
        var receipts = await _receiptRepository.GetQueryableAsync();
        var hasReceipt = receipts.Any(pr => pr.Status != DocumentStatus.Draft
            && pr.Status != DocumentStatus.Cancelled
            && pr.Items.Any(i => i.PurchaseInvoiceItemId.HasValue && rowIds.Contains(i.PurchaseInvoiceItemId.Value)));
        if (hasReceipt)
            throw new BusinessException(MyERPDomainErrorCodes.CannotCancelWithSubmittedDependents)
                .WithData("documentType", "Purchase Invoice")
                .WithData("dependent", "Purchase Receipt");
    }

    /// <summary>A receipt cannot be cancelled while a submitted return sends part of it back.</summary>
    public async Task EnsureReceiptHasNoReturnsAsync(PurchaseReceipt receipt)
    {
        if (receipt.IsReturn) return;

        var receipts = await _receiptRepository.GetQueryableAsync();
        var hasReturn = receipts.Any(pr => pr.IsReturn
            && pr.ReturnAgainstId == receipt.Id
            && pr.Status != DocumentStatus.Draft
            && pr.Status != DocumentStatus.Cancelled);
        if (hasReturn)
            throw new BusinessException(MyERPDomainErrorCodes.CannotCancelWithSubmittedDependents)
                .WithData("documentType", "Purchase Receipt")
                .WithData("dependent", "Purchase Receipt return");
    }

    /// <summary>The receipt row a return row sends back: the one named, or the first row of the same item.</summary>
    public static PurchaseReceiptItem? ResolveReturnedReceiptRow(PurchaseReceipt original, Guid itemId, Guid? receiptRowId)
    {
        if (!receiptRowId.HasValue)
            return original.Items.FirstOrDefault(i => i.ItemId == itemId);

        return original.Items.FirstOrDefault(i => i.Id == receiptRowId.Value && i.ItemId == itemId)
            ?? throw Invalid($"The returned row does not belong to Purchase Receipt {original.ReceiptNumber}.");
    }

    /// <summary>
    /// The invoice row a debit note row returns: the one named, or the first row of the same item.
    /// A debit note billed from a return receipt points at that receipt instead and, as in ERPNext,
    /// is not tied to an invoice row.
    /// </summary>
    public static PurchaseInvoiceItem? ResolveReturnedInvoiceRow(
        PurchaseInvoice original, Guid itemId, Guid? invoiceRowId, Guid? receiptRowId)
    {
        if (!invoiceRowId.HasValue)
            return original.Items.FirstOrDefault(i => i.ItemId == itemId
                && (!receiptRowId.HasValue || i.PurchaseReceiptItemId == receiptRowId));

        return original.Items.FirstOrDefault(i => i.Id == invoiceRowId.Value && i.ItemId == itemId)
            ?? throw Invalid($"The returned row does not belong to Purchase Invoice {original.InvoiceNumber}.");
    }

    private async Task<List<PurchaseInvoice>> GetLinkedInvoicesAsync(PurchaseReceipt receipt)
    {
        var rowIds = LinkedRowIds(receipt);
        var query = await _invoiceRepository.GetQueryableAsync();
        return query.Where(pi => pi.Items.Any(i => rowIds.Contains(i.Id))).ToList();
    }

    /// <summary>Received qty per invoice row over the other submitted receipts, in stock UOM.</summary>
    private async Task<Dictionary<Guid, decimal>> GetReceivedStockQtyElsewhereAsync(PurchaseReceipt receipt)
    {
        var rowIds = LinkedRowIds(receipt);
        var query = await _receiptRepository.GetQueryableAsync();
        return query
            .Where(pr => pr.Id != receipt.Id
                && !pr.IsReturn
                && pr.Status != DocumentStatus.Draft
                && pr.Status != DocumentStatus.Cancelled)
            .SelectMany(pr => pr.Items)
            .Where(i => i.PurchaseInvoiceItemId.HasValue && rowIds.Contains(i.PurchaseInvoiceItemId.Value))
            .Select(i => new { InvoiceRowId = i.PurchaseInvoiceItemId!.Value, i.ReceivedQty, i.ConversionFactor })
            .ToList()
            .GroupBy(i => i.InvoiceRowId)
            .ToDictionary(g => g.Key, g => g.Sum(i => i.ReceivedQty * Factor(i.ConversionFactor)));
    }

    private static List<Guid> LinkedRowIds(PurchaseReceipt receipt) => receipt.Items
        .Where(i => i.PurchaseInvoiceItemId.HasValue)
        .Select(i => i.PurchaseInvoiceItemId!.Value)
        .Distinct()
        .ToList();

    private static List<PurchaseInvoiceItem> LinkedRows(List<PurchaseInvoice> invoices, PurchaseReceipt receipt)
    {
        var rowIds = LinkedRowIds(receipt);
        return invoices.SelectMany(pi => pi.Items).Where(i => rowIds.Contains(i.Id)).ToList();
    }

    private static decimal GetOwnStockQty(PurchaseReceipt receipt, Guid invoiceRowId) => receipt.Items
        .Where(i => i.PurchaseInvoiceItemId == invoiceRowId)
        .Sum(i => i.ReceivedQty * Factor(i.ConversionFactor));

    private static decimal ToRowUom(decimal stockQty, PurchaseInvoiceItem invoiceRow)
        => Math.Round(stockQty / Factor(invoiceRow.ConversionFactor), QtyPrecision, MidpointRounding.AwayFromZero);

    private static decimal Factor(decimal conversionFactor) => conversionFactor > 0m ? conversionFactor : 1m;

    private static BusinessException Invalid(string detail)
        => new BusinessException(MyERPDomainErrorCodes.ValidationFailed).WithData("detail", detail);
}
