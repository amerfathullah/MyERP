using System;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core.Entities;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Accounting;

/// <summary>
/// Regression coverage for BankReconciliationAppService.ImportTransactionAsync, found while
/// auditing the Angular side for zero-caller proxy methods: importTransaction had no UI path at
/// all — the bank reconciliation page could bulk-import via CSV/MT940 or auto-match, but had no
/// way to manually record a single transaction the bank statement missed. Added an "Add
/// Transaction" panel; this test covers the backend it now actually reaches (previously
/// untested).
/// </summary>
public abstract class BankTransactionManualImportTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    [Fact]
    public async Task ImportTransactionAsync_CreatesUnreconciledTransaction()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepository = GetRequiredService<IRepository<Company, Guid>>();
            var accountRepository = GetRequiredService<IRepository<Account, Guid>>();
            var transactionRepository = GetRequiredService<IRepository<BankTransaction, Guid>>();
            var bankReconciliationAppService = GetRequiredService<IBankReconciliationAppService>();

            var company = await companyRepository.InsertAsync(new Company(Guid.NewGuid(), "Bank Import Test Co"), autoSave: true);
            var bankAccount = await accountRepository.InsertAsync(
                new Account(Guid.NewGuid(), company.Id, "9BI01", "Test Bank", AccountType.Asset), autoSave: true);

            var dto = await bankReconciliationAppService.ImportTransactionAsync(new ImportBankTransactionDto
            {
                CompanyId = company.Id,
                BankAccountId = bankAccount.Id,
                TransactionDate = DateTime.Today,
                Description = "Manual entry — missed statement line",
                Amount = 1500m,
                ReferenceNumber = "REF-001",
            });

            dto.Id.ShouldNotBe(Guid.Empty);
            dto.Amount.ShouldBe(1500m);
            dto.IsReconciled.ShouldBeFalse();

            var stored = await transactionRepository.GetAsync(dto.Id);
            stored.BankAccountId.ShouldBe(bankAccount.Id);
            stored.ReferenceNumber.ShouldBe("REF-001");
        });
    }

    [Fact]
    public async Task CreateJournalEntryFromTransactionAsync_Deposit_Should_Create_Balanced_JE_And_Reconcile()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepository = GetRequiredService<IRepository<Company, Guid>>();
            var accountRepository = GetRequiredService<IRepository<Account, Guid>>();
            var bankAccountRepository = GetRequiredService<IRepository<BankAccount, Guid>>();
            var transactionRepository = GetRequiredService<IRepository<BankTransaction, Guid>>();
            var journalEntryRepository = GetRequiredService<IRepository<JournalEntry, Guid>>();
            var bankReconciliationAppService = GetRequiredService<IBankReconciliationAppService>();

            var company = await companyRepository.InsertAsync(new Company(Guid.NewGuid(), "JE Recon Co 1"), autoSave: true);
            var fyRepository = GetRequiredService<IRepository<FiscalYear, Guid>>();
            await fyRepository.InsertAsync(new FiscalYear(
                Guid.NewGuid(), company.Id, $"FY{DateTime.Today.Year}",
                new DateTime(DateTime.Today.Year, 1, 1), new DateTime(DateTime.Today.Year, 12, 31)), autoSave: true);
            var bankGl = await accountRepository.InsertAsync(
                new Account(Guid.NewGuid(), company.Id, "1110", "Main Bank GL", AccountType.Asset), autoSave: true);
            var interestIncome = await accountRepository.InsertAsync(
                new Account(Guid.NewGuid(), company.Id, "4100", "Interest Income", AccountType.Revenue), autoSave: true);
            var bankAccount = await bankAccountRepository.InsertAsync(
                new BankAccount(Guid.NewGuid(), company.Id, "Main Bank Account", bankGl.Id, "Maybank"), autoSave: true);

            var seriesRepository = GetRequiredService<IRepository<DocumentSeries, Guid>>();
            await seriesRepository.InsertAsync(
                new DocumentSeries(Guid.NewGuid(), company.Id, "JE Series", "JournalEntry", "JE-"), autoSave: true);

            var tx = await transactionRepository.InsertAsync(new BankTransaction(
                Guid.NewGuid(), company.Id, bankAccount.Id, DateTime.Today, "Interest deposit", 250m)
            {
                Deposit = 250m,
                ReferenceNumber = "DEP-REF-101",
            }, autoSave: true);

            var result = await bankReconciliationAppService.CreateJournalEntryFromTransactionAsync(new CreateJEFromTransactionDto
            {
                BankTransactionId = tx.Id,
                CompanyId = company.Id,
                SecondAccountId = interestIncome.Id,
                VoucherType = JournalEntryVoucherType.BankEntry,
                Narration = "Monthly interest income"
            });

            result.ShouldNotBeNull();
            result.JournalEntryId.ShouldNotBe(Guid.Empty);
            result.Amount.ShouldBe(250m);
            result.IsReconciled.ShouldBeTrue();

            var je = await journalEntryRepository.GetAsync(result.JournalEntryId);
            je.Status.ShouldBe(Core.DocumentStatus.Posted);
            je.TotalDebit.ShouldBe(250m);
            je.TotalCredit.ShouldBe(250m);
            je.ClearanceDate.ShouldBe(DateTime.Today);

            var reloadedTx = await transactionRepository.GetAsync(tx.Id);
            reloadedTx.IsReconciled.ShouldBeTrue();
            reloadedTx.JournalEntryId.ShouldBe(je.Id);
            reloadedTx.MatchedDocumentRef.ShouldBe(je.EntryNumber);
        });
    }

    [Fact]
    public async Task CreateJournalEntryFromTransactionAsync_Withdrawal_Should_Create_Balanced_JE_And_Reconcile()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepository = GetRequiredService<IRepository<Company, Guid>>();
            var accountRepository = GetRequiredService<IRepository<Account, Guid>>();
            var bankAccountRepository = GetRequiredService<IRepository<BankAccount, Guid>>();
            var transactionRepository = GetRequiredService<IRepository<BankTransaction, Guid>>();
            var journalEntryRepository = GetRequiredService<IRepository<JournalEntry, Guid>>();
            var bankReconciliationAppService = GetRequiredService<IBankReconciliationAppService>();

            var company = await companyRepository.InsertAsync(new Company(Guid.NewGuid(), "JE Recon Co 2"), autoSave: true);
            var fyRepository = GetRequiredService<IRepository<FiscalYear, Guid>>();
            await fyRepository.InsertAsync(new FiscalYear(
                Guid.NewGuid(), company.Id, $"FY{DateTime.Today.Year}",
                new DateTime(DateTime.Today.Year, 1, 1), new DateTime(DateTime.Today.Year, 12, 31)), autoSave: true);
            var bankGl = await accountRepository.InsertAsync(
                new Account(Guid.NewGuid(), company.Id, "1111", "Operating Bank GL", AccountType.Asset), autoSave: true);
            var bankCharges = await accountRepository.InsertAsync(
                new Account(Guid.NewGuid(), company.Id, "5200", "Bank Charges", AccountType.Expense), autoSave: true);
            var bankAccount = await bankAccountRepository.InsertAsync(
                new BankAccount(Guid.NewGuid(), company.Id, "Operating Account", bankGl.Id, "CIMB"), autoSave: true);

            var tx = await transactionRepository.InsertAsync(new BankTransaction(
                Guid.NewGuid(), company.Id, bankAccount.Id, DateTime.Today, "Monthly service fee", -35m)
            {
                Withdrawal = 35m,
                ReferenceNumber = "WDL-REF-202",
            }, autoSave: true);

            var result = await bankReconciliationAppService.CreateJournalEntryFromTransactionAsync(new CreateJEFromTransactionDto
            {
                BankTransactionId = tx.Id,
                CompanyId = company.Id,
                SecondAccountId = bankCharges.Id,
                VoucherType = JournalEntryVoucherType.BankEntry,
                Narration = "Monthly account service fee"
            });

            result.ShouldNotBeNull();
            result.JournalEntryId.ShouldNotBe(Guid.Empty);
            result.Amount.ShouldBe(35m);
            result.IsReconciled.ShouldBeTrue();

            var je = await journalEntryRepository.GetAsync(result.JournalEntryId);
            je.Status.ShouldBe(Core.DocumentStatus.Posted);
            je.TotalDebit.ShouldBe(35m);
            je.TotalCredit.ShouldBe(35m);
            je.ClearanceDate.ShouldBe(DateTime.Today);

            var reloadedTx = await transactionRepository.GetAsync(tx.Id);
            reloadedTx.IsReconciled.ShouldBeTrue();
            reloadedTx.JournalEntryId.ShouldBe(je.Id);
        });
    }

    /// <summary>
    /// Regression coverage for a real gap found via ERPNext validate() parity: ERPNext throws
    /// "already fully reconciled" / "over-allocated" before letting reconcile_vouchers() re-link a
    /// bank transaction or double-allocate a voucher (bank_transaction.py add_payment_entries /
    /// allocate_payment_entries). ReconcileAsync had neither guard — the same Payment Entry could
    /// be manually reconciled against two different bank transactions, and an already-reconciled
    /// transaction could be silently re-pointed at a different voucher.
    /// </summary>
    [Fact]
    public async Task ReconcileAsync_SameVoucherTwice_Throws()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepository = GetRequiredService<IRepository<Company, Guid>>();
            var accountRepository = GetRequiredService<IRepository<Account, Guid>>();
            var paymentEntryRepository = GetRequiredService<IRepository<PaymentEntry, Guid>>();
            var transactionRepository = GetRequiredService<IRepository<BankTransaction, Guid>>();
            var bankReconciliationAppService = GetRequiredService<IBankReconciliationAppService>();

            var company = await companyRepository.InsertAsync(new Company(Guid.NewGuid(), "Double Alloc Co"), autoSave: true);
            var bankGl = await accountRepository.InsertAsync(
                new Account(Guid.NewGuid(), company.Id, "1120", "Double Alloc Bank GL", AccountType.Asset), autoSave: true);
            var receivable = await accountRepository.InsertAsync(
                new Account(Guid.NewGuid(), company.Id, "1200", "Receivable", AccountType.Asset), autoSave: true);

            var pe = new PaymentEntry(Guid.NewGuid(), company.Id, PaymentType.Receive,
                DateTime.Today, 500m, receivable.Id, bankGl.Id);
            pe.Submit();
            pe.Post();
            await paymentEntryRepository.InsertAsync(pe, autoSave: true);

            var tx1 = await transactionRepository.InsertAsync(new BankTransaction(
                Guid.NewGuid(), company.Id, bankGl.Id, DateTime.Today, "Customer receipt", 500m), autoSave: true);
            var tx2 = await transactionRepository.InsertAsync(new BankTransaction(
                Guid.NewGuid(), company.Id, bankGl.Id, DateTime.Today, "Duplicate statement line", 500m), autoSave: true);

            await bankReconciliationAppService.ReconcileAsync(new ReconcileBankTransactionDto
            {
                TransactionId = tx1.Id,
                PaymentEntryId = pe.Id,
            });

            // Same PE, a different bank transaction — must be rejected, not silently re-linked.
            await Should.ThrowAsync<Volo.Abp.BusinessException>(() =>
                bankReconciliationAppService.ReconcileAsync(new ReconcileBankTransactionDto
                {
                    TransactionId = tx2.Id,
                    PaymentEntryId = pe.Id,
                }));

            // Reconciling tx1 again (even against itself) must also be rejected — it's already reconciled.
            await Should.ThrowAsync<Volo.Abp.BusinessException>(() =>
                bankReconciliationAppService.ReconcileAsync(new ReconcileBankTransactionDto
                {
                    TransactionId = tx1.Id,
                    PaymentEntryId = pe.Id,
                }));
        });
    }

    /// <summary>
    /// Regression coverage for a real gap found via ERPNext validate() parity: ERPNext's
    /// bank_transaction.on_cancel()/remove_from_bank_transaction() delinks a Bank Transaction when
    /// its matched voucher is cancelled. MyERP's PaymentEntry.Cancel()/JournalEntry.Cancel() raised
    /// PaymentEntryCancelledEvent/JournalEntryCancelledEvent, but nothing subscribed — cancelling a
    /// reconciled voucher left the Bank Transaction showing IsReconciled=true against a cancelled,
    /// GL-reversed voucher forever. Added BankTransactionUnreconcileEventHandler.
    /// </summary>
    [Fact]
    public async Task CancellingPaymentEntry_UnreconcilesLinkedBankTransaction()
    {
        Guid txId = Guid.Empty, peId = Guid.Empty;

        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepository = GetRequiredService<IRepository<Company, Guid>>();
            var accountRepository = GetRequiredService<IRepository<Account, Guid>>();
            var paymentEntryRepository = GetRequiredService<IRepository<PaymentEntry, Guid>>();
            var transactionRepository = GetRequiredService<IRepository<BankTransaction, Guid>>();
            var bankReconciliationAppService = GetRequiredService<IBankReconciliationAppService>();

            var company = await companyRepository.InsertAsync(new Company(Guid.NewGuid(), "Cancel Unwind Co"), autoSave: true);
            var bankGl = await accountRepository.InsertAsync(
                new Account(Guid.NewGuid(), company.Id, "1130", "Cancel Unwind Bank GL", AccountType.Asset), autoSave: true);
            var receivable = await accountRepository.InsertAsync(
                new Account(Guid.NewGuid(), company.Id, "1210", "Receivable 2", AccountType.Asset), autoSave: true);

            var pe = new PaymentEntry(Guid.NewGuid(), company.Id, PaymentType.Receive,
                DateTime.Today, 750m, receivable.Id, bankGl.Id);
            pe.Submit();
            pe.Post();
            await paymentEntryRepository.InsertAsync(pe, autoSave: true);
            peId = pe.Id;

            var tx = await transactionRepository.InsertAsync(new BankTransaction(
                Guid.NewGuid(), company.Id, bankGl.Id, DateTime.Today, "Customer receipt to be unwound", 750m), autoSave: true);
            txId = tx.Id;

            await bankReconciliationAppService.ReconcileAsync(new ReconcileBankTransactionDto
            {
                TransactionId = tx.Id,
                PaymentEntryId = pe.Id,
            });
        });

        await WithUnitOfWorkAsync(async () =>
        {
            var transactionRepository = GetRequiredService<IRepository<BankTransaction, Guid>>();
            var reconciled = await transactionRepository.GetAsync(txId);
            reconciled.IsReconciled.ShouldBeTrue();
            reconciled.PaymentEntryId.ShouldBe(peId);

            var paymentEntryRepository = GetRequiredService<IRepository<PaymentEntry, Guid>>();
            var pe = await paymentEntryRepository.GetAsync(peId);
            pe.Cancel();
            await paymentEntryRepository.UpdateAsync(pe, autoSave: true);
        });

        await WithUnitOfWorkAsync(async () =>
        {
            var transactionRepository = GetRequiredService<IRepository<BankTransaction, Guid>>();
            var tx = await transactionRepository.GetAsync(txId);
            tx.IsReconciled.ShouldBeFalse();
            tx.PaymentEntryId.ShouldBeNull();
        });
    }

    [Fact]
    public async Task CreateInternalTransferAsync_TwoTransfersInSameSecond_GetDistinctPaymentNumbers()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var accountRepository = GetRequiredService<IRepository<Account, Guid>>();
            var transactionRepository = GetRequiredService<IRepository<BankTransaction, Guid>>();
            var company = await GetRequiredService<IRepository<Company, Guid>>().InsertAsync(new Company(Guid.NewGuid(), "Internal Transfer Co 1"), autoSave: true);
            var sourceGl = await accountRepository.InsertAsync(new Account(Guid.NewGuid(), company.Id, "1120", "Source Bank GL", AccountType.Asset), autoSave: true);
            var targetGl = await accountRepository.InsertAsync(new Account(Guid.NewGuid(), company.Id, "1130", "Target Bank GL", AccountType.Asset), autoSave: true);
            var bankAccount = await GetRequiredService<IRepository<BankAccount, Guid>>().InsertAsync(
                new BankAccount(Guid.NewGuid(), company.Id, "Source Bank Account", sourceGl.Id, "Maybank"), autoSave: true);
            var app = GetRequiredService<IBankReconciliationAppService>();

            var numbers = new System.Collections.Generic.List<string>();
            for (var n = 1; n <= 2; n++)
            {
                var tx = await transactionRepository.InsertAsync(new BankTransaction(
                    Guid.NewGuid(), company.Id, bankAccount.Id, DateTime.Today, $"Transfer out {n}", 100m)
                {
                    Withdrawal = 100m,
                    ReferenceNumber = $"TRF-{n}",
                }, autoSave: true);

                var result = await app.CreateInternalTransferAsync(new CreateInternalTransferDto
                {
                    BankTransactionId = tx.Id,
                    TargetBankAccountGlId = targetGl.Id,
                    CompanyId = company.Id,
                });
                result.PaymentNumber.ShouldNotBeNull();
                numbers.Add(result.PaymentNumber!);
            }

            numbers[0].ShouldNotBe(numbers[1]);
        });
    }

    [Fact]
    public async Task CreatePaymentEntryFromTransactionAsync_MultiCurrencyAndBankGlResolution_RoundsPartyAmount()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var accountRepo = GetRequiredService<IRepository<Account, Guid>>();
            var bankAccountRepo = GetRequiredService<IRepository<BankAccount, Guid>>();
            var txRepo = GetRequiredService<IRepository<BankTransaction, Guid>>();
            var peRepo = GetRequiredService<IRepository<PaymentEntry, Guid>>();
            var fxRepo = GetRequiredService<IRepository<MyERP.Accounting.Entities.CurrencyExchange, Guid>>();
            var app = GetRequiredService<IBankReconciliationAppService>();

            var company = await companyRepo.InsertAsync(
                new Company(Guid.NewGuid(), "FX Recon Co") { CurrencyCode = "MYR" }, autoSave: true);

            var usdBankGl = await accountRepo.InsertAsync(
                new Account(Guid.NewGuid(), company.Id, "1140", "USD Bank GL", AccountType.Asset) { Currency = "USD" },
                autoSave: true);
            var eurPartyGl = await accountRepo.InsertAsync(
                new Account(Guid.NewGuid(), company.Id, "1240", "EUR Receivable GL", AccountType.Asset) { Currency = "EUR" },
                autoSave: true);

            var bankAccount = await bankAccountRepo.InsertAsync(
                new BankAccount(Guid.NewGuid(), company.Id, "USD HSBC", usdBankGl.Id, "HSBC") { CurrencyCode = "USD" },
                autoSave: true);

            var txDate = DateTime.Today;
            await fxRepo.InsertAsync(
                new MyERP.Accounting.Entities.CurrencyExchange(Guid.NewGuid(), "USD", "MYR", 4.42m, txDate),
                autoSave: true);
            await fxRepo.InsertAsync(
                new MyERP.Accounting.Entities.CurrencyExchange(Guid.NewGuid(), "EUR", "MYR", 4.80m, txDate),
                autoSave: true);

            // Deposit 100 USD: base = 442 MYR, EUR paid = Round(442 / 4.80, 2) = 92.08 EUR
            // Also pass BankAccount.Id (not GL Account.Id) like the UI does to verify GL resolution.
            var depositTx = await txRepo.InsertAsync(new BankTransaction(
                Guid.NewGuid(), company.Id, bankAccount.Id, txDate, "EUR Customer USD Wire", 100m)
            {
                CurrencyCode = "USD",
                Deposit = 100m,
            }, autoSave: true);

            var result = await app.CreatePaymentEntryFromTransactionAsync(new CreatePEFromTransactionDto
            {
                BankTransactionId = depositTx.Id,
                CompanyId = company.Id,
                PartyType = "Customer",
                PartyId = Guid.NewGuid(),
                BankAccountId = bankAccount.Id,
                PartyAccountId = eurPartyGl.Id,
            });

            result.IsReconciled.ShouldBeTrue();
            result.Amount.ShouldBe(100m);
            result.BankCurrencyCode.ShouldBe("USD");
            result.ReceivedAmount.ShouldBe(100m);
            result.ReceivedCurrencyCode.ShouldBe("USD");
            result.PaidAmount.ShouldBe(92.08m);
            result.PaidCurrencyCode.ShouldBe("EUR");

            var pe = await peRepo.GetAsync(result.PaymentEntryId);
            pe.PaidFromAccountId.ShouldBe(eurPartyGl.Id);
            pe.PaidToAccountId.ShouldBe(usdBankGl.Id);
            pe.PaidAmount.ShouldBe(92.08m);
            pe.ReceivedAmount.ShouldBe(100m);
            pe.SourceExchangeRate.ShouldBe(4.80m);
            pe.TargetExchangeRate.ShouldBe(4.42m);
            pe.ClearanceDate.ShouldBe(txDate);
        });
    }

    [Fact]
    public async Task CreatePaymentEntryFromTransactionAsync_PayCrossCurrency_And_PostsGlAndPle()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var accountRepo = GetRequiredService<IRepository<Account, Guid>>();
            var bankAccountRepo = GetRequiredService<IRepository<BankAccount, Guid>>();
            var txRepo = GetRequiredService<IRepository<BankTransaction, Guid>>();
            var peRepo = GetRequiredService<IRepository<PaymentEntry, Guid>>();
            var jeRepo = GetRequiredService<IRepository<JournalEntry, Guid>>();
            var pleRepo = GetRequiredService<IRepository<MyERP.Accounting.Entities.PaymentLedgerEntry, Guid>>();
            var fyRepo = GetRequiredService<IRepository<FiscalYear, Guid>>();
            var customerRepo = GetRequiredService<IRepository<MyERP.Sales.Entities.Customer, Guid>>();
            var siRepo = GetRequiredService<IRepository<MyERP.Sales.Entities.SalesInvoice, Guid>>();
            var fxRepo = GetRequiredService<IRepository<MyERP.Accounting.Entities.CurrencyExchange, Guid>>();
            var app = GetRequiredService<IBankReconciliationAppService>();

            var txDate = DateTime.Today;
            var company = await companyRepo.InsertAsync(
                new Company(Guid.NewGuid(), "Recon GL Post Co") { CurrencyCode = "MYR" }, autoSave: true);
            await fyRepo.InsertAsync(
                new FiscalYear(Guid.NewGuid(), company.Id, "FY-Recon", txDate.AddDays(-30), txDate.AddDays(30)), autoSave: true);

            var myrBankGl = await accountRepo.InsertAsync(
                new Account(Guid.NewGuid(), company.Id, "1150", "MYR Bank GL", AccountType.Asset) { Currency = "MYR" },
                autoSave: true);
            var arGl = await accountRepo.InsertAsync(
                new Account(Guid.NewGuid(), company.Id, "1250", "MYR AR GL", AccountType.Asset) { Currency = "MYR" },
                autoSave: true);
            var usdPayableGl = await accountRepo.InsertAsync(
                new Account(Guid.NewGuid(), company.Id, "2150", "USD AP GL", AccountType.Liability) { Currency = "USD" },
                autoSave: true);

            var myrBankAccount = await bankAccountRepo.InsertAsync(
                new BankAccount(Guid.NewGuid(), company.Id, "MYR Main Bank", myrBankGl.Id, "Maybank") { CurrencyCode = "MYR" },
                autoSave: true);

            await fxRepo.InsertAsync(
                new MyERP.Accounting.Entities.CurrencyExchange(Guid.NewGuid(), "USD", "MYR", 4.42m, txDate),
                autoSave: true);

            // 1. Pay withdrawal of 1000 MYR to USD supplier -> receivedAmount = Round(1000 / 4.42, 2) = 226.24 USD
            var payTx = await txRepo.InsertAsync(new BankTransaction(
                Guid.NewGuid(), company.Id, myrBankAccount.Id, txDate, "Pay USD supplier", -1000m)
            {
                CurrencyCode = "MYR",
                Withdrawal = 1000m,
            }, autoSave: true);

            var payResult = await app.CreatePaymentEntryFromTransactionAsync(new CreatePEFromTransactionDto
            {
                BankTransactionId = payTx.Id,
                CompanyId = company.Id,
                PartyType = "Supplier",
                PartyId = Guid.NewGuid(),
                BankAccountId = myrBankAccount.Id,
                PartyAccountId = usdPayableGl.Id,
            });

            payResult.PaidAmount.ShouldBe(1000m);
            payResult.PaidCurrencyCode.ShouldBe("MYR");
            payResult.ReceivedAmount.ShouldBe(226.24m);
            payResult.ReceivedCurrencyCode.ShouldBe("USD");

            var payPe = await peRepo.GetAsync(payResult.PaymentEntryId);
            payPe.PaidFromAccountId.ShouldBe(myrBankGl.Id);
            payPe.PaidToAccountId.ShouldBe(usdPayableGl.Id);

            // 2. Deposit linked to SalesInvoice -> posts GL JE, PLE, and increments si.AmountPaid
            var customer = await customerRepo.InsertAsync(
                new MyERP.Sales.Entities.Customer(Guid.NewGuid(), company.Id, "Recon Cust"), autoSave: true);
            var si = new MyERP.Sales.Entities.SalesInvoice(Guid.NewGuid(), company.Id, customer.Id, "SINV-RECON-1", txDate);
            si.AddItem(Guid.NewGuid(), "Service", 1m, 500m, 0m);
            si.Submit();
            si.Post();
            await siRepo.InsertAsync(si, autoSave: true);

            var recvTx = await txRepo.InsertAsync(new BankTransaction(
                Guid.NewGuid(), company.Id, myrBankAccount.Id, txDate, "Customer partial payment", 300m)
            {
                CurrencyCode = "MYR",
                Deposit = 300m,
            }, autoSave: true);

            var recvResult = await app.CreatePaymentEntryFromTransactionAsync(new CreatePEFromTransactionDto
            {
                BankTransactionId = recvTx.Id,
                CompanyId = company.Id,
                PartyType = "Customer",
                PartyId = customer.Id,
                BankAccountId = myrBankAccount.Id,
                PartyAccountId = arGl.Id,
                AgainstInvoiceId = si.Id,
            });

            var updatedSi = await siRepo.GetAsync(si.Id);
            updatedSi.AmountPaid.ShouldBe(300m);

            var jeQuery = await jeRepo.GetQueryableAsync();
            jeQuery.Any(j => j.ReferenceType == "PaymentEntry" && j.ReferenceId == recvResult.PaymentEntryId).ShouldBeTrue();

            var pleQuery = await pleRepo.GetQueryableAsync();
            pleQuery.Any(p => p.VoucherId == recvResult.PaymentEntryId && p.AgainstVoucherId == si.Id).ShouldBeTrue();
        });
    }

    [Fact]
    public async Task ReconcileAsync_RejectsDraftAndCrossCompanyVouchers()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var accountRepo = GetRequiredService<IRepository<Account, Guid>>();
            var peRepo = GetRequiredService<IRepository<PaymentEntry, Guid>>();
            var jeRepo = GetRequiredService<IRepository<JournalEntry, Guid>>();
            var fyRepo = GetRequiredService<IRepository<FiscalYear, Guid>>();
            var txRepo = GetRequiredService<IRepository<BankTransaction, Guid>>();
            var app = GetRequiredService<IBankReconciliationAppService>();

            var co1 = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "Recon Guard Co 1"), autoSave: true);
            var co2 = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "Recon Guard Co 2"), autoSave: true);
            var fy1 = await fyRepo.InsertAsync(
                new FiscalYear(Guid.NewGuid(), co1.Id, "FY-RG1", DateTime.Today.AddDays(-30), DateTime.Today.AddDays(30)), autoSave: true);

            var bank1 = await accountRepo.InsertAsync(new Account(Guid.NewGuid(), co1.Id, "1191", "Bank 1", AccountType.Asset), autoSave: true);
            var ar1 = await accountRepo.InsertAsync(new Account(Guid.NewGuid(), co1.Id, "1291", "AR 1", AccountType.Asset), autoSave: true);
            var bank2 = await accountRepo.InsertAsync(new Account(Guid.NewGuid(), co2.Id, "1192", "Bank 2", AccountType.Asset), autoSave: true);
            var ar2 = await accountRepo.InsertAsync(new Account(Guid.NewGuid(), co2.Id, "1292", "AR 2", AccountType.Asset), autoSave: true);

            var tx = await txRepo.InsertAsync(new BankTransaction(
                Guid.NewGuid(), co1.Id, bank1.Id, DateTime.Today, "Guard test line", 400m), autoSave: true);

            var draftPe = await peRepo.InsertAsync(new PaymentEntry(
                Guid.NewGuid(), co1.Id, PaymentType.Receive, DateTime.Today, 400m, ar1.Id, bank1.Id), autoSave: true);
            var draftPeEx = await Should.ThrowAsync<Volo.Abp.BusinessException>(() =>
                app.ReconcileAsync(new ReconcileBankTransactionDto { TransactionId = tx.Id, PaymentEntryId = draftPe.Id }));
            draftPeEx.Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);

            var draftJe = new JournalEntry(Guid.NewGuid(), co1.Id, fy1.Id, DateTime.Today);
            draftJe.AddLine(bank1.Id, 400m, true);
            draftJe.AddLine(ar1.Id, 400m, false);
            await jeRepo.InsertAsync(draftJe, autoSave: true);
            var draftJeEx = await Should.ThrowAsync<Volo.Abp.BusinessException>(() =>
                app.ReconcileAsync(new ReconcileBankTransactionDto { TransactionId = tx.Id, JournalEntryId = draftJe.Id }));
            draftJeEx.Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);

            var otherCoPe = new PaymentEntry(Guid.NewGuid(), co2.Id, PaymentType.Receive, DateTime.Today, 400m, ar2.Id, bank2.Id);
            otherCoPe.Submit();
            otherCoPe.Post();
            await peRepo.InsertAsync(otherCoPe, autoSave: true);
            var mismatchEx = await Should.ThrowAsync<Volo.Abp.BusinessException>(() =>
                app.ReconcileAsync(new ReconcileBankTransactionDto { TransactionId = tx.Id, PaymentEntryId = otherCoPe.Id }));
            mismatchEx.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
        });
    }

    [Fact]
    public async Task CreateInternalTransferAsync_ResolvesTargetBankAccountIdAndBlocksReconciledOrClosedPeriod()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var accountRepo = GetRequiredService<IRepository<Account, Guid>>();
            var bankAccountRepo = GetRequiredService<IRepository<BankAccount, Guid>>();
            var peRepo = GetRequiredService<IRepository<PaymentEntry, Guid>>();
            var fyRepo = GetRequiredService<IRepository<FiscalYear, Guid>>();
            var periodRepo = GetRequiredService<IRepository<AccountingPeriod, Guid>>();
            var txRepo = GetRequiredService<IRepository<BankTransaction, Guid>>();
            var app = GetRequiredService<IBankReconciliationAppService>();

            var txDate = DateTime.Today;
            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "Transfer Target Co"), autoSave: true);
            await fyRepo.InsertAsync(
                new FiscalYear(Guid.NewGuid(), company.Id, "FY-TRF", txDate.AddDays(-30), txDate.AddDays(30)), autoSave: true);

            var srcGl = await accountRepo.InsertAsync(new Account(Guid.NewGuid(), company.Id, "1181", "Src GL", AccountType.Asset), autoSave: true);
            var dstGl = await accountRepo.InsertAsync(new Account(Guid.NewGuid(), company.Id, "1182", "Dst GL", AccountType.Asset), autoSave: true);
            var expGl = await accountRepo.InsertAsync(new Account(Guid.NewGuid(), company.Id, "5182", "Fee GL", AccountType.Expense), autoSave: true);

            var srcBank = await bankAccountRepo.InsertAsync(new BankAccount(Guid.NewGuid(), company.Id, "Src Bank", srcGl.Id, "Maybank"), autoSave: true);
            var dstBank = await bankAccountRepo.InsertAsync(new BankAccount(Guid.NewGuid(), company.Id, "Dst Bank", dstGl.Id, "CIMB"), autoSave: true);

            // Passing dstBank.Id (BankAccount entity Id) resolves dstBank.AccountId (dstGl.Id) on PE
            var tx = await txRepo.InsertAsync(new BankTransaction(
                Guid.NewGuid(), company.Id, srcBank.Id, txDate, "Interbank transfer", -250m)
            {
                Withdrawal = 250m,
                ReferenceNumber = "ITX-RESOLVE-1",
            }, autoSave: true);

            var result = await app.CreateInternalTransferAsync(new CreateInternalTransferDto
            {
                BankTransactionId = tx.Id,
                TargetBankAccountGlId = dstBank.Id,
                CompanyId = company.Id,
            });

            var pe = await peRepo.GetAsync(result.PaymentEntryId);
            pe.PaidFromAccountId.ShouldBe(srcGl.Id);
            pe.PaidToAccountId.ShouldBe(dstGl.Id);

            // Re-running on already reconciled transaction is rejected
            var dupEx = await Should.ThrowAsync<Volo.Abp.BusinessException>(() =>
                app.CreateInternalTransferAsync(new CreateInternalTransferDto
                {
                    BankTransactionId = tx.Id,
                    TargetBankAccountGlId = dstBank.Id,
                    CompanyId = company.Id,
                }));
            dupEx.Code.ShouldBe("MyERP:02048");

            // Closed AccountingPeriod blocks CreateJournalEntryFromTransactionAsync
            var closedPeriod = new AccountingPeriod(Guid.NewGuid(), company.Id, "Closed JE Period", txDate.AddDays(-5), txDate.AddDays(5));
            closedPeriod.CloseDocumentType("JournalEntry");
            await periodRepo.InsertAsync(closedPeriod, autoSave: true);

            var feeTx = await txRepo.InsertAsync(new BankTransaction(
                Guid.NewGuid(), company.Id, srcBank.Id, txDate, "Bank charge", -15m)
            {
                Withdrawal = 15m,
            }, autoSave: true);

            await Should.ThrowAsync<Volo.Abp.BusinessException>(() =>
                app.CreateJournalEntryFromTransactionAsync(new CreateJEFromTransactionDto
                {
                    BankTransactionId = feeTx.Id,
                    CompanyId = company.Id,
                    SecondAccountId = expGl.Id,
                    VoucherType = JournalEntryVoucherType.BankEntry,
                }));
        });
    }

    [Fact]
    public async Task ImportTransactionAsync_RejectsZeroAmountAndCrossCompanyBankAccount()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var accountRepo = GetRequiredService<IRepository<Account, Guid>>();
            var bankAccountRepo = GetRequiredService<IRepository<BankAccount, Guid>>();
            var app = GetRequiredService<IBankReconciliationAppService>();

            var co1 = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "Import Guard Co 1"), autoSave: true);
            var co2 = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "Import Guard Co 2"), autoSave: true);
            var gl2 = await accountRepo.InsertAsync(new Account(Guid.NewGuid(), co2.Id, "1172", "Co2 Bank GL", AccountType.Asset), autoSave: true);
            var bank2 = await bankAccountRepo.InsertAsync(new BankAccount(Guid.NewGuid(), co2.Id, "Co2 Bank", gl2.Id, "RHB"), autoSave: true);

            var zeroEx = await Should.ThrowAsync<Volo.Abp.BusinessException>(() =>
                app.ImportTransactionAsync(new ImportBankTransactionDto
                {
                    CompanyId = co1.Id,
                    BankAccountId = Guid.NewGuid(),
                    TransactionDate = DateTime.Today,
                    Description = "Zero line",
                    Amount = 0m,
                }));
            zeroEx.Code.ShouldBe(MyERPDomainErrorCodes.AmountMustBePositive);

            var mismatchEx = await Should.ThrowAsync<Volo.Abp.BusinessException>(() =>
                app.ImportTransactionAsync(new ImportBankTransactionDto
                {
                    CompanyId = co1.Id,
                    BankAccountId = bank2.Id,
                    TransactionDate = DateTime.Today,
                    Description = "Cross company line",
                    Amount = 100m,
                }));
            mismatchEx.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
        });
    }
}
