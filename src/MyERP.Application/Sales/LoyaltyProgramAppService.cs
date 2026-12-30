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
        var dto = ObjectMapper.Map<LoyaltyProgram, LoyaltyProgramDto>(program);
        await EnrichProgramDtosAsync(new[] { dto });
        return dto;
    }

    public async Task<PagedResultDto<LoyaltyProgramDto>> GetListAsync(PagedAndSortedResultRequestDto input)
    {
        var query = await _repository.GetQueryableAsync();
        var count = query.Count();
        var list = query.OrderBy(x => x.Name)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();

        var dtos = list.Select(x => ObjectMapper.Map<LoyaltyProgram, LoyaltyProgramDto>(x)).ToList();
        await EnrichProgramDtosAsync(dtos);
        return new PagedResultDto<LoyaltyProgramDto>(count, dtos);
    }

    [Authorize(MyERPPermissions.LoyaltyPrograms.Create)]
    public async Task<LoyaltyProgramDto> CreateAsync(CreateLoyaltyProgramDto input)
    {
        if (string.IsNullOrWhiteSpace(input.Name))
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("field", "Name")
                .WithData("detail", "Loyalty program name is required.");
        }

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

        var normalizedName = input.Name.Trim();
        await EnsureUniqueProgramNameAsync(input.CompanyId, normalizedName, excludeId: null);

        var id = LazyServiceProvider != null ? GuidGenerator.Create() : Guid.NewGuid();
        var tenantId = LazyServiceProvider != null ? CurrentTenant.Id : null;
        var program = new LoyaltyProgram(
            id,
            input.CompanyId,
            normalizedName,
            input.ConversionFactor,
            input.ExpiryDurationDays,
            tenantId)
        {
            FromDate = input.FromDate,
            ToDate = input.ToDate,
            AutoOptIn = input.AutoOptIn,
            CustomerGroupId = input.CustomerGroupId,
            CustomerTerritoryId = input.CustomerTerritoryId,
            ExpenseAccountId = input.ExpenseAccountId,
            CostCenterId = input.CostCenterId,
        };

        await ValidateExpenseAccountAsync(program.CompanyId, program.ExpenseAccountId);
        await ValidateCostCenterAsync(program.CompanyId, program.CostCenterId);

        foreach (var tier in input.Tiers)
        {
            program.AddTier(tier.TierName, tier.MinSpent, tier.CollectionFactor, tier.RedemptionFactor);
        }

        program.Validate();
        await _repository.InsertAsync(program);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "LoyaltyProgram", program.Id,
                "Created", program.CompanyId,
                program.Name, "Draft", "Active",
                CurrentUser.Id,
                $"Loyalty program '{program.Name}' created with {program.Tiers.Count} tiers", CurrentTenant.Id));
        }

        var dto = MapProgramDto(program);
        await EnrichProgramDtosAsync(new[] { dto });
        return dto;
    }

    [Authorize(MyERPPermissions.LoyaltyPrograms.Edit)]
    public async Task<LoyaltyProgramDto> UpdateAsync(Guid id, UpdateLoyaltyProgramDto input)
    {
        if (string.IsNullOrWhiteSpace(input.Name))
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("field", "Name")
                .WithData("detail", "Loyalty program name is required.");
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

        var normalizedName = input.Name.Trim();
        var program = await _repository.GetAsync(id);
        await EnsureUniqueProgramNameAsync(program.CompanyId, normalizedName, excludeId: id);

        program.Name = normalizedName;
        program.ConversionFactor = input.ConversionFactor;
        program.ExpiryDurationDays = input.ExpiryDurationDays;
        program.IsEnabled = input.IsEnabled;
        program.FromDate = input.FromDate;
        program.ToDate = input.ToDate;
        program.AutoOptIn = input.AutoOptIn;
        program.CustomerGroupId = input.CustomerGroupId;
        program.CustomerTerritoryId = input.CustomerTerritoryId;
        program.ExpenseAccountId = input.ExpenseAccountId;
        program.CostCenterId = input.CostCenterId;

        if (input.Tiers != null)
        {
            if (input.Tiers.Count == 0)
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DocumentMustHaveItems);
            }

            program.ReplaceTiers(input.Tiers.Select(t => (t.TierName, (decimal?)t.MinSpent, t.CollectionFactor, t.RedemptionFactor)));
        }

        if (program.Tiers.Count > 0 || (program.FromDate.HasValue && program.ToDate.HasValue))
        {
            if (program.FromDate.HasValue && program.ToDate.HasValue && program.FromDate.Value.Date > program.ToDate.Value.Date)
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "From Date cannot be greater than To Date.");
            }
            if (program.Tiers.Count > 0)
            {
                program.Validate();
            }
        }

        await ValidateExpenseAccountAsync(program.CompanyId, program.ExpenseAccountId);
        await ValidateCostCenterAsync(program.CompanyId, program.CostCenterId);
        await _repository.UpdateAsync(program);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "LoyaltyProgram", program.Id,
                "Updated", program.CompanyId,
                program.Name, "Active", program.IsEnabled ? "Active" : "Disabled",
                CurrentUser.Id,
                $"Loyalty program '{program.Name}' updated", CurrentTenant.Id));
        }

        var dto = MapProgramDto(program);
        await EnrichProgramDtosAsync(new[] { dto });
        return dto;
    }

    private LoyaltyProgramDto MapProgramDto(LoyaltyProgram program)
        => LazyServiceProvider != null
            ? ObjectMapper.Map<LoyaltyProgram, LoyaltyProgramDto>(program)
            : new LoyaltyProgramDto
            {
                Id = program.Id,
                CompanyId = program.CompanyId,
                Name = program.Name,
                ConversionFactor = program.ConversionFactor,
                ExpiryDurationDays = program.ExpiryDurationDays,
                IsEnabled = program.IsEnabled,
                FromDate = program.FromDate,
                ToDate = program.ToDate,
                AutoOptIn = program.AutoOptIn,
                CustomerGroupId = program.CustomerGroupId,
                CustomerTerritoryId = program.CustomerTerritoryId,
                ExpenseAccountId = program.ExpenseAccountId,
                CostCenterId = program.CostCenterId,
            };

    private async Task EnsureUniqueProgramNameAsync(Guid companyId, string normalizedName, Guid? excludeId)
    {
        var query = await _repository.GetQueryableAsync();
        var lower = normalizedName.ToLowerInvariant();
        var exists = query.Any(p =>
            p.CompanyId == companyId &&
            p.Name.ToLower() == lower &&
            (!excludeId.HasValue || p.Id != excludeId.Value));
        if (exists)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DuplicateRecord)
                .WithData("entity", "LoyaltyProgram")
                .WithData("name", normalizedName);
        }
    }

    [Authorize(MyERPPermissions.LoyaltyPrograms.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        var entryQuery = await _entryRepository.GetQueryableAsync();
        if (entryQuery.Any(e => e.LoyaltyProgramId == id))
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Cannot delete Loyalty Program because loyalty point entries already exist for it. Disable it instead.");
        }

        if (LazyServiceProvider != null)
        {
            var customerRepo = LazyServiceProvider.LazyGetService<IRepository<Customer, Guid>>();
            if (customerRepo != null)
            {
                var custQuery = await customerRepo.GetQueryableAsync();
                if (custQuery != null && custQuery.Any(c => c.LoyaltyProgramId == id))
                {
                    throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", "Cannot delete Loyalty Program while customers are enrolled in it. Unlink customers or disable the program instead.");
                }
            }
        }

        await _repository.DeleteAsync(id);
    }

    /// <summary>
    /// Get loyalty points balance for a customer.
    /// </summary>
    public async Task<LoyaltyBalanceDto> GetCustomerBalanceAsync(Guid customerId, Guid programId)
    {
        var available = await _loyaltyPointService.GetAvailablePointsAsync(customerId, programId, MalaysiaTime.Now);
        var totalSpent = await _loyaltyPointService.GetTotalSpentAsync(customerId, programId);
        var program = await _repository.GetAsync(programId);
        var tier = program.Tiers.Any() ? program.DetermineTier(totalSpent, 0m) : null;

        return new LoyaltyBalanceDto
        {
            CustomerId = customerId,
            ProgramId = programId,
            ProgramName = program.Name,
            AvailablePoints = available,
            TotalSpent = totalSpent,
            CurrentTier = tier?.TierName,
            RedemptionFactor = tier?.RedemptionFactor ?? 0m,
            RedemptionValue = tier != null ? program.CalculateRedemptionValue(available, tier) : 0m
        };
    }

    /// <summary>
    /// Resolves the active Loyalty Program (enrolled or single AutoOptIn match), available points,
    /// current tier, and per-point redemption rate for a customer (per ERPNext
    /// <c>get_loyalty_program_details_with_points</c>). Used by Sales Invoice, POS, and Customer forms.
    /// </summary>
    public async Task<CustomerLoyaltyDetailsDto> GetCustomerProgramDetailsAsync(
        Guid customerId,
        Guid? companyId = null,
        DateTime? asOfDate = null)
    {
        var empty = new CustomerLoyaltyDetailsDto { CustomerId = customerId, IsEnrolled = false };
        if (LazyServiceProvider == null)
            return empty;

        var customerRepo = LazyServiceProvider.LazyGetService<IRepository<Customer, Guid>>();
        if (customerRepo == null)
            return empty;

        var customer = await customerRepo.FindAsync(customerId);
        if (customer == null)
            return empty;

        var effectiveCompanyId = companyId ?? customer.CompanyId;
        var effectiveDate = asOfDate ?? MalaysiaTime.Now;

        var (program, wasAutoMatched) = await _loyaltyPointService.ResolveProgramForCustomerAsync(
            customer, effectiveCompanyId, effectiveDate);
        if (program == null || !program.IsEnabled)
            return empty;

        if (effectiveCompanyId != Guid.Empty && program.CompanyId != Guid.Empty && program.CompanyId != effectiveCompanyId)
            return empty;

        var available = await _loyaltyPointService.GetAvailablePointsAsync(customerId, program.Id, effectiveDate);
        var totalSpent = await _loyaltyPointService.GetTotalSpentAsync(customerId, program.Id);
        var tier = program.Tiers.Any() ? program.DetermineTier(totalSpent, 0m) : null;

        return new CustomerLoyaltyDetailsDto
        {
            IsEnrolled = true,
            CustomerId = customerId,
            ProgramId = program.Id,
            ProgramName = program.Name,
            CurrentTier = tier?.TierName ?? customer.LoyaltyProgramTier,
            AvailablePoints = available,
            TotalSpent = totalSpent,
            ConversionFactor = program.ConversionFactor,
            RedemptionFactor = tier?.RedemptionFactor ?? 0m,
            RedemptionValue = tier != null ? program.CalculateRedemptionValue(available, tier) : 0m,
            WasAutoMatched = wasAutoMatched,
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
            PurchaseAmount = e.PurchaseAmount,
            PostingDate = e.PostingDate,
            ExpiryDate = e.ExpiryDate,
            InvoiceType = e.InvoiceType,
            InvoiceId = e.InvoiceId,
            RedeemAgainstId = e.RedeemAgainstId,
            TierName = e.TierName,
            IsExpired = e.IsExpired,
            IsEarning = e.IsEarning
        }).ToList();
    }

    private async Task EnrichProgramDtosAsync(IReadOnlyList<LoyaltyProgramDto> dtos)
    {
        if (dtos.Count == 0 || LazyServiceProvider == null)
            return;

        var accountIds = dtos.Where(d => d.ExpenseAccountId.HasValue).Select(d => d.ExpenseAccountId!.Value).Distinct().ToList();
        if (accountIds.Count > 0)
        {
            var accountRepo = LazyServiceProvider.LazyGetService<IRepository<Accounting.Entities.Account, Guid>>();
            if (accountRepo != null)
            {
                var q = await accountRepo.GetQueryableAsync();
                if (q != null)
                {
                    var map = q.Where(a => accountIds.Contains(a.Id))
                        .Select(a => new { a.Id, a.AccountCode, a.AccountName })
                        .ToList()
                        .ToDictionary(a => a.Id, a => string.IsNullOrEmpty(a.AccountCode) ? a.AccountName : $"{a.AccountCode} - {a.AccountName}");
                    foreach (var d in dtos)
                    {
                        if (d.ExpenseAccountId.HasValue && map.TryGetValue(d.ExpenseAccountId.Value, out var name))
                            d.ExpenseAccountName = name;
                    }
                }
            }
        }

        var ccIds = dtos.Where(d => d.CostCenterId.HasValue).Select(d => d.CostCenterId!.Value).Distinct().ToList();
        if (ccIds.Count > 0)
        {
            var ccRepo = LazyServiceProvider.LazyGetService<IRepository<Accounting.Entities.CostCenter, Guid>>();
            if (ccRepo != null)
            {
                var q = await ccRepo.GetQueryableAsync();
                if (q != null)
                {
                    var map = q.Where(c => ccIds.Contains(c.Id)).Select(c => new { c.Id, c.Name }).ToList().ToDictionary(c => c.Id, c => c.Name);
                    foreach (var d in dtos)
                    {
                        if (d.CostCenterId.HasValue && map.TryGetValue(d.CostCenterId.Value, out var name))
                            d.CostCenterName = name;
                    }
                }
            }
        }

        var groupIds = dtos.Where(d => d.CustomerGroupId.HasValue).Select(d => d.CustomerGroupId!.Value).Distinct().ToList();
        if (groupIds.Count > 0)
        {
            var groupRepo = LazyServiceProvider.LazyGetService<IRepository<Core.Entities.CustomerGroup, Guid>>();
            if (groupRepo != null)
            {
                var q = await groupRepo.GetQueryableAsync();
                if (q != null)
                {
                    var map = q.Where(g => groupIds.Contains(g.Id)).Select(g => new { g.Id, g.Name }).ToList().ToDictionary(g => g.Id, g => g.Name);
                    foreach (var d in dtos)
                    {
                        if (d.CustomerGroupId.HasValue && map.TryGetValue(d.CustomerGroupId.Value, out var name))
                            d.CustomerGroupName = name;
                    }
                }
            }
        }

        var territoryIds = dtos.Where(d => d.CustomerTerritoryId.HasValue).Select(d => d.CustomerTerritoryId!.Value).Distinct().ToList();
        if (territoryIds.Count > 0)
        {
            var territoryRepo = LazyServiceProvider.LazyGetService<IRepository<Core.Entities.Territory, Guid>>();
            if (territoryRepo != null)
            {
                var q = await territoryRepo.GetQueryableAsync();
                if (q != null)
                {
                    var map = q.Where(t => territoryIds.Contains(t.Id)).Select(t => new { t.Id, t.Name }).ToList().ToDictionary(t => t.Id, t => t.Name);
                    foreach (var d in dtos)
                    {
                        if (d.CustomerTerritoryId.HasValue && map.TryGetValue(d.CustomerTerritoryId.Value, out var name))
                            d.CustomerTerritoryName = name;
                    }
                }
            }
        }
    }

    /// <summary>
    /// Redeem loyalty points for a customer (creates a negative point entry).
    /// Returns the currency value of redeemed points.
    /// </summary>
    [Authorize(MyERPPermissions.LoyaltyPrograms.Edit)]
    public async Task<decimal> RedeemPointsAsync(Guid customerId, Guid programId, int pointsToRedeem, Guid companyId)
    {
        var result = await _loyaltyPointService.RedeemPointsAsync(
            programId, customerId, pointsToRedeem, MalaysiaTime.Now, companyId, tenantId: CurrentTenant.Id);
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

