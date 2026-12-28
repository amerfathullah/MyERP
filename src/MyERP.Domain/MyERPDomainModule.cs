using MyERP.EInvoice.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MyERP.Accounting.DomainServices;
using MyERP.Localization;
using MyERP.MultiTenancy;
using System;
using Volo.Abp.Localization;
using Volo.Abp.Modularity;
using Volo.Abp.MultiTenancy;
using Volo.Abp.PermissionManagement.Identity;
using Volo.Abp.SettingManagement;
using Volo.Abp.BlobStoring.Database;
using Volo.Abp.Caching;
using Volo.Abp.OpenIddict;
using Volo.Abp.PermissionManagement.OpenIddict;
using Volo.Abp.AuditLogging;
using Volo.Abp.BackgroundJobs;
using Volo.Abp.Emailing;
using Volo.Abp.FeatureManagement;
using Volo.Abp.Identity;
using Volo.Abp.TenantManagement;

namespace MyERP;

[DependsOn(
    typeof(MyERPDomainSharedModule),
    typeof(AbpAuditLoggingDomainModule),
    typeof(AbpCachingModule),
    typeof(AbpBackgroundJobsDomainModule),
    typeof(AbpFeatureManagementDomainModule),
    typeof(AbpPermissionManagementDomainIdentityModule),
    typeof(AbpPermissionManagementDomainOpenIddictModule),
    typeof(AbpSettingManagementDomainModule),
    typeof(AbpEmailingModule),
    typeof(AbpIdentityDomainModule),
    typeof(AbpOpenIddictDomainModule),
    typeof(AbpTenantManagementDomainModule),
    typeof(BlobStoringDatabaseDomainModule)
    )]
public class MyERPDomainModule : AbpModule
{
    public override void ConfigureServices(ServiceConfigurationContext context)
    {
        Configure<AbpMultiTenancyOptions>(options =>
        {
            options.IsEnabled = MultiTenancyConsts.IsEnabled;
        });

        // Explicit registration: ABP convention doesn't auto-expose ICurrencyExchangeProvider
        // because FrankfurterExchangeProvider's name doesn't match the interface naming pattern.
        context.Services.AddTransient<ICurrencyExchangeProvider, FrankfurterExchangeProvider>();

        var configuration = context.Services.GetConfigurationOrNull();
        if (configuration != null)
        {
            Configure<LhdnApiOptions>(configuration.GetSection(LhdnApiOptions.SectionName));
        }
        // Users wait on this call when they submit an invoice; the default would keep them for 100 seconds.
        context.Services.AddHttpClient(LhdnApiOptions.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(30));


#if DEBUG
        context.Services.Replace(ServiceDescriptor.Singleton<IEmailSender, NullEmailSender>());
#endif
    }
}
