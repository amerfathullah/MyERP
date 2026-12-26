using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Permissions;
using MyERP.Sales.Entities;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Sales;

public class PosProfileAppService : CrudAppService<
    PosProfile,
    PosProfileDto,
    Guid,
    GetPosProfileListDto,
    CreateUpdatePosProfileDto>,
    IPosProfileAppService
{
    private readonly IRepository<PosProfile, Guid> _posProfileRepository;

    public PosProfileAppService(IRepository<PosProfile, Guid> repository)
        : base(repository)
    {
        _posProfileRepository = repository;
        GetPolicyName = MyERPPermissions.PosProfiles.Default;
        GetListPolicyName = MyERPPermissions.PosProfiles.Default;
        CreatePolicyName = MyERPPermissions.PosProfiles.Create;
        UpdatePolicyName = MyERPPermissions.PosProfiles.Edit;
        DeletePolicyName = MyERPPermissions.PosProfiles.Delete;
    }

    protected override async Task<IQueryable<PosProfile>> CreateFilteredQueryAsync(GetPosProfileListDto input)
    {
        var query = await base.CreateFilteredQueryAsync(input);

        if (input.CompanyId.HasValue)
        {
            query = query.Where(x => x.CompanyId == input.CompanyId.Value);
        }

        if (input.IsDisabled.HasValue)
        {
            query = query.Where(x => x.IsDisabled == input.IsDisabled.Value);
        }

        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var filter = input.Filter.Trim().ToLower();
            query = query.Where(x => x.ProfileName.ToLower().Contains(filter));
        }

        return query;
    }

    public override async Task<PosProfileDto> GetAsync(Guid id)
    {
        await CheckGetPolicyAsync();

        var query = await _posProfileRepository.WithDetailsAsync(x => x.PaymentMethods, x => x.Users, x => x.ItemGroups, x => x.CustomerGroups);
        var entity = await AsyncExecuter.FirstOrDefaultAsync(query.Where(x => x.Id == id));
        if (entity == null)
        {
            throw new BusinessException("MyERP:EntityNotFound");
        }

        var dto = ObjectMapper.Map<PosProfile, PosProfileDto>(entity);
        if (entity.ReceiptEmailTemplateId.HasValue)
        {
            var emailTemplateRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.EmailTemplate, Guid>>();
            var template = await emailTemplateRepo.FindAsync(entity.ReceiptEmailTemplateId.Value);
            dto.ReceiptEmailTemplateName = template?.Name;
        }

        if (entity.ItemGroups.Any())
        {
            var itemGroupRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.ItemGroup, Guid>>();
            var groupIds = entity.ItemGroups.Select(g => g.ItemGroupId).ToList();
            var itemGroupList = await itemGroupRepo.GetListAsync(g => groupIds.Contains(g.Id));
            var groupMap = itemGroupList.ToDictionary(g => g.Id, g => g.Name);
            dto.ItemGroups = entity.ItemGroups.Select(g => new PosProfileItemGroupDto
            {
                Id = g.Id,
                PosProfileId = g.PosProfileId,
                ItemGroupId = g.ItemGroupId,
                ItemGroupName = groupMap.GetValueOrDefault(g.ItemGroupId, string.Empty)
            }).ToList();
        }

        if (entity.CustomerGroups.Any())
        {
            var custGroupRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.CustomerGroup, Guid>>();
            var custGroupIds = entity.CustomerGroups.Select(c => c.CustomerGroupId).ToList();
            var custGroupList = await custGroupRepo.GetListAsync(c => custGroupIds.Contains(c.Id));
            var custGroupMap = custGroupList.ToDictionary(c => c.Id, c => c.Name);
            dto.CustomerGroups = entity.CustomerGroups.Select(c => new PosProfileCustomerGroupDto
            {
                Id = c.Id,
                PosProfileId = c.PosProfileId,
                CustomerGroupId = c.CustomerGroupId,
                CustomerGroupName = custGroupMap.GetValueOrDefault(c.CustomerGroupId, string.Empty)
            }).ToList();
        }

        await FillNamesAsync([dto]);
        return dto;
    }

    /// <summary>Names the counter needs but a cashier may lack permission to look up.</summary>
    private async Task FillNamesAsync(IReadOnlyCollection<PosProfileDto> profiles)
    {
        var modeIds = profiles.SelectMany(p => p.PaymentMethods).Select(m => m.ModeOfPaymentId).Distinct().ToList();
        if (modeIds.Count > 0)
        {
            var modeRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Accounting.Entities.ModeOfPayment, Guid>>();
            var modeNames = (await modeRepo.GetListAsync(m => modeIds.Contains(m.Id))).ToDictionary(m => m.Id, m => m.Name);
            foreach (var method in profiles.SelectMany(p => p.PaymentMethods))
                method.ModeOfPaymentName = modeNames.GetValueOrDefault(method.ModeOfPaymentId);
        }

        var customerIds = profiles.Where(p => p.DefaultCustomerId.HasValue).Select(p => p.DefaultCustomerId!.Value).Distinct().ToList();
        if (customerIds.Count > 0)
        {
            var customerRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Customer, Guid>>();
            var customerNames = (await customerRepo.GetListAsync(c => customerIds.Contains(c.Id))).ToDictionary(c => c.Id, c => c.Name);
            foreach (var profile in profiles.Where(p => p.DefaultCustomerId.HasValue))
                profile.DefaultCustomerName = customerNames.GetValueOrDefault(profile.DefaultCustomerId!.Value);
        }
    }

    public override async Task<PosProfileDto> CreateAsync(CreateUpdatePosProfileDto input)
    {
        await CheckCreatePolicyAsync();
        await ValidateCompanyRestrictionAsync(input);

        var entity = new PosProfile(
            GuidGenerator.Create(),
            input.CompanyId,
            input.ProfileName,
            input.WarehouseId,
            CurrentTenant.Id)
        {
            PriceListId = input.PriceListId,
            DefaultCustomerId = input.DefaultCustomerId,
            CurrencyCode = input.CurrencyCode ?? "MYR",
            ValidateStock = input.ValidateStock,
            InvoiceType = input.InvoiceType ?? "POS Invoice",
            IsDisabled = input.IsDisabled,
            HideUnavailableItems = input.HideUnavailableItems,
            TaxTemplateId = input.TaxTemplateId,
            WriteOffAccountId = input.WriteOffAccountId,
            WriteOffCostCenterId = input.WriteOffCostCenterId,
            WriteOffLimit = input.WriteOffLimit,
            PostChangeGlEntries = input.PostChangeGlEntries,
            IncomeAccountId = input.IncomeAccountId,
            ExpenseAccountId = input.ExpenseAccountId,
            ProjectId = input.ProjectId,
            ReceiptEmailTemplateId = input.ReceiptEmailTemplateId,
        };

        if (input.PaymentMethods != null)
        {
            var dupes = input.PaymentMethods.GroupBy(p => p.ModeOfPaymentId).Where(g => g.Count() > 1).ToList();
            if (dupes.Any())
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Duplicate Mode of Payment added in Payment Methods table.");
            }

            var mopRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Accounting.Entities.ModeOfPayment, Guid>>();
            foreach (var pm in input.PaymentMethods)
            {
                var mop = await mopRepo.FindAsync(pm.ModeOfPaymentId);
                if (mop != null && !mop.IsActive)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("message", $"Mode of Payment '{mop.Name}' is disabled.");
                }

                var method = new PosProfilePaymentMethod(
                    GuidGenerator.Create(),
                    entity.Id,
                    pm.ModeOfPaymentId,
                    pm.AccountId)
                {
                    IsDefault = pm.IsDefault,
                };
                entity.AddPaymentMethod(method);
            }
        }

        if (input.Users != null)
        {
            var userDupes = input.Users.GroupBy(u => u.UserId).Where(g => g.Count() > 1).ToList();
            if (userDupes.Any())
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Duplicate User added in Applicable Users table.");
            }

            foreach (var userDto in input.Users)
            {
                entity.AddUser(userDto.UserId, userDto.IsDefault);
            }
        }

        if (input.ItemGroupIds != null)
        {
            foreach (var gid in input.ItemGroupIds.Distinct())
            {
                entity.AddItemGroup(gid);
            }
        }

        if (input.CustomerGroupIds != null)
        {
            foreach (var cid in input.CustomerGroupIds.Distinct())
            {
                entity.AddCustomerGroup(cid);
            }
        }

        await _posProfileRepository.InsertAsync(entity, autoSave: true);
        return ObjectMapper.Map<PosProfile, PosProfileDto>(entity);
    }

    public override async Task<PosProfileDto> UpdateAsync(Guid id, CreateUpdatePosProfileDto input)
    {
        await CheckUpdatePolicyAsync();

        var query = await _posProfileRepository.WithDetailsAsync(x => x.PaymentMethods, x => x.Users, x => x.ItemGroups, x => x.CustomerGroups);
        var entity = await AsyncExecuter.FirstOrDefaultAsync(query.Where(x => x.Id == id));
        if (entity == null)
        {
            throw new BusinessException("MyERP:EntityNotFound");
        }

        await ValidateCompanyRestrictionAsync(input);

        var newInvoiceType = input.InvoiceType ?? "POS Invoice";
        if (!string.Equals(entity.InvoiceType, newInvoiceType, StringComparison.OrdinalIgnoreCase))
        {
            var openingRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PosOpeningEntry, Guid>>();
            var openingQuery = await openingRepo.GetQueryableAsync();
            var hasOpenSession = openingQuery.Any(e => e.PosProfileId == id && e.Status == PosOpeningStatus.Open);
            if (hasOpenSession)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Cannot change Invoice Type while an open POS Opening Entry exists for this POS Profile. Close all open POS shifts first.");
            }
        }

        if (!entity.IsDisabled && input.IsDisabled)
        {
            var openingRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PosOpeningEntry, Guid>>();
            var openingQuery = await openingRepo.GetQueryableAsync();
            var hasOpenSession = openingQuery.Any(e => e.PosProfileId == id && e.Status == PosOpeningStatus.Open);
            if (hasOpenSession)
            {
                throw new BusinessException(MyERPDomainErrorCodes.PosProfileHasOpenSession)
                    .WithData("reason", "Cannot disable a POS Profile while an open POS Opening Entry exists for it. Close the shift first.");
            }
        }

        entity.ProfileName = input.ProfileName;
        entity.WarehouseId = input.WarehouseId;
        entity.PriceListId = input.PriceListId;
        entity.DefaultCustomerId = input.DefaultCustomerId;
        entity.CurrencyCode = input.CurrencyCode ?? "MYR";
        entity.ValidateStock = input.ValidateStock;
        entity.InvoiceType = newInvoiceType;
        entity.IsDisabled = input.IsDisabled;
        entity.HideUnavailableItems = input.HideUnavailableItems;
        entity.TaxTemplateId = input.TaxTemplateId;
        entity.WriteOffAccountId = input.WriteOffAccountId;
        entity.WriteOffCostCenterId = input.WriteOffCostCenterId;
        entity.WriteOffLimit = input.WriteOffLimit;
        entity.PostChangeGlEntries = input.PostChangeGlEntries;
        entity.IncomeAccountId = input.IncomeAccountId;
        entity.ExpenseAccountId = input.ExpenseAccountId;
        entity.ProjectId = input.ProjectId;
        entity.ReceiptEmailTemplateId = input.ReceiptEmailTemplateId;

        entity.ClearPaymentMethods();
        if (input.PaymentMethods != null)
        {
            var dupes = input.PaymentMethods.GroupBy(p => p.ModeOfPaymentId).Where(g => g.Count() > 1).ToList();
            if (dupes.Any())
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Duplicate Mode of Payment added in Payment Methods table.");
            }

            var mopRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Accounting.Entities.ModeOfPayment, Guid>>();
            foreach (var pm in input.PaymentMethods)
            {
                var mop = await mopRepo.FindAsync(pm.ModeOfPaymentId);
                if (mop != null && !mop.IsActive)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("message", $"Mode of Payment '{mop.Name}' is disabled.");
                }

                var method = new PosProfilePaymentMethod(
                    GuidGenerator.Create(),
                    entity.Id,
                    pm.ModeOfPaymentId,
                    pm.AccountId)
                {
                    IsDefault = pm.IsDefault,
                };
                entity.AddPaymentMethod(method);
            }
        }

        entity.ClearUsers();
        if (input.Users != null)
        {
            var userDupes = input.Users.GroupBy(u => u.UserId).Where(g => g.Count() > 1).ToList();
            if (userDupes.Any())
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Duplicate User added in Applicable Users table.");
            }

            foreach (var userDto in input.Users)
            {
                entity.AddUser(userDto.UserId, userDto.IsDefault);
            }
        }

        entity.ClearItemGroups();
        if (input.ItemGroupIds != null)
        {
            foreach (var gid in input.ItemGroupIds.Distinct())
            {
                entity.AddItemGroup(gid);
            }
        }

        entity.ClearCustomerGroups();
        if (input.CustomerGroupIds != null)
        {
            foreach (var cid in input.CustomerGroupIds.Distinct())
            {
                entity.AddCustomerGroup(cid);
            }
        }

        await _posProfileRepository.UpdateAsync(entity, autoSave: true);
        return ObjectMapper.Map<PosProfile, PosProfileDto>(entity);
    }

    private async Task ValidateCompanyRestrictionAsync(CreateUpdatePosProfileDto input)
    {
        var accountIds = new[] { input.WriteOffAccountId, input.IncomeAccountId, input.ExpenseAccountId }
            .Where(a => a.HasValue)
            .Select(a => a!.Value)
            .ToList();

        if (input.PaymentMethods != null)
        {
            accountIds.AddRange(input.PaymentMethods.Select(p => p.AccountId));
        }

        var companyRestriction = LazyServiceProvider.LazyGetRequiredService<MyERP.Core.DomainServices.CompanyRestrictionValidationService>();
        await companyRestriction.ValidateTransactionCompanyAsync(
            "PosProfile", input.CompanyId,
            customerIds: input.DefaultCustomerId.HasValue ? new[] { input.DefaultCustomerId.Value } : null,
            accountIds: accountIds,
            warehouseIds: new[] { input.WarehouseId });

        var whRepo = LazyServiceProvider?.LazyGetService<IRepository<MyERP.Inventory.Entities.Warehouse, Guid>>();
        if (whRepo != null && input.WarehouseId != Guid.Empty)
        {
            var warehouse = await whRepo.FindAsync(input.WarehouseId)
                ?? (await whRepo.GetQueryableAsync()).FirstOrDefault(w => w.Id == input.WarehouseId);
            if (warehouse != null)
            {
                if (input.CompanyId != Guid.Empty && warehouse.CompanyId != Guid.Empty && warehouse.CompanyId != input.CompanyId)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                        .WithData("warehouseCompany", warehouse.CompanyId)
                        .WithData("posProfileCompany", input.CompanyId);
                }

                // Per ERPNext PR #70547: group warehouses cannot be used on POS profiles / stock transactions
                if (warehouse.IsGroup)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Group warehouse '{warehouse.Name}' cannot be used in stock transactions.");
                }
            }
        }

        await ValidatePosProfileReferencesAsync(input, accountIds);
    }

    private async Task ValidatePosProfileReferencesAsync(CreateUpdatePosProfileDto input, IReadOnlyCollection<Guid> accountIds)
    {
        if (LazyServiceProvider == null)
            return;

        if (accountIds.Count > 0)
        {
            var accountRepo = LazyServiceProvider.LazyGetService<IRepository<MyERP.Accounting.Entities.Account, Guid>>();
            if (accountRepo != null)
            {
                foreach (var accountId in accountIds.Where(id => id != Guid.Empty).Distinct())
                {
                    var account = await accountRepo.FindAsync(accountId)
                        ?? (await accountRepo.GetQueryableAsync())?.FirstOrDefault(a => a.Id == accountId);
                    if (account == null)
                        continue;

                    if (input.CompanyId != Guid.Empty && account.CompanyId != Guid.Empty && account.CompanyId != input.CompanyId)
                    {
                        throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                            .WithData("accountCompany", account.CompanyId)
                            .WithData("posProfileCompany", input.CompanyId);
                    }
                    if (account.IsGroup)
                    {
                        throw new BusinessException(MyERPDomainErrorCodes.AccountIsGroup)
                            .WithData("accountCode", account.AccountCode)
                            .WithData("accountName", account.AccountName);
                    }
                }
            }
        }

        if (input.WriteOffCostCenterId.HasValue && input.WriteOffCostCenterId.Value != Guid.Empty)
        {
            var ccRepo = LazyServiceProvider.LazyGetService<IRepository<MyERP.Accounting.Entities.CostCenter, Guid>>();
            if (ccRepo != null)
            {
                var cc = await ccRepo.FindAsync(input.WriteOffCostCenterId.Value)
                    ?? (await ccRepo.GetQueryableAsync())?.FirstOrDefault(c => c.Id == input.WriteOffCostCenterId.Value);
                if (cc != null)
                {
                    if (input.CompanyId != Guid.Empty && cc.CompanyId != Guid.Empty && cc.CompanyId != input.CompanyId)
                    {
                        throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                            .WithData("costCenterCompany", cc.CompanyId)
                            .WithData("posProfileCompany", input.CompanyId);
                    }
                    if (cc.IsGroup)
                    {
                        throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                            .WithData("detail", $"Cost Center '{cc.Name}' cannot be a group.");
                    }
                }
            }
        }

        if (input.ProjectId.HasValue && input.ProjectId.Value != Guid.Empty)
        {
            var projectRepo = LazyServiceProvider.LazyGetService<IRepository<MyERP.Projects.Entities.Project, Guid>>();
            if (projectRepo != null)
            {
                var project = await projectRepo.FindAsync(input.ProjectId.Value)
                    ?? (await projectRepo.GetQueryableAsync())?.FirstOrDefault(p => p.Id == input.ProjectId.Value);
                if (project != null && input.CompanyId != Guid.Empty && project.CompanyId != Guid.Empty && project.CompanyId != input.CompanyId)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                        .WithData("projectCompany", project.CompanyId)
                        .WithData("posProfileCompany", input.CompanyId);
                }
            }
        }
    }

    [Authorize(MyERPPermissions.PosProfiles.Edit)]
    public async Task<PosProfileDto> EnableAsync(Guid id)
    {
        var entity = await _posProfileRepository.GetAsync(id);
        entity.Enable();
        await _posProfileRepository.UpdateAsync(entity, autoSave: true);
        return ObjectMapper.Map<PosProfile, PosProfileDto>(entity);
    }

    [Authorize(MyERPPermissions.PosProfiles.Edit)]
    public async Task<PosProfileDto> DisableAsync(Guid id)
    {
        var entity = await _posProfileRepository.GetAsync(id);

        // Per PosProfile docstring / ERPNext: cannot disable while open POS Opening Entries exist —
        // the cashier session would keep selling against a profile the back office thinks is off.
        var openingRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PosOpeningEntry, Guid>>();
        var openingQuery = await openingRepo.GetQueryableAsync();
        var hasOpenSession = openingQuery.Any(e => e.PosProfileId == id && e.Status == PosOpeningStatus.Open);
        if (hasOpenSession)
        {
            throw new BusinessException(MyERPDomainErrorCodes.PosProfileHasOpenSession)
                .WithData("reason", "Cannot disable a POS Profile while an open POS Opening Entry exists for it. Close the shift first.");
        }

        entity.Disable();
        await _posProfileRepository.UpdateAsync(entity, autoSave: true);
        return ObjectMapper.Map<PosProfile, PosProfileDto>(entity);
    }

    /// <summary>
    /// Returns POS profiles available for the current cashier user.
    /// Per ERPNext PR #58508 (commit 9018573179) & PR #58591 (commit 4355f8e60e):
    /// Profiles where current user is assigned take precedence, with IsDefault profiles ranked first.
    /// Profiles with no users configured are accessible to all users.
    /// </summary>
    [Authorize(MyERPPermissions.PosProfiles.Default)]
    public async Task<List<PosProfileDto>> GetForCurrentUserAsync(Guid companyId)
    {
        var currentUserId = CurrentUser.Id;
        var query = await _posProfileRepository.WithDetailsAsync(x => x.PaymentMethods, x => x.Users);
        query = query.Where(x => x.CompanyId == companyId && !x.IsDisabled);

        var list = await AsyncExecuter.ToListAsync(query);

        if (currentUserId.HasValue)
        {
            var userProfiles = list.Where(p => p.Users.Count == 0 || p.Users.Any(u => u.UserId == currentUserId.Value)).ToList();
            if (userProfiles.Any())
            {
                userProfiles = userProfiles
                    .OrderByDescending(p => p.Users.Any(u => u.UserId == currentUserId.Value && u.IsDefault))
                    .ThenByDescending(p => p.Users.Any(u => u.UserId == currentUserId.Value))
                    .ThenBy(p => p.ProfileName)
                    .ToList();
                list = userProfiles;
            }
        }

        var result = list.Select(p => ObjectMapper.Map<PosProfile, PosProfileDto>(p)).ToList();
        await FillNamesAsync(result);
        return result;
    }
}
