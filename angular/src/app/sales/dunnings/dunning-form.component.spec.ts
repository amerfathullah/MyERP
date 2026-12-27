import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { DunningFormComponent } from './dunning-form.component';
import { DunningService } from '../../proxy/sales/dunning.service';
import { DunningTypeService } from '../../proxy/sales/dunning-type.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { AccountService } from '../../proxy/accounting/account.service';
import { CostCenterService } from '../../proxy/accounting/cost-center.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

const failure = (message: string) => throwError(() => ({ error: { error: { message } } }));

describe('DunningFormComponent', () => {
  const lookup = [
    { salesInvoiceId: 'si-1', paymentScheduleId: 'ps-1', invoiceNumber: 'SI-001', currency: 'USD', exchangeRate: 5, dueDate: '2026-11-10T00:00:00', outstandingAmount: 1000, overdueDays: 40, interestFrom: '2026-12-10T00:00:00', dunningLevel: 2 },
    { salesInvoiceId: 'si-1', paymentScheduleId: 'ps-2', invoiceNumber: 'SI-001', currency: 'USD', exchangeRate: 5, dueDate: '2026-12-10T00:00:00', outstandingAmount: 500, overdueDays: 10, interestFrom: null, dunningLevel: 1 },
    { salesInvoiceId: 'si-2', paymentScheduleId: null, invoiceNumber: 'SI-002', currency: 'MYR', exchangeRate: 1, dueDate: '2026-12-01T00:00:00', outstandingAmount: 70, overdueDays: 19, interestFrom: null, dunningLevel: 1 },
  ];
  const type = { id: 'dt-1', dunningTypeName: 'First', isDefault: true, dunningFee: 50, rateOfInterest: 36.5, letterText: [{ language: 'en' }, { language: 'ms' }] };

  function setup(options: { queryParams?: Record<string, string>; id?: string; service?: Record<string, unknown> } = {}) {
    const service = {
      getOverduePayments: vi.fn().mockReturnValue(of(lookup)),
      create: vi.fn().mockReturnValue(of({ id: 'd-new' })),
      update: vi.fn().mockReturnValue(of({ id: 'd-1' })),
      get: vi.fn(),
      ...options.service,
    };
    const typeService = { getList: vi.fn().mockReturnValue(of({ items: [type] })) };
    const router = { navigate: vi.fn() };
    const toaster = { success: vi.fn(), error: vi.fn() };
    const emptyList = { getList: vi.fn().mockReturnValue(of({ items: [] })) };
    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: DunningService, useValue: service },
        { provide: DunningTypeService, useValue: typeService },
        { provide: CustomerService, useValue: emptyList },
        { provide: AccountService, useValue: emptyList },
        { provide: CostCenterService, useValue: emptyList },
        { provide: Router, useValue: router },
        { provide: ActivatedRoute, useValue: { snapshot: { queryParams: options.queryParams ?? {}, paramMap: { get: () => options.id ?? null } } } },
        { provide: ToasterService, useValue: toaster },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
      ],
    });
    const comp = runInInjectionContext(injector, () => new DunningFormComponent());
    comp.ngOnInit();
    comp.form.patchValue({ postingDate: '2026-12-20' });
    return { comp, service, typeService, router, toaster };
  }

  it('surfaces toaster error and stops the spinner when the lookup fails', () => {
    const { comp, toaster } = setup({ service: { getOverduePayments: vi.fn().mockReturnValue(failure('Ledger unavailable')) } });
    comp.form.patchValue({ customerId: 'cust-1' });
    comp.fetchOverduePayments();

    expect(comp.fetching()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Ledger unavailable');
  });

  it('charges interest only from the last paid notice (ERPNext PR #71704)', () => {
    const { comp } = setup();
    // 36.5% a year is 0.1% a day: 10 days since the last paid notice, not 40 since the due date
    expect(comp.calculateInterest(lookup[0])).toBe(10);
    expect(comp.calculateInterest(lookup[1])).toBe(5);
  });

  it('pre-fills the customer from query params and loads overdue payments', () => {
    const { comp, service, typeService } = setup({ queryParams: { customerId: 'cust-7', companyId: 'co-9' } });

    expect(comp.form.value.customerId).toBe('cust-7');
    expect(typeService.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'co-9' }));
    expect(service.getOverduePayments).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'co-9', customerId: 'cust-7' }));
  });

  it('puts one currency on a notice and converts the fee of the type into it', () => {
    const { comp } = setup();
    comp.form.patchValue({ customerId: 'cust-1' });
    comp.onCustomerChanged();

    expect(comp.selectedRows().map(r => r.key)).toEqual(['ps-1', 'ps-2']);
    expect(comp.canSelect(comp.rows()[2])).toBe(false);
    expect(comp.typeFee()).toBe(10);
    expect(comp.grandTotal()).toBe(1525);

    comp.toggle('ps-1');
    comp.toggle('ps-2');
    comp.toggle('si-2');
    expect(comp.currency()).toBe('MYR');
    expect(comp.typeFee()).toBe(50);
  });

  it('sends installments, leaves blank charges to the type and opens the new notice', () => {
    const { comp, service, router } = setup();
    comp.form.patchValue({ customerId: 'cust-1' });
    comp.onCustomerChanged();
    comp.toggle('ps-2');
    comp.save();

    expect(service.create).toHaveBeenCalledTimes(1);
    const dto = service.create.mock.calls[0][0];
    expect(dto).toMatchObject({ companyId: 'co-1', dunningTypeId: 'dt-1', currency: 'USD', dunningFee: null, interestRatePerAnnum: null });
    expect(dto.overduePayments).toEqual([expect.objectContaining({ salesInvoiceId: 'si-1', paymentScheduleId: 'ps-1', outstandingAmount: 1000 })]);
    expect(router.navigate).toHaveBeenCalledWith(['/sales/dunnings', 'd-new']);
  });

  it('edits a draft with its own rows, charges and letter', () => {
    const get = vi.fn().mockReturnValue(of({
      id: 'd-1', companyId: 'co-5', customerId: 'cust-1', postingDate: '2026-12-20T00:00:00', dunningTypeId: 'dt-1',
      dunningFee: 0, rateOfInterest: 12, bodyText: 'Pay now', overduePayments: [{ salesInvoiceId: 'si-2', paymentScheduleId: null }],
    }));
    const { comp, service } = setup({ id: 'd-1', service: { get } });

    expect(service.getOverduePayments).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'co-5', dunningId: 'd-1' }));
    expect(comp.selectedRows().map(r => r.key)).toEqual(['si-2']);
    comp.save();
    expect(service.create).not.toHaveBeenCalled();
    expect(service.update).toHaveBeenCalledWith('d-1', expect.objectContaining({ dunningFee: 0, interestRatePerAnnum: 12, bodyText: 'Pay now', currency: 'MYR' }));
  });

  it('keeps the form open and shows the backend error when saving fails', () => {
    const { comp, toaster } = setup({ service: { create: vi.fn().mockReturnValue(failure('Dunning failed')) } });
    comp.form.patchValue({ customerId: 'cust-1' });
    comp.onCustomerChanged();
    comp.save();

    expect(comp.saving).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Dunning failed');
  });
});
