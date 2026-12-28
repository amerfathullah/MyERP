import { Component, signal, inject, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe, LocalizationService } from '@abp/ng.core';
import { ConfirmationService, Confirmation, ToasterService } from '@abp/ng.theme.shared';
import { PeriodClosingVoucherService } from '../../proxy/accounting/period-closing-voucher.service';
import type { PcvGlEntryDto } from '../../proxy/accounting/models';
import type { PeriodClosingVoucherDto, CreatePeriodClosingVoucherDto } from '../../proxy/accounting/models';
import { StatusBadgeComponent } from '../../shared/components/status-badge/status-badge.component';
import { LoadingOverlayComponent } from '../../shared/components/loading-overlay/loading-overlay.component';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { AccountService } from '../../proxy/accounting/account.service';
import { AccountType } from '../../proxy/accounting/account-type.enum';
import { DocumentStatus } from '../../proxy/core/document-status.enum';
import { FiscalYearService } from '../../proxy/accounting/fiscal-year.service';
import { CompanyService } from '../../proxy/core/company.service';
import { todayLocalDate } from '../../shared/utils/date-defaults.util';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  standalone: true,
  selector: 'app-period-closing',
  imports: [CommonModule, FormsModule, PageModule, LocalizationPipe, StatusBadgeComponent, LoadingOverlayComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  templateUrl: './period-closing.component.html',
})
export class PeriodClosingComponent implements OnInit {
  private service = inject(PeriodClosingVoucherService);
  private confirmation = inject(ConfirmationService);
  private toaster = inject(ToasterService);
  private companyContext = inject(CompanyContextService);
  private accountService = inject(AccountService);
  private fiscalYearService = inject(FiscalYearService);
  private companyService = inject(CompanyService);
  private l = inject(LocalizationService);

  items = signal<PeriodClosingVoucherDto[]>([]);
  isLoading = signal(false);
  showCreateForm = signal(false);
  expandedPcvId = signal<string | null>(null);
  glEntries = signal<PcvGlEntryDto[]>([]);
  accounts = signal<any[]>([]);
  fiscalYears = signal<any[]>([]);
  companies = signal<any[]>([]);
  /** Resolved account names for display */
  accountNames = signal<Record<string, string>>({});

  form: CreatePeriodClosingVoucherDto = {
    companyId: '',
    postingDate: todayLocalDate(),
    transactionDate: todayLocalDate(),
    closingAccountId: '',
    fiscalYearId: '',
    remarks: '',
  };

  ngOnInit() {
    this.loadData();
    // Load companies for dropdown
    this.companyService.getList({ skipCount: 0, maxResultCount: 50, sorting: '' }).subscribe({
      next: (res: any) => this.companies.set(res.items ?? []),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
    // Auto-fill companyId from context
    const cid = this.companyContext.currentCompanyId();
    if (cid) {
      this.form.companyId = cid;
      this.loadCompanyAccounts(cid);
      this.loadFiscalYears(cid);
    }
  }

  onCompanyChanged(companyId: string): void {
    this.form.companyId = companyId;
    this.form.closingAccountId = '';
    this.form.fiscalYearId = '';
    if (companyId) {
      this.loadCompanyAccounts(companyId);
      this.loadFiscalYears(companyId);
    }
  }

  private loadCompanyAccounts(companyId: string): void {
    // Load Liability/Equity accounts for closing account selection (AccountDto uses numeric AccountType)
    this.accountService.getList({ companyId, skipCount: 0, maxResultCount: 500, sorting: '' } as any).subscribe({
      next: (res: any) => {
        const accts = (res.items ?? []).filter((a: any) =>
          (a.accountType === AccountType.Liability || a.accountType === AccountType.Equity) &&
          !a.isGroup &&
          a.isActive !== false &&
          !a.isFrozen);
        this.accounts.set(accts);
        // Build name lookup for list display
        const map: Record<string, string> = {};
        (res.items ?? []).forEach((a: any) => { map[a.id] = `${a.accountCode} - ${a.accountName}`; });
        this.accountNames.set(map);
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  private loadFiscalYears(companyId: string): void {
    this.fiscalYearService.getList({ companyId, skipCount: 0, maxResultCount: 50, sorting: '' } as any).subscribe({
      next: (res: any) => this.fiscalYears.set(res.items ?? []),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  loadData() {
    this.isLoading.set(true);
    const companyId = this.companyContext.currentCompanyId() || undefined;
    this.service.getList({ companyId, maxResultCount: 50 }).subscribe({
      next: res => {
        this.items.set(res.items ?? []);
        this.isLoading.set(false);
      },
      error: (err: any) => {
        this.isLoading.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      },
    });
  }

  toggleCreateForm() {
    this.showCreateForm.set(!this.showCreateForm());
  }

  create() {
    if (!this.form.companyId || !this.form.closingAccountId || !this.form.fiscalYearId) return;
    const payload: CreatePeriodClosingVoucherDto = {
      ...this.form,
      transactionDate: this.form.transactionDate || this.form.postingDate,
    };
    this.service.create(payload).subscribe({
      next: () => {
        this.loadData();
        this.showCreateForm.set(false);
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  getStatusLabel(status?: number): string {
    const labels: Record<number, string> = {
      [DocumentStatus.Draft]: 'Draft',
      [DocumentStatus.Submitted]: 'Submitted',
      [DocumentStatus.Approved]: 'Approved',
      [DocumentStatus.Posted]: 'Posted',
      [DocumentStatus.Cancelled]: 'Cancelled',
    };
    return labels[status ?? DocumentStatus.Draft] ?? 'Draft';
  }

  submit(id: string) {
    this.service.getStockValueDifference(id).subscribe({
      next: (diffRes: any) => {
        if (diffRes?.hasStockTransactions && diffRes?.difference !== 0) {
          if (diffRes.withinTolerance) {
            const msg = `The closing balance ${diffRes.accountBalance?.toFixed(2)} of the Stock Asset accounts differs from the closing value ${diffRes.stockValue?.toFixed(2)} of the Stock Balance report by ${diffRes.difference?.toFixed(2)}, which is within the allowed ${diffRes.tolerance}% tolerance. Submit the Period Closing Voucher with this difference?`;
            this.confirmation.warn(msg, '::StockValueMismatch').subscribe(status => {
              if (status !== Confirmation.Status.confirm) return;
              this.executeSubmit(id, diffRes.difference);
            });
            return;
          } else {
            this.toaster.error(
              `The closing balance ${diffRes.accountBalance?.toFixed(2)} of the Stock Asset accounts does not match the closing value ${diffRes.stockValue?.toFixed(2)} of the Stock Balance report. The difference ${diffRes.difference?.toFixed(2)} must be reconciled before closing the period.`,
              '::StockValueMismatch'
            );
            return;
          }
        }
        this.executeSubmit(id);
      },
      error: (err: any) => {
        console.error('Stock value difference check failed before period closing submit', err);
        this.executeSubmit(id);
      },
    });
  }

  private executeSubmit(id: string, stockValueDifference?: number) {
    this.service.submit(id, stockValueDifference !== undefined ? { stockValueDifference } : undefined).subscribe({
      next: () => {
        this.toaster.success('::SuccessfullySubmitted');
        this.loadData();
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  cancel(id: string) {
    this.confirmation.warn('::CancelConfirmation', '::AreYouSure').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      this.service.cancel(id).subscribe({
        next: () => {
          this.toaster.success('::SuccessfullyCancelled');
          this.loadData();
        },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
    });
  }

  getAccountName(id?: string): string {
    if (!id) return '—';
    return this.accountNames()[id] || '—';
  }

  toggleGlEntries(id: string) {
    if (this.expandedPcvId() === id) {
      this.expandedPcvId.set(null);
      this.glEntries.set([]);
      return;
    }
    this.expandedPcvId.set(id);
    this.service.getGlEntries(id).subscribe({
      next: entries => this.glEntries.set(entries ?? []),
      error: (err: any) => {
        this.glEntries.set([]);
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      },
    });
  }
}
