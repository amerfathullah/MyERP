using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Assets;
using MyERP.Assets.DomainServices;
using MyERP.Assets.Entities;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Dtos;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using MyERP.Tax;
using MyERP.Tax.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.Linq;
using Volo.Abp.MultiTenancy;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 188):
/// - Reject group and cross-company Cost Centers in AssetRepairAppService,
///   AssetValueAdjustmentAppService, StockReconciliationAppService, DunningAppService,
///   LoyaltyProgramAppService, ShippingRuleAppService, and TaxChargesTemplateAppService.
/// </summary>
public class UpstreamBatch188ParityTests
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

    private static (Guid GroupId, Guid ForeignId, IRepository<CostCenter, Guid> Repo) CreateCostCenterRepo(
        Guid companyA, Guid companyB)
    {
        var groupId = Guid.NewGuid();
        var foreignId = Guid.NewGuid();
        var groupCc = new CostCenter(groupId, companyA, "All Cost Centers", isGroup: true);
        var foreignCc = new CostCenter(foreignId, companyB, "Foreign CC", isGroup: false);

        var ccRepo = Substitute.For<IRepository<CostCenter, Guid>>();
        ccRepo.FindAsync(groupId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(groupCc);
        ccRepo.FindAsync(foreignId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignCc);
        ccRepo.GetQueryableAsync().Returns(new[] { groupCc, foreignCc }.AsQueryable());
        return (groupId, foreignId, ccRepo);
    }

    [Fact]
    public async Task AssetRepairCreate_RejectsGroupAndForeignCostCenter()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        var (groupCcId, foreignCcId, ccRepo) = CreateCostCenterRepo(companyA, companyB);

        var asset = new Asset(assetId, companyA, "AS-188", "Press Machine", new DateTime(2026, 1, 1), 20000m)
        {
            CalculateDepreciation = false,
        };
        asset.Submit();

        var assetRepo = Substitute.For<IRepository<Asset, Guid>>();
        assetRepo.GetAsync(assetId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(asset);

        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetService<IRepository<CostCenter, Guid>>().Returns(ccRepo);

        var service = new AssetRepairAppService(
            Substitute.For<IRepository<AssetRepair, Guid>>(),
            assetRepo,
            Substitute.For<IRepository<AssetActivity, Guid>>(),
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            new AssetRepairMapper(),
            null!)
        {
            LazyServiceProvider = lazy,
        };

        var exGroup = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdateAssetRepairDto
        {
            CompanyId = companyA,
            AssetId = assetId,
            FailureDate = new DateTime(2026, 6, 1),
            RepairCost = 500m,
            CostCenterId = groupCcId,
        }));
        exGroup.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (exGroup.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("cannot be a group");

        var exForeign = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdateAssetRepairDto
        {
            CompanyId = companyA,
            AssetId = assetId,
            FailureDate = new DateTime(2026, 6, 1),
            RepairCost = 500m,
            CostCenterId = foreignCcId,
        }));
        exForeign.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }

    [Fact]
    public async Task AssetValueAdjustmentCreate_RejectsGroupAndForeignCostCenter()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        var (groupCcId, foreignCcId, ccRepo) = CreateCostCenterRepo(companyA, companyB);

        var asset = new Asset(assetId, companyA, "AS-188B", "CNC Lathe", new DateTime(2026, 1, 1), 50000m)
        {
            CalculateDepreciation = false,
        };
        asset.Submit();

        var assetRepo = Substitute.For<IRepository<Asset, Guid>>();
        assetRepo.WithDetailsAsync(Arg.Any<Expression<Func<Asset, object>>[]>())
            .Returns(new[] { asset }.AsQueryable());

        var executer = Substitute.For<IAsyncQueryableExecuter>();
        executer.FirstOrDefaultAsync(
                Arg.Any<IQueryable<Asset>>(),
                Arg.Any<Expression<Func<Asset, bool>>>(),
                Arg.Any<CancellationToken>())
            .Returns(asset);

        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetRequiredService<IAsyncQueryableExecuter>().Returns(executer);
        lazy.LazyGetService<IAsyncQueryableExecuter>(Arg.Any<Func<IServiceProvider, object>>()).Returns(executer);
        lazy.LazyGetService<IRepository<CostCenter, Guid>>().Returns(ccRepo);

        var service = new AssetValueAdjustmentAppService(
            Substitute.For<IRepository<AssetValueAdjustment, Guid>>(),
            assetRepo,
            Substitute.For<IRepository<AssetActivity, Guid>>(),
            new AssetValueAdjustmentMapper(),
            null!,
            null!)
        {
            LazyServiceProvider = lazy,
        };

        var exGroup = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdateAssetValueAdjustmentDto
        {
            CompanyId = companyA,
            AssetId = assetId,
            Date = new DateTime(2026, 6, 15),
            CurrentAssetValue = 50000m,
            NewAssetValue = 45000m,
            CostCenterId = groupCcId,
        }));
        exGroup.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (exGroup.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("cannot be a group");

        var exForeign = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdateAssetValueAdjustmentDto
        {
            CompanyId = companyA,
            AssetId = assetId,
            Date = new DateTime(2026, 6, 15),
            CurrentAssetValue = 50000m,
            NewAssetValue = 45000m,
            CostCenterId = foreignCcId,
        }));
        exForeign.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }

    [Fact]
    public async Task StockReconciliationCreate_RejectsGroupAndForeignCostCenter()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var whId = Guid.NewGuid();
        var (groupCcId, foreignCcId, ccRepo) = CreateCostCenterRepo(companyA, companyB);

        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Array.Empty<Item>().AsQueryable());

        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        var leafWh = new Warehouse(whId, companyA, "Main WH");
        whRepo.GetQueryableAsync().Returns(new[] { leafWh }.AsQueryable());

        var companyRestriction = CreateEmptyCompanyRestriction();
        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetRequiredService<IRepository<Item, Guid>>().Returns(itemRepo);
        lazy.LazyGetRequiredService<CompanyRestrictionValidationService>().Returns(companyRestriction);
        lazy.LazyGetService<IRepository<Warehouse, Guid>>().Returns(whRepo);
        lazy.LazyGetService<IRepository<CostCenter, Guid>>().Returns(ccRepo);

        var service = new StockReconciliationAppService(
            Substitute.For<IRepository<StockReconciliation, Guid>>(),
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            Substitute.For<IRepository<FiscalYear, Guid>>(),
            null!,
            null!,
            null!,
            Substitute.For<IDocumentNumberGenerator>())
        {
            LazyServiceProvider = lazy,
        };

        var exGroup = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateStockReconciliationDto
        {
            CompanyId = companyA,
            PostingDate = new DateTime(2026, 6, 1),
            CostCenterId = groupCcId,
            Items = [new CreateStockReconciliationItemDto { ItemId = itemId, WarehouseId = whId, NewQuantity = 10m, NewValuationRate = 5m }],
        }));
        exGroup.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (exGroup.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("cannot be a group");

        var exForeign = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateStockReconciliationDto
        {
            CompanyId = companyA,
            PostingDate = new DateTime(2026, 6, 1),
            CostCenterId = foreignCcId,
            Items = [new CreateStockReconciliationItemDto { ItemId = itemId, WarehouseId = whId, NewQuantity = 10m, NewValuationRate = 5m }],
        }));
        exForeign.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }

    [Fact]
    public async Task DunningCreate_RejectsGroupAndForeignCostCenter()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var (groupCcId, foreignCcId, ccRepo) = CreateCostCenterRepo(companyA, companyB);

        var dunningRepo = Substitute.For<IRepository<Dunning, Guid>>();
        dunningRepo.GetQueryableAsync().Returns(Array.Empty<Dunning>().AsQueryable());

        var companyRestriction = CreateEmptyCompanyRestriction();
        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetRequiredService<CompanyRestrictionValidationService>().Returns(companyRestriction);
        lazy.LazyGetService<IRepository<CostCenter, Guid>>().Returns(ccRepo);

        var service = new DunningAppService(dunningRepo, new DunningManager(dunningRepo))
        {
            LazyServiceProvider = lazy,
        };

        var exGroup = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateDunningDto
        {
            CompanyId = companyA,
            CustomerId = Guid.NewGuid(),
            PostingDate = new DateTime(2026, 6, 15),
            DunningFee = 50m,
            CostCenterId = groupCcId,
        }));
        exGroup.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (exGroup.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("cannot be a group");

        var exForeign = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateDunningDto
        {
            CompanyId = companyA,
            CustomerId = Guid.NewGuid(),
            PostingDate = new DateTime(2026, 6, 15),
            DunningFee = 50m,
            CostCenterId = foreignCcId,
        }));
        exForeign.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }

    [Fact]
    public async Task LoyaltyProgramCreate_RejectsGroupAndForeignCostCenter()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var (groupCcId, foreignCcId, ccRepo) = CreateCostCenterRepo(companyA, companyB);

        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetService<IRepository<CostCenter, Guid>>().Returns(ccRepo);

        var service = new LoyaltyProgramAppService(
            Substitute.For<IRepository<LoyaltyProgram, Guid>>(),
            Substitute.For<IRepository<LoyaltyPointEntry, Guid>>(),
            null!)
        {
            LazyServiceProvider = lazy,
        };

        var exGroup = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateLoyaltyProgramDto
        {
            CompanyId = companyA,
            Name = "Gold Club",
            ConversionFactor = 0.01m,
            ExpiryDurationDays = 365,
            CostCenterId = groupCcId,
            Tiers = [new LoyaltyProgramTierDto { TierName = "Silver", MinSpent = 0m, CollectionFactor = 1m, RedemptionFactor = 1m }],
        }));
        exGroup.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (exGroup.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("cannot be a group");

        var exForeign = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateLoyaltyProgramDto
        {
            CompanyId = companyA,
            Name = "Gold Club",
            ConversionFactor = 0.01m,
            ExpiryDurationDays = 365,
            CostCenterId = foreignCcId,
            Tiers = [new LoyaltyProgramTierDto { TierName = "Silver", MinSpent = 0m, CollectionFactor = 1m, RedemptionFactor = 1m }],
        }));
        exForeign.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }

    [Fact]
    public async Task ShippingRuleCreate_RejectsGroupAndForeignCostCenter()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var (groupCcId, foreignCcId, ccRepo) = CreateCostCenterRepo(companyA, companyB);

        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetService<IRepository<CostCenter, Guid>>().Returns(ccRepo);

        var service = new ShippingRuleAppService(Substitute.For<IRepository<ShippingRule, Guid>>())
        {
            LazyServiceProvider = lazy,
        };

        var exGroup = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateShippingRuleDto
        {
            CompanyId = companyA,
            Label = "Express Courier",
            RuleType = ShippingRuleType.Selling,
            CalculationMode = ShippingCalculationMode.Fixed,
            FixedAmount = 15m,
            CostCenterId = groupCcId,
        }));
        exGroup.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (exGroup.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("cannot be a group");

        var exForeign = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateShippingRuleDto
        {
            CompanyId = companyA,
            Label = "Express Courier",
            RuleType = ShippingRuleType.Selling,
            CalculationMode = ShippingCalculationMode.Fixed,
            FixedAmount = 15m,
            CostCenterId = foreignCcId,
        }));
        exForeign.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }

    [Fact]
    public async Task TaxChargesTemplateCreate_RejectsGroupAndForeignRowCostCenter()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var (groupCcId, foreignCcId, ccRepo) = CreateCostCenterRepo(companyA, companyB);

        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetService<IRepository<CostCenter, Guid>>().Returns(ccRepo);

        var service = new TaxChargesTemplateAppService(Substitute.For<IRepository<TaxChargesTemplate, Guid>>())
        {
            LazyServiceProvider = lazy,
        };

        var exGroup = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateTaxChargesTemplateDto
        {
            CompanyId = companyA,
            Name = "SST 6%",
            TemplateType = TaxTemplateType.Selling,
            Rows = [new CreateTaxChargesTemplateRowDto { ChargeType = "On Net Total", Rate = 6m, Description = "SST", CostCenterId = groupCcId }],
        }));
        exGroup.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (exGroup.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("cannot be a group");

        var exForeign = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateTaxChargesTemplateDto
        {
            CompanyId = companyA,
            Name = "SST 6%",
            TemplateType = TaxTemplateType.Selling,
            Rows = [new CreateTaxChargesTemplateRowDto { ChargeType = "On Net Total", Rate = 6m, Description = "SST", CostCenterId = foreignCcId }],
        }));
        exForeign.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }
}
