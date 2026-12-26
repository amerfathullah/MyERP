import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { BomExplorerComponent } from './bom-explorer.component';
import { ManufacturingService } from '../../proxy/controllers/manufacturing.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('BomExplorerComponent', () => {
  it('surfaces error toasts when loading BOM list or BOM tree fails', () => {
    const mfgMock = {
      getBomList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'BOM list failed' } } }))),
      getBom: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'BOM not found' } } }))),
    };
    const toasterMock = { error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: ManufacturingService, useValue: mfgMock },
        { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: { get: () => 'bom-1' } } } },
        { provide: ToasterService, useValue: toasterMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new BomExplorerComponent());
    comp.ngOnInit();

    expect(mfgMock.getBomList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-1' }));
    expect(comp.loading()).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('BOM list failed');
    expect(toasterMock.error).toHaveBeenCalledWith('BOM not found');
  });

  it('scopes BOM list query to active company', () => {
    const mfgMock = {
      getBomList: vi.fn().mockReturnValue(of({ items: [{ id: 'bom-2', bomNumber: 'BOM-002' }] })),
      getBom: vi.fn(),
    };
    const injector = Injector.create({
      providers: [
        { provide: ManufacturingService, useValue: mfgMock },
        { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: { get: () => null } } } },
        { provide: ToasterService, useValue: { error: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-2' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new BomExplorerComponent());
    comp.ngOnInit();

    expect(mfgMock.getBomList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-2' }));
    expect(comp.availableBoms().length).toBe(1);
  });

  it('filters BOM options by number, item code, or name while keeping selected BOM visible and clears selection (PR #71108)', () => {
    const mfgMock = {
      getBomList: vi.fn().mockReturnValue(of({
        items: [
          { id: 'bom-1', bomNumber: 'BOM-STEEL-01', itemCode: 'FG-001', itemName: 'Steel Frame' },
          { id: 'bom-2', bomNumber: 'BOM-GLASS-02', itemCode: 'FG-002', itemName: 'Glass Panel' },
        ],
      })),
      getBom: vi.fn().mockReturnValue(of({ id: 'bom-1', bomNumber: 'BOM-STEEL-01', itemName: 'Steel Frame', quantity: 1, totalCost: 250, items: [] })),
    };
    const injector = Injector.create({
      providers: [
        { provide: ManufacturingService, useValue: mfgMock },
        { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: { get: () => null } } } },
        { provide: ToasterService, useValue: { error: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new BomExplorerComponent());
    comp.ngOnInit();
    comp.selectedBomId = 'bom-1';
    comp.loadBomTree();
    expect(comp.tree()).not.toBeNull();
    expect(comp.totalCost()).toBe(250);

    // Filter for "glass" keeps both matching bom-2 and currently selected bom-1
    comp.bomSearchTerm.set('glass');
    expect(comp.filteredBoms().map((b: any) => b.id)).toEqual(['bom-1', 'bom-2']);

    // Clearing selection resets tree and totals, so filter now returns only matching bom-2
    comp.clearSelection();
    expect(comp.selectedBomId).toBe('');
    expect(comp.tree()).toBeNull();
    expect(comp.totalCost()).toBe(0);
    expect(comp.filteredBoms().map((b: any) => b.id)).toEqual(['bom-2']);
  });

  it('uses BOM row UOM with stockUom fallback and lazily loads multi-level sub-assemblies (PR #70428)', () => {
    const mfgMock = {
      getBomList: vi.fn().mockReturnValue(of({ items: [{ id: 'bom-root', bomNumber: 'BOM-ROOT' }] })),
      getBom: vi.fn((id: string) => {
        if (id === 'bom-root') {
          return of({
            id: 'bom-root',
            bomNumber: 'BOM-ROOT',
            itemCode: 'FG-MAIN',
            itemName: 'Main Assembly',
            quantity: 1,
            uom: 'Set',
            totalCost: 100,
            items: [
              { itemCode: 'SUB-1', itemName: 'Sub Assembly', quantity: 4, uom: 'Box', stockUom: 'Nos', rate: 20, subBomId: 'bom-sub' },
              { itemCode: 'RAW-1', itemName: 'Bolt', quantity: 2, uom: '', stockUom: 'Nos', rate: 10 },
            ],
          });
        }
        return of({
          id: 'bom-sub',
          bomNumber: 'BOM-SUB',
          itemCode: 'SUB-1',
          itemName: 'Sub Assembly',
          quantity: 2,
          uom: 'Box',
          totalCost: 40,
          items: [
            { itemCode: 'LEAF-1', itemName: 'Steel Plate', quantity: 3, uom: 'Kg', stockUom: 'Gram', rate: 5 },
          ],
        });
      }),
    };
    const injector = Injector.create({
      providers: [
        { provide: ManufacturingService, useValue: mfgMock },
        { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: { get: () => null } } } },
        { provide: ToasterService, useValue: { error: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new BomExplorerComponent());
    comp.selectedBomId = 'bom-root';
    comp.loadBomTree();

    const initialRows = comp.flattenedTree();
    expect(initialRows.length).toBe(2);
    expect(initialRows[0].uom).toBe('Box');
    expect(initialRows[1].uom).toBe('Nos'); // falls back to stockUom when row uom is blank
    expect(comp.totalComponents()).toBe(2);

    // Expanding sub-assembly fetches sub-BOM once and scales qty by (4 / 2 = 2) -> 3 * 2 = 6 Kg
    comp.toggleNode(initialRows[0]);
    expect(mfgMock.getBom).toHaveBeenCalledWith('bom-sub');
    const expandedRows = comp.flattenedTree();
    expect(expandedRows.length).toBe(3);
    expect(expandedRows[1].itemCode).toBe('LEAF-1');
    expect(expandedRows[1].quantity).toBe(6);
    expect(expandedRows[1].uom).toBe('Kg');
    expect(expandedRows[1].level).toBe(2);
    expect(comp.totalComponents()).toBe(3);

    // Collapsing and re-expanding uses cached children without re-fetching
    comp.toggleNode(initialRows[0]);
    expect(comp.flattenedTree().length).toBe(2);
    comp.toggleNode(initialRows[0]);
    expect(comp.flattenedTree().length).toBe(3);
    expect(mfgMock.getBom).toHaveBeenCalledTimes(2);
  });
});
