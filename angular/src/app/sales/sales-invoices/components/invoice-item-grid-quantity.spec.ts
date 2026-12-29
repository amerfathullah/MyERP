/// <reference types="node" />
import { readFileSync } from 'node:fs';
import { ChangeDetectionStrategy, Component, provideZoneChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { BrowserTestingModule, platformBrowserTesting } from '@angular/platform-browser/testing';
import { FormBuilder, FormGroup, ReactiveFormsModule, Validators } from '@angular/forms';
import { beforeAll, beforeEach, describe, expect, it } from 'vitest';

/**
 * Angular turns the quantity input's `min` into a validator, so the limit lives in the template.
 * This compiles that input as written in the grid and checks what it does to the form.
 */
const SALES = 'src/app/sales/sales-invoices';
const quantityInput = readFileSync(`${SALES}/components/invoice-item-grid.component.html`, 'utf8')
  .match(/<input[^>]*formControlName="qty"[^>]*>/)![0];

class QuantityCellComponent {
  isReturn = false;
  $index = 0;
  row: FormGroup = new FormBuilder().group({ qty: [1, Validators.required] });
  recalculateRow(): void {}
}
// vitest does not compile decorators in spec files here, so Component() is applied as a plain call.
Component({
  template: `<div [formGroup]="row">${quantityInput}</div>`,
  imports: [ReactiveFormsModule],
  changeDetection: ChangeDetectionStrategy.Eager,
})(QuantityCellComponent);

describe('Invoice item grid quantity', () => {
  beforeAll(() => {
    TestBed.resetTestEnvironment();
    TestBed.initTestEnvironment(BrowserTestingModule, platformBrowserTesting());
  });
  beforeEach(() => TestBed.configureTestingModule({ providers: [provideZoneChangeDetection()] }));

  function cell(isReturn: boolean) {
    const fixture = TestBed.createComponent(QuantityCellComponent);
    fixture.componentInstance.isReturn = isReturn;
    fixture.detectChanges();
    const validWith = (qty: number | null) => {
      fixture.componentInstance.row.patchValue({ qty });
      return fixture.componentInstance.row.valid;
    };
    return { fixture, validWith };
  }

  it('accepts negative quantities on a return', () => {
    const { validWith } = cell(true);
    expect(validWith(-2)).toBe(true);
    expect(validWith(null)).toBe(false);
  });

  it('refuses zero and negative quantities on any other document', () => {
    const { validWith } = cell(false);
    expect(validWith(-2)).toBe(false);
    expect(validWith(0)).toBe(false);
    expect(validWith(0.01)).toBe(true);
  });

  it('follows the Is Return checkbox', () => {
    const { fixture, validWith } = cell(false);
    expect(validWith(-2)).toBe(false);

    fixture.componentInstance.isReturn = true;
    fixture.changeDetectorRef.markForCheck();
    fixture.detectChanges();
    expect(fixture.componentInstance.row.valid).toBe(true);

    fixture.componentInstance.isReturn = false;
    fixture.changeDetectorRef.markForCheck();
    fixture.detectChanges();
    expect(fixture.componentInstance.row.valid).toBe(false);
  });

  it.each([
    `${SALES}/sales-invoice-form.component.html`,
    'src/app/purchasing/purchase-invoices/purchase-invoice-form.component.html',
  ])('%s tells the grid when it is a return', (form) => {
    const grid = readFileSync(form, 'utf8').match(/<app-invoice-item-grid[^>]*>/)![0];
    expect(grid).toContain(`[isReturn]="!!form.get('isReturn')?.value"`);
  });
});
