using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.EInvoice;
using MyERP.EInvoice.BackgroundJobs;
using MyERP.EInvoice.Entities;
using MyERP.EInvoice.Services;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.MultiTenancy;
using Volo.Abp.ObjectMapping;
using Volo.Abp.SettingManagement;
using Volo.Abp.Settings;
using Volo.Abp.Users;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext &amp; MyInvois parity tests (Batch 215):
/// - LhdnPendingStatusSyncJob reuses valid cached LHDN OAuth token and persists newly fetched tokens via ISettingManager
/// - PaymentRequestAppService.PayAsync pays into the BankAccount named on the PaymentRequest when configured (ERPNext PR #72137)
/// - PaymentOrderAppService.MakePaymentRecordsAsync skips Paid/Cancelled PaymentRequests and caps partial ones to OutstandingAmount (ERPNext PR #72137)
/// </summary>
public class UpstreamBatch215ParityTests
{
    [Fact]
    public async Task LhdnPendingStatusSyncJob_ReusesCachedValidToken_AndPersistsFetchedToken()
    {
        var companyId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();

        var sub = new EInvoiceSubmission(Guid.NewGuid(), companyId, "SalesInvoice", invoiceId)
        {
            SubmissionUid = "SUB-215-01",
            Status = "Pending",
        };

        var subRepo = Substitute.For<IRepository<EInvoiceSubmission, Guid>>();
        subRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { sub }.AsQueryable()));
        subRepo.GetAsync(sub.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(sub);
        subRepo.UpdateAsync(Arg.Any<EInvoiceSubmission>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<EInvoiceSubmission>()));

        var logRepo = Substitute.For<IRepository<LhdnSuccessLog, Guid>>();
        var lhdnClient = Substitute.For<ILhdnApiClient>();
        lhdnClient.GetAccessTokenAsync("cid", "csec", LhdnEnvironment.Sandbox)
            .Returns(Task.FromResult("fresh-token-215"));
        lhdnClient.GetDocumentStatusAsync(Arg.Any<string>(), "SUB-215-01", LhdnEnvironment.Sandbox)
            .Returns(Task.FromResult(new LhdnStatusResponse
            {
                IsSuccess = true,
                Status = "Valid",
                DocumentUuid = "UUID-215",
                LongId = "LONG-215",
            }));

        var eInvoiceService = new EInvoiceService(lhdnClient, subRepo, logRepo);

        // Case 1: valid cached token -> must reuse it without calling GetAccessTokenAsync
        var cachedSettings = Substitute.For<ISettingProvider>();
        cachedSettings.GetOrNullAsync("EInvoice.ClientId").Returns("cid");
        cachedSettings.GetOrNullAsync("EInvoice.ClientSecret").Returns("csec");
        cachedSettings.GetOrNullAsync("EInvoice.Environment").Returns("Sandbox");
        cachedSettings.GetOrNullAsync("EInvoice.AccessToken").Returns("cached-token-215");
        cachedSettings.GetOrNullAsync("EInvoice.TokenExpiresAt").Returns(DateTime.UtcNow.AddMinutes(30).ToString("O"));

        var settingManager = Substitute.For<ISettingManager>();
        var jobCached = new LhdnPendingStatusSyncJob(
            subRepo, eInvoiceService, lhdnClient, cachedSettings,
            NullLogger<LhdnPendingStatusSyncJob>.Instance, null, null, settingManager);

        await jobCached.ExecuteAsync(new LhdnPendingStatusSyncJobArgs { CompanyId = companyId });

        await lhdnClient.DidNotReceive().GetAccessTokenAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<LhdnEnvironment>());
        await lhdnClient.Received(1).GetDocumentStatusAsync("cached-token-215", "SUB-215-01", LhdnEnvironment.Sandbox);

        // Case 2: expired cached token -> fetches fresh token and persists token + expiry via ISettingManager
        sub.Status = "Pending";
        var expiredSettings = Substitute.For<ISettingProvider>();
        expiredSettings.GetOrNullAsync("EInvoice.ClientId").Returns("cid");
        expiredSettings.GetOrNullAsync("EInvoice.ClientSecret").Returns("csec");
        expiredSettings.GetOrNullAsync("EInvoice.Environment").Returns("Sandbox");
        expiredSettings.GetOrNullAsync("EInvoice.AccessToken").Returns("stale-token");
        expiredSettings.GetOrNullAsync("EInvoice.TokenExpiresAt").Returns(DateTime.UtcNow.AddMinutes(-5).ToString("O"));

        var jobExpired = new LhdnPendingStatusSyncJob(
            subRepo, eInvoiceService, lhdnClient, expiredSettings,
            NullLogger<LhdnPendingStatusSyncJob>.Instance, null, null, settingManager);

        await jobExpired.ExecuteAsync(new LhdnPendingStatusSyncJobArgs { CompanyId = companyId });

        await lhdnClient.Received(1).GetAccessTokenAsync("cid", "csec", LhdnEnvironment.Sandbox);
        await settingManager.Received(1).SetAsync(
            Arg.Is("EInvoice.AccessToken"),
            Arg.Is("fresh-token-215"),
            Arg.Is("G"),
            Arg.Is((string?)null),
            Arg.Is(false));
        await settingManager.Received(1).SetAsync(
            Arg.Is("EInvoice.TokenExpiresAt"),
            Arg.Is<string>(s => !string.IsNullOrWhiteSpace(s)),
            Arg.Is("G"),
            Arg.Is((string?)null),
            Arg.Is(false));
    }

    [Fact]
    public async Task PaymentRequestAppService_PayAsync_UsesNamedBankAccountOverCompanyDefault_Pr72137()
    {
        var companyId = Guid.NewGuid();
        var defaultBankGlId = Guid.NewGuid();
        var namedBankGlId = Guid.NewGuid();
        var receivableGlId = Guid.NewGuid();
        var namedBankAccountId = Guid.NewGuid();
        var customerId = Guid.NewGuid();

        var company = new Company(companyId, "PR Bank Co")
        {
            CurrencyCode = "MYR",
            DefaultBankAccountId = defaultBankGlId,
            DefaultReceivableAccountId = receivableGlId,
        };

        var namedBankAccount = new BankAccount(namedBankAccountId, companyId, "Maybank Collections", namedBankGlId, "Maybank")
        {
            IsCompanyAccount = true,
        };

        var pr = new PaymentRequest(
            Guid.NewGuid(), companyId, "SalesInvoice", Guid.NewGuid(), customerId, "Customer", 250m)
        {
            PaymentRequestType = "Inward",
            Currency = "MYR",
            BankAccountId = namedBankAccountId,
        };
        pr.Submit();

        var prRepo = Substitute.For<IRepository<PaymentRequest, Guid>>();
        prRepo.GetAsync(pr.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(pr);
        prRepo.UpdateAsync(Arg.Any<PaymentRequest>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<PaymentRequest>()));

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);

        var bankAccountRepo = Substitute.For<IRepository<BankAccount, Guid>>();
        bankAccountRepo.FindAsync(namedBankAccountId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(namedBankAccount);

        CreatePaymentEntryDto? capturedInput = null;
        var peService = Substitute.For<IPaymentEntryAppService>();
        peService.CreateAsync(Arg.Do<CreatePaymentEntryDto>(x => capturedInput = x))
            .Returns(Task.FromResult(new PaymentEntryDto { Id = Guid.NewGuid(), PaymentNumber = "PE-215" }));
        peService.SubmitAsync(Arg.Any<Guid>()).Returns(Task.FromResult(new PaymentEntryDto()));
        peService.PostAsync(Arg.Any<Guid>()).Returns(Task.FromResult(new PaymentEntryDto()));

        var logRepo = Substitute.For<IRepository<DocumentActivityLog, Guid>>();
        logRepo.InsertAsync(Arg.Any<DocumentActivityLog>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<DocumentActivityLog>()));

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var mapper = Substitute.For<IObjectMapper>();
        mapper.Map<PaymentRequest, PaymentRequestDto>(Arg.Any<PaymentRequest>())
            .Returns(new PaymentRequestDto { Id = pr.Id });

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IRepository<Company, Guid>>().Returns(companyRepo);
        lazy.LazyGetService<IRepository<BankAccount, Guid>>().Returns(bankAccountRepo);
        lazy.LazyGetRequiredService<IPaymentEntryAppService>().Returns(peService);
        lazy.LazyGetRequiredService<IRepository<DocumentActivityLog, Guid>>().Returns(logRepo);
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentUser>().Returns(Substitute.For<ICurrentUser>());
        lazy.LazyGetRequiredService<ICurrentTenant>().Returns(Substitute.For<ICurrentTenant>());
        lazy.LazyGetRequiredService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetService<IObjectMapper>(Arg.Any<Func<IServiceProvider, object>>()).Returns(mapper);

        var svc = new PaymentRequestAppService(prRepo) { LazyServiceProvider = lazy };
        await svc.PayAsync(pr.Id);

        capturedInput.ShouldNotBeNull();
        capturedInput!.PaidToAccountId.ShouldBe(namedBankGlId);
        capturedInput.PaidFromAccountId.ShouldBe(receivableGlId);
    }

    [Fact]
    public async Task PaymentOrderAppService_MakePaymentRecordsAsync_PaysOnlyStillOwedAndSkipsPaidRequests_Pr72137()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var payableGlId = Guid.NewGuid();
        var bankGlId = Guid.NewGuid();
        var bankAcctId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 12, 15, 0, 0, 0, DateTimeKind.Utc);

        var supplier = new Supplier(supplierId, companyId, "Supplier 215")
        {
            DefaultPayableAccountId = payableGlId,
        };
        var bankAccount = new BankAccount(bankAcctId, companyId, "Company Bank", bankGlId, "Maybank")
        {
            IsCompanyAccount = true,
        };
        var fy = new FiscalYear(Guid.NewGuid(), companyId, "FY2026", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31));

        // PR 1: already Paid elsewhere -> must be skipped
        var paidPr = new PaymentRequest(Guid.NewGuid(), companyId, "PurchaseInvoice", Guid.NewGuid(), supplierId, "Supplier", 500m);
        paidPr.Submit();
        paidPr.OutstandingAmount = 0m;
        paidPr.MarkPaid(Guid.NewGuid());

        // PR 2: partially paid elsewhere (500 ordered, only 180 still owed) -> must pay only 180
        var partialPr = new PaymentRequest(Guid.NewGuid(), companyId, "PurchaseInvoice", Guid.NewGuid(), supplierId, "Supplier", 500m);
        partialPr.Submit();
        partialPr.OutstandingAmount = 180m;

        var order = new PaymentOrder(Guid.NewGuid(), companyId, PaymentOrderType.PaymentRequest, postingDate, bankAcctId)
        {
            OrderNumber = "PMO-215",
        };
        order.AddReference("PaymentRequest", paidPr.Id, 500m, supplierId, "Bank Transfer", bankAcctId, "REF-PAID");
        order.AddReference("PaymentRequest", partialPr.Id, 500m, supplierId, "Bank Transfer", bankAcctId, "REF-PARTIAL");
        order.Submit();

        var orderRepo = Substitute.For<IRepository<PaymentOrder, Guid>>();
        orderRepo.WithDetailsAsync().Returns(Task.FromResult(new[] { order }.AsQueryable()));

        var supplierRepo = Substitute.For<IRepository<Supplier, Guid>>();
        supplierRepo.GetAsync(supplierId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(supplier);

        var bankRepo = Substitute.For<IRepository<BankAccount, Guid>>();
        bankRepo.GetAsync(bankAcctId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(bankAccount);

        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { fy }.AsQueryable()));

        JournalEntry? insertedJe = null;
        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.WithDetailsAsync(Arg.Any<Expression<Func<JournalEntry, object>>[]>())
            .Returns(Task.FromResult(Array.Empty<JournalEntry>().AsQueryable()));
        jeRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<JournalEntry>().AsQueryable()));
        jeRepo.InsertAsync(Arg.Do<JournalEntry>(j => insertedJe = j), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<JournalEntry>()));

        var prRepo = Substitute.For<IRepository<PaymentRequest, Guid>>();
        prRepo.FindAsync(paidPr.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(paidPr);
        prRepo.FindAsync(partialPr.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(partialPr);

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<IGuidGenerator>()).Returns(guidGen);
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<Func<IServiceProvider, object>>()).Returns(guidGen);

        var svc = new PaymentOrderAppService(
            orderRepo,
            supplierRepo,
            bankRepo,
            fyRepo,
            jeRepo,
            prRepo,
            Substitute.For<IRepository<PaymentEntry, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>())
        { LazyServiceProvider = lazy };

        var jeId = await svc.MakePaymentRecordsAsync(order.Id, new MakePaymentRecordsDto { SupplierId = supplierId });

        jeId.ShouldNotBe(Guid.Empty);
        insertedJe.ShouldNotBeNull();
        insertedJe!.TotalDebit.ShouldBe(180m);
        insertedJe.TotalCredit.ShouldBe(180m);
        insertedJe.Lines.Count.ShouldBe(2);

        // MakePaymentRecordsAsync now settles partialPr automatically (Paid, OutstandingAmount = 0)
        partialPr.Status.ShouldBe(PaymentRequestStatus.Paid);
        partialPr.OutstandingAmount.ShouldBe(0m);

        // When all remaining PRs are Paid -> throws ValidationFailed instead of creating 0-amount JE
        var ex = await Should.ThrowAsync<BusinessException>(() =>
            svc.MakePaymentRecordsAsync(order.Id, new MakePaymentRecordsDto { SupplierId = supplierId }));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
    }
}
