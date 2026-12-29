using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MyERP.BackgroundWorkers;
using MyERP.Core.Entities;
using MyERP.Sales.BackgroundJobs;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.BackgroundJobs;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Emailing;
using Volo.Abp.Modularity;
using Volo.Abp.MultiTenancy;
using Xunit;

namespace MyERP.Sales;

/// <summary>
/// Runs the scheduled statement job as the job server does: resolved from the container and called without
/// a surrounding unit of work. Wrapping the call in WithUnitOfWorkAsync hid that it always crashed.
/// </summary>
public abstract class StatementAutoEmailJobTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    private static readonly DateTime Start = new(2026, 3, 1);

    private readonly IEmailSender _emailSender = Substitute.For<IEmailSender>();
    private readonly IBackgroundJobManager _jobManager = Substitute.For<IBackgroundJobManager>();

    protected override void AfterAddApplication(IServiceCollection services)
    {
        // The host sets this at startup
        QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;

        // Several senders are registered and the last one wins
        services.RemoveAll<IEmailSender>().AddSingleton(_emailSender);
        services.RemoveAll<IBackgroundJobManager>().AddSingleton(_jobManager);
    }

    [Fact]
    public async Task CustomerIsNotEmailedUnlessOptedIn()
    {
        var company = await CreateCompanyAsync();
        await CreateCustomerWithInvoiceAsync(company, "quiet@example.com", null);

        await RunAsync(company, Start);

        SentTo().ShouldBeEmpty();
    }

    [Fact]
    public async Task OptedInCustomerGetsOneStatementPerPeriod()
    {
        var company = await CreateCompanyAsync();
        var customer = await CreateCustomerWithInvoiceAsync(company, "monthly@example.com", StatementFrequency.Monthly);
        await CreateCustomerWithInvoiceAsync(company, "quiet@example.com", null);

        await RunAsync(company, Start.AddDays(-1));
        SentTo().ShouldBeEmpty();

        for (var night = 0; night < 31; night++)
            await RunAsync(company, Start.AddDays(night));
        SentTo().ShouldBe(["monthly@example.com"]);
        (await GetCustomerAsync(customer.Id)).LastStatementDate.ShouldBe(Start);

        await RunAsync(company, Start.AddMonths(1));
        SentTo().ShouldBe(["monthly@example.com", "monthly@example.com"]);
    }

    [Fact]
    public async Task FailedSendIsTriedAgainTheNextNight()
    {
        var company = await CreateCompanyAsync();
        var refused = await CreateCustomerWithInvoiceAsync(company, "refused@example.com", StatementFrequency.Monthly);
        var accepted = await CreateCustomerWithInvoiceAsync(company, "accepted@example.com", StatementFrequency.Monthly);
        var mailServerRefuses = true;
        _emailSender.SendAsync("refused@example.com", Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<AdditionalEmailSendingArgs>())
            .Returns(_ => mailServerRefuses ? throw new InvalidOperationException("refused") : Task.CompletedTask);

        await RunAsync(company, Start);
        (await GetCustomerAsync(refused.Id)).LastStatementDate.ShouldBeNull();
        (await GetCustomerAsync(accepted.Id)).LastStatementDate.ShouldBe(Start);

        mailServerRefuses = false;
        await RunAsync(company, Start.AddDays(1));

        // Still the statement of the scheduled date, so the next one stays on schedule
        (await GetCustomerAsync(refused.Id)).LastStatementDate.ShouldBe(Start);
        SentTo().Count(a => a == "refused@example.com").ShouldBe(2);
        SentTo().Count(a => a == "accepted@example.com").ShouldBe(1);
    }

    [Fact]
    public async Task CustomerWithNothingToReportIsNotEmailed()
    {
        var company = await CreateCompanyAsync();
        var customer = await CreateCustomerAsync(company, "empty@example.com", StatementFrequency.Monthly);

        await RunAsync(company, Start);

        SentTo().ShouldBeEmpty();
        (await GetCustomerAsync(customer.Id)).LastStatementDate.ShouldBeNull();
    }

    [Fact]
    public async Task SavingTheCustomerKeepsTheRecordOfSentStatements()
    {
        var company = await CreateCompanyAsync();
        var customer = await CreateCustomerWithInvoiceAsync(company, "monthly@example.com", StatementFrequency.Monthly);
        await RunAsync(company, Start);

        // No start date: the API keeps the one the schedule has
        var saved = await GetRequiredService<ICustomerAppService>()
            .UpdateAsync(customer.Id, Input(company, "monthly@example.com", StatementFrequency.Monthly));
        saved.StatementFrequency.ShouldBe(StatementFrequency.Monthly);
        saved.StatementStartDate.ShouldBe(Start);
        saved.LastStatementDate.ShouldBe(Start);
        await RunAsync(company, Start.AddDays(1));

        SentTo().Length.ShouldBe(1);
    }

    [Fact]
    public async Task TenantStatementsAreQueuedAndRunForTheirTenant()
    {
        var tenantId = Guid.NewGuid();
        var currentTenant = GetRequiredService<ICurrentTenant>();
        await CreateCustomerWithInvoiceAsync(await CreateCompanyAsync(), "quiet@example.com", null);
        Company company;
        using (currentTenant.Change(tenantId))
        {
            company = await CreateCompanyAsync(tenantId);
            await CreateCustomerWithInvoiceAsync(company, "tenant@example.com", StatementFrequency.Monthly);
        }

        await NightlyProcessingWorker.EnqueueStatementJobsAsync(ServiceProvider);

        // The job server runs a job in the tenant its args name, which it only looks for on IMultiTenant
        var args = _jobManager.ReceivedCalls().Select(c => c.GetArguments()[0]).ShouldHaveSingleItem()
            .ShouldBeOfType<StatementAutoEmailJobArgs>();
        args.CompanyId.ShouldBe(company.Id);
        args.ShouldBeAssignableTo<IMultiTenant>()!.TenantId.ShouldBe(tenantId);

        using (currentTenant.Change(args.TenantId))
            await RunAsync(company, Start);
        SentTo().ShouldBe(["tenant@example.com"]);
    }

    private Task RunAsync(Company company, DateTime night)
        => GetRequiredService<StatementAutoEmailJob>().ExecuteAsync(
            new StatementAutoEmailJobArgs { CompanyId = company.Id, TenantId = company.TenantId, AsOfDate = night });

    private string[] SentTo()
        => _emailSender.ReceivedCalls().Select(c => (string)c.GetArguments()[0]!).ToArray();

    private Task<Customer> GetCustomerAsync(Guid id)
        => GetRequiredService<IRepository<Customer, Guid>>().GetAsync(id);

    private Task<Company> CreateCompanyAsync(Guid? tenantId = null)
        => GetRequiredService<IRepository<Company, Guid>>().InsertAsync(
            new Company(Guid.NewGuid(), "Statement Co", tenantId) { CurrencyCode = "MYR" }, autoSave: true);

    private static CreateUpdateCustomerDto Input(Company company, string email, StatementFrequency? frequency, DateTime? start = null)
        => new() { CompanyId = company.Id, Name = email, Email = email, StatementFrequency = frequency, StatementStartDate = start };

    private Task<CustomerDto> CreateCustomerAsync(Company company, string email, StatementFrequency? frequency)
        => GetRequiredService<ICustomerAppService>().CreateAsync(Input(company, email, frequency, Start));

    private async Task<CustomerDto> CreateCustomerWithInvoiceAsync(Company company, string email, StatementFrequency? frequency)
    {
        var customer = await CreateCustomerAsync(company, email, frequency);
        var invoice = new SalesInvoice(Guid.NewGuid(), company.Id, customer.Id, "SI-" + email, Start.AddDays(-5), company.TenantId);
        invoice.AddItem(Guid.NewGuid(), "Service", 1m, 250m, 0m);
        invoice.Submit();
        invoice.Post();
        await GetRequiredService<IRepository<SalesInvoice, Guid>>().InsertAsync(invoice, autoSave: true);
        return customer;
    }
}
