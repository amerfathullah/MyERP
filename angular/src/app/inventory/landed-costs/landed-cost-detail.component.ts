import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe, PermissionService } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { StatusBadgeComponent } from '../../shared/components/status-badge/status-badge.component';
import { LandedCostVoucherService } from '../../proxy/inventory/landed-cost-voucher.service';
import type { LandedCostItemDto, LandedCostVoucherDto } from '../../proxy/dtos/models';
import { BreadcrumbComponent } from '../../shared/components/breadcrumb/breadcrumb.component';
import { ActivityLogComponent } from '../../shared/components/activity-log/activity-log.component';
import { DocumentConnectionsComponent } from '../../shared/components/document-connections/document-connections.component';
import { VoucherLedgerComponent } from '../../shared/components/voucher-ledger/voucher-ledger.component';
import { extractAbpErrorOrNull } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-lcv-detail', standalone: true,
  imports: [BreadcrumbComponent, CommonModule, RouterModule, PageModule, LocalizationPipe, StatusBadgeComponent, ActivityLogComponent, DocumentConnectionsComponent, VoucherLedgerComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::LandedCostVouchers' | abpLocalization">
      <app-breadcrumb />
      @if (d) {
        <div class="card mb-3"><div class="card-body">
          <div class="row align-items-center">
            <div class="col-md-3"><strong>{{ '::VoucherNumber' | abpLocalization }}:</strong> {{ d.voucherNumber ?? '—' }}</div>
            <div class="col-md-2"><strong>{{ '::Date' | abpLocalization }}:</strong> {{ d.postingDate | date:'dd/MM/yyyy' }}</div>
            <div class="col-md-2"><strong>{{ '::TotalCharges' | abpLocalization }}:</strong> {{ d.totalCharges | number:'1.2-2' }}</div>
            <div class="col-md-2"><app-status-badge [status]="['Draft','Submitted','','','Cancelled'][d.status ?? 0]"></app-status-badge></div>
            <div class="col-md-3 text-end">
              @if ((d.status ?? 0) === 0) {
                @if (canEdit) {
                  <a class="btn btn-sm btn-outline-primary me-1" [routerLink]="['/inventory/landed-costs', d.id, 'edit']"><i class="fa fa-pen me-1"></i>{{ '::Edit' | abpLocalization }}</a>
                }
                @if (canDelete) {
                  <button class="btn btn-sm btn-outline-danger me-1" (click)="remove()" [disabled]="loading()"><i class="fa fa-trash me-1"></i>{{ '::Delete' | abpLocalization }}</button>
                }
                <button class="btn btn-sm btn-primary" (click)="submit()" [disabled]="loading()"><i class="fa fa-paper-plane me-1"></i>{{ '::Submit' | abpLocalization }}</button>
              }
              @if ((d.status ?? 0) === 1) {
                <button class="btn btn-sm btn-outline-danger" (click)="cancel()" [disabled]="loading()"><i class="fa fa-ban me-1"></i>{{ '::Cancel' | abpLocalization }}</button>
              }
            </div>
          </div>
          <div class="row mt-2">
            <div class="col-md-3"><strong>{{ '::DistributionMethod' | abpLocalization }}:</strong> {{ methodKey(d.distributionMethod) | abpLocalization }}</div>
            @if (d.notes) { <div class="col-md-9"><strong>{{ '::Notes' | abpLocalization }}:</strong> {{ d.notes }}</div> }
          </div>
        </div></div>
        <div class="card mb-3"><div class="card-body">
          <h6>{{ '::ReceiptItems' | abpLocalization }}</h6>
          <div class="table-responsive"><table class="table table-sm mb-0">
            <thead><tr><th>{{ '::ReceiptNumber' | abpLocalization }}</th><th>{{ '::Item' | abpLocalization }}</th><th>{{ '::Warehouse' | abpLocalization }}</th><th class="text-end">{{ '::Quantity' | abpLocalization }}</th><th class="text-end">{{ '::Amount' | abpLocalization }}</th><th class="text-end">{{ '::ApplicableCharges' | abpLocalization }}</th></tr></thead>
            <tbody>@for (i of d.items ?? []; track i.id) {
              <tr>
                <td>
                  @if (receiptRoute(i); as link) { <a [routerLink]="link">{{ i.receiptNumber ?? '—' }}</a> } @else { {{ i.receiptNumber ?? '—' }} }
                  <div class="small text-muted">{{ '::' + i.receiptType | abpLocalization }}</div>
                </td>
                <td>{{ i.itemCode ? i.itemCode + ' — ' + i.itemName : (i.description ?? '—') }}</td>
                <td>{{ i.warehouseName ?? '—' }}</td>
                <td class="text-end">{{ i.quantity | number:'1.0-4' }}</td>
                <td class="text-end">{{ i.amount | number:'1.2-2' }}</td>
                <td class="text-end">{{ i.applicableCharges | number:'1.2-2' }}</td>
              </tr>
            }</tbody>
          </table></div>
        </div></div>
        <div class="card mb-3"><div class="card-body">
          <h6>{{ '::Charges' | abpLocalization }}</h6>
          <div class="table-responsive"><table class="table table-sm mb-0">
            <thead><tr><th>{{ '::Description' | abpLocalization }}</th><th>{{ '::Account' | abpLocalization }}</th><th class="text-end">{{ '::Amount' | abpLocalization }}</th><th class="text-end">{{ '::ExchangeRate' | abpLocalization }}</th><th class="text-end">{{ '::BaseAmount' | abpLocalization }}</th></tr></thead>
            <tbody>@for (c of d.charges ?? []; track c.id) {
              <tr>
                <td>{{ c.description || '—' }}</td>
                <td>{{ c.expenseAccountName ?? '—' }}</td>
                <td class="text-end">{{ c.amount | number:'1.2-2' }} {{ c.currencyCode }}</td>
                <td class="text-end">@if (c.currencyCode) { {{ c.exchangeRate | number:'1.0-8' }} } @else { — }</td>
                <td class="text-end">{{ c.baseAmount | number:'1.2-2' }}</td>
              </tr>
            }</tbody>
          </table></div>
        </div></div>
        @if ((d.status ?? 0) !== 0) {
          <app-voucher-ledger voucherType="LandedCostVoucher" [voucherId]="d.id!" />
        }
        <app-document-connections documentType="LandedCostVoucher" [documentId]="d.id!" />
        <app-activity-log documentType="LandedCostVoucher" [documentId]="d.id!" />
      }
    </abp-page>
  `,
})
export class LandedCostDetailComponent implements OnInit {
  private route = inject(ActivatedRoute);
  private service = inject(LandedCostVoucherService);
  private confirmation = inject(ConfirmationService);
  private toaster = inject(ToasterService);
  private router = inject(Router);
  private permissions = inject(PermissionService);
  readonly canEdit = this.permissions.getGrantedPolicy('MyERP.LandedCostVouchers.Edit');
  readonly canDelete = this.permissions.getGrantedPolicy('MyERP.LandedCostVouchers.Delete');
  d: LandedCostVoucherDto | null = null;
  loading = signal(false);

  ngOnInit() {
    const id = this.route.snapshot.paramMap.get('id')!;
    this.service.get(id).subscribe({
      next: (r) => this.d = r,
      error: (err) => this.handleError(err),
    });
  }

  methodKey(method: number | undefined): string {
    return ['::ByQuantity', '::ByAmount', '::Manual'][method ?? 1] ?? '::ByAmount';
  }

  receiptRoute(item: LandedCostItemDto): string[] | null {
    const base = {
      PurchaseReceipt: '/purchasing/receipts',
      PurchaseInvoice: '/purchasing/invoices',
      StockEntry: '/inventory/stock-entries',
    }[item.receiptType ?? ''];
    return base && item.receiptId ? [base, item.receiptId] : null;
  }

  remove() {
    this.confirmation.warn('::DeleteConfirmation', '::AreYouSure').subscribe((status) => {
      if (status !== Confirmation.Status.confirm) return;
      this.loading.set(true);
      this.service.delete(this.d!.id!).subscribe({
        next: () => { this.toaster.success('::SuccessfullyDeleted'); this.router.navigate(['/inventory/landed-costs']); },
        error: (err) => { this.loading.set(false); this.handleError(err); },
      });
    });
  }

  submit() {
    this.loading.set(true);
    this.service.submit(this.d!.id!).subscribe({
      next: () => { this.toaster.success('::SuccessfullySubmitted'); this.reload(); },
      error: (err) => { this.loading.set(false); this.handleError(err); },
    });
  }

  cancel() {
    this.confirmation.warn('::CancelConfirmation', '::AreYouSure').subscribe((status) => {
      if (status !== Confirmation.Status.confirm) return;
      this.loading.set(true);
      this.service.cancel(this.d!.id!).subscribe({
        next: () => { this.toaster.success('::SuccessfullyCancelled'); this.reload(); },
        error: (err) => { this.loading.set(false); this.handleError(err); },
      });
    });
  }

  private reload() {
    this.loading.set(false);
    this.service.get(this.d!.id!).subscribe({
      next: (r) => this.d = r,
      error: (err) => this.handleError(err),
    });
  }

  private handleError(err: any) {
    const reason = extractAbpErrorOrNull(err);
    this.toaster.error(reason || '::OperationFailed');
  }
}
