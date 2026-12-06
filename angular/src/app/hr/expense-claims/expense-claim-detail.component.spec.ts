import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { LocalizationService } from '@abp/ng.core';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { ExpenseClaimDetailComponent } from './expense-claim-detail.component';
import { ExpenseClaimService } from '../../proxy/human-resources/expense-claim.service';

describe('ExpenseClaimDetailComponent', () => {
  it('shows error toast when loading expense claim fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const service = {
      get: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Claim load failed' } } }))),
    };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'claim-1' } } } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ExpenseClaimService, useValue: service },
        { provide: ToasterService, useValue: toaster },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ExpenseClaimDetailComponent());
    comp.load();

    expect(toaster.error).toHaveBeenCalledWith('Claim load failed');
  });
});
