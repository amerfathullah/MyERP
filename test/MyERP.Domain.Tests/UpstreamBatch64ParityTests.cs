using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;
using MyERP.EInvoice.Services;
using MyERP.Purchasing;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 64:
/// - InvoiceDocumentBuilder deducts line discount from Math.Abs(LineTotal) on negative-qty credit notes
///   and includes per-line + document-level discounts in BuildTaxBreakdown.
/// - SalesInvoiceAppService.GetListSummaryAsync and PurchaseInvoiceAppService.GetListSummaryAsync
///   convert outstanding, overdue, and monthly totals to company currency via ExchangeRate.
/// </summary>
public class UpstreamBatch64ParityTests
{
    [Fact]
    public void InvoiceDocumentBuilder_CreditNoteWithLineAndDocumentDiscount_ComputesNetTaxableAmount()
    {
        var lines = new List<EInvoiceLineData>
        {
            new()
            {
                Description = "Returned Widget",
                Uom = "C62",
                Quantity = -2m,          // negative credit-note quantity -> LineTotal = -200
                UnitPrice = 100m,
                DiscountAmount = 10m,    // per-line discount -> net taxable = 200 - 10 = 190 (NOT |-200 - 10| = 210)
                TaxCategoryCode = "01",
                TaxRate = 10m,
                TaxAmount = -19m,
                ClassificationCode = "022",
            },
        };

        // 1) BuildTaxBreakdown deducts per-line discount (10) AND document discount (15) -> 200 - 10 - 15 = 175
        var breakdown = InvoiceDocumentBuilder.BuildTaxBreakdown(lines, documentDiscountAmount: 15m);
        breakdown.ShouldHaveSingleItem();
        breakdown[0].TaxableAmount.ShouldBe(175m);
        breakdown[0].TaxAmount.ShouldBe(19m);

        var fromLines = InvoiceDocumentBuilder.BuildTaxBreakdownFromLines(lines, documentDiscountAmount: 15m);
        fromLines.ShouldHaveSingleItem();
        fromLines[0].TaxableAmount.ShouldBe(175m);
        fromLines[0].TaxAmount.ShouldBe(17.50m);

        // 2) Built UBL XML line TaxSubtotal/TaxableAmount equals 190.00 (not 210.00)
        var builder = new InvoiceDocumentBuilder();
        var xml = builder.Build(new EInvoiceDocumentData
        {
            InvoiceNumber = "CN-001",
            IssueDate = new DateTime(2026, 6, 15),
            DocumentTypeCode = "02",
            CurrencyCode = "MYR",
            ExchangeRate = 1m,
            BillingReferenceNumber = "SI-001",
            BillingReferenceUuid = "UUID-ORIG-1",
            Supplier = new EInvoicePartyData { Name = "Seller", Tin = "C1234567890", IdType = "BRN", IdValue = "202001012345", CountryCode = "MYS", State = "14", MsicCode = "47111" },
            Buyer = new EInvoicePartyData { Name = "Buyer", Tin = "C9876543210", IdType = "BRN", IdValue = "202001054321", CountryCode = "MYS", State = "14" },
            NetTotal = -175m,
            TaxAmount = -17.50m,
            GrandTotal = -192.50m,
            DiscountAmount = 15m,
            Lines = lines,
            TaxBreakdown = breakdown,
        });

        XNamespace cac = "urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2";
        XNamespace cbc = "urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2";
        var doc = XDocument.Parse(xml);
        var lineTaxable = doc.Descendants(cac + "InvoiceLine")
            .Descendants(cac + "TaxSubtotal")
            .Elements(cbc + "TaxableAmount")
            .Single()
            .Value;
        lineTaxable.ShouldBe("190.00");

        var docTaxable = doc.Root!
            .Elements(cac + "TaxTotal")
            .Elements(cac + "TaxSubtotal")
            .Elements(cbc + "TaxableAmount")
            .Single()
            .Value;
        docTaxable.ShouldBe("175.00");
    }

    [Fact]
    public async Task SalesAndPurchaseInvoice_GetListSummary_ConvertFxTotalsToCompanyCurrency()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        // Overdue USD Sales Invoice issued this month: 100 USD * 4.5 = 450 MYR; 20 paid -> 80 USD * 4.5 = 360 MYR outstanding
        var usdSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-SUM-USD", today)
        {
            DueDate = today.AddDays(-1),
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
            AmountPaid = 20m,
        };
        usdSi.AddItem(itemId, "Export", 1m, 100m, 0m);
        usdSi.Submit();
        usdSi.Post();

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdSi }.AsQueryable()));

        var siSvc = new SalesInvoiceAppService(
            siRepo, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!);
        var siSummary = await siSvc.GetListSummaryAsync(companyId);
        siSummary.TotalOutstanding.ShouldBe(360m);
        siSummary.OverdueCount.ShouldBe(1);
        siSummary.OverdueAmount.ShouldBe(360m);
        siSummary.MonthlyRevenue.ShouldBe(450m);

        // Overdue USD Purchase Invoice issued this month: 200 USD * 4.5 = 900 MYR; 50 advance -> 150 USD * 4.5 = 675 MYR payable
        var usdPi = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-SUM-USD", today)
        {
            DueDate = today.AddDays(-2),
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
            TotalAdvance = 50m,
        };
        usdPi.AddItem(itemId, "Import", 2m, 100m, 0m);
        usdPi.Submit();
        usdPi.Post();

        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdPi }.AsQueryable()));

        var piSvc = new PurchaseInvoiceAppService(
            piRepo, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!);
        var piSummary = await piSvc.GetListSummaryAsync(companyId);
        piSummary.TotalPayable.ShouldBe(675m);
        piSummary.OverdueCount.ShouldBe(1);
        piSummary.OverdueAmount.ShouldBe(675m);
        piSummary.MonthlySpend.ShouldBe(900m);
    }
}
