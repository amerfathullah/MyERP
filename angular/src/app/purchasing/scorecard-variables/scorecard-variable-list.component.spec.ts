import { Injector, runInInjectionContext } from '@angular/core';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { ScorecardVariableListComponent } from './scorecard-variable-list.component';
import { SupplierScorecardVariableService } from '../../proxy/purchasing/supplier-scorecard-variable.service';

describe('ScorecardVariableListComponent', () => {
  it('surfaces toaster error when loading variables fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const service = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Variables load failed' } } }))),
    };

    const injector = Injector.create({
      providers: [
        { provide: SupplierScorecardVariableService, useValue: service },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ScorecardVariableListComponent());
    comp.load();

    expect(toaster.error).toHaveBeenCalledWith('Variables load failed');
  });
});
