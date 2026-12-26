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
});
