using System;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core.Entities;
using MyERP.HumanResources.Entities;
using Shouldly;
using Volo.Abp.Data;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Data;

public abstract class DefaultDataSeederTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    /// <summary>The migrator seeds on every run, so an upgrade must survive a database that already has companies.</summary>
    [Fact]
    public async Task Seed_WithExistingCompany_CreatesItsHolidayList()
    {
        var companyId = Guid.NewGuid();
        await WithUnitOfWorkAsync(() => GetRequiredService<IRepository<Company, Guid>>()
            .InsertAsync(new Company(companyId, "Upgraded Co"), autoSave: true));

        await WithUnitOfWorkAsync(() => GetRequiredService<IDataSeeder>().SeedAsync(new DataSeedContext()));

        await WithUnitOfWorkAsync(async () =>
        {
            var list = (await GetRequiredService<IRepository<HolidayList, Guid>>().GetListAsync(h => h.CompanyId == companyId)).Single();
            list.Holidays.ShouldNotBeEmpty();
        });
    }
}
