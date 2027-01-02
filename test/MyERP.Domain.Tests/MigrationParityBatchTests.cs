using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.EInvoice.Services;
using MyERP.HumanResources.Entities;
using MyERP.Inventory;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing;
using MyERP.Manufacturing.DomainServices;
using MyERP.Manufacturing.Entities;
using MyERP.Purchasing;
using MyERP.Purchasing.DomainServices;
using MyERP.Purchasing.DTOs;
using MyERP.Purchasing.Entities;
using NSubstitute;
using Volo.Abp.SettingManagement;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Authorization;
using Volo.Abp.Caching;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.ObjectMapping;
using Volo.Abp.Settings;
using Volo.Abp.Users;
using Xunit;

namespace MyERP;

public class MigrationParityBatchTests
{
    [Theory]
    [InlineData(null, "C62")]
    [InlineData("", "C62")]
    [InlineData("Unit", "C62")]
    [InlineData("Units", "C62")]
    [InlineData("Pcs", "H87")]
    [InlineData("Piece", "H87")]
    [InlineData("Nos", "H87")]
    [InlineData("Kg", "KGM")]
    [InlineData("Litre", "LTR")]
    [InlineData("Meter", "MTR")]
    [InlineData("Box", "XBX")]
    [InlineData("Hour", "HUR")]
    [InlineData("C62", "C62")]
    [InlineData("H87", "H87")]
    [InlineData("KGM", "KGM")]
    [InlineData("Custom Bottle", "C62")]
    public void InvoiceDocumentBuilder_NormalizeUnitCode_MapsProseUomsToUnEceCodes(string? input, string expected)
    {
        InvoiceDocumentBuilder.NormalizeUnitCode(input).ShouldBe(expected);
    }

    [Fact]
    public void InvoiceDocumentBuilder_Build_EmitsValidUnEceUnitCodeForDefaultUnit()
    {
        var builder = new InvoiceDocumentBuilder();
        var data = new EInvoiceDocumentData
        {
            InvoiceNumber = "INV-UOM-001",
            IssueDate = new DateTime(2026, 6, 1, 10, 0, 0, DateTimeKind.Utc),
            DocumentTypeCode = "01",
            CurrencyCode = "MYR",
            NetTotal = 150m,
            TaxAmount = 0m,
            GrandTotal = 150m,
            Supplier = new EInvoicePartyData
            {
                Name = "Acme Sdn Bhd",
                Tin = "C1234567890",
                IdType = "BRN",
                IdValue = "202001001234",
                Address = "1 Jalan Ampang",
                City = "Kuala Lumpur",
                PostalCode = "50450",
                State = "14",
                CountryCode = "MYS",
                Phone = "+60123456789",
                Email = "billing@acme.my",
                MsicCode = "46510",
                MsicDescription = "Wholesale trade",
            },
            Buyer = new EInvoicePartyData
            {
                Name = "Buyer Sdn Bhd",
                Tin = "C0987654321",
                IdType = "BRN",
                IdValue = "202101009999",
                Address = "2 Jalan Bukit Bintang",
                City = "Kuala Lumpur",
                PostalCode = "55100",
                State = "14",
                CountryCode = "MYS",
                Phone = "+60198765432",
                Email = "ap@buyer.my",
            },
            Lines =
            [
                new EInvoiceLineData
                {
                    Description = "Widget",
                    Uom = "Unit",
                    Quantity = 2m,
                    UnitPrice = 50m,
                    TaxAmount = 0m,
                    TaxCategoryCode = "06",
                    TaxRate = 0m,
                    ClassificationCode = "022",
                },
                new EInvoiceLineData
                {
                    Description = "Bolt",
                    Uom = "Pcs",
                    Quantity = 5m,
                    UnitPrice = 10m,
                    TaxAmount = 0m,
                    TaxCategoryCode = "06",
                    TaxRate = 0m,
                    ClassificationCode = "022",
                },
            ],
        };

        var xml = XDocument.Parse(builder.Build(data));
        XNamespace cac = "urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2";
        XNamespace cbc = "urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2";
        var lines = xml.Root!.Elements(cac + "InvoiceLine").ToList();
        lines[0].Element(cbc + "InvoicedQuantity")!.Attribute("unitCode")!.Value.ShouldBe("C62");
        lines[1].Element(cbc + "InvoicedQuantity")!.Attribute("unitCode")!.Value.ShouldBe("H87");
    }

    [Fact]
    public void MaterialRequest_Cancel_BlocksStoppedClosedRequest()
    {
        var mr = new MaterialRequest(Guid.NewGuid(), Guid.NewGuid(), "MR-0001", MaterialRequestType.Purchase, DateTime.Today);
        mr.AddItem(Guid.NewGuid(), "Steel", 10m, "Kg", Guid.NewGuid());
        mr.Submit();
        mr.Stop();

        var ex = Should.Throw<BusinessException>(() => mr.Cancel());
        ex.Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);
    }

    [Fact]
    public async Task MaterialRequestManager_UpdateFulfillment_UpdatesIndentedQtyInStockUomAndClampsOverFulfillment()
    {
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var mr = new MaterialRequest(Guid.NewGuid(), companyId, "MR-0002", MaterialRequestType.Purchase, DateTime.Today);
        mr.AddItem(itemId, "Paper Box", 10m, "Box", warehouseId);
        mr.Items[0].ConversionFactor = 12m;
        mr.Submit();

        var mrRepo = Substitute.For<IRepository<MaterialRequest, Guid>>();
        mrRepo.GetQueryableAsync().Returns(new[] { mr }.AsQueryable());
        mrRepo.WithDetailsAsync(Arg.Any<Expression<Func<MaterialRequest, object>>[]>())
            .Returns(new[] { mr }.AsQueryable());
        mrRepo.UpdateAsync(Arg.Any<MaterialRequest>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.ArgAt<MaterialRequest>(0)));

        var binRepo = Substitute.For<IRepository<Bin, Guid>>();
        var bin = new Bin(Guid.NewGuid(), itemId, warehouseId) { IndentedQty = 120m };
        binRepo.GetQueryableAsync().Returns(new[] { bin }.AsQueryable());
        binRepo.UpdateAsync(Arg.Any<Bin>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.ArgAt<Bin>(0)));
        var binService = new BinService(binRepo);

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<BinService>().Returns(binService);
        lazy.LazyGetRequiredService<BinService>().Returns(binService);

        var manager = new MaterialRequestManager(mrRepo) { LazyServiceProvider = lazy };

        // Fulfill 4 boxes -> 48 stock units reduced (120 -> 72)
        await manager.UpdateFulfillmentForItemsAsync([(mr.Items[0].Id, 4m)]);
        bin.IndentedQty.ShouldBe(72m);

        // Over-fulfill by 8 boxes (total ordered 12 > 10) -> only remaining 6 boxes (72 stock units) reduced (72 -> 0, not negative)
        await manager.UpdateFulfillmentForItemsAsync([(mr.Items[0].Id, 8m)]);
        bin.IndentedQty.ShouldBe(0m);
    }

    [Fact]
    public async Task MaterialRequestAppService_StopAsync_SubtractsOnlyPendingStockQty()
    {
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var mr = new MaterialRequest(Guid.NewGuid(), companyId, "MR-0003", MaterialRequestType.Purchase, DateTime.Today);
        mr.AddItem(itemId, "Paper Box", 10m, "Box", warehouseId);
        mr.Items[0].ConversionFactor = 12m;
        mr.Items[0].OrderedQuantity = 4m;
        mr.Submit();

        var mrRepo = Substitute.For<IRepository<MaterialRequest, Guid>>();
        mrRepo.GetAsync(mr.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(mr);
        mrRepo.UpdateAsync(Arg.Any<MaterialRequest>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.ArgAt<MaterialRequest>(0)));

        var item = new Item(itemId, companyId, "ITEM-1", "Paper Box", ItemType.Goods) { MaintainStock = true };
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(new[] { item }.AsQueryable());

        var bin = new Bin(Guid.NewGuid(), itemId, warehouseId) { IndentedQty = 72m };
        var binRepo = Substitute.For<IRepository<Bin, Guid>>();
        binRepo.GetQueryableAsync().Returns(new[] { bin }.AsQueryable());
        binRepo.UpdateAsync(Arg.Any<Bin>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.ArgAt<Bin>(0)));
        var binService = new BinService(binRepo);

        var activityRepo = Substitute.For<IRepository<DocumentActivityLog, Guid>>();
        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var currentUser = Substitute.For<ICurrentUser>();
        var mapper = Substitute.For<IObjectMapper>();
        mapper.Map<MaterialRequest, MaterialRequestDto>(Arg.Any<MaterialRequest>())
            .Returns(new MaterialRequestDto { Id = mr.Id, Status = DocumentStatus.Closed });

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<BinService>().Returns(binService);
        lazy.LazyGetRequiredService<IRepository<DocumentActivityLog, Guid>>().Returns(activityRepo);
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<Func<IServiceProvider, object>>()).Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentUser>().Returns(currentUser);
        lazy.LazyGetService<ICurrentUser>(Arg.Any<Func<IServiceProvider, object>>()).Returns(currentUser);
        lazy.LazyGetRequiredService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetService<IObjectMapper>(Arg.Any<Func<IServiceProvider, object>>()).Returns(mapper);

        var service = new MaterialRequestAppService(
            mrRepo,
            itemRepo,
            Substitute.For<IRepository<FiscalYear, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>(),
            null!,
            null!)
        {
            LazyServiceProvider = lazy,
        };

        await service.StopAsync(mr.Id);

        // Pending = (10 - 4) * 12 = 72; 72 - 72 = 0
        bin.IndentedQty.ShouldBe(0m);
    }

    [Fact]
    public async Task MaterialRequestAppService_CancelAsync_BlocksWhenActiveStockEntryReferencesItem()
    {
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var whId = Guid.NewGuid();
        var mr = new MaterialRequest(Guid.NewGuid(), companyId, "MR-0004", MaterialRequestType.MaterialTransfer, DateTime.Today);
        mr.AddItem(itemId, "Cable", 5m, "Unit", whId);
        mr.Submit();

        var se = new StockEntry(Guid.NewGuid(), companyId, StockEntryType.MaterialTransfer, DateTime.Today);
        var seItem = se.AddItem(itemId, 5m, sourceWarehouseId: whId, targetWarehouseId: Guid.NewGuid(), valuationRate: 10m);
        seItem.MaterialRequestItemId = mr.Items[0].Id;
        se.Submit();

        var mrRepo = Substitute.For<IRepository<MaterialRequest, Guid>>();
        mrRepo.GetAsync(mr.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(mr);

        var seRepo = Substitute.For<IRepository<StockEntry, Guid>>();
        seRepo.WithDetailsAsync(Arg.Any<Expression<Func<StockEntry, object>>[]>()).Returns(new[] { se }.AsQueryable());
        seRepo.GetQueryableAsync().Returns(new[] { se }.AsQueryable());

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IRepository<StockEntry, Guid>>().Returns(seRepo);

        var service = new MaterialRequestAppService(
            mrRepo,
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<FiscalYear, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>(),
            null!,
            null!)
        {
            LazyServiceProvider = lazy,
        };

        var ex = await Should.ThrowAsync<BusinessException>(() => service.CancelAsync(mr.Id));
        ex.Code.ShouldBe("MyERP:01010");
        (ex.Data["dependent"]?.ToString() ?? string.Empty).ShouldBe("Stock Entry");
    }

    [Fact]
    public async Task JobCardManager_ValidateWorkOrderNotClosedAsync_BlocksClosedWorkOrder()
    {
        var wo = new WorkOrder(Guid.NewGuid(), Guid.NewGuid(), "WO-CLOSED", Guid.NewGuid(), Guid.NewGuid(), 10m);
        wo.Submit();
        wo.Close();

        var woRepo = Substitute.For<IRepository<WorkOrder, Guid>>();
        woRepo.FindAsync(wo.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(wo);

        var jc = new JobCard(Guid.NewGuid(), wo.CompanyId, wo.Id, Guid.NewGuid(), 10m, 1);
        var manager = new JobCardManager(
            Substitute.For<IRepository<JobCard, Guid>>(),
            Substitute.For<IRepository<Workstation, Guid>>());

        var ex = await Should.ThrowAsync<BusinessException>(() => manager.ValidateWorkOrderNotClosedAsync(jc, woRepo));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Closed");
    }

    [Fact]
    public async Task ManufacturingAppService_CancelWorkOrderAsync_BlocksActiveOrCompletedJobCards()
    {
        var companyId = Guid.NewGuid();
        var wo = new WorkOrder(Guid.NewGuid(), companyId, "WO-JC-01", Guid.NewGuid(), Guid.NewGuid(), 5m);
        wo.Submit();

        var jc = new JobCard(Guid.NewGuid(), companyId, wo.Id, Guid.NewGuid(), 5m, 1);
        jc.Start();

        var woRepo = Substitute.For<IRepository<WorkOrder, Guid>>();
        woRepo.GetAsync(wo.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(wo);

        var seRepo = Substitute.For<IRepository<StockEntry, Guid>>();
        seRepo.GetQueryableAsync().Returns(Array.Empty<StockEntry>().AsQueryable());

        var jcRepo = Substitute.For<IRepository<JobCard, Guid>>();
        jcRepo.GetQueryableAsync().Returns(new[] { jc }.AsQueryable());

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IRepository<StockEntry, Guid>>().Returns(seRepo);
        lazy.LazyGetService<IRepository<JobCard, Guid>>().Returns(jcRepo);

        var service = new ManufacturingAppService(
            Substitute.For<IRepository<BillOfMaterials, Guid>>(),
            woRepo,
            Substitute.For<IRepository<MaterialRequest, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>(),
            null!,
            null!)
        {
            LazyServiceProvider = lazy,
        };

        var ex = await Should.ThrowAsync<BusinessException>(() => service.CancelWorkOrderAsync(wo.Id));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.CannotCancelWithSubmittedDependents);
        (ex.Data["dependent"]?.ToString() ?? string.Empty).ShouldBe("JobCard");
    }

    [Fact]
    public async Task StockEntryAppService_CancelAsync_BlocksSubmittedLcvAndClosedSco()
    {
        var companyId = Guid.NewGuid();
        var scoId = Guid.NewGuid();
        var se = new StockEntry(Guid.NewGuid(), companyId, StockEntryType.SendToSubcontractor, DateTime.Today)
        {
            SubcontractingOrderId = scoId,
        };
        se.AddItem(Guid.NewGuid(), 2m, sourceWarehouseId: Guid.NewGuid(), targetWarehouseId: Guid.NewGuid(), valuationRate: 10m);
        se.Submit();
        se.Post();

        var lcv = new LandedCostVoucher(Guid.NewGuid(), companyId, DateTime.Today);
        lcv.AddItem(se.Id, "StockEntry", Guid.NewGuid(), 2m, 20m);
        lcv.AddCharge("Freight", Guid.NewGuid(), 5m);
        lcv.Submit();

        var seRepo = Substitute.For<IRepository<StockEntry, Guid>>();
        seRepo.GetAsync(se.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(se);

        var periodRepo = Substitute.For<IRepository<AccountingPeriod, Guid>>();
        periodRepo.GetQueryableAsync().Returns(Array.Empty<AccountingPeriod>().AsQueryable());
        var fy = new FiscalYear(Guid.NewGuid(), companyId, "FY2026", DateTime.Today.AddMonths(-6), DateTime.Today.AddMonths(6));
        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.GetQueryableAsync().Returns(new[] { fy }.AsQueryable());
        var company = new Company(companyId, "Test Co");
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.FindAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);
        companyRepo.GetAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);

        var settingsCache = CreateCompanySettingsCache(companyRepo);
        var postingOrchestrator = new DocumentPostingOrchestrator(
            null!, null!, null!, null!, settingsCache, null!, null!,
            periodRepo, fyRepo, companyRepo, null!, null!, null!);

        var repostRepo = Substitute.For<IRepository<RepostItemValuation, Guid>>();
        repostRepo.GetQueryableAsync().Returns(Array.Empty<RepostItemValuation>().AsQueryable());
        var sleRepo = Substitute.For<IRepository<StockLedgerEntry, Guid>>();
        sleRepo.GetQueryableAsync().Returns(Array.Empty<StockLedgerEntry>().AsQueryable());
        var repostGuard = new StockRepostGuardService(repostRepo, sleRepo);

        var lcvRepo = Substitute.For<IRepository<LandedCostVoucher, Guid>>();
        lcvRepo.WithDetailsAsync(Arg.Any<Expression<Func<LandedCostVoucher, object>>[]>()).Returns(new[] { lcv }.AsQueryable());
        lcvRepo.GetQueryableAsync().Returns(new[] { lcv }.AsQueryable());

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<DocumentPostingOrchestrator>().Returns(postingOrchestrator);
        lazy.LazyGetRequiredService<StockRepostGuardService>().Returns(repostGuard);
        lazy.LazyGetService<IRepository<LandedCostVoucher, Guid>>().Returns(lcvRepo);

        var service = new StockEntryAppService(
            seRepo,
            Substitute.For<IRepository<DocumentActivityLog, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>(),
            null!,
            Substitute.For<ISettingProvider>())
        {
            LazyServiceProvider = lazy,
        };

        var lcvEx = await Should.ThrowAsync<BusinessException>(() => service.CancelAsync(se.Id));
        lcvEx.Code.ShouldBe(MyERPDomainErrorCodes.CannotCancelWithSubmittedDependents);
        (lcvEx.Data["dependent"]?.ToString() ?? string.Empty).ShouldBe("Landed Cost Voucher");

        // Clear LCV and verify Closed SubcontractingOrder blocks cancel
        lcvRepo.WithDetailsAsync(Arg.Any<Expression<Func<LandedCostVoucher, object>>[]>()).Returns(Array.Empty<LandedCostVoucher>().AsQueryable());
        lcvRepo.GetQueryableAsync().Returns(Array.Empty<LandedCostVoucher>().AsQueryable());

        var sco = new SubcontractingOrder(scoId, companyId, "SCO-0001", DateTime.Today, Guid.NewGuid());
        sco.AddItem(new SubcontractingOrderItem(Guid.NewGuid(), scoId, Guid.NewGuid(), "Finished Part", 1m, 10m));
        sco.Submit();
        sco.Close();

        var scoRepo = Substitute.For<IRepository<SubcontractingOrder, Guid>>();
        scoRepo.FindAsync(scoId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(sco);
        lazy.LazyGetService<IRepository<SubcontractingOrder, Guid>>().Returns(scoRepo);

        var scoEx = await Should.ThrowAsync<BusinessException>(() => service.CancelAsync(se.Id));
        scoEx.Code.ShouldBe(MyERPDomainErrorCodes.LinkedSubcontractingOrderClosed);
    }

    [Fact]
    public async Task WarehouseAppService_GetListAsync_FiltersByCompanyId()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var whA = new Warehouse(Guid.NewGuid(), companyA, "Main Store A") { IsActive = true };
        var whB = new Warehouse(Guid.NewGuid(), companyB, "Main Store B") { IsActive = true };

        var repo = Substitute.For<IRepository<Warehouse, Guid>>();
        repo.GetQueryableAsync().Returns(new[] { whA, whB }.AsQueryable());

        var auth = Substitute.For<IAbpAuthorizationService>();
        auth.AuthorizeAsync(Arg.Any<System.Security.Claims.ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(Microsoft.AspNetCore.Authorization.AuthorizationResult.Success());
        var mapper = Substitute.For<IObjectMapper>();
        mapper.Map<Warehouse, WarehouseDto>(Arg.Any<Warehouse>())
            .Returns(ci => new WarehouseDto { Id = ci.ArgAt<Warehouse>(0).Id, CompanyId = ci.ArgAt<Warehouse>(0).CompanyId, Name = ci.ArgAt<Warehouse>(0).Name });

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<Microsoft.AspNetCore.Authorization.IAuthorizationService>().Returns(auth);
        lazy.LazyGetRequiredService<IAbpAuthorizationService>().Returns(auth);
        lazy.LazyGetService<Microsoft.AspNetCore.Authorization.IAuthorizationService>(Arg.Any<Func<IServiceProvider, object>>()).Returns(auth);
        lazy.LazyGetService<IAbpAuthorizationService>(Arg.Any<Func<IServiceProvider, object>>()).Returns(auth);
        lazy.LazyGetRequiredService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetService<IObjectMapper>(Arg.Any<Func<IServiceProvider, object>>()).Returns(mapper);

        var service = new WarehouseAppService(repo) { LazyServiceProvider = lazy };

        var filtered = await service.GetListAsync(new GetWarehouseListDto { CompanyId = companyA, Filter = "Main" });
        filtered.TotalCount.ShouldBe(1);
        filtered.Items.Single().CompanyId.ShouldBe(companyA);
    }

    [Fact]
    public async Task DocumentConnectionsAppService_ReturnsConnectionsForRfqAndSalarySlip()
    {
        var companyId = Guid.NewGuid();
        var lazy = Substitute.For<IAbpLazyServiceProvider>();

        // 1. RequestForQuotation -> MaterialRequest + SupplierQuotation
        var mr = new MaterialRequest(Guid.NewGuid(), companyId, "MR-100", MaterialRequestType.Purchase, DateTime.Today);
        mr.AddItem(Guid.NewGuid(), "Steel", 5m, "Kg");
        var rfq = new RequestForQuotation(Guid.NewGuid(), companyId, "RFQ-100", DateTime.Today);
        rfq.AddItem(Guid.NewGuid(), "Steel", 5m, "Kg", materialRequestItemId: mr.Items[0].Id);
        var sq = new SupplierQuotation(Guid.NewGuid(), companyId, Guid.NewGuid(), DateTime.Today)
        {
            QuotationNumber = "SQ-100",
            RequestForQuotationId = rfq.Id,
        };

        var rfqRepo = Substitute.For<IRepository<RequestForQuotation, Guid>>();
        rfqRepo.WithDetailsAsync(Arg.Any<Expression<Func<RequestForQuotation, object>>[]>()).Returns(new[] { rfq }.AsQueryable());
        var mrRepo = Substitute.For<IRepository<MaterialRequest, Guid>>();
        mrRepo.WithDetailsAsync(Arg.Any<Expression<Func<MaterialRequest, object>>[]>()).Returns(new[] { mr }.AsQueryable());
        var sqRepo = Substitute.For<IRepository<SupplierQuotation, Guid>>();
        sqRepo.GetQueryableAsync().Returns(new[] { sq }.AsQueryable());

        lazy.LazyGetRequiredService<IRepository<RequestForQuotation, Guid>>().Returns(rfqRepo);
        lazy.LazyGetRequiredService<IRepository<MaterialRequest, Guid>>().Returns(mrRepo);
        lazy.LazyGetRequiredService<IRepository<SupplierQuotation, Guid>>().Returns(sqRepo);

        var service = new DocumentConnectionsAppService { LazyServiceProvider = lazy };

        var rfqConn = await service.GetConnectionsAsync("RequestForQuotation", rfq.Id);
        rfqConn.Groups.SelectMany(g => g.Items).Select(i => i.DocumentType)
            .ShouldContain("Material Request");
        rfqConn.Groups.SelectMany(g => g.Items).Select(i => i.DocumentType)
            .ShouldContain("Supplier Quotation");

        // 2. SalarySlip -> Employee + PayrollEntry
        var emp = new Employee(Guid.NewGuid(), companyId, "EMP-1", "Aina");
        var payroll = new PayrollEntry(Guid.NewGuid(), companyId, "PR-2026-06", 2026, 6, DateTime.Today);
        var slip = new SalarySlip(Guid.NewGuid(), companyId, emp.Id, DateTime.Today.AddDays(-30), DateTime.Today, DateTime.Today)
        {
            PayrollEntryId = payroll.Id,
        };
        var slipRepo = Substitute.For<IRepository<SalarySlip, Guid>>();
        slipRepo.FindAsync(slip.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(slip);
        var empRepo = Substitute.For<IRepository<Employee, Guid>>();
        empRepo.FindAsync(emp.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(emp);
        var payrollRepo = Substitute.For<IRepository<PayrollEntry, Guid>>();
        payrollRepo.FindAsync(payroll.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(payroll);
        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.GetQueryableAsync().Returns(Array.Empty<JournalEntry>().AsQueryable());

        lazy.LazyGetRequiredService<IRepository<SalarySlip, Guid>>().Returns(slipRepo);
        lazy.LazyGetRequiredService<IRepository<Employee, Guid>>().Returns(empRepo);
        lazy.LazyGetRequiredService<IRepository<PayrollEntry, Guid>>().Returns(payrollRepo);
        lazy.LazyGetRequiredService<IRepository<JournalEntry, Guid>>().Returns(jeRepo);

        var slipConn = await service.GetConnectionsAsync("SalarySlip", slip.Id);
        slipConn.Groups.SelectMany(g => g.Items).Select(i => i.DocumentType)
            .ShouldContain("Employee");
        slipConn.Groups.SelectMany(g => g.Items).Select(i => i.DocumentType)
            .ShouldContain("Payroll Entry");
    }

    [Fact]
    public async Task SalesInvoiceAppService_CancelAsync_BlocksFrozenAccountingAndFrozenStockPeriods()
    {
        var companyId = Guid.NewGuid();
        var issueDate = new DateTime(2026, 3, 15);
        var invoice = new MyERP.Sales.Entities.SalesInvoice(
            Guid.NewGuid(), companyId, Guid.NewGuid(), "SI-FROZEN-1", issueDate)
        {
            UpdateStock = true,
        };
        invoice.AddItem(Guid.NewGuid(), "Widget", 1m, 100m, 0m);
        invoice.Submit();
        invoice.Post();

        var siRepo = Substitute.For<IRepository<MyERP.Sales.Entities.SalesInvoice, Guid>>();
        siRepo.GetAsync(invoice.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(invoice);

        var company = new Company(companyId, "Frozen Co")
        {
            AccountsFrozenTillDate = new DateTime(2026, 3, 31),
        };
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.FindAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);
        companyRepo.GetAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);

        var periodRepo = Substitute.For<IRepository<AccountingPeriod, Guid>>();
        periodRepo.GetQueryableAsync().Returns(Array.Empty<AccountingPeriod>().AsQueryable());
        var fy = new FiscalYear(Guid.NewGuid(), companyId, "FY2026", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31));
        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.GetQueryableAsync().Returns(new[] { fy }.AsQueryable());

        var settingsCache = CreateCompanySettingsCache(companyRepo);
        var orchestrator = new DocumentPostingOrchestrator(
            null!, null!, null!, null!, settingsCache, null!, null!,
            periodRepo, fyRepo, companyRepo, null!, null!, null!);

        var customer = new MyERP.Sales.Entities.Customer(invoice.CustomerId, companyId, "Frozen Customer");
        var customerRepo = Substitute.For<IRepository<MyERP.Sales.Entities.Customer, Guid>>();
        customerRepo.GetAsync(invoice.CustomerId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(customer);

        var deferredSvc = new DeferredAccountingService(
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            siRepo,
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            fyRepo,
            companyRepo);
        var assetSvc = new MyERP.Sales.DomainServices.SalesInvoiceAssetService(
            Substitute.For<IRepository<MyERP.Assets.Entities.Asset, Guid>>(),
            Substitute.For<IRepository<MyERP.Assets.Entities.AssetActivity, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            customerRepo,
            siRepo,
            null!,
            orchestrator);
        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<DeferredAccountingService>().Returns(deferredSvc);
        lazy.LazyGetRequiredService<MyERP.Sales.DomainServices.SalesInvoiceAssetService>().Returns(assetSvc);

        var service = new MyERP.Sales.SalesInvoiceAppService(
            siRepo,
            customerRepo,
            Substitute.For<IRepository<MyERP.Sales.Entities.SalesOrder, Guid>>(),
            companyRepo,
            Substitute.For<IRepository<MyERP.Tax.Entities.TransactionTaxRow, Guid>>(),
            Substitute.For<IRepository<PaymentTermsTemplate, Guid>>(),
            Substitute.For<IRepository<PaymentScheduleEntry, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>(),
            orchestrator,
            null!, null!, null!, null!, null!, null!, null!, null!, null!)
        {
            LazyServiceProvider = lazy,
        };

        // 1. Frozen accounting date blocks cancel
        var acctEx = await Should.ThrowAsync<BusinessException>(() => service.CancelAsync(invoice.Id));
        acctEx.Code.ShouldBe(MyERPDomainErrorCodes.AccountingPeriodClosed);

        // 2. Unfreeze accounting, freeze stock -> blocks UpdateStock cancel
        company.AccountsFrozenTillDate = null;
        company.StockFrozenUpto = new DateTime(2026, 3, 31);
        var stockEx = await Should.ThrowAsync<BusinessException>(() => service.CancelAsync(invoice.Id));
        stockEx.Code.ShouldBe(MyERPDomainErrorCodes.StockFrozenPeriod);
    }

    [Fact]
    public async Task JournalEntryAppService_PostAndCancel_SyncsPleAndInvoiceOutstanding()
    {
        var companyId = Guid.NewGuid();
        var fyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var arAccountId = Guid.NewGuid();
        var bankAccountId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 6, 15);

        var si = new MyERP.Sales.Entities.SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-JE-001", postingDate);
        si.AddItem(Guid.NewGuid(), "Service", 1m, 500m, 0m);
        si.Submit();
        si.Post();

        var je = new JournalEntry(Guid.NewGuid(), companyId, fyId, postingDate)
        {
            EntryNumber = "JE-0001",
            ReferenceType = "SalesInvoice",
            ReferenceId = si.Id,
        };
        je.AddLine(bankAccountId, 200m, isDebit: true, "Bank receipt");
        je.AddLine(arAccountId, 200m, isDebit: false, "AR settlement");
        je.Lines[1].PartyType = "Customer";
        je.Lines[1].PartyId = customerId;

        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.GetAsync(je.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(je);
        jeRepo.UpdateAsync(Arg.Any<JournalEntry>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.ArgAt<JournalEntry>(0)));

        var company = new Company(companyId, "JE Co");
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);
        companyRepo.FindAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);

        var fy = new FiscalYear(fyId, companyId, "FY2026", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31));
        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.GetQueryableAsync().Returns(new[] { fy }.AsQueryable());

        var periodRepo = Substitute.For<IRepository<AccountingPeriod, Guid>>();
        periodRepo.GetQueryableAsync().Returns(Array.Empty<AccountingPeriod>().AsQueryable());

        var arAccount = new Account(arAccountId, companyId, "1200", "Accounts Receivable", MyERP.Accounting.AccountType.Asset)
        {
            AccountSubType = MyERP.Accounting.AccountSubType.AccountsReceivable,
        };
        var bankAccount = new Account(bankAccountId, companyId, "1100", "Bank", MyERP.Accounting.AccountType.Asset);
        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.GetQueryableAsync().Returns(new[] { arAccount, bankAccount }.AsQueryable());

        var pleEntries = new List<PaymentLedgerEntry>();
        var pleRepo = Substitute.For<IRepository<PaymentLedgerEntry, Guid>>();
        pleRepo.GetQueryableAsync().Returns(_ => pleEntries.AsQueryable());
        pleRepo.InsertAsync(Arg.Any<PaymentLedgerEntry>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var p = ci.ArgAt<PaymentLedgerEntry>(0);
                pleEntries.Add(p);
                return Task.FromResult(p);
            });
        pleRepo.GetListAsync(Arg.Any<Expression<Func<PaymentLedgerEntry, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var pred = ci.ArgAt<Expression<Func<PaymentLedgerEntry, bool>>>(0).Compile();
                return Task.FromResult(pleEntries.Where(pred).ToList());
            });
        var pleService = new PaymentLedgerService(pleRepo, accountRepo);

        var siRepo = Substitute.For<IRepository<MyERP.Sales.Entities.SalesInvoice, Guid>>();
        siRepo.FindAsync(si.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(si);
        siRepo.UpdateAsync(Arg.Any<MyERP.Sales.Entities.SalesInvoice>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.ArgAt<MyERP.Sales.Entities.SalesInvoice>(0)));

        var budgetRepo = Substitute.For<IRepository<Budget, Guid>>();
        budgetRepo.GetQueryableAsync().Returns(Array.Empty<Budget>().AsQueryable());
        var budgetService = new BudgetValidationService(budgetRepo, jeRepo, fyRepo);
        var settingsCache = CreateCompanySettingsCache(companyRepo);
        var orchestrator = new DocumentPostingOrchestrator(
            null!, pleService, budgetService, null!, settingsCache, jeRepo, pleRepo,
            periodRepo, fyRepo, companyRepo, null!, null!, null!);

        var activityRepo = Substitute.For<IRepository<DocumentActivityLog, Guid>>();
        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var currentUser = Substitute.For<ICurrentUser>();
        var mapper = Substitute.For<IObjectMapper>();
        mapper.Map<JournalEntry, MyERP.Accounting.JournalEntryDto>(Arg.Any<JournalEntry>())
            .Returns(new MyERP.Accounting.JournalEntryDto { Id = je.Id });

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IRepository<Account, Guid>>().Returns(accountRepo);
        lazy.LazyGetRequiredService<IRepository<Account, Guid>>().Returns(accountRepo);
        lazy.LazyGetService<PaymentLedgerService>().Returns(pleService);
        lazy.LazyGetService<DocumentPostingOrchestrator>().Returns(orchestrator);
        lazy.LazyGetRequiredService<DocumentPostingOrchestrator>().Returns(orchestrator);
        lazy.LazyGetRequiredService<PartyValidationService>().Returns(new PartyValidationService());
        lazy.LazyGetService<IRepository<MyERP.Sales.Entities.SalesInvoice, Guid>>().Returns(siRepo);
        lazy.LazyGetRequiredService<IRepository<DocumentActivityLog, Guid>>().Returns(activityRepo);
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<Func<IServiceProvider, object>>()).Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentUser>().Returns(currentUser);
        lazy.LazyGetService<ICurrentUser>(Arg.Any<Func<IServiceProvider, object>>()).Returns(currentUser);
        lazy.LazyGetRequiredService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetService<IObjectMapper>(Arg.Any<Func<IServiceProvider, object>>()).Returns(mapper);

        var service = new MyERP.Accounting.JournalEntryAppService(
            jeRepo,
            Substitute.For<IDocumentNumberGenerator>(),
            companyRepo,
            periodRepo,
            fyRepo)
        {
            LazyServiceProvider = lazy,
        };

        await service.PostAsync(je.Id);

        pleEntries.Count.ShouldBe(1);
        pleEntries[0].VoucherType.ShouldBe("JournalEntry");
        pleEntries[0].AgainstVoucherType.ShouldBe("SalesInvoice");
        pleEntries[0].AgainstVoucherId.ShouldBe(si.Id);
        pleEntries[0].Amount.ShouldBe(-200m);
        si.AmountPaid.ShouldBe(200m);

        await service.CancelAsync(je.Id);

        pleEntries.Count.ShouldBe(2);
        pleEntries.Sum(p => p.Amount).ShouldBe(0m);
        pleEntries.Last().IsReversal.ShouldBeTrue();
        si.AmountPaid.ShouldBe(0m);
    }

    [Fact]
    public async Task DocumentPdfService_GeneratePurchaseInvoicePdfAsync_ProducesValidPdfBytes()
    {
        QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;
        var svc = new DocumentPdfService();
        var bytes = await svc.GeneratePurchaseInvoicePdfAsync(new PurchaseInvoicePdfData
        {
            CompanyName = "Buyer Sdn Bhd",
            CompanyTin = "C1111111111",
            InvoiceNumber = "PINV-2026-0001",
            SupplierInvoiceNumber = "SUP-INV-99",
            IssueDate = new DateTime(2026, 6, 1),
            SupplierName = "Vendor Sdn Bhd",
            SupplierTin = "C2222222222",
            Currency = "MYR",
            NetTotal = 100m,
            TaxAmount = 8m,
            GrandTotal = 108m,
            LhdnUuid = "uuid-sb-001",
            LhdnLongId = "longid-sb-001",
            QrCodeUrl = "https://myinvois.hasil.gov.my/uuid-sb-001/share/longid-sb-001",
            Items = [new PdfLineItem { Description = "Raw Material", Quantity = 2m, Rate = 50m }],
        });

        bytes.Length.ShouldBeGreaterThan(500);
        System.Text.Encoding.ASCII.GetString(bytes, 0, 5).ShouldBe("%PDF-");
    }

    [Fact]
    public async Task DocumentConnectionsAppService_ReturnsConnectionsForInstallationNoteAndPaymentOrder()
    {
        var companyId = Guid.NewGuid();
        var lazy = Substitute.For<IAbpLazyServiceProvider>();

        var customer = new MyERP.Sales.Entities.Customer(Guid.NewGuid(), companyId, "Acme Customer");
        var dn = new MyERP.Sales.Entities.DeliveryNote(Guid.NewGuid(), companyId, customer.Id, Guid.NewGuid(), "DN-100", DateTime.Today);
        var note = new MyERP.Sales.Entities.InstallationNote(
            Guid.NewGuid(), companyId, "INST-100", customer.Id, dn.Id, DateTime.Today);

        var noteRepo = Substitute.For<IRepository<MyERP.Sales.Entities.InstallationNote, Guid>>();
        noteRepo.FindAsync(note.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(note);
        var dnRepo = Substitute.For<IRepository<MyERP.Sales.Entities.DeliveryNote, Guid>>();
        dnRepo.FindAsync(dn.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(dn);
        var custRepo = Substitute.For<IRepository<MyERP.Sales.Entities.Customer, Guid>>();
        custRepo.FindAsync(customer.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(customer);

        lazy.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.InstallationNote, Guid>>().Returns(noteRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.DeliveryNote, Guid>>().Returns(dnRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.Customer, Guid>>().Returns(custRepo);

        var service = new DocumentConnectionsAppService { LazyServiceProvider = lazy };

        var noteConn = await service.GetConnectionsAsync("InstallationNote", note.Id);
        noteConn.Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ShouldContain("Delivery Note");
        noteConn.Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ShouldContain("Customer");

        var poOrder = new PaymentOrder(Guid.NewGuid(), companyId, MyERP.Accounting.PaymentOrderType.PaymentEntry, DateTime.Today, Guid.NewGuid());
        var pe = new PaymentEntry(Guid.NewGuid(), companyId, MyERP.Accounting.PaymentType.Pay, DateTime.Today, 100m, Guid.NewGuid(), Guid.NewGuid())
        {
            PaymentNumber = "PE-200",
        };
        poOrder.AddReference("PaymentEntry", pe.Id, 100m, Guid.NewGuid(), "Bank Transfer", Guid.NewGuid());

        var poOrderRepo = Substitute.For<IRepository<PaymentOrder, Guid>>();
        poOrderRepo.WithDetailsAsync(Arg.Any<Expression<Func<PaymentOrder, object>>[]>()).Returns(new[] { poOrder }.AsQueryable());
        var peRepo = Substitute.For<IRepository<PaymentEntry, Guid>>();
        peRepo.GetQueryableAsync().Returns(new[] { pe }.AsQueryable());
        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.GetQueryableAsync().Returns(Array.Empty<JournalEntry>().AsQueryable());

        lazy.LazyGetRequiredService<IRepository<PaymentOrder, Guid>>().Returns(poOrderRepo);
        lazy.LazyGetRequiredService<IRepository<PaymentEntry, Guid>>().Returns(peRepo);
        lazy.LazyGetRequiredService<IRepository<JournalEntry, Guid>>().Returns(jeRepo);

        var poConn = await service.GetConnectionsAsync("PaymentOrder", poOrder.Id);
        poConn.Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ShouldContain("Payment Entry");
    }

    [Fact]
    public async Task PaymentRequest_Cancel_BlocksPartiallyPaidAndActivePaymentOrder()
    {
        var companyId = Guid.NewGuid();
        var pr = new PaymentRequest(
            Guid.NewGuid(), companyId, "SalesInvoice", Guid.NewGuid(),
            Guid.NewGuid(), "Customer", 500m);
        pr.Submit();
        pr.ApplyPayment(200m, Guid.NewGuid());
        pr.Status.ShouldBe(PaymentRequestStatus.PartiallyPaid);

        // Domain guard: PartiallyPaid cannot be cancelled directly
        Should.Throw<BusinessException>(() => pr.Cancel())
            .Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);

        // AppService guard: Initiated PR referenced by active PaymentOrder cannot be cancelled
        var pr2 = new PaymentRequest(
            Guid.NewGuid(), companyId, "PurchaseInvoice", Guid.NewGuid(),
            Guid.NewGuid(), "Supplier", 300m);
        pr2.Submit();

        var po = new PaymentOrder(
            Guid.NewGuid(), companyId, MyERP.Accounting.PaymentOrderType.PaymentRequest,
            DateTime.Today, Guid.NewGuid());
        po.AddReference("PaymentRequest", pr2.Id, 300m, pr2.PartyId, "Bank Transfer", Guid.NewGuid());

        var prRepo = Substitute.For<IRepository<PaymentRequest, Guid>>();
        prRepo.GetAsync(pr2.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(pr2);
        var poRepo = Substitute.For<IRepository<PaymentOrder, Guid>>();
        poRepo.WithDetailsAsync().Returns(new[] { po }.AsQueryable());
        poRepo.WithDetailsAsync(Arg.Any<Expression<Func<PaymentOrder, object>>[]>())
            .Returns(new[] { po }.AsQueryable());

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IRepository<PaymentOrder, Guid>>().Returns(poRepo);

        var service = new MyERP.Accounting.PaymentRequestAppService(prRepo) { LazyServiceProvider = lazy };

        var ex = await Should.ThrowAsync<BusinessException>(() => service.CancelAsync(pr2.Id));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.CannotCancelWithSubmittedDependents);
        (ex.Data["dependent"]?.ToString() ?? string.Empty).ShouldContain("Payment Order");
    }

    [Fact]
    public async Task PaymentOrderAppService_CancelAsync_BlocksFrozenAccountingPeriod()
    {
        var companyId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 2, 15);
        var po = new PaymentOrder(
            Guid.NewGuid(), companyId, MyERP.Accounting.PaymentOrderType.PaymentRequest,
            postingDate, Guid.NewGuid());
        po.AddReference("PaymentRequest", Guid.NewGuid(), 100m, Guid.NewGuid(), "Bank Transfer", Guid.NewGuid());
        po.Submit();

        var poRepo = Substitute.For<IRepository<PaymentOrder, Guid>>();
        poRepo.WithDetailsAsync().Returns(new[] { po }.AsQueryable());
        poRepo.WithDetailsAsync(Arg.Any<Expression<Func<PaymentOrder, object>>[]>())
            .Returns(new[] { po }.AsQueryable());

        var company = new Company(companyId, "Frozen PO Co")
        {
            AccountsFrozenTillDate = new DateTime(2026, 2, 28),
        };
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.FindAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);
        companyRepo.GetAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);
        var periodRepo = Substitute.For<IRepository<AccountingPeriod, Guid>>();
        periodRepo.GetQueryableAsync().Returns(Array.Empty<AccountingPeriod>().AsQueryable());
        var fy = new FiscalYear(Guid.NewGuid(), companyId, "FY2026", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31));
        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.GetQueryableAsync().Returns(new[] { fy }.AsQueryable());

        var settingsCache = CreateCompanySettingsCache(companyRepo);
        var orchestrator = new DocumentPostingOrchestrator(
            null!, null!, null!, null!, settingsCache, null!, null!,
            periodRepo, fyRepo, companyRepo, null!, null!, null!);

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<DocumentPostingOrchestrator>().Returns(orchestrator);

        var service = new MyERP.Accounting.PaymentOrderAppService(
            poRepo,
            Substitute.For<IRepository<Supplier, Guid>>(),
            Substitute.For<IRepository<BankAccount, Guid>>(),
            fyRepo,
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            Substitute.For<IRepository<PaymentRequest, Guid>>(),
            Substitute.For<IRepository<PaymentEntry, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>())
        {
            LazyServiceProvider = lazy,
        };

        var ex = await Should.ThrowAsync<BusinessException>(() => service.CancelAsync(po.Id));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.AccountingPeriodClosed);
    }

    [Fact]
    public async Task AssetRepairAppService_CancelAsync_BlocksDisposedAssetAndFrozenPeriod()
    {
        var companyId = Guid.NewGuid();
        var asset = new MyERP.Assets.Entities.Asset(
            Guid.NewGuid(), companyId, "AST-001", "Lathe", new DateTime(2025, 1, 1), 10000m);
        asset.Submit();

        var repair = new MyERP.Assets.Entities.AssetRepair(
            Guid.NewGuid(), "AR-001", companyId, asset.Id)
        {
            FailureDate = new DateTime(2026, 3, 10),
        };
        repair.Complete(new DateTime(2026, 3, 12));

        var repairRepo = Substitute.For<IRepository<MyERP.Assets.Entities.AssetRepair, Guid>>();
        repairRepo.WithDetailsAsync(Arg.Any<Expression<Func<MyERP.Assets.Entities.AssetRepair, object>>[]>())
            .Returns(new[] { repair }.AsQueryable());
        var assetRepo = Substitute.For<IRepository<MyERP.Assets.Entities.Asset, Guid>>();
        assetRepo.FindAsync(asset.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(asset);
        assetRepo.GetAsync(asset.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(asset);

        var company = new Company(companyId, "Repair Co")
        {
            AccountsFrozenTillDate = new DateTime(2026, 3, 31),
        };
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.FindAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);
        companyRepo.GetAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);
        var periodRepo = Substitute.For<IRepository<AccountingPeriod, Guid>>();
        periodRepo.GetQueryableAsync().Returns(Array.Empty<AccountingPeriod>().AsQueryable());
        var fy = new FiscalYear(Guid.NewGuid(), companyId, "FY2026", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31));
        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.GetQueryableAsync().Returns(new[] { fy }.AsQueryable());

        var settingsCache = CreateCompanySettingsCache(companyRepo);
        var orchestrator = new DocumentPostingOrchestrator(
            null!, null!, null!, null!, settingsCache, null!, null!,
            periodRepo, fyRepo, companyRepo, null!, null!, null!);

        var asyncExecuter = Substitute.For<Volo.Abp.Linq.IAsyncQueryableExecuter>();
        asyncExecuter.FirstOrDefaultAsync(
                Arg.Any<IQueryable<MyERP.Assets.Entities.AssetRepair>>(),
                Arg.Any<Expression<Func<MyERP.Assets.Entities.AssetRepair, bool>>>(),
                Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(
                ci.ArgAt<IQueryable<MyERP.Assets.Entities.AssetRepair>>(0)
                    .FirstOrDefault(ci.ArgAt<Expression<Func<MyERP.Assets.Entities.AssetRepair, bool>>>(1).Compile())));
        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<DocumentPostingOrchestrator>().Returns(orchestrator);
        lazy.LazyGetRequiredService<Volo.Abp.Linq.IAsyncQueryableExecuter>().Returns(asyncExecuter);
        lazy.LazyGetService<Volo.Abp.Linq.IAsyncQueryableExecuter>(Arg.Any<Func<IServiceProvider, object>>()).Returns(asyncExecuter);

        var service = new MyERP.Assets.AssetRepairAppService(
            repairRepo,
            assetRepo,
            Substitute.For<IRepository<MyERP.Assets.Entities.AssetActivity, Guid>>(),
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            new AssetRepairMapper(),
            new MyERP.Assets.DomainServices.AssetLifecycleManager(
                assetRepo,
                Substitute.For<IRepository<MyERP.Assets.Entities.AssetCategory, Guid>>(),
                companyRepo,
                fyRepo,
                Substitute.For<IRepository<JournalEntry, Guid>>(),
                Substitute.For<IDocumentNumberGenerator>()))
        {
            LazyServiceProvider = lazy,
        };

        // 1. Frozen period blocks cancel on active asset
        var frozenEx = await Should.ThrowAsync<BusinessException>(() => service.CancelAsync(repair.Id));
        frozenEx.Code.ShouldBe(MyERPDomainErrorCodes.AccountingPeriodClosed);

        // 2. Unfreeze period and dispose asset -> Sold asset blocks cancel
        company.AccountsFrozenTillDate = null;
        asset.Sell(new DateTime(2026, 5, 1), 8000m);
        var disposedEx = await Should.ThrowAsync<BusinessException>(() => service.CancelAsync(repair.Id));
        disposedEx.Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);
    }

    [Fact]
    public async Task AssetCapitalizationAppService_SubmitAndCancel_BlocksDisposedAssets()
    {
        var companyId = Guid.NewGuid();
        var target = new MyERP.Assets.Entities.Asset(
            Guid.NewGuid(), companyId, "AST-TGT", "Composite Machine", new DateTime(2026, 1, 1), 5000m);
        var consumed = new MyERP.Assets.Entities.Asset(
            Guid.NewGuid(), companyId, "AST-SRC", "Motor", new DateTime(2025, 1, 1), 1500m);
        consumed.Submit();
        consumed.MarkAsCapitalized(new DateTime(2026, 2, 1));

        var cap = new MyERP.Assets.Entities.AssetCapitalization(
            Guid.NewGuid(), companyId, "ACAP-001", new DateTime(2026, 3, 1), target.Id);
        cap.AddConsumedAsset(consumed.Id, consumed.AssetName, 1500m);

        var capRepo = Substitute.For<IRepository<MyERP.Assets.Entities.AssetCapitalization, Guid>>();
        capRepo.WithDetailsAsync(Arg.Any<Expression<Func<MyERP.Assets.Entities.AssetCapitalization, object>>[]>())
            .Returns(new[] { cap }.AsQueryable());
        var assetRepo = Substitute.For<IRepository<MyERP.Assets.Entities.Asset, Guid>>();
        assetRepo.FindAsync(target.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(target);
        assetRepo.FindAsync(consumed.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(consumed);
        assetRepo.GetAsync(target.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(target);
        assetRepo.GetAsync(consumed.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(consumed);

        var company = new Company(companyId, "Cap Co");
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.FindAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);
        companyRepo.GetAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);
        var periodRepo = Substitute.For<IRepository<AccountingPeriod, Guid>>();
        periodRepo.GetQueryableAsync().Returns(Array.Empty<AccountingPeriod>().AsQueryable());
        var fy = new FiscalYear(Guid.NewGuid(), companyId, "FY2026", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31));
        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.GetQueryableAsync().Returns(new[] { fy }.AsQueryable());

        var settingsCache = CreateCompanySettingsCache(companyRepo);
        var orchestrator = new DocumentPostingOrchestrator(
            null!, null!, null!, null!, settingsCache, null!, null!,
            periodRepo, fyRepo, companyRepo, null!, null!, null!);

        var service = new MyERP.Assets.AssetCapitalizationAppService(
            capRepo,
            assetRepo,
            Substitute.For<IRepository<MyERP.Assets.Entities.AssetActivity, Guid>>(),
            new AssetCapitalizationMapper(),
            null!,
            orchestrator);

        // 1. Consumed asset already Capitalized -> SubmitAsync blocked
        var submitEx = await Should.ThrowAsync<BusinessException>(() => service.SubmitAsync(cap.Id));
        submitEx.Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);

        // 2. Submitted capitalization whose target asset was later Sold -> CancelAsync blocked
        var submittedCap = new MyERP.Assets.Entities.AssetCapitalization(
            Guid.NewGuid(), companyId, "ACAP-002", new DateTime(2026, 3, 2), target.Id);
        submittedCap.AddServiceItem(Guid.NewGuid(), "Install", 500m);
        submittedCap.Submit();
        target.Submit();
        target.Sell(new DateTime(2026, 4, 1), 6000m);

        capRepo.WithDetailsAsync(Arg.Any<Expression<Func<MyERP.Assets.Entities.AssetCapitalization, object>>[]>())
            .Returns(new[] { submittedCap }.AsQueryable());

        var cancelEx = await Should.ThrowAsync<BusinessException>(() => service.CancelAsync(submittedCap.Id));
        cancelEx.Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);
    }

    [Fact]
    public async Task LeaveManager_RestoreOnCancellation_SkipsUnpaidLeave_And_RejectedLeaveCannotBeCancelled()
    {
        var companyId = Guid.NewGuid();
        var employeeId = Guid.NewGuid();
        var unpaidType = new LeaveType(Guid.NewGuid(), "Unpaid Leave", 30m) { IsPaidLeave = false };
        var allocation = new LeaveAllocation(
            Guid.NewGuid(), companyId, employeeId, unpaidType.Id,
            new DateTime(2026, 1, 1), new DateTime(2026, 12, 31), 10m);
        allocation.DeductLeave(2m);

        var app = new LeaveApplication(
            Guid.NewGuid(), companyId, employeeId, unpaidType.Id,
            new DateTime(2026, 6, 1), new DateTime(2026, 6, 3), 3m);

        var leaveRepo = Substitute.For<IRepository<LeaveApplication, Guid>>();
        var allocRepo = Substitute.For<IRepository<LeaveAllocation, Guid>>();
        allocRepo.GetQueryableAsync().Returns(new[] { allocation }.AsQueryable());
        var typeRepo = Substitute.For<IRepository<LeaveType, Guid>>();
        typeRepo.FindAsync(unpaidType.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(unpaidType);

        var manager = new MyERP.HumanResources.DomainServices.LeaveManager(leaveRepo, allocRepo, typeRepo);
        await manager.RestoreOnCancellationAsync(app);

        // Unpaid leave must not inflate allocation balance on cancellation
        allocation.LeavesUsed.ShouldBe(2m);
        await allocRepo.DidNotReceive().UpdateAsync(Arg.Any<LeaveAllocation>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());

        // Rejected leave application cannot be cancelled
        app.Reject();
        Should.Throw<BusinessException>(() => app.Cancel())
            .Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);
    }

    [Fact]
    public async Task DocumentConnectionsAppService_ReturnsConnectionsForBatch3Documents()
    {
        var companyId = Guid.NewGuid();
        var lazy = Substitute.For<IAbpLazyServiceProvider>();

        var customer = new MyERP.Sales.Entities.Customer(Guid.NewGuid(), companyId, "Batch3 Customer");
        var dn = new MyERP.Sales.Entities.DeliveryNote(Guid.NewGuid(), companyId, customer.Id, Guid.NewGuid(), "DN-300", DateTime.Today);
        var ps = new MyERP.Sales.Entities.PackingSlip(Guid.NewGuid(), companyId, dn.Id, 1, 2);

        var psRepo = Substitute.For<IRepository<MyERP.Sales.Entities.PackingSlip, Guid>>();
        psRepo.FindAsync(ps.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(ps);
        var dnRepo = Substitute.For<IRepository<MyERP.Sales.Entities.DeliveryNote, Guid>>();
        dnRepo.FindAsync(dn.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(dn);
        var custRepo = Substitute.For<IRepository<MyERP.Sales.Entities.Customer, Guid>>();
        custRepo.FindAsync(customer.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(customer);

        var so = new MyERP.Sales.Entities.SalesOrder(Guid.NewGuid(), companyId, customer.Id, "SO-300", DateTime.Today);
        var pf = new MyERP.Sales.Entities.ProformaInvoice(Guid.NewGuid(), companyId, so.Id, customer.Id, DateTime.Today);
        var pfRepo = Substitute.For<IRepository<MyERP.Sales.Entities.ProformaInvoice, Guid>>();
        pfRepo.FindAsync(pf.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(pf);
        var soRepo = Substitute.For<IRepository<MyERP.Sales.Entities.SalesOrder, Guid>>();
        soRepo.FindAsync(so.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(so);

        var bo = new MyERP.Sales.Entities.BlanketOrder(
            Guid.NewGuid(), companyId, "BO-300", "Selling", customer.Id, DateTime.Today, DateTime.Today.AddMonths(3));
        so.AddItem(Guid.NewGuid(), "Part", 5m, 10m, 0m);
        so.Items[0].BlanketOrderId = bo.Id;
        soRepo.GetQueryableAsync().Returns(new[] { so }.AsQueryable());
        var boRepo = Substitute.For<IRepository<MyERP.Sales.Entities.BlanketOrder, Guid>>();
        boRepo.FindAsync(bo.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(bo);
        var poRepo = Substitute.For<IRepository<PurchaseOrder, Guid>>();
        poRepo.GetQueryableAsync().Returns(Array.Empty<PurchaseOrder>().AsQueryable());
        var qRepo = Substitute.For<IRepository<MyERP.Sales.Entities.Quotation, Guid>>();
        qRepo.GetQueryableAsync().Returns(Array.Empty<MyERP.Sales.Entities.Quotation>().AsQueryable());

        var si = new MyERP.Sales.Entities.SalesInvoice(Guid.NewGuid(), companyId, customer.Id, "SI-300", DateTime.Today);
        var pr = new PaymentRequest(Guid.NewGuid(), companyId, "SalesInvoice", si.Id, customer.Id, "Customer", 100m);
        var prRepo = Substitute.For<IRepository<PaymentRequest, Guid>>();
        prRepo.FindAsync(pr.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(pr);
        var siRepo = Substitute.For<IRepository<MyERP.Sales.Entities.SalesInvoice, Guid>>();
        siRepo.FindAsync(si.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(si);
        siRepo.GetQueryableAsync().Returns(new[] { si }.AsQueryable());
        var payOrderRepo = Substitute.For<IRepository<PaymentOrder, Guid>>();
        payOrderRepo.GetQueryableAsync().Returns(Array.Empty<PaymentOrder>().AsQueryable());

        var dun = new MyERP.Sales.Entities.Dunning(Guid.NewGuid(), companyId, customer.Id, DateTime.Today, 1);
        dun.AddOverduePayment(si.Id, 100m, DateTime.Today.AddDays(-10), 10);
        var dunRepo = Substitute.For<IRepository<MyERP.Sales.Entities.Dunning, Guid>>();
        dunRepo.WithDetailsAsync(Arg.Any<Expression<Func<MyERP.Sales.Entities.Dunning, object>>[]>())
            .Returns(new[] { dun }.AsQueryable());
        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.GetQueryableAsync().Returns(Array.Empty<JournalEntry>().AsQueryable());
        var peRepo = Substitute.For<IRepository<PaymentEntry, Guid>>();
        peRepo.GetQueryableAsync().Returns(Array.Empty<PaymentEntry>().AsQueryable());

        var receipt = new PurchaseReceipt(Guid.NewGuid(), companyId, Guid.NewGuid(), Guid.NewGuid(), "PR-300", DateTime.Today);
        var lcv = new LandedCostVoucher(Guid.NewGuid(), companyId, DateTime.Today);
        lcv.AddItem(receipt.Id, "PurchaseReceipt", Guid.NewGuid(), 5m, 100m, "Part");
        var lcvRepo = Substitute.For<IRepository<LandedCostVoucher, Guid>>();
        lcvRepo.WithDetailsAsync(Arg.Any<Expression<Func<LandedCostVoucher, object>>[]>())
            .Returns(new[] { lcv }.AsQueryable());
        var precRepo = Substitute.For<IRepository<PurchaseReceipt, Guid>>();
        precRepo.GetQueryableAsync().Returns(new[] { receipt }.AsQueryable());

        lazy.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.PackingSlip, Guid>>().Returns(psRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.DeliveryNote, Guid>>().Returns(dnRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.Customer, Guid>>().Returns(custRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.ProformaInvoice, Guid>>().Returns(pfRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.SalesOrder, Guid>>().Returns(soRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.BlanketOrder, Guid>>().Returns(boRepo);
        lazy.LazyGetRequiredService<IRepository<PurchaseOrder, Guid>>().Returns(poRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.Quotation, Guid>>().Returns(qRepo);
        lazy.LazyGetRequiredService<IRepository<PaymentRequest, Guid>>().Returns(prRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.SalesInvoice, Guid>>().Returns(siRepo);
        lazy.LazyGetRequiredService<IRepository<PaymentOrder, Guid>>().Returns(payOrderRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.Dunning, Guid>>().Returns(dunRepo);
        lazy.LazyGetRequiredService<IRepository<JournalEntry, Guid>>().Returns(jeRepo);
        lazy.LazyGetRequiredService<IRepository<PaymentEntry, Guid>>().Returns(peRepo);
        lazy.LazyGetRequiredService<IRepository<LandedCostVoucher, Guid>>().Returns(lcvRepo);
        lazy.LazyGetRequiredService<IRepository<PurchaseReceipt, Guid>>().Returns(precRepo);

        var service = new DocumentConnectionsAppService { LazyServiceProvider = lazy };

        (await service.GetConnectionsAsync("PackingSlip", ps.Id))
            .Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ShouldContain("Delivery Note");
        (await service.GetConnectionsAsync("ProformaInvoice", pf.Id))
            .Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ShouldContain("Sales Order");
        (await service.GetConnectionsAsync("BlanketOrder", bo.Id))
            .Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ShouldContain("Sales Order");
        (await service.GetConnectionsAsync("PaymentRequest", pr.Id))
            .Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ShouldContain("Sales Invoice");
        (await service.GetConnectionsAsync("Dunning", dun.Id))
            .Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ShouldContain("Sales Invoice");
        (await service.GetConnectionsAsync("LandedCostVoucher", lcv.Id))
            .Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ShouldContain("Purchase Receipt");
    }

    [Fact]
    public async Task PaymentOrderAppService_MakePaymentRecordsAndCancel_SettlesAndReversesPaymentRequestPleAndInvoice()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var apAccountId = Guid.NewGuid();
        var bankGlId = Guid.NewGuid();
        var bankAcctId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 7, 10);

        var supplier = new Supplier(supplierId, companyId, "PO Settle Vendor") { DefaultPayableAccountId = apAccountId };
        var bankAccount = new BankAccount(bankAcctId, companyId, "Main Bank", bankGlId, "Maybank") { IsCompanyAccount = true };
        var fy = new FiscalYear(Guid.NewGuid(), companyId, "FY2026", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31));
        var company = new Company(companyId, "PO Settle Co");

        var pi = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-PO-1", postingDate);
        pi.AddItem(Guid.NewGuid(), "Materials", 1m, 400m, 0m);
        pi.Submit();
        pi.Post();

        var pr = new PaymentRequest(Guid.NewGuid(), companyId, "PurchaseInvoice", pi.Id, supplierId, "Supplier", 400m);
        pr.Submit();

        var order = new PaymentOrder(Guid.NewGuid(), companyId, MyERP.Accounting.PaymentOrderType.PaymentRequest, postingDate, bankAcctId)
        {
            OrderNumber = "PMO-SETTLE-1",
        };
        order.AddReference("PaymentRequest", pr.Id, 400m, supplierId, "Bank Transfer", bankAcctId, "REF-1");
        order.Submit();

        var jes = new List<JournalEntry>();
        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.WithDetailsAsync(Arg.Any<Expression<Func<JournalEntry, object>>[]>()).Returns(_ => jes.AsQueryable());
        jeRepo.GetQueryableAsync().Returns(_ => jes.AsQueryable());
        jeRepo.InsertAsync(Arg.Any<JournalEntry>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => { var j = ci.ArgAt<JournalEntry>(0); jes.Add(j); return Task.FromResult(j); });

        var pleEntries = new List<PaymentLedgerEntry>();
        var pleRepo = Substitute.For<IRepository<PaymentLedgerEntry, Guid>>();
        pleRepo.GetQueryableAsync().Returns(_ => pleEntries.AsQueryable());
        pleRepo.InsertAsync(Arg.Any<PaymentLedgerEntry>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => { var p = ci.ArgAt<PaymentLedgerEntry>(0); pleEntries.Add(p); return Task.FromResult(p); });
        pleRepo.GetListAsync(Arg.Any<Expression<Func<PaymentLedgerEntry, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(pleEntries.Where(ci.ArgAt<Expression<Func<PaymentLedgerEntry, bool>>>(0).Compile()).ToList()));

        var apAccount = new Account(apAccountId, companyId, "2000", "Accounts Payable", MyERP.Accounting.AccountType.Liability)
        {
            AccountSubType = MyERP.Accounting.AccountSubType.AccountsPayable,
        };
        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.GetQueryableAsync().Returns(new[] { apAccount }.AsQueryable());
        var pleService = new PaymentLedgerService(pleRepo, accountRepo);

        var orderRepo = Substitute.For<IRepository<PaymentOrder, Guid>>();
        orderRepo.WithDetailsAsync().Returns(new[] { order }.AsQueryable());
        var supplierRepo = Substitute.For<IRepository<Supplier, Guid>>();
        supplierRepo.GetAsync(supplierId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(supplier);
        var bankRepo = Substitute.For<IRepository<BankAccount, Guid>>();
        bankRepo.GetAsync(bankAcctId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(bankAccount);
        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.GetQueryableAsync().Returns(new[] { fy }.AsQueryable());
        var prRepo = Substitute.For<IRepository<PaymentRequest, Guid>>();
        prRepo.FindAsync(pr.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(pr);
        prRepo.GetQueryableAsync().Returns(new[] { pr }.AsQueryable());
        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.FindAsync(pi.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(pi);
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.FindAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);
        companyRepo.GetAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);
        var periodRepo = Substitute.For<IRepository<AccountingPeriod, Guid>>();
        periodRepo.GetQueryableAsync().Returns(Array.Empty<AccountingPeriod>().AsQueryable());

        var settingsCache = CreateCompanySettingsCache(companyRepo);
        var orchestrator = new DocumentPostingOrchestrator(
            null!, pleService, null!, null!, settingsCache, jeRepo, pleRepo,
            periodRepo, fyRepo, companyRepo, null!, null!, null!);

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<IGuidGenerator>()).Returns(guidGen);
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<Func<IServiceProvider, object>>()).Returns(guidGen);
        lazy.LazyGetService<PaymentLedgerService>().Returns(pleService);
        lazy.LazyGetService<IRepository<PurchaseInvoice, Guid>>().Returns(piRepo);
        lazy.LazyGetService<DocumentPostingOrchestrator>().Returns(orchestrator);

        var service = new MyERP.Accounting.PaymentOrderAppService(
            orderRepo, supplierRepo, bankRepo, fyRepo, jeRepo, prRepo,
            Substitute.For<IRepository<PaymentEntry, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>())
        { LazyServiceProvider = lazy };

        var jeId = await service.MakePaymentRecordsAsync(order.Id, new MyERP.Accounting.MakePaymentRecordsDto { SupplierId = supplierId });

        jeId.ShouldNotBe(Guid.Empty);
        pr.Status.ShouldBe(PaymentRequestStatus.Paid);
        pr.OutstandingAmount.ShouldBe(0m);
        pi.AmountPaid.ShouldBe(400m);
        pleEntries.Count.ShouldBe(1);
        pleEntries[0].AgainstVoucherType.ShouldBe("PurchaseInvoice");
        pleEntries[0].AgainstVoucherId.ShouldBe(pi.Id);
        pleEntries[0].Amount.ShouldBe(-400m);

        await service.CancelAsync(order.Id);

        pr.Status.ShouldBe(PaymentRequestStatus.Initiated);
        pr.OutstandingAmount.ShouldBe(400m);
        pi.AmountPaid.ShouldBe(0m);
        pleEntries.Sum(p => p.Amount).ShouldBe(0m);
    }

    [Fact]
    public void ExpenseClaimManager_ValidateAdvancePayment_EnforcesStatusCompanyEmployeeAndCumulativeCap()
    {
        var companyId = Guid.NewGuid();
        var employeeId = Guid.NewGuid();
        var mgr = new MyERP.HumanResources.DomainServices.ExpenseClaimManager();

        var claim = new ExpenseClaim(Guid.NewGuid(), companyId, employeeId, DateTime.Today)
        {
            AdvancePaymentEntryId = Guid.NewGuid(),
            AdvanceAmount = 300m,
        };
        claim.AddExpense(DateTime.Today, "Hotel", 300m);
        claim.Approve();
        claim.Submit();

        mgr.CanSettleAdvanceOnly(claim).ShouldBeTrue();

        // Missing advance PE
        Should.Throw<BusinessException>(() => mgr.ValidateAdvancePayment(claim, null))
            .Code.ShouldBe(MyERPDomainErrorCodes.EntityNotFound);

        // Cancelled advance PE
        var cancelledPe = new PaymentEntry(claim.AdvancePaymentEntryId.Value, companyId, MyERP.Accounting.PaymentType.Pay, DateTime.Today, 500m, Guid.NewGuid(), Guid.NewGuid())
        { PartyId = employeeId };
        cancelledPe.Submit();
        cancelledPe.Post();
        cancelledPe.Cancel();
        Should.Throw<BusinessException>(() => mgr.ValidateAdvancePayment(claim, cancelledPe))
            .Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // Different company
        var otherCompanyPe = new PaymentEntry(claim.AdvancePaymentEntryId.Value, Guid.NewGuid(), MyERP.Accounting.PaymentType.Pay, DateTime.Today, 500m, Guid.NewGuid(), Guid.NewGuid())
        { PartyId = employeeId };
        Should.Throw<BusinessException>(() => mgr.ValidateAdvancePayment(claim, otherCompanyPe))
            .Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // Different employee
        var otherEmpPe = new PaymentEntry(claim.AdvancePaymentEntryId.Value, companyId, MyERP.Accounting.PaymentType.Pay, DateTime.Today, 500m, Guid.NewGuid(), Guid.NewGuid())
        { PartyId = Guid.NewGuid() };
        Should.Throw<BusinessException>(() => mgr.ValidateAdvancePayment(claim, otherEmpPe))
            .Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // Cumulative advance across claims exceeds advance PaidAmount (300 + 250 > 500)
        var validPe = new PaymentEntry(claim.AdvancePaymentEntryId.Value, companyId, MyERP.Accounting.PaymentType.Pay, DateTime.Today, 500m, Guid.NewGuid(), Guid.NewGuid())
        { PartyId = employeeId };
        Should.Throw<BusinessException>(() => mgr.ValidateAdvancePayment(claim, validPe, alreadyClaimedAdvanceOnSamePe: 250m))
            .Code.ShouldBe("MyERP:14005");

        // Within cumulative cap (300 + 200 <= 500) passes
        Should.NotThrow(() => mgr.ValidateAdvancePayment(claim, validPe, alreadyClaimedAdvanceOnSamePe: 200m));
    }

    [Fact]
    public async Task ExchangeRateRevaluationManager_CancelAsync_BlocksFrozenAccountingPeriod()
    {
        var companyId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 2, 20);
        var err = new ExchangeRateRevaluation(Guid.NewGuid(), companyId, postingDate, Guid.NewGuid());
        err.AddEntry(Guid.NewGuid(), "USD", 100m, 440m, 4.5m);
        err.Submit();

        var company = new Company(companyId, "ERR Frozen Co")
        {
            AccountsFrozenTillDate = new DateTime(2026, 2, 28),
        };
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.FindAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);
        companyRepo.GetAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);
        var periodRepo = Substitute.For<IRepository<AccountingPeriod, Guid>>();
        periodRepo.GetQueryableAsync().Returns(Array.Empty<AccountingPeriod>().AsQueryable());
        var fy = new FiscalYear(Guid.NewGuid(), companyId, "FY2026", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31));
        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.GetQueryableAsync().Returns(new[] { fy }.AsQueryable());

        var settingsCache = CreateCompanySettingsCache(companyRepo);
        var orchestrator = new DocumentPostingOrchestrator(
            null!, null!, null!, null!, settingsCache, null!, null!,
            periodRepo, fyRepo, companyRepo, null!, null!, null!);

        var manager = new ExchangeRateRevaluationManager(
            null!,
            Substitute.For<IRepository<ExchangeRateRevaluation, Guid>>(),
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            companyRepo,
            fyRepo,
            Substitute.For<IDocumentNumberGenerator>(),
            orchestrator);

        var ex = await Should.ThrowAsync<BusinessException>(() => manager.CancelAsync(err));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.AccountingPeriodClosed);
    }

    [Fact]
    public async Task DocumentConnectionsAppService_ReturnsConnectionsForBatch4CoreDoctypes()
    {
        var companyId = Guid.NewGuid();
        var lazy = Substitute.For<IAbpLazyServiceProvider>();

        var customer = new MyERP.Sales.Entities.Customer(Guid.NewGuid(), companyId, "Batch4 Customer");
        var emp = new Employee(Guid.NewGuid(), companyId, "EMP-400", "Farah");
        var slip = new SalarySlip(Guid.NewGuid(), companyId, emp.Id, DateTime.Today.AddDays(-30), DateTime.Today, DateTime.Today);
        var loan = new Loan(
            Guid.NewGuid(), companyId, emp.Id, "LN-400",
            default(MyERP.HumanResources.LoanType), default(MyERP.HumanResources.InterestCalculationMethod),
            2000m, 5m, 12);
        var leave = new LeaveApplication(Guid.NewGuid(), companyId, emp.Id, Guid.NewGuid(), DateTime.Today, DateTime.Today.AddDays(1), 2m);
        var claim = new ExpenseClaim(Guid.NewGuid(), companyId, emp.Id, DateTime.Today);
        var ts = new MyERP.Projects.Entities.Timesheet(Guid.NewGuid(), companyId, emp.Id, DateTime.Today, DateTime.Today);

        var proj = new MyERP.Projects.Entities.Project(Guid.NewGuid(), companyId, "PRJ-400", "ERP Rollout") { CustomerId = customer.Id };
        var so = new MyERP.Sales.Entities.SalesOrder(Guid.NewGuid(), companyId, customer.Id, "SO-400", DateTime.Today) { ProjectId = proj.Id };
        var si = new MyERP.Sales.Entities.SalesInvoice(Guid.NewGuid(), companyId, customer.Id, "SI-400", DateTime.Today) { ProjectId = proj.Id };
        var po = new PurchaseOrder(Guid.NewGuid(), companyId, Guid.NewGuid(), "PO-400", DateTime.Today) { ProjectId = proj.Id };
        var se = new StockEntry(Guid.NewGuid(), companyId, StockEntryType.MaterialIssue, DateTime.Today) { EntryNumber = "SE-400", ProjectId = proj.Id };

        var lead = new MyERP.CRM.Entities.Lead(Guid.NewGuid(), companyId, "LD-400", "Zul") { ConvertedCustomerId = customer.Id };
        var opp = new MyERP.CRM.Entities.Opportunity(Guid.NewGuid(), companyId, "OPP-400", "Enterprise Deal") { LeadId = lead.Id, CustomerId = customer.Id };
        var quote = new MyERP.Sales.Entities.Quotation(Guid.NewGuid(), companyId, customer.Id, "QT-400", DateTime.Today) { OpportunityId = opp.Id };

        var sub = new MyERP.Sales.Entities.Subscription(Guid.NewGuid(), companyId, customer.Id, "Customer", DateTime.Today, "Monthly");
        si.SubscriptionId = sub.Id;
        var contract = new MyERP.CRM.Entities.Contract(Guid.NewGuid(), companyId, "CON-400", "Customer", customer.Id, DateTime.Today);

        var slipRepo = Substitute.For<IRepository<SalarySlip, Guid>>();
        slipRepo.GetQueryableAsync().Returns(new[] { slip }.AsQueryable());
        var loanRepo = Substitute.For<IRepository<Loan, Guid>>();
        loanRepo.GetQueryableAsync().Returns(new[] { loan }.AsQueryable());
        var leaveRepo = Substitute.For<IRepository<LeaveApplication, Guid>>();
        leaveRepo.GetQueryableAsync().Returns(new[] { leave }.AsQueryable());
        var claimRepo = Substitute.For<IRepository<ExpenseClaim, Guid>>();
        claimRepo.GetQueryableAsync().Returns(new[] { claim }.AsQueryable());
        var tsRepo = Substitute.For<IRepository<MyERP.Projects.Entities.Timesheet, Guid>>();
        tsRepo.GetQueryableAsync().Returns(new[] { ts }.AsQueryable());
        var projRepo = Substitute.For<IRepository<MyERP.Projects.Entities.Project, Guid>>();
        projRepo.FindAsync(proj.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(proj);
        var custRepo = Substitute.For<IRepository<MyERP.Sales.Entities.Customer, Guid>>();
        custRepo.FindAsync(customer.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(customer);
        var soRepo = Substitute.For<IRepository<MyERP.Sales.Entities.SalesOrder, Guid>>();
        soRepo.GetQueryableAsync().Returns(new[] { so }.AsQueryable());
        var siRepo = Substitute.For<IRepository<MyERP.Sales.Entities.SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(new[] { si }.AsQueryable());
        var poRepo = Substitute.For<IRepository<PurchaseOrder, Guid>>();
        poRepo.GetQueryableAsync().Returns(new[] { po }.AsQueryable());
        var seRepo = Substitute.For<IRepository<StockEntry, Guid>>();
        seRepo.GetQueryableAsync().Returns(new[] { se }.AsQueryable());
        var leadRepo = Substitute.For<IRepository<MyERP.CRM.Entities.Lead, Guid>>();
        leadRepo.FindAsync(lead.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(lead);
        var oppRepo = Substitute.For<IRepository<MyERP.CRM.Entities.Opportunity, Guid>>();
        oppRepo.FindAsync(opp.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(opp);
        oppRepo.GetQueryableAsync().Returns(new[] { opp }.AsQueryable());
        var qRepo = Substitute.For<IRepository<MyERP.Sales.Entities.Quotation, Guid>>();
        qRepo.GetQueryableAsync().Returns(new[] { quote }.AsQueryable());
        var subRepo = Substitute.For<IRepository<MyERP.Sales.Entities.Subscription, Guid>>();
        subRepo.FindAsync(sub.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(sub);
        var prRepo = Substitute.For<IRepository<PaymentRequest, Guid>>();
        prRepo.GetQueryableAsync().Returns(Array.Empty<PaymentRequest>().AsQueryable());
        var conRepo = Substitute.For<IRepository<MyERP.CRM.Entities.Contract, Guid>>();
        conRepo.FindAsync(contract.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(contract);

        lazy.LazyGetRequiredService<IRepository<SalarySlip, Guid>>().Returns(slipRepo);
        lazy.LazyGetRequiredService<IRepository<Loan, Guid>>().Returns(loanRepo);
        lazy.LazyGetRequiredService<IRepository<LeaveApplication, Guid>>().Returns(leaveRepo);
        lazy.LazyGetRequiredService<IRepository<ExpenseClaim, Guid>>().Returns(claimRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Projects.Entities.Timesheet, Guid>>().Returns(tsRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Projects.Entities.Project, Guid>>().Returns(projRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.Customer, Guid>>().Returns(custRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.SalesOrder, Guid>>().Returns(soRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.SalesInvoice, Guid>>().Returns(siRepo);
        lazy.LazyGetRequiredService<IRepository<PurchaseOrder, Guid>>().Returns(poRepo);
        lazy.LazyGetRequiredService<IRepository<StockEntry, Guid>>().Returns(seRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.CRM.Entities.Lead, Guid>>().Returns(leadRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.CRM.Entities.Opportunity, Guid>>().Returns(oppRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.Quotation, Guid>>().Returns(qRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.Subscription, Guid>>().Returns(subRepo);
        lazy.LazyGetRequiredService<IRepository<PaymentRequest, Guid>>().Returns(prRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.CRM.Entities.Contract, Guid>>().Returns(conRepo);

        var service = new DocumentConnectionsAppService { LazyServiceProvider = lazy };

        (await service.GetConnectionsAsync("Employee", emp.Id))
            .Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ShouldContain("Salary Slip");
        (await service.GetConnectionsAsync("Project", proj.Id))
            .Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ShouldContain("Sales Order");
        (await service.GetConnectionsAsync("Lead", lead.Id))
            .Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ShouldContain("Opportunity");
        (await service.GetConnectionsAsync("Opportunity", opp.Id))
            .Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ShouldContain("Quotation");
        (await service.GetConnectionsAsync("Subscription", sub.Id))
            .Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ShouldContain("Sales Invoice");
        (await service.GetConnectionsAsync("Contract", contract.Id))
            .Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ShouldContain("Customer");
    }

    [Fact]
    public async Task ShareTransfer_CancelAndCreateJe_BlocksActiveJeDuplicateJeAndTransferredShares()
    {
        var companyId = Guid.NewGuid();
        var shareTypeId = Guid.NewGuid();
        var holderA = new Shareholder(Guid.NewGuid(), companyId, "Alice");
        var holderB = new Shareholder(Guid.NewGuid(), companyId, "Bob");
        var company = new Company(companyId, "Share Co");

        // 1. ShareTransferService.CancelAsync blocks cancelling Issue after holderA transferred shares away
        var holders = new List<Shareholder> { holderA, holderB };
        var holderRepo = Substitute.For<IRepository<Shareholder, Guid>>();
        holderRepo.GetQueryableAsync().Returns(_ => holders.AsQueryable());
        holderRepo.GetAsync(holderA.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(holderA);
        holderRepo.GetAsync(holderB.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(holderB);
        holderRepo.InsertAsync(Arg.Any<Shareholder>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => { var s = ci.ArgAt<Shareholder>(0); holders.Add(s); return Task.FromResult(s); });

        var svc = new ShareTransferService(holderRepo);
        var issue = new ShareTransfer(
            Guid.NewGuid(), companyId, MyERP.Accounting.ShareTransferType.Issue,
            new DateTime(2026, 3, 1), shareTypeId, 1, 100, 10m)
        {
            ToShareholderId = holderA.Id,
            EquityOrLiabilityAccountId = Guid.NewGuid(),
            AssetAccountId = Guid.NewGuid(),
        };
        await svc.SubmitAsync(issue, company.Name);

        var transfer = new ShareTransfer(
            Guid.NewGuid(), companyId, MyERP.Accounting.ShareTransferType.Transfer,
            new DateTime(2026, 3, 2), shareTypeId, 1, 50, 10m)
        {
            FromShareholderId = holderA.Id,
            ToShareholderId = holderB.Id,
        };
        await svc.SubmitAsync(transfer, company.Name);

        // Cancelling original issue while Alice only holds 51..100 must throw ShareTransferSharesDoNotExist
        var ex = await Should.ThrowAsync<BusinessException>(() => svc.CancelAsync(issue, company.Name));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ShareTransferSharesDoNotExist);

        // 2. ShareTransferAppService.CancelAsync blocks when a Posted JE exists, and CreateJournalEntryAsync blocks duplicate JE
        var postedJe = new JournalEntry(Guid.NewGuid(), companyId, Guid.NewGuid(), new DateTime(2026, 3, 1))
        {
            EntryNumber = "JE-SH-1",
            ReferenceType = "ShareTransfer",
            ReferenceId = issue.Id,
        };
        postedJe.AddLine(Guid.NewGuid(), 1000m, isDebit: true);
        postedJe.AddLine(Guid.NewGuid(), 1000m, isDebit: false);
        postedJe.Post();

        var stRepo = Substitute.For<IRepository<ShareTransfer, Guid>>();
        stRepo.GetAsync(issue.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(issue);
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);
        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.GetQueryableAsync().Returns(new[] { postedJe }.AsQueryable());

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IRepository<JournalEntry, Guid>>().Returns(jeRepo);

        var appSvc = new MyERP.Accounting.ShareTransferAppService(stRepo, companyRepo, svc)
        {
            LazyServiceProvider = lazy,
        };

        var cancelEx = await Should.ThrowAsync<BusinessException>(() => appSvc.CancelAsync(issue.Id));
        cancelEx.Code.ShouldBe(MyERPDomainErrorCodes.CannotCancelWithSubmittedDependents);

        var dupJeEx = await Should.ThrowAsync<BusinessException>(() => appSvc.CreateJournalEntryAsync(issue.Id));
        dupJeEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
    }

    [Fact]
    public async Task UnreconcilePaymentAppService_SubmitAsync_BlocksFrozenAccountingPeriod()
    {
        var companyId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 2, 10);
        var peId = Guid.NewGuid();
        var siId = Guid.NewGuid();

        var ple = new PaymentLedgerEntry(
            Guid.NewGuid(), companyId, postingDate, Guid.NewGuid(),
            "Customer", Guid.NewGuid(), "PaymentEntry", peId,
            "SalesInvoice", siId, -250m, -250m, "MYR");

        var unrec = new UnreconcilePayment(Guid.NewGuid(), companyId, MyERP.Accounting.UnreconcileVoucherType.PaymentEntry, peId);
        unrec.AddAllocation(ple.Id, "SalesInvoice", siId, -250m);

        var unrecRepo = Substitute.For<IRepository<UnreconcilePayment, Guid>>();
        unrecRepo.WithDetailsAsync().Returns(new[] { unrec }.AsQueryable());
        var pleRepo = Substitute.For<IRepository<PaymentLedgerEntry, Guid>>();
        pleRepo.GetAsync(ple.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(ple);

        var company = new Company(companyId, "Frozen Unrec Co")
        {
            AccountsFrozenTillDate = new DateTime(2026, 2, 28),
        };
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.FindAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);
        companyRepo.GetAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);
        var periodRepo = Substitute.For<IRepository<AccountingPeriod, Guid>>();
        periodRepo.GetQueryableAsync().Returns(Array.Empty<AccountingPeriod>().AsQueryable());
        var fy = new FiscalYear(Guid.NewGuid(), companyId, "FY2026", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31));
        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.GetQueryableAsync().Returns(new[] { fy }.AsQueryable());

        var settingsCache = CreateCompanySettingsCache(companyRepo);
        var orchestrator = new DocumentPostingOrchestrator(
            null!, null!, null!, null!, settingsCache, null!, null!,
            periodRepo, fyRepo, companyRepo, null!, null!, null!);

        var appSvc = new MyERP.Accounting.UnreconcilePaymentAppService(unrecRepo, pleRepo, orchestrator);

        var ex = await Should.ThrowAsync<BusinessException>(() => appSvc.SubmitAsync(unrec.Id));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.AccountingPeriodClosed);
    }

    [Fact]
    public async Task SubcontractingInwardOrderAppService_CancelAsync_BlocksStockFrozenPeriod()
    {
        var companyId = Guid.NewGuid();
        var orderDate = new DateTime(2026, 3, 15);
        var scio = new SubcontractingInwardOrder(Guid.NewGuid(), companyId, "SCIO-FRZ-1", orderDate, Guid.NewGuid());
        scio.AddItem(new SubcontractingInwardOrderItem(Guid.NewGuid(), scio.Id, Guid.NewGuid(), 10m, 50m)
        {
            WarehouseId = Guid.NewGuid(),
            ReceivedQty = 4m,
        });
        scio.Submit();

        var scioRepo = Substitute.For<IRepository<SubcontractingInwardOrder, Guid>>();
        scioRepo.GetAsync(scio.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(scio);

        var company = new Company(companyId, "Frozen SCIO Co")
        {
            StockFrozenUpto = new DateTime(2026, 3, 31),
        };
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.FindAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IRepository<Company, Guid>>().Returns(companyRepo);

        var svc = new SubcontractingInwardOrderAppService(
            scioRepo,
            Substitute.For<IRepository<DocumentSeries, Guid>>(),
            null!,
            null!)
        {
            LazyServiceProvider = lazy,
        };

        var ex = await Should.ThrowAsync<BusinessException>(() => svc.CancelAsync(scio.Id));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.StockFrozenPeriod);
    }

    [Fact]
    public async Task DocumentConnectionsAppService_ReturnsConnectionsForBatch5AccountingStockAndPosDoctypes()
    {
        var companyId = Guid.NewGuid();
        var lazy = Substitute.For<IAbpLazyServiceProvider>();

        var errId = Guid.NewGuid();
        var pdaId = Guid.NewGuid();
        var srId = Guid.NewGuid();
        var jeErr = new JournalEntry(Guid.NewGuid(), companyId, Guid.NewGuid(), DateTime.Today)
        { EntryNumber = "JE-ERR", ReferenceType = "ExchangeRateRevaluation", ReferenceId = errId };
        var jePda = new JournalEntry(Guid.NewGuid(), companyId, Guid.NewGuid(), DateTime.Today)
        { EntryNumber = "JE-PDA", ReferenceType = "ProcessDeferredAccounting", ReferenceId = pdaId };
        var jeSr = new JournalEntry(Guid.NewGuid(), companyId, Guid.NewGuid(), DateTime.Today)
        { EntryNumber = "JE-SR", ReferenceType = "StockReconciliation", ReferenceId = srId };

        var pe = new PaymentEntry(Guid.NewGuid(), companyId, MyERP.Accounting.PaymentType.Receive, DateTime.Today, 100m, Guid.NewGuid(), Guid.NewGuid())
        { PaymentNumber = "PE-500" };
        var si = new MyERP.Sales.Entities.SalesInvoice(Guid.NewGuid(), companyId, Guid.NewGuid(), "SI-500", DateTime.Today);
        var unrec = new UnreconcilePayment(Guid.NewGuid(), companyId, MyERP.Accounting.UnreconcileVoucherType.PaymentEntry, pe.Id);
        unrec.AddAllocation(Guid.NewGuid(), "SalesInvoice", si.Id, -100m);

        var opening = new MyERP.Sales.Entities.PosOpeningEntry(Guid.NewGuid(), companyId, Guid.NewGuid(), Guid.NewGuid());
        var closing = new MyERP.Sales.Entities.PosClosingEntry(Guid.NewGuid(), companyId, opening.PosProfileId, opening.Id, opening.UserId);
        closing.AddInvoice(si.Id, si.InvoiceNumber, 100m);

        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.GetQueryableAsync().Returns(new[] { jeErr, jePda, jeSr }.AsQueryable());
        var unrecRepo = Substitute.For<IRepository<UnreconcilePayment, Guid>>();
        unrecRepo.WithDetailsAsync(Arg.Any<Expression<Func<UnreconcilePayment, object>>[]>()).Returns(new[] { unrec }.AsQueryable());
        var peRepo = Substitute.For<IRepository<PaymentEntry, Guid>>();
        peRepo.FindAsync(pe.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(pe);
        var siRepo = Substitute.For<IRepository<MyERP.Sales.Entities.SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(new[] { si }.AsQueryable());
        var openRepo = Substitute.For<IRepository<MyERP.Sales.Entities.PosOpeningEntry, Guid>>();
        openRepo.FindAsync(opening.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(opening);
        var closeRepo = Substitute.For<IRepository<MyERP.Sales.Entities.PosClosingEntry, Guid>>();
        closeRepo.GetQueryableAsync().Returns(new[] { closing }.AsQueryable());
        closeRepo.WithDetailsAsync(Arg.Any<Expression<Func<MyERP.Sales.Entities.PosClosingEntry, object>>[]>()).Returns(new[] { closing }.AsQueryable());

        lazy.LazyGetRequiredService<IRepository<JournalEntry, Guid>>().Returns(jeRepo);
        lazy.LazyGetRequiredService<IRepository<UnreconcilePayment, Guid>>().Returns(unrecRepo);
        lazy.LazyGetRequiredService<IRepository<PaymentEntry, Guid>>().Returns(peRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.SalesInvoice, Guid>>().Returns(siRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.PosOpeningEntry, Guid>>().Returns(openRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.PosClosingEntry, Guid>>().Returns(closeRepo);

        var service = new DocumentConnectionsAppService { LazyServiceProvider = lazy };

        (await service.GetConnectionsAsync("ExchangeRateRevaluation", errId))
            .Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ShouldContain("Journal Entry");
        (await service.GetConnectionsAsync("ProcessDeferredAccounting", pdaId))
            .Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ShouldContain("Journal Entry");
        (await service.GetConnectionsAsync("StockReconciliation", srId))
            .Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ShouldContain("Journal Entry");
        var unrecConn = await service.GetConnectionsAsync("UnreconcilePayment", unrec.Id);
        unrecConn.Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ShouldContain("Payment Entry");
        unrecConn.Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ShouldContain("Sales Invoice");
        (await service.GetConnectionsAsync("PosOpeningEntry", opening.Id))
            .Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ShouldContain("POS Closing Entry");
        var closeConn = await service.GetConnectionsAsync("PosClosingEntry", closing.Id);
        closeConn.Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ShouldContain("POS Opening Entry");
        closeConn.Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ShouldContain("Sales Invoice");
    }

    [Fact]
    public async Task ItemStandardCostAppService_SubmitAndCancel_EnforcesCompanyScopedSleAndStockFrozenPeriod()
    {
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var effectiveDate = new DateTime(2026, 3, 15);
        var entity = new ItemStandardCost(Guid.NewGuid(), companyId, itemId, 25m, effectiveDate);

        var iscRepo = Substitute.For<IRepository<ItemStandardCost, Guid>>();
        iscRepo.GetAsync(entity.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(entity);
        iscRepo.GetQueryableAsync().Returns(new[] { entity }.AsQueryable());

        // SLE from another company after effectiveDate must be ignored, while same-company active SLE blocks submit
        var otherCoSle = new StockLedgerEntry(
            Guid.NewGuid(), Guid.NewGuid(), itemId, Guid.NewGuid(),
            new DateTime(2026, 3, 20), 5m, 20m, 5m, 100m);
        var sameCoCancelledSle = new StockLedgerEntry(
            Guid.NewGuid(), companyId, itemId, Guid.NewGuid(),
            new DateTime(2026, 3, 21), 5m, 20m, 5m, 100m)
        { IsCancelled = true };
        var sles = new List<StockLedgerEntry> { otherCoSle, sameCoCancelledSle };
        var sleRepo = Substitute.For<IRepository<StockLedgerEntry, Guid>>();
        sleRepo.GetQueryableAsync().Returns(_ => sles.AsQueryable());

        var company = new Company(companyId, "ISC Co")
        {
            StockFrozenUpto = new DateTime(2026, 3, 31),
        };
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.FindAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);
        companyRepo.GetAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);

        var service = new ItemStandardCostAppService(
            iscRepo,
            sleRepo,
            Substitute.For<IRepository<Item, Guid>>(),
            companyRepo,
            null!,
            null!);

        // 1. Frozen stock date blocks SubmitAsync (while otherCoSle & cancelled SLE are ignored)
        var frozenEx = await Should.ThrowAsync<BusinessException>(() => service.SubmitAsync(entity.Id));
        frozenEx.Code.ShouldBe(MyERPDomainErrorCodes.StockFrozenPeriod);

        // 2. Unfreeze stock, add same-company active SLE after effectiveDate -> SubmitAsync blocks backdated standard cost
        company.StockFrozenUpto = null;
        sles.Add(new StockLedgerEntry(
            Guid.NewGuid(), companyId, itemId, Guid.NewGuid(),
            new DateTime(2026, 3, 22), 2m, 20m, 2m, 40m));
        var sleEx = await Should.ThrowAsync<BusinessException>(() => service.SubmitAsync(entity.Id));
        sleEx.Code.ShouldNotBeNull();
    }

    [Fact]
    public async Task BankReconciliationAppService_ReconcileAsync_BlocksClearanceDateBeforeVoucherPostingDate()
    {
        var companyId = Guid.NewGuid();
        var bankAccountId = Guid.NewGuid();
        var tx = new BankTransaction(
            Guid.NewGuid(), companyId, bankAccountId,
            new DateTime(2026, 4, 1), "Early bank line", 500m);

        var pe = new PaymentEntry(
            Guid.NewGuid(), companyId, MyERP.Accounting.PaymentType.Receive,
            new DateTime(2026, 4, 5), 500m, Guid.NewGuid(), bankAccountId);
        pe.Submit();
        pe.Post();

        var txRepo = Substitute.For<IRepository<BankTransaction, Guid>>();
        txRepo.GetAsync(tx.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(tx);
        txRepo.GetQueryableAsync().Returns(new[] { tx }.AsQueryable());
        var peRepo = Substitute.For<IRepository<PaymentEntry, Guid>>();
        peRepo.GetAsync(pe.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(pe);

        var auth = Substitute.For<IAbpAuthorizationService>();
        auth.AuthorizeAsync(Arg.Any<System.Security.Claims.ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(Microsoft.AspNetCore.Authorization.AuthorizationResult.Success());
        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<Microsoft.AspNetCore.Authorization.IAuthorizationService>().Returns(auth);
        lazy.LazyGetRequiredService<IAbpAuthorizationService>().Returns(auth);
        lazy.LazyGetService<Microsoft.AspNetCore.Authorization.IAuthorizationService>(Arg.Any<Func<IServiceProvider, object>>()).Returns(auth);
        lazy.LazyGetService<IAbpAuthorizationService>(Arg.Any<Func<IServiceProvider, object>>()).Returns(auth);

        var service = new MyERP.Accounting.BankReconciliationAppService(
            txRepo,
            peRepo,
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            Substitute.For<IRepository<BankAccount, Guid>>(),
            null!,
            null!)
        { LazyServiceProvider = lazy };

        var ex = await Should.ThrowAsync<BusinessException>(() => service.ReconcileAsync(
            new MyERP.Accounting.ReconcileBankTransactionDto
            {
                TransactionId = tx.Id,
                PaymentEntryId = pe.Id,
            }));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Clearance date");
    }

    [Fact]
    public async Task DocumentConnectionsAppService_ReturnsConnectionsForBatch6OperationalDoctypes()
    {
        var companyId = Guid.NewGuid();
        var lazy = Substitute.For<IAbpLazyServiceProvider>();

        var customer = new MyERP.Sales.Entities.Customer(Guid.NewGuid(), companyId, "Batch6 Customer");
        var item = new Item(Guid.NewGuid(), companyId, "ITM-600", "Pump", ItemType.Goods);
        var warehouse = new Warehouse(Guid.NewGuid(), companyId, "Main Store");

        var bankGlId = Guid.NewGuid();
        var bankAcct = new BankAccount(Guid.NewGuid(), companyId, "CIMB Ops", bankGlId, "CIMB");
        var pe = new PaymentEntry(Guid.NewGuid(), companyId, MyERP.Accounting.PaymentType.Pay, DateTime.Today, 150m, bankGlId, Guid.NewGuid())
        { PaymentNumber = "PE-600" };

        var so = new MyERP.Sales.Entities.SalesOrder(Guid.NewGuid(), companyId, customer.Id, "SO-600", DateTime.Today);
        var sre = new StockReservationEntry(Guid.NewGuid(), companyId, item.Id, warehouse.Id, "SalesOrder", so.Id, 5m, 10m);

        var visit = new MyERP.Maintenance.Entities.MaintenanceVisit(Guid.NewGuid(), companyId, DateTime.Today, "Scheduled")
        { CustomerId = customer.Id };
        var issue = new MyERP.Support.Entities.Issue(Guid.NewGuid(), companyId, "Motor noise")
        { CustomerId = customer.Id };

        var dn = new MyERP.Sales.Entities.DeliveryNote(Guid.NewGuid(), companyId, customer.Id, warehouse.Id, "DN-600", DateTime.Today);
        var ship = new MyERP.Sales.Entities.Shipment(Guid.NewGuid(), companyId, "SHP-600")
        { DeliveryToType = "Customer", DeliveryToId = customer.Id };
        ship.AddDeliveryNote(Guid.NewGuid(), dn.Id, dn.DeliveryNumber, 200m);

        var batch = new Batch(Guid.NewGuid(), item.Id, "BATCH-600");
        var pr = new PurchaseReceipt(Guid.NewGuid(), companyId, Guid.NewGuid(), warehouse.Id, "PR-600", DateTime.Today);
        var batchSle = new StockLedgerEntry(Guid.NewGuid(), companyId, item.Id, warehouse.Id, DateTime.Today, TimeSpan.Zero, 10m, 5m, 10m, 50m, "PurchaseReceipt", pr.Id)
        { BatchId = batch.Id };

        var baRepo = Substitute.For<IRepository<BankAccount, Guid>>();
        baRepo.FindAsync(bankAcct.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(bankAcct);
        var peRepo = Substitute.For<IRepository<PaymentEntry, Guid>>();
        peRepo.GetQueryableAsync().Returns(new[] { pe }.AsQueryable());
        var poOrderRepo = Substitute.For<IRepository<PaymentOrder, Guid>>();
        poOrderRepo.GetQueryableAsync().Returns(Array.Empty<PaymentOrder>().AsQueryable());
        var prReqRepo = Substitute.For<IRepository<PaymentRequest, Guid>>();
        prReqRepo.GetQueryableAsync().Returns(Array.Empty<PaymentRequest>().AsQueryable());

        var sreRepo = Substitute.For<IRepository<StockReservationEntry, Guid>>();
        sreRepo.FindAsync(sre.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(sre);
        var soRepo = Substitute.For<IRepository<MyERP.Sales.Entities.SalesOrder, Guid>>();
        soRepo.FindAsync(so.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(so);
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.FindAsync(item.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(item);
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.FindAsync(warehouse.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(warehouse);

        var visitRepo = Substitute.For<IRepository<MyERP.Maintenance.Entities.MaintenanceVisit, Guid>>();
        visitRepo.FindAsync(visit.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(visit);
        var issueRepo = Substitute.For<IRepository<MyERP.Support.Entities.Issue, Guid>>();
        issueRepo.FindAsync(issue.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(issue);
        var custRepo = Substitute.For<IRepository<MyERP.Sales.Entities.Customer, Guid>>();
        custRepo.FindAsync(customer.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(customer);
        var wcRepo = Substitute.For<IRepository<MyERP.Maintenance.Entities.WarrantyClaim, Guid>>();
        wcRepo.GetQueryableAsync().Returns(Array.Empty<MyERP.Maintenance.Entities.WarrantyClaim>().AsQueryable());

        var shipRepo = Substitute.For<IRepository<MyERP.Sales.Entities.Shipment, Guid>>();
        shipRepo.WithDetailsAsync(Arg.Any<Expression<Func<MyERP.Sales.Entities.Shipment, object>>[]>()).Returns(new[] { ship }.AsQueryable());
        var dnRepo = Substitute.For<IRepository<MyERP.Sales.Entities.DeliveryNote, Guid>>();
        dnRepo.GetQueryableAsync().Returns(new[] { dn }.AsQueryable());

        var batchRepo = Substitute.For<IRepository<Batch, Guid>>();
        batchRepo.FindAsync(batch.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(batch);
        var sleRepo = Substitute.For<IRepository<StockLedgerEntry, Guid>>();
        sleRepo.GetQueryableAsync().Returns(new[] { batchSle }.AsQueryable());
        var precRepo = Substitute.For<IRepository<PurchaseReceipt, Guid>>();
        precRepo.GetQueryableAsync().Returns(new[] { pr }.AsQueryable());

        lazy.LazyGetRequiredService<IRepository<BankAccount, Guid>>().Returns(baRepo);
        lazy.LazyGetRequiredService<IRepository<PaymentEntry, Guid>>().Returns(peRepo);
        lazy.LazyGetRequiredService<IRepository<PaymentOrder, Guid>>().Returns(poOrderRepo);
        lazy.LazyGetRequiredService<IRepository<PaymentRequest, Guid>>().Returns(prReqRepo);
        lazy.LazyGetRequiredService<IRepository<StockReservationEntry, Guid>>().Returns(sreRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.SalesOrder, Guid>>().Returns(soRepo);
        lazy.LazyGetRequiredService<IRepository<Item, Guid>>().Returns(itemRepo);
        lazy.LazyGetRequiredService<IRepository<Warehouse, Guid>>().Returns(whRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Maintenance.Entities.MaintenanceVisit, Guid>>().Returns(visitRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Support.Entities.Issue, Guid>>().Returns(issueRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.Customer, Guid>>().Returns(custRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Maintenance.Entities.WarrantyClaim, Guid>>().Returns(wcRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.Shipment, Guid>>().Returns(shipRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.DeliveryNote, Guid>>().Returns(dnRepo);
        lazy.LazyGetRequiredService<IRepository<Batch, Guid>>().Returns(batchRepo);
        lazy.LazyGetRequiredService<IRepository<StockLedgerEntry, Guid>>().Returns(sleRepo);
        lazy.LazyGetRequiredService<IRepository<PurchaseReceipt, Guid>>().Returns(precRepo);

        var service = new DocumentConnectionsAppService { LazyServiceProvider = lazy };

        (await service.GetConnectionsAsync("BankAccount", bankAcct.Id))
            .Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ShouldContain("Payment Entry");
        (await service.GetConnectionsAsync("StockReservationEntry", sre.Id))
            .Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ShouldContain("Sales Order");
        (await service.GetConnectionsAsync("MaintenanceVisit", visit.Id))
            .Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ShouldContain("Customer");
        (await service.GetConnectionsAsync("Issue", issue.Id))
            .Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ShouldContain("Customer");
        (await service.GetConnectionsAsync("Shipment", ship.Id))
            .Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ShouldContain("Delivery Note");
        var batchConn = await service.GetConnectionsAsync("Batch", batch.Id);
        batchConn.Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ShouldContain("Item");
        batchConn.Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ShouldContain("Purchase Receipt");
    }

    [Fact]
    public async Task BudgetAppService_SubmitAsync_BlocksDuplicateActiveBudgetAndClosedFiscalYear()
    {
        var companyId = Guid.NewGuid();
        var fyId = Guid.NewGuid();
        var ccId = Guid.NewGuid();
        var expenseAccId = Guid.NewGuid();

        var existing = new Budget(Guid.NewGuid(), companyId, fyId, "CostCenter", ccId) { BudgetAgainstName = "Ops" };
        existing.AddAccount(expenseAccId, 50000m, "Rent");
        existing.Submit();

        var draft = new Budget(Guid.NewGuid(), companyId, fyId, "CostCenter", ccId) { BudgetAgainstName = "Ops" };
        draft.AddAccount(expenseAccId, 20000m, "Rent");

        var fy = new FiscalYear(fyId, companyId, "FY2026", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31)) { IsClosed = true };

        var budgetRepo = Substitute.For<IRepository<Budget, Guid>>();
        budgetRepo.WithDetailsAsync().Returns(new[] { existing, draft }.AsQueryable());
        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.FindAsync(fyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(fy);

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IRepository<FiscalYear, Guid>>().Returns(fyRepo);

        var service = new MyERP.Accounting.BudgetAppService(budgetRepo) { LazyServiceProvider = lazy };

        // 1. Closed fiscal year blocks submit
        var fyEx = await Should.ThrowAsync<BusinessException>(() => service.SubmitAsync(draft.Id));
        fyEx.Code.ShouldBe(MyERPDomainErrorCodes.FiscalYearClosed);

        // 2. Reopen FY -> duplicate active budget with overlapping account blocks submit
        fy.IsClosed = false;
        var dupEx = await Should.ThrowAsync<BusinessException>(() => service.SubmitAsync(draft.Id));
        dupEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
    }

    [Fact]
    public async Task EInvoiceService_CancelAsync_RejectsReasonOver300Chars()
    {
        var svc = new EInvoiceService(
            Substitute.For<ILhdnApiClient>(),
            Substitute.For<IRepository<MyERP.EInvoice.Entities.EInvoiceSubmission, Guid>>(),
            Substitute.For<IRepository<MyERP.EInvoice.Entities.LhdnSuccessLog, Guid>>());

        var longReason = new string('A', 301);
        var ex = await Should.ThrowAsync<BusinessException>(() => svc.CancelAsync(
            Guid.NewGuid(), longReason, "token", MyERP.EInvoice.LhdnEnvironment.Sandbox));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.EInvoiceCancellationFailed);
        (ex.Data["reason"]?.ToString() ?? string.Empty).ShouldContain("300");
    }

    [Fact]
    public async Task AssetMovementAppService_CancelAsync_BlocksDisposedAsset()
    {
        var companyId = Guid.NewGuid();
        var asset = new MyERP.Assets.Entities.Asset(
            Guid.NewGuid(), companyId, "AST-MOV-1", "Forklift", new DateTime(2025, 1, 1), 15000m);
        asset.Submit();
        asset.Sell(new DateTime(2026, 5, 1), 12000m);

        var movement = new MyERP.Assets.Entities.AssetMovement(
            Guid.NewGuid(), "AM-001", companyId, MyERP.Assets.AssetMovementPurpose.Transfer, new DateTime(2026, 3, 1));
        movement.AddItem(Guid.NewGuid(), asset.Id, asset.AssetName, "WH-A", "WH-B", null, null);
        movement.Submit();

        var movRepo = Substitute.For<IRepository<MyERP.Assets.Entities.AssetMovement, Guid>>();
        movRepo.WithDetailsAsync(Arg.Any<Expression<Func<MyERP.Assets.Entities.AssetMovement, object>>[]>())
            .Returns(new[] { movement }.AsQueryable());
        var assetRepo = Substitute.For<IRepository<MyERP.Assets.Entities.Asset, Guid>>();
        assetRepo.FindAsync(asset.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(asset);

        var asyncExecuter = Substitute.For<Volo.Abp.Linq.IAsyncQueryableExecuter>();
        asyncExecuter.FirstOrDefaultAsync(
                Arg.Any<IQueryable<MyERP.Assets.Entities.AssetMovement>>(),
                Arg.Any<Expression<Func<MyERP.Assets.Entities.AssetMovement, bool>>>(),
                Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(
                ci.ArgAt<IQueryable<MyERP.Assets.Entities.AssetMovement>>(0)
                    .FirstOrDefault(ci.ArgAt<Expression<Func<MyERP.Assets.Entities.AssetMovement, bool>>>(1).Compile())));
        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<Volo.Abp.Linq.IAsyncQueryableExecuter>().Returns(asyncExecuter);
        lazy.LazyGetService<Volo.Abp.Linq.IAsyncQueryableExecuter>(Arg.Any<Func<IServiceProvider, object>>()).Returns(asyncExecuter);

        var service = new MyERP.Assets.AssetMovementAppService(
            movRepo,
            assetRepo,
            Substitute.For<IRepository<MyERP.Assets.Entities.AssetActivity, Guid>>(),
            Substitute.For<IRepository<MyERP.Assets.Entities.Location, Guid>>(),
            Substitute.For<IRepository<Employee, Guid>>(),
            new AssetMovementMapper())
        { LazyServiceProvider = lazy };

        var ex = await Should.ThrowAsync<BusinessException>(() => service.CancelAsync(movement.Id));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);
    }

    [Fact]
    public async Task DocumentConnectionsAppService_ReturnsConnectionsForBatch7Doctypes()
    {
        var companyId = Guid.NewGuid();
        var lazy = Substitute.For<IAbpLazyServiceProvider>();

        var customer = new MyERP.Sales.Entities.Customer(Guid.NewGuid(), companyId, "Batch7 Customer");
        var supplier = new Supplier(Guid.NewGuid(), companyId, "Batch7 Supplier");
        var item = new Item(Guid.NewGuid(), companyId, "ITM-700", "Motor", ItemType.Goods);
        var wh = new Warehouse(Guid.NewGuid(), companyId, "WH-700");
        var bom = new BillOfMaterials(Guid.NewGuid(), companyId, "BOM-700", item.Id);
        var sn = new SerialNo(Guid.NewGuid(), item.Id, "SN-700", companyId, wh.Id) { CustomerId = customer.Id };
        var bg = new BankGuarantee(Guid.NewGuid(), companyId, MyERP.Accounting.BankGuaranteeType.Receiving, 5000m, DateTime.Today, 90, customerId: customer.Id);
        var proj = new MyERP.Projects.Entities.Project(Guid.NewGuid(), companyId, "PRJ-700", "Site Build");
        var budget = new Budget(Guid.NewGuid(), companyId, Guid.NewGuid(), "Project", proj.Id);
        var userId = Guid.NewGuid();
        var cc = new CashierClosing(Guid.NewGuid(), "CC-700", userId, "Cashier", DateTime.Today, TimeSpan.FromHours(9), TimeSpan.FromHours(17));
        var posClose = new MyERP.Sales.Entities.PosClosingEntry(Guid.NewGuid(), companyId, Guid.NewGuid(), Guid.NewGuid(), userId, postingDate: DateTime.Today);
        var so = new MyERP.Sales.Entities.SalesOrder(Guid.NewGuid(), companyId, customer.Id, "SO-700", DateTime.Today);
        var scio = new SubcontractingInwardOrder(Guid.NewGuid(), companyId, "SCIO-700", DateTime.Today, supplier.Id)
        { SalesOrderId = so.Id };

        var bomRepo = Substitute.For<IRepository<BillOfMaterials, Guid>>();
        bomRepo.GetQueryableAsync().Returns(new[] { bom }.AsQueryable());
        var woRepo = Substitute.For<IRepository<WorkOrder, Guid>>();
        woRepo.GetQueryableAsync().Returns(Array.Empty<WorkOrder>().AsQueryable());
        var batchRepo = Substitute.For<IRepository<Batch, Guid>>();
        batchRepo.GetQueryableAsync().Returns(Array.Empty<Batch>().AsQueryable());
        var snRepo = Substitute.For<IRepository<SerialNo, Guid>>();
        snRepo.GetQueryableAsync().Returns(new[] { sn }.AsQueryable());
        snRepo.FindAsync(sn.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(sn);
        var qiRepo = Substitute.For<IRepository<QualityInspection, Guid>>();
        qiRepo.GetQueryableAsync().Returns(Array.Empty<QualityInspection>().AsQueryable());
        var sreRepo = Substitute.For<IRepository<StockReservationEntry, Guid>>();
        sreRepo.GetQueryableAsync().Returns(Array.Empty<StockReservationEntry>().AsQueryable());
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.FindAsync(item.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(item);
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.FindAsync(wh.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(wh);
        var custRepo = Substitute.For<IRepository<MyERP.Sales.Entities.Customer, Guid>>();
        custRepo.FindAsync(customer.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(customer);
        var supRepo = Substitute.For<IRepository<Supplier, Guid>>();
        supRepo.FindAsync(supplier.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(supplier);
        var wcRepo = Substitute.For<IRepository<MyERP.Maintenance.Entities.WarrantyClaim, Guid>>();
        wcRepo.GetQueryableAsync().Returns(Array.Empty<MyERP.Maintenance.Entities.WarrantyClaim>().AsQueryable());
        var msRepo = Substitute.For<IRepository<MyERP.Maintenance.Entities.MaintenanceSchedule, Guid>>();
        msRepo.GetQueryableAsync().Returns(Array.Empty<MyERP.Maintenance.Entities.MaintenanceSchedule>().AsQueryable());
        var bgRepo = Substitute.For<IRepository<BankGuarantee, Guid>>();
        bgRepo.FindAsync(bg.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(bg);
        var budgetRepo = Substitute.For<IRepository<Budget, Guid>>();
        budgetRepo.FindAsync(budget.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(budget);
        var projRepo = Substitute.For<IRepository<MyERP.Projects.Entities.Project, Guid>>();
        projRepo.FindAsync(proj.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(proj);
        var ccRepo = Substitute.For<IRepository<CashierClosing, Guid>>();
        ccRepo.FindAsync(cc.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(cc);
        var closeRepo = Substitute.For<IRepository<MyERP.Sales.Entities.PosClosingEntry, Guid>>();
        closeRepo.GetQueryableAsync().Returns(new[] { posClose }.AsQueryable());
        var scioRepo = Substitute.For<IRepository<SubcontractingInwardOrder, Guid>>();
        scioRepo.FindAsync(scio.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(scio);
        var soRepo = Substitute.For<IRepository<MyERP.Sales.Entities.SalesOrder, Guid>>();
        soRepo.FindAsync(so.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(so);

        lazy.LazyGetRequiredService<IRepository<BillOfMaterials, Guid>>().Returns(bomRepo);
        lazy.LazyGetRequiredService<IRepository<WorkOrder, Guid>>().Returns(woRepo);
        lazy.LazyGetRequiredService<IRepository<Batch, Guid>>().Returns(batchRepo);
        lazy.LazyGetRequiredService<IRepository<SerialNo, Guid>>().Returns(snRepo);
        lazy.LazyGetRequiredService<IRepository<QualityInspection, Guid>>().Returns(qiRepo);
        lazy.LazyGetRequiredService<IRepository<StockReservationEntry, Guid>>().Returns(sreRepo);
        lazy.LazyGetRequiredService<IRepository<Item, Guid>>().Returns(itemRepo);
        lazy.LazyGetRequiredService<IRepository<Warehouse, Guid>>().Returns(whRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.Customer, Guid>>().Returns(custRepo);
        lazy.LazyGetRequiredService<IRepository<Supplier, Guid>>().Returns(supRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Maintenance.Entities.WarrantyClaim, Guid>>().Returns(wcRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Maintenance.Entities.MaintenanceSchedule, Guid>>().Returns(msRepo);
        lazy.LazyGetRequiredService<IRepository<BankGuarantee, Guid>>().Returns(bgRepo);
        lazy.LazyGetRequiredService<IRepository<Budget, Guid>>().Returns(budgetRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Projects.Entities.Project, Guid>>().Returns(projRepo);
        lazy.LazyGetRequiredService<IRepository<CashierClosing, Guid>>().Returns(ccRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.PosClosingEntry, Guid>>().Returns(closeRepo);
        lazy.LazyGetRequiredService<IRepository<SubcontractingInwardOrder, Guid>>().Returns(scioRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.SalesOrder, Guid>>().Returns(soRepo);

        var service = new DocumentConnectionsAppService { LazyServiceProvider = lazy };

        (await service.GetConnectionsAsync("Item", item.Id))
            .Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ShouldContain("BOM");
        (await service.GetConnectionsAsync("SerialNo", sn.Id))
            .Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ShouldContain("Item");
        (await service.GetConnectionsAsync("BankGuarantee", bg.Id))
            .Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ShouldContain("Customer");
        (await service.GetConnectionsAsync("Budget", budget.Id))
            .Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ShouldContain("Project");
        (await service.GetConnectionsAsync("CashierClosing", cc.Id))
            .Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ShouldContain("POS Closing Entry");
        (await service.GetConnectionsAsync("SubcontractingInwardOrder", scio.Id))
            .Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ShouldContain("Sales Order");
    }

    [Fact]
    public async Task EInvoiceConsolidationService_BlocksRejectedEmptyAndEInvoiceOnlyDocuments()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();

        var normal = new MyERP.Sales.Entities.SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-800-A", DateTime.Today);
        normal.AddItem(Guid.NewGuid(), "Widget", 1m, 100m, 0m);
        normal.Submit();

        var emptyInv = new MyERP.Sales.Entities.SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-800-EMPTY", DateTime.Today);
        var eInvOnly = new MyERP.Sales.Entities.SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-800-ONLY", DateTime.Today);
        eInvOnly.AddItem(Guid.NewGuid(), "Split Item", 1m, 100m, 0m);
        eInvOnly.SubmitAsEInvoiceOnly();

        var invoices = new[] { normal, emptyInv, eInvOnly };
        var siRepo = Substitute.For<IRepository<MyERP.Sales.Entities.SalesInvoice, Guid>>();
        siRepo.WithDetailsAsync(Arg.Any<Expression<Func<MyERP.Sales.Entities.SalesInvoice, object>>[]>())
            .Returns(invoices.AsQueryable());
        var consolRepo = Substitute.For<IRepository<MyERP.EInvoice.Entities.EInvoiceConsolidation, Guid>>();
        consolRepo.GetListAsync(Arg.Any<Expression<Func<MyERP.EInvoice.Entities.EInvoiceConsolidation, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new List<MyERP.EInvoice.Entities.EInvoiceConsolidation>());
        var custRepo = Substitute.For<IRepository<MyERP.Sales.Entities.Customer, Guid>>();
        custRepo.GetQueryableAsync().Returns(Array.Empty<MyERP.Sales.Entities.Customer>().AsQueryable());

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var svc = new EInvoiceConsolidationService(
            siRepo, consolRepo, custRepo, guidGen, Substitute.For<IDocumentNumberGenerator>());

        // 1. Empty-items invoice rejected
        var emptyEx = await Should.ThrowAsync<BusinessException>(() =>
            svc.ConsolidateInvoicesAsync(new List<Guid> { normal.Id, emptyInv.Id }, companyId));
        emptyEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // 2. E-Invoice-only split document rejected from re-consolidation
        var onlyEx = await Should.ThrowAsync<BusinessException>(() =>
            svc.ConsolidateInvoicesAsync(new List<Guid> { normal.Id, eInvOnly.Id }, companyId));
        onlyEx.Code.ShouldBe(MyERPDomainErrorCodes.EInvoiceConsolidationAlreadyConsolidated);
    }

    [Fact]
    public async Task CashierClosingAppService_SubmitAsync_BlocksOverlappingSubmittedShift()
    {
        var userId = Guid.NewGuid();
        var shiftDate = new DateTime(2026, 6, 15);
        var existing = new CashierClosing(
            Guid.NewGuid(), "POS-CLO-1", userId, "Cashier", shiftDate,
            TimeSpan.FromHours(9), TimeSpan.FromHours(17));
        existing.Submit();

        var overlapping = new CashierClosing(
            Guid.NewGuid(), "POS-CLO-2", userId, "Cashier", shiftDate,
            TimeSpan.FromHours(14), TimeSpan.FromHours(20));

        var repo = Substitute.For<IRepository<CashierClosing, Guid>>();
        repo.GetAsync(overlapping.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(overlapping);
        repo.GetQueryableAsync().Returns(new[] { existing, overlapping }.AsQueryable());

        var asyncExecuter = Substitute.For<Volo.Abp.Linq.IAsyncQueryableExecuter>();
        asyncExecuter.ToListAsync(Arg.Any<IQueryable<CashierClosing>>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.ArgAt<IQueryable<CashierClosing>>(0).ToList()));
        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<Volo.Abp.Linq.IAsyncQueryableExecuter>().Returns(asyncExecuter);
        lazy.LazyGetService<Volo.Abp.Linq.IAsyncQueryableExecuter>(Arg.Any<Func<IServiceProvider, object>>()).Returns(asyncExecuter);

        var svc = new MyERP.Accounting.CashierClosingAppService(
            repo, Substitute.For<IRepository<MyERP.Sales.Entities.SalesInvoice, Guid>>())
        { LazyServiceProvider = lazy };

        var ex = await Should.ThrowAsync<BusinessException>(() => svc.SubmitAsync(overlapping.Id));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("overlaps");
    }

    [Fact]
    public async Task CostCenterAllocationAppService_GetListAsync_AppliesStatusAndDateRangeFilters()
    {
        var companyId = Guid.NewGuid();
        var activeEarly = new CostCenterAllocation(Guid.NewGuid(), companyId, Guid.NewGuid(), new DateTime(2026, 1, 1))
        { IsActive = true };
        var inactiveMid = new CostCenterAllocation(Guid.NewGuid(), companyId, Guid.NewGuid(), new DateTime(2026, 6, 1))
        { IsActive = false };
        var activeLate = new CostCenterAllocation(Guid.NewGuid(), companyId, Guid.NewGuid(), new DateTime(2026, 11, 1))
        { IsActive = true };

        var repo = Substitute.For<IRepository<CostCenterAllocation, Guid>>();
        repo.GetQueryableAsync().Returns(new[] { activeEarly, inactiveMid, activeLate }.AsQueryable());

        var svc = new MyERP.Accounting.CostCenterAllocationAppService(repo, null!);

        var inactiveResult = await svc.GetListAsync(new MyERP.Shared.CompanyFilteredPagedRequestDto
        {
            CompanyId = companyId,
            Status = "Inactive",
        });
        inactiveResult.TotalCount.ShouldBe(1);
        inactiveResult.Items.Single().Id.ShouldBe(inactiveMid.Id);

        var rangeResult = await svc.GetListAsync(new MyERP.Shared.CompanyFilteredPagedRequestDto
        {
            CompanyId = companyId,
            Status = "Active",
            FromDate = new DateTime(2026, 5, 1),
            ToDate = new DateTime(2026, 12, 31),
        });
        rangeResult.TotalCount.ShouldBe(1);
        rangeResult.Items.Single().Id.ShouldBe(activeLate.Id);
    }

    [Fact]
    public async Task DocumentConnectionsAppService_ReturnsConnectionsForBatch8WorkstationProspectAndLeave()
    {
        var companyId = Guid.NewGuid();
        var lazy = Substitute.For<IAbpLazyServiceProvider>();

        var wsId = Guid.NewGuid();
        var jc = new JobCard(Guid.NewGuid(), companyId, Guid.NewGuid(), Guid.NewGuid(), 5m, 1) { WorkstationId = wsId };
        var bom = new BillOfMaterials(Guid.NewGuid(), companyId, "BOM-800", Guid.NewGuid());
        bom.AddOperation(new BomOperation(Guid.NewGuid(), bom.Id, Guid.NewGuid(), 1, 10m, workstationId: wsId));

        var lead = new MyERP.CRM.Entities.Lead(Guid.NewGuid(), companyId, "LD-800", "Siti");
        var prospect = new MyERP.CRM.Entities.Prospect(Guid.NewGuid(), companyId, "Acme Holdings");
        prospect.AddLead(Guid.NewGuid(), lead.Id);

        var emp = new Employee(Guid.NewGuid(), companyId, "EMP-800", "Hafiz");
        var leave = new LeaveApplication(Guid.NewGuid(), companyId, emp.Id, Guid.NewGuid(), DateTime.Today, DateTime.Today.AddDays(1), 2m);

        var jcRepo = Substitute.For<IRepository<JobCard, Guid>>();
        jcRepo.GetQueryableAsync().Returns(new[] { jc }.AsQueryable());
        var bomRepo = Substitute.For<IRepository<BillOfMaterials, Guid>>();
        bomRepo.GetQueryableAsync().Returns(new[] { bom }.AsQueryable());
        var prospectRepo = Substitute.For<IRepository<MyERP.CRM.Entities.Prospect, Guid>>();
        prospectRepo.WithDetailsAsync(Arg.Any<Expression<Func<MyERP.CRM.Entities.Prospect, object>>[]>())
            .Returns(new[] { prospect }.AsQueryable());
        var leadRepo = Substitute.For<IRepository<MyERP.CRM.Entities.Lead, Guid>>();
        leadRepo.GetQueryableAsync().Returns(new[] { lead }.AsQueryable());
        var leaveRepo = Substitute.For<IRepository<LeaveApplication, Guid>>();
        leaveRepo.FindAsync(leave.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(leave);
        var empRepo = Substitute.For<IRepository<Employee, Guid>>();
        empRepo.FindAsync(emp.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(emp);

        lazy.LazyGetRequiredService<IRepository<JobCard, Guid>>().Returns(jcRepo);
        lazy.LazyGetRequiredService<IRepository<BillOfMaterials, Guid>>().Returns(bomRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.CRM.Entities.Prospect, Guid>>().Returns(prospectRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.CRM.Entities.Lead, Guid>>().Returns(leadRepo);
        lazy.LazyGetRequiredService<IRepository<LeaveApplication, Guid>>().Returns(leaveRepo);
        lazy.LazyGetRequiredService<IRepository<Employee, Guid>>().Returns(empRepo);

        var service = new DocumentConnectionsAppService { LazyServiceProvider = lazy };

        var wsConn = await service.GetConnectionsAsync("Workstation", wsId);
        wsConn.Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ShouldContain("Job Card");
        wsConn.Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ShouldContain("BOM");
        (await service.GetConnectionsAsync("Prospect", prospect.Id))
            .Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ShouldContain("Lead");
        (await service.GetConnectionsAsync("LeaveApplication", leave.Id))
            .Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ShouldContain("Employee");
    }

    [Fact]
    public async Task EInvoiceAppService_GetConsolidationCandidatesAsync_ExcludesItemlessInvoices()
    {
        var companyId = Guid.NewGuid();
        var custId = Guid.NewGuid();
        var today = new DateTime(2026, 6, 15);

        var withItem = new MyERP.Sales.Entities.SalesInvoice(Guid.NewGuid(), companyId, custId, "SI-CONS-ITEM", today);
        withItem.AddItem(Guid.NewGuid(), "Widget", 1m, 500m, 0m);
        withItem.Submit();
        withItem.Post();

        var itemless = new MyERP.Sales.Entities.SalesInvoice(Guid.NewGuid(), companyId, custId, "SI-CONS-EMPTY", today);
        typeof(MyERP.Sales.Entities.SalesInvoice).GetProperty(nameof(MyERP.Sales.Entities.SalesInvoice.Status))!
            .SetValue(itemless, MyERP.Core.DocumentStatus.Posted);

        var siRepo = Substitute.For<IRepository<MyERP.Sales.Entities.SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(new[] { withItem, itemless }.AsQueryable());
        var custRepo = Substitute.For<IRepository<MyERP.Sales.Entities.Customer, Guid>>();
        custRepo.GetQueryableAsync().Returns(Array.Empty<MyERP.Sales.Entities.Customer>().AsQueryable());
        var consolRepo = Substitute.For<IRepository<MyERP.EInvoice.Entities.EInvoiceConsolidation, Guid>>();
        consolRepo.GetQueryableAsync().Returns(Array.Empty<MyERP.EInvoice.Entities.EInvoiceConsolidation>().AsQueryable());

        var asyncExec = Substitute.For<Volo.Abp.Linq.IAsyncQueryableExecuter>();
        asyncExec.ToListAsync(Arg.Any<IQueryable<MyERP.EInvoice.ConsolidationCandidateDto>>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.ArgAt<IQueryable<MyERP.EInvoice.ConsolidationCandidateDto>>(0).ToList()));
        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<Volo.Abp.Linq.IAsyncQueryableExecuter>().Returns(asyncExec);

        var svc = new MyERP.EInvoice.EInvoiceAppService(
            null!, null!, null!, null!, null!, null!,
            Substitute.For<IRepository<MyERP.EInvoice.Entities.EInvoiceSubmission, Guid>>(),
            consolRepo,
            Substitute.For<IRepository<MyERP.EInvoice.Entities.LhdnSuccessLog, Guid>>(),
            siRepo,
            Substitute.For<IRepository<MyERP.Purchasing.Entities.PurchaseInvoice, Guid>>(),
            custRepo,
            Substitute.For<IRepository<MyERP.Purchasing.Entities.Supplier, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>(),
            Substitute.For<Volo.Abp.Settings.ISettingProvider>())
        {
            LazyServiceProvider = lazy,
        };

        var candidates = await svc.GetConsolidationCandidatesAsync(new MyERP.EInvoice.GetConsolidationCandidatesInputDto
        {
            CompanyId = companyId,
            FromDate = today.AddDays(-1),
            ToDate = today,
        });

        candidates.Select(c => c.InvoiceId).ShouldBe(new[] { withItem.Id });
    }

    [Fact]
    public async Task HolidayListAppService_EnforcesYearValidationDefaultUniquenessAndDeleteGuards()
    {
        var companyId = Guid.NewGuid();
        var existingDefault = new HolidayList(Guid.NewGuid(), companyId, "MY 2026 Old", 2026) { IsDefault = true };
        var repo = Substitute.For<IRepository<HolidayList, Guid>>();
        repo.GetQueryableAsync().Returns(new[] { existingDefault }.AsQueryable());

        var shiftRepo = Substitute.For<IRepository<ShiftType, Guid>>();
        shiftRepo.GetQueryableAsync().Returns(new[]
        {
            new ShiftType(Guid.NewGuid(), companyId, "Day Shift", TimeSpan.FromHours(9), TimeSpan.FromHours(18))
            {
                HolidayListId = existingDefault.Id
            }
        }.AsQueryable());

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IRepository<ShiftType, Guid>>().Returns(shiftRepo);
        lazy.LazyGetService<IRepository<Workstation, Guid>>().Returns((IRepository<Workstation, Guid>?)null);
        lazy.LazyGetService<IRepository<MyERP.Support.Entities.ServiceLevelAgreement, Guid>>()
            .Returns((IRepository<MyERP.Support.Entities.ServiceLevelAgreement, Guid>?)null);
        lazy.LazyGetService<IRepository<MyERP.CRM.Entities.AppointmentBookingSettings, Guid>>()
            .Returns((IRepository<MyERP.CRM.Entities.AppointmentBookingSettings, Guid>?)null);
        lazy.LazyGetService<IRepository<DocumentActivityLog, Guid>>().Returns((IRepository<DocumentActivityLog, Guid>?)null);

        var svcNoLazy = new MyERP.HumanResources.HolidayListAppService(repo);

        // 1. Out-of-year holiday date rejected
        var wrongYearEx = await Should.ThrowAsync<BusinessException>(() => svcNoLazy.CreateAsync(new MyERP.HumanResources.CreateHolidayListDto
        {
            CompanyId = companyId,
            Name = "MY 2026",
            Year = 2026,
            Holidays = new[]
            {
                new MyERP.HumanResources.CreateHolidayDto { HolidayDate = new DateTime(2027, 1, 1), Description = "Next Year" }
            }
        }));
        wrongYearEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // 2. Creating new default unsets previous default for same Company+Year
        var created = await svcNoLazy.CreateAsync(new MyERP.HumanResources.CreateHolidayListDto
        {
            CompanyId = companyId,
            Name = "MY 2026 New",
            Year = 2026,
            IsDefault = true,
            Holidays = new[]
            {
                new MyERP.HumanResources.CreateHolidayDto { HolidayDate = new DateTime(2026, 8, 31), Description = "Merdeka" }
            }
        });
        created.IsDefault.ShouldBeTrue();
        existingDefault.IsDefault.ShouldBeFalse();

        // 3. Delete blocked when referenced by ShiftType
        var svcWithLazy = new MyERP.HumanResources.HolidayListAppService(repo) { LazyServiceProvider = lazy };
        var delEx = await Should.ThrowAsync<BusinessException>(() => svcWithLazy.DeleteAsync(existingDefault.Id));
        delEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (delEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Shift Types");
    }

    [Fact]
    public async Task PricingRule_ValidatesMinMaxBoundsAndCurrencyParity()
    {
        var repo = Substitute.For<IRepository<MyERP.Sales.Entities.PricingRule, Guid>>();
        var svc = new MyERP.Sales.PricingRuleAppService(repo);

        // MinQty > MaxQty rejected
        var qtyEx = await Should.ThrowAsync<BusinessException>(() => svc.CreateAsync(new MyERP.Sales.CreatePricingRuleDto
        {
            Title = "Bad Qty Range",
            ApplyOn = MyERP.Sales.PricingRuleApplyOn.TransactionTotal,
            RuleType = MyERP.Sales.PricingRuleType.Discount,
            MinQty = 20m,
            MaxQty = 10m,
        }));
        qtyEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // MinAmount > MaxAmount rejected
        var amtEx = await Should.ThrowAsync<BusinessException>(() => svc.CreateAsync(new MyERP.Sales.CreatePricingRuleDto
        {
            Title = "Bad Amount Range",
            ApplyOn = MyERP.Sales.PricingRuleApplyOn.TransactionTotal,
            RuleType = MyERP.Sales.PricingRuleType.Discount,
            MinAmount = 500m,
            MaxAmount = 200m,
        }));
        amtEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // ERPNext PR #71690: convert document amount to rule currency & skip cross-currency flat Discount Amount
        MyERP.Sales.DomainServices.PricingRuleApplicationService.GetAmountInRuleCurrency(
            amount: 100m, ruleMinAmount: 400m, ruleMaxAmount: 1000m,
            ruleCurrency: "MYR", documentCurrency: "USD", companyCurrency: "MYR", documentConversionRate: 4.5m)
            .ShouldBe(450m);
        MyERP.Sales.DomainServices.PricingRuleApplicationService.GetAmountInRuleCurrency(
            amount: 100m, ruleMinAmount: 400m, ruleMaxAmount: 1000m,
            ruleCurrency: "EUR", documentCurrency: "USD", companyCurrency: "MYR", documentConversionRate: 4.5m, crossCurrencyExchangeRate: null)
            .ShouldBeNull();
        MyERP.Sales.DomainServices.PricingRuleApplicationService.ShouldApplyFlatRuleForCurrency("Discount Amount", "MYR", "USD")
            .ShouldBeFalse();
        MyERP.Sales.DomainServices.PricingRuleApplicationService.ShouldApplyFlatRuleForCurrency("Discount Percentage", "MYR", "USD")
            .ShouldBeTrue();
    }

    [Fact]
    public async Task StockClosingAppService_SubmitAsync_BlocksAlreadyCoveredDate()
    {
        var companyId = Guid.NewGuid();
        var toDate = new DateTime(2026, 3, 31);

        var existingSubmitted = new StockClosingEntry(Guid.NewGuid(), companyId, toDate);
        existingSubmitted.AddBalance(Guid.NewGuid(), Guid.NewGuid(), 10m, 100m, 10m);
        existingSubmitted.Submit();
        var secondDraft = new StockClosingEntry(Guid.NewGuid(), companyId, toDate);
        secondDraft.AddBalance(Guid.NewGuid(), Guid.NewGuid(), 10m, 100m, 10m);

        var closingRepo = Substitute.For<IRepository<StockClosingEntry, Guid>>();
        closingRepo.GetAsync(secondDraft.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(secondDraft);
        closingRepo.GetQueryableAsync().Returns(new[] { existingSubmitted, secondDraft }.AsQueryable());

        var closingSvc = new MyERP.Inventory.DomainServices.StockClosingService(
            closingRepo,
            Substitute.For<IRepository<StockLedgerEntry, Guid>>());
        var appSvc = new MyERP.Inventory.StockClosingAppService(
            closingSvc,
            closingRepo,
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<Warehouse, Guid>>());

        var ex = await Should.ThrowAsync<BusinessException>(() => appSvc.SubmitAsync(secondDraft.Id));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.StockClosingDateAlreadyCovered);
    }

    [Fact]
    public async Task DocumentConnectionsAppService_ReturnsConnectionsForFinal9DetailDoctypes()
    {
        var companyId = Guid.NewGuid();
        var lazy = Substitute.For<IAbpLazyServiceProvider>();

        // 1. CostCenterAllocation
        var mainCc = new CostCenter(Guid.NewGuid(), companyId, "HQ");
        var childCc = new CostCenter(Guid.NewGuid(), companyId, "Retail");
        var cca = new CostCenterAllocation(Guid.NewGuid(), companyId, mainCc.Id, new DateTime(2026, 1, 1));
        cca.AddEntry(childCc.Id, 100m);

        // 2. StockClosingEntry
        var prevClosing = new StockClosingEntry(Guid.NewGuid(), companyId, new DateTime(2026, 1, 31));
        var curClosing = new StockClosingEntry(Guid.NewGuid(), companyId, new DateTime(2026, 2, 28))
        { PreviousClosingEntryId = prevClosing.Id };
        var nextClosing = new StockClosingEntry(Guid.NewGuid(), companyId, new DateTime(2026, 3, 31))
        { PreviousClosingEntryId = curClosing.Id };

        // 3. HolidayList
        var hlId = Guid.NewGuid();
        var shift = new ShiftType(Guid.NewGuid(), companyId, "Morning", TimeSpan.FromHours(8), TimeSpan.FromHours(17)) { HolidayListId = hlId };
        var ws = new Workstation(Guid.NewGuid(), companyId, "CNC-1") { HolidayListId = hlId };
        var sla = new MyERP.Support.Entities.ServiceLevelAgreement(Guid.NewGuid(), companyId, "Gold SLA", 24, 4) { HolidayListId = hlId };

        // 4. Appointment
        var lead = new MyERP.CRM.Entities.Lead(Guid.NewGuid(), companyId, "LD-900", "Farah");
        var apt = new MyERP.CRM.Entities.Appointment(Guid.NewGuid(), companyId, "Farah", DateTime.Today.AddDays(1));
        apt.LinkParty("Lead", lead.Id);

        // 5. LoyaltyProgram
        var lpId = Guid.NewGuid();
        var cust = new MyERP.Sales.Entities.Customer(Guid.NewGuid(), companyId, "Ali") { LoyaltyProgramId = lpId };
        var lpSi = new MyERP.Sales.Entities.SalesInvoice(Guid.NewGuid(), companyId, cust.Id, "SI-LP-900", DateTime.Today) { LoyaltyProgramId = lpId };

        // 6. PricingRule
        var scheme = new MyERP.Sales.Entities.PromotionalScheme(Guid.NewGuid(), companyId, "Raya Promo", MyERP.Sales.PricingRuleApplyOn.ItemCode);
        var item = new Item(Guid.NewGuid(), companyId, "ITEM-900", "Widget", ItemType.Goods);
        var pr = new MyERP.Sales.Entities.PricingRule(Guid.NewGuid(), "10% Off", MyERP.Sales.PricingRuleApplyOn.ItemCode, MyERP.Sales.PricingRuleType.Discount)
        {
            PromotionalSchemeId = scheme.Id,
            ApplyOnId = item.Id
        };
        var coupon = new MyERP.Sales.Entities.CouponCode(Guid.NewGuid(), "RAYA10", "Raya Coupon", MyERP.Sales.CouponType.Promotional, pr.Id);

        // 7. SalesPerson
        var emp = new Employee(Guid.NewGuid(), companyId, "EMP-900", "Amira");
        var parentSp = new MyERP.Sales.Entities.SalesPerson(Guid.NewGuid(), "VP Sales");
        var sp = new MyERP.Sales.Entities.SalesPerson(Guid.NewGuid(), "Amira Sales", parentSp.Id) { EmployeeId = emp.Id };
        var childSp = new MyERP.Sales.Entities.SalesPerson(Guid.NewGuid(), "Junior Rep", sp.Id);
        var spSo = new MyERP.Sales.Entities.SalesOrder(Guid.NewGuid(), companyId, cust.Id, "SO-900", DateTime.Today);
        var teamEntry = new MyERP.Sales.Entities.SalesTeamEntry(Guid.NewGuid(), sp.Id, "SalesOrder", spSo.Id, 100m, 1000m, 5m);

        // 8. ShippingRule
        var acct = new Account(Guid.NewGuid(), companyId, "5200", "Freight", MyERP.Accounting.AccountType.Expense);
        var proj = new MyERP.Projects.Entities.Project(Guid.NewGuid(), companyId, "PRJ-900", "Rollout");
        var shippingRule = new MyERP.Sales.Entities.ShippingRule(
            Guid.NewGuid(), "Flat MY", MyERP.Sales.ShippingRuleType.Selling, MyERP.Sales.ShippingCalculationMode.Fixed, acct.Id, companyId)
        {
            CostCenterId = mainCc.Id,
            ProjectId = proj.Id
        };

        // 9. BulkTransactionLog
        var bulkLog = new MyERP.Automation.Entities.BulkTransactionLog(Guid.NewGuid(), "Batch SI", DateTime.Today);
        bulkLog.AddDetail(Guid.NewGuid(), "SO-900", "SalesOrder", "SalesInvoice");

        // Wire repos
        var ccaRepo = Substitute.For<IRepository<CostCenterAllocation, Guid>>();
        ccaRepo.WithDetailsAsync(Arg.Any<Expression<Func<CostCenterAllocation, object>>[]>()).Returns(new[] { cca }.AsQueryable());
        var ccRepo = Substitute.For<IRepository<CostCenter, Guid>>();
        ccRepo.GetQueryableAsync().Returns(new[] { mainCc, childCc }.AsQueryable());
        ccRepo.FindAsync(mainCc.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(mainCc);

        var scRepo = Substitute.For<IRepository<StockClosingEntry, Guid>>();
        scRepo.FindAsync(curClosing.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(curClosing);
        scRepo.FindAsync(prevClosing.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(prevClosing);
        scRepo.GetQueryableAsync().Returns(new[] { prevClosing, curClosing, nextClosing }.AsQueryable());

        var shiftRepo = Substitute.For<IRepository<ShiftType, Guid>>();
        shiftRepo.GetQueryableAsync().Returns(new[] { shift }.AsQueryable());
        var wsRepo = Substitute.For<IRepository<Workstation, Guid>>();
        wsRepo.GetQueryableAsync().Returns(new[] { ws }.AsQueryable());
        var slaRepo = Substitute.For<IRepository<MyERP.Support.Entities.ServiceLevelAgreement, Guid>>();
        slaRepo.GetQueryableAsync().Returns(new[] { sla }.AsQueryable());

        var aptRepo = Substitute.For<IRepository<MyERP.CRM.Entities.Appointment, Guid>>();
        aptRepo.FindAsync(apt.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(apt);
        var leadRepo = Substitute.For<IRepository<MyERP.CRM.Entities.Lead, Guid>>();
        leadRepo.FindAsync(lead.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(lead);

        var custRepo = Substitute.For<IRepository<MyERP.Sales.Entities.Customer, Guid>>();
        custRepo.GetQueryableAsync().Returns(new[] { cust }.AsQueryable());
        var siRepo = Substitute.For<IRepository<MyERP.Sales.Entities.SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(new[] { lpSi }.AsQueryable());

        var prRepo = Substitute.For<IRepository<MyERP.Sales.Entities.PricingRule, Guid>>();
        prRepo.FindAsync(pr.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(pr);
        var schemeRepo = Substitute.For<IRepository<MyERP.Sales.Entities.PromotionalScheme, Guid>>();
        schemeRepo.FindAsync(scheme.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(scheme);
        var couponRepo = Substitute.For<IRepository<MyERP.Sales.Entities.CouponCode, Guid>>();
        couponRepo.GetQueryableAsync().Returns(new[] { coupon }.AsQueryable());
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(new[] { item }.AsQueryable());

        var spRepo = Substitute.For<IRepository<MyERP.Sales.Entities.SalesPerson, Guid>>();
        spRepo.FindAsync(sp.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(sp);
        spRepo.FindAsync(parentSp.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(parentSp);
        spRepo.GetQueryableAsync().Returns(new[] { parentSp, sp, childSp }.AsQueryable());
        var empRepo = Substitute.For<IRepository<Employee, Guid>>();
        empRepo.FindAsync(emp.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(emp);
        var teamRepo = Substitute.For<IRepository<MyERP.Sales.Entities.SalesTeamEntry, Guid>>();
        teamRepo.GetQueryableAsync().Returns(new[] { teamEntry }.AsQueryable());
        var soRepo = Substitute.For<IRepository<MyERP.Sales.Entities.SalesOrder, Guid>>();
        soRepo.GetQueryableAsync().Returns(new[] { spSo }.AsQueryable());

        var srRepo = Substitute.For<IRepository<MyERP.Sales.Entities.ShippingRule, Guid>>();
        srRepo.FindAsync(shippingRule.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(shippingRule);
        var acctRepo = Substitute.For<IRepository<Account, Guid>>();
        acctRepo.FindAsync(acct.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(acct);
        var projRepo = Substitute.For<IRepository<MyERP.Projects.Entities.Project, Guid>>();
        projRepo.FindAsync(proj.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(proj);

        var bulkRepo = Substitute.For<IRepository<MyERP.Automation.Entities.BulkTransactionLog, Guid>>();
        bulkRepo.WithDetailsAsync(Arg.Any<Expression<Func<MyERP.Automation.Entities.BulkTransactionLog, object>>[]>())
            .Returns(new[] { bulkLog }.AsQueryable());

        lazy.LazyGetRequiredService<IRepository<CostCenterAllocation, Guid>>().Returns(ccaRepo);
        lazy.LazyGetRequiredService<IRepository<CostCenter, Guid>>().Returns(ccRepo);
        lazy.LazyGetRequiredService<IRepository<StockClosingEntry, Guid>>().Returns(scRepo);
        lazy.LazyGetRequiredService<IRepository<ShiftType, Guid>>().Returns(shiftRepo);
        lazy.LazyGetRequiredService<IRepository<Workstation, Guid>>().Returns(wsRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Support.Entities.ServiceLevelAgreement, Guid>>().Returns(slaRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.CRM.Entities.Appointment, Guid>>().Returns(aptRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.CRM.Entities.Lead, Guid>>().Returns(leadRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.Customer, Guid>>().Returns(custRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.SalesInvoice, Guid>>().Returns(siRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.PricingRule, Guid>>().Returns(prRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.PromotionalScheme, Guid>>().Returns(schemeRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.CouponCode, Guid>>().Returns(couponRepo);
        lazy.LazyGetRequiredService<IRepository<Item, Guid>>().Returns(itemRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.SalesPerson, Guid>>().Returns(spRepo);
        lazy.LazyGetRequiredService<IRepository<Employee, Guid>>().Returns(empRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.SalesTeamEntry, Guid>>().Returns(teamRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.SalesOrder, Guid>>().Returns(soRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.ShippingRule, Guid>>().Returns(srRepo);
        lazy.LazyGetRequiredService<IRepository<Account, Guid>>().Returns(acctRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Projects.Entities.Project, Guid>>().Returns(projRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Automation.Entities.BulkTransactionLog, Guid>>().Returns(bulkRepo);

        var service = new DocumentConnectionsAppService { LazyServiceProvider = lazy };

        var ccaTypes = (await service.GetConnectionsAsync("CostCenterAllocation", cca.Id)).Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ToList();
        ccaTypes.ShouldContain("Main Cost Center");
        ccaTypes.ShouldContain("Child Cost Center");

        var scTypes = (await service.GetConnectionsAsync("StockClosingEntry", curClosing.Id)).Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ToList();
        scTypes.ShouldContain("Previous Stock Closing");
        scTypes.ShouldContain("Subsequent Stock Closing");

        var hlTypes = (await service.GetConnectionsAsync("HolidayList", hlId)).Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ToList();
        hlTypes.ShouldContain("Shift Type");
        hlTypes.ShouldContain("Workstation");
        hlTypes.ShouldContain("Service Level Agreement");

        (await service.GetConnectionsAsync("Appointment", apt.Id))
            .Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ShouldContain("Lead");

        var lpTypes = (await service.GetConnectionsAsync("LoyaltyProgram", lpId)).Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ToList();
        lpTypes.ShouldContain("Customer");
        lpTypes.ShouldContain("Sales Invoice");

        var prTypes = (await service.GetConnectionsAsync("PricingRule", pr.Id)).Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ToList();
        prTypes.ShouldContain("Promotional Scheme");
        prTypes.ShouldContain("Coupon Code");
        prTypes.ShouldContain("Item");

        var spTypes = (await service.GetConnectionsAsync("SalesPerson", sp.Id)).Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ToList();
        spTypes.ShouldContain("Employee");
        spTypes.ShouldContain("Parent Sales Person");
        spTypes.ShouldContain("Subordinate Sales Person");
        spTypes.ShouldContain("Sales Order");

        var srTypes = (await service.GetConnectionsAsync("ShippingRule", shippingRule.Id)).Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ToList();
        srTypes.ShouldContain("Account");
        srTypes.ShouldContain("Cost Center");
        srTypes.ShouldContain("Project");

        (await service.GetConnectionsAsync("BulkTransactionLog", bulkLog.Id))
            .Groups.SelectMany(g => g.Items).Select(i => i.DocumentType).ShouldContain("SalesInvoice");
    }

    [Fact]
    public async Task AssetMovementAppService_SubmitAsync_FollowsPR71744CustodianRules()
    {
        var companyId = Guid.NewGuid();
        var locA = Guid.NewGuid();
        var locB = Guid.NewGuid();
        var emp1 = new Employee(Guid.NewGuid(), companyId, "EMP-1", "Aina");
        var emp2 = new Employee(Guid.NewGuid(), companyId, "EMP-2", "Bala");

        var custodianlessAsset = new MyERP.Assets.Entities.Asset(Guid.NewGuid(), companyId, "AST-71744-1", "Laptop A", DateTime.Today, 3000m)
        {
            LocationId = locA,
            Location = "HQ",
            CustodianEmployeeId = null,
        };
        custodianlessAsset.Submit();

        var assignedAsset = new MyERP.Assets.Entities.Asset(Guid.NewGuid(), companyId, "AST-71744-2", "Laptop B", DateTime.Today, 3000m)
        {
            LocationId = locA,
            Location = "HQ",
            CustodianEmployeeId = emp1.Id,
        };
        assignedAsset.Submit();

        // Case 1: TransferAndIssue without custodian succeeds without FromEmployeeId (PR #71744)
        var movAllow = new MyERP.Assets.Entities.AssetMovement(Guid.NewGuid(), "MOV-1", companyId, MyERP.Assets.AssetMovementPurpose.TransferAndIssue, DateTime.Today);
        movAllow.AddItem(Guid.NewGuid(), custodianlessAsset.Id, custodianlessAsset.AssetName, "HQ", "Branch", null, emp1.Id, locA, locB);

        // Case 2: TransferAndIssue with bogus FromEmployeeId on custodianless asset is rejected
        var movBogusFrom = new MyERP.Assets.Entities.AssetMovement(Guid.NewGuid(), "MOV-2", companyId, MyERP.Assets.AssetMovementPurpose.TransferAndIssue, DateTime.Today);
        movBogusFrom.AddItem(Guid.NewGuid(), custodianlessAsset.Id, custodianlessAsset.AssetName, "HQ", "Branch", emp2.Id, emp1.Id, locA, locB);

        // Case 3: TransferAndIssue on asset that HAS custodian without FromEmployeeId is rejected
        var movMissingFrom = new MyERP.Assets.Entities.AssetMovement(Guid.NewGuid(), "MOV-3", companyId, MyERP.Assets.AssetMovementPurpose.TransferAndIssue, DateTime.Today);
        movMissingFrom.AddItem(Guid.NewGuid(), assignedAsset.Id, assignedAsset.AssetName, "HQ", "Branch", null, emp2.Id, locA, locB);

        var movList = new[] { movAllow, movBogusFrom, movMissingFrom };
        var movRepo = Substitute.For<IRepository<MyERP.Assets.Entities.AssetMovement, Guid>>();
        movRepo.WithDetailsAsync(Arg.Any<Expression<Func<MyERP.Assets.Entities.AssetMovement, object>>[]>()).Returns(_ => movList.AsQueryable());

        var assetRepo = Substitute.For<IRepository<MyERP.Assets.Entities.Asset, Guid>>();
        assetRepo.GetAsync(custodianlessAsset.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(custodianlessAsset);
        assetRepo.FindAsync(custodianlessAsset.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(custodianlessAsset);
        assetRepo.GetAsync(assignedAsset.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(assignedAsset);
        assetRepo.FindAsync(assignedAsset.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(assignedAsset);

        var empRepo = Substitute.For<IRepository<Employee, Guid>>();
        empRepo.FindAsync(emp1.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(emp1);
        empRepo.FindAsync(emp2.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(emp2);

        var asyncExec = Substitute.For<Volo.Abp.Linq.IAsyncQueryableExecuter>();
        asyncExec.FirstOrDefaultAsync(Arg.Any<IQueryable<MyERP.Assets.Entities.AssetMovement>>(), Arg.Any<Expression<Func<MyERP.Assets.Entities.AssetMovement, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.ArgAt<IQueryable<MyERP.Assets.Entities.AssetMovement>>(0).FirstOrDefault(ci.ArgAt<Expression<Func<MyERP.Assets.Entities.AssetMovement, bool>>>(1).Compile())));
        var guidGen = Substitute.For<Volo.Abp.Guids.IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var currentUser = Substitute.For<Volo.Abp.Users.ICurrentUser>();
        var currentTenant = Substitute.For<Volo.Abp.MultiTenancy.ICurrentTenant>();
        var actLogRepo = Substitute.For<IRepository<DocumentActivityLog, Guid>>();

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<Volo.Abp.Linq.IAsyncQueryableExecuter>().Returns(asyncExec);
        lazy.LazyGetRequiredService<Volo.Abp.Guids.IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetRequiredService<Volo.Abp.Users.ICurrentUser>().Returns(currentUser);
        lazy.LazyGetRequiredService<Volo.Abp.MultiTenancy.ICurrentTenant>().Returns(currentTenant);
        lazy.LazyGetService<IRepository<DocumentActivityLog, Guid>>().Returns(actLogRepo);

        var svc = new MyERP.Assets.AssetMovementAppService(
            movRepo, assetRepo, Substitute.For<IRepository<MyERP.Assets.Entities.AssetActivity, Guid>>(),
            Substitute.For<IRepository<MyERP.Assets.Entities.Location, Guid>>(), empRepo, new AssetMovementMapper())
        {
            LazyServiceProvider = lazy,
        };

        // Case 2 fails first while asset is still custodianless
        var exBogus = await Should.ThrowAsync<BusinessException>(() => svc.SubmitAsync(movBogusFrom.Id));
        exBogus.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (exBogus.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("does not belong to the specified custodian");

        // Case 3 fails when custodian exists and FromEmployeeId omitted
        var exMissing = await Should.ThrowAsync<BusinessException>(() => svc.SubmitAsync(movMissingFrom.Id));
        exMissing.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (exMissing.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("From Employee is required");

        // Case 1 succeeds and assigns location + custodian + writes activity log
        var submitted = await svc.SubmitAsync(movAllow.Id);
        submitted.Status.ShouldBe(MyERP.Core.DocumentStatus.Submitted);
        custodianlessAsset.LocationId.ShouldBe(locB);
        custodianlessAsset.CustodianEmployeeId.ShouldBe(emp1.Id);
        await actLogRepo.Received(1).InsertAsync(Arg.Is<DocumentActivityLog>(l => l.DocumentType == "AssetMovement" && l.ActivityType == "Submitted"), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EInvoiceAppService_BatchSkipCancelledConsolidatedAndEarlyReasonLengthGuard()
    {
        var companyId = Guid.NewGuid();
        var company = new Company(companyId, "EInv Co") { EnableLhdnInvoice = true };
        var cancelledParent = new MyERP.Sales.Entities.SalesInvoice(Guid.NewGuid(), companyId, Guid.NewGuid(), "CONS-CANC-1", DateTime.Today)
        {
            IsSubmitToLhdn = true,
            EInvoiceStatus = MyERP.Sales.EInvoiceStatus.Cancelled,
        };
        cancelledParent.AddItem(Guid.NewGuid(), "Consolidated Item", 1m, 100m, 0m);
        cancelledParent.SubmitAsEInvoiceOnly();

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);
        var siRepo = Substitute.For<IRepository<MyERP.Sales.Entities.SalesInvoice, Guid>>();
        siRepo.FindAsync(cancelledParent.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(cancelledParent);
        var settings = Substitute.For<Volo.Abp.Settings.ISettingProvider>();

        var svc = new MyERP.EInvoice.EInvoiceAppService(
            null!, null!, null!, null!, null!, null!,
            Substitute.For<IRepository<MyERP.EInvoice.Entities.EInvoiceSubmission, Guid>>(),
            Substitute.For<IRepository<MyERP.EInvoice.Entities.EInvoiceConsolidation, Guid>>(),
            Substitute.For<IRepository<MyERP.EInvoice.Entities.LhdnSuccessLog, Guid>>(),
            siRepo,
            Substitute.For<IRepository<MyERP.Purchasing.Entities.PurchaseInvoice, Guid>>(),
            Substitute.For<IRepository<MyERP.Sales.Entities.Customer, Guid>>(),
            Substitute.For<IRepository<MyERP.Purchasing.Entities.Supplier, Guid>>(),
            companyRepo,
            settings);

        // 1. BatchSubmit skips cancelled consolidated parent instead of failing
        var batch = await svc.BatchSubmitAsync(new MyERP.EInvoice.BatchSubmitEInvoiceDto
        {
            CompanyId = companyId,
            SourceDocumentType = "SalesInvoice",
            DocumentIds = new List<Guid> { cancelledParent.Id },
        });
        batch.SkippedCount.ShouldBe(1);
        batch.FailedCount.ShouldBe(0);
        batch.Results.Single().ErrorMessage!.ShouldContain("Cancelled consolidated");

        // 2. CancelAsync and RejectAsync reject >300-char reason before resolving LHDN settings/token
        var longReason = new string('x', 301);
        var cancelEx = await Should.ThrowAsync<BusinessException>(() => svc.CancelAsync(new MyERP.EInvoice.CancelEInvoiceDto
        {
            SubmissionId = Guid.NewGuid(),
            Reason = longReason,
        }));
        cancelEx.Code.ShouldBe(MyERPDomainErrorCodes.EInvoiceCancellationFailed);

        var rejectEx = await Should.ThrowAsync<BusinessException>(() => svc.RejectAsync(new MyERP.EInvoice.RejectEInvoiceDto
        {
            SubmissionId = Guid.NewGuid(),
            Reason = longReason,
        }));
        rejectEx.Code.ShouldBe(MyERPDomainErrorCodes.EInvoiceValidationFailed);
        await settings.DidNotReceive().GetOrNullAsync(Arg.Any<string>());
    }

    [Fact]
    public void Asset_OutOfOrder_RemainsDepreciablePerPR71740()
    {
        MyERP.Assets.Entities.Asset.IsDepreciableStatus(MyERP.Assets.AssetStatus.OutOfOrder).ShouldBeTrue();
        MyERP.Assets.Entities.Asset.IsDepreciableStatus(MyERP.Assets.AssetStatus.InMaintenance).ShouldBeTrue();
        MyERP.Assets.Entities.Asset.IsDepreciableStatus(MyERP.Assets.AssetStatus.FullyDepreciated).ShouldBeTrue();
        MyERP.Assets.Entities.Asset.IsDepreciableStatus(MyERP.Assets.AssetStatus.Sold).ShouldBeFalse();
        MyERP.Assets.Entities.Asset.IsDepreciableStatus(MyERP.Assets.AssetStatus.Scrapped).ShouldBeFalse();
    }

    [Fact]
    public async Task DocumentConnectionsAppService_UsesValidRoutesForDeliveryNotesScorecardsAndCustomers()
    {
        var companyId = Guid.NewGuid();
        var lazy = Substitute.For<IAbpLazyServiceProvider>();

        var cust = new MyERP.Sales.Entities.Customer(Guid.NewGuid(), companyId, "Route Cust");
        var dn = new MyERP.Sales.Entities.DeliveryNote(Guid.NewGuid(), companyId, cust.Id, Guid.NewGuid(), "DN-ROUTE-1", DateTime.Today);
        var si = new MyERP.Sales.Entities.SalesInvoice(Guid.NewGuid(), companyId, cust.Id, "SI-ROUTE-1", DateTime.Today);
        var so = new MyERP.Sales.Entities.SalesOrder(Guid.NewGuid(), companyId, cust.Id, "SO-ROUTE-1", DateTime.Today);
        var lpId = Guid.NewGuid();
        cust.LoyaltyProgramId = lpId;

        var custRepo = Substitute.For<IRepository<MyERP.Sales.Entities.Customer, Guid>>();
        custRepo.GetQueryableAsync().Returns(new[] { cust }.AsQueryable());
        var dnRepo = Substitute.For<IRepository<MyERP.Sales.Entities.DeliveryNote, Guid>>();
        dnRepo.GetQueryableAsync().Returns(new[] { dn }.AsQueryable());
        var siRepo = Substitute.For<IRepository<MyERP.Sales.Entities.SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(new[] { si }.AsQueryable());
        var soRepo = Substitute.For<IRepository<MyERP.Sales.Entities.SalesOrder, Guid>>();
        soRepo.GetQueryableAsync().Returns(new[] { so }.AsQueryable());
        var qtnRepo = Substitute.For<IRepository<MyERP.Sales.Entities.Quotation, Guid>>();
        qtnRepo.GetQueryableAsync().Returns(Array.Empty<MyERP.Sales.Entities.Quotation>().AsQueryable());
        var peRepo = Substitute.For<IRepository<PaymentEntry, Guid>>();
        peRepo.GetQueryableAsync().Returns(Array.Empty<PaymentEntry>().AsQueryable());

        lazy.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.Customer, Guid>>().Returns(custRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.DeliveryNote, Guid>>().Returns(dnRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.SalesInvoice, Guid>>().Returns(siRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.SalesOrder, Guid>>().Returns(soRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.Quotation, Guid>>().Returns(qtnRepo);
        lazy.LazyGetRequiredService<IRepository<PaymentEntry, Guid>>().Returns(peRepo);

        var service = new DocumentConnectionsAppService { LazyServiceProvider = lazy };

        var custConn = await service.GetConnectionsAsync("Customer", cust.Id);
        var dnItem = custConn.Groups.SelectMany(g => g.Items).Single(i => i.DocumentType == "DeliveryNote");
        dnItem.Route.ShouldBe("/sales/delivery-notes");
        dnItem.Documents.Single().Route.ShouldBe($"/sales/delivery-notes/{dn.Id}");

        var lpConn = await service.GetConnectionsAsync("LoyaltyProgram", lpId);
        var lpCust = lpConn.Groups.SelectMany(g => g.Items).Single(i => i.DocumentType == "Customer");
        lpCust.Route.ShouldBe("/customers");
        lpCust.Documents.Single().Route.ShouldBe($"/customers/{cust.Id}");
    }

    [Fact]
    public async Task ProformaInvoiceAppService_CancelAsync_LogsDocumentActivity()
    {
        var companyId = Guid.NewGuid();
        var pf = new MyERP.Sales.Entities.ProformaInvoice(
            Guid.NewGuid(), companyId, Guid.NewGuid(), Guid.NewGuid(), DateTime.Today)
        {
            ProformaNumber = "PF-ACT-1",
        };
        pf.AddItem(Guid.NewGuid(), Guid.NewGuid(), "ITM-1", "Widget", 1m, 100m, "Nos");
        pf.Submit();

        var pfRepo = Substitute.For<IRepository<MyERP.Sales.Entities.ProformaInvoice, Guid>>();
        pfRepo.GetAsync(pf.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(pf);
        var actRepo = Substitute.For<IRepository<DocumentActivityLog, Guid>>();
        var guidGen = Substitute.For<Volo.Abp.Guids.IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var currentUser = Substitute.For<Volo.Abp.Users.ICurrentUser>();
        var currentTenant = Substitute.For<Volo.Abp.MultiTenancy.ICurrentTenant>();

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IRepository<DocumentActivityLog, Guid>>().Returns(actRepo);
        lazy.LazyGetRequiredService<Volo.Abp.Guids.IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetRequiredService<Volo.Abp.Users.ICurrentUser>().Returns(currentUser);
        lazy.LazyGetRequiredService<Volo.Abp.MultiTenancy.ICurrentTenant>().Returns(currentTenant);

        var svc = new MyERP.Sales.ProformaInvoiceAppService(
            pfRepo,
            Substitute.For<IRepository<MyERP.Sales.Entities.SalesOrder, Guid>>(),
            Substitute.For<IRepository<MyERP.Sales.Entities.Customer, Guid>>(),
            Substitute.For<MyERP.Core.DomainServices.IDocumentNumberGenerator>(),
            Substitute.For<Volo.Abp.Settings.ISettingProvider>())
        {
            LazyServiceProvider = lazy,
        };

        await svc.CancelAsync(pf.Id);

        pf.Status.ShouldBe(MyERP.Sales.ProformaInvoiceStatus.Cancelled);
        await actRepo.Received(1).InsertAsync(
            Arg.Is<DocumentActivityLog>(l => l.DocumentType == "ProformaInvoice" && l.ActivityType == "Cancelled"),
            Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EInvoiceAppService_BatchSubmit_NormalizesRefundAndSelfBilledDocTypes()
    {
        var companyId = Guid.NewGuid();
        var company = new Company(companyId, "Batch Norm Co") { EnableLhdnInvoice = true };
        var piId = Guid.NewGuid();
        var pi = new MyERP.Purchasing.Entities.PurchaseInvoice(piId, companyId, Guid.NewGuid(), "PI-NORM-1", DateTime.Today)
        {
            IsSubmitToLhdn = false,
        };
        var siId = Guid.NewGuid();
        var si = new MyERP.Sales.Entities.SalesInvoice(siId, companyId, Guid.NewGuid(), "RN-NORM-1", DateTime.Today)
        {
            IsSubmitToLhdn = false,
        };

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);
        var piRepo = Substitute.For<IRepository<MyERP.Purchasing.Entities.PurchaseInvoice, Guid>>();
        piRepo.FindAsync(piId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(pi);
        var siRepo = Substitute.For<IRepository<MyERP.Sales.Entities.SalesInvoice, Guid>>();
        siRepo.FindAsync(siId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(si);

        var svc = new MyERP.EInvoice.EInvoiceAppService(
            null!, null!, null!, null!, null!, null!,
            Substitute.For<IRepository<MyERP.EInvoice.Entities.EInvoiceSubmission, Guid>>(),
            Substitute.For<IRepository<MyERP.EInvoice.Entities.EInvoiceConsolidation, Guid>>(),
            Substitute.For<IRepository<MyERP.EInvoice.Entities.LhdnSuccessLog, Guid>>(),
            siRepo,
            piRepo,
            Substitute.For<IRepository<MyERP.Sales.Entities.Customer, Guid>>(),
            Substitute.For<IRepository<MyERP.Purchasing.Entities.Supplier, Guid>>(),
            companyRepo,
            Substitute.For<Volo.Abp.Settings.ISettingProvider>());

        // SelfBilledCreditNote normalizes to PurchaseInvoice and finds PI
        var piBatch = await svc.BatchSubmitAsync(new MyERP.EInvoice.BatchSubmitEInvoiceDto
        {
            CompanyId = companyId,
            SourceDocumentType = "SelfBilledCreditNote",
            DocumentIds = new List<Guid> { piId },
        });
        piBatch.SkippedCount.ShouldBe(1);
        piBatch.Results.Single().DocumentNumber.ShouldBe("PI-NORM-1");

        // RefundNote normalizes to SalesInvoice and finds SI
        var siBatch = await svc.BatchSubmitAsync(new MyERP.EInvoice.BatchSubmitEInvoiceDto
        {
            CompanyId = companyId,
            SourceDocumentType = "RefundNote",
            DocumentIds = new List<Guid> { siId },
        });
        siBatch.SkippedCount.ShouldBe(1);
        siBatch.Results.Single().DocumentNumber.ShouldBe("RN-NORM-1");
    }

    [Fact]
    public async Task RfqAndSalarySlipAppServices_LogActivityOnSubmitAndCancel()
    {
        var companyId = Guid.NewGuid();
        var actRepo = Substitute.For<IRepository<DocumentActivityLog, Guid>>();
        var guidGen = Substitute.For<Volo.Abp.Guids.IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var currentUser = Substitute.For<Volo.Abp.Users.ICurrentUser>();
        var currentTenant = Substitute.For<Volo.Abp.MultiTenancy.ICurrentTenant>();
        var mapper = Substitute.For<Volo.Abp.ObjectMapping.IObjectMapper>();
        mapper.Map<MyERP.Purchasing.Entities.RequestForQuotation, MyERP.Purchasing.RfqDto>(Arg.Any<MyERP.Purchasing.Entities.RequestForQuotation>())
            .Returns(new MyERP.Purchasing.RfqDto());
        mapper.Map<SalarySlip, MyERP.HumanResources.SalarySlipDto>(Arg.Any<SalarySlip>())
            .Returns(new MyERP.HumanResources.SalarySlipDto());

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IRepository<DocumentActivityLog, Guid>>().Returns(actRepo);
        lazy.LazyGetRequiredService<Volo.Abp.Guids.IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetRequiredService<Volo.Abp.Users.ICurrentUser>().Returns(currentUser);
        lazy.LazyGetRequiredService<Volo.Abp.MultiTenancy.ICurrentTenant>().Returns(currentTenant);
        lazy.LazyGetRequiredService<Volo.Abp.ObjectMapping.IObjectMapper>().Returns(mapper);

        var rfq = new MyERP.Purchasing.Entities.RequestForQuotation(Guid.NewGuid(), companyId, "RFQ-ACT-1", DateTime.Today);
        rfq.AddItem(Guid.NewGuid(), "Widget", 10m, "Nos");
        rfq.AddSupplier(Guid.NewGuid(), "Supp A", "a@test.com");
        var rfqRepo = Substitute.For<IRepository<MyERP.Purchasing.Entities.RequestForQuotation, Guid>>();
        rfqRepo.GetAsync(rfq.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(rfq);

        var rfqSvc = new MyERP.Purchasing.RequestForQuotationAppService(
            rfqRepo,
            Substitute.For<IRepository<MyERP.Purchasing.Entities.Supplier, Guid>>(),
            Substitute.For<MyERP.Core.DomainServices.IDocumentNumberGenerator>())
        {
            LazyServiceProvider = lazy,
        };
        await rfqSvc.SubmitAsync(rfq.Id);

        var slip = new SalarySlip(Guid.NewGuid(), companyId, Guid.NewGuid(), DateTime.Today.AddDays(-30), DateTime.Today, DateTime.Today)
        {
            EmployeeName = "Zainal",
        };
        var slipRepo = Substitute.For<IRepository<SalarySlip, Guid>>();
        slipRepo.GetAsync(slip.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(slip);

        var slipSvc = new MyERP.HumanResources.SalarySlipAppService(
            slipRepo,
            Substitute.For<IRepository<Employee, Guid>>())
        {
            LazyServiceProvider = lazy,
        };
        await slipSvc.SubmitAsync(slip.Id);

        await actRepo.Received(1).InsertAsync(
            Arg.Is<DocumentActivityLog>(l => l.DocumentType == "RequestForQuotation" && l.ActivityType == "Submitted"),
            Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await actRepo.Received(1).InsertAsync(
            Arg.Is<DocumentActivityLog>(l => l.DocumentType == "SalarySlip" && l.ActivityType == "Submitted"),
            Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ChartOfAccountsImportService_DeletesTaxAndItemTaxTemplatesOnReplacePerPR72926()
    {
        var companyId = Guid.NewGuid();
        var acctRepo = Substitute.For<IRepository<Account, Guid>>();
        acctRepo.GetListAsync(Arg.Any<Expression<Func<Account, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new List<Account>());
        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.GetQueryableAsync().Returns(Array.Empty<JournalEntry>().AsQueryable());

        var existingSalesTax = new MyERP.Tax.Entities.TaxChargesTemplate(
            Guid.NewGuid(), companyId, "SST 6%", MyERP.Tax.TaxTemplateType.Selling);
        var existingItemTax = new MyERP.Tax.Entities.ItemTaxTemplate(
            Guid.NewGuid(), companyId, "Zero Rated");

        var taxTemplateRepo = Substitute.For<IRepository<MyERP.Tax.Entities.TaxChargesTemplate, Guid>>();
        taxTemplateRepo.GetListAsync(Arg.Any<Expression<Func<MyERP.Tax.Entities.TaxChargesTemplate, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new List<MyERP.Tax.Entities.TaxChargesTemplate> { existingSalesTax });
        var itemTaxRepo = Substitute.For<IRepository<MyERP.Tax.Entities.ItemTaxTemplate, Guid>>();
        itemTaxRepo.GetListAsync(Arg.Any<Expression<Func<MyERP.Tax.Entities.ItemTaxTemplate, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new List<MyERP.Tax.Entities.ItemTaxTemplate> { existingItemTax });
        var guidGen = Substitute.For<Volo.Abp.Guids.IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IRepository<MyERP.Tax.Entities.TaxChargesTemplate, Guid>>().Returns(taxTemplateRepo);
        lazy.LazyGetService<IRepository<MyERP.Tax.Entities.ItemTaxTemplate, Guid>>().Returns(itemTaxRepo);
        lazy.LazyGetRequiredService<Volo.Abp.Guids.IGuidGenerator>().Returns(guidGen);

        var svc = new ChartOfAccountsImportService(acctRepo, jeRepo) { LazyServiceProvider = lazy };

        var rows = new List<CoaTemplateRow>
        {
            new("1000", "Assets", MyERP.Accounting.AccountType.Asset, IsGroup: true),
            new("1100", "Cash", MyERP.Accounting.AccountType.Asset, ParentCode: "1000"),
        };

        await svc.ImportAsync(companyId, rows, validateCompleteness: false);

        await taxTemplateRepo.Received(1).DeleteManyAsync(
            Arg.Is<IEnumerable<MyERP.Tax.Entities.TaxChargesTemplate>>(l => l.Any(t => t.Id == existingSalesTax.Id)),
            Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await itemTaxRepo.Received(1).DeleteManyAsync(
            Arg.Is<IEnumerable<MyERP.Tax.Entities.ItemTaxTemplate>>(l => l.Any(t => t.Id == existingItemTax.Id)),
            Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EInvoiceSettingsAppService_SearchTaxpayerAsync_DoesNotSendExpiredTokenWhenRefreshFails()
    {
        var settings = Substitute.For<Volo.Abp.Settings.ISettingProvider>();
        settings.GetOrNullAsync("EInvoice.Environment").Returns("Sandbox");
        settings.GetOrNullAsync("EInvoice.AccessToken").Returns("expired-token");
        settings.GetOrNullAsync("EInvoice.TokenExpiresAt").Returns(DateTime.UtcNow.AddHours(-1).ToString("O"));
        settings.GetOrNullAsync("EInvoice.ClientId").Returns((string?)null);
        settings.GetOrNullAsync("EInvoice.ClientSecret").Returns((string?)null);

        var lhdnClient = Substitute.For<MyERP.EInvoice.Services.ILhdnApiClient>();
        var svc = new MyERP.EInvoice.EInvoiceSettingsAppService(
            settings,
            Substitute.For<Volo.Abp.SettingManagement.ISettingManager>(),
            lhdnClient);

        var res = await svc.SearchTaxpayerAsync("BRN", "202001012345");

        res.IsSuccess.ShouldBeFalse();
        res.ErrorMessage!.ShouldContain("Not connected");
        await lhdnClient.DidNotReceive().SearchTaxpayerAsync(
            Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string?>(),
            Arg.Any<MyERP.EInvoice.LhdnEnvironment>(), Arg.Any<string?>());
    }

    [Fact]
    public async Task AssetSplit_PreservesExactTotalsAndEliminatesPerRowRoundingDrift_PR71737()
    {
        var companyId = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        var existingAsset = new MyERP.Assets.Entities.Asset(
            assetId, companyId, "AST-PR71737", "3x CNC Machine", new DateTime(2026, 1, 1), 100.00m)
        {
            AssetQuantity = 3,
            CalculateDepreciation = true,
            DepreciationMethod = MyERP.Assets.DepreciationMethod.StraightLine,
            UsefulLifeMonths = 9,
            FrequencyMonths = 1,
            ExpectedValueAfterUsefulLife = 10.00m,
            AvailableForUseDate = new DateTime(2026, 1, 1),
        };
        existingAsset.Submit();
        existingAsset.GenerateDepreciationSchedule();

        // Book first 3 periods (10.00 each -> accumulated 10, 20, 30; ValueAfterDepreciation = 70.00)
        var ordered = existingAsset.DepreciationSchedule.OrderBy(r => r.ScheduleDate).ToList();
        for (var i = 0; i < 3; i++)
        {
            ordered[i].Book(Guid.NewGuid());
        }
        existingAsset.ValueAfterDepreciation = 70.00m;

        var assetRepo = Substitute.For<IRepository<MyERP.Assets.Entities.Asset, Guid>>();
        assetRepo.WithDetailsAsync(Arg.Any<Expression<Func<MyERP.Assets.Entities.Asset, object>>[]>())
            .Returns(new[] { existingAsset }.AsQueryable());
        var numGen = Substitute.For<MyERP.Core.DomainServices.IDocumentNumberGenerator>();
        numGen.GenerateAsync("Asset", companyId, Arg.Any<DateTime?>()).Returns("AST-PR71737-SPLIT");

        var manager = new MyERP.Assets.DomainServices.AssetLifecycleManager(
            assetRepo,
            Substitute.For<IRepository<MyERP.Assets.Entities.AssetCategory, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>(),
            Substitute.For<IRepository<FiscalYear, Guid>>(),
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            numGen);

        var splitAsset = await manager.SplitAssetAsync(assetId, 1);

        // Exact conservation across split + remaining
        (splitAsset.PurchaseAmount + existingAsset.PurchaseAmount).ShouldBe(100.00m);
        (splitAsset.ExpectedValueAfterUsefulLife + existingAsset.ExpectedValueAfterUsefulLife).ShouldBe(10.00m);
        (splitAsset.ValueAfterDepreciation + existingAsset.ValueAfterDepreciation).ShouldBe(70.00m);
        splitAsset.ValueAfterDepreciation.ShouldBe(23.33m);
        existingAsset.ValueAfterDepreciation.ShouldBe(46.67m);

        // Booked rows scaled by accumulated total (no 3.33*3 = 9.99 drift) and paired rows sum to 10.00
        var splitBooked = splitAsset.DepreciationSchedule.Where(r => r.IsBooked).OrderBy(r => r.ScheduleDate).ToList();
        var remBooked = existingAsset.DepreciationSchedule.Where(r => r.IsBooked).OrderBy(r => r.ScheduleDate).ToList();
        splitBooked.Count.ShouldBe(3);
        remBooked.Count.ShouldBe(3);
        splitBooked.Sum(r => r.DepreciationAmount).ShouldBe(10.00m);
        remBooked.Sum(r => r.DepreciationAmount).ShouldBe(20.00m);
        for (var i = 0; i < 3; i++)
        {
            (splitBooked[i].DepreciationAmount + remBooked[i].DepreciationAmount).ShouldBe(10.00m);
        }

        // Final schedule accumulated matches each asset's depreciable value exactly
        splitAsset.DepreciationSchedule.OrderBy(r => r.ScheduleDate).Last().AccumulatedDepreciation
            .ShouldBe(splitAsset.GrossAssetValue - splitAsset.ExpectedValueAfterUsefulLife);
        existingAsset.DepreciationSchedule.OrderBy(r => r.ScheduleDate).Last().AccumulatedDepreciation
            .ShouldBe(existingAsset.GrossAssetValue - existingAsset.ExpectedValueAfterUsefulLife);
    }

    [Fact]
    public async Task AssetShiftAllocation_SubmitAndCancel_BlockBookedPeriodsAndLogActivity()
    {
        var assetId = Guid.NewGuid();
        var factorId = Guid.NewGuid();
        var entry1 = new MyERP.Assets.Entities.DepreciationScheduleEntry(
            Guid.NewGuid(), assetId, new DateTime(2026, 2, 1), 100m, 100m);
        var entry2 = new MyERP.Assets.Entities.DepreciationScheduleEntry(
            Guid.NewGuid(), assetId, new DateTime(2026, 3, 1), 100m, 200m);
        var factor = new MyERP.Assets.Entities.AssetShiftFactor(factorId, "Double", 2.0m);

        var draftAlloc = new MyERP.Assets.Entities.AssetShiftAllocation(Guid.NewGuid(), "AST-SHIFT-001", assetId);
        draftAlloc.AssignShift(Guid.NewGuid(), entry1.Id, factorId, entry1.ScheduleDate);

        var repo = Substitute.For<IRepository<MyERP.Assets.Entities.AssetShiftAllocation, Guid>>();
        repo.WithDetailsAsync(Arg.Any<Expression<Func<MyERP.Assets.Entities.AssetShiftAllocation, object>>[]>())
            .Returns(_ => new[] { draftAlloc }.AsQueryable());

        var scheduleRepo = Substitute.For<IRepository<MyERP.Assets.Entities.DepreciationScheduleEntry, Guid>>();
        scheduleRepo.GetQueryableAsync().Returns(_ => new[] { entry1, entry2 }.AsQueryable());

        var factorRepo = Substitute.For<IRepository<MyERP.Assets.Entities.AssetShiftFactor, Guid>>();
        factorRepo.GetQueryableAsync().Returns(_ => new[] { factor }.AsQueryable());

        var activityLogRepo = Substitute.For<IRepository<MyERP.Core.Entities.DocumentActivityLog, Guid>>();
        var asyncExecuter = Substitute.For<Volo.Abp.Linq.IAsyncQueryableExecuter>();
        asyncExecuter.FirstOrDefaultAsync(
                Arg.Any<IQueryable<MyERP.Assets.Entities.AssetShiftAllocation>>(),
                Arg.Any<Expression<Func<MyERP.Assets.Entities.AssetShiftAllocation, bool>>>(),
                Arg.Any<CancellationToken>())
            .Returns(ci => ci.ArgAt<IQueryable<MyERP.Assets.Entities.AssetShiftAllocation>>(0)
                .FirstOrDefault(ci.ArgAt<Expression<Func<MyERP.Assets.Entities.AssetShiftAllocation, bool>>>(1)));

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<Volo.Abp.Linq.IAsyncQueryableExecuter>().Returns(asyncExecuter);
        lazy.LazyGetService<IRepository<MyERP.Core.Entities.DocumentActivityLog, Guid>>().Returns(activityLogRepo);

        var svc = new MyERP.Assets.AssetShiftAllocationAppService(
            repo, scheduleRepo, factorRepo, new MyERP.Assets.DomainServices.AssetShiftReallocationService())
        {
            LazyServiceProvider = lazy,
        };

        // 1. Booking entry1 after draft creation blocks SubmitAsync
        entry1.Book(Guid.NewGuid());
        var submitEx = await Should.ThrowAsync<BusinessException>(() => svc.SubmitAsync(draftAlloc.Id));
        submitEx.Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);

        // 2. Booking an allocated period after submission blocks CancelAsync
        var submittedAlloc = new MyERP.Assets.Entities.AssetShiftAllocation(Guid.NewGuid(), "AST-SHIFT-002", assetId);
        submittedAlloc.AssignShift(Guid.NewGuid(), entry1.Id, factorId, entry1.ScheduleDate);
        submittedAlloc.Submit();
        repo.WithDetailsAsync(Arg.Any<Expression<Func<MyERP.Assets.Entities.AssetShiftAllocation, object>>[]>())
            .Returns(_ => new[] { submittedAlloc }.AsQueryable());

        var cancelEx = await Should.ThrowAsync<BusinessException>(() => svc.CancelAsync(submittedAlloc.Id));
        cancelEx.Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);

        // 3. Cancelling a submitted allocation with only unbooked periods succeeds and logs DocumentActivityLog
        var unbookedAlloc = new MyERP.Assets.Entities.AssetShiftAllocation(Guid.NewGuid(), "AST-SHIFT-003", assetId);
        unbookedAlloc.AssignShift(Guid.NewGuid(), entry2.Id, factorId, entry2.ScheduleDate);
        unbookedAlloc.Submit();
        repo.WithDetailsAsync(Arg.Any<Expression<Func<MyERP.Assets.Entities.AssetShiftAllocation, object>>[]>())
            .Returns(_ => new[] { unbookedAlloc }.AsQueryable());

        var cancelled = await svc.CancelAsync(unbookedAlloc.Id);
        cancelled.Status.ShouldBe(MyERP.Core.DocumentStatus.Cancelled);
        await activityLogRepo.Received(1).InsertAsync(
            Arg.Is<MyERP.Core.Entities.DocumentActivityLog>(l =>
                l.DocumentType == "AssetShiftAllocation" && l.DocumentId == unbookedAlloc.Id && l.ActivityType == "Cancelled"),
            Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EInvoiceSettings_SaveCertificate_ClearsStalePasswordWhenEmpty()
    {
        var settingProvider = Substitute.For<Volo.Abp.Settings.ISettingProvider>();
        var settingManager = Substitute.For<Volo.Abp.SettingManagement.ISettingManager>();
        var apiClient = Substitute.For<MyERP.EInvoice.Services.ILhdnApiClient>();
        var svc = new MyERP.EInvoice.EInvoiceSettingsAppService(settingProvider, settingManager, apiClient);

        var validBase64 = Convert.ToBase64String(new byte[] { 0x30, 0x82, 0x01, 0x02 });
        await svc.SaveCertificateAsync(new MyERP.EInvoice.SaveEInvoiceCertificateDto
        {
            CertificateBase64 = validBase64,
            CertificatePassword = null,
        });

        await settingManager.Received(1).SetGlobalAsync("EInvoice.CertificatePfxBase64", validBase64);
        await settingManager.Received(1).SetGlobalAsync("EInvoice.CertificatePassword", string.Empty);
    }

    [Fact]
    public void PricingRule_GetAmountInRuleCurrency_HandlesMaterialRequestCompanyCurrencyAndInverseRate_PR73253()
    {
        // Material Request has no document currency -> defaults to companyCurrency ("MYR"), converts to "USD" via inverse stored rate (1 / 4.5)
        var converted = MyERP.Sales.DomainServices.PricingRuleApplicationService.GetAmountInRuleCurrency(
            amount: 900m,
            ruleMinAmount: 100m,
            ruleMaxAmount: 500m,
            ruleCurrency: "USD",
            documentCurrency: null,
            companyCurrency: "MYR",
            reverseCrossCurrencyExchangeRate: 4.5m);
        converted.ShouldNotBeNull();
        Math.Round(converted.Value, 2).ShouldBe(200.00m);

        // Material Request whose companyCurrency matches ruleCurrency returns amount unchanged
        var sameAsCompany = MyERP.Sales.DomainServices.PricingRuleApplicationService.GetAmountInRuleCurrency(
            amount: 900m,
            ruleMinAmount: 100m,
            ruleMaxAmount: 0m,
            ruleCurrency: "MYR",
            documentCurrency: null,
            companyCurrency: "MYR");
        sameAsCompany.ShouldBe(900m);

        // Direct stored rate takes precedence over inverse stored rate
        var direct = MyERP.Sales.DomainServices.PricingRuleApplicationService.GetAmountInRuleCurrency(
            amount: 100m,
            ruleMinAmount: 50m,
            ruleMaxAmount: 0m,
            ruleCurrency: "EUR",
            documentCurrency: "USD",
            companyCurrency: "MYR",
            crossCurrencyExchangeRate: 0.92m,
            reverseCrossCurrencyExchangeRate: 1.25m);
        direct.ShouldBe(92.00m);
    }

    [Fact]
    public async Task ProcessPaymentReconciliation_And_RepostAccountingLedger_LogDocumentActivity()
    {
        var companyId = Guid.NewGuid();
        var pprRepo = Substitute.For<IRepository<MyERP.Accounting.Entities.ProcessPaymentReconciliation, Guid>>();
        var jobMgr = Substitute.For<Volo.Abp.BackgroundJobs.IBackgroundJobManager>();
        var activityLogRepo = Substitute.For<IRepository<MyERP.Core.Entities.DocumentActivityLog, Guid>>();
        var guidGen = Substitute.For<Volo.Abp.Guids.IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var currentTenant = Substitute.For<Volo.Abp.MultiTenancy.ICurrentTenant>();

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IRepository<MyERP.Core.Entities.DocumentActivityLog, Guid>>().Returns(activityLogRepo);
        lazy.LazyGetService<Volo.Abp.Guids.IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetRequiredService<Volo.Abp.Guids.IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetRequiredService<Volo.Abp.MultiTenancy.ICurrentTenant>().Returns(currentTenant);

        var pprSvc = new MyERP.Accounting.ProcessPaymentReconciliationAppService(pprRepo, jobMgr)
        {
            LazyServiceProvider = lazy,
        };

        var created = await pprSvc.CreateAsync(new MyERP.Accounting.CreateProcessPaymentReconciliationDto
        {
            CompanyId = companyId,
            PartyType = "Customer",
            PartyId = Guid.NewGuid(),
            ReceivablePayableAccountId = Guid.NewGuid(),
        });

        await activityLogRepo.Received(1).InsertAsync(
            Arg.Is<MyERP.Core.Entities.DocumentActivityLog>(l =>
                l.DocumentType == "ProcessPaymentReconciliation" && l.DocumentId == created.Id && l.ActivityType == "Created"),
            Arg.Any<bool>(), Arg.Any<CancellationToken>());

        var repost = new MyERP.Accounting.Entities.RepostAccountingLedger(Guid.NewGuid(), companyId);
        var repostRepo = Substitute.For<IRepository<MyERP.Accounting.Entities.RepostAccountingLedger, Guid>>();
        repostRepo.WithDetailsAsync(Arg.Any<Expression<Func<MyERP.Accounting.Entities.RepostAccountingLedger, object>>[]>())
            .Returns(new[] { repost }.AsQueryable());

        var repostSvc = new MyERP.Accounting.RepostAccountingLedgerAppService(
            repostRepo,
            Substitute.For<IRepository<MyERP.Sales.Entities.SalesInvoice, Guid>>(),
            Substitute.For<IRepository<MyERP.Purchasing.Entities.PurchaseInvoice, Guid>>(),
            Substitute.For<IRepository<MyERP.Inventory.Entities.StockEntry, Guid>>(),
            null!,
            jobMgr)
        {
            LazyServiceProvider = lazy,
        };

        await repostSvc.CancelAsync(repost.Id);

        await activityLogRepo.Received(1).InsertAsync(
            Arg.Is<MyERP.Core.Entities.DocumentActivityLog>(l =>
                l.DocumentType == "RepostAccountingLedger" && l.DocumentId == repost.Id && l.ActivityType == "Cancelled"),
            Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AccountAppService_GetTreeAsync_PopulatesAndRollsUpRoundedBalances_PR73118()
    {
        var companyId = Guid.NewGuid();
        var rootId = Guid.NewGuid();
        var cashId = Guid.NewGuid();
        var bankId = Guid.NewGuid();

        var rootAcc = new Account(rootId, companyId, "1000", "Assets", MyERP.Accounting.AccountType.Asset) { IsGroup = true };
        var cashAcc = new Account(cashId, companyId, "1100", "Cash", MyERP.Accounting.AccountType.Asset) { ParentAccountId = rootId };
        var bankAcc = new Account(bankId, companyId, "1200", "Bank", MyERP.Accounting.AccountType.Asset) { ParentAccountId = rootId };

        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.GetQueryableAsync().Returns(new[] { rootAcc, cashAcc, bankAcc }.AsQueryable());

        var je = new JournalEntry(Guid.NewGuid(), companyId, Guid.NewGuid(), DateTime.Today);
        je.AddLine(cashId, 10.004m, isDebit: true);
        je.AddLine(cashId, 10.004m, isDebit: true);
        je.AddLine(bankId, 5.00m, isDebit: true);
        je.AddLine(bankId, 8.00m, isDebit: false);
        je.AddLine(Guid.NewGuid(), 17.008m, isDebit: false);
        je.Post();

        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.GetListAsync(Arg.Any<Expression<Func<JournalEntry, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new List<JournalEntry> { je });

        var lineRepo = Substitute.For<IRepository<JournalEntryLine, Guid>>();
        lineRepo.GetListAsync(Arg.Any<Expression<Func<JournalEntryLine, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(je.Lines.ToList());

        var closingRepo = Substitute.For<IRepository<AccountClosingBalance, Guid>>();
        var balanceSvc = new AccountBalanceService(jeRepo, lineRepo, closingRepo, accountRepo);
        var svc = new MyERP.Accounting.AccountAppService(accountRepo, accountBalanceService: balanceSvc);

        var tree = await svc.GetTreeAsync(companyId);

        tree.Count.ShouldBe(1);
        var rootNode = tree[0];
        // Per ERPNext PR #73118: sum before rounding (10.004 + 10.004 = 20.008 -> 20.01), then roll up into parent (20.01 - 3.00 = 17.01)
        rootNode.Children.Single(c => c.Id == cashId).Balance.ShouldBe(20.01m);
        rootNode.Children.Single(c => c.Id == bankId).Balance.ShouldBe(-3.00m);
        rootNode.Balance.ShouldBe(17.01m);
    }

    [Fact]
    public async Task Contract_And_Shipment_LogDocumentActivity()
    {
        var companyId = Guid.NewGuid();
        var activityLogRepo = Substitute.For<IRepository<MyERP.Core.Entities.DocumentActivityLog, Guid>>();
        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IRepository<MyERP.Core.Entities.DocumentActivityLog, Guid>>().Returns(activityLogRepo);

        var contract = new MyERP.CRM.Entities.Contract(
            Guid.NewGuid(), companyId, "CON-001", "Customer", Guid.NewGuid(), DateTime.Today);
        var contractRepo = Substitute.For<IRepository<MyERP.CRM.Entities.Contract, Guid>>();
        contractRepo.GetAsync(contract.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(contract);

        var contractSvc = new MyERP.CRM.ContractAppService(
            contractRepo,
            Substitute.For<IRepository<MyERP.CRM.Entities.ContractTemplate, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>())
        {
            LazyServiceProvider = lazy,
        };
        await contractSvc.SignAsync(contract.Id);

        await activityLogRepo.Received(1).InsertAsync(
            Arg.Is<MyERP.Core.Entities.DocumentActivityLog>(l =>
                l.DocumentType == "Contract" && l.DocumentId == contract.Id && l.ActivityType == "Signed"),
            Arg.Any<bool>(), Arg.Any<CancellationToken>());

        var shipment = new MyERP.Sales.Entities.Shipment(Guid.NewGuid(), companyId, "SHIP-001");
        var shipmentRepo = Substitute.For<IRepository<MyERP.Sales.Entities.Shipment, Guid>>();
        shipmentRepo.GetAsync(shipment.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(shipment);

        var shipmentSvc = new MyERP.CRM.ShipmentAppService(shipmentRepo, Substitute.For<IDocumentNumberGenerator>())
        {
            LazyServiceProvider = lazy,
        };
        await shipmentSvc.SubmitAsync(shipment.Id);

        await activityLogRepo.Received(1).InsertAsync(
            Arg.Is<MyERP.Core.Entities.DocumentActivityLog>(l =>
                l.DocumentType == "Shipment" && l.DocumentId == shipment.Id && l.ActivityType == "Submitted"),
            Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void ChildItemUpdate_AllowEditStockQtyForPurchase_AllowsFactorChangeWhenUomUnchangedAndQtyCoversReceived_PR73141()
    {
        var svc = new ChildItemUpdateService();

        // Default (setting disabled): changing conversion factor after partial receipt throws
        Should.Throw<BusinessException>(() => svc.ValidateUomUnchangedAfterFulfilment(
            itemDescription: "Steel Rod",
            fulfilledQty: 2m,
            currentUom: "Box",
            newUom: "Box",
            currentConversionFactor: 10m,
            newConversionFactor: 12m,
            allowEditStockQty: false,
            newQty: 5m)).Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // Enabled + UOM unchanged + qty >= receivedQty: conversion factor edit allowed (PR #73141)
        Should.NotThrow(() => svc.ValidateUomUnchangedAfterFulfilment(
            itemDescription: "Steel Rod",
            fulfilledQty: 2m,
            currentUom: "Box",
            newUom: "Box",
            currentConversionFactor: 10m,
            newConversionFactor: 12m,
            allowEditStockQty: true,
            newQty: 5m));

        // Enabled + UOM unchanged + qty < receivedQty: rejected even if stock qty >= received stock qty
        var lowQtyEx = Should.Throw<BusinessException>(() => svc.ValidateUomUnchangedAfterFulfilment(
            itemDescription: "Steel Rod",
            fulfilledQty: 2m,
            currentUom: "Box",
            newUom: "Box",
            currentConversionFactor: 10m,
            newConversionFactor: 30m,
            allowEditStockQty: true,
            newQty: 1m));
        lowQtyEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (lowQtyEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("less than received quantity");

        // Enabled + UOM itself changed: still rejected
        Should.Throw<BusinessException>(() => svc.ValidateUomUnchangedAfterFulfilment(
            itemDescription: "Steel Rod",
            fulfilledQty: 2m,
            currentUom: "Box",
            newUom: "Carton",
            currentConversionFactor: 10m,
            newConversionFactor: 12m,
            allowEditStockQty: true,
            newQty: 5m)).Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
    }

    [Fact]
    public void Asset_RecalculateStatus_KeepsPartiallyDepreciatedAfterRevaluationAndIgnoresSplitDrift_PR71735_PR73121()
    {
        var companyId = Guid.NewGuid();
        var asset = new MyERP.Assets.Entities.Asset(
            Guid.NewGuid(), companyId, "AST-ST-1", "Lathe", DateTime.Today, 1000m)
        {
            CalculateDepreciation = true,
            ExpectedValueAfterUsefulLife = 100m,
        };
        asset.Submit();

        // Depreciated 200 (ValueAfterDepreciation = 800), then revalued +300 -> GrossAssetValue = 1300, Value = 1100
        asset.ValueAfterDepreciation = 1100m;
        asset.ValueAdjustmentAmount = 300m;
        asset.RecalculateStatus();
        asset.Status.ShouldBe(MyERP.Assets.AssetStatus.PartiallyDepreciated);

        // Un-depreciated split asset with 0.02 rounding drift stays Submitted (PR #73121)
        var splitAsset = new MyERP.Assets.Entities.Asset(
            Guid.NewGuid(), companyId, "AST-ST-2", "Split Asset", DateTime.Today, 33.34m)
        {
            CalculateDepreciation = true,
            ExpectedValueAfterUsefulLife = 0m,
        };
        splitAsset.Submit();
        splitAsset.ValueAfterDepreciation = 33.32m;
        splitAsset.RecalculateStatus();
        splitAsset.Status.ShouldBe(MyERP.Assets.AssetStatus.Submitted);

        // 0.03 depreciated crosses the 2-cent drift threshold -> PartiallyDepreciated
        splitAsset.ValueAfterDepreciation = 33.31m;
        splitAsset.RecalculateStatus();
        splitAsset.Status.ShouldBe(MyERP.Assets.AssetStatus.PartiallyDepreciated);
    }

    [Fact]
    public async Task AssetRepair_GetExpenseAccountsForPurchaseInvoice_NetsPostedDebitNotes_PR71736()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var expenseAccId = Guid.NewGuid();
        var apAccId = Guid.NewGuid();

        var origPi = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-ORIG-1", DateTime.Today);
        origPi.AddItem(Guid.NewGuid(), "Repair Service", 1m, 1000m, 0m);
        origPi.Submit();
        origPi.Post();

        var debitNote = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-DN-1", DateTime.Today)
        {
            IsReturn = true,
            ReturnAgainstId = origPi.Id,
        };
        debitNote.AddItem(Guid.NewGuid(), "Repair Service", -1m, 400m, 0m);
        debitNote.Submit();
        debitNote.Post();

        var jeOrig = new JournalEntry(Guid.NewGuid(), companyId, Guid.NewGuid(), DateTime.Today)
        {
            ReferenceType = "PurchaseInvoice",
            ReferenceId = origPi.Id,
        };
        jeOrig.AddLine(expenseAccId, 1000m, isDebit: true);
        jeOrig.AddLine(apAccId, 1000m, isDebit: false);
        jeOrig.Post();

        var jeDn = new JournalEntry(Guid.NewGuid(), companyId, Guid.NewGuid(), DateTime.Today)
        {
            ReferenceType = "PurchaseInvoice",
            ReferenceId = debitNote.Id,
        };
        jeDn.AddLine(apAccId, 400m, isDebit: true);
        jeDn.AddLine(expenseAccId, 400m, isDebit: false);
        jeDn.Post();

        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.WithDetailsAsync(Arg.Any<Expression<Func<PurchaseInvoice, object>>[]>())
            .Returns(new[] { origPi, debitNote }.AsQueryable());
        piRepo.GetQueryableAsync().Returns(new[] { origPi, debitNote }.AsQueryable());

        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.WithDetailsAsync(Arg.Any<Expression<Func<JournalEntry, object>>[]>())
            .Returns(new[] { jeOrig, jeDn }.AsQueryable());
        jeRepo.GetQueryableAsync().Returns(new[] { jeOrig, jeDn }.AsQueryable());

        var repairRepo = Substitute.For<IRepository<MyERP.Assets.Entities.AssetRepair, Guid>>();
        repairRepo.WithDetailsAsync(Arg.Any<Expression<Func<MyERP.Assets.Entities.AssetRepair, object>>[]>())
            .Returns(Array.Empty<MyERP.Assets.Entities.AssetRepair>().AsQueryable());

        var accRepo = Substitute.For<IRepository<Account, Guid>>();
        var expenseAcc = new Account(expenseAccId, companyId, "5200", "Repairs Expense", MyERP.Accounting.AccountType.Expense);
        accRepo.GetQueryableAsync().Returns(new[] { expenseAcc }.AsQueryable());

        var asyncExecuter = Substitute.For<Volo.Abp.Linq.IAsyncQueryableExecuter>();
        asyncExecuter.FirstOrDefaultAsync(
                Arg.Any<IQueryable<PurchaseInvoice>>(),
                Arg.Any<Expression<Func<PurchaseInvoice, bool>>>(),
                Arg.Any<CancellationToken>())
            .Returns(ci => ci.ArgAt<IQueryable<PurchaseInvoice>>(0)
                .FirstOrDefault(ci.ArgAt<Expression<Func<PurchaseInvoice, bool>>>(1)));

        var authService = Substitute.For<Volo.Abp.Authorization.IAbpAuthorizationService>();
        authService.AuthorizeAsync(
                Arg.Any<System.Security.Claims.ClaimsPrincipal>(),
                Arg.Any<object?>(),
                Arg.Any<string>())
            .Returns(Microsoft.AspNetCore.Authorization.AuthorizationResult.Success());
        authService.AuthorizeAsync(
                Arg.Any<System.Security.Claims.ClaimsPrincipal>(),
                Arg.Any<object?>(),
                Arg.Any<IEnumerable<Microsoft.AspNetCore.Authorization.IAuthorizationRequirement>>())
            .Returns(Microsoft.AspNetCore.Authorization.AuthorizationResult.Success());
        authService.CurrentPrincipal.Returns(new System.Security.Claims.ClaimsPrincipal());

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<Volo.Abp.Linq.IAsyncQueryableExecuter>().Returns(asyncExecuter);
        lazy.LazyGetRequiredService<Microsoft.AspNetCore.Authorization.IAuthorizationService>().Returns(authService);

        var svc = new MyERP.Assets.AssetRepairAppService(
            repairRepo,
            Substitute.For<IRepository<MyERP.Assets.Entities.Asset, Guid>>(),
            Substitute.For<IRepository<MyERP.Assets.Entities.AssetActivity, Guid>>(),
            piRepo,
            jeRepo,
            new MyERP.AssetRepairMapper(),
            null!,
            accountRepository: accRepo)
        {
            LazyServiceProvider = lazy,
        };

        var accounts = await svc.GetExpenseAccountsForPurchaseInvoiceAsync(origPi.Id);
        accounts.Count.ShouldBe(1);
        accounts[0].AccountId.ShouldBe(expenseAccId);
        accounts[0].UnallocatedAmount.ShouldBe(600.00m);
    }

    [Fact]
    public async Task ErpSettings_StockGroup_IncludesAllowToEditStockUomQtyForPurchase_PR73141()
    {
        var settingProvider = Substitute.For<Volo.Abp.Settings.ISettingProvider>();
        settingProvider.GetOrNullAsync(MyERP.Settings.MyERPSettings.Stock.AllowToEditStockUomQtyForPurchase).Returns("true");
        var svc = new MyERP.Settings.ErpSettingsAppService(
            settingProvider,
            Substitute.For<ISettingManager>());

        var group = await svc.GetGroupAsync("Stock");
        group.ShouldContainKey(MyERP.Settings.MyERPSettings.Stock.AllowToEditStockUomQtyForPurchase);
        group[MyERP.Settings.MyERPSettings.Stock.AllowToEditStockUomQtyForPurchase].ShouldBe("true");
    }

    [Fact]
    public async Task PurchaseInvoice_DebitNoteValidation_CountsOnlyCapitalizedRepairsAndBlocksExcess_PR71736_PR73103()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var expenseAccId = Guid.NewGuid();
        var payableAccId = Guid.NewGuid();

        var origPi = new PurchaseInvoice(
            Guid.NewGuid(), companyId, supplierId, "PI-2026-100", new DateTime(2026, 6, 1));
        origPi.AddItem(Guid.NewGuid(), "Repair Service", 1m, 1000m, 0m);
        origPi.Submit();
        origPi.Post();

        var debitNote = new PurchaseInvoice(
            Guid.NewGuid(), companyId, supplierId, "PI-RET-100", new DateTime(2026, 6, 5))
        {
            IsReturn = true,
            ReturnAgainstId = origPi.Id,
        };

        var origJe = new JournalEntry(
            Guid.NewGuid(), companyId, Guid.NewGuid(), new DateTime(2026, 6, 1))
        {
            ReferenceType = "PurchaseInvoice",
            ReferenceId = origPi.Id,
        };
        origJe.AddLine(expenseAccId, 1000m, isDebit: true);
        origJe.AddLine(payableAccId, 1000m, isDebit: false);
        origJe.Post();

        var dnJe700 = new JournalEntry(
            Guid.NewGuid(), companyId, Guid.NewGuid(), new DateTime(2026, 6, 5))
        {
            ReferenceType = "PurchaseInvoice",
            ReferenceId = debitNote.Id,
        };
        dnJe700.AddLine(payableAccId, 700m, isDebit: true);
        dnJe700.AddLine(expenseAccId, 700m, isDebit: false);
        dnJe700.Post();

        // Non-capitalized completed repair of 800 should NOT block a 700 return (PR #73103)
        var nonCapRepair = new MyERP.Assets.Entities.AssetRepair(
            Guid.NewGuid(), "AR-NONCAP-1", companyId, Guid.NewGuid())
        {
            CapitalizeRepairCost = false,
            FailureDate = new DateTime(2026, 6, 2),
            CompletionDate = new DateTime(2026, 6, 2),
        };
        nonCapRepair.AddInvoice(Guid.NewGuid(), origPi.Id, 800m, origPi.InvoiceNumber, expenseAccId);
        nonCapRepair.Complete();

        var repairs = new List<MyERP.Assets.Entities.AssetRepair> { nonCapRepair };
        var repairRepo = Substitute.For<IRepository<MyERP.Assets.Entities.AssetRepair, Guid>>();
        repairRepo.WithDetailsAsync(Arg.Any<Expression<Func<MyERP.Assets.Entities.AssetRepair, object>>[]>())
            .Returns(_ => Task.FromResult(repairs.AsQueryable()));
        repairRepo.GetQueryableAsync().Returns(_ => Task.FromResult(repairs.AsQueryable()));

        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { origPi, debitNote }.AsQueryable()));
        piRepo.FindAsync(origPi.Id).Returns(Task.FromResult<PurchaseInvoice?>(origPi));

        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { origJe }.AsQueryable()));

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IRepository<MyERP.Assets.Entities.AssetRepair, Guid>>().Returns(repairRepo);
        lazy.LazyGetService<IRepository<JournalEntry, Guid>>().Returns(jeRepo);

        var svc = new MyERP.Purchasing.PurchaseInvoiceAppService(
            piRepo,
            Substitute.For<IRepository<MyERP.Purchasing.Entities.PurchaseOrder, Guid>>(),
            Substitute.For<IRepository<MyERP.Purchasing.Entities.Supplier, Guid>>(),
            Substitute.For<IRepository<MyERP.Tax.Entities.TransactionTaxRow, Guid>>(),
            Substitute.For<IRepository<MyERP.Accounting.Entities.PaymentScheduleEntry, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>(),
            Substitute.For<IRepository<MyERP.Accounting.Entities.FiscalYear, Guid>>(),
            Substitute.For<IRepository<MyERP.Inventory.Entities.Item, Guid>>(),
            null!, null!, null!, null!, null!, null!, null!, null!)
        {
            LazyServiceProvider = lazy,
        };

        await svc.ValidateDebitNoteAgainstCapitalizedAssetRepairsAsync(debitNote, dnJe700);

        // Adding a capitalized completed repair of 400 leaves only 600 returnable -> 700 return must throw (PR #71736)
        var capRepair = new MyERP.Assets.Entities.AssetRepair(
            Guid.NewGuid(), "AR-CAP-1", companyId, Guid.NewGuid())
        {
            CapitalizeRepairCost = true,
            FailureDate = new DateTime(2026, 6, 3),
            CompletionDate = new DateTime(2026, 6, 3),
        };
        capRepair.AddInvoice(Guid.NewGuid(), origPi.Id, 400m, origPi.InvoiceNumber, expenseAccId);
        capRepair.Complete();
        repairs.Add(capRepair);

        var ex = await Should.ThrowAsync<BusinessException>(
            () => svc.ValidateDebitNoteAgainstCapitalizedAssetRepairsAsync(debitNote, dnJe700));
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Only 600.00 can be returned");

        // Returning exactly 600 succeeds
        var dnJe600 = new JournalEntry(
            Guid.NewGuid(), companyId, Guid.NewGuid(), new DateTime(2026, 6, 5))
        {
            ReferenceType = "PurchaseInvoice",
            ReferenceId = debitNote.Id,
        };
        dnJe600.AddLine(payableAccId, 600m, isDebit: true);
        dnJe600.AddLine(expenseAccId, 600m, isDebit: false);
        dnJe600.Post();

        await svc.ValidateDebitNoteAgainstCapitalizedAssetRepairsAsync(debitNote, dnJe600);
    }

    [Fact]
    public void Bom_ValidateSecondaryItemsValuationTypes_ForbidsMixingPercentageWithOwnCost_PR73026()
    {
        var companyId = Guid.NewGuid();
        var bom = new MyERP.Manufacturing.Entities.BillOfMaterials(
            Guid.NewGuid(), companyId, "BOM-MIX-001", Guid.NewGuid());

        // Mixing ValuationRate + Manual is allowed
        bom.AddSecondaryItem(new MyERP.Manufacturing.Entities.BomSecondaryItem(
            Guid.NewGuid(), bom.Id, Guid.NewGuid(), MyERP.Manufacturing.SecondaryItemType.Scrap, 1m)
        {
            ValuationType = MyERP.Manufacturing.SecondaryItemValuationType.ValuationRate,
        });
        bom.AddSecondaryItem(new MyERP.Manufacturing.Entities.BomSecondaryItem(
            Guid.NewGuid(), bom.Id, Guid.NewGuid(), MyERP.Manufacturing.SecondaryItemType.ByProduct, 1m)
        {
            ValuationType = MyERP.Manufacturing.SecondaryItemValuationType.Manual,
            Rate = 10m,
        });
        Should.NotThrow(() => bom.ValidateSecondaryItemsValuationTypes());

        // Adding PercentageOfComponentCost alongside own-cost rows must throw
        bom.AddSecondaryItem(new MyERP.Manufacturing.Entities.BomSecondaryItem(
            Guid.NewGuid(), bom.Id, Guid.NewGuid(), MyERP.Manufacturing.SecondaryItemType.CoProduct, 1m)
        {
            ValuationType = MyERP.Manufacturing.SecondaryItemValuationType.PercentageOfComponentCost,
            CostAllocationPercentage = 20m,
        });
        var ex = Should.Throw<BusinessException>(() => bom.ValidateSecondaryItemsValuationTypes());
        (ex.Data["title"]?.ToString() ?? string.Empty).ShouldBe("Mixed Valuation Types");

        // BomCreatorService rejects mixing on same node, allows different types on separate nodes
        var sameNodeMixed = new[]
        {
            new MyERP.Manufacturing.DomainServices.BomCreatorSecondaryItemInput(0, "Co-Product", "CO-1", 1m, "Unit", "% of Component Cost", 20m, 0m, 0m),
            new MyERP.Manufacturing.DomainServices.BomCreatorSecondaryItemInput(0, "Scrap", "SCRAP-1", 1m, "Unit", "Manual", 0m, 15m, 0m),
        };
        Should.Throw<BusinessException>(() =>
            MyERP.Manufacturing.DomainServices.BomCreatorService.ValidateAndNormalizeSecondaryItems(
                isProcessManufacturing: false,
                rootLevelName: "FG-1",
                rootProcessLossPercentage: 0m,
                nodeItemCodeByNodeId: new Dictionary<int, string> { [0] = "FG-1", [1] = "SUB-1" },
                levelNameByNodeId: new Dictionary<int, string> { [0] = "FG-1", [1] = "SUB-1" },
                partProcessLossByNodeId: null,
                assemblyNodeIds: new HashSet<int> { 1 },
                secondaryItems: sameNodeMixed));

        var separateNodes = new[]
        {
            new MyERP.Manufacturing.DomainServices.BomCreatorSecondaryItemInput(0, "Co-Product", "CO-1", 1m, "Unit", "% of Component Cost", 20m, 0m, 0m),
            new MyERP.Manufacturing.DomainServices.BomCreatorSecondaryItemInput(1, "Scrap", "SCRAP-1", 1m, "Unit", "Manual", 0m, 15m, 0m),
        };
        var normalized = MyERP.Manufacturing.DomainServices.BomCreatorService.ValidateAndNormalizeSecondaryItems(
            isProcessManufacturing: false,
            rootLevelName: "FG-1",
            rootProcessLossPercentage: 0m,
            nodeItemCodeByNodeId: new Dictionary<int, string> { [0] = "FG-1", [1] = "SUB-1" },
            levelNameByNodeId: new Dictionary<int, string> { [0] = "FG-1", [1] = "SUB-1" },
            partProcessLossByNodeId: null,
            assemblyNodeIds: new HashSet<int> { 1 },
            secondaryItems: separateNodes);
        normalized.Count.ShouldBe(2);
    }

    [Fact]
    public void Asset_ExtendedLifeProRata_PreservesMonthEndAfterLeapFebruaryAndFinanceBookFractional_PR71739_PR73149()
    {
        // ERPNext PR #73149 test cases: available_for_use 2026-08-30, opening 2 periods, first posting 2026-10-31
        foreach (var (initialMonths, increase, expectedLastDate) in new[]
        {
            (18, 1, new DateTime(2028, 3, 31)),
            (17, 2, new DateTime(2028, 3, 30)),
        })
        {
            var asset = new MyERP.Assets.Entities.Asset(
                Guid.NewGuid(), Guid.NewGuid(), "AST-EXT-1", "Turbine",
                new DateTime(2026, 8, 30), 180000m)
            {
                AvailableForUseDate = new DateTime(2026, 8, 30),
                CalculateDepreciation = true,
                DepreciationMethod = MyERP.Assets.DepreciationMethod.StraightLine,
                UsefulLifeMonths = initialMonths,
                FrequencyMonths = 1,
                DepreciationStartDate = new DateTime(2026, 10, 31),
                OpeningAccumulatedDepreciation = 10000m,
                OpeningNumberOfBookedDepreciations = 2,
                ValueAfterDepreciation = 170000m,
            };
            asset.GenerateDepreciationSchedule();

            asset.ApplyRepairCapitalization(550m, increase);

            var rows = asset.DepreciationSchedule.OrderBy(r => r.ScheduleDate).ToList();
            rows.Count.ShouldBe(18);
            rows[^1].ScheduleDate.Date.ShouldBe(expectedLastDate);
            rows[^1].AccumulatedDepreciation.ShouldBe(180550m);
        }

        // ERPNext PR #71739: finance book with fractional life extension (6 months on 12-month frequency)
        var fbAsset = new MyERP.Assets.Entities.Asset(
            Guid.NewGuid(), Guid.NewGuid(), "AST-EXT-FB", "Press",
            new DateTime(2030, 1, 1), 24000m)
        {
            AvailableForUseDate = new DateTime(2030, 1, 1),
            CalculateDepreciation = true,
            DepreciationMethod = MyERP.Assets.DepreciationMethod.StraightLine,
            UsefulLifeMonths = 24,
            FrequencyMonths = 12,
            DepreciationStartDate = new DateTime(2030, 12, 31),
            ValueAfterDepreciation = 24000m,
        };
        var detail = new MyERP.Assets.Entities.AssetDepreciationDetail(
            Guid.NewGuid(), fbAsset.Id, MyERP.Assets.DepreciationMethod.StraightLine, 2, 12, 24000m)
        {
            DepreciationStartDate = new DateTime(2030, 12, 31),
            ValueAfterDepreciation = 24000m,
        };
        fbAsset.DepreciationDetails.Add(detail);
        fbAsset.GenerateDepreciationSchedule();

        fbAsset.ApplyRepairCapitalization(6000m, increaseInUsefulLifeMonths: 6);

        var fbRows = fbAsset.DepreciationSchedule.OrderBy(r => r.ScheduleDate).ToList();
        fbRows.Count.ShouldBe(3);
        fbRows[^1].ScheduleDate.Date.ShouldBe(new DateTime(2032, 6, 30));
        fbRows[^1].AccumulatedDepreciation.ShouldBe(30000m);
    }

    [Fact]
    public async Task StockReservation_WorkOrder_PreservesTransferReservationAndConsumesItFirst_PR73130()
    {
        var companyId = Guid.NewGuid();
        var woId = Guid.NewGuid();
        var woItemId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var sharedWhId = Guid.NewGuid();
        var otherWhId = Guid.NewGuid();

        var sourceSre = new MyERP.Inventory.Entities.StockReservationEntry(
            Guid.NewGuid(), companyId, itemId, sharedWhId, "WorkOrder", woId, 10m, 10m)
        {
            VoucherDetailId = woItemId,
        };
        sourceSre.Submit();

        var transferSre = new MyERP.Inventory.Entities.StockReservationEntry(
            Guid.NewGuid(), companyId, itemId, sharedWhId, "WorkOrder", woId, 6m, 6m)
        {
            VoucherDetailId = woItemId,
            FromVoucherType = "StockEntry",
            FromVoucherId = Guid.NewGuid(),
        };
        transferSre.Submit();

        var sres = new List<MyERP.Inventory.Entities.StockReservationEntry> { sourceSre, transferSre };
        var sreRepo = Substitute.For<IRepository<MyERP.Inventory.Entities.StockReservationEntry, Guid>>();
        sreRepo.GetQueryableAsync().Returns(_ => Task.FromResult(sres.AsQueryable()));
        sreRepo.InsertAsync(Arg.Any<MyERP.Inventory.Entities.StockReservationEntry>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var inserted = ci.Arg<MyERP.Inventory.Entities.StockReservationEntry>();
                sres.Add(inserted);
                return Task.FromResult(inserted);
            });

        var mgr = new MyERP.Inventory.DomainServices.StockReservationManager(
            sreRepo,
            Substitute.For<IRepository<MyERP.Inventory.Entities.Bin, Guid>>(),
            Substitute.For<IRepository<MyERP.Inventory.Entities.StockLedgerEntry, Guid>>());

        // Transferring 10 from sharedWhId -> otherWhId must only mark sourceSre as transferred, never transferSre
        await mgr.ApplyWorkOrderTransferAsync(
            woId, itemId, sharedWhId, 10m, workOrderItemId: woItemId, targetWarehouseId: otherWhId, stockEntryId: Guid.NewGuid());

        sourceSre.TransferredQty.ShouldBe(10m);
        transferSre.TransferredQty.ShouldBe(0m);

        // Consuming 5 from sharedWhId must consume transferSre FIRST before sourceSre
        await mgr.ApplyWorkOrderConsumptionAsync(woId, itemId, sharedWhId, 5m, workOrderItemId: woItemId);

        transferSre.ConsumedQty.ShouldBe(5m);
        sourceSre.ConsumedQty.ShouldBe(0m);
    }

    [Fact]
    public async Task Asset_AllocatePurchaseAmounts_AndLandedCostDraftUpdate_SumToExactRowAmount_PR71734()
    {
        // Running-total rounding distributes 100.00 across 3 assets without losing 0.01
        var allocated = MyERP.Assets.DomainServices.AssetLifecycleManager.AllocateAssetPurchaseAmounts(
            100m / 3m, new[] { 1m, 1m, 1m });
        allocated.ShouldBe(new[] { 33.33m, 33.34m, 33.33m });
        allocated.Sum().ShouldBe(100.00m);

        // End-to-end LandedCostAssetService.UpdateDraftAssetsAsync across 3 draft assets for one PR row
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var pr = new MyERP.Purchasing.Entities.PurchaseReceipt(
            Guid.NewGuid(), companyId, Guid.NewGuid(), Guid.NewGuid(), "PR-LCV-001", new DateTime(2026, 7, 1));
        pr.AddItem(itemId, "CNC Lathe", 3m, 30m, 0m);
        var prItem = pr.Items[0];
        prItem.LandedCostVoucherAmount = 10m; // Base 90 + LCV 10 = 100 across 3 assets

        var lcv = new MyERP.Inventory.Entities.LandedCostVoucher(Guid.NewGuid(), companyId, new DateTime(2026, 7, 2));
        lcv.AddItem(pr.Id, "PurchaseReceipt", itemId, 3m, 90m, "CNC Lathe", applicableCharges: 10m);

        var fixedAssetItem = new MyERP.Inventory.Entities.Item(
            itemId, companyId, "FA-LATHE", "CNC Lathe", MyERP.Inventory.ItemType.FixedAsset);
        var draftAssets = Enumerable.Range(1, 3).Select(i => new MyERP.Assets.Entities.Asset(
            Guid.NewGuid(), companyId, $"AST-00{i}", $"CNC Lathe {i}", new DateTime(2026, 7, 1), 30m)
        {
            ItemId = itemId,
            AssetQuantity = 1,
            PurchaseReceiptId = pr.Id,
            PurchaseReceiptItemId = prItem.Id,
        }).ToList();

        var itemRepo = Substitute.For<IRepository<MyERP.Inventory.Entities.Item, Guid>>();
        itemRepo.GetListAsync(Arg.Any<Expression<Func<MyERP.Inventory.Entities.Item, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<MyERP.Inventory.Entities.Item> { fixedAssetItem }));

        var assetRepo = Substitute.For<IRepository<MyERP.Assets.Entities.Asset, Guid>>();
        assetRepo.WithDetailsAsync(Arg.Any<Expression<Func<MyERP.Assets.Entities.Asset, object>>[]>())
            .Returns(Task.FromResult(draftAssets.AsQueryable()));
        assetRepo.GetQueryableAsync().Returns(Task.FromResult(draftAssets.AsQueryable()));

        var prRepo = Substitute.For<IRepository<MyERP.Purchasing.Entities.PurchaseReceipt, Guid>>();
        prRepo.FindAsync(pr.Id, true, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<MyERP.Purchasing.Entities.PurchaseReceipt?>(pr));

        var prItemRepo = Substitute.For<IRepository<MyERP.Purchasing.Entities.PurchaseReceiptItem, Guid>>();
        prItemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { prItem }.AsQueryable()));

        var lcvAssetSvc = new MyERP.Inventory.DomainServices.LandedCostAssetService(
            itemRepo,
            assetRepo,
            Substitute.For<IRepository<MyERP.Assets.Entities.AssetCategory, Guid>>(),
            prRepo,
            prItemRepo,
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            Substitute.For<IRepository<MyERP.Purchasing.Entities.PurchaseInvoiceItem, Guid>>());

        await lcvAssetSvc.UpdateDraftAssetsAsync(lcv);

        draftAssets.Sum(a => a.PurchaseAmount).ShouldBe(100.00m);
        draftAssets.Select(a => a.PurchaseAmount).OrderBy(x => x).ToList().ShouldBe(new[] { 33.33m, 33.33m, 33.34m });
    }

    [Fact]
    public void AgingBucketService_AllocateFutureAndDraftPayments_SortsByPostingDateThenReference_PR73048()
    {
        var payments = new[]
        {
            new MyERP.Accounting.DomainServices.AgingPendingPayment
            {
                IsDraft = false, Amount = 700m, BaseAmount = 700m, Reference = "PE-002", PostingDate = new DateTime(2027, 2, 15),
            },
            new MyERP.Accounting.DomainServices.AgingPendingPayment
            {
                IsDraft = false, Amount = 600m, BaseAmount = 600m, Reference = "PE-001", PostingDate = new DateTime(2027, 2, 5),
            },
            new MyERP.Accounting.DomainServices.AgingPendingPayment
            {
                IsDraft = true, Amount = 300m, BaseAmount = 300m, Reference = "PDC-B", PostingDate = new DateTime(2027, 2, 20),
            },
            new MyERP.Accounting.DomainServices.AgingPendingPayment
            {
                IsDraft = true, Amount = 250m, BaseAmount = 250m, Reference = "PDC-A", PostingDate = new DateTime(2027, 2, 20),
            },
        };

        // Outstanding 1000: PE-001 (Feb 5, 600) allocates first, then PE-002 (Feb 15) takes remaining 400
        var res = MyERP.Accounting.DomainServices.AgingBucketService.AllocateFutureAndDraftPayments(1000m, payments);
        res.FutureAmount.ShouldBe(1000m);
        res.FutureRef.ShouldBe("PE-001/2027-02-05, PE-002/2027-02-15");
        res.RemainingBalance.ShouldBe(0m);

        // Draft payments on same date tie-break by reference (PDC-A before PDC-B)
        var draftOnly = new[]
        {
            new MyERP.Accounting.DomainServices.AgingPendingPayment
            {
                IsDraft = true, Amount = 300m, BaseAmount = 300m, Reference = "PDC-B", PostingDate = new DateTime(2027, 2, 20),
            },
            new MyERP.Accounting.DomainServices.AgingPendingPayment
            {
                IsDraft = true, Amount = 250m, BaseAmount = 250m, Reference = "PDC-A", PostingDate = new DateTime(2027, 2, 20),
            },
        };
        var draftRes = MyERP.Accounting.DomainServices.AgingBucketService.AllocateFutureAndDraftPayments(400m, draftOnly);
        draftRes.DraftPaymentAmount.ShouldBe(400m);
        draftRes.DraftPaymentRef.ShouldBe("PDC-A/2027-02-20, PDC-B/2027-02-20");
    }

    [Fact]
    public void ProductionPlan_CombineFetchedSalesOrderItems_KeepsSoSequenceAndBundleRule_PR73011()
    {
        var soId = Guid.NewGuid();
        var whId = Guid.NewGuid();
        var bom0 = Guid.NewGuid();
        var bomComp1 = Guid.NewGuid();
        var bomComp2 = Guid.NewGuid();
        var bom1 = Guid.NewGuid();
        var fg0 = Guid.NewGuid();
        var comp1 = Guid.NewGuid();
        var comp2 = Guid.NewGuid();
        var fg1 = Guid.NewGuid();
        var bundleId = Guid.NewGuid();

        // Simulate ERPs returning SO items first, then packed bundle items separately (out of sequence)
        var rows = new[]
        {
            new MyERP.Manufacturing.DomainServices.FetchedSalesOrderPlanRow(soId, Guid.NewGuid(), fg0, whId, bom0, 1m, null, SalesOrderItemIdx: 1),
            new MyERP.Manufacturing.DomainServices.FetchedSalesOrderPlanRow(soId, Guid.NewGuid(), fg1, whId, bom1, 1m, null, SalesOrderItemIdx: 3),
            new MyERP.Manufacturing.DomainServices.FetchedSalesOrderPlanRow(soId, Guid.NewGuid(), comp2, whId, bomComp2, 2m, bundleId, SalesOrderItemIdx: 2, PackedItemIdx: 2),
            new MyERP.Manufacturing.DomainServices.FetchedSalesOrderPlanRow(soId, Guid.NewGuid(), comp1, whId, bomComp1, 2m, bundleId, SalesOrderItemIdx: 2, PackedItemIdx: 1),
        };

        var uncombined = MyERP.Manufacturing.DomainServices.ProductionPlanMaterialPlanningService
            .CombineFetchedSalesOrderItems(rows, combineItems: false);
        uncombined.Select(r => r.ItemId).ToList().ShouldBe(new[] { fg0, comp1, comp2, fg1 });

        // Combining a bundle component row + direct SO row of the same item clears ProductBundleItemId
        var mixedRows = new[]
        {
            new MyERP.Manufacturing.DomainServices.FetchedSalesOrderPlanRow(soId, Guid.NewGuid(), comp1, whId, bomComp1, 10m, bundleId, SalesOrderItemIdx: 1, PackedItemIdx: 1),
            new MyERP.Manufacturing.DomainServices.FetchedSalesOrderPlanRow(soId, Guid.NewGuid(), comp1, whId, bomComp1, 20m, null, SalesOrderItemIdx: 2),
        };
        var combinedMixed = MyERP.Manufacturing.DomainServices.ProductionPlanMaterialPlanningService
            .CombineFetchedSalesOrderItems(mixedRows, combineItems: true);
        combinedMixed.Count.ShouldBe(1);
        combinedMixed[0].PlannedQty.ShouldBe(30m);
        combinedMixed[0].ProductBundleItemId.ShouldBeNull();

        // Combining two rows of the SAME bundle keeps ProductBundleItemId
        var sameBundleRows = new[]
        {
            new MyERP.Manufacturing.DomainServices.FetchedSalesOrderPlanRow(soId, Guid.NewGuid(), comp1, whId, bomComp1, 5m, bundleId, SalesOrderItemIdx: 1, PackedItemIdx: 1),
            new MyERP.Manufacturing.DomainServices.FetchedSalesOrderPlanRow(Guid.NewGuid(), Guid.NewGuid(), comp1, whId, bomComp1, 7m, bundleId, SalesOrderItemIdx: 1, PackedItemIdx: 1),
        };
        var combinedSameBundle = MyERP.Manufacturing.DomainServices.ProductionPlanMaterialPlanningService
            .CombineFetchedSalesOrderItems(sameBundleRows, combineItems: true);
        combinedSameBundle.Count.ShouldBe(1);
        combinedSameBundle[0].PlannedQty.ShouldBe(12m);
        combinedSameBundle[0].ProductBundleItemId.ShouldBe(bundleId);
    }

    [Fact]
    public void StockEntryManager_IsCostedOutOfFinishedItem_IdentifiesOwnCostSecondaryRowsForRepost_PR73022()
    {
        var companyId = Guid.NewGuid();
        var fgWhId = Guid.NewGuid();
        var entry = new MyERP.Inventory.Entities.StockEntry(
            Guid.NewGuid(), companyId, MyERP.Inventory.StockEntryType.Manufacture, new DateTime(2026, 7, 1));

        var fgRow = entry.AddItem(Guid.NewGuid(), 10m, targetWarehouseId: fgWhId, valuationRate: 100m, isFinishedItem: true);
        var manualSecRow = entry.AddItem(
            Guid.NewGuid(), 2m, targetWarehouseId: fgWhId, valuationRate: 25m,
            secondaryItemType: "Scrap", valuationType: MyERP.Manufacturing.SecondaryItemValuationType.Manual);
        var valRateSecRow = entry.AddItem(
            Guid.NewGuid(), 2m, targetWarehouseId: fgWhId, valuationRate: 30m,
            secondaryItemType: "By-Product", valuationType: MyERP.Manufacturing.SecondaryItemValuationType.ValuationRate);
        var pctSecRow = entry.AddItem(
            Guid.NewGuid(), 2m, targetWarehouseId: fgWhId, valuationRate: 40m,
            secondaryItemType: "Co-Product", valuationType: MyERP.Manufacturing.SecondaryItemValuationType.PercentageOfComponentCost,
            bomSecondaryItemId: Guid.NewGuid());

        MyERP.Inventory.DomainServices.StockEntryManager.IsCostedOutOfFinishedItem(fgRow).ShouldBeFalse();
        MyERP.Inventory.DomainServices.StockEntryManager.IsCostedOutOfFinishedItem(manualSecRow).ShouldBeTrue();
        MyERP.Inventory.DomainServices.StockEntryManager.IsCostedOutOfFinishedItem(valRateSecRow).ShouldBeTrue();
        MyERP.Inventory.DomainServices.StockEntryManager.IsCostedOutOfFinishedItem(pctSecRow).ShouldBeFalse();
    }

    private static CompanySettingsCache CreateCompanySettingsCache(IRepository<Company, Guid> companyRepo)
    {
        var cache = Substitute.For<IDistributedCache<CompanySettingsCacheItem>>();
        cache.GetOrAddAsync(
                Arg.Any<string>(),
                Arg.Any<Func<Task<CompanySettingsCacheItem>>>(),
                Arg.Any<Func<Microsoft.Extensions.Caching.Distributed.DistributedCacheEntryOptions>?>(),
                Arg.Any<bool?>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>())
            .Returns(async ci => (CompanySettingsCacheItem?)await ci.ArgAt<Func<Task<CompanySettingsCacheItem>>>(1)());
        return new CompanySettingsCache(companyRepo, cache);
    }
}
