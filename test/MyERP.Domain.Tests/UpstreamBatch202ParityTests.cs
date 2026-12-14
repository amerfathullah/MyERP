using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Data;
using MyERP.EInvoice.Services;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.MultiTenancy;
using Volo.Abp.ObjectMapping;
using Volo.Abp.Settings;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext &amp; MyInvois parity tests (Batch 202):
/// - BatchAppService.CreateAsync/SplitBatchAsync stamp TenantId (no hardcoded null) and CreateAsync rejects blank/duplicate BatchNo
/// - CompanyAppService.SetupNewCompanyAsync stamps company/current TenantId on all seeded FiscalYear, CostCenters, Warehouses, and ManufacturingSettings
/// - InvoiceDocumentBuilder.NormalizePaymentModeCode supports LHDN codes 07 (Digital Bank) and 08 (Others)
/// </summary>
public class UpstreamBatch202ParityTests
{
    private static IAbpLazyServiceProvider CreateBaseLazyProvider(Guid? tenantId)
    {
        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var tenant = Substitute.For<ICurrentTenant>();
        tenant.Id.Returns(tenantId);
        var mapper = Substitute.For<IObjectMapper>();
        mapper.Map<Batch, BatchDto>(Arg.Any<Batch>())
            .Returns(ci => new BatchDto { Id = ci.Arg<Batch>().Id, BatchNo = ci.Arg<Batch>().BatchNo });

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<Func<IServiceProvider, object>>()).Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentTenant>().Returns(tenant);
        lazy.LazyGetService<ICurrentTenant>(Arg.Any<Func<IServiceProvider, object>>()).Returns(tenant);
        lazy.LazyGetRequiredService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetService<IObjectMapper>(Arg.Any<Func<IServiceProvider, object>>()).Returns(mapper);
        return lazy;
    }

    [Fact]
    public async Task BatchAppService_CreateAsync_StampsTenantId_AndRejectsBlankOrDuplicateBatchNo()
    {
        var tenantId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var existingBatch = new Batch(Guid.NewGuid(), itemId, "BATCH-DUP", tenantId);
        Batch? inserted = null;

        var batchRepo = Substitute.For<IRepository<Batch, Guid>>();
        batchRepo.GetQueryableAsync().Returns(Task.FromResult(new List<Batch> { existingBatch }.AsQueryable()));
        batchRepo.InsertAsync(Arg.Any<Batch>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                inserted = ci.Arg<Batch>();
                return inserted;
            });

        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.FindAsync(itemId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns((Item?)null);

        var lazy = CreateBaseLazyProvider(tenantId);
        lazy.LazyGetRequiredService<IRepository<Item, Guid>>().Returns(itemRepo);
        lazy.LazyGetRequiredService<ISettingProvider>().Returns(Substitute.For<ISettingProvider>());

        var service = new BatchAppService(
            batchRepo,
            Substitute.For<IRepository<StockLedgerEntry, Guid>>(),
            Substitute.For<IRepository<Warehouse, Guid>>(),
            Substitute.For<IStockEntryAppService>())
        {
            LazyServiceProvider = lazy,
        };

        var exBlank = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateBatchDto
        {
            ItemId = itemId,
            BatchNo = "   ",
        }));
        exBlank.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        var exDup = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateBatchDto
        {
            ItemId = itemId,
            BatchNo = " BATCH-DUP ",
        }));
        exDup.Code.ShouldBe(MyERPDomainErrorCodes.DuplicateRecord);

        var dto = await service.CreateAsync(new CreateBatchDto
        {
            ItemId = itemId,
            BatchNo = " BATCH-NEW-202 ",
        });
        dto.BatchNo.ShouldBe("BATCH-NEW-202");
        inserted.ShouldNotBeNull();
        inserted!.TenantId.ShouldBe(tenantId);
    }

    [Fact]
    public async Task CompanyAppService_SetupNewCompanyAsync_StampsTenantIdOnAllSeededEntities()
    {
        var tenantId = Guid.NewGuid();
        var companyId = Guid.NewGuid();
        var company = new Company(companyId, "Tenant Co", tenantId) { CurrencyCode = "MYR" };

        var compRepo = Substitute.For<IRepository<Company, Guid>>();
        compRepo.GetAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);

        var insertedFys = new List<FiscalYear>();
        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.GetQueryableAsync().Returns(Task.FromResult(new List<FiscalYear>().AsQueryable()));
        fyRepo.InsertAsync(Arg.Any<FiscalYear>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => { var e = ci.Arg<FiscalYear>(); insertedFys.Add(e); return e; });

        var insertedCcs = new List<CostCenter>();
        var ccRepo = Substitute.For<IRepository<CostCenter, Guid>>();
        ccRepo.GetQueryableAsync().Returns(Task.FromResult(new List<CostCenter>().AsQueryable()));
        ccRepo.InsertAsync(Arg.Any<CostCenter>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => { var e = ci.Arg<CostCenter>(); insertedCcs.Add(e); return e; });

        var insertedWhs = new List<Warehouse>();
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetQueryableAsync().Returns(Task.FromResult(new List<Warehouse>().AsQueryable()));
        whRepo.InsertAsync(Arg.Any<Warehouse>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => { var e = ci.Arg<Warehouse>(); insertedWhs.Add(e); return e; });

        var insertedMfgs = new List<ManufacturingSettings>();
        var mfgRepo = Substitute.For<IRepository<ManufacturingSettings, Guid>>();
        mfgRepo.GetQueryableAsync().Returns(Task.FromResult(new List<ManufacturingSettings>().AsQueryable()));
        mfgRepo.InsertAsync(Arg.Any<ManufacturingSettings>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => { var e = ci.Arg<ManufacturingSettings>(); insertedMfgs.Add(e); return e; });

        // Pre-existing account skips CoA seeder call while letting all prior seeding complete
        var accRepo = Substitute.For<IRepository<Account, Guid>>();
        accRepo.GetQueryableAsync().Returns(Task.FromResult(
            new List<Account> { new Account(Guid.NewGuid(), companyId, "1100", "Cash", AccountType.Asset, tenantId) }.AsQueryable()));

        var lazy = CreateBaseLazyProvider(tenantId);
        lazy.LazyGetRequiredService<IRepository<FiscalYear, Guid>>().Returns(fyRepo);
        lazy.LazyGetRequiredService<IRepository<CostCenter, Guid>>().Returns(ccRepo);
        lazy.LazyGetRequiredService<IRepository<Warehouse, Guid>>().Returns(whRepo);
        lazy.LazyGetRequiredService<IRepository<ManufacturingSettings, Guid>>().Returns(mfgRepo);
        lazy.LazyGetRequiredService<IRepository<Account, Guid>>().Returns(accRepo);
        lazy.LazyGetRequiredService<MalaysianCoaSeeder>().Returns((MalaysianCoaSeeder)null!);

        var service = new CompanyAppService(compRepo) { LazyServiceProvider = lazy };
        await service.SetupNewCompanyAsync(companyId);

        insertedFys.Count.ShouldBe(1);
        insertedFys[0].TenantId.ShouldBe(tenantId);
        insertedCcs.Count.ShouldBe(2);
        insertedCcs.ShouldAllBe(cc => cc.TenantId == tenantId);
        insertedWhs.Count.ShouldBe(5);
        insertedWhs.ShouldAllBe(wh => wh.TenantId == tenantId);
        insertedMfgs.Count.ShouldBe(1);
        insertedMfgs[0].TenantId.ShouldBe(tenantId);
    }

    [Theory]
    [InlineData("Digital Bank", "07")]
    [InlineData("GXBank Digital Bank", "07")]
    [InlineData("Others", "08")]
    [InlineData("Other", "08")]
    [InlineData("07", "07")]
    [InlineData("08", "08")]
    [InlineData("Bank Transfer", "03")]
    public void InvoiceDocumentBuilder_NormalizePaymentModeCode_MapsDigitalBankAndOthers(string input, string expected)
    {
        InvoiceDocumentBuilder.NormalizePaymentModeCode(input).ShouldBe(expected);
    }
}
