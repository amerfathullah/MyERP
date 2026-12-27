using MyERP.EntityFrameworkCore;
using Xunit;

namespace MyERP.EntityFrameworkCore.Applications;

[Collection(MyERPTestConsts.CollectionDefinitionName)]
public class EfCoreMigrationWorkflowParityTests : MigrationWorkflowParityTests<MyERPEntityFrameworkCoreTestModule>
{
}
