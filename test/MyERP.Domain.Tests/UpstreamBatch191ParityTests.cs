using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core.Entities;
using MyERP.EInvoice;
using MyERP.EInvoice.Services;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.MultiTenancy;
using Volo.Abp.SettingManagement;
using Volo.Abp.Settings;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext &amp; MyInvois parity tests (Batch 191):
/// - BankReconciliationAppService rejects group/foreign GL accounts, foreign bank accounts, and group/foreign cost centers
/// - AccountingDimensionAppService.CreateFilterAsync rejects group and foreign-company GL accounts
/// - BatchAppService.SplitBatchAsync &amp; MoveBatchAsync reject group warehouses
/// - BankAccountBalanceAppService.GetListAsync rejects inverted FromDate &gt; ToDate
/// - EInvoiceSettingsAppService.SearchTaxpayerAsync validates blank inputs, auto-refreshes expired tokens, and retries once on HTTP 401/500
/// </summary>
public class UpstreamBatch191ParityTests
{
    private static IAbpLazyServiceProvider CreateBaseLazyProvider()
    {
        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var tenant = Substitute.For<ICurrentTenant>();

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<Func<IServiceProvider, object>>()).Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentTenant>().Returns(tenant);
        lazy.LazyGetService<ICurrentTenant>(Arg.Any<Func<IServiceProvider, object>>()).Returns(tenant);
        return lazy;
    }

    private static BankReconciliationAppService CreateBankReconciliationService(
        IRepository<BankTransaction, Guid> txRepo,
        IRepository<BankAccount, Guid> bankAccountRepo,
        IRepository<Account, Guid>? accountRepo = null,
        IRepository<CostCenter, Guid>? costCenterRepo = null)
    {
        var lazy = CreateBaseLazyProvider();
        if (accountRepo != null)
        {
            lazy.LazyGetService<IRepository<Account, Guid>>().Returns(accountRepo);
            lazy.LazyGetRequiredService<IRepository<Account, Guid>>().Returns(accountRepo);
        }
        if (costCenterRepo != null)
        {
            lazy.LazyGetService<IRepository<CostCenter, Guid>>().Returns(costCenterRepo);
            lazy.LazyGetRequiredService<IRepository<CostCenter, Guid>>().Returns(costCenterRepo);
        }

        return new BankReconciliationAppService(
            txRepo,
            Substitute.For<IRepository<PaymentEntry, Guid>>(),
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            bankAccountRepo,
            null!,
            null!)
        {
            LazyServiceProvider = lazy,
        };
    }

    [Fact]
    public async Task BankReconciliation_CreatePaymentEntry_RejectsGroupPartyAccount()
    {
        var companyId = Guid.NewGuid();
        var txId = Guid.NewGuid();
        var bankAccountId = Guid.NewGuid();
        var bankGlId = Guid.NewGuid();
        var groupPartyAccountId = Guid.NewGuid();

        var tx = new BankTransaction(txId, companyId, bankAccountId, new DateTime(2026, 6, 15), "Receipt", 500m) { Deposit = 500m };
        var bankAccount = new BankAccount(bankAccountId, companyId, "Main Bank", bankGlId, "Maybank");
        var bankGl = new Account(bankGlId, companyId, "1110", "Maybank", AccountType.Asset);
        var groupParty = new Account(groupPartyAccountId, companyId, "1200", "Receivables Group", AccountType.Asset) { IsGroup = true };

        var txRepo = Substitute.For<IRepository<BankTransaction, Guid>>();
        txRepo.GetAsync(txId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(tx);
        var baRepo = Substitute.For<IRepository<BankAccount, Guid>>();
        baRepo.FindAsync(bankAccountId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(bankAccount);
        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.FindAsync(bankGlId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(bankGl);
        accountRepo.FindAsync(groupPartyAccountId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(groupParty);

        var service = CreateBankReconciliationService(txRepo, baRepo, accountRepo);

        var ex = await Should.ThrowAsync<BusinessException>(() => service.CreatePaymentEntryFromTransactionAsync(
            new CreatePEFromTransactionDto
            {
                BankTransactionId = txId,
                CompanyId = companyId,
                BankAccountId = bankAccountId,
                PartyAccountId = groupPartyAccountId,
                PartyType = "Customer",
                PartyId = Guid.NewGuid(),
            }));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.AccountIsGroup);
    }

    [Fact]
    public async Task BankReconciliation_CreatePaymentEntry_RejectsForeignCompanyBankAccount()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var txId = Guid.NewGuid();
        var bankAccountId = Guid.NewGuid();

        var tx = new BankTransaction(txId, companyB, bankAccountId, new DateTime(2026, 6, 15), "Receipt", 500m) { Deposit = 500m };
        var foreignBankAccount = new BankAccount(bankAccountId, companyB, "Foreign Bank", Guid.NewGuid(), "CIMB");

        var txRepo = Substitute.For<IRepository<BankTransaction, Guid>>();
        txRepo.GetAsync(txId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(tx);
        var baRepo = Substitute.For<IRepository<BankAccount, Guid>>();
        baRepo.FindAsync(bankAccountId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignBankAccount);

        var service = CreateBankReconciliationService(txRepo, baRepo);

        var ex = await Should.ThrowAsync<BusinessException>(() => service.CreatePaymentEntryFromTransactionAsync(
            new CreatePEFromTransactionDto
            {
                BankTransactionId = txId,
                CompanyId = companyA,
                BankAccountId = bankAccountId,
                PartyAccountId = Guid.NewGuid(),
            }));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }

    [Fact]
    public async Task BankReconciliation_CreateJournalEntry_RejectsGroupSecondAccountAndGroupCostCenter()
    {
        var companyId = Guid.NewGuid();
        var txId = Guid.NewGuid();
        var bankAccountId = Guid.NewGuid();
        var bankGlId = Guid.NewGuid();
        var groupExpenseId = Guid.NewGuid();
        var leafExpenseId = Guid.NewGuid();
        var groupCcId = Guid.NewGuid();

        var tx = new BankTransaction(txId, companyId, bankAccountId, new DateTime(2026, 6, 15), "Bank Fee", -50m) { Withdrawal = 50m };
        var bankAccount = new BankAccount(bankAccountId, companyId, "Main Bank", bankGlId, "Maybank");
        var bankGl = new Account(bankGlId, companyId, "1110", "Maybank", AccountType.Asset);
        var groupExpense = new Account(groupExpenseId, companyId, "5000", "Expenses Group", AccountType.Expense) { IsGroup = true };
        var leafExpense = new Account(leafExpenseId, companyId, "5110", "Bank Charges", AccountType.Expense);
        var groupCc = new CostCenter(groupCcId, companyId, "All Cost Centers", isGroup: true);

        var txRepo = Substitute.For<IRepository<BankTransaction, Guid>>();
        txRepo.GetAsync(txId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(tx);
        var baRepo = Substitute.For<IRepository<BankAccount, Guid>>();
        baRepo.GetAsync(bankAccountId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(bankAccount);
        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.FindAsync(bankGlId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(bankGl);
        accountRepo.FindAsync(groupExpenseId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(groupExpense);
        accountRepo.FindAsync(leafExpenseId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(leafExpense);
        var ccRepo = Substitute.For<IRepository<CostCenter, Guid>>();
        ccRepo.FindAsync(groupCcId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(groupCc);

        var service = CreateBankReconciliationService(txRepo, baRepo, accountRepo, ccRepo);

        var exAcct = await Should.ThrowAsync<BusinessException>(() => service.CreateJournalEntryFromTransactionAsync(
            new CreateJEFromTransactionDto
            {
                BankTransactionId = txId,
                CompanyId = companyId,
                SecondAccountId = groupExpenseId,
            }));
        exAcct.Code.ShouldBe(MyERPDomainErrorCodes.AccountIsGroup);

        var exCc = await Should.ThrowAsync<BusinessException>(() => service.CreateJournalEntryFromTransactionAsync(
            new CreateJEFromTransactionDto
            {
                BankTransactionId = txId,
                CompanyId = companyId,
                SecondAccountId = leafExpenseId,
                CostCenterId = groupCcId,
            }));
        exCc.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (exCc.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("cannot be a group");
    }

    [Fact]
    public async Task AccountingDimensionFilter_CreateFilter_RejectsGroupAndForeignAccount()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var groupAcctId = Guid.NewGuid();
        var foreignAcctId = Guid.NewGuid();

        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.FindAsync(groupAcctId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new Account(groupAcctId, companyA, "4000", "Income Group", AccountType.Revenue) { IsGroup = true });
        accountRepo.FindAsync(foreignAcctId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new Account(foreignAcctId, companyB, "4100", "Foreign Sales", AccountType.Revenue));

        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetService<IRepository<Account, Guid>>().Returns(accountRepo);

        var service = new AccountingDimensionAppService(
            Substitute.For<IRepository<AccountingDimension, Guid>>(),
            Substitute.For<IRepository<AccountingDimensionFilter, Guid>>(),
            null!)
        {
            LazyServiceProvider = lazy,
        };

        var exGroup = await Should.ThrowAsync<BusinessException>(() => service.CreateFilterAsync(new CreateDimensionFilterDto
        {
            AccountingDimensionId = Guid.NewGuid(),
            AccountId = groupAcctId,
            CompanyId = companyA,
            IsAllowList = true,
        }));
        exGroup.Code.ShouldBe(MyERPDomainErrorCodes.AccountIsGroup);

        var exForeign = await Should.ThrowAsync<BusinessException>(() => service.CreateFilterAsync(new CreateDimensionFilterDto
        {
            AccountingDimensionId = Guid.NewGuid(),
            AccountId = foreignAcctId,
            CompanyId = companyA,
            IsAllowList = true,
        }));
        exForeign.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }

    [Fact]
    public async Task BatchAppService_SplitAndMove_RejectGroupWarehouses()
    {
        var companyId = Guid.NewGuid();
        var batchId = Guid.NewGuid();
        var groupWhId = Guid.NewGuid();
        var leafWhId = Guid.NewGuid();

        var batch = new Batch(batchId, Guid.NewGuid(), "BATCH-001");
        var groupWh = new Warehouse(groupWhId, companyId, "All Warehouses") { IsGroup = true };
        var leafWh = new Warehouse(leafWhId, companyId, "Main Store") { IsGroup = false };

        var batchRepo = Substitute.For<IRepository<Batch, Guid>>();
        batchRepo.GetAsync(batchId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(batch);
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetAsync(groupWhId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(groupWh);
        whRepo.GetAsync(leafWhId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(leafWh);

        var service = new BatchAppService(
            batchRepo,
            Substitute.For<IRepository<StockLedgerEntry, Guid>>(),
            whRepo,
            Substitute.For<IStockEntryAppService>());

        var exSplit = await Should.ThrowAsync<BusinessException>(() => service.SplitBatchAsync(new SplitBatchDto
        {
            SourceBatchId = batchId,
            NewBatchNo = "BATCH-002",
            SplitQuantity = 5m,
            WarehouseId = groupWhId,
        }));
        exSplit.Code.ShouldBe(MyERPDomainErrorCodes.GroupWarehouseCannotReceiveStock);

        var exMoveTarget = await Should.ThrowAsync<BusinessException>(() => service.MoveBatchAsync(new MoveBatchDto
        {
            BatchId = batchId,
            Quantity = 5m,
            SourceWarehouseId = leafWhId,
            TargetWarehouseId = groupWhId,
        }));
        exMoveTarget.Code.ShouldBe(MyERPDomainErrorCodes.GroupWarehouseCannotReceiveStock);
    }

    [Fact]
    public async Task BankAccountBalance_GetList_RejectsInvertedDateRange()
    {
        var service = new BankAccountBalanceAppService(
            Substitute.For<IRepository<BankAccountBalance, Guid>>(),
            Substitute.For<IRepository<BankAccount, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>());

        var ex = await Should.ThrowAsync<BusinessException>(() => service.GetListAsync(new GetBankAccountBalanceListDto
        {
            FromDate = new DateTime(2026, 7, 10),
            ToDate = new DateTime(2026, 7, 1),
        }));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);
    }

    [Fact]
    public async Task EInvoiceSettings_SearchTaxpayer_ValidatesBlankInput_RefreshesExpiredToken_AndRetriesOn401()
    {
        var settingProvider = Substitute.For<ISettingProvider>();
        var settingManager = Substitute.For<ISettingManager>();
        var apiClient = Substitute.For<ILhdnApiClient>();

        var service = new EInvoiceSettingsAppService(settingProvider, settingManager, apiClient);

        // 1. Blank input rejected without calling LHDN API
        var blankResult = await service.SearchTaxpayerAsync("  ", "123456");
        blankResult.IsSuccess.ShouldBeFalse();
        blankResult.ErrorMessage.ShouldNotBeNullOrWhiteSpace();
        await apiClient.DidNotReceive().SearchTaxpayerAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<LhdnEnvironment>(), Arg.Any<string?>());

        // 2. Expired token auto-refreshes before calling SearchTaxpayerAsync
        settingProvider.GetOrNullAsync("EInvoice.Environment").Returns("Sandbox");
        settingProvider.GetOrNullAsync("EInvoice.AccessToken").Returns("expired-token");
        settingProvider.GetOrNullAsync("EInvoice.TokenExpiresAt").Returns(DateTime.UtcNow.AddMinutes(-10).ToString("O"));
        settingProvider.GetOrNullAsync("EInvoice.ClientId").Returns("client-id");
        settingProvider.GetOrNullAsync("EInvoice.ClientSecret").Returns("client-secret");
        apiClient.GetAccessTokenAsync("client-id", "client-secret", LhdnEnvironment.Sandbox).Returns("fresh-token-1");
        apiClient.SearchTaxpayerAsync("fresh-token-1", "BRN", "202001001234", LhdnEnvironment.Sandbox, null)
            .Returns(new LhdnTaxpayerSearchResponse { IsFound = true, Tin = "C9999999990", TaxpayerName = "Fresh Sdn Bhd", StatusCode = 200 });

        var refreshedRes = await service.SearchTaxpayerAsync(" BRN ", " 202001001234 ");
        refreshedRes.IsSuccess.ShouldBeTrue();
        refreshedRes.Tin.ShouldBe("C9999999990");
        await settingManager.Received(1).SetGlobalAsync("EInvoice.AccessToken", "fresh-token-1");

        // 3. HTTP 401 triggers one token refresh + retry
        settingProvider.GetOrNullAsync("EInvoice.AccessToken").Returns("stale-token");
        settingProvider.GetOrNullAsync("EInvoice.TokenExpiresAt").Returns(DateTime.UtcNow.AddMinutes(30).ToString("O"));
        apiClient.GetAccessTokenAsync("client-id", "client-secret", LhdnEnvironment.Sandbox).Returns("fresh-token-2");
        apiClient.SearchTaxpayerAsync("stale-token", "NRIC", "900101015555", LhdnEnvironment.Sandbox, null)
            .Returns(new LhdnTaxpayerSearchResponse { IsFound = false, StatusCode = 401 });
        apiClient.SearchTaxpayerAsync("fresh-token-2", "NRIC", "900101015555", LhdnEnvironment.Sandbox, null)
            .Returns(new LhdnTaxpayerSearchResponse { IsFound = true, Tin = "IG1234567890", TaxpayerName = "Ali Bin Abu", StatusCode = 200 });

        var retryRes = await service.SearchTaxpayerAsync("NRIC", "900101015555");
        retryRes.IsSuccess.ShouldBeTrue();
        retryRes.Tin.ShouldBe("IG1234567890");
        await apiClient.Received(1).SearchTaxpayerAsync("stale-token", "NRIC", "900101015555", LhdnEnvironment.Sandbox, null);
        await apiClient.Received(1).SearchTaxpayerAsync("fresh-token-2", "NRIC", "900101015555", LhdnEnvironment.Sandbox, null);
    }
}
