import { Injector, runInInjectionContext } from '@angular/core';
import { LocalizationService } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { LeaveTypeListComponent } from './leave-type-list.component';
import { LeaveTypeService } from '../../proxy/human-resources/leave-type.service';

describe('LeaveTypeListComponent', () => {
  it('surfaces error toast when creating leave type fails', () => {
    const serviceMock = {
      getList: vi.fn().mockReturnValue(of({ items: [] })),
      create: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Duplicate leave type' } } }))),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: LeaveTypeService, useValue: serviceMock },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
        { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new LeaveTypeListComponent());
    comp.newItem = { name: 'Annual Leave', maxDaysAllowed: 14, isPaidLeave: true, allowCarryForward: true };
    comp.save();

    expect(toasterMock.error).toHaveBeenCalledWith('Duplicate leave type');
  });

  it('surfaces error toast when loading leave types fails', () => {
    const serviceMock = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Leave types load failed' } } }))),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: LeaveTypeService, useValue: serviceMock },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
        { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new LeaveTypeListComponent());
    comp.ngOnInit();

    expect(toasterMock.error).toHaveBeenCalledWith('Leave types load failed');
  });

  it('supports editing existing leave types and rejects blank name or negative max days', () => {
    const serviceMock = {
      getList: vi.fn().mockReturnValue(of({ items: [] })),
      create: vi.fn().mockReturnValue(of({})),
      update: vi.fn().mockReturnValue(of({})),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: LeaveTypeService, useValue: serviceMock },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new LeaveTypeListComponent());
    comp.newItem = { name: '   ', maxDaysAllowed: 10, isPaidLeave: true, allowCarryForward: false };
    comp.save();
    expect(serviceMock.create).not.toHaveBeenCalled();

    comp.newItem = { name: 'Sick', maxDaysAllowed: -1, isPaidLeave: true, allowCarryForward: false };
    comp.save();
    expect(toasterMock.error).toHaveBeenCalledWith('::AmountMustBePositive');
    expect(serviceMock.create).not.toHaveBeenCalled();

    comp.edit({ id: 'lt-1', name: 'Annual', maxDaysAllowed: 14, isPaidLeave: true, allowCarryForward: true } as any);
    comp.newItem.name = '  Annual Leave  ';
    comp.save();
    expect(serviceMock.update).toHaveBeenCalledWith('lt-1', expect.objectContaining({ name: 'Annual Leave', maxDaysAllowed: 14 }));
  });
});
