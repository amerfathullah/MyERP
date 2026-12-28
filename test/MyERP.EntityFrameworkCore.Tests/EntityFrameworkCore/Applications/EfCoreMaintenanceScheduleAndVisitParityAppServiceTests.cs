using MyERP.Maintenance;
using Xunit;

namespace MyERP.EntityFrameworkCore.Applications;

[Collection(MyERPTestConsts.CollectionDefinitionName)]
public class EfCoreMaintenanceScheduleAndVisitParityAppServiceTests
    : MaintenanceScheduleAndVisitParityAppServiceTests<MyERPEntityFrameworkCoreTestModule>
{
}
