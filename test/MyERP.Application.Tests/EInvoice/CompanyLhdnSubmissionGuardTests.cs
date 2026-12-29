using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using MyERP.Core.Entities;
using MyERP.EInvoice;
using MyERP.EInvoice.Entities;
using MyERP.EInvoice.Services;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Settings;
using Xunit;

namespace MyERP.Application.Tests.EInvoice;

/// <summary>
/// Unit tests for company and invoice LHDN submission enable guards per MyInvois commit d9adf36.
/// Verifies that invoice submission wrappers and validation gracefully bypass / report errors
/// when LHDN invoice submission is not enabled in company settings or when document is not checked for submission.
/// </summary>
public class CompanyLhdnSubmissionGuardTests
{
    private readonly IRepository<Company, Guid> _companyRepo = Substitute.For<IRepository<Company, Guid>>();
    private readonly IRepository<SalesInvoice, Guid> _salesInvoiceRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
    private readonly IRepository<PurchaseInvoice, Guid> _purchaseInvoiceRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
    private readonly IRepository<Customer, Guid> _customerRepo = Substitute.For<IRepository<Customer, Guid>>();
    private readonly IRepository<Supplier, Guid> _supplierRepo = Substitute.For<IRepository<Supplier, Guid>>();
    private readonly IRepository<EInvoiceSubmission, Guid> _submissionRepo = Substitute.For<IRepository<EInvoiceSubmission, Guid>>();
    private readonly IRepository<EInvoiceConsolidation, Guid> _consolidationRepo = Substitute.For<IRepository<EInvoiceConsolidation, Guid>>();
    private readonly IRepository<LhdnSuccessLog, Guid> _successLogRepo = Substitute.For<IRepository<LhdnSuccessLog, Guid>>();

    private readonly ILhdnApiClient _lhdnApiClient = Substitute.For<ILhdnApiClient>();
    private readonly ISettingProvider _settingProvider = Substitute.For<ISettingProvider>();
    private readonly EInvoiceValidationService _validationService;
    private readonly EInvoiceAppService _appService;

    private readonly Guid _companyId = Guid.NewGuid();
    private readonly Guid _invoiceId = Guid.NewGuid();
    private readonly Guid _customerId = Guid.NewGuid();

    public CompanyLhdnSubmissionGuardTests()
    {
        _validationService = new EInvoiceValidationService(
            _companyRepo, _customerRepo, _supplierRepo, _salesInvoiceRepo, _purchaseInvoiceRepo, _consolidationRepo);

        var guidGenerator = Substitute.For<Volo.Abp.Guids.IGuidGenerator>();
        var eInvoiceService = new EInvoiceService(_lhdnApiClient, _submissionRepo, _successLogRepo);
        var docBuilder = new InvoiceDocumentBuilder();
        var docSigner = new InvoiceDocumentSigner();
        var consolidationService = new EInvoiceConsolidationService(_salesInvoiceRepo, _consolidationRepo, _customerRepo, guidGenerator, new MyERP.EInvoice.SequentialDocumentNumberGenerator());
        var taxpayerValidationService = new TaxpayerValidationService(_lhdnApiClient, _settingProvider);

        _appService = new EInvoiceAppService(
            eInvoiceService,
            docBuilder,
            docSigner,
            _validationService,
            consolidationService,
            taxpayerValidationService,
            _submissionRepo,
            _consolidationRepo,
            _successLogRepo,
            _salesInvoiceRepo,
            _purchaseInvoiceRepo,
            _customerRepo,
            _supplierRepo,
            _companyRepo,
            _settingProvider);
    }

    [Fact]
    public async Task SubmitAsync_WhenCompanyLhdnDisabled_ReturnsNotSubmittedWithoutThrowing()
    {
        // Arrange
        var company = new Company(_companyId, "Disabled LHDN Co")
        {
            EnableLhdnInvoice = false
        };
        _companyRepo.GetAsync(_companyId).Returns(Task.FromResult(company));

        // Act
        var result = await _appService.SubmitAsync(new SubmitEInvoiceDto
        {
            CompanyId = _companyId,
            SourceDocumentType = "SalesInvoice",
            SourceDocumentId = _invoiceId
        });

        // Assert
        result.Status.ShouldBe("NotSubmitted");
    }

    [Fact]
    public async Task SubmitAsync_WhenInvoiceIsSubmitToLhdnFalse_ReturnsNotSubmitted()
    {
        // Arrange
        var company = new Company(_companyId, "Active LHDN Co")
        {
            EnableLhdnInvoice = true,
            TaxId = "C1234567890",
            MsicCode = "01111",
            RegistrationNumber = "202001012345"
        };
        var invoice = new SalesInvoice(_invoiceId, _companyId, _customerId, "SINV-001", DateTime.UtcNow)
        {
            IsSubmitToLhdn = false // explicitly not for submission
        };

        _companyRepo.GetAsync(_companyId).Returns(Task.FromResult(company));
        _salesInvoiceRepo.GetAsync(_invoiceId, includeDetails: true).Returns(Task.FromResult(invoice));

        // Act
        var result = await _appService.SubmitAsync(new SubmitEInvoiceDto
        {
            CompanyId = _companyId,
            SourceDocumentType = "SalesInvoice",
            SourceDocumentId = _invoiceId
        });

        // Assert
        result.Status.ShouldBe("NotSubmitted");
    }

    [Fact]
    public async Task BatchSubmitAsync_WhenCompanyLhdnDisabled_SkipsAllDocuments()
    {
        // Arrange
        var company = new Company(_companyId, "Disabled LHDN Co")
        {
            EnableLhdnInvoice = false
        };
        _companyRepo.GetAsync(_companyId).Returns(Task.FromResult(company));

        // Act
        var result = await _appService.BatchSubmitAsync(new BatchSubmitEInvoiceDto
        {
            CompanyId = _companyId,
            SourceDocumentType = "SalesInvoice",
            DocumentIds = new List<Guid> { Guid.NewGuid(), Guid.NewGuid() }
        });

        // Assert
        result.TotalRequested.ShouldBe(2);
        result.SkippedCount.ShouldBe(2);
        result.SucceededCount.ShouldBe(0);
        result.Results.ShouldAllBe(r => r.ErrorMessage != null && r.ErrorMessage.Contains("not enabled in company settings"));
    }

    [Fact]
    public async Task BatchSubmitAsync_WhenInvoiceIsSubmitToLhdnFalse_SkipsDocument()
    {
        // Arrange
        var company = new Company(_companyId, "Active LHDN Co")
        {
            EnableLhdnInvoice = true
        };
        var doc1Id = Guid.NewGuid();
        var invoice = new SalesInvoice(doc1Id, _companyId, _customerId, "SINV-2026-001", DateTime.UtcNow)
        {
            IsSubmitToLhdn = false,
        };

        _companyRepo.GetAsync(_companyId).Returns(Task.FromResult(company));
        _salesInvoiceRepo.FindAsync(doc1Id).Returns(Task.FromResult<SalesInvoice?>(invoice));

        // Act
        var result = await _appService.BatchSubmitAsync(new BatchSubmitEInvoiceDto
        {
            CompanyId = _companyId,
            SourceDocumentType = "SalesInvoice",
            DocumentIds = new List<Guid> { doc1Id }
        });

        // Assert
        result.TotalRequested.ShouldBe(1);
        result.SkippedCount.ShouldBe(1);
        result.Results[0].ErrorMessage.ShouldNotBeNull();
        result.Results[0].ErrorMessage!.ShouldContain("Submit to LHDN is not checked");
    }

    [Fact]
    public async Task ValidationService_ReportsErrors_WhenCompanyDisabledOrNotChecked()
    {
        // Arrange
        var company = new Company(_companyId, "Disabled LHDN Co")
        {
            EnableLhdnInvoice = false,
            TaxId = "C1234567890",
            MsicCode = "01111",
            RegistrationNumber = "202001012345"
        };
        var invoice = new SalesInvoice(_invoiceId, _companyId, _customerId, "SINV-002", DateTime.UtcNow)
        {
            IsSubmitToLhdn = false
        };

        _companyRepo.GetAsync(_companyId).Returns(Task.FromResult(company));

        // Act
        var errors = await _validationService.ValidateForSubmissionAsync(invoice, _companyId);

        // Assert
        errors.ShouldContain(e => e.Contains("LHDN Invoice Submission is not enabled for company"));
        errors.ShouldContain(e => e.Contains("Invoice is not marked for submission to LHDN"));
    }

    [Fact]
    public async Task BatchSubmitAsync_SkipsConsolidatedSalesInvoice()
    {
        var company = new Company(_companyId, "Active LHDN Co") { EnableLhdnInvoice = true };
        var docId = Guid.NewGuid();
        var invoice = new SalesInvoice(docId, _companyId, _customerId, "SINV-CONS-001", DateTime.UtcNow)
        {
            IsSubmitToLhdn = true,
            ConsolidatedSalesInvoiceId = Guid.NewGuid(),
        };

        _companyRepo.GetAsync(_companyId).Returns(Task.FromResult(company));
        _salesInvoiceRepo.FindAsync(docId).Returns(Task.FromResult<SalesInvoice?>(invoice));

        var result = await _appService.BatchSubmitAsync(new BatchSubmitEInvoiceDto
        {
            CompanyId = _companyId,
            SourceDocumentType = "SalesInvoice",
            DocumentIds = new List<Guid> { docId },
        });

        result.SkippedCount.ShouldBe(1);
        result.Results[0].ErrorMessage.ShouldNotBeNull();
        result.Results[0].ErrorMessage!.ShouldContain("Consolidated invoice");
    }

    [Theory]
    [InlineData(MyERP.Sales.EInvoiceStatus.Invalid)]
    [InlineData(MyERP.Sales.EInvoiceStatus.Rejected)]
    [InlineData(MyERP.Sales.EInvoiceStatus.Cancelled)]
    public async Task BatchSubmitAsync_CreditNoteAndInvalidOrRejected_AreNotSkippedAsAlreadySubmitted(MyERP.Sales.EInvoiceStatus status)
    {
        var company = new Company(_companyId, "Active LHDN Co") { EnableLhdnInvoice = true };
        var docId = Guid.NewGuid();
        var invoice = new SalesInvoice(docId, _companyId, _customerId, "CN-001", DateTime.UtcNow)
        {
            IsSubmitToLhdn = true,
            EInvoiceStatus = status,
        };

        _companyRepo.GetAsync(_companyId).Returns(Task.FromResult(company));
        _salesInvoiceRepo.FindAsync(docId).Returns(Task.FromResult<SalesInvoice?>(invoice));
        _salesInvoiceRepo.GetAsync(docId, true).Returns(Task.FromResult(invoice));

        var result = await _appService.BatchSubmitAsync(new BatchSubmitEInvoiceDto
        {
            CompanyId = _companyId,
            SourceDocumentType = "CreditNote",
            DocumentIds = new List<Guid> { docId },
        });

        // Reaches SubmitAsync validation rather than being skipped as AlreadySubmitted
        result.SkippedCount.ShouldBe(0);
        result.FailedCount.ShouldBe(1);
        result.Results[0].ErrorMessage!.ShouldNotContain("Already submitted");
    }

    [Fact]
    public async Task BatchSubmitAsync_PurchaseInvoice_SkipsValidStatus()
    {
        var company = new Company(_companyId, "Active LHDN Co") { EnableLhdnInvoice = true };
        var docId = Guid.NewGuid();
        var pi = new PurchaseInvoice(docId, _companyId, Guid.NewGuid(), "PINV-001", DateTime.UtcNow)
        {
            IsSubmitToLhdn = true,
            EInvoiceStatus = MyERP.Sales.EInvoiceStatus.Valid,
        };

        _companyRepo.GetAsync(_companyId).Returns(Task.FromResult(company));
        _purchaseInvoiceRepo.FindAsync(docId).Returns(Task.FromResult<PurchaseInvoice?>(pi));

        var result = await _appService.BatchSubmitAsync(new BatchSubmitEInvoiceDto
        {
            CompanyId = _companyId,
            SourceDocumentType = "PurchaseInvoice",
            DocumentIds = new List<Guid> { docId },
        });

        result.SkippedCount.ShouldBe(1);
        result.Results[0].DocumentNumber.ShouldBe("PINV-001");
        result.Results[0].ErrorMessage.ShouldBe("Already submitted to LHDN");
    }

    [Fact]
    public async Task SubmitAsync_ExplicitManualSubmission_ThrowsWhenCompanyDisabledOrInvoiceUnchecked()
    {
        var disabledCompany = new Company(_companyId, "Disabled Manual Co") { EnableLhdnInvoice = false };
        _companyRepo.GetAsync(_companyId).Returns(Task.FromResult(disabledCompany));

        var exDisabled = await Should.ThrowAsync<Volo.Abp.BusinessException>(() => _appService.SubmitAsync(new SubmitEInvoiceDto
        {
            CompanyId = _companyId,
            SourceDocumentType = "SalesInvoice",
            SourceDocumentId = _invoiceId,
            IsExplicitManualSubmission = true,
        }));
        exDisabled.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (exDisabled.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("not enabled in settings");

        var enabledCompany = new Company(_companyId, "Enabled Manual Co") { EnableLhdnInvoice = true };
        var uncheckedInvoice = new SalesInvoice(_invoiceId, _companyId, _customerId, "SINV-MAN-1", DateTime.UtcNow)
        {
            IsSubmitToLhdn = false,
        };
        _companyRepo.GetAsync(_companyId).Returns(Task.FromResult(enabledCompany));
        _salesInvoiceRepo.GetAsync(_invoiceId, includeDetails: true).Returns(Task.FromResult(uncheckedInvoice));

        var exUnchecked = await Should.ThrowAsync<Volo.Abp.BusinessException>(() => _appService.SubmitAsync(new SubmitEInvoiceDto
        {
            CompanyId = _companyId,
            SourceDocumentType = "SalesInvoice",
            SourceDocumentId = _invoiceId,
            IsExplicitManualSubmission = true,
        }));
        exUnchecked.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (exUnchecked.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("not marked for submission");
    }

    [Fact]
    public async Task BatchSubmitAsync_WhenLhdnRejectsSubmission_CountsAsFailedWithReason()
    {
        var company = new Company(_companyId, "Batch Reject Co")
        {
            EnableLhdnInvoice = true,
            TaxId = "C1234567890",
            MsicCode = "62010",
            RegistrationNumber = "202001012345",
            Country = "MYS",
        };
        var customer = new Customer(_customerId, _companyId, "Buyer Sdn Bhd")
        {
            Tin = "C9876543210",
            RegistrationNumber = "202101012345",
            Country = "MYS",
        };
        var docId = Guid.NewGuid();
        var invoice = new SalesInvoice(docId, _companyId, _customerId, "SINV-REJ-001", DateTime.UtcNow)
        {
            IsSubmitToLhdn = true,
            CurrencyCode = "MYR",
            ExchangeRate = 1m,
            BuyerTin = "C9876543210",
        };
        invoice.AddItem(Guid.NewGuid(), "Consulting", 1m, 100m, 0m);
        invoice.Submit();

        _companyRepo.GetAsync(_companyId).Returns(Task.FromResult(company));
        _customerRepo.GetAsync(_customerId).Returns(Task.FromResult(customer));
        _customerRepo.FindAsync(_customerId).Returns(Task.FromResult<Customer?>(customer));
        _salesInvoiceRepo.FindAsync(docId).Returns(Task.FromResult<SalesInvoice?>(invoice));
        _salesInvoiceRepo.GetAsync(docId).Returns(Task.FromResult(invoice));
        _salesInvoiceRepo.GetAsync(docId, includeDetails: true).Returns(Task.FromResult(invoice));
        _settingProvider.GetOrNullAsync("EInvoice.Environment").Returns(Task.FromResult<string?>("Sandbox"));
        _settingProvider.GetOrNullAsync("EInvoice.AccessToken").Returns(Task.FromResult<string?>("test-token"));
        _settingProvider.GetOrNullAsync("EInvoice.DocumentVersion").Returns(Task.FromResult<string?>("1.0"));
        _lhdnApiClient.SubmitDocumentAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<LhdnEnvironment>())
            .Returns(Task.FromResult(new LhdnSubmissionResponse
            {
                IsSuccess = false,
                StatusCode = 400,
                ErrorMessage = "CF321: Buyer TIN validation failed",
                RawJson = "{\"rejectedDocuments\":[{\"error\":{\"message\":\"Buyer TIN validation failed\"}}]}",
            }));

        var result = await _appService.BatchSubmitAsync(new BatchSubmitEInvoiceDto
        {
            CompanyId = _companyId,
            SourceDocumentType = "SalesInvoice",
            DocumentIds = new List<Guid> { docId },
        });

        result.SucceededCount.ShouldBe(0);
        result.FailedCount.ShouldBe(1);
        result.Results[0].Success.ShouldBeFalse();
        result.Results[0].Status.ShouldBe("Invalid");
        result.Results[0].ErrorMessage.ShouldBe("CF321: Buyer TIN validation failed");
    }
}
