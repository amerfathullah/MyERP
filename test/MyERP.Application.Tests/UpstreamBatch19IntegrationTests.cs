using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core.Entities;
using MyERP.EInvoice;
using MyERP.EInvoice.Services;
using MyERP.Inventory;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.DomainServices;
using MyERP.Sales;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP;

/// <summary>
/// End-to-end Application + EF Core SQLite integration tests for Batch 19 upstream parity:
/// 1) E-Invoice B2C Consolidation Buyer TIN &amp; Document Metadata (LHDN Guideline Section 3.7 / myinvois consolidate_invoice.py).
/// 2) StockLedgerEntry DependantSleVoucherDetailNo persistence &amp; return detection (PR #64797 / commits fee9cb4b0e &amp; 51e5ba7ec9).
/// </summary>
public abstract class UpstreamBatch19IntegrationTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    [Fact]
    public async Task StockValuationService_CreateLedgerEntryAsync_PersistsDependantSleVoucherDetailNo_PR64797()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var warehouseRepo = GetRequiredService<IRepository<Warehouse, Guid>>();
            var sleRepo = GetRequiredService<IRepository<StockLedgerEntry, Guid>>();
            var valuationService = GetRequiredService<StockValuationService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "Batch 19 SLE Co"), autoSave: true);
            var item = await itemRepo.InsertAsync(
                new Item(Guid.NewGuid(), company.Id, "RM-B19", "Raw Material Item", ItemType.Goods) { MaintainStock = true }, autoSave: true);
            var warehouse = await warehouseRepo.InsertAsync(
                new Warehouse(Guid.NewGuid(), company.Id, "Main Warehouse") { WarehouseCode = "WH-B19" }, autoSave: true);

            var voucherDetailNo = Guid.NewGuid();
            var dependantDetailNo = Guid.NewGuid();
            var voucherId = Guid.NewGuid();

            var sle = await valuationService.CreateLedgerEntryAsync(
                company.Id,
                item.Id,
                warehouse.Id,
                DateTime.UtcNow,
                quantityChange: 10m,
                incomingRate: 50m,
                voucherType: "SubcontractingReceipt",
                voucherId: voucherId,
                voucherDetailNo: voucherDetailNo,
                dependantSleVoucherDetailNo: dependantDetailNo);

            sle.ShouldNotBeNull();
            sle.VoucherDetailNo.ShouldBe(voucherDetailNo);
            sle.DependantSleVoucherDetailNo.ShouldBe(dependantDetailNo);

            var uowManager = GetRequiredService<Volo.Abp.Uow.IUnitOfWorkManager>();
            await uowManager.Current!.SaveChangesAsync();

            // Verify read-back from repository
            var saved = await sleRepo.GetAsync(sle.Id);
            saved.VoucherDetailNo.ShouldBe(voucherDetailNo);
            saved.DependantSleVoucherDetailNo.ShouldBe(dependantDetailNo);

            // Verify SubcontractingManager detection helper
            SubcontractingManager.IsReturnedSuppliedItem(saved).ShouldBeTrue();
        });
    }

    [Fact]
    public async Task EInvoiceConsolidationService_Integration_ConsolidatesInvoicesWithGenericBuyerTinAndMetadata()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var customerRepo = GetRequiredService<IRepository<Customer, Guid>>();
            var invoiceRepo = GetRequiredService<IRepository<SalesInvoice, Guid>>();
            var consolidationService = GetRequiredService<EInvoiceConsolidationService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "Batch 19 Consol Co"), autoSave: true);
            await GetRequiredService<IRepository<MyERP.Core.Entities.DocumentSeries, Guid>>().InsertAsync(
                new MyERP.Core.Entities.DocumentSeries(Guid.NewGuid(), company.Id, "SI Series", "SalesInvoice", "SINV-"), autoSave: true);
            var customer = await customerRepo.InsertAsync(
                new Customer(Guid.NewGuid(), company.Id, "B2C Consumer") { CustomerCode = "CUST-B19-01" }, autoSave: true);

            var inv1 = new SalesInvoice(Guid.NewGuid(), company.Id, customer.Id, "SINV-B19-001", DateTime.UtcNow);
            inv1.AddItem(Guid.NewGuid(), "Item A", 2, 100m, 0m);
            await invoiceRepo.InsertAsync(inv1, autoSave: true);

            var inv2 = new SalesInvoice(Guid.NewGuid(), company.Id, customer.Id, "SINV-B19-002", DateTime.UtcNow);
            inv2.AddItem(Guid.NewGuid(), "Item B", 1, 300m, 0m);
            await invoiceRepo.InsertAsync(inv2, autoSave: true);

            var createdIds = await consolidationService.ConsolidateInvoicesAsync(
                new List<Guid> { inv1.Id, inv2.Id }, company.Id);

            createdIds.ShouldNotBeEmpty();
            var consolId = createdIds[0];

            var uowManager = GetRequiredService<Volo.Abp.Uow.IUnitOfWorkManager>();
            await uowManager.Current!.SaveChangesAsync();

            var consolidatedInvoice = await invoiceRepo.GetAsync(consolId);
            consolidatedInvoice.ShouldNotBeNull();
            consolidatedInvoice.BuyerTin.ShouldBe(EInvoiceConsts.GenericBuyerTin);
            consolidatedInvoice.IsConsolidated.ShouldBeTrue();
            consolidatedInvoice.Status.ShouldBe(Core.DocumentStatus.Submitted);
            consolidatedInvoice.OutstandingAmount.ShouldBe(0m);
            consolidatedInvoice.EInvoiceDocType.ShouldBe(EInvoiceDocumentType.Invoice);
            consolidatedInvoice.EInvoiceStatus.ShouldBe(EInvoiceStatus.NotSubmitted);

            // Re-read original invoices
            var updatedInv1 = await invoiceRepo.GetAsync(inv1.Id);
            var updatedInv2 = await invoiceRepo.GetAsync(inv2.Id);
            updatedInv1.ConsolidatedSalesInvoiceId.ShouldBe(consolId);
            updatedInv2.ConsolidatedSalesInvoiceId.ShouldBe(consolId);
        });
    }

    [Fact]
    public async Task EInvoiceConsolidation_GetConsolidationsLoadsItemCounts_AndVatReportExcludesWrapperInvoice()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var customerRepo = GetRequiredService<IRepository<Customer, Guid>>();
            var supplierRepo = GetRequiredService<IRepository<Purchasing.Entities.Supplier, Guid>>();
            var invoiceRepo = GetRequiredService<IRepository<SalesInvoice, Guid>>();
            var purchaseRepo = GetRequiredService<IRepository<Purchasing.Entities.PurchaseInvoice, Guid>>();
            var subRepo = GetRequiredService<IRepository<EInvoice.Entities.EInvoiceSubmission, Guid>>();
            var consRepo = GetRequiredService<IRepository<EInvoice.Entities.EInvoiceConsolidation, Guid>>();
            var logRepo = GetRequiredService<IRepository<EInvoice.Entities.LhdnSuccessLog, Guid>>();
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var consolidationService = GetRequiredService<EInvoiceConsolidationService>();

            var mockLhdn = NSubstitute.Substitute.For<ILhdnApiClient>();
            NSubstitute.SubstituteExtensions.Returns(
                mockLhdn.SubmitDocumentAsync(
                    NSubstitute.Arg.Any<string>(),
                    NSubstitute.Arg.Any<string>(),
                    NSubstitute.Arg.Any<LhdnEnvironment>()),
                Task.FromResult(new LhdnSubmissionResponse
                {
                    IsSuccess = true,
                    SubmissionUid = "SUB-B19-CONSOL",
                    DocumentUuid = "UUID-B19-CONSOL",
                    RawJson = "{\"acceptedDocuments\":[{\"uuid\":\"UUID-B19-CONSOL\"}]}",
                }));
            NSubstitute.SubstituteExtensions.Returns(
                mockLhdn.GetDocumentStatusAsync(
                    NSubstitute.Arg.Any<string>(),
                    "SUB-B19-CONSOL",
                    NSubstitute.Arg.Any<LhdnEnvironment>()),
                Task.FromResult(new LhdnStatusResponse
                {
                    Status = "Valid",
                    DocumentUuid = "UUID-B19-CONSOL",
                    LongId = "LONG-B19-CONSOL",
                }));
            NSubstitute.SubstituteExtensions.Returns(
                mockLhdn.CancelDocumentAsync(
                    NSubstitute.Arg.Any<string>(),
                    NSubstitute.Arg.Any<string>(),
                    NSubstitute.Arg.Any<string>(),
                    NSubstitute.Arg.Any<LhdnEnvironment>()),
                Task.FromResult(new LhdnCancelResponse { IsSuccess = true }));

            var mockSettings = NSubstitute.Substitute.For<Volo.Abp.Settings.ISettingProvider>();
            NSubstitute.SubstituteExtensions.Returns(mockSettings.GetOrNullAsync("EInvoice.Environment"), "Sandbox");
            NSubstitute.SubstituteExtensions.Returns(mockSettings.GetOrNullAsync("EInvoice.AccessToken"), "tok-b19");
            NSubstitute.SubstituteExtensions.Returns(mockSettings.GetOrNullAsync("EInvoice.DocumentVersion"), "1.0");

            var eInvoiceAppService = new EInvoiceAppService(
                new EInvoiceService(mockLhdn, subRepo, logRepo),
                new InvoiceDocumentBuilder(),
                new InvoiceDocumentSigner(),
                new EInvoiceValidationService(companyRepo, customerRepo, supplierRepo, invoiceRepo, purchaseRepo, consRepo),
                consolidationService,
                new TaxpayerValidationService(mockLhdn, mockSettings),
                subRepo, consRepo, logRepo, invoiceRepo, purchaseRepo, customerRepo, supplierRepo, companyRepo, mockSettings, itemRepo)
            {
                LazyServiceProvider = GetRequiredService<Volo.Abp.DependencyInjection.IAbpLazyServiceProvider>(),
            };

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "Batch 19 VAT Co")
            {
                EnableLhdnInvoice = true,
                TaxId = "C12345678900",
                MsicCode = "46900",
                RegistrationNumber = "202001000001",
                Address = "123 Jalan Ampang",
                City = "Kuala Lumpur",
                State = "14",
                PostalCode = "50450",
                Country = "MYS",
            }, autoSave: true);
            await GetRequiredService<IRepository<MyERP.Core.Entities.DocumentSeries, Guid>>().InsertAsync(
                new MyERP.Core.Entities.DocumentSeries(Guid.NewGuid(), company.Id, "SI Series", "SalesInvoice", "SINV-"), autoSave: true);
            var customer = await customerRepo.InsertAsync(
                new Customer(Guid.NewGuid(), company.Id, "Walk-In Consumer") { CustomerCode = "CUST-B19-VAT" }, autoSave: true);

            var issueDate = DateTime.Today;
            var inv1 = new SalesInvoice(Guid.NewGuid(), company.Id, customer.Id, "SINV-B19-VAT-1", issueDate);
            inv1.AddItem(Guid.NewGuid(), "Item A", 1m, 100m, 6m);
            inv1.AddItem(Guid.NewGuid(), "Item B", 1m, 50m, 3m);
            inv1.Submit();
            inv1.Post();
            await invoiceRepo.InsertAsync(inv1, autoSave: true);

            var inv2 = new SalesInvoice(Guid.NewGuid(), company.Id, customer.Id, "SINV-B19-VAT-2", issueDate);
            inv2.AddItem(Guid.NewGuid(), "Item C", 1m, 200m, 12m);
            inv2.Submit();
            inv2.Post();
            await invoiceRepo.InsertAsync(inv2, autoSave: true);

            var createdIds = await consolidationService.ConsolidateInvoicesAsync(
                new List<Guid> { inv1.Id, inv2.Id }, company.Id);
            createdIds.Count.ShouldBe(1);

            var uowManager = GetRequiredService<Volo.Abp.Uow.IUnitOfWorkManager>();
            await uowManager.Current!.SaveChangesAsync();

            var history = await eInvoiceAppService.GetConsolidationsAsync(new GetConsolidationsInputDto
            {
                CompanyId = company.Id,
                SkipCount = 0,
                MaxResultCount = 10,
            });
            var entry = history.Items.ShouldHaveSingleItem();
            entry.ConsolidatedInvoiceId.ShouldBe(createdIds[0]);
            entry.OriginalInvoices.Count.ShouldBe(2);
            entry.OriginalInvoices.Single(x => x.InvoiceId == inv1.Id).ItemCount.ShouldBe(2);
            entry.OriginalInvoices.Single(x => x.InvoiceId == inv2.Id).ItemCount.ShouldBe(1);

            // Consolidated invoice is immediately submittable to LHDN and populates audit log metadata
            var subDto = await eInvoiceAppService.SubmitConsolidatedAsync(new SubmitEInvoiceDto
            {
                CompanyId = company.Id,
                SourceDocumentType = "SalesInvoice",
                SourceDocumentId = createdIds[0],
            });
            subDto.Status.ShouldBe("Valid");
            subDto.DocumentUuid.ShouldBe("UUID-B19-CONSOL");

            await uowManager.Current!.SaveChangesAsync();
            var logs = await eInvoiceAppService.GetSuccessLogsAsync(new GetLhdnSuccessLogsInputDto
            {
                CompanyId = company.Id,
                SkipCount = 0,
                MaxResultCount = 10,
            });
            var logEntry = logs.Items.ShouldHaveSingleItem();
            logEntry.SourceDocumentNumber.ShouldBe(entry.ConsolidatedInvoiceNumber);
            logEntry.DocumentTypeCode.ShouldBe("01");
            logEntry.GrandTotal.ShouldBe(371m);
            logEntry.CurrencyCode.ShouldBe("MYR");
            logEntry.ValidatedAt.ShouldNotBeNull();

            // LhdnValidationDate must propagate onto consolidated invoice AND its child B2C invoices
            var refreshedConsolidated = await invoiceRepo.GetAsync(createdIds[0]);
            var refreshedChild1 = await invoiceRepo.GetAsync(inv1.Id);
            refreshedConsolidated.LhdnValidationDate.ShouldNotBeNull();
            refreshedChild1.LhdnValidationDate.ShouldNotBeNull();

            // VAT report must count original posted B2C invoices once (350 base, 21 tax) and NOT double-count consolidated wrapper
            var vat = await eInvoiceAppService.GetVatReportAsync(new LhdnVatReportRequestDto
            {
                CompanyId = company.Id,
                FromDate = issueDate.AddDays(-1),
                ToDate = issueDate.AddDays(1),
            });
            vat.TotalSalesAmount.ShouldBe(350m);
            vat.TotalSalesVat.ShouldBe(21m);

            // Cancelling the consolidated LHDN submission must release child B2C invoices for re-consolidation
            var cancelledSub = await eInvoiceAppService.CancelAsync(new CancelEInvoiceDto
            {
                SubmissionId = subDto.Id,
                Reason = "Wrong consolidation grouping",
            });
            cancelledSub.Status.ShouldBe("Cancelled");
            await uowManager.Current!.SaveChangesAsync();

            var cancelledParent = await invoiceRepo.GetAsync(createdIds[0]);
            cancelledParent.EInvoiceStatus.ShouldBe(Sales.EInvoiceStatus.Cancelled);

            var releasedChild1 = await invoiceRepo.GetAsync(inv1.Id);
            var releasedChild2 = await invoiceRepo.GetAsync(inv2.Id);
            releasedChild1.ConsolidatedSalesInvoiceId.ShouldBeNull();
            releasedChild1.EInvoiceStatus.ShouldBe(Sales.EInvoiceStatus.Cancelled);
            releasedChild1.LhdnUuid.ShouldBeNull();
            releasedChild1.LhdnValidationDate.ShouldBeNull();
            releasedChild2.ConsolidatedSalesInvoiceId.ShouldBeNull();
            releasedChild2.EInvoiceStatus.ShouldBe(Sales.EInvoiceStatus.Cancelled);

            // Released child invoices immediately reappear as eligible consolidation candidates
            var candidatesAfterCancel = await eInvoiceAppService.GetConsolidationCandidatesAsync(new GetConsolidationCandidatesInputDto
            {
                CompanyId = company.Id,
            });
            candidatesAfterCancel.Select(c => c.InvoiceId).ShouldContain(inv1.Id);
            candidatesAfterCancel.Select(c => c.InvoiceId).ShouldContain(inv2.Id);

            // Re-consolidating the released child invoices succeeds while preserving historical cancelled record
            var reConsolidatedIds = await consolidationService.ConsolidateInvoicesAsync(
                new List<Guid> { inv1.Id, inv2.Id }, company.Id);
            reConsolidatedIds.Count.ShouldBe(1);
            reConsolidatedIds[0].ShouldNotBe(createdIds[0]);
        });
    }

    [Fact]
    public async Task SubmitAsync_SelfBilledPurchaseInvoice_EmitsMsic00000TermsPrepaidAndIcvReference()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var customerRepo = GetRequiredService<IRepository<Customer, Guid>>();
            var supplierRepo = GetRequiredService<IRepository<Purchasing.Entities.Supplier, Guid>>();
            var invoiceRepo = GetRequiredService<IRepository<SalesInvoice, Guid>>();
            var purchaseRepo = GetRequiredService<IRepository<Purchasing.Entities.PurchaseInvoice, Guid>>();
            var subRepo = GetRequiredService<IRepository<EInvoice.Entities.EInvoiceSubmission, Guid>>();
            var consRepo = GetRequiredService<IRepository<EInvoice.Entities.EInvoiceConsolidation, Guid>>();
            var logRepo = GetRequiredService<IRepository<EInvoice.Entities.LhdnSuccessLog, Guid>>();
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var consolidationService = GetRequiredService<EInvoiceConsolidationService>();

            string? capturedXml = null;
            var mockLhdn = NSubstitute.Substitute.For<ILhdnApiClient>();
            NSubstitute.SubstituteExtensions.Returns(
                mockLhdn.SubmitDocumentAsync(
                    NSubstitute.Arg.Any<string>(),
                    NSubstitute.Arg.Do<string>(xml => capturedXml = xml),
                    NSubstitute.Arg.Any<LhdnEnvironment>()),
                Task.FromResult(new LhdnSubmissionResponse
                {
                    IsSuccess = true,
                    SubmissionUid = "SUB-SB-11",
                    DocumentUuid = "UUID-SB-11",
                    LongId = "LONG-SB-11",
                    RawJson = "{\"acceptedDocuments\":[{\"uuid\":\"UUID-SB-11\"}]}",
                }));

            var mockSettings = NSubstitute.Substitute.For<Volo.Abp.Settings.ISettingProvider>();
            NSubstitute.SubstituteExtensions.Returns(mockSettings.GetOrNullAsync("EInvoice.Environment"), "Sandbox");
            NSubstitute.SubstituteExtensions.Returns(mockSettings.GetOrNullAsync("EInvoice.AccessToken"), "tok-sb");
            NSubstitute.SubstituteExtensions.Returns(mockSettings.GetOrNullAsync("EInvoice.DocumentVersion"), "1.0");

            var eInvoiceAppService = new EInvoiceAppService(
                new EInvoiceService(mockLhdn, subRepo, logRepo),
                new InvoiceDocumentBuilder(),
                new InvoiceDocumentSigner(),
                new EInvoiceValidationService(companyRepo, customerRepo, supplierRepo, invoiceRepo, purchaseRepo, consRepo),
                consolidationService,
                new TaxpayerValidationService(mockLhdn, mockSettings),
                subRepo, consRepo, logRepo, invoiceRepo, purchaseRepo, customerRepo, supplierRepo, companyRepo, mockSettings, itemRepo)
            {
                LazyServiceProvider = GetRequiredService<Volo.Abp.DependencyInjection.IAbpLazyServiceProvider>(),
            };

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "SelfBilled Co")
            {
                EnableLhdnInvoice = true,
                TaxId = "C12345678900",
                MsicCode = "46900",
                RegistrationNumber = "202001000001",
                Address = "10 Jalan Sultan",
                City = "Kuala Lumpur",
                State = "14",
                PostalCode = "50000",
                Country = "MYS",
            }, autoSave: true);

            var supplier = await supplierRepo.InsertAsync(new Purchasing.Entities.Supplier(Guid.NewGuid(), company.Id, "Foreign Vendor")
            {
                Tin = "EI00000000030",
                Country = "SGP",
                Address = "1 Raffles Place",
                City = "Singapore",
                PostalCode = "048616",
            }, autoSave: true);

            var pi = new Purchasing.Entities.PurchaseInvoice(Guid.NewGuid(), company.Id, supplier.Id, "PINV-2026-00042", new DateTime(2026, 4, 15))
            {
                DueDate = new DateTime(2026, 5, 15),
                CurrencyCode = "MYR",
                ExchangeRate = 1m,
                IsSubmitToLhdn = true,
                EInvoiceDocType = EInvoiceDocumentType.SelfBilledInvoice,
                Terms = "Payment within 30 days",
                AmountPaid = 100m,
            };
            pi.AddItem(Guid.NewGuid(), "Import Consulting", 1m, 500m, 0m);
            pi.Submit();
            pi.Post();
            await purchaseRepo.InsertAsync(pi, autoSave: true);

            var dto = await eInvoiceAppService.SubmitAsync(new SubmitEInvoiceDto
            {
                CompanyId = company.Id,
                SourceDocumentType = "PurchaseInvoice",
                SourceDocumentId = pi.Id,
            });

            dto.DocumentUuid.ShouldBe("UUID-SB-11");
            capturedXml.ShouldNotBeNullOrWhiteSpace();
            capturedXml!.ShouldContain("<cbc:IndustryClassificationCode name=\"NOT APPLICABLE\">00000</cbc:IndustryClassificationCode>");
            capturedXml.ShouldContain("<cac:BillingReference><cac:InvoiceDocumentReference><cbc:ID>00042</cbc:ID></cac:InvoiceDocumentReference></cac:BillingReference>");
            capturedXml.ShouldContain("<cac:PaymentTerms><cbc:Note>Payment within 30 days</cbc:Note></cac:PaymentTerms>");
            capturedXml.ShouldContain("<cac:PrepaidPayment><cbc:PaidAmount currencyID=\"MYR\">100.00</cbc:PaidAmount>");
            capturedXml.ShouldContain("<cac:PaymentMeans><cbc:PaymentMeansCode>03</cbc:PaymentMeansCode></cac:PaymentMeans>");
            capturedXml.ShouldContain("<cac:Delivery>");
            capturedXml.ShouldContain("<cbc:RegistrationName>SelfBilled Co</cbc:RegistrationName>");
        });
    }
}
