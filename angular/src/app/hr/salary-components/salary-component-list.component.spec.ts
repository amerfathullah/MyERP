import { describe, it, expect, vi } from 'vitest';
import { of, throwError } from 'rxjs';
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

  it('surfaces error toast when creating salary component fails', () => {
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const injector = Injector.create({
      providers: [
        {
          provide: SalaryComponentService,
          useValue: {
            create: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Component exists' } } }))),
            getList: vi.fn().mockReturnValue(of({ items: [] })),
            delete: vi.fn(),
          },
        },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SalaryComponentListComponent());
    comp.newItem = { name: 'EPF', componentType: 1, isStatutory: true, isTaxApplicable: false };
    comp.save();

    expect(toasterMock.error).toHaveBeenCalledWith('Component exists');
  });

  it('surfaces error toast when loading salary components fails', () => {
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const injector = Injector.create({
      providers: [
        {
          provide: SalaryComponentService,
          useValue: {
            getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Components load failed' } } }))),
          },
        },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SalaryComponentListComponent());
    comp.ngOnInit();

    expect(toasterMock.error).toHaveBeenCalledWith('Components load failed');
  });
});
