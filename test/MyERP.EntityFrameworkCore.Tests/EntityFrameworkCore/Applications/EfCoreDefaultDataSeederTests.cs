using MyERP.Data;
using Xunit;

namespace MyERP.EntityFrameworkCore.Applications;

[Collection(MyERPTestConsts.CollectionDefinitionName)]
public class EfCoreDefaultDataSeederTests : DefaultDataSeederTests<MyERPEntityFrameworkCoreTestModule>
{
}
