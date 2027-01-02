import { Component, computed, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { LocalizationPipe } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { Observable } from 'rxjs';
import { ExchangeRateRevaluationService } from '../../proxy/accounting/exchange-rate-revaluation.service';
import { ExchangeRateRevaluationStatus } from '../../proxy/accounting/exchange-rate-revaluation-status.enum';
import { JournalEntryVoucherType } from '../../proxy/accounting/journal-entry-voucher-type.enum';
import { DocumentStatus } from '../../proxy/core/document-status.enum';
import type { ExchangeRateRevaluationDetailDto } from '../../proxy/accounting/models';
import {
  StatusBadgeComponent,
  type DocumentStatus as BadgeStatus,
} from '../../shared/components/status-badge/status-badge.component';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';
import { RevaluationAccountsTableComponent } from './revaluation-accounts-table.component';
import { statusLabel } from './exchange-rate-revaluation.util';
import { ActivityLogComponent } from '../../shared/components/activity-log/activity-log.component';
import { DocumentConnectionsComponent } from '../../shared/components/document-connections/document-connections.component';

@Component({
  selector: 'app-exchange-rate-revaluation-detail',
  standalone: true,
  imports: [CommonModule, RouterLink, LocalizationPipe, StatusBadgeComponent, RevaluationAccountsTableComponent, ActivityLogComponent, DocumentConnectionsComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    @if (doc(); as d) {
      <div class="card mb-3">
        <div class="card-header d-flex justify-content-between align-items-center flex-wrap gap-2">
          <h5 class="mb-0">
            {{ '::ExchangeRateRevaluation' | abpLocalization }} {{ d.postingDate | date: 'dd/MM/yyyy' }}
            <app-status-badge class="ms-2" [status]="statusLabel(d.status)" />
          </h5>
          <div class="d-flex gap-2 flex-wrap">
            <a class="btn btn-outline-secondary btn-sm" routerLink="/accounting/exchange-rate-revaluation">
              <i class="fas fa-arrow-left me-1"></i>{{ '::Back' | abpLocalization }}
            </a>
            @if (d.status === Status.Draft) {
              <button type="button" class="btn btn-success btn-sm" (click)="submit()" [disabled]="isBusy()">
                <i class="fas fa-paper-plane me-1"></i>{{ '::Submit' | abpLocalization }}
              </button>
              <button type="button" class="btn btn-outline-danger btn-sm" (click)="remove()" [disabled]="isBusy()">
                <i class="fas fa-trash me-1"></i>{{ '::Delete' | abpLocalization }}
              </button>
            }
            @if (d.status === Status.Submitted) {
              @if (!d.journalsCreated) {
                <button type="button" class="btn btn-primary btn-sm" (click)="createJournals()" [disabled]="isBusy()">
                  <i class="fas fa-book me-1"></i>{{ '::CreateJournalEntries' | abpLocalization }}
                </button>
              }
              @if (canReverse()) {
                <button type="button" class="btn btn-outline-warning btn-sm" (click)="createReversals()" [disabled]="isBusy()">
                  <i class="fas fa-rotate-left me-1"></i>{{ '::CreateReversal' | abpLocalization }}
                </button>
              }
              @if (canCancel()) {
                <button type="button" class="btn btn-outline-danger btn-sm" (click)="cancel()" [disabled]="isBusy()">
                  <i class="fas fa-ban me-1"></i>{{ '::Cancel' | abpLocalization }}
                </button>
              }
            }
          </div>
        </div>
        <div class="card-body">
          <div class="row g-3 mb-3">
            <div class="col-md-6">
              <div class="text-muted small">{{ '::UnrealizedExchangeGainLossAccount' | abpLocalization }}</div>
              <div class="fw-semibold">{{ d.unrealizedAccountName || '—' }}</div>
            </div>
            <div class="col-md-6">
              <div class="text-muted small">{{ '::RoundingLossAllowance' | abpLocalization }}</div>
              <div class="fw-semibold">{{ d.roundingLossAllowance | number: '1.2-2' }}</div>
            </div>
          </div>
          <app-revaluation-accounts-table [rows]="d.accounts ?? []" [companyCurrency]="d.companyCurrency ?? ''" />
        </div>
      </div>

      @if (d.journals?.length) {
        <div class="card">
          <div class="card-header"><h6 class="mb-0">{{ '::JournalEntries' | abpLocalization }}</h6></div>
          <div class="card-body">
            @if (hasDraftJournals()) {
              <div class="alert alert-info py-2">{{ '::PostRevaluationJournalsHint' | abpLocalization }}</div>
            }
            <div class="table-responsive">
              <table class="table table-sm align-middle mb-0">
                <thead class="table-light">
                  <tr>
                    <th>{{ '::EntryNumber' | abpLocalization }}</th>
                    <th>{{ '::PostingDate' | abpLocalization }}</th>
                    <th>{{ '::VoucherType' | abpLocalization }}</th>
                    <th class="text-end">{{ '::Amount' | abpLocalization }}</th>
                    <th>{{ '::Status' | abpLocalization }}</th>
                  </tr>
                </thead>
                <tbody>
                  @for (journal of d.journals; track journal.id) {
                    <tr>
                      <td><a [routerLink]="['/accounting/journal-entries', journal.id]">{{ journal.entryNumber || ('::Open' | abpLocalization) }}</a></td>
                      <td>{{ journal.postingDate | date: 'dd/MM/yyyy' }}</td>
                      <td>{{ voucherTypeKey(journal.voucherType) | abpLocalization }}</td>
                      <td class="text-end">{{ journal.totalDebit | number: '1.2-2' }}</td>
                      <td><app-status-badge [status]="journalStatus(journal.status)" /></td>
                    </tr>
                  }
                </tbody>
              </table>
            </div>
          </div>
        </div>
      }
      @if (d.id) {
        <app-document-connections documentType="ExchangeRateRevaluation" [documentId]="d.id" />
        <app-activity-log documentType="ExchangeRateRevaluation" [documentId]="d.id" />
      }
    }
  `,
})
export class ExchangeRateRevaluationDetailComponent implements OnInit {
  private service = inject(ExchangeRateRevaluationService);
  private route = inject(ActivatedRoute);
  private router = inject(Router);
  private confirmation = inject(ConfirmationService);
  private toaster = inject(ToasterService);

  readonly Status = ExchangeRateRevaluationStatus;
  readonly statusLabel = statusLabel;

  doc = signal<ExchangeRateRevaluationDetailDto | null>(null);
  isBusy = signal(false);

  private liveJournals = computed(() => (this.doc()?.journals ?? []).filter(j => j.status !== DocumentStatus.Cancelled));
  hasDraftJournals = computed(() => this.liveJournals().some(j => j.status === DocumentStatus.Draft));
  canReverse = computed(() => !!this.doc()?.journalsPosted && !this.liveJournals().some(j => j.isReversal));
  /** The server refuses to cancel while a posted journal exists. */
  canCancel = computed(() => !this.liveJournals().some(j => j.status === DocumentStatus.Posted));

  ngOnInit(): void {
    this.run(this.service.get(this.route.snapshot.paramMap.get('id')!));
  }

  voucherTypeKey(type: JournalEntryVoucherType | undefined): string {
    return '::VoucherType:' + JournalEntryVoucherType[type ?? JournalEntryVoucherType.JournalEntry];
  }

  journalStatus(status: DocumentStatus | undefined): BadgeStatus {
    return DocumentStatus[status ?? DocumentStatus.Draft] as BadgeStatus;
  }

  submit(): void {
    this.confirmThen('::SubmitConfirmationMessage', id => this.run(this.service.submit(id), '::SuccessfullySubmitted'));
  }

  createJournals(): void {
    this.withId(id => this.run(this.service.createJournals(id), '::SuccessfullyCreated'));
  }

  createReversals(): void {
    this.confirmThen('::CreateReversalDraftConfirmation', id => this.run(this.service.createReversals(id), '::SuccessfullyCreated'));
  }

  cancel(): void {
    this.confirmThen('::CancelConfirmationMessage', id => this.run(this.service.cancel(id), '::SuccessfullyCancelled'));
  }

  remove(): void {
    this.confirmThen('::DeleteConfirmationMessage', id => {
      this.isBusy.set(true);
      this.service.delete(id).subscribe({
        next: () => {
          this.toaster.success('::SuccessfullyDeleted');
          this.router.navigate(['/accounting/exchange-rate-revaluation']);
        },
        error: err => this.fail(err),
      });
    });
  }

  private withId(action: (id: string) => void): void {
    const id = this.doc()?.id;
    if (id) action(id);
  }

  private confirmThen(messageKey: string, action: (id: string) => void): void {
    this.confirmation.warn(messageKey, '::AreYouSure').subscribe(status => {
      if (status === Confirmation.Status.confirm) this.withId(action);
    });
  }

  private run(request: Observable<ExchangeRateRevaluationDetailDto>, successKey?: string): void {
    this.isBusy.set(true);
    request.subscribe({
      next: doc => {
        this.doc.set(doc);
        this.isBusy.set(false);
        if (successKey) this.toaster.success(successKey);
      },
      error: err => this.fail(err),
    });
  }

  private fail(err: unknown): void {
    this.isBusy.set(false);
    this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
  }
}
