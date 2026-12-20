using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using MyERP.Core;
using MyERP.Inventory;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Projects;
using MyERP.Projects.BackgroundJobs;
using MyERP.Projects.Entities;
using MyERP.Purchasing;
using MyERP.Purchasing.BackgroundJobs;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using MyERP.Support;
using MyERP.Support.BackgroundJobs;
using MyERP.Support.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Emailing;
using Volo.Abp.Guids;
using Volo.Abp.Identity;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 217):
/// - AutoReorderService materializes Bins before summing unmapped Bin.ProjectedQty (in CheckAndReorderAsync and CheckSingleItemAsync)
/// - SupplierScorecardEvaluationJob scores submitted POs in ToDeliverAndBill/ToPay/ToDeliver/ToBill/Completed statuses (not only DocumentStatus.Submitted)
/// - SupportSlaBreachJob transitions breached issues' AgreementStatus to Failed alongside IsSlaBreach
/// - TimesheetBillingStatusJob falls back to GetQueryableAsync when WithDetailsAsync is empty and ignores zero-hour/zero-amount billable rows
/// </summary>
public class UpstreamBatch217ParityTests
{
    [Fact]
    public async Task AutoReorderService_ComputesProjectedQtyForGroupWarehouses_InCheckAndReorderAndSingleItem()
    {
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var groupWhId = Guid.NewGuid();
        var childWhId = Guid.NewGuid();

        var groupWh = new Warehouse(groupWhId, companyId, "All Stores") { IsGroup = true };
        var childWh = new Warehouse(childWhId, companyId, "Main Store") { ParentWarehouseId = groupWhId };

        var item = new Item(itemId, companyId, "ITM-217", "Bolt 217", ItemType.Goods)
        {
            MaintainStock = true,
            IsActive = true,
            Uom = "Nos",
        };
        item.Reorders.Add(new ItemReorder(
            Guid.NewGuid(), itemId, childWhId,
            warehouseReorderLevel: 10m, warehouseReorderQty: 25m,
            MaterialRequestType.Purchase, warehouseGroupId: groupWhId));

        // Actual=15, Reserved=10 => ProjectedQty=5 <= ReorderLevel 10 -> triggers MR for 25
        var bin = new Bin(Guid.NewGuid(), itemId, childWhId)
        {
            ActualQty = 15m,
            ReservedQty = 10m,
        };

        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { item }.AsQueryable()));
        itemRepo.GetAsync(itemId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(item);

        var binRepo = Substitute.For<IRepository<Bin, Guid>>();
        binRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { bin }.AsQueryable()));

        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { groupWh, childWh }.AsQueryable()));

        var insertedMrs = new List<MaterialRequest>();
        var mrRepo = Substitute.For<IRepository<MaterialRequest, Guid>>();
        mrRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<MaterialRequest>().AsQueryable()));
        mrRepo.InsertAsync(Arg.Do<MaterialRequest>(m => insertedMrs.Add(m)), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<MaterialRequest>()));

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());

        var svc = new AutoReorderService(itemRepo, binRepo, whRepo, mrRepo, guidGen);

        var batchIds = await svc.CheckAndReorderAsync(companyId);
        batchIds.Count.ShouldBe(1);
        insertedMrs[0].Items.Single().Quantity.ShouldBe(25m);

        var singleId = await svc.CheckSingleItemAsync(itemId, childWhId, companyId);
        singleId.ShouldNotBeNull();
    }

    [Fact]
    public async Task SupplierScorecardEvaluationJob_EvaluatesSubmittedToDeliverAndBillPurchaseOrders()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var asOf = new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc);

        var supplier = new Supplier(supplierId, companyId, "Slow Vendor");
        var scorecard = new SupplierScorecard(Guid.NewGuid(), supplierId, companyId);
        scorecard.AddStanding("Poor", 0m, 60m, warnRfqs: true, warnPos: true, preventRfqs: false, preventPos: true);
        scorecard.AddStanding("Good", 60m, 100m, warnRfqs: false, warnPos: false, preventRfqs: false, preventPos: false);

        // Submitted PO (Status = ToDeliverAndBill) with 0% received -> fulfillment=0, delivery=100 -> combined=50 (Poor, PreventPos=true)
        var unreceivedPo = new PurchaseOrder(Guid.NewGuid(), companyId, supplierId, "PO-UNREC-217", asOf.AddDays(-10));
        unreceivedPo.AddItem(Guid.NewGuid(), "Pipe", 20m, 10m, 0m);
        unreceivedPo.Submit();
        unreceivedPo.Status.ShouldBe(DocumentStatus.ToDeliverAndBill);

        var scRepo = Substitute.For<IRepository<SupplierScorecard, Guid>>();
        scRepo.WithDetailsAsync(Arg.Any<Expression<Func<SupplierScorecard, object>>[]>())
            .Returns(Task.FromResult(new[] { scorecard }.AsQueryable()));
        var poRepo = Substitute.For<IRepository<PurchaseOrder, Guid>>();
        poRepo.WithDetailsAsync(Arg.Any<Expression<Func<PurchaseOrder, object>>[]>())
            .Returns(Task.FromResult(new[] { unreceivedPo }.AsQueryable()));
        var prRepo = Substitute.For<IRepository<PurchaseReceipt, Guid>>();
        prRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<PurchaseReceipt>().AsQueryable()));
        var supRepo = Substitute.For<IRepository<Supplier, Guid>>();
        supRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { supplier }.AsQueryable()));
        supRepo.FindAsync(supplierId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(supplier);
        var userRepo = Substitute.For<IRepository<IdentityUser, Guid>>();
        userRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<IdentityUser>().AsQueryable()));

        var job = new SupplierScorecardEvaluationJob(
            scRepo, poRepo, prRepo, supRepo, userRepo,
            Substitute.For<IEmailSender>(), NullLogger<SupplierScorecardEvaluationJob>.Instance);

        await job.ExecuteAsync(new SupplierScorecardEvaluationJobArgs { CompanyId = companyId, AsOfDate = asOf });

        scorecard.Score.ShouldBe(50m);
        supplier.PreventPurchaseOrders.ShouldBeTrue();
    }

    [Fact]
    public async Task SupportSlaBreachJob_SetsAgreementStatusFailedOnBreach()
    {
        var companyId = Guid.NewGuid();
        var now = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);

        var issue = new Issue(Guid.NewGuid(), companyId, "Urgent outage")
        {
            OpeningDate = now.AddHours(-10),
            ResolutionTime = 4m,
        };
        issue.AgreementStatus.ShouldBe(AgreementStatus.FirstResponseDue);

        var issueRepo = Substitute.For<IRepository<Issue, Guid>>();
        issueRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { issue }.AsQueryable()));
        var userRepo = Substitute.For<IRepository<IdentityUser, Guid>>();
        userRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<IdentityUser>().AsQueryable()));

        var job = new SupportSlaBreachJob(
            issueRepo, userRepo, Substitute.For<IEmailSender>(), NullLogger<SupportSlaBreachJob>.Instance);

        await job.ExecuteAsync(new SupportSlaBreachJobArgs { CompanyId = companyId, AsOfDate = now });

        issue.IsSlaBreach.ShouldBeTrue();
        issue.AgreementStatus.ShouldBe(AgreementStatus.Failed);
        await issueRepo.Received(1).UpdateAsync(issue, Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TimesheetBillingStatusJob_FallsBackToQueryableAndIgnoresZeroHourBillableDetails()
    {
        var companyId = Guid.NewGuid();
        var asOf = new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc);
        var start = asOf.AddDays(-25);
        var end = asOf.AddDays(-20);

        // Submitted timesheet with only a 0-hour / 0-amount billable detail -> must NOT send alert
        var zeroTs = new Timesheet(Guid.NewGuid(), companyId, Guid.NewGuid(), start, end);
        zeroTs.AddDetail(new TimesheetDetail(Guid.NewGuid(), zeroTs.Id, "Review", start, start, 0m)
        {
            IsBillable = true,
            BillingRate = 150m,
        });
        zeroTs.Submit();

        var tsRepo = Substitute.For<IRepository<Timesheet, Guid>>();
        tsRepo.WithDetailsAsync(Arg.Any<Expression<Func<Timesheet, object>>[]>())
            .Returns(Task.FromResult(Array.Empty<Timesheet>().AsQueryable()));
        tsRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { zeroTs }.AsQueryable()));

        var invRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        invRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<SalesInvoice>().AsQueryable()));

        var pm = new IdentityUser(Guid.NewGuid(), "pm", "pm@company.my");
        pm.SetIsActive(true);
        var userRepo = Substitute.For<IRepository<IdentityUser, Guid>>();
        userRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { pm }.AsQueryable()));

        var emailSender = Substitute.For<IEmailSender>();

        var job = new TimesheetBillingStatusJob(
            tsRepo, invRepo, userRepo, emailSender, NullLogger<TimesheetBillingStatusJob>.Instance);

        await job.ExecuteAsync(new TimesheetBillingStatusJobArgs { CompanyId = companyId, AsOfDate = asOf });

        await emailSender.DidNotReceive().SendAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<AdditionalEmailSendingArgs?>());

        // Now include a real billable timesheet -> sends alert via GetQueryableAsync fallback
        var billableTs = new Timesheet(Guid.NewGuid(), companyId, Guid.NewGuid(), start, end);
        billableTs.AddDetail(new TimesheetDetail(Guid.NewGuid(), billableTs.Id, "Development", start, start.AddHours(8), 8m)
        {
            IsBillable = true,
            BillingRate = 150m,
        });
        billableTs.Submit();
        tsRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { zeroTs, billableTs }.AsQueryable()));

        await job.ExecuteAsync(new TimesheetBillingStatusJobArgs { CompanyId = companyId, AsOfDate = asOf });

        await emailSender.Received(1).SendAsync(
            "pm@company.my",
            Arg.Is<string>(s => s.Contains("1,200.00")),
            Arg.Is<string>(b => b.Contains("8.0 hrs")),
            true,
            Arg.Any<AdditionalEmailSendingArgs?>());
    }
}
