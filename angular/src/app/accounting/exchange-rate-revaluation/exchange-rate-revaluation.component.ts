import { Component, inject, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { LoadingOverlayComponent } from '../../shared/components/loading-overlay/loading-overlay.component';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { ExchangeRateRevaluationService } from '../../proxy/accounting/exchange-rate-revaluation.service';
import type {
  EligibleAccountDto,
  ExchangeRateRevaluationDto,
  RevaluationRateOverrideDto,
} from '../../proxy/accounting/models';
import { JournalEntryVoucherType } from '../../proxy/accounting/journal-entry-voucher-type.enum';
import { DocumentStatus } from '../../proxy/core/document-status.enum';
import { todayLocalDate } from '../../shared/utils/date-defaults.util';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

export interface EligibleAccountRow extends EligibleAccountDto {
  originalNewExchangeRate?: number;
  rateEdited?: boolean;
}

@Component({
  selector: 'app-exchange-rate-revaluation',
  standalone: true,
  imports: [CommonModule, FormsModule, RouterModule, PageModule, LocalizationPipe, LoadingOverlayComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::ExchangeRateRevaluation' | abpLocalization">
      <div class="card mb-3"><div class="card-body">
        <h6 class="card-title">{{ '::CreateRevaluation' | abpLocalization }}</h6>
        <div class="row g-3">
          <div class="col-md-4">
            <label class="form-label">{{ '::PostingDate' | abpLocalization }}</label>
            <input type="date" class="form-control" [(ngModel)]="postingDate" />
          </div>
          <div class="col-md-4">
            <label class="form-label">{{ '::RoundingLossAllowance' | abpLocalization }}</label>
            <input type="number" class="form-control" [(ngModel)]="roundingAllowance" step="0.01" min="0" max="0.99" />
          </div>
          <div class="col-md-4 d-flex align-items-end">
            <button class="btn btn-primary btn-sm" (click)="getEligibleAccounts()" [disabled]="isLoading">
              <i class="fa fa-search me-1"></i>{{ '::GetEligibleAccounts' | abpLocalization }}
            </button>
          </div>
        </div>
      </div></div>

      @if (isLoading) { <app-loading-overlay /> }

      @if (hasFetched && !isLoading && eligibleAccounts.length === 0) {
        <div class="alert alert-info mb-3">
          <i class="fa fa-info-circle me-1"></i>{{ '::NoEligibleAccountsForRevaluation' | abpLocalization }}
        </div>
      }

      @if (eligibleAccounts.length > 0) {
        <div class="card mb-3"><div class="card-body">
          <h6 class="card-title">{{ '::EligibleAccounts' | abpLocalization }} ({{ eligibleAccounts.length }})</h6>
          <div class="table-responsive">
            <table class="table table-sm mb-3 align-middle">
              <thead><tr>
                <th>{{ '::Account' | abpLocalization }}</th>
                <th>{{ '::Party' | abpLocalization }}</th>
                <th>{{ '::Currency' | abpLocalization }}</th>
                <th class="text-end">{{ '::BalanceInAccountCurrency' | abpLocalization }}</th>
                <th class="text-end">{{ '::BalanceInCompanyCurrency' | abpLocalization }}</th>
                <th class="text-end">{{ '::CurrentRate' | abpLocalization }}</th>
                <th class="text-end">{{ '::NewRate' | abpLocalization }}</th>
                <th class="text-end">{{ '::NewBalanceInCompanyCurrency' | abpLocalization }}</th>
                <th class="text-end">{{ '::GainLoss' | abpLocalization }}</th>
              </tr></thead>
              <tbody>
                @for (acc of eligibleAccounts; track trackEligibleRow(acc)) {
                  <tr>
                    <td>
                      @if (acc.accountCode) { <span class="text-muted me-1">{{ acc.accountCode }}</span> }
                      {{ acc.accountName }}
                      @if (acc.zeroBalance) {
                        <span class="badge bg-secondary ms-1">{{ '::ZeroBalance' | abpLocalization }}</span>
                      }
                    </td>
                    <td>
                      @if (acc.partyType) {
                        <span class="badge bg-light text-dark border me-1">{{ acc.partyType }}</span>
                        <span>{{ acc.partyName || acc.partyId }}</span>
                      } @else {
                        <span class="text-muted">—</span>
                      }
                    </td>
                    <td><span class="badge bg-info">{{ acc.accountCurrency }}</span></td>
                    <td class="text-end">{{ (acc.balanceInAccountCurrency || 0) | number:'1.2-2' }}</td>
                    <td class="text-end">{{ (acc.balanceInCompanyCurrency || 0) | number:'1.2-2' }}</td>
                    <td class="text-end">{{ (acc.currentExchangeRate || 0) | number:'1.4-6' }}</td>
                    <td class="text-end" style="min-width: 120px;">
                      @if (acc.zeroBalance) {
                        <span>{{ 0 | number:'1.4-4' }}</span>
                      } @else {
                        <input
                          type="number"
                          class="form-control form-control-sm text-end"
                          step="0.0001"
                          min="0.000001"
                          [ngModel]="acc.newExchangeRate"
                          (ngModelChange)="onNewRateChange(acc, $event)"
                        />
                      }
                    </td>
                    <td class="text-end">{{ (acc.newBalanceInCompanyCurrency || 0) | number:'1.2-2' }}</td>
                    <td class="text-end" [class.text-success]="(acc.gainLoss || 0) > 0" [class.text-danger]="(acc.gainLoss || 0) < 0">
                      {{ (acc.gainLoss || 0) | number:'1.2-2' }}
                    </td>
                  </tr>
                }
              </tbody>
              <tfoot><tr>
                <td colspan="8" class="text-end fw-bold">{{ '::TotalGainLoss' | abpLocalization }}:</td>
                <td class="text-end fw-bold" [class.text-success]="totalGainLoss > 0" [class.text-danger]="totalGainLoss < 0">
                  {{ totalGainLoss | number:'1.2-2' }}
                </td>
              </tr></tfoot>
            </table>
          </div>
          <button class="btn btn-success btn-sm" (click)="createRevaluation()" [disabled]="isCreating || !hasNonZeroGainLoss()">
            <i class="fa fa-check me-1"></i>{{ '::CreateRevaluationEntry' | abpLocalization }}
          </button>
        </div></div>
      }

      @if (revaluations.length > 0) {
        <div class="card"><div class="card-body">
          <h6 class="card-title">{{ '::PreviousRevaluations' | abpLocalization }}</h6>
          <div class="table-responsive">
            <table class="table table-sm mb-0 align-middle">
              <thead><tr>
                <th>{{ '::EntryNumber' | abpLocalization }}</th>
                <th>{{ '::PostingDate' | abpLocalization }}</th>
                <th class="text-end">{{ '::Entries' | abpLocalization }}</th>
                <th class="text-end">{{ '::TotalGainLoss' | abpLocalization }}</th>
                <th>{{ '::Status' | abpLocalization }}</th>
                <th>{{ '::Reversal' | abpLocalization }}</th>
              </tr></thead>
              <tbody>
                @for (r of revaluations; track r.id) {
                  <tr>
                    <td>
                      <a [routerLink]="['/accounting/journal-entries', r.id]" class="text-decoration-none fw-medium">
                        {{ r.entryNumber || r.id }}
                      </a>
                      @if (r.voucherType === VoucherType.ExchangeGainOrLoss) {
                        <span class="badge bg-secondary ms-1">{{ '::ZeroBalance' | abpLocalization }}</span>
                      }
                    </td>
                    <td>{{ r.postingDate | date:'dd/MM/yyyy' }}</td>
                    <td class="text-end">{{ r.entryCount || 0 }}</td>
                    <td class="text-end" [class.text-success]="(r.totalGainLoss || 0) > 0" [class.text-danger]="(r.totalGainLoss || 0) < 0">
                      {{ (r.totalGainLoss || 0) | number:'1.2-2' }}
                    </td>
                    <td>
                      @if (r.status === Status.Posted) {
                        <span class="badge bg-success">{{ '::Posted' | abpLocalization }}</span>
                      } @else if (r.status === Status.Cancelled) {
                        <span class="badge bg-secondary">{{ '::Cancelled' | abpLocalization }}</span>
                      } @else {
                        <span class="badge bg-warning text-dark">{{ '::Draft' | abpLocalization }}</span>
                      }
                    </td>
                    <td>
                      @if (r.reversalJournalEntryId) {
                        <a [routerLink]="['/accounting/journal-entries', r.reversalJournalEntryId]" class="text-decoration-none me-1">
                          {{ r.reversalEntryNumber || r.reversalJournalEntryId }}
                        </a>
                        @if (r.reversalStatus === Status.Posted) {
                          <span class="badge bg-success">{{ '::Posted' | abpLocalization }}</span>
                        } @else {
                          <span class="badge bg-warning text-dark">{{ '::Draft' | abpLocalization }}</span>
                        }
                      } @else if (canCreateReversal(r)) {
                        <button class="btn btn-sm btn-outline-warning" [disabled]="reversingId === r.id" (click)="reverse(r.id!)">
                          <i class="fa fa-rotate-left me-1"></i>{{ '::CreateReversal' | abpLocalization }}
                        </button>
                      } @else {
                        <span class="text-muted">—</span>
                      }
                    </td>
                  </tr>
                }
              </tbody>
            </table>
          </div>
        </div></div>
      }
    </abp-page>
  `
})
export class ExchangeRateRevaluationComponent implements OnInit {
  private revaluationService = inject(ExchangeRateRevaluationService);
  private toaster = inject(ToasterService);
  private confirmation = inject(ConfirmationService);
  private companyContext = inject(CompanyContextService);

  readonly Status = DocumentStatus;
  readonly VoucherType = JournalEntryVoucherType;

  postingDate = todayLocalDate();
  roundingAllowance = 0.05;
  eligibleAccounts: EligibleAccountRow[] = [];
  revaluations: ExchangeRateRevaluationDto[] = [];
  isLoading = false;
  isCreating = false;
  hasFetched = false;
  totalGainLoss = 0;
  reversingId: string | null = null;

  ngOnInit() { this.loadHistory(); }

  trackEligibleRow(acc: EligibleAccountRow): string {
    return `${acc.accountId ?? ''}|${acc.partyType ?? ''}|${acc.partyId ?? ''}`;
  }

  canCreateReversal(row: ExchangeRateRevaluationDto): boolean {
    return row.status === DocumentStatus.Posted && !row.reversalJournalEntryId && !!row.id;
  }

  hasNonZeroGainLoss(): boolean {
    return this.eligibleAccounts.some(a => (a.gainLoss ?? 0) !== 0);
  }

  loadHistory() {
    const cid = this.companyContext.currentCompanyId();
    if (!cid) return;
    this.revaluationService.getList(cid, 20).subscribe({
      next: res => { this.revaluations = res.items ?? []; }
    });
  }

  getEligibleAccounts() {
    const cid = this.companyContext.currentCompanyId();
    if (!cid) { this.toaster.warn('::PleaseSelectCompanyFirst'); return; }
    if (this.roundingAllowance < 0 || this.roundingAllowance >= 1) {
      this.toaster.warn('::RoundingLossAllowanceRangeError');
      return;
    }

    const currency = this.companyContext.currentCurrency?.() || '';
    this.isLoading = true;
    this.revaluationService.getEligibleAccounts(cid, currency, this.postingDate, this.roundingAllowance).subscribe({
      next: accounts => {
        this.eligibleAccounts = (accounts ?? []).map(a => ({
          ...a,
          originalNewExchangeRate: a.newExchangeRate,
          rateEdited: false,
        }));
        this.recalculateTotalGainLoss();
        this.hasFetched = true;
        this.isLoading = false;
      },
      error: (err: unknown) => {
        this.isLoading = false;
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      }
    });
  }

  onNewRateChange(row: EligibleAccountRow, rawValue: number | string) {
    const parsed = Number(rawValue);
    if (!Number.isFinite(parsed) || parsed <= 0) {
      return;
    }

    row.newExchangeRate = parsed;
    row.rateEdited = parsed !== row.originalNewExchangeRate;
    const newBase = Math.round((row.balanceInAccountCurrency ?? 0) * parsed * 100) / 100;
    row.newBalanceInCompanyCurrency = newBase;
    row.gainLoss = Math.round((newBase - (row.balanceInCompanyCurrency ?? 0)) * 100) / 100;
    this.recalculateTotalGainLoss();
  }

  recalculateTotalGainLoss() {
    this.totalGainLoss = Math.round(
      this.eligibleAccounts.reduce((sum, a) => sum + (a.gainLoss ?? 0), 0) * 100
    ) / 100;
  }

  createRevaluation() {
    const cid = this.companyContext.currentCompanyId();
    if (!cid) return;
    if (this.roundingAllowance < 0 || this.roundingAllowance >= 1) {
      this.toaster.warn('::RoundingLossAllowanceRangeError');
      return;
    }

    const rateOverrides: RevaluationRateOverrideDto[] = this.eligibleAccounts
      .filter(a => !a.zeroBalance && a.rateEdited && (a.newExchangeRate ?? 0) > 0 && a.accountId)
      .map(a => ({
        accountId: a.accountId,
        partyType: a.partyType ?? null,
        partyId: a.partyId ?? null,
        newExchangeRate: a.newExchangeRate,
      }));

    this.isCreating = true;
    this.revaluationService.createRevaluation({
      companyId: cid,
      postingDate: this.postingDate,
      roundingLossAllowance: this.roundingAllowance,
      rateOverrides: rateOverrides.length > 0 ? rateOverrides : undefined,
    }).subscribe({
      next: () => {
        this.toaster.success('::SuccessfullyCreated');
        this.isCreating = false;
        this.eligibleAccounts = [];
        this.hasFetched = false;
        this.totalGainLoss = 0;
        this.loadHistory();
      },
      error: (err: unknown) => {
        this.isCreating = false;
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      }
    });
  }

  reverse(journalEntryId: string) {
    this.confirmation.warn('::CreateReversalDraftConfirmation', '::AreYouSure').subscribe((status) => {
      if (status !== Confirmation.Status.confirm) return;
      this.reversingId = journalEntryId;
      this.revaluationService.createReversal(journalEntryId).subscribe({
        next: () => {
          this.toaster.success('::SuccessfullyCreated');
          this.reversingId = null;
          this.loadHistory();
        },
        error: (err: unknown) => {
          this.reversingId = null;
          this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
        }
      });
    });
  }
}
