import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { BomCreatorFormComponent } from './bom-creator-form.component';
import { BomCreatorService } from '../../proxy/manufacturing/bom-creator.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('BomCreatorFormComponent', () => {
  it('surfaces toaster errors and resets saving state when save or createBoms fail', () => {
    const serviceMock = {
      get: vi.fn().mockReturnValue(of({ id: 'bc-1', finishedGoodItemId: 'fg-1', qty: 1, rmCostAsPer: 'Valuation Rate', status: 0, items: [] })),
      update: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Invalid BOM tree' } } }))),
      createBoms: vi.fn().mockReturnValue(throwError(() => ({}))),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'bc-1' } } } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: BomCreatorService, useValue: serviceMock },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ToasterService, useValue: toasterMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new BomCreatorFormComponent());
    comp.ngOnInit();

    comp.save();
    expect(comp.saving()).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('Invalid BOM tree');

    comp.createBoms();
    expect(comp.saving()).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('::OperationFailed');
  });
});
