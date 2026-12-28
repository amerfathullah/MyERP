using System;
using System.Threading.Tasks;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Maintenance.Entities;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Maintenance;

public abstract class WarrantyClaimParityAppServiceTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    [Fact]
    public async Task Create_GetDefaults_Update_Close_Reopen_Delete_FullLifecycle()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var customerRepo = GetRequiredService<IRepository<Customer, Guid>>();
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var serialRepo = GetRequiredService<IRepository<SerialNo, Guid>>();
            var siRepo = GetRequiredService<IRepository<SalesInvoice, Guid>>();
            var visitRepo = GetRequiredService<IRepository<MaintenanceVisit, Guid>>();
            var appService = GetRequiredService<IWarrantyClaimAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "WC Parity Co"), autoSave: true);
            var ownerCustomer = await customerRepo.InsertAsync(new Customer(Guid.NewGuid(), company.Id, "Alice Electronics"), autoSave: true);
            var claimCustomer = await customerRepo.InsertAsync(new Customer(Guid.NewGuid(), company.Id, "Bob Traders"), autoSave: true);
            var item = await itemRepo.InsertAsync(
                new Item(Guid.NewGuid(), company.Id, "WC-SER-01", "Server Blade X1", ItemType.Goods), autoSave: true);

            var complaintDate = new DateTime(2025, 3, 10, 0, 0, 0, DateTimeKind.Utc);
            var serial = new SerialNo(Guid.NewGuid(), item.Id, "SN-X1-9001", company.Id)
            {
                CustomerId = ownerCustomer.Id,
                WarrantyExpiryDate = new DateTime(2025, 4, 1, 0, 0, 0, DateTimeKind.Utc),
                AmcExpiryDate = new DateTime(2025, 12, 31, 0, 0, 0, DateTimeKind.Utc)
            };
            await serialRepo.InsertAsync(serial, autoSave: true);

            var si = new SalesInvoice(Guid.NewGuid(), company.Id, claimCustomer.Id, "SINV-WC-001", complaintDate);
            await siRepo.InsertAsync(si, autoSave: true);

            // 1. GetSerialNoDefaultsAsync surfaces ownership warning + warranty/AMC status on complaintDate
            var defaults = await appService.GetSerialNoDefaultsAsync(serial.Id, claimCustomer.Id, complaintDate);
            defaults.ShouldNotBeNull();
            defaults.SerialNumber.ShouldBe("SN-X1-9001");
            defaults.WarrantyAmcStatus.ShouldBe("Under Warranty");
            (defaults.SerialNoOwnershipWarning ?? string.Empty).ShouldContain("Alice Electronics");
            (defaults.SerialNoOwnershipWarning ?? string.Empty).ShouldContain("Bob Traders");

            // 2. CreateAsync auto-populates WarrantyExpiryDate & AmcExpiryDate from SerialNo and resolves display fields
            var created = await appService.CreateAsync(new CreateWarrantyClaimDto
            {
                CompanyId = company.Id,
                CustomerId = claimCustomer.Id,
                ItemId = item.Id,
                SerialNoId = serial.Id,
                SalesInvoiceId = si.Id,
                ComplaintDate = complaintDate,
                Complaint = "Power supply fan rattle"
            });

            created.CustomerName.ShouldBe("Bob Traders");
            created.ItemName.ShouldBe("Server Blade X1");
            created.SerialNumber.ShouldBe("SN-X1-9001");
            created.SalesInvoiceNumber.ShouldBe("SINV-WC-001");
            created.WarrantyExpiryDate.ShouldBe(serial.WarrantyExpiryDate);
            created.AmcExpiryDate.ShouldBe(serial.AmcExpiryDate);
            created.IsUnderWarranty.ShouldBeTrue();
            created.WarrantyAmcStatus.ShouldBe("Under Warranty");
            (created.SerialNoOwnershipWarning ?? string.Empty).ShouldContain("Alice Electronics");

            // 3. GetListAsync case-insensitive search finds by customer name & serial number
            var bySerial = await appService.GetListAsync(new GetWarrantyClaimListDto
            {
                CompanyId = company.Id,
                Filter = "sn-x1-9001",
                MaxResultCount = 20
            });
            bySerial.TotalCount.ShouldBe(1);
            bySerial.Items[0].SerialNumber.ShouldBe("SN-X1-9001");

            // 4. UpdateAsync changes complaintDate past warranty -> Under AMC
            var updated = await appService.UpdateAsync(created.Id, new UpdateWarrantyClaimDto
            {
                CustomerId = ownerCustomer.Id,
                ItemId = item.Id,
                SerialNoId = serial.Id,
                SalesInvoiceId = si.Id,
                ComplaintDate = new DateTime(2025, 6, 1, 0, 0, 0, DateTimeKind.Utc),
                WarrantyExpiryDate = serial.WarrantyExpiryDate,
                AmcExpiryDate = serial.AmcExpiryDate,
                Complaint = "Updated issue"
            });
            updated.WarrantyAmcStatus.ShouldBe("Under AMC");
            updated.IsUnderWarranty.ShouldBeTrue();
            updated.SerialNoOwnershipWarning.ShouldBeNull();

            // 5. CreateMaintenanceVisitAsync succeeds, then blocks once visit is Completed
            var visitId = await appService.CreateMaintenanceVisitAsync(created.Id);
            var visit = await visitRepo.GetAsync(visitId);
            visit.Complete();
            await visitRepo.UpdateAsync(visit, autoSave: true);

            await Should.ThrowAsync<BusinessException>(() => appService.CreateMaintenanceVisitAsync(created.Id));

            // 6. Close -> Reopen clears ResolutionDate
            await appService.CloseAsync(created.Id, "Replaced cooling fan");
            var closed = await appService.GetAsync(created.Id);
            closed.Status.ShouldBe((int)WarrantyClaimStatus.Closed);
            closed.ResolutionDate.ShouldNotBeNull();

            // Update while Closed throws
            await Should.ThrowAsync<BusinessException>(() => appService.UpdateAsync(created.Id, new UpdateWarrantyClaimDto
            {
                CustomerId = ownerCustomer.Id,
                ItemId = item.Id,
                ComplaintDate = complaintDate
            }));

            await appService.ReopenAsync(created.Id);
            var reopened = await appService.GetAsync(created.Id);
            reopened.Status.ShouldBe((int)WarrantyClaimStatus.Open);
            reopened.ResolutionDate.ShouldBeNull();

            // 7. Delete blocked while completed visit is active, succeeds once visit is cancelled
            await Should.ThrowAsync<BusinessException>(() => appService.DeleteAsync(created.Id));
            visit.Cancel();
            await visitRepo.UpdateAsync(visit, autoSave: true);

            await appService.DeleteAsync(created.Id);
            var listAfterDelete = await appService.GetListAsync(new GetWarrantyClaimListDto
            {
                CompanyId = company.Id,
                MaxResultCount = 20
            });
            listAfterDelete.TotalCount.ShouldBe(0);
        });
    }
}
