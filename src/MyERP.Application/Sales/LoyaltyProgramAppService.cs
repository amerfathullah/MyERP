using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Permissions;
using MyERP.Sales.Entities;
using MyERP.Sales.DomainServices;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Sales;

[Authorize(MyERPPermissions.LoyaltyPrograms.Default)]
public class LoyaltyProgramAppService : ApplicationService, ILoyaltyProgramAppService
{
    private readonly IRepository<LoyaltyProgram, Guid> _repository;
    private readonly IRepository<LoyaltyPointEntry, Guid> _entryRepository;
    private readonly LoyaltyPointService _loyaltyPointService;

    public LoyaltyProgramAppService(
        IRepository<LoyaltyProgram, Guid> repository,
        IRepository<LoyaltyPointEntry, Guid> entryRepository,
        LoyaltyPointService loyaltyPointService)
    {
        _repository = repository;
        _entryRepository = entryRepository;
        _loyaltyPointService = loyaltyPointService;
    }

    public async Task<LoyaltyProgramDto> GetAsync(Guid id)
    {
        var program = await _repository.GetAsync(id);
        return ObjectMapper.Map<LoyaltyProgram, LoyaltyProgramDto>(program);
    }

    public async Task<PagedResultDto<LoyaltyProgramDto>> GetListAsync(PagedAndSortedResultRequestDto input)
    {
        var query = await _repository.GetQueryableAsync();
        var count = query.Count();
        var list = query.OrderBy(x => x.Name)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();

        return new PagedResultDto<LoyaltyProgramDto>(count, list.Select(x => ObjectMapper.Map<LoyaltyProgram, LoyaltyProgramDto>(x)).ToList());
    }

    [Authorize(MyERPPermissions.LoyaltyPrograms.Create)]
    public async Task<LoyaltyProgramDto> CreateAsync(CreateLoyaltyProgramDto input)
    {
        if (input.Tiers == null || input.Tiers.Count == 0)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DocumentMustHaveItems);
        }

        if (input.ConversionFactor <= 0)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", "ConversionFactor");
        }

        if (input.ExpiryDurationDays < 0)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", "ExpiryDurationDays");
        }

        var program = new LoyaltyProgram(
            GuidGenerator.Create(),
            input.CompanyId,
            input.Name,
            input.ConversionFactor,
            input.ExpiryDurationDays,
            CurrentTenant.Id);

        program.ExpenseAccountId = input.ExpenseAccountId;
        program.CostCenterId = input.CostCenterId;
        await ValidateExpenseAccountAsync(program.CompanyId, program.ExpenseAccountId);
        await ValidateCostCenterAsync(program.CompanyId, program.CostCenterId);

        foreach (var tier in input.Tiers)
        {
            program.AddTier(tier.TierName, tier.MinSpent, tier.CollectionFactor, tier.RedemptionFactor);
        }

        program.Validate();
        await _repository.InsertAsync(program);

        var activityLogRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "LoyaltyProgram", program.Id,
            "Created", program.CompanyId,
            program.Name, "Draft", "Active",
            CurrentUser.Id,
            $"Loyalty program '{program.Name}' created with {program.Tiers.Count} tiers", CurrentTenant.Id));

        return ObjectMapper.Map<LoyaltyProgram, LoyaltyProgramDto>(program);
    }

    [Authorize(MyERPPermissions.LoyaltyPrograms.Edit)]
    public async Task<LoyaltyProgramDto> UpdateAsync(Guid id, UpdateLoyaltyProgramDto input)
    {
        if (input.ConversionFactor <= 0)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", "ConversionFactor");
        }

        if (input.ExpiryDurationDays < 0)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", "ExpiryDurationDays");
        }

        var program = await _repository.GetAsync(id);
        program.Name = input.Name;
        program.ConversionFactor = input.ConversionFactor;
        program.ExpiryDurationDays = input.ExpiryDurationDays;
        program.IsEnabled = input.IsEnabled;
        program.ExpenseAccountId = input.ExpenseAccountId;
        program.CostCenterId = input.CostCenterId;
        await ValidateExpenseAccountAsync(program.CompanyId, program.ExpenseAccountId);
        await ValidateCostCenterAsync(program.CompanyId, program.CostCenterId);
        await _repository.UpdateAsync(program);

        var activityLogRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "LoyaltyProgram", program.Id,
            "Updated", program.CompanyId,
            program.Name, "Active", "Active",
            CurrentUser.Id,
            $"Loyalty program '{program.Name}' updated", CurrentTenant.Id));

        return ObjectMapper.Map<LoyaltyProgram, LoyaltyProgramDto>(program);
    }

    [Authorize(MyERPPermissions.LoyaltyPrograms.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        await _repository.DeleteAsync(id);
    }

    /// <summary>
    /// Get loyalty points balance for a customer.
    /// </summary>
    public async Task<LoyaltyBalanceDto> GetCustomerBalanceAsync(Guid customerId, Guid programId)
    {
        var available = await _loyaltyPointService.GetAvailablePointsAsync(customerId, programId, DateTime.UtcNow);
        var program = await _repository.GetAsync(programId);
        var tierName = await _loyaltyPointService.GetCurrentTierAsync(customerId, programId);

        // Find tier object for redemption value calculation
        var tier = program.Tiers.FirstOrDefault(t => t.TierName == tierName);

        return new LoyaltyBalanceDto
        {
            CustomerId = customerId,
            ProgramId = programId,
            ProgramName = program.Name,
            AvailablePoints = available,
            CurrentTier = tierName,
            RedemptionValue = tier != null ? program.CalculateRedemptionValue(available, tier) : 0
        };
    }

    /// <summary>
    /// Get point history for a customer.
    /// </summary>
    public async Task<List<LoyaltyPointEntryDto>> GetPointHistoryAsync(Guid customerId, Guid programId)
    {
        var query = await _entryRepository.GetQueryableAsync();
        var entries = query
            .Where(e => e.CustomerId == customerId && e.LoyaltyProgramId == programId)
            .OrderByDescending(e => e.PostingDate)
            .Take(100)
            .ToList();

        return entries.Select(e => new LoyaltyPointEntryDto
        {
            Id = e.Id,
            Points = e.Points,
            PostingDate = e.PostingDate,
            ExpiryDate = e.ExpiryDate,
            InvoiceType = e.InvoiceType,
            InvoiceId = e.InvoiceId,
            TierName = e.TierName,
            IsExpired = e.IsExpired,
            IsEarning = e.IsEarning
        }).ToList();
    }

    /// <summary>
    /// Redeem loyalty points for a customer (creates a negative point entry).
    /// Returns the currency value of redeemed points.
    /// </summary>
    [Authorize(MyERPPermissions.LoyaltyPrograms.Edit)]
    public async Task<decimal> RedeemPointsAsync(Guid customerId, Guid programId, int pointsToRedeem, Guid companyId)
    {
        var result = await _loyaltyPointService.RedeemPointsAsync(
            programId, customerId, pointsToRedeem, DateTime.UtcNow, companyId);
        return result.RedemptionValue;
    }

    private async Task ValidateExpenseAccountAsync(Guid companyId, Guid? expenseAccountId)
    {
        if (!expenseAccountId.HasValue || expenseAccountId.Value == Guid.Empty || LazyServiceProvider == null)
            return;

        var accountRepo = LazyServiceProvider.LazyGetService<IRepository<Accounting.Entities.Account, Guid>>();
        if (accountRepo == null)
            return;

        var account = await accountRepo.FindAsync(expenseAccountId.Value)
            ?? (await accountRepo.GetQueryableAsync())?.FirstOrDefault(a => a.Id == expenseAccountId.Value);
        if (account == null)
            return;

        if (companyId != Guid.Empty && account.CompanyId != Guid.Empty && account.CompanyId != companyId)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("accountCompany", account.CompanyId)
                .WithData("programCompany", companyId);
        }
        if (account.IsGroup)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.AccountIsGroup)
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
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("costCenterCompany", cc.CompanyId)
                .WithData("programCompany", companyId);
        }
        if (cc.IsGroup)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Cost Center '{cc.Name}' cannot be a group.");
        }
    }
}

