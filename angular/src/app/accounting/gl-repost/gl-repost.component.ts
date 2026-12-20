import { Component, inject, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { GlRepostService } from '../../proxy/accounting/gl-repost.service';
import { LocalizationPipe , LocalizationService } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { CompanyContextService } from '../../shared/services/company-context.service';

interface RepostResultDto {
  successCount: number;
  skippedCount: number;
  failedCount: number;
  totalProcessed: number;
  hasErrors: boolean;
  errors: string[];
}

@Component({
  selector: 'app-gl-repost',
  standalone: true,
  imports: [CommonModule, FormsModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <div class="container-fluid mt-3">
      <div class="d-flex justify-content-between align-items-center mb-3">
        <h4><i class="fas fa-rotate me-2"></i>{{ '::GLRepost' | abpLocalization }}</h4>
      </div>

      <!-- Single Voucher Repost -->
      <div class="card mb-3">
        <div class="card-header">
          <h6 class="mb-0">{{ '::RepostSingleVoucher' | abpLocalization }}</h6>
        </div>
        <div class="card-body">
          <div class="row g-2 align-items-end">
            <div class="col-md-4">
              <label class="form-label d-flex justify-content-between align-items-center">
                <span>{{ '::VoucherType' | abpLocalization }}</span>
                @if (isVoucherTypeAllowed() !== null) {
                  <span class="badge" [class.bg-success]="isVoucherTypeAllowed()" [class.bg-danger]="!isVoucherTypeAllowed()">
                    {{ (isVoucherTypeAllowed() ? '::Allowed' : '::NotAllowed') | abpLocalization }}
                  </span>
                }
              </label>
              <select class="form-select form-select-sm" [(ngModel)]="voucherType" (ngModelChange)="checkRepostAllowed($event)">
                @for (t of allowedTypes(); track t) {
                  <option [value]="t">{{ t }}</option>
                }
              </select>
            </div>
            <div class="col-md-5">
              <label class="form-label">{{ '::VoucherId' | abpLocalization }}</label>
              <input type="text" class="form-control form-control-sm" [(ngModel)]="voucherId"
                     [placeholder]="'::Placeholder:EnterDocumentId' | abpLocalization">
            </div>
            <div class="col-md-3">
              <button class="btn btn-warning btn-sm w-100" (click)="repostSingle()" [disabled]="isProcessing() || isVoucherTypeAllowed() === false || !voucherId.trim()">
                <i class="fas fa-rotate me-1"></i> {{ '::Repost' | abpLocalization }}
              </button>
            </div>
          </div>
          <p class="text-muted small mt-2 mb-0">
            <i class="fas fa-info-circle me-1"></i>
            Reposts GL entries by reversing the existing journal (contra-entry, kept for audit) and regenerating from current accounting rules.
          </p>
        </div>
      </div>

      <!-- Batch Repost -->
      <div class="card mb-3">
        <div class="card-header">
          <h6 class="mb-0">{{ '::RepostBatch' | abpLocalization }}</h6>
        </div>
        <div class="card-body">
          <div class="row g-2 align-items-end mb-3">
            <div class="col-md-4">
              <label class="form-label">{{ '::VoucherType' | abpLocalization }}</label>
              <select class="form-select form-select-sm" [(ngModel)]="batchVoucherType">
                @for (t of allowedTypes(); track t) {
                  <option [value]="t">{{ t }}</option>
                }
              </select>
            </div>
            <div class="col-md-5">
              <label class="form-label">{{ '::VoucherId' | abpLocalization }}</label>
              <input type="text" class="form-control form-control-sm" [(ngModel)]="batchVoucherId"
                     [placeholder]="'::Placeholder:EnterDocumentId' | abpLocalization">
            </div>
            <div class="col-md-3">
              <button class="btn btn-outline-primary btn-sm w-100" (click)="addToBatch()" [disabled]="!batchVoucherId">
                <i class="fas fa-plus me-1"></i> {{ '::Add' | abpLocalization }}
              </button>
            </div>
          </div>

          @if (batchVouchers().length > 0) {
            <table class="table table-sm mb-3">
              <thead><tr><th>{{ '::VoucherType' | abpLocalization }}</th><th>{{ '::VoucherId' | abpLocalization }}</th><th></th></tr></thead>
              <tbody>
                @for (v of batchVouchers(); track $index; let i = $index) {
                  <tr>
                    <td>{{ v.voucherType }}</td>
                    <td>{{ v.voucherId }}</td>
                    <td class="text-end">
                      <button class="btn btn-sm btn-outline-danger" (click)="removeFromBatch(i)">
                        <i class="fas fa-times"></i>
                      </button>
                    </td>
                  </tr>
                }
              </tbody>
            </table>
          }

          <button class="btn btn-warning btn-sm" (click)="repostBatch()" [disabled]="isProcessing() || batchVouchers().length === 0">
            <i class="fas fa-rotate me-1"></i> {{ '::RepostBatch' | abpLocalization }} ({{ batchVouchers().length }})
          </button>
        </div>
      </div>

      <!-- Result Display -->
      @if (lastResult()) {
        <div class="card mb-3" [class.border-success]="!lastResult()!.hasErrors" [class.border-danger]="lastResult()!.hasErrors">
          <div class="card-body">
            <div class="row text-center">
              <div class="col-md-3">
                <div class="text-muted small">{{ '::Processed' | abpLocalization }}</div>
                <div class="fw-bold fs-5">{{ lastResult()!.totalProcessed }}</div>
              </div>
              <div class="col-md-3">
                <div class="text-muted small">{{ '::Succeeded' | abpLocalization }}</div>
                <div class="fw-bold fs-5 text-success">{{ lastResult()!.successCount }}</div>
              </div>
              <div class="col-md-3">
                <div class="text-muted small">{{ '::Skipped' | abpLocalization }}</div>
                <div class="fw-bold fs-5 text-warning">{{ lastResult()!.skippedCount }}</div>
              </div>
              <div class="col-md-3">
                <div class="text-muted small">{{ '::Failed' | abpLocalization }}</div>
                <div class="fw-bold fs-5 text-danger">{{ lastResult()!.failedCount }}</div>
              </div>
            </div>
            @if (lastResult()!.errors.length > 0) {
              <div class="mt-3">
                <h6 class="text-danger">Errors:</h6>
                <ul class="list-unstyled mb-0">
                  @for (err of lastResult()!.errors; track err) {
                    <li class="text-danger small"><i class="fas fa-exclamation-triangle me-1"></i>{{ err }}</li>
                  }
                </ul>
              </div>
            }
          </div>
        </div>
      }

      <!-- Allowed Types Info -->
      <div class="card">
        <div class="card-header">
          <h6 class="mb-0">{{ '::AllowedVoucherTypes' | abpLocalization }}</h6>
        </div>
        <div class="card-body">
          <div class="d-flex flex-wrap gap-2">
            @for (t of allowedTypes(); track t) {
              <span class="badge bg-info">{{ t }}</span>
            }
          </div>
          <p class="text-muted small mt-2 mb-0">
            Per ERPNext: only these document types support GL repost. Other types must be cancelled and re-submitted.
          </p>
        </div>
      </div>
    </div>
  `
})
export class GlRepostComponent {
  private glRepostService = inject(GlRepostService);
  private localization = inject(LocalizationService);
  private toaster = inject(ToasterService);
  private companyContext = inject(CompanyContextService);

  allowedTypes = signal<string[]>([]);
  isVoucherTypeAllowed = signal<boolean | null>(null);
  lastResult = signal<RepostResultDto | null>(null);
  isProcessing = signal(false);
  voucherType = 'SalesInvoice';
  voucherId = '';

  batchVoucherType = 'SalesInvoice';
  batchVoucherId = '';
  batchVouchers = signal<{ voucherType: string; voucherId: string }[]>([]);

  constructor() {
    this.loadAllowedTypes();
    this.checkRepostAllowed(this.voucherType);
  }

  checkRepostAllowed(type: string): void {
    if (!type) {
      this.isVoucherTypeAllowed.set(null);
      return;
    }
    this.glRepostService.isRepostAllowed(type).subscribe({
      next: allowed => this.isVoucherTypeAllowed.set(allowed),
      error: (err: any) => {
        this.isVoucherTypeAllowed.set(null);
        this.toaster.error(this.extractErrorMessage(err, '::OperationFailed'));
      },
    });
  }

  loadAllowedTypes(): void {
    this.glRepostService.getAllowedVoucherTypes()
      .subscribe({
        next: types => this.allowedTypes.set(types),
        error: (err: any) => {
          this.toaster.error(this.extractErrorMessage(err, '::OperationFailed'));
          this.allowedTypes.set([
            'SalesInvoice', 'PurchaseInvoice',
            'JournalEntry', 'PurchaseReceipt', 'DeliveryNote', 'StockEntry'
          ]);
        }
      });
  }

  repostSingle(): void {
    const cid = this.companyContext.currentCompanyId();
    const id = this.voucherId.trim();
    if (!cid || !id) return;

    this.isProcessing.set(true);
    this.glRepostService.repost({
      companyId: cid,
      voucherType: this.voucherType,
      voucherId: id
    } as any).subscribe({
      next: result => {
        this.lastResult.set(result as any);
        this.isProcessing.set(false);
        if (result.successCount > 0) {
          this.toaster.success('::SuccessfullyReposted');
        } else if (result.skippedCount > 0) {
          this.toaster.warn(this.localization.instant('::RepostSkipped'), this.localization.instant('::Skipped'));
        }
      },
      error: (err: any) => {
        this.isProcessing.set(false);
        this.toaster.error(this.extractErrorMessage(err, '::OperationFailed'));
      }
    });
  }

  addToBatch(): void {
    const id = this.batchVoucherId.trim();
    if (!id) return;
    if (this.batchVouchers().some(v => v.voucherType === this.batchVoucherType && v.voucherId === id)) {
      this.toaster.warn('::AlreadyAdded');
      return;
    }
    this.batchVouchers.update(list => [...list, { voucherType: this.batchVoucherType, voucherId: id }]);
    this.batchVoucherId = '';
  }

  removeFromBatch(index: number): void {
    this.batchVouchers.update(list => list.filter((_, i) => i !== index));
  }

  repostBatch(): void {
    const cid = this.companyContext.currentCompanyId();
    if (!cid || this.batchVouchers().length === 0) return;

    this.isProcessing.set(true);
    this.glRepostService.repostBatch({
      companyId: cid,
      vouchers: this.batchVouchers(),
    } as any).subscribe({
      next: result => {
        this.lastResult.set(result as any);
        this.isProcessing.set(false);
        this.batchVouchers.set([]);
        if (result.successCount > 0) {
          this.toaster.success('::SuccessfullyReposted');
        } else if (result.skippedCount > 0) {
          this.toaster.warn(this.localization.instant('::RepostSkipped'), this.localization.instant('::Skipped'));
        }
      },
      error: (err: any) => {
        this.isProcessing.set(false);
        this.toaster.error(this.extractErrorMessage(err, '::OperationFailed'));
      }
    });
  }

  private extractErrorMessage(err: any, fallback: string): string {
    return err?.error?.error?.data?.detail
      || err?.error?.error?.data?.reason
      || err?.error?.error?.message
      || fallback;
  }
}
