using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Data;
using MyERP.EInvoice;
using MyERP.EInvoice.Entities;
using MyERP.EInvoice.Services;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing.Entities;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.MultiTenancy;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext &amp; MyInvois parity tests (Batch 203):
/// - CompanyAppService.SetupNewCompanyAsync passes tenantId to MalaysianCoaSeeder.SeedAsync and RepairSrbnb stamps company.TenantId
/// - EInvoiceConsolidationService treats LHDN generic B2C TINs (EI00000000020 / EI00000000030) as B2C while rejecting registered B2B TINs
/// </summary>
public class UpstreamBatch203ParityTests
{
    private static IAbpLazyServiceProvider CreateBaseLazyProvider(Guid? tenantId)
    {
        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var tenant = Substitute.For<ICurrentTenant>();
        tenant.Id.Returns(tenantId);

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<Func<IServiceProvider, object>>()).Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentTenant>().Returns(tenant);
        lazy.LazyGetService<ICurrentTenant>(Arg.Any<Func<IServiceProvider, object>>()).Returns(tenant);
        return lazy;
    }

    [Fact]
    public async Task CompanyAppService_SetupNewCompanyAsync_SeedsCoAWithCompanyTenantId()
    {
        var tenantId = Guid.NewGuid();
        var companyId = Guid.NewGuid();
        var company = new Company(companyId, "Tenant Co", tenantId) { CurrencyCode = "MYR" };

        var compRepo = Substitute.For<IRepository<Company, Guid>>();
        compRepo.GetAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);

        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.GetQueryableAsync().Returns(Task.FromResult(new List<FiscalYear>
        {
            new FiscalYear(Guid.NewGuid(), companyId, "FY 2026", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31), tenantId: tenantId),
        }.AsQueryable()));

        var ccRepo = Substitute.For<IRepository<CostCenter, Guid>>();
        ccRepo.GetQueryableAsync().Returns(Task.FromResult(new List<CostCenter>
        {
            new CostCenter(Guid.NewGuid(), companyId, "Main", tenantId: tenantId),
        }.AsQueryable()));

        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetQueryableAsync().Returns(Task.FromResult(new List<Warehouse>
        {
            new Warehouse(Guid.NewGuid(), companyId, "Stores", tenantId: tenantId),
        }.AsQueryable()));

        var mfgRepo = Substitute.For<IRepository<ManufacturingSettings, Guid>>();
        mfgRepo.GetQueryableAsync().Returns(Task.FromResult(new List<ManufacturingSettings>
        {
            new ManufacturingSettings(Guid.NewGuid(), companyId, tenantId: tenantId),
        }.AsQueryable()));

        var insertedAccounts = new List<Account>();
        var accRepo = Substitute.For<IRepository<Account, Guid>>();
        accRepo.GetQueryableAsync().Returns(_ => Task.FromResult(insertedAccounts.AsQueryable()));
        accRepo.AnyAsync(Arg.Any<Expression<Func<Account, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(ci => insertedAccounts.Any(ci.Arg<Expression<Func<Account, bool>>>().Compile()));
        accRepo.InsertAsync(Arg.Any<Account>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => { var a = ci.Arg<Account>(); insertedAccounts.Add(a); return a; });

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var coaSeeder = new MalaysianCoaSeeder(accRepo, guidGen);

        var lazy = CreateBaseLazyProvider(tenantId);
        lazy.LazyGetRequiredService<IRepository<FiscalYear, Guid>>().Returns(fyRepo);
        lazy.LazyGetRequiredService<IRepository<CostCenter, Guid>>().Returns(ccRepo);
        lazy.LazyGetRequiredService<IRepository<Warehouse, Guid>>().Returns(whRepo);
        lazy.LazyGetRequiredService<IRepository<ManufacturingSettings, Guid>>().Returns(mfgRepo);
        lazy.LazyGetRequiredService<IRepository<Account, Guid>>().Returns(accRepo);
        lazy.LazyGetRequiredService<MalaysianCoaSeeder>().Returns(coaSeeder);

        var service = new CompanyAppService(compRepo) { LazyServiceProvider = lazy };
        await service.SetupNewCompanyAsync(companyId);

        insertedAccounts.Count.ShouldBeGreaterThan(10);
        insertedAccounts.ShouldAllBe(a => a.TenantId == tenantId);
    }

    [Fact]
    public async Task EInvoiceConsolidationService_AllowsGenericB2CTin_AndRejectsRegisteredB2BTin()
    {
        EInvoiceConsolidationService.IsRealB2BTin(null).ShouldBeFalse();
        EInvoiceConsolidationService.IsRealB2BTin("").ShouldBeFalse();
        EInvoiceConsolidationService.IsRealB2BTin(EInvoiceConsts.GenericBuyerTin).ShouldBeFalse();
        EInvoiceConsolidationService.IsRealB2BTin("EI00000000030").ShouldBeFalse();
        EInvoiceConsolidationService.IsRealB2BTin("C1234567890").ShouldBeTrue();

        var companyId = Guid.NewGuid();
        var walkInCustId = Guid.NewGuid();
        var b2bCustId = Guid.NewGuid();

        var inv1 = new SalesInvoice(Guid.NewGuid(), companyId, walkInCustId, "POS-001", new DateTime(2026, 6, 15))
        {
            BuyerTin = EInvoiceConsts.GenericBuyerTin,
        };
        inv1.AddItem(Guid.NewGuid(), "Coffee", 1m, 15m, 0m);

        var inv2 = new SalesInvoice(Guid.NewGuid(), companyId, walkInCustId, "POS-002", new DateTime(2026, 6, 15))
        {
            BuyerTin = "EI00000000030",
        };
        inv2.AddItem(Guid.NewGuid(), "Tea", 1m, 10m, 0m);

        var inv3 = new SalesInvoice(Guid.NewGuid(), companyId, walkInCustId, "POS-003", new DateTime(2026, 6, 15))
        {
            BuyerTin = EInvoiceConsts.GenericBuyerTin,
        };
        inv3.AddItem(Guid.NewGuid(), "Juice", 1m, 8m, 0m);

        var b2bInv = new SalesInvoice(Guid.NewGuid(), companyId, b2bCustId, "B2B-001", new DateTime(2026, 6, 15))
        {
            BuyerTin = "C1234567890",
        };
        b2bInv.AddItem(Guid.NewGuid(), "Server", 1m, 500m, 0m);

        var allInvoices = new List<SalesInvoice> { inv1, inv2, inv3, b2bInv };
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.WithDetailsAsync(Arg.Any<Expression<Func<SalesInvoice, object>>[]>())
            .Returns(Task.FromResult(allInvoices.AsQueryable()));

        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetQueryableAsync().Returns(Task.FromResult(new List<Customer>
        {
            new Customer(walkInCustId, companyId, "Walk-In") { Tin = EInvoiceConsts.GenericBuyerTin },
            new Customer(b2bCustId, companyId, "Corp Sdn Bhd") { Tin = "C1234567890" },
        }.AsQueryable()));

        var consolRepo = Substitute.For<IRepository<EInvoiceConsolidation, Guid>>();
        consolRepo.GetListAsync(Arg.Any<Expression<Func<EInvoiceConsolidation, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new List<EInvoiceConsolidation>());

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());

        var svc = new EInvoiceConsolidationService(siRepo, consolRepo, custRepo, guidGen, new MyERP.EInvoice.SequentialDocumentNumberGenerator());

        // Generic B2C TIN invoices consolidate cleanly
        var created = await svc.ConsolidateInvoicesAsync(new List<Guid> { inv1.Id, inv2.Id }, companyId);
        created.Count.ShouldBe(1);

        // Registered B2B TIN still rejected
        var ex = await Should.ThrowAsync<BusinessException>(() =>
            svc.ConsolidateInvoicesAsync(new List<Guid> { inv3.Id, b2bInv.Id }, companyId));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.EInvoiceConsolidationB2BNotAllowed);
    }
}
