using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Sales.Entities;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Sales;

/// <summary>
/// Builds a customer's statement of accounts and emails it, for the Statement of Accounts page
/// and the scheduled statement run. Not an application service: the scheduled run has no user,
/// so callers check permissions themselves.
/// Per ERPNext: process_statement_of_accounts.send_emails, which covers customers only.
/// </summary>
public class StatementEmailSender : ITransientDependency
{
    private readonly IRepository<SalesInvoice, Guid> _invoiceRepository;
    private readonly IRepository<PaymentEntry, Guid> _paymentRepository;
    private readonly DocumentEmailService _emailService;

    public StatementEmailSender(
        IRepository<SalesInvoice, Guid> invoiceRepository,
        IRepository<PaymentEntry, Guid> paymentRepository,
        DocumentEmailService emailService)
    {
        _invoiceRepository = invoiceRepository;
        _paymentRepository = paymentRepository;
        _emailService = emailService;
    }

    /// <param name="extraVariables">Template variables on top of the statement's own.</param>
    /// <param name="skipIfEmpty">Send nothing when there is no balance and no entry to report.</param>
    /// <returns>False when nothing was sent: the mail server refused the message, or it was skipped as empty.</returns>
    public async Task<bool> SendAsync(Company company, Customer customer, DateTime fromDate, DateTime toDate,
        string recipientEmail, string[]? ccEmails = null, bool attachPdf = true,
        IReadOnlyDictionary<string, string>? extraVariables = null, bool skipIfEmpty = false)
    {
        var statement = await StatementOfAccountsAppService.BuildCustomerStatementAsync(
            _invoiceRepository, _paymentRepository, customer.Id, company.Id, fromDate, toDate);
        if (skipIfEmpty && statement.OpeningBalance == 0 && statement.Entries.Count == 0)
            return false;

        var variables = new Dictionary<string, string>
        {
            ["company_name"] = company.Name,
            ["customer_name"] = customer.Name,
            ["party_name"] = customer.Name,
            ["from_date"] = fromDate.ToString("dd/MM/yyyy"),
            ["to_date"] = toDate.ToString("dd/MM/yyyy"),
            ["opening_balance"] = $"{company.CurrencyCode} {statement.OpeningBalance:N2}",
            ["closing_balance"] = $"{company.CurrencyCode} {statement.ClosingBalance:N2}",
        };
        foreach (var (key, value) in extraVariables ?? new Dictionary<string, string>())
            variables[key] = value;

        return await _emailService.SendStatementEmailAsync(new SendStatementEmailInput
        {
            RecipientEmail = recipientEmail,
            CcEmails = ccEmails,
            Variables = variables,
            PdfData = attachPdf ? ToPdfData(company, customer, statement) : null,
        });
    }

    private static StatementPdfData ToPdfData(Company company, Customer customer, StatementOfAccountsDto statement) => new()
    {
        CompanyName = company.Name,
        CompanyTin = company.TaxId,
        CompanyAddress = company.Address,
        CompanyPhone = company.Phone,
        CustomerName = customer.Name,
        CustomerTin = customer.Tin,
        CustomerAddress = customer.Address,
        FromDate = statement.FromDate,
        ToDate = statement.ToDate,
        Currency = company.CurrencyCode, // statement amounts are in company currency
        OpeningBalance = statement.OpeningBalance,
        TotalDebit = statement.TotalDebit,
        TotalCredit = statement.TotalCredit,
        ClosingBalance = statement.ClosingBalance,
        Entries = statement.Entries.Select(e => new StatementPdfEntry
        {
            Date = e.Date,
            DocumentType = e.DocumentType,
            DocumentNumber = e.DocumentNumber,
            Debit = e.DebitAmount,
            Credit = e.CreditAmount,
            Balance = e.RunningBalance,
        }).ToList(),
    };
}
