using System;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Projects.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Accounting;

public abstract class BankGuaranteeAppServiceTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    private readonly IBankGuaranteeAppService _bgAppService;
    private readonly IRepository<Company, Guid> _companyRepo;
    private readonly IRepository<Account, Guid> _accountRepo;
    private readonly IRepository<BankAccount, Guid> _bankAccountRepo;
    private readonly IRepository<Customer, Guid> _customerRepo;
    private readonly IRepository<Supplier, Guid> _supplierRepo;
    private readonly IRepository<SalesOrder, Guid> _soRepo;
    private readonly IRepository<PurchaseOrder, Guid> _poRepo;
    private readonly IRepository<Project, Guid> _projectRepo;

    protected BankGuaranteeAppServiceTests()
    {
        _bgAppService = GetRequiredService<IBankGuaranteeAppService>();
        _companyRepo = GetRequiredService<IRepository<Company, Guid>>();
        _accountRepo = GetRequiredService<IRepository<Account, Guid>>();
        _bankAccountRepo = GetRequiredService<IRepository<BankAccount, Guid>>();
        _customerRepo = GetRequiredService<IRepository<Customer, Guid>>();
        _supplierRepo = GetRequiredService<IRepository<Supplier, Guid>>();
        _soRepo = GetRequiredService<IRepository<SalesOrder, Guid>>();
        _poRepo = GetRequiredService<IRepository<PurchaseOrder, Guid>>();
        _projectRepo = GetRequiredService<IRepository<Project, Guid>>();
    }

    [Fact]
    public async Task GetVoucherDetails_EnrichBankAccount_Filter_And_Lifecycle_EndToEnd()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var company = await _companyRepo.InsertAsync(new Company(Guid.NewGuid(), "BG Corp") { CurrencyCode = "MYR" }, autoSave: true);
            var otherCompany = await _companyRepo.InsertAsync(new Company(Guid.NewGuid(), "Other BG Corp") { CurrencyCode = "MYR" }, autoSave: true);
            var bankGl = await _accountRepo.InsertAsync(new Account(Guid.NewGuid(), company.Id, "1050-BG", "BG Bank GL", AccountType.Asset) { AccountSubType = AccountSubType.BankAccount }, autoSave: true);
            var bankAcc = await _bankAccountRepo.InsertAsync(new BankAccount(Guid.NewGuid(), company.Id, "Maybank BG Account", bankGl.Id, "Maybank Berhad")
            {
                BankAccountNo = "5140-1122-3344",
                Iban = "MY00MBB0001",
                BranchCode = "MBB01",
                SwiftCode = "MBBEMYKL",
                IsCompanyAccount = true,
            }, autoSave: true);

            var customer = await _customerRepo.InsertAsync(new Customer(Guid.NewGuid(), company.Id, "Mega Construction"), autoSave: true);
            var supplier = await _supplierRepo.InsertAsync(new Supplier(Guid.NewGuid(), company.Id, "Steel Works Sdn Bhd"), autoSave: true);
            var project = await _projectRepo.InsertAsync(new Project(Guid.NewGuid(), company.Id, "PRJ-BG-1", "Bridge Phase 1"), autoSave: true);

            var so = new SalesOrder(Guid.NewGuid(), company.Id, customer.Id, "SO-BG-001", DateTime.UtcNow.Date)
            {
                CurrencyCode = "MYR",
                GrandTotal = 50000m,
                NetTotal = 50000m,
                ProjectId = project.Id,
            };
            so.AddItem(Guid.NewGuid(), "Contract Milestone", 1m, 50000m, 0m);
            await _soRepo.InsertAsync(so, autoSave: true);

            var po = new PurchaseOrder(Guid.NewGuid(), company.Id, supplier.Id, "PO-BG-001", DateTime.UtcNow.Date)
            {
                CurrencyCode = "MYR",
                GrandTotal = 25000m,
                NetTotal = 25000m,
            };
            po.AddItem(Guid.NewGuid(), "Steel Supply", 1m, 25000m, 0m);
            await _poRepo.InsertAsync(po, autoSave: true);

            // 1. ERPNext get_voucher_details parity for Receiving (SO) and Providing (PO)
            var soDetails = await _bgAppService.GetVoucherDetailsAsync(BankGuaranteeType.Receiving, so.Id);
            soDetails.ReferenceDocType.ShouldBe("SalesOrder");
            soDetails.ReferenceDocName.ShouldBe("SO-BG-001");
            soDetails.Amount.ShouldBe(50000m);
            soDetails.CustomerId.ShouldBe(customer.Id);
            soDetails.CustomerName.ShouldBe("Mega Construction");
            soDetails.ProjectId.ShouldBe(project.Id);
            soDetails.ProjectName.ShouldBe("Bridge Phase 1");
            soDetails.SuggestedBeneficiaryName.ShouldBe("BG Corp");

            var poDetails = await _bgAppService.GetVoucherDetailsAsync(BankGuaranteeType.Providing, po.Id);
            poDetails.ReferenceDocType.ShouldBe("PurchaseOrder");
            poDetails.ReferenceDocName.ShouldBe("PO-BG-001");
            poDetails.Amount.ShouldBe(25000m);
            poDetails.SupplierId.ShouldBe(supplier.Id);
            poDetails.SupplierName.ShouldBe("Steel Works Sdn Bhd");
            poDetails.SuggestedBeneficiaryName.ShouldBe("Steel Works Sdn Bhd");

            // 2. Reject mismatched reference doctype (Receiving with PurchaseOrder)
            await Should.ThrowAsync<BusinessException>(() => _bgAppService.CreateAsync(new CreateUpdateBankGuaranteeDto
            {
                CompanyId = company.Id,
                BgType = BankGuaranteeType.Receiving,
                CustomerId = customer.Id,
                ReferenceDocType = "PurchaseOrder",
                ReferenceDocId = po.Id,
                Amount = 10000m,
                StartDate = new DateTime(2026, 6, 1),
                ValidityDays = 90,
            }));

            // 3. Create auto-populates CustomerName, ProjectName, ReferenceDocName, and BankAccount details
            var receiving = await _bgAppService.CreateAsync(new CreateUpdateBankGuaranteeDto
            {
                CompanyId = company.Id,
                BgType = BankGuaranteeType.Receiving,
                CustomerId = customer.Id,
                ReferenceDocType = "SalesOrder",
                ReferenceDocId = so.Id,
                ProjectId = project.Id,
                Amount = 50000m,
                StartDate = new DateTime(2026, 6, 1),
                ValidityDays = 180,
                BankAccountId = bankAcc.Id,
                BankGuaranteeNumber = "BG-RCV-001",
                NameOfBeneficiary = "BG Corp",
                MarginMoney = 5000m,
                Charges = 250m,
            });

            receiving.CustomerName.ShouldBe("Mega Construction");
            receiving.ProjectName.ShouldBe("Bridge Phase 1");
            receiving.ReferenceDocName.ShouldBe("SO-BG-001");
            receiving.Bank.ShouldBe("Maybank Berhad");
            receiving.BankAccountNumber.ShouldBe("5140-1122-3344");
            receiving.Iban.ShouldBe("MY00MBB0001");
            receiving.SwiftNumber.ShouldBe("MBBEMYKL");
            receiving.EndDate.ShouldBe(new DateTime(2026, 6, 1).AddDays(180));

            // Create a Providing BG in same company + another BG in otherCompany to verify filters
            var providing = await _bgAppService.CreateAsync(new CreateUpdateBankGuaranteeDto
            {
                CompanyId = company.Id,
                BgType = BankGuaranteeType.Providing,
                SupplierId = supplier.Id,
                ReferenceDocType = "PurchaseOrder",
                ReferenceDocId = po.Id,
                Amount = 25000m,
                StartDate = new DateTime(2026, 6, 10),
                ValidityDays = 90,
                Bank = "CIMB",
                BankGuaranteeNumber = "BG-PRV-001",
                NameOfBeneficiary = "Steel Works Sdn Bhd",
            });

            var otherCustomer = await _customerRepo.InsertAsync(new Customer(Guid.NewGuid(), otherCompany.Id, "Other Customer"), autoSave: true);
            await _bgAppService.CreateAsync(new CreateUpdateBankGuaranteeDto
            {
                CompanyId = otherCompany.Id,
                BgType = BankGuaranteeType.Receiving,
                CustomerId = otherCustomer.Id,
                Amount = 1000m,
                StartDate = new DateTime(2026, 6, 10),
                ValidityDays = 30,
                Bank = "Public Bank",
                BankGuaranteeNumber = "BG-OTHER-001",
                NameOfBeneficiary = "Other BG Corp",
            });

            // 4. Submit & Cancel lifecycle + filtering by CompanyId, BgType, Status, Filter
            await _bgAppService.SubmitAsync(receiving.Id);

            var companyList = await _bgAppService.GetListAsync(new GetBankGuaranteeListInput { CompanyId = company.Id });
            companyList.TotalCount.ShouldBe(2);

            var submittedReceiving = await _bgAppService.GetListAsync(new GetBankGuaranteeListInput
            {
                CompanyId = company.Id,
                BgType = BankGuaranteeType.Receiving,
                Status = "Submitted",
                Filter = "Mega",
            });
            submittedReceiving.TotalCount.ShouldBe(1);
            submittedReceiving.Items[0].Id.ShouldBe(receiving.Id);

            var cancelled = await _bgAppService.CancelAsync(receiving.Id);
            cancelled.Status.ShouldBe(DocumentStatus.Cancelled);

            // Draft Providing can be deleted
            await _bgAppService.DeleteAsync(providing.Id);
            (await _bgAppService.GetListAsync(new GetBankGuaranteeListInput { CompanyId = company.Id })).TotalCount.ShouldBe(1);
        });
    }
}
