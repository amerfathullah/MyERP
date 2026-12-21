import { Component, inject, signal, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { BomVarianceReportService } from '../../proxy/manufacturing/bom-variance-report.service';
import { BomVarianceReportDto } from '../../proxy/manufacturing/models';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { exportToCsv } from '../../shared/utils/csv-export';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';
import { firstDayOfMonthLocalDate, todayLocalDate } from '../../shared/utils/date-defaults.util';

@Component({
  standalone: true,
  imports: [CommonModule, FormsModule, LocalizationPipe],
  selector: 'app-bom-variance-report',
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <div class="card">
      <div class="card-header d-flex justify-content-between align-items-center">
        <h5 class="mb-0"><i class="fa fa-balance-scale me-2"></i>{{ '::BomVarianceReport' | abpLocalization }}</h5>
        @if (data()) {
          <button class="btn btn-sm btn-outline-secondary" (click)="exportCsv()">
            <i class="fa fa-download me-1"></i>{{ '::ExportCSV' | abpLocalization }}
          </button>
        }
      </div>
      <div class="card-body">
        <!-- Filters -->
        <div class="row g-2 mb-4">
          <div class="col-md-3">
            <label class="form-label">{{ '::From' | abpLocalization }}</label>
            <input type="date" class="form-control form-control-sm" [(ngModel)]="fromDate">
          </div>
          <div class="col-md-3">
            <label class="form-label">{{ '::To' | abpLocalization }}</label>
            <input type="date" class="form-control form-control-sm" [(ngModel)]="toDate">
          </div>
          <div class="col-md-4 d-flex align-items-center pt-3">
            <div class="form-check">
              <input class="form-check-input" type="checkbox" id="onlyOverproduced" [(ngModel)]="onlyOverproduced">
              <label class="form-check-label" for="onlyOverproduced">
                {{ '::OnlyOverproducedWorkOrders' | abpLocalization }}
              </label>
            </div>
          </div>
          <div class="col-md-2 d-flex align-items-end">
            <button class="btn btn-primary btn-sm w-100" (click)="loadData()" [disabled]="isLoading()">
              <i class="fa fa-sync me-1" [class.fa-spin]="isLoading()"></i>{{ '::Generate' | abpLocalization }}
            </button>
          </div>
        </div>

        @if (data(); as d) {
          <!-- KPI Cards -->
          <div class="row g-3 mb-4">
            <div class="col-md-3">
              <div class="border rounded p-3 text-center">
                <div class="fs-3 fw-bold text-primary">{{ d.totalWorkOrders }}</div>
                <small class="text-muted">{{ '::TotalWorkOrders' | abpLocalization }}</small>
              </div>
            </div>
            <div class="col-md-3">
              <div class="border rounded p-3 text-center">
                <div class="fs-4 fw-bold text-info">
                  {{ d.totalOrderedQty | number:'1.2-2' }} / {{ d.totalProducedQty | number:'1.2-2' }}
                </div>
                <small class="text-muted">{{ '::OrderedVsProducedFg' | abpLocalization }}</small>
              </div>
            </div>
            <div class="col-md-3">
              <div class="border rounded p-3 text-center">
                <div class="fs-4 fw-bold text-secondary">
                  {{ d.totalRequiredQty | number:'1.2-2' }} / {{ d.totalConsumedQty | number:'1.2-2' }}
                </div>
                <small class="text-muted">{{ '::RequiredVsConsumedRm' | abpLocalization }}</small>
              </div>
            </div>
            <div class="col-md-3">
              <div class="border rounded p-3 text-center" [class.border-danger]="d.totalVarianceQty > 0">
                <div class="fs-3 fw-bold" [class.text-danger]="d.totalVarianceQty > 0" [class.text-success]="d.totalVarianceQty <= 0">
                  {{ d.totalVarianceQty > 0 ? '+' : '' }}{{ d.totalVarianceQty | number:'1.2-2' }}
                </div>
                <small class="text-muted">{{ '::TotalVariance' | abpLocalization }}</small>
              </div>
            </div>
          </div>

          <!-- Table -->
          <div class="table-responsive">
            <table class="table table-sm table-hover align-middle">
              <thead class="table-light">
                <tr>
                  <th>{{ '::WorkOrder' | abpLocalization }}</th>
                  <th>{{ '::BOM' | abpLocalization }}</th>
                  <th>{{ '::FinishedGood' | abpLocalization }}</th>
                  <th class="text-end">{{ '::OrderedQty' | abpLocalization }}</th>
                  <th class="text-end">{{ '::ProducedQty' | abpLocalization }}</th>
                  <th>{{ '::RawMaterial' | abpLocalization }}</th>
                  <th class="text-end">{{ '::RequiredQty' | abpLocalization }}</th>
                  <th class="text-end">{{ '::ConsumedQty' | abpLocalization }}</th>
                  <th class="text-end">{{ '::Variance' | abpLocalization }}</th>
                </tr>
              </thead>
              <tbody>
                @for (row of d.rows; track row.workOrderId + '-' + row.rawMaterialItemId) {
                  <tr>
                    <td><strong>{{ row.workOrderNumber }}</strong></td>
                    <td><small class="text-muted">{{ row.bomNumber }}</small></td>
                    <td>
                      <div>{{ row.finishedGoodItemName }}</div>
                      <small class="text-muted">{{ row.finishedGoodItemCode }}</small>
                    </td>
                    <td class="text-end">{{ row.orderedQty | number:'1.2-2' }}</td>
                    <td class="text-end fw-medium">{{ row.producedQty | number:'1.2-2' }}</td>
                    <td>
                      <div>{{ row.rawMaterialItemName }}</div>
                      <small class="text-muted">{{ row.rawMaterialItemCode }}</small>
                    </td>
                    <td class="text-end">{{ row.requiredQty | number:'1.2-2' }}</td>
                    <td class="text-end">{{ row.consumedQty | number:'1.2-2' }}</td>
                    <td class="text-end">
                      <span class="badge" [class.bg-danger]="row.varianceQty > 0" [class.bg-success]="row.varianceQty <= 0">
                        {{ row.varianceQty > 0 ? '+' : '' }}{{ row.varianceQty | number:'1.2-2' }}
                      </span>
                    </td>
                  </tr>
                } @empty {
                  <tr>
                    <td colspan="9" class="text-center py-4 text-muted">{{ '::NoDataAvailable' | abpLocalization }}</td>
                  </tr>
                }
              </tbody>
            </table>
          </div>
        }
      </div>
    </div>
  `
})
export class BomVarianceReportComponent implements OnInit {
  private service = inject(BomVarianceReportService);
  private companyContext = inject(CompanyContextService);
  private toaster = inject(ToasterService);

  fromDate = '';
  toDate = '';
  onlyOverproduced = true;

  isLoading = signal(false);
  data = signal<BomVarianceReportDto | null>(null);

  ngOnInit(): void {
    const now = new Date();
    this.fromDate = firstDayOfMonthLocalDate(now);
    this.toDate = todayLocalDate(now);
    this.loadData();
  }

  loadData(): void {
    const companyId = this.companyContext.currentCompanyId();
    if (!companyId) return;

    this.isLoading.set(true);
    this.service.getReport({
      companyId,
      onlyOverproduced: this.onlyOverproduced,
      fromDate: this.fromDate ? this.fromDate : null,
      toDate: this.toDate ? this.toDate : null,
    }).subscribe({
      next: (res) => {
        this.data.set(res);
        this.isLoading.set(false);
      },
      error: (err: any) => { this.isLoading.set(false); this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')); },
    });
  }

  exportCsv(): void {
    const d = this.data();
    if (!d || !d.rows.length) return;

    const exportRows = d.rows.map(r => ({
      WorkOrderNumber: r.workOrderNumber,
      BomNumber: r.bomNumber,
      FinishedGoodCode: r.finishedGoodItemCode,
      FinishedGoodName: r.finishedGoodItemName,
      OrderedQty: r.orderedQty,
      ProducedQty: r.producedQty,
      RawMaterialCode: r.rawMaterialItemCode,
      RawMaterialName: r.rawMaterialItemName,
      RequiredQty: r.requiredQty,
      ConsumedQty: r.consumedQty,
      VarianceQty: r.varianceQty,
    }));

    const columns = [
      'WorkOrderNumber',
      'BomNumber',
      'FinishedGoodCode',
      'FinishedGoodName',
      'OrderedQty',
      'ProducedQty',
      'RawMaterialCode',
      'RawMaterialName',
      'RequiredQty',
      'ConsumedQty',
      'VarianceQty',
    ];

    exportToCsv(`bom-variance-report-${this.fromDate}-to-${this.toDate}.csv`, exportRows, columns);
  }
}
