import { Component, inject, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { AssetCapitalizationService } from '../../proxy/assets/asset-capitalization.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { PaginationComponent, type PageEvent } from '../../shared/components/pagination/pagination.component';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-asset-capitalization-list',
  standalone: true,
  imports: [PaginationComponent, CommonModule, RouterModule, PageModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::AssetCapitalization' | abpLocalization">
      <div class="d-flex justify-content-end gap-2 mb-3">
        <button class="btn btn-primary btn-sm" routerLink="/assets/capitalizations/new">
          <i class="fa fa-plus me-1"></i>{{ '::NewCapitalization' | abpLocalization }}
        </button>
      </div>
      @if (isLoading) {
        <div class="text-center py-5"><i class="fa fa-spinner fa-spin fa-2x"></i></div>
      }
      @if (!isLoading && items.length === 0) {
        <div class="text-center py-5">
          <i class="fa fa-building-circle-arrow-right fa-3x text-muted mb-3 d-block"></i>
          <p class="text-muted">{{ '::NoRecordsFound' | abpLocalization }}</p>
        </div>
      } @else if (!isLoading) {
        <div class="card"><div class="card-body">
          <table class="table table-hover mb-0">
            <thead><tr>
              <th>{{ '::TargetAsset' | abpLocalization }}</th>
              <th>{{ '::PostingDate' | abpLocalization }}</th>
              <th class="text-end">{{ '::TotalValue' | abpLocalization }}</th>
              <th>{{ '::Status' | abpLocalization }}</th>
            </tr></thead>
            <tbody>
              @for (c of items; track c.id) {
                <tr [routerLink]="['/assets/capitalizations', c.id]" style="cursor: pointer">
                  <td class="fw-semibold text-primary">{{ c.targetAssetName || c.capitalizationNumber }}</td>
                  <td>{{ c.postingDate | date:'dd/MM/yyyy' }}</td>
                  <td class="fw-bold text-end">{{ (c.totalCapitalizedAmount ?? 0) | number:'1.2-2' }}</td>
                  <td><span class="badge" [class]="getStatusClass(c.status)">{{ getStatusLabel(c.status) }}</span></td>
                </tr>
              }
            </tbody>
          </table>
        </div></div>
        <app-pagination [totalCount]="totalCount" [pageSize]="pageSize" [currentPage]="currentPage"
          (pageChange)="onPageChange($event)" />
      }
    </abp-page>
  `
})
export class AssetCapitalizationListComponent implements OnInit {
  private service = inject(AssetCapitalizationService);
  private companyContext = inject(CompanyContextService);
  private toaster = inject(ToasterService);
  items: any[] = [];
  isLoading = false;
  totalCount = 0;
  pageSize = 20;
  currentPage = 0;

  ngOnInit() { this.loadData(); }

  loadData() {
    this.isLoading = true;
    const companyId = this.companyContext.currentCompanyId();
    this.service.getList({ skipCount: this.currentPage * this.pageSize, maxResultCount: this.pageSize, companyId: companyId ?? undefined } as any).subscribe({
      next: res => { this.items = res.items ?? []; this.totalCount = res.totalCount ?? 0; this.isLoading = false; },
      error: (err: any) => {
        this.isLoading = false;
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      }
    });
  }

  getStatusLabel(status: number | string | undefined): string {
    if (typeof status === 'string') return status;
    return ['Draft', 'Submitted', 'Cancelled'][status ?? 0] ?? 'Draft';
  }

  getStatusClass(status: number | string | undefined): string {
    const label = this.getStatusLabel(status);
    switch (label) { case 'Submitted': return 'bg-success'; case 'Cancelled': return 'bg-danger'; default: return 'bg-secondary'; }
  }

  onPageChange(e: PageEvent) { this.currentPage = e.pageIndex; this.loadData(); }
}
