using MyERP.Manufacturing;
using Xunit;

namespace MyERP.EntityFrameworkCore.Applications;

[Collection(MyERPTestConsts.CollectionDefinitionName)]
public class EfCoreOperationRoutingWorkstationTypeParityAppServiceTests
    : OperationRoutingWorkstationTypeParityAppServiceTests<MyERPEntityFrameworkCoreTestModule>
{
}
