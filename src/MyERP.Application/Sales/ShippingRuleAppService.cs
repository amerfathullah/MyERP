using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Permissions;
using MyERP.Sales.Entities;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Sales;

[Authorize(MyERPPermissions.ShippingRules.Default)]
public class ShippingRuleAppService : ApplicationService, IShippingRuleAppService
{
    private readonly IRepository<ShippingRule, Guid> _repository;

    public ShippingRuleAppService(IRepository<ShippingRule, Guid> repository)
    {
        _repository = repository;
    }

    public async Task<ShippingRuleDto> GetAsync(Guid id)
    {
        var rule = await _repository.GetAsync(id);
        var dto = ObjectMapper.Map<ShippingRule, ShippingRuleDto>(rule);
        await EnrichDisplayNamesAsync(new List<ShippingRuleDto> { dto });
        return dto;
    }

    public async Task<PagedResultDto<ShippingRuleDto>> GetListAsync(GetShippingRuleListDto input)
    {
        var query = await _repository.GetQueryableAsync();

        if (input.CompanyId.HasValue)
            query = query.Where(x => x.CompanyId == input.CompanyId.Value);

        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var f = input.Filter.Trim().ToLower();
            query = query.Where(x => x.Label.ToLower().Contains(f));
        }

        if (input.RuleType.HasValue)
            query = query.Where(x => x.RuleType == input.RuleType.Value);

        if (input.IsEnabled.HasValue)
            query = query.Where(x => x.IsEnabled == input.IsEnabled.Value);

        var count = query.Count();
        var list = query.OrderBy(x => x.Label)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();

        var dtos = list.Select(ObjectMapper.Map<ShippingRule, ShippingRuleDto>).ToList();
        await EnrichDisplayNamesAsync(dtos);
        return new PagedResultDto<ShippingRuleDto>(count, dtos);
    }

    [Authorize(MyERPPermissions.ShippingRules.Create)]
    public async Task<ShippingRuleDto> CreateAsync(CreateShippingRuleDto input)
    {
        if (input.FixedAmount < 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", "FixedAmount");
        }

        var rule = new ShippingRule(
            GuidGenerator.Create(),
            input.Label,
            input.RuleType,
            input.CalculationMode,
            input.AccountId,
            input.CompanyId,
            CurrentTenant.Id);

        rule.FixedAmount = input.FixedAmount;
        rule.IsEnabled = input.IsEnabled;
        rule.CostCenterId = input.CostCenterId;
        rule.ProjectId = input.ProjectId;

        foreach (var cond in input.Conditions)
        {
            rule.AddCondition(cond.FromValue, cond.ToValue, cond.ShippingAmount);
        }

        foreach (var country in input.Countries)
        {
            rule.AddCountry(country);
        }

        await ValidateAccountAsync(rule, input.CompanyId, input.AccountId);
        await ValidateCostCenterAsync(input.CompanyId, input.CostCenterId);
        await ValidateProjectCompanyAsync(input.CompanyId, input.ProjectId);

        rule.Validate();
        await _repository.InsertAsync(rule, autoSave: true);

        await LogActivityAsync(rule, "Created", "Draft", rule.IsEnabled ? "Active" : "Disabled",
            $"Shipping rule '{rule.Label}' created");

        var dto = ObjectMapper.Map<ShippingRule, ShippingRuleDto>(rule);
        await EnrichDisplayNamesAsync(new List<ShippingRuleDto> { dto });
        return dto;
    }

    [Authorize(MyERPPermissions.ShippingRules.Edit)]
    public async Task<ShippingRuleDto> UpdateAsync(Guid id, UpdateShippingRuleDto input)
    {
        if (input.FixedAmount < 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", "FixedAmount");
        }

        var rule = await _repository.GetAsync(id);
        var companyId = rule.CompanyId ?? Guid.Empty;

        rule.UpdateDetails(
            input.Label,
            input.RuleType,
            input.CalculationMode,
            input.AccountId,
            input.FixedAmount,
            input.IsEnabled,
            input.CostCenterId,
            input.ProjectId);

        rule.ReplaceConditions(input.Conditions.Select(c => (c.FromValue, c.ToValue, c.ShippingAmount)));
        rule.ReplaceCountries(input.Countries);

        await ValidateAccountAsync(rule, companyId, input.AccountId);
        await ValidateCostCenterAsync(companyId, input.CostCenterId);
        await ValidateProjectCompanyAsync(companyId, input.ProjectId);

        rule.Validate();
        await _repository.UpdateAsync(rule, autoSave: true);

        await LogActivityAsync(rule, "Updated", rule.IsEnabled ? "Active" : "Disabled", rule.IsEnabled ? "Active" : "Disabled",
            $"Shipping rule '{rule.Label}' updated");

        var dto = ObjectMapper.Map<ShippingRule, ShippingRuleDto>(rule);
        await EnrichDisplayNamesAsync(new List<ShippingRuleDto> { dto });
        return dto;
    }

    [Authorize(MyERPPermissions.ShippingRules.Edit)]
    public async Task<ShippingRuleDto> ToggleAsync(Guid id, bool isEnabled)
    {
        var rule = await _repository.GetAsync(id);
        rule.IsEnabled = isEnabled;
        await _repository.UpdateAsync(rule, autoSave: true);

        await LogActivityAsync(
            rule,
            isEnabled ? "Enabled" : "Disabled",
            isEnabled ? "Disabled" : "Enabled",
            isEnabled ? "Enabled" : "Disabled",
            $"Shipping rule '{rule.Label}' {(isEnabled ? "enabled" : "disabled")}");

        var dto = ObjectMapper.Map<ShippingRule, ShippingRuleDto>(rule);
        await EnrichDisplayNamesAsync(new List<ShippingRuleDto> { dto });
        return dto;
    }

    [Authorize(MyERPPermissions.ShippingRules.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        await _repository.DeleteAsync(id);
    }

    /// <summary>
    /// Calculate shipping charge for a given value and country (preview for UI).
    /// </summary>
    public async Task<decimal> CalculateAsync(Guid ruleId, decimal value, string? countryCode = null)
    {
        var rule = await _repository.GetAsync(ruleId);
        if (!rule.IsEnabled)
            return 0m;

        if (!string.IsNullOrWhiteSpace(countryCode) && !rule.AppliesToCountry(countryCode))
            return 0m;

        return rule.Calculate(value);
    }

    /// <summary>
    /// Full ERPNext shipping rule calculation with Selling/Buying validation,
    /// country filtering, currency conversion, company default cost center fallback,
    /// and purchase shipping tax category resolution.
    /// </summary>
    public async Task<CalculatedShippingChargeDto> CalculateDetailAsync(CalculateShippingRuleInput input)
    {
        var rule = await _repository.GetAsync(input.RuleId);

        if (input.ExpectedRuleType.HasValue)
        {
            rule.ValidateApplicableForDocument(input.ExpectedRuleType.Value);
        }

        var conversionRate = input.ConversionRate > 0m ? input.ConversionRate : 1m;
        var effectiveCostCenterId = rule.CostCenterId;
        if (!effectiveCostCenterId.HasValue && rule.CompanyId.HasValue && LazyServiceProvider != null)
        {
            var companyRepo = LazyServiceProvider.LazyGetService<IRepository<Core.Entities.Company, Guid>>();
            var company = companyRepo != null ? await companyRepo.FindAsync(rule.CompanyId.Value) : null;
            effectiveCostCenterId = company?.DefaultCostCenterId;
        }

        var result = new CalculatedShippingChargeDto
        {
            RuleId = rule.Id,
            Label = rule.Label,
            RuleType = rule.RuleType.ToString(),
            AccountId = rule.AccountId,
            CostCenterId = effectiveCostCenterId,
            ProjectId = rule.ProjectId,
            ConversionRate = conversionRate,
            AddDeductTax = rule.RuleType == ShippingRuleType.Buying ? "Add" : null,
            Category = rule.ResolveTaxCategory(input.HasStockOrAssetItems),
        };

        if (!rule.IsEnabled)
        {
            result.Applied = false;
            return result;
        }

        if (!string.IsNullOrWhiteSpace(input.CountryCode) && !rule.AppliesToCountry(input.CountryCode))
        {
            result.Applied = false;
            return result;
        }

        var companyAmount = rule.Calculate(input.Value);
        var docAmount = rule.CalculateInDocumentCurrency(input.Value, conversionRate);
        result.CompanyCurrencyAmount = companyAmount;
        result.DocumentCurrencyAmount = docAmount;
        result.Applied = true;
        return result;
    }

    private async Task ValidateAccountAsync(ShippingRule rule, Guid companyId, Guid accountId)
    {
        // Per ERPNext PR #59142: validate shipping rule account company, leaf status, and active status
        if (accountId == Guid.Empty)
            return;

        var accountRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Accounting.Entities.Account, Guid>>();
        var account = await accountRepo.FindAsync(accountId);
        if (account == null)
            return;

        if (companyId != Guid.Empty)
        {
            rule.ValidateAccountCompany(account);
        }
        if (account.IsGroup)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AccountIsGroup)
                .WithData("accountCode", account.AccountCode)
                .WithData("accountName", account.AccountName);
        }
        if (!account.IsActive)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Account '{account.AccountCode} - {account.AccountName}' is disabled.");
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
                .WithData("documentCompany", companyId);
        }
        if (cc.IsGroup)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Cost Center '{cc.Name}' cannot be a group.");
        }
        if (!cc.IsActive)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Cost Center '{cc.Name}' is disabled.");
        }
    }

    private async Task ValidateProjectCompanyAsync(Guid companyId, Guid? projectId)
    {
        if (!projectId.HasValue || projectId.Value == Guid.Empty || LazyServiceProvider == null)
            return;

        var projectRepo = LazyServiceProvider.LazyGetService<IRepository<MyERP.Projects.Entities.Project, Guid>>();
        if (projectRepo == null)
            return;

        var project = await projectRepo.FindAsync(projectId.Value)
            ?? (await projectRepo.GetQueryableAsync())?.FirstOrDefault(p => p.Id == projectId.Value);
        if (project == null)
            return;

        if (companyId != Guid.Empty && project.CompanyId != Guid.Empty && project.CompanyId != companyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("projectCompany", project.CompanyId)
                .WithData("documentCompany", companyId);
        }
    }

    private async Task EnrichDisplayNamesAsync(List<ShippingRuleDto> dtos)
    {
        if (dtos.Count == 0 || LazyServiceProvider == null) return;

        var accountIds = dtos.Where(d => d.AccountId != Guid.Empty).Select(d => d.AccountId).Distinct().ToList();
        if (accountIds.Count > 0)
        {
            var accountRepo = LazyServiceProvider.LazyGetService<IRepository<Accounting.Entities.Account, Guid>>();
            if (accountRepo != null)
            {
                var accQuery = await accountRepo.GetQueryableAsync();
                if (accQuery != null)
                {
                    var accMap = accQuery
                        .Where(a => accountIds.Contains(a.Id))
                        .ToDictionary(a => a.Id, a => $"{a.AccountCode} - {a.AccountName}");
                    foreach (var dto in dtos)
                    {
                        if (accMap.TryGetValue(dto.AccountId, out var name))
                            dto.AccountName = name;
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
                var ccQuery = await ccRepo.GetQueryableAsync();
                if (ccQuery != null)
                {
                    var ccMap = ccQuery
                        .Where(c => ccIds.Contains(c.Id))
                        .ToDictionary(c => c.Id, c => c.Name);
                    foreach (var dto in dtos)
                    {
                        if (dto.CostCenterId.HasValue && ccMap.TryGetValue(dto.CostCenterId.Value, out var name))
                            dto.CostCenterName = name;
                    }
                }
            }
        }

        var projectIds = dtos.Where(d => d.ProjectId.HasValue).Select(d => d.ProjectId!.Value).Distinct().ToList();
        if (projectIds.Count > 0)
        {
            var projectRepo = LazyServiceProvider.LazyGetService<IRepository<Projects.Entities.Project, Guid>>();
            if (projectRepo != null)
            {
                var projQuery = await projectRepo.GetQueryableAsync();
                if (projQuery != null)
                {
                    var projMap = projQuery
                        .Where(p => projectIds.Contains(p.Id))
                        .ToDictionary(p => p.Id, p => p.ProjectName);
                    foreach (var dto in dtos)
                    {
                        if (dto.ProjectId.HasValue && projMap.TryGetValue(dto.ProjectId.Value, out var name))
                            dto.ProjectName = name;
                    }
                }
            }
        }
    }

    private async Task LogActivityAsync(ShippingRule rule, string action, string fromStatus, string toStatus, string message)
    {
        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo == null) return;

        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "ShippingRule", rule.Id,
            action, rule.CompanyId ?? Guid.Empty,
            rule.Label, fromStatus, toStatus, CurrentUser.Id,
            message, CurrentTenant.Id));
    }
}
