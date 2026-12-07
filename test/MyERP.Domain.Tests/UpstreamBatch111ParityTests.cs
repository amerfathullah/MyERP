using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Purchasing;
using MyERP.Purchasing.DomainServices;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.MultiTenancy;
using Volo.Abp.ObjectMapping;
using Volo.Abp.Settings;
using Volo.Abp.Users;
using Xunit;

namespace MyERP.Domain.Tests;

public class UpstreamBatch111ParityTests
{
    private static IAbpLazyServiceProvider BuildLazy()
    {
        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var tenant = Substitute.For<ICurrentTenant>();
        tenant.Id.Returns((Guid?)null);
        var user = Substitute.For<ICurrentUser>();
        user.Id.Returns((Guid?)null);
        var settings = Substitute.For<ISettingProvider>();
        settings.GetOrNullAsync(Arg.Any<string>()).Returns((string?)null);

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<IGuidGenerator>()).Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentTenant>().Returns(tenant);
        lazy.LazyGetService<ICurrentTenant>(Arg.Any<Func<IServiceProvider, object>>()).Returns(tenant);
        lazy.LazyGetRequiredService<ICurrentUser>().Returns(user);
        lazy.LazyGetRequiredService<ISettingProvider>().Returns(settings);
        return lazy;
    }

    private static void RegisterMapper<TEntity, TDto>(IAbpLazyServiceProvider lazy, TDto dto)
    {
        var mapper = Substitute.For<IObjectMapper>();
        mapper.Map<TEntity, TDto>(Arg.Any<TEntity>()).Returns(dto);
        lazy.LazyGetService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetRequiredService<IObjectMapper>().Returns(mapper);
    }

    [Fact]
    public async Task TermsResolutionService_SkipsCompanyDefaultTemplateOfWrongSideOrDisabled_Commit88fbd79b00()
    {
        var companyId = Guid.NewGuid();
        var buyingOnlyId = Guid.NewGuid();
        var disabledBuyingId = Guid.NewGuid();

        var buyingOnly = new TermsAndConditions(buyingOnlyId, companyId, "Supplier Terms")
        {
            Terms = "Supplier warranty 12 months",
            IsSelling = false,
            IsBuying = true,
            IsDisabled = false,
        };
        var disabledBuying = new TermsAndConditions(disabledBuyingId, companyId, "Old Buying Terms")
        {
            Terms = "Deprecated",
            IsSelling = false,
            IsBuying = true,
            IsDisabled = true,
        };

        var company = new Company(companyId, "Test Co")
        {
            DefaultSellingTermsId = buyingOnlyId,
            DefaultBuyingTermsId = disabledBuyingId,
        };

        var termsRepo = Substitute.For<IRepository<TermsAndConditions, Guid>>();
        termsRepo.FindAsync(buyingOnlyId).Returns(buyingOnly);
        termsRepo.FindAsync(disabledBuyingId).Returns(disabledBuying);
        var compRepo = Substitute.For<IRepository<Company, Guid>>();
        compRepo.FindAsync(companyId).Returns(company);

        var svc = new TermsResolutionService(termsRepo, compRepo);

        var (sellingId, sellingText) = await svc.ResolveSellingTermsAsync(DocumentStatus.Draft, companyId, null, null);
        sellingId.ShouldBeNull();
        sellingText.ShouldBeNull();

        var (buyingId, buyingText) = await svc.ResolveBuyingTermsAsync(DocumentStatus.Draft, companyId, null, null);
        buyingId.ShouldBeNull();
        buyingText.ShouldBeNull();
    }

    [Fact]
    public void TermsResolutionService_ClearStaleTerms_ClearsOnlyUnchangedTermsWhenTemplateChanges_Commit1ca3e2dcd3()
    {
        var oldId = Guid.NewGuid();
        var newId = Guid.NewGuid();

        TermsResolutionService.ClearStaleTerms(oldId, "Old text", newId, "Old text").ShouldBeNull();
        TermsResolutionService.ClearStaleTerms(oldId, "Old text", newId, "Custom edited").ShouldBe("Custom edited");
        TermsResolutionService.ClearStaleTerms(oldId, "Old text", oldId, "Old text").ShouldBe("Old text");
    }

    [Fact]
    public async Task PurchaseInvoice_Update_RerendersSwitchedTermsAndPropagatesHeaderWarehouse_Commits1ca3e2dcd3_233b253cd2()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var oldWhId = Guid.NewGuid();
        var newWhId = Guid.NewGuid();
        var oldTermsId = Guid.NewGuid();
        var newTermsId = Guid.NewGuid();
        var piId = Guid.NewGuid();

        var invoice = new PurchaseInvoice(piId, companyId, supplierId, "PI-111-1", new DateTime(2026, 12, 1))
        {
            WarehouseId = oldWhId,
            TermsAndConditionsId = oldTermsId,
            Terms = "Old Buying Terms",
        };
        invoice.AddItem(itemId, "Pump", 2m, 500m, 0m, "Unit", oldWhId);

        var company = new Company(companyId, "Plant Co") { CurrencyCode = "MYR" };
        var supplier = new Supplier(supplierId, companyId, "Pump Vendor");
        var item = new Item(itemId, companyId, "ITEM-111", "Pump", ItemType.Goods);
        var newTerms = new TermsAndConditions(newTermsId, companyId, "Net 60 Buying")
        {
            Terms = "Pay within 60 days",
            IsSelling = false,
            IsBuying = true,
            IsDisabled = false,
        };

        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.GetAsync(piId).Returns(invoice);
        var supRepo = Substitute.For<IRepository<Supplier, Guid>>();
        supRepo.FindAsync(supplierId).Returns(supplier);
        supRepo.GetListAsync(Arg.Any<System.Linq.Expressions.Expression<Func<Supplier, bool>>>()).Returns(new List<Supplier> { supplier });
        var compRepo = Substitute.For<IRepository<Company, Guid>>();
        compRepo.FindAsync(companyId).Returns(company);
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetListAsync(Arg.Any<System.Linq.Expressions.Expression<Func<Item, bool>>>()).Returns(new List<Item> { item });
        var termsRepo = Substitute.For<IRepository<TermsAndConditions, Guid>>();
        termsRepo.FindAsync(newTermsId).Returns(newTerms);

        var restrictionRepo = Substitute.For<IRepository<CompanyRestrictionEntry, Guid>>();
        restrictionRepo.GetQueryableAsync().Returns(Array.Empty<CompanyRestrictionEntry>().AsQueryable());
        var companyRestriction = new CompanyRestrictionValidationService(
            restrictionRepo,
            itemRepo,
            Substitute.For<IRepository<Customer, Guid>>(),
            supRepo,
            Substitute.For<IRepository<Account, Guid>>(),
            Substitute.For<IRepository<Warehouse, Guid>>());

        var termsResolution = new TermsResolutionService(termsRepo, compRepo);
        var piManager = new PurchaseInvoiceManager(supRepo, piRepo, Substitute.For<IRepository<PurchaseOrder, Guid>>());
        var txValidation = new TransactionValidationService(null!, null!);

        var lazy = BuildLazy();
        RegisterMapper<PurchaseInvoice, PurchaseInvoiceDto>(lazy, new PurchaseInvoiceDto());
        lazy.LazyGetRequiredService<CompanyRestrictionValidationService>().Returns(companyRestriction);
        lazy.LazyGetRequiredService<TransactionValidationService>().Returns(txValidation);
        lazy.LazyGetRequiredService<PurchaseInvoiceManager>().Returns(piManager);
        lazy.LazyGetService<TermsResolutionService>().Returns(termsResolution);

        var svc = new PurchaseInvoiceAppService(
            piRepo,
            Substitute.For<IRepository<PurchaseOrder, Guid>>(),
            supRepo,
            null!, null!,
            compRepo,
            null!,
            itemRepo,
            null!, null!, null!, null!, null!, null!, null!, null!)
        { LazyServiceProvider = lazy };

        await svc.UpdateAsync(piId, new CreatePurchaseInvoiceDto
        {
            CompanyId = companyId,
            SupplierId = supplierId,
            IssueDate = new DateTime(2026, 12, 1),
            DueDate = new DateTime(2026, 12, 31),
            WarehouseId = newWhId,
            TermsAndConditionsId = newTermsId,
            Terms = "Old Buying Terms", // stale text carried from previous template
            Items = new List<CreatePurchaseInvoiceItemDto>
            {
                new()
                {
                    ItemId = itemId,
                    Description = "Pump",
                    Quantity = 2m,
                    UnitPrice = 500m,
                    TaxAmount = 0m,
                    Uom = "Unit",
                    WarehouseId = oldWhId, // unmodified row -> inherits new header warehouse
                },
            },
        });

        invoice.TermsAndConditionsId.ShouldBe(newTermsId);
        invoice.Terms.ShouldBe("Pay within 60 days");
        invoice.WarehouseId.ShouldBe(newWhId);
        invoice.Items.Single().WarehouseId.ShouldBe(newWhId);
    }

    [Fact]
    public async Task PurchaseInvoice_Update_KeepsExplicitRowWarehouseWhenHeaderAlsoChanges_Commitb57075e952()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var oldWhId = Guid.NewGuid();
        var newHeaderWhId = Guid.NewGuid();
        var explicitRowWhId = Guid.NewGuid();
        var piId = Guid.NewGuid();

        var invoice = new PurchaseInvoice(piId, companyId, supplierId, "PI-111-2", new DateTime(2026, 12, 1))
        {
            WarehouseId = oldWhId,
        };
        invoice.AddItem(itemId, "Valve", 1m, 100m, 0m, "Unit", oldWhId);

        var company = new Company(companyId, "Plant Co") { CurrencyCode = "MYR" };
        var supplier = new Supplier(supplierId, companyId, "Valve Vendor");
        var item = new Item(itemId, companyId, "ITEM-112", "Valve", ItemType.Goods);

        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.GetAsync(piId).Returns(invoice);
        var supRepo = Substitute.For<IRepository<Supplier, Guid>>();
        supRepo.FindAsync(supplierId).Returns(supplier);
        supRepo.GetListAsync(Arg.Any<System.Linq.Expressions.Expression<Func<Supplier, bool>>>()).Returns(new List<Supplier> { supplier });
        var compRepo = Substitute.For<IRepository<Company, Guid>>();
        compRepo.FindAsync(companyId).Returns(company);
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetListAsync(Arg.Any<System.Linq.Expressions.Expression<Func<Item, bool>>>()).Returns(new List<Item> { item });

        var restrictionRepo = Substitute.For<IRepository<CompanyRestrictionEntry, Guid>>();
        restrictionRepo.GetQueryableAsync().Returns(Array.Empty<CompanyRestrictionEntry>().AsQueryable());
        var companyRestriction = new CompanyRestrictionValidationService(
            restrictionRepo,
            itemRepo,
            Substitute.For<IRepository<Customer, Guid>>(),
            supRepo,
            Substitute.For<IRepository<Account, Guid>>(),
            Substitute.For<IRepository<Warehouse, Guid>>());

        var lazy = BuildLazy();
        RegisterMapper<PurchaseInvoice, PurchaseInvoiceDto>(lazy, new PurchaseInvoiceDto());
        lazy.LazyGetRequiredService<CompanyRestrictionValidationService>().Returns(companyRestriction);
        lazy.LazyGetRequiredService<TransactionValidationService>().Returns(new TransactionValidationService(null!, null!));
        lazy.LazyGetRequiredService<PurchaseInvoiceManager>().Returns(new PurchaseInvoiceManager(supRepo, piRepo, Substitute.For<IRepository<PurchaseOrder, Guid>>()));

        var svc = new PurchaseInvoiceAppService(
            piRepo,
            Substitute.For<IRepository<PurchaseOrder, Guid>>(),
            supRepo,
            null!, null!,
            compRepo,
            null!,
            itemRepo,
            null!, null!, null!, null!, null!, null!, null!, null!)
        { LazyServiceProvider = lazy };

        await svc.UpdateAsync(piId, new CreatePurchaseInvoiceDto
        {
            CompanyId = companyId,
            SupplierId = supplierId,
            IssueDate = new DateTime(2026, 12, 1),
            DueDate = new DateTime(2026, 12, 31),
            WarehouseId = newHeaderWhId,
            Items = new List<CreatePurchaseInvoiceItemDto>
            {
                new()
                {
                    ItemId = itemId,
                    Description = "Valve",
                    Quantity = 1m,
                    UnitPrice = 100m,
                    TaxAmount = 0m,
                    Uom = "Unit",
                    WarehouseId = explicitRowWhId, // explicitly changed -> must NOT be overwritten by header
                },
            },
        });

        invoice.WarehouseId.ShouldBe(newHeaderWhId);
        invoice.Items.Single().WarehouseId.ShouldBe(explicitRowWhId);
    }
}
