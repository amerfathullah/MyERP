using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Sales.Entities;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Sales.DomainServices;

/// <summary>An overdue invoice, or one overdue installment of it, in the invoice currency.</summary>
public sealed record OverduePaymentRow(
    Guid SalesInvoiceId,
    string InvoiceNumber,
    Guid CustomerId,
    string Currency,
    decimal ExchangeRate,
    Guid? PaymentScheduleId,
    string? PaymentTerm,
    DateTime DueDate,
    decimal Outstanding,
    int OverdueDays,
    DateTime InterestFrom,
    int DunningLevel);

/// <summary>
/// Finds overdue payments and turns them into draft dunning notices with the charges, accounts and letter
/// of a Dunning Type (sales_invoice/mapper.py: create_dunning).
/// </summary>
public class DunningDraftService : DomainService
{
    private readonly IRepository<Dunning, Guid> _dunningRepository;
    private readonly IRepository<SalesInvoice, Guid> _invoiceRepository;
    private readonly IRepository<PaymentScheduleEntry, Guid> _scheduleRepository;
    private readonly IRepository<DunningType, Guid> _dunningTypeRepository;
    private readonly IRepository<Customer, Guid> _customerRepository;
    private readonly IRepository<Company, Guid> _companyRepository;

    public DunningDraftService(
        IRepository<Dunning, Guid> dunningRepository,
        IRepository<SalesInvoice, Guid> invoiceRepository,
        IRepository<PaymentScheduleEntry, Guid> scheduleRepository,
        IRepository<DunningType, Guid> dunningTypeRepository,
        IRepository<Customer, Guid> customerRepository,
        IRepository<Company, Guid> companyRepository)
    {
        _dunningRepository = dunningRepository;
        _invoiceRepository = invoiceRepository;
        _scheduleRepository = scheduleRepository;
        _dunningTypeRepository = dunningTypeRepository;
        _customerRepository = customerRepository;
        _companyRepository = companyRepository;
    }

    /// <summary>
    /// Lists payments overdue on <paramref name="postingDate"/>. Invoices with a payment schedule give one row
    /// per overdue installment, other invoices one row for their whole balance.
    /// </summary>
    public async Task<List<OverduePaymentRow>> GetOverduePaymentsAsync(
        Guid companyId,
        DateTime postingDate,
        Guid? customerId = null,
        Guid? salesInvoiceId = null,
        Guid? excludeDunningId = null)
    {
        var date = postingDate.Date;
        var invoices = (await _invoiceRepository.GetQueryableAsync())
            .Where(si => si.CompanyId == companyId
                && (si.Status == DocumentStatus.Submitted || si.Status == DocumentStatus.Posted)
                && !si.IsReturn
                && (!customerId.HasValue || si.CustomerId == customerId.Value)
                && (!salesInvoiceId.HasValue || si.Id == salesInvoiceId.Value)
                && (si.GrandTotal - si.AmountPaid - si.WriteOffAmount - si.TotalAdvance - si.LoyaltyRedemptionAmount) > 0)
            .ToList()
            .Where(si => si.OutstandingAmount > 0m)
            .ToList();
        if (invoices.Count == 0)
            return [];

        var invoiceIds = invoices.Select(si => si.Id).ToList();
        var schedules = (await _scheduleRepository.GetQueryableAsync())
            .Where(s => s.ParentType == "SalesInvoice" && invoiceIds.Contains(s.ParentId))
            .ToList()
            .ToLookup(s => s.ParentId);
        var earlier = (await _dunningRepository.GetQueryableAsync())
            .Where(d => d.CompanyId == companyId
                && (!excludeDunningId.HasValue || d.Id != excludeDunningId.Value)
                && (d.Status == DocumentStatus.Submitted || d.Status == DocumentStatus.Posted)
                && d.OverduePayments.Any(p => invoiceIds.Contains(p.SalesInvoiceId)))
            .ToList();
        var paidDates = DunningManager.GetPaidDunningDates(earlier);

        var rows = new List<OverduePaymentRow>();
        foreach (var invoice in invoices)
        {
            var installments = schedules[invoice.Id].ToList();
            if (installments.Count == 0)
            {
                AddRow(invoice, null, null, invoice.DueDate ?? invoice.IssueDate, invoice.OutstandingAmount);
                continue;
            }

            var outstanding = DunningManager.GetPaymentScheduleOutstanding(
                invoice, installments, invoice.CurrencyCode);
            foreach (var installment in installments)
                AddRow(invoice, installment.Id, installment.Description, installment.DueDate, outstanding[installment.Id]);
        }

        return rows.OrderBy(r => r.DueDate).ThenBy(r => r.InvoiceNumber).ToList();

        void AddRow(SalesInvoice invoice, Guid? scheduleId, string? term, DateTime dueDate, decimal outstanding)
        {
            outstanding = Math.Round(outstanding, 2);
            if (outstanding <= 0m || dueDate.Date >= date)
                return;
            rows.Add(new OverduePaymentRow(
                invoice.Id,
                invoice.InvoiceNumber,
                invoice.CustomerId,
                invoice.CurrencyCode,
                invoice.ExchangeRate > 0m ? invoice.ExchangeRate : 1m,
                scheduleId,
                term,
                dueDate,
                outstanding,
                (date - dueDate.Date).Days,
                DunningManager.FindPaidDunningDate(paidDates, invoice.Id, scheduleId) ?? dueDate,
                DunningManager.CountEarlierNotices(earlier, invoice.Id, scheduleId) + 1));
        }
    }

    /// <summary>
    /// Builds one unsaved draft for rows of one customer and currency. Charges come from the company's default
    /// Dunning Type unless given; without a default type a notice carries no charges.
    /// </summary>
    /// <param name="dunningFee">Fee in company currency, replacing the fee of the type.</param>
    public async Task<Dunning> BuildAsync(
        Guid companyId,
        DateTime postingDate,
        IReadOnlyList<OverduePaymentRow> rows,
        Guid? tenantId,
        decimal? dunningFee = null,
        decimal? rateOfInterest = null)
    {
        var first = rows[0];
        var customer = await _customerRepository.FindAsync(first.CustomerId);
        var company = await _companyRepository.FindAsync(companyId);
        var type = await FindDefaultTypeAsync(companyId);

        var dunning = new Dunning(GuidGenerator.Create(), companyId, first.CustomerId, postingDate.Date, 1, tenantId)
        {
            CustomerName = customer?.Name,
            DunningTypeId = type?.Id,
            Currency = first.Currency,
            ConversionRate = first.ExchangeRate,
            DunningFee = ToDocumentCurrency(dunningFee ?? type?.DunningFee ?? 0m, first.ExchangeRate),
            IncomeAccountId = type?.IncomeAccountId ?? company?.DefaultIncomeAccountId,
            CostCenterId = type?.CostCenterId,
        };
        foreach (var row in rows)
            dunning.AddOverduePayment(
                row.SalesInvoiceId, row.Outstanding, row.DueDate, row.OverdueDays, row.PaymentScheduleId);

        var byPayment = rows.ToDictionary(r => (r.SalesInvoiceId, r.PaymentScheduleId));
        dunning.ApplyInterest(
            rateOfInterest ?? type?.RateOfInterest ?? 0m,
            p => byPayment[(p.SalesInvoiceId, p.PaymentScheduleId)].InterestFrom);
        dunning.ApplyLevels(p => byPayment[(p.SalesInvoiceId, p.PaymentScheduleId)].DunningLevel - 1);

        var letter = DunningLetterRenderer.Render(type, null, dunning, company?.Name);
        dunning.Language = letter?.Language;
        dunning.BodyText = letter?.BodyText;
        dunning.ClosingText = letter?.ClosingText;
        return dunning;
    }

    /// <summary>
    /// Groups everything overdue in a company by customer and currency, one group per notice to build. With
    /// <paramref name="skipOpenNotices"/>, payments on a draft or an unresolved notice are left out.
    /// </summary>
    public async Task<List<IReadOnlyList<OverduePaymentRow>>> GroupOverduePaymentsAsync(
        Guid companyId, DateTime postingDate, bool skipOpenNotices)
    {
        var rows = await GetOverduePaymentsAsync(companyId, postingDate);
        if (skipOpenNotices && rows.Count > 0)
        {
            var open = (await _dunningRepository.GetQueryableAsync())
                .Where(d => d.CompanyId == companyId
                    && (d.Status == DocumentStatus.Draft || d.Status == DocumentStatus.Submitted))
                .ToList()
                .SelectMany(d => d.OverduePayments)
                .ToLookup(p => p.SalesInvoiceId, p => p.PaymentScheduleId);
            rows = rows
                .Where(r => !open[r.SalesInvoiceId].Any(s => s == null || s == r.PaymentScheduleId))
                .ToList();
        }

        return rows
            .GroupBy(r => (r.CustomerId, r.Currency))
            .Select(g => (IReadOnlyList<OverduePaymentRow>)g.ToList())
            .ToList();
    }

    public async Task<DunningType?> FindDefaultTypeAsync(Guid companyId)
        => (await _dunningTypeRepository.GetQueryableAsync())
            .FirstOrDefault(t => t.CompanyId == companyId && t.IsDefault);

    /// <summary>Dunning Type fees are kept in company currency, notices in the invoice currency.</summary>
    public static decimal ToDocumentCurrency(decimal companyAmount, decimal conversionRate)
        => conversionRate > 0m ? Math.Round(companyAmount / conversionRate, 2) : companyAmount;
}
