import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe, LocalizationService } from '@abp/ng.core';
import { Confirmation, ToasterService, ConfirmationService } from '@abp/ng.theme.shared';
import { WarrantyClaimService } from '../../proxy/maintenance/warranty-claim.service';
import type { WarrantyClaimDto } from '../../proxy/maintenance/models';
import { BreadcrumbComponent } from '../../shared/components/breadcrumb/breadcrumb.component';
import { ActivityLogComponent } from '../../shared/components/activity-log/activity-log.component';
import { DocumentConnectionsComponent } from '../../shared/components/document-connections/document-connections.component';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-warranty-claim-detail',
  standalone: true,
  imports: [CommonModule, RouterModule, PageModule, LocalizationPipe, BreadcrumbComponent, ActivityLogComponent, DocumentConnectionsComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <app-breadcrumb />
    <abp-page [title]="claim()?.claimNumber || ('::WarrantyClaim' | abpLocalization)">
      @if (isLoading()) {
        <div class="text-center py-5"><i class="fa fa-spinner fa-spin fa-2x"></i></div>
      } @else if (claim(); as c) {
        @if (c.serialNoOwnershipWarning) {
          <div class="alert alert-warning d-flex align-items-start gap-2 mb-3" role="alert">
            <i class="fa fa-exclamation-triangle mt-1"></i>
            <div>
              <strong>{{ '::SerialNoOwnershipWarning' | abpLocalization }}:</strong>
              {{ c.serialNoOwnershipWarning }}
            </div>
          </div>
        }

        <!-- KPI Cards -->
        <div class="row mb-3">
          <div class="col-md-3">
            <div class="card text-center"><div class="card-body py-2">
              <small class="text-muted d-block">{{ '::Status' | abpLocalization }}</small>
              <span class="badge mt-1" [class]="getStatusClass(c.status ?? 0)">{{ getStatusName(c.status ?? 0) }}</span>
            </div></div>
          </div>
          <div class="col-md-3">
            <div class="card text-center"><div class="card-body py-2">
              <small class="text-muted d-block">{{ '::ComplaintDate' | abpLocalization }}</small>
              <strong>{{ c.complaintDate | date:'dd/MM/yyyy' }}</strong>
            </div></div>
          </div>
          <div class="col-md-3">
            <div class="card text-center"><div class="card-body py-2">
              <small class="text-muted d-block">{{ '::WarrantyAmcStatus' | abpLocalization }}</small>
              <span class="badge mt-1" [class]="getWarrantyBadgeClass(c)">
                {{ getWarrantyStatusLabel(c) }}
              </span>
            </div></div>
          </div>
          <div class="col-md-3">
            <div class="card text-center"><div class="card-body py-2">
              <small class="text-muted d-block">{{ '::ResolutionDate' | abpLocalization }}</small>
              <strong>{{ c.resolutionDate ? (c.resolutionDate | date:'dd/MM/yyyy') : '—' }}</strong>
            </div></div>
          </div>
        </div>

        <!-- Details Card -->
        <div class="card mb-3"><div class="card-body">
          <div class="row">
            <div class="col-md-6">
              <table class="table table-borderless table-sm mb-0">
                <tr><td class="text-muted" style="width:40%">{{ '::Customer' | abpLocalization }}</td><td><strong>{{ c.customerName || '—' }}</strong></td></tr>
                <tr><td class="text-muted">{{ '::Item' | abpLocalization }}</td><td>{{ c.itemName || '—' }}</td></tr>
                <tr><td class="text-muted">{{ '::SerialNo' | abpLocalization }}</td><td>
                  @if (c.serialNoId) {
                    <a [routerLink]="['/inventory/serial-numbers', c.serialNoId]">{{ c.serialNumber || c.serialNoId }}</a>
                  } @else { — }
                </td></tr>
                <tr><td class="text-muted">{{ '::SalesInvoice' | abpLocalization }}</td><td>
                  @if (c.salesInvoiceId) {
                    <a [routerLink]="['/sales/invoices', c.salesInvoiceId]">{{ c.salesInvoiceNumber || c.salesInvoiceId }}</a>
                  } @else { — }
                </td></tr>
              </table>
            </div>
            <div class="col-md-6">
              <table class="table table-borderless table-sm mb-0">
                <tr><td class="text-muted" style="width:45%">{{ '::WarrantyExpiryDate' | abpLocalization }}</td><td>{{ c.warrantyExpiryDate ? (c.warrantyExpiryDate | date:'dd/MM/yyyy') : '—' }}</td></tr>
                <tr><td class="text-muted">{{ '::AmcExpiryDate' | abpLocalization }}</td><td>{{ c.amcExpiryDate ? (c.amcExpiryDate | date:'dd/MM/yyyy') : '—' }}</td></tr>
                <tr><td class="text-muted">{{ '::LinkedMaintenanceVisits' | abpLocalization }}</td><td>
                  <span class="badge bg-secondary">{{ c.linkedMaintenanceVisitCount ?? 0 }}</span>
                </td></tr>
              </table>
            </div>
          </div>
        </div></div>

        <!-- Complaint -->
        <div class="card mb-3"><div class="card-body">
          <h6>{{ '::Complaint' | abpLocalization }}</h6>
          <p class="mb-0">{{ c.complaint || '—' }}</p>
        </div></div>

        <!-- Resolution (if resolved) -->
        @if (c.resolution) {
          <div class="card mb-3"><div class="card-body">
            <h6>{{ '::Resolution' | abpLocalization }}</h6>
            <p class="mb-0">{{ c.resolution }}</p>
          </div></div>
        }

        <!-- Workflow Actions -->
        <div class="d-flex flex-wrap gap-2 mb-3">
          @if (c.status === 0 || c.status === 1) {
            <a class="btn btn-outline-secondary btn-sm" [routerLink]="['/maintenance/warranty-claims', c.id, 'edit']">
              <i class="fa fa-edit me-1"></i>{{ '::Edit' | abpLocalization }}
            </a>
          }
          @if (c.status === 0) {
            <button class="btn btn-primary btn-sm" (click)="startWork()">
              <i class="fa fa-wrench me-1"></i>{{ '::StartWork' | abpLocalization }}
            </button>
          }
          @if (c.status === 0 || c.status === 1) {
            <button class="btn btn-success btn-sm" (click)="closePrompt()">
              <i class="fa fa-check me-1"></i>{{ '::Close' | abpLocalization }}
            </button>
            <button class="btn btn-outline-primary btn-sm" [disabled]="creatingVisit()" (click)="createMaintenanceVisit()">
              @if (creatingVisit()) { <span class="spinner-border spinner-border-sm me-1"></span> }
              <i class="fa fa-truck-medical me-1"></i>{{ '::CreateMaintenanceVisit' | abpLocalization }}
            </button>
            <button class="btn btn-outline-danger btn-sm" (click)="cancelClaim()">
              <i class="fa fa-times me-1"></i>{{ '::Cancel' | abpLocalization }}
            </button>
          }
          @if (c.status === 0 && (c.linkedMaintenanceVisitCount ?? 0) === 0) {
            <button class="btn btn-danger btn-sm" (click)="deleteClaim()">
              <i class="fa fa-trash me-1"></i>{{ '::Delete' | abpLocalization }}
            </button>
          }
          @if (c.status === 2) {
            <button class="btn btn-warning btn-sm" (click)="reopenClaim()">
              <i class="fa fa-rotate-left me-1"></i>{{ '::Reopen' | abpLocalization }}
            </button>
          }
        </div>

        <!-- Resolution Prompt -->
        @if (showResolutionPrompt()) {
          <div class="card mb-3 border-success"><div class="card-body">
            <h6>{{ '::CloseWarrantyClaim' | abpLocalization }}</h6>
            <textarea class="form-control mb-2" rows="3" #resolutionInput
              [placeholder]="'::Placeholder:Resolution' | abpLocalization"></textarea>
            <button class="btn btn-success btn-sm me-2" (click)="closeClaim(resolutionInput.value)">
              {{ '::Confirm' | abpLocalization }}
            </button>
            <button class="btn btn-outline-secondary btn-sm" (click)="showResolutionPrompt.set(false)">
              {{ '::Cancel' | abpLocalization }}
            </button>
          </div></div>
        }

        <div class="mb-3">
          <app-document-connections documentType="WarrantyClaim" [documentId]="claimId" />
        </div>

        <!-- Activity Log -->
        <app-activity-log documentType="WarrantyClaim" [documentId]="claimId" />
      }
    </abp-page>
  `
})
export class WarrantyClaimDetailComponent implements OnInit {
  private route = inject(ActivatedRoute);
  private confirmation = inject(ConfirmationService);
  private router = inject(Router);
  private claimService = inject(WarrantyClaimService);
  private toaster = inject(ToasterService);
  private localization = inject(LocalizationService);

  claim = signal<WarrantyClaimDto | null>(null);
  isLoading = signal(true);
  showResolutionPrompt = signal(false);
  creatingVisit = signal(false);
  claimId = '';

  private statusNames = ['Open', 'Work In Progress', 'Closed', 'Cancelled'];
  private statusClasses = ['bg-primary', 'bg-info', 'bg-success', 'bg-secondary'];

  ngOnInit() {
    this.claimId = this.route.snapshot.paramMap.get('id') ?? '';
    this.loadClaim();
  }

  loadClaim() {
    this.isLoading.set(true);
    this.claimService.get(this.claimId).subscribe({
      next: (c: WarrantyClaimDto) => { this.claim.set(c); this.isLoading.set(false); },
      error: (err: any) => {
        this.isLoading.set(false);
        this.toaster.error(extractAbpErrorMessage(err, this.l('::FailedToLoad')));
      }
    });
  }

  getStatusName(s: number) { return this.statusNames[s] ?? 'Unknown'; }
  getStatusClass(s: number) { return this.statusClasses[s] ?? 'bg-secondary'; }

  getWarrantyStatusLabel(c: WarrantyClaimDto): string {
    if (c.warrantyAmcStatus) return c.warrantyAmcStatus;
    if (c.isUnderWarranty) return this.l('::UnderWarranty');
    return this.l('::NotSpecified');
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

  startWork() {
    this.claimService.startWork(this.claimId).subscribe({
      next: () => { this.toaster.success(this.l('::WorkStarted')); this.loadClaim(); },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, this.l('::OperationFailed')))
    });
  }

  closePrompt() { this.showResolutionPrompt.set(true); }

  closeClaim(resolution: string) {
    this.claimService.close(this.claimId, resolution).subscribe({
      next: () => { this.toaster.success(this.l('::ClaimClosed')); this.showResolutionPrompt.set(false); this.loadClaim(); },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, this.l('::OperationFailed')))
    });
  }

  reopenClaim() {
    this.confirmation.warn('::ReopenConfirmationMessage', '::AreYouSure').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      this.claimService.reopen(this.claimId).subscribe({
        next: () => { this.toaster.success(this.l('::WarrantyClaimReopened')); this.loadClaim(); },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, this.l('::OperationFailed')))
      });
    });
  }

  cancelClaim() {
    this.confirmation.warn('::CancelConfirmationMessage', '::AreYouSure').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      this.claimService.cancel(this.claimId).subscribe({
        next: () => { this.toaster.success(this.l('::SuccessfullyCancelled')); this.loadClaim(); },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, this.l('::OperationFailed')))
      });
    });
  }

  deleteClaim() {
    this.confirmation.warn('::DeleteWarrantyClaimConfirm', '::AreYouSure').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      this.claimService.delete(this.claimId).subscribe({
        next: () => {
          this.toaster.success(this.l('::WarrantyClaimDeleted'));
          this.router.navigate(['/maintenance/warranty-claims']);
        },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, this.l('::OperationFailed')))
      });
    });
  }

  createMaintenanceVisit() {
    this.creatingVisit.set(true);
    this.claimService.createMaintenanceVisit(this.claimId).subscribe({
      next: (visitId: string) => {
        this.creatingVisit.set(false);
        this.toaster.success(this.l('::SuccessfullyCreated'));
        this.router.navigate(['/maintenance/visits', visitId.replace(/^"|"$/g, '')]);
      },
      error: (err: any) => {
        this.creatingVisit.set(false);
        this.toaster.error(extractAbpErrorMessage(err, this.l('::OperationFailed')));
      }
    });
  }

  private l(key: string): string { return this.localization.instant(key); }
}
