using System;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Sales;

public abstract class BlanketOrderEndToEndFlowTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    [Fact]
    public async Task CreateAsync_AutoPopulatesPartyName_ItemName_AndPartyItemCode_ForSellingAndBuying()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var (company, customer, supplier, item1, _) = await SeedFixtureAsync("BOMeta");
            var custDetailRepo = GetRequiredService<IRepository<ItemCustomerDetail, Guid>>();
            var supDetailRepo = GetRequiredService<IRepository<ItemSupplier, Guid>>();
            var appService = GetRequiredService<IBlanketOrderAppService>();

            await custDetailRepo.InsertAsync(new ItemCustomerDetail(Guid.NewGuid(), item1.Id, customer.Id, "CUST-REF-01"), autoSave: true);
            await supDetailRepo.InsertAsync(new ItemSupplier(Guid.NewGuid(), item1.Id, supplier.Id, "SUP-PART-99"), autoSave: true);

            var today = DateTime.UtcNow.Date;
            var sellingBo = await appService.CreateAsync(new CreateBlanketOrderDto
            {
                CompanyId = company.Id,
                OrderType = "Selling",
                PartyId = customer.Id,
                FromDate = today,
                ToDate = today.AddMonths(6),
                Items = [new CreateBlanketOrderItemDto { ItemId = item1.Id, Qty = 10m, Rate = 50m }],
            });

            sellingBo.PartyName.ShouldBe(customer.Name);
            sellingBo.Items.Length.ShouldBe(1);
            sellingBo.Items[0].ItemName.ShouldBe(item1.ItemName);
            sellingBo.Items[0].PartyItemCode.ShouldBe("CUST-REF-01");

            var buyingBo = await appService.CreateAsync(new CreateBlanketOrderDto
            {
                CompanyId = company.Id,
                OrderType = "Buying",
                PartyId = supplier.Id,
                FromDate = today,
                ToDate = today.AddMonths(6),
                Items = [new CreateBlanketOrderItemDto { ItemId = item1.Id, Qty = 20m, Rate = 30m }],
            });

            buyingBo.PartyName.ShouldBe(supplier.Name);
            buyingBo.Items[0].PartyItemCode.ShouldBe("SUP-PART-99");
        });
    }

    [Fact]
    public async Task Update_AndDelete_AllowedOnDraft_BlockedOnSubmitted()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var (company, customer, _, item1, item2) = await SeedFixtureAsync("BOEdit");
            var appService = GetRequiredService<IBlanketOrderAppService>();

            var today = DateTime.UtcNow.Date;
            var draft = await appService.CreateAsync(new CreateBlanketOrderDto
            {
                CompanyId = company.Id,
                OrderType = "Selling",
                PartyId = customer.Id,
                FromDate = today,
                ToDate = today.AddMonths(3),
                Items = [new CreateBlanketOrderItemDto { ItemId = item1.Id, Qty = 5m, Rate = 100m }],
            });

            var updated = await appService.UpdateAsync(draft.Id, new UpdateBlanketOrderDto
            {
                OrderType = "Selling",
                PartyId = customer.Id,
                FromDate = today,
                ToDate = today.AddMonths(6),
                Currency = "USD",
                ExchangeRate = 4.2m,
                Items =
                [
                    new CreateBlanketOrderItemDto { ItemId = item1.Id, Qty = 10m, Rate = 90m },
                    new CreateBlanketOrderItemDto { ItemId = item2.Id, Qty = 4m, Rate = 40m },
                ],
            });
            updated.Currency.ShouldBe("USD");
            updated.ExchangeRate.ShouldBe(4.2m);
            updated.Items.Length.ShouldBe(2);

            await appService.SubmitAsync(draft.Id);

            await Should.ThrowAsync<BusinessException>(() => appService.UpdateAsync(draft.Id, new UpdateBlanketOrderDto
            {
                OrderType = "Selling",
                PartyId = customer.Id,
                FromDate = today,
                ToDate = today.AddMonths(6),
                Items = [new CreateBlanketOrderItemDto { ItemId = item1.Id, Qty = 10m, Rate = 90m }],
            }));
            await Should.ThrowAsync<BusinessException>(() => appService.DeleteAsync(draft.Id));

            // Draft delete succeeds
            var draftToDelete = await appService.CreateAsync(new CreateBlanketOrderDto
            {
                CompanyId = company.Id,
                OrderType = "Selling",
                PartyId = customer.Id,
                FromDate = today,
                ToDate = today.AddMonths(1),
                Items = [new CreateBlanketOrderItemDto { ItemId = item1.Id, Qty = 1m, Rate = 10m }],
            });
            await appService.DeleteAsync(draftToDelete.Id);
            var list = await appService.GetListAsync(new Shared.CompanyFilteredPagedRequestDto { CompanyId = company.Id, MaxResultCount = 20 });
            list.Items.ShouldNotContain(x => x.Id == draftToDelete.Id);
        });
    }

    [Fact]
    public async Task SellingBlanketOrder_CreateSalesOrderAsync_SkipsClosedItems_AndListsLinkedOrders()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var (company, customer, _, item1, item2) = await SeedFixtureAsync("BOSellConv");
            var appService = GetRequiredService<IBlanketOrderAppService>();
            var soRepo = GetRequiredService<IRepository<SalesOrder, Guid>>();

            var today = DateTime.UtcNow.Date;
            var bo = await appService.CreateAsync(new CreateBlanketOrderDto
            {
                CompanyId = company.Id,
                OrderType = "Selling",
                PartyId = customer.Id,
                FromDate = today.AddDays(-1),
                ToDate = today.AddMonths(3),
                Currency = "USD",
                ExchangeRate = 4.0m,
                Items =
                [
                    new CreateBlanketOrderItemDto { ItemId = item1.Id, Qty = 10m, Rate = 50m },
                    new CreateBlanketOrderItemDto { ItemId = item2.Id, Qty = 5m, Rate = 20m },
                ],
            });
            await appService.SubmitAsync(bo.Id);
            await appService.CloseItemAsync(bo.Id, item2.Id);

            // Wrong child type blocked
            await Should.ThrowAsync<BusinessException>(() => appService.CreatePurchaseOrderAsync(bo.Id, today));

            var createdSo = await appService.CreateSalesOrderAsync(bo.Id, today);
            createdSo.OrderType.ShouldBe("SalesOrder");
            createdSo.ItemCount.ShouldBe(1);
            createdSo.GrandTotal.ShouldBe(500m);

            var so = (await soRepo.WithDetailsAsync(o => o.Items)).First(o => o.Id == createdSo.OrderId);
            so.CustomerId.ShouldBe(customer.Id);
            so.CurrencyCode.ShouldBe("USD");
            so.ExchangeRate.ShouldBe(4.0m);
            so.Status.ShouldBe(DocumentStatus.Draft);
            so.Items.Single().ItemId.ShouldBe(item1.Id);
            so.Items.Single().Quantity.ShouldBe(10m);
            so.Items.Single().UnitPrice.ShouldBe(50m);
            so.Items.Single().BlanketOrderId.ShouldBe(bo.Id);

            var linked = await appService.GetLinkedOrdersAsync(bo.Id);
            linked.Count.ShouldBe(1);
            linked[0].Id.ShouldBe(so.Id);
            linked[0].OrderType.ShouldBe("SalesOrder");
            linked[0].BlanketQty.ShouldBe(10m);
        });
    }

    [Fact]
    public async Task BuyingBlanketOrder_CreatePurchaseOrderAsync_LinksAndListsPurchaseOrder()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var (company, _, supplier, item1, _) = await SeedFixtureAsync("BOBuyConv");
            var appService = GetRequiredService<IBlanketOrderAppService>();
            var poRepo = GetRequiredService<IRepository<PurchaseOrder, Guid>>();

            var today = DateTime.UtcNow.Date;
            var bo = await appService.CreateAsync(new CreateBlanketOrderDto
            {
                CompanyId = company.Id,
                OrderType = "Buying",
                PartyId = supplier.Id,
                FromDate = today.AddDays(-1),
                ToDate = today.AddMonths(3),
                Items = [new CreateBlanketOrderItemDto { ItemId = item1.Id, Qty = 8m, Rate = 30m }],
            });
            await appService.SubmitAsync(bo.Id);

            // Wrong child type blocked
            await Should.ThrowAsync<BusinessException>(() => appService.CreateSalesOrderAsync(bo.Id, today));

            var createdPo = await appService.CreatePurchaseOrderAsync(bo.Id, today);
            createdPo.OrderType.ShouldBe("PurchaseOrder");
            createdPo.ItemCount.ShouldBe(1);
            createdPo.GrandTotal.ShouldBe(240m);

            var po = (await poRepo.WithDetailsAsync(o => o.Items)).First(o => o.Id == createdPo.OrderId);
            po.SupplierId.ShouldBe(supplier.Id);
            po.Status.ShouldBe(DocumentStatus.Draft);
            po.Items.Single().BlanketOrderId.ShouldBe(bo.Id);
            po.Items.Single().Quantity.ShouldBe(8m);
            po.Items.Single().UnitPrice.ShouldBe(30m);

            var linked = await appService.GetLinkedOrdersAsync(bo.Id);
            linked.Count.ShouldBe(1);
            linked[0].Id.ShouldBe(po.Id);
            linked[0].OrderType.ShouldBe("PurchaseOrder");
            linked[0].BlanketQty.ShouldBe(8m);
        });
    }

    private async Task<(Company Company, Customer Customer, Supplier Supplier, Item FirstItem, Item SecondItem)> SeedFixtureAsync(string prefix)
    {
        var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
        var customerRepo = GetRequiredService<IRepository<Customer, Guid>>();
        var supplierRepo = GetRequiredService<IRepository<Supplier, Guid>>();
        var itemRepo = GetRequiredService<IRepository<Item, Guid>>();

        var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), $"{prefix} Co"), autoSave: true);
        var customer = await customerRepo.InsertAsync(new Customer(Guid.NewGuid(), company.Id, $"{prefix} Customer"), autoSave: true);
        var supplier = await supplierRepo.InsertAsync(new Supplier(Guid.NewGuid(), company.Id, $"{prefix} Supplier"), autoSave: true);
        var item1 = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, $"{prefix}-1", $"{prefix} Item 1", ItemType.Goods), autoSave: true);
        var item2 = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, $"{prefix}-2", $"{prefix} Item 2", ItemType.Goods), autoSave: true);

        return (company, customer, supplier, item1, item2);
    }
}
