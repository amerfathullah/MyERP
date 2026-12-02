import { describe, it, expect, vi } from 'vitest';
import { of } from 'rxjs';
import { FormBuilder } from '@angular/forms';
import { Router } from '@angular/router';
import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { ShipmentFormComponent } from './shipment-form.component';
import { ShipmentService } from '../../proxy/crm/shipment.service';
import { CompanyService } from '../../proxy/core/company.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { SupplierService } from '../../proxy/purchasing/supplier.service';
import { DeliveryNoteService } from '../../proxy/sales/delivery-note.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('ShipmentFormComponent', () => {
  function createComponent() {
    const createSpy = vi.fn().mockReturnValue(of({ id: 'ship-1' }));
    const navigateSpy = vi.fn();
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: Router, useValue: { navigate: navigateSpy } },
        { provide: ShipmentService, useValue: { create: createSpy } },
        {
          provide: CompanyService,
          useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'comp-1', name: 'Acme Sdn Bhd' }] })) },
        },
        {
          provide: CustomerService,
          useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'cust-1', name: 'Buyer Corp' }] })) },
        },
        {
          provide: SupplierService,
          useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'supp-1', name: 'Vendor Ltd' }] })) },
        },
        {
          provide: DeliveryNoteService,
          useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'dn-1', deliveryNumber: 'DN-0001' }] })) },
        },
        { provide: ToasterService, useValue: toasterMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
      ],
    });

    const component = runInInjectionContext(injector, () => new ShipmentFormComponent());
    component.ngOnInit();
    return { component, createSpy, navigateSpy, toasterMock };
  }

  it('loads party pickers and defaults pickup Company to current company without User read access (PR #70265)', () => {
    const { component } = createComponent();

    expect(component.form.get('pickupFromType')?.value).toBe('Company');
    expect(component.form.get('pickupFromId')?.value).toBe('comp-1');
    expect(component.pickupOptions()).toEqual([{ id: 'comp-1', name: 'Acme Sdn Bhd' }]);
    expect(component.deliveryOptions()).toEqual([{ id: 'cust-1', name: 'Buyer Corp' }]);
    expect(component.deliveryNotes()).toEqual([{ id: 'dn-1', name: 'DN-0001' }]);
  });

  it('switches party picker options when party type changes and submits selected IDs', () => {
    const { component, createSpy, navigateSpy } = createComponent();

    component.form.patchValue({ deliveryToType: 'Supplier' });
    component.onDeliveryTypeChange();
    expect(component.deliveryOptions()).toEqual([{ id: 'supp-1', name: 'Vendor Ltd' }]);

    component.form.patchValue({
      deliveryToId: 'supp-1',
      deliveryNoteId: 'dn-1',
      carrier: 'DHL',
    });
    component.save();

    expect(createSpy).toHaveBeenCalledWith(expect.objectContaining({
      companyId: 'comp-1',
      pickupFromType: 'Company',
      pickupFromId: 'comp-1',
      deliveryToType: 'Supplier',
      deliveryToId: 'supp-1',
      deliveryNoteIds: ['dn-1'],
      carrier: 'DHL',
    }));
    expect(navigateSpy).toHaveBeenCalledWith(['/sales/shipments', 'ship-1']);
  });
});
