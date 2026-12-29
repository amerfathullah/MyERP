using System;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Maintenance;
using MyERP.Purchasing;
using MyERP.Sales;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Core;

/// <summary>
/// Numbers built from sequential ids must differ for documents created together, and payments
/// without a number must still list: that label is computed inside the payment query.
/// </summary>
public abstract class GeneratedDocumentNumberTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    [Fact]
    public async Task WarrantyClaims_CreatedTogether_GetDifferentNumbers()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var company = await GetRequiredService<IRepository<Company, Guid>>().InsertAsync(
                new Company(Guid.NewGuid(), "Claim Number Co"), autoSave: true);
            var item = await GetRequiredService<IRepository<Item, Guid>>().InsertAsync(
                new Item(Guid.NewGuid(), company.Id, "CLAIM-NO", "Claimed Item", ItemType.Goods), autoSave: true);
            var customer = await GetRequiredService<IRepository<Customer, Guid>>().InsertAsync(
                new Customer(Guid.NewGuid(), company.Id, "Claim Number Customer"), autoSave: true);
            var service = GetRequiredService<IWarrantyClaimAppService>();
            var input = new CreateWarrantyClaimDto
            {
                CompanyId = company.Id,
                CustomerId = customer.Id,
                ItemId = item.Id,
                ComplaintDate = DateTime.UtcNow,
            };

            var first = await service.CreateAsync(input);
            var second = await service.CreateAsync(input);

            second.ClaimNumber.ShouldNotBe(first.ClaimNumber);
        });
    }

    [Fact]
    public async Task PaymentsWithoutNumber_AreListedWithShortCode()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var company = await GetRequiredService<IRepository<Company, Guid>>().InsertAsync(
                new Company(Guid.NewGuid(), "Unnumbered Payment Co"), autoSave: true);
            var accounts = GetRequiredService<IRepository<Account, Guid>>();
            var party = await accounts.InsertAsync(new Account(Guid.NewGuid(), company.Id, "UP-1", "Party", AccountType.Asset), autoSave: true);
            var bank = await accounts.InsertAsync(new Account(Guid.NewGuid(), company.Id, "UP-2", "Bank", AccountType.Asset), autoSave: true);
            var payments = GetRequiredService<IRepository<PaymentEntry, Guid>>();
            var voucherId = Guid.NewGuid();

            var payment = await payments.InsertAsync(
                new PaymentEntry(Guid.NewGuid(), company.Id, PaymentType.Pay, DateTime.Today, 100m, bank.Id, party.Id)
                {
                    AgainstInvoiceId = voucherId,
                    AgainstOrderId = voucherId,
                    AgainstOrderType = "PurchaseOrder",
                }, autoSave: true);
            var expected = payment.Id.ToShortCode();

            (await GetRequiredService<PurchaseOrderAppService>().GetOrderPaymentsAsync(voucherId)).Single().PaymentNumber.ShouldBe(expected);
            (await GetRequiredService<PurchaseInvoiceAppService>().GetPaymentsAsync(voucherId)).Single().PaymentNumber.ShouldBe(expected);
            (await GetRequiredService<SalesInvoiceAppService>().GetPaymentsAsync(voucherId)).Single().PaymentNumber.ShouldBe(expected);
        });
    }
}
