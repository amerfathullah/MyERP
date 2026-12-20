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
using MyERP.Core.Entities;
using MyERP.Sales;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.ObjectMapping;
using Volo.Abp.Users;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Batch 229 parity tests covering:
/// - ERPNext PR #72064: SalesTeamService allows Group SalesPerson while still rejecting Disabled SalesPerson
/// - Closed/timestamped FiscalYear posting guards in InvoiceDiscountingAppService and DunningAppService
/// </summary>
public class UpstreamBatch229ParityTests
{
    [Fact]
    public async Task SalesTeamService_AllowsGroupSalesPersonWithCommissionAndRejectsDisabled_PR72064()
    {
        var groupSpId = Guid.NewGuid();
        var disabledSpId = Guid.NewGuid();
        var groupSp = new SalesPerson(groupSpId, "Regional Sales Group") { IsGroup = true, CommissionRate = 5m };
        var disabledSp = new SalesPerson(disabledSpId, "Disabled Rep");
        disabledSp.Disable();

        var spRepo = Substitute.For<IRepository<SalesPerson, Guid>>();
        var teamRepo = Substitute.For<IRepository<SalesTeamEntry, Guid>>();
        teamRepo.GetListAsync(Arg.Any<Expression<Func<SalesTeamEntry, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<SalesTeamEntry>()));

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);

        var service = new SalesTeamService(spRepo, teamRepo) { LazyServiceProvider = lazy };

        spRepo.GetListAsync(Arg.Any<Expression<Func<SalesPerson, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<SalesPerson> { groupSp }));

        var entries = await service.SetSalesTeamAsync(
            "SalesInvoice",
            Guid.NewGuid(),
            eligibleAmount: 2000m,
            new List<SalesTeamAllocationInput>
            {
                new() { SalesPersonId = groupSpId, AllocatedPercentage = 100m },
            });

        entries.ShouldHaveSingleItem();
        entries[0].SalesPersonId.ShouldBe(groupSpId);
        entries[0].CommissionRate.ShouldBe(5m);
        entries[0].Incentives.ShouldBe(100m);

        spRepo.GetListAsync(Arg.Any<Expression<Func<SalesPerson, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<SalesPerson> { disabledSp }));

        await Should.ThrowAsync<BusinessException>(() => service.SetSalesTeamAsync(
            "SalesInvoice",
            Guid.NewGuid(),
            eligibleAmount: 2000m,
            new List<SalesTeamAllocationInput>
            {
                new() { SalesPersonId = disabledSpId, AllocatedPercentage = 100m },
            }));
    }

    [Fact]
    public async Task InvoiceDiscountingAppService_SubmitAsync_RejectsClosedFiscalYear()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var siId = Guid.NewGuid();
        var docId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 12, 31, 18, 30, 0);

        var si = new SalesInvoice(siId, companyId, customerId, "SI-ID-229", new DateTime(2026, 12, 1));
        si.AddItem(Guid.NewGuid(), "Item", 1m, 1000m, 0m);
        si.Submit();
        si.Post();

        var doc = new InvoiceDiscounting(
            docId, companyId, postingDate,
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        doc.SetInvoices(new[]
        {
            new InvoiceDiscountingInvoice(Guid.NewGuid(), docId, siId, customerId, 1000m),
        });

        var closedFy = new FiscalYear(Guid.NewGuid(), companyId, "FY2026", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31))
        {
            IsClosed = true,
        };

        var docRepo = Substitute.For<IRepository<InvoiceDiscounting, Guid>>();
        docRepo.WithDetailsAsync(Arg.Any<Expression<Func<InvoiceDiscounting, object>>[]>())
            .Returns(Task.FromResult(new[] { doc }.AsQueryable()));

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { si }.AsQueryable()));

        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { closedFy }.AsQueryable()));

        var svc = new InvoiceDiscountingAppService(
            new InvoiceDiscountingService(),
            docRepo,
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            fyRepo,
            siRepo,
            Substitute.For<IRepository<Customer, Guid>>(),
            null!);

        var ex = await Should.ThrowAsync<BusinessException>(() => svc.SubmitAsync(docId, new SubmitInvoiceDiscountingDto
        {
            LoanStartDate = new DateTime(2026, 12, 31),
            LoanPeriodDays = 30,
        }));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.FiscalYearClosed);
    }

    [Fact]
    public async Task DunningAppService_SubmitAsync_RejectsClosedFiscalYearAndAcceptsTimestampedLastDay()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var incomeAcctId = Guid.NewGuid();
        var receivableAcctId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 12, 31, 17, 45, 0);

        var company = new Company(companyId, "Dunning FY Co")
        {
            DefaultIncomeAccountId = incomeAcctId,
            DefaultReceivableAccountId = receivableAcctId,
        };

        var closedFy = new FiscalYear(Guid.NewGuid(), companyId, "FY2026", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31))
        {
            IsClosed = true,
        };

        var dunningId = Guid.NewGuid();
        var dunning = new Dunning(dunningId, companyId, customerId, postingDate, 1)
        {
            DunningFee = 50m,
            IncomeAccountId = incomeAcctId,
        };
        dunning.AddOverduePayment(Guid.NewGuid(), 500m, new DateTime(2026, 11, 1), 60);

        var dunningRepo = Substitute.For<IRepository<Dunning, Guid>>();
        dunningRepo.WithDetailsAsync().Returns(Task.FromResult(new[] { dunning }.AsQueryable()));
        dunningRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<Dunning>().AsQueryable()));

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);

        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { closedFy }.AsQueryable()));

        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        var activityRepo = Substitute.For<IRepository<DocumentActivityLog, Guid>>();

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var currentUser = Substitute.For<ICurrentUser>();
        var mapper = Substitute.For<IObjectMapper>();
        mapper.Map<Dunning, DunningDto>(Arg.Any<Dunning>())
            .Returns(ci => new DunningDto { Id = ci.Arg<Dunning>().Id });

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IRepository<Company, Guid>>().Returns(companyRepo);
        lazy.LazyGetRequiredService<IRepository<FiscalYear, Guid>>().Returns(fyRepo);
        lazy.LazyGetRequiredService<IRepository<JournalEntry, Guid>>().Returns(jeRepo);
        lazy.LazyGetRequiredService<IRepository<DocumentActivityLog, Guid>>().Returns(activityRepo);
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentUser>().Returns(currentUser);
        lazy.LazyGetService<IObjectMapper>(Arg.Any<Func<IServiceProvider, object>>()).Returns(mapper);
        lazy.LazyGetService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetRequiredService<IObjectMapper>().Returns(mapper);

        var svc = new DunningAppService(dunningRepo, new DunningManager(dunningRepo)) { LazyServiceProvider = lazy };

        // Closed FY must be rejected
        var closedEx = await Should.ThrowAsync<BusinessException>(() => svc.SubmitAsync(dunningId));
        closedEx.Code.ShouldBe(MyERPDomainErrorCodes.FiscalYearClosed);

        // Open FY ending Dec 31 00:00:00 must match timestamped Dec 31 17:45:00
        var openFy = new FiscalYear(Guid.NewGuid(), companyId, "FY2026-OPEN", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31));
        fyRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { openFy }.AsQueryable()));

        var freshDunningId = Guid.NewGuid();
        var freshDunning = new Dunning(freshDunningId, companyId, customerId, postingDate, 1)
        {
            DunningFee = 50m,
            IncomeAccountId = incomeAcctId,
        };
        freshDunning.AddOverduePayment(Guid.NewGuid(), 500m, new DateTime(2026, 11, 1), 60);
        dunningRepo.WithDetailsAsync().Returns(Task.FromResult(new[] { freshDunning }.AsQueryable()));

        var dto = await svc.SubmitAsync(freshDunningId);
        dto.Id.ShouldBe(freshDunningId);
        await jeRepo.Received(1).InsertAsync(Arg.Is<JournalEntry>(j => j.FiscalYearId == openFy.Id), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }
}
