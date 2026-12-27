using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Projects.Entities;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Sales;

public abstract class ShippingRuleEndToEndFlowTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    [Fact]
    public async Task Create_Update_Toggle_Delete_EnrichesDisplayNames_AndFiltersList()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var (company, account, costCenter, project) = await SeedFixtureAsync("SRCrud");
            var appService = GetRequiredService<IShippingRuleAppService>();

            var created = await appService.CreateAsync(new CreateShippingRuleDto
            {
                CompanyId = company.Id,
                Label = "Standard Malaysia Courier",
                RuleType = ShippingRuleType.Selling,
                CalculationMode = ShippingCalculationMode.BasedOnNetTotal,
                AccountId = account.Id,
                CostCenterId = costCenter.Id,
                ProjectId = project.Id,
                IsEnabled = true,
                Conditions = new List<ShippingConditionDto>
                {
                    new() { FromValue = 0m, ToValue = 500m, ShippingAmount = 20m },
                    new() { FromValue = 500.01m, ToValue = 0m, ShippingAmount = 5m },
                },
                Countries = new List<string> { "my", "sg", "MY" },
            });

            created.AccountId.ShouldBe(account.Id);
            created.AccountName.ShouldNotBeNullOrWhiteSpace();
            created.CostCenterName.ShouldBe(costCenter.Name);
            created.ProjectName.ShouldBe(project.ProjectName);
            created.Conditions.Count.ShouldBe(2);
            created.Countries.ShouldBe(new[] { "MY", "SG" });

            var list = await appService.GetListAsync(new GetShippingRuleListDto
            {
                CompanyId = company.Id,
                Filter = "Malaysia",
                RuleType = ShippingRuleType.Selling,
                IsEnabled = true,
                MaxResultCount = 20,
            });
            list.TotalCount.ShouldBe(1);
            list.Items[0].AccountName.ShouldNotBeNullOrWhiteSpace();

            // Update to Fixed mode -> clears conditions
            var updated = await appService.UpdateAsync(created.Id, new UpdateShippingRuleDto
            {
                Label = "Flat Rate Courier",
                AccountId = account.Id,
                CostCenterId = costCenter.Id,
                ProjectId = project.Id,
                RuleType = ShippingRuleType.Selling,
                CalculationMode = ShippingCalculationMode.Fixed,
                FixedAmount = 35m,
                IsEnabled = true,
                Conditions = new List<ShippingConditionDto>
                {
                    new() { FromValue = 0m, ToValue = 100m, ShippingAmount = 10m },
                },
                Countries = new List<string> { "MY" },
            });
            updated.Label.ShouldBe("Flat Rate Courier");
            updated.CalculationMode.ShouldBe("Fixed");
            updated.ShippingAmount.ShouldBe(35m);
            updated.Conditions.ShouldBeEmpty();
            updated.Countries.ShouldBe(new[] { "MY" });

            // Disabled rule calculates to 0
            await appService.ToggleAsync(created.Id, false);
            var disabledCharge = await appService.CalculateAsync(created.Id, 250m, "MY");
            disabledCharge.ShouldBe(0m);

            await appService.DeleteAsync(created.Id);
            var afterDelete = await appService.GetListAsync(new GetShippingRuleListDto
            {
                CompanyId = company.Id,
                MaxResultCount = 20,
            });
            afterDelete.TotalCount.ShouldBe(0);
        });
    }

    [Fact]
    public async Task CreateAsync_RejectsInvalidConditionRanges_DisabledAccount_AndDisabledCostCenter()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var (company, account, costCenter, _) = await SeedFixtureAsync("SRVal");
            var accountRepo = GetRequiredService<IRepository<Account, Guid>>();
            var ccRepo = GetRequiredService<IRepository<CostCenter, Guid>>();
            var appService = GetRequiredService<IShippingRuleAppService>();

            // FromValue >= ToValue (ToValue > 0)
            await Should.ThrowAsync<BusinessException>(() => appService.CreateAsync(new CreateShippingRuleDto
            {
                CompanyId = company.Id,
                Label = "Bad Range",
                RuleType = ShippingRuleType.Selling,
                CalculationMode = ShippingCalculationMode.BasedOnNetTotal,
                AccountId = account.Id,
                Conditions = new List<ShippingConditionDto>
                {
                    new() { FromValue = 500m, ToValue = 500m, ShippingAmount = 10m },
                },
            }));

            // Negative shipping amount
            await Should.ThrowAsync<BusinessException>(() => appService.CreateAsync(new CreateShippingRuleDto
            {
                CompanyId = company.Id,
                Label = "Negative Amount",
                RuleType = ShippingRuleType.Selling,
                CalculationMode = ShippingCalculationMode.BasedOnNetTotal,
                AccountId = account.Id,
                Conditions = new List<ShippingConditionDto>
                {
                    new() { FromValue = 0m, ToValue = 100m, ShippingAmount = -5m },
                },
            }));

            // Disabled account
            var disabledAcc = await accountRepo.InsertAsync(
                new Account(Guid.NewGuid(), company.Id, "5199-" + company.Id.ToString("N")[..4], "Disabled Freight", AccountType.Expense) { IsActive = false },
                autoSave: true);
            await Should.ThrowAsync<BusinessException>(() => appService.CreateAsync(new CreateShippingRuleDto
            {
                CompanyId = company.Id,
                Label = "Disabled Acc Rule",
                RuleType = ShippingRuleType.Buying,
                CalculationMode = ShippingCalculationMode.Fixed,
                FixedAmount = 10m,
                AccountId = disabledAcc.Id,
            }));

            // Disabled cost center
            var disabledCc = await ccRepo.InsertAsync(
                new CostCenter(Guid.NewGuid(), company.Id, "Disabled CC") { IsActive = false },
                autoSave: true);
            await Should.ThrowAsync<BusinessException>(() => appService.CreateAsync(new CreateShippingRuleDto
            {
                CompanyId = company.Id,
                Label = "Disabled CC Rule",
                RuleType = ShippingRuleType.Selling,
                CalculationMode = ShippingCalculationMode.Fixed,
                FixedAmount = 10m,
                AccountId = account.Id,
                CostCenterId = disabledCc.Id,
            }));
        });
    }

    [Fact]
    public async Task CalculateDetailAsync_EnforcesRuleType_ConvertsCurrency_AndResolvesBuyingCategory()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var (company, account, costCenter, _) = await SeedFixtureAsync("SRCalc");
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            company.DefaultCostCenterId = costCenter.Id;
            await companyRepo.UpdateAsync(company, autoSave: true);

            var appService = GetRequiredService<IShippingRuleAppService>();
            var buyingRule = await appService.CreateAsync(new CreateShippingRuleDto
            {
                CompanyId = company.Id,
                Label = "Inbound Freight",
                RuleType = ShippingRuleType.Buying,
                CalculationMode = ShippingCalculationMode.Fixed,
                FixedAmount = 90m, // MYR
                AccountId = account.Id,
                Countries = new List<string> { "MY" },
            });

            // Applying Buying rule to Selling document throws
            await Should.ThrowAsync<BusinessException>(() => appService.CalculateDetailAsync(new CalculateShippingRuleInput
            {
                RuleId = buyingRule.Id,
                Value = 500m,
                ExpectedRuleType = ShippingRuleType.Selling,
            }));

            // Applying Buying rule to foreign-currency stock purchase (1 USD = 4.5 MYR -> 90 / 4.5 = 20 USD)
            var detail = await appService.CalculateDetailAsync(new CalculateShippingRuleInput
            {
                RuleId = buyingRule.Id,
                Value = 500m,
                CountryCode = "MY",
                ConversionRate = 4.5m,
                ExpectedRuleType = ShippingRuleType.Buying,
                HasStockOrAssetItems = true,
            });
            detail.Applied.ShouldBeTrue();
            detail.CompanyCurrencyAmount.ShouldBe(90m);
            detail.DocumentCurrencyAmount.ShouldBe(20m);
            detail.AddDeductTax.ShouldBe("Add");
            detail.Category.ShouldBe("Valuation and Total");
            detail.CostCenterId.ShouldBe(costCenter.Id); // Company default CC fallback

            // Non-stock purchase uses "Total"
            var nonStock = await appService.CalculateDetailAsync(new CalculateShippingRuleInput
            {
                RuleId = buyingRule.Id,
                Value = 500m,
                CountryCode = "MY",
                ExpectedRuleType = ShippingRuleType.Buying,
                HasStockOrAssetItems = false,
            });
            nonStock.Category.ShouldBe("Total");

            // Country mismatch -> not applied
            var wrongCountry = await appService.CalculateDetailAsync(new CalculateShippingRuleInput
            {
                RuleId = buyingRule.Id,
                Value = 500m,
                CountryCode = "US",
                ExpectedRuleType = ShippingRuleType.Buying,
            });
            wrongCountry.Applied.ShouldBeFalse();
            wrongCountry.DocumentCurrencyAmount.ShouldBe(0m);
        });
    }

    [Fact]
    public async Task SalesOrder_CreateAsync_AppliesCompanyScopedRule_ConvertsCurrency_AndRejectsBuyingRule()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var (companyA, accA, _, _) = await SeedFixtureAsync("SRSoA");
            var (companyB, accB, _, _) = await SeedFixtureAsync("SRSoB");
            var customerRepo = GetRequiredService<IRepository<Customer, Guid>>();
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var seriesRepo = GetRequiredService<IRepository<DocumentSeries, Guid>>();
            var shippingRuleService = GetRequiredService<IShippingRuleAppService>();
            var salesOrderService = GetRequiredService<ISalesOrderAppService>();

            await seriesRepo.InsertAsync(
                new DocumentSeries(Guid.NewGuid(), companyA.Id, "SO Series", "SalesOrder", "SO-"),
                autoSave: true);

            var customerA = await customerRepo.InsertAsync(new Customer(Guid.NewGuid(), companyA.Id, "SR SO Cust A"), autoSave: true);
            var itemA = await itemRepo.InsertAsync(
                new Item(Guid.NewGuid(), companyA.Id, "SRSO-ITEM-A", "Widget A", ItemType.Goods), autoSave: true);

            // Company B has a higher-priority alphabetically named rule that MUST NOT leak into Company A
            await shippingRuleService.CreateAsync(new CreateShippingRuleDto
            {
                CompanyId = companyB.Id,
                Label = "AAA Company B Rule",
                RuleType = ShippingRuleType.Selling,
                CalculationMode = ShippingCalculationMode.Fixed,
                FixedAmount = 999m,
                AccountId = accB.Id,
            });

            // Company A has tiered MYR rule: 0..500 MYR -> 25 MYR, >500 MYR -> 10 MYR
            await shippingRuleService.CreateAsync(new CreateShippingRuleDto
            {
                CompanyId = companyA.Id,
                Label = "Company A MYR Tiered",
                RuleType = ShippingRuleType.Selling,
                CalculationMode = ShippingCalculationMode.BasedOnNetTotal,
                AccountId = accA.Id,
                Conditions = new List<ShippingConditionDto>
                {
                    new() { FromValue = 0m, ToValue = 500m, ShippingAmount = 25m },
                    new() { FromValue = 500.01m, ToValue = 0m, ShippingAmount = 10m },
                },
                Countries = new List<string> { "MY" },
            });

            var buyingRuleA = await shippingRuleService.CreateAsync(new CreateShippingRuleDto
            {
                CompanyId = companyA.Id,
                Label = "Company A Buying Only",
                RuleType = ShippingRuleType.Buying,
                CalculationMode = ShippingCalculationMode.Fixed,
                FixedAmount = 50m,
                AccountId = accA.Id,
            });

            // USD Sales Order: 100 USD * 4.0 = 400 MYR -> hits 0..500 tier (25 MYR) -> 25 / 4.0 = 6.25 USD
            var so = await salesOrderService.CreateAsync(new CreateSalesOrderDto
            {
                CompanyId = companyA.Id,
                CustomerId = customerA.Id,
                OrderDate = DateTime.UtcNow.Date,
                CurrencyCode = "USD",
                ExchangeRate = 4.0m,
                ShippingCountry = "MY",
                Items = new List<CreateSalesOrderItemDto>
                {
                    new() { ItemId = itemA.Id, Description = "Widget A", Quantity = 1m, UnitPrice = 100m },
                },
            });

            var soRepo = GetRequiredService<IRepository<SalesOrder, Guid>>();
            var persistedSo = await soRepo.GetAsync(so.Id);
            persistedSo.ShippingCharge.ShouldBe(6.25m);

            // Explicit Buying ShippingRuleId on SalesOrder must be rejected
            await Should.ThrowAsync<BusinessException>(() => salesOrderService.CreateAsync(new CreateSalesOrderDto
            {
                CompanyId = companyA.Id,
                CustomerId = customerA.Id,
                OrderDate = DateTime.UtcNow.Date,
                ShippingRuleId = buyingRuleA.Id,
                Items = new List<CreateSalesOrderItemDto>
                {
                    new() { ItemId = itemA.Id, Description = "Widget A", Quantity = 1m, UnitPrice = 100m },
                },
            }));
        });
    }

    private async Task<(Company Company, Account Account, CostCenter CostCenter, Project Project)> SeedFixtureAsync(string prefix)
    {
        var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
        var accountRepo = GetRequiredService<IRepository<Account, Guid>>();
        var ccRepo = GetRequiredService<IRepository<CostCenter, Guid>>();
        var projRepo = GetRequiredService<IRepository<Project, Guid>>();

        var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), $"{prefix} Co"), autoSave: true);
        var suffix = company.Id.ToString("N")[..5];
        var account = await accountRepo.InsertAsync(
            new Account(Guid.NewGuid(), company.Id, "4200-" + suffix, $"{prefix} Freight", AccountType.Revenue), autoSave: true);
        var cc = await ccRepo.InsertAsync(new CostCenter(Guid.NewGuid(), company.Id, $"{prefix} CC"), autoSave: true);
        var project = await projRepo.InsertAsync(new Project(Guid.NewGuid(), company.Id, $"PRJ-{suffix}", $"{prefix} Project"), autoSave: true);

        return (company, account, cc, project);
    }
}
