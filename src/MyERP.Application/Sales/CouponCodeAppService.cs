using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Core;
using MyERP.Permissions;
using MyERP.Sales.Entities;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Sales;

/// <summary>
/// Application service for Coupon Code management.
/// Coupons link to Pricing Rules to provide discounts.
/// </summary>
[Authorize(MyERPPermissions.SalesInvoices.Default)]
public class CouponCodeAppService : ApplicationService, ICouponCodeAppService
{
    private readonly IRepository<CouponCode, Guid> _repository;
    private readonly IRepository<PricingRule, Guid> _pricingRuleRepository;

    public CouponCodeAppService(
        IRepository<CouponCode, Guid> repository,
        IRepository<PricingRule, Guid> pricingRuleRepository)
    {
        _repository = repository;
        _pricingRuleRepository = pricingRuleRepository;
    }

    public async Task<PagedResultDto<CouponCodeDto>> GetListAsync(GetCouponCodeListDto input)
    {
        var query = await _repository.GetQueryableAsync();

        if (input.CompanyId.HasValue)
            query = query.Where(x => !x.CompanyId.HasValue || x.CompanyId == input.CompanyId.Value);

        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var f = input.Filter.Trim().ToLower();
            query = query.Where(x => x.Code.ToLower().Contains(f) || x.CouponName.ToLower().Contains(f));
        }

        if (input.CouponType.HasValue)
            query = query.Where(x => x.CouponType == input.CouponType.Value);

        if (input.IsEnabled.HasValue)
            query = query.Where(x => x.IsEnabled == input.IsEnabled.Value);

        var totalCount = query.Count();
        var items = query
            .OrderByDescending(x => x.CreationTime)
            .Skip(input.SkipCount)
            .Take(input.MaxResultCount)
            .ToList();

        var dtos = items.Select(ObjectMapper.Map<CouponCode, CouponCodeDto>).ToList();
        await EnrichDisplayNamesAsync(dtos);
        return new PagedResultDto<CouponCodeDto>(totalCount, dtos);
    }

    public async Task<CouponCodeDto> GetAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        var dto = ObjectMapper.Map<CouponCode, CouponCodeDto>(entity);
        await EnrichDisplayNamesAsync(new List<CouponCodeDto> { dto });
        return dto;
    }

    [Authorize(MyERPPermissions.SalesInvoices.Create)]
    public async Task<CouponCodeDto> CreateAsync(CreateCouponCodeDto input)
    {
        if (input.ValidUpto.HasValue && input.ValidFrom.HasValue && input.ValidUpto.Value < input.ValidFrom.Value)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidDateRange);
        }

        if (input.MaximumUse < 0 || input.MaximumUsePerCustomer < 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", "MaximumUse/MaximumUsePerCustomer");
        }

        // Validate pricing rule exists and is not disabled (ERPNext commit 1db5df0d6d)
        var rule = await _pricingRuleRepository.FindAsync(input.PricingRuleId);
        if (rule == null)
            throw new BusinessException("MyERP:03018").WithData("pricingRuleId", input.PricingRuleId);

        if (rule.IsDisabled)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Pricing Rule '{rule.Title}' is disabled.");
        }

        if (input.CouponType == CouponType.GiftCard && !input.CustomerId.HasValue)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Please select the customer for Gift Card coupon.");
        }

        var couponName = input.CouponName.Trim();
        var existingQuery = await _repository.GetQueryableAsync();

        // Generate code if not provided, avoiding collisions (ERPNext commit 8fa3f79311)
        var code = input.Code?.Trim().ToUpperInvariant();
        if (!string.IsNullOrWhiteSpace(code))
        {
            if (existingQuery.Any(x => x.Code.ToUpper() == code))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Coupon Code '{code}' already exists.");
            }
        }
        else if (input.CouponType == CouponType.GiftCard)
        {
            do
            {
                code = CouponCode.GenerateGiftCardCode();
            } while (existingQuery.Any(x => x.Code == code));
        }
        else
        {
            var prefix = CouponCode.GeneratePromotionalCode(couponName);
            code = prefix;
            while (string.IsNullOrEmpty(code) || existingQuery.Any(x => x.Code == code))
            {
                code = prefix + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
            }
        }

        var entity = new CouponCode(
            GuidGenerator.Create(),
            code,
            couponName,
            input.CouponType,
            input.PricingRuleId,
            CurrentTenant.Id);

        entity.CompanyId = input.CompanyId;
        entity.MaximumUse = input.CouponType == CouponType.GiftCard ? 1 : input.MaximumUse;
        entity.MaximumUsePerCustomer = input.MaximumUsePerCustomer;
        entity.ValidFrom = input.ValidFrom;
        entity.ValidUpto = input.ValidUpto;
        entity.CustomerId = input.CustomerId;
        entity.Description = input.Description;

        await _repository.InsertAsync(entity, autoSave: true);

        await LogActivityAsync(entity, "Created", "Draft", "Active", $"Coupon code '{entity.Code}' created");

        var dto = ObjectMapper.Map<CouponCode, CouponCodeDto>(entity);
        await EnrichDisplayNamesAsync(new List<CouponCodeDto> { dto });
        return dto;
    }

    [Authorize(MyERPPermissions.SalesInvoices.Edit)]
    public async Task<CouponCodeDto> UpdateAsync(Guid id, UpdateCouponCodeDto input)
    {
        var entity = await _repository.GetAsync(id);

        var rule = await _pricingRuleRepository.FindAsync(input.PricingRuleId);
        if (rule == null)
            throw new BusinessException("MyERP:03018").WithData("pricingRuleId", input.PricingRuleId);

        if (rule.IsDisabled)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Pricing Rule '{rule.Title}' is disabled.");
        }

        entity.UpdateDetails(
            input.CouponName.Trim(),
            input.PricingRuleId,
            input.MaximumUse,
            input.MaximumUsePerCustomer,
            input.ValidFrom,
            input.ValidUpto,
            input.CustomerId,
            input.Description);

        await _repository.UpdateAsync(entity, autoSave: true);
        await LogActivityAsync(entity, "Updated", entity.IsEnabled ? "Active" : "Disabled", entity.IsEnabled ? "Active" : "Disabled",
            $"Coupon code '{entity.Code}' updated");

        var dto = ObjectMapper.Map<CouponCode, CouponCodeDto>(entity);
        await EnrichDisplayNamesAsync(new List<CouponCodeDto> { dto });
        return dto;
    }

    /// <summary>Non-mutating coupon validity preview for UI and pre-checks.</summary>
    public async Task<CouponValidationResultDto> ValidatePreviewAsync(string couponCode, Guid? customerId, DateTime transactionDate)
    {
        var normalized = couponCode?.Trim() ?? string.Empty;
        var coupon = await FindByCodeAsync(normalized);
        if (coupon == null)
        {
            return new CouponValidationResultDto { IsValid = false, CouponCode = normalized, Reason = "Coupon code not found." };
        }

        if (!coupon.IsValid(transactionDate, customerId))
        {
            var reason = !coupon.IsEnabled
                ? "Coupon code is disabled."
                : coupon.CouponType == CouponType.GiftCard && customerId != coupon.CustomerId
                    ? "Gift card belongs to a different customer."
                    : coupon.MaximumUse > 0 && coupon.Used >= coupon.MaximumUse
                        ? "Coupon usage limit reached."
                        : "Coupon is outside its validity period.";
            return new CouponValidationResultDto { IsValid = false, CouponCode = coupon.Code, Reason = reason };
        }

        if (coupon.MaximumUsePerCustomer > 0 && customerId.HasValue)
        {
            var customerUsed = await CountCustomerUsageAsync(coupon.Code, customerId.Value);
            if (!coupon.IsValidForCustomer(transactionDate, customerId, customerUsed))
            {
                return new CouponValidationResultDto
                {
                    IsValid = false,
                    CouponCode = coupon.Code,
                    Reason = $"Customer has reached the per-customer usage limit ({coupon.MaximumUsePerCustomer}).",
                };
            }
        }

        var rule = await _pricingRuleRepository.FindAsync(coupon.PricingRuleId);
        if (rule == null || rule.IsDisabled)
        {
            return new CouponValidationResultDto
            {
                IsValid = false,
                CouponCode = coupon.Code,
                Reason = "Linked Pricing Rule is missing or disabled.",
            };
        }

        var txDay = transactionDate.Date;
        if ((rule.ValidFrom.HasValue && txDay < rule.ValidFrom.Value.Date)
            || (rule.ValidUpto.HasValue && txDay > rule.ValidUpto.Value.Date))
        {
            return new CouponValidationResultDto
            {
                IsValid = false,
                CouponCode = coupon.Code,
                Reason = $"Linked Pricing Rule '{rule.Title}' is outside its validity period.",
            };
        }

        return new CouponValidationResultDto
        {
            IsValid = true,
            CouponCode = coupon.Code,
            PricingRuleId = rule.Id,
            PricingRuleTitle = rule.Title,
            DiscountPercentage = rule.DiscountPercentage,
            DiscountAmount = rule.DiscountAmount,
        };
    }

    /// <summary>Validate and record coupon usage (called during SO/SI creation).</summary>
    [Authorize(MyERPPermissions.SalesInvoices.Edit)]
    public async Task<Guid> ValidateAndApplyAsync(string couponCode, Guid? customerId, DateTime transactionDate)
    {
        var coupon = await FindByCodeAsync(couponCode);

        if (coupon == null)
            throw new BusinessException("MyERP:03019").WithData("couponCode", couponCode);

        if (!coupon.IsValid(transactionDate, customerId))
            throw new BusinessException("MyERP:03020").WithData("couponCode", couponCode);

        if (coupon.MaximumUsePerCustomer > 0 && customerId.HasValue)
        {
            var customerUsed = await CountCustomerUsageAsync(coupon.Code, customerId.Value);
            if (!coupon.IsValidForCustomer(transactionDate, customerId, customerUsed))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("couponCode", coupon.Code)
                    .WithData("detail", $"Customer has reached the per-customer usage limit ({coupon.MaximumUsePerCustomer}) for coupon '{coupon.Code}'.");
            }
        }

        var rule = await _pricingRuleRepository.FindAsync(coupon.PricingRuleId);
        if (rule == null)
            throw new BusinessException("MyERP:03018").WithData("pricingRuleId", coupon.PricingRuleId);
        if (rule.IsDisabled)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Pricing Rule '{rule.Title}' is disabled.");
        }
        var txDay = transactionDate.Date;
        if ((rule.ValidFrom.HasValue && txDay < rule.ValidFrom.Value.Date)
            || (rule.ValidUpto.HasValue && txDay > rule.ValidUpto.Value.Date))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Pricing Rule '{rule.Title}' is outside its validity period.");
        }

        coupon.RecordUse();
        await _repository.UpdateAsync(coupon, autoSave: true);

        return coupon.PricingRuleId;
    }

    /// <summary>Reverse coupon usage (called on document cancel or manual adjustment).</summary>
    [Authorize(MyERPPermissions.SalesInvoices.Edit)]
    public async Task ReverseUsageAsync(string couponCode)
    {
        var coupon = await FindByCodeAsync(couponCode);
        if (coupon != null)
        {
            coupon.ReverseUse();
            await _repository.UpdateAsync(coupon, autoSave: true);
        }
    }

    [Authorize(MyERPPermissions.SalesInvoices.Edit)]
    public async Task ToggleAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        entity.IsEnabled = !entity.IsEnabled;
        await _repository.UpdateAsync(entity, autoSave: true);

        await LogActivityAsync(
            entity,
            entity.IsEnabled ? "Enabled" : "Disabled",
            entity.IsEnabled ? "Disabled" : "Enabled",
            entity.IsEnabled ? "Enabled" : "Disabled",
            $"Coupon code '{entity.Code}' {(entity.IsEnabled ? "enabled" : "disabled")}");
    }

    [Authorize(MyERPPermissions.SalesInvoices.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        entity.EnsureCanDelete();
        await _repository.DeleteAsync(entity, autoSave: true);
    }

    private async Task<CouponCode?> FindByCodeAsync(string? couponCode)
    {
        if (string.IsNullOrWhiteSpace(couponCode)) return null;
        var upper = couponCode.Trim().ToUpperInvariant();
        var query = await _repository.GetQueryableAsync();
        return query.FirstOrDefault(x => x.Code.ToUpper() == upper);
    }

    private async Task<int> CountCustomerUsageAsync(string couponCode, Guid customerId)
    {
        if (LazyServiceProvider == null) return 0;
        var upper = couponCode.Trim().ToUpperInvariant();
        var count = 0;

        var soRepo = LazyServiceProvider.LazyGetService<IRepository<SalesOrder, Guid>>();
        if (soRepo != null)
        {
            var soQuery = await soRepo.GetQueryableAsync();
            if (soQuery != null)
            {
                count += soQuery.Count(so =>
                    so.CustomerId == customerId
                    && so.Status != DocumentStatus.Cancelled
                    && so.CouponCode != null
                    && so.CouponCode.ToUpper() == upper);
            }
        }

        var siRepo = LazyServiceProvider.LazyGetService<IRepository<SalesInvoice, Guid>>();
        if (siRepo != null)
        {
            var siQuery = await siRepo.WithDetailsAsync(i => i.Items);
            if (siQuery != null)
            {
                // Count standalone invoices (not linked to a Sales Order, which was already counted above)
                count += siQuery
                    .Where(si =>
                        si.CustomerId == customerId
                        && !si.IsReturn
                        && !si.IsConsolidated
                        && si.Status != DocumentStatus.Cancelled
                        && si.CouponCode != null
                        && si.CouponCode.ToUpper() == upper)
                    .ToList()
                    .Count(si => !si.Items.Any(it => it.SalesOrderItemId.HasValue));
            }
        }

        return count;
    }

    private async Task EnrichDisplayNamesAsync(List<CouponCodeDto> dtos)
    {
        if (dtos.Count == 0) return;

        var ruleIds = dtos.Where(d => d.PricingRuleId != Guid.Empty).Select(d => d.PricingRuleId).Distinct().ToList();
        if (ruleIds.Count > 0)
        {
            var ruleQuery = await _pricingRuleRepository.GetQueryableAsync();
            if (ruleQuery != null)
            {
                var ruleMap = ruleQuery
                    .Where(r => ruleIds.Contains(r.Id))
                    .ToDictionary(r => r.Id, r => r.Title);
                foreach (var dto in dtos)
                {
                    if (ruleMap.TryGetValue(dto.PricingRuleId, out var title))
                        dto.PricingRuleTitle = title;
                }
            }
        }

        var custIds = dtos.Where(d => d.CustomerId.HasValue).Select(d => d.CustomerId!.Value).Distinct().ToList();
        if (custIds.Count > 0 && LazyServiceProvider != null)
        {
            var custRepo = LazyServiceProvider.LazyGetService<IRepository<Customer, Guid>>();
            if (custRepo != null)
            {
                var custQuery = await custRepo.GetQueryableAsync();
                if (custQuery != null)
                {
                    var custMap = custQuery
                        .Where(c => custIds.Contains(c.Id))
                        .ToDictionary(c => c.Id, c => c.Name);
                    foreach (var dto in dtos)
                    {
                        if (dto.CustomerId.HasValue && custMap.TryGetValue(dto.CustomerId.Value, out var name))
                            dto.CustomerName = name;
                    }
                }
            }
        }
    }

    private async Task LogActivityAsync(CouponCode entity, string action, string fromStatus, string toStatus, string message)
    {
        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo == null) return;

        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "CouponCode", entity.Id,
            action, entity.CompanyId ?? Guid.Empty,
            entity.Code, fromStatus, toStatus, CurrentUser.Id,
            message, CurrentTenant.Id));
    }
}
