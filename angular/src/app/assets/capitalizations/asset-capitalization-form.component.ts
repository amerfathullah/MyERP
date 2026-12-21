import { Component, ChangeDetectionStrategy, OnInit, inject, signal } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { FormArray, FormBuilder, ReactiveFormsModule, Validators } from '@angular/forms';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { BreadcrumbComponent } from '../../shared/components/breadcrumb/breadcrumb.component';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { AssetCapitalizationService } from '../../proxy/assets/asset-capitalization.service';
import { AssetService } from '../../proxy/assets/asset.service';
import { AssetStatus } from '../../proxy/assets/asset-status.enum';
import { ItemService } from '../../proxy/inventory/item.service';
import { WarehouseService } from '../../proxy/inventory/warehouse.service';
import { AccountService } from '../../proxy/accounting/account.service';
import { todayLocalDate } from '../../shared/utils/date-defaults.util';
import type { AssetDto, CreateUpdateAssetCapitalizationDto } from '../../proxy/assets/models';
import type { ItemDto, WarehouseDto } from '../../proxy/inventory/models';
import type { AccountDto } from '../../proxy/accounting/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-asset-capitalization-form',
  standalone: true,
  imports: [CommonModule, RouterModule, ReactiveFormsModule, PageModule, LocalizationPipe, BreadcrumbComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <app-breadcrumb />
    <abp-page [title]="(isEditMode ? '::Edit' : '::NewCapitalization') | abpLocalization">
      <form [formGroup]="form" (ngSubmit)="save()">
        <div class="card mb-3">
          <div class="card-body">
            <div class="row g-3">
              <div class="col-md-6">
                <label class="form-label">{{ '::TargetAsset' | abpLocalization }} *</label>
                <select class="form-select" formControlName="targetAssetId" (change)="onTargetAssetChange()">
                  <option value="">—</option>
                  @for (a of eligibleTargetAssets(); track a.id) {
                    <option [value]="a.id">{{ a.assetNumber }} — {{ a.assetName }}</option>
                  }
                </select>
              </div>
              <div class="col-md-3">
                <label class="form-label">{{ '::PostingDate' | abpLocalization }} *</label>
                <input type="date" class="form-control" formControlName="postingDate" />
              </div>
              <div class="col-md-3">
                <label class="form-label">{{ '::TotalCapitalizedValue' | abpLocalization }}</label>
                <div class="form-control bg-light fw-bold text-end">{{ totalCapitalizedAmount | number:'1.2-2' }}</div>
              </div>
            </div>
          </div>
        </div>

        <!-- Consumed Stock Items -->
        <div class="card mb-3">
          <div class="card-header d-flex justify-content-between align-items-center">
            <span class="fw-semibold">{{ '::ConsumedStockItems' | abpLocalization }} ({{ stockItemsTotal | number:'1.2-2' }})</span>
            <button type="button" class="btn btn-sm btn-outline-primary" (click)="addStockItem()">
              <i class="fa fa-plus me-1"></i>{{ '::AddRow' | abpLocalization }}
            </button>
          </div>
          <div class="card-body p-0">
            <div class="table-responsive">
              <table class="table table-sm mb-0">
                <thead class="table-light">
                  <tr>
                    <th>{{ '::Item' | abpLocalization }}</th>
                    <th>{{ '::Warehouse' | abpLocalization }}</th>
                    <th style="width: 110px" class="text-end">{{ '::Quantity' | abpLocalization }}</th>
                    <th style="width: 130px" class="text-end">{{ '::Rate' | abpLocalization }}</th>
                    <th style="width: 130px" class="text-end">{{ '::Amount' | abpLocalization }}</th>
                    <th style="width: 44px"></th>
                  </tr>
                </thead>
                <tbody formArrayName="stockItems">
                  @for (row of stockItems.controls; track $index; let i = $index) {
                    <tr [formGroupName]="i">
                      <td>
                        <select class="form-select form-select-sm" formControlName="itemId" (change)="onStockItemSelected(i)">
                          <option value="">—</option>
                          @for (it of items(); track it.id) {
                            <option [value]="it.id">{{ it.itemCode }} — {{ it.itemName }}</option>
                          }
                        </select>
                      </td>
                      <td>
                        <select class="form-select form-select-sm" formControlName="warehouseId">
                          <option value="">—</option>
                          @for (wh of warehouses(); track wh.id) {
                            <option [value]="wh.id">{{ wh.name }}</option>
                          }
                        </select>
                      </td>
                      <td><input type="number" class="form-control form-control-sm text-end" formControlName="qty" min="0.01" step="any" /></td>
                      <td><input type="number" class="form-control form-control-sm text-end" formControlName="rate" min="0" step="any" /></td>
                      <td class="text-end align-middle fw-semibold">
                        {{ ((row.get('qty')?.value || 0) * (row.get('rate')?.value || 0)) | number:'1.2-2' }}
                      </td>
                      <td>
                        <button type="button" class="btn btn-sm btn-outline-danger" (click)="removeStockItem(i)">
                          <i class="fa fa-trash"></i>
                        </button>
                      </td>
                    </tr>
                  }
                </tbody>
              </table>
            </div>
          </div>
        </div>

        <!-- Consumed Service Items -->
        <div class="card mb-3">
          <div class="card-header d-flex justify-content-between align-items-center">
            <span class="fw-semibold">{{ '::ServiceExpenseItems' | abpLocalization }} ({{ serviceItemsTotal | number:'1.2-2' }})</span>
            <button type="button" class="btn btn-sm btn-outline-primary" (click)="addServiceItem()">
              <i class="fa fa-plus me-1"></i>{{ '::AddRow' | abpLocalization }}
            </button>
          </div>
          <div class="card-body p-0">
            <div class="table-responsive">
              <table class="table table-sm mb-0">
                <thead class="table-light">
                  <tr>
                    <th>{{ '::Item' | abpLocalization }}</th>
                    <th>{{ '::ExpenseAccount' | abpLocalization }}</th>
                    <th style="width: 140px" class="text-end">{{ '::Amount' | abpLocalization }}</th>
                    <th style="width: 44px"></th>
                  </tr>
                </thead>
                <tbody formArrayName="serviceItems">
                  @for (row of serviceItems.controls; track $index; let i = $index) {
                    <tr [formGroupName]="i">
                      <td>
                        <select class="form-select form-select-sm" formControlName="itemId" (change)="onServiceItemSelected(i)">
                          <option value="">—</option>
                          @for (it of items(); track it.id) {
                            <option [value]="it.id">{{ it.itemCode }} — {{ it.itemName }}</option>
                          }
                        </select>
                      </td>
                      <td>
                        <select class="form-select form-select-sm" formControlName="expenseAccountId">
                          <option value="">—</option>
                          @for (acc of accounts(); track acc.id) {
                            <option [value]="acc.id">{{ acc.accountCode }} — {{ acc.accountName }}</option>
                          }
                        </select>
                      </td>
                      <td><input type="number" class="form-control form-control-sm text-end" formControlName="amount" min="0" step="any" /></td>
                      <td>
                        <button type="button" class="btn btn-sm btn-outline-danger" (click)="removeServiceItem(i)">
                          <i class="fa fa-trash"></i>
                        </button>
                      </td>
                    </tr>
                  }
                </tbody>
              </table>
            </div>
          </div>
        </div>

        <!-- Consumed Assets -->
        <div class="card mb-3">
          <div class="card-header d-flex justify-content-between align-items-center">
            <span class="fw-semibold">{{ '::ConsumedAssets' | abpLocalization }} ({{ consumedAssetsTotal | number:'1.2-2' }})</span>
            <button type="button" class="btn btn-sm btn-outline-primary" (click)="addConsumedAsset()">
              <i class="fa fa-plus me-1"></i>{{ '::AddRow' | abpLocalization }}
            </button>
          </div>
          <div class="card-body p-0">
            <div class="table-responsive">
              <table class="table table-sm mb-0">
                <thead class="table-light">
                  <tr>
                    <th>{{ '::Asset' | abpLocalization }}</th>
                    <th style="width: 160px" class="text-end">{{ '::CurrentValue' | abpLocalization }}</th>
                    <th style="width: 44px"></th>
                  </tr>
                </thead>
                <tbody formArrayName="consumedAssets">
                  @for (row of consumedAssets.controls; track $index; let i = $index) {
                    <tr [formGroupName]="i">
                      <td>
                        <select class="form-select form-select-sm" formControlName="assetId" (change)="onConsumedAssetSelected(i)">
                          <option value="">—</option>
                          @for (a of eligibleConsumedAssets(); track a.id) {
                            <option [value]="a.id">{{ a.assetNumber }} — {{ a.assetName }}</option>
                          }
                        </select>
                      </td>
                      <td><input type="number" class="form-control form-control-sm text-end" formControlName="currentValue" min="0" step="any" /></td>
                      <td>
                        <button type="button" class="btn btn-sm btn-outline-danger" (click)="removeConsumedAsset(i)">
                          <i class="fa fa-trash"></i>
                        </button>
                      </td>
                    </tr>
                  }
                </tbody>
              </table>
            </div>
          </div>
        </div>

        <div class="d-flex justify-content-end gap-2">
          <a class="btn btn-secondary" routerLink="/assets/capitalizations">{{ '::Cancel' | abpLocalization }}</a>
          <button type="submit" class="btn btn-primary" [disabled]="form.invalid || saving() || totalRowCount === 0">
            @if (saving()) { <span class="spinner-border spinner-border-sm me-1"></span> }
            <i class="fa fa-save me-1"></i>{{ '::Save' | abpLocalization }}
          </button>
        </div>
      </form>
    </abp-page>
  `,
})
export class AssetCapitalizationFormComponent implements OnInit {
  private fb = inject(FormBuilder);
  private route = inject(ActivatedRoute);
  private router = inject(Router);
  private service = inject(AssetCapitalizationService);
  private assetService = inject(AssetService, { optional: true });
  private itemService = inject(ItemService, { optional: true });
  private warehouseService = inject(WarehouseService, { optional: true });
  private accountService = inject(AccountService, { optional: true });
  private companyContext = inject(CompanyContextService);
  private toaster = inject(ToasterService);

  assets = signal<AssetDto[]>([]);
  items = signal<ItemDto[]>([]);
  warehouses = signal<WarehouseDto[]>([]);
  accounts = signal<AccountDto[]>([]);
  saving = signal(false);

  editId: string | null = null;
  isEditMode = false;

  form = this.fb.group({
    targetAssetId: ['', Validators.required],
    targetAssetName: [''],
    postingDate: [todayLocalDate(), Validators.required],
    stockItems: this.fb.array([]),
    serviceItems: this.fb.array([]),
    consumedAssets: this.fb.array([]),
  });

  get stockItems(): FormArray { return this.form.get('stockItems') as FormArray; }
  get serviceItems(): FormArray { return this.form.get('serviceItems') as FormArray; }
  get consumedAssets(): FormArray { return this.form.get('consumedAssets') as FormArray; }

  get totalRowCount(): number {
    return this.stockItems.length + this.serviceItems.length + this.consumedAssets.length;
  }

  get stockItemsTotal(): number {
    return (this.stockItems.value as any[]).reduce(
      (sum, row) => sum + ((Number(row.qty) || 0) * (Number(row.rate) || 0)), 0);
  }

  get serviceItemsTotal(): number {
    return (this.serviceItems.value as any[]).reduce(
      (sum, row) => sum + (Number(row.amount) || 0), 0);
  }

  get consumedAssetsTotal(): number {
    return (this.consumedAssets.value as any[]).reduce(
      (sum, row) => sum + (Number(row.currentValue) || 0), 0);
  }

  get totalCapitalizedAmount(): number {
    return Math.round((this.stockItemsTotal + this.serviceItemsTotal + this.consumedAssetsTotal) * 100) / 100;
  }

  eligibleTargetAssets(): AssetDto[] {
    return this.assets().filter(a =>
      a.status !== AssetStatus.Sold
      && a.status !== AssetStatus.Scrapped
      && a.status !== AssetStatus.Cancelled);
  }

  eligibleConsumedAssets(): AssetDto[] {
    const targetId = this.form.get('targetAssetId')?.value;
    return this.assets().filter(a =>
      a.id !== targetId
      && a.status !== AssetStatus.Draft
      && a.status !== AssetStatus.Sold
      && a.status !== AssetStatus.Scrapped
      && a.status !== AssetStatus.Capitalized
      && a.status !== AssetStatus.Cancelled);
  }

  ngOnInit(): void {
    const onError = (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
    const companyId = this.companyContext?.currentCompanyId?.() || undefined;

    this.assetService?.getList({ companyId, skipCount: 0, maxResultCount: 200, sorting: '' } as any).subscribe({
      next: res => this.assets.set(res.items ?? []),
      error: onError,
    });
    this.itemService?.getList({ skipCount: 0, maxResultCount: 500, sorting: '' } as any).subscribe({
      next: res => this.items.set(res.items ?? []),
      error: onError,
    });
    this.warehouseService?.getList({ companyId, skipCount: 0, maxResultCount: 200, sorting: '' } as any).subscribe({
      next: res => this.warehouses.set(res.items ?? []),
      error: onError,
    });
    this.accountService?.getList({ companyId, skipCount: 0, maxResultCount: 500, sorting: 'accountCode asc' } as any).subscribe({
      next: res => this.accounts.set((res.items ?? []).filter(a => !a.isGroup)),
      error: onError,
    });

    this.editId = this.route.snapshot.paramMap.get('id');
    if (this.editId) {
      this.isEditMode = true;
      this.service.get(this.editId).subscribe({
        next: cap => {
          this.form.patchValue({
            targetAssetId: cap.targetAssetId ?? '',
            targetAssetName: cap.targetAssetName ?? '',
            postingDate: cap.postingDate ? cap.postingDate.substring(0, 10) : '',
          });
          for (const s of cap.stockItems ?? []) {
            this.addStockItem(s.itemId, s.itemName, s.qty, s.rate, s.warehouseId ?? '');
          }
          for (const svc of cap.serviceItems ?? []) {
            this.addServiceItem(svc.itemId, svc.itemName, svc.amount, svc.expenseAccountId ?? '');
          }
          for (const ca of cap.consumedAssets ?? []) {
            this.addConsumedAsset(ca.assetId, ca.assetName, ca.currentValue);
          }
        },
        error: onError,
      });
    }
  }

  onTargetAssetChange(): void {
    const id = this.form.get('targetAssetId')?.value;
    const asset = this.assets().find(a => a.id === id);
    this.form.patchValue({ targetAssetName: asset?.assetName ?? '' });
  }

  addStockItem(itemId = '', itemName = '', qty = 1, rate = 0, warehouseId = ''): void {
    this.stockItems.push(this.fb.group({
      itemId: [itemId, Validators.required],
      itemName: [itemName],
      warehouseId: [warehouseId],
      qty: [qty, [Validators.required, Validators.min(0.01)]],
      rate: [rate, [Validators.required, Validators.min(0)]],
    }));
  }

  removeStockItem(index: number): void { this.stockItems.removeAt(index); }

  onStockItemSelected(index: number): void {
    const row = this.stockItems.at(index);
    const it = this.items().find(i => i.id === row.get('itemId')?.value);
    if (it) {
      row.patchValue({ itemName: it.itemName ?? '' });
    }
  }

  addServiceItem(itemId = '', itemName = '', amount = 0, expenseAccountId = ''): void {
    this.serviceItems.push(this.fb.group({
      itemId: [itemId, Validators.required],
      itemName: [itemName],
      expenseAccountId: [expenseAccountId],
      amount: [amount, [Validators.required, Validators.min(0)]],
    }));
  }

  removeServiceItem(index: number): void { this.serviceItems.removeAt(index); }

  onServiceItemSelected(index: number): void {
    const row = this.serviceItems.at(index);
    const it = this.items().find(i => i.id === row.get('itemId')?.value);
    if (it) {
      row.patchValue({ itemName: it.itemName ?? '' });
    }
  }

  addConsumedAsset(assetId = '', assetName = '', currentValue = 0): void {
    this.consumedAssets.push(this.fb.group({
      assetId: [assetId, Validators.required],
      assetName: [assetName],
      currentValue: [currentValue, [Validators.required, Validators.min(0)]],
    }));
  }

  removeConsumedAsset(index: number): void { this.consumedAssets.removeAt(index); }

  onConsumedAssetSelected(index: number): void {
    const row = this.consumedAssets.at(index);
    const a = this.assets().find(x => x.id === row.get('assetId')?.value);
    if (a) {
      row.patchValue({
        assetName: a.assetName ?? '',
        currentValue: a.valueAfterDepreciation ?? a.totalAssetCost ?? a.purchaseAmount ?? 0,
      });
    }
  }

  save(): void {
    if (this.form.invalid || this.totalRowCount === 0 || this.saving()) return;
    this.saving.set(true);

    const raw = this.form.getRawValue();
    const dto: CreateUpdateAssetCapitalizationDto = {
      companyId: this.companyContext.currentCompanyId() ?? undefined,
      postingDate: raw.postingDate!,
      targetAssetId: raw.targetAssetId!,
      targetAssetName: raw.targetAssetName || undefined,
      stockItems: (raw.stockItems as any[]).map(s => ({
        itemId: s.itemId,
        itemName: s.itemName || '',
        qty: Number(s.qty) || 0,
        rate: Number(s.rate) || 0,
        warehouseId: s.warehouseId || null,
      })),
      serviceItems: (raw.serviceItems as any[]).map(s => ({
        itemId: s.itemId,
        itemName: s.itemName || '',
        amount: Number(s.amount) || 0,
        expenseAccountId: s.expenseAccountId || null,
      })),
      consumedAssets: (raw.consumedAssets as any[]).map(a => ({
        assetId: a.assetId,
        assetName: a.assetName || '',
        currentValue: Number(a.currentValue) || 0,
      })),
    };

    const req$ = this.isEditMode && this.editId
      ? this.service.update(this.editId, dto)
      : this.service.create(dto);

    req$.subscribe({
      next: created => {
        this.saving.set(false);
        this.toaster.success(this.isEditMode ? '::SuccessfullyUpdated' : '::SuccessfullyCreated');
        this.router.navigate(['/assets/capitalizations', created.id]);
      },
      error: (err: any) => {
        this.saving.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      },
    });
  }
}
