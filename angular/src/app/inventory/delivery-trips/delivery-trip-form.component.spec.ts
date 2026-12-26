import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { DeliveryTripFormComponent } from './delivery-trip-form.component';
import { DeliveryTripService } from '../../proxy/inventory/delivery-trip.service';
import { DeliveryNoteService } from '../../proxy/sales/delivery-note.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('DeliveryTripFormComponent', () => {
  it('surfaces toaster error and clears loadingStops when fetching stops fails', () => {
    const tripService = {
      getStopsFromDeliveryNotes: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'DN address missing' } } }))),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => null } } } },
        { provide: DeliveryTripService, useValue: tripService },
        { provide: DeliveryNoteService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyContextService, useValue: { selectedCompanyId: () => 'co-1', currentCompanyId: () => 'co-1' } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new DeliveryTripFormComponent());
    comp.form.patchValue({ companyId: 'co-1' });
    comp.selectedDnIds.add('dn-1');
    comp.addStopsFromSelectedDns();

    expect(comp.loadingStops).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('DN address missing');
  });

  it('inherits companyId from source Delivery Note query parameter over active company (PR #65468)', () => {
    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: Router, useValue: { navigate: vi.fn() } },
        {
          provide: ActivatedRoute,
          useValue: {
            snapshot: {
              params: {},
              paramMap: { get: () => null },
              queryParamMap: { get: (k: string) => (k === 'companyId' ? 'co-source-dn' : null) },
              queryParams: { companyId: 'co-source-dn' },
            },
          },
        },
        { provide: DeliveryTripService, useValue: {} },
        { provide: DeliveryNoteService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyContextService, useValue: { selectedCompanyId: () => 'co-active', currentCompanyId: () => 'co-active' } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new DeliveryTripFormComponent());
    comp.ngOnInit();

    expect(comp.form.get('companyId')?.value).toBe('co-source-dn');
  });

  it('auto-loads delivery stops when navigated with deliveryNoteIds and companyId query params (PR #65580)', () => {
    const tripService = {
      getStopsFromDeliveryNotes: vi.fn().mockReturnValue(of([
        { address: '123 KL St', customerName: 'Acme Sdn Bhd', deliveryNoteNumber: 'DN-001', distance: 12 },
        { address: '456 PJ Rd', customerName: 'Beta Bhd', deliveryNoteNumber: 'DN-002', distance: 8 },
      ])),
    };
    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: Router, useValue: { navigate: vi.fn() } },
        {
          provide: ActivatedRoute,
          useValue: {
            snapshot: {
              params: {},
              paramMap: { get: () => null },
              queryParamMap: {
                get: (k: string) =>
                  k === 'companyId' ? 'co-east' : k === 'deliveryNoteIds' ? 'dn-1,dn-2' : null,
              },
              queryParams: { companyId: 'co-east', deliveryNoteIds: 'dn-1,dn-2' },
            },
          },
        },
        { provide: DeliveryTripService, useValue: tripService },
        { provide: DeliveryNoteService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyContextService, useValue: { selectedCompanyId: () => 'co-active', currentCompanyId: () => 'co-active' } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new DeliveryTripFormComponent());
    comp.ngOnInit();

    expect(comp.form.get('companyId')?.value).toBe('co-east');
    expect(tripService.getStopsFromDeliveryNotes).toHaveBeenCalledWith({
      companyId: 'co-east',
      deliveryNoteIds: ['dn-1', 'dn-2'],
    });
    expect(comp.deliveryStops.length).toBe(2);
    expect(comp.deliveryStops.at(0).get('deliveryNoteNumber')?.value).toBe('DN-001');
  });
});
