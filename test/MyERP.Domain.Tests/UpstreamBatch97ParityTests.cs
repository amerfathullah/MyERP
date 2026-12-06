using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Purchasing;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 97:
/// - SupplierLedgerSummaryAppService expands parent SupplierGroupId tree.
/// - CustomerLedgerSummaryAppService expands parent CustomerGroupId and TerritoryId trees.
/// - CustomersWithoutAnySalesTransactionsAppService expands parent CustomerGroupId and TerritoryId trees.
/// - InactiveCustomersAppService expands parent CustomerGroupId and TerritoryId trees.
/// - PutawayRuleAppService.GetAvailableCapacityAsync expands parent ItemGroupId tree.
/// </summary>
public class UpstreamBatch97ParityTests
{
    [Fact]
    public async Task SupplierLedgerSummary_ExpandsParentSupplierGroup()
    {
        var companyId = Guid.NewGuid();
        var parentGroupId = Guid.NewGuid();
        var childGroupId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var issueDate = new DateTime(2026, 9, 10);

        var parentGroup = new SupplierGroup(parentGroupId, "All Suppliers", isGroup: true);
        var childGroup = new SupplierGroup(childGroupId, "Raw Material Vendors", parentId: parentGroupId, isGroup: false);

        var supplier = new Supplier(supplierId, companyId, "Steel Corp")
        {
            SupplierCode = "SUP-001",
            SupplierGroupId = childGroupId,
        };

        var pi = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-97-1", issueDate);
        pi.AddItem(Guid.NewGuid(), "Steel Bar", 5m, 100m, 0m);
        pi.Submit();
        pi.Post();

        var supplierRepo = Substitute.For<IRepository<Supplier, Guid>>();
        supplierRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { supplier }.AsQueryable()));
        var invoiceRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        invoiceRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { pi }.AsQueryable()));
        var paymentRepo = Substitute.For<IRepository<PaymentEntry, Guid>>();
        paymentRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<PaymentEntry>().AsQueryable()));
        var journalRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        journalRepo.WithDetailsAsync(Arg.Any<Expression<Func<JournalEntry, object>>[]>())
            .Returns(Task.FromResult(Array.Empty<JournalEntry>().AsQueryable()));
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.FindAsync(companyId).Returns(Task.FromResult<Company?>(null));

        var groupRepo = Substitute.For<IRepository<SupplierGroup, Guid>>();
        groupRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentGroup, childGroup }.AsQueryable()));

        var lazyProvider = Substitute.For<IAbpLazyServiceProvider>();
        lazyProvider.LazyGetService<IRepository<SupplierGroup, Guid>>().Returns(groupRepo);

        var svc = new SupplierLedgerSummaryAppService(supplierRepo, invoiceRepo, paymentRepo, journalRepo, companyRepo)
        {
            LazyServiceProvider = lazyProvider,
        };

        var report = await svc.GetReportAsync(new SupplierLedgerSummaryRequestDto
        {
            CompanyId = companyId,
            SupplierGroupId = parentGroupId,
            FromDate = new DateTime(2026, 9, 1),
            ToDate = new DateTime(2026, 9, 30),
        });

        report.Rows.ShouldHaveSingleItem();
        report.Rows[0].SupplierId.ShouldBe(supplierId);
        report.Rows[0].SupplierGroupName.ShouldBe("Raw Material Vendors");
        report.Rows[0].InvoicedAmount.ShouldBe(500m);
    }

    [Fact]
    public async Task CustomerLedgerSummary_ExpandsParentCustomerGroupAndParentTerritory()
    {
        var companyId = Guid.NewGuid();
        var parentGroupId = Guid.NewGuid();
        var childGroupId = Guid.NewGuid();
        var parentTerritoryId = Guid.NewGuid();
        var childTerritoryId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var issueDate = new DateTime(2026, 9, 12);

        var parentGroup = new CustomerGroup(parentGroupId, "All Customers", isGroup: true);
        var childGroup = new CustomerGroup(childGroupId, "Retail", parentId: parentGroupId, isGroup: false);
        var parentTerritory = new Territory(parentTerritoryId, "Malaysia", isGroup: true);
        var childTerritory = new Territory(childTerritoryId, "Selangor", parentId: parentTerritoryId, isGroup: false);

        var customer = new Customer(customerId, companyId, "Klang Mart")
        {
            CustomerCode = "CUST-001",
            CustomerGroupId = childGroupId,
            TerritoryId = childTerritoryId,
        };

        var si = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-97-1", issueDate);
        si.AddItem(Guid.NewGuid(), "Widget", 4m, 250m, 0m);
        si.Submit();
        si.Post();

        var customerRepo = Substitute.For<IRepository<Customer, Guid>>();
        customerRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { customer }.AsQueryable()));
        var invoiceRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        invoiceRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { si }.AsQueryable()));
        var paymentRepo = Substitute.For<IRepository<PaymentEntry, Guid>>();
        paymentRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<PaymentEntry>().AsQueryable()));
        var journalRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        journalRepo.WithDetailsAsync(Arg.Any<Expression<Func<JournalEntry, object>>[]>())
            .Returns(Task.FromResult(Array.Empty<JournalEntry>().AsQueryable()));
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.FindAsync(companyId).Returns(Task.FromResult<Company?>(null));

        var groupRepo = Substitute.For<IRepository<CustomerGroup, Guid>>();
        groupRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentGroup, childGroup }.AsQueryable()));
        var territoryRepo = Substitute.For<IRepository<Territory, Guid>>();
        territoryRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentTerritory, childTerritory }.AsQueryable()));

        var lazyProvider = Substitute.For<IAbpLazyServiceProvider>();
        lazyProvider.LazyGetService<IRepository<CustomerGroup, Guid>>().Returns(groupRepo);
        lazyProvider.LazyGetService<IRepository<Territory, Guid>>().Returns(territoryRepo);

        var svc = new CustomerLedgerSummaryAppService(customerRepo, invoiceRepo, paymentRepo, journalRepo, companyRepo)
        {
            LazyServiceProvider = lazyProvider,
        };

        var report = await svc.GetReportAsync(new CustomerLedgerSummaryRequestDto
        {
            CompanyId = companyId,
            CustomerGroupId = parentGroupId,
            TerritoryId = parentTerritoryId,
            FromDate = new DateTime(2026, 9, 1),
            ToDate = new DateTime(2026, 9, 30),
        });

        report.Rows.ShouldHaveSingleItem();
        report.Rows[0].CustomerId.ShouldBe(customerId);
        report.Rows[0].CustomerGroupName.ShouldBe("Retail");
        report.Rows[0].TerritoryName.ShouldBe("Selangor");
        report.Rows[0].InvoicedAmount.ShouldBe(1000m);
    }

    [Fact]
    public async Task CustomersWithoutAnySalesTransactions_ExpandsParentCustomerGroupAndParentTerritory()
    {
        var companyId = Guid.NewGuid();
        var parentGroupId = Guid.NewGuid();
        var childGroupId = Guid.NewGuid();
        var parentTerritoryId = Guid.NewGuid();
        var childTerritoryId = Guid.NewGuid();
        var customerId = Guid.NewGuid();

        var parentGroup = new CustomerGroup(parentGroupId, "All Customers", isGroup: true);
        var childGroup = new CustomerGroup(childGroupId, "Wholesale", parentId: parentGroupId, isGroup: false);
        var parentTerritory = new Territory(parentTerritoryId, "APAC", isGroup: true);
        var childTerritory = new Territory(childTerritoryId, "Penang", parentId: parentTerritoryId, isGroup: false);

        var customer = new Customer(customerId, companyId, "Dormant Buyer")
        {
            CustomerCode = "CUST-DORMANT",
            CustomerGroupId = childGroupId,
            TerritoryId = childTerritoryId,
        };

        var customerRepo = Substitute.For<IRepository<Customer, Guid>>();
        customerRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { customer }.AsQueryable()));
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<SalesInvoice>().AsQueryable()));
        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        soRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<SalesOrder>().AsQueryable()));
        var dnRepo = Substitute.For<IRepository<DeliveryNote, Guid>>();
        dnRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<DeliveryNote>().AsQueryable()));
        var territoryRepo = Substitute.For<IRepository<Territory, Guid>>();
        territoryRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentTerritory, childTerritory }.AsQueryable()));
        var groupRepo = Substitute.For<IRepository<CustomerGroup, Guid>>();
        groupRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentGroup, childGroup }.AsQueryable()));

        var svc = new CustomersWithoutAnySalesTransactionsAppService(
            customerRepo, siRepo, soRepo, dnRepo, territoryRepo, groupRepo);

        var report = await svc.GetReportAsync(new CustomersWithoutAnySalesTransactionsFilterDto
        {
            CompanyId = companyId,
            CustomerGroupId = parentGroupId,
            TerritoryId = parentTerritoryId,
        });

        report.Items.ShouldHaveSingleItem();
        report.Items[0].CustomerId.ShouldBe(customerId);
        report.Items[0].CustomerGroup.ShouldBe("Wholesale");
        report.Items[0].Territory.ShouldBe("Penang");
    }

    [Fact]
    public async Task InactiveCustomers_ExpandsParentCustomerGroupAndParentTerritory()
    {
        var companyId = Guid.NewGuid();
        var parentGroupId = Guid.NewGuid();
        var childGroupId = Guid.NewGuid();
        var parentTerritoryId = Guid.NewGuid();
        var childTerritoryId = Guid.NewGuid();
        var customerId = Guid.NewGuid();

        var parentGroup = new CustomerGroup(parentGroupId, "All Customers", isGroup: true);
        var childGroup = new CustomerGroup(childGroupId, "Enterprise", parentId: parentGroupId, isGroup: false);
        var parentTerritory = new Territory(parentTerritoryId, "East Malaysia", isGroup: true);
        var childTerritory = new Territory(childTerritoryId, "Sabah", parentId: parentTerritoryId, isGroup: false);

        var customer = new Customer(customerId, companyId, "Quiet Corp")
        {
            CustomerCode = "CUST-QUIET",
            CustomerGroupId = childGroupId,
            TerritoryId = childTerritoryId,
        };

        var oldSo = new SalesOrder(Guid.NewGuid(), companyId, customerId, "SO-OLD-1", new DateTime(2026, 1, 1));
        oldSo.AddItem(Guid.NewGuid(), "Pump", 1m, 800m, 0m);
        oldSo.Submit();

        var customerRepo = Substitute.For<IRepository<Customer, Guid>>();
        customerRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { customer }.AsQueryable()));
        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        soRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { oldSo }.AsQueryable()));
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<SalesInvoice>().AsQueryable()));
        var territoryRepo = Substitute.For<IRepository<Territory, Guid>>();
        territoryRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentTerritory, childTerritory }.AsQueryable()));
        var groupRepo = Substitute.For<IRepository<CustomerGroup, Guid>>();
        groupRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentGroup, childGroup }.AsQueryable()));

        var svc = new InactiveCustomersAppService(
            customerRepo, soRepo, siRepo, territoryRepo, groupRepo);

        var report = await svc.GetReportAsync(new InactiveCustomersFilterDto
        {
            CompanyId = companyId,
            DocType = "Sales Order",
            DaysSinceLastOrder = 30,
            CustomerGroupId = parentGroupId,
            TerritoryId = parentTerritoryId,
            AsOfDate = new DateTime(2026, 9, 15),
        });

        report.Items.ShouldHaveSingleItem();
        report.Items[0].CustomerId.ShouldBe(customerId);
        report.Items[0].CustomerGroup.ShouldBe("Enterprise");
        report.Items[0].Territory.ShouldBe("Sabah");
        report.Items[0].NumOfOrder.ShouldBe(1);
    }

    [Fact]
    public async Task PutawayRule_GetAvailableCapacity_ExpandsParentItemGroup()
    {
        var companyId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var parentIgId = Guid.NewGuid();
        var childIgId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var ruleId = Guid.NewGuid();

        var parentIg = new ItemGroup(parentIgId, "Chemicals", isGroup: true);
        var childIg = new ItemGroup(childIgId, "Solvents", isGroup: false, parentId: parentIgId);
        var item = new Item(itemId, companyId, "SLV-1", "Acetone", ItemType.Goods)
        {
            ItemGroupId = childIgId,
        };
        var bin = new Bin(Guid.NewGuid(), itemId, warehouseId);
        bin.UpdateActualQty(35m, 700m);

        var rule = new PutawayRule(ruleId, companyId, warehouseId)
        {
            ItemGroupId = parentIgId,
            StockCapacity = 100m,
        };

        var ruleRepo = Substitute.For<IRepository<PutawayRule, Guid>>();
        ruleRepo.GetAsync(ruleId).Returns(Task.FromResult(rule));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { item }.AsQueryable()));
        var binRepo = Substitute.For<IRepository<Bin, Guid>>();
        binRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { bin }.AsQueryable()));
        var igRepo = Substitute.For<IRepository<ItemGroup, Guid>>();
        igRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentIg, childIg }.AsQueryable()));

        var lazyProvider = Substitute.For<IAbpLazyServiceProvider>();
        lazyProvider.LazyGetRequiredService<IRepository<Item, Guid>>().Returns(itemRepo);
        lazyProvider.LazyGetRequiredService<IRepository<Bin, Guid>>().Returns(binRepo);
        lazyProvider.LazyGetService<IRepository<ItemGroup, Guid>>().Returns(igRepo);

        var svc = new PutawayRuleAppService(ruleRepo)
        {
            LazyServiceProvider = lazyProvider,
        };

        var available = await svc.GetAvailableCapacityAsync(ruleId);

        available.ShouldBe(65m);
    }
}
