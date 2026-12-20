import { Component, inject, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { LoadingOverlayComponent } from '../../shared/components/loading-overlay/loading-overlay.component';
import { getDocumentStatusLabel, StatusBadgeComponent } from '../../shared/components/status-badge/status-badge.component';
import { SupplierQuotationService } from '../../proxy/purchasing/supplier-quotation.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import type { SupplierQuotationDto } from '../../proxy/purchasing/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

import { PaginationComponent, type PageEvent } from '../../shared/components/pagination/pagination.component';

@Component({
  selector: 'app-supplier-quotation-list',
  standalone: true,
  imports: [PaginationComponent, CommonModule, RouterModule, PageModule, LocalizationPipe, LoadingOverlayComponent, StatusBadgeComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::SupplierQuotations' | abpLocalization">
      <div class="d-flex justify-content-end gap-2 mb-3">
        <button class="btn btn-primary btn-sm" routerLink="/purchasing/supplier-quotations/new">
          <i class="fa fa-plus me-1"></i>{{ '::NewSupplierQuotation' | abpLocalization }}
        </button>
      </div>
      @if (isLoading) { <app-loading-overlay /> }
      @if (!isLoading && quotations.length === 0) {
        <div class="text-center py-5">
          <i class="fa fa-file-invoice-dollar fa-3x text-muted mb-3 d-block"></i>
          <p class="text-muted">{{ '::NoSupplierQuotationsYet' | abpLocalization }}</p>
        </div>
      } @else if (!isLoading) {
        <div class="card"><div class="card-body">
          <table class="table table-hover mb-0">
            <thead><tr>
              <th>{{ '::QuotationNumber' | abpLocalization }}</th>
              <th>{{ '::Supplier' | abpLocalization }}</th>
              <th>{{ '::Date' | abpLocalization }}</th>
              <th>{{ '::ValidTill' | abpLocalization }}</th>
              <th class="text-end">{{ '::GrandTotal' | abpLocalization }}</th>
              <th>{{ '::Status' | abpLocalization }}</th>
            </tr></thead>
            <tbody>
              @for (sq of quotations; track sq.id) {
                <tr>
                  <td><a [routerLink]="['/purchasing/supplier-quotations', sq.id]">{{ sq.quotationNumber ?? '—' }}</a></td>
                  <td>{{ sq.supplierName ?? '—' }}</td>
                  <td>{{ sq.transactionDate | date:'dd/MM/yyyy' }}</td>
                  <td>{{ sq.validTill ? (sq.validTill | date:'dd/MM/yyyy') : '—' }}</td>
                  <td class="text-end fw-bold">{{ sq.grandTotal | number:'1.2-2' }}</td>
                  <td><app-status-badge [status]="getStatusLabel(sq.status)" /></td>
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
export class SupplierQuotationListComponent implements OnInit {
  private service = inject(SupplierQuotationService);
  private toaster = inject(ToasterService);
  private companyContext = inject(CompanyContextService);
  quotations: SupplierQuotationDto[] = [];
  isLoading = false;
  totalCount = 0;

  currentPage = 0;
  pageSize = 20;

  ngOnInit(): void {
    this.load();
  }

  load(): void {
    this.isLoading = true;
    const companyId = this.companyContext.currentCompanyId() || undefined;
    this.service.getList({ companyId, skipCount: this.currentPage * this.pageSize, maxResultCount: this.pageSize })
      .subscribe({ next: (r) => { this.quotations = r.items ?? []; this.totalCount = r.totalCount ?? 0; this.isLoading = false; }, error: (err: any) => { this.isLoading = false; this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')); } });
  }

  onPageChange(event: PageEvent): void { this.currentPage = event.pageIndex; this.load(); }

  getStatusLabel(status?: number): string {
    return getDocumentStatusLabel(status);
  }
}
