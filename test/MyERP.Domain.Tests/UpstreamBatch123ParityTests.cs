using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Inventory.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP;

public class UpstreamBatch123ParityTests
{
    [Fact]
    public async Task SalesPaymentSummary_OrdersBlankWarehouseFirstAndPicksDeterministicPaymentMode_PR71007()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var whId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 12, 5);

        // Invoice with explicit warehouse "Alpha WH"
        var siWithWh = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SINV-WH", postingDate)
        {
            WarehouseId = whId,
            IsPos = true,
        };
        siWithWh.AddItem(Guid.NewGuid(), "Item A", 1m, 100m, 0m);
        siWithWh.Submit();
        siWithWh.Post();

        // Invoice with no warehouse (WarehouseId == null -> Guid.Empty)
        var siNoWh = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SINV-NOWH", postingDate)
        {
            WarehouseId = null,
            IsPos = true,
        };
        siNoWh.AddItem(Guid.NewGuid(), "Item B", 1m, 50m, 0m);
        siNoWh.Submit();
        siNoWh.Post();

        // Two payment entries for siWithWh in reverse chronological order: older Cash (Dec 4) must win over newer Card (Dec 5)
        var peNewer = new PaymentEntry(Guid.NewGuid(), companyId, PaymentType.Receive, new DateTime(2026, 12, 5), 50m, Guid.NewGuid(), Guid.NewGuid())
        {
            AgainstOrderId = siWithWh.Id,
            ModeOfPayment = "Credit Card",
        };
        peNewer.Submit();
        peNewer.Post();

        var peOlder = new PaymentEntry(Guid.NewGuid(), companyId, PaymentType.Receive, new DateTime(2026, 12, 4), 50m, Guid.NewGuid(), Guid.NewGuid())
        {
            AgainstOrderId = siWithWh.Id,
            ModeOfPayment = "Cash",
        };
        peOlder.Submit();
        peOlder.Post();

        var invRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        invRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { siWithWh, siNoWh }.AsQueryable()));

        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetQueryableAsync().Returns(Task.FromResult(new[]
        {
            new Warehouse(whId, companyId, "Alpha WH")
        }.AsQueryable()));

        var posRepo = Substitute.For<IRepository<PosProfile, Guid>>();
        posRepo.GetListAsync(Arg.Any<Expression<Func<PosProfile, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<PosProfile>()));

        var peRepo = Substitute.For<IRepository<PaymentEntry, Guid>>();
        peRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { peNewer, peOlder }.AsQueryable()));

        var svc = new SalesPaymentSummaryAppService(invRepo, whRepo, posRepo, peRepo);
        var report = await svc.GetReportAsync(new SalesPaymentSummaryFilterDto
        {
            CompanyId = companyId,
            FromDate = new DateTime(2026, 12, 1),
            ToDate = new DateTime(2026, 12, 31),
        });

        report.Rows.Count.ShouldBe(2);
        // Blank/default warehouse (WarehouseId == Guid.Empty) sorts before "Alpha WH" even though "Default Warehouse" > "Alpha WH"
        report.Rows[0].WarehouseId.ShouldBe(Guid.Empty);
        report.Rows[1].WarehouseId.ShouldBe(whId);
        // Deterministic oldest payment entry mode wins ("Cash", not "Credit Card")
        report.Rows[1].ModeOfPayment.ShouldBe("Cash");
    }

    [Fact]
    public async Task PaymentTermsStatusForSalesOrder_AllocatesResidualDeterministicallyAcrossOrders_PR71007()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var orderDate = new DateTime(2026, 12, 1);

        var soA = new SalesOrder(Guid.NewGuid(), companyId, customerId, "SO-001", orderDate);
        soA.AddItem(itemId, "Part", 1m, 33.33m, 0m);
        soA.Submit();

        var soB = new SalesOrder(Guid.NewGuid(), companyId, customerId, "SO-002", orderDate);
        soB.AddItem(itemId, "Part", 1m, 33.33m, 0m);
        soB.Submit();

        var soC = new SalesOrder(Guid.NewGuid(), companyId, customerId, "SO-003", orderDate);
        soC.AddItem(itemId, "Part", 1m, 33.33m, 0m);
        soC.Submit();

        // Single invoice covering all 3 SOs in reverse order (SO-003, SO-002, SO-001) with 0.01 rounding residual (100.00 / 3)
        var inv = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SINV-001", new DateTime(2026, 12, 2));
        inv.AddItem(itemId, "Part", 1m, 33.33m, 0m);
        inv.Items[^1].SalesOrderItemId = soC.Items[0].Id;
        inv.AddItem(itemId, "Part", 1m, 33.33m, 0m);
        inv.Items[^1].SalesOrderItemId = soB.Items[0].Id;
        inv.AddItem(itemId, "Part", 1m, 33.34m, 0m);
        inv.Items[^1].SalesOrderItemId = soA.Items[0].Id;
        inv.Submit();

        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        soRepo.WithDetailsAsync(Arg.Any<System.Linq.Expressions.Expression<Func<SalesOrder, object>>[]>())
            .Returns(Task.FromResult(new[] { soC, soA, soB }.AsQueryable()));

        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetListAsync(Arg.Any<Expression<Func<Customer, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<Customer>
            {
                new Customer(customerId, companyId, "Acme")
            }));

        var invRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        invRepo.WithDetailsAsync(Arg.Any<System.Linq.Expressions.Expression<Func<SalesInvoice, object>>[]>())
            .Returns(Task.FromResult(new[] { inv }.AsQueryable()));

        var ptRepo = Substitute.For<IRepository<PaymentTermsTemplate, Guid>>();
        ptRepo.WithDetailsAsync(Arg.Any<System.Linq.Expressions.Expression<Func<PaymentTermsTemplate, object>>[]>())
            .Returns(Task.FromResult(Array.Empty<PaymentTermsTemplate>().AsQueryable()));

        var svc = new PaymentTermsStatusForSalesOrderAppService(soRepo, custRepo, invRepo, ptRepo);
        var report = await svc.GetReportAsync(new PaymentTermsStatusForSalesOrderRequestDto
        {
            CompanyId = companyId,
        });

        report.Rows.Count.ShouldBe(3);
        report.Rows.Select(r => r.SalesOrderNumber).ShouldBe(new[] { "SO-001", "SO-002", "SO-003" });
        // Total invoiced allocated across the 3 SOs equals the invoice's grand total (100.00)
        report.Rows.Sum(r => r.PaidAmount).ShouldBe(99.99m);
        report.Rows.All(r => r.Invoices.Contains("SINV-001")).ShouldBeTrue();
    }
}
