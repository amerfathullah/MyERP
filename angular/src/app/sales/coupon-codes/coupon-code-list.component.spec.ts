import { describe, it, expect, vi, beforeEach } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { CouponCodeListComponent } from './coupon-code-list.component';
import { CouponCodeService } from '../../proxy/sales/coupon-code.service';
import { PricingRuleService } from '../../proxy/sales/pricing-rule.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('CouponCodeListComponent', () => {
  let couponMock: any;
  let toasterMock: any;

  function createComponent(): CouponCodeListComponent {
    const injector = Injector.create({
      providers: [
        { provide: CouponCodeService, useValue: couponMock },
        { provide: PricingRuleService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CustomerService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) } },
      ],
    });
    return runInInjectionContext(injector, () => new CouponCodeListComponent());
  }

  beforeEach(() => {
    couponMock = {
      getList: vi.fn().mockReturnValue(of({ items: [{ id: 'cp-1', code: 'SAVE10', used: 2 }], totalCount: 1 })),
      reverseUsage: vi.fn().mockReturnValue(of(void 0)),
      validateAndApply: vi.fn().mockReturnValue(of('"pr-rule-1"')),
      validatePreview: vi.fn().mockReturnValue(of({ isValid: true, couponCode: 'SAVE10', pricingRuleTitle: '10% Off', discountPercentage: 10 })),
      create: vi.fn().mockReturnValue(of({ id: 'cp-2' })),
      update: vi.fn().mockReturnValue(of({ id: 'cp-1' })),
      toggle: vi.fn().mockReturnValue(of(void 0)),
      delete: vi.fn().mockReturnValue(of(void 0)),
    };
    toasterMock = { success: vi.fn(), error: vi.fn() };
  });

  it('reverses coupon usage by coupon code (not id) and reloads list with 0-based pagination', () => {
    const comp = createComponent();
    comp.reverseUsage({ id: 'cp-1', code: 'SAVE10', used: 2 });

    expect(couponMock.reverseUsage).toHaveBeenCalledWith('SAVE10');
    expect(toasterMock.success).toHaveBeenCalledWith('::SuccessfullyUpdated');
    expect(couponMock.getList).toHaveBeenCalledWith(expect.objectContaining({ skipCount: 0, companyId: 'comp-1' }));
  });

  it('validates preview without mutating and applies coupon for customer/date', () => {
    const comp = createComponent();
    comp.testCouponCode = ' SAVE10 ';
    comp.testCustomerId = 'cust-1';
    comp.testDate = '2026-11-16';

    comp.validatePreview();
    expect(couponMock.validatePreview).toHaveBeenCalledWith('SAVE10', 'cust-1', '2026-11-16');
    expect(comp.previewResult()?.isValid).toBe(true);

    comp.validateAndApply();
    expect(couponMock.validateAndApply).toHaveBeenCalledWith('SAVE10', 'cust-1', '2026-11-16');
    expect(comp.appliedPricingRuleId()).toBe('pr-rule-1');
    expect(comp.validatingCoupon()).toBe(false);
    expect(toasterMock.success).toHaveBeenCalledWith('::SuccessfullyUpdated');
  });

  it('supports inline editing and updates existing coupon via UpdateCouponCodeDto', () => {
    const comp = createComponent();
    comp.startEdit({
      id: 'cp-1',
      code: 'SAVE10',
      couponName: 'Save 10',
      couponType: 0,
      pricingRuleId: 'pr-1',
      maximumUse: 50,
      maximumUsePerCustomer: 2,
    });
    expect(comp.editingId).toBe('cp-1');
    comp.form.maximumUsePerCustomer = 3;
    comp.saveForm();

    expect(couponMock.update).toHaveBeenCalledWith('cp-1', expect.objectContaining({
      couponName: 'Save 10',
      pricingRuleId: 'pr-1',
      maximumUse: 50,
      maximumUsePerCustomer: 3,
    }));
    expect(toasterMock.success).toHaveBeenCalledWith('::SuccessfullyUpdated');
  });

  it('surfaces backend error detail and clears validating flag on invalid coupon', () => {
    couponMock.validateAndApply.mockReturnValue(throwError(() => ({ error: { error: { data: { detail: 'Coupon expired' } } } })));
    const comp = createComponent();
    comp.testCouponCode = 'OLD';
    comp.testCustomerId = 'cust-1';

    comp.validateAndApply();

    expect(comp.validatingCoupon()).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('Coupon expired');
  });

  it('surfaces error toast when create, toggle, or delete fails', () => {
    couponMock.create.mockReturnValueOnce(throwError(() => ({ error: { error: { message: 'Duplicate code' } } })));
    couponMock.toggle.mockReturnValueOnce(throwError(() => ({})));
    couponMock.delete.mockReturnValueOnce(throwError(() => ({ error: { error: { data: { detail: 'In use' } } } })));
    const comp = createComponent();

    comp.create();
    comp.toggle({ id: 'cp-1', isEnabled: true } as any);
    comp.remove({ id: 'cp-1' } as any);

    expect(toasterMock.error).toHaveBeenCalledWith('Duplicate code');
    expect(toasterMock.error).toHaveBeenCalledWith('::OperationFailed');
    expect(toasterMock.error).toHaveBeenCalledWith('In use');
  });
});
