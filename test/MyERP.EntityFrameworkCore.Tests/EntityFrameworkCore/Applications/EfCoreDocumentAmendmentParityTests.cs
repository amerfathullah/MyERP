using MyERP.Core;
using MyERP.EntityFrameworkCore;
using Xunit;

namespace MyERP.EntityFrameworkCore.Applications;

[Collection(MyERPTestConsts.CollectionDefinitionName)]
public class EfCoreDocumentAmendmentParityTests : DocumentAmendmentParityTests<MyERPEntityFrameworkCoreTestModule>
{
}
