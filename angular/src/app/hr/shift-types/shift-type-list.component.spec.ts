import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { ShiftTypeListComponent } from './shift-type-list.component';
import { ShiftTypeService } from '../../proxy/human-resources/shift-type.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('ShiftTypeListComponent', () => {
  it('surfaces error toasts when loading or deleting shift types fails', () => {
    const serviceMock = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Shift types load failed' } } }))),
      delete: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Shift type assigned' } } }))),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: ShiftTypeService, useValue: serviceMock },
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ShiftTypeListComponent());
    comp.ngOnInit();
    expect(comp.loading()).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('Shift types load failed');

    comp.deleteShiftType('st-1');
    expect(toasterMock.error).toHaveBeenCalledWith('Shift type assigned');
  });
});
