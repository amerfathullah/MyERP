using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Assets;
using MyERP.Assets.Entities;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using MyERP.Tax;
using MyERP.Tax.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.MultiTenancy;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 182):
/// - Reject group GL accounts (and foreign-company accounts where missing) in
///   TaxChargesTemplateAppService, ItemTaxTemplateAppService,
///   TaxWithholdingCategoryAppService, ShippingRuleAppService, and AssetCategoryAppService.
/// </summary>
public class UpstreamBatch182ParityTests
{
    private static CompanyRestrictionValidationService CreateEmptyCompanyRestriction()
    {
        var restrictionRepo = Substitute.For<IRepository<CompanyRestrictionEntry, Guid>>();
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        var customerRepo = Substitute.For<IRepository<Customer, Guid>>();
        var supplierRepo = Substitute.For<IRepository<Supplier, Guid>>();
        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        var warehouseRepo = Substitute.For<IRepository<Warehouse, Guid>>();

        restrictionRepo.GetQueryableAsync().Returns(Array.Empty<CompanyRestrictionEntry>().AsQueryable());
        itemRepo.GetQueryableAsync().Returns(Array.Empty<Item>().AsQueryable());
        customerRepo.GetQueryableAsync().Returns(Array.Empty<Customer>().AsQueryable());
        supplierRepo.GetQueryableAsync().Returns(Array.Empty<Supplier>().AsQueryable());
        accountRepo.GetQueryableAsync().Returns(Array.Empty<Account>().AsQueryable());
        warehouseRepo.GetQueryableAsync().Returns(Array.Empty<Warehouse>().AsQueryable());

        return new CompanyRestrictionValidationService(
            restrictionRepo, itemRepo, customerRepo, supplierRepo, accountRepo, warehouseRepo);
    }

    private static IAbpLazyServiceProvider CreateBaseLazyProvider()
    {
        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var tenant = Substitute.For<ICurrentTenant>();

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<Func<IServiceProvider, object>>()).Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentTenant>().Returns(tenant);
        lazy.LazyGetService<ICurrentTenant>(Arg.Any<Func<IServiceProvider, object>>()).Returns(tenant);
        return lazy;
    }

    [Fact]
    public async Task TaxChargesTemplateCreate_RejectsGroupAndForeignAccounts()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var groupAccId = Guid.NewGuid();
        var foreignAccId = Guid.NewGuid();

        var groupAcc = new Account(groupAccId, companyA, "2300", "Duties & Taxes", AccountType.Liability) { IsGroup = true };
        var foreignAcc = new Account(foreignAccId, companyB, "2301", "Foreign SST", AccountType.Liability);

        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.GetQueryableAsync().Returns(new[] { groupAcc, foreignAcc }.AsQueryable());

        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetService<IRepository<Account, Guid>>().Returns(accountRepo);

        var service = new TaxChargesTemplateAppService(Substitute.For<IRepository<TaxChargesTemplate, Guid>>())
        {
            LazyServiceProvider = lazy,
        };

        var exGroup = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateTaxChargesTemplateDto
        {
            CompanyId = companyA,
            Name = "SST 6%",
            TemplateType = TaxTemplateType.Selling,
            Rows = [new CreateTaxChargesTemplateRowDto { ChargeType = "On Net Total", Rate = 6m, AccountId = groupAccId, Description = "SST" }],
        }));
        exGroup.Code.ShouldBe(MyERPDomainErrorCodes.AccountIsGroup);

        var exForeign = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateTaxChargesTemplateDto
        {
            CompanyId = companyA,
            Name = "SST 6%",
            TemplateType = TaxTemplateType.Selling,
            Rows = [new CreateTaxChargesTemplateRowDto { ChargeType = "On Net Total", Rate = 6m, AccountId = foreignAccId, Description = "SST" }],
        }));
        exForeign.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }

    [Fact]
    public async Task ItemTaxTemplateCreate_RejectsGroupAccount()
    {
        var companyId = Guid.NewGuid();
        var groupAccId = Guid.NewGuid();
        var groupAcc = new Account(groupAccId, companyId, "2300", "Duties & Taxes", AccountType.Liability) { IsGroup = true };

        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.GetQueryableAsync().Returns(new[] { groupAcc }.AsQueryable());

        var companyRestriction = CreateEmptyCompanyRestriction();
        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetRequiredService<CompanyRestrictionValidationService>().Returns(companyRestriction);
        lazy.LazyGetService<IRepository<Account, Guid>>().Returns(accountRepo);

        var service = new ItemTaxTemplateAppService(Substitute.For<IRepository<ItemTaxTemplate, Guid>>())
        {
            LazyServiceProvider = lazy,
        };

        var ex = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateItemTaxTemplateDto
        {
            CompanyId = companyId,
            Title = "Exempt Item Tax",
            Details = [new CreateItemTaxTemplateDetailDto { TaxAccountId = groupAccId, TaxRate = 6m }],
        }));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.AccountIsGroup);
    }

    [Fact]
    public async Task TaxWithholdingCategoryCreate_RejectsGroupAndForeignAccounts()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var groupAccId = Guid.NewGuid();
        var foreignAccId = Guid.NewGuid();

        var groupAcc = new Account(groupAccId, companyA, "2310", "WHT Group", AccountType.Liability) { IsGroup = true };
        var foreignAcc = new Account(foreignAccId, companyB, "2311", "Foreign WHT", AccountType.Liability);

        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.FindAsync(groupAccId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(groupAcc);
        accountRepo.FindAsync(foreignAccId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignAcc);

        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetService<IRepository<Account, Guid>>().Returns(accountRepo);

        var service = new TaxWithholdingCategoryAppService(Substitute.For<IRepository<TaxWithholdingCategory, Guid>>())
        {
            LazyServiceProvider = lazy,
        };

        var exGroup = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateTaxWithholdingCategoryDto
        {
            CategoryName = "WHT Royalty",
            Accounts = [new CreateTaxWithholdingAccountDto { CompanyId = companyA, AccountId = groupAccId }],
        }));
        exGroup.Code.ShouldBe(MyERPDomainErrorCodes.AccountIsGroup);

        var exForeign = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateTaxWithholdingCategoryDto
        {
            CategoryName = "WHT Royalty",
            Accounts = [new CreateTaxWithholdingAccountDto { CompanyId = companyA, AccountId = foreignAccId }],
        }));
        exForeign.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }

    [Fact]
    public async Task ShippingRuleCreate_RejectsGroupAccount()
    {
        var companyId = Guid.NewGuid();
        var groupAccId = Guid.NewGuid();
        var groupAcc = new Account(groupAccId, companyId, "4100", "Indirect Income", AccountType.Revenue) { IsGroup = true };

        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.FindAsync(groupAccId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(groupAcc);

        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetRequiredService<IRepository<Account, Guid>>().Returns(accountRepo);

        var service = new ShippingRuleAppService(Substitute.For<IRepository<ShippingRule, Guid>>())
        {
            LazyServiceProvider = lazy,
        };

        var ex = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateShippingRuleDto
        {
            CompanyId = companyId,
            Label = "Express Courier",
            RuleType = ShippingRuleType.Selling,
            CalculationMode = ShippingCalculationMode.Fixed,
            FixedAmount = 15m,
            AccountId = groupAccId,
        }));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.AccountIsGroup);
    }

    [Fact]
    public async Task AssetCategoryCreate_RejectsGroupAndForeignAccounts()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var groupAccId = Guid.NewGuid();
        var foreignAccId = Guid.NewGuid();

        var groupAcc = new Account(groupAccId, companyA, "1500", "Fixed Assets Group", AccountType.Asset) { IsGroup = true };
        var foreignAcc = new Account(foreignAccId, companyB, "1501", "Foreign Machinery", AccountType.Asset);

        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.FindAsync(groupAccId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(groupAcc);
        accountRepo.FindAsync(foreignAccId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignAcc);

        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetService<IRepository<Account, Guid>>().Returns(accountRepo);

        var service = new AssetCategoryAppService(
            Substitute.For<IRepository<AssetCategory, Guid>>(),
            new AssetCategoryMapper())
        {
            LazyServiceProvider = lazy,
        };

        var exGroup = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdateAssetCategoryDto
        {
            CategoryName = "Machinery",
            Accounts =
            [
                new CreateUpdateAssetCategoryAccountDto
                {
                    CompanyId = companyA,
                    FixedAssetAccountId = groupAccId,
                },
            ],
        }));
        exGroup.Code.ShouldBe(MyERPDomainErrorCodes.AccountIsGroup);

        var exForeign = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdateAssetCategoryDto
        {
            CategoryName = "Machinery",
            Accounts =
            [
                new CreateUpdateAssetCategoryAccountDto
                {
                    CompanyId = companyA,
                    FixedAssetAccountId = foreignAccId,
                },
            ],
        }));
        exForeign.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }
}
