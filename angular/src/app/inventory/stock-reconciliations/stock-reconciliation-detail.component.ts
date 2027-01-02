import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { StockReconciliationService } from '../../proxy/inventory/stock-reconciliation.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { WarehouseService } from '../../proxy/inventory/warehouse.service';
import { AccountService } from '../../proxy/accounting/account.service';
import { CostCenterService } from '../../proxy/accounting/cost-center.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import type { StockReconciliationDto } from '../../proxy/dtos/models';
import { StatusBadgeComponent } from '../../shared/components/status-badge/status-badge.component';
import { BreadcrumbComponent } from '../../shared/components/breadcrumb/breadcrumb.component';
import { ActivityLogComponent } from '../../shared/components/activity-log/activity-log.component';
import { DocumentConnectionsComponent } from '../../shared/components/document-connections/document-connections.component';
import { VoucherLedgerComponent } from '../../shared/components/voucher-ledger/voucher-ledger.component';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-stock-reconciliation-detail', standalone: true,
  imports: [BreadcrumbComponent, CommonModule, PageModule, LocalizationPipe, StatusBadgeComponent, ActivityLogComponent, DocumentConnectionsComponent, VoucherLedgerComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::StockReconciliations' | abpLocalization">
      <app-breadcrumb />
      @if (d) {
        <div class="card mb-3"><div class="card-body">
          <div class="row align-items-center g-2">
            <div class="col-md-3"><strong>{{ '::ReconciliationNumber' | abpLocalization }}:</strong> {{ d.reconciliationNumber ?? '—' }}</div>
            <div class="col-md-2"><strong>{{ '::PostingDate' | abpLocalization }}:</strong> {{ d.postingDate | date:'dd/MM/yyyy' }}</div>
            <div class="col-md-2"><strong>{{ '::Purpose' | abpLocalization }}:</strong> {{ d.purpose ?? '—' }}</div>
            <div class="col-md-2"><strong>{{ '::DifferenceAmount' | abpLocalization }}:</strong> <span class="font-monospace" [class]="(d.differenceAmount ?? 0) < 0 ? 'text-danger' : 'text-success'">{{ d.differenceAmount | number:'1.2-2' }}</span></div>
            <div class="col-md-1"><app-status-badge [status]="['Draft','Submitted','','','Cancelled'][d.status ?? 0]"></app-status-badge></div>
            <div class="col-md-2 text-end">
              @if ((d.status ?? 0) === 0) {
                <button class="btn btn-sm btn-primary" (click)="submit()" [disabled]="loading()"><i class="fa fa-paper-plane me-1"></i>{{ '::Submit' | abpLocalization }}</button>
              }
              @if ((d.status ?? 0) === 1) {
                <button class="btn btn-sm btn-outline-danger" (click)="cancel()" [disabled]="loading()"><i class="fa fa-ban me-1"></i>{{ '::Cancel' | abpLocalization }}</button>
              }
            </div>
          </div>
          @if (d.expenseAccountId || d.costCenterId) {
            <div class="row g-2 mt-2 small text-muted">
              @if (d.expenseAccountId) {
                <div class="col-md-4"><strong>{{ '::DifferenceAccount' | abpLocalization }}:</strong> {{ accountNames()[d.expenseAccountId] || d.expenseAccountId }}</div>
              }
              @if (d.costCenterId) {
                <div class="col-md-4"><strong>{{ '::CostCenter' | abpLocalization }}:</strong> {{ costCenterNames()[d.costCenterId] || d.costCenterId }}</div>
              }
            </div>
          }
          @if (d.notes) {
            <div class="mt-2 small text-muted"><strong>{{ '::Notes' | abpLocalization }}:</strong> {{ d.notes }}</div>
          }
        </div></div>
        <div class="card mb-3"><div class="card-body">
          <div class="table-responsive">
            <table class="table table-sm mb-0">
              <thead><tr>
                <th>{{ '::Item' | abpLocalization }}</th>
                <th>{{ '::Warehouse' | abpLocalization }}</th>
                <th class="text-end">{{ '::CurrentQty' | abpLocalization }}</th>
                <th class="text-end">{{ '::CurrentRate' | abpLocalization }}</th>
                <th class="text-end">{{ '::NewQty' | abpLocalization }}</th>
                <th class="text-end">{{ '::NewRate' | abpLocalization }}</th>
                <th class="text-end">{{ '::QtyDiff' | abpLocalization }}</th>
                <th class="text-end">{{ '::AmountDiff' | abpLocalization }}</th>
              </tr></thead>
              <tbody>
                @for (i of d.items ?? []; track i.id) {
                  <tr>
                    <td>{{ itemNames()[i.itemId ?? ''] || '—' }}</td>
                    <td>{{ warehouseNames()[i.warehouseId ?? ''] || '—' }}</td>
                    <td class="text-end font-monospace">{{ i.currentQuantity | number:'1.0-4' }}</td>
                    <td class="text-end font-monospace">{{ i.currentValuationRate | number:'1.2-2' }}</td>
                    <td class="text-end font-monospace">{{ i.newQuantity | number:'1.0-4' }}</td>
                    <td class="text-end font-monospace">{{ i.newValuationRate | number:'1.2-2' }}</td>
                    <td class="text-end font-monospace" [class]="(i.quantityDifference ?? 0) < 0 ? 'text-danger' : 'text-success'">{{ i.quantityDifference | number:'1.0-4' }}</td>
                    <td class="text-end font-monospace" [class]="(i.differenceAmount ?? 0) < 0 ? 'text-danger' : 'text-success'">{{ i.differenceAmount | number:'1.2-2' }}</td>
                  </tr>
                }
              </tbody>
            </table>
          </div>
        </div></div>
        @if ((d.status ?? 0) !== 0 && d.id) {
          <div class="mb-3">
            <app-voucher-ledger voucherType="StockReconciliation" [voucherId]="d.id" />
          </div>
        }
        <app-document-connections documentType="StockReconciliation" [documentId]="d.id!" />
        <app-activity-log documentType="StockReconciliation" [documentId]="d.id!" />
      }
    </abp-page>
  `,
})
export class StockReconciliationDetailComponent implements OnInit {
  private route = inject(ActivatedRoute);
  private service = inject(StockReconciliationService);
  private itemService = inject(ItemService);
  private warehouseService = inject(WarehouseService, { optional: true });
  private accountService = inject(AccountService, { optional: true });
  private costCenterService = inject(CostCenterService, { optional: true });
  private confirmation = inject(ConfirmationService);
  private toaster = inject(ToasterService);
  private companyContext = inject(CompanyContextService);
  d: StockReconciliationDto | null = null;
  loading = signal(false);
  itemNames = signal<Record<string, string>>({});
  warehouseNames = signal<Record<string, string>>({});
  accountNames = signal<Record<string, string>>({});
  costCenterNames = signal<Record<string, string>>({});

  ngOnInit() {
    const id = this.route.snapshot.paramMap.get('id')!;
    this.service.get(id).subscribe({
      next: (r) => this.d = r,
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
    const companyId = this.companyContext.currentCompanyId() || undefined;
    this.itemService.getList({ companyId, maxResultCount: 500 } as any).subscribe({ next: res => {
      const map: Record<string, string> = {};
      (res.items ?? []).forEach((i: any) => { map[i.id] = i.itemCode && i.itemName ? `${i.itemCode} — ${i.itemName}` : (i.itemCode || i.itemName || i.id); });
      this.itemNames.set(map);
    }, error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')) });
    this.warehouseService?.getList({ companyId, maxResultCount: 200 } as any).subscribe({
      next: res => {
        const map: Record<string, string> = {};
        (res.items ?? []).forEach((w: any) => { map[w.id] = w.warehouseName ?? w.name ?? w.id; });
        this.warehouseNames.set(map);
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
    this.accountService?.getList({ companyId, maxResultCount: 500 } as any).subscribe({
      next: res => {
        const map: Record<string, string> = {};
        (res.items ?? []).forEach((a: any) => { map[a.id] = a.accountCode ? `${a.accountCode} — ${a.accountName}` : (a.accountName || a.id); });
        this.accountNames.set(map);
      },
    });
    this.costCenterService?.getList({ companyId, maxResultCount: 200 } as any).subscribe({
      next: res => {
        const map: Record<string, string> = {};
        (res.items ?? []).forEach((c: any) => { map[c.id] = c.name || c.costCenterCode || c.id; });
        this.costCenterNames.set(map);
      },
    });
  }

  submit() {
    this.loading.set(true);
    this.service.submit(this.d!.id!).subscribe({
      next: () => { this.toaster.success('::SuccessfullySubmitted'); this.reload(); },
      error: (err: any) => { this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')); this.loading.set(false); },
    });
  }

  cancel() {
    this.confirmation.warn('::CancelConfirmation', '::AreYouSure').subscribe((status) => {
      if (status !== Confirmation.Status.confirm) return;
      this.loading.set(true);
      this.service.cancel(this.d!.id!).subscribe({
        next: () => { this.toaster.success('::SuccessfullyCancelled'); this.reload(); },
        error: (err: any) => { this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')); this.loading.set(false); },
      });
    });
  }

  private reload() {
    this.loading.set(false);
    this.service.get(this.d!.id!).subscribe({
      next: (r) => this.d = r,
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }
}
