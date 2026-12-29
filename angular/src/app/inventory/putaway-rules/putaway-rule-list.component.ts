import { Component, inject, signal, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { LocalizationPipe , LocalizationService } from '@abp/ng.core';
import { PutawayRuleService } from '../../proxy/inventory/putaway-rule.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { WarehouseService } from '../../proxy/inventory/warehouse.service';
import { Confirmation, ToasterService , ConfirmationService } from '@abp/ng.theme.shared';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';
import { shortId } from '../../shared/utils/short-id.util';

@Component({
  standalone: true,
  selector: 'app-putaway-rule-list',
  imports: [CommonModule, FormsModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <div class="container-fluid my-3">
      <div class="card">
        <div class="card-header d-flex justify-content-between align-items-center">
          <h5 class="mb-0"><i class="fas fa-warehouse me-2"></i>{{ '::PutawayRules' | abpLocalization }}</h5>
          <button class="btn btn-primary btn-sm" (click)="showForm = !showForm">
            <i class="fas fa-plus me-1"></i>{{ '::New' | abpLocalization }}
          </button>
        </div>
        <div class="card-body">
          @if (showForm) {
            <div class="border rounded p-3 mb-3 bg-light">
              <div class="row g-2">
                <div class="col-md-3">
                  <label class="form-label">{{ '::Item' | abpLocalization }}</label>
                  <select class="form-select form-select-sm" [(ngModel)]="newItem.itemId">
                    <option [ngValue]="undefined">--</option>
                    @for (item of availableItems(); track item.id) {
                      <option [ngValue]="item.id">{{ item.itemCode }}</option>
                    }
                  </select>
                </div>
                <div class="col-md-3">
                  <label class="form-label">{{ '::Warehouse' | abpLocalization }}</label>
                  <select class="form-select form-select-sm" [(ngModel)]="newItem.warehouseId">
                    <option [ngValue]="undefined">--</option>
                    @for (wh of warehouses(); track wh.id) {
                      <option [ngValue]="wh.id">{{ wh.name }}</option>
                    }
                  </select>
                </div>
                <div class="col-md-2">
                  <label class="form-label">{{ '::Capacity' | abpLocalization }}</label>
                  <input class="form-control form-control-sm" type="number" [(ngModel)]="newItem.stockCapacity" />
                </div>
                <div class="col-md-2">
                  <label class="form-label">{{ '::Priority' | abpLocalization }}</label>
                  <input class="form-control form-control-sm" type="number" [(ngModel)]="newItem.priority" />
                </div>
                <div class="col-md-2 d-flex align-items-end">
                  <button class="btn btn-primary btn-sm" (click)="save()"><i class="fas fa-save me-1"></i>{{ '::Save' | abpLocalization }}</button>
                </div>
              </div>
            </div>
          }
          @if (items().length === 0) {
            <div class="text-center text-muted py-4">
              <i class="fas fa-warehouse fa-2x mb-2"></i>
              <p>{{ '::NoPutawayRulesYet' | abpLocalization }}</p>
            </div>
          } @else {
            <table class="table table-hover table-sm">
              <thead><tr>
                <th>{{ '::Item' | abpLocalization }}</th>
                <th>{{ '::Warehouse' | abpLocalization }}</th>
                <th>{{ '::Capacity' | abpLocalization }}</th>
                <th>{{ '::AvailableCapacity' | abpLocalization }}</th>
                <th>{{ '::Priority' | abpLocalization }}</th>
                <th>{{ '::Enabled' | abpLocalization }}</th>
                <th></th>
              </tr></thead>
              <tbody>
                @for (item of items(); track item.id) {
                  <tr>
                    <!-- No :id route exists for putaway rules (this list is the whole screen), so
                         the item name is plain text rather than a link that would dead-end. -->
                    <td>{{ getItemName(item.itemId) }}</td>
                    <td>{{ getWarehouseName(item.warehouseId) }}</td>
                    <td>{{ item.stockCapacity || '∞' }}</td>
                    <td>
                      <div class="d-inline-flex align-items-center gap-1">
                        <span>{{ item.availableCapacity !== undefined && item.availableCapacity !== null ? (item.availableCapacity > 999999999 ? '∞' : item.availableCapacity) : '-' }}</span>
                        <button type="button" class="btn btn-link btn-sm p-0" [disabled]="refreshingCapacityId() === item.id" (click)="refreshCapacity(item.id)" [title]="'::Refresh' | abpLocalization">
                          <i class="fas fa-sync-alt" [class.fa-spin]="refreshingCapacityId() === item.id"></i>
                        </button>
                      </div>
                    </td>
                    <td>{{ item.priority }}</td>
                    <td>
                      <button class="btn btn-sm" [class]="item.isEnabled ? 'btn-outline-success' : 'btn-outline-secondary'"
                              (click)="toggle(item.id)">
                        <i [class]="item.isEnabled ? 'fas fa-check' : 'fas fa-times'"></i>
                      </button>
                    </td>
                    <td><button class="btn btn-outline-danger btn-sm" (click)="remove(item.id)"><i class="fas fa-trash"></i></button></td>
                  </tr>
                }
              </tbody>
            </table>
          }
        </div>
      </div>
    </div>
  `
})
export class PutawayRuleListComponent implements OnInit {
  private putawayService = inject(PutawayRuleService);
  private itemService = inject(ItemService);
  private warehouseService = inject(WarehouseService);
  private localization = inject(LocalizationService);
  private confirmation = inject(ConfirmationService);
  private toaster = inject(ToasterService);
  private companyContext = inject(CompanyContextService);

  items = signal<any[]>([]);
  availableItems = signal<any[]>([]);
  warehouses = signal<any[]>([]);
  refreshingCapacityId = signal<string | null>(null);
  showForm = false;
  newItem: any = { itemId: undefined, warehouseId: undefined, stockCapacity: 0, priority: 1 };

  private itemMap: Record<string, string> = {};
  private whMap: Record<string, string> = {};

  l(key: string) { return this.localization.instant(key); }

  ngOnInit() {
    this.load();
    const companyId = this.companyContext.currentCompanyId() || undefined;
    this.itemService.getList({ companyId, skipCount: 0, maxResultCount: 500 } as any).subscribe({
      next: (res: any) => {
        this.availableItems.set(res.items ?? []);
        (res.items ?? []).forEach((i: any) => this.itemMap[i.id] = i.itemCode || i.itemName);
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
    const cid = this.companyContext.currentCompanyId();
    this.warehouseService.getList({ companyId: cid || undefined, skipCount: 0, maxResultCount: 200, sorting: '' } as any).subscribe({
      next: (res: any) => {
        const all = res.items ?? [];
        all.forEach((w: any) => this.whMap[w.id] = w.name);
        this.warehouses.set(
          all.filter((w: any) => !w.isGroup && (!cid || !w.companyId || w.companyId === cid))
        );
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  load() {
    this.putawayService.getList({
      skipCount: 0, maxResultCount: 100, sorting: '',
      companyId: this.companyContext.currentCompanyId() || undefined,
    } as any).subscribe({
      next: (res: any) => this.items.set(res.items ?? []),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  getItemName(id: string) { return this.itemMap[id] || shortId(id) + '…'; }
  getWarehouseName(id: string) { return this.whMap[id] || shortId(id) + '…'; }

  save() {
    if (!this.newItem.itemId || !this.newItem.warehouseId) return;
    // companyId is what PutawayService matches rules on during allocation — without it every rule
    // is stored against an empty company id and can never match an incoming receipt.
    const companyId = this.companyContext.currentCompanyId();
    if (!companyId) { this.toaster.error('::SelectCompanyFirst'); return; }
    this.putawayService.create({ ...this.newItem, companyId } as any).subscribe({
      next: () => { this.toaster.success('::SuccessfullyCreated'); this.showForm = false; this.load(); },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::SaveFailed')),
    });
  }

  toggle(id: string) {
    this.putawayService.toggle(id).subscribe({
      next: () => { this.toaster.success('::SuccessfullyUpdated'); this.load(); },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::ToggleFailed')),
    });
  }

  refreshCapacity(id: string) {
    if (!id) return;
    this.refreshingCapacityId.set(id);
    this.putawayService.getAvailableCapacity(id).subscribe({
      next: (cap) => {
        this.refreshingCapacityId.set(null);
        this.items.update(rows => rows.map(r => r.id === id ? { ...r, availableCapacity: cap } : r));
      },
      error: (err: any) => {
        this.refreshingCapacityId.set(null);
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      },
    });
  }

  remove(id: string) {
    this.confirmation.warn('::DeleteConfirmation', '::AreYouSure').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      this.putawayService.delete(id).subscribe({
        next: () => { this.toaster.success(this.l('::SuccessfullyDeleted')); this.load(); },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::DeleteFailed')),
      });
    });
  }
}
