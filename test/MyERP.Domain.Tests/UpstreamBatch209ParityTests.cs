using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using MyERP.Core;
using MyERP.HumanResources.BackgroundJobs;
using MyERP.HumanResources.Entities;
using MyERP.Inventory;
using MyERP.Inventory.BackgroundJobs;
using MyERP.Inventory.Entities;
using MyERP.Notification.Entities;
using MyERP.Purchasing.BackgroundJobs;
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
/// Upstream ERPNext parity tests (Batch 209):
/// - StockReservationAutoCancelJob loads SalesOrder.Items via WithDetailsAsync and cancels reservations for Closed/Completed/100%-delivered SOs
/// - SupplierScorecardEvaluationJob loads PurchaseOrder.Items via WithDetailsAsync and clears Supplier PO/RFQ blocks on benefit-of-doubt reset
/// - BatchExpiryAlertJob scopes batches to args.CompanyId and stamps args.TenantId on AppNotification
/// - LeaveAutoAllocationJob scopes carry-forward by CompanyId, honors MaxCarryForwardDays == 0 as uncapped, and stamps TenantId
/// </summary>
public class UpstreamBatch209ParityTests
{
    [Fact]
    public async Task StockReservationAutoCancelJob_CancelsReservationsForClosedAndFullyDeliveredSalesOrders()
    {
        var companyId = Guid.NewGuid();
        var custId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var whId = Guid.NewGuid();

        // 1) Closed Sales Order (not yet delivered) -> reservation must be cancelled
        var closedSo = new SalesOrder(Guid.NewGuid(), companyId, custId, "SO-CLOSED", DateTime.UtcNow.Date);
        closedSo.AddItem(itemId, "Widget", 10m, 100m, 0m);
        closedSo.Submit();
        closedSo.Close();

        var closedRes = new StockReservationEntry(Guid.NewGuid(), companyId, itemId, whId, "SalesOrder", closedSo.Id, 10m, 10m);
        closedRes.Submit();

        // 2) Fully delivered Sales Order (loaded via WithDetailsAsync(s => s.Items)) -> reservation must be cancelled
        var deliveredSo = new SalesOrder(Guid.NewGuid(), companyId, custId, "SO-DELIV", DateTime.UtcNow.Date);
        deliveredSo.AddItem(itemId, "Widget", 5m, 100m, 0m);
        deliveredSo.Submit();
        deliveredSo.Items[0].DeliveredQty = 5m;

        var deliveredRes = new StockReservationEntry(Guid.NewGuid(), companyId, itemId, whId, "SalesOrder", deliveredSo.Id, 5m, 5m);
        deliveredRes.Submit();

        // 3) Open partially delivered SO -> reservation stays active
        var openSo = new SalesOrder(Guid.NewGuid(), companyId, custId, "SO-OPEN", DateTime.UtcNow.Date);
        openSo.AddItem(itemId, "Widget", 10m, 100m, 0m);
        openSo.Submit();
        openSo.Items[0].DeliveredQty = 2m;

        var openRes = new StockReservationEntry(Guid.NewGuid(), companyId, itemId, whId, "SalesOrder", openSo.Id, 8m, 10m);
        openRes.Submit();

        var resRepo = Substitute.For<IRepository<StockReservationEntry, Guid>>();
        resRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { closedRes, deliveredRes, openRes }.AsQueryable()));
        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        soRepo.WithDetailsAsync(Arg.Any<Expression<Func<SalesOrder, object>>[]>())
            .Returns(Task.FromResult(new[] { closedSo, deliveredSo, openSo }.AsQueryable()));

        var job = new StockReservationAutoCancelJob(resRepo, soRepo, NullLogger<StockReservationAutoCancelJob>.Instance);
        await job.ExecuteAsync(new StockReservationAutoCancelJobArgs { CompanyId = companyId });

        closedRes.Status.ShouldBe(DocumentStatus.Cancelled);
        deliveredRes.Status.ShouldBe(DocumentStatus.Cancelled);
        openRes.Status.ShouldBe(DocumentStatus.Submitted);
    }

    [Fact]
    public async Task SupplierScorecardEvaluationJob_ClearsStaleBlockOnBenefitOfDoubt_AndLoadsPoItems()
    {
        var companyId = Guid.NewGuid();
        var supplierIdleId = Guid.NewGuid();
        var supplierActiveId = Guid.NewGuid();
        var asOf = new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc);

        // Supplier 1: previously blocked, now 90 days idle -> reset to 100 must clear PreventPurchaseOrders/PreventRfqs
        var idleSupplier = new Supplier(supplierIdleId, companyId, "Reformed Vendor")
        {
            PreventPurchaseOrders = true,
            PreventRfqs = true,
        };
        var idleScorecard = new SupplierScorecard(Guid.NewGuid(), supplierIdleId, companyId);
        idleScorecard.AddStanding("Poor", 0m, 50m, warnRfqs: true, warnPos: true, preventRfqs: true, preventPos: true);
        idleScorecard.AddStanding("Good", 50m, 100m, warnRfqs: false, warnPos: false, preventRfqs: false, preventPos: false);
        idleScorecard.UpdateScore(20m);

        // Supplier 2: 100% received PO loaded via WithDetailsAsync(p => p.Items) -> must score 100, NOT 0
        var activeSupplier = new Supplier(supplierActiveId, companyId, "Reliable Vendor");
        var activeScorecard = new SupplierScorecard(Guid.NewGuid(), supplierActiveId, companyId);
        activeScorecard.AddStanding("Poor", 0m, 50m, warnRfqs: true, warnPos: true, preventRfqs: true, preventPos: true);
        activeScorecard.AddStanding("Good", 50m, 100m, warnRfqs: false, warnPos: false, preventRfqs: false, preventPos: false);

        var po = new PurchaseOrder(Guid.NewGuid(), companyId, supplierActiveId, "PO-REL-01", asOf.AddDays(-5));
        po.AddItem(Guid.NewGuid(), "Steel", 10m, 50m, 0m);
        po.Submit();
        po.Items[0].ReceivedQty = 10m;

        var scRepo = Substitute.For<IRepository<SupplierScorecard, Guid>>();
        scRepo.WithDetailsAsync(Arg.Any<Expression<Func<SupplierScorecard, object>>[]>())
            .Returns(Task.FromResult(new[] { idleScorecard, activeScorecard }.AsQueryable()));
        var poRepo = Substitute.For<IRepository<PurchaseOrder, Guid>>();
        poRepo.WithDetailsAsync(Arg.Any<Expression<Func<PurchaseOrder, object>>[]>())
            .Returns(Task.FromResult(new[] { po }.AsQueryable()));
        var prRepo = Substitute.For<IRepository<PurchaseReceipt, Guid>>();
        prRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<PurchaseReceipt>().AsQueryable()));
        var supRepo = Substitute.For<IRepository<Supplier, Guid>>();
        supRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { idleSupplier, activeSupplier }.AsQueryable()));
        supRepo.FindAsync(supplierIdleId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(idleSupplier);
        supRepo.FindAsync(supplierActiveId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(activeSupplier);
        var userRepo = Substitute.For<IRepository<IdentityUser, Guid>>();
        userRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<IdentityUser>().AsQueryable()));

        var job = new SupplierScorecardEvaluationJob(
            scRepo, poRepo, prRepo, supRepo, userRepo,
            Substitute.For<IEmailSender>(), NullLogger<SupplierScorecardEvaluationJob>.Instance);
        await job.ExecuteAsync(new SupplierScorecardEvaluationJobArgs { CompanyId = companyId, AsOfDate = asOf });

        idleScorecard.Score.ShouldBe(100m);
        idleSupplier.PreventPurchaseOrders.ShouldBeFalse();
        idleSupplier.PreventRfqs.ShouldBeFalse();

        activeScorecard.Score.ShouldBe(100m);
        activeSupplier.PreventPurchaseOrders.ShouldBeFalse();
    }

    [Fact]
    public async Task BatchExpiryAlertJob_ScopesToCompany_AndStampsTenantIdOnNotifications()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var asOf = new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc);

        var itemA = new Item(Guid.NewGuid(), companyA, "ITM-A", "Item A", ItemType.Goods, tenantId);
        var itemB = new Item(Guid.NewGuid(), companyB, "ITM-B", "Item B", ItemType.Goods, tenantId);
        var batchA = new Batch(Guid.NewGuid(), itemA.Id, "BATCH-A-EXP", tenantId) { ExpiryDate = asOf.AddDays(-1) };
        var batchB = new Batch(Guid.NewGuid(), itemB.Id, "BATCH-B-EXP", tenantId) { ExpiryDate = asOf.AddDays(-1) };

        var batchRepo = Substitute.For<IRepository<Batch, Guid>>();
        batchRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { batchA, batchB }.AsQueryable()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { itemA, itemB }.AsQueryable()));

        var inserted = new List<AppNotification>();
        var notifRepo = Substitute.For<IRepository<AppNotification, Guid>>();
        notifRepo.InsertAsync(Arg.Do<AppNotification>(n => inserted.Add(n)), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => ci.Arg<AppNotification>());

        var user = new IdentityUser(Guid.NewGuid(), "stockmgr", "stock@example.com", tenantId);
        user.AddRole(Guid.NewGuid());
        var userRepo = Substitute.For<IIdentityUserRepository>();
        userRepo.GetListAsync(maxResultCount: 50, sorting: "UserName", includeDetails: true)
            .ReturnsForAnyArgs(new List<IdentityUser> { user });

        var job = new BatchExpiryAlertJob(batchRepo, itemRepo, notifRepo, userRepo, NullLogger<BatchExpiryAlertJob>.Instance);
        await job.ExecuteAsync(new BatchExpiryAlertJobArgs { CompanyId = companyA, TenantId = tenantId, AsOfDate = asOf });

        inserted.Count.ShouldBe(1);
        inserted[0].TenantId.ShouldBe(tenantId);
        inserted[0].Body.ShouldNotBeNull();
        inserted[0].Body!.ShouldContain("BATCH-A-EXP");
        inserted[0].Body!.ShouldNotContain("BATCH-B-EXP");
    }

    [Fact]
    public async Task LeaveAutoAllocationJob_ScopesCarryForwardByCompany_HonorsUncappedMaxCarryForward_AndStampsTenant()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var empId = Guid.NewGuid();
        var ltId = Guid.NewGuid();
        var asOf = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);

        var emp = new Employee(empId, companyA, "EMP-01", "Amina", tenantId);
        var lt = new LeaveType(ltId, "Annual Leave", 14m, tenantId)
        {
            AllowCarryForward = true,
            MaxCarryForwardDays = 0m, // 0 = uncapped per ERPNext
            IsActive = true,
        };

        // Previous year allocation under companyB (must be ignored) and companyA (5 unused days -> carried forward!)
        var prevB = new LeaveAllocation(Guid.NewGuid(), companyB, empId, ltId, new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2025, 12, 31, 0, 0, 0, DateTimeKind.Utc), 20m, tenantId);
        var prevA = new LeaveAllocation(Guid.NewGuid(), companyA, empId, ltId, new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2025, 12, 31, 0, 0, 0, DateTimeKind.Utc), 14m, tenantId)
        {
            LeavesUsed = 9m, // Balance = 5
        };

        var empRepo = Substitute.For<IRepository<Employee, Guid>>();
        empRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { emp }.AsQueryable()));
        var ltRepo = Substitute.For<IRepository<LeaveType, Guid>>();
        ltRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { lt }.AsQueryable()));

        LeaveAllocation? inserted = null;
        var allocRepo = Substitute.For<IRepository<LeaveAllocation, Guid>>();
        allocRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { prevB, prevA }.AsQueryable()));
        allocRepo.InsertAsync(Arg.Do<LeaveAllocation>(a => inserted = a), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => ci.Arg<LeaveAllocation>());

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());

        var job = new LeaveAutoAllocationJob(empRepo, ltRepo, allocRepo, guidGen, NullLogger<LeaveAutoAllocationJob>.Instance);
        await job.ExecuteAsync(new LeaveAutoAllocationJobArgs { CompanyId = companyA, TenantId = null, AsOfDate = asOf });

        inserted.ShouldNotBeNull();
        inserted!.CarryForwardDays.ShouldBe(5m);
        inserted.TenantId.ShouldBe(tenantId);
    }
}
