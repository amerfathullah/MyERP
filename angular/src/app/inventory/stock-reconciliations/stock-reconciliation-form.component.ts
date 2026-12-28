import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { Router, RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { StockReconciliationService } from '../../proxy/inventory';
import type { StockReconciliationItemPreviewDto } from '../../proxy/dtos/models';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { WarehouseService } from '../../proxy/inventory/warehouse.service';
import { AccountService } from '../../proxy/accounting/account.service';
import { CostCenterService } from '../../proxy/accounting/cost-center.service';
import { AccountSubType } from '../../proxy/accounting/account-sub-type.enum';
import { AccountType } from '../../proxy/accounting/account-type.enum';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';
import { todayLocalDate } from '../../shared/utils/date-defaults.util';

export interface ReconciliationFormRow {
  itemId: string;
  warehouseId: string;
  batchNo?: string | null;
  serialNo?: string | null;
  useSerialBatchFields?: boolean;
  currentQuantity: number;
  currentValuationRate: number;
  newQuantity: number | null;
  newValuationRate: number | null;
  allowZeroValuationRate?: boolean;
}

export interface ReconciliationPreviewValues {
  effectiveQty: number;
  effectiveRate: number;
  currentAmount: number;
  newAmount: number;
  quantityDifference: number;
  amountDifference: number;
}

function roundTo(value: number, decimals: number): number {
  const factor = Math.pow(10, decimals);
  return Math.round((value + Number.EPSILON) * factor) / factor;
}

/**
 * Per ERPNext PR #72324 (stock_reconciliation.py: round_row_qty):
 * leaves blank qty as null, keeps negative qty unrounded so validation rejects values like -0.00001
 * instead of silently rounding them to 0, and rounds positive qty to qty precision (4 decimals).
 */
export function roundReconciliationRowQty(
  qty: number | string | null | undefined,
  precision = 4,
): number | null {
  if (qty === null || qty === undefined || qty === '') {
    return null;
  }
  const numeric = Number(qty);
  if (Number.isNaN(numeric)) {
    return null;
  }
  return numeric > 0 ? roundTo(numeric, precision) : numeric;
}

/**
 * Derives live Stock Reconciliation preview figures (ERPNext stock_reconciliation.js parity):
 * - Blank/null newQuantity or newValuationRate falls back to current value (no false write-off).
 * - Explicit 0 refreshes amounts and differences to 0 / -currentAmount.
 * - Positive newQuantity is rounded to 4-decimal precision; negative qty stays unrounded (PR #72324).
 * - Derives currentAmount from currentQuantity * currentValuationRate and rounds diffs cleanly.
 */
export function computeReconciliationPreview(row: ReconciliationFormRow): ReconciliationPreviewValues {
  const curQty = Number(row.currentQuantity ?? 0);
  const curRate = Number(row.currentValuationRate ?? 0);
  const normalizedQty = roundReconciliationRowQty(row.newQuantity, 4);
  const effectiveQty = normalizedQty === null ? curQty : normalizedQty;
  const effectiveRate = row.newValuationRate === null || row.newValuationRate === undefined || (row.newValuationRate as unknown) === ''
    ? curRate
    : Number(row.newValuationRate);

  const currentAmount = roundTo(curQty * curRate, 2);
  const newAmount = roundTo(effectiveQty * effectiveRate, 2);
  const quantityDifference = roundTo(effectiveQty - curQty, 4);
  const amountDifference = roundTo(newAmount - currentAmount, 2);

  return {
    effectiveQty,
    effectiveRate,
    currentAmount,
    newAmount,
    quantityDifference,
    amountDifference,
  };
}

export function mapReconciliationPreviewRows(
  items: StockReconciliationItemPreviewDto[] | undefined,
  defaultUseSerialBatchFields = false,
): ReconciliationFormRow[] {
  return (items ?? []).filter(i => !!i.itemId && !!i.warehouseId).map(i => {
    const raw = i as StockReconciliationItemPreviewDto & { batchNo?: string | null; serialNo?: string | null };
    const batchNo = raw.batchNo ?? null;
    const serialNo = raw.serialNo ?? null;
    // Per ERPNext PR #72111: rows fetched with batchNo or serialNo must set useSerialBatchFields = true
    const useSerialBatchFields = !!(batchNo || serialNo) || defaultUseSerialBatchFields;
    return {
      itemId: i.itemId!,
      warehouseId: i.warehouseId!,
      batchNo,
      serialNo,
      useSerialBatchFields,
      currentQuantity: i.currentQuantity ?? 0,
      currentValuationRate: i.currentValuationRate ?? 0,
      newQuantity: i.currentQuantity ?? 0,
      newValuationRate: i.currentValuationRate ?? 0,
    };
  });
}
@Component({
  selector: 'app-sr-form', standalone: true,
  imports: [CommonModule, FormsModule, RouterModule, PageModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::NewReconciliation' | abpLocalization">
      <div class="card"><div class="card-body">
        <div class="row mb-3 align-items-end">
          <div class="col-md-3">
            <label class="form-label">{{ '::PostingDate' | abpLocalization }}</label>
            <input type="date" class="form-control" (ngModelChange)="onPostingDateChanged($event)" [ngModel]="form.postingDate" />
          </div>
          <div class="col-md-3">
            <label class="form-label">{{ '::Purpose' | abpLocalization }}</label>
            <select class="form-select" (ngModelChange)="onPurposeChanged($event)" [ngModel]="form.purpose">
              <option value="Stock Reconciliation">{{ '::StockReconciliation' | abpLocalization }}</option>
              <option value="Opening Stock">{{ '::OpeningStock' | abpLocalization }}</option>
              <option value="Stock Count">{{ '::StockCount' | abpLocalization }}</option>
            </select>
          </div>
          <div class="col-md-3">
            <label class="form-label">{{ '::Warehouse' | abpLocalization }}</label>
            <select class="form-select" [(ngModel)]="fetchWarehouseId">
              <option value="">-- {{ '::SelectWarehouse' | abpLocalization }} --</option>
              @for (w of warehouses(); track w.id) { <option [value]="w.id">{{ w.name }}</option> }
            </select>
          </div>
          <div class="col-md-3">
            <div class="d-flex gap-3 mb-1">
              <div class="form-check">
                <input class="form-check-input" type="checkbox" id="ignoreEmpty" [(ngModel)]="ignoreEmptyStock" />
                <label class="form-check-label small" for="ignoreEmpty">{{ '::IgnoreEmptyStock' | abpLocalization }}</label>
              </div>
              <div class="form-check">
                <input class="form-check-input" type="checkbox" id="scanMode" [(ngModel)]="scanMode" />
                <label class="form-check-label small" for="scanMode">{{ '::ScanMode' | abpLocalization }}</label>
              </div>
            </div>
            <button type="button" class="btn btn-outline-info btn-sm w-100"
              [disabled]="!fetchWarehouseId || fetchingItems" (click)="fetchItemsFromWarehouse()">
              <i class="fa fa-warehouse me-1"></i>{{ '::FetchItemsFromWarehouse' | abpLocalization }}
            </button>
          </div>
        </div>

        <div class="row mb-3">
          <div class="col-md-4">
            <label class="form-label">{{ '::DifferenceAccount' | abpLocalization }}</label>
            <select class="form-select" [(ngModel)]="form.expenseAccountId" (ngModelChange)="isDirty=true">
              <option value="">-- {{ '::SelectAccount' | abpLocalization }} --</option>
              @for (a of filteredDifferenceAccounts; track a.id) {
                <option [value]="a.id">{{ a.accountCode }} — {{ a.accountName }}</option>
              }
            </select>
          </div>
          <div class="col-md-4">
            <label class="form-label">{{ '::CostCenter' | abpLocalization }}</label>
            <select class="form-select" [(ngModel)]="form.costCenterId" (ngModelChange)="isDirty=true">
              <option value="">-- {{ '::SelectCostCenter' | abpLocalization }} --</option>
              @for (cc of costCenters(); track cc.id) {
                <option [value]="cc.id">{{ cc.name }}</option>
              }
            </select>
          </div>
          <div class="col-md-4">
            <label class="form-label">{{ '::Notes' | abpLocalization }}</label>
            <input type="text" class="form-control" [(ngModel)]="form.notes" (ngModelChange)="isDirty=true" />
          </div>
        </div>

        <h6 class="mb-2">{{ '::Items' | abpLocalization }}</h6>
        <table class="table table-sm">
          <thead>
            <tr>
              <th>{{ '::Item' | abpLocalization }}</th>
              <th>{{ '::Warehouse' | abpLocalization }}</th>
              <th>{{ '::CurrentQty' | abpLocalization }}</th>
              <th>{{ '::CurrentValuationRate' | abpLocalization }}</th>
              <th>{{ '::NewQty' | abpLocalization }}</th>
              <th>{{ '::Rate' | abpLocalization }}</th>
              <th class="text-center" [title]="'::AllowZeroValuationRate' | abpLocalization">0?</th>
              <th class="text-end">{{ '::QtyDiff' | abpLocalization }}</th>
              <th class="text-end">{{ '::AmountDiff' | abpLocalization }}</th>
              <th></th>
            </tr>
          </thead>
          <tbody>
            @for (item of form.items; track $index) {
              @let preview = getRowPreview(item);
              <tr>
                <td>
                  <select class="form-select form-select-sm" (ngModelChange)="isDirty=true; onRowSelectionChanged(item)" [(ngModel)]="item.itemId">
                    <option value="">-- {{ '::SelectItem' | abpLocalization }} --</option>
                    @for (i of availableItems(); track i.id) { <option [value]="i.id">{{ i.itemCode }} — {{ i.itemName }}</option> }
                  </select>
                </td>
                <td>
                  <select class="form-select form-select-sm" (ngModelChange)="isDirty=true; onWarehouseChanged(item)" [(ngModel)]="item.warehouseId">
                    <option value="">-- --</option>
                    @for (w of warehouses(); track w.id) { <option [value]="w.id">{{ w.name }}</option> }
                  </select>
                </td>
                <td><input type="number" class="form-control form-control-sm" (ngModelChange)="isDirty=true" [(ngModel)]="item.currentQuantity" /></td>
                <td><input type="number" class="form-control form-control-sm" step="0.01" (ngModelChange)="isDirty=true" [(ngModel)]="item.currentValuationRate" /></td>
                <td><input type="number" class="form-control form-control-sm" min="0" (ngModelChange)="isDirty=true" [(ngModel)]="item.newQuantity" /></td>
                <td><input type="number" class="form-control form-control-sm" min="0" step="0.01" (ngModelChange)="isDirty=true" [(ngModel)]="item.newValuationRate" /></td>
                <td class="text-center align-middle">
                  <input type="checkbox" class="form-check-input" [(ngModel)]="item.allowZeroValuationRate" (ngModelChange)="isDirty=true" [title]="'::AllowZeroValuationRate' | abpLocalization" />
                </td>
                <td class="text-end align-middle font-monospace" [class.text-success]="preview.quantityDifference > 0" [class.text-danger]="preview.quantityDifference < 0">
                  {{ preview.quantityDifference | number:'1.0-4' }}
                </td>
                <td class="text-end align-middle font-monospace" [class.text-success]="preview.amountDifference > 0" [class.text-danger]="preview.amountDifference < 0">
                  {{ preview.amountDifference | number:'1.2-2' }}
                </td>
                <td><button class="btn btn-sm btn-outline-danger" (click)="form.items.splice($index,1); isDirty=true"><i class="fa fa-trash"></i></button></td>
              </tr>
            }
          </tbody>
          <tfoot>
            <tr class="fw-semibold">
              <td colspan="8" class="text-end">{{ '::DifferenceAmount' | abpLocalization }}</td>
              <td class="text-end font-monospace">{{ getTotalDifferenceAmount() | number:'1.2-2' }}</td>
              <td></td>
            </tr>
          </tfoot>
        </table>
        <button class="btn btn-sm btn-outline-primary mb-3" (click)="addItem()"><i class="fa fa-plus me-1"></i>{{ '::AddItem' | abpLocalization }}</button>

        <div class="d-flex justify-content-end gap-2">
          <a class="btn btn-secondary" routerLink="/inventory/stock-reconciliations">{{ '::Cancel' | abpLocalization }}</a>
          <button class="btn btn-primary" (click)="save()" [disabled]="saving"><i class="fa fa-save me-1"></i>{{ '::Save' | abpLocalization }}</button>
        </div>
      </div></div>
    </abp-page>
  `,
})
export class StockReconciliationFormComponent implements OnInit {
  private stockReconciliationService = inject(StockReconciliationService);
  private router = inject(Router);
  private companyContext = inject(CompanyContextService);
  private itemService = inject(ItemService);
  private warehouseService = inject(WarehouseService);
  private accountService = inject(AccountService, { optional: true });
  private costCenterService = inject(CostCenterService, { optional: true });
  private toaster = inject(ToasterService);

  saving = false;
  fetchingItems = false;
  ignoreEmptyStock = true;
  scanMode = false;
  fetchWarehouseId = '';
  isDirty = false;
  availableItems = signal<{ id: string; itemCode: string; itemName: string }[]>([]);
  warehouses = signal<{ id: string; name: string }[]>([]);
  differenceAccounts = signal<{ id: string; accountCode: string; accountName: string; accountType?: number }[]>([]);
  costCenters = signal<{ id: string; name: string }[]>([]);

  form: any = {
    postingDate: todayLocalDate(),
    purpose: 'Stock Reconciliation',
    expenseAccountId: '',
    costCenterId: '',
    notes: '',
    items: [{ itemId: '', warehouseId: '', currentQuantity: 0, currentValuationRate: 0, newQuantity: null, newValuationRate: null, allowZeroValuationRate: false }]
  };

  /** Opening Stock only permits Balance Sheet (Asset/Liability/Equity) accounts per ERPNext PR #62578. */
  get filteredDifferenceAccounts(): { id: string; accountCode: string; accountName: string; accountType?: number }[] {
    const accounts = this.differenceAccounts();
    if (this.form.purpose !== 'Opening Stock') return accounts;
    return accounts.filter(a => a.accountType !== AccountType.Revenue && a.accountType !== AccountType.Expense);
  }

  onPurposeChanged(purpose: string): void {
    this.form.purpose = purpose;
    this.isDirty = true;
    if (this.form.expenseAccountId && !this.filteredDifferenceAccounts.some(a => a.id === this.form.expenseAccountId)) {
      this.form.expenseAccountId = '';
    }
  }

  ngOnInit(): void {
    const companyId = this.companyContext?.currentCompanyId?.() || '';
    this.itemService.getList({ companyId: companyId || undefined, maxResultCount: 500 } as any).subscribe(r =>
      this.availableItems.set((r.items ?? []).map((i: any) => ({ id: i.id, itemCode: i.itemCode, itemName: i.itemName })))
    );
    this.warehouseService.getList({ companyId: companyId || undefined, maxResultCount: 200 } as any).subscribe(r => {
      const filtered = (r.items ?? []).filter((w: any) =>
        !w.isGroup && (!companyId || !w.companyId || w.companyId === companyId)
      );
      this.warehouses.set(filtered.map((w: any) => ({ id: w.id, name: w.warehouseName ?? w.name })));
    });
    this.accountService?.getList({ companyId: companyId || undefined, isGroup: false, maxResultCount: 500, skipCount: 0, sorting: 'accountCode asc' } as any).subscribe({
      next: r => {
        const eligible = (r.items ?? [])
          .filter((a: any) => !a.isGroup
            && a.accountSubType !== AccountSubType.Stock
            && (!companyId || !a.companyId || a.companyId === companyId))
          .map((a: any) => ({
            id: a.id,
            accountCode: a.accountCode ?? '',
            accountName: a.accountName ?? a.id,
            accountType: a.accountType,
          }));
        this.differenceAccounts.set(eligible);
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
    this.costCenterService?.getList({ companyId: companyId || undefined, maxResultCount: 200, skipCount: 0, sorting: '' } as any).subscribe({
      next: r => {
        const filtered = (r.items ?? [])
          .filter((cc: any) => !cc.isGroup && (!companyId || !cc.companyId || cc.companyId === companyId))
          .map((cc: any) => ({ id: cc.id, name: cc.name ?? cc.id }));
        this.costCenters.set(filtered);
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  addItem() {
    this.form.items.push({
      itemId: '',
      warehouseId: this.fetchWarehouseId || '',
      currentQuantity: 0,
      currentValuationRate: 0,
      newQuantity: null,
      newValuationRate: null,
    });
    this.isDirty = true;
  }

  getRowPreview(row: ReconciliationFormRow): ReconciliationPreviewValues {
    return computeReconciliationPreview(row);
  }

  getTotalDifferenceAmount(): number {
    return roundTo(
      (this.form.items as ReconciliationFormRow[])
        .filter(i => i.itemId && i.warehouseId)
        .reduce((sum, item) => sum + computeReconciliationPreview(item).amountDifference, 0),
      2,
    );
  }

  fetchItemsFromWarehouse(): void {
    const companyId = this.companyContext.currentCompanyId();
    if (!companyId || !this.fetchWarehouseId) return;
    this.fetchingItems = true;
    this.stockReconciliationService.getItemsForReconciliation({
      companyId,
      warehouseId: this.fetchWarehouseId,
      postingDate: this.form.postingDate,
      ignoreEmptyStock: this.ignoreEmptyStock,
    }).subscribe({
      next: items => {
        const mapped = mapReconciliationPreviewRows(items);
        if (mapped.length > 0) {
          this.form.items = mapped;
          this.isDirty = true;
        }
        this.fetchingItems = false;
      },
      error: (err: any) => {
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
        this.fetchingItems = false;
      },
    });
  }

  onPostingDateChanged(newPostingDate: string): void {
    this.form.postingDate = newPostingDate;
    this.isDirty = true;
    // Per ERPNext PR #67442 (commit 7250386754): refresh book qty & rate on posting date change
    // while keeping any counted qty or rate that the user already changed.
    for (const row of this.form.items as ReconciliationFormRow[]) {
      if (row.itemId && row.warehouseId) {
        this.onRowSelectionChanged(row, true);
      }
    }
  }

  private rowBalanceEpoch = new WeakMap<ReconciliationFormRow, number>();

  /** Per ERPNext PR #72119 (commit 35cbe89c2f, stock_reconciliation.js): clear batchNo when warehouse changes unless scanMode is enabled. */
  onWarehouseChanged(row: ReconciliationFormRow): void {
    if (row.batchNo && !this.scanMode) {
      row.batchNo = null;
    }
    this.onRowSelectionChanged(row, false);
  }

  onRowSelectionChanged(row: ReconciliationFormRow, keepCountedValues = false): void {
    const companyId = this.companyContext.currentCompanyId();
    if (!companyId || !row.itemId || !row.warehouseId) return;
    const requestedItemId = row.itemId;
    const requestedWarehouseId = row.warehouseId;
    const requestedPostingDate = this.form.postingDate;
    const epoch = (this.rowBalanceEpoch.get(row) ?? 0) + 1;
    this.rowBalanceEpoch.set(row, epoch);

    this.stockReconciliationService.getStockBalanceFor({
      companyId,
      itemId: requestedItemId,
      warehouseId: requestedWarehouseId,
      postingDate: requestedPostingDate,
    }).subscribe({
      next: preview => {
        // Per ERPNext commit ef58f03a61: ignore stale stock balance responses after a newer selection/date change
        if (
          this.rowBalanceEpoch.get(row) !== epoch
          || row.itemId !== requestedItemId
          || row.warehouseId !== requestedWarehouseId
          || this.form.postingDate !== requestedPostingDate
        ) {
          return;
        }
        const nextBookQty = preview.currentQuantity ?? 0;
        const nextBookRate = preview.currentValuationRate ?? 0;

        // Per ERPNext PR #67442 (commit 7250386754): a value the user changed is kept;
        // one still matching the prior book value follows the refreshed book value.
        const qtyChanged =
          row.newQuantity !== null &&
          row.newQuantity !== undefined &&
          roundTo(Number(row.newQuantity), 4) !== roundTo(Number(row.currentQuantity ?? 0), 4);
        const rateChanged =
          row.newValuationRate !== null &&
          row.newValuationRate !== undefined &&
          roundTo(Number(row.newValuationRate), 2) !== roundTo(Number(row.currentValuationRate ?? 0), 2);

        const keepQty = keepCountedValues && qtyChanged;
        const keepRate = keepCountedValues && rateChanged;

        if (!keepQty && (keepCountedValues || row.newQuantity === null || row.newQuantity === undefined)) {
          row.newQuantity = nextBookQty;
        }
        if (!keepRate && (keepCountedValues || row.newValuationRate === null || row.newValuationRate === undefined || !row.newValuationRate)) {
          row.newValuationRate = nextBookRate;
        }

        row.currentQuantity = nextBookQty;
        row.currentValuationRate = nextBookRate;
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  save() {
    this.saving = true;
    const dto = {
      companyId: this.companyContext.currentCompanyId(),
      postingDate: this.form.postingDate,
      purpose: this.form.purpose,
      expenseAccountId: this.form.expenseAccountId || undefined,
      costCenterId: this.form.costCenterId || undefined,
      notes: this.form.notes?.trim() || undefined,
      items: this.form.items
        .filter((i: any) => i.itemId && i.warehouseId)
        .map((i: ReconciliationFormRow) => {
          const preview = computeReconciliationPreview(i);
          return {
            itemId: i.itemId,
            warehouseId: i.warehouseId,
            currentQuantity: i.currentQuantity ?? 0,
            currentValuationRate: i.currentValuationRate ?? 0,
            newQuantity: preview.effectiveQty,
            newValuationRate: preview.effectiveRate,
            allowZeroValuationRate: !!i.allowZeroValuationRate,
          };
        })
    };
    this.stockReconciliationService.create(dto).subscribe({
      next: () => { this.isDirty = false; this.router.navigate(['/inventory/stock-reconciliations']); },
      error: (err) => {
        this.saving = false;
        this.toaster.error(extractAbpErrorMessage(err, '::FailedToSaveStockReconciliation'));
      }
    });
  }

  hasUnsavedChanges(): boolean { return this.isDirty && !this.saving; }
}