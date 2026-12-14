using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Permissions;
using MyERP.Tax.Entities;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Tax;

/// <summary>
/// Manages Sales/Purchase Tax Charges Templates — reusable tax configurations for transactions.
/// Per ERPNext: auto-loaded into SO/PO/SI/PI when template is selected or default applies.
/// </summary>
[Authorize]
public class TaxChargesTemplateAppService : ApplicationService, ITaxChargesTemplateAppService
{
    private readonly IRepository<TaxChargesTemplate, Guid> _repository;

    public TaxChargesTemplateAppService(IRepository<TaxChargesTemplate, Guid> repository)
    {
        _repository = repository;
    }

    /// <summary>Get all templates, optionally filtered by type and company.</summary>
    public async Task<PagedResultDto<TaxChargesTemplateDto>> GetListAsync(GetTaxTemplateListDto input)
    {
        // TaxChargesTemplate.Rows has no EF AutoInclude — plain GetQueryableAsync()/GetAsync()
        // never loads it, so every template came back with an empty Rows collection everywhere
        // in this file. Silently applied zero tax lines whenever a Sales/Purchase Invoice
        // auto-loaded its default template (GetDefaultAsync), and made the edit form for any
        // template look like all its rows had been deleted (GetAsync).
        var query = await _repository.WithDetailsAsync(t => t.Rows);

        if (input.CompanyId.HasValue)
            query = query.Where(t => t.CompanyId == input.CompanyId.Value);
        if (input.TemplateType.HasValue)
            query = query.Where(t => t.TemplateType == input.TemplateType.Value);
        if (!string.IsNullOrWhiteSpace(input.Filter))
            query = query.Where(t => t.Name.Contains(input.Filter));

        var totalCount = query.Count();
        var items = query
            .OrderBy(t => t.Name)
            .Skip(input.SkipCount)
            .Take(input.MaxResultCount)
            .ToList();

        return new PagedResultDto<TaxChargesTemplateDto>(totalCount, items.Select(MapToDto).ToList());
    }

    /// <summary>Get a single template with all rows.</summary>
    public async Task<TaxChargesTemplateDto> GetAsync(Guid id)
    {
        var template = (await _repository.WithDetailsAsync(t => t.Rows)).First(t => t.Id == id);
        return MapToDto(template);
    }

    /// <summary>
    /// Get the default template for a transaction type in a company.
    /// Used to auto-populate tax rows when creating new invoices/orders.
    /// </summary>
    public async Task<TaxChargesTemplateDto?> GetDefaultAsync(Guid companyId, TaxTemplateType templateType, Guid? taxCategoryId = null)
    {
        var query = await _repository.WithDetailsAsync(t => t.Rows);
        var template = query
            .Where(t => t.CompanyId == companyId
                     && t.TemplateType == templateType
                     && t.IsDefault
                     && t.IsEnabled)
            .Where(t => taxCategoryId == null || t.TaxCategoryId == taxCategoryId)
            .FirstOrDefault();

        return template != null ? MapToDto(template) : null;
    }

    /// <summary>
    /// Get active templates for dropdown selection in transaction forms.
    /// Per DO-NOT: disabled templates cannot be used on new transactions.
    /// </summary>
    public async Task<List<TaxChargesTemplateDto>> GetActiveTemplatesAsync(Guid companyId, TaxTemplateType templateType)
    {
        var query = await _repository.WithDetailsAsync(t => t.Rows);
        return query
            .Where(t => t.CompanyId == companyId && t.TemplateType == templateType && t.IsEnabled)
            .OrderBy(t => t.Name)
            .ToList()
            .Select(MapToDto)
            .ToList();
    }

    /// <summary>Create a new tax template.</summary>
    [Authorize(MyERPPermissions.TaxTemplates.Create)]
    public async Task<TaxChargesTemplateDto> CreateAsync(CreateTaxChargesTemplateDto input)
    {
        if (input.Rows == null || input.Rows.Count == 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustHaveItems);
        }

        var template = new TaxChargesTemplate(
            GuidGenerator.Create(), input.CompanyId, input.Name, input.TemplateType, CurrentTenant.Id)
        {
            TaxCategoryId = input.TaxCategoryId,
            IsDefault = input.IsDefault,
            IsEnabled = true,
        };

        foreach (var row in input.Rows)
        {
            template.AddRow(new TaxChargesTemplateRow(
                GuidGenerator.Create(), template.Id, row.ChargeType, row.Rate, row.AccountId, row.Description)
            {
                TaxCategory = row.TaxCategory ?? "Total",
                ReferenceRowIndex = row.ReferenceRowIndex,
                IncludedInPrintRate = row.IncludedInPrintRate,
                AccountName = row.AccountName,
                CostCenterId = row.CostCenterId,
            });
        }

        template.Validate();
        await ValidateTaxRowAccountsAsync(template.CompanyId, input.Rows);
        await ValidateTaxRowCostCentersAsync(template.CompanyId, input.Rows);

        // Enforce unique default per (company, template_type, tax_category)
        if (template.IsDefault)
            await ClearOtherDefaultsAsync(template);

        await _repository.InsertAsync(template);

        var activityLogRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "TaxChargesTemplate", template.Id,
            "Created", template.CompanyId,
            template.Name, "Draft", "Active", CurrentUser.Id,
            $"Tax charges template '{template.Name}' created", CurrentTenant.Id));

        return MapToDto(template);
    }

    /// <summary>Update an existing tax template.</summary>
    [Authorize(MyERPPermissions.TaxTemplates.Edit)]
    public async Task<TaxChargesTemplateDto> UpdateAsync(Guid id, CreateTaxChargesTemplateDto input)
    {
        if (input.Rows == null || input.Rows.Count == 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustHaveItems);
        }

        var template = (await _repository.WithDetailsAsync(t => t.Rows)).First(t => t.Id == id);

        template.Name = input.Name;
        template.TaxCategoryId = input.TaxCategoryId;
        template.IsDefault = input.IsDefault;

        template.ClearRows();
        foreach (var row in input.Rows)
        {
            template.AddRow(new TaxChargesTemplateRow(
                GuidGenerator.Create(), template.Id, row.ChargeType, row.Rate, row.AccountId, row.Description)
            {
                TaxCategory = row.TaxCategory ?? "Total",
                ReferenceRowIndex = row.ReferenceRowIndex,
                IncludedInPrintRate = row.IncludedInPrintRate,
                AccountName = row.AccountName,
                CostCenterId = row.CostCenterId,
            });
        }

        template.Validate();
        await ValidateTaxRowAccountsAsync(template.CompanyId, input.Rows);
        await ValidateTaxRowCostCentersAsync(template.CompanyId, input.Rows);

        if (template.IsDefault)
            await ClearOtherDefaultsAsync(template);

        await _repository.UpdateAsync(template);

        var activityLogRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "TaxChargesTemplate", template.Id,
            "Updated", template.CompanyId,
            template.Name, "Active", "Active", CurrentUser.Id,
            $"Tax charges template '{template.Name}' updated", CurrentTenant.Id));

        return MapToDto(template);
    }

    /// <summary>Delete a tax template.</summary>
    [Authorize(MyERPPermissions.TaxTemplates.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        await _repository.DeleteAsync(id);
    }

    /// <summary>
    /// Rejects group accounts, foreign-company accounts, and Receivable/Payable party accounts
    /// used as Tax &amp; Charges account (ERPNext PR #66608: sales_taxes_and_charges_template.py / taxes.py).
    /// </summary>
    private async Task ValidateTaxRowAccountsAsync(Guid companyId, IReadOnlyList<CreateTaxChargesTemplateRowDto> rows)
    {
        var accountRepo = LazyServiceProvider?.LazyGetService<IRepository<Accounting.Entities.Account, Guid>>();
        if (accountRepo == null) return;

        var accountIds = rows
            .Where(r => r.AccountId.HasValue && r.AccountId.Value != Guid.Empty)
            .Select(r => r.AccountId!.Value)
            .Distinct()
            .ToList();
        if (accountIds.Count == 0) return;

        var query = await accountRepo.GetQueryableAsync();
        var accountsById = query.Where(a => accountIds.Contains(a.Id)).ToDictionary(a => a.Id);

        for (int i = 0; i < rows.Count; i++)
        {
            var accountId = rows[i].AccountId;
            if (accountId.HasValue && accountsById.TryGetValue(accountId.Value, out var account))
            {
                if (companyId != Guid.Empty && account.CompanyId != Guid.Empty && account.CompanyId != companyId)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                        .WithData("accountCompany", account.CompanyId)
                        .WithData("templateCompany", companyId);
                }
                if (account.IsGroup)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.AccountIsGroup)
                        .WithData("accountCode", account.AccountCode)
                        .WithData("accountName", account.AccountName);
                }
                Core.DomainServices.TransactionValidationService.ValidateAccountIsNotPartyAccount(
                    i + 1,
                    account.AccountName,
                    account.AccountSubType,
                    "Tax");
            }
        }
    }

    /// <summary>Toggle template enabled/disabled state.</summary>
    [Authorize(MyERPPermissions.TaxTemplates.Edit)]
    public async Task<TaxChargesTemplateDto> ToggleEnabledAsync(Guid id)
    {
        var template = (await _repository.WithDetailsAsync(t => t.Rows)).First(t => t.Id == id);
        template.IsEnabled = !template.IsEnabled;
        if (!template.IsEnabled) template.IsDefault = false; // Disabled cannot be default
        await _repository.UpdateAsync(template);

        var activityLogRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "TaxChargesTemplate", template.Id,
            template.IsEnabled ? "Enabled" : "Disabled", template.CompanyId,
            template.Name, template.IsEnabled ? "Disabled" : "Enabled", template.IsEnabled ? "Enabled" : "Disabled", CurrentUser.Id,
            $"Tax charges template '{template.Name}' {(template.IsEnabled ? "enabled" : "disabled")}", CurrentTenant.Id));

        return MapToDto(template);
    }

    private async Task ClearOtherDefaultsAsync(TaxChargesTemplate template)
    {
        var query = await _repository.GetQueryableAsync();
        var otherDefaults = query
            .Where(t => t.CompanyId == template.CompanyId
                     && t.TemplateType == template.TemplateType
                     && t.IsDefault
                     && t.Id != template.Id
                     && (template.TaxCategoryId == null || t.TaxCategoryId == template.TaxCategoryId))
            .ToList();

        foreach (var other in otherDefaults)
        {
            other.IsDefault = false;
            await _repository.UpdateAsync(other);
        }
    }

    private static TaxChargesTemplateDto MapToDto(TaxChargesTemplate t) => new()
    {
        Id = t.Id,
        CompanyId = t.CompanyId,
        Name = t.Name,
        TemplateType = t.TemplateType,
        TaxCategoryId = t.TaxCategoryId,
        IsDefault = t.IsDefault,
        IsEnabled = t.IsEnabled,
        Rows = t.Rows.OrderBy(r => r.RowIndex).Select(r => new TaxChargesTemplateRowDto
        {
            Id = r.Id,
            RowIndex = r.RowIndex,
            ChargeType = r.ChargeType,
            Rate = r.Rate,
            AccountId = r.AccountId,
            AccountName = r.AccountName,
            TaxCategory = r.TaxCategory,
            ReferenceRowIndex = r.ReferenceRowIndex,
            IncludedInPrintRate = r.IncludedInPrintRate,
            Description = r.Description,
            CostCenterId = r.CostCenterId,
        }).ToList(),
    };

    private async Task ValidateTaxRowCostCentersAsync(Guid companyId, IReadOnlyList<CreateTaxChargesTemplateRowDto> rows)
    {
        if (LazyServiceProvider == null)
            return;

        var ccRepo = LazyServiceProvider.LazyGetService<IRepository<MyERP.Accounting.Entities.CostCenter, Guid>>();
        if (ccRepo == null)
            return;

        var ccIds = rows
            .Where(r => r.CostCenterId.HasValue && r.CostCenterId.Value != Guid.Empty)
            .Select(r => r.CostCenterId!.Value)
            .Distinct()
            .ToList();

        foreach (var ccId in ccIds)
        {
            var cc = await ccRepo.FindAsync(ccId)
                ?? (await ccRepo.GetQueryableAsync())?.FirstOrDefault(c => c.Id == ccId);
            if (cc == null)
                continue;

            if (companyId != Guid.Empty && cc.CompanyId != Guid.Empty && cc.CompanyId != companyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("costCenterCompany", cc.CompanyId)
                    .WithData("templateCompany", companyId);
            }
            if (cc.IsGroup)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Cost Center '{cc.Name}' cannot be a group.");
            }
        }
    }
}
