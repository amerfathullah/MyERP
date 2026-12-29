using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using MyERP.Accounting;
using Volo.Abp.EntityFrameworkCore;
using Volo.Abp.MultiTenancy;
using Xunit;

namespace MyERP.EntityFrameworkCore.Applications;

[Collection(MyERPTestConsts.CollectionDefinitionName)]
public class EfCoreTenantLedgerPostingTests : TenantLedgerPostingTests<MyERPEntityFrameworkCoreTestModule>
{
    protected override Task<Dictionary<string, int>> CountRowsWithoutTenantAsync() => WithUnitOfWorkAsync(async () =>
    {
        var context = await GetRequiredService<IDbContextProvider<MyERPDbContext>>().GetDbContextAsync();
        var connection = context.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open) await connection.OpenAsync();

        var counts = new Dictionary<string, int>();
        foreach (var type in context.Model.GetEntityTypes().Where(t =>
                     typeof(IMultiTenant).IsAssignableFrom(t.ClrType)
                     && t.ClrType.Namespace!.StartsWith("MyERP", StringComparison.Ordinal)
                     && t.GetTableName() != null))
        {
            // Raw SQL, because the tenant filter would hide exactly the rows this looks for.
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT COUNT(*) FROM \"{type.GetTableName()}\" WHERE \"TenantId\" IS NULL";
            counts[type.ClrType.Name] = Convert.ToInt32(await command.ExecuteScalarAsync());
        }

        return counts;
    });
}
