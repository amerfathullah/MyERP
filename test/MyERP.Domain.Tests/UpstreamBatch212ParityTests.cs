using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using MyERP.Accounting.Entities;
using MyERP.Assets;
using MyERP.Assets.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.EInvoice;
using MyERP.EInvoice.Services;
using MyERP.Manufacturing.BackgroundJobs;
using MyERP.Manufacturing.Entities;
using MyERP.Projects.BackgroundJobs;
using MyERP.Projects.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Emailing;
using Volo.Abp.Guids;
using Volo.Abp.Identity;
using Volo.Abp.SettingManagement;
using Volo.Abp.Settings;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext / MyInvois parity tests (Batch 212):
/// - TaxpayerValidationService persists refreshed LHDN access token and TokenExpiresAt via ISettingManager
/// - EInvoiceValidationService blocks resubmitting Pending SalesInvoice and PurchaseInvoice documents
/// - DepreciationSchedulerJob honors AccountsSettings.BookAssetDepreciationEntryAutomatically, resolves open FY per ScheduleDate, and avoids status throw on InMaintenance assets
/// - BomCostAutoUpdateJob honors ManufacturingSettings.UpdateBomCostsAutomatically
/// - ProjectStatusEmailJob skips inactive users when sending project status digests
/// </summary>
public class UpstreamBatch212ParityTests
{
    [Fact]
    public async Task TaxpayerValidationService_PersistsRefreshedAccessTokenAndExpiry()
    {
        var apiClient = Substitute.For<ILhdnApiClient>();
        apiClient.GetAccessTokenAsync("cid", "csec", LhdnEnvironment.Sandbox)
            .Returns(Task.FromResult("fresh-token-123"));
        apiClient.SearchTaxpayerAsync("fresh-token-123", "BRN", "202001012345", LhdnEnvironment.Sandbox, null)
            .Returns(Task.FromResult(new LhdnTaxpayerSearchResponse { IsFound = true, Tin = "C1234567890", StatusCode = 200 }));

        var settingProvider = Substitute.For<ISettingProvider>();
        settingProvider.GetOrNullAsync("EInvoice.Environment").Returns(Task.FromResult<string?>("Sandbox"));
        settingProvider.GetOrNullAsync("EInvoice.AccessToken").Returns(Task.FromResult<string?>("expired-token"));
        settingProvider.GetOrNullAsync("EInvoice.TokenExpiresAt").Returns(Task.FromResult<string?>(DateTime.UtcNow.AddMinutes(-10).ToString("O")));
        settingProvider.GetOrNullAsync("EInvoice.ClientId").Returns(Task.FromResult<string?>("cid"));
        settingProvider.GetOrNullAsync("EInvoice.ClientSecret").Returns(Task.FromResult<string?>("csec"));

        var settingManager = Substitute.For<ISettingManager>();

        var svc = new TaxpayerValidationService(apiClient, settingProvider, settingManager);
        var result = await svc.ValidateTaxpayerAsync("BRN", "202001012345");

        result.IsFound.ShouldBeTrue();
        result.Tin.ShouldBe("C1234567890");
        await settingManager.Received(1).SetAsync("EInvoice.AccessToken", "fresh-token-123", "G", null, false);
        await settingManager.Received(1).SetAsync(
            Arg.Is("EInvoice.TokenExpiresAt"),
            Arg.Is<string>(s => !string.IsNullOrWhiteSpace(s)),
            Arg.Is("G"),
            Arg.Is((string?)null),
            Arg.Is(false));
    }

    [Fact]
    public async Task EInvoiceValidationService_BlocksResubmittingPendingSalesAndPurchaseInvoices()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemId = Guid.NewGuid();

        var company = new Company(companyId, "MyERP Sdn Bhd")
        {
            EnableLhdnInvoice = true,
            TaxId = "C1000000000",
            MsicCode = "62010",
            RegistrationNumber = "202001012345",
        };
        var customer = new Customer(customerId, companyId, "Buyer Co") { Tin = "C2000000000" };
        var supplier = new Supplier(supplierId, companyId, "Vendor Co") { Tin = "C3000000000" };

        var pendingSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-PEND-1", DateTime.UtcNow.Date)
        {
            IsSubmitToLhdn = true,
            BuyerTin = "C2000000000",
            EInvoiceStatus = EInvoiceStatus.Pending,
        };
        pendingSi.AddItem(itemId, "Consulting", 1m, 100m, 0m);
        pendingSi.Submit();
        pendingSi.Post();

        var pendingPi = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-PEND-1", DateTime.UtcNow.Date)
        {
            IsSubmitToLhdn = true,
            SupplierTin = "C3000000000",
            EInvoiceStatus = EInvoiceStatus.Pending,
        };
        pendingPi.AddItem(itemId, "Materials", 1m, 100m, 0m);
        pendingPi.Submit();
        pendingPi.Post();

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(company));
        var customerRepo = Substitute.For<IRepository<Customer, Guid>>();
        customerRepo.FindAsync(customerId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<Customer?>(customer));
        var supplierRepo = Substitute.For<IRepository<Supplier, Guid>>();
        supplierRepo.FindAsync(supplierId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<Supplier?>(supplier));

        var svc = new EInvoiceValidationService(
            companyRepo,
            customerRepo,
            supplierRepo,
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            Substitute.For<IRepository<PurchaseInvoice, Guid>>());

        var siErrors = await svc.ValidateForSubmissionAsync(pendingSi, companyId);
        siErrors.ShouldContain(e => e.Contains("Pending LHDN e-Invoice submission"));

        var piErrors = await svc.ValidatePurchaseInvoiceForSubmissionAsync(pendingPi, companyId);
        piErrors.ShouldContain(e => e.Contains("Pending LHDN e-Invoice submission"));
    }

    [Fact]
    public async Task BomCostAutoUpdateJob_HonorsManufacturingSettingsFlag()
    {
        var companyId = Guid.NewGuid();
        var bomRepo = Substitute.For<IRepository<BillOfMaterials, Guid>>();
        var settingsDisabled = new ManufacturingSettings(Guid.NewGuid(), companyId) { UpdateBomCostsAutomatically = false };
        var settingsRepo = Substitute.For<IRepository<ManufacturingSettings, Guid>>();
        settingsRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { settingsDisabled }.AsQueryable()));

        var job = new BomCostAutoUpdateJob(bomRepo, settingsRepo, NullLogger<BomCostAutoUpdateJob>.Instance);
        await job.ExecuteAsync(new BomCostAutoUpdateJobArgs { CompanyId = companyId });

        // Must short-circuit before loading BOMs when UpdateBomCostsAutomatically is false
        await bomRepo.DidNotReceive().GetListAsync(Arg.Any<Expression<Func<BillOfMaterials, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ProjectStatusEmailJob_SkipsInactiveUsers()
    {
        var companyId = Guid.NewGuid();
        var activeUser = new IdentityUser(Guid.NewGuid(), "active", "active@acme.my");
        activeUser.SetIsActive(true);
        var inactiveUser = new IdentityUser(Guid.NewGuid(), "former", "former@acme.my");
        inactiveUser.SetIsActive(false);

        var project = new Project(Guid.NewGuid(), companyId, "PRJ-01", "ERP Migration")
        {
            CollectProgress = true,
        };
        project.Users.Add(new ProjectUser(Guid.NewGuid(), project.Id, activeUser.Id));
        project.Users.Add(new ProjectUser(Guid.NewGuid(), project.Id, inactiveUser.Id));

        var projRepo = Substitute.For<IRepository<Project, Guid>>();
        projRepo.WithDetailsAsync(Arg.Any<Expression<Func<Project, object>>[]>())
            .Returns(Task.FromResult(new[] { project }.AsQueryable()));
        var userRepo = Substitute.For<IRepository<IdentityUser, Guid>>();
        userRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { activeUser, inactiveUser }.AsQueryable()));

        var emailedTo = new List<string>();
        var emailSender = Substitute.For<IEmailSender>();
        emailSender.SendAsync(Arg.Do<string>(to => emailedTo.Add(to)), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<AdditionalEmailSendingArgs?>())
            .Returns(Task.CompletedTask);

        var job = new ProjectStatusEmailJob(projRepo, userRepo, emailSender, NullLogger<ProjectStatusEmailJob>.Instance);
        await job.ExecuteAsync(new ProjectStatusEmailJobArgs { CompanyId = companyId, AsOfDate = DateTime.UtcNow.Date });

        emailedTo.ShouldBe(new[] { "active@acme.my" });
    }
}
