import { Component, inject, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { LoadingOverlayComponent } from '../../shared/components/loading-overlay/loading-overlay.component';
import { PaginationComponent, type PageEvent } from '../../shared/components/pagination/pagination.component';
import { StatusBadgeComponent } from '../../shared/components/status-badge/status-badge.component';
import { ShareTransferService } from '../../proxy/accounting/share-transfer.service';
import { ShareTypeService } from '../../proxy/accounting/share-type.service';
import { shareTransferTypeOptions } from '../../proxy/accounting/share-transfer-type.enum';
import type { ShareTransferDto } from '../../proxy/accounting/models';
import { ShareholderService } from '../../proxy/accounting/shareholder.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-share-transfer-list',
  standalone: true,
  imports: [CommonModule, FormsModule, RouterModule, PageModule, LocalizationPipe, LoadingOverlayComponent, PaginationComponent, StatusBadgeComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::ShareTransfers' | abpLocalization">
      <div class="d-flex justify-content-between align-items-center flex-wrap gap-2 mb-3">
        <div class="d-flex gap-2 flex-wrap">
          <input class="form-control form-control-sm" style="width:220px"
                 [placeholder]="'::Search' | abpLocalization"
                 [(ngModel)]="searchTerm" (keyup.enter)="onFilterChange()" />
          <select class="form-select form-select-sm" style="width:160px"
                  [(ngModel)]="statusFilter" (change)="onFilterChange()">
            <option value="">{{ '::AllStatuses' | abpLocalization }}</option>
            <option value="Draft">Draft</option>
            <option value="Submitted">Submitted</option>
            <option value="Cancelled">Cancelled</option>
          </select>
        </div>
        <button class="btn btn-primary btn-sm" routerLink="/accounting/share-transfers/new">
          <i class="fa fa-plus me-1"></i>{{ '::NewShareTransfer' | abpLocalization }}
        </button>
      </div>

      @if (isLoading) {
        <app-loading-overlay />
      }

      @if (!isLoading && transfers.length === 0) {
        <div class="text-center py-5">
          <i class="fa fa-right-left fa-3x text-muted mb-3 d-block"></i>
          <p class="text-muted">{{ '::NoShareTransfersYet' | abpLocalization }}</p>
          <button class="btn btn-primary" routerLink="/accounting/share-transfers/new">
            <i class="fa fa-plus me-1"></i>{{ '::NewShareTransfer' | abpLocalization }}
          </button>
        </div>
      } @else if (!isLoading) {
        <div class="card">
          <div class="card-body">
            <table class="table table-hover align-middle mb-0">
              <thead>
                <tr>
                  <th>{{ '::Date' | abpLocalization }}</th>
                  <th>{{ '::TransferType' | abpLocalization }}</th>
                  <th>{{ '::ShareType' | abpLocalization }}</th>
                  <th>{{ '::FromShareholder' | abpLocalization }}</th>
                  <th>{{ '::ToShareholder' | abpLocalization }}</th>
                  <th>{{ '::ShareRange' | abpLocalization }}</th>
                  <th class="text-end">{{ '::Qty' | abpLocalization }}</th>
                  <th class="text-end">{{ '::Amount' | abpLocalization }}</th>
                  <th>{{ '::Status' | abpLocalization }}</th>
                  <th class="text-end">{{ '::Actions' | abpLocalization }}</th>
                </tr>
              </thead>
              <tbody>
                @for (t of transfers; track t.id) {
                  <tr>
                    <td>
                      <a [routerLink]="['/accounting/share-transfers', t.id]" class="fw-semibold text-primary text-decoration-none">
                        {{ t.date | date:'dd/MM/yyyy' }}
                      </a>
                    </td>
                    <td>{{ typeLabel(t.transferType) }}</td>
                    <td>{{ shareTypeName(t.shareTypeId) }}</td>
                    <td>{{ shareholderName(t.fromShareholderId) }}</td>
                    <td>{{ shareholderName(t.toShareholderId) }}</td>
                    <td class="font-monospace small">{{ t.fromNo }}–{{ t.toNo }}</td>
                    <td class="text-end font-monospace">{{ t.noOfShares }}</td>
                    <td class="text-end font-monospace fw-bold">{{ t.amount | number:'1.2-2' }}</td>
                    <td><app-status-badge [status]="statusLabel(t.status)"></app-status-badge></td>
                    <td class="text-end">
                      <div class="btn-group btn-group-sm">
                        <a class="btn btn-outline-primary" [routerLink]="['/accounting/share-transfers', t.id]">
                          <i class="fa fa-eye"></i>
                        </a>
                        @if ((t.status ?? 0) === 0) {
                          <button class="btn btn-outline-danger" (click)="remove(t)"><i class="fa fa-trash"></i></button>
                        }
                      </div>
                    </td>
                  </tr>
                }
              </tbody>
            </table>
          </div>
        </div>
      }

      <app-pagination
        [totalCount]="totalCount"
        [pageSize]="pageSize"
        [currentPage]="currentPage"
        (pageChange)="onPageChange($event)" />
    </abp-page>
  `,
})
export class ShareTransferListComponent implements OnInit {
  private service = inject(ShareTransferService);
  private shareholderService = inject(ShareholderService);
  private shareTypeService = inject(ShareTypeService, { optional: true });
  private confirmation = inject(ConfirmationService);
  private toaster = inject(ToasterService);
  private companyContext = inject(CompanyContextService);

  transfers: ShareTransferDto[] = [];
  totalCount = 0;
  isLoading = false;
  currentPage = 0;
  pageSize = 20;
  searchTerm = '';
  statusFilter = '';

  private typeLabels = shareTransferTypeOptions.reduce((acc, o) => ({ ...acc, [o.value as number]: o.key }), {} as Record<number, string>);
  private shareholders = new Map<string, string>();
  private shareTypes = new Map<string, string>();

  ngOnInit(): void {
    const companyId = this.companyContext.currentCompanyId() || undefined;
    this.shareholderService.getList({ companyId, maxResultCount: 500 } as any).subscribe(r =>
      (r.items ?? []).forEach(s => this.shareholders.set(s.id!, s.title!)));
    this.shareTypeService?.getList().subscribe(r =>
      (r.items ?? []).forEach(t => this.shareTypes.set(t.id!, t.title!)));
    this.load();
  }

  onFilterChange(): void {
    this.currentPage = 0;
    this.load();
  }

  load(): void {
    this.isLoading = true;
    const companyId = this.companyContext.currentCompanyId() || undefined;
    const params: any = {
      companyId,
      skipCount: this.currentPage * this.pageSize,
      maxResultCount: this.pageSize,
    };
    if (this.searchTerm) params.filter = this.searchTerm;
    if (this.statusFilter) params.status = this.statusFilter;

    this.service.getList(params).subscribe({
      next: (result) => {
        this.transfers = result.items ?? [];
        this.totalCount = result.totalCount ?? 0;
        this.isLoading = false;
      },
      error: (err: any) => { this.isLoading = false; this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')); },
    });
  }

  typeLabel(t: number | undefined): string { return this.typeLabels[t ?? 0] ?? '—'; }
  shareholderName(id: string | null | undefined): string { return (id && this.shareholders.get(id)) ?? '—'; }
  shareTypeName(id: string | null | undefined): string { return (id && this.shareTypes.get(id)) ?? '—'; }
  statusLabel(status: number | undefined): string {
    return ['Draft', 'Submitted', '', '', 'Cancelled'][status ?? 0] ?? 'Draft';
  }

  remove(t: ShareTransferDto): void {
    this.confirmation.warn('::AreYouSure', '::AreYouSure').subscribe((status) => {
      if (status !== Confirmation.Status.confirm) return;
      this.service.delete(t.id!).subscribe({
        next: () => {
          this.toaster.success('::SuccessfullyDeleted');
          this.load();
        },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
    });
  }

  onPageChange(event: PageEvent): void { this.currentPage = event.pageIndex; this.pageSize = event.pageSize; this.load(); }
}
