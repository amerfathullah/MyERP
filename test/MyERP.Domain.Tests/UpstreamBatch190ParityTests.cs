using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Dtos;
using MyERP.EInvoice;
using MyERP.EInvoice.Entities;
using MyERP.Inventory.Entities;
using MyERP.Projects.Entities;
using MyERP.Purchasing;
using MyERP.Purchasing.DomainServices;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.Linq;
using Volo.Abp.MultiTenancy;
using Volo.Abp.Settings;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext &amp; MyInvois parity tests (Batch 190):
/// - Reject inverted FromDate &gt; ToDate across all EInvoiceAppService report/consolidation/log endpoints
/// - Filter GetConsolidationsAsync by FromDate/ToDate when supplied
/// - Reject foreign-company Projects in SubcontractingAppService CreateOrderAsync and CreateReceiptAsync
/// - Reject group Cost Centers and group Accounts in SubcontractingAppService CreateReceiptAsync
/// </summary>
public class UpstreamBatch190ParityTests
{
    private static IAbpLazyServiceProvider CreateBaseLazyProvider()
    {
        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var tenant = Substitute.For<ICurrentTenant>();

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<Func<IServiceProvider, object>>()).Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentTenant>().Returns(tenant);
        lazy.LazyGetService<ICurrentTenant>(Arg.Any<Func<IServiceProvider, object>>()).Returns(tenant);
        return lazy;
    }

    private static EInvoiceAppService CreateEInvoiceAppService(
        IRepository<EInvoiceConsolidation, Guid>? consolRepo = null,
        IRepository<SalesInvoice, Guid>? salesRepo = null,
        IRepository<Customer, Guid>? custRepo = null,
        IAbpLazyServiceProvider? lazy = null)
    {
        return new EInvoiceAppService(
            null!,
            null!,
            null!,
            null!,
            null!,
            null!,
            Substitute.For<IRepository<EInvoiceSubmission, Guid>>(),
            consolRepo ?? Substitute.For<IRepository<EInvoiceConsolidation, Guid>>(),
            Substitute.For<IRepository<LhdnSuccessLog, Guid>>(),
            salesRepo ?? Substitute.For<IRepository<SalesInvoice, Guid>>(),
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            custRepo ?? Substitute.For<IRepository<Customer, Guid>>(),
            Substitute.For<IRepository<Supplier, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>(),
            Substitute.For<ISettingProvider>())
        {
            LazyServiceProvider = lazy ?? CreateBaseLazyProvider(),
        };
    }

    [Fact]
    public async Task EInvoiceEndpoints_RejectInvertedDateRange()
    {
        var service = CreateEInvoiceAppService();
        var from = new DateTime(2026, 6, 30);
        var to = new DateTime(2026, 6, 1);

        var exSales = await Should.ThrowAsync<BusinessException>(() => service.GetSalesStatusReportAsync(new LhdnStatusReportRequestDto
        {
            FromDate = from,
            ToDate = to,
        }));
        exSales.Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        var exPurchase = await Should.ThrowAsync<BusinessException>(() => service.GetPurchaseStatusReportAsync(new LhdnStatusReportRequestDto
        {
            FromDate = from,
            ToDate = to,
        }));
        exPurchase.Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        var exCand = await Should.ThrowAsync<BusinessException>(() => service.GetConsolidationCandidatesAsync(new GetConsolidationCandidatesInputDto
        {
            FromDate = from,
            ToDate = to,
        }));
        exCand.Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        var exConsol = await Should.ThrowAsync<BusinessException>(() => service.GetConsolidationsAsync(new GetConsolidationsInputDto
        {
            FromDate = from,
            ToDate = to,
        }));
        exConsol.Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        var exLogs = await Should.ThrowAsync<BusinessException>(() => service.GetSuccessLogsAsync(new GetLhdnSuccessLogsInputDto
        {
            FromDate = from,
            ToDate = to,
        }));
        exLogs.Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);
    }

    [Fact]
    public async Task EInvoiceGetConsolidations_FiltersByFromDateAndToDate()
    {
        var companyId = Guid.NewGuid();
        var invMayId = Guid.NewGuid();
        var invJunId = Guid.NewGuid();
        var origMayId = Guid.NewGuid();
        var origJunId = Guid.NewGuid();

        var cMay = new EInvoiceConsolidation(Guid.NewGuid(), companyId, invMayId, origMayId);
        typeof(EInvoiceConsolidation).GetProperty("CreationTime")!.SetValue(cMay, new DateTime(2026, 5, 15));

        var cJun = new EInvoiceConsolidation(Guid.NewGuid(), companyId, invJunId, origJunId);
        typeof(EInvoiceConsolidation).GetProperty("CreationTime")!.SetValue(cJun, new DateTime(2026, 6, 15));

        var siMay = new SalesInvoice(invMayId, companyId, Guid.NewGuid(), "CONSOL-MAY", new DateTime(2026, 5, 15));
        var siJun = new SalesInvoice(invJunId, companyId, Guid.NewGuid(), "CONSOL-JUN", new DateTime(2026, 6, 15));

        var consolRepo = Substitute.For<IRepository<EInvoiceConsolidation, Guid>>();
        consolRepo.GetQueryableAsync().Returns(new[] { cMay, cJun }.AsQueryable());

        var salesRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        salesRepo.GetQueryableAsync().Returns(new[] { siMay, siJun }.AsQueryable());

        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetQueryableAsync().Returns(Array.Empty<Customer>().AsQueryable());

        var executer = Substitute.For<IAsyncQueryableExecuter>();
        executer.CountAsync(Arg.Any<IQueryable<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(ci => ci.Arg<IQueryable<Guid>>().Count());
        executer.ToListAsync(Arg.Any<IQueryable<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(ci => ci.Arg<IQueryable<Guid>>().ToList());
        executer.ToListAsync(Arg.Any<IQueryable<SalesInvoice>>(), Arg.Any<CancellationToken>())
            .Returns(ci => ci.Arg<IQueryable<SalesInvoice>>().ToList());
        executer.ToListAsync(Arg.Any<IQueryable<EInvoiceConsolidation>>(), Arg.Any<CancellationToken>())
            .Returns(ci => ci.Arg<IQueryable<EInvoiceConsolidation>>().ToList());
        executer.ToListAsync(Arg.Any<IQueryable<Customer>>(), Arg.Any<CancellationToken>())
            .Returns(ci => ci.Arg<IQueryable<Customer>>().ToList());

        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetRequiredService<IAsyncQueryableExecuter>().Returns(executer);
        lazy.LazyGetService<IAsyncQueryableExecuter>(Arg.Any<Func<IServiceProvider, object>>()).Returns(executer);

        var service = CreateEInvoiceAppService(consolRepo, salesRepo, custRepo, lazy);

        var res = await service.GetConsolidationsAsync(new GetConsolidationsInputDto
        {
            CompanyId = companyId,
            FromDate = new DateTime(2026, 6, 1),
            ToDate = new DateTime(2026, 6, 30),
            SkipCount = 0,
            MaxResultCount = 10,
        });

        res.TotalCount.ShouldBe(1);
        res.Items.Count.ShouldBe(1);
        res.Items[0].ConsolidatedInvoiceNumber.ShouldBe("CONSOL-JUN");
    }

    [Fact]
    public async Task SubcontractingCreateOrder_RejectsCrossCompanyProject()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var foreignProjId = Guid.NewGuid();
        var supplier = new Supplier(supplierId, companyA, "Subcontractor Co");
        var foreignProj = new Project(foreignProjId, companyB, "PROJ-B", "Foreign Project");

        var supplierRepo = Substitute.For<IRepository<Supplier, Guid>>();
        supplierRepo.GetAsync(supplierId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(supplier);
        var poManager = new PurchaseOrderManager(supplierRepo, null!, null!);

        var projRepo = Substitute.For<IRepository<Project, Guid>>();
        projRepo.FindAsync(foreignProjId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignProj);

        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetRequiredService<IRepository<Supplier, Guid>>().Returns(supplierRepo);
        lazy.LazyGetRequiredService<PurchaseOrderManager>().Returns(poManager);
        lazy.LazyGetService<IRepository<Project, Guid>>().Returns(projRepo);

        var service = new SubcontractingAppService(
            Substitute.For<IRepository<SubcontractingOrder, Guid>>(),
            Substitute.For<IRepository<SubcontractingReceipt, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>(),
            null!,
            null!)
        {
            LazyServiceProvider = lazy,
        };

        var ex = await Should.ThrowAsync<BusinessException>(() => service.CreateOrderAsync(new CreateSubcontractingOrderDto
        {
            CompanyId = companyA,
            SupplierId = supplierId,
            OrderDate = new DateTime(2026, 6, 1),
            ProjectId = foreignProjId,
            Items = [new CreateScoItemDto { ItemId = Guid.NewGuid(), ItemName = "Assembly", Qty = 1m, Rate = 50m }],
        }));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }

    [Fact]
    public async Task SubcontractingCreateReceipt_RejectsForeignProjectGroupCostCenterAndGroupAccount()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var scoId = Guid.NewGuid();
        var foreignProjId = Guid.NewGuid();
        var groupCcId = Guid.NewGuid();
        var groupAccId = Guid.NewGuid();

        var supplier = new Supplier(supplierId, companyA, "Subcontractor Co");
        var sco = new SubcontractingOrder(scoId, companyA, "SCO-001", new DateTime(2026, 6, 1), supplierId);
        var foreignProj = new Project(foreignProjId, companyB, "PROJ-B", "Foreign Project");
        var groupCc = new CostCenter(groupCcId, companyA, "All CC", isGroup: true);
        var groupAcc = new Account(groupAccId, companyA, "5000", "Expense Group", AccountType.Expense) { IsGroup = true };

        var supplierRepo = Substitute.For<IRepository<Supplier, Guid>>();
        supplierRepo.GetAsync(supplierId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(supplier);

        var scoRepo = Substitute.For<IRepository<SubcontractingOrder, Guid>>();
        scoRepo.FindAsync(scoId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(sco);

        var projRepo = Substitute.For<IRepository<Project, Guid>>();
        projRepo.FindAsync(foreignProjId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignProj);

        var ccRepo = Substitute.For<IRepository<CostCenter, Guid>>();
        ccRepo.GetQueryableAsync().Returns(new[] { groupCc }.AsQueryable());

        var accRepo = Substitute.For<IRepository<Account, Guid>>();
        accRepo.GetQueryableAsync().Returns(new[] { groupAcc }.AsQueryable());

        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetRequiredService<IRepository<Supplier, Guid>>().Returns(supplierRepo);
        lazy.LazyGetService<IRepository<Project, Guid>>().Returns(projRepo);
        lazy.LazyGetRequiredService<IRepository<CostCenter, Guid>>().Returns(ccRepo);
        lazy.LazyGetRequiredService<IRepository<Account, Guid>>().Returns(accRepo);

        var service = new SubcontractingAppService(
            scoRepo,
            Substitute.For<IRepository<SubcontractingReceipt, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>(),
            null!,
            null!)
        {
            LazyServiceProvider = lazy,
        };

        var exProj = await Should.ThrowAsync<BusinessException>(() => service.CreateReceiptAsync(new CreateSubcontractingReceiptDto
        {
            CompanyId = companyA,
            SupplierId = supplierId,
            SubcontractingOrderId = scoId,
            PostingDate = new DateTime(2026, 6, 5),
            ProjectId = foreignProjId,
            Items = [new CreateScrItemDto { ItemId = Guid.NewGuid(), ItemName = "Assembly", Qty = 1m, Rate = 50m }],
        }));
        exProj.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);

        var exCc = await Should.ThrowAsync<BusinessException>(() => service.CreateReceiptAsync(new CreateSubcontractingReceiptDto
        {
            CompanyId = companyA,
            SupplierId = supplierId,
            SubcontractingOrderId = scoId,
            PostingDate = new DateTime(2026, 6, 5),
            Items = [new CreateScrItemDto { ItemId = Guid.NewGuid(), ItemName = "Assembly", Qty = 1m, Rate = 50m, CostCenterId = groupCcId }],
        }));
        exCc.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (exCc.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("cannot be a group");

        var exAcc = await Should.ThrowAsync<BusinessException>(() => service.CreateReceiptAsync(new CreateSubcontractingReceiptDto
        {
            CompanyId = companyA,
            SupplierId = supplierId,
            SubcontractingOrderId = scoId,
            PostingDate = new DateTime(2026, 6, 5),
            Items = [new CreateScrItemDto { ItemId = Guid.NewGuid(), ItemName = "Assembly", Qty = 1m, Rate = 50m, ExpenseAccountId = groupAccId }],
        }));
        exAcc.Code.ShouldBe(MyERPDomainErrorCodes.AccountIsGroup);
    }
}
