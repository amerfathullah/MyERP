using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Sales;

public abstract class SalesMasterAndInstallationParityAppServiceTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    [Fact]
    public async Task ProductBundleAppService_RejectsStockOrAssetParent_AndDeactivatesPreviousActiveBundle()
    {
        Guid stockParentId = default;
        Guid assetParentId = default;
        Guid nonStockParentId = default;
        Guid compId = default;

        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "PB Parity Co"), autoSave: true);

            var stockParent = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, "PB-STK", "Stock Parent", ItemType.Goods) { MaintainStock = true }, autoSave: true);
            var assetParent = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, "PB-AST", "Asset Parent", ItemType.FixedAsset) { MaintainStock = false }, autoSave: true);
            var nonStockParent = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, "PB-KIT", "Starter Kit", ItemType.Service) { MaintainStock = false }, autoSave: true);
            var comp = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, "PB-CMP", "Component", ItemType.Goods) { MaintainStock = true }, autoSave: true);

            stockParentId = stockParent.Id;
            assetParentId = assetParent.Id;
            nonStockParentId = nonStockParent.Id;
            compId = comp.Id;
        });

        var service = GetRequiredService<IProductBundleAppService>();

        await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateProductBundleDto
        {
            ItemId = stockParentId,
            ItemName = "Stock Parent",
            Items = [new CreateProductBundleItemDto { ComponentItemId = compId, Qty = 1m }],
        }));

        await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateProductBundleDto
        {
            ItemId = assetParentId,
            ItemName = "Asset Parent",
            Items = [new CreateProductBundleItemDto { ComponentItemId = compId, Qty = 1m }],
        }));

        var v1 = await service.CreateAsync(new CreateProductBundleDto
        {
            ItemId = nonStockParentId,
            ItemName = "Starter Kit",
            Items = [new CreateProductBundleItemDto { ComponentItemId = compId, Qty = 2m }],
        });
        v1.IsActive.ShouldBeTrue();

        var v2 = await service.CreateAsync(new CreateProductBundleDto
        {
            ItemId = nonStockParentId,
            ItemName = "Starter Kit",
            Items = [new CreateProductBundleItemDto { ComponentItemId = compId, Qty = 3m }],
        });
        v2.IsActive.ShouldBeTrue();

        await WithUnitOfWorkAsync(async () =>
        {
            var pbRepo = GetRequiredService<IRepository<ProductBundle, Guid>>();
            var reloadedV1 = await pbRepo.GetAsync(v1.Id);
            reloadedV1.IsActive.ShouldBeFalse();
        });
    }

    [Fact]
    public async Task PartySpecificItemAppService_EnrichesNamesOnGetAndGetList()
    {
        Guid customerId = default;
        Guid itemId = default;
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var customerRepo = GetRequiredService<IRepository<Customer, Guid>>();
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "PSI Parity Co"), autoSave: true);
            var customer = await customerRepo.InsertAsync(new Customer(Guid.NewGuid(), company.Id, "VIP Buyer"), autoSave: true);
            var item = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, "PSI-1", "Exclusive Valve", ItemType.Goods), autoSave: true);
            customerId = customer.Id;
            itemId = item.Id;
        });

        var service = GetRequiredService<IPartySpecificItemAppService>();

        var created = await service.CreateAsync(new CreateUpdatePartySpecificItemDto
        {
            PartyType = PartySpecificItemPartyType.Customer,
            PartyId = customerId,
            RestrictBasedOn = PartySpecificItemRestrictBasedOn.Item,
            BasedOnValueId = itemId,
        });

        var fetched = await service.GetAsync(created.Id);
        fetched.PartyName.ShouldBe("VIP Buyer");
        fetched.BasedOnValueName.ShouldBe("Exclusive Valve");

        var list = await service.GetListAsync(new GetPartySpecificItemListDto { PartyId = customerId, MaxResultCount = 20 });
        list.Items.Single().PartyName.ShouldBe("VIP Buyer");
        list.Items.Single().BasedOnValueName.ShouldBe("Exclusive Valve");
    }

    [Fact]
    public async Task InstallationNoteAppService_SubmitValidatesSubmittedDnAndSerialNoRules()
    {
        Guid companyId = default;
        Guid customerId = default;
        Guid draftDnId = default;
        Guid submittedDnId = default;
        Guid serializedItemId = default;
        Guid plainItemId = default;

        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var seriesRepo = GetRequiredService<IRepository<DocumentSeries, Guid>>();
            var customerRepo = GetRequiredService<IRepository<Customer, Guid>>();
            var whRepo = GetRequiredService<IRepository<Warehouse, Guid>>();
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var dnRepo = GetRequiredService<IRepository<DeliveryNote, Guid>>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "IN Parity Co"), autoSave: true);
            companyId = company.Id;
            await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), companyId, "IN Parity", "IN", "INP-"), autoSave: true);
            var customer = await customerRepo.InsertAsync(new Customer(Guid.NewGuid(), companyId, "IN Parity Cust"), autoSave: true);
            customerId = customer.Id;
            var wh = await whRepo.InsertAsync(new Warehouse(Guid.NewGuid(), companyId, "IN Parity WH"), autoSave: true);

            var serItem = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), companyId, "INP-SER", "Serialized Unit", ItemType.Goods) { MaintainStock = false, HasSerialNo = true }, autoSave: true);
            var plainItem = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), companyId, "INP-PLN", "Plain Unit", ItemType.Goods) { MaintainStock = false, HasSerialNo = false }, autoSave: true);
            serializedItemId = serItem.Id;
            plainItemId = plainItem.Id;

            var draftDn = new DeliveryNote(Guid.NewGuid(), companyId, customerId, wh.Id, "DN-INP-DRAFT", DateTime.UtcNow.Date);
            draftDn.AddItem(plainItemId, "Plain", 5m, 10m, 0m);
            await dnRepo.InsertAsync(draftDn, autoSave: true);
            draftDnId = draftDn.Id;

            var submittedDn = new DeliveryNote(Guid.NewGuid(), companyId, customerId, wh.Id, "DN-INP-SUB", DateTime.UtcNow.Date);
            submittedDn.AddItem(serializedItemId, "Serialized", 2m, 100m, 0m);
            submittedDn.AddItem(plainItemId, "Plain", 2m, 10m, 0m);
            submittedDn.Submit();
            await dnRepo.InsertAsync(submittedDn, autoSave: true);
            submittedDnId = submittedDn.Id;
        });

        var service = GetRequiredService<IInstallationNoteAppService>();

        // Submitting against Draft DN is rejected
        var draftNote = await service.CreateAsync(new CreateInstallationNoteDto
        {
            CompanyId = companyId,
            CustomerId = customerId,
            DeliveryNoteId = draftDnId,
            InstallationDate = DateTime.UtcNow.Date,
            Items = [new InstallationNoteItemDto { ItemId = plainItemId, Qty = 1m }],
        });
        await Should.ThrowAsync<BusinessException>(() => service.SubmitAsync(draftNote.Id));

        // Submitting serialized item without SerialNo is rejected
        var missingSerialNote = await service.CreateAsync(new CreateInstallationNoteDto
        {
            CompanyId = companyId,
            CustomerId = customerId,
            DeliveryNoteId = submittedDnId,
            InstallationDate = DateTime.UtcNow.Date,
            Items = [new InstallationNoteItemDto { ItemId = serializedItemId, Qty = 1m, SerialNo = null }],
        });
        await Should.ThrowAsync<BusinessException>(() => service.SubmitAsync(missingSerialNote.Id));

        // Submitting non-serialized item with SerialNo is rejected
        var extraSerialNote = await service.CreateAsync(new CreateInstallationNoteDto
        {
            CompanyId = companyId,
            CustomerId = customerId,
            DeliveryNoteId = submittedDnId,
            InstallationDate = DateTime.UtcNow.Date,
            Items = [new InstallationNoteItemDto { ItemId = plainItemId, Qty = 1m, SerialNo = "SN-BAD" }],
        });
        await Should.ThrowAsync<BusinessException>(() => service.SubmitAsync(extraSerialNote.Id));
    }

    [Fact]
    public async Task DunningTypeAppService_EnforcesUniqueName_AndThrowsEntityNotFoundOnMissing()
    {
        Guid companyId = default;
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "DT Parity Co"), autoSave: true);
            companyId = company.Id;
        });

        var service = GetRequiredService<IDunningTypeAppService>();
        var first = await service.CreateAsync(new CreateDunningTypeDto
        {
            CompanyId = companyId,
            DunningTypeName = "Level 1 Reminder",
            DunningFee = 25m,
            RateOfInterest = 5m,
            IsDefault = true,
        });
        first.IsDefault.ShouldBeTrue();

        var dupEx = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateDunningTypeDto
        {
            CompanyId = companyId,
            DunningTypeName = "level 1 reminder",
        }));
        dupEx.Code.ShouldBe(MyERPDomainErrorCodes.DuplicateRecord);

        var missingEx = await Should.ThrowAsync<BusinessException>(() => service.GetAsync(Guid.NewGuid()));
        missingEx.Code.ShouldBe(MyERPDomainErrorCodes.EntityNotFound);
    }
}
