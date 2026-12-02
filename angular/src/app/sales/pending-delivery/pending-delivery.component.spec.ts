import { Injector, runInInjectionContext } from '@angular/core';
import { Router } from '@angular/router';
import { LocalizationService } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { PendingDeliveryService } from '../../proxy/sales/pending-delivery.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { PendingDeliveryComponent } from './pending-delivery.component';

describe('PendingDeliveryComponent', () => {
  it('surfaces error toast and clears loading when loadReport fails', () => {
    const service = {
      getReport: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'Pending delivery report failed' } } }))
      ),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: PendingDeliveryService, useValue: service },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ToasterService, useValue: toaster },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new PendingDeliveryComponent());
    comp.loadReport();

    expect(comp.loading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Pending delivery report failed');
  });
});
