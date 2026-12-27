using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Sales.Entities;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.EventBus;

namespace MyERP.Sales.EventHandlers;

/// <summary>
/// Auto-resolves dunnings when linked invoices are fully paid.
/// 
/// Per ERPNext dunning.py `update_linked_dunnings`:
/// - Fires after Payment Entry is posted (reduces invoice outstanding)
/// - Resolves a dunning once its overdue payments and its own charges are paid
/// - Resolves earlier notices covered by a paid later one, and links them to it
/// - Uses payment_schedule.outstanding (not invoice.outstanding_amount) for multi-currency
/// </summary>
public class DunningAutoResolutionHandler :
    ILocalEventHandler<PaymentEntryPostedEvent>,
    ILocalEventHandler<PaymentEntryCancelledEvent>,
    ITransientDependency
{
    private readonly IRepository<Dunning, Guid> _dunningRepository;
    private readonly IRepository<SalesInvoice, Guid> _invoiceRepository;
    private readonly IRepository<PaymentScheduleEntry, Guid>? _paymentScheduleRepository;
    private readonly ILogger<DunningAutoResolutionHandler> _logger;

    public DunningAutoResolutionHandler(
        IRepository<Dunning, Guid> dunningRepository,
        IRepository<SalesInvoice, Guid> invoiceRepository,
        ILogger<DunningAutoResolutionHandler> logger)
        : this(dunningRepository, invoiceRepository, logger, null)
    {
    }

    public DunningAutoResolutionHandler(
        IRepository<Dunning, Guid> dunningRepository,
        IRepository<SalesInvoice, Guid> invoiceRepository,
        ILogger<DunningAutoResolutionHandler> logger,
        IRepository<PaymentScheduleEntry, Guid>? paymentScheduleRepository)
    {
        _dunningRepository = dunningRepository;
        _invoiceRepository = invoiceRepository;
        _logger = logger;
        _paymentScheduleRepository = paymentScheduleRepository;
    }

    private static decimal ExtractDunningPaidAmount(PaymentEntry pe, PaymentEntryTax tax, Dunning d)
    {
        decimal rawPaid = tax.AddDeductTax == TaxAddDeduct.Deduct && tax.TaxAmount < 0m
            ? -tax.TaxAmount
            : (tax.TaxAmount > 0m ? tax.TaxAmount : 0m);

        if (rawPaid <= 0m) return 0m;

        // Convert to Dunning document currency when PE is in company/account currency != Dunning.Currency (commit 7ca8bc3290)
        if (!string.IsNullOrWhiteSpace(pe.CurrencyCode)
            && !string.Equals(pe.CurrencyCode, d.Currency, StringComparison.OrdinalIgnoreCase)
            && d.ConversionRate > 0m && d.ConversionRate != 1m)
        {
            var basePaid = tax.BaseTaxAmount != 0m ? Math.Abs(tax.BaseTaxAmount) : rawPaid * (pe.ExchangeRate > 0m ? pe.ExchangeRate : 1m);
            return Math.Round(basePaid / d.ConversionRate, 2);
        }

        return rawPaid;
    }

    public Task HandleEventAsync(PaymentEntryPostedEvent eventData)
        => RefreshAsync(eventData.PaymentEntry, Core.DocumentStatus.Submitted);

    public Task HandleEventAsync(PaymentEntryCancelledEvent eventData)
        => RefreshAsync(eventData.PaymentEntry, Core.DocumentStatus.Posted);

    /// <summary>
    /// Records or takes back the charges the payment settled, then refreshes the notices it can affect: those
    /// whose charges it carries, and those in <paramref name="affectedStatus"/>. A posted payment can only
    /// resolve open notices, a cancelled one can only reopen resolved ones on the invoices it had paid.
    /// </summary>
    private async Task RefreshAsync(PaymentEntry pe, Core.DocumentStatus affectedStatus)
    {
        try
        {
            var chargedIds = new HashSet<Guid>();
            var sign = affectedStatus == Core.DocumentStatus.Submitted ? 1m : -1m;
            foreach (var tax in pe.Taxes?.Where(t => t.DunningId.HasValue) ?? [])
            {
                var charged = await _dunningRepository.FindAsync(tax.DunningId!.Value);
                if (charged == null)
                    continue;
                chargedIds.Add(charged.Id);
                var paidAmount = ExtractDunningPaidAmount(pe, tax, charged);
                if (paidAmount > 0m)
                {
                    charged.RecordDunningPayment(sign * paidAmount);
                    await _dunningRepository.UpdateAsync(charged);
                }
            }

            if (pe.PartyType != "Customer" || pe.PartyId == null)
                return;

            var customerDunnings = (await _dunningRepository.WithDetailsAsync())
                .Where(d => d.CustomerId == pe.PartyId.Value
                         && d.CompanyId == pe.CompanyId
                         && (d.Status == Core.DocumentStatus.Submitted || d.Status == Core.DocumentStatus.Posted))
                .ToList();
            var paidInvoiceIds = pe.References
                .Where(r => r.ReferenceType == "SalesInvoice")
                .Select(r => r.ReferenceId)
                .ToHashSet();
            var toRefresh = customerDunnings
                .Where(d => chargedIds.Contains(d.Id)
                    || (d.SupersededById.HasValue && chargedIds.Contains(d.SupersededById.Value))
                    || (d.Status == affectedStatus
                        && (paidInvoiceIds.Count == 0
                            || affectedStatus == Core.DocumentStatus.Submitted
                            || d.OverduePayments.Any(p => paidInvoiceIds.Contains(p.SalesInvoiceId)))))
                .ToList();
            if (toRefresh.Count == 0)
                return;

            var invoiceIds = customerDunnings
                .SelectMany(d => d.OverduePayments)
                .Select(p => p.SalesInvoiceId)
                .Distinct()
                .ToList();
            var invoices = (await _invoiceRepository.GetQueryableAsync())
                .Where(si => invoiceIds.Contains(si.Id))
                .ToDictionary(si => si.Id);
            var schedules = await LoadPaymentSchedulesByInvoiceAsync(invoiceIds);

            var changed = DomainServices.DunningManager.RefreshResolutions(
                toRefresh,
                customerDunnings,
                d => DomainServices.DunningManager.HasUnpaidOverduePayments(d, invoices, schedules),
                d => !chargedIds.Contains(d.Id));
            foreach (var dunning in changed)
            {
                await _dunningRepository.UpdateAsync(dunning);
                _logger.LogInformation(
                    "Dunning {DunningId} (Level {Level}) of Customer {CustomerId} is now {Status}",
                    dunning.Id, dunning.DunningLevel, dunning.CustomerId, dunning.Status);
            }
        }
        catch (Exception ex)
        {
            // Non-blocking: dunning resolution failure should not roll back payment
            _logger.LogWarning(ex, "Failed to refresh dunnings for PE {PaymentId}", pe.Id);
        }
    }

    private async Task<Dictionary<Guid, IReadOnlyList<PaymentScheduleEntry>>> LoadPaymentSchedulesByInvoiceAsync(
        IReadOnlyCollection<Guid> invoiceIds)
    {
        if (_paymentScheduleRepository == null || invoiceIds.Count == 0)
            return new Dictionary<Guid, IReadOnlyList<PaymentScheduleEntry>>();

        var scheduleQuery = await _paymentScheduleRepository.GetQueryableAsync();
        if (scheduleQuery == null)
            return new Dictionary<Guid, IReadOnlyList<PaymentScheduleEntry>>();

        return scheduleQuery
            .Where(s => s.ParentType == "SalesInvoice" && invoiceIds.Contains(s.ParentId))
            .ToList()
            .GroupBy(s => s.ParentId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<PaymentScheduleEntry>)g.ToList());
    }
}
