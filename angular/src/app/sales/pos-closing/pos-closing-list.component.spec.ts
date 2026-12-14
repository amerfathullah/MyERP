import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext, signal } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { PosClosingListComponent } from './pos-closing-list.component';
import { PosClosingService } from '../../proxy/sales/pos-closing.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('PosClosingListComponent error surfacing', () => {
  it('surfaces nested ABP error details when loading closing entries fails', () => {
    const toaster = { success: vi.fn(), warn: vi.fn(), error: vi.fn(), info: vi.fn() };
    const injector = Injector.create({
      providers: [
        {
          provide: PosClosingService,
          useValue: {
            getList: vi.fn().mockReturnValue(
              throwError(() => ({ error: { error: { data: { detail: 'Company filter required' } } } }))
            ),
          },
        },
        { provide: ToasterService, useValue: toaster },
        { provide: CompanyContextService, useValue: { currentCompanyId: signal('comp-1') } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new PosClosingListComponent());
    comp.ngOnInit();
    expect(toaster.error).toHaveBeenCalledWith('Company filter required');
  });
});
