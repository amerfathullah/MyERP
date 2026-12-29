import { Component, inject, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { Router, RouterLink } from '@angular/router';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { ExchangeRateRevaluationService } from '../../proxy/accounting/exchange-rate-revaluation.service';
import type { RevaluationAccountDto } from '../../proxy/accounting/models';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { todayLocalDate } from '../../shared/utils/date-defaults.util';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';
import { RevaluationAccountsTableComponent } from './revaluation-accounts-table.component';
import { rowKey, withRate } from './exchange-rate-revaluation.util';

@Component({
  selector: 'app-exchange-rate-revaluation-form',
  standalone: true,
  imports: [CommonModule, FormsModule, RouterLink, LocalizationPipe, RevaluationAccountsTableComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <div class="card mb-3">
      <div class="card-header d-flex justify-content-between align-items-center">
        <h5 class="mb-0">{{ '::NewRevaluation' | abpLocalization }}</h5>
        <a class="btn btn-outline-secondary btn-sm" routerLink="/accounting/exchange-rate-revaluation">
          <i class="fas fa-arrow-left me-1"></i>{{ '::Back' | abpLocalization }}
        </a>
      </div>
      <div class="card-body">
        <div class="row g-3 align-items-end">
          <div class="col-md-4">
            <label class="form-label" for="err-date">{{ '::PostingDate' | abpLocalization }}</label>
            <input id="err-date" type="date" class="form-control" [ngModel]="postingDate()" (ngModelChange)="postingDate.set($event); clear()" />
          </div>
          <div class="col-md-4">
            <label class="form-label" for="err-allowance">{{ '::RoundingLossAllowance' | abpLocalization }}</label>
            <input id="err-allowance" type="number" class="form-control" min="0" max="0.99" step="0.01"
                   [ngModel]="allowance()" (ngModelChange)="allowance.set($event ?? 0); clear()" />
          </div>
          <div class="col-md-4">
            <button type="button" class="btn btn-primary" (click)="fetchAccounts()" [disabled]="isBusy() || !postingDate()">
              <i class="fas fa-search me-1"></i>{{ '::GetEligibleAccounts' | abpLocalization }}
            </button>
          </div>
        </div>
        <small class="text-muted d-block mt-2">{{ '::RoundingLossAllowanceHint' | abpLocalization }}</small>
      </div>
    </div>

    @if (rows(); as accounts) {
      <div class="card">
        <div class="card-body">
          @if (accounts.length) {
            <app-revaluation-accounts-table [rows]="accounts" [companyCurrency]="companyCurrency()" [editable]="true"
                                            (rateChanged)="changeRate($event.row, $event.rate)" />
            <div class="d-flex justify-content-end mt-3">
              <button type="button" class="btn btn-success" (click)="save()" [disabled]="isBusy() || hasInvalidRate()">
                <i class="fas fa-save me-1"></i>{{ '::Save' | abpLocalization }}
              </button>
            </div>
          } @else {
            <p class="text-muted text-center mb-0 py-3">{{ '::NoEligibleAccountsForRevaluation' | abpLocalization }}</p>
          }
        </div>
      </div>
    }
  `,
})
export class ExchangeRateRevaluationFormComponent {
  private service = inject(ExchangeRateRevaluationService);
  private companyContext = inject(CompanyContextService);
  private toaster = inject(ToasterService);
  private router = inject(Router);

  postingDate = signal(todayLocalDate());
  allowance = signal(0.05);
  /** Null until accounts are fetched for the current date and allowance. */
  rows = signal<RevaluationAccountDto[] | null>(null);
  isBusy = signal(false);
  private changed = new Set<string>();

  companyCurrency(): string {
    return this.companyContext.currentCurrency?.() ?? '';
  }

  hasUnsavedChanges(): boolean {
    return this.changed.size > 0;
  }

  hasInvalidRate(): boolean {
    return (this.rows() ?? []).some(r => !r.zeroBalance && !((r.newExchangeRate ?? 0) > 0));
  }

  clear(): void {
    this.rows.set(null);
    this.changed.clear();
  }

  fetchAccounts(): void {
    const companyId = this.companyContext.currentCompanyId();
    if (!companyId) {
      this.toaster.warn('::PleaseSelectCompanyFirst');
      return;
    }
    this.clear();
    this.isBusy.set(true);
    this.service.getEligibleAccounts(companyId, this.postingDate(), this.allowance()).subscribe({
      next: accounts => {
        this.rows.set(accounts ?? []);
        this.isBusy.set(false);
      },
      error: err => this.fail(err),
    });
  }

  changeRate(row: RevaluationAccountDto, rate: number): void {
    const key = rowKey(row);
    this.changed.add(key);
    this.rows.update(rows => rows?.map(r => (rowKey(r) === key ? withRate(r, rate) : r)) ?? null);
  }

  save(): void {
    const companyId = this.companyContext.currentCompanyId();
    const rows = this.rows();
    if (!companyId || !rows?.length || this.hasInvalidRate()) return;
    this.isBusy.set(true);
    this.service
      .create({
        companyId,
        postingDate: this.postingDate(),
        roundingLossAllowance: this.allowance(),
        rates: rows
          .filter(r => this.changed.has(rowKey(r)))
          .map(r => ({ accountId: r.accountId, partyId: r.partyId, newExchangeRate: r.newExchangeRate })),
      })
      .subscribe({
        next: created => {
          this.changed.clear();
          this.isBusy.set(false);
          this.toaster.success('::SuccessfullyCreated');
          this.router.navigate(['/accounting/exchange-rate-revaluation', created.id]);
        },
        error: err => this.fail(err),
      });
  }

  private fail(err: unknown): void {
    this.isBusy.set(false);
    this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
  }
}
