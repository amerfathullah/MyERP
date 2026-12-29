import { Component, inject, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { StatusBadgeComponent } from '../../shared/components/status-badge/status-badge.component';
import { LoadingOverlayComponent } from '../../shared/components/loading-overlay/loading-overlay.component';
import { LandedCostVoucherService } from '../../proxy/inventory/landed-cost-voucher.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import type { LandedCostVoucherDto } from '../../proxy/dtos/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

import { PaginationComponent, type PageEvent } from '../../shared/components/pagination/pagination.component';

@Component({
  selector: 'app-landed-cost-list',
  standalone: true,
  imports: [PaginationComponent, CommonModule, RouterModule, PageModule, LocalizationPipe, StatusBadgeComponent, LoadingOverlayComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  templateUrl: './landed-cost-list.component.html',
})
export class LandedCostListComponent implements OnInit {
  private service = inject(LandedCostVoucherService);
  private toaster = inject(ToasterService);
  private companyContext = inject(CompanyContextService);
  vouchers: LandedCostVoucherDto[] = [];
  totalCount = 0;
  isLoading = false;

  currentPage = 0;
  pageSize = 20;

  ngOnInit(): void {
    this.load();
  }

  load(): void {
    this.isLoading = true;
    const companyId = this.companyContext.currentCompanyId() || undefined;
    this.service.getList({ companyId, skipCount: this.currentPage * this.pageSize, maxResultCount: this.pageSize }).subscribe({
      next: (result) => {
        this.vouchers = result.items ?? [];
        this.totalCount = result.totalCount ?? 0;
        this.isLoading = false;
      },
      error: (err: any) => { this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')); this.isLoading = false; },
    });
  }

  getStatusLabel(status: number | undefined): string {
    return ['Draft', 'Submitted', '', '', 'Cancelled'][status ?? 0] ?? 'Draft';
  }

  getDistMethodLabel(method: number | undefined): string {
    return ['::ByQuantity', '::ByAmount', '::Manual'][method ?? 1] ?? '::ByAmount';
  }

  onPageChange(event: PageEvent): void { this.currentPage = event.pageIndex; this.load(); }
}