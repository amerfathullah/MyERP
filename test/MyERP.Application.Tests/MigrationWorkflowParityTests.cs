using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Maintenance;
using MyERP.Purchasing;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using MyERP.Settings;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Volo.Abp.ObjectMapping;
using Volo.Abp.Settings;
using Xunit;

namespace MyERP;

/// <summary>
/// End-to-end Application + EF Core SQLite integration tests verifying ERPNext and MyInvois
/// migration parity fixes:
/// 1) EInvoice.* ABP settings registered with encryption for sensitive secrets/tokens.
/// 2) Company EnableLhdnInvoice &amp; AllowCreditNoteWithoutOriginalInvoice exposed via CompanyAppService.
/// 3) PurchaseInvoiceDto exposes LhdnSubmissionId/LhdnSubmittedAt; SalesInvoiceDto exposes QrCodeUrl/LhdnValidationDate.
/// 4) MaintenanceScheduleAppService.CreateFromSalesOrderAsync succeeds for submitted SalesOrder (ToDeliverAndBill).
/// 5) SalesInvoiceAppService.CreateFromDeliveryNotesAsync scales tax, preserves SO/DN links, FX, branch, and blocks return/mixed-currency DNs.
/// 6) PurchaseConversionAppService MR -> PO conversion carries WarehouseId and ProjectId to PO &amp; PO items.
/// </summary>
public abstract class MigrationWorkflowParityTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    [Fact]
    public async Task EInvoice_Settings_AreRegistered_WithEncryptionOnSecrets()
    {
        var definitionManager = GetRequiredService<ISettingDefinitionManager>();

        var clientId = await definitionManager.GetOrNullAsync(MyERPSettings.EInvoice.ClientId);
        var clientSecret = await definitionManager.GetOrNullAsync(MyERPSettings.EInvoice.ClientSecret);
        var env = await definitionManager.GetOrNullAsync(MyERPSettings.EInvoice.Environment);
        var accessToken = await definitionManager.GetOrNullAsync(MyERPSettings.EInvoice.AccessToken);
        var tokenExpiry = await definitionManager.GetOrNullAsync(MyERPSettings.EInvoice.TokenExpiresAt);
        var pfx = await definitionManager.GetOrNullAsync(MyERPSettings.EInvoice.CertificatePfxBase64);
        var pfxPwd = await definitionManager.GetOrNullAsync(MyERPSettings.EInvoice.CertificatePassword);
        var docVersion = await definitionManager.GetOrNullAsync(MyERPSettings.EInvoice.DocumentVersion);

        clientId.ShouldNotBeNull();
        clientSecret.ShouldNotBeNull();
        clientSecret.IsEncrypted.ShouldBeTrue();
        env.ShouldNotBeNull();
        env.DefaultValue.ShouldBe("Sandbox");
        accessToken.ShouldNotBeNull();
        accessToken.IsEncrypted.ShouldBeTrue();
        tokenExpiry.ShouldNotBeNull();
        pfx.ShouldNotBeNull();
        pfx.IsEncrypted.ShouldBeTrue();
        pfxPwd.ShouldNotBeNull();
        pfxPwd.IsEncrypted.ShouldBeTrue();
        docVersion.ShouldNotBeNull();
    }

    [Fact]
    public async Task CompanyAppService_ExposesAndPersists_LhdnCompanyFlags()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyService = GetRequiredService<ICompanyAppService>();

            var created = await companyService.CreateAsync(new CreateUpdateCompanyDto
            {
                Name = "LHDN Toggle Co",
                CurrencyCode = "MYR",
                EnableLhdnInvoice = true,
                AllowCreditNoteWithoutOriginalInvoice = true,
            });

            created.EnableLhdnInvoice.ShouldBeTrue();
            created.AllowCreditNoteWithoutOriginalInvoice.ShouldBeTrue();

            var fetched = await companyService.GetAsync(created.Id);
            fetched.EnableLhdnInvoice.ShouldBeTrue();
            fetched.AllowCreditNoteWithoutOriginalInvoice.ShouldBeTrue();

            var updated = await companyService.UpdateAsync(created.Id, new CreateUpdateCompanyDto
            {
                Name = "LHDN Toggle Co",
                CurrencyCode = "MYR",
                EnableLhdnInvoice = false,
                AllowCreditNoteWithoutOriginalInvoice = false,
            });

            updated.EnableLhdnInvoice.ShouldBeFalse();
            updated.AllowCreditNoteWithoutOriginalInvoice.ShouldBeFalse();
        });
    }

    [Fact]
    public void InvoiceMappers_Expose_LhdnSubmissionAndQrFields()
    {
        var mapper = GetRequiredService<IObjectMapper>();
        var subId = Guid.NewGuid();
        var submittedAt = new DateTime(2026, 5, 1, 10, 0, 0, DateTimeKind.Utc);
        var validatedAt = new DateTime(2026, 5, 1, 10, 2, 0, DateTimeKind.Utc);

        var pi = new PurchaseInvoice(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "PINV-MAP-1", DateTime.UtcNow.Date)
        {
            LhdnSubmissionId = subId,
            LhdnSubmittedAt = submittedAt,
            LhdnUuid = "PI-UUID-1",
            LhdnLongId = "PI-LONG-1",
        };
        var piDto = mapper.Map<PurchaseInvoice, PurchaseInvoiceDto>(pi);
        piDto.LhdnSubmissionId.ShouldBe(subId);
        piDto.LhdnSubmittedAt.ShouldBe(submittedAt);

        var si = new SalesInvoice(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "SINV-MAP-1", DateTime.UtcNow.Date)
        {
            LhdnValidationDate = validatedAt,
            QrCodeUrl = "https://myinvois.hasil.gov.my/SI-UUID-1/share/SI-LONG-1",
        };
        var siDto = mapper.Map<SalesInvoice, SalesInvoiceDto>(si);
        siDto.LhdnValidationDate.ShouldBe(validatedAt);
        siDto.QrCodeUrl.ShouldBe("https://myinvois.hasil.gov.my/SI-UUID-1/share/SI-LONG-1");
    }

    [Fact]
    public async Task MaintenanceSchedule_CreateFromSalesOrderAsync_AllowsSubmittedSalesOrder_RejectsDraft()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var customerRepo = GetRequiredService<IRepository<Customer, Guid>>();
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var soRepo = GetRequiredService<IRepository<SalesOrder, Guid>>();
            var scheduleService = GetRequiredService<IMaintenanceScheduleAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "Maint SO Co"), autoSave: true);
            var customer = await customerRepo.InsertAsync(new Customer(Guid.NewGuid(), company.Id, "Maint Customer"), autoSave: true);
            var item = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, "EQ-1", "Chiller Unit", ItemType.Goods), autoSave: true);

            var draftSo = new SalesOrder(Guid.NewGuid(), company.Id, customer.Id, "SO-MAINT-DRAFT", DateTime.UtcNow.Date);
            draftSo.AddItem(item.Id, "Chiller Unit", 1m, 5000m, 0m);
            await soRepo.InsertAsync(draftSo, autoSave: true);

            await Should.ThrowAsync<BusinessException>(() => scheduleService.CreateFromSalesOrderAsync(draftSo.Id));

            var submittedSo = new SalesOrder(Guid.NewGuid(), company.Id, customer.Id, "SO-MAINT-SUB", DateTime.UtcNow.Date);
            submittedSo.AddItem(item.Id, "Chiller Unit", 2m, 5000m, 0m);
            submittedSo.Submit(); // transitions to ToDeliverAndBill (never DocumentStatus.Submitted)
            submittedSo.Status.ShouldBe(DocumentStatus.ToDeliverAndBill);
            await soRepo.InsertAsync(submittedSo, autoSave: true);

            var draftSchedule = await scheduleService.CreateFromSalesOrderAsync(submittedSo.Id);
            draftSchedule.CompanyId.ShouldBe(company.Id);
            draftSchedule.CustomerId.ShouldBe(customer.Id);
            draftSchedule.SalesOrderId.ShouldBe(submittedSo.Id);
            draftSchedule.Items.Count.ShouldBe(1);
            draftSchedule.Items[0].ItemId.ShouldBe(item.Id);
        });
    }

    [Fact]
    public async Task SalesInvoice_CreateFromDeliveryNotesAsync_PreservesScaledTax_SoLinks_Fx_AndBlocksInvalidDns()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var customerRepo = GetRequiredService<IRepository<Customer, Guid>>();
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var warehouseRepo = GetRequiredService<IRepository<Warehouse, Guid>>();
            var dnRepo = GetRequiredService<IRepository<DeliveryNote, Guid>>();
            var siRepo = GetRequiredService<IRepository<SalesInvoice, Guid>>();
            var seriesRepo = GetRequiredService<IRepository<DocumentSeries, Guid>>();
            var siService = GetRequiredService<ISalesInvoiceAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "Cons DN Co") { ShortName = "CDC" }, autoSave: true);
            await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "SI Series", "SalesInvoice", "SINV-"), autoSave: true);
            var customer = await customerRepo.InsertAsync(new Customer(Guid.NewGuid(), company.Id, "Cons DN Cust"), autoSave: true);
            var warehouse = await warehouseRepo.InsertAsync(new Warehouse(Guid.NewGuid(), company.Id, "WH-Cons"), autoSave: true);
            var item = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, "SKU-CDN", "Widget", ItemType.Goods), autoSave: true);

            var soItemId = Guid.NewGuid();
            var branchId = Guid.NewGuid();
            var dn1 = new DeliveryNote(Guid.NewGuid(), company.Id, customer.Id, warehouse.Id, "DN-CON-001", new DateTime(2026, 6, 1))
            {
                CurrencyCode = "USD",
                ExchangeRate = 4.5m,
                BranchId = branchId,
            };
            dn1.AddItem(item.Id, "Widget", 10m, 100m, 60m, "Box", salesOrderItemId: soItemId);
            dn1.Items.First().StockUom = "Nos";
            dn1.Items.First().BilledQty = 4m; // 6 pending out of 10 => scaled tax = 36.00
            dn1.Submit();
            await dnRepo.InsertAsync(dn1, autoSave: true);

            var returnDn = new DeliveryNote(Guid.NewGuid(), company.Id, customer.Id, warehouse.Id, "DN-CON-RET", new DateTime(2026, 6, 2))
            {
                IsReturn = true,
                CurrencyCode = "USD",
                ExchangeRate = 4.5m,
            };
            returnDn.AddItem(item.Id, "Widget", -2m, 100m, -12m, "Box");
            returnDn.Submit();
            await dnRepo.InsertAsync(returnDn, autoSave: true);

            // Return DN must be blocked in consolidated billing
            await Should.ThrowAsync<BusinessException>(() => siService.CreateFromDeliveryNotesAsync(new CreateInvoiceFromDeliveryNotesDto
            {
                CompanyId = company.Id,
                CustomerId = customer.Id,
                DeliveryNoteIds = new List<Guid> { dn1.Id, returnDn.Id },
            }));

            var myrDn = new DeliveryNote(Guid.NewGuid(), company.Id, customer.Id, warehouse.Id, "DN-CON-MYR", new DateTime(2026, 6, 2))
            {
                CurrencyCode = "MYR",
                ExchangeRate = 1m,
            };
            myrDn.AddItem(item.Id, "Widget", 2m, 100m, 12m, "Box");
            myrDn.Submit();
            await dnRepo.InsertAsync(myrDn, autoSave: true);

            // Mixed currencies must be blocked
            await Should.ThrowAsync<BusinessException>(() => siService.CreateFromDeliveryNotesAsync(new CreateInvoiceFromDeliveryNotesDto
            {
                CompanyId = company.Id,
                CustomerId = customer.Id,
                DeliveryNoteIds = new List<Guid> { dn1.Id, myrDn.Id },
            }));

            var consolidated = await siService.CreateFromDeliveryNotesAsync(new CreateInvoiceFromDeliveryNotesDto
            {
                CompanyId = company.Id,
                CustomerId = customer.Id,
                DeliveryNoteIds = new List<Guid> { dn1.Id },
            });

            consolidated.CurrencyCode.ShouldBe("USD");
            consolidated.ExchangeRate.ShouldBe(4.5m);
            consolidated.Items.Count.ShouldBe(1);
            consolidated.Items[0].Quantity.ShouldBe(6m);
            consolidated.Items[0].TaxAmount.ShouldBe(36m);
            consolidated.BaseGrandTotal.ShouldBe((600m + 36m) * 4.5m);

            var persistedSi = await siRepo.GetAsync(consolidated.Id);
            persistedSi.BranchId.ShouldBe(branchId);
            persistedSi.Items.First().SalesOrderItemId.ShouldBe(soItemId);
            persistedSi.Items.First().DeliveryNoteItemId.ShouldBe(dn1.Items.First().Id);
            persistedSi.Items.First().StockUom.ShouldBe("Nos");

            // Calling again while draft exists should deduct draft qty and fail as already converted
            await Should.ThrowAsync<BusinessException>(() => siService.CreateFromDeliveryNotesAsync(new CreateInvoiceFromDeliveryNotesDto
            {
                CompanyId = company.Id,
                CustomerId = customer.Id,
                DeliveryNoteIds = new List<Guid> { dn1.Id },
            }));
        });
    }

    [Fact]
    public async Task PurchaseConversion_MrToPo_PreservesWarehouseAndProject()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var supplierRepo = GetRequiredService<IRepository<Supplier, Guid>>();
            var warehouseRepo = GetRequiredService<IRepository<Warehouse, Guid>>();
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var mrRepo = GetRequiredService<IRepository<MaterialRequest, Guid>>();
            var poRepo = GetRequiredService<IRepository<PurchaseOrder, Guid>>();
            var seriesRepo = GetRequiredService<IRepository<DocumentSeries, Guid>>();
            var conversionService = GetRequiredService<IPurchaseConversionAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "MR-PO Co") { ShortName = "MPC" }, autoSave: true);
            await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "PO Series", "PurchaseOrder", "PO-"), autoSave: true);
            var supplier = await supplierRepo.InsertAsync(new Supplier(Guid.NewGuid(), company.Id, "MR-PO Supplier"), autoSave: true);
            var targetWh = await warehouseRepo.InsertAsync(new Warehouse(Guid.NewGuid(), company.Id, "Target WH"), autoSave: true);
            var lineWh = await warehouseRepo.InsertAsync(new Warehouse(Guid.NewGuid(), company.Id, "Line WH"), autoSave: true);
            var item = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, "MAT-1", "Steel Bar", ItemType.Goods) { StandardBuyingPrice = 25m }, autoSave: true);
            var projectId = Guid.NewGuid();

            var mr = new MaterialRequest(Guid.NewGuid(), company.Id, "MR-PO-001", MaterialRequestType.Purchase, DateTime.UtcNow.Date)
            {
                TargetWarehouseId = targetWh.Id,
                ProjectId = projectId,
            };
            mr.AddItem(item.Id, "Steel Bar", 10m, "Nos", warehouseId: lineWh.Id);
            mr.AddItem(item.Id, "Steel Bar Fallback WH", 5m, "Nos", warehouseId: null);
            mr.Submit();
            await mrRepo.InsertAsync(mr, autoSave: true);

            var poDto = await conversionService.ConvertMaterialRequestToPurchaseOrderAsync(mr.Id, supplier.Id);
            var po = await poRepo.GetAsync(poDto.Id);
            po.ProjectId.ShouldBe(projectId);
            po.Items.Count.ShouldBe(2);
            po.Items[0].WarehouseId.ShouldBe(lineWh.Id);
            po.Items[0].ProjectId.ShouldBe(projectId);
            po.Items[1].WarehouseId.ShouldBe(targetWh.Id);
            po.Items[1].ProjectId.ShouldBe(projectId);

            // Also verify supplier-selection MR -> PO path preserves warehouse & project
            var mr2 = new MaterialRequest(Guid.NewGuid(), company.Id, "MR-PO-002", MaterialRequestType.Purchase, DateTime.UtcNow.Date)
            {
                TargetWarehouseId = targetWh.Id,
                ProjectId = projectId,
            };
            mr2.AddItem(item.Id, "Steel Bar", 8m, "Nos", warehouseId: lineWh.Id);
            mr2.Submit();
            await mrRepo.InsertAsync(mr2, autoSave: true);

            var multiResult = await conversionService.CreatePurchaseOrdersFromMaterialRequestAsync(new CreatePurchaseOrdersFromMrDto
            {
                MaterialRequestId = mr2.Id,
                Items = new List<SupplierSelectionItemDto>
                {
                    new()
                    {
                        MaterialRequestItemId = mr2.Items[0].Id,
                        SupplierId = supplier.Id,
                        Quantity = 8m,
                    }
                }
            });

            multiResult.PurchaseOrders.Count.ShouldBe(1);
            var po2 = await poRepo.GetAsync(multiResult.PurchaseOrders[0].PurchaseOrderId);
            po2.ProjectId.ShouldBe(projectId);
            po2.Items[0].WarehouseId.ShouldBe(lineWh.Id);
            po2.Items[0].ProjectId.ShouldBe(projectId);
        });
    }
}
