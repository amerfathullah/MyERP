import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { Router } from '@angular/router';
import { ConfigStateService, LocalizationService } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { PosClosingFormComponent } from './pos-closing-form.component';
import { PosClosingService } from '../../proxy/sales/pos-closing.service';
import { PosOpeningService } from '../../proxy/sales/pos-opening.service';
import { ModeOfPaymentService } from '../../proxy/accounting/mode-of-payment.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('PosClosingFormComponent error surfacing', () => {
  it('surfaces nested ABP error details on init, opening change, and save failures', () => {
    const toaster = { success: vi.fn(), warn: vi.fn(), error: vi.fn(), info: vi.fn() };
    const closingService = {
      getUnconsolidatedInvoices: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { data: { detail: 'Shift belongs to another company' } } } }))),
      calculateExpectedAmounts: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Opening entry already closed' } } }))),
      create: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { data: { detail: 'Cash drawer variance exceeds limit' } } } }))),
    };
    const openingService = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { data: { detail: 'Opening query failed' } } } }))),
    };
    const mopService = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Payment modes unavailable' } } }))),
    };

    const injector = Injector.create({
      providers: [
        FormBuilder,
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: PosClosingService, useValue: closingService },
        { provide: PosOpeningService, useValue: openingService },
        { provide: ModeOfPaymentService, useValue: mopService },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ConfigStateService, useValue: { getOne: vi.fn().mockReturnValue({ id: 'user-1' }) } },
        { provide: ToasterService, useValue: toaster },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new PosClosingFormComponent());
    comp.ngOnInit();
    expect(toaster.error).toHaveBeenCalledWith('Opening query failed');
    expect(toaster.error).toHaveBeenCalledWith('Payment modes unavailable');

    comp.openEntries.set([{ id: 'open-1', companyId: 'comp-1', posProfileId: 'prof-1', status: 'Open' } as any]);
    comp.form.patchValue({ posOpeningEntryId: 'open-1' });
    comp.onOpeningEntryChange();
    expect(toaster.error).toHaveBeenCalledWith('Shift belongs to another company');
    expect(toaster.error).toHaveBeenCalledWith('Opening entry already closed');

    comp.paymentsArray.at(0).patchValue({ modeOfPaymentId: 'mop-cash' });
    comp.save();
    expect(toaster.error).toHaveBeenCalledWith('Cash drawer variance exceeds limit');
    expect(comp.saving()).toBe(false);

    // Explicit 0 closing amount must be preserved (not snapped back to expectedAmount)
    comp.paymentsArray.at(0).patchValue({ expectedAmount: 250, closingAmount: 0 });
    comp.updateDifference(0);
    expect(comp.paymentsArray.at(0).get('closingAmount')?.value).toBe(0);
    expect(comp.paymentsArray.at(0).get('difference')?.value).toBe(-250);

    // Save sends isClosingAmountExplicit: true so backend preserves 0 shortage
    comp.save();
    expect(closingService.create).toHaveBeenLastCalledWith(expect.objectContaining({
      payments: [
        expect.objectContaining({
          modeOfPaymentId: 'mop-cash',
          expectedAmount: 250,
          closingAmount: 0,
          isClosingAmountExplicit: true,
        }),
      ],
    }));
  });
});
