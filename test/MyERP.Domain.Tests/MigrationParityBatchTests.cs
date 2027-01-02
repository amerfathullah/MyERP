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
