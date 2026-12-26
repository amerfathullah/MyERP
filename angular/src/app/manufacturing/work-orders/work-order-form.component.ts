import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ReactiveFormsModule, FormBuilder, Validators } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { LocalizationPipe } from '@abp/ng.core';
import { PageModule } from '@abp/ng.components/page';
import { ToasterService } from '@abp/ng.theme.shared';
import { ManufacturingService } from '../../proxy/controllers/manufacturing.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { WarehouseService } from '../../proxy/inventory/warehouse.service';
import { CompanyService } from '../../proxy/core/company.service';
import type { CreateWorkOrderDto } from '../../proxy/manufacturing/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';
import { todayLocalDate } from '../../shared/utils/date-defaults.util';

import { AutoValidationDirective } from '../../shared/directives/auto-validation.directive';
import { SaveShortcutDirective } from '../../shared/directives/save-shortcut.directive';

@Component({
  selector: 'app-work-order-form',
  standalone: true,
  imports: [AutoValidationDirective, SaveShortcutDirective, CommonModule, ReactiveFormsModule, LocalizationPipe, PageModule],
  templateUrl: './work-order-form.component.html',
  changeDetection: ChangeDetectionStrategy.Eager,
  styleUrls: ['./work-order-form.component.scss'],
})
export class WorkOrderFormComponent implements OnInit {
  private fb = inject(FormBuilder);
  private router = inject(Router);
  private route = inject(ActivatedRoute);
  private service = inject(ManufacturingService);
  private toaster = inject(ToasterService);
  private companyContext = inject(CompanyContextService);
  private itemService = inject(ItemService);
  private warehouseService = inject(WarehouseService);
  private companyService = inject(CompanyService);

  items = signal<any[]>([]);
  boms = signal<any[]>([]);
  bomMaterials = signal<any[]>([]);
  warehouses = signal<any[]>([]);
  private allWarehouses: any[] = [];
  entityId: string | null = null;
  isEditMode = false;

  form = this.fb.group({
    companyId: ['', Validators.required],
    itemId: ['', Validators.required],
    bomId: ['', Validators.required],
    quantity: [1, [Validators.required, Validators.min(1)]],
    batchSize: [0, [Validators.min(0)]],
    salesOrderId: [''],
    sourceWarehouseId: [''],
    wipWarehouseId: [''],
    fgWarehouseId: [''],
    plannedStartDate: [todayLocalDate()],
    plannedEndDate: [''],
    notes: [''],
  });

  private applyCompanyWarehouseFilter(): void {
    const companyId = this.form?.get('companyId')?.value || this.companyContext?.currentCompanyId?.() || '';
    if (!companyId) {
      this.warehouses.set(this.allWarehouses);
      return;
    }
    this.warehouses.set(this.allWarehouses.filter((w: any) => !w.companyId || w.companyId === companyId));
  }

  private loadWarehouses(companyId?: string | null): void {
    const cid = companyId || this.form?.get('companyId')?.value || this.companyContext?.currentCompanyId?.() || undefined;
    this.warehouseService.getList({ companyId: cid, skipCount: 0, maxResultCount: 500, sorting: 'name asc' } as any)
      .subscribe(res => {
        this.allWarehouses = (res.items ?? []).filter((w: any) => !w.isGroup);
        this.applyCompanyWarehouseFilter();
      });
  }

  private loadItems(companyId?: string | null): void {
    const cid = companyId || this.form?.get('companyId')?.value || this.companyContext?.currentCompanyId?.() || undefined;
    this.itemService.getList({ companyId: cid, skipCount: 0, maxResultCount: 500, sorting: 'itemCode asc' } as any)
      .subscribe(res => this.items.set(res.items ?? []));
  }

  private loadBoms(companyId?: string | null): void {
    const cid = companyId || this.form?.get('companyId')?.value || this.companyContext?.currentCompanyId?.() || undefined;
    this.service.getBomList({ companyId: cid, skipCount: 0, maxResultCount: 500, sorting: '' } as any)
      .subscribe(res => {
        this.boms.set(res.items ?? []);
        if (this.form.get('bomId')?.value && this.bomMaterials().length === 0) {
          this.onBomChanged(this.isEditMode);
        }
      });
  }

  ngOnInit(): void {
    this.entityId = this.route.snapshot.paramMap.get('id');
    this.isEditMode = !!this.entityId;

    // Load items scoped to current work order company
    this.loadItems(this.form.get('companyId')?.value);

    // Load BOMs scoped to current work order company (filtered client-side when item changes)
    this.loadBoms(this.form.get('companyId')?.value);

    // Load non-group warehouses scoped to current work order company (PR #70992)
    this.loadWarehouses(this.form.get('companyId')?.value);
    this.form.get('companyId')?.valueChanges.subscribe((companyId) => {
      this.loadItems(companyId);
      this.loadWarehouses(companyId);
      this.loadBoms(companyId);
    });

    if (this.isEditMode && this.entityId) {
      this.service.getWorkOrder(this.entityId).subscribe({
        next: (wo: any) => {
          this.form.patchValue({
            companyId: wo.companyId ?? '',
            itemId: wo.itemId ?? '',
            bomId: wo.bomId ?? '',
            quantity: wo.quantity ?? 1,
            batchSize: wo.batchSize ?? 0,
            salesOrderId: wo.salesOrderId ?? '',
            sourceWarehouseId: wo.sourceWarehouseId ?? '',
            wipWarehouseId: wo.wipWarehouseId ?? '',
            fgWarehouseId: wo.fgWarehouseId ?? '',
            plannedStartDate: wo.plannedStartDate ? String(wo.plannedStartDate).split('T')[0] : '',
            plannedEndDate: wo.plannedEndDate ? String(wo.plannedEndDate).split('T')[0] : '',
            notes: wo.notes ?? '',
          });
          if (wo.requiredItems?.length) {
            this.bomMaterials.set(wo.requiredItems);
          } else if (wo.bomId) {
            this.onBomChanged(true);
          }
          this.form.markAsPristine();
        },
        error: (err) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
      return;
    }

    // Pre-fill from query params (when navigating from SO or BOM "Make Work Order")
    const params = this.route.snapshot.queryParams;
    if (params['salesOrderId']) {
      this.form.patchValue({ salesOrderId: params['salesOrderId'] });
    }
    if (params['companyId']) {
      this.form.patchValue({ companyId: params['companyId'] });
    }
    if (params['itemId']) {
      this.form.patchValue({ itemId: params['itemId'] });
    }
    if (params['bomId']) {
      this.form.patchValue({ bomId: params['bomId'] });
    }
    if (params['fgWarehouseId']) {
      this.form.patchValue({ fgWarehouseId: params['fgWarehouseId'] });
    }
    if (params['wipWarehouseId']) {
      this.form.patchValue({ wipWarehouseId: params['wipWarehouseId'] });
    }
    // Fallback: auto-fill from company context if not set from query params
    if (!this.form.get('companyId')?.value) {
      const cid = this.companyContext.currentCompanyId();
      if (cid) this.form.patchValue({ companyId: cid });
    }

    // Per ERPNext PR #63992: populate default WIP warehouse even when FG warehouse is already set
    this.setDefaultWarehouses();
  }

  get filteredBoms(): any[] {
    const selectedItemId = this.form.get('itemId')?.value;
    if (!selectedItemId) return this.boms();
    return this.boms().filter((b: any) => b.itemId === selectedItemId);
  }

  onCompanyChanged(): void {
    this.setDefaultWarehouses();
  }

  setDefaultWarehouses(): void {
    const companyId = this.form.get('companyId')?.value;
    // Guard: avoid TypeError on new Work Order when company is not set (PR #58969 / commit d82c35aae9)
    if (!companyId) return;

    if (!this.form.get('wipWarehouseId')?.value || !this.form.get('fgWarehouseId')?.value) {
      this.companyService.get(companyId).subscribe({
        next: (company) => {
          if (this.form.get('companyId')?.value !== companyId) return;
          const patch: any = {};
          if (!this.form.get('wipWarehouseId')?.value && company.defaultWipWarehouseId) {
            patch.wipWarehouseId = company.defaultWipWarehouseId;
          }
          if (!this.form.get('fgWarehouseId')?.value && company.defaultFgWarehouseId) {
            patch.fgWarehouseId = company.defaultFgWarehouseId;
          }
          if (Object.keys(patch).length > 0) {
            this.form.patchValue(patch);
          }
        },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'))
      });
    }
  }

  onItemChanged(): void {
    // Reset BOM and materials when item changes
    this.form.patchValue({ bomId: '' });
    this.bomMaterials.set([]);
  }

  onBomChanged(preserveExistingSourceWarehouse = false): void {
    const bomId = this.form.get('bomId')?.value;
    if (!bomId) {
      this.bomMaterials.set([]);
      if (!preserveExistingSourceWarehouse) {
        this.form.patchValue({ sourceWarehouseId: '' });
      }
      return;
    }
    const applyBomSourceWarehouse = (bomSourceWh: string | null | undefined): void => {
      // Per ERPNext commit f1985456cc: switching to a new BOM brings its own default source warehouse
      // (clearing any stale source warehouse from the previous BOM); edit-mode initial load preserves saved value.
      if (!preserveExistingSourceWarehouse) {
        this.form.patchValue({ sourceWarehouseId: bomSourceWh ?? '' });
      } else if (!this.form.get('sourceWarehouseId')?.value && bomSourceWh) {
        this.form.patchValue({ sourceWarehouseId: bomSourceWh });
      }
    };
    // Load the selected BOM's items from the boms list (already fetched with items via AutoInclude)
    const bom = this.boms().find((b: any) => b.id === bomId);
    if (bom?.items?.length) {
      this.bomMaterials.set(bom.items);
      applyBomSourceWarehouse(bom.sourceWarehouseId);
    } else {
      // Fallback: fetch BOM detail for items
      this.service.getBom(bomId).subscribe({
        next: (detail: any) => {
          this.bomMaterials.set(detail.items ?? []);
          applyBomSourceWarehouse(detail.sourceWarehouseId);
        },
        error: (err: any) => { this.bomMaterials.set([]); this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')); },
      });
    }
  }

  save(): void {
    if (this.form.invalid) {
      this.form.markAllAsTouched();
      return;
    }
    const raw = this.form.getRawValue();
    const dto: CreateWorkOrderDto = {
      ...raw,
      salesOrderId: raw.salesOrderId || undefined,
      sourceWarehouseId: raw.sourceWarehouseId || undefined,
      wipWarehouseId: raw.wipWarehouseId || undefined,
      fgWarehouseId: raw.fgWarehouseId || undefined,
      plannedEndDate: raw.plannedEndDate || undefined,
      notes: raw.notes || undefined,
    } as any;
    if (this.isEditMode && this.entityId) {
      this.service.updateWorkOrder(this.entityId, dto).subscribe({
        next: () => {
          this.form.markAsPristine();
          this.toaster.success('::SuccessfullyUpdated');
          this.router.navigate(['/manufacturing/work-orders', this.entityId]);
        },
        error: (err) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
      return;
    }
    this.service.createWorkOrder(dto).subscribe({
      next: () => {
        this.form.markAsPristine();
        this.toaster.success('::SuccessfullyCreated');
        this.router.navigate(['/manufacturing/work-orders']);
      },
      error: (err) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToCreate')),
    });
  }

  cancel(): void {
    if (this.isEditMode && this.entityId) {
      this.router.navigate(['/manufacturing/work-orders', this.entityId]);
      return;
    }
    this.router.navigate(['/manufacturing/work-orders']);
  }

  hasUnsavedChanges(): boolean { return this.form.dirty; }
}
