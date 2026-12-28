import { describe, it, expect } from 'vitest';
import { FormBuilder } from '@angular/forms';
import { TaxCalculationService } from './tax-calculation.service';

describe('TaxCalculationService', () => {
  const service = new TaxCalculationService();

  describe('calculateItemAmount', () => {
    it('should calculate simple amount without discount', () => {
      const result = service.calculateItemAmount({ qty: 10, rate: 50 });
      expect(result.amount).toBe(500);
      expect(result.discountPercent).toBe(0);
      expect(result.discountAmount).toBe(0);
    });

    it('should apply percentage discount', () => {
      const result = service.calculateItemAmount({ qty: 5, rate: 100, discountPercent: 10 });
      expect(result.amount).toBe(450); // 500 - 10% = 450
      expect(result.discountAmount).toBe(50);
    });

    it('should handle zero quantity', () => {
      const result = service.calculateItemAmount({ qty: 0, rate: 100 });
      expect(result.amount).toBe(0);
    });

    it('should handle 100% discount', () => {
      const result = service.calculateItemAmount({ qty: 2, rate: 50, discountPercent: 100 });
      expect(result.amount).toBe(0);
      expect(result.discountAmount).toBe(100);
    });

    it('should round to 2 decimal places', () => {
      const result = service.calculateItemAmount({ qty: 3, rate: 33.33, discountPercent: 0 });
      expect(result.amount).toBe(99.99);
    });
  });

  describe('calculateNetTotal', () => {
    it('should sum all item amounts', () => {
      const items = [
        { qty: 2, rate: 100 },
        { qty: 3, rate: 50 },
      ];
      expect(service.calculateNetTotal(items)).toBe(350);
    });

    it('should return 0 for empty items', () => {
      expect(service.calculateNetTotal([])).toBe(0);
    });

    it('should account for discounts', () => {
      const items = [
        { qty: 1, rate: 100, discountPercent: 20 }, // 80
        { qty: 1, rate: 200 }, // 200
      ];
      expect(service.calculateNetTotal(items)).toBe(280);
    });
  });

  describe('calculateTaxes', () => {
    it('should calculate tax on net total', () => {
      const taxes = service.calculateTaxes(1000, [
        { taxName: 'SST', rate: 6, chargeType: 'OnNetTotal' },
      ]);
      expect(taxes.length).toBe(1);
      expect(taxes[0].taxAmount).toBe(60);
      expect(taxes[0].total).toBe(1060);
    });

    it('should cascade on previous row total', () => {
      const taxes = service.calculateTaxes(1000, [
        { taxName: 'SST', rate: 10, chargeType: 'OnNetTotal' },
        { taxName: 'Service Tax', rate: 5, chargeType: 'OnPreviousRowTotal' },
      ]);
      expect(taxes[0].taxAmount).toBe(100); // 10% of 1000
      expect(taxes[0].total).toBe(1100);
      expect(taxes[1].taxAmount).toBe(55); // 5% of 1100
      expect(taxes[1].total).toBe(1155);
    });

    it('should handle actual (fixed) amounts', () => {
      const taxes = service.calculateTaxes(500, [
        { taxName: 'Stamp Duty', rate: 0, chargeType: 'Actual', actualAmount: 10 },
      ]);
      expect(taxes[0].taxAmount).toBe(10);
      expect(taxes[0].total).toBe(510);
    });

    it('should handle zero tax rate', () => {
      const taxes = service.calculateTaxes(1000, [
        { taxName: 'Exempt', rate: 0, chargeType: 'OnNetTotal' },
      ]);
      expect(taxes[0].taxAmount).toBe(0);
      expect(taxes[0].total).toBe(1000);
    });

    it('should return empty array for no tax rules', () => {
      const taxes = service.calculateTaxes(1000, []);
      expect(taxes.length).toBe(0);
    });
  });

  describe('calculate (full pipeline)', () => {
    it('should calculate complete invoice with SST 6%', () => {
      const result = service.calculate(
        [{ qty: 10, rate: 100 }],
        [{ taxName: 'SST', rate: 6, chargeType: 'OnNetTotal' }]
      );
      expect(result.netTotal).toBe(1000);
      expect(result.totalTax).toBe(60);
      expect(result.grandTotal).toBe(1060);
    });

    it('should handle multi-item with discount + tax', () => {
      const result = service.calculate(
        [
          { qty: 5, rate: 200, discountPercent: 10 }, // 900
          { qty: 2, rate: 150 }, // 300
        ],
        [{ taxName: 'SST', rate: 6, chargeType: 'OnNetTotal' }]
      );
      expect(result.netTotal).toBe(1200);
      expect(result.totalTax).toBe(72);
      expect(result.grandTotal).toBe(1272);
    });

    it('should handle zero items', () => {
      const result = service.calculate([], [{ taxName: 'SST', rate: 6, chargeType: 'OnNetTotal' }]);
      expect(result.netTotal).toBe(0);
      expect(result.totalTax).toBe(0);
      expect(result.grandTotal).toBe(0);
    });

    it('should handle multiple tax lines (cascading)', () => {
      const result = service.calculate(
        [{ qty: 1, rate: 1000 }],
        [
          { taxName: 'SST', rate: 10, chargeType: 'OnNetTotal' },
          { taxName: 'Cess', rate: 1, chargeType: 'OnPreviousRowTotal' },
        ]
      );
      expect(result.netTotal).toBe(1000);
      expect(result.taxLines[0].taxAmount).toBe(100);
      expect(result.taxLines[1].taxAmount).toBe(11); // 1% of 1100
      expect(result.totalTax).toBe(111);
      expect(result.grandTotal).toBe(1111);
    });
  });

  describe('getTotalForDiscountAmount (ERPNext PR #70471)', () => {
    it('excludes Actual charge share carried through an intermediate OnNetTotal row', () => {
      const taxLines = [
        { taxName: 'Freight', rate: 0, chargeType: 'Actual' as const, taxAmount: 20, total: 1020 },
        { taxName: 'SST', rate: 10, chargeType: 'OnNetTotal' as const, taxAmount: 100, total: 1120 },
        {
          taxName: 'Surcharge',
          rate: 5,
          chargeType: 'OnPreviousRowTotal' as const,
          rowId: 2,
          taxAmount: 56,
          total: 1176,
        },
      ];

      expect(service.getTotalForDiscountAmount(1000, 1176, 'Grand Total', taxLines)).toBe(1155);
      expect(service.getTotalForDiscountAmount(1000, 1176, 'Net Total', taxLines)).toBe(1000);
    });
  });

  describe('shouldAdjustGrandTotalForInclusiveTax (ERPNext PR #70474)', () => {
    it('skips inclusive grand total adjustment when discount applies on Net Total', () => {
      expect(service.shouldAdjustGrandTotalForInclusiveTax(true, 'Net Total')).toBe(false);
      expect(service.shouldAdjustGrandTotalForInclusiveTax(true, 'NetTotal')).toBe(false);
      expect(service.shouldAdjustGrandTotalForInclusiveTax(true, 'Grand Total')).toBe(true);
      expect(service.shouldAdjustGrandTotalForInclusiveTax(false, 'Net Total')).toBe(true);
    });
  });

  describe('calculateDocument', () => {
    const fb = new FormBuilder();
    const row = (value: Record<string, unknown>) => fb.group(value);
    const sst = [{ taxName: 'SST', rate: 6, chargeType: 'OnNetTotal' as const }];

    it('shrinks net and tax together for a Grand Total discount, like the server', () => {
      const totals = service.calculateDocument([row({ qty: 1, rate: 1000 })], sst, {
        discount: { applyOn: 'GrandTotal', ratio: 0.1 },
      });

      expect(totals).toMatchObject({ subtotal: 1000, discountAmount: 106, netTotal: 900, totalTax: 54, grandTotal: 954 });
      expect(totals.taxLines[0].taxAmount).toBe(54);
      // The server applies the discount itself, so rows are sent before it
      expect(totals.rows).toEqual([{ unitPrice: 1000, taxAmount: 60 }]);
    });

    it('applies a Net Total amount and never goes below zero', () => {
      const rows = [row({ qty: 1, rate: 1000 })];
      expect(service.calculateDocument(rows, sst, { discount: { applyOn: 'NetTotal', amount: 100 } }).grandTotal).toBe(954);
      expect(service.calculateDocument(rows, sst, { discount: { applyOn: 'NetTotal', amount: 5000 } }).grandTotal).toBe(0);
    });

    it('spreads tax over rows without losing a cent', () => {
      const totals = service.calculateDocument([1, 2, 3].map(() => row({ quantity: 1, unitPrice: 33.33 })), sst);
      expect(totals.totalTax).toBe(6);
      expect(totals.rows.map(r => r.taxAmount)).toEqual([2, 2, 2]);
      expect(service.spread(0.1, [1, 1, 1]).reduce((a, b) => a + b, 0)).toBeCloseTo(0.1, 10);
    });

    it('keeps the tax of copied rows, following quantity changes and returns', () => {
      const source = { quantity: 4, unitPrice: 250, taxAmount: 60 };
      const taxRatio = service.getTaxRatio(source);
      const totals = service.calculateDocument([row({ qty: -1, rate: 250, taxRatio })], [], {
        discount: { applyOn: 'GrandTotal', ratio: service.getDiscountRatio({ discountAmount: 106, applyDiscountOn: 'GrandTotal', items: [source] }) },
      });
      expect(totals).toMatchObject({ discountAmount: -26.5, netTotal: -225, totalTax: -13.5, grandTotal: -238.5 });
    });

    it('sends the price before a pricing rule that the server applies again, and after a typed discount', () => {
      const byRule = row({ qty: 1, rate: 100, discountPercent: 10, pricingRulePercent: 10 });
      const typed = row({ qty: 1, rate: 100, discountPercent: 10 });
      const selling = service.calculateDocument([byRule, typed], [], { serverAppliesPricingRules: true });
      expect(selling.rows.map(r => r.unitPrice)).toEqual([100, 90]);
      expect(selling.netTotal).toBe(180);
      expect(service.calculateDocument([byRule], []).rows[0].unitPrice).toBe(90);
    });

    it('takes inclusive tax out of the price', () => {
      const rules = service.toTaxRules([{ chargeType: 'On Net Total', rate: 6, includedInPrintRate: true }]);
      const totals = service.calculateDocument([row({ qty: 1000, rate: 100 })], rules);
      expect(totals.grandTotal).toBe(100000);
      expect(totals.netTotal).toBe(94339.6);
      expect(totals.rows[0].unitPrice).toBe(94.3396);
    });

    it('maps template rows: charge types, zero-based references, valuation rows', () => {
      const rules = service.toTaxRules([
        { chargeType: 'On Net Total', rate: 10 },
        { chargeType: 'On Previous Row Amount', rate: 50, referenceRowIndex: 0 },
        { chargeType: 'Actual', rate: 7 },
        { chargeType: 'On Item Quantity', rate: 2 },
        { chargeType: 'Actual', rate: 99, taxCategory: 'Valuation' },
      ]);
      const totals = service.calculateDocument([row({ qty: 2, rate: 50 })], rules);
      expect(totals.taxLines.map(t => t.taxAmount)).toEqual([10, 5, 7, 4]);
      expect(totals.grandTotal).toBe(126);
    });

    it('picks the one tax category rule in force', () => {
      const rules = [
        { rate: 6, isActive: true, effectiveFrom: '2018-09-01T00:00:00', effectiveTo: '2024-02-29T00:00:00' },
        { rate: 8, isActive: true, effectiveFrom: '2024-03-01T00:00:00', effectiveTo: null },
        { rate: 9, isActive: false, effectiveFrom: '2024-03-01T00:00:00' },
      ];
      expect(service.getApplicableTaxRules(rules, '2026-12-28').map(r => r.rate)).toEqual([8]);
      expect(service.getApplicableTaxRules(rules, '2024-02-29').map(r => r.rate)).toEqual([6]);
    });
  });
});
