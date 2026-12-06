import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { AssetCapitalizationListComponent } from './asset-capitalization-list.component';
import { AssetCapitalizationService } from '../../proxy/assets/asset-capitalization.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('AssetCapitalizationListComponent', () => {
  it('surfaces toaster error and resets isLoading when loadData fails', () => {
    const service = {
      getList: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'Capitalizations failed' } } }))
      ),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: AssetCapitalizationService, useValue: service },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new AssetCapitalizationListComponent());
    comp.loadData();

    expect(comp.isLoading).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Capitalizations failed');
  });
});
