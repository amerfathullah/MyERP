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
/// - Checks ALL submitted dunnings for the customer
/// - If ALL overdue_payments for a dunning have zero outstanding → auto-resolve
/// - Uses payment_schedule.outstanding (not invoice.outstanding_amount) for multi-currency
/// 
/// Per DO-NOT: "Skip dunning level sequencing" — resolved dunnings don't affect future levels.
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

    public async Task HandleEventAsync(PaymentEntryPostedEvent eventData)
    {
        var pe = eventData.PaymentEntry;

        try
        {
            // Record dunning fee/interest payments from PE taxes (both Add > 0 and Deduct < 0)
            if (pe.Taxes != null)
            {
                foreach (var tax in pe.Taxes.Where(t => t.DunningId.HasValue))
                {
                    var d = await _dunningRepository.FindAsync(tax.DunningId!.Value);
                    if (d != null)
                    {
                        var paidAmount = ExtractDunningPaidAmount(pe, tax, d);
                        if (paidAmount > 0m)
                        {
                            d.RecordDunningPayment(paidAmount);
                            await _dunningRepository.UpdateAsync(d);
                        }
                    }
                }
            }

            // Only relevant for customer payments (Receive type)
            if (pe.PartyType != "Customer" || pe.PartyId == null)
                return;

            // Find all submitted dunnings for this customer in this company
            var dunningQuery = await _dunningRepository.WithDetailsAsync();
            var submittedDunnings = dunningQuery
                .Where(d => d.CustomerId == pe.PartyId.Value
                         && d.CompanyId == pe.CompanyId
                         && d.Status == Core.DocumentStatus.Submitted)
                .ToList();

            if (!submittedDunnings.Any())
                return;

            // Get current outstanding for all invoices referenced in these dunnings
            var invoiceIds = submittedDunnings
                .SelectMany(d => d.OverduePayments)
                .Select(p => p.SalesInvoiceId)
                .Distinct()
                .ToList();

            var invoiceQuery = await _invoiceRepository.GetQueryableAsync();
            var invoicesById = invoiceQuery
                .Where(si => invoiceIds.Contains(si.Id))
                .ToDictionary(si => si.Id);

            // Per ERPNext PR #71703: evaluate overdue installment schedules (settling untagged payments
            // oldest-due-first via DunningManager.ShouldAutoResolveFromLiveInvoices) rather than only whole-invoice outstanding.
            var schedulesByInvoice = await LoadPaymentSchedulesByInvoiceAsync(invoiceIds);

            // Check each dunning: if ALL overdue installments are settled AND dunning fees/interest paid, resolve it
            foreach (var dunning in submittedDunnings)
            {
                var allPaid = DomainServices.DunningManager.ShouldAutoResolveFromLiveInvoices(
                    dunning,
                    invoicesById,
                    schedulesByInvoice,
                    dunning.Currency);

                if (allPaid && dunning.UnpaidDunningAmount <= 0)
                {
                    dunning.Resolve();
                    await _dunningRepository.UpdateAsync(dunning);

                    _logger.LogInformation(
                        "Auto-resolved Dunning {DunningId} (Level {Level}) for Customer {CustomerId} — all overdue installments and dunning fees paid",
                        dunning.Id, dunning.DunningLevel, dunning.CustomerId);
                }
            }
        }
        catch (Exception ex)
        {
            // Non-blocking: dunning resolution failure should not roll back payment
            _logger.LogWarning(ex, "Failed to auto-resolve dunnings for PE {PaymentId}", pe.Id);
        }
    }

    public async Task HandleEventAsync(PaymentEntryCancelledEvent eventData)
    {
        var pe = eventData.PaymentEntry;

        try
        {
            // Reverse dunning fee/interest payments from cancelled PE taxes
            if (pe.Taxes != null)
            {
                foreach (var tax in pe.Taxes.Where(t => t.DunningId.HasValue))
                {
                    var d = await _dunningRepository.FindAsync(tax.DunningId!.Value);
                    if (d != null)
                    {
                        var paidAmount = ExtractDunningPaidAmount(pe, tax, d);
                        if (paidAmount > 0m)
                        {
                            d.RecordDunningPayment(-paidAmount);
                            await _dunningRepository.UpdateAsync(d);
                        }
                    }
                }
            }

            if (pe.PartyType != "Customer" || pe.PartyId == null)
                return;

            // Reopen any resolved dunnings whose invoices have outstanding amount again
            var dunningQuery = await _dunningRepository.WithDetailsAsync();
            var resolvedDunnings = dunningQuery
                .Where(d => d.CustomerId == pe.PartyId.Value
                         && d.CompanyId == pe.CompanyId
                         && d.Status == Core.DocumentStatus.Posted)
                .ToList();

            if (!resolvedDunnings.Any())
                return;

            var invoiceIds = resolvedDunnings
                .SelectMany(d => d.OverduePayments)
                .Select(p => p.SalesInvoiceId)
                .Distinct()
                .ToList();

            var invoiceQuery = await _invoiceRepository.GetQueryableAsync();
            var invoicesById = invoiceQuery
                .Where(si => invoiceIds.Contains(si.Id))
                .ToDictionary(si => si.Id);
            var schedulesByInvoice = await LoadPaymentSchedulesByInvoiceAsync(invoiceIds);

            foreach (var dunning in resolvedDunnings)
            {
                var anyOwed = HasUnpaidOverdueInstallment(dunning, invoicesById, schedulesByInvoice);

                if (anyOwed || dunning.UnpaidDunningAmount > 0)
                {
                    dunning.Reopen();
                    await _dunningRepository.UpdateAsync(dunning);

                    _logger.LogInformation(
                        "Reopened Dunning {DunningId} (Level {Level}) for Customer {CustomerId} — invoice or fee outstanding > 0 after payment cancellation",
                        dunning.Id, dunning.DunningLevel, dunning.CustomerId);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to handle payment cancellation for dunnings on PE {PaymentId}", pe.Id);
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

    private static bool HasUnpaidOverdueInstallment(
        Dunning dunning,
        IReadOnlyDictionary<Guid, SalesInvoice> invoicesById,
        IReadOnlyDictionary<Guid, IReadOnlyList<PaymentScheduleEntry>> schedulesByInvoice)
    {
        foreach (var row in dunning.OverduePayments)
        {
            if (!invoicesById.TryGetValue(row.SalesInvoiceId, out var si))
                continue;
            if (si.Status == Core.DocumentStatus.Draft || si.Status == Core.DocumentStatus.Cancelled)
                continue;

            var invSchedules = schedulesByInvoice.TryGetValue(si.Id, out var list)
                ? list
                : Array.Empty<PaymentScheduleEntry>();

            var currentOutstanding = DomainServices.DunningManager.GetCurrentOverdueOutstanding(
                row, si, invSchedules, dunning.Currency, inAccountCurrency: false);
            if (currentOutstanding > 0m)
                return true;
        }

        return false;
    }
}
