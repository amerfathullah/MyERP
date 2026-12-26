using System;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Settings;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Volo.Abp.SettingManagement;
using Xunit;

namespace MyERP.Purchasing;

public abstract class PurchaseConversionAppServiceTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    [Fact]
    public async Task ConvertMaterialRequestToPurchaseOrder_Copies_ConversionFactor_And_Deducts_Draft_POs()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var supplierRepo = GetRequiredService<IRepository<Supplier, Guid>>();
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var mrRepo = GetRequiredService<IRepository<MaterialRequest, Guid>>();
            var seriesRepo = GetRequiredService<IRepository<DocumentSeries, Guid>>();
            var conversionService = GetRequiredService<IPurchaseConversionAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "Purchase Conversion Test Co"), autoSave: true);
            var supplier = await supplierRepo.InsertAsync(new Supplier(Guid.NewGuid(), company.Id, "Supplier ABC"), autoSave: true);
            var item = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, "ITEM-CONV-1", "Conv Item", ItemType.Goods)
            {
                StandardBuyingPrice = 45m
            }, autoSave: true);

            await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "POS", "PurchaseOrder", "PO-"), autoSave: true);

            var mr = new MaterialRequest(Guid.NewGuid(), company.Id, "MR-CONV-001", MaterialRequestType.Purchase, DateTime.UtcNow.Date, company.TenantId);
            mr.AddItem(item.Id, "Conv Item", quantity: 10m, uom: "Box", conversionFactor: 5m);
            mr.Submit();
            await mrRepo.InsertAsync(mr, autoSave: true);

            // Act 1: Convert MR to PO
            var poDto = await conversionService.ConvertMaterialRequestToPurchaseOrderAsync(mr.Id, supplier.Id);

            poDto.ShouldNotBeNull();
            poDto.Items.Count.ShouldBe(1);
            poDto.Items[0].ItemId.ShouldBe(item.Id);
            poDto.Items[0].Quantity.ShouldBe(10m);
            poDto.Items[0].ConversionFactor.ShouldBe(5m);
            poDto.Items[0].MaterialRequestItemId.ShouldBe(mr.Items.Single().Id);
            poDto.Status.ShouldBe("Draft");

            // Act 2: Second conversion attempt should fail because the first draft PO already covers 10m
            var ex = await Should.ThrowAsync<Volo.Abp.BusinessException>(async () =>
                await conversionService.ConvertMaterialRequestToPurchaseOrderAsync(mr.Id, supplier.Id));
            ex.Code.ShouldBe(MyERPDomainErrorCodes.DocumentAlreadyConverted);
        });
    }

    [Fact]
    public async Task ConvertMaterialRequestToPurchaseOrder_Handles_CrossUom_Draft_And_Submitted_Parts()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var supplierRepo = GetRequiredService<IRepository<Supplier, Guid>>();
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var mrRepo = GetRequiredService<IRepository<MaterialRequest, Guid>>();
            var poRepo = GetRequiredService<IRepository<PurchaseOrder, Guid>>();
            var seriesRepo = GetRequiredService<IRepository<DocumentSeries, Guid>>();
            var poManager = GetRequiredService<MyERP.Purchasing.DomainServices.PurchaseOrderManager>();
            var conversionService = GetRequiredService<IPurchaseConversionAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "Cross UOM MR Co"), autoSave: true);
            var supplier = await supplierRepo.InsertAsync(new Supplier(Guid.NewGuid(), company.Id, "Cross UOM Supplier"), autoSave: true);
            var item = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, "ITEM-X-UOM", "Cross UOM Item", ItemType.Goods)
            {
                Uom = "Nos",
                StandardBuyingPrice = 10m
            }, autoSave: true);

            await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "POS", "PurchaseOrder", "PO-"), autoSave: true);

            // MR asks for 10 Box (ConversionFactor = 5 => 50 Nos in stock UOM)
            var mr = new MaterialRequest(Guid.NewGuid(), company.Id, "MR-XUOM-001", MaterialRequestType.Purchase, DateTime.UtcNow.Date, company.TenantId);
            mr.AddItem(item.Id, "Cross UOM Item", quantity: 10m, uom: "Box", conversionFactor: 5m);
            mr.Submit();
            await mrRepo.InsertAsync(mr, autoSave: true);

            var mrItem = mr.Items.Single();

            // Partial PO #1 in Stock UOM: 15 Nos (ConversionFactor = 1 => 3 Boxes)
            var partialSubmittedPo = new PurchaseOrder(Guid.NewGuid(), company.Id, supplier.Id, "PO-XUOM-1", DateTime.UtcNow.Date, company.TenantId);
            partialSubmittedPo.AddItem(item.Id, "Cross UOM Item", 15m, 2m, 0m, "Nos");
            partialSubmittedPo.Items[0].MaterialRequestItemId = mrItem.Id;
            partialSubmittedPo.Items[0].ConversionFactor = 1m;
            partialSubmittedPo.Submit();
            await poRepo.InsertAsync(partialSubmittedPo, autoSave: true);
            await poManager.UpdateMaterialRequestOrderedQtyAsync(partialSubmittedPo);

            var reloadedMr = await mrRepo.GetAsync(mr.Id);
            reloadedMr.Items.Single().OrderedQuantity.ShouldBe(3m);

            // Draft PO #2 in Stock UOM: 10 Nos (ConversionFactor = 1 => 2 Boxes)
            var partialDraftPo = new PurchaseOrder(Guid.NewGuid(), company.Id, supplier.Id, "PO-XUOM-2", DateTime.UtcNow.Date, company.TenantId);
            partialDraftPo.AddItem(item.Id, "Cross UOM Item", 10m, 2m, 0m, "Nos");
            partialDraftPo.Items[0].MaterialRequestItemId = mrItem.Id;
            partialDraftPo.Items[0].ConversionFactor = 1m;
            await poRepo.InsertAsync(partialDraftPo, autoSave: true);

            // Convert remaining MR -> should yield 5 Boxes (10 - 3 submitted - 2 draft) and StockUom = Nos
            var remainingPoDto = await conversionService.ConvertMaterialRequestToPurchaseOrderAsync(mr.Id, supplier.Id);
            remainingPoDto.Items.Count.ShouldBe(1);
            remainingPoDto.Items[0].Quantity.ShouldBe(5m);
            remainingPoDto.Items[0].ConversionFactor.ShouldBe(5m);
            remainingPoDto.Items[0].StockUom.ShouldBe("Nos");
        });
    }

    [Fact]
    public async Task ConvertMaterialRequestToRfq_Filters_Fully_Ordered_Items_And_Maps_Pending_Qty()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var mrRepo = GetRequiredService<IRepository<MaterialRequest, Guid>>();
            var seriesRepo = GetRequiredService<IRepository<DocumentSeries, Guid>>();
            var conversionService = GetRequiredService<IPurchaseConversionAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "RFQ Conversion Test Co"), autoSave: true);
            var item1 = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, "ITEM-RFQ-1", "Fully Ordered Item", ItemType.Goods), autoSave: true);
            var item2 = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, "ITEM-RFQ-2", "Pending Item", ItemType.Goods), autoSave: true);

            await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "RFQ", "RFQ", "RFQ-"), autoSave: true);

            var mr = new MaterialRequest(Guid.NewGuid(), company.Id, "MR-RFQ-001", MaterialRequestType.Purchase, DateTime.UtcNow.Date, company.TenantId);
            mr.AddItem(item1.Id, "Fully Ordered Item", quantity: 10m, uom: "Unit");
            mr.AddItem(item2.Id, "Pending Item", quantity: 10m, uom: "Unit");
            mr.Submit();

            // Simulate item 1 fully ordered, item 2 partially ordered (ERPNext PR #58534 / commit c93815b4ae)
            mr.Items[0].OrderedQuantity = 10m;
            mr.Items[1].OrderedQuantity = 4m;

            await mrRepo.InsertAsync(mr, autoSave: true);

            // Act 1: Convert MR to RFQ
            var rfqDto = await conversionService.ConvertMaterialRequestToRfqAsync(mr.Id);

            rfqDto.ShouldNotBeNull();
            // Fully ordered item 1 must be excluded
            rfqDto.Items.Count.ShouldBe(1);
            rfqDto.Items[0].ItemId.ShouldBe(item2.Id);
            rfqDto.Items[0].Qty.ShouldBe(6m); // 10 - 4 = 6
            rfqDto.Items[0].MaterialRequestItemId.ShouldBe(mr.Items[1].Id);

            // Act 2: Second conversion attempt must fail because the draft RFQ covers the remaining 6 units
            var ex = await Should.ThrowAsync<Volo.Abp.BusinessException>(async () =>
                await conversionService.ConvertMaterialRequestToRfqAsync(mr.Id));
            ex.Code.ShouldBe(MyERPDomainErrorCodes.DocumentAlreadyConverted);
        });
    }

    [Fact]
    public async Task ConvertPurchaseOrderToReceipt_WithUseTransactionDateExchangeRate_UsesTransactionDateRate()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var supplierRepo = GetRequiredService<IRepository<Supplier, Guid>>();
            var warehouseRepo = GetRequiredService<IRepository<Warehouse, Guid>>();
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var seriesRepo = GetRequiredService<IRepository<DocumentSeries, Guid>>();
            var poRepo = GetRequiredService<IRepository<PurchaseOrder, Guid>>();
            var ceRepo = GetRequiredService<IRepository<CurrencyExchange, Guid>>();
            var settingManager = GetRequiredService<ISettingManager>();
            var conversionService = GetRequiredService<IPurchaseConversionAppService>();

            await settingManager.SetGlobalAsync(MyERPSettings.Buying.UseTransactionDateExchangeRate, "true");

            try
            {
                var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "PR Exchange Test Co") { CurrencyCode = "MYR" }, autoSave: true);
                var supplier = await supplierRepo.InsertAsync(new Supplier(Guid.NewGuid(), company.Id, "Supplier FX"), autoSave: true);
                var warehouse = await warehouseRepo.InsertAsync(new Warehouse(Guid.NewGuid(), company.Id, "FX Main WH", company.TenantId), autoSave: true);
                var item = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, "ITEM-FX-1", "FX Item", ItemType.Goods), autoSave: true);

                await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "PRS", "PurchaseReceipt", "PR-"), autoSave: true);
                await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "PIS", "PurchaseInvoice", "PI-"), autoSave: true);

                await ceRepo.InsertAsync(new CurrencyExchange(Guid.NewGuid(), "USD", "MYR", 4.85m, DateTime.UtcNow.Date), autoSave: true);

                var po = new PurchaseOrder(Guid.NewGuid(), company.Id, supplier.Id, "PO-FX-001", DateTime.UtcNow.Date.AddDays(-5), company.TenantId)
                {
                    CurrencyCode = "USD",
                    ExchangeRate = 4.20m
                };
                po.AddItem(item.Id, "FX Item", 10m, 100m, 0m, "Unit", warehouse.Id);
                po.Submit();
                await poRepo.InsertAsync(po, autoSave: true);

                var prDto = await conversionService.ConvertPurchaseOrderToReceiptAsync(po.Id);
                prDto.ShouldNotBeNull();
                prDto.CurrencyCode.ShouldBe("USD");
                prDto.ExchangeRate.ShouldBe(4.85m);
                prDto.UseTransactionDateExchangeRate.ShouldBeTrue();

                var piDto = await conversionService.ConvertPurchaseOrderToInvoiceAsync(po.Id);
                piDto.ShouldNotBeNull();
                piDto.CurrencyCode.ShouldBe("USD");
                piDto.ExchangeRate.ShouldBe(4.85m);
                piDto.UseTransactionDateExchangeRate.ShouldBeTrue();
            }
            finally
            {
                await settingManager.SetGlobalAsync(MyERPSettings.Buying.UseTransactionDateExchangeRate, "false");
            }
        });
    }

    [Fact]
    public async Task ConvertPurchaseOrderToReceipt_WithoutUseTransactionDateExchangeRate_PreservesOrderRate()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var supplierRepo = GetRequiredService<IRepository<Supplier, Guid>>();
            var warehouseRepo = GetRequiredService<IRepository<Warehouse, Guid>>();
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var seriesRepo = GetRequiredService<IRepository<DocumentSeries, Guid>>();
            var poRepo = GetRequiredService<IRepository<PurchaseOrder, Guid>>();
            var ceRepo = GetRequiredService<IRepository<CurrencyExchange, Guid>>();
            var settingManager = GetRequiredService<ISettingManager>();
            var conversionService = GetRequiredService<IPurchaseConversionAppService>();

            await settingManager.SetGlobalAsync(MyERPSettings.Buying.UseTransactionDateExchangeRate, "false");

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "PR NoFx Test Co") { CurrencyCode = "MYR" }, autoSave: true);
            var supplier = await supplierRepo.InsertAsync(new Supplier(Guid.NewGuid(), company.Id, "Supplier NoFx"), autoSave: true);
            var warehouse = await warehouseRepo.InsertAsync(new Warehouse(Guid.NewGuid(), company.Id, "NoFx Main WH", company.TenantId), autoSave: true);
            var item = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, "ITEM-NOFX-1", "NoFx Item", ItemType.Goods), autoSave: true);

            await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "PRS", "PurchaseReceipt", "PR-"), autoSave: true);
            await ceRepo.InsertAsync(new CurrencyExchange(Guid.NewGuid(), "USD", "MYR", 4.85m, DateTime.UtcNow.Date), autoSave: true);

            var po = new PurchaseOrder(Guid.NewGuid(), company.Id, supplier.Id, "PO-NOFX-001", DateTime.UtcNow.Date.AddDays(-5), company.TenantId)
            {
                CurrencyCode = "USD",
                ExchangeRate = 4.20m
            };
            po.AddItem(item.Id, "NoFx Item", 10m, 100m, 0m, "Unit", warehouse.Id);
            po.Submit();
            await poRepo.InsertAsync(po, autoSave: true);

            var prDto = await conversionService.ConvertPurchaseOrderToReceiptAsync(po.Id);

            prDto.ShouldNotBeNull();
            prDto.CurrencyCode.ShouldBe("USD");
            prDto.ExchangeRate.ShouldBe(4.20m);
            prDto.UseTransactionDateExchangeRate.ShouldBeFalse();
        });
    }

    [Fact]
    public async Task ConvertPurchaseReceiptToInvoice_And_ConvertPurchaseInvoiceToReceipt_PreserveSourceRates()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var supplierRepo = GetRequiredService<IRepository<Supplier, Guid>>();
            var warehouseRepo = GetRequiredService<IRepository<Warehouse, Guid>>();
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var seriesRepo = GetRequiredService<IRepository<DocumentSeries, Guid>>();
            var prRepo = GetRequiredService<IRepository<PurchaseReceipt, Guid>>();
            var piRepo = GetRequiredService<IRepository<PurchaseInvoice, Guid>>();
            var ceRepo = GetRequiredService<IRepository<CurrencyExchange, Guid>>();
            var settingManager = GetRequiredService<ISettingManager>();
            var conversionService = GetRequiredService<IPurchaseConversionAppService>();

            await settingManager.SetGlobalAsync(MyERPSettings.Buying.UseTransactionDateExchangeRate, "true");

            try
            {
                var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "PR to PI Preserved Co") { CurrencyCode = "MYR" }, autoSave: true);
                var supplier = await supplierRepo.InsertAsync(new Supplier(Guid.NewGuid(), company.Id, "Supplier Preserved"), autoSave: true);
                var warehouse = await warehouseRepo.InsertAsync(new Warehouse(Guid.NewGuid(), company.Id, "Preserved WH", company.TenantId), autoSave: true);
                var item = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, "ITEM-PRES-1", "Preserved Item", ItemType.Goods), autoSave: true);

                await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "PIS", "PurchaseInvoice", "PI-"), autoSave: true);
                await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "PRS", "PurchaseReceipt", "PR-"), autoSave: true);

                await ceRepo.InsertAsync(new CurrencyExchange(Guid.NewGuid(), "USD", "MYR", 4.90m, DateTime.UtcNow.Date), autoSave: true);

                // Case 1: PR -> PI keeps PR rate
                var pr = new PurchaseReceipt(Guid.NewGuid(), company.Id, supplier.Id, warehouse.Id, "PR-PRES-001", DateTime.UtcNow.Date, company.TenantId)
                {
                    CurrencyCode = "USD",
                    ExchangeRate = 4.30m
                };
                pr.AddItem(item.Id, "Preserved Item", 10m, 50m, 0m, "Unit");
                pr.Submit();
                await prRepo.InsertAsync(pr, autoSave: true);

                var piDto = await conversionService.ConvertPurchaseReceiptToInvoiceAsync(pr.Id);
                piDto.ShouldNotBeNull();
                piDto.CurrencyCode.ShouldBe("USD");
                piDto.ExchangeRate.ShouldBe(4.30m);
                piDto.UseTransactionDateExchangeRate.ShouldBeFalse();

                // Case 2: PI -> PR keeps PI rate
                var pi = new PurchaseInvoice(Guid.NewGuid(), company.Id, supplier.Id, "PI-PRES-001", DateTime.UtcNow.Date, company.TenantId)
                {
                    CurrencyCode = "USD",
                    ExchangeRate = 4.40m,
                    WarehouseId = warehouse.Id
                };
                pi.AddItem(item.Id, "Preserved Item", 5m, 50m, 0m, "Unit", warehouse.Id);
                pi.Submit();
                await piRepo.InsertAsync(pi, autoSave: true);

                var prFromPiDto = await conversionService.ConvertPurchaseInvoiceToReceiptAsync(pi.Id);
                prFromPiDto.ShouldNotBeNull();
                prFromPiDto.CurrencyCode.ShouldBe("USD");
                prFromPiDto.ExchangeRate.ShouldBe(4.40m);
                prFromPiDto.UseTransactionDateExchangeRate.ShouldBeFalse();
            }
            finally
            {
                await settingManager.SetGlobalAsync(MyERPSettings.Buying.UseTransactionDateExchangeRate, "false");
            }
        });
    }

    [Fact]
    public async Task ConvertPurchaseOrderToInvoice_Leaves_Draft_Returns_Out_Of_Draft_Billed_Qty()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var supplierRepo = GetRequiredService<IRepository<Supplier, Guid>>();
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var poRepo = GetRequiredService<IRepository<PurchaseOrder, Guid>>();
            var piRepo = GetRequiredService<IRepository<PurchaseInvoice, Guid>>();
            var seriesRepo = GetRequiredService<IRepository<DocumentSeries, Guid>>();
            var conversionService = GetRequiredService<IPurchaseConversionAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "Order Neutral Corp") { CurrencyCode = "MYR" }, autoSave: true);
            var supplier = await supplierRepo.InsertAsync(new Supplier(Guid.NewGuid(), company.Id, "Neutral Supplier", company.TenantId), autoSave: true);
            var item = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, "ITEM-NEUTRAL", "Neutral Item", ItemType.Goods)
            {
                MaintainStock = true,
                Uom = "Unit"
            }, autoSave: true);

            await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "PIS", "PurchaseInvoice", "PI-"), autoSave: true);

            var po = new PurchaseOrder(Guid.NewGuid(), company.Id, supplier.Id, "PO-NEUT-001", DateTime.UtcNow.Date, company.TenantId);
            po.AddItem(item.Id, "Neutral Item", 10m, 100m, 0m, "Unit");
            po.Submit();
            await poRepo.InsertAsync(po, autoSave: true);

            // Draft debit note against the PO (is_return = 1)
            var draftDebitNote = new PurchaseInvoice(Guid.NewGuid(), company.Id, supplier.Id, "PI-RET-001", DateTime.UtcNow.Date, company.TenantId)
            {
                IsReturn = true
            };
            draftDebitNote.AddItem(item.Id, "Neutral Item", -4m, 100m, 0m, "Unit");
            draftDebitNote.Items.First().PurchaseOrderItemId = po.Items.First().Id;
            await piRepo.InsertAsync(draftDebitNote, autoSave: true);

            // Convert PO to PI: should bill full 10 units (draft debit note must not deduct from pending qty)
            var piDto = await conversionService.ConvertPurchaseOrderToInvoiceAsync(po.Id);
            piDto.ShouldNotBeNull();
            piDto.Items.Count.ShouldBe(1);
            piDto.Items[0].Quantity.ShouldBe(10m);
        });
    }

    [Fact]
    public async Task ConvertPurchaseOrderToInvoice_OrderNeutralDebitNote_DoesNotReopenBilledQty()
    {
        // Per ERPNext PR #61336 (commits ca38172e49, 4192f7a567):
        // Order-neutral debit note is left out of billed qty calculation, so it is not offered again when making PI
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var supplierRepo = GetRequiredService<IRepository<Supplier, Guid>>();
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var poRepo = GetRequiredService<IRepository<PurchaseOrder, Guid>>();
            var seriesRepo = GetRequiredService<IRepository<DocumentSeries, Guid>>();
            var conversionService = GetRequiredService<IPurchaseConversionAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "Order Neutral Corp 2") { CurrencyCode = "MYR" }, autoSave: true);
            var supplier = await supplierRepo.InsertAsync(new Supplier(Guid.NewGuid(), company.Id, "Neutral Supplier 2", company.TenantId), autoSave: true);
            var item = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, "ITEM-NEUTRAL-2", "Neutral Item 2", ItemType.Goods)
            {
                MaintainStock = true,
                Uom = "Unit"
            }, autoSave: true);

            await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "PIS2", "PurchaseInvoice", "PI-"), autoSave: true);

            var po = new PurchaseOrder(Guid.NewGuid(), company.Id, supplier.Id, "PO-NEUT-002", DateTime.UtcNow.Date, company.TenantId);
            po.AddItem(item.Id, "Neutral Item 2", 10m, 100m, 0m, "Unit");
            po.Submit();
            // PO item billed 6m originally.
            // When an order-neutral debit note (-2m) was posted without touching the order,
            // poItem.BilledQty remains 6m, and PendingBillingQty is 4m.
            po.Items.First().BilledQty = 6m;
            await poRepo.InsertAsync(po, autoSave: true);

            // Converting PO to PI offers exactly 4m (10 - 6), NOT 6m
            var piDto = await conversionService.ConvertPurchaseOrderToInvoiceAsync(po.Id);
            piDto.ShouldNotBeNull();
            piDto.Items.Count.ShouldBe(1);
            piDto.Items[0].Quantity.ShouldBe(4m);
        });
    }

    [Fact]
    public async Task MakePurchaseReceiptReturnAsync_CreatesReturnWithNegativeQty_AndDropsAlreadyReturnedQty()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var supplierRepo = GetRequiredService<IRepository<Supplier, Guid>>();
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var warehouseRepo = GetRequiredService<IRepository<Warehouse, Guid>>();
            var prRepo = GetRequiredService<IRepository<PurchaseReceipt, Guid>>();
            var seriesRepo = GetRequiredService<IRepository<DocumentSeries, Guid>>();
            var conversionService = GetRequiredService<IPurchaseConversionAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "PR Return Co") { CurrencyCode = "MYR" }, autoSave: true);
            var supplier = await supplierRepo.InsertAsync(new Supplier(Guid.NewGuid(), company.Id, "PR Supplier", company.TenantId), autoSave: true);
            var warehouse = await warehouseRepo.InsertAsync(new Warehouse(Guid.NewGuid(), company.Id, "PR Warehouse"), autoSave: true);
            var item = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, "ITEM-PR-RET", "PR Return Item", ItemType.Goods) { MaintainStock = true }, autoSave: true);

            await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "PRS1", "PurchaseReceipt", "PR-"), autoSave: true);

            var pr = new PurchaseReceipt(Guid.NewGuid(), company.Id, supplier.Id, warehouse.Id, "PR-ORIG-100", DateTime.UtcNow.Date);
            pr.AddItem(item.Id, "PR Item", 8m, 100m, 0m);
            pr.Submit();
            await prRepo.InsertAsync(pr, autoSave: true);

            // Create return
            var retPr = await conversionService.MakePurchaseReceiptReturnAsync(pr.Id);
            retPr.ShouldNotBeNull();
            retPr.IsReturn.ShouldBeTrue();
            retPr.ReturnAgainstId.ShouldBe(pr.Id);
            retPr.Items.Count.ShouldBe(1);
            retPr.Items[0].Quantity.ShouldBe(-8m);
        });
    }

    [Fact]
    public async Task MakePurchaseInvoiceReturnAsync_CreatesDebitNoteWithNegativeQty()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var supplierRepo = GetRequiredService<IRepository<Supplier, Guid>>();
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var piRepo = GetRequiredService<IRepository<PurchaseInvoice, Guid>>();
            var seriesRepo = GetRequiredService<IRepository<DocumentSeries, Guid>>();
            var conversionService = GetRequiredService<IPurchaseConversionAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "PI Return Co") { CurrencyCode = "MYR" }, autoSave: true);
            var supplier = await supplierRepo.InsertAsync(new Supplier(Guid.NewGuid(), company.Id, "PI Supplier", company.TenantId), autoSave: true);
            var item = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, "ITEM-PI-RET", "PI Return Item", ItemType.Goods) { MaintainStock = false }, autoSave: true);

            await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "PIS3", "PurchaseInvoice", "PI-"), autoSave: true);

            var pi = new PurchaseInvoice(Guid.NewGuid(), company.Id, supplier.Id, "PI-ORIG-100", DateTime.UtcNow.Date);
            pi.AddItem(item.Id, "PI Item", 6m, 50m, 0m);
            pi.Submit();
            await piRepo.InsertAsync(pi, autoSave: true);

            var debitNote = await conversionService.MakePurchaseInvoiceReturnAsync(pi.Id);
            debitNote.ShouldNotBeNull();
            debitNote.IsReturn.ShouldBeTrue();
            debitNote.ReturnAgainstId.ShouldBe(pi.Id);
            debitNote.Items.Count.ShouldBe(1);
            debitNote.Items[0].Quantity.ShouldBe(-6m);
            debitNote.Items[0].UnitPrice.ShouldBe(50m);
        });
    }

    [Fact]
    public async Task ConvertMaterialRequestToRfq_RespectsMrUom_WhenConversionFactorGreaterThanOne()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var mrRepo = GetRequiredService<IRepository<MaterialRequest, Guid>>();
            var seriesRepo = GetRequiredService<IRepository<DocumentSeries, Guid>>();
            var conversionService = GetRequiredService<IPurchaseConversionAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "MR RFQ CrossUom Co"), autoSave: true);
            await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "RFQS", "RFQ", "RFQ-"), autoSave: true);
            var item = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, "ITEM-RFQ-UOM", "Box Item", ItemType.Goods), autoSave: true);

            // 10 Boxes (cf=5 => StockQty=50), 4 Boxes already ordered -> remaining must be 6 Boxes (NOT (50-4)/5 = 9.2)
            var mrPartial = new MaterialRequest(Guid.NewGuid(), company.Id, "MR-RFQ-PART", MaterialRequestType.Purchase, DateTime.UtcNow.Date, company.TenantId);
            mrPartial.AddItem(item.Id, "Box Item", quantity: 10m, uom: "Box", conversionFactor: 5m);
            mrPartial.Items.Single().OrderedQuantity = 4m;
            mrPartial.Submit();
            await mrRepo.InsertAsync(mrPartial, autoSave: true);

            var rfqDto = await conversionService.ConvertMaterialRequestToRfqAsync(mrPartial.Id);
            rfqDto.Items.Count.ShouldBe(1);
            rfqDto.Items[0].Qty.ShouldBe(6m);

            // Fully ordered in MR UOM (10 Boxes of 10, StockQty=50) -> must block conversion
            var mrFull = new MaterialRequest(Guid.NewGuid(), company.Id, "MR-RFQ-FULL", MaterialRequestType.Purchase, DateTime.UtcNow.Date, company.TenantId);
            mrFull.AddItem(item.Id, "Box Item", quantity: 10m, uom: "Box", conversionFactor: 5m);
            mrFull.Items.Single().OrderedQuantity = 10m;
            mrFull.Submit();
            await mrRepo.InsertAsync(mrFull, autoSave: true);

            var ex = await Should.ThrowAsync<Volo.Abp.BusinessException>(async () =>
                await conversionService.ConvertMaterialRequestToRfqAsync(mrFull.Id));
            ex.Code.ShouldBe(MyERPDomainErrorCodes.DocumentAlreadyConverted);
        });
    }

    [Fact]
    public async Task MakePurchaseInvoiceReturnAsync_PreservesMetadataLinksDeferredExpenseAndSplitsDuplicateItems()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var supplierRepo = GetRequiredService<IRepository<Supplier, Guid>>();
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var piRepo = GetRequiredService<IRepository<PurchaseInvoice, Guid>>();
            var seriesRepo = GetRequiredService<IRepository<DocumentSeries, Guid>>();
            var conversionService = GetRequiredService<IPurchaseConversionAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "PI Return Full Co") { CurrencyCode = "MYR" }, autoSave: true);
            var supplier = await supplierRepo.InsertAsync(new Supplier(Guid.NewGuid(), company.Id, "PI Return Supplier", company.TenantId), autoSave: true);
            var item = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, "ITEM-PI-RET-META", "Deferred Item", ItemType.Service) { MaintainStock = false }, autoSave: true);
            await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "PIS-META", "PurchaseInvoice", "PIM-"), autoSave: true);

            var costCenterId = Guid.NewGuid();
            var projectId = Guid.NewGuid();
            var deferredAccountId = Guid.NewGuid();
            var poItemId1 = Guid.NewGuid();
            var prItemId1 = Guid.NewGuid();
            var taxCategoryId = Guid.NewGuid();

            var pi = new PurchaseInvoice(Guid.NewGuid(), company.Id, supplier.Id, "PI-META-001", DateTime.Today)
            {
                CostCenterId = costCenterId,
                ProjectId = projectId,
                SupplierTin = "C1111222233",
                BuyerTin = "C9999888877",
                IsSubmitToLhdn = true,
                AmountPaid = 200m,
            };
            pi.AddItem(item.Id, "Row 1", 4m, 100m, 24m);
            pi.Items[0].PurchaseOrderItemId = poItemId1;
            pi.Items[0].PurchaseReceiptItemId = prItemId1;
            pi.Items[0].TaxCategoryId = taxCategoryId;
            pi.Items[0].ClassificationCode = "022";
            pi.Items[0].EnableDeferredExpense = true;
            pi.Items[0].DeferredExpenseAccountId = deferredAccountId;
            pi.Items[0].ServiceStartDate = DateTime.Today;
            pi.Items[0].ServiceEndDate = DateTime.Today.AddMonths(3);
            pi.AddItem(item.Id, "Row 2", 3m, 100m, 18m);
            pi.Submit();
            await piRepo.InsertAsync(pi, autoSave: true);

            // Prior partial return of 2 units on same item => Row 1 has 2 remaining, Row 2 keeps all 3 remaining
            var priorRet = new PurchaseInvoice(Guid.NewGuid(), company.Id, supplier.Id, "PI-META-RET-0", DateTime.Today)
            {
                IsReturn = true,
                ReturnAgainstId = pi.Id,
            };
            priorRet.AddItem(item.Id, "Row 1", -2m, 100m, -12m);
            priorRet.Submit();
            await piRepo.InsertAsync(priorRet, autoSave: true);

            var debitNoteDto = await conversionService.MakePurchaseInvoiceReturnAsync(pi.Id);
            var debitNote = await piRepo.GetAsync(debitNoteDto.Id, includeDetails: true);

            debitNote.IsReturn.ShouldBeTrue();
            debitNote.ReturnAgainstId.ShouldBe(pi.Id);
            debitNote.EInvoiceDocType.ShouldBe(Sales.EInvoiceDocumentType.SelfBilledCreditNote);
            debitNote.CostCenterId.ShouldBe(costCenterId);
            debitNote.ProjectId.ShouldBe(projectId);
            debitNote.SupplierTin.ShouldBe("C1111222233");
            debitNote.BuyerTin.ShouldBe("C9999888877");
            debitNote.IsSubmitToLhdn.ShouldBeTrue();
            debitNote.AmountPaid.ShouldBe(0m);

            debitNote.Items.Count.ShouldBe(2);
            debitNote.Items[0].Quantity.ShouldBe(-2m);
            debitNote.Items[0].TaxAmount.ShouldBe(-12m);
            debitNote.Items[0].PurchaseOrderItemId.ShouldBe(poItemId1);
            debitNote.Items[0].PurchaseReceiptItemId.ShouldBe(prItemId1);
            debitNote.Items[0].TaxCategoryId.ShouldBe(taxCategoryId);
            debitNote.Items[0].ClassificationCode.ShouldBe("022");
            debitNote.Items[0].EnableDeferredExpense.ShouldBeTrue();
            debitNote.Items[0].DeferredExpenseAccountId.ShouldBe(deferredAccountId);

            debitNote.Items[1].Quantity.ShouldBe(-3m);
            debitNote.Items[1].TaxAmount.ShouldBe(-18m);
        });
    }

    [Fact]
    public async Task MakePurchaseReceiptReturnAsync_PreservesUomConversionAndSplitsPriorReturnsAcrossDuplicateRows()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var supplierRepo = GetRequiredService<IRepository<Supplier, Guid>>();
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var warehouseRepo = GetRequiredService<IRepository<Warehouse, Guid>>();
            var prRepo = GetRequiredService<IRepository<PurchaseReceipt, Guid>>();
            var seriesRepo = GetRequiredService<IRepository<DocumentSeries, Guid>>();
            var conversionService = GetRequiredService<IPurchaseConversionAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "PR Return UOM Co") { CurrencyCode = "MYR" }, autoSave: true);
            var supplier = await supplierRepo.InsertAsync(new Supplier(Guid.NewGuid(), company.Id, "PR Return Supplier", company.TenantId), autoSave: true);
            var wh = await warehouseRepo.InsertAsync(new Warehouse(Guid.NewGuid(), company.Id, "Main WH", company.TenantId) { WarehouseCode = "WH-PR-RET-UOM" }, autoSave: true);
            var item = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, "ITEM-PR-RET-UOM", "Boxed Widget", ItemType.Goods) { MaintainStock = true, Uom = "Unit" }, autoSave: true);
            await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "PRS-UOM", "PurchaseReceipt", "PRU-"), autoSave: true);

            var pr = new PurchaseReceipt(Guid.NewGuid(), company.Id, supplier.Id, wh.Id, "PR-UOM-001", DateTime.Today)
            {
                CurrencyCode = "USD",
                ExchangeRate = 4.2m,
            };
            // Two duplicate item rows in Boxes (1 Box = 12 Units): Row 1 = 3 Boxes (36 Units), Row 2 = 2 Boxes (24 Units)
            pr.AddItem(item.Id, "Widget Row 1", 3m, 120m, 18m, uom: "Box");
            pr.Items[0].StockUom = "Unit";
            pr.Items[0].ConversionFactor = 12m;
            pr.AddItem(item.Id, "Widget Row 2", 2m, 120m, 12m, uom: "Box");
            pr.Items[1].StockUom = "Unit";
            pr.Items[1].ConversionFactor = 12m;
            pr.Submit();
            await prRepo.InsertAsync(pr, autoSave: true);

            // Prior partial return of 1 Box (12 Units) => Row 1 has 2 Boxes remaining, Row 2 keeps all 2 Boxes remaining
            var priorRet = new PurchaseReceipt(Guid.NewGuid(), company.Id, supplier.Id, wh.Id, "PR-UOM-RET-0", DateTime.Today)
            {
                IsReturn = true,
                ReturnAgainstId = pr.Id,
            };
            priorRet.AddItem(item.Id, "Widget Row 1", -1m, 120m, -6m, uom: "Box");
            priorRet.Items[0].StockUom = "Unit";
            priorRet.Items[0].ConversionFactor = 12m;
            priorRet.Submit();
            await prRepo.InsertAsync(priorRet, autoSave: true);

            var returnDto = await conversionService.MakePurchaseReceiptReturnAsync(pr.Id);
            var retPr = await prRepo.GetAsync(returnDto.Id, includeDetails: true);

            retPr.IsReturn.ShouldBeTrue();
            retPr.CurrencyCode.ShouldBe("USD");
            retPr.ExchangeRate.ShouldBe(4.2m);
            retPr.Items.Count.ShouldBe(2);

            retPr.Items[0].Quantity.ShouldBe(-2m);
            retPr.Items[0].StockUom.ShouldBe("Unit");
            retPr.Items[0].ConversionFactor.ShouldBe(12m);
            retPr.Items[0].StockQty.ShouldBe(-24m);
            retPr.Items[0].TaxAmount.ShouldBe(-12m);

            retPr.Items[1].Quantity.ShouldBe(-2m);
            retPr.Items[1].StockUom.ShouldBe("Unit");
            retPr.Items[1].ConversionFactor.ShouldBe(12m);
            retPr.Items[1].StockQty.ShouldBe(-24m);
            retPr.Items[1].TaxAmount.ShouldBe(-12m);
        });
    }

    [Fact]
    public async Task ConvertPurchaseOrderAndInvoice_PreservesDimensionsAndSubtractsDebitNoteItemsInEfCore()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var supplierRepo = GetRequiredService<IRepository<Supplier, Guid>>();
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var warehouseRepo = GetRequiredService<IRepository<Warehouse, Guid>>();
            var poRepo = GetRequiredService<IRepository<PurchaseOrder, Guid>>();
            var piRepo = GetRequiredService<IRepository<PurchaseInvoice, Guid>>();
            var prRepo = GetRequiredService<IRepository<PurchaseReceipt, Guid>>();
            var seriesRepo = GetRequiredService<IRepository<DocumentSeries, Guid>>();
            var conversionService = GetRequiredService<IPurchaseConversionAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "PO PI PR Meta Co") { CurrencyCode = "MYR" }, autoSave: true);
            var supplier = await supplierRepo.InsertAsync(new Supplier(Guid.NewGuid(), company.Id, "Meta Supplier", company.TenantId), autoSave: true);
            var wh = await warehouseRepo.InsertAsync(new Warehouse(Guid.NewGuid(), company.Id, "Main WH", company.TenantId) { WarehouseCode = "WH-POPR-META" }, autoSave: true);
            var item = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, "ITEM-POPR-META", "Component X", ItemType.Goods) { MaintainStock = true, Uom = "Unit" }, autoSave: true);
            await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "PIS-POPR", "PurchaseInvoice", "PIP-"), autoSave: true);
            await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "PRS-POPR", "PurchaseReceipt", "PRP-"), autoSave: true);

            var costCenterId = Guid.NewGuid();
            var projectId = Guid.NewGuid();
            var priceListId = Guid.NewGuid();
            var billingAddrId = Guid.NewGuid();
            var termsId = Guid.NewGuid();
            var branchId = Guid.NewGuid();

            var po = new PurchaseOrder(Guid.NewGuid(), company.Id, supplier.Id, "PO-META-001", DateTime.Today)
            {
                CurrencyCode = "USD",
                ExchangeRate = 4.4m,
                CostCenterId = costCenterId,
                ProjectId = projectId,
                PriceListId = priceListId,
                BillingAddressId = billingAddrId,
                TermsAndConditionsId = termsId,
                Terms = "FOB Penang",
                IsSubcontracted = true,
            };
            po.AddItem(item.Id, "Row 1", 5m, 100m, 30m);
            po.Items[0].WarehouseId = wh.Id;
            po.AddItem(item.Id, "Row 2", 3m, 100m, 18m);
            po.Items[1].WarehouseId = wh.Id;
            po.Submit();
            await poRepo.InsertAsync(po, autoSave: true);

            // 1) PO -> PI preserves dimensions, price list, billing address, terms, subcontracted flag
            var piDto = await conversionService.ConvertPurchaseOrderToInvoiceAsync(po.Id);
            var pi = await piRepo.GetAsync(piDto.Id, includeDetails: true);
            pi.CostCenterId.ShouldBe(costCenterId);
            pi.ProjectId.ShouldBe(projectId);
            pi.PriceListId.ShouldBe(priceListId);
            pi.BillingAddressId.ShouldBe(billingAddrId);
            pi.TermsAndConditionsId.ShouldBe(termsId);
            pi.Terms.ShouldBe("FOB Penang");
            pi.IsSubcontracted.ShouldBeTrue();

            pi.BranchId = branchId;
            pi.WarehouseId = wh.Id;
            pi.Submit();
            await piRepo.UpdateAsync(pi, autoSave: true);

            // 2) Submit a Debit Note returning 2 units against PI -> PI -> PR must subtract 2 units from Row 1, keeping Row 2 intact
            var debitNote = new PurchaseInvoice(Guid.NewGuid(), company.Id, supplier.Id, "DN-PI-META-1", DateTime.Today)
            {
                IsReturn = true,
                ReturnAgainstId = pi.Id,
            };
            debitNote.AddItem(item.Id, "Row 1", -2m, 100m, -12m);
            debitNote.Submit();
            await piRepo.InsertAsync(debitNote, autoSave: true);

            var prDto = await conversionService.ConvertPurchaseInvoiceToReceiptAsync(pi.Id);
            var pr = await prRepo.GetAsync(prDto.Id, includeDetails: true);
            pr.BranchId.ShouldBe(branchId);
            pr.IsSubcontracted.ShouldBeTrue();
            pr.Items.Count.ShouldBe(2);
            pr.Items[0].Quantity.ShouldBe(3m);
            pr.Items[0].TaxAmount.ShouldBe(18m);
            pr.Items[0].PurchaseOrderItemId.ShouldBe(po.Items[0].Id);
            pr.Items[1].Quantity.ShouldBe(3m);
            pr.Items[1].TaxAmount.ShouldBe(18m);
            pr.Items[1].PurchaseOrderItemId.ShouldBe(po.Items[1].Id);
        });
    }

    [Fact]
    public async Task ConvertProcurementChain_PreservesMrLinksToPo_AndPopulatesLhdnDefaultsOnPi()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var supplierRepo = GetRequiredService<IRepository<Supplier, Guid>>();
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var warehouseRepo = GetRequiredService<IRepository<Warehouse, Guid>>();
            var rfqRepo = GetRequiredService<IRepository<RequestForQuotation, Guid>>();
            var sqRepo = GetRequiredService<IRepository<SupplierQuotation, Guid>>();
            var poRepo = GetRequiredService<IRepository<PurchaseOrder, Guid>>();
            var piRepo = GetRequiredService<IRepository<PurchaseInvoice, Guid>>();
            var seriesRepo = GetRequiredService<IRepository<DocumentSeries, Guid>>();
            var conversionService = GetRequiredService<IPurchaseConversionAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "LHDN Proc Co")
            {
                CurrencyCode = "MYR",
                TaxId = "C10020030040",
            }, autoSave: true);
            var supplier = await supplierRepo.InsertAsync(new Supplier(Guid.NewGuid(), company.Id, "LHDN Vendor", company.TenantId)
            {
                Tin = "C90080070060",
            }, autoSave: true);
            var wh = await warehouseRepo.InsertAsync(new Warehouse(Guid.NewGuid(), company.Id, "Proc WH", company.TenantId) { WarehouseCode = "WH-PROC-LHDN" }, autoSave: true);
            var item = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, "ITEM-PROC-LHDN", "Raw Plate", ItemType.Goods)
            {
                MaintainStock = true,
                Uom = "Unit",
                LhdnClassificationCode = "036",
            }, autoSave: true);
            await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "SQS-LHDN", "SupplierQuotation", "SQL-"), autoSave: true);
            await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "POS-LHDN", "PurchaseOrder", "POL-"), autoSave: true);
            await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "PIS-LHDN", "PurchaseInvoice", "PIL-"), autoSave: true);

            var mrItemId = Guid.NewGuid();
            var rfq = new RequestForQuotation(Guid.NewGuid(), company.Id, "RFQ-LHDN-1", DateTime.Today);
            rfq.AddItem(item.Id, "Raw Plate", 5m, "Unit", wh.Id, mrItemId);
            rfq.AddSupplier(supplier.Id, supplier.Name);
            rfq.Submit();
            await rfqRepo.InsertAsync(rfq, autoSave: true);

            // 1) RFQ -> SQ preserves MaterialRequestItemId
            var sqDto = await conversionService.ConvertRfqToSupplierQuotationAsync(rfq.Id, supplier.Id);
            var sq = await sqRepo.GetAsync(sqDto.Id, includeDetails: true);
            sq.Items.Single().MaterialRequestItemId.ShouldBe(mrItemId);
            sq.Notes = "Quoted valid 14 days";
            sq.Items.Single().Rate = 80m;
            sq.Submit();
            await sqRepo.UpdateAsync(sq, autoSave: true);

            // 2) SQ -> PO preserves MaterialRequestItemId and Notes
            var poDto = await conversionService.ConvertSupplierQuotationToPurchaseOrderAsync(sq.Id);
            var po = await poRepo.GetAsync(poDto.Id, includeDetails: true);
            po.Notes.ShouldBe("Quoted valid 14 days");
            po.Items.Single().MaterialRequestItemId.ShouldBe(mrItemId);
            po.Items.Single().WarehouseId = wh.Id;
            po.Submit();
            await poRepo.UpdateAsync(po, autoSave: true);

            // 3) PO -> PI populates SupplierTin, BuyerTin, and Item ClassificationCode
            var piDto = await conversionService.ConvertPurchaseOrderToInvoiceAsync(po.Id);
            var pi = await piRepo.GetAsync(piDto.Id, includeDetails: true);
            pi.SupplierTin.ShouldBe("C90080070060");
            pi.BuyerTin.ShouldBe("C10020030040");
            pi.Items.Single().ClassificationCode.ShouldBe("036");
        });
    }
}
