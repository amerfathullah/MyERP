using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Inventory.Entities;
using MyERP.Permissions;
using MyERP.Purchasing.DomainServices;
using MyERP.Purchasing.Entities;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Purchasing;

/// <summary>
/// Implements Billed Items to be Received report matching ERPNext accounts/report/billed_items_to_be_received.
/// Lists rows of submitted invoices that move no stock themselves and whose quantity is neither received
/// nor taken off by a debit note on the chosen date. Received quantity is worked out from the receipts and
/// returns dated up to that day, so the report can be read back in time.
/// </summary>
[Authorize(MyERPPermissions.PurchaseInvoices.Default)]
public class BilledItemsToBeReceivedAppService : ApplicationService, IBilledItemsToBeReceivedAppService
{
    private readonly IRepository<PurchaseInvoice, Guid> _invoiceRepo;
    private readonly IRepository<PurchaseReceipt, Guid> _receiptRepo;
    private readonly IRepository<Supplier, Guid> _supplierRepo;
    private readonly IRepository<Item, Guid> _itemRepo;
    private readonly IRepository<Company, Guid> _companyRepo;

    public BilledItemsToBeReceivedAppService(
        IRepository<PurchaseInvoice, Guid> invoiceRepo,
        IRepository<PurchaseReceipt, Guid> receiptRepo,
        IRepository<Supplier, Guid> supplierRepo,
        IRepository<Item, Guid> itemRepo,
        IRepository<Company, Guid> companyRepo)
    {
        _invoiceRepo = invoiceRepo;
        _receiptRepo = receiptRepo;
        _supplierRepo = supplierRepo;
        _itemRepo = itemRepo;
        _companyRepo = companyRepo;
    }

    public async Task<BilledItemsToBeReceivedReportDto> GetReportAsync(GetBilledItemsToBeReceivedInput input)
    {
        ValidateFilters(input);

        var company = await _companyRepo.FindAsync(input.CompanyId);
        var companyCurrency = company?.CurrencyCode ?? "MYR";
        var before = DateRangeHelper.ExclusiveNextDay(input.PostingDate ?? DateTime.UtcNow.Date);

        var piQuery = await _invoiceRepo.WithDetailsAsync(pi => pi.Items);
        var invoices = piQuery
            .Where(pi => pi.CompanyId == input.CompanyId
                         && pi.Status != DocumentStatus.Draft
                         && pi.Status != DocumentStatus.Cancelled
                         && pi.Status != DocumentStatus.Closed
                         && !pi.IsReturn
                         && !pi.IsDebitNote
                         && !pi.IsOpening
                         && !pi.UpdateStock
                         && pi.IssueDate < before)
            .WhereIf(input.PurchaseInvoiceId.HasValue, pi => pi.Id == input.PurchaseInvoiceId!.Value)
            .WhereIf(input.SupplierId.HasValue, pi => pi.SupplierId == input.SupplierId!.Value)
            .ToList();

        if (invoices.Count == 0)
        {
            return new BilledItemsToBeReceivedReportDto { Currency = companyCurrency };
        }

        var allItems = invoices
            .SelectMany(pi => pi.Items.Select(item => new { Invoice = pi, Item = item }))
            .Where(x => x.Item.Quantity > 0)
            .WhereIf(input.ItemId.HasValue, x => x.Item.ItemId == input.ItemId!.Value)
            .ToList();

        if (allItems.Count == 0)
        {
            return new BilledItemsToBeReceivedReportDto { Currency = companyCurrency };
        }

        var itemIds = allItems.Select(x => x.Item.ItemId).Distinct().ToList();
        var itemQuery = await _itemRepo.GetQueryableAsync();
        var itemsMap = itemQuery
            .Where(i => itemIds.Contains(i.Id))
            .ToDictionary(i => i.Id);

        var quantities = await GetQuantitiesAsync(
            input.CompanyId, before, allItems.Select(x => x.Item).ToList());

        var supplierIds = invoices.Select(pi => pi.SupplierId).Distinct().ToList();
        var supplierQuery = await _supplierRepo.GetQueryableAsync();
        var suppliersMap = supplierQuery
            .Where(s => supplierIds.Contains(s.Id))
            .ToDictionary(s => s.Id, s => s.Name);

        var rows = new List<BilledItemToBeReceivedRowDto>();

        foreach (var line in allItems.OrderBy(x => x.Invoice.IssueDate).ThenBy(x => x.Invoice.InvoiceNumber).ThenBy(x => x.Item.Idx))
        {
            var pi = line.Invoice;
            var item = line.Item;

            itemsMap.TryGetValue(item.ItemId, out var itemMaster);

            // Only goods that arrive: stock items and fixed assets, as in ERPNext
            if (itemMaster != null && !itemMaster.MaintainStock && !itemMaster.IsFixedAsset)
            {
                continue;
            }

            var (receivedQty, returnedQty) = quantities[item.Id];

            var conversionRate = pi.ExchangeRate > 0 ? pi.ExchangeRate : 1m;
            var invoicedQty = item.Quantity;
            var pendingQty = invoicedQty - receivedQty - returnedQty;
            if (pendingQty <= 0)
            {
                continue;
            }

            var amount = Math.Round(invoicedQty * item.UnitPrice * conversionRate, 2);
            var receivedAmount = Math.Round(receivedQty * item.UnitPrice * conversionRate, 2);
            var pendingAmount = Math.Round(pendingQty * item.UnitPrice * conversionRate, 2);

            suppliersMap.TryGetValue(pi.SupplierId, out var supplierName);

            rows.Add(new BilledItemToBeReceivedRowDto
            {
                PurchaseInvoiceId = pi.Id,
                PurchaseInvoiceItemId = item.Id,
                InvoiceNumber = pi.InvoiceNumber,
                PostingDate = pi.IssueDate,
                SupplierId = pi.SupplierId,
                SupplierName = supplierName ?? string.Empty,
                ItemId = item.ItemId,
                ItemCode = itemMaster?.ItemCode ?? string.Empty,
                ItemName = itemMaster?.ItemName ?? string.Empty,
                Description = item.Description ?? string.Empty,
                Uom = item.Uom ?? "Unit",
                InvoicedQty = invoicedQty,
                ReceivedQty = receivedQty,
                ReturnedQty = returnedQty,
                PendingQty = pendingQty,
                Rate = item.UnitPrice,
                Amount = amount,
                ReceivedAmount = receivedAmount,
                PendingAmount = pendingAmount,
                Currency = companyCurrency
            });
        }

        return new BilledItemsToBeReceivedReportDto
        {
            Rows = rows,
            TotalAmount = Math.Round(rows.Sum(r => r.Amount), 2),
            TotalReceivedAmount = Math.Round(rows.Sum(r => r.ReceivedAmount), 2),
            TotalPendingAmount = Math.Round(rows.Sum(r => r.PendingAmount), 2),
            Currency = companyCurrency
        };
    }

    /// <summary>
    /// Received and returned quantity per invoice row, in the row's own unit. Mirrors the four sub-queries of
    /// ERPNext's report: receipts made from the invoice, less what was sent back from them, plus the share of
    /// the receipt an invoice was made from, less stock sent back by debit notes that move stock.
    /// </summary>
    private async Task<Dictionary<Guid, (decimal Received, decimal Returned)>> GetQuantitiesAsync(
        Guid companyId, DateTime before, List<PurchaseInvoiceItem> rows)
    {
        var receipts = await _receiptRepo.GetQueryableAsync();
        var receiptRows = receipts
            .Where(pr => pr.CompanyId == companyId
                && pr.Status != DocumentStatus.Draft
                && pr.Status != DocumentStatus.Cancelled
                && pr.PostingDate < before)
            .SelectMany(pr => pr.Items, (pr, i) => new
            {
                i.Id, pr.IsReturn, i.PurchaseInvoiceItemId, i.PurchaseReceiptItemId, i.ReceivedQty, i.ConversionFactor
            })
            .ToList()
            .Select(r => new ReceiptRow(
                r.Id, r.IsReturn, r.PurchaseInvoiceItemId, r.PurchaseReceiptItemId, r.ReceivedQty * Factor(r.ConversionFactor)))
            .ToList();

        var invoices = await _invoiceRepo.GetQueryableAsync();
        var billedRows = invoices
            .Where(pi => pi.CompanyId == companyId
                && pi.Status != DocumentStatus.Draft
                && pi.Status != DocumentStatus.Cancelled
                && !pi.IsDebitNote
                && pi.IssueDate < before)
            .SelectMany(pi => pi.Items, (pi, i) => new
            {
                i.Id, i.Idx, pi.InvoiceNumber, pi.IssueDate, pi.IsReturn, pi.UpdateStock,
                i.PurchaseInvoiceItemId, i.PurchaseReceiptItemId, i.Quantity, i.ReceivedQty, i.ConversionFactor
            })
            .Where(i => i.PurchaseReceiptItemId.HasValue || i.PurchaseInvoiceItemId.HasValue)
            .ToList();

        var debitNoteRows = billedRows
            .Where(r => r.IsReturn && r.PurchaseInvoiceItemId.HasValue)
            .ToLookup(r => r.PurchaseInvoiceItemId!.Value, r => (r.UpdateStock, r.Quantity, r.ReceivedQty, r.ConversionFactor));

        var returnedByReceiptRow = receiptRows
            .Where(r => r.IsReturn && r.PurchaseReceiptItemId.HasValue)
            .GroupBy(r => r.PurchaseReceiptItemId!.Value)
            .ToDictionary(g => g.Key, g => -g.Sum(r => r.StockQty));

        var netReceived = receiptRows
            .Where(r => !r.IsReturn)
            .ToDictionary(r => r.Id, r => r.StockQty - returnedByReceiptRow.GetValueOrDefault(r.Id));

        var receivedByInvoiceRow = receiptRows
            .Where(r => !r.IsReturn && r.PurchaseInvoiceItemId.HasValue)
            .GroupBy(r => r.PurchaseInvoiceItemId!.Value)
            .ToDictionary(g => g.Key, g => g.Sum(r => netReceived[r.Id]));

        // A receipt row billed by several invoices is handed out to them in posting order, each claiming its
        // quantity net of debit notes that move no stock, so a return counts once and a cancelled bill
        // leaves the goods to the bill that replaces it.
        foreach (var group in billedRows
                     .Where(r => !r.IsReturn && r.PurchaseReceiptItemId.HasValue && netReceived.ContainsKey(r.PurchaseReceiptItemId.Value))
                     .GroupBy(r => r.PurchaseReceiptItemId!.Value))
        {
            var unallocated = netReceived[group.Key];
            foreach (var row in group.OrderBy(r => r.IssueDate.Date).ThenBy(r => r.InvoiceNumber).ThenBy(r => r.Idx))
            {
                var billingOnly = PurchaseInvoiceManager
                    .CalculateBilledItemsToBeReceivedDebitNoteQuantities(row.ConversionFactor, debitNoteRows[row.Id])
                    .BillingOnlyQtyInInvoiceUom;
                var billed = (row.Quantity - billingOnly) * Factor(row.ConversionFactor);
                receivedByInvoiceRow[row.Id] = receivedByInvoiceRow.GetValueOrDefault(row.Id)
                    + Math.Clamp(unallocated, 0m, Math.Max(billed, 0m));
                unallocated -= billed;
            }
        }

        return rows.ToDictionary(row => row.Id, row =>
        {
            var debitNotes = PurchaseInvoiceManager.CalculateBilledItemsToBeReceivedDebitNoteQuantities(
                row.ConversionFactor, debitNoteRows[row.Id]);
            var received = receivedByInvoiceRow.GetValueOrDefault(row.Id) / Factor(row.ConversionFactor)
                - debitNotes.StockReturnedQtyInInvoiceUom;
            return (Math.Round(received, 4), Math.Round(debitNotes.ReturnedQtyInInvoiceUom, 4));
        });
    }

    private static decimal Factor(decimal conversionFactor) => conversionFactor > 0m ? conversionFactor : 1m;

    private sealed record ReceiptRow(
        Guid Id, bool IsReturn, Guid? PurchaseInvoiceItemId, Guid? PurchaseReceiptItemId, decimal StockQty);

    /// <summary>
    /// Validates mandatory server-side filters for Billed Items To Be Received per ERPNext PR #69785:
    /// Company is required (PostingDate defaults to today when omitted).
    /// </summary>
    public static void ValidateFilters(GetBilledItemsToBeReceivedInput input)
    {
        if (input == null)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Report filters are required.");
        }

        if (input.CompanyId == Guid.Empty)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("field", "companyId")
                .WithData("detail", "Company is required.");
        }
    }
}
