import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { MaintenanceVisitDetailComponent } from './maintenance-visit-detail.component';
import { MaintenanceVisitService } from '../../proxy/maintenance/maintenance-visit.service';

describe('MaintenanceVisitDetailComponent', () => {
  it('loads visit and supports complete, partial, and cancel actions', () => {
    const visitData = {
      id: 'mv-1',
      visitDate: '2026-05-10T00:00:00Z',
      visitTime: '09:30',
      maintenanceType: 0,
      customerId: 'cust-1',
      maintenanceScheduleId: 'ms-1',
      warrantyClaimId: 'wc-1',
      customerFeedback: 'Smooth visit',
      completionStatus: 0,
      purposes: [{ id: 'p-1', itemName: 'Pump', serialNoId: 'sn-1', servicePersonId: 'sp-1', workDone: 'Oiled bearings' }],
    };
    const maintMock = {
      get: vi.fn().mockReturnValue(of(visitData)),
      submit: vi.fn().mockReturnValue(of({ ...visitData, completionStatus: 2 })),
      partiallyComplete: vi.fn().mockReturnValue(of({ ...visitData, completionStatus: 1 })),
      cancel: vi.fn().mockReturnValue(of({ ...visitData, completionStatus: 3 })),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const confirmationMock = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'mv-1' } } } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: MaintenanceVisitService, useValue: maintMock },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: confirmationMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new MaintenanceVisitDetailComponent());
    comp.ngOnInit();

    expect(comp.visit()!.customerFeedback).toBe('Smooth visit');

    comp.partiallyComplete();
    expect(maintMock.partiallyComplete).toHaveBeenCalledWith('mv-1');
    expect(comp.visit()!.completionStatus).toBe(1);

    comp.complete();
    expect(maintMock.submit).toHaveBeenCalledWith('mv-1');
    expect(comp.visit()!.completionStatus).toBe(2);

    comp.cancel();
    expect(confirmationMock.warn).toHaveBeenCalledWith('MyERP::CancelVisitConfirmation', 'MyERP::AreYouSure');
    expect(maintMock.cancel).toHaveBeenCalledWith('mv-1');
    expect(comp.visit()!.completionStatus).toBe(3);
  });
});
