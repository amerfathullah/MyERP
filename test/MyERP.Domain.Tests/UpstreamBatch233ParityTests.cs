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
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.MultiTenancy;
using Volo.Abp.Settings;
using Xunit;

namespace MyERP;

public class UpstreamBatch233ParityTests
{
    [Fact]
    public async Task OpeningBalanceAppService_CreateOpeningJournalAsync_RejectsClosedFyAndAllowsTimestampedFyEnd()
    {
        var companyId = Guid.NewGuid();
        var cashAccountId = Guid.NewGuid();
        var tempOpeningId = Guid.NewGuid();

        var company = new Company(companyId, "Opening Co");
        var cashAccount = new Account(cashAccountId, companyId, "1100", "Cash", AccountType.Asset);
        var tempOpening = new Account(tempOpeningId, companyId, "3999", "Temporary Opening", AccountType.Equity)
        {
            AccountSubType = AccountSubType.TemporaryOpening
        };

        var closedFy = new FiscalYear(Guid.NewGuid(), companyId, "FY 2025", new DateTime(2025, 1, 1), new DateTime(2025, 12, 31))
        {
            IsClosed = true
        };
        var openFy = new FiscalYear(Guid.NewGuid(), companyId, "FY 2026", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31));

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);

        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.GetListAsync(Arg.Any<Expression<Func<Account, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new List<Account> { cashAccount });
        accountRepo.FindAsync(Arg.Any<Expression<Func<Account, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(tempOpening);

        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.FindAsync(Arg.Any<Expression<Func<FiscalYear, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var pred = ci.Arg<Expression<Func<FiscalYear, bool>>>().Compile();
                return Task.FromResult(new[] { closedFy, openFy }.FirstOrDefault(pred));
            });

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
            .Returns("JE-OPEN-001");

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var currentTenant = Substitute.For<ICurrentTenant>();

        var lazyProvider = Substitute.For<IAbpLazyServiceProvider>();
        lazyProvider.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazyProvider.LazyGetService<IGuidGenerator>().Returns(guidGen);
        lazyProvider.LazyGetService<IGuidGenerator>(Arg.Any<Func<IServiceProvider, object>>()).Returns(guidGen);
        lazyProvider.LazyGetRequiredService<ICurrentTenant>().Returns(currentTenant);
        lazyProvider.LazyGetService<ICurrentTenant>().Returns(currentTenant);
        lazyProvider.LazyGetService<ICurrentTenant>(Arg.Any<Func<IServiceProvider, object>>()).Returns(currentTenant);

        var service = new OpeningBalanceAppService(
            jeRepo,
            Substitute.For<IRepository<JournalEntryLine, Guid>>(),
            accountRepo,
            companyRepo,
            fyRepo,
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            numberGen,
            pleService: null!)
        {
            LazyServiceProvider = lazyProvider
        };

        var closedEx = await Should.ThrowAsync<BusinessException>(() =>
            service.CreateOpeningJournalEntryAsync(new CreateOpeningJournalEntryDto
            {
                CompanyId = companyId,
                PostingDate = new DateTime(2025, 12, 31, 14, 0, 0),
                Lines = new List<OpeningJournalLineDto>
                {
                    new() { AccountId = cashAccountId, Debit = 1000m }
                }
            }));
        closedEx.Code.ShouldBe(MyERPDomainErrorCodes.FiscalYearClosed);

        var result = await service.CreateOpeningJournalEntryAsync(new CreateOpeningJournalEntryDto
        {
            CompanyId = companyId,
            PostingDate = new DateTime(2026, 12, 31, 18, 30, 0),
            Lines = new List<OpeningJournalLineDto>
            {
                new() { AccountId = cashAccountId, Debit = 1000m }
            }
        });
        insertedJe.ShouldNotBeNull();
        insertedJe!.FiscalYearId.ShouldBe(openFy.Id);
        insertedJe.IsOpening.ShouldBeTrue();
        insertedJe.EntryNumber.ShouldBe("JE-OPEN-001");
        result.EntryNumber.ShouldBe("JE-OPEN-001");
        result.TotalDebit.ShouldBe(1000m);
    }

    [Fact]
    public async Task OpeningBalanceAppService_PreservesPartyOnOpeningJeLinesAndFiltersDraftsFromOpeningStatus()
    {
        var companyId = Guid.NewGuid();
        var arAccountId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var company = new Company(companyId, "Opening Party Co") { CurrencyCode = "USD" };
        var arAccount = new Account(arAccountId, companyId, "1200", "Accounts Receivable", AccountType.Asset);
        var tempOpening = new Account(Guid.NewGuid(), companyId, "9999", "Temporary Opening", AccountType.Equity)
        {
            AccountSubType = AccountSubType.TemporaryOpening
        };
        var openFy = new FiscalYear(Guid.NewGuid(), companyId, "FY 2026", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31));

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);

        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.GetListAsync(Arg.Any<Expression<Func<Account, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new List<Account> { arAccount });
        accountRepo.FindAsync(Arg.Any<Expression<Func<Account, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(tempOpening);

        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.FindAsync(Arg.Any<Expression<Func<FiscalYear, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(openFy);

        JournalEntry? insertedJe = null;
        var postedJe = new JournalEntry(Guid.NewGuid(), companyId, openFy.Id, new DateTime(2026, 1, 1));
        postedJe.AddLine(arAccountId, 250m, true);
        postedJe.AddLine(tempOpening.Id, 250m, false);
        postedJe.Post();
        var draftJe = new JournalEntry(Guid.NewGuid(), companyId, openFy.Id, new DateTime(2026, 1, 2));
        draftJe.AddLine(arAccountId, 999m, true);
        draftJe.AddLine(tempOpening.Id, 999m, false);

        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.InsertAsync(Arg.Any<JournalEntry>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => { insertedJe = ci.Arg<JournalEntry>(); return Task.FromResult(insertedJe); });
        jeRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { postedJe, draftJe }.AsQueryable()));

        var allTempLines = new[]
        {
            new JournalEntryLine(Guid.NewGuid(), postedJe.Id, tempOpening.Id, 250m, false),
            new JournalEntryLine(Guid.NewGuid(), draftJe.Id, tempOpening.Id, 999m, false),
        };
        var lineRepo = Substitute.For<IRepository<JournalEntryLine, Guid>>();
        lineRepo.GetListAsync(Arg.Any<Expression<Func<JournalEntryLine, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var pred = ci.Arg<Expression<Func<JournalEntryLine, bool>>>().Compile();
                return Task.FromResult(allTempLines.Where(pred).ToList());
            });

        var numberGen = Substitute.For<IDocumentNumberGenerator>();
        numberGen.GenerateAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<DateTime?>()).Returns("JE-OPEN-002");

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var currentTenant = Substitute.For<ICurrentTenant>();
        var lazyProvider = Substitute.For<IAbpLazyServiceProvider>();
        lazyProvider.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazyProvider.LazyGetService<IGuidGenerator>().Returns(guidGen);
        lazyProvider.LazyGetService<IGuidGenerator>(Arg.Any<Func<IServiceProvider, object>>()).Returns(guidGen);
        lazyProvider.LazyGetRequiredService<ICurrentTenant>().Returns(currentTenant);
        lazyProvider.LazyGetService<ICurrentTenant>().Returns(currentTenant);
        lazyProvider.LazyGetService<ICurrentTenant>(Arg.Any<Func<IServiceProvider, object>>()).Returns(currentTenant);

        var service = new OpeningBalanceAppService(
            jeRepo, lineRepo, accountRepo, companyRepo, fyRepo,
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            numberGen, pleService: null!)
        {
            LazyServiceProvider = lazyProvider
        };

        await service.CreateOpeningJournalEntryAsync(new CreateOpeningJournalEntryDto
        {
            CompanyId = companyId,
            PostingDate = new DateTime(2026, 1, 1),
            Remarks = "Go-live AR migration",
            Lines = new List<OpeningJournalLineDto>
            {
                new() { AccountId = arAccountId, Debit = 500m, PartyType = "Customer", PartyId = customerId }
            }
        });

        insertedJe.ShouldNotBeNull();
        insertedJe!.IsOpening.ShouldBeTrue();
        insertedJe.Narration.ShouldBe("Go-live AR migration");
        var arLine = insertedJe.Lines.Single(l => l.AccountId == arAccountId);
        arLine.PartyType.ShouldBe("Customer");
        arLine.PartyId.ShouldBe(customerId);
        arLine.Description.ShouldBe("Go-live AR migration");

        var status = await service.GetOpeningStatusAsync(companyId);
        // Draft JE's -999 line must NOT be included in TemporaryOpeningBalance
        status.TemporaryOpeningBalance.ShouldBe(-250m);
    }

    [Fact]
    public async Task DocumentNumberGenerator_GenerateAsync_UsesNonCalendarFyYearOnTimestampedFyEndDay()
    {
        var companyId = Guid.NewGuid();
        var series = new DocumentSeries(Guid.NewGuid(), companyId, "SI Series", "SalesInvoice", "SI-")
        {
            ResetOnFiscalYear = true,
            IsActive = true
        };
        var company = new Company(companyId, "NonCal Co") { ShortName = "NC" };
        // Non-calendar FY: Apr 1 2025 – Mar 31 2026 -> fiscal year start year = 2025
        var fy2025 = new FiscalYear(Guid.NewGuid(), companyId, "FY 2025-26", new DateTime(2025, 4, 1), new DateTime(2026, 3, 31));

        var seriesRepo = Substitute.For<IRepository<DocumentSeries, Guid>>();
        seriesRepo.FindAsync(Arg.Any<Expression<Func<DocumentSeries, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(series);
        seriesRepo.UpdateAsync(Arg.Any<DocumentSeries>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<DocumentSeries>()));

        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { fy2025 }.AsQueryable()));

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.FindAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);

        var settingProvider = Substitute.For<ISettingProvider>();
        settingProvider.GetOrNullAsync(Arg.Any<string>()).Returns(Task.FromResult<string?>("false"));

        var lazyProvider = Substitute.For<IAbpLazyServiceProvider>();
        lazyProvider.LazyGetRequiredService<ISettingProvider>().Returns(settingProvider);
        lazyProvider.LazyGetService<ISettingProvider>().Returns(settingProvider);
        lazyProvider.LazyGetService<ISettingProvider>(Arg.Any<Func<IServiceProvider, object>>()).Returns(settingProvider);

        var generator = new DocumentNumberGenerator(seriesRepo, fyRepo, companyRepo)
        {
            LazyServiceProvider = lazyProvider
        };

        // Timestamped last day of FY 2025-26 must resolve FY year 2025 (not fallback calendar year 2026)
        var number = await generator.GenerateAsync("SalesInvoice", companyId, new DateTime(2026, 3, 31, 18, 30, 0));
        number.ShouldContain("2025");
        number.ShouldNotContain("2026");
    }

    [Fact]
    public async Task GeneralLedgerAppService_GetReportAsync_ResetsPnLOpeningBalanceOnTimestampedFyEndDay()
    {
        var companyId = Guid.NewGuid();
        var incomeAccountId = Guid.NewGuid();
        var cashAccountId = Guid.NewGuid();
        var fy2025Id = Guid.NewGuid();
        var fy2026Id = Guid.NewGuid();

        var fy2025 = new FiscalYear(fy2025Id, companyId, "FY 2025", new DateTime(2025, 1, 1), new DateTime(2025, 12, 31));
        var fy2026 = new FiscalYear(fy2026Id, companyId, "FY 2026", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31));

        var incomeAccount = new Account(incomeAccountId, companyId, "4000", "Sales", AccountType.Revenue);
        var cashAccount = new Account(cashAccountId, companyId, "1000", "Cash", AccountType.Asset);

        // Prior FY 2025 revenue JE
        var priorJe = new JournalEntry(Guid.NewGuid(), companyId, fy2025Id, new DateTime(2025, 6, 15));
        priorJe.AddLine(cashAccountId, 500m, isDebit: true);
        priorJe.AddLine(incomeAccountId, 500m, isDebit: false);
        priorJe.Post();

        // Current FY 2026 revenue JE on Dec 10
        var currentJe = new JournalEntry(Guid.NewGuid(), companyId, fy2026Id, new DateTime(2026, 12, 10));
        currentJe.AddLine(cashAccountId, 200m, isDebit: true);
        currentJe.AddLine(incomeAccountId, 200m, isDebit: false);
        currentJe.Post();

        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { priorJe, currentJe }.AsQueryable()));

        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { incomeAccount, cashAccount }.AsQueryable()));

        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { fy2025, fy2026 }.AsQueryable()));

        var service = new GeneralLedgerAppService(jeRepo, accountRepo, fiscalYearRepository: fyRepo);

        // Query starting with timestamp on FY 2026 end day: P&L opening must exclude FY 2025 (500), keeping only FY 2026 (200 credit = -200)
        var report = await service.GetReportAsync(new GeneralLedgerFilterDto
        {
            CompanyId = companyId,
            AccountId = incomeAccountId,
            FromDate = new DateTime(2026, 12, 31, 15, 0, 0),
            ToDate = new DateTime(2026, 12, 31, 23, 59, 0),
        });

        report.OpeningBalance.ShouldBe(-200m);
    }
}
