using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.Caching;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Xunit;

namespace MyERP.Domain.Tests.Accounting;

/// <summary>
/// Regression tests for Perpetual Inventory GL &amp; SRBNB parity (ERPNext ExpenseAccountService / BaseStockGLComposer):
/// - Purchase Invoice (UpdateStock=false) debits SRBNB for stock items and Expense for service/drop-ship items.
/// - Purchase Receipt, Delivery Note, and Stock Entry GL posting respect Company.EnablePerpetualInventory.
/// - Purchase Receipt CR SRBNB resolves srbnbAccountId / Company.StockReceivedButNotBilledAccountId when rule FixedAccountId is null.
/// - Stock Entry GL propagates per-row ExpenseAccountId, CostCenterId, and ProjectId.
/// </summary>
public class PerpetualInventorySrbnbAndGlParityTests
{
    private static (DocumentPostingOrchestrator Orchestrator, GlRepostService RepostService, List<JournalEntry> InsertedJes)
        CreateHarness(
            Company company,
            FiscalYear fy,
            List<AccountingRule> rules,
            List<Item> items,
            List<StockLedgerEntry>? sles = null,
            Guid? defaultStockAccountId = null)
    {
        var insertedJes = new List<JournalEntry>();
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetAsync(company.Id).Returns(company);
        companyRepo.FindAsync(company.Id).Returns(company);

        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.GetQueryableAsync().Returns(Task.FromResult(new List<FiscalYear> { fy }.AsQueryable()));
        fyRepo.FindAsync(Arg.Any<Expression<Func<FiscalYear, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<FiscalYear?>(fy));
        fyRepo.GetListAsync(Arg.Any<Expression<Func<FiscalYear, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<FiscalYear> { fy }));

        var ruleRepo = Substitute.For<IRepository<AccountingRule, Guid>>();
        ruleRepo.GetListAsync(Arg.Any<Expression<Func<AccountingRule, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var pred = ci.ArgAt<Expression<Func<AccountingRule, bool>>>(0).Compile();
                return Task.FromResult(rules.Where(pred).ToList());
            });

        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.InsertAsync(Arg.Do<JournalEntry>(j => insertedJes.Add(j)), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.ArgAt<JournalEntry>(0)));
        jeRepo.GetQueryableAsync().Returns(_ => Task.FromResult(insertedJes.AsQueryable()));

        var ccAllocRepo = Substitute.For<IRepository<CostCenterAllocation, Guid>>();
        ccAllocRepo.GetQueryableAsync().Returns(Task.FromResult(new List<CostCenterAllocation>().AsQueryable()));
        var ruleEngine = new AccountingRuleEngine(ruleRepo, fyRepo, companyRepo, new CostCenterAllocationService(ccAllocRepo, jeRepo));

        var pleRepo = Substitute.For<IRepository<PaymentLedgerEntry, Guid>>();
        pleRepo.GetQueryableAsync().Returns(Task.FromResult(new List<PaymentLedgerEntry>().AsQueryable()));
        var pleService = new PaymentLedgerService(pleRepo);

        var dimRepo = Substitute.For<IRepository<AccountingDimension, Guid>>();
        dimRepo.GetListAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(new List<AccountingDimension>()));
        dimRepo.GetListAsync(Arg.Any<Expression<Func<AccountingDimension, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<AccountingDimension>()));
        var dimFilterRepo = Substitute.For<IRepository<AccountingDimensionFilter, Guid>>();
        dimFilterRepo.GetQueryableAsync().Returns(Task.FromResult(new List<AccountingDimensionFilter>().AsQueryable()));
        var dimService = new AccountingDimensionService(
            dimRepo, dimFilterRepo,
            Substitute.For<IRepository<GlDimensionValue, Guid>>(),
            Substitute.For<IRepository<Account, Guid>>(),
            companyRepo);

        var periodRepo = Substitute.For<IRepository<AccountingPeriod, Guid>>();
        periodRepo.GetQueryableAsync().Returns(Task.FromResult(new List<AccountingPeriod>().AsQueryable()));

        var settingsCache = Substitute.For<IDistributedCache<CompanySettingsCacheItem>>();
        settingsCache.GetOrAddAsync(
                Arg.Any<string>(),
                Arg.Any<Func<Task<CompanySettingsCacheItem>>>(),
                Arg.Any<Func<Microsoft.Extensions.Caching.Distributed.DistributedCacheEntryOptions>?>(),
                Arg.Any<bool?>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>())
            .Returns(async ci => (CompanySettingsCacheItem?)await ci.ArgAt<Func<Task<CompanySettingsCacheItem>>>(1)());

        var sleRepo = Substitute.For<IRepository<StockLedgerEntry, Guid>>();
        sleRepo.GetListAsync(Arg.Any<Expression<Func<StockLedgerEntry, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var pred = ci.ArgAt<Expression<Func<StockLedgerEntry, bool>>>(0).Compile();
                return Task.FromResult((sles ?? []).Where(pred).ToList());
            });

        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetAsync(Arg.Any<Guid>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(new Warehouse(ci.ArgAt<Guid>(0), company.Id, "Main") { DefaultAccountId = defaultStockAccountId }));
        var whAccountRepo = Substitute.For<IRepository<WarehouseAccount, Guid>>();
        whAccountRepo.GetQueryableAsync().Returns(Task.FromResult(new List<WarehouseAccount>().AsQueryable()));
        if (defaultStockAccountId.HasValue)
            company.DefaultInventoryAccountId = defaultStockAccountId;
        var whAccountSvc = new WarehouseAccountService(whAccountRepo, whRepo, companyRepo, Substitute.For<IRepository<Account, Guid>>());

        var budgetRepo = Substitute.For<IRepository<Budget, Guid>>();
        budgetRepo.GetListAsync(Arg.Any<Expression<Func<Budget, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<Budget>()));
        budgetRepo.GetQueryableAsync().Returns(Task.FromResult(new List<Budget>().AsQueryable()));
        var budgetSvc = new BudgetValidationService(budgetRepo, jeRepo, fyRepo);

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.FindAsync(Arg.Any<Guid>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(items.FirstOrDefault(x => x.Id == ci.ArgAt<Guid>(0))));

        var deferredSvc = new DeferredAccountingService(
            jeRepo,
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            fyRepo,
            companyRepo);

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetService<IRepository<Item, Guid>>().Returns(itemRepo);
        lazy.LazyGetRequiredService<IRepository<Item, Guid>>().Returns(itemRepo);
        lazy.LazyGetRequiredService<WarehouseAccountService>().Returns(whAccountSvc);
        lazy.LazyGetRequiredService<DeferredAccountingService>().Returns(deferredSvc);

        pleService.LazyServiceProvider = lazy;
        ruleEngine.LazyServiceProvider = lazy;

        var orchestrator = new DocumentPostingOrchestrator(
            ruleEngine, pleService, budgetSvc, dimService,
            new CompanySettingsCache(companyRepo, settingsCache),
            jeRepo, pleRepo, periodRepo, fyRepo, companyRepo,
            sleRepo, Substitute.For<IRepository<StockEntry, Guid>>(), whAccountSvc, guidGen)
        {
            LazyServiceProvider = lazy,
        };

        var commonPartyRepo = Substitute.For<IRepository<PartyLink, Guid>>();
        commonPartyRepo.GetQueryableAsync().Returns(Task.FromResult(new List<PartyLink>().AsQueryable()));
        var commonPartySvc = new CommonPartyAccountingService(
            Substitute.For<Volo.Abp.Settings.ISettingProvider>(),
            commonPartyRepo,
            jeRepo,
            fyRepo,
            Substitute.For<IRepository<Customer, Guid>>(),
            Substitute.For<IRepository<Supplier, Guid>>(),
            companyRepo,
            pleService);

        var repostSvc = new GlRepostService(ruleEngine, orchestrator, commonPartySvc, jeRepo, fyRepo, companyRepo)
        {
            LazyServiceProvider = lazy,
        };

        return (orchestrator, repostSvc, insertedJes);
    }

    [Fact]
    public async Task PurchaseInvoice_NonUpdateStock_DebitsSrbnbForStockItems_AndExpenseForServicesAndDropShip()
    {
        var companyId = Guid.NewGuid();
        var apId = Guid.NewGuid();
        var expenseId = Guid.NewGuid();
        var srbnbId = Guid.NewGuid();
        var stockItemId = Guid.NewGuid();
        var serviceItemId = Guid.NewGuid();
        var dropShipItemId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc);

        var company = new Company(companyId, "Perpetual Co")
        {
            CurrencyCode = "MYR",
            EnablePerpetualInventory = true,
            DefaultPayableAccountId = apId,
            DefaultExpenseAccountId = expenseId,
            StockReceivedButNotBilledAccountId = srbnbId,
        };
        var fy = new FiscalYear(Guid.NewGuid(), companyId, "FY2026",
            new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc));
        var rules = new List<AccountingRule>
        {
            new(Guid.NewGuid(), companyId, "PI - DR Exp", "PurchaseInvoice", true, AccountSource.ItemExpense, AmountSource.PurchaseExpenseTotal) { SortOrder = 1 },
            new(Guid.NewGuid(), companyId, "PI - CR AP", "PurchaseInvoice", false, AccountSource.SupplierPayable, AmountSource.GrandTotal) { SortOrder = 2 },
        };
        var items = new List<Item>
        {
            new(stockItemId, companyId, "SKU-1", "Stock Widget", ItemType.Goods) { MaintainStock = true },
            new(serviceItemId, companyId, "SVC-1", "Delivery Fee", ItemType.Service) { MaintainStock = false },
            new(dropShipItemId, companyId, "DS-1", "Drop-Shipped Unit", ItemType.Goods) { MaintainStock = true },
        };

        var (_, repostSvc, insertedJes) = CreateHarness(company, fy, rules, items);

        var pi = new PurchaseInvoice(Guid.NewGuid(), companyId, Guid.NewGuid(), "PI-001", postingDate)
        {
            UpdateStock = false,
            CreditToAccountId = apId,
        };
        pi.AddItem(stockItemId, "Stock Widget", 10m, 50m, 0m);      // 500 -> SRBNB
        pi.AddItem(serviceItemId, "Delivery Fee", 1m, 100m, 0m);     // 100 -> Expense
        pi.AddItem(dropShipItemId, "Drop-Shipped Unit", 1m, 200m, 0m); // 200 -> Expense (DeliveredBySupplier)
        pi.Items.Last().DeliveredBySupplier = true;

        var journal = await repostSvc.RebuildPurchaseInvoiceGlAsync(pi);

        journal.Lines.Where(l => l.IsDebit && l.AccountId == srbnbId).Sum(l => l.Amount).ShouldBe(500m);
        journal.Lines.Where(l => l.IsDebit && l.AccountId == expenseId).Sum(l => l.Amount).ShouldBe(300m);
        journal.Lines.Where(l => !l.IsDebit && l.AccountId == apId).Sum(l => l.Amount).ShouldBe(800m);

        // Periodic inventory (EnablePerpetualInventory = false) expenses entire PI
        company.EnablePerpetualInventory = false;
        var periodicJournal = await repostSvc.RebuildPurchaseInvoiceGlAsync(pi);
        periodicJournal.Lines.Where(l => l.IsDebit && l.AccountId == srbnbId).ShouldBeEmpty();
        periodicJournal.Lines.Where(l => l.IsDebit && l.AccountId == expenseId).Sum(l => l.Amount).ShouldBe(800m);
    }

    [Fact]
    public async Task PurchaseReceipt_AndDeliveryNote_RespectPerpetualFlag_AndResolveNullSrbnbRule()
    {
        var companyId = Guid.NewGuid();
        var stockAcctId = Guid.NewGuid();
        var srbnbId = Guid.NewGuid();
        var customSrbnbId = Guid.NewGuid();
        var cogsId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 7, 2, 0, 0, 0, DateTimeKind.Utc);

        var company = new Company(companyId, "Stock Co")
        {
            CurrencyCode = "MYR",
            EnablePerpetualInventory = true,
            DefaultInventoryAccountId = stockAcctId,
            StockReceivedButNotBilledAccountId = srbnbId,
            DefaultExpenseAccountId = cogsId,
        };
        var fy = new FiscalYear(Guid.NewGuid(), companyId, "FY2026",
            new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc));
        var rules = new List<AccountingRule>
        {
            new(Guid.NewGuid(), companyId, "PR - DR Stock", "PurchaseReceipt", true, AccountSource.WarehouseStock, AmountSource.PurchaseExpenseTotal) { SortOrder = 1 },
            // Seeded rule with FixedAccountId = null must still resolve Company.StockReceivedButNotBilledAccountId or override
            new(Guid.NewGuid(), companyId, "PR - CR SRBNB", "PurchaseReceipt", false, AccountSource.FixedAccount, AmountSource.PurchaseExpenseTotal) { SortOrder = 2, FixedAccountId = null },
            new(Guid.NewGuid(), companyId, "DN - DR COGS", "DeliveryNote", true, AccountSource.ItemExpense, AmountSource.StockCostTotal) { SortOrder = 1 },
            new(Guid.NewGuid(), companyId, "DN - CR Stock", "DeliveryNote", false, AccountSource.WarehouseStock, AmountSource.StockCostTotal) { SortOrder = 2 },
        };

        var costCenterId = Guid.NewGuid();
        company.DefaultCostCenterId = costCenterId;
        var dn = new DeliveryNote(Guid.NewGuid(), companyId, Guid.NewGuid(), Guid.NewGuid(), "DN-001", postingDate);
        var shipped = new StockLedgerEntry(
            Guid.NewGuid(), companyId, Guid.NewGuid(), dn.WarehouseId, postingDate, TimeSpan.Zero, -5m, 50m, 0m, 0m,
            voucherType: "DeliveryNote", voucherId: dn.Id);

        var (orchestrator, _, insertedJes) = CreateHarness(company, fy, rules, [], sles: [shipped], defaultStockAccountId: stockAcctId);

        var dnJe = await orchestrator.PostDeliveryNoteAsync(dn);
        dnJe.ShouldNotBeNull();
        dnJe!.ReferenceNumber.ShouldBe("DN-001");
        dnJe.Lines.ShouldAllBe(l => l.CostCenterId == costCenterId);
        dnJe.Lines.Single(l => l.IsDebit).AccountId.ShouldBe(cogsId);
        dnJe.Lines.Single(l => !l.IsDebit).AccountId.ShouldBe(stockAcctId);
        dnJe.Lines.Single(l => l.IsDebit).Amount.ShouldBe(250m);

        var pr = new PurchaseReceipt(Guid.NewGuid(), companyId, Guid.NewGuid(), Guid.NewGuid(), "PR-001", postingDate);
        pr.AddItem(Guid.NewGuid(), "Widget", 5m, 100m, 0m);

        var prJe = await orchestrator.PostPurchaseReceiptAsync(pr, stockAcctId, customSrbnbId);
        prJe.ShouldNotBeNull();
        prJe!.Lines.Single(l => l.IsDebit).AccountId.ShouldBe(stockAcctId);
        prJe.Lines.Single(l => !l.IsDebit).AccountId.ShouldBe(customSrbnbId);

        // When perpetual inventory is disabled, neither PR nor DN posts GL
        company.EnablePerpetualInventory = false;
        var countBefore = insertedJes.Count;
        var periodicPr = await orchestrator.PostPurchaseReceiptAsync(pr, stockAcctId, customSrbnbId);
        periodicPr.ShouldBeNull();

        var periodicDn = await orchestrator.PostDeliveryNoteAsync(dn);
        periodicDn.ShouldBeNull();
        insertedJes.Count.ShouldBe(countBefore);
    }

    [Fact]
    public async Task StockEntryGl_RespectsPerpetualFlag_AndCarriesRowExpenseAndDimensions()
    {
        var companyId = Guid.NewGuid();
        var stockAcctId = Guid.NewGuid();
        var defaultExpId = Guid.NewGuid();
        var customExpId = Guid.NewGuid();
        var rowCostCenterId = Guid.NewGuid();
        var rowProjectId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 7, 3, 0, 0, 0, DateTimeKind.Utc);

        var company = new Company(companyId, "Mfg Co")
        {
            CurrencyCode = "MYR",
            EnablePerpetualInventory = true,
            DefaultInventoryAccountId = stockAcctId,
            DefaultExpenseAccountId = defaultExpId,
        };
        var fy = new FiscalYear(Guid.NewGuid(), companyId, "FY2026",
            new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc));

        var se = new StockEntry(Guid.NewGuid(), companyId, StockEntryType.MaterialIssue, postingDate);
        se.AddItem(itemId, 2m, sourceWarehouseId: warehouseId, targetWarehouseId: null, valuationRate: 150m);
        var row = se.Items.Single();
        row.ExpenseAccountId = customExpId;
        row.CostCenterId = rowCostCenterId;
        row.ProjectId = rowProjectId;

        var sle = new StockLedgerEntry(
            Guid.NewGuid(), companyId, itemId, warehouseId,
            postingDate, TimeSpan.Zero, -2m, 150m, 0m, 0m,
            voucherType: "StockEntry", voucherId: se.Id, voucherDetailNo: row.Id);

        var (orchestrator, _, insertedJes) = CreateHarness(company, fy, [], [], sles: [sle], defaultStockAccountId: stockAcctId);

        var je = await orchestrator.PostStockEntryAsync(se);
        je.Lines.Count.ShouldBe(2);
        var expLine = je.Lines.Single(l => l.IsDebit);
        expLine.AccountId.ShouldBe(customExpId);
        expLine.CostCenterId.ShouldBe(rowCostCenterId);
        expLine.ProjectId.ShouldBe(rowProjectId);
        expLine.Amount.ShouldBe(300m);

        var stockLine = je.Lines.Single(l => !l.IsDebit);
        stockLine.AccountId.ShouldBe(stockAcctId);
        stockLine.CostCenterId.ShouldBe(rowCostCenterId);
        stockLine.ProjectId.ShouldBe(rowProjectId);

        // Periodic inventory posts no GL journal
        company.EnablePerpetualInventory = false;
        var countBefore = insertedJes.Count;
        var periodicJe = await orchestrator.PostStockEntryAsync(se);
        periodicJe.Lines.ShouldBeEmpty();
        insertedJes.Count.ShouldBe(countBefore);
    }
}
