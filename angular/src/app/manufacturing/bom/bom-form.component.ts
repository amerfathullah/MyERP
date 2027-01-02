import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ReactiveFormsModule, FormBuilder, FormArray, Validators } from '@angular/forms';
import { Router, ActivatedRoute, RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ManufacturingService } from '../../proxy/controllers/manufacturing.service';
import { ToasterService } from '@abp/ng.theme.shared';
import { CompanyContextService } from '../../shared/services/company-context.service';
import type { ItemDto } from '../../proxy/inventory/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

import { AutoValidationDirective } from '../../shared/directives/auto-validation.directive';
import { SaveShortcutDirective } from '../../shared/directives/save-shortcut.directive';
import { ItemPickerComponent } from '../../shared/components/item-picker/item-picker.component';

@Component({
  selector: 'app-bom-form',
  standalone: true,
  imports: [AutoValidationDirective, SaveShortcutDirective, CommonModule, ReactiveFormsModule, RouterModule, PageModule, LocalizationPipe, ItemPickerComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="(isEditMode ? '::EditBOM' : '::NewBOM') | abpLocalization">
      <form [formGroup]="form" (ngSubmit)="save()" (appSaveShortcut)="save()">
        <div class="card mb-3">
          <div class="card-body">
            <div class="row">
              <div class="col-md-3 mb-3">
                <label class="form-label">{{ '::Item' | abpLocalization }} *</label>
                <app-item-picker formControlName="itemId" [companyId]="form.get('companyId')?.value || null"
                  (itemSelected)="onParentItemSelected($event)"></app-item-picker>
              </div>
              <div class="col-md-3 mb-3">
                <label class="form-label">{{ '::ItemName' | abpLocalization }}</label>
                <input type="text" class="form-control" formControlName="itemName" />
              </div>
              <div class="col-md-2 mb-3">
                <label class="form-label">{{ '::Quantity' | abpLocalization }} *</label>
                <input type="number" class="form-control" formControlName="quantity" min="0.01" step="0.01" />
              </div>
              <div class="col-md-2 mb-3">
                <label class="form-label">{{ '::ProcessLossPercent' | abpLocalization }}</label>
                <input type="number" class="form-control text-end" formControlName="processLossPercentage" min="0" max="99.99" step="0.01" />
                @if (processLossQty > 0) {
                  <div class="form-text">{{ '::ProcessLossQty' | abpLocalization }}: {{ processLossQty | number:'1.0-4' }}</div>
                }
              </div>
              <div class="col-md-2 mb-3">
                <label class="form-label">{{ '::IsActive' | abpLocalization }}</label>
                <div class="form-check mt-2">
                  <input type="checkbox" class="form-check-input" formControlName="isActive" id="bomActive" />
                  <label class="form-check-label" for="bomActive">{{ '::Active' | abpLocalization }}</label>
                </div>
                <div class="form-check mt-1">
                  <input type="checkbox" class="form-check-input" formControlName="isPhantomBom" id="bomPhantom" />
                  <label class="form-check-label" for="bomPhantom">{{ '::IsPhantomBom' | abpLocalization }}</label>
                </div>
              </div>
            </div>
          </div>
        </div>

        <div class="card mb-3">
          <div class="card-header d-flex justify-content-between align-items-center">
            <h6 class="card-title mb-0"><i class="fa fa-list me-2"></i>{{ '::Materials' | abpLocalization }}</h6>
            <button type="button" class="btn btn-sm btn-outline-primary" (click)="addMaterial()">
              <i class="fa fa-plus me-1"></i>{{ '::AddItem' | abpLocalization }}
            </button>
          </div>
          <div class="card-body p-0">
            <table class="table table-sm mb-0">
              <thead>
                <tr>
                  <th class="ps-3">{{ '::Item' | abpLocalization }}</th>
                  <th>{{ '::Description' | abpLocalization }}</th>
                  <th style="width: 90px">{{ '::Uom' | abpLocalization }}</th>
                  <th class="text-end">{{ '::Quantity' | abpLocalization }}</th>
                  <th class="text-end">{{ '::Rate' | abpLocalization }}</th>
                  <th class="text-end">{{ '::Amount' | abpLocalization }}</th>
                  <th class="text-center" style="width: 160px">{{ '::SubAssembly' | abpLocalization }}</th>
                  <th class="pe-3"></th>
                </tr>
              </thead>
              <tbody formArrayName="materials">
                @for (mat of materials.controls; track mat; let i = $index) {
                  <tr [formGroupName]="i">
                    <td class="ps-3">
                      <app-item-picker formControlName="itemId" [companyId]="form.get('companyId')?.value || null"
                        (itemSelected)="onMaterialItemSelected(i, $event)"></app-item-picker>
                    </td>
                    <td><input class="form-control form-control-sm" formControlName="description" /></td>
                    <td><input class="form-control form-control-sm" formControlName="uom" /></td>
                    <td><input type="number" class="form-control form-control-sm text-end" formControlName="qty" min="0.01" step="0.01" /></td>
                    <td><input type="number" class="form-control form-control-sm text-end" formControlName="rate" min="0" step="0.01" /></td>
                    <td class="text-end font-monospace">{{ ($safeNavigationMigration(mat.get('qty')?.value) * $safeNavigationMigration(mat.get('rate')?.value)) | number:'1.2-2' }}</td>
                    <td class="text-center">
                      @if (getSubBomsForItem(mat.get('itemId')?.value).length > 0) {
                        <select class="form-select form-select-sm mb-1" formControlName="subBomId" (change)="onSubBomSelected(i)">
                          <option [ngValue]="null">— {{ '::None' | abpLocalization }} —</option>
                          @for (sb of getSubBomsForItem(mat.get('itemId')?.value); track sb.id) {
                            <option [ngValue]="sb.id">{{ sb.bomNumber || sb.itemName }}</option>
                          }
                        </select>
                      }
                      <div class="form-check form-check-inline form-switch mb-0" [title]="'::SetRateBasedOnSubAssemblyBOM' | abpLocalization">
                        <input class="form-check-input" type="checkbox" formControlName="setRateOfSubAssemblyItemBasedOnBom" id="subRate_{{i}}" />
                        <label class="form-check-label small" for="subRate_{{i}}">{{ '::SetRateBasedOnSubAssemblyBOM' | abpLocalization }}</label>
                      </div>
                    </td>
                    <td class="pe-3"><button type="button" class="btn btn-sm btn-outline-danger" (click)="removeMaterial(i)"><i class="fa fa-trash"></i></button></td>
                  </tr>
                }
              </tbody>
            </table>
          </div>
        </div>

        <!-- Operations Section -->
        <div class="card mb-3">
          <div class="card-header d-flex justify-content-between align-items-center">
            <h6 class="mb-0"><i class="fa fa-gears me-2"></i>{{ '::Operations' | abpLocalization }}</h6>
            <button type="button" class="btn btn-sm btn-outline-primary" (click)="addOperation()">
              <i class="fa fa-plus me-1"></i>{{ '::AddOperation' | abpLocalization }}
            </button>
          </div>
          @if (operations.length > 0) {
          <div class="card-body p-0">
            <table class="table table-sm table-hover mb-0">
              <thead class="table-light">
                <tr>
                  <th style="width:60px">{{ '::Sequence' | abpLocalization }}</th>
                  <th style="min-width:170px">{{ '::Operation' | abpLocalization }}</th>
                  <th style="min-width:150px">{{ '::Workstation' | abpLocalization }}</th>
                  <th>{{ '::Description' | abpLocalization }}</th>
                  <th style="width:100px">{{ '::Time' | abpLocalization }} (min)</th>
                  <th style="width:100px">{{ '::HourRate' | abpLocalization }}</th>
                  <th style="width:90px">{{ '::BatchSize' | abpLocalization }}</th>
                  <th style="width:90px" class="text-center">{{ '::BasedOnBomQty' | abpLocalization }}</th>
                  <th style="width:100px" class="text-end">{{ '::Cost' | abpLocalization }}</th>
                  <th style="width:50px"></th>
                </tr>
              </thead>
              <tbody>
                @for (op of operations.controls; track op; let i = $index) {
                  <tr [formGroup]="$any(op)">
                    <td><input type="number" class="form-control form-control-sm" formControlName="sequenceId" min="1" /></td>
                    <td>
                      <select class="form-select form-select-sm" formControlName="operationId" (change)="onOperationSelected(i)">
                        <option value="">— {{ '::SelectOperation' | abpLocalization }} —</option>
                        @for (masterOp of availableOperations(); track masterOp.id) {
                          <option [value]="masterOp.id">{{ masterOp.name || masterOp.operationCode }}</option>
                        }
                      </select>
                    </td>
                    <td>
                      <select class="form-select form-select-sm" formControlName="workstationId" (change)="onWorkstationSelected(i)">
                        <option [ngValue]="null">— {{ '::None' | abpLocalization }} —</option>
                        @for (ws of availableWorkstations(); track ws.id) {
                          <option [ngValue]="ws.id">{{ ws.name }}</option>
                        }
                      </select>
                    </td>
                    <td><input type="text" class="form-control form-control-sm" formControlName="description" [placeholder]="'::OperationName' | abpLocalization" /></td>
                    <td><input type="number" class="form-control form-control-sm" formControlName="timeInMins" min="0" step="0.5" (change)="recalcOpCost(i)" /></td>
                    <td><input type="number" class="form-control form-control-sm" formControlName="workstationHourRate" min="0" step="1" (change)="recalcOpCost(i)" /></td>
                    <td><input type="number" class="form-control form-control-sm" formControlName="batchSize" min="0" (change)="recalcOpCost(i)" /></td>
                    <td class="text-center">
                      <input type="checkbox" class="form-check-input" formControlName="setCostBasedOnBomQty" (change)="recalcOpCost(i)" />
                    </td>
                    <td class="text-end font-monospace">{{ getOpCost(i) | number:'1.2-2' }}</td>
                    <td><button type="button" class="btn btn-sm btn-outline-danger" (click)="removeOperation(i)"><i class="fa fa-trash"></i></button></td>
                  </tr>
                }
              </tbody>
            </table>
          </div>
          }
        </div>

        @if (operations.length === 0 && !form.get('isPhantomBom')?.value) {
          <div class="card mb-3">
            <div class="card-header">
              <h6 class="mb-0"><i class="fa fa-calculator me-2"></i>{{ '::FinishedGoodsBasedOperatingCost' | abpLocalization }}</h6>
            </div>
            <div class="card-body">
              <div class="row align-items-center">
                <div class="col-md-5">
                  <div class="form-check">
                    <input type="checkbox" class="form-check-input" formControlName="fgBasedOperatingCost" id="fgBasedOpCost" />
                    <label class="form-check-label" for="fgBasedOpCost">{{ '::FinishedGoodsBasedOperatingCost' | abpLocalization }}</label>
                  </div>
                </div>
                @if (form.get('fgBasedOperatingCost')?.value) {
                  <div class="col-md-4">
                    <label class="form-label">{{ '::OperatingCostPerBomQuantity' | abpLocalization }}</label>
                    <input type="number" class="form-control form-control-sm text-end" formControlName="operatingCostPerBomQuantity" min="0" step="0.01" />
                  </div>
                }
              </div>
            </div>
          </div>
        }

        <!-- Secondary Items Section (Co-Products, By-Products, Scrap) -->
        <div class="card mb-3">
          <div class="card-header d-flex justify-content-between align-items-center">
            <h6 class="mb-0"><i class="fas fa-recycle me-2"></i>{{ '::SecondaryItems' | abpLocalization }}</h6>
            <button type="button" class="btn btn-sm btn-outline-primary" (click)="addSecondaryItem()">
              <i class="fa fa-plus me-1"></i>{{ '::AddSecondaryItem' | abpLocalization }}
            </button>
          </div>
          @if (secondaryItems.length > 0) {
          @if (hasMixedSecondaryValuationTypes) {
          <div class="alert alert-warning py-2 px-3 m-2 mb-0 small" role="alert">
            <i class="fa fa-exclamation-triangle me-1"></i>{{ '::BomMixedSecondaryValuationTypes' | abpLocalization }}
          </div>
          }
          <div class="card-body p-0">
            <table class="table table-sm table-hover mb-0">
              <thead class="table-light">
                <tr>
                  <th class="ps-3" style="min-width: 200px">{{ '::Item' | abpLocalization }}</th>
                  <th style="width: 140px">{{ '::Type' | abpLocalization }}</th>
                  <th style="width: 200px">{{ '::ValuationType' | abpLocalization }}</th>
                  <th style="width: 100px" class="text-end">{{ '::Quantity' | abpLocalization }}</th>
                  <th style="width: 110px" class="text-end">{{ '::CostAllocation' | abpLocalization }} %</th>
                  <th style="width: 100px" class="text-end">{{ '::Rate' | abpLocalization }}</th>
                  <th style="width: 100px" class="text-end">{{ '::Cost' | abpLocalization }}</th>
                  <th style="width: 50px" class="pe-3"></th>
                </tr>
              </thead>
              <tbody formArrayName="secondaryItems">
                @for (si of secondaryItems.controls; track si; let i = $index) {
                  <tr [formGroupName]="i">
                    <td class="ps-3">
                      <app-item-picker formControlName="itemId" [companyId]="form.get('companyId')?.value || null"
                        (itemSelected)="onSecondaryItemSelected(i, $event)"></app-item-picker>
                    </td>
                    <td>
                      <select class="form-select form-select-sm" formControlName="secondaryItemType">
                        <option [ngValue]="0">{{ '::CoProduct' | abpLocalization }}</option>
                        <option [ngValue]="1">{{ '::ByProduct' | abpLocalization }}</option>
                        <option [ngValue]="2">{{ '::Scrap' | abpLocalization }}</option>
                      </select>
                    </td>
                    <td>
                      <select class="form-select form-select-sm" formControlName="valuationType" (change)="onSecondaryValuationTypeChange(i)">
                        <option [ngValue]="0">{{ '::ValuationRate' | abpLocalization }}</option>
                        <option [ngValue]="1">{{ '::PercentageOfComponentCost' | abpLocalization }}</option>
                        <option [ngValue]="2">{{ '::Manual' | abpLocalization }}</option>
                      </select>
                    </td>
                    <td><input type="number" class="form-control form-control-sm text-end" formControlName="quantity" min="0.01" step="0.01" /></td>
                    <td>
                      <input type="number" class="form-control form-control-sm text-end" formControlName="costAllocationPercentage" min="0" max="100" step="0.1"
                        [readonly]="si.get('valuationType')?.value !== 1" />
                    </td>
                    <td><input type="number" class="form-control form-control-sm text-end" formControlName="rate" min="0" step="0.01" [readonly]="si.get('valuationType')?.value !== 2" /></td>
                    <td class="text-end font-monospace">{{ getSecondaryItemCost(i) | number:'1.2-2' }}</td>
                    <td class="pe-3"><button type="button" class="btn btn-sm btn-outline-danger" (click)="removeSecondaryItem(i)"><i class="fa fa-trash"></i></button></td>
                  </tr>
                }
              </tbody>
            </table>
          </div>
          }
        </div>

        <div class="d-flex justify-content-between align-items-center mb-3">
          <div class="fw-bold">{{ '::TotalCost' | abpLocalization }}: {{ totalCost | number:'1.2-2' }}
            <span class="text-muted ms-2">({{ '::Material' | abpLocalization }}: {{ materialCost | number:'1.2-2' }} + {{ '::Operations' | abpLocalization }}: {{ operatingCost | number:'1.2-2' }}@if (secondaryItems.length > 0) { - {{ '::SecondaryItems' | abpLocalization }}: {{ secondaryItemsCost | number:'1.2-2' }} })</span>
          </div>
          <div class="d-flex gap-2">
            <button type="button" class="btn btn-outline-secondary" routerLink="/manufacturing/bom"><i class="fa fa-times me-1"></i>{{ '::Cancel' | abpLocalization }}</button>
            <button type="submit" class="btn btn-primary"><i class="fa fa-save me-1"></i>{{ '::Save' | abpLocalization }}</button>
          </div>
        </div>
      </form>
    </abp-page>
  `,
})
export class BomFormComponent implements OnInit {
  private fb = inject(FormBuilder);
  private router = inject(Router);
  private route = inject(ActivatedRoute);
  private manufacturingService = inject(ManufacturingService);
  private toaster = inject(ToasterService);
  private companyContext = inject(CompanyContextService);

  isEditMode = false;
  entityId: string | null = null;
  availableOperations = signal<any[]>([]);
  availableWorkstations = signal<any[]>([]);
  availableSubBoms = signal<any[]>([]);

  form = this.fb.group({
    companyId: ['', Validators.required],
    itemId: ['', Validators.required],
    itemName: [''],
    quantity: [1, [Validators.required, Validators.min(0.01)]],
    processLossPercentage: [0, [Validators.min(0), Validators.max(99.99)]],
    isActive: [true],
    isPhantomBom: [false],
    fgBasedOperatingCost: [false],
    operatingCostPerBomQuantity: [0, [Validators.min(0)]],
    targetWarehouseId: [null as string | null],
    materials: this.fb.array([]),
    operations: this.fb.array([]),
    secondaryItems: this.fb.array([]),
  });

  get materials(): FormArray { return this.form.get('materials') as FormArray; }
  get operations(): FormArray { return this.form.get('operations') as FormArray; }
  get secondaryItems(): FormArray { return this.form.get('secondaryItems') as FormArray; }

  /**
   * Per ERPNext PR #73026: secondary items cannot mix % of Component Cost (1) with
   * Valuation Rate (0) or Manual (2).
   */
  get hasMixedSecondaryValuationTypes(): boolean {
    const types = new Set(
      this.secondaryItems.controls.map(c => Number(c.get('valuationType')?.value ?? 0))
    );
    return types.has(1) && (types.has(0) || types.has(2));
  }

  get materialCost(): number {
    return this.materials.controls.reduce((sum, c) =>
      sum + (c.get('qty')?.value ?? 0) * (c.get('rate')?.value ?? 0), 0);
  }

  get operatingCost(): number {
    if (this.operations.length > 0) {
      // Per ERPNext commits f406f6e2b8, e7be233789, 22d504f5b6: sum unrounded operation costs
      return this.operations.controls.reduce((sum, _, i) => sum + this.getUnroundedOpCost(i), 0);
    }
    if (this.form.get('fgBasedOperatingCost')?.value && !this.form.get('isPhantomBom')?.value) {
      return (Number(this.form.get('quantity')?.value ?? 0)) * (Number(this.form.get('operatingCostPerBomQuantity')?.value ?? 0));
    }
    return 0;
  }

  private round2(value: number): number {
    return Math.round((value + Number.EPSILON) * 100) / 100;
  }

  get secondaryItemsOwnCost(): number {
    return this.secondaryItems.controls.reduce((sum, c) => {
      const valType = Number(c.get('valuationType')?.value ?? 0);
      if (valType === 0 || valType === 2) {
        const qty = Number(c.get('quantity')?.value ?? 0);
        const rate = Number(c.get('rate')?.value ?? 0);
        return sum + this.round2(qty * rate);
      }
      return sum;
    }, 0);
  }

  /**
   * Live secondary item cost per ERPNext calculate_secondary_items_cost (commits eedfa8fda4 & a636da6cdd):
   * ValuationRate (0) and Manual (2) rows use rounded qty * rate; PercentageOfComponentCost (1) rows
   * split (raw material cost - own cost) by their allocation percentage.
   */
  getSecondaryItemCost(index: number): number {
    const row = this.secondaryItems.at(index);
    if (!row) return 0;
    const valType = Number(row.get('valuationType')?.value ?? 0);
    if (valType === 0 || valType === 2) {
      const qty = Number(row.get('quantity')?.value ?? 0);
      const rate = Number(row.get('rate')?.value ?? 0);
      return this.round2(qty * rate);
    }
    const allocationBasis = Math.max(0, this.materialCost - this.secondaryItemsOwnCost);
    const pct = Number(row.get('costAllocationPercentage')?.value ?? 0);
    return this.round2((allocationBasis * pct) / 100);
  }

  get secondaryItemsCost(): number {
    return this.secondaryItems.controls.reduce((sum, _, i) => sum + this.getSecondaryItemCost(i), 0);
  }

  /**
   * Computes base-currency cost of a secondary item row (ValuationRate, Manual, or PercentageOfComponentCost).
   * Per ERPNext commit a636da6cdd: sets base_cost = flt(row.cost * conversion_rate, cost_precision) on every row.
   */
  getSecondaryItemBaseCost(index: number, conversionRate = 1): number {
    const rate = conversionRate > 0 ? conversionRate : 1;
    return this.round2(this.getSecondaryItemCost(index) * rate);
  }

  getBaseSecondaryItemsCost(conversionRate = 1): number {
    return this.secondaryItems.controls.reduce(
      (sum, _, i) => sum + this.getSecondaryItemBaseCost(i, conversionRate),
      0,
    );
  }

  get totalCost(): number { return this.materialCost + this.operatingCost - this.secondaryItemsCost; }

  /** Process loss quantity derived from percentage; resets cleanly to 0 when cleared (PR #67407). */
  get processLossQty(): number {
    const qty = Number(this.form.get('quantity')?.value ?? 0);
    const pct = Number(this.form.get('processLossPercentage')?.value ?? 0);
    if (!pct || pct <= 0 || qty <= 0) return 0;
    return Math.round(((qty * pct) / 100 + Number.EPSILON) * 10000) / 10000;
  }

  get goodQuantity(): number {
    const qty = Number(this.form.get('quantity')?.value ?? 0);
    const good = qty - this.processLossQty;
    return good > 0 ? good : (qty > 0 ? qty : 1);
  }

  ngOnInit(): void {
    // Auto-fill company from context
    const cid = this.companyContext.currentCompanyId();
    if (cid) this.form.patchValue({ companyId: cid });

    this.manufacturingService.getOperationList?.({ skipCount: 0, maxResultCount: 200 } as any)?.subscribe({
      next: (r: any) => this.availableOperations.set(r?.items ?? []),
    });
    this.manufacturingService.getWorkstationList?.({ companyId: cid || undefined, skipCount: 0, maxResultCount: 200 } as any)?.subscribe({
      next: (r: any) => this.availableWorkstations.set(r?.items ?? []),
    });
    this.manufacturingService.getBomList?.({ companyId: cid || undefined, skipCount: 0, maxResultCount: 500 } as any)?.subscribe({
      next: (r: any) => this.availableSubBoms.set((r?.items ?? []).filter((b: any) => b.isActive !== false)),
    });

    this.entityId = this.route.snapshot.paramMap.get('id');
    this.isEditMode = !!this.entityId;
    if (this.isEditMode) {
      this.manufacturingService.getBom(this.entityId!).subscribe(bom => {
        this.form.patchValue({
          itemId: bom.itemId,
          itemName: bom.itemName,
          quantity: bom.quantity,
          processLossPercentage: bom.processLossPercentage ?? 0,
          isActive: bom.isActive,
          isPhantomBom: bom.isPhantomBom ?? false,
          fgBasedOperatingCost: bom.fgBasedOperatingCost ?? false,
          operatingCostPerBomQuantity: bom.operatingCostPerBomQuantity ?? 0,
        });
        (bom.items ?? []).forEach((item: any) => this.addMaterial(item));
        (bom.operations ?? []).forEach((op: any) => this.addOperation(op));
        (bom.secondaryItems ?? []).forEach((si: any) => this.addSecondaryItem(si));
      });
    }
  }

  onParentItemSelected(item: ItemDto | null): void {
    if (item && !this.form.get('itemName')?.value) {
      this.form.patchValue({ itemName: item.itemName ?? item.itemCode ?? '' });
    }
  }

  onMaterialItemSelected(index: number, item: ItemDto | null): void {
    if (!item) return;
    const row = this.materials.at(index);
    const parentItemId = this.form.get('itemId')?.value;
    // Per ERPNext PR #70687 (bom.js): previous item's UOM, conversion factor, and sub-BOM
    // do not apply when the row's item changes — reset them cleanly to the new item's defaults.
    const patch: Record<string, unknown> = {
      description: item.itemName ?? item.itemCode ?? '',
      uom: item.uom || 'Unit',
      conversionFactor: 1,
      subBomId: null,
    };
    if (parentItemId && item.id && item.id === parentItemId) {
      patch['doNotExplode'] = true;
    }
    row.patchValue(patch);
  }

  addMaterial(item?: any): void {
    this.materials.push(this.fb.group({
      itemId: [item?.itemId ?? '', Validators.required],
      description: [item?.itemName ?? ''],
      uom: [item?.uom ?? 'Unit'],
      conversionFactor: [item?.conversionFactor ?? 1, [Validators.min(0.0001)]],
      qty: [item?.quantity ?? 1, [Validators.required, Validators.min(0.01)]],
      rate: [item?.rate ?? 0, [Validators.required, Validators.min(0)]],
      subBomId: [item?.subBomId ?? null],
      setRateOfSubAssemblyItemBasedOnBom: [item?.setRateOfSubAssemblyItemBasedOnBom ?? true],
      doNotExplode: [item?.doNotExplode ?? false],
    }));
  }

  removeMaterial(index: number): void { this.materials.removeAt(index); }

  addOperation(op?: any): void {
    const nextSeq = this.operations.length > 0
      ? Math.max(...this.operations.controls.map(c => c.get('sequenceId')?.value ?? 0)) + 10
      : 10;
    const defaultTargetWh = this.form.get('targetWarehouseId')?.value ?? null;
    this.operations.push(this.fb.group({
      operationId: [op?.operationId ?? ''],
      workstationId: [op?.workstationId ?? null],
      sequenceId: [op?.sequenceId ?? nextSeq, [Validators.required, Validators.min(1)]],
      description: [op?.description ?? ''],
      timeInMins: [op?.timeInMins ?? 0, [Validators.required, Validators.min(0)]],
      workstationHourRate: [op?.workstationHourRate ?? 0, Validators.min(0)],
      batchSize: [op?.batchSize ?? 0],
      fixedTime: [op?.fixedTime ?? 0],
      isSubcontracted: [op?.isSubcontracted ?? false],
      setCostBasedOnBomQty: [op?.setCostBasedOnBomQty ?? false],
      targetWarehouseId: [op?.targetWarehouseId ?? defaultTargetWh],
    }));
  }

  getSubBomsForItem(itemId: string | null | undefined): any[] {
    if (!itemId) return [];
    return this.availableSubBoms().filter(b => b.itemId === itemId && b.id !== this.entityId);
  }

  onSubBomSelected(index: number): void {
    const row = this.materials.at(index);
    if (!row) return;
    const subBomId = row.get('subBomId')?.value;
    if (!subBomId || !row.get('setRateOfSubAssemblyItemBasedOnBom')?.value) return;
    const sb = this.availableSubBoms().find(b => b.id === subBomId);
    if (!sb) return;
    const conv = Number(row.get('conversionFactor')?.value ?? 1);
    const rate = this.resolveSubAssemblyRateFromBom(sb.totalCost ?? 0, sb.quantity ?? 1, conv);
    row.patchValue({ rate });
  }

  onOperationSelected(index: number): void {
    const row = this.operations.at(index);
    if (!row) return;
    const opId = row.get('operationId')?.value;
    const master = this.availableOperations().find(o => o.id === opId);
    if (!master) return;
    const patch: Record<string, unknown> = {};
    if (!row.get('description')?.value) {
      patch['description'] = master.name || master.description || '';
    }
    if (master.defaultWorkstationId && !row.get('workstationId')?.value) {
      patch['workstationId'] = master.defaultWorkstationId;
      const ws = this.availableWorkstations().find(w => w.id === master.defaultWorkstationId);
      if (ws?.hourRate > 0 && !row.get('workstationHourRate')?.value) {
        patch['workstationHourRate'] = ws.hourRate;
      }
    }
    if (Object.keys(patch).length > 0) row.patchValue(patch);
  }

  onWorkstationSelected(index: number): void {
    const row = this.operations.at(index);
    if (!row) return;
    const wsId = row.get('workstationId')?.value;
    const ws = this.availableWorkstations().find(w => w.id === wsId);
    if (ws && (ws.hourRate ?? 0) > 0) {
      row.patchValue({ workstationHourRate: ws.hourRate });
    }
  }

  /**
   * Fills or clears operation target warehouses when BOM default target warehouse changes
   * (per ERPNext commits aba50eb01d and 46c37b5eef).
   */
  onDefaultTargetWarehouseChange(warehouseId: string | null): void {
    const normalized = warehouseId || null;
    this.form.patchValue({ targetWarehouseId: normalized });
    this.operations.controls.forEach(op => {
      op.patchValue({ targetWarehouseId: normalized });
    });
  }

  removeOperation(index: number): void { this.operations.removeAt(index); }

  addSecondaryItem(si?: any): void {
    this.secondaryItems.push(this.fb.group({
      itemId: [si?.itemId ?? '', Validators.required],
      itemName: [si?.itemName ?? ''],
      secondaryItemType: [si?.secondaryItemType ?? 0, Validators.required],
      valuationType: [si?.valuationType ?? 0, Validators.required],
      quantity: [si?.quantity ?? 1, [Validators.required, Validators.min(0.01)]],
      costAllocationPercentage: [si?.costAllocationPercentage ?? 0, [Validators.min(0), Validators.max(100)]],
      rate: [si?.rate ?? 0, [Validators.min(0)]],
      processLossPercentage: [si?.processLossPercentage ?? 0, [Validators.min(0), Validators.max(99.99)]],
      stockUom: [si?.stockUom ?? 'Unit'],
      warehouseId: [si?.warehouseId ?? null],
    }));
  }

  removeSecondaryItem(index: number): void {
    this.secondaryItems.removeAt(index);
  }

  onSecondaryValuationTypeChange(index: number): void {
    const row = this.secondaryItems.at(index);
    const valType = Number(row.get('valuationType')?.value);
    // Per ERPNext PR #59021 / bom.js: cost allocation % only applies to PercentageOfComponentCost (1)
    if (valType !== 1) {
      row.patchValue({ costAllocationPercentage: 0 });
    }
  }

  onSecondaryItemSelected(index: number, item: ItemDto | null): void {
    if (!item) return;
    const row = this.secondaryItems.at(index);
    row.patchValue({
      itemName: item.itemName ?? item.itemCode ?? '',
      stockUom: item.uom ?? 'Unit',
      rate: item.standardBuyingPrice ?? 0,
    });
  }

  getOpCostPerUnit(index: number): number {
    const op = this.operations.at(index);
    if (!op) return 0;
    const time = Number(op.get('timeInMins')?.value ?? 0);
    const rate = Number(op.get('workstationHourRate')?.value ?? 0);
    const batchSize = Number(op.get('batchSize')?.value ?? 0);
    const rawRowCost = (time / 60) * rate;
    return rawRowCost / (batchSize > 0 ? batchSize : 1);
  }

  getUnroundedOpCost(index: number): number {
    const op = this.operations.at(index);
    if (!op) return 0;
    const time = Number(op.get('timeInMins')?.value ?? 0);
    const rate = Number(op.get('workstationHourRate')?.value ?? 0);
    const rawRowCost = (time / 60) * rate;
    if (op.get('setCostBasedOnBomQty')?.value) {
      const bomQty = Number(this.form.get('quantity')?.value ?? 1);
      return this.getOpCostPerUnit(index) * bomQty;
    }
    return rawRowCost;
  }

  getOpCost(index: number): number {
    return this.getUnroundedOpCost(index);
  }

  recalcOpCost(_index: number): void { /* Triggers template re-render via getter */ }

  /**
   * Resolves a sub-assembly item's rate from its sub-BOM cost scaled by the row's UOM conversionFactor
   * (per ERPNext commit 42a3a8342d).
   */
  resolveSubAssemblyRateFromBom(subBomTotalCost: number, subBomQty: number, rowConversionFactor = 1): number {
    if (subBomQty <= 0) return 0;
    const factor = rowConversionFactor > 0 ? rowConversionFactor : 1;
    return this.round2((subBomTotalCost / subBomQty) * factor);
  }

  /**
   * Ensures fgBasedOperatingCost and operations are mutually exclusive on the form
   * (per ERPNext commit 98fc122a1f).
   */
  syncOperationConfigurationFlags(): void {
    if (this.operations.length > 0 || this.form.get('isPhantomBom')?.value) {
      this.form.patchValue({ fgBasedOperatingCost: false, operatingCostPerBomQuantity: 0 });
    }
  }

  save(): void {
    if (this.form.invalid) { this.form.markAllAsTouched(); return; }
    if (this.hasMixedSecondaryValuationTypes) {
      this.toaster.error('::BomMixedSecondaryValuationTypes');
      return;
    }
    const raw = this.form.getRawValue();
    const payload = {
      ...raw,
      processLossPercentage: Number(raw.processLossPercentage ?? 0),
      withOperations: this.operations.length > 0,
      isPhantomBom: !!raw.isPhantomBom,
      fgBasedOperatingCost: this.operations.length === 0 && !raw.isPhantomBom ? !!raw.fgBasedOperatingCost : false,
      operatingCostPerBomQuantity: Number(raw.operatingCostPerBomQuantity ?? 0),
      // Map BOM material 'qty'→'quantity' and 'description'→'itemName' to match CreateBomItemDto
      items: this.materials.controls.map(c => {
        const v = c.getRawValue();
        return {
          itemId: v.itemId,
          itemName: v.description || '',
          quantity: v.qty ?? 0,
          rate: v.rate ?? 0,
          uom: v.uom || 'Unit',
          subBomId: v.subBomId || null,
          setRateOfSubAssemblyItemBasedOnBom: v.setRateOfSubAssemblyItemBasedOnBom ?? true,
          doNotExplode: v.doNotExplode ?? false,
        };
      }),
      operations: this.operations.controls.map(c => c.getRawValue()),
      secondaryItems: this.secondaryItems.controls.map(c => {
        const v = c.getRawValue();
        const valType = Number(v.valuationType ?? 0);
        return {
          itemId: v.itemId,
          itemName: v.itemName || '',
          secondaryItemType: Number(v.secondaryItemType ?? 0),
          valuationType: valType,
          quantity: Number(v.quantity ?? 1),
          rate: Number(v.rate ?? 0),
          costAllocationPercentage: valType === 1 ? Number(v.costAllocationPercentage ?? 0) : 0,
          processLossPercentage: Number(v.processLossPercentage ?? 0),
          stockUom: v.stockUom || 'Unit',
          warehouseId: v.warehouseId || null,
        };
      }),
    };
    const req = this.isEditMode
      ? this.manufacturingService.updateBom(this.entityId!, payload as any)
      : this.manufacturingService.createBom(payload as any);
    req.subscribe({
      next: () => { this.form.markAsPristine(); this.toaster.success('::SuccessfullySaved'); this.router.navigate(['/manufacturing/bom']); },
      error: (err: any) => this.toaster.error(
        extractAbpErrorMessage(err, '::SaveFailed')),
    });
  }

  hasUnsavedChanges(): boolean { return this.form.dirty; }
}
