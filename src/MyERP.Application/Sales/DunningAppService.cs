using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Sales.Entities;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Accounting.DomainServices;
using MyERP.Permissions;
using MyERP.Shared;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Logging;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Sales;

[Authorize(MyERPPermissions.Dunnings.Default)]
public class DunningAppService : ApplicationService, IDunningAppService
{
    private readonly IRepository<Dunning, Guid> _repository;
    private readonly MyERP.Sales.DomainServices.DunningManager _dunningManager;

    public DunningAppService(
        IRepository<Dunning, Guid> repository,
        MyERP.Sales.DomainServices.DunningManager dunningManager)
    {
        _repository = repository;
        _dunningManager = dunningManager;
    }

    public async Task<PagedResultDto<DunningDto>> GetListAsync(CompanyFilteredPagedRequestDto input)
    {
        var query = (await _repository.WithDetailsAsync()).AsQueryable();

        if (input.CompanyId.HasValue)
            query = query.Where(x => x.CompanyId == input.CompanyId.Value);

        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var filter = input.Filter;
            query = query.Where(x => x.CustomerName != null && x.CustomerName.Contains(filter));
        }

        if (!string.IsNullOrWhiteSpace(input.Status) && Enum.TryParse<DocumentStatus>(input.Status, true, out var status))
            query = query.Where(x => x.Status == status);

        if (input.FromDate.HasValue)
            query = query.Where(x => x.PostingDate >= input.FromDate.Value.Date);

        if (input.ToDate.HasValue)
            query = query.Where(x => x.PostingDate < input.ToDate.Value.Date.AddDays(1));

        var totalCount = query.Count();
        var items = query.OrderByDescending(d => d.PostingDate)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();
        return new PagedResultDto<DunningDto>(totalCount, items.Select(ObjectMapper.Map<Dunning, DunningDto>).ToList());
    }

    public async Task<DunningDto> GetAsync(Guid id)
    {
        var d = (await _repository.WithDetailsAsync()).First(x => x.Id == id);
        var dto = ObjectMapper.Map<Dunning, DunningDto>(d);

        if (d.OverduePayments.Any())
        {
            var invoiceIds = d.OverduePayments.Select(p => p.SalesInvoiceId).ToList();
            var invoiceRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesInvoice, Guid>>();
            var invoiceNumbers = (await invoiceRepo.GetQueryableAsync())
                .Where(si => invoiceIds.Contains(si.Id))
                .Select(si => new { si.Id, si.InvoiceNumber })
                .ToDictionary(si => si.Id, si => si.InvoiceNumber);
            foreach (var row in dto.OverduePayments)
                row.InvoiceNumber = invoiceNumbers.GetValueOrDefault(row.SalesInvoiceId);
            dto.OverduePayments = dto.OverduePayments.OrderByDescending(p => p.OverdueDays).ToList();
        }
        dto.DunningTypeName = (await FindTypeAsync(d.DunningTypeId))?.DunningTypeName;

        return dto;
    }

    /// <summary>Overdue invoices and installments of a customer that can go on a notice.</summary>
    public async Task<List<OverduePaymentLookupDto>> GetOverduePaymentsAsync(GetOverduePaymentsInput input)
    {
        var draftService = LazyServiceProvider.LazyGetRequiredService<DomainServices.DunningDraftService>();
        var rows = await draftService.GetOverduePaymentsAsync(
            input.CompanyId, input.PostingDate, input.CustomerId, excludeDunningId: input.DunningId);
        return rows.Select(r => new OverduePaymentLookupDto
        {
            SalesInvoiceId = r.SalesInvoiceId,
            PaymentScheduleId = r.PaymentScheduleId,
            InvoiceNumber = r.InvoiceNumber,
            PaymentTerm = r.PaymentTerm,
            Currency = r.Currency,
            ExchangeRate = r.ExchangeRate,
            DueDate = r.DueDate,
            OutstandingAmount = r.Outstanding,
            OverdueDays = r.OverdueDays,
            InterestFrom = r.InterestFrom,
            DunningLevel = r.DunningLevel,
        }).ToList();
    }

    [Authorize(MyERPPermissions.Dunnings.Create)]
    public async Task<DunningDto> CreateAsync(CreateDunningDto input)
    {
        var d = new Dunning(GuidGenerator.Create(), input.CompanyId, input.CustomerId,
            input.PostingDate, 1, CurrentTenant.Id);
        await ApplyAsync(d, input);
        await _repository.InsertAsync(d);
        await LogAsync(d, "Created", "Draft", "Draft",
            $"Dunning level {d.DunningLevel} created for customer {d.CustomerName}");
        return ObjectMapper.Map<Dunning, DunningDto>(d);
    }

    [Authorize(MyERPPermissions.Dunnings.Edit)]
    public async Task<DunningDto> UpdateAsync(Guid id, UpdateDunningDto input)
    {
        var d = (await _repository.WithDetailsAsync()).First(x => x.Id == id);
        if (d.Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("reason", "Only a draft Dunning can be changed");
        if (input.CompanyId != d.CompanyId)
            throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("detail", "The company of a Dunning cannot be changed.");

        await ApplyAsync(d, input);
        await _repository.UpdateAsync(d);
        await LogAsync(d, "Updated", "Draft", "Draft",
            $"Dunning level {d.DunningLevel} updated for customer {d.CustomerName}");
        return ObjectMapper.Map<Dunning, DunningDto>(d);
    }

    [Authorize(MyERPPermissions.Dunnings.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        var d = await _repository.GetAsync(id);
        if (d.Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("reason", "Only a draft Dunning can be deleted. Cancel a submitted one instead");
        await _repository.DeleteAsync(d);
    }

    /// <summary>
    /// Fills a draft from user input. Levels, overdue days and interest are worked out here, whatever was sent.
    /// </summary>
    private async Task ApplyAsync(Dunning d, CreateDunningDto input)
    {
        // Company-restriction check on the customer this dunning is issued to — every other
        // transaction AppService referencing a company-restricted master wires this in.
        var companyRestriction = LazyServiceProvider.LazyGetRequiredService<CompanyRestrictionValidationService>();
        await companyRestriction.ValidateTransactionCompanyAsync(
            "Dunning", input.CompanyId, customerIds: new[] { input.CustomerId });

        var invoices = await ValidateOverduePaymentsAsync(
            input.CompanyId, input.CustomerId, input.Currency, input.PostingDate, input.OverduePayments);

        var type = await FindTypeAsync(input.DunningTypeId);
        if (type != null && type.CompanyId != input.CompanyId)
            throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("detail", $"Dunning Type {type.DunningTypeName} belongs to a different company.");
        var incomeAccountId = input.IncomeAccountId ?? type?.IncomeAccountId;
        var costCenterId = input.CostCenterId ?? type?.CostCenterId;
        await ValidateDunningIncomeAccountAsync(input.CompanyId, incomeAccountId);
        await ValidateCostCenterAsync(input.CompanyId, costCenterId);

        var company = await FindCompanyAsync(input.CompanyId);
        var previousLetter = DomainServices.DunningLetterRenderer.Render(
            await FindTypeAsync(d.DunningTypeId), d.Language, d, company?.Name);
        // Text the user left as the template gave it is rendered again, so amounts and dates stay right.
        var bodyText = input.BodyText == previousLetter?.BodyText ? null : input.BodyText;
        var closingText = input.ClosingText == previousLetter?.ClosingText ? null : input.ClosingText;

        var firstInvoice = input.OverduePayments.Length > 0
            ? invoices.GetValueOrDefault(input.OverduePayments[0].SalesInvoiceId)
            : null;
        d.CustomerId = input.CustomerId;
        d.CustomerName = !string.IsNullOrWhiteSpace(input.CustomerName)
            ? input.CustomerName
            : (await LazyServiceProvider.LazyGetRequiredService<IRepository<Customer, Guid>>()
                .FindAsync(input.CustomerId))?.Name;
        d.PostingDate = input.PostingDate;
        d.DunningTypeId = type?.Id;
        d.IncomeAccountId = incomeAccountId;
        d.CostCenterId = costCenterId;
        d.Currency = !string.IsNullOrWhiteSpace(input.Currency)
            ? input.Currency.Trim()
            : (!string.IsNullOrWhiteSpace(firstInvoice?.CurrencyCode)
                ? firstInvoice.CurrencyCode
                : (company?.CurrencyCode ?? "MYR"));
        d.ConversionRate = input.ConversionRate
            ?? (firstInvoice != null && firstInvoice.ExchangeRate > 0m ? firstInvoice.ExchangeRate : 1m);
        d.DunningFee = input.DunningFee
            ?? DomainServices.DunningDraftService.ToDocumentCurrency(type?.DunningFee ?? 0m, d.ConversionRate);

        d.ClearOverduePayments();
        foreach (var p in input.OverduePayments)
            d.AddOverduePayment(p.SalesInvoiceId, p.OutstandingAmount, p.DueDate,
                (input.PostingDate.Date - p.DueDate.Date).Days, p.PaymentScheduleId);

        // Per ERPNext PR #71704 (commit 9327070cec): charge interest only for days after the last paid dunning.
        var rate = input.InterestRatePerAnnum ?? type?.RateOfInterest ?? 0m;
        var paidDates = rate > 0m && input.OverduePayments.Length > 0
            ? await _dunningManager.GetPaidDunningDatesAsync(
                input.OverduePayments.Select(p => p.SalesInvoiceId), input.CompanyId, d.Id)
            : new Dictionary<(Guid SalesInvoiceId, Guid? PaymentScheduleId), DateTime>();
        d.ApplyInterest(rate, row => DomainServices.DunningManager.FindPaidDunningDate(
            paidDates, row.SalesInvoiceId, row.PaymentScheduleId));
        if (input.InterestAmount > 0m)
            d.InterestAmount = Math.Round(input.InterestAmount, 2);

        await _dunningManager.ApplyLevelsAsync(d);

        var letter = DomainServices.DunningLetterRenderer.Render(type, input.Language, d, company?.Name);
        d.Language = letter?.Language ?? input.Language;
        d.BodyText = string.IsNullOrWhiteSpace(bodyText) ? letter?.BodyText : bodyText;
        d.ClosingText = string.IsNullOrWhiteSpace(closingText) ? letter?.ClosingText : closingText;
    }

    /// <summary>
    /// Rows are client-supplied, so each one is checked against the live invoice: right customer, company and
    /// currency, really overdue, and no more than what is still owed.
    /// </summary>
    private async Task<Dictionary<Guid, SalesInvoice>> ValidateOverduePaymentsAsync(
        Guid companyId, Guid customerId, string? currency, DateTime postingDate, CreateDunningOverdueDto[] rows)
    {
        if (rows.Length == 0)
            return new Dictionary<Guid, SalesInvoice>();

        var siRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesInvoice, Guid>>();
        var invoiceIds = rows.Select(p => p.SalesInvoiceId).Distinct().ToArray();
        var invoices = (await siRepo.GetQueryableAsync())
            .Where(si => invoiceIds.Contains(si.Id))
            .ToDictionary(si => si.Id);

        var schedRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PaymentScheduleEntry, Guid>>();
        var schedules = (await schedRepo.GetQueryableAsync())
            .Where(s => s.ParentType == "SalesInvoice" && invoiceIds.Contains(s.ParentId))
            .ToList()
            .ToLookup(s => s.ParentId);

        var seenReferences = new HashSet<(Guid InvoiceId, Guid? ScheduleId)>();
        var invoiceOutstanding = new Dictionary<Guid, decimal>();
        string? expectedInvoiceCurrency = !string.IsNullOrWhiteSpace(currency) ? currency.Trim() : null;

        foreach (var p in rows)
        {
            if (!invoices.TryGetValue(p.SalesInvoiceId, out var invoice))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Sales Invoice {p.SalesInvoiceId} does not exist.");
            }
            if (invoice.CustomerId != customerId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Sales Invoice {invoice.InvoiceNumber} does not belong to the selected customer.");
            }
            if (invoice.IsReturn)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Sales Invoice {invoice.InvoiceNumber} is a credit note.");
            }
            if (invoice.CompanyId != companyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Sales Invoice {invoice.InvoiceNumber} belongs to a different company.");
            }
            // Per ERPNext dunning.py validate_same_currency: all referenced invoices must share one currency
            var rowCurrency = !string.IsNullOrWhiteSpace(invoice.CurrencyCode) ? invoice.CurrencyCode.Trim() : "MYR";
            if (expectedInvoiceCurrency == null)
            {
                expectedInvoiceCurrency = rowCurrency;
            }
            else if (!string.Equals(expectedInvoiceCurrency, rowCurrency, StringComparison.OrdinalIgnoreCase))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Sales Invoice {invoice.InvoiceNumber} currency ({rowCurrency}) does not match Dunning currency ({expectedInvoiceCurrency}).");
            }
            if (invoice.Status != DocumentStatus.Submitted && invoice.Status != DocumentStatus.Posted)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Sales Invoice {invoice.InvoiceNumber} must be submitted.");
            }
            // Per ERPNext commit 18e651d89e: payment must be overdue on Dunning Posting Date
            if (p.DueDate.Date >= postingDate.Date)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Payment for invoice {invoice.InvoiceNumber} must be overdue on the Dunning Posting Date.");
            }

            // PR #63608 / commit 480a9faeb6: prevent duplicate references across (InvoiceId, ScheduleId)
            if (!seenReferences.Add((p.SalesInvoiceId, p.PaymentScheduleId)))
            {
                var refType = p.PaymentScheduleId.HasValue ? "Payment Schedule" : "Sales Invoice";
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"{refType} is already included in this Dunning.");
            }

            var installments = schedules[p.SalesInvoiceId].ToList();
            if (p.PaymentScheduleId.HasValue || installments.Count > 0)
            {
                var installment = installments.FirstOrDefault(s => s.Id == p.PaymentScheduleId)
                    ?? throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Payment Schedule must belong to Sales Invoice {invoice.InvoiceNumber}.");
                if (p.DueDate.Date != installment.DueDate.Date)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", "Due Date must match the Payment Schedule.");
                }

                // PR #64585 / commits d38249cba3 & 0c2c14c3ab:
                // Use live recalculated installment balance after partial payments
                var liveOutstanding = DomainServices.DunningManager.GetPaymentScheduleOutstanding(
                    invoice, installments, invoice.CurrencyCode)[installment.Id];
                if (p.OutstandingAmount > liveOutstanding + 0.01m)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Row for invoice {invoice.InvoiceNumber}: Outstanding must be positive and cannot exceed the unpaid invoice or installment amount.");
                }
            }
            else if (invoice.DueDate.HasValue && p.DueDate.Date != invoice.DueDate.Value.Date)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Due Date must match the Sales Invoice.");
            }

            invoiceOutstanding[p.SalesInvoiceId] = invoiceOutstanding.GetValueOrDefault(p.SalesInvoiceId) + p.OutstandingAmount;
            // Per ERPNext commit 18e651d89e: outstanding must be positive and cannot exceed unpaid invoice amount
            if (p.OutstandingAmount <= 0 || invoiceOutstanding[p.SalesInvoiceId] > invoice.OutstandingAmount)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Row for invoice {invoice.InvoiceNumber}: Outstanding must be positive and cannot exceed unpaid invoice amount.");
            }
        }

        return invoices;
    }

    /// <summary>
    /// Creates a draft Dunning from an overdue Sales Invoice with the company's default Dunning Type
    /// (sales_invoice/mapper.py: create_dunning).
    /// </summary>
    [Authorize(MyERPPermissions.Dunnings.Create)]
    public async Task<DunningDto> CreateFromSalesInvoiceAsync(Guid salesInvoiceId, List<Guid>? paymentScheduleIds = null)
    {
        var siRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesInvoice, Guid>>();
        var si = await siRepo.GetAsync(salesInvoiceId, includeDetails: true);

        if (si.Status != DocumentStatus.Submitted && si.Status != DocumentStatus.Posted)
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustBeSubmittedForConversion);

        if (si.IsReturn)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Cannot create Dunning for a Credit Note / Return Sales Invoice.");
        }
        if (si.OutstandingAmount <= 0.01m)
            throw new BusinessException(MyERPDomainErrorCodes.InvoiceAlreadySettled);

        var today = MalaysiaTime.Today;
        var draftService = LazyServiceProvider.LazyGetRequiredService<DomainServices.DunningDraftService>();
        var rows = await draftService.GetOverduePaymentsAsync(si.CompanyId, today, salesInvoiceId: si.Id);
        if (paymentScheduleIds is { Count: > 0 })
            rows = rows.Where(r => r.PaymentScheduleId.HasValue
                && paymentScheduleIds.Contains(r.PaymentScheduleId.Value)).ToList();
        if (rows.Count == 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "There are no overdue payments to include in this Dunning.");
        }

        var d = await draftService.BuildAsync(si.CompanyId, today, rows, CurrentTenant.Id);
        await _repository.InsertAsync(d);
        await LogAsync(d, "Created", "Draft", "Draft",
            $"Dunning level {d.DunningLevel} created from Sales Invoice {si.InvoiceNumber}");
        return ObjectMapper.Map<Dunning, DunningDto>(d);
    }

    /// <summary>
    /// Submits the notice. Nothing is booked here: the payment entry credits fee and interest to income when
    /// they are collected (dunning.py). Booking them on submit as well would count the income twice.
    /// </summary>
    [Authorize(MyERPPermissions.Dunnings.Submit)]
    public async Task<DunningDto> SubmitAsync(Guid id)
    {
        var d = (await _repository.WithDetailsAsync()).First(x => x.Id == id);
        if (d.Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        var type = await FindTypeAsync(d.DunningTypeId);
        var company = await FindCompanyAsync(d.CompanyId);
        if (d.DunningAmount > 0 && !d.IncomeAccountId.HasValue)
            d.IncomeAccountId = type?.IncomeAccountId ?? company?.DefaultIncomeAccountId;
        d.ValidateIncomeAccount();

        // A draft can wait while its invoices are paid, so the rows are checked again.
        await ValidateOverduePaymentsAsync(d.CompanyId, d.CustomerId, d.Currency, d.PostingDate,
            d.OverduePayments.Select(p => new CreateDunningOverdueDto
            {
                SalesInvoiceId = p.SalesInvoiceId,
                PaymentScheduleId = p.PaymentScheduleId,
                OutstandingAmount = p.OutstandingAmount,
                DueDate = p.DueDate,
            }).ToArray());

        // Another notice may have gone out since the draft was made.
        var draftLetter = DomainServices.DunningLetterRenderer.Render(type, d.Language, d, company?.Name);
        await _dunningManager.ApplyLevelsAsync(d);
        var letter = DomainServices.DunningLetterRenderer.Render(type, d.Language, d, company?.Name);
        if (string.IsNullOrWhiteSpace(d.BodyText) || d.BodyText == draftLetter?.BodyText)
            d.BodyText = letter?.BodyText;
        if (string.IsNullOrWhiteSpace(d.ClosingText) || d.ClosingText == draftLetter?.ClosingText)
            d.ClosingText = letter?.ClosingText;

        d.Submit(validateIncomeAccount: true);
        await _repository.UpdateAsync(d);
        await LogAsync(d, "Submitted", "Draft", "Submitted",
            $"Dunning level {d.DunningLevel} submitted for customer {d.CustomerName}");
        return ObjectMapper.Map<Dunning, DunningDto>(d);
    }

    /// <summary>Resolves the notice by hand, which waives any charges still unpaid.</summary>
    [Authorize(MyERPPermissions.Dunnings.Submit)]
    public async Task<DunningDto> ResolveAsync(Guid id)
    {
        var d = await _repository.GetAsync(id);
        d.Resolve();
        await _repository.UpdateAsync(d);
        await LogAsync(d, "Resolved", "Submitted", "Resolved",
            $"Dunning level {d.DunningLevel} resolved for customer {d.CustomerName}");
        return ObjectMapper.Map<Dunning, DunningDto>(d);
    }

    [Authorize(MyERPPermissions.Dunnings.Cancel)]
    public async Task<DunningDto> CancelAsync(Guid id)
    {
        var d = await _repository.GetAsync(id);

        // Per ERPNext PR #61620 (commits 58e9c6f8a8, 1662d7ba59):
        // Prevent cancelling Dunning if payments are linked to it. The linked payment must be cancelled first.
        var peTaxRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PaymentEntryTax, Guid>>();
        var peRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PaymentEntry, Guid>>();
        var peTaxQuery = await peTaxRepo.GetQueryableAsync();
        var peQuery = await peRepo.GetQueryableAsync();
        var linkedActivePeNumber = (from tax in peTaxQuery
                                    join p in peQuery on tax.PaymentEntryId equals p.Id
                                    where tax.DunningId == d.Id
                                        && (p.Status == DocumentStatus.Submitted || p.Status == DocumentStatus.Posted)
                                    select p.PaymentNumber).FirstOrDefault();
        if (linkedActivePeNumber != null)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Cannot cancel Dunning {d.Id} because active Payment Entry {linkedActivePeNumber} is linked to it. Cancel the payment entry first.");
        }

        d.Cancel();

        // Notices submitted before charges were booked on payment still carry their own journal.
        var orchestrator = LazyServiceProvider.LazyGetRequiredService<DocumentPostingOrchestrator>();
        await orchestrator.ReverseGlForDocumentAsync("Dunning", d.Id);

        await _repository.UpdateAsync(d);
        await LogAsync(d, "Cancelled", "Submitted", "Cancelled",
            $"Dunning level {d.DunningLevel} cancelled for customer {d.CustomerName}");
        return ObjectMapper.Map<Dunning, DunningDto>(d);
    }

    /// <summary>
    /// Drafts one notice per customer and currency for everything overdue. Customers that already have a draft
    /// are skipped. Charges come from the default Dunning Type unless given.
    /// </summary>
    [Authorize(MyERPPermissions.Dunnings.Create)]
    public async Task<AutoGenerateDunningsResultDto> AutoGenerateAsync(AutoGenerateDunningsDto input)
    {
        Check.NotDefaultOrNull<Guid>(input.CompanyId, nameof(input.CompanyId));

        var today = input.AsOfDate ?? MalaysiaTime.Today;
        var result = new AutoGenerateDunningsResultDto();
        var draftService = LazyServiceProvider.LazyGetRequiredService<DomainServices.DunningDraftService>();
        var groups = await draftService.GroupOverduePaymentsAsync(input.CompanyId, today, skipOpenNotices: false);
        if (groups.Count == 0)
            return result;

        var customersWithDraft = (await _repository.GetQueryableAsync())
            .Where(d => d.CompanyId == input.CompanyId && d.Status == DocumentStatus.Draft)
            .Select(d => d.CustomerId)
            .Distinct()
            .ToHashSet();
        result.CustomersScanned = groups.Select(rows => rows[0].CustomerId).Distinct().Count();
        result.SkippedCount = groups.Select(rows => rows[0].CustomerId).Distinct().Count(customersWithDraft.Contains);

        foreach (var rows in groups.Where(rows => !customersWithDraft.Contains(rows[0].CustomerId)))
        {
            try
            {
                await _repository.InsertAsync(await draftService.BuildAsync(
                    input.CompanyId, today, rows, CurrentTenant.Id,
                    input.DunningFeePerCustomer, input.InterestRatePerAnnum));
                result.CreatedCount++;
                result.TotalOverdueAmount += rows.Sum(r => Math.Round(r.Outstanding * r.ExchangeRate, 2));
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Failed to auto-generate dunning for customer {CustomerId}", rows[0].CustomerId);
                result.FailedCount++;
            }
        }

        return result;
    }

    /// <summary>
    /// Emails the notice: its letter text around a table of the payments still owed.
    /// </summary>
    [Authorize(MyERPPermissions.Dunnings.Submit)]
    public async Task SendDunningEmailAsync(Guid id, SendDunningEmailDto input)
    {
        var d = (await _repository.WithDetailsAsync()).First(x => x.Id == id);
        if (d.Status != DocumentStatus.Submitted)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("reason", "Dunning must be submitted before sending email");

        var customerRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Customer, Guid>>();
        var companyRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Company, Guid>>();
        var customer = await customerRepo.GetAsync(d.CustomerId);
        var company = await companyRepo.GetAsync(d.CompanyId);

        var recipientEmail = string.IsNullOrWhiteSpace(input.RecipientEmail) ? customer.Email : input.RecipientEmail;
        if (string.IsNullOrWhiteSpace(recipientEmail))
            throw new BusinessException(MyERPDomainErrorCodes.RecipientEmailRequired)
                .WithData("reason", "No email address for customer. Provide a recipient email.");

        var subject = $"Payment Reminder - Level {d.DunningLevel} - {company.Name}";
        var body = DomainServices.DunningEmailBuilder.Build(
            d, customer.Name, company.Name,
            (await GetUnpaidOverduePaymentsAsync(id))
                .Select(p => new DomainServices.DunningEmailRow(
                    p.InvoiceNumber ?? string.Empty, p.DueDate, p.OverdueDays, p.OutstandingAmount))
                .ToList());

        var emailService = LazyServiceProvider.LazyGetRequiredService<DocumentEmailService>();
        var ccEmails = string.IsNullOrWhiteSpace(input.Cc)
            ? null
            : input.Cc.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (!await emailService.SendCustomEmailAsync(recipientEmail, subject, body, ccEmails: ccEmails))
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"The email to {recipientEmail} could not be sent. Check the email settings.");

        d.MarkEmailSent(recipientEmail);
        await _repository.UpdateAsync(d);
    }

    private async Task<DunningType?> FindTypeAsync(Guid? dunningTypeId)
        => dunningTypeId.HasValue
            ? await LazyServiceProvider.LazyGetRequiredService<IRepository<DunningType, Guid>>()
                .FindAsync(dunningTypeId.Value)
            : null;

    private async Task<Company?> FindCompanyAsync(Guid companyId)
        => await LazyServiceProvider.LazyGetRequiredService<IRepository<Company, Guid>>().FindAsync(companyId);

    private async Task LogAsync(Dunning d, string action, string previousStatus, string newStatus, string description)
    {
        var activityLogRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<DocumentActivityLog, Guid>>();
        await activityLogRepo.InsertAsync(new DocumentActivityLog(GuidGenerator.Create(),
            "Dunning", d.Id, action, d.CompanyId,
            d.DunningLevel.ToString(), previousStatus, newStatus,
            CurrentUser.Id, description, d.TenantId));
    }

    public async Task<List<DunningOverduePaymentDto>> GetUnpaidOverduePaymentsAsync(Guid id, bool inAccountCurrency = false)
    {
        var d = (await _repository.WithDetailsAsync()).First(x => x.Id == id);
        if (!d.OverduePayments.Any())
            return new List<DunningOverduePaymentDto>();

        var companyRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Company, Guid>>();
        var company = await companyRepo.FindAsync(d.CompanyId);
        var companyCurrency = !string.IsNullOrWhiteSpace(company?.CurrencyCode) ? company.CurrencyCode : "MYR";

        var invoiceIds = d.OverduePayments.Select(p => p.SalesInvoiceId).Distinct().ToList();
        var invoiceRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesInvoice, Guid>>();
        var invoiceQuery = await invoiceRepo.GetQueryableAsync();
        var invoices = invoiceQuery
            .Where(si => invoiceIds.Contains(si.Id))
            .ToDictionary(si => si.Id);

        var schedRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PaymentScheduleEntry, Guid>>();
        var schedQuery = await schedRepo.GetQueryableAsync();
        var schedulesByInvoice = schedQuery
            .Where(s => s.ParentType == "SalesInvoice" && invoiceIds.Contains(s.ParentId))
            .ToList()
            .GroupBy(s => s.ParentId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<PaymentScheduleEntry>)g.ToList());

        var accountIds = invoices.Values
            .Where(si => si.DebitToAccountId != Guid.Empty)
            .Select(si => si.DebitToAccountId)
            .Distinct()
            .ToList();
        var accountRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Account, Guid>>();
        var accountQuery = await accountRepo.GetQueryableAsync();
        var accountCurrencies = accountIds.Count > 0
            ? accountQuery.Where(a => accountIds.Contains(a.Id))
                .Select(a => new { a.Id, a.Currency })
                .ToDictionary(a => a.Id, a => a.Currency)
            : new Dictionary<Guid, string?>();

        var customerRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Customer, Guid>>();
        var customer = await customerRepo.FindAsync(d.CustomerId);
        string? defaultPartyCurrency = null;
        var defaultPartyAccountId = customer?.DefaultReceivableAccountId ?? company?.DefaultReceivableAccountId;
        if (defaultPartyAccountId.HasValue && defaultPartyAccountId.Value != Guid.Empty)
        {
            var defaultAcc = await accountRepo.FindAsync(defaultPartyAccountId.Value);
            defaultPartyCurrency = defaultAcc?.Currency;
        }

        var result = new List<DunningOverduePaymentDto>();
        foreach (var row in d.OverduePayments)
        {
            if (!invoices.TryGetValue(row.SalesInvoiceId, out var si))
                continue;
            if (si.Status == DocumentStatus.Draft || si.Status == DocumentStatus.Cancelled)
                continue;

            var partyAccountCurrency = (si.DebitToAccountId != Guid.Empty
                    && accountCurrencies.TryGetValue(si.DebitToAccountId, out var accCurr)
                    && !string.IsNullOrWhiteSpace(accCurr))
                ? accCurr
                : (!string.IsNullOrWhiteSpace(defaultPartyCurrency) ? defaultPartyCurrency : companyCurrency);

            var invSchedules = schedulesByInvoice.GetValueOrDefault(si.Id, Array.Empty<PaymentScheduleEntry>());
            var currentOutstanding = DomainServices.DunningManager.GetCurrentOverdueOutstanding(
                row, si, invSchedules, partyAccountCurrency, inAccountCurrency);

            if (currentOutstanding > 0m)
            {
                result.Add(new DunningOverduePaymentDto
                {
                    SalesInvoiceId = row.SalesInvoiceId,
                    PaymentScheduleId = row.PaymentScheduleId,
                    InvoiceNumber = si.InvoiceNumber,
                    OutstandingAmount = currentOutstanding,
                    DueDate = row.DueDate,
                    OverdueDays = row.OverdueDays,
                    InterestFrom = row.InterestFrom,
                    InterestAmount = row.InterestAmount,
                    DunningLevel = row.DunningLevel,
                });
            }
        }

        return result;
    }

    private async Task ValidateDunningIncomeAccountAsync(Guid companyId, Guid? incomeAccountId)
    {
        if (!incomeAccountId.HasValue || incomeAccountId.Value == Guid.Empty || LazyServiceProvider == null)
            return;

        var accountRepo = LazyServiceProvider.LazyGetService<IRepository<Accounting.Entities.Account, Guid>>();
        if (accountRepo == null)
            return;

        var account = await accountRepo.FindAsync(incomeAccountId.Value)
            ?? (await accountRepo.GetQueryableAsync())?.FirstOrDefault(a => a.Id == incomeAccountId.Value);
        if (account == null)
            return;

        if (companyId != Guid.Empty && account.CompanyId != Guid.Empty && account.CompanyId != companyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("accountCompany", account.CompanyId)
                .WithData("dunningCompany", companyId);
        }
        if (account.IsGroup)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AccountIsGroup)
                .WithData("accountCode", account.AccountCode)
                .WithData("accountName", account.AccountName);
        }
    }

    private async Task ValidateCostCenterAsync(Guid companyId, Guid? costCenterId)
    {
        if (!costCenterId.HasValue || costCenterId.Value == Guid.Empty || LazyServiceProvider == null)
            return;

        var ccRepo = LazyServiceProvider.LazyGetService<IRepository<MyERP.Accounting.Entities.CostCenter, Guid>>();
        if (ccRepo == null)
            return;

        var cc = await ccRepo.FindAsync(costCenterId.Value)
            ?? (await ccRepo.GetQueryableAsync())?.FirstOrDefault(c => c.Id == costCenterId.Value);
        if (cc == null)
            return;

        if (companyId != Guid.Empty && cc.CompanyId != Guid.Empty && cc.CompanyId != companyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("costCenterCompany", cc.CompanyId)
                .WithData("dunningCompany", companyId);
        }
        if (cc.IsGroup)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Cost Center '{cc.Name}' cannot be a group.");
        }
    }
}

