using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP.Sales;

public class PromotionalSchemeDomainTests
{
    private readonly Guid _companyId = Guid.NewGuid();

    [Fact]
    public void Validate_RejectsOverlappingSlabs_AndAllowsDistinctPriorityOrCumulativeOrDisabled()
    {
        var overlapping = new PromotionalScheme(Guid.NewGuid(), _companyId, "Overlap Scheme", PricingRuleApplyOn.ItemCode)
        {
            Selling = true,
        };
        overlapping.AddPriceDiscountSlab(PricingRuleType.Discount, 10m, 0m, 0m, minQty: 1m, maxQty: 10m, priority: 1);
        overlapping.AddPriceDiscountSlab(PricingRuleType.Discount, 15m, 0m, 0m, minQty: 5m, maxQty: 20m, priority: 1);

        var ex = Should.Throw<BusinessException>(() => overlapping.Validate());
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // Distinct priority resolves conflict
        var distinctPriority = new PromotionalScheme(Guid.NewGuid(), _companyId, "Priority Scheme", PricingRuleApplyOn.ItemCode)
        {
            Selling = true,
        };
        distinctPriority.AddPriceDiscountSlab(PricingRuleType.Discount, 10m, 0m, 0m, minQty: 1m, maxQty: 10m, priority: 1);
        distinctPriority.AddPriceDiscountSlab(PricingRuleType.Discount, 15m, 0m, 0m, minQty: 5m, maxQty: 20m, priority: 2);
        distinctPriority.Validate();

        // Cumulative allows stacking
        overlapping.IsCumulative = true;
        overlapping.Validate();

        // Disabled slab is excluded from overlap check
        var withDisabledSlab = new PromotionalScheme(Guid.NewGuid(), _companyId, "Disabled Slab", PricingRuleApplyOn.ItemCode)
        {
            Selling = true,
        };
        withDisabledSlab.AddPriceDiscountSlab(PricingRuleType.Discount, 10m, 0m, 0m, minQty: 1m, maxQty: 10m, priority: 1);
        withDisabledSlab.AddPriceDiscountSlab(PricingRuleType.Discount, 15m, 0m, 0m, minQty: 5m, maxQty: 20m, priority: 1, isDisabled: true);
        withDisabledSlab.Validate();
    }

    [Fact]
    public void Validate_EnforcesRangesProductSlabGuardsAndOtherItemRequirement()
    {
        var badRange = new PromotionalScheme(Guid.NewGuid(), _companyId, "Bad Range", PricingRuleApplyOn.ItemCode) { Selling = true };
        badRange.AddPriceDiscountSlab(PricingRuleType.Discount, 10m, 0m, 0m, minQty: 20m, maxQty: 10m);
        Should.Throw<BusinessException>(() => badRange.Validate()).Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        var missingFreeItem = new PromotionalScheme(Guid.NewGuid(), _companyId, "Missing Free", PricingRuleApplyOn.ItemCode) { Selling = true };
        missingFreeItem.AddProductDiscountSlab(null, freeQty: 1m, freeItemRate: 0m, sameItem: false);
        Should.Throw<BusinessException>(() => missingFreeItem.Validate()).Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        var badRecursive = new PromotionalScheme(Guid.NewGuid(), _companyId, "Bad Recursive", PricingRuleApplyOn.ItemCode) { Selling = true };
        badRecursive.AddProductDiscountSlab(null, freeQty: 1m, freeItemRate: 0m, sameItem: true, isRecursive: true, recurseFor: 0m);
        Should.Throw<BusinessException>(() => badRecursive.Validate()).Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        var missingOther = new PromotionalScheme(Guid.NewGuid(), _companyId, "Missing Other", PricingRuleApplyOn.ItemCode)
        {
            Selling = true,
            ApplyRuleOnOtherItem = true,
        };
        missingOther.AddPriceDiscountSlab(PricingRuleType.Discount, 5m, 0m, 0m);
        Should.Throw<BusinessException>(() => missingOther.Validate()).Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
    }

    [Fact]
    public async Task RegeneratePricingRules_CrossJoinsTargetsPartiesSlabs_PropagatesCampaignAndDisabled()
    {
        var rules = new List<PricingRule>();
        var ruleRepo = Substitute.For<IRepository<PricingRule, Guid>>();
        ruleRepo.GetQueryableAsync().Returns(_ => Task.FromResult(rules.AsQueryable()));
        ruleRepo.InsertAsync(Arg.Any<PricingRule>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var r = ci.Arg<PricingRule>();
                rules.Add(r);
                return Task.FromResult(r);
            });
        ruleRepo.DeleteAsync(Arg.Any<PricingRule>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                rules.Remove(ci.Arg<PricingRule>());
                return Task.CompletedTask;
            });
        ruleRepo.UpdateAsync(Arg.Any<PricingRule>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<PricingRule>()));

        var service = new PromotionalSchemeService(ruleRepo);
        var scheme = new PromotionalScheme(Guid.NewGuid(), _companyId, "Summer Promo", PricingRuleApplyOn.ItemCode)
        {
            Selling = true,
            ApplicableFor = PromotionalSchemeApplicableFor.Campaign,
        };
        var item1 = Guid.NewGuid();
        var item2 = Guid.NewGuid();
        scheme.AddTarget(item1, "Widget A");
        scheme.AddTarget(item2, "Widget B");
        scheme.AddParty(Guid.NewGuid(), "SUMMER2026");
        scheme.AddPriceDiscountSlab(PricingRuleType.Discount, 10m, 0m, 0m, minQty: 1m, maxQty: 5m, priority: 1);
        scheme.AddProductDiscountSlab(null, freeQty: 1m, freeItemRate: 0m, sameItem: true, minQty: 6m, maxQty: 10m, priority: 1, isDisabled: true);

        var count = await service.RegeneratePricingRulesAsync(scheme);

        count.ShouldBe(4);
        rules.Count.ShouldBe(4);
        rules.All(r => r.Campaign == "SUMMER2026").ShouldBeTrue();
        rules.Count(r => r.IsDisabled).ShouldBe(2);
        rules.Where(r => r.RuleType == PricingRuleType.FreeItem).Select(r => r.FreeItemId).ShouldBe(new Guid?[] { item1, item2 }, ignoreOrder: true);

        // Disabling scheme disables all rules; re-enabling preserves slab-disabled rules
        scheme.IsDisabled = true;
        await service.SyncDisabledStateAsync(scheme);
        rules.All(r => r.IsDisabled).ShouldBeTrue();

        scheme.IsDisabled = false;
        await service.SyncDisabledStateAsync(scheme);
        rules.Count(r => r.IsDisabled).ShouldBe(2);
        rules.Count(r => !r.IsDisabled).ShouldBe(2);
    }
}
