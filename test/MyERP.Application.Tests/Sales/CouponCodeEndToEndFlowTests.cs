using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Sales;

public abstract class CouponCodeEndToEndFlowTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    [Fact]
    public async Task Create_Update_Filter_ValidatePreview_AndBlockDeleteWhenUsed()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var (company, customer, _, rule) = await SeedFixtureAsync("CPCrud", 15m);
            var couponSvc = GetRequiredService<ICouponCodeAppService>();

            var created = await couponSvc.CreateAsync(new CreateCouponCodeDto
            {
                CompanyId = company.Id,
                Code = "welcome15",
                CouponName = "Welcome 15%",
                CouponType = CouponType.Promotional,
                PricingRuleId = rule.Id,
                MaximumUse = 10,
                MaximumUsePerCustomer = 2,
                Description = "New customer promo",
            });
            created.Code.ShouldBe("WELCOME15");
            created.PricingRuleTitle.ShouldBe(rule.Title);
            created.MaximumUsePerCustomer.ShouldBe(2);

            var updated = await couponSvc.UpdateAsync(created.Id, new UpdateCouponCodeDto
            {
                CouponName = "Welcome 15% Updated",
                PricingRuleId = rule.Id,
                MaximumUse = 20,
                MaximumUsePerCustomer = 1,
                Description = "Updated promo",
            });
            updated.CouponName.ShouldBe("Welcome 15% Updated");
            updated.MaximumUse.ShouldBe(20);
            updated.MaximumUsePerCustomer.ShouldBe(1);

            var list = await couponSvc.GetListAsync(new GetCouponCodeListDto
            {
                CompanyId = company.Id,
                Filter = "WELCOME",
                CouponType = CouponType.Promotional,
                IsEnabled = true,
                MaxResultCount = 20,
            });
            list.TotalCount.ShouldBe(1);
            list.Items[0].PricingRuleTitle.ShouldBe(rule.Title);

            // Preview does NOT increment Used
            var preview = await couponSvc.ValidatePreviewAsync("welcome15", customer.Id, DateTime.UtcNow.Date);
            preview.IsValid.ShouldBeTrue();
            preview.DiscountPercentage.ShouldBe(15m);
            (await couponSvc.GetAsync(created.Id)).Used.ShouldBe(0);

            // Apply increments Used, and blocks DeleteAsync
            await couponSvc.ValidateAndApplyAsync("WELCOME15", customer.Id, DateTime.UtcNow.Date);
            (await couponSvc.GetAsync(created.Id)).Used.ShouldBe(1);
            await Should.ThrowAsync<BusinessException>(() => couponSvc.DeleteAsync(created.Id));

            // Reverse decrements Used -> DeleteAsync succeeds
            await couponSvc.ReverseUsageAsync("welcome15");
            (await couponSvc.GetAsync(created.Id)).Used.ShouldBe(0);
            await couponSvc.DeleteAsync(created.Id);
        });
    }

    [Fact]
    public async Task SalesOrder_WithCoupon_AppliesPricingRuleDiscount_AndEnforcesPerCustomerLimit()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var (company, customer, item, rule) = await SeedFixtureAsync("CPSo", 20m);
            var couponSvc = GetRequiredService<ICouponCodeAppService>();
            var soSvc = GetRequiredService<ISalesOrderAppService>();
            var soRepo = GetRequiredService<IRepository<SalesOrder, Guid>>();
            var seriesRepo = GetRequiredService<IRepository<DocumentSeries, Guid>>();

            await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "SO Series", "SalesOrder", "SO-"), autoSave: true);

            var coupon = await couponSvc.CreateAsync(new CreateCouponCodeDto
            {
                CompanyId = company.Id,
                Code = "VIP20",
                CouponName = "VIP 20% Off",
                CouponType = CouponType.Promotional,
                PricingRuleId = rule.Id,
                MaximumUse = 10,
                MaximumUsePerCustomer = 1,
            });

            // 1st SO: 2 * 100 = 200 -> 20% discount -> 2 * 80 = 160
            var so1 = await soSvc.CreateAsync(new CreateSalesOrderDto
            {
                CompanyId = company.Id,
                CustomerId = customer.Id,
                OrderDate = DateTime.UtcNow.Date,
                CouponCode = "vip20",
                Items = new List<CreateSalesOrderItemDto>
                {
                    new() { ItemId = item.Id, Description = item.ItemName, Quantity = 2m, UnitPrice = 100m },
                },
            });

            var persistedSo1 = (await soRepo.WithDetailsAsync(o => o.Items)).First(o => o.Id == so1.Id);
            persistedSo1.GrandTotal.ShouldBe(160m);
            persistedSo1.Items.Single().UnitPrice.ShouldBe(80m);
            (await couponSvc.GetAsync(coupon.Id)).Used.ShouldBe(1);

            // 2nd SO by same customer exceeds MaximumUsePerCustomer = 1 -> rejected
            await Should.ThrowAsync<BusinessException>(() => soSvc.CreateAsync(new CreateSalesOrderDto
            {
                CompanyId = company.Id,
                CustomerId = customer.Id,
                OrderDate = DateTime.UtcNow.Date,
                CouponCode = "VIP20",
                Items = new List<CreateSalesOrderItemDto>
                {
                    new() { ItemId = item.Id, Description = item.ItemName, Quantity = 1m, UnitPrice = 100m },
                },
            }));
        });
    }

    [Fact]
    public async Task ValidateAndApplyAsync_RejectsDisabledLinkedPricingRule()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var (company, customer, _, rule) = await SeedFixtureAsync("CPDisRule", 10m);
            var couponSvc = GetRequiredService<ICouponCodeAppService>();
            var ruleRepo = GetRequiredService<IRepository<PricingRule, Guid>>();

            var coupon = await couponSvc.CreateAsync(new CreateCouponCodeDto
            {
                CompanyId = company.Id,
                Code = "RULEOFF",
                CouponName = "Rule Turned Off",
                CouponType = CouponType.Promotional,
                PricingRuleId = rule.Id,
            });

            // Disable the pricing rule after coupon creation
            var trackedRule = await ruleRepo.GetAsync(rule.Id);
            trackedRule.IsDisabled = true;
            await ruleRepo.UpdateAsync(trackedRule, autoSave: true);

            var preview = await couponSvc.ValidatePreviewAsync(coupon.Code, customer.Id, DateTime.UtcNow.Date);
            preview.IsValid.ShouldBeFalse();

            await Should.ThrowAsync<BusinessException>(() =>
                couponSvc.ValidateAndApplyAsync(coupon.Code, customer.Id, DateTime.UtcNow.Date));
        });
    }

    private async Task<(Company Company, Customer Customer, Item Item, PricingRule Rule)> SeedFixtureAsync(string prefix, decimal discountPct)
    {
        var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
        var customerRepo = GetRequiredService<IRepository<Customer, Guid>>();
        var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
        var ruleRepo = GetRequiredService<IRepository<PricingRule, Guid>>();

        var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), $"{prefix} Co"), autoSave: true);
        var customer = await customerRepo.InsertAsync(new Customer(Guid.NewGuid(), company.Id, $"{prefix} Customer"), autoSave: true);
        var item = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, $"{prefix}-1", $"{prefix} Widget", ItemType.Goods), autoSave: true);
        var rule = await ruleRepo.InsertAsync(new PricingRule(Guid.NewGuid(), $"{prefix} {discountPct}% Rule", PricingRuleApplyOn.TransactionTotal, PricingRuleType.Discount)
        {
            CompanyId = company.Id,
            DiscountPercentage = discountPct,
        }, autoSave: true);

        return (company, customer, item, rule);
    }
}
