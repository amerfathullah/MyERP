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
});
