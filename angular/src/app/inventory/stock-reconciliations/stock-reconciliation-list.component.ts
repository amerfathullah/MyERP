import { Component, inject, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { StatusBadgeComponent } from '../../shared/components/status-badge/status-badge.component';
import { LoadingOverlayComponent } from '../../shared/components/loading-overlay/loading-overlay.component';
import { StockReconciliationService } from '../../proxy/inventory/stock-reconciliation.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import type { StockReconciliationDto } from '../../proxy/dtos/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

import { PaginationComponent, type PageEvent } from '../../shared/components/pagination/pagination.component';

@Component({
  selector: 'app-stock-reconciliation-list',
  standalone: true,
  imports: [PaginationComponent, CommonModule, FormsModule, RouterModule, PageModule, LocalizationPipe, StatusBadgeComponent, LoadingOverlayComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  templateUrl: './stock-reconciliation-list.component.html',
})
export class StockReconciliationListComponent implements OnInit {
  private service = inject(StockReconciliationService);
  private toaster = inject(ToasterService);
  private companyContext = inject(CompanyContextService);
  reconciliations: StockReconciliationDto[] = [];
  totalCount = 0;
  isLoading = false;
  searchTerm = '';

  currentPage = 0;
  pageSize = 20;

  ngOnInit(): void {
    this.load();
  }

  load(): void {
    this.isLoading = true;
    const companyId = this.companyContext.currentCompanyId() || undefined;
    this.service.getList({
      companyId,
      filter: this.searchTerm.trim() || undefined,
      skipCount: this.currentPage * this.pageSize,
      maxResultCount: this.pageSize,
    }).subscribe({
      next: (result) => {
        this.reconciliations = result.items ?? [];
        this.totalCount = result.totalCount ?? 0;
        this.isLoading = false;
      },
      error: (err: any) => { this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')); this.isLoading = false; },
    });
  }

  onSearch(term: string): void {
    this.searchTerm = term;
    this.currentPage = 0;
    this.load();
  }

  getStatusLabel(status: number | undefined): string {
    return ['Draft', 'Submitted', '', '', 'Cancelled'][status ?? 0] ?? 'Draft';
  }

  onPageChange(event: PageEvent): void { this.currentPage = event.pageIndex; this.load(); }
}