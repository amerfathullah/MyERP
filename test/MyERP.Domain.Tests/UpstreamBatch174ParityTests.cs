using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Assets;
using MyERP.Assets.Entities;
using MyERP.Core.DomainServices;
using MyERP.Inventory;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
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
/// Upstream ERPNext parity tests (Batch 174):
/// - AssetAppService.CreateAsync accepts Posted Purchase Invoices (not only Submitted) and still rejects Draft Purchase Invoices.
/// - PR #65938: StockEntryManager.ValidateWarehousesAsync enforces warehouse company ownership directly even without CompanyRestrictionValidationService.
/// </summary>
public class UpstreamBatch174ParityTests
{
    [Fact]
    public async Task AssetCreate_AcceptsPostedPurchaseInvoice_AndRejectsDraft()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var postedPiId = Guid.NewGuid();
        var draftPiId = Guid.NewGuid();

        var postedPi = new PurchaseInvoice(postedPiId, companyId, supplierId, "PI-POSTED-1", new DateTime(2026, 6, 1));
        postedPi.AddItem(itemId, "CNC Machine", 1m, 50000m, 0m);
        postedPi.Submit();
        postedPi.Post();

        var draftPi = new PurchaseInvoice(draftPiId, companyId, supplierId, "PI-DRAFT-1", new DateTime(2026, 6, 1));
        draftPi.AddItem(itemId, "CNC Machine", 1m, 50000m, 0m);

        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.FindAsync(postedPiId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(postedPi);
        piRepo.FindAsync(draftPiId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(draftPi);

        var assetRepo = Substitute.For<IRepository<Asset, Guid>>();
        assetRepo.GetQueryableAsync().Returns(Array.Empty<Asset>().AsQueryable());

        var accountsSettingsRepo = Substitute.For<IRepository<AccountsSettings, Guid>>();
        accountsSettingsRepo.GetQueryableAsync().Returns(Array.Empty<AccountsSettings>().AsQueryable());

        var numberGenerator = Substitute.For<IDocumentNumberGenerator>();
        numberGenerator.GenerateAsync("Asset", companyId, Arg.Any<DateTime?>()).Returns("ASSET-0001");

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());

        var currentTenant = Substitute.For<ICurrentTenant>();
        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IRepository<PurchaseInvoice, Guid>>().Returns(piRepo);
        lazy.LazyGetService<IRepository<AccountsSettings, Guid>>().Returns(accountsSettingsRepo);
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentTenant>().Returns(currentTenant);
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<Func<IServiceProvider, object>>()).Returns(guidGen);
        lazy.LazyGetService<ICurrentTenant>(Arg.Any<Func<IServiceProvider, object>>()).Returns(currentTenant);

        var service = new AssetAppService(
            assetRepo,
            Substitute.For<IRepository<AssetCategory, Guid>>(),
            Substitute.For<IRepository<AssetActivity, Guid>>(),
            Substitute.For<IRepository<Location, Guid>>(),
            numberGenerator,
            null!,
            new AssetMapper(),
            new AssetCategoryMapper())
        {
            LazyServiceProvider = lazy,
        };

        var created = await service.CreateAsync(new CreateAssetDto
        {
            CompanyId = companyId,
            AssetName = "CNC Machine #1",
            PurchaseDate = new DateTime(2026, 6, 1),
            PurchaseAmount = 50000m,
            ItemId = itemId,
            PurchaseInvoiceId = postedPiId,
            AssetQuantity = 1,
            CalculateDepreciation = false,
        });

        created.ShouldNotBeNull();
        created.AssetNumber.ShouldBe("ASSET-0001");

        var ex = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateAssetDto
        {
            CompanyId = companyId,
            AssetName = "CNC Machine Draft",
            PurchaseDate = new DateTime(2026, 6, 1),
            PurchaseAmount = 50000m,
            ItemId = itemId,
            PurchaseInvoiceId = draftPiId,
            AssetQuantity = 1,
            CalculateDepreciation = false,
        }));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("not submitted");
    }

    [Fact]
    public async Task StockEntryManager_ValidateWarehousesAsync_RejectsCrossCompanyWarehouse_PR65938()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var foreignWhId = Guid.NewGuid();

        var foreignWarehouse = new Warehouse(foreignWhId, companyB, "Foreign Store");
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.FindAsync(foreignWhId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignWarehouse);

        var manager = new StockEntryManager(
            whRepo,
            Substitute.For<IRepository<Item, Guid>>(),
            null!);

        var entry = new StockEntry(Guid.NewGuid(), companyA, StockEntryType.MaterialReceipt, new DateTime(2026, 6, 1));
        entry.AddItem(itemId, 5m, sourceWarehouseId: null, targetWarehouseId: foreignWhId, valuationRate: 10m);

        var ex = await Should.ThrowAsync<BusinessException>(() => manager.ValidateWarehousesAsync(entry));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("does not belong to Stock Entry company");
    }
}
