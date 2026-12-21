import { Component, inject, signal, OnInit, computed, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { AvailableBatchReportService } from '../../../proxy/inventory/available-batch-report.service';
import type {
  AvailableBatchReportDto,
  AvailableBatchRowDto,
  WarehouseDto,
} from '../../../proxy/inventory/models';
import { WarehouseService } from '../../../proxy/inventory/warehouse.service';
import { CompanyContextService } from '../../../shared/services/company-context.service';
import { exportToCsv } from '../../../shared/utils/csv-export';
import { extractAbpErrorMessage } from '../../../shared/utils/abp-error.util';

import { todayLocalDate } from '../../../shared/utils/date-defaults.util';
@Component({
  standalone: true,
  imports: [CommonModule, FormsModule, LocalizationPipe],
  selector: 'app-available-batch',
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <div class="card">
      <div class="card-header d-flex justify-content-between align-items-center">
        <div>
          <h5 class="mb-0">
            <i class="fa fa-boxes-stacked me-2 text-primary"></i>{{ '::AvailableBatchReport' | abpLocalization }}
          </h5>
          <small class="text-muted">{{ '::AvailableBatchReportDescription' | abpLocalization }}</small>
        </div>
        <div class="d-flex gap-2">
          @if (data() && data()!.rows && data()!.rows.length > 0) {
            <button class="btn btn-sm btn-outline-secondary" (click)="exportCsv()">
              <i class="fa fa-download me-1"></i>{{ '::ExportCSV' | abpLocalization }}
            </button>
          }
        </div>
      </div>

      <div class="card-body">
        <!-- Filters -->
        <div class="row g-2 mb-4 align-items-end">
          <div class="col-md-3 col-sm-6">
            <label class="form-label small fw-semibold">{{ '::Warehouse' | abpLocalization }}</label>
            <select class="form-select form-select-sm" [(ngModel)]="selectedWarehouseId" (change)="loadData()">
              <option value="">{{ '::AllWarehouses' | abpLocalization }}</option>
              @for (w of warehouses(); track w.id) {
                <option [value]="w.id">{{ w.name }}</option>
              }
            </select>
          </div>
          <div class="col-md-2 col-sm-6">
            <label class="form-label small fw-semibold">{{ '::OnThisDate' | abpLocalization }}</label>
            <input
              type="date"
              class="form-control form-control-sm"
              [(ngModel)]="toDate"
              (change)="loadData()"
            />
          </div>
          <div class="col-md-3 col-sm-6">
            <label class="form-label small fw-semibold">{{ '::Search' | abpLocalization }}</label>
            <input
              type="text"
              class="form-control form-control-sm"
              [placeholder]="'::Search' | abpLocalization"
              [(ngModel)]="searchTerm"
            />
          </div>
          <div class="col-md-2 col-sm-6">
            <div class="form-check mb-1">
              <input
                class="form-check-input"
                type="checkbox"
                id="includeExpiredCheck"
                [(ngModel)]="includeExpiredBatches"
                (change)="loadData()"
              />
              <label class="form-check-label small fw-semibold" for="includeExpiredCheck">
                {{ '::IncludeExpiredBatches' | abpLocalization }}
              </label>
            </div>
          </div>
          <div class="col-md-2 col-sm-6">
            <button class="btn btn-primary btn-sm w-100" (click)="loadData()" [disabled]="isLoading()">
              <i class="fa fa-sync me-1" [class.fa-spin]="isLoading()"></i>{{ '::Generate' | abpLocalization }}
            </button>
          </div>
        </div>

        <!-- Summary KPI Cards -->
        @if (data()) {
          <div class="row g-3 mb-4">
            <div class="col-md-4 col-sm-6">
              <div class="card bg-light border-0 shadow-sm h-100">
                <div class="card-body p-3">
                  <div class="text-muted small text-uppercase fw-semibold">{{ '::TotalBatches' | abpLocalization }}</div>
                  <div class="h3 mb-0 text-primary mt-1">
                    {{ data()!.totalBatches }}
                  </div>
                </div>
              </div>
            </div>
            <div class="col-md-4 col-sm-6">
              <div class="card bg-light border-0 shadow-sm h-100">
                <div class="card-body p-3">
                  <div class="text-muted small text-uppercase fw-semibold">{{ '::TotalBalanceQty' | abpLocalization }}</div>
                  <div class="h3 mb-0 text-success mt-1">
                    {{ data()!.totalBalanceQty | number: '1.2-4' }}
                  </div>
                </div>
              </div>
            </div>
            <div class="col-md-4 col-sm-6">
              <div class="card bg-light border-0 shadow-sm h-100">
                <div class="card-body p-3">
                  <div class="text-muted small text-uppercase fw-semibold">{{ '::ExpiredBatches' | abpLocalization }}</div>
                  <div class="h3 mb-0 mt-1" [class.text-danger]="data()!.expiredBatchesCount > 0" [class.text-secondary]="data()!.expiredBatchesCount === 0">
                    {{ data()!.expiredBatchesCount }}
                  </div>
                </div>
              </div>
            </div>
          </div>
        }

        <!-- Table -->
        @if (isLoading()) {
          <div class="text-center py-5">
            <div class="spinner-border text-primary" role="status">
              <span class="visually-hidden">{{ '::Loading' | abpLocalization }}</span>
            </div>
          </div>
        } @else if (filteredRows().length === 0) {
          <div class="text-center py-5 text-muted">
            <i class="fa fa-info-circle fa-2x mb-2 d-block"></i>
            {{ '::NoAvailableBatchFound' | abpLocalization }}
          </div>
        } @else {
          <div class="table-responsive">
            <table class="table table-hover align-middle table-sm border">
              <thead class="table-light">
                <tr>
                  <th>{{ '::ItemCode' | abpLocalization }}</th>
                  <th>{{ '::ItemName' | abpLocalization }}</th>
                  <th>{{ '::Warehouse' | abpLocalization }}</th>
                  <th>{{ '::BatchNo' | abpLocalization }}</th>
                  <th>{{ '::ExpiryDate' | abpLocalization }}</th>
                  <th class="text-end">{{ '::BalanceQty' | abpLocalization }}</th>
                </tr>
              </thead>
              <tbody>
                @for (row of filteredRows(); track $index) {
                  <tr>
                    <td class="fw-semibold text-primary">{{ row.itemCode }}</td>
                    <td>{{ row.itemName }}</td>
                    <td>{{ row.warehouseName || '—' }}</td>
                    <td>
                      <span class="badge bg-secondary font-monospace">{{ row.batchNo }}</span>
                    </td>
                    <td>
                      @if (row.expiryDate) {
                        <span>{{ row.expiryDate | date: 'mediumDate' }}</span>
                        @if (row.isExpired) {
                          <span class="badge bg-danger ms-2">{{ '::Expired' | abpLocalization }}</span>
                        } @else if (row.daysToExpiry !== null && row.daysToExpiry !== undefined && row.daysToExpiry <= 30) {
                          <span class="badge bg-warning text-dark ms-2">{{ row.daysToExpiry }}d</span>
                        }
                      } @else {
                        <span class="text-muted">—</span>
                      }
                    </td>
                    <td class="text-end fw-bold">
                      {{ row.balanceQty | number: '1.2-4' }}
                      @if (row.stockUom) {
                        <small class="text-muted ms-1">{{ row.stockUom }}</small>
                      }
                    </td>
                  </tr>
                }
              </tbody>
            </table>
          </div>
        }
      </div>
    </div>
  `,
})
export class AvailableBatchComponent implements OnInit {
  private availableBatchService = inject(AvailableBatchReportService);
  private warehouseService = inject(WarehouseService);
  private companyContextService = inject(CompanyContextService);
  private toaster = inject(ToasterService);

  data = signal<AvailableBatchReportDto | null>(null);
  warehouses = signal<WarehouseDto[]>([]);
  isLoading = signal(false);

  selectedWarehouseId = '';
  toDate = todayLocalDate();
  includeExpiredBatches = false;
  searchTerm = '';

  filteredRows = computed(() => {
    const report = this.data();
    if (!report || !report.rows) return [];
    const term = this.searchTerm.trim().toLowerCase();
    if (!term) return report.rows;
    return report.rows.filter(
      r =>
        r.itemCode.toLowerCase().includes(term) ||
        r.itemName.toLowerCase().includes(term) ||
        r.batchNo.toLowerCase().includes(term) ||
        (r.warehouseName && r.warehouseName.toLowerCase().includes(term))
    );
  });

  ngOnInit(): void {
    this.loadWarehouses();
    this.loadData();
  }

  loadWarehouses(): void {
    const companyId = this.companyContextService.selectedCompanyId() || '';
    this.warehouseService.getList({ companyId: companyId || undefined, maxResultCount: 100 } as any).subscribe({
      next: res => {
        this.warehouses.set(
          (res.items || []).filter(
            (w: any) => !w.isGroup && (!companyId || !w.companyId || w.companyId === companyId)
          )
        );
      },
    });
  }

  loadData(): void {
    const companyId = this.companyContextService.selectedCompanyId();

    this.isLoading.set(true);
    this.availableBatchService
      .getReport({
        companyId: companyId || null,
        warehouseId: this.selectedWarehouseId || null,
        toDate: this.toDate ? `${this.toDate}T23:59:59Z` : null,
        includeExpiredBatches: this.includeExpiredBatches,
        searchTerm: this.searchTerm || null,
      })
      .subscribe({
        next: res => {
          this.data.set(res);
          this.isLoading.set(false);
        },
        error: (err: any) => {
          this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
          this.isLoading.set(false);
        },
      });
  }

  exportCsv(): void {
    const rows = this.filteredRows();
    if (!rows || rows.length === 0) return;

    const exportData = rows.map(r => ({
      itemCode: r.itemCode,
      itemName: r.itemName,
      warehouseName: r.warehouseName || '',
      batchNo: r.batchNo,
      expiryDate: r.expiryDate || '',
      balanceQty: r.balanceQty,
      stockUom: r.stockUom || '',
      isExpired: r.isExpired ? 'Yes' : 'No',
    }));

    exportToCsv(
      `available_batch_${this.toDate || todayLocalDate()}.csv`,
      exportData,
      [
        'itemCode',
        'itemName',
        'warehouseName',
        'batchNo',
        'expiryDate',
        'balanceQty',
        'stockUom',
        'isExpired',
      ]
    );
  }
}
