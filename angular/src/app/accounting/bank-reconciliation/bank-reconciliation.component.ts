import { CompanyCurrencyPipe } from '../../shared/pipes/company-currency.pipe';
import { Component, inject, OnInit, signal, effect, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { Router } from '@angular/router';
import { BankReconciliationService } from '../../proxy/accounting/bank-reconciliation.service';
import type { BankTransactionDto, BankReconciliationSummaryDto, MatchCandidateDto, MirrorTransactionDto } from '../../proxy/accounting/models';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { SupplierService } from '../../proxy/purchasing/supplier.service';
import { AccountService } from '../../proxy/accounting/account.service';
import { BankAccountService } from '../../proxy/accounting/bank-account.service';
import { AccountSubType } from '../../proxy/accounting/account-sub-type.enum';
import { JournalEntryVoucherType, journalEntryVoucherTypeOptions } from '../../proxy/accounting/journal-entry-voucher-type.enum';
import { todayLocalDate } from '../../shared/utils/date-defaults.util';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-bank-reconciliation',
  standalone: true,
  imports: [CompanyCurrencyPipe, 
    CommonModule, FormsModule, PageModule, LocalizationPipe],
  templateUrl: './bank-reconciliation.component.html',
  changeDetection: ChangeDetectionStrategy.Eager,
  styleUrls: ['./bank-reconciliation.component.scss'],
})
export class BankReconciliationComponent implements OnInit {
  private service = inject(BankReconciliationService);
  private toaster = inject(ToasterService);
  companyContext = inject(CompanyContextService);
  private accountService = inject(AccountService);
  private bankAccountService = inject(BankAccountService);
  private initialized = false;
  private lastLoadedCompanyId = '';

  transactions = signal<BankTransactionDto[]>([]);
  summary = signal<BankReconciliationSummaryDto>({});
  openingBalance = signal<number | null>(null);
  totalCount = signal(0);
  isLoading = signal(false);
  isMatching = signal(false);

  // Match candidates for manual reconciliation
  matchCandidates = signal<MatchCandidateDto[]>([]);
  selectedTransactionId = signal<string | null>(null);
  showMatchPanel = signal(false);

  // Mirror transaction for internal transfer
  mirrorTransaction = signal<MirrorTransactionDto | null>(null);
  showTransferPanel = signal(false);
  transferTransactionId = signal<string | null>(null);
  transferTargetBankAccountId = signal<string>('');

  // Bank account selector
  bankAccounts = signal<any[]>([]);
  partyAccounts = signal<any[]>([]);
  allPostingAccounts = signal<any[]>([]);
  voucherTypeOptions = journalEntryVoucherTypeOptions;
  bankAccountId = '';
  reconciledFilter: '' | 'false' | 'true' = '';

  // Date range filter
  fromDate = '';
  toDate = '';

  constructor() {
    effect(() => {
      const cid = this.companyContext.currentCompanyId() ?? '';
      if (this.initialized && cid && cid !== this.lastLoadedCompanyId) {
        this.lastLoadedCompanyId = cid;
        this.bankAccountId = '';
        this.loadBankAccounts();
        this.loadPartyAccounts();
      }
    });
  }

  ngOnInit(): void {
    this.initialized = true;
    this.companyContext.load();
    this.lastLoadedCompanyId = this.companyContext.currentCompanyId() ?? '';
    this.loadBankAccounts();
    this.loadPartyAccounts();
  }

  loadBankAccounts(): void {
    const companyId = this.companyContext.currentCompanyId() || '';
    this.bankAccountService.getList({
      companyId: companyId || undefined,
      isCompanyAccount: true,
      skipCount: 0,
      maxResultCount: 200,
      sorting: 'accountName asc',
    }).subscribe({
      next: (res) => {
        const bankAccts = (res.items ?? []).filter((a: any) =>
          !a.isDisabled && (!companyId || !a.companyId || a.companyId === companyId)
        );
        this.bankAccounts.set(bankAccts);
        // Auto-select if only one bank account
        if (bankAccts.length === 1 && !this.bankAccountId) {
          this.bankAccountId = bankAccts[0].id ?? '';
          this.onBankAccountChanged();
        }
      },
      error: (err) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  loadPartyAccounts(): void {
    const companyId = this.companyContext.currentCompanyId() || '';
    this.accountService.getList({ companyId: companyId || undefined, skipCount: 0, maxResultCount: 500, sorting: '' } as any).subscribe({
      next: (res) => {
        const items = (res.items ?? []).filter(
          (a: any) => !a.isGroup && (!companyId || !a.companyId || a.companyId === companyId)
        );
        const partyAccts = items.filter((a: any) =>
          a.accountSubType === AccountSubType.AccountsReceivable
          || a.accountSubType === AccountSubType.AccountsPayable
        );
        this.partyAccounts.set(partyAccts);
        this.allPostingAccounts.set(items);
      },
      error: (err) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  onBankAccountChanged(): void {
    if (this.fromDate && this.toDate && this.fromDate > this.toDate) {
      this.toaster.error('::FromDateCannotBeGreaterThanToDate');
      return;
    }
    if (this.bankAccountId) {
      this.loadTransactions(0, 20);
      this.loadSummary();
      this.loadOpeningBalance();
    } else {
      this.openingBalance.set(null);
    }
  }

  loadOpeningBalance(): void {
    if (!this.bankAccountId) return;
    const tillDate = this.fromDate || todayLocalDate();
    this.service.getAccountOpeningBalance(this.bankAccountId, tillDate).subscribe({
      next: bal => this.openingBalance.set(bal),
      error: (err: any) => {
        this.openingBalance.set(null);
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      },
    });
  }

  loadTransactions(skipCount: number, maxResultCount: number): void {
    if (!this.bankAccountId) return;
    if (this.fromDate && this.toDate && this.fromDate > this.toDate) {
      this.toaster.error('::FromDateCannotBeGreaterThanToDate');
      return;
    }
    this.isLoading.set(true);
    this.service.getTransactions({
      bankAccountId: this.bankAccountId,
      isReconciled: this.reconciledFilter === '' ? undefined : this.reconciledFilter === 'true',
      dateFrom: this.fromDate ? this.fromDate : undefined,
      dateTo: this.toDate ? this.toDate : undefined,
      skipCount,
      maxResultCount,
      sorting: 'transactionDate DESC',
    }).subscribe({
      next: (result) => {
        this.transactions.set(result.items ?? []);
        this.totalCount.set(result.totalCount ?? 0);
        this.isLoading.set(false);
      },
      error: (err: any) => {
        this.isLoading.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadTransactions'));
      },
    });
  }

  loadSummary(): void {
    this.service.getSummary(this.bankAccountId).subscribe({
      next: (s) => this.summary.set(s),
    });
  }

  reconcile(transactionId: string): void {
    const companyId = this.companyContext.currentCompanyId();
    if (!companyId) {
      this.toaster.warn('::PleaseSelectCompanyFirst');
      return;
    }
    this.selectedTransactionId.set(transactionId);
    this.showMatchPanel.set(true);
    this.matchCandidates.set([]);

    this.service.getMatchCandidates(transactionId, companyId).subscribe({
      next: (candidates) => this.matchCandidates.set(candidates),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadMatchCandidates')),
    });
  }

  selectCandidate(candidate: MatchCandidateDto): void {
    const txId = this.selectedTransactionId();
    if (!txId) return;

    this.service.reconcile({
      transactionId: txId,
      paymentEntryId: candidate.voucherType === 'JournalEntry' ? null : candidate.paymentEntryId,
      journalEntryId: candidate.voucherType === 'JournalEntry' ? candidate.journalEntryId : null,
      matchedDocumentRef: candidate.paymentNumber ?? undefined,
    }).subscribe({
      next: (updated) => {
        this.transactions.update(txs => txs.map(t => t.id === txId ? updated : t));
        this.showMatchPanel.set(false);
        this.toaster.success('::SuccessfullyReconciled');
        this.loadSummary();
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::ReconcileFailed')),
    });
  }

  closeMatchPanel(): void {
    this.showMatchPanel.set(false);
    this.selectedTransactionId.set(null);
  }

  unreconcile(id: string): void {
    this.service.unreconcile(id).subscribe({
      next: (updated) => {
        this.transactions.update(txs => txs.map(t => t.id === id ? updated : t));
        this.toaster.success('::SuccessfullyUnreconciled');
        this.loadSummary();
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::UnreconcileFailed')),
    });
  }

  onPageChange(event: any): void {
    this.loadTransactions(event.pageIndex * event.pageSize, event.pageSize);
  }

  autoMatch(): void {
    if (!this.bankAccountId) {
      this.toaster.warn('::SelectBankAccountToViewTransactions');
      return;
    }
    const companyId = this.companyContext.currentCompanyId();
    this.isMatching.set(true);
    this.service.autoMatch(this.bankAccountId, companyId).subscribe({
      next: (result: any) => {
        this.isMatching.set(false);
        const matched = result.matchedCount ?? 0;
        const partial = result.partiallyReconciledCount ?? 0;
        if (matched > 0 || partial > 0) {
          let msg = `${matched} reconciled`;
          if (partial > 0) msg += `, ${partial} partially reconciled`;
          this.toaster.success(msg);
          this.loadTransactions(0, 20);
          this.loadSummary();
        } else {
          this.toaster.info('::NoNewMatchesFound');
        }
      },
      error: (err: any) => {
        this.isMatching.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::AutoMatchFailed'));
      },
    });
  }

  /** Other active company bank accounts eligible as internal transfer target */
  get transferTargetBankAccounts(): any[] {
    return this.bankAccounts().filter(a => a.id !== this.bankAccountId);
  }

  /** Search for mirror transaction and show internal transfer panel */
  createTransfer(transactionId: string): void {
    this.transferTransactionId.set(transactionId);
    this.mirrorTransaction.set(null);
    this.transferTargetBankAccountId.set('');
    this.showTransferPanel.set(true);

    this.service.searchForMirrorTransaction(transactionId).subscribe({
      next: (mirror) => {
        this.mirrorTransaction.set(mirror ?? null);
        if (mirror?.bankAccountId && mirror.bankAccountId !== this.bankAccountId) {
          this.transferTargetBankAccountId.set(mirror.bankAccountId);
        }
      },
      error: (err) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  /** Execute internal transfer creation */
  confirmTransfer(targetBankAccountGlId?: string): void {
    const txId = this.transferTransactionId();
    const companyId = this.companyContext.currentCompanyId();
    const selectedTargetId = targetBankAccountGlId || this.transferTargetBankAccountId();
    if (!txId || !companyId || !selectedTargetId) {
      this.toaster.warn('::PleaseFillAllRequiredFields');
      return;
    }

    const matchedTarget = this.bankAccounts().find(a => a.id === selectedTargetId);
    const resolvedTargetGlId = matchedTarget?.accountId || selectedTargetId;

    const mirror = this.mirrorTransaction();
    this.service.createInternalTransfer({
      bankTransactionId: txId,
      targetBankAccountGlId: resolvedTargetGlId,
      companyId,
      mirrorTransactionId: mirror?.transactionId,
    }).subscribe({
      next: () => {
        this.toaster.success('::SuccessfullyCreated');
        this.showTransferPanel.set(false);
        this.transferTargetBankAccountId.set('');
        this.loadTransactions(0, 20);
        this.loadSummary();
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToCreateTransfer')),
    });
  }

  closeTransferPanel(): void {
    this.showTransferPanel.set(false);
    this.transferTransactionId.set(null);
    this.transferTargetBankAccountId.set('');
  }

  // --- Create Payment Entry from Transaction ---
  private bankReconciliationService = inject(BankReconciliationService);
  private router = inject(Router);
  private customerService = inject(CustomerService);
  private supplierService = inject(SupplierService);

  showCreatePePanel = signal(false);
  createPeTransaction = signal<BankTransactionDto | null>(null);
  pePartyType = signal<'Customer' | 'Supplier'>('Customer');
  pePartyId = signal<string>('');
  peBankAccountId = signal<string>('');
  pePartyAccountId = signal<string>('');
  peAgainstInvoiceId = signal<string>('');
  isCreatingPe = signal(false);

  customers = signal<{ id: string; name: string }[]>([]);
  suppliers = signal<{ id: string; name: string }[]>([]);
  private pePartyLookupEpoch = 0;

  /** Party accounts filtered by selected Party Type (AR for Customer, AP for Supplier) */
  get filteredPartyAccounts(): any[] {
    const expectedSubType = this.pePartyType() === 'Customer'
      ? AccountSubType.AccountsReceivable
      : AccountSubType.AccountsPayable;
    return this.partyAccounts().filter(a => a.accountSubType === expectedSubType);
  }

  onPePartyTypeChange(partyType: 'Customer' | 'Supplier'): void {
    if (this.pePartyType() === partyType) return;
    this.pePartyLookupEpoch++;
    this.pePartyType.set(partyType);
    this.pePartyId.set('');
    this.pePartyAccountId.set('');
  }

  private ensurePartiesLoaded(): void {
    if (this.customers().length === 0) {
      this.customerService.getList({ skipCount: 0, maxResultCount: 200 }).subscribe({
        next: (r) => this.customers.set((r.items ?? []).map((c: any) => ({ id: c.id, name: c.customerName || c.name || c.id }))),
      });
    }
    if (this.suppliers().length === 0) {
      this.supplierService.getList({ skipCount: 0, maxResultCount: 200 }).subscribe({
        next: (r) => this.suppliers.set((r.items ?? []).map((s: any) => ({ id: s.id, name: s.supplierName || s.name || s.id }))),
      });
    }
  }

  /** Open the Create PE panel for an unreconciled transaction */
  openCreatePayment(tx: BankTransactionDto): void {
    this.pePartyLookupEpoch++;
    this.createPeTransaction.set(tx);
    this.showCreatePePanel.set(true);
    // Per ERPNext PR #71651: prefill party type and party from the bank transaction when present,
    // falling back to transaction direction when unset.
    const txWithParty = tx as BankTransactionDto & { partyType?: string | null; partyId?: string | null };
    const prefilledPartyType: 'Customer' | 'Supplier' =
      txWithParty.partyType === 'Customer' || txWithParty.partyType === 'Supplier'
        ? txWithParty.partyType
        : ((tx.amount ?? 0) > 0 ? 'Customer' : 'Supplier');
    this.pePartyType.set(prefilledPartyType);
    this.peBankAccountId.set(tx.bankAccountId?.toString() ?? this.bankAccountId);
    this.pePartyId.set(txWithParty.partyId ?? '');
    this.pePartyAccountId.set('');
    this.peAgainstInvoiceId.set('');

    this.ensurePartiesLoaded();
  }

  /**
   * Returns current party lookup epoch so callers can stamp async party-details requests (ERPNext PR #71651).
   */
  beginPartyLookup(): number {
    return ++this.pePartyLookupEpoch;
  }

  /**
   * Applies an async party-account lookup result only when the modal is still open on the same
   * lookup epoch and party, without overwriting an account the user manually picked while the
   * lookup was running (ERPNext PR #71651 commits cc9bdf3e61 & aceaf5ceef).
   */
  applyPartyLookupDefaultAccount(
    expectedPartyType: 'Customer' | 'Supplier',
    expectedPartyId: string,
    initialAccountId: string,
    resolvedAccountId: string | null | undefined,
    lookupEpoch: number,
  ): boolean {
    if (
      !this.showCreatePePanel()
      || lookupEpoch !== this.pePartyLookupEpoch
      || this.pePartyType() !== expectedPartyType
      || this.pePartyId() !== expectedPartyId
    ) {
      return false;
    }

    if (resolvedAccountId && this.pePartyAccountId() === initialAccountId) {
      this.pePartyAccountId.set(resolvedAccountId);
      return true;
    }
    return false;
  }

  /** Execute the Create PE from Transaction API call */
  confirmCreatePayment(): void {
    const tx = this.createPeTransaction();
    const companyId = this.companyContext.currentCompanyId();
    if (!tx || !companyId || !this.pePartyId() || !this.peBankAccountId() || !this.pePartyAccountId()) {
      this.toaster.warn('::PleaseFillAllRequiredFields');
      return;
    }

    this.isCreatingPe.set(true);
    this.bankReconciliationService.createPaymentEntryFromTransaction({
      bankTransactionId: tx.id,
      companyId,
      partyType: this.pePartyType(),
      partyId: this.pePartyId(),
      bankAccountId: this.peBankAccountId(),
      partyAccountId: this.pePartyAccountId(),
      againstInvoiceId: this.peAgainstInvoiceId() || undefined,
    }).subscribe({
      next: (result) => {
        this.isCreatingPe.set(false);
        this.showCreatePePanel.set(false);
        this.toaster.success(
          `Payment ${result.paymentNumber} created (${result.paymentType}, ${result.amount.toFixed(2)}). Auto-reconciled.`
        );
        this.loadTransactions(0, 20);
        this.loadSummary();
      },
      error: (err) => {
        this.isCreatingPe.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::FailedToCreatePaymentEntry'));
      },
    });
  }

  closeCreatePePanel(): void {
    this.pePartyLookupEpoch++;
    this.showCreatePePanel.set(false);
    this.createPeTransaction.set(null);
  }

  // --- Create Journal Entry from Transaction ---
  showCreateJePanel = signal(false);
  createJeTransaction = signal<BankTransactionDto | null>(null);
  jeSecondAccountId = signal<string>('');
  jeVoucherType = signal<JournalEntryVoucherType>(JournalEntryVoucherType.BankEntry);
  jeCostCenterId = signal<string>('');
  jeNarration = signal<string>('');
  jePartyType = signal<'Customer' | 'Supplier'>('Customer');
  jePartyId = signal<string>('');
  isCreatingJe = signal(false);

  get jeSecondAccountRequiresParty(): boolean {
    const acct = this.allPostingAccounts().find(a => a.id === this.jeSecondAccountId());
    return acct?.accountSubType === AccountSubType.AccountsReceivable
      || acct?.accountSubType === AccountSubType.AccountsPayable;
  }

  onJeSecondAccountChange(accountId: string): void {
    this.jeSecondAccountId.set(accountId);
    const acct = this.allPostingAccounts().find(a => a.id === accountId);
    if (acct?.accountSubType === AccountSubType.AccountsReceivable) {
      this.jePartyType.set('Customer');
      this.jePartyId.set('');
      this.ensurePartiesLoaded();
    } else if (acct?.accountSubType === AccountSubType.AccountsPayable) {
      this.jePartyType.set('Supplier');
      this.jePartyId.set('');
      this.ensurePartiesLoaded();
    } else {
      this.jePartyId.set('');
    }
  }

  /** Open the Create JE panel for an unreconciled transaction */
  openCreateJournal(tx: BankTransactionDto): void {
    this.createJeTransaction.set(tx);
    this.jeSecondAccountId.set('');
    this.jeVoucherType.set(JournalEntryVoucherType.BankEntry);
    this.jeCostCenterId.set('');
    this.jeNarration.set(tx.description || '');
    this.jePartyType.set((tx.amount ?? 0) > 0 ? 'Customer' : 'Supplier');
    this.jePartyId.set('');
    this.showCreatePePanel.set(false);
    this.showTransferPanel.set(false);
    this.showMatchPanel.set(false);
    this.showCreateJePanel.set(true);
  }

  /** Execute the Create JE from Transaction API call */
  confirmCreateJournal(): void {
    const tx = this.createJeTransaction();
    const companyId = this.companyContext.currentCompanyId();
    const requiresParty = this.jeSecondAccountRequiresParty;
    if (!tx || !companyId || !this.jeSecondAccountId() || (requiresParty && !this.jePartyId())) {
      this.toaster.warn('::PleaseFillAllRequiredFields');
      return;
    }

    this.isCreatingJe.set(true);
    this.bankReconciliationService.createJournalEntryFromTransaction({
      bankTransactionId: tx.id,
      companyId,
      secondAccountId: this.jeSecondAccountId(),
      voucherType: this.jeVoucherType(),
      costCenterId: this.jeCostCenterId() || undefined,
      narration: this.jeNarration()?.trim() || undefined,
      partyType: requiresParty ? this.jePartyType() : undefined,
      partyId: requiresParty ? this.jePartyId() : undefined,
    }).subscribe({
      next: (result) => {
        this.isCreatingJe.set(false);
        this.showCreateJePanel.set(false);
        this.toaster.success(
          `Journal Entry ${result.entryNumber} created (${result.voucherType}, ${result.amount.toFixed(2)}). Auto-reconciled.`
        );
        this.loadTransactions(0, 20);
        this.loadSummary();
      },
      error: (err) => {
        this.isCreatingJe.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::FailedToCreateJournalEntry'));
      },
    });
  }

  closeCreateJePanel(): void {
    this.showCreateJePanel.set(false);
    this.createJeTransaction.set(null);
  }

  // --- Manually import a single bank transaction ---
  showAddTransactionPanel = signal(false);
  isAddingTransaction = signal(false);
  newTransactionDate = todayLocalDate();
  newTransactionDescription = '';
  newTransactionAmount = 0;
  newTransactionReference = '';

  openAddTransaction(): void {
    this.newTransactionDate = todayLocalDate();
    this.newTransactionDescription = '';
    this.newTransactionAmount = 0;
    this.newTransactionReference = '';
    this.showAddTransactionPanel.set(true);
  }

  confirmAddTransaction(): void {
    const companyId = this.companyContext.currentCompanyId();
    if (!companyId || !this.bankAccountId || !this.newTransactionDescription.trim() || !this.newTransactionAmount) {
      this.toaster.warn('::PleaseFillAllRequiredFields');
      return;
    }

    this.isAddingTransaction.set(true);
    this.service.importTransaction({
      companyId,
      bankAccountId: this.bankAccountId,
      transactionDate: this.newTransactionDate,
      description: this.newTransactionDescription.trim(),
      amount: this.newTransactionAmount,
      referenceNumber: this.newTransactionReference.trim() || undefined,
    }).subscribe({
      next: () => {
        this.isAddingTransaction.set(false);
        this.showAddTransactionPanel.set(false);
        this.toaster.success('::SuccessfullyCreated');
        this.loadTransactions(0, 20);
        this.loadSummary();
      },
      error: (err: any) => {
        this.isAddingTransaction.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::FailedToImportTransaction'));
      },
    });
  }

  closeAddTransactionPanel(): void {
    this.showAddTransactionPanel.set(false);
  }
}
