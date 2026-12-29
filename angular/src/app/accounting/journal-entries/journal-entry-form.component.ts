import { ChangeDetectorRef, Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ReactiveFormsModule, FormsModule, FormBuilder, FormArray, Validators } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { AccountService } from '../../proxy/accounting/account.service';
import { JournalEntryService } from '../../proxy/accounting/journal-entry.service';
import { JournalEntryTemplateService } from '../../proxy/accounting/journal-entry-template.service';
import { FiscalYearService } from '../../proxy/accounting/fiscal-year.service';
import { CompanyService } from '../../proxy/core/company.service';
import type {
  AccountDto,
  CreateJournalEntryDto,
  CreateJournalEntryLineDto,
  JournalEntryTemplateDto,
} from '../../proxy/accounting/models';
import type { CompanyDto } from '../../proxy/core/models';

import { AutoValidationDirective } from '../../shared/directives/auto-validation.directive';
import { SaveShortcutDirective } from '../../shared/directives/save-shortcut.directive';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { todayLocalDate } from '../../shared/utils/date-defaults.util';
import { LinkPickerComponent } from '../../shared/components/link-picker/link-picker.component';
import { map, Observable } from 'rxjs';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

/**
 * Journal Entry voucher types — per ERPNext's 18 voucher_type values.
 * Each type determines validation rules and which accounts can be debited/credited.
 */
const VOUCHER_TYPES: { value: number; key: string }[] = [
  { value: 0, key: 'JournalEntry' },
  { value: 1, key: 'InterCompanyJournalEntry' },
  { value: 2, key: 'BankEntry' },
  { value: 3, key: 'CashEntry' },
  { value: 4, key: 'CreditCardEntry' },
  { value: 5, key: 'DebitNote' },
  { value: 6, key: 'CreditNote' },
  { value: 7, key: 'ContraEntry' },
  { value: 8, key: 'ExciseEntry' },
  { value: 9, key: 'WriteOffEntry' },
  { value: 10, key: 'OpeningEntry' },
  { value: 11, key: 'DepreciationEntry' },
  { value: 12, key: 'ExchangeRateRevaluation' },
  { value: 13, key: 'ExchangeGainOrLoss' },
  { value: 14, key: 'DeferredRevenue' },
  { value: 15, key: 'DeferredExpense' },
];

@Component({
  selector: 'app-journal-entry-form',
  standalone: true,
  imports: [
    CommonModule,
    ReactiveFormsModule,
    FormsModule,
    PageModule,
    LocalizationPipe,
    AutoValidationDirective,
    SaveShortcutDirective,
    LinkPickerComponent],
  templateUrl: './journal-entry-form.component.html',
  changeDetection: ChangeDetectionStrategy.Eager,
  styleUrls: ['./journal-entry-form.component.scss'],
})
export class JournalEntryFormComponent implements OnInit {
  private fb = inject(FormBuilder);
  private route = inject(ActivatedRoute);
  private router = inject(Router);
  private accountService = inject(AccountService);
  private journalEntryService = inject(JournalEntryService);
  private templateService = inject(JournalEntryTemplateService);
  private companyService = inject(CompanyService);
  private fiscalYearService = inject(FiscalYearService);
  private toaster = inject(ToasterService);
  private companyContext = inject(CompanyContextService);
  private cdr = inject(ChangeDetectorRef);

  companies = signal<CompanyDto[]>([]);
  saving = signal(false);
  loadingDocTemplate = signal(false);
  templates = signal<JournalEntryTemplateDto[]>([]);
  voucherTypes = VOUCHER_TYPES;
  sourceDocType = 'SalesInvoice';
  sourceDocId = '';
  isEditMode = false;
  entityId: string | null = null;

  form = this.fb.group({
    companyId: [''],
    voucherType: [0],
    entryDate: [todayLocalDate(), Validators.required],
    reference: [''],
    narration: [''],
    // Per ERPNext Journal Entry: rows on an account in another currency need this switched on.
    isMultiCurrency: [false],
    lines: this.fb.array([]),
  });
  get lines(): FormArray {
    return this.form.get('lines') as FormArray;
  }

  /** Totals are in company currency: each row's amount in its account currency times its rate. */
  get totalDebit(): number {
    return Math.round(this.lines.controls.reduce((sum, _, i) => sum + this.companyAmount(i, 'debit'), 0) * 100) / 100;
  }

  get totalCredit(): number {
    return Math.round(this.lines.controls.reduce((sum, _, i) => sum + this.companyAmount(i, 'credit'), 0) * 100) / 100;
  }

  get companyCurrency(): string {
    const companyId = this.form.get('companyId')?.value;
    return this.companies().find(c => c.id === companyId)?.currencyCode || '';
  }

  get isMultiCurrency(): boolean {
    return !!this.form.get('isMultiCurrency')?.value;
  }

  /**
   * Per ERPNext PR #65261 (commit eb610ea5a9): Exchange Gain Or Loss journals in multi-currency
   * mode adjust company-currency and account-currency amounts independently (e.g. zero foreign balance).
   */
  get isExchangeGainOrLossMultiCurrency(): boolean {
    return Number(this.form.get('voucherType')?.value) === 13 && this.isMultiCurrency;
  }

  /** A row is foreign when its account's currency is known and differs from the company's. */
  isForeignRow(index: number): boolean {
    const currency = this.lines.at(index).get('accountCurrency')?.value;
    return !!currency && !!this.companyCurrency && currency !== this.companyCurrency;
  }

  /** Company currency value of a row's debit or credit (preserved independently for multi-currency Exchange Gain Or Loss). */
  companyAmount(index: number, side: 'debit' | 'credit'): number {
    const row = this.lines.at(index);
    if (this.isExchangeGainOrLossMultiCurrency && this.isForeignRow(index)) {
      const baseField = side === 'debit' ? 'baseDebit' : 'baseCredit';
      return Math.round((Number(row.get(baseField)?.value) || 0) * 100) / 100;
    }
    const amount = Number(row.get(side)?.value) || 0;
    const rate = this.isForeignRow(index) ? Number(row.get('exchangeRate')?.value) || 0 : 1;
    return Math.round(amount * rate * 100) / 100;
  }

  get difference(): number {
    return Math.round((this.totalDebit - this.totalCredit) * 100) / 100;
  }

  get isBalanced(): boolean {
    return Math.abs(this.difference) < 0.01;
  }

  ngOnInit(): void {
    const cid = this.companyContext.currentCompanyId();
    if (cid && !this.form.get('companyId')?.value) this.form.patchValue({ companyId: cid });

    this.companyService.getList({ skipCount: 0, maxResultCount: 100, sorting: '' })
      .subscribe({
        next: (res) => this.companies.set(res.items ?? []),
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });

    if (cid) {
      this.templateService.getList({ companyId: cid, maxResultCount: 100 } as any)
        .subscribe({
          next: (res) => this.templates.set((res.items ?? []).filter(t => t.isActive)),
          error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
        });
    }

    const editId = this.route.snapshot?.paramMap?.get('id');
    if (editId) {
      this.isEditMode = true;
      this.entityId = editId;
      this.loadForEdit(editId);
      return;
    }

    const qType = this.route.snapshot?.queryParamMap?.get('documentType');
    const qId = this.route.snapshot?.queryParamMap?.get('documentId');
    if (qType && qId) {
      this.sourceDocType = qType;
      this.sourceDocId = qId;
      this.loadFromSourceDocument(qType, qId);
    }
  }

  private loadForEdit(id: string): void {
    this.journalEntryService.get(id).subscribe({
      next: (je: any) => {
        if (je.status && je.status !== 'Draft') {
          this.toaster.error('::OnlyDraftDocumentsCanBeEdited');
          this.router.navigate(['/accounting/journal-entries', id]);
          return;
        }
        this.form.patchValue({
          companyId: je.companyId || this.form.get('companyId')?.value || '',
          voucherType: je.voucherType ?? 0,
          entryDate: je.postingDate ? String(je.postingDate).substring(0, 10) : todayLocalDate(),
          reference: je.referenceNumber ?? '',
          narration: je.narration ?? '',
          isMultiCurrency: !!je.isMultiCurrency,
        });
        while (this.lines.length) this.lines.removeAt(0);
        for (const line of je.lines ?? []) {
          const isDebit = !!line.isDebit;
          const baseAmt = Number(line.amount ?? 0);
          const acctAmt = line.amountInAccountCurrency != null && Number(line.amountInAccountCurrency) !== 0
            ? Number(line.amountInAccountCurrency)
            : baseAmt;
          const rate = line.exchangeRate != null && Number(line.exchangeRate) > 0 ? Number(line.exchangeRate) : 1;
          this.lines.push(this.fb.group({
            accountId: [line.accountId ?? '', Validators.required],
            accountName: [line.accountName ?? ''],
            accountCurrency: [line.accountCurrency ?? ''],
            exchangeRate: [rate, [Validators.min(0)]],
            fetchedExchangeRate: [rate as number | null],
            debit: [isDebit ? acctAmt : 0, [Validators.min(0)]],
            credit: [!isDebit ? acctAmt : 0, [Validators.min(0)]],
            baseDebit: [isDebit ? baseAmt : 0, [Validators.min(0)]],
            baseCredit: [!isDebit ? baseAmt : 0, [Validators.min(0)]],
          }));
        }
        this.form.markAsPristine();
        this.cdr.markForCheck();
      },
      error: (err: any) => {
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
        this.router.navigate(['/accounting/journal-entries']);
      },
    });
  }

  loadFromSourceDocument(documentType: string = this.sourceDocType, documentId: string = this.sourceDocId): void {
    const id = documentId.trim();
    if (!documentType || !id) return;
    this.loadingDocTemplate.set(true);
    this.journalEntryService.getJournalEntryTemplate(documentType, id).subscribe({
      next: (tpl) => {
        this.loadingDocTemplate.set(false);
        this.form.patchValue({
          companyId: tpl.companyId || this.form.get('companyId')?.value,
          voucherType: tpl.voucherType ?? 0,
          entryDate: tpl.postingDate ? tpl.postingDate.substring(0, 10) : this.form.get('entryDate')?.value,
          reference: tpl.referenceNumber ?? '',
          narration: tpl.narration ?? '',
        });
        while (this.lines.length) this.lines.removeAt(0);
        for (const line of tpl.lines ?? []) {
          this.lines.push(this.fb.group({
            accountId: [line.accountId ?? '', Validators.required],
            accountName: [''],
            accountCurrency: [''],
            exchangeRate: [1, [Validators.min(0)]],
            fetchedExchangeRate: [null as number | null],
            debit: [line.isDebit ? (line.amount ?? 0) : 0, [Validators.min(0)]],
            credit: [!line.isDebit ? (line.amount ?? 0) : 0, [Validators.min(0)]],
            baseDebit: [line.isDebit ? (line.amount ?? 0) : 0, [Validators.min(0)]],
            baseCredit: [!line.isDebit ? (line.amount ?? 0) : 0, [Validators.min(0)]],
          }));
          if (line.accountId) this.loadAccountDetails(this.lines.length - 1, line.accountId);
        }
        this.toaster.success('::SuccessfullyUpdated');
      },
      error: (err: any) => {
        this.loadingDocTemplate.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      },
    });
  }

  loadTemplate(templateId: string): void {
    if (!templateId) return;
    this.templateService.get(templateId).subscribe(t => {
      this.form.patchValue({ voucherType: t.voucherType });
      while (this.lines.length) this.lines.removeAt(0);
      for (const line of t.lines ?? []) {
        this.lines.push(this.fb.group({
          accountId: [line.accountId, Validators.required],
          accountName: [line.accountName ?? ''],
          accountCurrency: [''],
          exchangeRate: [1, [Validators.min(0)]],
          fetchedExchangeRate: [null as number | null],
          debit: [line.isDebit ? (line.defaultAmount ?? 0) : 0, [Validators.min(0)]],
          credit: [!line.isDebit ? (line.defaultAmount ?? 0) : 0, [Validators.min(0)]],
          baseDebit: [line.isDebit ? (line.defaultAmount ?? 0) : 0, [Validators.min(0)]],
          baseCredit: [!line.isDebit ? (line.defaultAmount ?? 0) : 0, [Validators.min(0)]],
        }));
        if (line.accountId) this.loadAccountDetails(this.lines.length - 1, line.accountId);
      }
    });
  }

  addLine(): void {
    this.lines.push(this.fb.group({
      accountId: ['', Validators.required],
      accountName: [''],
      accountCurrency: [''],
      exchangeRate: [1, [Validators.min(0)]],
      fetchedExchangeRate: [null as number | null],
      debit: [0, [Validators.min(0)]],
      credit: [0, [Validators.min(0)]],
      baseDebit: [0, [Validators.min(0)]],
      baseCredit: [0, [Validators.min(0)]],
    }));
  }

  removeLine(index: number): void {
    this.lines.removeAt(index);
  }

  accountSearchFn = (filter: string): Observable<AccountDto[]> => {
    const cid = this.form.get('companyId')?.value || this.companyContext.currentCompanyId() || '';
    return this.accountService
      .getList({ filter, companyId: cid || undefined, skipCount: 0, maxResultCount: 20, sorting: '' } as any)
      .pipe(
        map(res =>
          (res.items ?? []).filter((a: any) => !a.isGroup && (!cid || !a.companyId || a.companyId === cid))
        )
      );
  };
  accountGetByIdFn = (id: string) => this.accountService.get(id);
  accountDisplayFn = (a: AccountDto | null) => a ? `${a.accountCode} — ${a.accountName}` : '';

  onAccountLinkSelected(index: number, account: AccountDto | null): void {
    const row = this.lines.at(index);
    row.get('accountName')?.setValue(account?.accountName ?? '');
    if (account?.id) {
      this.loadAccountDetails(index, account.id);
    } else {
      row.patchValue({ accountCurrency: '', exchangeRate: 1, fetchedExchangeRate: null });
    }
  }

  /**
   * Per ERPNext PR #70283 & PR #70447: changing posting date refreshes fetched exchange rates on
   * multi-currency rows, skipping Exchange Rate Revaluation (12), Exchange Gain Or Loss (13), and
   * Reversal (16) journals, while keeping any exchange rate the user explicitly customized.
   */
  onPostingDateChange(): void {
    if (!this.isMultiCurrency || !this.form.get('entryDate')?.value) return;
    const voucherType = Number(this.form.get('voucherType')?.value);
    if (voucherType === 12 || voucherType === 13 || voucherType === 16) return;
    for (let i = 0; i < this.lines.length; i++) {
      const row = this.lines.at(i);
      const accountId = row.get('accountId')?.value;
      if (!accountId) continue;
      const fetched = row.get('fetchedExchangeRate')?.value;
      const current = Number(row.get('exchangeRate')?.value) || 0;
      const userCustomized = fetched != null && current !== 0 && current !== 1 && Math.abs(current - Number(fetched)) > 1e-6;
      if (!userCustomized) {
        this.loadAccountDetails(i, accountId, true);
      }
    }
  }

  /**
   * Per ERPNext PR #70283: always fill company currency debit/credit from account-currency amounts
   * and exchange rate (including on Exchange Gain Or Loss journals), while baseDebit/baseCredit
   * remain directly editable for zero-foreign-balance adjustments.
   */
  syncCompanyCurrencyAmounts(index: number): void {
    const row = this.lines.at(index);
    if (!row) return;
    const rate = this.isForeignRow(index) ? Number(row.get('exchangeRate')?.value) || 0 : 1;
    const debit = Number(row.get('debit')?.value) || 0;
    const credit = Number(row.get('credit')?.value) || 0;
    row.patchValue(
      {
        baseDebit: Math.round(debit * rate * 100) / 100,
        baseCredit: Math.round(credit * rate * 100) / 100,
      },
      { emitEvent: false },
    );
  }

  /**
   * Per ERPNext get_account_details_and_party_type: picking an account brings its currency and
   * the exchange rate for the posting date. A foreign currency account switches Multi Currency on.
   */
  private loadAccountDetails(index: number, accountId: string, forceRefreshRate = false): void {
    const { companyId, entryDate } = this.form.getRawValue();
    if (!companyId || !entryDate) return;
    const currentRow = this.lines.at(index);
    const prevCurrency = currentRow?.get('accountCurrency')?.value ?? '';
    const prevRate = Number(currentRow?.get('exchangeRate')?.value) || 0;
    this.journalEntryService.getAccountDetails(companyId, accountId, entryDate).subscribe({
      next: details => {
        const row = this.lines.at(index);
        if (!row || row.get('accountId')?.value !== accountId) return;
        const nextCurrency = details.accountCurrency ?? '';
        // Per ERPNext PR #67962: keep custom exchange rate only while account currency stays the same
        const keepCustomRate =
          !forceRefreshRate &&
          !!prevCurrency &&
          nextCurrency === prevCurrency &&
          prevRate !== 0 &&
          prevRate !== 1;
        const resolvedRate = details.exchangeRate ?? 1;
        row.patchValue({
          accountCurrency: nextCurrency,
          exchangeRate: keepCustomRate ? prevRate : resolvedRate,
          fetchedExchangeRate: resolvedRate,
        });
        if (details.accountCurrency && details.accountCurrency !== details.companyCurrency) {
          this.form.patchValue({ isMultiCurrency: true });
        }
        const debit = Number(row.get('debit')?.value) || 0;
        const credit = Number(row.get('credit')?.value) || 0;
        if (debit > 0 || credit > 0) {
          this.syncCompanyCurrencyAmounts(index);
        }
        // The form was patched from an HTTP callback; the grid columns and totals read it through getters.
        this.cdr.markForCheck();
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  save(): void {
    if (this.form.invalid) {
      this.form.markAllAsTouched();
      return;
    }
    const raw = this.form.getRawValue();
    const rows = raw.lines as { accountId: string; debit: number; credit: number; baseDebit?: number; baseCredit?: number; exchangeRate: number }[];
    if (rows.some((r, index) => {
      if (this.isExchangeGainOrLossMultiCurrency && this.isForeignRow(index)) {
        return ((Number(r.debit) || 0) > 0 && (Number(r.credit) || 0) > 0)
          || ((Number(r.baseDebit) || 0) > 0 && (Number(r.baseCredit) || 0) > 0);
      }
      return (Number(r.debit) || 0) > 0 && (Number(r.credit) || 0) > 0;
    })) {
      this.toaster.error('::CannotDebitAndCreditSameRow');
      return;
    }
    if (rows.some((r, index) => {
      if (this.isExchangeGainOrLossMultiCurrency && this.isForeignRow(index)) {
        return !(Number(r.debit) || 0) && !(Number(r.credit) || 0)
          && !(Number(r.baseDebit) || 0) && !(Number(r.baseCredit) || 0);
      }
      return !(Number(r.debit) || 0) && !(Number(r.credit) || 0);
    })) {
      this.toaster.error('::EveryRowNeedsDebitOrCredit');
      return;
    }
    if (!this.isBalanced) {
      this.toaster.error('::JournalEntryMustBeBalanced');
      return;
    }

    const companyId = raw.companyId ?? '';
    const postingDate = raw.entryDate ?? '';
    this.saving.set(true);
    this.fiscalYearService.getList({ skipCount: 0, maxResultCount: 200, sorting: '' }).subscribe({
      next: res => {
        const day = postingDate.substring(0, 10);
        const fiscalYear = (res.items ?? []).find(fy =>
          fy.companyId === companyId
          && (fy.startDate ?? '').substring(0, 10) <= day
          && (fy.endDate ?? '').substring(0, 10) >= day);
        if (!fiscalYear?.id) {
          this.saving.set(false);
          this.toaster.error('::NoFiscalYearForPostingDate');
          return;
        }

        const lines: CreateJournalEntryLineDto[] = rows.map((r, index) => {
          if (this.isExchangeGainOrLossMultiCurrency && this.isForeignRow(index)) {
            const baseDebit = Number(r.baseDebit) || 0;
            const baseCredit = Number(r.baseCredit) || 0;
            const acctDebit = Number(r.debit) || 0;
            const acctCredit = Number(r.credit) || 0;
            const isDebit = baseDebit > 0 || (baseCredit <= 0 && acctDebit > 0);
            return {
              accountId: r.accountId,
              isDebit,
              amount: isDebit ? baseDebit : baseCredit,
              amountInAccountCurrency: isDebit ? acctDebit : acctCredit,
              exchangeRate: Number(r.exchangeRate) || null,
            };
          }
          const isDebit = (Number(r.debit) || 0) > 0;
          const amount = Number(isDebit ? r.debit : r.credit);
          // A foreign currency row sends what was entered: the account currency amount and its rate.
          return this.isForeignRow(index)
            ? { accountId: r.accountId, isDebit, amountInAccountCurrency: amount, exchangeRate: Number(r.exchangeRate) || null }
            : { accountId: r.accountId, isDebit, amount };
        });
        const dto: CreateJournalEntryDto = {
          companyId,
          fiscalYearId: fiscalYear.id,
          postingDate,
          voucherType: raw.voucherType ?? 0,
          referenceNumber: raw.reference || null,
          narration: raw.narration || null,
          isMultiCurrency: !!raw.isMultiCurrency,
          lines,
        };

        const save$ = this.isEditMode && this.entityId
          ? this.journalEntryService.update(this.entityId, dto)
          : this.journalEntryService.create(dto);

        save$.subscribe({
          next: (saved: any) => {
            this.saving.set(false);
            this.form.markAsPristine();
            this.toaster.success(this.isEditMode ? '::SuccessfullyUpdated' : '::SuccessfullyCreated');
            if (this.isEditMode && this.entityId) {
              this.router.navigate(['/accounting/journal-entries', saved?.id ?? this.entityId]);
            } else {
              this.router.navigate(['/accounting/journal-entries']);
            }
          },
          error: (err: any) => {
            this.saving.set(false);
            this.toaster.error(extractAbpErrorMessage(err, this.isEditMode ? '::UpdateFailed' : '::CreateFailed'));
          },
        });
      },
      error: (err: any) => {
        this.saving.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      },
    });
  }

  cancel(): void {
    if (this.isEditMode && this.entityId) {
      this.router.navigate(['/accounting/journal-entries', this.entityId]);
      return;
    }
    this.router.navigate(['/accounting/journal-entries']);
  }

  hasUnsavedChanges(): boolean { return this.form.dirty; }
}
