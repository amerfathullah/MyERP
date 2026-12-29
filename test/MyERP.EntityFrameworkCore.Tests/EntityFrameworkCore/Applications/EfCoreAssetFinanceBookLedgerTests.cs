using MyERP.Assets;
using Xunit;

namespace MyERP.EntityFrameworkCore.Applications;

[Collection(MyERPTestConsts.CollectionDefinitionName)]
public class EfCoreAssetFinanceBookLedgerTests : AssetFinanceBookLedgerTests<MyERPEntityFrameworkCoreTestModule>
{
}
