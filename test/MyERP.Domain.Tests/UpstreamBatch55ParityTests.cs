using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core.DomainServices;
using MyERP.Dtos;
using MyERP.Inventory;
using MyERP.Inventory.DomainServices;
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
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 55:
/// - CrudAppService overrides (ItemAppService, SupplierAppService, CustomerAppService, PosProfileAppService)
///   enforce ABP authorization policies instead of bypassing Check*PolicyAsync.
/// - LandedCostVoucherAppService.GetEligibleReceiptsAsync includes Posted Manufacture/Repack StockEntries.
/// </summary>
public class UpstreamBatch55ParityTests
{
    private static IAbpLazyServiceProvider CreateDeniedAuthProvider(string policyName)
    {
        var authService = Substitute.For<IAbpAuthorizationService>();
        authService.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), policyName)
            .Returns(Task.FromResult(AuthorizationResult.Failed()));
        authService.CurrentPrincipal.Returns(new ClaimsPrincipal());

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IAuthorizationService>().Returns(authService);
        lazy.LazyGetRequiredService<IAbpAuthorizationService>().Returns(authService);
        return lazy;
    }

    [Fact]
    public async Task ItemAppService_GetAndGetList_EnforceDefaultPolicy()
    {
        var repo = Substitute.For<IRepository<Item, Guid>>();
        var svc = new ItemAppService(repo)
        {
            LazyServiceProvider = CreateDeniedAuthProvider(MyERPPermissions.Items.Default),
        };

        await Should.ThrowAsync<AbpAuthorizationException>(() =>
            svc.GetListAsync(new GetItemListDto { MaxResultCount = 10 }));
        await Should.ThrowAsync<AbpAuthorizationException>(() =>
            svc.GetAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task SupplierAppService_FilteredGetList_EnforcesDefaultPolicy()
    {
        var repo = Substitute.For<IRepository<Supplier, Guid>>();
        var svc = new SupplierAppService(repo)
        {
            LazyServiceProvider = CreateDeniedAuthProvider(MyERPPermissions.Suppliers.Default),
        };

        await Should.ThrowAsync<AbpAuthorizationException>(() =>
            svc.GetListAsync(new GetSupplierListDto { Filter = "Acme", MaxResultCount = 10 }));
    }

    [Fact]
    public async Task CustomerAppService_FilteredGetList_EnforcesDefaultPolicy()
    {
        var repo = Substitute.For<IRepository<Customer, Guid>>();
        var svc = new CustomerAppService(repo)
        {
            LazyServiceProvider = CreateDeniedAuthProvider(MyERPPermissions.Customers.Default),
        };

        await Should.ThrowAsync<AbpAuthorizationException>(() =>
            svc.GetListAsync(new GetCustomerListDto { Filter = "Globex", MaxResultCount = 10 }));
    }

    [Fact]
    public async Task PosProfileAppService_GetCreateUpdate_EnforcePolicies()
    {
        var repo = Substitute.For<IRepository<PosProfile, Guid>>();

        var getSvc = new PosProfileAppService(repo)
        {
            LazyServiceProvider = CreateDeniedAuthProvider(MyERPPermissions.PosProfiles.Default),
        };
        await Should.ThrowAsync<AbpAuthorizationException>(() => getSvc.GetAsync(Guid.NewGuid()));

        var createSvc = new PosProfileAppService(repo)
        {
            LazyServiceProvider = CreateDeniedAuthProvider(MyERPPermissions.PosProfiles.Create),
        };
        await Should.ThrowAsync<AbpAuthorizationException>(() =>
            createSvc.CreateAsync(new CreateUpdatePosProfileDto { CompanyId = Guid.NewGuid(), ProfileName = "POS-1" }));

        var updateSvc = new PosProfileAppService(repo)
        {
            LazyServiceProvider = CreateDeniedAuthProvider(MyERPPermissions.PosProfiles.Edit),
        };
        await Should.ThrowAsync<AbpAuthorizationException>(() =>
            updateSvc.UpdateAsync(Guid.NewGuid(), new CreateUpdatePosProfileDto { CompanyId = Guid.NewGuid(), ProfileName = "POS-1" }));
    }

    [Fact]
    public async Task LandedCostVoucher_GetEligibleReceipts_IncludesPostedManufactureStockEntries()
    {
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var whId = Guid.NewGuid();

        var postedSe = new StockEntry(Guid.NewGuid(), companyId, StockEntryType.Manufacture, new DateTime(2026, 6, 1))
        {
            EntryNumber = "STE-MFG-001",
        };
        postedSe.AddItem(itemId, 5m, targetWarehouseId: whId, valuationRate: 20m);
        postedSe.Submit();
        postedSe.Post(); // Status == Posted

        var draftSe = new StockEntry(Guid.NewGuid(), companyId, StockEntryType.Manufacture, new DateTime(2026, 6, 2))
        {
            EntryNumber = "STE-MFG-DRAFT",
        };
        draftSe.AddItem(itemId, 5m, targetWarehouseId: whId, valuationRate: 20m);

        var seRepo = Substitute.For<IRepository<StockEntry, Guid>>();
        seRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { postedSe, draftSe }.AsQueryable()));

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IRepository<StockEntry, Guid>>().Returns(seRepo);

        var svc = new LandedCostVoucherAppService(
            Substitute.For<IRepository<LandedCostVoucher, Guid>>(),
            Substitute.For<IRepository<SerialNo, Guid>>(),
            Substitute.For<IRepository<PurchaseReceipt, Guid>>(),
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            Substitute.For<IRepository<FiscalYear, Guid>>(),
            null!,
            null!,
            null!,
            Substitute.For<IDocumentNumberGenerator>())
        {
            LazyServiceProvider = lazy,
        };

        var receipts = await svc.GetEligibleReceiptsAsync(new GetEligibleLandedCostReceiptsInput
        {
            CompanyId = companyId,
            ReceiptType = "StockEntry",
        });

        receipts.ShouldHaveSingleItem();
        receipts[0].Id.ShouldBe(postedSe.Id);
        receipts[0].DocumentNumber.ShouldBe("STE-MFG-001");
    }
}
