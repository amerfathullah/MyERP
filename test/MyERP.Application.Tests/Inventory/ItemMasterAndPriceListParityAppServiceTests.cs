using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core.Entities;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Inventory;

public abstract class ItemMasterAndPriceListParityAppServiceTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    [Fact]
    public async Task PriceListAppService_BlocksCurrencyChangeWithItemPrices_AndBlocksUncheckingUsedDefaultSide()
    {
        Guid companyId = default;
        Guid itemId = default;
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "PL Parity Co"), autoSave: true);
            companyId = company.Id;
            var item = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), companyId, "PL-P-1", "Widget", ItemType.Goods), autoSave: true);
            itemId = item.Id;
        });

        var plService = GetRequiredService<IPriceListAppService>();

        var pl = await plService.CreateAsync(new CreateUpdatePriceListDto
        {
            Name = "Parity Standard PL",
            CurrencyCode = "MYR",
            IsSelling = true,
            IsBuying = true,
            CompanyId = companyId,
        });

        // Case-insensitive duplicate name rejected
        var dupName = await Should.ThrowAsync<BusinessException>(() => plService.CreateAsync(new CreateUpdatePriceListDto
        {
            Name = "parity standard pl",
            CurrencyCode = "MYR",
            IsSelling = true,
            CompanyId = companyId,
        }));
        dupName.Code.ShouldBe(MyERPDomainErrorCodes.DuplicateRecord);

        // Changing currency while 0 ItemPrices exist succeeds
        pl = await plService.UpdateAsync(pl.Id, new CreateUpdatePriceListDto
        {
            Name = pl.Name,
            CurrencyCode = "USD",
            IsSelling = true,
            IsBuying = true,
            CompanyId = companyId,
        });
        pl.CurrencyCode.ShouldBe("USD");

        // Add ItemPrice + link Customer & Supplier default
        await WithUnitOfWorkAsync(async () =>
        {
            var itemPriceRepo = GetRequiredService<IRepository<ItemPrice, Guid>>();
            await itemPriceRepo.InsertAsync(new ItemPrice(Guid.NewGuid(), itemId, pl.Id, 99m, "Unit", "USD"), autoSave: true);

            var customerRepo = GetRequiredService<IRepository<Customer, Guid>>();
            await customerRepo.InsertAsync(new Customer(Guid.NewGuid(), companyId, "PL Cust") { DefaultPriceListId = pl.Id }, autoSave: true);

            var supplierRepo = GetRequiredService<IRepository<Supplier, Guid>>();
            await supplierRepo.InsertAsync(new Supplier(Guid.NewGuid(), companyId, "PL Supp") { DefaultPriceListId = pl.Id }, autoSave: true);
        });

        // Changing currency now blocked
        var currEx = await Should.ThrowAsync<BusinessException>(() => plService.UpdateAsync(pl.Id, new CreateUpdatePriceListDto
        {
            Name = pl.Name,
            CurrencyCode = "EUR",
            IsSelling = true,
            IsBuying = true,
            CompanyId = companyId,
        }));
        currEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // Unchecking IsSelling blocked because Customer uses it as default
        var sellEx = await Should.ThrowAsync<BusinessException>(() => plService.UpdateAsync(pl.Id, new CreateUpdatePriceListDto
        {
            Name = pl.Name,
            CurrencyCode = "USD",
            IsSelling = false,
            IsBuying = true,
            CompanyId = companyId,
        }));
        sellEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // Unchecking IsBuying blocked because Supplier uses it as default
        var buyEx = await Should.ThrowAsync<BusinessException>(() => plService.UpdateAsync(pl.Id, new CreateUpdatePriceListDto
        {
            Name = pl.Name,
            CurrencyCode = "USD",
            IsSelling = true,
            IsBuying = false,
            CompanyId = companyId,
        }));
        buyEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
    }

    [Fact]
    public async Task ItemManufacturerAppService_ClearsItemDefaultOnUncheckAndDelete()
    {
        Guid companyId = default;
        Guid itemId = default;
        Guid mfrId = default;
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var mfrRepo = GetRequiredService<IRepository<Manufacturer, Guid>>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "IM Parity Co"), autoSave: true);
            companyId = company.Id;
            var item = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), companyId, "IM-P-1", "Sensor", ItemType.Goods), autoSave: true);
            itemId = item.Id;
            var mfr = await mfrRepo.InsertAsync(new Manufacturer(Guid.NewGuid(), companyId, "BOSCH"), autoSave: true);
            mfrId = mfr.Id;
        });

        var service = GetRequiredService<IItemManufacturerAppService>();

        var created = await service.CreateAsync(new CreateUpdateItemManufacturerDto
        {
            CompanyId = companyId,
            ItemId = itemId,
            ManufacturerId = mfrId,
            ManufacturerPartNo = "  BSH-100  ",
            IsDefault = true,
        });
        created.ManufacturerPartNo.ShouldBe("BSH-100");

        await WithUnitOfWorkAsync(async () =>
        {
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var item = await itemRepo.GetAsync(itemId);
            item.DefaultManufacturerId.ShouldBe(mfrId);
            item.DefaultManufacturerPartNo.ShouldBe("BSH-100");
        });

        // Unchecking IsDefault clears parent item's default manufacturer
        await service.UpdateAsync(created.Id, new CreateUpdateItemManufacturerDto
        {
            CompanyId = companyId,
            ItemId = itemId,
            ManufacturerId = mfrId,
            ManufacturerPartNo = "BSH-100",
            IsDefault = false,
        });

        await WithUnitOfWorkAsync(async () =>
        {
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var item = await itemRepo.GetAsync(itemId);
            item.DefaultManufacturerId.ShouldBeNull();
            item.DefaultManufacturerPartNo.ShouldBeNull();
        });

        // Re-mark as default then delete -> on_trash clears parent item's default
        await service.UpdateAsync(created.Id, new CreateUpdateItemManufacturerDto
        {
            CompanyId = companyId,
            ItemId = itemId,
            ManufacturerId = mfrId,
            ManufacturerPartNo = "BSH-100",
            IsDefault = true,
        });
        await service.DeleteAsync(created.Id);

        await WithUnitOfWorkAsync(async () =>
        {
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var item = await itemRepo.GetAsync(itemId);
            item.DefaultManufacturerId.ShouldBeNull();
            item.DefaultManufacturerPartNo.ShouldBeNull();
        });
    }

    [Fact]
    public async Task ItemAlternativeAppService_EnrichesItemCodesAndNamesOnGetAndGetList()
    {
        Guid companyId = default;
        Guid baseItemId = default;
        Guid altItemId = default;
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "IA Parity Co"), autoSave: true);
            companyId = company.Id;

            var baseItem = new Item(Guid.NewGuid(), companyId, "IA-BASE", "Base Bolt", ItemType.Goods) { AllowAlternativeItem = true };
            var altItem = new Item(Guid.NewGuid(), companyId, "IA-ALT", "Alt Bolt", ItemType.Goods) { AllowAlternativeItem = true };
            await itemRepo.InsertAsync(baseItem, autoSave: true);
            await itemRepo.InsertAsync(altItem, autoSave: true);
            baseItemId = baseItem.Id;
            altItemId = altItem.Id;
        });

        var service = GetRequiredService<IItemAlternativeAppService>();

        var created = await service.CreateAsync(new CreateUpdateItemAlternativeDto
        {
            CompanyId = companyId,
            ItemId = baseItemId,
            AlternativeItemId = altItemId,
            TwoWay = true,
        });

        var fetched = await service.GetAsync(created.Id);
        fetched.ItemCode.ShouldBe("IA-BASE");
        fetched.ItemName.ShouldBe("Base Bolt");
        fetched.AlternativeItemCode.ShouldBe("IA-ALT");
        fetched.AlternativeItemName.ShouldBe("Alt Bolt");

        var list = await service.GetListAsync(new PagedAndSortedResultRequestDto { MaxResultCount = 50 });
        var row = list.Items.Single(x => x.Id == created.Id);
        row.ItemCode.ShouldBe("IA-BASE");
        row.AlternativeItemCode.ShouldBe("IA-ALT");
    }

    [Fact]
    public async Task ItemAttributeAppService_RejectsEqualNumericRange_DuplicateName_AndDuplicateAbbreviation()
    {
        var service = GetRequiredService<IItemAttributeAppService>();

        // Equal from/to range rejected (ERPNext requires from_range < to_range)
        var eqRangeEx = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateItemAttributeDto
        {
            Name = "Diameter Parity",
            IsNumeric = true,
            FromRange = 10m,
            ToRange = 10m,
            Increment = 1m,
        }));
        eqRangeEx.Code.ShouldBe(MyERPDomainErrorCodes.AttributeRangeInvalid);

        var created = await service.CreateAsync(new CreateItemAttributeDto
        {
            Name = "Finish Parity",
            IsNumeric = false,
            Values = new List<ItemAttributeValueDto>
            {
                new() { Value = "Matte", Abbreviation = "MT" },
            },
        });

        var dupNameEx = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateItemAttributeDto
        {
            Name = "finish parity",
            IsNumeric = false,
            Values = new List<ItemAttributeValueDto>(),
        }));
        dupNameEx.Code.ShouldBe(MyERPDomainErrorCodes.DuplicateRecord);

        var dupAbbrEx = await Should.ThrowAsync<BusinessException>(() => service.AddValueAsync(created.Id, new ItemAttributeValueDto
        {
            Value = "Metallic",
            Abbreviation = "mt",
        }));
        dupAbbrEx.Code.ShouldBe(MyERPDomainErrorCodes.DuplicateAttributeValue);
    }
}
