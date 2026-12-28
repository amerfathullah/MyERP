import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { MaintenanceVisitDetailComponent } from './maintenance-visit-detail.component';
import { MaintenanceService } from '../../proxy/assets/maintenance.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { SerialNoService } from '../../proxy/inventory/serial-no.service';
import { SalesPersonService } from '../../proxy/sales/sales-person.service';

describe('MaintenanceVisitDetailComponent', () => {
  it('loads visit with serial and service person names and supports complete, partial, and cancel actions', () => {
    const visitData = {
      id: 'mv-1',
      visitDate: '2026-05-10T00:00:00Z',
      visitTime: '09:30',
      maintenanceType: 'Scheduled',
      customerId: 'cust-1',
      maintenanceScheduleId: 'ms-1',
      warrantyClaimId: 'wc-1',
      customerFeedback: 'Smooth visit',
      completionStatus: 0,
      purposes: [{ id: 'p-1', itemName: 'Pump', serialNoId: 'sn-1', servicePersonId: 'sp-1', workDone: 'Oiled bearings' }],
    };
    const maintMock = {
      getVisit: vi.fn().mockReturnValue(of(visitData)),
      completeVisit: vi.fn().mockReturnValue(of({ ...visitData, completionStatus: 2 })),
      partiallyCompleteVisit: vi.fn().mockReturnValue(of({ ...visitData, completionStatus: 1 })),
      cancelVisit: vi.fn().mockReturnValue(of({ ...visitData, completionStatus: 3 })),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const confirmationMock = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'mv-1' } } } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: MaintenanceService, useValue: maintMock },
        { provide: CustomerService, useValue: { get: vi.fn().mockReturnValue(of({ id: 'cust-1', name: 'Acme Ltd' })) } },
        { provide: SerialNoService, useValue: { get: vi.fn().mockReturnValue(of({ id: 'sn-1', serialNumber: 'SN-100' })) } },
        { provide: SalesPersonService, useValue: { get: vi.fn().mockReturnValue(of({ id: 'sp-1', name: 'Ali Tech' })) } },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: confirmationMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new MaintenanceVisitDetailComponent());
    comp.ngOnInit();

    expect(comp.customerName()).toBe('Acme Ltd');
    expect(comp.getSerialNoLabel('sn-1')).toBe('SN-100');
    expect(comp.getServicePersonLabel('sp-1')).toBe('Ali Tech');

    comp.partiallyComplete();
    expect(maintMock.partiallyCompleteVisit).toHaveBeenCalledWith('mv-1');
    expect(comp.visit()!.completionStatus).toBe(1);

    comp.complete();
    expect(maintMock.completeVisit).toHaveBeenCalledWith('mv-1');
    expect(comp.visit()!.completionStatus).toBe(2);

    comp.cancel();
    expect(confirmationMock.warn).toHaveBeenCalledWith('MyERP::CancelVisitConfirmation', 'MyERP::AreYouSure');
    expect(maintMock.cancelVisit).toHaveBeenCalledWith('mv-1');
    expect(comp.visit()!.completionStatus).toBe(3);
  });
});
