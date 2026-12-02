import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { MaterialRequirementsPlanningService } from '../../proxy/manufacturing/material-requirements-planning.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { MaterialRequirementsPlanningComponent } from './material-requirements-planning.component';

describe('MaterialRequirementsPlanningComponent', () => {
  function createComponent() {
    const mrpService = {
      getReport: vi.fn().mockReturnValue(of({ requirements: [] })),
      createOrders: vi.fn(),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: MaterialRequirementsPlanningService, useValue: mrpService },
        { provide: CompanyContextService, useValue: { selectedCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toaster },
      ],
    });
    const comp = runInInjectionContext(injector, () => new MaterialRequirementsPlanningComponent());
    return { comp, mrpService, toaster };
  }

  it('surfaces error toast and clears isLoading when loadData fails', () => {
    const { comp, mrpService, toaster } = createComponent();
    mrpService.getReport.mockReturnValueOnce(
      throwError(() => ({ error: { error: { message: 'MRP query timeout' } } }))
    );

    comp.loadData();

    expect(comp.isLoading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('MRP query timeout');
  });

  it('surfaces error toast and clears isCreatingOrders when createOrders fails', () => {
    const { comp, mrpService, toaster } = createComponent();
    comp.reportData.set({
      requirements: [
        { itemId: 'item-1', itemCode: 'RM-1', typeOfMaterial: 'Purchase', requiredQty: 10 },
      ],
    } as any);
    comp.selectedRequirementIndices.add(0);
    mrpService.createOrders.mockReturnValueOnce(
      throwError(() => ({ error: { error: { message: 'Supplier missing' } } }))
    );

    comp.createOrders();

    expect(comp.isCreatingOrders()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Supplier missing');
  });
});
