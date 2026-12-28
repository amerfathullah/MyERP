using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Sales.Entities;
using MyERP.Shared;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Entities;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Sales;

public abstract class PromotionalSchemeAppServiceTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    private readonly IPromotionalSchemeAppService _schemeAppService;
    private readonly IRepository<Company, Guid> _companyRepo;
    private readonly IRepository<Item, Guid> _itemRepo;
    private readonly IRepository<Customer, Guid> _customerRepo;
    private readonly IRepository<PricingRule, Guid> _pricingRuleRepo;

    protected PromotionalSchemeAppServiceTests()
    {
        _schemeAppService = GetRequiredService<IPromotionalSchemeAppService>();
        _companyRepo = GetRequiredService<IRepository<Company, Guid>>();
        _itemRepo = GetRequiredService<IRepository<Item, Guid>>();
        _customerRepo = GetRequiredService<IRepository<Customer, Guid>>();
        _pricingRuleRepo = GetRequiredService<IRepository<PricingRule, Guid>>();
    }

    [Fact]
    public async Task Create_Update_SetDisabled_Filter_And_Delete_EndToEnd()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var company = await _companyRepo.InsertAsync(new Company(Guid.NewGuid(), "Promo Co") { CurrencyCode = "MYR" }, autoSave: true);
            var itemA = await _itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, "PROMO-A", "Promo Item A", ItemType.Goods) { Uom = "Nos" }, autoSave: true);
            var itemB = await _itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, "PROMO-B", "Promo Item B", ItemType.Goods) { Uom = "Nos" }, autoSave: true);
            var customer = await _customerRepo.InsertAsync(new Customer(Guid.NewGuid(), company.Id, "VIP Customer"), autoSave: true);

            // Overlapping slabs rejected
            await Should.ThrowAsync<BusinessException>(() => _schemeAppService.CreateAsync(new CreateUpdatePromotionalSchemeDto
            {
                CompanyId = company.Id,
                Title = "Invalid Overlap",
                ApplyOn = PricingRuleApplyOn.ItemCode,
                Selling = true,
                PriceDiscountSlabs = new List<PromotionalSchemePriceDiscountSlabDto>
                {
                    new() { RateOrDiscount = (int)PricingRuleType.Discount, DiscountPercentage = 5m, MinQty = 1m, MaxQty = 10m, Priority = 1 },
                    new() { RateOrDiscount = (int)PricingRuleType.Discount, DiscountPercentage = 10m, MinQty = 5m, MaxQty = 15m, Priority = 1 },
                },
            }));

            // Valid create with Price slab + Same-Item Product slab (null FreeItemId)
            var created = await _schemeAppService.CreateAsync(new CreateUpdatePromotionalSchemeDto
            {
                CompanyId = company.Id,
                Title = "Holiday Tiered Promo",
                ApplyOn = PricingRuleApplyOn.ItemCode,
                Selling = true,
                ApplicableFor = PromotionalSchemeApplicableFor.Customer,
                Targets = new List<PromotionalSchemeTargetDto> { new() { TargetId = itemA.Id, TargetName = itemA.ItemName } },
                Parties = new List<PromotionalSchemePartyDto> { new() { PartyId = customer.Id, PartyName = customer.Name } },
                PriceDiscountSlabs = new List<PromotionalSchemePriceDiscountSlabDto>
                {
                    new() { RateOrDiscount = (int)PricingRuleType.Discount, DiscountPercentage = 10m, MinQty = 1m, MaxQty = 9m, Priority = 1, Description = "Tier 1" },
                },
                ProductDiscountSlabs = new List<PromotionalSchemeProductDiscountSlabDto>
                {
                    new() { SameItem = true, FreeItemId = null, FreeQty = 1m, MinQty = 10m, MaxQty = 50m, Priority = 1, Description = "Buy 10 Get 1" },
                },
            });

            created.GeneratedRuleCount.ShouldBe(2);

            var rules = await _schemeAppService.GetGeneratedPricingRulesAsync(created.Id);
            rules.Count.ShouldBe(2);
            rules.Any(r => r.Title.Contains("Tier 1") && r.DiscountPercentage == 10m).ShouldBeTrue();
            rules.Any(r => r.Title.Contains("Buy 10 Get 1") && r.RuleType == (int)PricingRuleType.FreeItem).ShouldBeTrue();

            // Update: add second target + disable product slab -> 2 targets * 2 slabs = 4 rules, 2 disabled
            var updated = await _schemeAppService.UpdateAsync(created.Id, new CreateUpdatePromotionalSchemeDto
            {
                CompanyId = company.Id,
                Title = "Holiday Tiered Promo v2",
                ApplyOn = PricingRuleApplyOn.ItemCode,
                Selling = true,
                ApplicableFor = PromotionalSchemeApplicableFor.Customer,
                Targets = new List<PromotionalSchemeTargetDto>
                {
                    new() { TargetId = itemA.Id, TargetName = itemA.ItemName },
                    new() { TargetId = itemB.Id, TargetName = itemB.ItemName },
                },
                Parties = new List<PromotionalSchemePartyDto> { new() { PartyId = customer.Id, PartyName = customer.Name } },
                PriceDiscountSlabs = new List<PromotionalSchemePriceDiscountSlabDto>
                {
                    new() { RateOrDiscount = (int)PricingRuleType.Discount, DiscountPercentage = 12m, MinQty = 1m, MaxQty = 9m, Priority = 1 },
                },
                ProductDiscountSlabs = new List<PromotionalSchemeProductDiscountSlabDto>
                {
                    new() { SameItem = false, FreeItemId = itemB.Id, FreeQty = 2m, MinQty = 10m, MaxQty = 50m, Priority = 1, IsDisabled = true },
                },
            });
            updated.GeneratedRuleCount.ShouldBe(4);

            var rulesAfterUpdate = await _schemeAppService.GetGeneratedPricingRulesAsync(created.Id);
            rulesAfterUpdate.Count.ShouldBe(4);
            rulesAfterUpdate.Count(r => r.IsDisabled).ShouldBe(2);

            // Disable scheme -> all 4 rules disabled + Status=Disabled filter matches
            await _schemeAppService.SetDisabledAsync(created.Id, true);
            (await _schemeAppService.GetGeneratedPricingRulesAsync(created.Id)).All(r => r.IsDisabled).ShouldBeTrue();

            var disabledList = await _schemeAppService.GetListAsync(new CompanyFilteredPagedRequestDto
            {
                CompanyId = company.Id,
                Filter = "v2",
                Status = "Disabled",
            });
            disabledList.TotalCount.ShouldBe(1);

            var activeList = await _schemeAppService.GetListAsync(new CompanyFilteredPagedRequestDto
            {
                CompanyId = company.Id,
                Status = "Active",
            });
            activeList.TotalCount.ShouldBe(0);

            // Re-enable -> preserves slab-level disabled flags (2 active, 2 disabled)
            await _schemeAppService.SetDisabledAsync(created.Id, false);
            var rulesReenabled = await _schemeAppService.GetGeneratedPricingRulesAsync(created.Id);
            rulesReenabled.Count(r => !r.IsDisabled).ShouldBe(2);
            rulesReenabled.Count(r => r.IsDisabled).ShouldBe(2);

            // Delete cascades generated pricing rules and Get throws EntityNotFoundException
            await _schemeAppService.DeleteAsync(created.Id);
            var remainingRules = (await _pricingRuleRepo.GetQueryableAsync()).Where(r => r.PromotionalSchemeId == created.Id).ToList();
            remainingRules.ShouldBeEmpty();
            await Should.ThrowAsync<EntityNotFoundException>(() => _schemeAppService.GetAsync(created.Id));
        });
    }
}
