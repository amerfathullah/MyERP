import { Component, inject, signal, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { PaymentRequestService } from '../../proxy/accounting/payment-request.service';
import type { PaymentRequestDto } from '../../proxy/accounting/models';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { PageEvent, PaginationComponent } from '../../shared/components/pagination/pagination.component';
import { RouterModule } from '@angular/router';

@Component({
  standalone: true,
  selector: 'app-payment-request-list',
  imports: [CommonModule, FormsModule, LocalizationPipe, RouterModule, PaginationComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <div class="container-fluid my-3">
      <div class="card">
        <div class="card-header">
          <h5 class="mb-0"><i class="fas fa-credit-card me-2"></i>{{ '::PaymentRequests' | abpLocalization }}</h5>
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
                <option value="Paid">Paid</option>
                <option value="Cancelled">Cancelled</option>
              </select>
            </div>
          </div>
          @if (items().length === 0) {
            <div class="text-center text-muted py-4">
              <i class="fas fa-credit-card fa-2x mb-2"></i>
              <p>{{ '::NoPaymentRequestsYet' | abpLocalization }}</p>
            </div>
          } @else {
            <table class="table table-hover table-sm">
              <thead><tr>
                <th>{{ '::Reference' | abpLocalization }}</th>
                <th>{{ '::Party' | abpLocalization }}</th>
                <th class="text-end">{{ '::Amount' | abpLocalization }}</th>
                <th class="text-end">{{ '::Outstanding' | abpLocalization }}</th>
                <th>{{ '::Status' | abpLocalization }}</th>
              </tr></thead>
              <tbody>
                @for (item of items(); track item.id) {
                  <tr>
                    <td>
                      <a [routerLink]="['/accounting/payment-requests', item.id]" class="text-primary text-decoration-none">
                        {{ item.referenceDoctype || '—' }}{{ item.paymentRequestType ? (' (' + item.paymentRequestType + ')') : '' }}
                      </a>
                    </td>
                    <td>{{ item.partyName || '—' }}</td>
                    <td class="text-end">{{ item.currency ? (item.currency + ' ') : '' }}{{ item.grandTotal | number:'1.2-2' }}</td>
                    <td class="text-end">{{ item.outstandingAmount | number:'1.2-2' }}</td>
                    <td><span class="badge" [class]="getStatusClass(item.status ?? 0)">{{ getStatusLabel(item.status ?? 0) }}</span></td>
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
      error: (err: any) => this.toaster.error(this.extractErrorMessage(err, '::OperationFailed')),
    });
  }

  private extractErrorMessage(err: any, fallback: string): string {
    return err?.error?.error?.data?.detail
      || err?.error?.error?.data?.reason
      || err?.error?.error?.message
      || fallback;
  }

  getStatusClass(s: number) {
    return s === 0 ? 'bg-secondary' : s === 1 ? 'bg-info' : s === 2 ? 'bg-success' : 'bg-danger';
  }
  getStatusLabel(s: number) {
    return s === 0 ? 'Draft' : s === 1 ? 'Initiated' : s === 2 ? 'Paid' : 'Cancelled';
  }
}
