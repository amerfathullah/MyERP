import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { LocalizationPipe } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { AccountingPeriodService } from '../../proxy/accounting/accounting-period.service';
import type { AccountingPeriodDto } from '../../proxy/accounting/models';
import { StatusBadgeComponent } from '../../shared/components/status-badge/status-badge.component';

@Component({
  standalone: true,
  selector: 'app-accounting-period-list',
  imports: [CommonModule, FormsModule, LocalizationPipe, StatusBadgeComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <div class="card">
      <div class="card-header d-flex justify-content-between align-items-center">
        <h5 class="mb-0">{{ '::AccountingPeriods' | abpLocalization }}</h5>
      </div>
      <div class="card-body">
        @if (periods().length === 0) {
          <div class="text-center text-muted py-5">
            <i class="fas fa-calendar-xmark fa-3x mb-3 d-block"></i>
            <p>{{ '::NoAccountingPeriodsYet' | abpLocalization }}</p>
          </div>
        } @else {
          <div class="table-responsive">
            <table class="table table-hover table-sm">
              <thead>
                <tr>
                  <th>{{ '::Name' | abpLocalization }}</th>
                  <th>{{ '::StartDate' | abpLocalization }}</th>
                  <th>{{ '::EndDate' | abpLocalization }}</th>
                  <th>{{ '::Status' | abpLocalization }}</th>
                  <th class="text-end">{{ '::Actions' | abpLocalization }}</th>
                </tr>
              </thead>
              <tbody>
                @for (p of periods(); track p.id) {
                  <tr>
                    <td class="fw-medium">{{ p.periodName }}</td>
                    <td>{{ p.startDate | date:'dd/MM/yyyy' }}</td>
                    <td>{{ p.endDate | date:'dd/MM/yyyy' }}</td>
                    <td><app-status-badge [status]="p.isClosed ? 'Closed' : 'Open'" /></td>
                    <td class="text-end">
                      @if (!p.isClosed && p.id) {
                        <button class="btn btn-outline-danger btn-sm" (click)="closeperiod(p.id)">
                          <i class="fas fa-lock me-1"></i>{{ '::Close' | abpLocalization }}
                        </button>
                      } @else if (p.isClosed) {
                        <span class="badge bg-dark"><i class="fas fa-lock me-1"></i>{{ '::Closed' | abpLocalization }}</span>
                      }
                    </td>
                  </tr>
                }
              </tbody>
            </table>
          </div>
        }
      </div>
    </div>
  `,
})
export class AccountingPeriodListComponent implements OnInit {
  private periodService = inject(AccountingPeriodService);
  private toaster = inject(ToasterService);
  private confirmation = inject(ConfirmationService);

  periods = signal<AccountingPeriodDto[]>([]);

  ngOnInit() {
    this.loadData();
  }

  loadData() {
    this.periodService.getList({ skipCount: 0, maxResultCount: 100, sorting: '' }).subscribe({
      next: (res) => this.periods.set(res.items ?? []),
      error: (err: any) => this.toaster.error(this.extractErrorMessage(err, '::OperationFailed')),
    });
  }

  closeperiod(id: string) {
    this.confirmation.warn('::CloseConfirmation', '::AreYouSure').subscribe((status) => {
      if (status !== Confirmation.Status.confirm) return;
      this.periodService.close(id).subscribe({
        next: () => {
          this.toaster.success('::SuccessfullyClosed');
          this.loadData();
        },
        error: (err: any) => this.toaster.error(this.extractErrorMessage(err, '::OperationFailed')),
      });
    });
  }

  private extractErrorMessage(err: any, fallback: string): string {
    return err?.error?.error?.data?.detail
      || err?.error?.error?.data?.reason
      || err?.error?.error?.message
      || fallback;
  }
}
