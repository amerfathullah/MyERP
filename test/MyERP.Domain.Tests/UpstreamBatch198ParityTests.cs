using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core.Entities;
using MyERP.EInvoice;
using MyERP.EInvoice.Entities;
using MyERP.EInvoice.Services;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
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
/// Upstream ERPNext &amp; MyInvois parity tests (Batch 198):
/// - EInvoiceSettingsAppService.ConnectAsync rejects blank access tokens without overwriting stored token/expiry
/// - EInvoiceAppService.CancelAsync rejects blank reason upfront before resolving/refreshing LHDN tokens
/// - BankAccountAppService.SetAsDefaultAsync preserves existing company default when target is disabled
/// - BankAccountAppService.UpdateAsync rejects cross-company payloads and DeleteAsync blocks deleting accounts with bank transactions
/// - WarehouseAccountAppService.SaveAsync rejects group warehouses
/// </summary>
public class UpstreamBatch198ParityTests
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

    [Fact]
    public async Task EInvoiceSettingsAppService_ConnectAsync_RejectsEmptyAccessTokenWithoutOverwritingSettings()
    {
        var settingProvider = Substitute.For<ISettingProvider>();
        settingProvider.GetOrNullAsync("EInvoice.ClientId").Returns("cid");
        settingProvider.GetOrNullAsync("EInvoice.ClientSecret").Returns("csec");
        settingProvider.GetOrNullAsync("EInvoice.Environment").Returns("Sandbox");

        var settingManager = Substitute.For<ISettingManager>();
        var apiClient = Substitute.For<ILhdnApiClient>();
        apiClient.GetAccessTokenAsync("cid", "csec", LhdnEnvironment.Sandbox).Returns("   ");

        var svc = new EInvoiceSettingsAppService(settingProvider, settingManager, apiClient);
        var result = await svc.ConnectAsync();

        result.IsSuccess.ShouldBeFalse();
        (result.ErrorMessage ?? string.Empty).ShouldContain("empty access token");
        await settingManager.DidNotReceive().SetAsync(
            Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>());
    }

    [Fact]
    public async Task EInvoiceAppService_CancelAsync_RejectsBlankReasonBeforeTokenResolution()
    {
        var settings = Substitute.For<ISettingProvider>();
        var apiClient = Substitute.For<ILhdnApiClient>();

        var service = new EInvoiceAppService(
            null!, null!, null!, null!, null!,
            new TaxpayerValidationService(apiClient, settings),
            Substitute.For<IRepository<EInvoiceSubmission, Guid>>(),
            Substitute.For<IRepository<EInvoiceConsolidation, Guid>>(),
            Substitute.For<IRepository<LhdnSuccessLog, Guid>>(),
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            Substitute.For<IRepository<Customer, Guid>>(),
            Substitute.For<IRepository<Supplier, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>(),
            settings)
        {
            LazyServiceProvider = CreateBaseLazyProvider(),
        };

        var ex = await Should.ThrowAsync<BusinessException>(() => service.CancelAsync(new CancelEInvoiceDto
        {
            SubmissionId = Guid.NewGuid(),
            Reason = "   ",
        }));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.EInvoiceValidationFailed);
        (ex.Data["reason"]?.ToString() ?? string.Empty).ShouldContain("Cancellation reason");
        await settings.DidNotReceive().GetOrNullAsync("EInvoice.AccessToken");
    }

    [Fact]
    public async Task BankAccountAppService_SetAsDefaultAsync_PreservesExistingDefaultWhenTargetDisabled()
    {
        var companyId = Guid.NewGuid();
        var existingDefaultId = Guid.NewGuid();
        var disabledId = Guid.NewGuid();

        var existingDefault = new BankAccount(existingDefaultId, companyId, "Maybank Main", Guid.NewGuid(), "Maybank");
        existingDefault.SetAsDefault();
        var disabledAccount = new BankAccount(disabledId, companyId, "Old CIMB", Guid.NewGuid(), "CIMB");
        disabledAccount.Disable();

        var repo = Substitute.For<IRepository<BankAccount, Guid>>();
        repo.GetAsync(disabledId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(disabledAccount);
        repo.GetQueryableAsync().Returns(Task.FromResult(new List<BankAccount> { existingDefault, disabledAccount }.AsQueryable()));

        var service = new BankAccountAppService(repo)
        {
            LazyServiceProvider = CreateBaseLazyProvider(),
        };

        var ex = await Should.ThrowAsync<BusinessException>(() => service.SetAsDefaultAsync(disabledId));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);
        existingDefault.IsDefault.ShouldBeTrue();
        await repo.DidNotReceive().UpdateAsync(existingDefault, Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task BankAccountAppService_UpdateRejectsCompanyMismatch_AndDeleteBlocksWhenTransactionsExist()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var bankAccountId = Guid.NewGuid();
        var glAccountId = Guid.NewGuid();

        var ba = new BankAccount(bankAccountId, companyA, "CIMB Ops", glAccountId, "CIMB");
        var repo = Substitute.For<IRepository<BankAccount, Guid>>();
        repo.GetAsync(bankAccountId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(ba);

        var btRepo = Substitute.For<IRepository<BankTransaction, Guid>>();
        var bt = new BankTransaction(Guid.NewGuid(), companyA, bankAccountId, new DateTime(2026, 6, 15), "Wire deposit", 500m);
        btRepo.GetQueryableAsync().Returns(Task.FromResult(new List<BankTransaction> { bt }.AsQueryable()));

        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetService<IRepository<BankTransaction, Guid>>().Returns(btRepo);

        var service = new BankAccountAppService(repo)
        {
            LazyServiceProvider = lazy,
        };

        var exCompany = await Should.ThrowAsync<BusinessException>(() => service.UpdateAsync(bankAccountId, new CreateUpdateBankAccountDto
        {
            CompanyId = companyB,
            AccountId = glAccountId,
            AccountName = "CIMB Ops",
            BankName = "CIMB",
        }));
        exCompany.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);

        var exDelete = await Should.ThrowAsync<BusinessException>(() => service.DeleteAsync(bankAccountId));
        exDelete.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (exDelete.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Bank Transactions");
        await repo.DidNotReceive().DeleteAsync(bankAccountId, Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task WarehouseAccountAppService_SaveAsync_RejectsGroupWarehouse()
    {
        var companyId = Guid.NewGuid();
        var groupWhId = Guid.NewGuid();
        var accountId = Guid.NewGuid();

        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.FindAsync(groupWhId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new Warehouse(groupWhId, companyId, "All Warehouses") { IsGroup = true });

        var service = new WarehouseAccountAppService(
            Substitute.For<IRepository<WarehouseAccount, Guid>>(),
            whRepo)
        {
            LazyServiceProvider = CreateBaseLazyProvider(),
        };

        var ex = await Should.ThrowAsync<BusinessException>(() => service.SaveAsync(new CreateWarehouseAccountDto
        {
            CompanyId = companyId,
            WarehouseId = groupWhId,
            AccountId = accountId,
        }));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Group warehouse");
    }
}
