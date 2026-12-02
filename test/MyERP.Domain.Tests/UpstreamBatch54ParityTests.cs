using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Permissions;
using MyERP.Purchasing;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.Authorization;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.MultiTenancy;
using Volo.Abp.ObjectMapping;
using Volo.Abp.Security.Claims;
using Volo.Abp.Timing;
using Volo.Abp.Users;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 54:
/// - SalesPartnerTargetVarianceAppService includes submitted SalesOrders (ToDeliverAndBill/ToBill).
/// - SalesPersonAppService.GetTimelineDataAsync counts submitted SalesOrders and posted SalesInvoices.
/// - PurchaseConversionAppService.ConvertPurchaseInvoiceToReceiptAsync subtracts Posted debit notes.
/// - WarehouseAppService.GetListAsync enforces GetListPolicyName when Filter is non-empty.
/// </summary>
public class UpstreamBatch54ParityTests
{
    [Fact]
    public async Task SalesPartnerTargetVariance_SalesOrderDocType_IncludesSubmittedOrders()
    {
        var companyId = Guid.NewGuid();
        var partnerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var customerId = Guid.NewGuid();

        var partner = new SalesPartner(partnerId, "Channel Partner A", PartnerType.Reseller, 5m);
        partner.AddTarget(null, targetQty: 10m, targetAmount: 1000m);

        var item = new Item(itemId, companyId, "ITEM-SP", "Widget", ItemType.Goods);

        var submittedSo = new SalesOrder(Guid.NewGuid(), companyId, customerId, "SO-001", new DateTime(2026, 5, 10))
        {
            SalesPartnerId = partnerId,
        };
        submittedSo.AddItem(itemId, "Widget", 4m, 200m, 0m); // 800m
        submittedSo.Submit(); // Status becomes ToDeliverAndBill

        var draftSo = new SalesOrder(Guid.NewGuid(), companyId, customerId, "SO-002", new DateTime(2026, 5, 11))
        {
            SalesPartnerId = partnerId,
        };
        draftSo.AddItem(itemId, "Widget", 5m, 200m, 0m); // Draft - must be excluded

        var spRepo = Substitute.For<IRepository<SalesPartner, Guid>>();
        spRepo.WithDetailsAsync(Arg.Any<Expression<Func<SalesPartner, object>>[]>())
            .Returns(Task.FromResult(new[] { partner }.AsQueryable()));
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        soRepo.WithDetailsAsync(Arg.Any<Expression<Func<SalesOrder, object>>[]>())
            .Returns(Task.FromResult(new[] { submittedSo, draftSo }.AsQueryable()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { item }.AsQueryable()));
        var itemGroupRepo = Substitute.For<IRepository<ItemGroup, Guid>>();
        itemGroupRepo.GetQueryableAsync().Returns(Task.FromResult(Enumerable.Empty<ItemGroup>().AsQueryable()));
        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.FindAsync(companyId).Returns(new Company(companyId, "Sales Co") { CurrencyCode = "MYR" });

        var svc = new SalesPartnerTargetVarianceAppService(
            spRepo, siRepo, soRepo, itemRepo, itemGroupRepo, fyRepo, companyRepo);

        var report = await svc.GetReportAsync(new GetSalesPartnerTargetVarianceInput
        {
            CompanyId = companyId,
            DocType = "Sales Order",
            TargetOn = "Amount",
            FromDate = new DateTime(2026, 1, 1),
            ToDate = new DateTime(2026, 12, 31),
        });

        report.Rows.ShouldHaveSingleItem();
        report.Rows[0].Target.ShouldBe(1000m);
        report.Rows[0].Achieved.ShouldBe(800m);
    }

    [Fact]
    public async Task SalesPerson_GetTimelineData_CountsSubmittedSalesOrderAndPostedSalesInvoice()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var salesPersonId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        var so = new SalesOrder(Guid.NewGuid(), companyId, customerId, "SO-TL-1", today);
        so.AddItem(itemId, "Item A", 1m, 100m, 0m);
        so.Submit(); // Status becomes ToDeliverAndBill

        var si = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-TL-1", today);
        si.AddItem(itemId, "Item A", 1m, 100m, 0m);
        si.Submit();
        si.Post(); // Status becomes Posted

        var draftSo = new SalesOrder(Guid.NewGuid(), companyId, customerId, "SO-TL-DRAFT", today);
        draftSo.AddItem(itemId, "Item A", 1m, 100m, 0m);

        var teamEntries = new[]
        {
            new SalesTeamEntry(Guid.NewGuid(), salesPersonId, "SalesOrder", so.Id, 100m, 100m, 5m),
            new SalesTeamEntry(Guid.NewGuid(), salesPersonId, "SalesOrder", draftSo.Id, 100m, 100m, 5m),
            new SalesTeamEntry(Guid.NewGuid(), salesPersonId, "SalesInvoice", si.Id, 100m, 100m, 5m),
        };

        var spRepo = Substitute.For<IRepository<SalesPerson, Guid>>();
        var teamRepo = Substitute.For<IRepository<SalesTeamEntry, Guid>>();
        teamRepo.GetQueryableAsync().Returns(Task.FromResult(teamEntries.AsQueryable()));
        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        soRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { so, draftSo }.AsQueryable()));
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { si }.AsQueryable()));

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IRepository<SalesTeamEntry, Guid>>().Returns(teamRepo);
        lazy.LazyGetRequiredService<IRepository<SalesOrder, Guid>>().Returns(soRepo);
        lazy.LazyGetRequiredService<IRepository<SalesInvoice, Guid>>().Returns(siRepo);

        var svc = new SalesPersonAppService(spRepo)
        {
            LazyServiceProvider = lazy,
        };

        var timeline = await svc.GetTimelineDataAsync(salesPersonId);
        var key = today.ToString("yyyy-MM-dd");
        timeline.ShouldContainKey(key);
        timeline[key].ShouldBe(2); // 1 submitted SO + 1 posted SI; draft SO excluded
    }

    [Fact]
    public async Task ConvertPurchaseInvoiceToReceipt_SubtractsPostedDebitNoteQuantity()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var today = new DateTime(2026, 6, 15);

        var pi = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-001", today)
        {
            WarehouseId = warehouseId,
        };
        pi.AddItem(itemId, "Steel Rod", 10m, 50m, 0m);
        pi.Submit();
        pi.Post();

        var debitNote = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-RET-001", today)
        {
            WarehouseId = warehouseId,
            IsReturn = true,
            ReturnAgainstId = pi.Id,
        };
        debitNote.AddItem(itemId, "Steel Rod", -3m, 50m, 0m);
        debitNote.Submit();
        debitNote.Post(); // Posted debit note (previously missed by Status == Submitted check)

        var poRepo = Substitute.For<IRepository<PurchaseOrder, Guid>>();
        var prRepo = Substitute.For<IRepository<PurchaseReceipt, Guid>>();
        PurchaseReceipt? insertedPr = null;
        prRepo.InsertAsync(Arg.Any<PurchaseReceipt>(), Arg.Any<bool>())
            .Returns(call =>
            {
                insertedPr = call.Arg<PurchaseReceipt>();
                return Task.FromResult(insertedPr);
            });

        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.GetAsync(pi.Id).Returns(pi);
        piRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { pi, debitNote }.AsQueryable()));

        var mrRepo = Substitute.For<IRepository<MaterialRequest, Guid>>();
        var rfqRepo = Substitute.For<IRepository<RequestForQuotation, Guid>>();
        var sqRepo = Substitute.For<IRepository<SupplierQuotation, Guid>>();
        var supplierRepo = Substitute.For<IRepository<Supplier, Guid>>();
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        var numberGen = Substitute.For<IDocumentNumberGenerator>();
        numberGen.GenerateAsync("PurchaseReceipt", companyId, Arg.Any<DateTime?>()).Returns("PR-001");

        var logRepo = Substitute.For<IRepository<DocumentActivityLog, Guid>>();
        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var clock = Substitute.For<IClock>();
        clock.Now.Returns(today);
        var currentTenant = Substitute.For<ICurrentTenant>();
        var objectMapper = Substitute.For<IObjectMapper>();
        objectMapper.Map<PurchaseReceipt, PurchaseReceiptDto>(Arg.Any<PurchaseReceipt>())
            .Returns(call => new PurchaseReceiptDto
            {
                Id = call.Arg<PurchaseReceipt>().Id,
                ReceiptNumber = call.Arg<PurchaseReceipt>().ReceiptNumber,
            });

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetRequiredService<IClock>().Returns(clock);
        lazy.LazyGetRequiredService<ICurrentTenant>().Returns(currentTenant);
        lazy.LazyGetRequiredService<IObjectMapper>().Returns(objectMapper);

        var activityLog = new DocumentActivityLogService(logRepo, Substitute.For<ICurrentUser>()) { LazyServiceProvider = lazy };

        var svc = new PurchaseConversionAppService(
            poRepo, prRepo, piRepo, mrRepo, rfqRepo, sqRepo, supplierRepo, itemRepo, numberGen, activityLog)
        {
            LazyServiceProvider = lazy,
        };

        await svc.ConvertPurchaseInvoiceToReceiptAsync(pi.Id);

        insertedPr.ShouldNotBeNull();
        insertedPr!.Items.ShouldHaveSingleItem();
        insertedPr.Items[0].ReceivedQty.ShouldBe(7m); // 10 - 3 from Posted Debit Note
    }

    [Fact]
    public async Task WarehouseAppService_FilteredGetList_ChecksGetListPolicy()
    {
        var repo = Substitute.For<IRepository<Warehouse, Guid>>();
        var authService = Substitute.For<IAbpAuthorizationService>();
        authService.AuthorizeAsync(
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<object?>(),
                MyERPPermissions.Warehouses.Default)
            .Returns(Task.FromResult(AuthorizationResult.Failed()));
        authService.CurrentPrincipal.Returns(new ClaimsPrincipal());

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IAuthorizationService>().Returns(authService);
        lazy.LazyGetRequiredService<IAbpAuthorizationService>().Returns(authService);

        var svc = new WarehouseAppService(repo)
        {
            LazyServiceProvider = lazy,
        };

        await Should.ThrowAsync<AbpAuthorizationException>(() =>
            svc.GetListAsync(new GetWarehouseListDto { Filter = "Main", MaxResultCount = 10 }));
    }
}
