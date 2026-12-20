import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { StockBalanceService } from '../../proxy/inventory/stock-balance.service';
import { WarehouseService } from '../../proxy/inventory/warehouse.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import type { StockBalanceDto } from '../../proxy/inventory/models';
import { LoadingOverlayComponent } from '../../shared/components/loading-overlay/loading-overlay.component';
import { PaginationComponent } from '../../shared/components/pagination/pagination.component';
import { exportToCsv } from '../../shared/utils/csv-export';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-stock-balance',
  standalone: true,
  imports: [CommonModule, FormsModule, PageModule, LocalizationPipe, LoadingOverlayComponent, PaginationComponent],
  templateUrl: './stock-balance.component.html',
  changeDetection: ChangeDetectionStrategy.Eager,
  styleUrls: ['./stock-balance.component.scss'],
})
export class StockBalanceComponent implements OnInit {
  private service = inject(StockBalanceService);
  private warehouseService = inject(WarehouseService);
  private companyContext = inject(CompanyContextService);
  private confirmation = inject(ConfirmationService);
  private toaster = inject(ToasterService);

  items = signal<any[]>([]);
  totalCount = signal(0);
  isLoading = signal(false);
  recalculatingKey = signal<string | null>(null);
  warehouses = signal<any[]>([]);

  // Filters
  warehouseFilter = '';
  pageSize = 50;
  currentPage = 0;

  ngOnInit(): void {
    const companyId = this.companyContext.selectedCompanyId() || '';
    this.warehouseService.getList({ companyId: companyId || undefined, skipCount: 0, maxResultCount: 200, sorting: '' } as any).subscribe(
      res => this.warehouses.set(
        (res.items ?? []).filter((w: any) => !w.isGroup && (!companyId || !w.companyId || w.companyId === companyId))
      ));
    this.load();
  }

  load(): void {
    this.isLoading.set(true);
    const params: any = {
      skipCount: this.currentPage * this.pageSize,
      maxResultCount: this.pageSize,
    };
    if (this.warehouseFilter) params.warehouseId = this.warehouseFilter;

    this.service.getStockBalance(params).subscribe({
      next: (result) => {
        this.items.set(result.items ?? []);
        this.totalCount.set(result.totalCount ?? 0);
        this.isLoading.set(false);
      },
      error: (err: any) => { this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')); this.isLoading.set(false); },
    });
  }

  onWarehouseChange(): void {
    this.currentPage = 0;
    this.load();
  }

  onPageChange(event: any): void {
    this.currentPage = event.pageIndex;
    this.load();
  }

  recalculateBin(row: any): void {
    if (!row?.itemId || !row?.warehouseId) return;
    const key = `${row.itemId}:${row.warehouseId}`;
    this.confirmation.warn('::RecalculateBinConfirmation', '::AreYouSure').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      this.recalculatingKey.set(key);
      this.service.recalculateBinQty(row.itemId, row.warehouseId).subscribe({
        next: () => {
          this.recalculatingKey.set(null);
          this.toaster.success('::SuccessfullyUpdated');
          this.load();
        },
        error: (err: any) => {
          this.recalculatingKey.set(null);
          this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
        },
      });
    });
  }

  exportCsv(): void {
    exportToCsv('stock-balance', this.items(), [
      'itemName', 'warehouseName', 'actualQty', 'orderedQty',
      'reservedQty', 'projectedQty', 'stockValue', 'valuationRate',
    ]);
  }
}
