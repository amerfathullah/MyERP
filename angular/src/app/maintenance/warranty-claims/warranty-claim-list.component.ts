import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { RouterModule } from '@angular/router';
import { FormsModule } from '@angular/forms';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { PaginationComponent, type PageEvent } from '../../shared/components/pagination/pagination.component';
import { WarrantyClaimService } from '../../proxy/maintenance/warranty-claim.service';
import type { WarrantyClaimDto } from '../../proxy/maintenance/models';
import { Confirmation, ToasterService, ConfirmationService } from '@abp/ng.theme.shared';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-warranty-claim-list',
  standalone: true,
  imports: [PaginationComponent, CommonModule, RouterModule, FormsModule, PageModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::WarrantyClaims' | abpLocalization">
      <div class="d-flex justify-content-between mb-3">
        <div class="d-flex gap-2">
          <input type="text" class="form-control form-control-sm" style="max-width: 260px"
            [placeholder]="'::Placeholder:Search' | abpLocalization"
            [(ngModel)]="searchTerm" (keyup.enter)="onSearch()">
          <select class="form-select form-select-sm" style="max-width: 170px"
            [(ngModel)]="statusFilter" (ngModelChange)="onSearch()">
            <option value="">{{ '::AllStatuses' | abpLocalization }}</option>
            <option value="0">Open</option>
            <option value="1">Work In Progress</option>
            <option value="2">Closed</option>
            <option value="3">Cancelled</option>
          </select>
        </div>
        <a class="btn btn-primary btn-sm" routerLink="/maintenance/warranty-claims/new">
          <i class="fa fa-plus me-1"></i>{{ '::NewWarrantyClaim' | abpLocalization }}
        </a>
      </div>

      @if (showResolutionInput()) {
        <div class="card mb-3 border-success">
          <div class="card-body">
            <h6 class="mb-2">
              {{ '::CloseWarrantyClaim' | abpLocalization }}
              @if (closingClaimNumber) {
                <span class="text-muted ms-1">({{ closingClaimNumber }})</span>
              }
            </h6>
            <textarea class="form-control form-control-sm mb-2" rows="3"
              [(ngModel)]="resolutionText"
              [placeholder]="'::Placeholder:Resolution' | abpLocalization"></textarea>
            <div class="d-flex gap-2">
              <button class="btn btn-success btn-sm" (click)="confirmClose()">
                <i class="fa fa-check me-1"></i>{{ '::Confirm' | abpLocalization }}
              </button>
              <button class="btn btn-outline-secondary btn-sm" (click)="cancelClosePrompt()">
                {{ '::Cancel' | abpLocalization }}
              </button>
            </div>
          </div>
        </div>
      }

      @if (isLoading) {
        <div class="text-center py-5"><i class="fa fa-spinner fa-spin fa-2x"></i></div>
      }
      @if (!isLoading && claims.length === 0) {
        <div class="text-center py-5">
          <i class="fa fa-shield-halved fa-3x text-muted mb-3 d-block"></i>
          <p class="text-muted">{{ '::NoWarrantyClaimsYet' | abpLocalization }}</p>
        </div>
      } @else if (!isLoading) {
        <div class="card"><div class="card-body">
          <table class="table table-hover mb-0">
            <thead><tr>
              <th>{{ '::ClaimNumber' | abpLocalization }}</th>
              <th>{{ '::Customer' | abpLocalization }}</th>
              <th>{{ '::Item' | abpLocalization }}</th>
              <th>{{ '::SerialNo' | abpLocalization }}</th>
              <th>{{ '::ComplaintDate' | abpLocalization }}</th>
              <th>{{ '::WarrantyAmcStatus' | abpLocalization }}</th>
              <th>{{ '::Status' | abpLocalization }}</th>
              <th class="text-end"></th>
            </tr></thead>
            <tbody>
              @for (c of claims; track c.id) {
                <tr>
                  <td><a [routerLink]="['/maintenance/warranty-claims', c.id]"><strong>{{ c.claimNumber }}</strong></a></td>
                  <td>{{ c.customerName || '—' }}</td>
                  <td>{{ c.itemName || '—' }}</td>
                  <td>{{ c.serialNumber || '—' }}</td>
                  <td>{{ c.complaintDate | date:'dd/MM/yyyy' }}</td>
                  <td>
                    <span class="badge" [class]="getWarrantyBadgeClass(c)">
                      {{ getWarrantyStatusLabel(c) }}
                    </span>
                  </td>
                  <td>
                    <span class="badge" [class]="getStatusClass(c.status ?? 0)">{{ getStatusName(c.status ?? 0) }}</span>
                  </td>
                  <td class="text-end text-nowrap">
                    @if (c.status === 0 || c.status === 1) {
                      <a class="btn btn-outline-secondary btn-sm me-1" [routerLink]="['/maintenance/warranty-claims', c.id, 'edit']"
                        [title]="'::Edit' | abpLocalization"><i class="fa fa-edit"></i></a>
                    }
                    @if (c.status === 0) {
                      <button class="btn btn-outline-primary btn-sm me-1" (click)="startWork(c)"
                        [title]="'::StartWork' | abpLocalization"><i class="fa fa-wrench"></i></button>
                    }
                    @if (c.status === 0 || c.status === 1) {
                      <button class="btn btn-outline-success btn-sm me-1" (click)="close(c)"
                        [title]="'::Close' | abpLocalization"><i class="fa fa-check"></i></button>
                      <button class="btn btn-outline-danger btn-sm me-1" (click)="cancel(c)"
                        [title]="'::Cancel' | abpLocalization"><i class="fa fa-times"></i></button>
                    }
                    @if (c.status === 0 && (c.linkedMaintenanceVisitCount ?? 0) === 0) {
                      <button class="btn btn-outline-danger btn-sm" (click)="deleteClaim(c)"
                        [title]="'::Delete' | abpLocalization"><i class="fa fa-trash"></i></button>
                    }
                    @if (c.status === 2) {
                      <button class="btn btn-outline-warning btn-sm" (click)="reopen(c)"
                        [title]="'::Reopen' | abpLocalization"><i class="fa fa-rotate-left"></i></button>
                    }
                  </td>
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
export class WarrantyClaimListComponent implements OnInit {
  private claimService = inject(WarrantyClaimService);
  private confirmation = inject(ConfirmationService);
  private toaster = inject(ToasterService);
  private companyContext = inject(CompanyContextService);

  claims: WarrantyClaimDto[] = [];
  isLoading = false;
  totalCount = 0;
  pageSize = 50;
  currentPage = 0;
  searchTerm = '';
  statusFilter = '';

  showResolutionInput = signal(false);
  resolutionText = '';
  closingClaimId: string | null = null;
  closingClaimNumber: string | null = null;

  private statusNames = ['Open', 'Work In Progress', 'Closed', 'Cancelled'];
  private statusClasses = ['bg-primary', 'bg-info', 'bg-success', 'bg-secondary'];

  ngOnInit() {
    this.loadData();
  }

  loadData() {
    this.isLoading = true;
    const params: any = { skipCount: this.currentPage * this.pageSize, maxResultCount: this.pageSize };
    const cid = this.companyContext.currentCompanyId();
    if (cid) params.companyId = cid;
    if (this.searchTerm) params.filter = this.searchTerm;
    if (this.statusFilter !== '') params.status = Number(this.statusFilter);
    this.claimService.getList(params).subscribe({
      next: (res: any) => { this.claims = res.items ?? []; this.totalCount = res.totalCount ?? 0; this.isLoading = false; },
      error: (err: any) => { this.isLoading = false; this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')); }
    });
  }

  onSearch() { this.currentPage = 0; this.loadData(); }
  onPageChange(e: PageEvent) { this.currentPage = e.pageIndex; this.loadData(); }
  getStatusName(s: number) { return this.statusNames[s] ?? 'Unknown'; }
  getStatusClass(s: number) { return this.statusClasses[s] ?? 'bg-secondary'; }

  getWarrantyStatusLabel(c: WarrantyClaimDto): string {
    if (c.warrantyAmcStatus) return c.warrantyAmcStatus;
    return c.isUnderWarranty ? 'Under Warranty' : '—';
  }

  getWarrantyBadgeClass(c: WarrantyClaimDto): string {
    switch (c.warrantyAmcStatus) {
      case 'Under Warranty': return 'bg-success';
      case 'Under AMC': return 'bg-info';
      case 'Out of Warranty':
      case 'Out of AMC': return 'bg-warning text-dark';
      default: return c.isUnderWarranty ? 'bg-success' : 'bg-secondary';
    }
  }

  startWork(c: WarrantyClaimDto) {
    if (!c.id) return;
    this.claimService.startWork(c.id).subscribe({
      next: () => { this.toaster.success('::SuccessfullyStarted'); this.loadData(); },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'))
    });
  }

  close(c: WarrantyClaimDto) {
    this.closingClaimId = c.id ?? null;
    this.closingClaimNumber = c.claimNumber ?? null;
    this.resolutionText = '';
    this.showResolutionInput.set(true);
  }

  cancelClosePrompt() {
    this.showResolutionInput.set(false);
    this.closingClaimId = null;
    this.closingClaimNumber = null;
    this.resolutionText = '';
  }

  confirmClose(): void {
    if (!this.closingClaimId) return;
    this.claimService.close(this.closingClaimId, this.resolutionText).subscribe({
      next: () => {
        this.toaster.success('::SuccessfullyClosed');
        this.cancelClosePrompt();
        this.loadData();
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'))
    });
  }

  reopen(c: WarrantyClaimDto) {
    if (!c.id) return;
    this.confirmation.warn('::ReopenConfirmationMessage', '::AreYouSure').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      this.claimService.reopen(c.id!).subscribe({
        next: () => { this.toaster.success('::WarrantyClaimReopened'); this.loadData(); },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'))
      });
    });
  }

  cancel(c: WarrantyClaimDto) {
    if (!c.id) return;
    this.confirmation.warn('::CancelConfirmation', '::AreYouSure').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      this.claimService.cancel(c.id!).subscribe({
        next: () => { this.toaster.success('::SuccessfullyCancelled'); this.loadData(); },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'))
      });
    });
  }

  deleteClaim(c: WarrantyClaimDto) {
    if (!c.id) return;
    this.confirmation.warn('::DeleteWarrantyClaimConfirm', '::AreYouSure').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      this.claimService.delete(c.id!).subscribe({
        next: () => { this.toaster.success('::WarrantyClaimDeleted'); this.loadData(); },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'))
      });
    });
  }
}
