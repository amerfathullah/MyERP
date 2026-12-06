import { Injector, runInInjectionContext, signal } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { AddressAndContactsComponent } from './address-and-contacts.component';
import { AddressAndContactsService } from '../../../proxy/crm/address-and-contacts.service';
import { CompanyContextService } from '../../../shared/services/company-context.service';

describe('AddressAndContactsComponent', () => {
  it('shows error toast and clears loading when report fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const service = {
      getReport: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Address report failed' } } }))),
    };

    const injector = Injector.create({
      providers: [
        { provide: AddressAndContactsService, useValue: service },
        { provide: CompanyContextService, useValue: { selectedCompanyId: signal('comp-1') } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new AddressAndContactsComponent());
    comp.loadReport();

    expect(comp.loading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Address report failed');
  });
});
