import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { MaintenanceScheduleDetailComponent } from './maintenance-schedule-detail.component';
import { MaintenanceService } from '../../proxy/assets/maintenance.service';
import { MaintenanceScheduleService } from '../../proxy/maintenance/maintenance-schedule.service';
import { MaintenanceVisitService } from '../../proxy/maintenance/maintenance-visit.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { CustomerService } from '../../proxy/sales/customer.service';

describe('MaintenanceScheduleDetailComponent', () => {
  it('generates and creates a MaintenanceVisit for a scheduled row and navigates to the new visit', () => {
    const draftVisit = {
      companyId: 'comp-1',
      customerId: 'cust-1',
      visitDate: '2026-11-20',
      maintenanceType: 0,
      maintenanceScheduleId: 'ms-1',
      maintenanceScheduleDetailId: 'msd-1',
      purposes: [],
    };
    const scheduleMock = {
      generateSchedule: vi.fn(),
      makeMaintenanceVisit: vi.fn().mockReturnValue(of(draftVisit)),
    };
    const visitMock = {
      create: vi.fn().mockReturnValue(of({ id: 'mv-99' })),
    };
    const routerMock = { navigate: vi.fn() };
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'ms-1' } } } },
        { provide: Router, useValue: routerMock },
        { provide: MaintenanceService, useValue: { getSchedule: vi.fn().mockReturnValue(of({ id: 'ms-1', status: 1, details: [] })) } },
        { provide: MaintenanceScheduleService, useValue: scheduleMock },
        { provide: MaintenanceVisitService, useValue: visitMock },
        { provide: ItemService, useValue: { get: vi.fn().mockReturnValue(of({})) } },
        { provide: CustomerService, useValue: { get: vi.fn().mockReturnValue(of({})) } },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new MaintenanceScheduleDetailComponent());
    comp.makeVisit('msd-1');

    expect(scheduleMock.makeMaintenanceVisit).toHaveBeenCalledWith('ms-1', { scheduleDetailId: 'msd-1' });
    expect(visitMock.create).toHaveBeenCalledWith(draftVisit);
    expect(toasterMock.success).toHaveBeenCalledWith('::SuccessfullyCreated');
    expect(routerMock.navigate).toHaveBeenCalledWith(['/maintenance/visits', 'mv-99']);
  });

  it('surfaces error toasts when loading schedule or resolving item/customer fails', () => {
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'ms-1' } } } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: MaintenanceService, useValue: { getSchedule: vi.fn().mockReturnValue(of({ id: 'ms-1', itemId: 'item-1', customerId: 'cust-1', details: [] })) } },
        { provide: MaintenanceScheduleService, useValue: { generateSchedule: vi.fn(), makeMaintenanceVisit: vi.fn() } },
        { provide: MaintenanceVisitService, useValue: { create: vi.fn() } },
        { provide: ItemService, useValue: { get: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Item lookup failed' } } }))) } },
        { provide: CustomerService, useValue: { get: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Customer lookup failed' } } }))) } },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new MaintenanceScheduleDetailComponent());
    comp.ngOnInit();

    expect(toasterMock.error).toHaveBeenCalledWith('Item lookup failed');
    expect(toasterMock.error).toHaveBeenCalledWith('Customer lookup failed');
  });

  it('prefers nested ABP data.detail and data.reason over generic message', () => {
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'ms-1' } } } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        {
          provide: MaintenanceService,
          useValue: {
            getSchedule: vi.fn().mockReturnValue(
              throwError(() => ({ error: { error: { data: { reason: 'Schedule archived' }, message: 'Failed' } } }))
            ),
          },
        },
        { provide: MaintenanceScheduleService, useValue: { generateSchedule: vi.fn(), makeMaintenanceVisit: vi.fn() } },
        { provide: MaintenanceVisitService, useValue: { create: vi.fn() } },
        { provide: ItemService, useValue: { get: vi.fn() } },
        { provide: CustomerService, useValue: { get: vi.fn() } },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new MaintenanceScheduleDetailComponent());
    comp.ngOnInit();

    expect(toasterMock.error).toHaveBeenCalledWith('Schedule archived');
  });

  it('cancels submitted schedule, deletes draft schedule, and surfaces serial ownership warning on submit', () => {
    const maintMock = {
      getSchedule: vi.fn().mockReturnValue(of({ id: 'ms-1', status: 1, details: [{ id: 'd1', isCompleted: false, completionStatus: 'Partially Completed' }] })),
      submitSchedule: vi.fn().mockReturnValue(of({ id: 'ms-1', status: 1, serialNoOwnershipWarning: 'Different customer warning' })),
      cancelSchedule: vi.fn().mockReturnValue(of({ id: 'ms-1', status: 2 })),
      deleteSchedule: vi.fn().mockReturnValue(of(void 0)),
    };
    const routerMock = { navigate: vi.fn() };
    const toasterMock = { success: vi.fn(), error: vi.fn(), warn: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'ms-1' } } } },
        { provide: Router, useValue: routerMock },
        { provide: MaintenanceService, useValue: maintMock },
        { provide: MaintenanceScheduleService, useValue: { generateSchedule: vi.fn(), makeMaintenanceVisit: vi.fn() } },
        { provide: MaintenanceVisitService, useValue: { create: vi.fn() } },
        { provide: ItemService, useValue: { get: vi.fn().mockReturnValue(of({})) } },
        { provide: CustomerService, useValue: { get: vi.fn().mockReturnValue(of({})) } },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new MaintenanceScheduleDetailComponent());
    comp.ngOnInit();
    expect(comp.isPartiallyCompleted(comp.schedule()!.details![0])).toBe(true);

    comp.submit();
    expect(toasterMock.warn).toHaveBeenCalledWith('Different customer warning');

    comp.cancel();
    expect(maintMock.cancelSchedule).toHaveBeenCalledWith('ms-1');
    expect(toasterMock.success).toHaveBeenCalledWith('::SuccessfullyCancelled');

    comp.deleteSchedule();
    expect(maintMock.deleteSchedule).toHaveBeenCalledWith('ms-1');
    expect(routerMock.navigate).toHaveBeenCalledWith(['/maintenance/schedules']);
  });
});
