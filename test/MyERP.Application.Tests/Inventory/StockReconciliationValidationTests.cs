using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core.Entities;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Dtos;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Inventory;

/// <summary>
/// Regression coverage for real gaps found via ERPNext validate() parity: stock_reconciliation.py
/// validate_data() rejects negative qty/valuation rate and duplicate item+warehouse rows (the
/// second row would silently overwrite the SLE the first row just created for that combination).
/// StockReconciliationAppService.CreateAsync had none of these checks, nor the company-restriction
/// check every other transaction AppService wires in.
/// </summary>
public abstract class StockReconciliationValidationTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    [Fact]
    public async Task CreateAsync_NegativeQuantity_Throws()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepository = GetRequiredService<IRepository<Company, Guid>>();
            var warehouseRepository = GetRequiredService<IRepository<MyERP.Inventory.Entities.Warehouse, Guid>>();
            var itemRepository = GetRequiredService<IRepository<MyERP.Inventory.Entities.Item, Guid>>();
            var srAppService = GetRequiredService<IStockReconciliationAppService>();

            var company = await companyRepository.InsertAsync(new Company(Guid.NewGuid(), "SR Guard Neg Qty Co"), autoSave: true);
            var warehouse = await warehouseRepository.InsertAsync(
                new MyERP.Inventory.Entities.Warehouse(Guid.NewGuid(), company.Id, "SR Guard WH 1"), autoSave: true);
            var item = await itemRepository.InsertAsync(
                new MyERP.Inventory.Entities.Item(Guid.NewGuid(), company.Id, "SR-ITEM-1", "SR Guard Item 1", MyERP.Inventory.ItemType.Goods), autoSave: true);

            await Should.ThrowAsync<Volo.Abp.BusinessException>(() =>
                srAppService.CreateAsync(new CreateStockReconciliationDto
                {
                    CompanyId = company.Id,
                    PostingDate = DateTime.Today,
                    Purpose = "Stock Reconciliation",
                    Items = new List<CreateStockReconciliationItemDto>
                    {
                        new() { ItemId = item.Id, WarehouseId = warehouse.Id, NewQuantity = -5m, NewValuationRate = 10m }
                    }.ToArray()
                }));
        });
    }

    [Fact]
    public async Task CreateAsync_DuplicateItemWarehouseRow_Throws()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepository = GetRequiredService<IRepository<Company, Guid>>();
            var warehouseRepository = GetRequiredService<IRepository<MyERP.Inventory.Entities.Warehouse, Guid>>();
            var itemRepository = GetRequiredService<IRepository<MyERP.Inventory.Entities.Item, Guid>>();
            var srAppService = GetRequiredService<IStockReconciliationAppService>();

            var company = await companyRepository.InsertAsync(new Company(Guid.NewGuid(), "SR Guard Dup Co"), autoSave: true);
            var warehouse = await warehouseRepository.InsertAsync(
                new MyERP.Inventory.Entities.Warehouse(Guid.NewGuid(), company.Id, "SR Guard WH 2"), autoSave: true);
            var item = await itemRepository.InsertAsync(
                new MyERP.Inventory.Entities.Item(Guid.NewGuid(), company.Id, "SR-ITEM-2", "SR Guard Item 2", MyERP.Inventory.ItemType.Goods), autoSave: true);

            await Should.ThrowAsync<Volo.Abp.BusinessException>(() =>
                srAppService.CreateAsync(new CreateStockReconciliationDto
                {
                    CompanyId = company.Id,
                    PostingDate = DateTime.Today,
                    Purpose = "Stock Reconciliation",
                    Items = new List<CreateStockReconciliationItemDto>
                    {
                        new() { ItemId = item.Id, WarehouseId = warehouse.Id, NewQuantity = 10m, NewValuationRate = 10m },
                        new() { ItemId = item.Id, WarehouseId = warehouse.Id, NewQuantity = 20m, NewValuationRate = 12m }
                    }.ToArray()
                }));
        });
    }

    [Fact]
    public async Task CreateAsync_WarehouseFromDifferentCompany_Throws()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepository = GetRequiredService<IRepository<Company, Guid>>();
            var warehouseRepository = GetRequiredService<IRepository<MyERP.Inventory.Entities.Warehouse, Guid>>();
            var itemRepository = GetRequiredService<IRepository<MyERP.Inventory.Entities.Item, Guid>>();
            var srAppService = GetRequiredService<IStockReconciliationAppService>();

            var ownerCompany = await companyRepository.InsertAsync(new Company(Guid.NewGuid(), "SR Guard Owner Co"), autoSave: true);
            var otherCompany = await companyRepository.InsertAsync(new Company(Guid.NewGuid(), "SR Guard Other Co"), autoSave: true);

            var item = await itemRepository.InsertAsync(
                new MyERP.Inventory.Entities.Item(Guid.NewGuid(), ownerCompany.Id, "SR-ITEM-3", "SR Guard Item 3", MyERP.Inventory.ItemType.Goods), autoSave: true);
            var warehouse = await warehouseRepository.InsertAsync(
                new MyERP.Inventory.Entities.Warehouse(Guid.NewGuid(), otherCompany.Id, "SR Guard Cross-Co WH"), autoSave: true);

            await Should.ThrowAsync<Volo.Abp.BusinessException>(() =>
                srAppService.CreateAsync(new CreateStockReconciliationDto
                {
                    CompanyId = ownerCompany.Id,
                    PostingDate = DateTime.Today,
                    Purpose = "Stock Reconciliation",
                    Items = new List<CreateStockReconciliationItemDto>
                    {
                        new() { ItemId = item.Id, WarehouseId = warehouse.Id, NewQuantity = 10m, NewValuationRate = 10m }
                    }.ToArray()
                }));
        });
    }

    [Fact]
    public async Task CreateAsync_ValidRows_Succeeds()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepository = GetRequiredService<IRepository<Company, Guid>>();
            var warehouseRepository = GetRequiredService<IRepository<MyERP.Inventory.Entities.Warehouse, Guid>>();
            var itemRepository = GetRequiredService<IRepository<MyERP.Inventory.Entities.Item, Guid>>();
            var srAppService = GetRequiredService<IStockReconciliationAppService>();

            var company = await companyRepository.InsertAsync(new Company(Guid.NewGuid(), "SR Guard Happy Co"), autoSave: true);
            var warehouse = await warehouseRepository.InsertAsync(
                new MyERP.Inventory.Entities.Warehouse(Guid.NewGuid(), company.Id, "SR Guard Happy WH"), autoSave: true);
            var item = await itemRepository.InsertAsync(
                new MyERP.Inventory.Entities.Item(Guid.NewGuid(), company.Id, "SR-ITEM-4", "SR Guard Item 4", MyERP.Inventory.ItemType.Goods), autoSave: true);

            var dto = await srAppService.CreateAsync(new CreateStockReconciliationDto
            {
                CompanyId = company.Id,
                PostingDate = DateTime.Today,
                Purpose = "Stock Reconciliation",
                Items = new List<CreateStockReconciliationItemDto>
                {
                    new() { ItemId = item.Id, WarehouseId = warehouse.Id, NewQuantity = 10m, NewValuationRate = 10m }
                }.ToArray()
            });

            dto.Id.ShouldNotBe(Guid.Empty);
        });
    }

    [Fact]
    public async Task CreateAsync_NonStockItem_Throws()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var company = await GetRequiredService<IRepository<Company, Guid>>().InsertAsync(new Company(Guid.NewGuid(), "SR Guard Non Stock Co"), autoSave: true);
            var warehouse = await GetRequiredService<IRepository<MyERP.Inventory.Entities.Warehouse, Guid>>().InsertAsync(
                new MyERP.Inventory.Entities.Warehouse(Guid.NewGuid(), company.Id, "SR Guard WH NS"), autoSave: true);
            var service = await GetRequiredService<IRepository<MyERP.Inventory.Entities.Item, Guid>>().InsertAsync(
                new MyERP.Inventory.Entities.Item(Guid.NewGuid(), company.Id, "SR-SVC-1", "SR Guard Service", MyERP.Inventory.ItemType.Service), autoSave: true);

            var ex = await Should.ThrowAsync<Volo.Abp.BusinessException>(() =>
                GetRequiredService<IStockReconciliationAppService>().CreateAsync(new CreateStockReconciliationDto
                {
                    CompanyId = company.Id,
                    PostingDate = DateTime.Today,
                    Purpose = "Stock Reconciliation",
                    Items = new List<CreateStockReconciliationItemDto>
                    {
                        new() { ItemId = service.Id, WarehouseId = warehouse.Id, NewQuantity = 5m, NewValuationRate = 10m }
                    }.ToArray()
                }));
            ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        });
    }

    [Fact]
    public async Task GetItemsForReconciliationAsync_BatchedItem_FetchesBatchWiseValuationRate()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var whRepo = GetRequiredService<IRepository<MyERP.Inventory.Entities.Warehouse, Guid>>();
            var itemRepo = GetRequiredService<IRepository<MyERP.Inventory.Entities.Item, Guid>>();
            var batchRepo = GetRequiredService<IRepository<MyERP.Inventory.Entities.Batch, Guid>>();
            var sleRepo = GetRequiredService<IRepository<MyERP.Inventory.Entities.StockLedgerEntry, Guid>>();
            var srAppService = GetRequiredService<IStockReconciliationAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "SR Preview Co"), autoSave: true);
            var wh = await whRepo.InsertAsync(new MyERP.Inventory.Entities.Warehouse(Guid.NewGuid(), company.Id, "SR Preview WH"), autoSave: true);
            var item = await itemRepo.InsertAsync(new MyERP.Inventory.Entities.Item(Guid.NewGuid(), company.Id, "BATCH-ITEM-1", "Batch Item 1", MyERP.Inventory.ItemType.Goods)
            {
                HasBatchNo = true,
                StandardBuyingPrice = 10m
            }, autoSave: true);

            var batch1 = await batchRepo.InsertAsync(new MyERP.Inventory.Entities.Batch(Guid.NewGuid(), item.Id, "BATCH-001"), autoSave: true);
            var batch2 = await batchRepo.InsertAsync(new MyERP.Inventory.Entities.Batch(Guid.NewGuid(), item.Id, "BATCH-002"), autoSave: true);

            var today = DateTime.Today;
            // Batch 1 has 10 units with valuation rate 15 (StockValueDifference = 150)
            await sleRepo.InsertAsync(new MyERP.Inventory.Entities.StockLedgerEntry(
                Guid.NewGuid(), company.Id, item.Id, wh.Id, today.AddDays(-2),
                quantityChange: 10m, valuationRate: 15m, balanceQuantity: 10m, balanceValue: 150m)
            {
                BatchId = batch1.Id,
                StockValueDifference = 150m
            }, autoSave: true);

            // Batch 2 has 20 units with valuation rate 25 (StockValueDifference = 500)
            await sleRepo.InsertAsync(new MyERP.Inventory.Entities.StockLedgerEntry(
                Guid.NewGuid(), company.Id, item.Id, wh.Id, today.AddDays(-1),
                quantityChange: 20m, valuationRate: 25m, balanceQuantity: 30m, balanceValue: 650m)
            {
                BatchId = batch2.Id,
                StockValueDifference = 500m
            }, autoSave: true);

            var preview = await srAppService.GetItemsForReconciliationAsync(new GetStockReconciliationItemsInputDto
            {
                CompanyId = company.Id,
                WarehouseId = wh.Id,
                PostingDate = today,
                ItemId = item.Id
            });

            // Per ERPNext commit b132e3f22a: each batch returns its individual batch valuation rate
            preview.Count.ShouldBe(2);

            var b1Row = preview.First(r => r.BatchId == batch1.Id);
            b1Row.BatchNo.ShouldBe("BATCH-001");
            b1Row.CurrentQuantity.ShouldBe(10m);
            b1Row.CurrentValuationRate.ShouldBe(15m);

            var b2Row = preview.First(r => r.BatchId == batch2.Id);
            b2Row.BatchNo.ShouldBe("BATCH-002");
            b2Row.CurrentQuantity.ShouldBe(20m);
            b2Row.CurrentValuationRate.ShouldBe(25m);
        });
    }

    [Fact]
    public async Task GetItemsForReconciliationAsync_NonBatchedItem_FetchesPreviousSleBalanceAndRate()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var whRepo = GetRequiredService<IRepository<MyERP.Inventory.Entities.Warehouse, Guid>>();
            var itemRepo = GetRequiredService<IRepository<MyERP.Inventory.Entities.Item, Guid>>();
            var sleRepo = GetRequiredService<IRepository<MyERP.Inventory.Entities.StockLedgerEntry, Guid>>();
            var srAppService = GetRequiredService<IStockReconciliationAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "SR Preview Co 2"), autoSave: true);
            var wh = await whRepo.InsertAsync(new MyERP.Inventory.Entities.Warehouse(Guid.NewGuid(), company.Id, "SR Preview WH 2"), autoSave: true);
            var item = await itemRepo.InsertAsync(new MyERP.Inventory.Entities.Item(Guid.NewGuid(), company.Id, "REG-ITEM-1", "Regular Item 1", MyERP.Inventory.ItemType.Goods)
            {
                HasBatchNo = false,
                StandardBuyingPrice = 12m
            }, autoSave: true);

            var today = DateTime.Today;
            await sleRepo.InsertAsync(new MyERP.Inventory.Entities.StockLedgerEntry(
                Guid.NewGuid(), company.Id, item.Id, wh.Id, today.AddDays(-1),
                quantityChange: 7m, valuationRate: 35m, balanceQuantity: 7m, balanceValue: 245m), autoSave: true);

            var preview = await srAppService.GetItemsForReconciliationAsync(new GetStockReconciliationItemsInputDto
            {
                CompanyId = company.Id,
                WarehouseId = wh.Id,
                PostingDate = today,
                ItemId = item.Id
            });

            preview.Count.ShouldBe(1);
            preview[0].ItemId.ShouldBe(item.Id);
            preview[0].CurrentQuantity.ShouldBe(7m);
            preview[0].CurrentValuationRate.ShouldBe(35m);
            preview[0].HasBatchNo.ShouldBeFalse();
        });
    }

    [Fact]
    public async Task GetItemsForReconciliationAsync_IgnoreEmptyStock_FiltersOutZeroBalance()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var whRepo = GetRequiredService<IRepository<MyERP.Inventory.Entities.Warehouse, Guid>>();
            var itemRepo = GetRequiredService<IRepository<MyERP.Inventory.Entities.Item, Guid>>();
            var srAppService = GetRequiredService<IStockReconciliationAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "SR Preview Co 3"), autoSave: true);
            var wh = await whRepo.InsertAsync(new MyERP.Inventory.Entities.Warehouse(Guid.NewGuid(), company.Id, "SR Preview WH 3"), autoSave: true);
            var item = await itemRepo.InsertAsync(new MyERP.Inventory.Entities.Item(Guid.NewGuid(), company.Id, "EMPTY-ITEM-1", "Empty Item 1", MyERP.Inventory.ItemType.Goods)
            {
                HasBatchNo = false,
                StandardBuyingPrice = 10m
            }, autoSave: true);

            var today = DateTime.Today;

            // With IgnoreEmptyStock = true: should be empty
            var previewEmpty = await srAppService.GetItemsForReconciliationAsync(new GetStockReconciliationItemsInputDto
            {
                CompanyId = company.Id,
                WarehouseId = wh.Id,
                PostingDate = today,
                ItemId = item.Id,
                IgnoreEmptyStock = true
            });
            previewEmpty.ShouldBeEmpty();

            // With IgnoreEmptyStock = false: should return 1 row with 0 qty
            var previewAll = await srAppService.GetItemsForReconciliationAsync(new GetStockReconciliationItemsInputDto
            {
                CompanyId = company.Id,
                WarehouseId = wh.Id,
                PostingDate = today,
                ItemId = item.Id,
                IgnoreEmptyStock = false
            });
            previewAll.Count.ShouldBe(1);
            previewAll[0].CurrentQuantity.ShouldBe(0m);
            previewAll[0].CurrentValuationRate.ShouldBe(10m);
        });
    }

    [Fact]
    public async Task GetItemsForReconciliationAsync_CrossCompanyWarehouse_Throws()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var whRepo = GetRequiredService<IRepository<MyERP.Inventory.Entities.Warehouse, Guid>>();
            var srAppService = GetRequiredService<IStockReconciliationAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "SR Scope Co 1"), autoSave: true);
            var otherCompany = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "SR Scope Co 2"), autoSave: true);
            var otherWh = await whRepo.InsertAsync(new MyERP.Inventory.Entities.Warehouse(Guid.NewGuid(), otherCompany.Id, "Other Co WH"), autoSave: true);

            var ex = await Should.ThrowAsync<Volo.Abp.BusinessException>(() =>
                srAppService.GetItemsForReconciliationAsync(new GetStockReconciliationItemsInputDto
                {
                    CompanyId = company.Id,
                    WarehouseId = otherWh.Id,
                    PostingDate = DateTime.Today
                }));
            ex.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
        });
    }

    [Fact]
    public async Task GetItemsForReconciliationAsync_GroupWarehouse_ExpandsDescendants()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var whRepo = GetRequiredService<IRepository<MyERP.Inventory.Entities.Warehouse, Guid>>();
            var itemRepo = GetRequiredService<IRepository<MyERP.Inventory.Entities.Item, Guid>>();
            var sleRepo = GetRequiredService<IRepository<MyERP.Inventory.Entities.StockLedgerEntry, Guid>>();
            var srAppService = GetRequiredService<IStockReconciliationAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "SR Group Co"), autoSave: true);
            var groupWh = await whRepo.InsertAsync(new MyERP.Inventory.Entities.Warehouse(Guid.NewGuid(), company.Id, "All Stores")
            {
                IsGroup = true
            }, autoSave: true);

            var leafWh = await whRepo.InsertAsync(new MyERP.Inventory.Entities.Warehouse(Guid.NewGuid(), company.Id, "Stores Leaf 1")
            {
                ParentWarehouseId = groupWh.Id,
                IsGroup = false
            }, autoSave: true);

            var item = await itemRepo.InsertAsync(new MyERP.Inventory.Entities.Item(Guid.NewGuid(), company.Id, "GRP-ITEM-1", "Group Item 1", MyERP.Inventory.ItemType.Goods)
            {
                StandardBuyingPrice = 20m
            }, autoSave: true);

            var today = DateTime.Today;
            await sleRepo.InsertAsync(new MyERP.Inventory.Entities.StockLedgerEntry(
                Guid.NewGuid(), company.Id, item.Id, leafWh.Id, today.AddDays(-1),
                quantityChange: 15m, valuationRate: 20m, balanceQuantity: 15m, balanceValue: 300m), autoSave: true);

            var preview = await srAppService.GetItemsForReconciliationAsync(new GetStockReconciliationItemsInputDto
            {
                CompanyId = company.Id,
                WarehouseId = groupWh.Id,
                PostingDate = today,
                ItemId = item.Id
            });

            preview.Count.ShouldBe(1);
            preview[0].WarehouseId.ShouldBe(leafWh.Id);
            preview[0].CurrentQuantity.ShouldBe(15m);
            preview[0].CurrentValuationRate.ShouldBe(20m);
        });
    }

    [Fact]
    public async Task GetStockBalanceForAsync_ValidItem_ReturnsBalanceAndRate()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var whRepo = GetRequiredService<IRepository<MyERP.Inventory.Entities.Warehouse, Guid>>();
            var itemRepo = GetRequiredService<IRepository<MyERP.Inventory.Entities.Item, Guid>>();
            var sleRepo = GetRequiredService<IRepository<MyERP.Inventory.Entities.StockLedgerEntry, Guid>>();
            var srAppService = GetRequiredService<IStockReconciliationAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "SR Bal Co"), autoSave: true);
            var wh = await whRepo.InsertAsync(new MyERP.Inventory.Entities.Warehouse(Guid.NewGuid(), company.Id, "SR Bal WH"), autoSave: true);
            var item = await itemRepo.InsertAsync(new MyERP.Inventory.Entities.Item(Guid.NewGuid(), company.Id, "BAL-ITEM-1", "Bal Item 1", MyERP.Inventory.ItemType.Goods)
            {
                StandardBuyingPrice = 18m
            }, autoSave: true);

            var today = DateTime.Today;
            await sleRepo.InsertAsync(new MyERP.Inventory.Entities.StockLedgerEntry(
                Guid.NewGuid(), company.Id, item.Id, wh.Id, today.AddDays(-1),
                quantityChange: 8m, valuationRate: 18m, balanceQuantity: 8m, balanceValue: 144m), autoSave: true);

            var result = await srAppService.GetStockBalanceForAsync(new GetStockBalanceForInputDto
            {
                CompanyId = company.Id,
                WarehouseId = wh.Id,
                ItemId = item.Id,
                PostingDate = today
            });

            result.ItemId.ShouldBe(item.Id);
            result.WarehouseId.ShouldBe(wh.Id);
            result.CurrentQuantity.ShouldBe(8m);
            result.CurrentValuationRate.ShouldBe(18m);
        });
    }

    [Fact]
    public async Task GetStockBalanceForAsync_GroupWarehouse_Throws()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var whRepo = GetRequiredService<IRepository<MyERP.Inventory.Entities.Warehouse, Guid>>();
            var itemRepo = GetRequiredService<IRepository<MyERP.Inventory.Entities.Item, Guid>>();
            var srAppService = GetRequiredService<IStockReconciliationAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "SR Bal Group Co"), autoSave: true);
            var groupWh = await whRepo.InsertAsync(new MyERP.Inventory.Entities.Warehouse(Guid.NewGuid(), company.Id, "Group Bal WH")
            {
                IsGroup = true
            }, autoSave: true);
            var item = await itemRepo.InsertAsync(new MyERP.Inventory.Entities.Item(Guid.NewGuid(), company.Id, "BAL-GRP-1", "Bal Group Item", MyERP.Inventory.ItemType.Goods), autoSave: true);

            var ex = await Should.ThrowAsync<Volo.Abp.BusinessException>(() =>
                srAppService.GetStockBalanceForAsync(new GetStockBalanceForInputDto
                {
                    CompanyId = company.Id,
                    WarehouseId = groupWh.Id,
                    ItemId = item.Id,
                    PostingDate = DateTime.Today
                }));
            ex.Code.ShouldBe(MyERPDomainErrorCodes.GroupWarehouseCannotReceiveStock);
        });
    }

    [Fact]
    public async Task CreateAsync_OpeningStock_ExpenseAccountProfitAndLoss_Throws()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var whRepo = GetRequiredService<IRepository<MyERP.Inventory.Entities.Warehouse, Guid>>();
            var itemRepo = GetRequiredService<IRepository<MyERP.Inventory.Entities.Item, Guid>>();
            var accountRepo = GetRequiredService<IRepository<Account, Guid>>();
            var srAppService = GetRequiredService<IStockReconciliationAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "SR Opening PnL Co"), autoSave: true);
            var wh = await whRepo.InsertAsync(new MyERP.Inventory.Entities.Warehouse(Guid.NewGuid(), company.Id, "SR Opening WH"), autoSave: true);
            var item = await itemRepo.InsertAsync(new MyERP.Inventory.Entities.Item(Guid.NewGuid(), company.Id, "SR-OP-1", "Opening Item", MyERP.Inventory.ItemType.Goods), autoSave: true);
            var expenseAccount = await accountRepo.InsertAsync(new Account(Guid.NewGuid(), company.Id, "5001", "Cost of Goods Sold", AccountType.Expense)
            {
                AccountSubType = AccountSubType.CostOfGoodsSold
            }, autoSave: true);

            var ex = await Should.ThrowAsync<Volo.Abp.BusinessException>(() =>
                srAppService.CreateAsync(new CreateStockReconciliationDto
                {
                    CompanyId = company.Id,
                    PostingDate = DateTime.Today,
                    Purpose = "Opening Stock",
                    ExpenseAccountId = expenseAccount.Id,
                    Items = new List<CreateStockReconciliationItemDto>
                    {
                        new() { ItemId = item.Id, WarehouseId = wh.Id, NewQuantity = 10m, NewValuationRate = 20m }
                    }.ToArray()
                }));
            ex.Code.ShouldBe(MyERPDomainErrorCodes.OpeningBalanceOnlyBSAccounts);
        });
    }

    [Fact]
    public async Task CreateAsync_DifferenceAccountIsStockAccount_Throws()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var whRepo = GetRequiredService<IRepository<MyERP.Inventory.Entities.Warehouse, Guid>>();
            var itemRepo = GetRequiredService<IRepository<MyERP.Inventory.Entities.Item, Guid>>();
            var accountRepo = GetRequiredService<IRepository<Account, Guid>>();
            var srAppService = GetRequiredService<IStockReconciliationAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "SR Stock Diff Co"), autoSave: true);
            var wh = await whRepo.InsertAsync(new MyERP.Inventory.Entities.Warehouse(Guid.NewGuid(), company.Id, "SR Stock Diff WH"), autoSave: true);
            var item = await itemRepo.InsertAsync(new MyERP.Inventory.Entities.Item(Guid.NewGuid(), company.Id, "SR-SD-1", "Stock Diff Item", MyERP.Inventory.ItemType.Goods), autoSave: true);
            var stockAccount = await accountRepo.InsertAsync(new Account(Guid.NewGuid(), company.Id, "1410", "Stock In Hand", AccountType.Asset)
            {
                AccountSubType = AccountSubType.Stock
            }, autoSave: true);

            var ex = await Should.ThrowAsync<Volo.Abp.BusinessException>(() =>
                srAppService.CreateAsync(new CreateStockReconciliationDto
                {
                    CompanyId = company.Id,
                    PostingDate = DateTime.Today,
                    Purpose = "Stock Reconciliation",
                    ExpenseAccountId = stockAccount.Id,
                    Items = new List<CreateStockReconciliationItemDto>
                    {
                        new() { ItemId = item.Id, WarehouseId = wh.Id, NewQuantity = 10m, NewValuationRate = 20m }
                    }.ToArray()
                }));
            ex.Data["detail"]!.ToString()!.ShouldContain("cannot be a Stock account");
        });
    }

    [Fact]
    public async Task SubmitAsync_BackdatedReconciliationLoweringBatchQtyBelowLaterConsumption_Throws()
    {
        // Per ERPNext PR #65668: other batches keep warehouse total positive and another warehouse
        // keeps global batch total positive, yet this batch in this warehouse would go negative on a later entry.
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var whRepo = GetRequiredService<IRepository<MyERP.Inventory.Entities.Warehouse, Guid>>();
            var itemRepo = GetRequiredService<IRepository<MyERP.Inventory.Entities.Item, Guid>>();
            var accountRepo = GetRequiredService<IRepository<Account, Guid>>();
            var fyRepo = GetRequiredService<IRepository<MyERP.Accounting.Entities.FiscalYear, Guid>>();
            var seriesRepo = GetRequiredService<IRepository<MyERP.Core.Entities.DocumentSeries, Guid>>();
            var batchRepo = GetRequiredService<IRepository<MyERP.Inventory.Entities.Batch, Guid>>();
            var bundleRepo = GetRequiredService<IRepository<MyERP.Inventory.Entities.SerialAndBatchBundle, Guid>>();
            var sleRepo = GetRequiredService<IRepository<MyERP.Inventory.Entities.StockLedgerEntry, Guid>>();
            var srAppService = GetRequiredService<IStockReconciliationAppService>();

            var today = DateTime.Today;
            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "Backdated Batch Co"), autoSave: true);
            await fyRepo.InsertAsync(new MyERP.Accounting.Entities.FiscalYear(
                Guid.NewGuid(), company.Id, "FY-Batch", today.AddDays(-30), today.AddDays(30)), autoSave: true);
            await seriesRepo.InsertAsync(new MyERP.Core.Entities.DocumentSeries(
                Guid.NewGuid(), company.Id, "JE Batch Series", "JE", "JEBATCH-"), autoSave: true);

            var stockAccount = await accountRepo.InsertAsync(new Account(Guid.NewGuid(), company.Id, "1411", "Stock Assets", AccountType.Asset)
            {
                AccountSubType = AccountSubType.Stock
            }, autoSave: true);
            var diffAccount = await accountRepo.InsertAsync(new Account(Guid.NewGuid(), company.Id, "5201", "Stock Adjustment", AccountType.Expense), autoSave: true);

            var wh1 = await whRepo.InsertAsync(new MyERP.Inventory.Entities.Warehouse(Guid.NewGuid(), company.Id, "WH 1")
            {
                DefaultAccountId = stockAccount.Id
            }, autoSave: true);
            var wh2 = await whRepo.InsertAsync(new MyERP.Inventory.Entities.Warehouse(Guid.NewGuid(), company.Id, "WH 2")
            {
                DefaultAccountId = stockAccount.Id
            }, autoSave: true);

            var item = await itemRepo.InsertAsync(new MyERP.Inventory.Entities.Item(
                Guid.NewGuid(), company.Id, "BATCH-ITEM-1", "Batched Item", MyERP.Inventory.ItemType.Goods)
            {
                HasBatchNo = true
            }, autoSave: true);

            var batchA = await batchRepo.InsertAsync(new MyERP.Inventory.Entities.Batch(Guid.NewGuid(), item.Id, "BATCH-A"), autoSave: true);
            var batchB = await batchRepo.InsertAsync(new MyERP.Inventory.Entities.Batch(Guid.NewGuid(), item.Id, "BATCH-B"), autoSave: true);

            var tMinus3 = today.AddDays(-3);
            var tMinus2 = today.AddDays(-2);
            var tMinus1 = today.AddDays(-1);

            // T-3: WH1 gets +10 Batch A, WH1 gets +10 Batch B (keeps WH total positive), WH2 gets +10 Batch A (keeps global batch positive)
            await sleRepo.InsertAsync(new MyERP.Inventory.Entities.StockLedgerEntry(
                Guid.NewGuid(), company.Id, item.Id, wh1.Id, tMinus3, 10m, 100m, 10m, 1000m) { BatchId = batchA.Id }, autoSave: true);
            await sleRepo.InsertAsync(new MyERP.Inventory.Entities.StockLedgerEntry(
                Guid.NewGuid(), company.Id, item.Id, wh1.Id, tMinus3, 10m, 100m, 20m, 2000m) { BatchId = batchB.Id }, autoSave: true);
            await sleRepo.InsertAsync(new MyERP.Inventory.Entities.StockLedgerEntry(
                Guid.NewGuid(), company.Id, item.Id, wh2.Id, tMinus3, 10m, 100m, 10m, 1000m) { BatchId = batchA.Id }, autoSave: true);

            // T-1: WH1 issues -6 Batch A
            await sleRepo.InsertAsync(new MyERP.Inventory.Entities.StockLedgerEntry(
                Guid.NewGuid(), company.Id, item.Id, wh1.Id, tMinus1, -6m, 100m, 14m, 1400m) { BatchId = batchA.Id }, autoSave: true);

            // Backdated T-2 reconciliation lowering Batch A in WH1 from 10 down to 5 (< 6 consumed at T-1)
            var currentOutwardBundle = new MyERP.Inventory.Entities.SerialAndBatchBundle(
                Guid.NewGuid(), company.Id, item.Id, wh1.Id,
                MyERP.Inventory.Entities.BundleTransactionType.Outward,
                "StockReconciliation", Guid.Empty, tMinus2) { HasBatchNo = true };
            currentOutwardBundle.AddEntry(new MyERP.Inventory.Entities.SerialAndBatchEntry(
                Guid.NewGuid(), currentOutwardBundle.Id, 10m, 100m, batchId: batchA.Id));
            await bundleRepo.InsertAsync(currentOutwardBundle, autoSave: true);

            var newInwardBundle = new MyERP.Inventory.Entities.SerialAndBatchBundle(
                Guid.NewGuid(), company.Id, item.Id, wh1.Id,
                MyERP.Inventory.Entities.BundleTransactionType.Inward,
                "StockReconciliation", Guid.Empty, tMinus2) { HasBatchNo = true };
            newInwardBundle.AddEntry(new MyERP.Inventory.Entities.SerialAndBatchEntry(
                Guid.NewGuid(), newInwardBundle.Id, 5m, 100m, batchId: batchA.Id));
            await bundleRepo.InsertAsync(newInwardBundle, autoSave: true);

            var reco = await srAppService.CreateAsync(new CreateStockReconciliationDto
            {
                CompanyId = company.Id,
                PostingDate = tMinus2,
                Purpose = "Stock Reconciliation",
                ExpenseAccountId = diffAccount.Id,
                Items =
                [
                    new CreateStockReconciliationItemDto
                    {
                        ItemId = item.Id,
                        WarehouseId = wh1.Id,
                        CurrentQuantity = 10m,
                        CurrentValuationRate = 100m,
                        NewQuantity = 5m,
                        NewValuationRate = 100m,
                        CurrentSerialAndBatchBundleId = currentOutwardBundle.Id,
                        SerialAndBatchBundleId = newInwardBundle.Id,
                    }
                ]
            });

            var ex = await Should.ThrowAsync<Volo.Abp.BusinessException>(() => srAppService.SubmitAsync(reco.Id));
            ex.Code.ShouldBe(MyERPDomainErrorCodes.InsufficientStock);
        });
    }

    [Fact]
    public async Task CreateAsync_RoundsPositiveQtyAndRejectsTinyNegativeBeforeRounding_PR72324()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var company = await GetRequiredService<IRepository<Company, Guid>>().InsertAsync(
                new Company(Guid.NewGuid(), "SR Round Qty Co"), autoSave: true);
            var warehouse = await GetRequiredService<IRepository<MyERP.Inventory.Entities.Warehouse, Guid>>().InsertAsync(
                new MyERP.Inventory.Entities.Warehouse(Guid.NewGuid(), company.Id, "SR Round WH"), autoSave: true);
            var item = await GetRequiredService<IRepository<MyERP.Inventory.Entities.Item, Guid>>().InsertAsync(
                new MyERP.Inventory.Entities.Item(Guid.NewGuid(), company.Id, "SR-RND-1", "SR Round Item", MyERP.Inventory.ItemType.Goods), autoSave: true);

            var srAppService = GetRequiredService<IStockReconciliationAppService>();

            // Tiny negative qty (-0.00001) must be rejected BEFORE rounding to 0
            var negEx = await Should.ThrowAsync<Volo.Abp.BusinessException>(() =>
                srAppService.CreateAsync(new CreateStockReconciliationDto
                {
                    CompanyId = company.Id,
                    PostingDate = DateTime.Today,
                    Purpose = "Stock Reconciliation",
                    Items =
                    [
                        new CreateStockReconciliationItemDto
                        {
                            ItemId = item.Id,
                            WarehouseId = warehouse.Id,
                            NewQuantity = -0.00001m,
                            NewValuationRate = 10m,
                        }
                    ]
                }));
            negEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

            // Positive qty with extra decimals is rounded to qty precision (4 decimals)
            var created = await srAppService.CreateAsync(new CreateStockReconciliationDto
            {
                CompanyId = company.Id,
                PostingDate = DateTime.Today,
                Purpose = "Stock Reconciliation",
                Items =
                [
                    new CreateStockReconciliationItemDto
                    {
                        ItemId = item.Id,
                        WarehouseId = warehouse.Id,
                        NewQuantity = 10.12346m,
                        NewValuationRate = 10m,
                    }
                ]
            });

            created.Items.Length.ShouldBe(1);
            created.Items[0].NewQuantity.ShouldBe(10.1235m);
        });
    }

    [Fact]
    public void WarehouseSearchAndBankImportGuards_ScopeStockAndCheckFileAccess_PR72809_PR72475()
    {
        // PR #72809: hide restricted/other-company warehouse stock and show null when no readable bin
        var whAllowedWithStock = Guid.NewGuid();
        var whAllowedEmpty = Guid.NewGuid();
        var whRestricted = Guid.NewGuid();
        var warehouses = new[]
        {
            (whAllowedEmpty, "Alpha Empty WH"),
            (whRestricted, "Restricted WH"),
            (whAllowedWithStock, "Zeta Stocked WH"),
        };
        var readableBins = new Dictionary<Guid, decimal>
        {
            [whAllowedWithStock] = 12.345m,
            // whRestricted intentionally absent from readableBins even if DB has 999
        };

        var results = MyERP.Inventory.WarehouseAppService.BuildPermissionScopedWarehouseSearchResults(
            warehouses, readableBins, hasBinReadPermission: true);
        results[0].WarehouseId.ShouldBe(whAllowedWithStock);
        results[0].ActualQtyLabel.ShouldBe("Actual Qty : 12.35");
        results[1].WarehouseId.ShouldBe(whAllowedEmpty);
        results[1].ActualQtyLabel.ShouldBeNull();
        results[2].WarehouseId.ShouldBe(whRestricted);
        results[2].ActualQtyLabel.ShouldBeNull();

        // Without Bin read permission, all qty labels are null and sort is purely by name
        var noBinPerm = MyERP.Inventory.WarehouseAppService.BuildPermissionScopedWarehouseSearchResults(
            warehouses, readableBins, hasBinReadPermission: false);
        noBinPerm.ShouldAllBe(r => r.ActualQtyLabel == null);
        noBinPerm[0].WarehouseId.ShouldBe(whAllowedEmpty);

        // PR #72475: bank statement import checks file access before reading
        MyERP.Accounting.BankStatementImportAppService.ValidateImportFileAccess(
            "/private/files/stmt.mt940", url => url == "/private/files/stmt.mt940");
        Should.Throw<Volo.Abp.Authorization.AbpAuthorizationException>(() =>
            MyERP.Accounting.BankStatementImportAppService.ValidateImportFileAccess(
                "/private/files/other-user.mt940", _ => false));
    }

    [Fact]
    public async Task CreateAsync_GeneratesReconciliationNumber_AndCancelRestoresSleBinWithoutDoubleReversal()
    {
        var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
        var whRepo = GetRequiredService<IRepository<MyERP.Inventory.Entities.Warehouse, Guid>>();
        var itemRepo = GetRequiredService<IRepository<MyERP.Inventory.Entities.Item, Guid>>();
        var accountRepo = GetRequiredService<IRepository<Account, Guid>>();
        var fyRepo = GetRequiredService<IRepository<FiscalYear, Guid>>();
        var periodRepo = GetRequiredService<IRepository<AccountingPeriod, Guid>>();
        var seriesRepo = GetRequiredService<IRepository<DocumentSeries, Guid>>();
        var sleRepo = GetRequiredService<IRepository<MyERP.Inventory.Entities.StockLedgerEntry, Guid>>();
        var binRepo = GetRequiredService<IRepository<MyERP.Inventory.Entities.Bin, Guid>>();
        var ccRepo = GetRequiredService<IRepository<CostCenter, Guid>>();
        var jeRepo = GetRequiredService<IRepository<JournalEntry, Guid>>();
        var srAppService = GetRequiredService<IStockReconciliationAppService>();
        var seAppService = GetRequiredService<IStockEntryAppService>();

        var today = DateTime.UtcNow.Date;
        Guid companyId = Guid.Empty, whId = Guid.Empty, itemId = Guid.Empty, diffAccId = Guid.Empty, ccId = Guid.Empty, periodId = Guid.Empty;

        await WithUnitOfWorkAsync(async () =>
        {
            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "SR Cancel Exact Co"), autoSave: true);
            companyId = company.Id;

            await fyRepo.InsertAsync(new FiscalYear(Guid.NewGuid(), company.Id, "FY-SRC", today.AddDays(-30), today.AddDays(30)), autoSave: true);
            await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "JE SRC", "JE", "JESRC-"), autoSave: true);
            await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "SE SRC", "SE", "SESRC-"), autoSave: true);
            await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "StockEntry SRC", "StockEntry", "SESRC-"), autoSave: true);

            var stockAcc = await accountRepo.InsertAsync(new Account(Guid.NewGuid(), company.Id, "1491", "Stock SRC", AccountType.Asset)
            {
                AccountSubType = AccountSubType.Stock,
            }, autoSave: true);
            var diffAcc = await accountRepo.InsertAsync(new Account(Guid.NewGuid(), company.Id, "5291", "Diff SRC", AccountType.Expense), autoSave: true);
            diffAccId = diffAcc.Id;

            var cc = await ccRepo.InsertAsync(new CostCenter(Guid.NewGuid(), company.Id, "SRC CC"), autoSave: true);
            ccId = cc.Id;

            company.DefaultInventoryAccountId = stockAcc.Id;
            company.DefaultExpenseAccountId = diffAcc.Id;
            company.DefaultStockAdjustmentAccountId = diffAcc.Id;
            company.DefaultCostCenterId = cc.Id;
            await companyRepo.UpdateAsync(company, autoSave: true);

            var wh = await whRepo.InsertAsync(new MyERP.Inventory.Entities.Warehouse(Guid.NewGuid(), company.Id, "SRC WH")
            {
                DefaultAccountId = stockAcc.Id,
            }, autoSave: true);
            whId = wh.Id;

            var item = await itemRepo.InsertAsync(
                new MyERP.Inventory.Entities.Item(Guid.NewGuid(), company.Id, "SRC-ITEM", "SRC Item", MyERP.Inventory.ItemType.Goods), autoSave: true);
            itemId = item.Id;
        });

        // Post opening receipt of 10 units @ 10 = 100
        var receipt = await seAppService.CreateAsync(new CreateStockEntryDto
        {
            CompanyId = companyId,
            EntryType = StockEntryType.MaterialReceipt,
            PostingDate = today.AddDays(-1),
            Items =
            {
                new CreateStockEntryItemDto { ItemId = itemId, Quantity = 10m, TargetWarehouseId = whId, ValuationRate = 10m },
            },
        });
        await seAppService.SubmitAsync(receipt.Id);
        await seAppService.PostAsync(receipt.Id);

        // Create reconciliation increasing qty from 10 to 15 -> ReconciliationNumber must be populated
        var created = await srAppService.CreateAsync(new CreateStockReconciliationDto
        {
            CompanyId = companyId,
            PostingDate = today,
            Purpose = "Stock Reconciliation",
            ExpenseAccountId = diffAccId,
            CostCenterId = ccId,
            Items =
            [
                new CreateStockReconciliationItemDto
                {
                    ItemId = itemId,
                    WarehouseId = whId,
                    CurrentQuantity = 10m,
                    CurrentValuationRate = 10m,
                    NewQuantity = 15m,
                    NewValuationRate = 10m,
                },
            ],
        });
        created.ReconciliationNumber.ShouldNotBeNullOrWhiteSpace();
        created.ReconciliationNumber!.ShouldStartWith("SR-");

        // Stock frozen date blocks SubmitAsync
        await WithUnitOfWorkAsync(async () =>
        {
            var c = await companyRepo.GetAsync(companyId);
            c.StockFrozenUpto = today;
            await companyRepo.UpdateAsync(c, autoSave: true);
        });
        var submitFrozenEx = await Should.ThrowAsync<Volo.Abp.BusinessException>(() => srAppService.SubmitAsync(created.Id));
        submitFrozenEx.Code.ShouldBe(MyERPDomainErrorCodes.StockFrozenPeriod);

        // Unfreeze -> SubmitAsync succeeds (Bin = 15, SLE = 15)
        await WithUnitOfWorkAsync(async () =>
        {
            var c = await companyRepo.GetAsync(companyId);
            c.StockFrozenUpto = null;
            await companyRepo.UpdateAsync(c, autoSave: true);
        });
        await srAppService.SubmitAsync(created.Id);

        // Stock frozen date blocks CancelAsync
        await WithUnitOfWorkAsync(async () =>
        {
            var c = await companyRepo.GetAsync(companyId);
            c.StockFrozenUpto = today;
            await companyRepo.UpdateAsync(c, autoSave: true);
        });
        var cancelFrozenEx = await Should.ThrowAsync<Volo.Abp.BusinessException>(() => srAppService.CancelAsync(created.Id));
        cancelFrozenEx.Code.ShouldBe(MyERPDomainErrorCodes.StockFrozenPeriod);

        // Unfreeze stock, close AccountingPeriod -> CancelAsync blocked
        await WithUnitOfWorkAsync(async () =>
        {
            var c = await companyRepo.GetAsync(companyId);
            c.StockFrozenUpto = null;
            await companyRepo.UpdateAsync(c, autoSave: true);

            var period = new AccountingPeriod(Guid.NewGuid(), companyId, "Closed SR Period", today.AddDays(-5), today.AddDays(5));
            period.CloseDocumentType("StockReconciliation");
            await periodRepo.InsertAsync(period, autoSave: true);
            periodId = period.Id;
        });
        await Should.ThrowAsync<Volo.Abp.BusinessException>(() => srAppService.CancelAsync(created.Id));

        // Reopen AccountingPeriod -> CancelAsync succeeds without double-reversing SLE
        await WithUnitOfWorkAsync(async () =>
        {
            var period = await periodRepo.GetAsync(periodId);
            period.Reopen();
            await periodRepo.UpdateAsync(period, autoSave: true);
        });
        var cancelled = await srAppService.CancelAsync(created.Id);
        cancelled.Status.ShouldBe(Core.DocumentStatus.Cancelled);

        await WithUnitOfWorkAsync(async () =>
        {
            // All SLEs for this StockReconciliation must be cancelled (no extra active negative SLE)
            var srSles = await sleRepo.GetListAsync(e => e.VoucherType == "StockReconciliation" && e.VoucherId == created.Id);
            srSles.ShouldNotBeEmpty();
            srSles.All(e => e.IsCancelled).ShouldBeTrue();

            // Active SLE balance and Bin ActualQty must both be restored to 10 (not 5!)
            var activeSles = (await sleRepo.GetListAsync(e => e.ItemId == itemId && e.WarehouseId == whId && !e.IsCancelled))
                .OrderBy(e => e.PostingDate).ThenBy(e => e.CreationTime).ToList();
            activeSles.Last().BalanceQuantity.ShouldBe(10m);

            var bin = (await binRepo.GetListAsync(b => b.ItemId == itemId && b.WarehouseId == whId)).Single();
            bin.ActualQty.ShouldBe(10m);

            // Original + Reversal GL JEs net to zero
            var jes = (await jeRepo.WithDetailsAsync(j => j.Lines))
                .Where(j => j.ReferenceType == "StockReconciliation" && j.ReferenceId == created.Id)
                .ToList();
            jes.Count.ShouldBe(2);
            jes.SelectMany(j => j.Lines)
                .GroupBy(l => l.AccountId)
                .All(g => g.Sum(l => l.IsDebit ? l.Amount : -l.Amount) == 0m)
                .ShouldBeTrue();
        });
    }

    [Fact]
    public async Task SubmitAsync_RefreshesStaleBookBalanceFromLiveSle_KeepsSleBinAndGlAligned()
    {
        var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
        var whRepo = GetRequiredService<IRepository<MyERP.Inventory.Entities.Warehouse, Guid>>();
        var itemRepo = GetRequiredService<IRepository<MyERP.Inventory.Entities.Item, Guid>>();
        var accountRepo = GetRequiredService<IRepository<Account, Guid>>();
        var fyRepo = GetRequiredService<IRepository<FiscalYear, Guid>>();
        var seriesRepo = GetRequiredService<IRepository<DocumentSeries, Guid>>();
        var sleRepo = GetRequiredService<IRepository<MyERP.Inventory.Entities.StockLedgerEntry, Guid>>();
        var binRepo = GetRequiredService<IRepository<MyERP.Inventory.Entities.Bin, Guid>>();
        var jeRepo = GetRequiredService<IRepository<JournalEntry, Guid>>();
        var srAppService = GetRequiredService<IStockReconciliationAppService>();
        var valuationService = GetRequiredService<MyERP.Inventory.DomainServices.StockValuationService>();
        var binService = GetRequiredService<MyERP.Inventory.DomainServices.BinService>();

        var today = DateTime.UtcNow.Date;
        Guid companyId = Guid.Empty, whId = Guid.Empty, itemId = Guid.Empty, expAccountId = Guid.Empty;

        await WithUnitOfWorkAsync(async () =>
        {
            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "SR Stale Book Co")
            {
                EnablePerpetualInventory = true
            }, autoSave: true);
            companyId = company.Id;

            await fyRepo.InsertAsync(new FiscalYear(Guid.NewGuid(), companyId, "FY-SR-STALE", today.AddMonths(-6), today.AddMonths(6)), autoSave: true);
            await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), companyId, "JE SR Stale", "JE", "JESRS-"), autoSave: true);

            var stockAcct = await accountRepo.InsertAsync(new Account(Guid.NewGuid(), companyId, "1401-SRS", "Stock In Hand", AccountType.Asset)
            {
                AccountSubType = AccountSubType.Stock
            }, autoSave: true);
            var expAcct = await accountRepo.InsertAsync(new Account(Guid.NewGuid(), companyId, "5201-SRS", "Stock Adjustment", AccountType.Expense), autoSave: true);
            expAccountId = expAcct.Id;

            var wh = await whRepo.InsertAsync(new MyERP.Inventory.Entities.Warehouse(Guid.NewGuid(), companyId, "SR Stale WH")
            {
                DefaultAccountId = stockAcct.Id
            }, autoSave: true);
            whId = wh.Id;

            var item = await itemRepo.InsertAsync(new MyERP.Inventory.Entities.Item(Guid.NewGuid(), companyId, "SR-STALE-1", "Stale Item", ItemType.Goods), autoSave: true);
            itemId = item.Id;

            // Initial stock: 10 units @ 50 = 500
            await valuationService.CreateLedgerEntryAsync(companyId, itemId, whId, today.AddDays(-2), 10m, 50m, "StockEntry", Guid.NewGuid());
            await binService.ApplyStockMovementAsync(itemId, whId, 10m, 500m);
        });

        // Draft SR recorded when book qty was 10 @ 50 -> counting 12 @ 50
        var draft = await srAppService.CreateAsync(new CreateStockReconciliationDto
        {
            CompanyId = companyId,
            PostingDate = today,
            Purpose = "Stock Reconciliation",
            ExpenseAccountId = expAccountId,
            Items =
            [
                new CreateStockReconciliationItemDto
                {
                    ItemId = itemId,
                    WarehouseId = whId,
                    CurrentQuantity = 10m,
                    CurrentValuationRate = 50m,
                    NewQuantity = 12m,
                    NewValuationRate = 50m,
                }
            ]
        });

        // Before SR is submitted, 4 units leave stock -> live book qty is now 6 @ 50 (value 300)
        await WithUnitOfWorkAsync(async () =>
        {
            await valuationService.CreateLedgerEntryAsync(companyId, itemId, whId, today.AddDays(-1), -4m, 50m, "DeliveryNote", Guid.NewGuid());
            await binService.ApplyStockMovementAsync(itemId, whId, -4m, -200m);
        });

        // Submit must recompute delta against live 6 -> 12 (+6 qty, +300 value), not stale 10 -> 12 (+2)
        var submitted = await srAppService.SubmitAsync(draft.Id);
        submitted.DifferenceAmount.ShouldBe(300m);
        submitted.Items.Single().CurrentQuantity.ShouldBe(6m);
        submitted.Items.Single().QuantityDifference.ShouldBe(6m);
        submitted.Items.Single().DifferenceAmount.ShouldBe(300m);

        await WithUnitOfWorkAsync(async () =>
        {
            var latestSle = (await sleRepo.GetListAsync(e => e.ItemId == itemId && e.WarehouseId == whId && !e.IsCancelled))
                .OrderBy(e => e.PostingDate).ThenBy(e => e.CreationTime).Last();
            latestSle.BalanceQuantity.ShouldBe(12m);
            latestSle.BalanceValue.ShouldBe(600m);

            var bin = (await binRepo.GetListAsync(b => b.ItemId == itemId && b.WarehouseId == whId)).Single();
            bin.ActualQty.ShouldBe(12m);
            bin.StockValue.ShouldBe(600m);

            var je = (await jeRepo.WithDetailsAsync(j => j.Lines))
                .Single(j => j.ReferenceType == "StockReconciliation" && j.ReferenceId == draft.Id);
            je.Lines.Where(l => l.IsDebit).Sum(l => l.Amount).ShouldBe(300m);
            je.Lines.Where(l => !l.IsDebit).Sum(l => l.Amount).ShouldBe(300m);
        });
    }

    [Fact]
    public async Task SubmitAsync_ZeroValuationRateOnlyRevaluation_UpdatesSleBinAndGlToZero()
    {
        var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
        var whRepo = GetRequiredService<IRepository<MyERP.Inventory.Entities.Warehouse, Guid>>();
        var itemRepo = GetRequiredService<IRepository<MyERP.Inventory.Entities.Item, Guid>>();
        var accountRepo = GetRequiredService<IRepository<Account, Guid>>();
        var fyRepo = GetRequiredService<IRepository<FiscalYear, Guid>>();
        var seriesRepo = GetRequiredService<IRepository<DocumentSeries, Guid>>();
        var sleRepo = GetRequiredService<IRepository<MyERP.Inventory.Entities.StockLedgerEntry, Guid>>();
        var jeRepo = GetRequiredService<IRepository<JournalEntry, Guid>>();
        var srAppService = GetRequiredService<IStockReconciliationAppService>();
        var valuationService = GetRequiredService<MyERP.Inventory.DomainServices.StockValuationService>();
        var binService = GetRequiredService<MyERP.Inventory.DomainServices.BinService>();

        var today = DateTime.UtcNow.Date;
        Guid companyId = Guid.Empty, whId = Guid.Empty, itemId = Guid.Empty, expAccountId = Guid.Empty;

        await WithUnitOfWorkAsync(async () =>
        {
            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "SR Zero Rate Co")
            {
                EnablePerpetualInventory = true
            }, autoSave: true);
            companyId = company.Id;

            await fyRepo.InsertAsync(new FiscalYear(Guid.NewGuid(), companyId, "FY-SR-ZERO", today.AddMonths(-6), today.AddMonths(6)), autoSave: true);
            await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), companyId, "JE SR Zero", "JE", "JESRZ-"), autoSave: true);

            var stockAcct = await accountRepo.InsertAsync(new Account(Guid.NewGuid(), companyId, "1401-SRZ", "Stock In Hand", AccountType.Asset)
            {
                AccountSubType = AccountSubType.Stock
            }, autoSave: true);
            var expAcct = await accountRepo.InsertAsync(new Account(Guid.NewGuid(), companyId, "5201-SRZ", "Stock Write-off", AccountType.Expense), autoSave: true);
            expAccountId = expAcct.Id;

            var wh = await whRepo.InsertAsync(new MyERP.Inventory.Entities.Warehouse(Guid.NewGuid(), companyId, "SR Zero WH")
            {
                DefaultAccountId = stockAcct.Id
            }, autoSave: true);
            whId = wh.Id;

            var item = await itemRepo.InsertAsync(new MyERP.Inventory.Entities.Item(Guid.NewGuid(), companyId, "SR-ZERO-1", "Obsolete Item", ItemType.Goods), autoSave: true);
            itemId = item.Id;

            await valuationService.CreateLedgerEntryAsync(companyId, itemId, whId, today.AddDays(-1), 5m, 20m, "StockEntry", Guid.NewGuid());
            await binService.ApplyStockMovementAsync(itemId, whId, 5m, 100m);
        });

        var sr = await srAppService.CreateAsync(new CreateStockReconciliationDto
        {
            CompanyId = companyId,
            PostingDate = today,
            Purpose = "Stock Reconciliation",
            ExpenseAccountId = expAccountId,
            Items =
            [
                new CreateStockReconciliationItemDto
                {
                    ItemId = itemId,
                    WarehouseId = whId,
                    CurrentQuantity = 5m,
                    CurrentValuationRate = 20m,
                    NewQuantity = 5m,
                    NewValuationRate = 0m,
                    AllowZeroValuationRate = true,
                }
            ]
        });

        var submitted = await srAppService.SubmitAsync(sr.Id);
        submitted.DifferenceAmount.ShouldBe(-100m);

        await WithUnitOfWorkAsync(async () =>
        {
            var latestSle = (await sleRepo.GetListAsync(e => e.ItemId == itemId && e.WarehouseId == whId && !e.IsCancelled))
                .OrderBy(e => e.PostingDate).ThenBy(e => e.CreationTime).Last();
            latestSle.BalanceQuantity.ShouldBe(5m);
            latestSle.ValuationRate.ShouldBe(0m);
            latestSle.BalanceValue.ShouldBe(0m);

            var je = (await jeRepo.WithDetailsAsync(j => j.Lines))
                .Single(j => j.ReferenceType == "StockReconciliation" && j.ReferenceId == sr.Id);
            je.Lines.Where(l => l.IsDebit).Sum(l => l.Amount).ShouldBe(100m);
        });
    }
}
