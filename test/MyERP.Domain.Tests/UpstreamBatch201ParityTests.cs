using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.EInvoice.Services;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.MultiTenancy;
using Volo.Abp.ObjectMapping;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext &amp; MyInvois parity tests (Batch 201):
/// - EInvoiceValidationService blocks CN/DN against Cancelled/Rejected/Invalid or cross-company original invoices (Sales &amp; Self-billed Purchase)
/// - WarehouseAppService enforces group-parent, company-match, cycle detection, child-warehouse ungrouping/deletion guards, and non-group DefaultAccountId
/// - FiscalYearAppService.CreateAsync stamps CurrentTenant.Id (not hardcoded null) and rejects blank Name
/// </summary>
public class UpstreamBatch201ParityTests
{
    private static IAbpLazyServiceProvider CreateBaseLazyProvider(Guid? tenantId = null)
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
    public async Task EInvoiceValidationService_RejectsCreditAndDebitNotesAgainstCancelledOrCrossCompanyOriginals()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();

        var company = new Company(companyA, "Acme Sdn Bhd")
        {
            EnableLhdnInvoice = true,
            TaxId = "C1234567890",
            MsicCode = "62010",
            RegistrationNumber = "202001001234",
        };

        var cancelledOrigSi = new SalesInvoice(Guid.NewGuid(), companyA, customerId, "SINV-ORIG-1", new DateTime(2026, 6, 1))
        {
            LhdnUuid = "UUID-CANCELLED-1",
            EInvoiceStatus = EInvoiceStatus.Cancelled,
        };
        var foreignOrigSi = new SalesInvoice(Guid.NewGuid(), companyB, customerId, "SINV-ORIG-B", new DateTime(2026, 6, 1))
        {
            LhdnUuid = "UUID-FOREIGN-1",
            EInvoiceStatus = EInvoiceStatus.Valid,
        };

        var cancelledOrigPi = new PurchaseInvoice(Guid.NewGuid(), companyA, supplierId, "PINV-ORIG-1", new DateTime(2026, 6, 1))
        {
            LhdnUuid = "UUID-PI-CANCELLED",
            EInvoiceStatus = EInvoiceStatus.Rejected,
        };

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetAsync(companyA, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);
        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.FindAsync(customerId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(new Customer(customerId, companyA, "Buyer") { Tin = "C9999999990" });
        var suppRepo = Substitute.For<IRepository<Supplier, Guid>>();
        suppRepo.FindAsync(supplierId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(new Supplier(supplierId, companyA, "Vendor") { Tin = "C8888888880" });
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.FindAsync(cancelledOrigSi.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(cancelledOrigSi);
        siRepo.FindAsync(foreignOrigSi.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignOrigSi);
        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.FindAsync(cancelledOrigPi.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(cancelledOrigPi);

        var validator = new EInvoiceValidationService(companyRepo, custRepo, suppRepo, siRepo, piRepo);

        var cnCancelled = new SalesInvoice(Guid.NewGuid(), companyA, customerId, "CN-1", new DateTime(2026, 6, 15))
        {
            IsReturn = true,
            ReturnAgainstId = cancelledOrigSi.Id,
            IsSubmitToLhdn = true,
            BuyerTin = "C9999999990",
        };
        cnCancelled.AddItem(Guid.NewGuid(), "Widget", -1m, 100m, 0m);
        cnCancelled.Submit();
        var cnErrors = await validator.ValidateForSubmissionAsync(cnCancelled, companyA);
        cnErrors.ShouldContain(e => e.Contains("Cancelled"));

        var dnForeign = new SalesInvoice(Guid.NewGuid(), companyA, customerId, "DN-1", new DateTime(2026, 6, 15))
        {
            IsDebitNote = true,
            ReturnAgainstId = foreignOrigSi.Id,
            IsSubmitToLhdn = true,
            BuyerTin = "C9999999990",
        };
        dnForeign.AddItem(Guid.NewGuid(), "Adjustment", 1m, 50m, 0m);
        dnForeign.Submit();
        var dnErrors = await validator.ValidateForSubmissionAsync(dnForeign, companyA);
        dnErrors.ShouldContain(e => e.Contains("different company"));

        var sbCn = new PurchaseInvoice(Guid.NewGuid(), companyA, supplierId, "P-CN-1", new DateTime(2026, 6, 15))
        {
            IsReturn = true,
            ReturnAgainstId = cancelledOrigPi.Id,
            IsSubmitToLhdn = true,
            SupplierTin = "C8888888880",
        };
        sbCn.AddItem(Guid.NewGuid(), "Widget", -1m, 100m, 0m);
        sbCn.Submit();
        var piErrors = await validator.ValidatePurchaseInvoiceForSubmissionAsync(sbCn, companyA);
        piErrors.ShouldContain(e => e.Contains("Rejected"));
    }

    [Fact]
    public async Task WarehouseAppService_EnforcesParentGroupCompanyCycleChildAndGroupAccountGuards()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var rootId = Guid.NewGuid();
        var childGroupId = Guid.NewGuid();
        var leafId = Guid.NewGuid();
        var foreignGroupId = Guid.NewGuid();
        var groupAccId = Guid.NewGuid();

        var root = new Warehouse(rootId, companyA, "All Warehouses") { IsGroup = true };
        var childGroup = new Warehouse(childGroupId, companyA, "Stores") { IsGroup = true, ParentWarehouseId = rootId };
        var leaf = new Warehouse(leafId, companyA, "Main Store") { IsGroup = false, ParentWarehouseId = childGroupId };
        var foreignGroup = new Warehouse(foreignGroupId, companyB, "Other Co Group") { IsGroup = true };

        var allWh = new List<Warehouse> { root, childGroup, leaf, foreignGroup };

        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.FindAsync(rootId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(root);
        whRepo.FindAsync(childGroupId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(childGroup);
        whRepo.FindAsync(leafId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(leaf);
        whRepo.FindAsync(foreignGroupId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignGroup);
        whRepo.GetQueryableAsync().Returns(Task.FromResult(allWh.AsQueryable()));

        var accRepo = Substitute.For<IRepository<Account, Guid>>();
        accRepo.FindAsync(groupAccId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new Account(groupAccId, companyA, "1300", "Stock Group", AccountType.Asset) { IsGroup = true });

        var binRepo = Substitute.For<IRepository<Bin, Guid>>();
        binRepo.GetQueryableAsync().Returns(Task.FromResult(new List<Bin>().AsQueryable()));
        var sleRepo = Substitute.For<IRepository<StockLedgerEntry, Guid>>();
        sleRepo.GetQueryableAsync().Returns(Task.FromResult(new List<StockLedgerEntry>().AsQueryable()));

        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetRequiredService<IRepository<Account, Guid>>().Returns(accRepo);
        lazy.LazyGetRequiredService<IRepository<Bin, Guid>>().Returns(binRepo);
        lazy.LazyGetRequiredService<IRepository<StockLedgerEntry, Guid>>().Returns(sleRepo);

        var service = new WarehouseAppService(whRepo) { LazyServiceProvider = lazy };

        // 1) Non-group parent rejected
        var exNonGroup = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdateWarehouseDto
        {
            CompanyId = companyA,
            Name = "Shelf A",
            ParentWarehouseId = leafId,
        }));
        exNonGroup.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // 2) Cross-company parent rejected
        var exForeign = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdateWarehouseDto
        {
            CompanyId = companyA,
            Name = "Shelf B",
            ParentWarehouseId = foreignGroupId,
        }));
        exForeign.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);

        // 3) Group GL account as DefaultAccountId rejected
        var exGroupAcc = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdateWarehouseDto
        {
            CompanyId = companyA,
            Name = "Shelf C",
            ParentWarehouseId = childGroupId,
            DefaultAccountId = groupAccId,
        }));
        exGroupAcc.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (exGroupAcc.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Group account");

        // 4) Cycle detection on UpdateAsync (root -> childGroup -> root)
        var exCycle = await Should.ThrowAsync<BusinessException>(() => service.UpdateAsync(rootId, new CreateUpdateWarehouseDto
        {
            CompanyId = companyA,
            Name = "All Warehouses",
            IsGroup = true,
            ParentWarehouseId = childGroupId,
        }));
        exCycle.Code.ShouldBe(MyERPDomainErrorCodes.InvalidParentWarehouse);

        // 5) Converting group with children to leaf rejected
        var exUngroup = await Should.ThrowAsync<BusinessException>(() => service.UpdateAsync(childGroupId, new CreateUpdateWarehouseDto
        {
            CompanyId = companyA,
            Name = "Stores",
            IsGroup = false,
            ParentWarehouseId = rootId,
        }));
        exUngroup.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // 6) Deleting group warehouse with child warehouses rejected
        var exDel = await Should.ThrowAsync<BusinessException>(() => service.DeleteAsync(childGroupId));
        exDel.Code.ShouldBe(MyERPDomainErrorCodes.WarehouseCannotBeDeleted);
        (exDel.Data["reason"]?.ToString() ?? string.Empty).ShouldContain("child warehouses");
    }

    [Fact]
    public async Task FiscalYearAppService_CreateAsync_StampsCurrentTenantId_AndRejectsBlankName()
    {
        var tenantId = Guid.NewGuid();
        var companyId = Guid.NewGuid();
        FiscalYear? inserted = null;

        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.GetQueryableAsync().Returns(Task.FromResult(new List<FiscalYear>().AsQueryable()));
        fyRepo.InsertAsync(Arg.Any<FiscalYear>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                inserted = ci.Arg<FiscalYear>();
                return inserted;
            });

        var service = new FiscalYearAppService(fyRepo, null!)
        {
            LazyServiceProvider = CreateBaseLazyProvider(tenantId),
        };

        var exBlank = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateFiscalYearDto
        {
            CompanyId = companyId,
            Name = "   ",
            StartDate = new DateTime(2026, 1, 1),
            EndDate = new DateTime(2026, 12, 31),
        }));
        exBlank.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        var created = await service.CreateAsync(new CreateFiscalYearDto
        {
            CompanyId = companyId,
            Name = " FY 2026 ",
            StartDate = new DateTime(2026, 1, 1),
            EndDate = new DateTime(2026, 12, 31),
        });

        created.Name.ShouldBe("FY 2026");
        inserted.ShouldNotBeNull();
        inserted!.TenantId.ShouldBe(tenantId);
    }
}
