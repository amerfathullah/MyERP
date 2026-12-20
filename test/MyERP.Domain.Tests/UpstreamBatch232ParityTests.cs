using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Distributed;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Assets.DomainServices;
using MyERP.Assets.Entities;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.HumanResources.DomainServices;
using MyERP.HumanResources.Entities;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Tax.DomainServices;
using MyERP.Tax.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Caching;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Xunit;

namespace MyERP;

public class UpstreamBatch232ParityTests
{
    [Fact]
    public async Task DocumentPostingOrchestrator_ValidatePostingPeriodAsync_EnforcesDateOnlyFrozenAndPeriodGuards()
    {
        var companyId = Guid.NewGuid();
        var openFy = new FiscalYear(Guid.NewGuid(), companyId, "FY 2026", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31));
        var closedPeriod = new AccountingPeriod(Guid.NewGuid(), companyId, "Jun 2026", new DateTime(2026, 6, 1), new DateTime(2026, 6, 30));
        closedPeriod.Close();

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        var cache = Substitute.For<IDistributedCache<CompanySettingsCacheItem>>();
        var frozenTill = new DateTime(2026, 3, 31);
        cache.GetOrAddAsync(
                Arg.Any<string>(),
                Arg.Any<Func<Task<CompanySettingsCacheItem>>>(),
                Arg.Any<Func<DistributedCacheEntryOptions>>(),
                Arg.Any<bool?>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<CompanySettingsCacheItem?>(new CompanySettingsCacheItem
            {
                Id = companyId,
                Name = "Test Co",
                CurrencyCode = "MYR",
                AccountsFrozenTillDate = frozenTill,
            }));

        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { openFy }.AsQueryable()));

        var periodRepo = Substitute.For<IRepository<AccountingPeriod, Guid>>();
        periodRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { closedPeriod }.AsQueryable()));

        var settingsCache = new CompanySettingsCache(companyRepo, cache);
        var orchestrator = new DocumentPostingOrchestrator(
            ruleEngine: null!,
            pleService: null!,
            budgetValidationService: null!,
            dimensionService: null!,
            companySettingsCache: settingsCache,
            journalRepository: Substitute.For<IRepository<JournalEntry, Guid>>(),
            pleRepository: Substitute.For<IRepository<PaymentLedgerEntry, Guid>>(),
            periodRepository: periodRepo,
            fiscalYearRepository: fyRepo,
            companyRepository: companyRepo,
            sleRepository: Substitute.For<IRepository<StockLedgerEntry, Guid>>(),
            stockEntryRepository: Substitute.For<IRepository<StockEntry, Guid>>(),
            warehouseAccountService: null!);

        // Timestamped posting on frozen cutoff day must NOT bypass AccountsFrozenTillDate
        var frozenEx = await Should.ThrowAsync<BusinessException>(() =>
            orchestrator.ValidatePostingPeriodAsync(companyId, new DateTime(2026, 3, 31, 14, 30, 0), "SalesInvoice"));
        frozenEx.Code.ShouldBe(MyERPDomainErrorCodes.AccountingPeriodClosed);

        // Timestamped posting on last day of closed AccountingPeriod must NOT bypass closed period
        var periodEx = await Should.ThrowAsync<BusinessException>(() =>
            orchestrator.ValidatePostingPeriodAsync(companyId, new DateTime(2026, 6, 30, 18, 0, 0), "SalesInvoice"));
        periodEx.Code.ShouldBe(MyERPDomainErrorCodes.AccountingPeriodClosed);

        // Timestamped posting on last day of open FY (after frozen date, outside closed period) succeeds
        await Should.NotThrowAsync(() =>
            orchestrator.ValidatePostingPeriodAsync(companyId, new DateTime(2026, 12, 31, 23, 45, 0), "SalesInvoice"));
    }

    [Fact]
    public async Task GlRepostService_RepostForVoucherAsync_BlocksTimestampedVoucherOnClosedFyLastDay()
    {
        var companyId = Guid.NewGuid();
        var closedFy = new FiscalYear(Guid.NewGuid(), companyId, "FY 2025", new DateTime(2025, 1, 1), new DateTime(2025, 12, 31))
        {
            IsClosed = true
        };

        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.FindAsync(Arg.Any<Expression<Func<FiscalYear, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var pred = ci.Arg<Expression<Func<FiscalYear, bool>>>().Compile();
                return Task.FromResult(new[] { closedFy }.FirstOrDefault(pred));
            });

        var doc = Substitute.For<IAccountableDocument>();
        doc.Id.Returns(Guid.NewGuid());
        doc.CompanyId.Returns(companyId);
        doc.PostingDate.Returns(new DateTime(2025, 12, 31, 19, 15, 0));

        var repostService = new GlRepostService(
            ruleEngine: null!,
            postingOrchestrator: null!,
            commonPartyService: null!,
            journalRepository: Substitute.For<IRepository<JournalEntry, Guid>>(),
            fiscalYearRepository: fyRepo,
            companyRepository: Substitute.For<IRepository<Company, Guid>>());

        // Timestamped document on last day of closed FY must return null instead of reposting
        var result = await repostService.RepostForVoucherAsync(companyId, "SalesInvoice", doc.Id, doc);
        result.ShouldBeNull();
    }

    [Fact]
    public async Task AssetLifecycleManager_PostValueAdjustmentJournalEntryAsync_RejectsClosedFyAndAllowsTimestampedFyEnd()
    {
        var companyId = Guid.NewGuid();
        var categoryId = Guid.NewGuid();
        var fixedAssetAccountId = Guid.NewGuid();
        var diffAccountId = Guid.NewGuid();

        var category = new AssetCategory(categoryId, "Equipment");
        category.AddAccount(Guid.NewGuid(), companyId, fixedAssetAccountId, Guid.NewGuid(), Guid.NewGuid());

        var asset = new Asset(Guid.NewGuid(), companyId, "AST-001", "Server", new DateTime(2025, 1, 1), 10000m)
        {
            AssetCategoryId = categoryId
        };

        var closedFy = new FiscalYear(Guid.NewGuid(), companyId, "FY 2025", new DateTime(2025, 1, 1), new DateTime(2025, 12, 31))
        {
            IsClosed = true
        };
        var openFy = new FiscalYear(Guid.NewGuid(), companyId, "FY 2026", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31));

        var categoryRepo = Substitute.For<IRepository<AssetCategory, Guid>>();
        categoryRepo.WithDetailsAsync(Arg.Any<Expression<Func<AssetCategory, object>>[]>())
            .Returns(Task.FromResult(new[] { category }.AsQueryable()));

        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { closedFy, openFy }.AsQueryable()));

        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.InsertAsync(Arg.Any<JournalEntry>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<JournalEntry>()));

        var numberGen = Substitute.For<IDocumentNumberGenerator>();
        numberGen.GenerateAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<DateTime?>())
            .Returns(Task.FromResult("JE-0001"));

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var lazyProvider = Substitute.For<IAbpLazyServiceProvider>();
        lazyProvider.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazyProvider.LazyGetService<IGuidGenerator>().Returns(guidGen);
        lazyProvider.LazyGetService<IGuidGenerator>(Arg.Any<Func<IServiceProvider, object>>()).Returns(guidGen);

        var manager = new AssetLifecycleManager(
            Substitute.For<IRepository<Asset, Guid>>(),
            categoryRepo,
            Substitute.For<IRepository<Company, Guid>>(),
            fyRepo,
            jeRepo,
            numberGen)
        {
            LazyServiceProvider = lazyProvider
        };

        // Closed FY must be rejected
        var closedAdj = new AssetValueAdjustment(
            Guid.NewGuid(), "AVA-001", companyId, asset.Id, new DateTime(2025, 6, 15), 10000m, 8000m, diffAccountId);
        var closedEx = await Should.ThrowAsync<BusinessException>(() =>
            manager.PostValueAdjustmentJournalEntryAsync(closedAdj, asset));
        closedEx.Code.ShouldBe(MyERPDomainErrorCodes.FiscalYearClosed);

        // Timestamped posting on last day of open FY must succeed
        var openAdj = new AssetValueAdjustment(
            Guid.NewGuid(), "AVA-002", companyId, asset.Id, new DateTime(2026, 12, 31, 17, 45, 0), 10000m, 12000m, diffAccountId);
        var jeId = await manager.PostValueAdjustmentJournalEntryAsync(openAdj, asset);
        jeId.ShouldNotBeNull();
    }

    [Fact]
    public async Task PayrollPostingService_PostPayrollAsync_RejectsClosedFyAndAllowsTimestampedFyEnd()
    {
        var companyId = Guid.NewGuid();
        var company = new Company(companyId, "Test Co")
        {
            DefaultExpenseAccountId = Guid.NewGuid(),
            DefaultPayableAccountId = Guid.NewGuid(),
        };

        var closedFy = new FiscalYear(Guid.NewGuid(), companyId, "FY 2025", new DateTime(2025, 1, 1), new DateTime(2025, 12, 31))
        {
            IsClosed = true
        };
        var openFy = new FiscalYear(Guid.NewGuid(), companyId, "FY 2026", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31));

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(company));

        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { closedFy, openFy }.AsQueryable()));

        JournalEntry? insertedJe = null;
        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.InsertAsync(Arg.Any<JournalEntry>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                insertedJe = ci.Arg<JournalEntry>();
                return Task.FromResult(insertedJe);
            });

        var numberGen = Substitute.For<IDocumentNumberGenerator>();
        numberGen.GenerateAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<DateTime?>())
            .Returns(Task.FromResult("JE-PAY-001"));

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());

        var service = new PayrollPostingService(
            jeRepo,
            companyRepo,
            fyRepo,
            Substitute.For<IRepository<Loan, Guid>>(),
            numberGen,
            guidGen);

        var closedPayroll = new PayrollEntry(
            Guid.NewGuid(), companyId, "PAY-2025-12", 2025, 12, new DateTime(2025, 12, 31, 16, 0, 0));
        closedPayroll.AddLine(Guid.NewGuid(), "Alice", 5000m, 0m, 0m, 0m, 0m, 0m, 0m, 0m);

        var ex = await Should.ThrowAsync<BusinessException>(() => service.PostPayrollAsync(closedPayroll));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.FiscalYearClosed);

        var openPayroll = new PayrollEntry(
            Guid.NewGuid(), companyId, "PAY-2026-12", 2026, 12, new DateTime(2026, 12, 31, 16, 0, 0));
        openPayroll.AddLine(Guid.NewGuid(), "Alice", 5000m, 0m, 0m, 0m, 0m, 0m, 0m, 0m);

        await service.PostPayrollAsync(openPayroll);
        insertedJe.ShouldNotBeNull();
        insertedJe!.FiscalYearId.ShouldBe(openFy.Id);
    }

    [Fact]
    public async Task TaxWithholdingService_DateOnlyFyAndLdcBounds_IncludeTimestampedEndDayEntries()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var categoryId = Guid.NewGuid();
        var fyStart = new DateTime(2026, 1, 1);
        var fyEnd = new DateTime(2026, 12, 31);

        var endDayEntry = new TaxWithholdingEntry(
            Guid.NewGuid(), companyId, supplierId, "PurchaseInvoice", Guid.NewGuid(),
            Guid.NewGuid(), 10m, 1000m, new DateTime(2026, 12, 31, 21, 0, 0))
        {
            TaxCategory = "Section 107A"
        };
        endDayEntry.Submit();

        var ldc = new LowerDeductionCertificate(
            Guid.NewGuid(), companyId, supplierId, categoryId,
            "LDC-2026-01", 2m, 50000m, new DateTime(2026, 1, 1), new DateTime(2026, 6, 30));

        var entryRepo = Substitute.For<IRepository<TaxWithholdingEntry, Guid>>();
        entryRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { endDayEntry }.AsQueryable()));

        var ldcRepo = Substitute.For<IRepository<LowerDeductionCertificate, Guid>>();
        ldcRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { ldc }.AsQueryable()));

        var service = new TaxWithholdingService(entryRepo, ldcRepo);

        (await service.HasHistoricalWithholdingAsync(supplierId, "Section 107A", fyStart, fyEnd)).ShouldBeTrue();
        (await service.GetCumulativeInvoicedAsync(supplierId, fyStart, fyEnd)).ShouldBe(1000m);
        (await service.GetPreviouslyDeductedAsync(supplierId, fyStart, fyEnd)).ShouldBe(100m);

        var endDayPosting = new DateTime(2026, 6, 30, 19, 30, 0);
        ldc.CoversDate(endDayPosting).ShouldBeTrue();
        var ldcDetails = await service.GetLdcDetailsAsync(companyId, supplierId, categoryId, endDayPosting);
        ldcDetails.ShouldNotBeNull();
        ldcDetails!.CertificateNumber.ShouldBe("LDC-2026-01");
    }
}
