using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Permissions;
using MyERP.Sales.Entities;
using MyERP.Shared;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Sales;

/// <summary>
/// POS Opening Entry AppService — manages POS shift opening.
/// Per ERPNext: one open session per profile, one per user.
/// Flow: Open POS → Ring sales → Close POS → Consolidate.
/// </summary>
[Authorize(MyERPPermissions.SalesInvoices.Default)]
public class PosOpeningAppService : ApplicationService, IPosOpeningAppService
{
    private readonly IRepository<PosOpeningEntry, Guid> _repository;
    private readonly IRepository<SalesInvoice, Guid> _invoiceRepository;

    public PosOpeningAppService(IRepository<PosOpeningEntry, Guid> repository, IRepository<SalesInvoice, Guid> invoiceRepository)
    {
        _repository = repository;
        _invoiceRepository = invoiceRepository;
    }

    public async Task<PosOpeningDto> GetAsync(Guid id)
    {
        var entry = await _repository.GetAsync(id);
        return MapToDto(entry);
    }

    public async Task<PagedResultDto<PosOpeningDto>> GetListAsync(CompanyFilteredPagedRequestDto input)
    {
        var query = await _repository.GetQueryableAsync();
        if (input.CompanyId.HasValue)
            query = query.Where(x => x.CompanyId == input.CompanyId.Value);

        if (!string.IsNullOrWhiteSpace(input.Status) && Enum.TryParse<PosOpeningStatus>(input.Status, true, out var status))
            query = query.Where(x => x.Status == status);

        if (input.FromDate.HasValue)
            query = query.Where(x => x.OpeningDate >= input.FromDate.Value.Date);

        if (input.ToDate.HasValue)
            query = query.Where(x => x.OpeningDate < input.ToDate.Value.Date.AddDays(1));

        var count = query.Count();
        var list = query.OrderByDescending(x => x.OpeningDate)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();

        return new PagedResultDto<PosOpeningDto>(count, list.Select(MapToDto).ToList());
    }

    /// <summary>
    /// Opens a new POS session.
    /// Per DO-NOT: blocks if another Open session exists for the same profile or user.
    /// </summary>
    [Authorize(MyERPPermissions.SalesInvoices.Submit)]
    public async Task<PosOpeningDto> CreateAsync(CreatePosOpeningDto input)
    {
        var profileRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PosProfile, Guid>>();
        var profileQuery = await profileRepo.WithDetailsAsync(x => x.Users);
        var profile = await AsyncExecuter.FirstOrDefaultAsync(profileQuery.Where(x => x.Id == input.PosProfileId));
        if (profile == null)
        {
            throw new BusinessException("MyERP:EntityNotFound");
        }
        if (profile.IsDisabled)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"POS Profile '{profile.ProfileName}' is disabled.");
        }
        if (profile.CompanyId != input.CompanyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"POS Profile '{profile.ProfileName}' does not belong to company.");
        }

        // Authorize cashier: if profile has users assigned, cashier must be in the list
        if (profile.Users.Count > 0 && !profile.Users.Any(u => u.UserId == input.UserId))
        {
            throw new BusinessException(MyERPDomainErrorCodes.PosProfileUserNotAuthorized)
                .WithData("user", input.UserId.ToString())
                .WithData("posProfile", profile.ProfileName);
        }

        // Enforce: one open per profile + one open per user
        var query = await _repository.GetQueryableAsync();

        var existingForProfile = query.FirstOrDefault(
            x => x.PosProfileId == input.PosProfileId && x.Status == PosOpeningStatus.Open);
        if (existingForProfile != null)
            throw new BusinessException("MyERP:16001")
                .WithData("profileId", input.PosProfileId);

        var existingForUser = query.FirstOrDefault(
            x => x.UserId == input.UserId && x.Status == PosOpeningStatus.Open);
        if (existingForUser != null)
            throw new BusinessException("MyERP:16002")
                .WithData("userId", input.UserId);

        var entry = new PosOpeningEntry(
            GuidGenerator.Create(), input.CompanyId, input.PosProfileId,
            input.UserId, CurrentTenant.Id, input.OpeningDate, input.OpeningTime);

        foreach (var pay in input.Payments)
            entry.AddOpeningBalance(pay.ModeOfPaymentId, pay.ModeName, pay.OpeningAmount);

        await _repository.InsertAsync(entry, autoSave: true);
        await TryLogPosOpeningActivityAsync(entry, "Opened", "Draft", entry.Status.ToString(),
            $"POS shift opened for profile '{profile.ProfileName}'");
        return MapToDto(entry);
    }

    /// <summary>
    /// Gets the currently open POS session for a user (for POS terminal init).
    /// </summary>
    public async Task<PosOpeningDto?> GetCurrentOpenAsync(Guid userId)
    {
        var query = await _repository.GetQueryableAsync();
        var entry = query.FirstOrDefault(x => x.UserId == userId && x.Status == PosOpeningStatus.Open);
        return entry != null ? MapToDto(entry) : null;
    }

    /// <summary>
    /// Cancels an open POS shift that has no sales.
    /// Per DO-NOT: "Cancel POS Opening Entry while unconsolidated invoices exist"
    /// </summary>
    [Authorize(MyERPPermissions.SalesInvoices.Submit)]
    public async Task<PosOpeningDto> CancelAsync(Guid id)
    {
        var entry = await _repository.GetAsync(id);

        // Per DO-NOT (see PosOpeningEntry docstring): cannot cancel while unconsolidated invoices
        // exist for this shift — cancelling would orphan sales that never reached the GL.
        var closingRepository = LazyServiceProvider.LazyGetRequiredService<IRepository<PosClosingEntry, Guid>>();
        var hasUnconsolidatedInvoices = DomainServices.PosShiftClosingService.FilterSessionInvoices(
            await _invoiceRepository.GetQueryableAsync(),
            await closingRepository.GetQueryableAsync(),
            entry).Any();
        if (hasUnconsolidatedInvoices)
        {
            throw new BusinessException(MyERPDomainErrorCodes.PosOpeningHasUnconsolidatedInvoices)
                .WithData("reason", "Cannot cancel this POS Opening Entry while unconsolidated invoices exist for the shift. Close and consolidate the shift first.");
        }

        var previousStatus = entry.Status.ToString();
        entry.Cancel();
        await _repository.UpdateAsync(entry, autoSave: true);
        await TryLogPosOpeningActivityAsync(entry, "Cancelled", previousStatus, entry.Status.ToString(),
            $"POS Opening Entry cancelled");
        return MapToDto(entry);
    }

    private async Task TryLogPosOpeningActivityAsync(
        PosOpeningEntry entry,
        string action,
        string fromStatus,
        string toStatus,
        string description)
    {
        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo == null) return;

        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "PosOpeningEntry", entry.Id,
            action, entry.CompanyId,
            $"POS-OPEN-{entry.OpeningDate:yyyyMMdd}", fromStatus, toStatus, CurrentUser.Id,
            description, CurrentTenant.Id));
    }

    private static PosOpeningDto MapToDto(PosOpeningEntry entry) => new()
    {
        Id = entry.Id,
        CompanyId = entry.CompanyId,
        PosProfileId = entry.PosProfileId,
        UserId = entry.UserId,
        OpeningDate = entry.OpeningDate,
        Status = entry.Status.ToString(),
        TotalOpeningAmount = entry.TotalOpeningAmount,
        PosClosingEntryId = entry.PosClosingEntryId,
        Payments = entry.Payments.Select(p => new PosOpeningPaymentDto
        {
            ModeOfPaymentId = p.ModeOfPaymentId,
            ModeName = p.ModeName,
            OpeningAmount = p.OpeningAmount
        }).ToList()
    };
}

