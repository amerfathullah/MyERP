import { Component, inject, signal, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { LocalizationPipe, LocalizationService } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { PaymentRequestService } from '../../proxy/accounting/payment-request.service';
import type { PaymentRequestDto } from '../../proxy/accounting/models';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { PageEvent, PaginationComponent } from '../../shared/components/pagination/pagination.component';
import { RouterModule } from '@angular/router';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  standalone: true,
  selector: 'app-payment-request-list',
  imports: [CommonModule, FormsModule, LocalizationPipe, RouterModule, PaginationComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <div class="container-fluid my-3">
      <div class="card">
        <div class="card-header d-flex justify-content-between align-items-center">
          <h5 class="mb-0"><i class="fas fa-credit-card me-2"></i>{{ '::PaymentRequests' | abpLocalization }}</h5>
          <a class="btn btn-primary btn-sm" routerLink="/accounting/payment-requests/new">
            <i class="fas fa-plus me-1"></i>{{ '::NewPaymentRequest' | abpLocalization }}
          </a>
        </div>
        <div class="card-body">
          <div class="row mb-3 g-2">
            <div class="col-md-4">
              <input class="form-control form-control-sm" [placeholder]="'::Search' | abpLocalization" [(ngModel)]="searchTerm" (keyup.enter)="onFilterChange()" />
            </div>
            <div class="col-md-3">
              <select class="form-select form-select-sm" [(ngModel)]="statusFilter" (change)="onFilterChange()">
                <option value="">{{ '::AllStatuses' | abpLocalization }}</option>
                <option value="Draft">Draft</option>
                <option value="Initiated">Initiated</option>
                <option value="PartiallyPaid">{{ '::PartiallyPaid' | abpLocalization }}</option>
                <option value="Paid">Paid</option>
                <option value="Failed">Failed</option>
                <option value="Cancelled">Cancelled</option>
              </select>
            </div>
          </div>
          @if (items().length === 0) {
            <div class="text-center text-muted py-4">
              <i class="fas fa-credit-card fa-2x mb-2"></i>
              <p>{{ '::NoPaymentRequestsYet' | abpLocalization }}</p>
              <a class="btn btn-primary btn-sm" routerLink="/accounting/payment-requests/new">
                <i class="fas fa-plus me-1"></i>{{ '::NewPaymentRequest' | abpLocalization }}
              </a>
            </div>
          } @else {
            <table class="table table-hover table-sm align-middle">
              <thead><tr>
                <th>{{ '::Reference' | abpLocalization }}</th>
                <th>{{ '::PaymentType' | abpLocalization }}</th>
                <th>{{ '::Party' | abpLocalization }}</th>
                <th class="text-end">{{ '::Amount' | abpLocalization }}</th>
                <th class="text-end">{{ '::Outstanding' | abpLocalization }}</th>
                <th>{{ '::Status' | abpLocalization }}</th>
                <th class="text-end">{{ '::Actions' | abpLocalization }}</th>
              </tr></thead>
              <tbody>
                @for (item of items(); track item.id) {
                  <tr>
                    <td>
                      <a [routerLink]="['/accounting/payment-requests', item.id]" class="text-primary fw-semibold text-decoration-none">
                        {{ item.referenceNumber || item.referenceDoctype || '—' }}
                      </a>
                      @if (item.referenceNumber && item.referenceDoctype) {
                        <span class="text-muted small ms-1">({{ item.referenceDoctype }})</span>
                      }
                    </td>
                    <td>
                      <span class="badge" [class]="item.paymentRequestType === 'Outward' ? 'bg-warning text-dark' : 'bg-light text-dark border'">
                        {{ item.paymentRequestType || 'Inward' }}
                      </span>
                    </td>
                    <td>
                      <div>{{ item.partyName || '—' }}</div>
                      @if (item.emailTo) {
                        <div class="text-muted small">{{ item.emailTo }}</div>
                      }
                    </td>
                    <td class="text-end font-monospace">{{ item.currency ? (item.currency + ' ') : '' }}{{ item.grandTotal | number:'1.2-2' }}</td>
                    <td class="text-end font-monospace">{{ item.outstandingAmount | number:'1.2-2' }}</td>
                    <td><span class="badge" [class]="getStatusClass(item.status ?? 0)">{{ getStatusLabel(item.status ?? 0) }}</span></td>
                    <td class="text-end">
                      <div class="btn-group btn-group-sm">
                        <a class="btn btn-outline-secondary" [routerLink]="['/accounting/payment-requests', item.id]" [title]="'::View' | abpLocalization">
                          <i class="fas fa-eye"></i>
                        </a>
                        @if ((item.status ?? 0) === 0) {
                          <a class="btn btn-outline-primary" [routerLink]="['/accounting/payment-requests', item.id, 'edit']" [title]="'::Edit' | abpLocalization">
                            <i class="fas fa-pen"></i>
                          </a>
                          <button class="btn btn-outline-danger" (click)="deleteDraft(item)" [title]="'::Delete' | abpLocalization">
                            <i class="fas fa-trash"></i>
                          </button>
                        }
                      </div>
                    </td>
                  </tr>
                }
              </tbody>
            </table>
            <app-pagination
              [totalCount]="totalCount()"
              [pageSize]="pageSize"
              [currentPage]="currentPage"
              (pageChange)="onPageChange($event)">
            </app-pagination>
          }
        </div>
      </div>
    </div>
  `
})
export class PaymentRequestListComponent implements OnInit {
  private paymentRequestService = inject(PaymentRequestService);
  private companyContext = inject(CompanyContextService);
  private toaster = inject(ToasterService);
  private confirmation = inject(ConfirmationService, { optional: true });
  private l = inject(LocalizationService, { optional: true });
  items = signal<PaymentRequestDto[]>([]);
  totalCount = signal(0);
  pageSize = 20;
  currentPage = 0;
  searchTerm = '';
  statusFilter = '';

  ngOnInit() { this.load(); }

  onFilterChange() {
    this.currentPage = 0;
    this.load();
  }

  onPageChange(event: PageEvent) {
    this.currentPage = event.pageIndex;
    this.pageSize = event.pageSize;
    this.load();
  }

  load() {
    const companyId = this.companyContext.currentCompanyId() || undefined;
    const params: any = {
      companyId,
      skipCount: this.currentPage * this.pageSize,
      maxResultCount: this.pageSize,
    };
    if (this.searchTerm) params.filter = this.searchTerm;
    if (this.statusFilter) params.status = this.statusFilter;
    this.paymentRequestService.getList(params as any).subscribe({
      next: res => {
        this.items.set(res.items ?? []);
        this.totalCount.set(res.totalCount ?? 0);
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  deleteDraft(item: PaymentRequestDto): void {
    if (!item.id) return;
    const execute = () => {
      this.paymentRequestService.delete(item.id!).subscribe({
        next: () => {
          this.toaster.success(this.l ? this.l.instant('::SuccessfullyDeleted') : '::SuccessfullyDeleted');
          this.load();
        },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
    };
    if (!this.confirmation) {
      execute();
      return;
    }
    this.confirmation.warn('::DeleteConfirmation', '::AreYouSure').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      execute();
    });
  }

  getStatusClass(s: number) {
    if (s === 0) return 'bg-secondary';
    if (s === 1) return 'bg-info';
    if (s === 2) return 'bg-success';
    if (s === 4 || s === 5) return 'bg-warning text-dark';
    return 'bg-danger';
  }

  getStatusLabel(s: number) {
    if (s === 0) return 'Draft';
    if (s === 1) return 'Initiated';
    if (s === 2) return 'Paid';
    if (s === 4) return 'Failed';
    if (s === 5) return 'Partially Paid';
    return 'Cancelled';
  }
}
