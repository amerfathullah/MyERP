import { Injectable } from '@angular/core';

export interface InvoiceItemCalc {
  qty: number;
  rate: number;
  discountPercent: number;
  discountAmount: number;
  amount: number;
}

export type TaxChargeType =
  | 'OnNetTotal'
  | 'OnPreviousRowAmount'
  | 'OnPreviousRowTotal'
  | 'OnItemQuantity'
  | 'Actual';

export interface TaxLine {
  taxName: string;
  rate: number;
  chargeType: TaxChargeType;
  taxAmount: number;
  total: number;
  rowId?: number;
  addDeductTax?: 'Add' | 'Deduct';
  category?: 'Total' | 'Valuation' | 'Valuation and Total';
  includedInPrintRate?: boolean;
}

export interface TaxRuleDto {
  taxName: string;
  rate: number;
  chargeType: TaxChargeType;
  actualAmount?: number;
  rowId?: number;
  addDeductTax?: 'Add' | 'Deduct';
  category?: 'Total' | 'Valuation' | 'Valuation and Total';
  includedInPrintRate?: boolean;
}

export interface TaxCalculationResult {
  netTotal: number;
  taxLines: TaxLine[];
  totalTax: number;
  grandTotal: number;
}

/**
 * Replaces erpnext/public/js/controllers/taxes_and_totals.js
 * Handles item amount calculation, tax cascade, and grand total computation.
 */
@Injectable({ providedIn: 'root' })
export class TaxCalculationService {

  /**
   * Calculate individual item amounts.
   * amount = (qty * rate) - discount
   */
  calculateItemAmount(item: { qty: number; rate: number; discountPercent?: number }): InvoiceItemCalc {
    const grossAmount = item.qty * item.rate;
    const discountPercent = item.discountPercent ?? 0;
    const discountAmount = grossAmount * (discountPercent / 100);
    const amount = grossAmount - discountAmount;

    return {
      qty: item.qty,
      rate: item.rate,
      discountPercent,
      discountAmount: Math.round(discountAmount * 100) / 100,
      amount: Math.round(amount * 100) / 100,
    };
  }

  /**
   * Calculate net total from all line items.
   */
  calculateNetTotal(items: Array<{ qty: number; rate: number; discountPercent?: number }>): number {
    return items.reduce((sum, item) => {
      const calc = this.calculateItemAmount(item);
      return sum + calc.amount;
    }, 0);
  }

  /**
   * Calculate taxes using cascading logic (mirrors taxes_and_totals.js calculate_taxes).
   * Supports:
   * - OnNetTotal: percentage of net total
   * - OnPreviousRowTotal: percentage of previous tax row's running total
   * - Actual: fixed amount
   */
  calculateTaxes(netTotal: number, taxRules: TaxRuleDto[]): TaxLine[] {
    const taxLines: TaxLine[] = [];
    let runningTotal = netTotal;

    for (const rule of taxRules) {
      let taxAmount: number;

      switch (rule.chargeType) {
        case 'OnNetTotal':
          taxAmount = netTotal * (rule.rate / 100);
          break;
        case 'OnPreviousRowAmount': {
          const refLine = rule.rowId ? taxLines[rule.rowId - 1] : taxLines[taxLines.length - 1];
          taxAmount = (refLine?.taxAmount ?? 0) * (rule.rate / 100);
          break;
        }
        case 'OnPreviousRowTotal': {
          const refTotal = rule.rowId ? (taxLines[rule.rowId - 1]?.total ?? netTotal) : runningTotal;
          taxAmount = refTotal * (rule.rate / 100);
          break;
        }
        case 'Actual':
          taxAmount = rule.actualAmount ?? 0;
          break;
        default:
          taxAmount = 0;
      }

      taxAmount = Math.round(taxAmount * 100) / 100;
      const signed = rule.addDeductTax === 'Deduct' ? -taxAmount : taxAmount;
      if (rule.category !== 'Valuation') {
        runningTotal += signed;
      }

      taxLines.push({
        taxName: rule.taxName,
        rate: rule.rate,
        chargeType: rule.chargeType,
        taxAmount,
        total: Math.round(runningTotal * 100) / 100,
        rowId: rule.rowId,
        addDeductTax: rule.addDeductTax,
        category: rule.category,
        includedInPrintRate: rule.includedInPrintRate,
      });
    }

    return taxLines;
  }

  /**
   * Full calculation: items → net total → taxes → grand total.
   */
  calculate(
    items: Array<{ qty: number; rate: number; discountPercent?: number }>,
    taxRules: TaxRuleDto[],
  ): TaxCalculationResult {
    const netTotal = this.calculateNetTotal(items);
    const taxLines = this.calculateTaxes(netTotal, taxRules);
    const totalTax = taxLines.reduce((sum, t) => sum + t.taxAmount, 0);
    const grandTotal = Math.round((netTotal + totalTax) * 100) / 100;

    return {
      netTotal: Math.round(netTotal * 100) / 100,
      taxLines,
      totalTax: Math.round(totalTax * 100) / 100,
      grandTotal,
    };
  }

  /**
   * Computes discountable total for Grand Total vs Net Total discount distribution
   * per ERPNext PR #70471 (taxes_and_totals.js: get_total_for_discount_amount).
   * Records every tax row so an OnPreviousRowTotal row referencing an OnNetTotal row
   * after an Actual charge still excludes that Actual charge's cascading share.
   */
  getTotalForDiscountAmount(
    netTotal: number,
    grandTotal: number,
    applyDiscountOn: 'Net Total' | 'Grand Total' | 'NetTotal' | 'GrandTotal',
    taxLines: TaxLine[],
  ): number {
    if (applyDiscountOn === 'Net Total' || applyDiscountOn === 'NetTotal' || !taxLines.length) {
      return netTotal;
    }

    let totalActualTax = 0;
    const actualTaxesDict: Record<number, { taxAmount: number; cumulativeTaxAmount: number }> = {};

    const updateActualTaxDict = (idx: number, tax: TaxLine, amount: number): void => {
      const signed = tax.addDeductTax === 'Deduct' ? -amount : amount;
      if (tax.category !== 'Valuation') {
        totalActualTax += signed;
      }
      actualTaxesDict[idx] = {
        taxAmount: signed,
        cumulativeTaxAmount: totalActualTax,
      };
    };

    taxLines.forEach((tax, i) => {
      const idx = i + 1;
      if (tax.chargeType === 'Actual' || tax.chargeType === 'OnItemQuantity') {
        updateActualTaxDict(idx, tax, tax.taxAmount);
        return;
      }

      let baseRow: { taxAmount: number; cumulativeTaxAmount: number } | undefined;
      if (tax.chargeType === 'OnPreviousRowAmount' || tax.chargeType === 'OnPreviousRowTotal') {
        const refIdx = tax.rowId ?? i;
        baseRow = actualTaxesDict[refIdx];
      }

      if (!baseRow) {
        updateActualTaxDict(idx, tax, 0);
        return;
      }

      const baseTaxAmount =
        tax.chargeType === 'OnPreviousRowAmount' ? baseRow.taxAmount : baseRow.cumulativeTaxAmount;
      updateActualTaxDict(idx, tax, (baseTaxAmount * tax.rate) / 100);
    });

    return Math.round((grandTotal - totalActualTax) * 100) / 100;
  }

  /**
   * Returns whether inclusive-tax grand total adjustment should run
   * per ERPNext PR #70474 (taxes_and_totals.js: adjust_grand_total_for_inclusive_tax).
   * A Net Total discount lowers the tax too, so inclusive grand total has nothing to match.
   */
  shouldAdjustGrandTotalForInclusiveTax(
    discountAmountApplied: boolean,
    applyDiscountOn: 'Net Total' | 'Grand Total' | 'NetTotal' | 'GrandTotal',
  ): boolean {
    if (discountAmountApplied && (applyDiscountOn === 'Net Total' || applyDiscountOn === 'NetTotal')) {
      return false;
    }
    return true;
  }
}
