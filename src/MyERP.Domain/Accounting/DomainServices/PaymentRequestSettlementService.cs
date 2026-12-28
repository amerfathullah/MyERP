using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Accounting.DomainServices;

/// <summary>
/// Keeps Payment Requests in step with the Payment Entries that pay them.
/// ERPNext: <c>update_payment_requests_as_per_pe_references</c> and
/// <c>allocate_open_payment_requests_to_references</c>.
/// </summary>
public class PaymentRequestSettlementService : DomainService
{
    private readonly IRepository<PaymentRequest, Guid> _requestRepository;
    private readonly IRepository<PaymentRequestSettlement, Guid> _settlementRepository;
    private readonly IRepository<SalesInvoice, Guid> _salesInvoiceRepository;
    private readonly IRepository<PurchaseInvoice, Guid> _purchaseInvoiceRepository;
    private readonly IRepository<SalesOrder, Guid> _salesOrderRepository;
    private readonly IRepository<PurchaseOrder, Guid> _purchaseOrderRepository;

    public PaymentRequestSettlementService(
        IRepository<PaymentRequest, Guid> requestRepository,
        IRepository<PaymentRequestSettlement, Guid> settlementRepository,
        IRepository<SalesInvoice, Guid> salesInvoiceRepository,
        IRepository<PurchaseInvoice, Guid> purchaseInvoiceRepository,
        IRepository<SalesOrder, Guid> salesOrderRepository,
        IRepository<PurchaseOrder, Guid> purchaseOrderRepository)
    {
        _requestRepository = requestRepository;
        _settlementRepository = settlementRepository;
        _salesInvoiceRepository = salesInvoiceRepository;
        _purchaseInvoiceRepository = purchaseInvoiceRepository;
        _salesOrderRepository = salesOrderRepository;
        _purchaseOrderRepository = purchaseOrderRepository;
    }

    /// <summary>
    /// Lowers the outstanding amount of the requests this posted payment covers. A row that names a
    /// request pays that one; other rows pay the open requests of the same document, oldest first.
    /// </summary>
    public async Task SettleAsync(PaymentEntry payment)
    {
        foreach (var target in GetTargets(payment))
        {
            if (target.PaymentRequestId.HasValue)
            {
                var named = await _requestRepository.FindAsync(target.PaymentRequestId.Value);
                if (named != null)
                    await ApplyAsync(named, payment, target, await ToRequestCurrencyAsync(named, payment, target.Amount));
                continue;
            }

            // What is left is kept as a share, as requests can be in another currency than the payment
            var remainingShare = 1m;
            foreach (var request in await GetOpenRequestsAsync(payment, target))
            {
                if (remainingShare <= 0m) break;

                var amount = await ToRequestCurrencyAsync(request, payment, target.Amount);
                var paid = Math.Min(Math.Round(amount * remainingShare, 2, MidpointRounding.AwayFromZero), request.OutstandingAmount);
                if (paid <= 0m) continue;

                await ApplyAsync(request, payment, target, paid);
                remainingShare -= paid / amount;
            }
        }
    }

    /// <summary>Gives back what a cancelled payment had paid and returns the requests it touched.</summary>
    public async Task<List<PaymentRequest>> ReverseAsync(PaymentEntry payment)
    {
        var settlements = await _settlementRepository.GetListAsync(s => s.PaymentEntryId == payment.Id && !s.IsReversed);
        var requests = new List<PaymentRequest>();

        foreach (var group in settlements.GroupBy(s => s.PaymentRequestId))
        {
            var request = await _requestRepository.FindAsync(group.Key);
            if (request != null)
            {
                var others = await _settlementRepository.GetListAsync(s =>
                    s.PaymentRequestId == group.Key && s.PaymentEntryId != payment.Id && !s.IsReversed);
                var latest = others.OrderByDescending(s => s.CreationTime).FirstOrDefault();
                request.ReversePayment(group.Sum(s => s.Amount), latest?.PaymentEntryId);
                await _requestRepository.UpdateAsync(request, autoSave: true);
                requests.Add(request);
            }

            foreach (var settlement in group)
            {
                settlement.Reverse();
                await _settlementRepository.UpdateAsync(settlement, autoSave: true);
            }
        }

        return requests;
    }

    private async Task ApplyAsync(PaymentRequest request, PaymentEntry payment, Target target, decimal amount)
    {
        request.ApplyPayment(amount, payment.Id);
        await _requestRepository.UpdateAsync(request, autoSave: true);
        await _settlementRepository.InsertAsync(
            new PaymentRequestSettlement(GuidGenerator.Create(), request, payment, target.DocumentType, target.DocumentId, amount),
            autoSave: true);
    }

    private static List<Target> GetTargets(PaymentEntry payment)
    {
        var rows = (payment.References ?? Enumerable.Empty<PaymentEntryReference>())
            .Where(r => !string.IsNullOrWhiteSpace(r.ReferenceType) && r.ReferenceId != Guid.Empty)
            .ToList();
        if (rows.Count > 0)
        {
            return rows
                .Where(r => r.AllocatedAmount > 0m)
                .Select(r => new Target(r.ReferenceType, r.ReferenceId, r.AllocatedAmount, r.PaymentRequestId))
                .ToList();
        }

        if (payment.AgainstInvoiceId.HasValue)
            return [new Target(payment.AgainstInvoiceType ?? "SalesInvoice", payment.AgainstInvoiceId.Value, payment.PaidAmount, null)];

        if (payment.AgainstOrderId.HasValue && !string.IsNullOrWhiteSpace(payment.AgainstOrderType))
            return [new Target(payment.AgainstOrderType, payment.AgainstOrderId.Value, payment.PaidAmount, null)];

        return [];
    }

    private async Task<List<PaymentRequest>> GetOpenRequestsAsync(PaymentEntry payment, Target target)
    {
        var requests = await GetOpenRequestsAsync(payment, target.DocumentType, [target.DocumentId]);
        if (requests.Count == 0)
        {
            // A request made on the order is paid when the invoice billed from that order is paid
            var orderIds = await GetOrderIdsAsync(target);
            if (orderIds.Count > 0)
                requests = await GetOpenRequestsAsync(payment, target.DocumentType == "SalesInvoice" ? "SalesOrder" : "PurchaseOrder", orderIds);
        }

        return requests
            .OrderByDescending(r => r.Id == payment.PaymentRequestId)
            .ThenBy(r => r.CreationTime)
            .ToList();
    }

    private Task<List<PaymentRequest>> GetOpenRequestsAsync(PaymentEntry payment, string documentType, List<Guid> documentIds) =>
        _requestRepository.GetListAsync(r =>
            r.CompanyId == payment.CompanyId
            && r.PartyId == payment.PartyId
            && r.ReferenceDoctype == documentType
            && documentIds.Contains(r.ReferenceId)
            && (r.Status == PaymentRequestStatus.Initiated || r.Status == PaymentRequestStatus.PartiallyPaid)
            && r.OutstandingAmount > 0m);

    private async Task<List<Guid>> GetOrderIdsAsync(Target target)
    {
        if (target.DocumentType == "SalesInvoice")
        {
            var invoices = await _salesInvoiceRepository.GetQueryableAsync();
            var orders = await _salesOrderRepository.GetQueryableAsync();
            var rowIds = invoices.Where(i => i.Id == target.DocumentId)
                .SelectMany(i => i.Items)
                .Where(i => i.SalesOrderItemId != null)
                .Select(i => i.SalesOrderItemId!.Value)
                .ToList();
            return rowIds.Count == 0 ? [] : orders.Where(o => o.Items.Any(i => rowIds.Contains(i.Id))).Select(o => o.Id).ToList();
        }

        if (target.DocumentType == "PurchaseInvoice")
        {
            var invoices = await _purchaseInvoiceRepository.GetQueryableAsync();
            var orders = await _purchaseOrderRepository.GetQueryableAsync();
            var rowIds = invoices.Where(i => i.Id == target.DocumentId)
                .SelectMany(i => i.Items)
                .Where(i => i.PurchaseOrderItemId != null)
                .Select(i => i.PurchaseOrderItemId!.Value)
                .ToList();
            return rowIds.Count == 0 ? [] : orders.Where(o => o.Items.Any(i => rowIds.Contains(i.Id))).Select(o => o.Id).ToList();
        }

        return [];
    }

    private async Task<decimal> ToRequestCurrencyAsync(PaymentRequest request, PaymentEntry payment, decimal amount)
    {
        if (string.IsNullOrWhiteSpace(payment.CurrencyCode)
            || string.Equals(payment.CurrencyCode, request.Currency, StringComparison.OrdinalIgnoreCase))
        {
            return Math.Round(amount, 2, MidpointRounding.AwayFromZero);
        }

        var paymentRate = payment.ExchangeRate > 0m ? payment.ExchangeRate : 1m;
        var requestRate = request.ReferenceDoctype switch
        {
            "SalesInvoice" => (await _salesInvoiceRepository.FindAsync(request.ReferenceId))?.ExchangeRate,
            "PurchaseInvoice" => (await _purchaseInvoiceRepository.FindAsync(request.ReferenceId))?.ExchangeRate,
            "SalesOrder" => (await _salesOrderRepository.FindAsync(request.ReferenceId))?.ExchangeRate,
            "PurchaseOrder" => (await _purchaseOrderRepository.FindAsync(request.ReferenceId))?.ExchangeRate,
            _ => null
        } ?? 1m;

        return Math.Round(amount * paymentRate / (requestRate > 0m ? requestRate : 1m), 2, MidpointRounding.AwayFromZero);
    }

    private sealed record Target(string DocumentType, Guid DocumentId, decimal Amount, Guid? PaymentRequestId);
}
