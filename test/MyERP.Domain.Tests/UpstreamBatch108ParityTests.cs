using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing;
using MyERP.Manufacturing.DomainServices;
using MyERP.Manufacturing.Entities;
using MyERP.Purchasing;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.MultiTenancy;
using Volo.Abp.ObjectMapping;
using Volo.Abp.Users;
using Xunit;

namespace MyERP.Domain.Tests;

public class UpstreamBatch108ParityTests
{
    private static IAbpLazyServiceProvider BuildLazy()
    {
        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var tenant = Substitute.For<ICurrentTenant>();
        tenant.Id.Returns((Guid?)null);
        var user = Substitute.For<ICurrentUser>();
        user.Id.Returns((Guid?)null);

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<IGuidGenerator>()).Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentTenant>().Returns(tenant);
        lazy.LazyGetService<ICurrentTenant>(Arg.Any<Func<IServiceProvider, object>>()).Returns(tenant);
        lazy.LazyGetRequiredService<ICurrentUser>().Returns(user);
        return lazy;
    }

    private static void RegisterMapper<TEntity, TDto>(IAbpLazyServiceProvider lazy, TDto dto)
    {
        var mapper = Substitute.For<IObjectMapper>();
        mapper.Map<TEntity, TDto>(Arg.Any<TEntity>()).Returns(dto);
        lazy.LazyGetService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetRequiredService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetService<IObjectMapper>(Arg.Any<Func<IServiceProvider, object>>()).Returns(mapper);
    }

    [Fact]
    public async Task StockClosing_SkipsNearZeroQtyResidue_PR70568()
    {
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var whId = Guid.NewGuid();
        var date = new DateTime(2026, 12, 1);

        // Three SLEs whose sum leaves a sub-precision residue (0.00001m qty, 0.001m value)
        var sles = new List<StockLedgerEntry>
        {
            new(Guid.NewGuid(), companyId, itemId, whId, date, 1.00001m, 10m, 1.00001m, 10.001m) { StockValue = 10.001m },
            new(Guid.NewGuid(), companyId, itemId, whId, date, -1.0m, 10m, 0.00001m, 0.001m) { StockValue = -10.0m },
        };

        var closingRepo = Substitute.For<IRepository<StockClosingEntry, Guid>>();
        closingRepo.GetQueryableAsync().Returns(Array.Empty<StockClosingEntry>().AsQueryable());
        StockClosingEntry? saved = null;
        closingRepo.InsertAsync(Arg.Do<StockClosingEntry>(c => saved = c)).Returns(ci => ci.Arg<StockClosingEntry>());

        var sleRepo = Substitute.For<IRepository<StockLedgerEntry, Guid>>();
        sleRepo.GetQueryableAsync().Returns(sles.AsQueryable());

        var service = new StockClosingService(closingRepo, sleRepo) { LazyServiceProvider = BuildLazy() };

        var closing = await service.GenerateClosingAsync(companyId, date);

        saved.ShouldNotBeNull();
        closing.Balances.ShouldBeEmpty();
    }

    [Fact]
    public async Task Rfq_Create_DefaultsSupplierEmailFromPrimaryContactThenSupplier_PR70565()
    {
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var sup1Id = Guid.NewGuid();
        var sup2Id = Guid.NewGuid();

        var item = new Item(itemId, companyId, "RM-1", "Steel", ItemType.Goods);
        var sup1 = new Supplier(sup1Id, companyId, "Alpha Corp") { Email = "fallback@alpha.test" };
        var sup2 = new Supplier(sup2Id, companyId, "Beta Corp") { Email = "sales@beta.test" };

        var primaryContact = new Contact(Guid.NewGuid(), "Ali", "Supplier", sup1Id)
        {
            Email = "primary@alpha.test",
            IsPrimaryContact = true,
            IsActive = true,
        };
        var secondaryContact = new Contact(Guid.NewGuid(), "Budi", "Supplier", sup1Id)
        {
            Email = "secondary@alpha.test",
            IsPrimaryContact = false,
            IsActive = true,
        };

        var rfqRepo = Substitute.For<IRepository<RequestForQuotation, Guid>>();
        RequestForQuotation? savedRfq = null;
        rfqRepo.InsertAsync(Arg.Do<RequestForQuotation>(r => savedRfq = r), autoSave: true)
            .Returns(ci => ci.Arg<RequestForQuotation>());

        var supRepo = Substitute.For<IRepository<Supplier, Guid>>();
        supRepo.GetAsync(sup1Id).Returns(sup1);
        supRepo.GetAsync(sup2Id).Returns(sup2);
        supRepo.GetQueryableAsync().Returns(new[] { sup1, sup2 }.AsQueryable());

        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(new[] { item }.AsQueryable());
        itemRepo.GetListAsync(Arg.Any<Expression<Func<Item, bool>>>())
            .Returns(ci => new[] { item }.Where(ci.Arg<Expression<Func<Item, bool>>>().Compile()).ToList());

        var contactRepo = Substitute.For<IRepository<Contact, Guid>>();
        contactRepo.GetQueryableAsync().Returns(new[] { secondaryContact, primaryContact }.AsQueryable());

        var restrictionRepo = Substitute.For<IRepository<CompanyRestrictionEntry, Guid>>();
        restrictionRepo.GetQueryableAsync().Returns(Array.Empty<CompanyRestrictionEntry>().AsQueryable());
        var companyRestriction = new CompanyRestrictionValidationService(
            restrictionRepo,
            itemRepo,
            Substitute.For<IRepository<Customer, Guid>>(),
            supRepo,
            Substitute.For<IRepository<Account, Guid>>(),
            Substitute.For<IRepository<Warehouse, Guid>>());

        var itemValidation = new ItemTransactionValidationService(itemRepo);
        var numGen = Substitute.For<IDocumentNumberGenerator>();
        numGen.GenerateAsync("RFQ", companyId).Returns("RFQ-001");

        var lazy = BuildLazy();
        RegisterMapper<RequestForQuotation, RfqDto>(lazy, new RfqDto());
        lazy.LazyGetRequiredService<ItemTransactionValidationService>().Returns(itemValidation);
        lazy.LazyGetRequiredService<CompanyRestrictionValidationService>().Returns(companyRestriction);
        lazy.LazyGetService<IRepository<Contact, Guid>>().Returns(contactRepo);

        var service = new RequestForQuotationAppService(rfqRepo, supRepo, numGen) { LazyServiceProvider = lazy };

        await service.CreateAsync(new CreateRfqDto
        {
            CompanyId = companyId,
            TransactionDate = new DateTime(2026, 12, 1),
            Items = new List<CreateRfqItemDto>
            {
                new() { ItemId = itemId, Description = "Steel", Qty = 10m, Uom = "Unit" },
            },
            Suppliers = new List<CreateRfqSupplierDto>
            {
                new() { SupplierId = sup1Id, Email = null },
                new() { SupplierId = sup2Id, Email = "" },
            },
        });

        savedRfq.ShouldNotBeNull();
        savedRfq!.Suppliers.Single(s => s.SupplierId == sup1Id).Email.ShouldBe("primary@alpha.test");
        savedRfq.Suppliers.Single(s => s.SupplierId == sup2Id).Email.ShouldBe("sales@beta.test");
    }

    [Fact]
    public async Task BomCreator_Update_ResetsStaleConversionFactorAndFallsBackToItemStockUom_PR70550()
    {
        var companyId = Guid.NewGuid();
        var fgId = Guid.NewGuid();
        var oldItemId = Guid.NewGuid();
        var newItemId = Guid.NewGuid();
        var creatorId = Guid.NewGuid();

        var creator = new BomCreator(creatorId, companyId, fgId, 1m);
        creator.AddItem(oldItemId, "Old Part", fgId, 2m, 10m, false, "Box", 12m, "Unit");

        var newItem = new Item(newItemId, companyId, "NEW-1", "New Part", ItemType.Goods) { Uom = "Kg" };

        var creatorRepo = Substitute.For<IRepository<BomCreator, Guid>>();
        creatorRepo.WithDetailsAsync().Returns(new[] { creator }.AsQueryable());

        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(new[] { newItem }.AsQueryable());

        var uomRepo = Substitute.For<IRepository<UomConversion, Guid>>();
        uomRepo.GetQueryableAsync().Returns(Array.Empty<UomConversion>().AsQueryable());
        var uomService = new UomConversionService(uomRepo);

        var lazy = BuildLazy();
        RegisterMapper<BomCreator, BomCreatorDto>(lazy, new BomCreatorDto());
        lazy.LazyGetService<IRepository<Item, Guid>>().Returns(itemRepo);
        lazy.LazyGetService<UomConversionService>().Returns(uomService);

        var service = new BomCreatorAppService(
            creatorRepo,
            null!,
            Substitute.For<IDocumentNumberGenerator>())
        { LazyServiceProvider = lazy };

        await service.UpdateAsync(creatorId, new CreateUpdateBomCreatorDto
        {
            CompanyId = companyId,
            FinishedGoodItemId = fgId,
            Qty = 1m,
            Items = new List<BomCreatorItemDto>
            {
                // Item switched oldItemId -> newItemId, carrying stale UOM ("Box") & factor (12)
                new()
                {
                    ItemId = newItemId,
                    ItemName = "New Part",
                    FgItemId = fgId,
                    Qty = 2m,
                    Rate = 10m,
                    Uom = "Box",
                    ConversionFactor = 12m,
                    StockUom = "Unit",
                },
            },
        });

        var row = creator.Items.Single();
        row.ItemId.ShouldBe(newItemId);
        row.StockUom.ShouldBe("Kg");
        row.Uom.ShouldBe("Kg");
        row.ConversionFactor.ShouldBe(1m);
    }
}
