import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { AccountClosingBalanceComponent } from './account-closing-balance.component';
import { AccountClosingBalanceService } from '../../proxy/accounting/account-closing-balance.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('AccountClosingBalanceComponent', () => {
  it('surfaces toaster error and resets isRebuilding when rebuild fails', () => {
    const service = {
      getStatus: vi.fn().mockReturnValue(of({})),
      getList: vi.fn().mockReturnValue(of([])),
      rebuild: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Period locked' } } }))),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: AccountClosingBalanceService, useValue: service },
        { provide: ToasterService, useValue: toaster },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new AccountClosingBalanceComponent());
    comp.period = '2026-11';
    comp.closingDate = '2026-11-30';

    comp.rebuild();

    expect(comp.isRebuilding()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Period locked');
  });

  it('surfaces toaster errors when loadStatus or loadBalances fails', () => {
    const service = {
      getStatus: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Status failed' } } }))),
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Load failed' } } }))),
      rebuild: vi.fn().mockReturnValue(of(0)),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: AccountClosingBalanceService, useValue: service },
        { provide: ToasterService, useValue: toaster },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new AccountClosingBalanceComponent());
    comp.period = '2026-11';

    comp.loadStatus();
    expect(toaster.error).toHaveBeenCalledWith('Status failed');

    comp.loadBalances();
    expect(comp.isLoading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Load failed');
  });

  it('surfaces nested ABP detail/reason when rebuild fails', () => {
    const service = {
      getStatus: vi.fn().mockReturnValue(of({})),
      getList: vi.fn().mockReturnValue(of([])),
      rebuild: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { data: { detail: 'Fiscal year closed before closing date' } } } })),
      ),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: AccountClosingBalanceService, useValue: service },
        { provide: ToasterService, useValue: toaster },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new AccountClosingBalanceComponent());
    comp.period = '2026-11';
    comp.closingDate = '2026-11-30';
    comp.rebuild();

    expect(comp.isRebuilding()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Fiscal year closed before closing date');
  });
});
