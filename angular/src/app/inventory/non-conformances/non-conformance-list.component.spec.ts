import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { NonConformanceListComponent } from './non-conformance-list.component';
import { QualityManagementService } from '../../proxy/inventory/quality-management.service';

describe('NonConformanceListComponent', () => {
  it('surfaces toaster error and clears loading when loading non-conformances fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: QualityManagementService, useValue: { getNonConformanceList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'NC load failed' } } }))) } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new NonConformanceListComponent());
    comp.ngOnInit();

    expect(comp.isLoading).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('NC load failed');
  });
});
