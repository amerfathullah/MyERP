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
});
