using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Permissions;
using MyERP.Sales.Entities;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Accounting;

[Authorize(MyERPPermissions.InvoiceDiscounting.Default)]
public class InvoiceDiscountingAppService : ApplicationService, IInvoiceDiscountingAppService
{
    private readonly InvoiceDiscountingService _service;
    private readonly IRepository<InvoiceDiscounting, Guid> _repository;
    private readonly IRepository<JournalEntry, Guid> _journalEntryRepository;
    private readonly IRepository<FiscalYear, Guid> _fiscalYearRepository;
    private readonly IRepository<SalesInvoice, Guid> _salesInvoiceRepository;
    private readonly IRepository<Customer, Guid> _customerRepository;
    private readonly DocumentPostingOrchestrator _postingOrchestrator;

    public InvoiceDiscountingAppService(
        InvoiceDiscountingService service,
        IRepository<InvoiceDiscounting, Guid> repository,
        IRepository<JournalEntry, Guid> journalEntryRepository,
        IRepository<FiscalYear, Guid> fiscalYearRepository,
        IRepository<SalesInvoice, Guid> salesInvoiceRepository,
        IRepository<Customer, Guid> customerRepository,
        DocumentPostingOrchestrator postingOrchestrator)
    {
        _service = service;
        _repository = repository;
        _journalEntryRepository = journalEntryRepository;
        _fiscalYearRepository = fiscalYearRepository;
        _salesInvoiceRepository = salesInvoiceRepository;
        _customerRepository = customerRepository;
        _postingOrchestrator = postingOrchestrator;
    }

    public async Task<PagedResultDto<InvoiceDiscountingDto>> GetListAsync(PagedAndSortedResultRequestDto input, Guid? companyId = null)
    {
        var query = await _repository.WithDetailsAsync(x => x.Invoices);
        if (companyId.HasValue)
            query = query.Where(x => x.CompanyId == companyId.Value);

        var totalCount = query.Count();
        var items = query
            .OrderByDescending(x => x.PostingDate)
            .ThenByDescending(x => x.CreationTime)
            .Skip(input.SkipCount)
            .Take(input.MaxResultCount)
            .ToList();

        var dtos = await ToDetailedDtosAsync(items);
        return new PagedResultDto<InvoiceDiscountingDto>(totalCount, dtos);
    }

    public async Task<InvoiceDiscountingDto> GetAsync(Guid id)
    {
        var entity = await GetWithInvoicesAsync(id);
        return await ToDetailedDtoAsync(entity);
    }

    /// <summary>
    /// Enforces ERPNext PR #69090: reading or pledging Sales Invoices for Invoice Discounting
    /// requires read permission on Sales Invoices in addition to Invoice Discounting permissions.
    /// </summary>
    private static decimal ResolveAccountCurrencyAmount(SalesInvoice? si, decimal baseAmount)
    {
        var fx = si != null && si.ExchangeRate > 0m ? si.ExchangeRate : 1m;
        return Math.Round(baseAmount / fx, 2, MidpointRounding.AwayFromZero);
    }

    private async Task ReclassifyReceivablePleAsync(
        Guid companyId,
        DateTime postingDate,
        Guid journalEntryId,
        SalesInvoice si,
        Guid fromAccountId,
        Guid toAccountId,
        decimal baseAmount,
        Guid? tenantId)
    {
        var pleService = LazyServiceProvider?.LazyGetService<PaymentLedgerService>();
        if (pleService == null || baseAmount <= 0m)
            return;

        var currency = string.IsNullOrWhiteSpace(si.CurrencyCode) ? "MYR" : si.CurrencyCode;
        var acctAmount = ResolveAccountCurrencyAmount(si, baseAmount);

        await pleService.CreateEntryAsync(
            companyId, postingDate, toAccountId, "Customer", si.CustomerId,
            "JournalEntry", journalEntryId, "SalesInvoice", si.Id,
            baseAmount, acctAmount, currency, si.DueDate, tenantId);

        await pleService.CreateEntryAsync(
            companyId, postingDate, fromAccountId, "Customer", si.CustomerId,
            "JournalEntry", journalEntryId, "SalesInvoice", si.Id,
            -baseAmount, -acctAmount, currency, si.DueDate, tenantId);
    }

    private async Task ReverseDiscountingPleAsync(Guid journalEntryId, Guid? tenantId)
    {
        var pleService = LazyServiceProvider?.LazyGetService<PaymentLedgerService>();
        if (pleService == null)
            return;

        var entries = await pleService.GetVoucherPaymentLedgerEntriesAsync("JournalEntry", journalEntryId);
        foreach (var entry in entries.Where(e => !e.Delinked))
        {
            await pleService.CreateReversalAsync(entry, tenantId);
        }
    }

    private async Task ValidateSalesInvoiceReadPermissionAsync()
    {
        var abpAuth = LazyServiceProvider?.LazyGetService<IAuthorizationService>() as Volo.Abp.Authorization.IAbpAuthorizationService;
        if (abpAuth == null)
        {
            return;
        }

        var canReadSalesInvoice = await abpAuth.IsGrantedAsync(MyERPPermissions.SalesInvoices.Default);
        InvoiceDiscountingService.ValidateCreateFromSalesInvoicePermission(
            canReadSalesInvoice,
            hasInvoiceDiscountingCreatePermission: true);
    }

    public async Task<List<InvoiceForDiscountingDto>> GetEligibleInvoicesAsync(
        Guid companyId,
        Guid? customerId = null,
        DateTime? fromDate = null,
        DateTime? toDate = null,
        decimal? minAmount = null,
        decimal? maxAmount = null)
    {
        await ValidateSalesInvoiceReadPermissionAsync();

        // Per ERPNext PR #58975 / commit b481083ff0: require company and verify access before requesting invoices
        if (companyId == Guid.Empty)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Please set company on the document before requesting for invoices.");
        }

        var companyRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.Company, Guid>>();
        var company = await companyRepo.FindAsync(companyId);
        if (company == null)
        {
            throw new BusinessException(MyERPDomainErrorCodes.EntityNotFound)
                .WithData("entity", "Company");
        }

        var pledgedInvoiceIds = await GetPledgedInvoiceIdsAsync();

        var siQuery = await _salesInvoiceRepository.GetQueryableAsync();
        var candidates = siQuery
            .Where(si => si.CompanyId == companyId
                && si.Status == DocumentStatus.Posted
                && !si.IsReturn
                && (si.GrandTotal - si.AmountPaid - si.WriteOffAmount - si.TotalAdvance - si.LoyaltyRedemptionAmount) > 0.01m);

        if (customerId.HasValue)
            candidates = candidates.Where(si => si.CustomerId == customerId.Value);
        if (fromDate.HasValue)
        {
            var fromDay = fromDate.Value.Date;
            candidates = candidates.Where(si => si.IssueDate >= fromDay);
        }
        if (toDate.HasValue)
        {
            var toNextDay = toDate.Value.Date.AddDays(1);
            candidates = candidates.Where(si => si.IssueDate < toNextDay);
        }
        if (minAmount.HasValue)
            candidates = candidates.Where(si => si.BaseGrandTotal >= minAmount.Value);
        if (maxAmount.HasValue)
            candidates = candidates.Where(si => si.BaseGrandTotal <= maxAmount.Value);

        var invoices = candidates
            .Select(si => new
            {
                si.Id, si.InvoiceNumber, si.CustomerId, si.IssueDate, si.ExchangeRate,
                Outstanding = si.GrandTotal - si.AmountPaid - si.WriteOffAmount - si.TotalAdvance - si.LoyaltyRedemptionAmount,
            })
            .ToList()
            .Where(si => !pledgedInvoiceIds.Contains(si.Id))
            .ToList();

        if (invoices.Count == 0) return new List<InvoiceForDiscountingDto>();

        var customerIds = invoices.Select(i => i.CustomerId).Distinct().ToList();
        var customerQuery = await _customerRepository.GetQueryableAsync();
        var customerNames = customerQuery.Where(c => customerIds.Contains(c.Id)).ToDictionary(c => c.Id, c => c.Name);

        return invoices.Select(si => new InvoiceForDiscountingDto
        {
            InvoiceId = si.Id,
            InvoiceNumber = si.InvoiceNumber,
            CustomerId = si.CustomerId,
            CustomerName = customerNames.GetValueOrDefault(si.CustomerId, ""),
            IssueDate = si.IssueDate,
            OutstandingAmount = Math.Round(si.Outstanding * (si.ExchangeRate > 0m ? si.ExchangeRate : 1m), 2, MidpointRounding.AwayFromZero),
        }).ToList();
    }

    public Task<DiscountingCalculationResultDto> CalculateAsync(CalculateDiscountingDto input)
    {
        var discountCharge = _service.CalculateDiscountCharge(input.TotalOutstanding, input.AnnualDiscountRate, input.DaysToMaturity);
        var disbursement = _service.CalculateDisbursementAmount(input.TotalOutstanding, discountCharge);

        return Task.FromResult(new DiscountingCalculationResultDto
        {
            DiscountCharge = discountCharge,
            DisbursementAmount = disbursement,
            EffectiveRate = input.AnnualDiscountRate,
        });
    }

    [Authorize(MyERPPermissions.InvoiceDiscounting.Create)]
    public async Task<InvoiceDiscountingDto> CreateAsync(CreateInvoiceDiscountingDto input)
    {
        await ValidateSalesInvoiceReadPermissionAsync();

        if (input.Invoices.Count == 0)
            throw new BusinessException(MyERPDomainErrorCodes.InvoiceDiscountingNoInvoices);

        // Per ERPNext PR #59549 / commit 8a0bcfd9ec: validate discounting accounts belong to company and are non-group
        await ValidateAccountsAsync(input.CompanyId,
            input.ShortTermLoanAccountId, input.BankAccountId, input.BankChargesAccountId,
            input.AccountsReceivableCreditAccountId, input.AccountsReceivableDiscountedAccountId,
            input.AccountsReceivableUnpaidAccountId);

        await ValidateInvoicesEligibleAsync(input.CompanyId, input.Invoices, excludeInvoiceDiscountingId: null);

        var doc = new InvoiceDiscounting(
            GuidGenerator.Create(), input.CompanyId, input.PostingDate,
            input.ShortTermLoanAccountId, input.BankAccountId, input.BankChargesAccountId,
            input.AccountsReceivableCreditAccountId, input.AccountsReceivableDiscountedAccountId,
            input.AccountsReceivableUnpaidAccountId, CurrentTenant.Id);

        var salesInvoices = await LoadSalesInvoicesAsync(input.Invoices.Select(i => i.SalesInvoiceId));
        var lines = input.Invoices.Select(i => new InvoiceDiscountingInvoice(
            GuidGenerator.Create(), doc.Id, i.SalesInvoiceId, salesInvoices[i.SalesInvoiceId].CustomerId, i.OutstandingAmount));
        doc.SetInvoices(lines);

        await _repository.InsertAsync(doc, autoSave: true);
        await LogDocumentActivityAsync(doc, "Created", string.Empty, doc.Status.ToString(), $"Created Invoice Discounting ({doc.Invoices.Count} invoice(s), total {doc.TotalAmount:N2})");
        return await ToDetailedDtoAsync(doc);
    }

    [Authorize(MyERPPermissions.InvoiceDiscounting.Edit)]
    public async Task<InvoiceDiscountingDto> UpdateAsync(Guid id, CreateInvoiceDiscountingDto input)
    {
        await ValidateSalesInvoiceReadPermissionAsync();

        var doc = await GetWithInvoicesAsync(id);
        if (doc.Status != InvoiceDiscountingStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        if (input.Invoices.Count == 0)
            throw new BusinessException(MyERPDomainErrorCodes.InvoiceDiscountingNoInvoices);

        await ValidateAccountsAsync(doc.CompanyId,
            input.ShortTermLoanAccountId, input.BankAccountId, input.BankChargesAccountId,
            input.AccountsReceivableCreditAccountId, input.AccountsReceivableDiscountedAccountId,
            input.AccountsReceivableUnpaidAccountId);

        await ValidateInvoicesEligibleAsync(doc.CompanyId, input.Invoices, excludeInvoiceDiscountingId: doc.Id);

        doc.UpdateDraftHeader(
            input.PostingDate,
            input.ShortTermLoanAccountId, input.BankAccountId, input.BankChargesAccountId,
            input.AccountsReceivableCreditAccountId, input.AccountsReceivableDiscountedAccountId,
            input.AccountsReceivableUnpaidAccountId);

        var salesInvoices = await LoadSalesInvoicesAsync(input.Invoices.Select(i => i.SalesInvoiceId));
        var lines = input.Invoices.Select(i => new InvoiceDiscountingInvoice(
            GuidGenerator.Create(), doc.Id, i.SalesInvoiceId, salesInvoices[i.SalesInvoiceId].CustomerId, i.OutstandingAmount));
        doc.SetInvoices(lines);

        await _repository.UpdateAsync(doc, autoSave: true);
        return await ToDetailedDtoAsync(doc);
    }

    [Authorize(MyERPPermissions.InvoiceDiscounting.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        var doc = await GetWithInvoicesAsync(id);
        if (doc.Status != InvoiceDiscountingStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Only Draft Invoice Discounting documents can be deleted. Cancel submitted documents instead.");

        await _repository.DeleteAsync(doc, autoSave: true);
    }

    [Authorize(MyERPPermissions.InvoiceDiscounting.Submit)]
    public async Task<InvoiceDiscountingDto> SubmitAsync(Guid id, SubmitInvoiceDiscountingDto input)
    {
        var doc = await GetWithInvoicesAsync(id);

        // Re-validate eligibility at submit time too — the invoice's outstanding amount or
        // discounted-elsewhere status may have changed since this document was drafted.
        await ValidateInvoicesEligibleAsync(
            doc.CompanyId,
            doc.Invoices.Select(i => new CreateInvoiceDiscountingInvoiceDto { SalesInvoiceId = i.SalesInvoiceId, OutstandingAmount = i.OutstandingAmount }).ToList(),
            excludeInvoiceDiscountingId: doc.Id);

        if (_postingOrchestrator != null)
            await _postingOrchestrator.ValidatePostingPeriodAsync(doc.CompanyId, doc.PostingDate, "InvoiceDiscounting");

        doc.LoanStartDate = input.LoanStartDate;
        doc.LoanPeriodDays = input.LoanPeriodDays;
        doc.Submit();

        var defaultCostCenterId = await ResolveDefaultCostCenterIdAsync(doc.CompanyId);
        var salesInvoices = await LoadSalesInvoicesAsync(doc.Invoices.Select(i => i.SalesInvoiceId));
        var fy = await ResolveFiscalYearAsync(doc.CompanyId, doc.PostingDate);
        var je = new JournalEntry(GuidGenerator.Create(), doc.CompanyId, fy.Id, doc.PostingDate, doc.TenantId)
        {
            Narration = $"Invoice Discounting Sanction - {doc.Invoices.Count} invoice(s) pledged",
            ReferenceType = "InvoiceDiscounting",
            ReferenceId = doc.Id,
            VoucherType = JournalEntryVoucherType.JournalEntry,
        };

        foreach (var line in doc.Invoices)
        {
            var si = salesInvoices[line.SalesInvoiceId];
            var cc = si.CostCenterId ?? defaultCostCenterId;

            je.AddLineWithParty(doc.AccountsReceivableCreditAccountId, line.OutstandingAmount, true,
                line.CustomerId, "Customer", null, $"Pledged: {si.InvoiceNumber}");
            je.Lines[^1].CostCenterId = cc;
            je.Lines[^1].AgainstVoucherType = "SalesInvoice";
            je.Lines[^1].AgainstVoucherId = si.Id;
            if (_postingOrchestrator != null)
                await _postingOrchestrator.TagAccountCurrencyAsync(doc.CompanyId, je.Lines[^1], ResolveAccountCurrencyAmount(si, line.OutstandingAmount));

            je.AddLineWithParty(si.DebitToAccountId, line.OutstandingAmount, false,
                line.CustomerId, "Customer", null, $"Pledged: {si.InvoiceNumber}");
            je.Lines[^1].CostCenterId = cc;
            je.Lines[^1].AgainstVoucherType = "SalesInvoice";
            je.Lines[^1].AgainstVoucherId = si.Id;
            if (_postingOrchestrator != null)
                await _postingOrchestrator.TagAccountCurrencyAsync(doc.CompanyId, je.Lines[^1], ResolveAccountCurrencyAmount(si, line.OutstandingAmount));

            if (!si.IsDiscounted)
            {
                si.IsDiscounted = true;
                await _salesInvoiceRepository.UpdateAsync(si);
            }
        }

        await ValidateDimensionsIfAvailableAsync(doc.CompanyId, je.Lines);
        je.Post();
        await _journalEntryRepository.InsertAsync(je, autoSave: true);

        foreach (var line in doc.Invoices)
        {
            var si = salesInvoices[line.SalesInvoiceId];
            await ReclassifyReceivablePleAsync(
                doc.CompanyId, doc.PostingDate, je.Id, si,
                fromAccountId: si.DebitToAccountId,
                toAccountId: doc.AccountsReceivableCreditAccountId,
                baseAmount: line.OutstandingAmount,
                tenantId: doc.TenantId);
        }

        doc.MarkSanctionPosted(je.Id);

        await _repository.UpdateAsync(doc, autoSave: true);
        await LogDocumentActivityAsync(doc, "Submitted", "Draft", doc.Status.ToString(), $"Submitted Invoice Discounting (Sanctioned {doc.TotalAmount:N2})");
        return await ToDetailedDtoAsync(doc);
    }

    [Authorize(MyERPPermissions.InvoiceDiscounting.Disburse)]
    public async Task<InvoiceDiscountingDto> DisburseAsync(Guid id, DisburseInvoiceDiscountingDto input)
    {
        var doc = await GetWithInvoicesAsync(id);
        doc.ValidateBeforeDisburse(input.BankCharges);

        var disburseDate = (input.DisbursementDate ?? doc.LoanStartDate ?? doc.PostingDate).Date;
        if (_postingOrchestrator != null)
            await _postingOrchestrator.ValidatePostingPeriodAsync(doc.CompanyId, disburseDate, "InvoiceDiscounting");

        var defaultCostCenterId = await ResolveDefaultCostCenterIdAsync(doc.CompanyId);
        var salesInvoices = await LoadSalesInvoicesAsync(doc.Invoices.Select(i => i.SalesInvoiceId));
        var fy = await ResolveFiscalYearAsync(doc.CompanyId, disburseDate);

        var je = new JournalEntry(GuidGenerator.Create(), doc.CompanyId, fy.Id, disburseDate, doc.TenantId)
        {
            Narration = "Invoice Discounting Disbursement - Loan Disbursed",
            ReferenceType = "InvoiceDiscounting",
            ReferenceId = doc.Id,
            VoucherType = JournalEntryVoucherType.JournalEntry,
        };

        var netToBank = doc.TotalAmount - input.BankCharges;
        if (netToBank > 0m)
        {
            je.AddLineWithDimensions(doc.BankAccountId, netToBank, true, defaultCostCenterId, null, null, "Loan Disbursement Proceeds");
        }
        if (input.BankCharges > 0m)
        {
            je.AddLineWithDimensions(doc.BankChargesAccountId, input.BankCharges, true, defaultCostCenterId, null, null, "Invoice Discounting Bank Charges");
        }
        je.AddLineWithDimensions(doc.ShortTermLoanAccountId, doc.TotalAmount, false, defaultCostCenterId, null, null, "Short-Term Loan Raised");

        // Per ERPNext invoice_discounting.py (create_disbursement_entry): move each pledged invoice's
        // receivable from AR Credit (holding) into AR Discounted.
        foreach (var line in doc.Invoices)
        {
            var si = salesInvoices.GetValueOrDefault(line.SalesInvoiceId);
            var cc = si?.CostCenterId ?? defaultCostCenterId;
            var label = si != null ? $"Discounted: {si.InvoiceNumber}" : "Discounted Invoice";

            je.AddLineWithParty(doc.AccountsReceivableDiscountedAccountId, line.OutstandingAmount, true,
                line.CustomerId, "Customer", null, label);
            je.Lines[^1].CostCenterId = cc;
            je.Lines[^1].AgainstVoucherType = "SalesInvoice";
            je.Lines[^1].AgainstVoucherId = line.SalesInvoiceId;
            if (_postingOrchestrator != null)
                await _postingOrchestrator.TagAccountCurrencyAsync(doc.CompanyId, je.Lines[^1], ResolveAccountCurrencyAmount(si, line.OutstandingAmount));

            je.AddLineWithParty(doc.AccountsReceivableCreditAccountId, line.OutstandingAmount, false,
                line.CustomerId, "Customer", null, label);
            je.Lines[^1].CostCenterId = cc;
            je.Lines[^1].AgainstVoucherType = "SalesInvoice";
            je.Lines[^1].AgainstVoucherId = line.SalesInvoiceId;
            if (_postingOrchestrator != null)
                await _postingOrchestrator.TagAccountCurrencyAsync(doc.CompanyId, je.Lines[^1], ResolveAccountCurrencyAmount(si, line.OutstandingAmount));
        }

        await ValidateDimensionsIfAvailableAsync(doc.CompanyId, je.Lines);
        je.Post();
        await _journalEntryRepository.InsertAsync(je, autoSave: true);

        foreach (var line in doc.Invoices)
        {
            if (salesInvoices.TryGetValue(line.SalesInvoiceId, out var si))
            {
                await ReclassifyReceivablePleAsync(
                    doc.CompanyId, disburseDate, je.Id, si,
                    fromAccountId: doc.AccountsReceivableCreditAccountId,
                    toAccountId: doc.AccountsReceivableDiscountedAccountId,
                    baseAmount: line.OutstandingAmount,
                    tenantId: doc.TenantId);
            }
        }

        doc.MarkDisbursed(je.Id, input.BankCharges);
        await _repository.UpdateAsync(doc, autoSave: true);
        await LogDocumentActivityAsync(doc, "Disbursed", "Sanctioned", doc.Status.ToString(), $"Disbursed Invoice Discounting (Bank charges: {input.BankCharges:N2})");
        return await ToDetailedDtoAsync(doc);
    }

    [Authorize(MyERPPermissions.InvoiceDiscounting.Settle)]
    public async Task<InvoiceDiscountingDto> SettleAsync(Guid id, DateTime? settlementDate = null)
    {
        var doc = await GetWithInvoicesAsync(id);
        doc.ValidateBeforeSettle();

        var settleDate = (settlementDate ?? MalaysiaTime.Now).Date;
        if (_postingOrchestrator != null)
            await _postingOrchestrator.ValidatePostingPeriodAsync(doc.CompanyId, settleDate, "InvoiceDiscounting");

        var defaultCostCenterId = await ResolveDefaultCostCenterIdAsync(doc.CompanyId);
        var salesInvoices = await LoadSalesInvoicesAsync(doc.Invoices.Select(i => i.SalesInvoiceId));
        var fy = await ResolveFiscalYearAsync(doc.CompanyId, settleDate);

        var je = new JournalEntry(GuidGenerator.Create(), doc.CompanyId, fy.Id, settleDate, doc.TenantId)
        {
            Narration = "Invoice Discounting Settlement - Loan Repaid",
            ReferenceType = "InvoiceDiscounting",
            ReferenceId = doc.Id,
            VoucherType = JournalEntryVoucherType.JournalEntry,
        };

        je.AddLineWithDimensions(doc.ShortTermLoanAccountId, doc.TotalAmount, true, defaultCostCenterId, null, null, "Short-Term Loan Repaid");
        je.AddLineWithDimensions(doc.BankAccountId, doc.TotalAmount, false, defaultCostCenterId, null, null, "Bank Repayment");

        // Per ERPNext invoice_discounting.py (close_loan): reclassify any remaining unpaid balance
        // on pledged invoices from AR Discounted into AR Unpaid so later customer collections settle AR Unpaid.
        var settledUnpaidLines = new List<(SalesInvoice Invoice, decimal BaseAmount)>();
        foreach (var line in doc.Invoices)
        {
            if (!salesInvoices.TryGetValue(line.SalesInvoiceId, out var si))
                continue;

            var fx = si.ExchangeRate > 0m ? si.ExchangeRate : 1m;
            var actualBaseOutstanding = Math.Round(Math.Max(0m, si.OutstandingAmount) * fx, 2, MidpointRounding.AwayFromZero);
            var unpaidReclass = Math.Min(line.OutstandingAmount, actualBaseOutstanding);
            if (unpaidReclass <= 0m)
                continue;

            settledUnpaidLines.Add((si, unpaidReclass));

            var cc = si.CostCenterId ?? defaultCostCenterId;
            je.AddLineWithParty(doc.AccountsReceivableUnpaidAccountId, unpaidReclass, true,
                line.CustomerId, "Customer", null, $"Unpaid at settlement: {si.InvoiceNumber}");
            je.Lines[^1].CostCenterId = cc;
            je.Lines[^1].AgainstVoucherType = "SalesInvoice";
            je.Lines[^1].AgainstVoucherId = si.Id;
            if (_postingOrchestrator != null)
                await _postingOrchestrator.TagAccountCurrencyAsync(doc.CompanyId, je.Lines[^1], ResolveAccountCurrencyAmount(si, unpaidReclass));

            je.AddLineWithParty(doc.AccountsReceivableDiscountedAccountId, unpaidReclass, false,
                line.CustomerId, "Customer", null, $"Unpaid at settlement: {si.InvoiceNumber}");
            je.Lines[^1].CostCenterId = cc;
            je.Lines[^1].AgainstVoucherType = "SalesInvoice";
            je.Lines[^1].AgainstVoucherId = si.Id;
            if (_postingOrchestrator != null)
                await _postingOrchestrator.TagAccountCurrencyAsync(doc.CompanyId, je.Lines[^1], ResolveAccountCurrencyAmount(si, unpaidReclass));
        }

        await ValidateDimensionsIfAvailableAsync(doc.CompanyId, je.Lines);
        je.Post();
        await _journalEntryRepository.InsertAsync(je, autoSave: true);

        foreach (var (si, unpaidReclass) in settledUnpaidLines)
        {
            await ReclassifyReceivablePleAsync(
                doc.CompanyId, settleDate, je.Id, si,
                fromAccountId: doc.AccountsReceivableDiscountedAccountId,
                toAccountId: doc.AccountsReceivableUnpaidAccountId,
                baseAmount: unpaidReclass,
                tenantId: doc.TenantId);
        }

        doc.MarkSettled(je.Id);
        await _repository.UpdateAsync(doc, autoSave: true);
        await LogDocumentActivityAsync(doc, "Settled", "Disbursed", doc.Status.ToString(), $"Settled Invoice Discounting ({doc.TotalAmount:N2})");
        return await ToDetailedDtoAsync(doc);
    }

    [Authorize(MyERPPermissions.InvoiceDiscounting.Cancel)]
    public async Task<InvoiceDiscountingDto> CancelAsync(Guid id)
    {
        var doc = await GetWithInvoicesAsync(id);

        var disbursementJeId = doc.DisbursementJournalEntryId;
        var sanctionJeId = doc.SanctionJournalEntryId;

        doc.Cancel();

        if (disbursementJeId.HasValue)
        {
            await _postingOrchestrator.ReverseGlForJournalEntryAsync(disbursementJeId.Value);
            await ReverseDiscountingPleAsync(disbursementJeId.Value, doc.TenantId);
        }
        if (sanctionJeId.HasValue)
        {
            await _postingOrchestrator.ReverseGlForJournalEntryAsync(sanctionJeId.Value);
            await ReverseDiscountingPleAsync(sanctionJeId.Value, doc.TenantId);
        }

        await _repository.UpdateAsync(doc, autoSave: true);

        // Clear IsDiscounted on each pledged Sales Invoice unless another submitted discounting still holds it
        if (doc.Invoices.Count > 0)
        {
            var pledgedIds = doc.Invoices.Select(i => i.SalesInvoiceId).Distinct().ToList();
            var otherDiscounted = await GetSubmittedDiscountedInvoiceIdsAsync(pledgedIds, excludeId: doc.Id);
            var salesInvoices = await LoadSalesInvoicesAsync(pledgedIds);
            foreach (var si in salesInvoices.Values)
            {
                var shouldBeDiscounted = otherDiscounted.Contains(si.Id);
                if (si.IsDiscounted != shouldBeDiscounted)
                {
                    si.IsDiscounted = shouldBeDiscounted;
                    await _salesInvoiceRepository.UpdateAsync(si);
                }
            }
        }

        await LogDocumentActivityAsync(doc, "Cancelled", string.Empty, doc.Status.ToString(), "Cancelled Invoice Discounting");
        return await ToDetailedDtoAsync(doc);
    }

    private async Task LogDocumentActivityAsync(
        InvoiceDiscounting doc,
        string action,
        string fromStatus,
        string toStatus,
        string description)
    {
        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo == null) return;

        var id = LazyServiceProvider?.LazyGetService<Volo.Abp.Guids.IGuidGenerator>()?.Create() ?? Guid.NewGuid();
        var userId = LazyServiceProvider?.LazyGetService<Volo.Abp.Users.ICurrentUser>()?.Id;
        var tenantId = LazyServiceProvider?.LazyGetService<Volo.Abp.MultiTenancy.ICurrentTenant>()?.Id;
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            id,
            "InvoiceDiscounting",
            doc.Id,
            action,
            doc.CompanyId,
            doc.Id.ToString(),
            fromStatus,
            toStatus,
            userId,
            description,
            tenantId));
    }

    public async Task<Guid?> GetPartyAccountForSalesInvoiceAsync(Guid salesInvoiceId)
    {
        var query = await _repository.WithDetailsAsync(x => x.Invoices);
        var latest = query
            .Where(x => x.Status != InvoiceDiscountingStatus.Draft
                && x.Status != InvoiceDiscountingStatus.Cancelled
                && x.Invoices.Any(i => i.SalesInvoiceId == salesInvoiceId))
            .OrderByDescending(x => x.CreationTime)
            .FirstOrDefault();

        return InvoiceDiscountingService.ResolvePartyAccountForDiscounting(latest);
    }

    private async Task<InvoiceDiscounting> GetWithInvoicesAsync(Guid id)
    {
        var query = await _repository.WithDetailsAsync(x => x.Invoices);
        return query.First(x => x.Id == id);
    }

    private async Task<HashSet<Guid>> GetSubmittedDiscountedInvoiceIdsAsync(IReadOnlyCollection<Guid> invoiceIds, Guid excludeId)
    {
        var query = await _repository.WithDetailsAsync(x => x.Invoices);
        return query
            .Where(x => x.Id != excludeId
                && (x.Status == InvoiceDiscountingStatus.Sanctioned
                    || x.Status == InvoiceDiscountingStatus.Disbursed
                    || x.Status == InvoiceDiscountingStatus.Settled))
            .SelectMany(x => x.Invoices)
            .Where(i => invoiceIds.Contains(i.SalesInvoiceId))
            .Select(i => i.SalesInvoiceId)
            .ToHashSet();
    }

    private async Task<HashSet<Guid>> GetPledgedInvoiceIdsAsync(Guid? excludeInvoiceDiscountingId = null)
    {
        var query = await _repository.WithDetailsAsync(x => x.Invoices);
        // Per ERPNext get_invoices()/validate_invoices(): every submitted discounting counts, settled ones too;
        // drafts do not, they are checked again on submit.
        var active = query.Where(x =>
            x.Status != InvoiceDiscountingStatus.Cancelled && x.Status != InvoiceDiscountingStatus.Draft);
        if (excludeInvoiceDiscountingId.HasValue)
            active = active.Where(x => x.Id != excludeInvoiceDiscountingId.Value);

        return active.SelectMany(x => x.Invoices).Select(i => i.SalesInvoiceId).ToHashSet();
    }

    private async Task ValidateInvoicesEligibleAsync(Guid companyId, List<CreateInvoiceDiscountingInvoiceDto> requested, Guid? excludeInvoiceDiscountingId)
    {
        var pledgedInvoiceIds = await GetPledgedInvoiceIdsAsync(excludeInvoiceDiscountingId);
        var salesInvoices = await LoadSalesInvoicesAsync(requested.Select(i => i.SalesInvoiceId));

        var checks = requested.Select(i =>
        {
            var si = salesInvoices[i.SalesInvoiceId];
            // Per ERPNext commit 5da098a712: invoices in Invoice Discounting must belong to the discounting company
            if (si.CompanyId != companyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("invoiceNumber", si.InvoiceNumber)
                    .WithData("invoiceCompanyId", si.CompanyId)
                    .WithData("companyId", companyId);
            }

            var fx = si.ExchangeRate > 0m ? si.ExchangeRate : 1m;
            return new InvoiceForDiscounting
            {
                InvoiceId = i.SalesInvoiceId,
                InvoiceNumber = si.InvoiceNumber,
                OutstandingAmount = i.OutstandingAmount,
                ActualOutstandingAmount = Math.Round(si.OutstandingAmount * fx, 2, MidpointRounding.AwayFromZero),
                IsAlreadyDiscounted = pledgedInvoiceIds.Contains(i.SalesInvoiceId),
            };
        }).ToList();

        InvoiceDiscountingService.ValidateInvoicesForDiscounting(checks);
    }

    private async Task<Dictionary<Guid, SalesInvoice>> LoadSalesInvoicesAsync(IEnumerable<Guid> ids)
    {
        var idList = ids.Distinct().ToList();
        if (idList.Count == 0) return new Dictionary<Guid, SalesInvoice>();
        var query = await _salesInvoiceRepository.GetQueryableAsync();
        return query.Where(si => idList.Contains(si.Id)).ToList().ToDictionary(si => si.Id);
    }

    private async Task<FiscalYear> ResolveFiscalYearAsync(Guid companyId, DateTime date)
    {
        var targetDate = date.Date;
        var fyQuery = await _fiscalYearRepository.GetQueryableAsync();
        var fy = fyQuery
            .Where(f => f.CompanyId == companyId && !f.IsClosed)
            .ToList()
            .FirstOrDefault(f => f.StartDate.Date <= targetDate && f.EndDate.Date >= targetDate);

        if (fy == null)
            throw new BusinessException(MyERPDomainErrorCodes.FiscalYearClosed)
                .WithData("postingDate", date.ToString("yyyy-MM-dd"));

        return fy;
    }

    private async Task<Guid?> ResolveDefaultCostCenterIdAsync(Guid companyId)
    {
        if (LazyServiceProvider == null) return null;
        var companyRepo = LazyServiceProvider.LazyGetService<IRepository<Core.Entities.Company, Guid>>();
        if (companyRepo == null) return null;
        var company = await companyRepo.FindAsync(companyId);
        return company?.DefaultCostCenterId;
    }

    private async Task ValidateDimensionsIfAvailableAsync(Guid companyId, IReadOnlyList<JournalEntryLine> lines)
    {
        var dimService = LazyServiceProvider?.LazyGetService<AccountingDimensionService>();
        if (dimService != null)
        {
            await dimService.ValidateMandatoryDimensionsAsync(companyId, lines);
        }
    }

    private static InvoiceDiscountingDto ToDto(InvoiceDiscounting entity) => new()
    {
        Id = entity.Id,
        CompanyId = entity.CompanyId,
        PostingDate = entity.PostingDate,
        LoanStartDate = entity.LoanStartDate,
        LoanPeriodDays = entity.LoanPeriodDays,
        LoanEndDate = entity.LoanEndDate,
        Status = (int)entity.Status,
        TotalAmount = entity.TotalAmount,
        BankCharges = entity.BankCharges,
        ShortTermLoanAccountId = entity.ShortTermLoanAccountId,
        BankAccountId = entity.BankAccountId,
        BankChargesAccountId = entity.BankChargesAccountId,
        AccountsReceivableCreditAccountId = entity.AccountsReceivableCreditAccountId,
        AccountsReceivableDiscountedAccountId = entity.AccountsReceivableDiscountedAccountId,
        AccountsReceivableUnpaidAccountId = entity.AccountsReceivableUnpaidAccountId,
        SanctionJournalEntryId = entity.SanctionJournalEntryId,
        DisbursementJournalEntryId = entity.DisbursementJournalEntryId,
        SettlementJournalEntryId = entity.SettlementJournalEntryId,
    };

    private async Task<InvoiceDiscountingDto> ToDetailedDtoAsync(InvoiceDiscounting entity)
    {
        var list = await ToDetailedDtosAsync(new[] { entity });
        return list[0];
    }

    private async Task<List<InvoiceDiscountingDto>> ToDetailedDtosAsync(IReadOnlyList<InvoiceDiscounting> entities)
    {
        if (entities.Count == 0) return new List<InvoiceDiscountingDto>();

        var allSiIds = entities.SelectMany(e => e.Invoices).Select(i => i.SalesInvoiceId).Distinct().ToList();
        var allCustomerIds = entities.SelectMany(e => e.Invoices).Select(i => i.CustomerId).Distinct().ToList();
        var allAccountIds = entities.SelectMany(e => new[]
        {
            e.ShortTermLoanAccountId, e.BankAccountId, e.BankChargesAccountId,
            e.AccountsReceivableCreditAccountId, e.AccountsReceivableDiscountedAccountId, e.AccountsReceivableUnpaidAccountId
        }).Where(id => id != Guid.Empty).Distinct().ToList();

        var salesInvoices = await LoadSalesInvoicesAsync(allSiIds);
        var customerNames = allCustomerIds.Count > 0
            ? (await _customerRepository.GetQueryableAsync())
                .Where(c => allCustomerIds.Contains(c.Id))
                .ToDictionary(c => c.Id, c => c.Name)
            : new Dictionary<Guid, string>();

        var accountNames = new Dictionary<Guid, string>();
        if (allAccountIds.Count > 0 && LazyServiceProvider != null)
        {
            var accountRepo = LazyServiceProvider.LazyGetService<IRepository<Account, Guid>>();
            if (accountRepo != null)
            {
                var q = await accountRepo.GetQueryableAsync();
                if (q != null)
                {
                    accountNames = q.Where(a => allAccountIds.Contains(a.Id))
                        .Select(a => new { a.Id, a.AccountCode, a.AccountName })
                        .ToList()
                        .ToDictionary(a => a.Id, a => string.IsNullOrEmpty(a.AccountCode) ? a.AccountName : $"{a.AccountCode} - {a.AccountName}");
                }
            }
        }

        return entities.Select(entity =>
        {
            var dto = ToDto(entity);
            dto.ShortTermLoanAccountName = accountNames.GetValueOrDefault(entity.ShortTermLoanAccountId);
            dto.BankAccountName = accountNames.GetValueOrDefault(entity.BankAccountId);
            dto.BankChargesAccountName = accountNames.GetValueOrDefault(entity.BankChargesAccountId);
            dto.AccountsReceivableCreditAccountName = accountNames.GetValueOrDefault(entity.AccountsReceivableCreditAccountId);
            dto.AccountsReceivableDiscountedAccountName = accountNames.GetValueOrDefault(entity.AccountsReceivableDiscountedAccountId);
            dto.AccountsReceivableUnpaidAccountName = accountNames.GetValueOrDefault(entity.AccountsReceivableUnpaidAccountId);
            dto.Invoices = entity.Invoices.Select(i => new InvoiceDiscountingInvoiceDto
            {
                SalesInvoiceId = i.SalesInvoiceId,
                InvoiceNumber = salesInvoices.TryGetValue(i.SalesInvoiceId, out var si) ? si.InvoiceNumber : null,
                CustomerId = i.CustomerId,
                CustomerName = customerNames.GetValueOrDefault(i.CustomerId, ""),
                OutstandingAmount = i.OutstandingAmount,
            }).ToList();
            return dto;
        }).ToList();
    }

    private async Task ValidateAccountsAsync(Guid companyId, params Guid[] accountIds)
    {
        var validIds = accountIds.Where(id => id != Guid.Empty).Distinct().ToList();
        if (!validIds.Any()) return;

        var accountRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Account, Guid>>();
        var accountQuery = await accountRepo.GetQueryableAsync();
        var validAccounts = accountQuery
            .Where(a => validIds.Contains(a.Id) && a.CompanyId == companyId && !a.IsGroup)
            .Select(a => a.Id)
            .ToHashSet();

        foreach (var id in validIds)
        {
            if (!validAccounts.Contains(id))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Account {id} does not belong to company {companyId} or is a group account.");
            }
        }
    }
}
