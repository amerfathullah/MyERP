using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Purchasing.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 88:
/// - PaymentOrderAppService.CreateAsync validates referenced PaymentRequest is Initiated
///   and blocks references already included in another active PaymentOrder (ERPNext payment_order.py).
/// - PaymentOrderAppService.MakePaymentRecordsAsync requires Submitted status and blocks
///   duplicate Bank/Cash Journal Entries for the same (PaymentOrder, Supplier).
/// - PaymentOrderAppService.GetCandidatePaymentEntriesAsync returns FX PaymentEntry amounts
///   in company base currency.
/// </summary>
public class UpstreamBatch88ParityTests
{
    [Fact]
    public async Task PaymentOrderCreate_RejectsDraftPaymentRequestAndAlreadyOrderedReference()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var bankAccountId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        var bankAccount = new BankAccount(bankAccountId, companyId, "Main Bank", Guid.NewGuid(), "Maybank");
        var draftPr = new PaymentRequest(Guid.NewGuid(), companyId, "PurchaseOrder", Guid.NewGuid(), supplierId, "Supplier", 500m);
        var initiatedPr = new PaymentRequest(Guid.NewGuid(), companyId, "PurchaseOrder", Guid.NewGuid(), supplierId, "Supplier", 700m);
        initiatedPr.Submit();

        var existingOrder = new PaymentOrder(Guid.NewGuid(), companyId, PaymentOrderType.PaymentRequest, today, bankAccountId)
        {
            OrderNumber = "PMO-001",
        };
        existingOrder.AddReference("PaymentRequest", initiatedPr.Id, 700m, supplierId, "Bank Transfer", bankAccountId, "PR-INIT");
        existingOrder.Submit();

        var orderRepo = Substitute.For<IRepository<PaymentOrder, Guid>>();
        orderRepo.WithDetailsAsync().Returns(Task.FromResult(new[] { existingOrder }.AsQueryable()));
        var bankRepo = Substitute.For<IRepository<BankAccount, Guid>>();
        bankRepo.FindAsync(bankAccountId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<BankAccount?>(bankAccount));
        var prRepo = Substitute.For<IRepository<PaymentRequest, Guid>>();
        prRepo.FindAsync(draftPr.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<PaymentRequest?>(draftPr));
        prRepo.FindAsync(initiatedPr.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<PaymentRequest?>(initiatedPr));

        var svc = new PaymentOrderAppService(
            orderRepo,
            Substitute.For<IRepository<Supplier, Guid>>(),
            bankRepo,
            Substitute.For<IRepository<FiscalYear, Guid>>(),
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            prRepo,
            Substitute.For<IRepository<PaymentEntry, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>());

        // 1. Draft PaymentRequest rejected
        var draftEx = await Should.ThrowAsync<BusinessException>(() => svc.CreateAsync(new CreatePaymentOrderDto
        {
            CompanyId = companyId,
            PaymentOrderType = PaymentOrderType.PaymentRequest,
            PostingDate = today,
            CompanyBankAccountId = bankAccountId,
            References = new List<CreatePaymentOrderReferenceDto>
            {
                new() { ReferenceType = "PaymentRequest", ReferenceId = draftPr.Id, Amount = 500m, SupplierId = supplierId },
            },
        }));
        draftEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // 2. PaymentRequest already in another active PaymentOrder rejected
        var dupEx = await Should.ThrowAsync<BusinessException>(() => svc.CreateAsync(new CreatePaymentOrderDto
        {
            CompanyId = companyId,
            PaymentOrderType = PaymentOrderType.PaymentRequest,
            PostingDate = today,
            CompanyBankAccountId = bankAccountId,
            References = new List<CreatePaymentOrderReferenceDto>
            {
                new() { ReferenceType = "PaymentRequest", ReferenceId = initiatedPr.Id, Amount = 700m, SupplierId = supplierId },
            },
        }));
        dupEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        dupEx.Data["detail"]!.ToString()!.ShouldContain("PMO-001");
    }

    [Fact]
    public async Task PaymentOrderMakePaymentRecords_RequiresSubmittedStatusAndBlocksDuplicateSupplierJe()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var bankAccountId = Guid.NewGuid();
        var payableAccountId = Guid.NewGuid();
        var bankGlAccountId = Guid.NewGuid();
        var fyId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        var draftOrder = new PaymentOrder(Guid.NewGuid(), companyId, PaymentOrderType.PaymentRequest, today, bankAccountId)
        {
            OrderNumber = "PMO-DRAFT",
        };
        draftOrder.AddReference("PaymentRequest", Guid.NewGuid(), 400m, supplierId, "Bank Transfer", bankAccountId, "PR-1");

        var submittedOrder = new PaymentOrder(Guid.NewGuid(), companyId, PaymentOrderType.PaymentRequest, today, bankAccountId)
        {
            OrderNumber = "PMO-SUB",
        };
        submittedOrder.AddReference("PaymentRequest", Guid.NewGuid(), 400m, supplierId, "Bank Transfer", bankAccountId, "PR-2");
        submittedOrder.Submit();

        var existingJe = new JournalEntry(Guid.NewGuid(), companyId, fyId, today)
        {
            ReferenceType = "PaymentOrder",
            ReferenceId = submittedOrder.Id,
        };
        existingJe.AddLineWithParty(payableAccountId, 400m, true, supplierId, "Supplier", AccountSubType.AccountsPayable);
        existingJe.AddLine(bankGlAccountId, 400m, false);
        existingJe.Post();

        var orderRepo = Substitute.For<IRepository<PaymentOrder, Guid>>();
        orderRepo.WithDetailsAsync().Returns(Task.FromResult(new[] { draftOrder, submittedOrder }.AsQueryable()));
        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.WithDetailsAsync(Arg.Any<Expression<Func<JournalEntry, object>>[]>())
            .Returns(Task.FromResult(new[] { existingJe }.AsQueryable()));

        var svc = new PaymentOrderAppService(
            orderRepo,
            Substitute.For<IRepository<Supplier, Guid>>(),
            Substitute.For<IRepository<BankAccount, Guid>>(),
            Substitute.For<IRepository<FiscalYear, Guid>>(),
            jeRepo,
            Substitute.For<IRepository<PaymentRequest, Guid>>(),
            Substitute.For<IRepository<PaymentEntry, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>());

        // Draft order rejected
        var draftEx = await Should.ThrowAsync<BusinessException>(
            () => svc.MakePaymentRecordsAsync(draftOrder.Id, new MakePaymentRecordsDto { SupplierId = supplierId }));
        draftEx.Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);

        // Duplicate supplier JE on submitted order rejected
        var dupEx = await Should.ThrowAsync<BusinessException>(
            () => svc.MakePaymentRecordsAsync(submittedOrder.Id, new MakePaymentRecordsDto { SupplierId = supplierId }));
        dupEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        dupEx.Data["detail"]!.ToString()!.ShouldContain("PMO-SUB");
    }

    [Fact]
    public async Task PaymentOrderCandidates_ReturnsBaseCurrencyPaidAmountForFxPaymentEntry()
    {
        var companyId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        var usdPe = new PaymentEntry(
            Guid.NewGuid(), companyId, PaymentType.Pay, today, 100m, Guid.NewGuid(), Guid.NewGuid())
        {
            PaymentNumber = "PE-FX-88",
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
            SourceExchangeRate = 4.5m,
            TargetExchangeRate = 4.5m,
            ReceivedAmount = 100m,
        };
        usdPe.Submit();

        var orderRepo = Substitute.For<IRepository<PaymentOrder, Guid>>();
        orderRepo.WithDetailsAsync().Returns(Task.FromResult(Array.Empty<PaymentOrder>().AsQueryable()));
        var peRepo = Substitute.For<IRepository<PaymentEntry, Guid>>();
        peRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdPe }.AsQueryable()));

        var svc = new PaymentOrderAppService(
            orderRepo,
            Substitute.For<IRepository<Supplier, Guid>>(),
            Substitute.For<IRepository<BankAccount, Guid>>(),
            Substitute.For<IRepository<FiscalYear, Guid>>(),
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            Substitute.For<IRepository<PaymentRequest, Guid>>(),
            peRepo,
            Substitute.For<IDocumentNumberGenerator>());

        var candidates = await svc.GetCandidatePaymentEntriesAsync(companyId);

        candidates.ShouldHaveSingleItem();
        candidates[0].PaidAmount.ShouldBe(450m);
        candidates[0].ReceivedAmount.ShouldBe(450m);
    }
}
