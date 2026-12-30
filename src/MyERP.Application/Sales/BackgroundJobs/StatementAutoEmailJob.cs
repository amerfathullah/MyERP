using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Sales.Entities;
using Volo.Abp.BackgroundJobs;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.MultiTenancy;
using Volo.Abp.Uow;

namespace MyERP.Sales.BackgroundJobs;

/// <summary>
/// Emails a statement of accounts to the customers of one company that opted in
/// (<see cref="Customer.StatementFrequency"/>) and have one due.
/// Per ERPNext: process_statement_of_accounts.send_auto_email.
/// </summary>
public class StatementAutoEmailJob : AsyncBackgroundJob<StatementAutoEmailJobArgs>, ITransientDependency
{
    private readonly IRepository<Customer, Guid> _customerRepository;
    private readonly IRepository<SalesInvoice, Guid> _invoiceRepository;
    private readonly IRepository<Company, Guid> _companyRepository;
    private readonly StatementEmailSender _statementSender;
    private readonly IUnitOfWorkManager _unitOfWorkManager;
    private readonly ILogger<StatementAutoEmailJob> _logger;

    public StatementAutoEmailJob(
        IRepository<Customer, Guid> customerRepository,
        IRepository<SalesInvoice, Guid> invoiceRepository,
        IRepository<Company, Guid> companyRepository,
        StatementEmailSender statementSender,
        IUnitOfWorkManager unitOfWorkManager,
        ILogger<StatementAutoEmailJob> logger)
    {
        _customerRepository = customerRepository;
        _invoiceRepository = invoiceRepository;
        _companyRepository = companyRepository;
        _statementSender = statementSender;
        _unitOfWorkManager = unitOfWorkManager;
        _logger = logger;
    }

    public override async Task ExecuteAsync(StatementAutoEmailJobArgs args)
    {
        var asOfDate = (args.AsOfDate ?? MalaysiaTime.Now).Date;
        var company = await _companyRepository.FindAsync(args.CompanyId);
        if (company is not { IsActive: true }) return;

        List<Guid> customerIds;
        using (var uow = _unitOfWorkManager.Begin(requiresNew: true))
        {
            customerIds = (await _customerRepository.GetQueryableAsync())
                .Where(c => c.CompanyId == args.CompanyId && c.IsActive && c.StatementFrequency != null)
                .Select(c => c.Id)
                .ToList();
            await uow.CompleteAsync();
        }

        var sentCount = 0;
        foreach (var customerId in customerIds)
        {
            try
            {
                if (await SendIfDueAsync(company, customerId, asOfDate))
                    sentCount++;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "StatementAutoEmailJob: Failed to send statement email to customer {CustomerId}", customerId);
            }
        }

        _logger.LogInformation("StatementAutoEmailJob: Sent {SentCount} customer statement emails for company {CompanyId} as of {Date}",
            sentCount, args.CompanyId, asOfDate);
    }

    /// <summary>
    /// Each customer has a transaction of their own, so a failure cannot undo the record of statements that
    /// already went out. The date is saved before sending: a second run of this job then waits on the row and
    /// fails on its concurrency stamp instead of sending the same statement again.
    /// </summary>
    private async Task<bool> SendIfDueAsync(Company company, Guid customerId, DateTime asOfDate)
    {
        using var uow = _unitOfWorkManager.Begin(requiresNew: true, isTransactional: true);

        var customer = await _customerRepository.GetAsync(customerId);
        var statementDate = customer.GetDueStatementDate(asOfDate);
        if (statementDate == null || string.IsNullOrWhiteSpace(customer.Email))
            return false;

        var previousDate = customer.LastStatementDate;
        customer.LastStatementDate = statementDate;
        await _customerRepository.UpdateAsync(customer, autoSave: true);

        // The email service logs why a send failed
        var sent = await SendAsync(company, customer, statementDate.Value);
        if (!sent)
        {
            customer.LastStatementDate = previousDate;
            await _customerRepository.UpdateAsync(customer, autoSave: true);
        }

        await uow.CompleteAsync();
        return sent;
    }

    private async Task<bool> SendAsync(Company company, Customer customer, DateTime statementDate)
    {
        var nextDay = statementDate.AddDays(1);
        var openInvoices = (await _invoiceRepository.GetQueryableAsync())
            .Where(i => i.CompanyId == company.Id &&
                        i.CustomerId == customer.Id &&
                        i.Status == DocumentStatus.Posted &&
                        !i.IsReturn &&
                        i.IssueDate < nextDay &&
                        (i.GrandTotal - i.AmountPaid - i.WriteOffAmount - i.TotalAdvance - i.LoyaltyRedemptionAmount) > 0)
            .ToList();
        var totalOutstanding = openInvoices.Sum(i => i.OutstandingAmount * (i.ExchangeRate > 0 ? i.ExchangeRate : 1m));

        // One month like ERPNext's default filter_duration, or the whole quarter so no entries are left out
        var months = customer.StatementFrequency == StatementFrequency.Quarterly ? 3 : 1;

        return await _statementSender.SendAsync(company, customer, statementDate.AddMonths(-months), statementDate, customer.Email!,
            extraVariables: new Dictionary<string, string>
            {
                ["total_outstanding"] = totalOutstanding.ToString("N2"),
                ["invoice_count"] = openInvoices.Count.ToString(),
                ["as_of_date"] = statementDate.ToString("yyyy-MM-dd"),
            },
            skipIfEmpty: true);
    }
}

public class StatementAutoEmailJobArgs : IMultiTenant
{
    public Guid CompanyId { get; set; }
    public Guid? TenantId { get; set; }
    public DateTime? AsOfDate { get; set; }
}
