import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { LedgerHealthMonitorComponent } from './ledger-health-monitor.component';
import { LedgerHealthMonitorService } from '../../proxy/accounting/ledger-health-monitor.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('LedgerHealthMonitorComponent', () => {
  it('surfaces toaster errors and resets busy flags when saveSettings or runCheck fails', () => {
    const service = {
      getSettings: vi.fn().mockReturnValue(of({ isEnabled: true, lookbackPeriodDays: 30 })),
      getRecords: vi.fn().mockReturnValue(of({ items: [] })),
      updateSettings: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Invalid lookback' } } }))),
      runCheck: vi.fn().mockReturnValue(throwError(() => ({}))),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: LedgerHealthMonitorService, useValue: service },
        { provide: ToasterService, useValue: toaster },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new LedgerHealthMonitorComponent());
    comp.saveSettings();
    expect(comp.isSaving()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Invalid lookback');

    comp.runCheck();
    expect(comp.isRunning()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('::OperationFailed');
  });

  it('surfaces toaster errors when loadSettings or loadRecords fails', () => {
    const service = {
      getSettings: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Settings load failed' } } }))),
      getRecords: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Records load failed' } } }))),
      updateSettings: vi.fn().mockReturnValue(of({})),
      runCheck: vi.fn().mockReturnValue(of({})),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: LedgerHealthMonitorService, useValue: service },
        { provide: ToasterService, useValue: toaster },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new LedgerHealthMonitorComponent());
    comp.loadSettings();
    expect(toaster.error).toHaveBeenCalledWith('Settings load failed');

    comp.loadRecords();
    expect(comp.isLoading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Records load failed');
  });
});
