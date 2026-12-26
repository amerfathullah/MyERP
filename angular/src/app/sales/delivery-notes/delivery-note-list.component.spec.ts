import { describe, it, expect, vi, beforeEach } from 'vitest';
import { Injector, runInInjectionContext, signal } from '@angular/core';
import { Router } from '@angular/router';
import { LocalizationService } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { DeliveryNoteListComponent } from './delivery-note-list.component';
import { DeliveryNoteStore } from '../store/delivery-note.store';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { SalesInvoiceService } from '../../proxy/sales/sales-invoice.service';
import { DeliveryNoteService } from '../../proxy/sales/delivery-note.service';

describe('DeliveryNoteListComponent', () => {
  let storeMock: any;
  let dnServiceMock: any;
  let toasterMock: any;

  function createComponent(): DeliveryNoteListComponent {
    const injector = Injector.create({
      providers: [
        { provide: DeliveryNoteStore, useValue: storeMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: signal('comp-1') } },
        { provide: SalesInvoiceService, useValue: { createFromDeliveryNotes: vi.fn() } },
        { provide: DeliveryNoteService, useValue: dnServiceMock },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ToasterService, useValue: toasterMock },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });
    return runInInjectionContext(injector, () => new DeliveryNoteListComponent());
  }

  beforeEach(() => {
    storeMock = {
      entities: signal([]),
      totalCount: signal(0),
      isLoading: signal(false),
      load: vi.fn(),
    };
    dnServiceMock = {
      recalculateReturnedDeliveryNotesBillingStatus: vi.fn().mockReturnValue(of(3)),
    };
    toasterMock = { success: vi.fn(), error: vi.fn(), info: vi.fn(), warn: vi.fn() };
  });

  it('recalculates returned delivery notes billing status and reloads list', () => {
    const comp = createComponent();

    comp.recalculateReturnedBillingStatus();

    expect(dnServiceMock.recalculateReturnedDeliveryNotesBillingStatus).toHaveBeenCalledTimes(1);
    expect(comp.isRecalculatingBilling()).toBe(false);
    expect(toasterMock.success).toHaveBeenCalledWith('::ReturnedBillingUpdated (3)');
    expect(storeMock.load).toHaveBeenCalledTimes(1);
  });

  it('resets loading flag and shows error toast on failure', () => {
    dnServiceMock.recalculateReturnedDeliveryNotesBillingStatus.mockReturnValue(
      throwError(() => ({ error: { error: { message: 'Recalc failed' } } }))
    );
    const comp = createComponent();

    comp.recalculateReturnedBillingStatus();

    expect(comp.isRecalculatingBilling()).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('Recalc failed');
  });

  it('uses active company currency fallback and surfaces nested ABP error details on bulk submit and invoice creation', () => {
    const salesInvoiceServiceMock = {
      createFromDeliveryNotes: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { data: { detail: 'Delivery notes span multiple customers' } } } }))
      ),
    };
    dnServiceMock.bulkSubmit = vi.fn().mockReturnValue(
      throwError(() => ({ error: { error: { data: { detail: 'Insufficient stock in warehouse' } } } }))
    );
    storeMock.entities.set([{ id: 'dn-1', status: 'Draft', customerId: 'cust-1' }]);

    const injector = Injector.create({
      providers: [
        { provide: DeliveryNoteStore, useValue: storeMock },
        {
          provide: CompanyContextService,
          useValue: { currentCompanyId: signal('comp-1'), currentCurrency: signal('SGD') },
        },
        { provide: SalesInvoiceService, useValue: salesInvoiceServiceMock },
        { provide: DeliveryNoteService, useValue: dnServiceMock },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ToasterService, useValue: toasterMock },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });
    const comp = runInInjectionContext(injector, () => new DeliveryNoteListComponent());
    comp.selectedDnIds.set(new Set(['dn-1']));

    comp.bulkSubmitSelected();
    expect(toasterMock.error).toHaveBeenLastCalledWith('Insufficient stock in warehouse');
    expect(comp.isSubmitting()).toBe(false);

    comp.createInvoiceFromSelected();
    expect(salesInvoiceServiceMock.createFromDeliveryNotes).toHaveBeenCalledWith(
      expect.objectContaining({ currencyCode: 'SGD' })
    );
    expect(toasterMock.error).toHaveBeenLastCalledWith('Delivery notes span multiple customers');
    expect(comp.isCreatingInvoice()).toBe(false);
  });

  it('creates Delivery Trip from selected Delivery Notes in their company and warns on mixed companies (PR #65580)', () => {
    const routerMock = { navigate: vi.fn() };
    storeMock.entities.set([
      { id: 'dn-1', status: 'Submitted', companyId: 'co-east' },
      { id: 'dn-2', status: 'Submitted', companyId: 'co-east' },
      { id: 'dn-3', status: 'Submitted', companyId: 'co-west' },
    ]);

    const injector = Injector.create({
      providers: [
        { provide: DeliveryNoteStore, useValue: storeMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: signal('co-active') } },
        { provide: SalesInvoiceService, useValue: { createFromDeliveryNotes: vi.fn() } },
        { provide: DeliveryNoteService, useValue: dnServiceMock },
        { provide: Router, useValue: routerMock },
        { provide: ToasterService, useValue: toasterMock },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });
    const comp = runInInjectionContext(injector, () => new DeliveryNoteListComponent());

    // Same-company selection navigates with the DN's companyId (not active company)
    comp.selectedDnIds.set(new Set(['dn-1', 'dn-2']));
    comp.createDeliveryTripFromSelected();
    expect(routerMock.navigate).toHaveBeenCalledWith(['/inventory/delivery-trips/new'], {
      queryParams: { companyId: 'co-east', deliveryNoteIds: 'dn-1,dn-2' },
    });

    // Mixed-company selection warns and does not navigate
    routerMock.navigate.mockClear();
    comp.selectedDnIds.set(new Set(['dn-1', 'dn-3']));
    comp.createDeliveryTripFromSelected();
    expect(routerMock.navigate).not.toHaveBeenCalled();
    expect(toasterMock.warn).toHaveBeenCalledWith('::SelectDocumentsFromSameCompany');
  });
});
