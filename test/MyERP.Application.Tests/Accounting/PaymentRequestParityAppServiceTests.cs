using System;
using System.Linq;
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

    private async Task<(PaymentRequestDto Request, SalesInvoice Invoice)> SubmitInvoiceRequestAsync(
        Company company, Customer customer, BankAccount bank, string number, decimal amount)
    {
        var si = new SalesInvoice(Guid.NewGuid(), company.Id, customer.Id, number, DateTime.UtcNow.Date) { CurrencyCode = "MYR" };
        si.AddItem(Guid.NewGuid(), "Service", 1m, amount, 0m);
        si.Submit();
        si.Post();
        await _siRepo.InsertAsync(si, autoSave: true);

        var pr = await _prAppService.CreateAsync(new CreatePaymentRequestDto
        {
            CompanyId = company.Id,
            ReferenceDoctype = "SalesInvoice",
            ReferenceId = si.Id,
            PartyType = "Customer",
            PartyId = customer.Id,
            GrandTotal = amount,
            Currency = "MYR",
            BankAccountId = bank.Id,
        });
        return (await _prAppService.SubmitAsync(pr.Id), si);
    }

    private static CreatePaymentEntryDto Receipt(Company company, Customer customer, Account ar, Account bank, decimal amount) => new()
    {
        CompanyId = company.Id,
        PaymentType = PaymentType.Receive,
        PostingDate = DateTime.UtcNow.Date,
        PaidAmount = amount,
        PaidFromAccountId = ar.Id,
        PaidToAccountId = bank.Id,
        PartyType = "Customer",
        PartyId = customer.Id,
        ReferenceNumber = "TRX-1",
        ReferenceDate = DateTime.UtcNow.Date,
        PaymentCurrency = "MYR",
    };

    private async Task<Guid> PostPaymentAsync(CreatePaymentEntryDto input)
    {
        var payments = GetRequiredService<IPaymentEntryAppService>();
        var payment = await payments.CreateAsync(input);
        await payments.SubmitAsync(payment.Id);
        await payments.PostAsync(payment.Id);
        return payment.Id;
    }

    [Fact]
    public async Task PostedPayments_SettleTheRequestInParts_AndCancellingGivesBackOnlyTheirPart()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var seed = await SeedAsync("PART");
            var (pr, si) = await SubmitInvoiceRequestAsync(seed.Company, seed.Customer, seed.CompanyBank, "SI-PART", 1000m);

            var first = Receipt(seed.Company, seed.Customer, seed.ArGl, seed.BankGl, 400m);
            first.AgainstInvoiceId = si.Id;
            first.AgainstInvoiceType = "SalesInvoice";
            var firstId = await PostPaymentAsync(first);

            var afterFirst = await _prAppService.GetAsync(pr.Id);
            afterFirst.Status.ShouldBe((int)PaymentRequestStatus.PartiallyPaid);
            afterFirst.OutstandingAmount.ShouldBe(600m);
            (await _prAppService.GetSummaryAsync(pr.Id)).CanPay.ShouldBeTrue();

            var paid = await _prAppService.PayAsync(pr.Id);
            paid.Status.ShouldBe((int)PaymentRequestStatus.Paid);
            paid.OutstandingAmount.ShouldBe(0m);

            await GetRequiredService<IPaymentReconciliationAppService>().UnreconcileAsync(new UnreconcileDto
            {
                PaymentVoucherType = "PaymentEntry",
                PaymentVoucherId = firstId,
                InvoiceVoucherType = "SalesInvoice",
                InvoiceVoucherId = si.Id,
            });
            await GetRequiredService<IPaymentEntryAppService>().CancelAsync(firstId);

            var afterCancel = await _prAppService.GetAsync(pr.Id);
            afterCancel.Status.ShouldBe((int)PaymentRequestStatus.PartiallyPaid);
            afterCancel.OutstandingAmount.ShouldBe(400m);
            afterCancel.PaymentEntryId.ShouldBe(paid.PaymentEntryId);

            var payments = await _prAppService.GetPaymentsAsync(pr.Id);
            payments.Count.ShouldBe(2);
            payments.ShouldContain(p => p.PaymentEntryId == firstId && p.IsReversed && p.Amount == 400m);
            payments.ShouldContain(p => p.PaymentEntryId == paid.PaymentEntryId && !p.IsReversed && p.Amount == 600m);
        });
    }

    [Fact]
    public async Task PaymentNamingARequest_CannotPayMoreThanItsOutstanding()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var seed = await SeedAsync("OVER");
            var (pr, _) = await SubmitInvoiceRequestAsync(seed.Company, seed.Customer, seed.CompanyBank, "SI-OVER-1", 300m);
            var (_, other) = await SubmitInvoiceRequestAsync(seed.Company, seed.Customer, seed.CompanyBank, "SI-OVER-2", 500m);

            var input = Receipt(seed.Company, seed.Customer, seed.ArGl, seed.BankGl, 500m);
            input.References =
            [
                new PaymentReferenceDto { ReferenceType = "SalesInvoice", ReferenceId = other.Id, AllocatedAmount = 500m, PaymentRequestId = pr.Id }
            ];

            var ex = await Should.ThrowAsync<BusinessException>(() => PostPaymentAsync(input));
            ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        });
    }

    [Fact]
    public async Task Payment_CannotSettleMoreThanItsAmount()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var seed = await SeedAsync("FIT");
            var (_, si) = await SubmitInvoiceRequestAsync(seed.Company, seed.Customer, seed.CompanyBank, "SI-FIT", 1000m);

            var input = Receipt(seed.Company, seed.Customer, seed.ArGl, seed.BankGl, 250m);
            input.References = [new PaymentReferenceDto { ReferenceType = "SalesInvoice", ReferenceId = si.Id, AllocatedAmount = 600m }];
            var payments = GetRequiredService<IPaymentEntryAppService>();
            var draft = await payments.CreateAsync(input);

            var ex = await Should.ThrowAsync<BusinessException>(() => payments.SubmitAsync(draft.Id));
            ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        });
    }

    [Fact]
    public async Task PaymentWithOnlyOrderRows_PostsTheJournalAndSettlesTheOrderRequest()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var seed = await SeedAsync("ORD");
            var soRepo = GetRequiredService<IRepository<SalesOrder, Guid>>();
            var so = new SalesOrder(Guid.NewGuid(), seed.Company.Id, seed.Customer.Id, "SO-ORD", DateTime.UtcNow.Date) { CurrencyCode = "MYR" };
            so.AddItem(Guid.NewGuid(), "Machine", 1m, 800m, 0m);
            so.Submit();
            await soRepo.InsertAsync(so, autoSave: true);

            var pr = await _prAppService.CreateAsync(new CreatePaymentRequestDto
            {
                CompanyId = seed.Company.Id,
                ReferenceDoctype = "SalesOrder",
                ReferenceId = so.Id,
                PartyType = "Customer",
                PartyId = seed.Customer.Id,
                GrandTotal = 800m,
                Currency = "MYR",
                BankAccountId = seed.CompanyBank.Id,
            });
            await _prAppService.SubmitAsync(pr.Id);

            var input = Receipt(seed.Company, seed.Customer, seed.ArGl, seed.BankGl, 300m);
            input.References = [new PaymentReferenceDto { ReferenceType = "SalesOrder", ReferenceId = so.Id, AllocatedAmount = 300m }];
            var paymentId = await PostPaymentAsync(input);

            var journals = await GetRequiredService<IRepository<JournalEntry, Guid>>().GetListAsync(j => j.ReferenceId == paymentId);
            journals.Count.ShouldBe(1);
            journals[0].TotalDebit.ShouldBe(300m);
            journals[0].TotalCredit.ShouldBe(300m);

            (await soRepo.GetAsync(so.Id)).AdvancePaid.ShouldBe(300m);
            var after = await _prAppService.GetAsync(pr.Id);
            after.Status.ShouldBe((int)PaymentRequestStatus.PartiallyPaid);
            after.OutstandingAmount.ShouldBe(500m);
        });
    }

    [Fact]
    public async Task PayingTheInvoiceBilledFromAnOrder_SettlesTheOrderRequest_AndItIsNotRequestedAgain()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var seed = await SeedAsync("BILL");
            var soRepo = GetRequiredService<IRepository<SalesOrder, Guid>>();
            var so = new SalesOrder(Guid.NewGuid(), seed.Company.Id, seed.Customer.Id, "SO-BILL", DateTime.UtcNow.Date) { CurrencyCode = "MYR" };
            so.AddItem(Guid.NewGuid(), "Machine", 1m, 500m, 0m);
            so.Submit();
            await soRepo.InsertAsync(so, autoSave: true);

            var pr = await _prAppService.CreateAsync(new CreatePaymentRequestDto
            {
                CompanyId = seed.Company.Id,
                ReferenceDoctype = "SalesOrder",
                ReferenceId = so.Id,
                PartyType = "Customer",
                PartyId = seed.Customer.Id,
                GrandTotal = 200m,
                Currency = "MYR",
                BankAccountId = seed.CompanyBank.Id,
            });
            await _prAppService.SubmitAsync(pr.Id);

            var si = new SalesInvoice(Guid.NewGuid(), seed.Company.Id, seed.Customer.Id, "SI-BILL", DateTime.UtcNow.Date) { CurrencyCode = "MYR" };
            si.AddItem(Guid.NewGuid(), "Machine", 1m, 500m, 0m);
            si.Items.First().SalesOrderItemId = so.Items.First().Id;
            si.Submit();
            si.Post();
            await _siRepo.InsertAsync(si, autoSave: true);

            var input = Receipt(seed.Company, seed.Customer, seed.ArGl, seed.BankGl, 200m);
            input.AgainstInvoiceId = si.Id;
            input.AgainstInvoiceType = "SalesInvoice";
            await PostPaymentAsync(input);

            (await _prAppService.GetAsync(pr.Id)).Status.ShouldBe((int)PaymentRequestStatus.Paid);
            (await _prAppService.GetReferenceDefaultsAsync("SalesOrder", so.Id)).RemainingRequestableAmount.ShouldBe(300m);
        });
    }

    [Fact]
    public async Task Create_And_Submit_RefuseWhatErpNextRefuses()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var seed = await SeedAsync("RULE");
            var si = new SalesInvoice(Guid.NewGuid(), seed.Company.Id, seed.Customer.Id, "SI-RULE", DateTime.UtcNow.Date) { CurrencyCode = "MYR" };
            si.AddItem(Guid.NewGuid(), "Service", 1m, 400m, 0m);
            si.Submit();
            si.Post();
            await _siRepo.InsertAsync(si, autoSave: true);

            CreatePaymentRequestDto Request(Guid referenceId, decimal amount, Guid? bankAccountId) => new()
            {
                CompanyId = seed.Company.Id,
                ReferenceDoctype = "SalesInvoice",
                ReferenceId = referenceId,
                PartyType = "Customer",
                PartyId = seed.Customer.Id,
                GrandTotal = amount,
                Currency = "MYR",
                BankAccountId = bankAccountId,
            };

            await Should.ThrowAsync<BusinessException>(() => _prAppService.CreateAsync(Request(Guid.NewGuid(), 100m, seed.CompanyBank.Id)));
            await Should.ThrowAsync<BusinessException>(() => _prAppService.CreateAsync(Request(si.Id, 400.01m, seed.CompanyBank.Id)));
            await Should.ThrowAsync<BusinessException>(() => _prAppService.CreateAsync(Request(si.Id, 100m, seed.SupplierBank.Id)));

            var withoutRoute = await _prAppService.CreateAsync(Request(si.Id, 100m, null));
            withoutRoute.Subject.ShouldBe("Payment Request for SI-RULE");
            await Should.ThrowAsync<BusinessException>(() => _prAppService.SubmitAsync(withoutRoute.Id));

            // Debug builds have no mail server: the request is submitted and the user is told
            var submitted = await _prAppService.SubmitAsync((await _prAppService.CreateAsync(Request(si.Id, 100m, seed.CompanyBank.Id))).Id);
            submitted.Status.ShouldBe((int)PaymentRequestStatus.Initiated);
            submitted.EmailWarning.ShouldNotBeNullOrWhiteSpace();
            submitted.LastEmailSentAt.ShouldBeNull();
            await Should.ThrowAsync<BusinessException>(() => _prAppService.ResendPaymentEmailAsync(submitted.Id));
        });
    }
}
