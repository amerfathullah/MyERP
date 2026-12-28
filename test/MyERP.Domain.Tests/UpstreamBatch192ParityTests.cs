using System;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Assets;
using MyERP.Core.Entities;
using MyERP.EInvoice;
using MyERP.EInvoice.Services;
using MyERP.HumanResources.Entities;
using MyERP.Maintenance.DomainServices;
using MyERP.Maintenance.Entities;
using MyERP.Manufacturing;
using MyERP.Manufacturing.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using MyERP.Shared;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.SettingManagement;
using Volo.Abp.Settings;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext &amp; MyInvois parity tests (Batch 192):
/// - EInvoiceSettingsAppService validates ClientId/Environment/Base64 certificate and invalidates cached bearer token on Environment/ClientId switch
/// - MaintenanceScheduleAppService.CreateAsync &amp; MaintenanceScheduleGenerator.GenerateAsync reject EndDate &lt; StartDate
/// - ProcessDeferredAccountingAppService, CashierClosingAppService, and DowntimeEntryAppService reject inverted FromDate &gt; ToDate in GetListAsync
/// </summary>
public class UpstreamBatch192ParityTests
{
    [Fact]
    public async Task EInvoiceSettings_SaveCredentials_ValidatesInputs_AndClearsTokenOnEnvironmentOrClientIdChange()
    {
        var settingProvider = Substitute.For<ISettingProvider>();
        var settingManager = Substitute.For<ISettingManager>();
        var apiClient = Substitute.For<ILhdnApiClient>();

        settingProvider.GetOrNullAsync("EInvoice.ClientId").Returns("old-client");
        settingProvider.GetOrNullAsync("EInvoice.Environment").Returns("Sandbox");

        var service = new EInvoiceSettingsAppService(settingProvider, settingManager, apiClient);

        // Blank ClientId rejected
        var exBlank = await Should.ThrowAsync<BusinessException>(() => service.SaveCredentialsAsync(new SaveEInvoiceCredentialsDto
        {
            ClientId = "   ",
            Environment = "Sandbox",
        }));
        exBlank.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // Invalid Environment rejected
        var exEnv = await Should.ThrowAsync<BusinessException>(() => service.SaveCredentialsAsync(new SaveEInvoiceCredentialsDto
        {
            ClientId = "new-client",
            Environment = "Staging",
        }));
        exEnv.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // Switching Sandbox -> Production clears cached bearer token + expiry
        await service.SaveCredentialsAsync(new SaveEInvoiceCredentialsDto
        {
            ClientId = "old-client",
            ClientSecret = "prod-secret",
            Environment = "production",
        });

        await settingManager.Received(1).SetGlobalAsync("EInvoice.Environment", "Production");
        await settingManager.Received(1).SetGlobalAsync("EInvoice.AccessToken", string.Empty);
        await settingManager.Received(1).SetGlobalAsync("EInvoice.TokenExpiresAt", string.Empty);
    }

    [Fact]
    public async Task EInvoiceSettings_SaveCertificate_RejectsBlankOrInvalidBase64()
    {
        var settingProvider = Substitute.For<ISettingProvider>();
        var settingManager = Substitute.For<ISettingManager>();
        var apiClient = Substitute.For<ILhdnApiClient>();
        var service = new EInvoiceSettingsAppService(settingProvider, settingManager, apiClient);

        var exBlank = await Should.ThrowAsync<BusinessException>(() => service.SaveCertificateAsync(new SaveEInvoiceCertificateDto
        {
            CertificateBase64 = "   ",
        }));
        exBlank.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        var exBadBase64 = await Should.ThrowAsync<BusinessException>(() => service.SaveCertificateAsync(new SaveEInvoiceCertificateDto
        {
            CertificateBase64 = "not-valid-base64!!!",
        }));
        exBadBase64.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        var validBase64 = Convert.ToBase64String(new byte[] { 0x30, 0x82, 0x01, 0x02 });
        await service.SaveCertificateAsync(new SaveEInvoiceCertificateDto
        {
            CertificateBase64 = validBase64,
            CertificatePassword = "secret",
        });

        await settingManager.Received(1).SetGlobalAsync("EInvoice.CertificatePfxBase64", validBase64);
        await settingManager.Received(1).SetGlobalAsync("EInvoice.CertificatePassword", "secret");
    }

    [Fact]
    public async Task EInvoiceSettings_DocumentVersion_PersistsValidValues_RejectsInvalid_AndDefaultsByCertificate()
    {
        var settingProvider = Substitute.For<ISettingProvider>();
        var settingManager = Substitute.For<ISettingManager>();
        var apiClient = Substitute.For<ILhdnApiClient>();
        var service = new EInvoiceSettingsAppService(settingProvider, settingManager, apiClient);

        // Invalid document version rejected
        var exBadVersion = await Should.ThrowAsync<BusinessException>(() => service.SaveCredentialsAsync(new SaveEInvoiceCredentialsDto
        {
            ClientId = "cid-1",
            Environment = "Sandbox",
            DocumentVersion = "2.0",
        }));
        exBadVersion.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // Valid version persisted
        await service.SaveCredentialsAsync(new SaveEInvoiceCredentialsDto
        {
            ClientId = "cid-1",
            Environment = "Sandbox",
            DocumentVersion = "1.1",
        });
        await settingManager.Received(1).SetGlobalAsync("EInvoice.DocumentVersion", "1.1");

        // Status defaults to 1.0 when neither DocumentVersion nor PFX certificate is configured
        settingProvider.GetOrNullAsync("EInvoice.DocumentVersion").Returns((string?)null);
        settingProvider.GetOrNullAsync("EInvoice.CertificatePfxBase64").Returns((string?)null);
        (await service.GetConnectionStatusAsync()).DocumentVersion.ShouldBe("1.0");

        // Status defaults to 1.1 when PFX certificate is configured and DocumentVersion is unset
        settingProvider.GetOrNullAsync("EInvoice.CertificatePfxBase64").Returns("BASE64CERT");
        (await service.GetConnectionStatusAsync()).DocumentVersion.ShouldBe("1.1");

        // Explicit DocumentVersion overrides certificate default
        settingProvider.GetOrNullAsync("EInvoice.DocumentVersion").Returns("1.0");
        (await service.GetConnectionStatusAsync()).DocumentVersion.ShouldBe("1.0");
    }

    [Fact]
    public async Task Maintenance_CreateScheduleAndGenerator_RejectInvertedDateRange()
    {
        var appService = new MyERP.Maintenance.MaintenanceScheduleAppService(
            Substitute.For<IRepository<MaintenanceSchedule, Guid>>());

        var exCreate = await Should.ThrowAsync<BusinessException>(() => appService.CreateAsync(
            new MyERP.Maintenance.CreateMaintenanceScheduleDto
            {
                CompanyId = Guid.NewGuid(),
                Items =
                [
                    new()
                    {
                        ItemId = Guid.NewGuid(),
                        StartDate = new DateTime(2026, 9, 10),
                        EndDate = new DateTime(2026, 9, 1),
                        Periodicity = MyERP.Maintenance.MaintenancePeriodicity.Monthly,
                    },
                ],
            }));
        exCreate.Code.ShouldBe(MyERPDomainErrorCodes.InvalidDateRange);

        var generator = new MaintenanceScheduleGenerator(Substitute.For<IRepository<HolidayList, Guid>>());
        var schedule = new MaintenanceSchedule(
            Guid.NewGuid(),
            Guid.NewGuid(),
            new DateTime(2026, 9, 10),
            new DateTime(2026, 9, 1),
            "Monthly");

        var exGen = await Should.ThrowAsync<BusinessException>(() => generator.GenerateAsync(schedule));
        exGen.Code.ShouldBe(MyERPDomainErrorCodes.InvalidDateRange);
    }

    [Fact]
    public async Task ListEndpoints_RejectInvertedDateRange()
    {
        var from = new DateTime(2026, 8, 20);
        var to = new DateTime(2026, 8, 1);

        var pdaService = new ProcessDeferredAccountingAppService(
            Substitute.For<IRepository<ProcessDeferredAccounting, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>(),
            Substitute.For<IRepository<Account, Guid>>(),
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            null!);
        var exPda = await Should.ThrowAsync<BusinessException>(() => pdaService.GetListAsync(
            new ProcessDeferredAccountingGetListInput { FromDate = from, ToDate = to }));
        exPda.Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        var cashierService = new CashierClosingAppService(
            Substitute.For<IRepository<CashierClosing, Guid>>(),
            Substitute.For<IRepository<SalesInvoice, Guid>>());
        var exCashier = await Should.ThrowAsync<BusinessException>(() => cashierService.GetListAsync(
            new CashierClosingGetListInput { FromDate = from, ToDate = to }));
        exCashier.Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        var downtimeService = new DowntimeEntryAppService(
            Substitute.For<IRepository<DowntimeEntry, Guid>>());
        var exDowntime = await Should.ThrowAsync<BusinessException>(() => downtimeService.GetListAsync(
            new CompanyFilteredPagedRequestDto { FromDate = from, ToDate = to }));
        exDowntime.Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);
    }
}
