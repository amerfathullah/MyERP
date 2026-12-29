using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using System.Xml.Linq;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.EInvoice;
using MyERP.EInvoice.Entities;
using MyERP.EInvoice.Services;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using MyERP.Tax;
using MyERP.Tax.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Settings;
using Xunit;

namespace MyERP.Domain.Tests.EInvoice;

/// <summary>
/// Regression tests for LHDN MyInvois compliance and lifecycle fixes:
/// - Official generic TINs (EI00000000010 Malaysian general public/consolidated, EI00000000020 foreign buyer, EI00000000030 foreign supplier)
/// - Current UTC IssueDate/IssueTime on submission while preserving accounting dates in InvoicePeriod
/// - Item.TaxCategoryId fallback for Service Tax (02) and Tax Exemption (E + TaxExemptionReason)
/// - UBL 2.1 cac:Delivery/cac:DeliveryParty/cac:PostalAddress structure
/// </summary>
public class EInvoiceComplianceAndLifecycleTests
{
    private static readonly XNamespace Cbc = "urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2";
    private static readonly XNamespace Cac = "urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2";

    [Fact]
    public void GenericTins_MatchOfficialLhdnGuidelines_ForBuyerAndSupplier()
    {
        EInvoiceConsts.GenericBuyerTin.ShouldBe("EI00000000010");
        EInvoiceConsts.ConsolidatedBuyerTin.ShouldBe("EI00000000010");
        EInvoiceConsts.ForeignBuyerTin.ShouldBe("EI00000000020");
        EInvoiceConsts.ForeignSupplierTin.ShouldBe("EI00000000030");
        EInvoiceConsts.GovernmentBuyerTin.ShouldBe("EI00000000040");

        var localBuyer = InvoiceDocumentBuilder.ResolveBuyerTinAndStateForCountry(null, "14:Kuala Lumpur", "MYS");
        localBuyer.BuyerTin.ShouldBe("EI00000000010");
        localBuyer.StateCode.ShouldBe("14");

        var foreignBuyer = InvoiceDocumentBuilder.ResolveBuyerTinAndStateForCountry(null, "NY", "USA");
        foreignBuyer.BuyerTin.ShouldBe("EI00000000020");
        foreignBuyer.StateCode.ShouldBe("17");

        var localSupplier = InvoiceDocumentBuilder.ResolveSupplierTinAndStateForCountry(null, "10:Selangor", "Malaysia");
        localSupplier.SupplierTin.ShouldBe("EI00000000010");
        localSupplier.StateCode.ShouldBe("10");

        var foreignSupplier = InvoiceDocumentBuilder.ResolveSupplierTinAndStateForCountry(null, "Singapore", "SGP");
        foreignSupplier.SupplierTin.ShouldBe("EI00000000030");
        foreignSupplier.StateCode.ShouldBe("17");
    }

    [Fact]
    public void BuildDelivery_NonConsolidated_NestsPostalAddressInsideDeliveryParty()
    {
        var builder = new InvoiceDocumentBuilder();
        var data = new EInvoiceDocumentData
        {
            InvoiceNumber = "SI-2026-0001",
            IssueDate = new DateTime(2026, 6, 15, 8, 30, 0, DateTimeKind.Utc),
            DocumentTypeCode = "01",
            CurrencyCode = "MYR",
            Supplier = new EInvoicePartyData { Name = "Seller Sdn Bhd", Tin = "C10000000001", CountryCode = "MYS", State = "14" },
            Buyer = new EInvoicePartyData { Name = "Buyer Sdn Bhd", Tin = "C20000000002", CountryCode = "MYS", State = "10" },
            Delivery = new EInvoiceDeliveryData
            {
                RecipientName = "Buyer Warehouse",
                Tin = "C20000000002",
                IdType = "BRN",
                IdValue = "202001001234",
                Address = "12 Jalan Ampang",
                City = "Kuala Lumpur",
                PostalCode = "50450",
                State = "14",
                CountryCode = "MY",
            },
            NetTotal = 100m,
            TaxAmount = 0m,
            GrandTotal = 100m,
            Lines = new List<EInvoiceLineData> { new() { Description = "Item", Quantity = 1m, UnitPrice = 100m } },
        };

        var xml = XDocument.Parse(builder.Build(data));
        var delivery = xml.Root!.Element(Cac + "Delivery")!;
        delivery.Element(Cac + "DeliveryAddress").ShouldBeNull();

        var deliveryParty = delivery.Element(Cac + "DeliveryParty")!;
        var childNames = deliveryParty.Elements().Select(e => e.Name.LocalName).ToList();
        childNames.ShouldBe(new[] { "PartyIdentification", "PartyIdentification", "PostalAddress", "PartyLegalEntity" });

        var postal = deliveryParty.Element(Cac + "PostalAddress")!;
        postal.Element(Cbc + "CityName")!.Value.ShouldBe("Kuala Lumpur");
        postal.Element(Cbc + "CountrySubentityCode")!.Value.ShouldBe("14");
        postal.Element(Cac + "Country")!.Element(Cbc + "IdentificationCode")!.Value.ShouldBe("MYS");
    }

    [Fact]
    public async Task SubmitSalesInvoice_UsesCurrentUtcIssueDate_AndFallsBackToItemTaxCategory()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        var serviceItemId = Guid.NewGuid();
        var exemptItemId = Guid.NewGuid();
        var serviceTaxCatId = Guid.NewGuid();
        var exemptTaxCatId = Guid.NewGuid();

        var company = new Company(companyId, "Acme Sdn Bhd")
        {
            CurrencyCode = "MYR",
            EnableLhdnInvoice = true,
            TaxId = "C1111111111",
            MsicCode = "46510",
            RegistrationNumber = "202001000001",
            Country = "Malaysia",
            State = "14",
        };
        var customer = new Customer(customerId, companyId, "Overseas Client")
        {
            Tin = "EI00000000020",
            Country = "United States",
            State = "California",
        };

        // Accounting date 30 days ago (must go into InvoicePeriod, NOT cbc:IssueDate)
        var accountingDate = new DateTime(2026, 1, 5, 0, 0, 0, DateTimeKind.Utc);
        var invoice = new SalesInvoice(invoiceId, companyId, customerId, "SI-2026-0100", accountingDate)
        {
            DueDate = accountingDate.AddDays(30),
            IsSubmitToLhdn = true,
            BuyerTin = "EI00000000020",
        };
        // Neither SalesInvoiceItem has TaxCategoryId set — must fall back to Item.TaxCategoryId
        invoice.AddItem(serviceItemId, "Consulting Service", 1m, 1000m, 80m);
        invoice.AddItem(exemptItemId, "Exempt Goods", 1m, 500m, 0m);
        invoice.Submit();
        invoice.Post();

        var serviceItem = new Item(serviceItemId, companyId, "SVC-1", "Consulting Service", ItemType.Service)
        {
            TaxCategoryId = serviceTaxCatId,
        };
        var exemptItem = new Item(exemptItemId, companyId, "EX-1", "Exempt Goods", ItemType.Goods)
        {
            TaxCategoryId = exemptTaxCatId,
        };
        var serviceTaxCat = new TaxCategory(serviceTaxCatId, "SST-SV", "Service Tax 8%", TaxType.Service);
        var exemptTaxCat = new TaxCategory(exemptTaxCatId, "SST-E", "Exempt Supply", TaxType.Exempt)
        {
            Description = "Export of exempt goods",
        };

        string? capturedXml = null;
        var lhdnClient = Substitute.For<ILhdnApiClient>();
        lhdnClient.SubmitDocumentAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<LhdnEnvironment>())
            .Returns(callInfo =>
            {
                capturedXml = callInfo.ArgAt<string>(1);
                return new LhdnSubmissionResponse
                {
                    IsSuccess = true,
                    StatusCode = 202,
                    SubmissionUid = "SUB-001",
                    DocumentUuid = "UUID-001",
                };
            });
        lhdnClient.GetDocumentStatusAsync(Arg.Any<string>(), "SUB-001", Arg.Any<LhdnEnvironment>())
            .Returns(new LhdnStatusResponse { IsSuccess = true, Status = "Valid", DocumentUuid = "UUID-001", LongId = "LONG-001" });

        var submissionRepo = Substitute.For<IRepository<EInvoiceSubmission, Guid>>();
        var consolidationRepo = Substitute.For<IRepository<EInvoiceConsolidation, Guid>>();
        var successLogRepo = Substitute.For<IRepository<LhdnSuccessLog, Guid>>();
        var salesInvoiceRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        var purchaseInvoiceRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        var customerRepo = Substitute.For<IRepository<Customer, Guid>>();
        var supplierRepo = Substitute.For<IRepository<Supplier, Guid>>();
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        var taxCatRepo = Substitute.For<IRepository<TaxCategory, Guid>>();
        var settingProvider = Substitute.For<ISettingProvider>();

        settingProvider.GetOrNullAsync("EInvoice.AccessToken").Returns("token");
        settingProvider.GetOrNullAsync("EInvoice.Environment").Returns("Sandbox");
        companyRepo.GetAsync(companyId).Returns(company);
        customerRepo.GetAsync(customerId).Returns(customer);
        customerRepo.FindAsync(customerId).Returns(customer);
        salesInvoiceRepo.GetAsync(invoiceId, includeDetails: true).Returns(invoice);
        salesInvoiceRepo.GetAsync(invoiceId).Returns(invoice);
        consolidationRepo.GetListAsync(Arg.Any<Expression<Func<EInvoiceConsolidation, bool>>>())
            .Returns(new List<EInvoiceConsolidation>());
        itemRepo.GetListAsync(Arg.Any<Expression<Func<Item, bool>>>())
            .Returns(new List<Item> { serviceItem, exemptItem });
        taxCatRepo.GetListAsync(Arg.Any<Expression<Func<TaxCategory, bool>>>())
            .Returns(new List<TaxCategory> { serviceTaxCat, exemptTaxCat });

        var lazyProvider = Substitute.For<IAbpLazyServiceProvider>();
        lazyProvider.LazyGetService<IRepository<TaxCategory, Guid>>().Returns(taxCatRepo);
        lazyProvider.LazyGetService<IRepository<Item, Guid>>().Returns(itemRepo);

        var eInvoiceService = new EInvoiceService(lhdnClient, submissionRepo, successLogRepo);
        var validationService = new EInvoiceValidationService(
            companyRepo, customerRepo, supplierRepo, salesInvoiceRepo, purchaseInvoiceRepo, consolidationRepo);
        var consolService = new EInvoiceConsolidationService(
            salesInvoiceRepo, consolidationRepo, customerRepo,
            Substitute.For<Volo.Abp.Guids.IGuidGenerator>(),
            new SequentialDocumentNumberGenerator());

        var appService = new EInvoiceAppService(
            eInvoiceService,
            new InvoiceDocumentBuilder(),
            new InvoiceDocumentSigner(),
            validationService,
            consolService,
            new TaxpayerValidationService(lhdnClient, settingProvider),
            submissionRepo,
            consolidationRepo,
            successLogRepo,
            salesInvoiceRepo,
            purchaseInvoiceRepo,
            customerRepo,
            supplierRepo,
            companyRepo,
            settingProvider,
            itemRepo)
        {
            LazyServiceProvider = lazyProvider,
        };

        var beforeUtc = DateTime.UtcNow.AddMinutes(-1);
        await appService.SubmitAsync(new SubmitEInvoiceDto
        {
            CompanyId = companyId,
            SourceDocumentType = "SalesInvoice",
            SourceDocumentId = invoiceId,
            IsExplicitManualSubmission = true,
        });
        var afterUtc = DateTime.UtcNow.AddMinutes(1);

        capturedXml.ShouldNotBeNull();
        var xml = XDocument.Parse(capturedXml!);

        // cbc:IssueDate + cbc:IssueTime reflect current UTC submission time, NOT the 2026-01-05 accounting date
        var emittedIssueDate = xml.Root!.Element(Cbc + "IssueDate")!.Value;
        var emittedIssueTime = xml.Root!.Element(Cbc + "IssueTime")!.Value;
        var parsedEmitted = DateTime.Parse($"{emittedIssueDate}T{emittedIssueTime}").ToUniversalTime();
        parsedEmitted.ShouldBeGreaterThanOrEqualTo(beforeUtc);
        parsedEmitted.ShouldBeLessThanOrEqualTo(afterUtc);

        // Accounting dates are preserved in cac:InvoicePeriod
        var period = xml.Root!.Element(Cac + "InvoicePeriod")!;
        period.Element(Cbc + "StartDate")!.Value.ShouldBe("2026-01-05");
        period.Element(Cbc + "EndDate")!.Value.ShouldBe("2026-02-04");

        // Item.TaxCategoryId fallback emits Service Tax "02" and Tax Exemption "E" with TaxExemptionReason
        var lines = xml.Root!.Elements(Cac + "InvoiceLine").ToList();
        lines.Count.ShouldBe(2);
        lines[0].Element(Cac + "TaxTotal")!.Element(Cac + "TaxSubtotal")!.Element(Cac + "TaxCategory")!
            .Element(Cbc + "ID")!.Value.ShouldBe("02");
        var exemptCat = lines[1].Element(Cac + "TaxTotal")!.Element(Cac + "TaxSubtotal")!.Element(Cac + "TaxCategory")!;
        exemptCat.Element(Cbc + "ID")!.Value.ShouldBe("E");
        exemptCat.Element(Cbc + "TaxExemptionReason")!.Value.ShouldBe("Export of exempt goods");
    }

    [Fact]
    public async Task SubmitSelfBilledPurchaseInvoice_ForeignSupplier_UsesEI00000000030()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        var itemId = Guid.NewGuid();

        var company = new Company(companyId, "Buyer Sdn Bhd")
        {
            CurrencyCode = "MYR",
            EnableLhdnInvoice = true,
            TaxId = "C1111111111",
            MsicCode = "46510",
            RegistrationNumber = "202001000001",
            Country = "Malaysia",
            State = "14",
        };
        var foreignSupplier = new Supplier(supplierId, companyId, "US SaaS Vendor")
        {
            Tin = "EI00000000030",
            Country = "United States",
            State = "California",
        };
        var pi = new PurchaseInvoice(invoiceId, companyId, supplierId, "PI-2026-0001", DateTime.UtcNow)
        {
            IsSubmitToLhdn = true,
            SupplierTin = "EI00000000030",
        };
        pi.AddItem(itemId, "Cloud Subscription", 1m, 500m, 0m);
        pi.Submit();
        pi.Post();

        string? capturedXml = null;
        var lhdnClient = Substitute.For<ILhdnApiClient>();
        lhdnClient.SubmitDocumentAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<LhdnEnvironment>())
            .Returns(callInfo =>
            {
                capturedXml = callInfo.ArgAt<string>(1);
                return new LhdnSubmissionResponse
                {
                    IsSuccess = true,
                    StatusCode = 202,
                    SubmissionUid = "SUB-PI-001",
                    DocumentUuid = "UUID-PI-001",
                };
            });
        lhdnClient.GetDocumentStatusAsync(Arg.Any<string>(), "SUB-PI-001", Arg.Any<LhdnEnvironment>())
            .Returns(new LhdnStatusResponse { IsSuccess = true, Status = "Valid", DocumentUuid = "UUID-PI-001", LongId = "LONG-PI-001" });

        var submissionRepo = Substitute.For<IRepository<EInvoiceSubmission, Guid>>();
        var consolidationRepo = Substitute.For<IRepository<EInvoiceConsolidation, Guid>>();
        var successLogRepo = Substitute.For<IRepository<LhdnSuccessLog, Guid>>();
        var salesInvoiceRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        var purchaseInvoiceRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        var customerRepo = Substitute.For<IRepository<Customer, Guid>>();
        var supplierRepo = Substitute.For<IRepository<Supplier, Guid>>();
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        var settingProvider = Substitute.For<ISettingProvider>();

        settingProvider.GetOrNullAsync("EInvoice.AccessToken").Returns("token");
        settingProvider.GetOrNullAsync("EInvoice.Environment").Returns("Sandbox");
        companyRepo.GetAsync(companyId).Returns(company);
        supplierRepo.GetAsync(supplierId).Returns(foreignSupplier);
        supplierRepo.FindAsync(supplierId).Returns(foreignSupplier);
        purchaseInvoiceRepo.GetAsync(invoiceId, includeDetails: true).Returns(pi);
        purchaseInvoiceRepo.GetAsync(invoiceId).Returns(pi);

        var appService = new EInvoiceAppService(
            new EInvoiceService(lhdnClient, submissionRepo, successLogRepo),
            new InvoiceDocumentBuilder(),
            new InvoiceDocumentSigner(),
            new EInvoiceValidationService(companyRepo, customerRepo, supplierRepo, salesInvoiceRepo, purchaseInvoiceRepo, consolidationRepo),
            new EInvoiceConsolidationService(
                salesInvoiceRepo, consolidationRepo, customerRepo,
                Substitute.For<Volo.Abp.Guids.IGuidGenerator>(),
                new SequentialDocumentNumberGenerator()),
            new TaxpayerValidationService(lhdnClient, settingProvider),
            submissionRepo,
            consolidationRepo,
            successLogRepo,
            salesInvoiceRepo,
            purchaseInvoiceRepo,
            customerRepo,
            supplierRepo,
            companyRepo,
            settingProvider);

        await appService.SubmitAsync(new SubmitEInvoiceDto
        {
            CompanyId = companyId,
            SourceDocumentType = "PurchaseInvoice",
            SourceDocumentId = invoiceId,
            IsExplicitManualSubmission = true,
        });

        capturedXml.ShouldNotBeNull();
        var xml = XDocument.Parse(capturedXml!);
        var supplierTin = xml.Root!.Element(Cac + "AccountingSupplierParty")!.Element(Cac + "Party")!
            .Elements(Cac + "PartyIdentification")
            .First(x => x.Element(Cbc + "ID")!.Attribute("schemeID")!.Value == "TIN")
            .Element(Cbc + "ID")!.Value;
        supplierTin.ShouldBe("EI00000000030");
    }
}
