using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Permissions;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using MyERP.Shared;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Logging;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Uow;

namespace MyERP.Sales;

/// <summary>
/// POS Closing Entry AppService — manages POS shift closure and reconciliation.
/// Per ERPNext: closing aggregates POS invoices per cashier shift, calculates variance,
/// and triggers consolidation into a single Sales Invoice for GL posting.
/// </summary>
[Authorize(MyERPPermissions.SalesInvoices.Default)]
public class PosClosingAppService : ApplicationService, IPosClosingAppService
{
    private readonly IRepository<PosClosingEntry, Guid> _repository;
    private readonly IRepository<SalesInvoice, Guid> _invoiceRepository;

    public PosClosingAppService(
        IRepository<PosClosingEntry, Guid> repository,
        IRepository<SalesInvoice, Guid> invoiceRepository)
    {
        _repository = repository;
        _invoiceRepository = invoiceRepository;
    }

    private IRepository<PosOpeningEntry, Guid> OpeningRepository =>
        LazyServiceProvider.LazyGetRequiredService<IRepository<PosOpeningEntry, Guid>>();

    private PosShiftClosingService ShiftClosingService =>
        LazyServiceProvider.LazyGetRequiredService<PosShiftClosingService>();

    public async Task<PosClosingDto> GetAsync(Guid id)
    {
        var entry = await _repository.GetAsync(id);
        var dto = ObjectMapper.Map<PosClosingEntry, PosClosingDto>(entry);

        // Submitted with the shift still open means the close never finished (ERPNext PR #71106).
        var opening = await OpeningRepository.FindAsync(entry.PosOpeningEntryId);
        dto.CanRetry = entry.CanRetry(
            isMergeJobRunning: false,
            hasCompletedConsolidation: opening is not { Status: PosOpeningStatus.Open });
        return dto;
    }

    public async Task<PagedResultDto<PosClosingDto>> GetListAsync(CompanyFilteredPagedRequestDto input)
    {
        var query = await _repository.GetQueryableAsync();
        if (input.CompanyId.HasValue)
            query = query.Where(x => x.CompanyId == input.CompanyId.Value);

        if (!string.IsNullOrWhiteSpace(input.Status) && Enum.TryParse<PosClosingStatus>(input.Status, true, out var status))
            query = query.Where(x => x.Status == status);

        if (input.FromDate.HasValue)
            query = query.Where(x => x.PostingDate >= input.FromDate.Value.Date);

        if (input.ToDate.HasValue)
            query = query.Where(x => x.PostingDate < input.ToDate.Value.Date.AddDays(1));

        var count = query.Count();
        var list = query.OrderByDescending(x => x.PostingDate)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();

        return new PagedResultDto<PosClosingDto>(count, list.Select(x => ObjectMapper.Map<PosClosingEntry, PosClosingDto>(x)).ToList());
    }

    /// <summary>
    /// Creates a POS Closing Entry for the current shift.
    /// Links POS invoices and payment mode balances.
    /// </summary>
    [Authorize(MyERPPermissions.SalesInvoices.Submit)]
    public async Task<PosClosingDto> CreateAsync(CreatePosClosingDto input)
    {
        await ValidateClosingCompanyBoundariesAsync(input);

        var entry = new PosClosingEntry(
            GuidGenerator.Create(), input.CompanyId, input.PosProfileId,
            input.PosOpeningEntryId, input.UserId, CurrentTenant.Id,
            input.PostingDate, input.PostingTime);

        // Number and total come from the invoices themselves, not from the client's copy of them.
        var invoiceIds = input.Invoices.Select(i => i.PosInvoiceId).ToList();
        var invoices = invoiceIds.Count == 0
            ? new Dictionary<Guid, SalesInvoice>()
            : (await _invoiceRepository.GetQueryableAsync()).Where(i => invoiceIds.Contains(i.Id)).ToDictionary(i => i.Id);
        foreach (var inv in input.Invoices)
        {
            var source = invoices.GetValueOrDefault(inv.PosInvoiceId);
            entry.AddInvoice(inv.PosInvoiceId, source?.InvoiceNumber ?? inv.InvoiceNumber, source?.GrandTotal ?? inv.GrandTotal);
        }

        foreach (var pay in input.Payments)
        {
            // Per ERPNext PR #59426 (commit ec775eb782): default blank closing amount to expected amount
            // for modes added during closing, while preserving an explicit 0 entered by the cashier (cash shortage).
            var closingAmount = pay.IsClosingAmountExplicit || pay.ClosingAmount > 0 || pay.ExpectedAmount == 0
                ? pay.ClosingAmount
                : pay.ExpectedAmount;
            entry.AddPayment(pay.ModeOfPaymentId, pay.ModeName, pay.ExpectedAmount, closingAmount);
        }

        await _repository.InsertAsync(entry, autoSave: true);
        await TryLogPosClosingActivityAsync(entry, "Created", "Draft", entry.Status.ToString(),
            $"POS Closing Entry created with {entry.Invoices.Count} invoices");
        return ObjectMapper.Map<PosClosingEntry, PosClosingDto>(entry);
    }

    [Authorize(MyERPPermissions.SalesInvoices.Submit)]
    public async Task<PosClosingDto> SubmitAsync(Guid id)
    {
        var entry = await _repository.GetAsync(id);

        // PR #57203: submitting an already submitted entry is a no-op; RetryAsync finishes a stuck one.
        if (entry.Status == PosClosingStatus.Submitted)
            return await GetAsync(id);

        return await CloseShiftAsync(entry);
    }

    [Authorize(MyERPPermissions.SalesInvoices.Submit)]
    public async Task<PosClosingDto> CancelAsync(Guid id)
    {
        var entry = await _repository.GetAsync(id);
        var previousStatus = entry.Status.ToString();
        await ShiftClosingService.ReopenShiftAsync(entry);
        await TryLogPosClosingActivityAsync(entry, "Cancelled", previousStatus, entry.Status.ToString(),
            "POS Closing Entry cancelled and shift reopened");
        return ObjectMapper.Map<PosClosingEntry, PosClosingDto>(entry);
    }

    /// <summary>Runs the close again for an entry that failed, or was submitted without ever closing its shift.</summary>
    [Authorize(MyERPPermissions.SalesInvoices.Submit)]
    public async Task<PosClosingDto> RetryAsync(Guid id)
    {
        var entry = await _repository.GetAsync(id);
        var opening = await OpeningRepository.FindAsync(entry.PosOpeningEntryId);
        if (!entry.CanRetry(isMergeJobRunning: false, hasCompletedConsolidation: opening is not { Status: PosOpeningStatus.Open }))
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Only a POS Closing Entry that failed, or whose shift is still open, can be retried.");
        }

        return await CloseShiftAsync(entry);
    }

    /// <summary>
    /// Closes the shift in its own transaction. If posting fails, everything it wrote is rolled back and
    /// the entry is kept as Failed with the reason, ready to retry (ERPNext create_merge_logs).
    /// Problems with the entry itself are thrown before that, leaving its status alone.
    /// </summary>
    private async Task<PosClosingDto> CloseShiftAsync(PosClosingEntry entry)
    {
        await ShiftClosingService.ValidateCanCloseAsync(entry);

        try
        {
            using var uow = UnitOfWorkManager.Begin(requiresNew: true, isTransactional: true);
            var closing = await _repository.GetAsync(entry.Id);
            await ShiftClosingService.CloseShiftAsync(closing);
            var dto = ObjectMapper.Map<PosClosingEntry, PosClosingDto>(closing);
            await uow.CompleteAsync();
            await TryLogPosClosingActivityAsync(closing, "Submitted", "Draft", closing.Status.ToString(),
                $"POS shift closed and consolidated ({closing.Invoices.Count} invoices)");
            return dto;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not Volo.Abp.Data.AbpDbConcurrencyException)
        {
            Logger.LogWarning(ex, "Closing POS shift for POS Closing Entry {EntryId} failed", entry.Id);

            if (entry.Status == PosClosingStatus.Draft)
                entry.Submit();
            else if (entry.Status == PosClosingStatus.Failed)
                entry.Retry();
            var failureReason = DescribeFailure(ex);
            entry.MarkFailed(failureReason);
            await _repository.UpdateAsync(entry, autoSave: true);
            await TryLogPosClosingActivityAsync(entry, "Failed", "Submitted", entry.Status.ToString(),
                $"POS shift closing failed: {failureReason}");

            var dto = ObjectMapper.Map<PosClosingEntry, PosClosingDto>(entry);
            dto.CanRetry = true;
            return dto;
        }
    }

    private async Task TryLogPosClosingActivityAsync(
        PosClosingEntry entry,
        string action,
        string fromStatus,
        string toStatus,
        string description)
    {
        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo == null) return;

        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "PosClosingEntry", entry.Id,
            action, entry.CompanyId,
            $"POS-CLOSE-{entry.PostingDate:yyyyMMdd}", fromStatus, toStatus, CurrentUser.Id,
            description, CurrentTenant.Id));
    }

    /// <summary>Message for the user; internals of unexpected errors stay in the log.</summary>
    private string DescribeFailure(Exception exception)
    {
        if (exception is not BusinessException business)
            return L["PosClosingUnexpectedFailure"];

        if ((business.Data["detail"] ?? business.Data["reason"] ?? business.Data["message"]) is string detail)
            return detail;

        var message = business.Code == null ? L["PosClosingUnexpectedFailure"].Value : L[business.Code].Value;
        foreach (System.Collections.DictionaryEntry item in business.Data)
            message = message.Replace("{" + item.Key + "}", item.Value?.ToString());
        return message;
    }

    private async Task<List<SalesInvoice>> GetShiftInvoicesAsync(PosOpeningEntry opening) =>
        PosShiftClosingService.FilterSessionInvoices(
                await _invoiceRepository.GetQueryableAsync(),
                await _repository.GetQueryableAsync(),
                opening)
            .OrderBy(si => si.IssueDate)
            .ToList();

    /// <summary>
    /// Lists this shift's unconsolidated Sales Invoices in the shape a POS Closing Entry expects
    /// for its Invoices child table — used by the Angular closing form to populate
    /// CreatePosClosingDto.Invoices before submitting the shift for consolidation.
    /// </summary>
    public async Task<List<PosClosingInvoiceDto>> GetUnconsolidatedInvoicesAsync(Guid posOpeningEntryId)
    {
        var opening = await OpeningRepository.FindAsync(posOpeningEntryId);
        if (opening == null) return [];

        var shiftInvoices = await GetShiftInvoicesAsync(opening);
        return shiftInvoices.Select(i => new PosClosingInvoiceDto
        {
            PosInvoiceId = i.Id,
            InvoiceNumber = i.InvoiceNumber,
            GrandTotal = i.GrandTotal,
        }).ToList();
    }

    /// <summary>
    /// Calculates expected payment amounts per payment mode for a POS shift, in company currency.
    /// Formula per ERPNext: Expected = Opening Balance + Sum(POS Invoice payments during shift, net of change).
    /// Modes taken during the shift but absent from the opening entry get their own row.
    /// </summary>
    public async Task<List<PosExpectedPaymentDto>> CalculateExpectedAmountsAsync(Guid posOpeningEntryId)
    {
        var opening = (await OpeningRepository.WithDetailsAsync())
            .FirstOrDefault(o => o.Id == posOpeningEntryId);
        if (opening == null) return [];

        var shiftInvoices = await GetShiftInvoicesAsync(opening);
        var shiftInvoiceIds = shiftInvoices.Select(i => i.Id).ToList();
        var payments = (await _invoiceRepository.GetQueryableAsync())
            .Where(i => shiftInvoiceIds.Contains(i.Id))
            .SelectMany(i => i.Payments)
            .ToList();
        var takings = PosShiftClosingService.SumTakingsByMode(shiftInvoices, payments, opening.Payments);

        var result = opening.Payments.Select(p => new PosExpectedPaymentDto
        {
            ModeOfPaymentId = p.ModeOfPaymentId,
            ModeName = p.ModeName,
            OpeningAmount = p.OpeningAmount,
        }).ToList();
        foreach (var taking in takings)
        {
            var row = result.FirstOrDefault(r => r.ModeOfPaymentId == taking.ModeOfPaymentId);
            if (row == null)
            {
                row = new PosExpectedPaymentDto { ModeOfPaymentId = taking.ModeOfPaymentId, ModeName = taking.ModeName };
                result.Add(row);
            }

            row.InvoiceTotal += Math.Round(taking.BaseAmount, 2, MidpointRounding.AwayFromZero);
        }

        foreach (var row in result)
            row.ExpectedAmount = row.OpeningAmount + row.InvoiceTotal;

        return result;
    }

    private async Task ValidateClosingCompanyBoundariesAsync(CreatePosClosingDto input)
    {
        if (input.CompanyId == Guid.Empty || LazyServiceProvider == null)
            return;

        if (input.PosProfileId != Guid.Empty)
        {
            var profileRepo = LazyServiceProvider.LazyGetService<IRepository<PosProfile, Guid>>();
            if (profileRepo != null)
            {
                var profile = await profileRepo.FindAsync(input.PosProfileId)
                    ?? (await profileRepo.GetQueryableAsync())?.FirstOrDefault(p => p.Id == input.PosProfileId);
                if (profile != null && profile.CompanyId != Guid.Empty && profile.CompanyId != input.CompanyId)
                {
                    throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                        .WithData("posProfileCompany", profile.CompanyId)
                        .WithData("closingCompany", input.CompanyId);
                }
            }
        }

        if (input.PosOpeningEntryId != Guid.Empty)
        {
            var openingRepo = LazyServiceProvider.LazyGetService<IRepository<PosOpeningEntry, Guid>>();
            if (openingRepo != null)
            {
                var opening = await openingRepo.FindAsync(input.PosOpeningEntryId)
                    ?? (await openingRepo.GetQueryableAsync())?.FirstOrDefault(o => o.Id == input.PosOpeningEntryId);
                if (opening != null && opening.CompanyId != Guid.Empty && opening.CompanyId != input.CompanyId)
                {
                    throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                        .WithData("posOpeningCompany", opening.CompanyId)
                        .WithData("closingCompany", input.CompanyId);
                }

                if (opening != null && opening.Status != PosOpeningStatus.Open)
                {
                    throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.PosClosingOpeningNotOpen)
                        .WithData("status", opening.Status.ToString());
                }

                // Per ERPNext pos_closing_entry.py: POS Profile and Cashier must match the Opening Entry
                if (opening != null && opening.PosProfileId != Guid.Empty && input.PosProfileId != Guid.Empty
                    && opening.PosProfileId != input.PosProfileId)
                {
                    throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", "POS Closing Entry POS Profile must match the selected POS Opening Entry.");
                }

                if (opening != null && opening.UserId != Guid.Empty && input.UserId != Guid.Empty
                    && opening.UserId != input.UserId)
                {
                    throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", "POS Closing Entry cashier must match the selected POS Opening Entry's cashier.");
                }
            }
        }
    }
}

