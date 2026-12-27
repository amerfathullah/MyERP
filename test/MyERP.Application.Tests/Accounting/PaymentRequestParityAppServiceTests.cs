using System;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using MyERP.Shared;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Accounting;

public abstract class PaymentRequestParityAppServiceTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    private readonly IPaymentRequestAppService _prAppService;
    private readonly IRepository<Company, Guid> _companyRepo;
    private readonly IRepository<Account, Guid> _accountRepo;
    private readonly IRepository<BankAccount, Guid> _bankAccountRepo;
    private readonly IRepository<Customer, Guid> _customerRepo;
    private readonly IRepository<Supplier, Guid> _supplierRepo;
    private readonly IRepository<SalesInvoice, Guid> _siRepo;
    private readonly IRepository<PurchaseOrder, Guid> _poRepo;
    private readonly IRepository<FiscalYear, Guid> _fyRepo;
    private readonly IRepository<DocumentSeries, Guid> _seriesRepo;

    protected PaymentRequestParityAppServiceTests()
    {
        _prAppService = GetRequiredService<IPaymentRequestAppService>();
        _companyRepo = GetRequiredService<IRepository<Company, Guid>>();
        _accountRepo = GetRequiredService<IRepository<Account, Guid>>();
        _bankAccountRepo = GetRequiredService<IRepository<BankAccount, Guid>>();
        _customerRepo = GetRequiredService<IRepository<Customer, Guid>>();
        _supplierRepo = GetRequiredService<IRepository<Supplier, Guid>>();
        _siRepo = GetRequiredService<IRepository<SalesInvoice, Guid>>();
        _poRepo = GetRequiredService<IRepository<PurchaseOrder, Guid>>();
        _fyRepo = GetRequiredService<IRepository<FiscalYear, Guid>>();
        _seriesRepo = GetRequiredService<IRepository<DocumentSeries, Guid>>();
    }

    private async Task<(Company Company, Account BankGl, Account ArGl, Account ApGl, BankAccount CompanyBank, Customer Customer, Supplier Supplier, BankAccount SupplierBank)> SeedAsync(string suffix)
    {
        var company = await _companyRepo.InsertAsync(new Company(Guid.NewGuid(), $"PR Parity Co {suffix}") { CurrencyCode = "MYR" }, autoSave: true);
        var bankGl = await _accountRepo.InsertAsync(new Account(Guid.NewGuid(), company.Id, $"1010-{suffix}", "Main Bank", AccountType.Asset) { AccountSubType = AccountSubType.BankAccount }, autoSave: true);
        var arGl = await _accountRepo.InsertAsync(new Account(Guid.NewGuid(), company.Id, $"1200-{suffix}", "Debtors", AccountType.Asset) { AccountSubType = AccountSubType.AccountsReceivable }, autoSave: true);
        var apGl = await _accountRepo.InsertAsync(new Account(Guid.NewGuid(), company.Id, $"2100-{suffix}", "Creditors", AccountType.Liability) { AccountSubType = AccountSubType.AccountsPayable }, autoSave: true);

        company.DefaultBankAccountId = bankGl.Id;
        company.DefaultReceivableAccountId = arGl.Id;
        company.DefaultPayableAccountId = apGl.Id;
        await _companyRepo.UpdateAsync(company, autoSave: true);

        await _fyRepo.InsertAsync(new FiscalYear(Guid.NewGuid(), company.Id, $"FY-{suffix}", new DateTime(2020, 1, 1), new DateTime(2030, 12, 31)), autoSave: true);
        await _seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "PaymentEntry", "PaymentEntry", $"PE-{suffix}-"), autoSave: true);

        var customer = await _customerRepo.InsertAsync(new Customer(Guid.NewGuid(), company.Id, $"Acme Customer {suffix}")
        {
            Email = $"billing-{suffix}@acme.test",
        }, autoSave: true);

        var supplier = await _supplierRepo.InsertAsync(new Supplier(Guid.NewGuid(), company.Id, $"Supply Vendor {suffix}")
        {
            Email = $"ap-{suffix}@vendor.test",
        }, autoSave: true);

        var companyBankEntity = new BankAccount(Guid.NewGuid(), company.Id, $"Maybank Main {suffix}", bankGl.Id, "Maybank")
        {
            IsCompanyAccount = true,
        };
        companyBankEntity.SetAsDefault();
        var companyBank = await _bankAccountRepo.InsertAsync(companyBankEntity, autoSave: true);

        var supplierBankEntity = new BankAccount(Guid.NewGuid(), company.Id, $"Vendor CIMB {suffix}", bankGl.Id, "CIMB")
        {
            IsCompanyAccount = false,
            PartyType = "Supplier",
            PartyId = supplier.Id,
        };
        supplierBankEntity.SetAsDefault();
        var supplierBank = await _bankAccountRepo.InsertAsync(supplierBankEntity, autoSave: true);

        return (company, bankGl, arGl, apGl, companyBank, customer, supplier, supplierBank);
    }

    [Fact]
    public async Task GetReferenceDefaults_ResolvesPartyContactBankAccountAndRemainingAmount()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var seed = await SeedAsync("DEF");

            var si = new SalesInvoice(Guid.NewGuid(), seed.Company.Id, seed.Customer.Id, "SI-PR-001", DateTime.UtcNow.Date)
            {
                CurrencyCode = "MYR",
                GrandTotal = 1000m,
                NetTotal = 1000m,
            };
            si.AddItem(Guid.NewGuid(), "Consulting", 1m, 1000m, 0m);
            await _siRepo.InsertAsync(si, autoSave: true);

            var defs = await _prAppService.GetReferenceDefaultsAsync("SalesInvoice", si.Id);
            defs.PaymentRequestType.ShouldBe("Inward");
            defs.PartyType.ShouldBe("Customer");
            defs.PartyId.ShouldBe(seed.Customer.Id);
            defs.PartyName.ShouldBe(seed.Customer.Name);
            defs.EmailTo.ShouldBe(seed.Customer.Email);
            defs.ReferenceNumber.ShouldBe("SI-PR-001");
            defs.ReferenceGrandTotal.ShouldBe(1000m);
            defs.RemainingRequestableAmount.ShouldBe(1000m);
            defs.DefaultBankAccountId.ShouldBe(seed.CompanyBank.Id);
            (defs.SuggestedSubject ?? string.Empty).ShouldContain("SI-PR-001");

            // Create a partial request of 400 -> remaining should drop to 600
            await _prAppService.CreateAsync(new CreatePaymentRequestDto
            {
                CompanyId = seed.Company.Id,
                ReferenceDoctype = "SalesInvoice",
                ReferenceId = si.Id,
                PartyType = "Customer",
                PartyId = seed.Customer.Id,
                GrandTotal = 400m,
                Currency = "MYR",
                BankAccountId = seed.CompanyBank.Id,
            });

            var defsAfter = await _prAppService.GetReferenceDefaultsAsync("SalesInvoice", si.Id);
            defsAfter.ExistingRequestedAmount.ShouldBe(400m);
            defsAfter.RemainingRequestableAmount.ShouldBe(600m);

            // Outward PurchaseOrder resolves Supplier party bank account
            var po = new PurchaseOrder(Guid.NewGuid(), seed.Company.Id, seed.Supplier.Id, "PO-PR-001", DateTime.UtcNow.Date)
            {
                CurrencyCode = "MYR",
                GrandTotal = 750m,
                NetTotal = 750m,
            };
            po.AddItem(Guid.NewGuid(), "Hardware", 1m, 750m, 0m);
            await _poRepo.InsertAsync(po, autoSave: true);

            var poDefs = await _prAppService.GetReferenceDefaultsAsync("PurchaseOrder", po.Id);
            poDefs.PaymentRequestType.ShouldBe("Outward");
            poDefs.PartyType.ShouldBe("Supplier");
            poDefs.PartyName.ShouldBe(seed.Supplier.Name);
            poDefs.EmailTo.ShouldBe(seed.Supplier.Email);
            poDefs.DefaultBankAccountId.ShouldBe(seed.SupplierBank.Id);
            poDefs.RemainingRequestableAmount.ShouldBe(750m);
        });
    }

    [Fact]
    public async Task Create_Update_Delete_EnforceGuardsAndAutoPopulatePartyDetails()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var seed = await SeedAsync("CRUD");

            var si = new SalesInvoice(Guid.NewGuid(), seed.Company.Id, seed.Customer.Id, "SI-PR-002", DateTime.UtcNow.Date)
            {
                CurrencyCode = "MYR",
                GrandTotal = 600m,
                NetTotal = 600m,
            };
            si.AddItem(Guid.NewGuid(), "Hosting", 1m, 600m, 0m);
            await _siRepo.InsertAsync(si, autoSave: true);

            // Invalid doctype rejected
            var badDoctypeEx = await Should.ThrowAsync<BusinessException>(() =>
                _prAppService.CreateAsync(new CreatePaymentRequestDto
                {
                    CompanyId = seed.Company.Id,
                    ReferenceDoctype = "RandomDoc",
                    ReferenceId = si.Id,
                    PartyType = "Customer",
                    PartyId = seed.Customer.Id,
                    GrandTotal = 100m,
                }));
            badDoctypeEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

            // Mismatched party rejected
            var badPartyEx = await Should.ThrowAsync<BusinessException>(() =>
                _prAppService.CreateAsync(new CreatePaymentRequestDto
                {
                    CompanyId = seed.Company.Id,
                    ReferenceDoctype = "SalesInvoice",
                    ReferenceId = si.Id,
                    PartyType = "Customer",
                    PartyId = Guid.NewGuid(),
                    GrandTotal = 100m,
                }));
            badPartyEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

            // Both BankAccountId and PaymentGateway rejected on Inward
            var bothRoutesEx = await Should.ThrowAsync<BusinessException>(() =>
                _prAppService.CreateAsync(new CreatePaymentRequestDto
                {
                    CompanyId = seed.Company.Id,
                    ReferenceDoctype = "SalesInvoice",
                    ReferenceId = si.Id,
                    PartyType = "Customer",
                    PartyId = seed.Customer.Id,
                    GrandTotal = 300m,
                    BankAccountId = seed.CompanyBank.Id,
                    PaymentGateway = "Stripe",
                }));
            bothRoutesEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

            // Valid create auto-populates PartyName and EmailTo from Customer
            var created = await _prAppService.CreateAsync(new CreatePaymentRequestDto
            {
                CompanyId = seed.Company.Id,
                ReferenceDoctype = "SalesInvoice",
                ReferenceId = si.Id,
                PartyType = "Customer",
                PartyId = seed.Customer.Id,
                GrandTotal = 300m,
                Currency = "MYR",
                PaymentGateway = "Stripe",
                PaymentUrl = "https://pay.stripe.test/pr-002",
                Subject = "Initial Subject",
            });
            created.PartyName.ShouldBe(seed.Customer.Name);
            created.EmailTo.ShouldBe(seed.Customer.Email);
            created.PaymentGateway.ShouldBe("Stripe");
            created.PaymentUrl.ShouldBe("https://pay.stripe.test/pr-002");

            // Update draft to 500 and switch route to bank account
            var updated = await _prAppService.UpdateAsync(created.Id, new UpdatePaymentRequestDto
            {
                GrandTotal = 500m,
                Currency = "MYR",
                BankAccountId = seed.CompanyBank.Id,
                EmailTo = "finance@acme.test",
                Subject = "Updated Subject",
                Message = "Please remit via Maybank",
            });
            updated.GrandTotal.ShouldBe(500m);
            updated.OutstandingAmount.ShouldBe(500m);
            updated.BankAccountId.ShouldBe(seed.CompanyBank.Id);
            updated.PaymentGateway.ShouldBeNull();
            updated.Subject.ShouldBe("Updated Subject");

            // Updating above remaining payable (600) throws ValidationFailed
            var overAmountEx = await Should.ThrowAsync<BusinessException>(() =>
                _prAppService.UpdateAsync(created.Id, new UpdatePaymentRequestDto
                {
                    GrandTotal = 700m,
                    Currency = "MYR",
                }));
            overAmountEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

            // Draft can be deleted cleanly
            await _prAppService.DeleteAsync(created.Id);
            var listAfterDelete = await _prAppService.GetListAsync(new CompanyFilteredPagedRequestDto
            {
                CompanyId = seed.Company.Id,
                Filter = "SI-PR-002",
            });
            listAfterDelete.TotalCount.ShouldBe(0);
        });
    }

    [Fact]
    public async Task MarkFailed_Retry_SearchAndPay_FullLifecycle()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var seed = await SeedAsync("LIFE");

            var si = new SalesInvoice(Guid.NewGuid(), seed.Company.Id, seed.Customer.Id, "SI-PR-003", DateTime.UtcNow.Date)
            {
                CurrencyCode = "MYR",
                GrandTotal = 500m,
                NetTotal = 500m,
            };
            si.AddItem(Guid.NewGuid(), "Maintenance", 1m, 500m, 0m);
            si.Submit();
            si.Post();
            await _siRepo.InsertAsync(si, autoSave: true);

            var pr = await _prAppService.CreateAsync(new CreatePaymentRequestDto
            {
                CompanyId = seed.Company.Id,
                ReferenceDoctype = "SalesInvoice",
                ReferenceId = si.Id,
                PartyType = "Customer",
                PartyId = seed.Customer.Id,
                GrandTotal = 500m,
                Currency = "MYR",
                BankAccountId = seed.CompanyBank.Id,
            });
            await _prAppService.SubmitAsync(pr.Id);

            // Submitted PR cannot be edited or deleted
            await Should.ThrowAsync<BusinessException>(() => _prAppService.DeleteAsync(pr.Id));
            await Should.ThrowAsync<BusinessException>(() => _prAppService.UpdateAsync(pr.Id, new UpdatePaymentRequestDto { GrandTotal = 400m, Currency = "MYR" }));

            // Mark Failed -> status = Failed, searchable by Status=Failed and ReferenceNumber
            var failed = await _prAppService.MarkFailedAsync(pr.Id, "Gateway timeout");
            failed.Status.ShouldBe((int)PaymentRequestStatus.Failed);

            var summaryFailed = await _prAppService.GetSummaryAsync(pr.Id);
            summaryFailed.CanRetry.ShouldBeTrue();
            summaryFailed.CanCancel.ShouldBeTrue();
            summaryFailed.CanPay.ShouldBeFalse();

            var filtered = await _prAppService.GetListAsync(new CompanyFilteredPagedRequestDto
            {
                CompanyId = seed.Company.Id,
                Filter = "SI-PR-003",
                Status = "Failed",
            });
            filtered.TotalCount.ShouldBe(1);

            // Failed PR does not block remaining requestable calculation
            var defsWhileFailed = await _prAppService.GetReferenceDefaultsAsync("SalesInvoice", si.Id);
            defsWhileFailed.RemainingRequestableAmount.ShouldBe(500m);

            // Retry -> back to Initiated -> Pay -> Paid with PaymentEntry
            var retried = await _prAppService.RetryAsync(pr.Id);
            retried.Status.ShouldBe((int)PaymentRequestStatus.Initiated);

            var paid = await _prAppService.PayAsync(pr.Id);
            paid.Status.ShouldBe((int)PaymentRequestStatus.Paid);
            paid.OutstandingAmount.ShouldBe(0m);
            paid.PaymentEntryId.ShouldNotBeNull();
        });
    }
}
