using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Permissions;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using MyERP.Shared;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Entities;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Sales;

[Authorize(MyERPPermissions.PromotionalSchemes.Default)]
public class PromotionalSchemeAppService : ApplicationService, IPromotionalSchemeAppService
{
    private readonly IRepository<PromotionalScheme, Guid> _repository;
    private readonly IRepository<PricingRule, Guid> _pricingRuleRepository;
    private readonly PromotionalSchemeService _schemeService;

    public PromotionalSchemeAppService(
        IRepository<PromotionalScheme, Guid> repository,
        IRepository<PricingRule, Guid> pricingRuleRepository,
        PromotionalSchemeService schemeService)
    {
        _repository = repository;
        _pricingRuleRepository = pricingRuleRepository;
        _schemeService = schemeService;
    }

    public async Task<PagedResultDto<PromotionalSchemeDto>> GetListAsync(CompanyFilteredPagedRequestDto input)
    {
        var query = (await _repository.WithDetailsAsync()).AsQueryable();
        if (input.CompanyId.HasValue)
            query = query.Where(s => s.CompanyId == input.CompanyId.Value);

        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var f = input.Filter.Trim().ToLower();
            query = query.Where(s => s.Title.ToLower().Contains(f));
        }

        if (!string.IsNullOrWhiteSpace(input.Status))
        {
            if (string.Equals(input.Status, "Active", StringComparison.OrdinalIgnoreCase))
                query = query.Where(s => !s.IsDisabled);
            else if (string.Equals(input.Status, "Disabled", StringComparison.OrdinalIgnoreCase))
                query = query.Where(s => s.IsDisabled);
        }

        var totalCount = query.Count();
        var items = query.OrderByDescending(s => s.CreationTime)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();

        var dtos = items.Select(s => ObjectMapper.Map<PromotionalScheme, PromotionalSchemeDto>(s)).ToList();
        await FillGeneratedRuleCountsAsync(dtos);
        return new PagedResultDto<PromotionalSchemeDto>(totalCount, dtos);
    }

    public async Task<PromotionalSchemeDto> GetAsync(Guid id)
    {
        var scheme = (await _repository.WithDetailsAsync()).FirstOrDefault(s => s.Id == id)
            ?? throw new EntityNotFoundException(typeof(PromotionalScheme), id);
        var dto = ObjectMapper.Map<PromotionalScheme, PromotionalSchemeDto>(scheme);
        await FillGeneratedRuleCountsAsync(new[] { dto });
        return dto;
    }

    [Authorize(MyERPPermissions.PromotionalSchemes.Create)]
    public async Task<PromotionalSchemeDto> CreateAsync(CreateUpdatePromotionalSchemeDto input)
    {
        ValidateInput(input);

        var scheme = new PromotionalScheme(GuidGenerator.Create(), input.CompanyId, input.Title.Trim(), input.ApplyOn, CurrentTenant.Id);
        ApplyInput(scheme, input);
        scheme.Validate();

        await _repository.InsertAsync(scheme, autoSave: true);
        var generatedCount = await _schemeService.RegeneratePricingRulesAsync(scheme);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "PromotionalScheme", scheme.Id,
                "Created", scheme.CompanyId,
                scheme.Title, "Draft", scheme.IsDisabled ? "Disabled" : "Active", CurrentUser.Id,
                $"Promotional scheme '{scheme.Title}' created ({generatedCount} pricing rule(s))", CurrentTenant.Id));
        }

        var dto = ObjectMapper.Map<PromotionalScheme, PromotionalSchemeDto>(scheme);
        dto.GeneratedRuleCount = generatedCount;
        return dto;
    }

    [Authorize(MyERPPermissions.PromotionalSchemes.Edit)]
    public async Task<PromotionalSchemeDto> UpdateAsync(Guid id, CreateUpdatePromotionalSchemeDto input)
    {
        ValidateInput(input);

        var scheme = (await _repository.WithDetailsAsync()).FirstOrDefault(s => s.Id == id)
            ?? throw new EntityNotFoundException(typeof(PromotionalScheme), id);

        scheme.Title = input.Title.Trim();
        scheme.ApplyOn = input.ApplyOn;
        ApplyInput(scheme, input);
        scheme.Validate();

        await _repository.UpdateAsync(scheme, autoSave: true);
        var generatedCount = await _schemeService.RegeneratePricingRulesAsync(scheme);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "PromotionalScheme", scheme.Id,
                "Updated", scheme.CompanyId,
                scheme.Title, "Active", scheme.IsDisabled ? "Disabled" : "Active", CurrentUser.Id,
                $"Promotional scheme '{scheme.Title}' updated ({generatedCount} pricing rule(s))", CurrentTenant.Id));
        }

        var dto = ObjectMapper.Map<PromotionalScheme, PromotionalSchemeDto>(scheme);
        dto.GeneratedRuleCount = generatedCount;
        return dto;
    }

    [Authorize(MyERPPermissions.PromotionalSchemes.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        await _schemeService.DeleteGeneratedRulesAsync(id);
        await _repository.DeleteAsync(id);
    }

    public async Task<List<PricingRuleDto>> GetGeneratedPricingRulesAsync(Guid id)
    {
        var exists = (await _repository.GetQueryableAsync()).Any(s => s.Id == id);
        if (!exists)
            throw new EntityNotFoundException(typeof(PromotionalScheme), id);

        var query = await _pricingRuleRepository.GetQueryableAsync();
        var rules = query
            .Where(r => r.PromotionalSchemeId == id)
            .OrderByDescending(r => r.Priority)
            .ThenBy(r => r.Title)
            .ToList();

        return rules.Select(r => ObjectMapper.Map<PricingRule, PricingRuleDto>(r)).ToList();
    }

    [Authorize(MyERPPermissions.PromotionalSchemes.Edit)]
    public async Task<PromotionalSchemeDto> RegeneratePricingRulesAsync(Guid id)
    {
        var scheme = (await _repository.WithDetailsAsync()).FirstOrDefault(s => s.Id == id)
            ?? throw new EntityNotFoundException(typeof(PromotionalScheme), id);

        var generatedCount = await _schemeService.RegeneratePricingRulesAsync(scheme);

        var dto = ObjectMapper.Map<PromotionalScheme, PromotionalSchemeDto>(scheme);
        dto.GeneratedRuleCount = generatedCount;
        return dto;
    }

    [Authorize(MyERPPermissions.PromotionalSchemes.Edit)]
    public async Task<PromotionalSchemeDto> SetDisabledAsync(Guid id, bool isDisabled)
    {
        var scheme = (await _repository.WithDetailsAsync()).FirstOrDefault(s => s.Id == id)
            ?? throw new EntityNotFoundException(typeof(PromotionalScheme), id);

        var previous = scheme.IsDisabled ? "Disabled" : "Active";
        scheme.IsDisabled = isDisabled;
        if (!isDisabled)
        {
            scheme.Validate();
        }

        await _repository.UpdateAsync(scheme, autoSave: true);
        await _schemeService.SyncDisabledStateAsync(scheme);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "PromotionalScheme", scheme.Id,
                isDisabled ? "Disabled" : "Enabled", scheme.CompanyId,
                scheme.Title, previous, isDisabled ? "Disabled" : "Active", CurrentUser.Id,
                $"Promotional scheme '{scheme.Title}' {(isDisabled ? "disabled" : "enabled")}", CurrentTenant.Id));
        }

        var dto = ObjectMapper.Map<PromotionalScheme, PromotionalSchemeDto>(scheme);
        await FillGeneratedRuleCountsAsync(new[] { dto });
        return dto;
    }

    private static void ValidateInput(CreateUpdatePromotionalSchemeDto input)
    {
        if (string.IsNullOrWhiteSpace(input.Title))
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Promotional Scheme title is required.");
        }

        if (input.ValidUpto.HasValue && input.ValidFrom.HasValue && input.ValidUpto.Value < input.ValidFrom.Value)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.InvalidDateRange);
        }

        foreach (var s in input.PriceDiscountSlabs)
        {
            if (s.DiscountPercentage < 0 || s.DiscountPercentage > 100)
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.InvalidDiscountPercentage);
            }

            if (s.DiscountAmount < 0 || s.Rate < 0 || s.MinQty < 0 || s.MaxQty < 0 || s.MinAmount < 0 || s.MaxAmount < 0)
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                    .WithData("field", "PriceDiscountSlabs");
            }
        }

        foreach (var s in input.ProductDiscountSlabs)
        {
            if (s.FreeQty <= 0)
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                    .WithData("field", "FreeQty");
            }

            if (s.FreeItemRate < 0 || s.MinQty < 0 || s.MaxQty < 0 || s.MinAmount < 0 || s.MaxAmount < 0 || s.RecurseFor < 0)
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                    .WithData("field", "ProductDiscountSlabs");
            }
        }
    }

    private static void ApplyInput(PromotionalScheme scheme, CreateUpdatePromotionalSchemeDto input)
    {
        scheme.CompanyId = input.CompanyId;
        scheme.IsDisabled = input.IsDisabled;
        scheme.MixedConditions = input.MixedConditions;
        scheme.IsCumulative = input.IsCumulative;
        scheme.ApplyRuleOnOtherItem = input.ApplyRuleOnOtherItem;
        scheme.OtherApplyOn = input.ApplyRuleOnOtherItem ? input.OtherApplyOn : null;
        scheme.OtherTargetId = input.ApplyRuleOnOtherItem ? input.OtherTargetId : null;
        scheme.Selling = input.Selling;
        scheme.Buying = input.Buying;
        scheme.ApplicableFor = input.ApplicableFor;
        scheme.ValidFrom = input.ValidFrom;
        scheme.ValidUpto = input.ValidUpto;
        scheme.CurrencyId = input.CurrencyId;

        scheme.ClearTargets();
        foreach (var t in input.Targets)
            scheme.AddTarget(t.TargetId, t.TargetName);

        scheme.ClearParties();
        foreach (var p in input.Parties)
            scheme.AddParty(p.PartyId, p.PartyName);

        scheme.ClearPriceDiscountSlabs();
        foreach (var s in input.PriceDiscountSlabs)
            scheme.AddPriceDiscountSlab((PricingRuleType)s.RateOrDiscount, s.DiscountPercentage, s.DiscountAmount,
                s.Rate, s.MinQty, s.MaxQty, s.MinAmount, s.MaxAmount, s.Priority, s.WarehouseId, s.Description, s.IsDisabled);

        scheme.ClearProductDiscountSlabs();
        foreach (var s in input.ProductDiscountSlabs)
            scheme.AddProductDiscountSlab(s.FreeItemId, s.FreeQty, s.FreeItemRate, s.SameItem,
                s.MinQty, s.MaxQty, s.MinAmount, s.MaxAmount, s.Priority, s.WarehouseId, s.Description,
                s.IsRecursive, s.RecurseFor, s.RoundFreeQty, s.IsDisabled);
    }

    private async Task FillGeneratedRuleCountsAsync(IReadOnlyCollection<PromotionalSchemeDto> dtos)
    {
        if (!dtos.Any()) return;
        var schemeIds = dtos.Select(d => d.Id).ToList();
        var query = await _pricingRuleRepository.GetQueryableAsync();
        var counts = query.Where(r => r.PromotionalSchemeId.HasValue && schemeIds.Contains(r.PromotionalSchemeId!.Value))
            .GroupBy(r => r.PromotionalSchemeId!.Value)
            .Select(g => new { SchemeId = g.Key, Count = g.Count() })
            .ToList();

        foreach (var dto in dtos)
            dto.GeneratedRuleCount = counts.FirstOrDefault(c => c.SchemeId == dto.Id)?.Count ?? 0;
    }
}
