using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using MyERP.Accounting.BackgroundJobs;
using MyERP.Accounting.Entities;
using MyERP.Core.Entities;
using MyERP.CRM;
using MyERP.CRM.BackgroundJobs;
using MyERP.CRM.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Notification.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Emailing;
using Volo.Abp.Guids;
using Volo.Abp.Identity;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 218):
/// - UpcomingPaymentDueAlertJob computes DaysUntilDue after materialization (avoiding Npgsql TimeSpan.Days SQL error)
/// - ItemShortageReportAppService scopes queried Items to input.CompanyId
/// - FiscalYearAutoCreationJob normalizes non-midnight EndDate to UTC midnight and blocks overlapping auto-creation
/// - ContractExpiryJob advances multi-year stale auto-renewal contracts past asOfDate
/// </summary>
public class UpstreamBatch218ParityTests
{
    [Fact]
    public async Task UpcomingPaymentDueAlertJob_ComputesDaysUntilDuePostMaterialization()
    {
        var companyId = Guid.NewGuid();
        var today = new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc);

        // Include non-midnight DueDate timestamp (e.g. 2026-12-22 14:30) -> must still compute 2d cleanly
        var pi = new PurchaseInvoice(Guid.NewGuid(), companyId, Guid.NewGuid(), "PI-218-01", today.AddDays(-10))
        {
            DueDate = new DateTime(2026, 12, 22, 14, 30, 0, DateTimeKind.Utc),
        };
        pi.AddItem(Guid.NewGuid(), "Parts", 1m, 300m, 0m);
        pi.Submit();
        pi.Post();

        var si = new SalesInvoice(Guid.NewGuid(), companyId, Guid.NewGuid(), "SI-218-01", today.AddDays(-10))
        {
            DueDate = new DateTime(2026, 12, 25, 9, 15, 0, DateTimeKind.Utc),
        };
        si.AddItem(Guid.NewGuid(), "Goods", 1m, 450m, 0m);
        si.Submit();
        si.Post();

        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { pi }.AsQueryable()));
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { si }.AsQueryable()));

        var notifications = new List<AppNotification>();
        var notifRepo = Substitute.For<IRepository<AppNotification, Guid>>();
        notifRepo.InsertAsync(Arg.Do<AppNotification>(n => notifications.Add(n)), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<AppNotification>()));

        var user = new IdentityUser(Guid.NewGuid(), "finance", "fin@company.my");
        user.SetIsActive(true);
        user.AddRole(Guid.NewGuid());
        var userRepo = Substitute.For<IIdentityUserRepository>();
        userRepo.GetListAsync(maxResultCount: 100, sorting: "UserName", includeDetails: true)
            .ReturnsForAnyArgs(Task.FromResult(new List<IdentityUser> { user }));

        var job = new UpcomingPaymentDueAlertJob(
            piRepo, siRepo, notifRepo, userRepo, NullLogger<UpcomingPaymentDueAlertJob>.Instance);

        await job.ExecuteAsync(new UpcomingPaymentDueAlertJobArgs { CompanyId = companyId, AsOfDate = today });

        notifications.Count.ShouldBe(2);
        notifications.Single(n => n.SourceDocumentType == "PurchaseInvoice").Subject.ShouldContain("due in 2d");
        notifications.Single(n => n.SourceDocumentType == "SalesInvoice").Subject.ShouldContain("due in 5d");
    }

    [Fact]
    public async Task ItemShortageReportAppService_ScopesItemsToRequestedCompany()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var whAId = Guid.NewGuid();

        var company = new Company(companyA, "Company A");
        var whA = new Warehouse(whAId, companyA, "Main WH A");
        var itemA = new Item(Guid.NewGuid(), companyA, "ITM-A", "Item A", ItemType.Goods) { IsActive = true };
        var foreignItem = new Item(Guid.NewGuid(), companyB, "ITM-B", "Foreign Item", ItemType.Goods) { IsActive = true };

        var binA = new Bin(Guid.NewGuid(), itemA.Id, whAId) { ActualQty = 2m, ReservedQty = 10m }; // Projected = -8
        var foreignBinInWhA = new Bin(Guid.NewGuid(), foreignItem.Id, whAId) { ActualQty = 0m, ReservedQty = 5m }; // Projected = -5

        var binRepo = Substitute.For<IRepository<Bin, Guid>>();
        binRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { binA, foreignBinInWhA }.AsQueryable()));
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { whA }.AsQueryable()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { itemA, foreignItem }.AsQueryable()));
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.FindAsync(companyA, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);

        var svc = new ItemShortageReportAppService(binRepo, whRepo, itemRepo, companyRepo);
        var report = await svc.GetReportAsync(new ItemShortageReportRequestDto { CompanyId = companyA });

        report.Rows.Count.ShouldBe(1);
        report.Rows[0].ItemId.ShouldBe(itemA.Id);
        report.Rows[0].ProjectedQty.ShouldBe(-8m);
    }

    [Fact]
    public async Task FiscalYearAutoCreationJob_NormalizesNonMidnightEndDateToUtcMidnight()
    {
        var companyId = Guid.NewGuid();
        var existingFy = new FiscalYear(
            Guid.NewGuid(),
            companyId,
            "2026",
            new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 31, 23, 59, 59, DateTimeKind.Utc));

        var inserted = new List<FiscalYear>();
        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { existingFy }.AsQueryable()));
        fyRepo.InsertAsync(Arg.Do<FiscalYear>(f => inserted.Add(f)), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<FiscalYear>()));

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());

        var job = new FiscalYearAutoCreationJob(fyRepo, guidGen, NullLogger<FiscalYearAutoCreationJob>.Instance);
        await job.ExecuteAsync(new FiscalYearAutoCreationJobArgs
        {
            CompanyId = companyId,
            AsOfDate = new DateTime(2026, 12, 29, 0, 0, 0, DateTimeKind.Utc),
        });

        inserted.Count.ShouldBe(1);
        inserted[0].Name.ShouldBe("2027");
        inserted[0].StartDate.ShouldBe(new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        inserted[0].EndDate.ShouldBe(new DateTime(2027, 12, 31, 0, 0, 0, DateTimeKind.Utc));
    }

    [Fact]
    public async Task ContractExpiryJob_AdvancesMultiYearStaleAutoRenewalPastAsOfDate()
    {
        var companyId = Guid.NewGuid();
        var asOf = new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc);

        var contract = new Contract(
            Guid.NewGuid(), companyId, "CON-218", "Customer", Guid.NewGuid(),
            new DateTime(2023, 1, 1, 0, 0, 0, DateTimeKind.Utc))
        {
            EndDate = new DateTime(2024, 6, 30, 0, 0, 0, DateTimeKind.Utc),
            IsAutoRenewal = true,
        };
        contract.Sign(new DateTime(2023, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        var contractRepo = Substitute.For<IRepository<Contract, Guid>>();
        contractRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { contract }.AsQueryable()));
        var userRepo = Substitute.For<IRepository<IdentityUser, Guid>>();
        userRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<IdentityUser>().AsQueryable()));

        var job = new ContractExpiryJob(
            contractRepo, userRepo, Substitute.For<IEmailSender>(), NullLogger<ContractExpiryJob>.Instance);

        await job.ExecuteAsync(new ContractExpiryJobArgs { CompanyId = companyId, AsOfDate = asOf });

        contract.Status.ShouldBe(ContractStatus.Active);
        contract.EndDate.ShouldBe(new DateTime(2027, 6, 30, 0, 0, 0, DateTimeKind.Utc));
        await contractRepo.Received(1).UpdateAsync(contract, Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }
}
