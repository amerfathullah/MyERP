using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.EInvoice;
using MyERP.EInvoice.BackgroundJobs;
using MyERP.EInvoice.Entities;
using MyERP.EInvoice.Services;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Emailing;
using Volo.Abp.Identity;
using Volo.Abp.SettingManagement;
using Volo.Abp.Settings;
using Xunit;

namespace MyERP.Domain.Tests.EInvoice;

public class LhdnWorkflowAndSyncParityTests
{
    [Fact]
    public async Task LhdnPendingStatusSyncJob_ReleasesConsolidatedChildren_WhenParentStatusBecomesCancelled()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();

        var parentInv = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "CONSOL-001", DateTime.UtcNow.Date)
        {
            IsConsolidated = true,
            EInvoiceStatus = EInvoiceStatus.Pending,
            LhdnUuid = "UUID-OLD",
            LhdnLongId = "LONG-OLD",
            QrCodeUrl = "https://preprod.myinvois.hasil.gov.my/UUID-OLD/share/LONG-OLD",
        };
        parentInv.AddItem(itemId, "Consolidated", 1m, 200m, 0m);
        parentInv.Submit();

        var childInv = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-CHILD-001", DateTime.UtcNow.Date)
        {
            ConsolidatedSalesInvoiceId = parentInv.Id,
            EInvoiceStatus = EInvoiceStatus.Pending,
            LhdnUuid = "UUID-OLD",
            LhdnLongId = "LONG-OLD",
            QrCodeUrl = "https://preprod.myinvois.hasil.gov.my/UUID-OLD/share/LONG-OLD",
            LhdnValidationDate = DateTime.UtcNow.AddHours(-1),
        };
        childInv.AddItem(itemId, "Retail", 1m, 200m, 0m);
        childInv.Submit();

        var sub = new EInvoiceSubmission(Guid.NewGuid(), companyId, "SalesInvoice", parentInv.Id)
        {
            SubmissionUid = "SUB-UID-1",
            DocumentUuid = "UUID-OLD",
            Status = "InProgress",
        };

        var subRepo = Substitute.For<IRepository<EInvoiceSubmission, Guid>>();
        subRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { sub }.AsQueryable()));
        subRepo.GetAsync(sub.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(sub);
        var logRepo = Substitute.For<IRepository<LhdnSuccessLog, Guid>>();

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.FindAsync(parentInv.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(parentInv);
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentInv, childInv }.AsQueryable()));

        var apiClient = Substitute.For<ILhdnApiClient>();
        apiClient.GetDocumentStatusAsync("tok", "SUB-UID-1", LhdnEnvironment.Sandbox)
            .Returns(new LhdnStatusResponse
            {
                IsSuccess = true,
                StatusCode = 200,
                Status = "Cancelled",
                DocumentUuid = "UUID-OLD",
                ErrorMessage = "Cancelled on MyInvois portal",
            });

        var settings = Substitute.For<ISettingProvider>();
        settings.GetOrNullAsync("EInvoice.ClientId").Returns("cid");
        settings.GetOrNullAsync("EInvoice.ClientSecret").Returns("sec");
        settings.GetOrNullAsync("EInvoice.Environment").Returns("Sandbox");
        settings.GetOrNullAsync("EInvoice.AccessToken").Returns("tok");
        settings.GetOrNullAsync("EInvoice.TokenExpiresAt").Returns(DateTime.UtcNow.AddMinutes(30).ToString("O"));

        var eiService = new EInvoiceService(apiClient, subRepo, logRepo);
        var job = new LhdnPendingStatusSyncJob(
            subRepo, eiService, apiClient, settings,
            NullLogger<LhdnPendingStatusSyncJob>.Instance, siRepo, null);

        await job.ExecuteAsync(new LhdnPendingStatusSyncJobArgs { CompanyId = companyId });

        parentInv.EInvoiceStatus.ShouldBe(EInvoiceStatus.Cancelled);
        childInv.EInvoiceStatus.ShouldBe(EInvoiceStatus.Cancelled);
        childInv.ConsolidatedSalesInvoiceId.ShouldBeNull();
        childInv.LhdnUuid.ShouldBeNull();
        childInv.LhdnLongId.ShouldBeNull();
        childInv.QrCodeUrl.ShouldBeNull();
        childInv.LhdnValidationDate.ShouldBeNull();
    }

    [Fact]
    public async Task LhdnConsolidationReminderJob_IncludesSubmittedAndReleasedInvoices_ExcludesActiveConsolidated()
    {
        var companyId = Guid.NewGuid();
        var custId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var asOf = new DateTime(2026, 12, 4, 0, 0, 0, DateTimeKind.Utc);
        var prevDate = new DateTime(2026, 11, 20, 0, 0, 0, DateTimeKind.Utc);

        // 1) Submitted (not Posted) B2C invoice -> must be included
        var submittedInv = new SalesInvoice(Guid.NewGuid(), companyId, custId, "SI-SUB-01", prevDate);
        submittedInv.AddItem(itemId, "Item A", 1m, 100m, 0m);
        submittedInv.Submit();

        // 2) Child previously linked to a Cancelled consolidated parent -> released, must be included
        var cancelledParent = new SalesInvoice(Guid.NewGuid(), companyId, custId, "CONSOL-CAN", prevDate)
        {
            IsConsolidated = true,
            EInvoiceStatus = EInvoiceStatus.Cancelled,
        };
        cancelledParent.AddItem(itemId, "Merged", 1m, 150m, 0m);
        cancelledParent.Submit();

        var releasedChild = new SalesInvoice(Guid.NewGuid(), companyId, custId, "SI-REL-01", prevDate)
        {
            EInvoiceStatus = EInvoiceStatus.Cancelled,
            ConsolidatedSalesInvoiceId = null,
        };
        releasedChild.AddItem(itemId, "Item B", 1m, 150m, 0m);
        releasedChild.Submit();
        releasedChild.Post();

        // 3) Child linked to an Active consolidated parent -> must be excluded
        var activeParent = new SalesInvoice(Guid.NewGuid(), companyId, custId, "CONSOL-ACT", prevDate)
        {
            IsConsolidated = true,
            EInvoiceStatus = EInvoiceStatus.Valid,
        };
        activeParent.AddItem(itemId, "Merged Active", 1m, 300m, 0m);
        activeParent.Submit();

        var activeChild = new SalesInvoice(Guid.NewGuid(), companyId, custId, "SI-ACT-01", prevDate);
        activeChild.AddItem(itemId, "Item C", 1m, 300m, 0m);
        activeChild.Submit();
        activeChild.Post();

        var allInvoices = new[] { submittedInv, cancelledParent, releasedChild, activeParent, activeChild };
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(allInvoices.AsQueryable()));

        var consLinks = new[]
        {
            new EInvoiceConsolidation(Guid.NewGuid(), companyId, cancelledParent.Id, releasedChild.Id),
            new EInvoiceConsolidation(Guid.NewGuid(), companyId, activeParent.Id, activeChild.Id),
        };
        var consRepo = Substitute.For<IRepository<EInvoiceConsolidation, Guid>>();
        consRepo.GetQueryableAsync().Returns(Task.FromResult(consLinks.AsQueryable()));

        var company = new Company(companyId, "Reminder Co") { EnableLhdnInvoice = true };
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.FindAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);

        var cust = new Customer(custId, companyId, "General Public");
        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { cust }.AsQueryable()));

        var finUser = new IdentityUser(Guid.NewGuid(), "fin", "fin@co.test");
        var userRepo = Substitute.For<IRepository<IdentityUser, Guid>>();
        userRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { finUser }.AsQueryable()));

        string? body = null;
        var emailSender = Substitute.For<IEmailSender>();
        emailSender.SendAsync("fin@co.test", Arg.Any<string>(), Arg.Do<string>(b => body = b), Arg.Any<bool>(), Arg.Any<AdditionalEmailSendingArgs?>())
            .Returns(Task.CompletedTask);

        var job = new LhdnConsolidationReminderJob(
            siRepo, consRepo, companyRepo, userRepo, custRepo, emailSender,
            NullLogger<LhdnConsolidationReminderJob>.Instance);

        await job.ExecuteAsync(new LhdnConsolidationReminderJobArgs { CompanyId = companyId, AsOfDate = asOf });

        body.ShouldNotBeNull();
        body!.ShouldContain("Unconsolidated B2C Invoices:</strong> 2");
        body.ShouldContain("MYR 250.00");
    }

    [Fact]
    public async Task EInvoiceSettingsAppService_SaveCredentialsAsync_ClearsCachedToken_WhenClientSecretChanges()
    {
        var settingProvider = Substitute.For<ISettingProvider>();
        settingProvider.GetOrNullAsync("EInvoice.ClientId").Returns("client-1");
        settingProvider.GetOrNullAsync("EInvoice.Environment").Returns("Sandbox");

        var settingManager = Substitute.For<ISettingManager>();
        var apiClient = Substitute.For<ILhdnApiClient>();

        var appService = new EInvoiceSettingsAppService(settingProvider, settingManager, apiClient);

        await appService.SaveCredentialsAsync(new SaveEInvoiceCredentialsDto
        {
            ClientId = "client-1",
            ClientSecret = "rotated-secret-2026",
            Environment = "Sandbox",
        });

        await settingManager.Received(1).SetGlobalAsync("EInvoice.ClientSecret", "rotated-secret-2026");
        await settingManager.Received(1).SetGlobalAsync("EInvoice.AccessToken", string.Empty);
        await settingManager.Received(1).SetGlobalAsync("EInvoice.TokenExpiresAt", string.Empty);
    }

    [Fact]
    public async Task EInvoiceAppService_SubmitConsolidatedAsync_RejectsPendingAndMergedChildInvoices()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();

        var company = new Company(companyId, "LHDN Co")
        {
            EnableLhdnInvoice = true,
            TaxId = "C1234567890",
            MsicCode = "62010",
            RegistrationNumber = "202001000001",
        };

        var pendingConsolidated = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "CONSOL-PEND", DateTime.UtcNow.Date)
        {
            IsConsolidated = true,
            EInvoiceStatus = EInvoiceStatus.Pending,
        };
        pendingConsolidated.AddItem(itemId, "Line", 1m, 100m, 0m);
        pendingConsolidated.Submit();

        var mergedChild = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-MERGED", DateTime.UtcNow.Date)
        {
            ConsolidatedSalesInvoiceId = pendingConsolidated.Id,
            EInvoiceStatus = EInvoiceStatus.NotSubmitted,
        };
        mergedChild.AddItem(itemId, "Line", 1m, 100m, 0m);
        mergedChild.Submit();

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetAsync(pendingConsolidated.Id, true, Arg.Any<CancellationToken>()).Returns(pendingConsolidated);
        siRepo.GetAsync(mergedChild.Id, true, Arg.Any<CancellationToken>()).Returns(mergedChild);

        var subRepo = Substitute.For<IRepository<EInvoiceSubmission, Guid>>();
        var logRepo = Substitute.For<IRepository<LhdnSuccessLog, Guid>>();
        var consRepo = Substitute.For<IRepository<EInvoiceConsolidation, Guid>>();
        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        var suppRepo = Substitute.For<IRepository<Supplier, Guid>>();
        var settingProvider = Substitute.For<ISettingProvider>();
        var apiClient = Substitute.For<ILhdnApiClient>();

        var appService = new EInvoiceAppService(
            new EInvoiceService(apiClient, subRepo, logRepo),
            new InvoiceDocumentBuilder(),
            new InvoiceDocumentSigner(),
            new EInvoiceValidationService(companyRepo, custRepo, suppRepo, siRepo, piRepo, consRepo),
            new EInvoiceConsolidationService(siRepo, consRepo, custRepo, Substitute.For<Volo.Abp.Guids.IGuidGenerator>(), new MyERP.EInvoice.SequentialDocumentNumberGenerator()),
            new TaxpayerValidationService(apiClient, settingProvider),
            subRepo, consRepo, logRepo, siRepo, piRepo, custRepo, suppRepo, companyRepo, settingProvider);

        var pendingEx = await Should.ThrowAsync<BusinessException>(() => appService.SubmitConsolidatedAsync(new SubmitEInvoiceDto
        {
            CompanyId = companyId,
            SourceDocumentType = "SalesInvoice",
            SourceDocumentId = pendingConsolidated.Id,
        }));
        pendingEx.Code.ShouldBe(MyERPDomainErrorCodes.EInvoiceValidationFailed);

        var mergedEx = await Should.ThrowAsync<BusinessException>(() => appService.SubmitConsolidatedAsync(new SubmitEInvoiceDto
        {
            CompanyId = companyId,
            SourceDocumentType = "SalesInvoice",
            SourceDocumentId = mergedChild.Id,
        }));
        mergedEx.Code.ShouldBe(MyERPDomainErrorCodes.EInvoiceValidationFailed);
    }
}
