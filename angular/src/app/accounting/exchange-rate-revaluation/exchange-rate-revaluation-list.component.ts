import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { ExchangeRateRevaluationService } from '../../proxy/accounting/exchange-rate-revaluation.service';
import { ExchangeRateRevaluationStatus } from '../../proxy/accounting/exchange-rate-revaluation-status.enum';
import type { ExchangeRateRevaluationDto } from '../../proxy/accounting/models';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { PaginationComponent, PageEvent } from '../../shared/components/pagination/pagination.component';
import { StatusBadgeComponent } from '../../shared/components/status-badge/status-badge.component';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';
import { journalState, statusLabel } from './exchange-rate-revaluation.util';

@Component({
  selector: 'app-exchange-rate-revaluation-list',
  standalone: true,
  imports: [CommonModule, FormsModule, RouterLink, LocalizationPipe, PaginationComponent, StatusBadgeComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <div class="card">
      <div class="card-header d-flex justify-content-between align-items-center">
        <h5 class="mb-0">
          <i class="fas fa-scale-unbalanced me-2"></i>{{ '::ExchangeRateRevaluation' | abpLocalization }}
        </h5>
        <a routerLink="new" class="btn btn-primary btn-sm">
          <i class="fas fa-plus me-1"></i>{{ '::NewRevaluation' | abpLocalization }}
        </a>
      </div>
      <div class="card-body">
        <div class="row g-2 mb-3">
          <div class="col-md-3">
            <select class="form-select form-select-sm" [attr.aria-label]="'::Status' | abpLocalization"
                    [ngModel]="status()" (ngModelChange)="filterByStatus($event)">
              <option [ngValue]="null">{{ '::AllStatuses' | abpLocalization }}</option>
              <option [ngValue]="Status.Draft">{{ '::Draft' | abpLocalization }}</option>
              <option [ngValue]="Status.Submitted">{{ '::Submitted' | abpLocalization }}</option>
              <option [ngValue]="Status.Cancelled">{{ '::Cancelled' | abpLocalization }}</option>
            </select>
          </div>
        </div>

        @if (isLoading()) {
          <div class="text-center py-4">
            <div class="spinner-border text-primary" role="status">
              <span class="visually-hidden">{{ '::Loading' | abpLocalization }}</span>
            </div>
          </div>
        } @else {
          <div class="table-responsive">
            <table class="table table-hover align-middle">
              <thead class="table-light">
                <tr>
                  <th>{{ '::PostingDate' | abpLocalization }}</th>
                  <th class="text-end">{{ '::Accounts' | abpLocalization }}</th>
                  <th class="text-end">{{ '::GainLossBooked' | abpLocalization }}</th>
                  <th class="text-end">{{ '::GainLossUnbooked' | abpLocalization }}</th>
                  <th class="text-end">{{ '::TotalGainLoss' | abpLocalization }}</th>
                  <th>{{ '::Status' | abpLocalization }}</th>
                  <th>{{ '::JournalEntries' | abpLocalization }}</th>
                </tr>
              </thead>
              <tbody>
                @for (row of rows(); track row.id) {
                  <tr>
                    <td><a [routerLink]="[row.id]">{{ row.postingDate | date: 'dd/MM/yyyy' }}</a></td>
                    <td class="text-end">{{ row.entryCount }}</td>
                    <td class="text-end">{{ row.gainLossBooked | number: '1.2-2' }}</td>
                    <td class="text-end">{{ row.gainLossUnbooked | number: '1.2-2' }}</td>
                    <td class="text-end fw-semibold" [class.text-success]="(row.totalGainLoss ?? 0) > 0"
                        [class.text-danger]="(row.totalGainLoss ?? 0) < 0">
                      {{ row.totalGainLoss | number: '1.2-2' }} {{ row.companyCurrency }}
                    </td>
                    <td><app-status-badge [status]="statusLabel(row.status)" /></td>
                    <td>
                      @if (journalState(row); as state) {
                        <span class="badge" [class]="state.cssClass">{{ state.labelKey | abpLocalization }}</span>
                      } @else {
                        —
                      }
                    </td>
                  </tr>
                } @empty {
                  <tr><td colspan="7" class="text-center text-muted py-4">{{ '::NoRecordsFound' | abpLocalization }}</td></tr>
                }
              </tbody>
            </table>
          </div>
          <app-pagination [totalCount]="totalCount()" [pageSize]="pageSize" [currentPage]="pageIndex()"
                          (pageChange)="changePage($event)" />
        }
      </div>
    </div>
  `,
})
export class ExchangeRateRevaluationListComponent implements OnInit {
  private service = inject(ExchangeRateRevaluationService);
  private companyContext = inject(CompanyContextService);
  private toaster = inject(ToasterService);

  readonly Status = ExchangeRateRevaluationStatus;
  readonly statusLabel = statusLabel;
  readonly journalState = journalState;
  readonly pageSize = 10;

  rows = signal<ExchangeRateRevaluationDto[]>([]);
  totalCount = signal(0);
  pageIndex = signal(0);
  status = signal<ExchangeRateRevaluationStatus | null>(null);
  isLoading = signal(false);

  ngOnInit(): void {
    this.load();
  }

  filterByStatus(status: ExchangeRateRevaluationStatus | null): void {
    this.status.set(status);
    this.pageIndex.set(0);
    this.load();
  }

  changePage(event: PageEvent): void {
    this.pageIndex.set(event.pageIndex);
    this.load();
  }

  load(): void {
    const companyId = this.companyContext.currentCompanyId();
    if (!companyId) {
      this.toaster.warn('::PleaseSelectCompanyFirst');
      return;
    }
    this.isLoading.set(true);
    this.service
      .getList({
        companyId,
        status: this.status() ?? undefined,
        skipCount: this.pageIndex() * this.pageSize,
        maxResultCount: this.pageSize,
      })
      .subscribe({
        next: result => {
          this.rows.set(result.items ?? []);
          this.totalCount.set(result.totalCount ?? 0);
          this.isLoading.set(false);
        },
        error: err => {
          this.isLoading.set(false);
          this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
        },
      });
  }
}
