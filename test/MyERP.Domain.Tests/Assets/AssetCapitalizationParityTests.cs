using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Assets.DomainServices;
using MyERP.Assets.Entities;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.Settings;
using Xunit;

namespace MyERP.Assets;

/// <summary>
/// Regression tests for AssetCapitalizationPostingService:
/// - Backdated SLE uses StockValueDifference (not current balance delta) and updates item.Rate
/// - Fully-depreciated consumed asset still posts derecognition JE (DR Accumulated Depreciation / CR Fixed Asset)
/// - Target AssetCategory with EnableCwipAccounting debits CWIP account
/// - ReverseStockAsync restores at actual consumed SLE rate
/// </summary>
public class AssetCapitalizationParityTests
{
    [Fact]
    public async Task PostAsync_FullyDepreciatedConsumedAsset_PostsDerecognitionJournalEntry()
    {
        var companyId = Guid.NewGuid();
        var fixedAssetAccId = Guid.NewGuid();
        var accumDepAccId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 6, 10, 0, 0, 0, DateTimeKind.Utc);

        var company = new Company(companyId, "Cap Co");
        var fy = new FiscalYear(Guid.NewGuid(), companyId, "FY2026", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31));
        var category = new AssetCategory(Guid.NewGuid(), "Machinery");
        category.AddAccount(Guid.NewGuid(), companyId, fixedAssetAccId, accumDepAccId);

        var targetAsset = new Asset(Guid.NewGuid(), companyId, "AST-NEW", "Composite Asset", postingDate, 0m)
        {
            AssetCategoryId = category.Id,
        };
        var sourceAsset = new Asset(Guid.NewGuid(), companyId, "AST-OLD", "Fully Depreciated Machine", postingDate.AddYears(-5), 1000m)
        {
            AssetCategoryId = category.Id,
            ValueAfterDepreciation = 0m,
        };

        var cap = new AssetCapitalization(Guid.NewGuid(), companyId, "ACAP-001", postingDate, targetAsset.Id);
        cap.AddConsumedAsset(sourceAsset.Id, sourceAsset.AssetName, 0m);

        var insertedJes = new List<JournalEntry>();
        var sles = new List<StockLedgerEntry>();
        var postingService = CreatePostingService(
            company, fy, category, new[] { targetAsset, sourceAsset }, insertedJes, sles);

        var (jeId, trueTotal) = await postingService.PostAsync(cap, targetAsset);

        trueTotal.ShouldBe(0m);
        jeId.ShouldNotBeNull();
        insertedJes.Count.ShouldBe(1);
        var je = insertedJes[0];
        je.TotalDebit.ShouldBe(1000m);
        je.TotalCredit.ShouldBe(1000m);
        je.Lines.ShouldContain(l => l.AccountId == accumDepAccId && l.IsDebit && l.Amount == 1000m);
        je.Lines.ShouldContain(l => l.AccountId == fixedAssetAccId && !l.IsDebit && l.Amount == 1000m);
    }

    [Fact]
    public async Task PostAsync_BackdatedStockAndCwipCategory_UsesSleDifferenceAndDebitsCwip_AndReverseUsesPostedRate()
    {
        var companyId = Guid.NewGuid();
        var fixedAssetAccId = Guid.NewGuid();
        var cwipAccId = Guid.NewGuid();
        var stockAccId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var earlierDate = new DateTime(2026, 4, 15, 0, 0, 0, DateTimeKind.Utc);
        var postingDate = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        var laterDate = new DateTime(2026, 5, 20, 0, 0, 0, DateTimeKind.Utc);

        var company = new Company(companyId, "CWIP Co");
        var fy = new FiscalYear(Guid.NewGuid(), companyId, "FY2026", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31));
        var category = new AssetCategory(Guid.NewGuid(), "CWIP Machinery") { EnableCwipAccounting = true };
        category.AddAccount(Guid.NewGuid(), companyId, fixedAssetAccId, capitalWorkInProgressAccountId: cwipAccId);

        var targetAsset = new Asset(Guid.NewGuid(), companyId, "AST-CWIP", "CWIP Target", postingDate, 0m)
        {
            AssetCategoryId = category.Id,
        };

        // Initial stock on Apr 15: 10 units @ 15 = 150.
        // Later stock receipt on May 20: +20 units @ 50 = 1000 (current balance today = 30 units / 1150 value).
        // Backdated Asset Capitalization on May 1 consumes 4 units with stale draft rate 0m -> must consume 4 @ 15 = 60!
        var sles = new List<StockLedgerEntry>
        {
            new(Guid.NewGuid(), companyId, itemId, warehouseId, earlierDate, 10m, 15m, 10m, 150m)
            {
                StockValueDifference = 150m,
                StockQueue = "[[10,15]]",
            },
            new(Guid.NewGuid(), companyId, itemId, warehouseId, laterDate, 20m, 50m, 30m, 1150m)
            {
                StockValueDifference = 1000m,
                StockQueue = "[[10,15],[20,50]]",
            },
        };

        var cap = new AssetCapitalization(Guid.NewGuid(), companyId, "ACAP-CWIP-1", postingDate, targetAsset.Id);
        cap.AddStockItem(itemId, "Motor", 4m, 0m, warehouseId);

        var insertedJes = new List<JournalEntry>();
        var postingService = CreatePostingService(
            company, fy, category, new[] { targetAsset }, insertedJes, sles, warehouseId, stockAccId, itemId);

        var (jeId, trueTotal) = await postingService.PostAsync(cap, targetAsset);

        jeId.ShouldNotBeNull();
        trueTotal.ShouldBe(60m);
        cap.StockItems[0].Rate.ShouldBe(15m);
        insertedJes[0].Lines.ShouldContain(l => l.AccountId == cwipAccId && l.IsDebit && l.Amount == 60m);
        insertedJes[0].Lines.ShouldContain(l => l.AccountId == stockAccId && !l.IsDebit && l.Amount == 60m);

        // Tamper draft item.Rate back to 0m to prove ReverseStockAsync reads actual posted SLE rate (15m)
        cap.StockItems[0].Rate = 0m;
        await postingService.ReverseStockAsync(cap, null);
        var reversalSle = sles.Last();
        reversalSle.QuantityChange.ShouldBe(4m);
        reversalSle.ValuationRate.ShouldBe(15m);
        reversalSle.StockValueDifference.ShouldBe(60m);
    }

    private static AssetCapitalizationPostingService CreatePostingService(
        Company company,
        FiscalYear fy,
        AssetCategory category,
        IEnumerable<Asset> assets,
        List<JournalEntry> insertedJes,
        List<StockLedgerEntry> sles,
        Guid? warehouseId = null,
        Guid? stockAccId = null,
        Guid? itemId = null)
    {
        var sleRepo = Substitute.For<IRepository<StockLedgerEntry, Guid>>();
        sleRepo.GetQueryableAsync().Returns(_ => Task.FromResult(sles.AsQueryable()));
        sleRepo.GetListAsync(Arg.Any<Expression<Func<StockLedgerEntry, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(sles.Where(ci.ArgAt<Expression<Func<StockLedgerEntry, bool>>>(0).Compile()).ToList()));
        sleRepo.InsertAsync(Arg.Any<StockLedgerEntry>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => { var s = ci.ArgAt<StockLedgerEntry>(0); sles.Add(s); return Task.FromResult(s); });
        sleRepo.UpdateAsync(Arg.Any<StockLedgerEntry>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.ArgAt<StockLedgerEntry>(0)));

        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        if (itemId.HasValue)
        {
            var motor = new Item(itemId.Value, company.Id, "MOT-1", "Motor", Inventory.ItemType.Goods) { MaintainStock = true, ValuationMethod = Inventory.ValuationMethod.FIFO };
            itemRepo.FindAsync(itemId.Value, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(motor);
            itemRepo.GetAsync(itemId.Value, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(motor);
        }

        var settingProvider = Substitute.For<ISettingProvider>();
        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IRepository<StockLedgerEntry, Guid>>().Returns(sleRepo);
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<Func<IServiceProvider, object>>()).Returns(SimpleGuidGenerator.Instance);
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(SimpleGuidGenerator.Instance);

        var valuationService = new StockValuationService(sleRepo, itemRepo, settingProvider)
        {
            LazyServiceProvider = lazy,
        };

        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        if (warehouseId.HasValue)
        {
            var wh = new Warehouse(warehouseId.Value, company.Id, "Main WH") { DefaultAccountId = stockAccId };
            whRepo.FindAsync(warehouseId.Value, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(wh);
            whRepo.GetAsync(warehouseId.Value, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(wh);
        }

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetAsync(company.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);
        companyRepo.FindAsync(company.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);

        var whAccService = new WarehouseAccountService(
            Substitute.For<IRepository<WarehouseAccount, Guid>>(),
            whRepo,
            companyRepo,
            Substitute.For<IRepository<Account, Guid>>());

        var categoryRepo = Substitute.For<IRepository<AssetCategory, Guid>>();
        categoryRepo.WithDetailsAsync(Arg.Any<Expression<Func<AssetCategory, object>>[]>())
            .Returns(_ => Task.FromResult(new[] { category }.AsQueryable()));

        var assetList = assets.ToList();
        var assetRepo = Substitute.For<IRepository<Asset, Guid>>();
        assetRepo.GetAsync(Arg.Any<Guid>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(assetList.First(a => a.Id == ci.ArgAt<Guid>(0))));

        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.GetQueryableAsync().Returns(_ => Task.FromResult(new[] { fy }.AsQueryable()));

        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.InsertAsync(Arg.Any<JournalEntry>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => { var je = ci.ArgAt<JournalEntry>(0); insertedJes.Add(je); return Task.FromResult(je); });

        var numGen = Substitute.For<IDocumentNumberGenerator>();
        numGen.GenerateAsync("JE", company.Id, Arg.Any<DateTime?>()).Returns("JE-CAP-001");

        return new AssetCapitalizationPostingService(
            assetRepo, categoryRepo, companyRepo, fyRepo, jeRepo, valuationService, whAccService, numGen)
        {
            LazyServiceProvider = lazy,
        };
    }
}
