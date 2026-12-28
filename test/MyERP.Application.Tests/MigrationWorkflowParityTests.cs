using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using System.Xml.Linq;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.EInvoice;
using MyERP.EInvoice.Services;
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

    [Fact]
    public void InvoiceDocumentSigner_InjectsCacSignature_CanonicalSignedProperties_AndExtNamespace()
    {
        var builder = new InvoiceDocumentBuilder();
        var signer = new InvoiceDocumentSigner();

        var xml = builder.Build(new EInvoiceDocumentData
        {
            InvoiceNumber = "SINV-XADES-001",
            IssueDate = new DateTime(2026, 6, 15, 10, 0, 0, DateTimeKind.Utc),
            DocumentTypeCode = "01",
            DocumentVersion = "1.1",
            CurrencyCode = "MYR",
            Supplier = new EInvoicePartyData
            {
                Name = "Seller Sdn Bhd",
                Tin = "C12345678900",
                IdType = "BRN",
                IdValue = "202001000001",
                MsicCode = "46900",
                CountryCode = "MYS",
                State = "14",
                City = "Kuala Lumpur",
                PostalCode = "50000",
                Address = "10 Jalan Ampang",
            },
            Buyer = new EInvoicePartyData
            {
                Name = "Buyer Sdn Bhd",
                Tin = "C98765432100",
                IdType = "BRN",
                IdValue = "202101000002",
                CountryCode = "MYS",
                State = "14",
                City = "Kuala Lumpur",
                PostalCode = "50000",
                Address = "20 Jalan Tun Razak",
            },
            Lines = new List<EInvoiceLineData>
            {
                new()
                {
                    Description = "Consulting",
                    Quantity = 1m,
                    UnitPrice = 1000m,
                    TaxAmount = 60m,
                    TaxRate = 6m,
                    TaxCategoryCode = "02",
                    ClassificationCode = "022",
                }
            },
            NetTotal = 1000m,
            TaxAmount = 60m,
            GrandTotal = 1060m,
        });

        xml.ShouldContain("xmlns:ext=\"urn:oasis:names:specification:ubl:schema:xsd:CommonExtensionComponents-2\"");

        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=MyERP Test, O=MyERP Sdn Bhd, C=MY", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        var pfx = cert.Export(X509ContentType.Pfx, "pw");

        var signedXml = signer.Sign(xml, pfx, "pw");

        // Must parse cleanly and contain <cac:Signature> before <cac:AccountingSupplierParty> + Target="signature"
        var doc = XDocument.Parse(signedXml);
        signedXml.ShouldContain("<xades:QualifyingProperties Target=\"signature\">");
        signedXml.ShouldContain("<cac:Signature><cbc:ID>urn:oasis:names:specification:ubl:signature:Invoice</cbc:ID>");
        signedXml.IndexOf("<cac:Signature>", StringComparison.Ordinal)
            .ShouldBeLessThan(signedXml.IndexOf("<cac:AccountingSupplierParty", StringComparison.Ordinal));
        signedXml.ShouldContain("<ds:DigestMethod Algorithm=\"http://www.w3.org/2001/04/xmlenc#sha256\" xmlns:ds=\"http://www.w3.org/2000/09/xmldsig#\"></ds:DigestMethod>");
        doc.Root.ShouldNotBeNull();
    }

    [Fact]
    public async Task EInvoiceAppService_ConsolidationCandidatesPerItemRule_AndStatusReportAliases()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var customerRepo = GetRequiredService<IRepository<Customer, Guid>>();
            var supplierRepo = GetRequiredService<IRepository<Supplier, Guid>>();
            var siRepo = GetRequiredService<IRepository<SalesInvoice, Guid>>();
            var piRepo = GetRequiredService<IRepository<PurchaseInvoice, Guid>>();
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var subRepo = GetRequiredService<IRepository<MyERP.EInvoice.Entities.EInvoiceSubmission, Guid>>();
            var consRepo = GetRequiredService<IRepository<MyERP.EInvoice.Entities.EInvoiceConsolidation, Guid>>();
            var logRepo = GetRequiredService<IRepository<MyERP.EInvoice.Entities.LhdnSuccessLog, Guid>>();
            var consService = GetRequiredService<EInvoiceConsolidationService>();
            var mockLhdn = NSubstitute.Substitute.For<ILhdnApiClient>();
            var mockSettings = NSubstitute.Substitute.For<ISettingProvider>();

            var eInvoiceService = new EInvoiceAppService(
                new EInvoiceService(mockLhdn, subRepo, logRepo),
                new InvoiceDocumentBuilder(),
                new InvoiceDocumentSigner(),
                new EInvoiceValidationService(companyRepo, customerRepo, supplierRepo, siRepo, piRepo, consRepo),
                consService,
                new TaxpayerValidationService(mockLhdn, mockSettings),
                subRepo, consRepo, logRepo, siRepo, piRepo, customerRepo, supplierRepo, companyRepo, mockSettings, itemRepo)
            {
                LazyServiceProvider = GetRequiredService<Volo.Abp.DependencyInjection.IAbpLazyServiceProvider>(),
            };

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "EInv Filter Co") { EnableLhdnInvoice = true }, autoSave: true);
            var walkIn = await customerRepo.InsertAsync(new Customer(Guid.NewGuid(), company.Id, "Walk-In B2C"), autoSave: true);

            // Multi-item B2C invoice whose header total is RM 12,000 (> 10,000),
            // but each individual line is RM 6,000 (<= 10,000) => MUST appear as consolidation candidate
            var multiItemB2c = new SalesInvoice(Guid.NewGuid(), company.Id, walkIn.Id, "SINV-B2C-12K", new DateTime(2026, 6, 10));
            multiItemB2c.AddItem(Guid.NewGuid(), "Laptop A", 1m, 6000m, 0m);
            multiItemB2c.AddItem(Guid.NewGuid(), "Laptop B", 1m, 6000m, 0m);
            multiItemB2c.Submit();
            multiItemB2c.Post();
            await siRepo.InsertAsync(multiItemB2c, autoSave: true);

            // Pending & Invalid invoices for status report alias tests ("Submitted" -> Pending, "Failed" -> Invalid|Rejected)
            var pendingInv = new SalesInvoice(Guid.NewGuid(), company.Id, walkIn.Id, "SINV-PEND-1", new DateTime(2026, 6, 10))
            {
                EInvoiceStatus = EInvoiceStatus.Pending,
            };
            pendingInv.AddItem(Guid.NewGuid(), "Item", 1m, 100m, 0m);
            pendingInv.Submit();
            pendingInv.Post();
            await siRepo.InsertAsync(pendingInv, autoSave: true);

            var invalidInv = new SalesInvoice(Guid.NewGuid(), company.Id, walkIn.Id, "SINV-INV-1", new DateTime(2026, 6, 10))
            {
                EInvoiceStatus = EInvoiceStatus.Invalid,
            };
            invalidInv.AddItem(Guid.NewGuid(), "Item", 1m, 200m, 0m);
            invalidInv.Submit();
            invalidInv.Post();
            await siRepo.InsertAsync(invalidInv, autoSave: true);

            var candidates = await eInvoiceService.GetConsolidationCandidatesAsync(new GetConsolidationCandidatesInputDto
            {
                CompanyId = company.Id,
            });
            candidates.Any(c => c.InvoiceId == multiItemB2c.Id).ShouldBeTrue();

            var submittedRows = await eInvoiceService.GetSalesStatusReportAsync(new LhdnStatusReportRequestDto
            {
                CompanyId = company.Id,
                Status = "Submitted",
            });
            submittedRows.Select(r => r.InvoiceId).ShouldBe(new[] { pendingInv.Id });

            var failedRows = await eInvoiceService.GetSalesStatusReportAsync(new LhdnStatusReportRequestDto
            {
                CompanyId = company.Id,
                Status = "Failed",
            });
            failedRows.Select(r => r.InvoiceId).ShouldBe(new[] { invalidInv.Id });
        });
    }

    [Fact]
    public async Task Conversions_Returns_AndAmendments_PreserveDimensions_Warehouses_AndProportionalDiscounts()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var supplierRepo = GetRequiredService<IRepository<Supplier, Guid>>();
            var customerRepo = GetRequiredService<IRepository<Customer, Guid>>();
            var whRepo = GetRequiredService<IRepository<Warehouse, Guid>>();
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var poRepo = GetRequiredService<IRepository<PurchaseOrder, Guid>>();
            var prRepo = GetRequiredService<IRepository<PurchaseReceipt, Guid>>();
            var piRepo = GetRequiredService<IRepository<PurchaseInvoice, Guid>>();
            var siRepo = GetRequiredService<IRepository<SalesInvoice, Guid>>();
            var soRepo = GetRequiredService<IRepository<SalesOrder, Guid>>();
            var seriesRepo = GetRequiredService<IRepository<DocumentSeries, Guid>>();

            var purchaseConv = GetRequiredService<IPurchaseConversionAppService>();
            var salesConv = GetRequiredService<IDocumentConversionAppService>();
            var poService = GetRequiredService<IPurchaseOrderAppService>();
            var soAmendService = GetRequiredService<SalesOrderAmendmentAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "Conv Parity Co") { ShortName = "CPC" }, autoSave: true);
            await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "PI Series", "PurchaseInvoice", "PINV-"), autoSave: true);
            await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "SI Series", "SalesInvoice", "SINV-"), autoSave: true);
            var supplier = await supplierRepo.InsertAsync(new Supplier(Guid.NewGuid(), company.Id, "Conv Supplier"), autoSave: true);
            var customer = await customerRepo.InsertAsync(new Customer(Guid.NewGuid(), company.Id, "Conv Customer"), autoSave: true);
            var wh = await whRepo.InsertAsync(new Warehouse(Guid.NewGuid(), company.Id, "Main WH"), autoSave: true);
            var rejWh = await whRepo.InsertAsync(new Warehouse(Guid.NewGuid(), company.Id, "Rej WH"), autoSave: true);
            var item = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, "CONV-1", "Part A", ItemType.Goods), autoSave: true);

            var branchId = Guid.NewGuid();
            var ccId = Guid.NewGuid();
            var projId = Guid.NewGuid();
            var billAddrId = Guid.NewGuid();
            var shipAddrId = Guid.NewGuid();
            var contactId = Guid.NewGuid();
            var termsId = Guid.NewGuid();

            // 1. PO -> PI carries WarehouseId & DiscountAmount
            var po = new PurchaseOrder(Guid.NewGuid(), company.Id, supplier.Id, "PO-CONV-1", DateTime.UtcNow.Date)
            {
                CostCenterId = ccId,
                ProjectId = projId,
                BillingAddressId = billAddrId,
                TermsAndConditionsId = termsId,
                Terms = "Net 30",
                AdditionalDiscountPercentage = 10m,
                DiscountAmount = 100m,
            };
            po.AddItem(item.Id, "Part A", 10m, 100m, 0m, "Nos", warehouseId: wh.Id);
            po.Submit();
            await poRepo.InsertAsync(po, autoSave: true);

            var piFromPoDto = await purchaseConv.ConvertPurchaseOrderToInvoiceAsync(po.Id);
            var piFromPo = await piRepo.GetAsync(piFromPoDto.Id);
            piFromPo.Items[0].WarehouseId.ShouldBe(wh.Id);
            piFromPo.AdditionalDiscountPercentage.ShouldBe(10m);
            piFromPo.DiscountAmount.ShouldBe(100m);

            // 2. PR -> PI carries BranchId, IsSubcontracted, WarehouseId, and linked PO defaults
            var pr = new PurchaseReceipt(Guid.NewGuid(), company.Id, supplier.Id, wh.Id, "PR-CONV-1", DateTime.UtcNow.Date)
            {
                BranchId = branchId,
                IsSubcontracted = true,
            };
            pr.AddItem(item.Id, "Part A", 5m, 100m, 0m, "Nos", purchaseOrderItemId: po.Items[0].Id, warehouseId: wh.Id);
            pr.Submit();
            await prRepo.InsertAsync(pr, autoSave: true);

            var piFromPrDto = await purchaseConv.ConvertPurchaseReceiptToInvoiceAsync(pr.Id);
            var piFromPr = await piRepo.GetAsync(piFromPrDto.Id);
            piFromPr.BranchId.ShouldBe(branchId);
            piFromPr.IsSubcontracted.ShouldBeTrue();
            piFromPr.Items[0].WarehouseId.ShouldBe(wh.Id);
            piFromPr.CostCenterId.ShouldBe(ccId);
            piFromPr.ProjectId.ShouldBe(projId);
            piFromPr.BillingAddressId.ShouldBe(billAddrId);
            piFromPr.TermsAndConditionsId.ShouldBe(termsId);

            // 3. Partial PI Return scales DiscountAmount & preserves WarehouseId/BranchId/BillingAddressId
            var origPi = new PurchaseInvoice(Guid.NewGuid(), company.Id, supplier.Id, "PINV-ORIG-1", DateTime.UtcNow.Date)
            {
                BranchId = branchId,
                BillingAddressId = billAddrId,
                TermsAndConditionsId = termsId,
                IsSubcontracted = true,
                UpdateStock = true,
                WarehouseId = wh.Id,
                RejectedWarehouseId = rejWh.Id,
                DiscountAmount = 100m,
            };
            origPi.AddItem(item.Id, "Part A", 10m, 100m, 0m, "Nos", warehouseId: wh.Id);
            origPi.Submit();
            origPi.Post();
            await piRepo.InsertAsync(origPi, autoSave: true);

            // Record prior return of 4 units so only 6/10 remain (discount should scale to -60.00)
            var priorPiRet = new PurchaseInvoice(Guid.NewGuid(), company.Id, supplier.Id, "PINV-RET-PRIOR", DateTime.UtcNow.Date)
            {
                IsReturn = true,
                ReturnAgainstId = origPi.Id,
            };
            priorPiRet.AddItem(item.Id, "Part A", -4m, 100m, 0m, "Nos", warehouseId: wh.Id);
            priorPiRet.Submit();
            await piRepo.InsertAsync(priorPiRet, autoSave: true);

            var piRetDto = await purchaseConv.MakePurchaseInvoiceReturnAsync(origPi.Id);
            var piRet = await piRepo.GetAsync(piRetDto.Id);
            piRet.BranchId.ShouldBe(branchId);
            piRet.WarehouseId.ShouldBe(wh.Id);
            piRet.RejectedWarehouseId.ShouldBe(rejWh.Id);
            piRet.BillingAddressId.ShouldBe(billAddrId);
            piRet.DiscountAmount.ShouldBe(-60m);

            // 4. SI Return preserves BranchId, addresses, contacts, commission, SerialNoId, and scales discount
            var serialId = Guid.NewGuid();
            var partnerId = Guid.NewGuid();
            var origSi = new SalesInvoice(Guid.NewGuid(), company.Id, customer.Id, "SINV-ORIG-1", DateTime.UtcNow.Date)
            {
                BranchId = branchId,
                BillingAddressId = billAddrId,
                ShippingAddressId = shipAddrId,
                ContactPersonId = contactId,
                ShippingContactPersonId = contactId,
                TermsAndConditionsId = termsId,
                SalesPartnerId = partnerId,
                CommissionRate = 5m,
                DiscountAmount = 80m,
            };
            origSi.AddItem(item.Id, "Part A", 4m, 100m, 0m, "Nos");
            origSi.Items.First().SerialNoId = serialId;
            origSi.Submit();
            origSi.Post();
            await siRepo.InsertAsync(origSi, autoSave: true);

            var siRetDto = await salesConv.MakeSalesInvoiceReturnAsync(origSi.Id);
            var siRet = await siRepo.GetAsync(siRetDto.Id);
            siRet.BranchId.ShouldBe(branchId);
            siRet.BillingAddressId.ShouldBe(billAddrId);
            siRet.ShippingAddressId.ShouldBe(shipAddrId);
            siRet.ContactPersonId.ShouldBe(contactId);
            siRet.SalesPartnerId.ShouldBe(partnerId);
            siRet.CommissionRate.ShouldBe(5m);
            siRet.DiscountAmount.ShouldBe(-80m);
            siRet.Items.First().SerialNoId.ShouldBe(serialId);

            // 5. PO & SO Amend preserve line ProjectId / SO links / CouponCode / ShippingCharge
            var cancelledPo = new PurchaseOrder(Guid.NewGuid(), company.Id, supplier.Id, "PO-AMEND-1", DateTime.UtcNow.Date);
            cancelledPo.AddItem(item.Id, "Part A", 2m, 50m, 0m, "Nos");
            var linkedSoId = Guid.NewGuid();
            var linkedSoItemId = Guid.NewGuid();
            cancelledPo.Items[0].ProjectId = projId;
            cancelledPo.Items[0].SalesOrderId = linkedSoId;
            cancelledPo.Items[0].SalesOrderItemId = linkedSoItemId;
            cancelledPo.Submit();
            cancelledPo.Cancel();
            await poRepo.InsertAsync(cancelledPo, autoSave: true);

            var amendedPoDto = await poService.AmendAsync(cancelledPo.Id);
            var amendedPo = await poRepo.GetAsync(amendedPoDto.Id);
            amendedPo.Items[0].ProjectId.ShouldBe(projId);
            amendedPo.Items[0].SalesOrderId.ShouldBe(linkedSoId);
            amendedPo.Items[0].SalesOrderItemId.ShouldBe(linkedSoItemId);

            var cancelledSo = new SalesOrder(Guid.NewGuid(), company.Id, customer.Id, "SO-AMEND-1", DateTime.UtcNow.Date)
            {
                CouponCode = "SAVE10",
                ShippingCharge = 25m,
            };
            cancelledSo.AddItem(item.Id, "Part A", 2m, 50m, 0m, "Nos");
            cancelledSo.Items.First().ProjectId = projId;
            cancelledSo.Submit();
            cancelledSo.Cancel();
            await soRepo.InsertAsync(cancelledSo, autoSave: true);

            var amendedSoId = await soAmendService.AmendAsync(cancelledSo.Id);
            var amendedSo = await soRepo.GetAsync(amendedSoId);
            amendedSo.CouponCode.ShouldBe("SAVE10");
            amendedSo.ShippingCharge.ShouldBe(25m);
            amendedSo.Items.First().ProjectId.ShouldBe(projId);
        });
    }

    [Fact]
    public void InvoiceDocumentBuilder_FollowsUbl21XsdOrder_AndDiscountMonetaryTotals()
    {
        var builder = new InvoiceDocumentBuilder();
        var xml = builder.Build(new EInvoiceDocumentData
        {
            InvoiceNumber = "SINV-UBL-001",
            IssueDate = new DateTime(2026, 6, 20, 9, 0, 0, DateTimeKind.Utc),
            DocumentTypeCode = "01",
            DocumentVersion = "1.0",
            CurrencyCode = "MYR",
            Supplier = new EInvoicePartyData
            {
                Name = "Seller Sdn Bhd",
                Tin = "C11111111110",
                IdType = "BRN",
                IdValue = "202001000001",
                SstRegistration = "W10-2001-00000001",
                TourismTaxNumber = "TTX-001",
                MsicCode = "46900",
                MsicDescription = "Wholesale trade",
                CountryCode = "MYS",
                State = "14",
                City = "Kuala Lumpur",
                PostalCode = "50000",
                Address = "10 Jalan Ampang",
                Phone = "+60312345678",
                Email = "billing@seller.my",
            },
            Buyer = new EInvoicePartyData
            {
                Name = "Buyer Sdn Bhd",
                Tin = "C22222222220",
                IdType = "BRN",
                IdValue = "202101000002",
                SstRegistration = "W10-2002-00000002",
                CountryCode = "MYS",
                State = "10",
                City = "Petaling Jaya",
                PostalCode = "46000",
                Address = "5 Jalan SS2",
                Phone = "+60387654321",
                Email = "ap@buyer.my",
            },
            Lines = new List<EInvoiceLineData>
            {
                new()
                {
                    Description = "Software License",
                    Quantity = 2m,
                    UnitPrice = 500m,
                    TaxAmount = 54m,
                    TaxRate = 6m,
                    TaxCategoryCode = "02",
                    ClassificationCode = "022",
                }
            },
            DiscountAmount = 100m,
            NetTotal = 900m,
            TaxAmount = 54m,
            GrandTotal = 954m,
        });

        var doc = XDocument.Parse(xml);
        XNamespace cac = "urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2";
        XNamespace cbc = "urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2";

        var supplierParty = doc.Root!.Element(cac + "AccountingSupplierParty")!.Element(cac + "Party")!;
        var supplierChildNames = supplierParty.Elements().Select(e => e.Name.LocalName).ToList();
        supplierChildNames.ShouldBe(new[]
        {
            "IndustryClassificationCode",
            "PartyIdentification",
            "PartyIdentification",
            "PartyIdentification",
            "PartyIdentification",
            "PostalAddress",
            "PartyLegalEntity",
            "Contact",
        });

        var supplierAddrNames = supplierParty.Element(cac + "PostalAddress")!.Elements().Select(e => e.Name.LocalName).ToList();
        supplierAddrNames.ShouldBe(new[] { "CityName", "PostalZone", "CountrySubentityCode", "AddressLine", "Country" });

        var buyerParty = doc.Root!.Element(cac + "AccountingCustomerParty")!.Element(cac + "Party")!;
        var buyerChildNames = buyerParty.Elements().Select(e => e.Name.LocalName).ToList();
        buyerChildNames.ShouldBe(new[]
        {
            "PartyIdentification",
            "PartyIdentification",
            "PartyIdentification",
            "PostalAddress",
            "PartyLegalEntity",
            "Contact",
        });

        var lmt = doc.Root!.Element(cac + "LegalMonetaryTotal")!;
        lmt.Element(cbc + "LineExtensionAmount")!.Value.ShouldBe("1000.00");
        lmt.Element(cbc + "TaxExclusiveAmount")!.Value.ShouldBe("900.00");
        lmt.Element(cbc + "AllowanceTotalAmount")!.Value.ShouldBe("100.00");
        lmt.Element(cbc + "TaxInclusiveAmount")!.Value.ShouldBe("954.00");
    }

    [Fact]
    public async Task ConsolidatedLhdnWrapper_SkipsDuplicateGlOnPost_AllowsCancel_AndMonthlyTrendIncludesPurchases()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var customerRepo = GetRequiredService<IRepository<Customer, Guid>>();
            var supplierRepo = GetRequiredService<IRepository<Supplier, Guid>>();
            var siRepo = GetRequiredService<IRepository<SalesInvoice, Guid>>();
            var piRepo = GetRequiredService<IRepository<PurchaseInvoice, Guid>>();
            var glRepo = GetRequiredService<IRepository<MyERP.Accounting.Entities.JournalEntry, Guid>>();
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var subRepo = GetRequiredService<IRepository<MyERP.EInvoice.Entities.EInvoiceSubmission, Guid>>();
            var consRepo = GetRequiredService<IRepository<MyERP.EInvoice.Entities.EInvoiceConsolidation, Guid>>();
            var logRepo = GetRequiredService<IRepository<MyERP.EInvoice.Entities.LhdnSuccessLog, Guid>>();
            var consService = GetRequiredService<EInvoiceConsolidationService>();
            var siService = GetRequiredService<ISalesInvoiceAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "Cons Cancel Co") { EnableLhdnInvoice = true }, autoSave: true);
            await GetRequiredService<IRepository<MyERP.Core.Entities.DocumentSeries, Guid>>().InsertAsync(
                new MyERP.Core.Entities.DocumentSeries(Guid.NewGuid(), company.Id, "SI Series", "SalesInvoice", "SINV-"), autoSave: true);
            var customer = await customerRepo.InsertAsync(new Customer(Guid.NewGuid(), company.Id, "Walk-In"), autoSave: true);
            var supplier = await supplierRepo.InsertAsync(new Supplier(Guid.NewGuid(), company.Id, "Vendor"), autoSave: true);

            var childSi1 = new SalesInvoice(Guid.NewGuid(), company.Id, customer.Id, "SINV-CHILD-1", DateTime.UtcNow.Date);
            childSi1.AddItem(Guid.NewGuid(), "Item 1", 1m, 100m, 0m);
            childSi1.Submit();
            childSi1.Post();
            await siRepo.InsertAsync(childSi1, autoSave: true);

            var childSi2 = new SalesInvoice(Guid.NewGuid(), company.Id, customer.Id, "SINV-CHILD-2", DateTime.UtcNow.Date);
            childSi2.AddItem(Guid.NewGuid(), "Item 2", 1m, 150m, 0m);
            childSi2.Submit();
            childSi2.Post();
            await siRepo.InsertAsync(childSi2, autoSave: true);

            var createdIds = await consService.ConsolidateInvoicesAsync(new List<Guid> { childSi1.Id, childSi2.Id }, company.Id);
            await GetRequiredService<Volo.Abp.Uow.IUnitOfWorkManager>().Current!.SaveChangesAsync();
            var wrapperId = createdIds.Single();

            // The wrapper repeats sales its originals already booked: posting it is refused, with no GL left behind
            (await Should.ThrowAsync<BusinessException>(() => siService.PostAsync(wrapperId)))
                .Code.ShouldBe(MyERPDomainErrorCodes.EInvoiceOnlyDocument);
            var wrapperJes = await glRepo.GetListAsync(j => j.ReferenceType == "SalesInvoice" && j.ReferenceId == wrapperId);
            wrapperJes.ShouldBeEmpty();

            // CancelAsync on wrapper must succeed despite synthetic AmountPaid > 0
            var cancelled = await siService.CancelAsync(wrapperId);
            cancelled.Status.ShouldBe(DocumentStatus.Cancelled.ToString());
            cancelled.AmountPaid.ShouldBe(0m);

            // Monthly trend must include Purchase Invoices too
            var pi = new PurchaseInvoice(Guid.NewGuid(), company.Id, supplier.Id, "PINV-TREND-1", DateTime.UtcNow.Date)
            {
                EInvoiceStatus = EInvoiceStatus.Valid,
            };
            pi.AddItem(Guid.NewGuid(), "Import", 1m, 500m, 0m);
            pi.Submit();
            pi.Post();
            await piRepo.InsertAsync(pi, autoSave: true);

            var mockLhdn = NSubstitute.Substitute.For<ILhdnApiClient>();
            var mockSettings = NSubstitute.Substitute.For<ISettingProvider>();
            var eInvoiceService = new EInvoiceAppService(
                new EInvoiceService(mockLhdn, subRepo, logRepo),
                new InvoiceDocumentBuilder(),
                new InvoiceDocumentSigner(),
                new EInvoiceValidationService(companyRepo, customerRepo, supplierRepo, siRepo, piRepo, consRepo),
                consService,
                new TaxpayerValidationService(mockLhdn, mockSettings),
                subRepo, consRepo, logRepo, siRepo, piRepo, customerRepo, supplierRepo, companyRepo, mockSettings, itemRepo)
            {
                LazyServiceProvider = GetRequiredService<Volo.Abp.DependencyInjection.IAbpLazyServiceProvider>(),
            };

            var trend = await eInvoiceService.GetMonthlyTrendAsync(company.Id);
            trend.Last().Valid.ShouldBeGreaterThanOrEqualTo(1);
        });
    }

    [Fact]
    public async Task LcvPostedStockEntry_WorkOrderSubmittedStatuses_AssetCancelGuard_AndTimesheetBilling()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var customerRepo = GetRequiredService<IRepository<Customer, Guid>>();
            var whRepo = GetRequiredService<IRepository<Warehouse, Guid>>();
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var seRepo = GetRequiredService<IRepository<StockEntry, Guid>>();
            var woRepo = GetRequiredService<IRepository<MyERP.Manufacturing.Entities.WorkOrder, Guid>>();
            var assetRepo = GetRequiredService<IRepository<MyERP.Assets.Entities.Asset, Guid>>();
            var amRepo = GetRequiredService<IRepository<MyERP.Assets.Entities.AssetMovement, Guid>>();
            var projectRepo = GetRequiredService<IRepository<MyERP.Projects.Entities.Project, Guid>>();
            var tsRepo = GetRequiredService<IRepository<MyERP.Projects.Entities.Timesheet, Guid>>();
            var siRepo = GetRequiredService<IRepository<SalesInvoice, Guid>>();
            var seriesRepo = GetRequiredService<IRepository<DocumentSeries, Guid>>();

            var lcvService = GetRequiredService<ILandedCostVoucherAppService>();
            var mfgService = GetRequiredService<MyERP.Manufacturing.IManufacturingAppService>();
            var analyticsService = GetRequiredService<MyERP.Manufacturing.IProductionAnalyticsAppService>();
            var amService = GetRequiredService<MyERP.Assets.IAssetMovementAppService>();
            var tsService = GetRequiredService<MyERP.Projects.ITimesheetAppService>();
            var siService = GetRequiredService<ISalesInvoiceAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "Batch4 Co")
            {
                ShortName = "B4C",
                CurrencyCode = "SGD",
            }, autoSave: true);
            await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "SI Series", "SalesInvoice", "SINV-"), autoSave: true);
            var customer = await customerRepo.InsertAsync(new Customer(Guid.NewGuid(), company.Id, "B4 Customer")
            {
                DefaultCurrency = "USD",
            }, autoSave: true);
            var rmWh = await whRepo.InsertAsync(new Warehouse(Guid.NewGuid(), company.Id, "RM WH"), autoSave: true);
            var fgWh = await whRepo.InsertAsync(new Warehouse(Guid.NewGuid(), company.Id, "FG WH"), autoSave: true);
            var rmItem = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, "RM-B4", "Raw Mat", ItemType.Goods), autoSave: true);
            var fgItem = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, "FG-B4", "Finished Good", ItemType.Goods), autoSave: true);

            // 1. LCV accepts Posted Manufacture StockEntry and returns ONLY finished-good rows (not consumed RM)
            var se = new StockEntry(Guid.NewGuid(), company.Id, StockEntryType.Manufacture, DateTime.UtcNow.Date)
            {
                EntryNumber = "STE-B4-1",
            };
            se.AddItem(rmItem.Id, 5m, sourceWarehouseId: rmWh.Id, valuationRate: 10m);
            se.AddItem(fgItem.Id, 1m, targetWarehouseId: fgWh.Id, valuationRate: 50m);
            se.Submit();
            se.Post();
            await seRepo.InsertAsync(se, autoSave: true);

            var lcvItems = await lcvService.GetReceiptItemsAsync(new MyERP.Dtos.GetLandedCostReceiptItemsInput
            {
                CompanyId = company.Id,
                ReceiptType = "StockEntry",
                ReceiptIds = new List<Guid> { se.Id },
            });
            lcvItems.Count.ShouldBe(1);
            lcvItems[0].ItemId.ShouldBe(fgItem.Id);

            // 2. Submitted WorkOrder is included in BatchMaterialReadiness and ProductionAnalytics NotStarted KPI
            var wo = new MyERP.Manufacturing.Entities.WorkOrder(Guid.NewGuid(), company.Id, "WO-B4-1", fgItem.Id, Guid.NewGuid(), 5m);
            wo.Submit();
            wo.Status.ShouldBe(MyERP.Manufacturing.WorkOrderStatus.Submitted);
            await woRepo.InsertAsync(wo, autoSave: true);

            var readiness = await mfgService.GetBatchMaterialReadinessAsync(company.Id);
            readiness.Any(r => r.WorkOrderId == wo.Id).ShouldBeTrue();

            var analytics = await analyticsService.GetAnalyticsAsync(company.Id, DateTime.UtcNow.Date.AddDays(-1), DateTime.UtcNow.Date.AddDays(1));
            analytics.StatusBreakdown.Single(s => s.Status == "NotStarted").Count.ShouldBeGreaterThanOrEqualTo(1);

            // 3. AssetMovement last-movement cancel guard applies to PartiallyDepreciated active assets
            var asset = new MyERP.Assets.Entities.Asset(Guid.NewGuid(), company.Id, "AST-B4-1", "CNC Machine", DateTime.UtcNow.Date, 10000m);
            asset.Submit();
            asset.MarkPartiallyDepreciated();
            asset.Status.ShouldBe(MyERP.Assets.AssetStatus.PartiallyDepreciated);
            await assetRepo.InsertAsync(asset, autoSave: true);

            var am = new MyERP.Assets.Entities.AssetMovement(Guid.NewGuid(), "AM-B4-1", company.Id, MyERP.Assets.AssetMovementPurpose.Transfer, DateTime.UtcNow.Date)
            {
                AssetId = asset.Id,
            };
            am.AddItem(Guid.NewGuid(), asset.Id, asset.AssetName, targetLocation: "Shop Floor");
            am.Submit();
            await amRepo.InsertAsync(am, autoSave: true);

            await Should.ThrowAsync<BusinessException>(() => amService.CancelAsync(am.Id));

            // 4. Timesheet -> SI preserves ProjectId + Customer Currency and reverses Project.TotalBilledAmount on Cancel
            var project = await projectRepo.InsertAsync(new MyERP.Projects.Entities.Project(Guid.NewGuid(), company.Id, "PRJ-B4-1", "ERP Rollout")
            {
                CustomerId = customer.Id,
            }, autoSave: true);

            var ts = new MyERP.Projects.Entities.Timesheet(Guid.NewGuid(), company.Id, Guid.NewGuid(), DateTime.UtcNow.Date, DateTime.UtcNow.Date);
            ts.AddDetail(new MyERP.Projects.Entities.TimesheetDetail(
                Guid.NewGuid(), ts.Id, "Implementation", DateTime.UtcNow.Date.AddHours(9), DateTime.UtcNow.Date.AddHours(13), 4m)
            {
                ProjectId = project.Id,
                IsBillable = true,
                BillingRate = 150m,
            });
            ts.Submit();
            await tsRepo.InsertAsync(ts, autoSave: true);

            await GetRequiredService<IRepository<MyERP.Accounting.Entities.CurrencyExchange, Guid>>().InsertAsync(
                new MyERP.Accounting.Entities.CurrencyExchange(Guid.NewGuid(), "USD", "SGD", 1.35m, DateTime.UtcNow.Date.AddDays(-1)), autoSave: true);
            var billResult = await tsService.CreateInvoiceFromTimesheetsAsync(new MyERP.Projects.CreateTimesheetInvoiceDto
            {
                CompanyId = company.Id,
                CustomerId = customer.Id,
                ProjectId = project.Id,
                ItemId = fgItem.Id,
            });
            var billedSi = await siRepo.GetAsync(billResult.InvoiceId);
            billedSi.ProjectId.ShouldBe(project.Id);
            billedSi.CurrencyCode.ShouldBe("USD");
            billedSi.Items.Single().ItemId.ShouldBe(fgItem.Id);
            // SGD 600 of time on a USD invoice at 1.35
            billedSi.NetTotal.ShouldBe(444.44m, 0.01m);

            // Billed only once the invoice is submitted, in company currency
            await siService.SubmitAsync(billedSi.Id);
            (await projectRepo.GetAsync(project.Id)).TotalBilledAmount.ShouldBe(600m);
            billedSi.Post();
            await siRepo.UpdateAsync(billedSi, autoSave: true);

            await siService.CancelAsync(billedSi.Id);
            var projAfterCancel = await projectRepo.GetAsync(project.Id);
            projAfterCancel.TotalBilledAmount.ShouldBe(0m);
        });
    }

    [Fact]
    public async Task ErrTotalGainLoss_JeCancelClosedPeriod_LoanSplitReversal_AndExpenseClaimPeCancel()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var fyRepo = GetRequiredService<IRepository<MyERP.Accounting.Entities.FiscalYear, Guid>>();
            var periodRepo = GetRequiredService<IRepository<MyERP.Accounting.Entities.AccountingPeriod, Guid>>();
            var jeRepo = GetRequiredService<IRepository<MyERP.Accounting.Entities.JournalEntry, Guid>>();
            var peRepo = GetRequiredService<IRepository<MyERP.Accounting.Entities.PaymentEntry, Guid>>();
            var ecRepo = GetRequiredService<IRepository<MyERP.HumanResources.Entities.ExpenseClaim, Guid>>();

            var errService = GetRequiredService<MyERP.Accounting.IExchangeRateRevaluationAppService>();
            var jeService = GetRequiredService<MyERP.Accounting.IJournalEntryAppService>();
            var peService = GetRequiredService<MyERP.Accounting.IPaymentEntryAppService>();
            var loanManager = GetRequiredService<MyERP.HumanResources.DomainServices.LoanManager>();

            var fxGlAccountId = Guid.NewGuid();
            var usdBankAccountId = Guid.NewGuid();
            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "Batch5 Co")
            {
                ShortName = "B5C",
                CurrencyCode = "MYR",
                ExchangeGainLossAccountId = fxGlAccountId,
            }, autoSave: true);

            var openFy = await fyRepo.InsertAsync(new MyERP.Accounting.Entities.FiscalYear(
                Guid.NewGuid(), company.Id, "FY2026", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31)), autoSave: true);

            // 1. ExchangeRateRevaluationAppService.GetListAsync computes signed TotalGainLoss (not always 0)
            var errJe = new MyERP.Accounting.Entities.JournalEntry(Guid.NewGuid(), company.Id, openFy.Id, new DateTime(2026, 6, 30))
            {
                EntryNumber = "JE-ERR-1",
                ReferenceType = "ExchangeRateRevaluation",
            };
            errJe.AddLine(usdBankAccountId, 250m, isDebit: true, description: "FX Gain");
            errJe.AddLine(fxGlAccountId, 250m, isDebit: false, description: "FX Gain");
            errJe.Post();
            await jeRepo.InsertAsync(errJe, autoSave: true);

            var errList = await errService.GetListAsync(company.Id);
            errList.Items.Count.ShouldBe(1);
            errList.Items[0].TotalGainLoss.ShouldBe(250m);

            // 2. JournalEntryAppService.CancelAsync blocks cancel in closed AccountingPeriod and closed FiscalYear
            var closedPeriod = new MyERP.Accounting.Entities.AccountingPeriod(
                Guid.NewGuid(), company.Id, "Jun 2026", new DateTime(2026, 6, 1), new DateTime(2026, 6, 30));
            closedPeriod.Close();
            await periodRepo.InsertAsync(closedPeriod, autoSave: true);

            var periodEx = await Should.ThrowAsync<BusinessException>(() => jeService.CancelAsync(errJe.Id));
            periodEx.Code.ShouldBe(MyERPDomainErrorCodes.AccountingPeriodClosed);

            var closedFy = new MyERP.Accounting.Entities.FiscalYear(
                Guid.NewGuid(), company.Id, "FY2025", new DateTime(2025, 1, 1), new DateTime(2025, 12, 31))
            {
                IsClosed = true,
            };
            await fyRepo.InsertAsync(closedFy, autoSave: true);

            var fyJe = new MyERP.Accounting.Entities.JournalEntry(Guid.NewGuid(), company.Id, closedFy.Id, new DateTime(2025, 12, 15))
            {
                EntryNumber = "JE-FY25-1",
            };
            fyJe.AddLine(usdBankAccountId, 100m, isDebit: true);
            fyJe.AddLine(fxGlAccountId, 100m, isDebit: false);
            fyJe.Post();
            await jeRepo.InsertAsync(fyJe, autoSave: true);

            var fyEx = await Should.ThrowAsync<BusinessException>(() => jeService.CancelAsync(fyJe.Id));
            fyEx.Code.ShouldBe(MyERPDomainErrorCodes.FiscalYearClosed);

            // 3. LoanManager.SplitReversal recovers exact Diminishing Balance principal/interest on cancel
            var loan = new MyERP.HumanResources.Entities.Loan(
                Guid.NewGuid(), company.Id, Guid.NewGuid(), "LN-B5-1",
                MyERP.HumanResources.LoanType.TermLoan,
                MyERP.HumanResources.InterestCalculationMethod.DiminishingBalance,
                loanAmount: 10000m, annualInterestRate: 12m, tenureMonths: 12);
            loan.Sanction();
            loan.Disburse(DateTime.UtcNow.Date, DateTime.UtcNow.Date.AddMonths(1));

            var (submitPrincipal, submitInterest) = loanManager.SplitRepayment(loan, 1000m);
            submitInterest.ShouldBe(100m);
            submitPrincipal.ShouldBe(900m);

            loan.RecordRepayment(submitPrincipal, submitInterest);
            loan.OutstandingBalance.ShouldBe(9100m);

            var (revPrincipal, revInterest) = loanManager.SplitReversal(loan, 1000m);
            revInterest.ShouldBe(100m);
            revPrincipal.ShouldBe(900m);
            loan.ReverseRepayment(revPrincipal, revInterest);
            loan.OutstandingBalance.ShouldBe(10000m);

            // 4. Cancelling a PaymentEntry referencing ExpenseClaim decrements ExpenseClaim.TotalAmountReimbursed
            var ec = new MyERP.HumanResources.Entities.ExpenseClaim(Guid.NewGuid(), company.Id, Guid.NewGuid(), new DateTime(2026, 7, 1))
            {
                TotalAmountReimbursed = 350m,
            };
            await ecRepo.InsertAsync(ec, autoSave: true);

            var pe = new MyERP.Accounting.Entities.PaymentEntry(
                Guid.NewGuid(), company.Id, MyERP.Accounting.PaymentType.Pay, new DateTime(2026, 7, 2),
                350m, usdBankAccountId, fxGlAccountId)
            {
                PaymentNumber = "PE-EC-B5-1",
                PartyType = "Employee",
                PartyId = ec.EmployeeId,
            };
            pe.References.Add(new MyERP.Accounting.Entities.PaymentEntryReference(
                Guid.NewGuid(), pe.Id, "ExpenseClaim", ec.Id, 350m, 350m, 350m, "EC-B5-1"));
            pe.Submit();
            pe.Post();
            await peRepo.InsertAsync(pe, autoSave: true);

            await peService.CancelAsync(pe.Id);
            var reloadedEc = await ecRepo.GetAsync(ec.Id);
            reloadedEc.TotalAmountReimbursed.ShouldBe(0m);
        });
    }

    [Fact]
    public async Task Batch6_PcvMultiYearAndCostCenter_LoyaltyExpiredRedemption_SlaDeadline_AndScoStatus()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var accountRepo = GetRequiredService<IRepository<MyERP.Accounting.Entities.Account, Guid>>();
            var ccRepo = GetRequiredService<IRepository<MyERP.Accounting.Entities.CostCenter, Guid>>();
            var fyRepo = GetRequiredService<IRepository<MyERP.Accounting.Entities.FiscalYear, Guid>>();
            var jeRepo = GetRequiredService<IRepository<MyERP.Accounting.Entities.JournalEntry, Guid>>();
            var pcvPosting = GetRequiredService<MyERP.Accounting.DomainServices.PeriodClosingPostingService>();
            var loyaltyRepo = GetRequiredService<IRepository<MyERP.Sales.Entities.LoyaltyPointEntry, Guid>>();
            var loyaltyService = GetRequiredService<MyERP.Sales.DomainServices.LoyaltyPointService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "Batch6 Parity Co"), autoSave: true);
            var fy25 = await fyRepo.InsertAsync(new MyERP.Accounting.Entities.FiscalYear(
                Guid.NewGuid(), company.Id, "FY2025-B6", new DateTime(2025, 1, 1), new DateTime(2025, 12, 31)), autoSave: true);
            var fy26 = await fyRepo.InsertAsync(new MyERP.Accounting.Entities.FiscalYear(
                Guid.NewGuid(), company.Id, "FY2026-B6", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31)), autoSave: true);

            var revAcc = await accountRepo.InsertAsync(new MyERP.Accounting.Entities.Account(Guid.NewGuid(), company.Id, "4100-B6", "Sales Rev B6", MyERP.Accounting.AccountType.Revenue), autoSave: true);
            var cashAcc = await accountRepo.InsertAsync(new MyERP.Accounting.Entities.Account(Guid.NewGuid(), company.Id, "1100-B6", "Cash B6", MyERP.Accounting.AccountType.Asset), autoSave: true);
            var reAcc = await accountRepo.InsertAsync(new MyERP.Accounting.Entities.Account(Guid.NewGuid(), company.Id, "3200-B6", "Retained Earnings B6", MyERP.Accounting.AccountType.Equity), autoSave: true);
            var cc = await ccRepo.InsertAsync(new MyERP.Accounting.Entities.CostCenter(Guid.NewGuid(), company.Id, "Operations B6"), autoSave: true);

            // 1. Multi-year PCV only closes [fromDate, upToDate] and preserves CostCenterId on reversing lines
            var y1Je = new MyERP.Accounting.Entities.JournalEntry(Guid.NewGuid(), company.Id, fy25.Id, new DateTime(2025, 6, 15)) { EntryNumber = "JE-B6-Y1" };
            y1Je.AddLine(cashAcc.Id, 1000m, true);
            y1Je.AddLine(revAcc.Id, 1000m, false, costCenterId: cc.Id);
            y1Je.Post();
            await jeRepo.InsertAsync(y1Je, autoSave: true);

            var y2Je = new MyERP.Accounting.Entities.JournalEntry(Guid.NewGuid(), company.Id, fy26.Id, new DateTime(2026, 6, 15)) { EntryNumber = "JE-B6-Y2" };
            y2Je.AddLine(cashAcc.Id, 400m, true);
            y2Je.AddLine(revAcc.Id, 400m, false, costCenterId: cc.Id);
            y2Je.Post();
            await jeRepo.InsertAsync(y2Je, autoSave: true);

            var y2Result = await pcvPosting.CalculateClosingEntriesAsync(company.Id, new DateTime(2026, 12, 31), fromDate: new DateTime(2026, 1, 1));
            y2Result.TotalNetPL.ShouldBe(-400m); // Must NOT include Year 1's 1000m!
            y2Result.Balances.ShouldHaveSingleItem();
            y2Result.Balances[0].CostCenterId.ShouldBe(cc.Id);

            var pcv2 = new MyERP.Accounting.Entities.PeriodClosingVoucher(
                Guid.NewGuid(), company.Id, fy26.Id, new DateTime(2026, 12, 31), new DateTime(2026, 12, 31), reAcc.Id);
            var closingJe = await pcvPosting.CreateClosingJournalEntryAsync(pcv2, y2Result);
            closingJe.Lines.Single(l => l.AccountId == revAcc.Id).CostCenterId.ShouldBe(cc.Id);

            // 2. LoyaltyPointService: expired earn+redemption pairs drop out together, preserving unexpired points
            var custId = Guid.NewGuid();
            var progId = Guid.NewGuid();
            await loyaltyRepo.InsertAsync(new MyERP.Sales.Entities.LoyaltyPointEntry(
                Guid.NewGuid(), company.Id, custId, progId,
                points: 100, postingDate: new DateTime(2025, 1, 10), expiryDate: new DateTime(2025, 12, 31)), autoSave: true);
            await loyaltyRepo.InsertAsync(new MyERP.Sales.Entities.LoyaltyPointEntry(
                Guid.NewGuid(), company.Id, custId, progId,
                points: -100, postingDate: new DateTime(2025, 2, 10), expiryDate: new DateTime(2025, 12, 31)), autoSave: true);
            await loyaltyRepo.InsertAsync(new MyERP.Sales.Entities.LoyaltyPointEntry(
                Guid.NewGuid(), company.Id, custId, progId,
                points: 50, postingDate: new DateTime(2026, 2, 10), expiryDate: new DateTime(2026, 12, 31)), autoSave: true);

            var avail = await loyaltyService.GetAvailablePointsAsync(custId, progId, new DateTime(2026, 6, 1));
            avail.ShouldBe(50);

            // 3. Support Issue SLA: honors working-hours ResponseByDate/ResolutionByDate over weekend wall-clock hours
            var now = DateTime.UtcNow;
            var issue = new MyERP.Support.Entities.Issue(Guid.NewGuid(), company.Id, "Weekend SLA test")
            {
                OpeningDate = now.AddHours(-66), // e.g. opened Friday afternoon
                FirstResponseTime = 4m,
                ResolutionTime = 8m,
                ResponseByDate = now.AddHours(2),
                ResolutionByDate = now.AddHours(4),
                FirstRespondedOn = now.AddMinutes(-10),
            };
            issue.Resolve("Resolved within working-hours SLA");
            issue.IsSlaBreach.ShouldBeFalse();
            issue.AgreementStatus.ShouldBe(MyERP.Support.AgreementStatus.Fulfilled);
        });
    }
}
