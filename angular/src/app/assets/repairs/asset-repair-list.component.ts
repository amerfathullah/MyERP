import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { AssetRepairService } from '../../proxy/assets/asset-repair.service';
import { AssetService } from '../../proxy/assets/asset.service';
import { PaginationComponent, type PageEvent } from '../../shared/components/pagination/pagination.component';
import { CompanyContextService } from '../../shared/services/company-context.service';
import type { AssetRepairDto } from '../../proxy/assets/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-asset-repair-list',
  standalone: true,
  imports: [CommonModule, FormsModule, RouterLink, PageModule, LocalizationPipe, PaginationComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::AssetRepairs' | abpLocalization">
      <div class="card">
        <div class="card-header d-flex justify-content-between align-items-center flex-wrap gap-2">
          <h5 class="mb-0">{{ '::AssetRepairs' | abpLocalization }}</h5>
          <div class="d-flex gap-2 align-items-center flex-wrap">
            <select class="form-select form-select-sm" style="width: auto"
              [ngModel]="statusFilter()" (ngModelChange)="statusFilter.set($event); currentPage = 0; loadData()">
              <option value="">{{ '::All' | abpLocalization }}</option>
              <option value="Pending">{{ '::Pending' | abpLocalization }}</option>
              <option value="Completed">{{ '::Completed' | abpLocalization }}</option>
              <option value="Cancelled">{{ '::Cancelled' | abpLocalization }}</option>
            </select>
            <div class="input-group input-group-sm" style="width: 220px">
              <input type="search" class="form-control" [ngModel]="searchTerm()" (ngModelChange)="searchTerm.set($event)"
                (keyup.enter)="currentPage = 0; loadData()" [placeholder]="'::Search' | abpLocalization" />
              <button type="button" class="btn btn-outline-secondary" (click)="currentPage = 0; loadData()">
                <i class="fa fa-search"></i>
              </button>
            </div>
            <a class="btn btn-primary btn-sm" routerLink="/assets/repairs/new">
              <i class="fa fa-plus me-1"></i>{{ '::NewRepair' | abpLocalization }}
            </a>
          </div>
        </div>
        <div class="card-body">
          @if (isLoading()) {
            <div class="text-center py-4"><i class="fa fa-spinner fa-spin fa-2x"></i></div>
          } @else if (items().length === 0) {
            <div class="text-center py-5">
              <i class="fa fa-wrench fa-3x text-muted mb-3 d-block"></i>
              <p class="text-muted">{{ '::NoAssetRepairsYet' | abpLocalization }}</p>
              <a class="btn btn-primary" routerLink="/assets/repairs/new">
                <i class="fa fa-plus me-1"></i>{{ '::NewRepair' | abpLocalization }}
              </a>
            </div>
          } @else {
            <table class="table table-hover mb-0">
              <thead><tr>
                <th>{{ '::Asset' | abpLocalization }}</th>
                <th>{{ '::Description' | abpLocalization }}</th>
                <th>{{ '::FailureDate' | abpLocalization }}</th>
                <th class="text-end">{{ '::RepairCost' | abpLocalization }}</th>
                <th>{{ '::Capitalize' | abpLocalization }}</th>
                <th>{{ '::Status' | abpLocalization }}</th>
                <th></th>
              </tr></thead>
              <tbody>
                @for (r of items(); track r.id) {
                  <tr>
                    <td>
                      @if (r.assetId) {
                        <a [routerLink]="['/assets', r.assetId]" class="text-decoration-none">{{ assetNames()[r.assetId] || '—' }}</a>
                      } @else { — }
                    </td>
                    <td class="text-truncate" style="max-width:200px">
                      <a [routerLink]="['/assets/repairs', r.id]" class="text-decoration-none">{{ r.repairDescription || '—' }}</a>
                    </td>
                    <td>{{ r.failureDate ? (r.failureDate | date:'dd/MM/yyyy') : '—' }}</td>
                    <td class="text-end fw-semibold">{{ r.repairCost | number:'1.2-2' }}</td>
                    <td>
                      @if (r.capitalizeRepairCost) {
                        <span class="badge bg-info">Yes (+{{ r.increaseInAssetLife }}mo)</span>
                      } @else {
                        <span class="badge bg-secondary">No</span>
                      }
                    </td>
                    <td>
                      <span class="badge"
                        [class.bg-warning]="r.status === 0"
                        [class.bg-success]="r.status === 1"
                        [class.bg-danger]="r.status === 2">
                        {{ r.status === 0 ? 'Pending' : r.status === 1 ? 'Completed' : 'Cancelled' }}
                      </span>
                    </td>
                    <td>
                      <div class="btn-group btn-group-sm">
                        <a class="btn btn-outline-secondary" [routerLink]="['/assets/repairs', r.id]" [title]="'::View' | abpLocalization">
                          <i class="fa fa-eye"></i>
                        </a>
                        @if (r.status === 0) {
                          <button class="btn btn-outline-success" (click)="completeRepair(r)">
                            <i class="fa fa-check"></i>
                          </button>
                          <button class="btn btn-outline-danger" (click)="cancelRepair(r)">
                            <i class="fa fa-times"></i>
                          </button>
                        }
                      </div>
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
export class AssetRepairListComponent implements OnInit {
  private service = inject(AssetRepairService);
  private companyContext = inject(CompanyContextService);
  private assetService = inject(AssetService);
  private confirmation = inject(ConfirmationService);
  private toaster = inject(ToasterService);

  assetNames = signal<Record<string, string>>({});

  items = signal<AssetRepairDto[]>([]);
  totalCount = signal(0);
  isLoading = signal(false);
  statusFilter = signal('');
  searchTerm = signal('');
  currentPage = 0;
  pageSize = 20;

  ngOnInit(): void {
    this.loadData();
    const cid = this.companyContext.currentCompanyId() || undefined;
    this.assetService.getList({ companyId: cid, skipCount: 0, maxResultCount: 200 } as any).subscribe(r => {
      const map: Record<string, string> = {};
      (r.items ?? []).forEach((a: any) => { map[a.id] = a.assetName || a.assetCode || a.id; });
      this.assetNames.set(map);
    });
  }

  loadData(): void {
    this.isLoading.set(true);
    const cid = this.companyContext.currentCompanyId();

    this.service.getList({
      skipCount: this.currentPage * this.pageSize,
      maxResultCount: this.pageSize,
      companyId: cid ?? undefined,
      status: this.statusFilter() || undefined,
      filter: this.searchTerm().trim() || undefined,
    }).subscribe({
      next: r => { this.items.set(r.items ?? []); this.totalCount.set(r.totalCount); this.isLoading.set(false); },
      error: (err: any) => {
        this.isLoading.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      },
    });
  }

  completeRepair(repair: AssetRepairDto): void {
    this.confirmation.warn('::CompleteConfirmation', '::AreYouSure').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      this.service.complete(repair.id).subscribe({
        next: () => this.loadData(),
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
    });
  }

  cancelRepair(repair: AssetRepairDto): void {
    this.confirmation.warn('::CancelConfirmation', '::AreYouSure').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      this.service.cancel(repair.id).subscribe({
        next: () => this.loadData(),
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
    });
  }

  onPageChange(event: PageEvent): void { this.currentPage = event.pageIndex; this.loadData(); }
}
