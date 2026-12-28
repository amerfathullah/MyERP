using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NSubstitute;
using Volo.Abp;
using MyERP.EInvoice;
using MyERP.EInvoice.Entities;
using MyERP.EInvoice.Services;
using MyERP.Sales;
using MyERP.Sales.Entities;
using Xunit;

namespace MyERP.Domain.Tests.EInvoice;

/// <summary>
/// Unit tests for B2C E-Invoice consolidation workflow, candidate filtering,
/// >RM10k item exclusion, LHDN success log audit trail, and status refresh.
/// Migrated from myinvois consolidate_invoice.py and lhdn_success_log doctype.
/// </summary>
public class EInvoiceConsolidationFlowTests
{
    private static readonly Guid CompanyId = Guid.NewGuid();
    private static readonly Guid CustomerId = Guid.NewGuid();

    [Fact]
    public void CandidateDto_CorrectlyRepresentsEligibleInvoice()
    {
        var invId = Guid.NewGuid();
        var now = DateTime.UtcNow;

        var candidate = new ConsolidationCandidateDto
        {
            InvoiceId = invId,
            InvoiceNumber = "SINV-POS-001",
            IssueDate = now,
            CustomerId = CustomerId,
            CustomerName = "Walk-in Retail Customer",
            GrandTotal = 250.50m,
            ItemCount = 3,
            CurrencyCode = "MYR",
            IsEligible = true
        };

        Assert.Equal(invId, candidate.InvoiceId);
        Assert.Equal("SINV-POS-001", candidate.InvoiceNumber);
        Assert.Equal(250.50m, candidate.GrandTotal);
        Assert.Equal(3, candidate.ItemCount);
        Assert.True(candidate.IsEligible);
    }

    [Fact]
    public void ConsolidationDto_ContainsOriginalInvoicesAndConsolidatedSummary()
    {
        var consolId = Guid.NewGuid();
        var consolInvId = Guid.NewGuid();
        var orig1 = Guid.NewGuid();
        var orig2 = Guid.NewGuid();

        var dto = new EInvoiceConsolidationDto
        {
            Id = consolId,
            CompanyId = CompanyId,
            ConsolidatedInvoiceId = consolInvId,
            ConsolidatedInvoiceNumber = "CONSOL-2026-08-001",
            ConsolidatedIssueDate = DateTime.UtcNow,
            ConsolidatedGrandTotal = 1500.00m,
            EInvoiceStatus = "Valid",
            LhdnUuid = "LHDN-CONSOL-UUID-1234",
            OriginalInvoices = new List<ConsolidationCandidateDto>
            {
                new() { InvoiceId = orig1, InvoiceNumber = "POS-001", GrandTotal = 700.00m },
                new() { InvoiceId = orig2, InvoiceNumber = "POS-002", GrandTotal = 800.00m }
            }
        };

        Assert.Equal(consolId, dto.Id);
        Assert.Equal(consolInvId, dto.ConsolidatedInvoiceId);
        Assert.Equal(1500.00m, dto.ConsolidatedGrandTotal);
        Assert.Equal(2, dto.OriginalInvoices.Count);
        Assert.Equal(1500.00m, dto.OriginalInvoices.Sum(x => x.GrandTotal));
    }

    [Fact]
    public void LhdnSuccessLog_TracksRequiredAuditProperties()
    {
        var logId = Guid.NewGuid();
        var subId = Guid.NewGuid();
        var docId = Guid.NewGuid();
        var now = DateTime.UtcNow;

        var log = new LhdnSuccessLog(
            logId,
            CompanyId,
            subId,
            "LHDN-UUID-AUDIT-123",
            "SalesInvoice",
            docId)
        {
            SourceDocumentNumber = "SINV-2026-099",
            DocumentTypeCode = "01",
            LongId = "LONG-ID-8888",
            SubmittedAt = now,
            ValidatedAt = now.AddSeconds(5),
            GrandTotal = 5000.00m,
            CurrencyCode = "MYR",
            QrCodeUrl = "https://myinvois.hasil.gov.my/verify/LHDN-UUID-AUDIT-123",
            ResponseJson = "{\"status\":\"Accepted\"}"
        };

        Assert.Equal(logId, log.Id);
        Assert.Equal(CompanyId, log.CompanyId);
        Assert.Equal("LHDN-UUID-AUDIT-123", log.DocumentUuid);
        Assert.Equal("SalesInvoice", log.SourceDocumentType);
        Assert.Equal(docId, log.SourceDocumentId);
        Assert.Equal("SINV-2026-099", log.SourceDocumentNumber);
        Assert.Equal(5000.00m, log.GrandTotal);
        Assert.NotNull(log.QrCodeUrl);
        Assert.NotNull(log.ResponseJson);
    }

    [Theory]
    [InlineData(100.00, true)]
    [InlineData(5000.00, true)]
    [InlineData(10000.00, true)]
    [InlineData(10000.01, false)]
    [InlineData(25000.00, false)]
    public void ThresholdFilter_ValidatesConsolidationEligibility(decimal amount, bool expectedEligible)
    {
        const decimal maxConsolidationAmount = 10000.00m;
        var isEligible = amount <= maxConsolidationAmount;
        Assert.Equal(expectedEligible, isEligible);
    }

    [Fact]
    public async Task ConsolidateInvoicesAsync_SetsConsolidatedSalesInvoiceIdOnOriginalInvoices()
    {
        // Per MyInvois commit 0e3fc83: original invoices merged into consolidated invoice
        // must have ConsolidatedSalesInvoiceId assigned.
        var invoiceRepo = NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<SalesInvoice, Guid>>();
        var consolRepo = NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<EInvoiceConsolidation, Guid>>();
        var customerRepo = NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<Customer, Guid>>();
        var guidGen = NSubstitute.Substitute.For<Volo.Abp.Guids.IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());

        var inv1 = new SalesInvoice(Guid.NewGuid(), CompanyId, CustomerId, "SINV-001", DateTime.UtcNow);
        inv1.AddItem(Guid.NewGuid(), "Item 1", 1, 100m, 0m);
        var inv2 = new SalesInvoice(Guid.NewGuid(), CompanyId, CustomerId, "SINV-002", DateTime.UtcNow);
        inv2.AddItem(Guid.NewGuid(), "Item 2", 2, 50m, 0m);

        var invoices = new List<SalesInvoice> { inv1, inv2 };
        invoiceRepo.GetQueryableAsync().Returns(Task.FromResult(invoices.AsQueryable()));
        invoiceRepo.WithDetailsAsync(NSubstitute.Arg.Any<System.Linq.Expressions.Expression<Func<SalesInvoice, object>>[]>())
            .Returns(Task.FromResult(invoices.AsQueryable()));
        customerRepo.GetQueryableAsync().Returns(Task.FromResult(new List<Customer>().AsQueryable()));
        consolRepo.GetListAsync(NSubstitute.Arg.Any<System.Linq.Expressions.Expression<Func<EInvoiceConsolidation, bool>>>())
            .Returns(Task.FromResult(new List<EInvoiceConsolidation>()));

        var service = new MyERP.EInvoice.Services.EInvoiceConsolidationService(invoiceRepo, consolRepo, customerRepo, guidGen, new MyERP.EInvoice.SequentialDocumentNumberGenerator());
        var result = await service.ConsolidateInvoicesAsync(new List<Guid> { inv1.Id, inv2.Id }, CompanyId);

        Assert.NotEmpty(result);
        Assert.NotNull(inv1.ConsolidatedSalesInvoiceId);
        Assert.NotNull(inv2.ConsolidatedSalesInvoiceId);
        Assert.Equal(result[0], inv1.ConsolidatedSalesInvoiceId);
        Assert.Equal(result[0], inv2.ConsolidatedSalesInvoiceId);
    }

    [Fact]
    public async Task ConsolidateInvoicesAsync_SetsEarliestIssueDateAndLatestDueDate()
    {
        var invoiceRepo = NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<SalesInvoice, Guid>>();
        var consolRepo = NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<EInvoiceConsolidation, Guid>>();
        var customerRepo = NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<Customer, Guid>>();
        var guidGen = NSubstitute.Substitute.For<Volo.Abp.Guids.IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());

        var date1 = new DateTime(2026, 8, 5, 0, 0, 0, DateTimeKind.Utc);
        var date2 = new DateTime(2026, 8, 1, 0, 0, 0, DateTimeKind.Utc);
        var due1 = new DateTime(2026, 8, 20, 0, 0, 0, DateTimeKind.Utc);
        var due2 = new DateTime(2026, 8, 25, 0, 0, 0, DateTimeKind.Utc);

        var inv1 = new SalesInvoice(Guid.NewGuid(), CompanyId, CustomerId, "SINV-001", date1) { DueDate = due1 };
        inv1.AddItem(Guid.NewGuid(), "Item 1", 1, 100m, 0m);
        var inv2 = new SalesInvoice(Guid.NewGuid(), CompanyId, CustomerId, "SINV-002", date2) { DueDate = due2 };
        inv2.AddItem(Guid.NewGuid(), "Item 2", 2, 50m, 0m);

        var invoices = new List<SalesInvoice> { inv1, inv2 };
        invoiceRepo.WithDetailsAsync(NSubstitute.Arg.Any<System.Linq.Expressions.Expression<Func<SalesInvoice, object>>[]>())
            .Returns(Task.FromResult(invoices.AsQueryable()));
        customerRepo.GetQueryableAsync().Returns(Task.FromResult(new List<Customer>().AsQueryable()));
        consolRepo.GetListAsync(NSubstitute.Arg.Any<System.Linq.Expressions.Expression<Func<EInvoiceConsolidation, bool>>>())
            .Returns(Task.FromResult(new List<EInvoiceConsolidation>()));

        SalesInvoice? capturedConsolidated = null;
        await invoiceRepo.InsertAsync(NSubstitute.Arg.Do<SalesInvoice>(x =>
        {
            if (x.IsConsolidated) capturedConsolidated = x;
        }));

        var service = new EInvoiceConsolidationService(invoiceRepo, consolRepo, customerRepo, guidGen, new MyERP.EInvoice.SequentialDocumentNumberGenerator());
        var result = await service.ConsolidateInvoicesAsync(new List<Guid> { inv1.Id, inv2.Id }, CompanyId);

        Assert.NotEmpty(result);
        Assert.NotNull(capturedConsolidated);
        Assert.Equal(date2, capturedConsolidated.IssueDate);
        Assert.Equal(due2, capturedConsolidated.DueDate);
        Assert.True(capturedConsolidated.IsConsolidated);
    }

    [Fact]
    public async Task ConsolidateInvoicesAsync_AllItemsExceedThreshold_ThrowsBusinessException()
    {
        var invoiceRepo = NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<SalesInvoice, Guid>>();
        var consolRepo = NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<EInvoiceConsolidation, Guid>>();
        var customerRepo = NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<Customer, Guid>>();
        var guidGen = NSubstitute.Substitute.For<Volo.Abp.Guids.IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());

        var inv1 = new SalesInvoice(Guid.NewGuid(), CompanyId, CustomerId, "SINV-001", DateTime.UtcNow);
        inv1.AddItem(Guid.NewGuid(), "Luxury Item 1", 1, 15000m, 0m);
        var inv2 = new SalesInvoice(Guid.NewGuid(), CompanyId, CustomerId, "SINV-002", DateTime.UtcNow);
        inv2.AddItem(Guid.NewGuid(), "Luxury Item 2", 2, 8000m, 0m);

        var invoices = new List<SalesInvoice> { inv1, inv2 };
        invoiceRepo.WithDetailsAsync(NSubstitute.Arg.Any<System.Linq.Expressions.Expression<Func<SalesInvoice, object>>[]>())
            .Returns(Task.FromResult(invoices.AsQueryable()));
        customerRepo.GetQueryableAsync().Returns(Task.FromResult(new List<Customer>().AsQueryable()));
        consolRepo.GetListAsync(NSubstitute.Arg.Any<System.Linq.Expressions.Expression<Func<EInvoiceConsolidation, bool>>>())
            .Returns(Task.FromResult(new List<EInvoiceConsolidation>()));

        var service = new EInvoiceConsolidationService(invoiceRepo, consolRepo, customerRepo, guidGen, new MyERP.EInvoice.SequentialDocumentNumberGenerator());

        var ex = await Assert.ThrowsAsync<BusinessException>(() =>
            service.ConsolidateInvoicesAsync(new List<Guid> { inv1.Id, inv2.Id }, CompanyId));

        Assert.Equal(MyERPDomainErrorCodes.EInvoiceAllItemsExceedConsolidationThreshold, ex.Code);
        await invoiceRepo.DidNotReceive().InsertAsync(NSubstitute.Arg.Any<SalesInvoice>());
    }

    [Fact]
    public void ConsolidatedInvoice_BuildsXmlWithClassificationCode004AndNaBuyer()
    {
        var builder = new InvoiceDocumentBuilder();
        var docData = new EInvoiceDocumentData
        {
            InvoiceNumber = "CONSOL-2026-001",
            IssueDate = new DateTime(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc),
            DocumentTypeCode = "01",
            CurrencyCode = "MYR",
            Supplier = new EInvoicePartyData
            {
                Name = "MyCompany Sdn Bhd",
                Tin = "C12345678900",
                IdType = "BRN",
                IdValue = "202001000001",
                Address = "123 Jalan Ampang",
                City = "Kuala Lumpur",
                PostalCode = "50450",
                CountryCode = "MYS"
            },
            Buyer = new EInvoicePartyData
            {
                Name = "Consolidated - General Public",
                Tin = EInvoiceConsts.GenericBuyerTin,
                IdType = "BRN",
                IdValue = "NA",
                SstRegistration = "NA",
                TourismTaxNumber = "NA",
                Address = "NA",
                CountryCode = "MYS"
            },
            NetTotal = 150m,
            TaxAmount = 0m,
            GrandTotal = 150m,
            Lines = new List<EInvoiceLineData>
            {
                new()
                {
                    Description = "Consolidated Item",
                    Uom = "C62",
                    Quantity = 3,
                    UnitPrice = 50m,
                    ClassificationCode = "004"
                }
            }
        };

        var xml = builder.Build(docData);

        Assert.Contains("<cbc:ItemClassificationCode listID=\"CLASS\">004</cbc:ItemClassificationCode>", xml);
        Assert.Contains("<cbc:ID schemeID=\"BRN\">NA</cbc:ID>", xml);
        Assert.Contains("<cbc:ID schemeID=\"SST\">NA</cbc:ID>", xml);
        Assert.Contains("<cbc:ID schemeID=\"TTX\">NA</cbc:ID>", xml);
        Assert.Contains("<cbc:Line>NA</cbc:Line>", xml);
    }

    [Fact]
    public async Task ConsolidateInvoicesAsync_SubmitsConsolidatedAndSplitInvoicesWithZeroOutstanding()
    {
        var invoiceRepo = Substitute.For<Volo.Abp.Domain.Repositories.IRepository<SalesInvoice, Guid>>();
        var consolRepo = Substitute.For<Volo.Abp.Domain.Repositories.IRepository<EInvoiceConsolidation, Guid>>();
        var customerRepo = Substitute.For<Volo.Abp.Domain.Repositories.IRepository<Customer, Guid>>();
        var guidGen = Substitute.For<Volo.Abp.Guids.IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());

        var inv1 = new SalesInvoice(Guid.NewGuid(), CompanyId, CustomerId, "SINV-SUB-1", DateTime.UtcNow);
        inv1.AddItem(Guid.NewGuid(), "Small Item", 2m, 100m, 12m);
        inv1.Submit();
        inv1.Post();

        var inv2 = new SalesInvoice(Guid.NewGuid(), CompanyId, CustomerId, "SINV-SUB-2", DateTime.UtcNow);
        inv2.AddItem(Guid.NewGuid(), "High Value Item", 1m, 12000m, 720m);
        inv2.Submit();
        inv2.Post();

        var inserted = new List<SalesInvoice>();
        invoiceRepo.WithDetailsAsync(Arg.Any<System.Linq.Expressions.Expression<Func<SalesInvoice, object>>[]>())
            .Returns(Task.FromResult(new[] { inv1, inv2 }.AsQueryable()));
        invoiceRepo.InsertAsync(Arg.Do<SalesInvoice>(si => inserted.Add(si)), Arg.Any<bool>(), Arg.Any<System.Threading.CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<SalesInvoice>()));
        customerRepo.GetQueryableAsync().Returns(Task.FromResult(new List<Customer>().AsQueryable()));
        consolRepo.GetListAsync(Arg.Any<System.Linq.Expressions.Expression<Func<EInvoiceConsolidation, bool>>>(), Arg.Any<bool>(), Arg.Any<System.Threading.CancellationToken>())
            .Returns(Task.FromResult(new List<EInvoiceConsolidation>()));

        var service = new EInvoiceConsolidationService(invoiceRepo, consolRepo, customerRepo, guidGen, new MyERP.EInvoice.SequentialDocumentNumberGenerator());
        var createdIds = await service.ConsolidateInvoicesAsync(new List<Guid> { inv1.Id, inv2.Id }, CompanyId);

        Assert.Equal(2, createdIds.Count);
        var consolidated = Assert.Single(inserted, i => i.IsConsolidated);
        Assert.Equal(MyERP.Core.DocumentStatus.Submitted, consolidated.Status);
        Assert.Equal(consolidated.GrandTotal, consolidated.AmountPaid);
        Assert.Equal(0m, consolidated.OutstandingAmount);

        var split = Assert.Single(inserted, i => !i.IsConsolidated);
        Assert.Equal(MyERP.Core.DocumentStatus.Submitted, split.Status);
        Assert.Equal(split.GrandTotal, split.AmountPaid);
        Assert.Equal(0m, split.OutstandingAmount);
    }

    [Fact]
    public async Task EInvoiceService_SubmitAndRefresh_PopulatesDocumentTypeCodeAndAuditLogMetadata()
    {
        var apiClient = Substitute.For<ILhdnApiClient>();
        var subRepo = Substitute.For<Volo.Abp.Domain.Repositories.IRepository<EInvoiceSubmission, Guid>>();
        var logRepo = Substitute.For<Volo.Abp.Domain.Repositories.IRepository<LhdnSuccessLog, Guid>>();

        apiClient.SubmitDocumentAsync(Arg.Any<string>(), Arg.Any<string>(), LhdnEnvironment.Sandbox)
            .Returns(Task.FromResult(new LhdnSubmissionResponse
            {
                IsSuccess = true,
                SubmissionUid = "SUB-UID-02",
                DocumentUuid = "DOC-UUID-02",
                RawJson = "{\"acceptedDocuments\":[{\"uuid\":\"DOC-UUID-02\"}]}"
            }));

        LhdnSuccessLog? insertedLog = null;
        logRepo.InsertAsync(Arg.Do<LhdnSuccessLog>(l => insertedLog = l), Arg.Any<bool>(), Arg.Any<System.Threading.CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<LhdnSuccessLog>()));

        var svc = new EInvoiceService(apiClient, subRepo, logRepo);
        var docId = Guid.NewGuid();
        var submission = await svc.SubmitAsync(
            CompanyId,
            "SalesInvoice",
            docId,
            "<Invoice />",
            "tok",
            LhdnEnvironment.Sandbox,
            sourceDocumentNumber: "CN-2026-0001",
            documentTypeCode: "02",
            grandTotal: -106m,
            currencyCode: "MYR");

        Assert.Equal("02", submission.DocumentTypeCode);
        Assert.NotNull(insertedLog);
        Assert.Equal("CN-2026-0001", insertedLog!.SourceDocumentNumber);
        Assert.Equal("02", insertedLog.DocumentTypeCode);
        Assert.Equal(-106m, insertedLog.GrandTotal);
        Assert.Equal("MYR", insertedLog.CurrencyCode);
        Assert.Null(insertedLog.ValidatedAt); // accepted, not validated yet

        // The later status refresh completes the log

        subRepo.GetAsync(submission.Id, Arg.Any<bool>(), Arg.Any<System.Threading.CancellationToken>())
            .Returns(Task.FromResult(submission));
        logRepo.FindAsync(Arg.Any<System.Linq.Expressions.Expression<Func<LhdnSuccessLog, bool>>>(), Arg.Any<bool>(), Arg.Any<System.Threading.CancellationToken>())
            .Returns(Task.FromResult<LhdnSuccessLog?>(insertedLog));
        apiClient.GetDocumentStatusAsync("tok", "SUB-UID-02", LhdnEnvironment.Sandbox)
            .Returns(Task.FromResult(new LhdnStatusResponse
            {
                IsSuccess = true,
                Status = "Valid",
                DocumentUuid = "DOC-UUID-02",
                LongId = "LONG-ID-02",
            }));

        await svc.RefreshStatusAsync(submission.Id, "tok", LhdnEnvironment.Sandbox);

        Assert.NotNull(insertedLog.ValidatedAt);
        Assert.Equal("LONG-ID-02", insertedLog.LongId);
        Assert.Contains("LONG-ID-02", insertedLog.QrCodeUrl);
        await logRepo.Received(1).UpdateAsync(insertedLog, Arg.Any<bool>(), Arg.Any<System.Threading.CancellationToken>());
    }
}
