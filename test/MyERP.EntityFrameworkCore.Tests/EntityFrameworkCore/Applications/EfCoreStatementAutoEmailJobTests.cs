using MyERP.Sales;
using Xunit;

namespace MyERP.EntityFrameworkCore.Applications;

[Collection(MyERPTestConsts.CollectionDefinitionName)]
public class EfCoreStatementAutoEmailJobTests : StatementAutoEmailJobTests<MyERPEntityFrameworkCoreTestModule>
{
}
