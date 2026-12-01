import { describe, it, expect, vi } from 'vitest';
import { of } from 'rxjs';
import { Injector, runInInjectionContext } from '@angular/core';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { SalaryComponentListComponent } from './salary-component-list.component';
import { SalaryComponentService } from '../../proxy/human-resources/salary-component.service';

describe('SalaryComponentListComponent', () => {
  it('sends componentType (matching CreateUpdateSalaryComponentDto) when creating a component', () => {
    const createSpy = vi.fn().mockReturnValue(of({ id: 'sc-1', name: 'EPF', componentType: 1 }));
    const getListSpy = vi.fn().mockReturnValue(of({ items: [] }));

    const injector = Injector.create({
      providers: [
        { provide: SalaryComponentService, useValue: { create: createSpy, getList: getListSpy, delete: vi.fn() } },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SalaryComponentListComponent());
    comp.newItem = { name: 'EPF', componentType: 1, isStatutory: true, isTaxApplicable: false };
    comp.save();

    expect(createSpy).toHaveBeenCalledWith({
      name: 'EPF',
      componentType: 1,
      isStatutory: true,
      isTaxApplicable: false,
    });
  });
});
