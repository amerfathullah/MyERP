import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { WorkstationTypeListComponent } from './workstation-type-list.component';
import { WorkstationTypeService } from '../../proxy/manufacturing/workstation-type.service';

describe('WorkstationTypeListComponent', () => {
  it('rejects duplicate cost components and negative operatingCost before submitting', () => {
    const serviceMock = {
      getList: vi.fn().mockReturnValue(of({ items: [] })),
      create: vi.fn().mockReturnValue(of({ id: 'wt-1' })),
      update: vi.fn().mockReturnValue(of({ id: 'wt-1' })),
      delete: vi.fn().mockReturnValue(of(void 0)),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: WorkstationTypeService, useValue: serviceMock },
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new WorkstationTypeListComponent());
    comp.ngOnInit();
    comp.openForm();

    comp.form.patchValue({ name: '  CNC Type  ' });
    comp.costs.at(0).patchValue({ component: 'Labor', operatingCost: -5 });
    expect(comp.form.invalid).toBe(true);

    comp.costs.at(0).patchValue({ component: 'Labor', operatingCost: 50 });
    comp.costs.push(comp.newCostGroup('labor', 25));
    comp.save();
    expect(toasterMock.error).toHaveBeenCalledWith('::ValidationFailed');
    expect(serviceMock.create).not.toHaveBeenCalled();

    comp.costs.removeAt(1);
    comp.costs.push(comp.newCostGroup('Power', 15));
    comp.save();
    expect(serviceMock.create).toHaveBeenCalledWith({
      name: 'CNC Type',
      description: null,
      costs: [
        { component: 'Labor', operatingCost: 50 },
        { component: 'Power', operatingCost: 15 },
      ],
    });
  });
});
