import { Component, inject, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { RouterModule } from '@angular/router';
import { FormsModule } from '@angular/forms';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { SubscriptionService } from '../../proxy/sales/subscription.service';
import type { SubscriptionDto } from '../../proxy/sales/models';
import { PaginationComponent, type PageEvent } from '../../shared/components/pagination/pagination.component';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-subscription-list',
  standalone: true,
  imports: [PaginationComponent, CommonModule, RouterModule, FormsModule, PageModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::Subscriptions' | abpLocalization">
      <div class="d-flex justify-content-between align-items-center flex-wrap gap-2 mb-3">
        <div class="d-flex gap-2 flex-wrap">
          <input type="text" class="form-control form-control-sm" style="width:220px"
            [(ngModel)]="searchTerm" (keyup.enter)="onFilterChange()" [placeholder]="'::Placeholder:Search' | abpLocalization">
          <select class="form-select form-select-sm" style="width:160px" [(ngModel)]="statusFilter" (ngModelChange)="onFilterChange()">
            <option value="">{{ '::AllStatuses' | abpLocalization }}</option>
            <option value="Active">{{ '::Active' | abpLocalization }}</option>
            <option value="GracePeriod">{{ '::GracePeriod' | abpLocalization }}</option>
            <option value="PastDueDate">{{ '::PastDue' | abpLocalization }}</option>
            <option value="Unpaid">{{ '::Unpaid' | abpLocalization }}</option>
            <option value="Cancelled">{{ '::Cancelled' | abpLocalization }}</option>
            <option value="Completed">{{ '::Completed' | abpLocalization }}</option>
          </select>
        </div>
        <button class="btn btn-primary btn-sm" routerLink="/sales/subscriptions/new">
          <i class="fa fa-plus me-1"></i>{{ '::NewSubscription' | abpLocalization }}
        </button>
      </div>

      @if (isLoading) { <div class="text-center py-3"><i class="fa fa-spinner fa-spin fa-2x"></i></div> }
      @if (!isLoading && subscriptions.length === 0) {
        <div class="text-center py-5">
          <i class="fa fa-rotate fa-3x text-muted mb-3 d-block"></i>
          <p class="text-muted">{{ '::NoSubscriptionsYet' | abpLocalization }}</p>
        </div>
      } @else if (!isLoading) {
        <div class="card"><div class="card-body p-0">
          <table class="table table-hover align-middle mb-0">
            <thead><tr>
              <th>{{ '::SubscriptionNumber' | abpLocalization }}</th>
              <th>{{ '::Party' | abpLocalization }}</th>
              <th>{{ '::BillingInterval' | abpLocalization }}</th>
              <th>{{ '::BillingMode' | abpLocalization }}</th>
              <th>{{ '::CurrentPeriod' | abpLocalization }}</th>
              <th class="text-end">{{ '::Amount' | abpLocalization }}</th>
              <th>{{ '::Status' | abpLocalization }}</th>
              <th class="text-end">{{ '::Actions' | abpLocalization }}</th>
            </tr></thead>
            <tbody>
              @for (sub of subscriptions; track sub.id) {
                <tr>
                  <td>
                    <a [routerLink]="['/sales/subscriptions', sub.id]" class="fw-semibold text-decoration-none">
                      {{ sub.subscriptionNumber || '—' }}
                    </a>
                  </td>
                  <td>
                    {{ sub.partyName || '—' }}
                    <span class="badge bg-light text-dark border ms-1">{{ sub.partyType || 'Customer' }}</span>
                  </td>
                  <td>
                    @if ((sub.billingIntervalCount ?? 1) > 1) {
                      {{ sub.billingIntervalCount }} × {{ sub.billingInterval }}
                    } @else {
                      {{ sub.billingInterval }}
                    }
                  </td>
                  <td>
                    <span class="badge" [ngClass]="sub.isPrepaid ? 'bg-primary' : 'bg-light text-dark border'">
                      {{ (sub.isPrepaid ? '::Prepaid' : '::Postpaid') | abpLocalization }}
                    </span>
                  </td>
                  <td class="small text-muted">
                    @if (sub.currentInvoiceStart && sub.currentInvoiceEnd) {
                      {{ sub.currentInvoiceStart | date:'dd/MM/yyyy' }} – {{ sub.currentInvoiceEnd | date:'dd/MM/yyyy' }}
                    } @else {
                      {{ sub.startDate | date:'dd/MM/yyyy' }}
                    }
                  </td>
                  <td class="text-end fw-bold">{{ sub.totalPerInterval | number:'1.2-2' }}</td>
                  <td><span class="badge" [ngClass]="getStatusClass(sub.status)">{{ getStatusLabel(sub.status) }}</span></td>
                  <td class="text-end">
                    <a [routerLink]="['/sales/subscriptions', sub.id]" class="btn btn-sm btn-outline-secondary me-1">
                      {{ '::View' | abpLocalization }}
                    </a>
                    @if (sub.status !== 3 && sub.status !== 4) {
                      <a [routerLink]="['/sales/subscriptions', sub.id, 'edit']" class="btn btn-sm btn-outline-primary">
                        {{ '::Edit' | abpLocalization }}
                      </a>
                    }
                  </td>
                </tr>
              }
            </tbody>
          </table>
        </div></div>
        <app-pagination [totalCount]="totalCount" [pageSize]="pageSize" [currentPage]="currentPage" (pageChange)="onPageChange($event)" />
      }
    </abp-page>
  `,
})
export class SubscriptionListComponent implements OnInit {
  private service = inject(SubscriptionService);
  private toaster = inject(ToasterService);
  private companyContext = inject(CompanyContextService, { optional: true });
  subscriptions: SubscriptionDto[] = [];
  isLoading = false;
  searchTerm = '';
  statusFilter = '';
  totalCount = 0;
  currentPage = 0;
  pageSize = 20;

  ngOnInit(): void { this.loadData(); }

  onFilterChange(): void {
    this.currentPage = 0;
    this.loadData();
  }

  loadData() {
    this.isLoading = true;
    const params: any = { skipCount: this.currentPage * this.pageSize, maxResultCount: this.pageSize };
    const companyId = this.companyContext?.currentCompanyId();
    if (companyId) params.companyId = companyId;
    if (this.searchTerm) params.filter = this.searchTerm;
    if (this.statusFilter) params.status = this.statusFilter;
    this.service.getList(params)
      .subscribe({
        next: (r) => { this.subscriptions = r.items ?? []; this.totalCount = r.totalCount ?? 0; this.isLoading = false; },
        error: (err: any) => { this.isLoading = false; this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')); },
      });
  }

  getStatusLabel(s: number | undefined): string {
    return ['Active', 'Past Due', 'Unpaid', 'Cancelled', 'Completed', 'Grace Period'][s ?? 0] ?? 'Active';
  }

  getStatusClass(s: number | undefined): string {
    return ['bg-success', 'bg-warning text-dark', 'bg-danger', 'bg-secondary', 'bg-info', 'bg-warning text-dark'][s ?? 0] ?? 'bg-success';
  }

  onPageChange(event: PageEvent): void { this.currentPage = event.pageIndex; this.loadData(); }
}
