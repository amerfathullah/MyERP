import { Component, inject, OnInit, signal, computed, effect, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { EInvoiceService } from '../../proxy/einvoice/einvoice.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { LhdnStatusBadgeComponent } from '../../shared/components/lhdn-status-badge/lhdn-status-badge.component';
import { PaginationComponent } from '../../shared/components/pagination/pagination.component';
import type { ConsolidationCandidateDto, EInvoiceConsolidationDto } from '../../proxy/einvoice/models';
import { firstDayOfMonthLocalDate, todayLocalDate } from '../../shared/utils/date-defaults.util';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-einvoice-consolidation',
  standalone: true,
  imports: [
    CommonModule,
    FormsModule,
    PageModule,
    LocalizationPipe,
    LhdnStatusBadgeComponent,
    PaginationComponent
  ],
  templateUrl: './einvoice-consolidation.component.html',
  changeDetection: ChangeDetectionStrategy.Eager,
  styleUrls: ['./einvoice-consolidation.component.scss']
})
export class EinvoiceConsolidationComponent implements OnInit {
  private eInvoiceService = inject(EInvoiceService);
  private toaster = inject(ToasterService);
  private confirmation = inject(ConfirmationService);
  companyContext = inject(CompanyContextService);

  activeTab = signal<'candidates' | 'history'>('candidates');

  // Filter state
  fromDate = signal<string>('');
  toDate = signal<string>('');
  maxAmount = signal<number>(10000);

  // Candidates state
  candidates = signal<ConsolidationCandidateDto[]>([]);
  selectedCandidateIds = signal<string[]>([]);
  loadingCandidates = signal<boolean>(false);
  consolidating = signal<boolean>(false);

  // History state
  consolidations = signal<EInvoiceConsolidationDto[]>([]);
  totalConsolidations = signal<number>(0);
  historyPage = signal<number>(0);
  pageSize = 10;
  loadingHistory = signal<boolean>(false);
  selectedConsolidation = signal<EInvoiceConsolidationDto | null>(null);

  companyCurrency = computed(() => this.companyContext?.currentCurrency?.() || 'MYR');

  selectedTotal = computed(() => {
    const selectedIds = new Set(this.selectedCandidateIds());
    return this.candidates()
      .filter(c => !!c.invoiceId && selectedIds.has(c.invoiceId))
      .reduce((sum, c) => sum + (c.grandTotal || 0), 0);
  });

  private initialized = false;
  private lastLoadedCompanyId = '';

  constructor() {
    effect(() => {
      const cid = this.companyContext.currentCompanyId() ?? '';
      if (this.initialized && cid && cid !== this.lastLoadedCompanyId) {
        this.lastLoadedCompanyId = cid;
        this.loadCandidates();
        this.loadHistory();
      }
    });
  }

  ngOnInit(): void {
    this.initialized = true;
    this.setDefaultDates();
    this.companyContext.load();
    const cid = this.companyContext.currentCompanyId() ?? '';
    if (cid) {
      this.lastLoadedCompanyId = cid;
      this.loadCandidates();
      this.loadHistory();
    }
  }

  private setDefaultDates(): void {
    const now = new Date();
    this.fromDate.set(firstDayOfMonthLocalDate(now));
    this.toDate.set(todayLocalDate(now));
  }

  setTab(tab: 'candidates' | 'history'): void {
    this.activeTab.set(tab);
    if (tab === 'candidates') {
      this.loadCandidates();
    } else {
      this.loadHistory();
    }
  }

  loadCandidates(): void {
    const companyId = this.companyContext.currentCompanyId();
    if (!companyId) return;

    this.loadingCandidates.set(true);
    this.eInvoiceService.getConsolidationCandidates({
      companyId: companyId,
      fromDate: this.fromDate() ? this.fromDate() : undefined,
      toDate: this.toDate() ? this.toDate() : undefined,
      maxAmount: this.maxAmount()
    }).subscribe({
      next: (items) => {
        this.candidates.set(items ?? []);
        this.selectedCandidateIds.set([]);
        this.loadingCandidates.set(false);
      },
      error: (err: any) => {
        this.loadingCandidates.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoad'));
      }
    });
  }

  toggleSelectAll(event: Event): void {
    const isChecked = (event.target as HTMLInputElement).checked;
    if (isChecked) {
      this.selectedCandidateIds.set(
        this.candidates().map(c => c.invoiceId).filter((id): id is string => !!id)
      );
    } else {
      this.selectedCandidateIds.set([]);
    }
  }

  toggleSelectOne(id: string, event: Event): void {
    const isChecked = (event.target as HTMLInputElement).checked;
    const current = new Set(this.selectedCandidateIds());
    if (isChecked) {
      current.add(id);
    } else {
      current.delete(id);
    }
    this.selectedCandidateIds.set(Array.from(current));
  }

  isSelected(id: string): boolean {
    return this.selectedCandidateIds().includes(id);
  }

  areAllSelected(): boolean {
    return this.candidates().length > 0 && this.selectedCandidateIds().length === this.candidates().length;
  }

  consolidateSelected(): void {
    const ids = this.selectedCandidateIds();
    if (ids.length < 2) {
      this.toaster.warn('::SelectAtLeastTwoInvoicesToConsolidate');
      return;
    }

    const companyId = this.companyContext.currentCompanyId();
    if (!companyId) return;

    this.confirmation.info(
      `Merge ${ids.length} B2C invoices totaling ${this.companyCurrency()} ${this.selectedTotal().toFixed(2)} into a consolidated e-Invoice?`,
      'Confirm B2C Consolidation'
    ).subscribe((status: Confirmation.Status) => {
      if (status !== Confirmation.Status.confirm) return;

      this.consolidating.set(true);
      this.eInvoiceService.consolidateInvoices({
        companyId: companyId,
        invoiceIds: ids
      }).subscribe({
        next: (createdIds) => {
          this.consolidating.set(false);
          this.toaster.success('::ConsolidatedInvoicesCreatedCount', undefined, { messageLocalizationParams: [String(createdIds.length)] });
          this.loadCandidates();
          this.loadHistory();
          this.setTab('history');
        },
        error: (err: any) => {
          this.consolidating.set(false);
          this.toaster.error(extractAbpErrorMessage(err, '::ConsolidationFailed'));
        }
      });
    });
  }

  loadHistory(page: number = 0): void {
    const companyId = this.companyContext.currentCompanyId();
    if (!companyId) return;

    this.historyPage.set(page);
    this.loadingHistory.set(true);

    this.eInvoiceService.getConsolidations({
      companyId: companyId,
      fromDate: this.fromDate() ? this.fromDate() : undefined,
      toDate: this.toDate() ? this.toDate() : undefined,
      skipCount: page * this.pageSize,
      maxResultCount: this.pageSize
    }).subscribe({
      next: (res) => {
        this.consolidations.set(res.items ?? []);
        this.totalConsolidations.set(res.totalCount ?? 0);
        this.loadingHistory.set(false);
      },
      error: (err: any) => {
        this.loadingHistory.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoad'));
      }
    });
  }

  onHistoryPageChange(event: any): void {
    this.loadHistory(event.pageIndex);
  }

  submitConsolidatedToLhdn(consol: EInvoiceConsolidationDto): void {
    this.confirmation.info(
      `Submit consolidated invoice ${consol.consolidatedInvoiceNumber} to LHDN MyInvois?`,
      'Submit Consolidated Invoice'
    ).subscribe((status: Confirmation.Status) => {
      if (status !== Confirmation.Status.confirm) return;

      this.eInvoiceService.submitConsolidated({
        companyId: consol.companyId,
        sourceDocumentType: 'SalesInvoice',
        sourceDocumentId: consol.consolidatedInvoiceId,
        documentTypeCode: '01'
      }).subscribe({
        next: (submission) => {
          const status = submission.status ?? '';
          if (status === 'NotSubmitted') {
            this.toaster.warn('::LhdnSubmissionSkipped');
          } else if (status === 'Rejected' || status === 'Invalid') {
            this.toaster.error('::LhdnSubmissionStatusValue', undefined, { messageLocalizationParams: [String(status)] });
          } else {
            this.toaster.success('::LhdnSubmissionStatusValue', undefined, { messageLocalizationParams: [String(status)] });
          }
          this.loadHistory(this.historyPage());
        },
        error: (err: any) => {
          this.toaster.error(extractAbpErrorMessage(err, '::SubmissionFailed'));
        }
      });
    });
  }

  refreshConsolidationStatus(consol: EInvoiceConsolidationDto): void {
    if (!consol.lhdnSubmissionId) return;
    this.eInvoiceService.refreshStatus(consol.lhdnSubmissionId).subscribe({
      next: (res) => {
        this.toaster.success('::LhdnSubmissionStatusValue', undefined, { messageLocalizationParams: [String(res.status ?? '')] });
        this.loadHistory(this.historyPage());
      },
      error: (err: any) => {
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      }
    });
  }

  cancelConsolidatedLhdn(consol: EInvoiceConsolidationDto): void {
    if (!consol.lhdnSubmissionId) return;
    this.confirmation.warn(
      `Cancel consolidated LHDN e-Invoice ${consol.consolidatedInvoiceNumber}?`,
      '::CancelEInvoice'
    ).subscribe((status: Confirmation.Status) => {
      if (status !== Confirmation.Status.confirm) return;
      this.eInvoiceService.cancel({
        submissionId: consol.lhdnSubmissionId!,
        reason: 'Cancelled by user'
      }).subscribe({
        next: () => {
          this.toaster.success('::SuccessfullySaved');
          this.loadHistory(this.historyPage());
        },
        error: (err: any) => {
          this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
        }
      });
    });
  }

  viewOriginalInvoices(consol: EInvoiceConsolidationDto): void {
    this.selectedConsolidation.set(consol);
  }

  closeOriginalInvoicesModal(): void {
    this.selectedConsolidation.set(null);
  }
}
