import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { RouterLink } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { StockReservationService } from '../../proxy/inventory/stock-reservation.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { WarehouseService } from '../../proxy/inventory/warehouse.service';
import { FormsModule } from '@angular/forms';
import { PaginationComponent, type PageEvent } from '../../shared/components/pagination/pagination.component';
import { StatusBadgeComponent } from '../../shared/components/status-badge/status-badge.component';
import { CompanyContextService } from '../../shared/services/company-context.service';
import type { StockReservationEntryDto } from '../../proxy/inventory/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-stock-reservation-list',
  standalone: true,
  imports: [CommonModule, RouterLink, PageModule, LocalizationPipe, FormsModule,
    PaginationComponent, StatusBadgeComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::StockReservations' | abpLocalization">
      <div class="card">
        <div class="card-header d-flex justify-content-between align-items-center">
          <h5 class="mb-0">{{ '::StockReservations' | abpLocalization }}</h5>
          <a class="btn btn-primary btn-sm" routerLink="/inventory/stock-reservations/new">
            <i class="fa fa-plus me-1"></i>{{ '::NewStockReservation' | abpLocalization }}
          </a>
        </div>
        <div class="card-body">
          <div class="row mb-3">
            <div class="col-md-4">
              <input type="text" class="form-control form-control-sm"
                [placeholder]="'::Search' | abpLocalization"
                [(ngModel)]="searchTerm" (keyup.enter)="onFilterChange()">
            </div>
            <div class="col-md-3">
              <select class="form-select form-select-sm" [(ngModel)]="statusFilter" (ngModelChange)="onFilterChange()">
                <option value="">{{ '::AllStatuses' | abpLocalization }}</option>
                <option value="Submitted">Active</option>
                <option value="Cancelled">Cancelled</option>
              </select>
            </div>
          </div>

          @if (isLoading()) {
            <div class="text-center py-4"><i class="fa fa-spinner fa-spin fa-2x"></i></div>
          } @else if (items().length === 0) {
            <div class="text-center py-5">
              <i class="fa fa-lock fa-3x text-muted mb-3 d-block"></i>
              <p class="text-muted">{{ '::NoStockReservationsYet' | abpLocalization }}</p>
              <a class="btn btn-primary" routerLink="/inventory/stock-reservations/new">
                <i class="fa fa-plus me-1"></i>{{ '::NewStockReservation' | abpLocalization }}
              </a>
            </div>
          } @else {
            <table class="table table-hover mb-0">
              <thead><tr>
                <th>{{ '::Item' | abpLocalization }}</th>
                <th>{{ '::Warehouse' | abpLocalization }}</th>
                <th>{{ '::VoucherType' | abpLocalization }}</th>
                <th class="text-end">{{ '::ReservedQty' | abpLocalization }}</th>
                <th class="text-end">{{ '::DeliveredQty' | abpLocalization }}</th>
                <th class="text-end">{{ '::AvailableQty' | abpLocalization }}</th>
                <th>{{ '::Status' | abpLocalization }}</th>
                <th>{{ '::Date' | abpLocalization }}</th>
                <th></th>
              </tr></thead>
              <tbody>
                @for (sre of items(); track sre.id) {
                  <tr>
                    <td class="text-truncate" style="max-width:180px">
                      <a [routerLink]="['/inventory/stock-reservations', sre.id]" class="text-decoration-none fw-semibold">
                        {{ itemNames()[sre.itemId ?? ''] || sre.itemId || '—' }}
                      </a>
                    </td>
                    <td class="text-truncate" style="max-width:150px">{{ warehouseNames()[sre.warehouseId ?? ''] || '—' }}</td>
                    <td><span class="badge bg-info">{{ sre.voucherType }}</span></td>
                    <td class="text-end fw-semibold">{{ sre.reservedQty | number:'1.2-2' }}</td>
                    <td class="text-end">{{ sre.deliveredQty | number:'1.2-2' }}</td>
                    <td class="text-end" [class.text-danger]="(sre.availableQty ?? 0) <= 0"
                        [class.text-success]="(sre.availableQty ?? 0) > 0">
                      {{ sre.availableQty | number:'1.2-2' }}
                    </td>
                    <td><app-status-badge [status]="sre.status === 0 ? 'Draft' : (sre.status === 1 ? 'Submitted' : 'Cancelled')" /></td>
                    <td>{{ sre.creationTime | date:'dd/MM/yyyy' }}</td>
                    <td>
                      @if (sre.status === 1) {
                        <button class="btn btn-outline-danger btn-sm" (click)="cancelReservation(sre)">
                          <i class="fa fa-times"></i>
                        </button>
                      }
                    </td>
                  </tr>
                }
              </tbody>
            </table>
          }
        </div>
      </div>
      <app-pagination [totalCount]="totalCount()" [pageSize]="pageSize"
        [currentPage]="currentPage" (pageChange)="onPageChange($event)" />
    </abp-page>
  `,
})
export class StockReservationListComponent implements OnInit {
  private service = inject(StockReservationService);
  private companyContext = inject(CompanyContextService);
  private itemService = inject(ItemService);
  private warehouseService = inject(WarehouseService);
  private confirmation = inject(ConfirmationService);
  private toaster = inject(ToasterService);

  itemNames = signal<Record<string, string>>({});
  warehouseNames = signal<Record<string, string>>({});

  items = signal<StockReservationEntryDto[]>([]);
  totalCount = signal(0);
  isLoading = signal(false);
  searchTerm = '';
  statusFilter = '';
  currentPage = 0;
  pageSize = 20;

  ngOnInit(): void {
    this.loadData();
    const companyId = this.companyContext.currentCompanyId() || undefined;
    this.itemService.getList({ companyId, skipCount: 0, maxResultCount: 500, sorting: '' }).subscribe(r => {
      const map: Record<string, string> = {};
      (r.items ?? []).forEach((i: any) => { map[i.id] = i.itemCode || i.itemName || i.id; });
      this.itemNames.set(map);
    });
    this.warehouseService.getList({ companyId, skipCount: 0, maxResultCount: 200, sorting: 'name asc' } as any).subscribe(r => {
      const map: Record<string, string> = {};
      (r.items ?? []).forEach((w: any) => { map[w.id] = w.name || w.id; });
      this.warehouseNames.set(map);
    });
  }

  onFilterChange(): void {
    this.currentPage = 0;
    this.loadData();
  }

  loadData(): void {
    this.isLoading.set(true);
    const cid = this.companyContext.currentCompanyId();

    this.service.getList({
      skipCount: this.currentPage * this.pageSize,
      maxResultCount: this.pageSize,
      companyId: cid ?? undefined,
      status: this.statusFilter || undefined,
      filter: this.searchTerm.trim() || undefined,
    } as any).subscribe({
      next: r => { this.items.set(r.items ?? []); this.totalCount.set(r.totalCount); this.isLoading.set(false); },
      error: (err: any) => { this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')); this.isLoading.set(false); },
    });
  }

  cancelReservation(sre: StockReservationEntryDto): void {
    this.confirmation.warn('::CancelConfirmation', '::AreYouSure').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      this.service.cancel(sre.id).subscribe({
        next: () => {
          this.toaster.success('::SuccessfullyCancelled');
          this.loadData();
        },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
    });
  }

  onPageChange(event: PageEvent): void { this.currentPage = event.pageIndex; this.loadData(); }
}
