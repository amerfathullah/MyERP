import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { DunningFormComponent } from './dunning-form.component';
import { DunningService } from '../../proxy/sales/dunning.service';
import { DunningTypeService } from '../../proxy/sales/dunning-type.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { PaymentReconciliationService } from '../../proxy/accounting/payment-reconciliation.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('DunningFormComponent', () => {
  it('surfaces toaster error and clears fetchingInvoices when overdue invoice lookup fails', () => {
    const paymentReconciliationMock = {
      getOutstandingInvoices: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Ledger unavailable' } } }))),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: DunningService, useValue: {} },
        { provide: DunningTypeService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CustomerService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: PaymentReconciliationService, useValue: paymentReconciliationMock },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ToasterService, useValue: toasterMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new DunningFormComponent());
    comp.form.patchValue({ customerId: 'cust-1' });

    comp.fetchOverdueInvoices();

    expect(comp.fetchingInvoices()).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('Ledger unavailable');
  });
});
