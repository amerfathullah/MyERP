import { Component, inject, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { LoadingOverlayComponent } from '../../shared/components/loading-overlay/loading-overlay.component';
import { getDocumentStatusLabel, StatusBadgeComponent } from '../../shared/components/status-badge/status-badge.component';
import { BlanketOrderService } from '../../proxy/sales/blanket-order.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import type { BlanketOrderDto } from '../../proxy/sales/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

import { PaginationComponent, type PageEvent } from '../../shared/components/pagination/pagination.component';

@Component({
  selector: 'app-blanket-order-list',
  standalone: true,
  imports: [PaginationComponent, CommonModule, FormsModule, RouterModule, PageModule, LocalizationPipe, LoadingOverlayComponent, StatusBadgeComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::BlanketOrders' | abpLocalization">
      <div class="d-flex justify-content-between align-items-center flex-wrap gap-2 mb-3">
        <div class="d-flex gap-2 flex-wrap">
          <input type="text" class="form-control form-control-sm" style="width:220px"
            [(ngModel)]="searchTerm" (keyup.enter)="onFilterChange()" [placeholder]="'::Placeholder:Search' | abpLocalization" />
          <select class="form-select form-select-sm" style="width:150px" [(ngModel)]="statusFilter" (ngModelChange)="onFilterChange()">
            <option value="">{{ '::AllStatuses' | abpLocalization }}</option>
            <option value="Draft">{{ '::Draft' | abpLocalization }}</option>
            <option value="Submitted">{{ '::Submitted' | abpLocalization }}</option>
            <option value="Closed">{{ '::Closed' | abpLocalization }}</option>
            <option value="Cancelled">{{ '::Cancelled' | abpLocalization }}</option>
          </select>
        </div>
        <button class="btn btn-primary btn-sm" routerLink="/sales/blanket-orders/new">
          <i class="fa fa-plus me-1"></i>{{ '::NewBlanketOrder' | abpLocalization }}
        </button>
      </div>

      @if (isLoading) { <app-loading-overlay /> }
      @if (!isLoading && orders.length === 0) {
        <div class="text-center py-5">
          <i class="fa fa-file-contract fa-3x text-muted mb-3 d-block"></i>
          <p class="text-muted">{{ '::NoBlanketOrdersYet' | abpLocalization }}</p>
        </div>
      } @else if (!isLoading) {
        <div class="card"><div class="card-body p-0">
          <table class="table table-hover align-middle mb-0">
            <thead><tr>
              <th>{{ '::OrderNumber' | abpLocalization }}</th>
              <th>{{ '::Party' | abpLocalization }}</th>
              <th>{{ '::Type' | abpLocalization }}</th>
              <th>{{ '::ValidFrom' | abpLocalization }}</th>
              <th>{{ '::ValidUntil' | abpLocalization }}</th>
              <th>{{ '::Items' | abpLocalization }}</th>
              <th>{{ '::Status' | abpLocalization }}</th>
              <th class="text-end">{{ '::Actions' | abpLocalization }}</th>
            </tr></thead>
            <tbody>
              @for (bo of orders; track bo.id) {
                <tr>
                  <td><a [routerLink]="['/sales/blanket-orders', bo.id]" class="fw-semibold text-decoration-none">{{ bo.orderNumber }}</a></td>
                  <td>{{ bo.partyName ?? '—' }}</td>
                  <td><span class="badge bg-info text-dark">{{ bo.orderType }}</span></td>
                  <td>{{ bo.fromDate | date:'dd/MM/yyyy' }}</td>
                  <td>{{ bo.toDate | date:'dd/MM/yyyy' }}</td>
                  <td>{{ (bo.items ?? []).length }}</td>
                  <td><app-status-badge [status]="getStatusLabel(bo.status)" /></td>
                  <td class="text-end text-nowrap">
                    <a class="btn btn-sm btn-outline-secondary me-1" [routerLink]="['/sales/blanket-orders', bo.id]">
                      {{ '::View' | abpLocalization }}
                    </a>
                    @if (bo.status === 0) {
                      <a class="btn btn-sm btn-outline-primary" [routerLink]="['/sales/blanket-orders', bo.id, 'edit']">
                        {{ '::Edit' | abpLocalization }}
                      </a>
                    }
                  </td>
                </tr>
              }
            </tbody>
          </table>
        </div></div>
      }
      <app-pagination [totalCount]="totalCount" [pageSize]="pageSize" [currentPage]="currentPage" (pageChange)="onPageChange($event)" />
  </abp-page>
  `,
})
export class BlanketOrderListComponent implements OnInit {
  private service = inject(BlanketOrderService);
  private toaster = inject(ToasterService);
  private companyContext = inject(CompanyContextService);
  orders: BlanketOrderDto[] = [];
  isLoading = false;
  searchTerm = '';
  statusFilter = '';
  totalCount = 0;

  currentPage = 0;
  pageSize = 20;

  ngOnInit(): void {
    this.load();
  }

  onFilterChange(): void {
    this.currentPage = 0;
    this.load();
  }

  load(): void {
    this.isLoading = true;
    const companyId = this.companyContext.currentCompanyId() || undefined;
    const params: any = { companyId, skipCount: this.currentPage * this.pageSize, maxResultCount: this.pageSize };
    if (this.searchTerm) params.filter = this.searchTerm;
    if (this.statusFilter) params.status = this.statusFilter;
    this.service.getList(params)
      .subscribe({
        next: (r) => { this.orders = r.items ?? []; this.totalCount = r.totalCount ?? 0; this.isLoading = false; },
        error: (err: any) => {
          this.isLoading = false;
          this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData'));
        },
      });
  }

  onPageChange(event: PageEvent): void { this.currentPage = event.pageIndex; this.load(); }

  getStatusLabel(status?: number): string {
    return getDocumentStatusLabel(status, 'Active');
  }
}
