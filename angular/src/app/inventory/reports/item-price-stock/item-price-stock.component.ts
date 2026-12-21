import { Component, inject, signal, OnInit, computed, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { ItemPriceStockService } from '../../../proxy/inventory/item-price-stock.service';
import type {
  ItemPriceStockReportDto,
  ItemPriceStockRowDto,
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
  selector: 'app-item-price-stock',
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <div class="card">
      <div class="card-header d-flex justify-content-between align-items-center">
        <div>
          <h5 class="mb-0">
            <i class="fa fa-tags me-2 text-success"></i>{{ '::ItemPriceStock' | abpLocalization }}
          </h5>
          <small class="text-muted">{{ '::ItemPriceStockDescription' | abpLocalization }}</small>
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
          <div class="col-md-4 col-sm-6">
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
                id="inStockOnlyCheck"
                [(ngModel)]="inStockOnly"
                (change)="loadData()"
              />
              <label class="form-check-label small fw-semibold" for="inStockOnlyCheck">
                {{ '::InStockOnly' | abpLocalization }}
              </label>
            </div>
          </div>
          <div class="col-md-3 col-sm-6">
            <button class="btn btn-primary btn-sm w-100" (click)="loadData()" [disabled]="isLoading()">
              <i class="fa fa-sync me-1" [class.fa-spin]="isLoading()"></i>{{ '::Generate' | abpLocalization }}
            </button>
          </div>
        </div>

        <!-- Summary KPI Cards -->
        @if (data()) {
          <div class="row g-3 mb-4">
            <div class="col-md-3 col-sm-6">
              <div class="card bg-light border-0 shadow-sm h-100">
                <div class="card-body p-3">
                  <div class="text-muted small text-uppercase fw-semibold">{{ '::TotalItems' | abpLocalization }}</div>
                  <div class="h3 mb-0 text-primary mt-1">
                    {{ data()!.totalItems }}
                  </div>
                </div>
              </div>
            </div>
            <div class="col-md-3 col-sm-6">
              <div class="card bg-light border-0 shadow-sm h-100">
                <div class="card-body p-3">
                  <div class="text-muted small text-uppercase fw-semibold">{{ '::TotalStockAvailable' | abpLocalization }}</div>
                  <div class="h3 mb-0 text-success mt-1">
                    {{ data()!.totalStockAvailable | number: '1.2-4' }}
                  </div>
                </div>
              </div>
            </div>
            <div class="col-md-3 col-sm-6">
              <div class="card bg-light border-0 shadow-sm h-100">
                <div class="card-body p-3">
                  <div class="text-muted small text-uppercase fw-semibold">{{ '::TotalStockValue' | abpLocalization }}</div>
                  <div class="h3 mb-0 text-dark mt-1">
                    {{ data()!.totalStockValue | number: '1.2-2' }}
                  </div>
                </div>
              </div>
            </div>
            <div class="col-md-3 col-sm-6">
              <div class="card bg-light border-0 shadow-sm h-100">
                <div class="card-body p-3">
                  <div class="text-muted small text-uppercase fw-semibold">{{ '::TotalSellingValue' | abpLocalization }}</div>
                  <div class="h3 mb-0 text-info mt-1">
                    {{ data()!.totalSellingValue | number: '1.2-2' }}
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
            {{ '::NoItemPriceStockFound' | abpLocalization }}
          </div>
        } @else {
          <div class="table-responsive">
            <table class="table table-hover align-middle table-sm border">
              <thead class="table-light">
                <tr>
                  <th>{{ '::ItemCode' | abpLocalization }}</th>
                  <th>{{ '::ItemName' | abpLocalization }}</th>
                  <th>{{ '::Warehouse' | abpLocalization }}</th>
                  <th class="text-end">{{ '::StockAvailable' | abpLocalization }}</th>
                  <th class="text-end">{{ '::BuyingRate' | abpLocalization }}</th>
                  <th class="text-end">{{ '::SellingRate' | abpLocalization }}</th>
                  <th class="text-end">{{ '::ValuationRate' | abpLocalization }}</th>
                  <th class="text-end">{{ '::StockValue' | abpLocalization }}</th>
                </tr>
              </thead>
              <tbody>
                @for (row of filteredRows(); track $index) {
                  <tr>
                    <td class="fw-semibold text-primary">{{ row.itemCode }}</td>
                    <td>
                      <div>{{ row.itemName }}</div>
                      @if (row.brand) {
                        <small class="text-muted">Brand: {{ row.brand }}</small>
                      }
                    </td>
                    <td>{{ row.warehouseName || '—' }}</td>
                    <td class="text-end fw-bold">
                      {{ row.stockAvailable | number: '1.2-4' }}
                      @if (row.stockUom) {
                        <small class="text-muted ms-1">{{ row.stockUom }}</small>
                      }
                    </td>
                    <td class="text-end">
                      {{ row.buyingRate | number: '1.2-2' }}
                      @if (row.buyingPriceListName) {
                        <br /><small class="text-muted">{{ row.buyingPriceListName }}</small>
                      }
                    </td>
                    <td class="text-end text-success fw-semibold">
                      {{ row.sellingRate | number: '1.2-2' }}
                      @if (row.sellingPriceListName) {
                        <br /><small class="text-muted">{{ row.sellingPriceListName }}</small>
                      }
                    </td>
                    <td class="text-end">{{ row.valuationRate | number: '1.2-4' }}</td>
                    <td class="text-end fw-semibold">{{ row.stockValue | number: '1.2-2' }}</td>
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
export class ItemPriceStockComponent implements OnInit {
  private itemPriceStockService = inject(ItemPriceStockService);
  private warehouseService = inject(WarehouseService);
  private companyContextService = inject(CompanyContextService);
  private toaster = inject(ToasterService);

  data = signal<ItemPriceStockReportDto | null>(null);
  warehouses = signal<WarehouseDto[]>([]);
  isLoading = signal(false);

  selectedWarehouseId = '';
  inStockOnly = false;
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
        (r.brand && r.brand.toLowerCase().includes(term)) ||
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
    this.itemPriceStockService
      .getReport({
        companyId: companyId || null,
        warehouseId: this.selectedWarehouseId || null,
        inStockOnly: this.inStockOnly,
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
      brand: r.brand || '',
      warehouseName: r.warehouseName || '',
      stockAvailable: r.stockAvailable,
      stockUom: r.stockUom || '',
      buyingPriceListName: r.buyingPriceListName || '',
      buyingRate: r.buyingRate,
      sellingPriceListName: r.sellingPriceListName || '',
      sellingRate: r.sellingRate,
      valuationRate: r.valuationRate,
      stockValue: r.stockValue,
    }));

    exportToCsv(
      `item_price_stock_${todayLocalDate()}.csv`,
      exportData,
      [
        'itemCode',
        'itemName',
        'brand',
        'warehouseName',
        'stockAvailable',
        'stockUom',
        'buyingPriceListName',
        'buyingRate',
        'sellingPriceListName',
        'sellingRate',
        'valuationRate',
        'stockValue',
      ]
    );
  }
}
