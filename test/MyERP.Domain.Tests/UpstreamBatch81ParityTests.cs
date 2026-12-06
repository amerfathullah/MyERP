using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Inventory.Entities;
using MyERP.Maintenance.Entities;
using MyERP.Manufacturing.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 81:
/// - DocumentConnectionsAppService.GetConnectionsAsync("SalesOrder", id) includes linked
///   Maintenance Schedule &amp; Maintenance Visit connections under Fulfillment (ERPNext PR #70613)
///   and converts FX SalesInvoice, PaymentEntry, and PurchaseOrder amounts to company currency.
/// </summary>
public class UpstreamBatch81ParityTests
{
    [Fact]
    public async Task SalesOrderConnections_IncludesMaintenanceScheduleAndVisitAndConvertsFxAmounts()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        var so = new SalesOrder(Guid.NewGuid(), companyId, customerId, "SO-CONN-001", today);
        so.AddItem(itemId, "AMC Contract", 1m, 100m, 0m);
        var soItemId = so.Items[0].Id;

        // Linked USD SalesInvoice: 100 USD @ 4.5 = 450 MYR
        var usdSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-CONN-USD", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdSi.AddItem(itemId, "AMC Contract", 1m, 100m, 0m);
        usdSi.Items[0].SalesOrderItemId = soItemId;

        // Linked USD PaymentEntry: 50 USD @ 4.5 = 225 MYR
        var usdPe = new PaymentEntry(
            Guid.NewGuid(), companyId, PaymentType.Receive, today, 50m, Guid.NewGuid(), Guid.NewGuid())
        {
            PaymentNumber = "PE-CONN-USD",
            AgainstOrderId = so.Id,
            AgainstOrderType = "SalesOrder",
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
            SourceExchangeRate = 4.5m,
            TargetExchangeRate = 1m,
        };

        // Linked Inter-company USD PurchaseOrder: 80 USD @ 4.0 = 320 MYR
        var usdPo = new PurchaseOrder(Guid.NewGuid(), companyId, supplierId, "PO-CONN-USD", today)
        {
            InterCompanySalesOrderId = so.Id,
            CurrencyCode = "USD",
            ExchangeRate = 4.0m,
        };
        usdPo.AddItem(itemId, "AMC Contract", 1m, 80m, 0m);

        // Linked MaintenanceSchedule & MaintenanceVisit (ERPNext PR #70613)
        var schedule = new MaintenanceSchedule(
            Guid.NewGuid(), companyId, today, today.AddMonths(12), "Quarterly")
        {
            SalesOrderId = so.Id,
            CustomerId = customerId,
        };
        var visit = new MaintenanceVisit(Guid.NewGuid(), companyId, today.AddMonths(3), "Scheduled")
        {
            MaintenanceScheduleId = schedule.Id,
            CustomerId = customerId,
        };

        var dnRepo = Substitute.For<IRepository<DeliveryNote, Guid>>();
        dnRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<DeliveryNote>().AsQueryable()));
        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        soRepo.GetAsync(so.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(so));
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdSi }.AsQueryable()));
        var peRepo = Substitute.For<IRepository<PaymentEntry, Guid>>();
        peRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdPe }.AsQueryable()));
        var woRepo = Substitute.For<IRepository<WorkOrder, Guid>>();
        woRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<WorkOrder>().AsQueryable()));
        var plRepo = Substitute.For<IRepository<PickList, Guid>>();
        plRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<PickList>().AsQueryable()));
        var poRepo = Substitute.For<IRepository<PurchaseOrder, Guid>>();
        poRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdPo }.AsQueryable()));
        var msRepo = Substitute.For<IRepository<MaintenanceSchedule, Guid>>();
        msRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { schedule }.AsQueryable()));
        var mvRepo = Substitute.For<IRepository<MaintenanceVisit, Guid>>();
        mvRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { visit }.AsQueryable()));

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IRepository<DeliveryNote, Guid>>().Returns(dnRepo);
        lazy.LazyGetRequiredService<IRepository<SalesOrder, Guid>>().Returns(soRepo);
        lazy.LazyGetRequiredService<IRepository<SalesInvoice, Guid>>().Returns(siRepo);
        lazy.LazyGetRequiredService<IRepository<PaymentEntry, Guid>>().Returns(peRepo);
        lazy.LazyGetRequiredService<IRepository<WorkOrder, Guid>>().Returns(woRepo);
        lazy.LazyGetRequiredService<IRepository<PickList, Guid>>().Returns(plRepo);
        lazy.LazyGetRequiredService<IRepository<PurchaseOrder, Guid>>().Returns(poRepo);
        lazy.LazyGetService<IRepository<MaintenanceSchedule, Guid>>().Returns(msRepo);
        lazy.LazyGetService<IRepository<MaintenanceVisit, Guid>>().Returns(mvRepo);

        var svc = new DocumentConnectionsAppService { LazyServiceProvider = lazy };
        var connections = await svc.GetConnectionsAsync("SalesOrder", so.Id);

        var fulfill = connections.Groups.Single(g => g.Label == "Fulfillment");
        var msItem = fulfill.Items.Single(i => i.DocumentType == "Maintenance Schedule");
        msItem.Count.ShouldBe(1);
        msItem.Route.ShouldBe("/maintenance/schedules");
        msItem.Documents.ShouldHaveSingleItem().Id.ShouldBe(schedule.Id);

        var mvItem = fulfill.Items.Single(i => i.DocumentType == "Maintenance Visit");
        mvItem.Count.ShouldBe(1);
        mvItem.Route.ShouldBe("/maintenance/visits");
        mvItem.Documents.ShouldHaveSingleItem().Id.ShouldBe(visit.Id);

        connections.Groups.Single(g => g.Label == "Billing")
            .Items.Single().Documents.ShouldHaveSingleItem().Amount.ShouldBe(450m);
        connections.Groups.Single(g => g.Label == "Payment")
            .Items.Single().Documents.ShouldHaveSingleItem().Amount.ShouldBe(225m);
        connections.Groups.Single(g => g.Label == "Reference")
            .Items.Single().Documents.ShouldHaveSingleItem().Amount.ShouldBe(320m);
    }
}
