using MyERP.EInvoice;
using Xunit;

namespace MyERP.EntityFrameworkCore.Applications;

[Collection(MyERPTestConsts.CollectionDefinitionName)]
public class EfCoreEInvoiceConsolidationLifecycleTests
    : EInvoiceConsolidationLifecycleTests<MyERPEntityFrameworkCoreTestModule>
{
}
