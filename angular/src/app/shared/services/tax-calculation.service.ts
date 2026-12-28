import { Injectable } from '@angular/core';
import { AbstractControl } from '@angular/forms';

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

/** Document-level discount: a share of the total it refers to, or a fixed amount. */
export interface DocumentDiscount {
  applyOn: 'GrandTotal' | 'NetTotal';
  ratio?: number;
  amount?: number;
}

export interface DocumentTotals extends TaxCalculationResult {
  /** Net total before the document discount. */
  subtotal: number;
  /** The total the document discount refers to. */
  discountBase: number;
  discountAmount: number;
  /** Per row, in order: price and tax to send to the server, both before the document discount. */
  rows: { unitPrice: number; taxAmount: number }[];
}

const round = (value: number, digits = 2): number => {
  const factor = 10 ** digits;
  return (Math.sign(value) * Math.round((Math.abs(value) + Number.EPSILON) * factor)) / factor;
};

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
        case 'OnItemQuantity':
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

  /**
   * Totals of a whole document form, computed the way the server does (DocumentDiscount.cs), so the
   * form shows what gets saved. Tax comes from the rules, or from the rows when there are none:
   * rows copied from another document carry the tax charged there.
   */
  calculateDocument(
    controls: AbstractControl[],
    rules: TaxRuleDto[],
    options: { discount?: DocumentDiscount; serverAppliesPricingRules?: boolean } = {},
  ): DocumentTotals {
    const inclusiveFraction = this.getInclusiveTaxFraction(rules);
    const rows = controls.map(control => {
      const row = this.readRow(control);
      const gross = row.price * (1 - row.discountPercent / 100);
      const net = round(gross / (1 + inclusiveFraction), 4);
      // The server applies the same pricing rule to the price it receives, so it must get the price before it.
      const sent = options.serverAppliesPricingRules && row.discountIsFromPricingRule
        ? round(row.price / (1 + inclusiveFraction), 4)
        : net;
      return { qty: row.qty, gross: round(row.qty * gross), net: round(row.qty * net), sent, ownTax: row.ownTax(net) };
    });

    const subtotal = round(rows.reduce((sum, r) => sum + r.net, 0));
    const totalQty = rows.reduce((sum, r) => sum + r.qty, 0);
    const allLines = this.calculateTaxes(subtotal, rules.map(r =>
      r.chargeType === 'OnItemQuantity' ? { ...r, actualAmount: r.rate * totalQty } : r));
    this.absorbInclusiveRounding(allLines, rows.reduce((sum, r) => sum + r.gross, 0) - subtotal);
    // "Valuation" charges go into item cost, not into what the party owes.
    const taxLines = allLines.filter(t => t.category !== 'Valuation');

    const rowTaxes = rules.length > 0
      ? this.spread(round(taxLines.reduce((sum, t) => sum + this.signedTax(t), 0)), rows.map(r => r.net))
      : rows.map(r => r.ownTax);
    const tax = round(rowTaxes.reduce((sum, t) => sum + t, 0));

    const discountBase = options.discount?.applyOn === 'NetTotal' ? subtotal : round(subtotal + tax);
    const discountAmount = round(options.discount?.ratio != null
      ? discountBase * options.discount.ratio
      : options.discount?.amount ?? 0);
    const after = this.applyDocumentDiscount(subtotal, tax, discountAmount, discountBase);
    const lineTaxes = this.spread(after.tax, taxLines.map(t => this.signedTax(t)));

    return {
      subtotal,
      discountBase,
      discountAmount,
      netTotal: after.net,
      taxLines: taxLines.map((line, i) => ({ ...line, taxAmount: Math.abs(lineTaxes[i]) * Math.sign(line.taxAmount) })),
      totalTax: after.tax,
      grandTotal: round(after.net + after.tax),
      rows: rows.map((r, i) => ({ unitPrice: r.sent, taxAmount: rowTaxes[i] })),
    };
  }

  /** Maps tax template rows, or the rules of a tax category, to calculation rules. */
  toTaxRules(source: any[]): TaxRuleDto[] {
    return source.map(row => {
      const chargeType = (row.chargeType ?? 'On Net Total').replace(/ /g, '') as TaxChargeType;
      return {
        taxName: row.description || `Tax ${row.rate}%`,
        rate: row.rate ?? 0,
        chargeType,
        actualAmount: chargeType === 'Actual' ? row.rate ?? 0 : undefined,
        rowId: row.referenceRowIndex != null ? row.referenceRowIndex + 1 : undefined,
        category: row.taxCategory || undefined,
        includedInPrintRate: !!row.includedInPrintRate,
      };
    });
  }

  /** The rule of a tax category in force on a date: highest priority, then most recent. */
  getApplicableTaxRules<T extends { isActive?: boolean; effectiveFrom?: string; effectiveTo?: string | null; priority?: number }>(
    rules: T[],
    date: string,
  ): T[] {
    const day = date.slice(0, 10);
    return rules
      .filter(r => r.isActive !== false
        && (!r.effectiveFrom || r.effectiveFrom.slice(0, 10) <= day)
        && (!r.effectiveTo || r.effectiveTo.slice(0, 10) >= day))
      .sort((a, b) => (b.priority ?? 0) - (a.priority ?? 0)
        || (b.effectiveFrom ?? '').localeCompare(a.effectiveFrom ?? ''))
      .slice(0, 1);
  }

  /** Tax of a saved row as a share of its amount, so it follows later quantity and price changes. */
  getTaxRatio(item: { quantity?: number; unitPrice?: number; taxAmount?: number } | null | undefined): number {
    const amount = (item?.quantity ?? 0) * (item?.unitPrice ?? 0);
    return amount !== 0 ? Math.abs((item?.taxAmount ?? 0) / amount) : 0;
  }

  /** Share of the original's total that its document discount took: what a return gives back. */
  getDiscountRatio(source: {
    discountAmount?: number;
    applyDiscountOn?: string | null;
    items?: { quantity?: number; unitPrice?: number; taxAmount?: number }[] | null;
  }): number {
    const onNet = source.applyDiscountOn === 'NetTotal';
    const base = (source.items ?? []).reduce(
      (sum, i) => sum + (i.quantity ?? 0) * (i.unitPrice ?? 0) + (onNet ? 0 : i.taxAmount ?? 0), 0);
    return base !== 0 ? (source.discountAmount ?? 0) / base : 0;
  }

  /** Splits a total over weights without losing a cent. */
  spread(total: number, weights: number[]): number[] {
    const sum = weights.reduce((acc, w) => acc + w, 0);
    if (sum === 0) return weights.map((_, i) => (i === 0 ? total : 0));
    let weight = 0;
    let given = 0;
    return weights.map(w => {
      weight += w;
      const upTo = round((total * weight) / sum);
      const part = round(upTo - given);
      given = upTo;
      return part;
    });
  }

  /** Reads a row of either shape: grid rows hold qty/rate, order and saved rows quantity/unitPrice. */
  private readRow(control: AbstractControl) {
    const value = (control as any).getRawValue?.() ?? control.value ?? {};
    const qty = Number(value.quantity ?? value.qty) || 0;
    const price = Number(value.unitPrice ?? value.rate) || 0;
    const discountPercent = Number(value.discountPercent) || 0;
    return {
      qty,
      price,
      discountPercent,
      discountIsFromPricingRule: discountPercent !== 0 && discountPercent === value.pricingRulePercent,
      ownTax: (net: number) => round(value.taxRatio != null ? qty * net * value.taxRatio : Number(value.taxAmount) || 0),
    };
  }

  private signedTax(line: TaxLine): number {
    return line.addDeductTax === 'Deduct' ? -line.taxAmount : line.taxAmount;
  }

  /** Mirrors DocumentDiscount.Apply: net and tax shrink together. */
  private applyDocumentDiscount(net: number, tax: number, discount: number, base: number): { net: number; tax: number } {
    if (discount === 0 || base === 0 || Math.sign(discount) !== Math.sign(base)) return { net, tax };
    const keep = 1 - Math.min(1, discount / base);
    const grand = round((net + tax) * keep);
    const discountedTax = round(tax * keep);
    return { net: round(grand - discountedTax), tax: discountedTax };
  }

  /** ERPNext determine_exclusive_rate: share of the net price that inclusive taxes add up to. */
  private getInclusiveTaxFraction(rules: TaxRuleDto[]): number {
    const fractions: number[] = [];
    let running = 0;
    const totals: number[] = [];
    rules.forEach((rule, i) => {
      let fraction = 0;
      if (rule.includedInPrintRate) {
        const ref = (rule.rowId ?? i) - 1;
        if (rule.chargeType === 'OnNetTotal') fraction = rule.rate / 100;
        else if (rule.chargeType === 'OnPreviousRowAmount') fraction = (rule.rate / 100) * (fractions[ref] ?? 0);
        else if (rule.chargeType === 'OnPreviousRowTotal') fraction = (rule.rate / 100) * (1 + (totals[ref] ?? 0));
      }
      fractions.push(fraction);
      running += fraction;
      totals.push(running);
    });
    return running;
  }

  /** ERPNext adjust_grand_total_for_inclusive_tax: net plus inclusive tax must equal the printed price. */
  private absorbInclusiveRounding(lines: TaxLine[], includedTax: number): void {
    const inclusive = lines.filter(t => t.includedInPrintRate);
    if (inclusive.length === 0) return;
    const gap = round(includedTax - inclusive.reduce((sum, t) => sum + t.taxAmount, 0));
    const last = inclusive[inclusive.length - 1];
    last.taxAmount = round(last.taxAmount + gap);
  }
}
