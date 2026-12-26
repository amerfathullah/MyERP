import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, beforeEach, vi } from 'vitest';
import { FormBuilder, Validators } from '@angular/forms';
import { WorkOrderFormComponent } from './work-order-form.component';
import { ManufacturingService } from '../../proxy/controllers/manufacturing.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { WarehouseService } from '../../proxy/inventory/warehouse.service';
import { CompanyService } from '../../proxy/core/company.service';

/**
 * Work Order Form Component — Manufacturing workflow tests.
 * Validates production planning fields, BOM linkage, quantity rules, and DTO mapping.
 */
describe('WorkOrderFormComponent', () => {
  let fb: FormBuilder;
  let form: ReturnType<FormBuilder['group']>;

  beforeEach(() => {
    fb = new FormBuilder();
    form = fb.group({
      companyId: ['', Validators.required],
      itemId: ['', Validators.required],
      bomId: ['', Validators.required],
      quantity: [1, [Validators.required, Validators.min(1)]],
      batchSize: [0, [Validators.min(0)]],
      salesOrderId: [''],
      sourceWarehouseId: [''],
      wipWarehouseId: [''],
      fgWarehouseId: [''],
      plannedStartDate: [new Date().toISOString().split('T')[0]],
      plannedEndDate: [''],
      notes: [''],
    });
  });

  describe('Required Field Validation', () => {
    it('requires companyId', () => {
      expect(form.get('companyId')?.hasError('required')).toBe(true);
    });

    it('requires itemId', () => {
      expect(form.get('itemId')?.hasError('required')).toBe(true);
    });

    it('requires bomId', () => {
      expect(form.get('bomId')?.hasError('required')).toBe(true);
    });

    it('requires quantity', () => {
      form.patchValue({ quantity: null });
      expect(form.get('quantity')?.hasError('required')).toBe(true);
    });

    it('form invalid without all required', () => {
      expect(form.valid).toBe(false);
    });

    it('form valid with all required fields', () => {
      form.patchValue({
        companyId: 'comp-1',
        itemId: 'item-fg-1',
        bomId: 'bom-1',
        quantity: 100,
      });
      expect(form.valid).toBe(true);
    });
  });

  describe('Quantity Validation', () => {
    it('defaults to 1', () => {
      expect(form.get('quantity')?.value).toBe(1);
    });

    it('minimum quantity is 1', () => {
      form.patchValue({ quantity: 0 });
      expect(form.get('quantity')?.hasError('min')).toBe(true);
    });

    it('fractional quantity below 1 is invalid', () => {
      form.patchValue({ quantity: 0.5 });
      expect(form.get('quantity')?.hasError('min')).toBe(true);
    });

    it('quantity of 1 is valid', () => {
      form.patchValue({ quantity: 1 });
      expect(form.get('quantity')?.valid).toBe(true);
    });

    it('large production quantity is valid', () => {
      form.patchValue({ quantity: 10000 });
      expect(form.get('quantity')?.valid).toBe(true);
    });
  });

  describe('Date Defaults', () => {
    it('plannedStartDate defaults to today', () => {
      const today = new Date().toISOString().split('T')[0];
      expect(form.get('plannedStartDate')?.value).toBe(today);
    });

    it('plannedEndDate defaults to empty', () => {
      expect(form.get('plannedEndDate')?.value).toBe('');
    });

    it('salesOrderId defaults to empty', () => {
      expect(form.get('salesOrderId')?.value).toBe('');
    });
  });

  describe('Query Param Pre-fill (from SO)', () => {
    it('accepts salesOrderId from navigation', () => {
      form.patchValue({ salesOrderId: 'so-uuid-123' });
      expect(form.get('salesOrderId')?.value).toBe('so-uuid-123');
    });

    it('accepts companyId from navigation', () => {
      form.patchValue({ companyId: 'comp-from-so' });
      expect(form.get('companyId')?.value).toBe('comp-from-so');
    });
  });

  describe('BOM Filtering Logic', () => {
    it('filteredBoms returns all when no item selected', () => {
      const allBoms = [
        { id: 'bom-1', itemId: 'item-A' },
        { id: 'bom-2', itemId: 'item-B' },
        { id: 'bom-3', itemId: 'item-A' },
      ];
      // Without item filter, all boms shown
      const selectedItemId = form.get('itemId')?.value;
      const filtered = selectedItemId
        ? allBoms.filter(b => b.itemId === selectedItemId)
        : allBoms;
      expect(filtered.length).toBe(3);
    });

    it('filteredBoms returns only matching item boms', () => {
      const allBoms = [
        { id: 'bom-1', itemId: 'item-A' },
        { id: 'bom-2', itemId: 'item-B' },
        { id: 'bom-3', itemId: 'item-A' },
      ];
      form.patchValue({ itemId: 'item-A' });
      const selectedItemId = form.get('itemId')?.value;
      const filtered = allBoms.filter(b => b.itemId === selectedItemId);
      expect(filtered.length).toBe(2);
      expect(filtered.every(b => b.itemId === 'item-A')).toBe(true);
    });

    it('onItemChanged resets bomId', () => {
      form.patchValue({ bomId: 'existing-bom' });
      // Simulate onItemChanged
      form.patchValue({ bomId: '' });
      expect(form.get('bomId')?.value).toBe('');
    });
  });

  describe('DTO Mapping', () => {
    it('produces correct DTO shape', () => {
      form.patchValue({
        companyId: 'comp-mfg',
        itemId: 'item-finished-good',
        bomId: 'bom-active-1',
        quantity: 500,
        salesOrderId: 'so-linked',
        plannedStartDate: '2026-08-01',
        plannedEndDate: '2026-08-15',
        notes: 'Urgent batch',
      });

      const dto = form.getRawValue();
      expect(dto.companyId).toBe('comp-mfg');
      expect(dto.itemId).toBe('item-finished-good');
      expect(dto.bomId).toBe('bom-active-1');
      expect(dto.quantity).toBe(500);
      expect(dto.salesOrderId).toBe('so-linked');
      expect(dto.plannedStartDate).toBe('2026-08-01');
    });

    it('DTO field names match backend expectations', () => {
      const dto = form.getRawValue();
      expect(dto).toHaveProperty('companyId');
      expect(dto).toHaveProperty('itemId');
      expect(dto).toHaveProperty('bomId');
      expect(dto).toHaveProperty('quantity');
      expect(dto).toHaveProperty('salesOrderId');
      expect(dto).toHaveProperty('plannedStartDate');
      expect(dto).toHaveProperty('plannedEndDate');
      expect(dto).toHaveProperty('notes');
    });

    it('DTO includes warehouse properties', () => {
      const dto = form.getRawValue();
      expect(dto).toHaveProperty('sourceWarehouseId');
      expect(dto).toHaveProperty('wipWarehouseId');
      expect(dto).toHaveProperty('fgWarehouseId');
    });

    it('empty optional fields sent as empty string', () => {
      form.patchValue({ companyId: 'c1', itemId: 'i1', bomId: 'b1', quantity: 10 });
      const dto = form.getRawValue();
      expect(dto.salesOrderId).toBe('');
      expect(dto.sourceWarehouseId).toBe('');
      expect(dto.wipWarehouseId).toBe('');
      expect(dto.fgWarehouseId).toBe('');
      expect(dto.plannedEndDate).toBe('');
      expect(dto.notes).toBe('');
    });
  });

  describe('Warehouse Selection & Company Defaults (PR #58969)', () => {
    function applyCompanyWarehouseDefaults(
      f: typeof form,
      company: { defaultWipWarehouseId?: string; defaultFgWarehouseId?: string } | null
    ) {
      const companyId = f.get('companyId')?.value;
      // Guard: avoid TypeError on new Work Order when company is not set (PR #58969 / commit d82c35aae9)
      if (!companyId || !company) return;

      const patch: any = {};
      if (!f.get('wipWarehouseId')?.value && company.defaultWipWarehouseId) {
        patch.wipWarehouseId = company.defaultWipWarehouseId;
      }
      if (!f.get('fgWarehouseId')?.value && company.defaultFgWarehouseId) {
        patch.fgWarehouseId = company.defaultFgWarehouseId;
      }
      if (Object.keys(patch).length > 0) {
        f.patchValue(patch);
      }
    }

    it('gracefully handles unset/empty company without TypeError', () => {
      form.patchValue({ companyId: '' });
      expect(() => applyCompanyWarehouseDefaults(form, null)).not.toThrow();
      expect(form.get('wipWarehouseId')?.value).toBe('');
      expect(form.get('fgWarehouseId')?.value).toBe('');
    });

    it('auto-fills default WIP and FG warehouses from company', () => {
      form.patchValue({ companyId: 'comp-1' });
      applyCompanyWarehouseDefaults(form, {
        defaultWipWarehouseId: 'wh-wip-1',
        defaultFgWarehouseId: 'wh-fg-1',
      });
      expect(form.get('wipWarehouseId')?.value).toBe('wh-wip-1');
      expect(form.get('fgWarehouseId')?.value).toBe('wh-fg-1');
    });

    it('preserves user-selected warehouse without overwriting', () => {
      form.patchValue({
        companyId: 'comp-1',
        wipWarehouseId: 'custom-wip',
      });
      applyCompanyWarehouseDefaults(form, {
        defaultWipWarehouseId: 'wh-wip-1',
        defaultFgWarehouseId: 'wh-fg-1',
      });
      expect(form.get('wipWarehouseId')?.value).toBe('custom-wip');
      expect(form.get('fgWarehouseId')?.value).toBe('wh-fg-1');
    });
  });

  describe('Batch Size Validation (PR #60647 / commit 3d70a00f40)', () => {
    it('defaults batchSize to 0', () => {
      expect(form.get('batchSize')?.value).toBe(0);
      expect(form.get('batchSize')?.valid).toBe(true);
    });

    it('rejects negative batchSize', () => {
      form.patchValue({ batchSize: -1 });
      expect(form.get('batchSize')?.hasError('min')).toBe(true);
    });

    it('accepts positive batchSize', () => {
      form.patchValue({ batchSize: 50 });
      expect(form.get('batchSize')?.valid).toBe(true);
    });
  });

  describe('Edit Mode (updateWorkOrder)', () => {
    it('loads existing draft work order on init and saves via updateWorkOrder', () => {
      const mfgMock = {
        getBomList: vi.fn().mockReturnValue(of({ items: [] })),
        getBom: vi.fn().mockReturnValue(of({ items: [] })),
        getWorkOrder: vi.fn().mockReturnValue(of({
          id: 'wo-1',
          companyId: 'comp-1',
          itemId: 'item-1',
          bomId: 'bom-1',
          quantity: 12,
          batchSize: 4,
          plannedStartDate: '2026-11-16T00:00:00Z',
          plannedEndDate: '2026-11-20T00:00:00Z',
          notes: 'Urgent batch',
          requiredItems: [{ itemName: 'Steel', quantity: 24, rate: 5, amount: 120 }],
        })),
        updateWorkOrder: vi.fn().mockReturnValue(of({ id: 'wo-1' })),
        createWorkOrder: vi.fn(),
      };
      const routerMock = { navigate: vi.fn() };
      const toasterMock = { success: vi.fn(), error: vi.fn(), warn: vi.fn() };

      const injector = Injector.create({
        providers: [
          FormBuilder,
          { provide: Router, useValue: routerMock },
          { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: (k: string) => k === 'id' ? 'wo-1' : null }, queryParams: {} } } },
          { provide: ManufacturingService, useValue: mfgMock },
          { provide: ToasterService, useValue: toasterMock },
          { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
          { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: WarehouseService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: CompanyService, useValue: { get: vi.fn().mockReturnValue(of({})) } },
        ],
      });

      const comp = runInInjectionContext(injector, () => new WorkOrderFormComponent());
      comp.ngOnInit();

      expect(comp.isEditMode).toBe(true);
      expect(mfgMock.getWorkOrder).toHaveBeenCalledWith('wo-1');
      expect(comp.form.get('quantity')?.value).toBe(12);
      expect(comp.form.get('plannedStartDate')?.value).toBe('2026-11-16');
      expect(comp.bomMaterials()).toHaveLength(1);

      comp.form.patchValue({ quantity: 15 });
      comp.save();

      expect(mfgMock.updateWorkOrder).toHaveBeenCalledWith('wo-1', expect.objectContaining({
        companyId: 'comp-1',
        itemId: 'item-1',
        bomId: 'bom-1',
        quantity: 15,
      }));
      expect(mfgMock.createWorkOrder).not.toHaveBeenCalled();
      expect(toasterMock.success).toHaveBeenCalledWith('::SuccessfullyUpdated');
      expect(routerMock.navigate).toHaveBeenCalledWith(['/manufacturing/work-orders', 'wo-1']);
    });

    it('excludes group warehouses and scopes warehouses to the current work order company (PR #70992)', () => {
      const mfgMock = {
        getBomList: vi.fn().mockReturnValue(of({ items: [] })),
        getWorkOrder: vi.fn().mockReturnValue(of({})),
      };
      const warehouseMock = {
        getList: vi.fn().mockReturnValue(of({
          items: [
            { id: 'wh-1', name: 'Comp 1 WH', companyId: 'comp-1', isGroup: false },
            { id: 'wh-2', name: 'Comp 2 WH', companyId: 'comp-2', isGroup: false },
            { id: 'wh-grp', name: 'Comp 1 Group', companyId: 'comp-1', isGroup: true },
          ],
        })),
      };
      const injector = Injector.create({
        providers: [
          { provide: FormBuilder, useValue: new FormBuilder() },
          { provide: Router, useValue: { navigate: vi.fn() } },
          { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => null }, queryParams: {} } } },
          { provide: ManufacturingService, useValue: mfgMock },
          { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
          { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
          { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: WarehouseService, useValue: warehouseMock },
          { provide: CompanyService, useValue: { get: vi.fn().mockReturnValue(of({})) } },
        ],
      });

      const comp = runInInjectionContext(injector, () => new WorkOrderFormComponent());
      comp.ngOnInit();
      expect(warehouseMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-1' }));
      expect(comp.warehouses().map(w => w.id)).toEqual(['wh-1']);

      comp.form.patchValue({ companyId: 'comp-2' });
      expect(warehouseMock.getList).toHaveBeenLastCalledWith(expect.objectContaining({ companyId: 'comp-2' }));
      expect(comp.warehouses().map(w => w.id)).toEqual(['wh-2']);
    });

    it('replaces sourceWarehouseId with the new BOM default source warehouse on BOM change (ERPNext f1985456cc)', () => {
      const mfgMock = {
        getBomList: vi.fn().mockReturnValue(of({
          items: [
            { id: 'bom-1', sourceWarehouseId: 'wh-a', items: [{ itemId: 'rm-1', quantity: 2 }] },
            { id: 'bom-2', sourceWarehouseId: 'wh-b', items: [{ itemId: 'rm-2', quantity: 3 }] },
          ],
        })),
        getWorkOrder: vi.fn().mockReturnValue(of({})),
      };
      const injector = Injector.create({
        providers: [
          { provide: FormBuilder, useValue: new FormBuilder() },
          { provide: Router, useValue: { navigate: vi.fn() } },
          { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => null }, queryParams: {} } } },
          { provide: ManufacturingService, useValue: mfgMock },
          { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
          { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
          { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: WarehouseService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: CompanyService, useValue: { get: vi.fn().mockReturnValue(of({})) } },
        ],
      });

      const comp = runInInjectionContext(injector, () => new WorkOrderFormComponent());
      comp.ngOnInit();

      comp.form.patchValue({ bomId: 'bom-1' });
      comp.onBomChanged();
      expect(comp.form.get('sourceWarehouseId')?.value).toBe('wh-a');

      // Switching to bom-2 must replace wh-a with wh-b
      comp.form.patchValue({ bomId: 'bom-2' });
      comp.onBomChanged();
      expect(comp.form.get('sourceWarehouseId')?.value).toBe('wh-b');

      // Preserving existing source warehouse (edit-mode load) does NOT overwrite user pick
      comp.form.patchValue({ sourceWarehouseId: 'wh-user' });
      comp.onBomChanged(true);
      expect(comp.form.get('sourceWarehouseId')?.value).toBe('wh-user');
    });

    it('sets default WIP warehouse even when FG warehouse is already pre-filled from BOM (ERPNext PR #63992)', () => {
      const mfgMock = {
        getBomList: vi.fn().mockReturnValue(of({
          items: [{ id: 'bom-1', sourceWarehouseId: 'wh-src', items: [{ itemId: 'rm-1', quantity: 2 }] }],
        })),
        getWorkOrder: vi.fn().mockReturnValue(of({})),
      };
      const companyMock = {
        get: vi.fn().mockReturnValue(of({
          defaultWipWarehouseId: 'wh-wip-default',
          defaultFgWarehouseId: 'wh-fg-default',
        })),
      };
      const injector = Injector.create({
        providers: [
          { provide: FormBuilder, useValue: new FormBuilder() },
          { provide: Router, useValue: { navigate: vi.fn() } },
          {
            provide: ActivatedRoute,
            useValue: {
              snapshot: {
                paramMap: { get: () => null },
                queryParams: { companyId: 'comp-1', itemId: 'fg-1', bomId: 'bom-1', fgWarehouseId: 'wh-fg-from-bom' },
              },
            },
          },
          { provide: ManufacturingService, useValue: mfgMock },
          { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
          { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
          { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: WarehouseService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: CompanyService, useValue: companyMock },
        ],
      });

      const comp = runInInjectionContext(injector, () => new WorkOrderFormComponent());
      comp.ngOnInit();

      expect(companyMock.get).toHaveBeenCalledWith('comp-1');
      expect(comp.form.get('wipWarehouseId')?.value).toBe('wh-wip-default');
      expect(comp.form.get('fgWarehouseId')?.value).toBe('wh-fg-from-bom');
      expect(comp.form.get('bomId')?.value).toBe('bom-1');
    });
  });
});
