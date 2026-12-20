import { Component, inject, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { LoadingOverlayComponent } from '../../shared/components/loading-overlay/loading-overlay.component';
import { QualityInspectionService } from '../../proxy/inventory/quality-inspection.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import type { QualityInspectionDto } from '../../proxy/dtos/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

import { PaginationComponent, type PageEvent } from '../../shared/components/pagination/pagination.component';

@Component({
  selector: 'app-quality-inspection-list',
  standalone: true,
  imports: [PaginationComponent, CommonModule, RouterModule, PageModule, LocalizationPipe, LoadingOverlayComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  templateUrl: './quality-inspection-list.component.html',
})
export class QualityInspectionListComponent implements OnInit {
  private service = inject(QualityInspectionService);
  private toaster = inject(ToasterService);
  private companyContext = inject(CompanyContextService);
  inspections: QualityInspectionDto[] = [];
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
        this.inspections = result.items ?? [];
        this.totalCount = result.totalCount ?? 0;
        this.isLoading = false;
      },
      error: (err: any) => { this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')); this.isLoading = false; },
    });
  }

  getStatusLabel(status: number | undefined): string {
    return ['Draft', 'Accepted', 'Rejected'][status ?? 0] ?? 'Draft';
  }

  getTypeLabel(type: number | undefined): string {
    return ['Incoming', 'Outgoing', 'In Process'][type ?? 0] ?? 'Incoming';
  }

  onPageChange(event: PageEvent): void { this.currentPage = event.pageIndex; this.load(); }
}