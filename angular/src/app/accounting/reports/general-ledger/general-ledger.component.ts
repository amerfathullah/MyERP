import { Component, inject, signal, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ReactiveFormsModule, FormBuilder, Validators } from '@angular/forms';
import { ActivatedRoute, RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { CompanyService } from '../../../proxy/core/company.service';
import { AccountService } from '../../../proxy/accounting/account.service';
import { GeneralLedgerService } from '../../../proxy/accounting/general-ledger.service';
import { CompanyContextService } from '../../../shared/services/company-context.service';
import { exportToCsv } from '../../../shared/utils/csv-export';
import type { CompanyDto } from '../../../proxy/core/models';
import type { AccountDto, GeneralLedgerFilterDto, GeneralLedgerReportDto, GeneralLedgerLineDto } from '../../../proxy/accounting/models';
import { extractAbpErrorMessage } from '../../../shared/utils/abp-error.util';
import { firstDayOfMonthLocalDate, todayLocalDate } from '../../../shared/utils/date-defaults.util';

@Component({
  selector: 'app-general-ledger',
  standalone: true,
  imports: [CommonModule, ReactiveFormsModule, RouterModule, PageModule, LocalizationPipe],
  templateUrl: './general-ledger.component.html',
  changeDetection: ChangeDetectionStrategy.Eager,
  styleUrls: ['./general-ledger.component.scss'],
})
export class GeneralLedgerComponent implements OnInit {
  private fb = inject(FormBuilder);
  private route = inject(ActivatedRoute);
  private generalLedgerService = inject(GeneralLedgerService);
  private companyService = inject(CompanyService);
  private accountService = inject(AccountService);
  private companyContext = inject(CompanyContextService);
  private toaster = inject(ToasterService);

  filters = this.fb.group({
    companyId: ['', Validators.required],
    accountId: [''],
    fromDate: [firstDayOfMonthLocalDate()],
    toDate: [todayLocalDate()],
    voucherNumber: [''],
    // Set when opened from a report of one finance book.
    financeBook: [''],
    convertAtReportingDateRate: [false],
    showAmountInCompanyCurrency: [false],
  });

  companies = signal<CompanyDto[]>([]);
  accounts = signal<AccountDto[]>([]);
  report = signal<GeneralLedgerReportDto | null>(null);
  isLoading = signal(false);

  ngOnInit(): void {
    const qp = this.route.snapshot?.queryParamMap;
    if (qp) {
      const patch: Record<string, string> = {};
      for (const key of ['companyId', 'accountId', 'fromDate', 'toDate', 'voucherNumber', 'financeBook']) {
        const val = qp.get(key);
        if (val) patch[key] = val;
      }
      if (Object.keys(patch).length > 0) {
        this.filters.patchValue(patch);
      }
    }

    this.companyService.getList({ skipCount: 0, maxResultCount: 100, sorting: '' })
      .subscribe(res => {
        this.companies.set(res.items ?? []);
        const defaultId = this.companyContext.currentCompanyId();
        if (defaultId && !this.filters.get('companyId')?.value) {
          this.filters.patchValue({ companyId: defaultId });
        }
        if (this.filters.get('companyId')?.value) {
          this.onCompanyChange();
          this.generate();
        }
      });
  }

  onCompanyChange(): void {
    const companyId = this.filters.get('companyId')?.value;
    if (companyId) {
      this.accountService.getList({ companyId, skipCount: 0, maxResultCount: 500, sorting: 'accountCode asc' } as any)
        .subscribe(res => {
          const scoped = (res.items ?? []).filter((a: any) => !a.companyId || a.companyId === companyId);
          this.accounts.set(scoped);
          const selectedAccountId = this.filters.get('accountId')?.value;
          if (selectedAccountId && !scoped.some(a => a.id === selectedAccountId)) {
            this.filters.patchValue({ accountId: '' });
          }
          this.onAccountChange();
        });
    } else {
      this.accounts.set([]);
      this.filters.patchValue({ accountId: '' });
      this.onAccountChange();
    }
  }

  clearFinanceBook(): void {
    this.filters.patchValue({ financeBook: '' });
    this.generate();
  }

  onAccountChange(): void {
    // Both options only mean something for a foreign currency account.
    if (!this.isForeignAccountSelected()) {
      this.filters.patchValue({ convertAtReportingDateRate: false, showAmountInCompanyCurrency: false });
    }
  }

  /** Company currency amounts are shown as posted, so there is nothing to convert at the reporting date rate. */
  onShowAmountInCompanyCurrencyChange(): void {
    if (this.filters.get('showAmountInCompanyCurrency')?.value) {
      this.filters.patchValue({ convertAtReportingDateRate: false });
    }
  }

  isForeignAccountSelected(): boolean {
    const accountId = this.filters.get('accountId')?.value;
    const companyId = this.filters.get('companyId')?.value;
    if (!accountId || !companyId) return false;
    const company = this.companies().find(c => c.id === companyId);
    const account = this.accounts().find(a => a.id === accountId);
    if (!company || !account || !account.currency) return false;
    return !!(company.currencyCode && account.currency !== company.currencyCode);
  }

  generate(): void {
    if (this.filters.invalid) { this.filters.markAllAsTouched(); return; }
    this.isLoading.set(true);
    const { companyId, accountId, fromDate, toDate, voucherNumber, financeBook, convertAtReportingDateRate, showAmountInCompanyCurrency } =
      this.filters.getRawValue();
    const params: GeneralLedgerFilterDto = { companyId: companyId ?? undefined, fromDate, toDate };
    if (accountId) params.accountId = accountId;
    if (voucherNumber) params.voucherNumber = voucherNumber;
    if (financeBook) params.financeBook = financeBook;
    if (this.isForeignAccountSelected()) {
      if (showAmountInCompanyCurrency) {
        params.showAmountInCompanyCurrency = true;
      } else if (convertAtReportingDateRate) {
        params.convertAtReportingDateRate = true;
      }
    }

    this.generalLedgerService.getReport(params)
      .subscribe({
        next: data => { this.report.set(data); this.isLoading.set(false); },
        error: (err: any) => { this.isLoading.set(false); this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')); },
      });
  }

  exportCsv(): void {
    const r = this.report();
    if (!r?.entries?.length) return;
    // Per ERPNext PR #69548: use the report's presentation currency when printing/exporting General Ledger
    const currency = r.presentationCurrency
      || this.companies().find(c => c.id === this.filters.get('companyId')?.value)?.currencyCode
      || '';
    const rows = r.entries.map(e => ({ ...e, currency }));
    exportToCsv('general-ledger.csv', rows as any[], [
      'postingDate', 'accountCode', 'accountName', 'voucherType', 'voucherNumber',
      'partyType', 'partyName', 'currency', 'debitAmount', 'creditAmount', 'balance', 'costCenterName', 'description'
    ]);
  }

  getVoucherRoute(entry: GeneralLedgerLineDto): string[] {
    if (!entry.voucherId) return [];
    switch (entry.voucherType) {
      case 'SalesInvoice': return ['/sales/invoices', entry.voucherId];
      case 'PurchaseInvoice': return ['/purchasing/invoices', entry.voucherId];
      case 'PaymentEntry': return ['/accounting/payments', entry.voucherId];
      case 'DeliveryNote': return ['/sales/delivery-notes', entry.voucherId];
      case 'PurchaseReceipt': return ['/purchasing/receipts', entry.voucherId];
      default: return ['/accounting/journal-entries', entry.voucherId];
    }
  }
}
